namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using Armada.Core.Models;

    /// <summary>
    /// A validated battery pipeline and the captain staffed for each of its personas.
    /// </summary>
    public class BatteryStaffing
    {
        #region Public-Members

        /// <summary>
        /// Pipeline name each task runs under.
        /// </summary>
        public string Pipeline { get; }

        /// <summary>
        /// One captain per persona. The Worker entry names the captain under test.
        /// </summary>
        public List<CaptainAssignmentOverride> Overrides { get; }

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="pipeline">Pipeline name.</param>
        /// <param name="overrides">Captain per persona.</param>
        /// <exception cref="ArgumentNullException">Thrown when an argument is null.</exception>
        public BatteryStaffing(string pipeline, List<CaptainAssignmentOverride> overrides)
        {
            Pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
            Overrides = overrides ?? throw new ArgumentNullException(nameof(overrides));
        }

        #endregion
    }
}
