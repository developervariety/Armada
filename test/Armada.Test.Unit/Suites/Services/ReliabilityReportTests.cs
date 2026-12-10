namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;
    using Microsoft.Data.Sqlite;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;

    /// <summary>
    /// The read-only reliability reports: the production projection of attempts and facts, the model scorecard, the
    /// pipeline report, and who may read them.
    /// </summary>
    public sealed class ReliabilityReportTests : TestSuite
    {
        #region Public-Members

        /// <inheritdoc />
        public override string Name => "Reliability Reports";

        #endregion

        #region Private-Members

        private static readonly DateTime _Now = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("Projection_ExcludesEvaluationAndOrphanAttempts_AndReadsProductionFacts", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    DateTime started = DateTime.UtcNow.AddHours(-2);
                    Mission production = await testDb.Driver.Missions.CreateAsync(new Mission("production", "d")
                    {
                        Persona = "Worker", Status = MissionStatusEnum.Complete, StageOrder = 1
                    }).ConfigureAwait(false);
                    Mission evaluation = await testDb.Driver.Missions.CreateAsync(new Mission("evaluation", "d")
                    {
                        Persona = "Worker", Status = MissionStatusEnum.Complete, IsEvaluation = true
                    }).ConfigureAwait(false);
                    await testDb.Driver.MissionAttempts.CreateAsync(Attempt(production.Id, "model-a", started, MissionAttemptOutcomeEnum.Completed)).ConfigureAwait(false);
                    await testDb.Driver.MissionAttempts.CreateAsync(Attempt(evaluation.Id, "model-a", started, MissionAttemptOutcomeEnum.Completed)).ConfigureAwait(false);
                    await testDb.Driver.MissionAttempts.CreateAsync(Attempt("msn_missing", "model-a", started, MissionAttemptOutcomeEnum.Failed)).ConfigureAwait(false);
                    await testDb.Driver.MissionAttemptFacts.CreateAsync(Fact(production.Id, MissionAttemptFactTypeEnum.Retried)).ConfigureAwait(false);
                    await testDb.Driver.MissionAttemptFacts.CreateAsync(Fact(production.Id, MissionAttemptFactTypeEnum.Landed)).ConfigureAwait(false);
                    await testDb.Driver.MissionAttemptFacts.CreateAsync(Fact(evaluation.Id, MissionAttemptFactTypeEnum.Retried)).ConfigureAwait(false);

                    ReliabilityAttemptProjection source = new ReliabilityAttemptProjection(() => new SqliteConnection(testDb.ConnectionString), DatabaseTypeEnum.Sqlite);
                    ReliabilityProjection projection = await source.ReadAsync(started.AddHours(-1), DateTime.UtcNow.AddMinutes(1), null, 100).ConfigureAwait(false);

                    AssertEqual(1, projection.Attempts.Count, "only the production attempt is projected");
                    AssertEqual(production.Id, projection.Attempts[0].MissionId);
                    AssertEqual("Worker", projection.Attempts[0].Persona, "the persona falls back to the mission persona");
                    AssertEqual(MissionStatusEnum.Complete, projection.Attempts[0].MissionStatus);
                    AssertEqual(1, projection.Attempts[0].StageOrder);
                    AssertEqual(1, projection.ExcludedEvaluationAttempts, "the evaluation attempt is counted as excluded");
                    AssertEqual(1, projection.ExcludedOrphanAttempts, "the attempt with no mission is counted as excluded");
                    AssertFalse(projection.Truncated);
                    AssertEqual(1, projection.FactsByMission.Count, "facts are read for the projected production mission only");
                    AssertEqual(1, projection.FactsByMission[production.Id].Retried);
                    AssertEqual(1, projection.FactsByMission[production.Id].Landed);

                    ReliabilityProjection outside = await source.ReadAsync(started.AddHours(1), DateTime.UtcNow.AddMinutes(1), null, 100).ConfigureAwait(false);
                    AssertEqual(0, outside.Attempts.Count, "an attempt started before the window is not read");
                    ReliabilityProjection otherTenant = await source.ReadAsync(started.AddHours(-1), DateTime.UtcNow.AddMinutes(1), "ten_other_example", 100).ConfigureAwait(false);
                    AssertEqual(0, otherTenant.Attempts.Count, "the tenant filter applies");
                }
            }).ConfigureAwait(false);

            await RunTest("Projection_MarksATruncatedRead", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    DateTime started = DateTime.UtcNow.AddHours(-1);
                    for (int i = 0; i < 3; i++)
                    {
                        Mission mission = await testDb.Driver.Missions.CreateAsync(new Mission("m" + i, "d")).ConfigureAwait(false);
                        await testDb.Driver.MissionAttempts.CreateAsync(Attempt(mission.Id, "model-a", started.AddMinutes(i), MissionAttemptOutcomeEnum.Completed)).ConfigureAwait(false);
                    }

                    ReliabilityAttemptProjection source = new ReliabilityAttemptProjection(() => new SqliteConnection(testDb.ConnectionString), DatabaseTypeEnum.Sqlite);
                    ReliabilityProjection projection = await source.ReadAsync(started.AddHours(-1), DateTime.UtcNow.AddMinutes(1), null, 2).ConfigureAwait(false);
                    AssertEqual(2, projection.Attempts.Count);
                    AssertTrue(projection.Truncated, "a read that hit its limit says so");
                }
            }).ConfigureAwait(false);

            await RunTest("Scorecard_GroupsByModel_WithRatesDurationsOutcomesAndFacts", () =>
            {
                ReliabilityProjection projection = SampleProjection();
                ModelReliabilityScorecard scorecard = ModelReliabilityScorecardService.Build(AdminScope(null), projection, _Now);

                AssertEqual(5, scorecard.Attempts);
                AssertEqual(4, scorecard.ExcludedEvaluationAttempts, "the projection's exclusions are reported");
                AssertEqual("model-a,(unknown)", String.Join(",", scorecard.Models.Select(m => m.Model)), "models order by attempts");
                ModelReliabilityRow a = scorecard.Models[0];
                AssertEqual(4, a.Stats.Attempts);
                AssertEqual(2, a.Stats.Completed);
                AssertEqual(1, a.Stats.Failed);
                AssertEqual(1, a.Stats.Interrupted);
                AssertEqual(0.5, a.Stats.CompletionRate!.Value, "completion rate counts ended attempts");
                AssertTrue(a.Stats.CompletionRateLower95!.Value > 0 && a.Stats.CompletionRateLower95.Value < 0.5, "the Wilson bound sits below the rate");
                AssertEqual(3, a.Missions);
                AssertEqual(2, a.Captains);
                AssertEqual(1, a.Outcomes.Landed, "a landed fact counts as Landed before the status");
                AssertEqual(1, a.Outcomes.Failed);
                AssertEqual(1, a.Outcomes.Open);
                AssertEqual(2, a.Repairs);
                AssertEqual(1, a.Escalations);
                AssertEqual(1, a.ReviewDenials);
                AssertEqual("timeout", a.TopReasonCodes[0].ReasonCode);
                AssertEqual(2, a.TopReasonCodes[0].Count);
                AssertEqual("Judge,Worker", String.Join(",", a.Personas.Select(p => p.Persona)));
                AssertEqual(60000L, a.Stats.MedianDurationMs!.Value);

                ModelReliabilityScorecard judges = ModelReliabilityScorecardService.Build(AdminScope(new ReliabilityQuery { Persona = "judge" }), projection, _Now);
                AssertEqual(1, judges.Attempts, "the persona filter is exact and ignores case");
                ModelReliabilityScorecard byModel = ModelReliabilityScorecardService.Build(AdminScope(new ReliabilityQuery { Model = "MODEL" }), projection, _Now);
                AssertEqual(4, byModel.Attempts, "the model filter is a substring that ignores case");
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("Pipelines_GroupVoyagesByStageShape_AndReportEachStage", () =>
            {
                ReliabilityProjection projection = SampleProjection();
                PipelineReliabilityReport report = PipelineReliabilityService.Build(AdminScope(null), projection, _Now);

                AssertEqual("Worker,Worker > Judge", String.Join(",", report.Pipelines.Select(p => p.Pipeline)), "pipelines order by voyages");
                PipelineReliabilityRow staged = report.Pipelines[1];
                AssertEqual(1, staged.Voyages);
                AssertEqual(2, staged.Missions);
                AssertEqual("Worker,Judge", String.Join(",", staged.Stages.Select(s => s.Persona)), "stages follow stage order");
                AssertEqual(1, staged.Stages[0].StageOrder);
                AssertEqual(2, staged.Stages[0].Stats.Attempts, "the retried Worker stage has two attempts");
                AssertEqual(2, staged.Stages[0].Repairs);
                AssertEqual(1, staged.Stages[1].ReviewDenials);
                AssertEqual(2, report.Pipelines[0].Voyages, "a mission with no voyage is its own one-stage pipeline");

                PipelineReliabilityReport judges = PipelineReliabilityService.Build(AdminScope(new ReliabilityQuery { Persona = "Judge" }), projection, _Now);
                AssertEqual("Worker > Judge", judges.Pipelines.Single().Pipeline, "the shape is taken before the persona filter");

                List<ReliabilityAttemptRow> repeated = new List<ReliabilityAttemptRow>
                {
                    Row("m1", "v", "Worker", 1, null), Row("m2", "v", "worker", 2, null), Row("m3", "v", null, null, null)
                };
                AssertEqual("Worker > (none)", PipelineReliabilityService.Shape(repeated), "a repeated persona is written once and a missing order sorts last");
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("Scope_AllowsAdministratorsOnly_AndBoundsTheWindow", () =>
            {
                AuthContext admin = AuthContext.Authenticated("ten_default_example", "usr_example", true, false, "Bearer");
                AuthContext tenantAdmin = AuthContext.Authenticated("ten_own_example", "usr_example", false, true, "Bearer");
                AuthContext member = AuthContext.Authenticated("ten_own_example", "usr_example", false, false, "Bearer");
                AuthContext mission = AuthContext.Authenticated("ten_own_example", "usr_example", true, false, "Bearer");
                mission.MissionId = "msn_example";

                AssertEqual(null, ReliabilityReportScope.Resolve(admin, null, _Now).TenantId, "a global administrator reads every tenant by default");
                AssertEqual("ten_x_example", ReliabilityReportScope.Resolve(admin, new ReliabilityQuery { TenantId = "ten_x_example" }, _Now).TenantId);
                AssertEqual("ten_own_example", ReliabilityReportScope.Resolve(tenantAdmin, null, _Now).TenantId, "a tenant administrator reads their own tenant");
                AssertThrows<UnauthorizedAccessException>(() => ReliabilityReportScope.Resolve(tenantAdmin, new ReliabilityQuery { TenantId = "ten_x_example" }, _Now), "another tenant is refused");
                AssertThrows<UnauthorizedAccessException>(() => ReliabilityReportScope.Resolve(member, null, _Now), "a member is refused");
                AssertThrows<UnauthorizedAccessException>(() => ReliabilityReportScope.Resolve(mission, null, _Now), "a mission caller is refused");
                AssertThrows<UnauthorizedAccessException>(() => ReliabilityReportScope.Resolve(new AuthContext(), null, _Now), "an anonymous caller is refused");
                AssertThrows<ArgumentException>(() => ReliabilityReportScope.Resolve(admin, new ReliabilityQuery { FromUtc = _Now, ToUtc = _Now }, _Now), "an empty window");
                AssertThrows<ArgumentException>(() => ReliabilityReportScope.Resolve(admin, new ReliabilityQuery { FromUtc = _Now.AddDays(-181), ToUtc = _Now }, _Now), "a window over 180 days");
                ReliabilityReportScope scope = ReliabilityReportScope.Resolve(admin, null, _Now);
                AssertEqual(_Now.AddDays(-30), scope.FromUtc, "the default window is 30 days");
                AssertEqual(0.0, ReliabilityAttemptStats.WilsonLowerBound(0, 0));
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        private static ReliabilityReportScope AdminScope(ReliabilityQuery? query)
        {
            return ReliabilityReportScope.Resolve(AuthContext.Authenticated("ten_default_example", "usr_example", true, false, "Bearer"), query, _Now);
        }

        /// <summary>
        /// Model A: a staged voyage (Worker retried twice then completed and landed; Judge denied once, still open)
        /// and a single failed mission. An unknown model: one completed mission with no voyage.
        /// </summary>
        private static ReliabilityProjection SampleProjection()
        {
            ReliabilityProjection projection = new ReliabilityProjection { FromUtc = _Now.AddDays(-30), ToUtc = _Now, ExcludedEvaluationAttempts = 4 };
            projection.Attempts.Add(Row("msn_w", "vyg_staged", "Worker", 1, MissionStatusEnum.Complete, "model-a", "cpt_one", MissionAttemptOutcomeEnum.Interrupted, "timeout", 30000));
            projection.Attempts.Add(Row("msn_w", "vyg_staged", "Worker", 1, MissionStatusEnum.Complete, "model-a", "cpt_one", MissionAttemptOutcomeEnum.Completed, null, 60000));
            projection.Attempts.Add(Row("msn_j", "vyg_staged", "Judge", 2, MissionStatusEnum.Review, "model-a", "cpt_two", MissionAttemptOutcomeEnum.Completed, null, 90000));
            projection.Attempts.Add(Row("msn_f", null, "Worker", null, MissionStatusEnum.Failed, "model-a", "cpt_one", MissionAttemptOutcomeEnum.Failed, "timeout", 120000));
            projection.Attempts.Add(Row("msn_u", null, "Worker", null, MissionStatusEnum.Complete, null, "cpt_three", MissionAttemptOutcomeEnum.Completed, null, 1000));
            projection.FactsByMission["msn_w"] = new ReliabilityMissionFacts { MissionId = "msn_w", Retried = 2, Restarted = 1, Landed = 1 };
            projection.FactsByMission["msn_j"] = new ReliabilityMissionFacts { MissionId = "msn_j", ReviewDenied = 1 };
            return projection;
        }

        private static ReliabilityAttemptRow Row(string missionId, string? voyageId, string? persona, int? stageOrder, MissionStatusEnum? status,
            string? model = "model-a", string? captainId = "cpt_one", MissionAttemptOutcomeEnum outcome = MissionAttemptOutcomeEnum.Completed,
            string? reason = null, long durationMs = 1000)
        {
            DateTime started = _Now.AddHours(-1);
            return new ReliabilityAttemptRow
            {
                AttemptId = "mat_" + Guid.NewGuid().ToString("N"),
                MissionId = missionId,
                VoyageId = voyageId,
                Persona = persona,
                StageOrder = stageOrder,
                MissionStatus = status,
                Model = model,
                Runtime = "ClaudeCode",
                CaptainId = captainId,
                Outcome = outcome,
                ReasonCode = reason,
                StartedUtc = started,
                EndedUtc = outcome == MissionAttemptOutcomeEnum.Running ? null : started.AddMilliseconds(durationMs)
            };
        }

        private static MissionAttemptProvenance Attempt(string missionId, string model, DateTime started, MissionAttemptOutcomeEnum outcome)
        {
            return new MissionAttemptProvenance
            {
                MissionId = missionId,
                Model = model,
                Runtime = "ClaudeCode",
                StartedUtc = started,
                EndedUtc = started.AddMinutes(1),
                Outcome = outcome
            };
        }

        private static MissionAttemptFact Fact(string missionId, MissionAttemptFactTypeEnum type)
        {
            return new MissionAttemptFact { MissionId = missionId, RootMissionId = missionId, FactType = type };
        }

        #endregion
    }
}
