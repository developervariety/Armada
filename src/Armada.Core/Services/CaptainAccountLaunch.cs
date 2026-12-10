namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.RegularExpressions;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Settings;

    /// <summary>
    /// The one rule that binds a captain to a subscription account login. Launch, validation, usage status, and
    /// collectors all call it, so the per-runtime switch and the login check are defined once.
    /// </summary>
    public static class CaptainAccountLaunch
    {
        #region Public-Members

        /// <summary>The account's login home does not exist.</summary>
        public const string ReasonHomeMissing = "account_home_missing";

        /// <summary>The account's login home has no login file for its runtime.</summary>
        public const string ReasonLoginMissing = "account_login_missing";

        /// <summary>The Cursor account's named key variable or key file is unset, missing, or empty on the server.</summary>
        public const string ReasonCredentialUnavailable = "account_launch_credential_unavailable";

        /// <summary>The captain's runtime differs from the account's runtime.</summary>
        public const string ReasonRuntimeMismatch = "account_runtime_mismatch";

        /// <summary>The captain carries its own provider key or base URL, so an account login must not replace it.</summary>
        public const string ReasonProviderCaptain = "account_provider_captain_conflict";

        /// <summary>requireAccountLogin is on and this captain has no account login binding.</summary>
        public const string ReasonAccountRequired = "account_required";

        /// <summary>Claude Code config directory switch.</summary>
        public const string ClaudeConfigDirVariable = "CLAUDE_CONFIG_DIR";

        /// <summary>Codex home switch.</summary>
        public const string CodexHomeVariable = "CODEX_HOME";

        /// <summary>OpenCode data home switch.</summary>
        public const string OpenCodeDataHomeVariable = "XDG_DATA_HOME";

        /// <summary>Cursor API key switch.</summary>
        public const string CursorApiKeyVariable = "CURSOR_API_KEY";

        /// <summary>Antigravity (<c>agy</c>) profile directory switch. It is a command-line flag, not a variable.</summary>
        public const string AntigravityProfileArgument = "--gemini_dir";

        /// <summary>Makes <c>agy</c> keep its sign-in in the profile's token file instead of the system keyring.</summary>
        public const string AntigravityFileTokenStorageVariable = "AGY_CLI_FORCE_FILE_TOKEN_STORAGE";

        /// <summary>Stops the <c>agy</c> auto-updater, so a run never replaces the executable mid-mission.</summary>
        public const string AntigravityDisableAutoUpdateVariable = "AGY_CLI_DISABLE_AUTO_UPDATE";

        /// <summary>The <c>agy</c> sign-in token file, relative to the profile directory.</summary>
        public static readonly string AntigravityTokenFileRelativePath = Path.Combine("antigravity-cli", "antigravity-oauth-token");

        #endregion

        #region Private-Members

        private const int _MaxCredentialFileBytes = 4096;
        private static readonly Regex _VariableName = new Regex("^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.CultureInvariant);

        #endregion

        #region Public-Methods

        /// <summary>Runtimes that support a per-account login.</summary>
        public static bool IsSupportedRuntime(AgentRuntimeEnum runtime)
        {
            return runtime == AgentRuntimeEnum.ClaudeCode || runtime == AgentRuntimeEnum.Codex
                || runtime == AgentRuntimeEnum.OpenCode || runtime == AgentRuntimeEnum.Cursor
                || runtime == AgentRuntimeEnum.Antigravity;
        }

        /// <summary>True when the account changes how its captains authenticate.</summary>
        public static bool HasLaunchIdentity(UsageAccountSettings? account)
        {
            return account != null && account.Runtime.HasValue
                && (!String.IsNullOrWhiteSpace(account.HomeDirectory) || !String.IsNullOrWhiteSpace(account.LaunchCredentialEnv)
                    || !String.IsNullOrWhiteSpace(account.LaunchCredentialFile));
        }

        /// <summary>
        /// Refuse a supported-runtime captain that has no account login when requireAccountLogin is on.
        /// Provider-key captains and unsupported runtimes are unchanged.
        /// </summary>
        public static void RequireLaunchIdentity(Captain captain, UsageAccountSettings? account, bool requireAccountLogin)
        {
            if (!requireAccountLogin) return;
            if (captain == null) throw new ArgumentNullException(nameof(captain));
            if (!IsSupportedRuntime(captain.Runtime)) return;
            if (!String.IsNullOrWhiteSpace(captain.ApiKey) || !String.IsNullOrWhiteSpace(captain.ApiBaseUrl)) return;
            if (HasLaunchIdentity(account)) return;
            throw new CaptainAccountLaunchException(ReasonAccountRequired, account?.Id ?? String.Empty);
        }

        /// <summary>
        /// Captains that would be refused if requireAccountLogin is on: supported runtime, no provider key,
        /// and no account login binding. Assigned accounts whose login is missing are listed with that reason.
        /// </summary>
        public static List<(string CaptainId, string Reason, string? AccountId)> ListAccountLoginRefusals(UsageRoutingSettings? settings, IEnumerable<Captain> captains)
        {
            List<(string CaptainId, string Reason, string? AccountId)> result = new List<(string, string, string?)>();
            if (settings == null || captains == null) return result;
            foreach (Captain captain in captains)
            {
                if (captain == null || String.IsNullOrWhiteSpace(captain.Id) || !IsSupportedRuntime(captain.Runtime)) continue;
                if (!String.IsNullOrWhiteSpace(captain.ApiKey) || !String.IsNullOrWhiteSpace(captain.ApiBaseUrl)) continue;
                UsageAccountSettings? account = FindAccount(settings, captain.Id);
                if (HasLaunchIdentity(account))
                {
                    string? ready = CheckReadiness(account!);
                    if (ready != null) result.Add((captain.Id, ready, account!.Id));
                    continue;
                }
                result.Add((captain.Id, ReasonAccountRequired, account?.Id));
            }
            return result;
        }

        /// <summary>Find the account that lists a captain, or null.</summary>
        public static UsageAccountSettings? FindAccount(UsageRoutingSettings? settings, string? captainId)
        {
            if (settings?.Accounts == null || String.IsNullOrWhiteSpace(captainId)) return null;
            return settings.Accounts.FirstOrDefault(a => a?.CaptainIds != null && a.CaptainIds.Contains(captainId, StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>Reject account launch fields that cannot describe one runtime login.</summary>
        /// <param name="account">Account to validate.</param>
        /// <param name="accountsRoot">
        /// When set, the Admiral's account folder root; a Cursor key file must then sit in that root's folder for the
        /// account. Null checks only the file's own shape, for callers that do not know the data directory.
        /// </param>
        public static void ValidateAccount(UsageAccountSettings account, string? accountsRoot = null)
        {
            if (account == null) throw new ArgumentNullException(nameof(account));
            bool hasHome = !String.IsNullOrWhiteSpace(account.HomeDirectory);
            bool hasKey = !String.IsNullOrWhiteSpace(account.LaunchCredentialEnv);
            bool hasKeyFile = !String.IsNullOrWhiteSpace(account.LaunchCredentialFile);
            if (!account.Runtime.HasValue)
            {
                if (account.RenewClaudeCredentials) throw new ArgumentException("Usage account " + account.Id + " renewClaudeCredentials applies only to a ClaudeCode account with a homeDirectory.");
                if (hasHome || hasKey || hasKeyFile) throw new ArgumentException("Usage account " + account.Id + " sets a login home or key reference without a runtime.");
                return;
            }
            AgentRuntimeEnum runtime = account.Runtime.Value;
            if (account.RenewClaudeCredentials && (runtime != AgentRuntimeEnum.ClaudeCode || !hasHome))
                throw new ArgumentException("Usage account " + account.Id + " renewClaudeCredentials applies only to a ClaudeCode account with a homeDirectory.");
            if (!IsSupportedRuntime(runtime)) throw new ArgumentException("Usage account " + account.Id + " runtime must be ClaudeCode, Codex, OpenCode, Cursor, or Antigravity.");
            if (runtime == AgentRuntimeEnum.Cursor)
            {
                // Replacing Cursor's home would hide git, gh, and ssh configuration; its switch is the key variable.
                if (hasHome) throw new ArgumentException("Usage account " + account.Id + " is a Cursor account; use launchCredentialEnv, not homeDirectory.");
                if (hasKey && !_VariableName.IsMatch(account.LaunchCredentialEnv!)) throw new ArgumentException("Usage account " + account.Id + " launchCredentialEnv must be an environment variable name, not a key.");
                if (hasKey && hasKeyFile) throw new ArgumentException("Usage account " + account.Id + " sets both launchCredentialEnv and launchCredentialFile; choose one.");
                if (hasKeyFile && !AccountLoginPaths.IsAccountKeyFile(account.Id, account.LaunchCredentialFile!, accountsRoot))
                    throw new ArgumentException("Usage account " + account.Id + " launchCredentialFile must be the absolute path of " + AccountLoginPaths.CursorKeyFileName + " inside the account's own folder.");
                return;
            }
            if (hasKey || hasKeyFile) throw new ArgumentException("Usage account " + account.Id + " launchCredentialEnv and launchCredentialFile apply only to Cursor accounts.");
            if (hasHome && !Path.IsPathFullyQualified(account.HomeDirectory!)) throw new ArgumentException("Usage account " + account.Id + " homeDirectory must be an absolute path.");
        }

        /// <summary>
        /// Reject accounts whose runtime differs from a listed captain, and accounts that would change the login of a
        /// captain carrying its own provider key or base URL. Unknown captain IDs are ignored here; preview warns.
        /// </summary>
        public static void ValidateCaptainBindings(UsageRoutingSettings settings, IEnumerable<Captain> captains)
        {
            if (settings?.Accounts == null || captains == null) return;
            Dictionary<string, Captain> byId = new Dictionary<string, Captain>(StringComparer.OrdinalIgnoreCase);
            foreach (Captain captain in captains) if (captain?.Id != null) byId[captain.Id] = captain;
            foreach (UsageAccountSettings account in settings.Accounts)
            {
                if (account?.CaptainIds == null) continue;
                foreach (string captainId in account.CaptainIds)
                {
                    if (!byId.TryGetValue(captainId, out Captain? captain)) continue;
                    if (account.Runtime.HasValue && captain.Runtime != account.Runtime.Value)
                        throw new ArgumentException("Usage account " + account.Id + " runtime " + account.Runtime.Value + " does not match captain " + captainId + " runtime " + captain.Runtime + ".");
                    if (HasLaunchIdentity(account) && (!String.IsNullOrWhiteSpace(captain.ApiKey) || !String.IsNullOrWhiteSpace(captain.ApiBaseUrl)))
                        throw new ArgumentException("Usage account " + account.Id + " sets a login, but captain " + captainId + " carries its own provider key or base URL.");
                }
            }
        }

        /// <summary>
        /// Check that the account's login is present. Returns null when ready or when the account has no login
        /// binding; otherwise a safe reason code. This checks presence only; the runtime itself decides validity. A
        /// login file that is a symbolic link or reparse point is refused with
        /// <see cref="AccountLoginProbe.ReasonCredentialLink"/>: the runtime would read and renew another file's login
        /// through it.
        /// </summary>
        public static string? CheckReadiness(UsageAccountSettings account, Func<string, string?>? readEnvironment = null)
        {
            if (!HasLaunchIdentity(account)) return null;
            Func<string, string?> read = readEnvironment ?? Environment.GetEnvironmentVariable;
            AgentRuntimeEnum runtime = account.Runtime!.Value;
            if (runtime == AgentRuntimeEnum.Cursor)
                return ReadCursorKey(account, read) == null ? ReasonCredentialUnavailable : null;
            string home = account.HomeDirectory!;
            if (!Directory.Exists(home)) return ReasonHomeMissing;
            string? login = LoginFilePath(account);
            if (login == null) return null;
            if (IsLinkOrReparsePoint(new FileInfo(login))) return AccountLoginProbe.ReasonCredentialLink;
            return !File.Exists(login) ? ReasonLoginMissing : null;
        }

        /// <summary>
        /// True when the entry is a symbolic link or a reparse point. A credential file that is one could hand this
        /// account another account's login (and its refresh token), so Armada never reads a credential through it.
        /// </summary>
        /// <param name="info">The credential file.</param>
        /// <returns>True when the entry is a link or reparse point, including a link whose target is missing.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="info"/> is null.</exception>
        public static bool IsLinkOrReparsePoint(FileSystemInfo info)
        {
            if (info == null) throw new ArgumentNullException(nameof(info));
            if (info.LinkTarget != null) return true;
            // Attributes reads as every bit set for a missing entry, so ask only about an entry that exists.
            return info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0;
        }

        /// <summary>The runtime's login file inside the account home, or null when the runtime has none.</summary>
        public static string? LoginFilePath(UsageAccountSettings account)
        {
            if (account?.Runtime == null || String.IsNullOrWhiteSpace(account.HomeDirectory)) return null;
            return account.Runtime.Value switch
            {
                AgentRuntimeEnum.ClaudeCode => Path.Combine(account.HomeDirectory, ".credentials.json"),
                AgentRuntimeEnum.Codex => Path.Combine(account.HomeDirectory, "auth.json"),
                AgentRuntimeEnum.OpenCode => Path.Combine(account.HomeDirectory, "opencode", "auth.json"),
                AgentRuntimeEnum.Antigravity => Path.Combine(account.HomeDirectory, AntigravityTokenFileRelativePath),
                _ => null
            };
        }

        /// <summary>
        /// Environment a captain launches with for its account. Empty when the captain has no account or the account
        /// has no login binding, so such captains launch exactly as before. Throws a named
        /// <see cref="CaptainAccountLaunchException"/> rather than fall back to the shared login.
        /// </summary>
        public static Dictionary<string, string> BuildEnvironment(AgentRuntimeEnum captainRuntime, UsageAccountSettings? account, Func<string, string?>? readEnvironment = null)
        {
            Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!HasLaunchIdentity(account)) return result;
            if (account!.Runtime!.Value != captainRuntime) throw new CaptainAccountLaunchException(ReasonRuntimeMismatch, account.Id);
            string? notReady = CheckReadiness(account, readEnvironment);
            if (notReady != null) throw new CaptainAccountLaunchException(notReady, account.Id);
            Func<string, string?> read = readEnvironment ?? Environment.GetEnvironmentVariable;
            switch (captainRuntime)
            {
                case AgentRuntimeEnum.ClaudeCode: result[ClaudeConfigDirVariable] = account.HomeDirectory!; break;
                case AgentRuntimeEnum.Codex: result[CodexHomeVariable] = account.HomeDirectory!; break;
                case AgentRuntimeEnum.OpenCode: result[OpenCodeDataHomeVariable] = account.HomeDirectory!; break;
                case AgentRuntimeEnum.Cursor: result[CursorApiKeyVariable] = ReadCursorKey(account, read) ?? throw new CaptainAccountLaunchException(ReasonCredentialUnavailable, account.Id); break;
                case AgentRuntimeEnum.Antigravity:
                    // The profile itself is selected by BuildArguments; the sign-in must stay in its token file.
                    result[AntigravityFileTokenStorageVariable] = "true";
                    result[AntigravityDisableAutoUpdateVariable] = "true";
                    break;
                default: throw new CaptainAccountLaunchException(ReasonRuntimeMismatch, account.Id);
            }
            return result;
        }

        /// <summary>
        /// Command-line arguments a captain launches with for its account. Only Antigravity selects its login by a flag
        /// (<c>--gemini_dir &lt;home&gt;</c>); every other runtime returns an empty list, because its switch is a variable
        /// from <see cref="BuildEnvironment"/>. Empty when the captain has no account or the account has no login binding.
        /// </summary>
        /// <param name="captainRuntime">The captain's runtime.</param>
        /// <param name="account">The captain's account, or null.</param>
        /// <returns>The arguments; never null.</returns>
        /// <exception cref="CaptainAccountLaunchException">The account runtime differs from the captain runtime.</exception>
        public static List<string> BuildArguments(AgentRuntimeEnum captainRuntime, UsageAccountSettings? account)
        {
            List<string> result = new List<string>();
            if (!HasLaunchIdentity(account) || captainRuntime != AgentRuntimeEnum.Antigravity) return result;
            if (account!.Runtime!.Value != captainRuntime) throw new CaptainAccountLaunchException(ReasonRuntimeMismatch, account.Id);
            if (String.IsNullOrWhiteSpace(account.HomeDirectory)) return result;
            result.Add(AntigravityProfileArgument);
            result.Add(account.HomeDirectory!);
            return result;
        }

        #endregion

        #region Private-Methods

        /// <summary>The Cursor key from the named variable or the key file, trimmed; null when absent, empty, or a link.</summary>
        private static string? ReadCursorKey(UsageAccountSettings account, Func<string, string?> read)
        {
            string? value = null;
            if (!String.IsNullOrWhiteSpace(account.LaunchCredentialEnv)) value = read(account.LaunchCredentialEnv!);
            else if (!String.IsNullOrWhiteSpace(account.LaunchCredentialFile))
            {
                try
                {
                    FileInfo file = new FileInfo(account.LaunchCredentialFile!);
                    if (IsLinkOrReparsePoint(file)) return null;
                    if (!file.Exists || file.Length > _MaxCredentialFileBytes) return null;
                    value = File.ReadAllText(file.FullName);
                }
                catch (IOException) { return null; }
                catch (UnauthorizedAccessException) { return null; }
            }
            return String.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        #endregion
    }
}
