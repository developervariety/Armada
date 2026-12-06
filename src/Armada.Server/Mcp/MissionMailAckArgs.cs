namespace Armada.Server.Mcp
{
    using System;

    /// <summary>Explicit acknowledgement of a previously offered current-session batch.</summary>
    public sealed class MissionMailAckArgs
    {
        /// <summary>Opaque receipt from the actual mission tool result; not a signal ID or session credential.</summary>
        public string ReceiptToken { get; set; } = String.Empty;
    }
}
