namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text.RegularExpressions;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Server;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;

    /// <summary>
    /// Compare-and-swap mission saves: a save from a copy read before another write is refused, the checked
    /// read-change-save retries once and then refuses by name, update_mission reports that refusal, and a status
    /// save from an older copy cannot overwrite a status another writer set.
    /// </summary>
    public class MissionCheckedWriteTests : TestSuite
    {
        #region Public-Members

        /// <inheritdoc />
        public override string Name => "Mission Checked Write";

        #endregion

        #region Private-Members

        private static readonly Regex _UncheckedSave = new Regex(@"Missions\.UpdateAsync\(\s*(\w+)", RegexOptions.Compiled);

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("A checked save refuses a copy read before another write and writes a fresh copy", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Mission created = await testDb.Driver.Missions.CreateAsync(new Mission("Checked save", "Brief.")).ConfigureAwait(false);
                    Mission older = (await testDb.Driver.Missions.ReadAsync(created.Id).ConfigureAwait(false))!;
                    Mission newer = (await testDb.Driver.Missions.ReadAsync(created.Id).ConfigureAwait(false))!;
                    await Task.Delay(2).ConfigureAwait(false);
                    newer.Title = "Saved by the other writer";
                    await testDb.Driver.Missions.UpdateAsync(newer).ConfigureAwait(false);

                    older.Title = "Stale title";
                    AssertEqual(MissionWriteOutcomeEnum.StaleWrite, await testDb.Driver.Missions.TryUpdateIfUnchangedAsync(older).ConfigureAwait(false));
                    AssertEqual("Saved by the other writer", (await testDb.Driver.Missions.ReadAsync(created.Id).ConfigureAwait(false))!.Title,
                        "The refused save writes nothing.");

                    Mission fresh = (await testDb.Driver.Missions.ReadAsync(created.Id).ConfigureAwait(false))!;
                    fresh.Title = "Fresh title";
                    AssertEqual(MissionWriteOutcomeEnum.Written, await testDb.Driver.Missions.TryUpdateIfUnchangedAsync(fresh).ConfigureAwait(false));
                    AssertEqual("Fresh title", (await testDb.Driver.Missions.ReadAsync(created.Id).ConfigureAwait(false))!.Title);

                    await testDb.Driver.Missions.DeleteAsync(created.Id).ConfigureAwait(false);
                    AssertEqual(MissionWriteOutcomeEnum.NotFound, await testDb.Driver.Missions.TryUpdateIfUnchangedAsync(fresh).ConfigureAwait(false));
                }
            }).ConfigureAwait(false);

            await RunTest("Checked update retries once after a competing write, then refuses with mission_stale_write", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Mission created = await testDb.Driver.Missions.CreateAsync(new Mission("Retry", "Brief.")).ConfigureAwait(false);
                    InterleavedMissionWrite once = InterleavedMissionWrite.Install(testDb.Driver, created.Id, 1, mission => mission.Priority = 7);
                    int applied = 0;
                    Mission? saved = await MissionCheckedWrite.UpdateAsync(testDb.Driver.Missions, created, mission =>
                    {
                        applied++;
                        mission.Title = "Retried title";
                        return Task.FromResult(true);
                    }).ConfigureAwait(false);
                    Mission stored = (await testDb.Driver.Missions.ReadAsync(created.Id).ConfigureAwait(false))!;
                    AssertNotNull(saved, "The retry saves.");
                    AssertEqual(2, applied, "The change is applied again to the fresh copy.");
                    AssertEqual(2, once.CheckedSaves);
                    AssertEqual("Retried title", stored.Title);
                    AssertEqual(7, stored.Priority, "The competing change is kept.");

                    InterleavedMissionWrite twice = InterleavedMissionWrite.Install(testDb.Driver, created.Id, 2, mission => mission.Priority++);
                    applied = 0;
                    MissionStaleWriteException? refused = null;
                    try
                    {
                        await MissionCheckedWrite.UpdateAsync(testDb.Driver.Missions, stored, mission =>
                        {
                            applied++;
                            mission.Title = "Never saved";
                            return Task.FromResult(true);
                        }).ConfigureAwait(false);
                    }
                    catch (MissionStaleWriteException ex)
                    {
                        refused = ex;
                    }

                    AssertNotNull(refused, "The second refusal is raised.");
                    AssertEqual("mission_stale_write", refused!.Code);
                    AssertEqual(created.Id, refused.MissionId);
                    AssertStartsWith("mission_stale_write", refused.Message);
                    AssertEqual(2, applied, "One retry, no more.");
                    AssertEqual(2, twice.CheckedSaves);
                    AssertEqual("Retried title", (await testDb.Driver.Missions.ReadAsync(created.Id).ConfigureAwait(false))!.Title,
                        "Nothing from the refused update is saved.");
                }
            }).ConfigureAwait(false);

            await RunTest("update_mission retries a save that meets a competing write and refuses the second with mission_stale_write", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    MissionOperations operations = new MissionOperations(testDb.Driver, new ArmadaSettings(), null, null, null);
                    AuthContext caller = AuthContext.Authenticated(Armada.Core.Constants.DefaultTenantId, "checked-write-user", true, true, "Test");
                    Mission created = await testDb.Driver.Missions.CreateAsync(new Mission("Before", "Brief.")).ConfigureAwait(false);
                    Mission loaded = (await testDb.Driver.Missions.ReadAsync(created.Id).ConfigureAwait(false))!;

                    InterleavedMissionWrite once = InterleavedMissionWrite.Install(testDb.Driver, created.Id, 1, mission => mission.Priority = 3);
                    MissionUpdateResult updated = await operations.UpdateMissionMetadataAsync(loaded, TitlePatch("After"), caller).ConfigureAwait(false);
                    Mission afterRetry = (await testDb.Driver.Missions.ReadAsync(created.Id).ConfigureAwait(false))!;
                    AssertTrue(updated.Succeeded, "One competing write is absorbed by the retry.");
                    AssertEqual(2, once.CheckedSaves);
                    AssertEqual("After", afterRetry.Title);
                    AssertEqual(3, afterRetry.Priority, "The competing change is not overwritten.");

                    InterleavedMissionWrite twice = InterleavedMissionWrite.Install(testDb.Driver, created.Id, 2, mission => mission.Priority++);
                    MissionUpdateResult refused = await operations.UpdateMissionMetadataAsync(afterRetry, TitlePatch("Refused"), caller).ConfigureAwait(false);
                    AssertFalse(refused.Succeeded);
                    AssertEqual(MissionStaleWriteException.ReasonCode, refused.Code);
                    AssertEqual(2, twice.CheckedSaves);
                    AssertEqual("After", (await testDb.Driver.Missions.ReadAsync(created.Id).ConfigureAwait(false))!.Title,
                        "The refused update saves nothing.");
                }
            }).ConfigureAwait(false);

            await RunTest("A status save from an older copy does not overwrite a status another writer set", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Mission created = await testDb.Driver.Missions.CreateAsync(new Mission("Status race", "Brief.")).ConfigureAwait(false);
                    Mission older = (await testDb.Driver.Missions.ReadAsync(created.Id).ConfigureAwait(false))!;
                    Mission canceller = (await testDb.Driver.Missions.ReadAsync(created.Id).ConfigureAwait(false))!;
                    canceller.Status = MissionStatusEnum.Cancelled;
                    AssertTrue(await MissionStatusWrites.TryWriteAsync(testDb.Driver.Missions, canceller).ConfigureAwait(false), "The first writer saves.");

                    older.Status = MissionStatusEnum.Assigned;
                    Mission result = await MissionStatusWrites.WriteAsync(testDb.Driver.Missions, older, null).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.Cancelled, result.Status, "The older copy takes the stored status.");
                    AssertEqual(MissionStatusEnum.Cancelled, (await testDb.Driver.Missions.ReadAsync(created.Id).ConfigureAwait(false))!.Status,
                        "The cancellation is not overwritten.");

                    result.FailureReason = "kept";
                    AssertTrue(await MissionStatusWrites.TryWriteAsync(testDb.Driver.Missions, result).ConfigureAwait(false),
                        "A copy that took the stored status saves again.");
                }
            }).ConfigureAwait(false);

            await RunTest("Core services save no changed mission status through the unchecked UpdateAsync", () =>
            {
                string repoRoot = FindRepoRoot();
                string servicesDir = Path.Combine(repoRoot, "src", "Armada.Core", "Services");
                List<string> uncheckedSaves = new List<string>();
                foreach (string file in Directory.GetFiles(servicesDir, "*.cs", SearchOption.AllDirectories))
                {
                    string[] lines = File.ReadAllLines(file);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        Match save = _UncheckedSave.Match(lines[i]);
                        if (!save.Success) continue;
                        Regex statusSet = new Regex(@"\b" + Regex.Escape(save.Groups[1].Value) + @"\.Status\s*=[^=]");
                        for (int j = Math.Max(0, i - 25); j < i; j++)
                        {
                            if (!statusSet.IsMatch(lines[j])) continue;
                            uncheckedSaves.Add(file.Replace('\\', '/') + ":" + (i + 1));
                            break;
                        }
                    }
                }

                AssertTrue(uncheckedSaves.Count == 0,
                    "Save a changed mission status through MissionStatusWrites, not Missions.UpdateAsync: " + String.Join(", ", uncheckedSaves));
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        private static string FindRepoRoot()
        {
            foreach (string seed in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            {
                DirectoryInfo? dir = new DirectoryInfo(seed);
                while (dir != null)
                {
                    if (File.Exists(Path.Combine(dir.FullName, "src", "Armada.sln"))) return dir.FullName;
                    dir = dir.Parent;
                }
            }

            throw new InvalidOperationException("Could not locate repository root containing src/Armada.sln.");
        }

        private static MissionMetadataPatch TitlePatch(string title)
        {
            MissionMetadataPatch patch = new MissionMetadataPatch();
            patch.Title = title;
            patch.Named.Add("title");
            return patch;
        }

        #endregion
    }
}
