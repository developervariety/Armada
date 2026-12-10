namespace Armada.Test.Runtimes.Suites
{
    using System.Diagnostics;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Runtimes;
    using Armada.Test.Common;
    using SyslogLogging;

    public class MuxRuntimeTests : TestSuite
    {
        public override string Name => "Mux Runtime Tests";

        private sealed class InspectableMuxRuntime : MuxRuntime
        {
            public InspectableMuxRuntime(LoggingModule logging) : base(logging)
            {
            }

            public List<string> Args(string workingDirectory, string prompt, string? model = null, string? finalMessageFilePath = null, Captain? captain = null) =>
                BuildArguments(workingDirectory, prompt, model, finalMessageFilePath, captain);

            public bool UsesPromptStdin() => UsePromptStdin;

            public void FeedUsage(int processId, string line) => HandleRawOutputLine(processId, line);

            public string TransformLine(string line) => TransformOutputLine(line);

            public string? AppliedEnvironmentValue(Captain captain, string key)
            {
                ProcessStartInfo startInfo = new ProcessStartInfo();
                ApplyEnvironment(startInfo, captain);

                if (startInfo.Environment.ContainsKey(key))
                {
                    return startInfo.Environment[key];
                }

                return null;
            }
        }

        private static InspectableMuxRuntime CreateRuntime()
        {
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            return new InspectableMuxRuntime(logging);
        }

        private void AssertFlagValue(List<string> args, string flag, string expectedValue)
        {
            int index = args.IndexOf(flag);
            AssertTrue(index >= 0 && index + 1 < args.Count, flag + " must be present and carry a value");
            AssertEqual(expectedValue, args[index + 1], flag + " value");
        }

        private const string MissionCredentialValue = "mux-mission-session-token";
        private const string ProbeOutputVariable = "ARMADA_MUX_PROBE_OUT";

        private sealed class MuxLaunch
        {
            public string ScopedDirectory { get; set; } = String.Empty;
            public List<string> Arguments { get; set; } = new List<string>();
            public Dictionary<string, string> Environment { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        /// <summary>
        /// Launch a real process through StartAsync with the mission launch plan, and read back the exact argv and
        /// environment it received. The executable is a probe script standing in for the Mux CLI.
        /// </summary>
        private static async Task<MuxLaunch> LaunchWithMissionPlanAsync(
            string scratch,
            string? configDirectory,
            MuxCaptainOptions? captainOptions = null)
        {
            string output = Path.Combine(scratch, "probe");
            string probe = Path.Combine(scratch, "mux");
            File.WriteAllText(probe,
                "#!/bin/sh\n" +
                "for a in \"$@\"; do printf '%s\\n' \"$a\"; done > \"$" + ProbeOutputVariable + ".args\"\n" +
                "env > \"$" + ProbeOutputVariable + ".env\"\n" +
                "touch \"$" + ProbeOutputVariable + ".done\"\n");
            File.SetUnixFileMode(probe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            string scoped = Path.Combine(scratch, "runtime-config");
            Directory.CreateDirectory(scoped);
            CaptainLaunchIsolationPlan plan = CaptainLaunchIsolationPlanner.PlanForLaunch(
                AgentRuntimeEnum.Mux, true, 7891, scoped, McpCredentialReference.ForMission(MissionCredentialValue));
            foreach (IsolationConfigFile file in plan.FilesToWrite)
                File.WriteAllText(Path.Combine(scoped, file.RelativePath), file.Contents);

            Captain captain = new Captain("mux-launch-captain", AgentRuntimeEnum.Mux)
            {
                RuntimeOptionsJson = CaptainRuntimeOptions.Serialize(captainOptions ?? new MuxCaptainOptions { ConfigDirectory = configDirectory })
            };

            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            MuxRuntime runtime = new MuxRuntime(logging) { ExecutablePath = probe };
            string dock = Path.Combine(scratch, "dock");
            Directory.CreateDirectory(dock);
            int pid = await runtime.StartAsync(dock, "mux launch probe",
                environment: new Dictionary<string, string> { [ProbeOutputVariable] = output },
                captain: captain, isolationPlan: plan).ConfigureAwait(false);
            if (pid <= 0) throw new Exception("Runtime did not start");

            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
            while (!File.Exists(output + ".done") && DateTime.UtcNow < deadline) await Task.Delay(50).ConfigureAwait(false);
            if (!File.Exists(output + ".done")) throw new Exception("Launched probe wrote no output");

            MuxLaunch launch = new MuxLaunch { ScopedDirectory = scoped };
            launch.Arguments = File.ReadAllLines(output + ".args").ToList();
            foreach (string line in File.ReadAllLines(output + ".env"))
            {
                int eq = line.IndexOf('=');
                if (eq > 0) launch.Environment[line.Substring(0, eq)] = line.Substring(eq + 1);
            }
            return launch;
        }

        private static string? FlagValue(List<string> args, string flag)
        {
            int index = args.IndexOf(flag);
            return index >= 0 && index + 1 < args.Count ? args[index + 1] : null;
        }

        /// <summary>
        /// The config directory Mux uses for a launch: the --config-dir flag outranks MUX_CONFIG_DIR, and with
        /// neither Mux uses ~/.mux (returned as null). Mux reads no other variable for this.
        /// </summary>
        private static string? EffectiveConfigDirectory(List<string> args, Dictionary<string, string> environment)
        {
            string? flag = FlagValue(args, MuxCommandBuilder.ConfigDirectoryFlag);
            if (flag != null) return flag;
            return environment.TryGetValue(MuxCommandBuilder.ConfigDirectoryEnvironmentVariable, out string? variable) ? variable : null;
        }

        /// <summary>
        /// The MCP servers file a `mux print` run loads: only the --mcp-config file. Without that flag the run
        /// loads no MCP server at all (returned as null).
        /// </summary>
        private static string? EffectiveMcpConfig(List<string> args)
        {
            return FlagValue(args, MuxCommandBuilder.McpConfigFlag);
        }

        protected override async Task RunTestsAsync()
        {
            await RunTest("BuildArguments Emits Every Supported Captain Option", () =>
            {
                InspectableMuxRuntime runtime = CreateRuntime();
                Captain captain = new Captain("mux-captain", AgentRuntimeEnum.Mux)
                {
                    // maxTurns is part of the serialized Mux options contract. Use persisted JSON here
                    // so this regression still builds before the corresponding C# model property lands.
                    RuntimeOptionsJson = "{\"schemaVersion\":1,\"configDirectory\":\"C:/mux/config\",\"endpoint\":\"captain-prod\",\"baseUrl\":\"https://mux.example.com\",\"adapterType\":\"openai\",\"temperature\":0.2,\"maxTokens\":4096,\"maxTurns\":37,\"systemPromptPath\":\"C:/mux/prompts/system.txt\",\"approvalPolicy\":\"deny\"}"
                };

                List<string> args = runtime.Args("C:/worktree", "test prompt", "gpt-5.4-mini", "C:/logs/final.txt", captain);

                AssertEqual("print", args[0]);
                AssertTrue(args.Contains("--model"));
                AssertTrue(args.Contains("gpt-5.4-mini"));
                AssertTrue(args.Contains("-w"));
                AssertTrue(args.Contains("C:/worktree"));
                AssertFlagValue(args, "--config-dir", "C:/mux/config");
                AssertTrue(args.Contains("--output-format"));
                AssertTrue(args.Contains("jsonl"));
                AssertFlagValue(args, "--output-last-message", "C:/logs/final.txt");
                AssertFlagValue(args, "--endpoint", "captain-prod");
                AssertEqual("https://mux.example.com", runtime.AppliedEnvironmentValue(captain, "OPENAI_BASE_URL"), "the base URL reaches Mux through its supported environment input");
                AssertFlagValue(args, "--adapter-type", "openai");
                AssertFlagValue(args, "--temperature", "0.2");
                AssertFlagValue(args, "--max-tokens", "4096");
                AssertFlagValue(args, "--max-turns", "37");
                AssertFlagValue(args, "--system-prompt", "C:/mux/prompts/system.txt");
                AssertFlagValue(args, "--approval-policy", "deny");
                AssertFalse(args.Contains("--yolo"), "the explicit deny policy must not be combined with auto-approval");
            });

            await RunTest("BuildArguments Clamps The Per-Captain Mux Iteration Cap", () =>
            {
                InspectableMuxRuntime runtime = CreateRuntime();
                foreach (KeyValuePair<int, string> item in new List<KeyValuePair<int, string>>
                {
                    new KeyValuePair<int, string>(0, "1"),
                    new KeyValuePair<int, string>(101, "100")
                })
                {
                    Captain captain = new Captain("mux-cap-captain", AgentRuntimeEnum.Mux)
                    {
                        RuntimeOptionsJson = "{\"maxTurns\":" + item.Key.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}"
                    };

                    List<string> args = runtime.Args("C:/worktree", "test prompt", captain: captain);

                    AssertFlagValue(args, "--max-turns", item.Value);
                }
            });

            await RunTest("A Prompt Longer Than The Windows Command Line Limit Is Delivered On Stdin", () =>
            {
                // Windows caps a whole command line at 32,767 characters. `mux print` reads its prompt
                // from stdin only when no prompt argument is given, so the argument must be absent.
                string prompt = "Role: You are an Armada worker agent. Mission: " + new string('x', 40000);
                InspectableMuxRuntime runtime = CreateRuntime();
                List<string> args = runtime.Args("C:/worktree", prompt, "gpt-5.4-mini", "C:/logs/final.txt");
                AssertTrue(runtime.UsesPromptStdin(), "the prompt must reach Mux on stdin");
                AssertFalse(args.Any(arg => arg.Contains("Mission: ")), "no argument may carry the prompt");
                AssertTrue(String.Join(" ", args).Length < 8191, "the command line must stay inside the cmd.exe limit");
            });

            await RunTest("BuildArguments Defaults To Exec Mode", () =>
            {
                InspectableMuxRuntime runtime = CreateRuntime();
                Captain captain = new Captain("mux-captain", AgentRuntimeEnum.Mux)
                {
                    RuntimeOptionsJson = CaptainRuntimeOptions.Serialize(new MuxCaptainOptions
                    {
                        Endpoint = "captain-prod"
                    })
                };

                List<string> args = runtime.Args("C:/worktree", "test prompt", captain: captain);

                AssertTrue(args.Contains("--yolo"));
                AssertFalse(args.Contains("--approval-policy"));
                AssertFalse(args.Contains("--mode"));
            });

            await RunTest("BuildArguments RefusesUnsupportedPrintApprovalPolicy", () =>
            {
                InspectableMuxRuntime runtime = CreateRuntime();
                Captain captain = new Captain("mux-captain", AgentRuntimeEnum.Mux)
                {
                    RuntimeOptionsJson = CaptainRuntimeOptions.Serialize(new MuxCaptainOptions
                    {
                        ApprovalPolicy = "plan"
                    })
                };

                AssertThrows<InvalidOperationException>(() => runtime.Args("C:/worktree", "test prompt", captain: captain));
            });

            await RunTest("ExactProviderUsageIsPublishedButEstimatesAreIgnored", () =>
            {
                InspectableMuxRuntime runtime = CreateRuntime();
                RuntimeTokenUsage? captured = null;
                runtime.OnTokenUsageReceived += (_, usage) => captured = usage;
                runtime.FeedUsage(21, "{\"eventType\":\"llm_response\",\"usage\":{\"inputTokens\":100,\"outputTokens\":20}}");
                AssertNotNull(captured);
                AssertEqual(100L, captured!.InputTokens);
                AssertEqual(20L, captured.OutputTokens);

                captured = null;
                runtime.FeedUsage(21, "{\"eventType\":\"llm_response\",\"usage\":{\"input_tokens\":100,\"cache_read_tokens\":40,\"cache_write_tokens\":10,\"output_tokens\":20}}");
                AssertNotNull(captured);
                AssertEqual(TokenUsageRuleEnum.SeparateInputBuckets, captured!.UsageRule, "Mux usage is split into input buckets");
                AssertEqual(50L, captured.UncachedInputTokens, "Mux uncached input bucket");
                AssertEqual(40L, captured.CacheReadTokens, "Mux cache-read input bucket");
                AssertEqual(10L, captured.CacheWriteTokens, "Mux cache-write input bucket");
                AssertEqual(100L, captured.InputTokens, "Mux input is the sum of the three buckets");

                captured = null;
                runtime.FeedUsage(21, "{\"eventType\":\"run_completed\",\"finalEstimatedTokens\":999}");
                AssertNull(captured, "Mux estimates must never be recorded as authoritative usage");
            });

            await RunTest("A JSON Error Event Reaches The Mission Log", () =>
            {
                InspectableMuxRuntime runtime = CreateRuntime();
                string rendered = runtime.TransformLine("{\"type\":\"error\",\"message\":\"quota exceeded\"}");
                AssertContains("quota exceeded", rendered, "the provider's error text is kept");
                string nested = runtime.TransformLine("{\"type\":\"error\",\"error\":{\"message\":\"rate limited\"}}");
                AssertContains("rate limited", nested, "an error object's message is kept");
            });

            await RunTest("A Mux Error Event Keyed By eventType Reaches The Mission Log", () =>
            {
                InspectableMuxRuntime runtime = CreateRuntime();
                // The shape Mux emits: the event name is in eventType, not type.
                string line = "{\"contractVersion\":2,\"eventType\":\"error\",\"code\":\"llm_error\",\"errorCode\":\"llm_error\","
                    + "\"message\":\"LLM request failed with status 429: All eligible endpoints are at capacity.\"}";
                string rendered = runtime.TransformLine(line);
                AssertContains("status 429", rendered, "the provider's error text is kept");
                AssertContains("at capacity", rendered, "the whole message is kept");
                AssertTrue(ProviderQuotaLimitDetector.IsThrottleOrOverloadSignal(rendered), "the rendered record reads as a throttle, so the captain is benched");
            });

            await RunTest("ApplyEnvironment Maps BaseUrl And Sets No Config Variable", () =>
            {
                InspectableMuxRuntime runtime = CreateRuntime();
                Captain captain = new Captain("mux-captain", AgentRuntimeEnum.Mux)
                {
                    RuntimeOptionsJson = CaptainRuntimeOptions.Serialize(new MuxCaptainOptions
                    {
                        ConfigDirectory = "C:/mux/config",
                        BaseUrl = "https://example-provider/v1"
                    })
                };

                // The config directory reaches Mux only as --config-dir; Mux reads no MUX_CONFIG_ROOT variable.
                AssertNull(runtime.AppliedEnvironmentValue(captain, "MUX_CONFIG_ROOT"), "Mux reads no MUX_CONFIG_ROOT variable");
                AssertNull(runtime.AppliedEnvironmentValue(captain, MuxCommandBuilder.ConfigDirectoryEnvironmentVariable), "the runtime does not set the config directory variable");
                AssertEqual("https://example-provider/v1", runtime.AppliedEnvironmentValue(captain, "OPENAI_BASE_URL"));
            });

            await RunTest("A Mission Launch Loads Only Its Own MCP Config And Keeps The Captain Config Directory", async () =>
            {
                if (OperatingSystem.IsWindows()) return;

                foreach (string? configDirectory in new[] { "/captain/mux-config", null })
                {
                    string label = configDirectory == null ? "without a captain config directory" : "with a captain config directory";
                    string scratch = Path.Combine(Path.GetTempPath(), "armada_mux_launch_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(scratch);
                    try
                    {
                        MuxLaunch launch = await LaunchWithMissionPlanAsync(scratch, configDirectory).ConfigureAwait(false);
                        string scopedMcpConfig = Path.Combine(launch.ScopedDirectory, MuxCommandBuilder.ScopedMcpConfigFileName);

                        AssertEqual("print", launch.Arguments[0], label + ": single-shot print run");
                        AssertEqual(scopedMcpConfig, EffectiveMcpConfig(launch.Arguments), label + ": Mux loads the per-launch MCP config");
                        AssertTrue(launch.Arguments.Contains(MuxCommandBuilder.StrictMcpConfigFlag), label + ": the config directory's mcp-servers.json is ignored");
                        string? expectedConfigDirectory = configDirectory ?? System.Environment.GetEnvironmentVariable(MuxCommandBuilder.ConfigDirectoryEnvironmentVariable);
                        AssertEqual(expectedConfigDirectory, EffectiveConfigDirectory(launch.Arguments, launch.Environment), label + ": the captain's own config directory (or ~/.mux) still selects its endpoints");
                        AssertFalse(launch.Environment.ContainsKey("MUX_CONFIG_ROOT"), label + ": no MUX_CONFIG_ROOT");

                        string mcpConfig = File.ReadAllText(EffectiveMcpConfig(launch.Arguments)!);
                        AssertContains("\"name\": \"armada\"", mcpConfig, label + ": the per-launch config names the Armada server");
                        AssertContains("${" + McpLaunchCredential.EnvironmentVariable + "}", mcpConfig, label + ": the config references the launch credential by name");
                        AssertFalse(mcpConfig.Contains(MissionCredentialValue, StringComparison.Ordinal), label + ": the credential value is never written into the config");
                        AssertEqual(MissionCredentialValue, launch.Environment[McpLaunchCredential.EnvironmentVariable], label + ": the launch carries this mission's own credential");
                    }
                    finally
                    {
                        try { Directory.Delete(scratch, true); } catch { }
                    }
                }
            });

            await RunTest("A Mission Launch Forwards Advanced Captain Options To The Real Process", async () =>
            {
                if (OperatingSystem.IsWindows()) return;

                string scratch = Path.Combine(Path.GetTempPath(), "armada_mux_options_launch_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(scratch);
                try
                {
                    const string baseUrl = "https://mux-provider.example/v1";
                    MuxLaunch launch = await LaunchWithMissionPlanAsync(scratch, null, new MuxCaptainOptions
                    {
                        ConfigDirectory = "/captain/mux-config",
                        MaxTurns = 17,
                        ApprovalPolicy = "deny",
                        BaseUrl = baseUrl
                    }).ConfigureAwait(false);

                    AssertEqual("print", launch.Arguments[0], "single-shot print run");
                    AssertFlagValue(launch.Arguments, "--max-turns", "17");
                    AssertFlagValue(launch.Arguments, "--approval-policy", "deny");
                    AssertFalse(launch.Arguments.Contains("--yolo"), "an explicit deny approval policy does not also enable --yolo");
                    AssertEqual("/captain/mux-config", EffectiveConfigDirectory(launch.Arguments, launch.Environment),
                        "the captain config directory reaches the launched process");
                    AssertEqual(baseUrl, launch.Environment["OPENAI_BASE_URL"], "the base URL reaches the launched process environment");
                }
                finally
                {
                    try { Directory.Delete(scratch, true); } catch { }
                }
            });

            await RunTest("A Final Message Mux Wrote Itself Has Leaked Reasoning Removed", async () =>
            {
                if (OperatingSystem.IsWindows()) return;

                string scratch = Path.Combine(Path.GetTempPath(), "armada_mux_reasoning_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(scratch);
                try
                {
                    // The stand-in writes --output-last-message itself, as mux does on a clean exit.
                    string stub = Path.Combine(scratch, "mux-stub.sh");
                    File.WriteAllText(stub,
                        "#!/bin/sh\n"
                        + "cat >/dev/null\n"
                        + "out=\"\"\n"
                        + "while [ $# -gt 0 ]; do\n"
                        + "  if [ \"$1\" = \"--output-last-message\" ]; then out=\"$2\"; fi\n"
                        + "  shift\n"
                        + "done\n"
                        + "printf '<think>\\nplan the edit\\n</think>\\n\\nDone.\\n[ARMADA:RESULT] COMPLETE\\n' > \"$out\"\n"
                        + "exit 0\n",
                        new System.Text.UTF8Encoding(false));
                    File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

                    InspectableMuxRuntime runtime = CreateRuntime();
                    runtime.ExecutablePath = stub;
                    string finalPath = Path.Combine(scratch, "final.txt");
                    int? exitCode = await FinalReplyProcessTestHelper.StartAndWaitAsync(runtime, scratch, finalPath).ConfigureAwait(false);

                    AssertEqual((int?)0, exitCode, "the stand-in exits cleanly");
                    AssertEqual("Done.\n[ARMADA:RESULT] COMPLETE", File.ReadAllText(finalPath), "the think block is removed from the file mux wrote");
                }
                finally
                {
                    try { Directory.Delete(scratch, true); } catch { }
                }
            });
        }
    }
}
