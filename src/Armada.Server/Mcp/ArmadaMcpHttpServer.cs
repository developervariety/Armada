namespace Armada.Server.Mcp
{
    using System.Globalization;
    using Armada.Core.Database;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;
    using System.Text.RegularExpressions;
    using System.Text.Json.Serialization;
    using Microsoft.AspNetCore.Builder;
    using Microsoft.AspNetCore.Hosting;
    using Microsoft.AspNetCore.Http;
    using Microsoft.Extensions.Primitives;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.Hosting;
    using Microsoft.Extensions.Logging;
    using ModelContextProtocol;
    using ModelContextProtocol.AspNetCore;
    using ModelContextProtocol.Protocol;
    using ModelContextProtocol.Server;
    using Armada.Core.Models;
    using Armada.Core.Services;

    /// <summary>
    /// Hosts Armada's MCP tools over the official MCP C# SDK Streamable HTTP transport.
    /// </summary>
    public sealed class ArmadaMcpHttpServer : IAsyncDisposable
    {
        // Some MCP clients do not follow nextCursor during initial tool discovery. Keep the
        // normal Armada catalog on one page, while retaining pagination for unusually large
        // extension catalogs.
        private const int _PAGE_SIZE = 500;

        private static readonly JsonSerializerOptions _JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly string _Hostname;
        private readonly int _Port;
        private readonly object _Sync = new object();
        private readonly Dictionary<string, ToolRegistration> _Tools =
            new Dictionary<string, ToolRegistration>(StringComparer.Ordinal);

        private WebApplication? _Application;

        /// <summary>
        /// Gets or sets the advertised MCP server name.
        /// </summary>
        public string ServerName { get; set; } = "Armada";

        /// <summary>
        /// Gets or sets the advertised MCP server version.
        /// </summary>
        public string ServerVersion { get; set; } = "1.0.0";

        /// <summary>
        /// Resolves the credentials of every request to an identity. A request whose credentials do
        /// not resolve to an authenticated identity is refused with 401, and so is every request
        /// when no authenticator is set: there is no anonymous or default identity.
        /// </summary>
        public Func<McpRequestCredentials, CancellationToken, Task<AuthContext>>? Authenticator { get; set; } = null;

        /// <summary>
        /// Decides which tools an authenticated caller may list and call. When null, only a global
        /// administrator may use any tool.
        /// </summary>
        public Func<AuthContext, string, bool>? ToolAuthorizer { get; set; } = null;

        /// <summary>
        /// Optional audit sink. It receives each tool outcome and, when required,
        /// a Started record before the handler runs.
        /// </summary>
        public Func<McpToolCallAudit, CancellationToken, Task>? ToolCallAuditSink { get; set; } = null;

        /// <summary>
        /// When true, a durable Started audit must succeed before a tool handler can run.
        /// Outcome audit failures also fail the response. The Started record then shows
        /// that the outcome is incomplete.
        /// </summary>
        public bool RequireToolCallAudit { get; set; } = false;

        /// <summary>Optional mission mailbox owner. Only current launch-bound mission credentials receive offers.</summary>
        public DatabaseDriver? MissionMailDatabase { get; set; }


        /// <summary>
        /// Create an MCP HTTP server.
        /// </summary>
        /// <param name="hostname">Hostname or address to bind.</param>
        /// <param name="port">TCP port to bind.</param>
        public ArmadaMcpHttpServer(string hostname, int port)
        {
            if (String.IsNullOrWhiteSpace(hostname))
                throw new ArgumentNullException(nameof(hostname));
            if (port < 1 || port > 65535)
                throw new ArgumentOutOfRangeException(nameof(port));

            _Hostname = hostname.Trim();
            _Port = port;
        }

        /// <summary>
        /// Register or replace one MCP tool.
        /// </summary>
        public void RegisterTool(
            string name,
            string description,
            object inputSchema,
            Func<JsonElement?, Task<object>> handler)
        {
            if (String.IsNullOrWhiteSpace(name))
                throw new ArgumentNullException(nameof(name));
            if (String.IsNullOrWhiteSpace(description))
                throw new ArgumentNullException(nameof(description));
            if (inputSchema == null)
                throw new ArgumentNullException(nameof(inputSchema));
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));
            if (_Application != null)
                throw new InvalidOperationException("MCP tools cannot be registered after the HTTP server starts.");

            JsonElement schema = inputSchema is JsonElement element
                ? element.Clone()
                : JsonSerializer.SerializeToElement(inputSchema, _JsonOptions);

            // Constructing the official SDK model validates that this is an MCP object schema.
            Tool protocolTool = new Tool
            {
                Name = name.Trim(),
                Description = description.Trim(),
                InputSchema = schema
            };

            lock (_Sync)
            {
                _Tools[protocolTool.Name] = new ToolRegistration(protocolTool, handler);
            }
        }

        /// <summary>
        /// Start the Streamable HTTP server.
        /// </summary>
        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            if (_Application != null)
                throw new InvalidOperationException("The MCP HTTP server is already started.");

            WebApplicationOptions applicationOptions = new WebApplicationOptions
            {
                ApplicationName = typeof(ArmadaMcpHttpServer).Assembly.GetName().Name,
                Args = Array.Empty<string>()
            };
            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(applicationOptions);
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://" + _Hostname + ":" + _Port.ToString(CultureInfo.InvariantCulture));

            builder.Services
                .AddMcpServer(options =>
                {
                    options.ServerInfo = new Implementation
                    {
                        Name = ServerName,
                        Version = ServerVersion
                    };
                })
                .WithHttpTransport(options => options.Stateless = true)
                .WithListToolsHandler(ListToolsAsync)
                .WithCallToolHandler(CallToolAsync);

            WebApplication application = builder.Build();

            // Authenticate before the MCP handler runs, and make the caller available to the tool
            // handler without depending on SDK transport internals.
            application.Use(async (context, next) =>
            {
                AuthContext? caller = await AuthenticateAsync(context).ConfigureAwait(false);
                if (caller == null)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.Headers.WWWAuthenticate = "Bearer realm=\"Armada MCP\"";
                    await context.Response.WriteAsync("Unauthorized").ConfigureAwait(false);
                    return;
                }

                using (McpCallerContext.Begin(caller))
                {
                    await next(context).ConfigureAwait(false);
                }
            });

            application.MapMcp("/mcp");
            application.MapMcp("/rpc");

            await application.StartAsync(cancellationToken).ConfigureAwait(false);
            _Application = application;
        }

        /// <summary>
        /// Stop the Streamable HTTP server.
        /// </summary>
        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            WebApplication? application = _Application;
            _Application = null;
            if (application == null) return;

            await application.StopAsync(cancellationToken).ConfigureAwait(false);
            await application.DisposeAsync().ConfigureAwait(false);
        }

        /// <inheritdoc />
        public ValueTask DisposeAsync()
        {
            return new ValueTask(StopAsync());
        }

        private ValueTask<ListToolsResult> ListToolsAsync(
            RequestContext<ListToolsRequestParams> request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // MCP permits tools/list to omit params. Some clients use that form for
            // initial discovery, so treat a missing parameter object as an empty one.
            int offset = ParseCursor(request.Params?.Cursor);
            AuthContext caller = McpCallerContext.Require();
            List<Tool> tools;
            lock (_Sync)
            {
                // A caller discovers only the tools it may call.
                tools = _Tools.Values
                    .Select(registration => registration.Tool)
                    .Where(tool => IsToolAllowed(caller, tool.Name))
                    .OrderBy(tool => tool.Name, StringComparer.Ordinal)
                    .ToList();
            }

            if (offset > tools.Count)
                throw new McpProtocolException("The tools/list cursor is out of range.", McpErrorCode.InvalidParams);

            List<Tool> page = tools.Skip(offset).Take(_PAGE_SIZE).ToList();
            int nextOffset = offset + page.Count;
            ListToolsResult result = new ListToolsResult
            {
                Tools = page,
                NextCursor = nextOffset < tools.Count
                    ? nextOffset.ToString(CultureInfo.InvariantCulture)
                    : null,
                TimeToLive = TimeSpan.FromMinutes(5),
                CacheScope = CacheScope.Private
            };

            return ValueTask.FromResult(result);
        }

        private async ValueTask<CallToolResult> CallToolAsync(
            RequestContext<CallToolRequestParams> request,
            CancellationToken cancellationToken)
        {
            ToolRegistration? registration;
            lock (_Sync)
            {
                _Tools.TryGetValue(request.Params.Name, out registration);
            }

            if (registration == null)
                throw new McpProtocolException(
                    "Tool not found: " + request.Params.Name,
                    McpErrorCode.InvalidParams);

            // A tool the caller may not use is refused before its arguments are read or its audit
            // is written, so a narrower role cannot probe the operator catalog.
            if (!IsToolAllowed(McpCallerContext.Require(), request.Params.Name))
                throw new McpProtocolException(
                    "The caller may not use tool: " + request.Params.Name,
                    McpErrorCode.InvalidRequest);

            JsonElement? arguments = request.Params.Arguments == null
                ? null
                : JsonSerializer.SerializeToElement(request.Params.Arguments, _JsonOptions);
            arguments = McpToolArgumentNormalizer.Normalize(arguments, registration.Tool.InputSchema);

            if (RequireToolCallAudit)
            {
                try
                {
                    await WriteToolAuditAsync(
                        request.Params.Name,
                        arguments,
                        "Started",
                        false,
                        null,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    throw new McpProtocolException(
                        "The required tool-call audit is unavailable: " + ex.Message,
                        McpErrorCode.InternalError);
                }
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                object result;
                using (McpCallerContext.BeginCall(cancellationToken))
                {
                    result = await registration.Handler(arguments).ConfigureAwait(false);
                }
                CallToolResult toolResult = ConvertToolResult(result, out string? toolError);
                bool toolFailed = toolResult.IsError == true;
                await WriteToolAuditAsync(
                    request.Params.Name,
                    arguments,
                    toolFailed ? "Failed" : "Succeeded",
                    !toolFailed,
                    toolFailed ? toolError : null,
                    cancellationToken).ConfigureAwait(false);
                return await AppendMissionMailAsync(toolResult, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (CollectionLimitExceededException limit)
            {
                object result = McpCollectionLimitError.Create(limit);
                CallToolResult toolResult = ConvertToolResult(result, out string? toolError);
                await WriteToolAuditAsync(
                    request.Params.Name,
                    arguments,
                    "Failed",
                    false,
                    toolError ?? limit.Message,
                    cancellationToken).ConfigureAwait(false);
                return await AppendMissionMailAsync(toolResult, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await WriteToolAuditAsync(
                    request.Params.Name,
                    arguments,
                    "Failed",
                    false,
                    ex.Message,
                    cancellationToken).ConfigureAwait(false);
                throw new McpProtocolException(ex.Message, McpErrorCode.InternalError);
            }
        }

        private async Task<CallToolResult> AppendMissionMailAsync(CallToolResult result, CancellationToken token)
        {
            if (MissionMailDatabase == null) return result;
            string? text = null;
            try
            {
                MissionMailOffer? offer = await MissionToolMailbox.For(MissionMailDatabase)
                    .OfferAsync(McpCallerContext.Require(), token).ConfigureAwait(false);
                if (offer != null)
                    text = "[ARMADA OPERATOR MAIL: OFFERED, NOT ACKNOWLEDGED] Read these messages before continuing. "
                        + "After reading, call armada_acknowledge_mail with receiptToken. Storage or this offer is not a read receipt. "
                        + JsonSerializer.Serialize(offer, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                // Mail failure must not turn a successful mutating tool into an apparent failure and cause a replay.
                text = "[mail_delivery_unavailable] The tool result remains valid. No mail was acknowledged by this offer; immediate steering is not guaranteed.";
            }
            if (text != null)
            {
                List<ContentBlock> content = result.Content == null ? new List<ContentBlock>() : result.Content.ToList();
                content.Add(new TextContentBlock { Text = text });
                result.Content = content;
            }
            return result;
        }

        private async Task<AuthContext?> AuthenticateAsync(HttpContext context)
        {
            Func<McpRequestCredentials, CancellationToken, Task<AuthContext>>? authenticator = Authenticator;
            if (authenticator == null) return null;

            McpRequestCredentials credentials = new McpRequestCredentials
            {
                Authorization = HeaderOrNull(context, "Authorization"),
                SessionToken = HeaderOrNull(context, "X-Token"),
                ApiKey = HeaderOrNull(context, "X-Api-Key")
            };
            if (credentials.IsEmpty) return null;

            AuthContext resolved = await authenticator(credentials, context.RequestAborted).ConfigureAwait(false);
            return resolved != null && resolved.IsAuthenticated ? resolved : null;
        }

        private bool IsToolAllowed(AuthContext caller, string toolName)
        {
            Func<AuthContext, string, bool>? authorizer = ToolAuthorizer;
            if (authorizer == null) return caller.IsAdmin;
            return authorizer(caller, toolName);
        }

        private static string? HeaderOrNull(HttpContext context, string name)
        {
            if (!context.Request.Headers.TryGetValue(name, out StringValues values) || values.Count == 0) return null;
            string? value = values[0];
            return String.IsNullOrWhiteSpace(value) ? null : value;
        }

        private async Task WriteToolAuditAsync(
            string toolName,
            JsonElement? arguments,
            string phase,
            bool succeeded,
            string? error,
            CancellationToken cancellationToken)
        {
            Func<McpToolCallAudit, CancellationToken, Task>? sink = ToolCallAuditSink;
            if (sink == null) return;
            try
            {
                // Saved-action arguments are screened and recorded by the proposal gate. The transport audit
                // retains the tool outcome without copying values the gate can refuse as protected.
                AuthContext? auditCaller = McpCallerContext.Current;
                bool savedTurn = auditCaller != null && AskToolPolicy.HasScope(auditCaller);
                string? argumentsJson = savedTurn ? null : arguments?.GetRawText();
                if (argumentsJson != null && argumentsJson.Length > 8192)
                    argumentsJson = argumentsJson.Substring(0, 8192);
                McpToolCallAudit audit = new McpToolCallAudit
                {
                    ToolName = toolName,
                    ArgumentsJson = argumentsJson,
                    Phase = phase,
                    Succeeded = succeeded,
                    Error = savedTurn && error != null ? "Saved-turn tool call failed." : error,
                    CompletedUtc = DateTime.UtcNow
                };
                await sink(audit, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (RequireToolCallAudit) throw;
                // Auditing is best effort at the transport layer. The restricted gateway sink
                // writes to Armada's durable event store and reports its own failures.
            }
        }

        /// <summary>
        /// Convert a handler's return value to a protocol result. <see cref="McpToolResultError"/>
        /// decides whether it is an error, and the result's <c>IsError</c> flag carries that decision.
        /// </summary>
        private static CallToolResult ConvertToolResult(object result, out string? errorMessage)
        {
            if (result is CallToolResult callToolResult)
            {
                McpToolResultError.TryGetError(callToolResult, out errorMessage);
                return callToolResult;
            }

            JsonElement serialized = result is JsonElement element
                ? element.Clone()
                : JsonSerializer.SerializeToElement(result, _JsonOptions);
            bool isError = McpToolResultError.TryGetError(serialized, out errorMessage);

            if (serialized.ValueKind == JsonValueKind.Object
                && serialized.TryGetProperty("content", out _))
            {
                CallToolResult? protocolResult =
                    JsonSerializer.Deserialize<CallToolResult>(serialized.GetRawText(), _JsonOptions);
                if (protocolResult != null)
                {
                    protocolResult.IsError = isError;
                    return protocolResult;
                }
            }

            string text = result is string stringResult
                ? stringResult
                : serialized.GetRawText();
            return CreateTextResult(text, isError);
        }

        private static CallToolResult CreateTextResult(string text, bool isError)
        {
            return new CallToolResult
            {
                Content = new List<ContentBlock>
                {
                    new TextContentBlock { Text = text ?? "" }
                },
                IsError = isError
            };
        }

        private static int ParseCursor(string? cursor)
        {
            if (String.IsNullOrWhiteSpace(cursor)) return 0;
            if (!Int32.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out int offset)
                || offset < 0)
            {
                throw new McpProtocolException(
                    "The tools/list cursor is invalid.",
                    McpErrorCode.InvalidParams);
            }

            return offset;
        }

        private sealed record ToolRegistration(
            Tool Tool,
            Func<JsonElement?, Task<object>> Handler);
    }
}
