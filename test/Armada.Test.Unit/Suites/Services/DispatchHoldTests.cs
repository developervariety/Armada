namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Net.Sockets;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Server;
    using Armada.Server.Mcp;
    using Armada.Server.Mcp.Tools;
    using Armada.Server.Routes;
    using Armada.Server.WebSocket;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using TestResourcePressure = global::Test.Shared.Infrastructure.TestResourcePressure;
    using SyslogLogging;
    using WatsonWebserver;
    using WatsonWebserver.Core;

    /// <summary>
    /// Tests for the fleet-wide dispatch hold: state transitions, the admiral
    /// dispatch guard, and the armada_dispatch_hold tool including its
    /// state-change events.
    /// </summary>
    public class DispatchHoldTests : TestSuite
    {
        private static readonly JsonSerializerOptions _JsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        public override string Name => "DispatchHold";

        protected override async Task RunTestsAsync()
        {
            await RunTest("Engage snapshot and clear round-trips", () =>
            {
                DispatchHold hold = new DispatchHold();
                AssertNull(hold.Snapshot(), "a fresh hold must not be active");

                hold.Engage("rebuilding admiral", "session-a");
                DispatchHoldSnapshot? snap = hold.Snapshot();
                AssertNotNull(snap);
                AssertEqual("rebuilding admiral", snap!.Reason);
                AssertEqual("session-a", snap.SetBy);

                hold.Clear();
                AssertNull(hold.Snapshot(), "a cleared hold must not be active");
                return Task.CompletedTask;
            });

            await RunTest("An engaged hold survives a restart and refuses dispatch until cleared", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    (Func<JsonElement?, Task<object>> handler, _) = BuildToolHarness(testDb, new DispatchHold(testDb.Driver.DispatchHolds));
                    JsonElement engage = JsonSerializer.SerializeToElement(new { action = "engage", reason = "deploy under verification", setBy = "session-a" }, _JsonOpts);
                    await handler(engage).ConfigureAwait(false);

                    DispatchHold restarted = new DispatchHold(testDb.Driver.DispatchHolds);
                    AssertNull(restarted.Snapshot(), "a new instance holds nothing until it restores");
                    DispatchHoldSnapshot? restored = await restarted.RestoreAsync().ConfigureAwait(false);
                    AssertNotNull(restored, "the stored hold must be restored");
                    AssertEqual("deploy under verification", restored!.Reason);
                    AssertEqual("session-a", restored.SetBy);
                    Exception? refusal = Capture(() => restarted.ThrowIfActive());
                    AssertNotNull(refusal, "a restored hold must refuse dispatch");
                    AssertContains("deploy under verification", refusal!.Message);

                    (Func<JsonElement?, Task<object>> restartedHandler, _) = BuildToolHarness(testDb, restarted);
                    JsonElement clear = JsonSerializer.SerializeToElement(new { action = "clear" }, _JsonOpts);
                    await restartedHandler(clear).ConfigureAwait(false);

                    DispatchHold afterClear = new DispatchHold(testDb.Driver.DispatchHolds);
                    AssertNull(await afterClear.RestoreAsync().ConfigureAwait(false), "a cleared hold must not be restored");
                    afterClear.ThrowIfActive();
                }
            });

            await RunTest("RecordRestoredAsync records one dispatch.hold_restored event naming the reason and the setter", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    await DispatchHoldEvents.RecordRestoredAsync(testDb.Driver, new DispatchHoldSnapshot { Reason = "deploy under verification", SetBy = "session-a" }).ConfigureAwait(false);
                    List<ArmadaEvent> events = await testDb.Driver.Events.EnumerateByTypeAsync(DispatchHoldEvents.RestoredEventType, 10).ConfigureAwait(false);
                    AssertEqual(1, events.Count);
                    AssertEqual("dispatch.hold_restored", events[0].EventType);
                    AssertContains("restored", events[0].Message);
                    AssertContains("deploy under verification", events[0].Message);
                    AssertContains("session-a", events[0].Message);
                }
            });

            await RunTest("ThrowIfActive names the holder reason and recovery action", () =>
            {
                DispatchHold hold = new DispatchHold();
                hold.ThrowIfActive();

                hold.Engage("schema migration", "session-b");
                Exception? captured = Capture(() => hold.ThrowIfActive());
                AssertNotNull(captured, "an active hold must refuse dispatch");
                AssertTrue(captured is InvalidOperationException, "the refusal must be an InvalidOperationException");
                AssertContains("Dispatch hold active", captured!.Message);
                AssertContains("schema migration", captured.Message);
                AssertContains("session-b", captured.Message);
                AssertContains("armada_dispatch_hold", captured.Message);

                hold.Clear();
                hold.ThrowIfActive();
                return Task.CompletedTask;
            });

            await RunTest("Engage requires a reason and a named session", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    (Func<JsonElement?, Task<object>> handler, _) = BuildToolHarness(testDb);

                    JsonElement missingReason = JsonSerializer.SerializeToElement(new { action = "engage", setBy = "s" }, _JsonOpts);
                    object result = await handler(missingReason).ConfigureAwait(false);
                    AssertContains("reason is required", JsonSerializer.Serialize(result));

                    JsonElement missingSetBy = JsonSerializer.SerializeToElement(new { action = "engage", reason = "r" }, _JsonOpts);
                    result = await handler(missingSetBy).ConfigureAwait(false);
                    AssertContains("setBy is required", JsonSerializer.Serialize(result));
                }
            });

            await RunTest("Engage and clear record events naming the setter and the authenticated clearer, and status reports the hold until cleared", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    (Func<JsonElement?, Task<object>> handler, DispatchHold hold) = BuildToolHarness(testDb, authenticated: true);

                    JsonElement engage = JsonSerializer.SerializeToElement(new { action = "engage", reason = "redeploy", setBy = "session-a" }, _JsonOpts);
                    object result = await handler(engage).ConfigureAwait(false);
                    string resultJson = JsonSerializer.Serialize(result);
                    AssertContains("\"Active\":true", resultJson);

                    List<ArmadaEvent> engaged = await testDb.Driver.Events.EnumerateByTypeAsync(DispatchHoldEvents.EngagedEventType, 10).ConfigureAwait(false);
                    AssertEqual(1, engaged.Count, "engage records exactly one event");
                    AssertContains("redeploy", engaged[0].Message);
                    AssertContains("session-a", engaged[0].Message);

                    JsonElement status = JsonSerializer.SerializeToElement(new { action = "status" }, _JsonOpts);
                    result = await handler(status).ConfigureAwait(false);
                    AssertContains("\"Active\":true", JsonSerializer.Serialize(result));
                    AssertNotNull(hold.Snapshot());
                    AssertEqual(0, (await testDb.Driver.Events.EnumerateByTypeAsync(DispatchHoldEvents.ClearedEventType, 10).ConfigureAwait(false)).Count, "status records nothing");

                    JsonElement clear = JsonSerializer.SerializeToElement(new { action = "clear" }, _JsonOpts);
                    await handler(clear).ConfigureAwait(false);
                    await handler(clear).ConfigureAwait(false);

                    List<ArmadaEvent> cleared = await testDb.Driver.Events.EnumerateByTypeAsync(DispatchHoldEvents.ClearedEventType, 10).ConfigureAwait(false);
                    AssertEqual(1, cleared.Count, "clearing an active hold records one event; clearing an inactive hold records none");
                    AssertContains("Test operator", cleared[0].Message, "the event names the authenticated clearer");
                    AssertContains("redeploy", cleared[0].Message);
                    AssertNull(hold.Snapshot());
                }
            });

            await RunSharedHoldTestAsync();
            await RunEntryPointComparisonTestAsync();
            await RunVesselHoldTestsAsync();
            await RunVesselHoldEntryPointTestAsync();
            await RunCrossTenantVesselHoldTestAsync();
        }

        private async Task RunCrossTenantVesselHoldTestAsync()
        {
            await RunTest("A caller from another tenant dispatching to a held vessel is told vessel_not_found and never sees the hold", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;
                    DispatchHold hold = new DispatchHold();
                    AdmiralService admiral = BuildAdmiral(testDb, logging, hold, 100);
                    ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                    AuthContext owner = McpTestCaller.Operator;
                    AuthContext otherTenant = AuthContext.Authenticated("ten_hold_other", "usr_hold_other", false, true, "UnitTest");

                    Vessel held = await testDb.Driver.Vessels.CreateAsync(new Vessel
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        Name = "vh-xt-held",
                        RepoUrl = "https://git.example.com/vh-xt-held.git",
                        DefaultBranch = "main"
                    });
                    await TestDatabaseHelper.SeedEligibleDispatchCaptainAsync(testDb, held, "Worker", "TestEngineer", "Judge", "Linter").ConfigureAwait(false);
                    await hold.EngageVesselAsync(held.Id, "consumer gap open", "session-hold");

                    VoyageDispatchService service = new VoyageDispatchService(testDb.Driver, admiral, logging, null, objectives);

                    SharedVoyageDispatchRequest Request(AuthContext caller)
                    {
                        return new SharedVoyageDispatchRequest
                        {
                            Title = "cross tenant hold",
                            VesselId = held.Id,
                            CodeContextMode = "off",
                            ObjectiveAuthContext = caller,
                            Missions = new List<MissionDescription> { new MissionDescription("only", "d") }
                        };
                    }

                    void AssertHidden(string surface, int statusCode, string body)
                    {
                        AssertEqual(404, statusCode, surface + " answers 404 for another tenant's held vessel: " + body);
                        AssertContains("vessel_not_found", body, surface + " names vessel_not_found");
                        AssertFalse(body.Contains("hold_active", StringComparison.Ordinal), surface + " does not reveal the hold: " + body);
                        AssertFalse(body.Contains("consumer gap open", StringComparison.Ordinal), surface + " does not reveal the hold reason: " + body);
                        AssertFalse(body.Contains("session-hold", StringComparison.Ordinal), surface + " does not reveal the holder: " + body);
                    }

                    int voyagesBefore = (await testDb.Driver.Voyages.EnumerateAsync()).Count;

                    VoyageDispatchResult? preconditions = await service.ValidatePreconditionsAsync(Request(otherTenant));
                    AssertNotNull(preconditions, "the preconditions refuse another tenant's vessel");
                    AssertHidden("VoyageDispatchService preconditions", preconditions!.StatusCode, JsonSerializer.Serialize(preconditions.Value));

                    VoyageDispatchResult dispatched = await service.DispatchAsync(Request(otherTenant));
                    AssertHidden("VoyageDispatchService dispatch", dispatched.StatusCode, JsonSerializer.Serialize(dispatched.Value));

                    using (VoyageRouteHost voyageRest = VoyageRouteHost.Start(testDb, admiral, objectives, logging, otherTenant))
                    {
                        string body = JsonSerializer.Serialize(new
                        {
                            Title = "cross tenant hold rest",
                            VesselId = held.Id,
                            CodeContextMode = "off",
                            Missions = new[] { new { Title = "only", Description = "d" } }
                        });
                        using (StringContent content = new StringContent(body, Encoding.UTF8, "application/json"))
                        using (HttpResponseMessage response = await voyageRest.Client.PostAsync("api/v1/voyages", content))
                        {
                            AssertHidden("rest POST /api/v1/voyages", (int)response.StatusCode, await response.Content.ReadAsStringAsync());
                        }
                    }

                    AssertEqual(voyagesBefore, (await testDb.Driver.Voyages.EnumerateAsync()).Count, "no voyage is written for another tenant's vessel");

                    // The vessel's own tenant still sees the hold by name, so the refusal above is the scope, not a cleared hold.
                    VoyageDispatchResult? ownerRefused = await service.ValidatePreconditionsAsync(Request(owner));
                    AssertNotNull(ownerRefused, "the owning tenant is refused while the vessel is held");
                    string ownerBody = JsonSerializer.Serialize(ownerRefused!.Value);
                    AssertEqual(409, ownerRefused.StatusCode, "the owning tenant receives the hold conflict: " + ownerBody);
                    AssertContains(DispatchHoldActiveException.VesselReasonCode, ownerBody, "the owning tenant sees the vessel hold code");
                    AssertContains("consumer gap open", ownerBody, "the owning tenant sees the hold reason");
                }
            });
        }

        private async Task RunSharedHoldTestAsync()
        {
            await RunTest("One hold refuses operator, scheduler and autonomous rescue dispatch, and all resume after clear", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;
                    DispatchHold hold = new DispatchHold();
                    AdmiralService admiral = BuildAdmiral(testDb, logging, hold, 10);

                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        Name = "held-vessel",
                        RepoUrl = "https://git.example.com/held.git",
                        DefaultBranch = "main"
                    });
                    await TestDatabaseHelper.SeedEligibleDispatchCaptainAsync(testDb, vessel, "Worker", "TestEngineer", "Judge", "Linter").ConfigureAwait(false);
                    Vessel operatorVessel = await testDb.Driver.Vessels.CreateAsync(new Vessel
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        Name = "held-operator-vessel",
                        RepoUrl = "https://git.example.com/held-operator.git",
                        DefaultBranch = "main"
                    });
                    Vessel schedulerVessel = await testDb.Driver.Vessels.CreateAsync(new Vessel
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        Name = "held-scheduler-vessel",
                        RepoUrl = "https://git.example.com/held-scheduler.git",
                        DefaultBranch = "main"
                    });

                    Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        Title = "Held objective",
                        Status = ObjectiveStatusEnum.Scoped,
                        AutoDispatchEnabled = true,
                        VesselIds = new List<string> { schedulerVessel.Id }
                    });

                    Voyage parent = await testDb.Driver.Voyages.CreateAsync(new Voyage("Parent voyage", "pipeline")
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        Status = VoyageStatusEnum.Failed
                    });
                    Mission failed = await testDb.Driver.Missions.CreateAsync(new Mission
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        VesselId = vessel.Id,
                        VoyageId = parent.Id,
                        Persona = "Worker",
                        Title = "Failed worker",
                        Description = "Original mission description",
                        Status = MissionStatusEnum.Failed,
                        FailureReason = "DoD gate failed: classification=TestFail; unit-test command exited 1",
                        CommitHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                        CompletedUtc = DateTime.UtcNow.AddMinutes(-1),
                        LastUpdateUtc = DateTime.UtcNow.AddMinutes(-1)
                    });

                    ArmadaSettings schedulerSettings = new ArmadaSettings
                    {
                        AutonomousObjectiveScheduler = new AutonomousObjectiveSchedulerSettings
                        {
                            Enabled = true,
                            IntervalMinutes = 1,
                            MaxConcurrentVoyages = 3
                        }
                    };
                    IncidentService incidents = new IncidentService(testDb.Driver);
                    RunbookService runbooks = new RunbookService(testDb.Driver, logging);
                    AutonomousRecoveryOrchestrator orchestrator = new AutonomousRecoveryOrchestrator(
                        testDb.Driver, admiral, incidents, runbooks, new ArmadaSettings(), logging,
                        null, null, null, null, null, null, null, null, hold);

                    hold.Engage("redeploy window", "session-hold");

                    Exception? operatorRefusal = await CaptureAsync(() => admiral.DispatchMissionAsync(
                        new Mission { Title = "operator", VesselId = operatorVessel.Id }));
                    AssertTrue(operatorRefusal is DispatchHoldActiveException, "operator dispatch must be refused by the hold");

                    AutonomousObjectiveScheduler heldScheduler = BuildScheduler(testDb, admiral, schedulerSettings, logging, hold);
                    await heldScheduler.SweepAsync();
                    AssertEqual("dispatch_hold", heldScheduler.LastSkipReason, "the scheduler names the hold");

                    await orchestrator.HandleMissionOutcomeAsync(failed, false);
                    await orchestrator.SweepAsync();

                    List<Voyage> heldVoyages = await testDb.Driver.Voyages.EnumerateAsync();
                    AssertEqual(1, heldVoyages.Count, "no voyage may be created while held, not even one cancelled at once; found: "
                        + String.Join(", ", heldVoyages.Select(v => v.Title + "/" + v.Status)));
                    List<Mission> heldRescues = (await testDb.Driver.Missions.EnumerateByVesselAsync(vessel.Id))
                        .Where(m => m.ParentMissionId == failed.Id).ToList();
                    AssertEqual(0, heldRescues.Count, "no rescue mission may exist while held");

                    AuthContext auth = AuthContext.Authenticated(Constants.DefaultTenantId, Constants.DefaultUserId, false, true, "UnitTest");
                    EnumerationResult<Incident> incidentPage = await incidents.EnumerateAsync(auth, new IncidentQuery
                    {
                        MissionId = failed.Id,
                        PageNumber = 1,
                        PageSize = 10
                    });
                    AssertEqual(1, incidentPage.Objects.Count, "the refused rescue is recorded on one incident");
                    string notes = incidentPage.Objects[0].RecoveryNotes ?? String.Empty;
                    AssertContains("dispatch_hold", notes, "the refusal is named on the incident");
                    AssertContains("redeploy window", notes, "the note carries the hold reason");
                    AssertEqual(1, CountOccurrences(notes, "dispatch_hold"), "repeat sweeps under one hold record the refusal once");

                    Mission? heldOriginal = await testDb.Driver.Missions.ReadAsync(failed.Id);
                    AssertEqual(0, heldOriginal!.RecoveryAttempts, "a refused rescue spends no recovery budget");

                    hold.Clear();

                    Mission operatorMission = await admiral.DispatchMissionAsync(new Mission { Title = "operator", VesselId = operatorVessel.Id });
                    AssertStartsWith("msn_", operatorMission.Id);

                    AutonomousObjectiveScheduler clearScheduler = BuildScheduler(testDb, admiral, schedulerSettings, logging, hold);
                    await clearScheduler.SweepAsync();
                    Objective? dispatchedObjective = await testDb.Driver.Objectives.ReadAsync(objective.Id);
                    AssertTrue(dispatchedObjective!.VoyageIds.Count == 1,
                        "the scheduler dispatches after clear; skip=" + clearScheduler.LastSkipReason + " summary=" + clearScheduler.LastResultSummary);

                    await orchestrator.SweepAsync();
                    List<Mission> rescues = (await testDb.Driver.Missions.EnumerateByVesselAsync(vessel.Id))
                        .Where(m => m.ParentMissionId == failed.Id).ToList();
                    AssertEqual(1, rescues.Count, "the deferred rescue is dispatched on the first sweep after clear");
                    AssertTrue(!String.IsNullOrEmpty(rescues[0].VoyageId) && rescues[0].VoyageId != parent.Id,
                        "the rescue runs in its own rescue voyage");
                }
            });
        }

        private async Task RunVesselHoldTestsAsync()
        {
            await RunTest("A vessel hold survives a restart and is stored, engaged and cleared apart from the fleet hold", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    DispatchHold first = new DispatchHold(testDb.Driver.DispatchHolds);
                    await first.EngageVesselAsync("vsl_held", "consumer gap open", "session-a");
                    await first.EngageVesselAsync("vsl_second", "second reason", "session-b");
                    await first.EngageAsync("redeploy window", "session-c");
                    await first.ClearAsync();
                    await first.ClearVesselAsync("vsl_second");

                    DispatchHold restarted = new DispatchHold(testDb.Driver.DispatchHolds);
                    AssertNull(await restarted.RestoreAsync(), "clearing the fleet hold leaves no fleet hold");
                    List<DispatchHoldSnapshot> vessels = restarted.VesselHolds();
                    AssertEqual(1, vessels.Count, "only the vessel hold still engaged is restored; clearing the fleet hold or another vessel leaves it");
                    AssertEqual("vsl_held", vessels[0].VesselId);
                    AssertEqual("consumer gap open", vessels[0].Reason);
                    AssertEqual("session-a", vessels[0].SetBy);

                    Exception? held = Capture(() => restarted.ThrowIfActive("vsl_held"));
                    AssertTrue(held is DispatchHoldActiveException, "the restored vessel hold refuses its vessel");
                    AssertEqual(DispatchHoldActiveException.VesselReasonCode, ((DispatchHoldActiveException)held!).Code);
                    AssertStartsWith(DispatchHoldActiveException.VesselReasonCode, held.Message);
                    AssertContains("consumer gap open", held.Message);
                    AssertNull(Capture(() => restarted.ThrowIfActive("vsl_second")), "a cleared vessel is not held");
                    AssertNull(Capture(() => restarted.ThrowIfActive()), "a vessel hold does not hold the fleet");

                    await restarted.EngageAsync("second window", "session-c");
                    await restarted.ClearVesselAsync("vsl_held");
                    DispatchHold again = new DispatchHold(testDb.Driver.DispatchHolds);
                    DispatchHoldSnapshot? fleet = await again.RestoreAsync();
                    AssertNotNull(fleet, "clearing a vessel hold leaves the fleet hold");
                    AssertEqual("second window", fleet!.Reason);
                    AssertEqual(0, again.VesselHolds().Count);
                }
            });

            await RunTest("armada_vessel_hold engages, reports and clears one vessel and records events", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        Name = "tool-held",
                        RepoUrl = "https://git.example.com/tool-held.git",
                        DefaultBranch = "main"
                    });
                    DispatchHold hold = new DispatchHold(testDb.Driver.DispatchHolds);
                    Func<JsonElement?, Task<object>>? handler = null;
                    McpDispatchHoldTools.Register((name, _, _, h) => { if (name == "armada_vessel_hold") handler = h; }, testDb.Driver, hold);
                    AssertNotNull(handler, "armada_vessel_hold must be registered");

                    string missing = JsonSerializer.Serialize(await handler!(JsonSerializer.SerializeToElement(new { action = "engage", vesselId = "vsl_absent", reason = "x", setBy = "s" })), _JsonOpts);
                    AssertContains("not found", missing, "an unknown vessel is refused");
                    AssertEqual(0, hold.VesselHolds().Count);

                    await handler(JsonSerializer.SerializeToElement(new { action = "engage", vesselId = vessel.Id, reason = "consumer gap open", setBy = "session-a" }));
                    string status = JsonSerializer.Serialize(await handler(JsonSerializer.SerializeToElement(new { action = "status", vesselId = vessel.Id })), _JsonOpts);
                    AssertContains("\"active\":true", status);
                    AssertContains("consumer gap open", status);
                    AssertNull(hold.Snapshot(), "a vessel hold engages no fleet hold");

                    string cleared = JsonSerializer.Serialize(await handler(JsonSerializer.SerializeToElement(new { action = "clear", vesselId = vessel.Id })), _JsonOpts);
                    AssertContains("\"cleared\":true", cleared);
                    AssertNull(hold.VesselSnapshot(vessel.Id));

                    List<ArmadaEvent> events = await testDb.Driver.Events.EnumerateRecentAsync(50);
                    AssertEqual(1, events.Count(e => e.EventType == DispatchHoldEvents.VesselEngagedEventType && e.VesselId == vessel.Id), "one engaged event names the vessel");
                    AssertEqual(1, events.Count(e => e.EventType == DispatchHoldEvents.VesselClearedEventType && e.VesselId == vessel.Id), "one cleared event names the vessel");
                }
            });

            await RunTest("A vessel hold refuses operator, planning, scheduler and rescue dispatch for its vessel only, and all resume after clear", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;
                    DispatchHold hold = new DispatchHold();
                    AdmiralService admiral = BuildAdmiral(testDb, logging, hold, 10);

                    async Task<Vessel> VesselAsync(string name)
                    {
                        return await testDb.Driver.Vessels.CreateAsync(new Vessel
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId,
                            Name = name,
                            RepoUrl = "https://git.example.com/" + name + ".git",
                            DefaultBranch = "main"
                        });
                    }

                    Vessel held = await VesselAsync("vh-held");
                    await TestDatabaseHelper.SeedEligibleDispatchCaptainAsync(testDb, held, "Worker", "TestEngineer", "Judge", "Linter").ConfigureAwait(false);
                    Vessel other = await VesselAsync("vh-other");
                    // The rescue has its own held vessel: the admiral admits one active voyage per vessel, so a rescue
                    // sharing a vessel with the scheduler's voyage would wait for that voyage, not for the hold.
                    Vessel heldRescue = await VesselAsync("vh-held-rescue");
                    await TestDatabaseHelper.SeedEligibleDispatchCaptainAsync(testDb, heldRescue, "Worker", "TestEngineer", "Judge", "Linter").ConfigureAwait(false);

                    Objective heldObjective = await testDb.Driver.Objectives.CreateAsync(new Objective
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        Title = "Held vessel objective",
                        Status = ObjectiveStatusEnum.Scoped,
                        AutoDispatchEnabled = true,
                        VesselIds = new List<string> { held.Id }
                    });
                    Objective otherObjective = await testDb.Driver.Objectives.CreateAsync(new Objective
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        Title = "Other vessel objective",
                        Status = ObjectiveStatusEnum.Scoped,
                        AutoDispatchEnabled = true,
                        VesselIds = new List<string> { other.Id }
                    });
                    Voyage parent = await testDb.Driver.Voyages.CreateAsync(new Voyage("Parent voyage", "pipeline")
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        Status = VoyageStatusEnum.Failed
                    });
                    Mission failed = await testDb.Driver.Missions.CreateAsync(new Mission
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        VesselId = heldRescue.Id,
                        VoyageId = parent.Id,
                        Persona = "Worker",
                        Title = "Failed worker",
                        Description = "Original mission description",
                        Status = MissionStatusEnum.Failed,
                        FailureReason = "DoD gate failed: classification=TestFail; unit-test command exited 1",
                        CommitHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                        CompletedUtc = DateTime.UtcNow.AddMinutes(-1),
                        LastUpdateUtc = DateTime.UtcNow.AddMinutes(-1)
                    });
                    PlanningSession planningSession = await testDb.Driver.PlanningSessions.CreateAsync(new PlanningSession
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        VesselId = held.Id,
                        Title = "Held planning",
                        Status = PlanningSessionStatusEnum.Active
                    });
                    await testDb.Driver.PlanningSessionMessages.CreateAsync(new PlanningSessionMessage
                    {
                        PlanningSessionId = planningSession.Id,
                        Role = "Assistant",
                        Sequence = 1,
                        Content = "Implement the planned change."
                    });
                    string planningRoot = Path.Combine(Path.GetTempPath(), "armada_vessel_hold_planning_" + Guid.NewGuid().ToString("N"));
                    ArmadaSettings planningSettings = new ArmadaSettings
                    {
                        DataDirectory = planningRoot,
                        DatabasePath = Path.Combine(planningRoot, "unused.db"),
                        LogDirectory = Path.Combine(planningRoot, "logs"),
                        DocksDirectory = Path.Combine(planningRoot, "docks"),
                        ReposDirectory = Path.Combine(planningRoot, "repos")
                    };
                    planningSettings.InitializeDirectories();
                    PlanningSessionCoordinator planning = new PlanningSessionCoordinator(
                        logging,
                        testDb.Driver,
                        planningSettings,
                        new DockService(logging, testDb.Driver, planningSettings, new GitService(logging)),
                        admiral,
                        new Armada.Runtimes.AgentRuntimeFactory(logging),
                        (a, b, c, d, e, f, g, h) => Task.CompletedTask,
                        null,
                        new ObjectiveService(testDb.Driver));

                    ArmadaSettings schedulerSettings = new ArmadaSettings
                    {
                        AutonomousObjectiveScheduler = new AutonomousObjectiveSchedulerSettings
                        {
                            Enabled = true,
                            IntervalMinutes = 1,
                            MaxConcurrentVoyages = 10
                        }
                    };
                    IncidentService incidents = new IncidentService(testDb.Driver);
                    AutonomousRecoveryOrchestrator orchestrator = new AutonomousRecoveryOrchestrator(
                        testDb.Driver, admiral, incidents, new RunbookService(testDb.Driver, logging), new ArmadaSettings(), logging,
                        null, null, null, null, null, null, null, null, hold);

                    await hold.EngageVesselAsync(held.Id, "consumer gap open", "session-hold");
                    await hold.EngageVesselAsync(heldRescue.Id, "consumer gap open", "session-hold");

                    Exception? operatorRefusal = await CaptureAsync(() => admiral.DispatchMissionAsync(new Mission { Title = "operator", VesselId = held.Id }));
                    AssertTrue(operatorRefusal is DispatchHoldActiveException, "operator dispatch to the held vessel is refused");
                    AssertStartsWith(DispatchHoldActiveException.VesselReasonCode, operatorRefusal!.Message);
                    Mission otherMission = await admiral.DispatchMissionAsync(new Mission { Title = "operator", VesselId = other.Id });
                    AssertStartsWith("msn_", otherMission.Id, "operator dispatch to another vessel is admitted");

                    Exception? planningRefusal = await CaptureAsync(() => planning.DispatchAsync(planningSession, new PlanningSessionDispatchRequest { Title = "held planning" }));
                    AssertTrue(planningRefusal is DispatchHoldActiveException, "planning dispatch for the held vessel is refused; got " + planningRefusal?.GetType().Name);

                    AutonomousObjectiveScheduler heldScheduler = BuildScheduler(testDb, admiral, schedulerSettings, logging, hold);
                    await heldScheduler.SweepAsync();
                    AssertEqual(0, (await testDb.Driver.Objectives.ReadAsync(heldObjective.Id))!.VoyageIds.Count, "the scheduler admits nothing on the held vessel");
                    AssertEqual(1, (await testDb.Driver.Objectives.ReadAsync(otherObjective.Id))!.VoyageIds.Count,
                        "the scheduler still dispatches another vessel; skip=" + heldScheduler.LastSkipReason + " summary=" + heldScheduler.LastResultSummary);
                    ObjectiveSchedulerSkippedObjective? heldSkip = heldScheduler.LastSweepSkippedObjectives.FirstOrDefault(skip => skip.ObjectiveId == heldObjective.Id);
                    AssertNotNull(heldSkip, "the sweep lists the held vessel's objective as skipped");
                    AssertEqual("vessel_hold", heldSkip!.Reason, "the skip names the vessel hold");
                    AssertContains("consumer gap open", heldSkip.Detail ?? String.Empty, "the skip carries the hold reason");
                    AssertTrue(heldScheduler.LastSweepSkippedObjectives.All(skip => skip.ObjectiveId != otherObjective.Id), "the other vessel's objective is not skipped");

                    await orchestrator.HandleMissionOutcomeAsync(failed, false);
                    await orchestrator.SweepAsync();
                    await orchestrator.SweepAsync();
                    List<Mission> heldRescues = (await testDb.Driver.Missions.EnumerateByVesselAsync(heldRescue.Id)).Where(m => m.ParentMissionId == failed.Id).ToList();
                    AssertEqual(0, heldRescues.Count, "no rescue is dispatched for the held vessel");
                    AuthContext auth = AuthContext.Authenticated(Constants.DefaultTenantId, Constants.DefaultUserId, false, true, "UnitTest");
                    EnumerationResult<Incident> incidentPage = await incidents.EnumerateAsync(auth, new IncidentQuery { MissionId = failed.Id, PageNumber = 1, PageSize = 10 });
                    AssertEqual(1, incidentPage.Objects.Count);
                    string notes = incidentPage.Objects[0].RecoveryNotes ?? String.Empty;
                    AssertEqual(1, CountOccurrences(notes, "vessel_hold on " + heldRescue.Id), "repeat sweeps under one vessel hold record the deferral once; notes: " + notes);
                    AssertEqual(0, (await testDb.Driver.Missions.ReadAsync(failed.Id))!.RecoveryAttempts, "a deferred rescue spends no recovery budget");

                    await hold.ClearVesselAsync(held.Id);
                    await orchestrator.SweepAsync();
                    AssertEqual(0, (await testDb.Driver.Missions.EnumerateByVesselAsync(heldRescue.Id)).Count(m => m.ParentMissionId == failed.Id),
                        "clearing another vessel's hold does not release this vessel's deferred rescue");
                    await hold.ClearVesselAsync(heldRescue.Id);

                    Mission heldMission = await admiral.DispatchMissionAsync(new Mission { Title = "operator", VesselId = held.Id });
                    AssertStartsWith("msn_", heldMission.Id, "operator dispatch resumes after clear");
                    AutonomousObjectiveScheduler clearScheduler = BuildScheduler(testDb, admiral, schedulerSettings, logging, hold);
                    await clearScheduler.SweepAsync();
                    AssertEqual(1, (await testDb.Driver.Objectives.ReadAsync(heldObjective.Id))!.VoyageIds.Count,
                        "the scheduler dispatches the held vessel after clear; skip=" + clearScheduler.LastSkipReason);
                    await orchestrator.SweepAsync();
                    List<Mission> rescues = (await testDb.Driver.Missions.EnumerateByVesselAsync(heldRescue.Id)).Where(m => m.ParentMissionId == failed.Id).ToList();
                    AssertEqual(1, rescues.Count, "the deferred rescue is dispatched on the first sweep after its vessel's hold clears");
                }
            });
        }

        private async Task RunVesselHoldEntryPointTestAsync()
        {
            await RunTest("A vessel hold refuses voyage dispatch and mission create at every entry point by name before anything is written, and the same call for another vessel is admitted", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;
                    DispatchHold hold = new DispatchHold();
                    AdmiralService admiral = BuildAdmiral(testDb, logging, hold, 100);
                    AuthContext operatorCaller = McpTestCaller.Operator;
                    ObjectiveService objectives = new ObjectiveService(testDb.Driver);

                    async Task<Vessel> VesselAsync(string name)
                    {
                        Vessel created = await testDb.Driver.Vessels.CreateAsync(new Vessel
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId,
                            Name = name,
                            RepoUrl = "https://git.example.com/" + name + ".git",
                            DefaultBranch = "main"
                        });
                        await TestDatabaseHelper.SeedEligibleDispatchCaptainAsync(testDb, created, "Worker", "TestEngineer", "Judge", "Linter").ConfigureAwait(false);
                        return created;
                    }

                    Vessel held = await VesselAsync("vh-ep-held");
                    await hold.EngageVesselAsync(held.Id, "consumer gap open", "session-hold");

                    LongRunningJobService jobs = new LongRunningJobService();
                    Func<JsonElement?, Task<object>>? mcpDispatch = null;
                    McpVoyageTools.Register(
                        (name, _, _, handler) => { if (name == "armada_dispatch") mcpDispatch = McpTestCaller.Wrap(handler); },
                        testDb.Driver, admiral, null, null, logging, null, objectives, jobs);
                    AssertNotNull(mcpDispatch, "armada_dispatch must be registered");
                    Func<JsonElement?, Task<object>>? mcpCreateMission = null;
                    McpMissionTools.Register(
                        (name, _, _, handler) => { if (name == "armada_create_mission") mcpCreateMission = McpTestCaller.Wrap(handler); },
                        testDb.Driver, admiral, null, null);
                    AssertNotNull(mcpCreateMission, "armada_create_mission must be registered");
                    WebSocketCommandHandler ws = new WebSocketCommandHandler(admiral, testDb.Driver, null!, null, null, null,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, _ => { }, _ => { });
                    VoyageDispatchService service = new VoyageDispatchService(testDb.Driver, admiral, logging, null, objectives);

                    SharedVoyageDispatchRequest Request(Vessel vessel, bool aliased)
                    {
                        return new SharedVoyageDispatchRequest
                        {
                            Title = "vessel hold " + vessel.Name,
                            VesselId = vessel.Id,
                            CodeContextMode = "off",
                            ObjectiveAuthContext = operatorCaller,
                            Missions = aliased
                                ? new List<MissionDescription>
                                {
                                    new MissionDescription("second", "d2") { Alias = "B", DependsOnMissionAlias = "A" },
                                    new MissionDescription("first", "d1") { Alias = "A" }
                                }
                                : new List<MissionDescription> { new MissionDescription("only", "d") }
                        };
                    }

                    async Task<string> McpDispatchAsync(Vessel vessel, bool aliased)
                    {
                        object[] missions = aliased
                            ? new object[]
                            {
                                new { title = "second", description = "d2", alias = "B", dependsOnMissionAlias = "A" },
                                new { title = "first", description = "d1", alias = "A" }
                            }
                            : new object[] { new { title = "only", description = "d" } };
                        object result = await mcpDispatch!(JsonSerializer.SerializeToElement(new
                        {
                            title = "vessel hold mcp " + vessel.Name,
                            vesselId = vessel.Id,
                            codeContextMode = "off",
                            missions = missions
                        }));
                        string json = JsonSerializer.Serialize(result);
                        LongRunningJob? accepted = JsonSerializer.Deserialize<LongRunningJob>(json);
                        if (accepted == null || String.IsNullOrEmpty(accepted.JobId)) return json;

                        // An accepted job: follow it to its end so the outcome counts what it created.
                        DateTime deadline = DateTime.UtcNow.AddSeconds(20);
                        while (DateTime.UtcNow < deadline)
                        {
                            if (jobs.TryGetStatus(accepted.JobId, out LongRunningJob? status) && status != null
                                && status.Status != LongRunningJobStatusEnum.Accepted && status.Status != LongRunningJobStatusEnum.Running)
                                return json + " -> " + status.Status + " " + status.FailureMessage + " " + JsonSerializer.Serialize(status.Result);
                            await Task.Delay(25);
                        }
                        return json + " -> still unfinished after 20 s";
                    }

                    async Task<string> WsAsync(string action, object data)
                    {
                        string raw = JsonSerializer.Serialize(new { Route = "command", action = action, data = data });
                        object result = await ws.HandleCommandAsync(action, new WebSocketCommand { Action = action }, raw, operatorCaller);
                        return JsonSerializer.Serialize(result);
                    }

                    using (VoyageRouteHost voyageRest = VoyageRouteHost.Start(testDb, admiral, objectives, logging, operatorCaller))
                    using (MissionRouteHost missionRest = MissionRouteHost.Start(testDb, admiral, logging, operatorCaller))
                    {
                        async Task<string> PostAsync(HttpClient client, string path, object body)
                        {
                            using (StringContent content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"))
                            using (HttpResponseMessage response = await client.PostAsync(path, content))
                            {
                                return "HTTP " + (int)response.StatusCode + " " + await response.Content.ReadAsStringAsync();
                            }
                        }

                        List<KeyValuePair<string, Func<Vessel, Task<string>>>> entryPoints = new List<KeyValuePair<string, Func<Vessel, Task<string>>>>
                        {
                            new KeyValuePair<string, Func<Vessel, Task<string>>>("VoyageDispatchService preconditions", async vessel =>
                            {
                                VoyageDispatchResult? refused = await service.ValidatePreconditionsAsync(Request(vessel, false));
                                return refused == null ? "admitted" : JsonSerializer.Serialize(refused.Value);
                            }),
                            new KeyValuePair<string, Func<Vessel, Task<string>>>("VoyageDispatchService dispatch", async vessel =>
                                JsonSerializer.Serialize((await service.DispatchAsync(Request(vessel, false))).Value)),
                            new KeyValuePair<string, Func<Vessel, Task<string>>>("VoyageDispatchService alias dispatch", async vessel =>
                                JsonSerializer.Serialize((await service.DispatchAsync(Request(vessel, true))).Value)),
                            new KeyValuePair<string, Func<Vessel, Task<string>>>("mcp armada_dispatch", vessel => McpDispatchAsync(vessel, false)),
                            new KeyValuePair<string, Func<Vessel, Task<string>>>("mcp armada_dispatch alias-ordered", vessel => McpDispatchAsync(vessel, true)),
                            new KeyValuePair<string, Func<Vessel, Task<string>>>("rest POST /api/v1/voyages", vessel => PostAsync(voyageRest.Client, "api/v1/voyages", new
                            {
                                Title = "vessel hold rest",
                                VesselId = vessel.Id,
                                CodeContextMode = "off",
                                Missions = new[] { new { Title = "only", Description = "d" } }
                            })),
                            new KeyValuePair<string, Func<Vessel, Task<string>>>("websocket create_voyage", vessel => WsAsync("create_voyage", new
                            {
                                Title = "vessel hold ws",
                                VesselId = vessel.Id,
                                CodeContextMode = "off",
                                Missions = new[] { new { Title = "only", Description = "d" } }
                            })),
                            new KeyValuePair<string, Func<Vessel, Task<string>>>("rest POST /api/v1/missions", vessel => PostAsync(missionRest.Client, "api/v1/missions", new
                            {
                                Title = "vessel hold rest mission",
                                Description = "d",
                                VesselId = vessel.Id
                            })),
                            new KeyValuePair<string, Func<Vessel, Task<string>>>("mcp armada_create_mission", async vessel => JsonSerializer.Serialize(
                                await mcpCreateMission!(JsonSerializer.SerializeToElement(new { title = "vessel hold mcp mission", description = "d", vesselId = vessel.Id })))),
                            new KeyValuePair<string, Func<Vessel, Task<string>>>("websocket create_mission", vessel => WsAsync("create_mission", new
                            {
                                Title = "vessel hold ws mission",
                                Description = "d",
                                VesselId = vessel.Id
                            }))
                        };

                        async Task<EntryPointOutcome> MeasureAsync(string entryPoint, Vessel vessel, Func<Vessel, Task<string>> call)
                        {
                            int voyagesBefore = (await testDb.Driver.Voyages.EnumerateAsync()).Count;
                            int missionsBefore = (await testDb.Driver.Missions.EnumerateAsync()).Count;
                            string detail;
                            try
                            {
                                detail = await call(vessel);
                            }
                            catch (Exception ex)
                            {
                                detail = "threw " + ex.GetType().Name + ": " + ex.Message;
                            }
                            return new EntryPointOutcome
                            {
                                EntryPoint = entryPoint,
                                Refused = detail.Contains(DispatchHoldActiveException.VesselReasonCode, StringComparison.Ordinal),
                                NamesHold = detail.Contains("consumer gap open", StringComparison.Ordinal),
                                NamesHolder = detail.Contains("session-hold", StringComparison.Ordinal),
                                AcceptedJob = detail.Contains("\"JobId\"", StringComparison.Ordinal),
                                VoyagesCreated = (await testDb.Driver.Voyages.EnumerateAsync()).Count - voyagesBefore,
                                MissionsCreated = (await testDb.Driver.Missions.EnumerateAsync()).Count - missionsBefore,
                                Detail = detail.Length > 400 ? detail.Substring(0, 400) : detail
                            };
                        }

                        int index = 0;
                        foreach (KeyValuePair<string, Func<Vessel, Task<string>>> entryPoint in entryPoints)
                        {
                            index++;
                            EntryPointOutcome refused = await MeasureAsync(entryPoint.Key, held, entryPoint.Value);
                            AssertTrue(refused.Refused && refused.NamesHold && refused.NamesHolder,
                                entryPoint.Key + " refuses the held vessel with the named vessel hold: " + refused.Signature + " :: " + refused.Detail);
                            AssertFalse(refused.AcceptedJob, entryPoint.Key + " accepts no job for the held vessel: " + refused.Detail);
                            AssertEqual(0, refused.VoyagesCreated, entryPoint.Key + " writes no voyage row for the held vessel: " + refused.Detail);
                            AssertEqual(0, refused.MissionsCreated, entryPoint.Key + " writes no mission for the held vessel: " + refused.Detail);

                            // A vessel of its own per entry point, so a per-vessel ceiling is never what admits or refuses it.
                            Vessel other = await VesselAsync("vh-ep-other-" + index);
                            EntryPointOutcome admitted = await MeasureAsync(entryPoint.Key, other, entryPoint.Value);
                            AssertFalse(admitted.Detail.Contains("hold_active", StringComparison.Ordinal),
                                entryPoint.Key + " is not refused for another vessel: " + admitted.Detail);
                            if (index == 1)
                                AssertEqual("admitted", admitted.Detail, "the preconditions admit another vessel");
                            else
                                AssertTrue(admitted.VoyagesCreated >= 1 || admitted.MissionsCreated >= 1,
                                    entryPoint.Key + " creates its work for another vessel: " + admitted.Signature + " :: " + admitted.Detail);
                        }

                        AssertEqual(10, index, "every voyage dispatch and mission create entry point is measured");
                        List<Voyage> heldVoyages = (await testDb.Driver.Voyages.EnumerateAsync())
                            .Where(voyage => voyage.Title.Contains("vh-ep-held", StringComparison.Ordinal)).ToList();
                        AssertEqual(0, heldVoyages.Count, "no voyage row, cancelled or not, names the held vessel");
                    }
                }
            });
        }

        /// <summary>
        /// What one dispatch entry point did with one request.
        /// </summary>
        private sealed class EntryPointOutcome
        {
            public string EntryPoint { get; set; } = String.Empty;
            public bool Refused { get; set; }
            public bool NamesHold { get; set; }
            public bool NamesHolder { get; set; }
            public bool AcceptedJob { get; set; }
            public int VoyagesCreated { get; set; }
            public int MissionsCreated { get; set; }
            public string Detail { get; set; } = String.Empty;

            public string Signature => "refused=" + Refused + " namesHold=" + NamesHold + " namesHolder=" + NamesHolder
                + " acceptedJob=" + AcceptedJob + " voyages=" + VoyagesCreated + " missions=" + MissionsCreated;
        }

        private async Task RunEntryPointComparisonTestAsync()
        {
            await RunTest("Every dispatch entry point refuses one hold at submission by name, accepts and creates nothing, and dispatches after clear", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;
                    DispatchHold hold = new DispatchHold();
                    AdmiralService admiral = BuildAdmiral(testDb, logging, hold, 50);
                    AuthContext operatorCaller = McpTestCaller.Operator;

                    async Task<Vessel> VesselAsync(string name)
                    {
                        return await testDb.Driver.Vessels.CreateAsync(new Vessel
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId,
                            Name = name,
                            RepoUrl = "https://git.example.com/" + name + ".git",
                            DefaultBranch = "main"
                        });
                    }

                    // One vessel per entry point, so a per-vessel ceiling can never be the refusal.
                    Vessel mcpVessel = await VesselAsync("ep-mcp");
                    await TestDatabaseHelper.SeedEligibleDispatchCaptainAsync(testDb, mcpVessel, "Worker", "TestEngineer", "Judge", "Linter").ConfigureAwait(false);
                    Vessel aliasVessel = await VesselAsync("ep-alias");
                    Vessel restVessel = await VesselAsync("ep-rest");
                    Vessel wsVessel = await VesselAsync("ep-ws");
                    Vessel planningVessel = await VesselAsync("ep-planning");
                    Vessel schedulerVessel = await VesselAsync("ep-scheduler");
                    Vessel rescueVessel = await VesselAsync("ep-rescue");

                    await testDb.Driver.Objectives.CreateAsync(new Objective
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        Title = "Scheduler entry point objective",
                        Status = ObjectiveStatusEnum.Scoped,
                        AutoDispatchEnabled = true,
                        VesselIds = new List<string> { schedulerVessel.Id }
                    });
                    Voyage rescueParent = await testDb.Driver.Voyages.CreateAsync(new Voyage("Rescue parent", "pipeline")
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        Status = VoyageStatusEnum.Failed
                    });
                    Mission failed = await testDb.Driver.Missions.CreateAsync(new Mission
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        VesselId = rescueVessel.Id,
                        VoyageId = rescueParent.Id,
                        Persona = "Worker",
                        Title = "Failed worker",
                        Description = "Original mission description",
                        Status = MissionStatusEnum.Failed,
                        FailureReason = "DoD gate failed: classification=TestFail; unit-test command exited 1",
                        CommitHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                        CompletedUtc = DateTime.UtcNow.AddMinutes(-1),
                        LastUpdateUtc = DateTime.UtcNow.AddMinutes(-1)
                    });
                    PlanningSession planningSession = await testDb.Driver.PlanningSessions.CreateAsync(new PlanningSession
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        VesselId = planningVessel.Id,
                        Title = "Entry point planning",
                        Status = PlanningSessionStatusEnum.Active
                    });
                    await testDb.Driver.PlanningSessionMessages.CreateAsync(new PlanningSessionMessage
                    {
                        PlanningSessionId = planningSession.Id,
                        Role = "Assistant",
                        Sequence = 1,
                        Content = "Implement the planned change."
                    });

                    // Entry point 1 and 2: the MCP armada_dispatch tool, plain and alias-ordered, with the
                    // background job service the admiral registers.
                    LongRunningJobService jobs = new LongRunningJobService();
                    ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                    Func<JsonElement?, Task<object>>? mcpDispatch = null;
                    McpVoyageTools.Register(
                        (name, _, _, handler) => { if (name == "armada_dispatch") mcpDispatch = McpTestCaller.Wrap(handler); },
                        testDb.Driver,
                        admiral,
                        null,
                        null,
                        logging,
                        null,
                        objectives,
                        jobs);
                    AssertNotNull(mcpDispatch, "armada_dispatch must be registered");

                    // Entry point 4: WebSocket create_voyage.
                    JsonSerializerOptions wsJson = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                    WebSocketCommandHandler ws = new WebSocketCommandHandler(admiral, testDb.Driver, null!, null, null, null, wsJson, _ => { }, _ => { });

                    // Entry point 5: planning-session dispatch, the seam both the REST and MCP planning routes call.
                    string planningRoot = Path.Combine(Path.GetTempPath(), "armada_hold_planning_" + Guid.NewGuid().ToString("N"));
                    ArmadaSettings planningSettings = new ArmadaSettings
                    {
                        DataDirectory = planningRoot,
                        DatabasePath = Path.Combine(planningRoot, "unused.db"),
                        LogDirectory = Path.Combine(planningRoot, "logs"),
                        DocksDirectory = Path.Combine(planningRoot, "docks"),
                        ReposDirectory = Path.Combine(planningRoot, "repos")
                    };
                    planningSettings.InitializeDirectories();
                    PlanningSessionCoordinator planning = new PlanningSessionCoordinator(
                        logging,
                        testDb.Driver,
                        planningSettings,
                        new DockService(logging, testDb.Driver, planningSettings, new GitService(logging)),
                        admiral,
                        new Armada.Runtimes.AgentRuntimeFactory(logging),
                        (a, b, c, d, e, f, g, h) => Task.CompletedTask,
                        null,
                        objectives);

                    // Entry point 6 and 7: the autonomous scheduler and autonomous rescue.
                    ArmadaSettings schedulerSettings = new ArmadaSettings
                    {
                        AutonomousObjectiveScheduler = new AutonomousObjectiveSchedulerSettings
                        {
                            Enabled = true,
                            IntervalMinutes = 1,
                            MaxConcurrentVoyages = 50
                        }
                    };
                    IncidentService incidents = new IncidentService(testDb.Driver);
                    AutonomousRecoveryOrchestrator orchestrator = new AutonomousRecoveryOrchestrator(
                        testDb.Driver, admiral, incidents, new RunbookService(testDb.Driver, logging), new ArmadaSettings(), logging,
                        null, null, null, null, null, null, null, null, hold);
                    AuthContext incidentReader = AuthContext.Authenticated(Constants.DefaultTenantId, Constants.DefaultUserId, false, true, "UnitTest");

                    // Entry point 3: REST POST /api/v1/voyages, served by the real route on a loopback port.
                    using (VoyageRouteHost rest = VoyageRouteHost.Start(testDb, admiral, objectives, logging, operatorCaller))
                    {
                        async Task<EntryPointOutcome> MeasureAsync(string entryPoint, Func<Task<string>> call, Func<string, bool> refused)
                        {
                            int voyagesBefore = (await testDb.Driver.Voyages.EnumerateAsync()).Count;
                            int missionsBefore = (await testDb.Driver.Missions.EnumerateAsync()).Count;
                            string detail;
                            try
                            {
                                detail = await call();
                            }
                            catch (Exception ex)
                            {
                                detail = "threw " + ex.GetType().Name + ": " + ex.Message;
                            }
                            int voyagesAfter = (await testDb.Driver.Voyages.EnumerateAsync()).Count;
                            int missionsAfter = (await testDb.Driver.Missions.EnumerateAsync()).Count;
                            return new EntryPointOutcome
                            {
                                EntryPoint = entryPoint,
                                Refused = refused(detail),
                                NamesHold = detail.Contains("dispatch_hold", StringComparison.Ordinal),
                                NamesHolder = detail.Contains("session-hold", StringComparison.Ordinal),
                                AcceptedJob = detail.Contains("\"JobId\"", StringComparison.Ordinal),
                                VoyagesCreated = voyagesAfter - voyagesBefore,
                                MissionsCreated = missionsAfter - missionsBefore,
                                Detail = detail.Length > 400 ? detail.Substring(0, 400) : detail
                            };
                        }

                        async Task<string> McpAsync(Vessel vessel, bool aliased)
                        {
                            object[] missions = aliased
                                ? new object[]
                                {
                                    new { title = "second", description = "d2", alias = "B", dependsOnMissionAlias = "A" },
                                    new { title = "first", description = "d1", alias = "A" }
                                }
                                : new object[] { new { title = "only", description = "d" } };
                            JsonElement args = JsonSerializer.SerializeToElement(new
                            {
                                title = "entry point " + vessel.Name,
                                vesselId = vessel.Id,
                                codeContextMode = "off",
                                missions = missions
                            });
                            object result = await mcpDispatch!(args);
                            string json = JsonSerializer.Serialize(result);
                            LongRunningJob? accepted = JsonSerializer.Deserialize<LongRunningJob>(json);
                            if (accepted == null || String.IsNullOrEmpty(accepted.JobId)) return json;

                            // An accepted job: follow it to its end so the outcome counts what it created.
                            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
                            while (DateTime.UtcNow < deadline)
                            {
                                if (jobs.TryGetStatus(accepted.JobId, out LongRunningJob? status) && status != null
                                    && status.Status != LongRunningJobStatusEnum.Accepted && status.Status != LongRunningJobStatusEnum.Running)
                                    return json + " -> " + status.Status + " " + status.FailureMessage + " " + JsonSerializer.Serialize(status.Result);
                                await Task.Delay(25);
                            }
                            return json + " -> still unfinished after 20 s";
                        }

                        async Task<string> RestAsync(Vessel vessel)
                        {
                            string body = JsonSerializer.Serialize(new
                            {
                                Title = "entry point rest",
                                VesselId = vessel.Id,
                                CodeContextMode = "off",
                                Missions = new[] { new { Title = "only", Description = "d" } }
                            });
                            using (StringContent content = new StringContent(body, Encoding.UTF8, "application/json"))
                            using (HttpResponseMessage response = await rest.Client.PostAsync("api/v1/voyages", content))
                            {
                                return "HTTP " + (int)response.StatusCode + " " + await response.Content.ReadAsStringAsync();
                            }
                        }

                        async Task<string> WsAsync(Vessel vessel)
                        {
                            string raw = JsonSerializer.Serialize(new
                            {
                                Route = "command",
                                action = "create_voyage",
                                data = new
                                {
                                    Title = "entry point ws",
                                    VesselId = vessel.Id,
                                    CodeContextMode = "off",
                                    Missions = new[] { new { Title = "only", Description = "d" } }
                                }
                            });
                            object result = await ws.HandleCommandAsync("create_voyage", new WebSocketCommand { Action = "create_voyage" }, raw, operatorCaller);
                            return JsonSerializer.Serialize(result);
                        }

                        async Task<string> PlanningAsync()
                        {
                            Voyage voyage = await planning.DispatchAsync(planningSession, new PlanningSessionDispatchRequest { Title = "entry point planning" });
                            return "created " + voyage.Id;
                        }

                        async Task<string> SchedulerAsync()
                        {
                            AutonomousObjectiveScheduler scheduler = BuildScheduler(testDb, admiral, schedulerSettings, logging, hold);
                            await scheduler.SweepAsync();
                            List<ArmadaEvent> events = await testDb.Driver.Events.EnumerateRecentAsync(200);
                            string holdEvent = String.Join(" | ", events
                                .Where(e => e.EventType == "objective_scheduler.skipped_dispatch_hold")
                                .Select(e => e.Message));
                            return "skip=" + scheduler.LastSkipReason + " summary=" + scheduler.LastResultSummary + " " + holdEvent;
                        }

                        async Task<string> RescueAsync()
                        {
                            await orchestrator.HandleMissionOutcomeAsync(failed, false);
                            await orchestrator.SweepAsync();
                            EnumerationResult<Incident> page = await incidents.EnumerateAsync(incidentReader, new IncidentQuery
                            {
                                MissionId = failed.Id,
                                PageNumber = 1,
                                PageSize = 10
                            });
                            List<Mission> rescues = (await testDb.Driver.Missions.EnumerateByVesselAsync(rescueVessel.Id))
                                .Where(m => m.ParentMissionId == failed.Id).ToList();
                            return "rescues=" + rescues.Count + " notes=" + String.Join(" | ", page.Objects.Select(i => i.RecoveryNotes));
                        }

                        bool OperatorRefused(string detail) => detail.Contains("dispatch_hold_active", StringComparison.Ordinal)
                            && !detail.Contains("\"JobId\"", StringComparison.Ordinal);

                        hold.Engage("entry point comparison", "session-hold");

                        List<EntryPointOutcome> held = new List<EntryPointOutcome>
                        {
                            await MeasureAsync("mcp armada_dispatch", () => McpAsync(mcpVessel, false), OperatorRefused),
                            await MeasureAsync("mcp armada_dispatch alias-ordered", () => McpAsync(aliasVessel, true), OperatorRefused),
                            await MeasureAsync("rest POST /api/v1/voyages", () => RestAsync(restVessel),
                                detail => detail.StartsWith("HTTP 409", StringComparison.Ordinal) && OperatorRefused(detail)),
                            await MeasureAsync("websocket create_voyage", () => WsAsync(wsVessel),
                                detail => detail.Contains("command.error", StringComparison.Ordinal) && OperatorRefused(detail)),
                            await MeasureAsync("planning-session dispatch", PlanningAsync, OperatorRefused),
                            await MeasureAsync("autonomous scheduler", SchedulerAsync,
                                detail => detail.StartsWith("skip=dispatch_hold ", StringComparison.Ordinal)),
                            await MeasureAsync("autonomous rescue", RescueAsync,
                                detail => detail.StartsWith("rescues=0 ", StringComparison.Ordinal) && detail.Contains("dispatch_hold", StringComparison.Ordinal))
                        };

                        string heldTable = String.Join(Environment.NewLine, held.Select(o => o.EntryPoint + ": " + o.Signature + " :: " + o.Detail));
                        AssertEqual(7, held.Count, "every entry point is measured");
                        AssertEqual(1, held.Select(o => o.Signature).Distinct().Count(),
                            "every entry point must behave the same under the hold:" + Environment.NewLine + heldTable);
                        EntryPointOutcome sample = held[0];
                        AssertTrue(sample.Refused && sample.NamesHold && sample.NamesHolder && !sample.AcceptedJob
                            && sample.VoyagesCreated == 0 && sample.MissionsCreated == 0,
                            "the shared behaviour is a named refusal that accepts and creates nothing:" + Environment.NewLine + heldTable);

                        hold.Clear();

                        // The same entry points with the hold cleared. Each must dispatch, so a refusal above
                        // was the hold and not a fixture that could never have dispatched.
                        List<EntryPointOutcome> clear = new List<EntryPointOutcome>
                        {
                            await MeasureAsync("mcp armada_dispatch", () => McpAsync(mcpVessel, false), d => !d.Contains("Succeeded", StringComparison.Ordinal)),
                            await MeasureAsync("mcp armada_dispatch alias-ordered", () => McpAsync(aliasVessel, true), d => !d.Contains("Succeeded", StringComparison.Ordinal)),
                            await MeasureAsync("rest POST /api/v1/voyages", () => RestAsync(restVessel), d => !d.StartsWith("HTTP 201", StringComparison.Ordinal)),
                            await MeasureAsync("websocket create_voyage", () => WsAsync(wsVessel), d => !d.Contains("command.result", StringComparison.Ordinal)),
                            await MeasureAsync("planning-session dispatch", PlanningAsync, d => !d.StartsWith("created vyg_", StringComparison.Ordinal)),
                            await MeasureAsync("autonomous scheduler", SchedulerAsync, d => d.Contains("skip=dispatch_hold", StringComparison.Ordinal)),
                            await MeasureAsync("autonomous rescue", RescueAsync, d => !d.StartsWith("rescues=1 ", StringComparison.Ordinal))
                        };

                        string clearTable = String.Join(Environment.NewLine, clear.Select(o => o.EntryPoint + ": " + o.Signature + " :: " + o.Detail));
                        foreach (EntryPointOutcome outcome in clear)
                        {
                            AssertFalse(outcome.Refused, outcome.EntryPoint + " must dispatch once the hold is cleared:" + Environment.NewLine + clearTable);
                            AssertTrue(outcome.VoyagesCreated >= 1 || outcome.MissionsCreated >= 1,
                                outcome.EntryPoint + " must create its work once the hold is cleared:" + Environment.NewLine + clearTable);
                        }
                    }
                }
            });
        }

        /// <summary>
        /// Serves the real voyage routes on a loopback port, authenticating every request as one caller.
        /// </summary>
        private sealed class VoyageRouteHost : IDisposable
        {
            private readonly Webserver _Server;
            private readonly CancellationTokenSource _Cancellation;

            public HttpClient Client { get; }

            private VoyageRouteHost(Webserver server, CancellationTokenSource cancellation, HttpClient client)
            {
                _Server = server;
                _Cancellation = cancellation;
                Client = client;
            }

            public static VoyageRouteHost Start(TestDatabase database, Armada.Core.Services.Interfaces.IAdmiralService admiral, ObjectiveService objectives, LoggingModule logging, AuthContext caller)
            {
                int port;
                using (TcpListener listener = new TcpListener(IPAddress.Loopback, 0))
                {
                    listener.Start();
                    port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    listener.Stop();
                }

                WebserverSettings webserverSettings = new WebserverSettings();
                webserverSettings.Hostname = "127.0.0.1";
                webserverSettings.Port = port;
                Webserver server = new Webserver(webserverSettings, async (HttpContextBase ctx) =>
                {
                    ctx.Response.StatusCode = 404;
                    await ctx.Response.Send().ConfigureAwait(false);
                });

                JsonSerializerOptions jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
                VoyageRoutes routes = new VoyageRoutes(
                    database.Driver,
                    admiral,
                    (a, b, c, d, e, f, g, h) => Task.CompletedTask,
                    null,
                    logging,
                    objectives,
                    null,
                    null,
                    jsonOptions);
                routes.Register(server, ctx => Task.FromResult(caller), new AuthorizationService());

                CancellationTokenSource cancellation = new CancellationTokenSource();
                server.Start(cancellation.Token);
                HttpClient client = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:" + port + "/"), Timeout = TimeSpan.FromSeconds(30) };
                return new VoyageRouteHost(server, cancellation, client);
            }

            public void Dispose()
            {
                Client.Dispose();
                _Cancellation.Cancel();
                try { _Server.Stop(); }
                catch (Exception exception) { Console.WriteLine("Voyage route test server stop failed: " + exception.Message); }
                _Server.Dispose();
                _Cancellation.Dispose();
            }
        }

        /// <summary>
        /// Serves the real mission routes on a loopback port over a real admiral, authenticating every request as one caller.
        /// </summary>
        private sealed class MissionRouteHost : IDisposable
        {
            private readonly Webserver _Server;
            private readonly CancellationTokenSource _Cancellation;

            public HttpClient Client { get; }

            private MissionRouteHost(Webserver server, CancellationTokenSource cancellation, HttpClient client)
            {
                _Server = server;
                _Cancellation = cancellation;
                Client = client;
            }

            public static MissionRouteHost Start(TestDatabase database, AdmiralService admiral, LoggingModule logging, AuthContext caller)
            {
                int port;
                using (TcpListener listener = new TcpListener(IPAddress.Loopback, 0))
                {
                    listener.Start();
                    port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    listener.Stop();
                }

                ArmadaSettings settings = new ArmadaSettings();
                StubGitService git = new StubGitService();
                DockService docks = new DockService(logging, database.Driver, settings, git);
                CaptainService captains = new CaptainService(logging, database.Driver, settings, git, docks);
                MissionService missionService = new MissionService(logging, database.Driver, settings, docks, captains,
                    resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(database.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(database.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(database.Driver, workflowProfiles, readiness, logging);
                DeploymentEnvironmentService environments = new DeploymentEnvironmentService(database.Driver, workflowProfiles, logging);
                DeploymentService deployments = new DeploymentService(database.Driver, workflowProfiles, environments, checkRuns, logging);
                GitHubIntegrationService gitHub = new GitHubIntegrationService(
                    database.Driver, new ObjectiveService(database.Driver), checkRuns, deployments, settings, logging);
                Func<string, string, string?, string?, string?, string?, string?, string?, Task> emitEvent =
                    (_, _, _, _, _, _, _, _) => Task.CompletedTask;
                MissionStatusTransitionService transitions = new MissionStatusTransitionService(
                    database.Driver, admiral, missionService, git,
                    (_, _) => Task.FromResult(false),
                    (_, _) => Task.CompletedTask,
                    emitEvent, logging);

                WebserverSettings webserverSettings = new WebserverSettings();
                webserverSettings.Hostname = "127.0.0.1";
                webserverSettings.Port = port;
                Webserver server = new Webserver(webserverSettings, async (HttpContextBase ctx) =>
                {
                    ctx.Response.StatusCode = 404;
                    await ctx.Response.Send().ConfigureAwait(false);
                });

                MissionRoutes routes = new MissionRoutes(
                    database.Driver, admiral, missionService, settings, git,
                    new LandingService(logging, database.Driver, settings, git),
                    new LandingPreviewService(database.Driver, logging, settings),
                    gitHub, emitEvent, null, logging, new JsonSerializerOptions(JsonSerializerDefaults.Web), transitions);
                routes.Register(server, ctx => Task.FromResult(caller), new AuthorizationService());

                CancellationTokenSource cancellation = new CancellationTokenSource();
                server.Start(cancellation.Token);
                HttpClient client = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:" + port + "/"), Timeout = TimeSpan.FromSeconds(30) };
                return new MissionRouteHost(server, cancellation, client);
            }

            public void Dispose()
            {
                Client.Dispose();
                _Cancellation.Cancel();
                try { _Server.Stop(); }
                catch (Exception exception) { Console.WriteLine("Mission route test server stop failed: " + exception.Message); }
                _Server.Dispose();
                _Cancellation.Dispose();
            }
        }

        private static int CountOccurrences(string text, string value)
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

        private static AutonomousObjectiveScheduler BuildScheduler(
            TestDatabase testDb,
            AdmiralService admiral,
            ArmadaSettings settings,
            LoggingModule logging,
            DispatchHold hold)
        {
            return new AutonomousObjectiveScheduler(
                testDb.Driver,
                new ObjectiveService(testDb.Driver),
                admiral,
                new Armada.Test.Unit.Suites.Recovery.MergeRecoveryHandlerRebasePathTests.StubMergeQueueServiceForRecovery(),
                settings,
                logging,
                null,
                hold);
        }

        private static Exception? Capture(Action action)
        {
            try
            {
                action();
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private static async Task<Exception?> CaptureAsync(Func<Task> action)
        {
            try
            {
                await action().ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private (Func<JsonElement?, Task<object>> Handler, DispatchHold Hold) BuildToolHarness(TestDatabase testDb, DispatchHold? existingHold = null, bool authenticated = false)
        {
            DispatchHold hold = existingHold ?? new DispatchHold();

            Func<JsonElement?, Task<object>>? handler = null;
            McpDispatchHoldTools.Register(
                (name, _, _, h) => { if (name == "armada_dispatch_hold") handler = authenticated ? McpTestCaller.Wrap(h) : h; },
                testDb.Driver,
                hold);
            AssertNotNull(handler, "armada_dispatch_hold handler must be registered");
            return (handler!, hold);
        }

        private AdmiralService BuildAdmiral(TestDatabase testDb, LoggingModule logging, DispatchHold hold, int maxConcurrentVoyages = 1)
        {
            ArmadaSettings settings = new ArmadaSettings
            {
                AutonomousObjectiveScheduler = new AutonomousObjectiveSchedulerSettings
                {
                    MaxConcurrentVoyages = maxConcurrentVoyages
                },
                DataDirectory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "armada_hold_fixture_" + Guid.NewGuid().ToString("N")),
                DatabasePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "armada_hold_fixture_" + Guid.NewGuid().ToString("N"), "unused.db"),
                LogDirectory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "armada_hold_fixture_" + Guid.NewGuid().ToString("N"), "logs"),
                DocksDirectory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "armada_hold_fixture_" + Guid.NewGuid().ToString("N"), "docks"),
                ReposDirectory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "armada_hold_fixture_" + Guid.NewGuid().ToString("N"), "repos")
            };
            settings.InitializeDirectories();

            // This fixture's rescue commit is synthetic; model its presence instead of
            // asking a nonexistent repository to resolve it at the dispatch boundary.
            StubGitService git = new StubGitService { RevisionCommitShaResult = new string('a', 40) };
            DockService docks = new DockService(logging, testDb.Driver, settings, git);
            CaptainService captains = new CaptainService(logging, testDb.Driver, settings, git, docks);
            MissionService missions = new MissionService(logging, testDb.Driver, settings, docks, captains, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
            VoyageService voyages = new VoyageService(logging, testDb.Driver);
            return new AdmiralService(logging, testDb.Driver, settings, captains, missions, voyages, docks, null, null, null, null, git, hold);
        }
    }
}
