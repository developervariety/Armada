namespace Armada.Test.Runtimes.Suites
{
    using System;
    using System.IO;
    using System.Collections.Generic;
    using System.Net;
    using System.Net.Http;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Runtimes;
    using Armada.Runtimes.Tools;
    using Armada.Test.Common;
    using PolyPrompt.Clients;
    using PolyPrompt.Models;
    using SyslogLogging;

    /// <summary>
    /// Two contracts for the API-endpoint runtime: a failed tool call must say WHY it failed, and model
    /// reasoning must never reach the text a terminal marker or a Judge verdict is parsed from.
    /// The activity line is the only failure record an operator sees,
    /// and a mission's recorded failure cause quotes that same line, so a status word with no class sends
    /// the incident, the classifier and the autonomous rescue to triage a string carrying no information.
    /// </summary>
    public class ApiAgentRuntimeToolFailureTests : TestSuite
    {
        /// <inheritdoc />
        public override string Name => "Api Agent Runtime Tool Failures";

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("A thrown tool failure is classified, not all reported as invalid arguments", () =>
            {
                AssertEqual("boundary_refused", ApiAgentRuntime.ClassifyToolException(new WorkspaceBoundaryException()));
                AssertEqual("enumeration_limit", ApiAgentRuntime.ClassifyToolException(new WorkspaceEnumerationLimitException(10)));
                AssertEqual("invalid_arguments", ApiAgentRuntime.ClassifyToolException(new JsonException("bad payload")));
                // The shape the argument parser actually throws: a JsonException wrapped in an ArgumentException.
                AssertEqual("invalid_arguments", ApiAgentRuntime.ClassifyToolException(
                    new ArgumentException("Tool arguments are invalid", new JsonException("bad payload"))));
                AssertEqual("permission_denied", ApiAgentRuntime.ClassifyToolException(new UnauthorizedAccessException()));
                AssertEqual("not_found", ApiAgentRuntime.ClassifyToolException(new FileNotFoundException()));
                AssertEqual("not_found", ApiAgentRuntime.ClassifyToolException(new DirectoryNotFoundException()));
                AssertEqual("io_error", ApiAgentRuntime.ClassifyToolException(new IOException("disk")));
                AssertEqual("tool_failed", ApiAgentRuntime.ClassifyToolException(new InvalidOperationException("other")));
            });

            await RunTest("A tool result that names its own error class is read from the result", () =>
            {
                string content = JsonSerializer.Serialize(new { error = "file_not_found", message = "File not found: /somewhere/CLAUDE.md" });
                AssertEqual("file_not_found", ApiAgentRuntime.ReadFailureClass(content));

                AssertNull(ApiAgentRuntime.ReadFailureClass("plain text, not json"));
                AssertNull(ApiAgentRuntime.ReadFailureClass("{\"message\":\"no error field\"}"));
                AssertNull(ApiAgentRuntime.ReadFailureClass(null));
                AssertNull(ApiAgentRuntime.ReadFailureClass(String.Empty));
            });

            await RunTest("The activity record renders the failure class beside the status", () =>
            {
                string rendered = StructuredRuntimeLogFormatter.BuildToolActivity(
                    "read", "CLAUDE.md", StructuredRuntimeLogFormatter.ErrorStatus, null, "boundary_refused");
                AssertContains("boundary_refused", rendered, "the class reaches the activity line");
                AssertContains("(error", rendered, "the status word is kept");

                // The record's own prefix contains a colon, so the compatibility check is on the status
                // group at the end of the line, not on the line as a whole.
                string withoutReason = StructuredRuntimeLogFormatter.BuildToolActivity(
                    "read", "CLAUDE.md", StructuredRuntimeLogFormatter.ErrorStatus);
                AssertTrue(withoutReason.EndsWith("(error)", StringComparison.Ordinal), "a call with no class renders as it always did");
                AssertTrue(rendered.EndsWith("(error: boundary_refused)", StringComparison.Ordinal), "a call with a class renders it inside the status group");
            });

            await RunTest("A failure class cannot carry a path or an exception message into the log", () =>
            {
                // Tool messages carry absolute workspace paths, so only a token may be rendered.
                string dirty = StructuredRuntimeLogFormatter.NormalizeFailureReason(
                    "File not found: /home/someone/.armada/docks/Vessel/msn_example/Vessel/CLAUDE.md");
                AssertFalse(dirty.Contains("/"), "path separators never survive");
                AssertFalse(dirty.Contains("."), "dotted path segments never survive");
                AssertTrue(dirty.Length <= StructuredRuntimeLogFormatter.FailureReasonLimit, "the class is length-bounded");

                AssertEqual(String.Empty, StructuredRuntimeLogFormatter.NormalizeFailureReason(null));
                AssertEqual(String.Empty, StructuredRuntimeLogFormatter.NormalizeFailureReason("   "));
                AssertEqual("boundary_refused", StructuredRuntimeLogFormatter.NormalizeFailureReason("Boundary Refused"));
            });

            await RunTest("Ordinary assistant text is never reshaped by the reasoning strip", () =>
            {
                string verdict = "## Verdict\n\nThe change is correct.\n\n[ARMADA:VERDICT] PASS";
                AssertEqual(verdict, ApiAgentRuntime.StripReasoningMarkup(verdict), "text with no markup is returned unchanged");
                AssertEqual(String.Empty, ApiAgentRuntime.StripReasoningMarkup(null));
                AssertEqual(String.Empty, ApiAgentRuntime.StripReasoningMarkup(String.Empty));
            });

            await RunTest("Leaked reasoning markup cannot reach the text a verdict is parsed from", () =>
            {
                // A matched block is dropped whole and the verdict survives.
                string matched = "<think>I should check the diff first.</think>\n## Verdict\n\n[ARMADA:VERDICT] PASS";
                string strippedMatched = ApiAgentRuntime.StripReasoningMarkup(matched);
                AssertFalse(strippedMatched.Contains("think", StringComparison.OrdinalIgnoreCase), "no think markup survives");
                AssertFalse(strippedMatched.Contains("check the diff"), "the reasoning body does not survive");
                AssertContains("[ARMADA:VERDICT] PASS", strippedMatched, "the verdict line survives");

                // The shape actually observed in a mission log: a closing tag with no opener.
                string orphanClose = "I will review from git metadata.\n</think>\n\n## Verdict\n\n[ARMADA:VERDICT] NEEDS_REVISION";
                string strippedOrphan = ApiAgentRuntime.StripReasoningMarkup(orphanClose);
                AssertFalse(strippedOrphan.Contains("think", StringComparison.OrdinalIgnoreCase), "the orphan tag is removed");
                AssertFalse(strippedOrphan.Contains("I will review from git metadata"), "text before a lone closing tag was reasoning and is dropped");
                AssertContains("[ARMADA:VERDICT] NEEDS_REVISION", strippedOrphan, "the verdict line survives an orphan closing tag");

                // An opener with no close means the model was still reasoning when it stopped.
                string orphanOpen = "## Verdict\n\n[ARMADA:VERDICT] FAIL\n<think>but wait, maybe";
                string strippedOpen = ApiAgentRuntime.StripReasoningMarkup(orphanOpen);
                AssertFalse(strippedOpen.Contains("but wait"), "trailing reasoning is dropped");
                AssertContains("[ARMADA:VERDICT] FAIL", strippedOpen, "the verdict line survives an orphan opening tag");

                // Exactly one standalone verdict line must remain, never two.
                AssertEqual(1, CountOccurrences(strippedMatched, "[ARMADA:VERDICT]"), "the strip cannot duplicate a verdict line");
            });

            await RunTest("A conversation over the threshold compacts instead of being lost", () =>
            {
                // Before this, the loop only threw at the ceiling: the work was done and no result came back.
                List<ChatMessage> messages = BuildConversation(60, 64 * 1024);
                string systemBefore = messages[0].Content!;
                string launchBefore = messages[1].Content!;

                int compacted = ApiAgentRuntime.CompactConversation(messages);
                AssertTrue(compacted > 0, "older tool results are compacted");

                AssertEqual(systemBefore, messages[0].Content, "the system prompt survives whole");
                AssertEqual(launchBefore, messages[1].Content, "the launch prompt survives whole");

                for (int index = messages.Count - ApiAgentRuntime.RecentMessagesKeptWhole; index < messages.Count; index++)
                    AssertFalse(messages[index].Content!.StartsWith(ApiAgentRuntime.CompactedToolResultMarker, StringComparison.Ordinal),
                        "the most recent messages are never compacted");

                AssertTrue(messages.Count == 2 + (60 * 2), "no message is removed, so tool-call and tool-result pairing is intact");
            });

            await RunTest("Compaction is idempotent and stays under the hard ceiling", () =>
            {
                List<ChatMessage> messages = BuildConversation(60, 64 * 1024);
                ApiAgentRuntime.CompactConversation(messages);
                AssertEqual(0, ApiAgentRuntime.CompactConversation(messages), "a second pass finds nothing left to compact");
            });

            await RunTest("A tool call the model wrote as text runs as a real call", async () =>
            {
                string workspace = CreateWorkspace();
                try
                {
                    File.WriteAllText(Path.Combine(workspace, "notes.txt"), "recovered-file-text");
                    ScriptedLoopClient client = new ScriptedLoopClient();
                    client.Enqueue(Reply("I will read it.\n<tool_call>{\"name\":\"read_file\",\"arguments\":{\"file_path\":\"notes.txt\"}}</tool_call>"));
                    client.Enqueue(Reply("done"));
                    LoopRun run = await RunLoopAsync(client, workspace, null).ConfigureAwait(false);

                    AssertEqual<int?>(0, run.ExitCode, "the run finishes");
                    AssertEqual(2, client.Requests.Count, "the recovered call produced a second turn");
                    AssertTrue(client.Requests[1].ToolResults.Exists(result => result.Contains("recovered-file-text")),
                        "the model read the file through the recovered call");
                    AssertTrue(client.Requests[1].AssistantTexts.TrueForAll(text => !text.Contains("<tool_call>")),
                        "the call markup is not kept in the assistant turn");
                }
                finally
                {
                    DeleteWorkspace(workspace);
                }
            });

            await RunTest("A text tool call is not recovered from a failed or token-limited reply or for a tool that was not offered", () =>
            {
                List<PolyPrompt.Models.ToolDefinition> tools = new List<PolyPrompt.Models.ToolDefinition>
                {
                    new PolyPrompt.Models.ToolDefinition { Name = "read_file" }
                };
                string text = "<tool_call>{\"name\":\"read_file\",\"arguments\":{\"file_path\":\"a.txt\"}}</tool_call>";

                ToolChatStreamingResponse cut = Reply(text);
                cut.FinishReason = "length";
                AssertNull(ApiAgentRuntime.RecoverTextToolCalls(cut, tools), "a reply cut at the token limit may hold a truncated call");

                ToolChatStreamingResponse failed = Reply(text);
                failed.Success = false;
                AssertNull(ApiAgentRuntime.RecoverTextToolCalls(failed, tools), "a failed reply is never read for calls");

                ToolChatStreamingResponse other = Reply("<tool_call>{\"name\":\"delete_file\",\"arguments\":{\"file_path\":\"a.txt\"}}</tool_call>");
                AssertNull(ApiAgentRuntime.RecoverTextToolCalls(other, tools), "a call to a tool that was not offered is left as text");

                ToolChatStreamingResponse fenced = Reply("For example:\n```json\n{\"name\": \"read_file\"}\n```");
                AssertNull(ApiAgentRuntime.RecoverTextToolCalls(fenced, tools), "a fenced example without arguments is prose");

                ToolChatStreamingResponse tagged = Reply("<function=read_file>\n<parameter=file_path>\nsrc/a.cs\n</parameter>\n</function>");
                TextToolCallParseResult? parsed = ApiAgentRuntime.RecoverTextToolCalls(tagged, tools);
                AssertNotNull(parsed, "a function tag with parameters is recovered");
                AssertEqual(1, tagged.ToolCalls!.Count, "the recovered call is added to the reply");
                AssertContains("src/a.cs", tagged.ToolCalls[0].ArgumentsJson, "the parameter becomes the argument");
            });

            await RunTest("A malformed tool call gets a corrective turn at a higher temperature instead of the same request", async () =>
            {
                string workspace = CreateWorkspace();
                try
                {
                    ScriptedLoopClient client = new ScriptedLoopClient();
                    client.Enqueue(Failure(500, "error parsing tool call: unexpected end of JSON input"));
                    client.Enqueue(Reply("done"));
                    LoopRun run = await RunLoopAsync(client, workspace, null).ConfigureAwait(false);

                    AssertEqual<int?>(0, run.ExitCode, "the corrected run finishes");
                    AssertEqual(2, client.Requests.Count, "one corrective request was sent");
                    AssertNull(client.Requests[0].Temperature, "the first request keeps the client temperature");
                    AssertEqual<double?>(0.8, client.Requests[1].Temperature, "the corrective request raises the temperature");
                    AssertContains("could not parse your last tool call", client.Requests[1].LastUserText, "the corrective turn names the failure");
                    AssertContains("read_file", client.Requests[1].LastUserText, "the corrective turn lists the offered tools");
                    AssertEqual(0, run.ProviderErrors.Count, "a corrected failure is not reported as a provider failure");
                }
                finally
                {
                    DeleteWorkspace(workspace);
                }
            });

            await RunTest("Malformed tool calls end the run after the corrective retries", async () =>
            {
                string workspace = CreateWorkspace();
                try
                {
                    ScriptedLoopClient client = new ScriptedLoopClient();
                    for (int i = 0; i < 4; i++) client.Enqueue(Failure(500, "error parsing tool call: invalid character"));
                    LoopRun run = await RunLoopAsync(client, workspace, null).ConfigureAwait(false);

                    AssertEqual<int?>(1, run.ExitCode, "the run fails once the retries are spent");
                    AssertEqual(MalformedCallCorrection.MaxRetries + 1, client.Requests.Count, "the retries are bounded");
                    AssertEqual(1, run.ProviderErrors.Count, "the final failure is reported");
                }
                finally
                {
                    DeleteWorkspace(workspace);
                }
            });

            await RunTest("An authentication failure gets no corrective turn", async () =>
            {
                string workspace = CreateWorkspace();
                try
                {
                    ScriptedLoopClient client = new ScriptedLoopClient();
                    client.Enqueue(Failure(401, "invalid tool call arguments: invalid json"));
                    client.Enqueue(Reply("done"));
                    LoopRun run = await RunLoopAsync(client, workspace, null).ConfigureAwait(false);

                    AssertEqual<int?>(1, run.ExitCode, "the run fails on the first response");
                    AssertEqual(1, client.Requests.Count, "no corrective request is sent");
                }
                finally
                {
                    DeleteWorkspace(workspace);
                }
            });

            await RunTest("A cold model load is sent again instead of failing the run", async () =>
            {
                string workspace = CreateWorkspace();
                try
                {
                    ScriptedLoopClient client = new ScriptedLoopClient();
                    client.Enqueue(Failure(503, "model is loading, please retry"));
                    client.Enqueue(Failure(504, "Gateway Time-out"));
                    client.Enqueue(Reply("done"));
                    LoopRun run = await RunLoopAsync(client, workspace, null).ConfigureAwait(false);

                    AssertEqual<int?>(0, run.ExitCode, "the run finishes once the model is loaded");
                    AssertEqual(3, client.Requests.Count, "the same turn was sent again twice");
                    AssertEqual(0, run.ProviderErrors.Count, "a cold load is not reported as a provider failure");

                    ScriptedLoopClient stuck = new ScriptedLoopClient();
                    for (int i = 0; i < 5; i++) stuck.Enqueue(Failure(503, "model is loading"));
                    LoopRun stuckRun = await RunLoopAsync(stuck, workspace, null).ConfigureAwait(false);
                    AssertEqual<int?>(1, stuckRun.ExitCode, "a model that never loads still ends the run");
                    AssertEqual(3, stuck.Requests.Count, "the cold-load retries are bounded");
                }
                finally
                {
                    DeleteWorkspace(workspace);
                }
            });

            await RunTest("Identical repeated tool calls get a corrective note and then stop the run", async () =>
            {
                string workspace = CreateWorkspace();
                try
                {
                    File.WriteAllText(Path.Combine(workspace, "same.txt"), "same");
                    ScriptedLoopClient client = new ScriptedLoopClient();
                    for (int i = 0; i < 8; i++)
                        client.Enqueue(Calls(new ToolCall { Id = "c" + i, Name = "read_file", ArgumentsJson = "{\"file_path\":\"same.txt\"}" }));
                    LoopRun run = await RunLoopAsync(client, workspace, null).ConfigureAwait(false);

                    AssertEqual<int?>(1, run.ExitCode, "the run stops as degenerate output");
                    AssertEqual(RepeatedToolCallGuard.DefaultLimit * 2, client.Requests.Count, "the run stops at twice the limit");
                    List<string> results = client.Requests[client.Requests.Count - 1].ToolResults;
                    AssertFalse(results[1].Contains("identical arguments"), "the second identical call carries no note");
                    AssertContains("identical arguments 3 times", results[2], "the third identical call carries the corrective note");
                    AssertTrue(run.ProviderErrors.Exists(error => error.ErrorType == OpenModelErrorPatterns.DegenerateOutput),
                        "the stop is reported as degenerate output");
                    AssertEqual(
                        RepeatedToolCallGuard.CallKey(new ToolCall { Name = "read_file", ArgumentsJson = "{\"a\":1,\"b\":2}" }),
                        RepeatedToolCallGuard.CallKey(new ToolCall { Name = "read_file", ArgumentsJson = "{\"b\":2,\"a\":1}" }),
                        "argument order does not make two calls different");
                }
                finally
                {
                    DeleteWorkspace(workspace);
                }
            });

            await RunTest("Leaked reasoning is not kept in the conversation history", () =>
            {
                ToolChatStreamingResponse answer = Reply("<think>private plan</think>The answer.");
                AssertEqual("The answer.", ApiAgentRuntime.HistoryMessage(answer).Content, "reasoning is removed from kept text");

                ToolChatStreamingResponse onlyReasoning = Calls(new ToolCall { Id = "c1", Name = "read_file", ArgumentsJson = "{}" });
                onlyReasoning.Text = "<think>which file</think>";
                ChatMessage kept = ApiAgentRuntime.HistoryMessage(onlyReasoning);
                AssertNull(kept.Content, "a turn that was only reasoning keeps no text");
                AssertEqual(1, kept.ToolCalls!.Count, "and keeps its tool call");

                ToolChatStreamingResponse plain = Reply("  plain text  ");
                AssertEqual("  plain text  ", ApiAgentRuntime.HistoryMessage(plain).Content, "text without markup is unchanged");
            });

            await RunTest("Tool output is capped to a share of a known context window", () =>
            {
                int fixedCap = ApiAgentRuntime.ToolOutputLimitBytes(null, 12);
                AssertEqual(Math.Max(ApiAgentRuntime.MinimumWindowToolOutputBytes, ToolSafetyLimits.MaxToolOutputBytes), fixedCap,
                    "an unknown window keeps the fixed cap");
                AssertEqual(ApiAgentRuntime.MinimumWindowToolOutputBytes, ApiAgentRuntime.ToolOutputLimitBytes(8192, 12),
                    "a small window is floored at the default page");
                AssertEqual((int)(131072 * 3.2 * 12 / 100.0), ApiAgentRuntime.ToolOutputLimitBytes(131072, 12),
                    "a mid-size window scales the cap");
                AssertEqual(fixedCap, ApiAgentRuntime.ToolOutputLimitBytes(1_000_000, 12), "a large window never raises the fixed cap");
            });

            await RunTest("A small context window caps what one tool result shows the model", async () =>
            {
                string workspace = CreateWorkspace();
                try
                {
                    StringBuilder big = new StringBuilder();
                    for (int i = 0; i < 4000; i++) big.Append("line ").Append(i).Append(" of a long file\n");
                    File.WriteAllText(Path.Combine(workspace, "big.txt"), big.ToString());
                    ScriptedLoopClient client = new ScriptedLoopClient();
                    client.Enqueue(Calls(new ToolCall { Id = "c1", Name = "read_file", ArgumentsJson = "{\"file_path\":\"big.txt\"}" }));
                    client.Enqueue(Reply("done"));
                    LoopRun run = await RunLoopAsync(client, workspace, 8192).ConfigureAwait(false);

                    AssertEqual<int?>(0, run.ExitCode, "the run finishes");
                    string shown = client.Requests[1].ToolResults[0];
                    AssertTrue(Encoding.UTF8.GetByteCount(shown) <= ApiAgentRuntime.MinimumWindowToolOutputBytes + 512,
                        "the result is cut to the window share");
                }
                finally
                {
                    DeleteWorkspace(workspace);
                }
            });

            await RunTest("Ollama warm-up loads the model with keep_alive at the server root", async () =>
            {
                using (WarmupHandler handler = new WarmupHandler(HttpStatusCode.OK, "{}"))
                using (HttpClient http = new HttpClient(handler))
                {
                    OllamaWarmupResult loaded = await OllamaModelWarmup.WarmAsync(http, "http://localhost:11434/v1/", "open-model:7b", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    AssertTrue(loaded.Attempted && loaded.Succeeded, "the load request succeeds");
                    AssertEqual("http://localhost:11434/api/generate", handler.Uris[0], "the request goes to the server root");
                    AssertContains("\"keep_alive\":\"30m\"", handler.Bodies[0], "the model is kept loaded");
                    AssertContains("\"model\":\"open-model:7b\"", handler.Bodies[0], "the request names the model");
                }

                using (WarmupHandler failing = new WarmupHandler(HttpStatusCode.InternalServerError, "out of memory"))
                using (HttpClient http = new HttpClient(failing))
                {
                    OllamaWarmupResult failed = await OllamaModelWarmup.WarmAsync(http, "http://localhost:11434", "m", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    AssertTrue(failed.Attempted && !failed.Succeeded, "a failed load is reported, not thrown");
                    AssertContains("HTTP 500", failed.Reason ?? String.Empty, "the reason names the status");
                }

                using (WarmupHandler unused = new WarmupHandler(HttpStatusCode.OK, "{}"))
                using (HttpClient http = new HttpClient(unused))
                {
                    OllamaWarmupResult skipped = await OllamaModelWarmup.WarmAsync(http, "ftp://host", "m", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    AssertFalse(skipped.Attempted, "a non-http base URL is not warmed");
                    AssertEqual(0, unused.Uris.Count, "no request is sent");
                }
            });

            await RunTest("An edit keeps a UTF-8 byte order mark and a UTF-16 file's encoding", async () =>
            {
                string workspace = CreateWorkspace();
                try
                {
                    string bomPath = Path.Combine(workspace, "bom.cs");
                    File.WriteAllBytes(bomPath, Concat(new byte[] { 0xEF, 0xBB, 0xBF }, Encoding.UTF8.GetBytes("class A {}\r\n")));
                    ToolResult edited = await new EditFileTool().ExecuteAsync("e1",
                        "{\"file_path\":\"bom.cs\",\"old_string\":\"class A\",\"new_string\":\"class B\"}", workspace, CancellationToken.None).ConfigureAwait(false);
                    AssertTrue(edited.Success, "an edit at the start of a file with a mark matches");
                    byte[] bomBytes = File.ReadAllBytes(bomPath);
                    AssertEqual(1, CountPrefix(bomBytes, new byte[] { 0xEF, 0xBB, 0xBF }), "the mark is kept once");
                    AssertEqual("class B {}\r\n", Encoding.UTF8.GetString(bomBytes, 3, bomBytes.Length - 3), "the text and line ending are kept");

                    string utf16Path = Path.Combine(workspace, "wide.txt");
                    File.WriteAllBytes(utf16Path, Concat(new byte[] { 0xFF, 0xFE }, Encoding.Unicode.GetBytes("alpha\r\nbeta\r\n")));
                    ToolResult multi = await new MultiEditTool().ExecuteAsync("e2",
                        "{\"file_path\":\"wide.txt\",\"edits\":[{\"old_string\":\"beta\",\"new_string\":\"gamma\"}]}", workspace, CancellationToken.None).ConfigureAwait(false);
                    AssertTrue(multi.Success, "a UTF-16 file can be edited");
                    byte[] wideBytes = File.ReadAllBytes(utf16Path);
                    AssertTrue(wideBytes[0] == 0xFF && wideBytes[1] == 0xFE, "the UTF-16 mark is kept");
                    AssertEqual("alpha\r\ngamma\r\n", Encoding.Unicode.GetString(wideBytes, 2, wideBytes.Length - 2), "the file stays UTF-16");

                    ToolResult rewritten = await new WriteFileTool().ExecuteAsync("e3",
                        "{\"file_path\":\"bom.cs\",\"content\":\"class C {}\\n\"}", workspace, CancellationToken.None).ConfigureAwait(false);
                    AssertTrue(rewritten.Success, "an overwrite succeeds");
                    byte[] rewrittenBytes = File.ReadAllBytes(bomPath);
                    AssertEqual(1, CountPrefix(rewrittenBytes, new byte[] { 0xEF, 0xBB, 0xBF }), "an overwrite keeps the mark");
                    AssertEqual("class C {}\r\n", Encoding.UTF8.GetString(rewrittenBytes, 3, rewrittenBytes.Length - 3), "an overwrite keeps the line ending");
                }
                finally
                {
                    DeleteWorkspace(workspace);
                }
            });

            await RunTest("Text copied with read_file line numbers is refused as line_number_prefix", async () =>
            {
                string workspace = CreateWorkspace();
                try
                {
                    string path = Path.Combine(workspace, "a.cs");
                    File.WriteAllText(path, "int a = 1;\nint b = 2;\n");
                    ToolResult oldPrefixed = await new EditFileTool().ExecuteAsync("p1",
                        "{\"file_path\":\"a.cs\",\"old_string\":\"     1\\tint a = 1;\\n     2\\tint b = 2;\",\"new_string\":\"int a = 3;\"}",
                        workspace, CancellationToken.None).ConfigureAwait(false);
                    AssertFalse(oldPrefixed.Success, "an old_string with line numbers is refused");
                    AssertEqual(LineNumberPrefix.ErrorCode, ApiAgentRuntime.ReadFailureClass(oldPrefixed.Content), "the class names the cause");

                    ToolResult newPrefixed = await new EditFileTool().ExecuteAsync("p2",
                        "{\"file_path\":\"a.cs\",\"old_string\":\"int a = 1;\",\"new_string\":\"     1\\tint a = 3;\\n     2\\tint c = 4;\"}",
                        workspace, CancellationToken.None).ConfigureAwait(false);
                    AssertEqual(LineNumberPrefix.ErrorCode, ApiAgentRuntime.ReadFailureClass(newPrefixed.Content), "a new_string with line numbers is refused");

                    ToolResult written = await new WriteFileTool().ExecuteAsync("p3",
                        "{\"file_path\":\"b.cs\",\"content\":\"     1\\tint a;\\n     2\\tint b;\\n\"}", workspace, CancellationToken.None).ConfigureAwait(false);
                    AssertEqual(LineNumberPrefix.ErrorCode, ApiAgentRuntime.ReadFailureClass(written.Content), "write_file content with line numbers is refused");
                    AssertFalse(File.Exists(Path.Combine(workspace, "b.cs")), "nothing is written");

                    AssertEqual("int a = 1;\nint b = 2;\n", File.ReadAllText(path), "the file is unchanged");

                    ToolResult numbers = await new WriteFileTool().ExecuteAsync("p4",
                        "{\"file_path\":\"n.txt\",\"content\":\"1\\n2\\n3\\n\"}", workspace, CancellationToken.None).ConfigureAwait(false);
                    AssertTrue(numbers.Success, "a file of plain numbers is not mistaken for prefixes");
                }
                finally
                {
                    DeleteWorkspace(workspace);
                }
            });
        }

        private static ToolChatStreamingResponse Reply(string text)
        {
            return new ToolChatStreamingResponse { Success = true, Text = text, ToolCalls = new List<ToolCall>(), FinishReason = "stop" };
        }

        private static ToolChatStreamingResponse Calls(params ToolCall[] calls)
        {
            return new ToolChatStreamingResponse { Success = true, Text = String.Empty, ToolCalls = new List<ToolCall>(calls), FinishReason = "tool_calls" };
        }

        private static ToolChatStreamingResponse Failure(int status, string error)
        {
            return new ToolChatStreamingResponse { Success = false, StatusCode = status, Error = error, ToolCalls = new List<ToolCall>() };
        }

        private static async Task<LoopRun> RunLoopAsync(ScriptedLoopClient client, string workspace, int? contextWindowTokens)
        {
            ModelEndpoint endpoint = new ModelEndpoint
            {
                Name = "open-model-loop-test",
                Provider = ModelProviderEnum.OpenAICompatible,
                BaseUrl = "http://127.0.0.1:1/",
                Model = "test-model",
                Enabled = true
            };
            ApiAgentRuntime runtime = new ApiAgentRuntime(endpoint, new LoggingModule(), clientFactory: (ep, log) => client);
            runtime.ColdLoadRetryDelay = TimeSpan.Zero;
            runtime.OllamaWarmupEnabled = false;
            runtime.ContextWindowTokens = contextWindowTokens;
            LoopRun run = new LoopRun();
            TaskCompletionSource<int?> exited = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
            runtime.OnProviderErrorReceived += (_, error) => { lock (run.ProviderErrors) run.ProviderErrors.Add(error); };
            runtime.OnProcessExited += (_, code) => exited.TrySetResult(code);
            using (CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            {
                await runtime.StartAsync(workspace, "launch prompt", token: timeout.Token).ConfigureAwait(false);
                run.ExitCode = await exited.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }

            return run;
        }

        private static string CreateWorkspace()
        {
            string path = Path.Combine(Path.GetTempPath(), "armada-open-model-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        private static void DeleteWorkspace(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private static byte[] Concat(byte[] first, byte[] second)
        {
            byte[] result = new byte[first.Length + second.Length];
            Buffer.BlockCopy(first, 0, result, 0, first.Length);
            Buffer.BlockCopy(second, 0, result, first.Length, second.Length);
            return result;
        }

        private static int CountPrefix(byte[] bytes, byte[] prefix)
        {
            int count = 0;
            int offset = 0;
            while (offset + prefix.Length <= bytes.Length)
            {
                for (int i = 0; i < prefix.Length; i++)
                {
                    if (bytes[offset + i] != prefix[i]) return count;
                }

                count++;
                offset += prefix.Length;
            }

            return count;
        }

        private sealed class LoopRun
        {
            internal int? ExitCode { get; set; }
            internal List<RuntimeProviderError> ProviderErrors { get; } = new List<RuntimeProviderError>();
        }

        private sealed class RecordedRequest
        {
            internal double? Temperature { get; set; }
            internal List<string> ToolResults { get; } = new List<string>();
            internal List<string> AssistantTexts { get; } = new List<string>();
            internal string LastUserText { get; set; } = String.Empty;
        }

        private sealed class ScriptedLoopClient : CompletionClientBase
        {
            private readonly Queue<ToolChatStreamingResponse> _Script = new Queue<ToolChatStreamingResponse>();

            internal ScriptedLoopClient() : base("http://localhost:1", null, new LoggingModule())
            {
            }

            internal List<RecordedRequest> Requests { get; } = new List<RecordedRequest>();

            internal void Enqueue(ToolChatStreamingResponse response)
            {
                _Script.Enqueue(response);
            }

            public override Task<ToolChatStreamingResponse> ToolChatStreamingAsync(ToolChatRequest request, CancellationToken token = default)
            {
                RecordedRequest recorded = new RecordedRequest { Temperature = request.Temperature };
                if (request.Messages != null)
                {
                    foreach (ChatMessage message in request.Messages)
                    {
                        if (String.Equals(message.Role, "tool", StringComparison.OrdinalIgnoreCase)) recorded.ToolResults.Add(message.Content ?? String.Empty);
                        else if (String.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase)) recorded.AssistantTexts.Add(message.Content ?? String.Empty);
                        else if (String.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase)) recorded.LastUserText = message.Content ?? String.Empty;
                    }
                }

                Requests.Add(recorded);
                ToolChatStreamingResponse response = _Script.Count == 0 ? Reply(String.Empty) : _Script.Dequeue();
                return Task.FromResult(response);
            }

            public override Task<ToolChatResponse> ToolChatAsync(ToolChatRequest request, CancellationToken token = default) => throw new NotImplementedException();
            public override Task<ChatResponse> ChatAsync(string prompt, ChatCompletionOptions? options = null, CancellationToken token = default) => throw new NotImplementedException();
            public override Task<ChatStreamingResponse> ChatStreamingAsync(string prompt, ChatCompletionOptions? options = null, CancellationToken token = default) => throw new NotImplementedException();
            public override Task<EmbeddingResponse> EmbedAsync(string input, EmbeddingOptions? options = null, CancellationToken token = default) => throw new NotImplementedException();
            public override Task<EmbeddingResponse> EmbedAsync(List<string> inputs, EmbeddingOptions? options = null, CancellationToken token = default) => throw new NotImplementedException();
            public override Task<GenerationResponse> GenerateAsync(string prompt, GenerationOptions? options = null, CancellationToken token = default) => throw new NotImplementedException();
            public override Task<GenerationStreamingResponse> GenerateStreamingAsync(string prompt, GenerationOptions? options = null, CancellationToken token = default) => throw new NotImplementedException();
            public override IAsyncEnumerable<ModelInformation> ListModelsAsync(CancellationToken token = default) => throw new NotImplementedException();
            public override Task<ModelInformation?> GetModelInformationAsync(string model, CancellationToken token = default) => throw new NotImplementedException();
        }

        private sealed class WarmupHandler : HttpMessageHandler
        {
            private readonly HttpStatusCode _Status;
            private readonly string _Body;

            internal WarmupHandler(HttpStatusCode status, string body)
            {
                _Status = status;
                _Body = body;
            }

            internal List<string> Uris { get; } = new List<string>();
            internal List<string> Bodies { get; } = new List<string>();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Uris.Add(request.RequestUri!.ToString());
                Bodies.Add(request.Content == null ? String.Empty : await request.Content.ReadAsStringAsync(token).ConfigureAwait(false));
                return new HttpResponseMessage(_Status) { Content = new StringContent(_Body, Encoding.UTF8, "application/json") };
            }
        }

        private static List<ChatMessage> BuildConversation(int exchanges, int toolResultBytes)
        {
            List<ChatMessage> messages = new List<ChatMessage>();
            messages.Add(ChatMessage.System("system prompt"));
            messages.Add(ChatMessage.User("launch prompt"));
            for (int index = 0; index < exchanges; index++)
            {
                messages.Add(ChatMessage.Assistant("calling a tool"));
                messages.Add(ChatMessage.ToolResult("call_" + index, "read", new string('x', toolResultBytes)));
            }

            return messages;
        }

        private static int CountOccurrences(string haystack, string needle)
        {
            int count = 0;
            int index = haystack.IndexOf(needle, StringComparison.Ordinal);
            while (index >= 0)
            {
                count++;
                index = haystack.IndexOf(needle, index + needle.Length, StringComparison.Ordinal);
            }

            return count;
        }
    }
}
