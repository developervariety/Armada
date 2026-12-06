namespace Armada.Core.Services
{
    using System;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;
    using Armada.Core.Models;

    /// <summary>Stable server binding of the pipeline snapshot that creates queued stages.</summary>
    public static class PipelineDispatchFingerprint
    {
        /// <summary>Hash immutable identity, configured role/review/routing fields and revision; exclude display-only running counts.</summary>
        public static string Compute(Pipeline? pipeline)
        {
            string snapshot = pipeline == null ? "null" : JsonSerializer.Serialize(new
            {
                pipeline.Id, pipeline.TenantId, pipeline.UserId, pipeline.OwnershipScope,
                pipeline.Name, pipeline.Description, pipeline.Active, pipeline.LastUpdateUtc,
                Stages = pipeline.Stages.OrderBy(stage => stage.Order).ThenBy(stage => stage.Id, StringComparer.Ordinal).ToList()
            });
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot))).ToLowerInvariant();
        }
    }
}
