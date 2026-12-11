namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Test.Common;

    /// <summary>
    /// Stage speed routing: the per-captain, per-persona figures, the routing snapshot, and speed as the last
    /// tie-break (or, under Fastest, the first key) in Legacy Routing. Speed never removes a captain from the pool.
    /// </summary>
    public sealed class StageSpeedRoutingTests : TestSuite
    {
        #region Public-Members

        /// <inheritdoc />
        public override string Name => "Stage Speed Routing";

        #endregion

        #region Private-Members

        private static readonly DateTime _Now = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("Summarize_KeepsTheRecentWindowAndMarksEntriesBelowTheMinimum", () =>
            {
                List<StageSpeedSample> samples = new List<StageSpeedSample>();
                for (int i = 1; i <= 6; i++)
                    samples.Add(new StageSpeedSample { CaptainId = "cpt_a", Persona = "Worker", DurationMs = i * 1000, EndedUtc = _Now.AddMinutes(i) });
                samples.Add(new StageSpeedSample { CaptainId = "cpt_b", Persona = "worker", DurationMs = 500, EndedUtc = _Now });
                samples.Add(new StageSpeedSample { CaptainId = "cpt_a", Persona = "Judge", DurationMs = 9000, EndedUtc = _Now });

                List<StageSpeedEntry> entries = StageSpeedStatistics.Summarize(samples, 4, 3);
                StageSpeedEntry a = entries.Single(e => e.CaptainId == "cpt_a" && e.Persona == "Worker");
                AssertEqual(4, a.Count, "only the newest window samples count");
                AssertEqual(4000L, a.P50Ms, "the window holds 3,4,5,6 s");
                AssertEqual(6000L, a.P95Ms);
                AssertEqual(_Now.AddMinutes(6), a.LastEndedUtc!.Value);
                AssertTrue(a.UsedForRouting);
                StageSpeedEntry b = entries.Single(e => e.CaptainId == "cpt_b");
                AssertFalse(b.UsedForRouting, "one sample is below the minimum");

                StageSpeedReport report = new StageSpeedReport { Strategy = StageSpeedStrategyEnum.TieBreak, Entries = entries };
                StageSpeedSnapshot snapshot = StageSpeedStatistics.SnapshotFor(report, "worker");
                AssertTrue(snapshot.IsActive);
                AssertEqual(1, snapshot.P50ByCaptain.Count, "the persona match ignores case and the minimum filters cpt_b");
                AssertTrue(snapshot.TryGetP50("cpt_a", out long p50) && p50 == 4000);

                report.Strategy = StageSpeedStrategyEnum.Off;
                AssertFalse(StageSpeedStatistics.SnapshotFor(report, "Worker").IsActive, "Off turns speed routing off");
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("TieBreak_DecidesOnlyBetweenOtherwiseEqualCaptainsWithFigures", () =>
            {
                ModelTierSettings tiers = new ModelTierSettings();
                Mission mission = new Mission { Persona = "Worker" };
                Captain slow = NewCaptain("cpt_slow", "model-a");
                Captain fast = NewCaptain("cpt_fast", "model-b");
                List<Captain> pool = new List<Captain> { slow, fast };
                StageSpeedSnapshot speed = Snapshot(StageSpeedStrategyEnum.TieBreak, new Dictionary<string, long> { { "cpt_slow", 90000L }, { "cpt_fast", 30000L } });

                AssertEqual("cpt_slow", LegacyCaptainSelector.Select(tiers, mission, pool, false, n => 0, null)!.Id, "without figures the random pick decides");
                AssertEqual("cpt_fast", LegacyCaptainSelector.Select(tiers, mission, pool, false, n => 0, speed)!.Id, "equal peers go to the faster captain");

                slow.PreferenceRank = 5;
                AssertEqual("cpt_slow", LegacyCaptainSelector.Select(tiers, mission, pool, false, n => 0, speed)!.Id,
                    "speed never beats a higher preference rank under TieBreak");
                slow.PreferenceRank = 0;

                StageSpeedSnapshot partial = Snapshot(StageSpeedStrategyEnum.TieBreak, new Dictionary<string, long> { { "cpt_fast", 30000L } });
                AssertEqual("cpt_slow", LegacyCaptainSelector.Select(tiers, mission, pool, false, n => 0, partial)!.Id,
                    "a peer without figures is not ranked below one with figures");

                List<Captain> ordered = LegacyCaptainSelector.Order(tiers, mission, pool, false, n => 0, speed);
                AssertEqual("cpt_fast,cpt_slow", String.Join(",", ordered.Select(c => c.Id)), "speed orders but never removes a captain");

                StageSpeedExplanation? explanation = LegacyCaptainSelector.ExplainSpeed(tiers, mission, pool, fast, speed);
                AssertNotNull(explanation);
                AssertEqual("cpt_slow", String.Join(",", explanation!.SlowerCaptainIds));
                AssertContains("cpt_fast chosen on stage speed", explanation.Note);
                AssertNull(LegacyCaptainSelector.ExplainSpeed(tiers, mission, pool, fast, null), "no figures, no explanation");
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("Fastest_RanksMedianDurationFirstAndUnmeasuredCaptainsLast", () =>
            {
                ModelTierSettings tiers = new ModelTierSettings();
                Mission mission = new Mission { Persona = "Worker" };
                Captain preferred = NewCaptain("cpt_preferred", "model-a");
                preferred.PreferenceRank = 5;
                Captain fast = NewCaptain("cpt_fast", "model-b");
                Captain unknown = NewCaptain("cpt_unknown", "model-c");
                unknown.PreferenceRank = 10;
                List<Captain> pool = new List<Captain> { preferred, fast, unknown };
                StageSpeedSnapshot speed = Snapshot(StageSpeedStrategyEnum.Fastest, new Dictionary<string, long> { { "cpt_preferred", 90000L }, { "cpt_fast", 30000L } });

                List<Captain> ordered = LegacyCaptainSelector.Order(tiers, mission, pool, false, n => 0, speed);
                AssertEqual("cpt_fast,cpt_preferred,cpt_unknown", String.Join(",", ordered.Select(c => c.Id)));
                AssertEqual("cpt_unknown", LegacyCaptainSelector.Select(tiers, mission, pool, false, n => 0, null)!.Id, "without figures preference rank decides");
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("ExplainSpeed_SkipsPartialTieBreakAndLaterSmartRoutingCohorts", async () =>
            {
                ModelTierSettings tiers = new ModelTierSettings();
                Mission mission = new Mission { Persona = "Worker" };
                Captain fast = NewCaptain("cpt_fast", "model-a");
                Captain slow = NewCaptain("cpt_slow", "model-b");
                Captain unmeasured = NewCaptain("cpt_unmeasured", "model-c");
                List<Captain> pool = new List<Captain> { fast, slow, unmeasured };
                StageSpeedSnapshot partialTieBreak = Snapshot(StageSpeedStrategyEnum.TieBreak, new Dictionary<string, long> { { "cpt_fast", 20000L }, { "cpt_slow", 60000L } });

                AssertNull(LegacyCaptainSelector.ExplainSpeed(tiers, mission, pool, fast, partialTieBreak),
                    "under TieBreak speed does not decide when an equal peer lacks speed figures");

                UsageRoutingSettings policy = new UsageRoutingSettings
                {
                    Enabled = true,
                    Accounts = new List<UsageAccountSettings>
                    {
                        new UsageAccountSettings
                        {
                            Id = "acct_full",
                            CaptainIds = new List<string> { fast.Id },
                            ManualSnapshot = new ProviderUsageSnapshot
                            {
                                ObservedUtc = DateTime.UtcNow,
                                Source = "test",
                                Windows = new List<ProviderUsageWindow> { new ProviderUsageWindow { Name = "weekly", RemainingPercent = 90, ResetsUtc = DateTime.UtcNow.AddDays(1) } }
                            }
                        },
                        new UsageAccountSettings
                        {
                            Id = "acct_low",
                            CaptainIds = new List<string> { slow.Id },
                            ManualSnapshot = new ProviderUsageSnapshot
                            {
                                ObservedUtc = DateTime.UtcNow,
                                Source = "test",
                                Windows = new List<ProviderUsageWindow> { new ProviderUsageWindow { Name = "weekly", RemainingPercent = 2, ResetsUtc = DateTime.UtcNow.AddDays(1) } }
                            }
                        }
                    }
                };
                policy.PersonaModels["Worker"] = new PersonaModelSettings
                {
                    Default = new List<string> { "model-a" },
                    Stronger = new List<string> { "model-d" }
                };
                Captain otherGroupSlow = NewCaptain("cpt_stronger_slow", "model-d");
                List<Captain> roster = new List<Captain> { fast, slow, otherGroupSlow };
                StageSpeedSnapshot fastest = Snapshot(StageSpeedStrategyEnum.Fastest, new Dictionary<string, long>
                {
                    { fast.Id, 20000L },
                    { slow.Id, 80000L },
                    { otherGroupSlow.Id, 90000L }
                });
                UsageRoutingDecision decision = await SmartRoutingSelector.SelectAsync(new SmartRoutingRequest
                {
                    Tiers = tiers,
                    Policy = policy,
                    Usage = new UsageRoutingService(),
                    Mission = mission,
                    Pool = roster,
                    Roster = roster,
                    Speed = fastest,
                    NowUtc = DateTime.UtcNow,
                    RandomPick = _ => 0
                }).ConfigureAwait(false);

                AssertNull(decision.SpeedExplanation, "captains that lost on usage demotion or a later persona model group are not reported as slower-stage losers");
                AssertFalse(decision.Verdicts.Any(v => v.Reason == LegacyCaptainSelector.ReasonSlowerStageDuration));
            }).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        private static Captain NewCaptain(string id, string model)
        {
            return new Captain(id) { Id = id, Model = model, State = CaptainStateEnum.Idle };
        }

        private static StageSpeedSnapshot Snapshot(StageSpeedStrategyEnum strategy, Dictionary<string, long> figures)
        {
            StageSpeedSnapshot snapshot = new StageSpeedSnapshot { Strategy = strategy, Persona = "Worker" };
            foreach (KeyValuePair<string, long> figure in figures) snapshot.P50ByCaptain[figure.Key] = figure.Value;
            return snapshot;
        }

        #endregion
    }
}
