namespace Armada.Core.Models
{
    /// <summary>
    /// Request body that holds one incident open against automatic closure.
    /// </summary>
    public class IncidentAutoCloseHoldRequest
    {
        #region Public-Members

        /// <summary>
        /// Why the incident is held open; required.
        /// </summary>
        public string? Reason { get; set; } = null;

        #endregion
    }
}
