namespace Armada.Core.Services
{
    /// <summary>
    /// What one <see cref="InterruptedLandingResumer.SweepAsync"/> pass did.
    /// </summary>
    public sealed class InterruptedLandingSweepResult
    {
        #region Public-Members

        /// <summary>
        /// Interrupted landings run again.
        /// </summary>
        public int Resumed { get; set; } = 0;

        /// <summary>
        /// Interrupted landings that used every allowed resume and were marked LandingFailed.
        /// </summary>
        public int Exhausted { get; set; } = 0;

        /// <summary>
        /// WorkProduced missions examined (each needed one or more event reads).
        /// </summary>
        public int Examined { get; set; } = 0;

        #endregion
    }
}
