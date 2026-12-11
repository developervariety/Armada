namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.Json;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Recovery;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using SyslogLogging;
    using StubGitService = global::Test.Shared.Infrastructure.StubGitService;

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

                    Mission slice = Slice();
                    slice.Description = "Implement slice A.";
                    slice.BranchName = "armada/slice-a";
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
                    AssertEqual("armada/slice-a", requeued.BranchName, "the rework continues the slice's own branch");
                    AssertContains(MergeQueueService.LandingConflictReworkHeading, requeued.Description!);
                    AssertContains("src/shared/Registry.cs", requeued.Description!);

                    MergeEntry? closed = await testDb.Driver.MergeEntries.ReadAsync(entry.Id).ConfigureAwait(false);
                    AssertEqual(MergeStatusEnum.Cancelled, closed!.Status, "the rework closes the entry instead of failing it");
                    AssertStartsWith(MergeQueueService.LandingConflictReworkOutput, closed.TestOutput!);

                    List<ArmadaEvent> events = await testDb.Driver.Events.EnumerateByMissionAsync(slice.Id, 50).ConfigureAwait(false);
                    ArmadaEvent? rework = events.FirstOrDefault(e => e.EventType == MergeQueueService.LandingConflictReworkEventType);
                    AssertNotNull(rework, "the rework event is recorded");
                    LandingConflictReworkPayload? payload = JsonSerializer.Deserialize<LandingConflictReworkPayload>(rework!.Payload!);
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

        #endregion
    }
}
