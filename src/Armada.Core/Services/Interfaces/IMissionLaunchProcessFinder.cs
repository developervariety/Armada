namespace Armada.Core.Services.Interfaces
{
    using System.Collections.Generic;

    /// <summary>
    /// Finds the local processes whose environment carries a mission launch intent marker.
    /// </summary>
    public interface IMissionLaunchProcessFinder
    {
        /// <summary>
        /// Find the processes whose environment carries the intent's marker.
        /// </summary>
        /// <param name="intentId">Launch intent identifier.</param>
        /// <returns>Matching process identifiers; empty when none or when the platform offers no process environment.</returns>
        List<int> FindProcesses(string intentId);

        /// <summary>
        /// Check one process again just before it is stopped, so a reused identifier is never stopped.
        /// </summary>
        /// <param name="processId">Process identifier.</param>
        /// <param name="intentId">Launch intent identifier.</param>
        /// <returns>True when the live process still carries the intent's marker.</returns>
        bool CarriesIntent(int processId, string intentId);
    }
}
