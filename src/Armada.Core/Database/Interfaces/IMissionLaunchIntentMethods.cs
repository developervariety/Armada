namespace Armada.Core.Database.Interfaces
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Durable mission launch intents, written before an agent process is spawned.
    /// </summary>
    public interface IMissionLaunchIntentMethods
    {
        /// <summary>
        /// Store a new intent.
        /// </summary>
        /// <param name="intent">Intent to store.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The stored intent.</returns>
        Task<MissionLaunchIntent> CreateAsync(MissionLaunchIntent intent, CancellationToken token = default);

        /// <summary>
        /// Read one intent.
        /// </summary>
        /// <param name="id">Intent identifier.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The intent, or null.</returns>
        Task<MissionLaunchIntent?> ReadAsync(string id, CancellationToken token = default);

        /// <summary>
        /// Close an open intent. An intent that is already closed is not changed.
        /// </summary>
        /// <param name="id">Intent identifier.</param>
        /// <param name="state">Closed state.</param>
        /// <param name="processId">Started process identifier, when known.</param>
        /// <param name="processStartedUtc">Started process start time, when known.</param>
        /// <param name="outcome">How the intent was closed.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when an open intent was closed.</returns>
        Task<bool> CloseAsync(string id, MissionLaunchIntentStateEnum state, int? processId, DateTime? processStartedUtc, string? outcome, CancellationToken token = default);

        /// <summary>
        /// Read the intents still open that were created before a time, oldest first.
        /// </summary>
        /// <param name="createdBeforeUtc">Only intents created before this time.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The open intents.</returns>
        Task<List<MissionLaunchIntent>> EnumerateOpenAsync(DateTime createdBeforeUtc, CancellationToken token = default);

        /// <summary>
        /// Delete closed intents closed before a time.
        /// </summary>
        /// <param name="cutoffUtc">Closed before this time.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The number of deleted intents.</returns>
        Task<int> DeleteClosedOlderThanAsync(DateTime cutoffUtc, CancellationToken token = default);
    }
}
