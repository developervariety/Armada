namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;

    /// <summary>
    /// Escalation rule cooldowns survive an admiral restart: a new service on the same database does not fire a rule
    /// again inside its cooldown, and fires it again once the cooldown has passed.
    /// </summary>
    public class EscalationCooldownPersistenceTests : TestSuite
    {
        #region Public-Members

        /// <inheritdoc />
        public override string Name => "Escalation Cooldown Persistence";

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("A restarted escalation service does not fire a rule again inside its cooldown", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ArmadaSettings settings = CreateSettings(60);
                    EscalationService first = new EscalationService(new LoggingModule(), testDb.Driver, settings);
                    await first.FireAsync(EscalationTriggerEnum.PoolExhausted, "pool", "first fire").ConfigureAwait(false);
                    AssertEqual(1, await CountEscalationSignalsAsync(testDb).ConfigureAwait(false), "The first fire records one escalation signal.");

                    Dictionary<string, DateTime> stored = await testDb.Driver.EscalationCooldowns!.ReadAllAsync().ConfigureAwait(false);
                    AssertTrue(stored.ContainsKey("PoolExhausted:pool"), "The fire is persisted under its trigger and entity key.");

                    EscalationService restarted = new EscalationService(new LoggingModule(), testDb.Driver, settings);
                    await restarted.FireAsync(EscalationTriggerEnum.PoolExhausted, "pool", "after restart").ConfigureAwait(false);
                    AssertEqual(1, await CountEscalationSignalsAsync(testDb).ConfigureAwait(false), "The restarted service keeps the cooldown.");

                    await restarted.FireAsync(EscalationTriggerEnum.PoolExhausted, "other-entity", "another entity").ConfigureAwait(false);
                    AssertEqual(2, await CountEscalationSignalsAsync(testDb).ConfigureAwait(false), "Another entity has its own cooldown.");
                }
            }).ConfigureAwait(false);

            await RunTest("A persisted cooldown that has passed lets the rule fire again and is pruned on restore", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    await testDb.Driver.EscalationCooldowns!.SaveAsync("PoolExhausted:pool", DateTime.UtcNow.AddMinutes(-90)).ConfigureAwait(false);
                    await testDb.Driver.EscalationCooldowns.SaveAsync("PoolExhausted:recent", DateTime.UtcNow.AddMinutes(-5)).ConfigureAwait(false);

                    EscalationService service = new EscalationService(new LoggingModule(), testDb.Driver, CreateSettings(60));
                    await service.FireAsync(EscalationTriggerEnum.PoolExhausted, "pool", "cooldown passed").ConfigureAwait(false);
                    AssertEqual(1, await CountEscalationSignalsAsync(testDb).ConfigureAwait(false), "An expired cooldown does not suppress the fire.");
                    await service.FireAsync(EscalationTriggerEnum.PoolExhausted, "recent", "inside cooldown").ConfigureAwait(false);
                    AssertEqual(1, await CountEscalationSignalsAsync(testDb).ConfigureAwait(false), "A restored cooldown inside its window suppresses the fire.");

                    Dictionary<string, DateTime> stored = await testDb.Driver.EscalationCooldowns.ReadAllAsync().ConfigureAwait(false);
                    AssertTrue(stored.ContainsKey("PoolExhausted:pool"), "The new fire is stored.");
                    AssertTrue(stored["PoolExhausted:pool"] > DateTime.UtcNow.AddMinutes(-1), "The stored time is the new fire, not the expired one.");
                    AssertTrue(stored.ContainsKey("PoolExhausted:recent"), "A live cooldown is kept.");
                }
            }).ConfigureAwait(false);

            await RunTest("Cooldown store saves, replaces and prunes by age", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    DateTime older = DateTime.UtcNow.AddHours(-3);
                    DateTime newer = DateTime.UtcNow.AddMinutes(-1);
                    await testDb.Driver.EscalationCooldowns!.SaveAsync("CaptainStalled:a", older).ConfigureAwait(false);
                    await testDb.Driver.EscalationCooldowns.SaveAsync("CaptainStalled:a", newer).ConfigureAwait(false);
                    await testDb.Driver.EscalationCooldowns.SaveAsync("CaptainStalled:b", older).ConfigureAwait(false);

                    Dictionary<string, DateTime> stored = await testDb.Driver.EscalationCooldowns.ReadAllAsync().ConfigureAwait(false);
                    AssertEqual(2, stored.Count, "One row per key.");
                    AssertTrue(Math.Abs((stored["CaptainStalled:a"] - newer).TotalSeconds) < 1, "A save replaces the stored time.");

                    int removed = await testDb.Driver.EscalationCooldowns.DeleteOlderThanAsync(DateTime.UtcNow.AddHours(-1)).ConfigureAwait(false);
                    AssertEqual(1, removed, "Only the old row is pruned.");
                    stored = await testDb.Driver.EscalationCooldowns.ReadAllAsync().ConfigureAwait(false);
                    AssertTrue(stored.ContainsKey("CaptainStalled:a") && !stored.ContainsKey("CaptainStalled:b"));
                }
            }).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        private static ArmadaSettings CreateSettings(int cooldownMinutes)
        {
            ArmadaSettings settings = new ArmadaSettings();
            EscalationRule rule = new EscalationRule(EscalationTriggerEnum.PoolExhausted, EscalationActionEnum.Log);
            rule.CooldownMinutes = cooldownMinutes;
            settings.EscalationRules.Add(rule);
            return settings;
        }

        private static async Task<int> CountEscalationSignalsAsync(TestDatabase testDb)
        {
            List<Signal> signals = await testDb.Driver.Signals.EnumerateRecentAsync(500).ConfigureAwait(false);
            return signals.Count(s => (s.Payload ?? String.Empty).StartsWith("Escalation: ", StringComparison.Ordinal));
        }

        #endregion
    }
}
