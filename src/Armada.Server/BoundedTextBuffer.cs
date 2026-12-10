namespace Armada.Server
{
    using System;
    using System.Text;

    /// <summary>
    /// Helper for keeping live text buffers bounded without dropping all early context.
    /// </summary>
    internal static class BoundedTextBuffer
    {
        #region Public-Members

        /// <summary>
        /// Marker placed between the retained head and the retained tail of a trimmed buffer.
        /// </summary>
        public const string TruncationMarker = "\n[...output truncated...]\n";

        /// <summary>
        /// Share of the cap, in percent, a trimmed buffer keeps. Trimming below the cap leaves room for later lines,
        /// so a full buffer is trimmed once per quarter of the cap instead of on every line.
        /// </summary>
        public const int TrimWatermarkPercent = 75;

        #endregion

        #region Public-Methods

        /// <summary>
        /// Append a line and keep the buffer at or under <paramref name="maxChars"/>.
        /// </summary>
        /// <param name="builder">Buffer.</param>
        /// <param name="line">Line to append.</param>
        /// <param name="maxChars">Cap in characters.</param>
        public static void AppendLine(StringBuilder builder, string line, int maxChars)
        {
            if (builder == null) throw new ArgumentNullException(nameof(builder));
            if (maxChars < 1) throw new ArgumentOutOfRangeException(nameof(maxChars));

            if (builder.Length > 0) builder.AppendLine();
            builder.Append(line ?? String.Empty);
            Trim(builder, maxChars);
        }

        /// <summary>
        /// Trim a buffer over <paramref name="maxChars"/> to its head, one <see cref="TruncationMarker"/> and its most
        /// recent tail. The head keeps the same size on every trim, so the early context is stable; the tail is cut so
        /// the buffer holds <see cref="TrimWatermarkPercent"/> percent of the cap. The trim works in place and removes
        /// the marker of an earlier trim with the dropped middle, so the buffer holds exactly one marker.
        /// </summary>
        /// <param name="builder">Buffer.</param>
        /// <param name="maxChars">Cap in characters.</param>
        public static void Trim(StringBuilder builder, int maxChars)
        {
            if (builder == null) throw new ArgumentNullException(nameof(builder));
            if (maxChars < 1) throw new ArgumentOutOfRangeException(nameof(maxChars));
            if (builder.Length <= maxChars) return;

            int markerLength = TruncationMarker.Length;
            if (maxChars <= markerLength)
            {
                builder.Clear();
                builder.Append(TruncationMarker);
                return;
            }

            int headChars = (maxChars - markerLength) / 2;
            int target = Math.Max(headChars + markerLength, (int)((long)maxChars * TrimWatermarkPercent / 100));
            int tailChars = Math.Max(0, target - headChars - markerLength);
            int removeCount = builder.Length - headChars - tailChars;
            builder.Remove(headChars, removeCount);
            builder.Insert(headChars, TruncationMarker);
        }

        #endregion
    }
}
