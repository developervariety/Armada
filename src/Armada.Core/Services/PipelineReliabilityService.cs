namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Database.Interfaces;
    using Armada.Core.Models;

    /// <summary>
    /// Read-only pipeline reliability metrics over the same production projection as the model scorecard. A voyage's
    /// pipeline shape is the personas of its missions that ran in the window, in stage order. For each shape and each
    /// stage persona it reports attempt durations, repairs (automatic re-runs), escalations (operator restarts),
    /// reviewer denials and where the missions ended. Evaluation missions are excluded. It writes nothing.
    /// </summary>
    public sealed class PipelineReliabilityService
    {
        #region Public-Members

        /// <summary>Separator between the personas of a pipeline shape.</summary>
        public const string ShapeSeparator = " > ";

        #endregion

        #region Private-Members

        private readonly IReliabilityAttemptSource _Source;
        private readonly Func<DateTime> _Clock;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="source">Production attempt projection.</param>
        /// <param name="clock">UTC clock, or null for <see cref="DateTime.UtcNow"/>.</param>
        /// <exception cref="ArgumentNullException">Thrown when source is null.</exception>
        public PipelineReliabilityService(IReliabilityAttemptSource source, Func<DateTime>? clock = null)
        {
            _Source = source ?? throw new ArgumentNullException(nameof(source));
            _Clock = clock ?? (() => DateTime.UtcNow);
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Build the report for one caller.
        /// </summary>
        /// <param name="auth">Caller.</param>
        /// <param name="query">Window, scope and filters, or null for the defaults.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The report.</returns>
        public async Task<PipelineReliabilityReport> BuildAsync(AuthContext auth, ReliabilityQuery? query, CancellationToken token = default)
        {
            ReliabilityReportScope scope = ReliabilityReportScope.Resolve(auth, query, _Clock());
            ReliabilityProjection projection = await scope.ReadAsync(_Source, token).ConfigureAwait(false);
            return Build(scope, projection, _Clock());
        }

        /// <summary>
        /// Build a report from a projection already read. The pipeline shape is computed from every production
        /// attempt of a voyage before the model and persona filters apply, so a filter never changes a shape.
        /// </summary>
        /// <param name="scope">Scope the projection was read under.</param>
        /// <param name="projection">Projection.</param>
        /// <param name="generatedUtc">Build time.</param>
        /// <returns>The report.</returns>
        public static PipelineReliabilityReport Build(ReliabilityReportScope scope, ReliabilityProjection projection, DateTime generatedUtc)
        {
            if (scope == null) throw new ArgumentNullException(nameof(scope));
            if (projection == null) throw new ArgumentNullException(nameof(projection));

            Dictionary<string, string> shapeByVoyage = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (IGrouping<string, ReliabilityAttemptRow> voyage in projection.Attempts.GroupBy(VoyageKey, StringComparer.Ordinal))
                shapeByVoyage[voyage.Key] = Shape(voyage);

            List<ReliabilityAttemptRow> rows = scope.Filter(projection.Attempts);
            PipelineReliabilityReport report = new PipelineReliabilityReport
            {
                FromUtc = projection.FromUtc,
                ToUtc = projection.ToUtc,
                TenantId = projection.TenantId,
                GeneratedUtc = generatedUtc,
                Attempts = rows.Count,
                ExcludedEvaluationAttempts = projection.ExcludedEvaluationAttempts,
                ExcludedOrphanAttempts = projection.ExcludedOrphanAttempts,
                Truncated = projection.Truncated
            };

            foreach (IGrouping<string, ReliabilityAttemptRow> pipeline in rows.GroupBy(row => shapeByVoyage[VoyageKey(row)], StringComparer.Ordinal))
            {
                List<ReliabilityAttemptRow> pipelineRows = pipeline.ToList();
                PipelineReliabilityRow row = new PipelineReliabilityRow
                {
                    Pipeline = pipeline.Key,
                    Voyages = pipelineRows.Select(VoyageKey).Distinct(StringComparer.Ordinal).Count(),
                    Stats = ReliabilityAttemptStats.From(pipelineRows)
                };
                MissionTotals totals = CountMissions(pipelineRows, projection);
                row.Missions = totals.Missions;
                row.Outcomes = totals.Outcomes;
                row.Repairs = totals.Repairs;
                row.Escalations = totals.Escalations;
                row.ReviewDenials = totals.ReviewDenials;

                foreach (IGrouping<string, ReliabilityAttemptRow> stage in pipelineRows.GroupBy(item => ReliabilityReportScope.PersonaLabel(item.Persona), StringComparer.OrdinalIgnoreCase))
                {
                    List<ReliabilityAttemptRow> stageRows = stage.ToList();
                    MissionTotals stageTotals = CountMissions(stageRows, projection);
                    row.Stages.Add(new PipelineStageReliabilityRow
                    {
                        Persona = stage.Key,
                        StageOrder = stageRows.Where(item => item.StageOrder.HasValue).Select(item => item.StageOrder).Min(),
                        Missions = stageTotals.Missions,
                        Stats = ReliabilityAttemptStats.From(stageRows),
                        Outcomes = stageTotals.Outcomes,
                        Repairs = stageTotals.Repairs,
                        Escalations = stageTotals.Escalations,
                        ReviewDenials = stageTotals.ReviewDenials
                    });
                }

                row.Stages = row.Stages.OrderBy(item => item.StageOrder ?? Int32.MaxValue).ThenBy(item => item.Persona, StringComparer.OrdinalIgnoreCase).ToList();
                report.Pipelines.Add(row);
            }

            report.Pipelines = report.Pipelines.OrderByDescending(item => item.Voyages).ThenBy(item => item.Pipeline, StringComparer.Ordinal).ToList();
            return report;
        }

        /// <summary>
        /// The pipeline shape of one voyage's attempts: each mission's persona ordered by stage order (missions
        /// without a stage order last), with a persona repeated in a row written once.
        /// </summary>
        /// <param name="rows">Attempts of one voyage.</param>
        /// <returns>The shape.</returns>
        public static string Shape(IEnumerable<ReliabilityAttemptRow> rows)
        {
            if (rows == null) throw new ArgumentNullException(nameof(rows));
            List<ReliabilityAttemptRow> missions = rows.GroupBy(item => item.MissionId, StringComparer.Ordinal)
                .Select(group => group.First())
                .OrderBy(item => item.StageOrder ?? Int32.MaxValue)
                .ThenBy(item => item.StartedUtc)
                .ToList();
            List<string> personas = new List<string>();
            foreach (ReliabilityAttemptRow mission in missions)
            {
                string persona = ReliabilityReportScope.PersonaLabel(mission.Persona);
                if (personas.Count > 0 && String.Equals(personas[personas.Count - 1], persona, StringComparison.OrdinalIgnoreCase)) continue;
                personas.Add(persona);
            }

            return String.Join(ShapeSeparator, personas);
        }

        #endregion

        #region Private-Methods

        private static string VoyageKey(ReliabilityAttemptRow row)
        {
            return String.IsNullOrWhiteSpace(row.VoyageId) ? "mission:" + row.MissionId : row.VoyageId!;
        }

        private static MissionTotals CountMissions(IEnumerable<ReliabilityAttemptRow> rows, ReliabilityProjection projection)
        {
            MissionTotals totals = new MissionTotals();
            foreach (ReliabilityAttemptRow mission in rows.GroupBy(item => item.MissionId, StringComparer.Ordinal).Select(group => group.Last()))
            {
                totals.Missions++;
                projection.FactsByMission.TryGetValue(mission.MissionId, out ReliabilityMissionFacts? facts);
                totals.Outcomes.Add(mission.MissionStatus, facts);
                if (facts == null) continue;
                totals.Repairs += facts.Retried;
                totals.Escalations += facts.Restarted;
                totals.ReviewDenials += facts.ReviewDenied;
            }

            return totals;
        }

        #endregion

        #region Private-Types

        private sealed class MissionTotals
        {
            public int Missions { get; set; } = 0;

            public ReliabilityOutcomeCounts Outcomes { get; set; } = new ReliabilityOutcomeCounts();

            public int Repairs { get; set; } = 0;

            public int Escalations { get; set; } = 0;

            public int ReviewDenials { get; set; } = 0;
        }

        #endregion
    }
}
