namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Text.RegularExpressions;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Settings;

    /// <summary>
    /// Measures an Architect request before planning, without a model call: the existing files and lines the request
    /// names, the paths it names that do not exist yet, the repository's tracked file count and the size of its recent
    /// commits. It returns Small, Medium or Large, which sets how many slices the plan may have.
    /// </summary>
    public static class ArchitectSizeProbe
    {
        #region Public-Members

        /// <summary>Most named paths measured from one request.</summary>
        public const int MaximumNamedPaths = 64;

        /// <summary>Named files and new paths at or below which a request is Small (with few lines).</summary>
        public const int SmallPathLimit = 2;

        /// <summary>Named lines at or below which a request with few paths is Small.</summary>
        public const int SmallLineLimit = 400;

        /// <summary>Named files and new paths at or above which a request is Large.</summary>
        public const int LargePathLimit = 8;

        /// <summary>Named lines at or above which a request is Large.</summary>
        public const int LargeLineLimit = 3000;

        /// <summary>Request characters at or above which a request that names no path is Large.</summary>
        public const int LargeRequestCharacters = 6000;

        /// <summary>Request characters at or below which a request that names no path can be Small.</summary>
        public const int SmallRequestCharacters = 1200;

        /// <summary>Tracked files at or above which a repository counts as large.</summary>
        public const int LargeRepositoryFiles = 20000;

        #endregion

        #region Private-Members

        private static readonly Regex _PathPattern = new Regex(
            @"(?<![\w/.:-])(?:\.{0,2}/)?(?:[A-Za-z0-9_\-.]+/)*[A-Za-z0-9_\-]+\.[A-Za-z0-9]{1,8}(?![\w/])|(?<![\w/.:-])(?:[A-Za-z0-9_\-.]+/)+[A-Za-z0-9_\-.]*(?![\w/])",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly TimeSpan _GitTimeout = TimeSpan.FromSeconds(15);

        #endregion

        #region Public-Methods

        /// <summary>
        /// Read the repository paths a request names. URLs and version-like tokens are left out.
        /// </summary>
        /// <param name="requestText">Request text.</param>
        /// <returns>Normalized repository-relative paths, at most <see cref="MaximumNamedPaths"/>.</returns>
        public static List<string> ExtractPaths(string? requestText)
        {
            List<string> paths = new List<string>();
            if (String.IsNullOrWhiteSpace(requestText)) return paths;
            string text = Regex.Replace(requestText, @"[a-zA-Z][a-zA-Z0-9+.-]*://\S+", " ");
            foreach (Match match in _PathPattern.Matches(text))
            {
                string token = match.Value.Trim().TrimEnd('.', ',', ';', ':', ')');
                if (token.Length < 3 || Regex.IsMatch(token, @"^v?\d+(\.\d+)+$")) continue;
                if (!token.Contains('/') && !LooksLikeFileName(token)) continue;
                string? normalized = SliceOwnershipGate.NormalizePath(token);
                if (normalized == null || normalized.Contains('*')) continue;
                if (!paths.Contains(normalized, StringComparer.Ordinal)) paths.Add(normalized);
                if (paths.Count >= MaximumNamedPaths) break;
            }

            return paths;
        }

        /// <summary>
        /// Measure a request against a local repository checkout. A missing or remote checkout measures the text only.
        /// </summary>
        /// <param name="requestText">Request text.</param>
        /// <param name="repositoryRoot">Local checkout root, or null.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The result.</returns>
        public static async Task<ArchitectSizeProbeResult> MeasureAsync(string? requestText, string? repositoryRoot, CancellationToken token = default)
        {
            ArchitectSizeProbeResult result = new ArchitectSizeProbeResult { RequestCharacters = requestText?.Length ?? 0 };
            List<string> named = ExtractPaths(requestText);
            bool local = !String.IsNullOrWhiteSpace(repositoryRoot) && Directory.Exists(repositoryRoot);
            foreach (string path in named)
            {
                if (!local) { result.NewPaths.Add(path); continue; }
                string full = Path.GetFullPath(Path.Combine(repositoryRoot!, path));
                if (!full.StartsWith(Path.GetFullPath(repositoryRoot!), StringComparison.Ordinal)) continue;
                if (File.Exists(full))
                {
                    result.NamedFiles.Add(path);
                    result.NamedLines += CountLines(full);
                }
                else if (Directory.Exists(full))
                {
                    result.NamedFiles.Add(path + "/");
                }
                else
                {
                    result.NewPaths.Add(path);
                }
            }

            if (local)
            {
                result.RepositoryFiles = await CountTrackedFilesAsync(repositoryRoot!, token).ConfigureAwait(false);
                result.RecentDiffMedianLines = await ReadRecentDiffMedianAsync(repositoryRoot!, token).ConfigureAwait(false);
            }

            Classify(result);
            return result;
        }

        /// <summary>
        /// Choose the size class from measured figures. Named paths decide first; a request that names none is judged
        /// by its length and the size of recent commits, and a very large repository moves a Small one to Medium.
        /// </summary>
        /// <param name="result">Measured figures; its size and reason are set.</param>
        public static void Classify(ArchitectSizeProbeResult result)
        {
            if (result == null) throw new ArgumentNullException(nameof(result));
            int paths = result.NamedFiles.Count + result.NewPaths.Count;
            if (paths > 0)
            {
                if (paths >= LargePathLimit || result.NamedLines >= LargeLineLimit)
                {
                    result.Size = ArchitectPlanSizeEnum.Large;
                    result.Reason = "the request names " + paths + " paths with " + result.NamedLines + " existing lines";
                }
                else if (paths <= SmallPathLimit && result.NamedLines <= SmallLineLimit)
                {
                    result.Size = ArchitectPlanSizeEnum.Small;
                    result.Reason = "the request names " + paths + " path(s) with " + result.NamedLines + " existing lines";
                }
                else
                {
                    result.Size = ArchitectPlanSizeEnum.Medium;
                    result.Reason = "the request names " + paths + " paths with " + result.NamedLines + " existing lines";
                }

                return;
            }

            int? recent = result.RecentDiffMedianLines;
            if (result.RequestCharacters >= LargeRequestCharacters || (recent.HasValue && recent.Value >= 1000))
            {
                result.Size = ArchitectPlanSizeEnum.Large;
                result.Reason = "the request names no path; it is " + result.RequestCharacters + " characters long"
                    + (recent.HasValue ? " and recent commits change a median of " + recent.Value + " lines" : String.Empty);
                return;
            }

            bool shortRequest = result.RequestCharacters <= SmallRequestCharacters && (!recent.HasValue || recent.Value <= 100);
            bool largeRepository = result.RepositoryFiles.HasValue && result.RepositoryFiles.Value >= LargeRepositoryFiles;
            result.Size = shortRequest && !largeRepository ? ArchitectPlanSizeEnum.Small : ArchitectPlanSizeEnum.Medium;
            result.Reason = "the request names no path; it is " + result.RequestCharacters + " characters long"
                + (recent.HasValue ? ", recent commits change a median of " + recent.Value + " lines" : String.Empty)
                + (largeRepository ? ", and the repository tracks " + result.RepositoryFiles!.Value + " files" : String.Empty);
        }

        /// <summary>
        /// The slice cap for a plan: the pipeline's own cap when it sets one (0 means no cap), otherwise the server cap
        /// for the size class.
        /// </summary>
        /// <param name="settings">Server settings.</param>
        /// <param name="pipeline">The voyage's pipeline, or null.</param>
        /// <param name="size">Size class.</param>
        /// <param name="source">"pipeline" or "server".</param>
        /// <returns>The cap; 0 means no cap.</returns>
        public static int ResolveSliceCap(ArmadaSettings settings, Pipeline? pipeline, ArchitectPlanSizeEnum size, out string source)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (pipeline?.MaxArchitectSlices != null)
            {
                source = "pipeline";
                return Math.Max(0, pipeline.MaxArchitectSlices.Value);
            }

            source = "server";
            switch (size)
            {
                case ArchitectPlanSizeEnum.Small: return settings.ArchitectSliceCapSmall;
                case ArchitectPlanSizeEnum.Large: return settings.ArchitectSliceCapLarge;
                default: return settings.ArchitectSliceCapMedium;
            }
        }

        /// <summary>
        /// Render the Sizing section of an Architect brief.
        /// </summary>
        /// <param name="probe">Probe result.</param>
        /// <param name="cap">Slice cap; 0 means none.</param>
        /// <param name="source">Where the cap came from.</param>
        /// <param name="maxMissions">The vessel's hard mission limit.</param>
        /// <returns>Markdown.</returns>
        public static string RenderSection(ArchitectSizeProbeResult probe, int cap, string source, int maxMissions)
        {
            if (probe == null) throw new ArgumentNullException(nameof(probe));
            List<string> facts = new List<string>();
            facts.Add(probe.NamedFiles.Count + " named existing path(s), " + probe.NamedLines.ToString(CultureInfo.InvariantCulture) + " line(s)");
            facts.Add(probe.NewPaths.Count + " new path(s)");
            if (probe.RepositoryFiles.HasValue) facts.Add("repository " + probe.RepositoryFiles.Value.ToString(CultureInfo.InvariantCulture) + " tracked files");
            if (probe.RecentDiffMedianLines.HasValue) facts.Add("recent commits median " + probe.RecentDiffMedianLines.Value.ToString(CultureInfo.InvariantCulture) + " changed lines");

            string text = "## Plan Sizing\n\n"
                + "The request measures as **" + probe.Size + "** (" + String.Join("; ", facts) + ").\n\n";
            if (cap > 0)
            {
                text += "Plan at most **" + cap + "** slice(s) (" + source + " cap). The final integration mission does not count as a slice. "
                    + "Merge small related changes into one slice instead of splitting them. A plan with more slices is sent back once "
                    + "for a smaller plan; a second plan over the cap is accepted and recorded.\n";
            }
            else
            {
                text += "No slice cap applies (" + source + " setting).\n";
            }

            text += "The vessel limit of " + maxMissions + " mission(s) per plan stays a hard limit.\n";
            return text;
        }

        #endregion

        #region Private-Methods

        private static bool LooksLikeFileName(string token)
        {
            int dot = token.LastIndexOf('.');
            if (dot <= 0 || dot == token.Length - 1) return false;
            string extension = token.Substring(dot + 1);
            return extension.Any(Char.IsLetter);
        }

        private static long CountLines(string path)
        {
            try
            {
                FileInfo info = new FileInfo(path);
                if (info.Length > 16L * 1024 * 1024) return info.Length / 40;
                long lines = 0;
                using (StreamReader reader = new StreamReader(path))
                {
                    while (reader.ReadLine() != null) lines++;
                }

                return lines;
            }
            catch (IOException)
            {
                return 0;
            }
            catch (UnauthorizedAccessException)
            {
                return 0;
            }
        }

        private static async Task<int?> CountTrackedFilesAsync(string root, CancellationToken token)
        {
            BoundedProcessResult result = await RunGitAsync(root, token, "ls-files", "-z").ConfigureAwait(false);
            if (result.ExitCode != 0) return null;
            int count = result.StandardOutput.Count(c => c == '\0');
            return result.StandardOutputTruncated ? Math.Max(count, LargeRepositoryFiles) : count;
        }

        private static async Task<int?> ReadRecentDiffMedianAsync(string root, CancellationToken token)
        {
            BoundedProcessResult result = await RunGitAsync(root, token, "log", "-n", "20", "--no-merges", "--shortstat", "--format=%H").ConfigureAwait(false);
            if (result.ExitCode != 0) return null;
            List<int> sizes = new List<int>();
            foreach (string line in result.StandardOutput.Split('\n'))
            {
                if (!line.Contains("changed", StringComparison.Ordinal)) continue;
                int changed = 0;
                foreach (Match match in Regex.Matches(line, @"(\d+) (?:insertion|deletion)"))
                    changed += Int32.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                sizes.Add(changed);
            }

            if (sizes.Count == 0) return null;
            sizes.Sort();
            return sizes[sizes.Count / 2];
        }

        private static async Task<BoundedProcessResult> RunGitAsync(string root, CancellationToken token, params string[] arguments)
        {
            BoundedProcessRequest request = new BoundedProcessRequest(GitProcessStartInfo.Create(root, arguments), _GitTimeout);
            try
            {
                return await BoundedProcessRunner.RunAsync(request, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                return new BoundedProcessResult { ExitCode = -1, StandardError = ex.Message };
            }
        }

        #endregion
    }
}
