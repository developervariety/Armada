namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;
    using Armada.Core.Enums;

    /// <summary>
    /// Everything a full native Check execution depends on, without the commit identity. Two executions with
    /// an equal <see cref="Value"/> ran the same command over the same source tree, under the same workflow
    /// profile, with the same sibling commits, environment, execution budget and host platform. A passing
    /// execution may then stand in for a later Check with the same key. A change to any input changes the key.
    /// </summary>
    public class CheckRunReuseKey
    {
        #region Public-Members

        /// <summary>Version of the key layout. A layout change makes earlier keys unmatchable.</summary>
        public const int CurrentVersion = 1;

        /// <summary>Version of the key layout the key was computed with.</summary>
        public int Version { get; set; } = CurrentVersion;

        /// <summary>Tenant that owns the Check.</summary>
        public string TenantId { get; set; } = String.Empty;

        /// <summary>User that owns the Check.</summary>
        public string UserId { get; set; } = String.Empty;

        /// <summary>Vessel the Check runs for.</summary>
        public string VesselId { get; set; } = String.Empty;

        /// <summary>Check type.</summary>
        public CheckRunTypeEnum Type { get; set; } = CheckRunTypeEnum.Build;

        /// <summary>Command as the isolated checkout runs it.</summary>
        public string Command { get; set; } = String.Empty;

        /// <summary>Git tree object of the commit under check. Commits with equal trees hold the same files.</summary>
        public string TreeHash { get; set; } = String.Empty;

        /// <summary>Workflow profile the Check runs under, or empty when none applies.</summary>
        public string WorkflowProfileId { get; set; } = String.Empty;

        /// <summary>Digest of the full workflow profile content, so an edit to the profile changes the key.</summary>
        public string ProfileFingerprint { get; set; } = String.Empty;

        /// <summary>Digest of the command environment.</summary>
        public string EnvironmentFingerprint { get; set; } = String.Empty;

        /// <summary>Execution budget in ticks.</summary>
        public long BudgetTicks { get; set; } = 0;

        /// <summary>True when the budget is shared across the run's commands.</summary>
        public bool SharedBudget { get; set; } = false;

        /// <summary>Repository the isolated checkout is created from.</summary>
        public string RepositorySource { get; set; } = String.Empty;

        /// <summary>Host platform identifier.</summary>
        public string Platform { get; set; } = String.Empty;

        /// <summary>Host runtime description.</summary>
        public string Runtime { get; set; } = String.Empty;

        /// <summary>
        /// Pinned sibling commits as <c>relative-path@commit</c>. Order does not matter: <see cref="Compute"/> sorts them.
        /// </summary>
        public List<string> SiblingShas
        {
            get => _SiblingShas;
            set => _SiblingShas = value ?? new List<string>();
        }

        /// <summary>Digest of every input, set by <see cref="Compute"/>.</summary>
        public string Value { get; set; } = String.Empty;

        #endregion

        #region Private-Members

        private List<string> _SiblingShas = new List<string>();

        #endregion

        #region Public-Methods

        /// <summary>
        /// Format one pinned sibling for <see cref="SiblingShas"/>.
        /// </summary>
        /// <param name="relativePath">Sibling path relative to the vessel checkout.</param>
        /// <param name="commit">Full commit the sibling is pinned at.</param>
        /// <returns>The formatted entry.</returns>
        public static string FormatSibling(string relativePath, string commit)
        {
            string path = (relativePath ?? String.Empty).Trim().Replace('\\', '/').TrimEnd('/');
            return path + "@" + (commit ?? String.Empty).Trim().ToLowerInvariant();
        }

        /// <summary>
        /// Compute the digest of every input. Sibling entries are sorted so the order they were resolved in
        /// does not change the key.
        /// </summary>
        /// <param name="key">Key inputs.</param>
        /// <returns>The lowercase hexadecimal SHA-256 digest.</returns>
        public static string Compute(CheckRunReuseKey key)
        {
            if (key == null) throw new ArgumentNullException(nameof(key));
            List<string> siblings = key.SiblingShas
                .Where(entry => !String.IsNullOrWhiteSpace(entry))
                .Select(entry => entry.Trim())
                .OrderBy(entry => entry, StringComparer.Ordinal)
                .ToList();
            string material = JsonSerializer.Serialize(new
            {
                key.Version, key.TenantId, key.UserId, key.VesselId, Type = key.Type.ToString(),
                Command = (key.Command ?? String.Empty).Trim(), TreeHash = (key.TreeHash ?? String.Empty).Trim().ToLowerInvariant(),
                key.WorkflowProfileId, key.ProfileFingerprint, key.EnvironmentFingerprint,
                key.BudgetTicks, key.SharedBudget, key.RepositorySource, key.Platform, key.Runtime,
                Siblings = siblings
            });
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
        }

        #endregion
    }
}
