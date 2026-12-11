namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Runtime.InteropServices;
    using System.Text;
    using System.Text.RegularExpressions;
    using Armada.Core.Models;

    /// <summary>
    /// Decides whether two disjoint-slice plan slices may run at the same time. Two slices run together only when
    /// neither depends on the other, both declare owned paths, their owned paths do not overlap, and neither owns what
    /// the other reads. Paths are repository-relative paths or globs (<c>*</c>, <c>**</c>, <c>?</c>); a path without
    /// a glob also covers everything below it. Comparison ignores case on Windows and macOS.
    /// </summary>
    public static class SliceOwnershipGate
    {
        #region Public-Members

        /// <summary>
        /// The repository folder that holds orchestration state. A slice may never own a path under it.
        /// </summary>
        public const string OrchestrationFolder = ".armada";

        #endregion

        #region Private-Members

        private static readonly bool _IgnoreCase = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        #endregion

        #region Public-Methods

        /// <summary>
        /// Normalize one path: forward slashes, no leading "./" or "/", no trailing "/", no empty or ".." segments.
        /// </summary>
        /// <param name="path">Path or glob.</param>
        /// <returns>The normalized path, or null when it is empty, absolute outside the repository, or climbs out of it.</returns>
        public static string? NormalizePath(string? path)
        {
            if (String.IsNullOrWhiteSpace(path)) return null;
            string text = path.Trim().Replace('\\', '/');
            if (text.Length >= 2 && text[1] == ':') return null;
            while (text.StartsWith("./", StringComparison.Ordinal)) text = text.Substring(2);
            text = text.TrimStart('/').TrimEnd('/');
            if (text.Length == 0) return null;
            List<string> segments = new List<string>();
            foreach (string segment in text.Split('/'))
            {
                if (segment.Length == 0 || segment == ".") continue;
                if (segment == "..") return null;
                segments.Add(segment);
            }

            return segments.Count == 0 ? null : String.Join("/", segments);
        }

        /// <summary>
        /// Normalize a list of paths, dropping invalid and duplicate entries.
        /// </summary>
        /// <param name="paths">Paths or globs, or null.</param>
        /// <returns>The normalized list; empty for null.</returns>
        public static List<string> NormalizeList(List<string>? paths)
        {
            List<string> normalized = new List<string>();
            if (paths == null) return normalized;
            StringComparer comparer = _IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            foreach (string? path in paths)
            {
                string? value = NormalizePath(path);
                if (value != null && !normalized.Contains(value, comparer)) normalized.Add(value);
            }

            return normalized;
        }

        /// <summary>
        /// Whether a normalized path is the orchestration folder or lies under it.
        /// </summary>
        /// <param name="normalizedPath">Normalized path.</param>
        /// <returns>True for an orchestration path.</returns>
        public static bool IsOrchestrationPath(string normalizedPath)
        {
            if (String.IsNullOrEmpty(normalizedPath)) return false;
            string[] segments = normalizedPath.Split('/');
            int firstNonWildcard = 0;
            while (firstNonWildcard < segments.Length && segments[firstNonWildcard] == "**")
                firstNonWildcard++;

            if (firstNonWildcard >= segments.Length) return false;

            if (firstNonWildcard == 0)
            {
                string first = segments[0];
                if (HasGlob(first)) return Matches(first, OrchestrationFolder, true);
                return String.Equals(first, OrchestrationFolder, StringComparison.OrdinalIgnoreCase);
            }

            // A leading "**" matches zero or more directories, so an explicit ".armada" segment (or a non-bare-wildcard
            // glob right after "**" matching ".armada") targets ".armada/" at depth 0, while "**/*.cs" and "**/*" do not.
            for (int i = firstNonWildcard; i < segments.Length; i++)
            {
                string segment = segments[i];
                if (String.Equals(segment, OrchestrationFolder, StringComparison.OrdinalIgnoreCase)) return true;
                if (i == firstNonWildcard && HasGlob(segment) && segment != "*" && segment != "**"
                    && Matches(segment, OrchestrationFolder, true))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Whether two paths or globs can name a common file.
        /// </summary>
        /// <param name="left">First normalized path or glob.</param>
        /// <param name="right">Second normalized path or glob.</param>
        /// <returns>True when they overlap.</returns>
        public static bool Overlaps(string left, string right)
        {
            return Overlaps(left, right, _IgnoreCase);
        }

        /// <summary>
        /// Whether two paths or globs can name a common file, with an explicit case rule.
        /// </summary>
        /// <param name="left">First normalized path or glob.</param>
        /// <param name="right">Second normalized path or glob.</param>
        /// <param name="ignoreCase">True to ignore case.</param>
        /// <returns>True when they overlap.</returns>
        public static bool Overlaps(string left, string right, bool ignoreCase)
        {
            if (String.IsNullOrEmpty(left) || String.IsNullOrEmpty(right)) return false;
            string[] a = left.Split('/');
            string[] b = right.Split('/');
            return SegmentsOverlap(a, 0, b, 0, ignoreCase);
        }

        /// <summary>
        /// Whether two slices may run at the same time, with the reason when they may not.
        /// </summary>
        /// <param name="candidate">Slice that wants to start.</param>
        /// <param name="running">Slice already running.</param>
        /// <param name="reason">Why they may not run together, or null.</param>
        /// <returns>True when they may run together.</returns>
        public static bool CanRunTogether(Mission candidate, Mission running, out string? reason)
        {
            if (candidate == null) throw new ArgumentNullException(nameof(candidate));
            if (running == null) throw new ArgumentNullException(nameof(running));
            reason = null;
            if (String.Equals(candidate.DependsOnMissionId, running.Id, StringComparison.Ordinal)
                || String.Equals(running.DependsOnMissionId, candidate.Id, StringComparison.Ordinal))
            {
                reason = "one slice depends on the other";
                return false;
            }

            List<string> candidateOwned = NormalizeList(candidate.OwnedPaths);
            List<string> runningOwned = NormalizeList(running.OwnedPaths);
            if (candidateOwned.Count == 0 || runningOwned.Count == 0)
            {
                reason = candidateOwned.Count == 0 ? "the slice declares no owned paths" : "running slice " + running.Id + " declares no owned paths";
                return false;
            }

            string? conflict = FindOverlap(candidateOwned, runningOwned);
            if (conflict != null)
            {
                reason = "owned paths overlap (" + conflict + ")";
                return false;
            }

            conflict = FindOverlap(candidateOwned, NormalizeList(running.ReadsPaths));
            if (conflict != null)
            {
                reason = "the slice owns what running slice " + running.Id + " reads (" + conflict + ")";
                return false;
            }

            conflict = FindOverlap(runningOwned, NormalizeList(candidate.ReadsPaths));
            if (conflict != null)
            {
                reason = "running slice " + running.Id + " owns what the slice reads (" + conflict + ")";
                return false;
            }

            return true;
        }

        #endregion

        #region Private-Methods

        private static string? FindOverlap(List<string> left, List<string> right)
        {
            foreach (string a in left)
            {
                foreach (string b in right)
                {
                    if (Overlaps(a, b)) return a + " / " + b;
                }
            }

            return null;
        }

        // Two patterns overlap when some path matches both. A path that ends before the other is a folder that
        // contains it, so a shorter plain path overlaps everything below it.
        private static bool SegmentsOverlap(string[] a, int i, string[] b, int j, bool ignoreCase)
        {
            if (i == a.Length || j == b.Length) return true;
            if (a[i] == "**")
                return SegmentsOverlap(a, i + 1, b, j, ignoreCase) || SegmentsOverlap(a, i, b, j + 1, ignoreCase);
            if (b[j] == "**")
                return SegmentsOverlap(a, i, b, j + 1, ignoreCase) || SegmentsOverlap(a, i + 1, b, j, ignoreCase);
            if (!SegmentOverlaps(a[i], b[j], ignoreCase)) return false;
            return SegmentsOverlap(a, i + 1, b, j + 1, ignoreCase);
        }

        private static bool SegmentOverlaps(string left, string right, bool ignoreCase)
        {
            bool leftGlob = HasGlob(left);
            bool rightGlob = HasGlob(right);
            StringComparison comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!leftGlob && !rightGlob) return String.Equals(left, right, comparison);
            if (!rightGlob) return Matches(left, right, ignoreCase);
            if (!leftGlob) return Matches(right, left, ignoreCase);

            // Two globs in one segment: compare the literal text before the first wildcard and after the last one.
            // That never misses a real overlap; it can report one for unusual patterns, which only serializes slices.
            string leftPrefix = LiteralPrefix(left);
            string rightPrefix = LiteralPrefix(right);
            string leftSuffix = LiteralSuffix(left);
            string rightSuffix = LiteralSuffix(right);
            bool prefixes = leftPrefix.StartsWith(rightPrefix, comparison) || rightPrefix.StartsWith(leftPrefix, comparison);
            bool suffixes = leftSuffix.EndsWith(rightSuffix, comparison) || rightSuffix.EndsWith(leftSuffix, comparison);
            return prefixes && suffixes;
        }

        private static bool Matches(string glob, string literal, bool ignoreCase)
        {
            StringBuilder pattern = new StringBuilder("^");
            foreach (char c in glob)
            {
                if (c == '*') pattern.Append("[^/]*");
                else if (c == '?') pattern.Append("[^/]");
                else pattern.Append(Regex.Escape(c.ToString()));
            }

            pattern.Append('$');
            return Regex.IsMatch(literal, pattern.ToString(), ignoreCase ? RegexOptions.IgnoreCase | RegexOptions.CultureInvariant : RegexOptions.CultureInvariant);
        }

        private static bool HasGlob(string segment) => segment.IndexOf('*') >= 0 || segment.IndexOf('?') >= 0;

        private static string LiteralPrefix(string segment)
        {
            int index = segment.IndexOfAny(new[] { '*', '?' });
            return index < 0 ? segment : segment.Substring(0, index);
        }

        private static string LiteralSuffix(string segment)
        {
            int index = segment.LastIndexOfAny(new[] { '*', '?' });
            return index < 0 ? segment : segment.Substring(index + 1);
        }

        #endregion
    }
}
