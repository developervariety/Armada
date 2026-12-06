namespace Armada.Core.Models
{
    using System;
    using System.Text.RegularExpressions;

    /// <summary>Authoritative provider identity for one merged PR, not a receipt inferred from a status boolean.</summary>
    public sealed class PullRequestMergeEvidence
    {
        #region Public-Members

        /// <summary>The canonical request URL returned by the provider.</summary>
        public string Url { get; set; } = String.Empty;

        /// <summary>Whether the provider explicitly reports this request merged.</summary>
        public bool IsMerged { get; set; } = false;

        /// <summary>The actual provider base branch, not the vessel's current default.</summary>
        public string TargetBranch { get; set; } = String.Empty;

        /// <summary>The source head the provider merged, bound to the mission's captured source.</summary>
        public string SourceHeadCommitHash { get; set; } = String.Empty;

        /// <summary>The provider's actual merge or squash commit, not an arbitrary later target head.</summary>
        public string MergeCommitHash { get; set; } = String.Empty;

        #endregion

        #region Public-Methods

        /// <summary>Require complete provider fields and the exact request/source identity before using merge evidence.</summary>
        /// <param name="prUrl">The mission's recorded request URL.</param>
        /// <param name="capturedSource">The exact source commit captured on the mission.</param>
        /// <returns>True only when the complete provider identity matches the request and captured source.</returns>
        public bool Matches(string? prUrl, string? capturedSource)
        {
            return IsMerged && IsCommit(SourceHeadCommitHash) && IsCommit(MergeCommitHash)
                && IsCommit(capturedSource) && String.Equals(SourceHeadCommitHash, capturedSource, StringComparison.OrdinalIgnoreCase)
                && !String.IsNullOrWhiteSpace(TargetBranch) && SameRequestUrl(Url, prUrl);
        }

        #endregion

        #region Private-Methods

        private static bool IsCommit(string? value) => value != null
            && Regex.IsMatch(value, @"\A(?:[0-9a-f]{40}|[0-9a-f]{64})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static bool SameRequestUrl(string? first, string? second)
        {
            if (!Uri.TryCreate(first, UriKind.Absolute, out Uri? a) || !Uri.TryCreate(second, UriKind.Absolute, out Uri? b)
                || (a.Scheme != Uri.UriSchemeHttps && a.Scheme != Uri.UriSchemeHttp)
                || !String.IsNullOrEmpty(a.UserInfo) || !String.IsNullOrEmpty(b.UserInfo)) return false;
            return String.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
                && String.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port
                && String.Equals(a.AbsolutePath.TrimEnd('/'), b.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal);
        }

        #endregion
    }
}
