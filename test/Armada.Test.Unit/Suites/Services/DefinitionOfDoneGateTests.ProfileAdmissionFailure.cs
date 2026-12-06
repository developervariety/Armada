namespace Armada.Test.Unit.Suites.Services
{
    using System.Reflection;
    using System.Diagnostics;
    using System.Runtime.InteropServices;
    using System.Security.Cryptography;
    using System.Text;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Test.Unit.TestHelpers;

    public partial class DefinitionOfDoneGateTests
    {
        private async Task RunProfileAdmissionFailureTestsAsync()
        {
            await RunTest("Real execution failure remains primary when detached child cleanup is unproven", async () =>
            {
                if (!OperatingSystem.IsLinux()) return;
                foreach (int variant in new[] { 0, 1, 2 })
                {
                    using (TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        string root = CreateTempDir(), locks = Path.Combine(root, "admission");
                        string tenant = "ten_combined_cleanup_" + variant, vessel = "vsl_combined_cleanup_" + variant;
                        Mission? mission = null; Process? child = null;
                        try
                        {
                            string failureLine = variant == 0 ? "CLAIM_ADMITTED_BUDGET_RESET" : "  Failed Example.Suite.CleanupControl [12 ms]";
                            string python = "import ctypes,os,time; os.setsid(); assert ctypes.CDLL(None).prctl(4,0)==0; p=open(\"child.pid\",\"w\"); p.write(str(os.getpid())); p.close(); print(" + System.Text.Json.JsonSerializer.Serialize(failureLine) + ",flush=True); time.sleep(30)";
                            string command = "echo $$ > parent.pid; python3 -c '" + python + "' & while [ ! -s child.pid ]; do if ! kill -0 $! 2>/dev/null; then wait $!; exit $?; fi; done; "
                                + (variant == 2 ? "exit 7" : "wait");
                            WorkflowProfile profile = await PrepareAdmissionProfileAsync(db, tenant, vessel, root,
                                new[] { "combined-cleanup" }, 3, command).ConfigureAwait(false);
                            profile.BuildCommand = "printf completed-build";
                            await db.Driver.WorkflowProfiles.UpdateAsync(profile).ConfigureAwait(false);
                            await AdmissionGitAsync(root, "init").ConfigureAwait(false);
                            await AdmissionGitAsync(root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "--allow-empty", "-m", "fixture").ConfigureAwait(false);
                            SyslogLogging.LoggingModule logging = new(); GitService git = new(logging, database: db.Driver);
                            string head = (await git.GetHeadCommitHashAsync(root).ConfigureAwait(false))!;
                            // Existing injected real command budget; the actual native runner owns timeout and kill flags.
                            FastTimeoutGate gate = new(new Armada.Core.Settings.DefinitionOfDoneSettings { RunRestoreBeforeBuild = false }, db.Driver,
                                logging, TimeSpan.FromSeconds(2), gitService: git);
                            typeof(DefinitionOfDoneGate).GetProperty("ProfileAdmissionDirectory")!.SetValue(gate, locks);
                            mission = CreateWorkerMission(tenant, vessel);
                            DefinitionOfDoneResult result = await gate.EvaluateAsync(mission, new Dock { WorktreePath = root }).ConfigureAwait(false);
                            AssertFalse(result.Passed); AssertTrue(result.TimedOut, "The real execution/shared budget remains a recorded timeout fact.");
                            AssertEqual(variant == 0 ? Armada.Core.Enums.DefinitionOfDoneFailureClassEnum.Timeout : Armada.Core.Enums.DefinitionOfDoneFailureClassEnum.TestFail,
                                result.FailureClass, "Cleanup uncertainty cannot erase the actual execution outcome; variant=" + variant);
                            if (variant == 2) AssertEqual(7, result.ExitCode, "Keep the actual completed nonzero exit, not a synthetic cleanup exit.");
                            AssertContains(failureLine, result.GateCommandOutput ?? String.Empty);
                            AssertContains("profile_admission_descendant_cleanup_unproven", result.GateCommandOutput ?? String.Empty);
                            AssertContains("output_drain_timed_out=True", result.GateCommandOutput ?? String.Empty);
                            AssertContains("runner_timed_out=" + (variant != 2), result.GateCommandOutput ?? String.Empty);
                            AssertTrue(result.RunnerOutputIncomplete);
                            if (variant != 0) { AssertContains("Example.Suite.CleanupControl", String.Join(";", result.FailedTestNames ?? new List<string>())); AssertTrue(result.FailedTestNamesOverflow); }
                            AssertTrue(Directory.EnumerateFiles(locks, "*.active").Any(), "Unknown detached child retains the physical resource marker.");
                            Dictionary<string, string> environment = new() { [BuildServerEnvironment.TelemetryOptOutVariable] = "1" };
                            AssertNull(DefinitionOfDoneCommandPasses.Find(vessel, head, profile.BuildCommand, environment, TimeSpan.FromSeconds(2).Ticks));
                            child = Process.GetProcessById(Int32.Parse(File.ReadAllText(Path.Combine(root, "child.pid")).Trim(), System.Globalization.CultureInfo.InvariantCulture));
                            Console.WriteLine("Owned combined-cleanup fixture: root=" + root + "; child_pid=" + child.Id + "; variant=" + variant);
                        }
                        finally
                        {
                            if (child == null && File.Exists(Path.Combine(root, "child.pid")))
                                try { child = Process.GetProcessById(Int32.Parse(File.ReadAllText(Path.Combine(root, "child.pid")).Trim(), System.Globalization.CultureInfo.InvariantCulture)); } catch (ArgumentException) { }
                            if (child != null)
                            {
                                try { if (!child.HasExited) child.Kill(true); await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                                finally { child.Dispose(); }
                            }
                            bool parentStopped = File.Exists(Path.Combine(root, "parent.pid"))
                                && !OwnedFixtureProcessAlive(Int32.Parse(File.ReadAllText(Path.Combine(root, "parent.pid")).Trim(), System.Globalization.CultureInfo.InvariantCulture));
                            bool childStopped = File.Exists(Path.Combine(root, "child.pid"))
                                && !OwnedFixtureProcessAlive(Int32.Parse(File.ReadAllText(Path.Combine(root, "child.pid")).Trim(), System.Globalization.CultureInfo.InvariantCulture));
                            if (mission != null && parentStopped && childStopped)
                            {
                                System.Collections.Concurrent.ConcurrentDictionary<string, ProfileResourceAdmission> quarantined =
                                    (System.Collections.Concurrent.ConcurrentDictionary<string, ProfileResourceAdmission>)typeof(ProfileResourceAdmission)
                                        .GetField("Quarantined", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                                foreach (KeyValuePair<string, ProfileResourceAdmission> held in quarantined.ToArray())
                                {
                                    if ((string?)typeof(ProfileResourceAdmission).GetField("_MissionId", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(held.Value) != mission.Id) continue;
                                    // Fixture-only recovery follows independent exit proof of its sole parent and child.
                                    held.Value.CommandStopped(true);
                                    typeof(ProfileResourceAdmission).GetField("_Disposed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(held.Value, false);
                                    await held.Value.DisposeAsync().ConfigureAwait(false);
                                    quarantined.TryRemove(held.Key, out ProfileResourceAdmission? released);
                                }
                            }
                            TryDeleteDirectory(root);
                        }
                    }
                }
            });

            await RunTest("Declared resource open flags reject symlinks on every supported Linux architecture", () =>
            {
                MethodInfo? flags = typeof(ProfileResourceAdmission).GetMethod("NativeOpenFlags", BindingFlags.Static | BindingFlags.NonPublic);
                foreach (Architecture architecture in new[] { Architecture.X64, Architecture.X86, Architecture.Arm64, Architecture.Arm })
                {
                    int actual = flags == null ? 2 | 64 | 2048 | 131072 | 524288 : (int)flags.Invoke(null, new object[] { architecture })!;
                    int expected = architecture is Architecture.Arm64 or Architecture.Arm ? 32768 : 131072;
                    AssertTrue((actual & expected) == expected, "Native O_NOFOLLOW must match " + architecture);
                }
                AssertNotNull(flags);
                bool unsupported = false;
                try { flags!.Invoke(null, new object[] { (Architecture)Int32.MaxValue }); }
                catch (TargetInvocationException ex) { unsupported = ex.InnerException?.Message == "profile_admission_native_architecture_unsupported"; }
                AssertTrue(unsupported);
                if (OperatingSystem.IsLinux())
                {
                    string root = CreateTempDir();
                    try
                    {
                        string target = Path.Combine(root, "target"); File.WriteAllText(target, "must-not-open");
                        string link = Path.Combine(root, "link"); File.CreateSymbolicLink(link, target);
                        int nativeFlags = (int)flags!.Invoke(null, new object[] { RuntimeInformation.ProcessArchitecture })!;
                        int descriptor = (int)typeof(ProfileResourceAdmission).GetMethod("NativeOpen", BindingFlags.Static | BindingFlags.NonPublic)!
                            .Invoke(null, new object[] { link, nativeFlags, 384 })!;
                        AssertTrue(descriptor < 0, "The actual libc open refuses a symlink, not just a prior managed path inspection.");
                        AssertEqual("must-not-open", File.ReadAllText(target));
                    }
                    finally { TryDeleteDirectory(root); }
                }
                return Task.CompletedTask;
            });

            await RunTest("Every uncertain descendant result retains the physical admission fence", async () =>
            {
                if (!OperatingSystem.IsLinux()) return;
                using (TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string root = CreateTempDir(), locks = Path.Combine(root, "admission");
                    try
                    {
                        WorkflowProfile profile = await PrepareAdmissionProfileAsync(db, "ten_cleanup_uncertainty", "vsl_cleanup_uncertainty", root,
                            new[] { "cleanup-proof" }, 1, "printf completed > native-started").ConfigureAwait(false);
                        MethodInfo? proof = typeof(DefinitionOfDoneGate).GetMethod("ProfileResourceCleanupProven", BindingFlags.Static | BindingFlags.NonPublic);
                        BoundedProcessResult[] uncertain = new[]
                        {
                            new BoundedProcessResult { StillRunningAfterKill = true }, new BoundedProcessResult { KillError = "fixture kill error" },
                            new BoundedProcessResult { ContainmentSweepError = "fixture sweep error" }, new BoundedProcessResult { ContainmentUnreadableProcesses = 1 },
                            new BoundedProcessResult { OutputDrainTimedOut = true }
                        };
                        foreach (BoundedProcessResult result in uncertain)
                        {
                            bool stopped = proof == null ? !result.StillRunningAfterKill && result.KillError == null
                                : (bool)proof.Invoke(null, new object[] { result })!;
                            AssertFalse(stopped, "Every containment or drain uncertainty must withhold cleanup proof.");
                        }
                        ProfileResourceAdmission admission = await ProfileResourceAdmission.AcquireAsync(db.Driver, profile, locks, CancellationToken.None).ConfigureAwait(false);
                        try
                        {
                            admission.CommandStarting();
                            admission.CommandStopped((bool)proof!.Invoke(null, new object[] { uncertain[2] })!);
                            await admission.DisposeAsync().ConfigureAwait(false);
                            string digest = ProfileResourceAdmission.ResourceDigest(profile.TenantId!, "cleanup-proof");
                            AssertTrue(File.Exists(Path.Combine(locks, digest + ".lock.active")), "Uncertain cleanup retains its active evidence.");
                            DefinitionOfDoneResult refused = await AdmissionGate(db, locks, TimeSpan.FromSeconds(1))
                                .EvaluateAsync(CreateWorkerMission(profile.TenantId!, profile.VesselId!), new Dock { WorktreePath = root }).ConfigureAwait(false);
                            AssertFalse(refused.Passed); AssertFalse(File.Exists(Path.Combine(root, "native-started")));
                        }
                        finally
                        {
                            // Fixture starts no process. Release only its own injected-uncertainty pin after that fact is known.
                            typeof(ProfileResourceAdmission).GetField("_Disposed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(admission, false);
                            admission.CommandStopped(true); await admission.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                    finally { TryDeleteDirectory(root); }
                }
            });

            await RunTest("Declared admission cleanup failure returns named infrastructure result instead of throwing", async () =>
            {
                if (!OperatingSystem.IsLinux()) return;
                using (TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string root = CreateTempDir(), locks = Path.Combine(root, "admission");
                    const string tenant = "ten_release_failure", key = "release-failure";
                    try
                    {
                        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tenant + "\0" + key))).ToLowerInvariant();
                        string marker = Path.Combine(locks, digest + ".lock.active");
                        string quoted = "'" + marker.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
                        WorkflowProfile profile = await PrepareAdmissionProfileAsync(db, tenant, "vsl_release_failure", root, new[] { key }, 1,
                            "rm -- " + quoted + " && mkdir -- " + quoted + " && printf fixture > " + quoted + "/owned-fixture && printf cleanup-fixture-finished").ConfigureAwait(false);
                        profile.BuildCommand = "printf first-command-passed";
                        await db.Driver.WorkflowProfiles.UpdateAsync(profile).ConfigureAwait(false);
                        await AdmissionGitAsync(root, "init").ConfigureAwait(false);
                        await AdmissionGitAsync(root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "--allow-empty", "-m", "fixture").ConfigureAwait(false);
                        SyslogLogging.LoggingModule logging = new();
                        GitService git = new(logging, database: db.Driver);
                        string head = (await git.GetHeadCommitHashAsync(root).ConfigureAwait(false))!;
                        DefinitionOfDoneGate gate = new(new Armada.Core.Settings.DefinitionOfDoneSettings { RunRestoreBeforeBuild = false }, db.Driver, logging,
                            gitService: git, hostLoad: new HostLoadMonitor(() => null));
                        typeof(DefinitionOfDoneGate).GetProperty("ProfileAdmissionDirectory")!.SetValue(gate, locks);
                        DefinitionOfDoneResult result = await gate.EvaluateAsync(CreateWorkerMission(tenant, profile.VesselId!), new Dock { WorktreePath = root }).ConfigureAwait(false);
                        AssertFalse(result.Passed); AssertContains("profile_admission_release_incomplete", result.OutputTail ?? String.Empty);
                        AssertTrue(Directory.Exists(marker), "The failed release evidence is retained for explicit inspection.");
                        Dictionary<string, string> environment = new() { [BuildServerEnvironment.TelemetryOptOutVariable] = "1" };
                        AssertNull(DefinitionOfDoneCommandPasses.Find(profile.VesselId, head, profile.BuildCommand, environment, TimeSpan.FromSeconds(30).Ticks),
                            "A staged earlier build pass must not become reusable when a later command fails cleanup.");
                        AssertNull(DefinitionOfDoneCommandPasses.Find(profile.VesselId, head, profile.UnitTestCommand, environment, TimeSpan.FromSeconds(30).Ticks));
                        Directory.Delete(marker, true); // Fixture-owned failed metadata, with its actual command already stopped.
                        profile.UnitTestCommand = "printf normal-command";
                        await db.Driver.WorkflowProfiles.UpdateAsync(profile).ConfigureAwait(false);
                        DefinitionOfDoneResult control = await gate.EvaluateAsync(CreateWorkerMission(tenant, profile.VesselId!), new Dock { WorktreePath = root }).ConfigureAwait(false);
                        AssertTrue(control.Passed, "The same valid clean checkout still publishes receipts after normal proven cleanup.");
                        AssertNotNull(DefinitionOfDoneCommandPasses.Find(profile.VesselId, head, profile.BuildCommand, environment, TimeSpan.FromSeconds(30).Ticks));
                    }
                    finally { TryDeleteDirectory(root); }
                }
            });
        }
        private static bool OwnedFixtureProcessAlive(int pid)
        {
            try
            {
                string state = File.ReadAllText("/proc/" + pid + "/stat");
                int close = state.LastIndexOf(')');
                return close < 0 || state.Substring(close + 2).Split(' ')[0] != "Z";
            }
            catch (IOException) { return false; }
        }

        private static async Task AdmissionGitAsync(string root, params string[] arguments)
        {
            ProcessStartInfo start = new("git") { WorkingDirectory = root };
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            BoundedProcessResult result = await BoundedProcessRunner.RunAsync(new BoundedProcessRequest(start, TimeSpan.FromSeconds(10))).ConfigureAwait(false);
            if (result.ExitCode != 0) throw new InvalidOperationException("Fixture Git failed: " + result.StandardError);
        }

    }
}
