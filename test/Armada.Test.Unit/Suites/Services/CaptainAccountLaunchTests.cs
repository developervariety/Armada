namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Runtimes;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using SyslogLogging;

    /// <summary>
    /// Behavioural coverage of per-account captain logins: the environment each runtime process actually launches
    /// with, validation of account bindings, login readiness, and per-account usage collection.
    /// </summary>
    public sealed class CaptainAccountLaunchTests : TestSuite
    {
        /// <inheritdoc />
        public override string Name => "Captain Account Launch";

        private const string _OutputVariable = "ARMADA_ACCOUNT_ENV_OUT";

        private static LoggingModule Logging()
        {
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            return logging;
        }

        private static string TempDirectory(string label)
        {
            string path = Path.Combine(Path.GetTempPath(), "armada_account_" + label + "_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        private static string WriteScript(string directory, string name, string body)
        {
            string path = Path.Combine(directory, name);
            File.WriteAllText(path, "#!/bin/sh\n" + body);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }

        private static string LoggedInHome(AgentRuntimeEnum runtime)
        {
            string home = TempDirectory("home");
            if (runtime == AgentRuntimeEnum.ClaudeCode) File.WriteAllText(Path.Combine(home, ".credentials.json"), "{}");
            if (runtime == AgentRuntimeEnum.Codex) File.WriteAllText(Path.Combine(home, "auth.json"), "{}");
            if (runtime == AgentRuntimeEnum.OpenCode)
            {
                Directory.CreateDirectory(Path.Combine(home, "opencode"));
                File.WriteAllText(Path.Combine(home, "opencode", "auth.json"), "{}");
            }
            return home;
        }

        /// <summary>Launch a real runtime process through StartAsync and return the environment it received.</summary>
        private static async Task<Dictionary<string, string>> LaunchAndCaptureAsync(BaseAgentRuntime runtime, Captain captain, CaptainLaunchIsolationPlan? plan, string scratch)
        {
            string output = Path.Combine(scratch, "env.txt");
            string workingDirectory = Path.Combine(scratch, "dock");
            Directory.CreateDirectory(workingDirectory);
            int pid = await runtime.StartAsync(workingDirectory, "account launch probe",
                environment: new Dictionary<string, string> { [_OutputVariable] = output },
                model: captain.Model, captain: captain, isolationPlan: plan).ConfigureAwait(false);
            if (pid <= 0) throw new Exception("Runtime did not start");
            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
            while (!File.Exists(output) && DateTime.UtcNow < deadline) await Task.Delay(50).ConfigureAwait(false);
            if (!File.Exists(output)) throw new Exception("Launched runtime wrote no environment");
            Dictionary<string, string> environment = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string line in await File.ReadAllLinesAsync(output).ConfigureAwait(false))
            {
                int eq = line.IndexOf('=');
                if (eq > 0) environment[line.Substring(0, eq)] = line.Substring(eq + 1);
            }
            return environment;
        }

        private static string EnvironmentProbeBody()
        {
            // Write atomically so the reader never sees a partial file.
            return "env > \"$" + _OutputVariable + ".tmp\" && mv \"$" + _OutputVariable + ".tmp\" \"$" + _OutputVariable + "\"\n";
        }

        private static BaseAgentRuntime CreateRuntime(AgentRuntimeEnum runtime, string probe, ModelProvidersSettings? providers = null)
        {
            switch (runtime)
            {
                case AgentRuntimeEnum.ClaudeCode: return new ClaudeCodeRuntime(Logging()) { ExecutablePath = probe };
                case AgentRuntimeEnum.Codex: return new CodexRuntime(Logging(), providers) { ExecutablePath = probe };
                case AgentRuntimeEnum.Cursor: return new CursorRuntime(Logging()) { ExecutablePath = probe };
                case AgentRuntimeEnum.OpenCode: return new OpenCodeRuntime(Logging());
                default: throw new ArgumentOutOfRangeException(nameof(runtime));
            }
        }

        private async Task<Dictionary<string, string>> LaunchRuntimeAsync(AgentRuntimeEnum runtimeType, UsageAccountSettings? account, string scratch, Dictionary<string, string?>? serverEnvironment = null)
        {
            string probe = WriteScript(scratch, "probe", EnvironmentProbeBody());
            string? previousOpenCode = Environment.GetEnvironmentVariable("ARMADA_TEST_OPENCODE");
            string? previousCursor = Environment.GetEnvironmentVariable("ARMADA_TEST_CURSOR_AGENT");
            try
            {
                if (runtimeType == AgentRuntimeEnum.OpenCode) Environment.SetEnvironmentVariable("ARMADA_TEST_OPENCODE", probe);
                if (runtimeType == AgentRuntimeEnum.Cursor) Environment.SetEnvironmentVariable("ARMADA_TEST_CURSOR_AGENT", null);
                BaseAgentRuntime runtime = CreateRuntime(runtimeType, probe);
                Captain captain = new Captain("account-probe-" + runtimeType, runtimeType) { Model = "account-probe-model" };
                CaptainLaunchIsolationPlan plan = CaptainLaunchIsolationPlanner.ApplyAccount(new CaptainLaunchIsolationPlan(), captain, account,
                    name => serverEnvironment != null && serverEnvironment.TryGetValue(name, out string? value) ? value : null);
                return await LaunchAndCaptureAsync(runtime, captain, plan.IsEmpty ? null : plan, scratch).ConfigureAwait(false);
            }
            finally
            {
                Environment.SetEnvironmentVariable("ARMADA_TEST_OPENCODE", previousOpenCode);
                Environment.SetEnvironmentVariable("ARMADA_TEST_CURSOR_AGENT", previousCursor);
            }
        }

        private void AssertInheritedUnchanged(Dictionary<string, string> launched, string variable)
        {
            string? inherited = Environment.GetEnvironmentVariable(variable);
            if (inherited == null) AssertFalse(launched.ContainsKey(variable), variable + " must not be introduced for a captain without an account login");
            else AssertEqual(inherited, launched[variable], variable + " must stay as the Admiral inherited it");
        }

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            Dictionary<AgentRuntimeEnum, string> switches = new Dictionary<AgentRuntimeEnum, string>
            {
                [AgentRuntimeEnum.ClaudeCode] = "CLAUDE_CONFIG_DIR",
                [AgentRuntimeEnum.Codex] = "CODEX_HOME",
                [AgentRuntimeEnum.OpenCode] = "XDG_DATA_HOME"
            };

            await RunTest("POSIX shell skip applies only on Windows", () =>
            {
                AssertNull(PosixShellSkipReason(false), "a POSIX host must run the launch probes, never skip them");
                AssertNotNull(PosixShellSkipReason(true), "a Windows host must record a named skip");
                AssertEqual(OperatingSystem.IsWindows(), PosixShellSkipReason(OperatingSystem.IsWindows()) != null, "the skip follows the current host");
            });

            string? posixSkip = PosixShellSkipReason(OperatingSystem.IsWindows());
            if (posixSkip != null)
            {
                // The launch probes are POSIX shell scripts. Record a named, counted skip rather than a failure.
                SkipTest("launch_environment_tests_require_posix_shell", posixSkip);
            }
            else
            {
                foreach (KeyValuePair<AgentRuntimeEnum, string> pair in switches)
                {
                    AgentRuntimeEnum runtimeType = pair.Key;
                    string variable = pair.Value;
                    await RunTest(runtimeType + " captain on an account launches with " + variable + " set to the account home", async () =>
                    {
                        string scratch = TempDirectory("launch");
                        string home = LoggedInHome(runtimeType);
                        try
                        {
                            UsageAccountSettings account = new UsageAccountSettings { Id = "second", Runtime = runtimeType, HomeDirectory = home };
                            Dictionary<string, string> launched = await LaunchRuntimeAsync(runtimeType, account, scratch).ConfigureAwait(false);
                            AssertEqual(home, launched[variable]);
                            AssertTrue(launched.ContainsKey("HOME"), "the account switch must not remove HOME");
                            AssertFalse(String.Equals(home, launched["HOME"], StringComparison.Ordinal), "the account switch must not replace HOME");
                        }
                        finally { Directory.Delete(scratch, true); Directory.Delete(home, true); }
                    });

                    await RunTest(runtimeType + " captain with no account, or an account with no home, launches exactly as before", async () =>
                    {
                        string scratch = TempDirectory("launch");
                        try
                        {
                            Dictionary<string, string> none = await LaunchRuntimeAsync(runtimeType, null, scratch).ConfigureAwait(false);
                            AssertInheritedUnchanged(none, variable);
                            File.Delete(Path.Combine(scratch, "env.txt"));
                            UsageAccountSettings usageOnly = new UsageAccountSettings { Id = "usage-only", Runtime = runtimeType };
                            Dictionary<string, string> homeless = await LaunchRuntimeAsync(runtimeType, usageOnly, scratch).ConfigureAwait(false);
                            AssertInheritedUnchanged(homeless, variable);
                            AssertEqual(none["HOME"], homeless["HOME"]);
                        }
                        finally { Directory.Delete(scratch, true); }
                    });
                }

                await RunTest("Cursor captain on an account launches with CURSOR_API_KEY read from the named variable and keeps HOME", async () =>
                {
                    string scratch = TempDirectory("launch");
                    try
                    {
                        UsageAccountSettings account = new UsageAccountSettings { Id = "cursor-second", Runtime = AgentRuntimeEnum.Cursor, LaunchCredentialEnv = "CURSOR_SECOND_ACCOUNT_KEY" };
                        Dictionary<string, string> launched = await LaunchRuntimeAsync(AgentRuntimeEnum.Cursor, account, scratch,
                            new Dictionary<string, string?> { ["CURSOR_SECOND_ACCOUNT_KEY"] = "cursor-key-not-a-real-credential" }).ConfigureAwait(false);
                        AssertEqual("cursor-key-not-a-real-credential", launched["CURSOR_API_KEY"]);
                        AssertEqual(Environment.GetEnvironmentVariable("HOME"), launched["HOME"], "Cursor keeps the Admiral HOME so git, gh and ssh configuration stay visible");
                        AssertFalse(System.Text.Json.JsonSerializer.Serialize(account).Contains("cursor-key-not-a-real-credential"), "settings hold only the variable name");
                    }
                    finally { Directory.Delete(scratch, true); }
                });

                await RunTest("Cursor captain on an account launches with CURSOR_API_KEY read from its key file and keeps HOME", async () =>
                {
                    string scratch = TempDirectory("launch");
                    try
                    {
                        string keyFile = Path.Combine(scratch, "accounts", "cursor-file", AccountLoginPaths.CursorKeyFileName);
                        Directory.CreateDirectory(Path.GetDirectoryName(keyFile)!);
                        File.WriteAllText(keyFile, "cursor-file-key-not-a-real-credential\n");
                        UsageAccountSettings account = new UsageAccountSettings { Id = "cursor-file", Runtime = AgentRuntimeEnum.Cursor, LaunchCredentialFile = keyFile };
                        Dictionary<string, string> launched = await LaunchRuntimeAsync(AgentRuntimeEnum.Cursor, account, scratch).ConfigureAwait(false);
                        AssertEqual("cursor-file-key-not-a-real-credential", launched["CURSOR_API_KEY"]);
                        AssertEqual(Environment.GetEnvironmentVariable("HOME"), launched["HOME"], "Cursor keeps the Admiral HOME");
                        AssertFalse(System.Text.Json.JsonSerializer.Serialize(account).Contains("cursor-file-key-not-a-real-credential"), "settings hold only the file path");
                    }
                    finally { Directory.Delete(scratch, true); }
                });

                await RunTest("Cursor captain with no account launches exactly as before", async () =>
                {
                    string scratch = TempDirectory("launch");
                    try
                    {
                        Dictionary<string, string> launched = await LaunchRuntimeAsync(AgentRuntimeEnum.Cursor, null, scratch).ConfigureAwait(false);
                        AssertInheritedUnchanged(launched, "CURSOR_API_KEY");
                    }
                    finally { Directory.Delete(scratch, true); }
                });

                await RunTest("Codex provider profile for an account captain is written into the account CODEX_HOME", async () =>
                {
                    string scratch = TempDirectory("launch");
                    string home = LoggedInHome(AgentRuntimeEnum.Codex);
                    try
                    {
                        ModelProvidersSettings registry = new ModelProvidersSettings();
                        registry.Providers["account-provider"] = new ModelProviderSettings { Name = "account-provider", BaseUrl = "https://account-provider.example", ApiKeyEnv = "ACCOUNT_PROVIDER_TEST_KEY" };
                        Environment.SetEnvironmentVariable("ACCOUNT_PROVIDER_TEST_KEY", "provider-key-not-a-real-credential");
                        string probe = WriteScript(scratch, "probe", EnvironmentProbeBody());
                        BaseAgentRuntime runtime = CreateRuntime(AgentRuntimeEnum.Codex, probe, registry);
                        Captain captain = new Captain("codex-provider-account", AgentRuntimeEnum.Codex) { Model = "account-provider/model-x" };
                        UsageAccountSettings account = new UsageAccountSettings { Id = "codex-second", Runtime = AgentRuntimeEnum.Codex, HomeDirectory = home };
                        CaptainLaunchIsolationPlan plan = CaptainLaunchIsolationPlanner.ApplyAccount(new CaptainLaunchIsolationPlan(), captain, account);
                        Dictionary<string, string> launched = await LaunchAndCaptureAsync(runtime, captain, plan, scratch).ConfigureAwait(false);
                        AssertEqual(home, launched["CODEX_HOME"]);
                        AssertTrue(File.Exists(Path.Combine(home, "account-provider.config.toml")), "the provider profile must be in the account home, where Codex reads it");
                    }
                    finally
                    {
                        Environment.SetEnvironmentVariable("ACCOUNT_PROVIDER_TEST_KEY", null);
                        Directory.Delete(scratch, true);
                        Directory.Delete(home, true);
                    }
                });

                await RunTest("Two Codex accounts are measured through their own CODEX_HOME and report separate windows", async () =>
                {
                    string scratch = TempDirectory("codex-usage");
                    string first = TempDirectory("codex-first");
                    string second = TempDirectory("codex-second");
                    try
                    {
                        long reset = DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds();
                        File.WriteAllText(Path.Combine(first, "reply.json"), "{\"id\":2,\"result\":{\"rateLimits\":{\"limitId\":\"codex\",\"primary\":{\"usedPercent\":30,\"resetsAt\":" + reset + "}}}}");
                        File.WriteAllText(Path.Combine(second, "reply.json"), "{\"id\":2,\"result\":{\"rateLimits\":{\"limitId\":\"codex\",\"primary\":{\"usedPercent\":80,\"resetsAt\":" + reset + "}}}}");
                        string fake = WriteScript(scratch, "codex", "read line\necho '{\"id\":1,\"result\":{}}'\nread line\nread line\ncat \"$CODEX_HOME/reply.json\"\necho\n");
                        UsageAccountSettings firstAccount = new UsageAccountSettings { Id = "codex-a", Collector = "Codex", Runtime = AgentRuntimeEnum.Codex, HomeDirectory = first };
                        UsageAccountSettings secondAccount = new UsageAccountSettings { Id = "codex-b", Collector = "Codex", Runtime = AgentRuntimeEnum.Codex, HomeDirectory = second };
                        ProviderUsageSnapshot a = await CodexUsageCollector.CollectAsync(firstAccount, fake, default).ConfigureAwait(false);
                        ProviderUsageSnapshot b = await CodexUsageCollector.CollectAsync(secondAccount, fake, default).ConfigureAwait(false);
                        AssertEqual(70d, a.Windows.Single().RemainingPercent!.Value);
                        AssertEqual(20d, b.Windows.Single().RemainingPercent!.Value);
                    }
                    finally { Directory.Delete(scratch, true); Directory.Delete(first, true); Directory.Delete(second, true); }
                });

                await RunTest("A Codex usage read refused with 401 names the login expired and refuses the account until a good read", async () =>
                {
                    string scratch = TempDirectory("codex-revoked");
                    string home = LoggedInHome(AgentRuntimeEnum.Codex);
                    try
                    {
                        long reset = DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds();
                        string good = "{\"id\":2,\"result\":{\"ordinaryUsageAllowed\":true,\"rateLimits\":{\"limitId\":\"codex\",\"primary\":{\"usedPercent\":30,\"resetsAt\":" + reset + "}}}}";
                        string revoked = "{\"id\":2,\"error\":{\"code\":-32603,\"message\":\"failed to fetch rate limits: unexpected status 401 Unauthorized: token_expired: Your refresh token was revoked. Please sign in again.\"}}";
                        string otherError = "{\"id\":2,\"error\":{\"code\":-32603,\"message\":\"internal error\"}}";
                        string fake = WriteScript(scratch, "codex", "read line\necho '{\"id\":1,\"result\":{}}'\nread line\nread line\ncat \"$CODEX_HOME/reply.json\"\necho\n");
                        // The runtime's login status command reads only the stored login file, so it still reports logged in.
                        string loggedIn = WriteScript(scratch, "codex-status", "echo 'Logged in using ChatGPT'\nexit 0\n");
                        UsageAccountSettings account = new UsageAccountSettings { Id = "codex-test", Collector = "Codex", Runtime = AgentRuntimeEnum.Codex, HomeDirectory = home, CaptainIds = new List<string> { "codex-captain" } };
                        UsageRoutingSettings policy = new UsageRoutingSettings
                        {
                            Enabled = true, Accounts = new List<UsageAccountSettings> { account },
                            PersonaRoutes = new Dictionary<string, List<UsageRouteSettings>> { ["Worker"] = new List<UsageRouteSettings> { new UsageRouteSettings { AccountId = account.Id } } }
                        };
                        UsageRoutingService service = new UsageRoutingService
                        {
                            LoginProbeExecutable = _ => loggedIn,
                            ProviderCollector = (a, t) => CodexUsageCollector.CollectAsync(a, fake, t)
                        };
                        Captain captain = new Captain("codex-captain") { Id = "codex-captain" };
                        string replyPath = Path.Combine(home, "reply.json");

                        File.WriteAllText(replyPath, good);
                        UsageAccountRefreshResult? measured = await service.RefreshAccountAsync(policy, account.Id).ConfigureAwait(false);
                        AssertEqual("Normal", measured!.Status.State, "a good read measures the account");
                        AssertEqual(1, measured.Status.Windows.Count);

                        File.WriteAllText(replyPath, revoked);
                        UsageAccountRefreshResult? rejected = await service.RefreshAccountAsync(policy, account.Id).ConfigureAwait(false);
                        AssertEqual(AccountLoginProbe.ReasonLoginExpired, rejected!.Reason, "the refused read names the login, not a generic provider error");
                        ProviderUsageStatus status = service.GetStatus(account, null, DateTime.UtcNow);
                        AssertEqual("Exhausted", status.State);
                        AssertEqual(AccountLoginProbe.ReasonLoginExpired, status.Reason, "the status says the account needs sign-in");
                        AssertEqual(AccountLoginProbe.ReasonLoginExpired, status.CollectionError);
                        AssertEqual(UsageRoutingService.HoldKindAuth, status.HoldKind);
                        AssertNull(status.ExhaustedUntilUtc, "a login hold has no expiry");
                        AssertEqual(0, status.Windows.Count, "windows measured before the rejection are dropped from the status");
                        AssertEqual(UsageRoutingService.OutcomeRemoved, service.ClassifyCaptain(policy, new Mission { Persona = "Worker" }, captain, Array.Empty<string>(), DateTime.UtcNow).Outcome, "the account is not routed");
                        AssertEqual(AccountLoginProbe.ReasonLoginExpired, service.GetLoginProblem(account, DateTime.UtcNow), "the launch check refuses the account although its status command reports logged in");

                        File.WriteAllText(replyPath, good);
                        UsageAccountRefreshResult? recovered = await service.RefreshAccountAsync(policy, account.Id).ConfigureAwait(false);
                        AssertTrue(recovered!.Collected, "the next read succeeds");
                        AssertEqual("Normal", recovered.Status.State, "a successful read clears the login refusal");
                        AssertNull(recovered.Status.HoldKind);
                        AssertNull(service.GetLoginProblem(account, DateTime.UtcNow));
                        AssertEqual(UsageRoutingService.OutcomeKept, service.ClassifyCaptain(policy, new Mission { Persona = "Worker" }, captain, Array.Empty<string>(), DateTime.UtcNow).Outcome);

                        File.WriteAllText(replyPath, otherError);
                        UsageAccountRefreshResult? other = await service.RefreshAccountAsync(policy, account.Id).ConfigureAwait(false);
                        AssertEqual("usage_collector_provider_error", other!.Reason, "an error that is not a login rejection stays a provider error");
                        AssertNull(service.GetLoginProblem(account, DateTime.UtcNow), "and does not refuse the login");
                    }
                    finally { Directory.Delete(scratch, true); Directory.Delete(home, true); }
                });
            }

            string? probeSkip = PosixShellSkipReason(OperatingSystem.IsWindows());
            if (probeSkip != null)
            {
                SkipTest("login_probe_tests_require_posix_shell", probeSkip);
            }
            else
            {
                await RunTest("Claude login probe runs auth status in the account home: logged in, logged out, hang and missing CLI", async () =>
                {
                    string scratch = TempDirectory("probe-claude");
                    string home = LoggedInHome(AgentRuntimeEnum.ClaudeCode);
                    try
                    {
                        UsageAccountSettings account = new UsageAccountSettings { Id = "claude-probe", Runtime = AgentRuntimeEnum.ClaudeCode, HomeDirectory = home };
                        string loggedIn = WriteScript(scratch, "claude-in", "echo \"$CLAUDE_CONFIG_DIR $*\" > \"$CLAUDE_CONFIG_DIR/probe-args\"\necho '{\"loggedIn\":true,\"authMethod\":\"claude.ai\"}'\nexit 0\n");
                        string loggedOut = WriteScript(scratch, "claude-out", "echo '{\"loggedIn\":false,\"authMethod\":\"none\",\"token\":\"probe-secret-token\"}'\nexit 1\n");
                        string hang = WriteScript(scratch, "claude-hang", "sleep 30\n");
                        AssertNull(await AccountLoginProbe.RunAsync(account, loggedIn, TimeSpan.FromSeconds(10)).ConfigureAwait(false), "logged in");
                        AssertEqual(home + " auth status --json", File.ReadAllText(Path.Combine(home, "probe-args")).Trim(), "the probe runs auth status --json with CLAUDE_CONFIG_DIR set to the account home");
                        string? outReason = await AccountLoginProbe.RunAsync(account, loggedOut, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                        AssertEqual(AccountLoginProbe.ReasonLoginExpired, outReason);
                        AssertFalse(outReason!.Contains("probe-secret-token"), "command output never reaches the result");
                        Stopwatch watch = Stopwatch.StartNew();
                        AssertEqual(AccountLoginProbe.ReasonProbeTimeout, await AccountLoginProbe.RunAsync(account, hang, TimeSpan.FromSeconds(1)).ConfigureAwait(false));
                        AssertTrue(watch.Elapsed < TimeSpan.FromSeconds(10), "a hanging CLI is bounded by the timeout, took " + watch.Elapsed);
                        AssertEqual(AccountLoginProbe.ReasonProbeUnavailable, await AccountLoginProbe.RunAsync(account, Path.Combine(scratch, "absent-claude"), TimeSpan.FromSeconds(10)).ConfigureAwait(false));
                    }
                    finally { Directory.Delete(scratch, true); Directory.Delete(home, true); }
                });

                await RunTest("Codex login probe runs login status in the account CODEX_HOME: logged in, logged out, hang and missing CLI", async () =>
                {
                    string scratch = TempDirectory("probe-codex");
                    string home = LoggedInHome(AgentRuntimeEnum.Codex);
                    try
                    {
                        UsageAccountSettings account = new UsageAccountSettings { Id = "codex-probe", Runtime = AgentRuntimeEnum.Codex, HomeDirectory = home };
                        string loggedIn = WriteScript(scratch, "codex-in", "echo \"$CODEX_HOME $*\" > \"$CODEX_HOME/probe-args\"\necho 'Logged in using ChatGPT'\nexit 0\n");
                        string loggedOut = WriteScript(scratch, "codex-out", "echo 'Not logged in' >&2\nexit 1\n");
                        string broken = WriteScript(scratch, "codex-broken", "echo 'unexpected failure'\nexit 2\n");
                        string hang = WriteScript(scratch, "codex-hang", "sleep 30\n");
                        AssertNull(await AccountLoginProbe.RunAsync(account, loggedIn, TimeSpan.FromSeconds(10)).ConfigureAwait(false), "logged in");
                        AssertEqual(home + " login status", File.ReadAllText(Path.Combine(home, "probe-args")).Trim());
                        AssertEqual(AccountLoginProbe.ReasonLoginExpired, await AccountLoginProbe.RunAsync(account, loggedOut, TimeSpan.FromSeconds(10)).ConfigureAwait(false));
                        AssertEqual(AccountLoginProbe.ReasonProbeFailed, await AccountLoginProbe.RunAsync(account, broken, TimeSpan.FromSeconds(10)).ConfigureAwait(false));
                        AssertEqual(AccountLoginProbe.ReasonProbeTimeout, await AccountLoginProbe.RunAsync(account, hang, TimeSpan.FromSeconds(1)).ConfigureAwait(false));
                        AssertEqual(AccountLoginProbe.ReasonProbeUnavailable, await AccountLoginProbe.RunAsync(account, Path.Combine(scratch, "absent-codex"), TimeSpan.FromSeconds(10)).ConfigureAwait(false));
                    }
                    finally { Directory.Delete(scratch, true); Directory.Delete(home, true); }
                });

                await RunTest("A credential file that is a symbolic link is never read: Cursor key file, usage collector and login probe", async () =>
                {
                    string scratch = TempDirectory("credential-link");
                    string home = TempDirectory("credential-link-home");
                    try
                    {
                        string realKey = Path.Combine(scratch, "real-key");
                        File.WriteAllText(realKey, "linked-key-not-a-real-credential\n");
                        string linkedKey = Path.Combine(scratch, "linked-key");
                        File.CreateSymbolicLink(linkedKey, realKey);
                        string dangling = Path.Combine(scratch, "dangling-key");
                        File.CreateSymbolicLink(dangling, Path.Combine(scratch, "absent-target"));

                        AssertTrue(CaptainAccountLaunch.IsLinkOrReparsePoint(new FileInfo(linkedKey)), "a symbolic link is a link");
                        AssertTrue(CaptainAccountLaunch.IsLinkOrReparsePoint(new FileInfo(dangling)), "a link whose target is missing is still a link");
                        AssertFalse(CaptainAccountLaunch.IsLinkOrReparsePoint(new FileInfo(realKey)), "a regular file is not a link");
                        AssertFalse(CaptainAccountLaunch.IsLinkOrReparsePoint(new FileInfo(Path.Combine(scratch, "missing"))), "a missing file is not a link");

                        UsageAccountSettings direct = new UsageAccountSettings { Id = "cursor-direct", Runtime = AgentRuntimeEnum.Cursor, LaunchCredentialFile = realKey };
                        AssertNull(CaptainAccountLaunch.CheckReadiness(direct), "the regular key file is read");
                        UsageAccountSettings linked = new UsageAccountSettings { Id = "cursor-linked", Runtime = AgentRuntimeEnum.Cursor, LaunchCredentialFile = linkedKey };
                        AssertEqual(CaptainAccountLaunch.ReasonCredentialUnavailable, CaptainAccountLaunch.CheckReadiness(linked), "a linked key file is refused, not read through");

                        UsageAccountSettings usage = new UsageAccountSettings { Id = "usage-linked", Collector = "OpenCodeGo", CredentialFilePath = linkedKey };
                        UsageCollectionException? refused = null;
                        try { await SubscriptionUsageCollector.CollectAsync(usage).ConfigureAwait(false); }
                        catch (UsageCollectionException ex) { refused = ex; }
                        AssertNotNull(refused, "a usage read through a linked credential file is refused");
                        AssertEqual(SubscriptionUsageCollector.CredentialLinkRefused, refused!.Code);
                        AssertFalse(refused.Message.Contains("linked-key-not-a-real-credential"), "the refusal never carries the credential");

                        UsageAccountSettings cursorCookie = new UsageAccountSettings { Id = "cursor-cookie-linked", Runtime = AgentRuntimeEnum.Cursor, Collector = "Cursor", CredentialFilePath = linkedKey };
                        UsageCollectionException? cookieRefused = null;
                        try { await SubscriptionUsageCollector.CollectAsync(cursorCookie).ConfigureAwait(false); }
                        catch (UsageCollectionException ex) { cookieRefused = ex; }
                        AssertNotNull(cookieRefused, "a Cursor usage read through a linked session cookie file is refused");
                        AssertEqual(SubscriptionUsageCollector.CredentialLinkRefused, cookieRefused!.Code);
                        AssertFalse(cookieRefused.Message.Contains("linked-key-not-a-real-credential"), "the cookie refusal never carries the credential");

                        UsageAccountSettings cursorKey = new UsageAccountSettings { Id = "cursor-key-linked", Runtime = AgentRuntimeEnum.Cursor, Collector = "Cursor", LaunchCredentialFile = dangling };
                        UsageCollectionException? keyRefused = null;
                        try { await SubscriptionUsageCollector.CollectAsync(cursorKey).ConfigureAwait(false); }
                        catch (UsageCollectionException ex) { keyRefused = ex; }
                        AssertNotNull(keyRefused, "a Cursor usage read through a linked API key file is refused");
                        AssertEqual(SubscriptionUsageCollector.CredentialLinkRefused, keyRefused!.Code, "a dangling link is refused as a link, not read as a missing file");

                        File.CreateSymbolicLink(Path.Combine(home, ".credentials.json"), realKey);
                        UsageAccountSettings claude = new UsageAccountSettings { Id = "claude-linked", Runtime = AgentRuntimeEnum.ClaudeCode, HomeDirectory = home };
                        string loggedIn = WriteScript(scratch, "claude-in", "touch \"$CLAUDE_CONFIG_DIR/probe-ran\"\necho '{\"loggedIn\":true}'\nexit 0\n");
                        AssertEqual(AccountLoginProbe.ReasonCredentialLink, await AccountLoginProbe.RunAsync(claude, loggedIn, TimeSpan.FromSeconds(10)).ConfigureAwait(false), "a linked login file is not probed");
                        AssertFalse(File.Exists(Path.Combine(home, "probe-ran")), "the runtime never ran against the linked login");
                        AssertNull(AccountLoginProbe.ReadSignInEnd(claude), "the sign-in end is not read through a link");
                    }
                    finally { Directory.Delete(scratch, true); Directory.Delete(home, true); }
                });

                await RunTest("Claude login probe reads refreshTokenExpiresAt read-only and always lets auth status decide, even past the sign-in end", async () =>
                {
                    string scratch = TempDirectory("sign-in-end");
                    string home = TempDirectory("sign-in-end-home");
                    try
                    {
                        string loginFile = Path.Combine(home, ".credentials.json");
                        UsageAccountSettings account = new UsageAccountSettings { Id = "claude-sign-in", Runtime = AgentRuntimeEnum.ClaudeCode, HomeDirectory = home };
                        string loggedIn = WriteScript(scratch, "claude-in", "touch \"$CLAUDE_CONFIG_DIR/probe-ran\"\necho '{\"loggedIn\":true}'\nexit 0\n");
                        string loggedOut = WriteScript(scratch, "claude-out", "touch \"$CLAUDE_CONFIG_DIR/probe-ran\"\necho '{\"loggedIn\":false}'\nexit 1\n");

                        DateTime future = new DateTime(2099, 1, 2, 3, 4, 5, DateTimeKind.Utc);
                        long futureMs = new DateTimeOffset(future).ToUnixTimeMilliseconds();
                        string futureText = "{\"claudeAiOauth\":{\"accessToken\":\"probe-access-placeholder\",\"expiresAt\":1,\"refreshTokenExpiresAt\":" + futureMs + "}}";
                        File.WriteAllText(loginFile, futureText);
                        DateTime writtenAt = File.GetLastWriteTimeUtc(loginFile);
                        AssertEqual(future, AccountLoginProbe.ReadSignInEnd(account)!.Value, "the end of the refresh chain is read, not the access token expiry");
                        AssertNull(await AccountLoginProbe.RunAsync(account, loggedIn, TimeSpan.FromSeconds(10)).ConfigureAwait(false), "a future sign-in end leaves the CLI to decide");
                        AssertTrue(File.Exists(Path.Combine(home, "probe-ran")), "the CLI ran");
                        AssertEqual(futureText, File.ReadAllText(loginFile), "the login file is only read");
                        AssertEqual(writtenAt, File.GetLastWriteTimeUtc(loginFile), "the login file is never rewritten");

                        // The file can trail the login the CLI holds (a renewed access token, or another credential store),
                        // so a past sign-in end never refuses an account the CLI reports as logged in.
                        File.Delete(Path.Combine(home, "probe-ran"));
                        long pastMs = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds();
                        string pastText = "{\"claudeAiOauth\":{\"expiresAt\":" + DateTimeOffset.UtcNow.AddHours(4).ToUnixTimeMilliseconds() + ",\"refreshTokenExpiresAt\":" + pastMs + "}}";
                        File.WriteAllText(loginFile, pastText);
                        AssertTrue(AccountLoginProbe.ReadSignInEnd(account)!.Value <= DateTime.UtcNow, "the recorded sign-in end is in the past");
                        AssertNull(await AccountLoginProbe.RunAsync(account, loggedIn, TimeSpan.FromSeconds(10)).ConfigureAwait(false), "a past sign-in end with a logged-in CLI stays ready");
                        AssertTrue(File.Exists(Path.Combine(home, "probe-ran")), "the CLI runs even past the recorded sign-in end");
                        AssertEqual(pastText, File.ReadAllText(loginFile), "the probe never rewrites the login file");

                        File.Delete(Path.Combine(home, "probe-ran"));
                        AssertEqual(AccountLoginProbe.ReasonLoginExpired, await AccountLoginProbe.RunAsync(account, loggedOut, TimeSpan.FromSeconds(10)).ConfigureAwait(false), "only the CLI reporting loggedIn false makes the login expired");
                        AssertTrue(File.Exists(Path.Combine(home, "probe-ran")), "the CLI decided the expired result");

                        File.WriteAllText(loginFile, "{\"claudeAiOauth\":{\"expiresAt\":1}}");
                        AssertNull(AccountLoginProbe.ReadSignInEnd(account), "a login without the field has no known sign-in end");
                        File.WriteAllText(loginFile, "not json");
                        AssertNull(AccountLoginProbe.ReadSignInEnd(account), "a file that is not a login document has no known sign-in end");
                        AssertNull(AccountLoginProbe.ReadSignInEnd(new UsageAccountSettings { Id = "codex", Runtime = AgentRuntimeEnum.Codex, HomeDirectory = home }), "only a Claude Code login records a sign-in end");
                    }
                    finally { Directory.Delete(scratch, true); Directory.Delete(home, true); }
                });

                await RunTest("A login file that is a symbolic link refuses readiness and launch for Claude Code, Codex and OpenCode", () =>
                {
                    string scratch = TempDirectory("login-link");
                    try
                    {
                        string realLogin = Path.Combine(scratch, "other-account-login.json");
                        File.WriteAllText(realLogin, "{}");
                        foreach (KeyValuePair<AgentRuntimeEnum, string> pair in switches)
                        {
                            AgentRuntimeEnum runtimeType = pair.Key;
                            string home = LoggedInHome(runtimeType);
                            try
                            {
                                UsageAccountSettings account = new UsageAccountSettings { Id = "linked-" + runtimeType, Runtime = runtimeType, HomeDirectory = home };
                                AssertNull(CaptainAccountLaunch.CheckReadiness(account), runtimeType + " regular login file is ready");

                                string login = CaptainAccountLaunch.LoginFilePath(account)!;
                                File.Delete(login);
                                File.CreateSymbolicLink(login, realLogin);
                                AssertEqual(AccountLoginProbe.ReasonCredentialLink, CaptainAccountLaunch.CheckReadiness(account), runtimeType + " linked login file is refused, not followed");

                                CaptainAccountLaunchException? launchRefused = null;
                                try { CaptainAccountLaunch.BuildEnvironment(runtimeType, account); }
                                catch (CaptainAccountLaunchException ex) { launchRefused = ex; }
                                AssertNotNull(launchRefused, runtimeType + " launch through a linked login file is refused");
                                AssertEqual(AccountLoginProbe.ReasonCredentialLink, launchRefused!.Code, runtimeType + " launch names the link reason");

                                File.Delete(login);
                                File.CreateSymbolicLink(login, Path.Combine(scratch, "absent-login"));
                                AssertEqual(AccountLoginProbe.ReasonCredentialLink, CaptainAccountLaunch.CheckReadiness(account), runtimeType + " dangling linked login file is refused as a link, not reported missing");
                            }
                            finally { Directory.Delete(home, true); }
                        }
                    }
                    finally { Directory.Delete(scratch, true); }
                });

                await RunTest("Routing status never waits for a hanging login probe and caches each result for the interval", async () =>
                {
                    string scratch = TempDirectory("probe-cache");
                    string home = LoggedInHome(AgentRuntimeEnum.Codex);
                    try
                    {
                        string counter = Path.Combine(scratch, "calls");
                        string hang = WriteScript(scratch, "codex-hang", "echo x >> \"" + counter + "\"\nsleep 30\n");
                        string loggedOut = WriteScript(scratch, "codex-out", "echo x >> \"" + counter + "\"\necho 'Not logged in'\nexit 1\n");
                        UsageAccountSettings account = new UsageAccountSettings { Id = "cached", Runtime = AgentRuntimeEnum.Codex, HomeDirectory = home, CaptainIds = new List<string> { "a" } };
                        UsageRoutingSettings policy = new UsageRoutingSettings { LoginProbeTimeoutSeconds = 1, LoginProbeIntervalMinutes = 10, Accounts = new List<UsageAccountSettings> { account } };
                        UsageRoutingService service = new UsageRoutingService();
                        await service.RefreshAsync(policy).ConfigureAwait(false);

                        service.LoginProbeExecutable = _ => hang;
                        Stopwatch watch = Stopwatch.StartNew();
                        ProviderUsageStatus pending = service.GetStatus(account, null, DateTime.UtcNow);
                        AssertTrue(watch.Elapsed < TimeSpan.FromMilliseconds(500), "status must not wait for the probe, took " + watch.Elapsed);
                        AssertFalse(pending.Reason == AccountLoginProbe.ReasonProbeTimeout, "the probe has not finished yet");
                        AssertEqual(AccountLoginProbe.ReasonProbeTimeout, await WaitForReasonAsync(service, account, AccountLoginProbe.ReasonProbeTimeout).ConfigureAwait(false));
                        ProviderUsageStatus timedOut = service.GetStatus(account, null, DateTime.UtcNow);
                        AssertEqual("Exhausted", timedOut.State);
                        AssertNotNull(timedOut.LoginCheckedUtc);

                        service.LoginProbeExecutable = _ => loggedOut;
                        int callsBefore = File.ReadAllLines(counter).Length;
                        service.GetStatus(account, null, DateTime.UtcNow);
                        await Task.Delay(500).ConfigureAwait(false);
                        AssertEqual(callsBefore, File.ReadAllLines(counter).Length, "a fresh result is reused within the interval");
                        // Expire the cache once; polling with the future clock would expire every
                        // newly completed probe again and leave a writer running during teardown.
                        service.GetStatus(account, null, DateTime.UtcNow.AddMinutes(11));
                        AssertEqual(AccountLoginProbe.ReasonLoginExpired, await WaitForReasonAsync(service, account, AccountLoginProbe.ReasonLoginExpired).ConfigureAwait(false), "after the interval the probe runs again");
                        AssertEqual(callsBefore + 1, File.ReadAllLines(counter).Length);
                        AssertFalse(System.Text.Json.JsonSerializer.Serialize(service.GetStatus(account, null, DateTime.UtcNow)).Contains("Not logged in"), "probe output never reaches status");
                    }
                    finally { Directory.Delete(scratch, true); Directory.Delete(home, true); }
                });

                await RunTest("An expired account login names account_login_expired in status and in the routing decision that blocks assignment", async () =>
                {
                    string scratch = TempDirectory("probe-expired");
                    string home = LoggedInHome(AgentRuntimeEnum.Codex);
                    try
                    {
                        string loggedOut = WriteScript(scratch, "codex-out", "echo 'Not logged in'\nexit 1\n");
                        UsageAccountSettings expired = new UsageAccountSettings { Id = "expired", Runtime = AgentRuntimeEnum.Codex, HomeDirectory = home, CaptainIds = new List<string> { "first" } };
                        UsageAccountSettings shared = new UsageAccountSettings { Id = "shared", CaptainIds = new List<string> { "second" } };
                        UsageRoutingSettings onlyExpired = new UsageRoutingSettings
                        {
                            Enabled = true, Accounts = new List<UsageAccountSettings> { expired, shared },
                            PersonaRoutes = new Dictionary<string, List<UsageRouteSettings>> { ["Worker"] = new List<UsageRouteSettings> { new UsageRouteSettings { AccountId = "expired" } } }
                        };
                        UsageRoutingService service = new UsageRoutingService { LoginProbeExecutable = _ => loggedOut };
                        List<Captain> captains = new List<Captain> { new Captain("first") { Id = "first" }, new Captain("second") { Id = "second" } };

                        // The login file is present, so only the runtime's own status command can see the expiry.
                        AssertNull(CaptainAccountLaunch.CheckReadiness(expired), "the file pre-filter passes");
                        AssertEqual(AccountLoginProbe.ReasonLoginExpired, await WaitForReasonAsync(service, expired, AccountLoginProbe.ReasonLoginExpired).ConfigureAwait(false));
                        ProviderUsageStatus status = service.GetStatus(expired, null, DateTime.UtcNow);
                        AssertEqual("Exhausted", status.State);
                        AssertEqual(AccountLoginProbe.ReasonLoginExpired, status.Reason);

                        UsageRoutingDecision blocked = SmartRoutingTestSelect.Select(service, onlyExpired, new Mission { Persona = "Worker" }, captains, Array.Empty<string>(), DateTime.UtcNow);
                        AssertEqual(0, blocked.Candidates.Count, "no captain on the expired account receives the mission");
                        AssertEqual(AccountLoginProbe.ReasonLoginExpired, blocked.Reason, "the waiting mission names the account login problem");

                        onlyExpired.PersonaRoutes["Worker"].Add(new UsageRouteSettings { AccountId = "shared" });
                        UsageRoutingDecision fallback = SmartRoutingTestSelect.Select(service, onlyExpired, new Mission { Persona = "Worker" }, captains, Array.Empty<string>(), DateTime.UtcNow);
                        AssertEqual("second", fallback.Candidates.Single().Id, "an approved fallback account still takes the mission");
                    }
                    finally { Directory.Delete(scratch, true); Directory.Delete(home, true); }
                });
            }

            await RunTest("OpenCode and Cursor accounts keep the file or variable check because their status commands cannot verify one account", () =>
            {
                AssertFalse(AccountLoginProbe.HasStatusCommand(AgentRuntimeEnum.OpenCode));
                AssertFalse(AccountLoginProbe.HasStatusCommand(AgentRuntimeEnum.Cursor));
                string home = LoggedInHome(AgentRuntimeEnum.OpenCode);
                try
                {
                    UsageRoutingService service = new UsageRoutingService { LoginProbeExecutable = _ => throw new InvalidOperationException("OpenCode must not be probed") };
                    UsageAccountSettings account = new UsageAccountSettings { Id = "opencode", Runtime = AgentRuntimeEnum.OpenCode, HomeDirectory = home };
                    AssertNull(service.GetLoginProblem(account, DateTime.UtcNow));
                    AssertNull(service.GetLoginCheckedUtc("opencode"));
                }
                finally { Directory.Delete(home, true); }
            });

            await RunTest("Login probe settings are validated", () =>
            {
                AssertThrows<ArgumentException>(() => UsageRoutingService.Validate(new UsageRoutingSettings { LoginProbeIntervalMinutes = 0 }));
                AssertThrows<ArgumentException>(() => UsageRoutingService.Validate(new UsageRoutingSettings { LoginProbeTimeoutSeconds = 61 }));
                UsageRoutingService.Validate(new UsageRoutingSettings());
            });

            await RunTest("Codex collector without a home keeps the server user's login", () =>
            {
                ProcessStartInfo info = CodexUsageCollector.BuildStartInfo(new UsageAccountSettings { Id = "shared", Collector = "Codex" }, "codex");
                string? inherited = Environment.GetEnvironmentVariable("CODEX_HOME");
                if (inherited == null) AssertFalse(info.Environment.ContainsKey("CODEX_HOME"));
                else AssertEqual(inherited, info.Environment["CODEX_HOME"]);
            });

            await RunTest("ApplyAccountFromSettings honours requireAccountLogin from the policy", () =>
            {
                UsageRoutingSettings settings = new UsageRoutingSettings { RequireAccountLogin = true };
                Captain captain = new Captain("chat", AgentRuntimeEnum.Codex) { Id = "chat" };
                AssertLaunchRefused(captain, null, CaptainAccountLaunch.ReasonAccountRequired, requireAccountLogin: true);
                try
                {
                    CaptainLaunchIsolationPlanner.ApplyAccountFromSettings(new CaptainLaunchIsolationPlan(), captain, settings);
                }
                catch (CaptainAccountLaunchException ex)
                {
                    AssertEqual(CaptainAccountLaunch.ReasonAccountRequired, ex.Code);
                    return;
                }
                throw new Exception("Expected ApplyAccountFromSettings to refuse without an account");
            });

            await RunTest("requireAccountLogin refuses a supported captain with no account and leaves other runtimes unchanged", () =>
            {
                Captain claude = new Captain("claude-shared", AgentRuntimeEnum.ClaudeCode);
                AssertLaunchRefused(claude, null, CaptainAccountLaunch.ReasonAccountRequired, requireAccountLogin: true);
                CaptainLaunchIsolationPlan allowed = CaptainLaunchIsolationPlanner.ApplyAccount(new CaptainLaunchIsolationPlan(), claude, null);
                AssertEqual(0, allowed.EnvironmentOverrides.Count);
                CaptainLaunchIsolationPlanner.ApplyAccount(new CaptainLaunchIsolationPlan(), new Captain("gemini", AgentRuntimeEnum.Gemini), null, requireAccountLogin: true);
                CaptainLaunchIsolationPlanner.ApplyAccount(new CaptainLaunchIsolationPlan(), new Captain("provider", AgentRuntimeEnum.ClaudeCode) { ApiKey = "k" }, null, requireAccountLogin: true);
            });

            await RunTest("requireAccountLogin preview lists unbound captains and missing logins", () =>
            {
                string home = TempDirectory("preview-req");
                try
                {
                    File.WriteAllText(Path.Combine(home, ".credentials.json"), "{}");
                    UsageRoutingSettings settings = new UsageRoutingSettings
                    {
                        RequireAccountLogin = true,
                        Accounts = new List<UsageAccountSettings>
                        {
                            new UsageAccountSettings { Id = "bound", Runtime = AgentRuntimeEnum.ClaudeCode, HomeDirectory = home, CaptainIds = new List<string> { "cpt_bound" } }
                        }
                    };
                    List<Captain> captains = new List<Captain>
                    {
                        new Captain("cpt_bound", AgentRuntimeEnum.ClaudeCode) { Id = "cpt_bound" },
                        new Captain("cpt_free", AgentRuntimeEnum.Codex) { Id = "cpt_free" },
                        new Captain("cpt_gemini", AgentRuntimeEnum.Gemini) { Id = "cpt_gemini" },
                        new Captain("cpt_key", AgentRuntimeEnum.ClaudeCode) { Id = "cpt_key", ApiKey = "k" }
                    };
                    List<(string CaptainId, string Reason, string? AccountId)> refusals = CaptainAccountLaunch.ListAccountLoginRefusals(settings, captains);
                    AssertEqual(1, refusals.Count);
                    AssertEqual("cpt_free", refusals[0].CaptainId);
                    AssertEqual(CaptainAccountLaunch.ReasonAccountRequired, refusals[0].Reason);
                    File.Delete(Path.Combine(home, ".credentials.json"));
                    refusals = CaptainAccountLaunch.ListAccountLoginRefusals(settings, captains);
                    AssertTrue(refusals.Any(item => item.CaptainId == "cpt_bound" && item.Reason == CaptainAccountLaunch.ReasonLoginMissing), "missing login is previewed");
                    AssertTrue(refusals.Any(item => item.CaptainId == "cpt_free" && item.Reason == CaptainAccountLaunch.ReasonAccountRequired), "unbound captain is previewed");
                    AssertFalse(refusals.Any(item => item.CaptainId == "cpt_gemini" || item.CaptainId == "cpt_key"), "unsupported and provider captains stay off the list");
                }
                finally { Directory.Delete(home, true); }
            });

            await RunTest("A missing login blocks launch with a named reason and never falls back to the shared login", () =>
            {
                string home = TempDirectory("empty-home");
                try
                {
                    Captain captain = new Captain("claude-account", AgentRuntimeEnum.ClaudeCode);
                    AssertLaunchRefused(captain, new UsageAccountSettings { Id = "no-login", Runtime = AgentRuntimeEnum.ClaudeCode, HomeDirectory = home }, CaptainAccountLaunch.ReasonLoginMissing);
                    AssertLaunchRefused(captain, new UsageAccountSettings { Id = "no-home", Runtime = AgentRuntimeEnum.ClaudeCode, HomeDirectory = Path.Combine(home, "absent") }, CaptainAccountLaunch.ReasonHomeMissing);
                    AssertLaunchRefused(new Captain("cursor-account", AgentRuntimeEnum.Cursor), new UsageAccountSettings { Id = "no-key", Runtime = AgentRuntimeEnum.Cursor, LaunchCredentialEnv = "ARMADA_ACCOUNT_KEY_NOT_SET_ANYWHERE" }, CaptainAccountLaunch.ReasonCredentialUnavailable);
                    AssertLaunchRefused(new Captain("cursor-account", AgentRuntimeEnum.Cursor), new UsageAccountSettings { Id = "no-key-file", Runtime = AgentRuntimeEnum.Cursor, LaunchCredentialFile = Path.Combine(home, "no-key-file", AccountLoginPaths.CursorKeyFileName) }, CaptainAccountLaunch.ReasonCredentialUnavailable);
                    AssertLaunchRefused(new Captain("codex-captain", AgentRuntimeEnum.Codex), new UsageAccountSettings { Id = "wrong-runtime", Runtime = AgentRuntimeEnum.ClaudeCode, HomeDirectory = home }, CaptainAccountLaunch.ReasonRuntimeMismatch);
                    Captain provider = new Captain("provider-captain", AgentRuntimeEnum.ClaudeCode) { ApiKey = "k", ApiBaseUrl = "https://provider.example" };
                    File.WriteAllText(Path.Combine(home, ".credentials.json"), "{}");
                    AssertLaunchRefused(provider, new UsageAccountSettings { Id = "provider", Runtime = AgentRuntimeEnum.ClaudeCode, HomeDirectory = home }, CaptainAccountLaunch.ReasonProviderCaptain);
                }
                finally { Directory.Delete(home, true); }
            });

            await RunTest("A logged-out account reads Exhausted with a named reason in status and blocks routing", () =>
            {
                string home = TempDirectory("logged-out");
                try
                {
                    UsageAccountSettings loggedOut = new UsageAccountSettings { Id = "logged-out", Runtime = AgentRuntimeEnum.Codex, HomeDirectory = home, CaptainIds = new List<string> { "first" } };
                    UsageAccountSettings shared = new UsageAccountSettings { Id = "shared", CaptainIds = new List<string> { "second" } };
                    UsageRoutingSettings policy = new UsageRoutingSettings
                    {
                        Enabled = true, Accounts = new List<UsageAccountSettings> { loggedOut, shared },
                        PersonaRoutes = new Dictionary<string, List<UsageRouteSettings>> { ["Worker"] = new List<UsageRouteSettings> { new UsageRouteSettings { AccountId = "logged-out" }, new UsageRouteSettings { AccountId = "shared" } } }
                    };
                    // Never start a real runtime CLI from a unit test; this case covers the file pre-filter only.
                    UsageRoutingService service = new UsageRoutingService { LoginProbeExecutable = _ => Path.Combine(home, "no-such-cli") };
                    ProviderUsageStatus status = service.GetStatus(loggedOut, null, DateTime.UtcNow);
                    AssertEqual("Exhausted", status.State);
                    AssertEqual(CaptainAccountLaunch.ReasonLoginMissing, status.Reason);
                    AssertEqual("Codex", status.Runtime);
                    UsageRoutingDecision decision = SmartRoutingTestSelect.Select(service, policy, new Mission { Persona = "Worker" },
                        new List<Captain> { new Captain("first") { Id = "first" }, new Captain("second") { Id = "second" } }, Array.Empty<string>(), DateTime.UtcNow);
                    AssertEqual("second", decision.Candidates.Single().Id);
                    File.WriteAllText(Path.Combine(home, "auth.json"), "{}");
                    AssertFalse(service.GetStatus(loggedOut, null, DateTime.UtcNow).Reason == CaptainAccountLaunch.ReasonLoginMissing, "a login added in the home clears the block");
                }
                finally { Directory.Delete(home, true); }
            });

            await RunTest("A blocked routing decision names the account login reason, and a measured shortage keeps the generic reason", () =>
            {
                string home = TempDirectory("decision-reason");
                try
                {
                    UsageAccountSettings loggedOut = new UsageAccountSettings { Id = "logged-out", Runtime = AgentRuntimeEnum.ClaudeCode, HomeDirectory = home, CaptainIds = new List<string> { "first" } };
                    UsageAccountSettings drained = new UsageAccountSettings
                    {
                        Id = "drained", CaptainIds = new List<string> { "second" },
                        ManualSnapshot = new ProviderUsageSnapshot { ObservedUtc = DateTime.UtcNow, Source = "operator", Windows = new List<ProviderUsageWindow> { new ProviderUsageWindow { Name = "weekly", RemainingPercent = 0 } } }
                    };
                    List<Captain> captains = new List<Captain> { new Captain("first") { Id = "first" }, new Captain("second") { Id = "second" } };
                    UsageRoutingService service = new UsageRoutingService { LoginProbeExecutable = _ => Path.Combine(home, "no-such-cli") };

                    UsageRoutingSettings loginPolicy = new UsageRoutingSettings
                    {
                        Enabled = true, Accounts = new List<UsageAccountSettings> { loggedOut, drained },
                        PersonaRoutes = new Dictionary<string, List<UsageRouteSettings>> { ["Worker"] = new List<UsageRouteSettings> { new UsageRouteSettings { AccountId = "logged-out" } } }
                    };
                    UsageRoutingDecision login = SmartRoutingTestSelect.Select(service, loginPolicy, new Mission { Persona = "Worker" }, captains, Array.Empty<string>(), DateTime.UtcNow);
                    AssertEqual(0, login.Candidates.Count);
                    AssertEqual(CaptainAccountLaunch.ReasonLoginMissing, login.Reason);

                    UsageRoutingSettings shortagePolicy = new UsageRoutingSettings
                    {
                        Enabled = true, Accounts = new List<UsageAccountSettings> { loggedOut, drained },
                        PersonaRoutes = new Dictionary<string, List<UsageRouteSettings>> { ["Worker"] = new List<UsageRouteSettings> { new UsageRouteSettings { AccountId = "drained" } } }
                    };
                    UsageRoutingDecision shortage = SmartRoutingTestSelect.Select(service, shortagePolicy, new Mission { Persona = "Worker" }, captains, Array.Empty<string>(), DateTime.UtcNow);
                    AssertEqual(0, shortage.Candidates.Count);
                    AssertEqual(SmartRoutingSelector.ReasonUsageBlocked, shortage.Reason, "an exhausted allowance is not an account login problem");

                    service.MarkAccountExhausted("drained", DateTime.UtcNow.AddMinutes(30));
                    drained.ManualSnapshot!.Windows[0].RemainingPercent = 80;
                    AssertEqual("account_provider_failure", SmartRoutingTestSelect.Select(service, shortagePolicy, new Mission { Persona = "Worker" }, captains, Array.Empty<string>(), DateTime.UtcNow).Reason, "a provider-failure hold names itself");
                }
                finally { Directory.Delete(home, true); }
            });

            await RunTest("An account exhaustion mark blocks every captain on it until its retry time", () =>
            {
                UsageAccountSettings account = new UsageAccountSettings { Id = "held", CaptainIds = new List<string> { "a", "b" } };
                UsageRoutingSettings policy = new UsageRoutingSettings
                {
                    Enabled = true, Accounts = new List<UsageAccountSettings> { account },
                    PersonaRoutes = new Dictionary<string, List<UsageRouteSettings>> { ["Worker"] = new List<UsageRouteSettings> { new UsageRouteSettings { AccountId = "held" } } }
                };
                UsageRoutingService service = new UsageRoutingService();
                List<Captain> both = new List<Captain> { new Captain("a") { Id = "a" }, new Captain("b") { Id = "b" } };
                AssertEqual(2, SmartRoutingTestSelect.Select(service, policy, new Mission { Persona = "Worker" }, both, Array.Empty<string>(), DateTime.UtcNow).Candidates.Count);
                DateTime until = DateTime.UtcNow.AddMinutes(30);
                service.MarkAccountExhausted("held", until);
                AssertEqual(0, SmartRoutingTestSelect.Select(service, policy, new Mission { Persona = "Worker" }, both, Array.Empty<string>(), DateTime.UtcNow).Candidates.Count);
                AssertEqual("account_provider_failure", service.GetStatus(account, null, DateTime.UtcNow).Reason);
                AssertEqual(2, SmartRoutingTestSelect.Select(service, policy, new Mission { Persona = "Worker" }, both, Array.Empty<string>(), until.AddSeconds(1)).Candidates.Count, "the hold ends at the retry time");
            });

            await RunTest("Smart Routing enabled with no accounts or routes keeps every legacy candidate", () =>
            {
                // Smart Routing enabled with an empty configuration only filters by usage, and no captain has an
                // account, so enabling it fleet-wide is a safe no-op until accounts are added.
                UsageRoutingSettings policy = new UsageRoutingSettings { Enabled = true };
                UsageRoutingService service = new UsageRoutingService();
                List<Captain> both = new List<Captain> { new Captain("a") { Id = "a" }, new Captain("b") { Id = "b" } };
                UsageRoutingDecision decision = SmartRoutingTestSelect.Select(service, policy, new Mission { Persona = "Worker" }, both, Array.Empty<string>(), DateTime.UtcNow);
                AssertEqual(2, decision.Candidates.Count, "an ungoverned persona keeps every legacy candidate");
                AssertEqual(SmartRoutingSelector.ReasonLegacyOrder, decision.Reason);
                AssertFalse(decision.HasPersonaRoutes, "no persona route resolved");
            });

            await RunTest("Validation rejects account runtimes that do not match their captains or collectors", () =>
            {
                Captain claude = new Captain("claude", AgentRuntimeEnum.ClaudeCode);
                Captain codex = new Captain("codex", AgentRuntimeEnum.Codex);
                UsageRoutingSettings policy = new UsageRoutingSettings
                {
                    Accounts = new List<UsageAccountSettings> { new UsageAccountSettings { Id = "codex-account", Runtime = AgentRuntimeEnum.Codex, HomeDirectory = Path.GetTempPath(), CaptainIds = new List<string> { codex.Id, claude.Id } } }
                };
                UsageRoutingService.Validate(policy);
                AssertThrows<ArgumentException>(() => CaptainAccountLaunch.ValidateCaptainBindings(policy, new List<Captain> { claude, codex }));
                policy.Accounts[0].CaptainIds.Remove(claude.Id);
                CaptainAccountLaunch.ValidateCaptainBindings(policy, new List<Captain> { claude, codex });
                codex.ApiBaseUrl = "https://provider.example";
                AssertThrows<ArgumentException>(() => CaptainAccountLaunch.ValidateCaptainBindings(policy, new List<Captain> { codex }), "a captain with its own endpoint cannot take an account login");

                AssertThrows<ArgumentException>(() => UsageRoutingService.Validate(Single(new UsageAccountSettings { Id = "x", Runtime = AgentRuntimeEnum.Codex, Collector = "Claude" })), "collector must measure the account runtime");
                AssertThrows<ArgumentException>(() => UsageRoutingService.Validate(Single(new UsageAccountSettings { Id = "x", Runtime = AgentRuntimeEnum.Cursor, HomeDirectory = Path.GetTempPath() })), "Cursor must not replace HOME");
                AssertThrows<ArgumentException>(() => UsageRoutingService.Validate(Single(new UsageAccountSettings { Id = "x", Runtime = AgentRuntimeEnum.Cursor, LaunchCredentialEnv = "sk-not a variable name" })), "a key value is not a variable name");
                AssertThrows<ArgumentException>(() => UsageRoutingService.Validate(Single(new UsageAccountSettings { Id = "x", Runtime = AgentRuntimeEnum.Codex, HomeDirectory = "relative/home" })), "home must be absolute");
                AssertThrows<ArgumentException>(() => UsageRoutingService.Validate(Single(new UsageAccountSettings { Id = "x", HomeDirectory = Path.GetTempPath() })), "a home needs a runtime");
                AssertThrows<ArgumentException>(() => UsageRoutingService.Validate(Single(new UsageAccountSettings { Id = "x", Runtime = AgentRuntimeEnum.Gemini, HomeDirectory = Path.GetTempPath() })), "Gemini is not supported");
            });

            await RunTest("Claude usage collection reads the account home login when no reference is set", () =>
            {
                UsageAccountSettings account = new UsageAccountSettings { Id = "claude-second", Collector = "Claude", Runtime = AgentRuntimeEnum.ClaudeCode, HomeDirectory = Path.Combine(Path.GetTempPath(), "claude-second-home") };
                AssertEqual(Path.Combine(account.HomeDirectory, ".credentials.json"), CaptainAccountLaunch.LoginFilePath(account));
                UsageAccountSettings go = new UsageAccountSettings { Id = "go", Collector = "OpenCodeGo", Runtime = AgentRuntimeEnum.OpenCode, HomeDirectory = Path.Combine(Path.GetTempPath(), "go-home") };
                AssertEqual(Path.Combine(go.HomeDirectory, "opencode", "auth.json"), CaptainAccountLaunch.LoginFilePath(go));
            });
        }

        private static async Task<string?> WaitForReasonAsync(UsageRoutingService service, UsageAccountSettings account, string expected)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(15);
            string? reason = null;
            while (DateTime.UtcNow < deadline)
            {
                reason = service.GetLoginProblem(account, DateTime.UtcNow);
                if (reason == expected) return reason;
                await Task.Delay(50).ConfigureAwait(false);
            }
            return reason;
        }

        /// <summary>The one decision for whether shell-stub tests run: they need a POSIX shell, so only Windows skips.</summary>
        internal static string? PosixShellSkipReason(bool isWindows)
        {
            return isWindows ? "Stub runtimes are POSIX shell scripts; run these tests on Linux or macOS." : null;
        }

        private static UsageRoutingSettings Single(UsageAccountSettings account)
        {
            return new UsageRoutingSettings { Accounts = new List<UsageAccountSettings> { account } };
        }

        private void AssertLaunchRefused(Captain captain, UsageAccountSettings? account, string code, bool requireAccountLogin = false)
        {
            try
            {
                CaptainLaunchIsolationPlanner.ApplyAccount(new CaptainLaunchIsolationPlan(), captain, account, requireAccountLogin: requireAccountLogin);
            }
            catch (CaptainAccountLaunchException ex)
            {
                AssertEqual(code, ex.Code);
                return;
            }
            throw new Exception("Expected launch refusal " + code + " for account " + (account?.Id ?? "(none)"));
        }
    }
}
