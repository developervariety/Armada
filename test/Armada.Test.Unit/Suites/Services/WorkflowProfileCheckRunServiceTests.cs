namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using SyslogLogging;

    /// <summary>
    /// Unit coverage for workflow-profile resolution/validation and structured check execution.
    /// </summary>
    public class WorkflowProfileCheckRunServiceTests : TestSuite
    {
        /// <inheritdoc />
        public override string Name => "Workflow Profile and Check Run Services";

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("RunAsync executes workflow profile command and collects artifacts", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_checks", "usr_checks").ConfigureAwait(false);

                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-run-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Path.Combine(workingDirectory, "artifacts"));

                try
                {
                    await File.WriteAllTextAsync(Path.Combine(workingDirectory, "artifacts", "existing.txt"), "artifact").ConfigureAwait(false);

                    Vessel vessel = CreateVessel("ten_checks", "usr_checks", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_checks",
                        UserId = "usr_checks",
                        Name = "Build Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = "dotnet --version",
                        ExpectedArtifacts = new List<string> { "artifacts/existing.txt" }
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_checks", "usr_checks", false, false, "UnitTest");
                    CheckRun run = await checkRuns.RunAsync(auth, new CheckRunRequest
                    {
                        VesselId = vessel.Id,
                        Type = CheckRunTypeEnum.Build,
                        Label = "Build"
                    }).ConfigureAwait(false);

                    AssertEqual(CheckRunStatusEnum.Passed, run.Status);
                    AssertEqual(0, run.ExitCode ?? -1);
                    AssertTrue(run.DurationMs.HasValue && run.DurationMs.Value >= 0);
                    AssertTrue(run.Artifacts.Count == 1, "Expected one collected artifact");
                    AssertEqual("artifacts/existing.txt", run.Artifacts[0].Path);
                    AssertContains("passed", run.Summary ?? String.Empty);
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("RunAsync returns when a background child of the check still holds its output", async () =>
            {
                if (OperatingSystem.IsWindows()) return;
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_checks", "usr_checks").ConfigureAwait(false);

                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-run-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);
                string pidFile = Path.Combine(workingDirectory, "background.pid");

                try
                {
                    Vessel vessel = CreateVessel("ten_checks", "usr_checks", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    // The background sleep inherits the command's output pipe and outlives the command, the way a
                    // build server left by a build does.
                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_checks",
                        UserId = "usr_checks",
                        Name = "Build Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = "sleep 60 & echo $! > background.pid; echo built"
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_checks", "usr_checks", false, false, "UnitTest");
                    System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
                    CheckRun run = await checkRuns.RunAsync(auth, new CheckRunRequest
                    {
                        VesselId = vessel.Id,
                        Type = CheckRunTypeEnum.Build,
                        Label = "Build"
                    }).ConfigureAwait(false);
                    clock.Stop();

                    AssertEqual(CheckRunStatusEnum.Passed, run.Status);
                    AssertEqual(0, run.ExitCode ?? -1);
                    AssertContains("built", run.Output ?? String.Empty, "output written before exit is kept");
                    AssertTrue(clock.Elapsed < TimeSpan.FromSeconds(30), "the check returns within the drain bound, took " + clock.Elapsed);
                }
                finally
                {
                    if (File.Exists(pidFile) && Int32.TryParse(File.ReadAllText(pidFile).Trim(), out int pid))
                    {
                        try
                        {
                            using (System.Diagnostics.Process background = System.Diagnostics.Process.GetProcessById(pid)) background.Kill();
                        }
                        catch (ArgumentException)
                        {
                            // Already gone.
                        }
                        catch (InvalidOperationException)
                        {
                            // Already gone.
                        }
                    }
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("A cancelled check run stops its command instead of leaving it running", async () =>
            {
                if (OperatingSystem.IsWindows()) return;
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_checks", "usr_checks").ConfigureAwait(false);

                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-run-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);
                string pidFile = Path.Combine(workingDirectory, "shell.pid");

                try
                {
                    Vessel vessel = CreateVessel("ten_checks", "usr_checks", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_checks",
                        UserId = "usr_checks",
                        Name = "Build Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = "echo $$ > shell.pid; sleep 60"
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_checks", "usr_checks", false, false, "UnitTest");
                    bool cancelled = false;
                    using (CancellationTokenSource cancel = new CancellationTokenSource())
                    {
                        Task<CheckRun> running = checkRuns.RunAsync(auth, new CheckRunRequest
                        {
                            VesselId = vessel.Id,
                            Type = CheckRunTypeEnum.Build,
                            Label = "Build"
                        }, cancel.Token);

                        DateTime started = DateTime.UtcNow;
                        while (!File.Exists(pidFile) && DateTime.UtcNow - started < TimeSpan.FromSeconds(20))
                            await Task.Delay(50).ConfigureAwait(false);
                        AssertTrue(File.Exists(pidFile), "the command started");
                        cancel.Cancel();
                        try
                        {
                            await running.ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            cancelled = true;
                        }
                    }

                    AssertTrue(cancelled, "the cancellation propagates");
                    int pid = Int32.Parse(File.ReadAllText(pidFile).Trim());
                    bool gone = false;
                    DateTime deadline = DateTime.UtcNow.AddSeconds(5);
                    while (!gone && DateTime.UtcNow < deadline)
                    {
                        try
                        {
                            using (System.Diagnostics.Process shell = System.Diagnostics.Process.GetProcessById(pid)) gone = shell.HasExited;
                        }
                        catch (ArgumentException)
                        {
                            gone = true;
                        }
                        if (!gone) await Task.Delay(50).ConfigureAwait(false);
                    }
                    AssertTrue(gone, "the check command's shell is stopped");
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("RunAsync does not collect an expected artifact from a sibling directory that shares the working directory's name prefix", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_checks", "usr_checks").ConfigureAwait(false);

                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-run-" + Guid.NewGuid().ToString("N"));
                string siblingDirectory = workingDirectory + "-backup";
                Directory.CreateDirectory(Path.Combine(workingDirectory, "artifacts"));
                Directory.CreateDirectory(siblingDirectory);

                try
                {
                    await File.WriteAllTextAsync(Path.Combine(workingDirectory, "artifacts", "existing.txt"), "artifact").ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(siblingDirectory, "secret.txt"), "outside").ConfigureAwait(false);
                    string siblingRelative = "../" + Path.GetFileName(siblingDirectory) + "/secret.txt";

                    Vessel vessel = CreateVessel("ten_checks", "usr_checks", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_checks",
                        UserId = "usr_checks",
                        Name = "Build Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = "dotnet --version",
                        ExpectedArtifacts = new List<string> { "artifacts/existing.txt", siblingRelative }
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_checks", "usr_checks", false, false, "UnitTest");
                    CheckRun run = await checkRuns.RunAsync(auth, new CheckRunRequest
                    {
                        VesselId = vessel.Id,
                        Type = CheckRunTypeEnum.Build,
                        Label = "Build"
                    }).ConfigureAwait(false);

                    AssertEqual(CheckRunStatusEnum.Passed, run.Status);
                    AssertEqual(1, run.Artifacts.Count, "only the artifact inside the working directory is collected");
                    AssertEqual("artifacts/existing.txt", run.Artifacts[0].Path);
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                    TryDeleteDirectory(siblingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("RunPendingOrNewAsync resolves matching pending run in-place", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_pending", "usr_pending").ConfigureAwait(false);

                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-pending-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);

                try
                {
                    Vessel vessel = CreateVessel("ten_pending", "usr_pending", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_pending",
                        UserId = "usr_pending",
                        Name = "Pending Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = "dotnet --version"
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    CheckRun pending = new CheckRun
                    {
                        TenantId = "ten_pending",
                        UserId = "usr_pending",
                        VesselId = vessel.Id,
                        WorkflowProfileId = profile.Id,
                        Type = CheckRunTypeEnum.Build,
                        Status = CheckRunStatusEnum.Pending,
                        Label = "Build",
                        Command = "dotnet --version"
                    };
                    await testDb.Driver.CheckRuns.CreateAsync(pending).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_pending", "usr_pending", false, false, "UnitTest");
                    CheckRun run = await checkRuns.RunPendingOrNewAsync(auth, new CheckRunRequest
                    {
                        VesselId = vessel.Id,
                        WorkflowProfileId = profile.Id,
                        Type = CheckRunTypeEnum.Build,
                        Label = "Build"
                    }).ConfigureAwait(false);

                    AssertEqual(pending.Id, run.Id);
                    AssertEqual(CheckRunStatusEnum.Passed, run.Status);
                    AssertEqual(0, run.ExitCode ?? -1);
                    AssertTrue(run.StartedUtc.HasValue, "Expected pending run to be started.");
                    AssertTrue(run.CompletedUtc.HasValue, "Expected pending run to be completed.");

                    EnumerationResult<CheckRun> allRuns = await testDb.Driver.CheckRuns.EnumerateAsync(new CheckRunQuery
                    {
                        TenantId = "ten_pending",
                        UserId = "usr_pending",
                        VesselId = vessel.Id,
                        PageNumber = 1,
                        PageSize = 10
                    }).ConfigureAwait(false);
                    AssertEqual(1L, allRuns.TotalRecords);
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("RunPendingAsync keeps host-slot wait pending and separate from execution duration", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_check_queue", "usr_check_queue").ConfigureAwait(false);

                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-queue-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);

                IDisposable? hostSlot = null;
                try
                {
                    Vessel vessel = CreateVessel("ten_check_queue", "usr_check_queue", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_check_queue",
                        UserId = "usr_check_queue",
                        Name = "Queued Check Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = "dotnet --version"
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    CheckRun pending = new CheckRun
                    {
                        TenantId = "ten_check_queue",
                        UserId = "usr_check_queue",
                        VesselId = vessel.Id,
                        WorkflowProfileId = profile.Id,
                        Type = CheckRunTypeEnum.Build,
                        Status = CheckRunStatusEnum.Pending,
                        Label = "Queued Build",
                        Command = "dotnet --version",
                        CreatedUtc = DateTime.UtcNow
                    };
                    await testDb.Driver.CheckRuns.CreateAsync(pending).ConfigureAwait(false);

                    hostSlot = await HostWideCommandLock.AcquireAsync().ConfigureAwait(false);
                    AuthContext auth = AuthContext.Authenticated("ten_check_queue", "usr_check_queue", false, false, "UnitTest");
                    Task<CheckRun> executionTask = checkRuns.RunPendingAsync(auth, pending.Id);

                    await Task.Delay(750).ConfigureAwait(false);
                    CheckRun? whileQueued = await testDb.Driver.CheckRuns.ReadAsync(pending.Id).ConfigureAwait(false);
                    bool completedWhileQueued = executionTask.IsCompleted;

                    hostSlot.Dispose();
                    hostSlot = null;
                    CheckRun completed = await executionTask.ConfigureAwait(false);
                    long queueDurationMs = completed.QueueDurationMs ?? -1;
                    long executionDurationMs = completed.DurationMs ?? -1;

                    AssertNotNull(whileQueued);
                    AssertEqual(CheckRunStatusEnum.Pending, whileQueued!.Status, "A run that waits for the host slot must stay pending.");
                    AssertNull(whileQueued.StartedUtc, "StartedUtc must identify command start, not queue admission.");
                    AssertTrue(whileQueued.SlotRequestedUtc.HasValue, "A run waiting for the host slot must record when it asked for the slot.");
                    AssertTrue(whileQueued.SlotRequestedUtc!.Value >= pending.CreatedUtc, "The slot request follows creation.");
                    AssertTrue(completed.StartedUtc!.Value >= completed.SlotRequestedUtc!.Value.AddMilliseconds(700),
                        "Command start must follow the slot request by the measured host-slot wait.");
                    AssertFalse(completedWhileQueued, "The command must not execute while another caller holds the host slot.");
                    AssertEqual(CheckRunStatusEnum.Passed, completed.Status);
                    AssertTrue(queueDurationMs >= 700,
                        "QueueDurationMs must include the measured host-slot wait.");
                    AssertTrue(executionDurationMs >= 0 && executionDurationMs < queueDurationMs,
                        "DurationMs must exclude the longer host-slot wait.");

                    if (!OperatingSystem.IsWindows())
                    {
                        // Queue an exclusive holder behind the full run and ahead of its retry.
                        // The retry waits longer than its execution budget, then still fits the
                        // remaining command time. Its wait must remain visible in the output.
                        using CancellationTokenSource fixtureStop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                        CheckRunService bounded = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging,
                            commandTimeout: TimeSpan.FromSeconds(2));
                        string readyFile = Path.Combine(workingDirectory, "full-ready");
                        string releaseFile = Path.Combine(workingDirectory, "full-release");
                        string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
                        profile.GateCommandTimeoutSeconds = 30;
                        profile.UnitTestCommand = "printf '  Failed Sample.Tests.QueueFixture.Case [5 ms]\\nFailed!  - Failed: 1, Passed: 0, Total: 1\\n'; touch "
                            + Quote(readyFile) + "; while [ ! -f " + Quote(releaseFile) + " ]; do sleep 0.01; done; exit 1";
                        profile.IsolatedTestRerunCommand = "sleep 0.05; exit 0";
                        await testDb.Driver.WorkflowProfiles.UpdateAsync(profile).ConfigureAwait(false);
                        CheckRun retryPending = await testDb.Driver.CheckRuns.CreateAsync(new CheckRun
                        {
                            TenantId = vessel.TenantId,
                            UserId = vessel.UserId,
                            VesselId = vessel.Id,
                            WorkflowProfileId = profile.Id,
                            Type = CheckRunTypeEnum.UnitTest,
                            Command = profile.UnitTestCommand
                        }).ConfigureAwait(false);

                        async Task WaitUntilAsync(Func<bool> ready)
                        {
                            while (!ready()) await Task.Delay(10, fixtureStop.Token).ConfigureAwait(false);
                        }

                        IDisposable? retryBlocker = null;
                        Task<IDisposable>? blockerRequest = null;
                        Task<CheckRun>? retriedExecution = null;
                        try
                        {
                            retriedExecution = bounded.RunPendingAsync(auth, retryPending.Id, token: fixtureStop.Token);
                            await WaitUntilAsync(() => File.Exists(readyFile)).ConfigureAwait(false);
                            string blockerKey = "retry-budget-holder-" + Guid.NewGuid().ToString("N");
                            blockerRequest = HostWideCommandLock.AcquireAloneAsync(blockerKey, "retry execution budget test", fixtureStop.Token);
                            await WaitUntilAsync(() => HostWideCommandLock.Snapshot().FindWaiter(blockerKey) != null).ConfigureAwait(false);
                            await File.WriteAllTextAsync(releaseFile, "release", fixtureStop.Token).ConfigureAwait(false);
                            retryBlocker = await blockerRequest.ConfigureAwait(false);
                            blockerRequest = null;
                            await WaitUntilAsync(() => HostWideCommandLock.Snapshot().FindWaiter(retryPending.Id) != null).ConfigureAwait(false);
                            await Task.Delay(2100, fixtureStop.Token).ConfigureAwait(false);
                            retryBlocker.Dispose();
                            retryBlocker = null;
                            CheckRun retried = await retriedExecution.ConfigureAwait(false);
                            retriedExecution = null;
                            AssertEqual(CheckRunStatusEnum.Passed, retried.Status,
                                "Retry-slot wait does not consume the shared execution budget.");
                            System.Text.RegularExpressions.Match timing = System.Text.RegularExpressions.Regex.Match(
                                retried.Output ?? String.Empty, "command_execution_ms=([0-9]+); retry_slot_wait_ms=([0-9]+)");
                            AssertTrue(timing.Success, "The result exposes command time and retry wait separately.");
                            AssertTrue(Int64.Parse(timing.Groups[1].Value) < 2000, "The commands fit the two-second execution budget.");
                            AssertTrue(Int64.Parse(timing.Groups[2].Value) >= 2000, "The measured retry wait exceeds that budget.");
                            AssertTrue((retried.DurationMs ?? 0) >= 2000, "The wall duration includes the retry wait.");
                        }
                        finally
                        {
                            fixtureStop.Cancel();
                            retryBlocker?.Dispose();
                            if (blockerRequest != null)
                            {
                                try { (await blockerRequest.ConfigureAwait(false)).Dispose(); }
                                catch (OperationCanceledException) { }
                            }
                            if (retriedExecution != null)
                            {
                                try { await retriedExecution.ConfigureAwait(false); }
                                catch (OperationCanceledException) { }
                            }
                        }
                    }
                }
                finally
                {
                    hostSlot?.Dispose();
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            // A command that times out ran for the whole timeout. Its record says so, the same as a command
            // that exited: the run time is the time from start to completion on every terminal path.
            await RunTest("A check whose command times out records the time it ran, not zero", async () =>
            {
                if (OperatingSystem.IsWindows()) return;
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging, commandTimeout: TimeSpan.FromSeconds(1));
                CheckRunService defaultTimeouts = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);
                WorkflowProfile declaredBudget = new WorkflowProfile { GateCommandTimeoutSeconds = 600 };
                AssertEqual(TimeSpan.FromMinutes(10), defaultTimeouts.ResolveCheckCommandTimeout(declaredBudget, CheckRunTypeEnum.Build),
                    "An explicit profile budget covers a Build Check.");
                AssertEqual(TimeSpan.FromMinutes(10), defaultTimeouts.ResolveCheckCommandTimeout(declaredBudget, CheckRunTypeEnum.UnitTest),
                    "An explicit profile budget covers a UnitTest Check.");
                AssertEqual(CheckRunService.DefaultCommandTimeout, defaultTimeouts.ResolveCheckCommandTimeout(null, CheckRunTypeEnum.UnitTest),
                    "An undeclared Check retains the existing default.");
                AssertEqual(CheckRunService.DefaultCommandTimeout, defaultTimeouts.ResolveCheckCommandTimeout(declaredBudget, CheckRunTypeEnum.Deploy),
                    "A deployment keeps its separate default command timeout.");
                AssertEqual(TimeSpan.FromSeconds(1), checkRuns.ResolveCheckCommandTimeout(declaredBudget, CheckRunTypeEnum.UnitTest),
                    "The positive constructor override remains authoritative.");

                await EnsureTenantAndUserAsync(testDb, "ten_check_timeout", "usr_check_timeout").ConfigureAwait(false);
                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-timeout-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);
                try
                {
                    Vessel vessel = CreateVessel("ten_check_timeout", "usr_check_timeout", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                    string timeoutCommand = "printf 'timeout-stdout\\n'; printf 'timeout-stderr\\n' >&2; "
                        + "printf '  Failed Sample.Tests.TimeoutFixture.Partial_result [5 ms]\\nFailed!  - Failed:     1, Passed:     0, Total:     1\\n'; sleep 20";
                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_check_timeout",
                        UserId = "usr_check_timeout",
                        Name = "Timeout Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = timeoutCommand,
                        UnitTestCommand = timeoutCommand,
                        IsolatedTestRerunCommand = "printf 'unexpected-timeout-rerun\\n'; exit 0"
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    CheckRun pending = await testDb.Driver.CheckRuns.CreateAsync(new CheckRun
                    {
                        TenantId = "ten_check_timeout",
                        UserId = "usr_check_timeout",
                        VesselId = vessel.Id,
                        WorkflowProfileId = profile.Id,
                        Type = CheckRunTypeEnum.Build,
                        Status = CheckRunStatusEnum.Pending,
                        Label = "Timed-out Build",
                        Command = profile.BuildCommand
                    }).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_check_timeout", "usr_check_timeout", false, false, "UnitTest");
                    CheckRun completed = await checkRuns.RunPendingAsync(auth, pending.Id).ConfigureAwait(false);

                    AssertEqual(CheckRunStatusEnum.Failed, completed.Status);
                    AssertContains("timed out", completed.Output ?? String.Empty, "the record names the timeout");
                    AssertContains("timeout-stdout", completed.Output ?? String.Empty, "A pending timeout retains bounded stdout.");
                    AssertContains("timeout-stderr", completed.Output ?? String.Empty, "A pending timeout retains bounded stderr.");
                    AssertNotNull(completed.StartedUtc, "the command started");
                    AssertNotNull(completed.CompletedUtc);
                    long expected = Convert.ToInt64(Math.Round((completed.CompletedUtc!.Value - completed.StartedUtc!.Value).TotalMilliseconds));
                    AssertEqual(expected, completed.DurationMs, "the run time is the time from start to completion");
                    AssertTrue((completed.DurationMs ?? 0) >= 900, "the command ran for its one-second timeout: " + completed.DurationMs);
                    AssertContains("Check slot wait: vessel_wait_ms=", completed.Output ?? String.Empty, "a pending run records its slot wait");

                    CheckRun directTimeout = await checkRuns.RunAsync(auth, new CheckRunRequest
                    {
                        VesselId = vessel.Id,
                        WorkflowProfileId = profile.Id,
                        Type = CheckRunTypeEnum.UnitTest
                    }).ConfigureAwait(false);
                    AssertEqual(CheckRunStatusEnum.Failed, directTimeout.Status);
                    AssertEqual(-1, directTimeout.ExitCode);
                    AssertContains("timeout-stdout", directTimeout.Output ?? String.Empty, "A direct timeout retains bounded stdout.");
                    AssertContains("timeout-stderr", directTimeout.Output ?? String.Empty, "A direct timeout retains bounded stderr.");
                    AssertContains("timed out", directTimeout.Output ?? String.Empty);
                    AssertTrue(!(directTimeout.Output ?? String.Empty).Contains("--- ISOLATED RE-RUN:", StringComparison.Ordinal),
                        "Partial failure names from an interrupted suite must not trigger an isolated pass.");
                    AssertContains("command_execution_ms=", directTimeout.Output ?? String.Empty);
                    AssertContains("Check slot wait: vessel_wait_ms=", directTimeout.Output ?? String.Empty, "a direct run records its slot wait");
                    AssertContains("Check test timing: none (no fresh TRX artifact)", directTimeout.Output ?? String.Empty, "a test run without a TRX artifact says so");
                    AssertFalse((completed.Output ?? String.Empty).Contains("Check test timing:", StringComparison.Ordinal), "a Build run carries no test timing line");
                    AssertTrue((directTimeout.DurationMs ?? 0) >= 900);
                    AssertTrue(directTimeout.SatisfiedBy == null, "A timeout is an executed failure, not reused proof.");

                    // The declared execution budget belongs to the full run and its isolated retry
                    // together. Each command below fits one second on its own; both do not.
                    const string failingName = "Sample.Tests.BudgetFixture.Completes_within_bound";
                    profile.GateCommandTimeoutSeconds = 30;
                    profile.UnitTestCommand = "sleep 0.65; printf '  Failed " + failingName
                        + " [5 ms]\\nFailed!  - Failed:     1, Passed:     0, Total:     1\\n'; exit 1";
                    string retryStartedFile = Path.Combine(workingDirectory, "retry-started");
                    string quotedRetryStartedFile = "'" + retryStartedFile.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
                    profile.IsolatedTestRerunCommand = "touch " + quotedRetryStartedFile
                        + "; printf 'retry-timeout-stdout\\n'; printf 'retry-timeout-stderr\\n' >&2; sleep 0.65; printf 'retry finished\\n'; exit 0";
                    await testDb.Driver.WorkflowProfiles.UpdateAsync(profile).ConfigureAwait(false);

                    CheckRun retryPending = await testDb.Driver.CheckRuns.CreateAsync(new CheckRun
                    {
                        TenantId = vessel.TenantId,
                        UserId = vessel.UserId,
                        VesselId = vessel.Id,
                        WorkflowProfileId = profile.Id,
                        Type = CheckRunTypeEnum.UnitTest,
                        Status = CheckRunStatusEnum.Pending,
                        Command = profile.UnitTestCommand
                    }).ConfigureAwait(false);
                    CheckRun retriedPending = await checkRuns.RunPendingAsync(auth, retryPending.Id).ConfigureAwait(false);
                    bool pendingEnteredRetry = File.Exists(retryStartedFile);
                    File.Delete(retryStartedFile);
                    CheckRun retriedNew = await checkRuns.RunAsync(auth, new CheckRunRequest
                    {
                        VesselId = vessel.Id,
                        WorkflowProfileId = profile.Id,
                        Type = CheckRunTypeEnum.UnitTest
                    }).ConfigureAwait(false);
                    AssertTrue(pendingEnteredRetry && File.Exists(retryStartedFile),
                        "Both over-budget cases must enter the isolated retry; an initial-command timeout is not this proof.");
                    AssertTrue(retriedPending.Status == CheckRunStatusEnum.Failed && retriedNew.Status == CheckRunStatusEnum.Failed,
                        "Both execution paths must refuse a retry that exceeds the shared one-second budget; pending="
                        + retriedPending.Status + ", new=" + retriedNew.Status);
                    foreach (CheckRun retried in new[] { retriedPending, retriedNew })
                    {
                        AssertContains("timed out", retried.Output ?? String.Empty, "the retry names its exhausted remaining timeout");
                        AssertContains(failingName, retried.Output ?? String.Empty, "The full command failed the named test before retry.");
                        AssertContains("retry-timeout-stdout", retried.Output ?? String.Empty, "An interrupted retry retains its stdout.");
                        AssertContains("retry-timeout-stderr", retried.Output ?? String.Empty, "An interrupted retry retains its stderr.");
                        AssertTrue((retried.DurationMs ?? 0) >= 900, "the final duration includes full and retry execution");
                    }

                    profile.UnitTestCommand = profile.UnitTestCommand.Replace("sleep 0.65", "sleep 0.1", StringComparison.Ordinal);
                    profile.IsolatedTestRerunCommand = profile.IsolatedTestRerunCommand.Replace("sleep 0.65", "sleep 0.1", StringComparison.Ordinal);
                    await testDb.Driver.WorkflowProfiles.UpdateAsync(profile).ConfigureAwait(false);
                    CheckRun fittingRetry = await checkRuns.RunAsync(auth, new CheckRunRequest
                    {
                        VesselId = vessel.Id,
                        WorkflowProfileId = profile.Id,
                        Type = CheckRunTypeEnum.UnitTest
                    }).ConfigureAwait(false);
                    AssertEqual(CheckRunStatusEnum.Passed, fittingRetry.Status, "A retry that fits the remaining budget may pass.");
                    AssertContains("The full run failed", fittingRetry.Summary ?? String.Empty,
                        "The passing retry must retain the full run's failure.");
                    AssertTrue((fittingRetry.DurationMs ?? 0) >= 150, "The passing result includes both executed commands.");
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            // A definition-of-done gate and the check armed for the same voyage run the same full suite. When the
            // gate already passed that command on that commit, the check names the gate instead of running again.
            // The stored record carries that gate as structured evidence and no run time, so no reader can take a
            // check that ran nothing for a real pass.
            await RunTest("An armed check of a voyage is satisfied by a gate that passed the same command on the same commit, records that gate and no run time, and runs otherwise", async () =>
            {
                if (OperatingSystem.IsWindows()) return;
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_gate_reuse", "usr_gate_reuse").ConfigureAwait(false);
                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-gate-reuse-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);
                string reviewed = new string('d', 40);
                try
                {
                    Vessel vessel = CreateVessel("ten_gate_reuse", "usr_gate_reuse", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    // The command fails when it runs, so a Passed record proves it did not run.
                    string unitTest = "echo suite-ran; exit 7";
                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_gate_reuse",
                        UserId = "usr_gate_reuse",
                        Name = "Gate Reuse Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        UnitTestCommand = unitTest
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);
                    Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("gate-reuse-voyage") { TenantId = "ten_gate_reuse", UserId = "usr_gate_reuse" }).ConfigureAwait(false);

                    DateTime gatePassedUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
                    DefinitionOfDoneCommandPasses.Record(new DefinitionOfDoneCommandPass
                    {
                        MissionId = "msn_gate_reuse",
                        VesselId = vessel.Id,
                        CommitHash = reviewed,
                        Label = "unit-test",
                        Command = unitTest,
                        EnvironmentFingerprint = DefinitionOfDoneCommandPasses.FingerprintEnvironment(new Dictionary<string, string>
                        { [BuildServerEnvironment.TelemetryOptOutVariable] = "1" }),
                        CompletedUtc = gatePassedUtc
                    });

                    CheckRun ArmedAt(string commit) => new CheckRun
                    {
                        TenantId = "ten_gate_reuse",
                        UserId = "usr_gate_reuse",
                        VesselId = vessel.Id,
                        VoyageId = voyage.Id,
                        WorkflowProfileId = profile.Id,
                        Type = CheckRunTypeEnum.UnitTest,
                        Source = CheckRunSourceEnum.Armada,
                        Status = CheckRunStatusEnum.Pending,
                        Label = "UnitTest (armed at dispatch)",
                        BranchName = "armada/worker/msn-reuse",
                        CommitHash = commit
                    };

                    AuthContext auth = AuthContext.Authenticated("ten_gate_reuse", "usr_gate_reuse", false, false, "UnitTest");
                    CheckRun same = await testDb.Driver.CheckRuns.CreateAsync(ArmedAt(reviewed)).ConfigureAwait(false);
                    CheckRun satisfied = await checkRuns.RunPendingAsync(auth, same.Id).ConfigureAwait(false);
                    AssertEqual(CheckRunStatusEnum.Passed, satisfied.Status, "a gate pass of the same command on the same commit satisfies the check: " + satisfied.Output);
                    AssertContains("msn_gate_reuse", satisfied.Summary ?? String.Empty, "the record names the gate that satisfied it");
                    AssertFalse((satisfied.Output ?? String.Empty).Contains("suite-ran", StringComparison.Ordinal), "the command did not run again");

                    CheckRun stored = (await testDb.Driver.CheckRuns.ReadAsync(same.Id).ConfigureAwait(false))!;
                    AssertNotNull(stored.SatisfiedBy, "the stored record names the run it took its result from");
                    AssertEqual(CheckRunSatisfiedBy.DefinitionOfDoneGate, stored.SatisfiedBy!.Kind);
                    AssertEqual("msn_gate_reuse", stored.SatisfiedBy.MissionId, "the source is the gate's mission");
                    AssertEqual(reviewed, stored.SatisfiedBy.CommitHash, "the source ran on the reviewed commit");
                    AssertEqual("unit-test", stored.SatisfiedBy.Label);
                    AssertEqual(gatePassedUtc, stored.SatisfiedBy.PassedUtc.ToUniversalTime(), "the source pass time is the gate's");
                    AssertNull(stored.DurationMs, "a check that ran no command has no run time, not a zero one");
                    AssertNotNull(CheckRunSummaryView.From(stored).SatisfiedBy, "get_check_run shows the source run");

                    // The same source and command do not establish proof under a newly declared
                    // execution budget. Neither may an explicit caller override adopt that proof.
                    profile.GateCommandTimeoutSeconds = 600;
                    await testDb.Driver.WorkflowProfiles.UpdateAsync(profile).ConfigureAwait(false);
                    CheckRun budgetChanged = await testDb.Driver.CheckRuns.CreateAsync(ArmedAt(reviewed)).ConfigureAwait(false);
                    CheckRun afterBudgetChange = await checkRuns.RunPendingAsync(auth, budgetChanged.Id).ConfigureAwait(false);
                    profile.GateCommandTimeoutSeconds = null;
                    await testDb.Driver.WorkflowProfiles.UpdateAsync(profile).ConfigureAwait(false);
                    CheckRunService shortBudget = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging,
                        commandTimeout: TimeSpan.FromSeconds(1));
                    CheckRun overridden = await testDb.Driver.CheckRuns.CreateAsync(ArmedAt(reviewed)).ConfigureAwait(false);
                    CheckRun afterOverride = await shortBudget.RunPendingAsync(auth, overridden.Id).ConfigureAwait(false);
                    foreach (CheckRun incompatible in new[] { afterBudgetChange, afterOverride })
                    {
                        AssertEqual(CheckRunStatusEnum.Failed, incompatible.Status,
                            "An unbudgeted gate pass cannot satisfy a Check with a declared or caller-overridden execution budget.");
                        AssertContains("suite-ran", incompatible.Output ?? String.Empty,
                            "The Check executes its real command instead of adopting incompatible cached proof.");
                        AssertNull(incompatible.SatisfiedBy, "Incompatible cached proof is not recorded as the Check's source.");
                        AssertNotNull(incompatible.DurationMs, "The executed Check records its own duration.");
                    }

                    string queuedCommit = new string('f', 40);
                    CheckRun queued = await testDb.Driver.CheckRuns.CreateAsync(ArmedAt(queuedCommit)).ConfigureAwait(false);
                    Task<CheckRun> queuedRun;
                    IDisposable hostSlot = await HostWideCommandLock.AcquireAloneAsync("gate-pass-holder", "gate completing ahead of a check", CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        queuedRun = checkRuns.RunPendingAsync(auth, queued.Id);
                        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
                        while (!HostWideCommandLock.Snapshot().Waiters.Any(waiter => waiter.Key == queued.Id)
                            && DateTime.UtcNow < deadline)
                            await Task.Delay(10).ConfigureAwait(false);
                        AssertTrue(HostWideCommandLock.Snapshot().Waiters.Any(waiter => waiter.Key == queued.Id), "the check reached the slot wait before the gate passed");
                        DefinitionOfDoneCommandPasses.Record(new DefinitionOfDoneCommandPass
                        {
                            MissionId = "msn_gate_queued",
                            VesselId = vessel.Id,
                            CommitHash = queuedCommit,
                            Label = "unit-test",
                            Command = unitTest,
                            EnvironmentFingerprint = DefinitionOfDoneCommandPasses.FingerprintEnvironment(new Dictionary<string, string>
                            { [BuildServerEnvironment.TelemetryOptOutVariable] = "1" }),
                            CompletedUtc = gatePassedUtc
                        });
                    }
                    finally
                    {
                        hostSlot.Dispose();
                    }

                    CheckRun satisfiedAfterWait = await queuedRun.ConfigureAwait(false);
                    AssertEqual(CheckRunStatusEnum.Passed, satisfiedAfterWait.Status, "a gate pass published during the slot wait satisfies the check: " + satisfiedAfterWait.Output);
                    AssertNotNull(satisfiedAfterWait.SatisfiedBy);
                    AssertEqual("msn_gate_queued", satisfiedAfterWait.SatisfiedBy!.MissionId);
                    AssertFalse((satisfiedAfterWait.Output ?? String.Empty).Contains("suite-ran", StringComparison.Ordinal), "the queued check did not run the suite again");
                    AssertNull(satisfiedAfterWait.DurationMs);

                    string wrongEnvironmentCommit = new string('b', 40);
                    DefinitionOfDoneCommandPasses.Record(new DefinitionOfDoneCommandPass
                    {
                        MissionId = "msn_gate_wrong_environment", VesselId = vessel.Id, CommitHash = wrongEnvironmentCommit,
                        Label = "unit-test", Command = unitTest,
                        EnvironmentFingerprint = DefinitionOfDoneCommandPasses.FingerprintEnvironment(new Dictionary<string, string>
                        { [BuildServerEnvironment.TelemetryOptOutVariable] = "0" }), CompletedUtc = gatePassedUtc
                    });
                    CheckRun wrongEnvironment = await testDb.Driver.CheckRuns.CreateAsync(ArmedAt(wrongEnvironmentCommit)).ConfigureAwait(false);
                    CheckRun rejectedEnvironment = await checkRuns.RunPendingAsync(auth, wrongEnvironment.Id).ConfigureAwait(false);
                    AssertEqual(CheckRunStatusEnum.Failed, rejectedEnvironment.Status, "A different effective environment cannot satisfy the Check.");
                    AssertNull(rejectedEnvironment.SatisfiedBy);
                    AssertContains("suite-ran", rejectedEnvironment.Output ?? String.Empty);

                    CheckRun other = await testDb.Driver.CheckRuns.CreateAsync(ArmedAt(new string('e', 40))).ConfigureAwait(false);
                    CheckRun ran = await checkRuns.RunPendingAsync(auth, other.Id).ConfigureAwait(false);
                    AssertEqual(CheckRunStatusEnum.Failed, ran.Status, "a check of another commit runs its command");
                    AssertContains("suite-ran", ran.Output ?? String.Empty, "the command ran");
                    AssertNull(ran.SatisfiedBy, "a check that ran its command names no other run");
                    AssertNotNull(ran.DurationMs, "a check that ran its command has a run time");
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            // A captain's run_check must not time out while the check waits for the host slot: the call
            // returns the unfinished record, names where it waits, and the check still finishes.
            await RunTest("RunWithinAsync returns a check still waiting for the host slot and finishes it in the background", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_check_within", "usr_check_within").ConfigureAwait(false);

                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-within-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);

                IDisposable? hostSlot = null;
                try
                {
                    Vessel vessel = CreateVessel("ten_check_within", "usr_check_within", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_check_within",
                        UserId = "usr_check_within",
                        Name = "Bounded Wait Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = "dotnet --version"
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    hostSlot = await HostWideCommandLock.AcquireAsync("holder_probe", "another vessel's gate", CancellationToken.None).ConfigureAwait(false);
                    AuthContext auth = AuthContext.Authenticated("ten_check_within", "usr_check_within", false, false, "UnitTest");
                    CheckRun returned = await checkRuns.RunWithinAsync(auth, new CheckRunRequest
                    {
                        VesselId = vessel.Id,
                        WorkflowProfileId = profile.Id,
                        Type = CheckRunTypeEnum.Build
                    }, TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);

                    AssertEqual(CheckRunStatusEnum.Pending, returned.Status, "the call returns while the check waits for the slot");
                    CheckRunSlotWait? wait = CheckRunSummaryView.From(returned, 40, HostWideCommandLock.Snapshot()).SlotWait;
                    AssertNotNull(wait, "an unfinished check reports its slot wait");
                    AssertEqual("WaitingForSlot", wait!.State);
                    AssertEqual(1, wait.Position, "the check is first in line");
                    AssertEqual("another vessel's gate", wait.HolderDescription, "the wait names what holds the slot");
                    AssertContains("not a code defect", wait.Guidance);

                    hostSlot.Dispose();
                    hostSlot = null;
                    DateTime deadline = DateTime.UtcNow.AddSeconds(60);
                    CheckRun? finished = null;
                    while (DateTime.UtcNow < deadline)
                    {
                        finished = await testDb.Driver.CheckRuns.ReadAsync(returned.Id).ConfigureAwait(false);
                        if (finished != null && finished.Status != CheckRunStatusEnum.Pending && finished.Status != CheckRunStatusEnum.Running) break;
                        await Task.Delay(50).ConfigureAwait(false);
                    }

                    AssertEqual(CheckRunStatusEnum.Passed, finished!.Status, "the check finishes its own record after the call returned");
                    AssertNull(CheckRunSlotWait.Describe(finished, HostWideCommandLock.Snapshot()), "a finished check reports no wait");
                }
                finally
                {
                    hostSlot?.Dispose();
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("RunPendingAsync fails unresolved placeholder command instead of passing", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_pending_placeholder", "usr_pending_placeholder").ConfigureAwait(false);

                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-pending-placeholder-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);

                try
                {
                    Vessel vessel = CreateVessel("ten_pending_placeholder", "usr_pending_placeholder", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    CheckRun pending = new CheckRun
                    {
                        TenantId = "ten_pending_placeholder",
                        UserId = "usr_pending_placeholder",
                        VesselId = vessel.Id,
                        Type = CheckRunTypeEnum.Build,
                        Status = CheckRunStatusEnum.Pending,
                        Label = "Build"
                    };
                    await testDb.Driver.CheckRuns.CreateAsync(pending).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_pending_placeholder", "usr_pending_placeholder", false, false, "UnitTest");
                    CheckRun run = await checkRuns.RunPendingAsync(auth, pending.Id).ConfigureAwait(false);

                    AssertEqual(pending.Id, run.Id);
                    AssertEqual(CheckRunStatusEnum.Failed, run.Status);
                    AssertEqual(-1, run.ExitCode ?? 0);
                    AssertContains("workflow profile", run.Output ?? String.Empty);

                    EnumerationResult<CheckRun> allRuns = await testDb.Driver.CheckRuns.EnumerateAsync(new CheckRunQuery
                    {
                        TenantId = "ten_pending_placeholder",
                        UserId = "usr_pending_placeholder",
                        VesselId = vessel.Id,
                        PageNumber = 1,
                        PageSize = 10
                    }).ConfigureAwait(false);
                    AssertEqual(1L, allRuns.TotalRecords);
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("RetryAsync blocks deployment-linked pending checks outside deployment workflow", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_deploy_guard", "usr_deploy_guard").ConfigureAwait(false);

                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-deploy-guard-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);

                try
                {
                    Vessel vessel = CreateVessel("ten_deploy_guard", "usr_deploy_guard", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                    Deployment deployment = new Deployment
                    {
                        TenantId = "ten_deploy_guard",
                        UserId = "usr_deploy_guard",
                        VesselId = vessel.Id,
                        Title = "Guarded deployment",
                        EnvironmentName = "staging",
                        Status = DeploymentStatusEnum.PendingApproval,
                        ApprovalRequired = true
                    };
                    await testDb.Driver.Deployments.CreateAsync(deployment).ConfigureAwait(false);

                    CheckRun pending = new CheckRun
                    {
                        TenantId = "ten_deploy_guard",
                        UserId = "usr_deploy_guard",
                        VesselId = vessel.Id,
                        DeploymentId = deployment.Id,
                        Type = CheckRunTypeEnum.Deploy,
                        Status = CheckRunStatusEnum.Pending,
                        Label = "Deploy staging",
                        Command = "dotnet --version"
                    };
                    await testDb.Driver.CheckRuns.CreateAsync(pending).ConfigureAwait(false);

                    CheckRun pendingVerification = new CheckRun
                    {
                        TenantId = "ten_deploy_guard",
                        UserId = "usr_deploy_guard",
                        VesselId = vessel.Id,
                        DeploymentId = deployment.Id,
                        Type = CheckRunTypeEnum.DeploymentVerification,
                        Status = CheckRunStatusEnum.Pending,
                        Label = "Verify staging",
                        Command = "dotnet --version"
                    };
                    await testDb.Driver.CheckRuns.CreateAsync(pendingVerification).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_deploy_guard", "usr_deploy_guard", false, false, "UnitTest");
                    await AssertThrowsAsync<InvalidOperationException>(async () =>
                    {
                        await checkRuns.RetryAsync(auth, pending.Id).ConfigureAwait(false);
                    }).ConfigureAwait(false);

                    await AssertThrowsAsync<InvalidOperationException>(async () =>
                    {
                        await checkRuns.RetryAsync(auth, pendingVerification.Id).ConfigureAwait(false);
                    }).ConfigureAwait(false);

                    CheckRun? readBack = await testDb.Driver.CheckRuns.ReadAsync(pending.Id).ConfigureAwait(false);
                    AssertNotNull(readBack);
                    AssertEqual(CheckRunStatusEnum.Pending, readBack!.Status);

                    CheckRun? verificationReadBack = await testDb.Driver.CheckRuns.ReadAsync(pendingVerification.Id).ConfigureAwait(false);
                    AssertNotNull(verificationReadBack);
                    AssertEqual(CheckRunStatusEnum.Pending, verificationReadBack!.Status);
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("RunAsync refuses a command override from a caller that is not a global administrator and starts no process", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_override", "usr_override").ConfigureAwait(false);
                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-override-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);

                try
                {
                    Vessel vessel = CreateVessel("ten_override", "usr_override", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                    string marker = Path.Combine(workingDirectory, "override-ran.txt");

                    foreach (AuthContext caller in new[]
                    {
                        AuthContext.Authenticated("ten_override", "usr_override", false, true, "UnitTest"),
                        AuthContext.Authenticated("ten_override", "usr_override", false, false, "UnitTest")
                    })
                    {
                        UnauthorizedAccessException? refused = null;
                        try
                        {
                            await checkRuns.RunAsync(caller, new CheckRunRequest
                            {
                                VesselId = vessel.Id,
                                Type = CheckRunTypeEnum.Build,
                                CommandOverride = BuildWriteMarkerCommand(marker)
                            }).ConfigureAwait(false);
                        }
                        catch (UnauthorizedAccessException ex)
                        {
                            refused = ex;
                        }

                        AssertNotNull(refused, "A command override from a non-global-admin is refused (tenant admin=" + caller.IsTenantAdmin + ")");
                        AssertContains("global administrator", refused!.Message);
                        AssertFalse(File.Exists(marker), "No process ran for the refused override");
                    }

                    EnumerationResult<CheckRun> records = await testDb.Driver.CheckRuns.EnumerateAsync(new CheckRunQuery { VesselId = vessel.Id }).ConfigureAwait(false);
                    AssertEqual(0L, records.TotalRecords, "A refused override creates no check record");

                    AuthContext admin = AuthContext.Authenticated("ten_override", "usr_override", true, false, "UnitTest");
                    CheckRun adminRun = await checkRuns.RunAsync(admin, new CheckRunRequest
                    {
                        VesselId = vessel.Id,
                        Type = CheckRunTypeEnum.Build,
                        CommandOverride = BuildWriteMarkerCommand(marker)
                    }).ConfigureAwait(false);
                    AssertEqual(CheckRunStatusEnum.Passed, adminRun.Status, "A global administrator still runs an override");
                    AssertTrue(File.Exists(marker), "The global administrator's override ran");
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("RunAsync refuses Deploy and Rollback checks outside the deployment workflow", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_run_deploy", "usr_run_deploy").ConfigureAwait(false);
                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-run-deploy-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);

                try
                {
                    Vessel vessel = CreateVessel("ten_run_deploy", "usr_run_deploy", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                    string deployMarker = Path.Combine(workingDirectory, "deployed.txt");
                    string rollbackMarker = Path.Combine(workingDirectory, "rolled-back.txt");
                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_run_deploy",
                        UserId = "usr_run_deploy",
                        Name = "Deploy Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = "dotnet --version",
                        Environments = new List<WorkflowEnvironmentProfile>
                        {
                            new WorkflowEnvironmentProfile
                            {
                                EnvironmentName = "staging",
                                DeployCommand = BuildWriteMarkerCommand(deployMarker),
                                RollbackCommand = BuildWriteMarkerCommand(rollbackMarker)
                            }
                        }
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    Deployment deployment = new Deployment
                    {
                        TenantId = "ten_run_deploy",
                        UserId = "usr_run_deploy",
                        VesselId = vessel.Id,
                        Title = "Approval-gated deployment",
                        EnvironmentName = "staging",
                        Status = DeploymentStatusEnum.PendingApproval,
                        ApprovalRequired = true
                    };
                    await testDb.Driver.Deployments.CreateAsync(deployment).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_run_deploy", "usr_run_deploy", false, true, "UnitTest");
                    foreach (CheckRunTypeEnum type in new[] { CheckRunTypeEnum.Deploy, CheckRunTypeEnum.Rollback })
                    {
                        InvalidOperationException? unlinked = await CaptureAsync<InvalidOperationException>(async () =>
                        {
                            await checkRuns.RunAsync(auth, new CheckRunRequest
                            {
                                VesselId = vessel.Id,
                                Type = type,
                                EnvironmentName = "staging"
                            }).ConfigureAwait(false);
                        }).ConfigureAwait(false);
                        AssertNotNull(unlinked, type + " without a deployment is refused");
                        AssertContains("must be linked to a deployment", unlinked!.Message);

                        InvalidOperationException? linked = await CaptureAsync<InvalidOperationException>(async () =>
                        {
                            await checkRuns.RunAsync(auth, new CheckRunRequest
                            {
                                VesselId = vessel.Id,
                                DeploymentId = deployment.Id,
                                Type = type,
                                EnvironmentName = "staging"
                            }).ConfigureAwait(false);
                        }).ConfigureAwait(false);
                        AssertNotNull(linked, type + " linked to a deployment is refused outside the deployment workflow");
                        AssertContains("deployment workflow", linked!.Message);
                    }

                    AssertFalse(File.Exists(deployMarker), "No deploy command ran outside the deployment workflow");
                    AssertFalse(File.Exists(rollbackMarker), "No rollback command ran outside the deployment workflow");
                    EnumerationResult<CheckRun> records = await testDb.Driver.CheckRuns.EnumerateAsync(new CheckRunQuery { VesselId = vessel.Id }).ConfigureAwait(false);
                    AssertEqual(0L, records.TotalRecords, "A refused deploy creates no check record");
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("RunAsync and ImportAsync refuse a mission, voyage or deployment from another tenant", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_links_own", "usr_links_own").ConfigureAwait(false);
                await EnsureTenantAndUserAsync(testDb, "ten_links_foreign", "usr_links_foreign").ConfigureAwait(false);
                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-links-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);

                try
                {
                    Vessel vessel = CreateVessel("ten_links_own", "usr_links_own", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_links_own",
                        UserId = "usr_links_own",
                        Name = "Links Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = "dotnet --version"
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    Voyage ownVoyage = new Voyage("own voyage") { TenantId = "ten_links_own", UserId = "usr_links_own" };
                    ownVoyage = await testDb.Driver.Voyages.CreateAsync(ownVoyage).ConfigureAwait(false);
                    Voyage foreignVoyage = new Voyage("foreign voyage") { TenantId = "ten_links_foreign", UserId = "usr_links_foreign" };
                    foreignVoyage = await testDb.Driver.Voyages.CreateAsync(foreignVoyage).ConfigureAwait(false);
                    Mission foreignMission = new Mission("foreign mission", "foreign") { TenantId = "ten_links_foreign", UserId = "usr_links_foreign", VoyageId = foreignVoyage.Id };
                    foreignMission = await testDb.Driver.Missions.CreateAsync(foreignMission).ConfigureAwait(false);
                    Vessel foreignVessel = CreateVessel("ten_links_foreign", "usr_links_foreign", workingDirectory);
                    foreignVessel.Name = "Foreign Workflow Vessel";
                    foreignVessel = await testDb.Driver.Vessels.CreateAsync(foreignVessel).ConfigureAwait(false);
                    Deployment foreignDeployment = new Deployment
                    {
                        TenantId = "ten_links_foreign",
                        UserId = "usr_links_foreign",
                        VesselId = foreignVessel.Id,
                        Title = "Foreign deployment",
                        EnvironmentName = "staging",
                        Status = DeploymentStatusEnum.PendingApproval
                    };
                    await testDb.Driver.Deployments.CreateAsync(foreignDeployment).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_links_own", "usr_links_own", false, true, "UnitTest");

                    await AssertThrowsAsync<InvalidOperationException>(async () =>
                    {
                        await checkRuns.ImportAsync(auth, new CheckRunImportRequest
                        {
                            VesselId = vessel.Id,
                            VoyageId = foreignVoyage.Id,
                            Type = CheckRunTypeEnum.Build,
                            Status = CheckRunStatusEnum.Failed
                        }).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    await AssertThrowsAsync<InvalidOperationException>(async () =>
                    {
                        await checkRuns.ImportAsync(auth, new CheckRunImportRequest
                        {
                            VesselId = vessel.Id,
                            MissionId = foreignMission.Id,
                            Type = CheckRunTypeEnum.Build,
                            Status = CheckRunStatusEnum.Passed
                        }).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    await AssertThrowsAsync<InvalidOperationException>(async () =>
                    {
                        await checkRuns.ImportOrUpdateAsync(auth, new CheckRunImportRequest
                        {
                            VesselId = vessel.Id,
                            DeploymentId = foreignDeployment.Id,
                            Type = CheckRunTypeEnum.SmokeTest,
                            Status = CheckRunStatusEnum.Passed
                        }).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    await AssertThrowsAsync<InvalidOperationException>(async () =>
                    {
                        await checkRuns.RunAsync(auth, new CheckRunRequest
                        {
                            VesselId = vessel.Id,
                            VoyageId = foreignVoyage.Id,
                            Type = CheckRunTypeEnum.Build
                        }).ConfigureAwait(false);
                    }).ConfigureAwait(false);

                    EnumerationResult<CheckRun> foreignLinked = await testDb.Driver.CheckRuns.EnumerateAsync(new CheckRunQuery { VoyageId = foreignVoyage.Id }).ConfigureAwait(false);
                    AssertEqual(0L, foreignLinked.TotalRecords, "No record links the foreign voyage");
                    EnumerationResult<CheckRun> foreignMissionLinked = await testDb.Driver.CheckRuns.EnumerateAsync(new CheckRunQuery { MissionId = foreignMission.Id }).ConfigureAwait(false);
                    AssertEqual(0L, foreignMissionLinked.TotalRecords, "No record links the foreign mission");

                    CheckRun own = await checkRuns.ImportAsync(auth, new CheckRunImportRequest
                    {
                        VesselId = vessel.Id,
                        VoyageId = ownVoyage.Id,
                        Type = CheckRunTypeEnum.Build,
                        Status = CheckRunStatusEnum.Passed
                    }).ConfigureAwait(false);
                    AssertEqual(ownVoyage.Id, own.VoyageId, "A link inside the caller's tenant is accepted");
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("RunAsync and ImportAsync refuse a regression objective from another tenant", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_regr_own", "usr_regr_own").ConfigureAwait(false);
                await EnsureTenantAndUserAsync(testDb, "ten_regr_foreign", "usr_regr_foreign").ConfigureAwait(false);
                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-regr-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);

                try
                {
                    Vessel vessel = CreateVessel("ten_regr_own", "usr_regr_own", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                    await testDb.Driver.WorkflowProfiles.CreateAsync(new WorkflowProfile
                    {
                        TenantId = "ten_regr_own",
                        UserId = "usr_regr_own",
                        Name = "Regression Link Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = "dotnet --version"
                    }).ConfigureAwait(false);

                    Objective ownObjective = await testDb.Driver.Objectives.CreateAsync(new Objective
                    {
                        TenantId = "ten_regr_own",
                        UserId = "usr_regr_own",
                        Title = "own objective"
                    }).ConfigureAwait(false);
                    Objective foreignObjective = await testDb.Driver.Objectives.CreateAsync(new Objective
                    {
                        TenantId = "ten_regr_foreign",
                        UserId = "usr_regr_foreign",
                        Title = "foreign objective"
                    }).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_regr_own", "usr_regr_own", false, true, "UnitTest");

                    await AssertThrowsAsync<InvalidOperationException>(async () =>
                    {
                        await checkRuns.ImportAsync(auth, new CheckRunImportRequest
                        {
                            VesselId = vessel.Id,
                            Type = CheckRunTypeEnum.Build,
                            Status = CheckRunStatusEnum.Passed,
                            RegressionPurpose = RegressionPurposeEnum.Consumer,
                            RegressionObjectiveId = foreignObjective.Id
                        }).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    await AssertThrowsAsync<InvalidOperationException>(async () =>
                    {
                        await checkRuns.ImportOrUpdateAsync(auth, new CheckRunImportRequest
                        {
                            VesselId = vessel.Id,
                            Type = CheckRunTypeEnum.Build,
                            Status = CheckRunStatusEnum.Passed,
                            ProviderName = "ci",
                            ExternalId = "regr-1",
                            RegressionPurpose = RegressionPurposeEnum.Ledger,
                            RegressionObjectiveId = foreignObjective.Id
                        }).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    await AssertThrowsAsync<InvalidOperationException>(async () =>
                    {
                        await checkRuns.RunAsync(auth, new CheckRunRequest
                        {
                            VesselId = vessel.Id,
                            Type = CheckRunTypeEnum.Build,
                            RegressionPurpose = RegressionPurposeEnum.Consumer,
                            RegressionObjectiveId = foreignObjective.Id
                        }).ConfigureAwait(false);
                    }).ConfigureAwait(false);

                    EnumerationResult<CheckRun> all = await testDb.Driver.CheckRuns.EnumerateAsync(new CheckRunQuery()).ConfigureAwait(false);
                    AssertFalse(all.Objects.Any(run => run.RegressionObjectiveId == foreignObjective.Id), "No record links the foreign objective");

                    CheckRun own = await checkRuns.ImportAsync(auth, new CheckRunImportRequest
                    {
                        VesselId = vessel.Id,
                        Type = CheckRunTypeEnum.Build,
                        Status = CheckRunStatusEnum.Passed,
                        RegressionPurpose = RegressionPurposeEnum.Consumer,
                        RegressionObjectiveId = ownObjective.Id
                    }).ConfigureAwait(false);
                    AssertEqual(ownObjective.Id, own.RegressionObjectiveId, "A regression objective inside the caller's scope is accepted");
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("RecordCompletedAsync consumes matching pending run in-place", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);

                await EnsureTenantAndUserAsync(testDb, "ten_record_pending", "usr_record_pending").ConfigureAwait(false);
                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-record-pending-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);

                try
                {
                    Vessel vessel = CreateVessel("ten_record_pending", "usr_record_pending", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                    Deployment deployment = new Deployment
                    {
                        TenantId = "ten_record_pending",
                        UserId = "usr_record_pending",
                        VesselId = vessel.Id,
                        Title = "Record pending deployment",
                        EnvironmentName = "staging",
                        Status = DeploymentStatusEnum.Running
                    };
                    await testDb.Driver.Deployments.CreateAsync(deployment).ConfigureAwait(false);

                    CheckRun pending = new CheckRun
                    {
                        TenantId = "ten_record_pending",
                        UserId = "usr_record_pending",
                        VesselId = vessel.Id,
                        DeploymentId = deployment.Id,
                        Type = CheckRunTypeEnum.HealthCheck,
                        Status = CheckRunStatusEnum.Pending,
                        EnvironmentName = "staging",
                        Label = "Health Check staging"
                    };
                    await testDb.Driver.CheckRuns.CreateAsync(pending).ConfigureAwait(false);

                    LoggingModule logging = CreateLogging();
                    WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                    VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                    CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                    CheckRun completed = await checkRuns.RecordCompletedAsync(new CheckRun
                    {
                        TenantId = "ten_record_pending",
                        UserId = "usr_record_pending",
                        VesselId = vessel.Id,
                        DeploymentId = deployment.Id,
                        Type = CheckRunTypeEnum.HealthCheck,
                        Status = CheckRunStatusEnum.Passed,
                        EnvironmentName = "staging",
                        Label = "Health Check staging",
                        Command = "GET /health",
                        ExitCode = 0,
                        Output = "healthy"
                    }).ConfigureAwait(false);

                    AssertEqual(pending.Id, completed.Id);
                    AssertEqual(CheckRunStatusEnum.Passed, completed.Status);

                    EnumerationResult<CheckRun> allRuns = await testDb.Driver.CheckRuns.EnumerateAsync(new CheckRunQuery
                    {
                        TenantId = "ten_record_pending",
                        UserId = "usr_record_pending",
                        VesselId = vessel.Id,
                        PageNumber = 1,
                        PageSize = 10
                    }).ConfigureAwait(false);
                    AssertEqual(1L, allRuns.TotalRecords);
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("RetryAsync re-executes prior check run", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_retry", "usr_retry").ConfigureAwait(false);

                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-retry-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);

                try
                {
                    Vessel vessel = CreateVessel("ten_retry", "usr_retry", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_retry",
                        UserId = "usr_retry",
                        Name = "Retry Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        UnitTestCommand = "dotnet --version"
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_retry", "usr_retry", false, false, "UnitTest");
                    CheckRun first = await checkRuns.RunAsync(auth, new CheckRunRequest
                    {
                        VesselId = vessel.Id,
                        Type = CheckRunTypeEnum.UnitTest,
                        Label = "Unit Tests"
                    }).ConfigureAwait(false);
                    CheckRun retry = await checkRuns.RetryAsync(auth, first.Id).ConfigureAwait(false);

                    AssertNotEqual(first.Id, retry.Id);
                    AssertEqual(CheckRunStatusEnum.Passed, retry.Status);

                    EnumerationResult<CheckRun> allRuns = await testDb.Driver.CheckRuns.EnumerateAsync(new CheckRunQuery
                    {
                        TenantId = "ten_retry",
                        UserId = "usr_retry",
                        VesselId = vessel.Id,
                        PageNumber = 1,
                        PageSize = 10
                    }).ConfigureAwait(false);
                    AssertEqual(2L, allRuns.TotalRecords);
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("RunAsync parses structured test and coverage summaries", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_parse", "usr_parse").ConfigureAwait(false);

                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-parse-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);

                try
                {
                    await File.WriteAllTextAsync(
                        Path.Combine(workingDirectory, "summary.txt"),
                        "Passed!  - Failed: 0, Passed: 3, Skipped: 1, Total: 4, Duration: 1.5 s").ConfigureAwait(false);
                    await File.WriteAllTextAsync(
                        Path.Combine(workingDirectory, "coverage-input.xml"),
                        """
                        <coverage line-rate="0.75" branch-rate="0.5" lines-covered="15" lines-valid="20" branches-covered="4" branches-valid="8"></coverage>
                        """).ConfigureAwait(false);

                    Vessel vessel = CreateVessel("ten_parse", "usr_parse", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_parse",
                        UserId = "usr_parse",
                        Name = "Parse Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        UnitTestCommand = (OperatingSystem.IsWindows()
                            ? "copy /Y coverage-input.xml coverage.cobertura.xml > nul && "
                            : "cp coverage-input.xml coverage.cobertura.xml && ") + BuildEmitFileCommand("summary.txt"),
                        ExpectedArtifacts = new List<string> { "coverage.cobertura.xml" }
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_parse", "usr_parse", false, false, "UnitTest");
                    CheckRun run = await checkRuns.RunAsync(auth, new CheckRunRequest
                    {
                        VesselId = vessel.Id,
                        Type = CheckRunTypeEnum.UnitTest,
                        Label = "Unit Tests"
                    }).ConfigureAwait(false);

                    AssertNotNull(run.TestSummary);
                    AssertEqual(3, run.TestSummary!.Passed ?? -1);
                    AssertEqual(0, run.TestSummary.Failed ?? -1);
                    AssertEqual(1, run.TestSummary.Skipped ?? -1);
                    AssertEqual(4, run.TestSummary.Total ?? -1);
                    AssertTrue(run.TestSummary.DurationMs.HasValue && run.TestSummary.DurationMs.Value >= 1500, "Expected parsed test duration");

                    AssertNotNull(run.CoverageSummary);
                    AssertEqual("cobertura", run.CoverageSummary!.Format);
                    AssertEqual("coverage.cobertura.xml", run.CoverageSummary.SourcePath);
                    AssertEqual(75d, run.CoverageSummary.Lines?.Percentage ?? -1d);
                    AssertEqual(15, run.CoverageSummary.Lines?.Covered ?? -1);
                    AssertEqual(20, run.CoverageSummary.Lines?.Total ?? -1);
                    AssertContains("3 passed", run.Summary ?? String.Empty);
                    AssertContains("75", run.Summary ?? String.Empty);
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("RunAsync excludes result and coverage files left by an earlier execution", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles,
                    new VesselReadinessService(testDb.Driver, workflowProfiles, logging), logging);
                await EnsureTenantAndUserAsync(testDb, "ten_stale", "usr_stale").ConfigureAwait(false);
                string directory = Path.Combine(Path.GetTempPath(), "armada-check-stale-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                try
                {
                    string resultPath = Path.Combine(directory, "results.xml");
                    string coveragePath = Path.Combine(directory, "coverage.cobertura.xml");
                    File.WriteAllText(resultPath, "<testsuite tests=\"99\" failures=\"0\" errors=\"0\" skipped=\"0\" />");
                    File.WriteAllText(coveragePath, "<coverage line-rate=\"0.99\" lines-covered=\"99\" lines-valid=\"100\" />");
                    File.SetLastWriteTimeUtc(resultPath, DateTime.UtcNow.AddHours(-1));
                    File.SetLastWriteTimeUtc(coveragePath, DateTime.UtcNow.AddHours(-1));
                    Vessel vessel = CreateVessel("ten_stale", "usr_stale", directory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_stale", UserId = "usr_stale", Name = "Stale artifact workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel, VesselId = vessel.Id, UnitTestCommand = "echo no-summary",
                        ExpectedArtifacts = new List<string> { "results.xml", "coverage.cobertura.xml" }
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);
                    AuthContext auth = AuthContext.Authenticated("ten_stale", "usr_stale", false, false, "UnitTest");
                    CheckRun run = await checkRuns.RunAsync(auth, new CheckRunRequest
                    {
                        VesselId = vessel.Id, Type = CheckRunTypeEnum.UnitTest
                    }).ConfigureAwait(false);
                    AssertEqual(2, run.Artifacts.Count, "old files remain visible as collected artifacts");
                    AssertNull(run.TestSummary, "old test counts do not describe this execution");
                    AssertNull(run.CoverageSummary, "old coverage does not describe this execution");
                }
                finally { TryDeleteDirectory(directory); }
            }).ConfigureAwait(false);

            await RunTest("Readiness blocks specific check when a required environment variable is missing", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_ready", "usr_ready").ConfigureAwait(false);

                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-readiness-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);

                try
                {
                    Vessel vessel = CreateVessel("ten_ready", "usr_ready", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    string missingVariable = "ARMADA_TEST_INPUT_" + Guid.NewGuid().ToString("N").ToUpperInvariant();
                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_ready",
                        UserId = "usr_ready",
                        Name = "Readiness Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = "dotnet --version",
                        RequiredInputs = new List<WorkflowInputReference>
                        {
                            new WorkflowInputReference
                            {
                                Provider = WorkflowInputReferenceProviderEnum.EnvironmentVariable,
                                Key = missingVariable
                            }
                        }
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_ready", "usr_ready", false, false, "UnitTest");
                    VesselReadinessResult result = await readiness.EvaluateAsync(
                        auth,
                        vessel,
                        requestedCheckType: CheckRunTypeEnum.Build).ConfigureAwait(false);

                    AssertFalse(result.IsReady);
                    AssertTrue(result.ErrorCount >= 1, "Expected at least one blocking readiness error");
                    AssertContains(missingVariable, String.Join(" ", result.Issues.Select(issue => issue.Message)));
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            if (!OperatingSystem.IsWindows())
            {
                await RunTest("Readiness does not probe shell loop variables or loop keywords as command dependencies", async () =>
                {
                    List<string> forLoop = await EvaluateBuildDependencyIssuesAsync(
                        "for ex in sh ls; do $ex --version; done").ConfigureAwait(false);
                    AssertEqual(0, forLoop.Count, "for-loop command reported dependencies: " + String.Join(" | ", forLoop));

                    List<string> whileLoop = await EvaluateBuildDependencyIssuesAsync(
                        "while false; do sh -c true; done").ConfigureAwait(false);
                    AssertEqual(0, whileLoop.Count, "while-loop command reported dependencies: " + String.Join(" | ", whileLoop));
                }).ConfigureAwait(false);

                await RunTest("Readiness does not probe a case terminator or a trap as command dependencies", async () =>
                {
                    List<string> caseBlock = await EvaluateBuildDependencyIssuesAsync(
                        "case $PWD in /tmp/*) true;; esac; sh -c true").ConfigureAwait(false);
                    AssertEqual(0, caseBlock.Count, "case block reported dependencies: " + String.Join(" | ", caseBlock));

                    List<string> trap = await EvaluateBuildDependencyIssuesAsync(
                        "trap \"rm -f ../stale\" EXIT; sh -c true").ConfigureAwait(false);
                    AssertEqual(0, trap.Count, "trap reported dependencies: " + String.Join(" | ", trap));

                    string missing = "armada-missing-binary-" + Guid.NewGuid().ToString("N");
                    List<string> afterBoth = await EvaluateBuildDependencyIssuesAsync(
                        "trap \"true\" EXIT; case x in y) true;; esac; " + missing + " run").ConfigureAwait(false);
                    AssertEqual(1, afterBoth.Count, "a missing binary after trap and esac is still reported: " + String.Join(" | ", afterBoth));
                    AssertContains(missing, afterBoth[0]);
                }).ConfigureAwait(false);

                await RunTest("Readiness still reports a real missing binary inside and outside a shell loop", async () =>
                {
                    string missing = "armada-missing-binary-" + Guid.NewGuid().ToString("N");

                    List<string> inLoop = await EvaluateBuildDependencyIssuesAsync(
                        "for ex in a b; do " + missing + " --version; done").ConfigureAwait(false);
                    AssertEqual(1, inLoop.Count, "loop body binary must be reported: " + String.Join(" | ", inLoop));
                    AssertContains("'" + missing + "'", inLoop[0]);

                    List<string> plain = await EvaluateBuildDependencyIssuesAsync(missing + " build").ConfigureAwait(false);
                    AssertEqual(1, plain.Count, "plain missing binary must be reported: " + String.Join(" | ", plain));
                    AssertContains("'" + missing + "'", plain[0]);
                }).ConfigureAwait(false);
            }

            await RunTest("A check left Running by a stopped admiral is cancelled at startup; one started since is untouched", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_reap", "usr_reap").ConfigureAwait(false);
                Vessel vessel = CreateVessel("ten_reap", "usr_reap", Path.GetTempPath());
                await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                DateTime processStartUtc = DateTime.UtcNow;
                CheckRun interrupted = await testDb.Driver.CheckRuns.CreateAsync(new CheckRun
                {
                    TenantId = "ten_reap",
                    UserId = "usr_reap",
                    VesselId = vessel.Id,
                    Type = CheckRunTypeEnum.UnitTest,
                    Source = CheckRunSourceEnum.Armada,
                    Status = CheckRunStatusEnum.Running,
                    Command = "dotnet test",
                    StartedUtc = processStartUtc.AddHours(-3)
                }).ConfigureAwait(false);
                CheckRun current = await testDb.Driver.CheckRuns.CreateAsync(new CheckRun
                {
                    TenantId = "ten_reap",
                    UserId = "usr_reap",
                    VesselId = vessel.Id,
                    Type = CheckRunTypeEnum.Build,
                    Source = CheckRunSourceEnum.Armada,
                    Status = CheckRunStatusEnum.Running,
                    Command = "dotnet build",
                    StartedUtc = processStartUtc.AddMinutes(1)
                }).ConfigureAwait(false);

                int cancelled = await checkRuns.CancelInterruptedRunsAsync(processStartUtc).ConfigureAwait(false);

                CheckRun? reloadedInterrupted = await testDb.Driver.CheckRuns.ReadAsync(interrupted.Id).ConfigureAwait(false);
                CheckRun? reloadedCurrent = await testDb.Driver.CheckRuns.ReadAsync(current.Id).ConfigureAwait(false);

                AssertEqual(1, cancelled, "only the record that predates this process is cancelled");
                AssertEqual(CheckRunStatusEnum.Canceled, reloadedInterrupted!.Status, "a check cannot survive the process that was running it");
                AssertContains("admiral restart", reloadedInterrupted.Summary ?? String.Empty, "the cancel names the restart");
                AssertEqual(Convert.ToInt64(Math.Round((reloadedInterrupted.CompletedUtc!.Value - reloadedInterrupted.StartedUtc!.Value).TotalMilliseconds)),
                    reloadedInterrupted.DurationMs, "a cancelled run that started records how long it ran, from start to cancel");
                AssertEqual(CheckRunStatusEnum.Running, reloadedCurrent!.Status, "a check started by this process must keep running");
            }).ConfigureAwait(false);

            await RunTest("Readiness exposes toolchains, environments, and setup checklist", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_setup", "usr_setup").ConfigureAwait(false);

                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-readiness-setup-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);
                Directory.CreateDirectory(Path.Combine(workingDirectory, ".git"));

                try
                {
                    await File.WriteAllTextAsync(Path.Combine(workingDirectory, "Service.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>").ConfigureAwait(false);

                    Vessel vessel = CreateVessel("ten_setup", "usr_setup", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_setup",
                        UserId = "usr_setup",
                        Name = "Setup Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = "dotnet --version",
                        Environments = new List<WorkflowEnvironmentProfile>
                        {
                            new WorkflowEnvironmentProfile
                            {
                                EnvironmentName = "staging",
                                DeployCommand = "echo deploy"
                            }
                        }
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_setup", "usr_setup", false, false, "UnitTest");
                    VesselReadinessResult result = await readiness.EvaluateAsync(auth, vessel).ConfigureAwait(false);

                    AssertTrue(result.HasWorkingDirectory, "Expected working directory to be available.");
                    AssertTrue(result.DetectedToolchains.Contains("dotnet"), "Expected dotnet toolchain to be detected.");
                    AssertTrue(result.DeploymentEnvironments.Contains("staging"), "Expected staging environment to be surfaced.");
                    AssertTrue(result.SetupChecklist.Count >= 5, "Expected readiness setup checklist items.");
                    AssertTrue(result.SetupChecklist.Exists(item => item.Code == "workflow_profile" && item.IsSatisfied), "Expected workflow profile checklist item to be satisfied.");
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("Readiness scopes required inputs by environment and recognizes provider-backed references", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_scoped", "usr_scoped").ConfigureAwait(false);

                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-readiness-scoped-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);
                Directory.CreateDirectory(Path.Combine(workingDirectory, ".git"));

                string buildVariable = "ARMADA_TEST_BUILD_" + Guid.NewGuid().ToString("N").ToUpperInvariant();
                string deployVariable = "ARMADA_TEST_DEPLOY_" + Guid.NewGuid().ToString("N").ToUpperInvariant();
                string? originalBuildVariable = Environment.GetEnvironmentVariable(buildVariable);
                string? originalDeployVariable = Environment.GetEnvironmentVariable(deployVariable);
                string? originalAwsRegion = Environment.GetEnvironmentVariable("AWS_REGION");
                string? originalAwsProfile = Environment.GetEnvironmentVariable("AWS_PROFILE");

                try
                {
                    Environment.SetEnvironmentVariable(buildVariable, "ready");
                    Environment.SetEnvironmentVariable("AWS_REGION", "us-east-1");
                    Environment.SetEnvironmentVariable("AWS_PROFILE", "armada-test");

                    Vessel vessel = CreateVessel("ten_scoped", "usr_scoped", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_scoped",
                        UserId = "usr_scoped",
                        Name = "Scoped Inputs Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = "dotnet --version",
                        Environments = new List<WorkflowEnvironmentProfile>
                        {
                            new WorkflowEnvironmentProfile
                            {
                                EnvironmentName = "prod",
                                DeployCommand = "echo deploy"
                            }
                        },
                        RequiredInputs = new List<WorkflowInputReference>
                        {
                            new WorkflowInputReference
                            {
                                Provider = WorkflowInputReferenceProviderEnum.EnvironmentVariable,
                                Key = buildVariable
                            },
                            new WorkflowInputReference
                            {
                                Provider = WorkflowInputReferenceProviderEnum.EnvironmentVariable,
                                Key = deployVariable,
                                EnvironmentName = "prod"
                            },
                            new WorkflowInputReference
                            {
                                Provider = WorkflowInputReferenceProviderEnum.AwsSecretsManager,
                                Key = "armada/prod/deploy-token",
                                EnvironmentName = "prod",
                                Description = "Deploy token"
                            }
                        }
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_scoped", "usr_scoped", false, false, "UnitTest");

                    VesselReadinessResult buildResult = await readiness.EvaluateAsync(
                        auth,
                        vessel,
                        requestedCheckType: CheckRunTypeEnum.Build).ConfigureAwait(false);
                    AssertTrue(buildResult.IsReady, "Build readiness should ignore environment-scoped deploy inputs.");
                    AssertFalse(buildResult.Issues.Any(issue => issue.Message.Contains(deployVariable, StringComparison.OrdinalIgnoreCase)));
                    AssertTrue(buildResult.SetupChecklistTotalCount >= 8, "Expected expanded onboarding checklist.");
                    AssertTrue(buildResult.SetupChecklistSatisfiedCount > 0, "Expected some onboarding checklist items to be satisfied.");

                    VesselReadinessResult deployBlockedResult = await readiness.EvaluateAsync(
                        auth,
                        vessel,
                        requestedCheckType: CheckRunTypeEnum.Deploy,
                        requestedEnvironmentName: "prod").ConfigureAwait(false);
                    AssertFalse(deployBlockedResult.IsReady, "Deploy readiness should block when the environment-scoped variable is missing.");
                    AssertTrue(deployBlockedResult.Issues.Any(issue => issue.Message.Contains(deployVariable, StringComparison.OrdinalIgnoreCase)));
                    AssertFalse(deployBlockedResult.Issues.Any(issue =>
                        issue.Code == "required_input_missing"
                        && issue.Message.Contains("armada/prod/deploy-token", StringComparison.OrdinalIgnoreCase)),
                        "AWS provider-backed reference should be satisfied by host credentials.");

                    Environment.SetEnvironmentVariable(deployVariable, "ready");

                    VesselReadinessResult deployReadyResult = await readiness.EvaluateAsync(
                        auth,
                        vessel,
                        requestedCheckType: CheckRunTypeEnum.Deploy,
                        requestedEnvironmentName: "prod").ConfigureAwait(false);
                    AssertTrue(deployReadyResult.IsReady, "Deploy readiness should pass once the prod-scoped input exists.");
                    AssertFalse(deployReadyResult.Issues.Any(issue => issue.Code == "required_input_missing"));
                }
                finally
                {
                    Environment.SetEnvironmentVariable(buildVariable, originalBuildVariable);
                    Environment.SetEnvironmentVariable(deployVariable, originalDeployVariable);
                    Environment.SetEnvironmentVariable("AWS_REGION", originalAwsRegion);
                    Environment.SetEnvironmentVariable("AWS_PROFILE", originalAwsProfile);
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("Landing configuration preserves explicit precedence and legacy flags", async () =>
            {
                ArmadaSettings settings = new ArmadaSettings
                {
                    LandingMode = LandingModeEnum.LocalMerge, AutoPush = false,
                    AutoCreatePullRequests = true, AutoMergePullRequests = true,
                    BranchCleanupPolicy = BranchCleanupPolicyEnum.None
                };
                Vessel vessel = new Vessel { LandingMode = LandingModeEnum.MergeQueue, BranchCleanupPolicy = BranchCleanupPolicyEnum.LocalOnly };
                Voyage voyage = new Voyage { LandingMode = LandingModeEnum.None };
                LandingConfiguration configuration = LandingConfigurationResolver.Resolve(settings, vessel, voyage);
                AssertEqual(LandingModeEnum.None, configuration.LandingMode);
                AssertEqual(LandingConfigurationSourceEnum.Voyage, configuration.Source);
                AssertFalse(configuration.AutoPush);
                AssertFalse(configuration.AutoCreatePullRequests);
                AssertFalse(configuration.AutoMergePullRequests);
                voyage.LandingMode = null;
                configuration = LandingConfigurationResolver.Resolve(settings, vessel, voyage);
                AssertEqual(LandingModeEnum.MergeQueue, configuration.LandingMode);
                AssertEqual(LandingConfigurationSourceEnum.Vessel, configuration.Source);
                AssertFalse(configuration.AutoPush, "Merge queue must not enter the local merge path");
                vessel.LandingMode = null;
                configuration = LandingConfigurationResolver.Resolve(settings, vessel, voyage);
                AssertEqual(LandingConfigurationSourceEnum.Global, configuration.Source);
                AssertTrue(configuration.AutoPush);
                AssertFalse(configuration.AutoCreatePullRequests);
                AssertFalse(configuration.AutoMergePullRequests);
                settings.LandingMode = null;
                configuration = LandingConfigurationResolver.Resolve(settings, vessel, voyage);
                AssertEqual(LandingConfigurationSourceEnum.Legacy, configuration.Source);
                AssertNull(configuration.LandingMode);
                AssertFalse(configuration.AutoPush);
                AssertTrue(configuration.AutoCreatePullRequests, "Retain the legacy flag independently of push");
                AssertTrue(configuration.AutoMergePullRequests);
                voyage.AutoPush = true;
                voyage.AutoCreatePullRequests = false;
                voyage.AutoMergePullRequests = false;
                configuration = LandingConfigurationResolver.Resolve(settings, vessel, voyage);
                AssertTrue(configuration.AutoPush);
                AssertFalse(configuration.AutoCreatePullRequests);
                AssertFalse(configuration.AutoMergePullRequests);
                AssertEqual(BranchCleanupPolicyEnum.LocalOnly, configuration.BranchCleanupPolicy);
                vessel.BranchCleanupPolicy = null;
                AssertEqual(BranchCleanupPolicyEnum.None, LandingConfigurationResolver.Resolve(settings, vessel, voyage).BranchCleanupPolicy);
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    settings.LandingMode = LandingModeEnum.PullRequest;
                    LandingPreviewService preview = new LandingPreviewService(testDb.Driver, CreateLogging(), settings);
                    LandingPreviewResult result = await preview.PreviewForVesselAsync(AuthContext.Authenticated("default", "default", true, true, "UnitTest"), vessel).ConfigureAwait(false);
                    AssertEqual(LandingModeEnum.PullRequest, result.LandingMode, "Preview receives the actual global settings");
                    AssertEqual(LandingConfigurationSourceEnum.Global, result.Configuration!.Source);
                    settings.LandingMode = null;
                    result = await preview.PreviewForVesselAsync(AuthContext.Authenticated("default", "default", true, true, "UnitTest"), vessel).ConfigureAwait(false);
                    AssertEqual("Push and open or update a pull request", result.ExpectedLandingAction, "Legacy PR execution takes precedence even when AutoPush is false");
                }
            }).ConfigureAwait(false);

            await RunTest("Landing preview uses the voyage landing override", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    await EnsureTenantAndUserAsync(testDb, "ten_landing_policy", "usr_landing_policy").ConfigureAwait(false);
                    Vessel vessel = new Vessel("landing policy", "https://example.invalid/repo")
                    {
                        TenantId = "ten_landing_policy", UserId = "usr_landing_policy", LandingMode = LandingModeEnum.LocalMerge
                    };
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                    Voyage voyage = new Voyage("landing override")
                    {
                        TenantId = vessel.TenantId, UserId = vessel.UserId, LandingMode = LandingModeEnum.PullRequest
                    };
                    await testDb.Driver.Voyages.CreateAsync(voyage).ConfigureAwait(false);
                    Mission mission = new Mission("preview", "No execution")
                    {
                        TenantId = vessel.TenantId, UserId = vessel.UserId, VesselId = vessel.Id,
                        VoyageId = voyage.Id, BranchName = "feature/preview"
                    };
                    await testDb.Driver.Missions.CreateAsync(mission).ConfigureAwait(false);
                    LandingPreviewService preview = new LandingPreviewService(testDb.Driver, CreateLogging());
                    AuthContext auth = AuthContext.Authenticated(vessel.TenantId!, vessel.UserId!, false, false, "UnitTest");
                    LandingPreviewResult result = await preview.PreviewForMissionAsync(auth, vessel, mission).ConfigureAwait(false);
                    AssertEqual(LandingModeEnum.PullRequest, result.LandingMode, "Voyage override must match actual landing precedence");
                    AssertEqual(LandingConfigurationSourceEnum.Voyage, result.Configuration!.Source);
                    await EnsureTenantAndUserAsync(testDb, vessel.TenantId!, "usr_other_landing").ConfigureAwait(false);
                    voyage.UserId = "usr_other_landing";
                    await testDb.Driver.Voyages.UpdateAsync(voyage).ConfigureAwait(false);
                    LandingPreviewResult hidden = await preview.PreviewForMissionAsync(auth, vessel, mission).ConfigureAwait(false);
                    AssertNull(hidden.Configuration, "An unreadable voyage must not expose its override");
                    AssertFalse(hidden.IsReadyToLand, "Missing scoped configuration prevents a ready preview");
                    AssertTrue(hidden.Issues.Any(issue => issue.Code == "voyage_configuration_unavailable"));
                }
            }).ConfigureAwait(false);

            await RunTest("Readiness never probes text inside double quotes as a command dependency", async () =>
            {
                string command = "bash -c 'set -e; if [ -d ../Sibling/.git ]; then git -C ../Sibling fetch --quiet origin; "
                    + "else echo \"armada: ../Sibling is provisioned; left unchanged && kept || skipped\"; fi; dotnet build Example.sln'";

                List<string> dependencies = VesselReadinessService.ExtractPrimaryDependencies(command).ToList();

                AssertTrue(dependencies.Contains("git"), "a command inside the bash -c body is still probed");
                AssertTrue(dependencies.Contains("dotnet"), "the last step of the bash -c body is still probed");
                AssertFalse(dependencies.Contains("left"), "a word after a semicolon inside double quotes is not a command");
                AssertFalse(dependencies.Contains("kept"), "a word after && inside double quotes is not a command");
                AssertFalse(dependencies.Contains("skipped"), "a word after || inside double quotes is not a command");
                await Task.CompletedTask.ConfigureAwait(false);
            }).ConfigureAwait(false);

            await RunTest("Readiness skips leading environment assignments whose values are paths", async () =>
            {
                string command = "JAVA_HOME=/usr/lib/jvm/example ANDROID_SDK_ROOT=/opt/sdk bash ./gradlew assembleDebug";

                List<string> dependencies = VesselReadinessService.ExtractPrimaryDependencies(command).ToList();

                AssertEqual(1, dependencies.Count, "only the program after the assignments is a dependency");
                AssertEqual("bash", dependencies[0], "the program after the assignments is probed");
                AssertEqual("./gradlew", VesselReadinessService.ExtractPrimaryDependencies("A_1=x/y ./gradlew build").Single(), "a relative program after an assignment is probed");
                AssertEqual("1X=/opt/tool", VesselReadinessService.ExtractPrimaryDependencies("1X=/opt/tool run").Single(), "a name starting with a digit is not an assignment");
                await Task.CompletedTask.ConfigureAwait(false);
            }).ConfigureAwait(false);

            await RunTest("Landing preview does not count a failed check with zero exit code as passed", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    await EnsureTenantAndUserAsync(testDb, "ten_landing_signal", "usr_landing_signal").ConfigureAwait(false);
                    Vessel vessel = new Vessel("landing signal", "https://example.invalid/repo")
                    {
                        TenantId = "ten_landing_signal", UserId = "usr_landing_signal", LandingMode = LandingModeEnum.LocalMerge,
                        RequirePassingChecksToLand = true
                    };
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                    await testDb.Driver.CheckRuns.CreateAsync(new CheckRun
                    {
                        TenantId = vessel.TenantId, UserId = vessel.UserId, VesselId = vessel.Id,
                        BranchName = "feature/signal", Status = CheckRunStatusEnum.Failed, ExitCode = 0,
                        CompletedUtc = DateTime.UtcNow, Command = "test-command"
                    }).ConfigureAwait(false);
                    LandingPreviewService preview = new LandingPreviewService(testDb.Driver, CreateLogging());
                    AuthContext auth = AuthContext.Authenticated(vessel.TenantId!, vessel.UserId!, false, false, "UnitTest");
                    LandingPreviewResult result = await preview.PreviewForVesselAsync(auth, vessel, "feature/signal").ConfigureAwait(false);
                    AssertFalse(result.HasPassingChecks, "The recorded failed status must not become a pass");
                    AssertFalse(result.IsReadyToLand, "Failed checks cannot make the preview ready");
                }
            }).ConfigureAwait(false);

            await RunTest("Landing preview reports a newer non-passing check that follows an older pass", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    await EnsureTenantAndUserAsync(testDb, "ten_landing_mixed", "usr_landing_mixed").ConfigureAwait(false);
                    Vessel vessel = new Vessel("landing mixed", "https://example.invalid/repo")
                    {
                        TenantId = "ten_landing_mixed", UserId = "usr_landing_mixed", LandingMode = LandingModeEnum.LocalMerge,
                        RequirePassingChecksToLand = true
                    };
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                    DateTime now = DateTime.UtcNow;
                    await testDb.Driver.CheckRuns.CreateAsync(new CheckRun
                    {
                        TenantId = vessel.TenantId, UserId = vessel.UserId, VesselId = vessel.Id,
                        BranchName = "feature/mixed", Status = CheckRunStatusEnum.Passed, ExitCode = 0,
                        CompletedUtc = now.AddMinutes(-10), Command = "test-command"
                    }).ConfigureAwait(false);
                    await testDb.Driver.CheckRuns.CreateAsync(new CheckRun
                    {
                        TenantId = vessel.TenantId, UserId = vessel.UserId, VesselId = vessel.Id,
                        BranchName = "feature/mixed", Status = CheckRunStatusEnum.Failed, ExitCode = 1,
                        CompletedUtc = now, Command = "test-command"
                    }).ConfigureAwait(false);

                    LandingPreviewService preview = new LandingPreviewService(testDb.Driver, CreateLogging());
                    AuthContext auth = AuthContext.Authenticated(vessel.TenantId!, vessel.UserId!, false, false, "UnitTest");
                    LandingPreviewResult result = await preview.PreviewForVesselAsync(auth, vessel, "feature/mixed").ConfigureAwait(false);

                    Console.WriteLine("MIXED issues: " + String.Join(",", result.Issues.ConvertAll(issue => issue.Code))
                        + "; hasPassing=" + result.HasPassingChecks + "; latest=" + result.LatestCheckStatus + "; ready=" + result.IsReadyToLand);
                    AssertTrue(result.HasPassingChecks, "An older pass is still reported as a pass found in scope");
                    AssertTrue(result.LatestCheckStatus == CheckRunStatusEnum.Failed, "The newest run in scope is the failed one");
                    AssertTrue(
                        result.Issues.Exists(issue => issue.Code == "latest_check_not_passed" && issue.Severity == ReadinessSeverityEnum.Warning),
                        "A newer non-passing check is reported as an advisory warning");
                }
            }).ConfigureAwait(false);

            await RunTest("Landing preview states that its required-checks issue is a preview signal, not a landing gate", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    await EnsureTenantAndUserAsync(testDb, "ten_landing_wording", "usr_landing_wording").ConfigureAwait(false);
                    Vessel vessel = new Vessel("landing wording", "https://example.invalid/repo")
                    {
                        TenantId = "ten_landing_wording", UserId = "usr_landing_wording", LandingMode = LandingModeEnum.LocalMerge,
                        RequirePassingChecksToLand = true
                    };
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    LandingPreviewService preview = new LandingPreviewService(testDb.Driver, CreateLogging());
                    AuthContext auth = AuthContext.Authenticated(vessel.TenantId!, vessel.UserId!, false, false, "UnitTest");
                    LandingPreviewResult result = await preview.PreviewForVesselAsync(auth, vessel, "feature/wording").ConfigureAwait(false);

                    string message = result.Issues.Find(issue => issue.Code == "passing_checks_required")?.Message ?? String.Empty;
                    Console.WriteLine("WORDING passing_checks_required: " + message);
                    AssertFalse(String.IsNullOrEmpty(message), "The required-checks issue is present");
                    AssertFalse(message.Contains("may proceed", StringComparison.OrdinalIgnoreCase), "The message does not describe the preview as a landing gate");
                    AssertTrue(message.Contains("preview", StringComparison.OrdinalIgnoreCase), "The message names the result as a preview signal");
                }
            }).ConfigureAwait(false);

            await RunTest("Landing preview reports a required-checks error when passing checks are required and none exist", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                LandingPreviewService landingPreview = new LandingPreviewService(testDb.Driver, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_land", "usr_land").ConfigureAwait(false);

                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-landing-preview-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);

                try
                {
                    Vessel vessel = CreateVessel("ten_land", "usr_land", workingDirectory);
                    vessel.RequirePassingChecksToLand = true;
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_land", "usr_land", false, false, "UnitTest");
                    LandingPreviewResult preview = await landingPreview.PreviewForVesselAsync(auth, vessel, "feature/work").ConfigureAwait(false);

                    AssertFalse(preview.IsReadyToLand, "Expected landing preview to block landing.");
                    AssertFalse(preview.HasPassingChecks, "Expected preview to report no passing checks.");
                    AssertTrue(preview.Issues.Exists(issue => issue.Code == "passing_checks_required"), "Expected passing_checks_required issue.");
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("RunAsync fails fast when required workflow input is missing", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_blocked", "usr_blocked").ConfigureAwait(false);

                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-check-blocked-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);

                try
                {
                    Vessel vessel = CreateVessel("ten_blocked", "usr_blocked", workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    string missingVariable = "ARMADA_TEST_BLOCK_" + Guid.NewGuid().ToString("N").ToUpperInvariant();
                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_blocked",
                        UserId = "usr_blocked",
                        Name = "Blocked Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = "dotnet --version",
                        RequiredInputs = new List<WorkflowInputReference>
                        {
                            new WorkflowInputReference
                            {
                                Provider = WorkflowInputReferenceProviderEnum.EnvironmentVariable,
                                Key = missingVariable
                            }
                        }
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_blocked", "usr_blocked", false, false, "UnitTest");
                    await AssertThrowsAsync<InvalidOperationException>(async () =>
                    {
                        await checkRuns.RunAsync(auth, new CheckRunRequest
                        {
                            VesselId = vessel.Id,
                            Type = CheckRunTypeEnum.Build
                        }).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            // Isolation regression tests (M2): these tests are designed to FAIL against the old
            // live-WorkingDirectory execution path and PASS once M1's isolated checkout is in place.

            await RunTest("RunAsync executes check in isolated LocalPath checkout, not live WorkingDirectory", async () =>
            {
                if (!IsGitOnPath())
                {
                    Console.WriteLine("  SKIP  isolated-checkout test -- git not found on PATH");
                    return;
                }

                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_isol", "usr_isol").ConfigureAwait(false);

                string localPath = Path.Combine(Path.GetTempPath(), "armada-isol-lp-" + Guid.NewGuid().ToString("N"));
                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-isol-wd-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(localPath);
                Directory.CreateDirectory(workingDirectory);

                try
                {
                    // Minimal git repo in localPath so M1 can use it as an isolated checkout source.
                    await RunGitInitAsync(localPath).ConfigureAwait(false);

                    // Vessel has distinct LocalPath (isolated repo) and WorkingDirectory (live dir).
                    Vessel vessel = CreateVesselWithSeparatePaths("ten_isol", "usr_isol", localPath, workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    // Command prints the current working directory to stdout.
                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_isol",
                        UserId = "usr_isol",
                        Name = "Isolated Build Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = PrintWorkingDirCommand()
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_isol", "usr_isol", false, false, "UnitTest");
                    CheckRun run = await checkRuns.RunAsync(auth, new CheckRunRequest
                    {
                        VesselId = vessel.Id,
                        Type = CheckRunTypeEnum.Build,
                        Label = "Isolated Build"
                    }).ConfigureAwait(false);

                    AssertEqual(CheckRunStatusEnum.Passed, run.Status);
                    // The check must run outside the live WorkingDirectory.
                    // On old code the output equals WorkingDirectory; on M1 it equals LocalPath or a temp checkout.
                    AssertFalse(
                        (run.Output ?? String.Empty).Contains(workingDirectory, StringComparison.OrdinalIgnoreCase),
                        "Check output must not contain the live WorkingDirectory path when isolation is active.");
                }
                finally
                {
                    SafeDeleteDirectory(localPath);
                    SafeDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("RunAsync passes when live WorkingDirectory contains a blocking artifact at the check output path", async () =>
            {
                if (!IsGitOnPath())
                {
                    Console.WriteLine("  SKIP  blocking-artifact test -- git not found on PATH");
                    return;
                }

                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_block", "usr_block").ConfigureAwait(false);

                string localPath = Path.Combine(Path.GetTempPath(), "armada-block-lp-" + Guid.NewGuid().ToString("N"));
                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-block-wd-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(localPath);
                Directory.CreateDirectory(workingDirectory);

                try
                {
                    await RunGitInitAsync(localPath).ConfigureAwait(false);

                    // Hold an exclusive lock on a build-output-like path in the live working directory.
                    // Simulates a running Admiral locking a file the check command would overwrite.
                    // Use a flat path: the isolated checkout clone has no subdirectory tree, so any
                    // path requiring mkdir would fail the command inside the clone.
                    string blockedRelPath = "blocked.out";
                    string blockedAbsPath = Path.Combine(workingDirectory, blockedRelPath);
                    File.WriteAllText(blockedAbsPath, "locked");

                    // echo is a terminal shell builtin so readiness does not treat trailing tokens as dependencies.
                    string checkCmd = OperatingSystem.IsWindows()
                        ? "echo isolated>" + blockedRelPath
                        : "echo isolated > " + blockedRelPath;

                    Vessel vessel = CreateVesselWithSeparatePaths("ten_block", "usr_block", localPath, workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_block",
                        UserId = "usr_block",
                        Name = "Blocking Artifact Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = checkCmd
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_block", "usr_block", false, false, "UnitTest");
                    CheckRun run;
                    using (FileStream lockStream = new FileStream(
                        blockedAbsPath,
                        FileMode.Open,
                        FileAccess.ReadWrite,
                        FileShare.None))
                    {
                        run = await checkRuns.RunAsync(auth, new CheckRunRequest
                        {
                            VesselId = vessel.Id,
                            Type = CheckRunTypeEnum.Build,
                            Label = "Blocking Artifact Build"
                        }).ConfigureAwait(false);
                    }

                    // Old code runs in WorkingDirectory (locked file blocks redirect) -> non-zero exit -> Failed.
                    // M1 runs in isolated LocalPath checkout (no lock) -> exit 0 -> Passed.
                    AssertEqual(CheckRunStatusEnum.Passed, run.Status,
                        "Check must pass in the isolated checkout even when the same relative path is locked in WorkingDirectory.");
                }
                finally
                {
                    SafeDeleteDirectory(localPath);
                    SafeDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);

            await RunTest("RunAsync strips --no-restore from Build command before isolated checkout execution", async () =>
            {
                if (!IsGitOnPath())
                {
                    Console.WriteLine("  SKIP  no-restore test -- git not found on PATH");
                    return;
                }

                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                LoggingModule logging = CreateLogging();
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
                CheckRunService checkRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging);

                await EnsureTenantAndUserAsync(testDb, "ten_norestore", "usr_norestore").ConfigureAwait(false);

                string localPath = Path.Combine(Path.GetTempPath(), "armada-norestore-lp-" + Guid.NewGuid().ToString("N"));
                string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-norestore-wd-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(localPath);
                Directory.CreateDirectory(workingDirectory);

                try
                {
                    await RunGitInitAsync(localPath).ConfigureAwait(false);

                    Vessel vessel = CreateVesselWithSeparatePaths("ten_norestore", "usr_norestore", localPath, workingDirectory);
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    // Build command contains --no-restore; echo lets us observe the executed command.
                    // M1 strips --no-restore before execution so a fresh isolated checkout can restore.
                    // Old code passes the command verbatim, so the output contains "--no-restore".
                    WorkflowProfile profile = new WorkflowProfile
                    {
                        TenantId = "ten_norestore",
                        UserId = "usr_norestore",
                        Name = "NoRestore Workflow",
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id,
                        BuildCommand = "echo BUILDING --no-restore"
                    };
                    await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                    AuthContext auth = AuthContext.Authenticated("ten_norestore", "usr_norestore", false, false, "UnitTest");
                    CheckRun run = await checkRuns.RunAsync(auth, new CheckRunRequest
                    {
                        VesselId = vessel.Id,
                        Type = CheckRunTypeEnum.Build,
                        Label = "No-Restore Build"
                    }).ConfigureAwait(false);

                    AssertEqual(CheckRunStatusEnum.Passed, run.Status);
                    // M1 strips --no-restore from the command before executing in the isolated checkout.
                    // Old code executes "echo BUILDING --no-restore" verbatim, so output contains "--no-restore".
                    AssertFalse(
                        (run.Output ?? String.Empty).Contains("--no-restore", StringComparison.OrdinalIgnoreCase),
                        "Expected --no-restore to be stripped from the command executed in the isolated checkout.");
                }
                finally
                {
                    SafeDeleteDirectory(localPath);
                    SafeDeleteDirectory(workingDirectory);
                }
            }).ConfigureAwait(false);
        }

        private static LoggingModule CreateLogging()
        {
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            return logging;
        }

        private static async Task<List<string>> EvaluateBuildDependencyIssuesAsync(string buildCommand)
        {
            using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
            LoggingModule logging = CreateLogging();
            WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
            VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);

            await EnsureTenantAndUserAsync(testDb, "ten_ready_deps", "usr_ready_deps").ConfigureAwait(false);

            string workingDirectory = Path.Combine(Path.GetTempPath(), "armada-readiness-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workingDirectory);

            try
            {
                Vessel vessel = CreateVessel("ten_ready_deps", "usr_ready_deps", workingDirectory);
                await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                WorkflowProfile profile = new WorkflowProfile
                {
                    TenantId = "ten_ready_deps",
                    UserId = "usr_ready_deps",
                    Name = "Dependency Workflow",
                    Scope = WorkflowProfileScopeEnum.Vessel,
                    VesselId = vessel.Id,
                    BuildCommand = buildCommand
                };
                await testDb.Driver.WorkflowProfiles.CreateAsync(profile).ConfigureAwait(false);

                AuthContext auth = AuthContext.Authenticated("ten_ready_deps", "usr_ready_deps", false, false, "UnitTest");
                VesselReadinessResult result = await readiness.EvaluateAsync(
                    auth,
                    vessel,
                    requestedCheckType: CheckRunTypeEnum.Build).ConfigureAwait(false);

                return result.Issues
                    .Where(issue => String.Equals(issue.Code, "command_dependency_missing", StringComparison.Ordinal))
                    .Select(issue => issue.Message)
                    .ToList();
            }
            finally
            {
                TryDeleteDirectory(workingDirectory);
            }
        }

        private static async Task EnsureTenantAndUserAsync(TestDatabase testDb, string tenantId, string userId)
        {
            TenantMetadata? existingTenant = await testDb.Driver.Tenants.ReadAsync(tenantId).ConfigureAwait(false);
            if (existingTenant == null)
            {
                await testDb.Driver.Tenants.CreateAsync(new TenantMetadata
                {
                    Id = tenantId,
                    Name = tenantId
                }).ConfigureAwait(false);
            }

            UserMaster? existingUser = await testDb.Driver.Users.ReadByIdAsync(userId).ConfigureAwait(false);
            if (existingUser == null)
            {
                await testDb.Driver.Users.CreateAsync(new UserMaster
                {
                    Id = userId,
                    TenantId = tenantId,
                    Email = userId + "@armada.test",
                    PasswordSha256 = UserMaster.ComputePasswordHash("password"),
                    IsTenantAdmin = true
                }).ConfigureAwait(false);
            }
        }

        private static Vessel CreateVessel(string tenantId, string userId, string workingDirectory)
        {
            return new Vessel
            {
                TenantId = tenantId,
                UserId = userId,
                Name = "Workflow Vessel",
                RepoUrl = String.Empty,
                LocalPath = String.Empty,
                WorkingDirectory = workingDirectory,
                DefaultBranch = "main"
            };
        }

        private static async Task<TException?> CaptureAsync<TException>(Func<Task> action) where TException : Exception
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (TException ex)
            {
                return ex;
            }

            return null;
        }

        private static string BuildWriteMarkerCommand(string markerPath)
        {
            return OperatingSystem.IsWindows()
                ? "echo ran> \"" + markerPath + "\""
                : "echo ran > '" + markerPath + "'";
        }

        private static string BuildEmitFileCommand(string relativePath)
        {
            return OperatingSystem.IsWindows()
                ? "type .\\" + relativePath.Replace('/', '\\')
                : "cat \"" + relativePath + "\"";
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, true);
            }
            catch
            {
            }
        }

        private static void SafeDeleteDirectory(string path)
        {
            try
            {
                if (!Directory.Exists(path)) return;
                foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
                }
                Directory.Delete(path, true);
            }
            catch { }
        }

        private static bool IsGitOnPath()
        {
            try
            {
                ProcessStartInfo info = new ProcessStartInfo
                {
                    FileName = "git",
                    Arguments = "--version",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (Process p = Process.Start(info)!)
                {
                    p.WaitForExit();
                    return p.ExitCode == 0;
                }
            }
            catch
            {
                return false;
            }
        }

        private static async Task RunGitInitAsync(string repoPath)
        {
            string[] commands = new[]
            {
                "init -b main",
                "config user.email armada-tests@example.com",
                "config user.name \"Armada Tests\""
            };

            foreach (string args in commands)
            {
                ProcessStartInfo info = new ProcessStartInfo
                {
                    FileName = "git",
                    Arguments = args,
                    WorkingDirectory = repoPath,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (Process p = new Process { StartInfo = info })
                {
                    p.Start();
                    await p.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
                    await p.StandardError.ReadToEndAsync().ConfigureAwait(false);
                    await p.WaitForExitAsync().ConfigureAwait(false);
                }
            }

            // Add an initial commit so the repo is valid.
            await File.WriteAllTextAsync(Path.Combine(repoPath, "README.md"), "test").ConfigureAwait(false);

            foreach (string args in new[] { "add .", "commit -m init" })
            {
                ProcessStartInfo info = new ProcessStartInfo
                {
                    FileName = "git",
                    Arguments = args,
                    WorkingDirectory = repoPath,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (Process p = new Process { StartInfo = info })
                {
                    p.Start();
                    await p.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
                    await p.StandardError.ReadToEndAsync().ConfigureAwait(false);
                    await p.WaitForExitAsync().ConfigureAwait(false);
                }
            }
        }

        private static string PrintWorkingDirCommand()
        {
            return OperatingSystem.IsWindows() ? "cd" : "pwd";
        }

        private static Vessel CreateVesselWithSeparatePaths(
            string tenantId,
            string userId,
            string localPath,
            string workingDirectory)
        {
            return new Vessel
            {
                TenantId = tenantId,
                UserId = userId,
                Name = "Isolated Check Vessel",
                RepoUrl = "file:///" + localPath.Replace("\\", "/"),
                LocalPath = localPath,
                WorkingDirectory = workingDirectory,
                DefaultBranch = "main"
            };
        }
    }
}
