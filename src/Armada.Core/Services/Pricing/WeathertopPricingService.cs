namespace Armada.Core.Services.Pricing
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Models;
    using Armada.Core.Settings;
    using SyslogLogging;

    /// <summary>
    /// Keeps the Weathertop rate catalog and prices token usage locally as an API-equivalent estimate. Off unless
    /// <see cref="WeathertopSettings.Enabled"/> is true; while off nothing is fetched and every estimate is unpriced.
    /// While on, a background loop fetches the public rate list (GET only) every
    /// <see cref="WeathertopSettings.RefreshIntervalMinutes"/> and keeps the last good catalog when a refresh fails. Per-model
    /// rate history (to price records older than a model's current rate) is fetched only when
    /// <see cref="WeathertopSettings.HistoryEnabled"/> is also true, at most a bounded number of models per call, with a
    /// back-off after a failure. No usage is ever sent to Weathertop. Thread safe.
    /// </summary>
    public class WeathertopPricingService : IDisposable
    {
        #region Public-Members

        /// <summary>
        /// Whether pricing is enabled.
        /// </summary>
        public bool Enabled => _Settings.Enabled;

        /// <summary>
        /// The live settings object this service reads.
        /// </summary>
        public WeathertopSettings Settings => _Settings;

        /// <summary>
        /// Most models whose history one <see cref="PrepareAsync"/> call fetches.
        /// </summary>
        public const int MaximumHistoryFetchesPerPrepare = 25;

        #endregion

        #region Private-Members

        private const string _Header = "[WeathertopPricingService] ";
        private const int _HistoryParallelism = 4;
        private static readonly TimeSpan _FailureRetry = TimeSpan.FromMinutes(5);

        private readonly WeathertopSettings _Settings;
        private readonly LoggingModule _Logging;
        private readonly HttpMessageHandler? _Handler;
        private readonly object _Lock = new object();
        private readonly SemaphoreSlim _Wake = new SemaphoreSlim(0, 1);
        private readonly SemaphoreSlim _RefreshGate = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _Stop = new CancellationTokenSource();
        private readonly ConcurrentDictionary<string, List<PricingRateVersion>> _History = new ConcurrentDictionary<string, List<PricingRateVersion>>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, DateTime> _HistoryFailures = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        private PricingCatalog? _Catalog = null;
        private string? _AppliedBaseUrl = null;
        private DateTime? _LastAttemptUtc = null;
        private string? _LastError = null;
        private DateTime _NextRefreshUtc = DateTime.MinValue;
        private Task? _Loop = null;
        private long _Generation = 0;
        private bool _Disposed = false;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate. Nothing is fetched until <see cref="Start"/> or <see cref="RefreshNowAsync"/> runs while enabled.
        /// </summary>
        /// <param name="settings">Live Weathertop settings (ArmadaSettings.Weathertop).</param>
        /// <param name="logging">Logging module.</param>
        /// <param name="handler">Optional HTTP message handler (tests use a stub); null uses the default handler.</param>
        /// <exception cref="ArgumentNullException">settings or logging is null.</exception>
        public WeathertopPricingService(WeathertopSettings settings, LoggingModule logging, HttpMessageHandler? handler = null)
        {
            _Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _Logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _Handler = handler;
            _AppliedBaseUrl = settings.Enabled ? settings.BaseUrl : null;
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Start the background refresh loop. It fetches only while enabled. Safe to call more than once.
        /// </summary>
        public void Start()
        {
            lock (_Lock)
            {
                if (_Disposed || _Loop != null) return;
                _Loop = Task.Run(() => LoopAsync(_Stop.Token));
            }
        }

        /// <summary>
        /// Apply changed settings: disabling clears the cache, a new base URL refetches, a new interval reschedules.
        /// </summary>
        public void Reconfigure()
        {
            lock (_Lock)
            {
                if (!_Settings.Enabled)
                {
                    if (_AppliedBaseUrl != null) _Logging.Info(_Header + "Weathertop pricing disabled; rate cache cleared");
                    ClearLocked();
                    _AppliedBaseUrl = null;
                }
                else if (!String.Equals(_AppliedBaseUrl, _Settings.BaseUrl, StringComparison.Ordinal))
                {
                    _Logging.Info(_Header + "Weathertop pricing enabled with " + _Settings.BaseUrl);
                    ClearLocked();
                    _AppliedBaseUrl = _Settings.BaseUrl;
                    _NextRefreshUtc = DateTime.MinValue;
                }
                else
                {
                    if (!_Settings.HistoryEnabled)
                    {
                        _History.Clear();
                        _HistoryFailures.Clear();
                    }

                    if (_LastAttemptUtc.HasValue) _NextRefreshUtc = _LastAttemptUtc.Value.AddMinutes(_Settings.RefreshIntervalMinutes);
                }
            }

            WakeLoop();
        }

        /// <summary>
        /// Refresh the rate list now when enabled, and return the status. Does nothing while disabled.
        /// </summary>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The status after the refresh.</returns>
        public async Task<UsagePricingStatus> RefreshNowAsync(CancellationToken token = default)
        {
            if (_Settings.Enabled) await RefreshAsync(token).ConfigureAwait(false);
            return Status();
        }

        /// <summary>
        /// The catalog status.
        /// </summary>
        /// <returns>The status; while disabled only the settings fields are set.</returns>
        public UsagePricingStatus Status()
        {
            lock (_Lock)
            {
                UsagePricingStatus status = new UsagePricingStatus();
                status.Enabled = _Settings.Enabled;
                status.HistoryEnabled = _Settings.HistoryEnabled;
                status.BaseUrl = _Settings.BaseUrl;
                status.RefreshIntervalMinutes = _Settings.RefreshIntervalMinutes;
                status.State = StateLocked();
                if (!_Settings.Enabled) return status;
                status.LastAttemptUtc = _LastAttemptUtc;
                status.LastSuccessUtc = _Catalog?.RetrievedUtc;
                status.LastError = _LastError;
                status.AsOf = _Catalog?.AsOf;
                status.ProviderCount = _Catalog?.Providers.Count ?? 0;
                status.ModelCount = _Catalog?.ModelCount ?? 0;
                status.HistoryModelCount = _History.Count;
                return status;
            }
        }

        /// <summary>
        /// Fetch the rate history of models whose records predate their current rate, so <see cref="Estimate"/> can price
        /// them. Does nothing unless pricing and history are both enabled. Only the matched provider and model ids are
        /// sent, never usage. Failures leave those records unpriced and are retried after a back-off.
        /// </summary>
        /// <param name="records">Records about to be priced.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>A task that completes when the fetches finish.</returns>
        public async Task PrepareAsync(IReadOnlyList<TokenUsageRecord> records, CancellationToken token = default)
        {
            if (!_Settings.Enabled || !_Settings.HistoryEnabled || records == null || records.Count == 0) return;
            PricingCatalog? catalog;
            string baseUrl;
            long generation;
            lock (_Lock)
            {
                catalog = _Catalog;
                baseUrl = _Settings.BaseUrl;
                generation = _Generation;
            }

            if (catalog == null) return;

            Dictionary<string, PricingModelEntry> needed = new Dictionary<string, PricingModelEntry>(StringComparer.OrdinalIgnoreCase);
            DateTime now = DateTime.UtcNow;
            foreach (TokenUsageRecord record in records)
            {
                if (record == null) continue;
                string? provider = PricingProviderResolver.Resolve(record.Runtime, record.Model, catalog.Providers);
                if (provider == null) continue;
                PricingModelEntry? entry = catalog.Find(provider, record.Model, out PricingModelMatch? _);
                if (entry == null || entry.Current.Covers(record.CreatedUtc)) continue;
                string key = HistoryKey(entry);
                if (_History.ContainsKey(key) || needed.ContainsKey(key)) continue;
                if (_HistoryFailures.TryGetValue(key, out DateTime failedUtc) && now - failedUtc < _FailureRetry) continue;
                needed[key] = entry;
                if (needed.Count >= MaximumHistoryFetchesPerPrepare) break;
            }

            if (needed.Count == 0) return;

            using (CancellationTokenSource bounded = CancellationTokenSource.CreateLinkedTokenSource(token, _Stop.Token))
            using (WeathertopClient client = new WeathertopClient(baseUrl, _Settings.RequestTimeoutSeconds, _Handler))
            using (SemaphoreSlim parallel = new SemaphoreSlim(_HistoryParallelism, _HistoryParallelism))
            {
                bounded.CancelAfter(TimeSpan.FromSeconds(_Settings.RequestTimeoutSeconds * 2));
                List<Task> fetches = new List<Task>();
                foreach (KeyValuePair<string, PricingModelEntry> pair in needed)
                    fetches.Add(FetchHistoryAsync(client, parallel, pair.Key, pair.Value, generation, bounded.Token));
                await Task.WhenAll(fetches).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Price one record as an API-equivalent estimate with the rate in effect on its day.
        /// </summary>
        /// <param name="record">The record.</param>
        /// <returns>The estimate, or the reason it is unpriced.</returns>
        /// <exception cref="ArgumentNullException">The record is null.</exception>
        public RecordCostEstimate Estimate(TokenUsageRecord record)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));
            RecordCostEstimate estimate = new RecordCostEstimate();

            PricingCatalog? catalog;
            bool enabled;
            lock (_Lock)
            {
                enabled = _Settings.Enabled;
                catalog = enabled ? _Catalog : null;
            }

            if (!enabled)
            {
                estimate.UnpricedReason = "PricingDisabled";
                return estimate;
            }

            if (catalog == null)
            {
                estimate.UnpricedReason = "CatalogUnavailable";
                return estimate;
            }

            string? provider = PricingProviderResolver.Resolve(record.Runtime, record.Model, catalog.Providers);
            estimate.Provider = provider;
            if (provider == null)
            {
                estimate.UnpricedReason = "UnknownProvider";
                return estimate;
            }

            PricingModelEntry? entry = catalog.Find(provider, record.Model, out PricingModelMatch? match);
            if (entry == null)
            {
                estimate.UnpricedReason = "UnknownModel";
                return estimate;
            }

            estimate.MatchedModel = entry.Model;
            estimate.Rule = match?.Rule;
            PricingRateVersion? version = SelectVersion(entry, record.CreatedUtc);
            if (version == null)
            {
                estimate.UnpricedReason = _Settings.HistoryEnabled ? "NoRateForDate" : "HistoryDisabled";
                return estimate;
            }

            TokenBuckets buckets = TokenBuckets.From(record);
            decimal? cost = TokenCostCalculator.Calculate(buckets.Uncached, buckets.CacheRead, buckets.CacheWrite, buckets.Output, version, out string? reason);
            estimate.EstimatedCost = cost;
            estimate.UnpricedReason = reason;
            return estimate;
        }

        /// <summary>
        /// Build the API-equivalent cost estimate of a set of records. While pricing is disabled every cost is null and
        /// every record is unpriced with reason PricingDisabled. Call <see cref="PrepareAsync"/> first to price records
        /// older than a model's current rate when history is enabled.
        /// </summary>
        /// <param name="records">The records.</param>
        /// <param name="fromUtc">Window start, or null.</param>
        /// <param name="toUtc">Window end, or null.</param>
        /// <returns>The estimate.</returns>
        public UsageCostEstimateResult BuildEstimate(IEnumerable<TokenUsageRecord> records, DateTime? fromUtc, DateTime? toUtc)
        {
            UsageCostEstimateResult result = new UsageCostEstimateResult();
            result.Pricing = Status();
            result.FromUtc = fromUtc;
            result.ToUtc = toUtc;

            Dictionary<string, UsageCostModelLine> lines = new Dictionary<string, UsageCostModelLine>(StringComparer.Ordinal);
            decimal total = 0m;
            foreach (TokenUsageRecord record in records ?? Enumerable.Empty<TokenUsageRecord>())
            {
                if (record == null) continue;
                result.RecordCount++;
                RecordCostEstimate estimate = Estimate(record);
                string runtime = record.Runtime ?? String.Empty;
                string key = runtime + "\n" + record.Model;
                if (!lines.TryGetValue(key, out UsageCostModelLine? line))
                {
                    line = new UsageCostModelLine { Runtime = runtime, Model = record.Model };
                    lines[key] = line;
                }

                TokenBuckets buckets = TokenBuckets.From(record);
                line.RecordCount++;
                line.UncachedInputTokens += buckets.Uncached;
                line.CacheReadInputTokens += buckets.CacheRead;
                line.CacheWriteInputTokens += buckets.CacheWrite;
                line.OutputTokens += buckets.Output;
                line.Provider ??= estimate.Provider;
                line.MatchedModel ??= estimate.MatchedModel;
                if (line.MatchRule == null && estimate.Rule.HasValue) line.MatchRule = estimate.Rule.Value.ToString();

                if (estimate.EstimatedCost.HasValue)
                {
                    result.PricedRecordCount++;
                    line.EstimatedCost = (line.EstimatedCost ?? 0m) + estimate.EstimatedCost.Value;
                    total += estimate.EstimatedCost.Value;
                }
                else
                {
                    result.UnpricedRecordCount++;
                    line.UnpricedRecordCount++;
                    string reason = estimate.UnpricedReason ?? "Unpriced";
                    line.UnpricedReason ??= reason;
                    result.UnpricedReasons.TryGetValue(reason, out int count);
                    result.UnpricedReasons[reason] = count + 1;
                }
            }

            result.EstimatedCost = result.PricedRecordCount > 0 ? total : null;
            result.Partial = result.PricedRecordCount > 0 && result.UnpricedRecordCount > 0;
            result.ByModel = lines.Values
                .OrderByDescending(l => l.EstimatedCost ?? -1m)
                .ThenByDescending(l => l.RecordCount)
                .ThenBy(l => l.Model, StringComparer.Ordinal)
                .ToList();
            return result;
        }

        /// <summary>
        /// Replace the catalog directly (tests and offline seeding). Clears fetched history.
        /// </summary>
        /// <param name="catalog">The catalog, or null to clear it.</param>
        public void SetCatalog(PricingCatalog? catalog)
        {
            lock (_Lock)
            {
                ClearLocked();
                _Catalog = catalog;
                if (catalog != null) _AppliedBaseUrl = _Settings.BaseUrl;
            }
        }

        /// <summary>
        /// Stop the refresh loop and release resources.
        /// </summary>
        public void Dispose()
        {
            Task? loop;
            lock (_Lock)
            {
                if (_Disposed) return;
                _Disposed = true;
                loop = _Loop;
            }

            try { _Stop.Cancel(); } catch (ObjectDisposedException) { }
            try { loop?.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
            _Stop.Dispose();
            _Wake.Dispose();
            _RefreshGate.Dispose();
        }

        #endregion

        #region Private-Methods

        private async Task LoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                TimeSpan wait = Timeout.InfiniteTimeSpan;
                try
                {
                    bool due;
                    lock (_Lock) due = _Settings.Enabled && DateTime.UtcNow >= _NextRefreshUtc;
                    if (due) await RefreshAsync(token).ConfigureAwait(false);
                    lock (_Lock)
                    {
                        if (_Settings.Enabled)
                        {
                            TimeSpan untilNext = _NextRefreshUtc - DateTime.UtcNow;
                            wait = untilNext < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : untilNext;
                        }
                    }

                    await _Wake.WaitAsync(wait, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "refresh loop error: " + ex.Message);
                    try { await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                }
            }
        }

        private async Task RefreshAsync(CancellationToken token)
        {
            await _RefreshGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                string baseUrl;
                long generation;
                lock (_Lock)
                {
                    if (!_Settings.Enabled) return;
                    baseUrl = _Settings.BaseUrl;
                    generation = _Generation;
                    _AppliedBaseUrl = baseUrl;
                }

                DateTime attemptUtc = DateTime.UtcNow;
                try
                {
                    WeathertopRateCardList rates;
                    using (WeathertopClient client = new WeathertopClient(baseUrl, _Settings.RequestTimeoutSeconds, _Handler))
                        rates = await client.GetRatesAsync(token).ConfigureAwait(false);
                    PricingCatalog catalog = PricingCatalog.FromRates(rates, DateTime.UtcNow);
                    lock (_Lock)
                    {
                        if (generation != _Generation || !_Settings.Enabled) return;
                        _Catalog = catalog;
                        _LastAttemptUtc = attemptUtc;
                        _LastError = null;
                        _NextRefreshUtc = attemptUtc.AddMinutes(_Settings.RefreshIntervalMinutes);
                    }

                    _Logging.Debug(_Header + "rate cards refreshed from " + baseUrl + ": " + catalog.ModelCount + " models, " + catalog.Providers.Count + " providers");
                }
                catch (WeathertopRequestException ex)
                {
                    lock (_Lock)
                    {
                        if (generation != _Generation || !_Settings.Enabled) return;
                        _LastAttemptUtc = attemptUtc;
                        _LastError = ex.Message;
                        TimeSpan retry = TimeSpan.FromMinutes(Math.Min(_Settings.RefreshIntervalMinutes, _FailureRetry.TotalMinutes));
                        _NextRefreshUtc = attemptUtc.Add(retry);
                    }

                    _Logging.Warn(_Header + "rate card refresh failed; keeping the last good rates: " + ex.Message);
                }
            }
            finally
            {
                _RefreshGate.Release();
            }
        }

        private async Task FetchHistoryAsync(WeathertopClient client, SemaphoreSlim parallel, string key, PricingModelEntry entry, long generation, CancellationToken token)
        {
            try
            {
                await parallel.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                WeathertopModelHistory history = await client.GetHistoryAsync(entry.Provider, entry.Model, token).ConfigureAwait(false);
                List<PricingRateVersion> versions = history.Versions.Where(v => v != null).Select(PricingRateVersion.FromWeathertop).ToList();
                lock (_Lock)
                {
                    if (generation != _Generation || !_Settings.Enabled || !_Settings.HistoryEnabled) return;
                    _History[key] = versions;
                    _HistoryFailures.TryRemove(key, out DateTime _);
                }
            }
            catch (WeathertopRequestException ex)
            {
                _HistoryFailures[key] = DateTime.UtcNow;
                _Logging.Debug(_Header + "rate history unavailable for " + key + ": " + ex.Message);
            }
            catch (OperationCanceledException)
            {
                _HistoryFailures[key] = DateTime.UtcNow;
            }
            finally
            {
                parallel.Release();
            }
        }

        private PricingRateVersion? SelectVersion(PricingModelEntry entry, DateTime createdUtc)
        {
            if (entry.Current.Covers(createdUtc)) return entry.Current;
            if (!_Settings.HistoryEnabled) return null;
            if (!_History.TryGetValue(HistoryKey(entry), out List<PricingRateVersion>? versions)) return null;
            for (int i = versions.Count - 1; i >= 0; i--)
                if (versions[i].Covers(createdUtc)) return versions[i];
            return null;
        }

        private static string HistoryKey(PricingModelEntry entry)
        {
            return entry.Provider + "/" + entry.Model;
        }

        private string StateLocked()
        {
            if (!_Settings.Enabled) return "Disabled";
            if (_Catalog == null) return _LastError == null ? "Pending" : "Error";
            return _LastError == null ? "Ready" : "Stale";
        }

        private void ClearLocked()
        {
            _Generation++;
            _Catalog = null;
            _LastError = null;
            _LastAttemptUtc = null;
            _History.Clear();
            _HistoryFailures.Clear();
        }

        private void WakeLoop()
        {
            try
            {
                if (_Wake.CurrentCount == 0) _Wake.Release();
            }
            catch (SemaphoreFullException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        #endregion

        #region Private-Types

        /// <summary>
        /// The four priced token buckets of a record. A record with separate input buckets uses them; a legacy record
        /// counts its cached tokens as cache reads inside its input.
        /// </summary>
        private sealed class TokenBuckets
        {
            public long Uncached { get; set; }

            public long CacheRead { get; set; }

            public long CacheWrite { get; set; }

            public long Output { get; set; }

            public static TokenBuckets From(TokenUsageRecord record)
            {
                TokenBuckets buckets = new TokenBuckets();
                buckets.Output = Math.Max(0, record.OutputTokens);
                if (record.UncachedInputTokens.HasValue || record.CacheReadInputTokens.HasValue || record.CacheWriteInputTokens.HasValue)
                {
                    buckets.Uncached = Math.Max(0, record.UncachedInputTokens ?? 0);
                    buckets.CacheRead = Math.Max(0, record.CacheReadInputTokens ?? 0);
                    buckets.CacheWrite = Math.Max(0, record.CacheWriteInputTokens ?? 0);
                    return buckets;
                }

                long input = Math.Max(0, record.InputTokens);
                long cached = Math.Min(input, Math.Max(0, record.CachedTokens));
                buckets.Uncached = input - cached;
                buckets.CacheRead = cached;
                return buckets;
            }
        }

        #endregion
    }
}
