namespace Armada.Core.Models
{
    using System;

    /// <summary>
    /// Window and scope of a read-only reliability report.
    /// </summary>
    public sealed class ReliabilityQuery
    {
        #region Public-Members

        /// <summary>Default report window when no start is given.</summary>
        public static readonly TimeSpan DefaultWindow = TimeSpan.FromDays(30);

        /// <summary>Longest report window.</summary>
        public static readonly TimeSpan MaximumWindow = TimeSpan.FromDays(180);

        /// <summary>Most attempt rows read for one report.</summary>
        public const int MaximumRows = 50000;

        /// <summary>Start of the window (inclusive), or null for <see cref="DefaultWindow"/> before the end.</summary>
        public DateTime? FromUtc { get; set; } = null;

        /// <summary>End of the window (exclusive), or null for now.</summary>
        public DateTime? ToUtc { get; set; } = null;

        /// <summary>
        /// Tenant to report. A global administrator may name any tenant or none for all; every other caller is
        /// limited to their own tenant.
        /// </summary>
        public string? TenantId { get; set; } = null;

        /// <summary>Only rows whose model contains this text (case-insensitive), or null for all models.</summary>
        public string? Model { get; set; } = null;

        /// <summary>Only rows of this persona (case-insensitive), or null for all personas.</summary>
        public string? Persona { get; set; } = null;

        /// <summary>Most attempt rows to read, 1 to <see cref="MaximumRows"/>.</summary>
        public int Limit
        {
            get => _Limit;
            set => _Limit = Math.Clamp(value, 1, MaximumRows);
        }

        #endregion

        #region Private-Members

        private int _Limit = MaximumRows;

        #endregion
    }
}
