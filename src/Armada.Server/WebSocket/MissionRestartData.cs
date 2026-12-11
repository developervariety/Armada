namespace Armada.Server.WebSocket
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Linq;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;

    /// <summary>
    /// Data payload for the restart_mission WebSocket command.
    /// </summary>
    public class MissionRestartData
    {
        /// <summary>
        /// Optional new title. If null or empty, the original title is preserved.
        /// </summary>
        public string? Title { get; set; }

        /// <summary>
        /// Optional new description/instructions. If null or empty, the original description is preserved.
        /// </summary>
        public string? Description { get; set; }

        /// <summary>Explicit one-use exact-owner administrative recovery permit. Omit for ordinary restart.</summary>
        public string? AdministrativeRestartPermitId { get; set; }

        /// <summary>
        /// Optional stage time budget in minutes for the restarted stage; zero or less clears an earlier restart budget.
        /// </summary>
        public int? StageBudgetMinutes { get; set; }

        /// <summary>
        /// Optional captain the restarted mission asks for; an empty string clears the request.
        /// </summary>
        public string? RequestedCaptainId { get; set; }
    }
}
