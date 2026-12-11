namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Server.Routes;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;

    /// <summary>
    /// The context window an endpoint serves: parsing the Ollama show and model-list answers, the configured-wins
    /// precedence, persistence of the configured and discovered columns, the omitted-keeps rule on update, and the
    /// cold-load failure reasons the admiral re-runs as transient.
    /// </summary>
    public sealed class EndpointContextWindowTests : TestSuite
    {
        /// <inheritdoc />
        public override string Name => "Endpoint Context Window";

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("Ollama show parameters give the served num_ctx", () =>
            {
                AssertEqual(32768, EndpointContextDiscovery.ParseShowNumCtx("{\"parameters\":\"temperature 0.7\\nnum_ctx                        32768\\nstop \\\"<|im_end|>\\\"\"}"),
                    "num_ctx is read from the parameters text");
                AssertNull(EndpointContextDiscovery.ParseShowNumCtx("{\"parameters\":\"temperature 0.7\"}"), "no num_ctx is unknown, never the trained maximum");
                AssertNull(EndpointContextDiscovery.ParseShowNumCtx("{\"parameters\":\"num_ctx 12\"}"), "an out-of-range window is ignored");
                AssertNull(EndpointContextDiscovery.ParseShowNumCtx("not json"), "an unparseable body is unknown");
                AssertNull(EndpointContextDiscovery.ParseShowNumCtx(null), "no body is unknown");
            });

            await RunTest("A model list gives max_model_len for the named model", () =>
            {
                string body = "{\"object\":\"list\",\"data\":[{\"id\":\"qwen-coder\",\"max_model_len\":65536},{\"id\":\"llama\",\"max_model_len\":8192}]}";
                AssertEqual(65536, EndpointContextDiscovery.FindMaxModelLen(body, "qwen-coder"), "the named model's window");
                AssertEqual(8192, EndpointContextDiscovery.FindMaxModelLen(body, "llama"), "another model's window");
                AssertNull(EndpointContextDiscovery.FindMaxModelLen(body, "absent"), "an unlisted model is unknown");
                AssertNull(EndpointContextDiscovery.FindMaxModelLen(body, null), "two models and no name is ambiguous");
                AssertEqual(4096, EndpointContextDiscovery.FindMaxModelLen("{\"data\":[{\"id\":\"only\",\"max_model_len\":4096}]}", null), "the only listed model needs no name");
                AssertNull(EndpointContextDiscovery.FindMaxModelLen("{\"data\":[{\"id\":\"only\"}]}", "only"), "a list without max_model_len is unknown");
            });

            await RunTest("The configured window wins and discovery applies only to self-served inference", () =>
            {
                ModelEndpoint endpoint = new ModelEndpoint { Name = "ctx", BaseUrl = "http://127.0.0.1:1/", Provider = ModelProviderEnum.Ollama };
                AssertNull(EndpointContextDiscovery.WindowOf(endpoint), "no window is unknown");
                endpoint.DiscoveredContextLength = 8192;
                AssertEqual(8192, EndpointContextDiscovery.WindowOf(endpoint), "the discovered window applies");
                endpoint.ContextLength = 4096;
                AssertEqual(4096, EndpointContextDiscovery.WindowOf(endpoint), "a configured window wins");

                AssertTrue(EndpointContextDiscovery.Applies(endpoint), "an Ollama inference endpoint reports its window");
                endpoint.Provider = ModelProviderEnum.OpenAICompatible;
                AssertTrue(EndpointContextDiscovery.Applies(endpoint), "an OpenAI-compatible server reports its window");
                endpoint.Provider = ModelProviderEnum.Anthropic;
                AssertFalse(EndpointContextDiscovery.Applies(endpoint), "a hosted provider is not probed");
                endpoint.Provider = ModelProviderEnum.Ollama;
                endpoint.Kind = ModelEndpointKindEnum.Embedding;
                AssertFalse(EndpointContextDiscovery.Applies(endpoint), "an embedding endpoint is not probed");

                AssertThrows<ArgumentOutOfRangeException>(() => endpoint.ContextLength = 100, "a window below 512 is refused");
                AssertThrows<ArgumentOutOfRangeException>(() => endpoint.ContextLength = ModelEndpoint.MaxContextLength + 1, "a window above the maximum is refused");
            });

            await RunTest("Configured and discovered windows persist, and an omitted window keeps the stored value", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    ModelEndpoint created = await testDb.Driver.ModelEndpoints.CreateAsync(new ModelEndpoint
                    {
                        Name = "ctx-persist",
                        BaseUrl = "http://127.0.0.1:1/",
                        Provider = ModelProviderEnum.Ollama,
                        Model = "qwen",
                        ContextLength = 16384
                    }).ConfigureAwait(false);

                    DateTime discoveredUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
                    await testDb.Driver.ModelEndpoints.UpdateDiscoveredContextAsync(created.Id, 32768, EndpointContextDiscovery.OllamaShowSource, discoveredUtc).ConfigureAwait(false);

                    ModelEndpoint? read = await testDb.Driver.ModelEndpoints.ReadAsync(created.Id).ConfigureAwait(false);
                    AssertNotNull(read, "the endpoint reads back");
                    AssertEqual(16384, read!.ContextLength, "the configured window persists");
                    AssertEqual(32768, read.DiscoveredContextLength, "the discovered window persists");
                    AssertEqual(EndpointContextDiscovery.OllamaShowSource, read.DiscoveredContextSource, "the discovery source persists");
                    AssertEqual(discoveredUtc, read.DiscoveredContextUtc!.Value.ToUniversalTime(), "the discovery time persists");
                    AssertFalse(read.ContextLengthSpecified, "a stored value is not a request value");

                    ModelEndpoint omitted = new ModelEndpoint { Name = "renamed" };
                    AssertFalse(omitted.ContextLengthSpecified, "a request that omits the window does not specify it");
                    ModelEndpoint cleared = new ModelEndpoint { Name = "renamed", ContextLength = null };
                    AssertTrue(cleared.ContextLengthSpecified, "an explicit null specifies the window");
                }
            });

            await RunTest("A cold model load or a first-byte proxy timeout reads as a transient gateway failure", () =>
            {
                AssertTrue(AdmiralService.IsModelColdLoadFailureReason("HTTP 503 model_loading after 3 attempts: model is loading"), "a cold load");
                AssertTrue(AdmiralService.IsModelColdLoadFailureReason("HTTP 504 proxy_timeout after 3 attempts: time to first byte exceeded"), "a first-byte proxy timeout");
                AssertFalse(AdmiralService.IsModelColdLoadFailureReason("HTTP 400 invalid request"), "a client error is not transient");
                AssertFalse(AdmiralService.IsModelColdLoadFailureReason("model is loading"), "a load message without a gateway status is not classified");
                AssertFalse(AdmiralService.IsModelColdLoadFailureReason(null), "no reason is not transient");
            });

            await RunTest("Out-of-range contextLength in endpoint JSON returns validation error instead of throwing", () =>
            {
                bool okLow = ModelEndpointRoutes.TryDeserializeEndpoint("{\"name\":\"bad\",\"contextLength\":100}", out ModelEndpoint? lowEndpoint, out string lowError);
                AssertFalse(okLow, "contextLength below 512 is rejected as a request error (HTTP 400 path)");
                AssertNull(lowEndpoint);
                AssertContains("context length", lowError.ToLowerInvariant(), "the error names context length");

                bool okHigh = ModelEndpointRoutes.TryDeserializeEndpoint("{\"name\":\"bad\",\"contextLength\":9999999}", out ModelEndpoint? highEndpoint, out string highError);
                AssertFalse(okHigh, "contextLength above maximum is rejected as a request error (HTTP 400 path)");
                AssertNull(highEndpoint);
                AssertFalse(String.IsNullOrWhiteSpace(highError));
            });

            await RunTest("Updating an endpoint target clears stale discovered context while rename preserves it", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;
                    ModelEndpointService service = new ModelEndpointService(testDb.Driver, logging);
                    AuthContext auth = AuthContext.Authenticated(Constants.DefaultTenantId, Constants.DefaultUserId, false, true, "test");

                    ModelEndpoint created = await service.CreateAsync(auth, new ModelEndpoint
                    {
                        Name = "ep-stale",
                        BaseUrl = "http://127.0.0.1:11434",
                        Provider = ModelProviderEnum.Ollama,
                        Kind = ModelEndpointKindEnum.Inference,
                        Model = "qwen-a"
                    }).ConfigureAwait(false);
                    DateTime discoveredUtc = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
                    await testDb.Driver.ModelEndpoints.UpdateDiscoveredContextAsync(created.Id, 16384, EndpointContextDiscovery.OllamaShowSource, discoveredUtc).ConfigureAwait(false);

                    ModelEndpoint renamed = await service.UpdateAsync(auth, new ModelEndpoint
                    {
                        Id = created.Id,
                        Name = "ep-renamed",
                        BaseUrl = "http://127.0.0.1:11434",
                        Provider = ModelProviderEnum.Ollama,
                        Kind = ModelEndpointKindEnum.Inference,
                        Model = "qwen-a"
                    }).ConfigureAwait(false);
                    AssertEqual(16384, renamed.DiscoveredContextLength, "renaming only preserves discovered context");

                    ModelEndpoint changedModel = await service.UpdateAsync(auth, new ModelEndpoint
                    {
                        Id = created.Id,
                        Name = "ep-renamed",
                        BaseUrl = "http://127.0.0.1:11434",
                        Provider = ModelProviderEnum.Ollama,
                        Kind = ModelEndpointKindEnum.Inference,
                        Model = "qwen-b",
                        FirstResponseTimeoutMs = 15000
                    }).ConfigureAwait(false);
                    AssertNull(changedModel.DiscoveredContextLength, "changing Model clears stale discovered context");
                    AssertNull(changedModel.DiscoveredContextSource, "changing Model clears stale discovered source");
                    AssertNull(changedModel.DiscoveredContextUtc, "changing Model clears stale discovered timestamp");
                    AssertEqual(15000, changedModel.FirstResponseTimeoutMs, "ModelEndpointService.UpdateAsync persists FirstResponseTimeoutMs");

                    ModelEndpoint toollessCopy = changedModel.CopyWithLaunchOptions(new EndpointLaunchOptions { ToolsEnabled = false });
                    AssertFalse(toollessCopy.LaunchOptions.ToolsEnabled, "CopyWithLaunchOptions sets ToolsEnabled=false on copy");
                    AssertTrue(changedModel.LaunchOptions.ToolsEnabled, "CopyWithLaunchOptions leaves original endpoint unchanged");
                }
            });

            await RunTest("Settings hot reload copies prompt variant thresholds and repair normalizer captain id", () =>
            {
                ArmadaSettings target = new ArmadaSettings();
                ArmadaSettings source = new ArmadaSettings
                {
                    PromptVariantCompactMaxContextTokens = 16384,
                    PromptVariantLeanMaxContextTokens = 49152,
                    OutputRepairNormalizerCaptainId = "cpt_normalizer"
                };

                target.ApplyHotReloadableFrom(source);
                AssertEqual(16384, target.PromptVariantCompactMaxContextTokens, "Compact threshold copies on hot reload");
                AssertEqual(49152, target.PromptVariantLeanMaxContextTokens, "Lean threshold copies on hot reload");
                AssertEqual("cpt_normalizer", target.OutputRepairNormalizerCaptainId, "Normalizer captain id copies on hot reload");
            });

            await RunTest("DataExpiry purges stage_submissions rows of expired missions", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    DateTime old = DateTime.UtcNow.AddDays(-10);
                    DateTime cutoff = DateTime.UtcNow.AddDays(-2);
                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("exp-vessel", "https://github.com/test/repo.git")
                    {
                        TenantId = Constants.DefaultTenantId
                    }).ConfigureAwait(false);
                    Mission expired = await testDb.Driver.Missions.CreateAsync(new Mission("Expired mission", "Old work")
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        VesselId = vessel.Id,
                        Status = MissionStatusEnum.Failed,
                        CompletedUtc = old,
                        CreatedUtc = old
                    }).ConfigureAwait(false);
                    await testDb.Driver.StageSubmissions!.CreateAsync(new StageSubmission
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        MissionId = expired.Id,
                        Kind = StageSubmissionKindEnum.Result,
                        PayloadJson = "{\"text\":\"done\"}",
                        Valid = true,
                        CreatedUtc = old
                    }).ConfigureAwait(false);
                    AssertEqual(1, (await testDb.Driver.StageSubmissions.EnumerateByMissionAsync(expired.Id).ConfigureAwait(false)).Count);

                    await testDb.Driver.DataExpiry.PurgeExpiredAsync(new DataExpiryCutoffs { RecordCutoffUtc = cutoff }).ConfigureAwait(false);
                    AssertNull(await testDb.Driver.Missions.ReadAsync(expired.Id).ConfigureAwait(false), "expired mission is purged");
                    AssertEqual(0, (await testDb.Driver.StageSubmissions.EnumerateByMissionAsync(expired.Id).ConfigureAwait(false)).Count,
                        "stage_submissions of the expired mission are purged");
                }
            });
        }
    }
}
