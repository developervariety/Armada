namespace Armada.Core.Settings
{
    using System;

    /// <summary>
    /// Weathertop rate cards for the optional API-equivalent cost of token usage. Off by default. When on, the Admiral
    /// fetches the public rate cards with GET requests only and computes every cost locally: no usage, model list or
    /// account data is ever sent to Weathertop. Per-model rate history is a separate opt-in
    /// (<see cref="HistoryEnabled"/>), because a history request names a model the server used. Every computed cost is
    /// an API-equivalent estimate at public pay-as-you-go rates, never the amount a subscription was billed.
    /// </summary>
    public class WeathertopSettings
    {
        #region Public-Members

        /// <summary>
        /// Default base URL of the public Weathertop instance.
        /// </summary>
        public const string DefaultBaseUrl = "https://weathertop.info";

        /// <summary>
        /// Smallest refresh interval, in minutes.
        /// </summary>
        public const int MinimumRefreshIntervalMinutes = 5;

        /// <summary>
        /// Largest refresh interval, in minutes (one week).
        /// </summary>
        public const int MaximumRefreshIntervalMinutes = 10080;

        /// <summary>
        /// Smallest request timeout, in seconds.
        /// </summary>
        public const int MinimumRequestTimeoutSeconds = 1;

        /// <summary>
        /// Largest request timeout, in seconds.
        /// </summary>
        public const int MaximumRequestTimeoutSeconds = 120;

        /// <summary>
        /// Whether API-equivalent cost estimates are computed. Default false: nothing is fetched and every cost is null.
        /// </summary>
        public bool Enabled { get; set; } = false;

        /// <summary>
        /// Whether per-model rate history is fetched to price records from before a model's current rate took effect.
        /// Default false: such records stay unpriced (HistoryDisabled), and the only request is the public rate list.
        /// Applies only while <see cref="Enabled"/> is true.
        /// </summary>
        public bool HistoryEnabled { get; set; } = false;

        /// <summary>
        /// Weathertop base URL: an absolute http or https URL without a query. Blank restores <see cref="DefaultBaseUrl"/>.
        /// </summary>
        /// <exception cref="ArgumentException">The value is not an absolute http or https URL, or has a query or fragment.</exception>
        public string BaseUrl
        {
            get => _BaseUrl;
            set => _BaseUrl = NormalizeBaseUrl(value);
        }

        /// <summary>
        /// Minutes between rate card refreshes. Default 60, clamped to 5..10080.
        /// </summary>
        public int RefreshIntervalMinutes
        {
            get => _RefreshIntervalMinutes;
            set => _RefreshIntervalMinutes = Math.Clamp(value, MinimumRefreshIntervalMinutes, MaximumRefreshIntervalMinutes);
        }

        /// <summary>
        /// Timeout of one Weathertop request, in seconds. Default 15, clamped to 1..120.
        /// </summary>
        public int RequestTimeoutSeconds
        {
            get => _RequestTimeoutSeconds;
            set => _RequestTimeoutSeconds = Math.Clamp(value, MinimumRequestTimeoutSeconds, MaximumRequestTimeoutSeconds);
        }

        #endregion

        #region Private-Members

        private string _BaseUrl = DefaultBaseUrl;
        private int _RefreshIntervalMinutes = 60;
        private int _RequestTimeoutSeconds = 15;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate with defaults: disabled, public base URL, hourly refresh, 15-second timeout, no history.
        /// </summary>
        public WeathertopSettings()
        {
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Copy every value from another instance.
        /// </summary>
        /// <param name="source">Source settings.</param>
        /// <exception cref="ArgumentNullException">The source is null.</exception>
        public void CopyFrom(WeathertopSettings source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            Enabled = source.Enabled;
            HistoryEnabled = source.HistoryEnabled;
            BaseUrl = source.BaseUrl;
            RefreshIntervalMinutes = source.RefreshIntervalMinutes;
            RequestTimeoutSeconds = source.RequestTimeoutSeconds;
        }

        /// <summary>
        /// Validate and normalize a base URL: trimmed, trailing slashes removed, absolute http or https, no query or
        /// fragment. Blank returns <see cref="DefaultBaseUrl"/>.
        /// </summary>
        /// <param name="value">Candidate URL.</param>
        /// <returns>The normalized URL.</returns>
        /// <exception cref="ArgumentException">The value is not a valid base URL.</exception>
        public static string NormalizeBaseUrl(string? value)
        {
            if (String.IsNullOrWhiteSpace(value)) return DefaultBaseUrl;
            string trimmed = value.Trim().TrimEnd('/');
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || String.IsNullOrEmpty(uri.Host)
                || !String.IsNullOrEmpty(uri.Query)
                || !String.IsNullOrEmpty(uri.Fragment)
                || !String.IsNullOrEmpty(uri.UserInfo))
            {
                throw new ArgumentException("Weathertop BaseUrl must be an absolute http or https URL without a query.", nameof(BaseUrl));
            }

            return trimmed;
        }

        #endregion
    }
}
