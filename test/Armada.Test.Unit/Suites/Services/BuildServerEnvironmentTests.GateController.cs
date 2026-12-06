namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Threading.Tasks;

    public partial class BuildServerEnvironmentTests
    {
        private async Task RunGateControllerTelemetryTestAsync()
        {
            const string name = "Real gate controller child processes opt out of telemetry with unset or configured-zero parent environment";
            if (OperatingSystem.IsWindows())
            {
                SkipTest(name, "This owner is the POSIX gate controller; Windows does not run this script.");
                return;
            }
            await RunTest(name, async () =>
            {
                string source = FindGateControllerSource();
                string root = Path.Combine(Path.GetTempPath(), "armada_gate_telemetry_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Path.Combine(root, "scripts", "common"));
                Directory.CreateDirectory(Path.Combine(root, "bin"));
                string script = Path.Combine(root, "scripts", "common", "run-tests.sh");
                File.Copy(source, script);
                string dotnet = Path.Combine(root, "bin", "dotnet");
                // Only the SDK is a fixture. The actual gate shell starts both child processes.
                File.WriteAllText(dotnet, "#!/bin/sh\nprintf '%s:%s\\n' \"$1\" \"${DOTNET_CLI_TELEMETRY_OPTOUT-unset}\" >> \"$ENV_PROBE_FILE\"\nif [ \"$1\" = run ]; then printf 'Total: 1  Passed: 1  Failed: 0  Skipped: 0\\nRESULT: PASS\\n'; fi\n");
                File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                try
                {
                    foreach (string parent in new[] { "unset", "0" })
                    {
                        string probe = Path.Combine(root, "probe-" + parent);
                        ProcessStartInfo info = new ProcessStartInfo("bash")
                        { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                        info.ArgumentList.Add(script); info.ArgumentList.Add("unit"); info.ArgumentList.Add("--suite"); info.ArgumentList.Add("Telemetry fixture");
                        info.Environment["PATH"] = Path.Combine(root, "bin") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
                        info.Environment["ENV_PROBE_FILE"] = probe;
                        info.Environment["ARMADA_TEST_LOG_DIR"] = Path.Combine(root, "logs-" + parent);
                        info.Environment.Remove("DOTNET_CLI_TELEMETRY_OPTOUT");
                        if (parent == "0") info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "0";
                        using (Process process = Process.Start(info)!)
                        {
                            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                            Task<string> stderr = process.StandardError.ReadToEndAsync();
                            await process.WaitForExitAsync().ConfigureAwait(false);
                            AssertEqual(0, process.ExitCode, await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false));
                        }
                        string[] receipts = File.ReadAllLines(probe);
                        AssertTrue(receipts.Contains("build:1"));
                        AssertTrue(receipts.Contains("run:1"));
                        AssertTrue(receipts.All(line => line.EndsWith(":1", StringComparison.Ordinal)));
                    }
                }
                finally { Directory.Delete(root, true); }
            }).ConfigureAwait(false);
        }

        private static string FindGateControllerSource()
        {
            foreach (string anchor in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
                for (DirectoryInfo? directory = new DirectoryInfo(anchor); directory != null; directory = directory.Parent)
                {
                    string candidate = Path.Combine(directory.FullName, "scripts", "common", "run-tests.sh");
                    if (File.Exists(candidate)) return candidate;
                }
            throw new FileNotFoundException("The real gate controller source is required for the child-environment proof.");
        }
    }
}
