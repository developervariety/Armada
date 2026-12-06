namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using Microsoft.Data.Sqlite;
    using Armada.Core.Enums;
    using Armada.Core.Database;
    using Armada.Core.Database.Mysql;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Server.Mcp.Tools;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using SyslogLogging;
    using MysqlTableQueries = Armada.Core.Database.Mysql.Queries.TableQueries;
    using PostgresqlTableQueries = Armada.Core.Database.Postgresql.Queries.TableQueries;
    using SqliteTableQueries = Armada.Core.Database.Sqlite.Queries.TableQueries;
    using SqlServerTableQueries = Armada.Core.Database.SqlServer.Queries.TableQueries;

    /// <summary>
    /// Unit coverage for internal-first objective capture, linkage, and filtering flows.
    /// </summary>
    public partial class ObjectiveServiceTests : TestSuite
    {
        private static async Task<object> InvokeObjectiveHandlerAsync(
            Dictionary<string, Func<JsonElement?, Task<object>>> handlers, string handlerName, string json)
        {
            using (JsonDocument document = JsonDocument.Parse(json))
            {
                return await handlers[handlerName](document.RootElement).ConfigureAwait(false);
            }
        }

        /// <inheritdoc />
        public override string Name => "Objective Service";

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunPreflightDraftWireTestsAsync().ConfigureAwait(false);
            await RunTest("Campaign completion waits for all descendant rows and their evidence", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                await EnsureTenantAndUserAsync(testDb, "ten_campaign", "usr_campaign").ConfigureAwait(false);
                AuthContext auth = AuthContext.Authenticated("ten_campaign", "usr_campaign", false, true, "UnitTest");
                ObjectiveService service = new ObjectiveService(testDb.Driver);
                Objective root = await service.CreateAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "Campaign", Status = ObjectiveStatusEnum.InProgress,
                    Tags = new List<string> { "campaign:example" }, AcceptanceCriteria = new List<string> { "Deliver every scoped item" }
                }).ConfigureAwait(false);
                Objective parent = root;
                for (int depth = 0; depth < 3; depth++)
                    parent = await service.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "Nested delivery group", ParentObjectiveId = parent.Id, Status = ObjectiveStatusEnum.Completed
                    }).ConfigureAwait(false);
                Objective leaf = await service.CreateAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "Unfinished leaf", ParentObjectiveId = parent.Id, Status = ObjectiveStatusEnum.InProgress
                }).ConfigureAwait(false);
                await AssertThrowsAsync<InvalidOperationException>(async () => await service.UpdateAsync(auth, root.Id,
                    new ObjectiveUpsertRequest { Status = ObjectiveStatusEnum.Completed }).ConfigureAwait(false)).ConfigureAwait(false);
                AssertEqual(ObjectiveStatusEnum.InProgress, NotNull(await service.ReadAsync(auth, root.Id).ConfigureAwait(false)).Status);
                await service.UpdateAsync(auth, leaf.Id, new ObjectiveUpsertRequest { Status = ObjectiveStatusEnum.Completed }).ConfigureAwait(false);
                await AssertThrowsAsync<InvalidOperationException>(async () => await service.UpdateAsync(auth, root.Id,
                    new ObjectiveUpsertRequest { Status = ObjectiveStatusEnum.Completed }).ConfigureAwait(false)).ConfigureAwait(false);
                await service.UpdateAsync(auth, leaf.Id, new ObjectiveUpsertRequest
                {
                    EvidenceLinks = new List<string> { "https://example.test/verified-source-and-checks" }
                }).ConfigureAwait(false);
                Objective completed = await service.UpdateAsync(auth, root.Id,
                    new ObjectiveUpsertRequest { Status = ObjectiveStatusEnum.Completed }).ConfigureAwait(false);
                List<Objective> scope = await testDb.Driver.Objectives.EnumerateAsync().ConfigureAwait(false);
                CampaignCloseoutReport report = CampaignCloseoutEvaluator.Evaluate(root.Id, scope);
                AssertEqual(5, report.Objectives.Count, "closeout reaches beyond the summary tree's two levels");
                AssertEqual(0, report.Items.Count, "completed-child proof can support the parent");
                AssertEqual("Deliver every scoped item", completed.AcceptanceCriteria.Single(), "criteria are not removed to close the parent");
                Mission delivered = await testDb.Driver.Missions.CreateAsync(new Mission("Delivered work")
                { TenantId = auth.TenantId, UserId = auth.UserId }).ConfigureAwait(false);
                leaf.MissionIds.Add(delivered.Id);
                leaf.Status = ObjectiveStatusEnum.InProgress;
                await testDb.Driver.Objectives.UpdateAsync(leaf).ConfigureAwait(false);
                MergeEntry entry = await testDb.Driver.MergeEntries.CreateAsync(new MergeEntry
                {
                    TenantId = auth.TenantId, UserId = auth.UserId, MissionId = delivered.Id,
                    Status = MergeStatusEnum.Failed, DeliveryEvidence = new LandingReconcileEvidence
                    { MissionId = delivered.Id, EvidenceCommit = new string('a', 40), TargetRef = "origin/main" }
                }).ConfigureAwait(false);
                report = await CampaignCloseoutEvaluator.EvaluateAsync(testDb.Driver, root.Id,
                    await testDb.Driver.Objectives.EnumerateAsync().ConfigureAwait(false)).ConfigureAwait(false);
                AssertEqual(1, report.RecordedDeliveredWork.Count, "recorded delivery makes stranded unfinished work visible");
                AssertEqual(entry.Id, report.RecordedDeliveredWork[0].MergeEntryId);
                AssertTrue(report.Items.Any(item => item.ObjectiveId == leaf.Id && item.Reason == "objective_not_completed"),
                    "delivery evidence alone cannot approve the objective's criteria");
                leaf.Status = ObjectiveStatusEnum.Cancelled;
                await testDb.Driver.Objectives.UpdateAsync(leaf).ConfigureAwait(false);
                report = CampaignCloseoutEvaluator.Evaluate(root.Id, await testDb.Driver.Objectives.EnumerateAsync().ConfigureAwait(false));
                AssertTrue(report.Items.Any(item => item.ObjectiveId == leaf.Id && item.Reason == "objective_not_completed"),
                    "cancelled scope cannot silently count as delivery");

                await service.UpdateAsync(auth, root.Id,
                    new ObjectiveUpsertRequest { Status = ObjectiveStatusEnum.InProgress }).ConfigureAwait(false);
                root = NotNull(await service.ReadAsync(auth, root.Id).ConfigureAwait(false));
                ObjectivePreparationClaim retirement = new ObjectivePreparationClaim
                {
                    Id = "campaign-retirement:" + leaf.Id, Kind = ObjectivePreparationClaimKindEnum.OwnerDecision,
                    Text = "The owner retired this scope without claiming delivery.",
                    EvidenceLinks = new List<string> { "https://example.test/owner-retirement" },
                    State = ObjectivePreparationClaimStateEnum.Verified, VerifiedUtc = DateTime.UtcNow
                };
                root.Preparation = new ObjectivePreparation { Claims = new List<ObjectivePreparationClaim> { retirement } };
                root.EvidenceLinks.Add("https://example.test/campaign-acceptance");
                foreach (Objective group in scope.Where(row => row.Id != root.Id && row.Id != leaf.Id))
                {
                    group.EvidenceLinks.Add("https://example.test/group-acceptance");
                    await testDb.Driver.Objectives.UpdateAsync(group).ConfigureAwait(false);
                }
                await service.UpdateAsync(auth, root.Id, new ObjectiveUpsertRequest
                { Preparation = root.Preparation, EvidenceLinks = root.EvidenceLinks }).ConfigureAwait(false);
                completed = await service.UpdateAsync(auth, root.Id,
                    new ObjectiveUpsertRequest { Status = ObjectiveStatusEnum.Completed }).ConfigureAwait(false);
                report = CampaignCloseoutEvaluator.Evaluate(root.Id, await testDb.Driver.Objectives.EnumerateAsync().ConfigureAwait(false));
                AssertEqual(0, report.Items.Count, "an explicit verified retirement permits structural closeout");
                AssertEqual(ObjectiveStatusEnum.Cancelled, NotNull(await service.ReadAsync(auth, leaf.Id).ConfigureAwait(false)).Status,
                    "retirement does not pretend delivery or change the cancelled record");
                AssertEqual(parent.Id, NotNull(await service.ReadAsync(auth, leaf.Id).ConfigureAwait(false)).ParentObjectiveId);
                AssertEqual("Deliver every scoped item", completed.AcceptanceCriteria.Single());

                AssertEqual(1, report.RecordedRetirements.Count);
                AssertEqual(leaf.Id, report.RecordedRetirements.Single().ObjectiveId);
                AssertEqual(retirement.EvidenceLinks.Single(), report.RecordedRetirements.Single().EvidenceLinks.Single());
                AssertEqual(5, report.Objectives.Count, "retired rows remain visible to the evidence reviewer");
                scope = await testDb.Driver.Objectives.EnumerateAsync().ConfigureAwait(false);
                Objective scopedRoot = scope.Single(row => row.Id == root.Id);
                Objective scopedLeaf = scope.Single(row => row.Id == leaf.Id);
                ObjectivePreparationClaim scopedClaim = scopedRoot.Preparation!.Claims.Single();
                void AssertRetirementBlocked(string reason)
                {
                    CampaignCloseoutReport rejected = CampaignCloseoutEvaluator.Evaluate(root.Id, scope);
                    AssertTrue(rejected.Items.Any(item => item.ObjectiveId == leaf.Id && item.Reason == "objective_not_completed"), reason);
                    AssertEqual(0, rejected.RecordedRetirements.Count, reason);
                }
                scopedClaim.Kind = ObjectivePreparationClaimKindEnum.SourcePath;
                AssertRetirementBlocked("a source claim cannot authorize retirement");
                scopedClaim.Kind = ObjectivePreparationClaimKindEnum.OwnerDecision;
                scopedClaim.State = ObjectivePreparationClaimStateEnum.NeedsRecheck;
                AssertRetirementBlocked("a stale claim cannot authorize retirement");
                scopedClaim.State = ObjectivePreparationClaimStateEnum.Verified;
                scopedClaim.InvalidatedUtc = DateTime.UtcNow;
                AssertRetirementBlocked("an invalidated claim cannot authorize retirement");
                scopedClaim.InvalidatedUtc = null;
                scopedClaim.InvalidationReason = "Recheck required";
                AssertRetirementBlocked("an unresolved invalidation reason blocks retirement");
                scopedClaim.InvalidationReason = null;
                scopedClaim.VerifiedUtc = null;
                AssertRetirementBlocked("verification must have a time");
                scopedClaim.VerifiedUtc = DateTime.UtcNow;
                scopedClaim.Text = " ";
                AssertRetirementBlocked("retirement must state its reason");
                scopedClaim.Text = retirement.Text;
                scopedClaim.EvidenceLinks.Clear();
                AssertRetirementBlocked("a retirement needs direct evidence");
                scopedClaim.EvidenceLinks.Add("https://example.test/owner-retirement");
                scopedClaim.DependsOn = ObjectivePreparationDependencyEnum.Source;
                AssertRetirementBlocked("source-dependent claims cannot record scope retirement");
                scopedClaim.DependsOn = ObjectivePreparationDependencyEnum.None;
                scopedClaim.Id += "-other";
                AssertRetirementBlocked("retirement must name the exact descendant");
                scopedClaim.Id = retirement.Id;
                scopedRoot.Preparation!.Claims.Add(scopedClaim);
                AssertRetirementBlocked("duplicate retirement decisions are ambiguous");
                scopedRoot.Preparation.Claims.RemoveAt(1);
                scopedLeaf.Status = ObjectiveStatusEnum.InProgress;
                AssertRetirementBlocked("a retirement claim cannot waive active work");
                scopedLeaf.Status = ObjectiveStatusEnum.Cancelled;
                Objective activeChild = new Objective { Title = "Live scope", ParentObjectiveId = leaf.Id, Status = ObjectiveStatusEnum.InProgress };
                scope.Add(activeChild);
                report = CampaignCloseoutEvaluator.Evaluate(root.Id, scope);
                AssertTrue(report.Items.Any(item => item.ObjectiveId == activeChild.Id && item.Reason == "objective_not_completed"),
                    "retiring a parent does not hide its live children");
                scope.Remove(activeChild);
                foreach (Objective group in scope.Where(row => row.Id != leaf.Id)) group.EvidenceLinks.Clear();
                report = CampaignCloseoutEvaluator.Evaluate(root.Id, scope);
                AssertTrue(report.Items.Any(item => item.ObjectiveId == root.Id && item.Reason == "completion_evidence_missing"),
                    "retired scope cannot provide delivered-child evidence");
            }).ConfigureAwait(false);

            await RunTest("Ready labels require complete preflight and stale repair preserves queue intent", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                await EnsureTenantAndUserAsync(testDb, "ten_ready", "usr_ready").ConfigureAwait(false);
                AuthContext auth = AuthContext.Authenticated("ten_ready", "usr_ready", false, true, "UnitTest");
                Objective blocker = await testDb.Driver.Objectives.CreateAsync(new Objective
                {
                    TenantId = "ten_ready", UserId = "usr_ready", Title = "Dependency"
                }).ConfigureAwait(false);
                Objective legacy = await testDb.Driver.Objectives.CreateAsync(new Objective
                {
                    TenantId = "ten_ready", UserId = "usr_ready", Title = "Stale ready row",
                    Status = ObjectiveStatusEnum.Planned, BacklogState = ObjectiveBacklogStateEnum.ReadyForDispatch,
                    Priority = ObjectivePriorityEnum.P0, Rank = 7, BlockedByObjectiveIds = new List<string> { blocker.Id }
                }).ConfigureAwait(false);
                ObjectiveService service = new ObjectiveService(testDb.Driver);
                await service.ReadAsync(auth, legacy.Id).ConfigureAwait(false);
                Objective repaired = NotNull(await testDb.Driver.Objectives.ReadAsync(legacy.Id).ConfigureAwait(false));
                AssertEqual(ObjectiveBacklogStateEnum.Triaged, repaired.BacklogState, "legacy ready rows are repaired in storage");
                AssertEqual(ObjectivePriorityEnum.P0, repaired.Priority);
                AssertEqual(7, repaired.Rank);
                AssertEqual(blocker.Id, repaired.BlockedByObjectiveIds.Single());
                Objective saved = await service.UpdateAsync(auth, legacy.Id,
                    new ObjectiveUpsertRequest { BacklogState = ObjectiveBacklogStateEnum.ReadyForDispatch }).ConfigureAwait(false);
                AssertEqual(ObjectiveBacklogStateEnum.Triaged, saved.BacklogState, "a save cannot restore a false ready label");
                ObjectivePreflight preflight = PreflightTestData.Complete();
                saved = await service.UpdateAsync(auth, legacy.Id, new ObjectiveUpsertRequest
                {
                    BacklogState = ObjectiveBacklogStateEnum.ReadyForDispatch,
                    Preparation = new ObjectivePreparation { Preflight = preflight }
                }).ConfigureAwait(false);
                AssertEqual(ObjectiveBacklogStateEnum.ReadyForDispatch, saved.BacklogState, "complete recorded preflight admits the label");
                AssertEqual(blocker.Id, saved.BlockedByObjectiveIds.Single(), "the label does not waive dependencies");
                saved = await service.UpdateAsync(auth, legacy.Id, new ObjectiveUpsertRequest { Preparation = new ObjectivePreparation() }).ConfigureAwait(false);
                AssertEqual(ObjectiveBacklogStateEnum.Triaged, saved.BacklogState, "clearing preflight revokes the label");
            }).ConfigureAwait(false);

            await RunTest("DeleteAsync reports the deleted objective to the deletion callback", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                    string tenantId = "ten_objective_delete";
                    string userId = "usr_objective_delete";
                    await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);
                    AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");

                    Objective created = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "Objective to delete",
                        Status = ObjectiveStatusEnum.Scoped
                    }).ConfigureAwait(false);

                    List<Objective> deleted = new List<Objective>();
                    objectives.OnObjectiveDeleted = objective => deleted.Add(objective);
                    await objectives.DeleteAsync(auth, created.Id).ConfigureAwait(false);

                    AssertEqual(1, deleted.Count, "one deletion is reported once");
                    AssertEqual(created.Id, deleted[0].Id, "the callback names the deleted objective");
                    AssertEqual(tenantId, deleted[0].TenantId, "the callback carries the owning tenant for delivery scope");
                    AssertEqual(userId, deleted[0].UserId, "the callback carries the owning user for delivery scope");
                }
            }).ConfigureAwait(false);

            await RunTest("UpdateAsync reopen then re-complete stamps a new CompletedUtc", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                    string tenantId = "ten_objective_recomplete";
                    string userId = "usr_objective_recomplete";
                    await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);
                    AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");

                    Objective created = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "Recomplete timestamp",
                        Status = ObjectiveStatusEnum.Scoped
                    }).ConfigureAwait(false);

                    Objective firstComplete = await objectives.UpdateAsync(auth, created.Id, new ObjectiveUpsertRequest
                    {
                        Status = ObjectiveStatusEnum.Completed
                    }).ConfigureAwait(false);
                    AssertTrue(firstComplete.CompletedUtc.HasValue, "the first completion stamps CompletedUtc");
                    DateTime firstCompletedUtc = firstComplete.CompletedUtc!.Value;

                    await Task.Delay(20).ConfigureAwait(false);

                    Objective reopened = await objectives.UpdateAsync(auth, created.Id, new ObjectiveUpsertRequest
                    {
                        Status = ObjectiveStatusEnum.Scoped
                    }).ConfigureAwait(false);
                    AssertNull(reopened.CompletedUtc, "leaving Completed clears CompletedUtc");

                    Objective secondComplete = await objectives.UpdateAsync(auth, created.Id, new ObjectiveUpsertRequest
                    {
                        Status = ObjectiveStatusEnum.Completed
                    }).ConfigureAwait(false);
                    AssertTrue(secondComplete.CompletedUtc.HasValue, "re-completion stamps CompletedUtc");
                    AssertTrue(secondComplete.CompletedUtc!.Value > firstCompletedUtc,
                        "re-completion replaces the original CompletedUtc rather than keeping it");
                }
            }).ConfigureAwait(false);

            await RunTest("LinkIncidentAsync is an annotation: a never-dispatched objective stays auto-dispatch eligible", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                IncidentService incidents = new IncidentService(testDb.Driver);

                string tenantId = "ten_incident_link";
                string userId = "usr_incident_link";
                await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);
                AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, false, "UnitTest");

                Fleet targetFleet = new Fleet { TenantId = tenantId, UserId = userId, Name = "Selected target fleet" };
                await testDb.Driver.Fleets.CreateAsync(targetFleet).ConfigureAwait(false);
                Vessel vessel = new Vessel
                {
                    TenantId = tenantId,
                    UserId = userId,
                    FleetId = targetFleet.Id,
                    Name = "Incident Link Vessel",
                    RepoUrl = "file:///tmp/incident-link.git",
                    LocalPath = Path.GetTempPath(),
                    WorkingDirectory = Path.GetTempPath(),
                    DefaultBranch = "main"
                };
                await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                // The voyage belongs to some OTHER objective's failed run; this incident merely records it.
                Voyage otherVoyage = new Voyage("Another objective's failed voyage")
                {
                    TenantId = tenantId,
                    UserId = userId,
                    Status = VoyageStatusEnum.Failed
                };
                await testDb.Driver.Voyages.CreateAsync(otherVoyage).ConfigureAwait(false);
                Mission otherMission = new Mission("Failed stage of the other voyage")
                {
                    TenantId = tenantId,
                    UserId = userId,
                    VesselId = vessel.Id,
                    VoyageId = otherVoyage.Id,
                    Status = MissionStatusEnum.Failed
                };
                await testDb.Driver.Missions.CreateAsync(otherMission).ConfigureAwait(false);

                Objective never = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "Owns the fix, was never dispatched",
                    Status = ObjectiveStatusEnum.Scoped,
                    VesselIds = new List<string> { vessel.Id }
                }).ConfigureAwait(false);
                never = await objectives.UpdateAsync(auth, never.Id, new ObjectiveUpsertRequest
                {
                    AutoDispatchEnabled = true
                }).ConfigureAwait(false);
                AssertTrue(never.AutoDispatchEnabled, "Precondition: the objective is auto-dispatch enabled.");
                AssertEqual(1, AutonomousObjectiveSelector.SelectEligible(new List<Objective> { never }).Count,
                    "Precondition: a Scoped, auto-enabled, never-dispatched objective is eligible.");

                Incident incident = await incidents.CreateAsync(auth, new IncidentUpsertRequest
                {
                    Title = "Mission failed in the other voyage",
                    Status = IncidentStatusEnum.Open,
                    Severity = IncidentSeverityEnum.Medium,
                    VesselId = vessel.Id,
                    MissionId = otherMission.Id,
                    VoyageId = otherVoyage.Id
                }).ConfigureAwait(false);

                Objective linked = await objectives.LinkIncidentAsync(auth, never.Id, incident.Id).ConfigureAwait(false);

                AssertTrue(linked.IncidentIds.Contains(incident.Id), "The incident link itself is recorded.");
                AssertTrue(linked.VesselIds.Contains(vessel.Id), "Delivery context (vessel) is still carried.");
                AssertTrue(linked.FleetIds.Contains(targetFleet.Id), "same-target incident links retain legitimate fleet enrichment");
                AssertEqual(0, linked.VoyageIds.Count, "The incident's voyage must not become the objective's dispatch lineage.");
                AssertEqual(0, linked.MissionIds.Count, "The incident's mission must not become the objective's dispatch lineage.");

                Objective? reloaded = await objectives.ReadAsync(auth, never.Id).ConfigureAwait(false);
                reloaded = NotNull(reloaded);
                AssertEqual(0, reloaded.VoyageIds.Count, "Persisted objective carries no voyage from the incident link.");
                AssertEqual(1, AutonomousObjectiveSelector.SelectEligible(new List<Objective> { reloaded }).Count,
                    "Annotating the objective with an incident must leave it auto-dispatch eligible.");

                Fleet contextFleet = new Fleet { TenantId = tenantId, UserId = userId, Name = "Related incident context" };
                await testDb.Driver.Fleets.CreateAsync(contextFleet).ConfigureAwait(false);
                Vessel contextVessel = new Vessel
                {
                    TenantId = tenantId, UserId = userId, Name = "Related incident vessel",
                    RepoUrl = "file:///tmp/related-incident.git", FleetId = contextFleet.Id
                };
                await testDb.Driver.Vessels.CreateAsync(contextVessel).ConfigureAwait(false);
                Incident crossVessel = await incidents.CreateAsync(auth, new IncidentUpsertRequest
                {
                    Title = "Related fault in another repository", Status = IncidentStatusEnum.Open,
                    Severity = IncidentSeverityEnum.Medium, VesselId = contextVessel.Id
                }).ConfigureAwait(false);
                await objectives.LinkIncidentAsync(auth, never.Id, crossVessel.Id).ConfigureAwait(false);
                Objective targeted = NotNull(await objectives.ReadAsync(auth, never.Id).ConfigureAwait(false));
                AssertEqual(1, targeted.VesselIds.Count, "an incident annotation cannot expand an already selected dispatch target");
                AssertEqual(vessel.Id, targeted.VesselIds[0], "the objective keeps its original target");
                AssertTrue(targeted.IncidentIds.Contains(incident.Id) && targeted.IncidentIds.Contains(crossVessel.Id),
                    "both incident evidence links are preserved");
                AssertFalse(targeted.FleetIds.Contains(contextFleet.Id), "foreign incident context does not expand selected fleet scope");
                AssertEqual(0, targeted.VoyageIds.Count);
                AssertEqual(0, targeted.MissionIds.Count);
                targeted = await objectives.LinkIncidentAsync(auth, never.Id, crossVessel.Id).ConfigureAwait(false);
                AssertEqual(1, targeted.VesselIds.Count, "linking the same incident remains idempotent");
                AssertEqual(2, targeted.IncidentIds.Count);

                Objective unbound = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "Incident fix without a selected target"
                }).ConfigureAwait(false);
                unbound = await objectives.LinkIncidentAsync(auth, unbound.Id, crossVessel.Id).ConfigureAwait(false);
                AssertEqual(1, unbound.VesselIds.Count, "an empty target still infers its incident vessel");
                AssertEqual(contextVessel.Id, unbound.VesselIds[0]);
                AssertTrue(unbound.FleetIds.Contains(contextFleet.Id), "empty-target inference carries its fleet");

                targeted = await objectives.UpdateAsync(auth, never.Id, new ObjectiveUpsertRequest
                {
                    IncidentIds = new List<string> { crossVessel.Id }
                }).ConfigureAwait(false);
                AssertEqual(1, targeted.VesselIds.Count, "direct incident-list updates preserve declared targets");
                AssertEqual(vessel.Id, targeted.VesselIds[0]);
            }).ConfigureAwait(false);

            await RunTest("Deleting a pipeline clears it from a Completed objective with a new snapshot, and the next read succeeds", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                AuthContext auth = AuthContext.Authenticated(Armada.Core.Constants.DefaultTenantId, Armada.Core.Constants.DefaultUserId, true, true, "UnitTest");
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                PipelineService pipelines = new PipelineService(testDb.Driver);
                Pipeline doomed = await testDb.Driver.Pipelines.CreateAsync(new Pipeline("DoomedExample") { TenantId = Armada.Core.Constants.DefaultTenantId }).ConfigureAwait(false);
                Pipeline unused = await testDb.Driver.Pipelines.CreateAsync(new Pipeline("UnusedExample") { TenantId = Armada.Core.Constants.DefaultTenantId }).ConfigureAwait(false);
                Objective completed = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "Completed objective naming a pipeline",
                    Status = ObjectiveStatusEnum.Completed,
                    SuggestedPipelineId = doomed.Id
                }).ConfigureAwait(false);
                Objective before = (await testDb.Driver.Objectives.ReadAsync(completed.Id).ConfigureAwait(false))!;
                int snapshotsBefore = (await testDb.Driver.Events.EnumerateByEntityAsync("objective", completed.Id, 100).ConfigureAwait(false))
                    .Count(evt => evt.EventType == "objective.snapshot");

                RecordWriteResult<Pipeline> deleted = await pipelines.DeleteAsync(auth, doomed.Name).ConfigureAwait(false);
                AssertTrue(deleted.Succeeded, "the pipeline delete succeeds: " + deleted.Message);

                Objective? after = await testDb.Driver.Objectives.ReadAsync(completed.Id).ConfigureAwait(false);
                AssertNull(after!.SuggestedPipelineId, "the objective no longer names the deleted pipeline");
                AssertTrue(after.LastUpdateUtc > before.LastUpdateUtc, "the objective's update time moves");
                List<ArmadaEvent> snapshots = (await testDb.Driver.Events.EnumerateByEntityAsync("objective", completed.Id, 100).ConfigureAwait(false))
                    .Where(evt => evt.EventType == "objective.snapshot").ToList();
                AssertEqual(snapshotsBefore + 1, snapshots.Count, "the clear writes one new snapshot");
                AssertFalse(snapshots.OrderByDescending(evt => evt.CreatedUtc).First().Payload!.Contains(doomed.Id, StringComparison.Ordinal),
                    "the newest snapshot no longer names the deleted pipeline");

                Objective? reread = await new ObjectiveService(testDb.Driver).ReadAsync(auth, completed.Id).ConfigureAwait(false);
                AssertNull(reread!.SuggestedPipelineId, "a later read does not restore the deleted pipeline");

                RecordWriteResult<Pipeline> plain = await pipelines.DeleteAsync(auth, unused.Name).ConfigureAwait(false);
                AssertTrue(plain.Succeeded, "deleting a pipeline no objective names behaves as before");
                AssertNull(await testDb.Driver.Pipelines.ReadAsync(unused.Id).ConfigureAwait(false), "the unused pipeline is gone");
            }).ConfigureAwait(false);

            await RunTest("Snapshot backfill drops a suggested pipeline that no longer exists and names it", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                Objective stale = NewSnapshotObjective("Snapshot naming a missing pipeline");
                stale.SuggestedPipelineId = "ppl_missing_example";
                await testDb.Driver.Objectives.CreateAsync(CopyWithoutPipeline(stale)).ConfigureAwait(false);
                await SeedSnapshotAsync(testDb, stale).ConfigureAwait(false);

                AuthContext auth = AuthContext.Authenticated(Armada.Core.Constants.DefaultTenantId, Armada.Core.Constants.DefaultUserId, true, true, "UnitTest");
                Objective? read = await new ObjectiveService(testDb.Driver).ReadAsync(auth, stale.Id).ConfigureAwait(false);

                AssertNotNull(read, "the read succeeds");
                AssertNull(read!.SuggestedPipelineId, "the backfill does not write the missing pipeline back");
                List<ArmadaEvent> events = await testDb.Driver.Events.EnumerateByEntityAsync("objective", stale.Id, 100).ConfigureAwait(false);
                ArmadaEvent? dropped = events.FirstOrDefault(evt => evt.EventType == ObjectiveService.SnapshotPipelineDroppedEventType);
                AssertNotNull(dropped, "the dropped reference is recorded as a named event");
                AssertContains("ppl_missing_example", dropped!.Payload ?? String.Empty, "the event names the missing pipeline");
            }).ConfigureAwait(false);

            await RunTest("Snapshot backfill runs once per database, not once per objective service", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                AuthContext auth = AuthContext.Authenticated(Armada.Core.Constants.DefaultTenantId, Armada.Core.Constants.DefaultUserId, true, true, "UnitTest");
                Objective original = await new ObjectiveService(testDb.Driver).CreateAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "Original title"
                }).ConfigureAwait(false);

                // A snapshot newer than the row appears after the first service has backfilled. A second service
                // over the same database must not replay snapshots again.
                Objective changed = (await testDb.Driver.Objectives.ReadAsync(original.Id).ConfigureAwait(false))!;
                changed.Title = "Replayed title";
                changed.LastUpdateUtc = DateTime.UtcNow.AddMinutes(5);
                await SeedSnapshotAsync(testDb, changed).ConfigureAwait(false);

                await new ObjectiveService(testDb.Driver).EnumerateAsync(auth, new ObjectiveQuery { PageNumber = 1, PageSize = 10 }).ConfigureAwait(false);
                Objective? row = await testDb.Driver.Objectives.ReadAsync(original.Id).ConfigureAwait(false);
                AssertEqual("Original title", row!.Title, "a second service over the same database does not replay snapshots");
            }).ConfigureAwait(false);

            await RunTest("Snapshot backfill names and skips one objective it cannot restore and restores the rest", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                Objective broken = NewSnapshotObjective("Snapshot whose restore fails");
                broken.ParentObjectiveId = "obj_absentparent";
                await SeedSnapshotAsync(testDb, broken).ConfigureAwait(false);
                Objective healthy = NewSnapshotObjective("Snapshot that restores");
                await SeedSnapshotAsync(testDb, healthy).ConfigureAwait(false);

                AuthContext auth = AuthContext.Authenticated(Armada.Core.Constants.DefaultTenantId, Armada.Core.Constants.DefaultUserId, true, true, "UnitTest");
                EnumerationResult<Objective> page = await new ObjectiveService(testDb.Driver).EnumerateAsync(auth, new ObjectiveQuery { PageNumber = 1, PageSize = 10 }).ConfigureAwait(false);

                AssertTrue(page.Objects.Any(item => item.Id == healthy.Id), "the restorable objective is restored and listed");
                AssertNull(await testDb.Driver.Objectives.ReadAsync(broken.Id).ConfigureAwait(false), "the failing objective is not written");
                List<ArmadaEvent> events = await testDb.Driver.Events.EnumerateByEntityAsync("objective", broken.Id, 100).ConfigureAwait(false);
                ArmadaEvent? skipped = events.FirstOrDefault(evt => evt.EventType == ObjectiveService.SnapshotRestoreSkippedEventType);
                AssertNotNull(skipped, "the skipped objective is recorded as a named event");
                AssertFalse(String.IsNullOrWhiteSpace(skipped!.Message), "the event states the reason");
            }).ConfigureAwait(false);

            await RunTest("Objective writes refuse a suggested pipeline that is inactive", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                AuthContext auth = AuthContext.Authenticated(Armada.Core.Constants.DefaultTenantId, Armada.Core.Constants.DefaultUserId, false, true, "UnitTest");
                Pipeline retired = await testDb.Driver.Pipelines.CreateAsync(new Pipeline("RetiredExample") { Active = false }).ConfigureAwait(false);
                Pipeline active = await testDb.Driver.Pipelines.CreateAsync(new Pipeline("ActiveExample")).ConfigureAwait(false);

                RecordWriteResult<Objective> createById = await objectives.CreateRecordAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "Retired pipeline by id",
                    SuggestedPipelineId = retired.Id
                }).ConfigureAwait(false);
                AssertFalse(createById.Succeeded, "a create naming an inactive pipeline id is refused");
                AssertContains("inactive", createById.Message ?? String.Empty);

                RecordWriteResult<Objective> createByName = await objectives.CreateRecordAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "Retired pipeline by name",
                    SuggestedPipelineId = "RetiredExample"
                }).ConfigureAwait(false);
                AssertFalse(createByName.Succeeded, "a create naming an inactive pipeline by name is refused");

                Objective created = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "Active pipeline",
                    SuggestedPipelineId = active.Id
                }).ConfigureAwait(false);
                RecordWriteResult<Objective> update = await objectives.UpdateRecordAsync(auth, created.Id, new ObjectiveUpsertRequest
                {
                    SuggestedPipelineId = retired.Id
                }).ConfigureAwait(false);
                AssertFalse(update.Succeeded, "an update pointing at an inactive pipeline is refused");
                Objective? reread = await objectives.ReadAsync(auth, created.Id).ConfigureAwait(false);
                AssertEqual(active.Id, reread!.SuggestedPipelineId, "a refused update leaves the suggestion unchanged");

                RecordWriteResult<Objective> clear = await objectives.UpdateRecordAsync(auth, created.Id, new ObjectiveUpsertRequest
                {
                    SuggestedPipelineId = String.Empty
                }).ConfigureAwait(false);
                AssertTrue(clear.Succeeded, "clearing the suggestion is never refused");
            }).ConfigureAwait(false);

            await RunTest("MCP update_backlog_item returns structured errors and accepts backlogItemId alias", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                Dictionary<string, Func<JsonElement?, Task<object>>> handlers = new Dictionary<string, Func<JsonElement?, Task<object>>>();
                McpObjectiveTools.Register(
                    (name, _, _, handler) => handlers[name] = McpTestCaller.Wrap(handler),
                    testDb.Driver,
                    objectives);

                AuthContext auth = AuthContext.Authenticated(Armada.Core.Constants.DefaultTenantId, Armada.Core.Constants.DefaultUserId, false, true, "UnitTest");
                Objective objective = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "MCP backlog update",
                    Status = ObjectiveStatusEnum.Draft
                }).ConfigureAwait(false);

                using JsonDocument aliasDoc = JsonDocument.Parse("{\"backlogItemId\":\"" + objective.Id + "\",\"status\":\"Completed\",\"refinementSummary\":\"done\",\"preparation\":{\"target\":{\"vesselId\":\"vsl_mcp\",\"ref\":\"main\",\"resolvedCommit\":\"abc123\"},\"claims\":[{\"id\":\"opc_mcp_update\",\"kind\":\"DispatchEntryPoint\",\"text\":\"Use the dispatch entry point\",\"dependsOn\":\"Target\",\"state\":\"Verified\"}]}}");
                object aliasResult = await handlers["update_backlog_item"](aliasDoc.RootElement).ConfigureAwait(false);
                Objective updated = (Objective)aliasResult;
                AssertEqual(ObjectiveStatusEnum.Completed, updated.Status);
                AssertEqual("done", updated.RefinementSummary);
                AssertEqual("abc123", updated.Preparation.Target?.ResolvedCommit);
                AssertEqual("opc_mcp_update", updated.Preparation.Claims[0].Id);

                using JsonDocument missingDoc = JsonDocument.Parse("{\"backlogItemId\":\"obj_missing\",\"status\":\"Completed\"}");
                object missingResult = await handlers["update_backlog_item"](missingDoc.RootElement).ConfigureAwait(false);
                string missingJson = JsonSerializer.Serialize(missingResult);
                AssertContains("backlog_update_failed", missingJson);
                AssertContains("Objective not found", missingJson);

                using JsonDocument noIdDoc = JsonDocument.Parse("{\"status\":\"Completed\"}");
                object noIdResult = await handlers["update_backlog_item"](noIdDoc.RootElement).ConfigureAwait(false);
                AssertContains("backlog_item_id_required", JsonSerializer.Serialize(noIdResult));
            }).ConfigureAwait(false);

            await RunTest("MCP objective tools expose explicit stage-skip confirmation", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                    Dictionary<string, object> schemas = new Dictionary<string, object>();
                    McpObjectiveTools.Register(
                        (name, _, schema, _) => schemas[name] = schema,
                        testDb.Driver,
                        objectives);

                    foreach (string toolName in new[] { "create_objective", "create_backlog_item", "update_objective", "update_backlog_item" })
                    {
                        ToolInputSchema schema = JsonSerializer.Deserialize<ToolInputSchema>(JsonSerializer.Serialize(schemas[toolName]),
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                            ?? throw new InvalidOperationException("Could not read the schema for " + toolName + ".");
                        AssertTrue(schema.Properties.ContainsKey("confirmStageSkip"), toolName + " exposes explicit operator confirmation");
                    }
                }
            }).ConfigureAwait(false);

            await RunTest("MCP objective confirmation replaces forged confirmer metadata", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                    Dictionary<string, Func<JsonElement?, Task<object>>> handlers = new Dictionary<string, Func<JsonElement?, Task<object>>>();
                    McpObjectiveTools.Register(
                        (name, _, _, handler) => handlers[name] = McpTestCaller.Wrap(handler),
                        testDb.Driver,
                        objectives);

                    AuthContext auth = McpTestCaller.Operator;
                    AuthContext tenantOwner = AuthContext.Authenticated(
                        Armada.Core.Constants.DefaultTenantId, Armada.Core.Constants.DefaultUserId, false, true, "UnitTest");
                    Objective legacy = await objectives.CreateAsync(tenantOwner, new ObjectiveUpsertRequest
                    {
                        Title = "Legacy stored skip",
                        Preparation = new ObjectivePreparation
                        {
                            StageSkip = new StageSkipRequest
                            {
                                Stages = new List<string> { "TestEngineer" },
                                Reason = "No test stage is required.",
                                ConfirmedBy = "legacy-operator",
                                ConfirmedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                                OperatorConfirmationId = "forged-create-proof"
                            }
                        }
                    }).ConfigureAwait(false);
                    AssertTrue(legacy.Preparation.StageSkip?.ConfirmedBy == null
                        && legacy.Preparation.StageSkip?.ConfirmedUtc == null
                        && legacy.Preparation.StageSkip?.OperatorConfirmationId == null,
                        "create clears forged confirmation metadata from a new preparation");
                    AssertFalse(StageSkipRequest.HasTrustedConfirmation(legacy.Preparation.StageSkip),
                        "create does not trust a caller-supplied confirmation proof");

                    DateTime startedUtc = DateTime.UtcNow;
                    Objective confirmed = (Objective)await InvokeObjectiveHandlerAsync(handlers, "update_objective",
                        "{\"objectiveId\":\"" + legacy.Id + "\",\"confirmStageSkip\":true," +
                        "\"preparation\":{\"stageSkip\":{\"stages\":[\"TestEngineer\"]," +
                        "\"reason\":\"No test stage is required.\",\"confirmedBy\":\"forged-operator\"," +
                        "\"confirmedUtc\":\"2001-01-01T00:00:00Z\",\"operatorConfirmationId\":\"forged-proof\"}}}").ConfigureAwait(false);
                    DateTime finishedUtc = DateTime.UtcNow;

                    AssertEqual(McpTestCaller.Operator.UserId, confirmed.Preparation.StageSkip?.ConfirmedBy,
                        "the service stamps the authenticated operator instead of accepting request text");
                    DateTime? confirmedUtc = confirmed.Preparation.StageSkip?.ConfirmedUtc;
                    AssertTrue(confirmedUtc.HasValue, "the service records a confirmation timestamp");
                    AssertTrue(confirmedUtc.GetValueOrDefault() >= startedUtc && confirmedUtc.GetValueOrDefault() <= finishedUtc,
                        "the service stamps its own confirmation time");
                    string? confirmationId = confirmed.Preparation.StageSkip?.OperatorConfirmationId;
                    AssertTrue(!String.IsNullOrWhiteSpace(confirmationId), "the service issues a confirmation identifier");
                    AssertTrue(!String.Equals("forged-proof", confirmationId, StringComparison.Ordinal),
                        "the service issues a server-owned proof");
                    AssertTrue(StageSkipRequest.HasTrustedConfirmation(confirmed.Preparation.StageSkip),
                        "the persisted skip has the complete trusted confirmation");

                    Objective preserved = (Objective)await InvokeObjectiveHandlerAsync(handlers, "update_objective",
                        "{\"objectiveId\":\"" + legacy.Id + "\",\"preparation\":{\"stageSkip\":{" +
                        "\"stages\":[\"TestEngineer\"],\"reason\":\"No test stage is required.\"," +
                        "\"confirmedBy\":\"forged-again\",\"confirmedUtc\":\"2001-01-01T00:00:00Z\"," +
                        "\"operatorConfirmationId\":\"forged-again\"}}}").ConfigureAwait(false);
                    AssertEqual(confirmationId, preserved.Preparation.StageSkip?.OperatorConfirmationId,
                        "an unchanged full-preparation replacement preserves the persisted proof");
                    AssertEqual(McpTestCaller.Operator.UserId, preserved.Preparation.StageSkip?.ConfirmedBy,
                        "an unchanged full-preparation replacement ignores forged confirmer text");
                    AssertEqual(confirmedUtc, preserved.Preparation.StageSkip?.ConfirmedUtc,
                        "an unchanged full-preparation replacement ignores forged timestamp text");

                    DateTime reconfirmStartedUtc = DateTime.UtcNow;
                    Objective reconfirmed = (Objective)await InvokeObjectiveHandlerAsync(handlers, "update_objective",
                        "{\"objectiveId\":\"" + legacy.Id + "\",\"confirmStageSkip\":true}").ConfigureAwait(false);
                    DateTime reconfirmFinishedUtc = DateTime.UtcNow;
                    AssertTrue(!String.Equals(confirmationId, reconfirmed.Preparation.StageSkip?.OperatorConfirmationId, StringComparison.Ordinal),
                        "explicit reconfirmation issues a fresh proof for the same stage list");
                    DateTime? reconfirmedUtc = reconfirmed.Preparation.StageSkip?.ConfirmedUtc;
                    AssertTrue(reconfirmedUtc.HasValue
                        && reconfirmedUtc.GetValueOrDefault() >= reconfirmStartedUtc
                        && reconfirmedUtc.GetValueOrDefault() <= reconfirmFinishedUtc,
                        "explicit reconfirmation records a fresh server timestamp");

                    Objective reasonChanged = (Objective)await InvokeObjectiveHandlerAsync(handlers, "update_objective",
                        "{\"objectiveId\":\"" + legacy.Id + "\",\"preparation\":{\"stageSkip\":{" +
                        "\"stages\":[\"TestEngineer\"],\"reason\":\"The revised reason needs review.\"," +
                        "\"confirmedBy\":\"forged-reason-editor\",\"confirmedUtc\":\"2001-01-01T00:00:00Z\"," +
                        "\"operatorConfirmationId\":\"forged-reason-proof\"}}}").ConfigureAwait(false);
                    AssertTrue(reasonChanged.Preparation.StageSkip?.ConfirmedBy == null
                        && reasonChanged.Preparation.StageSkip?.ConfirmedUtc == null
                        && reasonChanged.Preparation.StageSkip?.OperatorConfirmationId == null,
                        "changing the skip reason clears old proof and ignores forged replacement metadata");
                    AssertFalse(StageSkipRequest.HasTrustedConfirmation(reasonChanged.Preparation.StageSkip),
                        "a changed reason requires a new explicit confirmation");

                    Objective reasonReconfirmed = (Objective)await InvokeObjectiveHandlerAsync(handlers, "update_objective",
                        "{\"objectiveId\":\"" + legacy.Id + "\",\"confirmStageSkip\":true}").ConfigureAwait(false);
                    AssertTrue(StageSkipRequest.HasTrustedConfirmation(reasonReconfirmed.Preparation.StageSkip),
                        "the operator can confirm the changed reason after review");

                    Objective stagesChanged = (Objective)await InvokeObjectiveHandlerAsync(handlers, "update_objective",
                        "{\"objectiveId\":\"" + legacy.Id + "\",\"preparation\":{\"stageSkip\":{" +
                        "\"stages\":[\"Worker\"],\"reason\":\"The revised reason needs review.\"," +
                        "\"confirmedBy\":\"forged-stage-editor\",\"confirmedUtc\":\"2001-01-01T00:00:00Z\"," +
                        "\"operatorConfirmationId\":\"forged-stage-proof\"}}}").ConfigureAwait(false);
                    AssertTrue(stagesChanged.Preparation.StageSkip?.ConfirmedBy == null
                        && stagesChanged.Preparation.StageSkip?.ConfirmedUtc == null
                        && stagesChanged.Preparation.StageSkip?.OperatorConfirmationId == null,
                        "changing skipped stages clears old proof and ignores forged replacement metadata");
                    AssertFalse(StageSkipRequest.HasTrustedConfirmation(stagesChanged.Preparation.StageSkip),
                        "a changed stage set requires a new explicit confirmation");

                    Objective withoutSkip = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "No stored skip"
                    }).ConfigureAwait(false);
                    object noSkipResult = await InvokeObjectiveHandlerAsync(handlers, "update_objective",
                        "{\"objectiveId\":\"" + withoutSkip.Id + "\",\"confirmStageSkip\":true}").ConfigureAwait(false);
                    AssertContains("confirmStageSkip requires a stageSkip", JsonSerializer.Serialize(noSkipResult),
                        "an empty confirmation action is refused");

                    AssertTrue(Armada.Server.Mcp.McpToolAccessPolicy.IsAllowed(McpTestCaller.Operator, "update_objective"),
                        "the existing operator MCP path can confirm a stage skip");
                    AuthContext mission = AuthContext.Authenticated(
                        Armada.Core.Constants.DefaultTenantId, Armada.Core.Constants.DefaultUserId, false, false, "Bearer");
                    mission.MissionId = "msn_scope";
                    AssertFalse(Armada.Server.Mcp.McpToolAccessPolicy.IsAllowed(mission, "update_objective"),
                        "a mission caller cannot invoke objective writes to confirm a stage skip");
                    RecordWriteResult<Objective> missionConfirmation = await objectives.UpdateRecordAsync(
                        mission,
                        legacy.Id,
                        new ObjectiveUpsertRequest { ConfirmStageSkip = true }).ConfigureAwait(false);
                    AssertFalse(missionConfirmation.Succeeded,
                        "the shared ObjectiveService also refuses a mission-context confirmation");
                }
            }).ConfigureAwait(false);

            await RunTest("A write that drops a stage-skip confirmation says so, and writing back the confirmed skip restores it", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                    AuthContext operatorAuth = AuthContext.Authenticated(
                        Armada.Core.Constants.DefaultTenantId, Armada.Core.Constants.DefaultUserId, false, true, "UnitTest");
                    const string confirmedReason = "The standing ruling skips the Recorder.";
                    Objective created = await objectives.CreateAsync(operatorAuth, new ObjectiveUpsertRequest
                    {
                        Title = "Stage skip edit",
                        ConfirmStageSkip = true,
                        Preparation = new ObjectivePreparation
                        {
                            StageSkip = new StageSkipRequest { Stages = new List<string> { "Recorder" }, Reason = confirmedReason }
                        }
                    }).ConfigureAwait(false);
                    string? confirmationId = created.Preparation.StageSkip?.OperatorConfirmationId;
                    AssertTrue(StageSkipRequest.HasTrustedConfirmation(created.Preparation.StageSkip), "the create confirms the skip");

                    Objective reasonEdited = await objectives.UpdateAsync(operatorAuth, created.Id, new ObjectiveUpsertRequest
                    {
                        Preparation = new ObjectivePreparation
                        {
                            StageSkip = new StageSkipRequest { Stages = new List<string> { "Recorder" }, Reason = "An edited reason." }
                        }
                    }).ConfigureAwait(false);
                    AssertFalse(StageSkipRequest.HasTrustedConfirmation(reasonEdited.Preparation.StageSkip),
                        "a changed reason is not confirmed");
                    string editedJson = JsonSerializer.Serialize(reasonEdited.Preparation.StageSkip);
                    AssertContains("was dropped because a write changed the reason", editedJson,
                        "the write that drops the confirmation says so on the returned skip");
                    AssertContains("confirmStageSkip=true", editedJson, "the notice names how to confirm again");

                    Objective restored = await objectives.UpdateAsync(operatorAuth, created.Id, new ObjectiveUpsertRequest
                    {
                        Preparation = new ObjectivePreparation
                        {
                            StageSkip = new StageSkipRequest { Stages = new List<string> { "Recorder" }, Reason = confirmedReason }
                        }
                    }).ConfigureAwait(false);
                    AssertTrue(StageSkipRequest.HasTrustedConfirmation(restored.Preparation.StageSkip),
                        "writing back the confirmed stages and reason restores the confirmation");
                    AssertEqual(confirmationId, restored.Preparation.StageSkip?.OperatorConfirmationId,
                        "the restored confirmation is the one the operator gave, not a new one");
                    AssertFalse(JsonSerializer.Serialize(restored.Preparation.StageSkip).Contains("was dropped", StringComparison.Ordinal),
                        "a restored confirmation carries no dropped notice");

                    Objective forged = await objectives.UpdateAsync(operatorAuth, created.Id, new ObjectiveUpsertRequest
                    {
                        Preparation = new ObjectivePreparation
                        {
                            StageSkip = new StageSkipRequest
                            {
                                Stages = new List<string> { "TestEngineer" },
                                Reason = "Forged restore.",
                                DroppedConfirmation = new StageSkipRequest
                                {
                                    Stages = new List<string> { "TestEngineer" },
                                    Reason = "Forged restore.",
                                    ConfirmedBy = "forged",
                                    ConfirmedUtc = DateTime.UtcNow,
                                    OperatorConfirmationId = "forged-proof"
                                }
                            }
                        }
                    }).ConfigureAwait(false);
                    AssertFalse(StageSkipRequest.HasTrustedConfirmation(forged.Preparation.StageSkip),
                        "a caller-supplied dropped confirmation cannot confirm a skip");
                    AssertEqual(confirmationId, forged.Preparation.StageSkip?.DroppedConfirmation?.OperatorConfirmationId,
                        "the kept copy is the server's own last confirmation");
                }
            }).ConfigureAwait(false);

            await RunTest("Write tools resolve an abbreviated record id to the full id and store the full id", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                LoggingModule logging = new LoggingModule();
                logging.Settings.EnableConsole = false;
                // The registrar is the production wiring, so every handler runs behind the MCP argument seam.
                Dictionary<string, Func<JsonElement?, Task<object>>> handlers = new Dictionary<string, Func<JsonElement?, Task<object>>>();
                Armada.Server.Mcp.McpToolRegistrar.RegisterAll(
                    (name, _, _, handler) => handlers[name] = McpTestCaller.Wrap(handler),
                    testDb.Driver,
                    RecordingAdmiral.Create().Service,
                    objectiveService: objectives,
                    incidentService: new IncidentService(testDb.Driver));
                AuthContext auth = McpTestCaller.Operator;
                string tenant = Armada.Core.Constants.DefaultTenantId;
                string user = Armada.Core.Constants.DefaultUserId;

                // Every linked record gets its own creation-time part, so each abbreviation names one record.
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Objective parent = await testDb.Driver.Objectives.CreateAsync(new Objective { Id = TestRecordIds.At("obj", now, "parentRecord"), Title = "parent", TenantId = tenant, UserId = user }).ConfigureAwait(false);
                Objective blocker = await testDb.Driver.Objectives.CreateAsync(new Objective { Id = TestRecordIds.At("obj", now + 1, "blockerRecord"), Title = "blocker", TenantId = tenant, UserId = user }).ConfigureAwait(false);
                Objective target = await testDb.Driver.Objectives.CreateAsync(new Objective { Id = TestRecordIds.At("obj", now + 2, "updateTarget"), Title = "update target", TenantId = tenant, UserId = user }).ConfigureAwait(false);
                Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("linked voyage") { Id = TestRecordIds.At("vyg", now, "linkedVoyage"), TenantId = tenant, UserId = user }).ConfigureAwait(false);
                Mission mission = await testDb.Driver.Missions.CreateAsync(new Mission("linked mission") { Id = TestRecordIds.At("msn", now, "linkedMission"), TenantId = tenant, UserId = user }).ConfigureAwait(false);
                CheckRun check = await testDb.Driver.CheckRuns.CreateAsync(new CheckRun
                {
                    TenantId = tenant,
                    UserId = user,
                    Type = CheckRunTypeEnum.UnitTest,
                    Status = CheckRunStatusEnum.Passed
                }).ConfigureAwait(false);
                Incident incident = await new IncidentService(testDb.Driver).CreateAsync(auth, new IncidentUpsertRequest
                {
                    Title = "linked incident",
                    Status = IncidentStatusEnum.Open,
                    Severity = IncidentSeverityEnum.Low
                }).ConfigureAwait(false);
                // Two visible objectives created in the same millisecond share one abbreviation.
                await testDb.Driver.Objectives.CreateAsync(new Objective { Id = TestRecordIds.At("obj", now + 3, "firstTwin"), Title = "twin a", TenantId = tenant, UserId = user }).ConfigureAwait(false);
                await testDb.Driver.Objectives.CreateAsync(new Objective { Id = TestRecordIds.At("obj", now + 3, "secondTwin"), Title = "twin b", TenantId = tenant, UserId = user }).ConfigureAwait(false);
                string twins = TestRecordIds.At("obj", now + 3, "x").Substring(0, 12);
                string absent = TestRecordIds.At("msn", now + 9, "x").Substring(0, 12);

                List<AbbreviatedLinkCase> objectiveCases = new List<AbbreviatedLinkCase>
                {
                    new AbbreviatedLinkCase("parentObjectiveId", false, parent.Id, record => ((Objective)record).ParentObjectiveId),
                    new AbbreviatedLinkCase("blockedByObjectiveIds", true, blocker.Id, record => ((Objective)record).BlockedByObjectiveIds.SingleOrDefault()),
                    new AbbreviatedLinkCase("voyageIds", true, voyage.Id, record => ((Objective)record).VoyageIds.SingleOrDefault()),
                    new AbbreviatedLinkCase("missionIds", true, mission.Id, record => ((Objective)record).MissionIds.SingleOrDefault()),
                    new AbbreviatedLinkCase("checkRunIds", true, check.Id, record => ((Objective)record).CheckRunIds.SingleOrDefault()),
                    new AbbreviatedLinkCase("incidentIds", true, incident.Id, record => ((Objective)record).IncidentIds.SingleOrDefault())
                };
                foreach (AbbreviatedLinkCase linkCase in objectiveCases)
                {
                    string shortId = TestRecordIds.Abbreviate(linkCase.FullId);
                    object created = await handlers["create_objective"](linkCase.Args(shortId, "title", "created with " + linkCase.Field)).ConfigureAwait(false);
                    AssertTrue(created is Objective, "create_objective resolves " + linkCase.Field + "; actual result: " + JsonSerializer.Serialize(created));
                    Objective stored = (await testDb.Driver.Objectives.ReadAsync(((Objective)created).Id).ConfigureAwait(false))!;
                    AssertEqual(linkCase.FullId, linkCase.Stored(stored), "create_objective stores the full " + linkCase.Field);

                    object updated = await handlers["update_objective"](linkCase.Args(shortId, "objectiveId", TestRecordIds.Abbreviate(target.Id))).ConfigureAwait(false);
                    AssertTrue(updated is Objective, "update_objective resolves its target and " + linkCase.Field + "; actual result: " + JsonSerializer.Serialize(updated));
                    Objective storedTarget = (await testDb.Driver.Objectives.ReadAsync(target.Id).ConfigureAwait(false))!;
                    AssertEqual(linkCase.FullId, linkCase.Stored(storedTarget), "update_objective stores the full " + linkCase.Field);
                }

                string ambiguous = JsonSerializer.Serialize(await handlers["create_objective"](new AbbreviatedLinkCase("parentObjectiveId", false, "", _ => null).Args(twins, "title", "ambiguous parent")).ConfigureAwait(false));
                AssertContains("ambiguous_id", ambiguous, "two visible matches refuse the write by name");
                string missing = JsonSerializer.Serialize(await handlers["create_objective"](new AbbreviatedLinkCase("missionIds", true, "", _ => null).Args(absent, "title", "absent mission")).ConfigureAwait(false));
                AssertContains("\"Reason\":\"not_found\"", missing, "an abbreviation with no visible match reads as absent");

                // The objective service resolves for its other callers (REST) against the same scoped read.
                RecordWriteResult<Objective> direct = await objectives.CreateRecordAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "created through the service",
                    ParentObjectiveId = TestRecordIds.Abbreviate(parent.Id),
                    MissionIds = new List<string> { TestRecordIds.Abbreviate(mission.Id) }
                }).ConfigureAwait(false);
                AssertTrue(direct.Succeeded, "the service resolves abbreviated links: " + direct.Message);
                Objective directStored = (await testDb.Driver.Objectives.ReadAsync(direct.Record!.Id).ConfigureAwait(false))!;
                AssertEqual(parent.Id, directStored.ParentObjectiveId, "the service stores the full parent id");
                AssertEqual(mission.Id, directStored.MissionIds.SingleOrDefault(), "the service stores the full mission id");
                RecordWriteResult<Objective> directMissing = await objectives.CreateRecordAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "absent link through the service",
                    MissionIds = new List<string> { absent }
                }).ConfigureAwait(false);
                AssertFalse(directMissing.Succeeded, "the service refuses an abbreviation with no visible match");
                AssertContains("Mission not found or not accessible: " + absent, directMissing.Message ?? String.Empty, "the service names the absent link");

                // The other write tools resolve through the same seam; a delete keeps requiring the full id.
                Mission child = await testDb.Driver.Missions.CreateAsync(new Mission("child mission") { Id = TestRecordIds.At("msn", now + 4, "childMission"), TenantId = tenant, UserId = user }).ConfigureAwait(false);
                Signal signal = await testDb.Driver.Signals.CreateAsync(new Signal(SignalTypeEnum.Nudge, "wake") { Id = TestRecordIds.At("sig", now, "wakeSignal"), TenantId = tenant, UserId = user }).ConfigureAwait(false);
                List<AbbreviatedWriteCase> writeCases = new List<AbbreviatedWriteCase>
                {
                    new AbbreviatedWriteCase("armada_update_mission", "missionId + parentMissionId",
                        JsonSerializer.SerializeToElement(new { missionId = TestRecordIds.Abbreviate(child.Id), parentMissionId = TestRecordIds.Abbreviate(mission.Id) }),
                        async () => (await testDb.Driver.Missions.ReadAsync(child.Id).ConfigureAwait(false))!.ParentMissionId == mission.Id),
                    new AbbreviatedWriteCase("armada_update_mission", "dependsOnMissionId",
                        JsonSerializer.SerializeToElement(new { missionId = child.Id, dependsOnMissionId = TestRecordIds.Abbreviate(mission.Id) }),
                        async () => (await testDb.Driver.Missions.ReadAsync(child.Id).ConfigureAwait(false))!.DependsOnMissionId == mission.Id),
                    new AbbreviatedWriteCase("armada_mark_signal_read", "signalId",
                        JsonSerializer.SerializeToElement(new { signalId = TestRecordIds.Abbreviate(signal.Id) }),
                        async () => (await testDb.Driver.Signals.ReadAsync(signal.Id).ConfigureAwait(false))!.Read),
                    new AbbreviatedWriteCase("armada_close_incident", "incidentId",
                        JsonSerializer.SerializeToElement(new { incidentId = TestRecordIds.Abbreviate(incident.Id), rootCause = "a fixture root cause" }),
                        async () => (await new IncidentService(testDb.Driver).ReadAsync(auth, incident.Id).ConfigureAwait(false))!.Status == IncidentStatusEnum.Closed)
                };
                foreach (AbbreviatedWriteCase writeCase in writeCases)
                {
                    object result = await handlers[writeCase.Tool](writeCase.Args).ConfigureAwait(false);
                    AssertTrue(await writeCase.Stored().ConfigureAwait(false),
                        writeCase.Tool + " resolves and stores the full " + writeCase.Field + "; actual result: " + JsonSerializer.Serialize(result));
                }

                string deleteRefusal = JsonSerializer.Serialize(await handlers["armada_delete_incident"](JsonSerializer.SerializeToElement(new { incidentId = TestRecordIds.Abbreviate(incident.Id) })).ConfigureAwait(false));
                AssertContains(Armada.Server.Mcp.McpAbbreviatedIdArguments.FullIdRequiredCode, deleteRefusal, "a delete refuses an abbreviated id");
                AssertContains("Use the full id", deleteRefusal, "the refusal tells the caller to pass the full id");
                AssertNotNull(await new IncidentService(testDb.Driver).ReadAsync(auth, incident.Id).ConfigureAwait(false), "the refused delete removes nothing");
            }).ConfigureAwait(false);

            await RunTest("MCP create_backlog_item creates records and returns structured enum errors", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                Dictionary<string, Func<JsonElement?, Task<object>>> handlers = new Dictionary<string, Func<JsonElement?, Task<object>>>();
                Dictionary<string, object> schemas = new Dictionary<string, object>();
                McpObjectiveTools.Register(
                    (name, _, schema, handler) =>
                    {
                        handlers[name] = McpTestCaller.Wrap(handler);
                        schemas[name] = schema;
                    },
                    testDb.Driver,
                    objectives);

                foreach (string toolName in new[] { "create_objective", "create_backlog_item", "update_objective", "update_backlog_item" })
                {
                    string objectiveSchema = JsonSerializer.Serialize(schemas[toolName]);
                    AssertContains("suggestedPlaybooks", objectiveSchema);
                    AssertContains("playbookId", objectiveSchema);
                    AssertContains("deliveryMode", objectiveSchema);
                }

                string createSchema = JsonSerializer.Serialize(schemas["create_backlog_item"]);
                AssertContains("requiredForDispatch", createSchema);
                AssertContains("requiredClaimKinds", createSchema);
                AssertContains("requiredSiblingInputs", createSchema);
                AssertContains("requiredArtifactPaths", createSchema);
                foreach (string toolName in new[] { "create_objective", "create_backlog_item", "update_objective", "update_backlog_item" })
                {
                    ToolInputSchema schema = JsonSerializer.Deserialize<ToolInputSchema>(JsonSerializer.Serialize(schemas[toolName]),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                        ?? throw new InvalidOperationException("Could not read the schema for " + toolName + ".");
                    AssertTrue(schema.Properties.ContainsKey("preparation"), toolName + " exposes preparation");
                    foreach (string member in new[]
                    {
                        "requiredForDispatch", "requiredClaimKinds", "requiredSiblingInputs", "executionRequirements",
                        "source", "target", "claims", "preflight", "stageSkip"
                    })
                    {
                        AssertTrue(schema.Properties["preparation"].Properties.ContainsKey(member),
                            toolName + " exposes preparation member " + member);
                    }
                }

                using JsonDocument validDoc = JsonDocument.Parse("{\"title\":\"MCP backlog create\",\"kind\":\"Bug\",\"priority\":\"P0\",\"status\":\"Scoped\",\"suggestedPlaybooks\":[{\"playbookId\":\"pbk_mcp\",\"deliveryMode\":\"InstructionWithReference\"}],\"preparation\":{\"requiredForDispatch\":true,\"requiredClaimKinds\":[\"SourcePath\"],\"requiredSiblingInputs\":[{\"vesselRef\":\"ReferenceSource\",\"relativePath\":\"../ReferenceSource\",\"requiredArtifactPaths\":[]}],\"source\":{\"vesselId\":\"vsl_source\",\"ref\":\"main\",\"resolvedCommit\":\"def456\"},\"claims\":[{\"id\":\"opc_mcp_create\",\"kind\":\"SourcePath\",\"text\":\"Read src/Entry.cs\",\"dependsOn\":\"Source\",\"state\":\"Verified\"}]}}");
                object validResult = await handlers["create_backlog_item"](validDoc.RootElement).ConfigureAwait(false);
                Objective created = (Objective)validResult;
                AssertStartsWith("obj_", created.Id);
                AssertEqual(ObjectiveKindEnum.Bug, created.Kind);
                AssertEqual(ObjectivePriorityEnum.P0, created.Priority);
                AssertEqual("def456", created.Preparation.Source?.ResolvedCommit);
                AssertEqual("opc_mcp_create", created.Preparation.Claims[0].Id);
                AssertTrue(created.Preparation.RequiredForDispatch);
                AssertEqual(ObjectivePreparationClaimKindEnum.SourcePath, created.Preparation.RequiredClaimKinds[0]);
                AssertEqual("ReferenceSource", created.Preparation.RequiredSiblingInputs[0].VesselRef);
                AssertEqual("pbk_mcp", created.SuggestedPlaybooks[0].PlaybookId);
                AssertEqual(PlaybookDeliveryModeEnum.InstructionWithReference, created.SuggestedPlaybooks[0].DeliveryMode);

                Objective prepared = await objectives.CreateAsync(
                    AuthContext.Authenticated(Armada.Core.Constants.DefaultTenantId, Armada.Core.Constants.DefaultUserId, false, true, "UnitTest"),
                    new ObjectiveUpsertRequest
                    {
                        Title = "MCP preparation replacement",
                        ConfirmStageSkip = true,
                        Preparation = new ObjectivePreparation
                        {
                            RequiredForDispatch = true,
                            RequiredClaimKinds = new List<ObjectivePreparationClaimKindEnum> { ObjectivePreparationClaimKindEnum.SourcePath },
                            ExecutionRequirements = new ObjectiveExecutionRequirements
                            {
                                OperatingSystem = "Linux",
                                Executables = new List<string> { "git" }
                            },
                            Preflight = new ObjectivePreflight
                            {
                                Questions = new List<ObjectivePreflightAnswer>
                                {
                                    new ObjectivePreflightAnswer
                                    {
                                        Number = 1,
                                        Answer = ObjectivePreflightAnswerEnum.Yes,
                                        Note = "Checked the target repository.",
                                        AnsweredUtc = new DateTime(2026, 10, 10, 12, 0, 0, DateTimeKind.Utc),
                                        AnsweredBy = "operator"
                                    }
                                }
                            },
                            StageSkip = new StageSkipRequest
                            {
                                Stages = new List<string> { "TestEngineer" },
                                Reason = "No test stage is required for this objective.",
                                ConfirmedBy = "operator",
                                ConfirmedUtc = new DateTime(2026, 10, 10, 12, 1, 0, DateTimeKind.Utc)
                            }
                        }
                    }).ConfigureAwait(false);

                using (JsonDocument updateDoc = JsonDocument.Parse(
                    "{\"objectiveId\":\"" + prepared.Id + "\",\"preparation\":{" +
                    "\"requiredForDispatch\":true," +
                    "\"requiredClaimKinds\":[\"SourcePath\"]," +
                    "\"executionRequirements\":{\"operatingSystem\":\"Linux\",\"executables\":[\"git\"]}," +
                    "\"preflight\":{\"questions\":[{\"number\":1,\"answer\":\"Yes\",\"note\":\"Checked the target repository.\",\"answeredUtc\":\"2026-10-10T12:00:00Z\",\"answeredBy\":\"operator\"}]}," +
                    "\"stageSkip\":{\"stages\":[\"TestEngineer\"],\"reason\":\"No test stage is required for this objective.\",\"confirmedBy\":\"operator\",\"confirmedUtc\":\"2026-10-10T12:01:00Z\"}}}"))
                {
                    Objective roundTrip = (Objective)await handlers["update_objective"](updateDoc.RootElement).ConfigureAwait(false);
                    AssertTrue(roundTrip.Preparation.RequiredForDispatch);
                    AssertEqual(ObjectivePreparationClaimKindEnum.SourcePath, roundTrip.Preparation.RequiredClaimKinds[0]);
                    AssertEqual("Linux", roundTrip.Preparation.ExecutionRequirements?.OperatingSystem);
                    AssertEqual(1, roundTrip.Preparation.Preflight.Questions.Count);
                    AssertEqual(ObjectivePreflightAnswerEnum.Yes, roundTrip.Preparation.Preflight.Questions[0].Answer);
                    AssertEqual("Checked the target repository.", roundTrip.Preparation.Preflight.Questions[0].Note);
                    AssertEqual(new DateTime(2026, 10, 10, 12, 0, 0, DateTimeKind.Utc), roundTrip.Preparation.Preflight.Questions[0].AnsweredUtc);
                    AssertEqual("operator", roundTrip.Preparation.Preflight.Questions[0].AnsweredBy);
                    AssertEqual("TestEngineer", roundTrip.Preparation.StageSkip?.Stages[0]);
                    AssertEqual("No test stage is required for this objective.", roundTrip.Preparation.StageSkip?.Reason);
                    AssertEqual(Armada.Core.Constants.DefaultUserId, roundTrip.Preparation.StageSkip?.ConfirmedBy);
                    AssertEqual(prepared.Preparation.StageSkip?.ConfirmedUtc, roundTrip.Preparation.StageSkip?.ConfirmedUtc);
                    AssertEqual(prepared.Preparation.StageSkip?.OperatorConfirmationId, roundTrip.Preparation.StageSkip?.OperatorConfirmationId);
                }

                using (JsonDocument omittedPreparationDoc = JsonDocument.Parse("{\"objectiveId\":\"" + prepared.Id + "\",\"title\":\"Keep nested preparation\"}"))
                {
                    Objective preserved = (Objective)await handlers["update_objective"](omittedPreparationDoc.RootElement).ConfigureAwait(false);
                    AssertTrue(preserved.Preparation.RequiredForDispatch, "Omitting top-level preparation preserves the complete existing value.");
                    AssertEqual(ObjectivePreflightAnswerEnum.Yes, preserved.Preparation.Preflight.Questions[0].Answer);
                    AssertEqual(Armada.Core.Constants.DefaultUserId, preserved.Preparation.StageSkip?.ConfirmedBy);
                    AssertEqual(prepared.Preparation.StageSkip?.OperatorConfirmationId, preserved.Preparation.StageSkip?.OperatorConfirmationId);
                }

                using JsonDocument invalidEnumDoc = JsonDocument.Parse("{\"title\":\"Bad backlog create\",\"kind\":\"NotARealKind\"}");
                object invalidEnumResult = await handlers["create_backlog_item"](invalidEnumDoc.RootElement).ConfigureAwait(false);
                string invalidJson = JsonSerializer.Serialize(invalidEnumResult);
                AssertContains("backlog_create_failed", invalidJson);
                AssertContains("ValidEnums", invalidJson);
                AssertContains("Feature", invalidJson);
            }).ConfigureAwait(false);

            await RunTest("MCP preview_objective_dispatch returns the shared persisted-objective preview", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                using LoggingModule logging = new LoggingModule();
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                WorkflowProfileService profiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, profiles, logging);
                ObjectiveDispatchPreviewService previews = new ObjectiveDispatchPreviewService(
                    testDb.Driver,
                    profiles,
                    readiness,
                    new GitService(logging),
                    new ArmadaSettings());
                Dictionary<string, Func<JsonElement?, Task<object>>> handlers = new Dictionary<string, Func<JsonElement?, Task<object>>>();
                McpObjectiveTools.Register(
                    (name, _, _, handler) => handlers[name] = McpTestCaller.Wrap(handler),
                    testDb.Driver,
                    objectives,
                    dispatchPreviewService: previews);

                AuthContext auth = AuthContext.Authenticated(
                    Armada.Core.Constants.DefaultTenantId,
                    Armada.Core.Constants.DefaultUserId,
                    false,
                    true,
                    "UnitTest");
                Objective objective = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "MCP dispatch preview",
                    Description = "Preview this persisted objective without creating fleet state.",
                    RefinementSummary = "Use the shared preview service.",
                    AcceptanceCriteria = new List<string> { "Return all blockers." }
                }).ConfigureAwait(false);

                using JsonDocument previewDoc = JsonDocument.Parse("{\"objectiveId\":\"" + objective.Id + "\"}");
                object previewResult = await handlers["preview_objective_dispatch"](previewDoc.RootElement).ConfigureAwait(false);
                ObjectiveDispatchPreview preview = (ObjectiveDispatchPreview)previewResult;
                AssertEqual(objective.Id, preview.ObjectiveId);
                AssertFalse(preview.IsReady, "an objective with no target vessel must not be ready");
                AssertTrue(preview.Issues.Exists(issue => issue.Code == "target_vessel_count"));

                using JsonDocument compactDoc = JsonDocument.Parse("{\"objectiveId\":\"" + objective.Id + "\",\"compact\":true}");
                object compactResult = await handlers["preview_objective_dispatch"](compactDoc.RootElement).ConfigureAwait(false);
                ObjectiveDispatchPreviewCompact? compact = compactResult as ObjectiveDispatchPreviewCompact;
                AssertNotNull(compact, "compact=true returns the compact shape, got " + compactResult.GetType().Name);
                AssertEqual(objective.Id, compact!.ObjectiveId);
                AssertEqual(preview.IsReady, compact.IsReady, "the compact shape keeps readiness");
                AssertEqual(preview.Issues.Count(issue => issue.Severity == ReadinessSeverityEnum.Error), compact.Errors.Count,
                    "the compact shape holds every Error issue");
                AssertTrue(compact.Errors.All(issue => issue.Severity == ReadinessSeverityEnum.Error), "the compact shape holds no Warning issue");
                AssertEqual(preview.Preflight.Facts.Count(fact => fact.Status == PreflightFactStatusEnum.Fail), compact.FailedFacts.Count,
                    "the compact shape holds every failed fact and no other");

                using JsonDocument missingDoc = JsonDocument.Parse("{\"objectiveId\":\"missing-objective\"}");
                object missingResult = await handlers["preview_objective_dispatch"](missingDoc.RootElement).ConfigureAwait(false);
                string missingJson = JsonSerializer.Serialize(missingResult);
                AssertContains("objective_not_found", missingJson);
                AssertContains("missing-objective", missingJson);
            }).ConfigureAwait(false);

            await RunTest("The compact dispatch preview names the warning codes of a ready preview", () =>
            {
                ObjectiveDispatchPreview preview = new ObjectiveDispatchPreview
                {
                    ObjectiveId = "obj_example",
                    IsReady = true,
                    Issues = new List<ObjectiveDispatchPreviewIssue>
                    {
                        new ObjectiveDispatchPreviewIssue { Code = "gate_inputs_unplanned", Area = "gate", Severity = ReadinessSeverityEnum.Warning, Message = "First input." },
                        new ObjectiveDispatchPreviewIssue { Code = "stage_skip_unconfirmed", Area = "pipeline", Severity = ReadinessSeverityEnum.Warning, Message = "Unconfirmed." },
                        new ObjectiveDispatchPreviewIssue { Code = "gate_inputs_unplanned", Area = "gate", Severity = ReadinessSeverityEnum.Warning, Message = "Second input." },
                        new ObjectiveDispatchPreviewIssue { Code = "context_note", Area = "brief", Severity = ReadinessSeverityEnum.Info, Message = "Information only." }
                    }
                };

                // Serialized, because the MCP tool and the REST route both return this shape as JSON.
                string json = JsonSerializer.Serialize(ObjectiveDispatchPreviewCompact.From(preview));
                AssertContains("\"IsReady\":true", json, "the compact shape keeps readiness");
                AssertContains("\"WarningCount\":3", json, "the compact shape counts every Warning issue");
                AssertContains("\"WarningCodes\":[\"gate_inputs_unplanned\",\"stage_skip_unconfirmed\"]", json,
                    "the compact shape names each warning code once, in preview order, and no Info code");
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("DeleteAsync tombstones an objective so a fresh-instance backfill does not resurrect it", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);

                string tenantId = "ten_objective_tombstone";
                string userId = "usr_objective_tombstone";
                await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);

                AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");
                Objective imported = new Objective
                {
                    Id = "obj_tombstone_core",
                    TenantId = tenantId,
                    UserId = userId,
                    Title = "Tombstone core regression",
                    Status = ObjectiveStatusEnum.Scoped,
                    Kind = ObjectiveKindEnum.Feature,
                    Priority = ObjectivePriorityEnum.P2,
                    Rank = 10,
                    BacklogState = ObjectiveBacklogStateEnum.Inbox,
                    Effort = ObjectiveEffortEnum.M
                };
                await objectives.PersistImportedAsync(auth, imported).ConfigureAwait(false);

                await objectives.DeleteAsync(auth, imported.Id).ConfigureAwait(false);

                // A fresh instance resets _BackfillCompleted so EnumerateAsync re-runs the snapshot backfill.
                ObjectiveService rehydrated = new ObjectiveService(testDb.Driver);
                EnumerationResult<Objective> result = await rehydrated.EnumerateAsync(auth, new ObjectiveQuery
                {
                    PageNumber = 1,
                    PageSize = 25
                }).ConfigureAwait(false);

                foreach (Objective candidate in result.Objects)
                    AssertTrue(!String.Equals(candidate.Id, imported.Id, StringComparison.OrdinalIgnoreCase), "Deleted objective must not reappear after backfill.");

                Objective? read = await rehydrated.ReadAsync(auth, imported.Id).ConfigureAwait(false);
                AssertNull(read);
            }).ConfigureAwait(false);

            await RunTest("DeleteAsync purges null-tenant snapshots that a tenant-admin caller cannot see", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);

                string tenantId = "ten_objective_mismatch";
                string userId = "usr_objective_mismatch";
                await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);

                // Persist under an admin context so WriteSnapshotAsync stamps the snapshot with a null
                // tenant, mirroring an admin/import-time snapshot that a tenant-admin delete cannot see
                // through its tenant-scoped snapshot read. The objective row stays tenant-owned.
                AuthContext adminAuth = AuthContext.Authenticated(tenantId, userId, true, false, "UnitTest");
                Objective imported = new Objective
                {
                    Id = "obj_tombstone_mismatch",
                    TenantId = tenantId,
                    UserId = userId,
                    Title = "Tenant mismatch resurrection",
                    Status = ObjectiveStatusEnum.Scoped,
                    Kind = ObjectiveKindEnum.Feature,
                    Priority = ObjectivePriorityEnum.P2,
                    Rank = 20,
                    BacklogState = ObjectiveBacklogStateEnum.Inbox,
                    Effort = ObjectiveEffortEnum.M
                };
                await objectives.PersistImportedAsync(adminAuth, imported).ConfigureAwait(false);

                // Delete under a tenant-admin context (the MCP armada_delete_objective path).
                AuthContext tenantAdminAuth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");
                await objectives.DeleteAsync(tenantAdminAuth, imported.Id).ConfigureAwait(false);

                ObjectiveService rehydrated = new ObjectiveService(testDb.Driver);
                EnumerationResult<Objective> result = await rehydrated.EnumerateAsync(adminAuth, new ObjectiveQuery
                {
                    PageNumber = 1,
                    PageSize = 25
                }).ConfigureAwait(false);

                foreach (Objective candidate in result.Objects)
                    AssertTrue(!String.Equals(candidate.Id, imported.Id, StringComparison.OrdinalIgnoreCase), "Null-tenant snapshot must not resurrect after a tenant-admin delete.");

                Objective? read = await rehydrated.ReadAsync(adminAuth, imported.Id).ConfigureAwait(false);
                AssertNull(read);
            }).ConfigureAwait(false);

            await RunTest("ReadAsync refuses to rehydrate a tombstoned objective even when a snapshot survives", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);

                string tenantId = "ten_objective_readguard";
                string userId = "usr_objective_readguard";
                await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);

                AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");
                Objective imported = new Objective
                {
                    Id = "obj_tombstone_readguard",
                    TenantId = tenantId,
                    UserId = userId,
                    Title = "Read guard objective",
                    Status = ObjectiveStatusEnum.Scoped,
                    Kind = ObjectiveKindEnum.Feature,
                    Priority = ObjectivePriorityEnum.P2,
                    Rank = 30,
                    BacklogState = ObjectiveBacklogStateEnum.Inbox,
                    Effort = ObjectiveEffortEnum.M
                };
                await objectives.PersistImportedAsync(auth, imported).ConfigureAwait(false);
                await objectives.DeleteAsync(auth, imported.Id).ConfigureAwait(false);

                // Simulate a snapshot that escaped the delete-time purge; the tombstone must still win.
                await testDb.Driver.Events.CreateAsync(new ArmadaEvent
                {
                    TenantId = tenantId,
                    UserId = userId,
                    EventType = "objective.snapshot",
                    EntityType = "objective",
                    EntityId = imported.Id,
                    Message = imported.Title,
                    Payload = JsonSerializer.Serialize(imported),
                    CreatedUtc = DateTime.UtcNow
                }).ConfigureAwait(false);

                Objective? read = await objectives.ReadAsync(auth, imported.Id).ConfigureAwait(false);
                AssertNull(read);
            }).ConfigureAwait(false);

            await RunTest("PersistImportedAsync clears a tombstone so a re-created objective becomes visible again", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);

                string tenantId = "ten_objective_repersist";
                string userId = "usr_objective_repersist";
                await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);

                AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");
                Objective imported = new Objective
                {
                    Id = "obj_tombstone_repersist",
                    TenantId = tenantId,
                    UserId = userId,
                    Title = "Repersist objective",
                    Status = ObjectiveStatusEnum.Scoped,
                    Kind = ObjectiveKindEnum.Feature,
                    Priority = ObjectivePriorityEnum.P2,
                    Rank = 40,
                    BacklogState = ObjectiveBacklogStateEnum.Inbox,
                    Effort = ObjectiveEffortEnum.M
                };
                await objectives.PersistImportedAsync(auth, imported).ConfigureAwait(false);
                await objectives.DeleteAsync(auth, imported.Id).ConfigureAwait(false);

                // A deliberate re-import of the same id must clear the stale tombstone.
                Objective reimported = new Objective
                {
                    Id = imported.Id,
                    TenantId = tenantId,
                    UserId = userId,
                    Title = "Repersist objective revived",
                    Status = ObjectiveStatusEnum.Planned,
                    Kind = ObjectiveKindEnum.Feature,
                    Priority = ObjectivePriorityEnum.P1,
                    Rank = 41,
                    BacklogState = ObjectiveBacklogStateEnum.ReadyForPlanning,
                    Effort = ObjectiveEffortEnum.M
                };
                await objectives.PersistImportedAsync(auth, reimported).ConfigureAwait(false);

                ObjectiveService rehydrated = new ObjectiveService(testDb.Driver);
                Objective? read = await rehydrated.ReadAsync(auth, imported.Id).ConfigureAwait(false);
                read = NotNull(read);
                AssertEqual("Repersist objective revived", read.Title);

                bool present = false;
                EnumerationResult<Objective> result = await rehydrated.EnumerateAsync(auth, new ObjectiveQuery
                {
                    PageNumber = 1,
                    PageSize = 25
                }).ConfigureAwait(false);
                foreach (Objective candidate in result.Objects)
                {
                    if (String.Equals(candidate.Id, imported.Id, StringComparison.OrdinalIgnoreCase))
                        present = true;
                }
                AssertTrue(present, "Re-persisted objective must be visible after a fresh-instance backfill.");
            }).ConfigureAwait(false);

            await RunTest("DeleteAsync leaves another tenant's orphan snapshots alone and reports not found", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);

                await EnsureTenantAndUserAsync(testDb, "ten_orphan_owner", "usr_orphan_owner").ConfigureAwait(false);
                await EnsureTenantAndUserAsync(testDb, "ten_orphan_other", "usr_orphan_other").ConfigureAwait(false);
                AuthContext owner = AuthContext.Authenticated("ten_orphan_owner", "usr_orphan_owner", false, true, "UnitTest");
                AuthContext other = AuthContext.Authenticated("ten_orphan_other", "usr_orphan_other", false, true, "UnitTest");

                // Finish the one-time backfill first, so the snapshot written next has no objective row anywhere.
                await objectives.EnumerateAsync(owner, new ObjectiveQuery { PageNumber = 1, PageSize = 1 }).ConfigureAwait(false);
                Objective orphan = new Objective
                {
                    Id = "obj_orphanforeign",
                    TenantId = "ten_orphan_owner",
                    UserId = "usr_orphan_owner",
                    Title = "Orphan snapshot",
                    Status = ObjectiveStatusEnum.Scoped
                };
                await testDb.Driver.Events.CreateAsync(new ArmadaEvent
                {
                    TenantId = orphan.TenantId,
                    UserId = orphan.UserId,
                    EventType = "objective.snapshot",
                    EntityType = "objective",
                    EntityId = orphan.Id,
                    Message = orphan.Title,
                    Payload = JsonSerializer.Serialize(orphan),
                    CreatedUtc = DateTime.UtcNow
                }).ConfigureAwait(false);

                await AssertThrowsAsync<InvalidOperationException>(async () =>
                    await objectives.DeleteAsync(other, orphan.Id).ConfigureAwait(false)).ConfigureAwait(false);
                List<ArmadaEvent> remaining = await testDb.Driver.Events.EnumerateByEntityAsync("objective", orphan.Id, 100).ConfigureAwait(false);
                AssertEqual(1, remaining.Count(item => item.EventType == "objective.snapshot"), "another tenant's delete purges nothing");

                await objectives.DeleteAsync(owner, orphan.Id).ConfigureAwait(false);
                remaining = await testDb.Driver.Events.EnumerateByEntityAsync("objective", orphan.Id, 100).ConfigureAwait(false);
                AssertEqual(0, remaining.Count(item => item.EventType == "objective.snapshot"), "the owning tenant still purges its orphan snapshots");
            }).ConfigureAwait(false);

            await RunTest("DeleteAsync throws when the objective has neither a row nor any snapshots", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);

                string tenantId = "ten_objective_notfound";
                string userId = "usr_objective_notfound";
                await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);

                AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");

                // The "not found if no row AND no snapshots" guard must survive the tenant-agnostic
                // purge rewrite: deleting an id that was never imported still throws.
                await AssertThrowsAsync<InvalidOperationException>(async () =>
                    await objectives.DeleteAsync(auth, "obj_never_existed").ConfigureAwait(false)).ConfigureAwait(false);
            }).ConfigureAwait(false);

            await RunTest("DeleteAsync a second time still throws because the tombstone is not counted as a snapshot", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);

                string tenantId = "ten_objective_doubledelete";
                string userId = "usr_objective_doubledelete";
                await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);

                AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");
                Objective imported = new Objective
                {
                    Id = "obj_tombstone_doubledelete",
                    TenantId = tenantId,
                    UserId = userId,
                    Title = "Double delete objective",
                    Status = ObjectiveStatusEnum.Scoped,
                    Kind = ObjectiveKindEnum.Feature,
                    Priority = ObjectivePriorityEnum.P2,
                    Rank = 50,
                    BacklogState = ObjectiveBacklogStateEnum.Inbox,
                    Effort = ObjectiveEffortEnum.M
                };
                await objectives.PersistImportedAsync(auth, imported).ConfigureAwait(false);
                await objectives.DeleteAsync(auth, imported.Id).ConfigureAwait(false);

                // After delete the row is gone and the snapshots are purged, but an objective.deleted
                // tombstone event remains for the id. The not-found guard reads only objective.snapshot
                // events, so the tombstone must not be mistaken for a surviving snapshot.
                await AssertThrowsAsync<InvalidOperationException>(async () =>
                    await objectives.DeleteAsync(auth, imported.Id).ConfigureAwait(false)).ConfigureAwait(false);
            }).ConfigureAwait(false);

            await RunTest("BackfillFromSnapshotsAsync skips a snapshot that survived the delete purge when the id is tombstoned", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);

                string tenantId = "ten_objective_backfillskip";
                string userId = "usr_objective_backfillskip";
                await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);

                AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");
                Objective imported = new Objective
                {
                    Id = "obj_tombstone_backfillskip",
                    TenantId = tenantId,
                    UserId = userId,
                    Title = "Backfill skip objective",
                    Status = ObjectiveStatusEnum.Scoped,
                    Kind = ObjectiveKindEnum.Feature,
                    Priority = ObjectivePriorityEnum.P2,
                    Rank = 60,
                    BacklogState = ObjectiveBacklogStateEnum.Inbox,
                    Effort = ObjectiveEffortEnum.M
                };
                await objectives.PersistImportedAsync(auth, imported).ConfigureAwait(false);
                await objectives.DeleteAsync(auth, imported.Id).ConfigureAwait(false);

                // Inject a snapshot that escaped the delete-time purge (e.g. raced the delete). Without
                // the tombstone this projectable snapshot would resurrect the objective during backfill;
                // the BackfillFromSnapshotsAsync skip branch must drop it before upserting a row.
                await testDb.Driver.Events.CreateAsync(new ArmadaEvent
                {
                    TenantId = tenantId,
                    UserId = userId,
                    EventType = "objective.snapshot",
                    EntityType = "objective",
                    EntityId = imported.Id,
                    Message = imported.Title,
                    Payload = JsonSerializer.Serialize(imported),
                    CreatedUtc = DateTime.UtcNow
                }).ConfigureAwait(false);

                // Fresh instance resets _BackfillCompleted so EnumerateAsync re-runs the backfill loop
                // (the read-path rehydrate guard is a different code path and is covered separately).
                ObjectiveService rehydrated = new ObjectiveService(testDb.Driver);
                EnumerationResult<Objective> result = await rehydrated.EnumerateAsync(auth, new ObjectiveQuery
                {
                    PageNumber = 1,
                    PageSize = 25
                }).ConfigureAwait(false);

                foreach (Objective candidate in result.Objects)
                    AssertTrue(!String.Equals(candidate.Id, imported.Id, StringComparison.OrdinalIgnoreCase), "A surviving snapshot must not resurrect a tombstoned objective during backfill.");

                Objective? read = await rehydrated.ReadAsync(auth, imported.Id).ConfigureAwait(false);
                AssertNull(read);
            }).ConfigureAwait(false);

            await RunTest("Deleting one objective leaves an untombstoned sibling visible after a fresh-instance backfill", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);

                string tenantId = "ten_objective_sibling";
                string userId = "usr_objective_sibling";
                await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);

                AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");
                Objective deleted = new Objective
                {
                    Id = "obj_tombstone_sibling_deleted",
                    TenantId = tenantId,
                    UserId = userId,
                    Title = "Sibling deleted",
                    Status = ObjectiveStatusEnum.Scoped,
                    Kind = ObjectiveKindEnum.Feature,
                    Priority = ObjectivePriorityEnum.P2,
                    Rank = 70,
                    BacklogState = ObjectiveBacklogStateEnum.Inbox,
                    Effort = ObjectiveEffortEnum.M
                };
                Objective survivor = new Objective
                {
                    Id = "obj_tombstone_sibling_survivor",
                    TenantId = tenantId,
                    UserId = userId,
                    Title = "Sibling survivor",
                    Status = ObjectiveStatusEnum.Scoped,
                    Kind = ObjectiveKindEnum.Feature,
                    Priority = ObjectivePriorityEnum.P2,
                    Rank = 71,
                    BacklogState = ObjectiveBacklogStateEnum.Inbox,
                    Effort = ObjectiveEffortEnum.M
                };
                await objectives.PersistImportedAsync(auth, deleted).ConfigureAwait(false);
                await objectives.PersistImportedAsync(auth, survivor).ConfigureAwait(false);

                // Only the deleted id gets a tombstone. The tombstone set must be keyed precisely by id,
                // so the untouched sibling must still rehydrate through the fresh-instance backfill.
                await objectives.DeleteAsync(auth, deleted.Id).ConfigureAwait(false);

                ObjectiveService rehydrated = new ObjectiveService(testDb.Driver);
                EnumerationResult<Objective> result = await rehydrated.EnumerateAsync(auth, new ObjectiveQuery
                {
                    PageNumber = 1,
                    PageSize = 25
                }).ConfigureAwait(false);

                bool survivorPresent = false;
                foreach (Objective candidate in result.Objects)
                {
                    AssertTrue(!String.Equals(candidate.Id, deleted.Id, StringComparison.OrdinalIgnoreCase), "Tombstoned objective must not reappear after backfill.");
                    if (String.Equals(candidate.Id, survivor.Id, StringComparison.OrdinalIgnoreCase))
                        survivorPresent = true;
                }
                AssertTrue(survivorPresent, "Untombstoned sibling must remain visible after a fresh-instance backfill.");

                Objective? survivorRead = await rehydrated.ReadAsync(auth, survivor.Id).ConfigureAwait(false);
                AssertNotNull(survivorRead);
                Objective? deletedRead = await rehydrated.ReadAsync(auth, deleted.Id).ConfigureAwait(false);
                AssertNull(deletedRead);
            }).ConfigureAwait(false);

            await RunTest("Incident links are validated at write time but tolerated when already dangling", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                IncidentService incidents = new IncidentService(testDb.Driver);

                string tenantId = "ten_incident_link";
                string userId = "usr_incident_link";
                await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);
                AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");

                // AC1 + AC3: linking an incident that does not exist is rejected, and the error names
                // the offending id rather than surfacing as a generic internal failure.
                Objective target = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "Objective with incident lineage"
                }).ConfigureAwait(false);

                string missingIncidentId = "inc_does_not_exist";
                string linkError = "";
                try
                {
                    await objectives.LinkIncidentAsync(auth, target.Id, missingIncidentId).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    linkError = ex.Message;
                }
                AssertContains("not found or not accessible", linkError, "A missing incident must be rejected with a specific message");
                AssertContains(missingIncidentId, linkError, "The rejection must name the offending incident id");

                // AC1: the same strictness applies on the ordinary write path.
                string writeError = "";
                try
                {
                    await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "Objective naming a missing incident",
                        IncidentIds = new List<string> { missingIncidentId }
                    }).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    writeError = ex.Message;
                }
                AssertContains(missingIncidentId, writeError, "Creating an objective that names a missing incident must be rejected");

                // AC2: an incident that WAS valid and later disappeared must not block an unrelated
                // link operation. This is the dispatch path: LinkVoyageAsync runs after the voyage
                // already exists, so throwing here stranded a live voyage behind an internal error.
                Incident incident = await incidents.CreateAsync(auth, new IncidentUpsertRequest
                {
                    Title = "Transient incident",
                    Status = IncidentStatusEnum.Open,
                    Severity = IncidentSeverityEnum.Medium
                }).ConfigureAwait(false);

                Objective linked = await objectives.LinkIncidentAsync(auth, target.Id, incident.Id).ConfigureAwait(false);
                AssertTrue(linked.IncidentIds.Contains(incident.Id), "Incident link should be recorded while the incident exists");

                await incidents.DeleteAsync(auth, incident.Id).ConfigureAwait(false);

                Voyage voyage = new Voyage("Voyage over a dangling incident link");
                voyage.TenantId = tenantId;
                voyage.UserId = userId;
                await testDb.Driver.Voyages.CreateAsync(voyage).ConfigureAwait(false);

                Objective afterVoyageLink = await objectives.LinkVoyageAsync(auth, target.Id, voyage.Id).ConfigureAwait(false);

                AssertTrue(afterVoyageLink.VoyageIds.Contains(voyage.Id),
                    "Linking a voyage must succeed even though the objective carries a dangling incident reference");
                AssertTrue(afterVoyageLink.IncidentIds.Contains(incident.Id),
                    "The stale incident id is left in place, not silently pruned, because a read can also miss on scoping");

                // An edit that does not touch incidents must not be blocked by the stale one. Found in
                // real use: retagging this objective's vessels failed with
                // "Incident not found or not accessible", making any objective that carried a dangling
                // incident permanently uneditable.
                Objective retagged = await objectives.UpdateAsync(auth, target.Id, new ObjectiveUpsertRequest
                {
                    Tags = new List<string> { "retagged" }
                }).ConfigureAwait(false);
                AssertTrue(retagged.Tags.Contains("retagged"),
                    "An update that never mentions incidents must succeed despite a pre-existing dangling incident");

                // ...but supplying a bad incident id explicitly is still rejected.
                string suppliedError = "";
                try
                {
                    await objectives.UpdateAsync(auth, target.Id, new ObjectiveUpsertRequest
                    {
                        IncidentIds = new List<string> { "inc_definitely_missing" }
                    }).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    suppliedError = ex.Message;
                }
                AssertContains("inc_definitely_missing", suppliedError,
                    "Explicitly supplying a missing incident id must still be rejected on update");
            }).ConfigureAwait(false);

            await RunTest("UpdateAsync tolerates unchanged legacy links but validates caller-supplied links", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);

                string tenantId = "ten_objective_legacy_links";
                string userId = "usr_objective_legacy_links";
                await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);
                AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");

                // Simulate a migrated objective whose linked entities are no longer visible through
                // the current user-scoped readers. Import/migration historically persisted these
                // rows directly, so seed it below the service validation boundary.
                Objective legacy = new Objective
                {
                    Id = "obj_legacy_inaccessible_links",
                    TenantId = tenantId,
                    UserId = userId,
                    Title = "Legacy linked objective",
                    Status = ObjectiveStatusEnum.Completed,
                    Kind = ObjectiveKindEnum.Feature,
                    Priority = ObjectivePriorityEnum.P2,
                    Rank = 80,
                    BacklogState = ObjectiveBacklogStateEnum.Dispatched,
                    Effort = ObjectiveEffortEnum.M,
                    FleetIds = new List<string> { "flt_legacy_inaccessible" },
                    VesselIds = new List<string> { "vsl_legacy_inaccessible" }
                };
                await testDb.Driver.Objectives.CreateAsync(legacy).ConfigureAwait(false);

                Objective evidenced = await objectives.UpdateAsync(auth, legacy.Id, new ObjectiveUpsertRequest
                {
                    EvidenceLinks = new List<string> { "commit:abc123" },
                    RefinementSummary = "Verified from repository history."
                }).ConfigureAwait(false);

                AssertTrue(evidenced.EvidenceLinks.Contains("commit:abc123"),
                    "An unrelated evidence update must not revalidate unchanged legacy links");
                AssertTrue(evidenced.FleetIds.Contains("flt_legacy_inaccessible"),
                    "The unchanged legacy fleet link must be preserved");
                AssertTrue(evidenced.VesselIds.Contains("vsl_legacy_inaccessible"),
                    "The unchanged legacy vessel link must be preserved");

                string fleetError = "";
                try
                {
                    await objectives.UpdateAsync(auth, legacy.Id, new ObjectiveUpsertRequest
                    {
                        FleetIds = new List<string> { "flt_legacy_inaccessible" }
                    }).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    fleetError = ex.Message;
                }
                AssertContains("flt_legacy_inaccessible", fleetError,
                    "Explicitly supplying an inaccessible fleet must remain a strict validation error");

                string vesselError = "";
                try
                {
                    await objectives.UpdateAsync(auth, legacy.Id, new ObjectiveUpsertRequest
                    {
                        VesselIds = new List<string> { "vsl_new_inaccessible" }
                    }).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    vesselError = ex.Message;
                }
                AssertContains("vsl_new_inaccessible", vesselError,
                    "Explicitly supplying an inaccessible vessel must remain a strict validation error");
            }).ConfigureAwait(false);

            await RunTest("UpdateAsync accepts a shared fleet with NULL tenant and rejects a genuinely missing fleet", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);

                string tenantId = "ten_objective_shared_fleet";
                string userId = "usr_objective_shared_fleet";
                await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);
                AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");

                // A shared/global fleet carries no tenant id; the tenant-scoped read cannot match it,
                // but linking it to an objective must still succeed (the read path resolves it by id).
                Fleet shared = new Fleet("Shared Fleet")
                {
                    Id = "flt_shared_null_tenant",
                    TenantId = null
                };
                await testDb.Driver.Fleets.CreateAsync(shared).ConfigureAwait(false);

                Objective objective = new Objective
                {
                    Id = "obj_shared_fleet_link",
                    TenantId = tenantId,
                    UserId = userId,
                    Title = "Objective with a shared fleet link",
                    Status = ObjectiveStatusEnum.Scoped,
                    Kind = ObjectiveKindEnum.Feature,
                    Priority = ObjectivePriorityEnum.P2,
                    BacklogState = ObjectiveBacklogStateEnum.Triaged
                };
                await testDb.Driver.Objectives.CreateAsync(objective).ConfigureAwait(false);

                Objective updated = await objectives.UpdateAsync(auth, objective.Id, new ObjectiveUpsertRequest
                {
                    FleetIds = new List<string> { "flt_shared_null_tenant" }
                }).ConfigureAwait(false);

                AssertTrue(updated.FleetIds.Contains("flt_shared_null_tenant"),
                    "A shared fleet with NULL tenant must be linkable to an objective");

                string missingError = "";
                try
                {
                    await objectives.UpdateAsync(auth, objective.Id, new ObjectiveUpsertRequest
                    {
                        FleetIds = new List<string> { "flt_does_not_exist" }
                    }).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    missingError = ex.Message;
                }
                AssertContains("flt_does_not_exist", missingError,
                    "A genuinely missing fleet must remain a strict validation error");
            }).ConfigureAwait(false);

            await RunTest("Preparation anchors selectively invalidate only dependent existing claims", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                string tenantId = "ten_objective_preparation";
                string userId = "usr_objective_preparation";
                await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);
                AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");
                DateTime verifiedUtc = DateTime.UtcNow.AddMinutes(-10);

                Objective created = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "Prepared objective",
                    Preparation = new ObjectivePreparation
                    {
                        Source = new ObjectivePreparationAnchor { VesselId = "vsl_source", Ref = "main", ResolvedCommit = "aaaa" },
                        Target = new ObjectivePreparationAnchor { VesselId = "vsl_target", Ref = "main", ResolvedCommit = "bbbb" },
                        Claims = new List<ObjectivePreparationClaim>
                        {
                            Claim("opc_source", ObjectivePreparationDependencyEnum.Source, verifiedUtc),
                            Claim("opc_target", ObjectivePreparationDependencyEnum.Target, verifiedUtc),
                            Claim("opc_both", ObjectivePreparationDependencyEnum.Source | ObjectivePreparationDependencyEnum.Target, verifiedUtc),
                            Claim("opc_none", ObjectivePreparationDependencyEnum.None, verifiedUtc)
                        }
                    }
                }).ConfigureAwait(false);

                Objective? persisted = await objectives.ReadAsync(auth, created.Id).ConfigureAwait(false);
                persisted = NotNull(persisted);
                AssertEqual("aaaa", persisted.Preparation.Source?.ResolvedCommit);
                AssertEqual(4, persisted.Preparation.Claims.Count);

                Objective sourceChanged = await objectives.UpdateAsync(auth, created.Id, new ObjectiveUpsertRequest
                {
                    Preparation = new ObjectivePreparation
                    {
                        Source = new ObjectivePreparationAnchor { VesselId = "vsl_source", Ref = "main", ResolvedCommit = "cccc" },
                        Target = persisted.Preparation.Target,
                        Claims = persisted.Preparation.Claims
                    }
                }).ConfigureAwait(false);

                AssertEqual(ObjectivePreparationClaimStateEnum.NeedsRecheck, FindClaim(sourceChanged, "opc_source").State);
                AssertEqual(ObjectivePreparationClaimStateEnum.Verified, FindClaim(sourceChanged, "opc_target").State);
                AssertEqual(ObjectivePreparationClaimStateEnum.NeedsRecheck, FindClaim(sourceChanged, "opc_both").State);
                AssertEqual(ObjectivePreparationClaimStateEnum.Verified, FindClaim(sourceChanged, "opc_none").State);
                AssertContains("Source preparation anchor changed", FindClaim(sourceChanged, "opc_source").InvalidationReason ?? String.Empty);
                AssertTrue(FindClaim(sourceChanged, "opc_source").InvalidatedUtc.HasValue, "Invalidated claim must retain its invalidation timestamp.");

                DateTime reverifiedUtc = DateTime.UtcNow;
                FindClaim(sourceChanged, "opc_both").State = ObjectivePreparationClaimStateEnum.Verified;
                FindClaim(sourceChanged, "opc_both").VerifiedUtc = reverifiedUtc;
                Objective targetChanged = await objectives.UpdateAsync(auth, created.Id, new ObjectiveUpsertRequest
                {
                    Preparation = new ObjectivePreparation
                    {
                        Source = sourceChanged.Preparation.Source,
                        Target = new ObjectivePreparationAnchor { VesselId = "vsl_target", Ref = "main", ResolvedCommit = "dddd" },
                        Claims = sourceChanged.Preparation.Claims.Concat(new[]
                        {
                            Claim("opc_new_target", ObjectivePreparationDependencyEnum.Target, reverifiedUtc)
                        }).ToList()
                    }
                }).ConfigureAwait(false);

                AssertEqual(ObjectivePreparationClaimStateEnum.NeedsRecheck, FindClaim(targetChanged, "opc_target").State);
                AssertEqual(ObjectivePreparationClaimStateEnum.Verified, FindClaim(targetChanged, "opc_both").State);
                AssertEqual(reverifiedUtc, FindClaim(targetChanged, "opc_both").VerifiedUtc);
                AssertEqual(ObjectivePreparationClaimStateEnum.Verified, FindClaim(targetChanged, "opc_new_target").State);

                Objective unrelatedUpdate = await objectives.UpdateAsync(auth, created.Id, new ObjectiveUpsertRequest
                {
                    Owner = "new-owner"
                }).ConfigureAwait(false);
                AssertEqual("dddd", unrelatedUpdate.Preparation.Target?.ResolvedCommit);
                AssertEqual(5, unrelatedUpdate.Preparation.Claims.Count);

                Objective dispatchRefChanged = await objectives.UpdateAsync(auth, created.Id, new ObjectiveUpsertRequest
                {
                    StartFromRef = "refs/tags/new-target"
                }).ConfigureAwait(false);
                AssertEqual(ObjectivePreparationClaimStateEnum.NeedsRecheck, FindClaim(dispatchRefChanged, "opc_both").State,
                    "Changing the actual dispatch ref must invalidate target-dependent preparation even when the stored anchor was not replaced.");

                Objective unresolved = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "Unresolved source preparation",
                    Preparation = new ObjectivePreparation
                    {
                        Source = new ObjectivePreparationAnchor { VesselId = "vsl_source", Ref = "main" },
                        Claims = new List<ObjectivePreparationClaim>
                        {
                            Claim("opc_unresolved", ObjectivePreparationDependencyEnum.Source, DateTime.UtcNow)
                        }
                    }
                }).ConfigureAwait(false);
                AssertEqual(ObjectivePreparationClaimStateEnum.NeedsRecheck, FindClaim(unresolved, "opc_unresolved").State);
                AssertContains("Source revision is unresolved", FindClaim(unresolved, "opc_unresolved").InvalidationReason ?? String.Empty);
            }).ConfigureAwait(false);

            await RunTest("A re-pinned preparation anchor invalidates only the claims whose cited paths the move changed", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                using (CommitPairFixture fixture = await CommitPairFixture.CreateAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;
                    ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                    objectives.AnchorChanges = new PreparationAnchorChangeReader(new GitService(logging), new ArmadaSettings());
                    string tenantId = "ten_objective_repin";
                    string userId = "usr_objective_repin";
                    await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);
                    AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("repin-vessel", "https://example.test/repin.git")
                    {
                        TenantId = tenantId,
                        LocalPath = fixture.BarePath
                    }).ConfigureAwait(false);
                    DateTime verifiedUtc = DateTime.UtcNow.AddMinutes(-10);

                    // Stage to Bulk adds only bulk/ files.
                    ObjectivePreparationClaim PathClaim(string id, string text, string evidence) => new ObjectivePreparationClaim
                    {
                        Id = id,
                        Kind = ObjectivePreparationClaimKindEnum.SourcePath,
                        Text = text,
                        EvidenceLinks = new List<string> { evidence },
                        DependsOn = ObjectivePreparationDependencyEnum.Source | ObjectivePreparationDependencyEnum.Target,
                        State = ObjectivePreparationClaimStateEnum.Verified,
                        VerifiedUtc = verifiedUtc
                    };
                    ObjectivePreparationAnchor Anchor(string commit) => new ObjectivePreparationAnchor { VesselId = vessel.Id, Ref = "main", ResolvedCommit = commit };
                    string bulkFile = "bulk/a-file-with-a-long-descriptive-name-number-00.txt";
                    Objective created = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "Re-pinned preparation",
                        Preparation = new ObjectivePreparation
                        {
                            Source = Anchor(fixture.StageCommit),
                            Target = Anchor(fixture.StageCommit),
                            Claims = new List<ObjectivePreparationClaim>
                            {
                                PathClaim("opc_unchanged", "The handler in new/name.txt is reused as is.", fixture.StageCommit.Substring(0, 7) + ":keep.txt:1"),
                                PathClaim("opc_changed", "The bulk loader reads " + bulkFile + ".", fixture.StageCommit.Substring(0, 7) + ":" + bulkFile + ":1"),
                                PathClaim("opc_pathless", "The owner approved the rollout.", "Owner ruling in the planning thread")
                            }
                        }
                    }).ConfigureAwait(false);

                    Objective repinned = await objectives.UpdateAsync(auth, created.Id, new ObjectiveUpsertRequest
                    {
                        Preparation = new ObjectivePreparation
                        {
                            Source = Anchor(fixture.BulkCommit),
                            Target = Anchor(fixture.BulkCommit),
                            Claims = created.Preparation.Claims
                        }
                    }).ConfigureAwait(false);

                    AssertEqual(fixture.BulkCommit, repinned.Preparation.Target?.ResolvedCommit, "the anchor moves");
                    ObjectivePreparationClaim unchanged = FindClaim(repinned, "opc_unchanged");
                    AssertEqual(ObjectivePreparationClaimStateEnum.Verified, unchanged.State,
                        "a claim whose cited paths the move did not change stays verified");
                    AssertEqual(verifiedUtc, unchanged.VerifiedUtc, "the unchanged claim keeps its verification time");
                    AssertTrue(unchanged.InvalidationReason == null, "the unchanged claim carries no invalidation reason");
                    ObjectivePreparationClaim changed = FindClaim(repinned, "opc_changed");
                    AssertEqual(ObjectivePreparationClaimStateEnum.NeedsRecheck, changed.State, "a claim citing a changed path needs a recheck");
                    AssertContains("`" + bulkFile + "`", changed.InvalidationReason ?? String.Empty, "the reason names the changed cited path");
                    AssertEqual(ObjectivePreparationClaimStateEnum.NeedsRecheck, FindClaim(repinned, "opc_pathless").State,
                        "a claim that cites no path cannot be shown to hold and needs a recheck");

                    // Base to Stage renames old/name.txt to new/name.txt: a claim citing the old name needs a recheck.
                    ObjectivePreparationClaim renamedClaim = PathClaim("opc_renamed", "The handler lives in old/name.txt.", "old/name.txt:1");
                    renamedClaim.DependsOn = ObjectivePreparationDependencyEnum.Target;
                    Objective renamed = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "Re-pinned across a rename",
                        Preparation = new ObjectivePreparation
                        {
                            Target = Anchor(fixture.BaseCommit),
                            Claims = new List<ObjectivePreparationClaim> { renamedClaim }
                        }
                    }).ConfigureAwait(false);
                    AssertEqual(ObjectivePreparationClaimStateEnum.Verified, FindClaim(renamed, "opc_renamed").State, "the renamed-path claim starts verified");
                    Objective renamedRepin = await objectives.UpdateAsync(auth, renamed.Id, new ObjectiveUpsertRequest
                    {
                        Preparation = new ObjectivePreparation { Target = Anchor(fixture.StageCommit), Claims = renamed.Preparation.Claims }
                    }).ConfigureAwait(false);
                    AssertEqual(ObjectivePreparationClaimStateEnum.NeedsRecheck, FindClaim(renamedRepin, "opc_renamed").State,
                        "a claim citing a path the move renamed away needs a recheck");

                    // Advancing StartFromRef on the same vessel (without resending Preparation) path-diffs the move and advances Target.
                    // These claims depend on the target only: the objective has no source anchor, so a source dependency
                    // would leave them unresolved from the start.
                    ObjectivePreparationClaim startUnchanged = PathClaim("opc_start_unchanged", "The handler in new/name.txt is reused as is.", "new/name.txt:1");
                    startUnchanged.DependsOn = ObjectivePreparationDependencyEnum.Target;
                    ObjectivePreparationClaim startChanged = PathClaim("opc_start_changed", "The bulk loader reads " + bulkFile + ".", bulkFile + ":1");
                    startChanged.DependsOn = ObjectivePreparationDependencyEnum.Target;
                    Objective startRefPinned = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "Start-ref advance preserves unaffected claims",
                        VesselIds = new List<string> { vessel.Id },
                        StartFromRef = fixture.StageCommit,
                        Preparation = new ObjectivePreparation
                        {
                            Target = new ObjectivePreparationAnchor
                            {
                                VesselId = vessel.Id,
                                Ref = fixture.StageCommit,
                                ResolvedCommit = fixture.StageCommit
                            },
                            Claims = new List<ObjectivePreparationClaim> { startUnchanged, startChanged }
                        }
                    }).ConfigureAwait(false);
                    AssertEqual(ObjectivePreparationClaimStateEnum.Verified, FindClaim(startRefPinned, "opc_start_unchanged").State, "the start-ref claims start verified");

                    Objective startRefAdvanced = await objectives.UpdateAsync(auth, startRefPinned.Id, new ObjectiveUpsertRequest
                    {
                        StartFromRef = fixture.BulkCommit
                    }).ConfigureAwait(false);
                    AssertEqual(fixture.BulkCommit, startRefAdvanced.StartFromRef);
                    AssertEqual(fixture.BulkCommit, startRefAdvanced.Preparation.Target?.Ref);
                    AssertEqual(fixture.BulkCommit, startRefAdvanced.Preparation.Target?.ResolvedCommit);
                    AssertEqual(ObjectivePreparationClaimStateEnum.Verified, FindClaim(startRefAdvanced, "opc_start_unchanged").State,
                        "advancing StartFromRef on the same vessel keeps claims whose cited paths did not change");
                    AssertEqual(ObjectivePreparationClaimStateEnum.NeedsRecheck, FindClaim(startRefAdvanced, "opc_start_changed").State,
                        "advancing StartFromRef invalidates claims whose cited paths changed");

                    // Completing a blocker objective propagates its landed commit to open dependent objectives across BlockedByObjectiveIds.
                    Voyage producerVoyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("Producer voyage")
                    {
                        TenantId = tenantId,
                        UserId = userId,
                        Status = VoyageStatusEnum.Complete
                    }).ConfigureAwait(false);
                    Mission producerMission = await testDb.Driver.Missions.CreateAsync(new Mission("Producer mission")
                    {
                        TenantId = tenantId,
                        UserId = userId,
                        VoyageId = producerVoyage.Id,
                        VesselId = vessel.Id,
                        Status = MissionStatusEnum.Complete,
                        CommitHash = fixture.BulkCommit,
                        CompletedUtc = DateTime.UtcNow
                    }).ConfigureAwait(false);
                    Objective producerObjective = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "Producer slice",
                        Status = ObjectiveStatusEnum.InProgress,
                        VesselIds = new List<string> { vessel.Id },
                        VoyageIds = new List<string> { producerVoyage.Id },
                        MissionIds = new List<string> { producerMission.Id }
                    }).ConfigureAwait(false);
                    Objective downstreamObjective = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "Downstream consumer slice",
                        Status = ObjectiveStatusEnum.Planned,
                        VesselIds = new List<string> { vessel.Id },
                        StartFromRef = fixture.StageCommit,
                        BlockedByObjectiveIds = new List<string> { producerObjective.Id },
                        Preparation = new ObjectivePreparation
                        {
                            Source = new ObjectivePreparationAnchor
                            {
                                VesselId = vessel.Id,
                                Ref = fixture.StageCommit,
                                ResolvedCommit = fixture.StageCommit
                            },
                            Target = new ObjectivePreparationAnchor
                            {
                                VesselId = vessel.Id,
                                Ref = "main",
                                ResolvedCommit = fixture.StageCommit
                            },
                            RequiredSiblingInputs = new List<ObjectivePreparationSiblingInput>
                            {
                                new ObjectivePreparationSiblingInput
                                {
                                    VesselRef = vessel.Name,
                                    RelativePath = "../RepinSibling",
                                    PinnedCommit = fixture.StageCommit,
                                    ProvisionPinnedCommit = false
                                },
                                new ObjectivePreparationSiblingInput
                                {
                                    VesselRef = vessel.Id,
                                    RelativePath = "../ExplicitPinnedSibling",
                                    PinnedCommit = fixture.BaseCommit,
                                    ProvisionPinnedCommit = true
                                }
                            },
                            Claims = new List<ObjectivePreparationClaim>
                            {
                                PathClaim("opc_dep_unchanged", "The handler in new/name.txt is reused as is.", "new/name.txt:1"),
                                PathClaim("opc_dep_changed", "The bulk loader reads " + bulkFile + ".", bulkFile + ":1")
                            }
                        }
                    }).ConfigureAwait(false);

                    await objectives.UpdateAsync(auth, producerObjective.Id, new ObjectiveUpsertRequest
                    {
                        Status = ObjectiveStatusEnum.Completed
                    }).ConfigureAwait(false);

                    Objective? refreshedDownstream = await objectives.ReadAsync(auth, downstreamObjective.Id).ConfigureAwait(false);
                    refreshedDownstream = NotNull(refreshedDownstream);
                    AssertEqual(fixture.BulkCommit, refreshedDownstream.StartFromRef, "same-vessel StartFromRef advances to the blocker's landed commit");
                    AssertEqual(fixture.BulkCommit, refreshedDownstream.Preparation.Source?.ResolvedCommit, "dependent Source anchor advances to the landed commit");
                    AssertEqual(fixture.BulkCommit, refreshedDownstream.Preparation.Target?.ResolvedCommit, "same-vessel Target anchor advances to the landed commit");
                    AssertEqual(fixture.BulkCommit, refreshedDownstream.Preparation.RequiredSiblingInputs[0].PinnedCommit,
                        "non-provisioned sibling pin advances to the landed commit");
                    AssertEqual(fixture.BaseCommit, refreshedDownstream.Preparation.RequiredSiblingInputs[1].PinnedCommit,
                        "explicit ProvisionPinnedCommit=true sibling pin is never overwritten");
                    AssertEqual(ObjectivePreparationClaimStateEnum.Verified, FindClaim(refreshedDownstream, "opc_dep_unchanged").State,
                        "propagated blocker commit preserves unaffected claims");
                    AssertEqual(ObjectivePreparationClaimStateEnum.NeedsRecheck, FindClaim(refreshedDownstream, "opc_dep_changed").State,
                        "propagated blocker commit invalidates claims whose cited paths changed");
                }
            }).ConfigureAwait(false);

            await RunTest("Preparation write bounds reject excessive claims and claim text", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                string tenantId = "ten_objective_preparation_bounds";
                string userId = "usr_objective_preparation_bounds";
                await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);
                AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");

                string tooManyError = String.Empty;
                try
                {
                    await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "Too many preparation claims",
                        Preparation = new ObjectivePreparation
                        {
                            Claims = Enumerable.Range(0, 51)
                                .Select(index => Claim("opc_bound_" + index, ObjectivePreparationDependencyEnum.None, DateTime.UtcNow))
                                .ToList()
                        }
                    }).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    tooManyError = ex.Message;
                }
                AssertContains("more than 50 claims", tooManyError);

                string longTextError = String.Empty;
                try
                {
                    await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "Long preparation claim",
                        Preparation = new ObjectivePreparation
                        {
                            Claims = new List<ObjectivePreparationClaim>
                            {
                                new ObjectivePreparationClaim { Id = "opc_long", Text = new string('x', 2001) }
                            }
                        }
                    }).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    longTextError = ex.Message;
                }
                AssertContains("cannot exceed 2000 characters", longTextError);

                string licenseMaterialError = String.Empty;
                try
                {
                    await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "License material in execution requirements",
                        Preparation = new ObjectivePreparation
                        {
                            ExecutionRequirements = new ObjectiveExecutionRequirements
                            {
                                LicensedContext = "EXAMPLE KEY: 1234-5678-ABCD-EF00 issued to example"
                            }
                        }
                    }).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    licenseMaterialError = ex.Message;
                }
                AssertContains("never record license material or credentials", licenseMaterialError);

                string unknownOperatingSystemError = String.Empty;
                try
                {
                    await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "Unknown execution operating system",
                        Preparation = new ObjectivePreparation
                        {
                            ExecutionRequirements = new ObjectiveExecutionRequirements { OperatingSystem = "Plan9" }
                        }
                    }).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    unknownOperatingSystemError = ex.Message;
                }
                AssertContains("must be one of Linux, Windows, MacOS", unknownOperatingSystemError);

                Objective declared = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "Declared execution requirements",
                    Preparation = new ObjectivePreparation
                    {
                        GateInputSources = new List<ObjectiveGateInputSources>
                        {
                            new ObjectiveGateInputSources { InputPath = " ./docs/schema.md ", SourcePaths = new List<string> { " ./src/Export/**/*.cs ", "src/Export/**/*.cs" } }
                        },
                        ExecutionRequirements = new ObjectiveExecutionRequirements
                        {
                            OperatingSystem = "windows",
                            Executables = new List<string> { " example-format-loader ", "example-format-loader" },
                            LicensedContext = "example-license"
                        }
                    }
                }).ConfigureAwait(false);
                Objective? reread = await testDb.Driver.Objectives.ReadAsync(declared.Id).ConfigureAwait(false);
                AssertEqual("Windows", reread!.Preparation.ExecutionRequirements!.OperatingSystem, "the operating system is normalized to its canonical name");
                AssertEqual(1, reread.Preparation.ExecutionRequirements.Executables.Count, "executables are trimmed and de-duplicated");
                AssertEqual("example-license", reread.Preparation.ExecutionRequirements.LicensedContext, "a licensed context name persists");
                AssertEqual("docs/schema.md", reread.Preparation.GateInputSources.Single().InputPath, "input-to-source mappings persist and normalize input paths");
                AssertEqual("src/Export/**/*.cs", reread.Preparation.GateInputSources.Single().SourcePaths.Single(), "mapped source paths persist and de-duplicate");
                foreach (string invalidPath in new[] { "./", ".\\", "../private", "/private", "https://example.invalid/private", "C:/private", "src/\nprivate" })
                {
                    string mappingError = String.Empty;
                    try
                    {
                        await objectives.UpdateAsync(auth, declared.Id, new ObjectiveUpsertRequest
                        {
                            Preparation = new ObjectivePreparation
                            {
                                GateInputSources = new List<ObjectiveGateInputSources>
                                {
                                    new ObjectiveGateInputSources { InputPath = "docs/schema.md", SourcePaths = new List<string> { invalidPath } }
                                }
                            }
                        }).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException ex) { mappingError = ex.Message; }
                    AssertContains("repository-relative", mappingError, "invalid source mappings cannot be saved");
                }


                string invalidStateError = String.Empty;
                try
                {
                    await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "Invalid preparation state",
                        Preparation = new ObjectivePreparation
                        {
                            Claims = new List<ObjectivePreparationClaim>
                            {
                                new ObjectivePreparationClaim
                                {
                                    Id = "opc_invalid_state",
                                    Text = "This state is not defined.",
                                    State = (ObjectivePreparationClaimStateEnum)999
                                }
                            }
                        }
                    }).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    invalidStateError = ex.Message;
                }
                AssertContains("invalid state value", invalidStateError);

                string siblingBoundsError = String.Empty;
                try
                {
                    await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "Too many required sibling inputs",
                        Preparation = new ObjectivePreparation
                        {
                            RequiredSiblingInputs = Enumerable.Range(0, 21)
                                .Select(index => new ObjectivePreparationSiblingInput
                                {
                                    VesselRef = "vsl_" + index,
                                    RelativePath = "../sibling-" + index
                                })
                                .ToList()
                        }
                    }).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    siblingBoundsError = ex.Message;
                }
                AssertContains("more than 20 required sibling inputs", siblingBoundsError);

                string nullSiblingError = String.Empty;
                try
                {
                    await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "Null required sibling input",
                        Preparation = new ObjectivePreparation
                        {
                            RequiredSiblingInputs = new List<ObjectivePreparationSiblingInput> { null! }
                        }
                    }).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    nullSiblingError = ex.Message;
                }
                AssertContains("cannot contain null entries", nullSiblingError);
            }).ConfigureAwait(false);

            await RunTest("Preparation updates are complete replacements", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                string tenantId = "ten_objective_preparation_replace";
                string userId = "usr_objective_preparation_replace";
                await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);
                AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");

                Objective created = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                {
                    Title = "Replace preparation",
                    Preparation = new ObjectivePreparation
                    {
                        RequiredForDispatch = true,
                        RequiredClaimKinds = new List<ObjectivePreparationClaimKindEnum> { ObjectivePreparationClaimKindEnum.SourcePath },
                        RequiredSiblingInputs = new List<ObjectivePreparationSiblingInput>
                        {
                            new ObjectivePreparationSiblingInput { VesselRef = "ReferenceSource", RelativePath = "../ReferenceSource" }
                        },
                        ExecutionRequirements = new ObjectiveExecutionRequirements
                        {
                            OperatingSystem = "Linux",
                            Executables = new List<string> { "git" }
                        },
                        Preflight = new ObjectivePreflight
                        {
                            Questions = new List<ObjectivePreflightAnswer>
                            {
                                new ObjectivePreflightAnswer { Number = 1, Answer = ObjectivePreflightAnswerEnum.Yes, Note = "Checked.", AnsweredBy = "operator" }
                            }
                        },
                        StageSkip = new StageSkipRequest
                        {
                            Stages = new List<string> { "TestEngineer" },
                            Reason = "Not required.",
                            ConfirmedBy = "operator",
                            ConfirmedUtc = DateTime.UtcNow
                        },
                        Source = new ObjectivePreparationAnchor { ResolvedCommit = "aaaa" },
                        Claims = new List<ObjectivePreparationClaim>
                        {
                            Claim("opc_replace", ObjectivePreparationDependencyEnum.None, DateTime.UtcNow)
                        }
                    }
                }).ConfigureAwait(false);

                Objective replaced = await objectives.UpdateAsync(auth, created.Id, new ObjectiveUpsertRequest
                {
                    Preparation = new ObjectivePreparation
                    {
                        Target = new ObjectivePreparationAnchor { ResolvedCommit = "bbbb" }
                    }
                }).ConfigureAwait(false);

                AssertNull(replaced.Preparation.Source,
                    "A supplied preparation object replaces omitted nested source data.");
                AssertEqual(0, replaced.Preparation.Claims.Count,
                    "A supplied preparation object replaces omitted nested claims.");
                AssertFalse(replaced.Preparation.RequiredForDispatch,
                    "A supplied preparation object resets omitted dispatch requirements.");
                AssertEqual(0, replaced.Preparation.RequiredClaimKinds.Count);
                AssertEqual(0, replaced.Preparation.RequiredSiblingInputs.Count);
                AssertNull(replaced.Preparation.ExecutionRequirements);
                AssertEqual(0, replaced.Preparation.Preflight.Questions.Count);
                AssertNull(replaced.Preparation.StageSkip);
                AssertEqual("bbbb", replaced.Preparation.Target?.ResolvedCommit);
            }).ConfigureAwait(false);

            await RunTest("Stored preparation with null claims normalizes on read", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                {
                    Title = "Legacy null claims"
                }).ConfigureAwait(false);

                using (SqliteConnection connection = new SqliteConnection(testDb.ConnectionString))
                {
                    await connection.OpenAsync().ConfigureAwait(false);
                    using SqliteCommand command = connection.CreateCommand();
                    command.CommandText = "UPDATE objectives SET preparation_json = @preparation WHERE id = @id;";
                    command.Parameters.AddWithValue("@preparation", "{\"requiredClaimKinds\":null,\"requiredSiblingInputs\":[{\"vesselRef\":\"ReferenceSource\",\"relativePath\":\"../ReferenceSource\",\"requiredArtifactPaths\":null}],\"claims\":null}");
                    command.Parameters.AddWithValue("@id", objective.Id);
                    await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                }

                Objective? persisted = await testDb.Driver.Objectives.ReadAsync(objective.Id).ConfigureAwait(false);
                AssertNotNull(persisted);
                AssertNotNull(persisted!.Preparation.Claims,
                    "A structurally valid legacy preparation payload must not crash dispatch rendering.");
                AssertNotNull(persisted.Preparation.RequiredClaimKinds);
                AssertNotNull(persisted.Preparation.RequiredSiblingInputs);
                AssertNotNull(persisted.Preparation.RequiredSiblingInputs[0].RequiredArtifactPaths);
                ObjectiveBriefRenderer.Render(persisted);
            }).ConfigureAwait(false);

            await RunTest("A malformed stored objective list is a named read error and is never written back empty", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string tenantId = "ten_corrupt_list";
                    string userId = "usr_corrupt_list";
                    await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);
                    ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                    AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");
                    Objective blocker = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest { Title = "Blocker" }).ConfigureAwait(false);
                    Objective blocked = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "Blocked",
                        BlockedByObjectiveIds = new List<string> { blocker.Id }
                    }).ConfigureAwait(false);

                    const string corrupt = "[\"" + "obj_truncated";
                    await SetObjectiveColumnAsync(testDb, blocked.Id, "blocked_by_objective_ids_json", corrupt).ConfigureAwait(false);

                    string? readError = await CaptureInvalidOperationAsync(() => testDb.Driver.Objectives.ReadAsync(blocked.Id)).ConfigureAwait(false);
                    AssertNotNull(readError, "A malformed blocker list must not read as an objective with no blockers.");
                    AssertContains(blocked.Id, readError!, "The read error names the objective row.");
                    AssertContains("blocked_by_objective_ids_json", readError!, "The read error names the field.");

                    string? updateError = await CaptureInvalidOperationAsync(() => objectives.UpdateAsync(auth, blocked.Id, new ObjectiveUpsertRequest
                    {
                        Title = "Blocked (renamed)"
                    })).ConfigureAwait(false);
                    AssertNotNull(updateError, "An update of a row that cannot be read must fail rather than rewrite it.");
                    AssertEqual(corrupt, await ReadObjectiveColumnAsync(testDb, blocked.Id, "blocked_by_objective_ids_json").ConfigureAwait(false),
                        "The stored blocker list is left for repair, never replaced with an empty list.");
                }
            }).ConfigureAwait(false);

            await RunTest("An unknown stored objective enum value is a named read error, never a default", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                    {
                        Title = "Unknown status",
                        Status = ObjectiveStatusEnum.Blocked
                    }).ConfigureAwait(false);
                    await SetObjectiveColumnAsync(testDb, objective.Id, "status", "NoSuchStatus").ConfigureAwait(false);

                    string? readError = await CaptureInvalidOperationAsync(() => testDb.Driver.Objectives.ReadAsync(objective.Id)).ConfigureAwait(false);
                    AssertNotNull(readError, "An unknown status must not read as Draft, or the next update writes Draft over it.");
                    AssertContains(objective.Id, readError!);
                    AssertContains("status", readError!);
                }
            }).ConfigureAwait(false);

            await RunTest("A list skips a malformed objective row by name and still returns every other row", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string tenantId = "ten_corrupt_row";
                    string userId = "usr_corrupt_row";
                    await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);
                    ObjectiveService writer = new ObjectiveService(testDb.Driver);
                    AuthContext auth = AuthContext.Authenticated(tenantId, userId, true, true, "UnitTest");
                    Objective good = await writer.CreateAsync(auth, new ObjectiveUpsertRequest { Title = "Readable" }).ConfigureAwait(false);
                    Objective bad = await writer.CreateAsync(auth, new ObjectiveUpsertRequest
                    {
                        Title = "Corrupt voyages",
                        Tags = new List<string> { "keep" }
                    }).ConfigureAwait(false);
                    await SetObjectiveColumnAsync(testDb, bad.Id, "voyage_ids_json", "{not json").ConfigureAwait(false);

                    List<Objective> rows = await testDb.Driver.Objectives.EnumerateAsync().ConfigureAwait(false);
                    AssertEqual(1, rows.Count, "The malformed row is skipped instead of reading as an objective with no voyages.");
                    AssertEqual(good.Id, rows[0].Id);

                    // A fresh service backfills from snapshots on first use; the malformed row must not stop that
                    // backfill or the list for every other objective.
                    ObjectiveService reader = new ObjectiveService(testDb.Driver);
                    EnumerationResult<Objective> page = await reader.EnumerateAsync(auth, new ObjectiveQuery { PageSize = 100 }).ConfigureAwait(false);
                    AssertEqual(1, page.Objects.Count, "The service list returns the readable row.");
                    AssertEqual(good.Id, page.Objects[0].Id);
                    AssertEqual("{not json", await ReadObjectiveColumnAsync(testDb, bad.Id, "voyage_ids_json").ConfigureAwait(false),
                        "Neither the list nor the snapshot backfill rewrites the malformed row.");
                }
            }).ConfigureAwait(false);

            await RunTest("An unknown stored refinement session status is a named read error and lists skip the row", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string tenantId = "ten_corrupt_refinement";
                    string userId = "usr_corrupt_refinement";
                    await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);
                    ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                    AuthContext auth = AuthContext.Authenticated(tenantId, userId, true, true, "UnitTest");
                    Objective objective = await objectives.CreateAsync(auth, new ObjectiveUpsertRequest { Title = "Refined" }).ConfigureAwait(false);
                    Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("corrupt-refinement-captain")).ConfigureAwait(false);
                    ObjectiveRefinementSession good = await testDb.Driver.ObjectiveRefinementSessions.CreateAsync(new ObjectiveRefinementSession
                    {
                        ObjectiveId = objective.Id,
                        TenantId = tenantId,
                        UserId = userId,
                        CaptainId = captain.Id,
                        Title = "Readable session",
                        Status = ObjectiveRefinementSessionStatusEnum.Active
                    }).ConfigureAwait(false);
                    ObjectiveRefinementSession bad = await testDb.Driver.ObjectiveRefinementSessions.CreateAsync(new ObjectiveRefinementSession
                    {
                        ObjectiveId = objective.Id,
                        TenantId = tenantId,
                        UserId = userId,
                        CaptainId = captain.Id,
                        Title = "Corrupt session",
                        Status = ObjectiveRefinementSessionStatusEnum.Active
                    }).ConfigureAwait(false);
                    await SetTableColumnAsync(testDb, "objective_refinement_sessions", bad.Id, "status", "NoSuchStatus").ConfigureAwait(false);

                    string? readError = await CaptureInvalidOperationAsync(() => testDb.Driver.ObjectiveRefinementSessions.ReadAsync(bad.Id)).ConfigureAwait(false);
                    AssertNotNull(readError, "An unknown status must not read as a Created session.");
                    AssertContains(bad.Id, readError!, "The read error names the session row.");
                    AssertContains("status", readError!, "The read error names the field.");

                    List<ObjectiveRefinementSession> listed = await testDb.Driver.ObjectiveRefinementSessions.EnumerateByObjectiveAsync(objective.Id).ConfigureAwait(false);
                    AssertEqual(1, listed.Count, "The unreadable row is skipped instead of listing as a Created session.");
                    AssertEqual(good.Id, listed[0].Id);
                    List<ObjectiveRefinementSession> created = await testDb.Driver.ObjectiveRefinementSessions.EnumerateByStatusAsync(ObjectiveRefinementSessionStatusEnum.Created).ConfigureAwait(false);
                    AssertEqual(0, created.Count, "No row reads as Created.");
                }
            }).ConfigureAwait(false);

            await RunTest("All database providers register objective preparation persistence", () =>
            {
                AssertPreparationMigration(SqliteTableQueries.GetMigrations(), 81, "SQLite");
                AssertPreparationMigration(PostgresqlTableQueries.GetMigrations(), 83, "PostgreSQL");
                AssertPreparationMigration(SqlServerTableQueries.GetMigrations(), 77, "SQL Server");
                AssertContains("preparation_json", MysqlTableQueries.MigrationV74Statements[0]);

                System.Reflection.MethodInfo? mysqlGetMigrations = typeof(MysqlDatabaseDriver).GetMethod(
                    "GetMigrations",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                AssertNotNull(mysqlGetMigrations, "MySQL must expose its migration registration list internally");
                List<SchemaMigration> mysqlMigrations = (List<SchemaMigration>)mysqlGetMigrations!.Invoke(null, Array.Empty<object>())!;
                AssertPreparationMigration(mysqlMigrations, 74, "MySQL");
                return Task.CompletedTask;
            });

            await RunTest("Concurrent voyage links settle on one nonterminal voyage per objective", async () =>
            {
                // The scheduler and an operator dispatch can both read "no active voyage", both
                // create one, and both link. The link admission guard must settle them on a single
                // winner: exactly one concurrent link succeeds and the other is refused by name.
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                AuthContext auth = AuthContext.Authenticated(
                    Armada.Core.Constants.DefaultTenantId,
                    Armada.Core.Constants.DefaultUserId,
                    false,
                    true,
                    "UnitTest");

                Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                {
                    TenantId = Armada.Core.Constants.DefaultTenantId,
                    UserId = Armada.Core.Constants.DefaultUserId,
                    Title = "Concurrent dispatch guard",
                    Status = ObjectiveStatusEnum.Scoped
                }).ConfigureAwait(false);
                Voyage first = await testDb.Driver.Voyages.CreateAsync(new Voyage("First dispatch")
                {
                    TenantId = Armada.Core.Constants.DefaultTenantId,
                    UserId = Armada.Core.Constants.DefaultUserId,
                    Status = VoyageStatusEnum.Open
                }).ConfigureAwait(false);
                Voyage second = await testDb.Driver.Voyages.CreateAsync(new Voyage("Second dispatch")
                {
                    TenantId = Armada.Core.Constants.DefaultTenantId,
                    UserId = Armada.Core.Constants.DefaultUserId,
                    Status = VoyageStatusEnum.Open
                }).ConfigureAwait(false);

                int succeeded = 0;
                List<Exception> failures = new List<Exception>();
                await Task.WhenAll(LinkAsync(first.Id), LinkAsync(second.Id)).ConfigureAwait(false);

                async Task LinkAsync(string voyageId)
                {
                    try
                    {
                        await objectives.LinkVoyageAsync(auth, objective.Id, voyageId).ConfigureAwait(false);
                        succeeded++;
                    }
                    catch (Exception ex)
                    {
                        failures.Add(ex);
                    }
                }

                AssertEqual(1, succeeded, "Exactly one concurrent link must win the race.");
                AssertEqual(1, failures.Count, "Exactly one concurrent link must be refused.");
                AssertTrue(failures[0] is ObjectiveAlreadyDispatchedException,
                    "The refused link must report the already-dispatched state, not a generic failure.");

                Objective stored = (await testDb.Driver.Objectives.ReadAsync(objective.Id).ConfigureAwait(false))!;
                AssertEqual(1, stored.VoyageIds.Count, "The objective must carry exactly one linked voyage.");
                Voyage winner = (await testDb.Driver.Voyages.ReadAsync(stored.VoyageIds[0]).ConfigureAwait(false))!;
                AssertTrue(ObjectiveService.IsActiveVoyageStatus(winner.Status),
                    "The winning voyage stays nonterminal.");
            });

            await RunTest("Link locks for many objectives return to the baseline count after the links finish", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                AuthContext auth = AuthContext.Authenticated(
                    Armada.Core.Constants.DefaultTenantId,
                    Armada.Core.Constants.DefaultUserId,
                    false,
                    true,
                    "UnitTest");
                int baseline = ObjectiveService.ActiveVoyageLinkLockCount;

                List<Task> links = new List<Task>();
                for (int i = 0; i < 60; i++)
                {
                    Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                    {
                        TenantId = auth.TenantId,
                        UserId = auth.UserId,
                        Title = "Lock lifecycle " + i,
                        Status = ObjectiveStatusEnum.Scoped
                    }).ConfigureAwait(false);
                    for (int j = 0; j < 2; j++)
                    {
                        Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("Lock voyage " + i + "-" + j)
                        {
                            TenantId = auth.TenantId,
                            UserId = auth.UserId,
                            Status = VoyageStatusEnum.Open
                        }).ConfigureAwait(false);
                        links.Add(LinkIgnoringConflictAsync(objective.Id, voyage.Id));
                    }
                }

                await Task.WhenAll(links).ConfigureAwait(false);
                AssertEqual(baseline, ObjectiveService.ActiveVoyageLinkLockCount,
                    "Every per-objective link lock must be removed once no caller holds or awaits it.");

                async Task LinkIgnoringConflictAsync(string objectiveId, string voyageId)
                {
                    try
                    {
                        await objectives.LinkVoyageAsync(auth, objectiveId, voyageId).ConfigureAwait(false);
                    }
                    catch (ObjectiveAlreadyDispatchedException)
                    {
                        // The second concurrent link for one objective is refused by design.
                    }
                }
            });

            await RunTest("Objective dispatch admission persists until disposal and releases for the next holder", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService firstService = new ObjectiveService(testDb.Driver);
                ObjectiveService secondService = new ObjectiveService(testDb.Driver);
                AuthContext auth = AuthContext.Authenticated(
                    Armada.Core.Constants.DefaultTenantId,
                    Armada.Core.Constants.DefaultUserId,
                    false,
                    true,
                    "UnitTest");
                Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                {
                    TenantId = Armada.Core.Constants.DefaultTenantId,
                    UserId = Armada.Core.Constants.DefaultUserId,
                    Title = "Durable dispatch admission",
                    Status = ObjectiveStatusEnum.Scoped
                }).ConfigureAwait(false);

                string leaseName = ObjectiveService.BuildDispatchAdmissionLeaseName(auth.TenantId, objective.Id);
                await using (ObjectiveDispatchAdmission first = await firstService
                    .AcquireDispatchAdmissionAsync(auth, objective.Id).ConfigureAwait(false))
                {
                    CoordinationLease? storedLease = await testDb.Driver.CoordinationLeases
                        .ReadAsync(leaseName).ConfigureAwait(false);
                    AssertNotNull(storedLease, "Admission must persist a durable database lease.");
                    bool secondWon = await testDb.Driver.CoordinationLeases.TryAcquireAsync(
                        leaseName,
                        "second-holder",
                        TimeSpan.FromMinutes(1),
                        auth.TenantId).ConfigureAwait(false);
                    AssertFalse(secondWon, "A second process must not acquire the held objective admission.");
                }

                AssertNull(await testDb.Driver.CoordinationLeases.ReadAsync(leaseName).ConfigureAwait(false),
                    "Disposal must release the durable admission lease.");
                await using ObjectiveDispatchAdmission second = await secondService
                    .AcquireDispatchAdmissionAsync(auth, objective.Id).ConfigureAwait(false);
                AssertNotNull(second, "A second service instance must acquire after release.");
            });

            await RunTest("Objective dispatch admission names an active winner and releases its failed claim", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                AuthContext auth = AuthContext.Authenticated(
                    Armada.Core.Constants.DefaultTenantId,
                    Armada.Core.Constants.DefaultUserId,
                    false,
                    true,
                    "UnitTest");
                Voyage winner = await testDb.Driver.Voyages.CreateAsync(new Voyage("Admission winner")
                {
                    TenantId = auth.TenantId,
                    UserId = auth.UserId,
                    Status = VoyageStatusEnum.InProgress
                }).ConfigureAwait(false);
                Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                {
                    TenantId = auth.TenantId,
                    UserId = auth.UserId,
                    Title = "Already admitted",
                    Status = ObjectiveStatusEnum.InProgress,
                    VoyageIds = new List<string> { winner.Id }
                }).ConfigureAwait(false);

                ObjectiveAlreadyDispatchedException? failure = null;
                try
                {
                    await objectives.AcquireDispatchAdmissionAsync(auth, objective.Id).ConfigureAwait(false);
                }
                catch (ObjectiveAlreadyDispatchedException ex)
                {
                    failure = ex;
                }

                AssertNotNull(failure, "An active linked voyage must refuse admission.");
                AssertEqual(winner.Id, failure!.WinningVoyageId);
                string leaseName = ObjectiveService.BuildDispatchAdmissionLeaseName(auth.TenantId, objective.Id);
                AssertNull(await testDb.Driver.CoordinationLeases.ReadAsync(leaseName).ConfigureAwait(false),
                    "A refused admission must release its temporary lease.");
            });

            await RunTest("A terminal voyage does not prevent an intentional successor voyage", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                AuthContext auth = AuthContext.Authenticated(
                    Armada.Core.Constants.DefaultTenantId,
                    Armada.Core.Constants.DefaultUserId,
                    false,
                    true,
                    "UnitTest");

                foreach (VoyageStatusEnum terminal in new[]
                {
                    VoyageStatusEnum.Cancelled,
                    VoyageStatusEnum.Failed,
                    VoyageStatusEnum.Complete
                })
                {
                    Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                    {
                        TenantId = Armada.Core.Constants.DefaultTenantId,
                        UserId = Armada.Core.Constants.DefaultUserId,
                        Title = "Successor after " + terminal,
                        Status = ObjectiveStatusEnum.Scoped
                    }).ConfigureAwait(false);
                    Voyage ended = await testDb.Driver.Voyages.CreateAsync(new Voyage("Ended " + terminal)
                    {
                        TenantId = Armada.Core.Constants.DefaultTenantId,
                        UserId = Armada.Core.Constants.DefaultUserId,
                        Status = terminal
                    }).ConfigureAwait(false);
                    objective.VoyageIds.Add(ended.Id);
                    await testDb.Driver.Objectives.UpdateAsync(objective).ConfigureAwait(false);

                    Voyage successor = await testDb.Driver.Voyages.CreateAsync(new Voyage("Successor")
                    {
                        TenantId = Armada.Core.Constants.DefaultTenantId,
                        UserId = Armada.Core.Constants.DefaultUserId,
                        Status = VoyageStatusEnum.Open
                    }).ConfigureAwait(false);

                    Objective linked = await objectives.LinkVoyageAsync(auth, objective.Id, successor.Id).ConfigureAwait(false);
                    AssertTrue(linked.VoyageIds.Contains(successor.Id),
                        "A " + terminal + " voyage must not block the intentional successor.");
                }
            });

            await RunTest("An active voyage refuses a second link and names the winner", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                AuthContext auth = AuthContext.Authenticated(
                    Armada.Core.Constants.DefaultTenantId,
                    Armada.Core.Constants.DefaultUserId,
                    false,
                    true,
                    "UnitTest");

                Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                {
                    TenantId = Armada.Core.Constants.DefaultTenantId,
                    UserId = Armada.Core.Constants.DefaultUserId,
                    Title = "Active voyage blocks a second dispatch",
                    Status = ObjectiveStatusEnum.Scoped
                }).ConfigureAwait(false);
                Voyage winner = await testDb.Driver.Voyages.CreateAsync(new Voyage("Winning voyage")
                {
                    TenantId = Armada.Core.Constants.DefaultTenantId,
                    UserId = Armada.Core.Constants.DefaultUserId,
                    Status = VoyageStatusEnum.InProgress
                }).ConfigureAwait(false);
                objective.VoyageIds.Add(winner.Id);
                await testDb.Driver.Objectives.UpdateAsync(objective).ConfigureAwait(false);

                Voyage loser = await testDb.Driver.Voyages.CreateAsync(new Voyage("Duplicate dispatch")
                {
                    TenantId = Armada.Core.Constants.DefaultTenantId,
                    UserId = Armada.Core.Constants.DefaultUserId,
                    Status = VoyageStatusEnum.Open
                }).ConfigureAwait(false);

                try
                {
                    await objectives.LinkVoyageAsync(auth, objective.Id, loser.Id).ConfigureAwait(false);
                    AssertTrue(false, "Linking a second active voyage must be refused.");
                }
                catch (ObjectiveAlreadyDispatchedException ex)
                {
                    AssertEqual(winner.Id, ex.WinningVoyageId, "The refusal must identify the winning voyage.");
                }

                Objective stored = (await testDb.Driver.Objectives.ReadAsync(objective.Id).ConfigureAwait(false))!;
                AssertEqual(1, stored.VoyageIds.Count, "The duplicate voyage must not be linked.");
                AssertFalse(stored.VoyageIds.Contains(loser.Id), "The losing voyage stays out of the dispatch lineage.");
            });
        }

        private void AssertPreparationMigration(IEnumerable<SchemaMigration> migrations, int version, string provider)
        {
            SchemaMigration? migration = migrations.FirstOrDefault(item => item.Version == version);
            AssertNotNull(migration, provider + " must register objective preparation migration " + version + ".");
            AssertTrue(migration!.Statements.Any(statement => statement.Contains("preparation_json", StringComparison.OrdinalIgnoreCase)),
                provider + " objective preparation migration must add preparation_json.");
        }

        private static ObjectivePreparationClaim Claim(string id, ObjectivePreparationDependencyEnum dependsOn, DateTime verifiedUtc)
        {
            return new ObjectivePreparationClaim
            {
                Id = id,
                Kind = ObjectivePreparationClaimKindEnum.SourcePath,
                Text = "Prepared claim " + id,
                EvidenceLinks = new List<string> { "https://example.test/" + id },
                DependsOn = dependsOn,
                State = ObjectivePreparationClaimStateEnum.Verified,
                VerifiedUtc = verifiedUtc
            };
        }

        private static ObjectivePreparationClaim FindClaim(Objective objective, string id)
        {
            return objective.Preparation.Claims.Find(claim => claim.Id == id)
                ?? throw new InvalidOperationException("Expected preparation claim " + id + ".");
        }

        private static async Task SetObjectiveColumnAsync(TestDatabase testDb, string objectiveId, string column, string value)
        {
            using (SqliteConnection connection = new SqliteConnection(testDb.ConnectionString))
            {
                await connection.OpenAsync().ConfigureAwait(false);
                using (SqliteCommand command = connection.CreateCommand())
                {
                    command.CommandText = "UPDATE objectives SET " + column + " = @value WHERE id = @id;";
                    command.Parameters.AddWithValue("@value", value);
                    command.Parameters.AddWithValue("@id", objectiveId);
                    await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
            }
        }

        private static async Task SetTableColumnAsync(TestDatabase testDb, string table, string id, string column, string value)
        {
            using (SqliteConnection connection = new SqliteConnection(testDb.ConnectionString))
            {
                await connection.OpenAsync().ConfigureAwait(false);
                using (SqliteCommand command = connection.CreateCommand())
                {
                    command.CommandText = "UPDATE " + table + " SET " + column + " = @value WHERE id = @id;";
                    command.Parameters.AddWithValue("@value", value);
                    command.Parameters.AddWithValue("@id", id);
                    await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
            }
        }

        private static async Task<string?> ReadObjectiveColumnAsync(TestDatabase testDb, string objectiveId, string column)
        {
            using (SqliteConnection connection = new SqliteConnection(testDb.ConnectionString))
            {
                await connection.OpenAsync().ConfigureAwait(false);
                using (SqliteCommand command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT " + column + " FROM objectives WHERE id = @id;";
                    command.Parameters.AddWithValue("@id", objectiveId);
                    object? value = await command.ExecuteScalarAsync().ConfigureAwait(false);
                    return value == null || value == DBNull.Value ? null : value.ToString();
                }
            }
        }

        private static async Task<string?> CaptureInvalidOperationAsync(Func<Task> action)
        {
            try
            {
                await action().ConfigureAwait(false);
                return null;
            }
            catch (InvalidOperationException ex)
            {
                return ex.Message;
            }
        }

        /// <summary>One id-taking write field, the full id it should store, and how to read the stored value back.</summary>
        private sealed class AbbreviatedLinkCase
        {
            public string Field { get; }

            public bool IsList { get; }

            public string FullId { get; }

            public Func<object, string?> Stored { get; }

            public AbbreviatedLinkCase(string field, bool isList, string fullId, Func<object, string?> stored)
            {
                Field = field;
                IsList = isList;
                FullId = fullId;
                Stored = stored;
            }

            /// <summary>Tool arguments carrying the id in this field plus the given name and value pairs.</summary>
            public JsonElement Args(string id, params string[] namesAndValues)
            {
                Dictionary<string, object> args = new Dictionary<string, object>();
                for (int index = 0; index + 1 < namesAndValues.Length; index += 2) args[namesAndValues[index]] = namesAndValues[index + 1];
                args[Field] = IsList ? new List<string> { id } : (object)id;
                return JsonSerializer.SerializeToElement(args);
            }
        }

        /// <summary>One write tool call carrying abbreviated ids, and a check that the full ids were stored.</summary>
        private sealed class AbbreviatedWriteCase
        {
            public string Tool { get; }

            public string Field { get; }

            public JsonElement Args { get; }

            public Func<Task<bool>> Stored { get; }

            public AbbreviatedWriteCase(string tool, string field, JsonElement args, Func<Task<bool>> stored)
            {
                Tool = tool;
                Field = field;
                Args = args;
                Stored = stored;
            }
        }

        private static async Task EnsureTenantAndUserAsync(TestDatabase testDb, string tenantId, string userId)
        {
            TenantMetadata? existingTenant = await testDb.Driver.Tenants.ReadAsync(tenantId).ConfigureAwait(false);
            if (existingTenant == null)
            {
                await testDb.Driver.Tenants.CreateAsync(new TenantMetadata
                {
                    Id = tenantId,
                    Name = tenantId
                }).ConfigureAwait(false);
            }

            UserMaster? existingUser = await testDb.Driver.Users.ReadByIdAsync(userId).ConfigureAwait(false);
            if (existingUser == null)
            {
                await testDb.Driver.Users.CreateAsync(new UserMaster
                {
                    Id = userId,
                    TenantId = tenantId,
                    Email = userId + "@armada.test",
                    PasswordSha256 = UserMaster.ComputePasswordHash("password"),
                    IsTenantAdmin = true
                }).ConfigureAwait(false);
            }
        }

        private static Objective NotNull(Objective? objective)
        {
            if (objective == null) throw new InvalidOperationException("Expected objective to be present.");
            return objective;
        }

        private sealed class ToolInputSchema
        {
            public Dictionary<string, ToolSchemaProperty> Properties { get; set; } = new Dictionary<string, ToolSchemaProperty>();
        }

        private sealed class ToolSchemaProperty
        {
            public Dictionary<string, ToolSchemaProperty> Properties { get; set; } = new Dictionary<string, ToolSchemaProperty>();
        }

        private static Objective NewSnapshotObjective(string title)
        {
            return new Objective
            {
                TenantId = Armada.Core.Constants.DefaultTenantId,
                UserId = Armada.Core.Constants.DefaultUserId,
                Title = title,
                CreatedUtc = DateTime.UtcNow.AddMinutes(-10),
                LastUpdateUtc = DateTime.UtcNow.AddMinutes(-10)
            };
        }

        private static Objective CopyWithoutPipeline(Objective source)
        {
            Objective copy = JsonSerializer.Deserialize<Objective>(JsonSerializer.Serialize(source))!;
            copy.SuggestedPipelineId = null;
            return copy;
        }

        private static async Task SeedSnapshotAsync(TestDatabase testDb, Objective objective)
        {
            await testDb.Driver.Events.CreateAsync(new ArmadaEvent
            {
                TenantId = objective.TenantId,
                UserId = objective.UserId,
                EventType = "objective.snapshot",
                EntityType = "objective",
                EntityId = objective.Id,
                Message = objective.Title,
                Payload = JsonSerializer.Serialize(objective),
                CreatedUtc = objective.LastUpdateUtc
            }).ConfigureAwait(false);
        }
    }
}
