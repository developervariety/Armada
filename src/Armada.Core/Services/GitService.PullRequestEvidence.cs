namespace Armada.Core.Services
{
    using System;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Models;
    using Armada.Core.Services.Interfaces;

    /// <summary>Reads merged-request provenance from the existing configured provider CLI owner.</summary>
    public partial class GitService
    {
        #region Public-Methods

        /// <inheritdoc />
        public async Task<PullRequestMergeEvidence?> ReadPullRequestMergeEvidenceAsync(string workingDirectory,
            string prUrl, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(workingDirectory)) throw new ArgumentNullException(nameof(workingDirectory));
            if (String.IsNullOrWhiteSpace(prUrl)) throw new ArgumentNullException(nameof(prUrl));
            if (_PrServiceFactory == null) return null;
            try
            {
                PullRequestPlatform platform = OriginUrlParser.GetPlatform(prUrl);
                IPullRequestService provider = _PrServiceFactory(platform, workingDirectory);
                PullRequestMergeEvidence? evidence = await provider.ReadMergeEvidenceAsync(prUrl, token).ConfigureAwait(false);
                return evidence != null && evidence.Matches(prUrl, evidence.SourceHeadCommitHash) ? evidence : null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                _Logging.Warn(_Header + "PR merge evidence unavailable: " + exception.GetType().Name);
                return null;
            }
        }

        #endregion
    }
}
