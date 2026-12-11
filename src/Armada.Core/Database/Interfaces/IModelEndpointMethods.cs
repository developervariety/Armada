namespace Armada.Core.Database.Interfaces
{
    using Armada.Core.Models;

    /// <summary>
    /// Database operations for managed model endpoints (embedding and inference).
    /// </summary>
    public interface IModelEndpointMethods
    {
        /// <summary>
        /// Creates a new model endpoint.
        /// </summary>
        Task<ModelEndpoint> CreateAsync(ModelEndpoint endpoint, CancellationToken token = default);

        /// <summary>
        /// Updates an existing model endpoint.
        /// </summary>
        Task<ModelEndpoint> UpdateAsync(ModelEndpoint endpoint, CancellationToken token = default);

        /// <summary>
        /// Updates health fields only when the endpoint configuration has not changed since it was read.
        /// </summary>
        Task<bool> UpdateHealthAsync(ModelEndpoint endpoint, DateTime expectedLastUpdateUtc, CancellationToken token = default);

        /// <summary>
        /// Writes only the discovered context-window columns of an endpoint. It leaves the configuration and the
        /// last update time unchanged.
        /// </summary>
        /// <param name="id">Endpoint identifier.</param>
        /// <param name="contextLength">Discovered window in tokens, or null.</param>
        /// <param name="source">Where the window was read, or null.</param>
        /// <param name="discoveredUtc">When it was read, or null.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when a row was updated.</returns>
        Task<bool> UpdateDiscoveredContextAsync(string id, int? contextLength, string? source, DateTime? discoveredUtc, CancellationToken token = default);

        /// <summary>
        /// Reads a model endpoint by its identifier.
        /// </summary>
        Task<ModelEndpoint?> ReadAsync(string id, CancellationToken token = default);

        /// <summary>
        /// Reads a model endpoint for a specific tenant.
        /// </summary>
        Task<ModelEndpoint?> ReadAsync(string tenantId, string id, CancellationToken token = default);

        /// <summary>
        /// Reads a model endpoint for a specific tenant and user.
        /// </summary>
        Task<ModelEndpoint?> ReadAsync(string tenantId, string userId, string id, CancellationToken token = default);

        /// <summary>
        /// Deletes a model endpoint by its identifier.
        /// </summary>
        Task DeleteAsync(string id, CancellationToken token = default);

        /// <summary>
        /// Deletes a model endpoint for a specific tenant.
        /// </summary>
        Task DeleteAsync(string tenantId, string id, CancellationToken token = default);

        /// <summary>
        /// Enumerates all model endpoints (newest first).
        /// </summary>
        Task<List<ModelEndpoint>> EnumerateAsync(CancellationToken token = default);

        /// <summary>
        /// Enumerates model endpoints for a specific tenant (newest first).
        /// </summary>
        Task<List<ModelEndpoint>> EnumerateAsync(string tenantId, CancellationToken token = default);

        /// <summary>
        /// Enumerates model endpoints for a specific tenant and user (newest first).
        /// </summary>
        Task<List<ModelEndpoint>> EnumerateAsync(string tenantId, string userId, CancellationToken token = default);

        /// <summary>
        /// Whether any model endpoint exists.
        /// </summary>
        Task<bool> ExistsAnyAsync(CancellationToken token = default);

        /// <summary>
        /// Whether a model endpoint with the given id exists.
        /// </summary>
        Task<bool> ExistsAsync(string id, CancellationToken token = default);
    }
}
