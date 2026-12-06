namespace Armada.Core.Harbor
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.RegularExpressions;
    using Armada.Core.Models;
    using Armada.Core.Services;

    /// <summary>Only bounded declared paths and pinned refs cross the runner boundary, never command text.</summary>
    public sealed class HarborGeneratedArtifactRequest
    {
        /// <summary>Explicit host-local regeneration command key.</summary>
        public string CommandKey { get; set; } = String.Empty;
        /// <summary>Exact repository-relative generated files.</summary>
        public List<string> Paths { get; set; } = new List<string>();
        /// <summary>Captured authored source commit.</summary>
        public string SourceCommit { get; set; } = String.Empty;
        /// <summary>Source branch whose current tip must match the captured commit.</summary>
        public string SourceBranch { get; set; } = String.Empty;
        /// <summary>Target branch whose current tip must match the expected checkout HEAD.</summary>
        public string TargetBranch { get; set; } = String.Empty;
        /// <summary>Whether changed inputs invalidate a prior Judge binding even when bytes match.</summary>
        public bool RequireFreshReview { get; set; }

        /// <summary>Validate the bounded input shape independently on the server and runner.</summary>
        public bool IsValid() => ValidCommandKey(CommandKey) && Paths != null && Paths.Count > 0 && Paths.Count <= 128
            && Paths.All(path => path != null && path.Length <= 1024 && !path.Any(Char.IsControl))
            && GeneratedArtifactLanding.ValidateDeclaration(new GeneratedArtifactPolicy { Paths = Paths, RegenerateCommand = "host-configured" }) == null
            && !String.IsNullOrWhiteSpace(SourceCommit) && Regex.IsMatch(SourceCommit, @"\A(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})\z", RegexOptions.CultureInvariant)
            && ValidBranch(SourceBranch) && ValidBranch(TargetBranch) && SourceBranch != TargetBranch;

        /// <summary>Command keys are names, not executable text or shell fragments.</summary>
        public static bool ValidCommandKey(string? key) => key != null && key.Length <= 100
            && Regex.IsMatch(key, @"\A[A-Za-z0-9][A-Za-z0-9_.-]*\z", RegexOptions.CultureInvariant);

        private static bool ValidBranch(string branch) => !String.IsNullOrWhiteSpace(branch) && branch.Length <= 200
            && Regex.IsMatch(branch, @"\A[A-Za-z0-9][A-Za-z0-9_./-]*\z", RegexOptions.CultureInvariant)
            && !branch.Contains("..", StringComparison.Ordinal) && !branch.Contains("//", StringComparison.Ordinal)
            && !branch.EndsWith("/", StringComparison.Ordinal) && !branch.EndsWith(".lock", StringComparison.Ordinal);
    }
}
