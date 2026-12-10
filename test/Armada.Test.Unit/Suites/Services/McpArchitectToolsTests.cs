namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core;
    using Armada.Core.Database;
    using Armada.Core.Database.Interfaces;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Server.Mcp.Tools;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using TestResourcePressure = global::Test.Shared.Infrastructure.TestResourcePressure;

    /// <summary>
    /// Tests for McpArchitectTools: armada_decompose_plan and armada_parse_architect_output.
    /// </summary>
    public class McpArchitectToolsTests : TestSuite
    {
        /// <summary>Suite name.</summary>
        public override string Name => "MCP Architect Tools";

        /// <summary>Run all MCP architect tool tests.</summary>
        protected override async Task RunTestsAsync()
        {
            await RunTest("DecomposePlan_ValidArgs_DispatchesArchitectVoyage", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("arch-1", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    string specFile = Path.GetTempFileName();
                    string claudeFile = Path.GetTempFileName();
                    try
                    {
                        File.WriteAllText(specFile, "# Test Spec");
                        File.WriteAllText(claudeFile, "# Project CLAUDE.md");

                        string? origEnv = Environment.GetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD");
                        Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", claudeFile);
                        try
                        {
                            RecordingAdmiralService admiralDouble = new RecordingAdmiralService(testDb.Driver);
                            Func<JsonElement?, Task<object>>? decomposeHandler = null;
                            McpArchitectTools.Register(
                                (name, _, _, handler) => { if (name == "armada_decompose_plan") decomposeHandler = handler; },
                                testDb.Driver,
                                new ArchitectOutputParser(),
                                admiralDouble);
                            AssertNotNull(decomposeHandler);

                            JsonElement args = JsonSerializer.SerializeToElement(new { specPath = specFile, vesselId = vessel.Id });
                            object result = await decomposeHandler!(args).ConfigureAwait(false);
                            string resultJson = JsonSerializer.Serialize(result);

                            AssertFalse(resultJson.Contains("\"Error\""), "Should not return error: " + resultJson);
                            AssertContains("voyageId", resultJson);
                            AssertContains("architectMissionId", resultJson);

                            AssertTrue(admiralDouble.Dispatched.Count == 1, "Should have dispatched one mission description");
                            MissionDescription dispatched = admiralDouble.Dispatched[0];
                            AssertEqual("high", dispatched.PreferredModel);
                            AssertNotNull(dispatched.PrestagedFiles);

                            bool hasSpec = false;
                            bool hasClaude = false;
                            foreach (PrestagedFile pf in dispatched.PrestagedFiles!)
                            {
                                if (pf.DestPath == "_briefing/spec.md") hasSpec = true;
                                if (pf.DestPath == "_briefing/PROJECT-CLAUDE.md") hasClaude = true;
                            }
                            AssertTrue(hasSpec, "PrestagedFiles should contain _briefing/spec.md");
                            AssertTrue(hasClaude, "PrestagedFiles should contain _briefing/PROJECT-CLAUDE.md");

                            JsonDocument resultDoc = JsonDocument.Parse(resultJson);
                            string voyageId = resultDoc.RootElement.GetProperty("voyageId").GetString()!;
                            List<Mission> voyageMissions = await testDb.Driver.Missions.EnumerateByVoyageAsync(voyageId).ConfigureAwait(false);
                            AssertTrue(voyageMissions.Count > 0, "Mission should exist in DB");
                            AssertEqual("Architect", voyageMissions[0].Persona);
                        }
                        finally
                        {
                            if (origEnv == null)
                                Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", null);
                            else
                                Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", origEnv);
                        }
                    }
                    finally
                    {
                        if (File.Exists(specFile)) File.Delete(specFile);
                        if (File.Exists(claudeFile)) File.Delete(claudeFile);
                    }
                }
            });

            await RunTest("DecomposePlan_MissingSpecFile_ReturnsError", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    RecordingAdmiralService admiralDouble = new RecordingAdmiralService(testDb.Driver);
                    Func<JsonElement?, Task<object>>? decomposeHandler = null;
                    McpArchitectTools.Register(
                        (name, _, _, handler) => { if (name == "armada_decompose_plan") decomposeHandler = handler; },
                        testDb.Driver,
                        new ArchitectOutputParser(),
                        admiralDouble);
                    AssertNotNull(decomposeHandler);

                    JsonElement args = JsonSerializer.SerializeToElement(new { specPath = "/nonexistent/path/spec.md", vesselId = "vsl_test" });
                    object result = await decomposeHandler!(args).ConfigureAwait(false);
                    string resultJson = JsonSerializer.Serialize(result);
                    AssertContains("does not exist", resultJson);
                }
            });

            await RunTest("DecomposePlan_CodeContextAuto_AttachesContextPack", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("arch-context", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    string specFile = Path.GetTempFileName();
                    string claudeFile = Path.GetTempFileName();
                    try
                    {
                        File.WriteAllText(specFile, "# Context Spec\n\nDispatch should inspect MCP voyage tools.");
                        File.WriteAllText(claudeFile, "# Project CLAUDE.md");

                        string? origEnv = Environment.GetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD");
                        Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", claudeFile);
                        try
                        {
                            RecordingAdmiralService admiralDouble = new RecordingAdmiralService(testDb.Driver);
                            RecordingCodeIndexService codeIndex = new RecordingCodeIndexService();
                            codeIndex.ContextPackResponse.PrestagedFiles.Add(new PrestagedFile(
                                Path.Combine(Path.GetTempPath(), "architect-context-pack.md"),
                                "_briefing/context-pack.md"));

                            Func<JsonElement?, Task<object>>? decomposeHandler = null;
                            McpArchitectTools.Register(
                                (name, _, _, handler) => { if (name == "armada_decompose_plan") decomposeHandler = handler; },
                                testDb.Driver,
                                new ArchitectOutputParser(),
                                admiralDouble,
                                codeIndex);
                            AssertNotNull(decomposeHandler);

                            JsonElement args = JsonSerializer.SerializeToElement(new { specPath = specFile, vesselId = vessel.Id });
                            object result = await decomposeHandler!(args).ConfigureAwait(false);
                            string resultJson = JsonSerializer.Serialize(result);

                            AssertFalse(resultJson.Contains("\"Error\""), "Should not return error: " + resultJson);
                            AssertEqual(1, codeIndex.ContextPackRequests.Count, "Auto mode should build one architect context pack");
                            AssertContains(Path.GetFileName(specFile), codeIndex.ContextPackRequests[0].Goal);
                            AssertContains("Dispatch should inspect MCP voyage tools.", codeIndex.ContextPackRequests[0].Goal);

                            MissionDescription dispatched = admiralDouble.Dispatched[0];
                            AssertNotNull(dispatched.PrestagedFiles);

                            bool hasSpec = false;
                            bool hasClaude = false;
                            bool hasContext = false;
                            foreach (PrestagedFile pf in dispatched.PrestagedFiles!)
                            {
                                if (pf.DestPath == "_briefing/spec.md") hasSpec = true;
                                if (pf.DestPath == "_briefing/PROJECT-CLAUDE.md") hasClaude = true;
                                if (pf.DestPath == "_briefing/context-pack.md") hasContext = true;
                            }
                            AssertTrue(hasSpec, "Spec prestaging should be preserved");
                            AssertTrue(hasClaude, "Project CLAUDE prestaging should be preserved");
                            AssertTrue(hasContext, "Context pack prestaging should be added");
                        }
                        finally
                        {
                            if (origEnv == null)
                                Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", null);
                            else
                                Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", origEnv);
                        }
                    }
                    finally
                    {
                        if (File.Exists(specFile)) File.Delete(specFile);
                        if (File.Exists(claudeFile)) File.Delete(claudeFile);
                    }
                }
            });

            await RunTest("DecomposePlan_CodeContextOff_SkipsStatusAndContextPack", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("arch-context-off", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    string specFile = Path.GetTempFileName();
                    string claudeFile = Path.GetTempFileName();
                    try
                    {
                        File.WriteAllText(specFile, "# Off Context Spec");
                        File.WriteAllText(claudeFile, "# Project CLAUDE.md");

                        string? origEnv = Environment.GetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD");
                        Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", claudeFile);
                        try
                        {
                            RecordingAdmiralService admiralDouble = new RecordingAdmiralService(testDb.Driver);
                            RecordingCodeIndexService codeIndex = new RecordingCodeIndexService();
                            Func<JsonElement?, Task<object>>? decomposeHandler = null;
                            McpArchitectTools.Register(
                                (name, _, _, handler) => { if (name == "armada_decompose_plan") decomposeHandler = handler; },
                                testDb.Driver,
                                new ArchitectOutputParser(),
                                admiralDouble,
                                codeIndex);

                            JsonElement args = JsonSerializer.SerializeToElement(new
                            {
                                specPath = specFile,
                                vesselId = vessel.Id,
                                codeContextMode = "off"
                            });
                            object result = await decomposeHandler!(args).ConfigureAwait(false);
                            string resultJson = JsonSerializer.Serialize(result);

                            AssertFalse(resultJson.Contains("\"Error\""), "Off mode should dispatch: " + resultJson);
                            AssertEqual(0, codeIndex.StatusRequestCount, "Off mode must not probe code-index status");
                            AssertEqual(0, codeIndex.ContextPackRequests.Count, "Off mode must not build a context pack");
                            AssertEqual(1, admiralDouble.Dispatched.Count, "Off mode should still create the architect mission");
                        }
                        finally
                        {
                            Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", origEnv);
                        }
                    }
                    finally
                    {
                        if (File.Exists(specFile)) File.Delete(specFile);
                        if (File.Exists(claudeFile)) File.Delete(claudeFile);
                    }
                }
            });

            await RunTest("DecomposePlan_CodeContextForce_ReturnsErrorWhenGenerationFails", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("arch-context-force", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    string specFile = Path.GetTempFileName();
                    string claudeFile = Path.GetTempFileName();
                    try
                    {
                        File.WriteAllText(specFile, "# Force Context Spec\n\nArchitect dispatch requires context.");
                        File.WriteAllText(claudeFile, "# Project CLAUDE.md");
                        string? origEnv = Environment.GetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD");
                        Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", claudeFile);

                        try
                        {
                            RecordingAdmiralService admiralDouble = new RecordingAdmiralService(testDb.Driver);
                            RecordingCodeIndexService codeIndex = new RecordingCodeIndexService();
                            codeIndex.BuildException = new InvalidOperationException("architect index failed");

                            Func<JsonElement?, Task<object>>? decomposeHandler = null;
                            McpArchitectTools.Register(
                                (name, _, _, handler) => { if (name == "armada_decompose_plan") decomposeHandler = handler; },
                                testDb.Driver,
                                new ArchitectOutputParser(),
                                admiralDouble,
                                codeIndex);
                            AssertNotNull(decomposeHandler);

                            JsonElement args = JsonSerializer.SerializeToElement(new
                            {
                                specPath = specFile,
                                vesselId = vessel.Id,
                                codeContextMode = "force"
                            });

                            object result = await decomposeHandler!(args).ConfigureAwait(false);
                            string resultJson = JsonSerializer.Serialize(result);

                            AssertContains("\"Error\"", resultJson);
                            AssertContains("code context generation failed for architect mission", resultJson);
                            AssertContains("architect index failed", resultJson);
                            AssertEqual(1, codeIndex.ContextPackRequests.Count, "Force mode should attempt architect context generation once");
                            AssertEqual(0, admiralDouble.Dispatched.Count, "Force context failure should block architect dispatch");
                        }
                        finally
                        {
                            Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", origEnv);
                        }
                    }
                    finally
                    {
                        if (File.Exists(specFile)) File.Delete(specFile);
                        if (File.Exists(claudeFile)) File.Delete(claudeFile);
                    }
                }
            });

            await RunTest("DecomposePlan_CustomPreferredModel_RespectsInput", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("arch-3", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    string specFile = Path.GetTempFileName();
                    string claudeFile = Path.GetTempFileName();
                    try
                    {
                        File.WriteAllText(specFile, "# Test Spec");
                        File.WriteAllText(claudeFile, "# Project CLAUDE.md");

                        string? origEnv = Environment.GetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD");
                        Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", claudeFile);
                        try
                        {
                            RecordingAdmiralService admiralDouble = new RecordingAdmiralService(testDb.Driver);
                            Func<JsonElement?, Task<object>>? decomposeHandler = null;
                            McpArchitectTools.Register(
                                (name, _, _, handler) => { if (name == "armada_decompose_plan") decomposeHandler = handler; },
                                testDb.Driver,
                                new ArchitectOutputParser(),
                                admiralDouble);

                            JsonElement args = JsonSerializer.SerializeToElement(new { specPath = specFile, vesselId = vessel.Id, preferredModel = "mid" });
                            await decomposeHandler!(args).ConfigureAwait(false);

                            AssertTrue(admiralDouble.Dispatched.Count == 1, "Should have dispatched one mission description");
                            AssertEqual("mid", admiralDouble.Dispatched[0].PreferredModel);
                        }
                        finally
                        {
                            if (origEnv == null)
                                Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", null);
                            else
                                Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", origEnv);
                        }
                    }
                    finally
                    {
                        if (File.Exists(specFile)) File.Delete(specFile);
                        if (File.Exists(claudeFile)) File.Delete(claudeFile);
                    }
                }
            });

            await RunTest("ParseArchitectOutput_OverCap_RecordsEventInMissionOwnersScope", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string tenantId = Armada.Core.Constants.DefaultTenantId;
                    string userId = Armada.Core.Constants.DefaultUserId;
                    Vessel vesselDraft = new Vessel("arch-overcap", "https://github.com/test/repo.git");
                    vesselDraft.ArchitectMaxMissionsPerVoyage = 1;
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(vesselDraft).ConfigureAwait(false);
                    Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("overcap voyage", "desc")).ConfigureAwait(false);
                    Mission mission = new Mission("overcap mission", "desc");
                    mission.TenantId = tenantId;
                    mission.UserId = userId;
                    mission.VoyageId = voyage.Id;
                    mission.VesselId = vessel.Id;
                    mission.Status = MissionStatusEnum.WorkProduced;
                    mission.AgentOutput = BuildValidArchitectOutput(3);
                    mission = await testDb.Driver.Missions.CreateAsync(mission).ConfigureAwait(false);

                    RecordingAdmiralService admiralDouble = new RecordingAdmiralService(testDb.Driver);
                    Func<JsonElement?, Task<object>>? parseHandler = null;
                    McpArchitectTools.Register(
                        (name, _, _, handler) => { if (name == "armada_parse_architect_output") parseHandler = handler; },
                        testDb.Driver,
                        new ArchitectOutputParser(),
                        admiralDouble);
                    AssertNotNull(parseHandler);

                    JsonElement args = JsonSerializer.SerializeToElement(new { missionId = mission.Id });
                    object result = await parseHandler!(args).ConfigureAwait(false);
                    ArchitectParseResult parsed = JsonSerializer.Deserialize<ArchitectParseResult>(
                        JsonSerializer.Serialize(result),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
                    AssertEqual(ArchitectParseVerdict.OverCap, parsed.Verdict, "Three missions exceed a cap of one");

                    EnumerationQuery query = new EnumerationQuery { MissionId = mission.Id, EventType = "architect.decomposition_over_cap", PageNumber = 1, PageSize = 10 };
                    EnumerationResult<ArmadaEvent> owner = await testDb.Driver.Events.EnumerateAsync(tenantId, userId, query).ConfigureAwait(false);
                    AssertEqual(1, owner.Objects.Count, "The mission owner's scoped read must find the over-cap event");
                    EnumerationResult<ArmadaEvent> other = await testDb.Driver.Events.EnumerateAsync(tenantId, "usr_other_owner", query).ConfigureAwait(false);
                    AssertEqual(0, other.Objects.Count, "Another user's scoped read must not find the over-cap event");
                }
            });

            await RunTest("ParseArchitectOutput_ValidOutput_ReturnsValidVerdict", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("arch-4", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("test voyage", "desc")).ConfigureAwait(false);
                    Mission mission = new Mission("test mission", "desc");
                    mission.VoyageId = voyage.Id;
                    mission.VesselId = vessel.Id;
                    mission.Status = MissionStatusEnum.WorkProduced;
                    mission.AgentOutput = BuildValidArchitectOutput(2);
                    mission = await testDb.Driver.Missions.CreateAsync(mission).ConfigureAwait(false);

                    RecordingAdmiralService admiralDouble = new RecordingAdmiralService(testDb.Driver);
                    Func<JsonElement?, Task<object>>? parseHandler = null;
                    McpArchitectTools.Register(
                        (name, _, _, handler) => { if (name == "armada_parse_architect_output") parseHandler = handler; },
                        testDb.Driver,
                        new ArchitectOutputParser(),
                        admiralDouble);
                    AssertNotNull(parseHandler);

                    JsonElement args = JsonSerializer.SerializeToElement(new { missionId = mission.Id });
                    object result = await parseHandler!(args).ConfigureAwait(false);
                    string resultJson = JsonSerializer.Serialize(result);

                    ArchitectParseResult parsed = JsonSerializer.Deserialize<ArchitectParseResult>(
                        resultJson,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
                    AssertEqual(ArchitectParseVerdict.Valid, parsed.Verdict);
                    AssertEqual(2, parsed.Missions.Count);
                }
            });

            await RunTest("ParseArchitectOutput_MissionNotWorkProduced_ReturnsError", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("arch-5", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("test voyage", "desc")).ConfigureAwait(false);
                    Mission mission = new Mission("test mission", "desc");
                    mission.VoyageId = voyage.Id;
                    mission.VesselId = vessel.Id;
                    mission.Status = MissionStatusEnum.InProgress;
                    mission = await testDb.Driver.Missions.CreateAsync(mission).ConfigureAwait(false);

                    RecordingAdmiralService admiralDouble = new RecordingAdmiralService(testDb.Driver);
                    Func<JsonElement?, Task<object>>? parseHandler = null;
                    McpArchitectTools.Register(
                        (name, _, _, handler) => { if (name == "armada_parse_architect_output") parseHandler = handler; },
                        testDb.Driver,
                        new ArchitectOutputParser(),
                        admiralDouble);

                    JsonElement args = JsonSerializer.SerializeToElement(new { missionId = mission.Id });
                    object result = await parseHandler!(args).ConfigureAwait(false);
                    string resultJson = JsonSerializer.Serialize(result);

                    AssertContains("Error", resultJson);
                    AssertContains("InProgress", resultJson);
                }
            });

            await RunTest("DecomposePlan_VesselWithDefaultPlaybooks_MergesPlaybooksIntoVoyage", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("arch-dp", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    string defaultPlaybooksJson = "[{\"playbookId\":\"pbk_default1\",\"deliveryMode\":\"InlineFullContent\"},{\"playbookId\":\"pbk_default2\",\"deliveryMode\":\"AttachIntoWorktree\"}]";
                    vessel.DefaultPlaybooks = defaultPlaybooksJson;
                    vessel = await testDb.Driver.Vessels.UpdateAsync(vessel).ConfigureAwait(false);

                    string specFile = Path.GetTempFileName();
                    string claudeFile = Path.GetTempFileName();
                    try
                    {
                        File.WriteAllText(specFile, "# Test Spec");
                        File.WriteAllText(claudeFile, "# Project CLAUDE.md");

                        string? origEnv = Environment.GetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD");
                        Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", claudeFile);
                        try
                        {
                            RecordingAdmiralService admiralDouble = new RecordingAdmiralService(testDb.Driver);
                            Func<JsonElement?, Task<object>>? decomposeHandler = null;
                            McpArchitectTools.Register(
                                (name, _, _, handler) => { if (name == "armada_decompose_plan") decomposeHandler = handler; },
                                testDb.Driver,
                                new ArchitectOutputParser(),
                                admiralDouble);
                            AssertNotNull(decomposeHandler);

                            // Caller passes empty selectedPlaybooks -- defaults should be applied.
                            JsonElement args = JsonSerializer.SerializeToElement(new { specPath = specFile, vesselId = vessel.Id });
                            object result = await decomposeHandler!(args).ConfigureAwait(false);
                            string resultJson = JsonSerializer.Serialize(result);

                            AssertFalse(resultJson.Contains("\"Error\""), "Should not return error: " + resultJson);
                            AssertNotNull(admiralDouble.LastDispatchedPlaybooks, "Playbooks should be passed to DispatchVoyageAsync");
                            AssertEqual(2, admiralDouble.LastDispatchedPlaybooks!.Count, "Both vessel defaults should appear in merged list");
                            AssertEqual("pbk_default1", admiralDouble.LastDispatchedPlaybooks[0].PlaybookId);
                            AssertEqual("pbk_default2", admiralDouble.LastDispatchedPlaybooks[1].PlaybookId);
                        }
                        finally
                        {
                            if (origEnv == null)
                                Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", null);
                            else
                                Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", origEnv);
                        }
                    }
                    finally
                    {
                        if (File.Exists(specFile)) File.Delete(specFile);
                        if (File.Exists(claudeFile)) File.Delete(claudeFile);
                    }
                }
            });

            await RunTest("DecomposePlan_HeldVessel_RefusedByNameBeforeAnyVoyage_OtherVesselDispatches", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel held = await testDb.Driver.Vessels.CreateAsync(new Vessel("arch-held", "https://github.com/test/held.git")
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId
                    }).ConfigureAwait(false);
                    Vessel other = await testDb.Driver.Vessels.CreateAsync(new Vessel("arch-other", "https://github.com/test/other.git")
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId
                    }).ConfigureAwait(false);
                    string specFile = Path.GetTempFileName();
                    string claudeFile = Path.GetTempFileName();
                    string root = Path.Combine(Path.GetTempPath(), "armada_arch_hold_" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        File.WriteAllText(specFile, "# Test Spec");
                        File.WriteAllText(claudeFile, "# Project CLAUDE.md");

                        string? origEnv = Environment.GetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD");
                        Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", claudeFile);
                        try
                        {
                            LoggingModule logging = new LoggingModule();
                            logging.Settings.EnableConsole = false;
                            ArmadaSettings settings = new ArmadaSettings
                            {
                                DataDirectory = root,
                                DatabasePath = Path.Combine(root, "unused.db"),
                                LogDirectory = Path.Combine(root, "logs"),
                                DocksDirectory = Path.Combine(root, "docks"),
                                ReposDirectory = Path.Combine(root, "repos")
                            };
                            settings.AutonomousObjectiveScheduler.MaxConcurrentVoyages = 10;
                            settings.InitializeDirectories();
                            StubGitService git = new StubGitService();
                            DockService docks = new DockService(logging, testDb.Driver, settings, git);
                            CaptainService captains = new CaptainService(logging, testDb.Driver, settings, git, docks);
                            MissionService missions = new MissionService(logging, testDb.Driver, settings, docks, captains,
                                resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                            DispatchHold hold = new DispatchHold();
                            AdmiralService admiral = new AdmiralService(logging, testDb.Driver, settings, captains, missions,
                                new VoyageService(logging, testDb.Driver), docks, null, null, null, null, git, hold);
                            await hold.EngageVesselAsync(held.Id, "consumer gap open", "session-hold").ConfigureAwait(false);

                            Func<JsonElement?, Task<object>>? decomposeHandler = null;
                            McpArchitectTools.Register(
                                (name, _, _, handler) => { if (name == "armada_decompose_plan") decomposeHandler = handler; },
                                testDb.Driver,
                                new ArchitectOutputParser(),
                                admiral);
                            AssertNotNull(decomposeHandler);

                            object refused = await decomposeHandler!(JsonSerializer.SerializeToElement(new
                            {
                                specPath = specFile,
                                vesselId = held.Id,
                                codeContextMode = "off"
                            })).ConfigureAwait(false);
                            string refusedJson = JsonSerializer.Serialize(refused);
                            AssertContains(DispatchHoldActiveException.VesselReasonCode, refusedJson, "the held vessel is refused by the named vessel hold");
                            AssertContains("consumer gap open", refusedJson, "the refusal carries the hold reason");
                            AssertEqual(0, (await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count,
                                "the refusal writes no voyage row: " + refusedJson);
                            AssertEqual(0, (await testDb.Driver.Missions.EnumerateAsync().ConfigureAwait(false)).Count,
                                "the refusal writes no mission: " + refusedJson);

                            object admitted = await decomposeHandler!(JsonSerializer.SerializeToElement(new
                            {
                                specPath = specFile,
                                vesselId = other.Id,
                                codeContextMode = "off"
                            })).ConfigureAwait(false);
                            string admittedJson = JsonSerializer.Serialize(admitted);
                            AssertFalse(admittedJson.Contains("hold_active", StringComparison.Ordinal), "another vessel is not refused: " + admittedJson);
                            AssertContains("voyageId", admittedJson, "another vessel dispatches its Architect voyage: " + admittedJson);
                            AssertEqual(1, (await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count, "one voyage for the other vessel");
                        }
                        finally
                        {
                            if (origEnv == null)
                                Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", null);
                            else
                                Environment.SetEnvironmentVariable("ARMADA_PROJECT_CLAUDE_MD", origEnv);
                        }
                    }
                    finally
                    {
                        if (File.Exists(specFile)) File.Delete(specFile);
                        if (File.Exists(claudeFile)) File.Delete(claudeFile);
                        if (Directory.Exists(root)) Directory.Delete(root, true);
                    }
                }
            });

            await RunTest("ParseArchitectOutput_BlockedVerdict_ReturnsQuestions", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("arch-6", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("test voyage", "desc")).ConfigureAwait(false);
                    Mission mission = new Mission("test mission", "desc");
                    mission.VoyageId = voyage.Id;
                    mission.VesselId = vessel.Id;
                    mission.Status = MissionStatusEnum.WorkProduced;
                    mission.AgentOutput = "Some plan preamble.\n[ARMADA:RESULT] BLOCKED\n- Q1: What is the scope?\n- Q2: Which database?\n";
                    mission = await testDb.Driver.Missions.CreateAsync(mission).ConfigureAwait(false);

                    RecordingAdmiralService admiralDouble = new RecordingAdmiralService(testDb.Driver);
                    Func<JsonElement?, Task<object>>? parseHandler = null;
                    McpArchitectTools.Register(
                        (name, _, _, handler) => { if (name == "armada_parse_architect_output") parseHandler = handler; },
                        testDb.Driver,
                        new ArchitectOutputParser(),
                        admiralDouble);

                    JsonElement args = JsonSerializer.SerializeToElement(new { missionId = mission.Id });
                    object result = await parseHandler!(args).ConfigureAwait(false);
                    string resultJson = JsonSerializer.Serialize(result);

                    ArchitectParseResult parsed = JsonSerializer.Deserialize<ArchitectParseResult>(
                        resultJson,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
                    AssertEqual(ArchitectParseVerdict.Blocked, parsed.Verdict);
                    AssertTrue(parsed.BlockedQuestions.Count == 2, "Should have 2 blocked questions");
                    AssertContains("Q1", parsed.BlockedQuestions[0]);
                    AssertContains("Q2", parsed.BlockedQuestions[1]);
                }
            });

            await RunTest("ParseArchitectOutput_OverCap_ReturnsOverCapAndEmitsEvent", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("arch-overcap", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    Mission mission = await SeedWorkProducedArchitectMissionAsync(testDb, vessel, 9).ConfigureAwait(false);

                    ArmadaSettings settings = CreateArchitectSettings(maxMissionsPerVoyage: 8);
                    Func<JsonElement?, Task<object>>? parseHandler = RegisterParseArchitectOutputHandler(testDb.Driver, settings);
                    AssertNotNull(parseHandler);

                    JsonElement args = JsonSerializer.SerializeToElement(new { missionId = mission.Id });
                    object result = await parseHandler!(args).ConfigureAwait(false);
                    string resultJson = JsonSerializer.Serialize(result);

                    ArchitectParseResult parsed = JsonSerializer.Deserialize<ArchitectParseResult>(
                        resultJson,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
                    AssertEqual(ArchitectParseVerdict.OverCap, parsed.Verdict);
                    AssertEqual(9, parsed.MissionCount);
                    AssertEqual(8, parsed.MaxMissions);
                    AssertEqual(2, parsed.RecommendedSubVoyages);

                    List<ArmadaEvent> overCapEvents = await testDb.Driver.Events.EnumerateByTypeAsync("architect.decomposition_over_cap").ConfigureAwait(false);
                    AssertEqual(1, overCapEvents.Count, "Exactly one over-cap event should be emitted");
                    AssertEqual(mission.Id, overCapEvents[0].MissionId);
                    AssertEqual(vessel.Id, overCapEvents[0].VesselId);
                    AssertEqual("mission", overCapEvents[0].EntityType);

                    JsonDocument payloadDoc = JsonDocument.Parse(overCapEvents[0].Payload!);
                    AssertEqual(9, payloadDoc.RootElement.GetProperty("missionCount").GetInt32());
                    AssertEqual(8, payloadDoc.RootElement.GetProperty("maxMissions").GetInt32());
                    AssertEqual(2, payloadDoc.RootElement.GetProperty("recommendedSubVoyages").GetInt32());
                }
            });

            await RunTest("ParseArchitectOutput_VesselOverrideWins", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("arch-vessel-cap", "https://github.com/test/repo.git")
                    {
                        ArchitectMaxMissionsPerVoyage = 3
                    }).ConfigureAwait(false);

                    Mission mission = await SeedWorkProducedArchitectMissionAsync(testDb, vessel, 4).ConfigureAwait(false);

                    ArmadaSettings settings = CreateArchitectSettings(maxMissionsPerVoyage: 8);
                    Func<JsonElement?, Task<object>>? parseHandler = RegisterParseArchitectOutputHandler(testDb.Driver, settings);
                    AssertNotNull(parseHandler);

                    JsonElement args = JsonSerializer.SerializeToElement(new { missionId = mission.Id });
                    object result = await parseHandler!(args).ConfigureAwait(false);
                    string resultJson = JsonSerializer.Serialize(result);

                    ArchitectParseResult parsed = JsonSerializer.Deserialize<ArchitectParseResult>(
                        resultJson,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
                    AssertEqual(ArchitectParseVerdict.OverCap, parsed.Verdict);
                    AssertEqual(4, parsed.MissionCount);
                    AssertEqual(3, parsed.MaxMissions, "Vessel override cap should beat global settings");
                    AssertEqual(2, parsed.RecommendedSubVoyages);
                }
            });

            await RunTest("ParseArchitectOutput_UnderCap_Valid_NoEvent", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("arch-undercap", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    Mission mission = await SeedWorkProducedArchitectMissionAsync(testDb, vessel, 3).ConfigureAwait(false);

                    ArmadaSettings settings = CreateArchitectSettings(maxMissionsPerVoyage: 8);
                    Func<JsonElement?, Task<object>>? parseHandler = RegisterParseArchitectOutputHandler(testDb.Driver, settings);
                    AssertNotNull(parseHandler);

                    JsonElement args = JsonSerializer.SerializeToElement(new { missionId = mission.Id });
                    object result = await parseHandler!(args).ConfigureAwait(false);
                    string resultJson = JsonSerializer.Serialize(result);

                    ArchitectParseResult parsed = JsonSerializer.Deserialize<ArchitectParseResult>(
                        resultJson,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
                    AssertEqual(ArchitectParseVerdict.Valid, parsed.Verdict);
                    AssertEqual(3, parsed.Missions.Count);

                    List<ArmadaEvent> overCapEvents = await testDb.Driver.Events.EnumerateByTypeAsync("architect.decomposition_over_cap").ConfigureAwait(false);
                    AssertEqual(0, overCapEvents.Count, "Under-cap parse should not emit over-cap event");
                }
            });

            await RunTest("ParseArchitectOutput_NullSettings_DefaultsToEight", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("arch-null-settings", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    Mission mission = await SeedWorkProducedArchitectMissionAsync(testDb, vessel, 9).ConfigureAwait(false);

                    Func<JsonElement?, Task<object>>? parseHandler = RegisterParseArchitectOutputHandler(testDb.Driver, settings: null);
                    AssertNotNull(parseHandler);

                    JsonElement args = JsonSerializer.SerializeToElement(new { missionId = mission.Id });
                    object result = await parseHandler!(args).ConfigureAwait(false);
                    string resultJson = JsonSerializer.Serialize(result);

                    ArchitectParseResult parsed = JsonSerializer.Deserialize<ArchitectParseResult>(
                        resultJson,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
                    AssertEqual(ArchitectParseVerdict.OverCap, parsed.Verdict);
                    AssertEqual(9, parsed.MissionCount);
                    AssertEqual(8, parsed.MaxMissions, "Null settings should fall back to default cap of 8");
                    AssertEqual(2, parsed.RecommendedSubVoyages);

                    List<ArmadaEvent> overCapEvents = await testDb.Driver.Events.EnumerateByTypeAsync("architect.decomposition_over_cap").ConfigureAwait(false);
                    AssertEqual(1, overCapEvents.Count);
                }
            });
        }

        private static ArmadaSettings CreateArchitectSettings(int maxMissionsPerVoyage)
        {
            ArmadaSettings settings = new ArmadaSettings();
            settings.Architect.MaxMissionsPerVoyage = maxMissionsPerVoyage;
            return settings;
        }

        private static Func<JsonElement?, Task<object>>? RegisterParseArchitectOutputHandler(
            DatabaseDriver database,
            ArmadaSettings? settings)
        {
            Func<JsonElement?, Task<object>>? parseHandler = null;
            RecordingAdmiralService admiralDouble = new RecordingAdmiralService(database);
            McpArchitectTools.Register(
                (name, _, _, handler) => { if (name == "armada_parse_architect_output") parseHandler = handler; },
                database,
                new ArchitectOutputParser(),
                admiralDouble,
                codeIndexService: null,
                logging: null,
                settings: settings);
            return parseHandler;
        }

        private static async Task<Mission> SeedWorkProducedArchitectMissionAsync(
            TestDatabase testDb,
            Vessel vessel,
            int missionBlockCount)
        {
            Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("test voyage", "desc")).ConfigureAwait(false);
            Mission mission = new Mission("architect parse test", "desc");
            mission.VoyageId = voyage.Id;
            mission.VesselId = vessel.Id;
            mission.Status = MissionStatusEnum.WorkProduced;
            mission.AgentOutput = BuildValidArchitectOutput(missionBlockCount);
            return await testDb.Driver.Missions.CreateAsync(mission).ConfigureAwait(false);
        }

        private static string BuildValidArchitectOutput(int missionCount)
        {
            string plan = "# Test Plan\n\n" +
                          "**Goal:** Test the architect output parser.\n" +
                          "**Architecture:** Simple test.\n" +
                          "**Tech Stack:** C# .NET\n\n" +
                          "## File structure\n\n" +
                          "| File | Responsibility | New/Modify |\n" +
                          "|---|---|---|\n" +
                          "| TestFile.cs | test | New |\n\n" +
                          "## Task dispatch graph\n\nM1 -> M2\n\n";

            string missions = "";
            for (int i = 1; i <= missionCount; i++)
            {
                string dep = i > 1 ? "M" + (i - 1) : "";
                missions += "[ARMADA:MISSION]\n";
                missions += "id: M" + i + "\n";
                missions += "title: feat(test): M" + i + " -- task " + i + "\n";
                missions += "preferredModel: mid\n";
                missions += "dependsOnMissionId: " + dep + "\n";
                missions += "description: |\n";
                missions += "  Do task " + i + ".\n";
                missions += "[ARMADA:MISSION-END]\n\n";
            }
            return plan + missions;
        }

        private sealed class RecordingAdmiralService : IAdmiralService
        {
            private readonly DatabaseDriver _Database;

            public List<MissionDescription> Dispatched { get; } = new List<MissionDescription>();

            /// <summary>Playbooks passed in the most recent DispatchVoyageAsync call.</summary>
            public List<SelectedPlaybook>? LastDispatchedPlaybooks { get; private set; }

            public Func<Captain, Mission, Dock, Task<int>>? OnLaunchAgent { get; set; }
            public Func<Captain, Task>? OnStopAgent { get; set; }
            public Func<Mission, Dock, Task>? OnCaptureDiff { get; set; }
            public Func<Mission, Dock, Task>? OnMissionComplete { get; set; }
            public Func<Voyage, Task>? OnVoyageComplete { get; set; }
            public Func<Mission, Task<bool>>? OnReconcilePullRequest { get; set; }
            public Func<Task<int>>? OnReconcileMergeEntries { get; set; }
            public Func<int, bool>? OnIsProcessExitHandled { get; set; }

            public RecordingAdmiralService(DatabaseDriver database)
            {
                _Database = database;
            }

            public async Task<Voyage> DispatchVoyageAsync(
                string title,
                string description,
                string vesselId,
                List<MissionDescription> missionDescriptions,
                CancellationToken token = default)
            {
                Dispatched.AddRange(missionDescriptions);
                Voyage voyage = new Voyage(title, description);
                voyage = await _Database.Voyages.CreateAsync(voyage, token).ConfigureAwait(false);
                foreach (MissionDescription md in missionDescriptions)
                {
                    Mission mission = new Mission(md.Title, md.Description);
                    mission.VoyageId = voyage.Id;
                    mission.VesselId = vesselId;
                    mission.PreferredModel = md.PreferredModel;
                    mission.PrestagedFiles = md.PrestagedFiles != null
                        ? new List<PrestagedFile>(md.PrestagedFiles)
                        : new List<PrestagedFile>();
                    await _Database.Missions.CreateAsync(mission, token).ConfigureAwait(false);
                }
                return voyage;
            }

            public async Task<Voyage> DispatchVoyageAsync(
                string title,
                string description,
                string vesselId,
                List<MissionDescription> missionDescriptions,
                List<SelectedPlaybook>? selectedPlaybooks,
                CancellationToken token = default)
            {
                LastDispatchedPlaybooks = selectedPlaybooks;
                return await DispatchVoyageAsync(title, description, vesselId, missionDescriptions, token).ConfigureAwait(false);
            }

            public Task<Voyage> DispatchVoyageAsync(
                string title,
                string description,
                string vesselId,
                List<MissionDescription> missionDescriptions,
                string? pipelineId,
                CancellationToken token = default)
                => DispatchVoyageAsync(title, description, vesselId, missionDescriptions, token);

            public Task<Voyage> DispatchVoyageAsync(
                string title,
                string description,
                string vesselId,
                List<MissionDescription> missionDescriptions,
                string? pipelineId,
                List<SelectedPlaybook>? selectedPlaybooks,
                CancellationToken token = default)
            {
                LastDispatchedPlaybooks = selectedPlaybooks;
                return DispatchVoyageAsync(title, description, vesselId, missionDescriptions, token);
            }

            public Task<Mission> DispatchMissionAsync(Mission mission, CancellationToken token = default)
                => throw new NotImplementedException();

            public Task<Pipeline?> ResolvePipelineAsync(string? pipelineIdOrName, Vessel vessel, CancellationToken token = default)
                => Task.FromResult<Pipeline?>(null);

            public Task<ArmadaStatus> GetStatusAsync(CancellationToken token = default)
                => throw new NotImplementedException();

            public Task RecallCaptainAsync(string captainId, CancellationToken token = default)
                => throw new NotImplementedException();

            public Task RecallAllAsync(CancellationToken token = default)
                => throw new NotImplementedException();
            public Task StopAllAgentProcessesAsync(CancellationToken token = default) => Task.CompletedTask;

            public Task HealthCheckAsync(CancellationToken token = default)
                => throw new NotImplementedException();

            public Task CleanupStaleCaptainsAsync(CancellationToken token = default)
                => throw new NotImplementedException();

            public Task HandleProcessExitAsync(
                int processId,
                int? exitCode,
                string captainId,
                string missionId,
                CancellationToken token = default)
                => throw new NotImplementedException();
        }

        private sealed class RecordingCodeIndexService : ICodeIndexService
        {
            public int StatusRequestCount { get; private set; }

            public List<ContextPackRequest> ContextPackRequests { get; } = new List<ContextPackRequest>();

            public ContextPackResponse ContextPackResponse { get; } = new ContextPackResponse();

            public CodeIndexStatus Status { get; } = new CodeIndexStatus();

            public Exception? BuildException { get; set; }

            public Task<CodeIndexStatus> GetStatusAsync(string vesselId, CancellationToken token = default)
            {
                StatusRequestCount++;
                Status.VesselId = vesselId;
                if (String.IsNullOrWhiteSpace(Status.VesselName))
                    Status.VesselName = vesselId;
                return Task.FromResult(Status);
            }

            public Task<CodeIndexStatus> UpdateAsync(string vesselId, CancellationToken token = default)
                => throw new NotImplementedException();

            public Task<CodeSearchResponse> SearchAsync(CodeSearchRequest request, CancellationToken token = default)
                => throw new NotImplementedException();

            public Task<ContextPackResponse> BuildContextPackAsync(ContextPackRequest request, CancellationToken token = default)
            {
                ContextPackRequests.Add(request);
                if (BuildException != null) throw BuildException;
                return Task.FromResult(ContextPackResponse);
            }

            public Task<FleetCodeSearchResponse> SearchFleetAsync(FleetCodeSearchRequest request, CancellationToken token = default)
                => throw new NotImplementedException();

            public Task<FleetContextPackResponse> BuildFleetContextPackAsync(FleetContextPackRequest request, CancellationToken token = default)
                => throw new NotImplementedException();

            public Task<CodeGraphSymbolSearchResponse> SearchSymbolsAsync(CodeGraphSymbolSearchRequest request, CancellationToken token = default)
                => throw new NotImplementedException();

            public Task<CodeGraphNeighborsResponse> GetCallersAsync(CodeGraphNeighborsRequest request, CancellationToken token = default)
                => throw new NotImplementedException();

            public Task<CodeGraphNeighborsResponse> GetCalleesAsync(CodeGraphNeighborsRequest request, CancellationToken token = default)
                => throw new NotImplementedException();

            public Task<CodeGraphImpactResponse> GetImpactAsync(CodeGraphImpactRequest request, CancellationToken token = default)
                => throw new NotImplementedException();

            public Task<CodeGraphAffectedTestsResponse> SuggestAffectedTestsAsync(CodeGraphAffectedTestsRequest request, CancellationToken token = default)
                => throw new NotImplementedException();

            public Task WarmBaselineCacheAsync(string vesselId, CancellationToken token = default)
                => Task.CompletedTask;

            public Task<ContextPackResponse?> TryGetCachedContextPackAsync(ContextPackRequest request, CancellationToken token = default)
                => Task.FromResult<ContextPackResponse?>(null);
        }
    }
}
