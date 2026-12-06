namespace Armada.Server
{
    using System;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Harbor;
    using Armada.Core.Models;
    using Armada.Core.Services;

    /// <summary>Records PR publication facts only from a strictly refreshed owned target reference.</summary>
    public partial class MissionLandingHandler
    {
        #region Private-Methods

        private async Task RecordFreshPullRequestLandingFactAsync(Mission mission, string repository,
            CancellationToken token = default, PullRequestMergeEvidence? observedEvidence = null)
        {
            try
            {
                PullRequestMergeEvidence? evidence = observedEvidence
                    ?? await _Git.ReadPullRequestMergeEvidenceAsync(repository, mission.PrUrl!, token).ConfigureAwait(false);
                if (evidence == null || !evidence.Matches(mission.PrUrl, mission.CommitHash))
                    throw new InvalidOperationException("landing_fact_pr_merge_identity_unverified");
                string targetBranch = evidence.TargetBranch;
                bool harbor = HarborCheckoutAddress.IsHarbor(repository);
                string? head = harbor ? await _Git.GetHeadCommitHashAsync(repository, token).ConfigureAwait(false) : null;
                if (harbor && String.IsNullOrWhiteSpace(head))
                    throw new InvalidOperationException("landing_fact_repository_head_missing");
                using (HarborCheckoutOperationScope? scope = harbor
                    ? new HarborCheckoutOperationScope("pr-fact-refresh:" + mission.Id + ":" + targetBranch, head!) : null)
                    await _Git.RefreshRemoteTrackingBranchAsync(repository, targetBranch, token).ConfigureAwait(false);
                // Generic FetchAsync may continue after a failed fallback. The strict branch refresh
                // above must complete; only its exact origin tracking ref is publication evidence.
                string? target = await _Git.GetRevisionCommitShaAsync(repository,
                    "refs/remotes/origin/" + targetBranch, token).ConfigureAwait(false);
                if (String.IsNullOrWhiteSpace(target)
                    || await _Git.TryIsAncestorAsync(repository, evidence.MergeCommitHash, target, token).ConfigureAwait(false) != true)
                    throw new InvalidOperationException("landing_fact_pr_merge_not_on_actual_target");
                // Provider identity binds the captured source to its merge/squash commit. Record
                // that publication commit, never the configured default or an unrelated later head.
                await MissionAttemptFactRecorder.RecordLandedAsync(_Database, mission, evidence.MergeCommitHash, targetBranch, _Logging, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                _Logging.Warn(_Header + "landing_fact_target_refresh_unverified for mission " + mission.Id + ": " + exception.Message);
            }
        }

        #endregion
    }
}
