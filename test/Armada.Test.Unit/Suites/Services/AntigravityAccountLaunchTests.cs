namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Test.Common;

    /// <summary>
    /// Covers the Antigravity (<c>agy</c>) captain runtime outside the process adapter: the per-account profile
    /// argument and environment, login readiness, provider-error classification, effort validation, and the
    /// Claude-renewal opt-in validation that shares the account settings.
    /// </summary>
    public sealed class AntigravityAccountLaunchTests : TestSuite
    {
        /// <inheritdoc />
        public override string Name => "Antigravity Account Launch";

        private static string TempDirectory()
        {
            string path = Path.Combine(Path.GetTempPath(), "armada_agy_account_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        private static UsageAccountSettings Account(string? home, AgentRuntimeEnum? runtime = AgentRuntimeEnum.Antigravity)
        {
            UsageAccountSettings account = new UsageAccountSettings();
            account.Id = "agy-example";
            account.Runtime = runtime;
            account.HomeDirectory = home;
            return account;
        }

        private static string LoggedInHome()
        {
            string home = TempDirectory();
            string token = Path.Combine(home, CaptainAccountLaunch.AntigravityTokenFileRelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(token)!);
            File.WriteAllText(token, "{}");
            return home;
        }

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("Antigravity is a supported account runtime with a token-file login", () =>
            {
                AssertTrue(CaptainAccountLaunch.IsSupportedRuntime(AgentRuntimeEnum.Antigravity));
                string home = Path.Combine(Path.GetTempPath(), "agy-home");
                AssertEqual(Path.Combine(home, "antigravity-cli", "antigravity-oauth-token"), CaptainAccountLaunch.LoginFilePath(Account(home)));
                AssertNull(CaptainAccountLaunch.LoginFilePath(Account(null)), "no home, no login file");
            });

            await RunTest("A missing agy token file reads as not logged in, and a present one is ready", () =>
            {
                string home = TempDirectory();
                try
                {
                    AssertEqual(CaptainAccountLaunch.ReasonLoginMissing, CaptainAccountLaunch.CheckReadiness(Account(home)));
                    string token = Path.Combine(home, CaptainAccountLaunch.AntigravityTokenFileRelativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(token)!);
                    File.WriteAllText(token, "{}");
                    AssertNull(CaptainAccountLaunch.CheckReadiness(Account(home)));
                }
                finally
                {
                    Directory.Delete(home, true);
                }
            });

            await RunTest("An Antigravity account selects its profile by argument and forces file token storage", () =>
            {
                string home = LoggedInHome();
                try
                {
                    UsageAccountSettings account = Account(home);
                    List<string> args = CaptainAccountLaunch.BuildArguments(AgentRuntimeEnum.Antigravity, account);
                    AssertEqual(2, args.Count);
                    AssertEqual(CaptainAccountLaunch.AntigravityProfileArgument, args[0]);
                    AssertEqual(home, args[1]);

                    Dictionary<string, string> env = CaptainAccountLaunch.BuildEnvironment(AgentRuntimeEnum.Antigravity, account);
                    AssertEqual("true", env[CaptainAccountLaunch.AntigravityFileTokenStorageVariable]);
                    AssertEqual("true", env[CaptainAccountLaunch.AntigravityDisableAutoUpdateVariable]);
                    AssertFalse(env.ContainsKey(CaptainAccountLaunch.ClaudeConfigDirVariable), "no other runtime's home switch is set");

                    AssertEqual(0, CaptainAccountLaunch.BuildArguments(AgentRuntimeEnum.ClaudeCode, Account(home, AgentRuntimeEnum.ClaudeCode)).Count,
                        "other runtimes switch accounts by environment only");
                    AssertEqual(0, CaptainAccountLaunch.BuildArguments(AgentRuntimeEnum.Antigravity, null).Count, "no account, no argument");
                    AssertThrows<CaptainAccountLaunchException>(() => CaptainAccountLaunch.BuildArguments(AgentRuntimeEnum.Antigravity, Account(home, AgentRuntimeEnum.Codex)));
                }
                finally
                {
                    Directory.Delete(home, true);
                }
            });

            await RunTest("ApplyAccount adds the Antigravity profile to the launch plan", () =>
            {
                string home = LoggedInHome();
                try
                {
                    Captain captain = new Captain("agy", AgentRuntimeEnum.Antigravity);
                    CaptainLaunchIsolationPlan plan = CaptainLaunchIsolationPlanner.ApplyAccount(new CaptainLaunchIsolationPlan(), captain, Account(home));
                    AssertEqual(CaptainAccountLaunch.AntigravityProfileArgument, plan.ExtraArguments[0]);
                    AssertEqual(home, plan.ExtraArguments[1]);
                    AssertEqual("true", plan.EnvironmentOverrides[CaptainAccountLaunch.AntigravityFileTokenStorageVariable]);
                }
                finally
                {
                    Directory.Delete(home, true);
                }
            });

            await RunTest("Claude credential renewal is accepted only on a ClaudeCode account with a home", () =>
            {
                string home = Path.Combine(Path.GetTempPath(), "claude-home");
                UsageAccountSettings claude = Account(home, AgentRuntimeEnum.ClaudeCode);
                claude.RenewClaudeCredentials = true;
                CaptainAccountLaunch.ValidateAccount(claude);

                UsageAccountSettings wrongRuntime = Account(home, AgentRuntimeEnum.Antigravity);
                wrongRuntime.RenewClaudeCredentials = true;
                AssertThrows<ArgumentException>(() => CaptainAccountLaunch.ValidateAccount(wrongRuntime));

                UsageAccountSettings noHome = Account(null, AgentRuntimeEnum.ClaudeCode);
                noHome.RenewClaudeCredentials = true;
                AssertThrows<ArgumentException>(() => CaptainAccountLaunch.ValidateAccount(noHome));

                UsageAccountSettings noRuntime = Account(null, null);
                noRuntime.RenewClaudeCredentials = true;
                AssertThrows<ArgumentException>(() => CaptainAccountLaunch.ValidateAccount(noRuntime));

                AssertFalse(new UsageAccountSettings().RenewClaudeCredentials, "renewal is off by default");
                UsageAccountSettings lead = new UsageAccountSettings();
                AssertEqual(30, lead.ClaudeRenewalLeadMinutes);
                lead.ClaudeRenewalLeadMinutes = 0;
                AssertEqual(1, lead.ClaudeRenewalLeadMinutes, "the lead time is clamped to at least a minute");
                lead.ClaudeRenewalLeadMinutes = 100000;
                AssertEqual(1440, lead.ClaudeRenewalLeadMinutes, "the lead time is clamped to a day");
            });

            await RunTest("A failed agy result is classified from its first line only", () =>
            {
                AssertEqual("authentication_error", RuntimeProviderErrorParser.ParseAntigravityResult(Result("authentication failed or timed out"))!.ErrorType);
                AssertEqual("usage_limit_reached", RuntimeProviderErrorParser.ParseAntigravityResult(Result("You have exhausted your quota on this model.\ndetail"))!.ErrorType);
                AssertEqual("model_not_found", RuntimeProviderErrorParser.ParseAntigravityResult(
                    Result("invalid model selection (--model \"x\" --effort \"high\"): model x is not recognized as a known model or custom model in settings"))!.ErrorType);
                AssertNull(RuntimeProviderErrorParser.ParseAntigravityResult(Result("the task said: authentication failed or timed out")),
                    "a cue inside other text is not evidence");
                AssertNull(RuntimeProviderErrorParser.ParseAntigravityResult(Result("first line\nYou have exhausted your quota on this model.")),
                    "only the first line is read");
                AssertNull(RuntimeProviderErrorParser.ParseAntigravityResult(new AntigravityResult { Status = AntigravityResult.StatusSuccess, Error = "Usage limit reached" }),
                    "a successful result is never evidence");
                AssertNull(RuntimeProviderErrorParser.ParseAntigravityResult(null));
            });

            await RunTest("agy stderr cues are classified with and without the error prefix", () =>
            {
                AssertEqual("authentication_error", RuntimeProviderErrorParser.ParseAntigravityStderrLine("error: authentication failed or timed out")!.ErrorType);
                AssertEqual("authentication_error", RuntimeProviderErrorParser.ParseAntigravityStderrLine(
                    "Error: Please sign in to view available models. Launch the CLI without arguments to sign in.")!.ErrorType);
                AssertEqual("usage_limit_reached", RuntimeProviderErrorParser.ParseAntigravityStderrLine("Usage limit reached")!.ErrorType);
                AssertNull(RuntimeProviderErrorParser.ParseAntigravityStderrLine("compiling the project"));
                AssertNull(RuntimeProviderErrorParser.ParseAntigravityStderrLine("   "));
            });

            await RunTest("Antigravity accepts its own effort levels and executes commands", () =>
            {
                AssertNull(CaptainRuntimeOptions.ValidateReasoningEffort(AgentRuntimeEnum.Antigravity, "xhigh"));
                AssertNull(CaptainRuntimeOptions.ValidateReasoningEffort(AgentRuntimeEnum.Antigravity, "MAX"));
                AssertNotNull(CaptainRuntimeOptions.ValidateReasoningEffort(AgentRuntimeEnum.Antigravity, "turbo"));
                AssertTrue(AgentRuntimeCapability.ExecutesCommands(AgentRuntimeEnum.Antigravity));
                AssertEqual("Antigravity", System.Text.Json.JsonSerializer.Serialize(AgentRuntimeEnum.Antigravity).Trim('"'), "the runtime is stored as text");
            });

            await RunTest("The agy auto-update switch may travel to a Harbor runner, its account switches may not", () =>
            {
                Dictionary<string, string> sent = Armada.Core.Harbor.HarborLaunchEnvironment.Select(new Dictionary<string, string>
                {
                    [CaptainAccountLaunch.AntigravityDisableAutoUpdateVariable] = "true"
                });
                AssertEqual("true", sent[CaptainAccountLaunch.AntigravityDisableAutoUpdateVariable]);
                AssertThrows<Armada.Core.Harbor.HarborLaunchException>(() => Armada.Core.Harbor.HarborLaunchEnvironment.Select(new Dictionary<string, string>
                {
                    [CaptainAccountLaunch.AntigravityFileTokenStorageVariable] = "true"
                }), "an account login switch stays on the admiral host");
                AssertThrows<Armada.Core.Harbor.HarborLaunchException>(() => Armada.Core.Harbor.HarborLaunchEnvironment.ValidateArguments(new List<string>
                {
                    CaptainAccountLaunch.AntigravityProfileArgument,
                    "/tmp/agy-home"
                }), "runner refuses --gemini_dir switch");
                AssertThrows<Armada.Core.Harbor.HarborLaunchException>(() => Armada.Core.Harbor.HarborLaunchEnvironment.ValidateArguments(new List<string>
                {
                    CaptainAccountLaunch.AntigravityProfileArgument + "=/tmp/agy-home"
                }), "runner refuses --gemini_dir= switch");
            });
        }

        private static AntigravityResult Result(string error)
        {
            return new AntigravityResult { Status = AntigravityResult.StatusError, Error = error };
        }
    }
}
