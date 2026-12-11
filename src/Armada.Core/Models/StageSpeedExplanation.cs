namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// Why stage speed decided a captain choice: the chosen captain and the peers that lost on a slower stage duration.
    /// </summary>
    public sealed class StageSpeedExplanation
    {
        #region Public-Members

        /// <summary>
        /// Chosen captain identifier.
        /// </summary>
        public string ChosenCaptainId { get; set; } = String.Empty;

        /// <summary>
        /// Captains that lost the choice on a slower stage duration.
        /// </summary>
        public List<string> SlowerCaptainIds { get; set; } = new List<string>();

        /// <summary>
        /// Plain sentence for the routing event.
        /// </summary>
        public string Note { get; set; } = String.Empty;

        #endregion
    }
}
