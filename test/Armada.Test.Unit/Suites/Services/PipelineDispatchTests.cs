namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Database.Sqlite;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using TestResourcePressure = global::Test.Shared.Infrastructure.TestResourcePressure;

    /// <summary>
    /// Tests for pipeline-aware dispatch including multi-stage pipelines,
    /// dependency checking, and persona-aware captain routing.
    /// </summary>
    public class PipelineDispatchTests : TestSuite
    {
        /// <summary>
        /// Suite name.
        /// </summary>
        public override string Name => "Pipeline Dispatch";

        private LoggingModule CreateLogging()
        {
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            return logging;
        }

        private ArmadaSettings CreateSettings()
        {
            ArmadaSettings settings = new ArmadaSettings();
            settings.DocksDirectory = Path.Combine(Path.GetTempPath(), "armada_test_docks_" + Guid.NewGuid().ToString("N"));
            settings.ReposDirectory = Path.Combine(Path.GetTempPath(), "armada_test_repos_" + Guid.NewGuid().ToString("N"));
            return settings;
        }

        /// <summary>
        /// Run all tests.
        /// </summary>
        protected override async Task RunTestsAsync()
        {
            await RunTest("A start ref is stamped on the first stage only, and an unresolvable ref refuses the dispatch", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    StubGitService git = new StubGitService();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    IMissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    IVoyageService voyageService = new VoyageService(logging, testDb.Driver);
                    AdmiralService admiralService = new AdmiralService(logging, testDb.Driver, settings, captainService, missionService, voyageService, dockService, git: git);

                    Vessel vessel = new Vessel("start-ref-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
                    vessel.WorkingDirectory = Path.Combine(Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
                    vessel.DefaultBranch = "main";
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Pipeline pipeline = new Pipeline("StartRefPipeline");
                    pipeline.Stages = new List<PipelineStage>
                    {
                        new PipelineStage(1, "Worker"),
                        new PipelineStage(2, "TestEngineer"),
                        new PipelineStage(3, "Judge")
                    };
                    pipeline = await testDb.Driver.Pipelines.CreateAsync(pipeline).ConfigureAwait(false);

                    // The accepted tip resolves in the vessel repository; the ref that is gone does not.
                    const string resolvedStartCommit = "abcdef0123456789abcdef0123456789abcdef01";
                    git.RevisionCommitShaResult = resolvedStartCommit;

                    List<MissionDescription> missions = new List<MissionDescription>
                    {
                        new MissionDescription("Continue the slice", "Continue from the accepted tip") { StartFromRef = " recover/accepted-tip-abc1234 " }
                    };

                    Voyage voyage = await admiralService.DispatchVoyageAsync("Start ref voyage", "Test", vessel.Id, missions, pipeline.Id).ConfigureAwait(false);
                    List<Mission> voyageMissions = await testDb.Driver.Missions.EnumerateByVoyageAsync(voyage.Id).ConfigureAwait(false);
                    AssertEqual(3, voyageMissions.Count, "three stages");

                    Mission worker = voyageMissions.First(m => m.Persona == "Worker");
                    Mission testEngineer = voyageMissions.First(m => m.Persona == "TestEngineer");
                    Mission judge = voyageMissions.First(m => m.Persona == "Judge");
                    AssertEqual(resolvedStartCommit, worker.StartFromRef, "the first stage carries the verified immutable start commit");
                    AssertNull(testEngineer.StartFromRef, "a later stage continues the branch; it carries no start ref");
                    AssertNull(judge.StartFromRef, "a later stage continues the branch; it carries no start ref");

                    Mission? reread = await testDb.Driver.Missions.ReadAsync(worker.Id).ConfigureAwait(false);
                    AssertEqual(resolvedStartCommit, reread!.StartFromRef, "the verified start commit survives a round trip through the database");
                    List<ArmadaEvent> startEvents = await testDb.Driver.Events.EnumerateByTypeAsync("mission.start_ref_resolved", 50).ConfigureAwait(false);
                    AssertEqual(1, startEvents.Count, "only the root stage records its start ref");
                    AssertEqual(worker.Id, startEvents[0].MissionId);
                    AssertContains(resolvedStartCommit, startEvents[0].Message ?? String.Empty);
                    int voyageCountBeforeRefusal = (await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count;

                    // An unresolvable ref is refused by name before any voyage row exists.
                    List<MissionDescription> bad = new List<MissionDescription>
                    {
                        new MissionDescription("Continue the slice", "Continue from a ref that is gone") { StartFromRef = "recover/gone" }
                    };
                    git.RevisionCommitShaResult = null;
                    StartFromRefMissingException? refused = null;
                    try
                    {
                        await admiralService.DispatchVoyageAsync("Bad start ref voyage", "Test", vessel.Id, bad, pipeline.Id).ConfigureAwait(false);
                    }
                    catch (StartFromRefMissingException ex)
                    {
                        refused = ex;
                    }
                    AssertNotNull(refused, "a ref that does not resolve refuses the dispatch");
                    AssertContains("start_from_ref_missing", refused!.Message, "the refusal is named");
                    AssertContains("recover/gone", refused.Message, "the refusal names the ref");
                    AssertEqual(voyageCountBeforeRefusal,
                        (await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count,
                        "a rejected pipeline dispatch creates no voyage");

                    refused = null;
                    try
                    {
                        await admiralService.DispatchVoyageAsync("Bad direct start ref voyage", "Test", vessel.Id, bad).ConfigureAwait(false);
                    }
                    catch (StartFromRefMissingException ex)
                    {
                        refused = ex;
                    }
                    AssertNotNull(refused, "the direct dispatch path also refuses an unresolved ref");
                    AssertEqual(voyageCountBeforeRefusal,
                        (await testDb.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count,
                        "a rejected direct dispatch creates no voyage");
                    AssertTrue(git.RevisionCommitShaCalls.Count >= 3, "every dispatch uses strict commit resolution");
                }
            });

            await RunTest("PrepareBranchFromRefAsync cuts the branch at the resolved ref, leaves an existing branch alone, and refuses an unknown ref", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    StubGitService git = new StubGitService();
                    DockService dockService = new DockService(logging, testDb.Driver, settings, git);

                    Vessel vessel = new Vessel("prepare-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
                    vessel.DefaultBranch = "main";
                    git.RevisionCommitShas[vessel.LocalPath + "|recover/tip-abc1234"] = "abcdef0123456789abcdef0123456789abcdef01";

                    string? unknown = await dockService.PrepareBranchFromRefAsync(vessel, "armada/captain/msn_1", "recover/missing").ConfigureAwait(false);
                    AssertNull(unknown, "an unknown ref resolves to nothing");
                    AssertEqual(0, git.ForceUpdateBranchRefCalls.Count, "no branch is written for an unknown ref");

                    string? cut = await dockService.PrepareBranchFromRefAsync(vessel, "armada/captain/msn_1", "recover/tip-abc1234").ConfigureAwait(false);
                    AssertEqual("abcdef0123456789abcdef0123456789abcdef01", cut, "the full resolved commit is returned");
                    AssertEqual(1, git.ForceUpdateBranchRefCalls.Count, "the branch is written once");
                    AssertTrue(git.RevisionCommitShaCalls.Contains(vessel.LocalPath + "|recover/tip-abc1234"), "branch preparation uses strict commit resolution");
                    AssertEqual(vessel.LocalPath + ":armada/captain/msn_1:abcdef0123456789abcdef0123456789abcdef01", git.ForceUpdateBranchRefCalls[0], "the branch is cut at the resolved commit in the vessel repository");

                    git.ExistingBranches.Add("armada/captain/msn_1");
                    string? retry = await dockService.PrepareBranchFromRefAsync(vessel, "armada/captain/msn_1", "recover/tip-abc1234").ConfigureAwait(false);
                    AssertEqual("abcdef0123456789abcdef0123456789abcdef01", retry, "a retry still reports the full commit");
                    AssertEqual(1, git.ForceUpdateBranchRefCalls.Count, "an existing branch is left where it is");
                }
            });

            await RunTest("Dispatch with same-order stages creates sibling missions with identical dependency", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    StubGitService git = new StubGitService();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    IMissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    IVoyageService voyageService = new VoyageService(logging, testDb.Driver);
                    AdmiralService admiralService = new AdmiralService(logging, testDb.Driver, settings, captainService, missionService, voyageService, dockService);

                    Vessel vessel = new Vessel("dual-judge-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
                    vessel.WorkingDirectory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
                    vessel.DefaultBranch = "main";
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    // Pipeline with two Judge stages at the same Order (parallel siblings).
                    Pipeline pipeline = new Pipeline("AnalysisDualJudge");
                    pipeline.Stages = new List<PipelineStage>
                    {
                        new PipelineStage(1, "Analyst") { PreferredModel = "high" },
                        new PipelineStage(2, "Judge") { PreferredModel = "high" },
                        new PipelineStage(2, "Judge") { PreferredModel = "high" }
                    };
                    pipeline = await testDb.Driver.Pipelines.CreateAsync(pipeline).ConfigureAwait(false);

                    List<MissionDescription> missions = new List<MissionDescription>
                    {
                        new MissionDescription("Analyze module", "Summarize the module")
                    };

                    Voyage voyage = await admiralService.DispatchVoyageAsync(
                        "DualJudge Voyage",
                        "Test same-order sibling dispatch",
                        vessel.Id,
                        missions,
                        pipeline.Id).ConfigureAwait(false);

                    AssertNotNull(voyage, "Voyage should be created");

                    List<Mission> voyageMissions = await testDb.Driver.Missions.EnumerateByVoyageAsync(voyage.Id).ConfigureAwait(false);
                    AssertEqual(3, voyageMissions.Count, "Should have 3 missions: 1 Analyst + 2 Judge siblings");

                    Mission? analystMission = voyageMissions.FirstOrDefault(m => m.Persona == "Analyst");
                    List<Mission> judgeMissions = voyageMissions.Where(m => m.Persona == "Judge").ToList();

                    AssertNotNull(analystMission, "Analyst mission should exist");
                    AssertEqual(2, judgeMissions.Count, "Should have exactly two Judge missions");

                    // Analyst is the first stage, so it has no dependency.
                    AssertNull(analystMission!.DependsOnMissionId, "Analyst should have no upstream dependency");

                    // Both Judge siblings depend on the Analyst, not on each other.
                    AssertEqual(analystMission.Id, judgeMissions[0].DependsOnMissionId,
                        "First Judge should depend on Analyst");
                    AssertEqual(analystMission.Id, judgeMissions[1].DependsOnMissionId,
                        "Second Judge should depend on Analyst (same as first Judge)");

                    // Verify the two Judge missions have distinct IDs (they are separate missions).
                    AssertFalse(judgeMissions[0].Id == judgeMissions[1].Id, "Two Judge missions should be distinct");
                }
            });

            await RunTest("Each mission description expands into stages that share one chain identity distinct from every other description", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    settings.AutonomousObjectiveScheduler.MaxConcurrentVoyages = 4;
                    settings.AutonomousObjectiveScheduler.MaxConcurrentVoyagesPerVessel = 4;
                    StubGitService git = new StubGitService();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    IMissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    IVoyageService voyageService = new VoyageService(logging, testDb.Driver);
                    AdmiralService admiralService = new AdmiralService(logging, testDb.Driver, settings, captainService, missionService, voyageService, dockService);

                    Vessel vessel = new Vessel("stage-chain-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
                    vessel.WorkingDirectory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
                    vessel.DefaultBranch = "main";
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Pipeline pipeline = new Pipeline("StageChainDualJudge");
                    pipeline.Stages = new List<PipelineStage>
                    {
                        new PipelineStage(1, "Worker"),
                        new PipelineStage(2, "Judge"),
                        new PipelineStage(2, "Judge")
                    };
                    pipeline = await testDb.Driver.Pipelines.CreateAsync(pipeline).ConfigureAwait(false);

                    List<MissionDescription> missions = new List<MissionDescription>
                    {
                        new MissionDescription("Alpha change", "Change alpha"),
                        new MissionDescription("Beta change", "Change beta")
                    };

                    foreach (bool queued in new[] { false, true })
                    {
                        Voyage voyage = queued
                            ? await admiralService.DispatchVoyageQueuedAsync("Stage chain voyage queued", "Test", vessel.Id, missions, pipeline.Id, null).ConfigureAwait(false)
                            : await admiralService.DispatchVoyageAsync("Stage chain voyage", "Test", vessel.Id, missions, pipeline.Id).ConfigureAwait(false);
                        List<Mission> voyageMissions = await testDb.Driver.Missions.EnumerateByVoyageAsync(voyage.Id).ConfigureAwait(false);
                        AssertEqual(6, voyageMissions.Count, "two descriptions of three stages each");

                        List<Mission> alpha = voyageMissions.Where(m => m.Title.EndsWith("Alpha change", StringComparison.Ordinal)).ToList();
                        List<Mission> beta = voyageMissions.Where(m => m.Title.EndsWith("Beta change", StringComparison.Ordinal)).ToList();
                        AssertEqual(3, alpha.Count, "alpha expands into three stages");
                        AssertEqual(3, beta.Count, "beta expands into three stages");

                        string? alphaChain = alpha[0].StageChainId;
                        string? betaChain = beta[0].StageChainId;
                        AssertFalse(String.IsNullOrEmpty(alphaChain), "every expanded stage carries a chain identity");
                        AssertFalse(String.IsNullOrEmpty(betaChain), "every expanded stage carries a chain identity");
                        AssertTrue(alpha.All(m => m.StageChainId == alphaChain), "stages of one description share its chain identity");
                        AssertTrue(beta.All(m => m.StageChainId == betaChain), "stages of one description share its chain identity");
                        AssertTrue(alphaChain != betaChain, "two descriptions never share a chain identity");
                    }
                }
            });

            await RunTest("Each stage's own description reaches its mission, so two stages of one persona are told apart", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    StubGitService git = new StubGitService();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    IMissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    IVoyageService voyageService = new VoyageService(logging, testDb.Driver);
                    AdmiralService admiralService = new AdmiralService(logging, testDb.Driver, settings, captainService, missionService, voyageService, dockService);

                    Vessel vessel = new Vessel("stage-description-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
                    vessel.WorkingDirectory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
                    vessel.DefaultBranch = "main";
                    await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Pipeline pipeline = new Pipeline("ReportRevised");
                    pipeline.Stages = new List<PipelineStage>
                    {
                        new PipelineStage(1, "Worker") { Description = "Write the root report." },
                        new PipelineStage(2, "Linter"),
                        new PipelineStage(3, "Worker") { Description = "Revise the root report once." }
                    };
                    pipeline = await testDb.Driver.Pipelines.CreateAsync(pipeline).ConfigureAwait(false);

                    List<MissionDescription> missions = new List<MissionDescription>
                    {
                        new MissionDescription("Report on module", "Summarize the module")
                    };

                    Voyage voyage = await admiralService.DispatchVoyageAsync("Stage description voyage", "Test", vessel.Id, missions, pipeline.Id).ConfigureAwait(false);
                    List<Mission> voyageMissions = await testDb.Driver.Missions.EnumerateByVoyageAsync(voyage.Id).ConfigureAwait(false);

                    Mission root = voyageMissions.Single(m => m.StageOrder == 1);
                    Mission linter = voyageMissions.Single(m => m.StageOrder == 2);
                    Mission revision = voyageMissions.Single(m => m.StageOrder == 3);

                    AssertContains("Summarize the module", root.Description ?? "", "The dispatched description stays first");
                    AssertContains("Stage 1 of 3 (Worker): Write the root report.", root.Description ?? "", "The first Worker reads its own stage description");
                    AssertFalse((root.Description ?? "").Contains("Revise the root report once.", StringComparison.Ordinal), "A stage never reads another stage's description");
                    AssertContains("Stage 3 of 3 (Worker): Revise the root report once.", revision.Description ?? "", "The second Worker reads that it revises");
                    AssertEqual("Summarize the module", linter.Description, "A stage without a description keeps the dispatched description unchanged");
                }
            });

            await RunTest("Architect fan-out clones full downstream chain and lands only terminal stage", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    DirCreatingGitStub git = new DirCreatingGitStub();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    MissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, git: git, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    captainService.OnLaunchAgent = (Captain c, Mission m, Dock d) => Task.FromResult(1000 + git.WorktreeCalls.Count);

                    int landingCalls = 0;
                    missionService.OnMissionComplete = (Mission mission, Dock dock) =>
                    {
                        landingCalls++;
                        mission.Status = MissionStatusEnum.Complete;
                        mission.CompletedUtc = DateTime.UtcNow;
                        mission.LastUpdateUtc = DateTime.UtcNow;
                        return testDb.Driver.Missions.UpdateAsync(mission);
                    };

                    Vessel vessel = new Vessel("fanout-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
                    vessel.WorkingDirectory = Path.Combine(Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
                    vessel.DefaultBranch = "main";
                    vessel.BranchCleanupPolicy = BranchCleanupPolicyEnum.LocalAndRemote;
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain captain1 = new Captain("fanout-captain-1");
                    captain1.State = CaptainStateEnum.Idle;
                    captain1 = await testDb.Driver.Captains.CreateAsync(captain1).ConfigureAwait(false);

                    Captain captain2 = new Captain("fanout-captain-2");
                    captain2.State = CaptainStateEnum.Idle;
                    captain2 = await testDb.Driver.Captains.CreateAsync(captain2).ConfigureAwait(false);

                    Voyage voyage = new Voyage("fanout-voyage");
                    voyage = await testDb.Driver.Voyages.CreateAsync(voyage).ConfigureAwait(false);

                    Mission architect = new Mission("[Architect] Plan", "Break this down");
                    architect.VesselId = vessel.Id;
                    architect.VoyageId = voyage.Id;
                    architect.CaptainId = captain1.Id;
                    architect.Persona = "Architect";
                    architect.Status = MissionStatusEnum.InProgress;
                    architect.BranchName = "armada/fanout/architect";
                    architect = await testDb.Driver.Missions.CreateAsync(architect).ConfigureAwait(false);

                    Dock architectDock = new Dock(vessel.Id);
                    architectDock.CaptainId = captain1.Id;
                    architectDock.WorktreePath = Path.Combine(settings.DocksDirectory, vessel.Name, architect.Id);
                    architectDock.BranchName = architect.BranchName;
                    architectDock.Active = true;
                    architectDock = await testDb.Driver.Docks.CreateAsync(architectDock).ConfigureAwait(false);
                    architect.DockId = architectDock.Id;
                    await testDb.Driver.Missions.UpdateAsync(architect).ConfigureAwait(false);

                    Mission worker = new Mission("[Worker] Placeholder", "Initial worker");
                    worker.VesselId = vessel.Id;
                    worker.VoyageId = voyage.Id;
                    worker.Persona = "Worker";
                    worker.Status = MissionStatusEnum.Pending;
                    worker.DependsOnMissionId = architect.Id;
                    worker = await testDb.Driver.Missions.CreateAsync(worker).ConfigureAwait(false);

                    Mission testEngineer = new Mission("[Test Engineer] Placeholder", "Initial tests");
                    testEngineer.VesselId = vessel.Id;
                    testEngineer.VoyageId = voyage.Id;
                    testEngineer.Persona = "Test Engineer";
                    testEngineer.Status = MissionStatusEnum.Pending;
                    testEngineer.DependsOnMissionId = worker.Id;
                    testEngineer = await testDb.Driver.Missions.CreateAsync(testEngineer).ConfigureAwait(false);

                    Mission judge = new Mission("[Judge] Placeholder", "Initial review");
                    judge.VesselId = vessel.Id;
                    judge.VoyageId = voyage.Id;
                    judge.Persona = "Judge";
                    judge.Status = MissionStatusEnum.Pending;
                    judge.DependsOnMissionId = testEngineer.Id;
                    judge = await testDb.Driver.Missions.CreateAsync(judge).ConfigureAwait(false);

                    captain1.CurrentMissionId = architect.Id;
                    captain1.CurrentDockId = architectDock.Id;
                    await testDb.Driver.Captains.UpdateAsync(captain1).ConfigureAwait(false);

                    missionService.OnGetMissionOutput = _ =>
                        "[ARMADA:MISSION] Add API endpoint\nImplement endpoint\n" +
                        "[ARMADA:MISSION] Update docs\nDocument endpoint";

                    await missionService.HandleCompletionAsync(captain1, architect.Id).ConfigureAwait(false);

                    List<Mission> afterArchitect = await testDb.Driver.Missions.EnumerateByVoyageAsync(voyage.Id).ConfigureAwait(false);
                    AssertEqual(7, afterArchitect.Count, "Architect fan-out should create full cloned downstream chain");
                    AssertEqual(0, landingCalls, "Architect completion should not land while downstream stages remain");
                    AssertTrue(git.DeletedLocalBranches.Contains(architect.BranchName), "Architect branch should be deleted locally after successful handoff");
                    AssertTrue(git.DeletedRemoteBranches.Contains(architect.BranchName), "Architect branch should be deleted remotely after successful handoff");

                    Mission? apiWorker = afterArchitect.FirstOrDefault(m => m.Title == "Add API endpoint [Worker]");
                    Mission? apiTest = afterArchitect.FirstOrDefault(m => m.Title == "Add API endpoint [Test Engineer]");
                    Mission? apiJudge = afterArchitect.FirstOrDefault(m => m.Title == "Add API endpoint [Judge]");
                    Mission? docsWorker = afterArchitect.FirstOrDefault(m => m.Title == "Update docs [Worker]");
                    Mission? docsTest = afterArchitect.FirstOrDefault(m => m.Title == "Update docs [Test Engineer]");
                    Mission? docsJudge = afterArchitect.FirstOrDefault(m => m.Title == "Update docs [Judge]");

                    AssertNotNull(apiWorker, "Primary worker should exist");
                    AssertNotNull(apiTest, "Primary test stage should exist");
                    AssertNotNull(apiJudge, "Primary judge stage should exist");
                    AssertNotNull(docsWorker, "Secondary worker should exist");
                    AssertNotNull(docsTest, "Secondary test stage should exist");
                    AssertNotNull(docsJudge, "Secondary judge stage should exist");
                    AssertEqual(docsWorker!.Id, docsTest!.DependsOnMissionId, "Cloned test stage should depend on cloned worker");
                    AssertEqual(docsTest.Id, docsJudge!.DependsOnMissionId, "Cloned judge stage should depend on cloned test stage");
                    AssertTrue(String.IsNullOrEmpty(docsWorker.BranchName), "Cloned worker should wait for its own branch assignment");
                    AssertContains("Implement endpoint", apiTest!.Description ?? String.Empty, "Primary test stage should inherit architect-split mission scope");
                    AssertContains("Implement endpoint", apiJudge!.Description ?? String.Empty, "Primary judge stage should inherit architect-split mission scope");
                    AssertContains("Document endpoint", docsTest.Description ?? String.Empty, "Cloned test stage should inherit architect-split mission scope");
                    AssertContains("Document endpoint", docsJudge.Description ?? String.Empty, "Cloned judge stage should inherit architect-split mission scope");
                    AssertContains(MissionService.ArchitectDerivedBriefPreamble, apiWorker!.Description ?? String.Empty, "every Architect-derived Worker brief carries the plan-block label rule");
                    AssertContains(MissionService.ArchitectDerivedBriefPreamble, docsJudge.Description ?? String.Empty, "the cloned Judge brief carries the same rule");

                    apiWorker = await testDb.Driver.Missions.ReadAsync(apiWorker!.Id).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.InProgress, apiWorker!.Status, "Primary worker should auto-dispatch after architect completion");

                    Captain? workerCaptain = await testDb.Driver.Captains.ReadAsync(apiWorker.CaptainId!).ConfigureAwait(false);
                    missionService.OnGetMissionOutput = _ =>
                        "[ARMADA:RESULT] COMPLETE\nImplemented the API endpoint with request validation and added unit tests covering the success and error paths. The endpoint returns 200 with the expected payload and 400 on invalid input. All tests pass locally and the change is committed to the mission branch.";
                    await missionService.HandleCompletionAsync(workerCaptain!, apiWorker.Id).ConfigureAwait(false);

                    apiWorker = await testDb.Driver.Missions.ReadAsync(apiWorker.Id).ConfigureAwait(false);
                    apiTest = await testDb.Driver.Missions.ReadAsync(apiTest!.Id).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.WorkProduced, apiWorker!.Status, "Worker should remain WorkProduced until downstream review completes");
                    AssertEqual(0, landingCalls, "Worker completion should not trigger landing");
                    AssertEqual(MissionStatusEnum.InProgress, apiTest!.Status, "Test stage should start after worker completion");

                    Captain? testCaptain = await testDb.Driver.Captains.ReadAsync(apiTest.CaptainId!).ConfigureAwait(false);
                    missionService.OnGetMissionOutput = _ =>
                        "[ARMADA:RESULT] COMPLETE\nAdded integration tests for the new endpoint covering success, validation failure, and authentication rejection paths. Verified the suite passes against the committed change and documented the negative-path coverage in the test file.";
                    await missionService.HandleCompletionAsync(testCaptain!, apiTest.Id).ConfigureAwait(false);

                    apiTest = await testDb.Driver.Missions.ReadAsync(apiTest.Id).ConfigureAwait(false);
                    apiJudge = await testDb.Driver.Missions.ReadAsync(apiJudge!.Id).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.WorkProduced, apiTest!.Status, "Test Engineer should remain WorkProduced until judge completes");
                    AssertEqual(0, landingCalls, "Test Engineer completion should not trigger landing");
                    AssertEqual(MissionStatusEnum.InProgress, apiJudge!.Status, "Judge should start after Test Engineer completion");

                    Captain? judgeCaptain = await testDb.Driver.Captains.ReadAsync(apiJudge.CaptainId!).ConfigureAwait(false);
                    missionService.OnGetMissionOutput = _ =>
                        "## Completeness\n" +
                        "The staged work covers the assigned requirements and there are no missing deliverables in this chain.\n\n" +
                        "## Correctness\n" +
                        "The implementation and test updates are coherent, and I do not see logic or scope defects in the reviewed diff.\n\n" +
                        "## Tests\n" +
                        "The automated tests added in the prior stage cover the reviewed behavior adequately for this mission.\n\n" +
                        "## Failure Modes\n" +
                        "I reviewed the relevant edge and failure behavior for this scope and did not find any unresolved blockers.\n\n" +
                        "## Verdict\n" +
                        "[ARMADA:VERDICT] PASS\n" +
                        "The work is complete and correctly scoped.\n" +
                        "tokens used\n" +
                        "48,676";
                    // The voyage has split into two lanes, so the green must measure this lane's branch to
                    // decide this lane's Judge.
                    await AddGreenVoyageCheckAsync(testDb, voyage.Id, apiWorker.BranchName).ConfigureAwait(false);
                    await missionService.HandleCompletionAsync(judgeCaptain!, apiJudge.Id).ConfigureAwait(false);

                    apiJudge = await testDb.Driver.Missions.ReadAsync(apiJudge.Id).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.Complete, apiJudge!.Status, "Judge completion should trigger terminal landing");
                    AssertEqual(1, landingCalls, "Only the terminal judge stage should land");
                }
            });

            await RunTest("Architect fan-out honors explicit mission dependencies across worker chains", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    DirCreatingGitStub git = new DirCreatingGitStub();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    MissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, git: git, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    captainService.OnLaunchAgent = (Captain c, Mission m, Dock d) => Task.FromResult(2000 + git.WorktreeCalls.Count);

                    int landingCalls = 0;
                    missionService.OnMissionComplete = (Mission mission, Dock dock) =>
                    {
                        landingCalls++;
                        mission.Status = MissionStatusEnum.Complete;
                        mission.CompletedUtc = DateTime.UtcNow;
                        mission.LastUpdateUtc = DateTime.UtcNow;
                        return testDb.Driver.Missions.UpdateAsync(mission);
                    };

                    Vessel vessel = new Vessel("sequenced-fanout-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
                    vessel.WorkingDirectory = Path.Combine(Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
                    vessel.DefaultBranch = "main";
                    vessel.BranchCleanupPolicy = BranchCleanupPolicyEnum.LocalAndRemote;
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain architectCaptain = new Captain("sequenced-architect");
                    architectCaptain.State = CaptainStateEnum.Idle;
                    architectCaptain = await testDb.Driver.Captains.CreateAsync(architectCaptain).ConfigureAwait(false);

                    Captain workerCaptain = new Captain("sequenced-worker");
                    workerCaptain.State = CaptainStateEnum.Idle;
                    workerCaptain = await testDb.Driver.Captains.CreateAsync(workerCaptain).ConfigureAwait(false);

                    Captain reviewerCaptain = new Captain("sequenced-reviewer");
                    reviewerCaptain.State = CaptainStateEnum.Idle;
                    reviewerCaptain = await testDb.Driver.Captains.CreateAsync(reviewerCaptain).ConfigureAwait(false);

                    Voyage voyage = new Voyage("sequenced-fanout-voyage");
                    voyage = await testDb.Driver.Voyages.CreateAsync(voyage).ConfigureAwait(false);

                    Mission architect = new Mission("[Architect] Plan", "Break this down");
                    architect.VesselId = vessel.Id;
                    architect.VoyageId = voyage.Id;
                    architect.CaptainId = architectCaptain.Id;
                    architect.Persona = "Architect";
                    architect.Status = MissionStatusEnum.InProgress;
                    architect.BranchName = "armada/sequenced/architect";
                    architect = await testDb.Driver.Missions.CreateAsync(architect).ConfigureAwait(false);

                    Dock architectDock = new Dock(vessel.Id);
                    architectDock.CaptainId = architectCaptain.Id;
                    architectDock.WorktreePath = Path.Combine(settings.DocksDirectory, vessel.Name, architect.Id);
                    architectDock.BranchName = architect.BranchName;
                    architectDock.Active = true;
                    architectDock = await testDb.Driver.Docks.CreateAsync(architectDock).ConfigureAwait(false);
                    architect.DockId = architectDock.Id;
                    await testDb.Driver.Missions.UpdateAsync(architect).ConfigureAwait(false);

                    Mission worker = new Mission("[Worker] Placeholder", "Initial worker");
                    worker.VesselId = vessel.Id;
                    worker.VoyageId = voyage.Id;
                    worker.Persona = "Worker";
                    worker.Status = MissionStatusEnum.Pending;
                    worker.DependsOnMissionId = architect.Id;
                    worker = await testDb.Driver.Missions.CreateAsync(worker).ConfigureAwait(false);

                    Mission testEngineer = new Mission("[Test Engineer] Placeholder", "Initial tests");
                    testEngineer.VesselId = vessel.Id;
                    testEngineer.VoyageId = voyage.Id;
                    testEngineer.Persona = "Test Engineer";
                    testEngineer.Status = MissionStatusEnum.Pending;
                    testEngineer.DependsOnMissionId = worker.Id;
                    testEngineer = await testDb.Driver.Missions.CreateAsync(testEngineer).ConfigureAwait(false);

                    Mission judge = new Mission("[Judge] Placeholder", "Initial review");
                    judge.VesselId = vessel.Id;
                    judge.VoyageId = voyage.Id;
                    judge.Persona = "Judge";
                    judge.Status = MissionStatusEnum.Pending;
                    judge.DependsOnMissionId = testEngineer.Id;
                    judge = await testDb.Driver.Missions.CreateAsync(judge).ConfigureAwait(false);

                    architectCaptain.CurrentMissionId = architect.Id;
                    architectCaptain.CurrentDockId = architectDock.Id;
                    await testDb.Driver.Captains.UpdateAsync(architectCaptain).ConfigureAwait(false);

                    missionService.OnGetMissionOutput = _ =>
                        "[ARMADA:MISSION] Add core model properties\n" +
                        "Update Captain.cs and Mission.cs.\n" +
                        "[ARMADA:MISSION] Extend secondary backends\n" +
                        "Depends on: Mission 1 (core model changes must land first)\n" +
                        "Update PostgreSQL, MySQL, and migration scripts.";

                    await missionService.HandleCompletionAsync(architectCaptain, architect.Id).ConfigureAwait(false);

                    List<Mission> afterArchitect = await testDb.Driver.Missions.EnumerateByVoyageAsync(voyage.Id).ConfigureAwait(false);
                    Mission? coreWorker = afterArchitect.FirstOrDefault(m => m.Title == "Add core model properties [Worker]");
                    Mission? coreTest = afterArchitect.FirstOrDefault(m => m.Title == "Add core model properties [Test Engineer]");
                    Mission? coreJudge = afterArchitect.FirstOrDefault(m => m.Title == "Add core model properties [Judge]");
                    Mission? backendWorker = afterArchitect.FirstOrDefault(m => m.Title == "Extend secondary backends [Worker]");
                    Mission? backendTest = afterArchitect.FirstOrDefault(m => m.Title == "Extend secondary backends [Test Engineer]");
                    Mission? backendJudge = afterArchitect.FirstOrDefault(m => m.Title == "Extend secondary backends [Judge]");

                    AssertNotNull(coreWorker, "Primary worker should exist");
                    AssertNotNull(coreTest, "Primary test stage should exist");
                    AssertNotNull(coreJudge, "Primary judge stage should exist");
                    AssertNotNull(backendWorker, "Dependent worker should exist");
                    AssertNotNull(backendTest, "Dependent test stage should exist");
                    AssertNotNull(backendJudge, "Dependent judge stage should exist");
                    AssertEqual(coreJudge!.Id, backendWorker!.DependsOnMissionId, "Dependent worker should wait for the upstream chain's terminal stage");
                    AssertFalse((backendWorker.Description ?? String.Empty).Contains("Depends on:", StringComparison.OrdinalIgnoreCase),
                        "Dependency metadata should be removed from the worker description after parsing");
                    AssertEqual(MissionStatusEnum.InProgress, coreWorker!.Status, "Primary worker should auto-dispatch after architect completion");
                    AssertEqual(MissionStatusEnum.Pending, backendWorker.Status, "Dependent worker should remain pending until the upstream chain completes");

                    Captain? activeWorkerCaptain = await testDb.Driver.Captains.ReadAsync(coreWorker.CaptainId!).ConfigureAwait(false);
                    missionService.OnGetMissionOutput = _ =>
                        "[ARMADA:RESULT] COMPLETE\nAdded the core model properties to Captain and Mission including the new status fields, serialization round-trip coverage, and the migration script that applies the columns. The unit suite passes against the committed branch.";
                    await missionService.HandleCompletionAsync(activeWorkerCaptain!, coreWorker.Id).ConfigureAwait(false);

                    coreTest = await testDb.Driver.Missions.ReadAsync(coreTest!.Id).ConfigureAwait(false);
                    backendWorker = await testDb.Driver.Missions.ReadAsync(backendWorker.Id).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.InProgress, coreTest!.Status, "Primary test stage should start after the primary worker");
                    AssertEqual(MissionStatusEnum.Pending, backendWorker!.Status, "Dependent worker should still wait while upstream review is running");

                    Captain? activeTestCaptain = await testDb.Driver.Captains.ReadAsync(coreTest.CaptainId!).ConfigureAwait(false);
                    missionService.OnGetMissionOutput = _ =>
                        "[ARMADA:RESULT] COMPLETE\nExtended the automated test coverage for the core model changes including the new properties, defaults, and serialization edge cases. The full suite passes and the added tests are committed to the mission branch.";
                    await missionService.HandleCompletionAsync(activeTestCaptain!, coreTest.Id).ConfigureAwait(false);

                    coreJudge = await testDb.Driver.Missions.ReadAsync(coreJudge.Id).ConfigureAwait(false);
                    backendWorker = await testDb.Driver.Missions.ReadAsync(backendWorker.Id).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.InProgress, coreJudge!.Status, "Primary judge should start after the primary test stage");
                    AssertEqual(MissionStatusEnum.Pending, backendWorker!.Status, "Dependent worker should still wait while the primary judge is running");

                    Captain? activeJudgeCaptain = await testDb.Driver.Captains.ReadAsync(coreJudge.CaptainId!).ConfigureAwait(false);
                    missionService.OnGetMissionOutput = _ =>
                        "## Completeness\n" +
                        "The upstream worker and test stages completed the requested scope and nothing material is missing.\n\n" +
                        "## Correctness\n" +
                        "I reviewed the diff and prior output and did not find correctness issues in the completed upstream chain.\n\n" +
                        "## Tests\n" +
                        "The upstream tests cover the changed behavior and are sufficient for this dependency chain.\n\n" +
                        "## Failure Modes\n" +
                        "Relevant error and edge paths were reviewed for this scope and I do not see unresolved safety concerns.\n\n" +
                        "## Verdict\n" +
                        "[ARMADA:VERDICT] PASS\n" +
                        "Upstream chain is approved.\n";
                    await AddGreenVoyageCheckAsync(testDb, voyage.Id).ConfigureAwait(false);
                    await missionService.HandleCompletionAsync(activeJudgeCaptain!, coreJudge.Id).ConfigureAwait(false);

                    coreJudge = await testDb.Driver.Missions.ReadAsync(coreJudge.Id).ConfigureAwait(false);
                    backendWorker = await testDb.Driver.Missions.ReadAsync(backendWorker.Id).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.WorkProduced, coreJudge!.Status, "Upstream judge should remain WorkProduced while dependent stages still exist");
                    AssertEqual(0, landingCalls, "Upstream judge should not land while a dependent worker chain remains");
                    AssertEqual(MissionStatusEnum.InProgress, backendWorker!.Status, "Dependent worker should start once the upstream chain completes");
                    AssertEqual(coreJudge.BranchName, backendWorker.BranchName, "Dependent worker should inherit the approved upstream branch");
                }
            });

            // A chain with a revising Worker carries two Worker stages with the same title. An explicit
            // dependency must move the slice's initial Worker, the stage that starts the slice, never its
            // revising Worker further down the same chain.
            await RunTest("Architect dependency moves the slice's initial Worker, not a same-titled revising Worker", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    NewestFirstMissionMethods.Install(testDb.Driver);
                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    DirCreatingGitStub git = new DirCreatingGitStub();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    MissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, git: git, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    captainService.OnLaunchAgent = (Captain c, Mission m, Dock d) => Task.FromResult(6000 + git.WorktreeCalls.Count);

                    Vessel vessel = new Vessel("revising-fanout-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
                    vessel.WorkingDirectory = Path.Combine(Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
                    vessel.DefaultBranch = "main";
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain architectCaptain = await testDb.Driver.Captains.CreateAsync(new Captain("revising-architect") { State = CaptainStateEnum.Idle }).ConfigureAwait(false);
                    for (int i = 0; i < 5; i++)
                        await testDb.Driver.Captains.CreateAsync(new Captain("revising-worker-" + i) { State = CaptainStateEnum.Idle }).ConfigureAwait(false);

                    Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("revising-fanout-voyage")).ConfigureAwait(false);

                    Mission architect = new Mission("[Architect] Plan", "Break this down");
                    architect.VesselId = vessel.Id;
                    architect.VoyageId = voyage.Id;
                    architect.CaptainId = architectCaptain.Id;
                    architect.Persona = "Architect";
                    architect.Status = MissionStatusEnum.InProgress;
                    architect.BranchName = "armada/revising/architect";
                    architect = await testDb.Driver.Missions.CreateAsync(architect).ConfigureAwait(false);

                    Dock architectDock = new Dock(vessel.Id);
                    architectDock.CaptainId = architectCaptain.Id;
                    architectDock.WorktreePath = Path.Combine(settings.DocksDirectory, vessel.Name, architect.Id);
                    architectDock.BranchName = architect.BranchName;
                    architectDock.Active = true;
                    architectDock = await testDb.Driver.Docks.CreateAsync(architectDock).ConfigureAwait(false);
                    architect.DockId = architectDock.Id;
                    await testDb.Driver.Missions.UpdateAsync(architect).ConfigureAwait(false);

                    string previous = architect.Id;
                    foreach ((string title, string persona) in new[] { ("[Worker] Placeholder", "Worker"), ("[Test Engineer] Placeholder", "Test Engineer"), ("[Worker] Placeholder", "Worker"), ("[Judge] Placeholder", "Judge") })
                    {
                        Mission stage = new Mission(title, "Template stage");
                        stage.VesselId = vessel.Id;
                        stage.VoyageId = voyage.Id;
                        stage.Persona = persona;
                        stage.Status = MissionStatusEnum.Pending;
                        stage.DependsOnMissionId = previous;
                        stage = await testDb.Driver.Missions.CreateAsync(stage).ConfigureAwait(false);
                        previous = stage.Id;
                    }

                    architectCaptain.CurrentMissionId = architect.Id;
                    architectCaptain.CurrentDockId = architectDock.Id;
                    await testDb.Driver.Captains.UpdateAsync(architectCaptain).ConfigureAwait(false);

                    missionService.OnGetMissionOutput = _ =>
                        "[ARMADA:MISSION] Add the core model\n" +
                        "Update the model types.\n" +
                        "[ARMADA:MISSION] Add the service layer\n" +
                        "Depends on: Mission 1\n" +
                        "Use the new model in the service.\n" +
                        "[ARMADA:MISSION] Add the client panel\n" +
                        "Depends on: Mission 2\n" +
                        "Show the service data in the panel.\n" +
                        "[ARMADA:MISSION] Add the client routes\n" +
                        "Depends on: Mission 3\n" +
                        "Expose the panel routes.\n" +
                        "[ARMADA:MISSION] Connect the interface\n" +
                        "Depends on: Mission 4\n" +
                        "Connect the completed route and panel contracts.";

                    await missionService.HandleCompletionAsync(architectCaptain, architect.Id).ConfigureAwait(false);

                    List<Mission> rows = await testDb.Driver.Missions.EnumerateByVoyageAsync(voyage.Id).ConfigureAwait(false);
                    static Mission testStageOf(List<Mission> all, string title) => all.Single(m => m.Title == title + " [Test Engineer]");
                    string[] titles = { "Add the core model", "Add the service layer", "Add the client panel", "Add the client routes", "Connect the interface" };
                    Mission[] roots = new Mission[5];
                    Mission[] revising = new Mission[5];
                    Mission[] judges = new Mission[5];
                    for (int i = 0; i < 5; i++)
                    {
                        List<Mission> workers = rows.Where(m => m.Title == titles[i] + " [Worker]").ToList();
                        AssertEqual(2, workers.Count, titles[i] + " has an initial and a revising Worker with the same title");
                        Mission? testStage = rows.FirstOrDefault(m => m.Title == titles[i] + " [Test Engineer]");
                        AssertNotNull(testStage, titles[i] + " has its Test Engineer stage");
                        judges[i] = rows.Single(m => m.Title == titles[i] + " [Judge]");
                        revising[i] = workers.Single(m => m.Id == judges[i].DependsOnMissionId);
                        roots[i] = workers.Single(m => m.Id != revising[i].Id);
                        AssertEqual(revising[i].Id, workers[0].Id,
                            "The fixture returns the newer revising Worker first, as PostgreSQL does.");
                        AssertEqual(testStage!.Id, revising[i].DependsOnMissionId,
                            titles[i] + " revising Worker keeps its own Test Engineer dependency");
                        AssertEqual(roots[i].Id, testStage!.DependsOnMissionId, titles[i] + " Test Engineer follows its initial Worker");
                    }

                    AssertEqual(architect.Id, roots[0].DependsOnMissionId, "The core model slice starts from the Architect");
                    AssertEqual(judges[0].Id, roots[1].DependsOnMissionId, "The service slice's initial Worker waits for the core model slice's Judge");
                    AssertEqual(judges[1].Id, roots[2].DependsOnMissionId, "The panel slice's initial Worker waits for the service slice's Judge");
                    AssertEqual(testStageOf(rows, titles[1]).Id, revising[1].DependsOnMissionId, "The service slice's revising Worker keeps its own chain edge");
                    AssertEqual(testStageOf(rows, titles[2]).Id, revising[2].DependsOnMissionId, "The panel slice's revising Worker keeps its own chain edge");
                    AssertEqual(MissionStatusEnum.Pending, roots[1].Status, "The service slice does not start before the core model slice ends");
                    AssertEqual(MissionStatusEnum.Pending, roots[2].Status, "The panel slice does not start before the service slice ends");
                    for (int i = 1; i < titles.Length; i++)
                    {
                        AssertEqual(judges[i - 1].Id, roots[i].DependsOnMissionId,
                            "Every serial initial Worker waits for the preceding slice's terminal Judge.");
                        AssertEqual(MissionStatusEnum.Pending, roots[i].Status,
                            "A downstream slice cannot start while its accepted predecessor has not finished.");
                    }
                }
            });

            await RunTest("Architect handoff refuses undefined cyclic self and forward dependencies before fan-out", async () =>
            {
                foreach (string dependency in new[] { "M99", "M1", "M2", "Second task", "Unknown task", "Mission 1 and Mission 3", "Mission 1 typo" })
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                    {
                        bool malformedNumeric = dependency == "Mission 1 and Mission 3" || dependency == "Mission 1 typo";
                        string plan = malformedNumeric
                            ? "[ARMADA:MISSION] First task\nImplement the first contract.\n"
                                + "[ARMADA:MISSION] Second task\nDepends on: " + dependency
                                + "\nImplement the dependent contract.\n[ARMADA:MISSION] Third task\nDepends on: M2\nUse the dependent contract."
                            : "[ARMADA:MISSION] First task\nDepends on: " + dependency
                                + "\nImplement the first contract.\n[ARMADA:MISSION] Second task\nDepends on: M1\nImplement the dependent contract.";
                        PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, new DirCreatingGitStub(),
                            startFromRef: null, recordedStartCommit: null, dependsOnPredecessor: false,
                            headCommit: RecoveryTipCommit, diff: "", output: plan).ConfigureAwait(false);
                        AssertEqual(MissionStatusEnum.Failed, outcome.Architect.Status,
                            "An invalid dependency must fail the Architect instead of creating independent work: " + dependency);
                        AssertContains("must name an earlier mission", outcome.Architect.FailureReason ?? String.Empty);
                        AssertEqual(2, outcome.VoyageMissions.Count,
                            "Validation must precede both template rewriting and additional slice creation.");
                        AssertEqual("[Worker] Placeholder", outcome.Worker.Title,
                            "The invalid plan must not replace the original Worker template.");
                        AssertNull(outcome.Worker.BranchName, "An invalid plan must not prepare a downstream branch.");
                    }
                }
            });

            await RunTest("Architect handoff preserves an earlier title that starts with a number", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    string plan = "[ARMADA:MISSION] 64-bit support\nImplement the platform contract.\n"
                        + "[ARMADA:MISSION] Use the platform contract\nDepends on: 64-bit support\nUse the completed contract.";
                    PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, new DirCreatingGitStub(),
                        startFromRef: null, recordedStartCommit: null, dependsOnPredecessor: false,
                        headCommit: RecoveryTipCommit, diff: "", output: plan).ConfigureAwait(false);
                    Mission first = outcome.VoyageMissions.Single(m => m.Title == "64-bit support [Worker]");
                    Mission second = outcome.VoyageMissions.Single(m => m.Title == "Use the platform contract [Worker]");
                    AssertEqual(first.Id, second.DependsOnMissionId, "A numeric prefix does not replace the exact earlier title.");
                    AssertEqual(MissionStatusEnum.Pending, second.Status, "The dependency remains ordered.");
                }
            });

            // A planner that commits behaviour strands every fan-out worker below it: they are cut
            // without that commit by design and fail stage_base_missing two stages later, read as a
            // captain fault. The handoff fails the planner by name and creates no workers.
            await RunTest("Architect handoff fails a planner that committed code and creates no fan-out", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    DirCreatingGitStub git = new DirCreatingGitStub();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    MissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    captainService.OnLaunchAgent = (Captain c, Mission m, Dock d) => Task.FromResult(4000 + git.WorktreeCalls.Count);

                    Vessel vessel = new Vessel("planner-code-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
                    vessel.WorkingDirectory = Path.Combine(Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
                    vessel.DefaultBranch = "main";
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain architectCaptain = new Captain("planner-code-architect");
                    architectCaptain.State = CaptainStateEnum.Working;
                    architectCaptain = await testDb.Driver.Captains.CreateAsync(architectCaptain).ConfigureAwait(false);

                    Voyage voyage = new Voyage("planner-code-voyage");
                    voyage = await testDb.Driver.Voyages.CreateAsync(voyage).ConfigureAwait(false);

                    Mission architect = new Mission("[Architect] Plan", "Break this down");
                    architect.VesselId = vessel.Id;
                    architect.VoyageId = voyage.Id;
                    architect.CaptainId = architectCaptain.Id;
                    architect.Persona = "Architect";
                    architect.Status = MissionStatusEnum.InProgress;
                    architect.BranchName = "armada/planner-code/architect";
                    architect = await testDb.Driver.Missions.CreateAsync(architect).ConfigureAwait(false);

                    Dock architectDock = new Dock(vessel.Id);
                    architectDock.CaptainId = architectCaptain.Id;
                    architectDock.WorktreePath = Path.Combine(settings.DocksDirectory, vessel.Name, architect.Id);
                    architectDock.BranchName = architect.BranchName;
                    architectDock.Active = true;
                    architectDock = await testDb.Driver.Docks.CreateAsync(architectDock).ConfigureAwait(false);
                    architect.DockId = architectDock.Id;
                    await testDb.Driver.Missions.UpdateAsync(architect).ConfigureAwait(false);

                    Mission worker = new Mission("[Worker] Placeholder", "Initial worker");
                    worker.VesselId = vessel.Id;
                    worker.VoyageId = voyage.Id;
                    worker.Persona = "Worker";
                    worker.Status = MissionStatusEnum.Pending;
                    worker.DependsOnMissionId = architect.Id;
                    worker = await testDb.Driver.Missions.CreateAsync(worker).ConfigureAwait(false);

                    // The planner's captured diff carries behaviour, not a plan.
                    missionService.OnCaptureDiff = async (Mission m, Dock d) =>
                    {
                        Mission? stored = await testDb.Driver.Missions.ReadAsync(m.Id).ConfigureAwait(false);
                        stored!.DiffSnapshot = "diff --git a/src/Catalog/Reader.cs b/src/Catalog/Reader.cs\n--- a/src/Catalog/Reader.cs\n+++ b/src/Catalog/Reader.cs\n@@ -1 +1,2 @@\n+class Reader { }\ndiff --git a/docs/plan.md b/docs/plan.md\n--- a/docs/plan.md\n+++ b/docs/plan.md\n@@ -1 +1 @@\n+plan\n";
                        await testDb.Driver.Missions.UpdateAsync(stored).ConfigureAwait(false);
                    };
                    missionService.OnGetMissionOutput = _ =>
                        "[ARMADA:MISSION]\n" +
                        "title: Implement the reader\n" +
                        "goal: Read the catalogue\n" +
                        "inputs: the catalogue file\n" +
                        "deliverables: Reader.cs\n" +
                        "dependencies: none\n" +
                        "risks: none\n" +
                        "done_when: tests pass\n" +
                        "[/ARMADA:MISSION]";

                    await missionService.HandleCompletionAsync(architectCaptain, architect.Id).ConfigureAwait(false);

                    Mission? updatedArchitect = await testDb.Driver.Missions.ReadAsync(architect.Id).ConfigureAwait(false);
                    List<Mission> afterArchitect = await testDb.Driver.Missions.EnumerateByVoyageAsync(voyage.Id).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.Failed, updatedArchitect!.Status, "A planner that committed code fails at its own handoff");
                    AssertContains(MissionService.PlannerCommittedCodeReason, updatedArchitect.FailureReason ?? String.Empty, "The failure names the rule");
                    AssertContains("src/Catalog/Reader.cs", updatedArchitect.FailureReason ?? String.Empty, "The failure names the behaviour-carrying file");
                    AssertEqual(2, afterArchitect.Count, "No fan-out worker is created against a base that lacks the planner's commit");
                    List<ArmadaEvent> events = await testDb.Driver.Events.EnumerateByTypeAsync("mission.planner_committed_code").ConfigureAwait(false);
                    AssertEqual(1, events.Count, "The overreach is recorded as an event");
                }
            });

            await RunTest("Architect handoff accepts a planner whose diff is documentation only", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    DirCreatingGitStub git = new DirCreatingGitStub();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    MissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    captainService.OnLaunchAgent = (Captain c, Mission m, Dock d) => Task.FromResult(4000 + git.WorktreeCalls.Count);

                    Vessel vessel = new Vessel("planner-docs-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
                    vessel.WorkingDirectory = Path.Combine(Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
                    vessel.DefaultBranch = "main";
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain architectCaptain = new Captain("planner-docs-architect");
                    architectCaptain.State = CaptainStateEnum.Working;
                    architectCaptain = await testDb.Driver.Captains.CreateAsync(architectCaptain).ConfigureAwait(false);

                    Voyage voyage = new Voyage("planner-docs-voyage");
                    voyage = await testDb.Driver.Voyages.CreateAsync(voyage).ConfigureAwait(false);

                    Mission architect = new Mission("[Architect] Plan", "Break this down");
                    architect.VesselId = vessel.Id;
                    architect.VoyageId = voyage.Id;
                    architect.CaptainId = architectCaptain.Id;
                    architect.Persona = "Architect";
                    architect.Status = MissionStatusEnum.InProgress;
                    architect.BranchName = "armada/planner-docs/architect";
                    architect = await testDb.Driver.Missions.CreateAsync(architect).ConfigureAwait(false);

                    Dock architectDock = new Dock(vessel.Id);
                    architectDock.CaptainId = architectCaptain.Id;
                    architectDock.WorktreePath = Path.Combine(settings.DocksDirectory, vessel.Name, architect.Id);
                    architectDock.BranchName = architect.BranchName;
                    architectDock.Active = true;
                    architectDock = await testDb.Driver.Docks.CreateAsync(architectDock).ConfigureAwait(false);
                    architect.DockId = architectDock.Id;
                    await testDb.Driver.Missions.UpdateAsync(architect).ConfigureAwait(false);

                    Mission worker = new Mission("[Worker] Placeholder", "Initial worker");
                    worker.VesselId = vessel.Id;
                    worker.VoyageId = voyage.Id;
                    worker.Persona = "Worker";
                    worker.Status = MissionStatusEnum.Pending;
                    worker.DependsOnMissionId = architect.Id;
                    worker = await testDb.Driver.Missions.CreateAsync(worker).ConfigureAwait(false);

                    missionService.OnCaptureDiff = async (Mission m, Dock d) =>
                    {
                        Mission? stored = await testDb.Driver.Missions.ReadAsync(m.Id).ConfigureAwait(false);
                        stored!.DiffSnapshot = "diff --git a/docs/plan.md b/docs/plan.md\n--- a/docs/plan.md\n+++ b/docs/plan.md\n@@ -1 +1 @@\n+plan\n";
                        await testDb.Driver.Missions.UpdateAsync(stored).ConfigureAwait(false);
                    };
                    missionService.OnGetMissionOutput = _ =>
                        "[ARMADA:MISSION]\n" +
                        "title: Implement the reader\n" +
                        "goal: Read the catalogue\n" +
                        "inputs: the catalogue file\n" +
                        "deliverables: Reader.cs\n" +
                        "dependencies: none\n" +
                        "risks: none\n" +
                        "done_when: tests pass\n" +
                        "[/ARMADA:MISSION]";

                    await missionService.HandleCompletionAsync(architectCaptain, architect.Id).ConfigureAwait(false);

                    Mission? updatedArchitect = await testDb.Driver.Missions.ReadAsync(architect.Id).ConfigureAwait(false);
                    // The guard must not fire on a documentation-only diff; whether the plan itself parses
                    // is the parser's business and is pinned by its own tests.
                    AssertTrue(String.IsNullOrEmpty(updatedArchitect!.FailureReason) || !updatedArchitect.FailureReason.Contains(MissionService.PlannerCommittedCodeReason),
                        "A documentation-only planner diff is a plan; the code guard must not fire: " + (updatedArchitect.FailureReason ?? "(none)"));
                    List<ArmadaEvent> events = await testDb.Driver.Events.EnumerateByTypeAsync("mission.planner_committed_code").ConfigureAwait(false);
                    AssertEqual(0, events.Count, "No planner_committed_code event on a docs-only diff");
                }
            });

            // A planner started from a recovery tip inherits that tip's code. Only what the planner
            // itself changed after its start commit is planner-authored.
            await RunTest("Architect started from a recovery tip is not blamed for inherited code and its worker starts from that tip", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, new DirCreatingGitStub(),
                        startFromRef: RecoveryTipCommit, recordedStartCommit: null, dependsOnPredecessor: false, headCommit: RecoveryTipCommit,
                        diff: InheritedCodeDiff).ConfigureAwait(false);

                    AssertTrue(String.IsNullOrEmpty(outcome.Architect.FailureReason) || !outcome.Architect.FailureReason.Contains(MissionService.PlannerCommittedCodeReason),
                        "A planner whose head equals its start commit committed nothing: " + (outcome.Architect.FailureReason ?? "(none)"));
                    AssertEqual(0, outcome.PlannerEvents.Count, "No planner_committed_code event for inherited code");
                    AssertEqual(RecoveryTipCommit, outcome.Worker.StartFromRef, "The fan-out worker is cut from the recovery tip, not the target branch");
                }
            });

            await RunTest("Architect that commits code after a recovery-tip start still fails and names only its own paths", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    BetweenCommitsGitStub git = new BetweenCommitsGitStub();
                    git.ChangedPathsBetweenCommits = ChangedPathsRead.FromPaths(new List<string> { "src/Planner/Added.cs" });
                    const string plannerHead = "2222222222222222222222222222222222222222";

                    PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, git,
                        startFromRef: RecoveryTipCommit, recordedStartCommit: null, dependsOnPredecessor: false, headCommit: plannerHead,
                        diff: InheritedCodeDiff + "diff --git a/src/Planner/Added.cs b/src/Planner/Added.cs\n--- a/src/Planner/Added.cs\n+++ b/src/Planner/Added.cs\n@@ -0,0 +1 @@\n+class Added { }\n").ConfigureAwait(false);

                    AssertEqual(MissionStatusEnum.Failed, outcome.Architect.Status, "New behaviour committed by the planner still fails it");
                    AssertContains(MissionService.PlannerCommittedCodeReason, outcome.Architect.FailureReason ?? String.Empty);
                    AssertContains("src/Planner/Added.cs", outcome.Architect.FailureReason ?? String.Empty, "The failure names the planner's own path");
                    AssertFalse((outcome.Architect.FailureReason ?? String.Empty).Contains("tests/Inherited/RecoveryTests.cs"), "An inherited path is not attributed to the planner");
                    AssertEqual(RecoveryTipCommit + ".." + plannerHead, git.BetweenCommitsCalls.Single(), "The change is measured from the start commit to the planner's head");
                    AssertEqual(1, outcome.PlannerEvents.Count);
                    AssertContains("stage_start_to_head", outcome.PlannerEvents[0].Payload ?? String.Empty, "The event records how the change was measured");
                }
            });

            await RunTest("Architect whose start follows a predecessor uses the recorded dock start commit", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    const string predecessorTip = "3333333333333333333333333333333333333333";
                    PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, new DirCreatingGitStub(),
                        startFromRef: null, recordedStartCommit: predecessorTip, dependsOnPredecessor: true, headCommit: predecessorTip,
                        diff: InheritedCodeDiff).ConfigureAwait(false);

                    AssertTrue(String.IsNullOrEmpty(outcome.Architect.FailureReason) || !outcome.Architect.FailureReason.Contains(MissionService.PlannerCommittedCodeReason),
                        "The predecessor's code is inherited, not planner-authored: " + (outcome.Architect.FailureReason ?? "(none)"));
                    AssertEqual(predecessorTip, outcome.Worker.StartFromRef, "The fan-out worker builds on the predecessor's commit");
                }
            });

            await RunTest("Architect whose non-target start cannot be resolved fails closed and says why", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, new DirCreatingGitStub(),
                        startFromRef: "recover/accepted-tip", recordedStartCommit: null, dependsOnPredecessor: false, headCommit: "4444444444444444444444444444444444444444",
                        diff: InheritedCodeDiff).ConfigureAwait(false);

                    AssertEqual(MissionStatusEnum.Failed, outcome.Architect.Status, "Without start evidence inherited code cannot be told apart, so the guard keeps protecting");
                    AssertContains("start commit could not be resolved", outcome.Architect.FailureReason ?? String.Empty, "The reason says the attribution is unproven");
                    AssertContains("stage_start_unresolved", outcome.PlannerEvents.Single().Payload ?? String.Empty);
                }
            });

            // An Architect writes markdown, where double quotes pair across words and lines. Stored output
            // is redacted, and the redactor once replaced every such span with a placeholder, taking the
            // opening mission marker with it; the numbered steps inside the one block then became missions.
            await RunTest("One Architect block with numbered steps and quotes across lines yields exactly one worker chain", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    // The quote opened on the first line closes on the title line, so the span between
                    // them holds the opening marker, as in the observed output.
                    string plan =
                        "The ledger keeps Journal(\"kind, and the review is called\n" +
                        "daily-paper-review in the settings.\n\n" +
                        "[ARMADA:MISSION]\n" +
                        "title: Write the data dictionary\" for the ledger\n" +
                        "goal: Describe every stored field in one document\n" +
                        "Steps:\n" +
                        "1. List the journal kinds, such as \"settlement\" and\n" +
                        "2. Describe the \"fill\" record.\n" +
                        "3. Describe the risk book fields.\n" +
                        "4. Link each field to its writer.\n" +
                        "done_when: the document names every field\n" +
                        "[ARMADA:MISSION-END]\n";
                    PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, new DirCreatingGitStub(),
                        startFromRef: null, recordedStartCommit: null, dependsOnPredecessor: false, headCommit: RecoveryTipCommit,
                        diff: "", output: plan).ConfigureAwait(false);

                    AssertContains("[ARMADA:MISSION]", outcome.Architect.AgentOutput ?? String.Empty, "The stored output keeps the opening marker");
                    AssertFalse((outcome.Architect.AgentOutput ?? String.Empty).Contains("[REDACTED: malformed string]"), "Prose is not replaced");
                    List<Mission> workers = outcome.VoyageMissions.Where(m => m.Persona == "Worker").ToList();
                    AssertEqual(1, workers.Count, "One block is one worker chain, whatever its numbered steps");
                    AssertContains("Write the data dictionary", workers[0].Title, "The worker carries the block's title");
                    AssertEqual(0, outcome.FallbackEvents.Count, "A structured plan is never read by the numbered-line fallback");
                }
            });

            await RunTest("The handoff and the Architect parse tool read the same blocks, and both refuse an output with no opening marker", async () =>
            {
                ArchitectOutputParser parser = new ArchitectOutputParser();
                string strictTwo =
                    "[ARMADA:MISSION]\nid: M1\ntitle: First block\npreferredModel: mid\ndescription: Do the first part\n[ARMADA:MISSION-END]\n" +
                    "[ARMADA:MISSION]\nid: M2\ntitle: Second block\npreferredModel: mid\ndescription: Do the second part\n[ARMADA:MISSION-END]\n";
                string legacyOne = "[ARMADA:MISSION]\nid: M1\ntitle: Legacy block\npreferredModel: mid\ndescription: Old closing marker\n[/ARMADA:MISSION]\n";
                string endOnly = "The plan lost its opening line.\n1. First step\n2. Second step\n[ARMADA:MISSION-END]\n";

                foreach (string output in new[] { strictTwo, legacyOne })
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                    {
                        ArchitectParseResult parsed = parser.Parse(output);
                        PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, new DirCreatingGitStub(),
                            startFromRef: null, recordedStartCommit: null, dependsOnPredecessor: false, headCommit: RecoveryTipCommit,
                            diff: "", output: output).ConfigureAwait(false);
                        AssertEqual(ArchitectParseVerdict.Valid, parsed.Verdict, "The parse tool accepts the plan");
                        AssertEqual(parsed.Missions.Count, outcome.VoyageMissions.Count(m => m.Persona == "Worker"), "Both read the same number of blocks");
                    }
                }

                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    ArchitectParseResult refused = parser.Parse(endOnly);
                    PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, new DirCreatingGitStub(),
                        startFromRef: null, recordedStartCommit: null, dependsOnPredecessor: false, headCommit: RecoveryTipCommit,
                        diff: "", output: endOnly).ConfigureAwait(false);
                    AssertEqual(ArchitectParseVerdict.StructuralFailure, refused.Verdict, "The parse tool refuses a plan with no opening marker");
                    AssertEqual(MissionStatusEnum.Failed, outcome.Architect.Status, "The handoff refuses it too");
                    AssertEqual(1, outcome.VoyageMissions.Count(m => m.Persona == "Worker"), "No worker is created from its numbered steps");
                    AssertEqual(0, outcome.FallbackEvents.Count, "An output that carries a marker is not read by the fallback");
                }
            });

            // The runtime fan-out reads legacy blocks that end at the next opening marker or the end of the output.
            // A block whose title is a control line, or the captain's closing outcome swallowed by an open trailing
            // block, is never a mission: it would dispatch a Worker with no task and clone its whole review chain.
            await RunTest("Architect runtime fan-out never dispatches a control-line block or the captain's closing outcome", async () =>
            {
                ArchitectOutputParser parser = new ArchitectOutputParser();
                string observed =
                    "The plan has one slice.\n" +
                    "[ARMADA:MISSION]\n" +
                    "title: Write the reader\n" +
                    "description: Read the catalogue file and report each row.\n" +
                    "[ARMADA:MISSION]\n" +
                    "[ARMADA:RESULT] COMPLETE\n";
                string terminatedControl =
                    "[ARMADA:MISSION]\n" +
                    "title: Write the reader\n" +
                    "description: Read the catalogue file and report each row.\n" +
                    "[ARMADA:MISSION-END]\n" +
                    "[ARMADA:MISSION]\n" +
                    "[ARMADA:VERDICT] PASS\n" +
                    "[ARMADA:MISSION-END]\n";
                string legacyTitleOnly =
                    "[ARMADA:MISSION] Add the reader\n" +
                    "[ARMADA:MISSION] Add the writer\n\n" +
                    "[ARMADA:RESULT] COMPLETE\n";

                AssertEqual(ArchitectParseVerdict.StructuralFailure, parser.Parse(observed).Verdict, "The operator parse tool refuses the observed output");

                foreach (string output in new[] { observed, terminatedControl })
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                    {
                        PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, new DirCreatingGitStub(),
                            startFromRef: null, recordedStartCommit: null, dependsOnPredecessor: false, headCommit: RecoveryTipCommit,
                            diff: "", output: output).ConfigureAwait(false);
                        List<Mission> stages = outcome.VoyageMissions.Where(m => m.Id != outcome.Architect.Id).ToList();
                        AssertEqual(1, stages.Count, "Only the intended slice exists; no extra pipeline stage is created");
                        AssertContains("Write the reader", stages[0].Title, "The intended slice keeps its title");
                        AssertFalse(outcome.VoyageMissions.Any(m => m.Title.Contains("[ARMADA:", StringComparison.Ordinal)), "No mission is titled by a control line");
                        AssertFalse((stages[0].Description ?? String.Empty).Contains("[ARMADA:RESULT]", StringComparison.Ordinal), "The closing outcome is not part of the brief");
                    }
                }

                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, new DirCreatingGitStub(),
                        startFromRef: null, recordedStartCommit: null, dependsOnPredecessor: false, headCommit: RecoveryTipCommit,
                        diff: "", output: legacyTitleOnly).ConfigureAwait(false);
                    List<Mission> workers = outcome.VoyageMissions.Where(m => m.Persona == "Worker").ToList();
                    AssertEqual(2, workers.Count, "Legacy title-only blocks remain real missions");
                    AssertTrue(workers.Any(m => m.Title.Contains("Add the reader", StringComparison.Ordinal)), "The first title-only block is kept");
                    Mission writer = workers.Single(m => m.Title.Contains("Add the writer", StringComparison.Ordinal));
                    AssertFalse((writer.Description ?? String.Empty).Contains("[ARMADA:RESULT]", StringComparison.Ordinal),
                        "The open trailing block ends before the captain's closing outcome");
                }
            });

            // Slices after the first, and the stages cloned for them, carry the playbook snapshots of the mission they
            // are cloned from; a mission reads only its own snapshots.
            await RunTest("Architect fan-out copies the template's playbook snapshots onto every later slice and cloned stage", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    List<MissionPlaybookSnapshot> snapshot = new List<MissionPlaybookSnapshot>
                    {
                        new MissionPlaybookSnapshot { FileName = "STYLE.md", Content = "Use explicit types.", DeliveryMode = PlaybookDeliveryModeEnum.InlineFullContent }
                    };
                    string plan =
                        "[ARMADA:MISSION]\ntitle: Alpha\ndescription: Do alpha.\n[ARMADA:MISSION-END]\n" +
                        "[ARMADA:MISSION]\ntitle: Bravo\ndescription: Do bravo.\n[ARMADA:MISSION-END]\n" +
                        "[ARMADA:MISSION]\ntitle: Charlie\ndescription: Do charlie.\n[ARMADA:MISSION-END]\n";
                    PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, new DirCreatingGitStub(),
                        startFromRef: null, recordedStartCommit: null, dependsOnPredecessor: false, headCommit: RecoveryTipCommit,
                        diff: "", output: plan, seedTemplate: async (Mission worker) =>
                        {
                            Mission judge = new Mission("[Judge] Placeholder", "Review it");
                            judge.VesselId = worker.VesselId;
                            judge.VoyageId = worker.VoyageId;
                            judge.Persona = "Judge";
                            judge.Status = MissionStatusEnum.Pending;
                            judge.DependsOnMissionId = worker.Id;
                            judge = await testDb.Driver.Missions.CreateAsync(judge).ConfigureAwait(false);
                            await testDb.Driver.Playbooks.SetMissionSnapshotsAsync(worker.Id, snapshot).ConfigureAwait(false);
                            await testDb.Driver.Playbooks.SetMissionSnapshotsAsync(judge.Id, snapshot).ConfigureAwait(false);
                        }).ConfigureAwait(false);

                    List<Mission> workers = outcome.VoyageMissions.Where(m => m.Persona == "Worker").ToList();
                    List<Mission> judges = outcome.VoyageMissions.Where(m => m.Persona == "Judge").ToList();
                    AssertEqual(3, workers.Count, "Three Worker slices");
                    AssertEqual(3, judges.Count, "One Judge per slice");
                    foreach (Mission stage in workers.Concat(judges))
                    {
                        List<MissionPlaybookSnapshot> stored = await testDb.Driver.Playbooks.GetMissionSnapshotsAsync(stage.Id).ConfigureAwait(false);
                        AssertEqual(1, stored.Count, stage.Title + " keeps the voyage's playbook");
                        AssertEqual("Use explicit types.", stored[0].Content, stage.Title + " keeps the playbook content");
                    }
                }
            });

            // A change that fits one slice is one versioned plan mission with no integration slice; it fans out to
            // one chain with no integration barrier.
            await RunTest("A one-slice versioned Architect plan fans out to one chain with no integration barrier", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    string plan = "```armada-plan\n{\"contractVersion\":3,\"requirements\":[\"REQ-1\"],\"decisions\":[\"Keep defaults\"],\"missions\":[" +
                        PlanMissionJson("Only change", "Implement the only change", "implementation", "null", "AC-1", "A") + "]}\n```";
                    PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, new DirCreatingGitStub(),
                        startFromRef: null, recordedStartCommit: null, dependsOnPredecessor: false, headCommit: RecoveryTipCommit,
                        diff: "", output: plan).ConfigureAwait(false);
                    AssertTrue(outcome.Architect.Status != MissionStatusEnum.Failed, "The one-slice plan is accepted: " + outcome.Architect.FailureReason);
                    List<Mission> workers = outcome.VoyageMissions.Where(m => m.Persona == "Worker").ToList();
                    AssertEqual(1, workers.Count, "One slice is one Worker chain");
                    AssertContains("Only change", workers[0].Title, "The slice keeps its title");
                    AssertNull(workers[0].IntegrationBarrier, "A one-slice plan carries no integration barrier");
                }
            });

            await RunTest("Every plan block carries the Architect brief's read contract, from a versioned plan and from mission blocks alike", async () =>
            {
                const string contract = "Read contract: read the vessel instructions file whole before any edit";
                string described = "Break this down\n" + contract + "\n" +
                    "  Read contract: an indented example line\n" +
                    "```\nRead contract: a fenced example line\n```\n";
                string versioned = "```armada-plan\n{\"contractVersion\":3,\"requirements\":[\"REQ-1\"],\"decisions\":[\"Keep defaults\"],\"missions\":[" +
                    PlanMissionJson("Branch A", "Implement A", "implementation", "null", "AC-1", "A") + "," +
                    PlanMissionJson("Branch B", "Implement B independently", "implementation", "null", "AC-2", "B") + "," +
                    PlanMissionJson("Integrate", "Join branches", "integration", "1", "AC-3", "integration") + "]}\n```";
                string blocks =
                    "[ARMADA:MISSION]\nid: M1\ntitle: Branch A\npreferredModel: mid\ndescription: Implement A\n[ARMADA:MISSION-END]\n" +
                    "[ARMADA:MISSION]\nid: M2\ntitle: Branch B\npreferredModel: mid\ndescription: Implement B\n[ARMADA:MISSION-END]\n";

                foreach (string plan in new[] { versioned, blocks })
                {
                    Dictionary<string, string> plain = await ReadPlanBlockBriefsAsync(plan, "Break this down").ConfigureAwait(false);
                    Dictionary<string, string> carried = await ReadPlanBlockBriefsAsync(plan, described).ConfigureAwait(false);
                    string path = plan == versioned ? "versioned plan" : "mission blocks";
                    AssertEqual(2, plain.Count, "Both plan blocks of the " + path + " become Workers");
                    foreach (KeyValuePair<string, string> brief in plain)
                    {
                        AssertEqual(0, MissionPromptBuilder.ExtractReadContractLines(brief.Value).Count,
                            "With no read contract in the Architect brief, the " + path + " block " + brief.Key + " carries none");
                        AssertEqual(contract, String.Join("|", MissionPromptBuilder.ExtractReadContractLines(carried[brief.Key])),
                            "The " + path + " block " + brief.Key + " carries the column-zero read contract line");
                        AssertEqual(brief.Value, carried[brief.Key].Replace(contract + "\n\n", String.Empty),
                            "The " + path + " block " + brief.Key + " is otherwise unchanged");
                        AssertFalse(carried[brief.Key].Contains("example line"),
                            "An indented or fenced read-contract line in the Architect brief is not carried");
                    }

                    Mission worker = new Mission("vsl_test");
                    worker.Title = "Branch A";
                    worker.Persona = "Worker";
                    worker.Description = carried["Branch A"];
                    Vessel vessel = new Vessel { Id = "vsl_test", Name = "test", DefaultBranch = "main" };
                    Captain captain = new Captain { Name = "captain-1", Runtime = AgentRuntimeEnum.Codex };
                    string worktree = Path.Combine(Path.GetTempPath(), "armada-launch-wt-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(worktree);
                    try
                    {
                        Dock dock = new Dock("vsl_test");
                        dock.WorktreePath = worktree;
                        dock.BranchName = "armada/branch";
                        string prompt = await MissionPromptBuilder.BuildLaunchPromptAsync(worker, vessel, captain, dock, null).ConfigureAwait(false);
                        AssertContains(contract, prompt, "The " + path + " Worker's launch prompt states the read contract");
                    }
                    finally
                    {
                        try { Directory.Delete(worktree, true); }
                        catch { }
                    }
                }
            });

            await RunTest("A plan written as a numbered list is read by the fallback and the fallback is reported", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    string list = "Plan:\n1. Add the reader - read the catalogue file\n2. Add the writer - write the summary file\n";
                    PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, new DirCreatingGitStub(),
                        startFromRef: null, recordedStartCommit: null, dependsOnPredecessor: false, headCommit: RecoveryTipCommit,
                        diff: "", output: list).ConfigureAwait(false);
                    int workers = outcome.VoyageMissions.Count(m => m.Persona == "Worker");
                    AssertTrue(workers >= 1, "The list plan still produces workers");
                    AssertEqual(1, outcome.FallbackEvents.Count, "The fallback names itself");
                    AssertContains("no_mission_markers", outcome.FallbackEvents[0].Message ?? String.Empty);
                }
            });

            await RunTest("An Architect plan that names none of a declared gate input is flagged, and the plan still fans out", async () =>
            {
                List<string> gateInputs = new List<string> { "docs/data-dictionary.md", "schema/**/*.sql" };
                string missingPlan =
                    "[ARMADA:MISSION]\ntitle: Add the export column\n\nEdit src/Export/Writer.cs and its tests.\n[ARMADA:MISSION-END]\n";
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, new DirCreatingGitStub(),
                        startFromRef: null, recordedStartCommit: null, dependsOnPredecessor: false, headCommit: RecoveryTipCommit,
                        diff: "", output: missingPlan, gateInputPaths: gateInputs).ConfigureAwait(false);
                    AssertEqual(1, outcome.VoyageMissions.Count(m => m.Persona == "Worker"), "The flag does not stop the fan-out");
                    AssertEqual(1, outcome.GateInputEvents.Count, "A plan that names no gate input records one event");
                    AssertContains("docs/data-dictionary.md", outcome.GateInputEvents[0].Message ?? String.Empty, "The event names the unplanned path");
                    AssertContains("schema/**/*.sql", outcome.GateInputEvents[0].Message ?? String.Empty, "The event names the unplanned glob");
                }

                string coveredPlan =
                    "[ARMADA:MISSION]\ntitle: Add the export column\n\nEdit src/Export/Writer.cs, schema/export/columns.sql and docs/data-dictionary.md.\n[ARMADA:MISSION-END]\n";
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, new DirCreatingGitStub(),
                        startFromRef: null, recordedStartCommit: null, dependsOnPredecessor: false, headCommit: RecoveryTipCommit,
                        diff: "", output: coveredPlan, gateInputPaths: gateInputs).ConfigureAwait(false);
                    AssertContains("schema/export/columns.sql", outcome.VoyageMissions.Single(m => m.Persona == "Worker").Description ?? String.Empty,
                        "The worker brief carries the plan text the check reads");
                    AssertEqual(0, outcome.GateInputEvents.Count, "A plan that names every gate input records no event");
                }

                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, new DirCreatingGitStub(),
                        startFromRef: null, recordedStartCommit: null, dependsOnPredecessor: false, headCommit: RecoveryTipCommit,
                        diff: "", output: missingPlan).ConfigureAwait(false);
                    AssertEqual(0, outcome.GateInputEvents.Count, "A vessel whose profile declares no gate inputs records no event");
                }
            });

            // A PASS whose acceptance-criteria section is a table is a format miss. The same Judge mission runs
            // once more in place with the accepted line form in its brief, instead of failing and starting a
            // rescue; a second format miss fails as before.
            await RunTest("Judge PASS with a format-only acceptance miss re-runs once in place, then fails", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    Mission first = await CompleteJudgeAsync(testDb, FormatBrief, TableShapedPass).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.Pending, first.Status, "A format-only miss re-runs the Judge in place");
                    AssertNull(first.FailureReason, "The re-run is not recorded as a failure");
                    AssertEqual(0, first.RecoveryAttempts, "The re-run does not use the rescue budget");
                    string brief = first.Description ?? String.Empty;
                    AssertContains("## Judge Format Correction", brief, "The brief carries the correction");
                    AssertContains("does not list every acceptance criterion", brief, "The correction names the check's reason");
                    AssertContains("-- MET.", brief, "The correction states the accepted line form");
                    AssertContains("    | The parser rejects a truncated frame |", brief, "The previous review is carried, indented");
                    AssertEqual(2, JudgeAcceptanceWalk.ExtractCriteria(brief).Count, "The correction adds no criteria to the brief");

                    Mission second = await CompleteJudgeAsync(testDb, brief, TableShapedPass, first).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.Failed, second.Status, "A second format miss fails");
                    AssertContains("does not list every acceptance criterion", second.FailureReason ?? String.Empty);
                }
            });

            // The format re-run is visible in the event stream: one event names the refused captain and the
            // check's reason, and the reassignment that follows names judge_acceptance_format as its cause.
            await RunTest("Judge PASS format re-run records its reason and the following reassignment names its cause", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    Mission first = await CompleteJudgeAsync(testDb, FormatBrief, TableShapedPass, seedChain: async (TestDatabase db, Voyage voyage) =>
                    {
                        Mission judge = new Mission("[Judge] Review worker output", FormatBrief);
                        judge.TenantId = global::Armada.Core.Constants.DefaultTenantId;
                        judge.UserId = global::Armada.Core.Constants.DefaultUserId;
                        judge.VoyageId = voyage.Id;
                        judge.Persona = "Judge";
                        return await db.Driver.Missions.CreateAsync(judge).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.Pending, first.Status, "A format-only miss re-runs the Judge in place");
                    AssertEqual(0, first.RecoveryAttempts, "The re-run does not use the rescue budget");
                    Captain refused = (await testDb.Driver.Captains.EnumerateAsync().ConfigureAwait(false)).Single(item => item.Name.StartsWith("judge-format-captain-", StringComparison.Ordinal));

                    List<ArmadaEvent> rerun = (await testDb.Driver.Events.EnumerateByMissionAsync(first.Id, 100).ConfigureAwait(false))
                        .Where(item => item.EventType == MissionService.JudgeReRunRequestedEventType).ToList();
                    AssertEqual(1, rerun.Count, "One event records the format re-run");
                    AssertEqual(refused.Id, rerun[0].CaptainId ?? "(null)", "The event names the captain whose PASS was refused");
                    AssertContains("does not list every acceptance criterion", rerun[0].Message, "The event states the refusal reason");
                    AssertContains("does not use the recovery budget", rerun[0].Message, "The event states the budget is not used");
                    AssertContains("\"ReasonCode\":\"judge_acceptance_format\"", rerun[0].Payload ?? String.Empty, "The payload names the re-run cause");
                    AssertContains("\"UsesRecoveryBudget\":false", rerun[0].Payload ?? String.Empty, "The payload records no budget use");
                    AssertContains(refused.Id, rerun[0].Payload ?? String.Empty, "The payload names the refused captain");

                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    DirCreatingGitStub git = new DirCreatingGitStub();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    captainService.OnLaunchAgent = (_, _, _) => Task.FromResult(12345);
                    MissionService assigner = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    await MissionAttemptProvenanceRecorder.StartAsync(testDb.Driver, first, refused, 8813, null).ConfigureAwait(false);
                    refused = (await testDb.Driver.Captains.ReadAsync(refused.Id).ConfigureAwait(false))!;
                    refused.State = CaptainStateEnum.Stalled;
                    await testDb.Driver.Captains.UpdateAsync(refused).ConfigureAwait(false);
                    Captain replacement = await testDb.Driver.Captains.CreateAsync(new Captain("judge-format-replacement")
                    {
                        State = CaptainStateEnum.Idle,
                        TenantId = global::Armada.Core.Constants.DefaultTenantId,
                        UserId = global::Armada.Core.Constants.DefaultUserId
                    }).ConfigureAwait(false);
                    Vessel vessel = (await testDb.Driver.Vessels.ReadAsync(first.VesselId!).ConfigureAwait(false))!;
                    vessel.TenantId = global::Armada.Core.Constants.DefaultTenantId;
                    vessel.UserId = global::Armada.Core.Constants.DefaultUserId;
                    vessel = await testDb.Driver.Vessels.UpdateAsync(vessel).ConfigureAwait(false);

                    AssertTrue(await assigner.TryAssignAsync(first, vessel).ConfigureAwait(false), "The re-run Judge is assignable to another captain");
                    List<ArmadaEvent> reassigned = (await testDb.Driver.Events.EnumerateByMissionAsync(first.Id, 100).ConfigureAwait(false))
                        .Where(item => item.EventType == "mission.reassigned").ToList();
                    AssertEqual(1, reassigned.Count, "The move to another captain is recorded once");
                    AssertContains("(cause: judge_acceptance_format)", reassigned[0].Message, "The reassignment message names its cause");
                    AssertContains("\"Cause\":\"judge_acceptance_format\"", reassigned[0].Payload ?? String.Empty, "The reassignment payload names its cause");
                    AssertContains("\"CauseKnown\":true", reassigned[0].Payload ?? String.Empty, "The cause is known");
                }
            });

            // Finding-format re-runs for NEEDS_REVISION and FAIL record the actual refused verdict rather than
            // mislabeling them as Judge PASS, and the following reassignment names judge_finding_format as its cause.
            await RunTest("Judge NEEDS_REVISION and FAIL finding-format re-runs record the refused verdict, never Judge PASS, and name judge_finding_format on reassignment", async () =>
            {
                foreach (string verdictName in new[] { "NEEDS_REVISION", "FAIL" })
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        string output = "## Completeness\nMissing work.\n[ARMADA:VERDICT] " + verdictName + "\n";
                        Mission first = await CompleteJudgeAsync(testDb, FormatBrief, output, seedChain: async (TestDatabase db, Voyage voyage) =>
                        {
                            Mission judge = new Mission("[Judge] Review worker output", FormatBrief);
                            judge.TenantId = global::Armada.Core.Constants.DefaultTenantId;
                            judge.UserId = global::Armada.Core.Constants.DefaultUserId;
                            judge.VoyageId = voyage.Id;
                            judge.Persona = "Judge";
                            return await db.Driver.Missions.CreateAsync(judge).ConfigureAwait(false);
                        }).ConfigureAwait(false);
                        AssertEqual(MissionStatusEnum.Pending, first.Status, verdictName + " finding-format miss re-runs the Judge in place");
                        AssertEqual(0, first.RecoveryAttempts, verdictName + " finding-format re-run does not use the rescue budget");
                        AssertTrue(JudgeFindingTriage.HasCorrection(first.Description), verdictName + " finding-format correction is recorded on the mission");
                        Captain refused = (await testDb.Driver.Captains.EnumerateAsync().ConfigureAwait(false)).Single(item => item.Name.StartsWith("judge-format-captain-", StringComparison.Ordinal));

                        List<ArmadaEvent> rerun = (await testDb.Driver.Events.EnumerateByMissionAsync(first.Id, 100).ConfigureAwait(false))
                            .Where(item => item.EventType == MissionService.JudgeReRunRequestedEventType).ToList();
                        AssertEqual(1, rerun.Count, "One event records the finding-format re-run for " + verdictName);
                        AssertEqual(refused.Id, rerun[0].CaptainId ?? "(null)", "The event names the captain whose " + verdictName + " verdict was refused");
                        AssertContains("Judge " + verdictName + " on mission " + first.Id, rerun[0].Message, "The event names the actual refused verdict for " + verdictName);
                        AssertContains("judge_finding_format", rerun[0].Message, "The event names judge_finding_format for " + verdictName);
                        AssertContains("does not use the recovery budget", rerun[0].Message, "The event states the budget is not used for " + verdictName);
                        AssertFalse(rerun[0].Message.Contains("Judge PASS", StringComparison.Ordinal), "Non-PASS finding-format event must never claim Judge PASS for " + verdictName);
                        AssertContains("\"ReasonCode\":\"judge_finding_format\"", rerun[0].Payload ?? String.Empty, "The payload names judge_finding_format");
                        AssertContains("\"RefusedVerdict\":\"Judge " + verdictName + "\"", rerun[0].Payload ?? String.Empty, "The payload names RefusedVerdict for " + verdictName);
                        AssertContains("\"UsesRecoveryBudget\":false", rerun[0].Payload ?? String.Empty, "The payload records no budget use for " + verdictName);
                        AssertContains(refused.Id, rerun[0].Payload ?? String.Empty, "The payload names the refused captain for " + verdictName);

                        LoggingModule logging = CreateLogging();
                        ArmadaSettings settings = CreateSettings();
                        DirCreatingGitStub git = new DirCreatingGitStub();
                        IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                        ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                        captainService.OnLaunchAgent = (_, _, _) => Task.FromResult(12345);
                        MissionService assigner = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                        await MissionAttemptProvenanceRecorder.StartAsync(testDb.Driver, first, refused, 8814, null).ConfigureAwait(false);
                        refused = (await testDb.Driver.Captains.ReadAsync(refused.Id).ConfigureAwait(false))!;
                        refused.State = CaptainStateEnum.Stalled;
                        await testDb.Driver.Captains.UpdateAsync(refused).ConfigureAwait(false);
                        Captain replacement = await testDb.Driver.Captains.CreateAsync(new Captain("judge-finding-replacement")
                        {
                            State = CaptainStateEnum.Idle,
                            TenantId = global::Armada.Core.Constants.DefaultTenantId,
                            UserId = global::Armada.Core.Constants.DefaultUserId
                        }).ConfigureAwait(false);
                        Vessel vessel = (await testDb.Driver.Vessels.ReadAsync(first.VesselId!).ConfigureAwait(false))!;
                        vessel.TenantId = global::Armada.Core.Constants.DefaultTenantId;
                        vessel.UserId = global::Armada.Core.Constants.DefaultUserId;
                        vessel = await testDb.Driver.Vessels.UpdateAsync(vessel).ConfigureAwait(false);

                        AssertTrue(await assigner.TryAssignAsync(first, vessel).ConfigureAwait(false), "The re-run Judge is assignable to another captain");
                        List<ArmadaEvent> reassigned = (await testDb.Driver.Events.EnumerateByMissionAsync(first.Id, 100).ConfigureAwait(false))
                            .Where(item => item.EventType == "mission.reassigned").ToList();
                        AssertEqual(1, reassigned.Count, "The move to another captain is recorded once");
                        AssertContains("(cause: judge_finding_format)", reassigned[0].Message, "The reassignment message names judge_finding_format");
                        AssertContains("\"Cause\":\"judge_finding_format\"", reassigned[0].Payload ?? String.Empty, "The reassignment payload names judge_finding_format");
                        AssertContains("\"CauseKnown\":true", reassigned[0].Payload ?? String.Empty, "The cause is known");
                    }
                }
            });

            await RunTest("Judge PASS that names a NOT MET criterion fails without a format re-run", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    string output = FormatReviewBody +
                        "## Acceptance Criteria\n" +
                        "- The parser rejects a truncated frame \u2014 MET. src/Parser/FrameParser.cs:88\n" +
                        "- CHANGELOG names the behaviour \u2014 NOT MET.\n\n" +
                        "## Verdict\n[ARMADA:VERDICT] PASS\n";
                    Mission judge = await CompleteJudgeAsync(testDb, FormatBrief, output).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.Failed, judge.Status, "A NOT MET criterion is a real rejection");
                    AssertFalse((judge.Description ?? String.Empty).Contains("## Judge Format Correction", StringComparison.Ordinal), "No format re-run");
                }
            });

            // The Judge's output is redacted when it is stored, so a criterion holding a secret-shaped value is
            // compared in its redacted form on both sides.
            await RunTest("Judge PASS that copies a criterion holding a secret-shaped value passes the criteria walk", async () =>
            {
                // Built at run time so no committed line has a credential shape.
                string fixtureValue = "fixture" + "Value42";
                string secretCriterion = "A loader throwing InvalidOperationException(\"tok" + "en=" + fixtureValue
                    + " at /data/x\") stores reason unavailable, not \"tok" + "en=" + fixtureValue + " at /data/x\"";
                string brief = FormatBrief.Replace("- CHANGELOG names the behaviour\n", "- CHANGELOG names the behaviour\n- " + secretCriterion + "\n");
                string walk =
                    "## Acceptance Criteria\n" +
                    "- The parser rejects a truncated frame -- MET. src/Parser/FrameParser.cs:88\n" +
                    "- CHANGELOG names the behaviour -- MET. CHANGELOG.md:12\n";
                string verdict = "\n## Verdict\n[ARMADA:VERDICT] PASS\n";

                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    string output = FormatReviewBody + walk + "- " + secretCriterion + " -- MET. src/Loader.cs:40\n" + verdict;
                    Mission judge = await CompleteJudgeAsync(testDb, brief, output).ConfigureAwait(false);
                    AssertFalse((judge.AgentOutput ?? String.Empty).Contains(fixtureValue, StringComparison.Ordinal), "The stored output is redacted");
                    AssertNull(judge.FailureReason, "The redacted criterion still matches its brief text");
                    AssertFalse((judge.Description ?? String.Empty).Contains("## Judge Format Correction", StringComparison.Ordinal), "No format re-run");
                    AssertEqual(MissionStatusEnum.Complete, judge.Status, "The PASS is accepted");
                }

                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    Mission judge = await CompleteJudgeAsync(testDb, brief, FormatReviewBody + walk + verdict).ConfigureAwait(false);
                    AssertNotEqual(MissionStatusEnum.Complete, judge.Status, "A PASS that omits the criterion is not accepted");
                    AssertContains("does not list every acceptance criterion", judge.Description ?? String.Empty, "The omission is named");
                }
            });

            // An Architect plan block carries its own acceptance criteria. A Judge that reviews a block which a
            // later block follows is measured against that block's criteria; the Judge of the final block owns
            // every criterion of the linked objective.
            await RunTest("Intermediate slice Judge PASS is measured against the slice's own criteria", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    Mission judge = await CompleteSliceJudgeAsync(testDb, 1, SlicePass(SliceOneCriteria)).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.WorkProduced, judge.Status, "A PASS that walks every criterion of its own slice is accepted");
                    AssertNull(judge.FailureReason, "The slice PASS is not refused on criteria a later slice delivers");
                }

                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    Mission judge = await CompleteSliceJudgeAsync(testDb, 1, SlicePass(SliceOneCriteria.Take(2).ToArray())).ConfigureAwait(false);
                    AssertNotEqual(MissionStatusEnum.WorkProduced, judge.Status, "A slice PASS that omits one of its own criteria is not accepted");
                    AssertContains("does not list every acceptance criterion", judge.Description ?? judge.FailureReason ?? String.Empty);
                }

                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    string notMet = FormatReviewBody + "## Acceptance Criteria\n"
                        + "- " + SliceOneCriteria[0] + " -- NOT MET.\n"
                        + "- " + SliceOneCriteria[1] + " -- MET. src/Api/Two.cs:2\n"
                        + "- " + SliceOneCriteria[2] + " -- MET. src/Api/Three.cs:3\n\n## Verdict\n[ARMADA:VERDICT] PASS\n";
                    Mission judge = await CompleteSliceJudgeAsync(testDb, 1, notMet).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.Failed, judge.Status, "A local criterion marked NOT MET is a real rejection");
                    AssertContains("NOT MET", judge.FailureReason ?? String.Empty);
                }

                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    string[] all = SliceOneCriteria.Concat(ParentOnlyCriteria).ToArray();
                    Mission judge = await CompleteSliceJudgeAsync(testDb, 1, SlicePass(all)).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.WorkProduced, judge.Status, "A slice PASS that also walks extra criteria is not penalised");
                }
            });

            await RunTest("Final slice Judge PASS still walks every criterion of the linked objective", async () =>
            {
                string[] parent = SliceOneCriteria.Concat(ParentOnlyCriteria).ToArray();

                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    Mission judge = await CompleteSliceJudgeAsync(testDb, 2, SlicePass(ParentOnlyCriteria)).ConfigureAwait(false);
                    AssertNotEqual(MissionStatusEnum.Complete, judge.Status, "The final slice's own criteria do not stand in for the objective's");
                    AssertContains("does not list every acceptance criterion", judge.Description ?? judge.FailureReason ?? String.Empty);
                }

                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    Mission judge = await CompleteSliceJudgeAsync(testDb, 2, SlicePass(parent)).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.Complete, judge.Status, "The final slice Judge that walks every objective criterion is accepted");
                }

                // The final scope reads the objective's live criteria: an operator narrowing them is honoured.
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    Mission narrowedJudge = await CompleteSliceJudgeAsync(testDb, 2, SlicePass(ParentOnlyCriteria),
                        parentCriteria: ParentOnlyCriteria).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.Complete, narrowedJudge.Status, "Criteria narrowed on the linked objective are honoured at the final scope");
                }
            });

            await RunTest("Slice Judge without a determinable slice scope stays on the linked objective's criteria", async () =>
            {
                string[] parent = SliceOneCriteria.Concat(ParentOnlyCriteria).ToArray();

                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    Mission judge = await CompleteSliceJudgeAsync(testDb, 1, SlicePass(SliceOneCriteria), sliceOneForm: "none").ConfigureAwait(false);
                    AssertNotEqual(MissionStatusEnum.WorkProduced, judge.Status, "A slice that declares no criteria is not measured by an empty set");
                }

                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    Mission judge = await CompleteSliceJudgeAsync(testDb, 1, SlicePass(SliceOneCriteria), unmarkedSliceRoots: true).ConfigureAwait(false);
                    AssertNotEqual(MissionStatusEnum.WorkProduced, judge.Status, "A chain with no Architect slice marker is not treated as a slice");
                }

                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    Mission judge = await CompleteSliceJudgeAsync(testDb, 1, SlicePass(parent), sliceOneForm: "none").ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.WorkProduced, judge.Status, "The fallback still accepts a PASS that walks every objective criterion");
                }
            });

            await RunTest("Slice criteria are read from the slice root in every form the Architect plan defines", async () =>
            {
                foreach (string form in new[] { "heading" })
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                    {
                        Mission judge = await CompleteSliceJudgeAsync(testDb, 1, SlicePass(SliceOneCriteria), sliceOneForm: form).ConfigureAwait(false);
                        AssertEqual(MissionStatusEnum.WorkProduced, judge.Status, "A root with a " + form + " criteria list is read");
                    }
                }

                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    Mission judge = await CompleteSliceJudgeAsync(testDb, 1, SlicePass(SliceOneContractCriteria),
                        sliceOneForm: "contract", sliceOneCriteria: SliceOneContractCriteria).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.WorkProduced, judge.Status, "A versioned evidence contract root is read by its item lines");
                }

                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    string[] continuation = SliceOneContractCriteria.Concat(new[] { "Expected: it holds" }).ToArray();
                    Mission judge = await CompleteSliceJudgeAsync(testDb, 1, SlicePass(continuation),
                        sliceOneForm: "contract", sliceOneCriteria: SliceOneContractCriteria).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.WorkProduced, judge.Status, "Continuation lines are not criteria");
                }

                string labelBlock = "**Acceptance:**\n- First\n  - nested note\n- Second\n\n**Conventions:**\n- Not a criterion\n";
                List<string> items = JudgeAcceptanceWalk.ExtractSliceBlockCriteria(labelBlock);
                AssertEqual(2, items.Count, "The label list ends at the next bold label and ignores nested bullets");
                AssertEqual("Second", items[1]);
                AssertEqual(0, JudgeAcceptanceWalk.ExtractSliceBlockCriteria("Acceptance is described in prose.\n- A bullet\n").Count,
                    "No other form is a criteria list");
            });

            await RunTest("Intermediate slice Judge brief lists the slice criteria and not the objective's", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    DirCreatingGitStub git = new DirCreatingGitStub();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    MissionService service = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("slice-brief-voyage")).ConfigureAwait(false);
                    Vessel vessel = new Vessel("slice-brief-vessel", "https://github.com/test/repo.git");
                    string tempDir = Path.Combine(Path.GetTempPath(), "armada_slice_brief_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(tempDir);
                    try
                    {
                        Mission intermediate = await SeedSliceChainAsync(testDb, voyage, 1, "label", false, null, null).ConfigureAwait(false);
                        await service.GenerateClaudeMdAsync(tempDir, intermediate, vessel).ConfigureAwait(false);
                        string brief = await File.ReadAllTextAsync(Path.Combine(tempDir, "CLAUDE.md")).ConfigureAwait(false);
                        AssertContains("**Slice acceptance criteria (this Judge's walk):**", brief);
                        foreach (string criterion in SliceOneCriteria) AssertContains("- " + criterion, brief);
                        AssertContains("owned by the Judge of the final slice", brief);
                        AssertFalse(brief.Contains(ParentOnlyCriteria[2], StringComparison.Ordinal), "The objective's later criteria are not in the slice walk");
                        AssertEqual(0, JudgeAcceptanceWalk.ExtractCriteria(brief).Count, "The slice list creates no second criteria heading");

                        Mission final = await testDb.Driver.Missions.ReadAsync(
                            (await testDb.Driver.Missions.EnumerateByVoyageAsync(voyage.Id).ConfigureAwait(false))
                                .Single(m => m.Title == "Slice two [Judge]").Id).ConfigureAwait(false) ?? throw new InvalidOperationException();
                        string finalDir = Path.Combine(tempDir, "final");
                        Directory.CreateDirectory(finalDir);
                        await service.GenerateClaudeMdAsync(finalDir, final, vessel).ConfigureAwait(false);
                        string finalBrief = await File.ReadAllTextAsync(Path.Combine(finalDir, "CLAUDE.md")).ConfigureAwait(false);
                        AssertContains("**Acceptance Criteria:**", finalBrief);
                        AssertContains(ParentOnlyCriteria[2], finalBrief);
                        AssertFalse(finalBrief.Contains("Slice acceptance criteria", StringComparison.Ordinal), "The final slice walks the objective");
                    }
                    finally
                    {
                        try { Directory.Delete(tempDir, true); } catch { }
                    }
                }
            });

            await RunTest("Format correction on an intermediate slice names the criteria it is measured against", () =>
            {
                string withSlice = MissionService.AppendAcceptanceFormatCorrection("brief", "reason", "prior", SliceOneCriteria);
                foreach (string criterion in SliceOneCriteria) AssertContains("- " + criterion, withSlice);
                AssertFalse(MissionService.AppendAcceptanceFormatCorrection("brief", "reason", "prior").Contains("measured against exactly", StringComparison.Ordinal));
                return Task.CompletedTask;
            });

            await RunTest("Slice scope resolves by the plan's barrier as well as by serial dependency", () =>
            {
                Mission architect = new Mission("Plan", "Plan the work") { Persona = "Architect" };
                architect.Id = "msn_example_plan";
                Mission first = SliceWorker("msn_example_a", architect.Id, "Slice A");
                first.Description += "\n\n**Acceptance:**\n- Alpha works\n";
                Mission firstJudge = SliceStage("msn_example_a_judge", first.Id, "Judge", TruncatedJudgeDescription);
                Mission second = SliceWorker("msn_example_b", architect.Id, "Slice B");
                second.Description += "\n\n**Acceptance:**\n- Beta works\n";
                Mission secondJudge = SliceStage("msn_example_b_judge", second.Id, "Judge", TruncatedJudgeDescription);
                Mission integration = SliceWorker("msn_example_i", architect.Id, "Integrate");
                integration.Description += "\n\n**Acceptance:**\n- Alpha and Beta integrate\n";
                Mission integrationJudge = SliceStage("msn_example_i_judge", integration.Id, "Judge", TruncatedJudgeDescription);
                List<Mission> rows = new List<Mission> { architect, first, firstJudge, second, secondJudge, integration, integrationJudge };

                AssertNull(MissionService.ResolveIntermediateSliceCriteria(firstJudge, rows),
                    "Parallel slices with no integration mission and no serial order own the whole objective");

                integration.IntegrationBarrier = new MissionIntegrationBarrier { ArchitectMissionId = architect.Id, IntegrationMissionId = integration.Id };
                IReadOnlyList<string>? alpha = MissionService.ResolveIntermediateSliceCriteria(firstJudge, rows);
                AssertNotNull(alpha, "A branch of a plan with an integration mission is an intermediate slice");
                AssertEqual("Alpha works", alpha![0]);
                AssertNull(MissionService.ResolveIntermediateSliceCriteria(integrationJudge, rows), "The integration mission owns the whole objective");

                integration.IntegrationBarrier = null;
                integration.IntegrationBarrierInvalid = true;
                AssertNull(MissionService.ResolveIntermediateSliceCriteria(firstJudge, rows), "An unreadable barrier record never relaxes the walk");

                AssertNull(MissionService.ResolveIntermediateSliceCriteria(
                    new Mission("[Judge] Review", "x\n## Acceptance Criteria\n- Local\n") { Persona = "Worker" }, rows), "Only a Judge is rescoped");
                return Task.CompletedTask;
            });

            await RunTest("Judge parser accepts structured ARMADA verdict signal", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    DirCreatingGitStub git = new DirCreatingGitStub();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    MissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    int landingCalls = 0;
                    missionService.OnMissionComplete = (m, d) =>
                    {
                        landingCalls++;
                        m.Status = MissionStatusEnum.Complete;
                        m.CompletedUtc = DateTime.UtcNow;
                        m.LastUpdateUtc = DateTime.UtcNow;
                        return testDb.Driver.Missions.UpdateAsync(m);
                    };

                    Vessel vessel = new Vessel("judge-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
                    vessel.WorkingDirectory = Path.Combine(Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
                    vessel.DefaultBranch = "main";
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain judgeCaptain = new Captain("judge-captain");
                    judgeCaptain.State = CaptainStateEnum.Working;
                    judgeCaptain = await testDb.Driver.Captains.CreateAsync(judgeCaptain).ConfigureAwait(false);

                    Voyage voyage = new Voyage("judge-voyage");
                    voyage = await testDb.Driver.Voyages.CreateAsync(voyage).ConfigureAwait(false);

                    Mission judge = new Mission("[Judge] Review worker output", "Review changes");
                    judge.VesselId = vessel.Id;
                    judge.VoyageId = voyage.Id;
                    judge.Persona = "Judge";
                    judge.Status = MissionStatusEnum.InProgress;
                    judge.CaptainId = judgeCaptain.Id;
                    judge.BranchName = "armada/judge/review";
                    judge = await testDb.Driver.Missions.CreateAsync(judge).ConfigureAwait(false);

                    Dock judgeDock = new Dock(vessel.Id);
                    judgeDock.CaptainId = judgeCaptain.Id;
                    judgeDock.WorktreePath = Path.Combine(settings.DocksDirectory, vessel.Name, judge.Id);
                    judgeDock.BranchName = judge.BranchName;
                    judgeDock.Active = true;
                    judgeDock = await testDb.Driver.Docks.CreateAsync(judgeDock).ConfigureAwait(false);

                    judge.DockId = judgeDock.Id;
                    await testDb.Driver.Missions.UpdateAsync(judge).ConfigureAwait(false);

                    judgeCaptain.CurrentMissionId = judge.Id;
                    judgeCaptain.CurrentDockId = judgeDock.Id;
                    await testDb.Driver.Captains.UpdateAsync(judgeCaptain).ConfigureAwait(false);

                    missionService.OnGetMissionOutput = _ =>
                        "## Completeness\n" +
                        "The mission requirements are fully implemented with no missing scope items.\n\n" +
                        "## Correctness\n" +
                        "The reviewed changes are logically consistent and I do not see defects in the touched paths.\n\n" +
                        "## Tests\n" +
                        "Automated coverage exists for the new behavior and the affected scenarios are exercised.\n\n" +
                        "## Failure Modes\n" +
                        "I reviewed error and edge behavior for this scope and found no unaddressed safety issues.\n\n" +
                        "## Verdict\n" +
                        "[ARMADA:VERDICT] PASS\n" +
                        "Everything is complete and correctly scoped.";
                    await AddGreenVoyageCheckAsync(testDb, voyage.Id).ConfigureAwait(false);

                    await missionService.HandleCompletionAsync(judgeCaptain, judge.Id).ConfigureAwait(false);

                    Mission? reloadedJudge = await testDb.Driver.Missions.ReadAsync(judge.Id).ConfigureAwait(false);
                    AssertNotNull(reloadedJudge, "Judge mission should remain readable");
                    AssertEqual(MissionStatusEnum.Complete, reloadedJudge!.Status, "Structured verdict signal should permit landing");
                    AssertEqual(1, landingCalls, "Structured PASS verdict should invoke landing");
                }
            });

            await RunTest("Judge parser accepts markdown verdict heading emitted by Claude", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    DirCreatingGitStub git = new DirCreatingGitStub();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    MissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    int landingCalls = 0;
                    missionService.OnMissionComplete = (m, d) =>
                    {
                        landingCalls++;
                        m.Status = MissionStatusEnum.Complete;
                        m.CompletedUtc = DateTime.UtcNow;
                        m.LastUpdateUtc = DateTime.UtcNow;
                        return testDb.Driver.Missions.UpdateAsync(m);
                    };

                    Vessel vessel = new Vessel("judge-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
                    vessel.WorkingDirectory = Path.Combine(Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
                    vessel.DefaultBranch = "main";
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain judgeCaptain = new Captain("judge-captain");
                    judgeCaptain.State = CaptainStateEnum.Working;
                    judgeCaptain = await testDb.Driver.Captains.CreateAsync(judgeCaptain).ConfigureAwait(false);

                    Voyage voyage = new Voyage("judge-voyage");
                    voyage = await testDb.Driver.Voyages.CreateAsync(voyage).ConfigureAwait(false);

                    Mission judge = new Mission("[Judge] Review worker output", "Review changes");
                    judge.VesselId = vessel.Id;
                    judge.VoyageId = voyage.Id;
                    judge.Persona = "Judge";
                    judge.Status = MissionStatusEnum.InProgress;
                    judge.CaptainId = judgeCaptain.Id;
                    judge.BranchName = "armada/judge/review";
                    judge = await testDb.Driver.Missions.CreateAsync(judge).ConfigureAwait(false);

                    Dock judgeDock = new Dock(vessel.Id);
                    judgeDock.CaptainId = judgeCaptain.Id;
                    judgeDock.WorktreePath = Path.Combine(settings.DocksDirectory, vessel.Name, judge.Id);
                    judgeDock.BranchName = judge.BranchName;
                    judgeDock.Active = true;
                    judgeDock = await testDb.Driver.Docks.CreateAsync(judgeDock).ConfigureAwait(false);

                    judge.DockId = judgeDock.Id;
                    await testDb.Driver.Missions.UpdateAsync(judge).ConfigureAwait(false);

                    judgeCaptain.CurrentMissionId = judge.Id;
                    judgeCaptain.CurrentDockId = judgeDock.Id;
                    await testDb.Driver.Captains.UpdateAsync(judgeCaptain).ConfigureAwait(false);

                    missionService.OnGetMissionOutput = _ =>
                        "## Completeness\n" +
                        "Everything required by the mission is present and stays within the assigned scope.\n\n" +
                        "## Correctness\n" +
                        "The implementation follows the intended behavior and I did not find logic errors in the reviewed diff.\n\n" +
                        "## Tests\n" +
                        "The updated tests cover the changed behavior and are sufficient for this mission.\n\n" +
                        "## Failure Modes\n" +
                        "I explicitly reviewed edge and failure paths relevant to this change and found no remaining blockers.\n\n" +
                        "### Verdict: **PASS**\n" +
                        "The mission is complete and correct.";
                    await AddGreenVoyageCheckAsync(testDb, voyage.Id).ConfigureAwait(false);

                    await missionService.HandleCompletionAsync(judgeCaptain, judge.Id).ConfigureAwait(false);

                    Mission? reloadedJudge = await testDb.Driver.Missions.ReadAsync(judge.Id).ConfigureAwait(false);
                    AssertNotNull(reloadedJudge, "Judge mission should remain readable");
                    AssertEqual(MissionStatusEnum.Complete, reloadedJudge!.Status, "Markdown verdict heading should permit landing");
                    AssertEqual(1, landingCalls, "PASS verdict emitted as a markdown heading should invoke landing");
                }
            });

            await RunTest("Judge parser accepts inline sentence verdict emitted by Claude", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    DirCreatingGitStub git = new DirCreatingGitStub();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    MissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    int landingCalls = 0;
                    missionService.OnMissionComplete = (m, d) =>
                    {
                        landingCalls++;
                        m.Status = MissionStatusEnum.Complete;
                        m.CompletedUtc = DateTime.UtcNow;
                        m.LastUpdateUtc = DateTime.UtcNow;
                        return testDb.Driver.Missions.UpdateAsync(m);
                    };

                    Vessel vessel = new Vessel("judge-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
                    vessel.WorkingDirectory = Path.Combine(Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
                    vessel.DefaultBranch = "main";
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain judgeCaptain = new Captain("judge-captain");
                    judgeCaptain.State = CaptainStateEnum.Working;
                    judgeCaptain = await testDb.Driver.Captains.CreateAsync(judgeCaptain).ConfigureAwait(false);

                    Voyage voyage = new Voyage("judge-voyage");
                    voyage = await testDb.Driver.Voyages.CreateAsync(voyage).ConfigureAwait(false);

                    Mission judge = new Mission("[Judge] Review worker output", "Review changes");
                    judge.VesselId = vessel.Id;
                    judge.VoyageId = voyage.Id;
                    judge.Persona = "Judge";
                    judge.Status = MissionStatusEnum.InProgress;
                    judge.CaptainId = judgeCaptain.Id;
                    judge.BranchName = "armada/judge/review";
                    judge = await testDb.Driver.Missions.CreateAsync(judge).ConfigureAwait(false);

                    Dock judgeDock = new Dock(vessel.Id);
                    judgeDock.CaptainId = judgeCaptain.Id;
                    judgeDock.WorktreePath = Path.Combine(settings.DocksDirectory, vessel.Name, judge.Id);
                    judgeDock.BranchName = judge.BranchName;
                    judgeDock.Active = true;
                    judgeDock = await testDb.Driver.Docks.CreateAsync(judgeDock).ConfigureAwait(false);

                    judge.DockId = judgeDock.Id;
                    await testDb.Driver.Missions.UpdateAsync(judge).ConfigureAwait(false);

                    judgeCaptain.CurrentMissionId = judge.Id;
                    judgeCaptain.CurrentDockId = judgeDock.Id;
                    await testDb.Driver.Captains.UpdateAsync(judgeCaptain).ConfigureAwait(false);

                    missionService.OnGetMissionOutput = _ =>
                        "## Completeness\n" +
                        "Everything required by the mission is present and stays within the assigned scope.\n\n" +
                        "## Correctness\n" +
                        "The implementation follows the intended behavior and I did not find logic errors in the reviewed diff.\n\n" +
                        "## Tests\n" +
                        "The updated tests cover the changed behavior and are sufficient for this mission.\n\n" +
                        "## Failure Modes\n" +
                        "I explicitly reviewed edge and failure paths relevant to this change and found no remaining blockers.\n\n" +
                        "Judge review complete. Verdict: **PASS**. All 8 release surfaces are checked, negative paths are covered, and the REST_API.md drift fix stays within scope.";
                    await AddGreenVoyageCheckAsync(testDb, voyage.Id).ConfigureAwait(false);

                    await missionService.HandleCompletionAsync(judgeCaptain, judge.Id).ConfigureAwait(false);

                    Mission? reloadedJudge = await testDb.Driver.Missions.ReadAsync(judge.Id).ConfigureAwait(false);
                    AssertNotNull(reloadedJudge, "Judge mission should remain readable");
                    AssertEqual(MissionStatusEnum.Complete, reloadedJudge!.Status, "Inline sentence verdict should permit landing");
                    AssertEqual(1, landingCalls, "Sentence-style PASS verdict should invoke landing");
                }
            });

            await RunTest("Judge PASS rejected by the real-signal gate keeps the specific failure reason", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    DirCreatingGitStub git = new DirCreatingGitStub();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    MissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    int landingCalls = 0;
                    missionService.OnMissionComplete = (m, d) =>
                    {
                        landingCalls++;
                        return Task.CompletedTask;
                    };

                    Vessel vessel = new Vessel("judge-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
                    vessel.WorkingDirectory = Path.Combine(Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
                    vessel.DefaultBranch = "main";
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain judgeCaptain = new Captain("judge-captain");
                    judgeCaptain.State = CaptainStateEnum.Working;
                    judgeCaptain = await testDb.Driver.Captains.CreateAsync(judgeCaptain).ConfigureAwait(false);

                    Voyage voyage = new Voyage("judge-voyage");
                    voyage = await testDb.Driver.Voyages.CreateAsync(voyage).ConfigureAwait(false);

                    Mission judge = new Mission("[Judge] Review worker output", "Review changes");
                    judge.VesselId = vessel.Id;
                    judge.VoyageId = voyage.Id;
                    judge.Persona = "Judge";
                    judge.Status = MissionStatusEnum.InProgress;
                    judge.CaptainId = judgeCaptain.Id;
                    judge.BranchName = "armada/judge/review";
                    judge = await testDb.Driver.Missions.CreateAsync(judge).ConfigureAwait(false);

                    Dock judgeDock = new Dock(vessel.Id);
                    judgeDock.CaptainId = judgeCaptain.Id;
                    judgeDock.WorktreePath = Path.Combine(settings.DocksDirectory, vessel.Name, judge.Id);
                    judgeDock.BranchName = judge.BranchName;
                    judgeDock.Active = true;
                    judgeDock = await testDb.Driver.Docks.CreateAsync(judgeDock).ConfigureAwait(false);

                    judge.DockId = judgeDock.Id;
                    await testDb.Driver.Missions.UpdateAsync(judge).ConfigureAwait(false);

                    judgeCaptain.CurrentMissionId = judge.Id;
                    judgeCaptain.CurrentDockId = judgeDock.Id;
                    await testDb.Driver.Captains.UpdateAsync(judgeCaptain).ConfigureAwait(false);

                    // A genuine PASS review with all four required sections. No independent
                    // Checks exist, so the real-signal gate must reject it -- and the stored
                    // failure reason must say WHY (no checks), not the generic judge-verdict
                    // line that previously overwrote it (regression for the recovery-judge
                    // misreport where a PASS read as "Judge verdict: FAIL").
                    missionService.OnGetMissionOutput = _ =>
                        "## Completeness\n" +
                        "Every spec item is present and correct on the reviewed branch.\n\n" +
                        "## Correctness\n" +
                        "Verified by execution: the build is clean and the gate passes.\n\n" +
                        "## Tests\n" +
                        "Negative paths are covered and the full suite is green.\n\n" +
                        "## Failure Modes\n" +
                        "No genuine defect found; the blast radius is contained.\n\n" +
                        "[ARMADA:VERDICT] PASS";

                    await missionService.HandleCompletionAsync(judgeCaptain, judge.Id).ConfigureAwait(false);

                    Mission? reloadedJudge = await testDb.Driver.Missions.ReadAsync(judge.Id).ConfigureAwait(false);
                    AssertNotNull(reloadedJudge, "Judge mission should remain readable");
                    AssertEqual(MissionStatusEnum.Failed, reloadedJudge!.Status, "Judge PASS without Checks must be rejected by the real-signal gate");
                    AssertContains("no green independent Checks", reloadedJudge.FailureReason ?? String.Empty,
                        "The failure reason must name the missing independent Checks, not a judge rejection");
                    AssertFalse((reloadedJudge.FailureReason ?? String.Empty).Contains("Judge verdict: FAIL", StringComparison.Ordinal),
                        "A PASS rejected by the check gate must not be misreported as a judge FAIL verdict");
                    AssertContains("## Completeness", reloadedJudge.ReviewComment ?? String.Empty,
                        "The review comment must preserve the judge's written review");
                    AssertEqual(0, landingCalls, "Judge PASS rejected by the gate must not invoke landing");
                }
            });

            await RunTest("Judge parser accepts review sections wrapped in markdown emphasis", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    DirCreatingGitStub git = new DirCreatingGitStub();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    MissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    int landingCalls = 0;
                    missionService.OnMissionComplete = (m, d) =>
                    {
                        landingCalls++;
                        m.Status = MissionStatusEnum.Complete;
                        m.CompletedUtc = DateTime.UtcNow;
                        m.LastUpdateUtc = DateTime.UtcNow;
                        return testDb.Driver.Missions.UpdateAsync(m);
                    };

                    Vessel vessel = new Vessel("judge-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
                    vessel.WorkingDirectory = Path.Combine(Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
                    vessel.DefaultBranch = "main";
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain judgeCaptain = new Captain("judge-captain");
                    judgeCaptain.State = CaptainStateEnum.Working;
                    judgeCaptain = await testDb.Driver.Captains.CreateAsync(judgeCaptain).ConfigureAwait(false);

                    Voyage voyage = new Voyage("judge-voyage");
                    voyage = await testDb.Driver.Voyages.CreateAsync(voyage).ConfigureAwait(false);

                    Mission judge = new Mission("[Judge] Review worker output", "Review changes");
                    judge.VesselId = vessel.Id;
                    judge.VoyageId = voyage.Id;
                    judge.Persona = "Judge";
                    judge.Status = MissionStatusEnum.InProgress;
                    judge.CaptainId = judgeCaptain.Id;
                    judge.BranchName = "armada/judge/review";
                    judge = await testDb.Driver.Missions.CreateAsync(judge).ConfigureAwait(false);

                    Dock judgeDock = new Dock(vessel.Id);
                    judgeDock.CaptainId = judgeCaptain.Id;
                    judgeDock.WorktreePath = Path.Combine(settings.DocksDirectory, vessel.Name, judge.Id);
                    judgeDock.BranchName = judge.BranchName;
                    judgeDock.Active = true;
                    judgeDock = await testDb.Driver.Docks.CreateAsync(judgeDock).ConfigureAwait(false);

                    judge.DockId = judgeDock.Id;
                    await testDb.Driver.Missions.UpdateAsync(judge).ConfigureAwait(false);

                    judgeCaptain.CurrentMissionId = judge.Id;
                    judgeCaptain.CurrentDockId = judgeDock.Id;
                    await testDb.Driver.Captains.UpdateAsync(judgeCaptain).ConfigureAwait(false);

                    await AddGreenVoyageCheckAsync(testDb, voyage.Id).ConfigureAwait(false);

                    // Emphasis can wrap the heading markers as well as sit inside them. A judge that
                    // writes `**## Completeness**` has produced every required section; rejecting the
                    // review for its formatting fails work that is sound on substance.
                    missionService.OnGetMissionOutput = _ =>
                        "**## Completeness**\n" +
                        "The mission requirements are fully implemented with no missing scope items.\n\n" +
                        "**## Correctness**\n" +
                        "The reviewed changes are logically consistent and I do not see defects in the touched paths.\n\n" +
                        "__Tests__\n" +
                        "Automated coverage exists for the new behavior and the affected scenarios are exercised.\n\n" +
                        "  *## Failure Modes:*\n" +
                        "I reviewed error and edge behavior for this scope and found no unaddressed safety issues.\n\n" +
                        "## Verdict\n" +
                        "[ARMADA:VERDICT] PASS\n" +
                        "Everything is complete and correctly scoped.";

                    await missionService.HandleCompletionAsync(judgeCaptain, judge.Id).ConfigureAwait(false);

                    Mission? reloadedJudge = await testDb.Driver.Missions.ReadAsync(judge.Id).ConfigureAwait(false);
                    AssertNotNull(reloadedJudge, "Judge mission should remain readable");
                    AssertEqual(MissionStatusEnum.Complete, reloadedJudge!.Status, "Emphasis-wrapped review sections should permit landing");
                    AssertEqual(1, landingCalls, "PASS review with emphasis-wrapped sections should invoke landing");
                }
            });

            await RunTest("Completion backfills missing branch from dock before handoff", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    LoggingModule logging = CreateLogging();
                    ArmadaSettings settings = CreateSettings();
                    DirCreatingGitStub git = new DirCreatingGitStub();
                    IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
                    MissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
                    captainService.OnLaunchAgent = (Captain c, Mission m, Dock d) => Task.FromResult(2000 + git.WorktreeCalls.Count);

                    Vessel vessel = new Vessel("branch-backfill-vessel", "https://github.com/test/repo.git");
                    vessel.LocalPath = Path.Combine(Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
                    vessel.WorkingDirectory = Path.Combine(Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
                    vessel.DefaultBranch = "main";
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Captain workerCaptain = new Captain("branch-backfill-worker");
                    workerCaptain.State = CaptainStateEnum.Working;
                    workerCaptain = await testDb.Driver.Captains.CreateAsync(workerCaptain).ConfigureAwait(false);

                    Captain reviewerCaptain = new Captain("branch-backfill-reviewer");
                    reviewerCaptain.State = CaptainStateEnum.Idle;
                    reviewerCaptain = await testDb.Driver.Captains.CreateAsync(reviewerCaptain).ConfigureAwait(false);

                    Voyage voyage = new Voyage("branch-backfill-voyage");
                    voyage = await testDb.Driver.Voyages.CreateAsync(voyage).ConfigureAwait(false);

                    Mission worker = new Mission("Implement branch-sensitive change", "Change code");
                    worker.VesselId = vessel.Id;
                    worker.VoyageId = voyage.Id;
                    worker.Persona = "Worker";
                    worker.Status = MissionStatusEnum.InProgress;
                    worker.CaptainId = workerCaptain.Id;
                    worker = await testDb.Driver.Missions.CreateAsync(worker).ConfigureAwait(false);

                    Dock workerDock = new Dock(vessel.Id);
                    workerDock.CaptainId = workerCaptain.Id;
                    workerDock.WorktreePath = Path.Combine(settings.DocksDirectory, vessel.Name, worker.Id);
                    workerDock.BranchName = "armada/backfill/shared";
                    workerDock.Active = true;
                    workerDock = await testDb.Driver.Docks.CreateAsync(workerDock).ConfigureAwait(false);

                    worker.DockId = workerDock.Id;
                    worker.LastUpdateUtc = DateTime.UtcNow;
                    await testDb.Driver.Missions.UpdateAsync(worker).ConfigureAwait(false);

                    workerCaptain.CurrentMissionId = worker.Id;
                    workerCaptain.CurrentDockId = workerDock.Id;
                    await testDb.Driver.Captains.UpdateAsync(workerCaptain).ConfigureAwait(false);

                    Mission testEngineer = new Mission("[Test Engineer] Review branch handoff", "Write tests");
                    testEngineer.VesselId = vessel.Id;
                    testEngineer.VoyageId = voyage.Id;
                    testEngineer.Persona = "Test Engineer";
                    testEngineer.Status = MissionStatusEnum.Pending;
                    testEngineer.DependsOnMissionId = worker.Id;
                    testEngineer = await testDb.Driver.Missions.CreateAsync(testEngineer).ConfigureAwait(false);

                    missionService.OnGetMissionOutput = _ =>
                        "[ARMADA:RESULT] COMPLETE\nImplemented the branch-sensitive change with the required configuration guard and added coverage for the default and override branches. The change is committed and the suite passes locally.";

                    await missionService.HandleCompletionAsync(workerCaptain, worker.Id).ConfigureAwait(false);

                    Mission? completedWorker = await testDb.Driver.Missions.ReadAsync(worker.Id).ConfigureAwait(false);
                    Mission? handedOffTest = await testDb.Driver.Missions.ReadAsync(testEngineer.Id).ConfigureAwait(false);
                    AssertNotNull(completedWorker, "Completed worker mission should remain readable");
                    AssertNotNull(handedOffTest, "Dependent test mission should remain readable");
                    AssertEqual(workerDock.BranchName, completedWorker!.BranchName, "Completion should backfill the mission branch from the dock");
                    AssertEqual(workerDock.BranchName, handedOffTest!.BranchName, "Downstream handoff should inherit the backfilled branch");
                    AssertTrue((handedOffTest.Description ?? String.Empty).Contains("Branch: " + workerDock.BranchName), "Handoff context should show the recovered branch");
                    AssertEqual(MissionStatusEnum.InProgress, handedOffTest.Status, "Dependent stage should dispatch once branch context is restored");
                }
            });
        }

        #region Private-Classes

        /// <summary>
        /// Git service stub that creates worktree directories on disk so that
        /// CLAUDE.md generation succeeds during TryAssignAsync integration tests.
        /// </summary>
        private const string RecoveryTipCommit = "1111111111111111111111111111111111111111";

        // Measured against the target branch, a recovery tip's own test changes show up in a planner's diff.
        private const string InheritedCodeDiff =
            "diff --git a/tests/Inherited/RecoveryTests.cs b/tests/Inherited/RecoveryTests.cs\n--- a/tests/Inherited/RecoveryTests.cs\n+++ b/tests/Inherited/RecoveryTests.cs\n@@ -1 +1,2 @@\n+class RecoveryTests { }\n";

        /// <summary>The planner, its first fan-out worker and the planner_committed_code events after one Architect handoff.</summary>
        private sealed class PlannerHandoffOutcome
        {
            public Mission Architect { get; set; } = null!;
            public Mission Worker { get; set; } = null!;
            public List<ArmadaEvent> PlannerEvents { get; set; } = new List<ArmadaEvent>();
            public List<Mission> VoyageMissions { get; set; } = new List<Mission>();
            public List<ArmadaEvent> FallbackEvents { get; set; } = new List<ArmadaEvent>();
            public List<ArmadaEvent> GateInputEvents { get; set; } = new List<ArmadaEvent>();
        }

        private async Task<Dictionary<string, string>> ReadPlanBlockBriefsAsync(string plan, string architectDescription)
        {
            using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
            {
                PlannerHandoffOutcome outcome = await RunArchitectHandoffAsync(testDb, new DirCreatingGitStub(),
                    startFromRef: null, recordedStartCommit: null, dependsOnPredecessor: false, headCommit: RecoveryTipCommit,
                    diff: "", output: plan, architectDescription: architectDescription).ConfigureAwait(false);
                Dictionary<string, string> briefs = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (Mission mission in outcome.VoyageMissions.Where(m => m.Persona == "Worker"))
                {
                    foreach (string title in new[] { "Branch A", "Branch B" })
                        if (mission.Title.StartsWith(title, StringComparison.Ordinal)) briefs[title] = mission.Description ?? String.Empty;
                }
                return briefs;
            }
        }

        private static string PlanMissionJson(string title, string description, string kind, string dependency, string criterionId, string label)
        {
            string barrier = kind == "integration" ? ",\"waitForOtherMissions\":true" : "";
            string command = kind == "integration" ? "dotnet test" : "dotnet test " + label;
            return "{\"title\":\"" + title + "\",\"description\":\"" + description + "\",\"kind\":\"" + kind
                + "\",\"dependsOn\":" + dependency + barrier + ",\"validationCommands\":[\"" + command
                + "\"],\"decisionIndexes\":[1],\"acceptanceCriteria\":[{\"id\":\"" + criterionId
                + "\",\"requirementIds\":[\"REQ-1\"],\"decisionIndexes\":[1],\"scenario\":\"Run " + label
                + "\",\"expected\":\"" + label + " passes\",\"verification\":\"" + label
                + " test\",\"negativeCases\":[\"" + label + " failure blocks integration\"]}]}";
        }

        private async Task<PlannerHandoffOutcome> RunArchitectHandoffAsync(
            TestDatabase testDb,
            DirCreatingGitStub git,
            string? startFromRef,
            string? recordedStartCommit,
            bool dependsOnPredecessor,
            string headCommit,
            string diff,
            string? output = null,
            List<string>? gateInputPaths = null,
            string architectDescription = "Break this down",
            Func<Mission, Task>? seedTemplate = null)
        {
            LoggingModule logging = CreateLogging();
            ArmadaSettings settings = CreateSettings();
            IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
            ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
            MissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, git: git, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
            captainService.OnLaunchAgent = (Captain c, Mission m, Dock d) => Task.FromResult(4000 + git.WorktreeCalls.Count);

            Vessel vessel = new Vessel("planner-start-vessel", "https://github.com/test/repo.git");
            vessel.LocalPath = Path.Combine(Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
            vessel.WorkingDirectory = Path.Combine(Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
            vessel.DefaultBranch = "main";
            vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

            if (gateInputPaths != null)
            {
                await testDb.Driver.WorkflowProfiles.CreateAsync(new WorkflowProfile
                {
                    Name = "planner-start-profile",
                    Scope = WorkflowProfileScopeEnum.Vessel,
                    VesselId = vessel.Id,
                    BuildCommand = "echo build",
                    GateInputPaths = gateInputPaths
                }).ConfigureAwait(false);
            }

            Captain architectCaptain = new Captain("planner-start-architect");
            architectCaptain.State = CaptainStateEnum.Working;
            architectCaptain = await testDb.Driver.Captains.CreateAsync(architectCaptain).ConfigureAwait(false);

            Voyage voyage = new Voyage("planner-start-voyage");
            voyage = await testDb.Driver.Voyages.CreateAsync(voyage).ConfigureAwait(false);

            string? predecessorId = null;
            if (dependsOnPredecessor)
            {
                Mission predecessor = new Mission("[Worker] Earlier work", "Produced code the plan builds on");
                predecessor.VesselId = vessel.Id;
                predecessor.VoyageId = voyage.Id;
                predecessor.Persona = "Worker";
                predecessor.Status = MissionStatusEnum.Complete;
                predecessor = await testDb.Driver.Missions.CreateAsync(predecessor).ConfigureAwait(false);
                predecessorId = predecessor.Id;
            }

            Mission architect = new Mission("[Architect] Plan", architectDescription);
            architect.VesselId = vessel.Id;
            architect.VoyageId = voyage.Id;
            architect.CaptainId = architectCaptain.Id;
            architect.Persona = "Architect";
            architect.Status = MissionStatusEnum.InProgress;
            architect.BranchName = "armada/planner-start/architect";
            architect.StartFromRef = startFromRef;
            architect.DependsOnMissionId = predecessorId;
            architect = await testDb.Driver.Missions.CreateAsync(architect).ConfigureAwait(false);

            Dock architectDock = new Dock(vessel.Id);
            architectDock.CaptainId = architectCaptain.Id;
            architectDock.WorktreePath = Path.Combine(settings.DocksDirectory, vessel.Name, architect.Id);
            architectDock.BranchName = architect.BranchName;
            architectDock.Active = true;
            architectDock = await testDb.Driver.Docks.CreateAsync(architectDock).ConfigureAwait(false);
            architect.DockId = architectDock.Id;
            architect.StartFromRef = startFromRef;
            architect.DependsOnMissionId = predecessorId;
            await testDb.Driver.Missions.UpdateAsync(architect).ConfigureAwait(false);

            if (recordedStartCommit != null)
            {
                string startDirectory = Path.Combine(settings.LogDirectory, "docks");
                Directory.CreateDirectory(startDirectory);
                File.WriteAllText(Path.Combine(startDirectory, architectDock.Id + ".start"), recordedStartCommit + "\n");
            }

            Mission worker = new Mission("[Worker] Placeholder", "Initial worker");
            worker.VesselId = vessel.Id;
            worker.VoyageId = voyage.Id;
            worker.Persona = "Worker";
            worker.Status = MissionStatusEnum.Pending;
            worker.DependsOnMissionId = architect.Id;
            worker = await testDb.Driver.Missions.CreateAsync(worker).ConfigureAwait(false);
            if (seedTemplate != null) await seedTemplate(worker).ConfigureAwait(false);

            // Production capture sets the diff against the target branch and the head commit on the mission it is handed.
            missionService.OnCaptureDiff = async (Mission m, Dock d) =>
            {
                m.DiffSnapshot = diff;
                m.CommitHash = headCommit;
                await testDb.Driver.Missions.UpdateAsync(m).ConfigureAwait(false);
            };
            missionService.OnGetMissionOutput = _ => output ??
                "[ARMADA:MISSION]\n" +
                "title: Implement the reader\n" +
                "goal: Read the catalogue\n" +
                "inputs: the catalogue file\n" +
                "deliverables: Reader.cs\n" +
                "dependencies: none\n" +
                "risks: none\n" +
                "done_when: tests pass\n" +
                "[/ARMADA:MISSION]";

            await missionService.HandleCompletionAsync(architectCaptain, architect.Id).ConfigureAwait(false);

            return new PlannerHandoffOutcome
            {
                Architect = (await testDb.Driver.Missions.ReadAsync(architect.Id).ConfigureAwait(false))!,
                Worker = (await testDb.Driver.Missions.ReadAsync(worker.Id).ConfigureAwait(false))!,
                PlannerEvents = await testDb.Driver.Events.EnumerateByTypeAsync("mission.planner_committed_code").ConfigureAwait(false),
                VoyageMissions = await testDb.Driver.Missions.EnumerateByVoyageAsync(architect.VoyageId!).ConfigureAwait(false),
                FallbackEvents = await testDb.Driver.Events.EnumerateByTypeAsync("mission.architect_plan_fallback").ConfigureAwait(false),
                GateInputEvents = await testDb.Driver.Events.EnumerateByTypeAsync(WorkflowGateInputs.PlanMissingEventType).ConfigureAwait(false)
            };
        }

        /// <summary>A git seam that answers the commit-to-commit changed-paths read.</summary>
        private sealed class BetweenCommitsGitStub : DirCreatingGitStub, IGitService
        {
            /// <summary>The read every call returns.</summary>
            public ChangedPathsRead ChangedPathsBetweenCommits { get; set; } = ChangedPathsRead.Unavailable("not configured");

            /// <summary>Each call as "from..to".</summary>
            public List<string> BetweenCommitsCalls { get; } = new List<string>();

            /// <inheritdoc />
            public Task<ChangedPathsRead> ReadChangedPathsBetweenCommitsAsync(string repoPath, string fromCommit, string toCommit, CancellationToken token = default)
            {
                BetweenCommitsCalls.Add(fromCommit + ".." + toCommit);
                return Task.FromResult(ChangedPathsBetweenCommits);
            }
        }

        private class DirCreatingGitStub : IGitService
        {
            /// <summary>Call tracking for clone operations.</summary>
            public List<string> CloneCalls { get; } = new List<string>();

            /// <summary>Call tracking for worktree operations.</summary>
            public List<string> WorktreeCalls { get; } = new List<string>();

            /// <summary>Branch names used for worktree creation.</summary>
            public List<string> WorktreeBranches { get; } = new List<string>();

            /// <summary>Branch names deleted from the bare repository.</summary>
            public List<string> DeletedLocalBranches { get; } = new List<string>();

            /// <summary>Branch names deleted from the remote repository.</summary>
            public List<string> DeletedRemoteBranches { get; } = new List<string>();

            /// <summary>Optional hook invoked during worktree creation.</summary>
            public Func<Task>? OnCreateWorktreeAsync { get; set; }

            /// <inheritdoc />
            public Task CloneBareAsync(string repoUrl, string localPath, CancellationToken token = default)
            {
                CloneCalls.Add(repoUrl + " -> " + localPath);
                return Task.CompletedTask;
            }

            /// <inheritdoc />
            public Task CreateWorktreeAsync(string repoPath, string worktreePath, string branchName, string baseBranch = "main", bool detached = false, CancellationToken token = default)
            {
                // Create the directory on disk so CLAUDE.md can be written
                Directory.CreateDirectory(worktreePath);
                WorktreeCalls.Add(worktreePath);
                WorktreeBranches.Add(branchName);
                return OnCreateWorktreeAsync?.Invoke() ?? Task.CompletedTask;
            }

            /// <inheritdoc />
            public Task RemoveWorktreeAsync(string worktreePath, CancellationToken token = default) => Task.CompletedTask;

            /// <inheritdoc />
            public Task FetchAsync(string repoPath, CancellationToken token = default) => Task.CompletedTask;

            /// <inheritdoc />
            public Task PushBranchAsync(string worktreePath, string remoteName = "origin", CancellationToken token = default) => Task.CompletedTask;

            /// <inheritdoc />
            public Task<string> CreatePullRequestAsync(string worktreePath, string title, string body, CancellationToken token = default)
                => Task.FromResult("https://github.com/test/repo/pull/1");

            /// <inheritdoc />
            public Task RepairWorktreeAsync(string worktreePath, CancellationToken token = default) => Task.CompletedTask;

            /// <inheritdoc />
            public Task<bool> IsRepositoryAsync(string path, CancellationToken token = default) => Task.FromResult(true);

            /// <inheritdoc />
            public Task DeleteLocalBranchAsync(string repoPath, string branchName, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
            {
                DeletedLocalBranches.Add(branchName);
                return Task.CompletedTask;
            }

            /// <inheritdoc />
            public Task DeleteRemoteBranchAsync(string repoPath, string branchName, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
            {
                DeletedRemoteBranches.Add(branchName);
                return Task.CompletedTask;
            }

            /// <inheritdoc />
            public Task PushRefSpecAsync(string repoPath, string srcRef, string destRef, CancellationToken token = default) => Task.CompletedTask;

            /// <inheritdoc />
            public Task<string> GetRepositoryHeadRefAsync(string repoPath, CancellationToken token = default) => Task.FromResult("refs/heads/main");

            /// <inheritdoc />
            public Task SetRepositoryHeadAsync(string repoPath, string branchName, CancellationToken token = default) => Task.CompletedTask;

            /// <inheritdoc />
            public Task PruneWorktreesAsync(string repoPath, CancellationToken token = default) => Task.CompletedTask;

            /// <inheritdoc />
            public Task EnableAutoMergeAsync(string worktreePath, string prUrl, CancellationToken token = default) => Task.CompletedTask;

            /// <inheritdoc />
            public Task MergeBranchLocalAsync(string targetWorkDir, string sourceRepoPath, string branchName, string? targetBranch = null, string? commitMessage = null, CancellationToken token = default) => Task.CompletedTask;

            /// <inheritdoc />
            public Task PullAsync(string workingDirectory, CancellationToken token = default) => Task.CompletedTask;

            /// <inheritdoc />
            public Task PullFastForwardOnlyAsync(string workingDirectory, CancellationToken token = default) => Task.CompletedTask;

            /// <inheritdoc />
            public Task<string?> GetCurrentBranchAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult<string?>("main");

            /// <inheritdoc />
            public Task<bool> IsWorkingDirectoryCleanAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult(true);
            public Task<bool> HasUncommittedTrackedChangesAsync(string workingDirectory, CancellationToken token = default) => Task.FromResult(false);

            /// <inheritdoc />
            public Task<string> DiffAsync(string worktreePath, string baseBranch = "main", CancellationToken token = default)
                => Task.FromResult("");

            /// <inheritdoc />
            public Task<bool> IsPrMergedAsync(string workingDirectory, string prUrl, CancellationToken token = default) => Task.FromResult(true);

            /// <inheritdoc />
            public Task<string?> GetHeadCommitHashAsync(string worktreePath, CancellationToken token = default) => Task.FromResult<string?>("abc123def456");

            /// <inheritdoc />
            /// <summary>
            /// Files the simulated captain changed since its dock was provisioned. A producing stage in
            /// these pipelines stands for a captain that committed, so one changed file is the default.
            /// </summary>
            public IReadOnlyList<string> ChangedFilesSinceResult { get; set; } = new string[] { "src/Simulated/Change.cs" };

            /// <inheritdoc />
            public Task<IReadOnlyList<string>> GetChangedFilesSinceAsync(string worktreePath, string startCommit, CancellationToken token = default)
                => Task.FromResult(ChangedFilesSinceResult);

            /// <inheritdoc />
            public Task<bool> BranchExistsAsync(string repoPath, string branchName, CancellationToken token = default)
                => Task.FromResult(branchName == "main" || WorktreeBranches.Contains(branchName));

            /// <inheritdoc />
            public Task<bool> EnsureLocalBranchAsync(string repoPath, string branchName, CancellationToken token = default)
                => BranchExistsAsync(repoPath, branchName, token);

            /// <inheritdoc />
            public Task<bool> IsWorktreeRegisteredAsync(string repoPath, string worktreePath, CancellationToken token = default) => Task.FromResult(false);

            /// <inheritdoc />
            public Task<IReadOnlyList<string>> GetConflictedFilesAsync(string worktreePath, CancellationToken token = default)
                => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            public Task<int> GetCommitCountBetweenAsync(string repoPath, string fromRef, string toRef, CancellationToken token = default) => Task.FromResult(0);

            /// <inheritdoc />
            public Task SetHeadSymbolicRefAsync(string repoPath, string targetRef, CancellationToken token = default) => Task.CompletedTask;
        }

        #endregion

        private static readonly string[] SliceOneCriteria =
        {
            "The export endpoint returns the stored rows",
            "The export endpoint rejects an unknown format",
            "The export endpoint requires authorization"
        };

        private static readonly string[] SliceTwoCriteria =
        {
            "The export button downloads the file",
            "The export dialog names the chosen format"
        };

        private static readonly string[] ParentOnlyCriteria =
        {
            "The export button downloads the file",
            "The export dialog names the chosen format",
            "The export page shows a failure message"
        };

        private static string SlicePass(string[] criteria)
        {
            System.Text.StringBuilder walk = new System.Text.StringBuilder(FormatReviewBody);
            walk.Append("## Acceptance Criteria\n");
            for (int i = 0; i < criteria.Length; i++)
                walk.Append("- ").Append(criteria[i]).Append(" -- MET. src/Export/File").Append(i + 1).Append(".cs:").Append(i + 1).Append('\n');
            walk.Append("\n## Verdict\n[ARMADA:VERDICT] PASS\n");
            return walk.ToString();
        }

        private static Mission SliceWorker(string id, string dependsOn, string title)
        {
            Mission worker = new Mission(title + " [Worker]", "<!-- ARMADA:ARCHITECT-HANDOFF -->\n" + title);
            worker.Id = id;
            worker.Persona = "Worker";
            worker.DependsOnMissionId = dependsOn;
            return worker;
        }

        private static Mission SliceStage(string id, string dependsOn, string persona, string description)
        {
            Mission stage = new Mission("Slice [" + persona + "]", description);
            stage.Id = id;
            stage.Persona = persona;
            stage.DependsOnMissionId = dependsOn;
            return stage;
        }

        private static readonly string[] SliceOneContractCriteria =
        {
            "AC1 [R1]: The export endpoint returns the stored rows",
            "AC2 [R2]: The export endpoint rejects an unknown format"
        };

        // The slice Judge's rendered description: budget truncation removed the slice block and its criteria.
        private const string TruncatedJudgeDescription =
            "Review the change.\n\n[mission brief truncated to fit the budget]\n";

        private static string SliceBlockBody(string title, string form, string[] criteria)
        {
            string body = title + "\n\n**Implementation:**\n- Build it.\n\n";
            if (form == "label")
                body += "**Acceptance:**\n" + String.Join("\n", criteria.Select(item => "- " + item)) + "\n\n**Conventions:**\n- Follow the repository style.\n";
            else if (form == "heading")
                body += "## Acceptance Criteria\n" + String.Join("\n", criteria.Select(item => "- " + item)) + "\n";
            else if (form == "contract")
                body += "## Acceptance evidence contract\n" + String.Join("\n", criteria.Select(item =>
                    "- " + item + "\n  Expected: it holds\n  Verify: run the check\n  Failure/boundary: bad input\n")) + "\n## Required validation commands\n- dotnet test\n";
            else
                body += "Acceptance is described in prose only.\n";
            return body;
        }

        /// <summary>
        /// Seeds a two-slice Architect plan that serves one linked objective and returns the Judge of slice one or
        /// two. Each slice root carries its block verbatim; the Judges carry a truncated rendered description with
        /// no criteria. Slice one declares the criteria it owns; the objective also lists criteria that only
        /// slice two delivers.
        /// </summary>
        private async Task<Mission> SeedSliceChainAsync(TestDatabase db, Voyage voyage, int slice, string sliceOneForm,
            bool unmarkedSliceRoots, string[]? parentCriteria, string[]? sliceOneCriteria)
        {
            string[] objectiveCriteria = parentCriteria ?? SliceOneCriteria.Concat(ParentOnlyCriteria).ToArray();
            Objective objective = new Objective { Title = "Export feature", AcceptanceCriteria = objectiveCriteria.ToList() };
            objective.VoyageIds = new List<string> { voyage.Id };
            await db.Driver.Objectives.CreateAsync(objective).ConfigureAwait(false);

            Mission architect = new Mission("Plan the export", "Plan the work") { Persona = "Architect", VoyageId = voyage.Id, Status = MissionStatusEnum.Complete };
            architect = await db.Driver.Missions.CreateAsync(architect).ConfigureAwait(false);

            string marker = unmarkedSliceRoots ? String.Empty : "<!-- ARMADA:ARCHITECT-HANDOFF -->\n";
            Mission workerOne = SliceWorker("msn_" + Guid.NewGuid().ToString("N"), architect.Id, "Slice one");
            workerOne.VoyageId = voyage.Id;
            workerOne.Description = marker + SliceBlockBody("Slice one: the API", sliceOneForm, sliceOneCriteria ?? SliceOneCriteria);
            workerOne.Status = MissionStatusEnum.Complete;
            workerOne = await db.Driver.Missions.CreateAsync(workerOne).ConfigureAwait(false);

            Mission judgeOne = new Mission("Slice one [Judge]", TruncatedJudgeDescription) { Persona = "Judge", VoyageId = voyage.Id, DependsOnMissionId = workerOne.Id };
            judgeOne = await db.Driver.Missions.CreateAsync(judgeOne).ConfigureAwait(false);

            Mission workerTwo = SliceWorker("msn_" + Guid.NewGuid().ToString("N"), judgeOne.Id, "Slice two");
            workerTwo.VoyageId = voyage.Id;
            workerTwo.Description = marker + SliceBlockBody("Slice two: the UI", "label", SliceTwoCriteria);
            workerTwo = await db.Driver.Missions.CreateAsync(workerTwo).ConfigureAwait(false);

            Mission judgeTwo = new Mission("Slice two [Judge]", TruncatedJudgeDescription) { Persona = "Judge", VoyageId = voyage.Id, DependsOnMissionId = workerTwo.Id };
            judgeTwo = await db.Driver.Missions.CreateAsync(judgeTwo).ConfigureAwait(false);

            return slice == 1 ? judgeOne : judgeTwo;
        }

        private Task<Mission> CompleteSliceJudgeAsync(TestDatabase testDb, int slice, string output,
            string sliceOneForm = "label", bool unmarkedSliceRoots = false, string[]? parentCriteria = null, string[]? sliceOneCriteria = null)
        {
            return CompleteJudgeAsync(testDb, String.Empty, output, null,
                (db, voyage) => SeedSliceChainAsync(db, voyage, slice, sliceOneForm, unmarkedSliceRoots, parentCriteria, sliceOneCriteria));
        }

        private const string FormatBrief =
            "Review the change.\n" +
            "## Acceptance Criteria\n" +
            "- The parser rejects a truncated frame\n" +
            "- CHANGELOG names the behaviour\n" +
            "## Scope\nThe parser only.\n";

        private const string FormatReviewBody =
            "## Completeness\nThe mission requirements are fully implemented with no missing scope items.\n\n" +
            "## Correctness\nThe reviewed changes are logically consistent and I do not see defects in the touched paths.\n\n" +
            "## Tests\nAutomated coverage exists for the new behavior and the affected scenarios are exercised.\n\n" +
            "## Failure Modes\nI reviewed error and edge behavior for this scope and found no unaddressed safety issues.\n\n";

        private const string TableShapedPass =
            FormatReviewBody +
            "## Acceptance Criteria\n" +
            "| Criterion | Result |\n| --- | --- |\n" +
            "| The parser rejects a truncated frame | MET src/Parser/FrameParser.cs:88 |\n" +
            "| CHANGELOG names the behaviour | MET CHANGELOG.md:12 |\n\n" +
            "## Verdict\n[ARMADA:VERDICT] PASS\n";

        /// <summary>
        /// Completes one in-progress Judge mission with the given output and returns it as stored.
        /// </summary>
        private async Task<Mission> CompleteJudgeAsync(TestDatabase testDb, string description, string output, Mission? existing = null,
            Func<TestDatabase, Voyage, Task<Mission>>? seedChain = null)
        {
            LoggingModule logging = CreateLogging();
            ArmadaSettings settings = CreateSettings();
            DirCreatingGitStub git = new DirCreatingGitStub();
            IDockService dockService = new DockService(logging, testDb.Driver, settings, git);
            ICaptainService captainService = new CaptainService(logging, testDb.Driver, settings, git, dockService);
            MissionService missionService = new MissionService(logging, testDb.Driver, settings, dockService, captainService, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
            missionService.OnMissionComplete = (m, d) =>
            {
                m.Status = MissionStatusEnum.Complete;
                m.CompletedUtc = DateTime.UtcNow;
                m.LastUpdateUtc = DateTime.UtcNow;
                return testDb.Driver.Missions.UpdateAsync(m);
            };

            Vessel vessel = new Vessel("judge-format-vessel-" + Guid.NewGuid().ToString("N"), "https://github.com/test/repo.git");
            vessel.LocalPath = Path.Combine(Path.GetTempPath(), "armada_test_bare_" + Guid.NewGuid().ToString("N"));
            vessel.WorkingDirectory = Path.Combine(Path.GetTempPath(), "armada_test_work_" + Guid.NewGuid().ToString("N"));
            vessel.DefaultBranch = "main";
            vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

            Captain judgeCaptain = new Captain("judge-format-captain-" + Guid.NewGuid().ToString("N"));
            judgeCaptain.State = CaptainStateEnum.Working;
            judgeCaptain = await testDb.Driver.Captains.CreateAsync(judgeCaptain).ConfigureAwait(false);

            Mission judge;
            if (existing == null)
            {
                Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("judge-format-voyage")).ConfigureAwait(false);
                if (seedChain != null)
                {
                    judge = await seedChain(testDb, voyage).ConfigureAwait(false);
                    judge.VesselId = vessel.Id;
                    judge.BranchName = "armada/judge/format";
                }
                else
                {
                    judge = new Mission("[Judge] Review worker output", description);
                    judge.VesselId = vessel.Id;
                    judge.VoyageId = voyage.Id;
                    judge.Persona = "Judge";
                    judge.BranchName = "armada/judge/format";
                    judge = await testDb.Driver.Missions.CreateAsync(judge).ConfigureAwait(false);
                }
                await AddGreenVoyageCheckAsync(testDb, voyage.Id).ConfigureAwait(false);
            }
            else
            {
                judge = existing;
                judge.VesselId = vessel.Id;
            }

            judge.Status = MissionStatusEnum.InProgress;
            judge.CaptainId = judgeCaptain.Id;
            Dock judgeDock = new Dock(vessel.Id);
            judgeDock.CaptainId = judgeCaptain.Id;
            judgeDock.WorktreePath = Path.Combine(settings.DocksDirectory, vessel.Name, judge.Id);
            judgeDock.BranchName = judge.BranchName;
            judgeDock.Active = true;
            judgeDock = await testDb.Driver.Docks.CreateAsync(judgeDock).ConfigureAwait(false);
            judge.DockId = judgeDock.Id;
            await testDb.Driver.Missions.UpdateAsync(judge).ConfigureAwait(false);

            judgeCaptain.CurrentMissionId = judge.Id;
            judgeCaptain.CurrentDockId = judgeDock.Id;
            await testDb.Driver.Captains.UpdateAsync(judgeCaptain).ConfigureAwait(false);

            missionService.OnGetMissionOutput = _ => output;
            await missionService.HandleCompletionAsync(judgeCaptain, judge.Id).ConfigureAwait(false);
            return (await testDb.Driver.Missions.ReadAsync(judge.Id).ConfigureAwait(false))!;
        }

        private static async Task AddGreenVoyageCheckAsync(TestDatabase testDb, string voyageId, string? branchName = null)
        {
            CheckRun run = new CheckRun
            {
                VoyageId = voyageId,
                BranchName = branchName,
                Label = "Build",
                Type = CheckRunTypeEnum.Build,
                Source = CheckRunSourceEnum.Armada,
                Status = CheckRunStatusEnum.Passed,
                Command = "dotnet build",
                WorkingDirectory = "C:/temp",
                ExitCode = 0,
                Output = "Build succeeded.",
                Summary = "check"
            };
            await testDb.Driver.CheckRuns.CreateAsync(run).ConfigureAwait(false);
        }
    }
}
