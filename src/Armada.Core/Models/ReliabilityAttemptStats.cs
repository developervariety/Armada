namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using Armada.Core.Enums;

    /// <summary>
    /// Counts and durations of a set of production attempts. Rates are null when no attempt has ended, so an empty
    /// group never reads as zero percent.
    /// </summary>
    public sealed class ReliabilityAttemptStats
    {
        #region Public-Members

        /// <summary>Attempts in the group.</summary>
        public int Attempts { get; set; } = 0;

        /// <summary>Attempts whose process exited with code 0.</summary>
        public int Completed { get; set; } = 0;

        /// <summary>Attempts whose process exited with a non-zero or unknown code.</summary>
        public int Failed { get; set; } = 0;

        /// <summary>Attempts stopped, superseded or interrupted.</summary>
        public int Interrupted { get; set; } = 0;

        /// <summary>Attempts still running, or whose end was not observed.</summary>
        public int Running { get; set; } = 0;

        /// <summary>Completed divided by ended attempts, or null when none ended.</summary>
        public double? CompletionRate { get; set; } = null;

        /// <summary>Lower bound of the 95% Wilson interval of <see cref="CompletionRate"/>, or null when none ended.</summary>
        public double? CompletionRateLower95 { get; set; } = null;

        /// <summary>Median duration of ended attempts in milliseconds, or null.</summary>
        public long? MedianDurationMs { get; set; } = null;

        /// <summary>90th percentile duration of ended attempts in milliseconds, or null.</summary>
        public long? P90DurationMs { get; set; } = null;

        /// <summary>Sum of the durations of ended attempts in milliseconds.</summary>
        public long TotalDurationMs { get; set; } = 0;

        #endregion

        #region Public-Methods

        /// <summary>
        /// Count a set of attempts.
        /// </summary>
        /// <param name="rows">Attempts.</param>
        /// <returns>The statistics.</returns>
        public static ReliabilityAttemptStats From(IEnumerable<ReliabilityAttemptRow> rows)
        {
            if (rows == null) throw new ArgumentNullException(nameof(rows));
            ReliabilityAttemptStats stats = new ReliabilityAttemptStats();
            List<long> durations = new List<long>();
            foreach (ReliabilityAttemptRow row in rows)
            {
                stats.Attempts++;
                switch (row.Outcome)
                {
                    case MissionAttemptOutcomeEnum.Completed: stats.Completed++; break;
                    case MissionAttemptOutcomeEnum.Failed: stats.Failed++; break;
                    case MissionAttemptOutcomeEnum.Interrupted: stats.Interrupted++; break;
                    default: stats.Running++; break;
                }

                if (row.Outcome != MissionAttemptOutcomeEnum.Running && row.DurationMs.HasValue) durations.Add(row.DurationMs.Value);
            }

            int ended = stats.Completed + stats.Failed + stats.Interrupted;
            if (ended > 0)
            {
                stats.CompletionRate = Math.Round((double)stats.Completed / ended, 4);
                stats.CompletionRateLower95 = Math.Round(WilsonLowerBound(stats.Completed, ended), 4);
            }

            if (durations.Count > 0)
            {
                durations.Sort();
                stats.MedianDurationMs = Percentile(durations, 0.5);
                stats.P90DurationMs = Percentile(durations, 0.9);
                stats.TotalDurationMs = durations.Sum();
            }

            return stats;
        }

        /// <summary>
        /// Lower bound of the 95% Wilson score interval for a proportion.
        /// </summary>
        /// <param name="successes">Successes.</param>
        /// <param name="trials">Trials.</param>
        /// <returns>The lower bound, 0 when there are no trials.</returns>
        public static double WilsonLowerBound(int successes, int trials)
        {
            if (trials <= 0) return 0;
            if (successes <= 0) return 0;
            const double z = 1.959963984540054;
            double n = trials;
            double p = (double)Math.Min(successes, trials) / n;
            double denominator = 1 + z * z / n;
            double centre = p + z * z / (2 * n);
            double margin = z * Math.Sqrt(p * (1 - p) / n + z * z / (4 * n * n));
            return Math.Max(0, (centre - margin) / denominator);
        }

        /// <summary>
        /// Nearest-rank percentile of sorted values.
        /// </summary>
        /// <param name="sorted">Values in ascending order.</param>
        /// <param name="fraction">Percentile as a fraction, 0 to 1.</param>
        /// <returns>The value.</returns>
        public static long Percentile(IReadOnlyList<long> sorted, double fraction)
        {
            if (sorted == null || sorted.Count == 0) throw new ArgumentException("At least one value is required.", nameof(sorted));
            int rank = (int)Math.Ceiling(Math.Clamp(fraction, 0, 1) * sorted.Count);
            return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
        }

        #endregion
    }
}
