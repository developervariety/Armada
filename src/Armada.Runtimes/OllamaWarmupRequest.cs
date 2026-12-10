namespace Armada.Runtimes
{
    using System;
    using System.Text.Json.Serialization;

    /// <summary>
    /// Body of the Ollama generate request that loads a model without generating text.
    /// </summary>
    public sealed class OllamaWarmupRequest
    {
        #region Public-Members

        /// <summary>Model to load.</summary>
        [JsonPropertyName("model")]
        public string Model { get; set; } = String.Empty;

        /// <summary>How long Ollama keeps the model loaded after the request, for example "30m".</summary>
        [JsonPropertyName("keep_alive")]
        public string KeepAlive { get; set; } = OllamaModelWarmup.DefaultKeepAlive;

        #endregion
    }
}
