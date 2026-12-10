namespace Armada.Test.Unit.TestHelpers
{
    using System;
    using System.Collections.Generic;
    using Armada.Core.Services;

    /// <summary>
    /// A crash point injector for tests: records every point reached and, the first time the armed point is reached,
    /// throws <see cref="SimulatedCrashException"/>. Throwing unwinds the flow, which releases in-process locks and
    /// registrations the way a process exit does; a test arms only points with no catch block between them and the
    /// operation's caller, so no recovery code runs that a dead process would not run.
    /// </summary>
    public sealed class CrashPointTestInjector : ICrashPointInjector
    {
        private readonly object _Lock = new object();
        private readonly List<string> _Hits = new List<string>();
        private bool _Fired = false;

        /// <summary>
        /// The armed crash point, or null to only observe.
        /// </summary>
        public string? Armed { get; }

        /// <summary>
        /// True once the armed point has fired.
        /// </summary>
        public bool Fired
        {
            get { lock (_Lock) return _Fired; }
        }

        /// <summary>
        /// Every crash point reached, in order.
        /// </summary>
        public List<string> Hits
        {
            get { lock (_Lock) return new List<string>(_Hits); }
        }

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="armed">The crash point to fire, or null to only observe.</param>
        public CrashPointTestInjector(string? armed)
        {
            Armed = armed;
        }

        /// <summary>
        /// Record the hit and crash when it is the armed point reached for the first time.
        /// </summary>
        /// <param name="name">The crash point name.</param>
        public void OnHit(string name)
        {
            lock (_Lock)
            {
                _Hits.Add(name);
                if (_Fired || !String.Equals(name, Armed, StringComparison.Ordinal)) return;
                _Fired = true;
            }

            throw new SimulatedCrashException(name);
        }
    }
}
