namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Server;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;

    /// <summary>
    /// Built-in Mission actions: the prompt-only catalog, installing a built-in, report-only runs that keep each report
    /// and its findings count on the target, and follow-up runs scoped to the targets whose reports counted findings.
    /// </summary>
    public sealed class FleetActionBuiltInTests : TestSuite
    {
        #region Public-Members

        /// <inheritdoc />
        public override string Name => "Fleet Action Built-Ins";

        #endregion

        #region Public-Classes

        /// <summary>Resolves no pipeline and records each dispatched mission description.</summary>
        public class RecordingAdmiral : DispatchProxy
        {
            /// <summary>Missions handed to dispatch, in order.</summary>
            public List<MissionDescription> Dispatched { get; } = new List<MissionDescription>();

            /// <inheritdoc />
            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                if (targetMethod?.Name == "get_DispatchHold") return null;
                if (targetMethod?.Name == "ResolvePipelineAsync") return Task.FromResult<Pipeline?>(null);
                if (targetMethod?.Name == "ProbeCapacityAsync") return Task.FromResult<FleetCapacityAdmissionException?>(null);
                if (targetMethod?.Name == "DispatchVoyageQueuedAsync" && args != null)
                {
                    Dispatched.AddRange((List<MissionDescription>)args[3]!);
                    return Task.FromResult(new Voyage((string)args[0]!));
                }

                throw new NotSupportedException("This test does not dispatch runtime work through " + targetMethod?.Name + ".");
            }
        }

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("Catalog_HoldsOnlyPromptOnlyMissionActions_AndReadsReportCounts", () =>
            {
                AssertTrue(FleetActionBuiltInCatalog.All.Count >= 2);
                AssertTrue(FleetActionBuiltInCatalog.All.All(item => item.Kind == FleetActionKindEnum.Mission), "every built-in is a Mission action");
                AssertEqual(FleetActionBuiltInCatalog.All.Count, FleetActionBuiltInCatalog.All.Select(item => item.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count(), "keys are unique");
                foreach (FleetActionBuiltIn item in FleetActionBuiltInCatalog.All)
                {
                    AssertEqual(item.ReportOnly, FleetActionBuiltInCatalog.IsReportOnlyTemplate(item.PromptTemplate), item.Key + " marks report-only by its first line");
                    AssertContains("{vesselName}", item.PromptTemplate, item.Key + " names its vessel");
                    if (item.ReportOnly) AssertContains("FINDINGS: <n>", item.PromptTemplate, item.Key + " asks for the count line");
                }

                AssertTrue(FleetActionBuiltInCatalog.Find("DEPENDENCY-AUDIT") != null, "keys ignore case");
                AssertTrue(FleetActionBuiltInCatalog.Find("run-a-command") == null);
                AssertEqual(3, FleetActionBuiltInCatalog.ParseFindings("one\nFINDINGS: 2\nthen\n**FINDINGS: 3**"), "the last count line wins");
                AssertEqual(0, FleetActionBuiltInCatalog.ParseFindings("All clear.\nNO FINDINGS"));
                AssertTrue(FleetActionBuiltInCatalog.ParseFindings("There are 4 findings.") == null, "prose is not a count line");
                AssertEqual("Body", FleetActionBuiltInCatalog.StripMarker("[report-only]\nBody"));
                AssertEqual("Plain", FleetActionBuiltInCatalog.StripMarker("Plain"));
                string bounded = FleetActionBuiltInCatalog.Bound(new string('x', FleetActionBuiltInCatalog.MaximumReportLength) + "\nFINDINGS: 1")!;
                AssertEqual(FleetActionBuiltInCatalog.MaximumReportLength, bounded.Length, "a long report is bounded");
                AssertEqual(1, FleetActionBuiltInCatalog.ParseFindings(bounded), "the bound keeps the end, where the count line is");
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("ReportOnlyRun_DispatchesAuditMissions_AndKeepsEachReportAndCountOnItsTarget", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Fixture fixture = await CreateFixtureAsync(testDb.Driver).ConfigureAwait(false);
                    await AssertThrowsAsync<KeyNotFoundException>(() => fixture.Service.InstallBuiltInAsync(fixture.Owner, "no-such-built-in"), "an unknown key").ConfigureAwait(false);
                    FleetAction audit = await fixture.Service.InstallBuiltInAsync(fixture.Owner, "dependency-audit").ConfigureAwait(false);
                    AssertEqual(fixture.User.Id, audit.UserId, "the installed action is owned by the caller");
                    AssertEqual("Dependency audit", audit.Name);
                    Vessel first = await CreateVesselAsync(fixture, "First").ConfigureAwait(false);
                    Vessel second = await CreateVesselAsync(fixture, "Second").ConfigureAwait(false);

                    FleetActionRun run = await fixture.Service.StartRunAsync(fixture.Owner, audit.Id, new FleetActionRunRequest
                    {
                        RequestId = "request-audit", VesselIds = new List<string> { first.Id, second.Id }
                    }).ConfigureAwait(false);
                    AssertTrue(run.Snapshot.ReportOnly, "a report-only template makes a report-only run");
                    AssertFalse(run.Snapshot.Targets.Any(target => target.RenderedPrompt.Contains(FleetActionBuiltInCatalog.ReportOnlyMarker)), "the marker never reaches a prompt");
                    AssertContains(first.Name, run.Snapshot.Targets[0].RenderedPrompt);

                    FleetActionMissionRunner runner = CreateRunner(fixture);
                    await runner.TickAsync().ConfigureAwait(false);
                    FleetActionRun afterTick = (await fixture.Service.GetRunAsync(fixture.Owner, run.Id).ConfigureAwait(false))!;
                    AssertEqual(1, fixture.Recorder.Dispatched.Count, "concurrency one dispatches one target per tick: "
                        + String.Join("; ", afterTick.State.TargetStates.Select(state => state.Status + " " + state.Reason)));
                    AssertEqual(FleetActionMissionRunner.ReportOnlyMissionMode, fixture.Recorder.Dispatched[0].Mode, "a report-only target runs as an Audit mission");

                    FleetActionRun ended = await FinishTargetsAsync(fixture, run, new Dictionary<string, string>
                    {
                        [first.Id] = "Outdated: example-lib 1.0.\nFINDINGS: 2",
                        [second.Id] = "Everything is current.\nNO FINDINGS"
                    }).ConfigureAwait(false);
                    await runner.TickAsync().ConfigureAwait(false);
                    FleetActionRun reported = (await fixture.Service.GetRunAsync(fixture.Owner, ended.Id).ConfigureAwait(false))!;

                    FleetActionRunTargetState firstState = StateFor(reported, first.Id);
                    FleetActionRunTargetState secondState = StateFor(reported, second.Id);
                    AssertEqual(FleetActionTargetStatusEnum.Completed, firstState.Status);
                    AssertContains("example-lib", firstState.Report!);
                    AssertEqual(2, firstState.FindingsCount);
                    AssertTrue(firstState.HasFindings == true);
                    AssertContains("counts 2 finding", firstState.Reason!);
                    AssertEqual(0, secondState.FindingsCount);
                    AssertTrue(secondState.HasFindings == false);
                    AssertEqual(FleetActionRunStatusEnum.Completed, reported.State.Status);
                }
            }).ConfigureAwait(false);

            await RunTest("FollowUp_TargetsOnlyTheVesselsWithFindings_AndCarriesEachReport", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Fixture fixture = await CreateFixtureAsync(testDb.Driver).ConfigureAwait(false);
                    FleetAction audit = await fixture.Service.InstallBuiltInAsync(fixture.Owner, "test-gap-audit").ConfigureAwait(false);
                    FleetAction fix = await fixture.Service.InstallBuiltInAsync(fixture.Owner, "fix-findings").ConfigureAwait(false);
                    Vessel first = await CreateVesselAsync(fixture, "First").ConfigureAwait(false);
                    Vessel second = await CreateVesselAsync(fixture, "Second").ConfigureAwait(false);
                    Vessel third = await CreateVesselAsync(fixture, "Third").ConfigureAwait(false);
                    FleetActionRun run = await fixture.Service.StartRunAsync(fixture.Owner, audit.Id, new FleetActionRunRequest
                    {
                        RequestId = "request-gaps", VesselIds = new List<string> { first.Id, second.Id, third.Id }
                    }).ConfigureAwait(false);

                    FleetActionFollowUpRequest followUp = new FleetActionFollowUpRequest { RequestId = "request-fix", ActionId = fix.Id };
                    await AssertThrowsAsync<InvalidOperationException>(() => fixture.Service.StartFollowUpAsync(fixture.Owner, run.Id, followUp), "the report-only run has not ended").ConfigureAwait(false);

                    await FinishTargetsAsync(fixture, run, new Dictionary<string, string>
                    {
                        [first.Id] = "Route /health has no test.\nFINDINGS: 1",
                        [second.Id] = "NO FINDINGS",
                        [third.Id] = "I looked around."
                    }).ConfigureAwait(false);
                    await CreateRunner(fixture).TickAsync().ConfigureAwait(false);

                    FleetActionRun next = await fixture.Service.StartFollowUpAsync(fixture.Owner, run.Id, followUp).ConfigureAwait(false);
                    AssertEqual(1, next.Snapshot.Targets.Count, "only the target whose report counted findings, not one with no count");
                    AssertEqual(first.Id, next.Snapshot.Targets[0].VesselId);
                    AssertEqual(fix.Id, next.ActionId);
                    AssertEqual(run.Id, next.Snapshot.FollowUpOfRunId);
                    AssertFalse(next.Snapshot.ReportOnly, "the fix action is not report-only");
                    AssertContains("Route /health has no test.", next.Snapshot.Targets[0].RenderedPrompt, "the prompt carries the vessel's own report");
                    AssertContains("Fix the findings", next.Snapshot.Targets[0].RenderedPrompt);

                    FleetActionRun replay = await fixture.Service.StartFollowUpAsync(fixture.Owner, run.Id, followUp).ConfigureAwait(false);
                    AssertEqual(next.Id, replay.Id, "the same request replays the saved run");
                    await AssertThrowsAsync<InvalidOperationException>(() => fixture.Service.StartFollowUpAsync(fixture.Owner, run.Id,
                        new FleetActionFollowUpRequest { RequestId = "request-fix", ActionId = fix.Id, ReportOnly = true }), "a changed request under the same request ID conflicts").ConfigureAwait(false);
                    await AssertThrowsAsync<InvalidOperationException>(() => fixture.Service.StartFollowUpAsync(fixture.Owner, next.Id,
                        new FleetActionFollowUpRequest { RequestId = "request-again" }), "a follow-up needs a report-only source run").ConfigureAwait(false);
                    await AssertThrowsAsync<KeyNotFoundException>(() => fixture.Service.StartFollowUpAsync(fixture.Owner, "far_missing",
                        new FleetActionFollowUpRequest { RequestId = "request-missing" }), "an unknown source run").ConfigureAwait(false);
                }
            }).ConfigureAwait(false);

            await RunTest("RunRequest_ReportOnlyOverridesTheTemplate_AndAPlainRequestKeepsItsFingerprint", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Fixture fixture = await CreateFixtureAsync(testDb.Driver).ConfigureAwait(false);
                    FleetAction fix = await fixture.Service.InstallBuiltInAsync(fixture.Owner, "fix-findings").ConfigureAwait(false);
                    Vessel vessel = await CreateVesselAsync(fixture, "Only").ConfigureAwait(false);
                    List<string> vessels = new List<string> { vessel.Id };

                    FleetActionRun plain = await fixture.Service.StartRunAsync(fixture.Owner, fix.Id, new FleetActionRunRequest { RequestId = "plain", VesselIds = vessels }).ConfigureAwait(false);
                    AssertFalse(plain.Snapshot.ReportOnly);
                    AssertEqual(FleetActionSnapshotBuilder.Fingerprint(fix.Id, vessels), plain.RequestFingerprint, "a request without the new inputs keeps the plain fingerprint");
                    FleetActionRun forced = await fixture.Service.StartRunAsync(fixture.Owner, fix.Id, new FleetActionRunRequest { RequestId = "forced", VesselIds = vessels, ReportOnly = true }).ConfigureAwait(false);
                    AssertTrue(forced.Snapshot.ReportOnly, "the request can make any action report-only");
                    AssertTrue(forced.RequestFingerprint != plain.RequestFingerprint, "the report mode is part of the fingerprint");
                    await AssertThrowsAsync<InvalidOperationException>(() => fixture.Service.StartRunAsync(fixture.Owner, fix.Id,
                        new FleetActionRunRequest { RequestId = "plain", VesselIds = vessels, ReportOnly = true }), "a changed report mode under the same request ID conflicts").ConfigureAwait(false);
                }
            }).ConfigureAwait(false);

            await RunTest("FailedReportOnlyTarget_DoesNotMarkFindingsOrEnterFollowUp", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Fixture fixture = await CreateFixtureAsync(testDb.Driver).ConfigureAwait(false);
                    FleetAction audit = await fixture.Service.InstallBuiltInAsync(fixture.Owner, "dependency-audit").ConfigureAwait(false);
                    FleetAction fix = await fixture.Service.InstallBuiltInAsync(fixture.Owner, "fix-findings").ConfigureAwait(false);
                    Vessel first = await CreateVesselAsync(fixture, "FailedFirst").ConfigureAwait(false);
                    Vessel second = await CreateVesselAsync(fixture, "PassedSecond").ConfigureAwait(false);

                    FleetActionRun run = await fixture.Service.StartRunAsync(fixture.Owner, audit.Id, new FleetActionRunRequest
                    {
                        RequestId = "request-failed-audit",
                        VesselIds = new List<string> { first.Id, second.Id }
                    }).ConfigureAwait(false);

                    FleetActionRun current = (await fixture.Service.GetRunAsync(fixture.Owner, run.Id).ConfigureAwait(false))!;
                    FleetActionRunState claimed = new FleetActionRunState { Status = FleetActionRunStatusEnum.Running, StartedUtc = DateTime.UtcNow };
                    foreach (FleetActionRunTargetState existing in current.State.TargetStates)
                    {
                        claimed.TargetStates.Add(new FleetActionRunTargetState
                        {
                            TargetId = existing.TargetId,
                            Status = FleetActionTargetStatusEnum.Dispatching,
                            DispatchStartedUtc = DateTime.UtcNow
                        });
                    }
                    current = await fixture.Database.FleetActionRuns.TryCompareExchangeStateAsync(
                        current.TenantId, current.UserId, current.Id, current.Revision, claimed).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("The test could not claim its targets.");

                    FleetActionRunState state = new FleetActionRunState { Status = FleetActionRunStatusEnum.Running, StartedUtc = DateTime.UtcNow };
                    foreach (FleetActionRunTarget target in run.Snapshot.Targets)
                    {
                        bool isFailedTarget = target.VesselId == first.Id;
                        Voyage targetVoyage = await fixture.Database.Voyages.CreateAsync(new Voyage("Target " + target.VesselNameSnapshot)
                        {
                            TenantId = fixture.Owner.TenantId,
                            UserId = fixture.User.Id,
                            Status = isFailedTarget ? VoyageStatusEnum.Failed : VoyageStatusEnum.Complete
                        }).ConfigureAwait(false);
                        await fixture.Database.Missions.CreateAsync(new Mission
                        {
                            TenantId = fixture.Owner.TenantId,
                            UserId = fixture.User.Id,
                            VesselId = target.VesselId,
                            VoyageId = targetVoyage.Id,
                            Title = "Report",
                            Status = isFailedTarget ? MissionStatusEnum.Failed : MissionStatusEnum.Complete,
                            AgentOutput = isFailedTarget ? "Partial failure.\nFINDINGS: 2" : "Passed finding.\nFINDINGS: 1"
                        }).ConfigureAwait(false);
                        state.TargetStates.Add(new FleetActionRunTargetState
                        {
                            TargetId = target.TargetId,
                            Status = FleetActionTargetStatusEnum.Running,
                            VoyageId = targetVoyage.Id,
                            DispatchStartedUtc = DateTime.UtcNow,
                            StartedUtc = DateTime.UtcNow
                        });
                    }

                    await fixture.Database.FleetActionRuns.TryCompareExchangeStateAsync(
                        current.TenantId, current.UserId, current.Id, current.Revision, state).ConfigureAwait(false);
                    await CreateRunner(fixture).TickAsync().ConfigureAwait(false);

                    FleetActionRun reconciled = (await fixture.Service.GetRunAsync(fixture.Owner, run.Id).ConfigureAwait(false))!;
                    FleetActionRunTargetState failedState = StateFor(reconciled, first.Id);
                    FleetActionRunTargetState passedState = StateFor(reconciled, second.Id);
                    AssertEqual(FleetActionTargetStatusEnum.Failed, failedState.Status);
                    AssertNull(failedState.FindingsCount, "Failed target must not record findings.");
                    AssertNull(failedState.HasFindings, "Failed target must not set HasFindings.");
                    AssertEqual(1, passedState.FindingsCount);
                    AssertTrue(passedState.HasFindings == true);

                    FleetActionRun followUp = await fixture.Service.StartFollowUpAsync(fixture.Owner, run.Id, new FleetActionFollowUpRequest
                    {
                        RequestId = "request-followup-after-partial-fail",
                        ActionId = fix.Id
                    }).ConfigureAwait(false);
                    AssertEqual(1, followUp.Snapshot.Targets.Count, "Follow-up includes only the succeeded target with findings.");
                    AssertEqual(second.Id, followUp.Snapshot.Targets[0].VesselId);
                }
            }).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        private static async Task<Fixture> CreateFixtureAsync(DatabaseDriver database)
        {
            TenantMetadata tenant = await database.Tenants.CreateAsync(new TenantMetadata("Built-in action test")).ConfigureAwait(false);
            UserMaster user = await database.Users.CreateAsync(new UserMaster(tenant.Id, "built-in-" + Guid.NewGuid().ToString("N") + "@example.invalid", "test-password")
            {
                IsAdmin = true,
                Active = true
            }).ConfigureAwait(false);
            IAdmiralService admiral = DispatchProxy.Create<IAdmiralService, RecordingAdmiral>();
            ArmadaSettings settings = new ArmadaSettings();
            settings.CodeIndex.Enabled = false;
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            FleetActionService service = new FleetActionService(database, admiral);
            AuthContext owner = AuthContext.Authenticated(tenant.Id, user.Id, true, user.IsTenantAdmin, "Session");
            await database.Captains.CreateAsync(new Captain("built-in-worker")
            {
                TenantId = tenant.Id,
                UserId = user.Id,
                AllowedPersonas = "[\"Worker\"]",
                PreferredPersona = "Worker",
                Tier = CaptainTierEnum.Premium
            }).ConfigureAwait(false);
            return new Fixture(database, service, owner, user, admiral, settings, logging);
        }

        private static async Task<Vessel> CreateVesselAsync(Fixture fixture, string name)
        {
            return await fixture.Database.Vessels.CreateAsync(new Vessel(name + " " + Guid.NewGuid().ToString("N"), "https://example.invalid/" + Guid.NewGuid().ToString("N") + ".git")
            {
                TenantId = fixture.Owner.TenantId,
                UserId = fixture.User.Id
            }).ConfigureAwait(false);
        }

        private static FleetActionMissionRunner CreateRunner(Fixture fixture)
        {
            MissionOperations operations = new MissionOperations(fixture.Database, fixture.Settings, null, null, null, fixture.Logging);
            VoyageDispatchService dispatcher = new VoyageDispatchService(fixture.Database, fixture.Admiral, fixture.Logging, settings: fixture.Settings);
            return new FleetActionMissionRunner(fixture.Database, fixture.Service, fixture.Admiral, dispatcher, operations, fixture.Settings, fixture.Logging);
        }

        // Moves every target through Dispatching to Running against its own completed voyage whose one mission left
        // the given output.
        private static async Task<FleetActionRun> FinishTargetsAsync(Fixture fixture, FleetActionRun run, Dictionary<string, string> outputs)
        {
            FleetActionRun current = (await fixture.Service.GetRunAsync(fixture.Owner, run.Id).ConfigureAwait(false))!;
            FleetActionRunState claimed = new FleetActionRunState { Status = FleetActionRunStatusEnum.Running, StartedUtc = DateTime.UtcNow };
            foreach (FleetActionRunTargetState existing in current.State.TargetStates)
            {
                claimed.TargetStates.Add(new FleetActionRunTargetState
                {
                    TargetId = existing.TargetId,
                    Status = existing.Status == FleetActionTargetStatusEnum.Pending ? FleetActionTargetStatusEnum.Dispatching : existing.Status,
                    VoyageId = existing.VoyageId,
                    DispatchStartedUtc = existing.DispatchStartedUtc ?? DateTime.UtcNow,
                    StartedUtc = existing.StartedUtc
                });
            }
            current = await fixture.Database.FleetActionRuns.TryCompareExchangeStateAsync(current.TenantId, current.UserId, current.Id, current.Revision, claimed).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The test could not claim its targets.");
            FleetActionRunState state = new FleetActionRunState { Status = FleetActionRunStatusEnum.Running, StartedUtc = DateTime.UtcNow };
            foreach (FleetActionRunTarget target in run.Snapshot.Targets)
            {
                string? dispatchedVoyageId = current.State.TargetStates.Single(item => item.TargetId == target.TargetId).VoyageId;
                Voyage completed = new Voyage("Report " + target.VesselNameSnapshot)
                {
                    TenantId = fixture.Owner.TenantId, UserId = fixture.User.Id, Status = VoyageStatusEnum.Complete
                };
                if (dispatchedVoyageId != null) completed.Id = dispatchedVoyageId;
                Voyage voyage = await fixture.Database.Voyages.CreateAsync(completed).ConfigureAwait(false);
                await fixture.Database.Missions.CreateAsync(new Mission
                {
                    TenantId = fixture.Owner.TenantId, UserId = fixture.User.Id, VesselId = target.VesselId, VoyageId = voyage.Id,
                    Title = "Report", Status = MissionStatusEnum.Complete, AgentOutput = outputs[target.VesselId]
                }).ConfigureAwait(false);
                state.TargetStates.Add(new FleetActionRunTargetState
                {
                    TargetId = target.TargetId, Status = FleetActionTargetStatusEnum.Running, VoyageId = voyage.Id,
                    DispatchStartedUtc = DateTime.UtcNow, StartedUtc = DateTime.UtcNow
                });
            }

            return await fixture.Database.FleetActionRuns.TryCompareExchangeStateAsync(current.TenantId, current.UserId, current.Id, current.Revision, state).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The test could not attach its voyages.");
        }

        private static FleetActionRunTargetState StateFor(FleetActionRun run, string vesselId)
        {
            string targetId = run.Snapshot.Targets.Single(target => target.VesselId == vesselId).TargetId;
            return run.State.TargetStates.Single(state => state.TargetId == targetId);
        }

        #endregion

        #region Private-Classes

        private sealed class Fixture
        {
            public DatabaseDriver Database { get; }

            public FleetActionService Service { get; }

            public AuthContext Owner { get; }

            public UserMaster User { get; }

            public IAdmiralService Admiral { get; }

            public RecordingAdmiral Recorder => (RecordingAdmiral)(object)Admiral;

            public ArmadaSettings Settings { get; }

            public LoggingModule Logging { get; }

            public Fixture(DatabaseDriver database, FleetActionService service, AuthContext owner, UserMaster user, IAdmiralService admiral, ArmadaSettings settings, LoggingModule logging)
            {
                Database = database;
                Service = service;
                Owner = owner;
                User = user;
                Admiral = admiral;
                Settings = settings;
                Logging = logging;
            }
        }

        #endregion
    }
}
