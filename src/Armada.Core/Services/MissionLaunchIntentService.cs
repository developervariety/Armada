namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Threading;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services.Interfaces;

    /// <summary>
    /// Durable launch intents. An intent is stored before a local agent process is spawned and its identifier is
    /// passed to the process in <see cref="EnvironmentVariable"/>. It is closed once the started process is recorded
    /// on the mission, or when the launch fails. An intent still open at admiral startup names a process that no other
    /// record knows; startup recovery finds the processes that carry its marker, checks each one again, stops it, and
    /// closes the intent.
    /// </summary>
    public class MissionLaunchIntentService
    {
        #region Public-Members

        /// <summary>
        /// Environment variable that carries the launch intent identifier into the agent process.
        /// </summary>
        public const string EnvironmentVariable = "ARMADA_LAUNCH_INTENT_ID";

        /// <summary>Outcome of an intent whose orphan processes recovery stopped.</summary>
        public const string OrphanStoppedOutcome = "orphan_stopped";

        /// <summary>Outcome of an intent for which recovery found no process.</summary>
        public const string NoProcessOutcome = "no_process_found";

        /// <summary>Closed intents are kept this long, then pruned by recovery.</summary>
        public static readonly TimeSpan ClosedRetention = TimeSpan.FromDays(7);

        #endregion

        #region Private-Members

        private readonly string _Header = "[MissionLaunchIntentService] ";
        private readonly DatabaseDriver _Database;
        private readonly LoggingModule _Logging;
        private readonly IMissionLaunchProcessFinder _Finder;
        private readonly Func<int, CancellationToken, Task> _StopProcess;
        private readonly Func<DateTime> _UtcNow;
        private readonly DateTime _CreatedUtc;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="logging">Logging module.</param>
        /// <param name="finder">Process finder; null reads the Linux process environments.</param>
        /// <param name="stopProcess">Stops one process and its children; null kills the process tree.</param>
        /// <param name="utcNow">Clock; null uses the system clock. Recovery reads only intents created before this service.</param>
        public MissionLaunchIntentService(
            DatabaseDriver database,
            LoggingModule logging,
            IMissionLaunchProcessFinder? finder = null,
            Func<int, CancellationToken, Task>? stopProcess = null,
            Func<DateTime>? utcNow = null)
        {
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _Finder = finder ?? new ProcEnvironLaunchProcessFinder();
            _StopProcess = stopProcess ?? KillProcessTreeAsync;
            _UtcNow = utcNow ?? (() => DateTime.UtcNow);
            _CreatedUtc = _UtcNow();
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Store an open intent before the agent process is spawned.
        /// </summary>
        /// <param name="mission">Mission being launched.</param>
        /// <param name="captain">Captain the process runs for.</param>
        /// <param name="workingDirectory">Working directory of the launch.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The stored intent, or null when the database keeps no intents.</returns>
        public async Task<MissionLaunchIntent?> RecordAsync(Mission mission, Captain captain, string? workingDirectory, CancellationToken token = default)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (_Database.MissionLaunchIntents == null) return null;
            MissionLaunchIntent intent = new MissionLaunchIntent
            {
                MissionId = mission.Id,
                CaptainId = captain?.Id,
                WorkingDirectory = workingDirectory,
                CreatedUtc = _UtcNow()
            };
            return await _Database.MissionLaunchIntents.CreateAsync(intent, token).ConfigureAwait(false);
        }

        /// <summary>
        /// The environment a launch passes to its agent process so recovery can find it.
        /// </summary>
        /// <param name="intent">Stored intent, or null.</param>
        /// <returns>The marker variable, or null without an intent.</returns>
        public static Dictionary<string, string>? EnvironmentFor(MissionLaunchIntent? intent)
        {
            if (intent == null) return null;
            return new Dictionary<string, string>(StringComparer.Ordinal) { [EnvironmentVariable] = intent.Id };
        }

        /// <summary>
        /// Close an intent once the started process is recorded on the mission.
        /// </summary>
        /// <param name="intent">Stored intent, or null.</param>
        /// <param name="processId">Started process identifier.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Task.</returns>
        public async Task MarkStartedAsync(MissionLaunchIntent? intent, int processId, CancellationToken token = default)
        {
            if (intent == null || _Database.MissionLaunchIntents == null) return;
            try
            {
                await _Database.MissionLaunchIntents.CloseAsync(intent.Id, MissionLaunchIntentStateEnum.Started, processId,
                    ProcessSupervisor.GetRecordedLaunchStartUtc(processId), "started", token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "launch intent " + intent.Id + " for mission " + intent.MissionId
                    + " stays open after process " + processId + " started; the next startup recovery stops the process: " + ex.Message);
            }
        }

        /// <summary>
        /// Close an intent whose launch failed before a process was recorded.
        /// </summary>
        /// <param name="intent">Stored intent, or null.</param>
        /// <param name="reason">Why the launch failed.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Task.</returns>
        public async Task MarkFailedAsync(MissionLaunchIntent? intent, string? reason, CancellationToken token = default)
        {
            if (intent == null || _Database.MissionLaunchIntents == null) return;
            try
            {
                await _Database.MissionLaunchIntents.CloseAsync(intent.Id, MissionLaunchIntentStateEnum.Failed, null, null,
                    "launch_failed: " + (reason ?? "unknown"), token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "launch intent " + intent.Id + " for mission " + intent.MissionId
                    + " stays open after a failed launch; the next startup recovery closes it: " + ex.Message);
            }
        }

        /// <summary>
        /// Close every intent left open by an earlier admiral process. Each process that carries the intent's marker
        /// is checked again and stopped. An intent whose process could not be stopped stays open and is named in the
        /// result. Run once at startup, before any new launch.
        /// </summary>
        /// <param name="token">Cancellation token.</param>
        /// <returns>What recovery found and did.</returns>
        public async Task<MissionLaunchIntentRecovery> RecoverAsync(CancellationToken token = default)
        {
            MissionLaunchIntentRecovery result = new MissionLaunchIntentRecovery();
            if (_Database.MissionLaunchIntents == null) return result;

            List<MissionLaunchIntent> open = await _Database.MissionLaunchIntents.EnumerateOpenAsync(_CreatedUtc, token).ConfigureAwait(false);
            result.OpenIntents = open.Count;
            foreach (MissionLaunchIntent intent in open)
            {
                List<int> stopped = new List<int>();
                string? failure = null;
                foreach (int processId in _Finder.FindProcesses(intent.Id))
                {
                    if (!_Finder.CarriesIntent(processId, intent.Id)) continue;
                    try
                    {
                        await _StopProcess(processId, token).ConfigureAwait(false);
                        stopped.Add(processId);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        failure = "process " + processId + ": " + ex.Message;
                    }
                }

                result.StoppedProcessIds.AddRange(stopped);
                if (failure != null)
                {
                    string line = "launch intent " + intent.Id + " for mission " + intent.MissionId + " stays open; " + failure;
                    result.Failures.Add(line);
                    _Logging.Warn(_Header + line);
                    continue;
                }

                string outcome = stopped.Count > 0
                    ? OrphanStoppedOutcome + ": pids " + String.Join(",", stopped)
                    : NoProcessOutcome;
                if (await _Database.MissionLaunchIntents.CloseAsync(intent.Id, MissionLaunchIntentStateEnum.Recovered,
                    stopped.Count > 0 ? stopped[0] : (int?)null, null, outcome, token).ConfigureAwait(false))
                    result.IntentsClosed++;
                if (stopped.Count > 0)
                    _Logging.Warn(_Header + "stopped orphan agent process(es) " + String.Join(",", stopped) + " of launch intent "
                        + intent.Id + " for mission " + intent.MissionId + "; the earlier admiral never recorded them");
                else
                    _Logging.Info(_Header + "closed launch intent " + intent.Id + " for mission " + intent.MissionId + ": " + outcome);
            }

            await _Database.MissionLaunchIntents.DeleteClosedOlderThanAsync(_CreatedUtc - ClosedRetention, token).ConfigureAwait(false);
            return result;
        }

        #endregion

        #region Private-Methods

        private static Task KillProcessTreeAsync(int processId, CancellationToken token)
        {
            if (processId <= 0 || processId == Environment.ProcessId) return Task.CompletedTask;

            try
            {
                using (Process process = Process.GetProcessById(processId))
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
            {
                // The process or a child exited after it was found: nothing is left to stop.
            }

            return Task.CompletedTask;
        }

        #endregion
    }
}
