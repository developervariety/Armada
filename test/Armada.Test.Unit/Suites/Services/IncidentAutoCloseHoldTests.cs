namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Text.Json;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Server;
    using Armada.Server.Mcp;
    using Armada.Server.Mcp.Tools;
    using Armada.Server.Routes;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;

    /// <summary>
    /// Behavioural coverage for the per-incident auto-close hold: the lifecycle sweep keeps a held incident open while
    /// it records evidence, and clearing the hold restores the normal quiet-period close.
    /// </summary>
    public class IncidentAutoCloseHoldTests : TestSuite
    {
        #region Public-Members

        /// <inheritdoc />
        public override string Name => "Incident Auto-Close Hold";

        #endregion

        #region Private-Members

        private const string OpenedReason = "Automated check command failed or could not run.";
        private const string DeterminedCause = "The check depends on a shared runner that fails intermittently.";
        private const string OperatorCause = "The operator replaced the failing shared runner.";
        private const string HoldReason = "Intermittent failure; one passing run does not disprove it.";
        private const string HeldNotePrefix = "Auto-close held by operator; evidence recorded: ";

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("Held Monitoring incident stays open across sweeps, records evidence once, and closes after the hold is cleared", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    HeldIncidentFixture fixture = await CreateMonitoringIncidentAsync(testDb, "ten_inc_hold_mon", "usr_inc_hold_mon").ConfigureAwait(false);
                    IncidentService incidents = fixture.Incidents;
                    AuthContext auth = fixture.Auth;

                    Incident held = await incidents.HoldAutoCloseAsync(auth, fixture.Incident.Id, HoldReason).ConfigureAwait(false);
                    AssertTrue(held.AutoCloseHeld, "The hold is set on the returned incident.");
                    await CreatePassingCheckAsync(testDb, fixture.Vessel, DateTime.UtcNow.AddSeconds(1)).ConfigureAwait(false);

                    IncidentLifecycleOrchestrator orchestrator = CreateOrchestrator(testDb.Driver, incidents, 0);
                    AssertEqual(1, await orchestrator.RunSweepAsync().ConfigureAwait(false), "The first sweep records the close-qualifying evidence as a note.");
                    Incident afterFirst = (await incidents.ReadAsync(auth, fixture.Incident.Id).ConfigureAwait(false))!;
                    AssertEqual(IncidentStatusEnum.Monitoring, afterFirst.Status, "A held incident is not closed although the quiet period elapsed.");
                    AssertNull(afterFirst.ClosedUtc, "A held incident has no closure timestamp.");
                    AssertContains(HeldNotePrefix, afterFirst.RecoveryNotes ?? String.Empty, "The evidence is recorded as a held-close note.");

                    AssertEqual(0, await orchestrator.RunSweepAsync().ConfigureAwait(false), "The same evidence is not written again on the next sweep.");
                    AssertEqual(0, await orchestrator.RunSweepAsync().ConfigureAwait(false), "A third sweep changes nothing either.");
                    Incident afterRepeat = (await incidents.ReadAsync(auth, fixture.Incident.Id).ConfigureAwait(false))!;
                    AssertEqual(IncidentStatusEnum.Monitoring, afterRepeat.Status);
                    AssertEqual(1, CountOccurrences(afterRepeat.RecoveryNotes ?? String.Empty, HeldNotePrefix), "The held-close note appears exactly once.");
                    AssertTrue(afterRepeat.AutoCloseHeld, "The hold survives the sweeps.");

                    Incident cleared = await incidents.ClearAutoCloseHoldAsync(auth, fixture.Incident.Id).ConfigureAwait(false);
                    AssertFalse(cleared.AutoCloseHeld, "Clearing removes the hold.");
                    AssertNull(cleared.AutoCloseHoldReason, "Clearing removes the hold reason.");
                    AssertNull(cleared.AutoCloseHeldUtc, "Clearing removes the hold time.");
                    AssertNull(cleared.AutoCloseHeldBy, "Clearing removes the hold author.");

                    AssertEqual(1, await orchestrator.RunSweepAsync().ConfigureAwait(false), "The cleared incident closes on the next sweep.");
                    Incident closed = (await incidents.ReadAsync(auth, fixture.Incident.Id).ConfigureAwait(false))!;
                    AssertEqual(IncidentStatusEnum.Closed, closed.Status, "The normal quiet-period close applies again.");
                    AssertTrue(closed.ClosedAutomatically, "The close after clearing is automatic.");
                    AssertEqual(DeterminedCause, closed.RootCause, "The determined cause is kept on close.");
                }
            }).ConfigureAwait(false);

            await RunTest("Held Mitigated incident is not closed by the quiet period and keeps its status", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    await EnsureTenantAndUserAsync(testDb, "ten_inc_hold_mit", "usr_inc_hold_mit").ConfigureAwait(false);
                    Vessel vessel = await CreateVesselAsync(testDb, "ten_inc_hold_mit", "usr_inc_hold_mit").ConfigureAwait(false);
                    CheckRun failed = await CreateCheckAsync(testDb, vessel, CheckRunStatusEnum.Failed, DateTime.UtcNow.AddMinutes(-5)).ConfigureAwait(false);
                    IncidentService incidents = new IncidentService(testDb.Driver);
                    AuthContext auth = AuthContext.Authenticated(vessel.TenantId!, vessel.UserId!, false, true, "UnitTest");
                    Incident incident = await incidents.CreateAsync(auth, new IncidentUpsertRequest
                    {
                        Title = "Automated check failed: build",
                        Status = IncidentStatusEnum.Open,
                        Severity = IncidentSeverityEnum.Medium,
                        VesselId = vessel.Id,
                        CheckRunId = failed.Id,
                        DetectedUtc = DateTime.UtcNow.AddMinutes(-4),
                        RootCause = OpenedReason
                    }).ConfigureAwait(false);
                    await CreatePassingCheckAsync(testDb, vessel, DateTime.UtcNow.AddMinutes(-1)).ConfigureAwait(false);

                    IncidentLifecycleOrchestrator orchestrator = CreateOrchestrator(testDb.Driver, incidents, 0);
                    AssertEqual(1, await orchestrator.RunSweepAsync().ConfigureAwait(false), "The passing check mitigates the open incident.");
                    AssertEqual(IncidentStatusEnum.Mitigated, (await incidents.ReadAsync(auth, incident.Id).ConfigureAwait(false))!.Status);
                    await incidents.UpdateAutomaticallyAsync(auth, incident.Id, new IncidentUpsertRequest { RootCause = DeterminedCause }).ConfigureAwait(false);
                    await incidents.HoldAutoCloseAsync(auth, incident.Id, HoldReason).ConfigureAwait(false);

                    AssertEqual(1, await orchestrator.RunSweepAsync().ConfigureAwait(false), "The held sweep records evidence.");
                    AssertEqual(0, await orchestrator.RunSweepAsync().ConfigureAwait(false), "The held sweep does not repeat the evidence.");
                    Incident held = (await incidents.ReadAsync(auth, incident.Id).ConfigureAwait(false))!;
                    AssertEqual(IncidentStatusEnum.Mitigated, held.Status, "A held Mitigated incident keeps its status.");
                    AssertNull(held.ClosedUtc);

                    await incidents.ClearAutoCloseHoldAsync(auth, incident.Id).ConfigureAwait(false);
                    AssertEqual(1, await orchestrator.RunSweepAsync().ConfigureAwait(false));
                    AssertEqual(IncidentStatusEnum.Closed, (await incidents.ReadAsync(auth, incident.Id).ConfigureAwait(false))!.Status, "Clearing restores the quiet-period close.");
                }
            }).ConfigureAwait(false);

            await RunTest("An automatic close request on a held incident keeps it open", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    HeldIncidentFixture fixture = await CreateMonitoringIncidentAsync(testDb, "ten_inc_hold_auto", "usr_inc_hold_auto").ConfigureAwait(false);
                    await fixture.Incidents.HoldAutoCloseAsync(fixture.Auth, fixture.Incident.Id, HoldReason).ConfigureAwait(false);

                    await fixture.Incidents.UpdateAutomaticallyAsync(fixture.Auth, fixture.Incident.Id, new IncidentUpsertRequest
                    {
                        Status = IncidentStatusEnum.Closed
                    }).ConfigureAwait(false);
                    Incident after = (await fixture.Incidents.ReadAsync(fixture.Auth, fixture.Incident.Id).ConfigureAwait(false))!;
                    AssertEqual(IncidentStatusEnum.Monitoring, after.Status, "A system path cannot close a held incident.");
                    AssertNull(after.ClosedUtc);

                    Incident operatorClosed = await fixture.Incidents.UpdateAsync(fixture.Auth, fixture.Incident.Id, new IncidentUpsertRequest
                    {
                        Status = IncidentStatusEnum.Closed, RootCause = OperatorCause
                    }).ConfigureAwait(false);
                    AssertEqual(IncidentStatusEnum.Closed, operatorClosed.Status, "An operator can still close a held incident by hand.");
                }
            }).ConfigureAwait(false);

            await RunTest("Hold persists all four columns and survives a fresh read", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    HeldIncidentFixture fixture = await CreateMonitoringIncidentAsync(testDb, "ten_inc_hold_db", "usr_inc_hold_db").ConfigureAwait(false);
                    DateTime before = DateTime.UtcNow.AddSeconds(-1);
                    await fixture.Incidents.HoldAutoCloseAsync(fixture.Auth, fixture.Incident.Id, "  " + HoldReason + "  ").ConfigureAwait(false);

                    IncidentService freshService = new IncidentService(testDb.Driver);
                    Incident stored = (await freshService.ReadAsync(fixture.Auth, fixture.Incident.Id).ConfigureAwait(false))!;
                    AssertTrue(stored.AutoCloseHeld, "auto_close_held round-trips.");
                    AssertEqual(HoldReason, stored.AutoCloseHoldReason, "auto_close_hold_reason round-trips trimmed.");
                    AssertTrue(stored.AutoCloseHeldUtc.HasValue && stored.AutoCloseHeldUtc.Value >= before, "auto_close_held_utc round-trips.");
                    AssertEqual(fixture.Auth.UserId, stored.AutoCloseHeldBy, "auto_close_held_by names the caller.");
                }
            }).ConfigureAwait(false);

            await RunTest("Hold refuses a missing reason and a terminal incident; clear of an unheld incident changes nothing", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    HeldIncidentFixture fixture = await CreateMonitoringIncidentAsync(testDb, "ten_inc_hold_ref", "usr_inc_hold_ref").ConfigureAwait(false);
                    await AssertThrowsAsync<ArgumentException>(
                        () => fixture.Incidents.HoldAutoCloseAsync(fixture.Auth, fixture.Incident.Id, "   ")).ConfigureAwait(false);

                    Incident unheld = (await fixture.Incidents.ReadAsync(fixture.Auth, fixture.Incident.Id).ConfigureAwait(false))!;
                    Incident clearedUnheld = await fixture.Incidents.ClearAutoCloseHoldAsync(fixture.Auth, fixture.Incident.Id).ConfigureAwait(false);
                    AssertEqual(unheld.LastUpdateUtc, clearedUnheld.LastUpdateUtc, "Clearing an unheld incident writes nothing.");

                    await fixture.Incidents.UpdateAsync(fixture.Auth, fixture.Incident.Id, new IncidentUpsertRequest
                    {
                        Status = IncidentStatusEnum.Closed, RootCause = OperatorCause
                    }).ConfigureAwait(false);
                    string? terminalMessage = null;
                    try
                    {
                        await fixture.Incidents.HoldAutoCloseAsync(fixture.Auth, fixture.Incident.Id, HoldReason).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException ex)
                    {
                        terminalMessage = ex.Message;
                    }

                    AssertNotNull(terminalMessage, "A closed incident cannot be held.");
                    AssertStartsWith("incident_hold_terminal:", terminalMessage!, "The terminal refusal is named.");
                    await AssertThrowsAsync<InvalidOperationException>(
                        () => fixture.Incidents.HoldAutoCloseAsync(fixture.Auth, "inc_missing_hold", HoldReason)).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);

            await RunTest("Hold route handlers return named refusals and the held incident", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    HeldIncidentFixture fixture = await CreateMonitoringIncidentAsync(testDb, "ten_inc_hold_rt", "usr_inc_hold_rt").ConfigureAwait(false);
                    IncidentAutoCloseHoldRoutes routes = new IncidentAutoCloseHoldRoutes(fixture.Incidents);

                    IncidentAutoCloseHoldOutcome badBody = await routes.HoldAsync(fixture.Auth, fixture.Incident.Id, "{not json").ConfigureAwait(false);
                    AssertEqual(400, badBody.StatusCode);
                    AssertEqual("incident_hold_invalid_body", badBody.Code);

                    IncidentAutoCloseHoldOutcome noReason = await routes.HoldAsync(fixture.Auth, fixture.Incident.Id, "{}").ConfigureAwait(false);
                    AssertEqual(400, noReason.StatusCode);
                    AssertEqual("incident_hold_reason_required", noReason.Code);

                    IncidentAutoCloseHoldOutcome missing = await routes.HoldAsync(fixture.Auth, "inc_missing_route", "{\"reason\":\"x\"}").ConfigureAwait(false);
                    AssertEqual(404, missing.StatusCode);
                    AssertEqual("incident_not_found", missing.Code);

                    IncidentAutoCloseHoldOutcome ok = await routes.HoldAsync(fixture.Auth, fixture.Incident.Id, "{\"reason\":\"" + HoldReason + "\"}").ConfigureAwait(false);
                    AssertEqual(200, ok.StatusCode);
                    AssertNull(ok.Code);
                    AssertTrue(ok.Incident != null && ok.Incident.AutoCloseHeld, "The hold route returns the held incident.");

                    IncidentAutoCloseHoldOutcome clear = await routes.ClearAsync(fixture.Auth, fixture.Incident.Id).ConfigureAwait(false);
                    AssertEqual(200, clear.StatusCode);
                    AssertTrue(clear.Incident != null && !clear.Incident.AutoCloseHeld, "The clear route returns the incident without a hold.");

                    await fixture.Incidents.UpdateAsync(fixture.Auth, fixture.Incident.Id, new IncidentUpsertRequest { Status = IncidentStatusEnum.Closed, RootCause = OperatorCause }).ConfigureAwait(false);
                    IncidentAutoCloseHoldOutcome terminal = await routes.HoldAsync(fixture.Auth, fixture.Incident.Id, "{\"reason\":\"x\"}").ConfigureAwait(false);
                    AssertEqual(400, terminal.StatusCode);
                    AssertEqual("incident_hold_terminal", terminal.Code);
                }
            }).ConfigureAwait(false);

            await RunTest("Hold MCP tools register under their names and act for the MCP caller", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    HeldIncidentFixture fixture = await CreateMonitoringIncidentAsync(testDb, "ten_inc_hold_mcp", "usr_inc_hold_mcp").ConfigureAwait(false);
                    Dictionary<string, Func<JsonElement?, Task<object>>> handlers = new Dictionary<string, Func<JsonElement?, Task<object>>>();
                    McpIncidentAutoCloseHoldTools.Register((name, description, schema, handler) => handlers[name] = handler, fixture.Incidents);
                    AssertTrue(handlers.ContainsKey(McpIncidentAutoCloseHoldTools.HoldToolName), "The hold tool registers.");
                    AssertTrue(handlers.ContainsKey(McpIncidentAutoCloseHoldTools.ClearToolName), "The clear tool registers.");

                    using (McpCallerContext.Begin(fixture.Auth))
                    {
                        object noReason = await handlers[McpIncidentAutoCloseHoldTools.HoldToolName](
                            ParseArgs("{\"incidentId\":\"" + fixture.Incident.Id + "\"}")).ConfigureAwait(false);
                        AssertContains("incident_hold_reason_required", JsonSerializer.Serialize(noReason), "A hold without a reason is refused by name.");

                        object held = await handlers[McpIncidentAutoCloseHoldTools.HoldToolName](
                            ParseArgs("{\"incidentId\":\"" + fixture.Incident.Id + "\",\"reason\":\"" + HoldReason + "\"}")).ConfigureAwait(false);
                        Incident? heldIncident = held as Incident;
                        AssertTrue(heldIncident != null && heldIncident.AutoCloseHeld, "The hold tool returns the held incident.");
                        AssertEqual(fixture.Auth.UserId, heldIncident!.AutoCloseHeldBy, "The hold names the MCP caller.");

                        object cleared = await handlers[McpIncidentAutoCloseHoldTools.ClearToolName](
                            ParseArgs("{\"incidentId\":\"" + fixture.Incident.Id + "\"}")).ConfigureAwait(false);
                        Incident? clearedIncident = cleared as Incident;
                        AssertTrue(clearedIncident != null && !clearedIncident.AutoCloseHeld, "The clear tool removes the hold.");

                        object missing = await handlers[McpIncidentAutoCloseHoldTools.ClearToolName](
                            ParseArgs("{\"incidentId\":\"inc_missing_mcp\"}")).ConfigureAwait(false);
                        AssertContains("incident_not_found", JsonSerializer.Serialize(missing), "An unknown incident is refused by name.");
                    }
                }
            }).ConfigureAwait(false);

            await RunTest("Hold and clear refuse callers from another tenant", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    HeldIncidentFixture fixture = await CreateMonitoringIncidentAsync(testDb, "ten_inc_hold_owner", "usr_inc_hold_owner").ConfigureAwait(false);
                    await EnsureTenantAndUserAsync(testDb, "ten_inc_hold_other", "usr_inc_hold_other").ConfigureAwait(false);
                    AuthContext otherTenant = AuthContext.Authenticated("ten_inc_hold_other", "usr_inc_hold_other", false, true, "UnitTest");

                    IncidentAutoCloseHoldRoutes routes = new IncidentAutoCloseHoldRoutes(fixture.Incidents);
                    IncidentAutoCloseHoldOutcome crossHold = await routes.HoldAsync(
                        otherTenant,
                        fixture.Incident.Id,
                        JsonSerializer.Serialize(new IncidentAutoCloseHoldRequest { Reason = HoldReason })).ConfigureAwait(false);
                    AssertEqual(404, crossHold.StatusCode, "Hold route refuses a caller from another tenant.");
                    AssertEqual("incident_not_found", crossHold.Code);

                    Incident held = await fixture.Incidents.HoldAutoCloseAsync(fixture.Auth, fixture.Incident.Id, HoldReason).ConfigureAwait(false);
                    AssertTrue(held.AutoCloseHeld);

                    IncidentAutoCloseHoldOutcome crossClear = await routes.ClearAsync(otherTenant, fixture.Incident.Id).ConfigureAwait(false);
                    AssertEqual(404, crossClear.StatusCode, "Clear route refuses a caller from another tenant.");
                    AssertEqual("incident_not_found", crossClear.Code);

                    Incident stillHeld = (await fixture.Incidents.ReadAsync(fixture.Auth, fixture.Incident.Id).ConfigureAwait(false))!;
                    AssertTrue(stillHeld.AutoCloseHeld, "Another tenant cannot clear the owning tenant's hold.");
                }
            }).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        private static JsonElement? ParseArgs(string json)
        {
            using (JsonDocument document = JsonDocument.Parse(json))
            {
                return document.RootElement.Clone();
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

        private static async Task<HeldIncidentFixture> CreateMonitoringIncidentAsync(TestDatabase testDb, string tenantId, string userId)
        {
            await EnsureTenantAndUserAsync(testDb, tenantId, userId).ConfigureAwait(false);
            Vessel vessel = await CreateVesselAsync(testDb, tenantId, userId).ConfigureAwait(false);
            CheckRun failed = await CreateCheckAsync(testDb, vessel, CheckRunStatusEnum.Failed, DateTime.UtcNow.AddMinutes(-5)).ConfigureAwait(false);
            IncidentService incidents = new IncidentService(testDb.Driver);
            AuthContext auth = AuthContext.Authenticated(tenantId, userId, false, true, "UnitTest");
            Incident incident = await incidents.CreateAsync(auth, new IncidentUpsertRequest
            {
                Title = "Automated check failed: build",
                Status = IncidentStatusEnum.Open,
                Severity = IncidentSeverityEnum.Medium,
                VesselId = vessel.Id,
                CheckRunId = failed.Id,
                DetectedUtc = DateTime.UtcNow.AddMinutes(-4),
                RootCause = OpenedReason
            }).ConfigureAwait(false);
            await incidents.UpdateAsync(auth, incident.Id, new IncidentUpsertRequest { Status = IncidentStatusEnum.Monitoring }).ConfigureAwait(false);
            await incidents.UpdateAutomaticallyAsync(auth, incident.Id, new IncidentUpsertRequest { RootCause = DeterminedCause }).ConfigureAwait(false);

            HeldIncidentFixture fixture = new HeldIncidentFixture();
            fixture.Vessel = vessel;
            fixture.Incidents = incidents;
            fixture.Auth = auth;
            fixture.Incident = (await incidents.ReadAsync(auth, incident.Id).ConfigureAwait(false))!;
            return fixture;
        }

        private static async Task<CheckRun> CreatePassingCheckAsync(TestDatabase testDb, Vessel vessel, DateTime completedUtc)
        {
            return await CreateCheckAsync(testDb, vessel, CheckRunStatusEnum.Passed, completedUtc).ConfigureAwait(false);
        }

        private static async Task<CheckRun> CreateCheckAsync(TestDatabase testDb, Vessel vessel, CheckRunStatusEnum status, DateTime completedUtc)
        {
            return await testDb.Driver.CheckRuns.CreateAsync(new CheckRun
            {
                TenantId = vessel.TenantId,
                UserId = vessel.UserId,
                VesselId = vessel.Id,
                Type = CheckRunTypeEnum.Build,
                Label = "build",
                Command = "dotnet build",
                Status = status,
                CompletedUtc = completedUtc,
                LastUpdateUtc = completedUtc
            }).ConfigureAwait(false);
        }

        private static IncidentLifecycleOrchestrator CreateOrchestrator(DatabaseDriver database, IncidentService incidents, int closeQuietPeriodMinutes)
        {
            return new IncidentLifecycleOrchestrator(
                database,
                incidents,
                new ArmadaSettings
                {
                    IncidentLifecycle = new IncidentLifecycleSettings
                    {
                        CloseQuietPeriodMinutes = closeQuietPeriodMinutes,
                        MaxIncidentsPerSweep = 50
                    }
                },
                new LoggingModule());
        }

        private static async Task<Vessel> CreateVesselAsync(TestDatabase testDb, string tenantId, string userId)
        {
            return await testDb.Driver.Vessels.CreateAsync(new Vessel
            {
                TenantId = tenantId,
                UserId = userId,
                Name = "Incident Hold Vessel",
                RepoUrl = "file:///tmp/incident-hold.git",
                LocalPath = "/tmp/incident-hold",
                WorkingDirectory = "/tmp/incident-hold",
                DefaultBranch = "main"
            }).ConfigureAwait(false);
        }

        private static async Task EnsureTenantAndUserAsync(TestDatabase testDb, string tenantId, string userId)
        {
            if (await testDb.Driver.Tenants.ReadAsync(tenantId).ConfigureAwait(false) == null)
            {
                await testDb.Driver.Tenants.CreateAsync(new TenantMetadata { Id = tenantId, Name = tenantId }).ConfigureAwait(false);
            }

            if (await testDb.Driver.Users.ReadByIdAsync(userId).ConfigureAwait(false) == null)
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

        #endregion

        private sealed class HeldIncidentFixture
        {
            public Vessel Vessel { get; set; } = null!;

            public IncidentService Incidents { get; set; } = null!;

            public AuthContext Auth { get; set; } = null!;

            public Incident Incident { get; set; } = null!;
        }
    }
}
