namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text;
    using Armada.Core.Services.Interfaces;

    /// <summary>
    /// Finds launch-marked processes through the Linux <c>/proc/&lt;pid&gt;/environ</c> files. On a platform
    /// without them, or for a process whose environment cannot be read, nothing is found.
    /// </summary>
    public class ProcEnvironLaunchProcessFinder : IMissionLaunchProcessFinder
    {
        #region Private-Members

        private readonly string _ProcRoot;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate over <c>/proc</c>.
        /// </summary>
        public ProcEnvironLaunchProcessFinder()
            : this("/proc")
        {
        }

        /// <summary>
        /// Instantiate over a process-information root laid out like <c>/proc</c>.
        /// </summary>
        /// <param name="procRoot">Root directory holding one numeric directory per process.</param>
        public ProcEnvironLaunchProcessFinder(string procRoot)
        {
            _ProcRoot = String.IsNullOrWhiteSpace(procRoot) ? throw new ArgumentNullException(nameof(procRoot)) : procRoot;
        }

        #endregion

        #region Public-Methods

        /// <inheritdoc />
        public List<int> FindProcesses(string intentId)
        {
            List<int> found = new List<int>();
            if (String.IsNullOrWhiteSpace(intentId) || !Directory.Exists(_ProcRoot)) return found;
            string[] entries;
            try
            {
                entries = Directory.GetDirectories(_ProcRoot);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return found;
            }

            int self = Environment.ProcessId;
            foreach (string entry in entries)
            {
                if (!Int32.TryParse(Path.GetFileName(entry), out int processId) || processId <= 0 || processId == self) continue;
                if (CarriesIntent(processId, intentId)) found.Add(processId);
            }

            found.Sort();
            return found;
        }

        /// <inheritdoc />
        public bool CarriesIntent(int processId, string intentId)
        {
            if (processId <= 0 || processId == Environment.ProcessId || String.IsNullOrWhiteSpace(intentId)) return false;
            string marker = MissionLaunchIntentService.EnvironmentVariable + "=" + intentId;
            try
            {
                byte[] raw = File.ReadAllBytes(Path.Combine(_ProcRoot, processId.ToString(System.Globalization.CultureInfo.InvariantCulture), "environ"));
                foreach (string variable in Encoding.UTF8.GetString(raw).Split('\0'))
                {
                    if (String.Equals(variable, marker, StringComparison.Ordinal)) return true;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // The process exited or belongs to another user: it is not a process this admiral launched.
            }

            return false;
        }

        #endregion
    }
}
