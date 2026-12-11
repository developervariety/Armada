namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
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
        }
    }
}
