namespace Armada.Test.Runtimes.Suites
{
    using System.Diagnostics;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Harbor;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Runtimes;
    using Armada.Test.Common;
    using SyslogLogging;

    public class BaseAgentRuntimeTests : TestSuite
    {
        public override string Name => "Base Agent Runtime Tests";

        private LoggingModule CreateLogging()
        {
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            return logging;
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

        // Builds the arguments a real runtime adapter would launch with, without starting a process.
        private async Task<List<string>> LaunchArgumentsAsync(AgentRuntimeEnum runtime, NativeToolAccessEnum access, Captain? captain = null, OpenCodeServerSettings? openCode = null)
        {
            AgentRuntimeFactory factory = new AgentRuntimeFactory(CreateLogging(), openCode);
            BaseAgentRuntime adapter = factory.CreateLaunchPlanAdapter(runtime);
            adapter.NativeToolAccess = access;
            ArgumentCapturingHarborHost host = new ArgumentCapturingHarborHost();
            await adapter.StartOnHarborAsync(host, new HarborProcessLaunch { WorkingDirectory = "/runner/work" }, "prompt", captain: captain).ConfigureAwait(false);
            return host.Arguments;
        }

        private string ValueAfter(List<string> args, string flag)
        {
            int index = args.IndexOf(flag);
            AssertTrue(index >= 0 && index + 1 < args.Count, flag + " must be present and carry a value");
            return args[index + 1];
        }

        private static bool WaitForProcessExit(int pid, TimeSpan within)
        {
            DateTime deadline = DateTime.UtcNow + within;
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    using (Process process = Process.GetProcessById(pid))
                    {
                        if (process.HasExited) return true;
                    }
                }
                catch (ArgumentException)
                {
                    return true;
                }
                catch (InvalidOperationException)
                {
                    return true;
                }

                Thread.Sleep(100);
            }

            return false;
        }

        private static async Task<int> ReadJobPidAsync(string path)
        {
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    if (File.Exists(path) && Int32.TryParse(File.ReadAllText(path).Trim(), out int pid) && pid > 0) return pid;
                }
                catch (IOException)
                {
                    // Still being written.
                }

                await Task.Delay(50).ConfigureAwait(false);
            }

            return 0;
        }

        private static void KillQuietly(int pid)
        {
            try
            {
                using (Process process = Process.GetProcessById(pid))
                {
                    process.Kill();
                }
            }
            catch (Exception)
            {
                // Already gone.
            }
        }

        // Emits `sentinel` on stderr WITHOUT the full sentinel string appearing in the
        // command arguments. StartAsync echoes the joined args into the log-file header,
        // so a literal sentinel in the args would show up regardless of stderr gating.
        // Splitting it and concatenating in the shell keeps the joined string off the args.
        /// <summary>
        /// Completes when the runtime has handled the agent's exit: output drained, exit records and any final
        /// message written, and the log file closed. Subscribe before the launch so a fast exit is not missed.
        /// </summary>
        private static Task WatchExitAsync(TestAgentRuntime runtime)
        {
            TaskCompletionSource exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            runtime.OnProcessExited += (pid, code) => exited.TrySetResult();
            return exited.Task;
        }

        private async Task AwaitExitHandledAsync(Task exited)
        {
            Task finished = await Task.WhenAny(exited, Task.Delay(TimeSpan.FromSeconds(30))).ConfigureAwait(false);
            AssertTrue(ReferenceEquals(finished, exited), "the agent exited and the runtime finished handling the exit within 30 seconds");
        }

        private void ConfigureStderrEmitter(TestAgentRuntime runtime, string sentinel)
        {
            int mid = sentinel.Length / 2;
            string left = sentinel.Substring(0, mid);
            string right = sentinel.Substring(mid);

            if (OperatingSystem.IsWindows())
            {
                runtime.CommandOverride = "powershell";
                runtime.ArgsOverride = new List<string>
                {
                    "-Command",
                    "[Console]::Error.WriteLine('" + left + "' + '" + right + "')"
                };
            }
            else
            {
                runtime.CommandOverride = "bash";
                runtime.ArgsOverride = new List<string>
                {
                    "-lc",
                    "printf '%s%s\\n' '" + left + "' '" + right + "' 1>&2"
                };
            }
        }

        /// <summary>Isolated public-launch fixture: only its private mission-log descriptor is redirected to a failing device.</summary>
        internal static async Task<int> RunLogIoFixtureAsync(string mode, string root)
        {
            if (mode != "stdout" && mode != "stderr" && mode != "exit-record" && mode != "normal" && mode != "stdout-provider") return 2;
            string log = Path.Combine(root, "agent.log");
            string reply = Path.Combine(root, "reply.txt");
            if (mode == "stdout-provider") File.WriteAllText(reply, "provider-owned reply");
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            LogIoFixtureRuntime runtime = new LogIoFixtureRuntime(logging, mode);
            TaskCompletionSource<int?> exited = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
            int markers = 0, exits = 0;
            runtime.OnOutputReceived += (_, text) =>
            {
                if (text.Contains("[ARMADA:LOG_CAPTURE_FAILED]", StringComparison.Ordinal)) Interlocked.Increment(ref markers);
            };
            bool injected = false;
            string? injectionError = null;
            runtime.OnProcessStarted += _ =>
            {
                runtime.SeedReply();
                if (mode == "normal") return;
                try { RedirectPrivateLogToFullDevice(log); injected = true; }
                catch (Exception ex) { injectionError = ex.GetType().Name + ": " + ex.Message; }
            };
            runtime.OnProcessExited += (_, code) => { Interlocked.Increment(ref exits); exited.TrySetResult(code); };
            int pid = await runtime.StartAsync(root, "small prompt", finalMessageFilePath: reply, logFilePath: log).ConfigureAwait(false);
            try
            {
                int? code = await exited.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                bool artifact = File.Exists(reply);
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { mode, code, markers, exits, injected, injectionError, successArtifact = artifact }));
                if (mode == "normal")
                    return code == 0 && markers == 0 && exits == 1 && artifact
                        && File.ReadAllText(reply) == "captured successful reply"
                        && File.ReadAllText(log).Contains("=== Final message ===", StringComparison.Ordinal) ? 0 : 1;
                bool preservedProvider = mode == "stdout-provider" && artifact && File.ReadAllText(reply) == "provider-owned reply";
                return injected && injectionError == null && code.HasValue && code.Value != 0 && markers == 1 && exits == 1
                    && (mode == "stdout-provider" ? preservedProvider : !artifact) ? 0 : 1;
            }
            finally
            {
                if (!exited.Task.IsCompleted) await runtime.StopAsync(pid).ConfigureAwait(false);
            }
        }

        private static void RedirectPrivateLogToFullDevice(string log)
        {
            if (!OperatingSystem.IsLinux() || new FileInfo(log).Length == 0)
                throw new InvalidOperationException("The private launch header must exist before fault injection.");
            List<int> descriptors = new List<int>();
            foreach (string path in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
            {
                if (!Int32.TryParse(Path.GetFileName(path), out int descriptor) || descriptor < 3) continue;
                try
                {
                    if (File.ResolveLinkTarget(path, false)?.FullName == Path.GetFullPath(log)) descriptors.Add(descriptor);
                }
                catch (IOException) { }
            }
            if (descriptors.Count != 1) throw new InvalidOperationException("Expected one descriptor for the private mission log.");
            // Replace only this isolated child's verified log descriptor, after the normal header.
            // /dev/full supplies ENOSPC without filling a filesystem or changing any device.
            using Microsoft.Win32.SafeHandles.SafeFileHandle full = File.OpenHandle("/dev/full", FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            if (dup2(full.DangerousGetHandle().ToInt32(), descriptors[0]) != descriptors[0])
                throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastPInvokeError());
        }

        [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
        private static extern int dup2(int source, int target);

        private sealed class LogIoFixtureRuntime : TestAgentRuntime
        {
            private readonly string _Mode;
            public LogIoFixtureRuntime(LoggingModule logging, string mode) : base(logging)
            {
                _Mode = mode;
                CommandOverride = "/bin/sh";
                RedirectStdinOverride = false;
                WriteStderrToLogFileOverride = mode != "normal";
                ArgsOverride = new List<string> { "-c", mode == "exit-record" ? "true"
                    : mode == "normal" ? "printf 'okay\\n'" : "printf '%4096s\\n' x" + (mode == "stderr" ? " >&2" : "") };
            }
            public void SeedReply() => SetFinalReply("captured successful reply");
            protected override IEnumerable<string> BuildProcessExitRecords()
                => _Mode == "exit-record" ? new[] { new string('x', 4096) } : Array.Empty<string>();
        }

        protected override async Task RunTestsAsync()
        {
            if (!OperatingSystem.IsLinux())
                SkipTest("Log persistence errors stay local and prevent a successful captain outcome", "the isolated file-descriptor failure fixture requires Linux");
            else await RunTest("Log persistence errors stay local and prevent a successful captain outcome", async () =>
            {
                List<string> failures = new List<string>();
                foreach (string mode in new[] { "stdout", "stderr", "exit-record", "normal", "stdout-provider" })
                {
                    string root = Path.Combine(Path.GetTempPath(), "armada_log_io_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(root);
                    try
                    {
                        ProcessStartInfo start = new ProcessStartInfo("bash")
                        {
                            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
                        };
                        foreach (string argument in new[] { "-c", "ulimit -c 0; exec \"$@\"", "--", "dotnet", typeof(BaseAgentRuntimeTests).Assembly.Location, "--log-io-fixture", mode, root })
                            start.ArgumentList.Add(argument);
                        start.Environment["DOTNET_DbgEnableMiniDump"] = "0";
                        using Process process = Process.Start(start)!;
                        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                        Task<string> stderr = process.StandardError.ReadToEndAsync();
                        using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException)
                        {
                            process.Kill(entireProcessTree: true);
                            await process.WaitForExitAsync().ConfigureAwait(false);
                            failures.Add(mode + ": fixture timed out");
                        }
                        string result = await stdout.ConfigureAwait(false);
                        string error = await stderr.ConfigureAwait(false);
                        if (process.ExitCode != 0)
                            failures.Add(mode + ": host exit " + process.ExitCode + "; " + result + "; " + error.Substring(Math.Max(0, error.Length - 3000)));
                    }
                    finally { Directory.Delete(root, true); }
                }
                AssertTrue(failures.Count == 0, String.Join("\n", failures));
            });

            await RunTest("StartAsync_ProcessStartInfo_SetsMsBuildNoNodeReuseEnvironment", async () =>
            {
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                runtime.CaptureStartInfoAndThrow = true;
                Dictionary<string, string> environment = new Dictionary<string, string>
                {
                    ["MSBUILDDISABLENODEREUSE"] = "caller-value",
                    ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "caller-value",
                    ["UseSharedCompilation"] = "caller-value",
                    ["ARMADA_TEST_CALLER_ENVIRONMENT"] = "caller-preserved"
                };

                await AssertThrowsAsync<InvalidOperationException>(() =>
                    runtime.StartAsync(Path.GetTempPath(), "test prompt", environment: environment));

                AssertTrue(runtime.CapturedStartInfo != null, "Expected StartAsync to expose ProcessStartInfo before launch");
                ProcessStartInfo startInfo = runtime.CapturedStartInfo!;

                AssertEqual("1", startInfo.Environment["MSBUILDDISABLENODEREUSE"]);
                AssertEqual("0", startInfo.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"]);
                AssertEqual("false", startInfo.Environment["UseSharedCompilation"]);
                AssertEqual("caller-preserved", startInfo.Environment["ARMADA_TEST_CALLER_ENVIRONMENT"]);
                AssertEqual("1", startInfo.Environment["TEST_AGENT_RUNTIME_ENVIRONMENT_APPLIED"]);
            });

            await RunTest("StartAsync_AppliesCaptainLaunchIsolationPlan", async () =>
            {
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                runtime.CaptureStartInfoAndThrow = true;
                CaptainLaunchIsolationPlan plan = new CaptainLaunchIsolationPlan();
                plan.ExtraArguments.Add("--mcp-config");
                plan.ExtraArguments.Add(Path.Combine(Path.GetTempPath(), "armada-mcp.json"));
                plan.EnvironmentOverrides["ARMADA_TEST_SCOPED_CONFIG"] = "enabled";

                await AssertThrowsAsync<InvalidOperationException>(() =>
                    runtime.StartAsync(Path.GetTempPath(), "test prompt", isolationPlan: plan));

                AssertTrue(runtime.CapturedStartInfo != null, "Expected StartAsync to expose ProcessStartInfo before launch");
                ProcessStartInfo startInfo = runtime.CapturedStartInfo!;
                AssertTrue(startInfo.ArgumentList.Contains("--mcp-config"), "Expected launch-scoped MCP argument");
                AssertEqual("enabled", startInfo.Environment["ARMADA_TEST_SCOPED_CONFIG"]);
            });

            await RunTest("StartAsync_ReadOnlyPlan_RefusesARuntimeThatCannotExpressReadOnly", async () =>
            {
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                runtime.CaptureStartInfoAndThrow = true;
                CaptainLaunchIsolationPlan plan = new CaptainLaunchIsolationPlan { NativeToolAccess = NativeToolAccessEnum.ReadOnly };

                string refusal = String.Empty;
                try
                {
                    await runtime.StartAsync(Path.GetTempPath(), "test prompt", isolationPlan: plan);
                }
                catch (InvalidOperationException ex)
                {
                    refusal = ex.Message;
                }

                AssertContains("TestRuntime cannot restrict its native tools to read-only", refusal, "the refusal names the runtime and the reason");
                AssertTrue(runtime.CapturedStartInfo == null, "A refused read-only launch must not reach process start");
                AssertTrue(runtime.AccessSeenByBuildArguments == null, "A refused read-only launch must not build permissive arguments");

                runtime.ReadOnlySupportedOverride = true;
                await AssertThrowsAsync<InvalidOperationException>(() =>
                    runtime.StartAsync(Path.GetTempPath(), "test prompt", isolationPlan: plan));
                AssertTrue(runtime.CapturedStartInfo != null, "The same launch proceeds once the runtime can express read-only");
                AssertEqual(NativeToolAccessEnum.ReadOnly, runtime.AccessSeenByBuildArguments, "The runtime builds its arguments with the plan's access");
            });

            await RunTest("StartAsync_PlanWithoutRestriction_KeepsTheRuntimeUnrestricted", async () =>
            {
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                runtime.CaptureStartInfoAndThrow = true;

                await AssertThrowsAsync<InvalidOperationException>(() =>
                    runtime.StartAsync(Path.GetTempPath(), "test prompt", isolationPlan: new CaptainLaunchIsolationPlan()));

                AssertEqual(NativeToolAccessEnum.Unrestricted, runtime.AccessSeenByBuildArguments, "A mission plan never restricts native tools");
                AssertTrue(runtime.CapturedStartInfo != null, "A runtime that cannot express read-only still launches for a mission");
            });

            await RunTest("ReadOnlyLaunch_RestrictsNativeToolsForEveryRuntime_AndMissionLaunchKeepsItsDefaults", async () =>
            {
                Captain muxAuto = new Captain("mux-auto", AgentRuntimeEnum.Mux)
                {
                    RuntimeOptionsJson = CaptainRuntimeOptions.Serialize(new MuxCaptainOptions { ApprovalPolicy = "auto" })
                };
                OpenCodeServerSettings openCode = new OpenCodeServerSettings { CaptainAgent = "captain-build" };

                foreach (AgentRuntimeEnum runtime in Enum.GetValues<AgentRuntimeEnum>())
                {
                    string label = runtime.ToString();
                    Captain? captain = runtime == AgentRuntimeEnum.Mux ? muxAuto : null;
                    if (runtime == AgentRuntimeEnum.ApiEndpoint || runtime == AgentRuntimeEnum.Custom || runtime == AgentRuntimeEnum.Antigravity)
                    {
                        await AssertThrowsAsync<InvalidOperationException>(() =>
                            LaunchArgumentsAsync(runtime, NativeToolAccessEnum.ReadOnly, captain, openCode));
                        continue;
                    }

                    List<string> readOnly = await LaunchArgumentsAsync(runtime, NativeToolAccessEnum.ReadOnly, captain, openCode);
                    List<string> mission = await LaunchArgumentsAsync(runtime, NativeToolAccessEnum.Unrestricted, captain, openCode);
                    AssertFalse(readOnly.Contains("--dangerously-skip-permissions") || readOnly.Contains("--dangerously-bypass-approvals-and-sandbox")
                        || readOnly.Contains("--full-auto") || readOnly.Contains("--yolo") || readOnly.Contains("--force"),
                        label + ": a read-only launch carries no permission bypass: " + String.Join(" ", readOnly));

                    switch (runtime)
                    {
                        case AgentRuntimeEnum.ClaudeCode:
                            AssertEqual("Read,Grep,Glob", ValueAfter(readOnly, "--tools"), label + ": only read-only native tools are offered");
                            AssertContains("mcp__armada", ValueAfter(readOnly, "--allowedTools"), label + ": the scoped Armada MCP server stays callable");
                            foreach (string denied in new[] { "Bash", "Edit", "Write" })
                                AssertTrue(readOnly.Contains(denied), label + ": " + denied + " is refused by name");
                            AssertTrue(mission.Contains("--dangerously-skip-permissions"), label + ": a mission launch keeps its permission bypass");
                            AssertFalse(mission.Contains("--tools"), label + ": a mission launch keeps every native tool");
                            break;
                        case AgentRuntimeEnum.Codex:
                            AssertEqual("read-only", ValueAfter(readOnly, "--sandbox"), label + ": the sandbox is read-only");
                            AssertTrue(readOnly.Contains("features.shell_tool=false"), label + ": the shell tool is off");
                            AssertTrue(mission.Contains("--dangerously-bypass-approvals-and-sandbox") || mission.Contains("--full-auto"), label + ": a mission launch keeps its automatic approvals");
                            AssertFalse(mission.Contains("--sandbox"), label + ": a mission launch selects no explicit sandbox");
                            break;
                        case AgentRuntimeEnum.Gemini:
                            AssertEqual("plan", ValueAfter(readOnly, "--approval-mode"), label + ": plan mode offers read-only tools");
                            AssertEqual("yolo", ValueAfter(mission, "--approval-mode"), label + ": a mission launch keeps its approval mode");
                            break;
                        case AgentRuntimeEnum.Cursor:
                            AssertEqual("ask", ValueAfter(readOnly, "--mode"), label + ": ask mode is read-only");
                            AssertTrue(mission.Contains("--force"), label + ": a mission launch keeps force");
                            AssertFalse(mission.Contains("--mode"), label + ": a mission launch selects no read-only mode");
                            break;
                        case AgentRuntimeEnum.OpenCode:
                            AssertEqual("plan", ValueAfter(readOnly, "--agent"), label + ": the plan agent is read-only, whatever agent missions use");
                            AssertTrue(mission.Contains("--dangerously-skip-permissions"), label + ": a mission launch keeps its permission bypass");
                            AssertEqual("captain-build", ValueAfter(mission, "--agent"), label + ": a mission launch keeps the configured agent");
                            break;
                        case AgentRuntimeEnum.Mux:
                            AssertEqual("deny", ValueAfter(readOnly, "--approval-policy"), label + ": the captain's own auto policy does not widen a read-only launch");
                            AssertEqual("auto", ValueAfter(mission, "--approval-policy"), label + ": a mission launch keeps the captain's policy");
                            break;
                        default:
                            AssertTrue(false, label + ": a new CLI runtime needs a read-only mapping in this table");
                            break;
                    }
                }
            });

            // Agent CLIs and the builds they run leave files in the temporary directory; one CLI unpacks a
            // native library of several megabytes there on every run. Each launch gets its own directory,
            // and it is removed when the agent exits.
            if (OperatingSystem.IsWindows())
            {
                SkipTest("A Launch Gets Its Own Temporary Directory And It Is Removed On Exit", "the stand-in process is a POSIX shell");
            }
            else await RunTest("A Launch Gets Its Own Temporary Directory And It Is Removed On Exit", async () =>
            {
                string workDir = Path.Combine(Path.GetTempPath(), "armada_launch_tmp_test_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workDir);
                try
                {
                    TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                    runtime.RedirectStdinOverride = false;
                    runtime.CommandOverride = "/bin/sh";
                    runtime.ArgsOverride = new List<string> { "-c", "printf '%s' \"$TMPDIR\" > tmpdir.txt; printf x > \"$TMPDIR/leftover.so\"" };
                    TaskCompletionSource<bool> exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    runtime.OnProcessExited += (pid, code) => exited.TrySetResult(true);

                    await runtime.StartAsync(workDir, "test prompt");
                    Task finished = await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(30)));
                    AssertTrue(finished == exited.Task, "the stand-in agent exits");

                    string launchTemp = File.ReadAllText(Path.Combine(workDir, "tmpdir.txt"));
                    AssertFalse(String.IsNullOrEmpty(launchTemp), "the agent receives a TMPDIR");
                    AssertFalse(String.Equals(launchTemp.TrimEnd('/'), Path.GetTempPath().TrimEnd('/'), StringComparison.Ordinal),
                        "the TMPDIR is the launch's own directory, not the shared one");
                    AssertFalse(Directory.Exists(launchTemp), "the launch's temporary directory and what the agent left in it are removed on exit");
                }
                finally
                {
                    try { Directory.Delete(workDir, true); } catch { }
                }
            });

            if (OperatingSystem.IsWindows())
            {
                SkipTest("A Caller-Supplied Temporary Directory Is Kept", "the stand-in process is a POSIX shell");
            }
            else await RunTest("A Caller-Supplied Temporary Directory Is Kept", async () =>
            {
                string workDir = Path.Combine(Path.GetTempPath(), "armada_launch_tmp_test_" + Guid.NewGuid().ToString("N"));
                string supplied = Path.Combine(workDir, "caller-tmp");
                Directory.CreateDirectory(supplied);
                try
                {
                    TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                    runtime.RedirectStdinOverride = false;
                    runtime.CommandOverride = "/bin/sh";
                    runtime.ArgsOverride = new List<string> { "-c", "printf '%s' \"$TMPDIR\" > tmpdir.txt" };
                    TaskCompletionSource<bool> exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    runtime.OnProcessExited += (pid, code) => exited.TrySetResult(true);

                    await runtime.StartAsync(workDir, "test prompt", environment: new Dictionary<string, string> { ["TMPDIR"] = supplied });
                    Task finished = await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(30)));
                    AssertTrue(finished == exited.Task, "the stand-in agent exits");

                    AssertEqual(supplied, File.ReadAllText(Path.Combine(workDir, "tmpdir.txt")), "the caller's TMPDIR reaches the agent");
                    AssertTrue(Directory.Exists(supplied), "a directory the caller supplied is never removed");
                }
                finally
                {
                    try { Directory.Delete(workDir, true); } catch { }
                }
            });

            if (OperatingSystem.IsWindows())
            {
                SkipTest("Stop And Liveness Refuse A Process Whose Start Time Differs From The Recorded Launch", "the stand-in process is a POSIX sleep");
            }
            else await RunTest("Stop And Liveness Refuse A Process Whose Start Time Differs From The Recorded Launch", async () =>
            {
                // A recorded launch with this identifier started an hour earlier, so the live process holding the
                // identifier now is a different one: the operating system reused the number.
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                using (Process stranger = Process.Start(new ProcessStartInfo("sleep", "30") { UseShellExecute = false })!)
                {
                    try
                    {
                        DateTime actualStartUtc = stranger.StartTime.ToUniversalTime();
                        Armada.Core.ProcessSupervisor.RecordLaunchedProcess(stranger.Id, actualStartUtc.AddHours(-1));

                        AssertFalse(await runtime.IsRunningAsync(stranger.Id), "a reused identifier does not read as the launched agent");
                        AssertFalse(Armada.Core.ProcessSupervisor.IsTrackedProcessAlive(stranger.Id), "the health checks' liveness lookup does not read a reused identifier as alive");
                        Armada.Core.Models.AgentStopResult refused = await runtime.StopAsync(stranger.Id);
                        AssertFalse(stranger.WaitForExit(500), "stop must not kill a process that is not the recorded launch");
                        AssertEqual(Armada.Core.Enums.AgentStopOutcomeEnum.Refused, refused.Outcome, "a stop that left the process running reports a refusal");
                        AssertEqual(Armada.Core.Models.AgentStopResult.IdentifierReusedReason, refused.Reason, "the refusal names the reused identifier");

                        Armada.Core.ProcessSupervisor.RecordLaunchedProcess(stranger.Id, actualStartUtc);
                        AssertTrue(await runtime.IsRunningAsync(stranger.Id), "the recorded launch reads as running");
                        AssertTrue(Armada.Core.ProcessSupervisor.IsTrackedProcessAlive(stranger.Id), "the health checks read the recorded launch as alive");
                        Armada.Core.Models.AgentStopResult stopped = await runtime.StopAsync(stranger.Id);
                        AssertTrue(stranger.WaitForExit(5000), "stop kills the process whose start time matches the recorded launch");
                        AssertEqual(Armada.Core.Enums.AgentStopOutcomeEnum.Stopped, stopped.Outcome, "a verified stop reports stopped");
                    }
                    finally
                    {
                        try { stranger.Kill(); } catch (InvalidOperationException) { }
                    }
                }
            });

            if (OperatingSystem.IsWindows())
            {
                SkipTest("Stop Leaves Alone A Live Process With No Recorded Launch", "the stand-in process is a POSIX sleep");
            }
            else await RunTest("Stop Leaves Alone A Live Process With No Recorded Launch", async () =>
            {
                // Nothing proves this process is one the runtime launched (the record is lost when the admiral
                // process restarts), so a stop must not kill it; it still reads as running.
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                using (Process stranger = Process.Start(new ProcessStartInfo("sleep", "30") { UseShellExecute = false })!)
                {
                    try
                    {
                        AssertEqual(Armada.Core.Enums.LaunchedProcessIdentityEnum.Unverified, Armada.Core.ProcessSupervisor.ProbeLaunchedProcess(stranger.Id), "a live process with no recorded launch is unverified");
                        AssertTrue(await runtime.IsRunningAsync(stranger.Id), "an unverified process reads as running");
                        Armada.Core.Models.AgentStopResult refused = await runtime.StopAsync(stranger.Id);
                        AssertFalse(stranger.WaitForExit(500), "stop must not kill a process whose launch identity is unknown");
                        AssertEqual(Armada.Core.Enums.AgentStopOutcomeEnum.Refused, refused.Outcome, "the stop is reported as refused, not stopped");
                        AssertEqual(Armada.Core.Models.AgentStopResult.IdentityUnverifiedReason, refused.Reason, "the refusal names the unverified identity");
                    }
                    finally
                    {
                        try { stranger.Kill(); } catch (InvalidOperationException) { }
                    }
                }
            });

            if (OperatingSystem.IsWindows())
            {
                SkipTest("Stop After An Admiral Restart Kills The Agent Verified By Its Stored Start Time", "the stand-in agent is a POSIX sleep");
            }
            else await RunTest("Stop After An Admiral Restart Kills The Agent Verified By Its Stored Start Time", async () =>
            {
                string databasePath = Path.Combine(Path.GetTempPath(), "armada_launch_identity_" + Guid.NewGuid().ToString("N") + ".db");
                string connectionString = "Data Source=" + databasePath + ";Pooling=False";
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                runtime.CommandOverride = "sleep";
                runtime.ArgsOverride = new List<string> { "30" };
                int pid = 0;
                try
                {
                    pid = await runtime.StartAsync(Path.GetTempPath(), "test prompt");
                    DateTime? recordedStartUtc = Armada.Core.ProcessSupervisor.GetRecordedLaunchStartUtc(pid);
                    AssertTrue(recordedStartUtc.HasValue, "the launch records the agent's start time");

                    // The admiral stores the launch identity next to the process identifier on the captain record.
                    using (Armada.Core.Database.Sqlite.SqliteDatabaseDriver database = new Armada.Core.Database.Sqlite.SqliteDatabaseDriver(connectionString, CreateLogging()))
                    {
                        await database.InitializeAsync();
                        Armada.Core.Models.Captain captain = new Armada.Core.Models.Captain("restart-captain", Armada.Core.Enums.AgentRuntimeEnum.ClaudeCode);
                        captain.ProcessId = pid;
                        captain.ProcessStartedUtc = recordedStartUtc;
                        await database.Captains.CreateAsync(captain);
                    }

                    // A restart leaves no in-memory launch record: the agent is unverified and a stop refuses it.
                    Armada.Core.ProcessSupervisor.ForgetLaunchedProcess(pid);
                    Armada.Core.Models.AgentStopResult beforeRestore = await runtime.StopAsync(pid);
                    AssertEqual(Armada.Core.Enums.AgentStopOutcomeEnum.Refused, beforeRestore.Outcome, "without its stored identity the agent is not stopped");
                    AssertFalse(WaitForProcessExit(pid, TimeSpan.FromMilliseconds(300)), "the refused stop leaves the agent running");

                    // The new admiral process restores the stored identity from a freshly opened database.
                    using (Armada.Core.Database.Sqlite.SqliteDatabaseDriver reopened = new Armada.Core.Database.Sqlite.SqliteDatabaseDriver(connectionString, CreateLogging()))
                    {
                        await reopened.InitializeAsync();
                        Armada.Core.Services.ProcessLaunchIdentityRestoreResult restored = await Armada.Core.Services.ProcessLaunchIdentityRestore.RestoreAsync(reopened);
                        AssertEqual(1, restored.Restored, "the stored captain identity is restored");
                    }

                    AssertEqual(Armada.Core.Enums.LaunchedProcessIdentityEnum.Verified, Armada.Core.ProcessSupervisor.ProbeLaunchedProcess(pid), "the pre-restart agent is verified by its stored start time");
                    Armada.Core.Models.AgentStopResult afterRestore = await runtime.StopAsync(pid);
                    AssertEqual(Armada.Core.Enums.AgentStopOutcomeEnum.Stopped, afterRestore.Outcome, "the verified agent is stopped");
                    AssertTrue(WaitForProcessExit(pid, TimeSpan.FromSeconds(5)), "the pre-restart agent is gone after the stop");
                }
                finally
                {
                    if (pid > 0) KillQuietly(pid);
                    try { File.Delete(databasePath); } catch (IOException) { }
                }
            });

            await RunTest("ReasoningText Strip Removes Complete Blocks, A Bare Close Prefix And An Unclosed Leading Block", () =>
            {
                AssertEqual("Done.\n[ARMADA:RESULT] COMPLETE", ReasoningText.Strip("<think>\nplan the edit\n</think>\n\nDone.\n[ARMADA:RESULT] COMPLETE"));
                AssertEqual("Done.", ReasoningText.Strip("<think type=\"x\">a</think>Done."));
                AssertEqual("[ARMADA:VERDICT] PASS", ReasoningText.Strip("I should check the tests first.\nThey pass.</think>\n\n[ARMADA:VERDICT] PASS"));
                AssertEqual("Answer", ReasoningText.Strip("reasoning\n</think>\nAnswer"));
                AssertEqual(String.Empty, ReasoningText.Strip("  <think>\nstill thinking when the output was cut"));
                AssertTrue(ReasoningText.HasReasoning("<think>x</think>y"), "a think block is reasoning");
                return Task.CompletedTask;
            });

            await RunTest("ReasoningText Strip Leaves Plain Text, Quoted Tags And Longer Tag Names", () =>
            {
                string plain = "Changed the parser.\n[ARMADA:RESULT] COMPLETE\n";
                AssertEqual(plain, ReasoningText.Strip(plain));
                string quoted = "The parser now handles `</think>` at the end of a line.\nDone.";
                AssertEqual(quoted, ReasoningText.Strip(quoted));
                string inline = "A bare </think> tag mid-line is kept, so is the rest.";
                AssertEqual(inline, ReasoningText.Strip(inline));
                string longer = "<thinking>not a think tag</thinking>\nDone.";
                AssertEqual(longer, ReasoningText.Strip(longer));
                AssertEqual(String.Empty, ReasoningText.Strip(null));
                AssertFalse(ReasoningText.HasReasoning(plain), "plain text carries no reasoning");
                return Task.CompletedTask;
            });

            await RunTest("StripReasoningFromFinalMessageFile Cleans A CLI-Written File And Leaves Clean Or Reasoning-Only Files", () =>
            {
                string root = Path.Combine(Path.GetTempPath(), "armada_reasoning_file_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(root);
                try
                {
                    string cliWritten = Path.Combine(root, "cli.txt");
                    File.WriteAllText(cliWritten, "thinking...\n</think>\n[ARMADA:RESULT] COMPLETE");
                    AssertTrue(BaseAgentRuntime.StripReasoningFromFinalMessageFile(cliWritten), "a CLI-written file with reasoning is cleaned");
                    AssertEqual("[ARMADA:RESULT] COMPLETE", File.ReadAllText(cliWritten));
                    AssertFalse(BaseAgentRuntime.StripReasoningFromFinalMessageFile(cliWritten), "a clean file is left alone");

                    string onlyReasoning = Path.Combine(root, "only.txt");
                    File.WriteAllText(onlyReasoning, "<think>cut off");
                    AssertFalse(BaseAgentRuntime.StripReasoningFromFinalMessageFile(onlyReasoning), "a file holding only reasoning is not emptied");
                    AssertEqual("<think>cut off", File.ReadAllText(onlyReasoning));

                    AssertFalse(BaseAgentRuntime.StripReasoningFromFinalMessageFile(Path.Combine(root, "missing.txt")), "a missing file is not created");
                    AssertFalse(BaseAgentRuntime.StripReasoningFromFinalMessageFile(null), "no path, no change");
                }
                finally
                {
                    try { Directory.Delete(root, true); } catch { }
                }

                return Task.CompletedTask;
            });

            if (OperatingSystem.IsWindows())
            {
                SkipTest("Stop Kills A Detached Background Job The Running Agent Left Outside Its Process Tree", "the stand-in agent is a POSIX shell");
            }
            else await RunTest("Stop Kills A Detached Background Job The Running Agent Left Outside Its Process Tree", async () =>
            {
                // The subshell starts the job and exits, so the job is reparented away from the agent: a process-tree
                // kill cannot reach it, but it stays in the agent's process group, as a test runner holding a lock does.
                string workDir = Path.Combine(Path.GetTempPath(), "armada_group_stop_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workDir);
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                runtime.CommandOverride = "sh";
                runtime.ArgsOverride = new List<string> { "-c", "( sleep 300 & echo $! > job.pid ) ; exec sleep 300" };
                int agentPid = 0;
                int jobPid = 0;
                try
                {
                    agentPid = await runtime.StartAsync(workDir, "test prompt");
                    jobPid = await ReadJobPidAsync(Path.Combine(workDir, "job.pid"));
                    AssertTrue(jobPid > 0, "the agent reports the detached job it started");
                    AssertFalse(WaitForProcessExit(jobPid, TimeSpan.FromMilliseconds(200)), "the detached job runs before the stop");

                    Armada.Core.Models.AgentStopResult stopped = await runtime.StopAsync(agentPid);
                    AssertEqual(Armada.Core.Enums.AgentStopOutcomeEnum.Stopped, stopped.Outcome, "the stop reports stopped: " + stopped);
                    AssertTrue(WaitForProcessExit(agentPid, TimeSpan.FromSeconds(2)), "the agent is gone after the stop");
                    AssertTrue(WaitForProcessExit(jobPid, TimeSpan.FromSeconds(2)), "the detached job in the agent's process group is gone after the stop");
                }
                finally
                {
                    if (jobPid > 0) KillQuietly(jobPid);
                    if (agentPid > 0) KillQuietly(agentPid);
                    try { Directory.Delete(workDir, true); } catch { }
                }
            });

            if (OperatingSystem.IsWindows())
            {
                SkipTest("Stop Kills The Background Job Of An Agent That Already Exited", "the stand-in agent is a POSIX shell");
            }
            else await RunTest("Stop Kills The Background Job Of An Agent That Already Exited", async () =>
            {
                // The agent exits while a job it started still runs. A cancel that finds the agent gone must still
                // stop that job instead of reporting that nothing was running.
                string workDir = Path.Combine(Path.GetTempPath(), "armada_group_stop_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workDir);
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                runtime.CommandOverride = "sh";
                // The job detaches its output, as a daemonised job does, so the agent's exit is handled while it runs.
                runtime.ArgsOverride = new List<string> { "-c", "( sleep 300 < /dev/null > /dev/null 2>&1 & echo $! > job.pid )" };
                Task exited = WatchExitAsync(runtime);
                int agentPid = 0;
                int jobPid = 0;
                try
                {
                    agentPid = await runtime.StartAsync(workDir, "test prompt");
                    await AwaitExitHandledAsync(exited);
                    jobPid = await ReadJobPidAsync(Path.Combine(workDir, "job.pid"));
                    AssertTrue(jobPid > 0, "the agent reports the background job it started");
                    AssertFalse(WaitForProcessExit(jobPid, TimeSpan.FromMilliseconds(200)), "the job outlives the agent");

                    Armada.Core.Models.AgentStopResult stopped = await runtime.StopAsync(agentPid);
                    AssertEqual(Armada.Core.Enums.AgentStopOutcomeEnum.Stopped, stopped.Outcome, "a stop that killed a surviving job reports stopped: " + stopped);
                    AssertTrue(WaitForProcessExit(jobPid, TimeSpan.FromSeconds(2)), "the surviving job is gone after the stop");

                    Armada.Core.Models.AgentStopResult again = await runtime.StopAsync(agentPid);
                    AssertEqual(Armada.Core.Enums.AgentStopOutcomeEnum.NotRunning, again.Outcome, "a second stop finds nothing left to stop");
                }
                finally
                {
                    if (jobPid > 0) KillQuietly(jobPid);
                    try { Directory.Delete(workDir, true); } catch { }
                }
            });

            if (OperatingSystem.IsWindows())
            {
                SkipTest("StartAsync With A Cancelled Token Launches Nothing", "the stand-in agent is a POSIX sleep");
            }
            else await RunTest("StartAsync With A Cancelled Token Launches Nothing", async () =>
            {
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                runtime.CommandOverride = "sleep";
                runtime.ArgsOverride = new List<string> { "30" };
                int startedPid = 0;
                runtime.OnProcessStarted += pid => startedPid = pid;

                using (CancellationTokenSource cancelled = new CancellationTokenSource())
                {
                    cancelled.Cancel();
                    bool threw = false;
                    int returnedPid = 0;
                    try
                    {
                        returnedPid = await runtime.StartAsync(Path.GetTempPath(), "test prompt", token: cancelled.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        threw = true;
                    }

                    if (returnedPid > 0) KillQuietly(returnedPid);
                    AssertTrue(threw, "a cancelled launch reports the cancellation");
                    AssertEqual(0, startedPid, "no process is started for a cancelled launch");
                }
            });

            if (OperatingSystem.IsWindows())
            {
                SkipTest("StartAsync Cancelled After The Process Started Kills The Child", "the stand-in agent is a POSIX sleep");
            }
            else await RunTest("StartAsync Cancelled After The Process Started Kills The Child", async () =>
            {
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                runtime.CommandOverride = "sleep";
                runtime.ArgsOverride = new List<string> { "30" };

                using (CancellationTokenSource cancel = new CancellationTokenSource())
                {
                    int startedPid = 0;
                    runtime.OnProcessStarted += pid =>
                    {
                        startedPid = pid;
                        cancel.Cancel();
                    };

                    bool threw = false;
                    try
                    {
                        await runtime.StartAsync(Path.GetTempPath(), "test prompt", token: cancel.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        threw = true;
                    }

                    AssertTrue(startedPid > 0, "the process started before the cancellation");
                    bool exited = WaitForProcessExit(startedPid, TimeSpan.FromSeconds(10));
                    if (!exited) KillQuietly(startedPid);
                    AssertTrue(threw, "a launch cancelled after start reports the cancellation");
                    AssertTrue(exited, "a launch that fails after start kills the child it started");
                }
            });

            await RunTest("StartAsync Without Stdin Redirect Does Not Configure StdinEncoding", async () =>
            {
                TestAgentRuntime captured = new TestAgentRuntime(CreateLogging());
                captured.RedirectStdinOverride = false;
                captured.CaptureStartInfoAndThrow = true;
                try { await captured.StartAsync(Path.GetTempPath(), "test prompt"); } catch (InvalidOperationException) { }
                AssertNotNull(captured.CapturedStartInfo, "the start info is captured");
                AssertFalse(captured.CapturedStartInfo!.RedirectStandardInput, "stdin is not redirected");
                AssertNull(captured.CapturedStartInfo.StandardInputEncoding, "a launch that does not redirect stdin names no stdin encoding");

                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                runtime.RedirectStdinOverride = false;
                Task exited = WatchExitAsync(runtime);
                int pid = await runtime.StartAsync(Path.GetTempPath(), "test prompt");
                AssertTrue(pid > 0, "a launch without stdin redirect starts the agent");
                await AwaitExitHandledAsync(exited).ConfigureAwait(false);
            });

            await RunTest("WriteStderrToLogFile False Suppresses Log File But Preserves OnOutputReceived", async () =>
            {
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                runtime.WriteStderrToLogFileOverride = false;
                string tempDir = Path.GetTempPath();
                string sentinel = "STDERR_SENTINEL_" + Guid.NewGuid().ToString("N");
                ConfigureStderrEmitter(runtime, sentinel);

                string logFilePath = Path.Combine(Path.GetTempPath(), "armada_stderr_gate_" + Guid.NewGuid().ToString("N") + ".log");

                List<string> outputLines = new List<string>();
                runtime.OnOutputReceived += (pid, line) =>
                {
                    lock (outputLines) { outputLines.Add(line); }
                };

                try
                {
                    Task exited = WatchExitAsync(runtime);
                    await runtime.StartAsync(tempDir, "test prompt", logFilePath: logFilePath);
                    await AwaitExitHandledAsync(exited).ConfigureAwait(false);

                    AssertTrue(outputLines.Contains(sentinel), "OnOutputReceived should still receive the stderr sentinel when WriteStderrToLogFile is false");

                    string logContent = File.Exists(logFilePath) ? File.ReadAllText(logFilePath) : "";
                    AssertFalse(logContent.Contains(sentinel), "Log file must NOT contain the stderr sentinel when WriteStderrToLogFile is false");
                    AssertFalse(logContent.Contains("[stderr]"), "Log file must NOT contain any [stderr] line when WriteStderrToLogFile is false");
                }
                finally
                {
                    try { if (File.Exists(logFilePath)) File.Delete(logFilePath); } catch { }
                }
            });

            await RunTest("WriteStderrToLogFile False Preserves Quota Signal In Log File", async () =>
            {
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                runtime.WriteStderrToLogFileOverride = false;
                string tempDir = Path.GetTempPath();
                string quotaText = "You have hit your usage limit. try again at 11:12 AM.";
                ConfigureStderrEmitter(runtime, quotaText);

                string logFilePath = Path.Combine(Path.GetTempPath(), "armada_stderr_quota_" + Guid.NewGuid().ToString("N") + ".log");

                try
                {
                    Task exited = WatchExitAsync(runtime);
                    await runtime.StartAsync(tempDir, "test prompt", logFilePath: logFilePath);
                    await AwaitExitHandledAsync(exited).ConfigureAwait(false);

                    string logContent = File.Exists(logFilePath) ? File.ReadAllText(logFilePath) : "";
                    AssertTrue(logContent.Contains("[stderr] " + quotaText), "Quota-signal stderr line must be preserved in log file even when WriteStderrToLogFile is false");
                }
                finally
                {
                    try { if (File.Exists(logFilePath)) File.Delete(logFilePath); } catch { }
                }
            });

            await RunTest("WriteStderrToLogFile False Echoes Final Message On Exit", async () =>
            {
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                runtime.WriteStderrToLogFileOverride = false;
                string tempDir = Path.GetTempPath();

                string logFilePath = Path.Combine(Path.GetTempPath(), "armada_stderr_gate_" + Guid.NewGuid().ToString("N") + ".log");
                string finalMessageFilePath = Path.Combine(Path.GetTempPath(), "armada_final_msg_" + Guid.NewGuid().ToString("N") + ".txt");
                string finalMessage = "FINAL_ANSWER_" + Guid.NewGuid().ToString("N");
                File.WriteAllText(finalMessageFilePath, finalMessage);

                try
                {
                    Task exited = WatchExitAsync(runtime);
                    await runtime.StartAsync(tempDir, "test prompt", logFilePath: logFilePath, finalMessageFilePath: finalMessageFilePath);
                    await AwaitExitHandledAsync(exited).ConfigureAwait(false);

                    string logContent = File.Exists(logFilePath) ? File.ReadAllText(logFilePath) : "";
                    AssertTrue(logContent.Contains(finalMessage), "Log file should contain the echoed final message after exit");
                    AssertTrue(logContent.Contains("=== Final message ==="), "Log file should contain the final-message header");
                }
                finally
                {
                    try { if (File.Exists(logFilePath)) File.Delete(logFilePath); } catch { }
                    try { if (File.Exists(finalMessageFilePath)) File.Delete(finalMessageFilePath); } catch { }
                }
            });

            await RunTest("WriteStderrToLogFile Default True Writes Stderr To Log File", async () =>
            {
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                string tempDir = Path.GetTempPath();
                string sentinel = "STDERR_SENTINEL_" + Guid.NewGuid().ToString("N");
                ConfigureStderrEmitter(runtime, sentinel);

                string logFilePath = Path.Combine(Path.GetTempPath(), "armada_stderr_gate_" + Guid.NewGuid().ToString("N") + ".log");

                try
                {
                    Task exited = WatchExitAsync(runtime);
                    await runtime.StartAsync(tempDir, "test prompt", logFilePath: logFilePath);
                    await AwaitExitHandledAsync(exited).ConfigureAwait(false);

                    string logContent = File.Exists(logFilePath) ? File.ReadAllText(logFilePath) : "";
                    AssertTrue(logContent.Contains(sentinel), "Log file should contain the stderr sentinel when WriteStderrToLogFile defaults to true");
                }
                finally
                {
                    try { if (File.Exists(logFilePath)) File.Delete(logFilePath); } catch { }
                }
            });

            await RunTest("UsePromptStdin_LogsPromptContentWithRolePreamble", async () =>
            {
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                runtime.UsePromptStdinOverride = true;
                string tempDir = Path.GetTempPath();
                string rolePreamble = "Role: You are an Armada worker agent.";
                string prompt = rolePreamble + " Mission: test objective. Branch: main. Read CLAUDE.md.";

                string logFilePath = Path.Combine(Path.GetTempPath(), "armada_stdin_prompt_" + Guid.NewGuid().ToString("N") + ".log");

                try
                {
                    Task exited = WatchExitAsync(runtime);
                    await runtime.StartAsync(tempDir, prompt, logFilePath: logFilePath);
                    await AwaitExitHandledAsync(exited).ConfigureAwait(false);

                    string logContent = File.Exists(logFilePath) ? File.ReadAllText(logFilePath) : "";
                    AssertTrue(logContent.Contains(rolePreamble), "Log file must contain the role preamble when the prompt is delivered via stdin");
                    AssertTrue(logContent.Contains("Mission: test objective"), "Log file must contain the mission instructions when the prompt is delivered via stdin");
                    AssertTrue(logContent.Contains("Read CLAUDE.md"), "Log file must contain the read-instruction when the prompt is delivered via stdin");
                }
                finally
                {
                    try { if (File.Exists(logFilePath)) File.Delete(logFilePath); } catch { }
                }
            });

            await RunTest("RedirectedStdin_EncodingWritesNoByteOrderMark", async () =>
            {
                // Process.Start writes the stdin encoding's preamble and flushes it before returning. A byte-order
                // mark would reach the agent ahead of its prompt, and against an agent that has already exited
                // that write makes Start itself throw a broken pipe.
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                runtime.CaptureStartInfoAndThrow = true;
                try { await runtime.StartAsync(Path.GetTempPath(), "test prompt"); } catch (InvalidOperationException) { }
                AssertNotNull(runtime.CapturedStartInfo, "the start info is captured");
                AssertNotNull(runtime.CapturedStartInfo!.StandardInputEncoding, "redirected stdin names its encoding");
                AssertEqual(0, runtime.CapturedStartInfo.StandardInputEncoding!.GetPreamble().Length, "the stdin encoding writes no preamble");
            });

            if (OperatingSystem.IsWindows())
            {
                SkipTest("UsePromptStdin_AgentReceivesExactlyThePromptBytes", "the stdin capture child is a POSIX shell script");
            }
            else await RunTest("UsePromptStdin_AgentReceivesExactlyThePromptBytes", async () =>
            {
                string scratch = Path.Combine(Path.GetTempPath(), "armada_stdin_bytes_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(scratch);
                try
                {
                    string output = Path.Combine(scratch, "stdin.bin");
                    TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                    runtime.UsePromptStdinOverride = true;
                    runtime.CommandOverride = "/bin/sh";
                    runtime.ArgsOverride = new List<string> { "-c", "cat > \"$STDIN_CAPTURE.tmp\" && mv \"$STDIN_CAPTURE.tmp\" \"$STDIN_CAPTURE\"" };
                    string prompt = "Role: worker. Mission: caf\u00e9 \u2014 exact bytes.";
                    await runtime.StartAsync(scratch, prompt, environment: new Dictionary<string, string> { ["STDIN_CAPTURE"] = output });
                    DateTime deadline = DateTime.UtcNow.AddSeconds(10);
                    while (!File.Exists(output) && DateTime.UtcNow < deadline) await Task.Delay(50);
                    AssertTrue(File.Exists(output), "the child wrote what it read from stdin");
                    byte[] received = File.ReadAllBytes(output);
                    AssertEqual(Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(prompt)), Convert.ToHexString(received), "the agent reads the prompt's UTF-8 bytes and nothing before them");
                }
                finally
                {
                    try { Directory.Delete(scratch, true); } catch { }
                }
            });

            await RunTest("WriteStderrToLogFile False Preserves Standalone Reset Time Line", async () =>
            {
                TestAgentRuntime runtime = new TestAgentRuntime(CreateLogging());
                runtime.WriteStderrToLogFileOverride = false;
                string tempDir = Path.GetTempPath();
                string resetLine = "try again at 11:12 AM";
                ConfigureStderrEmitter(runtime, resetLine);

                string logFilePath = Path.Combine(Path.GetTempPath(), "armada_stderr_reset_" + Guid.NewGuid().ToString("N") + ".log");

                try
                {
                    Task exited = WatchExitAsync(runtime);
                    await runtime.StartAsync(tempDir, "test prompt", logFilePath: logFilePath);
                    await AwaitExitHandledAsync(exited).ConfigureAwait(false);

                    string logContent = File.Exists(logFilePath) ? File.ReadAllText(logFilePath) : "";
                    AssertTrue(logContent.Contains("[stderr] " + resetLine), "Standalone reset-time stderr line must be preserved in log file even when WriteStderrToLogFile is false");
                }
                finally
                {
                    try { if (File.Exists(logFilePath)) File.Delete(logFilePath); } catch { }
                }
            });
        }
    }
}
