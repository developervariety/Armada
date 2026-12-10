namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Net;
    using System.Net.Http;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Models;
    using Armada.Core.Services.Pricing;
    using Armada.Core.Settings;
    using Armada.Test.Common;

    /// <summary>
    /// Weathertop API-equivalent usage cost against a stubbed rate API: off by default with no outbound request,
    /// GET-only rate and history reads that carry no usage, model matching, decimal bucket pricing, the history gate,
    /// and stale-rate handling.
    /// </summary>
    public sealed class WeathertopPricingTests : TestSuite
    {
        /// <inheritdoc />
        public override string Name => "Weathertop Pricing";

        /// <summary>
        /// Base URL of the stubbed rate API. The reserved <c>.test</c> domain never resolves.
        /// </summary>
        public const string StubUrl = "http://weathertop.test";

        /// <summary>
        /// Rate cards the stub returns.
        /// </summary>
        public const string RatesJson = "{\"as_of\":\"2026-11-28\",\"rates\":["
            + "{\"provider\":\"anthropic\",\"model\":\"claude-sonnet-4-5\",\"deprecated\":false,\"version\":{\"effective_from\":\"2026-11-01\",\"effective_to\":null,\"status\":\"current\",\"prices\":["
            + "{\"dimension\":\"input_tokens\",\"per\":1000000,\"price\":\"3\"},{\"dimension\":\"output_tokens\",\"per\":1000000,\"price\":\"15\"},{\"dimension\":\"cache_read_tokens\",\"per\":1000000,\"price\":\"0.30\"},{\"dimension\":\"cache_write_tokens\",\"per\":1000000,\"price\":\"3.75\"}]}},"
            + "{\"provider\":\"anthropic\",\"model\":\"claude-opus-5-5\",\"deprecated\":false,\"version\":{\"effective_from\":null,\"effective_to\":null,\"status\":\"current\",\"prices\":["
            + "{\"dimension\":\"input_tokens\",\"per\":1000000,\"price\":\"4\"},{\"dimension\":\"output_tokens\",\"per\":1000000,\"price\":\"20\"},{\"dimension\":\"cache_read_tokens\",\"per\":1000000,\"price\":\"0.20\"}]}},"
            + "{\"provider\":\"anthropic\",\"model\":\"claude-opus-4\",\"deprecated\":true,\"version\":{\"effective_from\":null,\"effective_to\":null,\"status\":\"current\",\"prices\":["
            + "{\"dimension\":\"input_tokens\",\"per\":1000000,\"price\":\"15\"},{\"dimension\":\"output_tokens\",\"per\":1000000,\"price\":\"75\"}]}},"
            + "{\"provider\":\"anthropic\",\"model\":\"claude-opus-9-9\",\"deprecated\":true,\"version\":{\"effective_from\":null,\"effective_to\":null,\"status\":\"current\",\"prices\":["
            + "{\"dimension\":\"input_tokens\",\"per\":1000000,\"price\":\"99\"},{\"dimension\":\"output_tokens\",\"per\":1000000,\"price\":\"99\"}]}},"
            + "{\"provider\":\"openai\",\"model\":\"gpt-5\",\"deprecated\":false,\"version\":{\"effective_from\":null,\"effective_to\":null,\"status\":\"current\",\"prices\":["
            + "{\"dimension\":\"input_tokens\",\"per\":1000000,\"price\":\"1.25\"},{\"dimension\":\"output_tokens\",\"per\":1000000,\"price\":\"10\"}]}},"
            + "{\"provider\":\"openai\",\"model\":\"gpt-5.5\",\"deprecated\":false,\"version\":{\"effective_from\":null,\"effective_to\":null,\"status\":\"current\",\"prices\":["
            + "{\"dimension\":\"input_tokens\",\"per\":1000000,\"price\":\"5\"},{\"dimension\":\"cache_read_tokens\",\"per\":1000000,\"price\":\"0.50\"}]}}"
            + "],\"meta\":{\"generated_at\":\"2026-11-28T10:00:00Z\"}}";

        /// <summary>
        /// Rate history the stub returns for the Sonnet model.
        /// </summary>
        public const string SonnetHistoryJson = "{\"provider\":\"anthropic\",\"model\":\"claude-sonnet-4-5\",\"versions\":["
            + "{\"effective_from\":null,\"effective_to\":\"2026-11-01\",\"status\":\"superseded\",\"prices\":["
            + "{\"dimension\":\"input_tokens\",\"per\":1000000,\"price\":\"6\"},{\"dimension\":\"output_tokens\",\"per\":1000000,\"price\":\"30\"},{\"dimension\":\"cache_read_tokens\",\"per\":1000000,\"price\":\"0.60\"}]},"
            + "{\"effective_from\":\"2026-11-01\",\"effective_to\":null,\"status\":\"current\",\"prices\":["
            + "{\"dimension\":\"input_tokens\",\"per\":1000000,\"price\":\"3\"},{\"dimension\":\"output_tokens\",\"per\":1000000,\"price\":\"15\"},{\"dimension\":\"cache_read_tokens\",\"per\":1000000,\"price\":\"0.30\"}]}"
            + "]}";

        /// <summary>
        /// Stub of the public rate API: records every request and answers only GET reads of the rate and history paths.
        /// </summary>
        public sealed class StubWeathertopHandler : HttpMessageHandler
        {
            /// <summary>
            /// When true, every request fails with 503.
            /// </summary>
            public bool Fail { get; set; } = false;

            /// <summary>
            /// "METHOD url" of every request.
            /// </summary>
            public ConcurrentQueue<string> Requests { get; } = new ConcurrentQueue<string>();

            /// <summary>
            /// Number of requests that carried a body.
            /// </summary>
            public int RequestsWithBody { get; private set; } = 0;

            /// <summary>
            /// Requests so far.
            /// </summary>
            public int RequestCount => Requests.Count;

            /// <inheritdoc />
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Enqueue(request.Method.Method + " " + (request.RequestUri?.ToString() ?? String.Empty));
                if (request.Content != null) RequestsWithBody++;
                if (Fail || request.Method != HttpMethod.Get) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                string path = request.RequestUri?.AbsolutePath ?? String.Empty;
                string? body = null;
                if (path == "/v1/rates") body = RatesJson;
                else if (path == "/v1/providers/anthropic/models/claude-sonnet-4-5/history") body = SonnetHistoryJson;
                if (body == null) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                HttpResponseMessage response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Content = new StringContent(body, Encoding.UTF8, "application/json");
                return Task.FromResult(response);
            }
        }

        private static readonly DateTime _November = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime _October = new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc);

        private static LoggingModule Logging()
        {
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            return logging;
        }

        /// <summary>
        /// Settings that point at the stub.
        /// </summary>
        /// <param name="enabled">Whether pricing is on.</param>
        /// <param name="history">Whether history reads are on.</param>
        /// <returns>The settings.</returns>
        public static WeathertopSettings StubSettings(bool enabled, bool history = false)
        {
            WeathertopSettings settings = new WeathertopSettings();
            settings.Enabled = enabled;
            settings.HistoryEnabled = history;
            settings.BaseUrl = StubUrl;
            return settings;
        }

        /// <summary>
        /// A legacy-shaped usage record.
        /// </summary>
        /// <param name="model">Model.</param>
        /// <param name="input">Inclusive input tokens.</param>
        /// <param name="output">Output tokens.</param>
        /// <param name="cached">Cached input tokens.</param>
        /// <param name="created">Record time.</param>
        /// <param name="runtime">Runtime.</param>
        /// <returns>The record.</returns>
        public static TokenUsageRecord Record(string model, long input, long output, long cached, DateTime created, string runtime = "ClaudeCode")
        {
            TokenUsageRecord record = new TokenUsageRecord();
            record.Model = model;
            record.Runtime = runtime;
            record.Source = "mission";
            record.InputTokens = input;
            record.OutputTokens = output;
            record.CachedTokens = cached;
            record.TotalTokens = input + output;
            record.CreatedUtc = created;
            return record;
        }

        private static async Task<PricingCatalog> CatalogAsync()
        {
            using (StubWeathertopHandler stub = new StubWeathertopHandler())
            using (WeathertopClient client = new WeathertopClient(StubUrl, 15, stub))
            {
                WeathertopRateCardList rates = await client.GetRatesAsync().ConfigureAwait(false);
                return PricingCatalog.FromRates(rates, DateTime.UtcNow);
            }
        }

        private void AssertMatch(PricingCatalog catalog, string provider, string model, string expected, PricingModelMatchRuleEnum rule)
        {
            PricingModelEntry? entry = catalog.Find(provider, model, out PricingModelMatch? match);
            AssertNotNull(entry, "a rate card for " + model);
            AssertEqual(expected, entry!.Model, "matched model for " + model);
            AssertEqual(rule, match!.Rule, "match rule for " + model);
        }

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("Weathertop pricing is off by default and its settings are bounded", () =>
            {
                ArmadaSettings armada = new ArmadaSettings();
                AssertFalse(armada.Weathertop.Enabled, "pricing is opt-in");
                AssertFalse(armada.Weathertop.HistoryEnabled, "history reads are opt-in");
                AssertEqual(WeathertopSettings.DefaultBaseUrl, armada.Weathertop.BaseUrl);
                AssertEqual(60, armada.Weathertop.RefreshIntervalMinutes);
                AssertEqual(15, armada.Weathertop.RequestTimeoutSeconds);
                armada.Weathertop = null!;
                AssertNotNull(armada.Weathertop, "a null section restores the defaults");

                WeathertopSettings settings = new WeathertopSettings();
                settings.BaseUrl = " http://rates.example:8000/ ";
                AssertEqual("http://rates.example:8000", settings.BaseUrl, "trimmed, trailing slash removed");
                settings.BaseUrl = "";
                AssertEqual(WeathertopSettings.DefaultBaseUrl, settings.BaseUrl, "blank restores the default");
                foreach (string bad in new[] { "ftp://rates.example", "rates.example", "http://rates.example/?q=1", "http://user:pw@rates.example" })
                    AssertThrows<ArgumentException>(() => settings.BaseUrl = bad, "rejected: " + bad);
                settings.RefreshIntervalMinutes = 1;
                AssertEqual(5, settings.RefreshIntervalMinutes);
                settings.RefreshIntervalMinutes = 999999;
                AssertEqual(10080, settings.RefreshIntervalMinutes);
                settings.RequestTimeoutSeconds = 0;
                AssertEqual(1, settings.RequestTimeoutSeconds);
                settings.RequestTimeoutSeconds = 500;
                AssertEqual(120, settings.RequestTimeoutSeconds);

                WeathertopSettings copy = new WeathertopSettings();
                copy.CopyFrom(StubSettings(true, true));
                AssertTrue(copy.Enabled && copy.HistoryEnabled);
                AssertEqual(StubUrl, copy.BaseUrl);
            });

            await RunTest("Disabled pricing makes no request and prices nothing", async () =>
            {
                StubWeathertopHandler stub = new StubWeathertopHandler();
                using (WeathertopPricingService service = new WeathertopPricingService(StubSettings(false, true), Logging(), stub))
                {
                    UsagePricingStatus status = await service.RefreshNowAsync();
                    AssertEqual("Disabled", status.State);
                    AssertFalse(status.Enabled);
                    AssertEqual(0, status.ModelCount);
                    TokenUsageRecord record = Record("claude-opus-5-5", 1000, 10, 0, _November);
                    await service.PrepareAsync(new List<TokenUsageRecord> { record });
                    AssertEqual("PricingDisabled", service.Estimate(record).UnpricedReason);

                    UsageCostEstimateResult result = service.BuildEstimate(new List<TokenUsageRecord> { record }, null, null);
                    AssertNull(result.EstimatedCost, "no cost while disabled");
                    AssertEqual(1, result.UnpricedRecordCount);
                    AssertEqual(UsagePricingStatus.ApiEquivalentBasis, result.Basis);
                    AssertEqual(0, stub.RequestCount, "disabled makes no outbound request");
                }
            });

            await RunTest("Enabled refresh reads the public rate card with a GET and no body", async () =>
            {
                StubWeathertopHandler stub = new StubWeathertopHandler();
                using (WeathertopPricingService service = new WeathertopPricingService(StubSettings(true), Logging(), stub))
                {
                    UsagePricingStatus status = await service.RefreshNowAsync();
                    AssertEqual("Ready", status.State);
                    AssertEqual(6, status.ModelCount);
                    AssertEqual(2, status.ProviderCount);
                    AssertEqual("2026-11-28", status.AsOf);
                    AssertEqual(UsagePricingStatus.ApiEquivalentBasis, status.Basis);
                    AssertContains("not what a subscription account was billed", status.Disclaimer);

                    TokenUsageRecord record = Record("claude-opus-5-5", 1000000, 0, 0, _November);
                    await service.PrepareAsync(new List<TokenUsageRecord> { record });
                    AssertEqual(4m, service.Estimate(record).EstimatedCost);

                    AssertEqual(1, stub.RequestCount, "one rate read, no history while history is off");
                    foreach (string request in stub.Requests)
                        AssertStartsWith("GET " + StubUrl + "/v1/rates", request, "GET of the rate card only");
                    AssertEqual(0, stub.RequestsWithBody, "no request carries usage or any other body");
                }
            });

            await RunTest("Model ids match rate cards exactly, normalized, by alias or by prefix", async () =>
            {
                PricingCatalog catalog = await CatalogAsync();
                AssertMatch(catalog, "anthropic", "claude-sonnet-4-5", "claude-sonnet-4-5", PricingModelMatchRuleEnum.Exact);
                AssertMatch(catalog, "anthropic", "Claude-Sonnet-4-5", "claude-sonnet-4-5", PricingModelMatchRuleEnum.Exact);
                AssertMatch(catalog, "anthropic", "claude-sonnet-4-5-20250929", "claude-sonnet-4-5", PricingModelMatchRuleEnum.Normalized);
                AssertMatch(catalog, "anthropic", "claude-opus-5-5[1m]", "claude-opus-5-5", PricingModelMatchRuleEnum.Normalized);
                AssertMatch(catalog, "anthropic", "anthropic/claude-sonnet-4-5", "claude-sonnet-4-5", PricingModelMatchRuleEnum.Normalized);
                AssertMatch(catalog, "anthropic", "claude-sonnet-4.5", "claude-sonnet-4-5", PricingModelMatchRuleEnum.Normalized);
                AssertMatch(catalog, "anthropic", "opus", "claude-opus-5-5", PricingModelMatchRuleEnum.Alias);
                AssertMatch(catalog, "anthropic", "sonnet", "claude-sonnet-4-5", PricingModelMatchRuleEnum.Alias);
                AssertMatch(catalog, "openai", "gpt-5-codex", "gpt-5", PricingModelMatchRuleEnum.Prefix);
                AssertNull(catalog.Find("openai", "gpt-5-codex-mini", out PricingModelMatch? _), "a price-tier suffix is never priced as the base model");
                AssertNull(catalog.Find("anthropic", "haiku", out PricingModelMatch? _), "an alias with no current family model is unpriced");
                AssertNull(catalog.Find("anthropic", "mystery-model", out PricingModelMatch? _));
                AssertNull(catalog.Find("xai", "grok-4", out PricingModelMatch? _), "a provider not in the catalog");
            });

            await RunTest("The provider is resolved from the model family, then from the runtime", () =>
            {
                HashSet<string> known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "anthropic", "openai", "google" };
                AssertEqual("anthropic", PricingProviderResolver.Resolve(null, "opus", known));
                AssertEqual("anthropic", PricingProviderResolver.Resolve("Codex", "claude-sonnet-4-5", known), "the model family wins over the runtime");
                AssertEqual("openai", PricingProviderResolver.Resolve(null, "o3", known));
                AssertEqual("google", PricingProviderResolver.Resolve(null, "gemini-2.5-pro", known));
                AssertEqual("openai", PricingProviderResolver.Resolve("Codex", null, known), "runtime fallback");
                AssertEqual("google", PricingProviderResolver.Resolve("Antigravity", "", known), "Antigravity resolves to Google");
                AssertNull(PricingProviderResolver.Resolve("Mux", "qwen3:32b", known), "a local model tag is never priced");
                AssertNull(PricingProviderResolver.Resolve("Mux", "gpt-oss:120b", known), "a local tag with a cloud family name");
                AssertNull(PricingProviderResolver.Resolve(null, "mistral-large", known));
                AssertNull(PricingProviderResolver.Resolve(null, "grok-4", known), "a family whose provider is not in the catalog");
            });

            await RunTest("Token buckets are priced at their own dimensions in decimal", async () =>
            {
                PricingCatalog catalog = await CatalogAsync();
                PricingRateVersion sonnet = catalog.Find("anthropic", "claude-sonnet-4-5", out PricingModelMatch? _)!.Current;
                decimal? cost = TokenCostCalculator.Calculate(600000, 400000, 0, 100000, sonnet, out string? reason);
                AssertNull(reason);
                AssertEqual(3.42m, cost, "600k x 3/M + 400k x 0.30/M + 100k x 15/M");
                AssertEqual(3.75m, TokenCostCalculator.Calculate(0, 0, 1000000, 0, sonnet, out string? _), "cache writes at their own rate");
                AssertEqual(0.000066m, TokenCostCalculator.Calculate(7, 0, 0, 3, sonnet, out string? _), "small counts stay exact");

                PricingRateVersion gpt5 = catalog.Find("openai", "gpt-5", out PricingModelMatch? _)!.Current;
                AssertEqual(1.25m, TokenCostCalculator.Calculate(0, 1000000, 0, 0, gpt5, out string? _), "no cache-read price bills reads at the input rate");
                AssertEqual(1.25m, TokenCostCalculator.Calculate(0, 0, 1000000, 0, gpt5, out string? _), "no cache-write price bills writes at the input rate");

                PricingRateVersion noOutput = catalog.Find("openai", "gpt-5.5", out PricingModelMatch? _)!.Current;
                AssertNull(TokenCostCalculator.Calculate(10, 0, 0, 5, noOutput, out string? missing));
                AssertEqual("MissingOutputPrice", missing);
                AssertEqual(0.00005m, TokenCostCalculator.Calculate(10, 0, 0, 0, noOutput, out string? _));
            });

            await RunTest("History is read only when enabled, and older records stay unpriced without it", async () =>
            {
                StubWeathertopHandler stub = new StubWeathertopHandler();
                WeathertopSettings settings = StubSettings(true, false);
                using (WeathertopPricingService service = new WeathertopPricingService(settings, Logging(), stub))
                {
                    await service.RefreshNowAsync();
                    TokenUsageRecord old = Record("claude-sonnet-4-5", 1000000, 0, 0, _October);
                    TokenUsageRecord current = Record("claude-sonnet-4-5-20250929", 1000000, 0, 0, _November);

                    await service.PrepareAsync(new List<TokenUsageRecord> { old, current });
                    AssertEqual(1, stub.RequestCount, "no history request while history is off");
                    RecordCostEstimate gated = service.Estimate(old);
                    AssertNull(gated.EstimatedCost, "never priced at today's rate");
                    AssertEqual("HistoryDisabled", gated.UnpricedReason);
                    AssertEqual(3m, service.Estimate(current).EstimatedCost, "the current rate still prices current records");

                    settings.HistoryEnabled = true;
                    service.Reconfigure();
                    AssertEqual("NoRateForDate", service.Estimate(old).UnpricedReason, "history on but not fetched yet");
                    await service.PrepareAsync(new List<TokenUsageRecord> { old, current });
                    AssertEqual(6m, service.Estimate(old).EstimatedCost, "October is priced at the superseded rate");
                    AssertEqual(1, service.Status().HistoryModelCount);
                    int requests = stub.RequestCount;
                    await service.PrepareAsync(new List<TokenUsageRecord> { old });
                    AssertEqual(requests, stub.RequestCount, "history is cached");
                    AssertEqual(3m, service.Estimate(Record("claude-sonnet-4-5", 1000000, 0, 0, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc))).EstimatedCost,
                        "effective_from is inclusive and effective_to exclusive");

                    settings.HistoryEnabled = false;
                    service.Reconfigure();
                    AssertEqual(0, service.Status().HistoryModelCount, "turning history off drops the fetched history");
                    AssertEqual("HistoryDisabled", service.Estimate(old).UnpricedReason);

                    foreach (string request in stub.Requests) AssertStartsWith("GET " + StubUrl + "/v1/", request, "GET reads of the rate API only");
                    AssertEqual(0, stub.RequestsWithBody);
                }
            });

            await RunTest("A failed refresh keeps the last good rates and reports them stale", async () =>
            {
                StubWeathertopHandler stub = new StubWeathertopHandler();
                stub.Fail = true;
                using (WeathertopPricingService service = new WeathertopPricingService(StubSettings(true), Logging(), stub))
                {
                    UsagePricingStatus failed = await service.RefreshNowAsync();
                    AssertEqual("Error", failed.State);
                    AssertNotNull(failed.LastError);
                    AssertEqual("CatalogUnavailable", service.Estimate(Record("claude-opus-5-5", 10, 0, 0, _November)).UnpricedReason);

                    stub.Fail = false;
                    UsagePricingStatus ready = await service.RefreshNowAsync();
                    AssertEqual("Ready", ready.State);
                    DateTime? success = ready.LastSuccessUtc;

                    stub.Fail = true;
                    UsagePricingStatus stale = await service.RefreshNowAsync();
                    AssertEqual("Stale", stale.State);
                    AssertContains("503", stale.LastError ?? String.Empty);
                    AssertEqual(6, stale.ModelCount, "the catalog is kept");
                    AssertEqual(success, stale.LastSuccessUtc);
                    AssertEqual(4m, service.Estimate(Record("claude-opus-5-5", 1000000, 0, 0, _November)).EstimatedCost, "the kept rates still price usage");
                }
            });

            await RunTest("An estimate totals priced records, names unpriced reasons and uses the recorded buckets", async () =>
            {
                StubWeathertopHandler stub = new StubWeathertopHandler();
                using (WeathertopPricingService service = new WeathertopPricingService(StubSettings(true), Logging(), stub))
                {
                    await service.RefreshNowAsync();
                    TokenUsageRecord legacy = Record("claude-opus-5-5", 1000000, 0, 500000, _November);
                    TokenUsageRecord buckets = Record("claude-sonnet-4-5", 0, 0, 0, _November);
                    buckets.UncachedInputTokens = 1000000;
                    buckets.CacheReadInputTokens = 0;
                    buckets.CacheWriteInputTokens = 1000000;
                    TokenUsageRecord unknown = Record("mystery-model", 10, 0, 0, _November);
                    TokenUsageRecord local = Record("qwen3:32b", 10, 0, 0, _November, "Mux");

                    AssertEqual(2.1m, service.Estimate(legacy).EstimatedCost, "legacy cached tokens are cache reads: 500k x 4/M + 500k x 0.20/M");
                    AssertEqual(6.75m, service.Estimate(buckets).EstimatedCost, "separate buckets: 1M x 3/M + 1M x 3.75/M");

                    UsageCostEstimateResult result = service.BuildEstimate(new List<TokenUsageRecord> { legacy, buckets, unknown, local }, _October, _November);
                    AssertEqual(4, result.RecordCount);
                    AssertEqual(2, result.PricedRecordCount);
                    AssertEqual(2, result.UnpricedRecordCount);
                    AssertTrue(result.Partial);
                    AssertEqual(8.85m, result.EstimatedCost);
                    AssertEqual(1, result.UnpricedReasons["UnknownModel"]);
                    AssertEqual(1, result.UnpricedReasons["UnknownProvider"]);
                    AssertEqual("claude-sonnet-4-5", result.ByModel[0].Model, "the most expensive model is first");
                    AssertEqual("USD", result.Currency);
                    AssertEqual((DateTime?)_October, result.FromUtc);
                    AssertEqual(UsagePricingStatus.ApiEquivalentDisclaimer, result.Disclaimer);
                }
            });
        }
    }
}
