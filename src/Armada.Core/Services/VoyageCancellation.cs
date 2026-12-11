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
    /// Cancels a voyage and its active missions. Every voyage cancel goes through this one
    /// operation: the operator entry points (REST, WebSocket, MCP, remote control) and the
    /// internal retirement of a voyage a dispatch race or a failed dispatch leaves behind.
    /// </summary>
    public static class VoyageCancellation
    {
        /// <summary>
        /// Failure reason recorded on missions an operator cancels by cancelling their voyage.
        /// </summary>
        public const string OperatorCancelReason = "Voyage cancelled by operator.";

        /// <summary>
        /// Mark the voyage Cancelled and cancel every mission that is Pending, Assigned, InProgress, Testing, or Review.
        /// This helper is used to retire a newly created voyage that cannot be admitted or linked, so
        /// no mission from that orphan may remain active in the database.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="voyage">Voyage to cancel.</param>
        /// <param name="reason">Failure reason recorded on each cancelled mission.</param>
        /// <param name="token">Cancellation token.</param>
        /// <param name="recallCaptain">Optional process-stop and dock-reclaim action for assigned work.</param>
        public static async Task CancelVoyageAsync(
            DatabaseDriver database,
            Voyage voyage,
            string? reason,
            CancellationToken token = default,
            Func<string, CancellationToken, Task>? recallCaptain = null)
        {
            await CancelAsync(database, voyage, reason, recallCaptain, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Cancel a voyage and every mission in it that is Pending, Assigned, InProgress, Testing, or
        /// Review, and report what changed.
        /// <para>
        /// When <paramref name="recallCaptain"/> is supplied, every captain working a mission of the voyage
        /// is recalled first, which stops its agent process, and the voyage stays active if a recall
        /// throws. That is the captain of an Assigned or InProgress mission, and the captain of a Testing
        /// or Review mission it still holds; a mission waiting for a review decision has no running
        /// captain, so its former captain, now on other work, is not recalled. Without it, running agent processes are not stopped,
        /// so an operator cancel always supplies it. A voyage that is already Cancelled or Complete is
        /// returned unchanged with no cancelled missions.
        /// </para>
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="voyage">Voyage to cancel, already read under the caller's authorization scope.</param>
        /// <param name="reason">Failure reason recorded on each cancelled mission.</param>
        /// <param name="recallCaptain">Process-stop and dock-reclaim action for a captain id.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The stored voyage and the missions this call cancelled.</returns>
        public static async Task<VoyageCancellationResult> CancelAsync(
            DatabaseDriver database,
            Voyage voyage,
            string? reason,
            Func<string, CancellationToken, Task>? recallCaptain,
            CancellationToken token = default)
        {
            if (database == null) throw new ArgumentNullException(nameof(database));
            if (voyage == null) throw new ArgumentNullException(nameof(voyage));

            VoyageCancellationResult result = new VoyageCancellationResult { Voyage = voyage };
            if (voyage.Status == VoyageStatusEnum.Cancelled || voyage.Status == VoyageStatusEnum.Complete)
                return result;

            List<Mission> missions = await database.Missions.EnumerateByVoyageAsync(voyage.Id, token).ConfigureAwait(false);
            Dictionary<string, string> recalledActiveMissions = new Dictionary<string, string>(StringComparer.Ordinal);
            HashSet<string> recalledMissionIds = new HashSet<string>(StringComparer.Ordinal);
            if (recallCaptain != null)
            {
                List<string> assignedCaptains = new List<string>();
                foreach (Mission mission in missions)
                {
                    if (String.IsNullOrEmpty(mission.CaptainId) || !MissionStateMachine.IsActive(mission.Status)) continue;
                    recalledMissionIds.Add(mission.Id);
                    if (assignedCaptains.Contains(mission.CaptainId!, StringComparer.OrdinalIgnoreCase)) continue;
                    if (mission.Status == MissionStatusEnum.Testing || mission.Status == MissionStatusEnum.Review)
                    {
                        Captain? holder = await database.Captains.ReadAsync(mission.CaptainId!, token).ConfigureAwait(false);
                        if (holder == null || !String.Equals(holder.CurrentMissionId, mission.Id, StringComparison.Ordinal)) continue;
                    }
                    assignedCaptains.Add(mission.CaptainId!);
                }
                foreach (string captainId in assignedCaptains)
                {
                    // Keep the voyage nonterminal until every live writer is stopped. If recall
                    // fails, the exception escapes and occupancy remains conservative.
                    Captain? holder = await database.Captains.ReadAsync(captainId, token).ConfigureAwait(false);
                    Mission? active = missions.FirstOrDefault(m => m.Id == holder?.CurrentMissionId
                        && m.CaptainId == captainId
                        && (m.Status == MissionStatusEnum.Assigned || m.Status == MissionStatusEnum.InProgress));
                    await recallCaptain(captainId, CancellationToken.None).ConfigureAwait(false);
                    if (active != null) recalledActiveMissions[active.Id] = captainId;
                }
            }

            using IDisposable admission = await DirectLandingAdmission.AcquireAsync(database, voyage.TenantId, voyage.Id, String.Empty, token).ConfigureAwait(false);
            Voyage? current = await database.Voyages.ReadAsync(voyage.Id, token).ConfigureAwait(false);
            if (current == null || current.Status == VoyageStatusEnum.Cancelled || current.Status == VoyageStatusEnum.Complete)
            {
                result.Voyage = current ?? voyage;
                return result;
            }
            voyage = current;
            missions = await database.Missions.EnumerateByVoyageAsync(voyage.Id, token).ConfigureAwait(false);

            voyage.Status = VoyageStatusEnum.Cancelled;
            voyage.CompletedUtc = DateTime.UtcNow;
            voyage.LastUpdateUtc = DateTime.UtcNow;
            result.Voyage = await database.Voyages.UpdateAsync(voyage, token).ConfigureAwait(false);

            // A captain may have exited while its produced work still waits in a full DoD gate.
            // Preserve those mission outcomes, but stop every evaluation owned by this voyage.
            foreach (Mission mission in missions)
                DefinitionOfDoneGateRuns.Cancel(mission.Id);

            // A cancelled voyage never runs its armed Checks; leaving them Pending counts them as required forever.
            await VoyageCheckDiscard.DiscardPendingAsync(database, voyage.Id, VoyageCheckDiscard.VoyageCancelledReason, token).ConfigureAwait(false);

            foreach (Mission mission in missions)
            {
                Mission? cancelled = await TryCancelMissionAsync(
                    database,
                    mission,
                    reason,
                    recallCaptain,
                    recalledActiveMissions,
                    recalledMissionIds,
                    token).ConfigureAwait(false);
                if (cancelled != null)
                    result.CancelledMissions.Add(cancelled);
            }

            return result;
        }

        private static async Task<Mission?> TryCancelMissionAsync(
            DatabaseDriver database,
            Mission initialMission,
            string? reason,
            Func<string, CancellationToken, Task>? recallCaptain,
            Dictionary<string, string> recalledActiveMissions,
            HashSet<string> recalledMissionIds,
            CancellationToken token)
        {
            const int maxAttempts = 3;
            Mission? currentMission = initialMission;
            for (int attempt = 0; attempt < maxAttempts && currentMission != null; attempt++)
            {
                bool failedByThisRecall = currentMission.Status == MissionStatusEnum.Failed
                    && recalledActiveMissions.TryGetValue(currentMission.Id, out string? recalledCaptainId)
                    && String.Equals(currentMission.CaptainId, recalledCaptainId, StringComparison.Ordinal);
                if (!MissionStateMachine.IsCancelledWithVoyage(currentMission.Status) && !failedByThisRecall)
                    return null;

                if (recallCaptain != null
                    && !String.IsNullOrEmpty(currentMission.CaptainId)
                    && MissionStateMachine.IsActive(currentMission.Status)
                    && !recalledMissionIds.Contains(currentMission.Id))
                {
                    bool shouldRecall = true;
                    if (currentMission.Status == MissionStatusEnum.Testing || currentMission.Status == MissionStatusEnum.Review)
                    {
                        Captain? owner = await database.Captains.ReadAsync(currentMission.CaptainId!, token).ConfigureAwait(false);
                        shouldRecall = owner != null && String.Equals(owner.CurrentMissionId, currentMission.Id, StringComparison.Ordinal);
                    }

                    if (shouldRecall)
                    {
                        string racingCaptainId = currentMission.CaptainId!;
                        bool wasActiveRun = currentMission.Status == MissionStatusEnum.Assigned
                            || currentMission.Status == MissionStatusEnum.InProgress;
                        recalledMissionIds.Add(currentMission.Id);
                        await recallCaptain(racingCaptainId, CancellationToken.None).ConfigureAwait(false);
                        if (wasActiveRun) recalledActiveMissions[currentMission.Id] = racingCaptainId;

                        currentMission = await database.Missions.ReadAsync(currentMission.Id, token).ConfigureAwait(false);
                        if (currentMission == null) return null;

                        bool updatedFailedByRecall = currentMission.Status == MissionStatusEnum.Failed
                            && recalledActiveMissions.TryGetValue(currentMission.Id, out string? recalledId)
                            && String.Equals(currentMission.CaptainId, recalledId, StringComparison.Ordinal);
                        if (!MissionStateMachine.IsCancelledWithVoyage(currentMission.Status) && !updatedFailedByRecall)
                            return null;
                    }
                }

                if (!String.IsNullOrEmpty(currentMission.CaptainId))
                {
                    Captain? captain = await database.Captains.ReadAsync(currentMission.CaptainId, token).ConfigureAwait(false);
                    if (captain != null && String.Equals(captain.CurrentMissionId, currentMission.Id, StringComparison.Ordinal))
                    {
                        List<Mission> otherActive = await database.Missions
                            .EnumerateByCaptainAsync(captain.Id, token).ConfigureAwait(false);
                        if (!otherActive.Any(other =>
                            !String.Equals(other.Id, currentMission.Id, StringComparison.Ordinal)
                            && (other.Status == MissionStatusEnum.InProgress || other.Status == MissionStatusEnum.Assigned)))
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

                currentMission.Status = MissionStatusEnum.Cancelled;
                currentMission.FailureReason = reason;
                currentMission.ProcessId = null;
                currentMission.CompletedUtc = DateTime.UtcNow;
                currentMission.LastUpdateUtc = DateTime.UtcNow;
                if (await MissionStatusWrites.TryWriteAsync(database.Missions, currentMission, token).ConfigureAwait(false))
                    return currentMission;

                currentMission = await database.Missions.ReadAsync(currentMission.Id, token).ConfigureAwait(false);
            }

            return null;
        }
    }
}
