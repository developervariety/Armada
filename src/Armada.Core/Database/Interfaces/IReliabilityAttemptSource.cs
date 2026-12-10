namespace Armada.Core.Database.Interfaces
{
    using System;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Models;

    /// <summary>
    /// Reads the production attempt projection that the reliability reports share: attempt provenance joined with
    /// its mission, evaluation missions excluded, and the mission attempt facts of those missions.
    /// </summary>
    public interface IReliabilityAttemptSource
    {
        /// <summary>
        /// Read the production attempts that started in a window.
        /// </summary>
        /// <param name="fromUtc">Start of the window (inclusive).</param>
        /// <param name="toUtc">End of the window (exclusive).</param>
        /// <param name="tenantId">Only this tenant, or null for every tenant.</param>
        /// <param name="limit">Most attempt rows, and most fact rows, to read.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The projection.</returns>
        Task<ReliabilityProjection> ReadAsync(DateTime fromUtc, DateTime toUtc, string? tenantId, int limit, CancellationToken token = default);
    }
}
