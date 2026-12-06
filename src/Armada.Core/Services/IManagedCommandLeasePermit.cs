namespace Armada.Core.Services
{
    using Armada.Core.Database;

    /// <summary>Platform-issued command pin and immutable durable grant owner; never caller-supplied proof.</summary>
    public interface IManagedCommandLeasePermit : IDisposable
    {
        /// <summary>Exact supported database owner that issued the permit.</summary>
        DatabaseDriver Database { get; }
        /// <summary>Mission that owns this command.</summary>
        string MissionId { get; }
        /// <summary>Tenant recorded by the durable grant.</summary>
        string? TenantId { get; }
        /// <summary>User recorded by the durable grant.</summary>
        string? UserId { get; }
        /// <summary>Vessel whose suite resource is pinned.</summary>
        string? VesselId { get; }
        /// <summary>Retained dock recorded by the issuing grant.</summary>
        string? DockId { get; }
        /// <summary>Captain recorded by the issuing grant.</summary>
        string? CaptainId { get; }
        /// <summary>Actual physical host-grant generation.</summary>
        string HostGrantId { get; }
        /// <summary>Supported grant event identity.</summary>
        string GrantEventId { get; }
        /// <summary>Exact source commit retained by the issuing durable grant.</summary>
        string SourceCommit { get; }
        /// <summary>Committed managed launch identity, when present.</summary>
        string? LaunchId { get; }
        /// <summary>Block new commands without revoking the logical captain grant or releasing this pin.</summary>
        void Quarantine(string quarantineId);
    }
}
