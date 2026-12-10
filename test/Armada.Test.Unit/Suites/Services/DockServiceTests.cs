namespace Armada.Test.Unit.Suites.Services
{
    using System.Diagnostics;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using Armada.Core;
    using Armada.Core.Database.Sqlite;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using SyslogLogging;

    public class DockServiceTests : TestSuite
    {
        public override string Name => "Dock Service";

        protected override async Task RunTestsAsync()
        {
            await RunTest("ProvisionAsync missing configured default branch reuses repo history instead of seeding orphan repo", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));

                    GitService git = new GitService(logging);
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string rootDir = Path.Combine(Path.GetTempPath(), "armada-dockservice-" + Guid.NewGuid().ToString("N"));
                    string sourceDir = Path.Combine(rootDir, "source");
                    string workDir = Path.Combine(rootDir, "target");

                    try
                    {
                        GitServiceTests.SeedTemplateRepository(sourceDir);

                        string sourceHead = (await RunGitAsync(sourceDir, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

                        Vessel vessel = new Vessel("test-vessel", sourceDir);
                        vessel.DefaultBranch = "release/e2e";
                        vessel.WorkingDirectory = workDir;
                        vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                        Captain captain = new Captain("captain-1");
                        captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                        Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/captain-1/msn_one", "msn_one").ConfigureAwait(false);
                        AssertNotNull(dock, "Dock should be provisioned");

                        Vessel? reloadedVessel = await testDb.Driver.Vessels.ReadAsync(vessel.Id).ConfigureAwait(false);
                        AssertNotNull(reloadedVessel, "Vessel should remain readable");
                        AssertFalse(String.IsNullOrEmpty(reloadedVessel!.LocalPath), "Provisioning should populate the bare repo path");

                        string repoPath = reloadedVessel.LocalPath!;
                        string defaultBranchCommit = (await RunGitAsync(repoPath, "rev-parse", "refs/heads/release/e2e").ConfigureAwait(false)).Trim();
                        string worktreeHead = (await RunGitAsync(dock!.WorktreePath!, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

                        AssertEqual(sourceHead, defaultBranchCommit, "Configured default branch should be created from the existing repo history");
                        AssertEqual(sourceHead, worktreeHead, "Provisioned worktree should start from the source repo history");

                        string path = dock.WorktreePath!;
                        string branch = dock.BranchName!;
                        UserMaster foreignOwner = await testDb.Driver.Users.CreateAsync(new UserMaster(Constants.DefaultTenantId,
                            "foreign-repair@example.invalid", "fixture-password")).ConfigureAwait(false);
                        dock.UserId = foreignOwner.Id;
                        await testDb.Driver.Docks.UpdateAsync(dock).ConfigureAwait(false);
                        bool foreignOwnerRefused = false;
                        try { await service.RepairAsync(dock.Id).ConfigureAwait(false); }
                        catch (InvalidOperationException) { foreignOwnerRefused = true; }
                        AssertTrue(foreignOwnerRefused, "Repair must refuse a different user even in the same tenant");
                        dock.UserId = null;
                        await testDb.Driver.Docks.UpdateAsync(dock).ConfigureAwait(false);

                        await RunGitAsync(path, "config", "user.name", "Armada test").ConfigureAwait(false);
                        await RunGitAsync(path, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                        await File.WriteAllTextAsync(Path.Combine(path, "continuation.txt"), "committed continuation").ConfigureAwait(false);
                        await RunGitAsync(path, "add", "continuation.txt").ConfigureAwait(false);
                        await RunGitAsync(path, "commit", "-m", "Retain continuation").ConfigureAwait(false);
                        string savedHead = (await RunGitAsync(path, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                        AssertFalse(savedHead == sourceHead, "Continuation must differ from the default branch");
                        for (int phase = 0; phase < 2; phase++)
                        {
                            if (phase == 0) await git.RemoveWorktreeAsync(path).ConfigureAwait(false);
                            else Directory.Delete(path, true);
                            await service.RepairAsync(dock.Id).ConfigureAwait(false);
                            AssertEqual(savedHead, (await RunGitAsync(path, "rev-parse", "HEAD").ConfigureAwait(false)).Trim(),
                                "Repair must restore exact committed continuation with or without a stale registration");
                            AssertEqual(branch, (await RunGitAsync(path, "symbolic-ref", "--short", "HEAD").ConfigureAwait(false)).Trim(),
                                "Repair must attach the saved local branch");
                            AssertEqual(sourceHead, (await RunGitAsync(repoPath, "rev-parse", "refs/heads/release/e2e").ConfigureAwait(false)).Trim(),
                                "Repair must not move the default branch");
                        }
                        await git.LockWorktreeAsync(path, "operator hold").ConfigureAwait(false);
                        Directory.Delete(path, true);
                        bool lockedRefused = false;
                        try { await service.RepairAsync(dock.Id).ConfigureAwait(false); }
                        catch (InvalidOperationException) { lockedRefused = true; }
                        AssertTrue(lockedRefused, "Repair must not override a locked registration");
                        AssertFalse(Directory.Exists(path), "Locked registration must remain absent");
                        await RunGitAsync(repoPath, "worktree", "unlock", path).ConfigureAwait(false);
                        await service.RepairAsync(dock.Id).ConfigureAwait(false);
                        await git.RemoveWorktreeAsync(path).ConfigureAwait(false);
                        string otherPath = Path.Combine(rootDir, "branch-holder");
                        await RunGitAsync(repoPath, "worktree", "add", otherPath, branch).ConfigureAwait(false);
                        bool branchHeldRefused = false;
                        try { await service.RepairAsync(dock.Id).ConfigureAwait(false); }
                        catch (InvalidOperationException) { branchHeldRefused = true; }
                        AssertTrue(branchHeldRefused, "Repair must not evict a different worktree holding the branch");
                        AssertEqual(savedHead, (await RunGitAsync(otherPath, "rev-parse", "HEAD").ConfigureAwait(false)).Trim(), "Other checkout remains intact");
                        await git.RemoveWorktreeAsync(otherPath).ConfigureAwait(false);
                        string foreignDirectory = Path.Combine(rootDir, "foreign");
                        Directory.CreateDirectory(foreignDirectory);
                        await File.WriteAllTextAsync(Path.Combine(foreignDirectory, "keep.txt"), "foreign work").ConfigureAwait(false);
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        Directory.CreateSymbolicLink(path, Path.Combine(rootDir, "absent-foreign"));
                        bool linkRefused = false;
                        try { await service.RepairAsync(dock.Id).ConfigureAwait(false); }
                        catch (InvalidOperationException) { linkRefused = true; }
                        AssertTrue(linkRefused, "Even a broken symlink must not be treated as a missing managed checkout");
                        AssertNotNull(new DirectoryInfo(path).LinkTarget, "The link must not be replaced");
                        if (OperatingSystem.IsWindows()) Directory.Delete(path);
                        else File.Delete(path);
                        AssertEqual("foreign work", await File.ReadAllTextAsync(Path.Combine(foreignDirectory, "keep.txt")).ConfigureAwait(false), "Foreign files remain intact");
                        dock.BranchName = "missing/continuation";
                        await testDb.Driver.Docks.UpdateAsync(dock).ConfigureAwait(false);
                        bool missingRefRefused = false;
                        try { await service.RepairAsync(dock.Id).ConfigureAwait(false); }
                        catch (InvalidOperationException) { missingRefRefused = true; }
                        AssertTrue(missingRefRefused, "An absent saved ref must be refused instead of created from main");
                        AssertFalse(Directory.Exists(path), "Missing ref refusal must not create a checkout");
                        AssertFalse(await git.BranchExistsAsync(repoPath, dock.BranchName).ConfigureAwait(false), "Repair must not invent a branch");
                        dock.BranchName = branch;
                        await testDb.Driver.Docks.UpdateAsync(dock).ConfigureAwait(false);
                        Dock foreign = await testDb.Driver.Docks.CreateAsync(new Dock(vessel.Id)
                        {
                            TenantId = dock.TenantId, UserId = dock.UserId, WorktreePath = path, BranchName = branch, Active = true
                        }).ConfigureAwait(false);
                        bool foreignRefused = false;
                        try { await service.RepairAsync(dock.Id).ConfigureAwait(false); }
                        catch (InvalidOperationException) { foreignRefused = true; }
                        AssertTrue(foreignRefused, "Another active dock owning the missing path must block reconstruction");
                        AssertFalse(Directory.Exists(path), "Foreign ownership refusal must not create a checkout");
                        foreign.Active = false;
                        await testDb.Driver.Docks.UpdateAsync(foreign).ConfigureAwait(false);
                        dock.Active = false;
                        await testDb.Driver.Docks.UpdateAsync(dock).ConfigureAwait(false);
                        await service.RepairAsync(dock.Id).ConfigureAwait(false);
                        AssertFalse((await testDb.Driver.Docks.ReadAsync(dock.Id).ConfigureAwait(false))!.Active,
                            "Physical repair must not reactivate a retired dock or authorize mission continuation");
                        AssertEqual(savedHead, (await RunGitAsync(path, "rev-parse", "HEAD").ConfigureAwait(false)).Trim(), "Retired dock repair retains its exact branch");
                        await git.RemoveWorktreeAsync(path).ConfigureAwait(false);
                        dock.BranchName = "racing/continuation";
                        await testDb.Driver.Docks.UpdateAsync(dock).ConfigureAwait(false);
                        await RunGitAsync(repoPath, "update-ref", "refs/heads/" + dock.BranchName, savedHead).ConfigureAwait(false);
                        await RunGitAsync(repoPath, "update-ref", "refs/remotes/origin/" + dock.BranchName, savedHead).ConfigureAwait(false);
                        string hooks = Path.Combine(rootDir, "hooks");
                        Directory.CreateDirectory(hooks);
                        string hook = Path.Combine(hooks, "post-checkout");
                        await File.WriteAllTextAsync(hook, "#!/bin/sh\ngit update-ref -d refs/heads/racing/continuation\n").ConfigureAwait(false);
                        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hook,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                        await RunGitAsync(repoPath, "config", "core.hooksPath", hooks).ConfigureAwait(false);
                        bool disappearedRefRefused = false;
                        try { await service.RepairAsync(dock.Id).ConfigureAwait(false); }
                        catch (InvalidOperationException) { disappearedRefRefused = true; }
                        finally { await RunGitAsync(repoPath, "config", "--unset", "core.hooksPath").ConfigureAwait(false); }
                        AssertTrue(disappearedRefRefused, "A local branch removed during checkout must not be recreated from origin");
                        AssertFalse(await git.BranchExistsAsync(repoPath, dock.BranchName).ConfigureAwait(false), "Repair must not guess a tracking branch");
                        AssertEqual(savedHead, (await RunGitAsync(path, "rev-parse", "HEAD").ConfigureAwait(false)).Trim(),
                            "A refused attachment keeps the captured detached commit available");


                    }
                    catch (Exception exception)
                    {
                        throw new InvalidOperationException("Native dock reconstruction fixture failed: " + exception, exception);
                    }
                    finally
                    {
                        if (Directory.Exists(rootDir))
                        {
                            try { Directory.Delete(rootDir, true); }
                            catch { }
                        }

                        if (Directory.Exists(settings.DocksDirectory))
                        {
                            try { Directory.Delete(settings.DocksDirectory, true); }
                            catch { }
                        }

                        if (Directory.Exists(settings.ReposDirectory))
                        {
                            try { Directory.Delete(settings.ReposDirectory, true); }
                            catch { }
                        }
                    }
                }
            });

            await RunTest("Harbor-owned route holds while Harbor is disabled without creating a local checkout", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;
                    string root = Path.Combine(Path.GetTempPath(), "armada-harbor-owned-disabled-" + Guid.NewGuid().ToString("N"));
                    ArmadaSettings settings = new ArmadaSettings
                    {
                        ReposDirectory = Path.Combine(root, "repos"),
                        DocksDirectory = Path.Combine(root, "docks"),
                        Harbor = new HarborSettings
                        {
                            Enabled = false,
                            MissionRoutes = new List<HarborMissionRoute>
                            {
                                new HarborMissionRoute
                                {
                                    CaptainId = "harbor-owned-captain",
                                    RunnerId = "runner-owned",
                                    CheckoutMode = HarborCheckoutModeEnum.HarborOwned,
                                    RepositoryGrantId = "grant-owned"
                                }
                            }
                        }
                    };
                    DockService service = new DockService(logging, testDb.Driver, settings, new GitService(logging));
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("harbor-owned-vessel", "https://example.invalid/repository.git")).ConfigureAwait(false);
                    Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("harbor-owned-captain")).ConfigureAwait(false);
                    settings.Harbor.MissionRoutes[0].CaptainId = captain.Id;
                    Mission mission = await testDb.Driver.Missions.CreateAsync(new Mission("harbor-owned-mission")
                    {
                        VesselId = vessel.Id,
                        CaptainId = captain.Id,
                        DockProvisionAttemptId = "attempt-harbor-disabled"
                    }).ConfigureAwait(false);

                    bool held = false;
                    try
                    {
                        await service.ProvisionAsync(vessel, captain, "armada/harbor-owned", mission.Id).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException exception)
                    {
                        held = exception.Message == "dock_harbor_checkout_disabled";
                    }

                    AssertTrue(held, "The explicit Harbor-owned route must return a named hold while Harbor is disabled");
                    AssertFalse(Directory.Exists(settings.ReposDirectory), "A disabled owned route must not clone or inspect a local repository");
                    AssertFalse(Directory.Exists(settings.DocksDirectory), "A disabled owned route must not create a local dock");
                    AssertEqual(0, (await testDb.Driver.Docks.EnumerateByVesselAsync(vessel.Id).ConfigureAwait(false)).Count,
                        "The held route must not create a local dock row");
                }
            });

            await RunTest("Harbor-owned routes with a missing runner fail closed for provisioning and local repository access", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;
                    string root = Path.Combine(Path.GetTempPath(), "armada-harbor-owned-missing-runner-" + Guid.NewGuid().ToString("N"));
                    ArmadaSettings settings = new ArmadaSettings
                    {
                        ReposDirectory = Path.Combine(root, "repos"),
                        DocksDirectory = Path.Combine(root, "docks"),
                        Harbor = new HarborSettings
                        {
                            Enabled = true,
                            MissionRoutes = new List<HarborMissionRoute>
                            {
                                new HarborMissionRoute { CheckoutMode = HarborCheckoutModeEnum.HarborOwned },
                                new HarborMissionRoute { CheckoutMode = HarborCheckoutModeEnum.HarborOwned }
                            }
                        }
                    };
                    HarborCheckoutService checkouts = new HarborCheckoutService(testDb.Driver, settings);
                    DockService service = new DockService(logging, testDb.Driver, settings, new GitService(logging), checkouts);
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("harbor-missing-runner-vessel",
                        "https://example.invalid/missing-runner.git")).ConfigureAwait(false);
                    Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("harbor-missing-runner-captain")).ConfigureAwait(false);
                    settings.Harbor.MissionRoutes[0].CaptainId = captain.Id;
                    settings.Harbor.MissionRoutes[1].VesselId = vessel.Id;
                    Mission mission = await testDb.Driver.Missions.CreateAsync(new Mission("harbor-missing-runner-mission")
                    {
                        VesselId = vessel.Id,
                        CaptainId = captain.Id,
                        DockProvisionAttemptId = "attempt-harbor-missing-runner"
                    }).ConfigureAwait(false);

                    bool held = false;
                    try
                    {
                        await service.ProvisionAsync(vessel, captain, "armada/harbor-missing-runner", mission.Id).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException exception)
                    {
                        held = exception.Message == "dock_harbor_checkout_route_incomplete";
                    }

                    AssertTrue(held, "A matching Harbor-owned captain route with no runner returns the named incomplete-route hold");
                    AssertTrue(await HarborLocalRepositoryBoundary.HasOwnedCheckoutAsync(testDb.Driver, settings.Harbor,
                        vessel.Id).ConfigureAwait(false), "A Harbor-owned vessel route with no runner still blocks local repository access");
                    AssertFalse(Directory.Exists(settings.ReposDirectory), "A malformed owned route must not clone a local repository");
                    AssertFalse(Directory.Exists(settings.DocksDirectory), "A malformed owned route must not create a local dock");
                    AssertEqual(0, (await testDb.Driver.Docks.EnumerateByVesselAsync(vessel.Id).ConfigureAwait(false)).Count,
                        "The held route creates no local dock row");
                }
            });

            await RunTest("Harbor-owned provisioning holds when mission and vessel owners differ", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;
                    string root = Path.Combine(Path.GetTempPath(), "armada-harbor-owner-mismatch-" + Guid.NewGuid().ToString("N"));
                    ArmadaSettings settings = new ArmadaSettings
                    {
                        ReposDirectory = Path.Combine(root, "repos"),
                        DocksDirectory = Path.Combine(root, "docks"),
                        Harbor = new HarborSettings
                        {
                            Enabled = true,
                            MissionRoutes = new List<HarborMissionRoute>
                            {
                                new HarborMissionRoute
                                {
                                    CaptainId = "harbor-owner-mismatch-captain",
                                    RunnerId = "runner-owner-mismatch",
                                    CheckoutMode = HarborCheckoutModeEnum.HarborOwned,
                                    RepositoryGrantId = "grant-owner-mismatch"
                                }
                            }
                        }
                    };
                    HarborCheckoutService checkouts = new HarborCheckoutService(testDb.Driver, settings);
                    DockService service = new DockService(logging, testDb.Driver, settings, new GitService(logging), checkouts);
                    TenantMetadata tenant = await testDb.Driver.Tenants.CreateAsync(new TenantMetadata("harbor-owner-mismatch-tenant")).ConfigureAwait(false);
                    UserMaster vesselOwner = await testDb.Driver.Users.CreateAsync(new UserMaster(
                        tenant.Id, "harbor-vessel-owner@example.invalid", "vessel-owner-password")).ConfigureAwait(false);
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("harbor-owner-mismatch-vessel",
                        "https://example.invalid/owner-mismatch.git")
                    {
                        TenantId = tenant.Id,
                        UserId = vesselOwner.Id
                    }).ConfigureAwait(false);
                    UserMaster missionOwner = await testDb.Driver.Users.CreateAsync(new UserMaster(
                        tenant.Id, "harbor-owner-mismatch@example.invalid", "owner-mismatch-password")).ConfigureAwait(false);
                    Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("harbor-owner-mismatch-captain")
                    {
                        TenantId = tenant.Id,
                        UserId = missionOwner.Id
                    }).ConfigureAwait(false);
                    settings.Harbor.MissionRoutes[0].CaptainId = captain.Id;
                    Mission mission = await testDb.Driver.Missions.CreateAsync(new Mission("harbor-owner-mismatch-mission")
                    {
                        TenantId = tenant.Id,
                        UserId = missionOwner.Id,
                        VesselId = vessel.Id,
                        CaptainId = captain.Id,
                        DockProvisionAttemptId = "attempt-harbor-owner-mismatch"
                    }).ConfigureAwait(false);

                    bool held = false;
                    try
                    {
                        await service.ProvisionAsync(vessel, captain, "armada/harbor-owner-mismatch", mission.Id).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException exception)
                    {
                        held = exception.Message == "dock_harbor_mission_owner_mismatch";
                    }

                    AssertTrue(held, "Harbor-owned work refuses a mission whose author does not own the vessel grant");
                    AssertFalse(Directory.Exists(settings.ReposDirectory), "the owner hold does not inspect a local repository");
                    AssertFalse(Directory.Exists(settings.DocksDirectory), "the owner hold does not create a local dock");
                    AssertEqual(0, (await testDb.Driver.Docks.EnumerateByVesselAsync(vessel.Id).ConfigureAwait(false)).Count,
                        "the owner hold creates no durable remote checkout intent");
                }
            });

            await RunTest("ProvisionAsync excludes Armada-staged dock files from the worktree's untracked files and lists them for search tools", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));

                    GitService git = new GitService(logging);
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string rootDir = Path.Combine(Path.GetTempPath(), "armada-dockexclude-" + Guid.NewGuid().ToString("N"));
                    string sourceDir = Path.Combine(rootDir, "source");

                    try
                    {
                        GitServiceTests.SeedTemplateRepository(sourceDir);

                        Vessel vessel = new Vessel("exclude-vessel", sourceDir);
                        vessel.DefaultBranch = "release/e2e";
                        vessel.WorkingDirectory = Path.Combine(rootDir, "target");
                        vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                        Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("exclude-captain")).ConfigureAwait(false);

                        Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/exclude-captain/msn_exclude", "msn_exclude").ConfigureAwait(false);
                        AssertNotNull(dock, "Dock should be provisioned");
                        string worktree = dock!.WorktreePath!;
                        AssertTrue(File.Exists(Path.Combine(worktree, ".git")), "the dock is a linked worktree whose .git is a file");

                        string[] staged = new[]
                        {
                            "_briefing/mission/01-description.md",
                            "_briefing/handoff/msn_prior.md",
                            ".armada/instructions/CLAUDE.md",
                            ".armada/playbooks/01_PLAYBOOK.md"
                        };
                        foreach (string relative in staged)
                        {
                            string full = Path.Combine(worktree, relative.Replace('/', Path.DirectorySeparatorChar));
                            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                            await File.WriteAllTextAsync(full, "staged\n").ConfigureAwait(false);
                        }
                        await File.WriteAllTextAsync(Path.Combine(worktree, "notes.txt"), "captain file\n").ConfigureAwait(false);

                        string status = await RunGitAsync(worktree, "status", "--porcelain", "--untracked-files=all").ConfigureAwait(false);
                        AssertContains("notes.txt", status, "an ordinary untracked file is still listed");
                        foreach (string relative in staged)
                            AssertFalse(status.Contains(relative, StringComparison.Ordinal), relative + " must not be listed as untracked (status: " + status + ")");
                        AssertFalse(status.Contains("opencode.json", StringComparison.Ordinal), "the seeded OpenCode config must not be listed as untracked");
                        AssertFalse(status.Contains(".armada/boundary", StringComparison.Ordinal), "the boundary files must not be listed as untracked");

                        // Ripgrep-based glob and grep tools read git's exclude file, so the dock carries a
                        // search-tool ignore file that lists the staged folders again and is itself excluded.
                        AssertFalse(status.Contains(DockSearchIgnoreFile.FileName, StringComparison.Ordinal), "the search-tool ignore file must not be listed as untracked");
                        string searchIgnorePath = Path.Combine(worktree, DockSearchIgnoreFile.FileName);
                        AssertTrue(File.Exists(searchIgnorePath), "the dock carries a search-tool ignore file");
                        string[] searchIgnoreLines = (await File.ReadAllTextAsync(searchIgnorePath).ConfigureAwait(false)).Split('\n');
                        foreach (string stagedFolder in GitInfoExclude.ArmadaStagedDockPaths)
                            AssertTrue(searchIgnoreLines.Contains("!/" + stagedFolder), "the search-tool ignore file lists " + stagedFolder + " again");
                        string? listed = await TryRunRipgrepFilesAsync(worktree).ConfigureAwait(false);
                        if (listed != null)
                        {
                            foreach (string relative in staged)
                                AssertContains(relative, listed, "a ripgrep file listing shows the staged file " + relative);
                        }
                    }
                    finally
                    {
                        try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
                        try { if (Directory.Exists(settings.DocksDirectory)) Directory.Delete(settings.DocksDirectory, true); } catch { }
                        try { if (Directory.Exists(settings.ReposDirectory)) Directory.Delete(settings.ReposDirectory, true); } catch { }
                    }
                }
            });

            await RunTest("PrepareBranchFromRefAsync refuses a hexadecimal commit absent from the dock repository and preserves the full verified object ID", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;
                    ArmadaSettings settings = new ArmadaSettings();
                    GitService git = new GitService(logging);
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string rootDir = Path.Combine(Path.GetTempPath(), "armada-start-ref-" + Guid.NewGuid().ToString("N"));
                    string sourceDir = Path.Combine(rootDir, "source");
                    string bareDir = Path.Combine(rootDir, "bare.git");

                    try
                    {
                        Directory.CreateDirectory(sourceDir);
                        await RunGitAsync(sourceDir, "init", "-b", "main").ConfigureAwait(false);
                        await RunGitAsync(sourceDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                        await RunGitAsync(sourceDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                        await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "base\n").ConfigureAwait(false);
                        await RunGitAsync(sourceDir, "add", "README.md").ConfigureAwait(false);
                        await RunGitAsync(sourceDir, "commit", "-m", "Base").ConfigureAwait(false);
                        await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);

                        await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "new tip\n").ConfigureAwait(false);
                        await RunGitAsync(sourceDir, "commit", "-am", "New tip").ConfigureAwait(false);
                        string newTip = (await RunGitAsync(sourceDir, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

                        Vessel vessel = new Vessel("start-ref-vessel", sourceDir) { LocalPath = bareDir };
                        string branchName = "armada/test/msn_start_ref";
                        string? absent = await service.PrepareBranchFromRefAsync(vessel, branchName, newTip).ConfigureAwait(false);
                        AssertNull(absent, "a hexadecimal name for an absent object must not pass revision parsing");
                        string absentBranch = (await RunGitAsync(bareDir, "branch", "--list", branchName).ConfigureAwait(false)).Trim();
                        AssertEqual(String.Empty, absentBranch, "an absent commit must not create a branch");

                        await RunGitAsync(bareDir, "fetch", sourceDir, "refs/heads/main:refs/heads/main").ConfigureAwait(false);
                        string? resolved = await service.PrepareBranchFromRefAsync(vessel, branchName, newTip).ConfigureAwait(false);
                        AssertEqual(newTip, resolved, "the write path returns the full verified object ID");
                        string branchTip = (await RunGitAsync(bareDir, "rev-parse", "refs/heads/" + branchName).ConfigureAwait(false)).Trim();
                        AssertEqual(newTip, branchTip, "the branch is cut at the verified object");

                        string? optionLike = await git.GetRevisionCommitShaAsync(bareDir, "--help").ConfigureAwait(false);
                        AssertNull(optionLike, "an option-like revision fails closed");

                        using CancellationTokenSource cancelled = new CancellationTokenSource();
                        cancelled.Cancel();
                        bool cancellationObserved = false;
                        try
                        {
                            await git.GetRevisionCommitShaAsync(bareDir, newTip, cancelled.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            cancellationObserved = true;
                        }
                        AssertTrue(cancellationObserved, "commit resolution preserves caller cancellation");
                    }
                    finally
                    {
                        if (Directory.Exists(rootDir))
                        {
                            try { Directory.Delete(rootDir, true); }
                            catch { }
                        }
                    }
                }
            });

            await RunTest("An explicit opt-out removes MCP client config but keeps OpenCode permissions", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));
                    settings.SeedDockRuntimeMcpConfig = false;

                    LockingGitService git = new LockingGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    Vessel vessel = new Vessel("no-mcp-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel.WorkingDirectory = Path.Combine(Path.GetTempPath(), "armada_test_workdir_" + Guid.NewGuid().ToString("N"));
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("no-mcp-captain");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/no-mcp/msn_one", "msn_one").ConfigureAwait(false);
                    AssertNotNull(dock, "Dock should be provisioned");

                    AssertFalse(File.Exists(Path.Combine(dock!.WorktreePath!, ".mcp.json")), "project MCP config must honor the opt-out");
                    AssertFalse(File.Exists(Path.Combine(dock.WorktreePath!, ".cursor", "mcp.json")), "Cursor MCP config must honor the opt-out");
                    AssertFalse(File.Exists(Path.Combine(dock.WorktreePath!, ".codex", "config.toml")), "Codex MCP config must honor the opt-out");
                    AssertFalse(File.Exists(Path.Combine(dock.WorktreePath!, ".gemini", "settings.json")), "Gemini MCP config must honor the opt-out");

                    // The OpenCode permission document is not MCP. It grants reads outside the dock,
                    // which captains need for playbooks, sibling repositories, and shared memory.
                    string openCodePath = Path.Combine(dock.WorktreePath!, "opencode.json");
                    AssertTrue(File.Exists(openCodePath), "OpenCode permission config must still be written");
                    string openCode = await File.ReadAllTextAsync(openCodePath).ConfigureAwait(false);
                    AssertContains("external_directory", openCode, "OpenCode permission config must still grant external directory access");
                    AssertFalse(openCode.Contains("mcpServers", StringComparison.Ordinal), "the permission config must not declare an MCP server");
                }
            });

            await RunTest("ProvisionAsync seeds OpenCode permissions for worktree and mission playbooks roots", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    GitInfoGitService git = new GitInfoGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string missionId = "msn_opencode";
                    Vessel vessel = new Vessel("opencode-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("opencode-captain");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/opencode/msn_one", missionId).ConfigureAwait(false);
                    AssertNotNull(dock, "Dock should be provisioned");

                    string openCodePath = Path.Combine(dock!.WorktreePath!, "opencode.json");
                    AssertTrue(File.Exists(openCodePath), "Dock provisioning should seed OpenCode permissions");

                    OpenCodeTestConfig config = await ReadOpenCodeConfigAsync(openCodePath).ConfigureAwait(false);

                    // The seeded document grants external_directory via the bare-string "allow"
                    // form. The worktree/playbooks roots no longer drive a per-path grant map
                    // (that shape was broken on Windows), so the document is the same regardless
                    // of which roots provisioning computes.
                    AssertOpenCodeBareStringGrant(config, "Single-repo vessel OpenCode config");

                    string excludePath = Path.Combine(dock.WorktreePath!, ".git", "info", "exclude");
                    string exclude = await File.ReadAllTextAsync(excludePath).ConfigureAwait(false);
                    AssertContains("opencode.json", exclude, "Git exclude should ignore the dock-local OpenCode config");
                }
            });

            await RunTest("ProvisionAsync_UnresolvableBuildParticipantSibling_FailsTheDock", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    GitInfoGitService git = new GitInfoGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    // A build-participant sibling with neither a VesselRef nor a RepoUrl cannot be
                    // resolved. Because it is a required build participant, provisioning must fail
                    // the dock loudly instead of swallowing the error and leaving a hollow dock.
                    List<SiblingRepo> siblings = new List<SiblingRepo>
                    {
                        new SiblingRepo
                        {
                            RelativePath = "../RequiredSibling",
                            BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                            DefaultBranch = "main",
                            BuildParticipant = true
                        }
                    };

                    Vessel vessel = new Vessel("required-sibling-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("required-sibling-captain");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    // Provisioning fails the dock: ProvisionSiblingReposAsync throws for the required
                    // sibling, and ProvisionAsync's outer handler turns that into a null dock (a
                    // provisioning failure the caller fails the mission on) plus a
                    // dock.sibling_provision_failed event -- instead of a hollow dock that builds green.
                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/opencode/reqSiblingMission", "reqSiblingMission").ConfigureAwait(false);
                    AssertTrue(dock == null, "A required build-participant sibling that cannot be resolved must fail the dock (null return), not be swallowed into a hollow dock");

                    List<ArmadaEvent> failureEvents = await testDb.Driver.Events.EnumerateByTypeAsync("dock.sibling_provision_failed", 50).ConfigureAwait(false);
                    AssertTrue(failureEvents.Count > 0, "A failed required-sibling provisioning must emit a dock.sibling_provision_failed event");
                }
            });

            await RunTest("ProvisionAsync_UnresolvableNonBuildParticipantSibling_IsToleratedAndDockProvisions", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    GitInfoGitService git = new GitInfoGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    // Same unresolvable sibling, but NOT a build participant (a read-only artifact
                    // tree whose absence is a tolerated skip boundary). Provisioning warns and
                    // continues, and the dock still comes up.
                    List<SiblingRepo> siblings = new List<SiblingRepo>
                    {
                        new SiblingRepo
                        {
                            RelativePath = "../OptionalSibling",
                            BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                            DefaultBranch = "main",
                            BuildParticipant = false
                        }
                    };

                    Vessel vessel = new Vessel("optional-sibling-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("optional-sibling-captain");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/opencode/optSiblingMission", "optSiblingMission").ConfigureAwait(false);
                    AssertNotNull(dock, "A non-build-participant sibling that cannot be resolved is tolerated and the dock still provisions");
                }
            });

            await RunTest("ProvisionAsync does not overwrite a pre-existing OpenCode config", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    string sentinel = "{\"custom\":true}\n";
                    PreseedOpenCodeGitService git = new PreseedOpenCodeGitService(sentinel);
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    Vessel vessel = new Vessel("opencode-preexisting-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("opencode-preexisting-captain");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/opencode/preexisting", "msn_preexisting").ConfigureAwait(false);
                    AssertNotNull(dock, "Dock should be provisioned");

                    string openCodePath = Path.Combine(dock!.WorktreePath!, "opencode.json");
                    string actual = await File.ReadAllTextAsync(openCodePath).ConfigureAwait(false);
                    AssertEqual(sentinel, actual, "Existing OpenCode config should not be overwritten");

                    string excludePath = Path.Combine(dock.WorktreePath!, ".git", "info", "exclude");
                    string exclude = await File.ReadAllTextAsync(excludePath).ConfigureAwait(false);
                    AssertContains("opencode.json", exclude, "Pre-existing OpenCode config should still be git-excluded");
                }
            });

            await RunTest("ProvisionAsync grants OpenCode access to every declared sibling checkout", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    GitInfoGitService git = new GitInfoGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    List<SiblingRepo> siblings = new List<SiblingRepo>
                    {
                        new SiblingRepo
                        {
                            RepoUrl = "https://github.com/test/sibA.git",
                            RelativePath = "../SibA",
                            BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                            DefaultBranch = "main"
                        },
                        new SiblingRepo
                        {
                            RepoUrl = "https://github.com/test/sibB.git",
                            RelativePath = "../nested/SibB",
                            BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                            DefaultBranch = "develop"
                        }
                    };

                    string missionId = "msn_opencode_multi";
                    Vessel vessel = new Vessel("opencode-multi-sibling-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("opencode-multi-sibling-captain");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/opencode/msn_multi", missionId).ConfigureAwait(false);
                    AssertNotNull(dock, "Dock should be provisioned with multiple sibling repos");

                    string openCodePath = Path.Combine(dock!.WorktreePath!, "opencode.json");
                    OpenCodeTestConfig config = await ReadOpenCodeConfigAsync(openCodePath).ConfigureAwait(false);

                    // Multiple declared siblings still seed a single bare-string grant. The
                    // siblings no longer multiply into per-path grant entries, so there is no
                    // per-root count to assert and no risk of a path key widening to a blanket
                    // or whole-drive grant -- the document is exactly the bare string "allow".
                    AssertOpenCodeBareStringGrant(config, "Multi-sibling OpenCode config");

                    string excludePath = Path.Combine(dock.WorktreePath!, ".git", "info", "exclude");
                    string exclude = await File.ReadAllTextAsync(excludePath).ConfigureAwait(false);
                    AssertContains("opencode.json", exclude, "Git exclude should ignore the dock-local OpenCode config even with siblings");
                }
            });

            // Two vessels that declare each other as siblings, provisioned at the same moment, used to
            // deadlock: each held its own repository lock while waiting for the other's.
            await RunTest("ProvisionAsync of two vessels that declare each other as siblings does not deadlock", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    Vessel first = new Vessel("mutual-sibling-first", "https://github.com/test/first.git");
                    first.LocalPath = Path.Combine(settings.ReposDirectory, first.Name + ".git");
                    first = await testDb.Driver.Vessels.CreateAsync(first).ConfigureAwait(false);
                    Vessel second = new Vessel("mutual-sibling-second", "https://github.com/test/second.git");
                    second.LocalPath = Path.Combine(settings.ReposDirectory, second.Name + ".git");
                    second = await testDb.Driver.Vessels.CreateAsync(second).ConfigureAwait(false);

                    first.SiblingRepos = JsonSerializer.Serialize(new List<SiblingRepo>
                    {
                        new SiblingRepo { VesselRef = second.Id, RelativePath = "../Second", BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly, DefaultBranch = "main" }
                    });
                    second.SiblingRepos = JsonSerializer.Serialize(new List<SiblingRepo>
                    {
                        new SiblingRepo { VesselRef = first.Id, RelativePath = "../First", BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly, DefaultBranch = "main" }
                    });
                    first = await testDb.Driver.Vessels.UpdateAsync(first).ConfigureAwait(false);
                    second = await testDb.Driver.Vessels.UpdateAsync(second).ConfigureAwait(false);

                    // Both provisions wait inside their own repository step until both are there, so each
                    // holds its own repository while the other asks for it.
                    BarrierGitService git = new BarrierGitService(new[] { first.LocalPath!, second.LocalPath! });
                    DockService service = new DockService(logging, testDb.Driver, settings, git);
                    Captain firstCaptain = await testDb.Driver.Captains.CreateAsync(new Captain("mutual-first-captain")).ConfigureAwait(false);
                    Captain secondCaptain = await testDb.Driver.Captains.CreateAsync(new Captain("mutual-second-captain")).ConfigureAwait(false);

                    Task<Dock?> firstDock = service.ProvisionAsync(first, firstCaptain, "armada/mutual/msn_first", "msn_both_one");
                    Task<Dock?> secondDock = service.ProvisionAsync(second, secondCaptain, "armada/mutual/msn_second", "msn_both_two");
                    Task both = Task.WhenAll(firstDock, secondDock);
                    Task done = await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(30))).ConfigureAwait(false);

                    AssertTrue(git.BothArrived, "Fixture: both provisions held their own repository at the same time");
                    AssertTrue(ReferenceEquals(done, both), "Both provisions finish instead of waiting on each other's repository");
                    AssertNotNull(await firstDock.ConfigureAwait(false), "The first dock is provisioned");
                    AssertNotNull(await secondDock.ConfigureAwait(false), "The second dock is provisioned");
                }
            });

            await RunTest("ProvisionAsync provisions a dock beside a sibling with a blank relative path", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    GitInfoGitService git = new GitInfoGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    // A sibling whose RelativePath is whitespace is skipped, so it never resolves
                    // to the worktree itself.
                    List<SiblingRepo> siblings = new List<SiblingRepo>
                    {
                        new SiblingRepo
                        {
                            RepoUrl = "https://github.com/test/blank.git",
                            RelativePath = "   ",
                            BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                            DefaultBranch = "main"
                        }
                    };

                    string missionId = "msn_opencode_blank";
                    Vessel vessel = new Vessel("opencode-blank-sibling-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("opencode-blank-sibling-captain");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/opencode/msn_blank", missionId).ConfigureAwait(false);
                    AssertNotNull(dock, "Dock should be provisioned even with a blank-relative-path sibling");

                    string openCodePath = Path.Combine(dock!.WorktreePath!, "opencode.json");
                    OpenCodeTestConfig config = await ReadOpenCodeConfigAsync(openCodePath).ConfigureAwait(false);

                    // The OpenCode grant is the bare string "allow" whatever roots provisioning resolves.
                    AssertOpenCodeBareStringGrant(config, "Blank-sibling OpenCode config");
                }
            });

            await RunTest("ProvisionAsync provisions a dock beside two siblings that name the same checkout", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    GitInfoGitService git = new GitInfoGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    // Two siblings spell the same checkout differently ("../Shared" and
                    // "../nested/../Shared").
                    List<SiblingRepo> siblings = new List<SiblingRepo>
                    {
                        new SiblingRepo
                        {
                            RepoUrl = "https://github.com/test/shared.git",
                            RelativePath = "../Shared",
                            BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                            DefaultBranch = "main"
                        },
                        new SiblingRepo
                        {
                            RepoUrl = "https://github.com/test/shared.git",
                            RelativePath = "../nested/../Shared",
                            BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                            DefaultBranch = "main"
                        }
                    };

                    string missionId = "msn_opencode_dupe";
                    Vessel vessel = new Vessel("opencode-dupe-sibling-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("opencode-dupe-sibling-captain");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/opencode/msn_dupe", missionId).ConfigureAwait(false);
                    AssertNotNull(dock, "Dock should be provisioned with duplicate sibling paths");

                    string openCodePath = Path.Combine(dock!.WorktreePath!, "opencode.json");
                    OpenCodeTestConfig config = await ReadOpenCodeConfigAsync(openCodePath).ConfigureAwait(false);

                    // The OpenCode grant is the bare string "allow" whatever roots provisioning resolves.
                    AssertOpenCodeBareStringGrant(config, "Duplicate-sibling OpenCode config");
                }
            });

            await RunTest("ProvisionAsync nests each dock and gives it its own sibling checkout; reclaiming one dock leaves the other's sibling and removes its own root", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    RecordingGitService git = new RecordingGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    List<SiblingRepo> siblings = new List<SiblingRepo>
                    {
                        new SiblingRepo
                        {
                            RepoUrl = "https://github.com/test/sibA.git",
                            RelativePath = "../SibA",
                            BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                            DefaultBranch = "main"
                        }
                    };

                    Vessel vessel = new Vessel("nested-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captainOne = await testDb.Driver.Captains.CreateAsync(new Captain("captain-nested-1")).ConfigureAwait(false);
                    Captain captainTwo = await testDb.Driver.Captains.CreateAsync(new Captain("captain-nested-2")).ConfigureAwait(false);

                    Dock? first = await service.ProvisionAsync(vessel, captainOne, "armada/captain-nested-1/msn_one", "msn_one").ConfigureAwait(false);
                    AssertNotNull(first, "first dock should be provisioned");
                    string firstRoot = Path.Combine(settings.DocksDirectory, vessel.Name, "msn_one");
                    AssertEqual(Path.Combine(firstRoot, vessel.Name), first!.WorktreePath, "the checkout sits one level below the dock's own directory");
                    string firstSibling = Path.GetFullPath(Path.Combine(first.WorktreePath!, "../SibA"));
                    AssertEqual(Path.Combine(firstRoot, "SibA"), firstSibling, "the sibling resolves beside THIS dock's checkout");
                    AssertTrue(Directory.Exists(firstSibling), "the first dock's sibling checkout exists");
                    File.WriteAllText(Path.Combine(firstSibling, "pinned.marker"), "the tree this dock was provisioned against");

                    Dock? second = await service.ProvisionAsync(vessel, captainTwo, "armada/captain-nested-2/msn_two", "msn_two").ConfigureAwait(false);
                    AssertNotNull(second, "second dock should be provisioned");
                    string secondSibling = Path.GetFullPath(Path.Combine(second!.WorktreePath!, "../SibA"));
                    AssertTrue(!String.Equals(firstSibling, secondSibling, StringComparison.OrdinalIgnoreCase), "each dock has its own sibling checkout");
                    AssertEqual(1, git.CreatedWorktrees.Count(x => String.Equals(x.WorktreePath, firstSibling, StringComparison.OrdinalIgnoreCase)), "the first sibling was created once");
                    AssertEqual(1, git.CreatedWorktrees.Count(x => String.Equals(x.WorktreePath, secondSibling, StringComparison.OrdinalIgnoreCase)), "the second dock got a sibling checkout of its own instead of reusing the first");
                    AssertTrue(File.Exists(Path.Combine(firstSibling, "pinned.marker")), "provisioning the second dock did not touch the first dock's sibling");

                    List<ArmadaEvent> stale = await testDb.Driver.Events.EnumerateByTypeAsync("dock.sibling_stale").ConfigureAwait(false);
                    AssertEqual(0, stale.Count, "nothing was reused, so nothing can be stale");

                    await service.ReclaimAsync(first.Id).ConfigureAwait(false);
                    AssertFalse(Directory.Exists(firstRoot), "reclaiming a dock removes its checkout, its siblings and its root directory");
                    AssertTrue(Directory.Exists(secondSibling), "the other dock's sibling is untouched by the reclaim");
                }
            });

            await RunTest("ProvisionAsync checks out an objective's provisioned sibling pin in that dock alone, and the consumer lands only after the pin lands unless the owner lets it land first", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    GitService git = new GitService(logging);
                    DockService service = new DockService(logging, testDb.Driver, settings, git);
                    string rootDir = Path.Combine(Path.GetTempPath(), "armada-sibling-pin-" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        // The producer holds a candidate commit on a side branch only; its main never has it.
                        string producerSource = Path.Combine(rootDir, "producer");
                        GitServiceTests.SeedTemplateRepository(producerSource);
                        await RunGitAsync(producerSource, "checkout", "-q", "-b", "candidate").ConfigureAwait(false);
                        File.WriteAllText(Path.Combine(producerSource, "candidate.txt"), "unlanded producer change");
                        await RunGitAsync(producerSource, "add", "candidate.txt").ConfigureAwait(false);
                        await RunGitAsync(producerSource, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", "candidate").ConfigureAwait(false);
                        string pin = (await RunGitAsync(producerSource, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                        await RunGitAsync(producerSource, "checkout", "-q", "main").ConfigureAwait(false);
                        string producerMain = (await RunGitAsync(producerSource, "rev-parse", "main").ConfigureAwait(false)).Trim();

                        string consumerSource = Path.Combine(rootDir, "consumer");
                        GitServiceTests.SeedTemplateRepository(consumerSource);

                        Vessel producer = new Vessel("pin-producer", producerSource);
                        producer.DefaultBranch = "main";
                        producer = await testDb.Driver.Vessels.CreateAsync(producer).ConfigureAwait(false);

                        Vessel consumer = new Vessel("pin-consumer", consumerSource);
                        consumer.DefaultBranch = "main";
                        consumer.SiblingRepos = JsonSerializer.Serialize(new List<SiblingRepo>
                        {
                            new SiblingRepo
                            {
                                VesselRef = producer.Id,
                                RelativePath = "../Producer",
                                BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                                DefaultBranch = "main"
                            }
                        });
                        consumer = await testDb.Driver.Vessels.CreateAsync(consumer).ConfigureAwait(false);

                        Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("pinned consumer voyage")).ConfigureAwait(false);
                        Objective objective = new Objective { Title = "measure the consumer against the candidate" };
                        objective.VoyageIds.Add(voyage.Id);
                        objective.Preparation.RequiredSiblingInputs.Add(new ObjectivePreparationSiblingInput
                        {
                            VesselRef = producer.Id,
                            RelativePath = "../Producer",
                            PinnedCommit = pin,
                            ProvisionPinnedCommit = true
                        });
                        objective = await testDb.Driver.Objectives.CreateAsync(objective).ConfigureAwait(false);

                        Mission pinnedMission = await testDb.Driver.Missions.CreateAsync(new Mission("pinned stage") { VoyageId = voyage.Id, VesselId = consumer.Id }).ConfigureAwait(false);
                        Mission plainMission = await testDb.Driver.Missions.CreateAsync(new Mission("plain mission") { VesselId = consumer.Id }).ConfigureAwait(false);
                        Captain captainOne = await testDb.Driver.Captains.CreateAsync(new Captain("captain-pin-1")).ConfigureAwait(false);
                        Captain captainTwo = await testDb.Driver.Captains.CreateAsync(new Captain("captain-pin-2")).ConfigureAwait(false);

                        Dock? pinnedDock = await service.ProvisionAsync(consumer, captainOne, "armada/captain-pin-1/" + pinnedMission.Id, pinnedMission.Id).ConfigureAwait(false);
                        Dock? plainDock = await service.ProvisionAsync(consumer, captainTwo, "armada/captain-pin-2/" + plainMission.Id, plainMission.Id).ConfigureAwait(false);
                        AssertNotNull(pinnedDock, "the pinned dock should be provisioned");
                        AssertNotNull(plainDock, "the concurrent dock should be provisioned");

                        string pinnedSibling = Path.GetFullPath(Path.Combine(pinnedDock!.WorktreePath!, "../Producer"));
                        string plainSibling = Path.GetFullPath(Path.Combine(plainDock!.WorktreePath!, "../Producer"));
                        AssertEqual(pin, (await RunGitAsync(pinnedSibling, "rev-parse", "HEAD").ConfigureAwait(false)).Trim(), "the opted-in dock's sibling HEAD is the pinned commit");
                        AssertTrue(File.Exists(Path.Combine(pinnedSibling, "candidate.txt")), "the opted-in dock reads the unlanded producer change");
                        AssertEqual(producerMain, (await RunGitAsync(plainSibling, "rev-parse", "HEAD").ConfigureAwait(false)).Trim(), "a concurrent dock without the override keeps the declared branch");
                        AssertFalse(File.Exists(Path.Combine(plainSibling, "candidate.txt")), "the concurrent dock never sees the pinned tree");

                        List<ArmadaEvent> overrides = await testDb.Driver.Events.EnumerateByTypeAsync("dock.sibling_pin_override").ConfigureAwait(false);
                        AssertEqual(1, overrides.Count, "only the opted-in dock records the override");
                        AssertEqual(pinnedDock.Id, overrides[0].EntityId, "the override event names the dock that received the pinned tree");
                        AssertContains(pin, overrides[0].Payload ?? String.Empty, "the override event carries the pinned commit");

                        string producerBare = (await testDb.Driver.Vessels.ReadAsync(producer.Id).ConfigureAwait(false))!.LocalPath!;
                        AssertEqual(producerMain, (await RunGitAsync(producerBare, "rev-parse", "refs/heads/main").ConfigureAwait(false)).Trim(), "the override never moves the producer's main");

                        string? refusal = await SiblingPinOverride.EvaluateLandingAsync(testDb.Driver, git, pinnedMission).ConfigureAwait(false);
                        AssertNotNull(refusal, "the consumer cannot land while the pinned producer commit is unlanded");
                        AssertStartsWith(SiblingPinOverride.LandingRefusalPrefix, refusal!, "the refusal is named");
                        AssertNull(await SiblingPinOverride.EvaluateLandingAsync(testDb.Driver, git, plainMission).ConfigureAwait(false), "a mission without the override is not gated");

                        // The owner's landBeforeSibling lets this consumer land ahead of the unlanded pin, and says so once.
                        objective.Preparation.RequiredSiblingInputs[0].LandBeforeSibling = true;
                        objective = await testDb.Driver.Objectives.UpdateAsync(objective).ConfigureAwait(false);
                        AssertNull(await SiblingPinOverride.EvaluateLandingAsync(testDb.Driver, git, pinnedMission).ConfigureAwait(false), "landBeforeSibling lets the consumer land ahead of the pin");
                        AssertNull(await SiblingPinOverride.EvaluateLandingAsync(testDb.Driver, git, pinnedMission).ConfigureAwait(false), "a second landing check is still allowed");
                        List<ArmadaEvent> ahead = (await testDb.Driver.Events.EnumerateByMissionAsync(pinnedMission.Id).ConfigureAwait(false))
                            .Where(item => item.EventType == SiblingPinOverride.LandedAheadEvent).ToList();
                        AssertEqual(1, ahead.Count, "landing ahead of the sibling is recorded once per mission");
                        AssertContains(pin.Substring(0, 12), ahead[0].Message ?? String.Empty, "the record names the unlanded pinned commit");
                        AssertEqual(producerMain, (await RunGitAsync(producerBare, "rev-parse", "refs/heads/main").ConfigureAwait(false)).Trim(), "landing ahead never moves the producer's main");

                        objective.Preparation.RequiredSiblingInputs[0].LandBeforeSibling = false;
                        objective = await testDb.Driver.Objectives.UpdateAsync(objective).ConfigureAwait(false);
                        await RunGitAsync(producerBare, "update-ref", "refs/heads/main", pin, producerMain).ConfigureAwait(false);
                        AssertNull(await SiblingPinOverride.EvaluateLandingAsync(testDb.Driver, git, pinnedMission).ConfigureAwait(false), "once the producer lands the pin, the consumer may land");
                    }
                    finally
                    {
                        try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
                        try { if (Directory.Exists(settings.DocksDirectory)) Directory.Delete(settings.DocksDirectory, true); } catch { }
                        try { if (Directory.Exists(settings.ReposDirectory)) Directory.Delete(settings.ReposDirectory, true); } catch { }
                    }
                }
            });

            await RunTest("ProvisionAsync reuses an existing sibling checkout instead of destroying a concurrent dock's build", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    RecordingGitService git = new RecordingGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    List<SiblingRepo> siblings = new List<SiblingRepo>
                    {
                        new SiblingRepo
                        {
                            RepoUrl = "https://github.com/test/sibA.git",
                            RelativePath = "../SibA",
                            BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                            DefaultBranch = "main"
                        }
                    };

                    Vessel vessel = new Vessel("sib-race-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captainOne = await testDb.Driver.Captains.CreateAsync(new Captain("captain-race-1")).ConfigureAwait(false);
                    Captain captainTwo = await testDb.Driver.Captains.CreateAsync(new Captain("captain-race-2")).ConfigureAwait(false);

                    Dock? first = await service.ProvisionAsync(vessel, captainOne, "armada/captain-race-1/msn_one", "msn_one").ConfigureAwait(false);
                    AssertNotNull(first, "first dock should be provisioned");

                    string siblingPath = Path.GetFullPath(Path.Combine(first!.WorktreePath!, "../SibA"));
                    AssertTrue(Directory.Exists(siblingPath), "sibling checkout should exist after the first dock");

                    // Stand in for build output the first dock is actively compiling against.
                    string buildArtifact = Path.Combine(siblingPath, "bin-artifact.marker");
                    File.WriteAllText(buildArtifact, "in-flight build output");

                    int creationsBefore = git.CreatedWorktrees.Count(x =>
                        String.Equals(x.WorktreePath, siblingPath, StringComparison.OrdinalIgnoreCase));

                    Dock? second = await service.ProvisionAsync(vessel, captainTwo, "armada/captain-race-2/msn_two", "msn_two").ConfigureAwait(false);
                    AssertNotNull(second, "second dock should be provisioned");

                    AssertTrue(
                        File.Exists(buildArtifact),
                        "provisioning a second dock must NOT delete the shared sibling a concurrent dock is building against");

                    int creationsAfter = git.CreatedWorktrees.Count(x =>
                        String.Equals(x.WorktreePath, siblingPath, StringComparison.OrdinalIgnoreCase));
                    AssertEqual(creationsBefore, creationsAfter, "a healthy sibling checkout should be reused, not recreated");
                }
            });

            await RunTest("ProvisionAsync reports a re-provisioned mission's reused sibling that is behind its branch tip as dock.sibling_stale, and stays quiet when it is current", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    RecordingGitService git = new RecordingGitService();
                    // The stub reports every worktree HEAD as abc123; the branch tip starts there too.
                    git.RevisionShaResult = "abc123";
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    List<SiblingRepo> siblings = new List<SiblingRepo>
                    {
                        new SiblingRepo
                        {
                            RepoUrl = "https://github.com/test/sibA.git",
                            RelativePath = "../SibA",
                            BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                            DefaultBranch = "main"
                        }
                    };

                    Vessel vessel = new Vessel("sib-stale-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captainOne = await testDb.Driver.Captains.CreateAsync(new Captain("captain-stale-1")).ConfigureAwait(false);
                    Captain captainTwo = await testDb.Driver.Captains.CreateAsync(new Captain("captain-stale-2")).ConfigureAwait(false);
                    Captain captainThree = await testDb.Driver.Captains.CreateAsync(new Captain("captain-stale-3")).ConfigureAwait(false);

                    Dock? first = await service.ProvisionAsync(vessel, captainOne, "armada/captain-stale-1/msn_one", "msn_one").ConfigureAwait(false);
                    AssertNotNull(first, "first dock should be provisioned");

                    // Siblings are per dock, so only a re-provisioning of the SAME mission (a retry)
                    // finds a sibling checkout already in place. A populated checkout is reused; an
                    // empty shell is rebuilt.
                    string siblingPath = Path.GetFullPath(Path.Combine(first!.WorktreePath!, "../SibA"));
                    File.WriteAllText(Path.Combine(siblingPath, "checkout.marker"), "populated checkout");

                    Dock? second = await service.ProvisionAsync(vessel, captainTwo, "armada/captain-stale-2/msn_one", "msn_one").ConfigureAwait(false);
                    AssertNotNull(second, "the retry should be provisioned");

                    List<ArmadaEvent> quiet = await testDb.Driver.Events.EnumerateByTypeAsync("dock.sibling_stale").ConfigureAwait(false);
                    AssertEqual(0, quiet.Count, "a reused sibling at the branch tip raises no event");

                    // The sibling vessel lands a commit before the next retry: the reused checkout is
                    // behind the tip and the retry reads the older tree.
                    git.RevisionShaResult = "fff9999";
                    Dock? third = await service.ProvisionAsync(vessel, captainThree, "armada/captain-stale-3/msn_one", "msn_one").ConfigureAwait(false);
                    AssertNotNull(third, "the second retry should be provisioned");

                    List<ArmadaEvent> stale = await testDb.Driver.Events.EnumerateByTypeAsync("dock.sibling_stale").ConfigureAwait(false);
                    AssertEqual(1, stale.Count, "a reused sibling behind its branch tip is reported once");
                    AssertEqual(third!.Id, stale[0].EntityId, "the event is attached to the dock that received the stale tree");
                    AssertContains(third.Id, stale[0].Message ?? String.Empty, "the message names the dock");
                    AssertContains("abc123", stale[0].Payload ?? String.Empty, "the payload carries the worktree HEAD");
                    AssertContains("fff9999", stale[0].Payload ?? String.Empty, "the payload carries the branch tip");
                }
            });

            await RunTest("ReclaimAsync preserves the dock branch in the bare before destroying the worktree", async () =>
            {
                // Regression: a mission that fails its DoD gate still has real committed work, but
                // nothing pushed its branch to the bare -- the commits survived only as unreferenced
                // objects inside a dock that was about to be deleted. On 2026-07-19 commit 08e95bec
                // passed its target gate 6/6 and was recoverable only because it was spotted before
                // GC. Recovery must not depend on the dock working tree surviving.
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    RecordingGitService git = new RecordingGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    Vessel vessel = new Vessel("preserve-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("captain-preserve")).ConfigureAwait(false);

                    string dockBranch = "armada/captain-preserve/msn_gatefail";
                    Dock? dock = await service.ProvisionAsync(vessel, captain, dockBranch, "msn_gatefail").ConfigureAwait(false);
                    AssertNotNull(dock, "dock should be provisioned");

                    await service.ReclaimAsync(dock!.Id).ConfigureAwait(false);

                    RefSpecPush? preserved = git.CopiedRefs.FirstOrDefault(p =>
                        p.DestRef == "refs/armada-preserved/" + dockBranch);
                    AssertNotNull(preserved, "dock branch must be copied into the bare before teardown");
                    AssertEqual(0, git.PushedRefSpecs.Count, "preserving a dock must not push anything to the vessel remote");
                    AssertFalse(
                        Directory.Exists(dock.WorktreePath!),
                        "worktree should still be torn down after preservation");
                }
            });

            await RunTest("ReclaimAsync keeps dock anchor and preserve refs in the vessel bare and off its remote", async () =>
            {
                // The vessel bare's origin is the hosted remote, and a dock worktree resolves "origin"
                // to that same remote. Anchor and preserve refs name missions and docks; they belong in
                // the bare, where recovery reads them, and must never reach the remote.
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    GitService git = new GitService(logging);
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string rootDir = Path.Combine(Path.GetTempPath(), "armada-dockservice-" + Guid.NewGuid().ToString("N"));
                    string sourceDir = Path.Combine(rootDir, "source");
                    string remoteDir = Path.Combine(rootDir, "remote.git");

                    try
                    {
                        GitServiceTests.SeedTemplateRepository(sourceDir);
                        await RunGitAsync(rootDir, "clone", "--bare", sourceDir, remoteDir).ConfigureAwait(false);

                        Vessel vessel = new Vessel("anchor-vessel", remoteDir);
                        vessel.DefaultBranch = "main";
                        vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                        Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("captain-anchor")).ConfigureAwait(false);

                        string dockBranch = "armada/captain-anchor/msn_anchor";
                        Dock? dock = await service.ProvisionAsync(vessel, captain, dockBranch, "msn_anchor").ConfigureAwait(false);
                        AssertNotNull(dock, "dock should be provisioned");

                        string worktree = dock!.WorktreePath!;
                        await RunGitAsync(worktree, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                        await RunGitAsync(worktree, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                        await File.WriteAllTextAsync(Path.Combine(worktree, "work.txt"), "captain work\n").ConfigureAwait(false);
                        await RunGitAsync(worktree, "add", "work.txt").ConfigureAwait(false);
                        await RunGitAsync(worktree, "commit", "-m", "Captain work").ConfigureAwait(false);
                        string produced = (await RunGitAsync(worktree, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

                        Vessel? reloaded = await testDb.Driver.Vessels.ReadAsync(vessel.Id).ConfigureAwait(false);
                        string bare = reloaded!.LocalPath!;

                        await service.ReclaimAsync(dock.Id).ConfigureAwait(false);

                        string preserved = (await RunGitAsync(bare, "rev-parse", "refs/armada-preserved/" + dockBranch).ConfigureAwait(false)).Trim();
                        string anchored = (await RunGitAsync(bare, "rev-parse", "refs/armada/docks/" + dock.Id).ConfigureAwait(false)).Trim();
                        AssertEqual(produced, preserved, "the preserve ref must hold the dock's produced commit in the vessel bare");
                        AssertEqual(produced, anchored, "the dock anchor must hold the dock's produced commit in the vessel bare");

                        string remoteRefs = await RunGitAsync(remoteDir, "for-each-ref", "--format=%(refname)").ConfigureAwait(false);
                        AssertFalse(remoteRefs.Contains("refs/armada"), "no Armada anchor or preserve ref may reach the remote, got: " + remoteRefs);
                        AssertFalse(remoteRefs.Contains(dockBranch), "the mission branch must not reach the remote, got: " + remoteRefs);
                    }
                    finally
                    {
                        foreach (string dir in new[] { rootDir, settings.DocksDirectory, settings.ReposDirectory, settings.LogDirectory })
                        {
                            if (Directory.Exists(dir))
                            {
                                try { Directory.Delete(dir, true); }
                                catch { }
                            }
                        }
                    }
                }
            });

            // Every dock removal entry point. A new entry point that removes a dock's checkout belongs in this
            // table; without the shared snapshot it fails both halves of the test below.
            (string Name, Func<DockService, Dock, Vessel, Captain, Task> Remove, Func<DockService, Dock, Vessel, Captain, Task<bool>> TryRemoveUnsaved)[] removalPaths =
            {
                ("ReclaimAsync",
                    (svc, d, v, c) => svc.ReclaimAsync(d.Id),
                    async (svc, d, v, c) => { await svc.ReclaimAsync(d.Id).ConfigureAwait(false); return true; }),
                ("UnstickAsync",
                    (svc, d, v, c) => svc.UnstickAsync(d.Id),
                    async (svc, d, v, c) => { await svc.UnstickAsync(d.Id).ConfigureAwait(false); return true; }),
                ("DeleteAsync",
                    async (svc, d, v, c) => AssertTrue(await svc.DeleteAsync(d.Id).ConfigureAwait(false), "delete removes a dock whose work is saved"),
                    async (svc, d, v, c) => !await svc.DeleteAsync(d.Id).ConfigureAwait(false)),
                ("PurgeAsync",
                    (svc, d, v, c) => svc.PurgeAsync(d.Id),
                    async (svc, d, v, c) =>
                    {
                        try { await svc.PurgeAsync(d.Id).ConfigureAwait(false); return false; }
                        catch (InvalidOperationException) { return true; }
                    }),
                ("ProvisionAsync over a previous attempt's checkout",
                    async (svc, d, v, c) => AssertNotNull(await svc.ProvisionAsync(v, c, "armada/captain-wip/" + d.Id + "-again", MissionKeyOf(d)).ConfigureAwait(false), "re-provision succeeds once the work is saved"),
                    async (svc, d, v, c) => await svc.ProvisionAsync(v, c, "armada/captain-wip/" + d.Id + "-again", MissionKeyOf(d)).ConfigureAwait(false) == null),
            };

            foreach ((string Name, Func<DockService, Dock, Vessel, Captain, Task> Remove, Func<DockService, Dock, Vessel, Captain, Task<bool>> TryRemoveUnsaved) path in removalPaths)
            {
                await RunTest(path.Name + " saves a dock's uncommitted and untracked work before removing it, and keeps a dock whose work cannot be saved", async () =>
                {
                    // A captain stopped mid-task holds edits it has not committed yet. Anchoring HEAD alone
                    // keeps only the previous commit; the edits must survive on a recover branch, and a dock
                    // whose edits cannot be saved must stay on disk rather than be removed with them.
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        LoggingModule logging = new LoggingModule();
                        logging.Settings.EnableConsole = false;

                        ArmadaSettings settings = new ArmadaSettings();
                        settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                        settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                        settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                        GitService git = new GitService(logging);
                        DockService service = new DockService(logging, testDb.Driver, settings, git);

                        string rootDir = Path.Combine(Path.GetTempPath(), "armada-dockservice-" + Guid.NewGuid().ToString("N"));
                        string sourceDir = Path.Combine(rootDir, "source");
                        string remoteDir = Path.Combine(rootDir, "remote.git");

                        try
                        {
                            GitServiceTests.SeedTemplateRepository(sourceDir);
                            await RunGitAsync(rootDir, "clone", "--bare", sourceDir, remoteDir).ConfigureAwait(false);

                            Vessel vessel = new Vessel("wip-vessel", remoteDir);
                            vessel.DefaultBranch = "main";
                            vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                            Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("captain-wip")).ConfigureAwait(false);

                            // Saved: the edits reach a recover branch, then the dock is removed.
                            Dock dock = (await service.ProvisionAsync(vessel, captain, "armada/captain-wip/msn_wip", "msn_wip").ConfigureAwait(false))!;
                            string worktree = dock.WorktreePath!;
                            string head = (await RunGitAsync(worktree, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                            string tracked = (await RunGitAsync(worktree, "ls-files").ConfigureAwait(false))
                                .Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].Trim();
                            await File.WriteAllTextAsync(Path.Combine(worktree, tracked), "edited but not committed\n").ConfigureAwait(false);
                            await File.WriteAllTextAsync(Path.Combine(worktree, "NewCoverage.cs"), "untracked work\n").ConfigureAwait(false);
                            await ReleaseDockCaptainAsync(testDb, dock).ConfigureAwait(false);
                            string bare = (await testDb.Driver.Vessels.ReadAsync(vessel.Id).ConfigureAwait(false))!.LocalPath!;

                            await path.Remove(service, dock, vessel, captain).ConfigureAwait(false);

                            string saved = (await RunGitAsync(bare, "rev-parse", "refs/heads/recover/msn_wip-1").ConfigureAwait(false)).Trim();
                            AssertEqual(head, (await RunGitAsync(bare, "rev-parse", saved + "^").ConfigureAwait(false)).Trim(),
                                "the saved work sits on the dock's HEAD");
                            AssertEqual("edited but not committed", (await RunGitAsync(bare, "show", saved + ":" + tracked).ConfigureAwait(false)).Trim(),
                                "the uncommitted edit survives the removal");
                            AssertEqual("untracked work", (await RunGitAsync(bare, "show", saved + ":NewCoverage.cs").ConfigureAwait(false)).Trim(),
                                "the untracked file survives the removal");

                            // Unsaved: git cannot read the checkout, so the dock and its files stay.
                            Dock broken = (await service.ProvisionAsync(vessel, captain, "armada/captain-wip/msn_wip_broken", "msn_wip_broken").ConfigureAwait(false))!;
                            string brokenTree = broken.WorktreePath!;
                            await File.WriteAllTextAsync(Path.Combine(brokenTree, "Unsaved.cs"), "work git cannot read\n").ConfigureAwait(false);
                            await File.WriteAllTextAsync(Path.Combine(brokenTree, ".git"), "gitdir: " + Path.Combine(rootDir, "missing-gitdir") + "\n").ConfigureAwait(false);
                            await ReleaseDockCaptainAsync(testDb, broken).ConfigureAwait(false);

                            AssertTrue(await path.TryRemoveUnsaved(service, broken, vessel, captain).ConfigureAwait(false),
                                "the entry point reports that it did not remove the dock");
                            AssertTrue(File.Exists(Path.Combine(brokenTree, "Unsaved.cs")), "a dock whose work cannot be saved stays on disk");
                            EnumerationResult<ArmadaEvent> events = await testDb.Driver.Events.EnumerateAsync(new EnumerationQuery { PageNumber = 1, PageSize = 100 }).ConfigureAwait(false);
                            AssertTrue(events.Objects.Any(e => e.EventType == "mission.work_snapshot_failed" && e.Message.Contains(brokenTree)),
                                "the kept dock raises a named event with the reason");
                        }
                        finally
                        {
                            foreach (string dir in new[] { rootDir, settings.DocksDirectory, settings.ReposDirectory, settings.LogDirectory })
                            {
                                if (Directory.Exists(dir))
                                {
                                    try { Directory.Delete(dir, true); }
                                    catch { }
                                }
                            }
                        }
                    }
                });
            }

            await RunTest("ReclaimAsync of a superseded retry dock releases its sibling leases so the live dock's reclaim removes the sibling", async () =>
            {
                // A retry re-provisions the same mission at the same nested path and reuses its
                // sibling checkout. The superseded dock's reclaim must leave the shared path alone,
                // but it may not keep holding the sibling: otherwise the live dock's reclaim finds
                // a lease from a dock that no longer exists and leaves the sibling on disk forever.
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    RecordingGitService git = new RecordingGitService();
                    git.RevisionShaResult = "abc123";
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    List<SiblingRepo> siblings = new List<SiblingRepo>
                    {
                        new SiblingRepo
                        {
                            RepoUrl = "https://github.com/test/sibA.git",
                            RelativePath = "../SibA",
                            BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                            DefaultBranch = "main"
                        }
                    };

                    Vessel vessel = new Vessel("sib-retry-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captainOne = await testDb.Driver.Captains.CreateAsync(new Captain("captain-retry-1")).ConfigureAwait(false);
                    Captain captainTwo = await testDb.Driver.Captains.CreateAsync(new Captain("captain-retry-2")).ConfigureAwait(false);

                    try
                    {
                        Dock? first = await service.ProvisionAsync(vessel, captainOne, "armada/captain-retry-1/msn_retry", "msn_retry").ConfigureAwait(false);
                        AssertNotNull(first, "first dock should be provisioned");
                        string siblingPath = Path.GetFullPath(Path.Combine(first!.WorktreePath!, "../SibA"));
                        File.WriteAllText(Path.Combine(siblingPath, "checkout.marker"), "populated checkout");

                        Dock? retry = await service.ProvisionAsync(vessel, captainTwo, "armada/captain-retry-2/msn_retry", "msn_retry").ConfigureAwait(false);
                        AssertNotNull(retry, "the retry dock should be provisioned");
                        AssertEqual(first.WorktreePath, retry!.WorktreePath, "the retry reuses the mission's nested path");

                        await service.ReclaimAsync(first.Id).ConfigureAwait(false);
                        AssertTrue(Directory.Exists(siblingPath), "the superseded dock must not remove the sibling the live retry is using");

                        await service.ReclaimAsync(retry.Id).ConfigureAwait(false);
                        AssertFalse(Directory.Exists(siblingPath), "reclaiming the live dock must remove the sibling once no live dock uses it");
                    }
                    finally
                    {
                        foreach (string dir in new[] { settings.DocksDirectory, settings.ReposDirectory, settings.LogDirectory })
                        {
                            if (Directory.Exists(dir))
                            {
                                try { Directory.Delete(dir, true); }
                                catch { }
                            }
                        }
                    }
                }
            });

            await RunTest("ReclaimAsync does not delete worktree path owned by newer active dock", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    LockingGitService git = new LockingGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string sharedWorktree = Path.Combine(settings.DocksDirectory, "shared-mission");
                    Directory.CreateDirectory(sharedWorktree);
                    await File.WriteAllTextAsync(Path.Combine(sharedWorktree, "sentinel.txt"), "new dock owns this path").ConfigureAwait(false);

                    Vessel vessel = new Vessel("shared-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Dock oldDock = new Dock(vessel.Id)
                    {
                        WorktreePath = sharedWorktree,
                        BranchName = "armada/old",
                        Active = true
                    };
                    oldDock = await testDb.Driver.Docks.CreateAsync(oldDock).ConfigureAwait(false);

                    Dock newerDock = new Dock(vessel.Id)
                    {
                        WorktreePath = sharedWorktree,
                        BranchName = "armada/new",
                        Active = true
                    };
                    newerDock = await testDb.Driver.Docks.CreateAsync(newerDock).ConfigureAwait(false);

                    await service.ReclaimAsync(oldDock.Id).ConfigureAwait(false);

                    Dock? reloadedOld = await testDb.Driver.Docks.ReadAsync(oldDock.Id).ConfigureAwait(false);
                    Dock? reloadedNewer = await testDb.Driver.Docks.ReadAsync(newerDock.Id).ConfigureAwait(false);

                    AssertNotNull(reloadedOld, "Old dock should remain readable");
                    AssertFalse(reloadedOld!.Active, "Old dock should be marked inactive");
                    AssertNotNull(reloadedNewer, "Newer dock should remain readable");
                    AssertTrue(reloadedNewer!.Active, "Newer dock should remain active");
                    AssertTrue(File.Exists(Path.Combine(sharedWorktree, "sentinel.txt")), "Reclaiming the old dock must not delete a path owned by the newer active dock");
                }
            });

            await RunTest("ReclaimAsync removes a dock pinned by a detached child after its captain is Idle", async () =>
            {
                if (!OperatingSystem.IsLinux())
                {
                    SkipTest("ReclaimAsync removes a dock pinned by a detached child after its captain is Idle", "occupant cwd inspection uses /proc and is Linux-only");
                    return;
                }

                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));

                    GitService git = new GitService(logging);
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string rootDir = Path.Combine(Path.GetTempPath(), "armada-dock-orphan-" + Guid.NewGuid().ToString("N"));
                    string sourceDir = Path.Combine(rootDir, "source");
                    Process? child = null;
                    try
                    {
                        GitServiceTests.SeedTemplateRepository(sourceDir);

                        Vessel vessel = new Vessel("orphan-vessel", sourceDir);
                        vessel.DefaultBranch = "main";
                        vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                        Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("captain-orphan")).ConfigureAwait(false);
                        Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/captain-orphan/msn_one", "msn_one").ConfigureAwait(false);
                        AssertNotNull(dock, "dock should be provisioned");

                        child = Process.Start(new ProcessStartInfo
                        {
                            FileName = "/bin/sleep",
                            Arguments = "30",
                            WorkingDirectory = dock!.WorktreePath,
                            UseShellExecute = false
                        });
                        AssertNotNull(child, "detached child should start");
                        SpinWait.SpinUntil(() => DockPathOccupants.ListPids(dock.WorktreePath!).Contains(child!.Id), 2000);

                        captain.State = CaptainStateEnum.Working;
                        captain.CurrentDockId = dock.Id;
                        await testDb.Driver.Captains.UpdateAsync(captain).ConfigureAwait(false);
                        Captain next = await testDb.Driver.Captains.CreateAsync(new Captain("next-stage")).ConfigureAwait(false);
                        string failure = String.Empty;
                        try
                        {
                            await service.ProvisionAsync(vessel, next, "armada/captain-orphan/msn_one", "msn_next").ConfigureAwait(false);
                        }
                        catch (InvalidOperationException ex) { failure = ex.Message; }
                        AssertContains("dock_worktree_held:", failure);
                        AssertContains(dock.WorktreePath!, failure);
                        AssertContains(child!.Id.ToString(), failure);
                        AssertFalse(child.HasExited, "a live owner's process must not be killed");

                        captain.State = CaptainStateEnum.Idle;
                        captain.CurrentDockId = null;
                        captain.CurrentMissionId = null;
                        await testDb.Driver.Captains.UpdateAsync(captain).ConfigureAwait(false);

                        await service.ReclaimAsync(dock.Id).ConfigureAwait(false);

                        AssertTrue(child.WaitForExit(4000), "reclaim must terminate the occupant");
                        AssertFalse(Directory.Exists(dock.WorktreePath!), "the worktree must be gone after reclaim");
                    }
                    finally
                    {
                        try { if (child != null && !child.HasExited) child.Kill(entireProcessTree: true); } catch { }
                        try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
                        try { if (Directory.Exists(settings.DocksDirectory)) Directory.Delete(settings.DocksDirectory, true); } catch { }
                        try { if (Directory.Exists(settings.ReposDirectory)) Directory.Delete(settings.ReposDirectory, true); } catch { }
                    }
                }
            });

            await RunTest("ProvisionAsync self-heals a sequential stage whose predecessor dock is still registered with an Idle captain", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));

                    GitService git = new GitService(logging);
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string rootDir = Path.Combine(Path.GetTempPath(), "armada-dock-seq-" + Guid.NewGuid().ToString("N"));
                    string sourceDir = Path.Combine(rootDir, "source");
                    try
                    {
                        GitServiceTests.SeedTemplateRepository(sourceDir);

                        Vessel vessel = new Vessel("seq-vessel", sourceDir);
                        vessel.DefaultBranch = "main";
                        vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                        Captain firstCaptain = await testDb.Driver.Captains.CreateAsync(new Captain("captain-seq-1")).ConfigureAwait(false);
                        const string sharedBranch = "armada/captain-seq/msn_shared";
                        Dock? first = await service.ProvisionAsync(vessel, firstCaptain, sharedBranch, "msn_first").ConfigureAwait(false);
                        AssertNotNull(first, "first stage dock should be provisioned");

                        firstCaptain.State = CaptainStateEnum.Idle;
                        firstCaptain.CurrentDockId = null;
                        await testDb.Driver.Captains.UpdateAsync(firstCaptain).ConfigureAwait(false);

                        Mission finished = new Mission("finished predecessor")
                        {
                            VesselId = vessel.Id,
                            CaptainId = firstCaptain.Id,
                            DockId = first!.Id,
                            Status = MissionStatusEnum.Complete,
                            AssignmentState = MissionAssignmentStateEnum.Assigned
                        };
                        await testDb.Driver.Missions.CreateAsync(finished).ConfigureAwait(false);

                        Captain secondCaptain = await testDb.Driver.Captains.CreateAsync(new Captain("captain-seq-2")).ConfigureAwait(false);
                        Dock? second = await service.ProvisionAsync(vessel, secondCaptain, sharedBranch, "msn_second").ConfigureAwait(false);
                        AssertNotNull(second, "the next stage must provision on the same branch after the predecessor captain went Idle");
                        AssertTrue(Directory.Exists(second!.WorktreePath!), "second dock worktree must exist");
                    }
                    finally
                    {
                        try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
                        try { if (Directory.Exists(settings.DocksDirectory)) Directory.Delete(settings.DocksDirectory, true); } catch { }
                        try { if (Directory.Exists(settings.ReposDirectory)) Directory.Delete(settings.ReposDirectory, true); } catch { }
                    }
                }
            });

            await RunTest("ProvisionAsync of a relaunched stage retires its older active dock on the same path, so the next stage on that branch provisions", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));

                    GitService git = new GitService(logging);
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string rootDir = Path.Combine(Path.GetTempPath(), "armada-dock-relaunch-" + Guid.NewGuid().ToString("N"));
                    string sourceDir = Path.Combine(rootDir, "source");
                    try
                    {
                        GitServiceTests.SeedTemplateRepository(sourceDir);

                        Vessel vessel = new Vessel("relaunch-vessel", sourceDir);
                        vessel.DefaultBranch = "main";
                        vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                        Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("captain-relaunch")).ConfigureAwait(false);
                        const string sharedBranch = "armada/captain-relaunch/msn_worker";

                        // A restart stops the stage and keeps its dock row active, and the stage's mission keeps
                        // pointing at that dock. The relaunch provisions the same mission on the same path; its
                        // run then finishes and its dock is reclaimed.
                        Mission stage = await testDb.Driver.Missions.CreateAsync(new Mission("relaunched stage")
                        {
                            VesselId = vessel.Id,
                            CaptainId = captain.Id,
                            Status = MissionStatusEnum.InProgress,
                            AssignmentState = MissionAssignmentStateEnum.Assigned
                        }).ConfigureAwait(false);
                        Dock? stopped = await service.ProvisionAsync(vessel, captain, sharedBranch, stage.Id).ConfigureAwait(false);
                        AssertNotNull(stopped, "the stopped stage's dock should be provisioned");
                        captain.State = CaptainStateEnum.Idle;
                        captain.CurrentDockId = null;
                        captain.CurrentMissionId = null;
                        await testDb.Driver.Captains.UpdateAsync(captain).ConfigureAwait(false);
                        stage.DockId = stopped!.Id;
                        stage.Status = MissionStatusEnum.Assigned;
                        stage.AssignmentState = MissionAssignmentStateEnum.Provisioning;
                        stage = await testDb.Driver.Missions.UpdateAsync(stage).ConfigureAwait(false);

                        Dock? relaunched = await service.ProvisionAsync(vessel, captain, sharedBranch, stage.Id).ConfigureAwait(false);
                        AssertNotNull(relaunched, "the relaunched stage's dock should be provisioned");
                        AssertEqual(stopped.WorktreePath, relaunched!.WorktreePath, "the relaunch reuses the stage's path");
                        stage.DockId = relaunched.Id;
                        stage.Status = MissionStatusEnum.WorkProduced;
                        stage.AssignmentState = MissionAssignmentStateEnum.Assigned;
                        stage = await testDb.Driver.Missions.UpdateAsync(stage).ConfigureAwait(false);
                        await service.ReclaimAsync(relaunched.Id).ConfigureAwait(false);

                        // The next stage is routed to the same captain and is provisioning.
                        Mission next = new Mission("next stage")
                        {
                            VesselId = vessel.Id,
                            CaptainId = captain.Id,
                            Status = MissionStatusEnum.Assigned,
                            AssignmentState = MissionAssignmentStateEnum.Provisioning
                        };
                        await testDb.Driver.Missions.CreateAsync(next).ConfigureAwait(false);

                        string failure = String.Empty;
                        Dock? nextDock = null;
                        try
                        {
                            nextDock = await service.ProvisionAsync(vessel, captain, sharedBranch, "msn_next").ConfigureAwait(false);
                        }
                        catch (InvalidOperationException ex) { failure = ex.Message; }
                        AssertEqual(String.Empty, failure, "the next stage on the branch must not be held by the stopped stage's dock");
                        AssertNotNull(nextDock, "the next stage must provision on the same branch");

                        Dock? reloadedStopped = await testDb.Driver.Docks.ReadAsync(stopped.Id).ConfigureAwait(false);
                        AssertFalse(reloadedStopped!.Active, "the stopped stage's older dock row is retired");
                    }
                    finally
                    {
                        try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
                        try { if (Directory.Exists(settings.DocksDirectory)) Directory.Delete(settings.DocksDirectory, true); } catch { }
                        try { if (Directory.Exists(settings.ReposDirectory)) Directory.Delete(settings.ReposDirectory, true); } catch { }
                    }
                }
            });

            await RunTest("PurgeAsync does not delete a worktree path owned by another active dock", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    LockingGitService git = new LockingGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    // One mission, two attempts: the worktree path is keyed by mission, so the superseded
                    // record and the live record name the same directory.
                    string sharedWorktree = Path.Combine(settings.DocksDirectory, "shared-mission", "Vessel");
                    Directory.CreateDirectory(sharedWorktree);
                    await File.WriteAllTextAsync(Path.Combine(sharedWorktree, "CLAUDE.md"), "the live attempt is reading this").ConfigureAwait(false);

                    Vessel vessel = new Vessel("shared-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Dock supersededDock = new Dock(vessel.Id)
                    {
                        WorktreePath = sharedWorktree,
                        BranchName = "armada/attempt-2",
                        Active = false
                    };
                    supersededDock = await testDb.Driver.Docks.CreateAsync(supersededDock).ConfigureAwait(false);

                    Dock liveDock = new Dock(vessel.Id)
                    {
                        WorktreePath = sharedWorktree,
                        BranchName = "armada/attempt-3",
                        Active = true
                    };
                    liveDock = await testDb.Driver.Docks.CreateAsync(liveDock).ConfigureAwait(false);

                    await service.PurgeAsync(supersededDock.Id).ConfigureAwait(false);

                    AssertTrue(Directory.Exists(sharedWorktree), "Purging the superseded dock must not delete a path the live dock owns");
                    AssertTrue(File.Exists(Path.Combine(sharedWorktree, "CLAUDE.md")), "The live attempt's files must survive a superseded dock's purge");

                    Dock? reloadedLive = await testDb.Driver.Docks.ReadAsync(liveDock.Id).ConfigureAwait(false);
                    AssertNotNull(reloadedLive, "Live dock should remain readable");
                    AssertTrue(reloadedLive!.Active, "Live dock should remain active");
                }
            });

            await RunTest("DeleteAsync does not delete a worktree path owned by another active dock", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    LockingGitService git = new LockingGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string sharedWorktree = Path.Combine(settings.DocksDirectory, "shared-mission", "Vessel");
                    Directory.CreateDirectory(sharedWorktree);
                    await File.WriteAllTextAsync(Path.Combine(sharedWorktree, "CLAUDE.md"), "the live attempt is reading this").ConfigureAwait(false);

                    Vessel vessel = new Vessel("shared-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Dock supersededDock = new Dock(vessel.Id)
                    {
                        WorktreePath = sharedWorktree,
                        BranchName = "armada/attempt-2",
                        Active = false
                    };
                    supersededDock = await testDb.Driver.Docks.CreateAsync(supersededDock).ConfigureAwait(false);

                    Dock liveDock = new Dock(vessel.Id)
                    {
                        WorktreePath = sharedWorktree,
                        BranchName = "armada/attempt-3",
                        Active = true
                    };
                    liveDock = await testDb.Driver.Docks.CreateAsync(liveDock).ConfigureAwait(false);

                    bool deleted = await service.DeleteAsync(supersededDock.Id).ConfigureAwait(false);

                    AssertTrue(deleted, "Deleting the superseded dock record should still succeed");
                    AssertTrue(File.Exists(Path.Combine(sharedWorktree, "CLAUDE.md")), "The live attempt's files must survive a superseded dock's delete");
                }
            });

            await RunTest("PurgeAsync still removes the worktree when no other dock owns the path", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    LockingGitService git = new LockingGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    // The guard must not over-refuse: a dock that genuinely owns its path is still torn down.
                    string ownedWorktree = Path.Combine(settings.DocksDirectory, "sole-mission", "Vessel");
                    Directory.CreateDirectory(ownedWorktree);
                    await File.WriteAllTextAsync(Path.Combine(ownedWorktree, "CLAUDE.md"), "nobody else owns this").ConfigureAwait(false);

                    Vessel vessel = new Vessel("sole-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Dock soleDock = new Dock(vessel.Id)
                    {
                        WorktreePath = ownedWorktree,
                        BranchName = "armada/sole",
                        Active = false
                    };
                    soleDock = await testDb.Driver.Docks.CreateAsync(soleDock).ConfigureAwait(false);

                    await service.PurgeAsync(soleDock.Id).ConfigureAwait(false);

                    AssertFalse(Directory.Exists(ownedWorktree), "A dock that owns its path must still have its worktree removed");
                }
            });

            await RunTest("Batch dock delete refuses an active dock with a captain and reports it", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    LockingGitService git = new LockingGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    Vessel vessel = new Vessel("batch-delete-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                    Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("batch-delete-captain")).ConfigureAwait(false);

                    string activeWorktree = Path.Combine(settings.DocksDirectory, "active-mission", "Vessel");
                    Directory.CreateDirectory(activeWorktree);
                    await File.WriteAllTextAsync(Path.Combine(activeWorktree, "work.txt"), "the captain is writing here").ConfigureAwait(false);
                    Dock activeDock = await testDb.Driver.Docks.CreateAsync(new Dock(vessel.Id)
                    {
                        WorktreePath = activeWorktree,
                        BranchName = "armada/active",
                        CaptainId = captain.Id,
                        Active = true
                    }).ConfigureAwait(false);
                    Dock idleDock = await testDb.Driver.Docks.CreateAsync(new Dock(vessel.Id)
                    {
                        WorktreePath = Path.Combine(settings.DocksDirectory, "idle-mission", "Vessel"),
                        BranchName = "armada/idle",
                        Active = false
                    }).ConfigureAwait(false);

                    Func<JsonElement?, Task<object>>? batchDelete = null;
                    Armada.Server.Mcp.Tools.McpDockTools.Register(
                        (name, _, _, handler) => { if (name == "armada_delete_docks") batchDelete = handler; },
                        testDb.Driver,
                        service);
                    AssertNotNull(batchDelete, "armada_delete_docks is registered");

                    object raw = await batchDelete!(JsonSerializer.SerializeToElement(new { ids = new[] { activeDock.Id, idleDock.Id } })).ConfigureAwait(false);
                    DeleteMultipleResult result = (DeleteMultipleResult)raw;

                    AssertEqual(1, result.Deleted, "Only the idle dock is deleted");
                    AssertTrue(result.Skipped.Any(skip => skip.Id == activeDock.Id && skip.Reason == DockBatchDelete.ActiveDockReason),
                        "The active dock is reported with the refusal reason");
                    AssertNotNull(await testDb.Driver.Docks.ReadAsync(activeDock.Id).ConfigureAwait(false), "The active dock record survives");
                    AssertTrue(File.Exists(Path.Combine(activeWorktree, "work.txt")), "The active dock's worktree survives");
                    AssertNull(await testDb.Driver.Docks.ReadAsync(idleDock.Id).ConfigureAwait(false), "The idle dock is deleted");
                }
            });

            await RunTest("Dock lease acquired while the last release is removing the entry stays held", () =>
            {
                string dockId = "dck_lease_race_" + Guid.NewGuid().ToString("N");
                DockLeaseRegistry.Acquire(dockId);
                DockLeaseRegistry.BeforeZeroLeaseRemoval = (releasedDockId) =>
                {
                    if (releasedDockId == dockId) DockLeaseRegistry.Acquire(dockId);
                };
                try
                {
                    // The release observes zero; a second operation acquires before the entry is removed.
                    DockLeaseRegistry.Release(dockId);
                }
                finally
                {
                    DockLeaseRegistry.BeforeZeroLeaseRemoval = null;
                }

                try
                {
                    AssertTrue(DockLeaseRegistry.IsHeld(dockId), "The lease acquired during the release must still protect the dock");
                    AssertEqual(1, DockLeaseRegistry.LeaseCount(dockId), "Exactly the interleaved acquire must remain");
                }
                finally
                {
                    DockLeaseRegistry.Release(dockId);
                }

                AssertFalse(DockLeaseRegistry.IsHeld(dockId), "The last release must still remove the entry");
                return Task.CompletedTask;
            });

            await RunTest("ReclaimAsync defers while a definition-of-done gate holds the dock lease", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    LockingGitService git = new LockingGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string worktree = Path.Combine(settings.DocksDirectory, "leased-mission");
                    Directory.CreateDirectory(worktree);
                    await File.WriteAllTextAsync(Path.Combine(worktree, "sentinel.txt"), "gate still needs this").ConfigureAwait(false);

                    Vessel vessel = new Vessel("lease-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Dock dock = new Dock(vessel.Id)
                    {
                        WorktreePath = worktree,
                        BranchName = "armada/leased",
                        Active = true
                    };
                    dock = await testDb.Driver.Docks.CreateAsync(dock).ConfigureAwait(false);

                    // A queued definition-of-done gate holds the lease; reclamation must defer.
                    DockLeaseRegistry.Acquire(dock.Id);
                    try
                    {
                        await service.ReclaimAsync(dock.Id).ConfigureAwait(false);

                        Dock? reloaded = await testDb.Driver.Docks.ReadAsync(dock.Id).ConfigureAwait(false);
                        AssertNotNull(reloaded, "Dock should remain readable");
                        AssertTrue(reloaded!.Active, "A leased dock must not be reclaimed");
                        AssertTrue(File.Exists(Path.Combine(worktree, "sentinel.txt")),
                            "The worktree must survive while the gate lease is held");
                    }
                    finally
                    {
                        DockLeaseRegistry.Release(dock.Id);
                    }

                    // Once the gate releases the lease, reclamation proceeds normally.
                    await service.ReclaimAsync(dock.Id).ConfigureAwait(false);

                    Dock? afterRelease = await testDb.Driver.Docks.ReadAsync(dock.Id).ConfigureAwait(false);
                    AssertNotNull(afterRelease, "Dock should remain readable after release");
                    AssertFalse(afterRelease!.Active, "Dock must be reclaimable after the lease is released");
                }
            });

            await RunTest("ProvisionAsync provisions declared sibling repos at expected relative paths with branch-compatible refs", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    string dockBranch = "armada/captain-1/msn_one";
                    RecordingGitService git = new RecordingGitService();
                    git.ExistingBranches.Add(dockBranch);
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    List<SiblingRepo> siblings = new List<SiblingRepo>
                    {
                        new SiblingRepo
                        {
                            RepoUrl = "https://github.com/test/sibA.git",
                            RelativePath = "../SibA",
                            BranchStrategy = SiblingBranchStrategyEnum.MatchBranchElseDefault,
                            DefaultBranch = "main"
                        },
                        new SiblingRepo
                        {
                            RepoUrl = "https://github.com/test/sibB.git",
                            RelativePath = "../nested/SibB",
                            BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                            DefaultBranch = "develop"
                        }
                    };

                    Vessel vessel = new Vessel("sib-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("captain-1");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, dockBranch, "msn_one").ConfigureAwait(false);
                    AssertNotNull(dock, "Dock should be provisioned");

                    string expectedSibA = Path.GetFullPath(Path.Combine(dock!.WorktreePath!, "../SibA"));
                    string expectedSibB = Path.GetFullPath(Path.Combine(dock.WorktreePath!, "../nested/SibB"));

                    WorktreeCreation? sibA = git.CreatedWorktrees.FirstOrDefault(w => PathEquals(w.WorktreePath, expectedSibA));
                    WorktreeCreation? sibB = git.CreatedWorktrees.FirstOrDefault(w => PathEquals(w.WorktreePath, expectedSibB));

                    AssertNotNull(sibA, "Sibling A worktree should be provisioned at its declared relative path");
                    AssertNotNull(sibB, "Sibling B worktree should be provisioned at its declared relative path");
                    AssertEqual(dockBranch, sibA!.BranchName, "Sibling A (MatchBranchElseDefault) should track the matching dock branch");
                    AssertEqual("develop", sibB!.BranchName, "Sibling B (DefaultOnly) should use its declared default branch");
                    AssertEqual(3, git.CreatedWorktrees.Count, "Primary plus two sibling worktrees should be created");
                    AssertTrue(Directory.Exists(expectedSibA), "Sibling A directory should exist after provisioning");

                    WorktreeCreation? primary = git.CreatedWorktrees.FirstOrDefault(w => !PathEquals(w.WorktreePath, expectedSibA) && !PathEquals(w.WorktreePath, expectedSibB));
                    AssertNotNull(primary, "Primary worktree creation should be recorded");
                    AssertFalse(primary!.Detached, "Primary dock worktree must not be detached");
                    AssertTrue(sibA.Detached, "Sibling A worktree must be detached to avoid branch-collision with other docks");
                    AssertTrue(sibB.Detached, "Sibling B worktree must be detached to avoid branch-collision with other docks");

                    await service.ReclaimAsync(dock.Id).ConfigureAwait(false);
                    AssertFalse(Directory.Exists(expectedSibA), "Reclaim should tear down provisioned sibling worktrees");
                    AssertFalse(Directory.Exists(expectedSibB), "Reclaim should tear down nested sibling worktrees");
                }
            });

            await RunTest("ProvisionAsync skips failed sibling and returns valid primary dock", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    ThrowOnDetachedGitService git = new ThrowOnDetachedGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string repoPath = Path.Combine(settings.ReposDirectory, "fail-sib-vessel.git");
                    Directory.CreateDirectory(repoPath);

                    List<SiblingRepo> siblings = new List<SiblingRepo>
                    {
                        new SiblingRepo
                        {
                            RepoUrl = "https://github.com/test/fail-sib.git",
                            RelativePath = "../FailSib",
                            BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                            DefaultBranch = "main"
                        }
                    };

                    Vessel vessel = new Vessel("fail-sib-vessel", "https://github.com/test/fail-sib-vessel.git");
                    vessel.LocalPath = repoPath;
                    vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("fail-sib-captain");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/fail-sib/msn_fs", "msn_fs").ConfigureAwait(false);
                    AssertNotNull(dock, "ProvisionAsync must return a valid dock even when a sibling provisioning fails");
                    AssertNotNull(dock!.WorktreePath, "Primary dock worktree path must be set");
                    AssertTrue(Directory.Exists(dock.WorktreePath), "Primary dock worktree directory must exist");

                    // The failed sibling must not have produced a worktree creation record with detached=true.
                    AssertFalse(git.PrimaryWorktrees.Any(w => w.Detached), "Primary dock worktree must not be detached");
                    AssertEqual(1, git.PrimaryWorktrees.Count, "Exactly one non-detached (primary) worktree should be created");
                }
            });

            await RunTest("ProvisionAsync continues to next sibling after one sibling fails", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    // The first sibling worktree creation throws; the second must still be attempted.
                    PartialFailureGitService git = new PartialFailureGitService("FailSib");
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string repoPath = Path.Combine(settings.ReposDirectory, "multi-sib-vessel.git");
                    Directory.CreateDirectory(repoPath);

                    List<SiblingRepo> siblings = new List<SiblingRepo>
                    {
                        new SiblingRepo
                        {
                            RepoUrl = "https://github.com/test/fail-sib.git",
                            RelativePath = "../FailSib",
                            BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                            DefaultBranch = "main"
                        },
                        new SiblingRepo
                        {
                            RepoUrl = "https://github.com/test/good-sib.git",
                            RelativePath = "../GoodSib",
                            BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                            DefaultBranch = "main"
                        }
                    };

                    Vessel vessel = new Vessel("multi-sib-vessel", "https://github.com/test/multi-sib-vessel.git");
                    vessel.LocalPath = repoPath;
                    vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("multi-sib-captain");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/multi-sib/msn_ms", "msn_ms").ConfigureAwait(false);
                    AssertNotNull(dock, "ProvisionAsync must return a valid dock even when an earlier sibling fails");

                    string expectedGood = Path.GetFullPath(Path.Combine(dock!.WorktreePath!, "../GoodSib"));
                    WorktreeCreation? goodSib = git.CreatedWorktrees.FirstOrDefault(w => PathEquals(w.WorktreePath, expectedGood));
                    AssertNotNull(goodSib, "Sibling after the failing one must still be provisioned (loop continues past the failure)");
                    AssertTrue(goodSib!.Detached, "Recovered sibling worktree must still be detached");
                    AssertTrue(git.Failures >= 1, "The failing sibling must have raised at least one failure");
                }
            });

            await RunTest("ProvisionAsync aborts (returns null) when sibling provisioning is canceled", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    // Distinct from the ordinary warn-and-skip path: an OperationCanceledException raised
                    // while provisioning a sibling must propagate out of the per-sibling loop (not be
                    // swallowed), so ProvisionAsync's outer handler aborts and returns null.
                    CancelOnDetachedGitService git = new CancelOnDetachedGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string repoPath = Path.Combine(settings.ReposDirectory, "cancel-sib-vessel.git");
                    Directory.CreateDirectory(repoPath);

                    List<SiblingRepo> siblings = new List<SiblingRepo>
                    {
                        new SiblingRepo
                        {
                            RepoUrl = "https://github.com/test/cancel-sib.git",
                            RelativePath = "../CancelSib",
                            BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                            DefaultBranch = "main"
                        }
                    };

                    Vessel vessel = new Vessel("cancel-sib-vessel", "https://github.com/test/cancel-sib-vessel.git");
                    vessel.LocalPath = repoPath;
                    vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("cancel-sib-captain");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/cancel-sib/msn_cs", "msn_cs").ConfigureAwait(false);
                    AssertNull(dock, "Cancellation during sibling provisioning must abort the provision (return null), not warn-and-skip");
                    AssertTrue(git.DetachedAttempted, "The detached sibling creation should have been attempted before cancellation propagated");
                }
            });

            await RunTest("ProvisionAsync with no declared siblings creates exactly one worktree (single-repo vessels unaffected)", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    RecordingGitService git = new RecordingGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    Vessel vessel = new Vessel("plain-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("captain-1");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/captain-1/msn_one", "msn_one").ConfigureAwait(false);
                    AssertNotNull(dock, "Dock should be provisioned");

                    AssertEqual(1, git.CreatedWorktrees.Count, "Single-repo vessel should provision exactly one worktree");
                    AssertEqual(1, git.CloneBareCalls, "Single-repo vessel should clone only its own bare repo");
                    AssertEqual(0, git.BranchExistsCalls, "Single-repo vessel should not perform sibling branch-compat probes");
                }
            });

            await RunTest("ProvisionAsync copies extraction artifacts into sibling worktree when vessel WorkingDirectory is configured", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    string artifactSourceRoot = Path.Combine(Path.GetTempPath(), "armada_test_sibling_" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        // Arrange -- create source artifact tree that simulates a sibling extraction-artifact tree
                        string vinCatalogDir = Path.Combine(artifactSourceRoot, "output", "extracted-artifacts", "vin-catalog");
                        string meddutyDir = Path.Combine(artifactSourceRoot, "output", "extracted-artifacts", "medduty-kwp");
                        Directory.CreateDirectory(vinCatalogDir);
                        Directory.CreateDirectory(meddutyDir);
                        await File.WriteAllTextAsync(Path.Combine(vinCatalogDir, "catalog.json"), "{\"v\":1}").ConfigureAwait(false);
                        await File.WriteAllTextAsync(Path.Combine(meddutyDir, "data.bin"), "binary").ConfigureAwait(false);

                        string sourceIndex = Path.Combine(artifactSourceRoot, "index.json");
                        await File.WriteAllTextAsync(sourceIndex, "file artifact").ConfigureAwait(false);
                        DateTime sourceWrite = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
                        File.SetLastWriteTimeUtc(sourceIndex, sourceWrite);

                        // Register the sibling (ExampleSibling) vessel with a WorkingDirectory pointing at our temp tree
                        Vessel siblingVessel = new Vessel("ExampleSibling", "https://github.com/test/example-sibling.git");
                        siblingVessel.LocalPath = Path.Combine(settings.ReposDirectory, "ExampleSibling.git");
                        siblingVessel.WorkingDirectory = artifactSourceRoot;
                        siblingVessel = await testDb.Driver.Vessels.CreateAsync(siblingVessel).ConfigureAwait(false);

                        List<SiblingRepo> siblings = new List<SiblingRepo>
                        {
                            new SiblingRepo
                            {
                                VesselRef = siblingVessel.Id,
                                RepoUrl = "https://github.com/test/example-sibling.git",
                                RelativePath = "../ExampleSibling",
                                BranchStrategy = SiblingBranchStrategyEnum.MatchBranchElseDefault,
                                DefaultBranch = "main",
                                ExtractionArtifactPaths = new List<string> { Path.Combine("output", "extracted-artifacts"), "index.json" }
                            }
                        };

                        Vessel vessel = new Vessel("service-a", "https://github.com/test/service-a.git");
                        vessel.LocalPath = Path.Combine(settings.ReposDirectory, "service-a.git");
                        vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                        vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                        Captain captain = new Captain("captain-a");
                        captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                        RecordingGitService git = new RecordingGitService();
                        DockService service = new DockService(logging, testDb.Driver, settings, git);

                        using (ArmadaMetricsRecorder metrics = new ArmadaMetricsRecorder())
                        {
                            // Act
                            Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/captain-a/msn_art", "msn_art").ConfigureAwait(false);
                            AssertNotNull(dock, "Dock should be provisioned");

                            // Assert -- artifacts copied into the sibling worktree at the expected relative path
                            string siblingWorktree = Path.GetFullPath(Path.Combine(dock!.WorktreePath!, "../ExampleSibling"));
                            string expectedCatalog = Path.Combine(siblingWorktree, "output", "extracted-artifacts", "vin-catalog", "catalog.json");
                            string expectedMedduty = Path.Combine(siblingWorktree, "output", "extracted-artifacts", "medduty-kwp", "data.bin");
                            AssertTrue(File.Exists(expectedCatalog), "vin-catalog artifact should be copied into the sibling worktree");
                            AssertTrue(File.Exists(expectedMedduty), "medduty-kwp artifact should be copied into the sibling worktree");
                            string expectedIndex = Path.Combine(siblingWorktree, "index.json");
                            AssertTrue(File.Exists(expectedIndex), "the declared file artifact is copied into the dock sibling");
                            AssertEqual("file artifact", await File.ReadAllTextAsync(expectedIndex).ConfigureAwait(false), "the file artifact keeps its bytes");
                            DateTime copiedWrite = File.GetLastWriteTimeUtc(expectedIndex);
                            await service.ProvisionAsync(vessel, captain, "armada/captain-a/msn_art", "msn_art").ConfigureAwait(false);
                            AssertEqual(copiedWrite, File.GetLastWriteTimeUtc(expectedIndex), "An unchanged file is not rewritten on retry");
                            AssertEqual(2, metrics.Of("armada.dock.artifact_copy.seconds").Count(item => item.Has(ArmadaMetrics.TagOutcome, ArmadaMetrics.OutcomeCurrent)),
                                "The unchanged directory and file each record a current-copy skip");

                            await File.WriteAllTextAsync(sourceIndex, "changed file artifact").ConfigureAwait(false);
                            File.SetLastWriteTimeUtc(sourceIndex, sourceWrite.AddMinutes(1));
                            await service.ProvisionAsync(vessel, captain, "armada/captain-a/msn_art", "msn_art").ConfigureAwait(false);
                            AssertEqual("changed file artifact", await File.ReadAllTextAsync(expectedIndex).ConfigureAwait(false), "A changed file refreshes in the reused sibling");
                            AssertEqual(File.GetLastWriteTimeUtc(sourceIndex), File.GetLastWriteTimeUtc(expectedIndex), "The refreshed copy retains the source write time");
                            AssertTrue(metrics.Of("armada.dock.artifact_copy.seconds").Any(item => item.Has(ArmadaMetrics.TagOutcome, ArmadaMetrics.OutcomeRefreshed)),
                                "A file refresh is counted");
                            AssertFalse(Directory.EnumerateFileSystemEntries(siblingWorktree).Any(item => Path.GetFileName(item).StartsWith("index.json.refresh-", StringComparison.Ordinal)),
                                "The atomic refresh leaves no partial file");

                            // A real destination conflict must be visible on the dock, not only in logs.
                            File.Delete(expectedIndex);
                            Directory.CreateDirectory(expectedIndex);
                            await File.WriteAllTextAsync(Path.Combine(expectedIndex, "tracked.txt"), "preserve conflict").ConfigureAwait(false);
                            await File.WriteAllTextAsync(sourceIndex, "new source bytes").ConfigureAwait(false);
                            Dock? failedDock = await service.ProvisionAsync(vessel, captain, "armada/captain-a/msn_art", "msn_art").ConfigureAwait(false);
                            AssertNotNull(failedDock, "An optional artifact copy failure still returns its dock");
                            List<ArmadaEvent> failures = await testDb.Driver.Events.EnumerateByTypeAsync("dock.sibling_artifact_skipped", 50).ConfigureAwait(false);
                            AssertEqual(1, failures.Count, "A failed file copy is reported once for the dock");
                            string failureDetail = failures[0].Message + " " + failures[0].Payload;
                            AssertContains(failedDock!.Id, failureDetail, "The failed-copy event names its dock");
                            AssertContains("index.json", failureDetail, "The failed-copy event names its artifact");
                            AssertContains("copy failed", failureDetail, "The failed-copy event distinguishes failure from absence");
                            AssertEqual(1, metrics.Of("armada.dock.artifact_copy.seconds").Count(item => item.Has(ArmadaMetrics.TagOutcome, ArmadaMetrics.OutcomeFailure)),
                                "The failed file copy has one failure metric");
                            AssertEqual("preserve conflict", await File.ReadAllTextAsync(Path.Combine(expectedIndex, "tracked.txt")).ConfigureAwait(false), "Failure preserves the conflicting destination");
                            AssertEqual("new source bytes", await File.ReadAllTextAsync(sourceIndex).ConfigureAwait(false), "Failure never changes the host artifact");
                            AssertFalse(Directory.EnumerateFileSystemEntries(siblingWorktree).Any(item => Path.GetFileName(item).StartsWith("index.json.refresh-", StringComparison.Ordinal)),
                                "A failed atomic copy removes its staging file");
                        }
                    }
                    finally
                    {
                        if (Directory.Exists(artifactSourceRoot)) { try { Directory.Delete(artifactSourceRoot, true); } catch { } }
                        if (Directory.Exists(settings.DocksDirectory)) { try { Directory.Delete(settings.DocksDirectory, true); } catch { } }
                        if (Directory.Exists(settings.ReposDirectory)) { try { Directory.Delete(settings.ReposDirectory, true); } catch { } }
                        if (Directory.Exists(settings.LogDirectory)) { try { Directory.Delete(settings.LogDirectory, true); } catch { } }
                    }
                }
            });

            await RunTest("ProvisionAsync and ReclaimAsync emit the dock counters and the lock, checkout and artifact-copy durations", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    string artifactSourceRoot = Path.Combine(Path.GetTempPath(), "armada_test_sibling_" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        string catalogDir = Path.Combine(artifactSourceRoot, "output", "extracted-artifacts", "catalog");
                        Directory.CreateDirectory(catalogDir);
                        await File.WriteAllTextAsync(Path.Combine(catalogDir, "catalog.json"), "{\"v\":1}").ConfigureAwait(false);
                        await File.WriteAllTextAsync(Path.Combine(catalogDir, "data.bin"), "binary").ConfigureAwait(false);
                        long sourceBytes = 13;

                        Vessel siblingVessel = new Vessel("ExampleSibling", "https://github.com/test/example-sibling.git");
                        siblingVessel.LocalPath = Path.Combine(settings.ReposDirectory, "ExampleSibling.git");
                        siblingVessel.WorkingDirectory = artifactSourceRoot;
                        siblingVessel = await testDb.Driver.Vessels.CreateAsync(siblingVessel).ConfigureAwait(false);

                        List<SiblingRepo> siblings = new List<SiblingRepo>
                        {
                            new SiblingRepo
                            {
                                VesselRef = siblingVessel.Id,
                                RepoUrl = "https://github.com/test/example-sibling.git",
                                RelativePath = "../ExampleSibling",
                                BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                                DefaultBranch = "main",
                                ExtractionArtifactPaths = new List<string> { Path.Combine("output", "extracted-artifacts") }
                            }
                        };

                        Vessel vessel = new Vessel("metrics-vessel", "https://github.com/test/metrics-vessel.git");
                        vessel.LocalPath = Path.Combine(settings.ReposDirectory, "metrics-vessel.git");
                        vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                        vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                        Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("captain-metrics")).ConfigureAwait(false);
                        RecordingGitService git = new RecordingGitService();
                        DockService service = new DockService(logging, testDb.Driver, settings, git);

                        using (ArmadaMetricsRecorder metrics = new ArmadaMetricsRecorder())
                        {
                            Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/captain-metrics/msn_metrics", "msn_metrics").ConfigureAwait(false);
                            AssertNotNull(dock, "the dock is provisioned");
                            AssertTrue(metrics.Of("armada.docks.provisioned").Count >= 1, "a provisioned dock is counted");

                            List<RecordedMeasurement> lockWaits = metrics.Of("armada.git.repository_lock.wait.seconds");
                            AssertTrue(lockWaits.Any(m => m.Has(ArmadaMetrics.TagLock, ArmadaMetrics.LockDockProvision) && m.Has(ArmadaMetrics.TagOutcome, ArmadaMetrics.OutcomeAcquired)),
                                "the dock's own repository-lock wait is recorded");
                            AssertTrue(lockWaits.Any(m => m.Has(ArmadaMetrics.TagLock, ArmadaMetrics.LockSiblingProvision) && m.Has(ArmadaMetrics.TagOutcome, ArmadaMetrics.OutcomeAcquired)),
                                "the sibling repository-lock wait is recorded");

                            List<RecordedMeasurement> checkouts = metrics.Of("armada.dock.checkout.seconds");
                            AssertTrue(checkouts.Any(m => m.Has(ArmadaMetrics.TagKind, ArmadaMetrics.CheckoutPrimary) && m.Has(ArmadaMetrics.TagOutcome, ArmadaMetrics.OutcomeSuccess) && m.Has(ArmadaMetrics.TagRetried, "false")),
                                "the primary checkout is recorded as a success without a retry");
                            AssertTrue(checkouts.Any(m => m.Has(ArmadaMetrics.TagKind, ArmadaMetrics.CheckoutSibling) && m.Has(ArmadaMetrics.TagOutcome, ArmadaMetrics.OutcomeSuccess)),
                                "the sibling checkout is recorded as a success");

                            AssertTrue(metrics.Of("armada.dock.artifact_copy.seconds").Any(m => m.Has(ArmadaMetrics.TagOutcome, ArmadaMetrics.OutcomeCopied)),
                                "the first artifact copy is recorded as copied");
                            AssertTrue(metrics.Of("armada.dock.artifact_copy.bytes").Any(m => m.Has(ArmadaMetrics.TagOutcome, ArmadaMetrics.OutcomeCopied) && m.Value == sourceBytes),
                                "the copied bytes are the source tree's measured size");

                            await service.ReclaimAsync(dock!.Id).ConfigureAwait(false);
                            AssertTrue(metrics.Of("armada.docks.reclaimed").Count >= 1, "a reclaimed dock is counted");
                            int reclaimedOnce = metrics.Of("armada.docks.reclaimed").Count;
                            await service.ReclaimAsync(dock.Id).ConfigureAwait(false);
                            AssertEqual(reclaimedOnce, metrics.Of("armada.docks.reclaimed").Count, "reclaiming an inactive dock again counts nothing");
                        }
                    }
                    finally
                    {
                        if (Directory.Exists(artifactSourceRoot)) { try { Directory.Delete(artifactSourceRoot, true); } catch { } }
                        if (Directory.Exists(settings.DocksDirectory)) { try { Directory.Delete(settings.DocksDirectory, true); } catch { } }
                        if (Directory.Exists(settings.ReposDirectory)) { try { Directory.Delete(settings.ReposDirectory, true); } catch { } }
                        if (Directory.Exists(settings.LogDirectory)) { try { Directory.Delete(settings.LogDirectory, true); } catch { } }
                    }
                }
            });

            // The shared sibling worktree is reused by every later dock on the vessel. When the
            // source tree has grown since the first copy, the reuse must converge on the source;
            // a copy that stops at "already populated" keeps the first dock's subset for ever.
            await RunTest("ProvisionAsync gives a later dock the grown source tree in its own sibling copy and leaves the first dock's copy pinned", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    string artifactSourceRoot = Path.Combine(Path.GetTempPath(), "armada_test_sibling_" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        string firstAssembly = Path.Combine(artifactSourceRoot, "output", "extracted-artifacts", "Assembly.One");
                        Directory.CreateDirectory(firstAssembly);
                        await File.WriteAllTextAsync(Path.Combine(firstAssembly, "A.cs"), "class A { }").ConfigureAwait(false);

                        Vessel siblingVessel = new Vessel("ExampleSibling", "https://github.com/test/example-sibling.git");
                        siblingVessel.LocalPath = Path.Combine(settings.ReposDirectory, "ExampleSibling.git");
                        siblingVessel.WorkingDirectory = artifactSourceRoot;
                        siblingVessel = await testDb.Driver.Vessels.CreateAsync(siblingVessel).ConfigureAwait(false);

                        List<SiblingRepo> siblings = new List<SiblingRepo>
                        {
                            new SiblingRepo
                            {
                                VesselRef = siblingVessel.Id,
                                RepoUrl = "https://github.com/test/example-sibling.git",
                                RelativePath = "../ExampleSibling",
                                BranchStrategy = SiblingBranchStrategyEnum.MatchBranchElseDefault,
                                DefaultBranch = "main",
                                ExtractionArtifactPaths = new List<string> { Path.Combine("output", "extracted-artifacts") }
                            }
                        };

                        Vessel vessel = new Vessel("service-a", "https://github.com/test/service-a.git");
                        vessel.LocalPath = Path.Combine(settings.ReposDirectory, "service-a.git");
                        vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                        vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                        Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("captain-a")).ConfigureAwait(false);
                        RecordingGitService git = new RecordingGitService();
                        DockService service = new DockService(logging, testDb.Driver, settings, git);

                        Dock? first = await service.ProvisionAsync(vessel, captain, "armada/captain-a/msn_first", "msn_first").ConfigureAwait(false);
                        AssertNotNull(first, "First dock should be provisioned");
                        string siblingWorktree = Path.GetFullPath(Path.Combine(first!.WorktreePath!, "../ExampleSibling"));
                        string copiedFirst = Path.Combine(siblingWorktree, "output", "extracted-artifacts", "Assembly.One", "A.cs");
                        AssertTrue(File.Exists(copiedFirst), "The first dock copies the subset that exists at that time");

                        // The source grows after the first copy: a second assembly appears.
                        string secondAssembly = Path.Combine(artifactSourceRoot, "output", "extracted-artifacts", "Assembly.Two");
                        Directory.CreateDirectory(secondAssembly);
                        await File.WriteAllTextAsync(Path.Combine(secondAssembly, "B.cs"), "class B { }").ConfigureAwait(false);

                        Dock? second = await service.ProvisionAsync(vessel, captain, "armada/captain-a/msn_second", "msn_second").ConfigureAwait(false);
                        AssertNotNull(second, "Second dock should be provisioned");
                        string secondSiblingWorktree = Path.GetFullPath(Path.Combine(second!.WorktreePath!, "../ExampleSibling"));
                        AssertTrue(!String.Equals(siblingWorktree, secondSiblingWorktree, StringComparison.OrdinalIgnoreCase), "Each dock owns its sibling copy");
                        string copiedSecond = Path.Combine(secondSiblingWorktree, "output", "extracted-artifacts", "Assembly.Two", "B.cs");
                        AssertTrue(File.Exists(copiedSecond), "A later dock sees the grown source tree in its own copy");
                        AssertTrue(File.Exists(Path.Combine(secondSiblingWorktree, "output", "extracted-artifacts", "Assembly.One", "A.cs")), "The later copy carries every file the source has");
                        AssertTrue(File.Exists(copiedFirst), "The first dock keeps the copy it was provisioned against");
                        AssertFalse(Directory.Exists(Path.Combine(siblingWorktree, "output", "extracted-artifacts", "Assembly.Two")), "The first dock's copy is pinned: nothing moves under a dock that may be mid-gate");

                        // A retry of the first mission reuses its populated sibling and refreshes the
                        // stale artifact copy atomically.
                        Dock? retry = await service.ProvisionAsync(vessel, captain, "armada/captain-a/msn_first", "msn_first").ConfigureAwait(false);
                        AssertNotNull(retry, "Retry dock should be provisioned");
                        AssertTrue(File.Exists(Path.Combine(siblingWorktree, "output", "extracted-artifacts", "Assembly.Two", "B.cs")), "A retry refreshes its reused sibling copy to the grown source");
                        AssertTrue(File.Exists(copiedFirst), "The refresh keeps every file the source still has");
                        AssertTrue(!Directory.GetDirectories(Path.Combine(siblingWorktree, "output")).Any(d => d.Contains(".refresh-") || d.Contains(".stale-")),
                            "The atomic refresh leaves no staging or retired directory behind");
                    }
                    finally
                    {
                        if (Directory.Exists(artifactSourceRoot)) { try { Directory.Delete(artifactSourceRoot, true); } catch { } }
                        if (Directory.Exists(settings.DocksDirectory)) { try { Directory.Delete(settings.DocksDirectory, true); } catch { } }
                        if (Directory.Exists(settings.ReposDirectory)) { try { Directory.Delete(settings.ReposDirectory, true); } catch { } }
                        if (Directory.Exists(settings.LogDirectory)) { try { Directory.Delete(settings.LogDirectory, true); } catch { } }
                    }
                }
            });

            await RunTest("ProvisionAsync leaves a current sibling artifact copy untouched", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    string artifactSourceRoot = Path.Combine(Path.GetTempPath(), "armada_test_sibling_" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        string assembly = Path.Combine(artifactSourceRoot, "output", "extracted-artifacts", "Assembly.One");
                        Directory.CreateDirectory(assembly);
                        await File.WriteAllTextAsync(Path.Combine(assembly, "A.cs"), "class A { }").ConfigureAwait(false);

                        Vessel siblingVessel = new Vessel("ExampleSibling", "https://github.com/test/example-sibling.git");
                        siblingVessel.LocalPath = Path.Combine(settings.ReposDirectory, "ExampleSibling.git");
                        siblingVessel.WorkingDirectory = artifactSourceRoot;
                        siblingVessel = await testDb.Driver.Vessels.CreateAsync(siblingVessel).ConfigureAwait(false);

                        List<SiblingRepo> siblings = new List<SiblingRepo>
                        {
                            new SiblingRepo
                            {
                                VesselRef = siblingVessel.Id,
                                RepoUrl = "https://github.com/test/example-sibling.git",
                                RelativePath = "../ExampleSibling",
                                BranchStrategy = SiblingBranchStrategyEnum.MatchBranchElseDefault,
                                DefaultBranch = "main",
                                ExtractionArtifactPaths = new List<string> { Path.Combine("output", "extracted-artifacts") }
                            }
                        };

                        Vessel vessel = new Vessel("service-a", "https://github.com/test/service-a.git");
                        vessel.LocalPath = Path.Combine(settings.ReposDirectory, "service-a.git");
                        vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                        vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                        Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("captain-a")).ConfigureAwait(false);
                        RecordingGitService git = new RecordingGitService();
                        DockService service = new DockService(logging, testDb.Driver, settings, git);

                        Dock? first = await service.ProvisionAsync(vessel, captain, "armada/captain-a/msn_first", "msn_first").ConfigureAwait(false);
                        AssertNotNull(first, "First dock should be provisioned");
                        string siblingWorktree = Path.GetFullPath(Path.Combine(first!.WorktreePath!, "../ExampleSibling"));
                        string copied = Path.Combine(siblingWorktree, "output", "extracted-artifacts", "Assembly.One", "A.cs");
                        AssertTrue(File.Exists(copied), "The first dock copies the tree");
                        DateTime firstWrite = File.GetLastWriteTimeUtc(copied);
                        await Task.Delay(50).ConfigureAwait(false);

                        Dock? second = await service.ProvisionAsync(vessel, captain, "armada/captain-a/msn_second", "msn_second").ConfigureAwait(false);
                        AssertNotNull(second, "Second dock should be provisioned");
                        AssertEqual(firstWrite, File.GetLastWriteTimeUtc(copied), "A current copy must not be rewritten on reuse");
                    }
                    finally
                    {
                        if (Directory.Exists(artifactSourceRoot)) { try { Directory.Delete(artifactSourceRoot, true); } catch { } }
                        if (Directory.Exists(settings.DocksDirectory)) { try { Directory.Delete(settings.DocksDirectory, true); } catch { } }
                        if (Directory.Exists(settings.ReposDirectory)) { try { Directory.Delete(settings.ReposDirectory, true); } catch { } }
                        if (Directory.Exists(settings.LogDirectory)) { try { Directory.Delete(settings.LogDirectory, true); } catch { } }
                    }
                }
            });

            await RunTest("ProvisionAsync skips artifact copy when extraction source directory is absent", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    // Arrange -- WorkingDirectory exists but the artifact sub-path does NOT
                    string hostWorkDir = Path.Combine(Path.GetTempPath(), "armada_test_sibling_absent_" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        Directory.CreateDirectory(hostWorkDir);

                        Vessel siblingVessel = new Vessel("ExampleSiblingAbsent", "https://github.com/test/example-sibling.git");
                        siblingVessel.LocalPath = Path.Combine(settings.ReposDirectory, "ExampleSiblingAbsent.git");
                        siblingVessel.WorkingDirectory = hostWorkDir;
                        siblingVessel = await testDb.Driver.Vessels.CreateAsync(siblingVessel).ConfigureAwait(false);

                        List<SiblingRepo> siblings = new List<SiblingRepo>
                        {
                            new SiblingRepo
                            {
                                VesselRef = siblingVessel.Id,
                                RepoUrl = "https://github.com/test/example-sibling.git",
                                RelativePath = "../ExampleSiblingAbsent",
                                BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                                DefaultBranch = "main",
                                ExtractionArtifactPaths = new List<string> { Path.Combine("output", "extracted-artifacts"), "missing.json" }
                            }
                        };

                        Vessel vessel = new Vessel("service-a-absent", "https://github.com/test/service-a.git");
                        vessel.LocalPath = Path.Combine(settings.ReposDirectory, "service-a-absent.git");
                        vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                        vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                        Captain captain = new Captain("captain-absent");
                        captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                        RecordingGitService git = new RecordingGitService();
                        DockService service = new DockService(logging, testDb.Driver, settings, git);

                        using (ArmadaMetricsRecorder metrics = new ArmadaMetricsRecorder())
                        {
                            // Act -- should not throw; absent source is a clean skip
                            Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/captain-absent/msn_abs", "msn_abs").ConfigureAwait(false);
                            AssertNotNull(dock, "Dock should be provisioned even when artifact source is absent");

                            string siblingWorktree = Path.GetFullPath(Path.Combine(dock!.WorktreePath!, "../ExampleSiblingAbsent"));
                            string absentDest = Path.Combine(siblingWorktree, "output", "extracted-artifacts");
                            AssertFalse(Directory.Exists(absentDest), "Absent artifact source should not create a destination directory");
                            List<ArmadaEvent> skips = await testDb.Driver.Events.EnumerateByTypeAsync("dock.sibling_artifact_skipped", 50).ConfigureAwait(false);
                            AssertEqual(1, skips.Count, "All missing sibling artifacts are reported once for the dock");
                            string detail = skips[0].Message + " " + skips[0].Payload;
                            AssertContains(dock.Id, detail, "The event identifies the affected dock");
                            AssertContains("extracted-artifacts", detail, "The event names the absent directory");
                            AssertContains("missing.json", detail, "The event names the absent file");
                            AssertContains("absent", detail, "The event records the reason instead of a silent skip");
                            AssertEqual(2, metrics.Of("armada.dock.artifact_copy.seconds").Count(item => item.Has(ArmadaMetrics.TagOutcome, "skipped")),
                                "Every missing artifact records a skipped copy");
                        }
                    }
                    finally
                    {
                        if (Directory.Exists(hostWorkDir)) { try { Directory.Delete(hostWorkDir, true); } catch { } }
                        if (Directory.Exists(settings.DocksDirectory)) { try { Directory.Delete(settings.DocksDirectory, true); } catch { } }
                        if (Directory.Exists(settings.ReposDirectory)) { try { Directory.Delete(settings.ReposDirectory, true); } catch { } }
                        if (Directory.Exists(settings.LogDirectory)) { try { Directory.Delete(settings.LogDirectory, true); } catch { } }
                    }
                }
            });

            await RunTest("ProvisionAsync copies extraction artifacts when sibling vessel is referenced by name", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    string artifactSourceRoot = Path.Combine(Path.GetTempPath(), "armada_test_sibling_name_" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        string nestedFaultDir = Path.Combine(artifactSourceRoot, "output", "extracted-artifacts", "fault-descriptions", "nested");
                        Directory.CreateDirectory(nestedFaultDir);
                        string sourceFile = Path.Combine(nestedFaultDir, "fault.json");
                        await File.WriteAllTextAsync(sourceFile, "{\"fault\":123}").ConfigureAwait(false);

                        Vessel siblingVessel = new Vessel("ExampleSiblingByName", "https://github.com/test/example-sibling-name.git");
                        siblingVessel.LocalPath = Path.Combine(settings.ReposDirectory, "ExampleSiblingByName.git");
                        siblingVessel.WorkingDirectory = artifactSourceRoot;
                        siblingVessel = await testDb.Driver.Vessels.CreateAsync(siblingVessel).ConfigureAwait(false);

                        List<SiblingRepo> siblings = new List<SiblingRepo>
                        {
                            new SiblingRepo
                            {
                                VesselRef = siblingVessel.Name,
                                RepoUrl = "https://github.com/test/example-sibling-name.git",
                                RelativePath = "../ExampleSiblingByName",
                                BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                                DefaultBranch = "main",
                                ExtractionArtifactPaths = new List<string> { Path.Combine("output", "extracted-artifacts") }
                            }
                        };

                        Vessel vessel = new Vessel("service-a-name-ref", "https://github.com/test/service-a.git");
                        vessel.LocalPath = Path.Combine(settings.ReposDirectory, "service-a-name-ref.git");
                        vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                        vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                        Captain captain = new Captain("captain-name-ref");
                        captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                        RecordingGitService git = new RecordingGitService();
                        DockService service = new DockService(logging, testDb.Driver, settings, git);

                        Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/captain-name-ref/msn_art", "msn_art").ConfigureAwait(false);
                        AssertNotNull(dock, "Dock should be provisioned");

                        string siblingWorktree = Path.GetFullPath(Path.Combine(dock!.WorktreePath!, "../ExampleSiblingByName"));
                        string copiedFile = Path.Combine(siblingWorktree, "output", "extracted-artifacts", "fault-descriptions", "nested", "fault.json");
                        AssertTrue(File.Exists(copiedFile), "Nested artifact should be copied when VesselRef resolves by name");
                        AssertEqual("{\"fault\":123}", await File.ReadAllTextAsync(copiedFile).ConfigureAwait(false), "Copied artifact content should match the source file");
                    }
                    finally
                    {
                        if (Directory.Exists(artifactSourceRoot)) { try { Directory.Delete(artifactSourceRoot, true); } catch { } }
                        if (Directory.Exists(settings.DocksDirectory)) { try { Directory.Delete(settings.DocksDirectory, true); } catch { } }
                        if (Directory.Exists(settings.ReposDirectory)) { try { Directory.Delete(settings.ReposDirectory, true); } catch { } }
                        if (Directory.Exists(settings.LogDirectory)) { try { Directory.Delete(settings.LogDirectory, true); } catch { } }
                    }
                }
            });

            await RunTest("ProvisionAsync refuses to copy a sibling artifact through a linked directory in the sibling checkout", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    string root = Path.Combine(Path.GetTempPath(), "armada_test_artifact_guard_" + Guid.NewGuid().ToString("N"));
                    settings.DocksDirectory = Path.Combine(root, "docks");
                    settings.ReposDirectory = Path.Combine(root, "repos");
                    settings.LogDirectory = Path.Combine(root, "logs");
                    try
                    {
                        string external = Path.Combine(root, "external-target");
                        Directory.CreateDirectory(external);
                        File.WriteAllText(Path.Combine(external, "keep.txt"), "outside bytes");
                        // The source checkout holds the artifact; for the containment case it is also the tree
                        // the dock directory lives in, so the destination would land inside the source.
                        string hostWorkDir = Path.Combine(root, "host");
                        string sourceDir = Path.Combine(hostWorkDir, "output", "extracted-artifacts");
                        Directory.CreateDirectory(sourceDir);
                        File.WriteAllText(Path.Combine(sourceDir, "fault.json"), "{\"fault\":1}");

                        Vessel siblingVessel = new Vessel("ExampleSiblingGuarded", "https://github.com/test/example-sibling-guarded.git");
                        siblingVessel.LocalPath = Path.Combine(settings.ReposDirectory, "ExampleSiblingGuarded.git");
                        siblingVessel.WorkingDirectory = hostWorkDir;
                        siblingVessel = await testDb.Driver.Vessels.CreateAsync(siblingVessel).ConfigureAwait(false);

                        List<SiblingRepo> siblings = new List<SiblingRepo>
                        {
                            new SiblingRepo
                            {
                                VesselRef = siblingVessel.Id,
                                RepoUrl = "https://github.com/test/example-sibling-guarded.git",
                                RelativePath = "../ExampleSiblingGuarded",
                                BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                                DefaultBranch = "main",
                                ExtractionArtifactPaths = new List<string> { Path.Combine("output", "extracted-artifacts") }
                            }
                        };

                        Vessel vessel = new Vessel("service-a-guarded", "https://github.com/test/service-a.git");
                        vessel.LocalPath = Path.Combine(settings.ReposDirectory, "service-a-guarded.git");
                        vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                        vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                        Captain captain = new Captain("captain-guarded");
                        captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                        GitInfoGitService git = new LinkedArtifactParentGitService("ExampleSiblingGuarded", "output", external);
                        DockService service = new DockService(logging, testDb.Driver, settings, git);
                        Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/captain-guarded/msn_guard", "msn_guard").ConfigureAwait(false);
                        AssertNotNull(dock, "The dock is provisioned; a refused artifact is a recorded skip");

                        string siblingWorktree = Path.GetFullPath(Path.Combine(dock!.WorktreePath!, "../ExampleSiblingGuarded"));
                        AssertTrue(new DirectoryInfo(Path.Combine(siblingWorktree, "output")).LinkTarget != null, "The sibling checkout holds a linked directory");
                        AssertFalse(Directory.Exists(Path.Combine(external, "extracted-artifacts")), "No artifact is written through the linked directory");
                        AssertEqual(1, Directory.GetFileSystemEntries(external).Length, "The linked target keeps only its own content");
                        AssertEqual("outside bytes", File.ReadAllText(Path.Combine(external, "keep.txt")), "The linked target keeps its bytes");
                        string reason = "sibling_artifact_linked_destination";
                        AssertEqual("{\"fault\":1}", File.ReadAllText(Path.Combine(sourceDir, "fault.json")), "The source artifact keeps its bytes");
                        List<ArmadaEvent> skips = await testDb.Driver.Events.EnumerateByTypeAsync("dock.sibling_artifact_skipped", 50).ConfigureAwait(false);
                        AssertEqual(1, skips.Count, "The refused artifact is reported for the dock");
                        AssertContains(reason, skips[0].Message + " " + skips[0].Payload, "The event names why the destination was refused");
                    }
                    finally
                    {
                        if (Directory.Exists(root)) { try { Directory.Delete(root, true); } catch { } }
                    }
                }
            });

            await RunTest("ProvisionAsync refuses to copy a sibling artifact to a destination inside the source checkout", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    string root = Path.Combine(Path.GetTempPath(), "armada_test_artifact_guard_" + Guid.NewGuid().ToString("N"));
                    settings.DocksDirectory = Path.Combine(root, "docks");
                    settings.ReposDirectory = Path.Combine(root, "repos");
                    settings.LogDirectory = Path.Combine(root, "logs");
                    try
                    {
                        string external = Path.Combine(root, "external-target");
                        Directory.CreateDirectory(external);
                        File.WriteAllText(Path.Combine(external, "keep.txt"), "outside bytes");
                        // The source checkout holds the artifact; for the containment case it is also the tree
                        // the dock directory lives in, so the destination would land inside the source.
                        string hostWorkDir = root;
                        string sourceDir = Path.Combine(hostWorkDir, "output", "extracted-artifacts");
                        Directory.CreateDirectory(sourceDir);
                        File.WriteAllText(Path.Combine(sourceDir, "fault.json"), "{\"fault\":1}");

                        Vessel siblingVessel = new Vessel("ExampleSiblingGuarded", "https://github.com/test/example-sibling-guarded.git");
                        siblingVessel.LocalPath = Path.Combine(settings.ReposDirectory, "ExampleSiblingGuarded.git");
                        siblingVessel.WorkingDirectory = hostWorkDir;
                        siblingVessel = await testDb.Driver.Vessels.CreateAsync(siblingVessel).ConfigureAwait(false);

                        List<SiblingRepo> siblings = new List<SiblingRepo>
                        {
                            new SiblingRepo
                            {
                                VesselRef = siblingVessel.Id,
                                RepoUrl = "https://github.com/test/example-sibling-guarded.git",
                                RelativePath = "../ExampleSiblingGuarded",
                                BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                                DefaultBranch = "main",
                                ExtractionArtifactPaths = new List<string> { Path.Combine("output", "extracted-artifacts") }
                            }
                        };

                        Vessel vessel = new Vessel("service-a-guarded", "https://github.com/test/service-a.git");
                        vessel.LocalPath = Path.Combine(settings.ReposDirectory, "service-a-guarded.git");
                        vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                        vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                        Captain captain = new Captain("captain-guarded");
                        captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                        GitInfoGitService git = new GitInfoGitService();
                        DockService service = new DockService(logging, testDb.Driver, settings, git);
                        Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/captain-guarded/msn_guard", "msn_guard").ConfigureAwait(false);
                        AssertNotNull(dock, "The dock is provisioned; a refused artifact is a recorded skip");

                        string siblingWorktree = Path.GetFullPath(Path.Combine(dock!.WorktreePath!, "../ExampleSiblingGuarded"));
                        AssertFalse(Directory.Exists(Path.Combine(siblingWorktree, "output", "extracted-artifacts")),
                            "No artifact is copied to a destination inside the source checkout");
                        string reason = "sibling_artifact_destination_inside_source";
                        AssertEqual("{\"fault\":1}", File.ReadAllText(Path.Combine(sourceDir, "fault.json")), "The source artifact keeps its bytes");
                        List<ArmadaEvent> skips = await testDb.Driver.Events.EnumerateByTypeAsync("dock.sibling_artifact_skipped", 50).ConfigureAwait(false);
                        AssertEqual(1, skips.Count, "The refused artifact is reported for the dock");
                        AssertContains(reason, skips[0].Message + " " + skips[0].Payload, "The event names why the destination was refused");
                    }
                    finally
                    {
                        if (Directory.Exists(root)) { try { Directory.Delete(root, true); } catch { } }
                    }
                }
            });

            await RunTest("ProvisionAsync refuses to copy a sibling artifact to a destination that contains the source checkout", async () =>
            {
                string root = Path.Combine(Path.GetTempPath(), "armada_test_artifact_guard_" + Guid.NewGuid().ToString("N"));
                try
                {
                    ArmadaSettings settings = GuardedArtifactSettings(root);
                    // The source checkout lies inside the sibling worktree's artifact directory, so replacing that
                    // directory would delete the source checkout with it.
                    string siblingWorktree = GuardedSiblingWorktree(settings);
                    string hostWorkDir = Path.Combine(siblingWorktree, "output", "host");
                    string sourceFile = Path.Combine(hostWorkDir, "output", "fault.json");
                    GitInfoGitService git = new SiblingWorktreeHookGitService("ExampleSiblingGuarded", worktree =>
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(sourceFile)!);
                        File.WriteAllText(sourceFile, "{\"fault\":1}");
                    });
                    List<ArmadaEvent> skips = await ProvisionGuardedSiblingArtifactAsync(settings, hostWorkDir, "output", git).ConfigureAwait(false);

                    AssertEqual("{\"fault\":1}", File.ReadAllText(sourceFile), "The source checkout keeps its artifact");
                    AssertEqual(1, skips.Count, "The refused artifact is reported for the dock");
                    AssertContains("sibling_artifact_destination_inside_source", skips[0].Message + " " + skips[0].Payload,
                        "The event names why the destination was refused");
                }
                finally
                {
                    if (Directory.Exists(root)) { try { Directory.Delete(root, true); } catch { } }
                }
            });

            await RunTest("ProvisionAsync refuses to copy a sibling artifact when the sibling worktree root is a link into the source checkout", async () =>
            {
                string root = Path.Combine(Path.GetTempPath(), "armada_test_artifact_guard_" + Guid.NewGuid().ToString("N"));
                try
                {
                    ArmadaSettings settings = GuardedArtifactSettings(root);
                    string hostWorkDir = Path.Combine(root, "host");
                    string sourceDir = Path.Combine(hostWorkDir, "output", "extracted-artifacts");
                    Directory.CreateDirectory(sourceDir);
                    File.WriteAllText(Path.Combine(sourceDir, "fault.json"), "{\"fault\":1}");
                    // The worktree text path is outside the source checkout, but the root itself is a link into it,
                    // so every write under it lands in the source checkout.
                    GitInfoGitService git = new SiblingWorktreeHookGitService("ExampleSiblingGuarded", worktree =>
                    {
                        Directory.CreateDirectory(Path.Combine(hostWorkDir, ".git", "info"));
                        Directory.Delete(worktree, true);
                        Directory.CreateSymbolicLink(worktree, hostWorkDir);
                    });
                    List<ArmadaEvent> skips = await ProvisionGuardedSiblingArtifactAsync(settings, hostWorkDir,
                        Path.Combine("output", "extracted-artifacts"), git).ConfigureAwait(false);

                    AssertTrue(new DirectoryInfo(GuardedSiblingWorktree(settings)).LinkTarget != null, "The sibling worktree root is a link");
                    AssertEqual("{\"fault\":1}", File.ReadAllText(Path.Combine(sourceDir, "fault.json")), "The source artifact keeps its bytes");
                    AssertEqual(1, Directory.GetFileSystemEntries(sourceDir).Length, "Nothing is written into the source artifact directory");
                    AssertEqual(1, skips.Count, "The refused artifact is reported for the dock");
                    AssertContains("sibling_artifact_linked_destination", skips[0].Message + " " + skips[0].Payload,
                        "The event names why the destination was refused");
                }
                finally
                {
                    if (Directory.Exists(root)) { try { Directory.Delete(root, true); } catch { } }
                }
            });

            await RunTest("ProvisionAsync compares a sibling artifact destination with the source checkout using the host's letter-case rule", async () =>
            {
                string parent = Path.GetTempPath();
                string name = "armada_test_artifact_guard_" + Guid.NewGuid().ToString("N");
                string root = Path.Combine(parent, name);
                string caseVariantRoot = Path.Combine(parent, name.ToUpperInvariant());
                try
                {
                    // The source checkout is the test root; the docks directory names the same root in upper case.
                    string hostWorkDir = root;
                    string sourceDir = Path.Combine(hostWorkDir, "output", "extracted-artifacts");
                    Directory.CreateDirectory(sourceDir);
                    File.WriteAllText(Path.Combine(sourceDir, "fault.json"), "{\"fault\":1}");
                    ArmadaSettings settings = GuardedArtifactSettings(caseVariantRoot);
                    List<ArmadaEvent> skips = await ProvisionGuardedSiblingArtifactAsync(settings, hostWorkDir,
                        Path.Combine("output", "extracted-artifacts"), new GitInfoGitService()).ConfigureAwait(false);

                    string destination = Path.Combine(GuardedSiblingWorktree(settings), "output", "extracted-artifacts", "fault.json");
                    if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
                    {
                        // Windows and macOS file systems ignore case by default, so the destination is inside the source.
                        AssertEqual(1, skips.Count, "The refused artifact is reported for the dock");
                        AssertContains("sibling_artifact_destination_inside_source", skips[0].Message + " " + skips[0].Payload,
                            "A case-only spelling of the source checkout is refused");
                        AssertFalse(File.Exists(destination), "No artifact is copied into the source checkout");
                    }
                    else
                    {
                        // Linux compares case exactly, so the upper-case directory is a different tree and is copied.
                        AssertEqual(0, skips.Count, "A case-distinct destination on a case-sensitive host is not refused");
                        AssertEqual("{\"fault\":1}", File.ReadAllText(destination), "The artifact is copied to the case-distinct tree");
                    }
                    AssertEqual("{\"fault\":1}", File.ReadAllText(Path.Combine(sourceDir, "fault.json")), "The source artifact keeps its bytes");
                }
                finally
                {
                    if (Directory.Exists(root)) { try { Directory.Delete(root, true); } catch { } }
                    if (Directory.Exists(caseVariantRoot)) { try { Directory.Delete(caseVariantRoot, true); } catch { } }
                }
            });

            await RunTest("ProvisionAsync skips artifact copy when sibling WorkingDirectory is not configured", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    try
                    {
                        Vessel siblingVessel = new Vessel("ExampleSiblingNoWorkDir", "https://github.com/test/example-sibling-noworkdir.git");
                        siblingVessel.LocalPath = Path.Combine(settings.ReposDirectory, "ExampleSiblingNoWorkDir.git");
                        siblingVessel = await testDb.Driver.Vessels.CreateAsync(siblingVessel).ConfigureAwait(false);

                        List<SiblingRepo> siblings = new List<SiblingRepo>
                        {
                            new SiblingRepo
                            {
                                VesselRef = siblingVessel.Id,
                                RepoUrl = "https://github.com/test/example-sibling-noworkdir.git",
                                RelativePath = "../ExampleSiblingNoWorkDir",
                                BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                                DefaultBranch = "main",
                                ExtractionArtifactPaths = new List<string> { Path.Combine("output", "extracted-artifacts") }
                            }
                        };

                        Vessel vessel = new Vessel("service-a-noworkdir", "https://github.com/test/service-a.git");
                        vessel.LocalPath = Path.Combine(settings.ReposDirectory, "service-a-noworkdir.git");
                        vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                        vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                        Captain captain = new Captain("captain-noworkdir");
                        captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                        RecordingGitService git = new RecordingGitService();
                        DockService service = new DockService(logging, testDb.Driver, settings, git);

                        Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/captain-noworkdir/msn_art", "msn_art").ConfigureAwait(false);
                        AssertNotNull(dock, "Dock should be provisioned even when sibling WorkingDirectory is missing");

                        string siblingWorktree = Path.GetFullPath(Path.Combine(dock!.WorktreePath!, "../ExampleSiblingNoWorkDir"));
                        string artifactDest = Path.Combine(siblingWorktree, "output", "extracted-artifacts");
                        AssertTrue(Directory.Exists(siblingWorktree), "Sibling worktree should still be provisioned");
                        AssertFalse(Directory.Exists(artifactDest), "Missing WorkingDirectory should not create an artifact destination directory");
                    }
                    finally
                    {
                        if (Directory.Exists(settings.DocksDirectory)) { try { Directory.Delete(settings.DocksDirectory, true); } catch { } }
                        if (Directory.Exists(settings.ReposDirectory)) { try { Directory.Delete(settings.ReposDirectory, true); } catch { } }
                        if (Directory.Exists(settings.LogDirectory)) { try { Directory.Delete(settings.LogDirectory, true); } catch { } }
                    }
                }
            });

            await RunTest("ProvisionAsync with no declared siblings does not perform any artifact copies", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    RecordingGitService git = new RecordingGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    // A single-repo vessel (no SiblingRepos declared) -- artifact code path must never run
                    Vessel vessel = new Vessel("single-repo-vessel", "https://github.com/test/single.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("captain-single");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/captain-single/msn_single", "msn_single").ConfigureAwait(false);
                    AssertNotNull(dock, "Single-repo dock should be provisioned");

                    // Only the primary worktree should be created; no sibling or artifact work
                    AssertEqual(1, git.CreatedWorktrees.Count, "Single-repo vessel must provision exactly one worktree");
                    AssertEqual(0, git.BranchExistsCalls, "Single-repo vessel must not probe sibling branches");

                    string dockDir = dock!.WorktreePath!;
                    // No additional directories should appear alongside the dock
                    string parentDir = Path.GetFullPath(Path.Combine(dockDir, ".."));
                    string[] siblingDirs = Directory.GetDirectories(parentDir);
                    AssertTrue(siblingDirs.All(d => PathEquals(d, dockDir)), "No extra sibling directories should be created for single-repo vessels");
                }
            });

            await RunTest("ProvisionAsync sibling branch selection falls back to default when no matching branch exists", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_test_logs_" + Guid.NewGuid().ToString("N"));

                    string dockBranch = "armada/captain-1/msn_fallback";

                    // No matching branch in the sibling repo -> MatchBranchElseDefault falls back to default.
                    RecordingGitService gitAbsent = new RecordingGitService();
                    DockService serviceAbsent = new DockService(logging, testDb.Driver, settings, gitAbsent);

                    List<SiblingRepo> siblings = new List<SiblingRepo>
                    {
                        new SiblingRepo
                        {
                            RepoUrl = "https://github.com/test/sibC.git",
                            RelativePath = "../SibC",
                            BranchStrategy = SiblingBranchStrategyEnum.MatchBranchElseDefault,
                            DefaultBranch = "release/x"
                        }
                    };

                    Vessel vessel = new Vessel("fallback-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(settings.ReposDirectory, vessel.Name + ".git");
                    vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("captain-1");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dockAbsent = await serviceAbsent.ProvisionAsync(vessel, captain, dockBranch, "msn_fallback").ConfigureAwait(false);
                    AssertNotNull(dockAbsent, "Dock should be provisioned when no matching sibling branch exists");
                    string expectedSibC = Path.GetFullPath(Path.Combine(dockAbsent!.WorktreePath!, "../SibC"));
                    WorktreeCreation? absentCreation = gitAbsent.CreatedWorktrees.FirstOrDefault(w => PathEquals(w.WorktreePath, expectedSibC));
                    AssertNotNull(absentCreation, "Sibling C worktree should be provisioned");
                    AssertEqual("release/x", absentCreation!.BranchName, "Absent matching branch should fall back to the sibling default");

                    // Matching branch present -> MatchBranchElseDefault tracks the dock branch.
                    RecordingGitService gitPresent = new RecordingGitService();
                    gitPresent.ExistingBranches.Add(dockBranch);
                    DockService servicePresent = new DockService(logging, testDb.Driver, settings, gitPresent);

                    Captain captain2 = new Captain("captain-2");
                    captain2 = await testDb.Driver.Captains.CreateAsync(captain2).ConfigureAwait(false);

                    Dock? dockPresent = await servicePresent.ProvisionAsync(vessel, captain2, dockBranch, "msn_fallback2").ConfigureAwait(false);
                    AssertNotNull(dockPresent, "Dock should be provisioned when a matching sibling branch exists");
                    string expectedSibC2 = Path.GetFullPath(Path.Combine(dockPresent!.WorktreePath!, "../SibC"));
                    WorktreeCreation? presentCreation = gitPresent.CreatedWorktrees.FirstOrDefault(w => PathEquals(w.WorktreePath, expectedSibC2));
                    AssertNotNull(presentCreation, "Sibling C worktree should be provisioned");
                    AssertEqual(dockBranch, presentCreation!.BranchName, "Present matching branch should be tracked by the sibling");
                }
            });

            await RunTest("ProvisionAsync installs pre-commit and pre-push hooks in the bare repo hooks directory", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));

                    GitInfoGitService git = new GitInfoGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string repoPath = Path.Combine(settings.ReposDirectory, "hook-vessel.git");
                    // Create hooks directory so the fallback path is usable without a real git repo
                    Directory.CreateDirectory(Path.Combine(repoPath, "hooks"));

                    Vessel vessel = new Vessel("hook-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = repoPath;
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("hook-captain");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/captain/msn_hooks", "msn_hooks").ConfigureAwait(false);
                    AssertNotNull(dock, "Dock must be provisioned");

                    string preCommitPath = Path.Combine(repoPath, "hooks", "pre-commit");
                    string prePushPath = Path.Combine(repoPath, "hooks", "pre-push");

                    Assert(File.Exists(preCommitPath), "pre-commit hook must exist in the bare repo hooks directory");
                    Assert(File.Exists(prePushPath), "pre-push hook must exist in the bare repo hooks directory");

                    string preCommitContent = await File.ReadAllTextAsync(preCommitPath).ConfigureAwait(false);
                    string prePushContent = await File.ReadAllTextAsync(prePushPath).ConfigureAwait(false);

                    Assert(!preCommitContent.Contains("\r\n", StringComparison.Ordinal), "pre-commit hook must use LF-only line endings");
                    Assert(!prePushContent.Contains("\r\n", StringComparison.Ordinal), "pre-push hook must use LF-only line endings");
                    AssertContains("#!/bin/sh", preCommitContent, "pre-commit hook must be a sh script");
                    AssertContains("#!/bin/sh", prePushContent, "pre-push hook must be a sh script");
                    AssertContains("CLAUDE.md", preCommitContent, "pre-commit hook must reference CLAUDE.md protection");
                    AssertContains("CLAUDE.md", prePushContent, "pre-push hook must reference CLAUDE.md protection");
                    AssertContains("secret", preCommitContent, "pre-commit hook must include secret pattern scanning");
                    AssertContains("secret", prePushContent, "pre-push hook must include secret pattern scanning");
                    AssertContains("privateIdentifiers", preCommitContent, "pre-commit hook must handle private identifier section");
                    AssertContains("privateIdentifiers", prePushContent, "pre-push hook must handle private identifier section");
                }
            });

            await RunTest("ProvisionAsync writes non-tracked boundary config into dock .armada directory", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));

                    GitInfoGitService git = new GitInfoGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string repoPath = Path.Combine(settings.ReposDirectory, "boundary-vessel.git");
                    Directory.CreateDirectory(repoPath);

                    List<string> customPaths = new List<string> { "**/secrets.json" };
                    Vessel vessel = new Vessel("boundary-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = repoPath;
                    vessel.ProtectedPaths = customPaths;
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("boundary-captain");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/captain/msn_boundary", "msn_boundary").ConfigureAwait(false);
                    AssertNotNull(dock, "Dock must be provisioned");

                    string configPath = Path.Combine(dock!.WorktreePath!, ".armada", "boundary.json");
                    Assert(File.Exists(configPath), "boundary.json must exist in the dock .armada directory");

                    string configJson = await File.ReadAllTextAsync(configPath).ConfigureAwait(false);
                    AssertContains("protectedPaths", configJson, "boundary.json must contain protectedPaths");
                    AssertContains("CLAUDE.md", configJson, "boundary.json must include built-in CLAUDE.md protection");
                    AssertContains("secrets.json", configJson, "boundary.json must include vessel-configured protected path");
                    AssertContains("secretPatterns", configJson, "boundary.json must contain secretPatterns");
                    AssertContains("privateIdentifiers", configJson, "boundary.json must contain privateIdentifiers section");

                    // Verify excluded from git tracking via info/exclude
                    string excludePath = Path.Combine(dock.WorktreePath!, ".git", "info", "exclude");
                    if (File.Exists(excludePath))
                    {
                        string excludeContent = await File.ReadAllTextAsync(excludePath).ConfigureAwait(false);
                        AssertContains("boundary.json", excludeContent, "boundary.json must be listed in git info/exclude");
                    }
                }
            });

            await RunTest("ProvisionAsync populates private identifiers in boundary config for a public-classified vessel", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    // Classify the vessel as public and configure a private-identifier denylist.
                    settings.DockBoundary.PublicRepoPatterns = new List<string> { "github.com/acme" };
                    settings.DockBoundary.PrivateIdentifiers = new List<DockBoundaryPrivateIdentifierEntry>
                    {
                        new DockBoundaryPrivateIdentifierEntry { Label = "internal-org", Pattern = "ACME-INTERNAL-[0-9]+" }
                    };

                    GitInfoGitService git = new GitInfoGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string repoPath = Path.Combine(settings.ReposDirectory, "public-vessel.git");
                    Directory.CreateDirectory(repoPath);

                    Vessel vessel = new Vessel("public-vessel", "https://github.com/acme/repo.git");
                    vessel.LocalPath = repoPath;
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("public-captain");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/captain/msn_public", "msn_public").ConfigureAwait(false);
                    AssertNotNull(dock, "Dock must be provisioned");

                    string configPath = Path.Combine(dock!.WorktreePath!, ".armada", "boundary.json");
                    Assert(File.Exists(configPath), "boundary.json must exist for a public vessel");

                    string configJson = await File.ReadAllTextAsync(configPath).ConfigureAwait(false);
                    AssertContains("ACME-INTERNAL", configJson,
                        "boundary.json for a public vessel must carry the configured private-identifier pattern");
                }
            });

            await RunTest("ProvisionAsync omits private identifiers from boundary config for a non-public vessel", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    // The denylist is configured, but only "github.com/acme" vessels are public.
                    settings.DockBoundary.PublicRepoPatterns = new List<string> { "github.com/acme" };
                    settings.DockBoundary.PrivateIdentifiers = new List<DockBoundaryPrivateIdentifierEntry>
                    {
                        new DockBoundaryPrivateIdentifierEntry { Label = "internal-org", Pattern = "ACME-INTERNAL-[0-9]+" }
                    };

                    GitInfoGitService git = new GitInfoGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string repoPath = Path.Combine(settings.ReposDirectory, "private-vessel.git");
                    Directory.CreateDirectory(repoPath);

                    // Repo URL does not match any PublicRepoPatterns entry -> not classified public.
                    Vessel vessel = new Vessel("private-vessel", "https://github.com/private-org/repo.git");
                    vessel.LocalPath = repoPath;
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("private-captain");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/captain/msn_private", "msn_private").ConfigureAwait(false);
                    AssertNotNull(dock, "Dock must be provisioned");

                    string configPath = Path.Combine(dock!.WorktreePath!, ".armada", "boundary.json");
                    Assert(File.Exists(configPath), "boundary.json must exist for a non-public vessel");

                    string configJson = await File.ReadAllTextAsync(configPath).ConfigureAwait(false);
                    AssertContains("privateIdentifiers", configJson, "boundary.json must still carry the privateIdentifiers section");
                    AssertFalse(configJson.Contains("ACME-INTERNAL", StringComparison.Ordinal),
                        "Private-identifier patterns must not leak into a non-public vessel's boundary config");
                }
            });

            // The M1 fix routes secret/private-id patterns through .armada/boundary.patterns
            // (raw, un-JSON-escaped) instead of boundary.json, so the hook's grep -qE receives
            // single-backslash metacharacters. This regression guard runs unconditionally --
            // unlike DockBoundaryHookExecutionTests, which skips when sh.exe is unavailable --
            // so the core fix stays covered even on a minimal CI host without Git-for-Windows sh.
            await RunTest("ProvisionAsync writes boundary.patterns with raw single-backslash metacharacter secret patterns", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));

                    GitInfoGitService git = new GitInfoGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string repoPath = Path.Combine(settings.ReposDirectory, "patterns-vessel.git");
                    Directory.CreateDirectory(repoPath);

                    Vessel vessel = new Vessel("patterns-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = repoPath;
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain = new Captain("patterns-captain");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/captain/msn_patterns", "msn_patterns").ConfigureAwait(false);
                    AssertNotNull(dock, "Dock must be provisioned");

                    string patternsPath = Path.Combine(dock!.WorktreePath!, ".armada", "boundary.patterns");
                    Assert(File.Exists(patternsPath), "boundary.patterns must be written into the dock .armada directory");

                    string patternsContent = await File.ReadAllTextAsync(patternsPath).ConfigureAwait(false);
                    AssertContains("# secretPatterns", patternsContent, "boundary.patterns must carry the # secretPatterns header the hook parses");
                    AssertContains("# privateIdentifiers", patternsContent, "boundary.patterns must carry the # privateIdentifiers header even when empty");

                    // Crux of the M1 fix: metacharacters appear raw (single backslash) so grep -qE
                    // matches. The JSON-parse path doubled them to \\s / \\w and the hook never fired.
                    Assert(patternsContent.Contains(@"\s", StringComparison.Ordinal),
                        "boundary.patterns must contain a raw \\s metacharacter from the password/apikey patterns");
                    Assert(patternsContent.Contains(@"\w", StringComparison.Ordinal),
                        "boundary.patterns must contain a raw \\w metacharacter");
                    AssertFalse(patternsContent.Contains(@"\\s", StringComparison.Ordinal),
                        "boundary.patterns must NOT contain a JSON-escaped \\\\s -- that double-escape broke grep -qE");
                    AssertFalse(patternsContent.Contains(@"\\w", StringComparison.Ordinal),
                        "boundary.patterns must NOT contain a JSON-escaped \\\\w");
                    AssertContains("password", patternsContent, "boundary.patterns must include the CORE_RULE_5 password-literal pattern");

                    // boundary.patterns must never be committed by a captain.
                    string excludePath = Path.Combine(dock.WorktreePath!, ".git", "info", "exclude");
                    Assert(File.Exists(excludePath), "git info/exclude must exist after provisioning");
                    string excludeContent = await File.ReadAllTextAsync(excludePath).ConfigureAwait(false);
                    AssertContains("boundary.patterns", excludeContent, "boundary.patterns must be listed in git info/exclude");
                }
            });

            await RunTest("ProvisionAsync writes private-identifier patterns into boundary.patterns only for a public vessel", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    settings.DockBoundary.PublicRepoPatterns = new List<string> { "github.com/acme" };
                    settings.DockBoundary.PrivateIdentifiers = new List<DockBoundaryPrivateIdentifierEntry>
                    {
                        new DockBoundaryPrivateIdentifierEntry { Label = "internal-org", Pattern = @"ACME-\w{4,}" }
                    };

                    GitInfoGitService git = new GitInfoGitService();
                    DockService service = new DockService(logging, testDb.Driver, settings, git);

                    string publicRepoPath = Path.Combine(settings.ReposDirectory, "public-patterns.git");
                    string privateRepoPath = Path.Combine(settings.ReposDirectory, "private-patterns.git");
                    Directory.CreateDirectory(publicRepoPath);
                    Directory.CreateDirectory(privateRepoPath);

                    Vessel publicVessel = new Vessel("public-patterns", "https://github.com/acme/repo.git");
                    publicVessel.LocalPath = publicRepoPath;
                    publicVessel = await testDb.Driver.Vessels.CreateAsync(publicVessel).ConfigureAwait(false);

                    Vessel privateVessel = new Vessel("private-patterns", "https://github.com/private-org/repo.git");
                    privateVessel.LocalPath = privateRepoPath;
                    privateVessel = await testDb.Driver.Vessels.CreateAsync(privateVessel).ConfigureAwait(false);

                    Captain captain = new Captain("patterns-pub-captain");
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Dock? publicDock = await service.ProvisionAsync(publicVessel, captain, "armada/captain/msn_pub_pat", "msn_pub_pat").ConfigureAwait(false);
                    Dock? privateDock = await service.ProvisionAsync(privateVessel, captain, "armada/captain/msn_priv_pat", "msn_priv_pat").ConfigureAwait(false);
                    AssertNotNull(publicDock, "Public-vessel dock must be provisioned");
                    AssertNotNull(privateDock, "Private-vessel dock must be provisioned");

                    string publicPatterns = await File.ReadAllTextAsync(
                        Path.Combine(publicDock!.WorktreePath!, ".armada", "boundary.patterns")).ConfigureAwait(false);
                    string privatePatterns = await File.ReadAllTextAsync(
                        Path.Combine(privateDock!.WorktreePath!, ".armada", "boundary.patterns")).ConfigureAwait(false);

                    // Public vessel: the raw private-id pattern lands under the privateIdentifiers section.
                    AssertContains(@"ACME-\w{4,}", publicPatterns,
                        "Public vessel boundary.patterns must carry the raw private-identifier pattern");
                    int headerIndex = publicPatterns.IndexOf("# privateIdentifiers", StringComparison.Ordinal);
                    int patternIndex = publicPatterns.IndexOf(@"ACME-\w{4,}", StringComparison.Ordinal);
                    Assert(headerIndex >= 0 && patternIndex > headerIndex,
                        "Private-identifier pattern must appear after the # privateIdentifiers header so the hook routes it correctly");
                    AssertFalse(publicPatterns.Contains(@"ACME-\\w", StringComparison.Ordinal),
                        "Public vessel private-identifier pattern must stay raw (not JSON double-escaped)");

                    // Non-public vessel: the same denylist must not leak into its hook patterns.
                    AssertFalse(privatePatterns.Contains("ACME-", StringComparison.Ordinal),
                        "Non-public vessel boundary.patterns must omit configured private-identifier patterns");
                }
            });
        }

        private static bool PathEquals(string a, string b)
        {
            return String.Equals(
                Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }

        private static string MissionKeyOf(Dock dock)
        {
            return Path.GetFileName(Path.GetDirectoryName(dock.WorktreePath!))!;
        }

        private static async Task ReleaseDockCaptainAsync(TestDatabase testDb, Dock dock)
        {
            // A removal runs after the captain lets go of its dock; delete refuses a dock a captain still holds.
            Dock stored = (await testDb.Driver.Docks.ReadAsync(dock.Id).ConfigureAwait(false))!;
            stored.CaptainId = null;
            await testDb.Driver.Docks.UpdateAsync(stored).ConfigureAwait(false);
            dock.CaptainId = null;
        }

        // The file list ripgrep prints for a directory, or null when ripgrep is not installed on this host.
        private static async Task<string?> TryRunRipgrepFilesAsync(string workingDirectory)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = "rg",
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("--files");
            startInfo.ArgumentList.Add("--hidden");
            startInfo.ArgumentList.Add("--no-config");

            try
            {
                using (Process process = new Process { StartInfo = startInfo })
                {
                    process.Start();
                    string stdout = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
                    await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
                    await process.WaitForExitAsync().ConfigureAwait(false);
                    return stdout.Replace('\\', '/');
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }

        private static async Task<string> RunGitAsync(string workingDirectory, params string[] args)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            foreach (string arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            using Process process = new Process { StartInfo = startInfo };
            process.Start();

            string stdout = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            string stderr = await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
            await process.WaitForExitAsync().ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException("git " + String.Join(" ", args) + " failed (exit " + process.ExitCode + "): " + stderr.Trim());
            }

            return stdout;
        }

        private class LockingGitService : IGitService
        {
            private int _CurrentCreateCalls;
            public int MaxConcurrentCreateCalls { get; private set; }

            public Task CloneBareAsync(string repoUrl, string localPath, CancellationToken token = default)
            {
                Directory.CreateDirectory(localPath);
                return Task.CompletedTask;
            }

            public virtual async Task CreateWorktreeAsync(string repoPath, string worktreePath, string branchName, string baseBranch = "main", bool detached = false, CancellationToken token = default)
            {
                int current = Interlocked.Increment(ref _CurrentCreateCalls);
                if (current > MaxConcurrentCreateCalls)
                    MaxConcurrentCreateCalls = current;

                try
                {
                    Directory.CreateDirectory(worktreePath);
                    await Task.Delay(100, token).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref _CurrentCreateCalls);
                }
            }

            public Task RemoveWorktreeAsync(string worktreePath, CancellationToken token = default) => Task.CompletedTask;
            public Task FetchAsync(string repoPath, CancellationToken token = default) => Task.CompletedTask;
            public Task PushBranchAsync(string worktreePath, string remoteName = "origin", CancellationToken token = default) => Task.CompletedTask;
            public Task<string> CreatePullRequestAsync(string worktreePath, string title, string body, CancellationToken token = default) => Task.FromResult(String.Empty);
            public Task RepairWorktreeAsync(string worktreePath, CancellationToken token = default) => Task.CompletedTask;
            public Task<bool> IsRepositoryAsync(string path, CancellationToken token = default) => Task.FromResult(Directory.Exists(path));
            public Task DeleteLocalBranchAsync(string repoPath, string branchName, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "") => Task.CompletedTask;
            public Task DeleteRemoteBranchAsync(string repoPath, string branchName, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "") => Task.CompletedTask;
            public Task PushRefSpecAsync(string repoPath, string srcRef, string destRef, CancellationToken token = default) => Task.CompletedTask;
            public Task<string> GetRepositoryHeadRefAsync(string repoPath, CancellationToken token = default) => Task.FromResult("refs/heads/main");
            public Task SetRepositoryHeadAsync(string repoPath, string branchName, CancellationToken token = default) => Task.CompletedTask;
            public Task PruneWorktreesAsync(string repoPath, CancellationToken token = default) => Task.CompletedTask;
            public Task EnableAutoMergeAsync(string worktreePath, string prUrl, CancellationToken token = default) => Task.CompletedTask;
            public Task MergeBranchLocalAsync(string targetWorkDir, string sourceRepoPath, string branchName, string? targetBranch = null, string? commitMessage = null, CancellationToken token = default) => Task.CompletedTask;
            public Task PullAsync(string workingDirectory, CancellationToken token = default) => Task.CompletedTask;
            public Task PullFastForwardOnlyAsync(string workingDirectory, CancellationToken token = default) => Task.CompletedTask;
            public Task<string?> GetCurrentBranchAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult<string?>("main");
            public Task<bool> IsWorkingDirectoryCleanAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult(true);
            public Task<bool> HasUncommittedTrackedChangesAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult(false);
            public Task<string> DiffAsync(string worktreePath, string baseBranch = "main", CancellationToken token = default) => Task.FromResult(String.Empty);
            public string HeadCommit { get; set; } = "abc123";
            public Task<string?> GetHeadCommitHashAsync(string worktreePath, CancellationToken token = default) => Task.FromResult<string?>(HeadCommit);
            public Task<IReadOnlyList<string>> GetChangedFilesSinceAsync(string worktreePath, string startCommit, CancellationToken token = default) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            public Task<bool> IsPrMergedAsync(string workingDirectory, string prUrl, CancellationToken token = default) => Task.FromResult(false);
            public Task<bool> BranchExistsAsync(string repoPath, string branchName, CancellationToken token = default) => Task.FromResult(true);
            public Task<bool> EnsureLocalBranchAsync(string repoPath, string branchName, CancellationToken token = default) => Task.FromResult(true);
            public Task<bool> IsWorktreeRegisteredAsync(string repoPath, string worktreePath, CancellationToken token = default) => Task.FromResult(false);
            public Task<IReadOnlyList<string>> GetConflictedFilesAsync(string worktreePath, CancellationToken token = default)
                => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            public Task<int> GetCommitCountBetweenAsync(string repoPath, string fromRef, string toRef, CancellationToken token = default) => Task.FromResult(0);
            public Task SetHeadSymbolicRefAsync(string repoPath, string targetRef, CancellationToken token = default) => Task.CompletedTask;
        }

        private static async Task<OpenCodeTestConfig> ReadOpenCodeConfigAsync(string path)
        {
            string json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            OpenCodeTestConfig? config = JsonSerializer.Deserialize<OpenCodeTestConfig>(json);
            if (config == null)
            {
                throw new InvalidOperationException("Unable to deserialize OpenCode config at " + path);
            }

            return config;
        }

        private void AssertOpenCodeBareStringGrant(OpenCodeTestConfig config, string label)
        {
            // The builder now emits external_directory as the bare string "allow"
            // (opencode normalizes it to {"*":"allow"}), which dodges the broken
            // Windows path-glob matcher. The supplied roots no longer drive a path
            // map, so the seeded document is identical regardless of worktree,
            // sibling, or playbooks roots.
            AssertNotNull(config.Permission, label + " (permission block present)");
            AssertEqual("allow", config.Permission!.ExternalDirectory, label + " (external_directory bare string 'allow')");
        }

        private sealed class OpenCodeTestConfig
        {
            [JsonPropertyName("permission")]
            public OpenCodePermissionBlock? Permission { get; set; }
        }

        private sealed class OpenCodePermissionBlock
        {
            // external_directory is emitted as a BARE STRING ("allow"), normalized by
            // opencode to {"*":"allow"}. The prior path-keyed map shape was broken on
            // Windows (sst/opencode #11042/#7279/#20045), so the builder no longer emits
            // per-root grants; the supplied roots no longer influence this document.
            [JsonPropertyName("external_directory")]
            public string? ExternalDirectory { get; set; }
        }

        private static ArmadaSettings GuardedArtifactSettings(string root)
        {
            ArmadaSettings settings = new ArmadaSettings();
            settings.DocksDirectory = Path.Combine(root, "docks");
            settings.ReposDirectory = Path.Combine(root, "repos");
            settings.LogDirectory = Path.Combine(root, "logs");
            return settings;
        }

        private static string GuardedSiblingWorktree(ArmadaSettings settings)
        {
            return Path.GetFullPath(Path.Combine(settings.DocksDirectory, "service-a-guarded", "msn_guard", "ExampleSiblingGuarded"));
        }

        /// <summary>
        /// Provisions a dock whose one sibling declares one extraction artifact path, and returns the recorded
        /// artifact skip events.
        /// </summary>
        private static async Task<List<ArmadaEvent>> ProvisionGuardedSiblingArtifactAsync(ArmadaSettings settings, string hostWorkDir, string artifactPath, GitInfoGitService git)
        {
            using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
            {
                LoggingModule logging = new LoggingModule();
                logging.Settings.EnableConsole = false;

                Vessel siblingVessel = new Vessel("ExampleSiblingGuarded", "https://github.com/test/example-sibling-guarded.git");
                siblingVessel.LocalPath = Path.Combine(settings.ReposDirectory, "ExampleSiblingGuarded.git");
                siblingVessel.WorkingDirectory = hostWorkDir;
                siblingVessel = await testDb.Driver.Vessels.CreateAsync(siblingVessel).ConfigureAwait(false);

                List<SiblingRepo> siblings = new List<SiblingRepo>
                {
                    new SiblingRepo
                    {
                        VesselRef = siblingVessel.Id,
                        RepoUrl = "https://github.com/test/example-sibling-guarded.git",
                        RelativePath = "../ExampleSiblingGuarded",
                        BranchStrategy = SiblingBranchStrategyEnum.DefaultOnly,
                        DefaultBranch = "main",
                        ExtractionArtifactPaths = new List<string> { artifactPath }
                    }
                };

                Vessel vessel = new Vessel("service-a-guarded", "https://github.com/test/service-a.git");
                vessel.LocalPath = Path.Combine(settings.ReposDirectory, "service-a-guarded.git");
                vessel.SiblingRepos = JsonSerializer.Serialize(siblings);
                vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("captain-guarded")).ConfigureAwait(false);

                DockService service = new DockService(logging, testDb.Driver, settings, git);
                Dock? dock = await service.ProvisionAsync(vessel, captain, "armada/captain-guarded/msn_guard", "msn_guard").ConfigureAwait(false);
                if (dock == null) throw new InvalidOperationException("The dock was not provisioned; a refused artifact is a recorded skip.");
                if (!String.Equals(Path.GetFullPath(Path.Combine(dock.WorktreePath!, "../ExampleSiblingGuarded")), GuardedSiblingWorktree(settings), StringComparison.Ordinal))
                    throw new InvalidOperationException("The sibling worktree is not where the test expects it.");
                return await testDb.Driver.Events.EnumerateByTypeAsync("dock.sibling_artifact_skipped", 50).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Creates a named sibling checkout and then runs a callback on it, so a test can shape the checkout the way
        /// a misconfigured host would.
        /// </summary>
        private sealed class SiblingWorktreeHookGitService : GitInfoGitService
        {
            private readonly string _SiblingName;
            private readonly Action<string> _AfterCreate;

            public SiblingWorktreeHookGitService(string siblingName, Action<string> afterCreate)
            {
                _SiblingName = siblingName;
                _AfterCreate = afterCreate;
            }

            public override async Task CreateWorktreeAsync(string repoPath, string worktreePath, string branchName, string baseBranch = "main", bool detached = false, CancellationToken token = default)
            {
                await base.CreateWorktreeAsync(repoPath, worktreePath, branchName, baseBranch, detached, token).ConfigureAwait(false);
                if (String.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(worktreePath)), _SiblingName, StringComparison.Ordinal))
                    _AfterCreate(worktreePath);
            }
        }

        private class GitInfoGitService : LockingGitService
        {
            public override Task CreateWorktreeAsync(string repoPath, string worktreePath, string branchName, string baseBranch = "main", bool detached = false, CancellationToken token = default)
            {
                Directory.CreateDirectory(Path.Combine(worktreePath, ".git", "info"));
                return Task.CompletedTask;
            }
        }

        /// <summary>
        /// Creates a named sibling checkout whose tree holds a directory that is a symbolic link to another tree, as a
        /// tracked symlink in a real checkout would.
        /// </summary>
        private sealed class LinkedArtifactParentGitService : GitInfoGitService
        {
            private readonly string _SiblingName;
            private readonly string _LinkName;
            private readonly string _LinkTarget;

            public LinkedArtifactParentGitService(string siblingName, string linkName, string linkTarget)
            {
                _SiblingName = siblingName;
                _LinkName = linkName;
                _LinkTarget = linkTarget;
            }

            public override async Task CreateWorktreeAsync(string repoPath, string worktreePath, string branchName, string baseBranch = "main", bool detached = false, CancellationToken token = default)
            {
                await base.CreateWorktreeAsync(repoPath, worktreePath, branchName, baseBranch, detached, token).ConfigureAwait(false);
                if (String.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(worktreePath)), _SiblingName, StringComparison.Ordinal))
                    Directory.CreateSymbolicLink(Path.Combine(worktreePath, _LinkName), _LinkTarget);
            }
        }

        /// <summary>
        /// Holds each listed repository's own worktree creation until every listed repository has reached it.
        /// </summary>
        private sealed class BarrierGitService : GitInfoGitService
        {
            private readonly HashSet<string> _Waiting;
            private readonly TaskCompletionSource<bool> _AllArrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _Arrived;
            private readonly int _Expected;

            public BarrierGitService(IEnumerable<string> repoPaths)
            {
                _Waiting = new HashSet<string>(repoPaths.Select(p => Path.GetFullPath(p)), StringComparer.OrdinalIgnoreCase);
                _Expected = _Waiting.Count;
            }

            public bool BothArrived => _AllArrived.Task.IsCompletedSuccessfully;

            public override async Task CreateWorktreeAsync(string repoPath, string worktreePath, string branchName, string baseBranch = "main", bool detached = false, CancellationToken token = default)
            {
                bool wait;
                lock (_Waiting)
                {
                    wait = _Waiting.Remove(Path.GetFullPath(repoPath));
                }

                if (wait)
                {
                    if (Interlocked.Increment(ref _Arrived) == _Expected) _AllArrived.TrySetResult(true);
                    await Task.WhenAny(_AllArrived.Task, Task.Delay(TimeSpan.FromSeconds(10), token)).ConfigureAwait(false);
                }

                await base.CreateWorktreeAsync(repoPath, worktreePath, branchName, baseBranch, detached, token).ConfigureAwait(false);
            }
        }

        private sealed class PreseedOpenCodeGitService : GitInfoGitService
        {
            private readonly string _OpenCodeConfig;

            public PreseedOpenCodeGitService(string openCodeConfig)
            {
                _OpenCodeConfig = openCodeConfig ?? throw new ArgumentNullException(nameof(openCodeConfig));
            }

            public override async Task CreateWorktreeAsync(string repoPath, string worktreePath, string branchName, string baseBranch = "main", bool detached = false, CancellationToken token = default)
            {
                await base.CreateWorktreeAsync(repoPath, worktreePath, branchName, baseBranch, detached, token: token).ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(worktreePath, "opencode.json"), _OpenCodeConfig, token).ConfigureAwait(false);
            }
        }

        private class WorktreeCreation
        {
            public string RepoPath { get; set; } = String.Empty;
            public string WorktreePath { get; set; } = String.Empty;
            public string BranchName { get; set; } = String.Empty;
            public string BaseBranch { get; set; } = String.Empty;
            public bool Detached { get; set; }
        }

        private class RefSpecPush
        {
            public string RepoPath { get; set; } = String.Empty;
            public string SrcRef { get; set; } = String.Empty;
            public string DestRef { get; set; } = String.Empty;
        }

        private class RecordingGitService : IGitService
        {
            public List<WorktreeCreation> CreatedWorktrees { get; } = new List<WorktreeCreation>();
            public List<RefSpecPush> PushedRefSpecs { get; } = new List<RefSpecPush>();
            public HashSet<string> ExistingBranches { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public int CloneBareCalls { get; private set; }
            public int BranchExistsCalls { get; private set; }
            public string? RevisionShaResult { get; set; } = null;
            public Task<string?> GetRevisionShaAsync(string repoPath, string revision, CancellationToken token = default) => Task.FromResult(RevisionShaResult);

            public Task CloneBareAsync(string repoUrl, string localPath, CancellationToken token = default)
            {
                CloneBareCalls++;
                Directory.CreateDirectory(localPath);
                return Task.CompletedTask;
            }

            public Task CreateWorktreeAsync(string repoPath, string worktreePath, string branchName, string baseBranch = "main", bool detached = false, CancellationToken token = default)
            {
                CreatedWorktrees.Add(new WorktreeCreation
                {
                    RepoPath = repoPath,
                    WorktreePath = Path.GetFullPath(worktreePath),
                    BranchName = branchName,
                    BaseBranch = baseBranch,
                    Detached = detached
                });
                Directory.CreateDirectory(worktreePath);
                return Task.CompletedTask;
            }

            public Task RemoveWorktreeAsync(string worktreePath, CancellationToken token = default) => Task.CompletedTask;
            public Task FetchAsync(string repoPath, CancellationToken token = default) => Task.CompletedTask;
            public Task PushBranchAsync(string worktreePath, string remoteName = "origin", CancellationToken token = default) => Task.CompletedTask;
            public Task<string> CreatePullRequestAsync(string worktreePath, string title, string body, CancellationToken token = default) => Task.FromResult(String.Empty);
            public Task RepairWorktreeAsync(string worktreePath, CancellationToken token = default) => Task.CompletedTask;
            public Task<bool> IsRepositoryAsync(string path, CancellationToken token = default) => Task.FromResult(Directory.Exists(path));
            public Task DeleteLocalBranchAsync(string repoPath, string branchName, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "") => Task.CompletedTask;
            public Task DeleteRemoteBranchAsync(string repoPath, string branchName, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "") => Task.CompletedTask;
            public Task PushRefSpecAsync(string repoPath, string srcRef, string destRef, CancellationToken token = default)
            {
                PushedRefSpecs.Add(new RefSpecPush { RepoPath = repoPath, SrcRef = srcRef, DestRef = destRef });
                return Task.CompletedTask;
            }
            public List<RefSpecPush> CopiedRefs { get; } = new List<RefSpecPush>();
            public Task CopyRefAsync(string repoPath, string srcRef, string destRef, CancellationToken token = default)
            {
                CopiedRefs.Add(new RefSpecPush { RepoPath = repoPath, SrcRef = srcRef, DestRef = destRef });
                return Task.CompletedTask;
            }
            public Task<string> GetRepositoryHeadRefAsync(string repoPath, CancellationToken token = default) => Task.FromResult("refs/heads/main");
            public Task SetRepositoryHeadAsync(string repoPath, string branchName, CancellationToken token = default) => Task.CompletedTask;
            public Task PruneWorktreesAsync(string repoPath, CancellationToken token = default) => Task.CompletedTask;
            public Task EnableAutoMergeAsync(string worktreePath, string prUrl, CancellationToken token = default) => Task.CompletedTask;
            public Task MergeBranchLocalAsync(string targetWorkDir, string sourceRepoPath, string branchName, string? targetBranch = null, string? commitMessage = null, CancellationToken token = default) => Task.CompletedTask;
            public Task PullAsync(string workingDirectory, CancellationToken token = default) => Task.CompletedTask;
            public Task<string> DiffAsync(string worktreePath, string baseBranch = "main", CancellationToken token = default) => Task.FromResult(String.Empty);
            public Task<string?> GetHeadCommitHashAsync(string worktreePath, CancellationToken token = default) => Task.FromResult<string?>("abc123");
            public Task<IReadOnlyList<string>> GetChangedFilesSinceAsync(string worktreePath, string startCommit, CancellationToken token = default) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            public Task<bool> IsPrMergedAsync(string workingDirectory, string prUrl, CancellationToken token = default) => Task.FromResult(false);

            public Task<bool> BranchExistsAsync(string repoPath, string branchName, CancellationToken token = default)
            {
                BranchExistsCalls++;
                return Task.FromResult(ExistingBranches.Contains(branchName));
            }
            public Task<bool> EnsureLocalBranchAsync(string repoPath, string branchName, CancellationToken token = default) => Task.FromResult(true);
            public Task<bool> IsWorktreeRegisteredAsync(string repoPath, string worktreePath, CancellationToken token = default) => Task.FromResult(Directory.Exists(worktreePath));
            public Task PullFastForwardOnlyAsync(string workingDirectory, CancellationToken token = default) => Task.CompletedTask;
            public Task<string?> GetCurrentBranchAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult<string?>(null);
            public Task<bool> IsWorkingDirectoryCleanAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult(true);
            public Task<bool> HasUncommittedTrackedChangesAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult(false);
            public Task<IReadOnlyList<string>> GetConflictedFilesAsync(string worktreePath, CancellationToken token = default)
                => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            public Task<int> GetCommitCountBetweenAsync(string repoPath, string fromRef, string toRef, CancellationToken token = default) => Task.FromResult(0);
            public Task SetHeadSymbolicRefAsync(string repoPath, string targetRef, CancellationToken token = default) => Task.CompletedTask;
        }
        /// <summary>
        /// Git service that records primary (non-detached) worktree creations and throws for detached (sibling) ones.
        /// </summary>
        private class ThrowOnDetachedGitService : IGitService
        {
            public List<WorktreeCreation> PrimaryWorktrees { get; } = new List<WorktreeCreation>();

            public Task CloneBareAsync(string repoUrl, string localPath, CancellationToken token = default)
            {
                Directory.CreateDirectory(localPath);
                return Task.CompletedTask;
            }

            public Task CreateWorktreeAsync(string repoPath, string worktreePath, string branchName, string baseBranch = "main", bool detached = false, CancellationToken token = default)
            {
                if (detached)
                    throw new InvalidOperationException("Simulated sibling provisioning failure");
                PrimaryWorktrees.Add(new WorktreeCreation
                {
                    RepoPath = repoPath,
                    WorktreePath = Path.GetFullPath(worktreePath),
                    BranchName = branchName,
                    BaseBranch = baseBranch,
                    Detached = detached
                });
                Directory.CreateDirectory(Path.Combine(worktreePath, ".git", "info"));
                return Task.CompletedTask;
            }

            public Task RemoveWorktreeAsync(string worktreePath, CancellationToken token = default) => Task.CompletedTask;
            public Task FetchAsync(string repoPath, CancellationToken token = default) => Task.CompletedTask;
            public Task PushBranchAsync(string worktreePath, string remoteName = "origin", CancellationToken token = default) => Task.CompletedTask;
            public Task<string> CreatePullRequestAsync(string worktreePath, string title, string body, CancellationToken token = default) => Task.FromResult(String.Empty);
            public Task RepairWorktreeAsync(string worktreePath, CancellationToken token = default) => Task.CompletedTask;
            public Task<bool> IsRepositoryAsync(string path, CancellationToken token = default) => Task.FromResult(Directory.Exists(path));
            public Task DeleteLocalBranchAsync(string repoPath, string branchName, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "") => Task.CompletedTask;
            public Task DeleteRemoteBranchAsync(string repoPath, string branchName, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "") => Task.CompletedTask;
            public Task PushRefSpecAsync(string repoPath, string srcRef, string destRef, CancellationToken token = default) => Task.CompletedTask;
            public Task<string> GetRepositoryHeadRefAsync(string repoPath, CancellationToken token = default) => Task.FromResult("refs/heads/main");
            public Task SetRepositoryHeadAsync(string repoPath, string branchName, CancellationToken token = default) => Task.CompletedTask;
            public Task PruneWorktreesAsync(string repoPath, CancellationToken token = default) => Task.CompletedTask;
            public Task EnableAutoMergeAsync(string worktreePath, string prUrl, CancellationToken token = default) => Task.CompletedTask;
            public Task MergeBranchLocalAsync(string targetWorkDir, string sourceRepoPath, string branchName, string? targetBranch = null, string? commitMessage = null, CancellationToken token = default) => Task.CompletedTask;
            public Task PullAsync(string workingDirectory, CancellationToken token = default) => Task.CompletedTask;
            public Task PullFastForwardOnlyAsync(string workingDirectory, CancellationToken token = default) => Task.CompletedTask;
            public Task<string?> GetCurrentBranchAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult<string?>("main");
            public Task<bool> IsWorkingDirectoryCleanAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult(true);
            public Task<bool> HasUncommittedTrackedChangesAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult(false);
            public Task<string> DiffAsync(string worktreePath, string baseBranch = "main", CancellationToken token = default) => Task.FromResult(String.Empty);
            public Task<string?> GetHeadCommitHashAsync(string worktreePath, CancellationToken token = default) => Task.FromResult<string?>("abc123");
            public Task<IReadOnlyList<string>> GetChangedFilesSinceAsync(string worktreePath, string startCommit, CancellationToken token = default) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            public Task<bool> IsPrMergedAsync(string workingDirectory, string prUrl, CancellationToken token = default) => Task.FromResult(false);
            public Task<bool> BranchExistsAsync(string repoPath, string branchName, CancellationToken token = default) => Task.FromResult(true);
            public Task<bool> EnsureLocalBranchAsync(string repoPath, string branchName, CancellationToken token = default) => Task.FromResult(true);
            public Task<bool> IsWorktreeRegisteredAsync(string repoPath, string worktreePath, CancellationToken token = default) => Task.FromResult(false);
            public Task<IReadOnlyList<string>> GetConflictedFilesAsync(string worktreePath, CancellationToken token = default)
                => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            public Task<int> GetCommitCountBetweenAsync(string repoPath, string fromRef, string toRef, CancellationToken token = default) => Task.FromResult(0);
            public Task SetHeadSymbolicRefAsync(string repoPath, string targetRef, CancellationToken token = default) => Task.CompletedTask;
        }

        /// <summary>
        /// Git service that throws on the detached worktree creation whose path contains a marker
        /// substring, while recording every other (primary or recovered sibling) worktree creation.
        /// Used to prove the per-sibling loop continues past a failure to provision later siblings.
        /// </summary>
        private class PartialFailureGitService : IGitService
        {
            private readonly string _FailMarker;

            public PartialFailureGitService(string failMarker)
            {
                _FailMarker = failMarker ?? throw new ArgumentNullException(nameof(failMarker));
            }

            public List<WorktreeCreation> CreatedWorktrees { get; } = new List<WorktreeCreation>();
            public int Failures { get; private set; }

            public Task CloneBareAsync(string repoUrl, string localPath, CancellationToken token = default)
            {
                Directory.CreateDirectory(localPath);
                return Task.CompletedTask;
            }

            public Task CreateWorktreeAsync(string repoPath, string worktreePath, string branchName, string baseBranch = "main", bool detached = false, CancellationToken token = default)
            {
                if (detached && worktreePath.Contains(_FailMarker, StringComparison.OrdinalIgnoreCase))
                {
                    Failures++;
                    throw new InvalidOperationException("Simulated sibling provisioning failure for " + worktreePath);
                }

                CreatedWorktrees.Add(new WorktreeCreation
                {
                    RepoPath = repoPath,
                    WorktreePath = Path.GetFullPath(worktreePath),
                    BranchName = branchName,
                    BaseBranch = baseBranch,
                    Detached = detached
                });
                Directory.CreateDirectory(Path.Combine(worktreePath, ".git", "info"));
                return Task.CompletedTask;
            }

            public Task RemoveWorktreeAsync(string worktreePath, CancellationToken token = default) => Task.CompletedTask;
            public Task FetchAsync(string repoPath, CancellationToken token = default) => Task.CompletedTask;
            public Task PushBranchAsync(string worktreePath, string remoteName = "origin", CancellationToken token = default) => Task.CompletedTask;
            public Task<string> CreatePullRequestAsync(string worktreePath, string title, string body, CancellationToken token = default) => Task.FromResult(String.Empty);
            public Task RepairWorktreeAsync(string worktreePath, CancellationToken token = default) => Task.CompletedTask;
            public Task<bool> IsRepositoryAsync(string path, CancellationToken token = default) => Task.FromResult(Directory.Exists(path));
            public Task DeleteLocalBranchAsync(string repoPath, string branchName, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "") => Task.CompletedTask;
            public Task DeleteRemoteBranchAsync(string repoPath, string branchName, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "") => Task.CompletedTask;
            public Task PushRefSpecAsync(string repoPath, string srcRef, string destRef, CancellationToken token = default) => Task.CompletedTask;
            public Task<string> GetRepositoryHeadRefAsync(string repoPath, CancellationToken token = default) => Task.FromResult("refs/heads/main");
            public Task SetRepositoryHeadAsync(string repoPath, string branchName, CancellationToken token = default) => Task.CompletedTask;
            public Task PruneWorktreesAsync(string repoPath, CancellationToken token = default) => Task.CompletedTask;
            public Task EnableAutoMergeAsync(string worktreePath, string prUrl, CancellationToken token = default) => Task.CompletedTask;
            public Task MergeBranchLocalAsync(string targetWorkDir, string sourceRepoPath, string branchName, string? targetBranch = null, string? commitMessage = null, CancellationToken token = default) => Task.CompletedTask;
            public Task PullAsync(string workingDirectory, CancellationToken token = default) => Task.CompletedTask;
            public Task PullFastForwardOnlyAsync(string workingDirectory, CancellationToken token = default) => Task.CompletedTask;
            public Task<string?> GetCurrentBranchAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult<string?>("main");
            public Task<bool> IsWorkingDirectoryCleanAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult(true);
            public Task<bool> HasUncommittedTrackedChangesAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult(false);
            public Task<string> DiffAsync(string worktreePath, string baseBranch = "main", CancellationToken token = default) => Task.FromResult(String.Empty);
            public Task<string?> GetHeadCommitHashAsync(string worktreePath, CancellationToken token = default) => Task.FromResult<string?>("abc123");
            public Task<IReadOnlyList<string>> GetChangedFilesSinceAsync(string worktreePath, string startCommit, CancellationToken token = default) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            public Task<bool> IsPrMergedAsync(string workingDirectory, string prUrl, CancellationToken token = default) => Task.FromResult(false);
            public Task<bool> BranchExistsAsync(string repoPath, string branchName, CancellationToken token = default) => Task.FromResult(false);
            public Task<bool> EnsureLocalBranchAsync(string repoPath, string branchName, CancellationToken token = default) => Task.FromResult(true);
            public Task<bool> IsWorktreeRegisteredAsync(string repoPath, string worktreePath, CancellationToken token = default) => Task.FromResult(false);
            public Task<IReadOnlyList<string>> GetConflictedFilesAsync(string worktreePath, CancellationToken token = default)
                => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            public Task<int> GetCommitCountBetweenAsync(string repoPath, string fromRef, string toRef, CancellationToken token = default) => Task.FromResult(0);
            public Task SetHeadSymbolicRefAsync(string repoPath, string targetRef, CancellationToken token = default) => Task.CompletedTask;
        }

        /// <summary>
        /// Git service that raises OperationCanceledException on detached (sibling) worktree creation
        /// to prove that cancellation propagates out of the per-sibling loop rather than being
        /// swallowed by the ordinary warn-and-skip handler.
        /// </summary>
        private class CancelOnDetachedGitService : IGitService
        {
            public bool DetachedAttempted { get; private set; }

            public Task CloneBareAsync(string repoUrl, string localPath, CancellationToken token = default)
            {
                Directory.CreateDirectory(localPath);
                return Task.CompletedTask;
            }

            public Task CreateWorktreeAsync(string repoPath, string worktreePath, string branchName, string baseBranch = "main", bool detached = false, CancellationToken token = default)
            {
                if (detached)
                {
                    DetachedAttempted = true;
                    throw new OperationCanceledException("Simulated cancellation during sibling provisioning");
                }

                Directory.CreateDirectory(Path.Combine(worktreePath, ".git", "info"));
                return Task.CompletedTask;
            }

            public Task RemoveWorktreeAsync(string worktreePath, CancellationToken token = default) => Task.CompletedTask;
            public Task FetchAsync(string repoPath, CancellationToken token = default) => Task.CompletedTask;
            public Task PushBranchAsync(string worktreePath, string remoteName = "origin", CancellationToken token = default) => Task.CompletedTask;
            public Task<string> CreatePullRequestAsync(string worktreePath, string title, string body, CancellationToken token = default) => Task.FromResult(String.Empty);
            public Task RepairWorktreeAsync(string worktreePath, CancellationToken token = default) => Task.CompletedTask;
            public Task<bool> IsRepositoryAsync(string path, CancellationToken token = default) => Task.FromResult(Directory.Exists(path));
            public Task DeleteLocalBranchAsync(string repoPath, string branchName, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "") => Task.CompletedTask;
            public Task DeleteRemoteBranchAsync(string repoPath, string branchName, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "") => Task.CompletedTask;
            public Task PushRefSpecAsync(string repoPath, string srcRef, string destRef, CancellationToken token = default) => Task.CompletedTask;
            public Task<string> GetRepositoryHeadRefAsync(string repoPath, CancellationToken token = default) => Task.FromResult("refs/heads/main");
            public Task SetRepositoryHeadAsync(string repoPath, string branchName, CancellationToken token = default) => Task.CompletedTask;
            public Task PruneWorktreesAsync(string repoPath, CancellationToken token = default) => Task.CompletedTask;
            public Task EnableAutoMergeAsync(string worktreePath, string prUrl, CancellationToken token = default) => Task.CompletedTask;
            public Task MergeBranchLocalAsync(string targetWorkDir, string sourceRepoPath, string branchName, string? targetBranch = null, string? commitMessage = null, CancellationToken token = default) => Task.CompletedTask;
            public Task PullAsync(string workingDirectory, CancellationToken token = default) => Task.CompletedTask;
            public Task PullFastForwardOnlyAsync(string workingDirectory, CancellationToken token = default) => Task.CompletedTask;
            public Task<string?> GetCurrentBranchAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult<string?>("main");
            public Task<bool> IsWorkingDirectoryCleanAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult(true);
            public Task<bool> HasUncommittedTrackedChangesAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult(false);
            public Task<string> DiffAsync(string worktreePath, string baseBranch = "main", CancellationToken token = default) => Task.FromResult(String.Empty);
            public Task<string?> GetHeadCommitHashAsync(string worktreePath, CancellationToken token = default) => Task.FromResult<string?>("abc123");
            public Task<IReadOnlyList<string>> GetChangedFilesSinceAsync(string worktreePath, string startCommit, CancellationToken token = default) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            public Task<bool> IsPrMergedAsync(string workingDirectory, string prUrl, CancellationToken token = default) => Task.FromResult(false);
            public Task<bool> BranchExistsAsync(string repoPath, string branchName, CancellationToken token = default) => Task.FromResult(false);
            public Task<bool> EnsureLocalBranchAsync(string repoPath, string branchName, CancellationToken token = default) => Task.FromResult(true);
            public Task<bool> IsWorktreeRegisteredAsync(string repoPath, string worktreePath, CancellationToken token = default) => Task.FromResult(false);
            public Task<IReadOnlyList<string>> GetConflictedFilesAsync(string worktreePath, CancellationToken token = default)
                => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            public Task<int> GetCommitCountBetweenAsync(string repoPath, string fromRef, string toRef, CancellationToken token = default) => Task.FromResult(0);
            public Task SetHeadSymbolicRefAsync(string repoPath, string targetRef, CancellationToken token = default) => Task.CompletedTask;
        }
    }
}
