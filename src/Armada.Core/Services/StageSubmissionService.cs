namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Stores the typed plan, verdict or result a captain submits for its own mission, and validates each submission
    /// with the same parser that reads the stage's marker text. Only a mission credential may submit, only for its own
    /// running mission, and only the kind that matches the mission's persona: an Architect submits a plan, a Judge a
    /// verdict, every other persona a result. A payload the parser rejects is still stored, marked invalid with the
    /// parser's reasons, so the captain can read why and submit again. Completion prefers the latest valid submission
    /// of the current attempt and keeps the captain's marker text as the fallback.
    /// </summary>
    public sealed class StageSubmissionService
    {
        #region Public-Members

        /// <summary>Largest submitted text, in characters.</summary>
        public const int MaximumTextLength = 512 * 1024;

        /// <summary>Refusal: the caller is not a mission credential.</summary>
        public const string RefusalMissionCredentialRequired = "mission_credential_required";

        /// <summary>Refusal: the call named a mission other than the credential's own.</summary>
        public const string RefusalMissionMismatch = "mission_mismatch";

        /// <summary>Refusal: the credential's mission does not exist.</summary>
        public const string RefusalMissionNotFound = "mission_not_found";

        /// <summary>Refusal: the mission is not assigned or in progress.</summary>
        public const string RefusalMissionNotRunning = "mission_not_running";

        /// <summary>Refusal: the mission has no captain.</summary>
        public const string RefusalNoCaptain = "no_captain";

        /// <summary>Refusal: the submission kind does not match the mission's persona.</summary>
        public const string RefusalPersonaMismatch = "persona_mismatch";

        /// <summary>Refusal: the submitted text is larger than <see cref="MaximumTextLength"/>.</summary>
        public const string RefusalPayloadTooLarge = "payload_too_large";

        /// <summary>Separator line constant preserved for backwards compatibility.</summary>
        public const string OutputSeparator = "----- Armada typed stage submission -----";

        /// <summary>Heading written between the authoritative submission and the quoted original output.</summary>
        public const string OriginalOutputHeading = "## Original Captain Output (typed submission)";

        #endregion

        #region Private-Members

        private readonly string _Header = "[StageSubmissionService] ";
        private readonly DatabaseDriver _Database;
        private readonly LoggingModule? _Logging;

        private static readonly JsonSerializerOptions _JsonOptions = new JsonSerializerOptions();

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="logging">Optional logging module.</param>
        public StageSubmissionService(DatabaseDriver database, LoggingModule? logging = null)
        {
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Logging = logging;
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// The submission kind a persona submits: Architect a plan, Judge a verdict, every other persona a result.
        /// </summary>
        /// <param name="persona">Mission persona; null is Worker.</param>
        /// <returns>The kind the persona may submit.</returns>
        public static StageSubmissionKindEnum KindForPersona(string? persona)
        {
            string normalized = PersonaCatalog.NormalizeName(String.IsNullOrWhiteSpace(persona) ? PersonaCatalog.Worker : persona);
            if (String.Equals(normalized, PersonaCatalog.Architect, StringComparison.OrdinalIgnoreCase)) return StageSubmissionKindEnum.Plan;
            if (String.Equals(normalized, PersonaCatalog.Judge, StringComparison.OrdinalIgnoreCase)) return StageSubmissionKindEnum.Verdict;
            return StageSubmissionKindEnum.Result;
        }

        /// <summary>
        /// Normalize a declared Judge verdict to PASS, FAIL or NEEDS_REVISION.
        /// </summary>
        /// <param name="verdict">Declared verdict.</param>
        /// <returns>The normalized verdict, or null when it is not one of the three.</returns>
        public static string? NormalizeVerdict(string? verdict)
        {
            string value = (verdict ?? String.Empty).Trim().Replace(' ', '_').ToUpperInvariant();
            if (value == "PASS" || value == "FAIL" || value == "NEEDS_REVISION") return value;
            return null;
        }

        /// <summary>
        /// Validate a payload with the stage's own parser. A plan must parse as a valid versioned plan, which includes
        /// the final-integration barrier rules. A verdict must name PASS, FAIL or NEEDS_REVISION, must agree with any
        /// verdict marker in its report, and a PASS must carry the acceptance walk for the mission's criteria. A result
        /// must hold every report section the persona's contract requires.
        /// </summary>
        /// <param name="mission">Mission the payload is for.</param>
        /// <param name="kind">Submission kind.</param>
        /// <param name="text">Submitted text.</param>
        /// <param name="verdict">Declared verdict for a verdict submission.</param>
        /// <returns>The validation errors; empty when the payload is valid.</returns>
        public static List<string> Validate(Mission mission, StageSubmissionKindEnum kind, string? text, string? verdict)
        {
            return Validate(mission, kind, text, verdict, null, 5);
        }

        /// <summary>
        /// Validate a payload with the stage's own parser using optional live narrowed acceptance criteria and
        /// the vessel's finding-triage threshold.
        /// </summary>
        /// <param name="mission">Mission the payload is for.</param>
        /// <param name="kind">Submission kind.</param>
        /// <param name="text">Submitted text.</param>
        /// <param name="verdict">Declared verdict for a verdict submission.</param>
        /// <param name="currentCriteria">Live narrowed objective or slice acceptance criteria, or null to read from <see cref="Mission.Description"/>.</param>
        /// <param name="judgeFindingThreshold">Vessel finding triage threshold (1-100).</param>
        /// <returns>The validation errors; empty when the payload is valid.</returns>
        public static List<string> Validate(
            Mission mission,
            StageSubmissionKindEnum kind,
            string? text,
            string? verdict,
            IReadOnlyList<string>? currentCriteria,
            int judgeFindingThreshold = 5)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            List<string> errors = new List<string>();
            if (String.IsNullOrWhiteSpace(text))
            {
                errors.Add("text is empty");
                return errors;
            }
            if (text.Contains(OriginalOutputHeading, StringComparison.Ordinal)
                || text.Contains(OutputRepairService.OriginalOutputHeading, StringComparison.Ordinal))
            {
                errors.Add("submitted text cannot contain an archived output heading");
                return errors;
            }

            switch (kind)
            {
                case StageSubmissionKindEnum.Plan:
                    ValidatePlan(text, errors);
                    break;
                case StageSubmissionKindEnum.Verdict:
                    ValidateVerdict(mission, text, verdict, currentCriteria, judgeFindingThreshold, errors);
                    break;
                default:
                    List<string> missing = StageReportContract.MissingSections(mission.Persona, text, mission.Mode);
                    foreach (string section in missing)
                        errors.Add("report is missing the '" + section + "' section");
                    break;
            }

            return errors;
        }

        /// <summary>
        /// Store one submission for the caller's own mission.
        /// </summary>
        /// <param name="caller">Authenticated caller; must carry a mission credential.</param>
        /// <param name="requestedMissionId">Mission id the call named, or null to use the credential's mission.</param>
        /// <param name="kind">Submission kind.</param>
        /// <param name="text">Submitted text.</param>
        /// <param name="verdict">Declared verdict for a verdict submission.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The stored row with its validation result, or a refusal.</returns>
        public async Task<StageSubmissionOutcome> SubmitAsync(
            AuthContext caller,
            string? requestedMissionId,
            StageSubmissionKindEnum kind,
            string? text,
            string? verdict,
            CancellationToken token = default)
        {
            if (caller == null) throw new ArgumentNullException(nameof(caller));
            if (_Database.StageSubmissions == null)
                throw new InvalidOperationException("The database driver has no stage submission store.");

            if (String.IsNullOrWhiteSpace(caller.MissionId))
                return StageSubmissionOutcome.Refuse(RefusalMissionCredentialRequired, "Only a captain's mission credential may submit a stage result.");
            string missionId = caller.MissionId!;
            if (!String.IsNullOrWhiteSpace(requestedMissionId)
                && !String.Equals(requestedMissionId!.Trim(), missionId, StringComparison.Ordinal))
                return StageSubmissionOutcome.Refuse(RefusalMissionMismatch, "A captain may submit only for its own mission.");
            if (text != null && text.Length > MaximumTextLength)
                return StageSubmissionOutcome.Refuse(RefusalPayloadTooLarge, "The submitted text is longer than " + MaximumTextLength + " characters.");

            Mission? mission = await _Database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
            if (mission == null
                || (!String.IsNullOrEmpty(caller.TenantId) && !String.Equals(mission.TenantId, caller.TenantId, StringComparison.Ordinal)))
                return StageSubmissionOutcome.Refuse(RefusalMissionNotFound, "The credential's mission was not found.");
            if (mission.Status != MissionStatusEnum.Assigned && mission.Status != MissionStatusEnum.InProgress)
                return StageSubmissionOutcome.Refuse(RefusalMissionNotRunning, "The mission is " + mission.Status + ", not running.");
            if (String.IsNullOrWhiteSpace(mission.CaptainId))
                return StageSubmissionOutcome.Refuse(RefusalNoCaptain, "The mission has no captain.");

            StageSubmissionKindEnum expected = KindForPersona(mission.Persona);
            if (expected != kind)
                return StageSubmissionOutcome.Refuse(
                    RefusalPersonaMismatch,
                    "A " + PersonaCatalog.NormalizeName(mission.Persona ?? PersonaCatalog.Worker) + " mission submits a "
                    + expected.ToString().ToLowerInvariant() + ", not a " + kind.ToString().ToLowerInvariant() + ".");

            string? normalizedVerdict = kind == StageSubmissionKindEnum.Verdict ? (NormalizeVerdict(verdict) ?? verdict) : null;
            int judgeFindingThreshold = 5;
            IReadOnlyList<string>? currentCriteria = null;
            if (kind == StageSubmissionKindEnum.Verdict)
            {
                if (!String.IsNullOrWhiteSpace(mission.VesselId))
                {
                    Vessel? vessel = await _Database.Vessels.ReadAsync(mission.VesselId!, token).ConfigureAwait(false);
                    if (vessel != null && vessel.JudgeFindingThreshold >= 1 && vessel.JudgeFindingThreshold <= 100)
                        judgeFindingThreshold = vessel.JudgeFindingThreshold;
                }

                currentCriteria = await ReadCurrentAcceptanceCriteriaAsync(mission, token).ConfigureAwait(false);
            }

            List<string> errors = Validate(mission, kind, text, verdict, currentCriteria, judgeFindingThreshold);
            StageSubmissionPayload payload = new StageSubmissionPayload
            {
                Text = text ?? String.Empty,
                Verdict = normalizedVerdict
            };

            StageSubmission submission = new StageSubmission
            {
                TenantId = mission.TenantId,
                UserId = mission.UserId,
                MissionId = mission.Id,
                AttemptId = await ReadCurrentAttemptIdAsync(mission, token).ConfigureAwait(false),
                CaptainId = mission.CaptainId,
                Persona = mission.Persona,
                Kind = kind,
                PayloadJson = JsonSerializer.Serialize(payload, _JsonOptions),
                Valid = errors.Count == 0,
                Errors = errors,
                CreatedUtc = DateTime.UtcNow
            };

            StageSubmission stored = await _Database.StageSubmissions.CreateAsync(submission, token).ConfigureAwait(false);
            _Logging?.Debug(_Header + "stored " + kind + " submission " + stored.Id + " for mission " + mission.Id
                + (stored.Valid ? " (valid)" : " (invalid: " + errors.Count + " errors)"));
            return new StageSubmissionOutcome { Submission = stored, Errors = errors };
        }

        /// <summary>
        /// Read the payload of a stored submission.
        /// </summary>
        /// <param name="submission">Stored submission.</param>
        /// <returns>The payload, or null when the stored JSON does not deserialize.</returns>
        public static StageSubmissionPayload? ReadPayload(StageSubmission? submission)
        {
            if (submission == null || String.IsNullOrWhiteSpace(submission.PayloadJson)) return null;
            try
            {
                return JsonSerializer.Deserialize<StageSubmissionPayload>(submission.PayloadJson!, _JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// The text a submission adds to a captain's output: the submitted text, and for a verdict a closing
        /// verdict marker line so every reader that takes the last verdict reads the submitted one.
        /// </summary>
        /// <param name="submission">A valid submission.</param>
        /// <returns>The block to append, or null when the payload is unreadable.</returns>
        public static string? CanonicalBlock(StageSubmission submission)
        {
            if (submission == null) throw new ArgumentNullException(nameof(submission));
            StageSubmissionPayload? payload = ReadPayload(submission);
            if (payload == null || String.IsNullOrWhiteSpace(payload.Text)) return null;
            StringBuilder sb = new StringBuilder();
            sb.Append(payload.Text.TrimEnd());
            if (submission.Kind == StageSubmissionKindEnum.Verdict)
            {
                string? verdict = NormalizeVerdict(payload.Verdict);
                if (verdict == null) return null;
                sb.Append("\n\n[ARMADA:VERDICT] ").Append(verdict);
            }

            return sb.ToString();
        }

        /// <summary>
        /// Combine a captain's output with a valid submission. The authoritative submission comes first so every
        /// completion parser, section check, acceptance walk, finding reader and plan fence reader evaluates it alone,
        /// while any original printed output stays preserved verbatim below it as a quoted block.
        /// </summary>
        /// <param name="agentOutput">The captain's printed output.</param>
        /// <param name="submission">The submission to prefer, or null.</param>
        /// <returns>The combined output, or the original output when there is nothing to combine.</returns>
        public static string? CombineOutput(string? agentOutput, StageSubmission? submission)
        {
            if (submission == null || !submission.Valid) return agentOutput;
            string? block = CanonicalBlock(submission);
            if (block == null) return agentOutput;
            string original = agentOutput ?? String.Empty;
            if (String.IsNullOrWhiteSpace(original)) return block;
            return block.TrimEnd() + OutputRepairService.QuoteOriginalBlock(OriginalOutputHeading, original.TrimEnd());
        }

        /// <summary>
        /// Read the latest valid submission of the mission's current attempt. A submission counts only when it was
        /// stored at or after the newest attempt started (or the mission started, when no attempt row exists), so a
        /// relaunch never inherits an earlier attempt's submission.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="mission">Mission being completed.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The submission to prefer, or null.</returns>
        public static async Task<StageSubmission?> ReadPreferredAsync(DatabaseDriver database, Mission mission, CancellationToken token = default)
        {
            if (database == null) throw new ArgumentNullException(nameof(database));
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (database.StageSubmissions == null) return null;

            List<StageSubmission> rows = await database.StageSubmissions.EnumerateByMissionAsync(mission.Id, token).ConfigureAwait(false);
            if (rows.Count == 0) return null;
            DateTime since = await ReadAttemptStartAsync(database, mission, token).ConfigureAwait(false);
            StageSubmissionKindEnum expected = KindForPersona(mission.Persona);
            return rows
                .Where(r => r.Valid && r.Kind == expected && r.CreatedUtc >= since)
                .OrderByDescending(r => r.CreatedUtc)
                .ThenByDescending(r => r.Id, StringComparer.Ordinal)
                .FirstOrDefault();
        }

        #endregion

        #region Private-Methods

        private static void ValidatePlan(string text, List<string> errors)
        {
            if (!ArchitectVersionedPlanParser.ContainsPlanFence(text))
            {
                errors.Add("plan has no armada-plan fence");
                return;
            }

            ArchitectParseResult result = new ArchitectOutputParser().Parse(text, Int32.MaxValue);
            if (result.Verdict == ArchitectParseVerdict.Valid) return;
            if (result.Errors.Count == 0)
            {
                errors.Add("plan parse verdict is " + result.Verdict);
                return;
            }

            foreach (ArchitectParseError error in result.Errors)
            {
                string where = String.IsNullOrWhiteSpace(error.MissionId) ? String.Empty : error.MissionId + ": ";
                errors.Add(where + error.Message);
            }
        }

        private static void ValidateVerdict(
            Mission mission,
            string text,
            string? verdict,
            IReadOnlyList<string>? currentCriteria,
            int judgeFindingThreshold,
            List<string> errors)
        {
            string? normalized = NormalizeVerdict(verdict);
            if (normalized == null)
            {
                errors.Add("verdict must be PASS, FAIL or NEEDS_REVISION");
                return;
            }

            foreach (ProgressParser.ProgressSignal signal in ProgressParser.ParseAll(text))
            {
                if (!String.Equals(signal.Type, "verdict", StringComparison.Ordinal)) continue;
                string? marked = NormalizeVerdict(signal.Value);
                if (!String.Equals(marked, normalized, StringComparison.Ordinal))
                {
                    errors.Add("verdict " + normalized + " disagrees with the report's own [ARMADA:VERDICT] "
                        + (marked ?? signal.Value.Trim()));
                }
            }

            bool hasCriterionConflicts = JudgeCriterionConflicts.Extract(text).Count > 0;
            if (normalized == "PASS")
            {
                List<string> missingSections = JudgeReviewSections.Missing(text, mission.IsReadOnlyMode, null);
                if (missingSections.Count > 0)
                    errors.Add("PASS verdict report is missing required review sections: " + String.Join(", ", missingSections));

                if (MissionService.ExtractJudgeNarrative(text).Length < 120)
                    errors.Add("PASS verdict review narrative is too short (minimum 120 characters)");

                string? walkFailure = JudgeAcceptanceWalk.ValidatePass(text, mission.Description, currentCriteria);
                if (walkFailure != null) errors.Add(walkFailure);

                if (JudgeFindingTriage.HasSection(text) && !hasCriterionConflicts)
                {
                    JudgeFindingTriageResult triage = JudgeFindingTriage.Evaluate(text, judgeFindingThreshold, allowEmpty: true);
                    if (!triage.IsValid) errors.Add(triage.Error!);
                    else if (triage.Blocking.Count > 0) errors.Add("PASS verdict cannot contain blocking findings");
                }
            }
            else
            {
                if (!hasCriterionConflicts)
                {
                    JudgeFindingTriageResult triage = JudgeFindingTriage.Evaluate(text, judgeFindingThreshold, allowEmpty: false);
                    if (!triage.IsValid) errors.Add(triage.Error!);
                }
            }
        }

        private async Task<IReadOnlyList<string>?> ReadCurrentAcceptanceCriteriaAsync(Mission mission, CancellationToken token)
        {
            if (String.IsNullOrEmpty(mission.VoyageId)) return null;
            try
            {
                Objective? linked = await VoyageObjectiveResolver.ResolveAsync(_Database, mission.VoyageId!, token).ConfigureAwait(false);
                if (linked == null) return null;

                List<Mission> voyageMissions = await _Database.Missions.EnumerateByVoyageAsync(mission.VoyageId!, token).ConfigureAwait(false);
                IReadOnlyList<string>? sliceCriteria = MissionService.ResolveIntermediateSliceCriteria(mission, voyageMissions);
                if (sliceCriteria != null) return sliceCriteria;

                List<string> criteria = new List<string>();
                if (linked.AcceptanceCriteria != null)
                {
                    foreach (string item in linked.AcceptanceCriteria)
                    {
                        if (!String.IsNullOrWhiteSpace(item)) criteria.Add(item);
                    }
                }

                return criteria;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging?.Warn(_Header + "could not read live acceptance criteria of mission " + mission.Id + ": " + ex.Message);
                return null;
            }
        }

        private async Task<string?> ReadCurrentAttemptIdAsync(Mission mission, CancellationToken token)
        {
            try
            {
                ProductionFactPage<MissionAttemptProvenance> page = await _Database.MissionAttempts
                    .EnumerateByMissionAsync(mission.TenantId, mission.Id, 100, token).ConfigureAwait(false);
                MissionAttemptProvenance? running = page.Items
                    .Where(a => a.Outcome == MissionAttemptOutcomeEnum.Running)
                    .OrderByDescending(a => a.StartedUtc)
                    .FirstOrDefault();
                return running?.Id;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _Logging?.Warn(_Header + "could not read the running attempt of mission " + mission.Id + ": " + ex.Message);
                return null;
            }
        }

        private static async Task<DateTime> ReadAttemptStartAsync(DatabaseDriver database, Mission mission, CancellationToken token)
        {
            DateTime fallback = mission.StartedUtc ?? DateTime.MinValue;
            if (database.MissionAttempts == null) return fallback;
            ProductionFactPage<MissionAttemptProvenance> page = await database.MissionAttempts
                .EnumerateByMissionAsync(mission.TenantId, mission.Id, 100, token).ConfigureAwait(false);
            if (page.Items.Count == 0) return fallback;
            return page.Items.Max(a => a.StartedUtc);
        }

        #endregion
    }
}
