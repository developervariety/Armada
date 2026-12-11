namespace Armada.Core.Services
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using Armada.Core.Models;

    /// <summary>
    /// In-memory first-response observations per captain and per model endpoint, and the set of running missions
    /// that are over their stage time budget. The stage time sweep writes both; the first-response routes and the
    /// voyage blocker report read them. Nothing here is persisted.
    /// </summary>
    public static class StageTimeObservations
    {
        #region Private-Members

        private static readonly ConcurrentDictionary<string, Window> _Captains = new ConcurrentDictionary<string, Window>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, Window> _Endpoints = new ConcurrentDictionary<string, Window>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, StageOverBudgetEntry> _OverBudget = new ConcurrentDictionary<string, StageOverBudgetEntry>(StringComparer.Ordinal);
        private static int _WindowSize = 50;

        #endregion

        #region Public-Members

        /// <summary>
        /// Most runs kept per captain and per endpoint. Clamped to [5, 1000].
        /// </summary>
        public static int WindowSize
        {
            get => _WindowSize;
            set => _WindowSize = Math.Clamp(value, 5, 1000);
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Record a run that produced its first response.
        /// </summary>
        /// <param name="captainId">Captain identifier.</param>
        /// <param name="endpointId">Model endpoint identifier, or null.</param>
        /// <param name="elapsedMs">Milliseconds from process start to first output.</param>
        public static void RecordFirstResponse(string captainId, string? endpointId, long elapsedMs)
        {
            Record(captainId, endpointId, Math.Max(0, elapsedMs));
        }

        /// <summary>
        /// Record a run that reached its first-response timeout with no output.
        /// </summary>
        /// <param name="captainId">Captain identifier.</param>
        /// <param name="endpointId">Model endpoint identifier, or null.</param>
        public static void RecordTimeout(string captainId, string? endpointId)
        {
            Record(captainId, endpointId, null);
        }

        /// <summary>
        /// Summarize the window of one captain.
        /// </summary>
        /// <param name="captainId">Captain identifier.</param>
        /// <returns>The summary; empty when nothing was recorded.</returns>
        public static FirstResponseSummary SummarizeCaptain(string captainId)
        {
            return Summarize("captain", captainId, _Captains);
        }

        /// <summary>
        /// Summarize the window of one model endpoint.
        /// </summary>
        /// <param name="endpointId">Model endpoint identifier.</param>
        /// <returns>The summary; empty when nothing was recorded.</returns>
        public static FirstResponseSummary SummarizeEndpoint(string endpointId)
        {
            return Summarize("endpoint", endpointId, _Endpoints);
        }

        /// <summary>
        /// Mark a running mission as over its stage time budget.
        /// </summary>
        /// <param name="entry">Overrun entry.</param>
        public static void MarkOverBudget(StageOverBudgetEntry entry)
        {
            if (entry == null || String.IsNullOrWhiteSpace(entry.MissionId)) return;
            _OverBudget[entry.MissionId] = entry;
        }

        /// <summary>
        /// Clear a mission's overrun mark.
        /// </summary>
        /// <param name="missionId">Mission identifier.</param>
        public static void ClearOverBudget(string? missionId)
        {
            if (String.IsNullOrWhiteSpace(missionId)) return;
            _OverBudget.TryRemove(missionId, out _);
        }

        /// <summary>
        /// Read a mission's overrun mark.
        /// </summary>
        /// <param name="missionId">Mission identifier.</param>
        /// <returns>The entry, or null when the mission is not over budget.</returns>
        public static StageOverBudgetEntry? GetOverBudget(string? missionId)
        {
            if (String.IsNullOrWhiteSpace(missionId)) return null;
            return _OverBudget.TryGetValue(missionId, out StageOverBudgetEntry? entry) ? entry : null;
        }

        /// <summary>
        /// Identifiers of every mission with an overrun mark.
        /// </summary>
        /// <returns>The identifiers.</returns>
        public static List<string> OverBudgetMissionIds()
        {
            return _OverBudget.Keys.ToList();
        }

        /// <summary>
        /// Remove every observation and overrun mark. Used by tests.
        /// </summary>
        public static void Reset()
        {
            _Captains.Clear();
            _Endpoints.Clear();
            _OverBudget.Clear();
        }

        /// <summary>
        /// Percentile of a sorted list using the nearest-rank method.
        /// </summary>
        /// <param name="sorted">Values sorted ascending.</param>
        /// <param name="percentile">Percentile in (0, 100].</param>
        /// <returns>The value, or null for an empty list.</returns>
        public static long? Percentile(List<long> sorted, double percentile)
        {
            if (sorted == null || sorted.Count == 0) return null;
            double clamped = Math.Clamp(percentile, 0.0001, 100.0);
            int rank = (int)Math.Ceiling(clamped / 100.0 * sorted.Count);
            int index = Math.Clamp(rank - 1, 0, sorted.Count - 1);
            return sorted[index];
        }

        #endregion

        #region Private-Methods

        private static void Record(string captainId, string? endpointId, long? elapsedMs)
        {
            if (!String.IsNullOrWhiteSpace(captainId))
                _Captains.GetOrAdd(captainId, _ => new Window()).Add(elapsedMs, _WindowSize);
            if (!String.IsNullOrWhiteSpace(endpointId))
                _Endpoints.GetOrAdd(endpointId, _ => new Window()).Add(elapsedMs, _WindowSize);
        }

        private static FirstResponseSummary Summarize(string scope, string id, ConcurrentDictionary<string, Window> source)
        {
            FirstResponseSummary summary = new FirstResponseSummary { Scope = scope, Id = id ?? String.Empty, WindowSize = _WindowSize };
            if (String.IsNullOrWhiteSpace(id) || !source.TryGetValue(id, out Window? window)) return summary;
            List<long?> samples = window.Snapshot();
            List<long> responses = samples.Where(item => item.HasValue).Select(item => item!.Value).OrderBy(item => item).ToList();
            summary.Count = responses.Count;
            summary.Timeouts = samples.Count(item => !item.HasValue);
            summary.P50Ms = Percentile(responses, 50);
            summary.P95Ms = Percentile(responses, 95);
            return summary;
        }

        #endregion

        #region Private-Classes

        private sealed class Window
        {
            private readonly object _Lock = new object();
            private readonly Queue<long?> _Samples = new Queue<long?>();

            internal void Add(long? sample, int windowSize)
            {
                lock (_Lock)
                {
                    _Samples.Enqueue(sample);
                    while (_Samples.Count > windowSize) _Samples.Dequeue();
                }
            }

            internal List<long?> Snapshot()
            {
                lock (_Lock)
                {
                    return _Samples.ToList();
                }
            }
        }

        #endregion
    }
}
