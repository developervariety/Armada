namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Recovery;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using StubGitService = global::Test.Shared.Infrastructure.StubGitService;
    using TestResourcePressure = global::Test.Shared.Infrastructure.TestResourcePressure;

    /// <summary>
    /// The bounded landing-conflict rework round for parallel slices: who qualifies, the one-round marker, and the
    /// requeue with the conflicted files named in the brief and in the event.
    /// </summary>
    public sealed class LandingConflictReworkTests : TestSuite
    {
        #region Public-Members

        /// <inheritdoc />
        public override string Name => "Landing Conflict Rework";

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("Qualifies_OnlyAParallelSliceWithAContentConflictAndNoEarlierRound", () =>
            {
                List<string> files = new List<string> { "src/a.cs" };
                Mission slice = Slice();
                AssertTrue(MergeQueueService.QualifiesForConflictRework(slice, true, files, false));
                AssertFalse(MergeQueueService.QualifiesForConflictRework(slice, false, files, false), "a non-conflict failure keeps the ordinary path");
                AssertFalse(MergeQueueService.QualifiesForConflictRework(slice, true, new List<string>(), false), "no named files, no rework");
                AssertFalse(MergeQueueService.QualifiesForConflictRework(slice, true, files, true), "one round only");
                AssertFalse(MergeQueueService.QualifiesForConflictRework(new Mission("m", "d") { Status = MissionStatusEnum.WorkProduced }, true, files, false),
                    "work without owned paths is not a parallel slice");
                Mission evaluation = Slice();
                evaluation.IsEvaluation = true;
                AssertFalse(MergeQueueService.QualifiesForConflictRework(evaluation, true, files, false), "evaluation work is never reworked");
                Mission done = Slice();
                done.Status = MissionStatusEnum.Complete;
                AssertFalse(MergeQueueService.QualifiesForConflictRework(done, true, files, false));
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("AlreadyUsed_ReadsTheNoteOrTheEvent", () =>
            {
                Mission slice = Slice();
                AssertFalse(MergeQueueService.ConflictReworkAlreadyUsed(slice, new List<ArmadaEvent>()));
                AssertTrue(MergeQueueService.ConflictReworkAlreadyUsed(slice,
                    new List<ArmadaEvent> { new ArmadaEvent(MergeQueueService.LandingConflictReworkEventType, "x") }));
                slice.Description = "Do work.\n\n" + MergeQueueService.LandingConflictReworkHeading + "\n...";
                AssertTrue(MergeQueueService.ConflictReworkAlreadyUsed(slice, null));

                string note = MergeQueueService.BuildConflictReworkNote("main", Enumerable.Range(0, 105).Select(i => "f" + i + ".cs").ToList());
                AssertContains("`main`", note);
                AssertContains("- `f0.cs`", note);
                AssertContains("(5 more not listed)", note);
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("TryRework_RequeuesTheSliceOnceAndRecordsTheConflictedFiles", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;
                    MergeQueueService service = new MergeQueueService(logging, testDb.Driver, new ArmadaSettings(), new StubGitService(), new MergeFailureClassifier());

                    Vessel origVessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("slice-a-vessel", "https://github.com/example/repo.git")).ConfigureAwait(false);
                    Captain origCaptain = await testDb.Driver.Captains.CreateAsync(new Captain("cpt_orig")
                    {
                        State = CaptainStateEnum.Idle
                    }).ConfigureAwait(false);
                    Dock origDock = await testDb.Driver.Docks.CreateAsync(new Dock
                    {
                        VesselId = origVessel.Id,
                        CaptainId = origCaptain.Id,
                        BranchName = "armada/slice-a",
                        Active = false
                    }).ConfigureAwait(false);

                    Mission slice = Slice();
                    slice.VesselId = origVessel.Id;
                    slice.Description = "Implement slice A.";
                    slice.BranchName = "armada/slice-a";
                    slice.CaptainId = origCaptain.Id;
                    slice.DockId = origDock.Id;
                    slice.ProcessId = 43210;
                    slice.StartedUtc = DateTime.UtcNow.AddMinutes(-5);
                    slice.ProcessStartedUtc = DateTime.UtcNow.AddMinutes(-5);
                    slice.AgentOutput = "stale output";
                    slice.AssignmentState = MissionAssignmentStateEnum.Assigned;
                    slice = await testDb.Driver.Missions.CreateAsync(slice).ConfigureAwait(false);
                    MergeEntry entry = new MergeEntry
                    {
                        MissionId = slice.Id,
                        BranchName = "armada/slice-a",
                        TargetBranch = "main",
                        Status = MergeStatusEnum.Failed,
                        CreatedUtc = DateTime.UtcNow,
                        LastUpdateUtc = DateTime.UtcNow
                    };
                    entry = await testDb.Driver.MergeEntries.CreateAsync(entry).ConfigureAwait(false);
                    List<string> files = new List<string> { "src/shared/Registry.cs", "src/shared/List.cs" };

                    bool first = await service.TryLandingConflictReworkAsync(entry, true, files, default).ConfigureAwait(false);
                    AssertTrue(first, "the first conflict is sent back for rework");

                    Mission? requeued = await testDb.Driver.Missions.ReadAsync(slice.Id).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.Pending, requeued!.Status);
                    AssertEqual(MissionAssignmentStateEnum.Pending, requeued.AssignmentState);
                    AssertNull(requeued.CaptainId, "rework clears the previous captain");
                    AssertNull(requeued.DockId, "rework clears the previous dock");
                    AssertNull(requeued.ProcessId, "rework clears the previous process id");
                    AssertNull(requeued.StartedUtc, "rework clears the previous start time");
                    AssertNull(requeued.ProcessStartedUtc, "rework clears the previous process start time");
                    AssertNull(requeued.AgentOutput, "rework clears the previous output");
                    AssertEqual("armada/slice-a", requeued.BranchName, "the rework continues the slice's own branch");
                    AssertContains(MergeQueueService.LandingConflictReworkHeading, requeued.Description!);
                    AssertContains("src/shared/Registry.cs", requeued.Description!);

                    MergeEntry? closed = await testDb.Driver.MergeEntries.ReadAsync(entry.Id).ConfigureAwait(false);
                    AssertEqual(MergeStatusEnum.Cancelled, closed!.Status, "the rework closes the entry instead of failing it");
                    AssertStartsWith(MergeQueueService.LandingConflictReworkOutput, closed.TestOutput!);

                    List<ArmadaEvent> events = await testDb.Driver.Events.EnumerateByMissionAsync(slice.Id, 50).ConfigureAwait(false);
                    ArmadaEvent? rework = events.FirstOrDefault(e => e.EventType == MergeQueueService.LandingConflictReworkEventType);
                    AssertNotNull(rework, "the rework event is recorded");
                    AssertEqual(origCaptain.Id, rework!.CaptainId, "rework event preserves the captain that produced the conflicted branch");
                    LandingConflictReworkPayload? payload = JsonSerializer.Deserialize<LandingConflictReworkPayload>(rework.Payload!);
                    AssertEqual("src/shared/Registry.cs,src/shared/List.cs", String.Join(",", payload!.ConflictedFiles));
                    AssertEqual(entry.Id, payload.MergeEntryId);

                    requeued.Status = MissionStatusEnum.WorkProduced;
                    await testDb.Driver.Missions.UpdateAsync(requeued).ConfigureAwait(false);
                    MergeEntry second = new MergeEntry
                    {
                        MissionId = slice.Id,
                        BranchName = "armada/slice-a",
                        TargetBranch = "main",
                        Status = MergeStatusEnum.Failed,
                        CreatedUtc = DateTime.UtcNow,
                        LastUpdateUtc = DateTime.UtcNow
                    };
                    second = await testDb.Driver.MergeEntries.CreateAsync(second).ConfigureAwait(false);
                    AssertFalse(await service.TryLandingConflictReworkAsync(second, true, files, default).ConfigureAwait(false),
                        "a second conflict takes the ordinary failure path");
                    MergeEntry? stillFailed = await testDb.Driver.MergeEntries.ReadAsync(second.Id).ConfigureAwait(false);
                    AssertEqual(MergeStatusEnum.Failed, stillFailed!.Status);
                }
            }).ConfigureAwait(false);

            await RunTest("TryAssign_ConflictReworkedFanOutAndRootSlices_PreserveSavedBranchAndCommits", async () =>
            {
                string rootDir = Path.Combine(Path.GetTempPath(), "armada_rework_assign_" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(rootDir);
                    string sourceDir = Path.Combine(rootDir, "source");
                    string remoteDir = Path.Combine(rootDir, "remote.git");
                    string bareDir = Path.Combine(rootDir, "bare.git");

                    await RunGitAsync(rootDir, "init", "-b", "main", sourceDir).ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "# base\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "add", "README.md").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-m", "Base commit").ConfigureAwait(false);
                    string baseSha = (await RunGitAsync(sourceDir, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

                    const string fanOutBranch = "armada/cpt-orig/slice-fanout";
                    await RunGitAsync(sourceDir, "checkout", "-b", fanOutBranch).ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "fanout.txt"), "fanout work\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "add", "fanout.txt").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-m", "Fan-out slice commit").ConfigureAwait(false);
                    string fanOutSha = (await RunGitAsync(sourceDir, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

                    const string rootBranch = "armada/cpt-orig/slice-root";
                    await RunGitAsync(sourceDir, "checkout", "-b", rootBranch, "main").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(sourceDir, "root.txt"), "root work\n").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "add", "root.txt").ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "commit", "-m", "Root slice commit").ConfigureAwait(false);
                    string rootSha = (await RunGitAsync(sourceDir, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

                    await RunGitAsync(sourceDir, "checkout", "main").ConfigureAwait(false);
                    await RunGitAsync(rootDir, "clone", "--bare", sourceDir, remoteDir).ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "remote", "add", "origin", remoteDir).ConfigureAwait(false);
                    await RunGitAsync(sourceDir, "push", "origin", "main", fanOutBranch, rootBranch).ConfigureAwait(false);
                    await RunGitAsync(rootDir, "clone", "--bare", remoteDir, bareDir).ConfigureAwait(false);
                    await RunGitAsync(bareDir, "config", "user.name", "Armada Tests").ConfigureAwait(false);
                    await RunGitAsync(bareDir, "config", "user.email", "armada-tests@example.com").ConfigureAwait(false);

                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        LoggingModule logging = new LoggingModule();
                        logging.Settings.EnableConsole = false;
                        ArmadaSettings settings = new ArmadaSettings
                        {
                            DataDirectory = rootDir,
                            LogDirectory = Path.Combine(rootDir, "logs"),
                            DocksDirectory = Path.Combine(rootDir, "docks"),
                            ReposDirectory = Path.Combine(rootDir, "repos"),
                            MinIdleCaptains = 0,
                            MaxConcurrentCaptainWorkloads = 0
                        };
                        GitService git = new GitService(logging);
                        IDockService docks = new DockService(logging, testDb.Driver, settings, git);
                        ICaptainService captains = new CaptainService(logging, testDb.Driver, settings, git, docks);
                        captains.OnLaunchAgent = (_, _, _) => Task.FromResult(4242);
                        MissionService missionService = new MissionService(logging, testDb.Driver, settings, docks, captains, git: git,
                            resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                        MergeQueueService mergeQueue = new MergeQueueService(logging, testDb.Driver, settings, git, new MergeFailureClassifier());

                        Vessel vessel = new Vessel("rework-vessel", remoteDir)
                        {
                            LocalPath = bareDir,
                            DefaultBranch = "main",
                            AllowConcurrentMissions = true
                        };
                        vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                        Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("Rework Voyage")
                        {
                            Status = VoyageStatusEnum.InProgress
                        }).ConfigureAwait(false);

                        string emptyPlanDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("[]"))).ToLowerInvariant();
                        Mission architect = await testDb.Driver.Missions.CreateAsync(new Mission("Architect", "Plan\n\n<!-- armada:fanout-complete -->\n<!-- armada:fanout-plan:" + emptyPlanDigest + " -->")
                        {
                            Persona = "Architect",
                            Status = MissionStatusEnum.Complete,
                            VesselId = vessel.Id,
                            VoyageId = voyage.Id,
                            BranchName = "armada/cpt-arch/arch"
                        }).ConfigureAwait(false);

                        Captain origCaptain = await testDb.Driver.Captains.CreateAsync(new Captain("cpt_orig")
                        {
                            Id = "cpt_orig",
                            State = CaptainStateEnum.Benched,
                            AllowedPersonas = "[\"Worker\"]"
                        }).ConfigureAwait(false);

                        Mission fanOutSlice = await testDb.Driver.Missions.CreateAsync(new Mission("Fan-out slice", "<!-- ARMADA:ARCHITECT-HANDOFF -->\nImplement fan-out slice")
                        {
                            Persona = "Worker",
                            DependsOnMissionId = architect.Id,
                            StartFromRef = baseSha,
                            BranchName = fanOutBranch,
                            CommitHash = fanOutSha,
                            CaptainId = origCaptain.Id,
                            VesselId = vessel.Id,
                            VoyageId = voyage.Id,
                            OwnedPaths = new List<string> { "src/a/**" },
                            Status = MissionStatusEnum.WorkProduced
                        }).ConfigureAwait(false);

                        MergeEntry fanOutEntry = await testDb.Driver.MergeEntries.CreateAsync(new MergeEntry
                        {
                            MissionId = fanOutSlice.Id,
                            VesselId = vessel.Id,
                            BranchName = fanOutBranch,
                            TargetBranch = "main",
                            Status = MergeStatusEnum.Failed,
                            CreatedUtc = DateTime.UtcNow,
                            LastUpdateUtc = DateTime.UtcNow
                        }).ConfigureAwait(false);

                        AssertTrue(await mergeQueue.TryLandingConflictReworkAsync(fanOutEntry, true, new List<string> { "src/shared.cs" }, default).ConfigureAwait(false));

                        Captain replacementA = await testDb.Driver.Captains.CreateAsync(new Captain("cpt_rework_a")
                        {
                            Id = "cpt_rework_a",
                            State = CaptainStateEnum.Idle,
                            AllowedPersonas = "[\"Worker\"]"
                        }).ConfigureAwait(false);

                        Mission refreshedFanOut = (await testDb.Driver.Missions.ReadAsync(fanOutSlice.Id).ConfigureAwait(false))!;
                        AssertTrue(await missionService.TryAssignAsync(refreshedFanOut, vessel).ConfigureAwait(false),
                            "conflict-reworked Architect fan-out slice assigns cleanly to a replacement captain");

                        Mission reassignedFanOut = (await testDb.Driver.Missions.ReadAsync(fanOutSlice.Id).ConfigureAwait(false))!;
                        AssertEqual(fanOutBranch, reassignedFanOut.BranchName, "replacement captain keeps the slice's original branch");
                        AssertEqual(replacementA.Id, reassignedFanOut.CaptainId);
                        Dock fanOutDock = (await testDb.Driver.Docks.ReadAsync(reassignedFanOut.DockId!).ConfigureAwait(false))!;
                        string? fanOutWorktreeHead = await git.GetHeadCommitHashAsync(fanOutDock.WorktreePath!).ConfigureAwait(false);
                        AssertEqual(fanOutSha, fanOutWorktreeHead, "dock attaches to the slice's committed branch tip rather than cutting from StartFromRef");

                        // Now exercise a standalone/root v4 slice whose original dock was already reclaimed (no active dock).
                        reassignedFanOut.Status = MissionStatusEnum.Complete;
                        await testDb.Driver.Missions.UpdateAsync(reassignedFanOut).ConfigureAwait(false);
                        await docks.ReclaimAsync(fanOutDock.Id).ConfigureAwait(false);

                        Mission rootSlice = await testDb.Driver.Missions.CreateAsync(new Mission("Root slice", "Implement root slice")
                        {
                            Persona = "Worker",
                            DependsOnMissionId = null,
                            BranchName = rootBranch,
                            CommitHash = rootSha,
                            CaptainId = origCaptain.Id,
                            VesselId = vessel.Id,
                            VoyageId = voyage.Id,
                            OwnedPaths = new List<string> { "src/b/**" },
                            Status = MissionStatusEnum.WorkProduced
                        }).ConfigureAwait(false);

                        MergeEntry rootEntry = await testDb.Driver.MergeEntries.CreateAsync(new MergeEntry
                        {
                            MissionId = rootSlice.Id,
                            VesselId = vessel.Id,
                            BranchName = rootBranch,
                            TargetBranch = "main",
                            Status = MergeStatusEnum.Failed,
                            CreatedUtc = DateTime.UtcNow,
                            LastUpdateUtc = DateTime.UtcNow
                        }).ConfigureAwait(false);

                        AssertTrue(await mergeQueue.TryLandingConflictReworkAsync(rootEntry, true, new List<string> { "src/shared.cs" }, default).ConfigureAwait(false));

                        Captain replacementB = await testDb.Driver.Captains.CreateAsync(new Captain("cpt_rework_b")
                        {
                            Id = "cpt_rework_b",
                            State = CaptainStateEnum.Idle,
                            AllowedPersonas = "[\"Worker\"]"
                        }).ConfigureAwait(false);

                        Mission refreshedRoot = (await testDb.Driver.Missions.ReadAsync(rootSlice.Id).ConfigureAwait(false))!;
                        AssertTrue(await missionService.TryAssignAsync(refreshedRoot, vessel).ConfigureAwait(false),
                            "conflict-reworked root slice assigns cleanly even without an active retained dock");

                        Mission reassignedRoot = (await testDb.Driver.Missions.ReadAsync(rootSlice.Id).ConfigureAwait(false))!;
                        AssertEqual(rootBranch, reassignedRoot.BranchName, "root rework keeps its committed branch");
                        AssertEqual(replacementB.Id, reassignedRoot.CaptainId);
                        AssertNull(reassignedRoot.AssignmentHoldReason, "root rework must not hold with RootContinuationDockMissing");
                        Dock rootDock = (await testDb.Driver.Docks.ReadAsync(reassignedRoot.DockId!).ConfigureAwait(false))!;
                        string? rootWorktreeHead = await git.GetHeadCommitHashAsync(rootDock.WorktreePath!).ConfigureAwait(false);
                        AssertEqual(rootSha, rootWorktreeHead, "root rework dock preserves prior slice commit");

                        // Verify missing branch on conflict rework holds cleanly without cutting a fresh branch.
                        reassignedRoot.Status = MissionStatusEnum.Complete;
                        await testDb.Driver.Missions.UpdateAsync(reassignedRoot).ConfigureAwait(false);
                        await docks.ReclaimAsync(rootDock.Id).ConfigureAwait(false);

                        const string missingBranch = "armada/cpt-orig/slice-missing";
                        Mission missingRefSlice = await testDb.Driver.Missions.CreateAsync(new Mission("Missing branch rework slice", "<!-- ARMADA:ARCHITECT-HANDOFF -->\nImplement missing slice")
                        {
                            Persona = "Worker",
                            DependsOnMissionId = architect.Id,
                            StartFromRef = baseSha,
                            BranchName = missingBranch,
                            CaptainId = origCaptain.Id,
                            VesselId = vessel.Id,
                            VoyageId = voyage.Id,
                            OwnedPaths = new List<string> { "src/c/**" },
                            Status = MissionStatusEnum.WorkProduced
                        }).ConfigureAwait(false);
                        MergeEntry missingEntry = await testDb.Driver.MergeEntries.CreateAsync(new MergeEntry
                        {
                            MissionId = missingRefSlice.Id,
                            VesselId = vessel.Id,
                            BranchName = missingBranch,
                            TargetBranch = "main",
                            Status = MergeStatusEnum.Failed,
                            CreatedUtc = DateTime.UtcNow,
                            LastUpdateUtc = DateTime.UtcNow
                        }).ConfigureAwait(false);
                        AssertTrue(await mergeQueue.TryLandingConflictReworkAsync(missingEntry, true, new List<string> { "src/shared.cs" }, default).ConfigureAwait(false));

                        Captain replacementC = await testDb.Driver.Captains.CreateAsync(new Captain("cpt_rework_c")
                        {
                            Id = "cpt_rework_c",
                            State = CaptainStateEnum.Idle,
                            AllowedPersonas = "[\"Worker\"]"
                        }).ConfigureAwait(false);

                        Mission refreshedMissing = (await testDb.Driver.Missions.ReadAsync(missingRefSlice.Id).ConfigureAwait(false))!;
                        AssertFalse(await missionService.TryAssignAsync(refreshedMissing, vessel).ConfigureAwait(false),
                            "missing conflict-rework branch must refuse assignment rather than cutting fresh");
                        Mission heldMissing = (await testDb.Driver.Missions.ReadAsync(missingRefSlice.Id).ConfigureAwait(false))!;
                        AssertEqual(MissionAssignmentHold.RootContinuationRefMissing, heldMissing.AssignmentHoldReason);
                        AssertEqual(missingBranch, heldMissing.BranchName, "held mission preserves the expected branch name");
                        AssertFalse((await RunGitAsync(bareDir, "show-ref", "--heads").ConfigureAwait(false)).Contains("cpt_rework_c"),
                            "no fresh branch is cut for the replacement captain when the rework branch ref vanished");
                    }
                }
                finally
                {
                    try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        private static Mission Slice()
        {
            return new Mission("Slice A", "d")
            {
                Status = MissionStatusEnum.WorkProduced,
                OwnedPaths = new List<string> { "src/a/**" }
            };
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
                startInfo.ArgumentList.Add(arg);

            using (Process process = new Process { StartInfo = startInfo })
            {
                process.Start();
                string stdout = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
                string stderr = await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
                await process.WaitForExitAsync().ConfigureAwait(false);
                if (process.ExitCode != 0)
                    throw new InvalidOperationException("git failed (exit " + process.ExitCode + "): " + stderr.Trim());
                return stdout;
            }
        }

        #endregion
    }
}
