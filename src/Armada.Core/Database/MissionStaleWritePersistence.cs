namespace Armada.Core.Database
{
    using System;
    using System.Data.Common;
    using Armada.Core.Models;

    /// <summary>
    /// Compare-and-swap predicate for checked mission saves: the stored row must still carry the
    /// update stamp the writer read. Any write in between moves the stamp, so the save is refused.
    /// </summary>
    internal static class MissionStaleWritePersistence
    {
        #region Internal-Members

        /// <summary>Predicate appended to the mission UPDATE WHERE clause.</summary>
        internal const string UnchangedSql = "last_update_utc=@cas_stamp";

        #endregion

        #region Internal-Methods

        /// <summary>Bind the raw stored update stamp of the loaded mission.</summary>
        internal static void Bind(DbCommand command, Mission mission)
        {
            if (mission.AutomaticWorkPermissionWriteStamp == null)
                throw new ArgumentException("A mission read from the database is required for a checked save.", nameof(mission));
            DbParameter stamp = command.CreateParameter();
            stamp.ParameterName = "@cas_stamp";
            stamp.Value = mission.AutomaticWorkPermissionWriteStamp;
            command.Parameters.Add(stamp);
        }

        #endregion
    }
}
