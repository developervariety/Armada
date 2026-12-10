namespace Armada.Core.Database.Interfaces
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Persisted escalation rule cooldowns: the time each rule trigger last fired for one entity, so an admiral
    /// restart does not fire a rule again inside its cooldown.
    /// </summary>
    public interface IEscalationCooldownMethods
    {
        /// <summary>
        /// Read every stored cooldown.
        /// </summary>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The last fire time of each stored cooldown key.</returns>
        Task<Dictionary<string, DateTime>> ReadAllAsync(CancellationToken token = default);

        /// <summary>
        /// Store the last fire time of one cooldown key, replacing any stored time.
        /// </summary>
        /// <param name="cooldownKey">Rule trigger and entity key.</param>
        /// <param name="lastFiredUtc">Time the rule fired.</param>
        /// <param name="token">Cancellation token.</param>
        Task SaveAsync(string cooldownKey, DateTime lastFiredUtc, CancellationToken token = default);

        /// <summary>
        /// Remove every cooldown that last fired before the cutoff.
        /// </summary>
        /// <param name="cutoffUtc">Cooldowns older than this time are removed.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The number of rows removed.</returns>
        Task<int> DeleteOlderThanAsync(DateTime cutoffUtc, CancellationToken token = default);
    }
}
