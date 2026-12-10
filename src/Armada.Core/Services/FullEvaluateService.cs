namespace Armada.Core.Services
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Globalization;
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
    /// Full Evaluate: quick probes of one captain's model, then one battery run of a pack against that captain. The
    /// verdict and narrative are built only from the probe and grade counts. If every probe fails the battery run is
    /// skipped. Each evaluation is recorded as events when it starts and when it ends, so history survives a restart
    /// without a table of its own; an evaluation whose last record is Running and that no longer runs here is
    /// reported Interrupted. Only a global administrator may start or read evaluations, and they run over REST only
    /// because the battery run spends the captain's tokens.
    /// </summary>
    public sealed class FullEvaluateService
    {
        #region Public-Members

        /// <summary>
        /// Event type of a Full Evaluate record.
        /// </summary>
        public const string EventType = "captain.full_evaluation";

        /// <summary>
        /// Error of an evaluation that no longer runs in this Admiral.
        /// </summary>
        public const string InterruptedReason = "The Admiral stopped while the evaluation was running.";

        /// <summary>
        /// Most evaluations a list returns.
        /// </summary>
        public const int MaximumListLimit = 200;

        /// <summary>
        /// Default wait between probes: one second longer than the probe service's per-captain interval.
        /// </summary>
        public static readonly TimeSpan DefaultProbeInterval = CaptainModelProbeService.DefaultMinimumInterval + TimeSpan.FromSeconds(1);

        #endregion

        #region Private-Members

        private readonly string _Header = "[FullEvaluateService] ";
        private readonly DatabaseDriver _Database;
        private readonly LoggingModule _Logging;
        private readonly BatteryRunService _Battery;
        private readonly Func<AuthContext, string, CancellationToken, Task<CaptainModelProbeResult>> _Probe;
        private readonly TimeSpan _ProbeInterval;
        private readonly Func<DateTime> _Clock;
        private readonly ConcurrentDictionary<string, FullEvaluation> _Running = new ConcurrentDictionary<string, FullEvaluation>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _ByCaptain = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Task> _Tasks = new ConcurrentDictionary<string, Task>(StringComparer.Ordinal);
        private readonly object _Lock = new object();

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="logging">Logging module.</param>
        /// <param name="battery">Battery run service.</param>
        /// <param name="probe">Probes one captain as the given caller (normally <see cref="CaptainModelProbeService.ProbeAsync"/>).</param>
        /// <param name="probeInterval">Wait between probes, or null for <see cref="DefaultProbeInterval"/>.</param>
        /// <param name="clock">UTC clock, or null for the system clock.</param>
        /// <exception cref="ArgumentNullException">Thrown when a required argument is null.</exception>
        public FullEvaluateService(
            DatabaseDriver database,
            LoggingModule logging,
            BatteryRunService battery,
            Func<AuthContext, string, CancellationToken, Task<CaptainModelProbeResult>> probe,
            TimeSpan? probeInterval = null,
            Func<DateTime>? clock = null)
        {
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _Battery = battery ?? throw new ArgumentNullException(nameof(battery));
            _Probe = probe ?? throw new ArgumentNullException(nameof(probe));
            _ProbeInterval = probeInterval ?? DefaultProbeInterval;
            if (_ProbeInterval < TimeSpan.Zero) _ProbeInterval = TimeSpan.Zero;
            _Clock = clock ?? (() => DateTime.UtcNow);
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Start a Full Evaluate run. Validates the caller, captain and pack, records the start and returns the running
        /// evaluation; the probes and the battery run run in the background.
        /// </summary>
        /// <param name="auth">Caller. A global administrator is required.</param>
        /// <param name="request">Request.</param>
        /// <param name="token">Cancellation token for the start only.</param>
        /// <returns>The running evaluation.</returns>
        /// <exception cref="UnauthorizedAccessException">The caller is not a global administrator.</exception>
        /// <exception cref="ArgumentException">A missing or unknown captain or pack.</exception>
        /// <exception cref="InvalidOperationException">The captain already has an evaluation running.</exception>
        public async Task<FullEvaluation> StartAsync(AuthContext auth, FullEvaluationRequest request, CancellationToken token = default)
        {
            RequireAdmin(auth);
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.CaptainId)) throw new ArgumentException("captainId is required.", nameof(request));
            if (String.IsNullOrWhiteSpace(request.PackId)) throw new ArgumentException("packId is required.", nameof(request));

            Captain captain = await _Database.Captains.ReadAsync(request.CaptainId.Trim(), token).ConfigureAwait(false)
                ?? throw new ArgumentException("Captain '" + request.CaptainId + "' does not exist.", nameof(request));
            string packId = request.PackId.Trim();
            BatteryPackInfo? pack = _Battery.ListPacks().FirstOrDefault(item => String.Equals(item.Id, packId, StringComparison.Ordinal));
            if (pack == null) throw new ArgumentException("Unknown battery pack '" + packId + "'.", nameof(request));
            if (!pack.Valid) throw new ArgumentException("Battery pack '" + packId + "' is invalid: " + String.Join(" ", pack.Errors), nameof(request));

            FullEvaluation evaluation = new FullEvaluation
            {
                TenantId = captain.TenantId ?? Constants.DefaultTenantId,
                UserId = auth.UserId,
                CaptainId = captain.Id,
                CaptainName = captain.Name,
                Model = captain.Model,
                PackId = packId,
                Pipeline = String.IsNullOrWhiteSpace(request.Pipeline) ? null : request.Pipeline.Trim(),
                ProbesRequested = request.ProbeCount,
                StartedUtc = _Clock()
            };
            if (!_ByCaptain.TryAdd(captain.Id, evaluation.Id))
                throw new InvalidOperationException("Captain " + captain.Id + " already has a Full Evaluate run in progress (" + _ByCaptain[captain.Id] + ").");

            try
            {
                await RecordAsync(evaluation, token).ConfigureAwait(false);
            }
            catch
            {
                _ByCaptain.TryRemove(captain.Id, out _);
                throw;
            }

            _Running[evaluation.Id] = evaluation;
            FullEvaluation snapshot = Copy(evaluation);
            _Tasks[evaluation.Id] = Task.Run(() => ExecuteAsync(evaluation, auth, request));
            return snapshot;
        }

        /// <summary>
        /// Wait for an evaluation started by this service to finish. Returns at once for any other identifier.
        /// </summary>
        /// <param name="evaluationId">Evaluation identifier.</param>
        /// <returns>A task that completes when the evaluation ends.</returns>
        public Task WaitAsync(string evaluationId)
        {
            if (evaluationId != null && _Tasks.TryGetValue(evaluationId, out Task? running)) return running;
            return Task.CompletedTask;
        }

        /// <summary>
        /// Read one evaluation.
        /// </summary>
        /// <param name="auth">Caller. A global administrator is required.</param>
        /// <param name="evaluationId">Evaluation identifier.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The evaluation, or null when none has this identifier.</returns>
        /// <exception cref="UnauthorizedAccessException">The caller is not a global administrator.</exception>
        public async Task<FullEvaluation?> GetAsync(AuthContext auth, string evaluationId, CancellationToken token = default)
        {
            RequireAdmin(auth);
            if (String.IsNullOrWhiteSpace(evaluationId)) return null;
            List<FullEvaluation> history = await ReadHistoryAsync(null, token).ConfigureAwait(false);
            return history.FirstOrDefault(item => String.Equals(item.Id, evaluationId.Trim(), StringComparison.Ordinal));
        }

        /// <summary>
        /// List evaluations, newest first.
        /// </summary>
        /// <param name="auth">Caller. A global administrator is required.</param>
        /// <param name="captainId">Only this captain's evaluations, or null for all.</param>
        /// <param name="limit">Most evaluations to return, clamped to 1 through <see cref="MaximumListLimit"/>.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Evaluations.</returns>
        /// <exception cref="UnauthorizedAccessException">The caller is not a global administrator.</exception>
        public async Task<List<FullEvaluation>> ListAsync(AuthContext auth, string? captainId, int limit, CancellationToken token = default)
        {
            RequireAdmin(auth);
            List<FullEvaluation> history = await ReadHistoryAsync(String.IsNullOrWhiteSpace(captainId) ? null : captainId.Trim(), token).ConfigureAwait(false);
            return history.Take(Math.Clamp(limit, 1, MaximumListLimit)).ToList();
        }

        /// <summary>
        /// The verdict the counts support.
        /// </summary>
        /// <param name="evaluation">Evaluation.</param>
        /// <returns>Verdict.</returns>
        public static FullEvaluationVerdictEnum Decide(FullEvaluation evaluation)
        {
            if (evaluation == null) throw new ArgumentNullException(nameof(evaluation));
            int passed = evaluation.Probes.Count(probe => probe.Success);
            int failed = evaluation.Probes.Count - passed;
            if (evaluation.Probes.Count > 0 && passed == 0) return FullEvaluationVerdictEnum.Unreachable;
            if (evaluation.Status != FullEvaluationStatusEnum.Completed || evaluation.BatteryStatus != BatteryRunStatusEnum.Completed)
                return FullEvaluationVerdictEnum.Inconclusive;
            if (evaluation.BatteryPassed + evaluation.BatteryFailed == 0) return FullEvaluationVerdictEnum.Inconclusive;
            if (failed == 0 && evaluation.BatteryFailed == 0) return FullEvaluationVerdictEnum.Healthy;
            return FullEvaluationVerdictEnum.Degraded;
        }

        /// <summary>
        /// The narrative of an evaluation. Every number in it is a count or a latency from the evaluation itself.
        /// </summary>
        /// <param name="evaluation">Evaluation.</param>
        /// <param name="verdict">Verdict.</param>
        /// <returns>Narrative.</returns>
        public static string BuildNarrative(FullEvaluation evaluation, FullEvaluationVerdictEnum verdict)
        {
            if (evaluation == null) throw new ArgumentNullException(nameof(evaluation));
            StringBuilder text = new StringBuilder();
            int passed = evaluation.Probes.Count(probe => probe.Success);
            text.Append("Probes: ").Append(passed.ToString(CultureInfo.InvariantCulture)).Append(" of ")
                .Append(evaluation.Probes.Count.ToString(CultureInfo.InvariantCulture)).Append(" passed");
            List<long> latencies = evaluation.Probes.Where(probe => probe.Success).Select(probe => probe.LatencyMs).OrderBy(value => value).ToList();
            if (latencies.Count > 0)
                text.Append(" (median latency ").Append(ReliabilityAttemptStats.Percentile(latencies, 0.5).ToString(CultureInfo.InvariantCulture)).Append(" ms)");
            CaptainModelProbeResult? firstFailure = evaluation.Probes.FirstOrDefault(probe => !probe.Success);
            if (firstFailure != null && !String.IsNullOrWhiteSpace(firstFailure.Error)) text.Append("; first failure: ").Append(firstFailure.Error!.Trim());
            text.Append(". ");

            if (evaluation.BatteryStatus == null)
            {
                text.Append("Battery ").Append(evaluation.PackId).Append(": not run");
                if (!String.IsNullOrWhiteSpace(evaluation.BatterySkippedReason)) text.Append(" (").Append(evaluation.BatterySkippedReason!.Trim().TrimEnd('.')).Append(')');
                text.Append(". ");
            }
            else
            {
                int total = evaluation.BatteryPassed + evaluation.BatteryFailed + evaluation.BatteryCouldNotRun;
                text.Append("Battery ").Append(evaluation.PackId);
                if (!String.IsNullOrWhiteSpace(evaluation.Pipeline)) text.Append(" under pipeline ").Append(evaluation.Pipeline);
                text.Append(" (").Append(evaluation.BatteryStatus.Value.ToString()).Append("): ")
                    .Append(evaluation.BatteryPassed.ToString(CultureInfo.InvariantCulture)).Append(" of ")
                    .Append(total.ToString(CultureInfo.InvariantCulture)).Append(" tasks passed, ")
                    .Append(evaluation.BatteryFailed.ToString(CultureInfo.InvariantCulture)).Append(" failed, ")
                    .Append(evaluation.BatteryCouldNotRun.ToString(CultureInfo.InvariantCulture)).Append(" could not run. ");
            }

            text.Append("Verdict: ").Append(verdict.ToString()).Append(" - ").Append(Explain(verdict));
            return text.ToString();
        }

        #endregion

        #region Private-Methods

        private async Task ExecuteAsync(FullEvaluation evaluation, AuthContext auth, FullEvaluationRequest request)
        {
            FullEvaluationStatusEnum finalStatus = evaluation.Status;
            string? finalError = evaluation.Error;
            try
            {
                for (int i = 0; i < evaluation.ProbesRequested; i++)
                {
                    if (i > 0 && _ProbeInterval > TimeSpan.Zero) await Task.Delay(_ProbeInterval).ConfigureAwait(false);
                    CaptainModelProbeResult result = await ProbeOnceAsync(auth, evaluation.CaptainId).ConfigureAwait(false);
                    lock (_Lock) evaluation.Probes.Add(result);
                }

                if (evaluation.Probes.All(probe => !probe.Success))
                {
                    lock (_Lock) evaluation.BatterySkippedReason = "every probe failed, so the battery run was skipped";
                }
                else
                {
                    await RunBatteryAsync(evaluation, auth, request).ConfigureAwait(false);
                }

                finalStatus = FullEvaluationStatusEnum.Completed;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "evaluation " + evaluation.Id + " stopped: " + ex.Message);
                finalStatus = FullEvaluationStatusEnum.Failed;
                finalError = ex.Message;
            }
            finally
            {
                DateTime completedUtc = _Clock();
                lock (_Lock)
                {
                    evaluation.Status = finalStatus;
                    evaluation.Error = finalError;
                    evaluation.CompletedUtc = completedUtc;
                    FullEvaluationVerdictEnum verdict = Decide(evaluation);
                    evaluation.Verdict = verdict;
                    evaluation.Narrative = BuildNarrative(evaluation, verdict);
                }
                try
                {
                    await RecordAsync(evaluation, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "could not record the end of evaluation " + evaluation.Id + ": " + ex.Message);
                }

                _Running.TryRemove(evaluation.Id, out _);
                _ByCaptain.TryRemove(evaluation.CaptainId, out _);
                _Tasks.TryRemove(evaluation.Id, out _);
            }
        }

        private async Task<CaptainModelProbeResult> ProbeOnceAsync(AuthContext auth, string captainId)
        {
            try
            {
                CaptainModelProbeResult result = await _Probe(auth, captainId, CancellationToken.None).ConfigureAwait(false);
                return result ?? new CaptainModelProbeResult { CaptainId = captainId, Success = false, Error = "The probe returned no result." };
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                return new CaptainModelProbeResult { CaptainId = captainId, Success = false, Error = "The probe could not run: " + ex.Message };
            }
        }

        private async Task RunBatteryAsync(FullEvaluation evaluation, AuthContext auth, FullEvaluationRequest request)
        {
            BatteryRun run;
            try
            {
                run = await _Battery.StartAsync(new BatteryRunRequest
                {
                    CaptainId = evaluation.CaptainId,
                    PackId = evaluation.PackId,
                    CreateFixtureVessel = request.CreateFixtureVessel,
                    Pipeline = evaluation.Pipeline,
                    CaptainOverrides = request.CaptainOverrides
                }, auth.UserId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
            {
                evaluation.BatterySkippedReason = "the battery run could not start: " + ex.Message;
                return;
            }

            evaluation.BatteryRunId = run.Id;
            evaluation.BatteryStatus = run.Status;
            await _Battery.WaitAsync(run.Id).ConfigureAwait(false);
            BatteryRun stored = await _Database.BatteryRuns.ReadAsync(run.Id, CancellationToken.None).ConfigureAwait(false) ?? run;
            evaluation.BatteryStatus = stored.Status;
            evaluation.BatteryPassed = stored.Passed;
            evaluation.BatteryFailed = stored.Failed;
            evaluation.BatteryCouldNotRun = stored.CouldNotRun;
            if (stored.Status != BatteryRunStatusEnum.Completed && !String.IsNullOrWhiteSpace(stored.Error))
                evaluation.BatterySkippedReason = "the battery run ended " + stored.Status + ": " + stored.Error;
        }

        private async Task RecordAsync(FullEvaluation evaluation, CancellationToken token)
        {
            FullEvaluation snapshot = Copy(evaluation);
            ArmadaEvent record = new ArmadaEvent(EventType, "Full Evaluate " + snapshot.Status + " for captain " + snapshot.CaptainId)
            {
                TenantId = snapshot.TenantId,
                UserId = snapshot.UserId,
                CaptainId = snapshot.CaptainId,
                EntityType = "full_evaluation",
                EntityId = snapshot.Id,
                Payload = JsonSerializer.Serialize(snapshot)
            };
            await _Database.Events.CreateAsync(record, token).ConfigureAwait(false);
        }

        private async Task<List<FullEvaluation>> ReadHistoryAsync(string? captainId, CancellationToken token)
        {
            EnumerationResult<ArmadaEvent> records = await _Database.Events.EnumerateAsync(new EnumerationQuery
            {
                EventType = EventType,
                CaptainId = captainId,
                PageSize = 1000
            }, token).ConfigureAwait(false);

            Dictionary<string, FullEvaluation> latest = new Dictionary<string, FullEvaluation>(StringComparer.Ordinal);
            Dictionary<string, DateTime> latestAt = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            foreach (ArmadaEvent record in records.Objects)
            {
                if (String.IsNullOrWhiteSpace(record.Payload)) continue;
                FullEvaluation? item;
                try
                {
                    item = JsonSerializer.Deserialize<FullEvaluation>(record.Payload!);
                }
                catch (JsonException ex)
                {
                    _Logging.Warn(_Header + "skipped unreadable evaluation record " + record.Id + ": " + ex.Message);
                    continue;
                }

                if (item == null || String.IsNullOrWhiteSpace(item.Id)) continue;
                bool newer = !latestAt.TryGetValue(item.Id, out DateTime seen)
                    || record.CreatedUtc > seen
                    || (record.CreatedUtc == seen && item.Status != FullEvaluationStatusEnum.Running);
                if (!newer) continue;
                latest[item.Id] = item;
                latestAt[item.Id] = record.CreatedUtc;
            }

            List<FullEvaluation> history = new List<FullEvaluation>();
            foreach (FullEvaluation item in latest.Values)
            {
                if (item.Status == FullEvaluationStatusEnum.Running)
                {
                    if (_Running.TryGetValue(item.Id, out FullEvaluation? live))
                    {
                        history.Add(Copy(live));
                        continue;
                    }

                    item.Status = FullEvaluationStatusEnum.Interrupted;
                    item.Error = InterruptedReason;
                    item.Verdict = Decide(item);
                    item.Narrative = BuildNarrative(item, item.Verdict.Value);
                }

                history.Add(item);
            }

            return history.OrderByDescending(item => item.StartedUtc).ThenByDescending(item => item.Id, StringComparer.Ordinal).ToList();
        }

        private FullEvaluation Copy(FullEvaluation evaluation)
        {
            lock (_Lock)
            {
                return JsonSerializer.Deserialize<FullEvaluation>(JsonSerializer.Serialize(evaluation))!;
            }
        }

        private static void RequireAdmin(AuthContext auth)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (!auth.IsAuthenticated || !auth.IsAdmin || !String.IsNullOrWhiteSpace(auth.MissionId))
                throw new UnauthorizedAccessException("Full Evaluate requires a global administrator.");
        }

        private static string Explain(FullEvaluationVerdictEnum verdict)
        {
            switch (verdict)
            {
                case FullEvaluationVerdictEnum.Healthy: return "every probe passed and no graded battery task failed.";
                case FullEvaluationVerdictEnum.Degraded: return "the model answered, but a probe or a graded battery task failed.";
                case FullEvaluationVerdictEnum.Unreachable: return "every probe failed.";
                default: return "no battery task was graded or the evaluation did not finish.";
            }
        }

        #endregion
    }
}
