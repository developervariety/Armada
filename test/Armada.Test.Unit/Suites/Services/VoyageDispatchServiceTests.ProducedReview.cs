namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Net.Http;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;
    using System.Threading.Tasks;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Test.Unit.TestHelpers;

    public partial class VoyageDispatchServiceTests
    {
        private sealed class ProducedReviewWire
        {
            /// <summary>Preview input digest.</summary>
            public string Fingerprint { get; set; } = String.Empty;
            /// <summary>Created independent voyage.</summary>
            public string? NewVoyageId { get; set; }
            /// <summary>Successful standard dispatch receipt.</summary>
            public bool Applied { get; set; }
            /// <summary>All retained role names.</summary>
            public List<string> Roles { get; set; } = new List<string>();
            /// <summary>Pinned input digests.</summary>
            public List<string> InputDigests { get; set; } = new List<string>();
        }

        private sealed class ProducedReviewFixture
        {
            /// <summary>Selected produced Linter.</summary>
            public Mission Selected { get; set; } = null!;
            /// <summary>Original terminal voyage.</summary>
            public Voyage Original { get; set; } = null!;
            /// <summary>Prepared independent objective.</summary>
            public Objective Objective { get; set; } = null!;
            /// <summary>Existing complete role pipeline.</summary>
            public Pipeline Pipeline { get; set; } = null!;
            /// <summary>Exact source object.</summary>
            public string Commit { get; set; } = String.Empty;
            /// <summary>Operator request key.</summary>
            public string RequestId { get; set; } = Guid.NewGuid().ToString();
            /// <summary>Retained original instruction file.</summary>
            public string InstructionPath { get; set; } = String.Empty;
        }

        private static object ProducedReviewBody(ProducedReviewFixture fixture, bool dryRun = true, string? fingerprint = null) => new
        {
            dryRun, fixture.RequestId, sourceCommit = fixture.Commit, reviewObjectiveId = fixture.Objective.Id,
            pipelineId = fixture.Pipeline.Id, expectedFingerprint = fingerprint
        };

        private static string ProducedReviewPath(ProducedReviewFixture fixture) => "/api/v1/missions/" + fixture.Selected.Id + "/produced-review";

        private ProducedReviewWire ProducedReviewReply(SurfaceReply response)
        {
            AssertEqual(200, response.Status, response.ToString());
            return JsonSerializer.Deserialize<ProducedReviewWire>(response.Body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        }

        private async Task RunProducedReviewWireTestsAsync()
        {
            await RunTest("HTTP independent produced review preserves original evidence and holds and keeps every role with a hash-bound Judge", async () =>
            {
                using (SurfaceParityHarness h = await SurfaceParityHarness.StartAsync().ConfigureAwait(false))
                {
                    ProducedReviewFixture f = await SeedProducedReviewAsync(h).ConfigureAwait(false);
                    string beforeStage = JsonSerializer.Serialize(await h.Driver.Missions.ReadAsync(f.Selected.Id).ConfigureAwait(false));
                    string beforeVoyage = JsonSerializer.Serialize(await h.Driver.Voyages.ReadAsync(f.Original.Id).ConfigureAwait(false));
                    int beforeCount = (await h.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count;
                    ProducedReviewWire preview = ProducedReviewReply(await h.RestAsync(HttpMethod.Post, ProducedReviewPath(f), ProducedReviewBody(f)).ConfigureAwait(false));
                    AssertFalse(preview.Applied);
                    // Telemetry changes between preview and apply are not routing-configuration drift.
                    foreach (Captain liveCaptain in await h.Driver.Captains.EnumerateAsync().ConfigureAwait(false))
                    {
                        liveCaptain.LastHeartbeatUtc = DateTime.UtcNow.AddSeconds(2);
                        liveCaptain.LastProcessAliveUtc = DateTime.UtcNow.AddSeconds(2);
                        liveCaptain.LastUpdateUtc = DateTime.UtcNow.AddSeconds(2);
                        await h.Driver.Captains.UpdateAsync(liveCaptain).ConfigureAwait(false);
                    }

                    AssertEqual(beforeCount, (await h.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count);
                    ProducedReviewWire applied = ProducedReviewReply(await h.RestAsync(HttpMethod.Post, ProducedReviewPath(f), ProducedReviewBody(f, false, preview.Fingerprint)).ConfigureAwait(false));
                    AssertTrue(applied.Applied); AssertNotEqual(f.Original.Id, applied.NewVoyageId);
                    List<Mission> reviews = (await h.Driver.Missions.EnumerateByVoyageAsync(applied.NewVoyageId!).ConfigureAwait(false)).OrderBy(mission => mission.StageOrder).ToList();
                    AssertEqual(4, reviews.Count);
                    AssertEqual("Worker,Linter,Worker,Judge", String.Join(",", reviews.Select(mission => mission.Persona)));
                    AssertTrue(reviews.All(mission => mission.Mode == MissionModeEnum.Research && mission.RequestedCaptainId == null));
                    AssertEqual(f.Commit, reviews[0].StartFromRef);
                    AssertEqual(reviews[2].Id, reviews[3].DependsOnMissionId);
                    AssertTrue(reviews[3].RequiresReview);
                    string originalHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(f.Selected.AgentOutput!))).ToLowerInvariant();
                    AssertContains(f.Commit, reviews[3].Description!);
                    AssertContains(originalHash, reviews[3].Description!);
                    AssertContains("Original Linter admitted missing source reads", reviews[3].Description!);
                    AssertTrue(reviews.All(mission => mission.PrestagedFiles?.Single().Content == "exact harness input\n"));
                    AssertEqual(beforeStage, JsonSerializer.Serialize(await h.Driver.Missions.ReadAsync(f.Selected.Id).ConfigureAwait(false)));
                    AssertEqual(beforeVoyage, JsonSerializer.Serialize(await h.Driver.Voyages.ReadAsync(f.Original.Id).ConfigureAwait(false)));
                    ProducedReviewWire repeated = ProducedReviewReply(await h.RestAsync(HttpMethod.Post, ProducedReviewPath(f), ProducedReviewBody(f, false, preview.Fingerprint)).ConfigureAwait(false));
                    AssertEqual(applied.NewVoyageId, repeated.NewVoyageId);
                    AssertEqual(beforeCount + 1, (await h.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count);
                }
            }).ConfigureAwait(false);

            await RunTest("HTTP produced review refuses changed report or retained instructions without dispatch or original mutation", async () =>
            {
                foreach (string change in new[] { "report", "instructions" })
                    using (SurfaceParityHarness h = await SurfaceParityHarness.StartAsync().ConfigureAwait(false))
                    {
                        ProducedReviewFixture f = await SeedProducedReviewAsync(h).ConfigureAwait(false);
                        ProducedReviewWire preview = ProducedReviewReply(await h.RestAsync(HttpMethod.Post, ProducedReviewPath(f), ProducedReviewBody(f)).ConfigureAwait(false));
                        if (change == "report")
                        {
                            f.Selected.AgentOutput += " changed";
                            await h.Driver.Missions.UpdateAsync(f.Selected).ConfigureAwait(false);
                        }
                        else File.AppendAllText(f.InstructionPath, "changed required inputs\n");
                        string before = JsonSerializer.Serialize(await h.Driver.Missions.ReadAsync(f.Selected.Id).ConfigureAwait(false));
                        SurfaceReply refused = await h.RestAsync(HttpMethod.Post, ProducedReviewPath(f), ProducedReviewBody(f, false, preview.Fingerprint)).ConfigureAwait(false);
                        AssertEqual(409, refused.Status, refused.ToString()); AssertContains("produced_review_inputs_changed", refused.Body);
                        AssertEqual(1, (await h.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count);
                        AssertEqual(before, JsonSerializer.Serialize(await h.Driver.Missions.ReadAsync(f.Selected.Id).ConfigureAwait(false)));
                        AssertEqual(0, (await h.Driver.Events.EnumerateByTypeAsync("mission.produced_review.intent").ConfigureAwait(false)).Count);
                    }
            }).ConfigureAwait(false);

            await RunTest("HTTP produced review refuses active source work missing role and unapproved preflight rather than waiving admission", async () =>
            {
                foreach (string refusal in new[] { "active", "judge", "preflight", "path-input" })
                    using (SurfaceParityHarness h = await SurfaceParityHarness.StartAsync().ConfigureAwait(false))
                    {
                        ProducedReviewFixture f = await SeedProducedReviewAsync(h).ConfigureAwait(false);
                        if (refusal == "active")
                        {
                            f.Original.Status = VoyageStatusEnum.InProgress;
                            await h.Driver.Voyages.UpdateAsync(f.Original).ConfigureAwait(false);
                        }
                        if (refusal == "judge")
                        {
                            f.Pipeline.Stages.RemoveAt(3);
                            await h.Driver.Pipelines.UpdateAsync(f.Pipeline).ConfigureAwait(false);
                        }
                        if (refusal == "preflight")
                        {
                            f.Objective.Preparation.Preflight = new ObjectivePreflight();
                            await h.Driver.Objectives.UpdateAsync(f.Objective).ConfigureAwait(false);
                        }
                        if (refusal == "path-input")
                        {
                            f.Selected.PrestagedFiles = new List<PrestagedFile> { new PrestagedFile("/must-not-read/foreign", "reference/harness.txt") };
                            await h.Driver.Missions.UpdateAsync(f.Selected).ConfigureAwait(false);
                        }
                        SurfaceReply response = await h.RestAsync(HttpMethod.Post, ProducedReviewPath(f), ProducedReviewBody(f)).ConfigureAwait(false);
                        AssertEqual(409, response.Status, response.ToString()); AssertContains("produced_review_", response.Body);
                        AssertEqual(1, (await h.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count);
                        AssertEqual(0, (await h.Driver.Events.EnumerateByTypeAsync("mission.produced_review.intent").ConfigureAwait(false)).Count);
                    }
            }).ConfigureAwait(false);

            await RunTest("HTTP produced review rejects administrator-owned mission and Ask credentials before intent or dispatch", async () =>
            {
                using (SurfaceParityHarness h = await SurfaceParityHarness.StartAsync().ConfigureAwait(false))
                {
                    ProducedReviewFixture f = await SeedProducedReviewAsync(h).ConfigureAwait(false);
                    string captain = h.CreateMissionToken(Constants.DefaultTenantId, Constants.DefaultUserId, f.Selected.Id);
                    SurfaceReply refused = await h.RestAsync(HttpMethod.Post, ProducedReviewPath(f), ProducedReviewBody(f), captain).ConfigureAwait(false);
                    AssertEqual(403, refused.Status, refused.ToString());
                    string ask = h.CreateAskTurnToken(Constants.DefaultTenantId, Constants.DefaultUserId, "ask_review", "turn_review");
                    refused = await h.RestAsync(HttpMethod.Post, ProducedReviewPath(f), ProducedReviewBody(f), ask).ConfigureAwait(false);
                    AssertEqual(401, refused.Status, refused.ToString());
                    AssertEqual(1, (await h.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count);
                    AssertEqual(0, (await h.Driver.Events.EnumerateByTypeAsync("mission.produced_review.intent").ConfigureAwait(false)).Count);
                }
            }).ConfigureAwait(false);

            await RunTest("Produced-review pipeline resolution drift refuses before voyage creation or queued assignment", async () =>
            {
                using (SurfaceParityHarness h = await SurfaceParityHarness.StartAsync().ConfigureAwait(false))
                {
                    ProducedReviewFixture f = await SeedProducedReviewAsync(h).ConfigureAwait(false);
                    ProducedReviewWire preview = ProducedReviewReply(await h.RestAsync(HttpMethod.Post, ProducedReviewPath(f), ProducedReviewBody(f)).ConfigureAwait(false));
                    Pipeline changed = JsonSerializer.Deserialize<Pipeline>(JsonSerializer.Serialize(f.Pipeline))!;
                    changed.Stages.RemoveAt(1);
                    h.Admiral.PipelineResolutionOverride = changed;
                    SurfaceReply refused = await h.RestAsync(HttpMethod.Post, ProducedReviewPath(f), ProducedReviewBody(f, false, preview.Fingerprint)).ConfigureAwait(false);
                    AssertEqual(409, refused.Status, refused.ToString());
                    AssertContains("produced_review_pipeline_inputs_changed", refused.Body);
                    AssertEqual(0, h.Admiral.QueuedMissionCalls.Count, "No process can start because the initial queued-assignment owner was never entered.");
                    AssertEqual(1, (await h.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count);
                    AssertEqual(0, (await h.Driver.Events.EnumerateByTypeAsync("mission.produced_review.committed").ConfigureAwait(false)).Count);
                }
            }).ConfigureAwait(false);

            await RunTest("Concurrent HTTP produced-review applies consume one intent and return the same independent voyage", async () =>
            {
                using (SurfaceParityHarness h = await SurfaceParityHarness.StartAsync().ConfigureAwait(false))
                {
                    ProducedReviewFixture f = await SeedProducedReviewAsync(h).ConfigureAwait(false);
                    ProducedReviewWire preview = ProducedReviewReply(await h.RestAsync(HttpMethod.Post, ProducedReviewPath(f), ProducedReviewBody(f)).ConfigureAwait(false));
                    SurfaceReply[] replies = await Task.WhenAll(
                        h.RestAsync(HttpMethod.Post, ProducedReviewPath(f), ProducedReviewBody(f, false, preview.Fingerprint)),
                        h.RestAsync(HttpMethod.Post, ProducedReviewPath(f), ProducedReviewBody(f, false, preview.Fingerprint))).ConfigureAwait(false);
                    ProducedReviewWire first = ProducedReviewReply(replies[0]); ProducedReviewWire second = ProducedReviewReply(replies[1]);
                    AssertEqual(first.NewVoyageId, second.NewVoyageId);
                    AssertEqual(2, (await h.Driver.Voyages.EnumerateAsync().ConfigureAwait(false)).Count);
                    AssertEqual(1, (await h.Driver.Events.EnumerateByTypeAsync("mission.produced_review.intent").ConfigureAwait(false)).Count);
                    AssertEqual(1, (await h.Driver.Events.EnumerateByTypeAsync("mission.produced_review.committed").ConfigureAwait(false)).Count);
                }
            }).ConfigureAwait(false);
        }

        private static async Task<ProducedReviewFixture> SeedProducedReviewAsync(SurfaceParityHarness h)
        {
            h.Admiral.PersistPipelineDispatch = true;
            string root = Path.Combine(h.Settings.ReposDirectory, "review-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            await ProducedReviewGitAsync(root, "init", "-b", "main").ConfigureAwait(false);
            File.WriteAllText(Path.Combine(root, "source.txt"), "pinned native source\n");
            await ProducedReviewGitAsync(root, "add", "source.txt").ConfigureAwait(false);
            await ProducedReviewGitAsync(root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.test", "commit", "-m", "fixture").ConfigureAwait(false);
            string commit = (await ProducedReviewGitAsync(root, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
            h.Git.RevisionCommitShaResult = commit;
            Vessel vessel = await h.Driver.Vessels.CreateAsync(new Vessel("review-fixture", root)
            {
                TenantId = Constants.DefaultTenantId, UserId = Constants.DefaultUserId,
                LocalPath = root, WorkingDirectory = root, DefaultBranch = "main"
            }).ConfigureAwait(false);
            await h.Driver.Captains.CreateAsync(new Captain("review-routing")
            {
                TenantId = Constants.DefaultTenantId, UserId = Constants.DefaultUserId,
                Tier = CaptainTierEnum.Premium, AllowedPersonas = "[\"Worker\",\"Linter\",\"Judge\"]"
            }).ConfigureAwait(false);
            Pipeline pipeline = await h.Driver.Pipelines.CreateAsync(new Pipeline("independent-review-" + Guid.NewGuid().ToString("N"))
            {
                TenantId = Constants.DefaultTenantId, UserId = Constants.DefaultUserId,
                Stages = new List<PipelineStage>
                {
                    new PipelineStage(1, "Worker"), new PipelineStage(2, "Linter"),
                    new PipelineStage(3, "Worker"), new PipelineStage(4, "Judge") { RequiresReview = true }
                }
            }).ConfigureAwait(false);
            pipeline = await h.Driver.Pipelines.ReadAsync(pipeline.Id).ConfigureAwait(false) ?? throw new InvalidOperationException("Fixture pipeline missing.");
            await h.Driver.WorkflowProfiles.CreateAsync(new WorkflowProfile
            {
                TenantId = Constants.DefaultTenantId, UserId = Constants.DefaultUserId,
                Name = "review-profile-" + Guid.NewGuid().ToString("N"), Scope = WorkflowProfileScopeEnum.Vessel,
                VesselId = vessel.Id, IsDefault = true, Active = true, BuildCommand = "echo build", UnitTestCommand = "echo tests"
            }).ConfigureAwait(false);
            Voyage original = await h.Driver.Voyages.CreateAsync(new Voyage("Original retained work")
            {
                TenantId = Constants.DefaultTenantId, UserId = Constants.DefaultUserId,
                Status = VoyageStatusEnum.Failed, CompletedUtc = DateTime.UtcNow
            }).ConfigureAwait(false);
            Mission? prior = null; Mission? selected = null;
            foreach (PipelineStage stage in pipeline.Stages)
            {
                Mission mission = await h.Driver.Missions.CreateAsync(new Mission("Original " + stage.PersonaName, "Original exact source review requirements")
                {
                    TenantId = Constants.DefaultTenantId, UserId = Constants.DefaultUserId, VesselId = vessel.Id,
                    VoyageId = original.Id, StageOrder = stage.Order, Persona = stage.PersonaName,
                    DependsOnMissionId = prior?.Id, Mode = MissionModeEnum.Research, CommitHash = commit,
                    Status = stage.PersonaName == "Linter" ? MissionStatusEnum.WorkProduced : stage.PersonaName == "Judge" ? MissionStatusEnum.Failed : MissionStatusEnum.Complete,
                    CompletedUtc = DateTime.UtcNow, AgentOutput = stage.PersonaName == "Linter" ? "Original Linter admitted missing source reads" : "Original retained report",
                    HeldForOperatorReview = stage.PersonaName == "Linter", HeldForOperatorReviewReason = stage.PersonaName == "Linter" ? "Owner requires independent review" : null,
                    RecoveryAttempts = 3, LandingRetryCount = 2, RequiresReview = stage.RequiresReview,
                    PrestagedFiles = stage.PersonaName == "Linter" ? new List<PrestagedFile> { PrestagedFile.FromContent("reference/harness.txt", "exact harness input\n") } : null
                }).ConfigureAwait(false);
                prior = mission; if (stage.PersonaName == "Linter") selected = mission;
            }
            string instructions = Path.Combine(h.Settings.LogDirectory, "instructions"); Directory.CreateDirectory(instructions);
            string instruction = Path.Combine(instructions, selected!.Id + ".001.md");
            File.WriteAllText(instruction, "Read source.txt and reference/harness.txt completely. Preserve original failure evidence.\n");
            Objective objective = await new Armada.Core.Services.ObjectiveService(h.Driver).CreateAsync(h.Caller, new ObjectiveUpsertRequest
            {
                Title = "Independent pinned source review", Kind = ObjectiveKindEnum.Research, Status = ObjectiveStatusEnum.Planned,
                Description = "Read every captured source and report. Produce a report-only independent review.",
                RefinementSummary = "Method: read pinned source and full historical inputs, review independently, and pass all new reports to Judge.",
                AcceptanceCriteria = new List<string> { "Every configured role reviews exact inputs; original holds stay intact." },
                SuggestedPipelineId = pipeline.Id, VesselIds = new List<string> { vessel.Id }, StartFromRef = commit,
                Preparation = new ObjectivePreparation
                {
                    Source = new ObjectivePreparationAnchor { VesselId = vessel.Id, Ref = commit, ResolvedCommit = commit },
                    Target = new ObjectivePreparationAnchor { VesselId = vessel.Id, Ref = commit, ResolvedCommit = commit },
                    Preflight = PreflightTestData.Complete()
                }
            }).ConfigureAwait(false);
            return new ProducedReviewFixture { Selected = selected, Original = original, Objective = objective, Pipeline = pipeline, Commit = commit, InstructionPath = instruction };
        }

        private static async Task<string> ProducedReviewGitAsync(string root, params string[] arguments)
        {
            ProcessStartInfo info = new ProcessStartInfo("git")
            { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string argument in arguments) info.ArgumentList.Add(argument);
            using (Process process = Process.Start(info)!)
            {
                Task<string> stdout = process.StandardOutput.ReadToEndAsync(); Task<string> stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().ConfigureAwait(false);
                string output = await stdout.ConfigureAwait(false); string error = await stderr.ConfigureAwait(false);
                if (process.ExitCode != 0) throw new InvalidOperationException("Native fixture git failed: " + error);
                return output;
            }
        }
    }
}
