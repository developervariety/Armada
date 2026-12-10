namespace Armada.Core.Harbor
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using Armada.Core.Services;

    /// <summary>
    /// Decides which launch environment variables may travel to a Harbor runner. A runner is another host: provider
    /// keys and base URLs, the Admiral's MCP launch credential and account logins never leave the Admiral. Only the
    /// named non-secret variables are forwarded; a launch whose runtime sets any other variable is refused with the
    /// variable names, and nothing is sent.
    /// </summary>
    public static class HarborLaunchEnvironment
    {
        #region Public-Members

        /// <summary>Refusal when a launch needs a variable that may not be sent to a runner.</summary>
        public const string ReasonEnvironmentUnsupported = "harbor_launch_environment_unsupported";

        /// <summary>Refusal when launch arguments carry an Admiral-local account profile switch that may not be sent to a runner.</summary>
        public const string ReasonArgumentUnsupported = "harbor_launch_argument_unsupported";

        /// <summary>Variables that may be sent to a runner.</summary>
        public static IReadOnlyCollection<string> ForwardedVariables => _Forwarded;

        #endregion

        #region Private-Members

        // Each forwarded variable is a fixed runtime switch, never a credential or an account home.
        private static readonly HashSet<string> _Forwarded = new HashSet<string>(
            new[]
            {
                "CLAUDE_CODE_DISABLE_NONINTERACTIVE_HINT",
                "CLAUDE_CODE_ENTRYPOINT",
                "MAX_THINKING_TOKENS",
                CaptainAccountLaunch.AntigravityDisableAutoUpdateVariable
            }
                .Concat(BuildServerEnvironment.Variables.Keys),
            StringComparer.Ordinal);

        #endregion

        #region Public-Methods

        /// <summary>Select the variables a runner receives from the variables a launch sets.</summary>
        /// <param name="launchVariables">Variables the runtime set or changed for this launch.</param>
        /// <returns>The variables to send.</returns>
        /// <exception cref="HarborLaunchException">A variable may not be sent to a runner.</exception>
        public static Dictionary<string, string> Select(IReadOnlyDictionary<string, string> launchVariables)
        {
            if (launchVariables == null) throw new ArgumentNullException(nameof(launchVariables));
            Dictionary<string, string> selected = new Dictionary<string, string>(StringComparer.Ordinal);
            List<string> refused = new List<string>();
            foreach (KeyValuePair<string, string> variable in launchVariables)
            {
                if (_Forwarded.Contains(variable.Key)) selected[variable.Key] = variable.Value;
                else refused.Add(variable.Key);
            }
            if (refused.Count > 0)
            {
                refused.Sort(StringComparer.Ordinal);
                throw new HarborLaunchException(ReasonEnvironmentUnsupported, String.Join(", ", refused));
            }
            return selected;
        }

        /// <summary>Refuse extra launch arguments that point at an Admiral-local account profile directory.</summary>
        /// <param name="extraArguments">Extra arguments prepared for the launch.</param>
        /// <exception cref="HarborLaunchException">An argument points at a local account profile directory.</exception>
        public static void ValidateArguments(IReadOnlyList<string>? extraArguments)
        {
            if (extraArguments == null || extraArguments.Count == 0) return;

            foreach (string? argument in extraArguments)
            {
                if (String.IsNullOrWhiteSpace(argument)) continue;
                string trimmed = argument.Trim();
                if (String.Equals(trimmed, CaptainAccountLaunch.AntigravityProfileArgument, StringComparison.OrdinalIgnoreCase)
                    || trimmed.StartsWith(CaptainAccountLaunch.AntigravityProfileArgument + "=", StringComparison.OrdinalIgnoreCase))
                {
                    throw new HarborLaunchException(ReasonArgumentUnsupported, CaptainAccountLaunch.AntigravityProfileArgument);
                }
            }
        }

        #endregion
    }
}
