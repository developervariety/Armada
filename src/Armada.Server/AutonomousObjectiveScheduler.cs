namespace Armada.Server
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using SyslogLogging;

    /// <summary>
    /// Background sweep service that selects eligible objectives, applies guardrails,
    /// auto-dispatches each through AdmiralService, links the resulting voyage, and
    /// reconciles objectives whose linked voyage has completed to Completed status.
    /// </summary>
    public sealed class AutonomousObjectiveScheduler : IDisposable
    {
        #region Public-Members

        /// <summary>
        /// Whether the scheduler is allowed to auto-dispatch eligible objectives.
        /// </summary>
        /// <remarks>
        /// Every scheduler setting is read from and written to the live settings section on each
        /// use. Settings reload replaces that section, so a settings-file edit takes effect on the
        /// next tick, and a later persist writes the edited values back rather than older copies.
        /// </remarks>
        public bool Enabled => Section.Enabled;

        /// <summary>
        /// Whether the scheduler is temporarily paused.
        /// </summary>
        public bool Paused => Section.Paused;

        /// <summary>
        /// Identity of the authenticated caller that set the pause, or null when unattributed.
        /// </summary>
        public string? PausedBy => Section.PausedBy;

        /// <summary>
        /// UTC time the pause was set, or null when unattributed.
        /// </summary>
        public DateTime? PausedUtc => Section.PausedUtc;

        /// <summary>
        /// Why the pause was set, or null.
        /// </summary>
        public string? PauseReason => Section.PauseReason;

        /// <summary>
        /// Minutes between scheduled sweep ticks.
        /// </summary>
        public int IntervalMinutes => Section.IntervalMinutes;

        /// <summary>
        /// Maximum number of objectives with simultaneously active linked voyages.
        /// </summary>
        public int MaxConcurrentVoyages => Section.MaxConcurrentVoyages;

        /// <summary>
        /// Maximum number of active objective voyages allowed on one vessel.
        /// </summary>
        public int MaxConcurrentVoyagesPerVessel => Section.MaxConcurrentVoyagesPerVessel;

        /// <summary>
        /// Whether eligible campaigns rotate within each owner priority band.
        /// </summary>
        public bool FairShareWithinPriorityBands => Section.FairShareWithinPriorityBands;

        /// <summary>
        /// Last successfully served campaign key in each priority band for this process.
        /// </summary>
        public IReadOnlyDictionary<ObjectivePriorityEnum, string> LastServedCampaignByPriority
        {
            get
            {
                lock (_FairShareLock)
                    return new Dictionary<ObjectivePriorityEnum, string>(_LastServedCampaignByPriority);
            }
        }

        /// <summary>
        /// UTC timestamp of the last completed sweep tick, or null if no tick has run.
        /// </summary>
        public DateTime? LastTickUtc { get; private set; }

        /// <summary>
        /// Short plain-text summary of the last sweep result.
        /// </summary>
        public string? LastResultSummary { get; private set; }

        /// <summary>
        /// Number of active voyages (Open or InProgress) that hold repository work, as of the last sweep tick.
        /// Every sweep refreshes it, including one that is disabled or paused.
        /// </summary>
        /// <remarks>
        /// This counts EVERY active voyage with a mission on a vessel, including one an operator dispatched
        /// by hand and one linked to no objective --
        /// not only voyages this scheduler dispatched. That is deliberate: the number exists to
        /// apply back-pressure, and a second autonomous voyage against an objective a human is
        /// already working duplicates the work rather than adding throughput. The consequence is
        /// that the count can exceed MaxConcurrentVoyages, because the limit gates what the
        /// SCHEDULER starts and cannot gate what an operator starts.
        /// </remarks>
        public int ActiveDispatchedCount { get; private set; }

        /// <summary>
        /// Reason the last sweep skipped dispatch (e.g. "disabled", "paused", "max_concurrent", or per-reason
        /// counts such as "dispatch_preflight=3"), "no_eligible_objectives" when nothing was eligible,
        /// "sweep_in_progress" while a sweep runs, "sweep_failed" when the sweep threw, or null only when the
        /// last sweep dispatched work.
        /// </summary>
        public string? LastSkipReason { get; private set; }

        /// <summary>
        /// Objectives the last completed sweep examined and did not dispatch, each with its reason, in
        /// examination order and capped at <see cref="MaxSkippedObjectivesReported"/>. Empty when the last
        /// sweep examined none or dispatched every one it examined.
        /// </summary>
        public IReadOnlyList<ObjectiveSchedulerSkippedObjective> LastSweepSkippedObjectives { get; private set; }
            = Array.Empty<ObjectiveSchedulerSkippedObjective>();

        /// <summary>
        /// Number of objectives the last completed sweep examined and did not dispatch, including any past the
        /// cap on <see cref="LastSweepSkippedObjectives"/>.
        /// </summary>
        public int LastSweepSkippedObjectiveCount { get; private set; }

        /// <summary>
        /// Most skipped objectives <see cref="LastSweepSkippedObjectives"/> lists.
        /// </summary>
        public const int MaxSkippedObjectivesReported = 20;

        /// <summary>
        /// True while a scheduling sweep holds the single-flight lock and is doing work.
        /// </summary>
        public bool SweepInProgress { get; private set; }

        /// <summary>
        /// UTC timestamp at which the current or most recent sweep started.
        /// </summary>
        public DateTime? LastSweepStartedUtc { get; private set; }

        /// <summary>
        /// UTC timestamp at which the most recent sweep completed or failed.
        /// </summary>
        public DateTime? LastSweepCompletedUtc { get; private set; }

        /// <summary>
        /// Total candidate count in the current or most recent sweep snapshot.
        /// </summary>
        public int SweepCandidateCount { get; private set; }

        /// <summary>
        /// Candidates examined in the current or most recent sweep.
        /// </summary>
        public int SweepCandidatesExamined { get; private set; }

        /// <summary>
        /// Voyages dispatched in the current or most recent sweep.
        /// </summary>
        public int SweepDispatchedCount { get; private set; }

        /// <summary>
        /// True when candidate or elapsed-time limits stopped the most recent sweep.
        /// </summary>
        public bool LastSweepBoundReached { get; private set; }

        /// <summary>
        /// Most recent sweep-level or candidate-dispatch error, or null after a successful sweep starts.
        /// </summary>
        public string? LastSweepError { get; private set; }

        /// <summary>
        /// Number of debounced event-triggered sweeps that started in this process.
        /// </summary>
        public long EventTriggeredSweepCount => Interlocked.Read(ref _EventTriggeredSweepCount);

        /// <summary>
        /// Most objectives one preflight-blocked event names; the event gives the full count.
        /// </summary>
        public const int MaxBlockedObjectivesNamed = 20;

        #endregion

        #region Private-Members

        private const string _Header = "[AutonomousObjectiveScheduler] ";

        // The blocked set each vessel's last preflight-blocked note named, keyed by vessel id. A note is posted
        // only when the set changes, so a backlog that stays blocked is announced once, not on every sweep.
        private readonly Dictionary<string, string> _PostedPreflightBlocks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly object _PreflightBlockLock = new object();

        // The live scheduler section. Read on every use: settings reload swaps the section object.
        private AutonomousObjectiveSchedulerSettings Section => _Settings.AutonomousObjectiveScheduler;
        // The fleet-wide dispatch hold, read once per sweep so an engaged hold is reported by its own
        // name and never as a dispatch fault. Null in tests that do not model a hold.
        private readonly DispatchHold? _DispatchHold;

        private readonly DatabaseDriver _Database;
        private readonly ObjectiveService _Objectives;
        private readonly IAdmiralService _Admiral;
        private readonly IMergeQueueService _MergeQueue;
        private readonly ArmadaSettings _Settings;
        private readonly LoggingModule _Logging;
        private readonly LaneStateRecorder _LaneStates;
        private readonly ICodeIndexService? _CodeIndex;
        private readonly IObjectiveDispatchPreviewService? _ObjectiveDispatchPreview;
        private readonly SemaphoreSlim _SweepLock = new SemaphoreSlim(1, 1);
        private readonly object _RefillLock = new object();
        private readonly object _FairShareLock = new object();
        private readonly CancellationTokenSource _RefillLifetime = new CancellationTokenSource();
        private readonly TimeSpan _RefillDebounceDelay;
        private readonly TimeSpan _SweepTimeBudget;
        private readonly int _MaxCandidatesPerSweep;
        private Task? _RefillTask;
        private bool _RefillRequested;
        private bool _Disposed;
        private long _EventTriggeredSweepCount;
        private string? _CandidateCursorObjectiveId;
        private readonly Dictionary<ObjectivePriorityEnum, string> _LastServedCampaignByPriority =
            new Dictionary<ObjectivePriorityEnum, string>();

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate the scheduler with required dependencies.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="objectives">Objective service.</param>
        /// <param name="admiral">Admiral service for voyage dispatch.</param>
        /// <param name="mergeQueue">Merge queue service for back-pressure gating.</param>
        /// <param name="settings">Armada settings; the scheduler reads and writes its section on every use.</param>
        /// <param name="logging">Logging module.</param>
        /// <param name="codeIndex">Optional code index service for index-update gating.</param>
        /// <param name="dispatchHold">Optional fleet-wide dispatch hold.</param>
        /// <param name="objectiveDispatchPreview">Optional shared objective dispatch preflight.</param>
        /// <param name="refillDebounceDelay">Optional event-refill debounce delay; tests can shorten it.</param>
        /// <param name="maxCandidatesPerSweep">Maximum candidates examined by one sweep.</param>
        /// <param name="sweepTimeBudget">Maximum elapsed candidate-processing time in one sweep.</param>
        public AutonomousObjectiveScheduler(
            DatabaseDriver database,
            ObjectiveService objectives,
            IAdmiralService admiral,
            IMergeQueueService mergeQueue,
            ArmadaSettings settings,
            LoggingModule logging,
            ICodeIndexService? codeIndex = null,
            DispatchHold? dispatchHold = null,
            IObjectiveDispatchPreviewService? objectiveDispatchPreview = null,
            TimeSpan? refillDebounceDelay = null,
            int maxCandidatesPerSweep = 100,
            TimeSpan? sweepTimeBudget = null)
        {
            _DispatchHold = dispatchHold;
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Objectives = objectives ?? throw new ArgumentNullException(nameof(objectives));
            _Admiral = admiral ?? throw new ArgumentNullException(nameof(admiral));
            _MergeQueue = mergeQueue ?? throw new ArgumentNullException(nameof(mergeQueue));
            _Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _Logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _LaneStates = new LaneStateRecorder(database, logging);
            _CodeIndex = codeIndex;
            _ObjectiveDispatchPreview = objectiveDispatchPreview;
            _RefillDebounceDelay = refillDebounceDelay ?? TimeSpan.FromSeconds(1);
            if (_RefillDebounceDelay < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(refillDebounceDelay));
            if (maxCandidatesPerSweep < 1)
                throw new ArgumentOutOfRangeException(nameof(maxCandidatesPerSweep));
            _MaxCandidatesPerSweep = maxCandidatesPerSweep;
            _SweepTimeBudget = sweepTimeBudget ?? TimeSpan.FromSeconds(20);
            if (_SweepTimeBudget <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(sweepTimeBudget));
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Write the live settings, including the scheduler section, to the settings file.
        /// </summary>
        /// <remarks>
        /// A change made through the scheduler lives in the settings section, and the section is
        /// rebuilt from the file at the next Admiral start. A scheduler enabled over MCP and never
        /// written therefore reverts at restart, and an autonomous campaign stops with no failure
        /// for anyone to notice. Writing the file is the second half of the change, not an
        /// optimisation, so every caller that changes scheduler state must call this.
        /// </remarks>
        /// <returns>True when the settings file was written.</returns>
        public async Task<bool> TryPersistAsync()
        {
            try
            {
                await _Settings.SaveAsync().ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not persist scheduler settings: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Allow the scheduler to dispatch objectives on subsequent sweeps.
        /// </summary>
        public void Enable() => Section.Enabled = true;

        /// <summary>
        /// Prevent the scheduler from dispatching objectives.
        /// </summary>
        public void Disable() => Section.Enabled = false;

        /// <summary>
        /// Temporarily suspend dispatch without clearing the Enabled flag. Record who set the
        /// pause, when and why: a pause outlives the session that set it, and without an owner
        /// nobody can tell a live deploy window from a departed peer's leftover.
        /// </summary>
        /// <param name="pausedBy">Identity of the authenticated caller that pauses, or null.</param>
        /// <param name="reason">Why the pause is set, or null.</param>
        public void Pause(string? pausedBy = null, string? reason = null)
        {
            AutonomousObjectiveSchedulerSettings section = Section;
            section.PausedBy = String.IsNullOrWhiteSpace(pausedBy) ? null : pausedBy.Trim();
            section.PausedUtc = DateTime.UtcNow;
            section.PauseReason = String.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
            section.Paused = true;
        }

        /// <summary>
        /// Resume from a paused state and drop the pause attribution.
        /// </summary>
        public void Resume()
        {
            AutonomousObjectiveSchedulerSettings section = Section;
            section.Paused = false;
            section.PausedBy = null;
            section.PausedUtc = null;
            section.PauseReason = null;
        }

        /// <summary>
        /// Set the sweep interval, clamped to 1-1440 minutes.
        /// </summary>
        /// <param name="minutes">New interval in minutes.</param>
        public void SetIntervalMinutes(int minutes)
        {
            Section.IntervalMinutes = Math.Max(1, Math.Min(1440, minutes));
        }

        /// <summary>
        /// Set the maximum number of concurrently active objective voyages, clamped to 1-50.
        /// </summary>
        /// <param name="max">New concurrency cap.</param>
        public void SetMaxConcurrentVoyages(int max)
        {
            Section.MaxConcurrentVoyages = Math.Max(1, Math.Min(50, max));
        }

        /// <summary>
        /// Set the maximum active objective voyages on one vessel, clamped to 1-50.
        /// </summary>
        /// <param name="max">New per-vessel concurrency cap.</param>
        public void SetMaxConcurrentVoyagesPerVessel(int max)
        {
            Section.MaxConcurrentVoyagesPerVessel = Math.Max(1, Math.Min(50, max));
        }

        /// <summary>
        /// Enable or disable campaign rotation within owner priority bands.
        /// </summary>
        public void SetFairShareWithinPriorityBands(bool enabled)
        {
            lock (_FairShareLock)
            {
                Section.FairShareWithinPriorityBands = enabled;
                if (!enabled) _LastServedCampaignByPriority.Clear();
            }
        }

        /// <summary>
        /// Fire-and-forget background sweep. The caller is never blocked.
        /// OperationCanceledException is swallowed silently; all other errors are logged as warnings.
        /// </summary>
        /// <param name="token">Cancellation token.</param>
        public void TriggerBackgroundSweep(CancellationToken token = default)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await SweepAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "background sweep failed: " + ex.Message);
                }
            }, CancellationToken.None);
        }

        /// <summary>
        /// Request one debounced sweep that does not wait for the periodic interval.
        /// Rapid requests coalesce. A request that arrives during a sweep schedules one
        /// additional debounced pass after the current pass.
        /// </summary>
        public void RequestRefill()
        {
            lock (_RefillLock)
            {
                if (_Disposed) return;
                _RefillRequested = true;
                if (_RefillTask == null)
                    _RefillTask = Task.Run(ProcessRefillRequestsAsync, CancellationToken.None);
            }
        }

        /// <summary>
        /// Request a refill when an objective becomes dispatchable or completes a dependency.
        /// </summary>
        /// <param name="objective">Changed objective.</param>
        public void NotifyObjectiveChanged(Objective objective)
        {
            if (objective == null) throw new ArgumentNullException(nameof(objective));
            if (objective.Status == ObjectiveStatusEnum.Completed
                || (objective.AutoDispatchEnabled
                    && (objective.Status == ObjectiveStatusEnum.Scoped
                        || objective.Status == ObjectiveStatusEnum.Planned)))
                RequestRefill();
        }

        /// <summary>
        /// Run one bounded scheduling sweep: reconcile completed objectives, then dispatch eligible ones.
        /// Non-reentrant; concurrent calls return immediately without running a second sweep.
        /// Skips the work portion if the last tick ran within IntervalMinutes, so the health loop
        /// can call this on every heartbeat without over-triggering.
        /// </summary>
        /// <param name="token">Cancellation token.</param>
        public async Task SweepAsync(CancellationToken token = default)
        {
            await SweepAsync(false, false, token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            Task? refillTask;
            lock (_RefillLock)
            {
                if (_Disposed) return;
                _Disposed = true;
                refillTask = _RefillTask;
            }

            _RefillLifetime.Cancel();
            try
            {
                refillTask?.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
            }

            _RefillLifetime.Dispose();
        }

        private async Task SweepAsync(bool ignoreInterval, bool waitForActiveSweep, CancellationToken token)
        {
            if (waitForActiveSweep)
                await _SweepLock.WaitAsync(token).ConfigureAwait(false);
            else if (!await _SweepLock.WaitAsync(0, token).ConfigureAwait(false))
            {
                // A concurrent periodic or event trigger must not start a second sweep. Preserve
                // one coalesced request so work that became ready during the active pass is seen
                // immediately after it, rather than waiting for the periodic interval.
                RequestRefill();
                return;
            }

            try
            {
                if (!ignoreInterval
                    && LastTickUtc.HasValue
                    && (DateTime.UtcNow - LastTickUtc.Value).TotalMinutes < IntervalMinutes)
                {
                    _Logging.Debug(_Header + "sweep skipped: interval not elapsed (" + IntervalMinutes + " min).");
                    return;
                }

                SweepInProgress = true;
                LastSweepStartedUtc = DateTime.UtcNow;
                SweepCandidateCount = 0;
                SweepCandidatesExamined = 0;
                SweepDispatchedCount = 0;
                LastSweepBoundReached = false;
                LastSweepError = null;
                // Null means "work was dispatched", so a read while the sweep runs must not see it.
                LastSkipReason = "sweep_in_progress";
                LastResultSummary = "running candidates=0/0 dispatched=0";
                List<ObjectiveSchedulerSkippedObjective> skippedObjectives = new List<ObjectiveSchedulerSkippedObjective>();
                int skippedObjectiveCount = 0;
                void SkipObjective(Dictionary<string, int> reasons, Objective skippedObjective, string reason, string? detail)
                {
                    RecordSkip(reasons, reason);
                    skippedObjectiveCount++;
                    if (skippedObjectives.Count < MaxSkippedObjectivesReported)
                    {
                        skippedObjectives.Add(new ObjectiveSchedulerSkippedObjective
                        {
                            ObjectiveId = skippedObjective.Id,
                            Title = skippedObjective.Title ?? String.Empty,
                            Reason = String.IsNullOrWhiteSpace(reason) ? "unknown" : reason,
                            Detail = FirstDetail(detail)
                        });
                    }
                }

                if (!Enabled)
                {
                    await RefreshActiveDispatchedCountAsync(token).ConfigureAwait(false);
                    _Logging.Debug(_Header + "sweep skipped: scheduler is disabled.");
                    await EmitSystemEventAsync("objective_scheduler.skipped_disabled",
                        "Autonomous objective scheduler sweep skipped: scheduler is disabled.", token).ConfigureAwait(false);
                    LastSkipReason = "disabled";
                    LastResultSummary = "skipped (disabled)";
                    PublishSkippedObjectives(skippedObjectives, skippedObjectiveCount);
                    return;
                }

                if (Paused)
                {
                    await RefreshActiveDispatchedCountAsync(token).ConfigureAwait(false);
                    _Logging.Debug(_Header + "sweep skipped: scheduler is paused.");
                    await EmitSystemEventAsync("objective_scheduler.skipped_paused",
                        "Autonomous objective scheduler sweep skipped: scheduler is paused.", token).ConfigureAwait(false);
                    LastSkipReason = "paused";
                    LastResultSummary = "skipped (paused)";
                    PublishSkippedObjectives(skippedObjectives, skippedObjectiveCount);
                    return;
                }

                AuthContext systemAuth = BuildSystemAuth();
                List<Objective> snapshot = await ReadAllObjectivesAsync(systemAuth, token).ConfigureAwait(false);

                int reconciledCount = await ReconcileCompletedObjectivesAsync(systemAuth, snapshot, token).ConfigureAwait(false);

                snapshot = await ReadAllObjectivesAsync(systemAuth, token).ConfigureAwait(false);
                List<Objective> eligible = _ObjectiveDispatchPreview == null
                    ? AutonomousObjectiveSelector.SelectEligible(snapshot)
                    : AutonomousObjectiveSelector.SelectCandidates(snapshot);
                Dictionary<string, int> skipReasons = new Dictionary<string, int>(StringComparer.Ordinal);

                Dictionary<string, string> campaignByObjectiveId = new Dictionary<string, string>(StringComparer.Ordinal);
                bool fairShareEnabled;
                Dictionary<ObjectivePriorityEnum, string> fairShareCursor;
                lock (_FairShareLock)
                {
                    fairShareEnabled = FairShareWithinPriorityBands;
                    // A settings reload can turn rotation off without going through the setter, so the
                    // cursor is dropped here too; re-enabling starts a fresh rotation either way.
                    if (!fairShareEnabled) _LastServedCampaignByPriority.Clear();
                    fairShareCursor = new Dictionary<ObjectivePriorityEnum, string>(_LastServedCampaignByPriority);
                }
                if (fairShareEnabled)
                {
                    eligible = ObjectiveFairShareOrder.Apply(
                        eligible,
                        snapshot,
                        fairShareCursor,
                        out campaignByObjectiveId);
                }

                eligible = RotateAfterCursor(eligible, _CandidateCursorObjectiveId);
                SweepCandidateCount = eligible.Count;
                LastResultSummary = "running candidates=0/" + SweepCandidateCount + " dispatched=0";

                ActiveVoyageSummary active = await CountActiveDispatchedAsync(token).ConfigureAwait(false);
                ActiveDispatchedCount = active.Total;
                int capacity = MaxConcurrentVoyages - active.Total;
                VesselLaneMap lanes = await BuildLanesAsync(token).ConfigureAwait(false);
                await ObserveLaneStateAsync(lanes, eligible, active, capacity, token).ConfigureAwait(false);

                if (capacity <= 0)
                {
                    string concurrencyDetail = active.Total + " active voyage(s) contain repository work, "
                        + "including unlinked voyages dispatched by an operator; limit is " + MaxConcurrentVoyages;
                    _Logging.Debug(_Header + "sweep: concurrency limit reached (" + concurrencyDetail + ").");
                    await EmitSystemEventAsync("objective_scheduler.skipped_max_concurrent",
                        "Autonomous objective scheduler dispatch skipped: " + concurrencyDetail + ".", token).ConfigureAwait(false);
                    if (skipReasons.Count == 0)
                    {
                        LastSkipReason = "max_concurrent";
                        LastResultSummary = "reconciled=" + reconciledCount + " dispatched=0 (max_concurrent)";
                    }
                    else
                    {
                        RecordSkip(skipReasons, "max_concurrent");
                        LastSkipReason = DescribeSkips(skipReasons);
                        LastResultSummary = "reconciled=" + reconciledCount + " dispatched=0 skipped=" + LastSkipReason;
                    }
                    PublishSkippedObjectives(skippedObjectives, skippedObjectiveCount);
                    return;
                }

                // An engaged dispatch hold refuses every dispatch, so it is read ONCE here rather than
                // discovered per candidate as an exception. Reported by name: while a deploy window
                // is open, LastSkipReason must not read as a fault, or a real fault arriving during
                // the window is indistinguishable from the hold and is never investigated.
                DispatchHoldSnapshot? hold = _DispatchHold?.Snapshot();
                if (hold != null)
                {
                    string holdDetail = "dispatch hold engaged by " + (String.IsNullOrWhiteSpace(hold.SetBy) ? "unknown" : hold.SetBy)
                        + " at " + hold.SetByUtc.ToString("u") + ": " + hold.Reason;
                    _Logging.Info(_Header + "sweep: " + holdDetail + "; " + eligible.Count + " eligible objective(s) wait.");
                    await EmitSystemEventAsync("objective_scheduler.skipped_dispatch_hold",
                        "Autonomous objective scheduler dispatch skipped: " + holdDetail + ".", token).ConfigureAwait(false);
                    if (skipReasons.Count == 0)
                    {
                        LastSkipReason = "dispatch_hold";
                        LastResultSummary = "reconciled=" + reconciledCount + " dispatched=0 (dispatch_hold)";
                    }
                    else
                    {
                        RecordSkip(skipReasons, "dispatch_hold");
                        LastSkipReason = DescribeSkips(skipReasons);
                        LastResultSummary = "reconciled=" + reconciledCount + " dispatched=0 skipped=" + LastSkipReason;
                    }
                    PublishSkippedObjectives(skippedObjectives, skippedObjectiveCount);
                    return;
                }

                int dispatched = 0;
                int vesselConcurrencySkips = 0;
                // Every skip is counted by reason. A sweep that dispatches nothing must be
                // able to say why; reporting dispatched=0 with no reason reads as an idle
                // fleet, and hid two permanently undispatchable objectives for days.
                List<MergeEntry> mergeQueue = await _MergeQueue.ListAsync(token: token).ConfigureAwait(false);
                Stopwatch candidateTimer = Stopwatch.StartNew();
                Objective? lastExamined = null;
                PreflightBlockTally preflightBlocks = new PreflightBlockTally();
                bool stoppedEarly = false;

                foreach (Objective objective in eligible)
                {
                    if (dispatched >= capacity)
                    {
                        stoppedEarly = true;
                        break;
                    }
                    token.ThrowIfCancellationRequested();

                    // A held vessel refuses dispatch, so its rows are skipped by name before they spend the
                    // sweep's candidate and time bounds; rows for every other vessel still dispatch.
                    DispatchHoldSnapshot? vesselHold = objective.VesselIds
                        .Select(vesselId => _DispatchHold?.VesselSnapshot(vesselId))
                        .FirstOrDefault(held => held != null);
                    if (vesselHold != null)
                    {
                        preflightBlocks.Other(objective);
                        SkipObjective(skipReasons, objective, "vessel_hold", vesselHold.VesselId + ": " + vesselHold.Reason);
                        await EmitObjectiveEventAsync("objective_scheduler.skipped_vessel_hold",
                            "Autonomous scheduler skipped objective " + objective.Id + ": vessel " + vesselHold.VesselId
                                + " is held by " + (String.IsNullOrWhiteSpace(vesselHold.SetBy) ? "unknown" : vesselHold.SetBy)
                                + " since " + vesselHold.SetByUtc.ToString("u") + ": " + vesselHold.Reason + ".",
                            objective,
                            vesselHold.VesselId,
                            token).ConfigureAwait(false);
                        continue;
                    }

                    // A row whose recorded preflight does not admit dispatch can never dispatch, and the
                    // preview applies exactly this rule from the same record. Skip it before the preview:
                    // a preview costs seconds, and spending the sweep's candidate and time bounds on rows
                    // that cannot dispatch leaves the rows that can waiting behind them for hours.
                    if (_ObjectiveDispatchPreview != null
                        && !ObjectivePreflightEvaluator.IsComplete(objective.Preparation?.Preflight))
                    {
                        SkipObjective(skipReasons, objective, "dispatch_preflight", "objective_preflight_incomplete");
                        preflightBlocks.Blocked(objective, "objective_preflight_incomplete");
                        continue;
                    }

                    if (SweepCandidatesExamined >= _MaxCandidatesPerSweep
                        || candidateTimer.Elapsed >= _SweepTimeBudget)
                    {
                        LastSweepBoundReached = true;
                        RecordSkip(skipReasons, "sweep_bound");
                        stoppedEarly = true;
                        break;
                    }

                    SweepCandidatesExamined++;
                    lastExamined = objective;
                    LastResultSummary = "running candidates=" + SweepCandidatesExamined + "/"
                        + SweepCandidateCount + " dispatched=" + dispatched;

                    if (objective.VesselIds.Count == 1)
                    {
                        string candidateVesselId = objective.VesselIds[0];
                        // The per-vessel ceiling applies to the LANE: every vessel joined to this
                        // one by a build-participating sibling declaration. A wave that writes a
                        // consumer's call sites is a writer on the consumer too, and the ceiling
                        // could not see that when it counted the owning vessel alone.
                        IReadOnlySet<string> lane = lanes.MembersFor(candidateVesselId);
                        int activeOnVessel = CountActiveInLane(active, lane);
                        if (activeOnVessel >= MaxConcurrentVoyagesPerVessel)
                        {
                            vesselConcurrencySkips++;
                            preflightBlocks.Other(objective);
                            bool sharedLane = lane.Count > 1;
                            string laneName = String.Join("+", lane.OrderBy(v => v, StringComparer.Ordinal));
                            SkipObjective(skipReasons, objective, sharedLane ? "lane_busy:" + laneName : "vessel_concurrency",
                                activeOnVessel + " active of limit " + MaxConcurrentVoyagesPerVessel);
                            await EmitObjectiveEventAsync(
                                sharedLane ? "objective_scheduler.skipped_lane_busy" : "objective_scheduler.skipped_vessel_concurrency",
                                "Autonomous scheduler skipped objective " + objective.Id + ": "
                                    + (sharedLane ? "lane " + laneName : "vessel " + candidateVesselId)
                                    + " already has " + activeOnVessel
                                    + " active objective voyage(s); per-vessel limit is "
                                    + MaxConcurrentVoyagesPerVessel + ".",
                                objective,
                                candidateVesselId,
                                token).ConfigureAwait(false);
                            continue;
                        }
                    }

                    ObjectiveDispatchPreview? preview = null;
                    if (_ObjectiveDispatchPreview != null)
                    {
                        TimeSpan previewBudget = _SweepTimeBudget - candidateTimer.Elapsed;
                        if (previewBudget <= TimeSpan.Zero)
                        {
                            LastSweepBoundReached = true;
                            RecordSkip(skipReasons, "sweep_bound");
                            stoppedEarly = true;
                            break;
                        }

                        using CancellationTokenSource previewTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                        previewTimeout.CancelAfter(previewBudget);
                        try
                        {
                            preview = await _ObjectiveDispatchPreview
                                .PreviewAsync(BuildAuth(objective), objective, token: previewTimeout.Token)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested && previewTimeout.IsCancellationRequested)
                        {
                            LastSweepBoundReached = true;
                            RecordSkip(skipReasons, "sweep_bound");
                            stoppedEarly = true;
                            break;
                        }
                        if (IsDependencyBlocked(preview))
                        {
                            SkipObjective(skipReasons, objective, "dependency_blocked", ErrorCodes(preview));
                            await EmitDispatchPreviewSkipAsync(objective, preview, true, token).ConfigureAwait(false);
                            continue;
                        }
                    }

                    try
                    {
                        await DispatchObjectiveAsync(objective, mergeQueue, preview, token).ConfigureAwait(false);
                        preflightBlocks.Other(objective);
                        dispatched++;
                        SweepDispatchedCount = dispatched;
                        LastResultSummary = "running candidates=" + SweepCandidatesExamined + "/"
                            + SweepCandidateCount + " dispatched=" + dispatched;
                        if (fairShareEnabled
                            && campaignByObjectiveId.TryGetValue(objective.Id, out string? campaignKey))
                        {
                            lock (_FairShareLock)
                            {
                                if (FairShareWithinPriorityBands)
                                    _LastServedCampaignByPriority[objective.Priority] = campaignKey;
                            }
                        }
                        if (objective.VesselIds.Count == 1)
                        {
                            string dispatchedVesselId = objective.VesselIds[0];
                            active.Add("sweep:" + objective.Id, new[] { dispatchedVesselId });
                        }
                    }
                    catch (ObjectiveSkippedException skipped)
                    {
                        SkipObjective(skipReasons, objective, skipped.Reason, skipped.Detail);
                        if (String.Equals(skipped.Reason, "dispatch_preflight", StringComparison.Ordinal))
                            preflightBlocks.Blocked(objective, skipped.Detail);
                        else if (!String.Equals(skipped.Reason, "dependency_blocked", StringComparison.Ordinal))
                            preflightBlocks.Other(objective);
                    }
                    catch (FleetCapacityAdmissionException capacityRefusal)
                    {
                        preflightBlocks.Other(objective);
                        string reason = String.Equals(
                            capacityRefusal.Code,
                            "sibling_lane_capacity_reached",
                            StringComparison.Ordinal)
                            ? "lane_busy"
                            : "max_concurrent";
                        SkipObjective(skipReasons, objective, reason, capacityRefusal.Code);
                        await EmitObjectiveEventAsync(
                            "objective_scheduler.skipped_" + capacityRefusal.Code,
                            "Autonomous scheduler skipped objective " + objective.Id + ": "
                                + capacityRefusal.Message,
                            objective,
                            capacityRefusal.CandidateVesselId,
                            token).ConfigureAwait(false);
                    }
                    catch (StartFromRefMissingException missing)
                    {
                        preflightBlocks.Other(objective);
                        // A ref that does not resolve is the objective's fault, not the fleet's.
                        // Report it by name so an operator can correct the row; a generic
                        // dispatch_error would send them looking at the captains.
                        SkipObjective(skipReasons, objective, "start_from_ref_missing", objective.StartFromRef);
                        _Logging.Warn(_Header + "objective " + objective.Id + " skipped: " + missing.Message);
                        await EmitObjectiveEventAsync("objective_scheduler.start_from_ref_missing",
                            "Autonomous scheduler skipped objective " + objective.Id + ": " + missing.Message,
                            objective, null, token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        preflightBlocks.Other(objective);
                        SkipObjective(skipReasons, objective, "dispatch_error", ex.Message);
                        LastSweepError = "objective " + objective.Id + ": " + ex.Message;
                        _Logging.Warn(_Header + "dispatch failed for objective " + objective.Id + ": " + ex.Message);
                    }
                }

                // Only a sweep that saw every candidate can say a vessel has nothing dispatchable.
                if (!stoppedEarly) await AnnouncePreflightBlocksAsync(preflightBlocks, token).ConfigureAwait(false);

                if (LastSweepBoundReached && lastExamined != null && dispatched < capacity)
                {
                    _CandidateCursorObjectiveId = lastExamined.Id;
                }
                else
                {
                    _CandidateCursorObjectiveId = null;
                }

                // A null skip reason must mean "work was dispatched", never "nothing
                // happened and I cannot say why". An empty eligible set is itself a
                // reportable state: it separates an idle fleet from a blocked one.
                LastSkipReason = dispatched > 0
                    ? null
                    : (skipReasons.Count > 0 ? DescribeSkips(skipReasons) : "no_eligible_objectives");
                PublishSkippedObjectives(skippedObjectives, skippedObjectiveCount);

                LastResultSummary = "reconciled=" + reconciledCount + " dispatched=" + dispatched
                    + (skipReasons.Count > 0 ? " skipped=" + DescribeSkips(skipReasons) : String.Empty);
                _Logging.Info(_Header + "sweep complete: reconciled=" + reconciledCount
                    + " dispatched=" + dispatched + " capacity=" + capacity
                    + (skipReasons.Count > 0 ? " skipped=" + DescribeSkips(skipReasons) : String.Empty) + ".");
            }
            catch (Exception ex)
            {
                LastSweepError = ex.Message;
                LastSkipReason = "sweep_failed";
                LastResultSummary = "failed: " + ex.Message;
                throw;
            }
            finally
            {
                if (SweepInProgress)
                {
                    SweepInProgress = false;
                    LastSweepCompletedUtc = DateTime.UtcNow;
                    LastTickUtc = LastSweepCompletedUtc;
                }
                _SweepLock.Release();
            }
        }

        #endregion

        #region Private-Methods

        private static List<Objective> RotateAfterCursor(List<Objective> candidates, string? cursorObjectiveId)
        {
            if (candidates.Count < 2 || String.IsNullOrWhiteSpace(cursorObjectiveId))
                return candidates;

            int cursorIndex = candidates.FindIndex(objective =>
                String.Equals(objective.Id, cursorObjectiveId, StringComparison.Ordinal));
            if (cursorIndex < 0 || cursorIndex == candidates.Count - 1)
                return candidates;

            List<Objective> rotated = new List<Objective>(candidates.Count);
            rotated.AddRange(candidates.Skip(cursorIndex + 1));
            rotated.AddRange(candidates.Take(cursorIndex + 1));
            return rotated;
        }

        private async Task ProcessRefillRequestsAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(_RefillDebounceDelay, _RefillLifetime.Token).ConfigureAwait(false);
                    lock (_RefillLock)
                    {
                        if (_Disposed) return;
                        _RefillRequested = false;
                    }

                    Interlocked.Increment(ref _EventTriggeredSweepCount);
                    await SweepAsync(true, true, _RefillLifetime.Token).ConfigureAwait(false);

                    lock (_RefillLock)
                    {
                        if (!_RefillRequested)
                            return;
                    }
                }
            }
            catch (OperationCanceledException) when (_RefillLifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "event-triggered refill failed: " + ex.Message);
            }
            finally
            {
                lock (_RefillLock)
                {
                    _RefillTask = null;
                    if (_RefillRequested && !_Disposed)
                        _RefillTask = Task.Run(ProcessRefillRequestsAsync, CancellationToken.None);
                }
            }
        }

        private async Task<int> ReconcileCompletedObjectivesAsync(AuthContext systemAuth, List<Objective> snapshot, CancellationToken token)
        {
            int reconciled = 0;
            List<Objective> inProgress = snapshot
                .Where(o => o.Status == ObjectiveStatusEnum.InProgress && o.VoyageIds.Count > 0)
                .ToList();

            foreach (Objective objective in inProgress)
            {
                try
                {
                    bool allLanded = await AllLinkedVoyagesCompletedAsync(objective, token).ConfigureAwait(false);
                    if (!allLanded)
                    {
                        foreach (string voyageId in objective.VoyageIds.Distinct(StringComparer.Ordinal))
                        {
                            Voyage? linked = await _Database.Voyages.ReadAsync(voyageId, token).ConfigureAwait(false);
                            if (linked?.Status != VoyageStatusEnum.Complete) continue;
                            string? refusal = await RescueStageContract.DescribeRefusalAsync(_Database, voyageId, token).ConfigureAwait(false);
                            if (refusal == null) continue;
                            await EmitObjectiveEventAsync("objective_scheduler.completion_refused",
                                "Objective " + objective.Id + " remains open: " + refusal,
                                objective, null, token).ConfigureAwait(false);
                            break;
                        }
                        continue;
                    }

                    AuthContext objectiveAuth = BuildAuth(objective);
                    ObjectiveUpsertRequest req = new ObjectiveUpsertRequest
                    {
                        Title = objective.Title,
                        Status = ObjectiveStatusEnum.Completed
                    };
                    await _Objectives.UpdateAsync(objectiveAuth, objective.Id, req, token).ConfigureAwait(false);

                    await EmitObjectiveEventAsync("objective_scheduler.objective_completed",
                        "Autonomous scheduler reconciled objective " + objective.Id + " to Completed: all linked voyages landed.",
                        objective, null, token).ConfigureAwait(false);

                    reconciled++;
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "reconcile failed for objective " + objective.Id + ": " + ex.Message);
                }
            }

            return reconciled;
        }

        private async Task<bool> AllLinkedVoyagesCompletedAsync(Objective objective, CancellationToken token)
        {
            Dictionary<string, Voyage> voyagesById = new Dictionary<string, Voyage>(StringComparer.Ordinal);
            Dictionary<string, List<Mission>> missionsByVoyage = new Dictionary<string, List<Mission>>(StringComparer.Ordinal);
            foreach (string voyageId in objective.VoyageIds.Distinct(StringComparer.Ordinal))
            {
                Voyage? voyage = await _Database.Voyages.ReadAsync(voyageId, token).ConfigureAwait(false);
                if (voyage == null) return false;
                voyagesById[voyage.Id] = voyage;
                missionsByVoyage[voyage.Id] = await _Database.Missions.EnumerateByVoyageAsync(voyage.Id, token).ConfigureAwait(false);
            }

            Dictionary<string, Mission> missionsById = missionsByVoyage.Values
                .SelectMany(missions => missions)
                .Where(mission => !String.IsNullOrWhiteSpace(mission.Id))
                .ToDictionary(mission => mission.Id, mission => mission, StringComparer.Ordinal);
            Dictionary<string, Mission> dependencyMissionsById = new Dictionary<string, Mission>(missionsById, StringComparer.Ordinal);
            Queue<string> dependencyIds = new Queue<string>(missionsById.Values
                .Select(mission => mission.DependsOnMissionId)
                .Where(id => !String.IsNullOrWhiteSpace(id))
                .Select(id => id!));
            while (dependencyIds.Count > 0)
            {
                string dependencyId = dependencyIds.Dequeue();
                if (dependencyMissionsById.ContainsKey(dependencyId)) continue;
                Mission? dependency = await _Database.Missions.ReadAsync(dependencyId, token).ConfigureAwait(false);
                if (dependency == null) return false;
                dependencyMissionsById[dependency.Id] = dependency;
                if (!String.IsNullOrWhiteSpace(dependency.DependsOnMissionId))
                    dependencyIds.Enqueue(dependency.DependsOnMissionId);
            }

            // Rescue attempts are evidence for an original chain, not new objective obligations.
            // Every rescue root points through ParentMissionId to a mission in another linked
            // voyage. A failed historical rescue must not keep the objective open after a later
            // attempt resolves the original failure.
            HashSet<string> rescueVoyageIds = new HashSet<string>(StringComparer.Ordinal);
            foreach ((string voyageId, List<Mission> missions) in missionsByVoyage)
            {
                if (missions.Any(mission =>
                    RescueMissionMarker.IsAutoRescue(mission)
                    && !String.IsNullOrWhiteSpace(mission.ParentMissionId)
                    && missionsById.TryGetValue(mission.ParentMissionId, out Mission? parent)
                    && (parent.Status == MissionStatusEnum.Failed
                        || parent.Status == MissionStatusEnum.LandingFailed)
                    && !String.Equals(parent.VoyageId, voyageId, StringComparison.Ordinal)))
                {
                    rescueVoyageIds.Add(voyageId);
                }
            }

            HashSet<string> verifiedRescueVoyageIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (string rescueId in rescueVoyageIds)
            {
                if (voyagesById[rescueId].Status != VoyageStatusEnum.Complete) continue;
                if (await RescueStageContract.DescribeRefusalAsync(_Database, rescueId, token).ConfigureAwait(false) == null)
                    verifiedRescueVoyageIds.Add(rescueId);
            }

            List<Voyage> originalVoyages = voyagesById.Values
                .Where(voyage => !rescueVoyageIds.Contains(voyage.Id))
                .ToList();
            if (originalVoyages.Count == 0) return false;

            bool anyComplete = voyagesById.Values.Any(voyage => voyage.Status == VoyageStatusEnum.Complete
                && (!rescueVoyageIds.Contains(voyage.Id) || verifiedRescueVoyageIds.Contains(voyage.Id)));
            foreach (Voyage voyage in originalVoyages)
            {
                if (voyage.Status == VoyageStatusEnum.Complete)
                {
                    if (await RescueStageContract.DescribeRefusalAsync(_Database, voyage.Id, token).ConfigureAwait(false) != null) return false;
                    if (!IsSuccessfulVoyageMissionGraph(missionsByVoyage[voyage.Id], dependencyMissionsById)) return false;
                    continue;
                }

                // A voyage still running blocks completion.
                if (ObjectiveService.IsActiveVoyageStatus(voyage.Status)) return false;

                if (!AreFailedChainsRecovered(
                    missionsByVoyage[voyage.Id],
                    verifiedRescueVoyageIds,
                    voyagesById,
                    missionsByVoyage,
                    dependencyMissionsById)) return false;
            }

            // Require at least one voyage to have actually landed: an objective all of whose voyages
            // are Cancelled (nothing landed) is not complete.
            return anyComplete;
        }

        private static bool IsSuccessfulVoyageMissionGraph(
            List<Mission> missions,
            Dictionary<string, Mission> dependencyMissionsById)
        {
            if (missions.Count == 0 || !HasValidMissionDependencies(missions, dependencyMissionsById)) return false;
            HashSet<string> localIds = missions.Select(mission => mission.Id).ToHashSet(StringComparer.Ordinal);
            return missions.All(mission => mission.Status == MissionStatusEnum.Complete)
                && DependenciesOutsideVoyageAreComplete(missions, localIds, dependencyMissionsById);
        }

        private static bool HasValidMissionDependencies(
            List<Mission> missions,
            Dictionary<string, Mission> dependencyMissionsById)
        {
            if (missions.Any(mission => String.IsNullOrWhiteSpace(mission.Id))) return false;

            foreach (Mission mission in missions)
            {
                HashSet<string> visited = new HashSet<string>(StringComparer.Ordinal);
                Mission current = mission;
                while (!String.IsNullOrWhiteSpace(current.DependsOnMissionId))
                {
                    if (!visited.Add(current.Id)
                        || !dependencyMissionsById.TryGetValue(current.DependsOnMissionId, out Mission? dependency)) return false;
                    current = dependency;
                }
            }
            return true;
        }

        private static bool DependenciesOutsideVoyageAreComplete(
            List<Mission> missions,
            HashSet<string> localIds,
            Dictionary<string, Mission> dependencyMissionsById)
        {
            foreach (Mission mission in missions)
            {
                Mission current = mission;
                while (!String.IsNullOrWhiteSpace(current.DependsOnMissionId)
                    && dependencyMissionsById.TryGetValue(current.DependsOnMissionId, out Mission? dependency))
                {
                    if (!localIds.Contains(dependency.Id) && dependency.Status != MissionStatusEnum.Complete) return false;
                    current = dependency;
                }
            }
            return true;
        }

        /// <summary>
        /// Require a completed linked rescue for every actual failure anchor in one original
        /// voyage. Cancelled dependents are consequences of an upstream failure and do not create
        /// extra obligations. A cancelled-only voyage has no proven recovery and fails closed.
        /// </summary>
        private static bool AreFailedChainsRecovered(
            List<Mission> originalMissions,
            HashSet<string> rescueVoyageIds,
            Dictionary<string, Voyage> voyagesById,
            Dictionary<string, List<Mission>> missionsByVoyage,
            Dictionary<string, Mission> dependencyMissionsById)
        {
            if (originalMissions.Count == 0
                || !HasValidMissionDependencies(originalMissions, dependencyMissionsById)) return false;

            Dictionary<string, Mission> originalsById = originalMissions
                .Where(mission => !String.IsNullOrWhiteSpace(mission.Id))
                .ToDictionary(mission => mission.Id, mission => mission, StringComparer.Ordinal);
            foreach (Mission cancelled in originalMissions.Where(mission => mission.Status == MissionStatusEnum.Cancelled))
            {
                HashSet<string> visited = new HashSet<string>(StringComparer.Ordinal);
                Mission current = cancelled;
                bool causedByFailure = false;
                while (!String.IsNullOrWhiteSpace(current.DependsOnMissionId)
                    && visited.Add(current.Id)
                    && originalsById.TryGetValue(current.DependsOnMissionId, out Mission? dependency))
                {
                    if (dependency.Status == MissionStatusEnum.Failed
                        || dependency.Status == MissionStatusEnum.LandingFailed)
                    {
                        causedByFailure = true;
                        break;
                    }
                    current = dependency;
                }
                if (!causedByFailure) return false;
            }

            HashSet<string> failureAnchors = originalMissions
                .Where(mission => mission.Status == MissionStatusEnum.Failed
                    || mission.Status == MissionStatusEnum.LandingFailed)
                .Where(mission => !HasFailureAncestor(mission, originalsById))
                .Select(mission => mission.Id)
                .Where(id => !String.IsNullOrWhiteSpace(id))
                .ToHashSet(StringComparer.Ordinal);
            if (failureAnchors.Count == 0) return false;

            HashSet<string> failureAncestorIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (string failureAnchor in failureAnchors)
            {
                Mission current = originalsById[failureAnchor];
                while (!String.IsNullOrWhiteSpace(current.DependsOnMissionId)
                    && originalsById.TryGetValue(current.DependsOnMissionId, out Mission? dependency))
                {
                    failureAncestorIds.Add(dependency.Id);
                    current = dependency;
                }
            }
            if (originalMissions.Any(mission => mission.Status != MissionStatusEnum.Complete
                && mission.Status != MissionStatusEnum.Failed
                && mission.Status != MissionStatusEnum.LandingFailed
                && mission.Status != MissionStatusEnum.Cancelled
                && (mission.Status != MissionStatusEnum.WorkProduced || !failureAncestorIds.Contains(mission.Id)))) return false;

            List<Mission> successfulRescueRoots = rescueVoyageIds
                .Where(voyageId => voyagesById[voyageId].Status == VoyageStatusEnum.Complete
                    && IsSuccessfulVoyageMissionGraph(missionsByVoyage[voyageId], dependencyMissionsById))
                .SelectMany(voyageId => missionsByVoyage[voyageId])
                .Where(mission => RescueMissionMarker.IsAutoRescue(mission)
                    && mission.Status == MissionStatusEnum.Complete
                    && !String.IsNullOrWhiteSpace(mission.ParentMissionId))
                .ToList();

            Dictionary<string, Mission> allMissionsById = missionsByVoyage.Values
                .SelectMany(missions => missions)
                .Where(mission => !String.IsNullOrWhiteSpace(mission.Id))
                .GroupBy(mission => mission.Id, StringComparer.Ordinal)
                .Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
            HashSet<string> recoveredAnchors = new HashSet<string>(StringComparer.Ordinal);
            foreach (Mission rescueRoot in successfulRescueRoots)
            {
                string? parentId = rescueRoot.ParentMissionId;
                HashSet<string> visited = new HashSet<string>(StringComparer.Ordinal);
                while (!String.IsNullOrWhiteSpace(parentId) && visited.Add(parentId))
                {
                    if (failureAnchors.Contains(parentId))
                    {
                        recoveredAnchors.Add(parentId);
                        break;
                    }
                    // A rescue of a later failed stage starts from that stage's commit, which carries
                    // the work of the stages above it, and its chain re-runs them. The failure anchors
                    // at or above that stage are recovered with it -- stages a terminal voyage marked
                    // Failed after the rescue was dispatched included.
                    if (originalsById.TryGetValue(parentId, out Mission? rescuedOriginal)
                        && (rescuedOriginal.Status == MissionStatusEnum.Failed || rescuedOriginal.Status == MissionStatusEnum.LandingFailed))
                    {
                        HashSet<string> walked = new HashSet<string>(StringComparer.Ordinal);
                        Mission? stage = rescuedOriginal;
                        while (stage != null && walked.Add(stage.Id))
                        {
                            if (failureAnchors.Contains(stage.Id)) recoveredAnchors.Add(stage.Id);
                            stage = !String.IsNullOrWhiteSpace(stage.DependsOnMissionId)
                                && originalsById.TryGetValue(stage.DependsOnMissionId, out Mission? above) ? above : null;
                        }
                        break;
                    }
                    if (!allMissionsById.TryGetValue(parentId, out Mission? parent)
                        || !RescueMissionMarker.IsAutoRescue(parent)) break;
                    parentId = parent.ParentMissionId;
                }
            }

            return failureAnchors.IsSubsetOf(recoveredAnchors);
        }

        private static bool HasFailureAncestor(Mission mission, Dictionary<string, Mission> missionsById)
        {
            Mission current = mission;
            while (!String.IsNullOrWhiteSpace(current.DependsOnMissionId)
                && missionsById.TryGetValue(current.DependsOnMissionId, out Mission? dependency))
            {
                if (dependency.Status == MissionStatusEnum.Failed
                    || dependency.Status == MissionStatusEnum.LandingFailed) return true;
                current = dependency;
            }
            return false;
        }

        /// <summary>
        /// Two vessels are one lane when either declares the other as a sibling its build or tests
        /// can touch (<see cref="SiblingRepo.BuildParticipant"/>); lanes are the transitive closure
        /// of that relation. A read-only sibling (a decompiled or artifact tree) joins no lane, so a
        /// research objective on a glossary vessel never waits for a voyage on the port it reads.
        /// </summary>
        private async Task<VesselLaneMap> BuildLanesAsync(CancellationToken token)
        {
            List<Vessel> vessels;
            try
            {
                vessels = await _Database.Vessels.EnumerateAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not read vessels for lane derivation; counting each vessel alone: " + ex.Message);
                return VesselLaneMap.Build(Array.Empty<Vessel>());
            }
            return VesselLaneMap.Build(vessels,
                message => _Logging.Warn(_Header + message));
        }

        /// <summary>
        /// Record each lane's declared eligibility, occupancy, and capacity for this sweep. The block
        /// reason is the fleet-wide condition that stops dispatch before any lane is considered.
        /// </summary>
        private async Task ObserveLaneStateAsync(VesselLaneMap lanes, List<Objective> eligible, ActiveVoyageSummary active, int fleetCapacity, CancellationToken token)
        {
            LaneBlockReasonEnum block = fleetCapacity <= 0
                ? LaneBlockReasonEnum.FleetCapacity
                : _DispatchHold?.Snapshot() != null ? LaneBlockReasonEnum.DispatchHold : LaneBlockReasonEnum.None;
            List<LaneStateTransition> samples = LaneStateRecorder.BuildSamples(
                lanes,
                eligible,
                members => CountActiveInLane(active, members),
                MaxConcurrentVoyagesPerVessel,
                block,
                active.VoyageIdsByVessel.Keys);
            await _LaneStates.ObserveAsync(samples, LaneStateRecorder.TrustWindowSeconds(TimeSpan.FromMinutes(IntervalMinutes)), token).ConfigureAwait(false);
        }

        private static int CountActiveInLane(ActiveVoyageSummary active, IReadOnlySet<string> lane)
        {
            HashSet<string> voyageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string vesselId in lane)
            {
                if (active.VoyageIdsByVessel.TryGetValue(vesselId, out HashSet<string>? activeOnVessel))
                    voyageIds.UnionWith(activeOnVessel);
            }
            return voyageIds.Count;
        }

        private static string ErrorCodes(ObjectiveDispatchPreview preview)
        {
            return String.Join(", ", preview.Issues
                .Where(issue => issue.Severity == ReadinessSeverityEnum.Error)
                .Select(issue => issue.Code)
                .Distinct(StringComparer.Ordinal));
        }

        /// <summary>
        /// Record one event per vessel whose every candidate this sweep skipped on dispatch preflight, naming
        /// the objectives and their blocking issue codes. A vessel whose blocked set matches its last event records
        /// nothing; a vessel that is no longer fully blocked is forgotten, so a later block is announced again.
        /// </summary>
        private async Task AnnouncePreflightBlocksAsync(PreflightBlockTally tally, CancellationToken token)
        {
            List<string> notes = new List<string>();
            lock (_PreflightBlockLock)
            {
                foreach (string vesselId in _PostedPreflightBlocks.Keys.ToList())
                {
                    if (!tally.IsFullyBlocked(vesselId)) _PostedPreflightBlocks.Remove(vesselId);
                }

                foreach (string vesselId in tally.FullyBlockedVessels())
                {
                    List<KeyValuePair<string, string>> blocked = tally.BlockedOn(vesselId);
                    string key = String.Join(",", blocked.Select(pair => pair.Key + "=" + pair.Value));
                    if (_PostedPreflightBlocks.TryGetValue(vesselId, out string? posted)
                        && String.Equals(posted, key, StringComparison.Ordinal)) continue;
                    _PostedPreflightBlocks[vesselId] = key;

                    string named = String.Join("; ", blocked.Take(MaxBlockedObjectivesNamed)
                        .Select(pair => pair.Key + (String.IsNullOrWhiteSpace(pair.Value) ? String.Empty : " (" + pair.Value + ")")));
                    string more = blocked.Count > MaxBlockedObjectivesNamed
                        ? " and " + (blocked.Count - MaxBlockedObjectivesNamed) + " more"
                        : String.Empty;
                    notes.Add("Objective scheduler: every auto-dispatch candidate on vessel " + vesselId + " is blocked by dispatch preflight, "
                        + "so nothing on it dispatches (" + blocked.Count + " objective(s)): " + named + more
                        + ". Preview one to read its issues.");
                }
            }

            for (int i = 0; i < notes.Count; i++)
            {
                _Logging.Warn(_Header + notes[i]);
                await EmitSystemEventAsync("objective_scheduler.vessel_preflight_blocked", notes[i], token).ConfigureAwait(false);
            }
        }

        private static bool IsDependencyBlocked(ObjectiveDispatchPreview preview)
        {
            return preview.Issues.Any(issue =>
                        String.Equals(issue.Code, "objective_dependencies_incomplete", StringComparison.Ordinal)
                        || String.Equals(issue.Code, "objective_dependency_missing", StringComparison.Ordinal)
                        || String.Equals(issue.Code, "objective_dependency_unreadable", StringComparison.Ordinal)
                        || String.Equals(issue.Code, "objective_dependency_cycle", StringComparison.Ordinal));
        }

        private async Task EmitDispatchPreviewSkipAsync(
            Objective objective,
            ObjectiveDispatchPreview preview,
            bool dependencyBlocked,
            CancellationToken token)
        {
            ObjectiveDispatchPreviewIssue? repeat = preview.Issues.FirstOrDefault(item => item.Code == ObjectiveReviewRepeatGuard.IssueCode);
            if (repeat != null)
                await ReviewRepeatStopNotice.RecordAsync(_Database, objective, repeat, token).ConfigureAwait(false);
            string issueCodes = ErrorCodes(preview);
            string chains = preview.BlockingChains.Count > 0
                ? " Blocking chains: " + String.Join("; ", preview.BlockingChains.Select(chain => String.Join(" -> ", chain))) + "."
                : String.Empty;
            await EmitObjectiveEventAsync(
                dependencyBlocked ? "objective_scheduler.skipped_dependency" : "objective_scheduler.skipped_dispatch_preflight",
                "Autonomous scheduler skipped objective " + objective.Id + ": " + issueCodes + "." + chains,
                objective,
                preview.VesselId,
                token).ConfigureAwait(false);
        }

        /// <summary>
        /// Recount active voyages on a sweep that dispatches nothing (disabled or paused), so the reported
        /// count describes this tick and not the last sweep that reached the capacity check.
        /// </summary>
        private async Task RefreshActiveDispatchedCountAsync(CancellationToken token)
        {
            ActiveDispatchedCount = (await CountActiveDispatchedAsync(token).ConfigureAwait(false)).Total;
        }

        /// <summary>
        /// The one active-voyage rule for the fleet and per-vessel capacity checks and the reported count:
        /// every Open or InProgress voyage, once each, that holds at least one mission on a vessel.
        /// Complete, Failed and Cancelled voyages never count.
        /// </summary>
        private async Task<ActiveVoyageSummary> CountActiveDispatchedAsync(CancellationToken token)
        {
            ActiveVoyageSummary summary = new ActiveVoyageSummary();
            List<Voyage> voyages = (await _Database.Voyages
                .EnumerateByStatusAsync(VoyageStatusEnum.Building, token).ConfigureAwait(false))
                .Concat(await _Database.Voyages
                    .EnumerateByStatusAsync(VoyageStatusEnum.Open, token).ConfigureAwait(false))
                .Concat(await _Database.Voyages
                    .EnumerateByStatusAsync(VoyageStatusEnum.InProgress, token).ConfigureAwait(false))
                .GroupBy(voyage => voyage.Id, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();

            foreach (Voyage voyage in voyages)
            {
                List<MissionSummary> missions = await _Database.Missions
                    .EnumerateMissionSummariesByVoyageAsync(voyage.Id, token).ConfigureAwait(false);
                HashSet<string> vesselIds = missions
                    .Where(mission => !String.IsNullOrWhiteSpace(mission.VesselId))
                    .Select(mission => mission.VesselId!)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (vesselIds.Count == 0) continue;

                summary.Total++;
                summary.Add(voyage.Id, vesselIds);
            }

            return summary;
        }

        private async Task DispatchObjectiveAsync(
            Objective objective,
            List<MergeEntry> mergeQueue,
            ObjectiveDispatchPreview? cachedPreview,
            CancellationToken token)
        {
            if (objective.Status == ObjectiveStatusEnum.Completed || objective.Status == ObjectiveStatusEnum.Cancelled)
            {
                _Logging.Debug(_Header + "objective " + objective.Id + " skipped: terminal status " + objective.Status + ".");
                await EmitObjectiveEventAsync("objective_scheduler.skipped_terminal_status",
                    "Autonomous scheduler skipped objective " + objective.Id + ": status is " + objective.Status + ".",
                    objective, null, token).ConfigureAwait(false);
                throw new ObjectiveSkippedException("terminal_status");
            }

            if (objective.VoyageIds.Count > 0)
            {
                ObjectiveActiveWork? activeWork = await FindActiveWorkAsync(objective, token).ConfigureAwait(false);
                if (activeWork?.Kind == ObjectiveActiveWorkKindEnum.ActiveVoyage)
                {
                    _Logging.Debug(_Header + "objective " + objective.Id + " skipped: active linked voyage exists.");
                    await EmitObjectiveEventAsync("objective_scheduler.skipped_active_voyage",
                        "Autonomous scheduler skipped objective " + objective.Id + ": an active linked voyage already exists.",
                        objective, null, token).ConfigureAwait(false);
                    throw new ObjectiveSkippedException("active_voyage");
                }

                // Autonomous recovery owns a failed Judge while its Challenger rules, and dispatches the
                // rescue when the ruling arrives. A requeued row dispatched now would run the same work
                // beside that rescue, so it waits until the recovery has dispatched or settled.
                if (activeWork?.Kind == ObjectiveActiveWorkKindEnum.JudgeChallengePending)
                {
                    _Logging.Info(_Header + "objective " + objective.Id + " skipped: Challenger " + activeWork.EntityId
                        + " is still ruling on failed Judge " + activeWork.FailedMissionId + ".");
                    await EmitObjectiveEventAsync("objective_scheduler.skipped_recovery_pending",
                        "Autonomous scheduler skipped objective " + objective.Id + ": Challenger " + activeWork.EntityId
                        + " is still ruling on failed Judge " + activeWork.FailedMissionId
                        + ", and autonomous recovery dispatches the rescue when it rules.",
                        objective, null, token).ConfigureAwait(false);
                    throw new ObjectiveSkippedException("recovery_pending");
                }

                // Every linked voyage has ended. Linking a voyage promotes the objective to
                // InProgress, so a Scoped or Planned row that still carries ended voyages is one an
                // operator requeued after they failed, were cancelled, or landed. Holding it here
                // would keep it undispatchable for ever: reconcile only completes InProgress rows,
                // so nothing else would ever release it.
                _Logging.Info(_Header + "objective " + objective.Id + " is a requeue: " + objective.VoyageIds.Count
                    + " linked voyage(s) have all ended; dispatching a new voyage.");
                await EmitObjectiveEventAsync("objective_scheduler.requeue_after_ended_voyages",
                    "Autonomous scheduler is dispatching requeued objective " + objective.Id + ": its "
                    + objective.VoyageIds.Count + " linked voyage(s) have all ended.",
                    objective, null, token).ConfigureAwait(false);
            }

            ObjectiveDispatchPreview? admittedPreview = null;
            if (_ObjectiveDispatchPreview != null)
            {
                ObjectiveDispatchPreview preview = cachedPreview ?? await _ObjectiveDispatchPreview
                    .PreviewAsync(BuildAuth(objective), objective, token: token)
                    .ConfigureAwait(false);
                if (!preview.IsReady)
                {
                    bool dependencyBlocked = IsDependencyBlocked(preview);
                    string reason = dependencyBlocked ? "dependency_blocked" : "dispatch_preflight";
                    await EmitDispatchPreviewSkipAsync(objective, preview, dependencyBlocked, token).ConfigureAwait(false);
                    throw new ObjectiveSkippedException(reason, ErrorCodes(preview));
                }
                admittedPreview = preview;
            }

            if (objective.VesselIds.Count != 1)
            {
                string vesselDetail = "auto-dispatch needs exactly one vessel, it has "
                    + objective.VesselIds.Count
                    + ". Set VesselIds to the vessel whose repository receives the commit.";
                _Logging.Warn(_Header + "objective " + objective.Id + " skipped: " + vesselDetail);
                await EmitObjectiveEventAsync("objective_scheduler.skipped_vessel_count",
                    "Autonomous scheduler skipped objective " + objective.Id + ": " + vesselDetail,
                    objective, null, token).ConfigureAwait(false);
                throw new ObjectiveSkippedException("vessel_count");
            }

            string vesselId = objective.VesselIds[0];

            bool hasBackPressure = mergeQueue.Any(e =>
                String.Equals(e.VesselId, vesselId, StringComparison.OrdinalIgnoreCase)
                && !IsMergeTerminal(e.Status));

            if (hasBackPressure)
            {
                _Logging.Debug(_Header + "objective " + objective.Id + " skipped: merge queue back-pressure for vessel " + vesselId + ".");
                await EmitObjectiveEventAsync("objective_scheduler.skipped_backpressure",
                    "Autonomous scheduler skipped objective " + objective.Id + ": merge queue back-pressure for vessel " + vesselId + ".",
                    objective, vesselId, token).ConfigureAwait(false);
                throw new ObjectiveSkippedException("backpressure");
            }

            if (_Settings.CodeIndex.Enabled && _CodeIndex != null)
            {
                try
                {
                    CodeIndexStatus indexStatus = await _CodeIndex.GetStatusAsync(vesselId, token).ConfigureAwait(false);
                    if (indexStatus.UpdateInProgress)
                    {
                        _Logging.Debug(_Header + "objective " + objective.Id + " skipped: code index update in progress for vessel " + vesselId + ".");
                        await EmitObjectiveEventAsync("objective_scheduler.skipped_index_update",
                            "Autonomous scheduler skipped objective " + objective.Id + ": code index update in progress for vessel " + vesselId + ".",
                            objective, vesselId, token).ConfigureAwait(false);
                        throw new ObjectiveSkippedException("index_update");
                    }
                }
                catch (ObjectiveSkippedException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "could not read code index status for vessel " + vesselId + ", proceeding without index gate: " + ex.Message);
                }
            }

            string? effectiveStartFromRef = PreparationAnchorChangeReader.ResolveEffectiveStartFromRef(
                objective.StartFromRef,
                admittedPreview?.PreparationAnchorMoves);
            string missionDescription = ObjectiveBriefRenderer.Render(objective, admittedPreview?.PreparationAnchorMoves);
            MissionDescription md = new MissionDescription(objective.Title, missionDescription)
            {
                CodeContextMode = _Settings.CodeIndex.Enabled ? "auto" : "off",
                StartFromRef = effectiveStartFromRef,
                Mode = DeriveMissionMode(objective.Kind)
            };

            List<MissionDescription> missionDescriptions = new List<MissionDescription> { md };

            // Stage skips on the autonomous path come only from a stored objective list with
            // server-issued operator confirmation. The scheduler never infers a skip; a legacy or
            // unconfirmed list is a named skip of the objective, not a silent full-pipeline dispatch.
            StageSkipRequest? stageSkip = objective.Preparation?.StageSkip;
            if (StageSkipRequest.HasStages(stageSkip) && !StageSkipRequest.HasTrustedConfirmation(stageSkip))
            {
                await EmitObjectiveEventAsync("objective_scheduler.skipped_stage_skip_unconfirmed",
                    "Autonomous scheduler skipped objective " + objective.Id + ": preparation.stageSkip names "
                        + String.Join(", ", stageSkip.Stages) + " but has no server-issued operator confirmation. Confirm the skip or clear it.",
                    objective, vesselId, token).ConfigureAwait(false);
                throw new ObjectiveSkippedException("stage_skip_unconfirmed");
            }
            // The stored skip is the objective's default: an entry that names no stage of the pipeline this
            // dispatch resolves is dropped and recorded on the voyage, never a refusal of the objective.
            stageSkip = PipelineStageSkip.AsObjectiveDefault(stageSkip);

            // The scheduler stages each mission's context pack through the same seam as operator dispatch.
            // A pack that cannot be built never holds the objective back: the mission records why instead.
            DispatchContextPackStager packStager = new DispatchContextPackStager(_Database, _CodeIndex, _Settings, _Logging);
            await packStager.PrepareAsync(new DispatchContextPackRequest
            {
                VesselId = vesselId,
                Missions = missionDescriptions,
                Source = "scheduler",
                RefuseOnFailure = false,
                TenantId = objective.TenantId,
                UserId = objective.UserId
            }, token).ConfigureAwait(false);

            AuthContext objectiveAuth = BuildAuth(objective);
            ObjectiveDispatchAdmission admission;
            try
            {
                admission = await _Objectives.AcquireDispatchAdmissionAsync(
                    objectiveAuth,
                    new[] { objective.Id },
                    new ObjectiveDispatchAttemptDescriptor { Title = objective.Title, VesselId = vesselId },
                    token).ConfigureAwait(false);
            }
            catch (ObjectiveDispatchBusyException busy)
            {
                await EmitObjectiveEventAsync("objective_scheduler.skipped_admission_busy",
                    "Autonomous scheduler skipped objective " + objective.Id + ": another request holds its dispatch admission; retry after "
                        + Math.Ceiling(busy.RetryAfter.TotalSeconds) + " second(s).",
                    objective, vesselId, token).ConfigureAwait(false);
                throw new ObjectiveSkippedException("admission_busy");
            }
            catch (ObjectiveAlreadyDispatchedException alreadyDispatched)
            {
                await EmitObjectiveEventAsync("objective_scheduler.skipped_already_dispatched",
                    "Autonomous scheduler skipped objective " + objective.Id + ": already dispatched as voyage "
                        + alreadyDispatched.WinningVoyageId + ".",
                    objective, vesselId, token).ConfigureAwait(false);
                throw new ObjectiveSkippedException("already_dispatched");
            }

            Voyage voyage;
            await using (admission.ConfigureAwait(false))
            {
                Objective admittedObjective = admission.Objective;
                if (!admittedObjective.AutoDispatchEnabled
                    || (admittedObjective.Status != ObjectiveStatusEnum.Scoped
                        && admittedObjective.Status != ObjectiveStatusEnum.Planned))
                {
                    await EmitObjectiveEventAsync("objective_scheduler.skipped_stale_snapshot",
                        "Autonomous scheduler skipped objective " + objective.Id
                            + ": its dispatch state changed while admission waited.",
                        admittedObjective, vesselId, token).ConfigureAwait(false);
                    throw new ObjectiveSkippedException("stale_snapshot");
                }

                try
                {
                    voyage = await _Admiral.DispatchVoyageAsync(
                        objective.Title,
                        missionDescription,
                        vesselId,
                        missionDescriptions,
                        objective.SuggestedPipelineId,
                        objective.SuggestedPlaybooks.Count > 0 ? objective.SuggestedPlaybooks : null,
                        stageSkip,
                        token).ConfigureAwait(false);
                }
                catch (StageSkipRefusedException refused)
                {
                    await EmitObjectiveEventAsync("objective_scheduler.skipped_stage_skip_refused",
                        "Autonomous scheduler skipped objective " + objective.Id + ": " + refused.Code + ": " + refused.Message,
                        admittedObjective, vesselId, token).ConfigureAwait(false);
                    throw new ObjectiveSkippedException(refused.Code);
                }

                try
                {
                    await VoyageDispatchOrigin.RecordAsync(_Database, voyage, token,
                        ObjectiveReviewRepeatGuard.InputHash(objective, admittedPreview?.ResolvedStartCommit),
                        admittedPreview?.ResolvedStartCommit).ConfigureAwait(false);
                    await admission.RecordVoyageCreatedAsync(voyage, token).ConfigureAwait(false);
                    admission.ThrowIfOwnershipLost();
                    await _Objectives.LinkVoyageAsync(objectiveAuth, objective.Id, voyage.Id, token, false, admission).ConfigureAwait(false);
                    admission.MarkLinked();
                }
                catch
                {
                    await VoyageCancellation.CancelVoyageAsync(
                        _Database,
                        voyage,
                        "Voyage cancelled: objective " + objective.Id + " could not be linked.",
                        CancellationToken.None,
                        _Admiral.RecallCaptainAsync).ConfigureAwait(false);
                    throw;
                }
            }

            // Arm this voyage's Checks through the same seam the operator dispatch paths use. The
            // scheduler dispatches through the admiral directly rather than through
            // VoyageDispatchService, so without this call an autonomously dispatched voyage reaches
            // its Judge with no Check attached, and a Judge PASS is rejected for want of a green
            // independent Check that nothing was ever going to produce.
            Vessel? armingVessel = await _Database.Vessels.ReadAsync(vesselId, token).ConfigureAwait(false);
            if (armingVessel == null)
            {
                _Logging.Warn(_Header + "could not arm Checks for voyage " + voyage.Id + ": vessel " + vesselId + " not found.");
            }
            else
            {
                VoyageCheckArmingService arming = new VoyageCheckArmingService(_Database, _Settings, _Logging);
                await arming.ArmAsync(voyage, armingVessel, "scheduler", token).ConfigureAwait(false);
            }

            await EmitObjectiveEventAsync("objective_scheduler.objective_dispatched",
                "Autonomous scheduler dispatched objective " + objective.Id + " as voyage " + voyage.Id + " on vessel " + vesselId + ".",
                objective, vesselId, token).ConfigureAwait(false);

            _Logging.Info(_Header + "dispatched objective " + objective.Id + " as voyage " + voyage.Id + " on vessel " + vesselId + ".");
        }

        /// <summary>
        /// Derive the mission mode for an autonomously dispatched objective from its Kind. Delegates
        /// to the shared <see cref="MissionModes.FromObjectiveKind"/> so the autonomous scheduler and
        /// the operator dispatch path apply one rule: a Research objective runs read-only (no commit
        /// required, the Judge accepts an unchanged branch), and every other Kind keeps the
        /// Implementation default.
        /// </summary>
        /// <param name="kind">The objective kind.</param>
        /// <returns>"Research" for a Research objective, otherwise null (Implementation default).</returns>
        public static string? DeriveMissionMode(ObjectiveKindEnum kind)
        {
            return MissionModes.FromObjectiveKind(kind);
        }

        private static bool IsMergeTerminal(MergeStatusEnum status)
        {
            return status == MergeStatusEnum.Landed
                || status == MergeStatusEnum.Failed
                || status == MergeStatusEnum.Cancelled;
        }

        private Task<ObjectiveActiveWork?> FindActiveWorkAsync(Objective objective, CancellationToken token)
        {
            // One definition of work that already owns an objective, shared with the link admission
            // guard and with autonomous recovery's rescue path: delegate to the objective service.
            return _Objectives.FindActiveWorkAsync(objective, new ObjectiveActiveWorkQuery
            {
                JudgeChallengeTimeout = TimeSpan.FromMinutes(_Settings.AutonomousRecovery.JudgeChallenge.TimeoutMinutes)
            }, token);
        }

        private async Task EmitSystemEventAsync(string eventType, string message, CancellationToken token)
        {
            try
            {
                ArmadaEvent evt = new ArmadaEvent(eventType, message)
                {
                    EntityType = "scheduler",
                    EntityId = "autonomous_objective_scheduler"
                };
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "failed to emit event " + eventType + ": " + ex.Message);
            }
        }

        private async Task EmitObjectiveEventAsync(string eventType, string message, Objective objective, string? vesselId, CancellationToken token)
        {
            try
            {
                ArmadaEvent evt = new ArmadaEvent(eventType, message)
                {
                    TenantId = objective.TenantId,
                    UserId = objective.UserId,
                    EntityType = "objective",
                    EntityId = objective.Id,
                    VesselId = vesselId
                };
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "failed to emit event " + eventType + " for objective " + objective.Id + ": " + ex.Message);
            }
        }

        private async Task<List<Objective>> ReadAllObjectivesAsync(AuthContext auth, CancellationToken token)
        {
            List<Objective> all = new List<Objective>();
            int pageNumber = 1;
            const int pageSize = 500;
            while (true)
            {
                EnumerationResult<Objective> page = await _Objectives.EnumerateAsync(auth, new ObjectiveQuery
                {
                    PageNumber = pageNumber,
                    PageSize = pageSize
                }, token).ConfigureAwait(false);
                all.AddRange(page.Objects);
                if (page.Objects.Count < pageSize) break;
                pageNumber++;
            }

            return all;
        }

        private static AuthContext BuildSystemAuth()
        {
            return AuthContext.Authenticated(
                Constants.DefaultTenantId,
                Constants.DefaultUserId,
                true,
                true,
                "AutonomousObjectiveScheduler",
                principalDisplay: "Armada Autonomous Objective Scheduler");
        }

        private static AuthContext BuildAuth(Objective objective)
        {
            return AuthContext.Authenticated(
                objective.TenantId ?? Constants.DefaultTenantId,
                objective.UserId ?? Constants.DefaultUserId,
                false,
                true,
                "AutonomousObjectiveScheduler",
                principalDisplay: "Armada Autonomous Objective Scheduler");
        }

        private void PublishSkippedObjectives(List<ObjectiveSchedulerSkippedObjective> skipped, int total)
        {
            LastSweepSkippedObjectives = skipped.ToArray();
            LastSweepSkippedObjectiveCount = total;
        }

        // A preview refusal carries every blocking code joined by ", "; the first one names the skip.
        private static string? FirstDetail(string? detail)
        {
            if (String.IsNullOrWhiteSpace(detail)) return null;
            string first = detail.Split(',')[0].Trim();
            if (first.Length == 0) return null;
            return first.Length > 200 ? first.Substring(0, 200) : first;
        }

        private static void RecordSkip(Dictionary<string, int> skipReasons, string reason)
        {
            string key = String.IsNullOrWhiteSpace(reason) ? "unknown" : reason;
            skipReasons.TryGetValue(key, out int count);
            skipReasons[key] = count + 1;
        }

        /// <summary>
        /// Render skip counts as a stable, readable summary, for example
        /// "multi_vessel=2,backpressure=1". Ordered by count then name so the same sweep
        /// always produces the same string.
        /// </summary>
        private static string DescribeSkips(Dictionary<string, int> skipReasons)
        {
            List<KeyValuePair<string, int>> ordered = skipReasons.ToList();
            ordered.Sort((left, right) =>
            {
                int byCount = right.Value.CompareTo(left.Value);
                return byCount != 0 ? byCount : String.Compare(left.Key, right.Key, StringComparison.Ordinal);
            });

            List<string> parts = new List<string>(ordered.Count);
            foreach (KeyValuePair<string, int> entry in ordered)
                parts.Add(entry.Key + "=" + entry.Value.ToString(CultureInfo.InvariantCulture));
            return String.Join(",", parts);
        }

        /// <summary>
        /// Thrown when one objective cannot be dispatched on this sweep. The reason
        /// travels WITH the exception: it was previously discarded at the catch, so a
        /// sweep that skipped every eligible objective reported dispatched=0 with a null
        /// skip reason and no event, and the cause was invisible to the operator.
        /// </summary>
        private sealed class ObjectiveSkippedException : Exception
        {
            /// <summary>Short machine-readable skip reason, for example "multi_vessel".</summary>
            public string Reason { get; }

            /// <summary>
            /// Instantiate.
            /// </summary>
            /// <param name="reason">Short machine-readable skip reason.</param>
            public ObjectiveSkippedException(string reason, string? detail = null) : base("objective skipped: " + reason)
            {
                Reason = String.IsNullOrWhiteSpace(reason) ? "unknown" : reason;
                Detail = detail;
            }

            /// <summary>The blocking issue codes, when the skip came from a dispatch preview.</summary>
            public string? Detail { get; }
        }

        /// <summary>
        /// Per-vessel outcomes of one sweep: the candidates skipped on dispatch preflight, and whether any candidate
        /// on the vessel had another outcome (dispatched, or skipped for capacity or an error). A dependency-blocked
        /// candidate is neither: it waits on other work, not on its brief.
        /// </summary>
        private sealed class PreflightBlockTally
        {
            private readonly Dictionary<string, List<KeyValuePair<string, string>>> _Blocked =
                new Dictionary<string, List<KeyValuePair<string, string>>>(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<string> _Other = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public void Blocked(Objective objective, string? codes)
            {
                string? vesselId = SingleVessel(objective);
                if (vesselId == null) return;
                if (!_Blocked.TryGetValue(vesselId, out List<KeyValuePair<string, string>>? list))
                {
                    list = new List<KeyValuePair<string, string>>();
                    _Blocked[vesselId] = list;
                }
                list.Add(new KeyValuePair<string, string>(objective.Id, codes ?? String.Empty));
            }

            public void Other(Objective objective)
            {
                string? vesselId = SingleVessel(objective);
                if (vesselId != null) _Other.Add(vesselId);
            }

            public bool IsFullyBlocked(string vesselId)
            {
                return _Blocked.ContainsKey(vesselId) && !_Other.Contains(vesselId);
            }

            public IEnumerable<string> FullyBlockedVessels()
            {
                return _Blocked.Keys.Where(IsFullyBlocked).OrderBy(id => id, StringComparer.Ordinal).ToList();
            }

            public List<KeyValuePair<string, string>> BlockedOn(string vesselId)
            {
                return _Blocked[vesselId].OrderBy(pair => pair.Key, StringComparer.Ordinal).ToList();
            }

            private static string? SingleVessel(Objective objective)
            {
                return objective.VesselIds != null && objective.VesselIds.Count == 1 ? objective.VesselIds[0] : null;
            }
        }

        private sealed class ActiveVoyageSummary
        {
            public int Total { get; set; }

            public Dictionary<string, HashSet<string>> VoyageIdsByVessel { get; } =
                new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            public void Add(string voyageId, IEnumerable<string> vesselIds)
            {
                foreach (string vesselId in vesselIds)
                {
                    if (!VoyageIdsByVessel.TryGetValue(vesselId, out HashSet<string>? voyages))
                    {
                        voyages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        VoyageIdsByVessel[vesselId] = voyages;
                    }
                    voyages.Add(voyageId);
                }
            }
        }

        #endregion
    }
}
