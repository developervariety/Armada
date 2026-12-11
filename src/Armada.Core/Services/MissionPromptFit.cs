namespace Armada.Core.Services
{
    using System;
    using Armada.Core.Models;

    /// <summary>
    /// Whether a captain's served context window can hold a mission's prompt, from hard facts only. The prompt is the
    /// parts the brief never trims (the mission description and the persona's output contract) plus
    /// <see cref="FixedAllowanceTokens"/> for the role, rules and progress signals, estimated at
    /// <see cref="CharactersPerToken"/>. The prompt must fit in <see cref="UsablePercent"/> of the window, leaving the
    /// rest for tool output and the reply. An unknown window always fits, so a captain whose endpoint reports none keeps
    /// today's eligibility.
    /// </summary>
    public static class MissionPromptFit
    {
        #region Public-Members

        /// <summary>
        /// Tokens allowed for the untrimmed role, rules and progress signals.
        /// </summary>
        public const long FixedAllowanceTokens = 2048;

        /// <summary>
        /// Share of the served window the prompt may use, in percent.
        /// </summary>
        public const int UsablePercent = 75;

        /// <summary>
        /// Characters per token the estimate uses.
        /// </summary>
        public const double CharactersPerToken = 3.2;

        #endregion

        #region Public-Methods

        /// <summary>
        /// Estimated tokens of text at <see cref="CharactersPerToken"/>.
        /// </summary>
        /// <param name="text">Text, or null.</param>
        /// <returns>Tokens.</returns>
        public static long EstimateTokens(string? text)
        {
            if (String.IsNullOrEmpty(text)) return 0;
            return (long)Math.Ceiling(text.Length / CharactersPerToken);
        }

        /// <summary>
        /// Estimated tokens of a mission's untrimmed prompt parts.
        /// </summary>
        /// <param name="mission">Mission.</param>
        /// <returns>Tokens.</returns>
        public static long EstimatePromptTokens(Mission mission)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            return EstimateTokens(mission.Description)
                + EstimateTokens(MissionPromptBuilder.GetPersonaOutputContract(mission.Persona, mission.Mode))
                + FixedAllowanceTokens;
        }

        /// <summary>
        /// Why a served window cannot hold the mission's prompt, or null when it can or the window is unknown.
        /// </summary>
        /// <param name="mission">Mission.</param>
        /// <param name="servedContextTokens">Served window in tokens, or null when unknown.</param>
        /// <returns>A short reason, or null.</returns>
        public static string? IneligibilityReason(Mission mission, int? servedContextTokens)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (!servedContextTokens.HasValue || servedContextTokens.Value <= 0) return null;
            long needed = EstimatePromptTokens(mission);
            long usable = (long)servedContextTokens.Value * UsablePercent / 100;
            if (needed <= usable) return null;
            return "served context " + servedContextTokens.Value + " tokens cannot hold the prompt (about " + needed
                + " tokens with the description and output contract; " + usable + " usable)";
        }

        /// <summary>
        /// Whether a served window holds the mission's prompt. An unknown window holds it.
        /// </summary>
        /// <param name="mission">Mission.</param>
        /// <param name="servedContextTokens">Served window in tokens, or null when unknown.</param>
        /// <returns>True when the prompt fits.</returns>
        public static bool Fits(Mission mission, int? servedContextTokens)
        {
            return IneligibilityReason(mission, servedContextTokens) == null;
        }

        #endregion
    }
}
