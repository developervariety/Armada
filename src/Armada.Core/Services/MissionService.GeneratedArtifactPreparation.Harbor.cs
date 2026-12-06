namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Security.Cryptography;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Harbor;
    using Armada.Core.Models;

    /// <summary>Prepares generated artifacts on an authenticated, owner-pinned Harbor checkout.</summary>
    public partial class MissionService
    {
        private static bool ValidHarborGeneratedOwner(Mission mission, Vessel vessel, Dock dock)
        {
            HarborCheckoutBinding? binding = dock.HostCheckout;
            return binding?.IsComplete == true && dock.VesselId == mission.VesselId && vessel.Id == mission.VesselId
                && dock.TenantId == mission.TenantId && dock.UserId == mission.UserId
                && vessel.TenantId == mission.TenantId && vessel.UserId == mission.UserId
                && binding.TenantId == mission.TenantId && binding.UserId == mission.UserId;
        }

        private static string HarborGeneratedAttemptId(string judgeId, string source, string target, int previousAttempt)
            => "generated_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                judgeId + "\n" + source + "\n" + target + "\n" + previousAttempt))).ToLowerInvariant();

        private async Task<Dock> CreateHarborGeneratedDockAsync(Vessel vessel, Dock owner, string target,
            string attemptId, CancellationToken token)
        {
            HarborCheckoutBinding binding = owner.HostCheckout!;
            Dock auxiliary = await RequireHarborCheckouts().ProvisionAuxiliaryAsync(vessel,
                "armada-generated/" + attemptId.Substring("generated_".Length, 16), binding.RunnerId,
                binding.RepositoryGrantId, target, true, attemptId, null, token).ConfigureAwait(false);
            HarborCheckoutBinding? next = auxiliary.HostCheckout;
            if (next?.IsComplete != true || next.RunnerId != binding.RunnerId || next.EnrollmentGeneration != binding.EnrollmentGeneration
                || next.RepositoryGrantId != binding.RepositoryGrantId || next.RepositoryFingerprint != binding.RepositoryFingerprint
                || next.TenantId != binding.TenantId || next.UserId != binding.UserId)
                throw new InvalidOperationException("generated_checkout_owner_mismatch");
            return auxiliary;
        }

        private async Task<GeneratedArtifactLandingResult> RunHarborGeneratedPreparationAsync(Dock dock,
            string sourceBranch, string source, string targetBranch, string target, GeneratedArtifactPolicy policy,
            bool requireFreshReview, string attemptId, CancellationToken token)
        {
            if (!HarborGeneratedArtifactRequest.ValidCommandKey(policy.HarborRegenerateCommandKey))
                return GeneratedPreparationFailure("generated_command_not_configured");
            HarborWorkspaceOperationRequest request = HarborCheckoutService.CreateRequest(dock, HarborWorkspaceOperationEnum.PrepareGeneratedArtifacts);
            request.TimeoutSeconds = Math.Clamp(_Settings.MergeQueueTestTimeoutSeconds, 1, 3600);
            request.GeneratedArtifacts = new HarborGeneratedArtifactRequest
            {
                SourceBranch = sourceBranch, SourceCommit = source, TargetBranch = targetBranch,
                CommandKey = policy.HarborRegenerateCommandKey!, Paths = new List<string>(policy.Paths), RequireFreshReview = requireFreshReview
            };
            using (new HarborCheckoutOperationScope("generated-prepare:" + attemptId, target))
            {
                try
                {
                    HarborWorkspaceOperationResult result = await RequireHarborCheckouts().ExecuteAsync(dock, request, token).ConfigureAwait(false);
                    GeneratedArtifactLandingResult prepared = result.GeneratedArtifacts ?? throw new InvalidOperationException("generated_result_missing");
                    if ((prepared.Outcome != "Failed" && prepared.Outcome != "Unchanged" && prepared.Outcome != "ReviewRequired")
                        || !String.Equals(prepared.SourceCommit, source, StringComparison.OrdinalIgnoreCase)
                        || !String.Equals(prepared.TargetBaseCommit, target, StringComparison.OrdinalIgnoreCase)
                        || (prepared.Outcome != "Failed" && prepared.Outcome != "Unchanged"
                            && (String.IsNullOrWhiteSpace(prepared.CandidateCommit)
                                || !String.Equals(prepared.CandidateCommit, result.HeadCommit, StringComparison.OrdinalIgnoreCase))))
                        return GeneratedPreparationFailure("generated_result_binding_mismatch");
                    return prepared;
                }
                catch (InvalidOperationException ex) when (ex.Message.StartsWith("generated_", StringComparison.Ordinal))
                {
                    return GeneratedPreparationFailure(ex.Message);
                }
            }
        }

        private async Task WithGeneratedRepositoryScopeAsync(string repository, string operation, Func<Task> action, CancellationToken token)
        {
            if (!HarborCheckoutAddress.IsHarbor(repository))
            {
                await action().ConfigureAwait(false);
                return;
            }
            string? head = await _Git!.GetHeadCommitHashAsync(repository, token).ConfigureAwait(false);
            if (String.IsNullOrWhiteSpace(head)) throw new InvalidOperationException("generated_repository_head_unavailable");
            // AsyncLocal scope must be created in the context that invokes the mutation. Returning
            // a scope from an async helper loses its ambient value when that helper returns.
            using (new HarborCheckoutOperationScope(operation, head))
                await action().ConfigureAwait(false);
        }

        private async Task SwapGeneratedBranchAsync(string repository, string branch, string candidate, string expectedSource, CancellationToken token)
        {
            await WithGeneratedRepositoryScopeAsync(repository, "generated-branch:" + branch + ":" + candidate,
                () => _Git!.CompareAndSwapBranchRefAsync(repository, branch, candidate, expectedSource, token), token).ConfigureAwait(false);
        }

        private async Task FinishHarborGeneratedCandidateBranchAsync(Vessel vessel, Mission judge, Dock owner, string currentSource, CancellationToken token)
        {
            GeneratedArtifactReviewBinding binding = judge.GeneratedArtifactReview!;
            if (currentSource == binding.CandidateCommit) return;
            string attempt = HarborGeneratedAttemptId(judge.Id + "-resume", binding.CandidateCommit, binding.TargetBaseCommit, binding.PreparationAttempt)
                + "-" + Guid.NewGuid().ToString("N");
            Dock auxiliary = await CreateHarborGeneratedDockAsync(vessel, owner, binding.CandidateCommit, attempt, token).ConfigureAwait(false);
            string repository = HarborCheckoutAddress.ForDock(auxiliary.Id) + "/repository";
            try
            {
                if (judge.Status != Armada.Core.Enums.MissionStatusEnum.Pending || judge.HeldForOperatorReview
                    || await _Git!.TryIsAncestorAsync(repository, currentSource, binding.CandidateCommit, token).ConfigureAwait(false) != true)
                    throw new InvalidOperationException("generated_candidate_branch_changed");
                await ReclaimGeneratedReviewLaunchAsync(judge, token).ConfigureAwait(false);
                await PinGeneratedCandidateAsync(repository, binding.CandidateCommit, "refs/armada/missions/" + judge.Id, token).ConfigureAwait(false);
                await SwapGeneratedBranchAsync(repository, judge.BranchName!, binding.CandidateCommit, currentSource, token).ConfigureAwait(false);
            }
            finally { await RequireHarborCheckouts().ReleaseAuxiliaryAsync(auxiliary, attempt, CancellationToken.None).ConfigureAwait(false); }
        }
    }
}
