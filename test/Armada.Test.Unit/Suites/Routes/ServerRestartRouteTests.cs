namespace Armada.Test.Unit.Suites.Routes
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Net.Sockets;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Data.Sqlite;
    using SyslogLogging;
    using WatsonWebserver;
    using WatsonWebserver.Core;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Helm.Commands;
    using Armada.Server.Routes;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;

    /// <summary>
    /// HTTP tests for the in-place restart route (POST /api/v1/server/restart) registered by
    /// <see cref="StatusRoutes"/>, and its shutdown sibling. Covers: the auth guard honours
    /// RequireAuthForShutdown, the route returns "restarting", and it triggers the stop callback.
    /// Production runs under a container restart policy, so the graceful stop the callback performs is
    /// the restart; there is no separate relaunch to assert here. Also covers the doctor checks the same routes serve
    /// (GET /api/v1/doctor): a server database is queried before it reports Pass, and Smart Routing persona entries
    /// that match no captain warn; and the CLI doctor's database probe and summary line.
    /// </summary>
    public class ServerRestartRouteTests : TestSuite
    {
        /// <summary>Suite name.</summary>
        public override string Name => "Server Restart Route";

        /// <summary>Run all tests.</summary>
        protected override async Task RunTestsAsync()
        {
            await RunTest("Restart_RequiresAuth_WhenRequireAuthForShutdown", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ArmadaSettings settings = new ArmadaSettings();
                    settings.RequireAuthForShutdown = true;
                    using (StatusRouteHost host = StatusRouteHost.Start(testDb, settings, () => { }))
                    {
                        HttpResponseMessage response = await host.Client.PostAsync("/api/v1/server/restart", null).ConfigureAwait(false);
                        AssertEqual(HttpStatusCode.Unauthorized, response.StatusCode, "Unauthenticated restart must be rejected with 401");
                    }
                }
            });

            await RunTest("ShutdownRoutes_RequireAuthUnderDefaultSettings", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ArmadaSettings settings = new ArmadaSettings();
                    AssertTrue(settings.RequireAuthForShutdown, "Shutdown requires authentication unless a deployment turns it off");
                    bool stopped = false;
                    using (StatusRouteHost host = StatusRouteHost.Start(testDb, settings, () => stopped = true))
                    {
                        HttpResponseMessage stop = await host.Client.PostAsync("/api/v1/server/stop", null).ConfigureAwait(false);
                        AssertEqual(HttpStatusCode.Unauthorized, stop.StatusCode, "An unauthenticated stop must be rejected under default settings");
                        HttpResponseMessage restart = await host.Client.PostAsync("/api/v1/server/restart", null).ConfigureAwait(false);
                        AssertEqual(HttpStatusCode.Unauthorized, restart.StatusCode, "An unauthenticated restart must be rejected under default settings");
                        await Task.Delay(700).ConfigureAwait(false);
                        AssertFalse(stopped, "A rejected request must not stop the server");
                    }
                }
            });

            await RunTest("Restart_ReturnsRestarting_AndTriggersStopCallback", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ArmadaSettings settings = new ArmadaSettings();
                    settings.RequireAuthForShutdown = false;
                    TaskCompletionSource<bool> stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (StatusRouteHost host = StatusRouteHost.Start(testDb, settings, () => stopped.TrySetResult(true)))
                    {
                        HttpResponseMessage response = await host.Client.PostAsync("/api/v1/server/restart", null).ConfigureAwait(false);
                        AssertEqual(HttpStatusCode.OK, response.StatusCode, "Restart must return 200 when auth is not required");
                        string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        AssertContains("restarting", body, "Restart response must report the restarting status");

                        Task completed = await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
                        AssertTrue(completed == stopped.Task, "Restart must trigger the graceful stop callback");
                    }
                }
            });

            await RunTest("Restart_NoAuthResponse_DoesNotReportShuttingDown", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ArmadaSettings settings = new ArmadaSettings();
                    settings.RequireAuthForShutdown = false;
                    using (StatusRouteHost host = StatusRouteHost.Start(testDb, settings, () => { }))
                    {
                        HttpResponseMessage response = await host.Client.PostAsync("/api/v1/server/restart", null).ConfigureAwait(false);
                        string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        AssertFalse(body.Contains("shutting_down", StringComparison.Ordinal), "Restart must not report the shutdown status");
                    }
                }
            });

            await RunTest("Doctor_ServerDatabaseAndPersonaRouting_ReportWhatWasChecked_InTheNameStatusMessageShape", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Captain worker = new Captain("doctor-worker") { Model = "example/standard", Tier = CaptainTierEnum.Standard, State = CaptainStateEnum.Idle };
                    await testDb.Driver.Captains.CreateAsync(worker).ConfigureAwait(false);

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.ApiKey = "doctor-key";
                    settings.Database.Type = DatabaseTypeEnum.Postgresql;
                    settings.Database.Hostname = "db.example.invalid";
                    settings.Database.DatabaseName = "armada";
                    UsageRoutingSettings routing = settings.ModelTier.UsageRouting;
                    routing.Enabled = true;
                    routing.Accounts = new List<UsageAccountSettings> { new UsageAccountSettings { Id = "live-account", CaptainIds = new List<string> { worker.Id } } };
                    routing.PersonaRoutes["Worker"] = new List<UsageRouteSettings>
                    {
                        new UsageRouteSettings { AccountId = "live-account" },
                        new UsageRouteSettings { AccountId = "missing-account" }
                    };

                    using (StatusRouteHost host = StatusRouteHost.Start(testDb, settings, () => { }))
                    {
                        HttpRequestMessage request = new HttpRequestMessage(System.Net.Http.HttpMethod.Get, "/api/v1/doctor");
                        request.Headers.Add("X-Api-Key", "doctor-key");
                        HttpResponseMessage response = await host.Client.SendAsync(request).ConfigureAwait(false);
                        AssertEqual(HttpStatusCode.OK, response.StatusCode);
                        string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        List<Dictionary<string, object?>> rows = JsonSerializer.Deserialize<List<Dictionary<string, object?>>>(body)!;
                        AssertTrue(rows.Count > 0, "the doctor returns its checks");
                        foreach (Dictionary<string, object?> row in rows)
                            AssertEqual("message,name,status", String.Join(",", row.Keys.Select(k => k.ToLowerInvariant()).OrderBy(k => k, StringComparer.Ordinal)), "every doctor row keeps the Name, Status, Message shape");

                        List<DoctorRow> checks = JsonSerializer.Deserialize<List<DoctorRow>>(body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
                        DoctorRow database = checks.Single(c => c.Name == "Database");
                        AssertEqual("Pass", database.Status, "the configured server database answered through the Admiral's driver: " + database.Message);
                        AssertContains("answered a query", database.Message, "Pass names the query, not mere configuration");
                        AssertContains("db.example.invalid:5432 / armada", database.Message, "an unset port reads as the provider default, never :0");

                        DoctorRow routingRow = checks.Single(c => c.Name == "Persona Routing");
                        AssertEqual("Warn", routingRow.Status, routingRow.Message);
                        AssertContains("Worker route 2 (Account missing-account is not configured)", routingRow.Message, "the dead route is named");
                        AssertFalse(routingRow.Message.Contains("Worker route 1", StringComparison.Ordinal), "a route that admits a captain is not reported: " + routingRow.Message);
                    }
                }
            });

            await RunTest("Doctor_NonAdminCaller_SeesNoDatabaseHostDriverErrorOrRoutingNames_OnPassWarnAndFail", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Captain worker = new Captain("doctor-redaction-worker") { Model = "example/standard", Tier = CaptainTierEnum.Standard, State = CaptainStateEnum.Idle };
                    await testDb.Driver.Captains.CreateAsync(worker).ConfigureAwait(false);
                    TenantMetadata tenant = await testDb.Driver.Tenants.CreateAsync(new TenantMetadata("doctor-redaction-" + Guid.NewGuid().ToString("N"))).ConfigureAwait(false);
                    UserMaster user = new UserMaster(tenant.Id, "doctor-redaction-" + Guid.NewGuid().ToString("N") + "@example.invalid", "doctor-test-password");
                    user.IsTenantAdmin = true;
                    user = await testDb.Driver.Users.CreateAsync(user).ConfigureAwait(false);
                    Credential credential = await testDb.Driver.Credentials.CreateAsync(new Credential(tenant.Id, user.Id)).ConfigureAwait(false);

                    ArmadaSettings settings = new ArmadaSettings();
                    settings.ApiKey = "doctor-key";
                    settings.Database.Type = DatabaseTypeEnum.Postgresql;
                    settings.Database.Hostname = "db.example.invalid";
                    settings.Database.DatabaseName = "armada";
                    UsageRoutingSettings routing = settings.ModelTier.UsageRouting;
                    routing.Enabled = true;
                    routing.Accounts = new List<UsageAccountSettings> { new UsageAccountSettings { Id = "live-account", CaptainIds = new List<string> { worker.Id } } };
                    routing.PersonaRoutes["Worker"] = new List<UsageRouteSettings> { new UsageRouteSettings { AccountId = "missing-account" } };

                    using (StatusRouteHost host = StatusRouteHost.Start(testDb, settings, () => { }))
                    {
                        List<DoctorRow> tenantRows = await GetDoctorAsync(host, "Authorization", "Bearer " + credential.BearerToken).ConfigureAwait(false);
                        AssertEqual("Postgresql database answered a query", tenantRows.Single(c => c.Name == "Database").Message, "a non-admin Pass names the provider only");
                        DoctorRow tenantWarn = tenantRows.Single(c => c.Name == "Persona Routing");
                        AssertEqual("Warn", tenantWarn.Status, tenantWarn.Message);
                        AssertEqual("1 persona routing entry matches no captain and is skipped at dispatch", tenantWarn.Message, "a non-admin Warn carries the count only");
                        AssertNoHostOrRoutingDetail(tenantRows);

                        // Break the schema table and the captain table so the database probe and the captain queries throw.
                        using (SqliteConnection conn = new SqliteConnection(testDb.ConnectionString))
                        {
                            await conn.OpenAsync().ConfigureAwait(false);
                            using (SqliteCommand cmd = conn.CreateCommand())
                            {
                                cmd.CommandText = "PRAGMA foreign_keys = OFF; DROP TABLE IF EXISTS schema_migrations; CREATE TABLE schema_migrations (doctor_probe INTEGER); DROP TABLE captains;";
                                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                            }
                        }

                        List<DoctorRow> adminRows = await GetDoctorAsync(host, "X-Api-Key", "doctor-key").ConfigureAwait(false);
                        DoctorRow adminDatabase = adminRows.Single(c => c.Name == "Database");
                        AssertEqual("Fail", adminDatabase.Status, adminDatabase.Message);
                        AssertContains("db.example.invalid:5432 / armada did not answer: ", adminDatabase.Message, "a global admin sees the target and the driver error");
                        DoctorRow adminRouting = adminRows.Single(c => c.Name == "Persona Routing");
                        AssertEqual("Fail", adminRouting.Status, adminRouting.Message);
                        AssertContains("Error checking persona routing: ", adminRouting.Message, "a global admin sees the exception text");

                        List<DoctorRow> tenantFailRows = await GetDoctorAsync(host, "Authorization", "Bearer " + credential.BearerToken).ConfigureAwait(false);
                        DoctorRow tenantDatabase = tenantFailRows.Single(c => c.Name == "Database");
                        AssertEqual("Fail", tenantDatabase.Status, tenantDatabase.Message);
                        AssertEqual("Postgresql database did not answer", tenantDatabase.Message, "a non-admin Fail carries no driver error");
                        DoctorRow tenantRouting = tenantFailRows.Single(c => c.Name == "Persona Routing");
                        AssertEqual("Fail", tenantRouting.Status, tenantRouting.Message);
                        AssertEqual("Error checking persona routing", tenantRouting.Message, "a non-admin Fail carries no exception text");
                        AssertEqual("Error checking captains", tenantFailRows.Single(c => c.Name == "Stalled Captains").Message, "every doctor catch withholds exception text from a non-admin");
                        AssertNoHostOrRoutingDetail(tenantFailRows);
                    }
                }
            });

            await RunTest("DatabaseSettings_EffectivePort_UsesTheProviderDefaultWhenUnset_AndIsNeverSerialized", () =>
            {
                DatabaseSettings db = new DatabaseSettings();
                AssertEqual(0, db.EffectivePort, "SQLite has no server port");
                db.Type = DatabaseTypeEnum.Postgresql;
                AssertEqual(5432, db.EffectivePort);
                db.Type = DatabaseTypeEnum.Mysql;
                AssertEqual(3306, db.EffectivePort);
                db.Type = DatabaseTypeEnum.SqlServer;
                AssertEqual(1433, db.EffectivePort);
                AssertContains("Server=localhost,1433;", db.GetConnectionString(), "the connection string uses the same effective port");
                db.Port = 6543;
                AssertEqual(6543, db.EffectivePort, "a configured port wins");
                db.Type = DatabaseTypeEnum.Postgresql;
                AssertEqual(6543, db.EffectivePort);
                AssertContains("Port=6543;", db.GetConnectionString());

                string json = JsonSerializer.Serialize(db);
                AssertFalse(json.Contains("EffectivePort", StringComparison.OrdinalIgnoreCase), "the derived port is never written to settings: " + json);
                DatabaseSettings roundTrip = JsonSerializer.Deserialize<DatabaseSettings>(json)!;
                AssertEqual(6543, roundTrip.Port);
            });

            await RunTest("PersonaRoutingAudit_NamesRoutesAndModelListEntriesNoEligibleCaptainMatches", () =>
            {
                Captain standard = new Captain("audit-standard") { Model = "example/standard", Tier = CaptainTierEnum.Standard };
                Captain locked = new Captain("audit-judge-only") { Model = "example/judge", Tier = CaptainTierEnum.Standard, AllowedPersonas = "[\"Judge\"]" };
                UsageRoutingSettings policy = new UsageRoutingSettings
                {
                    Enabled = true,
                    Accounts = new List<UsageAccountSettings>
                    {
                        new UsageAccountSettings { Id = "shared", CaptainIds = new List<string> { standard.Id, locked.Id } },
                        new UsageAccountSettings { Id = "judges", CaptainIds = new List<string> { locked.Id } }
                    }
                };
                policy.PersonaRoutes["Worker"] = new List<UsageRouteSettings>
                {
                    new UsageRouteSettings { AccountId = "shared", Models = new List<string> { "example/standard" } },
                    new UsageRouteSettings { AccountId = "shared", Models = new List<string> { "example/typo" } },
                    new UsageRouteSettings { AccountId = "judges" }
                };
                policy.PersonaRoutes["*"] = new List<UsageRouteSettings> { new UsageRouteSettings { AccountId = "judges" } };
                policy.PersonaModels["Worker"] = new PersonaModelSettings { Default = new List<string> { "example/standard", "example/retired" } };
                List<Captain> captains = new List<Captain> { standard, locked };

                List<string> unmatched = PersonaRoutingAudit.FindUnmatched(new ModelTierSettings(), policy, captains);
                AssertEqual(3, unmatched.Count, String.Join(" | ", unmatched));
                AssertEqual("Worker route 2 (Account shared, Models example/typo)", unmatched[0], "a model no captain on the account runs");
                AssertEqual("Worker route 3 (Account judges)", unmatched[1], "an account whose only captain may not serve the persona");
                AssertEqual("Worker default model list (Model example/retired)", unmatched[2], "a dead model-list entry is reported through the model-list health rule");

                AssertEqual(0, PersonaRoutingAudit.FindUnmatched(null, new UsageRoutingSettings(), captains).Count, "no routes and no lists report nothing");
                AssertThrows<ArgumentNullException>(() => PersonaRoutingAudit.FindUnmatched(null, null!, captains));
                return Task.CompletedTask;
            });

            await RunTest("DoctorDatabaseProbe_ReportsAnAnswer_AFailure_AndATimeoutEvenWhenTheDriverIgnoresTheToken", async () =>
            {
                AssertNull(await DoctorDatabaseProbe.ProbeAsync(token => Task.CompletedTask, TimeSpan.FromSeconds(5)).ConfigureAwait(false), "a query that answered reports no failure");
                AssertEqual("connection refused", await DoctorDatabaseProbe.ProbeAsync(
                    token => Task.FromException(new InvalidOperationException("connection refused")), TimeSpan.FromSeconds(5)).ConfigureAwait(false), "a failed query reports why");
                AssertEqual("thrown before start", await DoctorDatabaseProbe.ProbeAsync(
                    token => throw new InvalidOperationException("thrown before start"), TimeSpan.FromSeconds(5)).ConfigureAwait(false), "a query that throws synchronously reports why");

                AssertContains("no response within 0.2 seconds", await DoctorDatabaseProbe.ProbeAsync(
                    token => Task.Delay(Timeout.Infinite, token), TimeSpan.FromMilliseconds(200)).ConfigureAwait(false) ?? String.Empty, "a query that honours the token times out");

                TaskCompletionSource<bool> neverAnswers = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Stopwatch watch = Stopwatch.StartNew();
                string? ignored = await DoctorDatabaseProbe.ProbeAsync(token => neverAnswers.Task, TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
                AssertContains("no response within", ignored ?? String.Empty, "a driver that ignores the token cannot hold the doctor open");
                AssertTrue(watch.Elapsed < TimeSpan.FromSeconds(5), "the probe returned at its timeout, took " + watch.Elapsed);
                neverAnswers.TrySetResult(true);
            });

            await RunTest("HelmDoctor_ServerDatabaseProbe_FailsForADatabaseThatDoesNotAnswer", async () =>
            {
                DatabaseSettings database = new DatabaseSettings();
                database.Type = DatabaseTypeEnum.Postgresql;
                database.Hostname = "127.0.0.1";
                database.Port = ReserveClosedPort();
                database.DatabaseName = "armada";
                database.Username = "armada";
                database.Password = "probe";
                Stopwatch watch = Stopwatch.StartNew();
                string? failure = await DoctorCommand.ProbeServerDatabaseAsync(database, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                AssertNotNull(failure, "a PostgreSQL port nothing listens on must not read as a healthy database");
                AssertTrue(watch.Elapsed < TimeSpan.FromSeconds(10), "the probe is bounded, took " + watch.Elapsed);
            });

            await RunTest("HelmDoctor_Summary_WarningsNeverReadAsAllChecksPassed", () =>
            {
                AssertEqual("All checks passed.", DoctorCommand.SummaryText(0, 0));
                AssertEqual("green", DoctorCommand.SummaryColor(0, 0));
                AssertEqual("No failures, 2 warning(s). See the WARN lines above.", DoctorCommand.SummaryText(0, 2), "warnings with no failure are counted, not hidden");
                AssertEqual("gold1", DoctorCommand.SummaryColor(0, 2));
                AssertEqual("1 issue(s) found. See suggestions above.", DoctorCommand.SummaryText(1, 0));
                AssertEqual("3 issue(s) found and 1 warning(s). See suggestions above.", DoctorCommand.SummaryText(3, 1));
                AssertThrows<ArgumentOutOfRangeException>(() => DoctorCommand.SummaryText(-1, 0));
                AssertThrows<ArgumentOutOfRangeException>(() => DoctorCommand.SummaryText(0, -1));
                return Task.CompletedTask;
            });
        }

        private static int ReserveClosedPort()
        {
            using (TcpListener listener = new TcpListener(IPAddress.Loopback, 0))
            {
                listener.Start();
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                listener.Stop();
                return port;
            }
        }

        private static async Task<List<DoctorRow>> GetDoctorAsync(StatusRouteHost host, string header, string value)
        {
            using (HttpRequestMessage request = new HttpRequestMessage(System.Net.Http.HttpMethod.Get, "/api/v1/doctor"))
            {
                request.Headers.TryAddWithoutValidation(header, value);
                using (HttpResponseMessage response = await host.Client.SendAsync(request).ConfigureAwait(false))
                {
                    string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (response.StatusCode != HttpStatusCode.OK) throw new InvalidOperationException("doctor returned " + (int)response.StatusCode + ": " + body);
                    return JsonSerializer.Deserialize<List<DoctorRow>>(body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
                }
            }
        }

        private void AssertNoHostOrRoutingDetail(List<DoctorRow> rows)
        {
            foreach (DoctorRow row in rows)
            {
                AssertFalse(row.Message.Contains("db.example.invalid", StringComparison.Ordinal), row.Name + " names the database host: " + row.Message);
                AssertFalse(row.Message.Contains(":5432", StringComparison.Ordinal), row.Name + " names the database port: " + row.Message);
                AssertFalse(row.Message.Contains("missing-account", StringComparison.Ordinal), row.Name + " names a routing account: " + row.Message);
                AssertFalse(row.Message.Contains("Worker route", StringComparison.Ordinal), row.Name + " names a persona route: " + row.Message);
                AssertFalse(row.Message.Contains("no such", StringComparison.OrdinalIgnoreCase), row.Name + " carries a driver error: " + row.Message);
                AssertFalse(row.Message.Contains("SQLite Error", StringComparison.OrdinalIgnoreCase), row.Name + " carries a driver error: " + row.Message);
                AssertFalse(row.Message.Contains("/", StringComparison.Ordinal) || row.Message.Contains("\\", StringComparison.Ordinal), row.Name + " carries a host path: " + row.Message);
            }
        }

        private sealed class DoctorRow
        {
            public string Name { get; set; } = String.Empty;
            public string Status { get; set; } = String.Empty;
            public string Message { get; set; } = String.Empty;
        }

        /// <summary>
        /// A loopback webserver with only <see cref="StatusRoutes"/> registered and an <see cref="HttpClient"/>
        /// bound to it.
        /// </summary>
        private sealed class StatusRouteHost : IDisposable
        {
            private readonly Webserver _Server;
            private readonly CancellationTokenSource _Cancellation;

            /// <summary>Client bound to this host.</summary>
            public HttpClient Client { get; }

            private StatusRouteHost(Webserver server, CancellationTokenSource cancellation, HttpClient client)
            {
                _Server = server;
                _Cancellation = cancellation;
                Client = client;
            }

            /// <summary>Start a host serving the status routes.</summary>
            /// <param name="database">Test database.</param>
            /// <param name="settings">Application settings.</param>
            /// <param name="stopCallback">Graceful stop callback the routes invoke.</param>
            /// <returns>The running host.</returns>
            public static StatusRouteHost Start(TestDatabase database, ArmadaSettings settings, Action stopCallback)
            {
                LoggingModule logging = new LoggingModule();
                logging.Settings.EnableConsole = false;
                AuthenticationService authentication = new AuthenticationService(database.Driver, new SessionTokenService(), settings, logging);
                RecordingAdmiral admiral = RecordingAdmiral.Create();
                JsonSerializerOptions jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

                int port = ReservePort();
                WebserverSettings webserverSettings = new WebserverSettings();
                webserverSettings.Hostname = "127.0.0.1";
                webserverSettings.Port = port;
                Webserver server = new Webserver(webserverSettings, async (HttpContextBase ctx) =>
                {
                    ctx.Response.StatusCode = 404;
                    await ctx.Response.Send().ConfigureAwait(false);
                });

                Func<HttpContextBase, Task<AuthContext>> authenticate = ctx => authentication.AuthenticateAsync(
                    ctx.Request.Headers.Get("Authorization"),
                    ctx.Request.Headers.Get("X-Token"),
                    ctx.Request.Headers.Get("X-Api-Key"));
                StatusRoutes routes = new StatusRoutes(database.Driver, settings, admiral.Service, stopCallback, DateTime.UtcNow, jsonOptions, logging);
                routes.Register(server, authenticate, new AuthorizationService());

                CancellationTokenSource cancellation = new CancellationTokenSource();
                server.Start(cancellation.Token);
                HttpClient client = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:" + port + "/"), Timeout = TimeSpan.FromSeconds(10) };
                return new StatusRouteHost(server, cancellation, client);
            }

            /// <summary>Dispose the host.</summary>
            public void Dispose()
            {
                Client.Dispose();
                _Cancellation.Cancel();
                try { _Server.Stop(); }
                catch (Exception exception) { Console.WriteLine("Status route test server stop failed: " + exception.Message); }
                _Server.Dispose();
                _Cancellation.Dispose();
            }

            private static int ReservePort()
            {
                using (TcpListener listener = new TcpListener(IPAddress.Loopback, 0))
                {
                    listener.Start();
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    listener.Stop();
                    return port;
                }
            }
        }
    }
}
