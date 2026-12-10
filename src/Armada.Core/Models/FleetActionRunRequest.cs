namespace Armada.Core.Models
{
    using System.Collections.Generic;

    /// <summary>Input for starting a run against an ordered selection of vessels.</summary>
    public sealed class FleetActionRunRequest
    {
        /// <summary>Stable caller request identifier used for replay detection.</summary>
        public string RequestId { get; set; } = string.Empty;
        /// <summary>Selected vessel identifiers.</summary>
        public List<string> VesselIds { get; set; } = new List<string>();
        /// <summary>
        /// Run report-only: each target runs as an Audit mission that keeps its report on the target and commits no code.
        /// Null uses the action's own setting (a template that starts with the report-only marker line).
        /// </summary>
        public bool? ReportOnly { get; set; }
    }
}
