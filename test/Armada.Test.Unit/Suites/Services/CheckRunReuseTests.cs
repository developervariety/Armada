namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using SyslogLogging;

    /// <summary>
    /// Reuse of a full native Check pass under its reuse key: the key matches only on an identical tree, workflow
    /// profile and sibling commits, and a reused Check names its source and ran no command.
    /// </summary>
    public class CheckRunReuseTests : TestSuite
    {
        #region Public-Members

        /// <inheritdoc />
        public override string Name => "Check Run Reuse";

        #endregion

        #region Private-Members

        private const string _TenantId = "ten_reuse";
        private const string _UserId = "usr_reuse";

        #endregion

        #region Private-Methods

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("Key_MatchesOnAnIdenticalTreeProfileAndSiblingShas_InAnySiblingOrder", () =>
            {
                CheckRunReuseKey first = BaseKey();
                CheckRunReuseKey second = BaseKey();
                second.SiblingShas = new List<string>(first.SiblingShas);
                second.SiblingShas.Reverse();
                AssertEqual(CheckRunReuseKey.Compute(first), CheckRunReuseKey.Compute(second), "Equal inputs give an equal key.");
                AssertEqual(64, CheckRunReuseKey.Compute(first).Length, "The key is a SHA-256 digest.");
                AssertEqual(CheckRunReuseKey.FormatSibling("../Sib/", "ABCDEF"), CheckRunReuseKey.FormatSibling("..\\Sib", "abcdef"),
                    "A sibling entry ignores a trailing separator, the separator style and the commit case.");
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("Key_MissesOnAnyChangedTreeProfileSiblingOrExecutionInput", () =>
            {
                string baseline = CheckRunReuseKey.Compute(BaseKey());
                List<Action<CheckRunReuseKey>> changes = new List<Action<CheckRunReuseKey>>
                {
                    key => key.TreeHash = new string('9', 40),
                    key => key.WorkflowProfileId = "wfp_other",
                    key => key.ProfileFingerprint = "profile-edited",
                    key => key.SiblingShas[0] = CheckRunReuseKey.FormatSibling("../SibA", new string('c', 40)),
                    key => key.SiblingShas.Add(CheckRunReuseKey.FormatSibling("../SibC", new string('d', 40))),
                    key => key.SiblingShas.RemoveAt(1),
                    key => key.Command = "dotnet test --filter Other",
                    key => key.EnvironmentFingerprint = "env-changed",
                    key => key.BudgetTicks = 1,
                    key => key.SharedBudget = true,
                    key => key.Type = CheckRunTypeEnum.Build,
                    key => key.VesselId = "vsl_other",
                    key => key.TenantId = "ten_other",
                    key => key.Platform = "other-platform",
                    key => key.Runtime = "other-runtime",
                    key => key.RepositorySource = "other-source",
                    key => key.Version = CheckRunReuseKey.CurrentVersion + 1
                };
                for (int i = 0; i < changes.Count; i++)
                {
                    CheckRunReuseKey changed = BaseKey();
                    changes[i](changed);
                    AssertFalse(String.Equals(baseline, CheckRunReuseKey.Compute(changed), StringComparison.Ordinal),
                        "Change " + i + " must give a different key.");
                }
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("ArmedCheck_ReusesAFullPassOnAnIdenticalTree_AndRunsOnAChangedTreeOrProfile", async () =>
            {
                if (OperatingSystem.IsWindows()) return;
                string root = Path.Combine(Path.GetTempPath(), "armada-check-reuse-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Fixture fixture = await CreateFixtureAsync(root, null).ConfigureAwait(false);
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Services services = await CreateServicesAsync(testDb, fixture).ConfigureAwait(false);

                        CheckRun first = await services.RunArmedAsync(fixture.CommitA).ConfigureAwait(false);
                        AssertEqual(CheckRunStatusEnum.Passed, first.Status, "The first Check runs its command: " + first.Output);
                        AssertNull(first.SatisfiedBy, "The first Check ran its own command.");
                        AssertEqual(1, CountRuns(fixture), "The suite ran once.");

                        CheckRun reused = await services.RunArmedAsync(fixture.CommitSameTree).ConfigureAwait(false);
                        AssertEqual(CheckRunStatusEnum.Passed, reused.Status, "A commit with the same tree reuses the pass: " + reused.Output);
                        AssertEqual(1, CountRuns(fixture), "The reused Check did not run the suite.");
                        CheckRun stored = (await testDb.Driver.CheckRuns.ReadAsync(reused.Id).ConfigureAwait(false))!;
                        AssertNotNull(stored.SatisfiedBy, "The reused Check names its source.");
                        AssertEqual(CheckRunSatisfiedBy.CheckRunReuse, stored.SatisfiedBy!.Kind);
                        AssertEqual(first.Id, stored.SatisfiedBy.SourceCheckRunId, "The source is the first Check.");
                        AssertEqual(fixture.CommitA, stored.SatisfiedBy.CommitHash, "The source ran on the first commit.");
                        AssertEqual(fixture.TreeA, stored.SatisfiedBy.TreeHash, "Both commits hold the same tree.");
                        AssertEqual(services.Profile.Id, stored.SatisfiedBy.WorkflowProfileId);
                        AssertEqual(0, stored.SatisfiedBy.SiblingShas!.Count, "The vessel declares no sibling.");
                        AssertNull(stored.DurationMs, "A Check that ran no command has no run time.");
                        AssertContains(first.Id, stored.Summary ?? String.Empty, "The summary names the source Check.");

                        CheckRun changedTree = await services.RunArmedAsync(fixture.CommitChanged).ConfigureAwait(false);
                        AssertEqual(CheckRunStatusEnum.Passed, changedTree.Status, changedTree.Output ?? String.Empty);
                        AssertNull(changedTree.SatisfiedBy, "A changed tree runs the suite.");
                        AssertEqual(2, CountRuns(fixture), "The changed tree ran the suite.");

                        services.Profile.EnvironmentVariables = new Dictionary<string, string> { ["REUSE_PROFILE_EDIT"] = "1" };
                        await testDb.Driver.WorkflowProfiles.UpdateAsync(services.Profile).ConfigureAwait(false);
                        CheckRun changedProfile = await services.RunArmedAsync(fixture.CommitSameTree).ConfigureAwait(false);
                        AssertEqual(CheckRunStatusEnum.Passed, changedProfile.Status, changedProfile.Output ?? String.Empty);
                        AssertNull(changedProfile.SatisfiedBy, "An edited workflow profile runs the suite.");
                        AssertEqual(3, CountRuns(fixture), "The edited profile ran the suite.");

                        List<ArmadaEvent> recorded = await testDb.Driver.Events.EnumerateByTypeAsync(CheckRunService.ReuseKeyEventType, 50).ConfigureAwait(false);
                        AssertEqual(3, recorded.Count, "Each Check that ran its own command recorded its key, and the reused Check did not.");
                        AssertFalse(recorded.Any(evt => evt.EntityId == reused.Id), "A reused pass is never a reuse source.");
                    }
                }
                finally
                {
                    TryDeleteDirectory(root);
                }
            }).ConfigureAwait(false);

            await RunTest("ArmedCheck_RunsEveryTime_WhenADeclaredSiblingHasNoPinnedCommit", async () =>
            {
                if (OperatingSystem.IsWindows()) return;
                string root = Path.Combine(Path.GetTempPath(), "armada-check-reuse-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Fixture fixture = await CreateFixtureAsync(root, "[{\"relativePath\":\"../Sibling\",\"repoUrl\":\"file:///sibling\"}]").ConfigureAwait(false);
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Services services = await CreateServicesAsync(testDb, fixture).ConfigureAwait(false);

                        CheckRun first = await services.RunArmedAsync(fixture.CommitA).ConfigureAwait(false);
                        CheckRun second = await services.RunArmedAsync(fixture.CommitSameTree).ConfigureAwait(false);
                        AssertEqual(CheckRunStatusEnum.Passed, first.Status, first.Output ?? String.Empty);
                        AssertEqual(CheckRunStatusEnum.Passed, second.Status, second.Output ?? String.Empty);
                        AssertNull(second.SatisfiedBy, "Without a commit for every declared sibling the sibling SHAs are unknown, so nothing is reused.");
                        AssertEqual(2, CountRuns(fixture), "Both Checks ran the suite.");
                        List<ArmadaEvent> recorded = await testDb.Driver.Events.EnumerateByTypeAsync(CheckRunService.ReuseKeyEventType, 50).ConfigureAwait(false);
                        AssertEqual(0, recorded.Count, "A pass with an unknown sibling commit is not recorded for reuse.");
                    }
                }
                finally
                {
                    TryDeleteDirectory(root);
                }
            }).ConfigureAwait(false);
        }

        private static CheckRunReuseKey BaseKey()
        {
            return new CheckRunReuseKey
            {
                TenantId = _TenantId,
                UserId = _UserId,
                VesselId = "vsl_reuse",
                Type = CheckRunTypeEnum.UnitTest,
                Command = "dotnet test",
                TreeHash = new string('a', 40),
                WorkflowProfileId = "wfp_reuse",
                ProfileFingerprint = "profile",
                EnvironmentFingerprint = "env",
                BudgetTicks = TimeSpan.FromMinutes(30).Ticks,
                SharedBudget = false,
                RepositorySource = "repository",
                Platform = "platform",
                Runtime = "runtime",
                SiblingShas = new List<string>
                {
                    CheckRunReuseKey.FormatSibling("../SibA", new string('b', 40)),
                    CheckRunReuseKey.FormatSibling("../SibB", new string('e', 40))
                }
            };
        }

        private static async Task<Fixture> CreateFixtureAsync(string root, string? siblingRepos)
        {
            Fixture fixture = new Fixture
            {
                RepoPath = Path.Combine(root, "repo"),
                WorkingDirectory = Path.Combine(root, "work"),
                CounterPath = Path.Combine(root, "suite-runs.txt"),
                SiblingRepos = siblingRepos
            };
            Directory.CreateDirectory(fixture.RepoPath);
            Directory.CreateDirectory(fixture.WorkingDirectory);
            File.WriteAllText(Path.Combine(fixture.RepoPath, "source.txt"), "one\n");
            await TestGit.InitializeAsync(fixture.RepoPath).ConfigureAwait(false);
            fixture.CommitA = await TestGit.RunAsync(fixture.RepoPath, "rev-parse", "HEAD").ConfigureAwait(false);
            fixture.TreeA = await TestGit.RunAsync(fixture.RepoPath, "rev-parse", "HEAD^{tree}").ConfigureAwait(false);
            await TestGit.CommitAsync(fixture.RepoPath).ConfigureAwait(false);
            fixture.CommitSameTree = await TestGit.RunAsync(fixture.RepoPath, "rev-parse", "HEAD").ConfigureAwait(false);
            File.WriteAllText(Path.Combine(fixture.RepoPath, "source.txt"), "two\n");
            await TestGit.CommitAsync(fixture.RepoPath).ConfigureAwait(false);
            fixture.CommitChanged = await TestGit.RunAsync(fixture.RepoPath, "rev-parse", "HEAD").ConfigureAwait(false);
            return fixture;
        }

        private static async Task<Services> CreateServicesAsync(TestDatabase testDb, Fixture fixture)
        {
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            WorkflowProfileService workflowProfiles = new WorkflowProfileService(testDb.Driver, logging);
            VesselReadinessService readiness = new VesselReadinessService(testDb.Driver, workflowProfiles, logging);
            await EnsureTenantAndUserAsync(testDb).ConfigureAwait(false);

            Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel
            {
                TenantId = _TenantId,
                UserId = _UserId,
                Name = "Reuse Vessel",
                RepoUrl = "file:///" + fixture.RepoPath.Replace("\\", "/"),
                LocalPath = fixture.RepoPath,
                WorkingDirectory = fixture.WorkingDirectory,
                DefaultBranch = "main",
                SiblingRepos = fixture.SiblingRepos
            }).ConfigureAwait(false);
            WorkflowProfile profile = await testDb.Driver.WorkflowProfiles.CreateAsync(new WorkflowProfile
            {
                TenantId = _TenantId,
                UserId = _UserId,
                Name = "Reuse Workflow",
                Scope = WorkflowProfileScopeEnum.Vessel,
                VesselId = vessel.Id,
                UnitTestCommand = "echo ran >> '" + fixture.CounterPath + "'"
            }).ConfigureAwait(false);
            Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("reuse-voyage") { TenantId = _TenantId, UserId = _UserId }).ConfigureAwait(false);

            return new Services
            {
                Database = testDb,
                CheckRuns = new CheckRunService(testDb.Driver, workflowProfiles, readiness, logging),
                Vessel = vessel,
                Profile = profile,
                Voyage = voyage
            };
        }

        private static int CountRuns(Fixture fixture)
        {
            if (!File.Exists(fixture.CounterPath)) return 0;
            return File.ReadAllLines(fixture.CounterPath).Count(line => line.Trim() == "ran");
        }

        private static async Task EnsureTenantAndUserAsync(TestDatabase testDb)
        {
            if (await testDb.Driver.Tenants.ReadAsync(_TenantId).ConfigureAwait(false) == null)
                await testDb.Driver.Tenants.CreateAsync(new TenantMetadata { Id = _TenantId, Name = _TenantId }).ConfigureAwait(false);
            if (await testDb.Driver.Users.ReadByIdAsync(_UserId).ConfigureAwait(false) == null)
            {
                await testDb.Driver.Users.CreateAsync(new UserMaster
                {
                    Id = _UserId,
                    TenantId = _TenantId,
                    Email = _UserId + "@armada.test",
                    PasswordSha256 = UserMaster.ComputePasswordHash("password"),
                    IsTenantAdmin = true
                }).ConfigureAwait(false);
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        #endregion

        #region Private-Classes

        private sealed class Fixture
        {
            public string RepoPath { get; set; } = String.Empty;

            public string WorkingDirectory { get; set; } = String.Empty;

            public string CounterPath { get; set; } = String.Empty;

            public string? SiblingRepos { get; set; } = null;

            public string CommitA { get; set; } = String.Empty;

            public string TreeA { get; set; } = String.Empty;

            public string CommitSameTree { get; set; } = String.Empty;

            public string CommitChanged { get; set; } = String.Empty;
        }

        private sealed class Services
        {
            public TestDatabase Database { get; set; } = null!;

            public CheckRunService CheckRuns { get; set; } = null!;

            public Vessel Vessel { get; set; } = null!;

            public WorkflowProfile Profile { get; set; } = null!;

            public Voyage Voyage { get; set; } = null!;

            public async Task<CheckRun> RunArmedAsync(string commit)
            {
                CheckRun armed = await Database.Driver.CheckRuns.CreateAsync(new CheckRun
                {
                    TenantId = _TenantId,
                    UserId = _UserId,
                    VesselId = Vessel.Id,
                    VoyageId = Voyage.Id,
                    WorkflowProfileId = Profile.Id,
                    Type = CheckRunTypeEnum.UnitTest,
                    Source = CheckRunSourceEnum.Armada,
                    Status = CheckRunStatusEnum.Pending,
                    Label = "UnitTest (armed at dispatch)",
                    BranchName = "main",
                    CommitHash = commit
                }).ConfigureAwait(false);
                AuthContext auth = AuthContext.Authenticated(_TenantId, _UserId, false, false, "UnitTest");
                return await CheckRuns.RunPendingAsync(auth, armed.Id).ConfigureAwait(false);
            }
        }

        #endregion
    }
}
