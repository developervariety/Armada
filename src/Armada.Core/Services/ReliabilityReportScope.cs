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
    /// The caller scope, window and filters every read-only reliability report applies, so the model scorecard and
    /// the pipeline metrics read the same production projection the same way.
    /// </summary>
    public sealed class ReliabilityReportScope
    {
        #region Public-Members

        /// <summary>Start of the window (inclusive).</summary>
        public DateTime FromUtc { get; }

        /// <summary>End of the window (exclusive).</summary>
        public DateTime ToUtc { get; }

        /// <summary>Tenant the report covers, or null for every tenant.</summary>
        public string? TenantId { get; }

        #endregion

        #region Private-Members

        private readonly ReliabilityQuery _Query;

        #endregion

        #region Constructors-and-Factories

        private ReliabilityReportScope(DateTime fromUtc, DateTime toUtc, string? tenantId, ReliabilityQuery query)
        {
            FromUtc = fromUtc;
            ToUtc = toUtc;
            TenantId = tenantId;
            _Query = query;
        }

        /// <summary>
        /// Resolve the scope of one report. A global administrator may report any tenant or every tenant; a tenant
        /// administrator reports their own tenant. Any other caller is refused, because the report spans the
        /// tenant's users.
        /// </summary>
        /// <param name="auth">Caller.</param>
        /// <param name="query">Query, or null for the defaults.</param>
        /// <param name="nowUtc">Current time, or null for the clock.</param>
        /// <returns>The scope.</returns>
        /// <exception cref="UnauthorizedAccessException">Thrown when the caller may not read the report.</exception>
        /// <exception cref="ArgumentException">Thrown for an empty, reversed or too long window.</exception>
        public static ReliabilityReportScope Resolve(AuthContext auth, ReliabilityQuery? query, DateTime? nowUtc = null)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            ReliabilityQuery resolved = query ?? new ReliabilityQuery();
            if (!auth.IsAuthenticated) throw new UnauthorizedAccessException("Authentication is required.");
            if (!String.IsNullOrWhiteSpace(auth.MissionId)) throw new UnauthorizedAccessException("A mission caller cannot read reliability reports.");

            string? tenantId;
            if (auth.IsAdmin) tenantId = String.IsNullOrWhiteSpace(resolved.TenantId) ? null : resolved.TenantId.Trim();
            else if (auth.IsTenantAdmin && !String.IsNullOrWhiteSpace(auth.TenantId))
            {
                if (!String.IsNullOrWhiteSpace(resolved.TenantId) && !String.Equals(resolved.TenantId.Trim(), auth.TenantId, StringComparison.Ordinal))
                    throw new UnauthorizedAccessException("A tenant administrator can only report their own tenant.");
                tenantId = auth.TenantId;
            }
            else throw new UnauthorizedAccessException("Reliability reports require a tenant or global administrator.");

            DateTime toUtc = (resolved.ToUtc ?? nowUtc ?? DateTime.UtcNow).ToUniversalTime();
            DateTime fromUtc = (resolved.FromUtc ?? toUtc.Subtract(ReliabilityQuery.DefaultWindow)).ToUniversalTime();
            if (fromUtc >= toUtc) throw new ArgumentException("fromUtc must be earlier than toUtc.", nameof(query));
            if (toUtc - fromUtc > ReliabilityQuery.MaximumWindow)
                throw new ArgumentException("A reliability window cannot exceed " + (int)ReliabilityQuery.MaximumWindow.TotalDays + " days.", nameof(query));
            return new ReliabilityReportScope(fromUtc, toUtc, tenantId, resolved);
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Read the production projection of this scope.
        /// </summary>
        /// <param name="source">Projection source.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The projection.</returns>
        public Task<ReliabilityProjection> ReadAsync(IReliabilityAttemptSource source, CancellationToken token = default)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            return source.ReadAsync(FromUtc, ToUtc, TenantId, _Query.Limit, token);
        }

        /// <summary>
        /// Apply the model and persona filters of the query.
        /// </summary>
        /// <param name="rows">Rows.</param>
        /// <returns>The rows that pass.</returns>
        public List<ReliabilityAttemptRow> Filter(IEnumerable<ReliabilityAttemptRow> rows)
        {
            if (rows == null) throw new ArgumentNullException(nameof(rows));
            string? model = String.IsNullOrWhiteSpace(_Query.Model) ? null : _Query.Model.Trim();
            string? persona = String.IsNullOrWhiteSpace(_Query.Persona) ? null : _Query.Persona.Trim();
            return rows.Where(row =>
                (model == null || (row.Model ?? String.Empty).IndexOf(model, StringComparison.OrdinalIgnoreCase) >= 0)
                && (persona == null || String.Equals(row.Persona, persona, StringComparison.OrdinalIgnoreCase))).ToList();
        }

        /// <summary>
        /// Label for a model string, <c>(unknown)</c> when none was recorded.
        /// </summary>
        /// <param name="model">Model string.</param>
        /// <returns>The label.</returns>
        public static string ModelLabel(string? model)
        {
            return String.IsNullOrWhiteSpace(model) ? "(unknown)" : model.Trim();
        }

        /// <summary>
        /// Label for a persona, <c>(none)</c> when none was recorded.
        /// </summary>
        /// <param name="persona">Persona.</param>
        /// <returns>The label.</returns>
        public static string PersonaLabel(string? persona)
        {
            return String.IsNullOrWhiteSpace(persona) ? "(none)" : persona.Trim();
        }

        #endregion
    }
}
