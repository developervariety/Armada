namespace Test.Shared.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Reflection;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Runtimes;
    using Armada.Server;
    using SyslogLogging;
    using Test.Shared.Infrastructure;
    using Touchstone.Core;
    using static Test.Shared.Infrastructure.Asserts;

    /// <summary>
    /// Descriptors for runtime model validation and launch passthrough in <see cref="AgentLifecycleHandler"/>.
    /// Cases cover model validation forwarding the requested model to the runtime, invalid-model and
    /// timeout error extraction, Mux endpoint and runtime-options JSON validation, launch model
    /// passthrough, heartbeat propagation to mission and voyage timestamps, silent-process liveness
    /// heartbeats, and final-message artifact preference over streamed output. Each case builds a fresh
    /// SQLite store; runtime-launching cases install a temporary cursor-agent shim on PATH.
    /// </summary>
    public sealed class AgentLifecycleHandlerSuite : IArmadaTestSuite
    {
        #region Private-Members

        private const string SuiteId = "Services.AgentLifecycleHandler";

        #endregion

        #region Public-Methods

        /// <summary>
        /// Build the descriptor for the Agent Lifecycle Handler suite.
        /// </summary>
        /// <returns>The suite descriptor.</returns>
        public TestSuiteDescriptor Build()
        {
            List<TestCaseDescriptor> cases = new List<TestCaseDescriptor>();

            cases.Add(CaseAsync("validate_model_async_returns_null_and_forwards_model", "ValidateModelAsync returns null and forwards model to runtime", TestTags.Positive, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                using (CursorShimScope shim = CursorShimScope.Create())
                {
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out _);

                    string? error = await handler.ValidateModelAsync(AgentRuntimeEnum.Cursor, "gpt-5.4-mini").ConfigureAwait(false);
                    string args = await WaitForRecordedArgsAsync(shim.ArgsFile, "gpt-5.4-mini").ConfigureAwait(false);

                    AssertNull(error, "Valid model should pass validation");
                    AssertContains("--model", args, "Validation runtime args should include model flag");
                    AssertContains("gpt-5.4-mini", args, "Validation runtime args should include requested model");
                }
            }));

            cases.Add(CaseAsync("validate_captain_model_async_returns_runtime_error_for_invalid_model", "ValidateCaptainModelAsync returns extracted runtime error for invalid model", TestTags.Negative, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                using (CursorShimScope shim = CursorShimScope.Create())
                {
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out _);
                    Captain captain = new Captain("validation-captain", AgentRuntimeEnum.Cursor)
                    {
                        Model = "bad-model"
                    };

                    string? error = await handler.ValidateCaptainModelAsync(captain).ConfigureAwait(false);
                    string args = await WaitForRecordedArgsAsync(shim.ArgsFile, "bad-model").ConfigureAwait(false);

                    AssertNotNull(error, "Invalid model should return an error");
                    AssertContains("bad-model", error!, "Error should include invalid model");
                    AssertContains("unknown model 'bad-model'", error!, "Error should include runtime output");
                    AssertContains("--model", args, "Captain validation should launch runtime with model flag");
                }
            }));

            cases.Add(CaseAsync("validate_captain_model_async_returns_timeout_error", "ValidateCaptainModelAsync returns timeout error when runtime does not exit", TestTags.Negative, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                using (CursorShimScope shim = CursorShimScope.Create())
                {
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out _, TimeSpan.FromSeconds(2));
                    Captain captain = new Captain("timeout-captain", AgentRuntimeEnum.Cursor)
                    {
                        Model = "hang-model"
                    };

                    string? error = await handler.ValidateCaptainModelAsync(captain).ConfigureAwait(false);
                    string args = await WaitForRecordedArgsAsync(shim.ArgsFile, "hang-model").ConfigureAwait(false);

                    AssertNotNull(error, "Timed-out validation should return an error");
                    AssertContains("hang-model", error!, "Error should include requested model");
                    AssertContains("timed out", error!, "Error should report validation timeout");
                    AssertContains("--model", args, "Timed-out validation should still launch runtime with model flag");
                }
            }));

            cases.Add(CaseAsync("validate_captain_model_async_uses_the_captain_account_login", "ValidateCaptainModelAsync runs the probe on the captain's usage-routing account login, as a launch does", TestTags.Positive, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                using (CursorShimScope shim = CursorShimScope.Create())
                {
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out ArmadaSettings settings);
                    Captain captain = new Captain("account-captain", AgentRuntimeEnum.Cursor) { Model = "account-model" };
                    BindCursorAccount(settings, captain, shim.WriteAccountKeyFile());

                    string? error = await handler.ValidateCaptainModelAsync(captain).ConfigureAwait(false);

                    AssertNull(error, "A model the captain's account serves must validate on that account's login: " + error);
                }
            }));

            cases.Add(CaseAsync("validate_captain_model_async_reports_a_model_the_account_cannot_serve", "ValidateCaptainModelAsync still reports a model the captain's account cannot serve", TestTags.Negative, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                using (CursorShimScope shim = CursorShimScope.Create())
                {
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out ArmadaSettings settings);
                    Captain captain = new Captain("account-captain", AgentRuntimeEnum.Cursor) { Model = "bad-model" };
                    BindCursorAccount(settings, captain, shim.WriteAccountKeyFile());

                    string? error = await handler.ValidateCaptainModelAsync(captain).ConfigureAwait(false);

                    AssertNotNull(error, "A model the account cannot serve must fail validation");
                    AssertContains("unknown model 'bad-model'", error!, "The error must carry the runtime's reason");
                    AssertFalse(ProviderQuotaLimitDetector.IsCreditAuthBenchSignal(error), "An unserved model must not read as a credit or authentication failure: " + error);
                }
            }));

            cases.Add(CaseAsync("validate_captain_model_async_names_an_unavailable_account_login", "ValidateCaptainModelAsync names the account reason when the captain's account login is unavailable", TestTags.Negative, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                using (CursorShimScope shim = CursorShimScope.Create())
                {
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out ArmadaSettings settings);
                    Captain captain = new Captain("account-captain", AgentRuntimeEnum.Cursor) { Model = "account-model" };
                    string missingKeyFile = Path.Combine(Path.GetTempPath(), "armada_missing_" + Guid.NewGuid().ToString("N"), AccountLoginPaths.CursorKeyFileName);
                    BindCursorAccount(settings, captain, missingKeyFile);

                    string? error = await handler.ValidateCaptainModelAsync(captain).ConfigureAwait(false);

                    AssertNotNull(error, "An account whose login is unavailable must fail validation");
                    AssertContains(CaptainAccountLaunch.ReasonCredentialUnavailable, error!, "The error must name the account reason a launch would refuse with");
                }
            }));

            cases.Add(CaseAsync("validate_captain_model_async_requires_mux_endpoint", "ValidateCaptainModelAsync requires Mux endpoint", TestTags.Negative, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out _);
                    Captain captain = new Captain("mux-captain", AgentRuntimeEnum.Mux)
                    {
                        RuntimeOptionsJson = CaptainRuntimeOptions.Serialize(new MuxCaptainOptions())
                    };

                    string? error = await handler.ValidateCaptainModelAsync(captain).ConfigureAwait(false);

                    AssertNotNull(error, "Mux validation should fail without an endpoint");
                    AssertContains("named endpoint", error!, "Mux validation should explain the missing endpoint requirement");
                }
            }));

            cases.Add(CaseAsync("validate_captain_model_async_rejects_invalid_mux_options_json", "ValidateCaptainModelAsync rejects invalid Mux runtime options JSON", TestTags.Negative, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out _);
                    Captain captain = new Captain("mux-captain", AgentRuntimeEnum.Mux)
                    {
                        RuntimeOptionsJson = "{not valid json}"
                    };

                    string? error = await handler.ValidateCaptainModelAsync(captain).ConfigureAwait(false);

                    AssertNotNull(error, "Mux validation should fail when runtime options JSON is invalid");
                    AssertContains("invalid JSON", error!, "Mux validation should report invalid JSON");
                }
            }));

            cases.Add(CaseAsync("validate_api_endpoint_captain_rejects_disabled_endpoint", "ValidateCaptainModelAsync rejects a disabled API endpoint", TestTags.Negative, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ModelEndpoint endpoint = new ModelEndpoint
                    {
                        TenantId = "tenant-api-captain",
                        UserId = "user-api-captain",
                        Name = "Disabled inference",
                        Kind = ModelEndpointKindEnum.Inference,
                        Provider = ModelProviderEnum.OpenAICompatible,
                        BaseUrl = "http://localhost:9999",
                        Model = "disabled-model",
                        Enabled = false
                    };
                    await testDb.Driver.ModelEndpoints.CreateAsync(endpoint).ConfigureAwait(false);
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out _);
                    Captain captain = new Captain("API endpoint captain", AgentRuntimeEnum.ApiEndpoint)
                    {
                        TenantId = endpoint.TenantId,
                        UserId = endpoint.UserId,
                        ModelEndpointId = endpoint.Id
                    };

                    string? error = await handler.ValidateCaptainModelAsync(captain).ConfigureAwait(false);
                    AssertNotNull(error, "A disabled endpoint must fail captain admission");
                    AssertContains("disabled", error!, "Admission error must identify disabled endpoint");
                    CaptainModelValidationFailure? failure = await handler.ValidateCaptainModelDetailedAsync(captain).ConfigureAwait(false);
                    AssertNotNull(failure, "A disabled endpoint returns a typed failure");
                    AssertEqual(CaptainModelValidationFailureEnum.EndpointDisabled, failure!.Reason, "The failure names the disabled endpoint");
                    AssertEqual(error, failure.Message, "The typed failure keeps the readable message");
                }
            }));

            cases.Add(CaseAsync("validate_api_endpoint_captain_rejects_cross_tenant_endpoint", "ValidateCaptainModelAsync rejects a cross-tenant endpoint", TestTags.Negative, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ModelEndpoint endpoint = new ModelEndpoint
                    {
                        TenantId = "tenant-owned",
                        UserId = "user-owned",
                        Name = "Owned inference",
                        Kind = ModelEndpointKindEnum.Inference,
                        Provider = ModelProviderEnum.OpenAICompatible,
                        BaseUrl = "http://localhost:9999",
                        Model = "owned-model",
                        Enabled = true
                    };
                    await testDb.Driver.ModelEndpoints.CreateAsync(endpoint).ConfigureAwait(false);
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out _);
                    Captain captain = new Captain("Cross tenant captain", AgentRuntimeEnum.ApiEndpoint)
                    {
                        TenantId = "tenant-other",
                        UserId = "user-other",
                        ModelEndpointId = endpoint.Id
                    };

                    string? error = await handler.ValidateCaptainModelAsync(captain).ConfigureAwait(false);
                    AssertNotNull(error, "A cross-tenant endpoint must fail captain admission");
                    AssertContains("not available", error!, "Cross-tenant admission must be denied without endpoint details");
                }
            }));

            cases.Add(CaseAsync("validate_api_endpoint_captain_rejects_private_endpoint_owner_mismatch", "ValidateCaptainModelAsync rejects a private endpoint owned by another user", TestTags.Negative, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ModelEndpoint endpoint = new ModelEndpoint
                    {
                        TenantId = "tenant-private-api",
                        UserId = "user-owner",
                        Scope = ScopeEnum.UserSpecific,
                        Name = "Private inference",
                        Kind = ModelEndpointKindEnum.Inference,
                        Provider = ModelProviderEnum.OpenAICompatible,
                        BaseUrl = "http://localhost:9999",
                        Model = "private-model",
                        Enabled = true
                    };
                    await testDb.Driver.ModelEndpoints.CreateAsync(endpoint).ConfigureAwait(false);
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out _);
                    Captain captain = new Captain("Private endpoint captain", AgentRuntimeEnum.ApiEndpoint)
                    {
                        TenantId = endpoint.TenantId,
                        UserId = "user-other",
                        ModelEndpointId = endpoint.Id
                    };

                    string? error = await handler.ValidateCaptainModelAsync(captain).ConfigureAwait(false);
                    AssertNotNull(error, "A private endpoint owner mismatch must fail admission");
                    AssertContains("not available", error!, "Private endpoint denial must not disclose ownership");
                }
            }));

            cases.Add(CaseAsync("validate_api_endpoint_captain_rejects_model_mismatch", "ValidateCaptainModelAsync rejects a captain model that differs from the endpoint", TestTags.Negative, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ModelEndpoint endpoint = new ModelEndpoint
                    {
                        TenantId = "tenant-model-api",
                        UserId = "user-model-api",
                        Name = "Configured inference",
                        Kind = ModelEndpointKindEnum.Inference,
                        Provider = ModelProviderEnum.OpenAICompatible,
                        BaseUrl = "http://localhost:9999",
                        Model = "configured-model",
                        Enabled = true
                    };
                    await testDb.Driver.ModelEndpoints.CreateAsync(endpoint).ConfigureAwait(false);
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out _);
                    Captain captain = new Captain("Model mismatch captain", AgentRuntimeEnum.ApiEndpoint)
                    {
                        TenantId = endpoint.TenantId,
                        UserId = endpoint.UserId,
                        ModelEndpointId = endpoint.Id,
                        Model = "different-model"
                    };

                    string? error = await handler.ValidateCaptainModelAsync(captain).ConfigureAwait(false);
                    AssertNotNull(error, "A mismatched captain model must fail admission");
                    AssertContains("must match", error!, "Model mismatch must be explicit");
                }
            }));

            cases.Add(CaseAsync("api_endpoint_launch_records_provider_usage_as_mission_token_usage", "An API captain launch records provider-reported usage through mission token accounting", TestTags.Positive, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string worktreePath = Path.Combine(Path.GetTempPath(), "armada_api_launch_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(worktreePath);
                    try
                    {
                        TenantMetadata tenant = await testDb.Driver.Tenants.CreateAsync(new TenantMetadata("ApiUsageTenant")).ConfigureAwait(false);
                        UserMaster user = await testDb.Driver.Users.CreateAsync(new UserMaster(tenant.Id, "api-usage@lifecycle.test", "pass")).ConfigureAwait(false);
                        ModelEndpoint endpoint = new ModelEndpoint
                        {
                            TenantId = tenant.Id,
                            UserId = user.Id,
                            Name = "Usage endpoint",
                            Kind = ModelEndpointKindEnum.Inference,
                            Provider = ModelProviderEnum.OpenAICompatible,
                            BaseUrl = "http://127.0.0.1:9",
                            Model = "usage-model",
                            Enabled = true
                        };
                        await testDb.Driver.ModelEndpoints.CreateAsync(endpoint).ConfigureAwait(false);

                        UsageScriptRuntimeFactory factory = new UsageScriptRuntimeFactory(CreateLogging());
                        StubAdmiralService admiral = new StubAdmiralService
                        {
                            OnHandleProcessExitWithError = async (_, _, _, completedMissionId, _, _) =>
                            {
                                // Model the real admiral: completion decides durable state before releasing launch ownership.
                                Mission completed = (await testDb.Driver.Missions.ReadAsync(completedMissionId).ConfigureAwait(false))!;
                                completed.Status = MissionStatusEnum.WorkProduced;
                                completed.CompletedUtc = DateTime.UtcNow;
                                await testDb.Driver.Missions.UpdateAsync(completed).ConfigureAwait(false);
                            }
                        };
                        AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out ArmadaSettings settings, null, factory, admiral);
                        Captain captain = new Captain("api-usage-captain", AgentRuntimeEnum.ApiEndpoint)
                        {
                            TenantId = endpoint.TenantId,
                            UserId = endpoint.UserId,
                            ModelEndpointId = endpoint.Id,
                            Model = "usage-model",
                            State = CaptainStateEnum.Working
                        };
                        Mission mission = new Mission("API usage mission")
                        {
                            TenantId = endpoint.TenantId,
                            UserId = endpoint.UserId,
                            CaptainId = captain.Id,
                            Status = MissionStatusEnum.InProgress,
                            Persona = "Worker",
                            BranchName = "feature/api-usage"
                        };
                        captain.CurrentMissionId = mission.Id;
                        await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);
                        await testDb.Driver.Missions.CreateAsync(mission).ConfigureAwait(false);
                        Dock dock = new Dock { BranchName = "feature/api-usage", WorktreePath = worktreePath };

                        int processId;
                        // Hold only deferred persistence so the record must survive the completed launch, not win a scheduling race.
                        using (IDisposable persistenceBoundary = await MissionExecutionBoundary.Locks.AcquireAsync(mission.Id).ConfigureAwait(false))
                        {
                            processId = await handler.HandleLaunchAgentAsync(captain, mission, dock).ConfigureAwait(false);
                            AssertTrue(processId > 0, "The API captain launch must return its synthetic process id.");
                            await WaitForConditionAsync(() => Task.FromResult(handler.IsProcessExitHandled(processId)),
                                TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                        }
                        AssertEqual(1, factory.EndpointCreations, "The launch must create exactly one runtime from the admitted endpoint.");

                        ArmadaEvent? usageEvent = null;
                        await WaitForConditionAsync(async () =>
                        {
                            List<ArmadaEvent> events = await testDb.Driver.Events.EnumerateByMissionAsync(mission.Id, 50).ConfigureAwait(false);
                            usageEvent = events.Find(item => item.EventType == "mission.token_usage");
                            return usageEvent != null;
                        }, TimeSpan.FromSeconds(10)).ConfigureAwait(false);

                        AssertNotNull(usageEvent, "Provider usage must reach mission token accounting.");
                        AssertEqual(captain.Id, usageEvent!.CaptainId);
                        AssertContains("\"InputTokens\":12", usageEvent.Payload ?? String.Empty, "The event must carry provider input tokens.");
                        AssertContains("\"OutputTokens\":7", usageEvent.Payload ?? String.Empty, "The event must carry provider output tokens.");
                        AssertContains("usage-model", usageEvent.Payload ?? String.Empty, "The event must name the endpoint model.");
                    }
                    finally
                    {
                        try { Directory.Delete(worktreePath, true); } catch { }
                    }
                }
            }));

            cases.Add(CaseAsync("api_endpoint_compaction_is_recorded_as_mission_event", "A real API captain run that crosses the compaction threshold records what it removed as a mission event", TestTags.Positive, async () =>
            {
                // The runtime raises the record; only the launch path's subscription turns it into a stored
                // event. The scripted model reads a large file until the conversation crosses the threshold, so
                // the record travels the production loop, not a direct call.
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string worktreePath = Path.Combine(Path.GetTempPath(), "armada_api_compaction_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(worktreePath);
                    try
                    {
                        System.Text.StringBuilder large = new System.Text.StringBuilder();
                        for (int line = 0; line < 2000; line++) large.Append(new string('y', 100)).Append('\n');
                        File.WriteAllText(Path.Combine(worktreePath, "large.txt"), large.ToString());

                        TenantMetadata tenant = await testDb.Driver.Tenants.CreateAsync(new TenantMetadata("ApiCompactionTenant")).ConfigureAwait(false);
                        UserMaster user = await testDb.Driver.Users.CreateAsync(new UserMaster(tenant.Id, "api-compaction@lifecycle.test", "pass")).ConfigureAwait(false);
                        ModelEndpoint endpoint = new ModelEndpoint
                        {
                            TenantId = tenant.Id,
                            UserId = user.Id,
                            Name = "Compaction endpoint",
                            Kind = ModelEndpointKindEnum.Inference,
                            Provider = ModelProviderEnum.OpenAICompatible,
                            BaseUrl = "http://127.0.0.1:9",
                            Model = "compaction-model",
                            Enabled = true
                        };
                        await testDb.Driver.ModelEndpoints.CreateAsync(endpoint).ConfigureAwait(false);

                        CompactionScriptRuntimeFactory factory = new CompactionScriptRuntimeFactory(CreateLogging());
                        TaskCompletionSource<bool> exitObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        StubAdmiralService admiral = new StubAdmiralService
                        {
                            OnHandleProcessExitWithError = (_, _, _, _, _, _) =>
                            {
                                exitObserved.TrySetResult(true);
                                return Task.CompletedTask;
                            }
                        };
                        AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out ArmadaSettings settings, null, factory, admiral);
                        Captain captain = new Captain("api-compaction-captain", AgentRuntimeEnum.ApiEndpoint)
                        {
                            TenantId = endpoint.TenantId,
                            UserId = endpoint.UserId,
                            ModelEndpointId = endpoint.Id,
                            Model = "compaction-model",
                            State = CaptainStateEnum.Working
                        };
                        Mission mission = new Mission("API compaction mission")
                        {
                            TenantId = endpoint.TenantId,
                            UserId = endpoint.UserId,
                            CaptainId = captain.Id,
                            Status = MissionStatusEnum.InProgress,
                            Persona = "Worker",
                            BranchName = "feature/api-compaction"
                        };
                        captain.CurrentMissionId = mission.Id;
                        await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);
                        await testDb.Driver.Missions.CreateAsync(mission).ConfigureAwait(false);
                        Dock dock = new Dock { BranchName = "feature/api-compaction", WorktreePath = worktreePath };

                        int processId = await handler.HandleLaunchAgentAsync(captain, mission, dock).ConfigureAwait(false);
                        AssertTrue(processId > 0, "The API captain launch must return its synthetic process id.");

                        try
                        {
                            ArmadaEvent? compactionEvent = null;
                            await WaitForConditionAsync(async () =>
                            {
                                List<ArmadaEvent> events = await testDb.Driver.Events.EnumerateByMissionAsync(mission.Id, 50).ConfigureAwait(false);
                                compactionEvent = events.Find(item => item.EventType == "mission.context_compacted");
                                return compactionEvent != null;
                            }, TimeSpan.FromSeconds(20)).ConfigureAwait(false);

                            AssertNotNull(compactionEvent, "A compaction during a mission run must be stored on the mission.");
                            AssertEqual(captain.Id, compactionEvent!.CaptainId);
                            RuntimeContextCompaction? record = System.Text.Json.JsonSerializer.Deserialize<RuntimeContextCompaction>(compactionEvent.Payload ?? "null");
                            AssertNotNull(record, "The event payload must be the compaction record.");
                            AssertTrue(record!.CompactedResults > 0, "The record must count the replaced results.");
                            AssertTrue(record.DroppedBytes > 100 * 1024, "The record must carry the removed bytes.");
                            AssertTrue(record.DroppedBytesByTool.ContainsKey("read_file"), "The record must name the tool whose results were removed.");
                            AssertTrue(record.BytesAfter < record.BytesBefore, "The record must carry the sizes around the pass.");
                        }
                        finally
                        {
                            factory.AllowCompletion.TrySetResult(true);
                            ApiAgentRuntime.CancelTracked(processId);
                            await exitObserved.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                            await WaitForConditionAsync(() => Task.FromResult(!ApiAgentRuntime.IsTracked(processId)),
                                TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        try { Directory.Delete(worktreePath, true); } catch { }
                    }
                }
            }));

            cases.Add(CaseAsync("mission_launch_offers_api_endpoint_captain_the_command_tool", "A mission launch offers an API-endpoint captain the run_command tool", TestTags.Positive, async () =>
            {
                // The launch path is the ONE place the command tool is switched on. Without this case, deleting
                // that line would pass every other test while eligibility kept admitting API-endpoint Judges that
                // could no longer run a command.
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string worktreePath = Path.Combine(Path.GetTempPath(), "armada_api_command_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(worktreePath);
                    try
                    {
                        TenantMetadata tenant = await testDb.Driver.Tenants.CreateAsync(new TenantMetadata("ApiCommandTenant")).ConfigureAwait(false);
                        UserMaster user = await testDb.Driver.Users.CreateAsync(new UserMaster(tenant.Id, "api-command@lifecycle.test", "pass")).ConfigureAwait(false);
                        ModelEndpoint endpoint = new ModelEndpoint
                        {
                            TenantId = tenant.Id,
                            UserId = user.Id,
                            Name = "Command endpoint",
                            Kind = ModelEndpointKindEnum.Inference,
                            Provider = ModelProviderEnum.OpenAICompatible,
                            BaseUrl = "http://127.0.0.1:9",
                            Model = "command-model",
                            Enabled = true
                        };
                        await testDb.Driver.ModelEndpoints.CreateAsync(endpoint).ConfigureAwait(false);

                        UsageScriptRuntimeFactory factory = new UsageScriptRuntimeFactory(CreateLogging());
                        AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out ArmadaSettings settings, null, factory);
                        Captain captain = new Captain("api-command-captain", AgentRuntimeEnum.ApiEndpoint)
                        {
                            TenantId = endpoint.TenantId,
                            UserId = endpoint.UserId,
                            ModelEndpointId = endpoint.Id,
                            Model = "command-model",
                            State = CaptainStateEnum.Working
                        };
                        Mission mission = new Mission("API command mission")
                        {
                            TenantId = endpoint.TenantId,
                            UserId = endpoint.UserId,
                            CaptainId = captain.Id,
                            Status = MissionStatusEnum.InProgress,
                            Persona = "Judge",
                            BranchName = "feature/api-command"
                        };
                        captain.CurrentMissionId = mission.Id;
                        await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);
                        await testDb.Driver.Missions.CreateAsync(mission).ConfigureAwait(false);
                        Dock dock = new Dock { BranchName = "feature/api-command", WorktreePath = worktreePath };

                        int processId = await handler.HandleLaunchAgentAsync(captain, mission, dock).ConfigureAwait(false);
                        AssertTrue(processId > 0, "A Judge mission on an API-endpoint captain must launch.");

                        await WaitForConditionAsync(() =>
                        {
                            lock (factory.Clients) return Task.FromResult(factory.Clients.Count > 0 && factory.Clients[0].OfferedTools.Count > 0);
                        }, TimeSpan.FromSeconds(10)).ConfigureAwait(false);

                        List<string> offered;
                        lock (factory.Clients) offered = new List<string>(factory.Clients[0].OfferedTools);
                        AssertTrue(offered.Contains("run_command"),
                            "A mission launch must offer the model run_command; offered: " + String.Join(", ", offered));
                    }
                    finally
                    {
                        try { Directory.Delete(worktreePath, true); } catch { }
                    }
                }
            }));

            cases.Add(CaseAsync("handle_launch_agent_async_passes_captain_model_to_runtime", "HandleLaunchAgentAsync passes captain model to runtime startup", TestTags.Positive, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                using (CursorShimScope shim = CursorShimScope.Create())
                {
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out ArmadaSettings settings);
                    string worktreePath = Path.Combine(Path.GetTempPath(), "armada_cursor_launch_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(worktreePath);

                    try
                    {
                        Captain captain = new Captain("launch-captain", AgentRuntimeEnum.Cursor)
                        {
                            Model = "cursor-model"
                        };

                        Mission mission = new Mission("Launch mission")
                        {
                            Persona = "Test Engineer",
                            BranchName = "feature/model-pass"
                        };

                        Dock dock = new Dock
                        {
                            BranchName = "feature/model-pass",
                            WorktreePath = worktreePath
                        };
                        string logFilePath = Path.Combine(settings.LogDirectory, "missions", mission.Id + ".log");

                        int processId = await handler.HandleLaunchAgentAsync(captain, mission, dock).ConfigureAwait(false);
                        string logContents = await WaitForFileContainsAsync(logFilePath, "cursor-model").ConfigureAwait(false);

                        AssertTrue(processId > 0, "Launch should return a process id");
                        AssertContains("--model cursor-model", logContents, "Launch log should include captain model flag");
                    }
                    finally
                    {
                        try { Directory.Delete(worktreePath, true); } catch { }
                    }
                }
            }));

            cases.Add(CaseAsync("handle_launch_agent_async_correlates_typed_provider_errors_by_process", "HandleLaunchAgentAsync keeps the strongest typed provider error with its process and clears it after exit", TestTags.Positive, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string worktreePath = Path.Combine(Path.GetTempPath(), "armada_provider_error_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(worktreePath);
                    try
                    {
                        ScriptedProviderErrorRuntime firstRuntime = new ScriptedProviderErrorRuntime(51001, new RuntimeProviderError { HttpStatusCode = 401 });
                        ScriptedProviderErrorRuntime secondRuntime = new ScriptedProviderErrorRuntime(51002, new RuntimeProviderError { HttpStatusCode = 429 });
                        ScriptedProviderErrorRuntime directRuntime = new ScriptedProviderErrorRuntime(51003, new RuntimeProviderError { HttpStatusCode = 402 });
                        ScriptedOrdinaryLifecycleRuntime ordinaryRuntime = new ScriptedOrdinaryLifecycleRuntime(51004);
                        ScriptedProviderErrorRuntime reusedRuntime = new ScriptedProviderErrorRuntime(51001, new RuntimeProviderError { HttpStatusCode = 403 });
                        ScriptedProviderErrorRuntime blockedOldRuntime = new ScriptedProviderErrorRuntime(51005, new RuntimeProviderError { HttpStatusCode = 401 });
                        ScriptedProviderErrorRuntime blockedNewRuntime = new ScriptedProviderErrorRuntime(51005, new RuntimeProviderError { HttpStatusCode = 403 });
                        ScriptedLifecycleRuntimeFactory runtimeFactory = new ScriptedLifecycleRuntimeFactory(
                            CreateLogging(),
                            new Armada.Runtimes.Interfaces.IAgentRuntime[] { firstRuntime, secondRuntime, directRuntime, ordinaryRuntime, reusedRuntime, blockedOldRuntime, blockedNewRuntime });
                        StubAdmiralService admiral = new StubAdmiralService();
                        System.Collections.Concurrent.ConcurrentDictionary<int, System.Collections.Concurrent.ConcurrentQueue<RuntimeProviderError?>> exits =
                            new System.Collections.Concurrent.ConcurrentDictionary<int, System.Collections.Concurrent.ConcurrentQueue<RuntimeProviderError?>>();
                        TaskCompletionSource<bool> blockedExitEntered = new TaskCompletionSource<bool>();
                        TaskCompletionSource<bool> releaseBlockedExit = new TaskCompletionSource<bool>();
                        int blockedExitCalls = 0;
                        admiral.OnHandleProcessExitWithError = async (processId, exitCode, captainId, missionId, providerError, token) =>
                        {
                            if (processId == 51005 && Interlocked.Increment(ref blockedExitCalls) == 1)
                            {
                                blockedExitEntered.TrySetResult(true);
                                await releaseBlockedExit.Task.ConfigureAwait(false);
                            }
                            exits.GetOrAdd(processId, key => new System.Collections.Concurrent.ConcurrentQueue<RuntimeProviderError?>()).Enqueue(providerError);
                        };
                        AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out _, null, runtimeFactory, admiral);

                        await LaunchSyntheticRuntimeAsync(handler, "typed-first", "First typed exit", "feature/typed-first", worktreePath).ConfigureAwait(false);
                        await LaunchSyntheticRuntimeAsync(handler, "typed-second", "Second typed exit", "feature/typed-second", worktreePath).ConfigureAwait(false);
                        await LaunchSyntheticRuntimeAsync(handler, "typed-direct", "Direct typed exit", "feature/typed-direct", worktreePath).ConfigureAwait(false);
                        await LaunchSyntheticRuntimeAsync(handler, "typed-ordinary", "Ordinary exit", "feature/typed-ordinary", worktreePath).ConfigureAwait(false);

                        // A later generic failure has lower rank and must not replace the provider evidence.
                        firstRuntime.PublishProviderError(new RuntimeProviderError { HttpStatusCode = 500 });
                        secondRuntime.PublishProviderError(new RuntimeProviderError { HttpStatusCode = 401 });

                        // Exit in reverse launch order to prove that evidence follows the PID, not the latest launch.
                        secondRuntime.RaiseExit();
                        firstRuntime.RaiseExit();
                        ordinaryRuntime.RaiseExit();

                        RuntimeProviderError? firstError = await WaitForExitEvidenceAsync(exits, 51001).ConfigureAwait(false);
                        RuntimeProviderError? secondError = await WaitForExitEvidenceAsync(exits, 51002).ConfigureAwait(false);
                        RuntimeProviderError? ordinaryError = await WaitForExitEvidenceAsync(exits, 51004).ConfigureAwait(false);

                        AssertEqual(401, firstError?.HttpStatusCode, "The first process must retain its auth evidence after a generic 500.");
                        AssertEqual(429, secondError?.HttpStatusCode, "The second process must retain its quota evidence after a weaker auth event.");
                        AssertNull(ordinaryError, "A runtime without the optional typed-evidence source must keep working.");

                        await handler.HandleAgentProcessExitedAsync(51003, 1, "typed-direct", "direct-mission").ConfigureAwait(false);
                        RuntimeProviderError? directError = exits[51003].TryDequeue(out RuntimeProviderError? firstDirectError) ? firstDirectError : null;
                        AssertEqual(402, directError?.HttpStatusCode, "Typed evidence emitted before OnProcessStarted must reach the admiral.");
                        directRuntime.PublishProviderError(new RuntimeProviderError { HttpStatusCode = 429 });
                        await handler.HandleAgentProcessExitedAsync(51003, 1, "typed-direct", "direct-mission").ConfigureAwait(false);
                        RuntimeProviderError? directDuplicate = exits[51003].TryDequeue(out RuntimeProviderError? repeatedDirectError) ? repeatedDirectError : null;
                        AssertNull(directDuplicate, "The direct async exit path must unsubscribe and consume provider evidence once.");

                        // A closed source cannot contaminate a later launch if the OS reuses its PID.
                        await LaunchSyntheticRuntimeAsync(handler, "typed-reused", "Reused PID exit", "feature/typed-reused", worktreePath).ConfigureAwait(false);
                        firstRuntime.PublishProviderError(new RuntimeProviderError { HttpStatusCode = 429 });
                        firstRuntime.RaiseExit();
                        reusedRuntime.RaiseExit();
                        RuntimeProviderError? reusedError = await WaitForExitEvidenceAsync(exits, 51001).ConfigureAwait(false);
                        AssertEqual(403, reusedError?.HttpStatusCode, "A stale exit callback must not remove the reused PID's mapping or evidence.");

                        // Keep the old exit inside the admiral while a new launch reuses its PID. Its later
                        // cleanup must remove only the old launch owner and preserve the new source and packet.
                        await LaunchSyntheticRuntimeAsync(handler, "typed-blocked-old", "Blocked old exit", "feature/blocked-old", worktreePath).ConfigureAwait(false);
                        Task blockedOldExit = handler.HandleAgentProcessExitedAsync(51005, 1, "typed-blocked-old", "blocked-old-mission");
                        await blockedExitEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        await LaunchSyntheticRuntimeAsync(handler, "typed-blocked-new", "Blocked new exit", "feature/blocked-new", worktreePath).ConfigureAwait(false);
                        releaseBlockedExit.TrySetResult(true);
                        await blockedOldExit.ConfigureAwait(false);
                        RuntimeProviderError? blockedOldError = await WaitForExitEvidenceAsync(exits, 51005).ConfigureAwait(false);
                        AssertEqual(401, blockedOldError?.HttpStatusCode, "The blocked old exit must carry its own error.");

                        blockedNewRuntime.RaiseExit();
                        RuntimeProviderError? blockedNewError = await WaitForExitEvidenceAsync(exits, 51005).ConfigureAwait(false);
                        AssertEqual(403, blockedNewError?.HttpStatusCode, "Old asynchronous cleanup must preserve the new launch's PID owner and provider source.");
                    }
                    finally
                    {
                        Directory.Delete(worktreePath, true);
                    }
                }
            }));

            cases.Add(CaseAsync("handle_agent_heartbeat_updates_mission_and_voyage_timestamps", "HandleAgentHeartbeat updates mission and voyage timestamps", TestTags.Positive, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out _);

                    Captain captain = new Captain("heartbeat-captain", AgentRuntimeEnum.Cursor);
                    await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Voyage voyage = new Voyage("Heartbeat voyage", "Telemetry proof");
                    await testDb.Driver.Voyages.CreateAsync(voyage).ConfigureAwait(false);

                    Mission mission = new Mission("Heartbeat mission")
                    {
                        VoyageId = voyage.Id
                    };
                    await testDb.Driver.Missions.CreateAsync(mission).ConfigureAwait(false);

                    Mission? beforeMission = await testDb.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false);
                    Voyage? beforeVoyage = await testDb.Driver.Voyages.ReadAsync(voyage.Id).ConfigureAwait(false);
                    AssertNotNull(beforeMission);
                    AssertNotNull(beforeVoyage);

                    RegisterTrackedProcess(handler, 424242, captain.Id, mission.Id);

                    await Task.Delay(20).ConfigureAwait(false);
                    handler.HandleAgentHeartbeat(424242, "still running");

                    await WaitForConditionAsync(async () =>
                    {
                        Captain? refreshedCaptain = await testDb.Driver.Captains.ReadAsync(captain.Id).ConfigureAwait(false);
                        Mission? refreshedMission = await testDb.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false);
                        Voyage? refreshedVoyage = await testDb.Driver.Voyages.ReadAsync(voyage.Id).ConfigureAwait(false);

                        return refreshedCaptain?.LastHeartbeatUtc.HasValue == true
                            && refreshedMission != null
                            && refreshedMission.LastUpdateUtc > beforeMission!.LastUpdateUtc
                            && refreshedVoyage != null
                            && refreshedVoyage.LastUpdateUtc > beforeVoyage!.LastUpdateUtc;
                    }).ConfigureAwait(false);
                }
            }));

            cases.Add(CaseAsync("silent_process_refreshes_liveness_not_heartbeat", "Silent running process refreshes process-liveness but not the output heartbeat", TestTags.Negative, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out ArmadaSettings settings);
                    settings.HeartbeatIntervalSeconds = 5;

                    Captain captain = new Captain("silent-heartbeat-captain", AgentRuntimeEnum.Cursor);
                    await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Voyage voyage = new Voyage("Silent heartbeat voyage", "Telemetry proof");
                    await testDb.Driver.Voyages.CreateAsync(voyage).ConfigureAwait(false);

                    Mission mission = new Mission("Silent heartbeat mission")
                    {
                        VoyageId = voyage.Id
                    };
                    await testDb.Driver.Missions.CreateAsync(mission).ConfigureAwait(false);

                    Mission? beforeMission = await testDb.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false);
                    Voyage? beforeVoyage = await testDb.Driver.Voyages.ReadAsync(voyage.Id).ConfigureAwait(false);
                    AssertNotNull(beforeMission);
                    AssertNotNull(beforeVoyage);

                    using Process process = StartSilentProcess();
                    RegisterTrackedProcess(handler, process.Id, captain.Id, mission.Id);
                    StartTrackedProcessHeartbeat(handler, process.Id, captain.Id, mission.Id);

                    try
                    {
                        await WaitForConditionAsync(async () =>
                        {
                            Captain? refreshedCaptain = await testDb.Driver.Captains.ReadAsync(captain.Id).ConfigureAwait(false);
                            Mission? refreshedMission = await testDb.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false);
                            Voyage? refreshedVoyage = await testDb.Driver.Voyages.ReadAsync(voyage.Id).ConfigureAwait(false);

                            // The liveness loop refreshes process-liveness for a merely-alive process.
                            return refreshedCaptain?.LastProcessAliveUtc.HasValue == true;
                        }, TimeSpan.FromSeconds(8)).ConfigureAwait(false);

                        // Invariant behind the stall-detection fix: a silent-but-alive process
                        // refreshes process-liveness but must NOT advance the output heartbeat,
                        // otherwise a stalled agent would be masked.
                        Captain? afterCaptain = await testDb.Driver.Captains.ReadAsync(captain.Id).ConfigureAwait(false);
                        AssertNotNull(afterCaptain);
                        AssertNotNull(afterCaptain!.LastProcessAliveUtc, "process-liveness refreshed for a silent process");
                        AssertNull(afterCaptain.LastHeartbeatUtc, "output heartbeat NOT advanced by a silent process");
                    }
                    finally
                    {
                        try
                        {
                            if (!process.HasExited)
                            {
                                process.Kill(entireProcessTree: true);
                                process.WaitForExit(5000);
                            }
                        }
                        catch { }
                    }
                }
            }));

            cases.Add(CaseAsync("get_and_clear_mission_output_prefers_final_artifact", "GetAndClearMissionOutput prefers final message artifact over streamed output", TestTags.Positive, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out _);
                    string missionId = "msn_final_output_prefers_artifact";
                    string artifactDirectory = Path.Combine(Path.GetTempPath(), "armada_final_output_" + Guid.NewGuid().ToString("N"));
                    string artifactPath = Path.Combine(artifactDirectory, missionId + ".txt");
                    Directory.CreateDirectory(artifactDirectory);

                    try
                    {
                        SeedMissionOutput(handler, missionId, "streamed intermediate output");
                        RegisterFinalMessageArtifact(handler, missionId, artifactPath);
                        await File.WriteAllTextAsync(artifactPath, "[ARMADA:RESULT] COMPLETE\ncanonical final response").ConfigureAwait(false);

                        string? output = handler.GetAndClearMissionOutput(missionId);

                        AssertNotNull(output);
                        AssertContains("canonical final response", output!, "Canonical final response should win over streamed output");
                        AssertFalse(output!.Contains("streamed intermediate output", StringComparison.Ordinal), "Stream noise should not be persisted as AgentOutput when a final artifact exists");
                        AssertFalse(File.Exists(artifactPath), "Final message artifact should be deleted after retrieval");
                    }
                    finally
                    {
                        try { Directory.Delete(artifactDirectory, true); } catch { }
                    }
                }
            }));

            cases.Add(CaseAsync("handle_agent_output_stores_papercut_marker_as_event", "HandleAgentOutput stores a papercut marker as an event", TestTags.Positive, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out _);

                    Vessel vessel = new Vessel("PapercutVessel", "https://github.com/test/papercut");
                    Voyage voyage = new Voyage("Papercut voyage");
                    Captain captain = new Captain("papercut-captain", AgentRuntimeEnum.Cursor);
                    Mission mission = new Mission("Papercut mission");
                    mission.VesselId = vessel.Id;
                    mission.VoyageId = voyage.Id;
                    mission.Persona = "Worker";
                    mission.CaptainId = captain.Id;
                    captain.CurrentMissionId = mission.Id;

                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                    await testDb.Driver.Voyages.CreateAsync(voyage).ConfigureAwait(false);
                    await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);
                    await testDb.Driver.Missions.CreateAsync(mission).ConfigureAwait(false);

                    int processId = 828282;
                    RegisterTrackedProcess(handler, processId, captain.Id, mission.Id);

                    handler.HandleAgentOutput(
                        processId,
                        "[ARMADA:PAPERCUT] {\"category\":\"MissingDoc\",\"severity\":\"Medium\",\"title\":\"README names a build command that does not exist\",\"path\":\"README.md\"}");

                    List<Papercut> stored = await WaitForPapercutEventsAsync(testDb.Driver, 1).ConfigureAwait(false);

                    AssertEqual(1, stored.Count, "The marker line should produce exactly one papercut event");

                    Papercut papercut = stored[0];
                    AssertEqual(PapercutCategoryEnum.MissingDoc, papercut.Category, "Stored papercut category");
                    AssertEqual(PapercutSeverityEnum.Medium, papercut.Severity, "Stored papercut severity");
                    AssertEqual("README.md", papercut.Path, "Stored papercut path");

                    // The admiral supplies the context, never the captain.
                    AssertEqual(mission.Id, papercut.MissionId, "Admiral-supplied mission id");
                    AssertEqual(captain.Id, papercut.CaptainId, "Admiral-supplied captain id");
                    AssertEqual(vessel.Id, papercut.VesselId, "Admiral-supplied vessel id");
                    AssertEqual(voyage.Id, papercut.VoyageId, "Admiral-supplied voyage id");
                    AssertEqual("Cursor", papercut.Runtime, "Admiral-supplied runtime");

                    // A papercut is not progress: it must not reach the progress signal stream.
                    List<Signal> signals = await testDb.Driver.Signals.EnumerateRecentAsync(50).ConfigureAwait(false);
                    AssertEqual(0, signals.Count, "A papercut must not be recorded as a progress signal");
                }
            }));

            cases.Add(CaseAsync("handle_agent_output_ignores_papercut_from_judge_mission", "HandleAgentOutput ignores a papercut from a judge mission", TestTags.Negative, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out _);

                    Vessel vessel = new Vessel("PapercutJudgeVessel", "https://github.com/test/papercut-judge");
                    Captain captain = new Captain("papercut-judge-captain", AgentRuntimeEnum.Cursor);
                    Mission mission = new Mission("Judge mission");
                    mission.VesselId = vessel.Id;
                    mission.Persona = "Judge";
                    mission.CaptainId = captain.Id;
                    captain.CurrentMissionId = mission.Id;

                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                    await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);
                    await testDb.Driver.Missions.CreateAsync(mission).ConfigureAwait(false);

                    int processId = 838383;
                    RegisterTrackedProcess(handler, processId, captain.Id, mission.Id);

                    handler.HandleAgentOutput(
                        processId,
                        "[ARMADA:PAPERCUT] {\"category\":\"RepoFriction\",\"severity\":\"Low\",\"title\":\"the code under review is hard to follow\"}");

                    await Task.Delay(750).ConfigureAwait(false);

                    List<Papercut> stored = await CurrentPapercutEventsAsync(testDb.Driver).ConfigureAwait(false);

                    AssertEqual(0, stored.Count, "A judge reports through its verdict, not through papercuts");
                }
            }));

            cases.Add(CaseAsync("handle_agent_output_caps_stored_papercuts_per_mission", "HandleAgentOutput caps stored papercuts per mission", TestTags.Negative, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out _);

                    Vessel vessel = new Vessel("PapercutCapVessel", "https://github.com/test/papercut-cap");
                    Captain captain = new Captain("papercut-cap-captain", AgentRuntimeEnum.Cursor);
                    Mission mission = new Mission("Capped mission");
                    mission.VesselId = vessel.Id;
                    mission.Persona = "Worker";
                    mission.CaptainId = captain.Id;
                    captain.CurrentMissionId = mission.Id;

                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                    await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);
                    await testDb.Driver.Missions.CreateAsync(mission).ConfigureAwait(false);

                    int processId = 848484;
                    RegisterTrackedProcess(handler, processId, captain.Id, mission.Id);

                    for (int i = 0; i < 18; i++)
                    {
                        handler.HandleAgentOutput(
                            processId,
                            "[ARMADA:PAPERCUT] {\"category\":\"Other\",\"severity\":\"Low\",\"title\":\"complaint number " + i + "\"}");
                    }

                    await WaitForPapercutEventsAsync(testDb.Driver, 10).ConfigureAwait(false);
                    await Task.Delay(500).ConfigureAwait(false);

                    List<Papercut> stored = await CurrentPapercutEventsAsync(testDb.Driver).ConfigureAwait(false);

                    AssertEqual(10, stored.Count, "The per-mission cap must bound how many reports one mission can store");
                }
            }));

            cases.Add(CaseAsync("validate_api_endpoint_captain_cloud_provider_requires_opt_in", "ValidateCaptainModelAsync keeps hosted cloud providers disabled until explicitly enabled", TestTags.Negative, async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    foreach (ModelProviderEnum provider in new[] { ModelProviderEnum.OpenAI, ModelProviderEnum.Anthropic, ModelProviderEnum.Gemini })
                    {
                        ModelEndpoint endpoint = new ModelEndpoint
                        {
                            TenantId = "tenant-cloud-" + provider,
                            UserId = "user-cloud-" + provider,
                            Name = "Cloud " + provider,
                            Kind = ModelEndpointKindEnum.Inference,
                            Provider = provider,
                            BaseUrl = "http://127.0.0.1:9",
                            Model = "cloud-model",
                            Enabled = true
                        };
                        await testDb.Driver.ModelEndpoints.CreateAsync(endpoint).ConfigureAwait(false);
                        AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out ArmadaSettings settings);
                        Captain captain = new Captain("Cloud captain " + provider, AgentRuntimeEnum.ApiEndpoint)
                        {
                            TenantId = endpoint.TenantId,
                            UserId = endpoint.UserId,
                            ModelEndpointId = endpoint.Id
                        };

                        string? disabled = await handler.ValidateCaptainModelAsync(captain).ConfigureAwait(false);
                        AssertNotNull(disabled, provider + " must be disabled for API captains by default");
                        AssertContains("apiCaptainCloudProviders", disabled!, "The refusal must name the opt-in setting");
                        AssertContains(provider.ToString(), disabled!, "The refusal must name the provider");

                        settings.ApiCaptainCloudProviders.Add(provider);
                        AssertNull(await handler.ValidateCaptainModelAsync(captain).ConfigureAwait(false), provider + " must be admitted once explicitly enabled");
                    }

                    foreach (ModelProviderEnum local in new[] { ModelProviderEnum.Ollama, ModelProviderEnum.OpenAICompatible })
                    {
                        ModelEndpoint endpoint = new ModelEndpoint
                        {
                            TenantId = "tenant-local-" + local,
                            UserId = "user-local-" + local,
                            Name = "Local " + local,
                            Kind = ModelEndpointKindEnum.Inference,
                            Provider = local,
                            BaseUrl = "http://127.0.0.1:9",
                            Model = "local-model",
                            Enabled = true
                        };
                        await testDb.Driver.ModelEndpoints.CreateAsync(endpoint).ConfigureAwait(false);
                        AgentLifecycleHandler handler = CreateHandler(testDb.Driver, out _);
                        Captain captain = new Captain("Local captain " + local, AgentRuntimeEnum.ApiEndpoint)
                        {
                            TenantId = endpoint.TenantId,
                            UserId = endpoint.UserId,
                            ModelEndpointId = endpoint.Id
                        };
                        AssertNull(await handler.ValidateCaptainModelAsync(captain).ConfigureAwait(false), local + " endpoints need no cloud opt-in");
                    }
                }
            }));

            cases.Add(CaseAsync("unknown_provider_counts_as_hosted", "An unknown provider needs the hosted-cloud opt-in", TestTags.Negative, () =>
            {
                AssertTrue(AgentLifecycleHandler.IsHostedCloudProvider((ModelProviderEnum)999), "a provider this build does not name is hosted");
                AssertTrue(AgentLifecycleHandler.IsHostedCloudProvider(ModelProviderEnum.VoyageAI), "a known cloud provider outside the old allow-list is hosted");
                AssertFalse(AgentLifecycleHandler.IsHostedCloudProvider(ModelProviderEnum.Ollama), "an operator-hosted Ollama endpoint needs no opt-in");
                AssertFalse(AgentLifecycleHandler.IsHostedCloudProvider(ModelProviderEnum.OpenAICompatible), "an operator-hosted compatible endpoint needs no opt-in");
                return Task.CompletedTask;
            }));

            return new TestSuiteDescriptor(
                suiteId: SuiteId,
                displayName: "Agent Lifecycle Handler",
                cases: cases);
        }

        #endregion

        #region Private-Methods

        private static AgentLifecycleHandler CreateHandler(DatabaseDriver database, out ArmadaSettings settings, TimeSpan? modelValidationTimeout = null, AgentRuntimeFactory? runtimeFactoryOverride = null, IAdmiralService? admiralOverride = null)
        {
            LoggingModule logging = CreateLogging();
            settings = CreateSettings();
            AgentRuntimeFactory runtimeFactory = runtimeFactoryOverride ?? new AgentRuntimeFactory(logging);
            IAdmiralService admiral = admiralOverride ?? new StubAdmiralService();
            IMessageTemplateService templateService = new MessageTemplateService(logging);

            return new AgentLifecycleHandler(
                logging,
                database,
                settings,
                runtimeFactory,
                admiral,
                templateService,
                null,
                null,
                (eventType, message, entityType, entityId, captainId, missionId, vesselId, voyageId) => Task.CompletedTask,
                modelValidationTimeout);
        }

        private static async Task LaunchSyntheticRuntimeAsync(AgentLifecycleHandler handler, string captainId, string missionName, string branchName, string worktreePath)
        {
            Captain captain = new Captain(captainId, AgentRuntimeEnum.Cursor) { Model = "synthetic-model" };
            Mission mission = new Mission(missionName) { Persona = "Test Engineer", BranchName = branchName };
            Dock dock = new Dock { BranchName = branchName, WorktreePath = worktreePath };
            await handler.HandleLaunchAgentAsync(captain, mission, dock).ConfigureAwait(false);
        }

        private static async Task<RuntimeProviderError?> WaitForExitEvidenceAsync(
            System.Collections.Concurrent.ConcurrentDictionary<int, System.Collections.Concurrent.ConcurrentQueue<RuntimeProviderError?>> exits,
            int processId)
        {
            MonotonicDeadline deadline = MonotonicDeadline.After(TimeSpan.FromSeconds(5));
            while (!deadline.Passed)
            {
                if (exits.TryGetValue(processId, out System.Collections.Concurrent.ConcurrentQueue<RuntimeProviderError?>? queue) &&
                    queue.TryDequeue(out RuntimeProviderError? providerError))
                    return providerError;
                await Task.Delay(10).ConfigureAwait(false);
            }
            throw new TimeoutException("No typed provider exit was observed for process " + processId + ".");
        }

        private static void BindCursorAccount(ArmadaSettings settings, Captain captain, string keyFile)
        {
            settings.ModelTier.UsageRouting.Accounts.Add(new UsageAccountSettings
            {
                Id = "cursor-test",
                Runtime = AgentRuntimeEnum.Cursor,
                LaunchCredentialFile = keyFile,
                CaptainIds = new List<string> { captain.Id }
            });
        }

        private static LoggingModule CreateLogging()
        {
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            return logging;
        }

        private static ArmadaSettings CreateSettings()
        {
            ArmadaSettings settings = new ArmadaSettings();
            settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_lifecycle_logs_" + Guid.NewGuid().ToString("N"));
            return settings;
        }

        private static async Task<string> WaitForRecordedArgsAsync(string argsFile, string? expectedSubstring = null)
        {
            MonotonicDeadline deadline = MonotonicDeadline.After(TimeSpan.FromSeconds(5));

            while (!deadline.Passed)
            {
                if (File.Exists(argsFile))
                {
                    string contents = await File.ReadAllTextAsync(argsFile).ConfigureAwait(false);
                    if (!String.IsNullOrWhiteSpace(contents) &&
                        (String.IsNullOrEmpty(expectedSubstring) || contents.Contains(expectedSubstring, StringComparison.Ordinal)))
                    {
                        return contents;
                    }
                }

                await Task.Delay(50).ConfigureAwait(false);
            }

            throw new TimeoutException("Timed out waiting for runtime shim args file: " + argsFile);
        }

        private static async Task<string> WaitForFileContainsAsync(string path, string expectedSubstring)
        {
            MonotonicDeadline deadline = MonotonicDeadline.After(TimeSpan.FromSeconds(5));

            while (!deadline.Passed)
            {
                if (File.Exists(path))
                {
                    string contents = await ReadSharedTextAsync(path).ConfigureAwait(false);
                    if (contents.Contains(expectedSubstring, StringComparison.Ordinal))
                    {
                        return contents;
                    }
                }

                await Task.Delay(50).ConfigureAwait(false);
            }

            throw new TimeoutException("Timed out waiting for expected content in file: " + path);
        }

        private static async Task<string> ReadSharedTextAsync(string path)
        {
            using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using StreamReader reader = new StreamReader(stream);
            return await reader.ReadToEndAsync().ConfigureAwait(false);
        }

        private static void RegisterTrackedProcess(AgentLifecycleHandler handler, int processId, string captainId, string missionId)
        {
            handler.RegisterMissionProcess(processId, captainId, missionId, handler.TakeMissionStateOwnership(missionId));
        }

        private static void SeedMissionOutput(AgentLifecycleHandler handler, string missionId, string output)
        {
            FieldInfo outputField = typeof(AgentLifecycleHandler).GetField("_MissionOutput", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Could not find _MissionOutput field");

            System.Collections.Concurrent.ConcurrentDictionary<string, System.Text.StringBuilder> outputMap =
                (System.Collections.Concurrent.ConcurrentDictionary<string, System.Text.StringBuilder>)(outputField.GetValue(handler)
                ?? throw new InvalidOperationException("Mission output map was null"));

            outputMap[missionId] = new System.Text.StringBuilder(output);
        }

        private static void RegisterFinalMessageArtifact(AgentLifecycleHandler handler, string missionId, string artifactPath)
        {
            FieldInfo artifactField = typeof(AgentLifecycleHandler).GetField("_MissionFinalMessageFiles", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Could not find _MissionFinalMessageFiles field");

            System.Collections.Concurrent.ConcurrentDictionary<string, string> artifactMap =
                (System.Collections.Concurrent.ConcurrentDictionary<string, string>)(artifactField.GetValue(handler)
                ?? throw new InvalidOperationException("Mission final message map was null"));

            artifactMap[missionId] = artifactPath;
        }

        private static void StartTrackedProcessHeartbeat(AgentLifecycleHandler handler, int processId, string captainId, string missionId)
        {
            MethodInfo method = typeof(AgentLifecycleHandler).GetMethod("StartProcessLivenessHeartbeat", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Could not find StartProcessLivenessHeartbeat method");
            method.Invoke(handler, new object[] { processId, captainId, missionId });
        }

        private static Process StartSilentProcess()
        {
            ProcessStartInfo startInfo;
            if (OperatingSystem.IsWindows())
            {
                startInfo = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c ping 127.0.0.1 -n 10 >nul",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
            }
            else
            {
                startInfo = new ProcessStartInfo
                {
                    FileName = "/bin/sh",
                    Arguments = "-c \"sleep 10\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
            }

            return Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start silent heartbeat test process");
        }

        /// <summary>
        /// Enumerate the papercuts currently stored as events, reading each candidate back through
        /// <see cref="PapercutService.TryFromEvent"/> so only genuine papercut events are counted.
        /// </summary>
        /// <param name="database">Database driver to read events from.</param>
        /// <returns>The papercuts read back from stored events.</returns>
        private static async Task<List<Papercut>> CurrentPapercutEventsAsync(DatabaseDriver database)
        {
            List<ArmadaEvent> events = await database.Events
                .EnumerateByTypeAsync(PapercutParser.EventType, 50)
                .ConfigureAwait(false);

            List<Papercut> papercuts = new List<Papercut>();
            foreach (ArmadaEvent evt in events)
            {
                Papercut? papercut = PapercutService.TryFromEvent(evt);
                if (papercut != null) papercuts.Add(papercut);
            }

            return papercuts;
        }

        /// <summary>
        /// Poll until at least the expected number of papercut events are stored, then return them.
        /// The handler writes papercuts on a background task, so a read taken immediately after the
        /// output line races the write.
        /// </summary>
        /// <param name="database">Database driver to read events from.</param>
        /// <param name="expected">Minimum number of papercuts to wait for.</param>
        /// <returns>The papercuts read back from stored events.</returns>
        private static async Task<List<Papercut>> WaitForPapercutEventsAsync(DatabaseDriver database, int expected)
        {
            MonotonicDeadline deadline = MonotonicDeadline.After(TimeSpan.FromSeconds(10));
            List<Papercut> stored = new List<Papercut>();

            while (!deadline.Passed)
            {
                stored = await CurrentPapercutEventsAsync(database).ConfigureAwait(false);
                if (stored.Count >= expected) return stored;
                await Task.Delay(100).ConfigureAwait(false);
            }

            return stored;
        }

        private static async Task WaitForConditionAsync(Func<Task<bool>> predicate, TimeSpan? timeout = null)
        {
            MonotonicDeadline deadline = MonotonicDeadline.After(timeout ?? TimeSpan.FromSeconds(3));

            while (!deadline.Passed)
            {
                if (await predicate().ConfigureAwait(false))
                    return;

                await Task.Delay(50).ConfigureAwait(false);
            }

            throw new TimeoutException("Timed out waiting for asynchronous condition");
        }

        private static TestCaseDescriptor CaseAsync(string caseId, string displayName, string tag, Func<Task> body)
        {
            return new TestCaseDescriptor(
                suiteId: SuiteId,
                caseId: caseId,
                displayName: displayName,
                executeAsync: (CancellationToken ct) => body(),
                tags: new List<string> { tag });
        }

        #endregion

        #region Private-Types

        /// <summary>
        /// Admiral service stub whose process-exit handler is a no-op and whose other operations throw.
        /// </summary>
        /// <summary>
        /// Factory that builds a real API runtime for the admitted endpoint with a scripted provider client
        /// reporting usage, so the lifecycle accounting path runs without a provider.
        /// </summary>
        private sealed class UsageScriptRuntimeFactory : AgentRuntimeFactory
        {
            public int EndpointCreations { get; private set; }

            /// <summary>Every scripted client handed to a created runtime, so a case can read what the model was offered.</summary>
            public List<UsageScriptClient> Clients { get; } = new List<UsageScriptClient>();

            public UsageScriptRuntimeFactory(LoggingModule logging) : base(logging)
            {
            }

            public override Armada.Runtimes.Interfaces.IAgentRuntime Create(ModelEndpoint endpoint)
            {
                EndpointCreations++;
                return new ApiAgentRuntime(endpoint, CreateLogging(), 2, (ep, log) =>
                {
                    UsageScriptClient client = new UsageScriptClient(log);
                    lock (Clients) Clients.Add(client);
                    return client;
                });
            }
        }

        /// <summary>
        /// Factory that builds a real API runtime whose scripted model explicitly reads all of <c>large.txt</c> eight times and then
        /// finishes, so the conversation crosses the compaction threshold inside the production loop.
        /// </summary>
        private sealed class CompactionScriptRuntimeFactory : AgentRuntimeFactory
        {
            internal TaskCompletionSource<bool> AllowCompletion { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public CompactionScriptRuntimeFactory(LoggingModule logging) : base(logging)
            {
            }

            public override Armada.Runtimes.Interfaces.IAgentRuntime Create(ModelEndpoint endpoint)
            {
                return new ApiAgentRuntime(endpoint, CreateLogging(), 12, (ep, log) => new CompactionScriptClient(log, AllowCompletion.Task));
            }
        }

        private sealed class CompactionScriptClient : PolyPrompt.Clients.CompletionClientBase
        {
            private int _Calls = 0;

            private readonly Task _AllowCompletion;

            public CompactionScriptClient(LoggingModule logging, Task allowCompletion) : base("http://127.0.0.1:9", null, logging)
            {
                _AllowCompletion = allowCompletion;
            }

            public override async Task<PolyPrompt.Models.ToolChatStreamingResponse> ToolChatStreamingAsync(PolyPrompt.Models.ToolChatRequest request, CancellationToken token = default)
            {
                int call = Interlocked.Increment(ref _Calls);
                List<PolyPrompt.Models.ToolCall> toolCalls = new List<PolyPrompt.Models.ToolCall>();
                if (call <= 8)
                {
                    toolCalls.Add(new PolyPrompt.Models.ToolCall
                    {
                        Id = "read_" + call,
                        Name = "read_file",
                        ArgumentsJson = "{\"file_path\":\"large.txt\",\"limit\":-1,\"probe\":" + call + "}"
                    });
                }

                if (call > 8) await _AllowCompletion.WaitAsync(TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
                return new PolyPrompt.Models.ToolChatStreamingResponse
                {
                    Success = true,
                    Text = call <= 8 ? "Reading the file again." : "Done.",
                    ToolCalls = toolCalls,
                    Usage = new PolyPrompt.Models.ChatStreamingUsage { PromptTokens = 12, CompletionTokens = 7, TotalTokens = 19 }
                };
            }

            public override Task<PolyPrompt.Models.ToolChatResponse> ToolChatAsync(PolyPrompt.Models.ToolChatRequest request, CancellationToken token = default) => throw new NotSupportedException();
            public override Task<PolyPrompt.Models.ChatResponse> ChatAsync(string prompt, PolyPrompt.Models.ChatCompletionOptions? options = null, CancellationToken token = default) => throw new NotSupportedException();
            public override Task<PolyPrompt.Models.ChatStreamingResponse> ChatStreamingAsync(string prompt, PolyPrompt.Models.ChatCompletionOptions? options = null, CancellationToken token = default) => throw new NotSupportedException();
            public override Task<PolyPrompt.Models.EmbeddingResponse> EmbedAsync(string input, PolyPrompt.Models.EmbeddingOptions? options = null, CancellationToken token = default) => throw new NotSupportedException();
            public override Task<PolyPrompt.Models.EmbeddingResponse> EmbedAsync(List<string> inputs, PolyPrompt.Models.EmbeddingOptions? options = null, CancellationToken token = default) => throw new NotSupportedException();
            public override Task<PolyPrompt.Models.GenerationResponse> GenerateAsync(string prompt, PolyPrompt.Models.GenerationOptions? options = null, CancellationToken token = default) => throw new NotSupportedException();
            public override Task<PolyPrompt.Models.GenerationStreamingResponse> GenerateStreamingAsync(string prompt, PolyPrompt.Models.GenerationOptions? options = null, CancellationToken token = default) => throw new NotSupportedException();
            public override IAsyncEnumerable<PolyPrompt.Models.ModelInformation> ListModelsAsync(CancellationToken token = default) => throw new NotSupportedException();
            public override Task<PolyPrompt.Models.ModelInformation?> GetModelInformationAsync(string model, CancellationToken token = default) => throw new NotSupportedException();
        }

        internal sealed class UsageScriptClient : PolyPrompt.Clients.CompletionClientBase
        {
            public UsageScriptClient(LoggingModule logging) : base("http://127.0.0.1:9", null, logging) { }

            /// <summary>Tool names offered to the model on the first inference call.</summary>
            public List<string> OfferedTools { get; } = new List<string>();

            public override Task<PolyPrompt.Models.ToolChatStreamingResponse> ToolChatStreamingAsync(PolyPrompt.Models.ToolChatRequest request, CancellationToken token = default)
            {
                lock (OfferedTools)
                {
                    if (OfferedTools.Count == 0 && request.Tools != null)
                    {
                        foreach (PolyPrompt.Models.ToolDefinition tool in request.Tools) OfferedTools.Add(tool.Name);
                    }
                }

                return Task.FromResult(new PolyPrompt.Models.ToolChatStreamingResponse
                {
                    Success = true,
                    Text = "Nothing to change.",
                    ToolCalls = new List<PolyPrompt.Models.ToolCall>(),
                    Usage = new PolyPrompt.Models.ChatStreamingUsage { PromptTokens = 12, CompletionTokens = 7, TotalTokens = 19 }
                });
            }

            public override Task<PolyPrompt.Models.ToolChatResponse> ToolChatAsync(PolyPrompt.Models.ToolChatRequest request, CancellationToken token = default) => throw new NotSupportedException();
            public override Task<PolyPrompt.Models.ChatResponse> ChatAsync(string prompt, PolyPrompt.Models.ChatCompletionOptions? options = null, CancellationToken token = default) => throw new NotSupportedException();
            public override Task<PolyPrompt.Models.ChatStreamingResponse> ChatStreamingAsync(string prompt, PolyPrompt.Models.ChatCompletionOptions? options = null, CancellationToken token = default) => throw new NotSupportedException();
            public override Task<PolyPrompt.Models.EmbeddingResponse> EmbedAsync(string input, PolyPrompt.Models.EmbeddingOptions? options = null, CancellationToken token = default) => throw new NotSupportedException();
            public override Task<PolyPrompt.Models.EmbeddingResponse> EmbedAsync(List<string> inputs, PolyPrompt.Models.EmbeddingOptions? options = null, CancellationToken token = default) => throw new NotSupportedException();
            public override Task<PolyPrompt.Models.GenerationResponse> GenerateAsync(string prompt, PolyPrompt.Models.GenerationOptions? options = null, CancellationToken token = default) => throw new NotSupportedException();
            public override Task<PolyPrompt.Models.GenerationStreamingResponse> GenerateStreamingAsync(string prompt, PolyPrompt.Models.GenerationOptions? options = null, CancellationToken token = default) => throw new NotSupportedException();
            public override IAsyncEnumerable<PolyPrompt.Models.ModelInformation> ListModelsAsync(CancellationToken token = default) => throw new NotSupportedException();
            public override Task<PolyPrompt.Models.ModelInformation?> GetModelInformationAsync(string model, CancellationToken token = default) => throw new NotSupportedException();
        }

        private sealed class StubAdmiralService : IAdmiralService
        {
            public Func<Captain, Mission, Dock, Task<int>>? OnLaunchAgent { get; set; }
            public Func<Captain, Task>? OnStopAgent { get; set; }
            public Func<Mission, Dock, Task>? OnCaptureDiff { get; set; }
            public Func<Mission, Dock, Task>? OnMissionComplete { get; set; }
            public Func<Voyage, Task>? OnVoyageComplete { get; set; }
            public Func<Mission, Task<bool>>? OnReconcilePullRequest { get; set; }
            public Func<int, bool>? OnIsProcessExitHandled { get; set; }
            public Func<int, int?, string, string, RuntimeProviderError?, CancellationToken, Task>? OnHandleProcessExitWithError { get; set; }

            public Task<Voyage> DispatchVoyageAsync(string title, string description, string vesselId, List<MissionDescription> missionDescriptions, CancellationToken token = default)
            {
                throw new NotImplementedException();
            }

            public Task<Voyage> DispatchVoyageAsync(string title, string description, string vesselId, List<MissionDescription> missionDescriptions, List<SelectedPlaybook>? selectedPlaybooks, CancellationToken token = default)
            {
                throw new NotImplementedException();
            }

            public Task<Voyage> DispatchVoyageAsync(string title, string description, string vesselId, List<MissionDescription> missionDescriptions, string? pipelineId, CancellationToken token = default)
            {
                throw new NotImplementedException();
            }

            public Task<Voyage> DispatchVoyageAsync(string title, string description, string vesselId, List<MissionDescription> missionDescriptions, string? pipelineId, List<SelectedPlaybook>? selectedPlaybooks, CancellationToken token = default)
            {
                throw new NotImplementedException();
            }

            public Task<Mission> DispatchMissionAsync(Mission mission, CancellationToken token = default)
            {
                throw new NotImplementedException();
            }

            public Task<ArmadaStatus> GetStatusAsync(CancellationToken token = default)
            {
                throw new NotImplementedException();
            }

            public Task RecallCaptainAsync(string captainId, CancellationToken token = default)
            {
                throw new NotImplementedException();
            }

            public Task RecallAllAsync(CancellationToken token = default)
            {
                throw new NotImplementedException();
            }

            public Task StopAllAgentProcessesAsync(CancellationToken token = default)
            {
                return Task.CompletedTask;
            }

            public Task HealthCheckAsync(CancellationToken token = default)
            {
                throw new NotImplementedException();
            }

            public Task CleanupStaleCaptainsAsync(CancellationToken token = default)
            {
                throw new NotImplementedException();
            }

            public Task HandleProcessExitAsync(int processId, int? exitCode, string captainId, string missionId, CancellationToken token = default)
            {
                return Task.CompletedTask;
            }

            public Task HandleProcessExitAsync(int processId, int? exitCode, string captainId, string missionId, RuntimeProviderError? providerError, CancellationToken token)
            {
                if (OnHandleProcessExitWithError != null)
                    return OnHandleProcessExitWithError(processId, exitCode, captainId, missionId, providerError, token);
                return HandleProcessExitAsync(processId, exitCode, captainId, missionId, token);
            }

            // ----- Fork-only IAdmiralService surface (inert test defaults) -----
            public Func<Task<int>>? OnReconcileMergeEntries { get; set; }
            public Task<Pipeline?> ResolvePipelineAsync(string? pipelineIdOrName, Vessel vessel, CancellationToken token = default) => Task.FromResult<Pipeline?>(null);
        }

        private sealed class ScriptedLifecycleRuntimeFactory : AgentRuntimeFactory
        {
            private readonly Queue<Armada.Runtimes.Interfaces.IAgentRuntime> _Runtimes;

            public ScriptedLifecycleRuntimeFactory(LoggingModule logging, IEnumerable<Armada.Runtimes.Interfaces.IAgentRuntime> runtimes) : base(logging)
            {
                _Runtimes = new Queue<Armada.Runtimes.Interfaces.IAgentRuntime>(runtimes);
            }

            public override Armada.Runtimes.Interfaces.IAgentRuntime Create(AgentRuntimeEnum runtimeType)
            {
                return _Runtimes.Dequeue();
            }
        }

        private class ScriptedLifecycleRuntime : Armada.Runtimes.Interfaces.IAgentRuntime
        {
            private readonly int _ProcessId;

            public ScriptedLifecycleRuntime(int processId)
            {
                _ProcessId = processId;
            }

            protected int ProcessId => _ProcessId;

            public string Name => "ScriptedLifecycle";
            public bool SupportsResume => false;
            public bool SupportsPlanningSessions => false;
            public event Action<int, string>? OnOutputReceived { add { } remove { } }
            public event Action<int, string>? OnStdoutReceived { add { } remove { } }
            public event Action<int, RuntimeTokenUsage>? OnTokenUsageReceived { add { } remove { } }
            public event Action<int, RuntimeTokenUsage>? OnProviderProgressReceived { add { } remove { } }
            public event Action<int>? OnProcessStarted;
            public event Action<int, int?>? OnProcessExited;

            public virtual Task<int> StartAsync(
                string workingDirectory,
                string prompt,
                Dictionary<string, string>? environment = null,
                string? logFilePath = null,
                string? finalMessageFilePath = null,
                string? model = null,
                Captain? captain = null,
                bool showThinking = false,
                CancellationToken token = default,
                CaptainLaunchIsolationPlan? isolationPlan = null)
            {
                BeforeProcessStarted();
                OnProcessStarted?.Invoke(_ProcessId);
                return Task.FromResult(_ProcessId);
            }

            protected virtual void BeforeProcessStarted() { }

            public void RaiseExit()
            {
                OnProcessExited?.Invoke(_ProcessId, 1);
            }

            public Task<AgentStopResult> StopAsync(int processId, CancellationToken token = default) => Task.FromResult(AgentStopResult.Stopped());
            public Task<bool> IsRunningAsync(int processId, CancellationToken token = default) => Task.FromResult(true);
        }

        private sealed class ScriptedProviderErrorRuntime : ScriptedLifecycleRuntime, Armada.Runtimes.Interfaces.IRuntimeProviderErrorSource
        {
            private readonly RuntimeProviderError _StartupError;

            public ScriptedProviderErrorRuntime(int processId, RuntimeProviderError startupError) : base(processId)
            {
                _StartupError = startupError;
            }

            public event Action<int, RuntimeProviderError>? OnProviderErrorReceived;

            protected override void BeforeProcessStarted()
            {
                PublishProviderError(_StartupError);
            }

            public void PublishProviderError(RuntimeProviderError error)
            {
                OnProviderErrorReceived?.Invoke(ProcessId, error);
            }
        }

        private sealed class ScriptedOrdinaryLifecycleRuntime : ScriptedLifecycleRuntime
        {
            public ScriptedOrdinaryLifecycleRuntime(int processId) : base(processId) { }
        }

        /// <summary>
        /// Installs a temporary cursor-agent shim that records its arguments and simulates
        /// success, invalid-model, and hang behaviors, restoring PATH and any pre-existing
        /// Windows shim on dispose.
        /// </summary>
        private sealed class CursorShimScope : IDisposable
        {
            public string ArgsFile { get; }

            private readonly string _tempDirectory;
            private readonly string _originalPath;
            private readonly string? _windowsShimPath;
            private readonly string? _windowsShimBackupPath;

            private CursorShimScope(string tempDirectory, string argsFile, string originalPath, string? windowsShimPath, string? windowsShimBackupPath)
            {
                _tempDirectory = tempDirectory;
                ArgsFile = argsFile;
                _originalPath = originalPath;
                _windowsShimPath = windowsShimPath;
                _windowsShimBackupPath = windowsShimBackupPath;
            }

            public static CursorShimScope Create()
            {
                string tempDirectory = Path.Combine(Path.GetTempPath(), "armada_cursor_shim_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDirectory);

                string argsFile = Path.Combine(tempDirectory, "cursor-args.txt");
                string originalPath = Environment.GetEnvironmentVariable("PATH") ?? String.Empty;
                string? windowsShimPath = null;
                string? windowsShimBackupPath = null;

                Environment.SetEnvironmentVariable("ARMADA_TEST_CURSOR_ARGS_FILE", argsFile);

                if (OperatingSystem.IsWindows())
                {
                    string npmDirectory = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "npm");
                    Directory.CreateDirectory(npmDirectory);

                    windowsShimPath = Path.Combine(npmDirectory, "cursor-agent.cmd");
                    if (File.Exists(windowsShimPath))
                    {
                        windowsShimBackupPath = Path.Combine(tempDirectory, "cursor-agent.original.cmd");
                        File.Copy(windowsShimPath, windowsShimBackupPath, true);
                    }

                    File.WriteAllText(windowsShimPath, BuildWindowsShim());
                }
                else
                {
                    string shimPath = Path.Combine(tempDirectory, "cursor-agent");
                    File.WriteAllText(shimPath, BuildUnixShim());
                    File.SetUnixFileMode(
                        shimPath,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                        UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                    Environment.SetEnvironmentVariable("PATH", tempDirectory + Path.PathSeparator + originalPath);
                }

                return new CursorShimScope(tempDirectory, argsFile, originalPath, windowsShimPath, windowsShimBackupPath);
            }

            /// <summary>
            /// Write an account key file and make the shim accept <c>account-model</c> only when the launch
            /// presents that key as CURSOR_API_KEY; without it the shim answers as Cursor does to a missing login.
            /// </summary>
            public string WriteAccountKeyFile()
            {
                string key = "test" + "-cursor-account-" + Guid.NewGuid().ToString("N");
                string keyFile = Path.Combine(_tempDirectory, AccountLoginPaths.CursorKeyFileName);
                File.WriteAllText(keyFile, key + "\n");
                Environment.SetEnvironmentVariable("ARMADA_TEST_CURSOR_ACCOUNT_KEY", key);
                return keyFile;
            }

            public void Dispose()
            {
                Environment.SetEnvironmentVariable("ARMADA_TEST_CURSOR_ARGS_FILE", null);
                Environment.SetEnvironmentVariable("ARMADA_TEST_CURSOR_ACCOUNT_KEY", null);
                Environment.SetEnvironmentVariable("PATH", _originalPath);

                if (OperatingSystem.IsWindows() && !String.IsNullOrEmpty(_windowsShimPath))
                {
                    try
                    {
                        if (!String.IsNullOrEmpty(_windowsShimBackupPath) && File.Exists(_windowsShimBackupPath))
                        {
                            File.Copy(_windowsShimBackupPath, _windowsShimPath, true);
                        }
                        else if (File.Exists(_windowsShimPath))
                        {
                            File.Delete(_windowsShimPath);
                        }
                    }
                    catch { }
                }

                try { Directory.Delete(_tempDirectory, true); } catch { }
            }

            private static string BuildWindowsShim()
            {
                return "@echo off\r\n" +
                    "setlocal EnableExtensions EnableDelayedExpansion\r\n" +
                    "set \"ARGS_FILE=%ARMADA_TEST_CURSOR_ARGS_FILE%\"\r\n" +
                    "set \"ALL_ARGS=%*\"\r\n" +
                    ">> \"%ARGS_FILE%\" echo(!ALL_ARGS!\r\n" +
                    "set \"MODEL=\"\r\n" +
                    ":loop\r\n" +
                    "if \"%~1\"==\"\" goto done\r\n" +
                    ">> \"%ARGS_FILE%\" echo %~1\r\n" +
                    "if /I \"%~1\"==\"--model\" set \"MODEL=%~2\"\r\n" +
                    "shift\r\n" +
                    "goto loop\r\n" +
                    ":done\r\n" +
                    "if /I \"%MODEL%\"==\"bad-model\" (\r\n" +
                    "  >&2 echo unknown model '%MODEL%'\r\n" +
                    "  exit /b 3\r\n" +
                    ")\r\n" +
                    "if /I \"%MODEL%\"==\"account-model\" if not \"%CURSOR_API_KEY%\"==\"%ARMADA_TEST_CURSOR_ACCOUNT_KEY%\" (\r\n" +
                    "  >&2 echo Error: Authentication required. Please run 'cursor-agent login' first.\r\n" +
                    "  exit /b 1\r\n" +
                    ")\r\n" +
                    "if /I \"%MODEL%\"==\"hang-model\" (\r\n" +
                    "  ping 127.0.0.1 -n 10 >nul\r\n" +
                    "  exit /b 0\r\n" +
                    ")\r\n" +
                    "echo ok\r\n" +
                    "exit /b 0\r\n";
            }

            private static string BuildUnixShim()
            {
                return "#!/usr/bin/env sh\n" +
                    "args_file=\"$ARMADA_TEST_CURSOR_ARGS_FILE\"\n" +
                    "printf '%s\\n' \"$*\" >> \"$args_file\"\n" +
                    "prev=\"\"\n" +
                    "model=\"\"\n" +
                    "for arg in \"$@\"; do\n" +
                    "  printf '%s\\n' \"$arg\" >> \"$args_file\"\n" +
                    "  if [ \"$prev\" = \"--model\" ]; then\n" +
                    "    model=\"$arg\"\n" +
                    "  fi\n" +
                    "  prev=\"$arg\"\n" +
                    "done\n" +
                    "if [ \"$model\" = \"bad-model\" ]; then\n" +
                    "  printf '%s\\n' \"unknown model '$model'\" >&2\n" +
                    "  exit 3\n" +
                    "fi\n" +
                    "if [ \"$model\" = \"account-model\" ] && { [ -z \"$CURSOR_API_KEY\" ] || [ \"$CURSOR_API_KEY\" != \"$ARMADA_TEST_CURSOR_ACCOUNT_KEY\" ]; }; then\n" +
                    "  printf '%s\\n' \"Error: Authentication required. Please run 'cursor-agent login' first.\" >&2\n" +
                    "  exit 1\n" +
                    "fi\n" +
                    "if [ \"$model\" = \"hang-model\" ]; then\n" +
                    "  sleep 10\n" +
                    "  exit 0\n" +
                    "fi\n" +
                    "printf '%s\\n' ok\n" +
                    "exit 0\n";
            }
        }

        #endregion
    }
}
