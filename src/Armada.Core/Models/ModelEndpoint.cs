namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;
    using System.Text.Json.Serialization;
    using Armada.Core.Enums;

    /// <summary>
    /// A configured external model endpoint (an embedding or inference/completion model behind a provider
    /// API). Armada manages and monitors these: automatic health checks use the base URL, the explicit validate
    /// operation sends a bounded provider-specific model request, and the stored API key is never returned.
    /// </summary>
    public class ModelEndpoint
    {
        #region Public-Members

        /// <summary>
        /// Unique identifier (mep_ prefix).
        /// </summary>
        public string Id
        {
            get => _Id;
            set
            {
                if (String.IsNullOrEmpty(value)) throw new ArgumentNullException(nameof(Id));
                _Id = value;
            }
        }

        /// <summary>
        /// Tenant identifier.
        /// </summary>
        public string? TenantId { get; set; } = null;

        /// <summary>
        /// Owning user identifier.
        /// </summary>
        public string? UserId { get; set; } = null;

        /// <summary>
        /// Human-facing endpoint name.
        /// </summary>
        public string Name
        {
            get => _Name;
            set
            {
                if (String.IsNullOrWhiteSpace(value)) throw new ArgumentNullException(nameof(Name));
                _Name = value.Trim();
            }
        }

        /// <summary>
        /// Whether this endpoint serves embeddings or inference (chat/completion). Selects the runtime request
        /// contract; the explicit validation operation checks the provider response shape and model output.
        /// </summary>
        public ModelEndpointKindEnum Kind { get; set; } = ModelEndpointKindEnum.Inference;

        /// <summary>
        /// Ownership scope: a tenant-wide endpoint is visible to everyone in the tenant but editable only by
        /// tenant/global admins; a user-specific endpoint is owned by <see cref="UserId"/>. Defaults to
        /// tenant-wide (existing rows and admin-created rows); regular users create user-specific endpoints.
        /// </summary>
        public ScopeEnum Scope { get; set; } = ScopeEnum.TenantWide;

        /// <summary>
        /// The provider/wire-format the endpoint speaks.
        /// </summary>
        public ModelProviderEnum Provider { get; set; } = ModelProviderEnum.OpenAI;

        /// <summary>
        /// Base URL of the endpoint (scheme + host [+ port], no trailing path required).
        /// </summary>
        public string BaseUrl
        {
            get => _BaseUrl;
            set => _BaseUrl = (value ?? String.Empty).Trim();
        }

        /// <summary>
        /// The model identifier to request (e.g. "text-embedding-3-small", "gpt-4o-mini", "voyage-3.5").
        /// </summary>
        public string? Model { get; set; } = null;

        /// <summary>
        /// Optional expected embedding dimensionality (embedding endpoints). Validation compares the returned
        /// vector with this value; providers keep their own request contract and are not forced to emit this
        /// size. Clamped to non-negative.
        /// </summary>
        public int Dimensionality
        {
            get => _Dimensionality;
            set => _Dimensionality = value < 0 ? 0 : value;
        }

        /// <summary>
        /// Per-request timeout in milliseconds. Clamped to [1000, 600000]; defaults to 120000.
        /// </summary>
        public int TimeoutMs
        {
            get => _TimeoutMs;
            set => _TimeoutMs = value < 1000 ? 1000 : (value > 600000 ? 600000 : value);
        }

        /// <summary>
        /// Whether the endpoint is enabled for use and monitoring. New endpoints are disabled until an
        /// operator explicitly enables them, so startup health loops never call an unreviewed provider.
        /// </summary>
        public bool Enabled { get; set; } = false;

        /// <summary>
        /// API key/credential for the endpoint. Accepted on create/update, stored, and used for calls, but
        /// never serialized in read responses.
        /// </summary>
        [JsonIgnore]
        public string? ApiKey
        {
            get => _ApiKey;
            set
            {
                _ApiKey = value;
                _HasApiKey = null;
            }
        }

        /// <summary>
        /// Whether an API key is configured for this endpoint. Serialized in read responses; the key itself
        /// is not.
        /// </summary>
        [JsonInclude]
        public bool HasApiKey
        {
            get => _HasApiKey ?? !String.IsNullOrWhiteSpace(ApiKey);
            private set => _HasApiKey = value;
        }

        /// <summary>
        /// Write-only JSON input for the API key. Lets create/update supply the key without Armada ever
        /// returning it.
        /// </summary>
        [JsonPropertyName("apiKey")]
        public string? ApiKeyInput
        {
            set
            {
                ApiKeySpecified = true;
                ApiKey = value;
            }
        }

        /// <summary>
        /// Whether the API key was explicitly supplied during JSON deserialization.
        /// </summary>
        [JsonIgnore]
        public bool ApiKeySpecified { get; private set; } = false;

        /// <summary>
        /// Options applied when a mission or Ask turn launches on this endpoint. Omitted on create or
        /// update leaves the stored options unchanged. A stored null reads as the defaults.
        /// </summary>
        public EndpointLaunchOptions LaunchOptions
        {
            get => _LaunchOptions;
            set
            {
                LaunchOptionsSpecified = true;
                _LaunchOptions = value ?? new EndpointLaunchOptions();
            }
        }

        /// <summary>
        /// Whether launch options were explicitly supplied during JSON deserialization.
        /// </summary>
        [JsonIgnore]
        public bool LaunchOptionsSpecified { get; private set; } = false;

        /// <summary>
        /// Replace the stored launch options without marking them as supplied by a request.
        /// </summary>
        /// <param name="options">Options read from storage, or null for the defaults.</param>
        public void LoadLaunchOptions(EndpointLaunchOptions? options)
        {
            _LaunchOptions = options ?? new EndpointLaunchOptions();
            LaunchOptionsSpecified = false;
        }

        /// <summary>
        /// Context window, in tokens, that the operator configures for this endpoint's model. Null means none is
        /// configured, so a run uses <see cref="DiscoveredContextLength"/> when the server reported one. A configured
        /// value always wins over a discovered one. Accepted range: 512 to 2,097,152.
        /// </summary>
        public int? ContextLength
        {
            get => _ContextLength;
            set
            {
                if (value.HasValue && (value.Value < MinContextLength || value.Value > MaxContextLength))
                    throw new ArgumentOutOfRangeException(nameof(ContextLength), "Context length must be between " + MinContextLength + " and " + MaxContextLength + " tokens.");
                _ContextLength = value;
                ContextLengthSpecified = true;
            }
        }

        /// <summary>
        /// Whether <see cref="ContextLength"/> was explicitly supplied, so an update that omits it keeps the stored
        /// value and an explicit null clears it.
        /// </summary>
        [JsonIgnore]
        public bool ContextLengthSpecified { get; private set; } = false;

        /// <summary>
        /// Replace the stored context length without marking it as supplied by a request.
        /// </summary>
        /// <param name="contextLength">Value read from storage.</param>
        public void LoadContextLength(int? contextLength)
        {
            _ContextLength = contextLength;
            ContextLengthSpecified = false;
        }

        /// <summary>
        /// Context window, in tokens, the endpoint's model server reported the last time the endpoint was validated,
        /// or null when it reported none. Read-only through the API: create and update requests never set it.
        /// </summary>
        public int? DiscoveredContextLength { get; set; } = null;

        /// <summary>
        /// Where <see cref="DiscoveredContextLength"/> was read (for example the Ollama show call or the model list),
        /// or null. Read-only through the API.
        /// </summary>
        public string? DiscoveredContextSource { get; set; } = null;

        /// <summary>
        /// When <see cref="DiscoveredContextLength"/> was read (UTC), or null. Read-only through the API.
        /// </summary>
        public DateTime? DiscoveredContextUtc { get; set; } = null;

        /// <summary>
        /// Smallest accepted context window, in tokens.
        /// </summary>
        public const int MinContextLength = 512;

        /// <summary>
        /// Largest accepted context window, in tokens.
        /// </summary>
        public const int MaxContextLength = 2097152;

        /// <summary>
        /// Result of the most recent health check for this endpoint's base URL.
        /// </summary>
        public EndpointHealthStatusEnum HealthStatus { get; set; } = EndpointHealthStatusEnum.Unknown;

        /// <summary>
        /// When this endpoint's base URL was last health-checked (UTC), or null if never.
        /// </summary>
        public DateTime? LastHealthCheckUtc { get; set; } = null;

        /// <summary>
        /// Human-readable reason the last health check failed, or null when healthy/unknown.
        /// </summary>
        public string? LastHealthError { get; set; } = null;

        /// <summary>
        /// Latency in milliseconds observed by the last successful health check, or null.
        /// </summary>
        public long? LastLatencyMs { get; set; } = null;

        /// <summary>
        /// Rolling series of recent health-check probes (oldest first), capped in size. Drives the
        /// dashboard health-history bar.
        /// </summary>
        public List<ModelEndpointHealthRecord> HealthHistory
        {
            get => _HealthHistory;
            set => _HealthHistory = value ?? new List<ModelEndpointHealthRecord>();
        }

        /// <summary>
        /// Percentage of retained probes that succeeded (0-100). Derived from <see cref="HealthHistory"/>.
        /// </summary>
        [JsonInclude]
        public double UptimePercentage
        {
            get
            {
                if (_HealthHistory.Count == 0) return 0.0;
                int successes = 0;
                foreach (ModelEndpointHealthRecord record in _HealthHistory)
                    if (record.Success) successes++;
                return Math.Round((double)successes / _HealthHistory.Count * 100.0, 2);
            }
        }

        /// <summary>
        /// Number of consecutive successful probes at the tail of the history. Derived.
        /// </summary>
        [JsonInclude]
        public int ConsecutiveSuccesses
        {
            get
            {
                int count = 0;
                for (int i = _HealthHistory.Count - 1; i >= 0; i--)
                {
                    if (!_HealthHistory[i].Success) break;
                    count++;
                }
                return count;
            }
        }

        /// <summary>
        /// Number of consecutive failed probes at the tail of the history. Derived.
        /// </summary>
        [JsonInclude]
        public int ConsecutiveFailures
        {
            get
            {
                int count = 0;
                for (int i = _HealthHistory.Count - 1; i >= 0; i--)
                {
                    if (_HealthHistory[i].Success) break;
                    count++;
                }
                return count;
            }
        }

        /// <summary>
        /// Timestamp of the earliest retained probe, or null when no history exists. Derived.
        /// </summary>
        [JsonInclude]
        public DateTime? FirstHealthCheckUtc
        {
            get => _HealthHistory.Count == 0 ? (DateTime?)null : _HealthHistory[0].TimestampUtc;
        }

        /// <summary>
        /// Timestamp of the most recent successful probe, or null. Derived.
        /// </summary>
        [JsonInclude]
        public DateTime? LastHealthyUtc
        {
            get
            {
                for (int i = _HealthHistory.Count - 1; i >= 0; i--)
                    if (_HealthHistory[i].Success) return _HealthHistory[i].TimestampUtc;
                return null;
            }
        }

        /// <summary>
        /// Timestamp of the most recent failed probe, or null. Derived.
        /// </summary>
        [JsonInclude]
        public DateTime? LastUnhealthyUtc
        {
            get
            {
                for (int i = _HealthHistory.Count - 1; i >= 0; i--)
                    if (!_HealthHistory[i].Success) return _HealthHistory[i].TimestampUtc;
                return null;
            }
        }

        /// <summary>
        /// Creation timestamp in UTC.
        /// </summary>
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Last update timestamp in UTC.
        /// </summary>
        public DateTime LastUpdateUtc { get; set; } = DateTime.UtcNow;


        /// <summary>
        /// Milliseconds a captain served by this endpoint may take before its first output, or null to use the server
        /// setting. A stage, persona or captain value wins over it. Clamped to [1000, 3600000].
        /// </summary>
        public int? FirstResponseTimeoutMs
        {
            get => _FirstResponseTimeoutMs;
            set => _FirstResponseTimeoutMs = StageTimeLimits.ClampFirstResponseTimeoutMs(value);
        }

        #endregion

        #region Private-Members

        private string _Id = Constants.IdGenerator.GenerateKSortable(Constants.ModelEndpointIdPrefix, 24);
        private string _Name = "New Endpoint";
        private string _BaseUrl = String.Empty;
        private string? _ApiKey = null;
        private bool? _HasApiKey = null;
        private int _Dimensionality = 0;
        private int _TimeoutMs = 120000;
        private List<ModelEndpointHealthRecord> _HealthHistory = new List<ModelEndpointHealthRecord>();
        private EndpointLaunchOptions _LaunchOptions = new EndpointLaunchOptions();
        private int? _ContextLength = null;

        private int? _FirstResponseTimeoutMs = null;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        public ModelEndpoint()
        {
        }

        #endregion

        #region Internal-Methods

        /// <summary>
        /// An in-memory copy that carries the given API key. The copy is for building one client; it is never
        /// stored, so a key read from a credential file never reaches the endpoint record.
        /// </summary>
        /// <param name="apiKey">The API key to carry.</param>
        /// <returns>A shallow copy with the key set.</returns>
        internal ModelEndpoint CopyWithApiKey(string apiKey)
        {
            ModelEndpoint copy = (ModelEndpoint)MemberwiseClone();
            copy.ApiKey = apiKey;
            return copy;
        }

        /// <summary>
        /// An in-memory copy with replaced launch options, used for isolated tool-less execution turns without
        /// mutating the stored endpoint record or clearing its persisted launch-options change flag.
        /// </summary>
        /// <param name="launchOptions">Launch options to carry on the copy.</param>
        /// <returns>A shallow copy with the launch options set.</returns>
        public ModelEndpoint CopyWithLaunchOptions(EndpointLaunchOptions launchOptions)
        {
            if (launchOptions == null) throw new ArgumentNullException(nameof(launchOptions));
            ModelEndpoint copy = (ModelEndpoint)MemberwiseClone();
            copy._LaunchOptions = launchOptions.Copy();
            return copy;
        }

        #endregion
    }
}
