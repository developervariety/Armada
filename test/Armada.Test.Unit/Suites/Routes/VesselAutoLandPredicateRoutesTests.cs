namespace Armada.Test.Unit.Suites.Routes
{
    using System;
    using System.Net.Http;
    using System.Text.Json;
    using Armada.Core;
    using Armada.Core.Models;
    using Armada.Server.Mcp;
    using Armada.Server.Mcp.Tools;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;

    /// <summary>
    /// Tests for the autoLandPredicate field exposed via VesselRoutes (REST) and McpVesselTools (MCP).
    /// Covers: DB round-trip, validation error on bad JSON, partial-update no-clobber semantics, and the refusal of a
    /// partial body on the whole-vessel replacement surfaces (REST PUT and WebSocket update_vessel).
    /// </summary>
    public class VesselAutoLandPredicateRoutesTests : TestSuite
    {
        /// <summary>Suite name.</summary>
        public override string Name => "Vessel AutoLandPredicate Routes";

        /// <summary>Run all tests.</summary>
        protected override async Task RunTestsAsync()
        {
            await RunTest("ValidAutoLandPredicateJson_RoundTripsThroughDatabase", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string predicateJson = "{\"enabled\":true,\"maxFiles\":5}";
                    Vessel vessel = new Vessel("alp-rt-vessel", "https://github.com/test/repo.git");
                    vessel.AutoLandPredicate = predicateJson;
                    Vessel created = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                    AssertNotNull(created.AutoLandPredicate, "AutoLandPredicate should be persisted on create");

                    Vessel? read = await testDb.Driver.Vessels.ReadAsync(created.Id).ConfigureAwait(false);
                    AssertNotNull(read, "Vessel should be readable after create");
                    AssertNotNull(read!.AutoLandPredicate, "AutoLandPredicate should survive DB round-trip");
                    AssertEqual(predicateJson, read.AutoLandPredicate);
                }
            });

            await RunTest("InvalidAutoLandPredicateJson_McpAddVessel_ReturnsErrorMessage", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Fleet fleet = new Fleet("alp-err-fleet");
                    fleet = await testDb.Driver.Fleets.CreateAsync(fleet).ConfigureAwait(false);

                    Func<JsonElement?, Task<object>>? addHandler = null;
                    McpVesselTools.Register(
                        (name, _, _, handler) => { if (name == "armada_add_vessel") addHandler = McpTestCaller.Wrap(handler); },
                        testDb.Driver);

                    AssertNotNull(addHandler, "armada_add_vessel handler must be registered");

                    // autoLandPredicate = 123 (JSON number) cannot be deserialized as AutoLandPredicate
                    JsonElement args = JsonSerializer.SerializeToElement(new
                    {
                        name = "alp-invalid-vessel",
                        repoUrl = "https://github.com/test/repo.git",
                        fleetId = fleet.Id,
                        autoLandPredicate = 123
                    });
                    object result = await addHandler!(args).ConfigureAwait(false);
                    string resultJson = JsonSerializer.Serialize(result);
                    AssertContains("invalid autoLandPredicate JSON", resultJson, "Error response must contain validation message");
                }
            });

            await RunTest("PartialVesselBody_RestPutAndWebSocketUpdate_RefusedNamingMissingFields_VesselUnchanged", async () =>
            {
                using (SurfaceParityHarness harness = await SurfaceParityHarness.StartAsync().ConfigureAwait(false))
                {
                    Vessel original = await harness.Driver.Vessels.CreateAsync(new Vessel("partial-body-vessel", "https://github.com/test/partial-body.git")
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId
                    }).ConfigureAwait(false);
                    string path = "/api/v1/vessels/" + original.Id;

                    SurfaceReply restPartial = await harness.RestAsync(HttpMethod.Put, path, new { JudgeFindingThreshold = 9 }).ConfigureAwait(false);
                    AssertEqual(400, restPartial.Status, "a partial PUT is a client error, not a server failure: " + restPartial);
                    AssertContains("replaces the whole vessel", restPartial.Body);
                    AssertContains("Name, RepoUrl", restPartial.Body, "the refusal names the missing fields");
                    AssertContains("for example JudgeFindingThreshold", restPartial.Body, "the refusal's example names a vessel field: " + restPartial);
                    AssertNotNull(typeof(Vessel).GetProperty("JudgeFindingThreshold"), "the example field the refusal names is a real vessel property");
                    AssertFalse(restPartial.Body.Contains("MaxParallelVoyages", StringComparison.Ordinal), "the refusal names no field this vessel does not have: " + restPartial);
                    AssertFalse(restPartial.Body.Contains("constraint", StringComparison.OrdinalIgnoreCase), "no raw database error: " + restPartial);

                    SurfaceReply restNullBranch = await harness.RestAsync(HttpMethod.Put, path, new
                    {
                        Name = original.Name,
                        RepoUrl = original.RepoUrl,
                        DefaultBranch = (string?)null
                    }).ConfigureAwait(false);
                    AssertEqual(400, restNullBranch.Status, restNullBranch.ToString());
                    AssertContains("DefaultBranch", restNullBranch.Body, "a null default branch is named");

                    SurfaceReply wsPartial = await harness.WebSocketAsync("update_vessel", original.Id, new { JudgeFindingThreshold = 9 }).ConfigureAwait(false);
                    AssertContains("\"command.error\"", wsPartial.Body, "a partial update_vessel is refused: " + wsPartial);
                    AssertContains("\"code\":\"invalid\"", wsPartial.Body, "the refusal carries the invalid-request code: " + wsPartial);
                    AssertContains("Name, RepoUrl", wsPartial.Body, "the refusal names the missing fields");
                    AssertContains("for example JudgeFindingThreshold", wsPartial.Body, "the WebSocket refusal's example names a vessel field: " + wsPartial);

                    SurfaceReply wsNameOnly = await harness.WebSocketAsync("update_vessel", original.Id, new { Name = "renamed-without-repo" }).ConfigureAwait(false);
                    AssertContains("\"command.error\"", wsNameOnly.Body, wsNameOnly.ToString());
                    AssertContains("missing RepoUrl", wsNameOnly.Body, "a body without the repository URL is named");

                    Vessel? stored = await harness.Driver.Vessels.ReadAsync(original.Id).ConfigureAwait(false);
                    AssertNotNull(stored);
                    AssertEqual(original.Name, stored!.Name, "no refused update renamed the vessel");
                    AssertEqual(original.RepoUrl, stored.RepoUrl, "no refused update cleared the repository URL");
                    AssertEqual(original.DefaultBranch, stored.DefaultBranch, "no refused update changed the default branch");
                    AssertEqual(original.JudgeFindingThreshold, stored.JudgeFindingThreshold, "no refused update changed the setting");

                    // The read-modify-write the message describes works on both surfaces.
                    SurfaceReply restWhole = await harness.RestAsync(HttpMethod.Put, path, new
                    {
                        Name = stored.Name,
                        RepoUrl = stored.RepoUrl,
                        DefaultBranch = stored.DefaultBranch,
                        JudgeFindingThreshold = 9
                    }).ConfigureAwait(false);
                    AssertEqual(200, restWhole.Status, restWhole.ToString());
                    AssertEqual(9, (await harness.Driver.Vessels.ReadAsync(original.Id).ConfigureAwait(false))!.JudgeFindingThreshold);
                    SurfaceReply wsWhole = await harness.WebSocketAsync("update_vessel", original.Id, new
                    {
                        Name = stored.Name,
                        RepoUrl = stored.RepoUrl,
                        DefaultBranch = stored.DefaultBranch,
                        JudgeFindingThreshold = 7
                    }).ConfigureAwait(false);
                    AssertContains("\"command.result\"", wsWhole.Body, wsWhole.ToString());
                    AssertEqual(7, (await harness.Driver.Vessels.ReadAsync(original.Id).ConfigureAwait(false))!.JudgeFindingThreshold);
                }
            });

            await RunTest("AbsentAutoLandPredicate_McpUpdateVessel_DoesNotClobberExistingValue", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Fleet fleet = new Fleet("alp-noclobber-fleet");
                    fleet = await testDb.Driver.Fleets.CreateAsync(fleet).ConfigureAwait(false);

                    string originalPredicate = "{\"enabled\":true,\"maxFiles\":10}";
                    Vessel vessel = new Vessel("alp-noclobber-vessel", "https://github.com/test/repo.git");
                    vessel.FleetId = fleet.Id;
                    vessel.AutoLandPredicate = originalPredicate;
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Func<JsonElement?, Task<object>>? updateHandler = null;
                    McpVesselTools.Register(
                        (name, _, _, handler) => { if (name == "armada_update_vessel") updateHandler = McpTestCaller.Wrap(handler); },
                        testDb.Driver);

                    AssertNotNull(updateHandler, "armada_update_vessel handler must be registered");

                    // Update name only -- autoLandPredicate is absent from args
                    JsonElement updateArgs = JsonSerializer.SerializeToElement(new
                    {
                        vesselId = vessel.Id,
                        name = "alp-noclobber-vessel-renamed"
                    });
                    await updateHandler!(updateArgs).ConfigureAwait(false);

                    Vessel? updated = await testDb.Driver.Vessels.ReadAsync(vessel.Id).ConfigureAwait(false);
                    AssertNotNull(updated, "Vessel must exist after update");
                    AssertEqual(
                        originalPredicate,
                        updated!.AutoLandPredicate,
                        "AutoLandPredicate must not be clobbered by a partial update that omits it");
                }
            });
        }
    }
}
