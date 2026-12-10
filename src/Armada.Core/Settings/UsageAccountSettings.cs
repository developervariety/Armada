namespace Armada.Core.Settings
{
    using System;
    using System.Collections.Generic;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>One shared subscription or prepaid allowance account.</summary>
    public sealed class UsageAccountSettings
    {
        #region Public-Members

        /// <summary>Manual, File, Codex, Claude, Cursor, or OpenCodeGo collector. Codex queries the server runtime user's authenticated account.</summary>
        public string Collector { get; set; } = "Manual";

        /// <summary>Environment variable containing a read credential. The value is never stored in settings.</summary>
        public string? CredentialEnv { get; set; }

        /// <summary>Explicit runtime credential file or cookie-header file; never returned file contents.</summary>
        public string? CredentialFilePath { get; set; }

        /// <summary>Exact collector window names mapped to model IDs. Unmapped windows apply to all models, except Cursor's named first-party and third-party pools, which follow their model families.</summary>
        public Dictionary<string, List<string>> WindowModels { get; set; } = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Model ID prefixes that Cursor bills as its own models on a Cursor account. Cursor serves these from the
        /// Cursor-models pool first and from the third-party pool once that pool is spent; every other model draws
        /// on the third-party pool only. Matched case-insensitively.
        /// </summary>
        public List<string> CursorModelPrefixes { get; set; } = new List<string> { "composer-", "grok-", "cursor-grok-" };

        /// <summary>
        /// Captain runtime whose login this account owns: ClaudeCode, Codex, OpenCode, Cursor, or Antigravity. Null keeps the
        /// account usage-only, and every captain launches with the shared login.
        /// </summary>
        public AgentRuntimeEnum? Runtime { get; set; }

        /// <summary>
        /// Absolute login home for ClaudeCode (CLAUDE_CONFIG_DIR), Codex (CODEX_HOME), OpenCode (XDG_DATA_HOME), or
        /// Antigravity (the <c>agy --gemini_dir</c> profile directory).
        /// Holds a path only; the owner logs in inside it. Null keeps the shared login.
        /// </summary>
        public string? HomeDirectory { get; set; }

        /// <summary>
        /// Cursor only: the NAME of the server environment variable holding this account's API key, passed to the
        /// captain as CURSOR_API_KEY. The value is read at launch and never stored.
        /// </summary>
        public string? LaunchCredentialEnv { get; set; }

        /// <summary>
        /// Cursor only: absolute path of a file holding this account's API key, passed to the captain as CURSOR_API_KEY.
        /// An alternative to <see cref="LaunchCredentialEnv"/>. The file must be <c>cursor-api-key</c> inside the
        /// account's own folder; the dashboard key login writes it with owner-only permissions. The value is read at
        /// launch and never stored in settings.
        /// </summary>
        public string? LaunchCredentialFile { get; set; }

        /// <summary>
        /// ClaudeCode accounts with a login home only: renew the home's sign-in before its access token expires, so usage
        /// measurement keeps working while no captain uses the login. Off by default. Renewal runs only while no captain
        /// and no other renewal holds the home, because refresh tokens rotate.
        /// </summary>
        public bool RenewClaudeCredentials { get; set; } = false;

        /// <summary>
        /// How many minutes before the access token expires a renewal starts. Default 30, clamped to 1..1440.
        /// </summary>
        public int ClaudeRenewalLeadMinutes
        {
            get => _ClaudeRenewalLeadMinutes;
            set => _ClaudeRenewalLeadMinutes = Math.Clamp(value, 1, 1440);
        }

        /// <summary>Unique operator-defined account identifier.</summary>
        public string Id { get; set; } = String.Empty;

        /// <summary>Captains sharing this account; each captain may belong to only one account.</summary>
        public List<string> CaptainIds { get; set; } = new List<string>();

        /// <summary>Informational recurring cost or prepaid monthly allowance.</summary>
        public decimal MonthlyCost { get; set; } = 0;

        /// <summary>Account workload ceiling, including assignment reservations. Zero disables.</summary>
        public int MaxConcurrentMissions { get; set; } = 0;

        /// <summary>Demote routine work (move its captains after Normal ones) at or below this remaining percentage.</summary>
        public double LowRemainingPercent { get; set; } = 25;

        /// <summary>Reserve state at or below this remaining percentage; Smart Routing demotes routine work the same as Low.</summary>
        public double ReserveRemainingPercent { get; set; } = 10;

        /// <summary>Resume normal routing when all windows recover to this percentage.</summary>
        public double RecoveryRemainingPercent { get; set; } = 35;

        /// <summary>Release Low conservation shortly before reset. Never releases Reserve or Exhausted.</summary>
        public int ResetGraceMinutes { get; set; } = 0;

        /// <summary>Maximum age of measured allowance; expired windows become unknown.</summary>
        public int MaxAgeMinutes { get; set; } = 15;

        /// <summary>Allow, Conserve, or Block when any required usage window is unknown.</summary>
        public string UnknownUsagePolicy { get; set; } = "Allow";

        /// <summary>Personas whose captains keep their position on a Low or Reserve account instead of being demoted.</summary>
        public List<string> ReservedPersonas { get; set; } = new List<string>();

        /// <summary>Missions at this priority or higher importance (lower numeric value) keep their position on a Low or Reserve account.</summary>
        public int? ReservedPriorityAtOrAbove { get; set; }

        /// <summary>Optional bounded JSON snapshot file maintained by an external collector. No commands or credentials.</summary>
        public string? UsageFilePath { get; set; }

        /// <summary>Operator-provided snapshot when no file collector is configured. Timestamps are mandatory.</summary>
        public ProviderUsageSnapshot? ManualSnapshot { get; set; }

        /// <summary>Temporary Normal, Low, Reserve, or Exhausted override.</summary>
        public string? OverrideState { get; set; }

        /// <summary>Required future expiry for an operator override.</summary>
        public DateTime? OverrideUntilUtc { get; set; }

        #endregion

        #region Private-Members

        private int _ClaudeRenewalLeadMinutes = 30;

        #endregion
    }
}
