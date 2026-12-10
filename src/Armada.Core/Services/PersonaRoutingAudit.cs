namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using Armada.Core.Models;
    using Armada.Core.Settings;

    /// <summary>
    /// Finds Smart Routing persona entries that no existing captain can satisfy: a persona route whose account
    /// lists no captain that may serve the persona and runs one of the route's models, and a persona model-list
    /// entry that <see cref="PersonaModelListHealth"/> reports dead. Dispatch passes over such an entry without
    /// a word, so a typo in an account or model name, or a deleted captain, quietly turns a route off. Reporting
    /// never refuses a save or a dispatch.
    /// </summary>
    public static class PersonaRoutingAudit
    {
        #region Public-Members

        /// <summary>Persona key that applies a route to every persona with no route of its own.</summary>
        public const string WildcardPersona = "*";

        #endregion

        #region Public-Methods

        /// <summary>
        /// Describe every persona route and every persona model-list entry that matches no captain.
        /// </summary>
        /// <param name="tiers">Model tier settings, which carry the persona capability floors. May be null.</param>
        /// <param name="policy">Smart Routing settings.</param>
        /// <param name="captains">Captains to match against.</param>
        /// <returns>One line per unmatched entry, routes first, for example "Worker route 2 (Account acct_x, Models m1)".</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="policy"/> or <paramref name="captains"/> is null.</exception>
        public static List<string> FindUnmatched(ModelTierSettings? tiers, UsageRoutingSettings policy, IReadOnlyList<Captain> captains)
        {
            if (policy == null) throw new ArgumentNullException(nameof(policy));
            if (captains == null) throw new ArgumentNullException(nameof(captains));

            List<string> unmatched = FindUnmatchedRoutes(tiers, policy, captains);
            if (tiers != null)
            {
                foreach (DeadPersonaModelEntry entry in PersonaModelListHealth.FindDead(tiers, policy, captains))
                    unmatched.Add(entry.Persona + " " + entry.List + " model list (Model " + entry.Model + ")");
            }

            return unmatched;
        }

        /// <summary>
        /// Describe every persona route that admits no captain which may serve the persona.
        /// </summary>
        /// <param name="tiers">Model tier settings, which carry the persona capability floors. May be null.</param>
        /// <param name="policy">Smart Routing settings.</param>
        /// <param name="captains">Captains to match against.</param>
        /// <returns>One line per unmatched route, ordered by persona name then route position.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="policy"/> or <paramref name="captains"/> is null.</exception>
        public static List<string> FindUnmatchedRoutes(ModelTierSettings? tiers, UsageRoutingSettings policy, IReadOnlyList<Captain> captains)
        {
            if (policy == null) throw new ArgumentNullException(nameof(policy));
            if (captains == null) throw new ArgumentNullException(nameof(captains));

            List<string> unmatched = new List<string>();
            if (policy.PersonaRoutes == null) return unmatched;

            foreach (KeyValuePair<string, List<UsageRouteSettings>> pair in policy.PersonaRoutes.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (pair.Value == null) continue;
                for (int i = 0; i < pair.Value.Count; i++)
                {
                    UsageRouteSettings route = pair.Value[i];
                    if (route == null) continue;
                    List<UsageRouteSettings> single = new List<UsageRouteSettings> { route };
                    bool matched = captains.Any(captain => captain != null
                        && MayServe(tiers, pair.Key, captain)
                        && UsageRoutingService.RoutesAdmit(policy, single, captain));
                    if (!matched) unmatched.Add(pair.Key + " route " + (i + 1) + " (" + Describe(policy, route) + ")");
                }
            }

            return unmatched;
        }

        #endregion

        #region Private-Methods

        private static bool MayServe(ModelTierSettings? tiers, string persona, Captain captain)
        {
            // A wildcard route applies to every persona, so any captain it admits keeps it live.
            if (String.Equals(persona, WildcardPersona, StringComparison.Ordinal)) return true;
            return PersonaModelListHealth.IsEligible(tiers!, persona, captain);
        }

        private static string Describe(UsageRoutingSettings policy, UsageRouteSettings route)
        {
            List<string> parts = new List<string>();
            string accountId = String.IsNullOrWhiteSpace(route.AccountId) ? "(none)" : route.AccountId;
            bool accountExists = policy.Accounts != null
                && policy.Accounts.Any(a => a != null && String.Equals(a.Id, route.AccountId, StringComparison.OrdinalIgnoreCase));
            parts.Add("Account " + accountId + (accountExists ? String.Empty : " is not configured"));
            if (route.Models != null && route.Models.Count > 0) parts.Add("Models " + String.Join(", ", route.Models));
            return String.Join(", ", parts);
        }

        #endregion
    }
}
