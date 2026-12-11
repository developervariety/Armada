namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Database;
    using Armada.Core.Models;
    using Armada.Core.Settings;

    /// <summary>
    /// Read-only stage speed report under a caller's scope: a global administrator sees every captain, a tenant
    /// administrator the captains of their tenant, and a user their own captains. A mission caller is refused.
    /// </summary>
    public sealed class StageSpeedService
    {
        #region Private-Members

        private readonly DatabaseDriver _Database;
        private readonly ArmadaSettings _Settings;
        private readonly StageSpeedStatistics _Statistics;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="settings">Server settings.</param>
        /// <param name="statistics">Stage speed reader.</param>
        /// <exception cref="ArgumentNullException">Thrown when an argument is null.</exception>
        public StageSpeedService(DatabaseDriver database, ArmadaSettings settings, StageSpeedStatistics statistics)
        {
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _Statistics = statistics ?? throw new ArgumentNullException(nameof(statistics));
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Build the report.
        /// </summary>
        /// <param name="caller">Caller.</param>
        /// <param name="persona">Only entries of this persona, or null.</param>
        /// <param name="captainId">Only entries of this captain, or null.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The report.</returns>
        /// <exception cref="UnauthorizedAccessException">Thrown for an unauthenticated or mission caller.</exception>
        public async Task<StageSpeedReport> BuildAsync(AuthContext caller, string? persona, string? captainId, CancellationToken token = default)
        {
            if (caller == null) throw new ArgumentNullException(nameof(caller));
            if (!caller.IsAuthenticated || !String.IsNullOrWhiteSpace(caller.MissionId))
                throw new UnauthorizedAccessException("Stage speed figures require an operator caller.");

            StageSpeedReport source = await _Statistics.ReadAsync(_Settings.StageSpeed, token).ConfigureAwait(false);
            HashSet<string>? visible = null;
            if (!caller.IsAdmin)
            {
                List<Captain> captains = caller.IsTenantAdmin
                    ? await _Database.Captains.EnumerateAsync(caller.TenantId ?? String.Empty, token).ConfigureAwait(false)
                    : await _Database.Captains.EnumerateAsync(caller.TenantId ?? String.Empty, caller.UserId ?? String.Empty, token).ConfigureAwait(false);
                visible = new HashSet<string>(captains.Select(item => item.Id), StringComparer.Ordinal);
            }

            StageSpeedReport report = new StageSpeedReport
            {
                Strategy = source.Strategy,
                ObservationWindow = source.ObservationWindow,
                MinimumSamples = source.MinimumSamples,
                GeneratedUtc = source.GeneratedUtc,
                ExcludedEvaluationAttempts = caller.IsAdmin ? source.ExcludedEvaluationAttempts : 0,
                ExcludedOrphanAttempts = caller.IsAdmin ? source.ExcludedOrphanAttempts : 0,
                Truncated = source.Truncated
            };
            report.Entries = source.Entries
                .Where(entry => visible == null || visible.Contains(entry.CaptainId))
                .Where(entry => String.IsNullOrWhiteSpace(persona) || String.Equals(entry.Persona, persona.Trim(), StringComparison.OrdinalIgnoreCase))
                .Where(entry => String.IsNullOrWhiteSpace(captainId) || String.Equals(entry.CaptainId, captainId.Trim(), StringComparison.Ordinal))
                .ToList();
            return report;
        }

        #endregion
    }
}
