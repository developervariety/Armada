namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Cancels one mission. Every operator cancel of a single mission goes through this one operation, so the
    /// finished-mission refusal, the captain recall and the dependent-stage cascade apply wherever it is requested.
    /// </summary>
    public static class MissionCancellation
    {
        /// <summary>
        /// Failure reason recorded on a mission an operator cancels.
        /// </summary>
        public const string OperatorCancelReason = "Mission cancelled by operator.";

        /// <summary>
        /// Refusal code for a mission whose status has no transition to Cancelled.
        /// </summary>
        public const string NotCancellableCode = "mission_not_cancellable";

        /// <summary>
        /// Refusal code for a mission whose captain could not be recalled; the mission stays live.
        /// </summary>
        public const string RecallFailedCode = "captain_recall_failed";

        /// <summary>
        /// Cancel a mission.
        /// <para>
        /// A mission whose status has no transition to Cancelled (Complete, Failed, Cancelled) is refused and keeps its
        /// outcome. When the mission's captain is working it and holds no other Assigned or InProgress mission, the
        /// captain is recalled first, which stops its agent process and releases it; if the recall throws, the cancel
        /// is refused and the mission stays live. The mission is then written Cancelled, a definition-of-done gate still
        /// running for it is stopped, and every stage waiting on it through its voyage's dependency chain is cancelled
        /// with it.
        /// </para>
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="mission">Mission, already read under the caller's authorization scope.</param>
        /// <param name="reason">Failure reason recorded on the mission.</param>
        /// <param name="recallCaptain">Process-stop and release action for a captain id; without it the captain's
        /// database state is released but no process is stopped.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>What changed, or the refusal.</returns>
        public static async Task<MissionCancellationResult> CancelAsync(
            DatabaseDriver database,
            Mission mission,
            string? reason,
            Func<string, CancellationToken, Task>? recallCaptain,
            CancellationToken token = default)
        {
            if (database == null) throw new ArgumentNullException(nameof(database));
            if (mission == null) throw new ArgumentNullException(nameof(mission));

            if (!MissionStateMachine.IsValidTransition(mission.Status, MissionStatusEnum.Cancelled))
            {
                return MissionCancellationResult.Refused(mission, NotCancellableCode,
                    "Mission " + mission.Id + " is " + mission.Status + " and cannot be cancelled; a finished mission keeps its outcome.");
            }

            bool activeOnEntry = mission.Status == MissionStatusEnum.Assigned || mission.Status == MissionStatusEnum.InProgress;
            string? recalledCaptainId = null;
            if (!String.IsNullOrEmpty(mission.CaptainId))
            {
                Captain? captain = await database.Captains.ReadAsync(mission.CaptainId, token).ConfigureAwait(false);
                if (captain != null && String.Equals(captain.CurrentMissionId, mission.Id, StringComparison.Ordinal))
                {
                    List<Mission> captainMissions = await database.Missions.EnumerateByCaptainAsync(captain.Id, token).ConfigureAwait(false);
                    bool holdsOtherWork = captainMissions.Any(other =>
                        !String.Equals(other.Id, mission.Id, StringComparison.Ordinal)
                        && (other.Status == MissionStatusEnum.InProgress || other.Status == MissionStatusEnum.Assigned));
                    if (!holdsOtherWork)
                    {
                        if (recallCaptain != null)
                        {
                            try
                            {
                                await recallCaptain(captain.Id, CancellationToken.None).ConfigureAwait(false);
                                recalledCaptainId = captain.Id;
                            }
                            catch (Exception ex)
                            {
                                return MissionCancellationResult.Refused(mission, RecallFailedCode,
                                    "Captain " + captain.Id + " could not be recalled, so mission " + mission.Id + " stays live: " + ex.Message);
                            }
                        }
                        else
                        {
                            captain.State = CaptainStateEnum.Idle;
                            captain.CurrentMissionId = null;
                            captain.CurrentDockId = null;
                            captain.ProcessId = null;
                            captain.RecoveryAttempts = 0;
                            captain.LastUpdateUtc = DateTime.UtcNow;
                            await database.Captains.UpdateAsync(captain, token).ConfigureAwait(false);
                        }
                    }
                }
            }

            using IDisposable admission = await DirectLandingAdmission.AcquireAsync(database, mission.TenantId, mission.VoyageId, mission.Id, token).ConfigureAwait(false);
            Mission? current = await database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
            // Recall itself marks its current Assigned/InProgress mission Failed. That expected
            // transition belongs to this cancel; unrelated terminal outcomes still keep their verdict.
            bool failedByThisRecall = current != null && activeOnEntry && recalledCaptainId != null
                && current.Status == MissionStatusEnum.Failed
                && String.Equals(current.CaptainId, recalledCaptainId, StringComparison.Ordinal);
            if (current == null || (!failedByThisRecall && !MissionStateMachine.IsValidTransition(current.Status, MissionStatusEnum.Cancelled)))
                return MissionCancellationResult.Refused(current ?? mission, NotCancellableCode,
                    "Mission " + mission.Id + " changed while its captain was recalled and cannot be cancelled.");
            mission = current;

            mission.Status = MissionStatusEnum.Cancelled;
            if (!String.IsNullOrWhiteSpace(reason)) mission.FailureReason = reason;
            mission.ProcessId = null;
            mission.CompletedUtc = DateTime.UtcNow;
            mission.LastUpdateUtc = DateTime.UtcNow;
            if (!await MissionStatusWrites.TryWriteAsync(database.Missions, mission, token).ConfigureAwait(false))
                return MissionCancellationResult.Refused(mission, NotCancellableCode,
                    "Mission " + mission.Id + " changed to " + mission.Status + " while it was being cancelled; " + MissionStatusWrites.StatusChangedCode + ".");
            Mission stored = mission;

            // A produced mission may still be inside its definition-of-done gate. The gate runs the vessel's full
            // build and test command under the host-wide slot, so stop it: work nobody will land must not hold the
            // slot other gates are waiting for. The completion handler records the gate as cancelled.
            DefinitionOfDoneGateRuns.Cancel(stored.Id);
            CaptainSuiteLeaseRegistry.ReleaseForMission(stored.Id);
            await CaptainSuiteCommandLease.EndMissionAsync(database, stored.Id, token).ConfigureAwait(false);

            List<Mission> dependents = await MissionDependentCancellation.CancelBlockedAsync(
                database,
                stored,
                "Blocked by cancelled dependency " + stored.Id + ".",
                token).ConfigureAwait(false);

            return MissionCancellationResult.Cancelled(stored, dependents, recalledCaptainId);
        }
    }
}
