namespace Armada.Test.Unit.Suites.Database
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;
    using Armada.Core.Database;
    using Armada.Core.Database.Mysql;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using Microsoft.Data.Sqlite;
    using PostgresqlTableQueries = Armada.Core.Database.Postgresql.Queries.TableQueries;
    using SqliteTableQueries = Armada.Core.Database.Sqlite.Queries.TableQueries;
    using SqlServerTableQueries = Armada.Core.Database.SqlServer.Queries.TableQueries;

    /// <summary>
    /// Migrations 162 (stage time fields) and 163 (plan slice caps, parallel limits and slice path ownership): every
    /// provider registers both, the new fields round-trip through the SQLite driver, and the stage run store adds and
    /// resets run time atomically.
    /// </summary>
    public sealed class StageTimeSliceSchemaTests : TestSuite
    {
        #region Public-Members

        /// <inheritdoc />
        public override string Name => "Stage Time And Slice Schema";

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("EveryProviderRegistersMigrations162And163", () =>
            {
                List<List<SchemaMigration>> providers = new List<List<SchemaMigration>>
                {
                    SqliteTableQueries.GetMigrations(),
                    PostgresqlTableQueries.GetMigrations(),
                    SqlServerTableQueries.GetMigrations(),
                    MysqlMigrations()
                };
                foreach (List<SchemaMigration> migrations in providers)
                {
                    SchemaMigration? v162 = migrations.Find(m => m.Version == 162);
                    SchemaMigration? v163 = migrations.Find(m => m.Version == 163);
                    AssertNotNull(v162, "migration 162 is registered");
                    AssertNotNull(v163, "migration 163 is registered");
                    string stageTime = String.Join("\n", v162!.Statements);
                    AssertContains("first_response_timeout_ms", stageTime);
                    AssertContains("stage_budget_minutes", stageTime);
                    AssertContains("overrun_action", stageTime);
                    AssertContains("stage_run_ms", stageTime);
                    string slices = String.Join("\n", v163!.Statements);
                    AssertContains("max_architect_slices", slices);
                    AssertContains("max_parallel_slices", slices);
                    AssertContains("owned_paths_json", slices);
                    AssertContains("reads_paths_json", slices);
                }

                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("SqliteRoundTripsTheStageTimeAndSliceFields", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Captain captain = new Captain("stage-time-captain")
                    {
                        FirstResponseTimeoutMs = 90000,
                        StageBudgetMinutes = 45,
                        OverrunAction = OverrunActionEnum.WarnOnly
                    };
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);
                    Captain? readCaptain = await testDb.Driver.Captains.ReadAsync(captain.Id).ConfigureAwait(false);
                    AssertEqual(90000, readCaptain!.FirstResponseTimeoutMs!.Value);
                    AssertEqual(45, readCaptain.StageBudgetMinutes!.Value);
                    AssertEqual(OverrunActionEnum.WarnOnly, readCaptain.OverrunAction!.Value);

                    Pipeline pipeline = new Pipeline("slice-pipeline") { MaxArchitectSlices = 3, MaxParallelSlices = 2 };
                    pipeline.Stages.Add(new PipelineStage(1, "Worker") { StageBudgetMinutes = 20, OverrunAction = OverrunActionEnum.Fail });
                    pipeline = await testDb.Driver.Pipelines.CreateAsync(pipeline).ConfigureAwait(false);
                    Pipeline? readPipeline = await testDb.Driver.Pipelines.ReadAsync(pipeline.Id).ConfigureAwait(false);
                    AssertEqual(3, readPipeline!.MaxArchitectSlices!.Value);
                    AssertEqual(2, readPipeline.MaxParallelSlices!.Value);
                    AssertEqual(20, readPipeline.Stages[0].StageBudgetMinutes!.Value);
                    AssertEqual(OverrunActionEnum.Fail, readPipeline.Stages[0].OverrunAction!.Value);

                    Mission mission = new Mission("slice", "d")
                    {
                        OwnedPaths = new List<string> { "src/a/**" },
                        ReadsPaths = new List<string> { "src/shared/api.cs" }
                    };
                    mission = await testDb.Driver.Missions.CreateAsync(mission).ConfigureAwait(false);
                    Mission? readMission = await testDb.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false);
                    AssertEqual("src/a/**", String.Join(",", readMission!.OwnedPaths!));
                    AssertEqual("src/shared/api.cs", String.Join(",", readMission.ReadsPaths!));
                    AssertEqual(0L, readMission.StageRunMs, "an existing mission has spent no stage time");

                    Mission plain = await testDb.Driver.Missions.CreateAsync(new Mission("plain", "d")).ConfigureAwait(false);
                    Mission? readPlain = await testDb.Driver.Missions.ReadAsync(plain.Id).ConfigureAwait(false);
                    AssertNull(readPlain!.OwnedPaths, "a mission without a v4 slice keeps no owned paths");
                }
            }).ConfigureAwait(false);

            await RunTest("StageRunStore_AddsAndResetsWithoutTouchingOtherFields", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Mission mission = await testDb.Driver.Missions.CreateAsync(new Mission("run", "d")).ConfigureAwait(false);
                    StageRunStore store = new StageRunStore(() => new SqliteConnection(testDb.ConnectionString), DatabaseTypeEnum.Sqlite);
                    AssertTrue(await store.AddAsync(mission.Id, 1500).ConfigureAwait(false));
                    AssertTrue(await store.AddAsync(mission.Id, 2500).ConfigureAwait(false));
                    AssertFalse(await store.AddAsync(mission.Id, 0).ConfigureAwait(false), "nothing to add");
                    Mission? afterAdd = await testDb.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false);
                    AssertEqual(4000L, afterAdd!.StageRunMs);
                    AssertEqual("run", afterAdd.Title);

                    afterAdd.Title = "renamed";
                    await testDb.Driver.Missions.UpdateAsync(afterAdd).ConfigureAwait(false);
                    Mission? afterUpdate = await testDb.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false);
                    AssertEqual(4000L, afterUpdate!.StageRunMs, "an ordinary mission write never overwrites the stored run time");

                    AssertTrue(await store.ResetAsync(mission.Id).ConfigureAwait(false));
                    Mission? afterReset = await testDb.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false);
                    AssertEqual(0L, afterReset!.StageRunMs);
                }
            }).ConfigureAwait(false);

            await RunTest("StageRunStore_RefusesAMissingSqliteFile", () =>
            {
                Armada.Core.Settings.DatabaseSettings settings = new Armada.Core.Settings.DatabaseSettings
                {
                    Type = DatabaseTypeEnum.Sqlite,
                    Filename = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "armada_missing_" + Guid.NewGuid().ToString("N") + ".db")
                };
                bool refused = false;
                try { StageRunStore.Create(settings); }
                catch (InvalidOperationException) { refused = true; }
                AssertTrue(refused, "a side store never creates the database");
                AssertFalse(System.IO.File.Exists(settings.Filename), "no stray file is left");
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        private static List<SchemaMigration> MysqlMigrations()
        {
            return MysqlDatabaseDriver.GetMigrations();
        }

        #endregion
    }
}
