namespace Armada.Core.Services
{
    using System;
    using System.ComponentModel;
    using System.Diagnostics;
    using System.IO;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Settings;

    /// <summary>
    /// Runs a runtime's own login status command inside an account's login home, with a bounded lifetime. Only runtimes
    /// whose status command reports the login of that home in a machine-readable way are probed: Claude Code
    /// (<c>claude auth status --json</c>) and Codex (<c>codex login status</c>). OpenCode's <c>opencode auth list</c>
    /// exits 0 with human-readable text whether or not a credential exists, and <c>cursor-agent status</c> reports the
    /// stored login and ignores CURSOR_API_KEY, so those runtimes keep the file or variable check. Command output is
    /// read only to decide the result; it is never logged, stored, or returned.
    /// </summary>
    public static class AccountLoginProbe
    {
        #region Public-Members

        /// <summary>
        /// The runtime reports the home as not logged in, or the provider rejected the stored login (an expired or
        /// revoked token) when its usage was read: either way only a new login clears it.
        /// </summary>
        public const string ReasonLoginExpired = "account_login_expired";

        /// <summary>
        /// A captain on the account failed with a provider authentication error that is not a quota or credit limit.
        /// The account stays refused until a successful usage read or a new login.
        /// </summary>
        public const string ReasonLoginRejected = "account_login_rejected";

        /// <summary>The status command did not finish within its timeout.</summary>
        public const string ReasonProbeTimeout = "account_login_probe_timeout";

        /// <summary>The runtime CLI could not be started.</summary>
        public const string ReasonProbeUnavailable = "account_login_probe_unavailable";

        /// <summary>The status command gave a result this probe cannot interpret.</summary>
        public const string ReasonProbeFailed = "account_login_probe_failed";

        /// <summary>
        /// The account home's login file is a symbolic link or reparse point. The runtime would read another file's
        /// login through it (and could renew that login's refresh token), so the home is neither probed nor launched.
        /// </summary>
        public const string ReasonCredentialLink = "account_login_credential_link";

        #endregion

        #region Private-Members

        private const int _MaxOutputChars = 65536;
        private const int _MaxLoginFileBytes = 65536;
        private static readonly JsonSerializerOptions _Json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        #endregion

        #region Public-Methods

        /// <summary>True when the runtime has a status command that reports the login of one home.</summary>
        public static bool HasStatusCommand(AgentRuntimeEnum runtime)
        {
            return runtime == AgentRuntimeEnum.ClaudeCode || runtime == AgentRuntimeEnum.Codex;
        }

        /// <summary>Default CLI name for a probed runtime.</summary>
        public static string DefaultExecutable(AgentRuntimeEnum runtime)
        {
            return runtime switch
            {
                AgentRuntimeEnum.ClaudeCode => "claude",
                AgentRuntimeEnum.Codex => "codex",
                _ => throw new ArgumentException("Runtime " + runtime + " has no login status command.", nameof(runtime))
            };
        }

        /// <summary>
        /// Probe one account. Returns null when the runtime reports the home as logged in, or when the account has no
        /// probed login; otherwise a safe reason code. Never throws for a probe outcome; cancellation still propagates.
        /// </summary>
        /// <param name="account">Account whose login home is probed.</param>
        /// <param name="executable">CLI to run; normally <see cref="DefaultExecutable"/>.</param>
        /// <param name="timeout">Bound on the whole command.</param>
        /// <param name="token">Cancellation token.</param>
        public static async Task<string?> RunAsync(UsageAccountSettings account, string executable, TimeSpan timeout, CancellationToken token = default)
        {
            if (account == null) throw new ArgumentNullException(nameof(account));
            if (String.IsNullOrWhiteSpace(executable)) throw new ArgumentNullException(nameof(executable));
            if (!CaptainAccountLaunch.HasLaunchIdentity(account) || !HasStatusCommand(account.Runtime!.Value) || String.IsNullOrWhiteSpace(account.HomeDirectory)) return null;
            AgentRuntimeEnum runtime = account.Runtime.Value;

            string? loginFile = CaptainAccountLaunch.LoginFilePath(account);
            if (loginFile != null && CaptainAccountLaunch.IsLinkOrReparsePoint(new FileInfo(loginFile))) return ReasonCredentialLink;
            // The runtime's own status command always decides readiness. The login file can be older than the login the
            // runtime holds (a renewed access token, or a credential kept in another store), so its dates never refuse
            // an account here.

            ProcessStartInfo info = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
            };
            if (runtime == AgentRuntimeEnum.ClaudeCode)
            {
                info.ArgumentList.Add("auth");
                info.ArgumentList.Add("status");
                info.ArgumentList.Add("--json");
                info.Environment[CaptainAccountLaunch.ClaudeConfigDirVariable] = account.HomeDirectory;
            }
            else
            {
                info.ArgumentList.Add("login");
                info.ArgumentList.Add("status");
                info.Environment[CaptainAccountLaunch.CodexHomeVariable] = account.HomeDirectory;
            }

            BoundedProcessRequest request = new BoundedProcessRequest(info, timeout)
            {
                OutputLimitBytes = _MaxOutputChars,
                OutputShape = BoundedOutputShapeEnum.Head
            };
            BoundedProcessResult result;
            try
            {
                result = await BoundedProcessRunner.RunAsync(request, token).ConfigureAwait(false);
            }
            catch (Win32Exception)
            {
                return ReasonProbeUnavailable;
            }
            catch (FileNotFoundException)
            {
                return ReasonProbeUnavailable;
            }

            if (result.Cancelled)
            {
                token.ThrowIfCancellationRequested();
                throw new OperationCanceledException(token);
            }
            if (result.TimedOut) return ReasonProbeTimeout;

            int exitCode = result.ExitCode ?? -1;
            return runtime == AgentRuntimeEnum.ClaudeCode
                ? InterpretClaude(exitCode, result.StandardOutput)
                : InterpretCodex(exitCode, result.StandardOutput + "\n" + result.StandardError);
        }

        /// <summary>
        /// When a Claude Code account's sign-in ends for good: the <c>refreshTokenExpiresAt</c> of the account home's
        /// login file, which renewing the access token does not move. Informational only, for reporting when a sign-in
        /// expires: <see cref="RunAsync"/> never refuses an account on it, because the runtime's status command decides
        /// whether the login is current. Reads the file only; never writes or renews it, and reads no token. Null when the account is not a Claude Code login home, the file is missing, larger than 64 KB,
        /// a symbolic link or reparse point, not a login document, or records no such date.
        /// </summary>
        /// <param name="account">Account whose login home is read.</param>
        /// <returns>The end of the sign-in in UTC, or null.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="account"/> is null.</exception>
        public static DateTime? ReadSignInEnd(UsageAccountSettings account)
        {
            if (account == null) throw new ArgumentNullException(nameof(account));
            if (account.Runtime != AgentRuntimeEnum.ClaudeCode) return null;
            string? path = CaptainAccountLaunch.LoginFilePath(account);
            if (path == null) return null;
            try
            {
                FileInfo file = new FileInfo(path);
                if (CaptainAccountLaunch.IsLinkOrReparsePoint(file)) return null;
                if (!file.Exists || file.Length > _MaxLoginFileBytes) return null;
                ClaudeLoginFile? login = JsonSerializer.Deserialize<ClaudeLoginFile>(File.ReadAllText(file.FullName), _Json);
                long? end = login?.ClaudeAiOauth?.RefreshTokenExpiresAt;
                if (!end.HasValue || end.Value <= 0) return null;
                return DateTimeOffset.FromUnixTimeMilliseconds(end.Value).UtcDateTime;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (JsonException) { return null; }
            catch (ArgumentOutOfRangeException) { return null; }
        }

        #endregion

        #region Private-Methods

        private static string? InterpretClaude(int exitCode, string output)
        {
            ClaudeStatus? status;
            try { status = JsonSerializer.Deserialize<ClaudeStatus>(output, _Json); }
            catch (JsonException) { return ReasonProbeFailed; }
            if (status?.LoggedIn == true && exitCode == 0) return null;
            if (status?.LoggedIn == false) return ReasonLoginExpired;
            return ReasonProbeFailed;
        }

        private static string? InterpretCodex(int exitCode, string output)
        {
            if (exitCode == 0) return null;
            return output.Contains("Not logged in", StringComparison.OrdinalIgnoreCase) ? ReasonLoginExpired : ReasonProbeFailed;
        }

        private sealed class ClaudeStatus
        {
            public bool? LoggedIn { get; set; }
        }

        /// <summary>The only part of a Claude Code login file this probe reads; tokens are never deserialized.</summary>
        private sealed class ClaudeLoginFile
        {
            public ClaudeLoginOAuth? ClaudeAiOauth { get; set; }
        }

        private sealed class ClaudeLoginOAuth
        {
            public long? RefreshTokenExpiresAt { get; set; }
        }

        #endregion
    }
}
