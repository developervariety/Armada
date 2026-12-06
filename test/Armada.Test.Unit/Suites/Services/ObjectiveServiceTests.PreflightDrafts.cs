namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net.Http;
    using System.Text.Json;
    using System.Threading.Tasks;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Test.Unit.TestHelpers;

    public partial class ObjectiveServiceTests
    {
        // Wire-only projections deliberately compile against production before this feature existed.
        private sealed class DraftWire
        {
            /// <summary>Wire contract value read from the actual HTTP response.</summary>
            public string Id { get; set; } = String.Empty;
            /// <summary>Wire contract value read from the actual HTTP response.</summary>
            public string InputSha256 { get; set; } = String.Empty;
            /// <summary>Wire contract value read from the actual HTTP response.</summary>
            public string State { get; set; } = String.Empty;
            /// <summary>Wire contract value read from the actual HTTP response.</summary>
            public string? DecidedBy { get; set; }
            /// <summary>Authenticated attribution read from the persisted draft.</summary>
            public string? CreatedCredentialId { get; set; }
            /// <summary>Authenticated attribution read from the persisted draft.</summary>
            public string? DecidedCredentialId { get; set; }
            /// <summary>Authenticated attribution read from the persisted draft.</summary>
            public string? CreatedPrincipalDisplay { get; set; }
            /// <summary>Authenticated attribution read from the persisted draft.</summary>
            public string? DecidedPrincipalDisplay { get; set; }
            /// <summary>Wire contract value read from the actual HTTP response.</summary>
            public DateTime? DecidedUtc { get; set; }
            /// <summary>Wire contract value read from the actual HTTP response.</summary>
            public int ApprovedCount { get; set; }
            /// <summary>Persisted proposal count.</summary>
            public int DraftedCount { get; set; }
            /// <summary>Wire contract value read from the actual HTTP response.</summary>
            public int RejectedCount { get; set; }
            /// <summary>Persisted refusal count.</summary>
            public int StaleCount { get; set; }
            /// <summary>Persisted drafting failure count.</summary>
            public int FailedCount { get; set; }
            /// <summary>Wire contract value read from the actual HTTP response.</summary>
            public List<ObjectivePreflightAnswer> Questions { get; set; } = new List<ObjectivePreflightAnswer>();
        }

        private sealed class DraftSweepWire
        {
            /// <summary>Wire contract value read from the actual HTTP response.</summary>
            public int Drafted { get; set; }
            /// <summary>Wire contract value read from the actual HTTP response.</summary>
            public int Approved { get; set; }
            /// <summary>Wire contract value read from the actual HTTP response.</summary>
            public int Rejected { get; set; }
            /// <summary>Wire contract value read from the actual HTTP response.</summary>
            public int Failed { get; set; }
            /// <summary>Persisted refusal total.</summary>
            public int StaleTotal { get; set; }
            /// <summary>Persisted failure total.</summary>
            public int FailedTotal { get; set; }
            /// <summary>Wire contract value read from the actual HTTP response.</summary>
            public List<string> Failures { get; set; } = new List<string>();
        }

        private static readonly JsonSerializerOptions _DraftWireJson = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        private static string DraftPath(string id) => "/api/v1/objectives/" + id + "/preflight-draft";

        private static async Task<Objective> SeedDraftObjectiveAsync(SurfaceParityHarness h, bool enabled = true)
        {
            return await new ObjectiveService(h.Driver).CreateAsync(h.Caller, new ObjectiveUpsertRequest
            {
                Title = "Evidence-bound preflight proposal", Status = ObjectiveStatusEnum.Planned,
                AutoDispatchEnabled = enabled, AcceptanceCriteria = new List<string> { "Operator reviews exact inputs" }
            }).ConfigureAwait(false);
        }

        private DraftWire DraftReply(SurfaceReply reply)
        {
            AssertEqual(200, reply.Status, reply.ToString());
            return JsonSerializer.Deserialize<DraftWire>(reply.Body, _DraftWireJson)!;
        }

        private static object Decision(DraftWire draft, bool approve, string reason = "Reviewed the pinned evidence", bool ownerBasis = true)
        {
            return new
            {
                draftId = draft.Id, approve, reason,
                questions = Enumerable.Range(1, ObjectivePreflight.QuestionCount).Select(number => new ObjectivePreflightAnswer
                {
                    Number = number, Answer = number == ObjectivePreflight.OwnerQuestionNumber ? ObjectivePreflightAnswerEnum.No : ObjectivePreflightAnswerEnum.Yes,
                    Note = number == ObjectivePreflight.OwnerQuestionNumber && !ownerBasis ? "" : "Operator inspected evidence for question " + number,
                    AnsweredBy = "spoofed-actor", AnsweredUtc = DateTime.UnixEpoch
                }).ToList()
            };
        }

        private async Task RunPreflightDraftWireTestsAsync()
        {
            await RunTest("Tenant-admin preflight sweep includes other tenant users but never another tenant", async () =>
            {
                using (SurfaceParityHarness h = await SurfaceParityHarness.StartAsync().ConfigureAwait(false))
                {
                    UserMaster second = new UserMaster(Constants.DefaultTenantId, "draft-second@example.test", "fixture");
                    await h.Driver.Users.CreateAsync(second).ConfigureAwait(false);
                    TenantMetadata otherTenant = new TenantMetadata("Other draft tenant");
                    await h.Driver.Tenants.CreateAsync(otherTenant).ConfigureAwait(false);
                    UserMaster foreign = new UserMaster(otherTenant.Id, "draft-foreign@example.test", "fixture");
                    await h.Driver.Users.CreateAsync(foreign).ConfigureAwait(false);
                    ObjectiveService service = new ObjectiveService(h.Driver);
                    Objective own = await SeedDraftObjectiveAsync(h).ConfigureAwait(false);
                    Objective sameTenant = await service.CreateAsync(AuthContext.Authenticated(Constants.DefaultTenantId, second.Id, false, false, "Test"),
                        new ObjectiveUpsertRequest { Title = "Other user draft", Status = ObjectiveStatusEnum.Planned, AutoDispatchEnabled = true }).ConfigureAwait(false);
                    Objective outside = await service.CreateAsync(AuthContext.Authenticated(otherTenant.Id, foreign.Id, false, false, "Test"),
                        new ObjectiveUpsertRequest { Title = "Outside tenant draft", Status = ObjectiveStatusEnum.Planned, AutoDispatchEnabled = true }).ConfigureAwait(false);
                    ObjectivePreflightDraftSweep result = await service.SweepPreflightDraftsAsync(
                        AuthContext.Authenticated(Constants.DefaultTenantId, Constants.DefaultUserId, false, true, "Test")).ConfigureAwait(false);
                    AssertEqual(2, result.Drafted);
                    AssertNotNull((await h.Driver.Objectives.ReadAsync(own.Id).ConfigureAwait(false))!.Preparation.PreflightDraft);
                    AssertNotNull((await h.Driver.Objectives.ReadAsync(sameTenant.Id).ConfigureAwait(false))!.Preparation.PreflightDraft);
                    AssertTrue((await h.Driver.Objectives.ReadAsync(outside.Id).ConfigureAwait(false))!.Preparation.PreflightDraft == null);
                    // A non-admin operator still reviews only its own worksheet, with server-authenticated attribution.
                    AuthContext operatorCaller = AuthContext.Authenticated(Constants.DefaultTenantId, Constants.DefaultUserId,
                        false, false, "Bearer", "crd_preflight_fixture", "Isolated worksheet operator");
                    Objective ownReview = await SeedDraftObjectiveAsync(h).ConfigureAwait(false);
                    ObjectivePreflightDraft proposed = await service.DraftPreflightAsync(operatorCaller, ownReview.Id).ConfigureAwait(false);
                    DraftWire wire = JsonSerializer.Deserialize<DraftWire>(JsonSerializer.Serialize(proposed), _DraftWireJson)!;
                    ObjectivePreflightDraftDecision decision = JsonSerializer.Deserialize<ObjectivePreflightDraftDecision>(
                        JsonSerializer.Serialize(Decision(wire, true)), _DraftWireJson)!;
                    await service.DecidePreflightDraftAsync(operatorCaller, ownReview.Id, decision).ConfigureAwait(false);
                    Objective reopened = (await h.Driver.Objectives.ReadAsync(ownReview.Id).ConfigureAwait(false))!;
                    AssertTrue(ObjectivePreflightEvaluator.IsComplete(reopened.Preparation.Preflight));
                    DraftWire audit = JsonSerializer.Deserialize<DraftWire>(JsonSerializer.Serialize(reopened.Preparation.PreflightDraft), _DraftWireJson)!;
                    AssertEqual(operatorCaller.CredentialId, audit.CreatedCredentialId);
                    AssertEqual(operatorCaller.CredentialId, audit.DecidedCredentialId);
                    AssertEqual(operatorCaller.PrincipalDisplay, audit.CreatedPrincipalDisplay);
                    AssertEqual(operatorCaller.PrincipalDisplay, audit.DecidedPrincipalDisplay);
                    bool foreignRefused = false;
                    try { await service.DraftPreflightAsync(operatorCaller, sameTenant.Id).ConfigureAwait(false); }
                    catch (ObjectiveNotFoundException) { foreignRefused = true; }
                    AssertTrue(foreignRefused, "a non-admin operator cannot review another user's objective");
                }
            }).ConfigureAwait(false);

            await RunTest("Preflight legacy raw JSON CAS preserves concurrent writes and rejects terminal stale backlog draft", async () =>
            {
                using (SurfaceParityHarness h = await SurfaceParityHarness.StartAsync().ConfigureAwait(false))
                {
                    Objective row = await SeedDraftObjectiveAsync(h).ConfigureAwait(false);
                    using (Microsoft.Data.Sqlite.SqliteConnection connection = new Microsoft.Data.Sqlite.SqliteConnection(((Armada.Core.Database.Sqlite.SqliteDatabaseDriver)h.Driver).ConnectionString))
                    {
                        await connection.OpenAsync().ConfigureAwait(false);
                        using (Microsoft.Data.Sqlite.SqliteCommand command = connection.CreateCommand())
                        {
                            command.CommandText = "UPDATE objectives SET description = NULL, preparation_json = '{}' WHERE id = @id;";
                            command.Parameters.AddWithValue("@id", row.Id);
                            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                        }
                    }
                    DraftWire draft = DraftReply(await h.RestAsync(HttpMethod.Post, DraftPath(row.Id), new { }).ConfigureAwait(false));
                    Objective expected = (await h.Driver.Objectives.ReadAsync(row.Id).ConfigureAwait(false))!;
                    Objective concurrent = (await h.Driver.Objectives.ReadAsync(row.Id).ConfigureAwait(false))!;
                    concurrent.Title = "Concurrent title must survive";
                    await h.Driver.Objectives.UpdateAsync(concurrent).ConfigureAwait(false);
                    Objective stale = (await h.Driver.Objectives.ReadAsync(row.Id).ConfigureAwait(false))!;
                    stale.Title = "Stale writer must not win";
                    AssertFalse(await h.Driver.Objectives.TryUpdateAsync(stale, expected).ConfigureAwait(false));
                    AssertEqual("Concurrent title must survive", (await h.Driver.Objectives.ReadAsync(row.Id).ConfigureAwait(false))!.Title);
                    expected = (await h.Driver.Objectives.ReadAsync(row.Id).ConfigureAwait(false))!;
                    concurrent = (await h.Driver.Objectives.ReadAsync(row.Id).ConfigureAwait(false))!;
                    concurrent.Rank = expected.Rank + 1;
                    await h.Driver.Objectives.UpdateAsync(concurrent).ConfigureAwait(false);
                    AssertFalse(await h.Driver.Objectives.TryUpdateAsync(stale, expected).ConfigureAwait(false), "Concurrent rank is also a full-row CAS conflict.");
                    AssertEqual(expected.Rank + 1, (await h.Driver.Objectives.ReadAsync(row.Id).ConfigureAwait(false))!.Rank);

                    // A terminal legacy backlog value is not the lifecycle-normalized value returned to readers.
                    using (Microsoft.Data.Sqlite.SqliteConnection connection = new Microsoft.Data.Sqlite.SqliteConnection(((Armada.Core.Database.Sqlite.SqliteDatabaseDriver)h.Driver).ConnectionString))
                    {
                        await connection.OpenAsync().ConfigureAwait(false);
                        using (Microsoft.Data.Sqlite.SqliteCommand command = connection.CreateCommand())
                        {
                            command.CommandText = "UPDATE objectives SET status = 'Completed', backlog_state = 'ReadyForDispatch' WHERE id = @id;";
                            command.Parameters.AddWithValue("@id", row.Id);
                            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                        }
                    }
                    DraftWire rejected = DraftReply(await h.RestAsync(HttpMethod.Post, DraftPath(row.Id) + "/decision", Decision(draft, false)).ConfigureAwait(false));
                    AssertEqual("Rejected", rejected.State);
                }
            }).ConfigureAwait(false);

            await RunTest("HTTP preflight draft is separate from recorded answers and approval uses authenticated actor", async () =>
            {
                using (SurfaceParityHarness h = await SurfaceParityHarness.StartAsync().ConfigureAwait(false))
                {
                    Objective row = await SeedDraftObjectiveAsync(h).ConfigureAwait(false);
                    DraftWire draft = DraftReply(await h.RestAsync(HttpMethod.Post, DraftPath(row.Id), new { }).ConfigureAwait(false));
                    AssertEqual(14, draft.Questions.Count);
                    AssertTrue(draft.Questions.All(answer => answer.Answer == ObjectivePreflightAnswerEnum.Unanswered));
                    AssertTrue(draft.Questions.All(answer => answer.Note.Contains(draft.InputSha256, StringComparison.Ordinal)));
                    Objective stored = (await h.Driver.Objectives.ReadAsync(row.Id).ConfigureAwait(false))!;
                    AssertFalse(ObjectivePreflightEvaluator.IsComplete(stored.Preparation.Preflight));
                    AssertEqual(0, stored.VoyageIds.Count);
                    SurfaceReply noBasis = await h.RestAsync(HttpMethod.Post, DraftPath(row.Id) + "/decision", Decision(draft, true, ownerBasis: false)).ConfigureAwait(false);
                    AssertEqual(409, noBasis.Status, noBasis.ToString());
                    AssertContains("preflight_draft_review_incomplete", noBasis.Body);
                    DraftWire approved = DraftReply(await h.RestAsync(HttpMethod.Post, DraftPath(row.Id) + "/decision", Decision(draft, true)).ConfigureAwait(false));
                    AssertEqual("Approved", approved.State);
                    AssertEqual(1, approved.ApprovedCount);
                    AssertEqual(h.Caller.UserId, approved.DecidedBy);
                    AssertTrue(approved.DecidedUtc > DateTime.UnixEpoch);
                    stored = (await h.Driver.Objectives.ReadAsync(row.Id).ConfigureAwait(false))!;
                    AssertTrue(ObjectivePreflightEvaluator.IsComplete(stored.Preparation.Preflight));
                    AssertTrue(stored.Preparation.Preflight.Questions.All(answer => answer.AnsweredBy == h.Caller.UserId && answer.AnsweredUtc > DateTime.UnixEpoch));
                    AssertEqual(0, stored.VoyageIds.Count);
                    SurfaceReply totalsReply = await h.RestAsync(HttpMethod.Post, "/api/v1/objectives/preflight-drafts/sweep", new { }).ConfigureAwait(false);
                    AssertEqual(200, totalsReply.Status, totalsReply.ToString());
                    DraftSweepWire totals = JsonSerializer.Deserialize<DraftSweepWire>(totalsReply.Body, _DraftWireJson)!;
                    AssertEqual(1, totals.Approved);
                    AssertEqual(0, totals.Drafted);
                    SurfaceReply repeated = await h.RestAsync(HttpMethod.Post, DraftPath(row.Id) + "/decision", Decision(draft, true)).ConfigureAwait(false);
                    AssertEqual(409, repeated.Status, repeated.ToString());
                    AssertContains("preflight_draft_not_pending", repeated.Body);
                }
            }).ConfigureAwait(false);

            await RunTest("HTTP preflight approval refuses changed source target claim or check inputs and rejection preserves answers", async () =>
            {
                using (SurfaceParityHarness h = await SurfaceParityHarness.StartAsync().ConfigureAwait(false))
                {
                    foreach (string changed in new[] { "source", "target", "claim", "check" })
                    {
                        Objective row = await SeedDraftObjectiveAsync(h).ConfigureAwait(false);
                        DraftWire draft = DraftReply(await h.RestAsync(HttpMethod.Post, DraftPath(row.Id), new { }).ConfigureAwait(false));
                        row = (await h.Driver.Objectives.ReadAsync(row.Id).ConfigureAwait(false))!;
                        string before = JsonSerializer.Serialize(row.Preparation.Preflight);
                        if (changed == "source") row.Preparation.Source = new ObjectivePreparationAnchor { ResolvedCommit = new string('a', 40) };
                        if (changed == "target") row.Preparation.Target = new ObjectivePreparationAnchor { ResolvedCommit = new string('b', 40) };
                        if (changed == "claim") row.Preparation.Claims.Add(new ObjectivePreparationClaim { Id = "new-claim" });
                        if (changed == "check") row.CheckRunIds.Add("chk_changed");
                        await h.Driver.Objectives.UpdateAsync(row).ConfigureAwait(false);
                        SurfaceReply stale = await h.RestAsync(HttpMethod.Post, DraftPath(row.Id) + "/decision", Decision(draft, true)).ConfigureAwait(false);
                        AssertEqual(409, stale.Status, stale.ToString());
                        AssertContains("draft_inputs_stale", stale.Body);
                        DraftWire persistedAudit = JsonSerializer.Deserialize<DraftWire>(JsonSerializer.Serialize(
                            (await h.Driver.Objectives.ReadAsync(row.Id).ConfigureAwait(false))!.Preparation.PreflightDraft), _DraftWireJson)!;
                        AssertEqual(1, persistedAudit.StaleCount);
                        DraftWire rejected = DraftReply(await h.RestAsync(HttpMethod.Post, DraftPath(row.Id) + "/decision", Decision(draft, false, "Inputs changed; redraft")).ConfigureAwait(false));
                        AssertEqual("Rejected", rejected.State);
                        AssertEqual(1, rejected.RejectedCount);
                        AssertEqual(1, rejected.StaleCount);
                        row = (await h.Driver.Objectives.ReadAsync(row.Id).ConfigureAwait(false))!;
                        AssertEqual(before, JsonSerializer.Serialize(row.Preparation.Preflight));
                    }
                }
            }).ConfigureAwait(false);

            await RunTest("HTTP preflight draft denies mission-owned administrator approval and rejects ineligible drafting", async () =>
            {
                using (SurfaceParityHarness h = await SurfaceParityHarness.StartAsync().ConfigureAwait(false))
                {
                    Objective off = await SeedDraftObjectiveAsync(h, false).ConfigureAwait(false);
                    SurfaceReply ineligible = await h.RestAsync(HttpMethod.Post, DraftPath(off.Id), new { }).ConfigureAwait(false);
                    AssertEqual(409, ineligible.Status, ineligible.ToString());
                    AssertContains("preflight_draft_not_eligible", ineligible.Body);
                    Objective row = await SeedDraftObjectiveAsync(h).ConfigureAwait(false);
                    DraftWire draft = DraftReply(await h.RestAsync(HttpMethod.Post, DraftPath(row.Id), new { }).ConfigureAwait(false));
                    Mission captain = await h.Driver.Missions.CreateAsync(new Mission("Preflight captain")
                    { TenantId = Constants.DefaultTenantId, UserId = Constants.DefaultUserId }).ConfigureAwait(false);
                    string token = h.CreateMissionToken(Constants.DefaultTenantId, Constants.DefaultUserId, captain.Id);
                    foreach (string path in new[] { DraftPath(row.Id), DraftPath(row.Id) + "/decision", "/api/v1/objectives/preflight-drafts/sweep" })
                    {
                        SurfaceReply refused = await h.RestAsync(HttpMethod.Post, path, Decision(draft, true), token).ConfigureAwait(false);
                        AssertEqual(403, refused.Status, refused.ToString());
                    }
                    string askToken = h.CreateAskTurnToken(Constants.DefaultTenantId, Constants.DefaultUserId, "ask_preflight_test", "turn_preflight_test");
                    SurfaceReply askRefused = await h.RestAsync(HttpMethod.Post, DraftPath(row.Id) + "/decision", Decision(draft, true), askToken).ConfigureAwait(false);
                    AssertEqual(401, askRefused.Status, askRefused.ToString());
                    AssertFalse(ObjectivePreflightEvaluator.IsComplete((await h.Driver.Objectives.ReadAsync(row.Id).ConfigureAwait(false))!.Preparation.Preflight));
                    List<ArmadaEvent> approvals = await h.Driver.Events.EnumerateByTypeAsync("objective.preflight_draft.approved").ConfigureAwait(false);
                    AssertEqual(0, approvals.Count);
                }
            }).ConfigureAwait(false);

            await RunTest("Concurrent HTTP approval and rejection consume exactly one pending draft", async () =>
            {
                using (SurfaceParityHarness h = await SurfaceParityHarness.StartAsync().ConfigureAwait(false))
                {
                    Objective row = await SeedDraftObjectiveAsync(h).ConfigureAwait(false);
                    DraftWire draft = DraftReply(await h.RestAsync(HttpMethod.Post, DraftPath(row.Id), new { }).ConfigureAwait(false));
                    SurfaceReply[] results = await Task.WhenAll(
                        h.RestAsync(HttpMethod.Post, DraftPath(row.Id) + "/decision", Decision(draft, true)),
                        h.RestAsync(HttpMethod.Post, DraftPath(row.Id) + "/decision", Decision(draft, false, "Operator rejects pending evidence"))).ConfigureAwait(false);
                    AssertEqual(1, results.Count(reply => reply.Status == 200));
                    AssertEqual(1, results.Count(reply => reply.Status == 409));
                    DraftWire winner = JsonSerializer.Deserialize<DraftWire>(results.Single(reply => reply.Status == 200).Body, _DraftWireJson)!;
                    AssertEqual(1, winner.ApprovedCount + winner.RejectedCount);
                    List<ArmadaEvent> approvals = await h.Driver.Events.EnumerateByTypeAsync("objective.preflight_draft.approved").ConfigureAwait(false);
                    List<ArmadaEvent> rejections = await h.Driver.Events.EnumerateByTypeAsync("objective.preflight_draft.rejected").ConfigureAwait(false);
                    AssertEqual(1, approvals.Count + rejections.Count);
                }
            }).ConfigureAwait(false);

            await RunTest("HTTP draft sweep counts invalid inputs with a named failure and retains the audit", async () =>
            {
                using (SurfaceParityHarness h = await SurfaceParityHarness.StartAsync().ConfigureAwait(false))
                {
                    Objective row = await SeedDraftObjectiveAsync(h).ConfigureAwait(false);
                    row.Preparation.Claims = new List<ObjectivePreparationClaim> { null! };
                    await h.Driver.Objectives.UpdateAsync(row).ConfigureAwait(false);
                    SurfaceReply response = await h.RestAsync(HttpMethod.Post, "/api/v1/objectives/preflight-drafts/sweep", new { }).ConfigureAwait(false);
                    AssertEqual(200, response.Status, response.ToString());
                    DraftSweepWire sweep = JsonSerializer.Deserialize<DraftSweepWire>(response.Body, _DraftWireJson)!;
                    AssertEqual(0, sweep.Drafted); AssertEqual(1, sweep.Failed);
                    AssertContains(row.Id + ": preflight_draft_inputs_invalid", sweep.Failures.Single());
                    AssertEqual(1, sweep.FailedTotal);
                    Objective persisted = (await h.Driver.Objectives.ReadAsync(row.Id).ConfigureAwait(false))!;
                    DraftWire persistedAudit = JsonSerializer.Deserialize<DraftWire>(JsonSerializer.Serialize(persisted.Preparation.PreflightDraft), _DraftWireJson)!;
                    AssertEqual(0, persistedAudit.ApprovedCount);
                    AssertEqual(0, persistedAudit.DraftedCount);
                    AssertEqual(1, persistedAudit.FailedCount);
                    persisted.Preparation.Claims = new List<ObjectivePreparationClaim>();
                    await h.Driver.Objectives.UpdateAsync(persisted).ConfigureAwait(false);
                    ObjectivePreflightDraft redraft = await new ObjectiveService(h.Driver).DraftPreflightAsync(h.Caller, row.Id).ConfigureAwait(false);
                    DraftWire reopenedAudit = JsonSerializer.Deserialize<DraftWire>(JsonSerializer.Serialize(redraft), _DraftWireJson)!;
                    AssertEqual(1, reopenedAudit.FailedCount);
                    AssertEqual(1, reopenedAudit.DraftedCount);
                    List<ArmadaEvent> receipts = await h.Driver.Events.EnumerateByTypeAsync("objective.preflight_draft.sweep").ConfigureAwait(false);
                    AssertContains("failed=1", receipts.Single().Message);
                    AssertFalse(ObjectivePreflightEvaluator.IsComplete((await h.Driver.Objectives.ReadAsync(row.Id).ConfigureAwait(false))!.Preparation.Preflight));
                }
            }).ConfigureAwait(false);

            await RunTest("HTTP draft sweep reports persisted operator actions rather than scheduler dispatches", async () =>
            {
                using (SurfaceParityHarness h = await SurfaceParityHarness.StartAsync().ConfigureAwait(false))
                {
                    Objective row = await SeedDraftObjectiveAsync(h).ConfigureAwait(false);
                    SurfaceReply sweep = await h.RestAsync(HttpMethod.Post, "/api/v1/objectives/preflight-drafts/sweep", new { }).ConfigureAwait(false);
                    AssertEqual(200, sweep.Status, sweep.ToString());
                    DraftSweepWire first = JsonSerializer.Deserialize<DraftSweepWire>(sweep.Body, _DraftWireJson)!;
                    AssertEqual(1, first.Drafted); AssertEqual(0, first.Approved); AssertEqual(0, first.Rejected); AssertEqual(0, first.Failed);
                    List<ArmadaEvent> drafts = await h.Driver.Events.EnumerateByTypeAsync("objective.preflight_draft.drafted").ConfigureAwait(false);
                    DraftWire draft = JsonSerializer.Deserialize<DraftWire>(drafts.Single(item => item.EntityId == row.Id).Payload!, _DraftWireJson)!;
                    DraftReply(await h.RestAsync(HttpMethod.Post, DraftPath(row.Id) + "/decision", Decision(draft, false, "Need owner evidence")).ConfigureAwait(false));
                    sweep = await h.RestAsync(HttpMethod.Post, "/api/v1/objectives/preflight-drafts/sweep", new { }).ConfigureAwait(false);
                    DraftSweepWire second = JsonSerializer.Deserialize<DraftSweepWire>(sweep.Body, _DraftWireJson)!;
                    AssertEqual(1, second.Drafted); AssertEqual(0, second.Approved); AssertEqual(1, second.Rejected); AssertEqual(0, second.Failed);
                    AssertEqual(0, (await h.Driver.Objectives.ReadAsync(row.Id).ConfigureAwait(false))!.VoyageIds.Count);
                }
            }).ConfigureAwait(false);
        }
    }
}
