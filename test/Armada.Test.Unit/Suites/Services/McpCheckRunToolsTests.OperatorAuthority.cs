namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using System.Threading.Tasks;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Server.Mcp;
    using Armada.Server.Mcp.Tools;
    using Armada.Test.Unit.TestHelpers;
    using SyslogLogging;

    public partial class McpCheckRunToolsTests
    {
        private async Task RunOperatorCommandAuthorityTestsAsync()
        {
            await RunTest("Actual run_check handler refuses raw overrides for non-admin and admin-owned mission or Ask callers before process creation", async () =>
            {
                using (TestDatabase database = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Dictionary<string, Func<JsonElement?, Task<object>>> handlers = RawAuthorityHandlers(database, out CheckRunService service);
                    string root = Path.Combine(Path.GetTempPath(), "armada_override_scope_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(root);
                    try
                    {
                        string marker = Path.Combine(root, "executed");
                        Vessel vessel = await AuthorityVesselAsync(database, root, MarkerCommand(marker)).ConfigureAwait(false);
                        foreach (AuthContext caller in RestrictedCheckCallers())
                        {
                            object result;
                            using (McpCallerContext.Begin(caller))
                                result = await handlers["run_check"](JsonSerializer.SerializeToElement(new
                                { vesselId = vessel.Id, type = "SecurityScan", commandOverride = MarkerCommand(marker) })).ConfigureAwait(false);
                            AssertFalse(File.Exists(marker), "The actual override process must not start for a restricted caller.");
                            AssertContains(CheckRunService.CommandOverrideRefusal, JsonSerializer.Serialize(result));
                        }
                        AssertEqual(0L, (await database.Driver.CheckRuns.EnumerateAsync(new CheckRunQuery()).ConfigureAwait(false)).TotalRecords);
                    }
                    finally { Directory.Delete(root, true); }
                }
            }).ConfigureAwait(false);

            await RunTest("Actual retry_check_run handler refuses override and unknown command origin without a process or new Check", async () =>
            {
                using (TestDatabase database = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Dictionary<string, Func<JsonElement?, Task<object>>> handlers = RawAuthorityHandlers(database, out CheckRunService service);
                    string root = Path.Combine(Path.GetTempPath(), "armada_retry_scope_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(root);
                    try
                    {
                        string marker = Path.Combine(root, "executed");
                        Vessel vessel = await AuthorityVesselAsync(database, root, MarkerCommand(marker)).ConfigureAwait(false);
                        CheckRun overridden = await service.RunAsync(McpTestCaller.Operator, new CheckRunRequest
                        { VesselId = vessel.Id, Type = CheckRunTypeEnum.SecurityScan, CommandOverride = MarkerCommand(marker) }).ConfigureAwait(false);
                        AssertTrue(File.Exists(marker)); File.Delete(marker);
                        CheckRun unknown = await database.Driver.CheckRuns.CreateAsync(new CheckRun
                        {
                            TenantId = Constants.DefaultTenantId, UserId = Constants.DefaultUserId, VesselId = vessel.Id,
                            WorkflowProfileId = overridden.WorkflowProfileId, Type = CheckRunTypeEnum.SecurityScan,
                            Command = MarkerCommand(marker), Source = CheckRunSourceEnum.Armada, Status = CheckRunStatusEnum.Failed,
                            WorkingDirectory = root
                        }).ConfigureAwait(false);
                        long before = (await database.Driver.CheckRuns.EnumerateAsync(new CheckRunQuery()).ConfigureAwait(false)).TotalRecords;
                        foreach (AuthContext caller in RestrictedCheckCallers())
                            foreach (CheckRun prior in new[] { overridden, unknown })
                            {
                                object result;
                                using (McpCallerContext.Begin(caller))
                                    result = await handlers["retry_check_run"](JsonSerializer.SerializeToElement(new { checkRunId = prior.Id })).ConfigureAwait(false);
                                AssertContains(CheckRunService.CommandOverrideRefusal, JsonSerializer.Serialize(result));
                                AssertFalse(File.Exists(marker));
                            }
                        AssertEqual(before, (await database.Driver.CheckRuns.EnumerateAsync(new CheckRunQuery()).ConfigureAwait(false)).TotalRecords);
                        // The outer transport catalog also denies captain/Ask access to both raw-control tools.
                        foreach (AuthContext caller in RestrictedCheckCallers())
                        {
                            AssertFalse(McpToolAccessPolicy.IsAllowed(caller, "run_check"));
                            AssertFalse(McpToolAccessPolicy.IsAllowed(caller, "retry_check_run"));
                            AssertFalse(McpToolAccessPolicy.IsAllowed(caller, "create_event"));
                        }
                    }
                    finally { Directory.Delete(root, true); }
                }
            }).ConfigureAwait(false);

            await RunTest("Real voyage arming permits scoped pending retry without trusting changed or unknown commands", async () =>
            {
                using (TestDatabase database = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    RawAuthorityHandlers(database, out CheckRunService service);
                    string root = Path.Combine(Path.GetTempPath(), "armada_armed_authority_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(root);
                    try
                    {
                        Vessel vessel = await AuthorityVesselAsync(database, root, "echo safe").ConfigureAwait(false);
                        WorkflowProfile profile = (await database.Driver.WorkflowProfiles.EnumerateAsync(new WorkflowProfileQuery()).ConfigureAwait(false)).Objects.Single();
                        profile.BuildCommand = "echo admitted build";
                        await database.Driver.WorkflowProfiles.UpdateAsync(profile).ConfigureAwait(false);
                        Voyage voyage = await database.Driver.Voyages.CreateAsync(new Voyage("Trusted arming")
                            { TenantId = Constants.DefaultTenantId, UserId = Constants.DefaultUserId }).ConfigureAwait(false);
                        Armada.Core.Settings.ArmadaSettings settings = new Armada.Core.Settings.ArmadaSettings();
                        settings.VoyageCheckArming.ArmSlop = false;
                        int armed = await new VoyageCheckArmingService(database.Driver, settings, new LoggingModule()).ArmAsync(voyage, vessel, "Test").ConfigureAwait(false);
                        AssertEqual(1, armed);
                        CheckRun pending = (await database.Driver.CheckRuns.EnumerateAsync(new CheckRunQuery()).ConfigureAwait(false)).Objects.Single();
                        AuthContext caller = RestrictedCheckCallers().First();
                        CheckRun waiting = await service.RetryAsync(caller, pending.Id).ConfigureAwait(false);
                        AssertEqual(CheckRunStatusEnum.Pending, waiting.Status, "An unresolved voyage with no stage commit stays pending; retry does not execute placeholder echo.");
                        await AuthorityGitAsync(root, "init", "-b", "main").ConfigureAwait(false);
                        await AuthorityGitAsync(root, "config", "user.name", "Fixture").ConfigureAwait(false);
                        await AuthorityGitAsync(root, "config", "user.email", "fixture@example.test").ConfigureAwait(false);
                        await File.WriteAllTextAsync(Path.Combine(root, "README"), "fixture").ConfigureAwait(false);
                        await AuthorityGitAsync(root, "add", "README").ConfigureAwait(false);
                        await AuthorityGitAsync(root, "commit", "-m", "fixture").ConfigureAwait(false);
                        string head = (await AuthorityGitAsync(root, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                        pending = (await database.Driver.CheckRuns.ReadAsync(pending.Id).ConfigureAwait(false))!;
                        pending.BranchName = "main"; pending.CommitHash = head;
                        await database.Driver.CheckRuns.UpdateAsync(pending).ConfigureAwait(false);
                        CheckRun stamped = await service.RetryAsync(caller, pending.Id).ConfigureAwait(false);
                        AssertEqual(CheckRunStatusEnum.Passed, stamped.Status, stamped.Summary ?? "Final profile Check executes");
                        AssertEqual("echo admitted build", stamped.Command);
                        AssertEqual(1, (await database.Driver.Events.EnumerateByEntityAsync("check_run", stamped.Id, 100).ConfigureAwait(false))
                            .Count(item => item.EventType == "check_run.command_authority"));
                        CheckRun stampedRetry = await service.RetryAsync(caller, stamped.Id).ConfigureAwait(false);
                        AssertEqual(CheckRunStatusEnum.Passed, stampedRetry.Status, "The newly stamped final receipt permits scoped retry.");
                        CheckRun nativeSlop = await service.RunAsync(caller, new CheckRunRequest
                            { VesselId = vessel.Id, Type = CheckRunTypeEnum.Slop, BranchName = "main", CommitHash = head }).ConfigureAwait(false);
                        AssertEqual(SlopCheckRunner.CommandLabel, nativeSlop.Command);
                        AssertEqual(1, (await database.Driver.Events.EnumerateByEntityAsync("check_run", nativeSlop.Id, 100).ConfigureAwait(false))
                            .Count(item => item.EventType == "check_run.command_authority"));
                        CheckRun nativeSlopRetry = await service.RetryAsync(caller, nativeSlop.Id).ConfigureAwait(false);
                        AssertEqual(SlopCheckRunner.CommandLabel, nativeSlopRetry.Command, "Native Slop keeps its supported scoped retry authority.");
                        pending.Command = "echo changed";
                        await database.Driver.CheckRuns.UpdateAsync(pending).ConfigureAwait(false);
                        bool refused = false;
                        try { await service.RetryAsync(caller, pending.Id).ConfigureAwait(false); }
                        catch (UnauthorizedAccessException exception) { refused = exception.Message == CheckRunService.CommandOverrideRefusal; }
                        AssertTrue(refused, "The armed receipt cannot authorize changed stored shell text.");
                    }
                    finally { Directory.Delete(root, true); }
                }
            }).ConfigureAwait(false);

            await RunTest("Profile-origin Check retry remains available to non-admin and rejects changed command binding", async () =>
            {
                using (TestDatabase database = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Dictionary<string, Func<JsonElement?, Task<object>>> handlers = RawAuthorityHandlers(database, out CheckRunService service);
                    string root = Path.Combine(Path.GetTempPath(), "armada_profile_retry_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(root);
                    try
                    {
                        string marker = Path.Combine(root, "executed");
                        Vessel vessel = await AuthorityVesselAsync(database, root, MarkerCommand(marker)).ConfigureAwait(false);
                        AuthContext caller = RestrictedCheckCallers().First();
                        CheckRun first = await service.RunAsync(caller, new CheckRunRequest { VesselId = vessel.Id, Type = CheckRunTypeEnum.SecurityScan }).ConfigureAwait(false);
                        AssertTrue(File.Exists(marker)); File.Delete(marker);
                        CheckRun retry = await service.RetryAsync(caller, first.Id).ConfigureAwait(false);
                        AssertEqual(CheckRunStatusEnum.Passed, retry.Status);
                        AssertTrue(File.Exists(marker)); File.Delete(marker);
                        first.Command = MarkerCommand(marker) + (OperatingSystem.IsWindows() ? " & rem changed" : " # changed");
                        await database.Driver.CheckRuns.UpdateAsync(first).ConfigureAwait(false);
                        object refused;
                        using (McpCallerContext.Begin(caller))
                            refused = await handlers["retry_check_run"](JsonSerializer.SerializeToElement(new { checkRunId = first.Id })).ConfigureAwait(false);
                        AssertContains(CheckRunService.CommandOverrideRefusal, JsonSerializer.Serialize(refused));
                        AssertFalse(File.Exists(marker));
                    }
                    finally { Directory.Delete(root, true); }
                }
            }).ConfigureAwait(false);
        }

        private static async Task<string> AuthorityGitAsync(string root, params string[] arguments)
        {
            System.Diagnostics.ProcessStartInfo start = new System.Diagnostics.ProcessStartInfo("git")
            { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            using (System.Diagnostics.Process process = System.Diagnostics.Process.Start(start)!)
            {
                Task<string> output = process.StandardOutput.ReadToEndAsync();
                Task<string> error = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().ConfigureAwait(false);
                string stdout = await output.ConfigureAwait(false); string stderr = await error.ConfigureAwait(false);
                if (process.ExitCode != 0) throw new InvalidOperationException("Fixture git exit " + process.ExitCode + ": " + stderr);
                return stdout;
            }
        }

        private static AuthContext[] RestrictedCheckCallers()
        {
            AuthContext mission = McpTestCaller.Operator; mission.MissionId = "msn_scope_guard";
            AuthContext ask = McpTestCaller.Operator; ask.AskThreadId = "ask_scope_guard"; ask.AskTurnId = "turn_scope_guard";
            return new[]
            {
                AuthContext.Authenticated(Constants.DefaultTenantId, Constants.DefaultUserId, false, true, "Test"),
                AuthContext.Authenticated(Constants.DefaultTenantId, Constants.DefaultUserId, false, false, "Test"), mission, ask
            };
        }

        private static string MarkerCommand(string path) => OperatingSystem.IsWindows()
            ? "echo executed>\"" + path + "\"" : "printf executed > '" + path.Replace("'", "'\\''") + "'";

        private static async Task<Vessel> AuthorityVesselAsync(TestDatabase database, string root, string command)
        {
            Vessel vessel = await database.Driver.Vessels.CreateAsync(new Vessel("command-authority", "")
            { TenantId = Constants.DefaultTenantId, UserId = Constants.DefaultUserId, WorkingDirectory = root, LocalPath = root }).ConfigureAwait(false);
            await database.Driver.WorkflowProfiles.CreateAsync(new WorkflowProfile
            {
                TenantId = Constants.DefaultTenantId, UserId = Constants.DefaultUserId,
                Name = "Command authority profile", Scope = WorkflowProfileScopeEnum.Vessel, VesselId = vessel.Id,
                IsDefault = true, Active = true, SecurityScanCommand = command
            }).ConfigureAwait(false);
            return vessel;
        }

        private static Dictionary<string, Func<JsonElement?, Task<object>>> RawAuthorityHandlers(TestDatabase database, out CheckRunService service)
        {
            LoggingModule logging = new LoggingModule(); logging.Settings.EnableConsole = false;
            WorkflowProfileService profiles = new WorkflowProfileService(database.Driver, logging);
            service = new CheckRunService(database.Driver, profiles, new VesselReadinessService(database.Driver, profiles, logging), logging);
            Dictionary<string, Func<JsonElement?, Task<object>>> handlers = new Dictionary<string, Func<JsonElement?, Task<object>>>();
            McpCheckRunTools.Register((name, _, _, handler) => handlers[name] = handler, database.Driver, service);
            return handlers;
        }
    }
}
