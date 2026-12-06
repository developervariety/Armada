namespace Armada.Runtimes.Harbor
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Harbor;
    using Armada.Core.Models;
    using Armada.Core.Services;

    /// <summary>Runs declared artifact preparation with an operator-configured command on a pinned owned checkout.</summary>
    public sealed partial class HarborRunnerWorkspace
    {
        private async Task PrepareGeneratedArtifactsAsync(HarborWorkspaceOperationRequest request,
            HarborCheckoutIntent intent, HarborRepositoryGrant grant, HarborWorkspaceOperationResult result, CancellationToken token)
        {
            HarborGeneratedArtifactRequest input = request.GeneratedArtifacts
                ?? throw Failure("generated_request_invalid", "The declared generation inputs are missing.");
            if (!input.IsValid() || request.TimeoutSeconds < 1 || request.TimeoutSeconds > MaximumVerificationSeconds
                || request.Git != null || request.Verification != null || request.VerificationOutput != null
                || request.Text != null || request.BytesBase64 != null || request.RelativePath != null)
                throw Failure("generated_request_invalid", "The declared generation inputs are invalid.");
            if (!grant.RegenerationCommands.TryGetValue(input.CommandKey, out string? command))
                throw Failure("generated_command_not_configured", "This runner has no explicit regeneration grant for the requested key.");
            string checkout = CheckoutPath(grant, intent.Binding, requireExists: true);
            await CheckExpectedHeadAsync(request, checkout, token).ConfigureAwait(false);
            if (await ReadBranchAsync(checkout, token).ConfigureAwait(false) != "(detached)")
                throw Failure("generated_checkout_not_detached", "Generation requires an isolated detached owned checkout.");
            await CheckGeneratedRefsAsync(grant, input, request.ExpectedHead!, token).ConfigureAwait(false);
            GeneratedArtifactLandingResult prepared;
            string? commandFailure = null;
            using (CancellationTokenSource bounded = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                bounded.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds));
                Func<string[], CancellationToken, Task<GeneratedArtifactGitOutput>> git = async (arguments, ct) =>
                {
                    string[] fixedIdentity = new[] { "-c", "user.name=Armada", "-c", "user.email=armada@localhost" };
                    HarborWorkspaceProcessResult output = await RunGitAsync(checkout, fixedIdentity.Concat(arguments).ToArray(),
                        TimeSpan.FromSeconds(30), 1024 * 1024, ct).ConfigureAwait(false);
                    if (output.Truncated || output.TimedOut || !output.StopConfirmed)
                        throw new InvalidOperationException("generated_git_incomplete");
                    return new GeneratedArtifactGitOutput(output.ExitCode ?? -1, output.StandardOutput);
                };
                Func<string, CancellationToken, Task<int>> run = async (key, ct) =>
                {
                    // The shared algorithm supplies only the key. Executable text comes exclusively
                    // from this runner's explicit local grant, never from the request or vessel policy.
                    if (!String.Equals(key, input.CommandKey, StringComparison.Ordinal))
                        throw Failure("generated_command_key_mismatch", "The configured generation key changed.");
                    HarborWorkspaceProcessResult output = await RunVerificationProcessAsync(checkout, command,
                        TimeSpan.FromSeconds(request.TimeoutSeconds), 1024 * 1024,
                        new Dictionary<string, string>(StringComparer.Ordinal), ct).ConfigureAwait(false);
                    if (output.Cancelled) ct.ThrowIfCancellationRequested();
                    if (output.TimedOut) commandFailure = "generated_command_timeout";
                    else if (!output.StopConfirmed) commandFailure = "generated_command_stop_unconfirmed";
                    else if (output.Truncated) commandFailure = "generated_command_output_limit";
                    return commandFailure == null ? output.ExitCode ?? -1 : -1;
                };
                GeneratedArtifactPolicy policy = new GeneratedArtifactPolicy
                { Paths = new List<string>(input.Paths), RegenerateCommand = input.CommandKey };
                try
                {
                    prepared = input.RequireFreshReview
                        ? await GeneratedArtifactLanding.PrepareBoundCandidateAsync(checkout, input.SourceCommit, policy, git, run, bounded.Token).ConfigureAwait(false)
                        : await GeneratedArtifactLanding.PrepareAsync(checkout, input.SourceCommit, policy, git, run, bounded.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    prepared = new GeneratedArtifactLandingResult { Outcome = "Failed", Reason = "generated_preparation_timeout" };
                }
            }
            // Declaration/path refusals can occur before the shared engine fills its evidence fields.
            // Both refs were independently checked before the engine ran; retain those pinned identities.
            prepared.SourceCommit ??= input.SourceCommit;
            prepared.TargetBaseCommit ??= request.ExpectedHead;
            if (commandFailure != null) { prepared.Outcome = "Failed"; prepared.Reason = commandFailure; }
            await CheckGeneratedRefsAsync(grant, input, request.ExpectedHead!, token).ConfigureAwait(false);
            if (prepared.Outcome == "Regenerated")
            {
                prepared.Outcome = "ReviewRequired";
                prepared.Reason = "generated_candidate_requires_review";
            }
            if (prepared.Outcome == "ReviewRequired" && !String.IsNullOrWhiteSpace(prepared.CandidateCommit)
                && String.Equals(prepared.CandidateCommit, input.SourceCommit, StringComparison.OrdinalIgnoreCase)
                && !String.Equals(await ReadHeadAsync(checkout, token).ConfigureAwait(false), prepared.CandidateCommit, StringComparison.OrdinalIgnoreCase))
            {
                // A bound fast-forward candidate is the authored source itself. Install that exact
                // checked commit in this detached checkout before exposing its HEAD to either verifier.
                HarborWorkspaceProcessResult installed = await RunGitAsync(checkout,
                    new[] { "checkout", "--detach", prepared.CandidateCommit }, TimeSpan.FromSeconds(30), 4096, token).ConfigureAwait(false);
                RequireSuccess(installed, "generated_candidate_install_failed");
                await CheckGeneratedRefsAsync(grant, input, request.ExpectedHead!, token).ConfigureAwait(false);
                if (!String.Equals(await ReadHeadAsync(checkout, token).ConfigureAwait(false), prepared.CandidateCommit, StringComparison.OrdinalIgnoreCase)
                    || await ReadBranchAsync(checkout, token).ConfigureAwait(false) != "(detached)")
                    throw Failure("generated_candidate_install_unverified", "The checked candidate was not installed exactly in the detached checkout.");
            }
            result.GeneratedArtifacts = prepared;
            result.Binding = intent.Binding;
            result.HeadCommit = await ReadHeadAsync(checkout, token).ConfigureAwait(false);
            result.BranchName = await ReadBranchAsync(checkout, token).ConfigureAwait(false);
            result.Accepted = true;
        }

        private static async Task CheckGeneratedRefsAsync(HarborRepositoryGrant grant, HarborGeneratedArtifactRequest input,
            string expectedTarget, CancellationToken token)
        {
            foreach (string branch in new[] { input.SourceBranch, input.TargetBranch })
            {
                HarborWorkspaceProcessResult tip = await RunGitAsync(grant.RepositoryPath,
                    new[] { "rev-parse", "--verify", "--end-of-options", "refs/heads/" + branch + "^{commit}" },
                    TimeSpan.FromSeconds(10), 4096, token).ConfigureAwait(false);
                string expected = branch == input.SourceBranch ? input.SourceCommit : expectedTarget;
                if (tip.ExitCode != 0 || tip.Truncated || !String.Equals(tip.StandardOutput.Trim(), expected, StringComparison.OrdinalIgnoreCase))
                    throw Failure(branch == input.SourceBranch ? "generated_source_drift" : "generated_target_drift",
                        "A pinned generation input branch changed.");
            }
        }
    }
}
