namespace Armada.Test.Unit.Suites.Routes
{
    using System.Net;
    using System.Text;
    using System.Text.Json;
    using System.Security.Cryptography;
    using SyslogLogging;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Test.Unit.Suites.Services;
    using Armada.Test.Unit.TestHelpers;
    using TestResourcePressure = global::Test.Shared.Infrastructure.TestResourcePressure;

    public partial class MissionRestartParityTests
    {
        private async Task RunDefinitionOfDoneOperatorRerunTestsAsync()
        {
            // Wire-only input and existing types let this exact test run against pre-feature production.
            await RunTest("OperatorOriginalBaseGate_RunsRealCommandsTwiceWithoutRestartOrAcceptance", async () =>
            {
                using (SurfaceParityHarness harness = await SurfaceParityHarness.StartAsync((logging, db, settings, docks, captains) =>
                {
                    GitService git = new GitService(logging, database: db);
                    return new MissionService(logging, db, settings, docks, captains, git: git,
                        resourcePressureAdmission: TestResourcePressure.Unconstrained(settings))
                    { DefinitionOfDone = new DefinitionOfDoneGate(new DefinitionOfDoneSettings { RunRestoreBeforeBuild = false }, db, logging, gitService: git) };
                }).ConfigureAwait(false))
                {
                    string root = Path.Combine(harness.Settings.ReposDirectory, "original-base-gate");
                    GitServiceTests.SeedTemplateRepository(root);
                    await RunGitAsync(root, "config", "user.name", "Armada tests").ConfigureAwait(false);
                    await RunGitAsync(root, "config", "user.email", "tests@example.invalid").ConfigureAwait(false);
                    string originalBase = (await RunGitAsync(root, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                    await File.WriteAllTextAsync(Path.Combine(root, "Feature.cs"), "class Feature {}\n").ConfigureAwait(false);
                    await RunGitAsync(root, "add", "Feature.cs").ConfigureAwait(false);
                    await RunGitAsync(root, "commit", "-m", "Retained production work").ConfigureAwait(false);
                    string retained = (await RunGitAsync(root, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                    Vessel vessel = await harness.Driver.Vessels.CreateAsync(new Vessel("ExampleVessel", "https://example.invalid/repo.git")
                    { TenantId = Constants.DefaultTenantId, UserId = Constants.DefaultUserId, WorkingDirectory = root, LocalPath = root }).ConfigureAwait(false);
                    await harness.Driver.WorkflowProfiles.CreateAsync(new WorkflowProfile
                    { TenantId = vessel.TenantId, UserId = vessel.UserId, VesselId = vessel.Id, Name = "Real gate commands",
                        Scope = WorkflowProfileScopeEnum.Vessel, IsDefault = true, Active = true,
                        BuildCommand = "git rev-parse HEAD", UnitTestCommand = "git ls-files Feature.cs" }).ConfigureAwait(false);
                    Dock dock = await harness.Driver.Docks.CreateAsync(new Dock(vessel.Id)
                    { TenantId = vessel.TenantId, UserId = vessel.UserId, WorktreePath = root }).ConfigureAwait(false);
                    Mission mission = await harness.Driver.Missions.CreateAsync(new Mission("Verify retained production")
                    { TenantId = vessel.TenantId, UserId = vessel.UserId, VesselId = vessel.Id, Persona = "Worker",
                        Status = MissionStatusEnum.Failed, StartedUtc = DateTime.UtcNow.AddMinutes(-1), CompletedUtc = DateTime.UtcNow,
                        DockId = dock.Id, CommitHash = retained, Description = "Implement production feature", FailureReason = "Prior environment failure",
                        RecoveryAttempts = 2, LandingRetryCount = 1 }).ConfigureAwait(false);
                    // Current dock-start deliberately equals HEAD: the old restart path sees an empty diff.
                    await MissionStageStartCommitResolver.WriteStageStartRecordAsync(harness.Settings.LogDirectory, mission.Id, retained).ConfigureAwait(false);
                    string anchorId = "evt_dodbase_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(mission.Id))).ToLowerInvariant().Substring(0, 24);
                    await harness.Driver.Events.CreateAsync(new ArmadaEvent("mission.original_stage_base", "First provision fixture")
                    { Id = anchorId, TenantId = mission.TenantId, UserId = mission.UserId, MissionId = mission.Id,
                        Payload = JsonSerializer.Serialize(new { BaseCommit = originalBase, MissionId = mission.Id }) }).ConfigureAwait(false);
                    string path = "api/v1/missions/" + mission.Id + "/rerun-definition-of-done";
                    async Task<System.Net.Http.HttpResponseMessage> SendAsync(string baseCommit, string sourceCommit) =>
                    await harness.Rest.PostAsync(path, new System.Net.Http.StringContent(JsonSerializer.Serialize(new
                    { ExpectedStartedUtc = mission.StartedUtc, SourceCommit = sourceCommit, OriginalStageBaseCommit = baseCommit,
                        Reason = "Explicit environment recovery verification only" }), Encoding.UTF8, "application/json")).ConfigureAwait(false);
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        using (System.Net.Http.HttpResponseMessage response = await SendAsync(originalBase, retained).ConfigureAwait(false))
                        {
                            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            AssertEqual(HttpStatusCode.OK, response.StatusCode, "The explicit original-base gate must run; response: " + body);
                            OperatorReceiptWire receipt = JsonSerializer.Deserialize<OperatorReceiptWire>(body)!;
                            AssertTrue(receipt.NoAutoAcceptance);
                            string identity = receipt.RequestId;
                            ArmadaEvent? stored = await harness.Driver.Events.ReadAsync(identity).ConfigureAwait(false);
                            AssertNotNull(stored, "The exact attempt identity and result must persist through the database.");
                            AssertContains("Passed", body, "Real build and unit-test commands must pass, not empty-diff NotVerifiable.");
                        }
                    }
                    async Task<int> ExecutedCountAsync() => (await harness.Driver.Events.EnumerateByMissionAsync(mission.Id, 1000).ConfigureAwait(false))
                    .Count(e => e.EventType == "mission.definition_of_done_operator_rerun");
                    AssertEqual(2, await ExecutedCountAsync().ConfigureAwait(false), "Only the two executed successful requests have receipts before refusals.");
                    string missionToken = harness.CreateMissionToken(mission.TenantId!, mission.UserId!, mission.Id);
                    SurfaceReply captainRefusal = await harness.RestAsync(System.Net.Http.HttpMethod.Post, path, new
                    { ExpectedStartedUtc = mission.StartedUtc, SourceCommit = retained, OriginalStageBaseCommit = originalBase, Reason = "Captain must not impersonate an operator" }, missionToken).ConfigureAwait(false);
                    AssertEqual(403, captainRefusal.Status, "Mission-scoped captain token must refuse: " + captainRefusal.Body);
                    AssertEqual(2, await ExecutedCountAsync().ConfigureAwait(false), "Captain refusal must not create an executed request receipt.");
                    mission.Description = "Touch only Other.cs";
                    await harness.Driver.Missions.UpdateAsync(mission).ConfigureAwait(false);
                    Mission scoped = (await harness.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false))!;
                    AssertEqual("Touch only Other.cs", scoped.Description, "Scope fixture must be the stored canonical directive.");
                    AssertTrue(MissionScopedFiles.Parse(scoped.Description).Contains("Other.cs"));
                    IReadOnlyList<string> originalChanges = await new GitService(new LoggingModule()).GetChangedFilesSinceAsync(root, originalBase).ConfigureAwait(false);
                    AssertTrue(originalChanges.Contains("Feature.cs"), "The retained original-base diff must contain the out-of-scope production change.");
                    using (System.Net.Http.HttpResponseMessage scopeRefusal = await SendAsync(originalBase, retained).ConfigureAwait(false))
                    { string refusal = await scopeRefusal.Content.ReadAsStringAsync().ConfigureAwait(false); AssertEqual(HttpStatusCode.Conflict, scopeRefusal.StatusCode, "Original-base canonical scope refusal: " + refusal); AssertContains("scope_violation", refusal); }
                    AssertEqual(2, await ExecutedCountAsync().ConfigureAwait(false), "Scope refusal must not create an executed request receipt.");
                    mission.Description = "Implement production feature";
                    await harness.Driver.Missions.UpdateAsync(mission).ConfigureAwait(false);
                    // Harbor ownership is immutable after dock creation; UpdateAsync deliberately preserves it.
                    Dock harborDock = new Dock(vessel.Id) { TenantId = dock.TenantId, UserId = dock.UserId,
                        HostCheckout = new HarborCheckoutBinding { RunnerId = "runner-test", EnrollmentGeneration = 1,
                            TenantId = dock.TenantId!, UserId = dock.UserId!, RepositoryGrantId = "grant-test",
                            RepositoryFingerprint = new string('a', 64), CheckoutId = "hco_" + new string('b', 32),
                            BaseCommit = retained, BranchName = "test", Revision = "revision-test" } };
                    harborDock.WorktreePath = "harbor://" + harborDock.Id;
                    await harness.Driver.Docks.CreateAsync(harborDock).ConfigureAwait(false);
                    AssertNotNull((await harness.Driver.Docks.ReadAsync(harborDock.Id).ConfigureAwait(false))!.HostCheckout,
                    "The Harbor negative must use a real persisted ownership binding, not an ignored Update field.");
                    mission.DockId = harborDock.Id;
                    await harness.Driver.Missions.UpdateAsync(mission).ConfigureAwait(false);
                    using (System.Net.Http.HttpResponseMessage harborRefusal = await SendAsync(originalBase, retained).ConfigureAwait(false))
                    { string refusal = await harborRefusal.Content.ReadAsStringAsync().ConfigureAwait(false); AssertEqual(HttpStatusCode.Conflict, harborRefusal.StatusCode, "Persisted Harbor refusal: " + refusal); AssertContains("harbor_not_supported", refusal); }
                    AssertEqual(2, await ExecutedCountAsync().ConfigureAwait(false), "Harbor refusal must not create an executed request receipt.");
                    mission.DockId = dock.Id;
                    await harness.Driver.Missions.UpdateAsync(mission).ConfigureAwait(false);
                    AssertEqual(dock.Id, (await harness.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false))!.DockId,
                    "Supported mission Update must restore the original local dock before the next real evaluation.");
                    string consumerRoot = Path.Combine(harness.Settings.ReposDirectory, "consumer-gate");
                    GitServiceTests.SeedTemplateRepository(consumerRoot);
                    string consumerBranch = (await RunGitAsync(consumerRoot, "symbolic-ref", "--short", "HEAD").ConfigureAwait(false)).Trim();
                    string consumerRepo = Path.Combine(harness.Settings.ReposDirectory, "consumer-gate.git");
                    await RunGitAsync(harness.Settings.ReposDirectory, "clone", "--bare", consumerRoot, consumerRepo).ConfigureAwait(false);
                    Vessel consumer = await harness.Driver.Vessels.CreateAsync(new Vessel("ExampleConsumer", "https://example.invalid/consumer.git")
                    { TenantId = vessel.TenantId, UserId = vessel.UserId, LocalPath = consumerRepo, WorkingDirectory = consumerRoot,
                        DefaultBranch = consumerBranch, SiblingRepos = JsonSerializer.Serialize(new[] { new SiblingRepo
                            { VesselRef = vessel.Id, RelativePath = "../ExampleVessel", ConsumerTestTriggerPaths = new System.Collections.Generic.List<string> { "Feature.cs" } } }) }).ConfigureAwait(false);
                    await harness.Driver.WorkflowProfiles.CreateAsync(new WorkflowProfile
                    { TenantId = vessel.TenantId, UserId = vessel.UserId, VesselId = consumer.Id, Name = "Consumer refusal proof",
                        Scope = WorkflowProfileScopeEnum.Vessel, IsDefault = true, Active = true,
                        BuildCommand = "git rev-parse HEAD", UnitTestCommand = "git rev-parse --verify refs/heads/definitely-absent" }).ConfigureAwait(false);
                    Vessel storedConsumer = (await harness.Driver.Vessels.ReadAsync(consumer.Id).ConfigureAwait(false))!;
                    AssertEqual(vessel.Id, storedConsumer.GetSiblingRepos().Single().VesselRef,
                    "The consumer edge must be real persisted declaration data.");
                    AssertEqual("Feature.cs", storedConsumer.GetSiblingRepos().Single().ConsumerTestTriggerPaths!.Single());
                    using (System.Net.Http.HttpResponseMessage consumerResult = await SendAsync(originalBase, retained).ConfigureAwait(false))
                    { AssertEqual(HttpStatusCode.OK, consumerResult.StatusCode); AssertContains("consumer_tests_failed", await consumerResult.Content.ReadAsStringAsync().ConfigureAwait(false), "Declared consumer suite must run from original-base changes even when the default/current dock is at HEAD."); }
                    using (System.Net.Http.HttpResponseMessage wrongBase = await SendAsync(retained, retained).ConfigureAwait(false))
                    { AssertEqual(HttpStatusCode.Conflict, wrongBase.StatusCode, "Original-base expectation mismatch must refuse."); }
                    using (System.Net.Http.HttpResponseMessage wrongSource = await SendAsync(originalBase, originalBase).ConfigureAwait(false))
                    { AssertEqual(HttpStatusCode.Conflict, wrongSource.StatusCode, "Retained source expectation mismatch must refuse."); }
                    Mission after = (await harness.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false))!;
                    AssertEqual(mission.Status, after.Status); AssertEqual(mission.CreatedUtc, after.CreatedUtc);
                    AssertEqual(mission.StartedUtc, after.StartedUtc); AssertEqual(mission.FailureReason, after.FailureReason);
                    AssertEqual(2, after.RecoveryAttempts); AssertEqual(1, after.LandingRetryCount);
                    AssertEqual(retained, MissionStageStartCommitResolver.ReadStageStartRecord(harness.Settings.LogDirectory, mission.Id));
                    AssertEqual(3, await ExecutedCountAsync().ConfigureAwait(false), "Exactly two passing evaluations and one failing consumer evaluation persist; refused requests do not.");
                    AssertEqual(0, harness.Broadcasts.Count, "Verification cannot publish mission acceptance or launch work.");
                }
            }).ConfigureAwait(false);
        }
        private sealed class OperatorReceiptWire
        {
            public bool NoAutoAcceptance { get; set; }
            public string RequestId { get; set; } = String.Empty;
        }

    }
}
