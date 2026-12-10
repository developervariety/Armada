namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using TestResourcePressure = global::Test.Shared.Infrastructure.TestResourcePressure;

    /// <summary>
    /// Typed mission notes: the store keeps one note per mission, kind and key, and the rendered brief places each
    /// kind where the description-based sections used to be while a legacy description still renders unchanged.
    /// </summary>
    public class MissionNoteTests : TestSuite
    {
        #region Public-Members

        /// <inheritdoc />
        public override string Name => "Mission Notes";

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("Upsert replaces a note's text and keeps its id; add-if-absent keeps the first note", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    MissionNote first = await testDb.Driver.MissionNotes!.UpsertAsync(
                        new MissionNote("mission-note-a", MissionNoteKindEnum.ReviewFeedback, MissionNoteRenderer.ReviewFeedbackKey, "first")).ConfigureAwait(false);
                    MissionNote second = await testDb.Driver.MissionNotes.UpsertAsync(
                        new MissionNote("mission-note-a", MissionNoteKindEnum.ReviewFeedback, MissionNoteRenderer.ReviewFeedbackKey, "second")).ConfigureAwait(false);
                    AssertEqual(first.Id, second.Id, "A replaced note keeps its id.");

                    AssertTrue(await testDb.Driver.MissionNotes.AddIfAbsentAsync(
                        new MissionNote("mission-note-a", MissionNoteKindEnum.OrchestratorNote, "prior_art check", "kept")).ConfigureAwait(false), "The first handoff note is stored.");
                    AssertFalse(await testDb.Driver.MissionNotes.AddIfAbsentAsync(
                        new MissionNote("mission-note-a", MissionNoteKindEnum.OrchestratorNote, "prior_art check", "dropped")).ConfigureAwait(false), "A repeated handoff note is not stored.");
                    await testDb.Driver.MissionNotes.UpsertAsync(
                        new MissionNote("mission-note-b", MissionNoteKindEnum.ReviewFeedback, MissionNoteRenderer.ReviewFeedbackKey, "other mission")).ConfigureAwait(false);

                    List<MissionNote> notes = await testDb.Driver.MissionNotes.EnumerateByMissionAsync("mission-note-a").ConfigureAwait(false);
                    AssertEqual(2, notes.Count, "One row per mission, kind and key.");
                    AssertEqual("second", notes.Find(n => n.Kind == MissionNoteKindEnum.ReviewFeedback)!.Content);
                    AssertEqual("kept", notes.Find(n => n.Kind == MissionNoteKindEnum.OrchestratorNote)!.Content);

                    AssertEqual(2, await testDb.Driver.MissionNotes.DeleteByMissionAsync("mission-note-a").ConfigureAwait(false));
                    AssertEqual(0, (await testDb.Driver.MissionNotes.EnumerateByMissionAsync("mission-note-a").ConfigureAwait(false)).Count);
                    AssertEqual(1, (await testDb.Driver.MissionNotes.EnumerateByMissionAsync("mission-note-b").ConfigureAwait(false)).Count, "Another mission's notes are kept.");
                }
            }).ConfigureAwait(false);

            await RunTest("Rendered brief puts handoff notes first and finding, guidance and feedback after the description", async () =>
            {
                DateTime now = DateTime.UtcNow;
                List<MissionNote> notes = new List<MissionNote>
                {
                    Note(MissionNoteKindEnum.ReviewFeedback, MissionNoteRenderer.ReviewFeedbackKey, "## Review Feedback\nFix it.", now),
                    Note(MissionNoteKindEnum.OrchestratorNote, "older check", "Older handoff note.", now.AddSeconds(-2)),
                    Note(MissionNoteKindEnum.OrchestratorNote, "newer check", "Newer handoff note.", now.AddSeconds(-1)),
                    Note(MissionNoteKindEnum.ReviewerGuidance, MissionNoteRenderer.ReviewerGuidanceKey, "## Reviewer Guidance\nKeep the API.", now),
                    Note(MissionNoteKindEnum.BlockedVerifierFinding, MissionNoteRenderer.BlockedVerifierFindingKey, MissionRestartService.BlockedFindingHeading + "\n\nThe parser drops a record.", now)
                };

                string brief = MissionNoteRenderer.Render("Implement the parser.", notes);
                int newer = brief.IndexOf("Newer handoff note.", StringComparison.Ordinal);
                int older = brief.IndexOf("Older handoff note.", StringComparison.Ordinal);
                int body = brief.IndexOf("Implement the parser.", StringComparison.Ordinal);
                int finding = brief.IndexOf(MissionRestartService.BlockedFindingHeading, StringComparison.Ordinal);
                int guidance = brief.IndexOf(MissionNoteRenderer.ReviewerGuidanceMarker, StringComparison.Ordinal);
                int feedback = brief.IndexOf(MissionNoteRenderer.ReviewFeedbackMarker, StringComparison.Ordinal);
                AssertTrue(newer == 0, "The newest handoff note opens the brief, as a prepended note did.");
                AssertTrue(newer < older && older < body, "Handoff notes come before the description.");
                AssertTrue(body < finding && finding < guidance && guidance < feedback, "Finding, guidance and feedback follow the description in that order.");
            }).ConfigureAwait(false);

            await RunTest("A typed note replaces the legacy section of its kind, and a legacy description without notes renders unchanged", async () =>
            {
                string legacy = "Implement the parser.\n\n---\n\n" + MissionNoteRenderer.ReviewFeedbackMarker + "\n## Review Feedback\nOld feedback.\n";
                AssertEqual(legacy, MissionNoteRenderer.Render(legacy, null), "No notes: the description renders as stored.");
                AssertEqual(legacy, MissionNoteRenderer.Render(legacy, new List<MissionNote>()), "Empty notes: the description renders as stored.");

                List<MissionNote> notes = new List<MissionNote>
                {
                    Note(MissionNoteKindEnum.ReviewFeedback, MissionNoteRenderer.ReviewFeedbackKey, "## Review Feedback\nNew feedback.\n", DateTime.UtcNow)
                };
                string brief = MissionNoteRenderer.Render(legacy, notes);
                AssertFalse(brief.Contains("Old feedback.", StringComparison.Ordinal), "The legacy section is left out.");
                AssertContains("New feedback.", brief);
                AssertEqual(1, Count(brief, MissionNoteRenderer.ReviewFeedbackMarker), "Exactly one feedback section.");
                AssertEqual(1, Count(brief, "---"), "Exactly one separator before the section.");
                AssertTrue(brief.StartsWith("Implement the parser.", StringComparison.Ordinal), "The operator's text is kept.");
            }).ConfigureAwait(false);

            await RunTest("Prompt template renders the typed notes loaded on the mission and the bare description without them", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Mission mission = new Mission("Parser", "Implement the parser.");
                    Vessel vessel = new Vessel { Name = "Notes Vessel", DefaultBranch = "main" };
                    AssertEqual("Implement the parser.", MissionPromptBuilder.BuildTemplateParams(mission, vessel)["MissionDescription"], "Without notes the description is used as stored.");

                    await testDb.Driver.MissionNotes!.UpsertAsync(new MissionNote(mission.Id, MissionNoteKindEnum.ReviewerGuidance,
                        MissionNoteRenderer.ReviewerGuidanceKey, "## Reviewer Guidance\nKeep the API.")).ConfigureAwait(false);
                    await MissionNoteRenderer.LoadAsync(testDb.Driver, mission).ConfigureAwait(false);
                    string rendered = MissionPromptBuilder.BuildTemplateParams(mission, vessel)["MissionDescription"];
                    AssertTrue(rendered.StartsWith("Implement the parser.", StringComparison.Ordinal), "The description comes first.");
                    AssertContains("Keep the API.", rendered, "The loaded note is rendered into the captain's brief.");
                    AssertEqual("Implement the parser.", mission.Description, "Loading notes does not change the stored description.");

                    Mission empty = new Mission("Empty", null);
                    AssertEqual("No additional description provided.", MissionPromptBuilder.BuildTemplateParams(empty, vessel)["MissionDescription"]);
                }
            }).ConfigureAwait(false);

            await RunTest("GenerateClaudeMdAsync renders typed notes into captain brief while keeping stored description immutable", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string tempRoot = Path.Combine(Path.GetTempPath(), "armada_notes_brief_" + Guid.NewGuid().ToString("N"));
                    string worktree = Path.Combine(tempRoot, "worktree");
                    Directory.CreateDirectory(worktree);
                    try
                    {
                        ArmadaSettings settings = new ArmadaSettings
                        {
                            DocksDirectory = Path.Combine(tempRoot, "docks"),
                            ReposDirectory = Path.Combine(tempRoot, "repos"),
                            LogDirectory = Path.Combine(tempRoot, "logs")
                        };
                        settings.CodeIndex.Enabled = false;
                        LoggingModule logging = new LoggingModule();
                        logging.Settings.EnableConsole = false;
                        StubGitService git = new StubGitService();
                        IDockService docks = new DockService(logging, testDb.Driver, settings, git);
                        ICaptainService captains = new CaptainService(logging, testDb.Driver, settings, git, docks);
                        MissionService missionService = new MissionService(
                            logging,
                            testDb.Driver,
                            settings,
                            docks,
                            captains,
                            resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));

                        Vessel vessel = new Vessel("notes-gen-vessel", "https://github.com/test/notes.git");
                        vessel.LocalPath = Path.Combine(settings.ReposDirectory, "notes.git");
                        vessel.DefaultBranch = "main";
                        vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                        Mission mission = new Mission("Notes Brief", "Implement the parser cleanly.");
                        mission.VesselId = vessel.Id;
                        mission = await testDb.Driver.Missions.CreateAsync(mission).ConfigureAwait(false);

                        await testDb.Driver.MissionNotes!.AddIfAbsentAsync(new MissionNote(
                            mission.Id,
                            MissionNoteKindEnum.OrchestratorNote,
                            "prior-handoff",
                            "Handoff guidance: check boundary cases first.")).ConfigureAwait(false);
                        await testDb.Driver.MissionNotes.UpsertAsync(new MissionNote(
                            mission.Id,
                            MissionNoteKindEnum.ReviewFeedback,
                            MissionNoteRenderer.ReviewFeedbackKey,
                            "## Review Feedback\nFix the null check in Parse().")).ConfigureAwait(false);

                        await missionService.GenerateClaudeMdAsync(worktree, mission, vessel).ConfigureAwait(false);

                        string generated = await File.ReadAllTextAsync(Path.Combine(worktree, "CLAUDE.md")).ConfigureAwait(false);
                        int handoffIndex = generated.IndexOf("Handoff guidance: check boundary cases first.", StringComparison.Ordinal);
                        int descIndex = generated.IndexOf("Implement the parser cleanly.", StringComparison.Ordinal);
                        int feedbackIndex = generated.IndexOf("Fix the null check in Parse().", StringComparison.Ordinal);
                        AssertTrue(handoffIndex >= 0, "OrchestratorNote must appear in generated CLAUDE.md.");
                        AssertTrue(descIndex >= 0, "Base description must appear in generated CLAUDE.md.");
                        AssertTrue(feedbackIndex >= 0, "ReviewFeedback note must appear in generated CLAUDE.md.");
                        AssertTrue(handoffIndex < descIndex && descIndex < feedbackIndex, "Typed notes render in deterministic order around description.");

                        Mission stored = (await testDb.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false))!;
                        AssertEqual("Implement the parser cleanly.", stored.Description, "Stored mission description stays immutable.");
                    }
                    finally
                    {
                        try { Directory.Delete(tempRoot, true); } catch { }
                    }
                }
            }).ConfigureAwait(false);

            await RunTest("StripMarkerSection preserves subsequent legacy sections when only an earlier kind has a typed note", () =>
            {
                string legacy =
                    "Implement the parser.\n\n"
                    + MissionRestartService.BlockedFindingHeading + "\n\nOld verifier finding.\n\n---\n\n"
                    + MissionNoteRenderer.ReviewerGuidanceMarker + "\n## Reviewer Guidance\nKeep public signatures.\n\n---\n\n"
                    + MissionNoteRenderer.ReviewFeedbackMarker + "\n## Review Feedback\nOld review feedback.\n";

                List<MissionNote> findingOnly = new List<MissionNote>
                {
                    Note(MissionNoteKindEnum.BlockedVerifierFinding, MissionNoteRenderer.BlockedVerifierFindingKey,
                        MissionRestartService.BlockedFindingHeading + "\n\nNew typed finding.", DateTime.UtcNow)
                };
                string withNewFinding = MissionNoteRenderer.Render(legacy, findingOnly);
                AssertFalse(withNewFinding.Contains("Old verifier finding.", StringComparison.Ordinal), "Replaced finding is removed.");
                AssertContains("Keep public signatures.", withNewFinding, "Later reviewer guidance section is preserved.");
                AssertContains("Old review feedback.", withNewFinding, "Later review feedback section is preserved.");
                AssertContains("New typed finding.", withNewFinding, "Typed finding is rendered.");

                List<MissionNote> guidanceOnly = new List<MissionNote>
                {
                    Note(MissionNoteKindEnum.ReviewerGuidance, MissionNoteRenderer.ReviewerGuidanceKey,
                        "## Reviewer Guidance\nUpdated typed guidance.", DateTime.UtcNow)
                };
                string withNewGuidance = MissionNoteRenderer.Render(legacy, guidanceOnly);
                AssertContains("Old verifier finding.", withNewGuidance, "Earlier blocked finding stays intact.");
                AssertFalse(withNewGuidance.Contains("Keep public signatures.", StringComparison.Ordinal), "Old reviewer guidance is replaced.");
                AssertContains("Old review feedback.", withNewGuidance, "Subsequent review feedback stays intact.");
                AssertContains("Updated typed guidance.", withNewGuidance, "Typed reviewer guidance is rendered.");
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        private static MissionNote Note(MissionNoteKindEnum kind, string key, string content, DateTime createdUtc)
        {
            MissionNote note = new MissionNote("mission-render", kind, key, content);
            note.CreatedUtc = createdUtc;
            note.LastUpdateUtc = createdUtc;
            return note;
        }

        private static int Count(string text, string value)
        {
            int count = 0;
            int index = text.IndexOf(value, StringComparison.Ordinal);
            while (index >= 0)
            {
                count++;
                index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal);
            }

            return count;
        }

        #endregion
    }
}
