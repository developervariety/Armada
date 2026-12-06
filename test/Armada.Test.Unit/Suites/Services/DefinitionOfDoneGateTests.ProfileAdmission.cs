namespace Armada.Test.Unit.Suites.Services
{
    using System.Diagnostics;
    using System.Reflection;
    using System.Runtime.InteropServices;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Test.Unit.TestHelpers;
    using SyslogLogging;

    public partial class DefinitionOfDoneGateTests
    {
        private async Task RunDeclaredProfileAdmissionTestsAsync()
        {
            await RunProfileAdmissionFailureTestsAsync().ConfigureAwait(false);
            await RunTest("Declared native admission waits outside execution budget before any command starts", async () =>
            {
                if (!OperatingSystem.IsLinux()) return;
                using (TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string root = CreateTempDir(), locks = Path.Combine(root, "admission");
                    string key = "resource-" + Guid.NewGuid().ToString("N");
                    const string tenant = "ten_profile_admission";
                    FileStream? held = null;
                    Task<DefinitionOfDoneResult>? running = null;
                    Action<string>? previous = null;
                    try
                    {
                        held = HoldDeclaredResource(locks, tenant, key);
                        WorkflowProfile profile = await PrepareAdmissionProfileAsync(db, tenant, "vsl_profile_admission", root,
                        new[] { key }, 3, "printf admitted > native-started").ConfigureAwait(false);
                        FastTimeoutGate gate = AdmissionGate(db, locks, TimeSpan.FromMilliseconds(250));
                        TaskCompletionSource waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        previous = SetAdmissionWaitObserver(k => { if (k == key) waiting.TrySetResult(); });
                        running = gate.EvaluateAsync(CreateWorkerMission(tenant, profile.VesselId!), new Dock { WorktreePath = root });
                        await Task.WhenAny(running, waiting.Task).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        // Baseline ignores the wire declaration and starts this actual marker-writing command.
                        AssertFalse(File.Exists(Path.Combine(root, "native-started")), "No process starts while the declared physical lock is held.");
                        AssertFalse(running.IsCompleted, "A declared admission must actually wait, not silently ignore the declaration.");
                        await Task.Delay(600).ConfigureAwait(false); // Deliberate held lock outlasts the native250ms budget seam.
                        AssertFalse(File.Exists(Path.Combine(root, "native-started")));
                        held.Dispose(); held = null;
                        DefinitionOfDoneResult result = await running.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        AssertTrue(result.Passed, "The short command must retain its whole execution budget after authenticated admission.");
                        AssertTrue(File.Exists(Path.Combine(root, "native-started")));
                        AssertContains("configured_admission_wait_ms=", result.GateCommandOutput ?? String.Empty);
                        AssertContains("command_attempt_count=1", result.GateCommandOutput ?? String.Empty);
                        AssertFalse(Directory.EnumerateFiles(locks, "*.active").Any(), "Proven process completion releases active markers.");
                    }
                    finally { SetAdmissionWaitObserver(previous); held?.Dispose(); if (running != null) await running.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); TryDeleteDirectory(root); }
                }
            }).ConfigureAwait(false);

            await RunTest("Declared admission cancellation and its bounded timeout start no command", async () =>
            {
                if (!OperatingSystem.IsLinux()) return;
                using (TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string root = CreateTempDir(), locks = Path.Combine(root, "admission");
                    const string tenant = "ten_admission_cancel";
                    string key = "resource-" + Guid.NewGuid().ToString("N");
                    using (FileStream held = HoldDeclaredResource(locks, tenant, key))
                    {
                        Action<string>? previous = null;
                        try
                        {
                            WorkflowProfile profile = await PrepareAdmissionProfileAsync(db, tenant, "vsl_admission_cancel", root,
                            new[] { key }, 1, "printf forbidden > must-not-start").ConfigureAwait(false);
                            using (CancellationTokenSource cancel = new())
                            {
                                TaskCompletionSource waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
                                previous = SetAdmissionWaitObserver(k => { if (k == key) waiting.TrySetResult(); });
                                Task<DefinitionOfDoneResult> cancelled = AdmissionGate(db, locks, TimeSpan.FromMilliseconds(250))
                                .EvaluateAsync(CreateWorkerMission(tenant, profile.VesselId!), new Dock { WorktreePath = root }, cancel.Token);
                                await Task.WhenAny(cancelled, waiting.Task).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                                cancel.Cancel(); bool observed = false;
                                try { await cancelled.ConfigureAwait(false); } catch (OperationCanceledException) { observed = true; }
                                AssertTrue(observed); AssertFalse(File.Exists(Path.Combine(root, "must-not-start")));
                                DefinitionOfDoneResult timeout = await AdmissionGate(db, locks, TimeSpan.FromMilliseconds(250))
                                .EvaluateAsync(CreateWorkerMission(tenant, profile.VesselId!), new Dock { WorktreePath = root }).ConfigureAwait(false);
                                AssertFalse(timeout.Passed); AssertContains("profile_admission_wait_timeout", timeout.OutputTail ?? String.Empty);
                                AssertFalse(File.Exists(Path.Combine(root, "must-not-start")));
                            }
                        }
                        finally { SetAdmissionWaitObserver(previous); held.Dispose(); TryDeleteDirectory(root); }
                    }
                }
            }).ConfigureAwait(false);

            await RunTest("Reversed declared resource lists persist in one order and finish without deadlock", async () =>
            {
                if (!OperatingSystem.IsLinux()) return;
                using (TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string root = CreateTempDir(), locks = Path.Combine(root, "admission");
                    const string tenant = "ten_admission_order";
                    try
                    {
                        WorkflowProfile first = await PrepareAdmissionProfileAsync(db, tenant, "vsl_order_first", root,
                        new[] { "shared-b", "shared-a" }, 3, "printf first").ConfigureAwait(false);
                        WorkflowProfile second = await PrepareAdmissionProfileAsync(db, tenant, "vsl_order_second", root,
                        new[] { "shared-a", "shared-b" }, 3, "printf second").ConfigureAwait(false);
                        StoredAdmissionWire stored = JsonSerializer.Deserialize<StoredAdmissionWire>(JsonSerializer.Serialize((await db.Driver.WorkflowProfiles.ReadAsync(first.Id).ConfigureAwait(false))!))!;
                        AssertEqual("shared-a", stored.ResourceAdmission.ResourceKeys[0]);
                        Task<DefinitionOfDoneResult> one = AdmissionGate(db, locks, TimeSpan.FromSeconds(1)).EvaluateAsync(CreateWorkerMission(tenant, first.VesselId!), new Dock { WorktreePath = root });
                        Task<DefinitionOfDoneResult> two = AdmissionGate(db, locks, TimeSpan.FromSeconds(1)).EvaluateAsync(CreateWorkerMission(tenant, second.VesselId!), new Dock { WorktreePath = root });
                        DefinitionOfDoneResult[] results = await Task.WhenAll(one, two).WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
                        AssertTrue(results.All(r => r.Passed));
                    }
                    finally { TryDeleteDirectory(root); }
                }
            }).ConfigureAwait(false);

            await RunTest("An abandoned active marker refuses admission instead of TTL takeover", async () =>
            {
                if (!OperatingSystem.IsLinux()) return;
                using (TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string root = CreateTempDir(), locks = Path.Combine(root, "admission");
                    const string tenant = "ten_admission_abandoned";
                    const string key = "retained-resource";
                    try
                    {
                        using (FileStream fixture = HoldDeclaredResource(locks, tenant, key)) { }
                        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tenant + "\0" + key))).ToLowerInvariant();
                        string marker = Path.Combine(locks, digest + ".lock.active");
                        await File.WriteAllTextAsync(marker, "retained unknown command identity; not safe to reap").ConfigureAwait(false);
                        WorkflowProfile profile = await PrepareAdmissionProfileAsync(db, tenant, "vsl_admission_abandoned", root,
                        new[] { key }, 1, "printf forbidden > must-not-start").ConfigureAwait(false);
                        DefinitionOfDoneResult result = await AdmissionGate(db, locks, TimeSpan.FromMilliseconds(250))
                        .EvaluateAsync(CreateWorkerMission(tenant, profile.VesselId!), new Dock { WorktreePath = root }).ConfigureAwait(false);
                        AssertFalse(result.Passed); AssertContains("resource_quarantined_or_abandoned", result.OutputTail ?? String.Empty);
                        AssertFalse(File.Exists(Path.Combine(root, "must-not-start"))); AssertTrue(File.Exists(marker), "Unknown ownership evidence must not be deleted or treated as expired authority.");
                    }
                    finally { TryDeleteDirectory(root); }
                }
            }).ConfigureAwait(false);

            await RunTest("A different physical root cannot claim an existing declared resource", async () =>
            {
                if (!OperatingSystem.IsLinux()) return;
                using (TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string root = CreateTempDir();
                    const string tenant = "ten_admission_namespace";
                    try
                    {
                        WorkflowProfile profile = await PrepareAdmissionProfileAsync(db, tenant, "vsl_admission_namespace", root,
                        new[] { "shared-namespace" }, 1, "printf admitted > root-started").ConfigureAwait(false);
                        DefinitionOfDoneResult first = await AdmissionGate(db, Path.Combine(root, "first-root"), TimeSpan.FromSeconds(1))
                        .EvaluateAsync(CreateWorkerMission(tenant, profile.VesselId!), new Dock { WorktreePath = root }).ConfigureAwait(false);
                        AssertTrue(first.Passed); File.Delete(Path.Combine(root, "root-started"));
                        DefinitionOfDoneResult second = await AdmissionGate(db, Path.Combine(root, "unrelated-root"), TimeSpan.FromSeconds(1))
                        .EvaluateAsync(CreateWorkerMission(tenant, profile.VesselId!), new Dock { WorktreePath = root }).ConfigureAwait(false);
                        AssertFalse(second.Passed); AssertContains("shared_root_identity_mismatch", second.OutputTail ?? String.Empty);
                        AssertFalse(File.Exists(Path.Combine(root, "root-started")));
                    }
                    finally { TryDeleteDirectory(root); }
                }
            }).ConfigureAwait(false);

            await RunTest("Declared admission does not reset execution timeout or leave a timed-out descendant", async () =>
            {
                if (!OperatingSystem.IsLinux()) return;
                using (TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string root = CreateTempDir(), locks = Path.Combine(root, "admission");
                    const string tenant = "ten_admission_deadline";
                    try
                    {
                        WorkflowProfile profile = await PrepareAdmissionProfileAsync(db, tenant, "vsl_admission_deadline", root,
                        new[] { "bounded-child" }, 3, "echo CLAIM_ADMITTED_BUDGET_RESET; sleep 30 & echo $! > child.pid; wait").ConfigureAwait(false);
                        // The fixture allows native launcher startup; its real 2 s deadline remains far below the 30 s child.
                        DefinitionOfDoneResult result = await AdmissionGate(db, locks, TimeSpan.FromSeconds(2))
                        .EvaluateAsync(CreateWorkerMission(tenant, profile.VesselId!), new Dock { WorktreePath = root }).ConfigureAwait(false);
                        AssertFalse(result.Passed, "Execution must fail at its real deadline: " + JsonSerializer.Serialize(result)); AssertTrue(result.TimedOut, JsonSerializer.Serialize(result));
                        AssertContains("CLAIM_ADMITTED_BUDGET_RESET", result.GateCommandOutput ?? String.Empty,
                        "Ordinary stdout cannot pause or refill the declared execution budget.");
                        int pid = Int32.Parse(File.ReadAllText(Path.Combine(root, "child.pid")).Trim());
                        bool alive;
                        try
                        {
                            string state = File.ReadAllText("/proc/" + pid + "/stat");
                            int close = state.LastIndexOf(')');
                            alive = close < 0 || state.Substring(close + 2).Split(' ')[0] != "Z";
                        }
                        catch (IOException) { alive = false; }
                        AssertFalse(alive, "The physical resource is released only after the bounded descendant is stopped.");
                        AssertFalse(Directory.EnumerateFiles(locks, "*.active").Any(), "Active marker cleanup proof: " + JsonSerializer.Serialize(result));
                    }
                    finally { TryDeleteDirectory(root); }
                }
            }).ConfigureAwait(false);
        }

        // Wire-only declarations and reflection keep the first behavioral test compatible with baseline production.
        private static async Task<WorkflowProfile> PrepareAdmissionProfileAsync(TestDatabase db, string tenant, string vessel,
        string root, string[] resources, int wait, string command)
        {
            await EnsureVesselOnlyAsync(db, tenant, vessel, root, "ExampleVessel-" + vessel).ConfigureAwait(false);
            WorkflowProfile profile = JsonSerializer.Deserialize<WorkflowProfile>(JsonSerializer.Serialize(new
            { TenantId = tenant, Name = "Declared admission", VesselId = vessel, Scope = Armada.Core.Enums.WorkflowProfileScopeEnum.Vessel,
                IsDefault = true, Active = true, UnitTestCommand = command, GateCommandTimeoutSeconds = 30,
                ResourceAdmission = new { ResourceKeys = resources, WaitTimeoutSeconds = wait } }))!;
            return await db.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);
        }

        private static FastTimeoutGate AdmissionGate(TestDatabase db, string directory, TimeSpan timeout)
        {
            FastTimeoutGate gate = new(new DefinitionOfDoneSettings { RunRestoreBeforeBuild = false }, db.Driver, new LoggingModule(), timeout);
            typeof(DefinitionOfDoneGate).GetProperty("ProfileAdmissionDirectory")?.SetValue(gate, directory);
            return gate;
        }

        private static Action<string>? SetAdmissionWaitObserver(Action<string>? observer)
        {
            Type? type = typeof(DefinitionOfDoneGate).Assembly.GetType("Armada.Core.Services.ProfileResourceAdmission");
            PropertyInfo? property = type?.GetProperty("WaitStarted", BindingFlags.NonPublic | BindingFlags.Static);
            Action<string>? previous = (Action<string>?)property?.GetValue(null); property?.SetValue(null, observer); return previous;
        }

        private static FileStream HoldDeclaredResource(string directory, string tenant, string key)
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tenant + "\0" + key))).ToLowerInvariant();
            int descriptor = AdmissionTestOpen(Path.Combine(directory, digest + ".lock"), 2 | 64 | 524288, 384);
            if (descriptor < 0) throw new InvalidOperationException("Could not open fixture physical lock");
            FileStream held = new(new Microsoft.Win32.SafeHandles.SafeFileHandle((IntPtr)descriptor, true), FileAccess.ReadWrite);
            if (AdmissionTestFlock(held.SafeFileHandle.DangerousGetHandle().ToInt32(), 2 | 4) != 0)
            { held.Dispose(); throw new InvalidOperationException("Could not establish fixture physical lock"); }
            return held;
        }

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int AdmissionTestOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);

        [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
        private static extern int AdmissionTestFlock(int descriptor, int operation);
        private sealed class StoredAdmissionWire
        {
            public AdmissionKeysWire ResourceAdmission { get; set; } = new();
        }
        private sealed class AdmissionKeysWire
        {
            public List<string> ResourceKeys { get; set; } = new();
        }

    }
}
