namespace Armada.Test.Unit.Suites.Services
{
    using System.Diagnostics;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Harbor;
    using Armada.Core.Models;
    using Armada.Test.Unit.TestHelpers;
    using Armada.Test.Common;
    using SyslogLogging;

    public class GitServiceTests : TestSuite
    {
        public override string Name => "Git Service";

        private GitService CreateService()
        {
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            return new GitService(logging);
        }

        protected override async Task RunTestsAsync()
        {
            await RunTest("GitRefWriteClassifier_LocksSharedRefWritesAndLeavesReadsAndDockCommitsUnlocked", () =>
            {
                AssertTrue(GitRefWriteClassifier.WritesSharedRefs(new[] { "fetch", "--all", "--prune" }), "fetch writes remote-tracking refs");
                AssertTrue(GitRefWriteClassifier.WritesSharedRefs(new[] { "push", "origin", "main" }), "push writes remote-tracking refs");
                AssertTrue(GitRefWriteClassifier.WritesSharedRefs(new[] { "-c", "core.quotepath=false", "update-ref", "refs/heads/x", "abc" }), "global options are skipped");
                AssertTrue(GitRefWriteClassifier.WritesSharedRefs(new[] { "worktree", "add", "/tmp/x" }), "worktree add registers a worktree");
                AssertTrue(GitRefWriteClassifier.WritesSharedRefs(new[] { "worktree", "lock", "/tmp/x" }), "worktree lock mutates worktree metadata");
                AssertTrue(GitRefWriteClassifier.WritesSharedRefs(new[] { "worktree", "unlock", "/tmp/x" }), "worktree unlock mutates worktree metadata");
                AssertTrue(GitRefWriteClassifier.WritesSharedRefs(new[] { "branch", "-D", "feature" }), "branch deletion writes a shared ref");
                AssertTrue(GitRefWriteClassifier.WritesSharedRefs(new[] { "checkout", "-b", "feature" }), "checkout -b creates a shared ref");
                AssertTrue(GitRefWriteClassifier.WritesSharedRefs(new[] { "symbolic-ref", "HEAD", "refs/heads/main" }), "symbolic-ref with two positionals writes a ref");
                AssertTrue(GitRefWriteClassifier.WritesSharedRefs(new[] { "symbolic-ref", "-d", "refs/heads/foo" }), "symbolic-ref -d deletes a ref");
                AssertFalse(GitRefWriteClassifier.WritesSharedRefs(new[] { "branch", "--list" }), "branch --list only reads");
                AssertFalse(GitRefWriteClassifier.WritesSharedRefs(new[] { "rev-parse", "HEAD" }), "rev-parse only reads");
                AssertFalse(GitRefWriteClassifier.WritesSharedRefs(new[] { "symbolic-ref", "--short", "HEAD" }), "symbolic-ref read is unlocked");
                AssertFalse(GitRefWriteClassifier.WritesSharedRefs(new[] { "commit", "-m", "x" }), "a commit moves only the dock's own branch");
                AssertFalse(GitRefWriteClassifier.WritesSharedRefs(new[] { "worktree", "list" }), "worktree list only reads");
                AssertFalse(GitRefWriteClassifier.WritesSharedRefs(Array.Empty<string>()), "no arguments run nothing");
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("SharedCloneLock_WaitTimeout_ThrowsANamedTimeoutAndKeysIgnoreTrailingSeparators", async () =>
            {
                SharedCloneLock locks = new SharedCloneLock();
                locks.WaitTimeout = TimeSpan.FromSeconds(1);
                string clone = Path.Combine(Path.GetTempPath(), "armada-clone-lock-" + Guid.NewGuid().ToString("N"));
                AssertEqual(SharedCloneLock.NormalizeKey(clone), SharedCloneLock.NormalizeKey(clone + Path.DirectorySeparatorChar));
                using (SharedCloneLockHandle held = await locks.AcquireAsync(clone, "git fetch").ConfigureAwait(false))
                {
                    AssertTrue(locks.IsHeld(clone + Path.DirectorySeparatorChar));
                    SharedCloneLockTimeoutException? timeout = null;
                    try
                    {
                        using (SharedCloneLockHandle second = await locks.AcquireAsync(clone, "git push").ConfigureAwait(false)) { }
                    }
                    catch (SharedCloneLockTimeoutException ex)
                    {
                        timeout = ex;
                    }

                    AssertNotNull(timeout, "a second command on a held clone waits, then fails with a named timeout");
                    AssertEqual("git push", timeout!.Operation);
                    AssertContains("shared clone", timeout.Message);
                }

                AssertFalse(locks.IsHeld(clone), "disposing the handle releases the clone");
                ArgumentOutOfRangeException? range = null;
                try { locks.WaitTimeout = TimeSpan.FromMilliseconds(10); }
                catch (ArgumentOutOfRangeException ex) { range = ex; }
                AssertNotNull(range, "a wait below one second is refused");
            }).ConfigureAwait(false);

            await RunTest("SharedCloneLock_LandingTargetKey_SeparatesHostsClonesAndBranches", async () =>
            {
                string clone = Path.Combine(Path.GetTempPath(), "armada-target-key-" + Guid.NewGuid().ToString("N"));
                string key = SharedCloneLock.LandingTargetKey("admiral", clone, "main");
                AssertEqual(key, SharedCloneLock.LandingTargetKey(null, clone + Path.DirectorySeparatorChar, "main"), "one clone and branch share one key");
                AssertNotEqual(key, SharedCloneLock.LandingTargetKey("admiral", clone, "release"), "another branch is another key");
                AssertNotEqual(key, SharedCloneLock.LandingTargetKey("harbor:runner-a", clone, "main"), "another host is another key");

                SharedCloneLock locks = new SharedCloneLock();
                SharedCloneLockHandle first = await locks.AcquireLandingTargetAsync(key).ConfigureAwait(false);
                Task<SharedCloneLockHandle> second = locks.AcquireLandingTargetAsync(key);
                await Task.Delay(100).ConfigureAwait(false);
                AssertFalse(second.IsCompleted, "a second landing into the same clone and branch waits");
                using (SharedCloneLockHandle other = await locks.AcquireLandingTargetAsync(SharedCloneLock.LandingTargetKey("admiral", clone, "release")).ConfigureAwait(false))
                {
                    AssertTrue(locks.IsLandingTargetHeld(key));
                }

                first.Dispose();
                using (SharedCloneLockHandle handed = await second.ConfigureAwait(false))
                {
                    AssertTrue(locks.IsLandingTargetHeld(key), "the waiting landing holds the target once the first releases it");
                }

                AssertFalse(locks.IsLandingTargetHeld(key));
            }).ConfigureAwait(false);

            await RunTest("GitService_RefWritingCommandWaitsForTheSharedCloneLockWhileReadsDoNot", async () =>
            {
                string root = Path.Combine(Path.GetTempPath(), "armada-clone-lock-git-" + Guid.NewGuid().ToString("N"));
                string origin = Path.Combine(root, "origin");
                string bare = Path.Combine(root, "clone.git");
                string dock = Path.Combine(root, "dock");
                try
                {
                    await SeedOriginAsync(origin).ConfigureAwait(false);
                    GitService service = CreateService();
                    SharedCloneLock locks = new SharedCloneLock();
                    service.CloneLock = locks;
                    await service.CloneBareAsync(origin, bare).ConfigureAwait(false);
                    await RunGitAsync(bare, "worktree", "add", "--detach", dock, "main").ConfigureAwait(false);

                    string bareKey = SharedCloneLock.NormalizeKey(await SharedCloneLock.ResolveClonePathAsync(bare).ConfigureAwait(false));
                    string dockKey = SharedCloneLock.NormalizeKey(await SharedCloneLock.ResolveClonePathAsync(dock).ConfigureAwait(false));
                    AssertEqual(bareKey, dockKey, "a dock and its bare clone resolve to one clone lock");

                    Task refresh;
                    using (SharedCloneLockHandle held = await locks.AcquireAsync(bareKey, "test").ConfigureAwait(false))
                    {
                        refresh = service.RefreshRemoteTrackingBranchAsync(dock, "main");
                        string? head = await service.GetHeadCommitHashAsync(dock).ConfigureAwait(false);
                        AssertFalse(String.IsNullOrWhiteSpace(head), "a read runs while another command holds the clone");
                        await Task.Delay(300).ConfigureAwait(false);
                        AssertFalse(refresh.IsCompleted, "a fetch from a dock waits while the clone lock is held");
                    }

                    await refresh.ConfigureAwait(false);
                    AssertFalse(locks.IsHeld(bareKey), "the fetch releases the clone when it ends");
                }
                finally
                {
                    if (Directory.Exists(root)) Directory.Delete(root, true);
                }
            }).ConfigureAwait(false);

            await RunTest("TargetBranchFetch_FetchesOnlyTheTargetBranchAndFallsBackToTheFullFetch", async () =>
            {
                string root = Path.Combine(Path.GetTempPath(), "armada-target-fetch-" + Guid.NewGuid().ToString("N"));
                string origin = Path.Combine(root, "origin");
                string bare = Path.Combine(root, "clone.git");
                try
                {
                    await SeedOriginAsync(origin).ConfigureAwait(false);
                    await RunGitAsync(origin, "branch", "sibling", "main").ConfigureAwait(false);
                    GitService service = CreateService();
                    service.CloneLock = new SharedCloneLock();
                    await service.CloneBareAsync(origin, bare).ConfigureAwait(false);
                    await service.FetchAsync(bare).ConfigureAwait(false);
                    string siblingBefore = (await RunGitAsync(bare, "rev-parse", "refs/remotes/origin/sibling").ConfigureAwait(false)).Trim();

                    await CommitAsync(origin, "main", "main.txt").ConfigureAwait(false);
                    await CommitAsync(origin, "sibling", "sibling.txt").ConfigureAwait(false);
                    string mainTip = (await RunGitAsync(origin, "rev-parse", "main").ConfigureAwait(false)).Trim();
                    string siblingTip = (await RunGitAsync(origin, "rev-parse", "sibling").ConfigureAwait(false)).Trim();

                    bool narrow = await TargetBranchFetch.FetchAsync(service, bare, "main").ConfigureAwait(false);
                    AssertTrue(narrow, "a known target branch is fetched alone");
                    AssertEqual(mainTip, (await RunGitAsync(bare, "rev-parse", "refs/remotes/origin/main").ConfigureAwait(false)).Trim());
                    AssertEqual(siblingBefore, (await RunGitAsync(bare, "rev-parse", "refs/remotes/origin/sibling").ConfigureAwait(false)).Trim(),
                        "another vessel's branch on the same clone is not rewritten");

                    bool missing = await TargetBranchFetch.FetchAsync(service, bare, "no-such-branch").ConfigureAwait(false);
                    AssertFalse(missing, "a branch the narrow fetch cannot read falls back to the full fetch");
                    AssertEqual(siblingTip, (await RunGitAsync(bare, "rev-parse", "refs/remotes/origin/sibling").ConfigureAwait(false)).Trim(),
                        "the full fetch fallback refreshes every branch");
                    AssertFalse(await TargetBranchFetch.FetchAsync(service, bare, null).ConfigureAwait(false), "an unknown target runs the full fetch");
                }
                finally
                {
                    if (Directory.Exists(root)) Directory.Delete(root, true);
                }
            }).ConfigureAwait(false);

            await RunTest("CreatePullRequestAsync_WithExplicitBase_PassesTheTargetBranchToTheConfiguredService", async () =>
            {
                string repository = Path.Combine(Path.GetTempPath(), "armada-pr-base-" + Guid.NewGuid().ToString("N"));
                try
                {
                    SeedTemplateRepository(repository);
                    await RunGitAsync(repository, "remote", "add", "origin", "https://github.com/armada-tests/pr-base.git").ConfigureAwait(false);
                    CapturingPullRequestService pullRequests = new CapturingPullRequestService();
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;
                    GitService service = new GitService(logging, (platform, workingDirectory) =>
                    {
                        AssertEqual(PullRequestPlatform.GitHub, platform);
                        AssertEqual(repository, workingDirectory);
                        return pullRequests;
                    });

                    string url = await service.CreatePullRequestAsync(repository, "chained mission", "details", "feature/accepted-base").ConfigureAwait(false);

                    AssertEqual("https://example.invalid/pr/1", url);
                    AssertEqual("main", pullRequests.Branch);
                    AssertEqual("feature/accepted-base", pullRequests.BaseBranch);
                    AssertEqual("chained mission", pullRequests.Title);
                    AssertEqual("details", pullRequests.Body);

                    await RunGitAsync(repository, "checkout", "--detach", "HEAD").ConfigureAwait(false);
                    await service.CreatePullRequestAsync(repository, "detached integration", "details", "armada/mission/123", "feature/accepted-base").ConfigureAwait(false);
                    AssertEqual("armada/mission/123", pullRequests.Branch, "a detached integration checkout uses the durable mission branch as its PR head");
                    AssertEqual("feature/accepted-base", pullRequests.BaseBranch);
                }
                finally
                {
                    if (Directory.Exists(repository)) Directory.Delete(repository, true);
                }
            }).ConfigureAwait(false);

            await RunTest("HostAwareGitService_CreatePullRequestAsync_ForwardsTheExplicitBaseAsTypedHarborInput", async () =>
            {
                RecordingHarborGit harbor = new RecordingHarborGit();
                HostAwareGitService service = new HostAwareGitService(CreateService(), harbor);
                string address = HarborCheckoutAddress.ForDock("dck_0123456789abcdef0123456789abcdef");

                string url = await service.CreatePullRequestAsync(address, "chained mission", "details", "armada/mission/123", "feature/accepted-base").ConfigureAwait(false);

                AssertEqual("https://example.invalid/pr/2", url);
                AssertEqual(HarborGitOperationEnum.CreatePullRequest, harbor.Request?.Operation);
                AssertEqual("armada/mission/123", harbor.Request?.BranchName);
                AssertEqual("feature/accepted-base", harbor.Request?.BaseBranch);
                AssertEqual("chained mission", harbor.Request?.Title);
                AssertEqual("details", harbor.Request?.Body);
            }).ConfigureAwait(false);

            foreach (bool acknowledged in new[] { true, false })
            {
                await RunTest("HostAwareGitService merge policy requires Harbor acknowledgement_" + acknowledged, async () =>
                {
                    RecordingHarborGit harbor = new RecordingHarborGit { MergeAcknowledged = acknowledged };
                    HostAwareGitService service = new HostAwareGitService(CreateService(), harbor);
                    string address = HarborCheckoutAddress.ForDock("dck_0123456789abcdef0123456789abcdef");
                    List<string> paths = new List<string>();
                    InvalidOperationException? failure = null;
                    try
                    {
                        await service.MergeBranchLocalWithPolicyAsync(address, address + "/repository", "mission-docs",
                            null, null, false, paths.Add).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException ex) { failure = ex; }
                    AssertEqual(false, harbor.Request!.AutoResolveAddOnlyMarkdown, "disabled policy crosses the host boundary");
                    if (acknowledged)
                    {
                        AssertNull(failure);
                        AssertEqual(0, paths.Count, "disabled policy returns no resolved path");
                    }
                    else
                    {
                        AssertNotNull(failure, "an older runner cannot silently ignore the policy");
                        AssertContains("harbor_markdown_policy_unacknowledged", failure!.Message);
                        AssertEqual(0, paths.Count, "unacknowledged paths are not recorded as resolved");
                    }
                }).ConfigureAwait(false);
            }

            await RunTest("Ref deletion refuses recovery and user branches before git runs", async () =>
            {
                GitService service = CreateService();
                foreach (string reference in new[] { "recover/accepted", "refs/heads/recover/accepted", "main", "feature/user", "armada-foreign/x" })
                {
                    foreach (int operation in new[] { 0, 1, 2, 3 })
                    {
                        string reason = String.Empty;
                        try
                        {
                            if (operation == 0) await service.DeleteLocalBranchAsync("/nonexistent", reference).ConfigureAwait(false);
                            else if (operation == 1) await service.DeleteRemoteBranchAsync("/nonexistent", reference).ConfigureAwait(false);
                            else if (operation == 2) await service.DeleteRefIfAtAsync("/nonexistent", reference, new string('a', 40)).ConfigureAwait(false);
                            else await service.DeleteRemoteRefIfAtAsync("/nonexistent", "origin", reference, new string('a', 40)).ConfigureAwait(false);
                        }
                        catch (InvalidOperationException ex) { reason = ex.Message; }
                        AssertContains("ref_delete_unmanaged:", reason);
                        AssertContains(reference, reason);
                    }
                }
            });

            await RunTest("Managed ref deletions record their caller and clones enable reflogs", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;
                    GitService service = new GitService(logging, database: testDb.Driver);
                    IGitService branches = service;
                    IBranchInventory refs = service;
                    string directory = Path.Combine(Path.GetTempPath(), "armada-ref-audit-" + Guid.NewGuid().ToString("N"));
                    string bare = directory + ".git";
                    try
                    {
                        Directory.CreateDirectory(directory);
                        await RunGitAsync(directory, "init", "-b", "main");
                        await RunGitAsync(directory, "config", "user.name", "Armada Tests");
                        await RunGitAsync(directory, "config", "user.email", "armada-tests@example.com");
                        await File.WriteAllTextAsync(Path.Combine(directory, "proof.txt"), "proof");
                        await RunGitAsync(directory, "add", "proof.txt");
                        await RunGitAsync(directory, "commit", "-m", "Initial");
                        await service.CloneBareAsync(directory, bare).ConfigureAwait(false);
                        AssertEqual("true", (await RunGitAsync(bare, "config", "--get", "core.logAllRefUpdates")).Trim());
                        await RunGitAsync(bare, "branch", "armada/test/finished", "main");
                        await branches.DeleteLocalBranchAsync(bare, "armada/test/finished").ConfigureAwait(false);
                        string sha = (await RunGitAsync(bare, "rev-parse", "main")).Trim();
                        await RunGitAsync(bare, "update-ref", "refs/armada/missions/test", sha);
                        await refs.DeleteRefIfAtAsync(bare, "refs/armada/missions/test", sha).ConfigureAwait(false);
                        List<ArmadaEvent> events = await testDb.Driver.Events.EnumerateByTypeAsync("git.ref_deleted", 20).ConfigureAwait(false);
                        AssertEqual(2, events.Count);
                        AssertTrue(events.All(item => (item.Message ?? String.Empty).Contains(nameof(RunTestsAsync))));
                        AssertTrue(events.Any(item => (item.Message ?? String.Empty).Contains("armada/test/finished")));
                        AssertTrue(events.Any(item => (item.Message ?? String.Empty).Contains("refs/armada/missions/test")));
                    }
                    finally
                    {
                        if (Directory.Exists(directory)) Directory.Delete(directory, true);
                        if (Directory.Exists(bare)) Directory.Delete(bare, true);
                    }
                }
            });

            await RunTest("Raw worktree ref deletion has durable attributed evidence and collection is idempotent", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string root = Path.Combine(Path.GetTempPath(), "armada-raw-ref-" + Guid.NewGuid().ToString("N"));
                    string bare = root + ".git";
                    string worktree = root + "-dock";
                    try
                    {
                        Directory.CreateDirectory(root);
                        await RunGitAsync(root, "init", "-b", "main");
                        await RunGitAsync(root, "config", "user.name", "Armada Tests");
                        await RunGitAsync(root, "config", "user.email", "armada-tests@example.com");
                        await RunGitAsync(root, "commit", "--allow-empty", "-m", "Initial");
                        await CreateService().CloneBareAsync(root, bare);
                        await RunGitAsync(bare, "worktree", "add", "--detach", worktree, "main");
                        Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("Audit Example", "https://example.com/repo.git") { LocalPath = bare });
                        Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("Audit Example"));
                        Mission mission = new Mission("Audit example") { VesselId = vessel.Id, CaptainId = captain.Id };
                        mission = await testDb.Driver.Missions.CreateAsync(mission);
                        await GitRefAuditService.InstallAsync(bare);
                        await GitRefAuditService.SetContextAsync(worktree, mission.Id, captain.Id);
                        string sha = (await RunGitAsync(root, "rev-parse", "HEAD")).Trim();
                        await RunGitAsync(worktree, "branch", "recover/example", sha);
                        bool failedDelete = false;
                        try { await RunGitAsync(worktree, "update-ref", "-d", "refs/heads/recover/example", new string('f', 40)); }
                        catch (InvalidOperationException) { failedDelete = true; }
                        AssertTrue(failedDelete, "A mismatched expected tip must refuse deletion");
                        AssertEqual(0, Directory.GetFiles(Path.Combine(bare, "armada-ref-audit"), "*.ready").Length);
                        await RunGitAsync(worktree, "branch", "-D", "recover/example");
                        string spool = Path.Combine(bare, "armada-ref-audit");
                        string[] pending = Directory.GetFiles(spool, "*.ready").Where(path => !path.EndsWith(".present.ready", StringComparison.Ordinal)).ToArray();
                        AssertEqual(1, pending.Length, "Only the committed deletion is a deletion witness");
                        byte[] durable = await File.ReadAllBytesAsync(pending[0]);
                        LoggingModule logging = new LoggingModule();
                        logging.Settings.EnableConsole = false;
                        GitRefAuditService collector = new GitRefAuditService(testDb.Driver, new Armada.Core.Settings.ArmadaSettings(), logging);
                        await File.WriteAllTextAsync(Path.Combine(spool, "invalid.ready"), "invalid record");
                        await collector.SweepAsync();
                        AssertTrue(File.Exists(Path.Combine(spool, "invalid.ready.rejected")), "A bad record is retained without blocking valid records");
                        List<ArmadaEvent> events = await testDb.Driver.Events.EnumerateByTypeAsync("git.ref_deleted", 20);
                        AssertEqual(1, events.Count);
                        AssertEqual("refs/heads/recover/example", events[0].EntityId);
                        AssertEqual(mission.Id, events[0].MissionId);
                        AssertEqual(captain.Id, events[0].CaptainId);
                        AssertContains(sha, events[0].Payload!);
                        AssertContains("git_reference_transaction", events[0].Payload!);
                        // Reproduce a restart after DB commit but before removal of the spool file.
                        await File.WriteAllBytesAsync(pending[0], durable);
                        await collector.SweepAsync();
                        AssertEqual(1, (await testDb.Driver.Events.EnumerateByTypeAsync("git.ref_deleted", 20)).Count);
                        AssertEqual(0, Directory.GetFiles(spool, "*.ready").Length);
                        // Bare/operator commands have OS attribution, never a fabricated captain.
                        await RunGitAsync(bare, "branch", "recover/operator", sha);
                        await RunGitAsync(bare, "branch", "-D", "recover/operator");
                        await collector.SweepAsync();
                        events = await testDb.Driver.Events.EnumerateByTypeAsync("git.ref_deleted", 20);
                        ArmadaEvent operatorEvent = events.Single(item => item.EntityId == "refs/heads/recover/operator");
                        AssertNull(operatorEvent.MissionId);
                        AssertContains("no verified mission attribution", operatorEvent.Message);
                        await RunGitAsync(bare, "branch", "recover/packed", sha);
                        await RunGitAsync(bare, "pack-refs", "--all");
                        await collector.SweepAsync();
                        AssertEqual(2, (await testDb.Driver.Events.EnumerateByTypeAsync("git.ref_deleted", 20)).Count,
                            "Packing refs removes loose storage, not the logical refs");
                        await RunGitAsync(bare, "branch", "-D", "recover/packed");
                        await collector.SweepAsync();
                        events = await testDb.Driver.Events.EnumerateByTypeAsync("git.ref_deleted", 20);
                        AssertEqual(3, events.Count);
                        AssertTrue(events.Any(item => item.EntityId == "refs/heads/recover/packed"));
                        // An operator-owned hook must remain byte-for-byte intact.
                        string hook = Path.Combine(bare, "hooks", "reference-transaction");
                        await File.WriteAllTextAsync(hook, "#!/bin/sh\nexit 0\n");
                        bool refused = false;
                        try { await GitRefAuditService.InstallAsync(bare); }
                        catch (InvalidOperationException ex) { refused = ex.Message.Contains("ref_audit_hook_conflict"); }
                        AssertTrue(refused);
                        AssertEqual("#!/bin/sh\nexit 0\n", await File.ReadAllTextAsync(hook));
                    }
                    finally
                    {
                        if (Directory.Exists(worktree)) Directory.Delete(worktree, true);
                        if (Directory.Exists(bare)) Directory.Delete(bare, true);
                        if (Directory.Exists(root)) Directory.Delete(root, true);
                    }
                }
            });

            await RunTest("ListBranchesAsync reports metadata and preserves refs", async () =>
            {
                GitService service = CreateService();
                string directory = Path.Combine(Path.GetTempPath(), "armada-branches-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(directory);
                    await RunGitAsync(directory, "init", "-b", "main");
                    await RunGitAsync(directory, "config", "user.name", "Armada Tests");
                    await RunGitAsync(directory, "config", "user.email", "armada-tests@example.com");
                    await File.WriteAllTextAsync(Path.Combine(directory, "main.txt"), "main\n");
                    await RunGitAsync(directory, "add", "main.txt");
                    await RunGitAsync(directory, "commit", "-m", "Main commit");
                    await RunGitAsync(directory, "checkout", "-b", "feature/inspection");
                    await File.WriteAllTextAsync(Path.Combine(directory, "feature.txt"), "feature\n");
                    await RunGitAsync(directory, "add", "feature.txt");
                    await RunGitAsync(directory, "commit", "-m", "Feature inspection commit");
                    await RunGitAsync(directory, "checkout", "main");
                    await RunGitAsync(directory, "tag", "feature/inspection");
                    string refsBefore = await RunGitAsync(directory, "show-ref");

                    System.Collections.Generic.IReadOnlyList<Armada.Core.Models.BranchInfo> branches =
                        await service.ListBranchesAsync(directory, "main");
                    string refsAfter = await RunGitAsync(directory, "show-ref");
                    string currentBranch = (await RunGitAsync(directory, "symbolic-ref", "--short", "HEAD")).Trim();

                    AssertEqual(refsBefore, refsAfter, "Branch inspection must not change refs");
                    AssertEqual("main", currentBranch, "Branch inspection must not change HEAD");
                    AssertEqual(2, branches.Count, "Both local branches must be returned");
                    AssertEqual("main", branches[0].Name, "Default branch must sort first");
                    AssertTrue(branches[0].IsDefault, "Default branch marker");
                    AssertTrue(branches[0].IsCurrent, "Current branch marker");
                    AssertEqual(0, branches[0].Ahead, "Default branch ahead count");
                    AssertEqual(0, branches[0].Behind, "Default branch behind count");
                    AssertEqual("feature/inspection", branches[1].Name, "Feature branch name");
                    AssertFalse(branches[1].IsDefault, "Feature branch default marker");
                    AssertFalse(branches[1].IsCurrent, "Feature branch current marker");
                    AssertEqual(1, branches[1].Ahead, "Feature branch ahead count");
                    AssertEqual(0, branches[1].Behind, "Feature branch behind count");
                    AssertEqual("Feature inspection commit", branches[1].CommitSubject, "Feature tip subject");
                    AssertTrue(!String.IsNullOrWhiteSpace(branches[1].CommitHash), "Feature tip hash");
                    AssertTrue(branches[1].CommitDate.HasValue, "Feature tip date");
                }
                finally
                {
                    try { Directory.Delete(directory, true); } catch { }
                }
            });

            await RunTest("SearchTrackedContentOnRevisionAsync samples a term found in a minified file whose line exceeds the output limit", async () =>
            {
                GitService git = CreateService();
                string root = Path.Combine(Path.GetTempPath(), "armada-long-line-search-" + Guid.NewGuid().ToString("N"));
                string work = Path.Combine(root, "work");
                Directory.CreateDirectory(work);
                try
                {
                    await RunGitAsync(work, "init", "-b", "main");
                    await RunGitAsync(work, "config", "user.name", "Armada Tests");
                    await RunGitAsync(work, "config", "user.email", "armada-tests@example.com");
                    File.WriteAllText(Path.Combine(work, "vendor.min.js"), new string('x', 1200000) + " Extend " + new string('y', 1000));
                    File.WriteAllText(Path.Combine(work, "Study.cs"), "class Study\n{\n    void Extend() { }\n}\n");
                    await RunGitAsync(work, "add", ".");
                    await RunGitAsync(work, "commit", "-m", "Base");

                    GitAnchorPriorArt found = await git.SearchTrackedContentOnRevisionAsync(work, "HEAD", "Extend", 3);

                    AssertTrue(found.Found, "The term is found");
                    AssertEqual(2, found.MatchingFileCount, "Both files match");
                    AssertTrue(found.SampleLocations.Contains("Study.cs:3"), "The sample cites the path and line: " + String.Join(", ", found.SampleLocations));
                    AssertTrue(found.SampleLocations.Contains("vendor.min.js:1"), "A match on a megabyte-long line still yields a sample");
                }
                finally
                {
                    Directory.Delete(root, true);
                }
            });

            await RunTest("IsExpectedGitFailure treats an is-ancestor no as an answer and a missing ref as a failure", () =>
            {
                AssertTrue(GitService.IsExpectedGitFailure(new[] { "merge-base", "--is-ancestor", "a", "b" }, 1, ""), "Exit 1 with no error text is git answering no");
                AssertFalse(GitService.IsExpectedGitFailure(new[] { "merge-base", "--is-ancestor", "a", "b" }, 128, "fatal: Not a valid object name a"), "A missing ref is still a failure");
                AssertFalse(GitService.IsExpectedGitFailure(new[] { "push", "origin", "main" }, 1, ""), "Another command's exit 1 is still a failure");
                AssertTrue(GitService.IsExpectedGitFailure(new[] { "worktree", "remove", "x" }, 128, "fatal: 'x' is not a working tree"), "Cleanup not-found stays expected");
                return Task.CompletedTask;
            });

            await RunTest("TryIsAncestorAsync answers yes on exit 0, no on exit 1, unavailable on a missing ref or object, and passes cancellation to git", async () =>
            {
                GitService git = CreateService();
                string directory = Path.Combine(Path.GetTempPath(), "armada-ancestry-exits-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                try
                {
                    await RunGitAsync(directory, "init", "-b", "main");
                    await RunGitAsync(directory, "config", "user.name", "Armada Tests");
                    await RunGitAsync(directory, "config", "user.email", "armada-tests@example.com");
                    await File.WriteAllTextAsync(Path.Combine(directory, "base.txt"), "base");
                    await RunGitAsync(directory, "add", "base.txt");
                    await RunGitAsync(directory, "commit", "-m", "Base");
                    string baseSha = (await RunGitAsync(directory, "rev-parse", "HEAD")).Trim();
                    await File.WriteAllTextAsync(Path.Combine(directory, "main.txt"), "main");
                    await RunGitAsync(directory, "add", "main.txt");
                    await RunGitAsync(directory, "commit", "-m", "Main");
                    string mainSha = (await RunGitAsync(directory, "rev-parse", "HEAD")).Trim();
                    await RunGitAsync(directory, "checkout", "-b", "side", baseSha);
                    await File.WriteAllTextAsync(Path.Combine(directory, "side.txt"), "side");
                    await RunGitAsync(directory, "add", "side.txt");
                    await RunGitAsync(directory, "commit", "-m", "Side");
                    string sideSha = (await RunGitAsync(directory, "rev-parse", "HEAD")).Trim();
                    await RunGitAsync(directory, "checkout", "main");

                    AssertEqual<bool?>(true, await git.TryIsAncestorAsync(directory, baseSha, mainSha), "exit 0 is a proven ancestor");
                    AssertEqual<bool?>(false, await git.TryIsAncestorAsync(directory, sideSha, mainSha), "exit 1 is a proven non-ancestor");
                    AssertNull(await git.TryIsAncestorAsync(directory, "refs/heads/absent-branch", mainSha), "exit 128 for a missing ref is unavailable, not a non-ancestor");
                    AssertNull(await git.TryIsAncestorAsync(directory, new string('0', 40), mainSha), "a commit missing from the repository is unavailable");
                    AssertNull(await git.TryIsAncestorAsync(Path.Combine(directory, "no-such-repository"), baseSha, mainSha), "a query that cannot start is unavailable");
                    AssertFalse(await git.IsAncestorAsync(directory, "refs/heads/absent-branch", mainSha), "the two-state form is true only on proven ancestry");

                    using (CancellationTokenSource cancellation = new CancellationTokenSource())
                    {
                        cancellation.Cancel();
                        await AssertThrowsAsync<OperationCanceledException>(() =>
                            git.TryIsAncestorAsync(directory, baseSha, mainSha, cancellation.Token), "caller cancellation propagates");
                        await AssertThrowsAsync<OperationCanceledException>(() =>
                            git.IsAncestorAsync(directory, baseSha, mainSha, cancellation.Token), "the two-state form passes the token too");
                    }

                    // Both commits still resolve, but the history between them cannot be read.
                    File.Delete(Path.Combine(directory, ".git", "objects", baseSha.Substring(0, 2), baseSha.Substring(2)));
                    AssertNull(await git.TryIsAncestorAsync(directory, sideSha, mainSha), "a history with a missing object is unavailable, not a non-ancestor");
                    AssertFalse(await git.IsAncestorAsync(directory, sideSha, mainSha), "a broken history is never proven ancestry");
                }
                finally
                {
                    if (Directory.Exists(directory)) Directory.Delete(directory, true);
                }
            });

            await RunTest("GetPatchIdAsync gives a cherry-pick the patch-id of its source and a different change another one", async () =>
            {
                GitService git = CreateService();
                string directory = Path.Combine(Path.GetTempPath(), "armada-patch-id-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                try
                {
                    await RunGitAsync(directory, "init", "-b", "main");
                    await RunGitAsync(directory, "config", "user.name", "Armada Tests");
                    await RunGitAsync(directory, "config", "user.email", "armada-tests@example.com");
                    await File.WriteAllTextAsync(Path.Combine(directory, "base.txt"), "base\n");
                    await RunGitAsync(directory, "add", "base.txt");
                    await RunGitAsync(directory, "commit", "-m", "Base");
                    string baseSha = (await RunGitAsync(directory, "rev-parse", "HEAD")).Trim();
                    await RunGitAsync(directory, "checkout", "-b", "work");
                    await File.WriteAllTextAsync(Path.Combine(directory, "work.txt"), "work\n");
                    await RunGitAsync(directory, "add", "work.txt");
                    await RunGitAsync(directory, "commit", "-m", "Work");
                    string workSha = (await RunGitAsync(directory, "rev-parse", "HEAD")).Trim();
                    await RunGitAsync(directory, "checkout", "main");
                    await File.WriteAllTextAsync(Path.Combine(directory, "other.txt"), "other\n");
                    await RunGitAsync(directory, "add", "other.txt");
                    await RunGitAsync(directory, "commit", "-m", "Other");
                    string otherSha = (await RunGitAsync(directory, "rev-parse", "HEAD")).Trim();
                    await RunGitAsync(directory, "cherry-pick", workSha);
                    string pickedSha = (await RunGitAsync(directory, "rev-parse", "HEAD")).Trim();

                    string? work = await git.GetPatchIdAsync(directory, workSha);
                    string? picked = await git.GetPatchIdAsync(directory, pickedSha);
                    string? other = await git.GetPatchIdAsync(directory, otherSha);
                    AssertFalse(String.IsNullOrWhiteSpace(work), "a commit with a change has a patch-id");
                    AssertNotEqual(workSha, pickedSha, "the cherry-pick is a different commit");
                    AssertEqual(work, picked, "a cherry-pick onto another parent carries the same patch-id");
                    AssertFalse(String.IsNullOrWhiteSpace(other), "the other change has a patch-id");
                    AssertNotEqual(work, other, "a different change has a different patch-id");
                    AssertNull(await git.GetPatchIdAsync(directory, new string('0', 40)), "a commit missing from the repository has no patch-id");
                    AssertNull(await git.GetPatchIdAsync(Path.Combine(directory, "no-such-repository"), baseSha), "a read that cannot start has no patch-id");
                }
                finally
                {
                    if (Directory.Exists(directory))
                    {
                        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                            File.SetAttributes(file, FileAttributes.Normal);
                        Directory.Delete(directory, true);
                    }
                }
            });

            await RunTest("TryBranchExistsAsync answers present and absent only when git answers and unknown when the repository cannot be read", async () =>
            {
                GitService git = CreateService();
                string directory = Path.Combine(Path.GetTempPath(), "armada-branch-presence-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                try
                {
                    await RunGitAsync(directory, "init", "-b", "main");
                    await RunGitAsync(directory, "config", "user.name", "Armada Tests");
                    await RunGitAsync(directory, "config", "user.email", "armada-tests@example.com");
                    await File.WriteAllTextAsync(Path.Combine(directory, "base.txt"), "base\n");
                    await RunGitAsync(directory, "add", "base.txt");
                    await RunGitAsync(directory, "commit", "-m", "Base");
                    await RunGitAsync(directory, "branch", "feature/work");

                    AssertEqual<bool?>(true, await git.TryBranchExistsAsync(directory, "feature/work"), "an existing branch is present");
                    AssertEqual<bool?>(false, await git.TryBranchExistsAsync(directory, "feature/gone"), "a branch git does not list is absent");
                    AssertEqual<bool?>(false, await git.TryBranchExistsAsync(directory, "feature"), "a prefix of a branch name is not that branch");
                    string notRepository = Path.Combine(directory, "not-a-repository");
                    Directory.CreateDirectory(notRepository);
                    await File.WriteAllTextAsync(Path.Combine(notRepository, ".git"), "gitdir: missing\n");
                    AssertNull(await git.TryBranchExistsAsync(notRepository, "feature/work"), "a repository git cannot read is unknown, never absent");
                    AssertNull(await git.TryBranchExistsAsync(Path.Combine(directory, "no-such-directory"), "feature/work"), "a read that cannot start is unknown, never absent");
                }
                finally
                {
                    if (Directory.Exists(directory))
                    {
                        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                            File.SetAttributes(file, FileAttributes.Normal);
                        Directory.Delete(directory, true);
                    }
                }
            });

            await RunTest("ReadChangedPathsBetweenCommitsAsync lists only the paths changed between two commits and reports a bad commit as unavailable", async () =>
            {
                GitService git = CreateService();
                string root = Path.Combine(Path.GetTempPath(), "armada-between-commits-" + Guid.NewGuid().ToString("N"));
                string work = Path.Combine(root, "work");
                Directory.CreateDirectory(work);
                try
                {
                    await RunGitAsync(work, "init", "-b", "main");
                    await RunGitAsync(work, "config", "user.name", "Armada Tests");
                    await RunGitAsync(work, "config", "user.email", "armada-tests@example.com");
                    File.WriteAllText(Path.Combine(work, "base.txt"), "base");
                    await RunGitAsync(work, "add", "base.txt");
                    await RunGitAsync(work, "commit", "-m", "Base");
                    Directory.CreateDirectory(Path.Combine(work, "tests"));
                    File.WriteAllText(Path.Combine(work, "tests", "Inherited.cs"), "inherited");
                    await RunGitAsync(work, "add", ".");
                    await RunGitAsync(work, "commit", "-m", "Recovery tip");
                    string tip = (await git.GetRevisionCommitShaAsync(work, "HEAD"))!;
                    File.WriteAllText(Path.Combine(work, "plan.md"), "plan");
                    await RunGitAsync(work, "add", "plan.md");
                    await RunGitAsync(work, "commit", "-m", "Plan");
                    string head = (await git.GetRevisionCommitShaAsync(work, "HEAD"))!;

                    ChangedPathsRead stage = await git.ReadChangedPathsBetweenCommitsAsync(work, tip, head);
                    AssertTrue(stage.Available, "a read between two existing commits is available");
                    AssertEqual(1, stage.Paths.Count, "only the stage's own change is listed, not the inherited one");
                    AssertEqual("plan.md", stage.Paths[0]);

                    ChangedPathsRead same = await git.ReadChangedPathsBetweenCommitsAsync(work, head, head);
                    AssertTrue(same.Available && same.Paths.Count == 0, "the same commit twice is a verified empty change");

                    ChangedPathsRead missing = await git.ReadChangedPathsBetweenCommitsAsync(work, "0000000000000000000000000000000000000000", head);
                    AssertFalse(missing.Available, "a commit that does not exist is unavailable, never an empty change");
                }
                finally
                {
                    Directory.Delete(root, true);
                }
            });

            await RunTest("ReadChangedPathStatusesBetweenCommitsAsync matches git for added, modified, deleted, renamed, non-ASCII and case-distinct paths in a bare repository", async () =>
            {
                GitService git = CreateService();
                using (CommitPairFixture fixture = await CommitPairFixture.CreateAsync().ConfigureAwait(false))
                {
                    ChangedPathStatusRead read = await git.ReadChangedPathStatusesBetweenCommitsAsync(
                        fixture.BarePath, fixture.BaseCommit, fixture.StageCommit, 100, TimeSpan.FromSeconds(30), 1024 * 1024).ConfigureAwait(false);

                    AssertTrue(read.Available, "a comparison of two present commits is available: " + read.FailureCode + " " + read.Message);
                    AssertTrue(read.Complete, "five paths fit under a limit of one hundred");
                    AssertEqual(5, read.TotalCount ?? -1, "the stage changed five paths");
                    HashSet<string> actual = new HashSet<string>(
                        read.Entries.Select(entry => entry.Status + "|" + (entry.PreviousPath ?? "") + "|" + entry.Path), StringComparer.Ordinal);
                    HashSet<string> expected = new HashSet<string>(StringComparer.Ordinal)
                    {
                        "Added||" + CommitPairFixture.UnicodePath,
                        "Added||" + CommitPairFixture.CaseDistinctPath,
                        "Modified||keep.txt",
                        "Deleted||remove.txt",
                        "Renamed|old/name.txt|new/name.txt"
                    };
                    AssertTrue(expected.SetEquals(actual), "statuses and paths match the stage commit: " + String.Join(", ", actual));
                    AssertFalse(read.Entries.Any(entry => String.Equals(entry.Path, "Readme.md", StringComparison.Ordinal)),
                        "the unchanged upper-case path is not reported for its lower-case sibling");

                    // Cross-check against git's own listing with rename detection off: a rename is its old and new path.
                    HashSet<string> listedByGit = await fixture.GitChangedPathsAsync(fixture.BaseCommit, fixture.StageCommit).ConfigureAwait(false);
                    HashSet<string> listedByRead = new HashSet<string>(StringComparer.Ordinal);
                    foreach (ChangedPathEntry entry in read.Entries)
                    {
                        listedByRead.Add(entry.Path);
                        if (entry.PreviousPath != null) listedByRead.Add(entry.PreviousPath);
                    }
                    AssertTrue(listedByGit.SetEquals(listedByRead), "every path git lists is reported, byte for byte: git=" + String.Join(", ", listedByGit));

                    ChangedPathStatusRead same = await git.ReadChangedPathStatusesBetweenCommitsAsync(
                        fixture.BarePath, fixture.StageCommit, fixture.StageCommit, 100, TimeSpan.FromSeconds(30), 1024 * 1024).ConfigureAwait(false);
                    AssertTrue(same.Available && same.Complete && same.Entries.Count == 0, "one commit compared with itself is a verified empty change");
                }
            });

            await RunTest("ReadChangedPathStatusesBetweenCommitsAsync names a missing commit, a ref name, a non-repository, output overflow and path overflow, and propagates cancellation", async () =>
            {
                GitService git = CreateService();
                using (CommitPairFixture fixture = await CommitPairFixture.CreateAsync().ConfigureAwait(false))
                {
                    TimeSpan timeout = TimeSpan.FromSeconds(30);
                    string absent = new string('1', 40);

                    ChangedPathStatusRead missingStart = await git.ReadChangedPathStatusesBetweenCommitsAsync(fixture.BarePath, absent, fixture.StageCommit, 100, timeout, 1024 * 1024).ConfigureAwait(false);
                    AssertFalse(missingStart.Available, "a missing start commit is never an empty change");
                    AssertEqual(ChangedPathStatusRead.StartCommitMissingCode, missingStart.FailureCode);
                    AssertEqual(0, missingStart.Entries.Count);

                    ChangedPathStatusRead missingFinal = await git.ReadChangedPathStatusesBetweenCommitsAsync(fixture.BarePath, fixture.BaseCommit, absent, 100, timeout, 1024 * 1024).ConfigureAwait(false);
                    AssertEqual(ChangedPathStatusRead.FinalCommitMissingCode, missingFinal.FailureCode);

                    ChangedPathStatusRead byRef = await git.ReadChangedPathStatusesBetweenCommitsAsync(fixture.BarePath, fixture.BaseCommit, "main", 100, timeout, 1024 * 1024).ConfigureAwait(false);
                    AssertEqual(ChangedPathStatusRead.InvalidCommitCode, byRef.FailureCode, "a branch name is refused, so a moving ref is never compared");

                    string notARepository = Path.Combine(fixture.Root, "not-a-repository");
                    Directory.CreateDirectory(notARepository);
                    ChangedPathStatusRead noRepository = await git.ReadChangedPathStatusesBetweenCommitsAsync(notARepository, fixture.BaseCommit, fixture.StageCommit, 100, timeout, 1024 * 1024).ConfigureAwait(false);
                    AssertFalse(noRepository.Available, "a path that holds no repository is unavailable");
                    AssertEqual(ChangedPathStatusRead.GitFailedCode, noRepository.FailureCode);

                    ChangedPathStatusRead overflow = await git.ReadChangedPathStatusesBetweenCommitsAsync(fixture.BarePath, fixture.StageCommit, fixture.BulkCommit, 100, timeout, 1024).ConfigureAwait(false);
                    AssertFalse(overflow.Available, "output past the limit returns no partial list");
                    AssertEqual(ChangedPathStatusRead.OutputLimitCode, overflow.FailureCode);

                    ChangedPathStatusRead whole = await git.ReadChangedPathStatusesBetweenCommitsAsync(fixture.BarePath, fixture.StageCommit, fixture.BulkCommit, 100, timeout, 1024 * 1024).ConfigureAwait(false);
                    AssertTrue(whole.Available && whole.Complete, "the same comparison under a larger output limit is read whole");
                    AssertEqual(CommitPairFixture.BulkFileCount, whole.Entries.Count);

                    ChangedPathStatusRead limited = await git.ReadChangedPathStatusesBetweenCommitsAsync(fixture.BarePath, fixture.StageCommit, fixture.BulkCommit, 7, timeout, 1024 * 1024).ConfigureAwait(false);
                    AssertTrue(limited.Available, "a path overflow still answers");
                    AssertFalse(limited.Complete, "a path overflow is incomplete, never complete");
                    AssertEqual(ChangedPathStatusRead.PathLimitCode, limited.IncompleteReason);
                    AssertEqual(7, limited.Entries.Count);
                    AssertEqual(CommitPairFixture.BulkFileCount, limited.TotalCount ?? -1, "the total is reported with the truncated list");

                    using (CancellationTokenSource cancellation = new CancellationTokenSource())
                    {
                        cancellation.Cancel();
                        await AssertThrowsAsync<OperationCanceledException>(() =>
                            git.ReadChangedPathStatusesBetweenCommitsAsync(fixture.BarePath, fixture.BaseCommit, fixture.StageCommit, 100, timeout, 1024 * 1024, cancellation.Token),
                            "the caller's cancellation propagates");
                    }
                }
            });

            await RunTest("A commit-pair git process that times out or overflows is named, and a cancelled one propagates", () =>
            {
                ChangedPathStatusRead? timedOut = GitService.ClassifyCommitPairProcess(new BoundedProcessResult { TimedOut = true }, "comparison");
                AssertEqual(ChangedPathStatusRead.TimeoutCode, timedOut?.FailureCode, "a process stopped at its deadline is a timeout");
                ChangedPathStatusRead? truncated = GitService.ClassifyCommitPairProcess(new BoundedProcessResult { ExitCode = 0, StandardOutputTruncated = true }, "comparison");
                AssertEqual(ChangedPathStatusRead.OutputLimitCode, truncated?.FailureCode, "truncated output is never parsed as a list");
                AssertNull(GitService.ClassifyCommitPairProcess(new BoundedProcessResult { ExitCode = 0 }, "comparison"), "a clean exit is not a failure");
                bool threw = false;
                try { GitService.ClassifyCommitPairProcess(new BoundedProcessResult { Cancelled = true }, "comparison"); }
                catch (OperationCanceledException) { threw = true; }
                AssertTrue(threw, "a cancelled process is not reported as a failure");
                return Task.CompletedTask;
            });

            await RunTest("GetCommitTimeUtcAsync reads a bare repository tip as UTC and returns null when it cannot resolve one", async () =>
            {
                GitService git = CreateService();
                string root = Path.Combine(Path.GetTempPath(), "armada-commit-time-" + Guid.NewGuid().ToString("N"));
                string work = Path.Combine(root, "work");
                string bare = Path.Combine(root, "bare.git");
                string notRepository = Path.Combine(root, "not-a-repository");
                Directory.CreateDirectory(work);
                Directory.CreateDirectory(bare);
                Directory.CreateDirectory(notRepository);
                try
                {
                    await RunGitAsync(bare, "init", "--bare", "-b", "main");
                    await RunGitAsync(work, "init", "-b", "main");
                    await RunGitAsync(work, "config", "user.name", "Armada Tests");
                    await RunGitAsync(work, "config", "user.email", "armada-tests@example.com");
                    File.WriteAllText(Path.Combine(work, "tip.txt"), "tip");
                    await RunGitAsync(work, "add", "tip.txt");
                    Dictionary<string, string> dates = new Dictionary<string, string>
                    {
                        ["GIT_COMMITTER_DATE"] = "2030-01-02T03:04:05+02:00",
                        ["GIT_AUTHOR_DATE"] = "2029-12-31T00:00:00+00:00"
                    };
                    await RunGitAsync(work, dates, "commit", "-m", "Tip with a fixed committer time");
                    await RunGitAsync(work, "push", bare, "main");

                    DateTime? tip = await git.GetCommitTimeUtcAsync(bare, "main");
                    AssertTrue(tip.HasValue, "the tip of an existing branch resolves");
                    AssertEqual(DateTimeKind.Utc, tip!.Value.Kind, "the time is returned as UTC");
                    AssertEqual(new DateTime(2030, 1, 2, 1, 4, 5, DateTimeKind.Utc), tip.Value,
                        "the committer time is converted to UTC, and the author time is not used");

                    AssertNull(await git.GetCommitTimeUtcAsync(bare, "no-such-branch"), "a missing ref returns null without throwing");
                    AssertNull(await git.GetCommitTimeUtcAsync(notRepository, "main"), "a directory that is not a repository returns null");
                    AssertNull(await git.GetCommitTimeUtcAsync(Path.Combine(root, "missing"), "main"), "a path that does not exist returns null");
                }
                finally
                {
                    Directory.Delete(root, true);
                }
            });

            await RunTest("GetRepositoryHeadRefAsync preserves detached failure contract", async () =>
            {
                GitService service = CreateService();
                string directory = Path.Combine(Path.GetTempPath(), "armada-detached-head-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(directory);
                    await RunGitAsync(directory, "init", "-b", "main");
                    await RunGitAsync(directory, "config", "user.name", "Armada Tests");
                    await RunGitAsync(directory, "config", "user.email", "armada-tests@example.com");
                    await File.WriteAllTextAsync(Path.Combine(directory, "head.txt"), "head\n");
                    await RunGitAsync(directory, "add", "head.txt");
                    await RunGitAsync(directory, "commit", "-m", "Detached head contract");
                    await RunGitAsync(directory, "checkout", "--detach", "HEAD");
                    bool threw = false;
                    try { await service.GetRepositoryHeadRefAsync(directory); }
                    catch (InvalidOperationException) { threw = true; }
                    AssertTrue(threw, "Existing HEAD-ref method must still throw for detached HEAD");
                }
                finally
                {
                    if (Directory.Exists(directory)) Directory.Delete(directory, true);
                }
            });

            await RunTest("Pinned anchors ignore later commits and dirty files", async () =>
            {
                GitService service = CreateService();
                string directory = Path.Combine(Path.GetTempPath(), "armada-pinned-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(directory);
                    await RunGitAsync(directory, "init", "-b", "main");
                    await RunGitAsync(directory, "config", "user.name", "Armada Tests");
                    await RunGitAsync(directory, "config", "user.email", "armada-tests@example.com");
                    string path = "Unicode-é:source.txt";
                    await File.WriteAllTextAsync(Path.Combine(directory, path), "first\nPinnedNeedle\n");
                    await RunGitAsync(directory, "add", "--", path);
                    await RunGitAsync(directory, "commit", "-m", new string('s', 200));
                    string revision = (await RunGitAsync(directory, "rev-parse", "HEAD")).Trim();
                    await File.WriteAllTextAsync(Path.Combine(directory, path), "LaterNeedle\n");
                    await RunGitAsync(directory, "commit", "-am", "Later commit");
                    await File.WriteAllTextAsync(Path.Combine(directory, path), "DirtyNeedle\n");
                    System.Collections.Generic.IReadOnlyList<Armada.Core.Models.GitAnchorCommit> commits =
                        await service.GetCommitsTouchingPathOnRevisionAsync(directory, revision, path, 100);
                    AssertEqual(path, await service.ResolveAnchorPathOnRevisionAsync(directory, revision, path));
                    await AssertThrowsAsync<InvalidOperationException>(() =>
                        service.ResolveAnchorPathOnRevisionAsync(directory, new string('0', 40), path));
                    AssertEqual(1, commits.Count, "Only history reachable from the pinned commit");
                    AssertEqual(revision, commits[0].Sha, "Full source hash");
                    AssertTrue(commits[0].Subject.Length <= 123, "Bounded subject");
                    Armada.Core.Models.GitAnchorPriorArt match =
                        await service.SearchTrackedContentOnRevisionAsync(directory, revision, "PinnedNeedle", 100);
                    AssertTrue(match.Found, "Committed source is searched");
                    AssertEqual(1, match.MatchingFileCount);
                    AssertEqual(path + ":2", match.SampleLocations[0], "Unicode and colon path preserved");
                    Armada.Core.Models.GitAnchorPriorArt absent =
                        await service.SearchTrackedContentOnRevisionAsync(directory, revision, "LaterNeedle", 3);
                    AssertFalse(absent.Found, "Later HEAD is excluded");
                    absent = await service.SearchTrackedContentOnRevisionAsync(directory, revision, "DirtyNeedle", 3);
                    AssertFalse(absent.Found, "Dirty worktree is excluded");
                    await AssertThrowsAsync<InvalidOperationException>(() =>
                        service.SearchTrackedContentOnRevisionAsync(directory, new string('0', 40), "PinnedNeedle", 3));
                    await File.WriteAllTextAsync(Path.Combine(directory, "large.txt"), "LargeNeedle" + new string('x', 1100000));
                    await RunGitAsync(directory, "add", "large.txt");
                    await RunGitAsync(directory, "commit", "-m", "large line");
                    Directory.CreateDirectory(Path.Combine(directory, "one"));
                    Directory.CreateDirectory(Path.Combine(directory, "two"));
                    await File.WriteAllTextAsync(Path.Combine(directory, "one", "same.txt"), "one");
                    await File.WriteAllTextAsync(Path.Combine(directory, "two", "same.txt"), "two");
                    string protectedPath = "token=" + "example-secret-value.txt";
                    await File.WriteAllTextAsync(Path.Combine(directory, protectedPath), "SecretPathNeedle");
                    await RunGitAsync(directory, "add", "one", "two", protectedPath);
                    await RunGitAsync(directory, "commit", "-m", "ambiguous and protected paths");
                    string largeRevision = (await RunGitAsync(directory, "rev-parse", "HEAD")).Trim();
                    await AssertThrowsAsync<InvalidOperationException>(() =>
                        service.ResolveAnchorPathOnRevisionAsync(directory, largeRevision, "same.txt"));
                    await AssertThrowsAsync<InvalidOperationException>(() =>
                        service.SearchTrackedContentOnRevisionAsync(directory, largeRevision, "SecretPathNeedle", 3));
                    // A match on an oversized line is found and sampled from the match alone; reading that
                    // file is still refused rather than returned partial.
                    GitAnchorPriorArt large = await service.SearchTrackedContentOnRevisionAsync(directory, largeRevision, "LargeNeedle", 3);
                    AssertTrue(large.Found && large.SampleLocations.Contains("large.txt:1"), "A match on an oversized line is sampled");
                    AssertNull(await service.ReadFileExcerptOnRevisionAsync(directory, largeRevision, "large.txt", 1, 5), "An oversized file is refused, not returned partial");
                    using (CancellationTokenSource cancellation = new CancellationTokenSource())
                    {
                        cancellation.Cancel();
                        await AssertThrowsAsync<OperationCanceledException>(() =>
                            service.SearchTrackedContentOnRevisionAsync(directory, revision, "PinnedNeedle", 3, cancellation.Token));
                    }
                }
                finally
                {
                    if (Directory.Exists(directory)) Directory.Delete(directory, true);
                }
            });

            await RunTest("CreateWorktreeAsync ExistingBranch Attaches At Remote Tip Not Stale Local Ref", async () =>
            {
                // Regression: a downstream pipeline stage must start from the prior stage's
                // pushed commit, not the stale base-time local ref. The upstream stage pushes
                // to origin; the bare repo's local refs/heads/<branch> still points at the
                // base commit; the new worktree must attach at refs/remotes/origin/<branch>.
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string firstWorktreeDir = Path.Combine(rootDir, "first-wt");
                string secondWorktreeDir = Path.Combine(rootDir, "second-wt");
                const string branchName = "armada/stage-branch";

                try
                {
                    SeedTemplateRepository(sourceDir);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);

                    // Stage 1: provision the branch at the base commit (local ref created at base).
                    await service.CreateWorktreeAsync(bareDir, firstWorktreeDir, branchName, "main").ConfigureAwait(false);

                    // Upstream stage commits and pushes to origin: the branch now exists on the
                    // remote at a new commit while the bare repo's local ref stays at base.
                    await RunGitAsync(sourceDir, "checkout", "-b", branchName).ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "stage1.txt"), "upstream work\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "add", "stage1.txt").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-m", "Upstream stage work").ConfigureAwait(false);
                    await RunGitAsync(bareDir, "fetch", "origin").ConfigureAwait(false);

                    // Release the branch from the first worktree before the downstream provisions.
                    await service.RemoveWorktreeAsync(firstWorktreeDir).ConfigureAwait(false);

                    // Stage 2: provision the same branch again. Must attach at the REMOTE tip,
                    // not the stale local ref (base commit).
                    await service.CreateWorktreeAsync(bareDir, secondWorktreeDir, branchName, "main").ConfigureAwait(false);

                    string expected = (await RunGitAsync(bareDir, "rev-parse", "refs/remotes/origin/" + branchName).ConfigureAwait(false)).Trim();
                    string actual = (await RunGitAsync(secondWorktreeDir, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                    AssertTrue(String.Equals(expected, actual, StringComparison.OrdinalIgnoreCase),
                        "Downstream worktree must attach at the remote tip (expected " + expected + ", got " + actual + ")");
                    AssertTrue(File.Exists(Path.Combine(secondWorktreeDir, "stage1.txt")),
                        "Downstream worktree must contain the upstream stage's file");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("RemoveWorktreeAsync Removes Registered Worktree From Outside Repo", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string worktreeDir = Path.Combine(rootDir, "worktree");

                try
                {
                    SeedTemplateRepository(sourceDir);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);
                    await service.CreateWorktreeAsync(bareDir, worktreeDir, "armada/remove-me", "main").ConfigureAwait(false);

                    bool before = await service.IsWorktreeRegisteredAsync(bareDir, worktreeDir).ConfigureAwait(false);
                    AssertTrue(before, "Worktree should be registered before removal");

                    await service.RemoveWorktreeAsync(worktreeDir).ConfigureAwait(false);

                    AssertFalse(Directory.Exists(worktreeDir), "Worktree directory should be removed");

                    bool after = await service.IsWorktreeRegisteredAsync(bareDir, worktreeDir).ConfigureAwait(false);
                    AssertFalse(after, "Worktree should no longer be registered after removal");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("RemoveWorktreeAsync Tolerates Missing Worktree Directory", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string worktreeDir = Path.Combine(rootDir, "worktree");

                try
                {
                    SeedTemplateRepository(sourceDir);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);
                    await service.CreateWorktreeAsync(bareDir, worktreeDir, "armada/remove-me", "main").ConfigureAwait(false);

                    // Simulate the worktree directory vanishing out-of-band (the registration
                    // in the bare repo still points at it). Cleanup must not throw.
                    Directory.Delete(worktreeDir, true);
                    AssertFalse(Directory.Exists(worktreeDir), "Worktree directory should be gone before removal");

                    await service.RemoveWorktreeAsync(worktreeDir).ConfigureAwait(false);
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("RemoveWorktreeAsync NonExistentPath IsNoOp", async () =>
            {
                // The guard must short-circuit before resolving the owning repo, so a path
                // that never existed (no bare repo, no registration) is a silent success
                // rather than a shell-out failure.
                GitService service = CreateService();
                string missingPath = Path.Combine(Path.GetTempPath(), "armada-gitservice-missing-" + Guid.NewGuid().ToString("N"), "worktree");
                AssertFalse(Directory.Exists(missingPath), "Synthetic worktree path should not exist");

                await service.RemoveWorktreeAsync(missingPath).ConfigureAwait(false);
            });

            await RunTest("RemoveWorktreeAsync Twice Is Idempotent", async () =>
            {
                // Models a partially-completed prior cleanup: the first removal deletes the
                // directory, the retry observes it already gone. The second call must be a
                // no-op rather than throwing on the now-missing directory.
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string worktreeDir = Path.Combine(rootDir, "worktree");

                try
                {
                    SeedTemplateRepository(sourceDir);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);
                    await service.CreateWorktreeAsync(bareDir, worktreeDir, "armada/remove-twice", "main").ConfigureAwait(false);

                    await service.RemoveWorktreeAsync(worktreeDir).ConfigureAwait(false);
                    AssertFalse(Directory.Exists(worktreeDir), "First removal should delete the worktree directory");

                    // Second removal sees the directory already gone — must not throw.
                    await service.RemoveWorktreeAsync(worktreeDir).ConfigureAwait(false);
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("RemoveWorktreeAsync MissingDir LeavesRegistrationForPrune", async () =>
            {
                // Pins the documented contract: when the directory has vanished out-of-band,
                // removal is a no-op and the stale registration is intentionally left intact
                // to be reclaimed separately by PruneWorktreesAsync.
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string worktreeDir = Path.Combine(rootDir, "worktree");

                try
                {
                    SeedTemplateRepository(sourceDir);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);
                    await service.CreateWorktreeAsync(bareDir, worktreeDir, "armada/stale-reg", "main").ConfigureAwait(false);

                    Directory.Delete(worktreeDir, true);
                    AssertFalse(Directory.Exists(worktreeDir), "Worktree directory should be gone before removal");

                    await service.RemoveWorktreeAsync(worktreeDir).ConfigureAwait(false);

                    bool stillRegistered = await service.IsWorktreeRegisteredAsync(bareDir, worktreeDir).ConfigureAwait(false);
                    AssertTrue(stillRegistered, "Missing-dir removal must leave the stale registration for prune to reclaim");

                    await service.PruneWorktreesAsync(bareDir).ConfigureAwait(false);

                    bool afterPrune = await service.IsWorktreeRegisteredAsync(bareDir, worktreeDir).ConfigureAwait(false);
                    AssertFalse(afterPrune, "PruneWorktreesAsync should reclaim the stale registration left by the no-op removal");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("PushRefSpecAsync Overrides Mirror Remote For Targeted Landing", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string remoteDir = Path.Combine(rootDir, "remote.git");
                string mirrorDir = Path.Combine(rootDir, "mirror.git");

                try
                {
                    Directory.CreateDirectory(sourceDir);
                    await RunGitAsync(sourceDir, "init", "-b", "main").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "base\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "add", "README.md").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-m", "Initial commit").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "checkout", "-b", "integration").ConfigureAwait(false);
                    await File.AppendAllTextAsync(Path.Combine(sourceDir, "README.md"), "landed\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-am", "Integration change").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, remoteDir).ConfigureAwait(false);
                    await RunGitAsync(rootDir, "clone", "--mirror", remoteDir, mirrorDir).ConfigureAwait(false);

                    string mirrorSetting = (await RunGitAsync(mirrorDir, "config", "--get", "remote.origin.mirror").ConfigureAwait(false)).Trim();
                    AssertEqual("true", mirrorSetting, "Fixture must reproduce Armada's mirrored vessel repository");

                    await service.PushRefSpecAsync(mirrorDir, "integration", "main").ConfigureAwait(false);

                    string expected = (await RunGitAsync(mirrorDir, "rev-parse", "refs/heads/integration").ConfigureAwait(false)).Trim();
                    string landed = (await RunGitAsync(remoteDir, "rev-parse", "refs/heads/main").ConfigureAwait(false)).Trim();
                    AssertEqual(expected, landed, "Targeted landing should advance main even when origin is configured as a mirror");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("PushBranchAsync completes when a hook writes far more than a pipe buffer to stderr", async () =>
            {
                if (OperatingSystem.IsWindows())
                {
                    SkipTest("PushBranchAsync completes when a hook writes far more than a pipe buffer to stderr", "The hook fixture is a POSIX shell script.");
                    return;
                }

                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string remoteDir = Path.Combine(rootDir, "remote.git");
                string workDir = Path.Combine(rootDir, "work");

                try
                {
                    Directory.CreateDirectory(workDir);
                    await RunGitAsync(rootDir, "init", "--bare", "-b", "main", remoteDir).ConfigureAwait(false);
                    await RunGitAsync(workDir, "init", "-b", "main").ConfigureAwait(false);
                    await RunGitAsync(workDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(workDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(workDir, "README.md"), "hello\n").ConfigureAwait(false);
                    await RunGitAsync(workDir, "add", "README.md").ConfigureAwait(false);
                    await RunGitAsync(workDir, "commit", "-m", "Initial commit").ConfigureAwait(false);
                    await RunGitAsync(workDir, "remote", "add", "origin", remoteDir).ConfigureAwait(false);

                    // The hook writes 256 KiB to stderr while git still holds stdout open. A reader that drains
                    // stdout to its end before reading stderr never sees stdout end: the hook is blocked on a
                    // full stderr pipe, so git never exits.
                    string hookPath = Path.Combine(workDir, ".git", "hooks", "pre-push");
                    await File.WriteAllTextAsync(hookPath, "#!/bin/sh\nhead -c 262144 /dev/zero | tr '\\0' 'w' >&2\nexit 0\n").ConfigureAwait(false);
                    File.SetUnixFileMode(hookPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

                    Stopwatch clock = Stopwatch.StartNew();
                    await service.PushBranchAsync(workDir).ConfigureAwait(false);
                    clock.Stop();

                    string localHead = (await RunGitAsync(workDir, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                    string remoteHead = (await RunGitAsync(remoteDir, "rev-parse", "refs/heads/main").ConfigureAwait(false)).Trim();
                    AssertEqual(localHead, remoteHead, "the push reached the remote");
                    AssertTrue(clock.Elapsed < TimeSpan.FromSeconds(60), "the push finished promptly, took " + clock.Elapsed);
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch (IOException) { }
                    }
                }
            });

            await RunTest("GetRepositoryHeadRefAsync NullRepoPath Throws", async () =>
            {
                GitService service = CreateService();
                await AssertThrowsAsync<ArgumentNullException>(() => service.GetRepositoryHeadRefAsync(null!));
            });

            await RunTest("GetRepositoryHeadRefAsync EmptyRepoPath Throws", async () =>
            {
                GitService service = CreateService();
                await AssertThrowsAsync<ArgumentNullException>(() => service.GetRepositoryHeadRefAsync(""));
            });

            await RunTest("SetRepositoryHeadAsync NullRepoPath Throws", async () =>
            {
                GitService service = CreateService();
                await AssertThrowsAsync<ArgumentNullException>(() => service.SetRepositoryHeadAsync(null!, "main"));
            });

            await RunTest("SetRepositoryHeadAsync EmptyRepoPath Throws", async () =>
            {
                GitService service = CreateService();
                await AssertThrowsAsync<ArgumentNullException>(() => service.SetRepositoryHeadAsync("", "main"));
            });

            await RunTest("SetRepositoryHeadAsync NullBranchName Throws", async () =>
            {
                GitService service = CreateService();
                await AssertThrowsAsync<ArgumentNullException>(() => service.SetRepositoryHeadAsync("/tmp/repo", null!));
            });

            await RunTest("SetRepositoryHeadAsync EmptyBranchName Throws", async () =>
            {
                GitService service = CreateService();
                await AssertThrowsAsync<ArgumentNullException>(() => service.SetRepositoryHeadAsync("/tmp/repo", ""));
            });

            await RunTest("SetRepositoryHeadAsync BareRepo RestoresMainSymbolicRef", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");

                try
                {
                    SeedTemplateRepository(sourceDir);
                    await RunGitAsync(sourceDir, "branch", "feature/head-test").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);
                    await RunGitAsync(bareDir, "symbolic-ref", "HEAD", "refs/heads/feature/head-test").ConfigureAwait(false);

                    string movedHead = await service.GetRepositoryHeadRefAsync(bareDir).ConfigureAwait(false);
                    AssertEqual("refs/heads/feature/head-test", movedHead);

                    await service.SetRepositoryHeadAsync(bareDir, "main").ConfigureAwait(false);

                    string restoredHead = (await RunGitAsync(bareDir, "symbolic-ref", "HEAD").ConfigureAwait(false)).Trim();
                    AssertEqual("refs/heads/main", restoredHead);
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("SetHeadSymbolicRefAsync NullRepoPath Throws", async () =>
            {
                GitService service = CreateService();
                await AssertThrowsAsync<ArgumentNullException>(() => service.SetHeadSymbolicRefAsync(null!, "refs/heads/main"));
            });

            await RunTest("SetHeadSymbolicRefAsync EmptyRepoPath Throws", async () =>
            {
                GitService service = CreateService();
                await AssertThrowsAsync<ArgumentNullException>(() => service.SetHeadSymbolicRefAsync("", "refs/heads/main"));
            });

            await RunTest("SetHeadSymbolicRefAsync NullTargetRef Throws", async () =>
            {
                GitService service = CreateService();
                await AssertThrowsAsync<ArgumentNullException>(() => service.SetHeadSymbolicRefAsync("/tmp/repo.git", null!));
            });

            await RunTest("SetHeadSymbolicRefAsync EmptyTargetRef Throws", async () =>
            {
                GitService service = CreateService();
                await AssertThrowsAsync<ArgumentNullException>(() => service.SetHeadSymbolicRefAsync("/tmp/repo.git", ""));
            });

            await RunTest("SetHeadSymbolicRefAsync BareRepo UpdatesHeadSymbolicRef", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-head-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");

                try
                {
                    SeedTemplateRepository(sourceDir);

                    await RunGitAsync(sourceDir, "checkout", "-b", "armada/captain-1").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "feature.txt"), "feature\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "add", "feature.txt").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-m", "Captain commit").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);
                    await RunGitAsync(bareDir, "symbolic-ref", "HEAD", "refs/heads/armada/captain-1").ConfigureAwait(false);

                    await service.SetHeadSymbolicRefAsync(bareDir, "refs/heads/main").ConfigureAwait(false);

                    string bareHead = (await RunGitAsync(bareDir, "symbolic-ref", "HEAD").ConfigureAwait(false)).Trim();
                    AssertEqual("refs/heads/main", bareHead, "SetHeadSymbolicRefAsync should point bare HEAD at the requested ref");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("CreateWorktreeAsync NewBranch StartsAtBaseCommit", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string worktreeDir = Path.Combine(rootDir, "worktree");

                try
                {
                    SeedTemplateRepository(sourceDir);

                    string baseCommit = (await RunGitAsync(sourceDir, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);
                    await service.CreateWorktreeAsync(bareDir, worktreeDir, "armada/test-branch", "main").ConfigureAwait(false);

                    string worktreeHead = (await RunGitAsync(worktreeDir, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                    AssertEqual(baseCommit, worktreeHead);

                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("CreateWorktreeAsync NewBranch UsesLatestRemoteBaseCommit", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string worktreeDir = Path.Combine(rootDir, "worktree");

                try
                {
                    SeedTemplateRepository(sourceDir);

                    await service.CloneBareAsync(sourceDir, bareDir).ConfigureAwait(false);

                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "hello\nlatest base\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-am", "Advance main").ConfigureAwait(false);
                    string latestBaseCommit = (await RunGitAsync(sourceDir, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

                    await service.CreateWorktreeAsync(bareDir, worktreeDir, "armada/latest-base", "main").ConfigureAwait(false);

                    string worktreeHead = (await RunGitAsync(worktreeDir, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                    AssertEqual(latestBaseCommit, worktreeHead, "New worktree should start from the latest fetched base branch commit");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("EnsureLocalBranchAsync MissingBranch UsesExistingRepoHistory", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");

                try
                {
                    SeedTemplateRepository(sourceDir);

                    string sourceHead = (await RunGitAsync(sourceDir, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

                    await service.CloneBareAsync(sourceDir, bareDir).ConfigureAwait(false);

                    bool ensured = await service.EnsureLocalBranchAsync(bareDir, "release/e2e").ConfigureAwait(false);
                    string ensuredCommit = (await RunGitAsync(bareDir, "rev-parse", "refs/heads/release/e2e").ConfigureAwait(false)).Trim();

                    AssertTrue(ensured, "EnsureLocalBranchAsync should create a missing branch when repo history exists");
                    AssertEqual(sourceHead, ensuredCommit, "Created branch should point at the existing default history");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("EnsureLocalBranchAsync TargetBranchCheckedOutInWorktree SkipsLocalRefSync", async () =>
            {
                // Sibling-dock conflict: the target branch is checked out in another
                // worktree of the same repo while origin has advanced. The force-update
                // (git branch -f) would fail with "checked out in a worktree", so the
                // production code must detect the worktree, skip the local ref sync,
                // and still return success without throwing.
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string workDir = Path.Combine(rootDir, "work");
                string pusherDir = Path.Combine(rootDir, "pusher");
                string worktreeDir = Path.Combine(rootDir, "main-worktree");

                try
                {
                    Directory.CreateDirectory(sourceDir);
                    await RunGitAsync(sourceDir, "init", "-b", "main").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "core.autocrlf", "false").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "base\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "add", "README.md").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-m", "Initial commit").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);
                    await RunGitAsync(rootDir, "clone", "-c", "core.autocrlf=false", bareDir, workDir).ConfigureAwait(false);
                    await RunGitAsync(workDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(workDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);

                    string originalMain = (await RunGitAsync(workDir, "rev-parse", "refs/heads/main").ConfigureAwait(false)).Trim();

                    // Advance origin/main from an independent clone so the bare repo is ahead of the work clone.
                    await RunGitAsync(rootDir, "clone", "-c", "core.autocrlf=false", bareDir, pusherDir).ConfigureAwait(false);
                    await RunGitAsync(pusherDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(pusherDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(pusherDir, "README.md"), "base\nupstream advance\n").ConfigureAwait(false);
                    await RunGitAsync(pusherDir, "commit", "-am", "Advance main").ConfigureAwait(false);
                    await RunGitAsync(pusherDir, "push", "origin", "main").ConfigureAwait(false);

                    string advancedMain = (await RunGitAsync(bareDir, "rev-parse", "refs/heads/main").ConfigureAwait(false)).Trim();
                    AssertFalse(String.Equals(originalMain, advancedMain, StringComparison.OrdinalIgnoreCase),
                        "Origin main should be ahead of the work clone for this scenario to be meaningful");

                    // Move the work clone's primary checkout off main, then check out main in a sibling worktree.
                    await RunGitAsync(workDir, "checkout", "-b", "holding").ConfigureAwait(false);
                    await RunGitAsync(workDir, "worktree", "add", worktreeDir, "main").ConfigureAwait(false);

                    bool ensured = await service.EnsureLocalBranchAsync(workDir, "main").ConfigureAwait(false);

                    string postLocalMain = (await RunGitAsync(workDir, "rev-parse", "refs/heads/main").ConfigureAwait(false)).Trim();
                    string postRemoteMain = (await RunGitAsync(workDir, "rev-parse", "refs/remotes/origin/main").ConfigureAwait(false)).Trim();

                    AssertTrue(ensured, "EnsureLocalBranchAsync should report success even when the branch is checked out in a worktree");
                    AssertEqual(advancedMain, postRemoteMain, "Fetch should still advance the remote-tracking ref");
                    AssertEqual(originalMain, postLocalMain, "Local target ref must be left untouched when it is checked out in a sibling worktree");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("EnsureLocalBranchAsync ExistingBranchNotInWorktree ForceUpdatesToOrigin", async () =>
            {
                // Complement to the worktree-skip case: when the branch is NOT checked
                // out in any worktree, the guard must not over-trigger -- the local ref
                // should be force-updated to match the advanced origin branch.
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string workDir = Path.Combine(rootDir, "work");
                string pusherDir = Path.Combine(rootDir, "pusher");

                try
                {
                    Directory.CreateDirectory(sourceDir);
                    await RunGitAsync(sourceDir, "init", "-b", "main").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "core.autocrlf", "false").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "base\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "add", "README.md").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-m", "Initial commit").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);
                    await RunGitAsync(rootDir, "clone", "-c", "core.autocrlf=false", bareDir, workDir).ConfigureAwait(false);
                    await RunGitAsync(workDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(workDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "clone", "-c", "core.autocrlf=false", bareDir, pusherDir).ConfigureAwait(false);
                    await RunGitAsync(pusherDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(pusherDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(pusherDir, "README.md"), "base\nupstream advance\n").ConfigureAwait(false);
                    await RunGitAsync(pusherDir, "commit", "-am", "Advance main").ConfigureAwait(false);
                    await RunGitAsync(pusherDir, "push", "origin", "main").ConfigureAwait(false);

                    string advancedMain = (await RunGitAsync(bareDir, "rev-parse", "refs/heads/main").ConfigureAwait(false)).Trim();

                    // Move off main so it is not checked out anywhere; no worktree is created.
                    await RunGitAsync(workDir, "checkout", "-b", "holding").ConfigureAwait(false);

                    bool ensured = await service.EnsureLocalBranchAsync(workDir, "main").ConfigureAwait(false);

                    string postLocalMain = (await RunGitAsync(workDir, "rev-parse", "refs/heads/main").ConfigureAwait(false)).Trim();

                    AssertTrue(ensured, "EnsureLocalBranchAsync should report success for an existing local branch");
                    AssertEqual(advancedMain, postLocalMain, "Local ref should be force-updated to origin when the branch is not checked out in a worktree");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("CreateWorktreeAsync ExistingBranch StaysOnNamedBranch", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string worktreeDir = Path.Combine(rootDir, "worktree");

                try
                {
                    SeedTemplateRepository(sourceDir);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);
                    await RunGitAsync(bareDir, "branch", "armada/existing", "main").ConfigureAwait(false);

                    await service.CreateWorktreeAsync(bareDir, worktreeDir, "armada/existing", "main").ConfigureAwait(false);

                    string currentBranch = (await RunGitAsync(worktreeDir, "rev-parse", "--abbrev-ref", "HEAD").ConfigureAwait(false)).Trim();
                    AssertEqual("armada/existing", currentBranch);
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("CreateWorktreeAsync DirtyTrackedFiles Throws And Cleans Up", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string hooksDir = Path.Combine(rootDir, "hooks");
                string worktreeDir = Path.Combine(rootDir, "worktree");
                string branchName = "armada/dirty-worktree";

                try
                {
                    Directory.CreateDirectory(sourceDir);
                    Directory.CreateDirectory(Path.Combine(sourceDir, "test"));
                    await RunGitAsync(sourceDir, "init", "-b", "main").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);

                    await File.WriteAllTextAsync(
                        Path.Combine(sourceDir, "test", "Dirty.csproj"),
                        "<Project>\n  <PropertyGroup />\n</Project>\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "add", "test/Dirty.csproj").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-m", "Add tracked file").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);
                    Directory.CreateDirectory(hooksDir);

                    // Dirty the tracked checkout deterministically during `git worktree add`
                    // without depending on line-ending behavior in the host Git install.
                    string hookPath = Path.Combine(hooksDir, "post-checkout");
                    await File.WriteAllTextAsync(
                        hookPath,
                        "#!/bin/sh\nprintf '\\n<!-- dirty -->\\n' >> test/Dirty.csproj\n").ConfigureAwait(false);

                    // git only runs a hook that is executable on Unix; without the mode bits the
                    // checkout stays clean and the dirty-worktree path is never exercised.
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(
                            hookPath,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                    }

                    await RunGitAsync(bareDir, "config", "core.hooksPath", hooksDir).ConfigureAwait(false);

                    InvalidOperationException? ex = null;
                    try
                    {
                        await service.CreateWorktreeAsync(bareDir, worktreeDir, branchName, "main").ConfigureAwait(false);
                        throw new Exception("Assertion failed: expected InvalidOperationException but no exception was thrown");
                    }
                    catch (InvalidOperationException caught)
                    {
                        ex = caught;
                    }

                    AssertTrue(ex != null, "Expected dirty worktree creation to throw");
                    AssertTrue(ex!.Message.Contains("contains tracked modifications", StringComparison.Ordinal), "Exception should explain that the checkout is dirty");
                    AssertTrue(ex.Message.Contains("test/Dirty.csproj", StringComparison.Ordinal), "Exception should list the dirty tracked file");
                    AssertFalse(Directory.Exists(worktreeDir), "Failed worktree creation should clean up the worktree directory");

                    string branchList = await RunGitAsync(bareDir, "branch", "--list", branchName).ConfigureAwait(false);
                    AssertEqual(String.Empty, branchList.Trim(), "Failed worktree creation should delete the created branch ref");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("FetchAsync CheckedOutWorktreeBranch UsesRemoteTrackingRefs", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string worktreeDir = Path.Combine(rootDir, "worktree");

                try
                {
                    SeedTemplateRepository(sourceDir);

                    await service.CloneBareAsync(sourceDir, bareDir).ConfigureAwait(false);
                    await service.CreateWorktreeAsync(bareDir, worktreeDir, "armada/feature", "main").ConfigureAwait(false);

                    string originalLocalBranchCommit = (await RunGitAsync(bareDir, "rev-parse", "refs/heads/armada/feature").ConfigureAwait(false)).Trim();

                    await RunGitAsync(sourceDir, "checkout", "-b", "armada/feature").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "hello\nremote feature change\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-am", "Advance remote feature").ConfigureAwait(false);
                    string remoteFeatureCommit = (await RunGitAsync(sourceDir, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

                    await service.FetchAsync(bareDir).ConfigureAwait(false);

                    string trackedRemoteCommit = (await RunGitAsync(bareDir, "rev-parse", "refs/remotes/origin/armada/feature").ConfigureAwait(false)).Trim();
                    string localBranchCommit = (await RunGitAsync(bareDir, "rev-parse", "refs/heads/armada/feature").ConfigureAwait(false)).Trim();
                    string checkedOutBranch = (await RunGitAsync(worktreeDir, "rev-parse", "--abbrev-ref", "HEAD").ConfigureAwait(false)).Trim();

                    AssertEqual(remoteFeatureCommit, trackedRemoteCommit, "Fetch should update the remote-tracking ref for the checked-out branch");
                    AssertEqual("armada/feature", checkedOutBranch, "Fetch should not disturb the active worktree branch");
                    AssertEqual(originalLocalBranchCommit, localBranchCommit, "Fetch should not rewrite the checked-out local branch ref");
                    AssertNotEqual(remoteFeatureCommit, localBranchCommit, "The checked-out local branch should remain untouched when the remote advances");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("FetchAsync and CreateWorktreeAsync record fetch and repository-lock durations with no path, branch or commit label", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string worktreeDir = Path.Combine(rootDir, "worktree");
                string detachedDir = Path.Combine(rootDir, "detached");

                try
                {
                    SeedTemplateRepository(sourceDir);
                    await service.CloneBareAsync(sourceDir, bareDir).ConfigureAwait(false);
                    string head = (await RunGitAsync(bareDir, "rev-parse", "refs/heads/main").ConfigureAwait(false)).Trim();

                    using (ArmadaMetricsRecorder metrics = new ArmadaMetricsRecorder())
                    {
                        await service.FetchAsync(bareDir).ConfigureAwait(false);
                        await service.CreateWorktreeAsync(bareDir, worktreeDir, "armada/metric-branch", "main").ConfigureAwait(false);
                        await service.CreateDetachedWorktreeAtCommitAsync(bareDir, detachedDir, head).ConfigureAwait(false);

                        List<RecordedMeasurement> fetches = metrics.Of("armada.git.fetch.seconds");
                        AssertTrue(fetches.Any(m => m.Has(ArmadaMetrics.TagOutcome, ArmadaMetrics.OutcomeSuccess) && m.Has(ArmadaMetrics.TagRetried, "false")),
                            "a fetch the remote accepted is recorded as a success without a retry");

                        List<RecordedMeasurement> lockWaits = metrics.Of("armada.git.repository_lock.wait.seconds")
                            .Where(m => m.Has(ArmadaMetrics.TagLock, ArmadaMetrics.LockGitWorktree)).ToList();
                        AssertTrue(lockWaits.Count(m => m.Has(ArmadaMetrics.TagOutcome, ArmadaMetrics.OutcomeAcquired)) >= 2,
                            "both worktree adds record the repository-lock wait they paid");

                        foreach (RecordedMeasurement measurement in metrics.All())
                        {
                            foreach (KeyValuePair<string, string> tag in measurement.Tags)
                            {
                                AssertFalse(tag.Value.Contains(rootDir, StringComparison.Ordinal), "no label carries a filesystem path: " + measurement.Instrument + " " + tag.Key);
                                AssertFalse(tag.Value.Contains("metric-branch", StringComparison.Ordinal), "no label carries a branch name: " + measurement.Instrument + " " + tag.Key);
                                AssertFalse(tag.Value.Contains(head, StringComparison.Ordinal), "no label carries a commit: " + measurement.Instrument + " " + tag.Key);
                            }
                        }
                    }
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("DiffAsync NoMergeBase FallsBackToTwoDotDiff", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));

                try
                {
                    SeedTemplateRepository(rootDir);

                    await RunGitAsync(rootDir, "checkout", "--orphan", "armada/orphan").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "rm", "-rf", ".").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(rootDir, "README.md"), "hello\norphan change\n").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "add", "README.md").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "commit", "-m", "Orphan commit").ConfigureAwait(false);

                    string diff = await service.DiffAsync(rootDir, "main").ConfigureAwait(false);

                    AssertTrue(diff.Contains("README.md", StringComparison.Ordinal), "Diff should include the changed file");
                    AssertTrue(diff.Contains("orphan change", StringComparison.Ordinal), "Diff should include the orphan-branch change");
                    await File.AppendAllTextAsync(Path.Combine(rootDir, "README.md"), "live orphan edit\n").ConfigureAwait(false);
                    string live = await service.DiffWorkingTreeAsync(rootDir, "main").ConfigureAwait(false);
                    AssertContains("orphan change", live, "live fallback preserves unrelated committed changes");
                    AssertContains("live orphan edit", live, "live unrelated-history comparison includes tracked edits");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("DiffAsync with an unresolvable base surfaces the error instead of diffing the working tree", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));

                try
                {
                    SeedTemplateRepository(rootDir);
                    await File.WriteAllTextAsync(Path.Combine(rootDir, "README.md"), "hello\nuncommitted edit\n").ConfigureAwait(false);

                    string? diff = null;
                    Exception? error = null;
                    try
                    {
                        diff = await service.DiffAsync(rootDir, "no-such-base").ConfigureAwait(false);
                    }
                    catch (InvalidOperationException ex)
                    {
                        error = ex;
                    }

                    AssertNull(diff, "An unresolvable base must not produce a working-tree diff as the branch change");
                    AssertNotNull(error, "The branch-diff failure must surface to the caller");
                    await AssertThrowsAsync<InvalidOperationException>(
                        () => service.DiffWorkingTreeAsync(rootDir, "no-such-base")).ConfigureAwait(false);
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("Changed-path read against an unresolvable base is unavailable, never an empty change", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));

                try
                {
                    SeedTemplateRepository(rootDir);

                    ChangedPathsRead read = await ((IGitService)service).GetChangedFilePathsAgainstBaseAsync(rootDir, "no-such-base").ConfigureAwait(false);

                    AssertFalse(read.Available, "A failed git read must be reported as unavailable, not as a verified empty change");
                    AssertEqual(0, read.Paths.Count, "An unavailable read carries no paths");
                    AssertNotNull(read.FailureReason, "An unavailable read must name why it failed");
                    AssertContains("no-such-base", read.FailureReason!, "The reason must name the base that could not be read");
                    AssertContains(ChangedPathsRead.UnavailablePrefix, read.FormatReason(), "The logged reason carries the named prefix");

                    ChangedPathsRead verifiedEmpty = await ((IGitService)service).GetChangedFilePathsAgainstBaseAsync(rootDir, "main").ConfigureAwait(false);
                    AssertTrue(verifiedEmpty.Available, "A readable branch with no change is available: " + verifiedEmpty.FailureReason);
                    AssertEqual(0, verifiedEmpty.Paths.Count, "A readable branch with no change reports a verified empty change");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("Changed-path readers report real names for accented, tab, space and renamed files", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));

                try
                {
                    Directory.CreateDirectory(rootDir);
                    await RunGitAsync(rootDir, "init", "-b", "main").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(rootDir, "old-name.md"), "stable content for rename detection\n").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "add", "-A").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "commit", "-m", "Initial commit").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "checkout", "-b", "armada/feature").ConfigureAwait(false);
                    Directory.CreateDirectory(Path.Combine(rootDir, "docs"));
                    List<string> expected = new List<string> { "docs/r\u00e9sum\u00e9.md", "docs/my notes.md", "old-name.md", "new-name.md" };
                    if (!OperatingSystem.IsWindows()) expected.Add("docs/tab\tname.md");
                    foreach (string path in expected)
                    {
                        if (path == "old-name.md" || path == "new-name.md") continue;
                        await File.WriteAllTextAsync(Path.Combine(rootDir, path), "content\n").ConfigureAwait(false);
                    }
                    await RunGitAsync(rootDir, "mv", "old-name.md", "new-name.md").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "add", "-A").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "commit", "-m", "Add oddly named files").ConfigureAwait(false);

                    ChangedPathsRead consumerRead = await ((IGitService)service).GetChangedFilePathsAgainstBaseAsync(rootDir, "main").ConfigureAwait(false);
                    AssertTrue(consumerRead.Available, "The consumer-test changed-path read must succeed: " + consumerRead.FailureReason);
                    IReadOnlyList<string> consumerPaths = consumerRead.Paths;
                    IReadOnlyList<string> landingPaths = await service.ReadChangedPathsAgainstBaseAsync(rootDir, "main").ConfigureAwait(false);
                    foreach (string path in expected)
                    {
                        AssertTrue(consumerPaths.Contains(path), "Consumer-test trigger paths must contain '" + path + "'; got: " + String.Join(" | ", consumerPaths));
                        AssertTrue(landingPaths.Contains(path), "Landing evidence paths must contain '" + path + "'; got: " + String.Join(" | ", landingPaths));
                    }
                    AssertEqual(expected.Count, landingPaths.Count, "No quoted or partial names are reported");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("MergeBranchLocalAsync Cleans Conflict State After Failure", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string targetDir = Path.Combine(rootDir, "target");

                try
                {
                    Directory.CreateDirectory(sourceDir);
                    await RunGitAsync(sourceDir, "init", "-b", "main").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "core.autocrlf", "false").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "base change\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "add", "README.md").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-m", "Initial commit").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "remote", "add", "armada", bareDir).ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "checkout", "-b", "armada/conflict").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "branch change\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-am", "Branch change").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "push", "armada", "armada/conflict").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "clone", "-c", "core.autocrlf=false", bareDir, targetDir).ConfigureAwait(false);
                    await RunGitAsync(targetDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(targetDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(targetDir, "README.md"), "target change\n").ConfigureAwait(false);
                    await RunGitAsync(targetDir, "commit", "-am", "Target change").ConfigureAwait(false);

                    InvalidOperationException? mergeEx = null;
                    try
                    {
                        await service.MergeBranchLocalAsync(targetDir, bareDir, "armada/conflict", "main").ConfigureAwait(false);
                    }
                    catch (InvalidOperationException ex)
                    {
                        mergeEx = ex;
                    }

                    string status = (await RunGitAsync(targetDir, "status", "--porcelain", "--untracked-files=no").ConfigureAwait(false)).Trim();
                    string currentBranch = (await RunGitAsync(targetDir, "rev-parse", "--abbrev-ref", "HEAD").ConfigureAwait(false)).Trim();
                    string fileContents = await File.ReadAllTextAsync(Path.Combine(targetDir, "README.md")).ConfigureAwait(false);

                    AssertNotNull(mergeEx, "Conflicting landing merge should throw");
                    AssertTrue(
                        mergeEx.Message.Contains("CONFLICT", StringComparison.OrdinalIgnoreCase) ||
                        mergeEx.Message.Contains("Automatic merge failed", StringComparison.OrdinalIgnoreCase),
                        "Conflict exception should include git's merge details");
                    AssertEqual(String.Empty, status, "Conflict cleanup should leave no staged or unmerged changes");
                    AssertEqual("main", currentBranch, "Conflict cleanup should return to the target branch");
                    AssertEqual("target change\n", fileContents, "Conflict cleanup should restore the pre-merge working tree");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("MergeBranchLocalAsync Succeeds When TargetCheckout Is A GitWorktree", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string targetRepoDir = Path.Combine(rootDir, "target");
                string landingWorktreeDir = Path.Combine(rootDir, "landing-worktree");

                try
                {
                    Directory.CreateDirectory(sourceDir);
                    await RunGitAsync(sourceDir, "init", "-b", "main").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "core.autocrlf", "false").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "base\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "add", "README.md").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-m", "Initial commit").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "remote", "add", "armada", bareDir).ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "checkout", "-b", "armada/worktree-merge").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "base\nworker change\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-am", "Worker change").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "push", "armada", "armada/worktree-merge").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "clone", "-c", "core.autocrlf=false", bareDir, targetRepoDir).ConfigureAwait(false);
                    await RunGitAsync(targetRepoDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(targetRepoDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await RunGitAsync(targetRepoDir, "checkout", "-b", "hold").ConfigureAwait(false);
                    await RunGitAsync(targetRepoDir, "worktree", "add", landingWorktreeDir, "main").ConfigureAwait(false);

                    await service.MergeBranchLocalAsync(landingWorktreeDir, bareDir, "armada/worktree-merge", "main").ConfigureAwait(false);

                    string currentBranch = (await RunGitAsync(landingWorktreeDir, "rev-parse", "--abbrev-ref", "HEAD").ConfigureAwait(false)).Trim();
                    string mergedReadme = await File.ReadAllTextAsync(Path.Combine(landingWorktreeDir, "README.md")).ConfigureAwait(false);

                    AssertEqual("main", currentBranch, "Landing worktree should stay on the target branch");
                    AssertEqual("base\nworker change\n", mergedReadme, "Landing merge should succeed in a git worktree checkout");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("MergeBranchLocalAsync SameSourceAndTargetBranch FastForwardsFromLocalRepository", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string localBareDir = Path.Combine(rootDir, "armada-local.git");
                string staleRemoteDir = Path.Combine(rootDir, "origin.git");
                string targetDir = Path.Combine(rootDir, "target");

                try
                {
                    Directory.CreateDirectory(sourceDir);
                    await RunGitAsync(sourceDir, "init", "-b", "main").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "core.autocrlf", "false").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "base\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "add", "README.md").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-m", "Initial commit").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, localBareDir).ConfigureAwait(false);
                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, staleRemoteDir).ConfigureAwait(false);
                    await RunGitAsync(rootDir, "clone", "-c", "core.autocrlf=false", staleRemoteDir, targetDir).ConfigureAwait(false);
                    await RunGitAsync(targetDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(targetDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);

                    await RunGitAsync(sourceDir, "remote", "add", "armada-local", localBareDir).ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "base\nlanded locally\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-am", "Local landing").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "push", "armada-local", "main").ConfigureAwait(false);
                    string expectedHead = (await RunGitAsync(sourceDir, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

                    await service.MergeBranchLocalAsync(targetDir, localBareDir, "main", "main").ConfigureAwait(false);

                    string actualHead = (await RunGitAsync(targetDir, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                    string staleOriginHead = (await RunGitAsync(targetDir, "rev-parse", "origin/main").ConfigureAwait(false)).Trim();
                    string commitCount = (await RunGitAsync(targetDir, "rev-list", "--count", "HEAD").ConfigureAwait(false)).Trim();

                    AssertEqual(expectedHead, actualHead, "Configured checkout should reach Armada's locally landed target");
                    AssertTrue(!String.Equals(actualHead, staleOriginHead, StringComparison.Ordinal), "Reconciliation must not depend on stale origin");
                    AssertEqual("2", commitCount, "Reconciliation should fast-forward without creating a merge commit");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("MergeBranchLocalAsync Materializes MissingTargetBranch In Landing Checkout", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string targetDir = Path.Combine(rootDir, "target");

                try
                {
                    Directory.CreateDirectory(sourceDir);
                    await RunGitAsync(sourceDir, "init", "-b", "main").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "core.autocrlf", "false").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "base\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "add", "README.md").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-m", "Initial commit").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);
                    await RunGitAsync(rootDir, "clone", "-c", "core.autocrlf=false", bareDir, targetDir).ConfigureAwait(false);
                    await RunGitAsync(targetDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(targetDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);

                    await RunGitAsync(sourceDir, "remote", "add", "armada", bareDir).ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "checkout", "-b", "armada-v050-live").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "target-only.txt"), "target branch content\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "add", "target-only.txt").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-m", "Create target branch").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "push", "armada", "armada-v050-live").ConfigureAwait(false);

                    await RunGitAsync(sourceDir, "checkout", "-b", "armada/worker-1").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "base\nworker change\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-am", "Worker change").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "push", "armada", "armada/worker-1").ConfigureAwait(false);

                    string missingLocalBranch = (await RunGitAsync(targetDir, "branch", "--list", "armada-v050-live").ConfigureAwait(false)).Trim();
                    AssertEqual(String.Empty, missingLocalBranch, "Landing checkout should not already have the target branch locally");

                    await service.MergeBranchLocalAsync(targetDir, bareDir, "armada/worker-1", "armada-v050-live").ConfigureAwait(false);

                    string currentBranch = (await RunGitAsync(targetDir, "rev-parse", "--abbrev-ref", "HEAD").ConfigureAwait(false)).Trim();
                    string localBranch = (await RunGitAsync(targetDir, "branch", "--list", "armada-v050-live").ConfigureAwait(false)).Trim();
                    string mergedReadme = await File.ReadAllTextAsync(Path.Combine(targetDir, "README.md")).ConfigureAwait(false);
                    string targetBranchFile = await File.ReadAllTextAsync(Path.Combine(targetDir, "target-only.txt")).ConfigureAwait(false);

                    AssertEqual("armada-v050-live", currentBranch, "Landing checkout should end on the materialized target branch");
                    AssertTrue(!String.IsNullOrWhiteSpace(localBranch), "Landing checkout should create a local target branch when it is missing");
                    AssertEqual("base\nworker change\n", mergedReadme, "Landing merge should include worker changes");
                    AssertEqual("target branch content\n", targetBranchFile, "Landing merge should preserve target branch files");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("MergeBranchLocalAsync DirtyLandingCheckout Throws Before Merge", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string targetDir = Path.Combine(rootDir, "target");

                try
                {
                    Directory.CreateDirectory(sourceDir);
                    await RunGitAsync(sourceDir, "init", "-b", "main").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "base\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "add", "README.md").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-m", "Initial commit").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);
                    await RunGitAsync(rootDir, "clone", bareDir, targetDir).ConfigureAwait(false);
                    await RunGitAsync(targetDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(targetDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);

                    await RunGitAsync(sourceDir, "remote", "add", "armada", bareDir).ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "checkout", "-b", "armada/worker-2").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "base\nworker change\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-am", "Worker change").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "push", "armada", "armada/worker-2").ConfigureAwait(false);

                    await File.WriteAllTextAsync(Path.Combine(targetDir, "README.md"), "dirty landing checkout\n").ConfigureAwait(false);

                    InvalidOperationException? ex = null;
                    try
                    {
                        await service.MergeBranchLocalAsync(targetDir, bareDir, "armada/worker-2", "main").ConfigureAwait(false);
                    }
                    catch (InvalidOperationException caught)
                    {
                        ex = caught;
                    }

                    string currentBranch = (await RunGitAsync(targetDir, "rev-parse", "--abbrev-ref", "HEAD").ConfigureAwait(false)).Trim();
                    string fileContents = await File.ReadAllTextAsync(Path.Combine(targetDir, "README.md")).ConfigureAwait(false);

                    AssertNotNull(ex, "Dirty landing checkout should throw");
                    AssertTrue(ex.Message.Contains("contains tracked modifications", StringComparison.Ordinal), "Dirty landing checkout should be rejected with a clear error");
                    AssertEqual("main", currentBranch, "Dirty landing checkout should not switch branches");
                    AssertEqual("dirty landing checkout\n", fileContents, "Dirty landing checkout should remain untouched");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("HasUncommittedTrackedChangesAsync Ignores Untracked Files", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string repoDir = Path.Combine(rootDir, "repo");

                try
                {
                    Directory.CreateDirectory(repoDir);
                    await RunGitAsync(repoDir, "init", "-b", "main").ConfigureAwait(false);
                    await RunGitAsync(repoDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(repoDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(repoDir, "README.md"), "base\n").ConfigureAwait(false);
                    await RunGitAsync(repoDir, "add", "README.md").ConfigureAwait(false);
                    await RunGitAsync(repoDir, "commit", "-m", "Initial commit").ConfigureAwait(false);

                    AssertFalse(await service.HasUncommittedTrackedChangesAsync(repoDir).ConfigureAwait(false), "A committed clean checkout has no tracked changes");

                    // An untracked path (a captain scratch dir is the real case) must not read as a
                    // tracked change: a fast-forward preserves it, so the post-landing sync proceeds.
                    string scratchDir = Path.Combine(repoDir, "scratch-untracked");
                    Directory.CreateDirectory(scratchDir);
                    await File.WriteAllTextAsync(Path.Combine(scratchDir, "note.txt"), "captain scratch\n").ConfigureAwait(false);

                    AssertFalse(await service.HasUncommittedTrackedChangesAsync(repoDir).ConfigureAwait(false), "Untracked files must not count as tracked changes");

                    // A modification to a tracked file must read as a tracked change.
                    await File.WriteAllTextAsync(Path.Combine(repoDir, "README.md"), "tracked modification\n").ConfigureAwait(false);

                    AssertTrue(await service.HasUncommittedTrackedChangesAsync(repoDir).ConfigureAwait(false), "A modified tracked file must count as a tracked change");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("CreateWorktreeAsync Detached AllowsSecondWorktreeForCheckedOutBranch", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string firstWorktree = Path.Combine(rootDir, "first");
                string secondWorktree = Path.Combine(rootDir, "second");

                try
                {
                    SeedTemplateRepository(sourceDir);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);

                    // First worktree checks out main normally (non-detached).
                    await service.CreateWorktreeAsync(bareDir, firstWorktree, "main").ConfigureAwait(false);
                    string firstBranch = (await RunGitAsync(firstWorktree, "rev-parse", "--abbrev-ref", "HEAD").ConfigureAwait(false)).Trim();
                    AssertEqual("main", firstBranch, "First worktree should be on named branch main");

                    // Second worktree on the same bare repo must use detached to avoid the
                    // "already checked out" error that git raises when main is checked out in firstWorktree.
                    await service.CreateWorktreeAsync(bareDir, secondWorktree, "main", "main", detached: true).ConfigureAwait(false);

                    string secondBranch = (await RunGitAsync(secondWorktree, "rev-parse", "--abbrev-ref", "HEAD").ConfigureAwait(false)).Trim();
                    AssertEqual("HEAD", secondBranch, "Second worktree created detached should report HEAD as branch name");

                    string firstCommit = (await RunGitAsync(firstWorktree, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                    string secondCommit = (await RunGitAsync(secondWorktree, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                    AssertEqual(firstCommit, secondCommit, "Both worktrees should point at the same commit");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("CreateWorktreeAsync Detached MissingBranch FallsBackToBaseCommit", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string sourceDir = Path.Combine(rootDir, "source");
                string bareDir = Path.Combine(rootDir, "bare.git");
                string worktreeDir = Path.Combine(rootDir, "detached-fallback");

                try
                {
                    SeedTemplateRepository(sourceDir);

                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, bareDir).ConfigureAwait(false);
                    string baseCommit = (await RunGitAsync(bareDir, "rev-parse", "refs/heads/main").ConfigureAwait(false)).Trim();

                    // Detached request for a branch that exists in neither the bare repo nor origin.
                    // The detached path must fall back to the base branch ref rather than throw or
                    // create a named branch, and the resulting worktree must be detached at base HEAD.
                    await service.CreateWorktreeAsync(bareDir, worktreeDir, "armada/never-existed", "main", detached: true).ConfigureAwait(false);

                    string head = (await RunGitAsync(worktreeDir, "rev-parse", "--abbrev-ref", "HEAD").ConfigureAwait(false)).Trim();
                    AssertEqual("HEAD", head, "Detached fallback worktree should report HEAD as branch name (no named branch created)");

                    string worktreeCommit = (await RunGitAsync(worktreeDir, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                    AssertEqual(baseCommit, worktreeCommit, "Detached fallback worktree should be checked out at the base branch commit");

                    bool fabricatedBranch = (await RunGitAsync(bareDir, "branch", "--list", "armada/never-existed").ConfigureAwait(false)).Trim().Length > 0;
                    AssertFalse(fabricatedBranch, "Detached fallback must not fabricate a named branch for the missing ref");
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("GetConflictedFilesAsync Reports Unmerged Paths", async () =>
            {
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-conflict-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(rootDir);

                try
                {
                    await RunGitAsync(rootDir, "init", "--quiet").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "config", "user.email", "test@armada.local").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "config", "user.name", "Armada Test").ConfigureAwait(false);

                    await File.WriteAllTextAsync(Path.Combine(rootDir, "file.txt"), "base\n").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "add", "file.txt").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "commit", "-m", "base").ConfigureAwait(false);

                    string defaultBranch = (await RunGitAsync(rootDir, "rev-parse", "--abbrev-ref", "HEAD").ConfigureAwait(false)).Trim();

                    await RunGitAsync(rootDir, "checkout", "-b", "conflict-branch").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(rootDir, "file.txt"), "branch-change\n").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "add", "file.txt").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "commit", "-m", "branch change").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "checkout", defaultBranch).ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(rootDir, "file.txt"), "master-change\n").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "add", "file.txt").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "commit", "-m", "master change").ConfigureAwait(false);

                    bool mergeFailed = false;
                    try
                    {
                        await RunGitAsync(rootDir, "merge", "conflict-branch").ConfigureAwait(false);
                    }
                    catch
                    {
                        mergeFailed = true;
                    }
                    AssertTrue(mergeFailed, "the conflicting merge must fail");

                    GitService service = CreateService();
                    IReadOnlyList<string> conflicts = await service.GetConflictedFilesAsync(rootDir).ConfigureAwait(false);
                    AssertEqual(1, conflicts.Count);
                    AssertEqual("file.txt", conflicts[0]);
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("GetConflictedFilesAsync ReturnsEmptyOnCleanWorktree", async () =>
            {
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-conflict-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(rootDir);

                try
                {
                    await RunGitAsync(rootDir, "init", "--quiet").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "config", "user.email", "test@armada.local").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "config", "user.name", "Armada Test").ConfigureAwait(false);

                    await File.WriteAllTextAsync(Path.Combine(rootDir, "file.txt"), "content\n").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "add", "file.txt").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "commit", "-m", "base").ConfigureAwait(false);

                    GitService service = CreateService();
                    IReadOnlyList<string> conflicts = await service.GetConflictedFilesAsync(rootDir).ConfigureAwait(false);
                    AssertEqual(0, conflicts.Count);
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            await RunTest("GetConflictedFilesAsync NullPath Throws", async () =>
            {
                GitService service = CreateService();
                await AssertThrowsAsync<ArgumentNullException>(() => service.GetConflictedFilesAsync(null!)).ConfigureAwait(false);
            });

            await RunTest("GetConflictedFilesAsync reports one unmerged path when the name contains a quotation mark", async () =>
            {
                GitService service = CreateService();
                string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                string conflictName = "odd \"name\".txt";

                try
                {
                    Directory.CreateDirectory(rootDir);
                    await RunGitAsync(rootDir, "init", "-b", "main").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);

                    await File.WriteAllTextAsync(Path.Combine(rootDir, conflictName), "base\n").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "add", "--", conflictName).ConfigureAwait(false);
                    await RunGitAsync(rootDir, "commit", "-m", "base").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "checkout", "-b", "conflict-branch").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(rootDir, conflictName), "branch-change\n").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "add", "--", conflictName).ConfigureAwait(false);
                    await RunGitAsync(rootDir, "commit", "-m", "branch change").ConfigureAwait(false);

                    await RunGitAsync(rootDir, "checkout", "main").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(rootDir, conflictName), "main-change\n").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "add", "--", conflictName).ConfigureAwait(false);
                    await RunGitAsync(rootDir, "commit", "-m", "main change").ConfigureAwait(false);

                    bool mergeFailed = false;
                    try
                    {
                        await RunGitAsync(rootDir, "merge", "conflict-branch").ConfigureAwait(false);
                    }
                    catch (InvalidOperationException)
                    {
                        mergeFailed = true;
                    }
                    AssertTrue(mergeFailed, "the conflicting merge must fail");

                    IReadOnlyList<string> conflicts = await service.GetConflictedFilesAsync(rootDir).ConfigureAwait(false);
                    AssertEqual(1, conflicts.Count, "A quoted name is one unmerged path, not a C-quoted string or several lines. Got: " + String.Join(" | ", conflicts));
                    AssertEqual(conflictName, conflicts[0]);
                }
                finally
                {
                    if (Directory.Exists(rootDir))
                    {
                        try { Directory.Delete(rootDir, true); }
                        catch { }
                    }
                }
            });

            if (OperatingSystem.IsWindows())
            {
                SkipTest(
                    "IsWorktreeRegisteredAsync reports a worktree path that contains a newline",
                    "Windows paths cannot contain a newline.");
            }
            else
            {
                await RunTest("IsWorktreeRegisteredAsync reports a worktree path that contains a newline", async () =>
                {
                    GitService service = CreateService();
                    string rootDir = Path.Combine(Path.GetTempPath(), "armada-gitservice-" + Guid.NewGuid().ToString("N"));
                    string repoDir = Path.Combine(rootDir, "repo");
                    string worktreeDir = Path.Combine(rootDir, "check" + "\n" + "out");
                    string prefixDir = Path.Combine(rootDir, "check");

                    try
                    {
                        Directory.CreateDirectory(repoDir);
                        await RunGitAsync(repoDir, "init", "-b", "main").ConfigureAwait(false);
                        await RunGitAsync(repoDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                        await RunGitAsync(repoDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                        await RunGitAsync(repoDir, "commit", "--allow-empty", "-m", "base").ConfigureAwait(false);
                        await RunGitAsync(repoDir, "worktree", "add", "--detach", "--", worktreeDir, "HEAD").ConfigureAwait(false);

                        bool registered = await service.IsWorktreeRegisteredAsync(repoDir, worktreeDir).ConfigureAwait(false);
                        AssertTrue(registered, "A registered worktree whose path contains a newline is registered");
                        bool prefixRegistered = await service.IsWorktreeRegisteredAsync(repoDir, prefixDir).ConfigureAwait(false);
                        AssertFalse(prefixRegistered, "The path before the newline is not a separate worktree");
                    }
                    finally
                    {
                        try
                        {
                            if (Directory.Exists(worktreeDir))
                                await RunGitAsync(repoDir, "worktree", "remove", "--force", "--", worktreeDir).ConfigureAwait(false);
                        }
                        catch { }
                        if (Directory.Exists(rootDir))
                        {
                            try { Directory.Delete(rootDir, true); }
                            catch { }
                        }
                    }
                });
            }

            await RunTest("ResolveTrackedPathSuffixAsync_NestedFileCitedByBasename_Resolves", async () =>
            {
                // Regression: git ls-tree does not support the ':(glob)' pathspec magic, so the
                // suffix resolver used to throw on every call and report a present nested file as
                // absent (e.g. src/Project/Project.Core/.../Foo.cs cited as Foo.cs).
                string rootDir = Path.Combine(Path.GetTempPath(), "armada_gitsvc_suffix_" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(rootDir);
                    string repoDir = Path.Combine(rootDir, "repo");
                    Directory.CreateDirectory(repoDir);
                    await RunGitAsync(repoDir, "init", "-b", "main").ConfigureAwait(false);
                    await RunGitAsync(repoDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(repoDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);

                    string nestedDir = Path.Combine(repoDir, "src", "Consumer", "Consumer.Core", "Feature", "Area");
                    Directory.CreateDirectory(nestedDir);
                    await File.WriteAllTextAsync(Path.Combine(nestedDir, "WidgetCatalog.cs"), "// nested").ConfigureAwait(false);
                    await RunGitAsync(repoDir, "add", ".").ConfigureAwait(false);
                    await RunGitAsync(repoDir, "commit", "-m", "Add nested file").ConfigureAwait(false);

                    GitService git = CreateService();

                    bool existsAtRoot = await git.PathExistsOnRevisionAsync(repoDir, "HEAD", "WidgetCatalog.cs").ConfigureAwait(false);
                    AssertFalse(existsAtRoot, "A nested file is not tracked at the repo root by its bare name");

                    string? resolved = await git.ResolveTrackedPathSuffixAsync(repoDir, "HEAD", "WidgetCatalog.cs").ConfigureAwait(false);
                    AssertNotNull(resolved, "The suffix resolver must find the single nested file cited by basename");
                    AssertTrue(resolved!.EndsWith("Consumer.Core/Feature/Area/WidgetCatalog.cs", StringComparison.Ordinal),
                        "Resolved path should be the nested Consumer.Core file, got: " + resolved);
                }
                finally
                {
                    try { Directory.Delete(rootDir, true); } catch { }
                }
            });

            await RunTest("ResolveTrackedPathSuffixAsync_AmbiguousBasename_ReturnsNull", async () =>
            {
                // Two tracked files share a basename: the resolver must refuse rather than assert one
                // candidate, because asserting one of several is how a brief sends a captain wrong.
                string rootDir = Path.Combine(Path.GetTempPath(), "armada_gitsvc_ambig_" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(rootDir);
                    string repoDir = Path.Combine(rootDir, "repo");
                    Directory.CreateDirectory(repoDir);
                    await RunGitAsync(repoDir, "init", "-b", "main").ConfigureAwait(false);
                    await RunGitAsync(repoDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(repoDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);

                    string dirA = Path.Combine(repoDir, "src", "A");
                    string dirB = Path.Combine(repoDir, "src", "B");
                    Directory.CreateDirectory(dirA);
                    Directory.CreateDirectory(dirB);
                    await File.WriteAllTextAsync(Path.Combine(dirA, "Shared.cs"), "// a").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(dirB, "Shared.cs"), "// b").ConfigureAwait(false);
                    await RunGitAsync(repoDir, "add", ".").ConfigureAwait(false);
                    await RunGitAsync(repoDir, "commit", "-m", "Add duplicate basenames").ConfigureAwait(false);

                    GitService git = CreateService();
                    string? resolved = await git.ResolveTrackedPathSuffixAsync(repoDir, "HEAD", "Shared.cs").ConfigureAwait(false);
                    AssertTrue(resolved == null, "An ambiguous basename must not resolve to a single path");
                }
                finally
                {
                    try { Directory.Delete(rootDir, true); } catch { }
                }
            });

            await RunTest("A cited directory and a case-only miss resolve to the tracked path, at HEAD and on a pinned revision", async () =>
            {
                // A test project directory cited by name is present; reporting it absent tells a captain to
                // create a project that already exists. A path spelled in the wrong case names a file the
                // repository holds under another spelling, so the real spelling is the answer.
                string rootDir = Path.Combine(Path.GetTempPath(), "armada_gitsvc_dirs_" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(rootDir);
                    string repoDir = Path.Combine(rootDir, "repo");
                    Directory.CreateDirectory(repoDir);
                    await RunGitAsync(repoDir, "init", "-b", "main").ConfigureAwait(false);
                    await RunGitAsync(repoDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(repoDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);

                    string testsDir = Path.Combine(repoDir, "tests", "Widget.Core.Tests");
                    Directory.CreateDirectory(testsDir);
                    await File.WriteAllTextAsync(Path.Combine(testsDir, "WidgetTests.cs"), "// tests").ConfigureAwait(false);
                    Directory.CreateDirectory(Path.Combine(repoDir, "docs"));
                    await File.WriteAllTextAsync(Path.Combine(repoDir, "docs", "README.md"), "# docs").ConfigureAwait(false);
                    await RunGitAsync(repoDir, "add", ".").ConfigureAwait(false);
                    await RunGitAsync(repoDir, "commit", "-m", "Add a test project and docs").ConfigureAwait(false);
                    string revision = (await RunGitAsync(repoDir, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

                    GitService git = CreateService();

                    AssertEqual("tests/Widget.Core.Tests",
                        await git.ResolveTrackedPathSuffixAsync(repoDir, "HEAD", "Widget.Core.Tests").ConfigureAwait(false),
                        "a directory cited by its own name resolves to the tracked directory");
                    AssertEqual("tests/Widget.Core.Tests",
                        await git.ResolveTrackedPathSuffixAsync(repoDir, "HEAD", "tests/Widget.Core.Tests/").ConfigureAwait(false),
                        "a trailing slash does not hide a tracked directory");
                    AssertEqual("docs/README.md",
                        await git.ResolveTrackedPathSuffixAsync(repoDir, "HEAD", "Docs/readme.md").ConfigureAwait(false),
                        "a case-only miss resolves to the repository's spelling");

                    AssertEqual("tests/Widget.Core.Tests",
                        await git.ResolveAnchorPathOnRevisionAsync(repoDir, revision, "tests/Widget.Core.Tests").ConfigureAwait(false),
                        "a pinned anchor on a directory path resolves to that directory");
                    AssertEqual("tests/Widget.Core.Tests",
                        await git.ResolveAnchorPathOnRevisionAsync(repoDir, revision, "Widget.Core.Tests").ConfigureAwait(false),
                        "a pinned anchor on a directory suffix resolves to that directory");
                    AssertEqual("docs/README.md",
                        await git.ResolveAnchorPathOnRevisionAsync(repoDir, revision, "Docs/readme.md").ConfigureAwait(false),
                        "a pinned anchor on a case-only miss resolves to the repository's spelling");
                    AssertEqual("absent",
                        await git.ResolveAnchorPathOnRevisionAsync(repoDir, revision, "repo/readme.md").ConfigureAwait(false) ?? "absent",
                        "a pinned anchor never resolves a path under a directory the repository does not hold");
                }
                finally
                {
                    try { Directory.Delete(rootDir, true); } catch { }
                }
            });

            await RunTest("A dock snapshot saves uncommitted and untracked work to the next recover branch without touching the dock", async () =>
            {
                // A stalled captain's dock is reclaimed after its last recovery fails; the snapshot is the only
                // copy of the work it never committed, so it must hold that work and leave the dock exactly as it was.
                string rootDir = Path.Combine(Path.GetTempPath(), "armada_gitsvc_snapshot_" + Guid.NewGuid().ToString("N"));
                try
                {
                    string seed = Path.Combine(rootDir, "seed");
                    string bare = Path.Combine(rootDir, "vessel.git");
                    string dock = Path.Combine(rootDir, "dock");
                    SeedTemplateRepository(seed);
                    await RunGitAsync(rootDir, "clone", "--bare", seed, bare).ConfigureAwait(false);
                    await RunGitAsync(bare, "worktree", "add", "-b", "armada/worker/example", dock).ConfigureAwait(false);
                    await RunGitAsync(dock, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(dock, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    string headBefore = (await RunGitAsync(dock, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

                    await File.WriteAllTextAsync(Path.Combine(dock, "README.md"), "staged edit").ConfigureAwait(false);
                    await RunGitAsync(dock, "add", "README.md").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(dock, "README.md"), "unstaged edit").ConfigureAwait(false);
                    Directory.CreateDirectory(Path.Combine(dock, "src"));
                    await File.WriteAllTextAsync(Path.Combine(dock, "src", "ExampleReader.cs"), "// new").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(dock, ".gitignore"), "*.log\n").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(dock, "build.log"), "ignored").ConfigureAwait(false);
                    string statusBefore = await RunGitAsync(dock, "status", "--porcelain").ConfigureAwait(false);
                    string stagedBefore = await RunGitAsync(dock, "diff", "--cached", "--name-only").ConfigureAwait(false);

                    GitService git = CreateService();
                    DockWorkSnapshot first = await git.SnapshotDockWorkAsync(dock, "msn_snapshot", "Example snapshot").ConfigureAwait(false);

                    AssertEqual(Armada.Core.Enums.DockWorkSnapshotStatusEnum.Saved, first.Status, first.Message);
                    AssertEqual("refs/heads/recover/msn_snapshot-1", first.RefName ?? "", "the first snapshot takes number 1");
                    AssertEqual("unstaged edit", (await RunGitAsync(bare, "show", first.RefName + ":README.md").ConfigureAwait(false)).Trim(),
                        "the snapshot holds the working-tree content, not the staged content");
                    string files = await RunGitAsync(bare, "ls-tree", "-r", "--name-only", first.RefName!).ConfigureAwait(false);
                    AssertContains("src/ExampleReader.cs", files, "an untracked file is saved");
                    AssertFalse(files.Contains("build.log", StringComparison.Ordinal), "an ignored file is not saved");
                    AssertEqual(headBefore, (await RunGitAsync(bare, "rev-parse", first.RefName + "^").ConfigureAwait(false)).Trim(),
                        "the snapshot's parent is the dock's HEAD, so the branch commits are kept too");

                    AssertEqual(headBefore, (await RunGitAsync(dock, "rev-parse", "HEAD").ConfigureAwait(false)).Trim(), "the dock's HEAD does not move");
                    AssertEqual("refs/heads/armada/worker/example", (await RunGitAsync(dock, "symbolic-ref", "HEAD").ConfigureAwait(false)).Trim(),
                        "the dock stays on its branch");
                    AssertEqual(statusBefore, await RunGitAsync(dock, "status", "--porcelain").ConfigureAwait(false), "the dock's files are unchanged");
                    AssertEqual(stagedBefore, await RunGitAsync(dock, "diff", "--cached", "--name-only").ConfigureAwait(false), "the dock's index is unchanged");

                    DockWorkSnapshot repeat = await git.SnapshotDockWorkAsync(dock, "msn_snapshot", "Example snapshot").ConfigureAwait(false);
                    AssertEqual(Armada.Core.Enums.DockWorkSnapshotStatusEnum.AlreadySaved, repeat.Status, "the same work is not saved twice");
                    AssertEqual(first.RefName ?? "", repeat.RefName ?? "", "the repeat names the branch that holds the work");

                    await File.WriteAllTextAsync(Path.Combine(dock, "src", "ExampleReader.cs"), "// changed").ConfigureAwait(false);
                    DockWorkSnapshot second = await git.SnapshotDockWorkAsync(dock, "msn_snapshot", "Example snapshot").ConfigureAwait(false);
                    AssertEqual("refs/heads/recover/msn_snapshot-2", second.RefName ?? "", "new work takes the next number");
                    AssertEqual(first.CommitSha ?? "", (await RunGitAsync(bare, "rev-parse", first.RefName!).ConfigureAwait(false)).Trim(),
                        "an earlier snapshot is never moved");
                }
                finally
                {
                    try { Directory.Delete(rootDir, true); } catch { }
                }
            });

            await RunTest("A dock snapshot of a clean dock writes no recover branch", async () =>
            {
                string rootDir = Path.Combine(Path.GetTempPath(), "armada_gitsvc_snapshot_clean_" + Guid.NewGuid().ToString("N"));
                try
                {
                    string repo = Path.Combine(rootDir, "repo");
                    SeedTemplateRepository(repo);

                    DockWorkSnapshot snapshot = await CreateService().SnapshotDockWorkAsync(repo, "msn_clean", "Example snapshot").ConfigureAwait(false);

                    AssertEqual(Armada.Core.Enums.DockWorkSnapshotStatusEnum.NoChanges, snapshot.Status, snapshot.Message);
                    AssertFalse(snapshot.HasRef, "no branch is named");
                    AssertEqual("", (await RunGitAsync(repo, "for-each-ref", "refs/heads/recover/").ConfigureAwait(false)).Trim(), "no recover branch is written");
                }
                finally
                {
                    try { Directory.Delete(rootDir, true); } catch { }
                }
            });

            await RunTest("GetChangedFilesSinceAsync leaves untracked scratch files out of the changed set but keeps real work", async () =>
            {
                string rootDir = Path.Combine(Path.GetTempPath(), "armada_gitsvc_scratch_" + Guid.NewGuid().ToString("N"));
                try
                {
                    string repo = Path.Combine(rootDir, "repo");
                    SeedTemplateRepository(repo);
                    string start = (await RunGitAsync(repo, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                    GitService git = CreateService();

                    await File.WriteAllTextAsync(Path.Combine(repo, "README.md.backup"), "x").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(repo, "notes.txt~"), "x").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(repo, "merge.orig"), "x").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(repo, ".README.md.swp"), "x").ConfigureAwait(false);
                    Directory.CreateDirectory(Path.Combine(repo, "docs"));
                    await File.WriteAllTextAsync(Path.Combine(repo, "docs", "old.rej"), "x").ConfigureAwait(false);

                    IReadOnlyList<string> scratchOnly = await git.GetChangedFilesSinceAsync(repo, start).ConfigureAwait(false);
                    AssertEqual(0, scratchOnly.Count, "a run that left only scratch files has no changes: " + String.Join(", ", scratchOnly));

                    await File.WriteAllTextAsync(Path.Combine(repo, "docs", "guide.md"), "real").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "edited").ConfigureAwait(false);
                    IReadOnlyList<string> withWork = await git.GetChangedFilesSinceAsync(repo, start).ConfigureAwait(false);
                    AssertEqual("docs/guide.md|README.md", String.Join("|", withWork), "real untracked and tracked changes still count");

                    // A scratch-named file that is tracked is repository content and still counts when it changes.
                    await File.WriteAllTextAsync(Path.Combine(repo, "kept.bak"), "tracked").ConfigureAwait(false);
                    await RunGitAsync(repo, "add", "kept.bak").ConfigureAwait(false);
                    await RunGitAsync(repo, "commit", "-m", "Track a deliverable named like a backup").ConfigureAwait(false);
                    IReadOnlyList<string> afterCommit = await git.GetChangedFilesSinceAsync(repo, start).ConfigureAwait(false);
                    AssertContains("kept.bak", String.Join("|", afterCommit), "a committed file counts whatever its name");
                }
                finally
                {
                    try { Directory.Delete(rootDir, true); } catch { }
                }
            }).ConfigureAwait(false);

            await RunTest("MergeBranchLocalWithPolicyAsync keeps both sides when CHANGELOG.md is the only conflict", async () =>
            {
                string rootDir = Path.Combine(Path.GetTempPath(), "armada_gitsvc_changelog_" + Guid.NewGuid().ToString("N"));
                try
                {
                    string source = Path.Combine(rootDir, "source");
                    string target = Path.Combine(rootDir, "target");
                    SeedTemplateRepository(source);
                    await File.WriteAllTextAsync(Path.Combine(source, "CHANGELOG.md"), "# Changelog\n\n- base entry\n").ConfigureAwait(false);
                    await RunGitAsync(source, "add", "CHANGELOG.md").ConfigureAwait(false);
                    await RunGitAsync(source, "commit", "-m", "Add changelog").ConfigureAwait(false);
                    await RunGitAsync(source, "checkout", "-b", "armada/mission/changelog").ConfigureAwait(false);
                    await File.AppendAllTextAsync(Path.Combine(source, "CHANGELOG.md"), "- mission entry\n").ConfigureAwait(false);
                    await RunGitAsync(source, "commit", "-a", "-m", "Mission release note").ConfigureAwait(false);
                    await RunGitAsync(source, "checkout", "main").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "clone", source, target).ConfigureAwait(false);
                    await RunGitAsync(target, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(target, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await File.AppendAllTextAsync(Path.Combine(target, "CHANGELOG.md"), "- target entry\n").ConfigureAwait(false);
                    await RunGitAsync(target, "commit", "-a", "-m", "Target release note").ConfigureAwait(false);

                    await CreateService().MergeBranchLocalWithPolicyAsync(target, source, "armada/mission/changelog", "main", null, true).ConfigureAwait(false);

                    string changelog = await File.ReadAllTextAsync(Path.Combine(target, "CHANGELOG.md")).ConfigureAwait(false);
                    AssertContains("- base entry", changelog);
                    AssertContains("- mission entry", changelog, "the mission's entry is kept");
                    AssertContains("- target entry", changelog, "the target's entry is kept");
                    AssertFalse(changelog.Contains("<<<<<<<", StringComparison.Ordinal), "no conflict markers remain");
                    AssertEqual("", (await RunGitAsync(target, "status", "--porcelain", "--untracked-files=all").ConfigureAwait(false)).Trim(), "the resolver leaves no stray files");
                    AssertEqual(3, (await RunGitAsync(target, "rev-list", "--parents", "-n", "1", "HEAD").ConfigureAwait(false)).Trim().Split(' ').Length, "the landing is a merge commit");
                }
                finally
                {
                    try { Directory.Delete(rootDir, true); } catch { }
                }
            }).ConfigureAwait(false);

            foreach (string scenario in new[] { "docs-add", "changelog-edit", "changelog-delete", "disabled", "legacy-docs", "legacy-changelog-edit", "commit-fail" })
            {
                await RunTest("MergeBranchLocalWithPolicyAsync handles " + scenario, async () =>
                {
                    string rootDir = Path.Combine(Path.GetTempPath(), "armada_markdown_merge_" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        string source = Path.Combine(rootDir, "source");
                        string target = Path.Combine(rootDir, "target");
                        string relative = (scenario.StartsWith("docs-", StringComparison.Ordinal) || scenario == "legacy-docs") ? "docs/guide.md" : "CHANGELOG.md";
                        SeedTemplateRepository(source);
                        Directory.CreateDirectory(Path.Combine(source, "docs"));
                        await File.WriteAllTextAsync(Path.Combine(source, relative), "# Guide\n\n- base entry\n").ConfigureAwait(false);
                        await RunGitAsync(source, "add", relative).ConfigureAwait(false);
                        await RunGitAsync(source, "commit", "-m", "Base documentation").ConfigureAwait(false);
                        await RunGitAsync(source, "checkout", "-b", "mission-docs").ConfigureAwait(false);
                        string missionText = (scenario == "changelog-edit" || scenario == "legacy-changelog-edit") ? "# Guide\n\n- changed entry\n"
                            : scenario == "changelog-delete" ? "# Guide\n\n" : "# Guide\n\n- base entry\n- mission entry\n";
                        await File.WriteAllTextAsync(Path.Combine(source, relative), missionText).ConfigureAwait(false);
                        await RunGitAsync(source, "commit", "-a", "-m", "Mission documentation").ConfigureAwait(false);
                        await RunGitAsync(source, "checkout", "main").ConfigureAwait(false);
                        await RunGitAsync(rootDir, "clone", source, target).ConfigureAwait(false);
                        await RunGitAsync(target, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                        await RunGitAsync(target, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                        await File.WriteAllTextAsync(Path.Combine(target, relative), scenario == "changelog-delete" || scenario == "changelog-edit" || scenario == "legacy-changelog-edit"
                            ? "# Guide\n\n- target replacement\n" : "# Guide\n\n- base entry\n- target entry\n").ConfigureAwait(false);
                        await RunGitAsync(target, "commit", "-a", "-m", "Target documentation").ConfigureAwait(false);
                        string before = (await RunGitAsync(target, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                        if (scenario == "commit-fail")
                        {
                            string hook = Path.Combine(target, ".git", "hooks", "pre-commit");
                            await File.WriteAllTextAsync(hook, "#!/bin/sh\nexit 1\n").ConfigureAwait(false);
                            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                        }
                        List<string> resolved = new List<string>();
                        InvalidOperationException? failure = null;
                        try
                        {
                            if (scenario.StartsWith("legacy-", StringComparison.Ordinal)) await CreateService().MergeBranchLocalAsync(target, source, "mission-docs", "main").ConfigureAwait(false);
                            else await CreateService().MergeBranchLocalWithPolicyAsync(target, source, "mission-docs", "main", null,
                                scenario != "disabled", resolved.Add).ConfigureAwait(false);
                        }
                        catch (InvalidOperationException ex) { failure = ex; }
                        if (scenario == "docs-add")
                        {
                            AssertNull(failure, "add-only documentation resolves");
                            string text = await File.ReadAllTextAsync(Path.Combine(target, relative)).ConfigureAwait(false);
                            AssertContains("- base entry\n- target entry\n- mission entry\n", text, "target additions precede mission additions");
                            AssertEqual(relative, String.Join("|", resolved), "the caller receives every auto-resolved path");
                        }
                        else if (scenario == "legacy-changelog-edit")
                        {
                            AssertNull(failure, "legacy sync retains the base sole-CHANGELOG union behavior");
                            string text = await File.ReadAllTextAsync(Path.Combine(target, relative)).ConfigureAwait(false);
                            AssertContains("target replacement", text);
                            AssertContains("changed entry", text);
                        }
                        else
                        {
                            AssertNotNull(failure, "edit/delete conflicts and the disabled policy refuse resolution");
                            AssertEqual(before, (await RunGitAsync(target, "rev-parse", "HEAD").ConfigureAwait(false)).Trim(), "refusal leaves target unchanged");
                            AssertEqual(0, resolved.Count, "a refusal reports no successful resolution");
                        }
                        AssertEqual("", (await RunGitAsync(target, "status", "--porcelain", "--untracked-files=all").ConfigureAwait(false)).Trim(), "no merge state or temporary files remain");
                    }
                    finally
                    {
                        try { Directory.Delete(rootDir, true); } catch (Exception ex) { Console.WriteLine("Test cleanup failed: " + ex.Message); }
                    }
                }).ConfigureAwait(false);
            }

            await RunTest("MergeBranchLocalAsync still fails and restores the target when a code file conflicts beside CHANGELOG.md", async () =>
            {
                string rootDir = Path.Combine(Path.GetTempPath(), "armada_gitsvc_changelog_code_" + Guid.NewGuid().ToString("N"));
                try
                {
                    string source = Path.Combine(rootDir, "source");
                    string target = Path.Combine(rootDir, "target");
                    SeedTemplateRepository(source);
                    await File.WriteAllTextAsync(Path.Combine(source, "CHANGELOG.md"), "# Changelog\n\n- base entry\n").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(source, "Program.cs"), "original line\n").ConfigureAwait(false);
                    await RunGitAsync(source, "add", "CHANGELOG.md", "Program.cs").ConfigureAwait(false);
                    await RunGitAsync(source, "commit", "-m", "Add changelog and code").ConfigureAwait(false);
                    await RunGitAsync(source, "checkout", "-b", "armada/mission/code").ConfigureAwait(false);
                    await File.AppendAllTextAsync(Path.Combine(source, "CHANGELOG.md"), "- mission entry\n").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(source, "Program.cs"), "mission line\n").ConfigureAwait(false);
                    await RunGitAsync(source, "commit", "-a", "-m", "Mission change").ConfigureAwait(false);
                    await RunGitAsync(source, "checkout", "main").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "clone", source, target).ConfigureAwait(false);
                    await RunGitAsync(target, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(target, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await File.AppendAllTextAsync(Path.Combine(target, "CHANGELOG.md"), "- target entry\n").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(target, "Program.cs"), "target line\n").ConfigureAwait(false);
                    await RunGitAsync(target, "commit", "-a", "-m", "Target change").ConfigureAwait(false);
                    string targetBefore = (await RunGitAsync(target, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

                    InvalidOperationException? failure = null;
                    try { await CreateService().MergeBranchLocalAsync(target, source, "armada/mission/code", "main").ConfigureAwait(false); }
                    catch (InvalidOperationException ex) { failure = ex; }

                    AssertNotNull(failure, "a code conflict still fails the landing");
                    AssertEqual(targetBefore, (await RunGitAsync(target, "rev-parse", "HEAD").ConfigureAwait(false)).Trim(), "the target is restored");
                    AssertEqual("", (await RunGitAsync(target, "status", "--porcelain", "--untracked-files=all").ConfigureAwait(false)).Trim(), "no merge state or stray files remain");
                }
                finally
                {
                    try { Directory.Delete(rootDir, true); } catch { }
                }
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Place an independent repository on branch main with one "Initial commit" adding README.md, and the
        /// test user configured, at <paramref name="destination"/>. The repository is a copy of the shared
        /// prepared template moved into place, so no git process runs per case.
        /// </summary>
        /// <param name="destination">Directory to create; its parent is created when absent.</param>
        internal static void SeedTemplateRepository(string destination)
        {
            string? parent = Path.GetDirectoryName(destination);
            if (!String.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            Directory.Move(global::Test.Shared.Infrastructure.TestGitRepoHelper.CreateWorkingRepoCopy(), destination);
        }

        private static async Task SeedOriginAsync(string origin)
        {
            Directory.CreateDirectory(origin);
            await RunGitAsync(origin, "init", "-b", "main").ConfigureAwait(false);
            await RunGitAsync(origin, "config", "user.name", "Armada Tests").ConfigureAwait(false);
            await RunGitAsync(origin, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(origin, "seed.txt"), "seed").ConfigureAwait(false);
            await RunGitAsync(origin, "add", "seed.txt").ConfigureAwait(false);
            await RunGitAsync(origin, "commit", "-m", "Initial").ConfigureAwait(false);
        }

        private static async Task CommitAsync(string repository, string branch, string fileName)
        {
            await RunGitAsync(repository, "checkout", branch).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(repository, fileName), Guid.NewGuid().ToString("N")).ConfigureAwait(false);
            await RunGitAsync(repository, "add", fileName).ConfigureAwait(false);
            await RunGitAsync(repository, "commit", "-m", "Change " + fileName).ConfigureAwait(false);
            await RunGitAsync(repository, "checkout", "main").ConfigureAwait(false);
        }

        internal static Task<string> RunGitAsync(string workingDirectory, params string[] args)
        {
            return RunGitAsync(workingDirectory, null, args);
        }

        internal static async Task<string> RunGitAsync(string workingDirectory, IReadOnlyDictionary<string, string>? environment, params string[] args)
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

            if (environment != null)
            {
                foreach (KeyValuePair<string, string> variable in environment)
                {
                    startInfo.Environment[variable.Key] = variable.Value;
                }
            }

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
                throw new InvalidOperationException("git failed (exit " + process.ExitCode + "): " + stderr.Trim());
            }

            return stdout;
        }

        private sealed class CapturingPullRequestService : IPullRequestService
        {
            public string? Branch { get; private set; }
            public string? BaseBranch { get; private set; }
            public string? Title { get; private set; }
            public string? Body { get; private set; }

            public Task<string> CreateAsync(string branch, string baseBranch, string title, string body, CancellationToken token = default)
            {
                Branch = branch;
                BaseBranch = baseBranch;
                Title = title;
                Body = body;
                return Task.FromResult("https://example.invalid/pr/1");
            }

            public Task<bool> IsMergedAsync(string prUrl, CancellationToken token = default)
            {
                return Task.FromResult(false);
            }
        }

        private sealed class RecordingHarborGit : IHarborCheckoutOperations
        {
            public HarborGitOperationRequest? Request { get; private set; }
            public bool MergeAcknowledged { get; set; } = true;

            public Task<HarborGitOperationResult> ExecuteGitAsync(string address, HarborGitOperationRequest request, CancellationToken token = default)
            {
                Request = request;
                return Task.FromResult(new HarborGitOperationResult { Text = "https://example.invalid/pr/2", Flag = MergeAcknowledged, Paths = request.Operation == HarborGitOperationEnum.MergeBranchLocal && !request.AutoResolveAddOnlyMarkdown
                    ? new List<string>() : new List<string> { "docs/guide.md" } });
            }
        }
    }
}
