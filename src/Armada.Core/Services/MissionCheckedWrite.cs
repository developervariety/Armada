namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Database.Interfaces;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Read-change-save for a mission with a compare-and-swap on the stored update stamp. A save that
    /// finds the row changed since the read reads it again, applies the change again and retries once.
    /// A second refusal raises <see cref="MissionStaleWriteException"/>.
    /// </summary>
    public static class MissionCheckedWrite
    {
        #region Public-Members

        /// <summary>
        /// Number of saves tried before the refusal is raised.
        /// </summary>
        public const int Attempts = 2;

        #endregion

        #region Public-Methods

        /// <summary>
        /// Apply a change to a mission and save it only while no other writer changed the row.
        /// </summary>
        /// <param name="missions">Mission store.</param>
        /// <param name="loaded">Mission as the caller read it; a copy without a stored stamp is read again first.</param>
        /// <param name="apply">Applies the change to a loaded mission. Returns false to stop without a save.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The saved mission, or null when <paramref name="apply"/> stopped the save.</returns>
        /// <exception cref="KeyNotFoundException">The mission no longer exists.</exception>
        /// <exception cref="MissionStaleWriteException">Both saves found the row changed.</exception>
        public static async Task<Mission?> UpdateAsync(
            IMissionMethods missions,
            Mission loaded,
            Func<Mission, Task<bool>> apply,
            CancellationToken token = default)
        {
            if (missions == null) throw new ArgumentNullException(nameof(missions));
            if (loaded == null) throw new ArgumentNullException(nameof(loaded));
            if (apply == null) throw new ArgumentNullException(nameof(apply));

            Mission? working = loaded.AutomaticWorkPermissionWriteStamp != null
                ? loaded
                : await missions.ReadAsync(loaded.Id, token).ConfigureAwait(false);
            for (int attempt = 1; ; attempt++)
            {
                if (working == null) throw new KeyNotFoundException("Mission " + loaded.Id + " was not found.");
                if (!await apply(working).ConfigureAwait(false)) return null;
                MissionWriteOutcomeEnum outcome = await missions.TryUpdateIfUnchangedAsync(working, token).ConfigureAwait(false);
                if (outcome == MissionWriteOutcomeEnum.Written) return working;
                if (outcome == MissionWriteOutcomeEnum.NotFound) throw new KeyNotFoundException("Mission " + loaded.Id + " was not found.");
                if (attempt >= Attempts) throw new MissionStaleWriteException(loaded.Id);
                working = await missions.ReadAsync(loaded.Id, token).ConfigureAwait(false);
            }
        }

        #endregion
    }
}
