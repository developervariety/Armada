namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;

    /// <summary>Environment values represented by the fixed Harbor verification contract.</summary>
    internal static class HarborCommandEnvironmentPolicy
    {
        /// <summary>Accept no per-run values except the canonical protected telemetry opt-out.</summary>
        internal static bool IsSupported(IReadOnlyDictionary<string, string>? environment)
        {
            if (environment == null) return true;
            foreach (KeyValuePair<string, string> variable in environment)
            {
                if (!String.Equals(variable.Key, BuildServerEnvironment.TelemetryOptOutVariable, StringComparison.Ordinal)
                    || !String.Equals(variable.Value, "1", StringComparison.Ordinal)) return false;
            }
            return true;
        }
    }
}
