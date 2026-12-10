namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;

    /// <summary>
    /// Durable launch intents: the store keeps an intent open until it is closed once, startup recovery stops only
    /// the processes that still carry an open intent's marker and closes the intent, and the process finder matches
    /// the exact marker in a process environment.
    /// </summary>
    public class MissionLaunchIntentTests : TestSuite
    {
        #region Public-Members

        /// <inheritdoc />
        public override string Name => "Mission Launch Intents";

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("An intent stays open until it is closed, closes once, and is pruned after it is closed", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    MissionLaunchIntent intent = await testDb.Driver.MissionLaunchIntents!.CreateAsync(new MissionLaunchIntent
                    {
                        MissionId = "intent-mission",
                        CaptainId = "intent-captain",
                        WorkingDirectory = "<dock-path>",
                        CreatedUtc = DateTime.UtcNow.AddMinutes(-1)
                    }).ConfigureAwait(false);
                    AssertStartsWith("mli_", intent.Id);

                    List<MissionLaunchIntent> open = await testDb.Driver.MissionLaunchIntents.EnumerateOpenAsync(DateTime.UtcNow).ConfigureAwait(false);
                    AssertEqual(1, open.Count);
                    AssertEqual("intent-mission", open[0].MissionId);
                    AssertEqual("<dock-path>", open[0].WorkingDirectory);
                    AssertEqual(0, (await testDb.Driver.MissionLaunchIntents.EnumerateOpenAsync(DateTime.UtcNow.AddMinutes(-2)).ConfigureAwait(false)).Count,
                        "an intent created after the cutoff is not read");

                    DateTime started = DateTime.UtcNow.AddSeconds(-5);
                    AssertTrue(await testDb.Driver.MissionLaunchIntents.CloseAsync(intent.Id, MissionLaunchIntentStateEnum.Started, 4321, started, "started").ConfigureAwait(false));
                    AssertFalse(await testDb.Driver.MissionLaunchIntents.CloseAsync(intent.Id, MissionLaunchIntentStateEnum.Failed, null, null, "late").ConfigureAwait(false),
                        "a closed intent is not closed again");
                    MissionLaunchIntent closed = (await testDb.Driver.MissionLaunchIntents.ReadAsync(intent.Id).ConfigureAwait(false))!;
                    AssertEqual(MissionLaunchIntentStateEnum.Started, closed.State);
                    AssertEqual(4321, closed.ProcessId);
                    AssertEqual("started", closed.Outcome);
                    AssertNotNull(closed.CompletedUtc);
                    AssertEqual(0, (await testDb.Driver.MissionLaunchIntents.EnumerateOpenAsync(DateTime.UtcNow).ConfigureAwait(false)).Count);

                    AssertEqual(0, await testDb.Driver.MissionLaunchIntents.DeleteClosedOlderThanAsync(DateTime.UtcNow.AddMinutes(-1)).ConfigureAwait(false),
                        "a recently closed intent is kept");
                    AssertEqual(1, await testDb.Driver.MissionLaunchIntents.DeleteClosedOlderThanAsync(DateTime.UtcNow.AddMinutes(1)).ConfigureAwait(false));
                    AssertNull(await testDb.Driver.MissionLaunchIntents.ReadAsync(intent.Id).ConfigureAwait(false));
                }
            }).ConfigureAwait(false);

            await RunTest("Startup recovery stops only processes that still carry an open intent's marker and closes the intent", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    DateTime earlier = DateTime.UtcNow.AddMinutes(-10);
                    MissionLaunchIntent orphaned = await CreateOpenAsync(testDb, "orphan-mission", earlier).ConfigureAwait(false);
                    MissionLaunchIntent empty = await CreateOpenAsync(testDb, "empty-mission", earlier.AddSeconds(1)).ConfigureAwait(false);
                    MissionLaunchIntent stuck = await CreateOpenAsync(testDb, "stuck-mission", earlier.AddSeconds(2)).ConfigureAwait(false);

                    FakeFinder finder = new FakeFinder();
                    finder.Found[orphaned.Id] = new List<int> { 101, 102 };
                    finder.Carrying.Add(orphaned.Id + ":101");
                    finder.Found[stuck.Id] = new List<int> { 301 };
                    finder.Carrying.Add(stuck.Id + ":301");
                    List<int> stopped = new List<int>();
                    MissionLaunchIntentService service = new MissionLaunchIntentService(testDb.Driver, Logging(), finder, (pid, token) =>
                    {
                        if (pid == 301) throw new InvalidOperationException("permission denied");
                        stopped.Add(pid);
                        return Task.CompletedTask;
                    });
                    MissionLaunchIntent later = await CreateOpenAsync(testDb, "later-mission", DateTime.UtcNow.AddMinutes(1)).ConfigureAwait(false);

                    MissionLaunchIntentRecovery result = await service.RecoverAsync().ConfigureAwait(false);

                    AssertEqual(3, result.OpenIntents, "only intents created before the service started are read");
                    AssertEqual(2, result.IntentsClosed);
                    AssertEqual(1, stopped.Count, "a reused identifier that lost the marker is not stopped");
                    AssertEqual(101, stopped[0]);
                    AssertEqual(1, result.StoppedProcessIds.Count);
                    AssertEqual(1, result.Failures.Count);
                    AssertContains(stuck.Id, result.Failures[0]);

                    MissionLaunchIntent recovered = (await testDb.Driver.MissionLaunchIntents!.ReadAsync(orphaned.Id).ConfigureAwait(false))!;
                    AssertEqual(MissionLaunchIntentStateEnum.Recovered, recovered.State);
                    AssertEqual(MissionLaunchIntentService.OrphanStoppedOutcome + ": pids 101", recovered.Outcome);
                    AssertEqual(MissionLaunchIntentService.NoProcessOutcome, (await testDb.Driver.MissionLaunchIntents.ReadAsync(empty.Id).ConfigureAwait(false))!.Outcome);
                    AssertEqual(MissionLaunchIntentStateEnum.Recorded, (await testDb.Driver.MissionLaunchIntents.ReadAsync(stuck.Id).ConfigureAwait(false))!.State,
                        "an intent whose process could not be stopped stays open for the next startup");
                    AssertEqual(MissionLaunchIntentStateEnum.Recorded, (await testDb.Driver.MissionLaunchIntents.ReadAsync(later.Id).ConfigureAwait(false))!.State,
                        "a launch of this admiral is never recovered");
                }
            }).ConfigureAwait(false);

            await RunTest("The process-environment finder matches the exact launch marker only", () =>
            {
                string root = Path.Combine(Path.GetTempPath(), "armada_proc_" + Guid.NewGuid().ToString("N"));
                try
                {
                    WriteEnviron(root, "11", "PATH=/usr/bin\0" + MissionLaunchIntentService.EnvironmentVariable + "=mli_target\0HOME=/home/a\0");
                    WriteEnviron(root, "12", MissionLaunchIntentService.EnvironmentVariable + "=mli_targetx\0");
                    WriteEnviron(root, "13", "X" + MissionLaunchIntentService.EnvironmentVariable + "=mli_target\0");
                    Directory.CreateDirectory(Path.Combine(root, "14"));
                    WriteEnviron(root, "self", MissionLaunchIntentService.EnvironmentVariable + "=mli_target\0");

                    ProcEnvironLaunchProcessFinder finder = new ProcEnvironLaunchProcessFinder(root);
                    List<int> found = finder.FindProcesses("mli_target");
                    AssertEqual(1, found.Count, "only the exact marker matches");
                    AssertEqual(11, found[0]);
                    AssertFalse(finder.CarriesIntent(14, "mli_target"), "a process without a readable environment is not a match");
                    AssertEqual(0, new ProcEnvironLaunchProcessFinder(Path.Combine(root, "missing")).FindProcesses("mli_target").Count,
                        "a platform without process environments finds nothing");
                }
                finally
                {
                    if (Directory.Exists(root)) Directory.Delete(root, true);
                }

                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        private static async Task<MissionLaunchIntent> CreateOpenAsync(TestDatabase testDb, string missionId, DateTime createdUtc)
        {
            return await testDb.Driver.MissionLaunchIntents!.CreateAsync(new MissionLaunchIntent { MissionId = missionId, CreatedUtc = createdUtc }).ConfigureAwait(false);
        }

        private static void WriteEnviron(string root, string process, string content)
        {
            string directory = Path.Combine(root, process);
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, "environ"), Encoding.UTF8.GetBytes(content));
        }

        private static LoggingModule Logging()
        {
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            return logging;
        }

        #endregion

        #region Private-Classes

        private sealed class FakeFinder : IMissionLaunchProcessFinder
        {
            public Dictionary<string, List<int>> Found { get; } = new Dictionary<string, List<int>>(StringComparer.Ordinal);

            public HashSet<string> Carrying { get; } = new HashSet<string>(StringComparer.Ordinal);

            public List<int> FindProcesses(string intentId)
            {
                return Found.TryGetValue(intentId, out List<int>? pids) ? new List<int>(pids) : new List<int>();
            }

            public bool CarriesIntent(int processId, string intentId)
            {
                return Carrying.Contains(intentId + ":" + processId);
            }
        }

        #endregion
    }
}
