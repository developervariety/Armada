namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>Mail offered in a real mission tool result; not a read acknowledgement.</summary>
    public sealed class MissionMailOffer
    {
        /// <summary>Delivery state, pending explicit acknowledgement.</summary>
        public string Status { get; set; } = "offered_not_read";
        /// <summary>Opaque short-lived acknowledgement nonce, not a credential or credential fingerprint.</summary>
        public string ReceiptToken { get; set; } = String.Empty;
        /// <summary>Exact messages the current bound mission session is offered.</summary>
        public List<Signal> Mail { get; set; } = new List<Signal>();
        /// <summary>Named reason when a message exceeds the delivery bound.</summary>
        public string? Notice { get; set; }
    }
}
