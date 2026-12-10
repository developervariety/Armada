namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Server;
    using Armada.Server.Mcp;
    using Armada.Server.WebSocket;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using TestResourcePressure = global::Test.Shared.Infrastructure.TestResourcePressure;

    /// <summary>
    /// Covers report-only dispatch: a Research objective must run its missions read-only however it is
    /// dispatched, so its Judge accepts a sound no-commit report instead of failing it for an empty
    /// diff. The autonomous scheduler already derived the mode from the objective Kind; the residual
    /// bug was that the operator dispatch path did not, so a Research objective linked to an
    /// <c>armada_dispatch</c> produced Implementation missions on an Implementation pipeline. These
    /// tests pin the single shared derivation rule, the operator path deriving from the linked
    /// objective, and complete read-only pipeline stage materialization. They also pin operator-confirmed
    /// stage skips: every dispatch surface drops the named stages through one shared rule, re-links the
    /// remaining stages across the gap, and refuses the Judge and unknown persona names.
    /// </summary>
    public sealed class DispatchObjectiveModeTests : TestSuite
    {
        /// <summary>Suite name.</summary>
        public override string Name => "Dispatch Objective Mode Derivation";

        /// <summary>Run the suite.</summary>
        protected override async Task RunTestsAsync()
        {
            await RunTest("Objective start ref is inherited through standard and alias dispatch", async () =>
            {
                foreach (bool aliases in new[] { false, true })
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                        Objective objective = await CreateObjectiveAsync(testDb, "Continue accepted work", ObjectiveKindEnum.Feature).ConfigureAwait(false);
                        objective.StartFromRef = "recover/accepted";
                        await testDb.Driver.Objectives.UpdateAsync(objective).ConfigureAwait(false);
                        harness.Git.RevisionCommitShaResult = new string('a', 40);
                        VoyageDispatchResult result = await harness.NewDispatchService().DispatchAsync(new SharedVoyageDispatchRequest
                        {
                            Title = "Continue", VesselId = harness.Vessel.Id, CodeContextMode = "off",
                            ObjectiveId = objective.Id, ObjectiveAuthContext = McpTestCaller.Operator,
                            Missions = new List<MissionDescription>
                            {
                                new MissionDescription("Root", "Continue accepted work") { Alias = aliases ? "root" : null }
                            }
                        }).ConfigureAwait(false);
                        AssertTrue(result.Succeeded, JsonSerializer.Serialize(result.Value));
                        List<Mission> created = await testDb.Driver.Missions.EnumerateByVoyageAsync(result.Voyage!.Id).ConfigureAwait(false);
                        AssertEqual(new string('a', 40), created.Single().StartFromRef, "objective ref reaches root in both transports");
                        AssertContains(new string('a', 40), JsonSerializer.Serialize(result.Value));
                        List<ArmadaEvent> events = await testDb.Driver.Events.EnumerateByTypeAsync("mission.start_ref_resolved", 50).ConfigureAwait(false);
                        AssertTrue(events.Any(item => item.MissionId == created.Single().Id), "root has durable start-ref evidence");
                    }
                }
            });

            await RunTest("FromObjectiveKind: Research is read-only, every other Kind is the Implementation default", () =>
            {
                AssertEqual("Research", MissionModes.FromObjectiveKind(ObjectiveKindEnum.Research),
                    "A Research objective must derive the read-only Research mode.");
                AssertNull(MissionModes.FromObjectiveKind(ObjectiveKindEnum.Feature), "Feature keeps the Implementation default.");
                AssertNull(MissionModes.FromObjectiveKind(ObjectiveKindEnum.Bug), "Bug keeps the Implementation default.");
                AssertNull(MissionModes.FromObjectiveKind(ObjectiveKindEnum.Refactor), "Refactor keeps the Implementation default.");
                AssertNull(MissionModes.FromObjectiveKind(ObjectiveKindEnum.Chore), "Chore keeps the Implementation default.");
                AssertNull(MissionModes.FromObjectiveKind(ObjectiveKindEnum.Initiative), "Initiative keeps the Implementation default.");
                return Task.CompletedTask;
            });

            await RunTest("The scheduler and operator paths share one derivation rule", () =>
            {
                // The scheduler helper must delegate to the shared rule, so a Research objective is
                // judged the same way whether the scheduler or an operator dispatched it.
                AssertEqual(MissionModes.FromObjectiveKind(ObjectiveKindEnum.Research),
                    AutonomousObjectiveScheduler.DeriveMissionMode(ObjectiveKindEnum.Research),
                    "The scheduler derivation must match the shared rule for Research.");
                AssertEqual(MissionModes.FromObjectiveKind(ObjectiveKindEnum.Feature),
                    AutonomousObjectiveScheduler.DeriveMissionMode(ObjectiveKindEnum.Feature),
                    "The scheduler derivation must match the shared rule for Feature.");
                return Task.CompletedTask;
            });

            await RunTest("Operator dispatch of a Research objective runs its unset-mode missions read-only", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    Objective research = await CreateObjectiveAsync(testDb, "Report on the login flow", ObjectiveKindEnum.Research).ConfigureAwait(false);

                    List<MissionDescription> missions = new List<MissionDescription>
                    {
                        new MissionDescription("Survey the login flow", "Inspect the repository and report findings.")
                    };
                    VoyageDispatchService service = harness.NewDispatchService();
                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "research dispatch",
                        VesselId = harness.Vessel.Id,
                        CodeContextMode = "off",
                        ObjectiveId = research.Id,
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        Missions = missions
                    };

                    VoyageDispatchResult result = await service.DispatchAsync(request).ConfigureAwait(false);
                    AssertTrue(result.Succeeded, "research dispatch should succeed");

                    List<Mission> created = await testDb.Driver.Missions.EnumerateByVoyageAsync(result.Voyage!.Id).ConfigureAwait(false);
                    AssertEqual(1, created.Count, "one mission should be created");
                    AssertEqual(MissionModeEnum.Research, created[0].Mode,
                        "a Research objective must make its unset-mode mission read-only so the Judge accepts a no-commit report");
                    AssertTrue(created[0].IsReadOnlyMode, "the created mission must be read-only");
                }
            });

            await RunTest("Operator dispatch of a non-Research objective keeps the Implementation default", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    Objective feature = await CreateObjectiveAsync(testDb, "Add the login flow", ObjectiveKindEnum.Feature).ConfigureAwait(false);

                    VoyageDispatchService service = harness.NewDispatchService();
                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "feature dispatch",
                        VesselId = harness.Vessel.Id,
                        CodeContextMode = "off",
                        ObjectiveId = feature.Id,
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        Missions = new List<MissionDescription> { new MissionDescription("Build it", "Implement the feature.") }
                    };

                    VoyageDispatchResult result = await service.DispatchAsync(request).ConfigureAwait(false);
                    AssertTrue(result.Succeeded, "feature dispatch should succeed");

                    List<Mission> created = await testDb.Driver.Missions.EnumerateByVoyageAsync(result.Voyage!.Id).ConfigureAwait(false);
                    AssertEqual(1, created.Count, "one mission should be created");
                    AssertEqual(MissionModeEnum.Implementation, created[0].Mode,
                        "a Feature objective must keep the Implementation default");
                }
            });

            await RunTest("Operator dispatch appends the authoritative objective brief once", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    Vessel referenceSource = await testDb.Driver.Vessels.CreateAsync(new Vessel("ReferenceSource", "https://example.test/reference-source.git")).ConfigureAwait(false);
                    harness.Vessel.SiblingRepos = JsonSerializer.Serialize(new List<SiblingRepo>
                    {
                        new SiblingRepo { VesselRef = referenceSource.Id, RelativePath = "../ReferenceSource" }
                    });
                    await testDb.Driver.Vessels.UpdateAsync(harness.Vessel).ConfigureAwait(false);
                    Objective objective = await CreateObjectiveAsync(testDb, "Prepared operator dispatch", ObjectiveKindEnum.Feature).ConfigureAwait(false);
                    objective.Preparation = new ObjectivePreparation
                    {
                        RequiredSiblingInputs = new List<ObjectivePreparationSiblingInput>
                        {
                            new ObjectivePreparationSiblingInput { VesselRef = referenceSource.Name, RelativePath = "../ReferenceSource" }
                        },
                        Claims = new List<ObjectivePreparationClaim>
                        {
                            new ObjectivePreparationClaim
                            {
                                Kind = ObjectivePreparationClaimKindEnum.ReuseType,
                                Text = "Reuse ObjectiveBriefRenderer."
                            }
                        }
                    };
                    await testDb.Driver.Objectives.UpdateAsync(objective).ConfigureAwait(false);

                    VoyageDispatchService service = harness.NewDispatchService();
                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "prepared operator dispatch",
                        VesselId = harness.Vessel.Id,
                        CodeContextMode = "off",
                        ObjectiveId = objective.Id,
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("Build prepared change", "Keep this operator instruction.")
                        }
                    };

                    VoyageDispatchResult result = await service.DispatchAsync(request).ConfigureAwait(false);
                    AssertTrue(result.Succeeded, "prepared operator dispatch should succeed");

                    List<Mission> created = await testDb.Driver.Missions.EnumerateByVoyageAsync(result.Voyage!.Id).ConfigureAwait(false);
                    AssertEqual(1, created.Count, "one mission should be created");
                    AssertContains("Keep this operator instruction.", created[0].Description,
                        "The shared brief must preserve operator-specific instructions.");
                    AssertContains("Reuse ObjectiveBriefRenderer.", created[0].Description,
                        "The linked objective's prepared research must reach the operator mission.");
                    AssertContains("vessel `ReferenceSource` at `../ReferenceSource`", created[0].Description,
                        "Structured sibling preparation must reach the operator mission.");
                    AssertEqual(1, CountOccurrences(created[0].Description, "<!-- armada-objective-brief:"),
                        "The operator path must append one authoritative objective brief.");
                    AssertEqual("Keep this operator instruction.", request.Missions[0].Description,
                        "Objective enrichment must not mutate caller input used by a retry.");
                    AssertNull(request.Missions[0].StartFromRef,
                        "Objective defaults must not write inherited values into caller input.");
                }
            });

            await RunTest("An explicit mission mode wins over the linked objective Kind", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    Objective research = await CreateObjectiveAsync(testDb, "Report, but this mission implements", ObjectiveKindEnum.Research).ConfigureAwait(false);

                    VoyageDispatchService service = harness.NewDispatchService();
                    SharedVoyageDispatchRequest request = new SharedVoyageDispatchRequest
                    {
                        Title = "explicit-mode dispatch",
                        VesselId = harness.Vessel.Id,
                        CodeContextMode = "off",
                        ObjectiveId = research.Id,
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("Implement anyway", "The operator set this mission to implement.")
                            {
                                Mode = MissionModeEnum.Implementation.ToString()
                            }
                        }
                    };

                    VoyageDispatchResult result = await service.DispatchAsync(request).ConfigureAwait(false);
                    AssertTrue(result.Succeeded, "explicit-mode dispatch should succeed");

                    List<Mission> created = await testDb.Driver.Missions.EnumerateByVoyageAsync(result.Voyage!.Id).ConfigureAwait(false);
                    AssertEqual(1, created.Count, "one mission should be created");
                    AssertEqual(MissionModeEnum.Implementation, created[0].Mode,
                        "an explicit per-mission mode must win over the objective-derived mode");
                }
            });

            await RunTest("Operator dispatch rejects an objective prepared for another vessel", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    Objective objective = await CreateObjectiveAsync(testDb, "Wrong target", ObjectiveKindEnum.Feature).ConfigureAwait(false);
                    objective.VesselIds = new List<string> { "vsl_other_target", "vsl_other_history" };
                    objective.Preparation = new ObjectivePreparation();
                    await testDb.Driver.Objectives.UpdateAsync(objective).ConfigureAwait(false);

                    VoyageDispatchResult result = await harness.NewDispatchService().DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "mismatched dispatch",
                        VesselId = harness.Vessel.Id,
                        CodeContextMode = "off",
                        ObjectiveId = objective.Id,
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("Do not create", "This mission targets the wrong vessel.")
                        }
                    }).ConfigureAwait(false);

                    AssertFalse(result.Succeeded, "A mismatched objective target must fail before voyage creation.");
                    AssertContains("objective_vessel_mismatch", JsonSerializer.Serialize(result.Value));
                }
            });

            await RunTest("A Research mission on a Tested pipeline preserves every stage and dependency", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    Pipeline tested = await CreateTestedPipelineAsync(testDb).ConfigureAwait(false);

                    List<MissionDescription> missions = new List<MissionDescription>
                    {
                        new MissionDescription("Report through the pipeline", "Inspect and report.")
                        {
                            Mode = MissionModeEnum.Research.ToString()
                        }
                    };

                    Voyage voyage = await harness.Admiral.DispatchVoyageAsync(
                        "research pipeline voyage", "report only", harness.Vessel.Id, missions, tested.Id).ConfigureAwait(false);

                    List<Mission> created = await testDb.Driver.Missions.EnumerateByVoyageAsync(voyage.Id).ConfigureAwait(false);
                    List<Mission> ordered = created.OrderBy(m => m.StageOrder).ToList();

                    AssertEqual(3, ordered.Count, "a read-only mission must preserve every declared pipeline stage");
                    AssertEqual("Worker", ordered[0].Persona, "the Worker stage must be first");
                    AssertEqual("TestEngineer", ordered[1].Persona, "the TestEngineer verification stage must be preserved");
                    AssertEqual("Judge", ordered[2].Persona, "the Judge review stage must be preserved");
                    AssertNull(ordered[0].DependsOnMissionId, "the first stage must have no dependency");
                    AssertEqual(ordered[0].Id, ordered[1].DependsOnMissionId, "the TestEngineer must depend on Worker");
                    AssertEqual(ordered[1].Id, ordered[2].DependsOnMissionId, "the Judge must depend on TestEngineer");
                    AssertTrue(created.All(m => m.IsReadOnlyMode),
                        "every materialized stage of a Research mission must be read-only");
                }
            });

            await RunTest("Autonomous and operator dispatch preserve the ReferencePortingTested graph", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    await TestDatabaseHelper.SeedEligibleDispatchCaptainAsync(testDb, harness.Vessel, "Worker", "PortingReferenceAnalyst", "TestEngineer", "Judge").ConfigureAwait(false);
                    Pipeline referencePipeline = new Pipeline("ReferencePortingTested");
                    referencePipeline.Stages = new List<PipelineStage>
                    {
                        new PipelineStage(1, "Worker"),
                        new PipelineStage(2, "PortingReferenceAnalyst"),
                        new PipelineStage(3, "TestEngineer"),
                        new PipelineStage(4, "Judge")
                    };
                    referencePipeline = await testDb.Driver.Pipelines.CreateAsync(referencePipeline).ConfigureAwait(false);

                    MissionModeEnum[] readOnlyModes = new[] { MissionModeEnum.Audit, MissionModeEnum.Research };
                    foreach (MissionModeEnum mode in readOnlyModes)
                    {
                        List<MissionDescription> autonomousDescriptions = new List<MissionDescription>
                        {
                            new MissionDescription(mode + " through the reference pipeline", "Inspect and report.")
                            {
                                Mode = mode.ToString()
                            }
                        };
                        Voyage autonomousVoyage = await harness.Admiral.DispatchVoyageAsync(
                            "autonomous " + mode + " reference voyage", "report only", harness.Vessel.Id,
                            autonomousDescriptions, referencePipeline.Id).ConfigureAwait(false);

                        VoyageDispatchResult operatorResult = await harness.NewDispatchService().DispatchAsync(
                            new SharedVoyageDispatchRequest
                            {
                                Title = "operator " + mode + " reference voyage",
                                VesselId = harness.Vessel.Id,
                                PipelineId = referencePipeline.Id,
                                CodeContextMode = "off",
                                Missions = new List<MissionDescription>
                                {
                                    new MissionDescription(mode + " through the reference pipeline", "Inspect and report.")
                                    {
                                        Mode = mode.ToString()
                                    }
                                }
                            }).ConfigureAwait(false);

                        AssertTrue(operatorResult.Succeeded, mode + " operator dispatch should succeed");
                        List<Mission> autonomousMissions = await testDb.Driver.Missions
                            .EnumerateByVoyageAsync(autonomousVoyage.Id).ConfigureAwait(false);
                        List<Mission> operatorMissions = await testDb.Driver.Missions
                            .EnumerateByVoyageAsync(operatorResult.Voyage!.Id).ConfigureAwait(false);

                        string autonomousGraph = String.Join(";", DescribePipelineGraph(autonomousMissions));
                        string operatorGraph = String.Join(";", DescribePipelineGraph(operatorMissions));
                        AssertEqual("Worker|1|none;PortingReferenceAnalyst|2|Worker;TestEngineer|3|PortingReferenceAnalyst;Judge|4|TestEngineer",
                            autonomousGraph, mode + " autonomous dispatch must persist the complete ordered graph");
                        AssertEqual(autonomousGraph, operatorGraph,
                            mode + " autonomous and operator dispatch must persist equivalent stage dependencies");
                        AssertTrue(autonomousMissions.All(m => m.IsReadOnlyMode),
                            mode + " must remain read-only across every autonomous stage");
                        AssertTrue(operatorMissions.All(m => m.IsReadOnlyMode),
                            mode + " must remain read-only across every operator stage");
                    }
                }
            });

            await RunTest("Operator dispatch with skipStages TestEngineer drops the stage and links the Judge to the Worker", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    await TestDatabaseHelper.SeedEligibleDispatchCaptainAsync(testDb, harness.Vessel, "Worker", "PortingReferenceAnalyst", "TestEngineer", "Judge").ConfigureAwait(false);
                    Pipeline tested = await CreateTestedPipelineAsync(testDb).ConfigureAwait(false);

                    VoyageDispatchResult result = await harness.NewDispatchService().DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "skip test engineer",
                        VesselId = harness.Vessel.Id,
                        PipelineId = tested.Id,
                        CodeContextMode = "off",
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        SkipStages = new List<string> { "TestEngineer" },
                        SkipStagesReason = "docs-only change",
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("Update the guide", "Docs-only change.")
                        }
                    }).ConfigureAwait(false);

                    AssertTrue(result.Succeeded, "dispatch with a skipped stage should succeed: " + JsonSerializer.Serialize(result.Value));
                    List<Mission> created = await testDb.Driver.Missions.EnumerateByVoyageAsync(result.Voyage!.Id).ConfigureAwait(false);
                    AssertEqual("Worker|1|none;Judge|3|Worker", String.Join(";", DescribePipelineGraph(created)),
                        "the TestEngineer stage must be dropped and the Judge must depend on the Worker across the gap");
                }
            });

            await RunTest("A skipped stage records voyage.stage_skipped with persona, reason and confirmer", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    await TestDatabaseHelper.SeedEligibleDispatchCaptainAsync(testDb, harness.Vessel, "Worker", "PortingReferenceAnalyst", "TestEngineer", "Judge").ConfigureAwait(false);
                    Pipeline tested = await CreateTestedPipelineAsync(testDb).ConfigureAwait(false);

                    VoyageDispatchResult result = await harness.NewDispatchService().DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "skip event",
                        VesselId = harness.Vessel.Id,
                        PipelineId = tested.Id,
                        CodeContextMode = "off",
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        SkipStages = new List<string> { "TestEngineer" },
                        SkipStagesReason = "docs-only change",
                        Missions = new List<MissionDescription> { new MissionDescription("Update the guide", "Docs-only change.") }
                    }).ConfigureAwait(false);
                    AssertTrue(result.Succeeded, "dispatch should succeed");

                    List<ArmadaEvent> events = await testDb.Driver.Events
                        .EnumerateByTypeAsync(PipelineStageSkip.StageSkippedEventType).ConfigureAwait(false);
                    AssertEqual(1, events.Count, "one event per skipped stage");
                    AssertEqual(result.Voyage!.Id, events[0].VoyageId, "the event names the voyage");
                    string payload = events[0].Payload ?? String.Empty;
                    AssertContains("TestEngineer", payload, "the event names the persona");
                    AssertContains("docs-only change", payload, "the event carries the reason");
                    AssertContains(PipelineStageSkip.DescribeConfirmer(McpTestCaller.Operator), payload, "the event names who confirmed the skip");
                }
            });

            await RunTest("skipStages naming the Judge is refused by name and creates no voyage", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    Pipeline tested = await CreateTestedPipelineAsync(testDb).ConfigureAwait(false);

                    VoyageDispatchResult result = await harness.NewDispatchService().DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "skip judge",
                        VesselId = harness.Vessel.Id,
                        PipelineId = tested.Id,
                        CodeContextMode = "off",
                        SkipStages = new List<string> { "Judge" },
                        Missions = new List<MissionDescription> { new MissionDescription("Change it", "Implement.") }
                    }).ConfigureAwait(false);

                    AssertFalse(result.Succeeded, "skipping the Judge must be refused");
                    AssertContains(PipelineStageSkip.JudgeRefusedCode, JsonSerializer.Serialize(result.Value));
                    List<Voyage> voyages = await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false);
                    AssertEqual(0, voyages.Count, "a refused skip leaves no voyage behind");

                    bool admiralRefused = false;
                    try
                    {
                        await harness.Admiral.DispatchVoyageAsync("skip judge", "direct", harness.Vessel.Id,
                            new List<MissionDescription> { new MissionDescription("Change it", "Implement.") },
                            tested.Id, null, new StageSkipRequest { Stages = new List<string> { "judge" }, ConfirmedBy = "operator" }).ConfigureAwait(false);
                    }
                    catch (StageSkipRefusedException refused)
                    {
                        admiralRefused = refused.Code == PipelineStageSkip.JudgeRefusedCode;
                    }
                    AssertTrue(admiralRefused, "the admiral materialisation layer refuses the Judge too, case-insensitively");
                }
            });

            await RunTest("skipStages naming a persona outside the pipeline is refused by name", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    await TestDatabaseHelper.SeedEligibleDispatchCaptainAsync(testDb, harness.Vessel, "Worker", "PortingReferenceAnalyst", "TestEngineer", "Judge").ConfigureAwait(false);
                    Pipeline tested = await CreateTestedPipelineAsync(testDb).ConfigureAwait(false);

                    VoyageDispatchResult result = await harness.NewDispatchService().DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "skip unknown",
                        VesselId = harness.Vessel.Id,
                        PipelineId = tested.Id,
                        CodeContextMode = "off",
                        SkipStages = new List<string> { "Usability Engineer" },
                        Missions = new List<MissionDescription> { new MissionDescription("Change it", "Implement.") }
                    }).ConfigureAwait(false);

                    AssertFalse(result.Succeeded, "an unknown persona must be refused");
                    string body = JsonSerializer.Serialize(result.Value);
                    AssertContains(PipelineStageSkip.UnknownPersonaCode, body);
                    AssertContains("Usability Engineer", body, "the refusal names the persona");
                    List<Voyage> voyages = await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false);
                    AssertEqual(0, voyages.Count, "a refused skip leaves no voyage behind");
                }
            });

            await RunTest("skipStages names a spaced stage by its persona identifier form", async () =>
            {
                Pipeline product = new Pipeline("ProductExample");
                product.Stages = new List<PipelineStage>
                {
                    new PipelineStage(1, "Product Manager"),
                    new PipelineStage(2, PersonaCatalog.Worker),
                    new PipelineStage(3, "Usability Engineer"),
                    new PipelineStage(4, PersonaCatalog.Judge)
                };

                PipelineStageSkipResult result = PipelineStageSkip.Apply(product, new StageSkipRequest
                {
                    Stages = new List<string> { "ProductManager", "usability engineer" },
                    ConfirmedBy = "operator"
                });

                AssertEqual(2, result.SkippedStages.Count, "both spaced stages are skipped");
                AssertEqual("Product Manager", result.SkippedStages[0].PersonaName);
                AssertEqual("Usability Engineer", result.SkippedStages[1].PersonaName);
                AssertEqual(2, result.Pipeline!.Stages.Count, "the Worker and the Judge remain");
                await Task.CompletedTask.ConfigureAwait(false);
            });

            await RunTest("skipStages naming a persona that two stages share is refused as ambiguous", async () =>
            {
                Pipeline revise = new Pipeline("ReviseExample");
                revise.Stages = new List<PipelineStage>
                {
                    new PipelineStage(1, PersonaCatalog.Worker),
                    new PipelineStage(2, "Usability Engineer"),
                    new PipelineStage(3, "TestEngineer"),
                    new PipelineStage(4, PersonaCatalog.Worker),
                    new PipelineStage(5, PersonaCatalog.Judge)
                };

                string? code = null;
                string message = "";
                try
                {
                    PipelineStageSkip.Apply(revise, new StageSkipRequest
                    {
                        Stages = new List<string> { "worker" },
                        ConfirmedBy = "operator"
                    });
                }
                catch (StageSkipRefusedException refused)
                {
                    code = refused.Code;
                    message = refused.Message;
                }

                AssertEqual("stage_skip_ambiguous_persona", code ?? "(no refusal)",
                    "a name that matches two stages cannot say which one to skip, so the request is refused");
                AssertContains("Worker", message, "the refusal names the persona");
                AssertContains("Worker#2", message, "the refusal says how to name one of the stages");

                PipelineStageSkipResult unique = PipelineStageSkip.Apply(revise, new StageSkipRequest
                {
                    Stages = new List<string> { "TestEngineer" },
                    ConfirmedBy = "operator"
                });
                AssertEqual(1, unique.SkippedStages.Count, "a name that matches one stage still skips it");
                AssertEqual(4, unique.Pipeline!.Stages.Count, "both Worker stages are kept");
                await Task.CompletedTask.ConfigureAwait(false);
            });

            await RunTest("skipStages drops one of two Worker stages named by order or occurrence and chains the Judge to the other", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    await TestDatabaseHelper.SeedEligibleDispatchCaptainAsync(testDb, harness.Vessel,
                        "Architect", "Worker", "TestEngineer", "Linter", "Judge", "Recorder").ConfigureAwait(false);
                    Pipeline revise = new Pipeline("ReviseRecordedExample");
                    revise.Stages = new List<PipelineStage>
                    {
                        new PipelineStage(1, "Architect"),
                        new PipelineStage(2, PersonaCatalog.Worker),
                        new PipelineStage(3, "TestEngineer"),
                        new PipelineStage(4, "Linter"),
                        new PipelineStage(5, PersonaCatalog.Worker),
                        new PipelineStage(6, PersonaCatalog.Judge),
                        new PipelineStage(7, "Recorder")
                    };
                    revise = await testDb.Driver.Pipelines.CreateAsync(revise).ConfigureAwait(false);

                    foreach (string reviseWorker in new[] { "Worker#2", "5", "#5" })
                    {
                        VoyageDispatchResult result = await harness.NewDispatchService().DispatchAsync(new SharedVoyageDispatchRequest
                        {
                            Title = "skip the revising Worker as " + reviseWorker,
                            VesselId = harness.Vessel.Id,
                            PipelineId = revise.Id,
                            CodeContextMode = "off",
                            SkipStages = new List<string> { "Recorder", "Architect", "TestEngineer", "Linter", reviseWorker },
                            Missions = new List<MissionDescription> { new MissionDescription("Merge main", "Merge and prove.") }
                        }).ConfigureAwait(false);

                        AssertTrue(result.Succeeded, reviseWorker + " names one stage, so the dispatch succeeds: " + JsonSerializer.Serialize(result.Value));
                        List<Mission> created = await testDb.Driver.Missions.EnumerateByVoyageAsync(result.Voyage!.Id).ConfigureAwait(false);
                        AssertEqual("Worker|2|none;Judge|6|Worker", String.Join(";", DescribePipelineGraph(created)),
                            reviseWorker + " drops only the second Worker; the Judge depends on the first");
                    }

                    VoyageDispatchResult ambiguous = await harness.NewDispatchService().DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "bare Worker",
                        VesselId = harness.Vessel.Id,
                        PipelineId = revise.Id,
                        CodeContextMode = "off",
                        SkipStages = new List<string> { "Worker" },
                        Missions = new List<MissionDescription> { new MissionDescription("Merge main", "Merge and prove.") }
                    }).ConfigureAwait(false);
                    AssertFalse(ambiguous.Succeeded, "a bare persona name that two stages carry is still refused");
                    AssertContains(PipelineStageSkip.AmbiguousPersonaCode, JsonSerializer.Serialize(ambiguous.Value));

                    VoyageDispatchResult judgeByOrder = await harness.NewDispatchService().DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "Judge by order",
                        VesselId = harness.Vessel.Id,
                        PipelineId = revise.Id,
                        CodeContextMode = "off",
                        SkipStages = new List<string> { "6" },
                        Missions = new List<MissionDescription> { new MissionDescription("Merge main", "Merge and prove.") }
                    }).ConfigureAwait(false);
                    AssertFalse(judgeByOrder.Succeeded, "the Judge cannot be skipped by its order either");
                    AssertContains(PipelineStageSkip.JudgeRefusedCode, JsonSerializer.Serialize(judgeByOrder.Value));
                }
            });

            await RunTest("A stored objective skip of a stage the chosen pipeline lacks is dropped and reported, while a request naming it is refused", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    await TestDatabaseHelper.SeedEligibleDispatchCaptainAsync(testDb, harness.Vessel, "Worker", "Judge").ConfigureAwait(false);
                    IObjectiveDispatchPreviewService preview = await harness.CreatePreviewAsync().ConfigureAwait(false);
                    Pipeline reviewed = new Pipeline("ReviewedExample");
                    reviewed.Stages = new List<PipelineStage>
                    {
                        new PipelineStage(1, PersonaCatalog.Worker),
                        new PipelineStage(2, PersonaCatalog.Judge)
                    };
                    reviewed = await testDb.Driver.Pipelines.CreateAsync(reviewed).ConfigureAwait(false);

                    Objective objective = await CreateObjectiveWithStoredSkipAsync(testDb, harness.Vessel, "Stored default skip", "Recorder").ConfigureAwait(false);

                    VoyageDispatchResult inherited = await harness.NewDispatchService(preview).DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "dispatch without skipStages",
                        VesselId = harness.Vessel.Id,
                        PipelineId = reviewed.Id,
                        CodeContextMode = "off",
                        ObjectiveId = objective.Id,
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        Missions = new List<MissionDescription> { new MissionDescription("Change", "Change and prove.") }
                    }).ConfigureAwait(false);

                    AssertTrue(inherited.Succeeded, "a stored default naming a stage the pipeline lacks does not refuse the dispatch: "
                        + JsonSerializer.Serialize(inherited.Value));
                    List<Mission> created = await testDb.Driver.Missions.EnumerateByVoyageAsync(inherited.Voyage!.Id).ConfigureAwait(false);
                    AssertEqual("Worker|1|none;Judge|2|Worker", String.Join(";", DescribePipelineGraph(created)),
                        "every stage of the chosen pipeline runs");
                    List<ArmadaEvent> dropped = (await testDb.Driver.Events
                        .EnumerateByTypeAsync(PipelineStageSkip.DefaultDroppedEventType, 50).ConfigureAwait(false))
                        .Where(evt => evt.VoyageId == inherited.Voyage.Id)
                        .ToList();
                    AssertEqual(1, dropped.Count, "the dropped default is recorded on the voyage, not silently ignored");
                    AssertContains("Recorder", dropped[0].Message ?? "", "the record names the dropped entry");

                    ObjectiveDispatchPreview previewed = await preview.PreviewAsync(
                        McpTestCaller.Operator, objective, harness.Vessel.Id, reviewed.Id).ConfigureAwait(false);
                    AssertTrue(previewed.Issues.Any(issue => issue.Code == PipelineStageSkip.DefaultDroppedCode
                        && issue.Severity == ReadinessSeverityEnum.Warning), "the preview reports the dropped default as a Warning");
                    AssertTrue(previewed.DroppedStageSkips.SequenceEqual(new[] { "Recorder" }), "the preview lists the dropped entry");

                    Objective explicitObjective = await CreateObjectiveWithStoredSkipAsync(testDb, harness.Vessel, "Explicit skip", "Recorder").ConfigureAwait(false);
                    VoyageDispatchResult named = await harness.NewDispatchService(preview).DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "dispatch naming the missing stage",
                        VesselId = harness.Vessel.Id,
                        PipelineId = reviewed.Id,
                        CodeContextMode = "off",
                        ObjectiveId = explicitObjective.Id,
                        ObjectiveAuthContext = McpTestCaller.Operator,
                        SkipStages = new List<string> { "Recorder" },
                        Missions = new List<MissionDescription> { new MissionDescription("Change", "Change and prove.") }
                    }).ConfigureAwait(false);
                    AssertFalse(named.Succeeded, "a skip the request names must match a stage of the chosen pipeline");
                    AssertContains(PipelineStageSkip.UnknownPersonaCode, JsonSerializer.Serialize(named.Value));

                    Pipeline withRecorder = await testDb.Driver.Pipelines.CreateAsync(new Pipeline("ExplicitRecorderPreview")
                    {
                        Stages = new List<PipelineStage>
                        {
                            new PipelineStage(1, PersonaCatalog.Worker), new PipelineStage(2, "Recorder"), new PipelineStage(3, PersonaCatalog.Judge)
                        }
                    }).ConfigureAwait(false);
                    Objective confirmed = await CreateObjectiveWithStoredSkipAsync(testDb, harness.Vessel, "Explicit confirmed Recorder", "Recorder").ConfigureAwait(false);
                    string? storedConfirmation = confirmed.Preparation.StageSkip!.OperatorConfirmationId;
                    ObjectiveDispatchPreview ready = await preview.PreviewAsync(McpTestCaller.Operator, confirmed, harness.Vessel.Id, withRecorder.Id).ConfigureAwait(false);
                    AssertTrue(ready.IsReady, "the stored Recorder skip needs no Recorder captain");
                    VoyageDispatchResult explicitSkip = await harness.NewDispatchService(preview).DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "explicit Recorder skip", VesselId = harness.Vessel.Id, PipelineId = withRecorder.Id,
                        CodeContextMode = "off", ObjectiveId = confirmed.Id, ObjectiveAuthContext = McpTestCaller.Operator,
                        SkipStages = new List<string> { "Recorder" }, SkipStagesReason = "Operator confirms no recording stage is needed.",
                        Missions = new List<MissionDescription> { new MissionDescription("Change", "Change and prove.") }
                    }).ConfigureAwait(false);
                    AssertTrue(explicitSkip.Succeeded, "explicit and stored skips agree in readiness and dispatch: " + JsonSerializer.Serialize(explicitSkip.Value));
                    List<Mission> explicitStages = await testDb.Driver.Missions.EnumerateByVoyageAsync(explicitSkip.Voyage!.Id).ConfigureAwait(false);
                    AssertEqual("Worker|1|none;Judge|3|Worker", String.Join(";", DescribePipelineGraph(explicitStages)));
                    List<ArmadaEvent> skips = await testDb.Driver.Events.EnumerateByTypeAsync(PipelineStageSkip.StageSkippedEventType, 50).ConfigureAwait(false);
                    AssertEqual(1, skips.Count(evt => evt.VoyageId == explicitSkip.Voyage.Id), "one actual stage skip is recorded");
                    AssertEqual(storedConfirmation, (await testDb.Driver.Objectives.ReadAsync(confirmed.Id).ConfigureAwait(false))!.Preparation.StageSkip!.OperatorConfirmationId,
                        "preview never overwrites the objective's saved confirmation");

                    Objective noSkip = await CreateObjectiveWithStoredSkipAsync(testDb, harness.Vessel, "Explicit empty skips", "Recorder").ConfigureAwait(false);
                    VoyageDispatchResult emptySkip = await harness.NewDispatchService(preview).DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "explicitly retain Recorder", VesselId = harness.Vessel.Id, PipelineId = withRecorder.Id,
                        CodeContextMode = "off", ObjectiveId = noSkip.Id, ObjectiveAuthContext = McpTestCaller.Operator,
                        SkipStages = new List<string>(),
                        Missions = new List<MissionDescription> { new MissionDescription("Change", "Change and prove.") }
                    }).ConfigureAwait(false);
                    AssertFalse(emptySkip.Succeeded, "an explicit empty list removes the saved skip and requires a Recorder captain");
                    AssertContains("required_role_has_no_captain", JsonSerializer.Serialize(emptySkip.Value));
                }
            });

            await RunTest("Operator dispatch linked to an objective delivers its suggested playbooks with vessel defaults and caller selections, each once", async () =>
            {
                foreach (bool aliases in new[] { false, true })
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                        async Task<string> PlaybookAsync(string label)
                        {
                            Playbook playbook = await testDb.Driver.Playbooks.CreateAsync(new Playbook(label + ".md", "# " + label)
                            {
                                TenantId = Constants.DefaultTenantId,
                                UserId = Constants.DefaultUserId
                            }).ConfigureAwait(false);
                            return playbook.Id;
                        }

                        string vesselDefault = await PlaybookAsync("vessel-default");
                        string shared = await PlaybookAsync("shared");
                        string suggested = await PlaybookAsync("objective-suggested");
                        string callerOnly = await PlaybookAsync("caller-only");
                        harness.Vessel.DefaultPlaybooks = JsonSerializer.Serialize(new List<SelectedPlaybook>
                        {
                            new SelectedPlaybook { PlaybookId = vesselDefault, DeliveryMode = PlaybookDeliveryModeEnum.InlineFullContent },
                            new SelectedPlaybook { PlaybookId = shared, DeliveryMode = PlaybookDeliveryModeEnum.InlineFullContent }
                        });
                        await testDb.Driver.Vessels.UpdateAsync(harness.Vessel).ConfigureAwait(false);

                        Objective objective = await CreateObjectiveAsync(testDb, "Objective with suggested playbooks", ObjectiveKindEnum.Feature).ConfigureAwait(false);
                        objective.SuggestedPlaybooks = new List<SelectedPlaybook>
                        {
                            new SelectedPlaybook { PlaybookId = suggested, DeliveryMode = PlaybookDeliveryModeEnum.InlineFullContent },
                            new SelectedPlaybook { PlaybookId = shared, DeliveryMode = PlaybookDeliveryModeEnum.AttachIntoWorktree }
                        };
                        await testDb.Driver.Objectives.UpdateAsync(objective).ConfigureAwait(false);

                        VoyageDispatchResult withoutCaller = await harness.NewDispatchService().DispatchAsync(new SharedVoyageDispatchRequest
                        {
                            Title = "suggested only", VesselId = harness.Vessel.Id, CodeContextMode = "off",
                            ObjectiveId = objective.Id, ObjectiveAuthContext = McpTestCaller.Operator,
                            Missions = new List<MissionDescription> { new MissionDescription("Root", "Change.") { Alias = aliases ? "root" : null } }
                        }).ConfigureAwait(false);
                        AssertTrue(withoutCaller.Succeeded, JsonSerializer.Serialize(withoutCaller.Value));
                        List<SelectedPlaybook> delivered = await testDb.Driver.Playbooks.GetVoyageSelectionsAsync(withoutCaller.Voyage!.Id).ConfigureAwait(false);
                        AssertEqual(
                            vesselDefault + ":InlineFullContent," + shared + ":AttachIntoWorktree," + suggested + ":InlineFullContent",
                            String.Join(",", delivered.Select(item => item.PlaybookId + ":" + item.DeliveryMode)),
                            "vessel defaults first, then the objective's suggestions, each playbook once (aliases=" + aliases + ")");

                        Objective second = await CreateObjectiveAsync(testDb, "Objective with caller playbooks", ObjectiveKindEnum.Feature).ConfigureAwait(false);
                        second.SuggestedPlaybooks = objective.SuggestedPlaybooks;
                        await testDb.Driver.Objectives.UpdateAsync(second).ConfigureAwait(false);
                        VoyageDispatchResult withCaller = await harness.NewDispatchService().DispatchAsync(new SharedVoyageDispatchRequest
                        {
                            Title = "suggested and caller", VesselId = harness.Vessel.Id, CodeContextMode = "off",
                            ObjectiveId = second.Id, ObjectiveAuthContext = McpTestCaller.Operator,
                            SelectedPlaybooks = new List<SelectedPlaybook>
                            {
                                new SelectedPlaybook { PlaybookId = shared, DeliveryMode = PlaybookDeliveryModeEnum.InstructionWithReference },
                                new SelectedPlaybook { PlaybookId = callerOnly, DeliveryMode = PlaybookDeliveryModeEnum.InlineFullContent }
                            },
                            Missions = new List<MissionDescription> { new MissionDescription("Root", "Change.") { Alias = aliases ? "root" : null } }
                        }).ConfigureAwait(false);
                        AssertTrue(withCaller.Succeeded, JsonSerializer.Serialize(withCaller.Value));
                        List<SelectedPlaybook> merged = await testDb.Driver.Playbooks.GetVoyageSelectionsAsync(withCaller.Voyage!.Id).ConfigureAwait(false);
                        AssertEqual(
                            vesselDefault + ":InlineFullContent," + shared + ":InstructionWithReference," + suggested + ":InlineFullContent," + callerOnly + ":InlineFullContent",
                            String.Join(",", merged.Select(item => item.PlaybookId + ":" + item.DeliveryMode)),
                            "the caller's delivery mode wins on a collision and its new playbook comes last (aliases=" + aliases + ")");
                        List<Mission> missions = await testDb.Driver.Missions.EnumerateByVoyageAsync(withCaller.Voyage.Id).ConfigureAwait(false);
                        foreach (Mission mission in missions)
                        {
                            List<MissionPlaybookSnapshot> snapshots = await testDb.Driver.Playbooks.GetMissionSnapshotsAsync(mission.Id).ConfigureAwait(false);
                            AssertTrue(snapshots.Any(item => item.PlaybookId == suggested),
                                "every mission carries the objective's suggested playbook (aliases=" + aliases + ")");
                        }
                    }
                }
            });

            await RunTest("skipStages equal to the objective's confirmed stored skip is applied, not dropped, and needs no captain for a skipped role", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    await TestDatabaseHelper.SeedEligibleDispatchCaptainAsync(testDb, harness.Vessel, "Worker", "Judge").ConfigureAwait(false);
                    IObjectiveDispatchPreviewService preview = await harness.CreatePreviewAsync().ConfigureAwait(false);
                    Pipeline sevenStage = await testDb.Driver.Pipelines.CreateAsync(new Pipeline("SevenStageExample")
                    {
                        Stages = new List<PipelineStage>
                        {
                            new PipelineStage(1, "Recorder"),
                            new PipelineStage(2, "Architect"),
                            new PipelineStage(3, PersonaCatalog.Worker),
                            new PipelineStage(4, "TestEngineer"),
                            new PipelineStage(5, "Linter"),
                            new PipelineStage(6, PersonaCatalog.Worker),
                            new PipelineStage(7, PersonaCatalog.Judge)
                        }
                    }).ConfigureAwait(false);
                    string[] skipped = new[] { "Recorder", "Architect", "TestEngineer", "Linter" };

                    Objective identical = await CreateObjectiveWithStoredSkipAsync(testDb, harness.Vessel, "Identical explicit skip", skipped).ConfigureAwait(false);
                    VoyageDispatchResult result = await harness.NewDispatchService(preview).DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "identical explicit skip", VesselId = harness.Vessel.Id, PipelineId = sevenStage.Id,
                        CodeContextMode = "off", ObjectiveId = identical.Id, ObjectiveAuthContext = McpTestCaller.Operator,
                        SkipStages = skipped.ToList(),
                        Missions = new List<MissionDescription> { new MissionDescription("Change", "Change and prove.") }
                    }).ConfigureAwait(false);
                    AssertTrue(result.Succeeded, "an explicit skip equal to the confirmed stored skip dispatches without a Recorder captain: "
                        + JsonSerializer.Serialize(result.Value));
                    List<Mission> created = await testDb.Driver.Missions.EnumerateByVoyageAsync(result.Voyage!.Id).ConfigureAwait(false);
                    AssertEqual("Worker|3|none;Worker|6|Worker;Judge|7|Worker", String.Join(";", DescribePipelineGraph(created)),
                        "the four named stages are skipped and the remaining stages chain across the gaps");
                    List<ArmadaEvent> skips = await testDb.Driver.Events.EnumerateByTypeAsync(PipelineStageSkip.StageSkippedEventType, 50).ConfigureAwait(false);
                    AssertEqual(4, skips.Count(evt => evt.VoyageId == result.Voyage.Id), "each skipped stage is recorded once");

                    // An explicit list replaces the stored skip: a strict subset skips only what it names, so the stage it
                    // leaves out runs and needs its captain.
                    Objective subset = await CreateObjectiveWithStoredSkipAsync(testDb, harness.Vessel, "Subset explicit skip", skipped).ConfigureAwait(false);
                    VoyageDispatchResult subsetResult = await harness.NewDispatchService(preview).DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "subset explicit skip", VesselId = harness.Vessel.Id, PipelineId = sevenStage.Id,
                        CodeContextMode = "off", ObjectiveId = subset.Id, ObjectiveAuthContext = McpTestCaller.Operator,
                        SkipStages = new List<string> { "Recorder", "Architect", "TestEngineer" },
                        Missions = new List<MissionDescription> { new MissionDescription("Change", "Change and prove.") }
                    }).ConfigureAwait(false);
                    AssertFalse(subsetResult.Succeeded, "a subset replaces the stored skip, so the Linter stage runs and needs a Linter captain");
                    string subsetJson = JsonSerializer.Serialize(subsetResult.Value);
                    AssertContains("required_role_has_no_captain", subsetJson);
                    AssertContains("Linter", subsetJson, "the refusal names the stage the subset left in");
                }
            });

            await RunTest("The voyage.dispatched message counts every materialised stage mission and names the skipped stages", async () =>
            {
                foreach (bool aliases in new[] { false, true })
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                        await TestDatabaseHelper.SeedEligibleDispatchCaptainAsync(testDb, harness.Vessel, "Worker", "TestEngineer", "Judge").ConfigureAwait(false);
                        Pipeline tested = await CreateTestedPipelineAsync(testDb).ConfigureAwait(false);

                        async Task<string> DispatchedMessageAsync(string title, List<string>? skipStages)
                        {
                            VoyageDispatchResult result = await harness.NewDispatchService().DispatchAsync(new SharedVoyageDispatchRequest
                            {
                                Title = title, VesselId = harness.Vessel.Id, PipelineId = tested.Id, CodeContextMode = "off",
                                ObjectiveAuthContext = McpTestCaller.Operator, SkipStages = skipStages,
                                Missions = new List<MissionDescription> { new MissionDescription("Change", "Change.") { Alias = aliases ? "root" : null } }
                            }).ConfigureAwait(false);
                            AssertTrue(result.Succeeded, JsonSerializer.Serialize(result.Value));
                            List<ArmadaEvent> dispatched = (await testDb.Driver.Events.EnumerateByTypeAsync(VoyageDispatchedEvent.EventType, 50).ConfigureAwait(false))
                                .Where(evt => evt.VoyageId == result.Voyage!.Id).ToList();
                            AssertEqual(1, dispatched.Count, "one voyage.dispatched event per voyage (aliases=" + aliases + ")");
                            return dispatched[0].Message;
                        }

                        AssertEqual("Voyage dispatched: skipped (2 missions: Worker > Judge; 1 stage skipped)",
                            await DispatchedMessageAsync("skipped", new List<string> { "TestEngineer" }).ConfigureAwait(false),
                            "a skip-stage dispatch counts its Worker and Judge, not only its one root mission (aliases=" + aliases + ")");
                        AssertEqual("Voyage dispatched: full (3 missions: Worker > TestEngineer > Judge)",
                            await DispatchedMessageAsync("full", null).ConfigureAwait(false),
                            "a full pipeline names every stage and no skip (aliases=" + aliases + ")");
                    }
                }

                AssertEqual("Voyage dispatched: single (1 mission)",
                    VoyageDispatchedEvent.BuildMessage("single", new List<Mission> { new Mission("one", "d") { Persona = "Worker" } }, 1, 0),
                    "a single-stage mission carries no stage order, so the message names no stage list");
                AssertEqual("Voyage dispatched: bare (0 missions)",
                    VoyageDispatchedEvent.BuildMessage("bare", new List<Mission>(), 0, 0),
                    "a voyage created without missions still reads as zero missions");
            });

            await RunTest("A pipeline that skipping reduces to one unreviewed Worker still reports its skipped stage in voyage.dispatched", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    await TestDatabaseHelper.SeedEligibleDispatchCaptainAsync(testDb, harness.Vessel, "Worker").ConfigureAwait(false);
                    Pipeline recorded = new Pipeline("RecordedSkipSingleStage");
                    recorded.Stages = new List<PipelineStage>
                    {
                        new PipelineStage(1, "Worker"),
                        new PipelineStage(2, "Recorder")
                    };
                    recorded = await testDb.Driver.Pipelines.CreateAsync(recorded).ConfigureAwait(false);
                    AssertTrue(AdmiralService.UsesPipelineStages(recorded), "the full pipeline is multi-stage");

                    StageSkipRequest? skip = PipelineStageSkip.FromOperator(
                        new List<string> { "Recorder" }, "no record needed for this change", McpTestCaller.Operator);
                    AssertNotNull(skip, "the operator skip is built");
                    Voyage voyage = await harness.Admiral.DispatchVoyageAsync(
                        "recorded-skip",
                        "Change one thing.",
                        harness.Vessel.Id,
                        new List<MissionDescription> { new MissionDescription("Change", "Change.") },
                        recorded.Id,
                        null,
                        skip).ConfigureAwait(false);

                    List<Mission> missions = await testDb.Driver.Missions.EnumerateByVoyageAsync(voyage.Id).ConfigureAwait(false);
                    AssertEqual(1, missions.Count, "skipping the Recorder leaves the single-stage Worker dispatch");
                    List<ArmadaEvent> dispatched = (await testDb.Driver.Events.EnumerateByTypeAsync(VoyageDispatchedEvent.EventType, 50).ConfigureAwait(false))
                        .Where(evt => evt.VoyageId == voyage.Id).ToList();
                    AssertEqual(1, dispatched.Count, "one voyage.dispatched event for the voyage");
                    AssertEqual("Voyage dispatched: recorded-skip (1 mission; 1 stage skipped)", dispatched[0].Message,
                        "the single-stage dispatch path still counts the stage the skip removed");
                }
            });

            await RunTest("Alias dispatch and a skipped whole order group chain the remaining stages across the gap", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    await TestDatabaseHelper.SeedEligibleDispatchCaptainAsync(testDb, harness.Vessel, "Worker", "PortingReferenceAnalyst", "TestEngineer", "Judge").ConfigureAwait(false);
                    Pipeline reference = new Pipeline("ReferencePortingTested");
                    reference.Stages = new List<PipelineStage>
                    {
                        new PipelineStage(1, "Worker"),
                        new PipelineStage(2, "PortingReferenceAnalyst"),
                        new PipelineStage(3, "TestEngineer"),
                        new PipelineStage(4, "Judge")
                    };
                    reference = await testDb.Driver.Pipelines.CreateAsync(reference).ConfigureAwait(false);

                    VoyageDispatchResult result = await harness.NewDispatchService().DispatchAsync(new SharedVoyageDispatchRequest
                    {
                        Title = "alias skip",
                        VesselId = harness.Vessel.Id,
                        PipelineId = reference.Id,
                        CodeContextMode = "off",
                        SkipStages = new List<string> { "PortingReferenceAnalyst", "Test Engineer" },
                        Missions = new List<MissionDescription>
                        {
                            new MissionDescription("Port the parser", "Implement.") { Alias = "parser" }
                        }
                    }).ConfigureAwait(false);

                    AssertTrue(result.Succeeded, "alias dispatch with skips should succeed: " + JsonSerializer.Serialize(result.Value));
                    List<Mission> created = await testDb.Driver.Missions.EnumerateByVoyageAsync(result.Voyage!.Id).ConfigureAwait(false);
                    AssertEqual("Worker|1|none;Judge|4|Worker", String.Join(";", DescribePipelineGraph(created)),
                        "the alias path must use the same rule: two skipped groups, Judge linked to Worker");
                    List<ArmadaEvent> events = await testDb.Driver.Events
                        .EnumerateByTypeAsync(PipelineStageSkip.StageSkippedEventType).ConfigureAwait(false);
                    AssertEqual(2, events.Count, "one event per skipped stage on the alias path");
                }
            });

            await RunTest("WebSocket create_voyage with skipStages materialises the pipeline without the stage", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    await TestDatabaseHelper.SeedEligibleDispatchCaptainAsync(testDb, harness.Vessel, "Worker", "PortingReferenceAnalyst", "TestEngineer", "Judge").ConfigureAwait(false);
                    Pipeline tested = await CreateTestedPipelineAsync(testDb).ConfigureAwait(false);
                    harness.Vessel.DefaultPipelineId = tested.Id;
                    await testDb.Driver.Vessels.UpdateAsync(harness.Vessel).ConfigureAwait(false);

                    JsonSerializerOptions options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                    WebSocketCommandHandler handler = new WebSocketCommandHandler(
                        harness.Admiral, testDb.Driver, null!, harness.Settings, null, null, options, mission => { }, voyage => { });
                    string rawBody = JsonSerializer.Serialize(new
                    {
                        Route = "command",
                        action = "create_voyage",
                        data = new
                        {
                            Title = "ws skip",
                            VesselId = harness.Vessel.Id,
                            SkipStages = new[] { "TestEngineer" },
                            Missions = new[] { new { Title = "Update the guide", Description = "Docs-only change." } }
                        }
                    });
                    await handler.HandleCommandAsync("create_voyage", new WebSocketCommand { Action = "create_voyage" }, rawBody, McpTestCaller.Operator).ConfigureAwait(false);

                    List<Voyage> voyages = await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false);
                    AssertEqual(1, voyages.Count, "the WebSocket command creates one voyage");
                    List<Mission> created = await testDb.Driver.Missions.EnumerateByVoyageAsync(voyages[0].Id).ConfigureAwait(false);
                    AssertEqual("Worker|1|none;Judge|3|Worker", String.Join(";", DescribePipelineGraph(created)),
                        "the WebSocket surface must apply the same skip rule");

                    string refusal = JsonSerializer.Serialize(await handler.HandleCommandAsync("create_voyage", new WebSocketCommand { Action = "create_voyage" },
                        JsonSerializer.Serialize(new
                        {
                            Route = "command",
                            action = "create_voyage",
                            data = new
                            {
                                Title = "ws skip judge",
                                VesselId = harness.Vessel.Id,
                                SkipStages = new[] { "Judge" },
                                Missions = new[] { new { Title = "Change it", Description = "Implement." } }
                            }
                        }), McpTestCaller.Operator).ConfigureAwait(false));
                    AssertContains(PipelineStageSkip.JudgeRefusedCode, refusal, "the WebSocket surface refuses the Judge by name");
                }
            });

            await RunTest("An Implementation mission on a Tested pipeline keeps all three stages", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ServiceHarness harness = await ServiceHarness.CreateAsync(testDb).ConfigureAwait(false);
                    Pipeline tested = await CreateTestedPipelineAsync(testDb).ConfigureAwait(false);

                    List<MissionDescription> missions = new List<MissionDescription>
                    {
                        new MissionDescription("Implement through the pipeline", "Change code and cover it.")
                    };

                    Voyage voyage = await harness.Admiral.DispatchVoyageAsync(
                        "implementation pipeline voyage", "implement", harness.Vessel.Id, missions, tested.Id).ConfigureAwait(false);

                    List<Mission> created = await testDb.Driver.Missions.EnumerateByVoyageAsync(voyage.Id).ConfigureAwait(false);
                    List<string?> personas = created.Select(m => m.Persona).ToList();

                    AssertTrue(personas.Contains("Worker"), "the Worker stage must be present");
                    AssertTrue(personas.Contains("TestEngineer"), "an Implementation mission keeps its Test Engineer stage");
                    AssertTrue(personas.Contains("Judge"), "the Judge stage must be present");
                    AssertTrue(created.All(m => !m.IsReadOnlyMode), "every Implementation stage must keep the diff-review gate");
                }
            });
        }

        private static async Task<Objective> CreateObjectiveAsync(TestDatabase testDb, string title, ObjectiveKindEnum kind)
        {
            Objective objective = new Objective
            {
                Title = title,
                Kind = kind,
                TenantId = Constants.DefaultTenantId,
                UserId = Constants.DefaultUserId
            };
            return await testDb.Driver.Objectives.CreateAsync(objective).ConfigureAwait(false);
        }

        private static async Task<Objective> CreateObjectiveWithStoredSkipAsync(TestDatabase testDb, Vessel vessel, string title, params string[] storedSkip)
        {
            Objective objective = await CreateObjectiveAsync(testDb, title, ObjectiveKindEnum.Feature).ConfigureAwait(false);
            objective.Description = "Change only the named dispatch behavior.";
            objective.RefinementSummary = "Reuse the shared dispatch service.";
            objective.AcceptanceCriteria = new List<string> { "The focused behavior is verified." };
            objective.Status = ObjectiveStatusEnum.Planned;
            objective.VesselIds = new List<string> { vessel.Id };
            objective.Preparation.Preflight = PreflightTestData.Complete();
            objective.Preparation.StageSkip = new StageSkipRequest
            {
                Stages = storedSkip.ToList(),
                Reason = "this objective's dispatches skip these stages",
                ConfirmedBy = "operator@example.com",
                ConfirmedUtc = DateTime.UtcNow,
                OperatorConfirmationId = Guid.NewGuid().ToString("N")
            };
            return await testDb.Driver.Objectives.UpdateAsync(objective).ConfigureAwait(false);
        }

        private static int CountOccurrences(string value, string search)
        {
            int count = 0;
            int offset = 0;
            while ((offset = value.IndexOf(search, offset, StringComparison.Ordinal)) >= 0)
            {
                count++;
                offset += search.Length;
            }
            return count;
        }

        private static List<string> DescribePipelineGraph(List<Mission> missions)
        {
            List<Mission> ordered = missions.OrderBy(m => m.StageOrder).ToList();
            List<string> graph = new List<string>();
            foreach (Mission mission in ordered)
            {
                Mission? dependency = ordered.FirstOrDefault(candidate =>
                    String.Equals(candidate.Id, mission.DependsOnMissionId, StringComparison.Ordinal));
                graph.Add((mission.Persona ?? "") + "|" + mission.StageOrder + "|" + (dependency?.Persona ?? "none"));
            }
            return graph;
        }

        private static async Task<Pipeline> CreateTestedPipelineAsync(TestDatabase testDb)
        {
            Pipeline pipeline = new Pipeline("Tested");
            pipeline.Stages = new List<PipelineStage>
            {
                new PipelineStage(1, "Worker"),
                new PipelineStage(2, "TestEngineer"),
                new PipelineStage(3, "Judge")
            };
            return await testDb.Driver.Pipelines.CreateAsync(pipeline).ConfigureAwait(false);
        }

        private sealed class ServiceHarness
        {
            public LoggingModule Logging { get; private set; } = null!;
            public ArmadaSettings Settings { get; private set; } = null!;
            public StubGitService Git { get; private set; } = null!;
            public AdmiralService Admiral { get; private set; } = null!;
            public ObjectiveService Objectives { get; private set; } = null!;
            public Vessel Vessel { get; private set; } = null!;

            private TestDatabase _TestDb = null!;

            public static async Task<ServiceHarness> CreateAsync(TestDatabase testDb)
            {
                LoggingModule logging = new LoggingModule();
                logging.Settings.EnableConsole = false;

                ArmadaSettings settings = new ArmadaSettings();
                settings.CodeIndex.Enabled = false;
                settings.AutonomousObjectiveScheduler.MaxConcurrentVoyages = 10;
                settings.AutonomousObjectiveScheduler.MaxConcurrentVoyagesPerVessel = 10;
                settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
                settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));

                StubGitService git = new StubGitService();
                IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                captainService.OnLaunchAgent = (_, _, _) => Task.FromResult(12345);
                IMissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                IVoyageService voyageService = new VoyageService(logging, testDb.Driver);
                AdmiralService admiral = new AdmiralService(logging, testDb.Driver, settings, captainService, missionService, voyageService, dockService, git: git);

                Vessel vessel = new Vessel("mode-vessel", "https://github.com/test/repo.git")
                {
                    TenantId = Constants.DefaultTenantId,
                    UserId = Constants.DefaultUserId
                };
                vessel.LocalPath = Path.Combine(Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
                vessel.WorkingDirectory = Path.Combine(Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
                vessel.DefaultBranch = "main";
                vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                ServiceHarness harness = new ServiceHarness();
                harness._TestDb = testDb;
                harness.Logging = logging;
                harness.Settings = settings;
                harness.Admiral = admiral;
                harness.Git = git;
                harness.Objectives = new ObjectiveService(testDb.Driver, logging);
                harness.Vessel = vessel;
                return harness;
            }

            public VoyageDispatchService NewDispatchService()
            {
                return new VoyageDispatchService(_TestDb.Driver, Admiral, Logging, null, Objectives, Settings);
            }

            public VoyageDispatchService NewDispatchService(IObjectiveDispatchPreviewService preview)
            {
                return new VoyageDispatchService(_TestDb.Driver, Admiral, Logging, null, Objectives, Settings, preview);
            }

            // A real objective preview over this vessel, with the build and test commands and the
            // repository directory a ready objective needs.
            public async Task<IObjectiveDispatchPreviewService> CreatePreviewAsync()
            {
                Directory.CreateDirectory(Vessel.LocalPath!);
                Directory.CreateDirectory(Vessel.WorkingDirectory!);
                await _TestDb.Driver.WorkflowProfiles.CreateAsync(new WorkflowProfile
                {
                    Name = "Dispatch workflow",
                    TenantId = Vessel.TenantId,
                    UserId = Vessel.UserId,
                    Scope = WorkflowProfileScopeEnum.Vessel,
                    VesselId = Vessel.Id,
                    BuildCommand = "echo build",
                    UnitTestCommand = "echo test"
                }).ConfigureAwait(false);
                WorkflowProfileService profiles = new WorkflowProfileService(_TestDb.Driver, Logging);
                VesselReadinessService readiness = new VesselReadinessService(_TestDb.Driver, profiles, Logging);
                return new ObjectiveDispatchPreviewService(_TestDb.Driver, profiles, readiness, Git, Settings);
            }
        }
    }
}
