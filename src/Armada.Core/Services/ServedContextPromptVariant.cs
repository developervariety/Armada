namespace Armada.Core.Services
{
    using System;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Chooses the persona prompt variant from the context window a captain's endpoint serves. An operator persona
    /// override that chooses a variant or names a prompt template always wins. Without one, a window at or below the
    /// Compact threshold renders the Compact prompt, a window at or below the Lean threshold renders the Lean prompt,
    /// and a larger or unknown window keeps the full prompt. A persona with no shorter body still renders its full
    /// prompt, because the variant body lookup falls back.
    /// </summary>
    public static class ServedContextPromptVariant
    {
        #region Public-Methods

        /// <summary>
        /// The variant a served window selects, ignoring any operator override.
        /// </summary>
        /// <param name="servedContextTokens">Served window in tokens, or null when unknown.</param>
        /// <param name="compactMaxContextTokens">Largest window that selects Compact; 0 turns Compact off.</param>
        /// <param name="leanMaxContextTokens">Largest window that selects Lean; 0 turns Lean off.</param>
        /// <returns>The variant.</returns>
        public static PersonaPromptVariantEnum ForServedContext(int? servedContextTokens, int compactMaxContextTokens, int leanMaxContextTokens)
        {
            if (!servedContextTokens.HasValue || servedContextTokens.Value <= 0) return PersonaPromptVariantEnum.Current;
            if (compactMaxContextTokens > 0 && servedContextTokens.Value <= compactMaxContextTokens) return PersonaPromptVariantEnum.Compact;
            if (leanMaxContextTokens > 0 && servedContextTokens.Value <= leanMaxContextTokens) return PersonaPromptVariantEnum.Lean;
            return PersonaPromptVariantEnum.Current;
        }

        /// <summary>
        /// Whether an operator persona override decides the prompt body itself: it is enabled and either chooses a
        /// shorter variant or names a prompt template.
        /// </summary>
        /// <param name="personaOverride">Operator override, or null.</param>
        /// <returns>True when the override wins over the served-context choice.</returns>
        public static bool OperatorChooses(PersonaOverride? personaOverride)
        {
            if (personaOverride == null || !personaOverride.Enabled) return false;
            return personaOverride.PromptVariant != PersonaPromptVariantEnum.Current
                || !String.IsNullOrWhiteSpace(personaOverride.PromptTemplateName);
        }

        /// <summary>
        /// The override a mission renders with: the operator's own when it decides the body, otherwise the operator's
        /// override (or a new one for the persona) carrying the served-context variant. Returns the operator's
        /// override unchanged when the served context selects the full prompt.
        /// </summary>
        /// <param name="persona">Mission persona.</param>
        /// <param name="personaOverride">Operator override, or null.</param>
        /// <param name="servedContextTokens">Served window in tokens, or null when unknown.</param>
        /// <param name="compactMaxContextTokens">Largest window that selects Compact.</param>
        /// <param name="leanMaxContextTokens">Largest window that selects Lean.</param>
        /// <returns>The override to render with, or null.</returns>
        public static PersonaOverride? Apply(
            string? persona,
            PersonaOverride? personaOverride,
            int? servedContextTokens,
            int compactMaxContextTokens,
            int leanMaxContextTokens)
        {
            if (OperatorChooses(personaOverride)) return personaOverride;
            PersonaPromptVariantEnum variant = ForServedContext(servedContextTokens, compactMaxContextTokens, leanMaxContextTokens);
            if (variant == PersonaPromptVariantEnum.Current) return personaOverride;
            if (String.IsNullOrWhiteSpace(persona)) return personaOverride;

            PersonaOverride applied = new PersonaOverride
            {
                PersonaName = personaOverride != null && personaOverride.Enabled ? personaOverride.PersonaName : persona!,
                AdditionalInstructions = personaOverride != null && personaOverride.Enabled ? personaOverride.AdditionalInstructions : null,
                PromptVariant = variant,
                Enabled = true
            };
            return applied;
        }

        #endregion
    }
}
