namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    public partial class ObjectiveService
    {
        /// <summary>Create a conservative proposal for an auto-dispatch objective with incomplete preflight. Nothing is answered or dispatched.</summary>
        public async Task<ObjectivePreflightDraft> DraftPreflightAsync(AuthContext auth, string id, CancellationToken token = default)
        {
            RequirePreflightOperator(auth);
            Objective resolved = await ReadAsync(auth, id, token).ConfigureAwait(false) ?? throw new ObjectiveNotFoundException();
            Objective objective = await ReadObjectiveRowAsync(auth, resolved.Id, token, applyLifecycle: false).ConfigureAwait(false) ?? throw new ObjectiveNotFoundException();
            if (!objective.AutoDispatchEnabled || ObjectiveLifecycleRules.IsTerminalStatus(objective.Status)
                || ObjectivePreflightEvaluator.IsComplete(objective.Preparation?.Preflight))
                throw new InvalidOperationException("preflight_draft_not_eligible");
            Objective expected = CopyDraftObjective(objective);
            objective.Preparation ??= new ObjectivePreparation();
            if (objective.Preparation.Claims == null || objective.Preparation.Claims.Any(claim => claim == null) || objective.CheckRunIds == null)
            {
                await RecordPreflightRefusalAsync(auth, objective.Id, false, token).ConfigureAwait(false);
                throw new InvalidOperationException("preflight_draft_inputs_invalid: claims and check IDs are required");
            }
            ObjectivePreflightDraft? prior = objective.Preparation.PreflightDraft;
            if (prior?.State == "Pending") throw new InvalidOperationException("preflight_draft_pending: review or reject the existing proposal");
            string fingerprint = PreflightInputDigest(objective);
            ObjectivePreflightDraft draft = new ObjectivePreflightDraft
            {
                Id = Guid.NewGuid().ToString("N"), InputSha256 = fingerprint,
                CreatedBy = auth.UserId!, CreatedUtc = DateTime.UtcNow,
                CreatedCredentialId = auth.CredentialId, CreatedPrincipalDisplay = auth.PrincipalDisplay,
                DraftedCount = (prior?.DraftedCount ?? 0) + 1,
                ApprovedCount = prior?.ApprovedCount ?? 0, RejectedCount = prior?.RejectedCount ?? 0,
                StaleCount = prior?.StaleCount ?? 0, FailedCount = prior?.FailedCount ?? 0
            };
            for (int number = 1; number <= ObjectivePreflight.QuestionCount; number++)
                draft.Questions.Add(new ObjectivePreflightAnswer
                {
                    Number = number, Answer = ObjectivePreflightAnswerEnum.Unanswered,
                    Note = "Unanswered: operator evidence review required. Read objective " + objective.Id
                        + "; inputs_sha256=" + fingerprint
                        + "; source=" + JsonSerializer.Serialize(objective.Preparation.Source, _JsonOptions)
                        + "; target=" + JsonSerializer.Serialize(objective.Preparation.Target, _JsonOptions)
                        + "; claims=" + String.Join(",", objective.Preparation.Claims.Select(claim => claim.Id))
                        + "; checks=" + String.Join(",", objective.CheckRunIds)
                });
            objective.Preparation.PreflightDraft = draft;
            await SavePreflightDraftAsync(auth, objective, expected, "drafted", token).ConfigureAwait(false);
            return draft;
        }

        /// <summary>Approve reviewed answers or reject one exact proposal. A stale approval never writes recorded answers.</summary>
        public async Task<ObjectivePreflightDraft> DecidePreflightDraftAsync(AuthContext auth, string id,
            ObjectivePreflightDraftDecision request, CancellationToken token = default)
        {
            RequirePreflightOperator(auth);
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 2000)
                throw new InvalidOperationException("preflight_draft_reason_required");
            Objective resolved = await ReadAsync(auth, id, token).ConfigureAwait(false) ?? throw new ObjectiveNotFoundException();
            Objective objective = await ReadObjectiveRowAsync(auth, resolved.Id, token, applyLifecycle: false).ConfigureAwait(false) ?? throw new ObjectiveNotFoundException();
            Objective expected = CopyDraftObjective(objective);
            ObjectivePreflightDraft draft = objective.Preparation?.PreflightDraft
                ?? throw new InvalidOperationException("preflight_draft_not_found");
            if (draft.Id != request.DraftId || draft.State != "Pending")
                throw new InvalidOperationException("preflight_draft_not_pending");
            if (request.Approve)
            {
                if (!objective.AutoDispatchEnabled || ObjectiveLifecycleRules.IsTerminalStatus(objective.Status)
                    || draft.InputSha256 != PreflightInputDigest(objective))
                {
                    await RecordPreflightRefusalAsync(auth, objective.Id, true, token).ConfigureAwait(false);
                    throw new InvalidOperationException("draft_inputs_stale: reject and redraft or re-review");
                }
                List<ObjectivePreflightAnswer> answers = request.Questions ?? new List<ObjectivePreflightAnswer>();
                if (answers.Count != ObjectivePreflight.QuestionCount || answers.Any(answer => answer == null) || answers.Select(answer => answer.Number).Distinct().Count() != ObjectivePreflight.QuestionCount
                    || answers.Any(answer => answer.Number < 1 || answer.Number > ObjectivePreflight.QuestionCount
                        || !Enum.IsDefined(answer.Answer) || answer.Answer == ObjectivePreflightAnswerEnum.Unanswered
                        || String.IsNullOrWhiteSpace(answer.Note) || answer.Note.Length > 2000))
                    throw new InvalidOperationException("preflight_draft_review_incomplete: each answer requires a cited basis, including owner question 13");
                DateTime now = DateTime.UtcNow;
                objective.Preparation!.Preflight = new ObjectivePreflight
                {
                    ReviewRetry = objective.Preparation.Preflight.ReviewRetry,
                    Questions = answers.OrderBy(answer => answer.Number).Select(answer => new ObjectivePreflightAnswer
                    {
                        Number = answer.Number, Answer = answer.Answer, Note = answer.Note,
                        AnsweredBy = auth.UserId!, AnsweredUtc = now
                    }).ToList()
                };
                draft.State = "Approved";
                draft.ApprovedCount++;
            }
            else
            {
                draft.State = "Rejected";
                draft.RejectedCount++;
            }
            draft.DecidedBy = auth.UserId;
            draft.DecidedCredentialId = auth.CredentialId;
            draft.DecidedPrincipalDisplay = auth.PrincipalDisplay;
            draft.DecidedUtc = DateTime.UtcNow;
            draft.DecisionReason = request.Reason.Trim();
            await SavePreflightDraftAsync(auth, objective, expected, request.Approve ? "approved" : "rejected", token).ConfigureAwait(false);
            return draft;
        }

        /// <summary>Explicitly draft eligible rows. Failures are named and counted; decisions remain operator actions.</summary>
        public async Task<ObjectivePreflightDraftSweep> SweepPreflightDraftsAsync(AuthContext auth, CancellationToken token = default)
        {
            RequirePreflightOperator(auth);
            await EnsureBackfilledAsync(token).ConfigureAwait(false);
            List<Objective> rows = auth.IsAdmin
                ? await _Database.Objectives.EnumerateAsync(token).ConfigureAwait(false)
                : auth.IsTenantAdmin
                    ? await _Database.Objectives.EnumerateAsync(auth.TenantId!, token).ConfigureAwait(false)
                    : await _Database.Objectives.EnumerateAsync(auth.TenantId!, auth.UserId!, token).ConfigureAwait(false);
            ObjectivePreflightDraftSweep result = new ObjectivePreflightDraftSweep();
            foreach (Objective row in rows)
            {
                result.Approved += row.Preparation?.PreflightDraft?.ApprovedCount ?? 0;
                result.Rejected += row.Preparation?.PreflightDraft?.RejectedCount ?? 0;
                if (!row.AutoDispatchEnabled || ObjectiveLifecycleRules.IsTerminalStatus(row.Status)
                    || ObjectivePreflightEvaluator.IsComplete(row.Preparation?.Preflight)
                    || row.Preparation?.PreflightDraft?.State == "Pending") continue;
                try
                {
                    await DraftPreflightAsync(auth, row.Id, token).ConfigureAwait(false);
                    result.Drafted++;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception exception)
                {
                    result.Failed++;
                    result.Failures.Add(row.Id + ": " + exception.Message);
                }
            }
            foreach (Objective row in rows)
            {
                Objective? stored = await ReadObjectiveRowAsync(auth, row.Id, token, applyLifecycle: false).ConfigureAwait(false);
                result.StaleTotal += stored?.Preparation?.PreflightDraft?.StaleCount ?? 0;
                result.FailedTotal += stored?.Preparation?.PreflightDraft?.FailedCount ?? 0;
            }
            await _Database.Events.CreateAsync(new ArmadaEvent
            {
                TenantId = auth.TenantId, UserId = auth.UserId,
                EventType = "objective.preflight_draft.sweep", EntityType = "objective-preflight-draft-sweep",
                Message = "Operator preflight draft sweep: drafted=" + result.Drafted + "; approved=" + result.Approved
                    + "; rejected=" + result.Rejected + "; failed=" + result.Failed + ".",
                Payload = JsonSerializer.Serialize(result, _JsonOptions)
            }, token).ConfigureAwait(false);
            return result;
        }

        private async Task RecordPreflightRefusalAsync(AuthContext auth, string id, bool stale, CancellationToken token)
        {
            // Audit-only CAS retries never copy proposed answers or alter the current dispatch authority.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                Objective current = await ReadObjectiveRowAsync(auth, id, token, applyLifecycle: false).ConfigureAwait(false)
                    ?? throw new ObjectiveNotFoundException();
                Objective expected = CopyDraftObjective(current);
                current.Preparation ??= new ObjectivePreparation();
                current.Preparation.PreflightDraft ??= new ObjectivePreflightDraft
                {
                    State = "Failed", CreatedBy = auth.UserId!, CreatedUtc = DateTime.UtcNow,
                    CreatedCredentialId = auth.CredentialId, CreatedPrincipalDisplay = auth.PrincipalDisplay
                };
                ObjectivePreflightDraft audit = current.Preparation.PreflightDraft;
                if (stale) audit.StaleCount++; else audit.FailedCount++;
                current.LastUpdateUtc = DateTime.UtcNow;
                if (!await _Database.Objectives.TryUpdateAsync(current, expected, token).ConfigureAwait(false)) continue;
                await WriteSnapshotAsync(auth, current, token).ConfigureAwait(false);
                await _Database.Events.CreateAsync(new ArmadaEvent
                {
                    TenantId = current.TenantId, UserId = current.UserId, EntityType = "objective", EntityId = current.Id,
                    EventType = stale ? "objective.preflight_draft.stale" : "objective.preflight_draft.failed",
                    Message = stale ? "Preflight inputs changed; approval refused." : "Preflight inputs are invalid; drafting refused.",
                    Payload = JsonSerializer.Serialize(audit, _JsonOptions)
                }, token).ConfigureAwait(false);
                return;
            }
            throw new InvalidOperationException("preflight_draft_audit_conflict: refusal count could not be recorded");
        }

        private static void RequirePreflightOperator(AuthContext auth)
        {
            if (auth == null || !auth.IsAuthenticated || String.IsNullOrWhiteSpace(auth.TenantId) || String.IsNullOrWhiteSpace(auth.UserId)
                || !String.IsNullOrWhiteSpace(auth.MissionId) || !String.IsNullOrWhiteSpace(auth.AskThreadId)
                || !String.IsNullOrWhiteSpace(auth.AskTurnId))
                throw new UnauthorizedAccessException("preflight_draft_operator_required");
        }

        private static Objective CopyDraftObjective(Objective objective)
        {
            Objective copy = JsonSerializer.Deserialize<Objective>(JsonSerializer.Serialize(objective, _JsonOptions), _JsonOptions)!;
            copy.StoredConcurrencyValues = objective.StoredConcurrencyValues;
            return copy;
        }

        private static string PreflightInputDigest(Objective objective)
        {
            Objective input = CopyDraftObjective(objective);
            input.Preparation ??= new ObjectivePreparation();
            input.Preparation.PreflightDraft = null;
            // The draft write changes only this bookkeeping time. All business inputs stay pinned.
            input.LastUpdateUtc = DateTime.UnixEpoch;
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(input, _JsonOptions)))).ToLowerInvariant();
        }

        private async Task SavePreflightDraftAsync(AuthContext auth, Objective objective, Objective expected,
            string action, CancellationToken token)
        {
            objective.LastUpdateUtc = DateTime.UtcNow;
            ObjectiveLifecycleRules.ApplyDispatchReadiness(objective);
            if (!await _Database.Objectives.TryUpdateAsync(objective, expected, token).ConfigureAwait(false))
            {
                await RecordPreflightRefusalAsync(auth, objective.Id, true, token).ConfigureAwait(false);
                throw new InvalidOperationException("draft_inputs_stale: concurrent objective write");
            }
            // The row contains decision identity, time and cumulative counts atomically with the answers.
            // The normal durable snapshot carries the same audit and supports objective restoration.
            await WriteSnapshotAsync(auth, objective, token).ConfigureAwait(false);
            await _Database.Events.CreateAsync(new ArmadaEvent
            {
                TenantId = objective.TenantId, UserId = objective.UserId, EntityType = "objective", EntityId = objective.Id,
                EventType = "objective.preflight_draft." + action,
                Message = "Operator preflight draft " + action + ".",
                Payload = JsonSerializer.Serialize(objective.Preparation!.PreflightDraft, _JsonOptions)
            }, token).ConfigureAwait(false);
            OnObjectiveChanged?.Invoke(objective);
        }
    }
}
