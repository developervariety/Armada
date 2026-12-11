namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using StubGitService = global::Test.Shared.Infrastructure.StubGitService;
    using TestResourcePressure = global::Test.Shared.Infrastructure.TestResourcePressure;

    /// <summary>
    /// Disjoint parallel slices: path normalization, glob overlap, the pairwise rule, the voyage-level gate with its
    /// parallel limit and reservations, and the voyage blockers for the two slice holds.
    /// </summary>
    public sealed class SliceOwnershipGateTests : TestSuite
    {
        #region Public-Members

        /// <inheritdoc />
        public override string Name => "Slice Ownership Gate";

        #endregion

        #region Private-Members

        private static readonly DateTime _Now = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("NormalizePath_KeepsRelativeRepositoryPathsOnly", () =>
            {
                AssertEqual("src/a.cs", SliceOwnershipGate.NormalizePath("./src\\a.cs"));
                AssertEqual("src/lib", SliceOwnershipGate.NormalizePath("/src//lib/"));
                AssertNull(SliceOwnershipGate.NormalizePath("../outside.cs"), "a path may not climb out of the repository");
                AssertNull(SliceOwnershipGate.NormalizePath("C:\\work\\a.cs"), "a drive path is not a repository path");
                AssertNull(SliceOwnershipGate.NormalizePath("  "));
                AssertEqual(2, SliceOwnershipGate.NormalizeList(new List<string> { "src/a.cs", "./src/a.cs", "", "test/b.cs" }).Count, "duplicates and blanks drop");
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("IsOrchestrationPath_FlagsTheArmadaFolderButNotALeadingDoubleStar", () =>
            {
                AssertTrue(SliceOwnershipGate.IsOrchestrationPath(".armada/brief.md"));
                AssertTrue(SliceOwnershipGate.IsOrchestrationPath(".armada"));
                AssertTrue(SliceOwnershipGate.IsOrchestrationPath("**/.armada/instructions.md"));
                AssertTrue(SliceOwnershipGate.IsOrchestrationPath("**/.armada/**"));
                AssertTrue(SliceOwnershipGate.IsOrchestrationPath("**/.armada*"));
                AssertFalse(SliceOwnershipGate.IsOrchestrationPath("src/.armada.cs"));
                AssertFalse(SliceOwnershipGate.IsOrchestrationPath("**/*.cs"), "a broad glob is not an attempt to own .armada");
                AssertFalse(SliceOwnershipGate.IsOrchestrationPath("**/*"), "a trailing single-star glob is not an attempt to own .armada");
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("Overlaps_UnderstandsFoldersAndGlobs", () =>
            {
                AssertTrue(SliceOwnershipGate.Overlaps("src", "src/a.cs", false), "a folder contains the paths below it");
                AssertTrue(SliceOwnershipGate.Overlaps("src/*.cs", "src/a.cs", false));
                AssertTrue(SliceOwnershipGate.Overlaps("src/**", "src/deep/x/y.cs", false));
                AssertTrue(SliceOwnershipGate.Overlaps("**/a.cs", "src/deep/a.cs", false));
                AssertFalse(SliceOwnershipGate.Overlaps("src/a.cs", "src/b.cs", false));
                AssertFalse(SliceOwnershipGate.Overlaps("src/*.cs", "test/a.cs", false));
                AssertFalse(SliceOwnershipGate.Overlaps("src/a", "src/ab.cs", false));
                AssertFalse(SliceOwnershipGate.Overlaps("Src/A.cs", "src/a.cs", false), "case matters where the file system is case-sensitive");
                AssertTrue(SliceOwnershipGate.Overlaps("Src/A.cs", "src/a.cs", true), "case is ignored where the file system ignores it");
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("CanRunTogether_RequiresDisjointOwnedAndReadPaths", () =>
            {
                Mission a = Slice("src/a/**");
                Mission b = Slice("src/b/**");
                AssertTrue(SliceOwnershipGate.CanRunTogether(a, b, out string? none), "disjoint slices run together");
                AssertNull(none);

                Mission overlapping = Slice("src/a/x.cs");
                AssertFalse(SliceOwnershipGate.CanRunTogether(overlapping, a, out string? overlap));
                AssertContains("owned paths overlap", overlap!);

                Mission reader = Slice("src/c/**");
                reader.ReadsPaths = new List<string> { "src/a/api.cs" };
                AssertFalse(SliceOwnershipGate.CanRunTogether(reader, a, out string? reads));
                AssertContains("owns what the slice reads", reads!);
                AssertFalse(SliceOwnershipGate.CanRunTogether(a, reader, out string? owns));
                AssertContains("owns what running slice", owns!);

                Mission undeclared = new Mission("u", "d") { OwnedPaths = new List<string>() };
                AssertFalse(SliceOwnershipGate.CanRunTogether(undeclared, a, out string? empty));
                AssertContains("declares no owned paths", empty!);

                Mission dependent = Slice("src/d/**");
                dependent.DependsOnMissionId = a.Id;
                AssertFalse(SliceOwnershipGate.CanRunTogether(dependent, a, out string? depends));
                AssertContains("depends", depends!);
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("DecideSliceGate_HoldsOverlapAndParallelLimitAndReservesAdmittedSlices", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    MissionService service = CreateMissionService(testDb, out ArmadaSettings settings);
                    try
                    {
                        Mission running = Slice("src/a/**");
                        running.Status = MissionStatusEnum.InProgress;
                        Mission overlapping = Slice("src/a/b.cs");
                        Mission disjoint = Slice("src/b/**");
                        Mission second = Slice("src/c/**");
                        List<Mission> voyage = new List<Mission> { running, overlapping, disjoint, second };

                        MissionService.SliceGateDecision held = service.DecideSliceGate(overlapping, voyage, 0, _Now);
                        AssertFalse(held.Admitted);
                        AssertEqual(MissionAssignmentHold.SliceOverlap, held.HoldReason);
                        AssertEqual(running.Id, held.EntityId);

                        MissionService.SliceGateDecision admitted = service.DecideSliceGate(disjoint, voyage, 2, _Now);
                        AssertTrue(admitted.Admitted, "a disjoint slice under the limit starts");

                        MissionService.SliceGateDecision limited = service.DecideSliceGate(second, voyage, 2, _Now.AddSeconds(1));
                        AssertFalse(limited.Admitted, "the admitted but still Pending slice counts against the limit");
                        AssertEqual(MissionAssignmentHold.SliceParallelLimit, limited.HoldReason);

                        MissionService.SliceGateDecision expired = service.DecideSliceGate(second, voyage, 2, _Now.AddMinutes(10));
                        AssertTrue(expired.Admitted, "an old reservation no longer counts");

                        Mission legacy = new Mission("legacy", "d") { Status = MissionStatusEnum.InProgress };
                        MissionService.SliceGateDecision ignoresLegacy = service.DecideSliceGate(Slice("src/z/**"), new List<Mission> { legacy }, 1, _Now);
                        AssertTrue(ignoresLegacy.Admitted, "work without declared paths is not a slice and is not counted");
                    }
                    finally
                    {
                        Cleanup(settings);
                    }
                }
            }).ConfigureAwait(false);

            await RunTest("VoyageBlocker_NamesTheSliceHolds", () =>
            {
                Voyage voyage = new Voyage("v", "d") { Status = VoyageStatusEnum.InProgress };
                Mission pending = new Mission("Worker stage", "d")
                {
                    Persona = "Worker",
                    StageOrder = 1,
                    Status = MissionStatusEnum.Pending,
                    AssignmentState = MissionAssignmentStateEnum.WaitingForDependency,
                    AssignmentHoldReason = MissionAssignmentHold.SliceOverlap,
                    AssignmentHoldEntityId = "msn_running_slice"
                };
                List<Mission> missions = new List<Mission> { pending };
                VoyageBlocker overlap = Explain(voyage, missions);
                AssertEqual(VoyageBlockerReasonEnum.WaitingOnDependency, overlap.Reason);
                AssertEqual(VoyageBlockerActionEnum.InspectDependency, overlap.NextAction);
                AssertEqual("msn_running_slice", overlap.OwnerId);

                pending.AssignmentHoldReason = MissionAssignmentHold.SliceParallelLimit;
                pending.AssignmentHoldEntityId = null;
                VoyageBlocker limit = Explain(voyage, missions);
                AssertEqual(VoyageBlockerReasonEnum.WaitingForCapacity, limit.Reason);
                AssertEqual(VoyageBlockerActionEnum.Wait, limit.NextAction);
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("TryAssignAsync_ReleasesSliceReservationWhenAssignmentFails", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    MissionService service = CreateMissionService(testDb, out ArmadaSettings settings);
                    try
                    {
                        Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("slice-release-vessel", "https://github.com/example/repo.git")
                        {
                            AllowConcurrentMissions = true
                        }).ConfigureAwait(false);

                        Pipeline pipeline = new Pipeline("Parallel Cap 1") { MaxParallelSlices = 1 };
                        Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("Slice Release Voyage")
                        {
                            Status = VoyageStatusEnum.InProgress
                        }).ConfigureAwait(false);
                        await VoyagePipelineRecord.RecordAsync(testDb.Driver, null, voyage, pipeline).ConfigureAwait(false);

                        Mission sliceA = await testDb.Driver.Missions.CreateAsync(new Mission("Slice A", "d")
                        {
                            Persona = "Worker",
                            VesselId = vessel.Id,
                            VoyageId = voyage.Id,
                            OwnedPaths = new List<string> { "src/a/**" },
                            Status = MissionStatusEnum.Pending
                        }).ConfigureAwait(false);
                        Mission sliceB = await testDb.Driver.Missions.CreateAsync(new Mission("Slice B", "d")
                        {
                            Persona = "Worker",
                            VesselId = vessel.Id,
                            VoyageId = voyage.Id,
                            OwnedPaths = new List<string> { "src/b/**" },
                            Status = MissionStatusEnum.Pending
                        }).ConfigureAwait(false);

                        // With no idle captains, sliceA passes EvaluateSliceGateAsync and then fails downstream.
                        bool assigned = await service.TryAssignAsync(sliceA, vessel).ConfigureAwait(false);
                        AssertFalse(assigned);

                        // Sibling sliceB must not be starved for 2 minutes by sliceA's failed assignment reservation.
                        List<Mission> voyageMissions = await testDb.Driver.Missions.EnumerateByVoyageAsync(voyage.Id).ConfigureAwait(false);
                        MissionService.SliceGateDecision immediateDecision = service.DecideSliceGate(sliceB, voyageMissions, 1, DateTime.UtcNow);
                        AssertTrue(immediateDecision.Admitted, "a failed TryAssignAsync immediately releases the slice gate reservation");
                    }
                    finally
                    {
                        Cleanup(settings);
                    }
                }
            }).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        private static Mission Slice(string owned)
        {
            return new Mission("slice " + owned, "d") { OwnedPaths = new List<string> { owned }, Status = MissionStatusEnum.Pending };
        }

        private static VoyageBlocker Explain(Voyage voyage, List<Mission> missions)
        {
            return VoyageBlockerService.Explain(voyage, missions, new List<CheckRun>(), null, new List<DispatchHoldSnapshot>(), false, _Now).Blockers.Single();
        }

        private static MissionService CreateMissionService(TestDatabase testDb, out ArmadaSettings settings)
        {
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            settings = new ArmadaSettings();
            settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_slice_docks_" + Guid.NewGuid().ToString("N"));
            settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_slice_repos_" + Guid.NewGuid().ToString("N"));
            StubGitService git = new StubGitService();
            IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
            ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
            return new MissionService(logging, testDb.Driver, settings, dockService, captainService, git: git, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
        }

        private static void Cleanup(ArmadaSettings settings)
        {
            foreach (string path in new[] { settings.DocksDirectory, settings.ReposDirectory })
            {
                try { if (Directory.Exists(path)) Directory.Delete(path, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        #endregion
    }
}
