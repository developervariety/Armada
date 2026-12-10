namespace Armada.Runtimes
{
    using System;
    using System.Collections.Generic;
    using System.Text.Json;
    using PolyPrompt.Models;

    /// <summary>
    /// Counts consecutive tool calls with the same name and arguments. From <see cref="Limit"/> identical calls
    /// in a row each result carries a corrective note; at twice the limit the run stops as degenerate output.
    /// </summary>
    public sealed class RepeatedToolCallGuard
    {
        #region Public-Members

        /// <summary>Default number of identical consecutive calls before the corrective note.</summary>
        public const int DefaultLimit = 3;

        /// <summary>
        /// Identical consecutive calls before the corrective note; the run stops at twice this number. Clamped to 2..20.
        /// </summary>
        public int Limit
        {
            get => _Limit;
            set => _Limit = Math.Clamp(value, 2, 20);
        }

        #endregion

        #region Private-Members

        private int _Limit = DefaultLimit;
        private string? _LastKey = null;
        private int _Count = 0;

        #endregion

        #region Public-Methods

        /// <summary>
        /// Record a call and return how many identical calls in a row it completes.
        /// </summary>
        /// <param name="call">Tool call about to run.</param>
        /// <returns>Consecutive identical calls, including this one.</returns>
        public int Observe(ToolCall call)
        {
            if (call == null) throw new ArgumentNullException(nameof(call));
            string key = CallKey(call);
            if (String.Equals(key, _LastKey, StringComparison.Ordinal))
            {
                _Count++;
            }
            else
            {
                _LastKey = key;
                _Count = 1;
            }

            return _Count;
        }

        /// <summary>
        /// Whether a consecutive count stops the run.
        /// </summary>
        /// <param name="count">Count from <see cref="Observe"/>.</param>
        /// <returns>True at twice the limit or more.</returns>
        public bool IsExhausted(int count)
        {
            return count >= _Limit * 2;
        }

        /// <summary>
        /// The corrective note added to a repeated call's result, or null below the limit.
        /// </summary>
        /// <param name="toolName">Tool name.</param>
        /// <param name="count">Count from <see cref="Observe"/>.</param>
        /// <returns>Note text, or null.</returns>
        public string? Note(string? toolName, int count)
        {
            if (count < _Limit) return null;
            return "[armada] You have called " + (toolName ?? String.Empty) + " with identical arguments " + count
                + " times in a row. The result will not change. Use it, try a different approach, or finish the task. The run stops at "
                + (_Limit * 2) + " identical calls.";
        }

        /// <summary>
        /// Key that is equal for two calls with the same name and the same arguments, whatever the key order.
        /// </summary>
        /// <param name="call">Tool call.</param>
        /// <returns>Comparison key.</returns>
        public static string CallKey(ToolCall call)
        {
            if (call == null) throw new ArgumentNullException(nameof(call));
            string args = String.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson.Trim();
            try
            {
                Dictionary<string, object?>? parsed = JsonSerializer.Deserialize<Dictionary<string, object?>>(args);
                if (parsed != null) args = JsonSerializer.Serialize(new SortedDictionary<string, object?>(parsed, StringComparer.Ordinal));
            }
            catch (JsonException)
            {
                // Arguments that are not a JSON object compare as their raw text.
            }

            return (call.Name ?? String.Empty) + "\n" + args;
        }

        #endregion
    }
}
