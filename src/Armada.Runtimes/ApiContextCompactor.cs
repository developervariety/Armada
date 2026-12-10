namespace Armada.Runtimes
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Text;
    using System.Text.Json;
    using PolyPrompt.Models;

    /// <summary>
    /// Shrinks old assistant turns when the API runtime compacts its conversation. The file text in an old
    /// write_file, edit_file or multi_edit call is replaced by its path and a size note, because the file on disk
    /// holds the current text and the call already ran. Reasoning markup that leaked into old assistant text is
    /// removed. Every message and every tool call stays, so the call and result pairing a provider requires is kept.
    /// </summary>
    public static class ApiContextCompactor
    {
        #region Public-Members

        /// <summary>Arguments shorter than this many characters are left whole.</summary>
        public const int MinimumCompactedLength = 600;

        /// <summary>Text of the note that replaces removed file text.</summary>
        public const string CompactedArgumentsMarker = "Armada removed the file text of this earlier call to keep the conversation inside the context limit";

        /// <summary>Text that replaces an old assistant turn that held only reasoning.</summary>
        public const string CompactedReasoningNote = "[Armada removed this earlier reasoning to keep the conversation inside the context limit.]";

        /// <summary>Key the removed bytes of reasoning are counted under in a compaction record.</summary>
        public const string ReasoningRecordKey = "assistant_reasoning";

        #endregion

        #region Public-Methods

        /// <summary>
        /// Compact the assistant turns before an index.
        /// </summary>
        /// <param name="messages">Conversation; mutated in place.</param>
        /// <param name="endExclusive">First index that stays whole; the turns before it are old.</param>
        /// <param name="removedBytesByKey">Receives the UTF-8 bytes removed per tool name, and reasoning under
        /// <see cref="ReasoningRecordKey"/>; may be null.</param>
        /// <returns>Number of assistant turns that changed.</returns>
        public static int CompactAssistantTurns(List<ChatMessage> messages, int endExclusive, Dictionary<string, long>? removedBytesByKey)
        {
            if (messages == null) throw new ArgumentNullException(nameof(messages));
            int end = Math.Min(endExclusive, messages.Count);
            int changed = 0;
            // The first two messages are the system prompt and the launch prompt and are never assistant turns.
            for (int index = 2; index < end; index++)
            {
                ChatMessage message = messages[index];
                if (!String.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase)) continue;

                long removedHere = 0;
                if (message.ToolCalls != null)
                {
                    foreach (ToolCall call in message.ToolCalls)
                    {
                        long removed = CompactArguments(call);
                        if (removed <= 0) continue;
                        removedHere += removed;
                        Add(removedBytesByKey, String.IsNullOrWhiteSpace(call.Name) ? "tool" : call.Name, removed);
                    }
                }

                long reasoning = CompactReasoning(message);
                if (reasoning > 0)
                {
                    removedHere += reasoning;
                    Add(removedBytesByKey, ReasoningRecordKey, reasoning);
                }

                if (removedHere > 0) changed++;
            }

            return changed;
        }

        /// <summary>
        /// Replace the file text in a write_file, edit_file or multi_edit call with its path and a size note.
        /// Other tools, short arguments, arguments that are not a JSON object and arguments already compacted are left alone.
        /// </summary>
        /// <param name="call">Tool call; its arguments are replaced in place.</param>
        /// <returns>UTF-8 bytes removed, or zero.</returns>
        public static long CompactArguments(ToolCall call)
        {
            if (call == null) throw new ArgumentNullException(nameof(call));
            string json = call.ArgumentsJson ?? String.Empty;
            if (json.Length < MinimumCompactedLength || !IsWriteTool(call.Name) || json.Contains(CompactedArgumentsMarker, StringComparison.Ordinal)) return 0;

            CompactableToolArguments? args;
            try
            {
                args = JsonSerializer.Deserialize<CompactableToolArguments>(json);
            }
            catch (JsonException)
            {
                return 0;
            }

            if (args == null) return 0;

            long bodyCharacters = Length(args.Content) + Length(args.OldString) + Length(args.NewString);
            int edits = 0;
            if (args.Edits != null)
            {
                foreach (CompactableToolArguments edit in args.Edits)
                {
                    if (edit == null) continue;
                    edits++;
                    bodyCharacters += Length(edit.OldString) + Length(edit.NewString);
                }
            }

            if (bodyCharacters == 0) return 0;

            CompactedToolArguments compacted = new CompactedToolArguments
            {
                FilePath = args.FilePath,
                Note = CompactedArgumentsMarker + ": " + bodyCharacters.ToString(CultureInfo.InvariantCulture) + " characters"
                    + (edits > 0 ? " in " + edits.ToString(CultureInfo.InvariantCulture) + " edits" : String.Empty)
                    + ". The call ran; read the file if you need its current text."
            };
            string replacement = JsonSerializer.Serialize(compacted);
            int before = Encoding.UTF8.GetByteCount(json);
            int after = Encoding.UTF8.GetByteCount(replacement);
            if (after >= before) return 0;
            call.ArgumentsJson = replacement;
            return before - after;
        }

        /// <summary>
        /// Remove reasoning markup from an assistant turn's text. A turn left with no text keeps its tool calls and no
        /// content; a turn with neither gets <see cref="CompactedReasoningNote"/>.
        /// </summary>
        /// <param name="message">Assistant message; its content is replaced in place.</param>
        /// <returns>UTF-8 bytes removed, or zero.</returns>
        public static long CompactReasoning(ChatMessage message)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));
            string text = message.Content ?? String.Empty;
            if (text.Length == 0 || !HasReasoning(text)) return 0;
            string stripped = ApiAgentRuntime.StripReasoningMarkup(text);
            bool hasCalls = message.ToolCalls != null && message.ToolCalls.Count > 0;
            if (stripped.Length == 0 && !hasCalls) stripped = CompactedReasoningNote;
            int before = Encoding.UTF8.GetByteCount(text);
            int after = Encoding.UTF8.GetByteCount(stripped);
            if (after >= before) return 0;
            message.Content = stripped.Length == 0 ? null : stripped;
            return before - after;
        }

        /// <summary>
        /// Whether text holds reasoning markup: an opening or a closing think tag.
        /// </summary>
        /// <param name="text">Assistant text.</param>
        /// <returns>True when the text holds reasoning markup.</returns>
        public static bool HasReasoning(string? text)
        {
            if (String.IsNullOrEmpty(text)) return false;
            return text!.IndexOf("<think", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("</think", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        #endregion

        #region Private-Methods

        private static bool IsWriteTool(string? name)
        {
            return String.Equals(name, "write_file", StringComparison.Ordinal)
                || String.Equals(name, "edit_file", StringComparison.Ordinal)
                || String.Equals(name, "multi_edit", StringComparison.Ordinal);
        }

        private static long Length(string? text)
        {
            return text?.Length ?? 0;
        }

        private static void Add(Dictionary<string, long>? totals, string key, long value)
        {
            if (totals == null) return;
            totals.TryGetValue(key, out long prior);
            totals[key] = prior + value;
        }

        #endregion
    }
}
