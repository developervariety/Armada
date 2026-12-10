namespace Armada.Test.Unit.TestHelpers
{
    using System;

    /// <summary>
    /// Thrown by <see cref="CrashPointTestInjector"/> at its armed crash point, to stand for the Admiral process dying there.
    /// </summary>
    public sealed class SimulatedCrashException : Exception
    {
        /// <summary>
        /// The crash point that fired.
        /// </summary>
        public string CrashPoint { get; }

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="crashPoint">The crash point that fired.</param>
        public SimulatedCrashException(string crashPoint)
            : base("Simulated Admiral crash at " + crashPoint)
        {
            CrashPoint = crashPoint;
        }
    }
}
