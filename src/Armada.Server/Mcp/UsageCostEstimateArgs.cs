namespace Armada.Server.Mcp
{
    /// <summary>
    /// Arguments of the <c>estimate_usage_cost</c> MCP tool.
    /// </summary>
    public class UsageCostEstimateArgs
    {
        #region Public-Members

        /// <summary>
        /// UTC window start (ISO-8601), or null for <c>toUtc</c> minus 24 hours.
        /// </summary>
        public string? FromUtc { get; set; } = null;

        /// <summary>
        /// UTC window end (ISO-8601), or null for now.
        /// </summary>
        public string? ToUtc { get; set; } = null;

        /// <summary>
        /// Model filter, or null.
        /// </summary>
        public string? Model { get; set; } = null;

        /// <summary>
        /// Runtime filter, or null.
        /// </summary>
        public string? Runtime { get; set; } = null;

        /// <summary>
        /// Vessel filter, or null.
        /// </summary>
        public string? VesselId { get; set; } = null;

        /// <summary>
        /// Captain filter, or null.
        /// </summary>
        public string? CaptainId { get; set; } = null;

        #endregion
    }
}
