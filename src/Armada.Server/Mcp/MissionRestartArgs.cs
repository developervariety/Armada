namespace Armada.Server.Mcp
{
    /// <summary>
    /// MCP tool arguments for restarting a failed or cancelled mission.
    /// </summary>
    public class MissionRestartArgs
    {
        /// <summary>
        /// Mission ID (msn_ prefix).
        /// </summary>
        public string MissionId { get; set; } = "";

        /// <summary>
        /// Optional new title. If null or empty, the original title is preserved.
        /// </summary>
        public string? Title { get; set; }

        /// <summary>
        /// Optional new description/instructions. If null or empty, the original description is preserved.
        /// </summary>
        public string? Description { get; set; }

        /// <summary>Explicit one-use exact-owner administrative recovery permit. Omit for ordinary restart.</summary>
        public string? AdministrativeRestartPermitId { get; set; }

        /// <summary>
        /// Optional stage time budget in minutes for the restarted stage; zero or less clears an earlier restart budget.
        /// </summary>
        public int? StageBudgetMinutes { get; set; }

        /// <summary>
        /// Optional captain the restarted mission asks for; an empty string clears the request.
        /// </summary>
        public string? RequestedCaptainId { get; set; }
    }
}
