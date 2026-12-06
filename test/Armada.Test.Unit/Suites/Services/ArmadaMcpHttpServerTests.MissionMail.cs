namespace Armada.Test.Unit.Suites.Services
{
    using System.Reflection;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Runtimes;
    using Armada.Server;
    using Armada.Server.Mcp;
    using Armada.Server.Mcp.Tools;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using SyslogLogging;
    using System.Net.Http;
    using System.Text.Json;

    public partial class ArmadaMcpHttpServerTests
    {
        private async Task RunMissionMailTestsAsync()
        {
            foreach (AgentRuntimeEnum runtime in new[] { AgentRuntimeEnum.Cursor, AgentRuntimeEnum.OpenCode, AgentRuntimeEnum.ApiEndpoint, AgentRuntimeEnum.Custom })
            {
                await RunTest(runtime + (runtime == AgentRuntimeEnum.ApiEndpoint || runtime == AgentRuntimeEnum.Custom
                    ? " has no HTTP MCP mailbox and returns an honest next-launch notice"
                    : " actual MCP turn offers unread mail and explicit launch-scoped acknowledgement"), async () =>
                {
                    using (TestDatabase database = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        string directory = Path.Combine(Path.GetTempPath(), "armada_mail_" + Guid.NewGuid().ToString("N"));
                        try
                        {
                            LoggingModule logging = new LoggingModule();
                            bool supportsMcp = runtime == AgentRuntimeEnum.Cursor || runtime == AgentRuntimeEnum.OpenCode;
                            string tenantId = Constants.DefaultTenantId; string missionOwnerId = Constants.DefaultUserId; string captainCreatorId = Constants.DefaultUserId;
                            if (supportsMcp)
                            {
                                TenantMetadata tenant = await database.Driver.Tenants.CreateAsync(new TenantMetadata("Mail owner tenant")).ConfigureAwait(false);
                                UserMaster missionOwner = await database.Driver.Users.CreateAsync(new UserMaster(tenant.Id, "mail-owner@example.test", "fixture")).ConfigureAwait(false);
                                UserMaster captainCreator = await database.Driver.Users.CreateAsync(new UserMaster(tenant.Id, "mail-admin@example.test", "fixture") { IsAdmin = true }).ConfigureAwait(false);
                                tenantId = tenant.Id; missionOwnerId = missionOwner.Id; captainCreatorId = captainCreator.Id;
                            }

                            int port = GetAvailablePort();
                            ArmadaSettings settings = new ArmadaSettings { LogDirectory = directory, SeedDockRuntimeMcpConfig = true, McpPort = port };
                            SessionTokenService tokens = new SessionTokenService();
                            AuthenticationService authentication = new AuthenticationService(database.Driver, tokens, settings, logging);
                            Vessel vessel = await database.Driver.Vessels.CreateAsync(new Vessel("Mail fixture", "https://example.invalid/mail.git")
                                { TenantId = tenantId, UserId = missionOwnerId }).ConfigureAwait(false);
                            Dock dock = await database.Driver.Docks.CreateAsync(new Dock(vessel.Id)
                                { TenantId = tenantId, UserId = missionOwnerId, WorktreePath = directory }).ConfigureAwait(false);
                            Captain captain = await database.Driver.Captains.CreateAsync(new Captain("mail-" + runtime, runtime)
                                { TenantId = tenantId, UserId = captainCreatorId }).ConfigureAwait(false);
                            Voyage voyage = await database.Driver.Voyages.CreateAsync(new Voyage("Mail owner voyage")
                                { TenantId = tenantId, UserId = missionOwnerId }).ConfigureAwait(false);
                            Mission mission = await database.Driver.Missions.CreateAsync(new Mission("Mail fixture")
                                { TenantId = runtime == AgentRuntimeEnum.OpenCode ? null : tenantId, UserId = runtime == AgentRuntimeEnum.OpenCode ? null : missionOwnerId,
                                  VoyageId = voyage.Id, VesselId = vessel.Id, CaptainId = captain.Id, DockId = dock.Id, Status = MissionStatusEnum.Assigned }).ConfigureAwait(false);
                            captain.CurrentMissionId = mission.Id; captain.CurrentDockId = dock.Id;
                            await database.Driver.Captains.UpdateAsync(captain).ConfigureAwait(false);
                            AgentLifecycleHandler lifecycle = new AgentLifecycleHandler(logging, database.Driver, settings,
                                new AgentRuntimeFactory(logging), RecordingAdmiral.Create().Service, new MessageTemplateService(logging), null, null,
                                (a, b, c, d, e, f, g, h) => Task.CompletedTask, sessionTokens: tokens);
                            CaptainLaunchIsolationPlan? plan = await lifecycle.PrepareCaptainLaunchIsolationAsync(captain, mission, dock).ConfigureAwait(false);
                            if (supportsMcp) AssertNotNull(plan);
                            string credential = supportsMcp ? plan!.EnvironmentOverrides[McpLaunchCredential.EnvironmentVariable] : String.Empty;
                            DateTime started = DateTime.UtcNow;
                            mission.Status = MissionStatusEnum.InProgress; mission.StartedUtc = started; mission.ProcessId = 12345; mission.ProcessStartedUtc = started;
                            captain.State = CaptainStateEnum.Working; captain.ProcessId = 12345; captain.ProcessStartedUtc = started;
                            await database.Driver.Missions.UpdateAsync(mission).ConfigureAwait(false);
                            await database.Driver.Captains.UpdateAsync(captain).ConfigureAwait(false);
                            Signal mail = await database.Driver.Signals.CreateAsync(new Signal(SignalTypeEnum.Mail, "Please inspect the exact error before continuing.")
                                { TenantId = tenantId, UserId = missionOwnerId, ToCaptainId = captain.Id, MissionId = mission.Id }).ConfigureAwait(false);
                            Signal notice = await SignalDelivery.AnnotateAsync(database.Driver, mail).ConfigureAwait(false);
                            if (!supportsMcp)
                            {
                                AssertEqual("stored_until_next_launch", notice.Delivery, "A runtime without an Armada HTTP MCP connection must never promise a tool turn.");
                                AssertFalse((await database.Driver.Signals.ReadAsync(mail.Id).ConfigureAwait(false))!.Read);
                                return;
                            }
                            AssertEqual("pending_next_mcp_tool_turn", notice.Delivery);
                            AssertContains("not delivered or read", notice.DeliveryReason!);
                            List<Signal> excluded = new List<Signal>();
                            foreach (Signal invalid in new[]
                            {
                                new Signal(SignalTypeEnum.Nudge, "Not Mail"),
                                new Signal(SignalTypeEnum.Mail, "   "),
                                new Signal(SignalTypeEnum.Mail, "For a different mission") { MissionId = "msn_other_fixture" },
                                new Signal(SignalTypeEnum.Mail, "Old captain-addressed mail") { CreatedUtc = DateTime.UtcNow.AddHours(-1) }
                            })
                            {
                                invalid.TenantId = tenantId; invalid.UserId = captainCreatorId; invalid.ToCaptainId = captain.Id;
                                if (invalid.Type == SignalTypeEnum.Nudge || String.IsNullOrWhiteSpace(invalid.Payload)) invalid.MissionId = mission.Id;
                                await database.Driver.Signals.CreateAsync(invalid).ConfigureAwait(false);
                                AssertFalse((await SignalDelivery.AnnotateAsync(database.Driver, invalid).ConfigureAwait(false)).Delivery == "pending_next_mcp_tool_turn",
                                    "The sender notice and actual offer must share exact signal eligibility.");
                                excluded.Add(invalid);
                            }
                            string oversizedPayload = new string('x', 8193);
                            Signal oversized = await database.Driver.Signals.CreateAsync(new Signal(SignalTypeEnum.Mail, oversizedPayload)
                                { TenantId = tenantId, UserId = missionOwnerId, ToCaptainId = captain.Id, MissionId = mission.Id }).ConfigureAwait(false);
                            Signal oversizedNotice = await SignalDelivery.AnnotateAsync(database.Driver, oversized).ConfigureAwait(false);
                            AssertEqual("stored_until_next_launch", oversizedNotice.Delivery);
                            AssertContains("mail_delivery_deferred_oversized", oversizedNotice.DeliveryReason!);
                            Mission briefNotice = await SignalDelivery.AnnotateBriefEditAsync(database.Driver, mission).ConfigureAwait(false);
                            AssertEqual("stored_until_next_launch", briefNotice.Delivery, "A brief edit does not falsely promise mid-run application.");
                            await using (ArmadaMcpHttpServer server = new ArmadaMcpHttpServer("127.0.0.1", port)
                            {
                                Authenticator = (credentials, cancellation) => authentication.AuthenticateMcpAsync(credentials.Authorization, credentials.SessionToken, credentials.ApiKey, cancellation),
                                ToolAuthorizer = McpToolAccessPolicy.IsAllowed
                            })
                            {
                                // Reflection keeps this wire regression compilable against the original production owner.
                                typeof(ArmadaMcpHttpServer).GetProperty("MissionMailDatabase")?.SetValue(server, database.Driver);
                                server.RegisterTool("get_persona", "Mail fixture read-only turn", new { type = "object" }, args => Task.FromResult((object)new { status = "original_result" }));
                                McpSignalTools.Register(server.RegisterTool, database.Driver);
                                await server.StartAsync().ConfigureAwait(false);
                                using (HttpClient client = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:" + port) })
                                {
                                    MailRpc offered = await CallMailToolAsync(client, credential, "get_persona", new { }).ConfigureAwait(false);
                                    AssertContains("original_result", String.Join(" ", offered.Result.Content.Select(part => part.Text)));
                                    string offerText = offered.Result.Content.Select(part => part.Text).FirstOrDefault(text => text.Contains("OFFERED, NOT ACKNOWLEDGED", StringComparison.Ordinal)) ?? String.Empty;
                                    AssertTrue(offerText.Length > 0, "A real allowed HTTP tool result must offer running captain mail; baseline retains it unread without an offer.");
                                    MailOfferWire offer = JsonSerializer.Deserialize<MailOfferWire>(offerText.Substring(offerText.IndexOf('{')), MailWireOptions)!;
                                    AssertEqual(mail.Id, offer.Mail.Single().Id);
                                    AssertFalse((await database.Driver.Signals.ReadAsync(mail.Id).ConfigureAwait(false))!.Read, "Offering does not claim the captain read it.");
                                    AssertFalse(String.Join(" ", offered.Result.Content.Select(part => part.Text)).Contains(oversizedPayload, StringComparison.Ordinal), "Oversized Mail is not truncated into an offer.");
                                    AssertContains(oversized.Id, offerText);
                                    foreach (Signal invalid in excluded) AssertFalse(offer.Mail.Any(item => item.Id == invalid.Id));
                                    TenantMetadata foreignTenant = await database.Driver.Tenants.CreateAsync(new TenantMetadata("Foreign mailbox tenant")).ConfigureAwait(false);
                                    UserMaster foreignUser = await database.Driver.Users.CreateAsync(new UserMaster(foreignTenant.Id, "foreign-mail@example.test", "fixture")).ConfigureAwait(false);
                                    AskThread thread = new AskThread { TenantId = tenantId, UserId = missionOwnerId };
                                    await database.Driver.AskThreads.CreateAsync(thread).ConfigureAwait(false);
                                    AskTurn turn = new AskTurn { ThreadId = thread.Id, RequestId = "mail-scope-turn", CaptainId = captain.Id, Content = "Read only my own turn" };
                                    await database.Driver.AskThreads.TryReserveTurnAsync(tenantId, missionOwnerId, turn).ConfigureAwait(false);
                                    AssertTrue(await database.Driver.AskThreads.MarkRunningAsync(tenantId, missionOwnerId, thread.Id, turn.RequestId).ConfigureAwait(false));
                                    string askCredential = tokens.CreateAskTurnToken(tenantId, missionOwnerId, thread.Id, turn.RequestId).Token!;
                                    AssertTrue((await authentication.AuthenticateMcpAsync("Bearer " + askCredential, null, null).ConfigureAwait(false)).IsAuthenticated,
                                        "The Ask negative control uses an actually authenticated persisted Running turn, not an invalid token.");
                                    foreach (string outOfScope in new[]
                                    {
                                        tokens.CreateMissionToken(foreignTenant.Id, foreignUser.Id, mission.Id).Token!,
                                        tokens.CreateMissionToken(tenantId, missionOwnerId, "msn_other_fixture").Token!,
                                        askCredential, tokens.CreateToken(tenantId, captainCreatorId).Token!
                                    })
                                    {
                                        MailHttpReply noOffer = await CallMailRawAsync(client, outOfScope, "get_persona", new { }).ConfigureAwait(false);
                                        AssertFalse(noOffer.Body.Contains("OFFERED, NOT ACKNOWLEDGED", StringComparison.Ordinal));
                                        MailHttpReply noAck = await CallMailRawAsync(client, outOfScope, "armada_acknowledge_mail", new { receiptToken = offer.ReceiptToken }).ConfigureAwait(false);
                                        AssertFalse(noAck.Body.Contains("acknowledgedIds", StringComparison.OrdinalIgnoreCase), "Cross-scope/Ask/operator credentials cannot acknowledge another launch.");
                                        AssertFalse((await database.Driver.Signals.ReadAsync(mail.Id).ConfigureAwait(false))!.Read);
                                    }

                                    MailRpc refused = await CallMailToolAsync(client, credential, "armada_acknowledge_mail", new { receiptToken = "not-offered" }).ConfigureAwait(false);
                                    AssertContains("mail_ack_refused", String.Join(" ", refused.Result.Content.Select(part => part.Text)));
                                    AssertFalse((await database.Driver.Signals.ReadAsync(mail.Id).ConfigureAwait(false))!.Read);
                                    string otherCredential = tokens.CreateMissionToken(tenantId, missionOwnerId, mission.Id).Token!;
                                    MailRpc stale = await CallMailToolAsync(client, otherCredential, "armada_acknowledge_mail", new { receiptToken = offer.ReceiptToken }).ConfigureAwait(false);
                                    AssertContains("mail_ack_current_launch_required", String.Join(" ", stale.Result.Content.Select(part => part.Text)));
                                    AssertFalse((await database.Driver.Signals.ReadAsync(mail.Id).ConfigureAwait(false))!.Read, "Another valid same-mission token cannot borrow this launch's offer.");
                                    MailRpc acknowledged = await CallMailToolAsync(client, credential, "armada_acknowledge_mail", new { receiptToken = offer.ReceiptToken }).ConfigureAwait(false);
                                    AssertContains(mail.Id, String.Join(" ", acknowledged.Result.Content.Select(part => part.Text)));
                                    AssertTrue((await database.Driver.Signals.ReadAsync(mail.Id).ConfigureAwait(false))!.Read);
                                    Signal retainedOversized = (await database.Driver.Signals.ReadAsync(oversized.Id).ConfigureAwait(false))!;
                                    AssertFalse(retainedOversized.Read); AssertEqual(oversizedPayload, retainedOversized.Payload);
                                    foreach (Signal invalid in excluded) AssertFalse((await database.Driver.Signals.ReadAsync(invalid.Id).ConfigureAwait(false))!.Read);

                                    MailRpc duplicate = await CallMailToolAsync(client, credential, "armada_acknowledge_mail", new { receiptToken = offer.ReceiptToken }).ConfigureAwait(false);
                                    AssertContains(mail.Id, String.Join(" ", duplicate.Result.Content.Select(part => part.Text)), "Exact repeated receipt is idempotent.");
                                    Signal later = await database.Driver.Signals.CreateAsync(new Signal(SignalTypeEnum.Mail, "Only the current prepared launch may receive this.")
                                        { TenantId = tenantId, UserId = missionOwnerId, ToCaptainId = captain.Id, MissionId = mission.Id }).ConfigureAwait(false);
                                    mission.ProcessId = 12346; mission.ProcessStartedUtc = started.AddSeconds(1); mission.StartedUtc = started.AddSeconds(1);
                                    captain.ProcessId = 12346; captain.ProcessStartedUtc = started.AddSeconds(1);
                                    await database.Driver.Missions.UpdateAsync(mission).ConfigureAwait(false);
                                    await database.Driver.Captains.UpdateAsync(captain).ConfigureAwait(false);
                                    MailRpc replaced = await CallMailToolAsync(client, credential, "get_persona", new { }).ConfigureAwait(false);
                                    AssertFalse(replaced.Result.Content.Any(part => part.Text.Contains("OFFERED, NOT ACKNOWLEDGED", StringComparison.Ordinal)),
                                        "A replaced process cannot reuse a prior launch's mailbox binding.");
                                    MailRpc replacedAck = await CallMailToolAsync(client, credential, "armada_acknowledge_mail", new { receiptToken = offer.ReceiptToken }).ConfigureAwait(false);
                                    AssertContains("mail_ack_current_launch_required", String.Join(" ", replacedAck.Result.Content.Select(part => part.Text)));
                                    AssertFalse((await database.Driver.Signals.ReadAsync(later.Id).ConfigureAwait(false))!.Read);

                                }
                            }
                        }
                        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
                    }
                }).ConfigureAwait(false);
            }
        }

        private static readonly JsonSerializerOptions MailWireOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        private static async Task<MailRpc> CallMailToolAsync(HttpClient client, string credential, string name, object arguments)
        {
            MailHttpReply reply = await CallMailRawAsync(client, credential, name, arguments).ConfigureAwait(false);
            if (reply.StatusCode < 200 || reply.StatusCode >= 300) throw new InvalidOperationException("Mail fixture HTTP status " + reply.StatusCode + ": " + reply.Body);
            return JsonSerializer.Deserialize<MailRpc>(reply.Json, MailWireOptions)!;
        }

        private static async Task<MailHttpReply> CallMailRawAsync(HttpClient client, string credential, string name, object arguments)
        {
            using (HttpRequestMessage request = CreateRequest("/mcp", 900, "tools/call", new
            {
                name, arguments,
                _meta = new Dictionary<string, object> { ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28", ["io.modelcontextprotocol/clientCapabilities"] = new Dictionary<string, object>() }
            }, apiKey: null))
            {
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", credential);
                request.Headers.Add("MCP-Protocol-Version", "2026-07-28"); request.Headers.Add("Mcp-Method", "tools/call"); request.Headers.Add("Mcp-Name", name);
                using (HttpResponseMessage response = await client.SendAsync(request).ConfigureAwait(false))
                {
                    string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    return new MailHttpReply { StatusCode = (int)response.StatusCode, Body = body,
                        Json = response.IsSuccessStatusCode ? ExtractJsonRpc(body, response.Content.Headers.ContentType?.MediaType) : body };
                }
            }
        }

        private sealed class MailHttpReply { public int StatusCode { get; set; } public string Body { get; set; } = String.Empty; public string Json { get; set; } = String.Empty; }
        private sealed class MailRpc { public MailResult Result { get; set; } = new MailResult(); }
        private sealed class MailResult { public List<MailPart> Content { get; set; } = new List<MailPart>(); }
        private sealed class MailPart { public string Text { get; set; } = String.Empty; }
        private sealed class MailOfferWire { public string ReceiptToken { get; set; } = String.Empty; public List<MailId> Mail { get; set; } = new List<MailId>(); }
        private sealed class MailId { public string Id { get; set; } = String.Empty; }
    }
}
