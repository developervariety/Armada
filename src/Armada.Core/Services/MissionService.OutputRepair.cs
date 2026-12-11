namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Models;

    public partial class MissionService
    {
        #region Public-Members

        /// <summary>
        /// The normalizer call behind the format-only repair: it sends one tool-less prompt to the captain named by
        /// <see cref="Armada.Core.Settings.ArmadaSettings.OutputRepairNormalizerCaptainId"/> and returns its reply.
        /// When it is null, or the setting is empty, no repair is attempted and every format miss takes its full
        /// re-run.
        /// </summary>
        public Func<OutputRepairRequest, CancellationToken, Task<OutputRepairReply>>? OnRepairOutput { get; set; }

        #endregion

        #region Private-Methods

        /// <summary>
        /// Try one format-only repair of a Judge review a format check refused. Called only from the format-correction
        /// sites, before their full re-run. A review-gated mission, an output that was already repaired, or a missing
        /// normalizer skips the repair with a logged reason. An accepted repair replaces the parsed output (the
        /// original stays quoted after the restatement), records <see cref="OutputRepairService.RepairedEventType"/>,
        /// and leaves every later gate, including the Judge Check gate and its wait holds, to run on the repaired
        /// output as it would on any output.
        /// </summary>
        /// <param name="mission">Judge mission.</param>
        /// <param name="kind">Repair kind (an ArmadaMetrics Repair* kind value).</param>
        /// <param name="failureReason">The format check's refusal reason.</param>
        /// <param name="acceptedForm">The accepted form to state in the prompt.</param>
        /// <param name="expectedVerdict">The review's verdict.</param>
        /// <param name="allowedSources">Criteria text a restatement may quote.</param>
        /// <param name="passesCheck">The refusing format check.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when the mission's output was replaced by an accepted repair.</returns>
        private async Task<bool> TryRepairOutputFormatAsync(
            Mission mission,
            string kind,
            string? failureReason,
            string? acceptedForm,
            string expectedVerdict,
            IEnumerable<string>? allowedSources,
            Func<string, bool> passesCheck,
            CancellationToken token)
        {
            string? normalizerId = _Settings.OutputRepairNormalizerCaptainId;
            string? skip = null;
            if (String.IsNullOrWhiteSpace(normalizerId)) skip = "no normalizer captain is configured";
            else if (OnRepairOutput == null) skip = "the normalizer call is not wired";
            else if (mission.RequiresReview) skip = "the stage is review-gated";
            else if (OutputRepairService.IsRepaired(mission.AgentOutput)) skip = "the output was already repaired once";
            else if (String.IsNullOrWhiteSpace(mission.AgentOutput)) skip = "the output is empty";
            if (skip != null)
            {
                ArmadaMetrics.RecordStageRepair(kind, ArmadaMetrics.RepairSkipped);
                _Logging.Debug(_Header + "format repair of mission " + mission.Id + " skipped: " + skip);
                return false;
            }

            string original = mission.AgentOutput!;
            OutputRepairRequest request = new OutputRepairRequest
            {
                NormalizerCaptainId = normalizerId!,
                MissionId = mission.Id,
                TenantId = mission.TenantId,
                Kind = kind,
                FailureReason = failureReason ?? String.Empty,
                Prompt = OutputRepairService.BuildPrompt(failureReason, acceptedForm, original)
            };

            OutputRepairReply? reply;
            try
            {
                reply = await OnRepairOutput!(request, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ArmadaMetrics.RecordStageRepair(kind, ArmadaMetrics.RepairError);
                _Logging.Warn(_Header + "format repair of mission " + mission.Id + " failed; the stage takes its full re-run: " + ex.Message);
                return false;
            }

            OutputRepairDecision decision = OutputRepairService.Evaluate(original, reply, expectedVerdict, allowedSources, passesCheck);
            if (!decision.Accepted)
            {
                ArmadaMetrics.RecordStageRepair(kind, reply != null && reply.Success ? ArmadaMetrics.RepairRejected : ArmadaMetrics.RepairError);
                _Logging.Info(_Header + "format repair of mission " + mission.Id + " refused (" + decision.Reason
                    + "); the stage takes its full re-run");
                return false;
            }

            mission.AgentOutput = RuntimeLogFormatter.RedactSecrets(decision.RepairedOutput!);
            mission.LastUpdateUtc = DateTime.UtcNow;
            ArmadaMetrics.RecordStageRepair(kind, ArmadaMetrics.RepairAccepted);
            await AppendMissionActivityAsync(mission.Id,
                "Judge output repaired on format only (" + kind + "); the original output is kept below the restatement", token).ConfigureAwait(false);
            try
            {
                await _Database.Events.CreateAsync(new ArmadaEvent(OutputRepairService.RepairedEventType,
                    "Mission " + mission.Id + " output repaired on format only (" + kind + ")")
                {
                    EntityType = "mission",
                    EntityId = mission.Id,
                    MissionId = mission.Id,
                    VesselId = mission.VesselId,
                    VoyageId = mission.VoyageId,
                    TenantId = mission.TenantId,
                    UserId = mission.UserId,
                    Payload = JsonSerializer.Serialize(new OutputRepairEventPayload
                    {
                        Kind = kind,
                        NormalizerCaptainId = normalizerId!,
                        FailureReason = failureReason ?? String.Empty,
                        OriginalSha256 = JudgeFindingTriage.Hash(original),
                        RepairedSha256 = JudgeFindingTriage.Hash(mission.AgentOutput)
                    })
                }, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _Logging.Warn(_Header + "could not record the output repair event of mission " + mission.Id + ": " + ex.Message);
            }

            _Logging.Info(_Header + "format repair of mission " + mission.Id + " accepted (" + kind + ")");
            return true;
        }

        /// <summary>
        /// The criteria text a restatement may quote: the brief's acceptance criteria, the objective's current
        /// criteria, and the intermediate slice criteria of an integration review.
        /// </summary>
        private async Task<List<string>> ReadRepairCriteriaAsync(Mission mission, IReadOnlyList<string>? currentCriteria, CancellationToken token)
        {
            List<string> criteria = new List<string>(JudgeAcceptanceWalk.ExtractCriteria(mission.Description));
            if (currentCriteria != null) criteria.AddRange(currentCriteria);
            IReadOnlyList<string>? slice = await ReadIntermediateSliceCriteriaAsync(mission, token).ConfigureAwait(false);
            if (slice != null) criteria.AddRange(slice);
            return criteria;
        }

        /// <summary>
        /// The verdict word of a parsed Judge verdict, as a verdict marker names it.
        /// </summary>
        private static string JudgeVerdictLabel(JudgeVerdict verdict)
        {
            switch (verdict)
            {
                case JudgeVerdict.Pass: return "PASS";
                case JudgeVerdict.Fail: return "FAIL";
                case JudgeVerdict.NeedsRevision: return "NEEDS_REVISION";
                default: return String.Empty;
            }
        }

        #endregion

        #region Private-Classes

        private sealed class OutputRepairEventPayload
        {
            public string Kind { get; set; } = String.Empty;

            public string NormalizerCaptainId { get; set; } = String.Empty;

            public string FailureReason { get; set; } = String.Empty;

            public string OriginalSha256 { get; set; } = String.Empty;

            public string RepairedSha256 { get; set; } = String.Empty;
        }

        #endregion
    }
}
