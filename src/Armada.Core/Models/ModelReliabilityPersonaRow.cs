namespace Armada.Core.Models
{
    using System;

    /// <summary>
    /// Attempt statistics of one model under one persona.
    /// </summary>
    public sealed class ModelReliabilityPersonaRow
    {
        #region Public-Members

        /// <summary>Persona, or <c>(none)</c> when the attempt recorded none.</summary>
        public string Persona { get; set; } = String.Empty;

        /// <summary>Distinct missions the model ran under this persona.</summary>
        public int Missions { get; set; } = 0;

        /// <summary>Attempt statistics.</summary>
        public ReliabilityAttemptStats Stats { get; set; } = new ReliabilityAttemptStats();

        #endregion
    }
}
