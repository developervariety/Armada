namespace Armada.Test.Runtimes.Suites
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Models;
    using Armada.Runtimes;
    using Armada.Test.Common;
    using PolyPrompt.Models;
    using SyslogLogging;

    /// <summary>
    /// Deterministic API-endpoint conversation compaction: truncate older tool results to a bounded
    /// head, keep diagnostic and test-total lines, never remove a message, and stop the run only when
    /// the hard ceiling still cannot be met.
    /// </summary>
    public class ApiAgentRuntimeCompactionTests : TestSuite
    {
        /// <inheritdoc />
        public override string Name => "Api Agent Runtime Context Compaction";

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("Below the threshold nothing is compacted", async () =>
            {
                List<ChatMessage> messages = BuildConversation(6, 64);
                ApiAgentRuntime runtime = BuildRuntime();
                List<RuntimeContextCompaction> records = new List<RuntimeContextCompaction>();
                runtime.OnContextCompacted += (processId, record) => records.Add(record);
                await runtime.EnsureConversationBoundsAsync(1, messages, "launch prompt", CancellationToken.None).ConfigureAwait(false);
                foreach (ChatMessage message in messages)
                    AssertFalse(IsCompacted(message), "and nothing is compacted");
                AssertEqual(0, records.Count, "and no compaction record is raised");
            });

            await RunTest("A compaction pass reports what it removed and keeps the system and launch prompts", async () =>
            {
                List<ChatMessage> messages = BuildConversation(60, 64 * 1024);
                messages[5].ToolName = "grep";
                int bytesBefore = MeasureBytes(messages);
                ApiAgentRuntime runtime = BuildRuntime();
                List<RuntimeContextCompaction> records = new List<RuntimeContextCompaction>();
                List<int> processIds = new List<int>();
                runtime.OnContextCompacted += (processId, record) =>
                {
                    processIds.Add(processId);
                    records.Add(record);
                };

                await runtime.EnsureConversationBoundsAsync(7, messages, "launch prompt", CancellationToken.None).ConfigureAwait(false);

                int compactedMessages = 0;
                foreach (ChatMessage message in messages)
                    if (IsCompacted(message)) compactedMessages++;

                AssertEqual(1, records.Count, "one ordinary pass raises one record");
                RuntimeContextCompaction ordinary = records[0];
                AssertEqual(7, processIds[0], "the record names the process that compacted");
                AssertFalse(ordinary.Forced, "the ordinary pass is not the ceiling pass");
                AssertEqual(compactedMessages, ordinary.CompactedResults, "the record counts every replaced result");
                AssertEqual(bytesBefore, (int)ordinary.BytesBefore, "the record carries the size before the pass");
                AssertEqual(MeasureBytes(messages), (int)ordinary.BytesAfter, "the record carries the size after the pass");
                AssertTrue(ordinary.DroppedBytes > (long)compactedMessages * 60 * 1024, "the record carries the removed bytes");
                AssertTrue(ordinary.DroppedBytesByTool.ContainsKey("grep"), "the removed bytes are split by tool");
                AssertEqual(ordinary.DroppedBytes, ordinary.DroppedBytesByTool["read"] + ordinary.DroppedBytesByTool["grep"],
                    "the per-tool split adds up to the total");
                AssertEqual("system prompt", messages[0].Content, "the system prompt survives whole");
                AssertEqual("launch prompt", messages[1].Content, "the launch prompt survives whole");
            });

            await RunTest("A failing compaction subscriber does not stop the run", async () =>
            {
                List<ChatMessage> messages = BuildConversation(60, 64 * 1024);
                ApiAgentRuntime runtime = BuildRuntime();
                runtime.OnContextCompacted += (processId, record) => throw new InvalidOperationException("subscriber failed");
                await runtime.EnsureConversationBoundsAsync(1, messages, "launch prompt", CancellationToken.None).ConfigureAwait(false);
                AssertTrue(IsCompacted(messages[3]), "the conversation is still compacted");
            });

            await RunTest("An unspared listing truncates to a bounded head", async () =>
            {
                List<ChatMessage> messages = BuildConversation(60, 64 * 1024);
                string before = messages[3].Content!;
                ApiAgentRuntime runtime = BuildRuntime();
                await runtime.EnsureConversationBoundsAsync(1, messages, "launch prompt", CancellationToken.None).ConfigureAwait(false);
                AssertTrue(IsCompacted(messages[3]), "an older listing is compacted");
                AssertTrue(messages[3].Content!.Contains("Head kept:"), "the compacted body keeps a bounded head");
                AssertTrue(messages[3].Content!.Contains(before.Substring(0, ApiAgentRuntime.TruncatedHeadChars)),
                    "the head is the start of the original listing");
            });

            await RunTest("A test-failure result stays whole", async () =>
            {
                List<ChatMessage> messages = BuildConversation(60, 64 * 1024);
                int firstFailure = 5;
                int secondFailure = 7;
                int settled = 9;
                string failureBody = new string('x', 64 * 1024 - 80) + "\nFAILED: Assert.Equal expected 4 actual 5\nFailed: 1\n";
                messages[firstFailure].Content = failureBody;
                messages[secondFailure].Content = failureBody;
                string settledBefore = messages[settled].Content!;

                ApiAgentRuntime runtime = BuildRuntime();
                await runtime.EnsureConversationBoundsAsync(1, messages, "launch prompt", CancellationToken.None).ConfigureAwait(false);

                AssertEqual(failureBody, messages[firstFailure].Content, "the first failure is kept by the diagnostic rule");
                AssertEqual(failureBody, messages[secondFailure].Content, "the second failure is kept by the diagnostic rule");
                AssertTrue(IsCompacted(messages[settled]), "a settled listing still truncates");
                AssertTrue(messages[settled].Content!.Length < settledBefore.Length, "the truncated listing is smaller");
            });

            await RunTest("The ceiling override truncates diagnostic lines when the conversation is still over the limit", async () =>
            {
                List<ChatMessage> messages = BuildConversation(80, 200 * 1024);
                // Failure lines make the ordinary pass keep every result, so only the ceiling pass can cut them.
                string failureBody = new string('x', 200 * 1024 - 80) + "\nFAILED: Assert.Equal expected 4 actual 5\nFailed: 1\n";
                foreach (ChatMessage message in messages)
                {
                    if (message.ToolName == "read") message.Content = failureBody;
                }
                AssertTrue(MeasureBytes(messages) > ApiAgentRuntime.MaximumConversationBytes,
                    "the conversation starts above the hard ceiling");
                ApiAgentRuntime runtime = BuildRuntime();
                List<RuntimeContextCompaction> records = new List<RuntimeContextCompaction>();
                runtime.OnContextCompacted += (processId, record) => records.Add(record);
                await runtime.EnsureConversationBoundsAsync(1, messages, "launch prompt", CancellationToken.None).ConfigureAwait(false);
                AssertTrue(MeasureBytes(messages) <= ApiAgentRuntime.MaximumConversationBytes,
                    "the ceiling override brought it back under the limit instead of throwing");
                RuntimeContextCompaction? ceiling = records.Find(record => record.Forced);
                AssertNotNull(ceiling, "the ceiling pass raises its own record");
                AssertTrue(ceiling!.CompactedResults > 0 && ceiling.DroppedBytes > 0, "the ceiling record carries what it removed");
                AssertEqual(MeasureBytes(messages), (int)ceiling.BytesAfter, "the ceiling record carries the final size");
            });

            await RunTest("A conversation still over the ceiling with nothing left to compact stops the run", async () =>
            {
                List<ChatMessage> messages = new List<ChatMessage>();
                messages.Add(ChatMessage.System(new string('s', ApiAgentRuntime.MaximumConversationBytes + 1024)));
                messages.Add(ChatMessage.User("launch prompt"));
                for (int index = 0; index < 20; index++)
                {
                    messages.Add(ChatMessage.Assistant("calling a tool"));
                    messages.Add(ChatMessage.ToolResult("call_" + index, "read", "small"));
                }

                ApiAgentRuntime runtime = BuildRuntime();
                await AssertThrowsAsync<InvalidDataException>(
                    () => runtime.EnsureConversationBoundsAsync(1, messages, "launch prompt", CancellationToken.None),
                    "the hard ceiling still stops a conversation that cannot be compacted back").ConfigureAwait(false);
            });

            await RunTest("Old write and edit arguments shrink to the path and a size note during compaction", async () =>
            {
                List<ChatMessage> messages = BuildConversation(60, 64 * 1024);
                string body = new string('e', 4096);
                string editArgs = JsonSerializer.Serialize(new Dictionary<string, string> { { "file_path", "src/a.cs" }, { "old_string", body }, { "new_string", body } });
                messages[2] = ChatMessage.AssistantToolCalls(new List<ToolCall>
                {
                    new ToolCall { Id = "call_0", Name = "edit_file", ArgumentsJson = editArgs },
                });
                string readArgs = "{\"file_path\":\"" + new string('r', 800) + "\"}";
                messages[4] = ChatMessage.AssistantToolCalls(new List<ToolCall>
                {
                    new ToolCall { Id = "call_1", Name = "read_file", ArgumentsJson = readArgs },
                });
                int recent = messages.Count - 2;
                messages[recent] = ChatMessage.AssistantToolCalls(new List<ToolCall>
                {
                    new ToolCall { Id = "call_59", Name = "write_file", ArgumentsJson = JsonSerializer.Serialize(new Dictionary<string, string> { { "file_path", "b.cs" }, { "content", body } }) },
                });

                ApiAgentRuntime runtime = BuildRuntime();
                List<RuntimeContextCompaction> records = new List<RuntimeContextCompaction>();
                runtime.OnContextCompacted += (processId, record) => records.Add(record);
                await runtime.EnsureConversationBoundsAsync(1, messages, "launch prompt", CancellationToken.None).ConfigureAwait(false);

                string compacted = messages[2].ToolCalls![0].ArgumentsJson;
                AssertContains(ApiContextCompactor.CompactedArgumentsMarker, compacted, "the old edit's file text is replaced");
                AssertContains("src/a.cs", compacted, "the path is kept");
                AssertTrue(compacted.Length < 1024, "the arguments are small");
                AssertEqual("call_0", messages[2].ToolCalls![0].Id, "the call keeps its id, so its result still pairs");
                AssertEqual(readArgs, messages[4].ToolCalls![0].ArgumentsJson, "a read call's arguments are left whole");
                AssertFalse(messages[recent].ToolCalls![0].ArgumentsJson.Contains(ApiContextCompactor.CompactedArgumentsMarker),
                    "a recent write keeps its text");
                AssertTrue(records.Count >= 1 && records[0].DroppedBytesByTool.ContainsKey("edit_file"),
                    "the removed bytes are counted under the edit tool");
                AssertEqual(0, ApiContextCompactor.CompactArguments(messages[2].ToolCalls![0]), "a second pass removes nothing");
            });

            await RunTest("Old reasoning markup is removed from assistant text during compaction", async () =>
            {
                List<ChatMessage> messages = BuildConversation(60, 64 * 1024);
                messages[2] = ChatMessage.Assistant("<think>" + new string('t', 2048) + "</think>Reading the file.");
                messages[4] = ChatMessage.Assistant("<think>" + new string('t', 2048) + "</think>");
                int recent = messages.Count - 2;
                string recentText = "<think>recent plan</think>Recent answer.";
                messages[recent] = ChatMessage.Assistant(recentText);

                ApiAgentRuntime runtime = BuildRuntime();
                await runtime.EnsureConversationBoundsAsync(1, messages, "launch prompt", CancellationToken.None).ConfigureAwait(false);

                AssertEqual("Reading the file.", messages[2].Content, "the visible text of an old turn stays");
                AssertEqual(ApiContextCompactor.CompactedReasoningNote, messages[4].Content, "a turn that was only reasoning becomes a note");
                AssertEqual(recentText, messages[recent].Content, "a recent turn is left whole");
            });

            await RunTest("A known context window sets the compaction thresholds from its token estimate", () =>
            {
                AssertEqual(ApiAgentRuntime.CompactionThresholdBytes, ApiAgentRuntime.CompactionThresholdBytesFor(null), "an unknown window keeps the default threshold");
                AssertEqual(ApiAgentRuntime.MaximumConversationBytes, ApiAgentRuntime.ForcedCompactionThresholdBytesFor(null), "an unknown window keeps the hard ceiling");
                AssertEqual(62914, ApiAgentRuntime.CompactionThresholdBytesFor(32768), "60% of 32768 tokens at 3.2 characters per token");
                AssertEqual(94371, ApiAgentRuntime.ForcedCompactionThresholdBytesFor(32768), "90% of 32768 tokens at 3.2 characters per token");
                AssertEqual(ApiAgentRuntime.MinimumWindowCompactionBytes, ApiAgentRuntime.CompactionThresholdBytesFor(1024), "a tiny window never drops below the floor");
                AssertEqual(ApiAgentRuntime.CompactionThresholdBytes, ApiAgentRuntime.CompactionThresholdBytesFor(2097152), "a huge window never rises above the default threshold");
                AssertEqual(6039797, ApiAgentRuntime.ForcedCompactionThresholdBytesFor(2097152), "90% of the largest window stays under the hard ceiling");
                AssertTrue(ApiAgentRuntime.ForcedCompactionThresholdBytesFor(2097152) <= ApiAgentRuntime.MaximumConversationBytes, "the forced pass never rises above the hard ceiling");
            });

            await RunTest("The endpoint's configured window wins over its discovered window", () =>
            {
                AssertNull(BuildRuntime().ContextWindowTokens, "an endpoint with no known window gives the runtime none");

                ModelEndpoint discovered = BuildEndpoint();
                discovered.DiscoveredContextLength = 40960;
                AssertEqual(40960, new ApiAgentRuntime(discovered, new LoggingModule()).ContextWindowTokens, "the discovered window applies when none is configured");

                ModelEndpoint configured = BuildEndpoint();
                configured.DiscoveredContextLength = 40960;
                configured.ContextLength = 16384;
                AssertEqual(16384, new ApiAgentRuntime(configured, new LoggingModule()).ContextWindowTokens, "the configured window wins");
            });

            await RunTest("A small window compacts a conversation the default threshold leaves whole", async () =>
            {
                List<ChatMessage> unbounded = BuildConversation(20, 8 * 1024);
                await BuildRuntime().EnsureConversationBoundsAsync(1, unbounded, "launch prompt", CancellationToken.None).ConfigureAwait(false);
                foreach (ChatMessage message in unbounded)
                    AssertFalse(IsCompacted(message), "about 160 KiB stays whole without a known window");

                ModelEndpoint small = BuildEndpoint();
                small.ContextLength = 32768;
                ApiAgentRuntime runtime = new ApiAgentRuntime(small, new LoggingModule());
                List<ChatMessage> bounded = BuildConversation(20, 8 * 1024);
                await runtime.EnsureConversationBoundsAsync(1, bounded, "launch prompt", CancellationToken.None).ConfigureAwait(false);
                int compacted = 0;
                foreach (ChatMessage message in bounded)
                    if (IsCompacted(message)) compacted++;
                AssertTrue(compacted > 0, "a 32768-token window compacts the same conversation");
                AssertTrue(MeasureBytes(bounded) < MeasureBytes(BuildConversation(20, 8 * 1024)), "the compacted conversation is smaller");
            });

            await RunTest("The native submit turn reads a submit answer and names only the submit tools", () =>
            {
                AssertTrue(NativeSubmitTurn.IsSubmitTool("armada_submit_verdict"), "the verdict tool is a submit tool");
                AssertFalse(NativeSubmitTurn.IsSubmitTool("armada_mission_status"), "another Armada tool is not");
                AssertFalse(NativeSubmitTurn.IsSubmitTool(null), "no name is not a submit tool");

                AssertTrue(NativeSubmitTurn.ReadAccepted("{\"SubmissionId\":\"ssb_1\",\"Kind\":\"Result\",\"Valid\":true,\"Errors\":[]}"), "a valid answer is accepted");
                AssertFalse(NativeSubmitTurn.ReadAccepted("{\"valid\":false,\"errors\":[\"report is missing the 'Coverage Added' section\"]}"), "an invalid answer is not");
                AssertFalse(NativeSubmitTurn.ReadAccepted("{\"Error\":\"A captain may submit only for its own mission.\",\"Code\":\"mission_mismatch\"}"), "a refusal is not");
                AssertFalse(NativeSubmitTurn.ReadAccepted("not json"), "unparseable text is not");

                string feedback = NativeSubmitTurn.Feedback("{\"Valid\":false,\"Errors\":[\"report is missing the 'Coverage Added' section\"]}");
                AssertContains("Coverage Added", feedback, "the feedback carries the validation error");

                string prompt = NativeSubmitTurn.Prompt(new List<string> { "armada_submit_result" }, null);
                AssertContains("armada_submit_result", prompt, "the turn names the offered tool");
                AssertContains("do not change its content", prompt, "the turn asks for the same content");
                string retry = NativeSubmitTurn.Prompt(new List<string> { "armada_submit_result" }, feedback);
                AssertContains("Armada refused your submission", retry, "a retry turn carries the refusal");
                AssertEqual(2, NativeSubmitTurn.MaxTurns, "at most two submit-only turns run");
            });
        }

        #region Private-Methods

        private static ModelEndpoint BuildEndpoint()
        {
            return new ModelEndpoint
            {
                Name = "compaction-test-endpoint",
                BaseUrl = "http://127.0.0.1:1/",
                Model = "test-model",
                Enabled = true
            };
        }

        private static ApiAgentRuntime BuildRuntime()
        {
            ModelEndpoint endpoint = new ModelEndpoint
            {
                Name = "compaction-test-endpoint",
                BaseUrl = "http://127.0.0.1:1/",
                Model = "test-model",
                Enabled = true
            };
            return new ApiAgentRuntime(endpoint, new LoggingModule());
        }

        private static bool IsCompacted(ChatMessage message)
        {
            return (message.Content ?? String.Empty).StartsWith(ApiAgentRuntime.CompactedToolResultMarker, StringComparison.Ordinal);
        }

        private static int MeasureBytes(List<ChatMessage> messages)
        {
            return System.Text.Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(messages));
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

        #endregion
    }
}
