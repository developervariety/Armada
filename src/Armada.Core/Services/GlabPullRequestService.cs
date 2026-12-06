namespace Armada.Core.Services
{
    using System;
    using System.Diagnostics;
    using System.Text.Json.Serialization;
    using Armada.Core.Models;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Services.Interfaces;

    /// <summary>
    /// Merge requests via the GitLab CLI (<c>glab</c>).
    /// </summary>
    public sealed class GlabPullRequestService : IPullRequestService
    {
        private readonly string _ExecutablePath;
        private readonly string _WorkingDirectory;
        private readonly Func<string, string, string[], CancellationToken, Task<string>>? _ProcessRunner;

        /// <summary>
        /// Creates the service.
        /// </summary>
        /// <param name="glabCliPath">Path or name of the glab executable.</param>
        /// <param name="workingDirectory">Repository working directory for CLI context.</param>
        /// <param name="processRunner">Optional test hook; receives working directory, executable, and argv.</param>
        public GlabPullRequestService(
            string glabCliPath,
            string workingDirectory,
            Func<string, string, string[], CancellationToken, Task<string>>? processRunner = null)
        {
            _ExecutablePath = glabCliPath ?? throw new ArgumentNullException(nameof(glabCliPath));
            _WorkingDirectory = workingDirectory ?? throw new ArgumentNullException(nameof(workingDirectory));
            _ProcessRunner = processRunner;
        }

        /// <inheritdoc />
        public async Task<string> CreateAsync(string branch, string baseBranch, string title, string body, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(branch))
                throw new ArgumentException("Branch is required.", nameof(branch));
            if (String.IsNullOrWhiteSpace(baseBranch))
                throw new ArgumentException("Base branch is required.", nameof(baseBranch));
            if (String.IsNullOrWhiteSpace(title))
                throw new ArgumentException("Title is required.", nameof(title));

            string[] args = new[]
            {
                "mr", "create",
                "--source-branch", branch,
                "--target-branch", baseBranch,
                "--title", title,
                "--description", body ?? "",
                "--yes"
            };

            string stdout = await InvokeAsync(args, token).ConfigureAwait(false);
            return stdout.Trim();
        }

        /// <inheritdoc />
        public async Task<bool> IsMergedAsync(string prUrl, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(prUrl))
                throw new ArgumentException("PR URL is required.", nameof(prUrl));

            string[] args = new[] { "mr", "view", prUrl, "-F", "json" };
            string stdout = await InvokeAsync(args, token).ConfigureAwait(false);
            return ParseMergedFromMrJson(stdout);
        }

        /// <inheritdoc />
        public async Task<PullRequestMergeEvidence?> ReadMergeEvidenceAsync(string prUrl, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(prUrl)) throw new ArgumentException("PR URL is required.", nameof(prUrl));
            string stdout = await InvokeAsync(new[] { "mr", "view", prUrl, "-F", "json" }, token).ConfigureAwait(false);
            try
            {
                GlabMergeDetail? detail = JsonSerializer.Deserialize<GlabMergeDetail>(stdout);
                if (detail == null) return null;
                PullRequestMergeEvidence evidence = new PullRequestMergeEvidence
                {
                    Url = detail.WebUrl ?? String.Empty, IsMerged = String.Equals(detail.State, "merged", StringComparison.OrdinalIgnoreCase),
                    TargetBranch = detail.TargetBranch ?? String.Empty, SourceHeadCommitHash = detail.DiffRefs?.HeadSha ?? detail.Sha ?? String.Empty,
                    MergeCommitHash = detail.MergeCommitSha ?? detail.SquashCommitSha ?? String.Empty
                };
                return evidence.Matches(prUrl, evidence.SourceHeadCommitHash) ? evidence : null;
            }
            catch (JsonException) { return null; }
        }

        private sealed class GlabMergeDetail
        {
            /// <summary>Provider canonical URL.</summary>
            [JsonPropertyName("web_url")] public string? WebUrl { get; set; }
            /// <summary>Provider request state.</summary>
            [JsonPropertyName("state")] public string? State { get; set; }
            /// <summary>Actual target branch.</summary>
            [JsonPropertyName("target_branch")] public string? TargetBranch { get; set; }
            /// <summary>Recorded source SHA when diff refs are absent.</summary>
            [JsonPropertyName("sha")] public string? Sha { get; set; }
            /// <summary>Exact source diff reference.</summary>
            [JsonPropertyName("diff_refs")] public GlabDiffRefs? DiffRefs { get; set; }
            /// <summary>Actual merge commit, preferred over its squash ancestor.</summary>
            [JsonPropertyName("merge_commit_sha")] public string? MergeCommitSha { get; set; }
            /// <summary>Squash publication commit when no merge commit exists.</summary>
            [JsonPropertyName("squash_commit_sha")] public string? SquashCommitSha { get; set; }
        }

        private sealed class GlabDiffRefs
        {
            /// <summary>Provider source head id.</summary>
            [JsonPropertyName("head_sha")] public string? HeadSha { get; set; }
        }

        private async Task<string> InvokeAsync(string[] args, CancellationToken token)
        {
            if (_ProcessRunner != null)
                return await _ProcessRunner(_WorkingDirectory, _ExecutablePath, args, token).ConfigureAwait(false);

            return await RunProcessAsync(_WorkingDirectory, _ExecutablePath, args, token).ConfigureAwait(false);
        }

        private static bool ParseMergedFromMrJson(string json)
        {
            if (String.IsNullOrWhiteSpace(json))
                return false;

            using JsonDocument document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("state", out JsonElement stateElement))
                return false;

            string? state = stateElement.GetString();
            return !String.IsNullOrEmpty(state) && state.Equals("merged", StringComparison.OrdinalIgnoreCase);
        }

        private static async Task<string> RunProcessAsync(
            string workingDirectory,
            string executablePath,
            string[] args,
            CancellationToken token)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo(executablePath) { WorkingDirectory = workingDirectory };
            foreach (string arg in args)
                startInfo.ArgumentList.Add(arg);

            // The CLI talks to the forge over the network, so git's prompts are off for any git it runs.
            GitProcessStartInfo.ApplyNonInteractive(startInfo);
            BoundedProcessRequest request = new BoundedProcessRequest(startInfo, TimeSpan.FromSeconds(120))
            {
                OutputLimitBytes = 1024 * 1024
            };
            BoundedProcessResult result = await BoundedProcessRunner.RunAsync(request, token).ConfigureAwait(false);
            if (result.Cancelled)
            {
                token.ThrowIfCancellationRequested();
                throw new OperationCanceledException(token);
            }
            if (result.TimedOut)
                throw new TimeoutException(executablePath + " timed out after 120 seconds");

            string stdout = result.StandardOutput;
            string stderr = result.StandardError;
            int exitCode = result.ExitCode ?? -1;
            if (exitCode != 0)
            {
                string detail = stderr.Trim();
                if (String.IsNullOrEmpty(detail))
                    detail = stdout.Trim();

                throw new InvalidOperationException(
                    executablePath + " failed (exit " + exitCode + "): " + detail);
            }

            return stdout;
        }
    }
}
