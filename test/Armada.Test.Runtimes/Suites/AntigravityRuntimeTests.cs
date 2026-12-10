namespace Armada.Test.Runtimes.Suites
{
    using System.Diagnostics;
    using System.IO;
    using SyslogLogging;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Harbor;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Runtimes;
    using Armada.Runtimes.Interfaces;
    using Armada.Test.Common;

    public class AntigravityRuntimeTests : TestSuite
    {
        public override string Name => "Antigravity Runtime Tests";

        private sealed class InspectableAntigravityRuntime : AntigravityRuntime
        {
            public InspectableAntigravityRuntime(LoggingModule logging) : base(logging)
            {
            }

            public string Command() => GetCommand();

            public List<string> Args(string prompt, string? model = null, Captain? captain = null) =>
                BuildArguments(Path.GetTempPath(), prompt, model, null, captain);

            public void Feed(int processId, string line) => HandleRawOutputLine(processId, line);

            public void FeedError(int processId, string line) => HandleRawErrorLine(processId, line);

            public string TransformLine(string line) => TransformOutputLine(line);

            public ProcessStartInfo StartInfoWithEnvironment()
            {
                ProcessStartInfo startInfo = new ProcessStartInfo();
                ApplyEnvironment(startInfo, null);
                return startInfo;
            }

            public void InsertLaunchArguments(List<string> arguments, IReadOnlyList<string> extraArguments) =>
                AppendLaunchArguments(arguments, extraArguments);
        }

        private sealed class ArgumentCapturingHarborHost : IHarborProcessHost
        {
            public List<string> Arguments { get; private set; } = new List<string>();

            public Task<int> LaunchAsync(HarborProcessLaunch launch, IHarborProcessEvents events, CancellationToken token = default)
            {
                Arguments = new List<string>(launch.Request!.Arguments);
                return Task.FromResult(ProcessSupervisor.SyntheticProcessIdFloor + 1);
            }
        }

        private LoggingModule CreateLogging()
        {
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            return logging;
        }

        private InspectableAntigravityRuntime CreateRuntime()
        {
            return new InspectableAntigravityRuntime(CreateLogging());
        }

        private static Captain EffortCaptain(string effort)
        {
            Captain captain = new Captain("agy", AgentRuntimeEnum.Antigravity);
            captain.RuntimeOptionsJson = CaptainRuntimeOptions.Serialize(new CaptainOptions { ReasoningEffort = effort });
            return captain;
        }

        protected override async Task RunTestsAsync()
        {
            await RunTest("BuildArguments_UsesStreamJsonPrintMode_WithThePromptLast", () =>
            {
                InspectableAntigravityRuntime runtime = CreateRuntime();
                List<string> args = runtime.Args("fix the build", "gemini-3-pro");
                AssertEqual("agy", runtime.ExecutablePath, "the default executable is agy");
                AssertFalse(String.IsNullOrEmpty(runtime.Command()), "the command resolves");
                AssertEqual("stream-json", args[args.IndexOf("--output-format") + 1]);
                AssertTrue(args.Contains(AntigravityCommandBuilder.SkipPermissionsFlag), "a mission launch auto-approves tool calls");
                AssertEqual("gemini-3-pro", args[args.IndexOf("--model") + 1]);
                AssertEqual(AntigravityCommandBuilder.PrintFlag, args[args.Count - 2]);
                AssertEqual("fix the build", args[args.Count - 1], "the prompt is the last argument");
            });

            await RunTest("BuildArguments_AttachesAPromptThatLooksLikeAFlag", () =>
            {
                List<string> args = CreateRuntime().Args("--help is the prompt");
                AssertEqual("--print=--help is the prompt", args[args.Count - 1], "a flag-shaped prompt uses the attached form");
                AssertFalse(args.Contains(AntigravityCommandBuilder.PrintFlag), "no separate print flag is written");
                AssertEqual(args.Count - 1, AntigravityCommandBuilder.IndexOfPrint(args));
            });

            await RunTest("BuildArguments_PassesOnlyAKnownEffort", () =>
            {
                List<string> high = CreateRuntime().Args("p", null, EffortCaptain("HIGH"));
                AssertEqual("high", high[high.IndexOf("--effort") + 1], "a known effort is passed in lower case");
                List<string> unknown = CreateRuntime().Args("p", null, EffortCaptain("turbo"));
                AssertFalse(unknown.Contains("--effort"), "an effort agy does not know is dropped");
                List<string> none = CreateRuntime().Args("p");
                AssertFalse(none.Contains("--effort") || none.Contains("--model"), "no effort or model flag without a value");
            });

            await RunTest("ReadOnlyLaunch_IsRefused", async () =>
            {
                InspectableAntigravityRuntime runtime = CreateRuntime();
                runtime.NativeToolAccess = NativeToolAccessEnum.ReadOnly;
                AssertFalse(runtime.SupportsReadOnlyNativeTools);
                AssertNotNull(runtime.ReadOnlyNativeToolsRefusal, "the refusal carries a reason");
                await AssertThrowsAsync<InvalidOperationException>(() =>
                    runtime.StartAsync(Path.GetTempPath(), "prompt"));

                ArgumentCapturingHarborHost host = new ArgumentCapturingHarborHost();
                InvalidOperationException? refused = null;
                try
                {
                    await runtime.StartOnHarborAsync(host, new HarborProcessLaunch { WorkingDirectory = "/runner/work" }, "prompt").ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    refused = ex;
                }

                AssertNotNull(refused, "a read-only Harbor launch is refused too");
                AssertEqual(runtime.ReadOnlyNativeToolsRefusal, refused!.Message, "the refusal names the read-only limit, not another cause");
                AssertEqual(0, host.Arguments.Count, "nothing reaches the runner");
            });

            await RunTest("Factory_CreatesTheAntigravityRuntime", () =>
            {
                AgentRuntimeFactory factory = new AgentRuntimeFactory(CreateLogging());
                IAgentRuntime created = factory.Create(AgentRuntimeEnum.Antigravity);
                AssertTrue(created is AntigravityRuntime, "the factory maps the enum to the adapter");
                AssertEqual("Antigravity", created.Name);
                AssertFalse(created.SupportsResume);
            });

            await RunTest("HarborLaunchArguments_AreInsertedBeforeThePrompt", async () =>
            {
                AgentRuntimeFactory factory = new AgentRuntimeFactory(CreateLogging());
                BaseAgentRuntime adapter = factory.CreateLaunchPlanAdapter(AgentRuntimeEnum.Antigravity);
                ArgumentCapturingHarborHost host = new ArgumentCapturingHarborHost();
                HarborProcessLaunch launch = new HarborProcessLaunch { WorkingDirectory = "/runner/work" };
                launch.ExtraArguments = new List<string> { "--debug" };
                await adapter.StartOnHarborAsync(host, launch, "the prompt").ConfigureAwait(false);

                List<string> args = host.Arguments;
                int extra = args.IndexOf("--debug");
                int print = AntigravityCommandBuilder.IndexOfPrint(args);
                AssertTrue(extra >= 0, "the non-account launch argument is passed: " + String.Join(" ", args));
                AssertTrue(extra < print, "launch arguments come before the print flag");
                AssertEqual("the prompt", args[args.Count - 1], "the prompt stays last");
            });

            await RunTest("HarborLaunchArguments_RefuseAntigravityProfileArgument", async () =>
            {
                AgentRuntimeFactory factory = new AgentRuntimeFactory(CreateLogging());
                BaseAgentRuntime adapter = factory.CreateLaunchPlanAdapter(AgentRuntimeEnum.Antigravity);
                foreach (List<string> profileArgs in new List<string>[]
                {
                    new List<string> { CaptainAccountLaunch.AntigravityProfileArgument, "/accounts/example" },
                    new List<string> { CaptainAccountLaunch.AntigravityProfileArgument + "=/accounts/example" }
                })
                {
                    ArgumentCapturingHarborHost host = new ArgumentCapturingHarborHost();
                    HarborProcessLaunch launch = new HarborProcessLaunch { WorkingDirectory = "/runner/work", ExtraArguments = profileArgs };
                    HarborLaunchException? refused = null;
                    try
                    {
                        await adapter.StartOnHarborAsync(host, launch, "the prompt").ConfigureAwait(false);
                    }
                    catch (HarborLaunchException ex)
                    {
                        refused = ex;
                    }

                    AssertNotNull(refused, "an Admiral-local --gemini_dir argument must be refused before reaching Harbor");
                    AssertEqual(HarborLaunchEnvironment.ReasonArgumentUnsupported, refused!.Reason);
                    AssertEqual(0, host.Arguments.Count, "no arguments reach the Harbor runner");
                }
            });

            await RunTest("LocalLaunchArguments_InsertAntigravityProfileBeforeThePrompt", () =>
            {
                InspectableAntigravityRuntime runtime = CreateRuntime();
                List<string> args = runtime.Args("the prompt");
                runtime.InsertLaunchArguments(args, new List<string> { CaptainAccountLaunch.AntigravityProfileArgument, "/accounts/example" });

                int profile = args.IndexOf(CaptainAccountLaunch.AntigravityProfileArgument);
                int print = AntigravityCommandBuilder.IndexOfPrint(args);
                AssertTrue(profile >= 0, "the local account profile argument is inserted: " + String.Join(" ", args));
                AssertEqual("/accounts/example", args[profile + 1]);
                AssertTrue(profile < print, "local profile argument comes before --print");
                AssertEqual("the prompt", args[args.Count - 1], "the prompt stays last");
            });

            await RunTest("ApplyEnvironment_DisablesTheAutoUpdater", () =>
            {
                ProcessStartInfo startInfo = CreateRuntime().StartInfoWithEnvironment();
                AssertEqual("true", startInfo.Environment[CaptainAccountLaunch.AntigravityDisableAutoUpdateVariable]);
            });

            await RunTest("SuccessfulResult_PublishesUsage_WithThinkingBilledAsOutput", () =>
            {
                InspectableAntigravityRuntime runtime = CreateRuntime();
                List<RuntimeTokenUsage> captured = new List<RuntimeTokenUsage>();
                runtime.OnTokenUsageReceived += (_, usage) => captured.Add(usage);

                runtime.Feed(7, "{\"event\":\"result\",\"result\":{\"status\":\"SUCCESS\",\"response\":\"done\",\"usage\":{\"input_tokens\":100,\"cache_read_tokens\":40,\"output_tokens\":20,\"thinking_tokens\":5,\"total_tokens\":125}}}");
                AssertEqual(1, captured.Count);
                RuntimeTokenUsage first = captured[0];
                AssertEqual("Antigravity", first.Runtime);
                AssertEqual("antigravity.result.usage", first.Source);
                AssertEqual(60L, first.UncachedInputTokens, "input_tokens includes cache reads");
                AssertEqual(40L, first.CacheReadTokens);
                AssertEqual(0L, first.CacheWriteTokens);
                AssertEqual(25L, first.OutputTokens, "thinking tokens outside the reported output are added to output");
                AssertEqual(5L, first.ReasoningTokens);
                AssertEqual((long?)125, first.ProviderTotalTokens);

                runtime.Feed(7, "{\"event\":\"result\",\"result\":{\"status\":\"SUCCESS\",\"usage\":{\"input_tokens\":100,\"output_tokens\":20,\"thinking_tokens\":5,\"total_tokens\":120}}}");
                AssertEqual(2, captured.Count);
                AssertEqual(20L, captured[1].OutputTokens, "thinking already inside output is not counted twice");
            });

            await RunTest("StderrAndResultErrors_PublishProviderEvidence", () =>
            {
                InspectableAntigravityRuntime runtime = CreateRuntime();
                List<RuntimeProviderError> captured = new List<RuntimeProviderError>();
                runtime.OnProviderErrorReceived += (_, error) => captured.Add(error);

                runtime.FeedError(3, "error: authentication failed or timed out");
                runtime.FeedError(3, "just a progress line");
                runtime.Feed(3, "{\"event\":\"result\",\"result\":{\"status\":\"ERROR\",\"error\":\"You have exhausted your quota on this model.\\nmore detail\",\"num_turns\":2}}");

                AssertEqual(2, captured.Count, "only recognised cues publish evidence");
                AssertEqual("authentication_error", captured[0].ErrorType);
                AssertEqual("usage_limit_reached", captured[1].ErrorType);
            });

            await RunTest("ErrorResult_RendersAProviderFailureRecord_AndDeltasAreAssembled", () =>
            {
                InspectableAntigravityRuntime runtime = CreateRuntime();
                AssertEqual(String.Empty, runtime.TransformLine("{\"event\":\"step_update\",\"step_update\":{\"step_index\":1,\"step_type\":\"agent_response\",\"text_delta\":\"partial \"}}"),
                    "an unfinished line is held back");
                string flushed = runtime.TransformLine("{\"event\":\"step_update\",\"step_update\":{\"step_index\":1,\"step_type\":\"agent_response\",\"text_delta\":\"line\\nnext\"}}");
                AssertEqual("partial line", flushed, "a completed line is written");
                string failure = runtime.TransformLine("{\"event\":\"result\",\"result\":{\"status\":\"ERROR\",\"error\":\"backend unavailable\",\"num_turns\":3}}");
                AssertContains("next", failure, "the held text is flushed before the result");
                AssertContains("backend unavailable", failure);
                AssertContains("3 turns", failure);
                AssertEqual("plain text", runtime.TransformLine("plain text"), "a non-event line passes through");
                AssertTrue(AntigravityRuntime.IsProtocolEventLine("{\"event\":\"init\"}"));
                AssertFalse(AntigravityRuntime.IsProtocolEventLine("{\"event\":\"other\"}"), "an unknown event is not protocol");
            });

            if (OperatingSystem.IsWindows())
            {
                SkipTest("ProcessFinalReply_UsesTheResult_AndAFailedResultKeepsTheArtifact", "the provider stub is a POSIX shell script");
            }
            else await RunTest("ProcessFinalReply_UsesTheResult_AndAFailedResultKeepsTheArtifact", async () =>
            {
                string directory = Path.Combine(Path.GetTempPath(), "armada-agy-final-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                string finalPath = Path.Combine(directory, "final.txt");
                try
                {
                    InspectableAntigravityRuntime runtime = CreateRuntime();
                    runtime.ExecutablePath = FinalReplyProcessTestHelper.CreateExecutable(directory, new[]
                    {
                        "{\"event\":\"init\"}",
                        "{\"event\":\"step_update\",\"step_update\":{\"step_index\":1,\"step_type\":\"agent_response\",\"text_delta\":\"draft\"}}",
                        "{\"event\":\"result\",\"result\":{\"status\":\"SUCCESS\",\"response\":\"Antigravity final answer\"}}"
                    }, 0);
                    int? exitCode = await FinalReplyProcessTestHelper.StartAndWaitAsync(runtime, directory, finalPath).ConfigureAwait(false);
                    AssertEqual((int?)0, exitCode);
                    AssertEqual("Antigravity final answer", File.ReadAllText(finalPath), "the result response is the final reply");

                    File.Delete(finalPath);
                    runtime.ExecutablePath = FinalReplyProcessTestHelper.CreateExecutable(directory, new[]
                    {
                        "{\"event\":\"step_update\",\"step_update\":{\"step_index\":1,\"step_type\":\"agent_response\",\"text_delta\":\"earlier step\"}}",
                        "{\"event\":\"step_update\",\"step_update\":{\"step_index\":2,\"step_type\":\"agent_response\",\"text_delta\":\"last \"}}",
                        "{\"event\":\"step_update\",\"step_update\":{\"step_index\":2,\"step_type\":\"agent_response\",\"text_delta\":\"step\"}}",
                        "{\"event\":\"result\",\"result\":{\"status\":\"SUCCESS\"}}"
                    }, 0);
                    exitCode = await FinalReplyProcessTestHelper.StartAndWaitAsync(runtime, directory, finalPath).ConfigureAwait(false);
                    AssertEqual((int?)0, exitCode);
                    AssertEqual("last step", File.ReadAllText(finalPath), "without a response the last reply step is the final reply");

                    File.WriteAllText(finalPath, "keep existing artifact");
                    runtime.ExecutablePath = FinalReplyProcessTestHelper.CreateExecutable(directory, new[]
                    {
                        "{\"event\":\"step_update\",\"step_update\":{\"step_index\":1,\"step_type\":\"agent_response\",\"text_delta\":\"must not be saved\"}}",
                        "{\"event\":\"result\",\"result\":{\"status\":\"ERROR\",\"error\":\"backend unavailable\"}}"
                    }, 0);
                    exitCode = await FinalReplyProcessTestHelper.StartAndWaitAsync(runtime, directory, finalPath).ConfigureAwait(false);
                    AssertEqual((int?)0, exitCode);
                    AssertEqual("keep existing artifact", File.ReadAllText(finalPath), "a failed result does not replace the artifact");
                }
                finally
                {
                    Directory.Delete(directory, true);
                }
            });
        }
    }
}
