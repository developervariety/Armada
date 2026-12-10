namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Runtime.InteropServices;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Reuse of a full native Check pass by a later automatic Check with the same <see cref="CheckRunReuseKey"/>.
    /// The key covers the source tree, the workflow profile, the pinned sibling commits, the command, the
    /// environment, the execution budget and the host platform, so the reused pass ran exactly the work the later
    /// Check would run. Only a full native pass that ran its own command records a key, and only an automatic
    /// Build or UnitTest Check of a voyage or mission reads one. Every suite still runs at least once per key.
    /// </summary>
    public partial class CheckRunService
    {
        #region Public-Members

        /// <summary>Evidence that a full native Check pass may be reused under its key.</summary>
        public const string ReuseKeyEventType = "check.reuse_key";

        /// <summary>Oldest reusable pass. An older pass runs again, so host toolchain drift cannot hide behind it.</summary>
        public static readonly TimeSpan MaximumReuseAge = TimeSpan.FromHours(24);

        #endregion

        #region Private-Members

        private const int _ReuseLookupLimit = 200;

        #endregion

        #region Private-Methods

        /// <summary>
        /// True when a Check may take part in result reuse, as a source or as a reader: an automatic native Build or
        /// UnitTest Check of a voyage or mission, outside a deployment, at a known commit, in a local repository.
        /// </summary>
        private bool IsReuseEligible(CheckRun run, Vessel vessel, bool harborSelected)
        {
            if (harborSelected || run.Source != CheckRunSourceEnum.Armada || IsOperatorRun(run.Id)) return false;
            if (!IsIsolatedCheckoutType(run.Type)) return false;
            if (!String.IsNullOrWhiteSpace(run.DeploymentId) || !String.IsNullOrWhiteSpace(run.EnvironmentName)) return false;
            if (String.IsNullOrWhiteSpace(run.VoyageId) && String.IsNullOrWhiteSpace(run.MissionId)) return false;
            if (String.IsNullOrWhiteSpace(run.CommitHash) || String.IsNullOrWhiteSpace(run.Command)) return false;
            return !String.IsNullOrWhiteSpace(vessel.LocalPath) && System.IO.Directory.Exists(vessel.LocalPath);
        }

        /// <summary>
        /// The reuse key of a Check, or null when the Check cannot take part in reuse. A vessel that declares a
        /// sibling without a resolved pin has no key: the checkout cannot name that sibling's commit.
        /// </summary>
        private async Task<CheckRunReuseKey?> ComputeReuseKeyAsync(
            CheckRun run,
            Vessel vessel,
            WorkflowProfile? profile,
            bool harborSelected,
            IReadOnlyList<ProvisionedSiblingPin> siblingPins,
            CancellationToken token)
        {
            if (!IsReuseEligible(run, vessel, harborSelected)) return null;
            try
            {
                List<SiblingRepo> declared = vessel.GetSiblingRepos();
                if (siblingPins.Count != declared.Count) return null;
                if (siblingPins.Any(pin => String.IsNullOrWhiteSpace(pin.Commit))) return null;

                GitCommandResult tree = await RunGitCaptureAsync(vessel.LocalPath!, TimeSpan.FromSeconds(30), token,
                    "rev-parse", "--verify", "--quiet", run.CommitHash!.Trim() + "^{tree}").ConfigureAwait(false);
                string treeHash = tree.StdOut.Trim();
                if (tree.ExitCode != 0 || treeHash.Length < 40) return null;

                Dictionary<string, string> environment = await BuildCommandEnvironmentAsync(profile, run, token).ConfigureAwait(false);
                CheckCommandBudget budget = CreateCommandBudget(profile, run.Type);
                string profileJson = profile == null ? String.Empty : JsonSerializer.Serialize(profile);
                CheckRunReuseKey key = new CheckRunReuseKey
                {
                    TenantId = run.TenantId ?? Constants.DefaultTenantId,
                    UserId = run.UserId ?? Constants.DefaultUserId,
                    VesselId = run.VesselId ?? String.Empty,
                    Type = run.Type,
                    Command = StripNoRestore(run.Command),
                    TreeHash = treeHash,
                    WorkflowProfileId = run.WorkflowProfileId ?? String.Empty,
                    ProfileFingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profileJson))).ToLowerInvariant(),
                    EnvironmentFingerprint = DefinitionOfDoneCommandPasses.FingerprintEnvironment(environment),
                    BudgetTicks = budget.Limit.Ticks,
                    SharedBudget = budget.Shared,
                    RepositorySource = vessel.LocalPath!,
                    Platform = RuntimeInformation.RuntimeIdentifier,
                    Runtime = RuntimeInformation.FrameworkDescription,
                    SiblingShas = siblingPins.Select(pin => CheckRunReuseKey.FormatSibling(pin.Sibling.RelativePath, pin.Commit!)).ToList()
                };
                key.Value = CheckRunReuseKey.Compute(key);
                return key;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "check " + run.Id + " has no reuse key and will run its command: " + ex.GetType().Name + ": " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Record the reuse key of a full native pass that ran its own command. A pass that was itself satisfied
        /// by other evidence records nothing, so reuse never chains.
        /// </summary>
        private async Task RecordReuseKeyAsync(CheckRun run, CheckRunReuseKey? key, CancellationToken token)
        {
            if (key == null || run.Status != CheckRunStatusEnum.Passed || run.ExitCode != 0 || run.SatisfiedBy != null) return;
            try
            {
                ReuseKeyReceipt receipt = new ReuseKeyReceipt
                {
                    Version = key.Version, CheckRunId = run.Id, Key = key.Value, TreeHash = key.TreeHash,
                    WorkflowProfileId = key.WorkflowProfileId, SiblingShas = key.SiblingShas.OrderBy(entry => entry, StringComparer.Ordinal).ToList()
                };
                ArmadaEvent evidence = new ArmadaEvent(ReuseKeyEventType, "Full native Check pass recorded for reuse at tree " + key.TreeHash)
                {
                    EntityType = "check_run", EntityId = run.Id, VesselId = run.VesselId, MissionId = run.MissionId, VoyageId = run.VoyageId,
                    TenantId = run.TenantId ?? Constants.DefaultTenantId, UserId = run.UserId ?? Constants.DefaultUserId,
                    Payload = JsonSerializer.Serialize(receipt)
                };
                await _Database.Events.CreateAsync(evidence, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "check " + run.Id + " pass was not recorded for reuse: " + ex.GetType().Name);
            }
        }

        /// <summary>
        /// Find the newest reusable pass with the same key. The source run is read again and must still be a full
        /// native pass of the same tenant, owner, vessel, type and workflow profile, younger than
        /// <see cref="MaximumReuseAge"/>.
        /// </summary>
        private async Task<CheckRun?> FindReusablePassAsync(CheckRun run, CheckRunReuseKey key, CancellationToken token)
        {
            DateTime oldest = DateTime.UtcNow - MaximumReuseAge;
            EnumerationQuery query = new EnumerationQuery
            {
                EventType = ReuseKeyEventType,
                VesselId = run.VesselId,
                CreatedAfter = oldest,
                PageSize = _ReuseLookupLimit,
                Order = EnumerationOrderEnum.CreatedDescending
            };
            EnumerationResult<ArmadaEvent> events = await _Database.Events.EnumerateAsync(key.TenantId, query, token).ConfigureAwait(false);
            foreach (ArmadaEvent evt in events.Objects
                .Where(evt => evt.EventType == ReuseKeyEventType && evt.CreatedUtc >= oldest && !String.IsNullOrWhiteSpace(evt.Payload))
                .OrderByDescending(evt => evt.CreatedUtc))
            {
                ReuseKeyReceipt? receipt;
                try { receipt = JsonSerializer.Deserialize<ReuseKeyReceipt>(evt.Payload!); }
                catch (JsonException) { continue; }
                if (receipt == null || receipt.Version != CheckRunReuseKey.CurrentVersion) continue;
                if (!String.Equals(receipt.Key, key.Value, StringComparison.Ordinal)) continue;
                if (String.Equals(receipt.CheckRunId, run.Id, StringComparison.Ordinal)) continue;
                if (!String.Equals(receipt.CheckRunId, evt.EntityId, StringComparison.Ordinal)) continue;

                CheckRun? source = await _Database.CheckRuns.ReadAsync(receipt.CheckRunId, token: token).ConfigureAwait(false);
                if (source == null || source.Status != CheckRunStatusEnum.Passed || source.ExitCode != 0 || source.SatisfiedBy != null) continue;
                if (source.Source != CheckRunSourceEnum.Armada || source.Type != run.Type) continue;
                if (!String.IsNullOrWhiteSpace(source.DeploymentId) || !String.IsNullOrWhiteSpace(source.EnvironmentName)) continue;
                if (!String.Equals(source.TenantId ?? Constants.DefaultTenantId, key.TenantId, StringComparison.Ordinal)
                    || !String.Equals(source.UserId ?? Constants.DefaultUserId, key.UserId, StringComparison.Ordinal)
                    || !String.Equals(source.VesselId ?? String.Empty, key.VesselId, StringComparison.Ordinal)
                    || !String.Equals(source.WorkflowProfileId ?? String.Empty, key.WorkflowProfileId, StringComparison.Ordinal)) continue;
                if ((source.CompletedUtc ?? DateTime.MinValue) < oldest) continue;
                return source;
            }
            return null;
        }

        /// <summary>
        /// Record an automatic Check as satisfied by an earlier full native pass with the same reuse key. The Check
        /// names the source run, tree, workflow profile and sibling commits in <see cref="CheckRun.SatisfiedBy"/>
        /// and has no run duration, so no reader can take it for a run of its own.
        /// </summary>
        /// <returns>The completed record, or null when no reusable pass applies and the command must run.</returns>
        private async Task<CheckRun?> TryCompleteFromReusedPassAsync(CheckRun run, CheckRunReuseKey? key, CancellationToken token)
        {
            if (key == null) return null;
            CheckRun? source = await FindReusablePassAsync(run, key, token).ConfigureAwait(false);
            if (source == null) return null;

            List<string> siblings = key.SiblingShas.OrderBy(entry => entry, StringComparer.Ordinal).ToList();
            string text = "Satisfied by Check " + source.Id + ": it passed the same " + run.Type + " command in full on commit "
                + source.CommitHash + " at " + (source.CompletedUtc ?? DateTime.UtcNow).ToString("u") + " with the same source tree "
                + key.TreeHash + ", workflow profile " + (String.IsNullOrEmpty(key.WorkflowProfileId) ? "(none)" : key.WorkflowProfileId)
                + " and sibling commits " + (siblings.Count == 0 ? "(none)" : String.Join(", ", siblings))
                + ", so this check did not run the command again.";

            SemaphoreSlim stateLock = GetRunStateLock(run.Id);
            await stateLock.WaitAsync(token).ConfigureAwait(false);
            CheckRun? current;
            try
            {
                current = await _Database.CheckRuns.ReadAsync(run.Id, token: token).ConfigureAwait(false);
                if (current == null) throw new InvalidOperationException("The check run no longer exists.");
                if (current.Status != CheckRunStatusEnum.Pending) return current;

                DateTime now = DateTime.UtcNow;
                current.Status = CheckRunStatusEnum.Passed;
                current.ExitCode = 0;
                current.Command = run.Command;
                current.Output = text;
                current.Summary = text;
                current.SatisfiedBy = new CheckRunSatisfiedBy
                {
                    Kind = CheckRunSatisfiedBy.CheckRunReuse,
                    MissionId = source.MissionId ?? String.Empty,
                    Label = String.IsNullOrWhiteSpace(source.Label) ? run.Type.ToString() : source.Label!,
                    CommitHash = source.CommitHash ?? String.Empty,
                    PassedUtc = source.CompletedUtc ?? now,
                    SourceCheckRunId = source.Id,
                    TreeHash = key.TreeHash,
                    WorkflowProfileId = String.IsNullOrEmpty(key.WorkflowProfileId) ? null : key.WorkflowProfileId,
                    SiblingShas = siblings
                };
                current.StartedUtc = now;
                current.CompletedUtc = now;
                current.DurationMs = null;
                current.LastUpdateUtc = now;
                current = await _Database.CheckRuns.UpdateAsync(current, token).ConfigureAwait(false);
            }
            finally
            {
                stateLock.Release();
            }

            _Logging.Info(_Header + "check " + run.Id + " satisfied by check " + source.Id + " at tree " + key.TreeHash);
            OnCheckRunChanged?.Invoke(current);
            return current;
        }

        #endregion

        #region Private-Classes

        private sealed class ReuseKeyReceipt
        {
            public int Version { get; set; } = 0;

            public string CheckRunId { get; set; } = String.Empty;

            public string Key { get; set; } = String.Empty;

            public string TreeHash { get; set; } = String.Empty;

            public string WorkflowProfileId { get; set; } = String.Empty;

            public List<string> SiblingShas { get; set; } = new List<string>();
        }

        #endregion
    }
}
