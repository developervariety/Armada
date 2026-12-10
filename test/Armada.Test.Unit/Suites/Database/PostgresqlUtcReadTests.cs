namespace Armada.Test.Unit.Suites.Database
{
    using System;
    using System.Threading.Tasks;
    using Microsoft.Data.Sqlite;
    using Armada.Core.Database;
    using Armada.Core.Database.Mysql;
    using Armada.Core.Database.Postgresql;
    using Armada.Core.Database.Sqlite;
    using Armada.Core.Database.SqlServer;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Test.Common;

    /// <summary>
    /// Verifies that PostgreSQL timestamp reads return the stored UTC instant whatever the host time zone,
    /// for TEXT columns written in either the ISO 8601 form or PostgreSQL's own text form, and that the shared
    /// UTC clock keeps a timestamp with no kind on the UTC clock for every provider's text and bindings.
    /// </summary>
    public sealed class PostgresqlUtcReadTests : TestSuite
    {
        /// <summary>Suite name.</summary>
        public override string Name => "PostgreSQL UTC Reads";

        /// <summary>Run all tests.</summary>
        protected override async Task RunTestsAsync()
        {
            await RunTest("ReadUtc_TextAndTimestampValues_KeepTheUtcInstantUnderANonUtcHostZone", () =>
            {
                string? previousZone = Environment.GetEnvironmentVariable("TZ");
                Environment.SetEnvironmentVariable("TZ", "Asia/Tokyo");
                TimeZoneInfo.ClearCachedData();
                try
                {
                    AssertTrue(TimeZoneInfo.Local.BaseUtcOffset != TimeSpan.Zero,
                        "the test must run with a non-UTC local zone, got " + TimeZoneInfo.Local.Id);

                    DateTime expected = new DateTime(2026, 8, 20, 12, 34, 56, DateTimeKind.Utc);

                    DateTime postgresText = PostgresqlDatabaseDriver.ReadUtc("2026-08-20 12:34:56+00");
                    AssertEqual(expected, postgresText, "PostgreSQL text form with an offset reads as the same instant");
                    AssertEqual(DateTimeKind.Utc, postgresText.Kind, "PostgreSQL text form reads as UTC");

                    DateTime isoText = PostgresqlDatabaseDriver.ReadUtc("2026-08-20T12:34:56.0000000Z");
                    AssertEqual(expected, isoText, "ISO 8601 text reads as the same instant");
                    AssertEqual(DateTimeKind.Utc, isoText.Kind, "ISO 8601 text reads as UTC");

                    DateTime noOffsetText = PostgresqlDatabaseDriver.ReadUtc("2026-08-20 12:34:56");
                    AssertEqual(expected, noOffsetText, "text without an offset is read as UTC, not local time");

                    DateTime timestampColumn = PostgresqlDatabaseDriver.ReadUtc(new DateTime(2026, 8, 20, 12, 34, 56, DateTimeKind.Unspecified));
                    AssertEqual(expected, timestampColumn, "a TIMESTAMP column value keeps its UTC wall time");

                    DateTime? nullableText = PostgresqlDatabaseDriver.ReadUtcNullable("2026-08-20 12:34:56+00");
                    AssertEqual(expected, nullableText!.Value, "the optional read applies the same rule");
                    AssertTrue(PostgresqlDatabaseDriver.ReadUtcNullable(DBNull.Value) == null, "a null column reads as null");
                }
                finally
                {
                    Environment.SetEnvironmentVariable("TZ", previousZone);
                    TimeZoneInfo.ClearCachedData();
                }

                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("UtcClock_UnspecifiedLocalAndUtcValues_LandOnTheUtcClockUnderANonUtcHostZone", () =>
            {
                RunUnderTokyo(() =>
                {
                    DateTime utc = new DateTime(2026, 8, 20, 12, 34, 56, DateTimeKind.Utc);
                    DateTime unspecified = new DateTime(2026, 8, 20, 12, 34, 56, DateTimeKind.Unspecified);
                    DateTime local = utc.ToLocalTime();

                    AssertEqual(utc, UtcClock.ToUtc(unspecified), "a value with no kind is already UTC and is not shifted by the host offset");
                    AssertEqual(DateTimeKind.Utc, UtcClock.ToUtc(unspecified).Kind, "a value with no kind is marked UTC");
                    AssertEqual(utc, UtcClock.ToUtc(local), "a local value converts to the same instant");
                    AssertEqual(utc, UtcClock.ToUtc(utc), "a UTC value is unchanged");
                    AssertTrue(UtcClock.ToUtc((DateTime?)null) == null, "null stays null");
                    AssertEqual(utc, UtcClock.ToUtc((DateTime?)unspecified)!.Value, "the nullable form applies the same rule");

                    AssertEqual("2026-08-20T12:34:56.0000000Z", UtcClock.Format(unspecified, "yyyy-MM-ddTHH:mm:ss.fffffffZ"), "formatting a value with no kind keeps its wall time");
                    AssertEqual(utc, UtcClock.Parse("2026-08-20 12:34:56"), "text with no offset parses as UTC, not local time");
                    AssertEqual(utc, UtcClock.Parse("2026-08-20T21:34:56+09:00"), "text with an offset converts to UTC");
                    AssertEqual(DateTimeKind.Utc, UtcClock.Parse("2026-08-20T12:34:56Z").Kind, "parsed text is marked UTC");

                    DateTime stamped = UtcClock.NowToMicroseconds();
                    AssertEqual(0L, stamped.Ticks % 10L, "the microsecond stamp carries no 100 ns ticks");
                    AssertEqual(DateTimeKind.Utc, stamped.Kind, "the microsecond stamp is UTC");
                    AssertEqual(new DateTime(2026, 8, 20, 12, 34, 56, DateTimeKind.Utc).AddTicks(1234560), UtcClock.TruncateToMicroseconds(unspecified.AddTicks(1234567)), "truncation drops only the sub-microsecond ticks");
                });
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("ProviderTimestampText_AValueWithNoKind_RoundTripsWithoutAHostOffsetShift", () =>
            {
                RunUnderTokyo(() =>
                {
                    DateTime utc = new DateTime(2026, 8, 20, 12, 34, 56, DateTimeKind.Utc);
                    DateTime unspecified = DateTime.SpecifyKind(utc, DateTimeKind.Unspecified);

                    string sqliteText = SqliteDatabaseDriver.ToIso8601(unspecified);
                    AssertEqual("2026-08-20T12:34:56.0000000Z", sqliteText, "SQLite writes a value with no kind at its UTC wall time");
                    AssertEqual(utc, SqliteDatabaseDriver.FromIso8601(sqliteText), "SQLite reads its own text back as the same instant");
                    AssertEqual(utc, SqliteDatabaseDriver.FromIso8601("2026-08-20 12:34:56"), "SQLite reads text with no offset as UTC");
                    AssertEqual(utc, MysqlDatabaseDriver.FromIso8601("2026-08-20 12:34:56"), "MySQL reads text with no offset as UTC");
                    AssertEqual(utc, SqlServerDatabaseDriver.FromIso8601("2026-08-20 12:34:56"), "SQL Server reads text with no offset as UTC");
                    AssertEqual(DateTimeKind.Utc, SqlServerDatabaseDriver.FromIso8601("2026-08-20 12:34:56").Kind, "SQL Server text reads as UTC");

                    using (SqliteCommand command = new SqliteCommand())
                    {
                        ProductionFactSql.AddUtc(command, "@sqlite_at", unspecified, DatabaseTypeEnum.Sqlite);
                        ProductionFactSql.AddUtc(command, "@server_at", unspecified, DatabaseTypeEnum.SqlServer);
                        AssertEqual("2026-08-20T12:34:56.0000000Z", (string)command.Parameters["@sqlite_at"].Value!, "a production fact bound for SQLite keeps the UTC wall time");
                        DateTime bound = (DateTime)command.Parameters["@server_at"].Value!;
                        AssertEqual(utc, bound, "a production fact bound for a native column keeps the UTC wall time");
                        AssertEqual(DateTimeKind.Utc, bound.Kind, "the native binding is marked UTC");
                    }
                });
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("DataExpiryCutoffs_AClockWithNoKind_IsUtcAndNotShiftedByTheHostOffset", () =>
            {
                RunUnderTokyo(() =>
                {
                    DateTime utc = new DateTime(2026, 8, 20, 12, 0, 0, DateTimeKind.Utc);
                    DataExpiryCutoffs fromUnspecified = DataExpiryCutoffs.FromRetention(DateTime.SpecifyKind(utc, DateTimeKind.Unspecified), 2, 3, 4);
                    AssertEqual(utc.AddDays(-2), fromUnspecified.RecordCutoffUtc!.Value, "a run clock with no kind is already UTC");
                    AssertEqual(DateTimeKind.Utc, fromUnspecified.RecordCutoffUtc!.Value.Kind, "the cutoff is marked UTC");
                    AssertEqual(utc.AddDays(-3), fromUnspecified.ProductionFactCutoffUtc!.Value);
                    AssertEqual(utc.AddDays(-4), fromUnspecified.RequestHistoryCutoffUtc!.Value);
                    AssertEqual(utc.AddDays(-2), DataExpiryCutoffs.FromRetention(utc.ToLocalTime(), 2, 0).RecordCutoffUtc!.Value, "a local run clock converts to the same instant");
                    AssertEqual(utc.AddDays(-2), DataExpiryCutoffs.FromRetention(utc, 2, 0).RecordCutoffUtc!.Value, "a UTC run clock is unchanged");
                });
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        private void RunUnderTokyo(Action body)
        {
            string? previousZone = Environment.GetEnvironmentVariable("TZ");
            Environment.SetEnvironmentVariable("TZ", "Asia/Tokyo");
            TimeZoneInfo.ClearCachedData();
            try
            {
                AssertTrue(TimeZoneInfo.Local.BaseUtcOffset != TimeSpan.Zero,
                    "the test must run with a non-UTC local zone, got " + TimeZoneInfo.Local.Id);
                body();
            }
            finally
            {
                Environment.SetEnvironmentVariable("TZ", previousZone);
                TimeZoneInfo.ClearCachedData();
            }
        }
    }
}
