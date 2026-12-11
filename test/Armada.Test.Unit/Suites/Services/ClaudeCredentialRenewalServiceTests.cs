namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Net;
    using System.Net.Http;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Test.Common;

    /// <summary>
    /// Opt-in Claude credential renewal against a stubbed token endpoint and a temporary Claude home holding made-up
    /// values. No real login file and no network endpoint is touched.
    /// </summary>
    public sealed class ClaudeCredentialRenewalServiceTests : TestSuite
    {
        /// <inheritdoc />
        public override string Name => "Claude Credential Renewal";

        private static readonly DateTimeOffset _Now = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

        private sealed class StubHandler : HttpMessageHandler
        {
            public List<HttpMethod> Methods { get; } = new List<HttpMethod>();

            public List<Uri?> Uris { get; } = new List<Uri?>();

            public List<string> Bodies { get; } = new List<string>();

            public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } =
                (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Methods.Add(request.Method);
                Uris.Add(request.RequestUri);
                Bodies.Add(request.Content == null ? String.Empty : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                return await Respond(request, cancellationToken).ConfigureAwait(false);
            }
        }

        private sealed class RequestBody
        {
            [System.Text.Json.Serialization.JsonPropertyName("grant_type")]
            public string? GrantType { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("refresh_token")]
            public string? RefreshToken { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("client_id")]
            public string? ClientId { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("scope")]
            public string? Scope { get; set; }
        }

        private sealed class SavedDocument
        {
            [System.Text.Json.Serialization.JsonPropertyName("claudeAiOauth")]
            public SavedOAuth? ClaudeAiOauth { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("otherSection")]
            public SavedOther? OtherSection { get; set; }
        }

        private sealed class SavedOAuth
        {
            [System.Text.Json.Serialization.JsonPropertyName("accessToken")]
            public string? AccessToken { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("refreshToken")]
            public string? RefreshToken { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("expiresAt")]
            public long? ExpiresAt { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("refreshTokenExpiresAt")]
            public long? RefreshTokenExpiresAt { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("subscriptionType")]
            public string? SubscriptionType { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("scopes")]
            public List<string>? Scopes { get; set; }
        }

        private sealed class SavedOther
        {
            [System.Text.Json.Serialization.JsonPropertyName("kept")]
            public string? Kept { get; set; }
        }

        private static string TempHome()
        {
            string path = Path.Combine(Path.GetTempPath(), "armada_claude_renewal_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        private static UsageAccountSettings Account(string home, bool optIn = true)
        {
            UsageAccountSettings account = new UsageAccountSettings();
            account.Id = "claude-example";
            account.Runtime = AgentRuntimeEnum.ClaudeCode;
            account.HomeDirectory = home;
            account.Collector = "Claude";
            account.RenewClaudeCredentials = optIn;
            return account;
        }

        private static string CredentialPath(string home) => Path.Combine(home, ClaudeCredentialRenewalService.CredentialFileName);

        private static void WriteLogin(string home, TimeSpan accessExpiresIn, TimeSpan? refreshExpiresIn = null)
        {
            long expiresAt = _Now.Add(accessExpiresIn).ToUnixTimeMilliseconds();
            string refreshExpiry = refreshExpiresIn.HasValue
                ? ",\"refreshTokenExpiresAt\":" + _Now.Add(refreshExpiresIn.Value).ToUnixTimeMilliseconds()
                : String.Empty;
            string json = "{\"claudeAiOauth\":{\"accessToken\":\"fake-access-old\",\"refreshToken\":\"fake-refresh-old\",\"expiresAt\":" + expiresAt
                + refreshExpiry + ",\"scopes\":[\"user:inference\",\"user:profile\"],\"subscriptionType\":\"example\"},"
                + "\"otherSection\":{\"kept\":\"yes\"}}";
            File.WriteAllText(CredentialPath(home), json);
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body)
        {
            HttpResponseMessage response = new HttpResponseMessage(status);
            response.Content = new StringContent(body, Encoding.UTF8, "application/json");
            return response;
        }

        private static ClaudeCredentialRenewalService Service(StubHandler handler, ClaudeHomeLeases? leases = null)
        {
            return new ClaudeCredentialRenewalService(leases ?? new ClaudeHomeLeases(), new HttpClient(handler), () => _Now);
        }

        private static SavedDocument ReadSaved(string home)
        {
            return JsonSerializer.Deserialize<SavedDocument>(File.ReadAllText(CredentialPath(home)))!;
        }

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("Renewal is off unless the account opts in", async () =>
            {
                string home = TempHome();
                try
                {
                    WriteLogin(home, TimeSpan.FromMinutes(1));
                    StubHandler handler = new StubHandler();
                    ClaudeCredentialRenewalReport report = await Service(handler).RenewIfDueAsync(Account(home, false));
                    AssertEqual(ClaudeCredentialRenewalOutcomeEnum.Disabled, report.Outcome);
                    AssertEqual(0, handler.Methods.Count, "no request without the opt-in");
                    AssertFalse(ClaudeCredentialRenewalService.IsEnabled(Account(home, false)));
                    UsageAccountSettings codex = Account(home);
                    codex.Runtime = AgentRuntimeEnum.Codex;
                    AssertFalse(ClaudeCredentialRenewalService.IsEnabled(codex), "only ClaudeCode accounts renew");
                    AssertFalse(File.Exists(Path.Combine(home, ClaudeCredentialRenewalService.LockFileName)), "a disabled account leaves the home untouched");
                }
                finally
                {
                    Directory.Delete(home, true);
                }
            });

            await RunTest("A login that is not due is left alone", async () =>
            {
                string home = TempHome();
                try
                {
                    WriteLogin(home, TimeSpan.FromHours(4), TimeSpan.FromDays(10));
                    string before = File.ReadAllText(CredentialPath(home));
                    StubHandler handler = new StubHandler();
                    ClaudeCredentialRenewalReport report = await Service(handler).RenewIfDueAsync(Account(home));
                    AssertEqual(ClaudeCredentialRenewalOutcomeEnum.NotNeeded, report.Outcome);
                    AssertEqual(0, handler.Methods.Count);
                    AssertEqual(before, File.ReadAllText(CredentialPath(home)));
                    AssertEqual((DateTime?)_Now.AddDays(10).UtcDateTime, report.RefreshTokenExpiresUtc, "the refresh token expiry is reported");
                }
                finally
                {
                    Directory.Delete(home, true);
                }
            });

            await RunTest("A due login is renewed and saved atomically with every other field kept", async () =>
            {
                string home = TempHome();
                try
                {
                    WriteLogin(home, TimeSpan.FromMinutes(5));
                    StubHandler handler = new StubHandler();
                    handler.Respond = (_, _) => Task.FromResult(Json(HttpStatusCode.OK,
                        "{\"access_token\":\"fake-access-new\",\"refresh_token\":\"fake-refresh-new\",\"expires_in\":3600,\"refresh_token_expires_in\":86400,\"scope\":\"user:inference\"}"));
                    ClaudeCredentialRenewalService service = Service(handler);

                    ClaudeCredentialRenewalReport report = await service.RenewIfDueAsync(Account(home));

                    AssertEqual(ClaudeCredentialRenewalOutcomeEnum.Renewed, report.Outcome);
                    AssertEqual((int?)200, report.HttpStatusCode);
                    AssertEqual((DateTime?)_Now.AddHours(1).UtcDateTime, report.AccessTokenExpiresUtc);
                    AssertEqual((DateTime?)_Now.AddDays(1).UtcDateTime, report.RefreshTokenExpiresUtc, "the new refresh token expiry is reported");

                    AssertEqual(1, handler.Methods.Count);
                    AssertEqual(HttpMethod.Post, handler.Methods[0]);
                    AssertEqual(service.Endpoint, handler.Uris[0]);
                    RequestBody sent = JsonSerializer.Deserialize<RequestBody>(handler.Bodies[0])!;
                    AssertEqual("refresh_token", sent.GrantType);
                    AssertEqual("fake-refresh-old", sent.RefreshToken);
                    AssertEqual(service.DefaultClientId, sent.ClientId);
                    AssertEqual("user:inference user:profile", sent.Scope);

                    SavedDocument saved = ReadSaved(home);
                    AssertEqual("fake-access-new", saved.ClaudeAiOauth!.AccessToken);
                    AssertEqual("fake-refresh-new", saved.ClaudeAiOauth.RefreshToken);
                    AssertEqual(_Now.AddHours(1).ToUnixTimeMilliseconds(), saved.ClaudeAiOauth.ExpiresAt!.Value);
                    AssertEqual(_Now.AddDays(1).ToUnixTimeMilliseconds(), saved.ClaudeAiOauth.RefreshTokenExpiresAt!.Value);
                    AssertEqual("example", saved.ClaudeAiOauth.SubscriptionType, "unknown login fields are kept");
                    AssertEqual("yes", saved.OtherSection!.Kept, "unknown top-level sections are kept");
                    AssertEqual(1, saved.ClaudeAiOauth.Scopes!.Count, "the granted scope replaces the old list");

                    if (!OperatingSystem.IsWindows())
                    {
                        UnixFileMode mode = File.GetUnixFileMode(CredentialPath(home));
                        AssertEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode, "the saved login is owner-only");
                    }

                    List<string> entries = new List<string>();
                    foreach (string entry in Directory.GetFileSystemEntries(home)) entries.Add(Path.GetFileName(entry));
                    entries.Sort(StringComparer.Ordinal);
                    AssertEqual(ClaudeCredentialRenewalService.LockFileName + "," + ClaudeCredentialRenewalService.CredentialFileName, String.Join(",", entries),
                        "no temporary file is left behind");
                }
                finally
                {
                    Directory.Delete(home, true);
                }
            });

            await RunTest("A running captain on the home blocks renewal until its lease ends", async () =>
            {
                string home = TempHome();
                try
                {
                    WriteLogin(home, TimeSpan.FromMinutes(5));
                    StubHandler handler = new StubHandler();
                    handler.Respond = (_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{\"access_token\":\"fake-access-new\",\"expires_in\":3600}"));
                    ClaudeHomeLeases leases = new ClaudeHomeLeases();
                    ClaudeCredentialRenewalService service = Service(handler, leases);

                    using (leases.AcquireShared(home + Path.DirectorySeparatorChar))
                    {
                        ClaudeCredentialRenewalReport blocked = await service.RenewIfDueAsync(Account(home));
                        AssertEqual(ClaudeCredentialRenewalOutcomeEnum.InUse, blocked.Outcome, "a shared lease blocks the exclusive renewal");
                        AssertEqual(0, handler.Methods.Count, "no request while a captain uses the home");
                    }

                    AssertFalse(leases.IsHeld(home), "the lease is released");
                    ClaudeCredentialRenewalReport renewed = await service.RenewIfDueAsync(Account(home));
                    AssertEqual(ClaudeCredentialRenewalOutcomeEnum.Renewed, renewed.Outcome);
                    AssertEqual("fake-refresh-old", ReadSaved(home).ClaudeAiOauth!.RefreshToken, "an answer without a refresh token keeps the old one");
                    AssertFalse(leases.IsHeld(home), "the renewal releases its exclusive lease");
                }
                finally
                {
                    Directory.Delete(home, true);
                }
            });

            await RunTest("Another process holding the home lock blocks renewal", async () =>
            {
                string home = TempHome();
                try
                {
                    WriteLogin(home, TimeSpan.FromMinutes(5));
                    StubHandler handler = new StubHandler();
                    using (FileStream held = new FileStream(Path.Combine(home, ClaudeCredentialRenewalService.LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                    {
                        ClaudeCredentialRenewalReport report = await Service(handler).RenewIfDueAsync(Account(home));
                        AssertEqual(ClaudeCredentialRenewalOutcomeEnum.InUse, report.Outcome);
                    }

                    AssertEqual(0, handler.Methods.Count);
                }
                finally
                {
                    Directory.Delete(home, true);
                }
            });

            await RunTest("A shared lease waits for an exclusive one only up to its limit", () =>
            {
                ClaudeHomeLeases leases = new ClaudeHomeLeases();
                leases.SharedWaitMilliseconds = 20;
                string home = Path.Combine(Path.GetTempPath(), "armada_claude_lease_" + Guid.NewGuid().ToString("N"));
                AssertTrue(leases.TryAcquireExclusive(home, out IDisposable? exclusive));
                AssertFalse(leases.TryAcquireExclusive(home, out IDisposable? second), "a second exclusive lease is refused");
                AssertNull(second);
                using (IDisposable shared = leases.AcquireShared(home))
                {
                    AssertTrue(leases.IsHeld(home));
                }

                exclusive!.Dispose();
                exclusive.Dispose();
                AssertFalse(leases.IsHeld(home), "a lease released twice does not go negative");
                leases.SharedWaitMilliseconds = -5;
                AssertEqual(0, leases.SharedWaitMilliseconds, "the wait is clamped");
            });

            await RunTest("An invalid_grant answer is a rejection and leaves the login unchanged", async () =>
            {
                string home = TempHome();
                try
                {
                    WriteLogin(home, TimeSpan.FromMinutes(5));
                    string before = File.ReadAllText(CredentialPath(home));
                    StubHandler handler = new StubHandler();
                    handler.Respond = (_, _) => Task.FromResult(Json(HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\"}"));
                    ClaudeCredentialRenewalReport report = await Service(handler).RenewIfDueAsync(Account(home));
                    AssertEqual(ClaudeCredentialRenewalOutcomeEnum.Rejected, report.Outcome);
                    AssertEqual((int?)400, report.HttpStatusCode);
                    AssertEqual(before, File.ReadAllText(CredentialPath(home)));

                    handler.Respond = (_, _) => Task.FromResult(Json(HttpStatusCode.BadRequest, "{\"error\":\"invalid_request\"}"));
                    AssertEqual(ClaudeCredentialRenewalOutcomeEnum.Failed, (await Service(handler).RenewIfDueAsync(Account(home))).Outcome,
                        "another 400 is a failure, not a rejection");
                }
                finally
                {
                    Directory.Delete(home, true);
                }
            });

            await RunTest("Server errors, oversized answers and timeouts fail without touching the login", async () =>
            {
                string home = TempHome();
                try
                {
                    WriteLogin(home, TimeSpan.FromMinutes(5));
                    string before = File.ReadAllText(CredentialPath(home));

                    StubHandler failing = new StubHandler();
                    ClaudeCredentialRenewalReport serverError = await Service(failing).RenewIfDueAsync(Account(home));
                    AssertEqual(ClaudeCredentialRenewalOutcomeEnum.Failed, serverError.Outcome);
                    AssertEqual((int?)500, serverError.HttpStatusCode);

                    StubHandler oversized = new StubHandler();
                    oversized.Respond = (_, _) => Task.FromResult(Json(HttpStatusCode.OK,
                        "{\"access_token\":\"" + new string('a', 4096) + "\",\"expires_in\":3600}"));
                    ClaudeCredentialRenewalService small = Service(oversized);
                    small.MaximumBytes = 1024;
                    AssertEqual(ClaudeCredentialRenewalOutcomeEnum.Failed, (await small.RenewIfDueAsync(Account(home))).Outcome);

                    StubHandler hanging = new StubHandler();
                    hanging.Respond = async (_, token) =>
                    {
                        await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                        return new HttpResponseMessage(HttpStatusCode.OK);
                    };
                    ClaudeCredentialRenewalService slow = Service(hanging);
                    slow.TimeoutSeconds = 1;
                    AssertEqual(ClaudeCredentialRenewalOutcomeEnum.Failed, (await slow.RenewIfDueAsync(Account(home))).Outcome);

                    StubHandler incomplete = new StubHandler();
                    incomplete.Respond = (_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{\"access_token\":\"fake-access-new\"}"));
                    AssertEqual(ClaudeCredentialRenewalOutcomeEnum.Failed, (await Service(incomplete).RenewIfDueAsync(Account(home))).Outcome,
                        "an answer without an expiry is not saved");

                    AssertEqual(before, File.ReadAllText(CredentialPath(home)));
                }
                finally
                {
                    Directory.Delete(home, true);
                }
            });

            await RunTest("An expired refresh token or a missing login is rejected without a request", async () =>
            {
                string home = TempHome();
                try
                {
                    StubHandler handler = new StubHandler();
                    AssertEqual(ClaudeCredentialRenewalOutcomeEnum.Rejected, (await Service(handler).RenewIfDueAsync(Account(home))).Outcome, "no login file");

                    WriteLogin(home, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(-1));
                    ClaudeCredentialRenewalReport expired = await Service(handler).RenewIfDueAsync(Account(home));
                    AssertEqual(ClaudeCredentialRenewalOutcomeEnum.Rejected, expired.Outcome);
                    AssertEqual((DateTime?)_Now.AddMinutes(-1).UtcDateTime, expired.RefreshTokenExpiresUtc);

                    File.WriteAllText(CredentialPath(home), "{\"claudeAiOauth\":{\"accessToken\":\"fake-access-old\"}}");
                    AssertEqual(ClaudeCredentialRenewalOutcomeEnum.Rejected, (await Service(handler).RenewIfDueAsync(Account(home))).Outcome, "no refresh token");

                    File.WriteAllText(CredentialPath(home), "not json");
                    AssertEqual(ClaudeCredentialRenewalOutcomeEnum.Failed, (await Service(handler).RenewIfDueAsync(Account(home))).Outcome, "an unreadable login");

                    AssertEqual(0, handler.Methods.Count);
                    AssertEqual(ClaudeCredentialRenewalOutcomeEnum.Rejected,
                        (await Service(handler).RenewIfDueAsync(Account(Path.Combine(home, "missing")))).Outcome, "a missing home");
                }
                finally
                {
                    Directory.Delete(home, true);
                }
            });

            if (OperatingSystem.IsWindows())
            {
                SkipTest("A linked login file is never followed or replaced", "creating a symbolic link needs extra rights on Windows");
            }
            else await RunTest("A linked login file is never followed or replaced", async () =>
            {
                string home = TempHome();
                string elsewhere = TempHome();
                try
                {
                    WriteLogin(elsewhere, TimeSpan.FromMinutes(5));
                    string target = CredentialPath(elsewhere);
                    string before = File.ReadAllText(target);
                    File.CreateSymbolicLink(CredentialPath(home), target);

                    StubHandler handler = new StubHandler();
                    ClaudeCredentialRenewalReport report = await Service(handler).RenewIfDueAsync(Account(home));
                    AssertEqual(ClaudeCredentialRenewalOutcomeEnum.CredentialLink, report.Outcome);
                    AssertEqual(0, handler.Methods.Count);

                    AssertThrows<IOException>(() => ClaudeCredentialRenewalService.WriteCredentialFileAtomically(CredentialPath(home), "{}"));
                    AssertEqual(before, File.ReadAllText(target), "the link target is unchanged");
                    AssertTrue(new FileInfo(CredentialPath(home)).LinkTarget != null, "the link itself is not replaced");
                }
                finally
                {
                    Directory.Delete(home, true);
                    Directory.Delete(elsewhere, true);
                }
            });

            await RunTest("WrapCollector renews only opted-in Claude collector accounts and always collects", async () =>
            {
                string home = TempHome();
                try
                {
                    WriteLogin(home, TimeSpan.FromMinutes(5));
                    StubHandler handler = new StubHandler();
                    handler.Respond = (_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{\"access_token\":\"fake-access-new\",\"expires_in\":3600}"));
                    List<string> collected = new List<string>();
                    Func<UsageAccountSettings, CancellationToken, Task<ProviderUsageSnapshot>> wrapped = Service(handler).WrapCollector((account, _) =>
                    {
                        collected.Add(account.Id);
                        return Task.FromResult(new ProviderUsageSnapshot());
                    });

                    UsageAccountSettings manual = Account(home);
                    manual.Collector = "Manual";
                    await wrapped(manual, CancellationToken.None);
                    await wrapped(Account(home, false), CancellationToken.None);
                    AssertEqual(0, handler.Methods.Count, "no renewal for a manual collector or a disabled account");

                    await wrapped(Account(home), CancellationToken.None);
                    AssertEqual(1, handler.Methods.Count, "an opted-in Claude account renews before collection");
                    AssertEqual(3, collected.Count, "the inner collector runs every time");
                    AssertEqual("fake-access-new", ReadSaved(home).ClaudeAiOauth!.AccessToken);
                }
                finally
                {
                    Directory.Delete(home, true);
                }
            });

            await RunTest("AcquireSharedForLaunch holds a shared lease only for ClaudeCode with CLAUDE_CONFIG_DIR", async () =>
            {
                string home = TempHome();
                try
                {
                    CaptainLaunchIsolationPlan plan = new CaptainLaunchIsolationPlan();
                    plan.EnvironmentOverrides[CaptainAccountLaunch.ClaudeConfigDirVariable] = home;

                    AssertNull(ClaudeHomeLeases.AcquireSharedForLaunch(AgentRuntimeEnum.ClaudeCode, null), "null isolation plan takes no lease");
                    AssertNull(ClaudeHomeLeases.AcquireSharedForLaunch(AgentRuntimeEnum.Codex, plan), "non-Claude runtime takes no Claude home lease");

                    CaptainLaunchIsolationPlan blankPlan = new CaptainLaunchIsolationPlan();
                    blankPlan.EnvironmentOverrides[CaptainAccountLaunch.ClaudeConfigDirVariable] = "   ";
                    AssertNull(ClaudeHomeLeases.AcquireSharedForLaunch(AgentRuntimeEnum.ClaudeCode, blankPlan), "blank CLAUDE_CONFIG_DIR takes no lease");

                    IDisposable? shared = ClaudeHomeLeases.AcquireSharedForLaunch(AgentRuntimeEnum.ClaudeCode, plan);
                    AssertNotNull(shared, "ClaudeCode launch with CLAUDE_CONFIG_DIR takes a shared lease");
                    try
                    {
                        AssertTrue(ClaudeHomeLeases.Shared.IsHeld(home), "home is marked held while shared lease is active");
                        AssertFalse(ClaudeHomeLeases.Shared.TryAcquireExclusive(home, out IDisposable? blocked), "exclusive lease is refused while shared lease is active");
                        blocked?.Dispose();
                    }
                    finally
                    {
                        shared!.Dispose();
                    }

                    AssertFalse(ClaudeHomeLeases.Shared.IsHeld(home), "home is released once shared lease is disposed");
                    AssertTrue(ClaudeHomeLeases.Shared.TryAcquireExclusive(home, out IDisposable? probe), "exclusive lease succeeds after shared lease is disposed");
                    probe?.Dispose();
                }
                finally
                {
                    try { Directory.Delete(home, true); } catch { }
                }

                await Task.CompletedTask.ConfigureAwait(false);
            });
        }
    }
}
