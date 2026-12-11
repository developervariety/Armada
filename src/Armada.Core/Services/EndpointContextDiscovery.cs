namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Net.Http;
    using System.Text;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using System.Text.RegularExpressions;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Reads the context window a model server runs a model with, and resolves the window a run uses. Ollama
    /// reports the Modelfile's <c>num_ctx</c> in <c>POST /api/show</c>; vLLM and other OpenAI-compatible servers
    /// that report it give <c>max_model_len</c> in <c>GET /v1/models</c>. A model's trained maximum is never used,
    /// because a server does not serve it unless asked, and compacting against it would let the conversation overflow
    /// the window the server really runs. A window the operator configures on the endpoint always wins.
    /// </summary>
    public static class EndpointContextDiscovery
    {
        #region Public-Members

        /// <summary>
        /// Source label for the num_ctx parameter in Ollama's POST /api/show.
        /// </summary>
        public const string OllamaShowSource = "ollama /api/show num_ctx";

        /// <summary>
        /// Source label for max_model_len in an OpenAI-compatible GET /v1/models.
        /// </summary>
        public const string ModelListSource = "/v1/models max_model_len";

        /// <summary>
        /// Longest a discovery request waits for the server.
        /// </summary>
        public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

        #endregion

        #region Private-Members

        private static readonly Regex _NumCtx = new Regex(@"^\s*num_ctx\s+(\d+)\s*$",
            RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        #endregion

        #region Public-Methods

        /// <summary>
        /// Whether discovery applies to an endpoint: an inference endpoint on Ollama or an OpenAI-compatible server.
        /// </summary>
        /// <param name="endpoint">Endpoint.</param>
        /// <returns>True when the provider can report the window it serves.</returns>
        public static bool Applies(ModelEndpoint endpoint)
        {
            if (endpoint == null) throw new ArgumentNullException(nameof(endpoint));
            if (endpoint.Kind != ModelEndpointKindEnum.Inference) return false;
            return endpoint.Provider == ModelProviderEnum.Ollama || endpoint.Provider == ModelProviderEnum.OpenAICompatible;
        }

        /// <summary>
        /// The window a run uses: the configured value, else the discovered one, else null (unknown).
        /// </summary>
        /// <param name="endpoint">Endpoint, or null.</param>
        /// <returns>Window in tokens, or null.</returns>
        public static int? WindowOf(ModelEndpoint? endpoint)
        {
            if (endpoint == null) return null;
            if (endpoint.ContextLength.HasValue) return endpoint.ContextLength;
            return IsAcceptable(endpoint.DiscoveredContextLength) ? endpoint.DiscoveredContextLength : null;
        }

        /// <summary>
        /// Read the window the endpoint's server runs its model with. Never throws for a server, network or parse
        /// failure: the result then carries the reason.
        /// </summary>
        /// <param name="endpoint">Endpoint.</param>
        /// <param name="client">HTTP client to send through, or null to build one from the endpoint (with its credential).</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The result.</returns>
        public static async Task<EndpointContextDiscoveryResult> DiscoverAsync(ModelEndpoint endpoint, HttpClient? client = null, CancellationToken token = default)
        {
            if (endpoint == null) throw new ArgumentNullException(nameof(endpoint));
            EndpointContextDiscoveryResult result = new EndpointContextDiscoveryResult();
            if (!Applies(endpoint))
            {
                result.Reason = "The " + endpoint.Provider + " " + endpoint.Kind + " endpoint does not report the context window it serves.";
                return result;
            }

            string? model = String.IsNullOrWhiteSpace(endpoint.Model) ? null : endpoint.Model.Trim();
            HttpClient? owned = null;
            try
            {
                if (client == null)
                {
                    owned = ModelEndpointClientFactory.CreateHttpClient(endpoint);
                    client = owned;
                }

                using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    timeout.CancelAfter(RequestTimeout);
                    if (endpoint.Provider == ModelProviderEnum.OpenAICompatible)
                    {
                        string? modelsUrl = ModelListUrl(endpoint.BaseUrl);
                        if (modelsUrl == null) return Reason(result, "The endpoint's base URL is not an http or https URL.");
                        string? body = await SendAsync(client, HttpMethod.Get, modelsUrl, null, timeout.Token).ConfigureAwait(false);
                        return Found(result, FindMaxModelLen(body, model), ModelListSource)
                            ?? Reason(result, "The server's /v1/models does not report max_model_len for " + (model ?? "the model") + ".");
                    }

                    if (model == null) return Reason(result, "The endpoint names no model to look up.");
                    string? root = OllamaRootOf(endpoint.BaseUrl);
                    if (root == null) return Reason(result, "The endpoint's base URL is not an http or https URL.");
                    string request = JsonSerializer.Serialize(new OllamaShowRequestDto { Model = model });
                    string? show = await SendAsync(client, HttpMethod.Post, root + "/api/show", request, timeout.Token).ConfigureAwait(false);
                    return Found(result, ParseShowNumCtx(show), OllamaShowSource)
                        ?? Reason(result, "Ollama's Modelfile for " + model + " sets no num_ctx; the server default applies.");
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return Reason(result, "The model server did not answer within " + (int)RequestTimeout.TotalSeconds + " s.");
            }
            catch (HttpRequestException ex)
            {
                return Reason(result, "The model server could not be reached (" + ex.GetType().Name + ").");
            }
            catch (InvalidOperationException ex)
            {
                return Reason(result, "Context discovery could not run: " + ex.Message);
            }
            catch (ArgumentException ex)
            {
                return Reason(result, "Context discovery could not run: " + ex.Message);
            }
            finally
            {
                owned?.Dispose();
            }
        }

        /// <summary>
        /// The num_ctx parameter in an Ollama /api/show body, or null.
        /// </summary>
        /// <param name="body">Response body.</param>
        /// <returns>The window, or null when absent or out of range.</returns>
        public static int? ParseShowNumCtx(string? body)
        {
            if (String.IsNullOrWhiteSpace(body)) return null;
            OllamaShowResponseDto? show;
            try
            {
                show = JsonSerializer.Deserialize<OllamaShowResponseDto>(body);
            }
            catch (JsonException)
            {
                return null;
            }

            if (show == null || String.IsNullOrWhiteSpace(show.Parameters)) return null;
            Match match = _NumCtx.Match(show.Parameters);
            if (!match.Success) return null;
            if (!Int32.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int value)) return null;
            return IsAcceptable(value) ? value : null;
        }

        /// <summary>
        /// A model's max_model_len in an OpenAI-compatible /v1/models body, or null.
        /// </summary>
        /// <param name="body">Response body.</param>
        /// <param name="model">Model, or null for the only listed model.</param>
        /// <returns>The window, or null when absent or out of range.</returns>
        public static int? FindMaxModelLen(string? body, string? model)
        {
            if (String.IsNullOrWhiteSpace(body)) return null;
            ModelListResponseDto? list;
            try
            {
                list = JsonSerializer.Deserialize<ModelListResponseDto>(body);
            }
            catch (JsonException)
            {
                return null;
            }

            if (list?.Data == null || list.Data.Count == 0) return null;
            int? value = null;
            if (String.IsNullOrWhiteSpace(model))
            {
                if (list.Data.Count == 1) value = list.Data[0]?.MaxModelLen;
            }
            else
            {
                foreach (ModelListEntryDto? entry in list.Data)
                {
                    if (entry != null && String.Equals(entry.Id?.Trim(), model.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        value = entry.MaxModelLen;
                        break;
                    }
                }
            }

            return IsAcceptable(value) ? value : null;
        }

        #endregion

        #region Private-Methods

        private static bool IsAcceptable(int? value)
        {
            return value.HasValue && value.Value >= ModelEndpoint.MinContextLength && value.Value <= ModelEndpoint.MaxContextLength;
        }

        private static EndpointContextDiscoveryResult? Found(EndpointContextDiscoveryResult result, int? value, string source)
        {
            if (!IsAcceptable(value)) return null;
            result.ContextLength = value;
            result.Source = source;
            result.Reason = null;
            return result;
        }

        private static EndpointContextDiscoveryResult Reason(EndpointContextDiscoveryResult result, string reason)
        {
            result.ContextLength = null;
            result.Source = null;
            result.Reason = reason;
            return result;
        }

        private static string? ModelListUrl(string? baseUrl)
        {
            if (String.IsNullOrWhiteSpace(baseUrl)) return null;
            string root = baseUrl.Trim().TrimEnd('/');
            if (!Uri.TryCreate(root, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return null;
            return root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? root + "/models" : root + "/v1/models";
        }

        private static string? OllamaRootOf(string? baseUrl)
        {
            if (String.IsNullOrWhiteSpace(baseUrl)) return null;
            string root = baseUrl.Trim().TrimEnd('/');
            if (!Uri.TryCreate(root, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return null;
            if (root.EndsWith("/api", StringComparison.OrdinalIgnoreCase)) root = root.Substring(0, root.Length - 4);
            else if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) root = root.Substring(0, root.Length - 3);
            return root;
        }

        private static async Task<string?> SendAsync(HttpClient client, HttpMethod method, string url, string? json, CancellationToken token)
        {
            const int maximumBytes = 65536;
            using (HttpRequestMessage request = new HttpRequestMessage(method, url))
            {
                if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                using (HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode) return null;
                    using (Stream stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                    using (MemoryStream buffer = new MemoryStream())
                    {
                        byte[] chunk = new byte[8192];
                        while (true)
                        {
                            int read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), token).ConfigureAwait(false);
                            if (read == 0) break;
                            if (buffer.Length + read > maximumBytes) return null;
                            buffer.Write(chunk, 0, read);
                        }

                        try
                        {
                            return new UTF8Encoding(false, true).GetString(buffer.ToArray());
                        }
                        catch (DecoderFallbackException)
                        {
                            return null;
                        }
                    }
                }
            }
        }

        #endregion

        #region Private-Classes

        private sealed class OllamaShowRequestDto
        {
            [JsonPropertyName("model")]
            public string Model { get; set; } = String.Empty;
        }

        private sealed class OllamaShowResponseDto
        {
            [JsonPropertyName("parameters")]
            public string? Parameters { get; set; } = null;
        }

        private sealed class ModelListResponseDto
        {
            [JsonPropertyName("data")]
            public List<ModelListEntryDto?>? Data { get; set; } = null;
        }

        private sealed class ModelListEntryDto
        {
            [JsonPropertyName("id")]
            public string? Id { get; set; } = null;

            [JsonPropertyName("max_model_len")]
            public int? MaxModelLen { get; set; } = null;
        }

        #endregion
    }
}
