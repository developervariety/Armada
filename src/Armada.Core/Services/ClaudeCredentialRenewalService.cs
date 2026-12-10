namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Net;
    using System.Net.Http;
    using System.Net.Http.Headers;
    using System.Text;
    using System.Text.Encodings.Web;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Settings;

    /// <summary>
    /// Opt-in renewal of an idle Claude Code subscription sign-in in a usage account's login home, done the way Claude Code
    /// renews it, so usage measurement keeps working while no captain uses the login. An account opts in with
    /// <see cref="UsageAccountSettings.RenewClaudeCredentials"/>; every other account is never read or renewed.
    /// <para>
    /// Refresh tokens rotate, so renewal runs only under the home's exclusive lease: the in-process
    /// <see cref="ClaudeHomeLeases"/> lease (refused while a captain or another renewal holds the home) and an
    /// exclusive lock file in the home for other processes. Under the lease the login file is re-read, and nothing is
    /// sent when it is not due. The renewed login is written to a new file created beside it with owner-only permissions
    /// and moved over it, so a reader sees the old or the new login and never a partial one. A login file that is a
    /// symbolic link or reparse point is never read or replaced. Token material is never logged or returned; the report
    /// carries only the outcome and the expiry times (including the sign-in's <c>refreshTokenExpiresAt</c>).
    /// </para>
    /// Thread safe.
    /// </summary>
    public class ClaudeCredentialRenewalService
    {
        #region Public-Members

        /// <summary>
        /// Claude Code's login file name inside a login home.
        /// </summary>
        public const string CredentialFileName = ".credentials.json";

        /// <summary>
        /// Lock file Armada holds in a login home while it renews the sign-in.
        /// </summary>
        public const string LockFileName = ".armada-credential-renewal.lock";

        /// <summary>
        /// Claude Code's OAuth token endpoint. Default <c>https://platform.claude.com/v1/oauth/token</c>.
        /// </summary>
        /// <exception cref="ArgumentNullException">The value is null.</exception>
        public Uri Endpoint
        {
            get => _Endpoint;
            set => _Endpoint = value ?? throw new ArgumentNullException(nameof(Endpoint));
        }

        /// <summary>
        /// OAuth client used when the saved login records none. Default Claude Code's public client identifier.
        /// </summary>
        public string DefaultClientId
        {
            get => _DefaultClientId;
            set => _DefaultClientId = String.IsNullOrWhiteSpace(value) ? _BuiltInClientId : value.Trim();
        }

        /// <summary>
        /// Deadline for the token request, in seconds. Default 15, clamped to 1..120.
        /// </summary>
        public int TimeoutSeconds
        {
            get => _TimeoutSeconds;
            set => _TimeoutSeconds = Math.Clamp(value, 1, 120);
        }

        /// <summary>
        /// Largest token endpoint answer and login file accepted, in bytes. Default 65536, clamped to 1024..1048576.
        /// </summary>
        public int MaximumBytes
        {
            get => _MaximumBytes;
            set => _MaximumBytes = Math.Clamp(value, 1024, 1048576);
        }

        #endregion

        #region Private-Members

        private const string _BuiltInClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
        private static readonly HttpClient _DefaultClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
        private static readonly JsonSerializerOptions _Output = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        private readonly ClaudeHomeLeases _Leases;
        private readonly HttpClient _Client;
        private readonly Func<DateTimeOffset> _Clock;
        private Uri _Endpoint = new Uri("https://platform.claude.com/v1/oauth/token");
        private string _DefaultClientId = _BuiltInClientId;
        private int _TimeoutSeconds = 15;
        private int _MaximumBytes = 64 * 1024;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="leases">Login-home leases, or null for <see cref="ClaudeHomeLeases.Shared"/>.</param>
        /// <param name="client">HTTP client for the token request, or null for a shared client that follows no redirects.</param>
        /// <param name="clock">UTC clock, or null for the system clock.</param>
        public ClaudeCredentialRenewalService(ClaudeHomeLeases? leases = null, HttpClient? client = null, Func<DateTimeOffset>? clock = null)
        {
            _Leases = leases ?? ClaudeHomeLeases.Shared;
            _Client = client ?? _DefaultClient;
            _Clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// True when the account opted in and can be renewed: a ClaudeCode account with a login home.
        /// </summary>
        /// <param name="account">The account, or null.</param>
        /// <returns>True when renewal applies.</returns>
        public static bool IsEnabled(UsageAccountSettings? account)
        {
            return account != null
                && account.RenewClaudeCredentials
                && account.Runtime == AgentRuntimeEnum.ClaudeCode
                && !String.IsNullOrWhiteSpace(account.HomeDirectory);
        }

        /// <summary>
        /// Renew the account's sign-in when its access token expires within
        /// <see cref="UsageAccountSettings.ClaudeRenewalLeadMinutes"/>. Never waits for a running captain.
        /// </summary>
        /// <param name="account">The usage account.</param>
        /// <param name="token">Cancellation token. Once the provider issues new tokens they are always saved.</param>
        /// <returns>The outcome and expiry times; never token material.</returns>
        /// <exception cref="ArgumentNullException">The account is null.</exception>
        public async Task<ClaudeCredentialRenewalReport> RenewIfDueAsync(UsageAccountSettings account, CancellationToken token = default)
        {
            if (account == null) throw new ArgumentNullException(nameof(account));
            DateTime attempted = _Clock().UtcDateTime;
            if (!IsEnabled(account)) return new ClaudeCredentialRenewalReport(account.Id, ClaudeCredentialRenewalOutcomeEnum.Disabled, attempted);

            string home = account.HomeDirectory!;
            if (!Directory.Exists(home)) return new ClaudeCredentialRenewalReport(account.Id, ClaudeCredentialRenewalOutcomeEnum.Rejected, attempted);

            if (!_Leases.TryAcquireExclusive(home, out IDisposable? lease) || lease == null)
                return new ClaudeCredentialRenewalReport(account.Id, ClaudeCredentialRenewalOutcomeEnum.InUse, attempted);

            using (lease)
            {
                FileStream? fileLock = TryLockHome(home);
                if (fileLock == null) return new ClaudeCredentialRenewalReport(account.Id, ClaudeCredentialRenewalOutcomeEnum.InUse, attempted);
                using (fileLock)
                {
                    return await RenewLockedAsync(account, home, attempted, token).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Wrap a usage collector so an opted-in Claude account renews a due sign-in before its usage is read. A renewal
        /// that does not succeed never stops the read; the collector reports the login state as it finds it.
        /// </summary>
        /// <param name="inner">The collector to call after the renewal.</param>
        /// <returns>The wrapped collector.</returns>
        /// <exception cref="ArgumentNullException">The collector is null.</exception>
        public Func<UsageAccountSettings, CancellationToken, Task<ProviderUsageSnapshot>> WrapCollector(Func<UsageAccountSettings, CancellationToken, Task<ProviderUsageSnapshot>> inner)
        {
            if (inner == null) throw new ArgumentNullException(nameof(inner));
            return async (account, token) =>
            {
                if (IsEnabled(account) && String.Equals(account.Collector, "Claude", StringComparison.Ordinal))
                    await RenewIfDueAsync(account, token).ConfigureAwait(false);
                return await inner(account, token).ConfigureAwait(false);
            };
        }

        /// <summary>
        /// Write a login file as one replacement: a new file is created beside it (it must not exist, so a planted link is
        /// never followed), given owner-only permissions, flushed, and moved over the old file. A target that is a
        /// symbolic link or reparse point is refused before and again just before the move.
        /// </summary>
        /// <param name="path">The login file.</param>
        /// <param name="content">The new content.</param>
        /// <exception cref="ArgumentNullException">A value is null or empty.</exception>
        /// <exception cref="IOException">The target is a link, or the write failed.</exception>
        public static void WriteCredentialFileAtomically(string path, string content)
        {
            if (String.IsNullOrWhiteSpace(path)) throw new ArgumentNullException(nameof(path));
            if (content == null) throw new ArgumentNullException(nameof(content));

            FileInfo target = new FileInfo(path);
            if (CaptainAccountLaunch.IsLinkOrReparsePoint(target)) throw new IOException("The login file is a link and is not replaced.");
            string directory = target.DirectoryName ?? throw new IOException("The login file has no directory.");
            string temporary = Path.Combine(directory, "." + target.Name + "." + Guid.NewGuid().ToString("N") + ".tmp");

            FileStreamOptions options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            try
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(content);
                using (FileStream stream = new FileStream(temporary, options))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (CaptainAccountLaunch.IsLinkOrReparsePoint(new FileInfo(path))) throw new IOException("The login file is a link and is not replaced.");
                File.Move(temporary, path, true);
            }
            finally
            {
                try
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
                catch (IOException)
                {
                    // The leftover file holds no more than the login it was written for, with owner-only permissions.
                }
                catch (UnauthorizedAccessException)
                {
                    // Same as above.
                }
            }
        }

        #endregion

        #region Private-Methods

        private async Task<ClaudeCredentialRenewalReport> RenewLockedAsync(UsageAccountSettings account, string home, DateTime attempted, CancellationToken token)
        {
            ClaudeCredentialRenewalReport report = new ClaudeCredentialRenewalReport(account.Id, ClaudeCredentialRenewalOutcomeEnum.Failed, attempted);
            string path = Path.Combine(home, CredentialFileName);
            FileInfo file = new FileInfo(path);
            if (CaptainAccountLaunch.IsLinkOrReparsePoint(file))
            {
                report.Outcome = ClaudeCredentialRenewalOutcomeEnum.CredentialLink;
                return report;
            }

            if (!file.Exists)
            {
                report.Outcome = ClaudeCredentialRenewalOutcomeEnum.Rejected;
                return report;
            }

            CredentialDocument? document;
            try
            {
                document = await ReadDocumentAsync(path, token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is JsonException || e is InvalidDataException)
            {
                return report;
            }

            CredentialOAuth? oauth = document?.ClaudeAiOauth;
            if (document == null || oauth == null || String.IsNullOrWhiteSpace(oauth.RefreshToken))
            {
                report.Outcome = ClaudeCredentialRenewalOutcomeEnum.Rejected;
                return report;
            }

            long now = _Clock().ToUnixTimeMilliseconds();
            report.AccessTokenExpiresUtc = ToUtc(oauth.ExpiresAt);
            report.RefreshTokenExpiresUtc = ToUtc(oauth.RefreshTokenExpiresAt);
            if (oauth.RefreshTokenExpiresAt.HasValue && oauth.RefreshTokenExpiresAt.Value > 0 && oauth.RefreshTokenExpiresAt.Value <= now)
            {
                report.Outcome = ClaudeCredentialRenewalOutcomeEnum.Rejected;
                return report;
            }

            long due = now + ((long)account.ClaudeRenewalLeadMinutes * 60L * 1000L);
            if (oauth.ExpiresAt.HasValue && oauth.ExpiresAt.Value > due)
            {
                report.Outcome = ClaudeCredentialRenewalOutcomeEnum.NotNeeded;
                return report;
            }

            TokenRequest body = new TokenRequest
            {
                RefreshToken = oauth.RefreshToken!,
                ClientId = String.IsNullOrWhiteSpace(oauth.ClientId) ? _DefaultClientId : oauth.ClientId!,
                Scope = JoinScopes(oauth.Scopes)
            };

            TokenResponse? answer;
            try
            {
                using (CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(_TimeoutSeconds));
                    using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, _Endpoint))
                    {
                        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
                        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                        using (HttpResponseMessage reply = await _Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false))
                        {
                            report.HttpStatusCode = (int)reply.StatusCode;
                            string text = await ReadBoundedAsync(reply.Content, deadline.Token).ConfigureAwait(false);
                            answer = Parse(text);
                            if (reply.StatusCode == HttpStatusCode.BadRequest || reply.StatusCode == HttpStatusCode.Unauthorized)
                            {
                                if (String.Equals(answer?.Error, "invalid_grant", StringComparison.Ordinal))
                                    report.Outcome = ClaudeCredentialRenewalOutcomeEnum.Rejected;
                                return report;
                            }

                            if (!reply.IsSuccessStatusCode) return report;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return report;
            }
            catch (HttpRequestException)
            {
                return report;
            }
            catch (InvalidDataException)
            {
                return report;
            }

            if (answer == null || String.IsNullOrWhiteSpace(answer.AccessToken) || !answer.ExpiresIn.HasValue || answer.ExpiresIn.Value <= 0)
                return report;

            long issued = _Clock().ToUnixTimeMilliseconds();
            oauth.AccessToken = answer.AccessToken;
            // The endpoint may keep the existing refresh token by leaving it out.
            if (!String.IsNullOrWhiteSpace(answer.RefreshToken)) oauth.RefreshToken = answer.RefreshToken;
            oauth.ExpiresAt = issued + (answer.ExpiresIn.Value * 1000L);
            if (answer.RefreshTokenExpiresIn.HasValue && answer.RefreshTokenExpiresIn.Value > 0)
                oauth.RefreshTokenExpiresAt = issued + (answer.RefreshTokenExpiresIn.Value * 1000L);
            if (!String.IsNullOrWhiteSpace(answer.Scope))
                oauth.Scopes = new List<string>(answer.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries));

            // The old refresh token is spent once the provider answered, so the new login is saved even when the caller has
            // since cancelled.
            try
            {
                WriteCredentialFileAtomically(path, JsonSerializer.Serialize(document, _Output));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return report;
            }

            report.Outcome = ClaudeCredentialRenewalOutcomeEnum.Renewed;
            report.AccessTokenExpiresUtc = ToUtc(oauth.ExpiresAt);
            report.RefreshTokenExpiresUtc = ToUtc(oauth.RefreshTokenExpiresAt);
            return report;
        }

        // The lock file stays in the home after the renewal: deleting it on close would let a process that opened the old
        // file and a process that created a new one both believe they hold the lock.
        private static FileStream? TryLockHome(string home)
        {
            string path = Path.Combine(home, LockFileName);
            try
            {
                if (CaptainAccountLaunch.IsLinkOrReparsePoint(new FileInfo(path))) return null;
                FileStreamOptions options = new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None
                };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                return new FileStream(path, options);
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        private async Task<CredentialDocument?> ReadDocumentAsync(string path, CancellationToken token)
        {
            string text;
            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length > _MaximumBytes) throw new InvalidDataException("The login file is too large.");
                text = await ReadBoundedAsync(stream, token).ConfigureAwait(false);
            }

            return JsonSerializer.Deserialize<CredentialDocument>(text);
        }

        private async Task<string> ReadBoundedAsync(HttpContent content, CancellationToken token)
        {
            if (content.Headers.ContentLength > _MaximumBytes) throw new InvalidDataException("The token endpoint answer is too large.");
            using (Stream stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false))
            {
                return await ReadBoundedAsync(stream, token).ConfigureAwait(false);
            }
        }

        private async Task<string> ReadBoundedAsync(Stream stream, CancellationToken token)
        {
            using (MemoryStream buffer = new MemoryStream())
            {
                byte[] chunk = new byte[8192];
                while (true)
                {
                    int read = await stream.ReadAsync(chunk.AsMemory(), token).ConfigureAwait(false);
                    if (read == 0) break;
                    if (buffer.Length + read > _MaximumBytes) throw new InvalidDataException("The answer is too large.");
                    buffer.Write(chunk, 0, read);
                }

                return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            }
        }

        private static TokenResponse? Parse(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return null;
            try
            {
                return JsonSerializer.Deserialize<TokenResponse>(text);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string? JoinScopes(List<string>? scopes)
        {
            if (scopes == null || scopes.Count == 0) return null;
            List<string> kept = scopes.FindAll(s => !String.IsNullOrWhiteSpace(s));
            return kept.Count == 0 ? null : String.Join(" ", kept);
        }

        private static DateTime? ToUtc(long? unixMilliseconds)
        {
            if (!unixMilliseconds.HasValue || unixMilliseconds.Value <= 0) return null;
            try
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds.Value).UtcDateTime;
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        #endregion

        #region Private-Types

        /// <summary>
        /// A Claude Code login file. Fields Armada does not change round-trip unchanged through the extension data.
        /// </summary>
        private sealed class CredentialDocument
        {
            [JsonPropertyName("claudeAiOauth")]
            public CredentialOAuth? ClaudeAiOauth { get; set; }

            [JsonExtensionData]
            public Dictionary<string, JsonElement>? Other { get; set; }
        }

        private sealed class CredentialOAuth
        {
            [JsonPropertyName("accessToken")]
            public string? AccessToken { get; set; }

            [JsonPropertyName("refreshToken")]
            public string? RefreshToken { get; set; }

            [JsonPropertyName("expiresAt")]
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public long? ExpiresAt { get; set; }

            [JsonPropertyName("refreshTokenExpiresAt")]
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public long? RefreshTokenExpiresAt { get; set; }

            [JsonPropertyName("scopes")]
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public List<string>? Scopes { get; set; }

            [JsonPropertyName("clientId")]
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public string? ClientId { get; set; }

            [JsonExtensionData]
            public Dictionary<string, JsonElement>? Other { get; set; }
        }

        private sealed class TokenRequest
        {
            [JsonPropertyName("grant_type")]
            public string GrantType { get; set; } = "refresh_token";

            [JsonPropertyName("refresh_token")]
            public string RefreshToken { get; set; } = String.Empty;

            [JsonPropertyName("client_id")]
            public string ClientId { get; set; } = String.Empty;

            [JsonPropertyName("scope")]
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public string? Scope { get; set; }
        }

        private sealed class TokenResponse
        {
            [JsonPropertyName("access_token")]
            public string? AccessToken { get; set; }

            [JsonPropertyName("refresh_token")]
            public string? RefreshToken { get; set; }

            [JsonPropertyName("expires_in")]
            public long? ExpiresIn { get; set; }

            [JsonPropertyName("refresh_token_expires_in")]
            public long? RefreshTokenExpiresIn { get; set; }

            [JsonPropertyName("scope")]
            public string? Scope { get; set; }

            [JsonPropertyName("error")]
            public string? Error { get; set; }
        }

        #endregion
    }
}
