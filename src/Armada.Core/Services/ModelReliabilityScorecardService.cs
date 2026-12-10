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
    /// Read-only reliability scorecard keyed by model string, with a per-persona split. It reads the shared production
    /// projection (attempt provenance joined with missions, evaluation missions excluded) and the mission attempt facts,
    /// and writes nothing.
    /// </summary>
    public sealed class ModelReliabilityScorecardService
    {
        #region Private-Members

        private const int _TopReasonCodes = 5;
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
        public ModelReliabilityScorecardService(IReliabilityAttemptSource source, Func<DateTime>? clock = null)
        {
            _Source = source ?? throw new ArgumentNullException(nameof(source));
            _Clock = clock ?? (() => DateTime.UtcNow);
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Build the scorecard for one caller.
        /// </summary>
        /// <param name="auth">Caller.</param>
        /// <param name="query">Window, scope and filters, or null for the defaults.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The scorecard.</returns>
        public async Task<ModelReliabilityScorecard> BuildAsync(AuthContext auth, ReliabilityQuery? query, CancellationToken token = default)
        {
            ReliabilityReportScope scope = ReliabilityReportScope.Resolve(auth, query, _Clock());
            ReliabilityProjection projection = await scope.ReadAsync(_Source, token).ConfigureAwait(false);
            return Build(scope, projection, _Clock());
        }

        /// <summary>
        /// Build a scorecard from a projection already read.
        /// </summary>
        /// <param name="scope">Scope the projection was read under.</param>
        /// <param name="projection">Projection.</param>
        /// <param name="generatedUtc">Build time.</param>
        /// <returns>The scorecard.</returns>
        public static ModelReliabilityScorecard Build(ReliabilityReportScope scope, ReliabilityProjection projection, DateTime generatedUtc)
        {
            if (scope == null) throw new ArgumentNullException(nameof(scope));
            if (projection == null) throw new ArgumentNullException(nameof(projection));
            List<ReliabilityAttemptRow> rows = scope.Filter(projection.Attempts);
            ModelReliabilityScorecard scorecard = new ModelReliabilityScorecard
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

            foreach (IGrouping<string, ReliabilityAttemptRow> group in rows.GroupBy(row => ReliabilityReportScope.ModelLabel(row.Model), StringComparer.Ordinal))
            {
                List<ReliabilityAttemptRow> modelRows = group.ToList();
                ModelReliabilityRow row = new ModelReliabilityRow
                {
                    Model = group.Key,
                    Runtimes = modelRows.Select(item => item.Runtime).Where(item => !String.IsNullOrWhiteSpace(item))
                        .Select(item => item!.Trim()).Distinct(StringComparer.Ordinal).OrderBy(item => item, StringComparer.Ordinal).ToList(),
                    Captains = modelRows.Select(item => item.CaptainId).Where(item => !String.IsNullOrWhiteSpace(item)).Distinct(StringComparer.Ordinal).Count(),
                    Stats = ReliabilityAttemptStats.From(modelRows),
                    TopReasonCodes = modelRows.Where(item => !String.IsNullOrWhiteSpace(item.ReasonCode))
                        .GroupBy(item => item.ReasonCode!, StringComparer.Ordinal)
                        .Select(reason => new ReliabilityReasonCount { ReasonCode = reason.Key, Count = reason.Count() })
                        .OrderByDescending(reason => reason.Count).ThenBy(reason => reason.ReasonCode, StringComparer.Ordinal)
                        .Take(_TopReasonCodes).ToList()
                };

                List<ReliabilityAttemptRow> missions = DistinctMissions(modelRows);
                row.Missions = missions.Count;
                foreach (ReliabilityAttemptRow mission in missions)
                {
                    projection.FactsByMission.TryGetValue(mission.MissionId, out ReliabilityMissionFacts? facts);
                    row.Outcomes.Add(mission.MissionStatus, facts);
                    if (facts == null) continue;
                    row.Repairs += facts.Retried;
                    row.Escalations += facts.Restarted;
                    row.ReviewDenials += facts.ReviewDenied;
                }

                foreach (IGrouping<string, ReliabilityAttemptRow> persona in modelRows.GroupBy(item => ReliabilityReportScope.PersonaLabel(item.Persona), StringComparer.OrdinalIgnoreCase)
                    .OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
                {
                    row.Personas.Add(new ModelReliabilityPersonaRow
                    {
                        Persona = persona.Key,
                        Missions = persona.Select(item => item.MissionId).Distinct(StringComparer.Ordinal).Count(),
                        Stats = ReliabilityAttemptStats.From(persona)
                    });
                }

                scorecard.Models.Add(row);
            }

            scorecard.Models = scorecard.Models.OrderByDescending(item => item.Stats.Attempts).ThenBy(item => item.Model, StringComparer.Ordinal).ToList();
            return scorecard;
        }

        #endregion

        #region Private-Methods

        // The latest attempt of each mission carries its current status, read once per mission.
        private static List<ReliabilityAttemptRow> DistinctMissions(IEnumerable<ReliabilityAttemptRow> rows)
        {
            return rows.GroupBy(item => item.MissionId, StringComparer.Ordinal).Select(group => group.Last()).ToList();
        }

        #endregion
    }
}
