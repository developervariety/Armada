namespace Armada.Runtimes
{
    using System;
    using System.Diagnostics;
    using System.IO;
    using System.Net.Http;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Loads an Ollama model before the first turn of an API-endpoint run. A cold model can take minutes to load,
    /// and a first chat request that waits for the load can hit a proxy's first-byte timeout. A generate request
    /// with no prompt loads the model and keeps it loaded for <see cref="DefaultKeepAlive"/>. A failed warm-up is
    /// reported and the run continues: the first turn then waits for the load as it would without the warm-up.
    /// </summary>
    public static class OllamaModelWarmup
    {
        #region Public-Members

        /// <summary>How long the model stays loaded after the warm-up.</summary>
        public const string DefaultKeepAlive = "30m";

        /// <summary>Default time the load request may take.</summary>
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

        #endregion

        #region Public-Methods

        /// <summary>
        /// The Ollama server root for an endpoint base URL: the URL without a trailing <c>/api</c> or <c>/v1</c>.
        /// </summary>
        /// <param name="baseUrl">Endpoint base URL.</param>
        /// <returns>Server root without a trailing slash, or null when the URL is not http or https.</returns>
        public static string? OllamaRoot(string? baseUrl)
        {
            if (String.IsNullOrWhiteSpace(baseUrl)) return null;
            if (!Uri.TryCreate(baseUrl!.Trim(), UriKind.Absolute, out Uri? uri)) return null;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
            string root = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            if (root.EndsWith("/api", StringComparison.OrdinalIgnoreCase)) root = root.Substring(0, root.Length - 4);
            else if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) root = root.Substring(0, root.Length - 3);
            return root.TrimEnd('/');
        }

        /// <summary>
        /// Send the load request. The transport must already carry the endpoint credential.
        /// </summary>
        /// <param name="http">HTTP client for the endpoint.</param>
        /// <param name="baseUrl">Endpoint base URL.</param>
        /// <param name="model">Model to load.</param>
        /// <param name="timeout">Time the load request may take.</param>
        /// <param name="token">Cancellation token for the run.</param>
        /// <returns>Outcome; never throws for a server or network failure.</returns>
        public static async Task<OllamaWarmupResult> WarmAsync(HttpClient http, string? baseUrl, string? model, TimeSpan timeout, CancellationToken token = default)
        {
            if (http == null) throw new ArgumentNullException(nameof(http));
            OllamaWarmupResult result = new OllamaWarmupResult();
            string? root = OllamaRoot(baseUrl);
            if (root == null)
            {
                result.Reason = "The endpoint's base URL is not an http or https URL.";
                return result;
            }

            if (String.IsNullOrWhiteSpace(model))
            {
                result.Reason = "The endpoint names no model to load.";
                return result;
            }

            OllamaWarmupRequest body = new OllamaWarmupRequest { Model = model!.Trim() };
            result.Attempted = true;
            Stopwatch watch = Stopwatch.StartNew();
            try
            {
                using (CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(token))
                using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, root + "/api/generate"))
                {
                    limit.CancelAfter(timeout);
                    request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
                    try
                    {
                        using (HttpResponseMessage response = await http.SendAsync(request, limit.Token).ConfigureAwait(false))
                        {
                            result.HttpStatusCode = (int)response.StatusCode;
                            result.Succeeded = response.IsSuccessStatusCode;
                            if (!result.Succeeded)
                            {
                                string text = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
                                result.Reason = "The load request returned HTTP " + result.HttpStatusCode + ": " + Shorten(text);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        result.Reason = "The load request did not finish within " + (int)timeout.TotalSeconds + " seconds.";
                    }
                }
            }
            catch (HttpRequestException ex)
            {
                result.Reason = "The load request failed: " + ex.Message;
            }
            catch (IOException ex)
            {
                result.Reason = "The load request failed: " + ex.Message;
            }
            finally
            {
                watch.Stop();
                result.ElapsedMs = watch.ElapsedMilliseconds;
            }

            return result;
        }

        #endregion

        #region Private-Methods

        private static string Shorten(string? text)
        {
            if (String.IsNullOrWhiteSpace(text)) return "(no body)";
            string flat = text!.Replace("\r", " ").Replace("\n", " ").Trim();
            return flat.Length > 300 ? flat.Substring(0, 297).TrimEnd() + "..." : flat;
        }

        #endregion
    }
}
