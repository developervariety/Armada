namespace Armada.Core.Services
{
    using System;
    using System.Threading;

    /// <summary>
    /// A held <see cref="SharedCloneLock"/> entry. Disposing it releases the lock; disposing it again does nothing.
    /// Thread safety: Dispose may be called from any thread, any number of times.
    /// </summary>
    public sealed class SharedCloneLockHandle : IDisposable
    {
        #region Private-Members

        private SemaphoreSlim? _Gate;

        #endregion

        #region Constructors-and-Factories

        internal SharedCloneLockHandle(SemaphoreSlim gate)
        {
            _Gate = gate ?? throw new ArgumentNullException(nameof(gate));
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Release the lock.
        /// </summary>
        public void Dispose()
        {
            SemaphoreSlim? gate = Interlocked.Exchange(ref _Gate, null);
            gate?.Release();
        }

        #endregion
    }
}
