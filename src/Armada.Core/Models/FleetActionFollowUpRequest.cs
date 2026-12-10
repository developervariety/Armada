namespace Armada.Core.Models
{
    /// <summary>Input for a run scoped to the targets of a report-only run whose reports counted findings.</summary>
    public sealed class FleetActionFollowUpRequest
    {
        /// <summary>Stable caller request identifier used for replay detection.</summary>
        public string RequestId { get; set; } = string.Empty;
        /// <summary>Action the follow-up runs, or null for the action of the report-only run.</summary>
        public string? ActionId { get; set; }
        /// <summary>Run the follow-up report-only too. Null uses the follow-up action's own setting.</summary>
        public bool? ReportOnly { get; set; }
    }
}
