namespace Armada.Runtimes
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// Builds the <c>agy</c> print-mode arguments for a headless captain run: stream-json output, the permission flag,
    /// the optional model and effort, and the prompt as the value of <c>--print</c>. The workspace is the process working
    /// directory, so no directory argument is passed. <c>agy</c> does not read a text prompt from stdin, so the prompt is
    /// one argument-list entry, never passed through a shell.
    /// </summary>
    public static class AntigravityCommandBuilder
    {
        #region Public-Members

        /// <summary>
        /// Flag that auto-approves every tool permission request. Without it, print mode reviews each request and
        /// soft-denies every tool call that needs approval.
        /// </summary>
        public const string SkipPermissionsFlag = "--dangerously-skip-permissions";

        /// <summary>
        /// Flag whose value is the prompt.
        /// </summary>
        public const string PrintFlag = "--print";

        #endregion

        #region Public-Methods

        /// <summary>
        /// Build the print-mode arguments.
        /// </summary>
        /// <param name="prompt">The prompt.</param>
        /// <param name="model">Model id, or null for the CLI default.</param>
        /// <param name="effort">Effort level (low, medium, high, xhigh, max), or null to omit the flag.</param>
        /// <param name="autoApprove">True to auto-approve tool permissions.</param>
        /// <returns>The arguments; the prompt is always last.</returns>
        /// <exception cref="ArgumentNullException">The prompt is null or empty.</exception>
        public static List<string> BuildPrintArguments(string prompt, string? model, string? effort, bool autoApprove)
        {
            if (String.IsNullOrEmpty(prompt)) throw new ArgumentNullException(nameof(prompt));

            List<string> args = new List<string>();
            args.Add("--output-format");
            args.Add("stream-json");
            if (autoApprove) args.Add(SkipPermissionsFlag);
            if (!String.IsNullOrWhiteSpace(model))
            {
                args.Add("--model");
                args.Add(model.Trim());
            }
            if (!String.IsNullOrWhiteSpace(effort))
            {
                args.Add("--effort");
                args.Add(effort.Trim().ToLowerInvariant());
            }

            // agy rejects "--print <value>" when the value looks like a flag; the attached form keeps such a prompt intact.
            if (prompt.StartsWith("-", StringComparison.Ordinal))
            {
                args.Add(PrintFlag + "=" + prompt);
            }
            else
            {
                args.Add(PrintFlag);
                args.Add(prompt);
            }

            return args;
        }

        /// <summary>
        /// Index of the print flag (the prompt) in an argument list, or -1.
        /// </summary>
        /// <param name="args">The arguments.</param>
        /// <returns>The index, or -1 when the list has no print flag.</returns>
        public static int IndexOfPrint(IReadOnlyList<string> args)
        {
            if (args == null) return -1;
            for (int i = args.Count - 1; i >= 0; i--)
            {
                string arg = args[i];
                if (String.Equals(arg, PrintFlag, StringComparison.Ordinal)
                    || arg.StartsWith(PrintFlag + "=", StringComparison.Ordinal))
                    return i;
            }

            return -1;
        }

        #endregion
    }
}
