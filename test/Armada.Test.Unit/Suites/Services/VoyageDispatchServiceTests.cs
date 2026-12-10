namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Server;
    using Armada.Server.Mcp;
    using Armada.Server.Mcp.Tools;
    using Armada.Server.Routes;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using TestResourcePressure = global::Test.Shared.Infrastructure.TestResourcePressure;
    using FleetRoutingSettings = global::Test.Shared.Infrastructure.FleetRoutingSettings;

    /// <summary>
    /// Tests for the shared voyage dispatch service used by REST and MCP dispatch paths.
    /// </summary>
    public partial class VoyageDispatchServiceTests : TestSuite
    {
        /// <summary>Suite name.</summary>
        public override string Name => "Voyage Dispatch Service";

        /// <summary>Run all tests.</summary>
        protected override async Task RunTestsAsync()
        {
            await RunProducedReviewWireTestsAsync().ConfigureAwait(false);
            await RunTest("ValidatePreconditions_UsesSharedObjectiveDispatchPreview", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel(
                        "preview-gated-vessel", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                    {
                        Title = "Preview-gated objective",
                        VesselIds = new List<string> { vessel.Id }
                    }).ConfigureAwait(false);
                    // The assignment names a real captain that can run the Worker role, so only the preview blocks.
                    Captain requested = await testDb.Driver.Captains.CreateAsync(new Captain("preview-gated-worker")
                    {
                        TenantId = Constants.DefaultTenantId,
                        AllowedPersonas = "[\"Worker\"]",
                        Tier = CaptainTierEnum.Standard
                    }).ConfigureAwait(false);
                    ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                    RecordingObjectiveDispatchPreview preview = new RecordingObjectiveDispatchPreview
                    {
                        Result = new ObjectiveDispatchPreview
                        {
                            ObjectiveId = objective.Id,
                            VesselId = vessel.Id,
                            IsReady = false,
                            Issues = new List<ObjectiveDispatchPreviewIssue>
                            {
                                new ObjectiveDispatchPreviewIssue
                                {
                                    Code = "brief_acceptance_missing",
                                    Area = "brief",
                                    Severity = ReadinessSeverityEnum.Error,
                                    Message = "Acceptance is missing."
                                }
                            }
                        }
                    };
                    VoyageDispatchService service = new VoyageDispatchService(
                        testDb.Driver,
                        new RecordingAdmiralService(testDb.Driver),
                        objectiveService: objectives,
                        settings: new ArmadaSettings { CodeIndex = { Enabled = false } },
                        objectiveDispatchPreview: preview);

                    VoyageDispatchResult? invalid = await service.ValidatePreconditionsAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "blocked by preview",
                        VesselId = vessel.Id,
                        ObjectiveId = objective.Id,
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        Pipeline = "Reviewed",
                        CaptainAssignments = new List<CaptainAssignmentOverride>
                        {
                            new CaptainAssignmentOverride("Worker", requested.Id, CaptainTierEnum.Standard)
                        },
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("Do not dispatch", "The preview blocks this work.")
                        }
                    }).ConfigureAwait(false);

                    AssertNotNull(invalid, "The shared preview must block an unready objective dispatch.");
                    AssertEqual(400, invalid!.StatusCode);
                    AssertContains("objective_dispatch_not_ready", JsonSerializer.Serialize(invalid.Value));
                    AssertEqual(1, preview.CallCount, "The operator precondition path calls the preview once.");
                    AssertEqual(vessel.Id, preview.RequestedVesselId);
                    AssertEqual("Reviewed", preview.RequestedPipelineId);
                    AssertEqual(requested.Id, preview.CaptainAssignments!.Single().CaptainId);
                }
            });

            await RunTest("ForcePreflight_OverridesIncompletePreflightAndRecordsEvent", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel(
                        "preflight-force-vessel", "https://github.com/test/repo.git")
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId
                    }).ConfigureAwait(false);
                    Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        Title = "Incomplete preflight objective",
                        VesselIds = new List<string> { vessel.Id }
                    }).ConfigureAwait(false);
                    RecordingObjectiveDispatchPreview preview = new RecordingObjectiveDispatchPreview
                    {
                        Result = new ObjectiveDispatchPreview
                        {
                            ObjectiveId = objective.Id,
                            VesselId = vessel.Id,
                            IsReady = false,
                            Preflight = new ObjectiveDispatchPreflight
                            {
                                IsComplete = false,
                                IncompleteQuestions = Enumerable.Range(1, ObjectivePreflight.QuestionCount).ToList()
                            },
                            Issues = new List<ObjectiveDispatchPreviewIssue>
                            {
                                new ObjectiveDispatchPreviewIssue
                                {
                                    Code = "objective_preflight_incomplete",
                                    Area = "preflight",
                                    Severity = ReadinessSeverityEnum.Error,
                                    Message = "The dispatch preflight is incomplete."
                                }
                            }
                        }
                    };
                    VoyageDispatchService service = new VoyageDispatchService(
                        testDb.Driver,
                        new RecordingAdmiralService(testDb.Driver),
                        objectiveService: new ObjectiveService(testDb.Driver),
                        settings: new ArmadaSettings { CodeIndex = { Enabled = false } },
                        objectiveDispatchPreview: preview);

                    VoyageDispatchResult? refused = await service.ValidatePreconditionsAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "blocked without force",
                        VesselId = vessel.Id,
                        ObjectiveId = objective.Id,
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        ForcePreflight = false,
                        Missions = new List<MissionDescription> { new MissionDescription("Do", "The preflight blocks this.") }
                    }).ConfigureAwait(false);
                    AssertNotNull(refused, "An incomplete preflight without force must be refused.");
                    AssertEqual(400, refused!.StatusCode);
                    AssertContains("objective_preflight_incomplete", JsonSerializer.Serialize(refused.Value));

                    VoyageDispatchResult forced = await service.DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "forced past preflight",
                        VesselId = vessel.Id,
                        ObjectiveId = objective.Id,
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        ForcePreflight = true,
                        Missions = new List<MissionDescription> { new MissionDescription("Do", "Force the dispatch.") }
                    }).ConfigureAwait(false);
                    AssertTrue(forced.Succeeded, "Force must let the dispatch proceed: " + JsonSerializer.Serialize(forced.Value));

                    List<ArmadaEvent> events = await testDb.Driver.Events
                        .EnumerateByTypeAsync("objective.preflight_overridden", 50).ConfigureAwait(false);
                    AssertTrue(events.Any(evt => evt.EntityId == objective.Id),
                        "the override must be recorded as objective.preflight_overridden");
                    AssertTrue(events.Any(evt => evt.EntityId == objective.Id
                        && evt.Message != null && evt.Message.Contains(", 14.")),
                        "the recorded override must name blocking question 14");
                }
            });

            await RunTest("ForcePreflight_OverridesModelFlagAndNamesFlaggedQuestions", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel(
                        "preflight-model-flag-vessel", "https://github.com/test/repo.git")
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId
                    }).ConfigureAwait(false);
                    Objective created = new Objective
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        Title = "Model-flagged objective",
                        VesselIds = new List<string> { vessel.Id }
                    };
                    created.Preparation.Preflight = PreflightTestData.Complete();
                    Objective objective = await testDb.Driver.Objectives.CreateAsync(created).ConfigureAwait(false);
                    RecordingObjectiveDispatchPreview preview = new RecordingObjectiveDispatchPreview
                    {
                        Result = new ObjectiveDispatchPreview
                        {
                            ObjectiveId = objective.Id,
                            VesselId = vessel.Id,
                            IsReady = false,
                            Issues = new List<ObjectiveDispatchPreviewIssue>
                            {
                                new ObjectiveDispatchPreviewIssue
                                {
                                    Code = PreflightTextAdapter.ModelFlagIssueCode,
                                    Area = "preflight",
                                    Severity = ReadinessSeverityEnum.Error,
                                    Message = "Dispatch preflight model flag on question 4.",
                                    RelatedValue = "q4"
                                },
                                new ObjectiveDispatchPreviewIssue
                                {
                                    Code = PreflightTextAdapter.ModelFlagIssueCode,
                                    Area = "preflight",
                                    Severity = ReadinessSeverityEnum.Error,
                                    Message = "Dispatch preflight model flag on question 13.",
                                    RelatedValue = "q13"
                                }
                            }
                        }
                    };
                    VoyageDispatchService service = new VoyageDispatchService(
                        testDb.Driver,
                        new RecordingAdmiralService(testDb.Driver),
                        objectiveService: new ObjectiveService(testDb.Driver),
                        settings: new ArmadaSettings { CodeIndex = { Enabled = false } },
                        objectiveDispatchPreview: preview);

                    VoyageDispatchResult? refused = await service.ValidatePreconditionsAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "model flag without force",
                        VesselId = vessel.Id,
                        ObjectiveId = objective.Id,
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        ForcePreflight = false,
                        Missions = new List<MissionDescription> { new MissionDescription("Do", "The model flag blocks this.") }
                    }).ConfigureAwait(false);
                    AssertNotNull(refused, "A model flag without force must be refused.");
                    AssertContains(ObjectivePreflightGate.IssueCode, JsonSerializer.Serialize(refused!.Value),
                        "a model flag alone is refused as a preflight block that force may override");

                    VoyageDispatchResult forced = await service.DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "forced past model flag",
                        VesselId = vessel.Id,
                        ObjectiveId = objective.Id,
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        ForcePreflight = true,
                        Missions = new List<MissionDescription> { new MissionDescription("Do", "Force past the model flag.") }
                    }).ConfigureAwait(false);
                    AssertTrue(forced.Succeeded, "Force must pass a model flag: " + JsonSerializer.Serialize(forced.Value));

                    List<ArmadaEvent> events = await testDb.Driver.Events
                        .EnumerateByTypeAsync("objective.preflight_overridden", 50).ConfigureAwait(false);
                    ArmadaEvent? overrideEvent = events.FirstOrDefault(evt => evt.EntityId == objective.Id);
                    AssertNotNull(overrideEvent, "the model-flag override must be recorded as objective.preflight_overridden");
                    AssertContains("model-flagged question(s): 4, 13", overrideEvent!.Message,
                        "the override event names the flagged question numbers");
                }
            });

            await RunTest("ForcePreflight_DoesNotBypassOtherBlockingIssue", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel(
                        "preflight-other-issue-vessel", "https://github.com/test/repo.git")
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId
                    }).ConfigureAwait(false);
                    Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        Title = "Two blocking issues objective",
                        VesselIds = new List<string> { vessel.Id }
                    }).ConfigureAwait(false);
                    RecordingObjectiveDispatchPreview preview = new RecordingObjectiveDispatchPreview
                    {
                        Result = new ObjectiveDispatchPreview
                        {
                            ObjectiveId = objective.Id,
                            VesselId = vessel.Id,
                            IsReady = false,
                            Issues = new List<ObjectiveDispatchPreviewIssue>
                            {
                                new ObjectiveDispatchPreviewIssue { Code = "objective_preflight_incomplete", Severity = ReadinessSeverityEnum.Error },
                                new ObjectiveDispatchPreviewIssue { Code = "brief_acceptance_missing", Severity = ReadinessSeverityEnum.Error }
                            }
                        }
                    };
                    VoyageDispatchService service = new VoyageDispatchService(
                        testDb.Driver,
                        new RecordingAdmiralService(testDb.Driver),
                        objectiveService: new ObjectiveService(testDb.Driver),
                        settings: new ArmadaSettings { CodeIndex = { Enabled = false } },
                        objectiveDispatchPreview: preview);

                    VoyageDispatchResult? blocked = await service.ValidatePreconditionsAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "force cannot help",
                        VesselId = vessel.Id,
                        ObjectiveId = objective.Id,
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        ForcePreflight = true,
                        Missions = new List<MissionDescription> { new MissionDescription("Do", "Another issue blocks this.") }
                    }).ConfigureAwait(false);
                    AssertNotNull(blocked, "A second blocking issue must refuse the dispatch even with force.");
                    AssertEqual(400, blocked!.StatusCode);
                    AssertContains("objective_dispatch_not_ready", JsonSerializer.Serialize(blocked.Value));

                    List<ArmadaEvent> events = await testDb.Driver.Events
                        .EnumerateByTypeAsync("objective.preflight_overridden", 50).ConfigureAwait(false);
                    AssertFalse(events.Any(evt => evt.EntityId == objective.Id),
                        "a refused dispatch records no override");
                }
            });

            await RunTest("DispatchAsync_UsesObjectiveSuggestedPipelineForPreviewAndExecution", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel(
                        "objective-pipeline-vessel", "https://github.com/test/repo.git")
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId
                    }).ConfigureAwait(false);
                    await testDb.Driver.Pipelines.CreateAsync(new Pipeline("Objective pipeline")
                    {
                        Id = "pln_objective",
                        TenantId = Constants.DefaultTenantId
                    }).ConfigureAwait(false);
                    Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        Title = "Objective pipeline",
                        VesselIds = new List<string> { vessel.Id },
                        SuggestedPipelineId = "pln_objective"
                    }).ConfigureAwait(false);
                    RecordingAdmiralService admiral = new RecordingAdmiralService(testDb.Driver);
                    RecordingObjectiveDispatchPreview preview = new RecordingObjectiveDispatchPreview();
                    VoyageDispatchService service = new VoyageDispatchService(
                        testDb.Driver,
                        admiral,
                        objectiveService: new ObjectiveService(testDb.Driver),
                        settings: new ArmadaSettings { CodeIndex = { Enabled = false } },
                        objectiveDispatchPreview: preview);

                    VoyageDispatchResult result = await service.DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "Use objective pipeline",
                        Description = "Operator supplied voyage context. <!-- armada-objective-brief:obj_unrelated -->",
                        VesselId = vessel.Id,
                        ObjectiveId = objective.Id,
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("Implement", "Use the selected pipeline.")
                        }
                    }).ConfigureAwait(false);

                    AssertTrue(result.Succeeded, "Dispatch failed: " + JsonSerializer.Serialize(result.Value));
                    AssertEqual("pln_objective", preview.RequestedPipelineId);
                    AssertEqual("pln_objective", admiral.LastPipelineId);
                    Voyage voyage = (await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Single();
                    AssertContains("Operator supplied voyage context.", voyage.Description!, "dispatch preserves caller context");
                    AssertEqual(objective.Id, VoyageObjectiveResolver.ReadBriefObjectiveId(voyage.Description), "the dispatch authorizer precedes a caller-supplied foreign marker");
                    await testDb.Driver.Objectives.CreateAsync(new Objective
                    {
                        Title = "Later diagnostic",
                        VoyageIds = new List<string> { voyage.Id },
                        CreatedUtc = objective.CreatedUtc.AddMinutes(1)
                    }).ConfigureAwait(false);
                    Objective? resolved = await VoyageObjectiveResolver.ResolveAsync(testDb.Driver, voyage.Id).ConfigureAwait(false);
                    AssertEqual(objective.Id, resolved?.Id, "a later diagnostic cannot replace the dispatch authorizer");
                }
            });

            await RunTest("ValidatePreconditions_AllEffectiveModesOff_SkipsCodeIndexStatus", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("off-mode-vessel", "https://github.com/test/repo.git")
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId
                        }).ConfigureAwait(false);

                    RecordingCodeIndexService codeIndex = new RecordingCodeIndexService();
                    VoyageDispatchService service = new VoyageDispatchService(
                        testDb.Driver,
                        new RecordingAdmiralService(testDb.Driver),
                        null,
                        codeIndex,
                        null,
                        null);
                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "off-mode dispatch",
                        VesselId = vessel.Id,
                        CodeContextMode = "off",
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("inherits off", "must not probe the index"),
                            new MissionDescription("explicit off", "must not probe the index")
                            {
                                CodeContextMode = "OFF"
                            }
                        }
                    };

                    VoyageDispatchResult? invalid = await service.ValidatePreconditionsAsync(request)
                        .WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);

                    AssertNull(invalid, "an all-off dispatch should pass preconditions");
                    AssertEqual(0, codeIndex.StatusRequests.Count,
                        "all-off dispatch must not call the code-index status dependency");
                }
            });

            await RunTest("ValidatePreconditions_MissionAutoOverride_StillChecksCodeIndexStatus", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("mixed-mode-vessel", "https://github.com/test/repo.git")
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId
                        }).ConfigureAwait(false);

                    RecordingCodeIndexService codeIndex = new RecordingCodeIndexService();
                    VoyageDispatchService service = new VoyageDispatchService(
                        testDb.Driver,
                        new RecordingAdmiralService(testDb.Driver),
                        null,
                        codeIndex,
                        null,
                        null);
                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "mixed-mode dispatch",
                        VesselId = vessel.Id,
                        CodeContextMode = "off",
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("auto override", "must retain the staleness guard")
                            {
                                CodeContextMode = "auto"
                            }
                        }
                    };

                    VoyageDispatchResult? invalid = await service.ValidatePreconditionsAsync(request)
                        .ConfigureAwait(false);

                    AssertNull(invalid, "a healthy mixed-mode dispatch should pass preconditions");
                    AssertEqual(1, codeIndex.StatusRequests.Count,
                        "an auto mission override must retain the code-index status guard");
                }
            });

            await RunTest("Dispatch_CodeIndexDisabled_SkipsAllIndexWorkAndCreatesMissions", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("disabled-index-vessel", "https://github.com/test/repo.git")
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId
                        }).ConfigureAwait(false);

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.CodeIndex.Enabled = false;
                    RecordingCodeIndexService codeIndex = new RecordingCodeIndexService();
                    VoyageDispatchService service = new VoyageDispatchService(
                        testDb.Driver,
                        new RecordingAdmiralService(testDb.Driver),
                        null,
                        codeIndex,
                        null,
                        settings);
                    await SeedEligibleDispatchCaptainAsync(testDb, vessel, "Worker").ConfigureAwait(false);

                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "disabled index dispatch",
                        VesselId = vessel.Id,
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("default auto mission", "must dispatch without index work")
                        }
                    };

                    VoyageDispatchResult result = await service.DispatchAsync(request)
                        .WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);

                    AssertEqual(201, result.StatusCode, "disabled indexing must not block dispatch");
                    AssertEqual(0, codeIndex.StatusRequests.Count, "disabled indexing must not probe status");
                    AssertEqual(0, codeIndex.CacheRequests.Count, "disabled indexing must not probe context caches");
                    AssertEqual(0, codeIndex.BuildRequests.Count, "disabled indexing must not build context packs");
                    List<Mission> created = await testDb.Driver.Missions.EnumerateAsync().ConfigureAwait(false);
                    AssertEqual(1, created.Count, "dispatch should create the requested mission");
                }
            });

            await RunTest("An evaluation dispatch result reports the persisted evaluation flag; a production dispatch result reports false", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("evaluation-flag-vessel", "https://github.com/test/repo.git")
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId
                        }).ConfigureAwait(false);

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.CodeIndex.Enabled = false;
                    VoyageDispatchService service = new VoyageDispatchService(
                        testDb.Driver,
                        new RecordingAdmiralService(testDb.Driver),
                        null,
                        new RecordingCodeIndexService(),
                        null,
                        settings);
                    await SeedEligibleDispatchCaptainAsync(testDb, vessel, "Worker").ConfigureAwait(false);

                    foreach (bool isEvaluation in new[] { false, true })
                    {
                        string label = isEvaluation ? "evaluation" : "production";
                        SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                        {
                            Title = label + " dispatch",
                            VesselId = vessel.Id,
                            IsEvaluation = isEvaluation,
                            Missions = new List<MissionDescription>
                            {
                                new MissionDescription(label + " mission", "carries the voyage evaluation flag")
                            }
                        };

                        VoyageDispatchResult result = await service.DispatchAsync(request)
                            .WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);

                        AssertEqual(201, result.StatusCode, label + " dispatch succeeds");
                        Voyage? stored = await testDb.Driver.Voyages.ReadAsync(result.Voyage!.Id).ConfigureAwait(false);
                        AssertEqual(isEvaluation, stored!.IsEvaluation, label + " voyage is stored with its flag");
                        List<Mission> missions = await testDb.Driver.Missions.EnumerateByVoyageAsync(stored.Id).ConfigureAwait(false);
                        AssertTrue(missions.Count > 0 && missions.TrueForAll(m => m.IsEvaluation == isEvaluation),
                            label + " missions inherit the stored voyage flag");
                        AssertEqual(isEvaluation, result.Voyage!.IsEvaluation, label + " dispatch result reports the stored voyage flag");
                    }
                }
            });

            await RunTest("RestMapping_WithPerMissionFields_DispatchesCreatedMissionsWithFields", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("rest-dispatch-vessel", "https://github.com/test/repo.git")
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId
                        }).ConfigureAwait(false);

                    RecordingAdmiralService admiral = new RecordingAdmiralService(testDb.Driver);
                    RecordingCodeIndexService codeIndex = new RecordingCodeIndexService();
                    string goalPackPath = Path.Combine(Path.GetTempPath(), "rest-context-pack.md");
                    codeIndex.BuildResponse.PrestagedFiles.Add(new PrestagedFile(goalPackPath, "_briefing/context-pack.md"));

                    await SeedEligibleDispatchCaptainAsync(testDb, vessel, "Worker").ConfigureAwait(false);

                    VoyageRequest restRequest = new VoyageRequest
                    {
                        Title = "REST parity voyage",
                        Description = "verify REST maps every dispatch field",
                        VesselId = vessel.Id,
                        CodeContextMode = "force",
                        CodeContextTokenBudget = 1400,
                        CodeContextMaxResults = 4,
                        Missions = new List<MissionRequest>
                        {
                            new MissionRequest
                            {
                                Title = "REST worker",
                                Description = "carry fields",
                                PreferredModel = "high",
                                DependsOnMissionId = "msn_existing_0001",
                                CodeContextQuery = "custom REST query",
                                PrestagedFiles = new List<PrestagedFile>
                                {
                                    new PrestagedFile(Path.Combine(Path.GetTempPath(), "rest-input.txt"), "notes/input.txt")
                                },
                                SelectedPlaybooks = new List<SelectedPlaybook>
                                {
                                    new SelectedPlaybook
                                    {
                                        PlaybookId = "pbk_rest",
                                        DeliveryMode = PlaybookDeliveryModeEnum.AttachIntoWorktree
                                    }
                                }
                            }
                        },
                        SelectedPlaybooks = new List<SelectedPlaybook>
                        {
                            new SelectedPlaybook
                            {
                                PlaybookId = "pbk_voyage",
                                DeliveryMode = PlaybookDeliveryModeEnum.InstructionWithReference
                            }
                        }
                    };

                    SharedVoyageDispatchRequest dispatchRequest = VoyageRoutes.CreateDispatchRequest(restRequest);
                    VoyageDispatchService service = new VoyageDispatchService(
                        testDb.Driver,
                        admiral,
                        null,
                        codeIndex,
                        null,
                        null);

                    VoyageDispatchResult result = await service.DispatchAsync(dispatchRequest).ConfigureAwait(false);

                    AssertTrue(result.Succeeded, "REST dispatch service result should succeed");
                    AssertEqual(1, codeIndex.BuildRequests.Count, "REST dispatch should use code context orchestration");
                    AssertEqual("custom REST query", codeIndex.BuildRequests[0].Goal);
                    AssertEqual(1400, codeIndex.BuildRequests[0].TokenBudget);
                    AssertEqual(4, codeIndex.BuildRequests[0].MaxResults!.Value);
                    AssertEqual(0, codeIndex.CacheRequests.Count, "dispatch never reads the vessel baseline pack");

                    List<Mission> missions = await testDb.Driver.Missions.EnumerateByVoyageAsync(result.Voyage!.Id).ConfigureAwait(false);
                    AssertEqual(1, missions.Count, "One mission should be created");
                    Mission created = missions[0];
                    AssertEqual("high", created.PreferredModel);
                    AssertEqual("msn_existing_0001", created.DependsOnMissionId);
                    AssertNotNull(created.PrestagedFiles, "Prestaged files should survive REST mapping and context merge");
                    AssertEqual(2, created.PrestagedFiles!.Count);
                    AssertEqual("notes/input.txt", created.PrestagedFiles[0].DestPath);
                    AssertEqual("_briefing/context-pack.md", created.PrestagedFiles[1].DestPath);
                    AssertEqual(1, admiral.CreatedMissions[0].SelectedPlaybooks.Count);
                    AssertEqual("pbk_rest", admiral.CreatedMissions[0].SelectedPlaybooks[0].PlaybookId);
                }
            });

            await RunTest("RestMapping_NoMissions_UsesBareVoyagePath", () =>
            {
                VoyageRequest request = new VoyageRequest
                {
                    Title = "Bare",
                    Description = "No missions",
                    VesselId = "vsl_any",
                    Missions = new List<MissionRequest>()
                };

                AssertTrue(VoyageRoutes.ShouldCreateBareVoyage(request),
                    "REST requests without missions must keep the existing bare-voyage path");
                return Task.CompletedTask;
            });

            await RunTest("McpDispatch_ExposesAndEchoesMissionStartRef", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("start-ref-schema", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    RecordingAdmiralService admiral = new RecordingAdmiralService(testDb.Driver);
                    await SeedEligibleDispatchCaptainAsync(testDb, vessel, "Worker").ConfigureAwait(false);
                    Func<JsonElement?, Task<object>>? handler = null;
                    string schema = String.Empty;
                    McpVoyageTools.Register((name, _, input, action) =>
                    {
                        if (name != "armada_dispatch") return;
                        schema = JsonSerializer.Serialize(input);
                        handler = McpTestCaller.Wrap(action);
                    }, testDb.Driver, admiral);
                    AssertContains("startFromRef", schema);
                    const string start = "abcdef0123456789abcdef0123456789abcdef01";
                    object response = await handler!(JsonSerializer.SerializeToElement(new
                    {
                        title = "Explicit start", vesselId = vessel.Id, codeContextMode = "off",
                        missions = new[] { new { title = "Continue", description = "Continue accepted work", startFromRef = start } }
                    })).ConfigureAwait(false);
                    AssertEqual(start, admiral.CreatedMissions.Single().StartFromRef);
                    AssertContains(start, JsonSerializer.Serialize(response));
                    AssertContains(admiral.CreatedMissions.Single().Id, JsonSerializer.Serialize(response));
                }
            });

            await RunTest("McpDispatch_StandardRequest_StillCreatesVoyageThroughSharedService", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("mcp-dispatch-vessel", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    await SeedEligibleDispatchCaptainAsync(testDb, vessel, "Worker").ConfigureAwait(false);

                    RecordingAdmiralService admiral = new RecordingAdmiralService(testDb.Driver);

                    Func<JsonElement?, Task<object>>? dispatchHandler = null;
                    McpVoyageTools.Register(
                        (name, _, _, handler) => { if (name == "armada_dispatch") dispatchHandler = McpTestCaller.Wrap(handler); },
                        testDb.Driver,
                        admiral);

                    AssertNotNull(dispatchHandler, "armada_dispatch handler must be registered");

                    JsonElement args = JsonSerializer.SerializeToElement(new
                    {
                        title = "MCP regression voyage",
                        description = "delegate regression",
                        vesselId = vessel.Id,
                        codeContextMode = "off",
                        missions = new object[]
                        {
                            new { title = "Task A", description = "Do A" }
                        }
                    });

                    object response = await dispatchHandler!(args).ConfigureAwait(false);
                    string responseJson = JsonSerializer.Serialize(response);

                    AssertFalse(responseJson.Contains("\"Error\""), "MCP dispatch should not return an error: " + responseJson);
                    AssertTrue(admiral.DispatchVoyageCalled, "MCP standard dispatch should still call voyage dispatch");
                    AssertEqual(1, admiral.CreatedMissions.Count, "MCP standard dispatch should create one mission through the shared path");
                }
            });

            await RunTest("Parity_RestMappingAndMcpHandler_CreateFieldIdenticalMissions", async () =>
            {
                // Drive the SAME logical voyage through both real entry points -- the REST
                // mapping (VoyageRoutes.CreateDispatchRequest -> VoyageDispatchService) and the
                // registered MCP armada_dispatch handler -- against isolated databases, then
                // assert every per-mission dispatch field lands identically. This is the core
                // parity guarantee: REST and MCP must produce the same missions.
                using (TestDatabase restDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                using (TestDatabase mcpDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel restVessel = await restDb.Driver.Vessels.CreateAsync(
                        new Vessel("parity-rest-vessel", "https://github.com/test/repo.git")
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId
                        }).ConfigureAwait(false);
                    Vessel mcpVessel = await mcpDb.Driver.Vessels.CreateAsync(
                        new Vessel("parity-mcp-vessel", "https://github.com/test/repo.git")
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId
                        }).ConfigureAwait(false);
                    await SeedEligibleDispatchCaptainAsync(restDb, restVessel, "Worker").ConfigureAwait(false);
                    await SeedEligibleDispatchCaptainAsync(mcpDb, mcpVessel, "Worker").ConfigureAwait(false);

                    // The MCP caller's dependency is read in its scope, so the named dependency must exist there.
                    await mcpDb.Driver.Missions.CreateAsync(new Mission("existing dependency", "dependency")
                    {
                        Id = "msn_existing_0001",
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId
                    }).ConfigureAwait(false);

                    string prestagedSource = Path.Combine(Path.GetTempPath(), "parity-input.txt");

                    // --- REST entry point ---
                    VoyageRequest restRequest = new VoyageRequest
                    {
                        Title = "Parity voyage",
                        Description = "same logical request through both paths",
                        VesselId = restVessel.Id,
                        CodeContextMode = "off",
                        SelectedPlaybooks = new List<SelectedPlaybook>
                        {
                            new SelectedPlaybook { PlaybookId = "pbk_voyage", DeliveryMode = PlaybookDeliveryModeEnum.InstructionWithReference }
                        },
                        Missions = new List<MissionRequest>
                        {
                            new MissionRequest
                            {
                                Title = "alpha",
                                Description = "first task",
                                PreferredModel = "high",
                                PrestagedFiles = new List<PrestagedFile> { new PrestagedFile(prestagedSource, "notes/alpha.txt") },
                                SelectedPlaybooks = new List<SelectedPlaybook>
                                {
                                    new SelectedPlaybook { PlaybookId = "pbk_alpha", DeliveryMode = PlaybookDeliveryModeEnum.AttachIntoWorktree }
                                }
                            },
                            new MissionRequest
                            {
                                Title = "beta",
                                Description = "second task",
                                PreferredModel = "low",
                                DependsOnMissionId = "msn_existing_0001"
                            }
                        }
                    };

                    RecordingAdmiralService restAdmiral = new RecordingAdmiralService(restDb.Driver);
                    VoyageDispatchService restService = new VoyageDispatchService(restDb.Driver, restAdmiral, null, null, null, null);
                    VoyageDispatchResult restResult = await restService
                        .DispatchAsync(VoyageRoutes.CreateDispatchRequest(restRequest)).ConfigureAwait(false);
                    AssertTrue(restResult.Succeeded, "REST parity dispatch should succeed");

                    // --- MCP entry point ---
                    RecordingAdmiralService mcpAdmiral = new RecordingAdmiralService(mcpDb.Driver);
                    Func<JsonElement?, Task<object>>? dispatchHandler = null;
                    McpVoyageTools.Register(
                        (name, _, _, handler) => { if (name == "armada_dispatch") dispatchHandler = McpTestCaller.Wrap(handler); },
                        mcpDb.Driver,
                        mcpAdmiral);
                    AssertNotNull(dispatchHandler, "armada_dispatch handler must be registered");

                    JsonElement mcpArgs = JsonSerializer.SerializeToElement(new
                    {
                        title = "Parity voyage",
                        description = "same logical request through both paths",
                        vesselId = mcpVessel.Id,
                        codeContextMode = "off",
                        selectedPlaybooks = new object[]
                        {
                            new { playbookId = "pbk_voyage", deliveryMode = "InstructionWithReference" }
                        },
                        missions = new object[]
                        {
                            new
                            {
                                title = "alpha",
                                description = "first task",
                                preferredModel = "high",
                                prestagedFiles = new object[]
                                {
                                    new { sourcePath = prestagedSource, destPath = "notes/alpha.txt" }
                                },
                                selectedPlaybooks = new object[]
                                {
                                    new { playbookId = "pbk_alpha", deliveryMode = "AttachIntoWorktree" }
                                }
                            },
                            new
                            {
                                title = "beta",
                                description = "second task",
                                preferredModel = "low",
                                dependsOnMissionId = "msn_existing_0001"
                            }
                        }
                    });

                    object mcpResponse = await dispatchHandler!(mcpArgs).ConfigureAwait(false);
                    AssertFalse(JsonSerializer.Serialize(mcpResponse).Contains("\"Error\""), "MCP parity dispatch should not error");

                    AssertMissionParity(restAdmiral.CreatedMissions, mcpAdmiral.CreatedMissions);
                }
            });

            await RunTest("Parity_CaptainAssignments_PersistOnVoyageAndRouteLaterPersonaMissions", async () =>
            {
                // Both entry points must store the requested per-persona captain overrides on the
                // voyage row, and assignment must read that stored row: a Worker mission created on
                // the voyage later (a fan-out mission) goes to the preferred captain, not the other
                // idle Worker captain, and takes the requested fallback tier.
                using (TestDatabase restDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                using (TestDatabase mcpDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ArmadaSettings restSettings = CreateRoutingSettings();
                    ArmadaSettings mcpSettings = CreateRoutingSettings();
                    Vessel restVessel = await CreateRoutingVesselAsync(restDb, restSettings, "override-rest-vessel").ConfigureAwait(false);
                    Vessel mcpVessel = await CreateRoutingVesselAsync(mcpDb, mcpSettings, "override-mcp-vessel").ConfigureAwait(false);
                    Captain restPreferred = await CreateOverrideCaptainsAsync(restDb).ConfigureAwait(false);
                    Captain mcpPreferred = await CreateOverrideCaptainsAsync(mcpDb).ConfigureAwait(false);

                    VoyageRequest restRequest = new VoyageRequest
                    {
                        Title = "Override voyage",
                        Description = "captain assignments through REST",
                        VesselId = restVessel.Id,
                        CodeContextMode = "off",
                        Missions = new List<MissionRequest> { new MissionRequest { Title = "alpha", Description = "first task" } },
                        CaptainAssignments = new List<CaptainAssignmentOverride>
                        {
                            new CaptainAssignmentOverride("Worker", restPreferred.Id, CaptainTierEnum.Premium)
                        }
                    };
                    VoyageDispatchService restService = new VoyageDispatchService(
                        restDb.Driver, new RecordingAdmiralService(restDb.Driver), null, null, null, null);
                    VoyageDispatchResult restResult = await restService
                        .DispatchAsync(VoyageRoutes.CreateDispatchRequest(restRequest)).ConfigureAwait(false);
                    AssertTrue(restResult.Succeeded, "REST dispatch with captain assignments should succeed");

                    RecordingAdmiralService mcpAdmiral = new RecordingAdmiralService(mcpDb.Driver);
                    Func<JsonElement?, Task<object>>? dispatchHandler = null;
                    string dispatchSchema = String.Empty;
                    McpVoyageTools.Register(
                        (name, _, input, handler) =>
                        {
                            if (name != "armada_dispatch") return;
                            dispatchSchema = JsonSerializer.Serialize(input);
                            dispatchHandler = McpTestCaller.Wrap(handler);
                        },
                        mcpDb.Driver,
                        mcpAdmiral);
                    AssertNotNull(dispatchHandler, "armada_dispatch handler must be registered");
                    AssertContains("captainAssignments", dispatchSchema, "the MCP dispatch schema must declare captainAssignments, or no operator can send it");
                    object mcpResponse = await dispatchHandler!(JsonSerializer.SerializeToElement(new
                    {
                        title = "Override voyage",
                        description = "captain assignments through MCP",
                        vesselId = mcpVessel.Id,
                        codeContextMode = "off",
                        missions = new object[] { new { title = "alpha", description = "first task" } },
                        captainAssignments = new object[]
                        {
                            new { persona = "Worker", captainId = mcpPreferred.Id, fallbackTier = "Premium" }
                        }
                    })).ConfigureAwait(false);
                    AssertFalse(JsonSerializer.Serialize(mcpResponse).Contains("\"Error\""),
                        "MCP dispatch with captain assignments should not error: " + JsonSerializer.Serialize(mcpResponse));

                    await AssertStoredOverrideRoutesWorkerAsync(restDb, restSettings, restVessel,
                        restResult.Voyage!.Id, restPreferred, "REST").ConfigureAwait(false);
                    string mcpVoyageId = mcpAdmiral.CreatedMissions.Single().VoyageId!;
                    await AssertStoredOverrideRoutesWorkerAsync(mcpDb, mcpSettings, mcpVessel,
                        mcpVoyageId, mcpPreferred, "MCP").ConfigureAwait(false);
                }
            });

            await RunTest("Parity_CaptainAssignments_WebSocketCreateVoyageStoresAndRoutesLikeRest", async () =>
            {
                // The WebSocket create_voyage command reaches the same shared dispatch service as REST
                // and MCP, so a per-persona captain override sent over WebSocket is stored on the voyage
                // and routes a later Worker mission to the preferred captain.
                using (TestDatabase wsDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ArmadaSettings wsSettings = CreateRoutingSettings();
                    Vessel wsVessel = await CreateRoutingVesselAsync(wsDb, wsSettings, "override-ws-vessel").ConfigureAwait(false);
                    Captain wsPreferred = await CreateOverrideCaptainsAsync(wsDb).ConfigureAwait(false);

                    Armada.Server.WebSocket.WebSocketCommandHandler handler = new Armada.Server.WebSocket.WebSocketCommandHandler(
                        new RecordingAdmiralService(wsDb.Driver), wsDb.Driver, null!, null, null, null,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, _ => { }, _ => { });
                    string rawBody = JsonSerializer.Serialize(new
                    {
                        Route = "command",
                        action = "create_voyage",
                        data = new
                        {
                            title = "Override voyage",
                            description = "captain assignments through WebSocket",
                            vesselId = wsVessel.Id,
                            codeContextMode = "off",
                            missions = new object[] { new { title = "alpha", description = "first task" } },
                            captainAssignments = new object[]
                            {
                                new { persona = "Worker", captainId = wsPreferred.Id, fallbackTier = "Premium" }
                            }
                        }
                    });
                    string response = JsonSerializer.Serialize(await handler.HandleCommandAsync(
                        "create_voyage",
                        new Armada.Server.WebSocket.WebSocketCommand { Action = "create_voyage" },
                        rawBody,
                        McpTestCaller.Operator).ConfigureAwait(false));
                    AssertContains("command.result", response, "WebSocket dispatch with captain assignments should succeed: " + response);

                    List<Voyage> voyages = await wsDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false);
                    AssertEqual(1, voyages.Count, "the WebSocket command creates one voyage");
                    await AssertStoredOverrideRoutesWorkerAsync(wsDb, wsSettings, wsVessel,
                        voyages[0].Id, wsPreferred, "WebSocket").ConfigureAwait(false);
                }
            });

            foreach (bool useAlias in new[] { false, true })
            {
                string pathLabel = useAlias ? "alias dispatch" : "dispatch";
                await RunTest("A captain assignment on a pipeline dispatch assigns the root Worker stage to the named captain (" + pathLabel + ")", async () =>
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        OverrideDispatchHarness harness = await OverrideDispatchHarness.CreateAsync(testDb).ConfigureAwait(false);
                        Captain named = await harness.CreateNamedCaptainAsync("[\"Worker\", \"Recorder\", \"Linter\"]").ConfigureAwait(false);
                        Pipeline pipeline = await harness.CreatePipelineAsync("OverrideWorkerJudge", "Worker", "Judge").ConfigureAwait(false);
                        await SeedEligibleDispatchCaptainAsync(testDb, harness.Vessel, "Judge").ConfigureAwait(false);
                        List<CaptainAssignmentOverride> assignments = new List<CaptainAssignmentOverride>
                        {
                            new CaptainAssignmentOverride("Worker", named.Id, null)
                        };

                        VoyageDispatchResult result = await harness.DispatchAsync(pipeline, assignments, useAlias).ConfigureAwait(false);
                        AssertTrue(result.Succeeded, "dispatch with a captain assignment should succeed");

                        List<Mission> missions = await WaitForVoyageMissionsAsync(testDb.Driver, result.Voyage!.Id, 2).ConfigureAwait(false);
                        Mission root = missions.Single(m => m.Persona == "Worker");
                        Mission assigned = await harness.WaitForCaptainAsync(root.Id).ConfigureAwait(false);
                        AssertEqual(named.Id, assigned.RequestedCaptainId,
                            "the root Worker stage must carry the named captain before its first assignment");
                        AssertEqual(named.Id, assigned.CaptainId,
                            "the root Worker stage must be assigned to the named captain, not the competing Worker captain");

                        ObjectiveDispatchPreview preview = await harness.PreviewAsync(pipeline, assignments).ConfigureAwait(false);
                        AssertFalse(preview.Issues.Any(issue => issue.Code == "assigned_captain_ineligible"),
                            "the dispatch preview agrees the named captain is eligible for the Worker role");
                        AssertTrue(preview.RequiredRoles.Any(role => role.Persona == "Worker"
                            && role.EligibleConfiguredCaptainIds.Contains(named.Id)),
                            "the dispatch preview names the same captain for the Worker role");
                    }
                });
            }

            foreach (bool useAlias in new[] { false, true })
            {
                string pathLabel = useAlias ? "alias dispatch" : "dispatch";
                await RunTest("Each mission description of a pipeline dispatch carries its own stage chain identity (" + pathLabel + ")", async () =>
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        OverrideDispatchHarness harness = await OverrideDispatchHarness.CreateAsync(testDb).ConfigureAwait(false);
                        Pipeline pipeline = await harness.CreatePipelineAsync("ChainIdentityWorkerJudge", "Worker", "Judge").ConfigureAwait(false);
                        await SeedEligibleDispatchCaptainAsync(testDb, harness.Vessel, "Judge").ConfigureAwait(false);

                        List<MissionDescription> descriptions = new List<MissionDescription>
                        {
                            new MissionDescription("Alpha change", "Change alpha"),
                            new MissionDescription("Beta change", "Change beta")
                        };
                        if (useAlias)
                        {
                            descriptions[0].Alias = "alpha";
                            descriptions[1].Alias = "beta";
                        }

                        VoyageDispatchResult result = await harness.Service.DispatchAsync(new SharedVoyageDispatchRequest
                        {
                            Title = "Chain identity voyage",
                            VesselId = harness.Vessel.Id,
                            PipelineId = pipeline.Id,
                            CodeContextMode = "off",
                            Missions = descriptions
                        }).ConfigureAwait(false);
                        AssertTrue(result.Succeeded, "dispatch should succeed: " + System.Text.Json.JsonSerializer.Serialize(result.Value));

                        List<Mission> missions = await WaitForVoyageMissionsAsync(testDb.Driver, result.Voyage!.Id, 4).ConfigureAwait(false);
                        List<Mission> alpha = missions.Where(m => m.Title.EndsWith("Alpha change", StringComparison.Ordinal)).ToList();
                        List<Mission> beta = missions.Where(m => m.Title.EndsWith("Beta change", StringComparison.Ordinal)).ToList();
                        AssertEqual(2, alpha.Count, "alpha expands into two stages");
                        AssertEqual(2, beta.Count, "beta expands into two stages");

                        string? alphaChain = alpha[0].StageChainId;
                        string? betaChain = beta[0].StageChainId;
                        AssertFalse(String.IsNullOrEmpty(alphaChain), "every expanded stage carries a chain identity");
                        AssertFalse(String.IsNullOrEmpty(betaChain), "every expanded stage carries a chain identity");
                        AssertTrue(alpha.All(m => m.StageChainId == alphaChain), "stages of one description share its chain identity");
                        AssertTrue(beta.All(m => m.StageChainId == betaChain), "stages of one description share its chain identity");
                        AssertTrue(alphaChain != betaChain, "two descriptions never share a chain identity");
                    }
                });
            }

            await RunTest("A captain assignment on a single-stage Worker pipeline stamps the persona and assigns the named captain", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    OverrideDispatchHarness harness = await OverrideDispatchHarness.CreateAsync(testDb).ConfigureAwait(false);
                    Captain named = await harness.CreateNamedCaptainAsync("[\"Worker\", \"Recorder\", \"Linter\"]").ConfigureAwait(false);
                    Pipeline pipeline = await harness.CreatePipelineAsync("OverrideWorkerOnly", "Worker").ConfigureAwait(false);
                    List<CaptainAssignmentOverride> assignments = new List<CaptainAssignmentOverride>
                    {
                        new CaptainAssignmentOverride("Worker", named.Id, null)
                    };

                    VoyageDispatchResult result = await harness.DispatchAsync(pipeline, assignments, false).ConfigureAwait(false);
                    AssertTrue(result.Succeeded, "single-stage dispatch with a captain assignment should succeed");

                    List<Mission> missions = await WaitForVoyageMissionsAsync(testDb.Driver, result.Voyage!.Id, 1).ConfigureAwait(false);
                    AssertEqual(1, missions.Count, "a single-stage pipeline creates one mission");
                    AssertEqual("Worker", missions[0].Persona, "a single-stage pipeline dispatch stamps its stage persona on the mission");
                    Mission assigned = await harness.WaitForCaptainAsync(missions[0].Id).ConfigureAwait(false);
                    AssertEqual(named.Id, assigned.RequestedCaptainId,
                        "the single Worker stage must carry the named captain before its first assignment");
                    AssertEqual(named.Id, assigned.CaptainId,
                        "the single Worker stage must be assigned to the named captain");

                    ObjectiveDispatchPreview preview = await harness.PreviewAsync(pipeline, assignments).ConfigureAwait(false);
                    AssertTrue(preview.RequiredRoles.Any(role => role.Persona == "Worker"
                        && role.EligibleConfiguredCaptainIds.Contains(named.Id)),
                        "the dispatch preview reads the single stage as the Worker role with the same captain");
                }
            });

            // A named captain whose persona allow-list excludes the stage it is named for can never take that
            // stage, so dispatch refuses the assignment by name and creates nothing, on every dispatch shape, and
            // the dispatch preview reports the same rule for the same request.
            foreach ((string label, string[]? stages, string persona, bool useAlias) shape in new (string, string[]?, string, bool)[]
            {
                ("WorkerOnly, no pipeline", null, "Worker", false),
                ("Worker and Judge pipeline", new[] { "Worker", "Judge" }, "Worker", false),
                ("Worker and Judge pipeline, alias dispatch", new[] { "Worker", "Judge" }, "Worker", true),
                ("Worker and Judge pipeline, wildcard assignment", new[] { "Worker", "Judge" }, "*", false)
            })
            {
                await RunTest("A captain assignment whose captain's allow-list excludes the persona is refused by name (" + shape.label + ")", async () =>
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        OverrideDispatchHarness harness = await OverrideDispatchHarness.CreateAsync(testDb).ConfigureAwait(false);
                        Captain ineligible = await harness.CreateNamedCaptainAsync("[\"Judge\"]").ConfigureAwait(false);
                        Pipeline? pipeline = shape.stages == null
                            ? null
                            : await harness.CreatePipelineAsync("OverrideIneligible", shape.stages).ConfigureAwait(false);
                        List<CaptainAssignmentOverride> assignments = new List<CaptainAssignmentOverride>
                        {
                            new CaptainAssignmentOverride(shape.persona, ineligible.Id, null)
                        };

                        VoyageDispatchResult result = await harness.DispatchAsync(pipeline, assignments, shape.useAlias).ConfigureAwait(false);
                        string body = JsonSerializer.Serialize(result.Value);
                        AssertFalse(result.Succeeded, "dispatch naming a captain that cannot run the Worker role must be refused: " + body);
                        AssertContains("\"Code\":\"captain_persona_not_allowed\"", body, "the refusal names its code");
                        AssertContains(ineligible.Id, body, "the refusal names the captain");
                        AssertContains("\"Persona\":\"Worker\"", body, "the refusal names the persona");
                        AssertEqual(0, (await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count, "a refused dispatch creates no voyage");
                        AssertEqual(0, (await testDb.Driver.Missions.EnumerateAsync().ConfigureAwait(false)).Count, "a refused dispatch creates no mission");

                        ObjectiveDispatchPreview preview = await harness.PreviewAsync(pipeline, assignments).ConfigureAwait(false);
                        ObjectiveDispatchPreviewIssue? previewIssue = preview.Issues.FirstOrDefault(issue => issue.Code == "assigned_captain_ineligible");
                        AssertNotNull(previewIssue, "the dispatch preview blocks the same captain assignment");
                        AssertEqual(ReadinessSeverityEnum.Error, previewIssue!.Severity, "the preview reports it as blocking");
                        AssertContains("captain_persona_not_allowed", previewIssue.Message, "the preview names the same rule as the refusal");
                    }
                });
            }

            await RunTest("MCP armada_dispatch refuses a captain assignment whose captain's allow-list excludes the persona before accepting a job", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    OverrideDispatchHarness harness = await OverrideDispatchHarness.CreateAsync(testDb).ConfigureAwait(false);
                    Captain ineligible = await harness.CreateNamedCaptainAsync("[\"Judge\"]").ConfigureAwait(false);
                    RecordingAdmiralService admiral = new RecordingAdmiralService(testDb.Driver);
                    Func<JsonElement?, Task<object>>? dispatchHandler = null;
                    McpVoyageTools.Register(
                        (name, _, _, handler) =>
                        {
                            if (name == "armada_dispatch") dispatchHandler = McpTestCaller.Wrap(handler);
                        },
                        testDb.Driver,
                        admiral);
                    AssertNotNull(dispatchHandler, "armada_dispatch handler must be registered");

                    string response = JsonSerializer.Serialize(await dispatchHandler!(JsonSerializer.SerializeToElement(new
                    {
                        title = "Override voyage",
                        description = "an ineligible captain assignment through MCP",
                        vesselId = harness.Vessel.Id,
                        codeContextMode = "off",
                        missions = new object[] { new { title = "alpha", description = "first task" } },
                        captainAssignments = new object[] { new { persona = "Worker", captainId = ineligible.Id } }
                    })).ConfigureAwait(false));

                    AssertContains("captain_persona_not_allowed", response, "MCP dispatch refuses by the named code: " + response);
                    AssertContains(ineligible.Id, response, "MCP refusal names the captain");
                    AssertEqual(0, admiral.CreatedMissions.Count, "no mission is created for a refused dispatch");
                    AssertEqual(0, (await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count, "no voyage is created for a refused dispatch");
                }
            });

            await RunTest("WebSocketCreateVoyage_ObjectiveWithoutMissions_IsRefusedByNameAndWritesNothing", async () =>
            {
                using (TestDatabase wsDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Armada.Server.WebSocket.WebSocketCommandHandler handler = new Armada.Server.WebSocket.WebSocketCommandHandler(
                        new RecordingAdmiralService(wsDb.Driver), wsDb.Driver, null!, null, null, null,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, _ => { }, _ => { });
                    string rawBody = JsonSerializer.Serialize(new
                    {
                        Route = "command",
                        action = "create_voyage",
                        data = new { title = "bare with objective", objectiveId = "obj_example" }
                    });
                    string response = JsonSerializer.Serialize(await handler.HandleCommandAsync(
                        "create_voyage",
                        new Armada.Server.WebSocket.WebSocketCommand { Action = "create_voyage" },
                        rawBody,
                        McpTestCaller.Operator).ConfigureAwait(false));

                    AssertContains("command.error", response, "an objective on a bare voyage is refused");
                    AssertContains("objective_requires_dispatch", response, "the refusal names its code");
                    List<Voyage> voyages = await wsDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false);
                    AssertEqual(0, voyages.Count, "a refused create writes no voyage");
                }
            });

            await RunTest("Parity_InvalidVessel_RestMappingAndMcpHandler_ReturnIdenticalErrorPayload", async () =>
            {
                // A request both entry points reject (missing vessel) must yield the byte-identical
                // error payload, since both serialize the same shared-service result value.
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    VoyageRequest restRequest = new VoyageRequest
                    {
                        Title = "missing vessel voyage",
                        Description = "no such vessel",
                        VesselId = "vsl_does_not_exist",
                        Missions = new List<MissionRequest> { new MissionRequest { Title = "t", Description = "d" } }
                    };

                    RecordingAdmiralService restAdmiral = new RecordingAdmiralService(testDb.Driver);
                    VoyageDispatchService restService = new VoyageDispatchService(testDb.Driver, restAdmiral, null, null, null, null);
                    VoyageDispatchResult restResult = await restService
                        .DispatchAsync(VoyageRoutes.CreateDispatchRequest(restRequest)).ConfigureAwait(false);
                    AssertFalse(restResult.Succeeded, "REST dispatch to a missing vessel should fail");
                    AssertEqual(404, restResult.StatusCode, "missing vessel should map to 404");

                    RecordingAdmiralService mcpAdmiral = new RecordingAdmiralService(testDb.Driver);
                    Func<JsonElement?, Task<object>>? dispatchHandler = null;
                    McpVoyageTools.Register(
                        (name, _, _, handler) => { if (name == "armada_dispatch") dispatchHandler = McpTestCaller.Wrap(handler); },
                        testDb.Driver,
                        mcpAdmiral);
                    AssertNotNull(dispatchHandler, "armada_dispatch handler must be registered");

                    JsonElement mcpArgs = JsonSerializer.SerializeToElement(new
                    {
                        title = "missing vessel voyage",
                        description = "no such vessel",
                        vesselId = "vsl_does_not_exist",
                        missions = new object[] { new { title = "t", description = "d" } }
                    });
                    object mcpResponse = await dispatchHandler!(mcpArgs).ConfigureAwait(false);

                    AssertEqual(
                        JsonSerializer.Serialize(restResult.Value),
                        JsonSerializer.Serialize(mcpResponse),
                        "REST and MCP must return identical error payloads for a missing vessel");
                    AssertEqual(0, mcpAdmiral.CreatedMissions.Count, "no missions should be created on a rejected dispatch");
                }
            });

            await RunTest("Validation_MissingTitle_Returns400BeforeTouchingDatabase", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "   ",
                        VesselId = "vsl_unread",
                        Missions = new List<MissionDescription> { new MissionDescription("t", "d") }
                    };
                    VoyageDispatchResult result = await NewService(testDb).DispatchAsync(request).ConfigureAwait(false);

                    AssertFalse(result.Succeeded, "whitespace title must be rejected");
                    AssertEqual(400, result.StatusCode);
                    AssertContains("missing_title", JsonSerializer.Serialize(result.Value));
                }
            });

            await RunTest("Validation_MissionMissingDescription_Returns400", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "valid",
                        VesselId = "vsl_unread",
                        Missions = new List<MissionDescription> { new MissionDescription("has title", "  ") }
                    };
                    VoyageDispatchResult result = await NewService(testDb).DispatchAsync(request).ConfigureAwait(false);

                    AssertFalse(result.Succeeded, "mission without a description must be rejected");
                    AssertEqual(400, result.StatusCode);
                    AssertContains("missing_mission_description", JsonSerializer.Serialize(result.Value));
                }
            });

            await RunTest("Validation_VesselNotFound_Returns404", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "valid",
                        VesselId = "vsl_ghost",
                        Missions = new List<MissionDescription> { new MissionDescription("t", "d") }
                    };
                    VoyageDispatchResult result = await NewService(testDb).DispatchAsync(request).ConfigureAwait(false);

                    AssertEqual(404, result.StatusCode);
                    AssertContains("vessel_not_found", JsonSerializer.Serialize(result.Value));
                }
            });

            await RunTest("Validation_InvalidCodeContextMode_Returns400", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("ctx-mode-vessel", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "valid",
                        VesselId = vessel.Id,
                        CodeContextMode = "banana",
                        Missions = new List<MissionDescription> { new MissionDescription("t", "d") }
                    };
                    VoyageDispatchResult result = await NewService(testDb).DispatchAsync(request).ConfigureAwait(false);

                    AssertEqual(400, result.StatusCode);
                    AssertContains("invalid codeContextMode", JsonSerializer.Serialize(result.Value));
                }
            });

            await RunTest("Validation_ForceCodeContext_WithoutIndexService_Returns400", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("force-ctx-vessel", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "valid",
                        VesselId = vessel.Id,
                        CodeContextMode = "force",
                        Missions = new List<MissionDescription> { new MissionDescription("t", "d") }
                    };
                    // No code index service supplied -> force cannot be satisfied.
                    VoyageDispatchResult result = await NewService(testDb).DispatchAsync(request).ConfigureAwait(false);

                    AssertEqual(400, result.StatusCode);
                    AssertContains("code index service is unavailable", JsonSerializer.Serialize(result.Value));
                }
            });

            await RunTest("Validation_PipelineNameNotFound_Returns400", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("pipeline-vessel", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "valid",
                        VesselId = vessel.Id,
                        CodeContextMode = "off",
                        Pipeline = "no-such-pipeline",
                        Missions = new List<MissionDescription> { new MissionDescription("t", "d") }
                    };
                    VoyageDispatchResult result = await NewService(testDb).DispatchAsync(request).ConfigureAwait(false);

                    AssertEqual(400, result.StatusCode);
                    AssertContains("pipeline_not_found", JsonSerializer.Serialize(result.Value));
                }
            });

            await RunTest("Validation_InactivePipeline_RefusedByNameFromEverySourceWithoutFallback", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    OverrideDispatchHarness harness = await OverrideDispatchHarness.CreateAsync(testDb).ConfigureAwait(false);
                    Pipeline retired = await harness.CreatePipelineAsync("RetiredExample", "Worker", "Judge").ConfigureAwait(false);
                    retired.Active = false;
                    retired = await testDb.Driver.Pipelines.UpdateAsync(retired).ConfigureAwait(false);
                    Pipeline active = await harness.CreatePipelineAsync("ActiveExample", "Worker", "Judge").ConfigureAwait(false);

                    // Requested by name.
                    VoyageDispatchResult requested = await harness.Service.DispatchAsync(InactivePipelineRequest(harness.Vessel.Id, "RetiredExample")).ConfigureAwait(false);
                    string requestedBody = JsonSerializer.Serialize(requested.Value);
                    AssertEqual(400, requested.StatusCode);
                    AssertContains("pipeline_inactive", requestedBody);
                    AssertContains("requested pipeline", requestedBody);
                    AssertContains(retired.Id, requestedBody);

                    // Inherited from the vessel default, while the fleet default is active: no fall-through.
                    Fleet fleet = await testDb.Driver.Fleets.CreateAsync(new Fleet("inactive-pipeline-fleet")
                    {
                        TenantId = Constants.DefaultTenantId,
                        DefaultPipelineId = active.Id
                    }).ConfigureAwait(false);
                    Vessel vessel = harness.Vessel;
                    vessel.FleetId = fleet.Id;
                    vessel.DefaultPipelineId = retired.Id;
                    vessel = await testDb.Driver.Vessels.UpdateAsync(vessel).ConfigureAwait(false);
                    VoyageDispatchResult vesselDefault = await harness.Service.DispatchAsync(InactivePipelineRequest(vessel.Id, null)).ConfigureAwait(false);
                    string vesselBody = JsonSerializer.Serialize(vesselDefault.Value);
                    AssertEqual(400, vesselDefault.StatusCode);
                    AssertContains("pipeline_inactive", vesselBody);
                    AssertContains("vessel default pipeline", vesselBody);

                    // Inherited from the fleet default.
                    vessel.DefaultPipelineId = null;
                    vessel = await testDb.Driver.Vessels.UpdateAsync(vessel).ConfigureAwait(false);
                    fleet.DefaultPipelineId = retired.Id;
                    await testDb.Driver.Fleets.UpdateAsync(fleet).ConfigureAwait(false);
                    VoyageDispatchResult fleetDefault = await harness.Service.DispatchAsync(InactivePipelineRequest(vessel.Id, null)).ConfigureAwait(false);
                    string fleetBody = JsonSerializer.Serialize(fleetDefault.Value);
                    AssertEqual(400, fleetDefault.StatusCode);
                    AssertContains("pipeline_inactive", fleetBody);
                    AssertContains("fleet default pipeline", fleetBody);

                    // No refusal created a voyage.
                    AssertEqual(0, (await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count);

                    // Reactivated, the same dispatch is no longer refused for the pipeline.
                    retired.Active = true;
                    await testDb.Driver.Pipelines.UpdateAsync(retired).ConfigureAwait(false);
                    VoyageDispatchResult reactivated = await harness.Service.DispatchAsync(InactivePipelineRequest(vessel.Id, null)).ConfigureAwait(false);
                    AssertFalse(JsonSerializer.Serialize(reactivated.Value).Contains("pipeline_inactive", StringComparison.Ordinal),
                        "a reactivated pipeline is not refused");
                }
            });

            await RunTest("Validation_ObjectiveIdWithoutObjectiveService_Returns400", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("objective-vessel", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "valid",
                        VesselId = vessel.Id,
                        CodeContextMode = "off",
                        ObjectiveId = "obj_orphan",
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        Missions = new List<MissionDescription> { new MissionDescription("t", "d") }
                    };
                    // Service constructed without an ObjectiveService -> link cannot be honored.
                    VoyageDispatchResult result = await NewService(testDb).DispatchAsync(request).ConfigureAwait(false);

                    AssertEqual(400, result.StatusCode);
                    AssertContains("Objective service unavailable", JsonSerializer.Serialize(result.Value));
                }
            });

            await RunTest("Validation_MissionTitleWithStagePersonaPrefix_Returns400", async () =>
            {
                // A dispatch whose mission title already carries a "[<persona>] " tag is a prior
                // run's materialized STAGE mission resubmitted as a task. The pipeline prepends the
                // persona itself, so expanding it multiplies the work by the stage count (3 -> 9 ->
                // 27). Validation must reject it before any voyage row exists.
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("persona-prefix-vessel", "https://github.com/test/repo.git")
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId
                        }).ConfigureAwait(false);

                    // Every persona spelling the pipeline prepends is rejected as a task title.
                    List<string> taggedTitles = new List<string>
                    {
                        "[Worker] Fix the queue naming",
                        "[Worker] [Worker] Fix the queue naming",
                        "[TestEngineer] Fix the queue naming",
                        "[Test Engineer] Fix the queue naming",
                        "[Judge] Fix the queue naming",
                        "[Architect] Fix the queue naming",
                        "[Product Manager] Fix the queue naming"
                    };
                    foreach (string tagged in taggedTitles)
                    {
                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                        {
                            Title = "persona-prefix voyage",
                            VesselId = vessel.Id,
                            CodeContextMode = "off",
                            Missions = new List<MissionDescription>
                            {
                                new MissionDescription(tagged, "a prior run's stage mission resubmitted as a task")
                            }
                        };
                        VoyageDispatchResult result = await NewService(testDb, FleetRoutingSettings.CreateArmadaSettings()).DispatchAsync(request).ConfigureAwait(false);
                        AssertEqual(400, result.StatusCode, "a '" + tagged + "' title must be rejected before any voyage is created");
                        AssertContains("mission_title_carries_stage_persona_prefix", JsonSerializer.Serialize(result.Value),
                            "the rejection must name the stage-persona-prefix code for '" + tagged + "'");
                    }

                    // A normal task title dispatches.
                    await SeedEligibleDispatchCaptainAsync(testDb, vessel, "Worker").ConfigureAwait(false);

                    SharedVoyageDispatchRequest ok = new SharedVoyageDispatchRequest
                    {
                        Title = "normal voyage",
                        VesselId = vessel.Id,
                        CodeContextMode = "off",
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("Fix the queue naming prefix divergence", "the real task")
                        }
                    };
                    VoyageDispatchResult okResult = await NewService(testDb, FleetRoutingSettings.CreateArmadaSettings()).DispatchAsync(ok).ConfigureAwait(false);
                    AssertTrue(okResult.Succeeded, "a normal task title must dispatch");

                    // A bracket tag that is NOT a persona must not trip the guard (no false positive).
                    SharedVoyageDispatchRequest bracket = new SharedVoyageDispatchRequest
                    {
                        Title = "bracket voyage",
                        VesselId = vessel.Id,
                        CodeContextMode = "off",
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("[URGENT] Fix the queue naming", "a non-persona bracket tag")
                        }
                    };
                    VoyageDispatchResult bracketResult = await NewService(testDb, FleetRoutingSettings.CreateArmadaSettings()).DispatchAsync(bracket).ConfigureAwait(false);
                    AssertTrue(bracketResult.Succeeded, "a non-persona bracket prefix must NOT be rejected");
                }
            });

            await RunTest("Validation_MissionTitleWithStagePersonaPrefix_DefaultSettingsAllows", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("vanilla-prefix-vessel", "https://github.com/test/repo.git")
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId
                        }).ConfigureAwait(false);

                    await SeedEligibleDispatchCaptainAsync(testDb, vessel, "Worker").ConfigureAwait(false);

                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "vanilla prefix voyage",
                        VesselId = vessel.Id,
                        CodeContextMode = "off",
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("[Worker] Fix the queue naming", "vanilla defaults must not reject a stage-persona prefix")
                        }
                    };
                    VoyageDispatchResult result = await NewService(testDb).DispatchAsync(request).ConfigureAwait(false);
                    AssertTrue(result.Succeeded, "product defaults leave the stage-persona title guard off");
                }
            });

            await RunTest("AliasDependency_ResolvesToConcreteMissionId_ThroughSharedPath", async () =>
            {
                // The alias-aware branch is shared by REST and MCP. A dependsOnMissionAlias must be
                // rewritten to the concrete msn_* id of the dependency once it is created.
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("alias-vessel", "https://github.com/test/repo.git")
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId
                        }).ConfigureAwait(false);

                    await SeedEligibleDispatchCaptainAsync(testDb, vessel, "Worker").ConfigureAwait(false);

                    RecordingAdmiralService admiral = new RecordingAdmiralService(testDb.Driver);
                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "alias voyage",
                        VesselId = vessel.Id,
                        CodeContextMode = "off",
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("dependency", "runs first") { Alias = "dep" },
                            new MissionDescription("dependent", "waits on dep") { DependsOnMissionAlias = "dep" }
                        }
                    };
                    VoyageDispatchService service = new VoyageDispatchService(testDb.Driver, admiral, null, null, null, null);
                    VoyageDispatchResult result = await service.DispatchAsync(request).ConfigureAwait(false);

                    AssertTrue(result.Succeeded, "alias dispatch should succeed");
                    AssertEqual(2, admiral.CreatedMissions.Count, "both missions should be created");

                    Mission dependency = admiral.CreatedMissions.Single(m => m.Title == "dependency");
                    Mission dependent = admiral.CreatedMissions.Single(m => m.Title == "dependent");
                    AssertNull(dependency.DependsOnMissionId, "the dependency mission has no upstream dependency");
                    AssertEqual(dependency.Id, dependent.DependsOnMissionId,
                        "dependsOnMissionAlias must resolve to the concrete dependency mission id");
                }
            });

            await RunTest("AliasDependency_InvalidReference_ReturnsStructuredBadRequestBeforeCreatingRecords", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("invalid-alias-vessel", "https://github.com/test/repo.git")
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId
                        }).ConfigureAwait(false);
                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "invalid alias voyage",
                        VesselId = vessel.Id,
                        CodeContextMode = "off",
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("dependent", "unknown dependency") { DependsOnMissionAlias = "missing" }
                        }
                    };
                    VoyageDispatchResult result = await NewService(testDb).DispatchAsync(request).ConfigureAwait(false);
                    AssertEqual(400, result.StatusCode, "An invalid alias must remain a structured bad request.");
                    AssertContains("unknown alias", JsonSerializer.Serialize(result.Value));
                    AssertEqual(0, (await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count,
                        "Alias validation must happen before a voyage is created.");
                    AssertEqual(0, (await testDb.Driver.Missions.EnumerateByVesselAsync(vessel.Id).ConfigureAwait(false)).Count,
                        "Alias validation must happen before any mission is created.");
                }
            });

            await RunTest("AliasDispatch_DispatchHoldEngaged_CreatesNoVoyageAttemptOrLease", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("held-alias-vessel", "https://github.com/test/held-alias.git")
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId
                        }).ConfigureAwait(false);
                    Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        Title = "Held alias objective",
                        Status = ObjectiveStatusEnum.Scoped,
                        VesselIds = new List<string> { vessel.Id }
                    }).ConfigureAwait(false);
                    DispatchHold hold = new DispatchHold();
                    hold.Engage("Redeploying the admiral.", "unit-test-session");
                    RecordingAdmiralService admiral = new RecordingAdmiralService(testDb.Driver) { DispatchHold = hold };
                    VoyageDispatchService service = new VoyageDispatchService(
                        testDb.Driver,
                        admiral,
                        objectiveService: new ObjectiveService(testDb.Driver),
                        settings: new ArmadaSettings { CodeIndex = { Enabled = false } });

                    VoyageDispatchResult? result = null;
                    Exception? refusal = null;
                    try
                    {
                        result = await service.DispatchAsync(new SharedVoyageDispatchRequest
                        {
                            Title = "held alias voyage",
                            VesselId = vessel.Id,
                            ObjectiveId = objective.Id,
                            ObjectiveAuthContext = McpTestCaller.Operator,
                            CodeContextMode = "off",
                            Missions = new List<MissionDescription>
                            {
                                new MissionDescription("dependency", "runs first") { Alias = "dep" },
                                new MissionDescription("dependent", "waits on dep") { DependsOnMissionAlias = "dep" }
                            }
                        }).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        refusal = ex;
                    }

                    AssertTrue(refusal != null || (result != null && !result.Succeeded),
                        "An engaged dispatch hold must refuse the alias dispatch.");
                    AssertEqual(0, (await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count,
                        "The hold must be checked before any voyage row is created.");
                    AssertEqual(0, (await testDb.Driver.Events.EnumerateByTypeAsync(ObjectiveDispatchAdmission.StartedEventType).ConfigureAwait(false)).Count,
                        "The hold must be checked before an objective dispatch attempt is recorded.");
                    AssertNull(await testDb.Driver.CoordinationLeases.ReadAsync(
                            ObjectiveService.BuildDispatchAdmissionLeaseName(Constants.DefaultTenantId, objective.Id)).ConfigureAwait(false),
                        "A held dispatch leaves no admission lease.");

                    hold.Clear();
                    VoyageDispatchResult cleared = await service.DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "alias voyage after clear",
                        VesselId = vessel.Id,
                        ObjectiveId = objective.Id,
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        CodeContextMode = "off",
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("dependency", "runs first") { Alias = "dep" },
                            new MissionDescription("dependent", "waits on dep") { DependsOnMissionAlias = "dep" }
                        }
                    }).ConfigureAwait(false);
                    AssertTrue(cleared.Succeeded, "The same alias dispatch proceeds once the hold is cleared.");
                }
            });

            await RunTest("AutoMode_CacheMiss_BuildsAndAttachesContextPack", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("auto-ctx-vessel", "https://github.com/test/repo.git")
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId
                        }).ConfigureAwait(false);

                    await SeedEligibleDispatchCaptainAsync(testDb, vessel, "Worker").ConfigureAwait(false);

                    string packSource = Path.Combine(Path.GetTempPath(), "auto-ctx-pack-" + Guid.NewGuid().ToString("N") + ".md");
                    File.WriteAllText(packSource, "# context pack");

                    RecordingAdmiralService admiral = new RecordingAdmiralService(testDb.Driver);
                    RecordingCodeIndexService codeIndex = new RecordingCodeIndexService
                    {
                        CachedResponse = null,
                        BuildResponse = new ContextPackResponse()
                    };
                    codeIndex.BuildResponse.PrestagedFiles.Add(new PrestagedFile(packSource, "_briefing/context-pack.md"));

                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "auto context voyage",
                        VesselId = vessel.Id,
                        CodeContextMode = "auto",
                        Missions = new List<MissionDescription> { new MissionDescription("auto worker", "fix something") }
                    };

                    VoyageDispatchService service = new VoyageDispatchService(testDb.Driver, admiral, null, codeIndex, null, null);
                    VoyageDispatchResult result = await service.DispatchAsync(request).ConfigureAwait(false);

                    AssertTrue(result.Succeeded, "auto dispatch should succeed");
                    AssertEqual(1, admiral.CreatedMissions.Count, "one mission should be created");

                    Mission mission = await WaitForMissionPrestagedAsync(testDb.Driver, admiral.CreatedMissions[0].Id).ConfigureAwait(false);
                    AssertEqual(1, codeIndex.BuildRequests.Count, "auto mode with cache miss must build a context pack");
                    AssertNotNull(mission.PrestagedFiles, "mission should carry the generated context pack");
                    AssertEqual(1, mission.PrestagedFiles!.Count);
                    AssertEqual("_briefing/context-pack.md", mission.PrestagedFiles[0].DestPath);
                    AssertEqual(packSource, mission.PrestagedFiles[0].SourcePath);
                }
            });

            await RunTest("AutoMode_BuildReturnsEmpty_LogsWarning", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("auto-ctx-warn-vessel", "https://github.com/test/repo.git")
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId
                        }).ConfigureAwait(false);

                    await SeedEligibleDispatchCaptainAsync(testDb, vessel, "Worker").ConfigureAwait(false);

                    string logPath = Path.Combine(Path.GetTempPath(), "auto-ctx-warn-" + Guid.NewGuid().ToString("N") + ".log");
                    using (LoggingModule logging = new LoggingModule(logPath, FileLoggingMode.SingleLogFile, false))
                    {
                        RecordingAdmiralService admiral = new RecordingAdmiralService(testDb.Driver);
                        RecordingCodeIndexService codeIndex = new RecordingCodeIndexService
                        {
                            CachedResponse = null,
                            BuildResponse = new ContextPackResponse()
                        };

                        SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                        {
                            Title = "auto context warning voyage",
                            VesselId = vessel.Id,
                            CodeContextMode = "auto",
                            Missions = new List<MissionDescription> { new MissionDescription("auto worker", "fix something") }
                        };

                        // Legacy best-effort warn-and-continue only applies when the pack is not required.
                        ArmadaSettings legacySettings = new ArmadaSettings();
                        legacySettings.CodeIndex.RequireContextPackWhenEnabled = false;

                        VoyageDispatchService service = new VoyageDispatchService(testDb.Driver, admiral, logging, codeIndex, null, legacySettings);
                        VoyageDispatchResult result = await service.DispatchAsync(request).ConfigureAwait(false);

                        AssertTrue(result.Succeeded, "auto dispatch with empty pack should still succeed");
                        await Task.Delay(200).ConfigureAwait(false);
                        await logging.FlushAsync().ConfigureAwait(false);
                    }

                    string logContent = File.ReadAllText(logPath);
                    AssertTrue(logContent.Contains("generation returned no prestaged files"), "expected warning when auto context pack is empty; log was: " + logContent);
                }
            });

            await RunTest("AutoMode_NeverIndexedVessel_DispatchesWithoutCodeContextAndCreatesNoIndex", async () =>
            {
                string root = Path.Combine(Path.GetTempPath(), "armada-dispatch-noindex-" + Guid.NewGuid().ToString("N"));
                string repo = Path.Combine(root, "repo");
                Directory.CreateDirectory(Path.Combine(repo, "src"));
                File.WriteAllText(Path.Combine(repo, "src", "Worker.cs"), "namespace Sample { public class Worker { public void FixSomething() { } } }\n");
                string logPath = Path.Combine(root, "dispatch.log");

                try
                {
                    await TestGit.InitializeAsync(repo).ConfigureAwait(false);
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                            new Vessel("noindex-dispatch-vessel", repo)
                            {
                                TenantId = Constants.DefaultTenantId,
                                UserId = Constants.DefaultUserId,
                                WorkingDirectory = repo,
                                DefaultBranch = "main"
                            }).ConfigureAwait(false);

                        await SeedEligibleDispatchCaptainAsync(testDb, vessel, "Worker").ConfigureAwait(false);

                        // Default settings require a context pack whenever indexing is enabled.
                        ArmadaSettings settings = new ArmadaSettings
                        {
                            DataDirectory = Path.Combine(root, "data"),
                            ReposDirectory = Path.Combine(root, "repos")
                        };
                        settings.CodeIndex.IndexDirectory = Path.Combine(root, "code-index");
                        settings.CodeIndex.UseSemanticSearch = true;
                        settings.CodeIndex.UseSummarizer = false;
                        AssertTrue(settings.CodeIndex.RequireContextPackWhenEnabled, "the default requires a context pack");

                        CountingEmbeddingClient embeddingClient = new CountingEmbeddingClient();
                        string autoError;
                        string forceError;
                        int createdMissions;
                        List<PrestagedFile>? prestaged;
                        using (LoggingModule logging = new LoggingModule(logPath, FileLoggingMode.SingleLogFile, false))
                        {
                            CodeIndexService codeIndex = new CodeIndexService(logging, testDb.Driver, settings, new GitService(logging), embeddingClient, null);
                            RecordingAdmiralService admiral = new RecordingAdmiralService(testDb.Driver);
                            VoyageDispatchService service = new VoyageDispatchService(testDb.Driver, admiral, logging, codeIndex, null, settings);

                            VoyageDispatchResult auto = await service.DispatchAsync(new SharedVoyageDispatchRequest
                            {
                                Title = "never indexed auto voyage",
                                VesselId = vessel.Id,
                                CodeContextMode = "auto",
                                Missions = new List<MissionDescription> { new MissionDescription("auto worker", "fix something in the worker") }
                            }).ConfigureAwait(false);
                            autoError = auto.Succeeded ? "" : JsonSerializer.Serialize(auto);
                            createdMissions = admiral.CreatedMissions.Count;
                            prestaged = createdMissions > 0
                                ? (await testDb.Driver.Missions.ReadAsync(admiral.CreatedMissions[0].Id).ConfigureAwait(false))?.PrestagedFiles
                                : null;

                            VoyageDispatchResult force = await service.DispatchAsync(new SharedVoyageDispatchRequest
                            {
                                Title = "never indexed force voyage",
                                VesselId = vessel.Id,
                                CodeContextMode = "force",
                                Missions = new List<MissionDescription> { new MissionDescription("force worker", "fix something in the worker") }
                            }).ConfigureAwait(false);
                            forceError = force.Succeeded ? "" : JsonSerializer.Serialize(force);

                            await logging.FlushAsync().ConfigureAwait(false);
                        }

                        AssertFalse(Directory.Exists(Path.Combine(settings.CodeIndex.IndexDirectory, vessel.Id)), "dispatch must not index a never-indexed vessel");
                        AssertEqual(0, embeddingClient.CallCount, "dispatch on a never-indexed vessel must send nothing to the embedding provider");
                        AssertEqual("", autoError, "an auto dispatch on a never-indexed vessel proceeds without code context");
                        AssertEqual(1, createdMissions, "the auto dispatch creates its mission");
                        AssertTrue(prestaged == null || prestaged.Count == 0, "the mission carries no code context");
                        AssertContains(CodeSearchResponse.NotIndexedReason, forceError, "a force dispatch names why no code context exists");
                        string log = File.ReadAllText(logPath);
                        AssertTrue(log.Contains("code context skipped", StringComparison.Ordinal) && log.Contains(CodeSearchResponse.NotIndexedReason, StringComparison.Ordinal),
                            "the dispatch records why it has no code context; log was: " + log);
                    }
                }
                finally
                {
                    try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
                }
            });

            await RunTest("AutoMode_PipelineWorkerStage_AttachesContextPack", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("auto-pipeline-vessel", "https://github.com/test/repo.git")
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId
                        }).ConfigureAwait(false);

                    Pipeline pipeline = new Pipeline("Reviewed");
                    pipeline.Stages = new List<PipelineStage>
                    {
                        new PipelineStage(1, "Worker"),
                        new PipelineStage(2, "Judge")
                    };
                    pipeline = await testDb.Driver.Pipelines.CreateAsync(pipeline).ConfigureAwait(false);

                    await SeedEligibleDispatchCaptainAsync(testDb, vessel, "Worker", "Judge").ConfigureAwait(false);

                    string packSource = Path.Combine(Path.GetTempPath(), "auto-pipeline-pack-" + Guid.NewGuid().ToString("N") + ".md");
                    File.WriteAllText(packSource, "# context pack");

                    PipelinePersistingAdmiralService admiral = new PipelinePersistingAdmiralService(testDb.Driver, pipeline);
                    RecordingCodeIndexService codeIndex = new RecordingCodeIndexService
                    {
                        CachedResponse = null,
                        BuildResponse = new ContextPackResponse()
                    };
                    codeIndex.BuildResponse.PrestagedFiles.Add(new PrestagedFile(packSource, "_briefing/context-pack.md"));

                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "auto pipeline context voyage",
                        VesselId = vessel.Id,
                        PipelineId = pipeline.Id,
                        CodeContextMode = "auto",
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("pipeline feature", "fix it") { Alias = "M1" }
                        }
                    };

                    VoyageDispatchService service = new VoyageDispatchService(testDb.Driver, admiral, null, codeIndex, null, null);
                    VoyageDispatchResult result = await service.DispatchAsync(request).ConfigureAwait(false);

                    AssertTrue(result.Succeeded, "alias+pipeline dispatch should succeed");

                    List<Mission> all = await WaitForVoyageMissionsAsync(testDb.Driver, result.Voyage!.Id, 2).ConfigureAwait(false);
                    Mission worker = all.Single(m => m.Persona == "Worker");
                    Mission judge = all.Single(m => m.Persona == "Judge");

                    worker = await WaitForMissionPrestagedAsync(testDb.Driver, worker.Id).ConfigureAwait(false);
                    AssertEqual(1, codeIndex.BuildRequests.Count, "auto mode with cache miss must build a context pack");
                    AssertNotNull(worker.PrestagedFiles, "Worker stage should carry the context pack");
                    AssertTrue(worker.PrestagedFiles!.Any(p => p.DestPath == "_briefing/context-pack.md"), "Worker stage should have the context pack staged");
                    AssertNotNull(judge.PrestagedFiles, "Every pipeline stage must carry the prestaged context files");
                    AssertTrue(judge.PrestagedFiles!.Any(p => p.DestPath == "_briefing/context-pack.md"),
                        "Judge stage must receive the context pack in its own dock");
                }
            });

            await RunTest("AutoDispatch_SlowPackBuild_CompletesBeforeVoyageCreation", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("slow-pack-vessel", "https://github.com/test/repo.git")
                        {
                            TenantId = Constants.DefaultTenantId,
                            UserId = Constants.DefaultUserId
                        }).ConfigureAwait(false);

                    await SeedEligibleDispatchCaptainAsync(testDb, vessel, "Worker").ConfigureAwait(false);

                    SlowCodeIndexService codeIndex = new SlowCodeIndexService();
                    RecordingAdmiralService admiral = new RecordingAdmiralService(testDb.Driver);

                    // Context files must be ready before any mission can claim a dock, even when
                    // the legacy setting allows dispatch to continue without a pack.
                    ArmadaSettings legacySettings = new ArmadaSettings();
                    legacySettings.CodeIndex.RequireContextPackWhenEnabled = false;

                    VoyageDispatchService service = new VoyageDispatchService(testDb.Driver, admiral, null, codeIndex, null, legacySettings);

                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "slow pack voyage",
                        Description = "auto dispatch must not race pack staging",
                        VesselId = vessel.Id,
                        CodeContextMode = "auto",
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("slow mission", "build me a pack")
                        }
                    };

                    Task<VoyageDispatchResult> dispatchTask = service.DispatchAsync(request);
                    await codeIndex.BuildStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                    await Task.Delay(100).ConfigureAwait(false);
                    AssertFalse(dispatchTask.IsCompleted, "dispatch must wait for the required staging input");

                    codeIndex.ReleaseBuild.SetResult(true);
                    await codeIndex.BuildCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                    VoyageDispatchResult result = await dispatchTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    AssertTrue(result.Succeeded, "dispatch should succeed after pack staging: " + JsonSerializer.Serialize(result.Value));

                    Mission mission = await WaitForMissionPrestagedAsync(testDb.Driver, admiral.CreatedMissions[0].Id).ConfigureAwait(false);
                    AssertNotNull(mission.PrestagedFiles, "pack should be attached before the mission is assigned");
                    AssertEqual(1, mission.PrestagedFiles!.Count);
                    AssertEqual("_briefing/context-pack.md", mission.PrestagedFiles[0].DestPath);
                }
            });

            await RunTest("Inherited high tier remains a hard routing floor", () =>
            {
                ModelTierSettings fleet = FleetRoutingSettings.CreateModelTier();
                Captain captain = new Captain("mid-tier-worker");
                captain.Model = "gpt-5.6-luna";
                captain.State = CaptainStateEnum.Idle;
                FleetRoutingSettings.ApplyTierTo(captain);

                string? enforced = PreferredModelTierSelector.EnforceHighTierForPersona(
                    "high",
                    "Worker",
                    fleet.SpecialistPersonas);
                AssertEqual("high", enforced, "the legacy helper keeps an explicit high request");
                AssertFalse(LegacyCaptainSelector.CouldSelect(fleet, new Mission { Persona = "Worker", PreferredModel = enforced }, captain),
                    "an explicit high request leaves a Standard captain below the floor");

                string? resolved = PreferredModelTierSelector.ResolveEffectivePreferredModel(
                    null,
                    "high",
                    "Worker",
                    fleet.SpecialistPersonas);
                AssertEqual("high", resolved, "the persona-aware resolver keeps the mission floor");
                AssertTrue(
                    !LegacyCaptainSelector.CouldSelect(fleet, new Mission { Persona = "Worker", PreferredModel = resolved }, captain),
                    "a Standard captain remains below an explicit Premium request");
                return Task.CompletedTask;
            });

            await RunTest("Pipeline dispatch keeps an inherited high request on a Worker stage", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("high-tier-cap-vessel", "https://github.com/test/repo.git")).ConfigureAwait(false);

                    Pipeline pipeline = new Pipeline("ReviewedHighCap");
                    pipeline.Stages = new List<PipelineStage>
                    {
                        new PipelineStage(1, "Worker"),
                        new PipelineStage(2, "Judge")
                    };
                    pipeline = await testDb.Driver.Pipelines.CreateAsync(pipeline).ConfigureAwait(false);

                    await SeedEligibleDispatchCaptainAsync(testDb, vessel, "Worker", "Judge").ConfigureAwait(false);

                    PipelinePersistingAdmiralService admiral = new PipelinePersistingAdmiralService(testDb.Driver, pipeline);
                    ArmadaSettings settings = FleetRoutingSettings.CreateArmadaSettings();
                    VoyageDispatchService service = new VoyageDispatchService(
                        testDb.Driver, admiral, null, null, null, settings);

                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "High tier cap voyage",
                        VesselId = vessel.Id,
                        PipelineId = pipeline.Id,
                        CodeContextMode = "off",
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("Implement feature", "Worker and Judge both keep the high request")
                            {
                                PreferredModel = "high",
                                Alias = "M1"
                            }
                        }
                    };

                    VoyageDispatchResult result = await service.DispatchAsync(request).ConfigureAwait(false);
                    AssertTrue(result.Succeeded, "pipeline dispatch should succeed");

                    List<Mission> missions = await WaitForVoyageMissionsAsync(testDb.Driver, result.Voyage!.Id, 2).ConfigureAwait(false);
                    Mission worker = missions.Single(m => m.Persona == "Worker");
                    Mission judge = missions.Single(m => m.Persona == "Judge");

                    AssertEqual("high", worker.PreferredModel,
                        "a mission-level high request inherited by a Worker stage is kept: nothing caps it below the request");
                    AssertEqual("high", judge.PreferredModel,
                        "a Judge stage must still persist high when the mission requests high");
                }
            });

            await RunTest("Single-stage admission and persisted preferences agree for held and legacy dispatch", async () =>
            {
                foreach (string persona in new[] { "Worker", "Judge" })
                foreach (bool held in new[] { true, false })
                foreach (bool stagePreference in new[] { true, false })
                foreach (bool useAlias in new[] { false, true })
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        OverrideDispatchHarness harness = await OverrideDispatchHarness.CreateAsync(testDb).ConfigureAwait(false);
                        harness.Competing.AllowedPersonas = "[\"Worker\",\"Judge\"]";
                        harness.Competing.State = CaptainStateEnum.Quarantined;
                        await testDb.Driver.Captains.UpdateAsync(harness.Competing).ConfigureAwait(false);
                        PipelineStage stage = new PipelineStage(1, persona)
                        {
                            RequiresReview = held,
                            ReviewDenyAction = ReviewDenyActionEnum.RetryStage,
                            PreferredModel = stagePreference ? "high" : null,
                            Description = "Keep the stage instructions."
                        };
                        bool skipLinter = persona == "Worker" && held && stagePreference && useAlias;
                        Pipeline pipeline = new Pipeline("SingleStageAdmission")
                        {
                            Stages = new List<PipelineStage> { stage }
                        };
                        if (skipLinter) pipeline.Stages.Add(new PipelineStage(2, "Linter"));
                        pipeline = await testDb.Driver.Pipelines.CreateAsync(pipeline).ConfigureAwait(false);
                        SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                        {
                            Title = "Single-stage preference admission",
                            VesselId = harness.Vessel.Id,
                            PipelineId = pipeline.Id,
                            CodeContextMode = "off",
                            ObjectiveAuthContext = McpTestCaller.Operator,
                            SkipStages = skipLinter ? new List<string> { "Linter" } : null,
                            SkipStagesReason = skipLinter ? "Exercise the effective single-stage dispatch shape." : null,
                            Missions = new List<MissionDescription>
                            {
                                new MissionDescription("One stage", "Preserve the effective preference and review contract.")
                                {
                                    Mode = "Research",
                                    PreferredModel = "mid",
                                    Alias = useAlias ? "one" : null
                                }
                            }
                        };
                        bool expanded = persona != "Worker" || held;
                        string expectedPreference = expanded && stagePreference ? "high" : "mid";
                        if (expectedPreference == "high")
                        {
                            VoyageDispatchResult refused = await harness.Service.DispatchAsync(request).ConfigureAwait(false);
                            AssertFalse(refused.Succeeded,
                                "A single held Worker or Judge cannot ignore its high stage preference at admission.");
                            AssertContains("mission_unassignable_by_construction", JsonSerializer.Serialize(refused.Value));
                            AssertEqual(0, (await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count,
                                "An impossible stage preference must be refused before creating its voyage.");
                            AssertEqual(0, (await testDb.Driver.Missions.EnumerateByVesselAsync(harness.Vessel.Id).ConfigureAwait(false)).Count,
                                "An impossible stage preference must be refused before creating any mission.");
                            await testDb.Driver.Captains.CreateAsync(new Captain("single-stage-premium")
                            {
                                TenantId = harness.Vessel.TenantId,
                                UserId = harness.Vessel.UserId,
                                Tier = CaptainTierEnum.Premium,
                                State = CaptainStateEnum.Quarantined,
                                AllowedPersonas = "[\"Worker\",\"Judge\"]"
                            }).ConfigureAwait(false);
                        }

                        VoyageDispatchResult accepted = await harness.Service.DispatchAsync(request).ConfigureAwait(false);
                        AssertTrue(accepted.Succeeded, "An eligible configured roster should admit this stage: "
                            + JsonSerializer.Serialize(accepted.Value));
                        List<Mission> created = await testDb.Driver.Missions.EnumerateByVoyageAsync(accepted.Voyage!.Id).ConfigureAwait(false);
                        AssertEqual(1, created.Count, "Only the effective single stage should be materialized.");
                        Mission mission = created.Single();
                        AssertEqual(expectedPreference, mission.PreferredModel,
                            "The persisted mission must use the same stage preference that admission checked.");
                        AssertEqual(persona, mission.Persona);
                        AssertEqual(held, mission.RequiresReview, "Dispatch must retain the stage review checkpoint.");
                        if (expanded)
                        {
                            AssertEqual(ReviewDenyActionEnum.RetryStage, mission.ReviewDenyAction);
                            AssertEqual(1, mission.StageOrder!.Value);
                            AssertFalse(String.IsNullOrEmpty(mission.StageChainId), "An expanded stage must keep its chain identity.");
                            AssertContains("Stage 1 of 1 (" + persona + "): Keep the stage instructions.", mission.Description!);
                        }
                        else
                        {
                            AssertNull(mission.StageOrder, "A legacy unheld Worker retains its flat shape.");
                            AssertEqual(request.Missions![0].Description, mission.Description,
                                "The flat Worker keeps the legacy description without appended stage instructions.");
                        }
                    }
                }
            });

            await RunTest("Generic dispatch refuses an impossible high Worker before creating records", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ArmadaSettings settings = FleetRoutingSettings.CreateArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    StubGitService git = new StubGitService();
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("impossible-high-worker-vessel", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    Captain standard = new Captain("standard-only-worker")
                    {
                        TenantId = vessel.TenantId,
                        Model = "gpt-5.6-luna",
                        Tier = CaptainTierEnum.Standard,
                        State = CaptainStateEnum.Idle,
                        AllowedPersonas = "[\"Worker\"]"
                    };
                    await testDb.Driver.Captains.CreateAsync(standard).ConfigureAwait(false);
                    Pipeline pipeline = await testDb.Driver.Pipelines.CreateAsync(new Pipeline("ImpossibleHighWorker")
                    {
                        TenantId = vessel.TenantId,
                        Stages = new List<PipelineStage>
                        {
                            new PipelineStage(1, "Worker"),
                            new PipelineStage(2, "Judge")
                        }
                    }).ConfigureAwait(false);
                    LoggingModule logging = new LoggingModule();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    IMissionService missionService = new MissionService(
                        logging, testDb.Driver, settings, dockService, captainService,
                        resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    AdmiralService admiral = new AdmiralService(
                        logging, testDb.Driver, settings, captainService, missionService,
                        new VoyageService(logging, testDb.Driver), dockService);
                    VoyageDispatchService service = new VoyageDispatchService(
                        testDb.Driver, admiral, logging, null, null, settings);

                    VoyageDispatchResult result = await service.DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "Reject impossible Worker tier",
                        VesselId = vessel.Id,
                        PipelineId = pipeline.Id,
                        CodeContextMode = "off",
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("High Worker", "Must keep its Premium floor") { PreferredModel = "high" }
                        }
                    }).ConfigureAwait(false);

                    AssertFalse(result.Succeeded, "A generic dispatch with no Premium Worker must be refused.");
                    AssertTrue(JsonSerializer.Serialize(result.Value).Contains("mission_unassignable_by_construction", StringComparison.Ordinal),
                        "The refusal must expose a stable reason code.");
                    AssertEqual(0, (await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count,
                        "The refusal must happen before a voyage is created.");
                    AssertEqual(0, (await testDb.Driver.Missions.EnumerateByVesselAsync(vessel.Id).ConfigureAwait(false)).Count,
                        "The refusal must happen before a mission is created.");

                    Captain busyPremium = await testDb.Driver.Captains.CreateAsync(new Captain("busy-premium-worker")
                    {
                        TenantId = vessel.TenantId,
                        Model = "gpt-5.6-luna",
                        Tier = CaptainTierEnum.Premium,
                        State = CaptainStateEnum.Working,
                        AllowedPersonas = "[\"Worker\",\"Judge\"]"
                    }).ConfigureAwait(false);
                    VoyageDispatchResult capacityWait = await service.DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "Wait for busy Premium capacity",
                        VesselId = vessel.Id,
                        PipelineId = pipeline.Id,
                        CodeContextMode = "off",
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("High Worker capacity", "Wait for the eligible captain") { PreferredModel = "high" }
                        }
                    }).ConfigureAwait(false);
                    AssertTrue(capacityWait.Succeeded,
                        "An eligible but busy Premium captain is temporary capacity, not a configuration refusal.");
                    AssertTrue(busyPremium.State == CaptainStateEnum.Working,
                        "The capacity case keeps the captain busy and does not change its configuration.");

                }
            });

            await RunTest("Generic dispatch keeps a quarantined Premium Worker eligible when capacity is free", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ArmadaSettings settings = FleetRoutingSettings.CreateArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    StubGitService git = new StubGitService();
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("quarantined-high-worker-vessel", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    Captain quarantined = await testDb.Driver.Captains.CreateAsync(new Captain("quarantined-premium-worker")
                    {
                        TenantId = vessel.TenantId,
                        UserId = vessel.UserId,
                        Model = "gpt-5.6-luna",
                        Tier = CaptainTierEnum.Premium,
                        State = CaptainStateEnum.Quarantined,
                        AllowedPersonas = "[\"Worker\"]"
                    }).ConfigureAwait(false);
                    Pipeline pipeline = await testDb.Driver.Pipelines.CreateAsync(new Pipeline("QuarantinedHighWorker")
                    {
                        TenantId = vessel.TenantId,
                        Stages = new List<PipelineStage>
                        {
                            new PipelineStage(1, "Worker"),
                            new PipelineStage(2, "Judge")
                        }
                    }).ConfigureAwait(false);
                    await SeedEligibleDispatchCaptainAsync(testDb, vessel, "Judge").ConfigureAwait(false);

                    LoggingModule logging = new LoggingModule();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    IMissionService missionService = new MissionService(
                        logging, testDb.Driver, settings, dockService, captainService,
                        resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    AdmiralService admiral = new AdmiralService(
                        logging, testDb.Driver, settings, captainService, missionService,
                        new VoyageService(logging, testDb.Driver), dockService);
                    VoyageDispatchService service = new VoyageDispatchService(
                        testDb.Driver, admiral, logging, null, null, settings);

                    AssertEqual(0, (await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count,
                        "The independent quarantine case starts with no active voyage consuming capacity.");
                    VoyageDispatchResult result = await service.DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "Keep quarantined Worker eligible by configuration",
                        VesselId = vessel.Id,
                        PipelineId = pipeline.Id,
                        CodeContextMode = "off",
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("High Worker", "Quarantine is temporary capacity, not a permanent tier refusal")
                            {
                                PreferredModel = "high"
                            }
                        }
                    }).ConfigureAwait(false);

                    AssertTrue(result.Succeeded,
                        "With no prior active units, quarantine must not become a permanent configuration refusal. Result: "
                        + result.StatusCode + " " + JsonSerializer.Serialize(result.Value));
                    AssertEqual(CaptainStateEnum.Quarantined, quarantined.State,
                        "The positive capacity case must preserve the captain's quarantine state.");
                    AssertEqual(1, (await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count,
                        "The independently admitted case must create its voyage without another active unit blocking it.");
                    AssertTrue((await testDb.Driver.Missions.EnumerateByVesselAsync(vessel.Id).ConfigureAwait(false))
                        .Any(item => item.VoyageId == result.Voyage!.Id && item.Persona == "Worker" && item.PreferredModel == "high"),
                        "The accepted quarantined-capacity request must retain its Premium Worker floor in the created mission.");
                }
            });

            await RunTest("An inherited high Worker request is assigned only to a captain at or above Premium", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;
                    ArmadaSettings settings = FleetRoutingSettings.CreateArmadaSettings();
                    settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                    settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
                    StubGitService git = new StubGitService();

                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    captainService.OnLaunchAgent = (_, _, _) => Task.FromResult(12345);
                    IMissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    IVoyageService voyageService = new VoyageService(logging, testDb.Driver);
                    AdmiralService admiral = new AdmiralService(logging, testDb.Driver, settings, captainService, missionService, voyageService, dockService);
                    admiral.OnLaunchAgent = (_, _, _) => Task.FromResult(12345);

                    Vessel vessel = new Vessel("high-tier-assign-vessel", "https://github.com/test/repo.git");
                    vessel.DefaultBranch = "main";
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    for (int index = 0; index < 2; index++)
                    {
                        Captain standard = new Captain("standard-worker-" + index);
                        standard.Model = "gpt-5.6-luna";
                        standard.Tier = CaptainTierEnum.Standard;
                        standard.State = CaptainStateEnum.Idle;
                        await testDb.Driver.Captains.CreateAsync(standard).ConfigureAwait(false);
                    }
                    Captain premium = new Captain("premium-worker");
                    premium.Model = "gpt-5.6-luna";
                    premium.Tier = CaptainTierEnum.Premium;
                    premium.State = CaptainStateEnum.Idle;
                    premium = await testDb.Driver.Captains.CreateAsync(premium).ConfigureAwait(false);

                    Pipeline pipeline = new Pipeline("ReviewedHighAssign");
                    pipeline.Stages = new List<PipelineStage>
                    {
                        new PipelineStage(1, "Worker"),
                        new PipelineStage(2, "Judge")
                    };
                    pipeline = await testDb.Driver.Pipelines.CreateAsync(pipeline).ConfigureAwait(false);

                    VoyageDispatchService service = new VoyageDispatchService(
                        testDb.Driver, admiral, logging, null, null, settings);

                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "High tier assign voyage",
                        VesselId = vessel.Id,
                        PipelineId = pipeline.Id,
                        CodeContextMode = "off",
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("Implement feature", "Only the Premium captain may take the high Worker stage")
                            {
                                PreferredModel = "high"
                            }
                        }
                    };

                    VoyageDispatchResult result = await service.DispatchAsync(request).ConfigureAwait(false);
                    AssertTrue(result.Succeeded, "pipeline dispatch should succeed");

                    List<Mission> missions = await WaitForVoyageMissionsAsync(testDb.Driver, result.Voyage!.Id, 2).ConfigureAwait(false);
                    Mission worker = missions.Single(m => m.Persona == "Worker");
                    AssertEqual("high", worker.PreferredModel,
                        "the Worker stage keeps the inherited high request");

                    Mission? refreshedWorker = null;
                    DateTime assignmentDeadline = DateTime.UtcNow.AddSeconds(5);
                    while (DateTime.UtcNow < assignmentDeadline)
                    {
                        refreshedWorker = await testDb.Driver.Missions.ReadAsync(worker.Id).ConfigureAwait(false);
                        if (refreshedWorker?.CaptainId != null
                            && (refreshedWorker.Status == MissionStatusEnum.Assigned
                                || refreshedWorker.Status == MissionStatusEnum.InProgress))
                            break;
                        await Task.Delay(25).ConfigureAwait(false);
                    }
                    AssertNotNull(refreshedWorker, "Worker mission must remain readable after dispatch");
                    AssertEqual(premium.Id, refreshedWorker!.CaptainId,
                        "only the Premium captain meets the high floor; the two Standard captains are never chosen");
                    AssertTrue(
                        refreshedWorker.Status == MissionStatusEnum.Assigned
                            || refreshedWorker.Status == MissionStatusEnum.InProgress,
                        "the Worker must reach Assigned or InProgress instead of only avoiding WaitingForIdleCaptain");
                }
            });

            await RunTest("ValidatePreconditions_RejectsBadRequestsSoBackgroundDispatchStillFailsFast", async () =>
            {
                // armada_dispatch hands the expensive tail to a background job. That is only safe if a
                // bad request is still rejected SYNCHRONOUSLY with its specific code -- otherwise a
                // typo'd vesselId would be accepted as a job the caller must poll to discover the
                // mistake. These assertions pin that contract.
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    VoyageDispatchService service = NewService(testDb);

                    VoyageDispatchResult? missingTitle = await service.ValidatePreconditionsAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "",
                        VesselId = "vsl_whatever",
                        CodeContextMode = "off",
                        Missions = new List<MissionDescription> { new MissionDescription("t", "d") }
                    }).ConfigureAwait(false);
                    AssertNotNull(missingTitle, "an empty title must be rejected before any work is scheduled");
                    AssertEqual(400, missingTitle!.StatusCode);

                    VoyageDispatchResult? missingVessel = await service.ValidatePreconditionsAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "valid",
                        VesselId = "vsl_does_not_exist",
                        CodeContextMode = "off",
                        Missions = new List<MissionDescription> { new MissionDescription("t", "d") }
                    }).ConfigureAwait(false);
                    AssertNotNull(missingVessel, "an unknown vessel must be rejected before any work is scheduled");
                    AssertEqual(404, missingVessel!.StatusCode);
                    AssertContains("vessel_not_found", JsonSerializer.Serialize(missingVessel.Value),
                        "the rejection must keep its specific code rather than degrade to a generic error");

                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(
                        new Vessel("preflight-vessel", "https://github.com/test/repo.git")).ConfigureAwait(false);
                    VoyageDispatchResult? dispatchable = await service.ValidatePreconditionsAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "valid",
                        VesselId = vessel.Id,
                        CodeContextMode = "off",
                        Missions = new List<MissionDescription> { new MissionDescription("t", "d") }
                    }).ConfigureAwait(false);
                    AssertNull(dispatchable, "a dispatchable request must pass preconditions so it can be backgrounded");
                }
            });

            await RunTest("DispatchAsync_ObjectiveAlreadyHasActiveVoyage_ReturnsConflictBeforeCreatingVoyage", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("already-dispatched-vessel", "https://github.com/test/already.git")
                {
                    TenantId = Constants.DefaultTenantId
                }).ConfigureAwait(false);
                ObjectiveService objectives = new ObjectiveService(testDb.Driver);
                Voyage winner = await testDb.Driver.Voyages.CreateAsync(new Voyage("Winning voyage")
                {
                    TenantId = Constants.DefaultTenantId,
                    UserId = Constants.DefaultUserId,
                    Status = VoyageStatusEnum.InProgress
                }).ConfigureAwait(false);
                Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                {
                    TenantId = Constants.DefaultTenantId,
                    UserId = Constants.DefaultUserId,
                    Title = "Already dispatched",
                    Status = ObjectiveStatusEnum.InProgress,
                    VesselIds = new List<string> { vessel.Id },
                    VoyageIds = new List<string> { winner.Id }
                }).ConfigureAwait(false);

                RecordingAdmiralService admiral = new RecordingAdmiralService(testDb.Driver);
                VoyageDispatchService service = new VoyageDispatchService(
                    testDb.Driver,
                    admiral,
                    objectiveService: objectives,
                    settings: new ArmadaSettings { CodeIndex = { Enabled = false } });

                VoyageDispatchResult result = await service.DispatchAsync(new SharedVoyageDispatchRequest
                {
                    Title = "Operator duplicate",
                    VesselId = vessel.Id,
                    ObjectiveId = objective.Id,
                    ObjectiveAuthContext = McpTestCaller.Operator,
                    Missions = new List<MissionDescription>
                    {
                        new MissionDescription("Implement", "Duplicate work.")
                    }
                }).ConfigureAwait(false);

                AssertFalse(result.Succeeded, "The duplicate operator dispatch must not report success.");
                AssertEqual(409, result.StatusCode, "The already-dispatched outcome must surface as a conflict.");
                string payload = JsonSerializer.Serialize(result.Value);
                AssertContains("objective_already_dispatched", payload);
                AssertContains(winner.Id, payload, "The response must identify the existing winning voyage.");
                AssertFalse(admiral.DispatchVoyageCalled,
                    "Admission must reject the duplicate before Admiral creates a voyage.");

                Objective stored = (await testDb.Driver.Objectives.ReadAsync(objective.Id).ConfigureAwait(false))!;
                AssertEqual(1, stored.VoyageIds.Count, "The duplicate must not be linked to the objective.");

                List<Voyage> allVoyages = await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false);
                AssertEqual(1, allVoyages.Count,
                    "Admission must leave only the existing winner; it must not create a duplicate voyage.");
                AssertEqual(winner.Id, allVoyages[0].Id);
            });

            await RunTest("DispatchAsync_BusyObjectiveAdmission_ReturnsRetryableConflictWithoutCreatingVoyage", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("busy-admission-vessel", "https://github.com/test/busy.git")
                {
                    TenantId = Constants.DefaultTenantId
                }).ConfigureAwait(false);
                Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                {
                    TenantId = Constants.DefaultTenantId,
                    UserId = Constants.DefaultUserId,
                    Title = "Busy admission",
                    Status = ObjectiveStatusEnum.Scoped,
                    VesselIds = new List<string> { vessel.Id }
                }).ConfigureAwait(false);
                AuthContext auth = McpTestCaller.Operator;
                RecordingAdmiralService admiral = new RecordingAdmiralService(testDb.Driver);
                VoyageDispatchService service = new VoyageDispatchService(
                    testDb.Driver,
                    admiral,
                    objectiveService: new ObjectiveService(testDb.Driver, dispatchAdmissionWait: TimeSpan.FromMilliseconds(200)),
                    settings: new ArmadaSettings { CodeIndex = { Enabled = false } });

                await using (ObjectiveDispatchAdmission held = await new ObjectiveService(testDb.Driver)
                    .AcquireDispatchAdmissionAsync(auth, objective.Id).ConfigureAwait(false))
                {
                    using (CancellationTokenSource cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                    {
                        VoyageDispatchResult? result = null;
                        Exception? failure = null;
                        try
                        {
                            result = await service.DispatchAsync(new SharedVoyageDispatchRequest
                            {
                                Title = "Busy dispatch",
                                VesselId = vessel.Id,
                                ObjectiveId = objective.Id,
                                ObjectiveAuthContext = McpTestCaller.Operator,
                                Missions = new List<MissionDescription> { new MissionDescription("Implement", "Busy work.") }
                            }, cancel.Token).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            failure = ex;
                        }

                        AssertNull(failure, "A busy admission must return a result, not wait for cancellation.");
                        AssertEqual(409, result!.StatusCode);
                        string payload = JsonSerializer.Serialize(result.Value);
                        AssertContains("objective_dispatch_busy", payload);
                        AssertContains("\"Retryable\":true", payload);
                        AssertFalse(admiral.DispatchVoyageCalled, "A busy admission must not create a voyage.");
                    }
                }
            });

            await RunTest("DispatchAsync_OppositeOrderMultiObjectiveDispatches_OneWinsWithoutDeadlockOrDuplicate", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("multi-order-vessel", "https://github.com/test/multi-order.git")
                {
                    TenantId = Constants.DefaultTenantId
                }).ConfigureAwait(false);
                Objective first = await CreateScopedObjectiveAsync(testDb, "Multi order one", vessel.Id).ConfigureAwait(false);
                Objective second = await CreateScopedObjectiveAsync(testDb, "Multi order two", vessel.Id).ConfigureAwait(false);

                VoyageDispatchService Build(RecordingAdmiralService admiral)
                {
                    return new VoyageDispatchService(
                        testDb.Driver,
                        admiral,
                        objectiveService: new ObjectiveService(testDb.Driver, dispatchAdmissionWait: TimeSpan.FromSeconds(3)),
                        settings: new ArmadaSettings { CodeIndex = { Enabled = false } });
                }

                RecordingAdmiralService leftAdmiral = new RecordingAdmiralService(testDb.Driver)
                {
                    AfterVoyageCreateAsync = () => Task.Delay(150)
                };
                RecordingAdmiralService rightAdmiral = new RecordingAdmiralService(testDb.Driver)
                {
                    AfterVoyageCreateAsync = () => Task.Delay(150)
                };
                Task<VoyageDispatchResult> left = Build(leftAdmiral).DispatchAsync(new SharedVoyageDispatchRequest
                {
                    Title = "Left planning dispatch",
                    VesselId = vessel.Id,
                    ObjectiveId = first.Id,
                    ObjectiveAuthContext = McpTestCaller.Operator,
                    LinkedObjectiveIds = new List<string> { second.Id },
                    Missions = new List<MissionDescription> { new MissionDescription("Implement", "Left work.") }
                });
                Task<VoyageDispatchResult> right = Build(rightAdmiral).DispatchAsync(new SharedVoyageDispatchRequest
                {
                    Title = "Right planning dispatch",
                    VesselId = vessel.Id,
                    ObjectiveId = second.Id,
                    ObjectiveAuthContext = McpTestCaller.Operator,
                    LinkedObjectiveIds = new List<string> { first.Id },
                    Missions = new List<MissionDescription> { new MissionDescription("Implement", "Right work.") }
                });

                Task both = Task.WhenAll(left, right);
                Task finished = await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(20))).ConfigureAwait(false);
                AssertTrue(ReferenceEquals(finished, both), "Opposite-order multi-objective dispatches must not deadlock.");

                VoyageDispatchResult[] results = new[] { left.Result, right.Result };
                AssertEqual(1, results.Count(result => result.Succeeded), "Exactly one overlapping dispatch may win.");
                VoyageDispatchResult loser = results.Single(result => !result.Succeeded);
                AssertEqual(409, loser.StatusCode);
                AssertEqual(1, leftAdmiral.DispatchVoyageCallCount + rightAdmiral.DispatchVoyageCallCount,
                    "The loser must be refused before it creates a voyage.");

                Voyage winner = results.Single(result => result.Succeeded).Voyage!;
                foreach (Objective objective in new[] { first, second })
                {
                    Objective stored = (await testDb.Driver.Objectives.ReadAsync(objective.Id).ConfigureAwait(false))!;
                    AssertEqual(1, stored.VoyageIds.Count, "No objective may carry a second nonterminal voyage.");
                    AssertEqual(winner.Id, stored.VoyageIds[0], "Every objective is linked to the one winning voyage.");
                }
            });

            await RunTest("DispatchAsync_MultiObjectiveLaterLinkFailure_RestoresEarlierObjectiveAndCancelsVoyage", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("multi-revert-vessel", "https://github.com/test/multi-revert.git")
                {
                    TenantId = Constants.DefaultTenantId,
                    UserId = Constants.DefaultUserId
                }).ConfigureAwait(false);
                Objective x = await CreateScopedObjectiveAsync(testDb, "Revert x", vessel.Id).ConfigureAwait(false);
                Objective y = await CreateScopedObjectiveAsync(testDb, "Revert y", vessel.Id).ConfigureAwait(false);
                foreach (Objective ready in new[] { x, y })
                {
                    ready.Preparation.Preflight = PreflightTestData.Complete();
                    await testDb.Driver.Objectives.UpdateAsync(ready).ConfigureAwait(false);
                }
                List<Objective> ordered = new[] { x, y }
                    .OrderBy(item => ObjectiveService.BuildDispatchAdmissionLeaseName(Constants.DefaultTenantId, item.Id), StringComparer.Ordinal)
                    .ToList();
                Objective earlier = ordered[0];
                Objective later = ordered[1];
                later.SuggestedPipelineId = "ppl_missing";
                await testDb.Driver.Objectives.UpdateAsync(later).ConfigureAwait(false);

                RecordingAdmiralService admiral = new RecordingAdmiralService(testDb.Driver);
                VoyageDispatchService service = new VoyageDispatchService(
                    testDb.Driver,
                    admiral,
                    objectiveService: new ObjectiveService(testDb.Driver),
                    settings: new ArmadaSettings { CodeIndex = { Enabled = false } });

                VoyageDispatchResult result = await service.DispatchAsync(new SharedVoyageDispatchRequest
                {
                    Title = "Partial link failure",
                    VesselId = vessel.Id,
                    ObjectiveId = earlier.Id,
                    ObjectiveAuthContext = McpTestCaller.Operator,
                    LinkedObjectiveIds = new List<string> { later.Id },
                    Missions = new List<MissionDescription> { new MissionDescription("Implement", "Must not survive a partial link.") }
                }).ConfigureAwait(false);

                AssertFalse(result.Succeeded);
                AssertContains("objective_link_failed", JsonSerializer.Serialize(result.Value));
                List<Voyage> voyages = await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false);
                AssertEqual(1, voyages.Count);
                AssertEqual(VoyageStatusEnum.Cancelled, voyages[0].Status, "The voyage of a partially linked dispatch must be cancelled.");
                Objective restored = (await testDb.Driver.Objectives.ReadAsync(earlier.Id).ConfigureAwait(false))!;
                AssertEqual(0, restored.VoyageIds.Count, "The earlier objective must not keep the cancelled voyage.");
                AssertEqual(ObjectiveStatusEnum.Scoped, restored.Status);
                AssertEqual(ObjectiveBacklogStateEnum.ReadyForDispatch, restored.BacklogState);
                foreach (Objective objective in ordered)
                {
                    AssertNull(await testDb.Driver.CoordinationLeases.ReadAsync(
                            ObjectiveService.BuildDispatchAdmissionLeaseName(Constants.DefaultTenantId, objective.Id)).ConfigureAwait(false),
                        "Every admission is released after the failure.");
                }
            });

            await RunTest("DispatchAsync_ObjectiveLinkFailureCancelsCreatedVoyageAndMissions", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel(
                    "link-failure-vessel", "https://github.com/test/link-failure.git")
                {
                    TenantId = Constants.DefaultTenantId,
                    UserId = Constants.DefaultUserId
                }).ConfigureAwait(false);
                Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                {
                    TenantId = Constants.DefaultTenantId,
                    UserId = Constants.DefaultUserId,
                    Title = "Invalid linked objective",
                    Status = ObjectiveStatusEnum.Scoped,
                    VesselIds = new List<string> { vessel.Id },
                    SuggestedPipelineId = "ppl_missing"
                }).ConfigureAwait(false);
                RecordingAdmiralService admiral = new RecordingAdmiralService(testDb.Driver);
                VoyageDispatchService service = new VoyageDispatchService(
                    testDb.Driver,
                    admiral,
                    objectiveService: new ObjectiveService(testDb.Driver),
                    settings: new ArmadaSettings { CodeIndex = { Enabled = false } });

                VoyageDispatchResult result = await service.DispatchAsync(new SharedVoyageDispatchRequest
                {
                    Title = "Must be cleaned up",
                    VesselId = vessel.Id,
                    ObjectiveId = objective.Id,
                    ObjectiveAuthContext = McpTestCaller.Operator,
                    Missions = new List<MissionDescription>
                    {
                        new MissionDescription("Implement", "This voyage must not survive a link failure.")
                    }
                }).ConfigureAwait(false);

                AssertFalse(result.Succeeded);
                AssertEqual(500, result.StatusCode);
                AssertContains("objective_link_failed", JsonSerializer.Serialize(result.Value));
                List<Voyage> voyages = await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false);
                AssertEqual(1, voyages.Count);
                AssertEqual(VoyageStatusEnum.Cancelled, voyages[0].Status,
                    "A voyage that cannot be linked must be terminal.");
                List<Mission> missions = await testDb.Driver.Missions
                    .EnumerateByVoyageAsync(voyages[0].Id).ConfigureAwait(false);
                AssertTrue(missions.Count > 0, "The fake must prove cleanup after mission creation.");
                AssertTrue(missions.All(mission => mission.Status == MissionStatusEnum.Cancelled),
                    "No mission from an unlinked voyage may remain Pending, Assigned, or InProgress.");
                string leaseName = ObjectiveService.BuildDispatchAdmissionLeaseName(
                    Constants.DefaultTenantId,
                    objective.Id);
                AssertNull(await testDb.Driver.CoordinationLeases.ReadAsync(leaseName).ConfigureAwait(false),
                    "Cleanup must release objective admission so a corrected retry can run.");
            });

            await RunTest("DispatchAsync_LostAdmissionAfterCreateCancelsVoyageBeforeLeaseRelease", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel(
                    "lost-admission-vessel", "https://github.com/test/lost-admission.git")
                {
                    TenantId = Constants.DefaultTenantId,
                    UserId = Constants.DefaultUserId
                }).ConfigureAwait(false);
                Objective objective = await testDb.Driver.Objectives.CreateAsync(new Objective
                {
                    TenantId = Constants.DefaultTenantId,
                    UserId = Constants.DefaultUserId,
                    Title = "Lose admission after create",
                    Status = ObjectiveStatusEnum.Scoped,
                    VesselIds = new List<string> { vessel.Id }
                }).ConfigureAwait(false);
                string leaseName = ObjectiveService.BuildDispatchAdmissionLeaseName(
                    Constants.DefaultTenantId,
                    objective.Id);
                // The release is the only way this attempt loses its lease. The default lease duration
                // outlives the test and its renewal interval is far longer, so neither expiry nor the
                // renewal loop can be the one that notices; the link fence must detect the loss itself.
                RecordingAdmiralService admiral = new RecordingAdmiralService(testDb.Driver)
                {
                    AfterVoyageCreateAsync = async () =>
                    {
                        CoordinationLease? lease = await testDb.Driver.CoordinationLeases
                            .ReadAsync(leaseName).ConfigureAwait(false);
                        AssertNotNull(lease, "The attempt must still hold its admission lease when the voyage is created.");
                        await testDb.Driver.CoordinationLeases.ReleaseAsync(
                            leaseName,
                            lease!.Holder).ConfigureAwait(false);
                    }
                };
                VoyageDispatchService service = new VoyageDispatchService(
                    testDb.Driver,
                    admiral,
                    objectiveService: new ObjectiveService(testDb.Driver),
                    settings: new ArmadaSettings { CodeIndex = { Enabled = false } });

                Exception? failure = null;
                VoyageDispatchResult? returned = null;
                try
                {
                    returned = await service.DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "Lose the lease",
                        VesselId = vessel.Id,
                        ObjectiveId = objective.Id,
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("Implement", "Create, then lose admission.")
                        }
                    }).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    failure = ex;
                }

                AssertNotNull(failure, "Lost durable ownership must fail the dispatch; the dispatch returned instead: "
                    + (returned == null ? "(nothing)" : System.Text.Json.JsonSerializer.Serialize(returned)));
                AssertContains("admission was lost", failure!.Message);
                List<Voyage> voyages = await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false);
                AssertEqual(1, voyages.Count);
                AssertEqual(VoyageStatusEnum.Cancelled, voyages[0].Status,
                    "The voyage must be terminal before the lost admission is released.");
                List<Mission> missions = await testDb.Driver.Missions
                    .EnumerateByVoyageAsync(voyages[0].Id).ConfigureAwait(false);
                AssertTrue(missions.All(mission => mission.Status == MissionStatusEnum.Cancelled),
                    "No mission may remain active after admission ownership is lost.");
            });

            await RunTest("VoyageCancellation_RecallsRunningCaptainBeforePublishingTerminalState", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("Running orphan")
                {
                    TenantId = Constants.DefaultTenantId,
                    UserId = Constants.DefaultUserId,
                    Status = VoyageStatusEnum.InProgress
                }).ConfigureAwait(false);
                Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("running-captain")
                {
                    TenantId = Constants.DefaultTenantId,
                    UserId = Constants.DefaultUserId,
                    State = CaptainStateEnum.Working
                }).ConfigureAwait(false);
                Mission mission = await testDb.Driver.Missions.CreateAsync(new Mission("Running", "Must stop first.")
                {
                    TenantId = Constants.DefaultTenantId,
                    UserId = Constants.DefaultUserId,
                    VoyageId = voyage.Id,
                    CaptainId = captain.Id,
                    Status = MissionStatusEnum.InProgress
                }).ConfigureAwait(false);
                captain.CurrentMissionId = mission.Id;
                captain = await testDb.Driver.Captains.UpdateAsync(captain).ConfigureAwait(false);
                using DefinitionOfDoneGateRun liveGate = DefinitionOfDoneGateRuns.Start(mission.Id, CancellationToken.None);
                bool recalledWhileActive = false;

                await VoyageCancellation.CancelVoyageAsync(
                    testDb.Driver,
                    voyage,
                    "cleanup",
                    recallCaptain: async (captainId, _) =>
                    {
                        Mission active = (await testDb.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false))!;
                        Captain owner = (await testDb.Driver.Captains.ReadAsync(captainId).ConfigureAwait(false))!;
                        Voyage activeVoyage = (await testDb.Driver.Voyages.ReadAsync(voyage.Id).ConfigureAwait(false))!;
                        recalledWhileActive = active.Status == MissionStatusEnum.InProgress
                            && owner.State == CaptainStateEnum.Working
                            && activeVoyage.Status == VoyageStatusEnum.InProgress;
                    }).ConfigureAwait(false);

                AssertTrue(recalledWhileActive,
                    "Cleanup must invoke the process-stop seam before it marks the mission terminal or captain idle.");
                AssertTrue(liveGate.Token.IsCancellationRequested, "A successful voyage cancel also stops its active gate");
                Mission storedMission = (await testDb.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false))!;
                Captain storedCaptain = (await testDb.Driver.Captains.ReadAsync(captain.Id).ConfigureAwait(false))!;
                AssertEqual(MissionStatusEnum.Cancelled, storedMission.Status);
                AssertEqual(CaptainStateEnum.Idle, storedCaptain.State);
            });

            await RunTest("VoyageCancellation_CancelsTestingAndReviewMissionsAndRecallsOnlyTheCaptainStillHoldingOne", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("Testing and review")
                {
                    Status = VoyageStatusEnum.InProgress
                }).ConfigureAwait(false);
                Captain testingCaptain = await testDb.Driver.Captains.CreateAsync(new Captain("testing-captain")
                {
                    State = CaptainStateEnum.Working
                }).ConfigureAwait(false);
                Captain formerReviewCaptain = await testDb.Driver.Captains.CreateAsync(new Captain("moved-on-captain")
                {
                    State = CaptainStateEnum.Working,
                    CurrentMissionId = "msn_other_work"
                }).ConfigureAwait(false);
                Mission testing = await testDb.Driver.Missions.CreateAsync(new Mission("Testing", "Captain still running.")
                {
                    VoyageId = voyage.Id,
                    CaptainId = testingCaptain.Id,
                    Status = MissionStatusEnum.Testing
                }).ConfigureAwait(false);
                testingCaptain.CurrentMissionId = testing.Id;
                await testDb.Driver.Captains.UpdateAsync(testingCaptain).ConfigureAwait(false);
                Mission awaitingDecision = await testDb.Driver.Missions.CreateAsync(new Mission("Awaiting review", "Held for a review decision.")
                {
                    VoyageId = voyage.Id,
                    CaptainId = formerReviewCaptain.Id,
                    Status = MissionStatusEnum.Review,
                    RequiresReview = true
                }).ConfigureAwait(false);
                List<string> recalled = new List<string>();

                await VoyageCancellation.CancelVoyageAsync(
                    testDb.Driver,
                    voyage,
                    "operator cancel",
                    recallCaptain: (captainId, _) =>
                    {
                        recalled.Add(captainId);
                        return Task.CompletedTask;
                    }).ConfigureAwait(false);

                Mission storedTesting = (await testDb.Driver.Missions.ReadAsync(testing.Id).ConfigureAwait(false))!;
                Mission storedReview = (await testDb.Driver.Missions.ReadAsync(awaitingDecision.Id).ConfigureAwait(false))!;
                AssertEqual(MissionStatusEnum.Cancelled, storedTesting.Status, "A Testing mission ends with its voyage");
                AssertEqual(MissionStatusEnum.Cancelled, storedReview.Status, "A mission waiting for a review decision ends with its voyage");
                AssertEqual(1, recalled.Count, "Only the captain still holding a Testing or Review mission is recalled");
                AssertEqual(testingCaptain.Id, recalled[0]);
                Captain storedFormer = (await testDb.Driver.Captains.ReadAsync(formerReviewCaptain.Id).ConfigureAwait(false))!;
                AssertEqual("msn_other_work", storedFormer.CurrentMissionId, "A captain that moved on keeps its current work");
                Captain storedTestingCaptain = (await testDb.Driver.Captains.ReadAsync(testingCaptain.Id).ConfigureAwait(false))!;
                AssertEqual(CaptainStateEnum.Idle, storedTestingCaptain.State, "The recalled captain is released");
            });

            await RunTest("VoyageCancellation_RecallFailureLeavesVoyageActiveAndEscapes", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("Recall failure")
                {
                    Status = VoyageStatusEnum.InProgress
                }).ConfigureAwait(false);
                Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("recall-failure-captain"))
                    .ConfigureAwait(false);
                Mission mission = await testDb.Driver.Missions.CreateAsync(new Mission("Still writing", "Recall fails.")
                {
                    VoyageId = voyage.Id,
                    CaptainId = captain.Id,
                    Status = MissionStatusEnum.InProgress
                }).ConfigureAwait(false);

                using DefinitionOfDoneGateRun liveGate = DefinitionOfDoneGateRuns.Start(mission.Id, CancellationToken.None);
                Exception? failure = null;
                try
                {
                    await VoyageCancellation.CancelVoyageAsync(
                        testDb.Driver,
                        voyage,
                        "cleanup",
                        recallCaptain: (_, _) => throw new InvalidOperationException("stop failed"))
                        .ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    failure = ex;
                }

                AssertNotNull(failure, "A failed process recall must escape cleanup.");
                AssertFalse(liveGate.Token.IsCancellationRequested, "Recall failure must not stop the still-active voyage gate");
                AssertContains("stop failed", failure!.Message);
                Voyage storedVoyage = (await testDb.Driver.Voyages.ReadAsync(voyage.Id).ConfigureAwait(false))!;
                Mission storedMission = (await testDb.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false))!;
                AssertEqual(VoyageStatusEnum.InProgress, storedVoyage.Status,
                    "Occupancy must remain active while the writer could still run.");
                AssertEqual(MissionStatusEnum.InProgress, storedMission.Status);
            });
        }

        private static SharedVoyageDispatchRequest InactivePipelineRequest(string vesselId, string? pipeline)
        {
            return new SharedVoyageDispatchRequest
            {
                Title = "inactive pipeline",
                VesselId = vesselId,
                CodeContextMode = "off",
                Pipeline = pipeline,
                Missions = new List<MissionDescription> { new MissionDescription("t", "d") }
            };
        }

        private static VoyageDispatchService NewService(TestDatabase testDb, ArmadaSettings? settings = null)
        {
            return new VoyageDispatchService(
                testDb.Driver,
                new RecordingAdmiralService(testDb.Driver),
                null,
                null,
                null,
                settings);
        }

        private static ArmadaSettings CreateRoutingSettings()
        {
            string id = Guid.NewGuid().ToString("N");
            ArmadaSettings settings = new ArmadaSettings();
            settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_override_docks_" + id);
            settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_override_repos_" + id);
            settings.LogDirectory = Path.Combine(Path.GetTempPath(), "armada_override_logs_" + id);
            return settings;
        }

        private static async Task SeedEligibleDispatchCaptainAsync(TestDatabase testDb, Vessel vessel, params string[] personas)
        {
            await testDb.Driver.Captains.CreateAsync(new Captain("dispatch-capable-" + Guid.NewGuid().ToString("N"))
            {
                TenantId = vessel.TenantId,
                UserId = vessel.UserId,
                Model = "gpt-5.6-luna",
                Tier = CaptainTierEnum.Premium,
                State = CaptainStateEnum.Idle,
                AllowedPersonas = JsonSerializer.Serialize(personas)
            }).ConfigureAwait(false);
        }

        private static async Task<Vessel> CreateRoutingVesselAsync(TestDatabase testDb, ArmadaSettings settings, string name)
        {
            Vessel vessel = new Vessel(name, "https://github.com/test/repo.git")
            {
                TenantId = Constants.DefaultTenantId,
                UserId = Constants.DefaultUserId
            };
            vessel.LocalPath = Path.Combine(settings.ReposDirectory, name + ".git");
            vessel.DefaultBranch = "main";
            return await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
        }

        /// <summary>
        /// Seed the preferred captain and a competing idle captain whose preferred persona is Worker, so
        /// Worker routing would otherwise choose the competing captain. Returns the preferred captain.
        /// </summary>
        private static async Task<Captain> CreateOverrideCaptainsAsync(TestDatabase testDb)
        {
            Captain competing = new Captain("override-competing-worker");
            competing.State = CaptainStateEnum.Idle;
            competing.AllowedPersonas = "[\"Worker\"]";
            competing.PreferredPersona = "Worker";
            competing.Tier = CaptainTierEnum.Premium;
            await testDb.Driver.Captains.CreateAsync(competing).ConfigureAwait(false);

            Captain preferred = new Captain("override-preferred");
            preferred.State = CaptainStateEnum.Idle;
            preferred.AllowedPersonas = "[\"Judge\", \"Worker\"]";
            preferred.Tier = CaptainTierEnum.Premium;
            return await testDb.Driver.Captains.CreateAsync(preferred).ConfigureAwait(false);
        }

        /// <summary>
        /// A real admiral whose queued dispatch returns only after its queued first assignments have run. The
        /// production admiral returns while that work is still queued, so this fixes the order in which the
        /// first assignment and the rest of the dispatch meet the database instead of leaving it to timing.
        /// </summary>
        private sealed class SettlingAdmiralService : IAdmiralService
        {
            private readonly AdmiralService _Inner;

            public SettlingAdmiralService(AdmiralService inner)
            {
                _Inner = inner ?? throw new ArgumentNullException(nameof(inner));
            }

            public Func<Captain, Mission, Dock, Task<int>>? OnLaunchAgent { get => _Inner.OnLaunchAgent; set => _Inner.OnLaunchAgent = value; }
            public Func<Captain, Task>? OnStopAgent { get => _Inner.OnStopAgent; set => _Inner.OnStopAgent = value; }
            public Func<Mission, Dock, Task>? OnCaptureDiff { get => _Inner.OnCaptureDiff; set => _Inner.OnCaptureDiff = value; }
            public Func<Mission, Dock, Task>? OnMissionComplete { get => _Inner.OnMissionComplete; set => _Inner.OnMissionComplete = value; }
            public Func<Voyage, Task>? OnVoyageComplete { get => _Inner.OnVoyageComplete; set => _Inner.OnVoyageComplete = value; }
            public Func<Mission, Task<bool>>? OnReconcilePullRequest { get => _Inner.OnReconcilePullRequest; set => _Inner.OnReconcilePullRequest = value; }
            public Func<Task<int>>? OnReconcileMergeEntries { get => _Inner.OnReconcileMergeEntries; set => _Inner.OnReconcileMergeEntries = value; }
            public Func<int, bool>? OnIsProcessExitHandled { get => _Inner.OnIsProcessExitHandled; set => _Inner.OnIsProcessExitHandled = value; }

            public Task<Voyage> DispatchVoyageAsync(string title, string description, string vesselId, List<MissionDescription> missionDescriptions, CancellationToken token = default)
                => _Inner.DispatchVoyageAsync(title, description, vesselId, missionDescriptions, token);
            public Task<Voyage> DispatchVoyageAsync(string title, string description, string vesselId, List<MissionDescription> missionDescriptions, List<SelectedPlaybook>? selectedPlaybooks, CancellationToken token = default)
                => _Inner.DispatchVoyageAsync(title, description, vesselId, missionDescriptions, selectedPlaybooks, token);
            public Task<Voyage> DispatchVoyageAsync(string title, string description, string vesselId, List<MissionDescription> missionDescriptions, string? pipelineId, CancellationToken token = default)
                => _Inner.DispatchVoyageAsync(title, description, vesselId, missionDescriptions, pipelineId, token);
            public Task<Voyage> DispatchVoyageAsync(string title, string description, string vesselId, List<MissionDescription> missionDescriptions, string? pipelineId, List<SelectedPlaybook>? selectedPlaybooks, CancellationToken token = default)
                => _Inner.DispatchVoyageAsync(title, description, vesselId, missionDescriptions, pipelineId, selectedPlaybooks, token);

            public async Task<Voyage> DispatchVoyageQueuedAsync(string title, string description, string vesselId, List<MissionDescription> missionDescriptions, string? pipelineId, List<SelectedPlaybook>? selectedPlaybooks, StageSkipRequest? stageSkip, CancellationToken token = default)
            {
                Voyage voyage = await _Inner.DispatchVoyageQueuedAsync(title, description, vesselId, missionDescriptions, pipelineId, selectedPlaybooks, stageSkip, token).ConfigureAwait(false);
                await _Inner.WhenQueuedAssignmentsDrainedAsync().ConfigureAwait(false);
                return voyage;
            }

            public async Task<Voyage> DispatchVoyageQueuedAsync(string title, string description, string vesselId, List<MissionDescription> missionDescriptions, string? pipelineId, List<SelectedPlaybook>? selectedPlaybooks, StageSkipRequest? stageSkip, List<CaptainAssignmentOverride>? captainOverrides, CancellationToken token = default, bool isEvaluation = false)
            {
                Voyage voyage = await _Inner.DispatchVoyageQueuedAsync(title, description, vesselId, missionDescriptions, pipelineId, selectedPlaybooks, stageSkip, captainOverrides, token, isEvaluation).ConfigureAwait(false);
                await _Inner.WhenQueuedAssignmentsDrainedAsync().ConfigureAwait(false);
                return voyage;
            }

            public async Task<Mission> DispatchMissionQueuedAsync(Mission mission, CancellationToken token = default)
            {
                Mission queued = await _Inner.DispatchMissionQueuedAsync(mission, token).ConfigureAwait(false);
                await _Inner.WhenQueuedAssignmentsDrainedAsync().ConfigureAwait(false);
                return queued;
            }

            public void QueueBuiltVoyageAssignments(string voyageId, string vesselId, List<string> missionIds)
                => _Inner.QueueBuiltVoyageAssignments(voyageId, vesselId, missionIds);

            public Task<Mission> DispatchMissionAsync(Mission mission, CancellationToken token = default) => _Inner.DispatchMissionAsync(mission, token);
            public Task<Pipeline?> ResolvePipelineAsync(string? pipelineIdOrName, Vessel vessel, CancellationToken token = default) => _Inner.ResolvePipelineAsync(pipelineIdOrName, vessel, token);
            public Task<ArmadaStatus> GetStatusAsync(CancellationToken token = default) => _Inner.GetStatusAsync(token);
            public Task RecallCaptainAsync(string captainId, CancellationToken token = default) => _Inner.RecallCaptainAsync(captainId, token);
            public Task RecallAllAsync(CancellationToken token = default) => _Inner.RecallAllAsync(token);
            public Task StopAllAgentProcessesAsync(CancellationToken token = default) => _Inner.StopAllAgentProcessesAsync(token);
            public Task HealthCheckAsync(CancellationToken token = default) => _Inner.HealthCheckAsync(token);
            public Task CleanupStaleCaptainsAsync(CancellationToken token = default) => _Inner.CleanupStaleCaptainsAsync(token);
            public Task HandleProcessExitAsync(int processId, int? exitCode, string captainId, string missionId, CancellationToken token = default)
                => _Inner.HandleProcessExitAsync(processId, exitCode, captainId, missionId, token);
        }

        /// <summary>
        /// A real admiral, mission service and dispatch service over one database, with one idle Standard
        /// Worker captain that normal routing prefers. A named captain is Premium, so routing never picks it
        /// unless the captain assignment reaches the mission before its first assignment.
        /// </summary>
        private sealed class OverrideDispatchHarness
        {
            public DatabaseDriver Database { get; private set; } = null!;
            public ArmadaSettings Settings { get; private set; } = null!;
            public VoyageDispatchService Service { get; private set; } = null!;
            public ObjectiveDispatchPreviewService Preview { get; private set; } = null!;
            public Vessel Vessel { get; private set; } = null!;
            public Captain Competing { get; private set; } = null!;

            public static async Task<OverrideDispatchHarness> CreateAsync(TestDatabase testDb)
            {
                OverrideDispatchHarness harness = new OverrideDispatchHarness();
                harness.Database = testDb.Driver;
                LoggingModule logging = new LoggingModule();
                logging.Settings.EnableConsole = false;
                harness.Settings = CreateRoutingSettings();
                StubGitService git = new StubGitService();
                IDockService dockService = new DockService(logging, testDb.Driver, harness.Settings, git);
                ICaptainService captainService = new CaptainService(logging, testDb.Driver, harness.Settings, git, dockService);
                captainService.OnLaunchAgent = (_, _, _) => Task.FromResult(12345);
                IMissionService missionService = new MissionService(logging, testDb.Driver, harness.Settings, dockService, captainService,
                    resourcePressureAdmission: TestResourcePressure.Unconstrained(harness.Settings));
                IVoyageService voyageService = new VoyageService(logging, testDb.Driver);
                AdmiralService admiral = new AdmiralService(logging, testDb.Driver, harness.Settings, captainService, missionService, voyageService, dockService);
                admiral.OnLaunchAgent = (_, _, _) => Task.FromResult(12345);
                harness.Service = new VoyageDispatchService(testDb.Driver, new SettlingAdmiralService(admiral), logging, null, null, harness.Settings);
                WorkflowProfileService profiles = new WorkflowProfileService(testDb.Driver, logging);
                VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, profiles, logging);
                harness.Preview = new ObjectiveDispatchPreviewService(testDb.Driver, profiles, readiness, git, harness.Settings);

                Vessel vessel = new Vessel("override-dispatch-vessel", "https://github.com/test/repo.git")
                {
                    TenantId = Constants.DefaultTenantId,
                    UserId = Constants.DefaultUserId,
                    DefaultBranch = "main"
                };
                harness.Vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                Captain competing = new Captain("override-competing-worker");
                competing.TenantId = Constants.DefaultTenantId;
                competing.State = CaptainStateEnum.Idle;
                competing.AllowedPersonas = "[\"Worker\"]";
                competing.PreferredPersona = "Worker";
                competing.Tier = CaptainTierEnum.Standard;
                harness.Competing = await testDb.Driver.Captains.CreateAsync(competing).ConfigureAwait(false);
                return harness;
            }

            public async Task<Captain> CreateNamedCaptainAsync(string allowedPersonas)
            {
                Captain named = new Captain("override-named-mux");
                named.TenantId = Constants.DefaultTenantId;
                named.Runtime = AgentRuntimeEnum.Mux;
                named.State = CaptainStateEnum.Idle;
                named.AllowedPersonas = allowedPersonas;
                named.Tier = CaptainTierEnum.Premium;
                return await Database.Captains.CreateAsync(named).ConfigureAwait(false);
            }

            public async Task<Pipeline> CreatePipelineAsync(string name, params string[] personas)
            {
                Pipeline pipeline = new Pipeline(name);
                pipeline.Stages = personas.Select((persona, index) => new PipelineStage(index + 1, persona)).ToList();
                return await Database.Pipelines.CreateAsync(pipeline).ConfigureAwait(false);
            }

            public async Task<VoyageDispatchResult> DispatchAsync(Pipeline? pipeline, List<CaptainAssignmentOverride> assignments, bool useAlias)
            {
                MissionDescription mission = new MissionDescription("Report the tools", "Read-only report of the captain's tools")
                {
                    Mode = "Research"
                };
                if (useAlias) mission.Alias = "report";
                return await Service.DispatchAsync(new SharedVoyageDispatchRequest
                {
                    Title = "Captain assignment voyage",
                    VesselId = Vessel.Id,
                    PipelineId = pipeline?.Id,
                    CodeContextMode = "off",
                    CaptainAssignments = assignments,
                    Missions = new List<MissionDescription> { mission }
                }).ConfigureAwait(false);
            }

            public async Task<ObjectiveDispatchPreview> PreviewAsync(Pipeline? pipeline, List<CaptainAssignmentOverride> assignments)
            {
                Objective objective = new Objective
                {
                    TenantId = Constants.DefaultTenantId,
                    UserId = Constants.DefaultUserId,
                    Title = "Captain assignment preview",
                    VesselIds = new List<string> { Vessel.Id }
                };
                return await Preview.PreviewAsync(
                    AuthContext.Authenticated(Constants.DefaultTenantId, Constants.DefaultUserId, true, true, "UnitTest"),
                    objective,
                    Vessel.Id,
                    pipeline?.Id,
                    assignments,
                    new List<MissionDescription> { new MissionDescription("Report the tools", "Read-only report") { Mode = "Research" } }).ConfigureAwait(false);
            }

            public async Task<Mission> WaitForCaptainAsync(string missionId)
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(5);
                Mission? mission = null;
                while (DateTime.UtcNow < deadline)
                {
                    mission = await Database.Missions.ReadAsync(missionId).ConfigureAwait(false);
                    if (mission != null && !String.IsNullOrEmpty(mission.CaptainId)) return mission;
                    await Task.Delay(25).ConfigureAwait(false);
                }
                return mission ?? throw new TimeoutException("Mission " + missionId + " disappeared");
            }
        }

        private async Task AssertStoredOverrideRoutesWorkerAsync(
            TestDatabase testDb,
            ArmadaSettings settings,
            Vessel vessel,
            string voyageId,
            Captain preferred,
            string entryPoint)
        {
            Voyage? stored = await testDb.Driver.Voyages.ReadAsync(voyageId).ConfigureAwait(false);
            AssertNotNull(stored, entryPoint + " voyage should exist");
            List<CaptainAssignmentOverride> overrides = MissionService.DeserializeCaptainOverrides(stored!.CaptainOverridesJson);
            AssertEqual(1, overrides.Count, entryPoint + " dispatch must store the captain assignment on the voyage row");
            AssertEqual("Worker", overrides[0].Persona, entryPoint + " stored persona");
            AssertEqual(preferred.Id, overrides[0].CaptainId, entryPoint + " stored captain");
            AssertEqual(CaptainTierEnum.Premium, overrides[0].FallbackTier, entryPoint + " stored fallback tier");

            Mission fanOut = new Mission("fan-out worker", "created after dispatch");
            fanOut.TenantId = Constants.DefaultTenantId;
            fanOut.UserId = Constants.DefaultUserId;
            fanOut.VesselId = vessel.Id;
            fanOut.VoyageId = voyageId;
            fanOut.Persona = "Worker";
            fanOut.Status = MissionStatusEnum.Pending;
            fanOut = await testDb.Driver.Missions.CreateAsync(fanOut).ConfigureAwait(false);

            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            StubGitService git = new StubGitService();
            IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
            CaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
            captainService.OnLaunchAgent = (_, _, _) => Task.FromResult(64101);
            MissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService,
                resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));

            bool assigned = await missionService.TryAssignAsync(fanOut, vessel).ConfigureAwait(false);
            AssertTrue(assigned, entryPoint + " fan-out Worker mission should assign");
            Mission? routed = await testDb.Driver.Missions.ReadAsync(fanOut.Id).ConfigureAwait(false);
            AssertEqual(preferred.Id, routed!.RequestedCaptainId, entryPoint + " routing must resolve the stored override as the requested captain");
            AssertEqual(preferred.Id, routed.CaptainId, entryPoint + " routing must assign the stored override's captain");
            AssertEqual(CaptainTierEnum.Premium, routed.Tier, entryPoint + " routing must apply the stored fallback tier");
        }

        private static async Task<Mission> WaitForMissionPrestagedAsync(DatabaseDriver database, string missionId)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                Mission? mission = await database.Missions.ReadAsync(missionId).ConfigureAwait(false);
                if (mission != null && mission.PrestagedFiles != null && mission.PrestagedFiles.Count > 0)
                    return mission;

                await Task.Delay(50).ConfigureAwait(false);
            }

            Mission? final = await database.Missions.ReadAsync(missionId).ConfigureAwait(false);
            return final ?? throw new TimeoutException("Mission " + missionId + " was not prestaged in time");
        }

        private static async Task<List<Mission>> WaitForVoyageMissionsAsync(DatabaseDriver database, string voyageId, int expectedCount)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                List<Mission> missions = await database.Missions.EnumerateByVoyageAsync(voyageId).ConfigureAwait(false);
                if (missions.Count >= expectedCount)
                    return missions;

                await Task.Delay(50).ConfigureAwait(false);
            }

            return await database.Missions.EnumerateByVoyageAsync(voyageId).ConfigureAwait(false);
        }

        private void AssertMissionParity(List<Mission> rest, List<Mission> mcp)
        {
            AssertEqual(rest.Count, mcp.Count, "mission count parity");
            for (int i = 0; i < rest.Count; i++)
            {
                Mission r = rest[i];
                Mission m = mcp[i];
                AssertEqual(r.Title, m.Title, "title parity #" + i);
                AssertEqual(r.Description, m.Description, "description parity #" + i);
                AssertEqual(r.PreferredModel, m.PreferredModel, "preferredModel parity #" + i);
                AssertEqual(r.DependsOnMissionId, m.DependsOnMissionId, "dependsOnMissionId parity #" + i);

                int restPrestaged = r.PrestagedFiles?.Count ?? 0;
                int mcpPrestaged = m.PrestagedFiles?.Count ?? 0;
                AssertEqual(restPrestaged, mcpPrestaged, "prestaged count parity #" + i);
                for (int j = 0; j < restPrestaged; j++)
                {
                    AssertEqual(r.PrestagedFiles![j].DestPath, m.PrestagedFiles![j].DestPath, "prestaged destPath parity #" + i + "." + j);
                    AssertEqual(r.PrestagedFiles![j].SourcePath, m.PrestagedFiles![j].SourcePath, "prestaged sourcePath parity #" + i + "." + j);
                }

                int restPlaybooks = r.SelectedPlaybooks?.Count ?? 0;
                int mcpPlaybooks = m.SelectedPlaybooks?.Count ?? 0;
                AssertEqual(restPlaybooks, mcpPlaybooks, "playbook count parity #" + i);
                for (int j = 0; j < restPlaybooks; j++)
                {
                    AssertEqual(r.SelectedPlaybooks![j].PlaybookId, m.SelectedPlaybooks![j].PlaybookId, "playbook id parity #" + i + "." + j);
                    AssertEqual(r.SelectedPlaybooks![j].DeliveryMode, m.SelectedPlaybooks![j].DeliveryMode, "playbook deliveryMode parity #" + i + "." + j);
                }
            }
        }

        private static async Task<Objective> CreateScopedObjectiveAsync(TestDatabase testDb, string title, string vesselId)
        {
            return await testDb.Driver.Objectives.CreateAsync(new Objective
            {
                TenantId = Constants.DefaultTenantId,
                UserId = Constants.DefaultUserId,
                Title = title,
                Status = ObjectiveStatusEnum.Scoped,
                BacklogState = ObjectiveBacklogStateEnum.ReadyForDispatch,
                VesselIds = new List<string> { vesselId }
            }).ConfigureAwait(false);
        }

        private sealed class CountingEmbeddingClient : IEmbeddingClient
        {
            private int _CallCount;

            public int CallCount => Volatile.Read(ref _CallCount);

            public Task<float[]> EmbedAsync(string text, CancellationToken token = default)
            {
                Interlocked.Increment(ref _CallCount);
                return Task.FromResult(new[] { 1F, 0F });
            }
        }

        private sealed class RecordingAdmiralService : IAdmiralService
        {
            private readonly DatabaseDriver _Database;

            public RecordingAdmiralService(DatabaseDriver database)
            {
                _Database = database;
            }

            public bool DispatchVoyageCalled { get; private set; }

            public int DispatchVoyageCallCount { get; private set; }

            public string? LastPipelineId { get; private set; }

            public List<Mission> CreatedMissions { get; } = new List<Mission>();

            public Func<Captain, Mission, Dock, Task<int>>? OnLaunchAgent { get; set; }
            public Func<Captain, Task>? OnStopAgent { get; set; }
            public Func<Mission, Dock, Task>? OnCaptureDiff { get; set; }
            public Func<Mission, Dock, Task>? OnMissionComplete { get; set; }
            public Func<Voyage, Task>? OnVoyageComplete { get; set; }
            public Func<Mission, Task<bool>>? OnReconcilePullRequest { get; set; }
            public Func<Task<int>>? OnReconcileMergeEntries { get; set; }
            public Func<int, bool>? OnIsProcessExitHandled { get; set; }
            public Func<Task>? AfterVoyageCreateAsync { get; set; }

            public DispatchHold? DispatchHold { get; set; }

            private string? _NextCaptainOverridesJson;

            private bool _NextIsEvaluation;

            public async Task<Voyage> DispatchVoyageQueuedAsync(
                string title,
                string description,
                string vesselId,
                List<MissionDescription> missionDescriptions,
                string? pipelineId,
                List<SelectedPlaybook>? selectedPlaybooks,
                StageSkipRequest? stageSkip,
                List<CaptainAssignmentOverride>? captainOverrides,
                CancellationToken token = default,
                bool isEvaluation = false)
            {
                _NextCaptainOverridesJson = MissionService.SerializeCaptainOverrides(captainOverrides);
                _NextIsEvaluation = isEvaluation;
                try
                {
                    return await ((IAdmiralService)this).DispatchVoyageQueuedAsync(
                        title, description, vesselId, missionDescriptions, pipelineId, selectedPlaybooks, stageSkip, token).ConfigureAwait(false);
                }
                finally
                {
                    _NextCaptainOverridesJson = null;
                    _NextIsEvaluation = false;
                }
            }

            public Task<Voyage> DispatchVoyageAsync(
                string title,
                string description,
                string vesselId,
                List<MissionDescription> missionDescriptions,
                CancellationToken token = default)
            {
                return DispatchVoyageAsync(title, description, vesselId, missionDescriptions, null, null, token);
            }

            public Task<Voyage> DispatchVoyageAsync(
                string title,
                string description,
                string vesselId,
                List<MissionDescription> missionDescriptions,
                List<SelectedPlaybook>? selectedPlaybooks,
                CancellationToken token = default)
            {
                return DispatchVoyageAsync(title, description, vesselId, missionDescriptions, null, selectedPlaybooks, token);
            }

            public Task<Voyage> DispatchVoyageAsync(
                string title,
                string description,
                string vesselId,
                List<MissionDescription> missionDescriptions,
                string? pipelineId,
                CancellationToken token = default)
            {
                return DispatchVoyageAsync(title, description, vesselId, missionDescriptions, pipelineId, null, token);
            }

            public async Task<Voyage> DispatchVoyageAsync(
                string title,
                string description,
                string vesselId,
                List<MissionDescription> missionDescriptions,
                string? pipelineId,
                List<SelectedPlaybook>? selectedPlaybooks,
                CancellationToken token = default)
            {
                DispatchVoyageCalled = true;
                DispatchVoyageCallCount++;
                LastPipelineId = pipelineId;
                Voyage voyage = await _Database.Voyages.CreateAsync(new Voyage(title, description)
                {
                    TenantId = Constants.DefaultTenantId,
                    UserId = Constants.DefaultUserId,
                    CaptainOverridesJson = _NextCaptainOverridesJson,
                    IsEvaluation = _NextIsEvaluation
                }, token).ConfigureAwait(false);

                foreach (MissionDescription md in missionDescriptions)
                {
                    Mission mission = new Mission(md.Title, md.Description);
                    mission.TenantId = Constants.DefaultTenantId;
                    mission.UserId = Constants.DefaultUserId;
                    mission.VoyageId = voyage.Id;
                    mission.VesselId = vesselId;
                    mission.PreferredModel = md.PreferredModel;
                    mission.StartFromRef = md.StartFromRef;
                    mission.DependsOnMissionId = md.DependsOnMissionId;
                    mission.PrestagedFiles = md.PrestagedFiles;
                    mission.SelectedPlaybooks = md.SelectedPlaybooks ?? new List<SelectedPlaybook>();
                    mission.IsEvaluation = voyage.IsEvaluation;
                    mission = await _Database.Missions.CreateAsync(mission, token).ConfigureAwait(false);
                    CreatedMissions.Add(mission);
                }

                if (AfterVoyageCreateAsync != null)
                    await AfterVoyageCreateAsync().ConfigureAwait(false);

                return voyage;
            }

            public async Task<Mission> DispatchMissionAsync(Mission mission, CancellationToken token = default)
            {
                mission = await _Database.Missions.CreateAsync(mission, token).ConfigureAwait(false);
                CreatedMissions.Add(mission);
                return mission;
            }

            public Task<Pipeline?> ResolvePipelineAsync(string? pipelineIdOrName, Vessel vessel, CancellationToken token = default)
            {
                return Task.FromResult<Pipeline?>(null);
            }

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

            public Task HandleProcessExitAsync(int processId, int? exitCode, string captainId, string missionId, CancellationToken token = default)
                => throw new NotImplementedException();
        }

        private sealed class RecordingObjectiveDispatchPreview : IObjectiveDispatchPreviewService
        {
            public ObjectiveDispatchPreview Result { get; set; } = new ObjectiveDispatchPreview { IsReady = true };
            public int CallCount { get; private set; }
            public string? RequestedVesselId { get; private set; }
            public string? RequestedPipelineId { get; private set; }
            public IReadOnlyList<CaptainAssignmentOverride>? CaptainAssignments { get; private set; }
            public IReadOnlyList<MissionDescription>? MissionDescriptions { get; private set; }

            public Task<ObjectiveDispatchPreview> PreviewAsync(
                AuthContext auth,
                Objective objective,
                string? requestedVesselId = null,
                string? requestedPipelineId = null,
                IReadOnlyList<CaptainAssignmentOverride>? captainAssignments = null,
                IReadOnlyList<MissionDescription>? missionDescriptions = null,
                CancellationToken token = default)
            {
                CallCount++;
                RequestedVesselId = requestedVesselId;
                RequestedPipelineId = requestedPipelineId;
                CaptainAssignments = captainAssignments;
                MissionDescriptions = missionDescriptions;
                return Task.FromResult(Result);
            }
        }

        private sealed class PipelinePersistingAdmiralService : IAdmiralService
        {
            private readonly DatabaseDriver _Database;
            private readonly Pipeline? _Pipeline;

            public PipelinePersistingAdmiralService(DatabaseDriver database, Pipeline? pipeline)
            {
                _Database = database;
                _Pipeline = pipeline;
            }

            public List<Mission> CreatedMissions { get; } = new List<Mission>();

            public Func<Captain, Mission, Dock, Task<int>>? OnLaunchAgent { get; set; }
            public Func<Captain, Task>? OnStopAgent { get; set; }
            public Func<Mission, Dock, Task>? OnCaptureDiff { get; set; }
            public Func<Mission, Dock, Task>? OnMissionComplete { get; set; }
            public Func<Voyage, Task>? OnVoyageComplete { get; set; }
            public Func<Mission, Task<bool>>? OnReconcilePullRequest { get; set; }
            public Func<Task<int>>? OnReconcileMergeEntries { get; set; }
            public Func<int, bool>? OnIsProcessExitHandled { get; set; }

            public async Task<Mission> DispatchMissionAsync(Mission mission, CancellationToken token = default)
            {
                mission = await _Database.Missions.CreateAsync(mission, token).ConfigureAwait(false);
                CreatedMissions.Add(mission);
                return mission;
            }

            public Task<Pipeline?> ResolvePipelineAsync(string? pipelineIdOrName, Vessel vessel, CancellationToken token = default)
            {
                return Task.FromResult<Pipeline?>(_Pipeline);
            }

            public Task<Voyage> DispatchVoyageAsync(string title, string description, string vesselId, List<MissionDescription> missionDescriptions, CancellationToken token = default)
                => throw new NotImplementedException();
            public Task<Voyage> DispatchVoyageAsync(string title, string description, string vesselId, List<MissionDescription> missionDescriptions, List<SelectedPlaybook>? selectedPlaybooks, CancellationToken token = default)
                => throw new NotImplementedException();
            public Task<Voyage> DispatchVoyageAsync(string title, string description, string vesselId, List<MissionDescription> missionDescriptions, string? pipelineId, CancellationToken token = default)
                => throw new NotImplementedException();
            public Task<Voyage> DispatchVoyageAsync(string title, string description, string vesselId, List<MissionDescription> missionDescriptions, string? pipelineId, List<SelectedPlaybook>? selectedPlaybooks, CancellationToken token = default)
                => throw new NotImplementedException();
            public Task<ArmadaStatus> GetStatusAsync(CancellationToken token = default) => throw new NotImplementedException();
            public Task RecallCaptainAsync(string captainId, CancellationToken token = default) => throw new NotImplementedException();
            public Task RecallAllAsync(CancellationToken token = default) => throw new NotImplementedException();
            public Task StopAllAgentProcessesAsync(CancellationToken token = default) => Task.CompletedTask;
            public Task HealthCheckAsync(CancellationToken token = default) => throw new NotImplementedException();
            public Task CleanupStaleCaptainsAsync(CancellationToken token = default) => throw new NotImplementedException();
            public Task HandleProcessExitAsync(int processId, int? exitCode, string captainId, string missionId, CancellationToken token = default)
                => throw new NotImplementedException();
        }

        private sealed class RecordingCodeIndexService : ICodeIndexService
        {
            public List<string> StatusRequests { get; } = new List<string>();
            public List<ContextPackRequest> CacheRequests { get; } = new List<ContextPackRequest>();
            public List<ContextPackRequest> BuildRequests { get; } = new List<ContextPackRequest>();

            public ContextPackResponse? CachedResponse { get; set; }
            public ContextPackResponse BuildResponse { get; set; } = new ContextPackResponse();

            public Task<CodeIndexStatus> GetStatusAsync(string vesselId, CancellationToken token = default)
            {
                StatusRequests.Add(vesselId);
                return Task.FromResult(new CodeIndexStatus { VesselId = vesselId });
            }

            public Task<CodeIndexStatus> UpdateAsync(string vesselId, CancellationToken token = default)
                => throw new NotImplementedException();

            public Task<CodeSearchResponse> SearchAsync(CodeSearchRequest request, CancellationToken token = default)
                => throw new NotImplementedException();

            public Task<ContextPackResponse> BuildContextPackAsync(ContextPackRequest request, CancellationToken token = default)
            {
                BuildRequests.Add(request);
                return Task.FromResult(BuildResponse);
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
            {
                CacheRequests.Add(request);
                return Task.FromResult(CachedResponse);
            }
        }

        private sealed class SlowCodeIndexService : ICodeIndexService
        {
            public TaskCompletionSource<bool> BuildStarted { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<bool> ReleaseBuild { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<bool> BuildCompleted { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public List<ContextPackRequest> BuildRequests { get; } = new List<ContextPackRequest>();

            public Task<CodeIndexStatus> GetStatusAsync(string vesselId, CancellationToken token = default)
                => Task.FromResult(new CodeIndexStatus { VesselId = vesselId });

            public Task<CodeIndexStatus> UpdateAsync(string vesselId, CancellationToken token = default)
                => throw new NotImplementedException();

            public Task<CodeSearchResponse> SearchAsync(CodeSearchRequest request, CancellationToken token = default)
                => throw new NotImplementedException();

            public Task<FleetCodeSearchResponse> SearchFleetAsync(FleetCodeSearchRequest request, CancellationToken token = default)
                => throw new NotImplementedException();

            public async Task<ContextPackResponse> BuildContextPackAsync(ContextPackRequest request, CancellationToken token = default)
            {
                BuildRequests.Add(request);
                BuildStarted.TrySetResult(true);
                await ReleaseBuild.Task.ConfigureAwait(false);
                BuildCompleted.TrySetResult(true);
                return new ContextPackResponse
                {
                    PrestagedFiles = new List<PrestagedFile>
                    {
                        new PrestagedFile(Path.Combine(Path.GetTempPath(), "deferred-context-pack.md"), "_briefing/context-pack.md")
                    }
                };
            }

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
