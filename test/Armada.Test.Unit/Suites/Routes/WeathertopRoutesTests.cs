namespace Armada.Test.Unit.Suites.Routes
{
    using System;
    using System.Collections.Generic;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Models;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Services.Pricing;
    using Armada.Server.Mcp;
    using Armada.Server.Mcp.Tools;
    using Armada.Server.Routes;
    using Armada.Test.Common;
    using Armada.Test.Unit.Suites.Services;
    using Armada.Test.Unit.TestHelpers;

    /// <summary>
    /// The Weathertop usage-cost routes and read-only MCP tools: window parsing, caller scoping, the permissions they
    /// reuse, and estimates over seeded usage with pricing on and off.
    /// </summary>
    public sealed class WeathertopRoutesTests : TestSuite
    {
        /// <inheritdoc />
        public override string Name => "Weathertop Routes";

        private sealed class RecordingAuthorization : IAuthorizationService
        {
            public List<string> Asked { get; } = new List<string>();

            public bool Answer { get; set; } = true;

            public bool IsAuthorized(AuthContext ctx, string method, string path)
            {
                Asked.Add(method + " " + path);
                return Answer;
            }

            public void RequireAuth(AuthContext ctx)
            {
            }

            public void RequireAdmin(AuthContext ctx)
            {
            }

            public void RequireTenantAdmin(AuthContext ctx)
            {
            }
        }

        private static readonly DateTime _Now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        private static LoggingModule Logging()
        {
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            return logging;
        }

        private static AuthContext Caller(string tenantId, string userId, bool isAdmin, bool isTenantAdmin)
        {
            AuthContext ctx = new AuthContext();
            ctx.IsAuthenticated = true;
            ctx.TenantId = tenantId;
            ctx.UserId = userId;
            ctx.IsAdmin = isAdmin;
            ctx.IsTenantAdmin = isTenantAdmin;
            return ctx;
        }

        private static TokenUsageRecord Usage(string tenantId, string userId, DateTime created)
        {
            TokenUsageRecord record = WeathertopPricingTests.Record("claude-opus-5-5", 1000000, 0, 0, created);
            record.TenantId = tenantId;
            record.UserId = userId;
            return record;
        }

        private static Func<JsonElement?, Task<object>> Capture(RegisterToolDelegateCapture capture, string toolName)
        {
            if (!capture.Handlers.TryGetValue(toolName, out Func<JsonElement?, Task<object>>? handler))
                throw new InvalidOperationException(toolName + " must be registered");
            return handler;
        }

        private sealed class RegisterToolDelegateCapture
        {
            public Dictionary<string, Func<JsonElement?, Task<object>>> Handlers { get; } = new Dictionary<string, Func<JsonElement?, Task<object>>>(StringComparer.Ordinal);

            public void Register(string name, string description, object schema, Func<JsonElement?, Task<object>> handler)
            {
                Handlers[name] = handler;
            }
        }

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("BuildQuery defaults to the last day and bounds the window", () =>
            {
                TokenUsageQuery defaults = WeathertopRoutes.BuildQuery(null, null, " ", null, null, null, _Now);
                AssertEqual((DateTime?)_Now, defaults.ToUtc);
                AssertEqual((DateTime?)_Now.AddHours(-WeathertopRoutes.DefaultWindowHours), defaults.FromUtc);
                AssertNull(defaults.Model, "a blank filter is no filter");

                TokenUsageQuery explicitWindow = WeathertopRoutes.BuildQuery("2026-11-01T00:00:00Z", "2026-11-02T00:00:00Z", " claude-opus-5-5 ", "ClaudeCode", "vsl_example", "cpt_example", _Now);
                AssertEqual((DateTime?)new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc), explicitWindow.FromUtc);
                AssertEqual(DateTimeKind.Utc, explicitWindow.FromUtc!.Value.Kind);
                AssertEqual("claude-opus-5-5", explicitWindow.Model, "filters are trimmed");
                AssertEqual("vsl_example", explicitWindow.VesselId);
                AssertEqual("cpt_example", explicitWindow.CaptainId);

                AssertThrows<ArgumentException>(() => WeathertopRoutes.BuildQuery("2026-11-03T00:00:00Z", "2026-11-02T00:00:00Z", null, null, null, null, _Now), "from after to");
                AssertThrows<ArgumentException>(() => WeathertopRoutes.BuildQuery("2026-01-01T00:00:00Z", "2026-11-02T00:00:00Z", null, null, null, null, _Now), "longer than the limit");
                AssertThrows<ArgumentException>(() => WeathertopRoutes.BuildQuery("yesterday", null, null, null, null, null, _Now), "not a timestamp");
            });

            await RunTest("ApplyScope limits a non-admin caller to its tenant and itself", () =>
            {
                TokenUsageQuery admin = new TokenUsageQuery();
                WeathertopRoutes.ApplyScope(Caller("ten_a", "usr_a", true, false), admin);
                AssertNull(admin.TenantId, "an admin sees every tenant");

                TokenUsageQuery tenantAdmin = new TokenUsageQuery();
                WeathertopRoutes.ApplyScope(Caller("ten_a", "usr_a", false, true), tenantAdmin);
                AssertEqual("ten_a", tenantAdmin.TenantId);
                AssertNull(tenantAdmin.UserId, "a tenant admin sees the whole tenant");

                TokenUsageQuery user = new TokenUsageQuery();
                user.TenantId = "ten_b";
                WeathertopRoutes.ApplyScope(Caller("ten_a", "usr_a", false, false), user);
                AssertEqual("ten_a", user.TenantId, "a caller cannot widen its tenant");
                AssertEqual("usr_a", user.UserId);
            });

            await RunTest("Reads reuse the usage-summary rule and refresh reuses settings write", () =>
            {
                RecordingAuthorization authz = new RecordingAuthorization();
                AuthContext caller = Caller("ten_a", "usr_a", false, false);
                AssertTrue(WeathertopRoutes.IsPermittedToRead(caller, authz));
                AssertTrue(WeathertopRoutes.IsPermittedToRefresh(caller, authz));
                AssertEqual("GET /api/v1/token-usage/summary", authz.Asked[0]);
                AssertEqual("PUT /api/v1/settings", authz.Asked[1]);

                authz.Answer = false;
                AssertFalse(WeathertopRoutes.IsPermittedToRead(caller, authz));
                AssertFalse(WeathertopRoutes.IsPermittedToRefresh(caller, authz));

                authz.Answer = true;
                AuthContext anonymous = new AuthContext();
                int asked = authz.Asked.Count;
                AssertFalse(WeathertopRoutes.IsPermittedToRead(anonymous, authz), "an unauthenticated caller is refused");
                AssertFalse(WeathertopRoutes.IsPermittedToRefresh(null, authz));
                AssertFalse(WeathertopRoutes.IsPermittedToRead(caller, null));
                AssertEqual(asked, authz.Asked.Count, "the refusals never reach the rule table");
            });

            await RunTest("An estimate prices only the caller's usage and is empty while pricing is off", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    DateTime recent = DateTime.UtcNow.AddHours(-1);
                    await testDb.Driver.TokenUsage.CreateAsync(Usage("ten_a", "usr_a", recent));
                    await testDb.Driver.TokenUsage.CreateAsync(Usage("ten_b", "usr_b", recent));
                    TokenUsageQuery window = WeathertopRoutes.BuildQuery(null, null, null, null, null, null, DateTime.UtcNow);

                    WeathertopPricingTests.StubWeathertopHandler offStub = new WeathertopPricingTests.StubWeathertopHandler();
                    using (WeathertopPricingService off = new WeathertopPricingService(WeathertopPricingTests.StubSettings(false), Logging(), offStub))
                    {
                        UsageCostEstimateResult disabled = await new WeathertopRoutes(off, testDb.Driver).EstimateAsync(Caller("ten_a", "usr_a", true, false), window);
                        AssertNull(disabled.EstimatedCost, "no cost while disabled");
                        AssertEqual(0, disabled.RecordCount, "usage is not read while disabled");
                        AssertEqual("Disabled", disabled.Pricing.State);
                        AssertEqual(0, offStub.RequestCount);
                    }

                    WeathertopPricingTests.StubWeathertopHandler stub = new WeathertopPricingTests.StubWeathertopHandler();
                    using (WeathertopPricingService on = new WeathertopPricingService(WeathertopPricingTests.StubSettings(true), Logging(), stub))
                    {
                        await on.RefreshNowAsync();
                        WeathertopRoutes routes = new WeathertopRoutes(on, testDb.Driver);

                        UsageCostEstimateResult all = await routes.EstimateAsync(Caller("ten_a", "usr_a", true, false),
                            WeathertopRoutes.BuildQuery(null, null, null, null, null, null, DateTime.UtcNow));
                        AssertEqual(2, all.RecordCount, "an admin estimate covers every tenant");
                        AssertEqual(8m, all.EstimatedCost);

                        UsageCostEstimateResult own = await routes.EstimateAsync(Caller("ten_a", "usr_a", false, false),
                            WeathertopRoutes.BuildQuery(null, null, null, null, null, null, DateTime.UtcNow));
                        AssertEqual(1, own.RecordCount, "a member sees only its own usage");
                        AssertEqual(4m, own.EstimatedCost);
                        AssertEqual(UsagePricingStatus.ApiEquivalentBasis, own.Basis);
                        AssertEqual(1, stub.RequestCount, "estimates make no request beyond the rate card");
                    }
                }
            });

            await RunTest("The MCP tools report status and estimate usage read-only", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    await testDb.Driver.TokenUsage.CreateAsync(Usage("ten_a", "usr_a", DateTime.UtcNow.AddHours(-1)));
                    await testDb.Driver.TokenUsage.CreateAsync(Usage("ten_b", "usr_b", DateTime.UtcNow.AddHours(-1)));
                    WeathertopPricingTests.StubWeathertopHandler stub = new WeathertopPricingTests.StubWeathertopHandler();
                    using (WeathertopPricingService pricing = new WeathertopPricingService(WeathertopPricingTests.StubSettings(true), Logging(), stub))
                    {
                        await pricing.RefreshNowAsync();
                        RegisterToolDelegateCapture capture = new RegisterToolDelegateCapture();
                        McpWeathertopTools.Register(capture.Register, pricing, testDb.Driver);
                        AssertEqual(2, capture.Handlers.Count);

                        Func<JsonElement?, Task<object>> statusTool = Capture(capture, McpWeathertopTools.StatusToolName);
                        Func<JsonElement?, Task<object>> estimateTool = Capture(capture, McpWeathertopTools.EstimateToolName);

                        bool statusDenied = false;
                        try { await statusTool(null); }
                        catch (UnauthorizedAccessException) { statusDenied = true; }
                        AssertTrue(statusDenied, "status refuses calls without an authenticated MCP caller");

                        bool estimateDenied = false;
                        try { await estimateTool(null); }
                        catch (UnauthorizedAccessException) { estimateDenied = true; }
                        AssertTrue(estimateDenied, "estimate refuses calls without an authenticated MCP caller");

                        using (McpCallerContext.Begin(Caller("ten_a", "usr_a", true, false)))
                        {
                            object status = await statusTool(null);
                            AssertTrue(status is UsagePricingStatus, "the status tool returns the pricing status");
                            AssertEqual("Ready", ((UsagePricingStatus)status).State);

                            object adminEstimate = await estimateTool(JsonSerializer.Deserialize<JsonElement>("{\"model\":\"claude-opus-5-5\"}"));
                            AssertTrue(adminEstimate is UsageCostEstimateResult, "an admin caller sees server-wide usage estimates");
                            AssertEqual(2, ((UsageCostEstimateResult)adminEstimate).RecordCount);
                            AssertEqual(8m, ((UsageCostEstimateResult)adminEstimate).EstimatedCost);

                            object refused = await estimateTool(JsonSerializer.Deserialize<JsonElement>("{\"fromUtc\":\"not a date\"}"));
                            AssertContains("fromUtc", JsonSerializer.Serialize(refused), "a bad window is reported, not thrown");

                            object empty = await estimateTool(null);
                            AssertTrue(empty is UsageCostEstimateResult, "no arguments means the default window");
                        }

                        using (McpCallerContext.Begin(Caller("ten_a", "usr_a", false, false)))
                        {
                            object memberEstimate = await estimateTool(null);
                            AssertTrue(memberEstimate is UsageCostEstimateResult, "a member caller estimate succeeds within scope");
                            AssertEqual(1, ((UsageCostEstimateResult)memberEstimate).RecordCount, "member sees only its own record");
                            AssertEqual(4m, ((UsageCostEstimateResult)memberEstimate).EstimatedCost);

                            CancellationTokenSource cts = new CancellationTokenSource();
                            cts.Cancel();
                            bool cancelled = false;
                            using (McpCallerContext.BeginCall(cts.Token))
                            {
                                try { await estimateTool(null); }
                                catch (OperationCanceledException) { cancelled = true; }
                            }
                            AssertTrue(cancelled, "pre-cancelled McpCallerContext.CallToken propagates cancellation");
                        }

                        AssertEqual(1, stub.RequestCount, "the tools never send usage out");
                    }
                }
            });
        }
    }
}
