namespace Armada.Runtimes
{
    /// <summary>
    /// Outcome of an Ollama model warm-up request.
    /// </summary>
    public sealed class OllamaWarmupResult
    {
        #region Public-Members

        /// <summary>Whether a load request was sent.</summary>
        public bool Attempted { get; set; } = false;

        /// <summary>Whether the server answered the load request with a success status.</summary>
        public bool Succeeded { get; set; } = false;

        /// <summary>HTTP status of the load request, when one came back.</summary>
        public int? HttpStatusCode { get; set; } = null;

        /// <summary>Why the warm-up was skipped or failed; null on success.</summary>
        public string? Reason { get; set; } = null;

        /// <summary>Time the load request took, in milliseconds.</summary>
        public long ElapsedMs { get; set; } = 0;

        #endregion
    }
}
