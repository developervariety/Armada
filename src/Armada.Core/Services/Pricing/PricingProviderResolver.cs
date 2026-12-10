namespace Armada.Core.Services.Pricing
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// Resolves the Weathertop provider of a token-usage record from its model id and runtime. A model id that names a
    /// local or self-hosted model (an Ollama-style <c>name:tag</c>) is never priced, so local work is never priced at a
    /// cloud provider's rates.
    /// </summary>
    public static class PricingProviderResolver
    {
        #region Private-Members

        private static readonly Dictionary<string, string> _FamilyProviders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "claude", "anthropic" },
            { "gpt", "openai" },
            { "o1", "openai" },
            { "o3", "openai" },
            { "o4", "openai" },
            { "codex", "openai" },
            { "gemini", "google" },
            { "grok", "xai" }
        };

        private static readonly Dictionary<string, string> _RuntimeProviders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "claudecode", "anthropic" },
            { "codex", "openai" },
            { "gemini", "google" },
            { "antigravity", "google" }
        };

        #endregion

        #region Public-Methods

        /// <summary>
        /// Resolve the Weathertop provider: from the model id's family first (claude, gpt, o-series, gemini, grok), then
        /// from the runtime when the model names no known family.
        /// </summary>
        /// <param name="runtime">Recorded runtime, or null.</param>
        /// <param name="model">Recorded model id, or null.</param>
        /// <param name="knownProviders">Providers in the rate catalog.</param>
        /// <returns>The provider id, or null when the record cannot be priced.</returns>
        public static string? Resolve(string? runtime, string? model, ICollection<string> knownProviders)
        {
            if (knownProviders == null || knownProviders.Count == 0) return null;
            if (!String.IsNullOrWhiteSpace(model) && model.Contains(':')) return null;

            string? family = Family(model);
            if (family != null)
            {
                if (_FamilyProviders.TryGetValue(family, out string? fromFamily) && knownProviders.Contains(fromFamily)) return fromFamily;
                return null;
            }

            if (!String.IsNullOrWhiteSpace(runtime))
            {
                string key = runtime.Trim().Replace("-", String.Empty).Replace("_", String.Empty);
                if (_RuntimeProviders.TryGetValue(key, out string? fromRuntime) && knownProviders.Contains(fromRuntime))
                    return fromRuntime;
            }

            return null;
        }

        /// <summary>
        /// The model family a model id names (claude, gpt, o1, o3, o4, codex, gemini, grok), or null. A provider prefix
        /// such as <c>anthropic/</c> is ignored.
        /// </summary>
        /// <param name="model">Model id, or null.</param>
        /// <returns>The family, or null.</returns>
        public static string? Family(string? model)
        {
            if (String.IsNullOrWhiteSpace(model)) return null;
            string value = model.Trim().ToLowerInvariant();
            int slash = value.LastIndexOf('/');
            if (slash >= 0 && slash < value.Length - 1) value = value.Substring(slash + 1);
            foreach (string family in _FamilyProviders.Keys)
            {
                if (String.Equals(value, family, StringComparison.Ordinal)) return family;
                if (value.StartsWith(family + "-", StringComparison.Ordinal) || value.StartsWith(family + ".", StringComparison.Ordinal))
                    return family;
            }

            if (value == "opus" || value == "sonnet" || value == "haiku") return "claude";
            return null;
        }

        #endregion
    }
}
