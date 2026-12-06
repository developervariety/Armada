namespace Armada.Core.Models
{
    using System.Collections.Generic;

    /// <summary>Explicit operator sweep results; no scheduler dispatch or auto-approval.</summary>
    public class ObjectivePreflightDraftSweep
    {
        /// <summary>Proposals created by this sweep.</summary>
        public int Drafted { get; set; }
        /// <summary>Persisted operator approvals across the scanned objectives.</summary>
        public int Approved { get; set; }
        /// <summary>Persisted operator rejections across the scanned objectives.</summary>
        public int Rejected { get; set; }
        /// <summary>Named failures in this sweep.</summary>
        public int Failed { get; set; }
        /// <summary>Persisted stale-input refusals across the scanned objectives.</summary>
        public int StaleTotal { get; set; }
        /// <summary>Persisted invalid-input drafting failures across the scanned objectives.</summary>
        public int FailedTotal { get; set; }
        /// <summary>Objective identities and failure reasons.</summary>
        public List<string> Failures { get; set; } = new List<string>();
    }
}
