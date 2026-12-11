namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Models;

    /// <summary>The context window each captain's endpoint serves, for prompt fit and prompt variant choice.</summary>
    public partial class MissionService
    {
        #region Private-Methods

        /// <summary>
        /// Read the served context window of each captain that names a model endpoint, once per endpoint. A captain
        /// with no endpoint, or whose endpoint cannot be read, has an unknown window, which every rule treats as
        /// today's behavior.
        /// </summary>
        /// <param name="captains">Captains to look up.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>A lookup from captain to its served window, or null when unknown.</returns>
        private async Task<Func<Captain, int?>> ReadServedContextLookupAsync(IEnumerable<Captain> captains, CancellationToken token)
        {
            Dictionary<string, int?> byEndpoint = new Dictionary<string, int?>(StringComparer.Ordinal);
            foreach (Captain captain in captains)
            {
                string? endpointId = captain?.ModelEndpointId;
                if (String.IsNullOrWhiteSpace(endpointId) || byEndpoint.ContainsKey(endpointId)) continue;
                byEndpoint[endpointId] = await ReadServedContextAsync(endpointId, token).ConfigureAwait(false);
            }

            return captain =>
            {
                string? endpointId = captain?.ModelEndpointId;
                if (String.IsNullOrWhiteSpace(endpointId)) return null;
                return byEndpoint.TryGetValue(endpointId, out int? window) ? window : null;
            };
        }

        /// <summary>
        /// The served context window of a captain's endpoint, or null when it has none or it is unknown.
        /// </summary>
        /// <param name="captain">Captain, or null.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Window in tokens, or null.</returns>
        private async Task<int?> ReadCaptainServedContextAsync(Captain? captain, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(captain?.ModelEndpointId)) return null;
            return await ReadServedContextAsync(captain!.ModelEndpointId!, token).ConfigureAwait(false);
        }

        private async Task<int?> ReadServedContextAsync(string endpointId, CancellationToken token)
        {
            try
            {
                ModelEndpoint? endpoint = await _Database.ModelEndpoints.ReadAsync(endpointId, token).ConfigureAwait(false);
                return EndpointContextDiscovery.WindowOf(endpoint);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Debug(_Header + "could not read the served context of model endpoint " + endpointId + ": " + ex.GetType().Name);
                return null;
            }
        }

        #endregion
    }
}
