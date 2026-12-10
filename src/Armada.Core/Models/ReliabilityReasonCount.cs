namespace Armada.Core.Models
{
    using System;

    /// <summary>
    /// How often one attempt reason code occurred.
    /// </summary>
    public sealed class ReliabilityReasonCount
    {
        #region Public-Members

        /// <summary>Bounded reason code.</summary>
        public string ReasonCode { get; set; } = String.Empty;

        /// <summary>Attempts that ended with it.</summary>
        public int Count { get; set; } = 0;

        #endregion
    }
}
