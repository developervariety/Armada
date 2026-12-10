namespace Armada.Runtimes.Tools
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Text.RegularExpressions;

    /// <summary>
    /// Finds the display line numbers that read_file puts before each line when a model copies them into an
    /// edit. The check is conservative: old text counts as prefixed only when it does not match the file but
    /// matches once the numbers are removed, and new text counts only when every line has the six-wide
    /// read_file prefix with consecutive numbers and the file itself has no such lines.
    /// </summary>
    public static class LineNumberPrefix
    {
        #region Public-Members

        /// <summary>
        /// Error code a tool returns when its text arguments carry read_file line numbers.
        /// </summary>
        public const string ErrorCode = "line_number_prefix";

        #endregion

        #region Private-Members

        private static readonly Regex _Prefix = new Regex(@"^(?<pad> *)(?<num>\d{1,9})(\t|$)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        #endregion

        #region Public-Methods

        /// <summary>
        /// Whether old text was copied with read_file line numbers: it does not occur in the file, every line
        /// starts with a number and a tab, and the text without those prefixes does occur.
        /// </summary>
        /// <param name="lfContent">File content with LF line endings.</param>
        /// <param name="lfOldString">Old text with LF line endings.</param>
        /// <returns>True when the old text carries line-number prefixes.</returns>
        public static bool OldStringHasPrefixes(string lfContent, string lfOldString)
        {
            if (lfContent == null) throw new ArgumentNullException(nameof(lfContent));
            if (lfOldString == null) throw new ArgumentNullException(nameof(lfOldString));
            if (lfOldString.Length == 0 || lfContent.Contains(lfOldString, StringComparison.Ordinal)) return false;
            if (!AllLinesPrefixed(lfOldString, false, out List<long> _)) return false;
            string stripped = Strip(lfOldString);
            return stripped.Length > 0 && lfContent.Contains(stripped, StringComparison.Ordinal);
        }

        /// <summary>
        /// Whether new text was copied with read_file line numbers: every non-empty line has the six-wide
        /// prefix and a tab, the numbers are consecutive, and the file has no line of that shape.
        /// </summary>
        /// <param name="lfContent">Current file content with LF line endings; empty for a new file.</param>
        /// <param name="lfNewText">New text with LF line endings.</param>
        /// <returns>True when the new text carries line-number prefixes.</returns>
        public static bool NewTextHasPrefixes(string lfContent, string lfNewText)
        {
            if (lfContent == null) throw new ArgumentNullException(nameof(lfContent));
            if (lfNewText == null) throw new ArgumentNullException(nameof(lfNewText));
            if (!AllLinesPrefixed(lfNewText, true, out List<long> numbers)) return false;
            for (int i = 1; i < numbers.Count; i++)
            {
                if (numbers[i] != numbers[i - 1] + 1) return false;
            }

            foreach (string line in lfContent.Split('\n'))
            {
                if (_Prefix.IsMatch(line) && line.Contains('\t')) return false;
            }

            return true;
        }

        /// <summary>
        /// Remove a leading line number and tab from each line that has one.
        /// </summary>
        /// <param name="lfText">Text with LF line endings.</param>
        /// <returns>Text without line-number prefixes.</returns>
        public static string Strip(string lfText)
        {
            if (lfText == null) throw new ArgumentNullException(nameof(lfText));
            string[] lines = lfText.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                Match match = _Prefix.Match(lines[i]);
                if (match.Success) lines[i] = lines[i].Substring(match.Length);
            }

            return String.Join("\n", lines);
        }

        /// <summary>
        /// The message a tool returns with <see cref="ErrorCode"/>.
        /// </summary>
        /// <param name="argumentName">Argument that carried the prefixes.</param>
        /// <param name="resendArguments">Arguments the model must send again without prefixes.</param>
        /// <returns>Message the model can act on.</returns>
        public static string Message(string argumentName, string resendArguments = "old_string and new_string")
        {
            return argumentName + " starts each line with a read_file line number and tab (for example \"    12\\t\"). "
                + "read_file adds those numbers for display; they are not in the file. Send the call again with the leading number "
                + "and tab removed from every line of " + resendArguments + ".";
        }

        #endregion

        #region Private-Methods

        private static bool AllLinesPrefixed(string lfText, bool requireReadFileWidth, out List<long> numbers)
        {
            numbers = new List<long>();
            string[] lines = lfText.Split('\n');
            foreach (string line in lines)
            {
                if (line.Length == 0) continue;
                Match match = _Prefix.Match(line);
                if (!match.Success) return false;
                int width = match.Groups["pad"].Length + match.Groups["num"].Length;
                if (requireReadFileWidth && (width != 6 || !line.Contains('\t'))) return false;
                numbers.Add(Int64.Parse(match.Groups["num"].Value, CultureInfo.InvariantCulture));
            }

            return numbers.Count > 0;
        }

        #endregion
    }
}
