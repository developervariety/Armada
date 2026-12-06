namespace Armada.Runtimes.Tools
{
    /// <summary>Server-resolved environment attached to a trusted admission permit, never tool-call input.</summary>
    public interface ITrustedCommandEnvironment : IDisposable
    {
        /// <summary>Exact profile environment overrides for the admitted build.</summary>
        IReadOnlyDictionary<string, string> Environment { get; }
    }
}
