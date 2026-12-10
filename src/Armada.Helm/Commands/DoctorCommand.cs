namespace Armada.Helm.Commands
{
    using System.ComponentModel;
    using System.Threading;
    using Spectre.Console;
    using Spectre.Console.Cli;
    using SyslogLogging;
    using Armada.Core;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Server.Routes;

    /// <summary>
    /// System health check with actionable diagnostics.
    /// </summary>
    [Description("Check system health and report issues with fixes")]
    public class DoctorCommand : BaseCommand<DoctorSettings>
    {
        #region Private-Members

        private static readonly TimeSpan _DatabaseProbeTimeout = TimeSpan.FromSeconds(5);
        private int _Warnings = 0;

        #endregion

        #region Public-Methods

        /// <summary>
        /// The last line of <c>armada doctor</c>. Warnings never change the exit code (0 unless a check failed), but the
        /// summary never says every check passed above a WARN row.
        /// </summary>
        /// <param name="issues">Failed checks.</param>
        /// <param name="warnings">Checks that warned.</param>
        /// <returns>Summary line.</returns>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when a count is negative.</exception>
        public static string SummaryText(int issues, int warnings)
        {
            if (issues < 0) throw new ArgumentOutOfRangeException(nameof(issues));
            if (warnings < 0) throw new ArgumentOutOfRangeException(nameof(warnings));
            if (issues == 0 && warnings == 0) return "All checks passed.";
            if (issues == 0) return "No failures, " + warnings + " warning(s). See the WARN lines above.";
            if (warnings == 0) return issues + " issue(s) found. See suggestions above.";
            return issues + " issue(s) found and " + warnings + " warning(s). See suggestions above.";
        }

        /// <summary>
        /// Spectre markup color for the summary: green when every check passed, gold otherwise.
        /// </summary>
        /// <param name="issues">Failed checks.</param>
        /// <param name="warnings">Checks that warned.</param>
        /// <returns>Color name.</returns>
        public static string SummaryColor(int issues, int warnings)
        {
            return issues == 0 && warnings == 0 ? "green" : "gold1";
        }

        /// <summary>
        /// Query a PostgreSQL, MySQL or SQL Server database through its Armada driver, at most the timeout, without
        /// initializing or migrating it.
        /// </summary>
        /// <param name="database">Database settings for a server provider.</param>
        /// <param name="timeout">How long to wait for the answer.</param>
        /// <returns>Null when the database answered in time; otherwise why it did not.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="database"/> is null.</exception>
        public static async Task<string?> ProbeServerDatabaseAsync(DatabaseSettings database, TimeSpan timeout)
        {
            if (database == null) throw new ArgumentNullException(nameof(database));

            using (LoggingModule logging = new LoggingModule())
            {
                logging.Settings.EnableConsole = false;
                DatabaseDriver driver;
                try
                {
                    driver = DatabaseDriverFactory.Create(database, logging);
                }
                catch (Exception ex)
                {
                    return ex.Message;
                }

                using (driver)
                {
                    return await DoctorDatabaseProbe.ProbeAsync(token => driver.GetSchemaVersionAsync(token), timeout).ConfigureAwait(false);
                }
            }
        }

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task<int> ExecuteAsync(CommandContext context, DoctorSettings settings, CancellationToken cancellationToken)
        {
            AnsiConsole.MarkupLine("[bold dodgerblue1]Armada Doctor[/]");
            AnsiConsole.MarkupLine("[dim]Checking system health...[/]");
            AnsiConsole.WriteLine();

            int issues = 0;
            _Warnings = 0;

            // 1. Settings file
            issues += CheckSettings();

            // 2. Git
            issues += CheckGit();

            // 3. Agent runtimes
            issues += CheckRuntimes();

            // 4. Database
            issues += await CheckDatabaseAsync().ConfigureAwait(false);

            // 5. Admiral server
            issues += await CheckAdmiralAsync().ConfigureAwait(false);

            // 6. Stalled captains
            issues += await CheckStalledCaptainsAsync().ConfigureAwait(false);

            // 7. Failed missions
            issues += await CheckFailedMissionsAsync().ConfigureAwait(false);

            // Summary: warnings never read as "All checks passed", and only failures change the exit code.
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("[" + SummaryColor(issues, _Warnings) + "]" + Markup.Escape(SummaryText(issues, _Warnings)) + "[/]");
            return issues > 0 ? 1 : 0;
        }

        #endregion

        #region Private-Methods

        private void Warn(string markup)
        {
            _Warnings++;
            AnsiConsole.MarkupLine("[gold1]WARN[/]  " + markup);
        }

        private int CheckSettings()
        {
            if (File.Exists(ArmadaSettings.DefaultSettingsPath))
            {
                AnsiConsole.MarkupLine("[green]PASS[/]  Settings file exists");
                try
                {
                    ArmadaSettings loaded = ArmadaSettings.LoadAsync().GetAwaiter().GetResult();
                    AnsiConsole.MarkupLine("[green]PASS[/]  Settings file is valid JSON");
                    return 0;
                }
                catch (Exception ex)
                {
                    AnsiConsole.MarkupLine($"[red]FAIL[/]  Settings file is invalid: {Markup.Escape(ex.Message)}");
                    AnsiConsole.MarkupLine($"        Fix: Delete {Markup.Escape(ArmadaSettings.DefaultSettingsPath)} and run any command to regenerate.");
                    return 1;
                }
            }
            else
            {
                Warn("No settings file (will be auto-created on first use)");
                return 0;
            }
        }

        private int CheckGit()
        {
            if (RuntimeDetectionService.IsCommandAvailable("git"))
            {
                AnsiConsole.MarkupLine("[green]PASS[/]  git is available");
                return 0;
            }
            else
            {
                AnsiConsole.MarkupLine("[red]FAIL[/]  git is not available on PATH");
                AnsiConsole.MarkupLine("        Fix: Install git from https://git-scm.com/");
                return 1;
            }
        }

        private int CheckRuntimes()
        {
            List<AgentRuntimeEnum> runtimes = RuntimeDetectionService.DetectAllRuntimes();
            if (runtimes.Count > 0)
            {
                foreach (AgentRuntimeEnum rt in runtimes)
                {
                    AnsiConsole.MarkupLine($"[green]PASS[/]  {rt} runtime available");
                }
                return 0;
            }
            else
            {
                AnsiConsole.MarkupLine("[red]FAIL[/]  No agent runtimes found on PATH");
                AnsiConsole.MarkupLine($"        Fix: {RuntimeDetectionService.GetInstallHint(AgentRuntimeEnum.ClaudeCode)}");
                return 1;
            }
        }

        private async Task<int> CheckDatabaseAsync()
        {
            ArmadaSettings settings = GetSettings();
            if (settings.Database.Type == DatabaseTypeEnum.Sqlite)
            {
                string dbPath = settings.DatabasePath;
                if (File.Exists(dbPath))
                {
                    AnsiConsole.MarkupLine("[green]PASS[/]  Database file exists");
                    return 0;
                }

                Warn("Database not yet created (will be initialized on first use)");
                return 0;
            }

            // A server database is queried, so PASS means it answered rather than that it is configured.
            DatabaseSettings database = settings.Database;
            string target = database.Type + " database at " + database.Hostname + ":" + database.EffectivePort + " / " + database.DatabaseName;
            string? failure = await ProbeServerDatabaseAsync(database, _DatabaseProbeTimeout).ConfigureAwait(false);
            if (failure == null)
            {
                AnsiConsole.MarkupLine("[green]PASS[/]  " + Markup.Escape(target) + " answered a query");
                return 0;
            }

            AnsiConsole.MarkupLine("[red]FAIL[/]  " + Markup.Escape(target) + " did not answer: " + Markup.Escape(failure));
            AnsiConsole.MarkupLine("        Fix: check the database host, port, credentials and that the server is running.");
            return 1;
        }

        private async Task<int> CheckAdmiralAsync()
        {
            try
            {
                bool healthy = await GetApiClient().HealthCheckAsync().ConfigureAwait(false);
                if (healthy)
                {
                    AnsiConsole.MarkupLine("[green]PASS[/]  Admiral server is running");
                    return 0;
                }
            }
            catch { }

            Warn("Admiral server is not running (will auto-start on first command)");
            return 0;
        }

        private async Task<int> CheckStalledCaptainsAsync()
        {
            try
            {
                EnumerationResult<Captain>? captainResult = await GetAsync<EnumerationResult<Captain>>("/api/v1/captains").ConfigureAwait(false);
                List<Captain>? captains = captainResult?.Objects;
                if (captains == null) return 0;

                List<Captain> stalled = captains.FindAll(c => c.State == CaptainStateEnum.Stalled);
                if (stalled.Count > 0)
                {
                    AnsiConsole.MarkupLine($"[red]FAIL[/]  {stalled.Count} stalled captain(s)");
                    foreach (Captain c in stalled)
                    {
                        AnsiConsole.MarkupLine($"        - {Markup.Escape(c.Name)} ({Markup.Escape(c.Id)})");
                    }
                    AnsiConsole.MarkupLine("        Fix: [green]armada captain stop <name>[/] to recall, or check agent logs with [green]armada log <name>[/].");
                    return 1;
                }
                else if (captains.Count > 0)
                {
                    AnsiConsole.MarkupLine("[green]PASS[/]  No stalled captains");
                }
            }
            catch { }

            return 0;
        }

        private async Task<int> CheckFailedMissionsAsync()
        {
            try
            {
                EnumerationResult<Mission>? missionResult = await GetAsync<EnumerationResult<Mission>>("/api/v1/missions?status=Failed").ConfigureAwait(false);
                List<Mission>? missions = missionResult?.Objects;
                if (missions != null && missions.Count > 0)
                {
                    Warn($"{missions.Count} failed mission(s)");
                    foreach (Mission m in missions)
                    {
                        AnsiConsole.MarkupLine($"        - {Markup.Escape(m.Title)} ({Markup.Escape(m.Id)})");
                    }
                    AnsiConsole.MarkupLine("        Fix: [green]armada mission retry <id>[/] to retry.");
                    return 0; // Warning, not failure
                }
            }
            catch { }

            return 0;
        }

        #endregion
    }
}
