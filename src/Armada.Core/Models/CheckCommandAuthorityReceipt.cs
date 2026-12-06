namespace Armada.Core.Models
{
    using System;

    /// <summary>Server-recorded command origin bound to one exact immutable Check identity.</summary>
    public sealed class CheckCommandAuthorityReceipt
    {
        /// <summary>Receipt format version.</summary>
        public int Version { get; set; } = 1;
        /// <summary>SHA-256 of Check ID, owner, vessel, profile, source, type and command. No environment or command text is retained.</summary>
        public string Fingerprint { get; set; } = String.Empty;
        /// <summary>True when the original request supplied a raw command override.</summary>
        public bool WasCommandOverride { get; set; }
    }
}
