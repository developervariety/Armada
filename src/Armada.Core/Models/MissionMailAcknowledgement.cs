namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>Receipt for an explicit acknowledgement from the current bound mission session.</summary>
    public sealed class MissionMailAcknowledgement
    {
        /// <summary>Complete or partial acknowledgement; never inferred from storage or offering.</summary>
        public string Status { get; set; } = "acknowledged";
        /// <summary>Mail rows atomically marked read by this acknowledgement.</summary>
        public List<string> AcknowledgedIds { get; set; } = new List<string>();
        /// <summary>Rows changed or removed since offering; not marked read.</summary>
        public List<string> UnchangedIds { get; set; } = new List<string>();
    }
}
