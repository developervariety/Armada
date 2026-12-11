namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Settings;

    /// <summary>
    /// Legacy Routing: the tier captain selector. Selection runs in two layers. Eligibility admits a captain
    /// when its persona lock allows the mission's persona and its Capability tier is at or above the mission's
    /// tier floor (the preferredModel selector, or the persona's minimum tier). Order then ranks the
    /// eligible captains: the lowest admitted tier first, then higher preference rank, then (optionally) an
    /// external-provider captain before a native one, then a captain whose preferred persona matches; among
    /// equal captains a model is chosen at random. Smart Routing orders captains with this same selector and
    /// only filters and groups its order; it never re-ranks it or admits a captain this selector excludes.
    /// </summary>
    public static class LegacyCaptainSelector
    {
        #region Public-Members

        /// <summary>Layer name for a captain the persona lock or tier floor excludes.</summary>
        public const string LayerEligibility = "eligibility";

        /// <summary>The captain's persona lock does not allow the mission's persona.</summary>
        public const string ReasonPersonaNotAllowed = "persona_not_allowed";

        /// <summary>The captain's tier is below the mission's tier floor.</summary>
        public const string ReasonBelowTierFloor = "below_tier_floor";

        /// <summary>The captain is excluded from an independent Challenger round.</summary>
        public const string ReasonChallengerExcluded = "challenger_model_excluded";

        /// <summary>The mission pins a concrete model that another idle captain runs.</summary>
        public const string ReasonModelPinMismatch = "model_pin_mismatch";

        /// <summary>The captain lost a choice it was otherwise equal for on a slower median stage duration.</summary>
        public const string ReasonSlowerStageDuration = "SlowerStageDuration";

        /// <summary>Event recorded when stage speed decided a captain choice.</summary>
        public const string RoutingSpeedEventType = "mission.routing_speed";

        #endregion

        #region Public-Methods

        /// <summary>Read the ranking inputs used by selection for one captain.</summary>
        /// <param name="tiers">Model tier settings.</param>
        /// <param name="mission">Mission whose hint and persona apply.</param>
        /// <param name="captain">Captain to describe.</param>
        /// <returns>The effective ranking inputs, before Smart Routing groups and usage filters.</returns>
        public static CaptainRankingFactors RankingFactors(ModelTierSettings tiers, Mission mission, Captain captain)
        {
            if (tiers == null) throw new ArgumentNullException(nameof(tiers));
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (captain == null) throw new ArgumentNullException(nameof(captain));
            string? dimension = ResolveHintDimension(tiers, mission.CapabilityHint);
            return new CaptainRankingFactors
            {
                Tier = CaptainTierSelector.EffectiveTier(captain),
                CapabilityDimension = dimension,
                CapabilityScore = dimension == null ? null : ScoreOf(tiers, captain.Model, dimension),
                PreferenceRank = captain.PreferenceRank,
                ExternalProviderPreferred = tiers.PreferNonNativeFirst && IsExternalServed(captain),
                PersonaPreferred = PrefersPersona(captain, mission.Persona)
            };
        }

        /// <summary>
        /// Pick one captain from the pool, or null when none satisfies the mission's persona and tier
        /// constraints. The pool is never modified.
        /// </summary>
        /// <param name="tiers">Model tier settings.</param>
        /// <param name="mission">The mission being assigned.</param>
        /// <param name="idleCaptains">The gated, idle candidate pool.</param>
        /// <param name="narrowToLowestTier">True when a requested-captain tier fallback keeps only the lowest tier present.</param>
        /// <param name="randomPick">Returns an index below its argument; used for equal peers.</param>
        /// <returns>The selected captain, or null.</returns>
        public static Captain? Select(ModelTierSettings tiers, Mission mission, List<Captain> idleCaptains, bool narrowToLowestTier, Func<int, int> randomPick)
        {
            return Select(tiers, mission, idleCaptains, narrowToLowestTier, randomPick, null);
        }

        /// <summary>
        /// Pick one captain as <see cref="Select(ModelTierSettings, Mission, List{Captain}, bool, Func{int, int})"/> does,
        /// with stage speed as an ordering key inside a tier. Under <see cref="StageSpeedStrategyEnum.TieBreak"/> speed
        /// decides only between captains equal on every other key that all have figures; under
        /// <see cref="StageSpeedStrategyEnum.Fastest"/> it ranks a tier's captains first, with captains that have no
        /// figures after those that do. Speed never removes a captain, and eligibility, the tier floor, pins and the
        /// retry skip list apply before it. A null or inactive snapshot selects exactly as without one.
        /// </summary>
        /// <param name="tiers">Model tier settings.</param>
        /// <param name="mission">The mission being assigned.</param>
        /// <param name="idleCaptains">The gated, idle candidate pool.</param>
        /// <param name="narrowToLowestTier">True when a requested-captain tier fallback keeps only the lowest tier present.</param>
        /// <param name="randomPick">Returns an index below its argument; used for equal peers.</param>
        /// <param name="speed">Stage speed of the mission's persona, or null.</param>
        /// <returns>The selected captain, or null.</returns>
        public static Captain? Select(ModelTierSettings tiers, Mission mission, List<Captain> idleCaptains, bool narrowToLowestTier, Func<int, int> randomPick, StageSpeedSnapshot? speed)
        {
            if (tiers == null) throw new ArgumentNullException(nameof(tiers));
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (idleCaptains == null) throw new ArgumentNullException(nameof(idleCaptains));
            if (randomPick == null) throw new ArgumentNullException(nameof(randomPick));

            List<Captain> eligible = new List<Captain>();
            foreach (Captain captain in idleCaptains)
            {
                if (captain != null && MissionService.CaptainAllowsPersona(captain, mission.Persona)
                    && !JudgeChallenge.IsCaptainExcluded(mission, captain))
                    eligible.Add(captain);
            }

            string? preferredModel = mission.PreferredModel;
            if (IsConcretePin(preferredModel) && idleCaptains.Any(c => c != null && RunsModel(c, preferredModel!)))
            {
                // An idle captain runs the pinned model: the pin is an explicit choice, honoured ahead of tiers.
                List<CaptainTierEnum> allowedTiers = TierOrderFor(tiers, mission);
                List<Captain> pinned = eligible.Where(c => RunsModel(c, preferredModel!)
                    && allowedTiers.Contains(CaptainTierSelector.EffectiveTier(c))).ToList();
                if (pinned.Count == 0) return null;
                if (narrowToLowestTier) pinned = RequestedCaptainAssignmentRule.NarrowToLowestTier(pinned);
                return PickAvoidingRetrySkips(tiers, mission, pinned, randomPick, speed);
            }

            if (eligible.Count == 0) return null;
            if (narrowToLowestTier) eligible = RequestedCaptainAssignmentRule.NarrowToLowestTier(eligible);

            List<CaptainTierEnum> order = TierOrderFor(tiers, mission);

            // A retry avoids the captains on its skip list while any other admitted captain remains, so it
            // routes away from a degraded provider; it reuses one only when nothing else can take the work.
            foreach (bool allowSkipped in new[] { false, true })
            {
                foreach (CaptainTierEnum tier in order)
                {
                    List<Captain> inTier = eligible
                        .Where(c => CaptainTierSelector.EffectiveTier(c) == tier)
                        .Where(c => allowSkipped || !MissionService.IsCaptainOnRetrySkipList(mission.RetrySkipCaptainIds, c.Id))
                        .ToList();
                    if (inTier.Count > 0) return Pick(tiers, mission, inTier, randomPick, speed);
                }
            }

            return null;
        }

        /// <summary>
        /// Whether the selector would pick the captain were it the only idle captain: its persona lock and
        /// runtime admit the persona, and it runs a concrete pinned model or its tier is in the mission's tier
        /// order (a pin no idle captain runs is a floor at the pinned model's tier). The dispatch preview asks
        /// this per captain so it reports the captains assignment could ever choose.
        /// </summary>
        /// <param name="tiers">Model tier settings.</param>
        /// <param name="mission">The mission being assigned.</param>
        /// <param name="captain">The captain.</param>
        /// <returns>True when the selector admits the captain.</returns>
        public static bool CouldSelect(ModelTierSettings tiers, Mission mission, Captain captain)
        {
            if (captain == null) throw new ArgumentNullException(nameof(captain));
            return Select(tiers, mission, new List<Captain> { captain }, false, _ => 0) != null;
        }

        /// <summary>
        /// The Legacy Routing order of the whole pool: the selector's first pick, then its pick from the
        /// captains left, and so on until it picks none. A captain the selector would never pick (a persona or
        /// tier constraint) is not in the order.
        /// </summary>
        /// <param name="tiers">Model tier settings.</param>
        /// <param name="mission">The mission being assigned.</param>
        /// <param name="idleCaptains">The gated, idle candidate pool.</param>
        /// <param name="narrowToLowestTier">True when a requested-captain tier fallback keeps only the lowest tier present.</param>
        /// <param name="randomPick">Returns an index below its argument; used for equal peers.</param>
        /// <returns>The captains in selection order.</returns>
        public static List<Captain> Order(ModelTierSettings tiers, Mission mission, List<Captain> idleCaptains, bool narrowToLowestTier, Func<int, int> randomPick)
        {
            return Order(tiers, mission, idleCaptains, narrowToLowestTier, randomPick, null);
        }

        /// <summary>
        /// The Legacy Routing order of the whole pool with stage speed as an ordering key; see
        /// <see cref="Select(ModelTierSettings, Mission, List{Captain}, bool, Func{int, int}, StageSpeedSnapshot)"/>.
        /// </summary>
        /// <param name="tiers">Model tier settings.</param>
        /// <param name="mission">The mission being assigned.</param>
        /// <param name="idleCaptains">The gated, idle candidate pool.</param>
        /// <param name="narrowToLowestTier">True when a requested-captain tier fallback keeps only the lowest tier present.</param>
        /// <param name="randomPick">Returns an index below its argument; used for equal peers.</param>
        /// <param name="speed">Stage speed of the mission's persona, or null.</param>
        /// <returns>The captains in selection order.</returns>
        public static List<Captain> Order(ModelTierSettings tiers, Mission mission, List<Captain> idleCaptains, bool narrowToLowestTier, Func<int, int> randomPick, StageSpeedSnapshot? speed)
        {
            if (tiers == null) throw new ArgumentNullException(nameof(tiers));
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (idleCaptains == null) throw new ArgumentNullException(nameof(idleCaptains));
            List<Captain> remaining = new List<Captain>(idleCaptains);
            List<Captain> ordered = new List<Captain>();
            while (remaining.Count > 0)
            {
                Captain? next = Select(tiers, mission, remaining, narrowToLowestTier, randomPick, speed);
                if (next == null) break;
                ordered.Add(next);
                remaining.Remove(next);
            }
            return ordered;
        }

        /// <summary>
        /// Why the eligibility layer excludes each captain it excludes: its persona lock, its tier below the
        /// mission's floor, or a concrete model pin another idle captain satisfies. Captains the layer admits
        /// are absent from the result.
        /// </summary>
        /// <param name="tiers">Model tier settings.</param>
        /// <param name="mission">The mission being assigned.</param>
        /// <param name="idleCaptains">The gated, idle candidate pool.</param>
        /// <returns>Exclusion reason keyed by captain identifier.</returns>
        public static Dictionary<string, string> ExplainExclusions(ModelTierSettings tiers, Mission mission, List<Captain> idleCaptains)
        {
            if (tiers == null) throw new ArgumentNullException(nameof(tiers));
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (idleCaptains == null) throw new ArgumentNullException(nameof(idleCaptains));
            Dictionary<string, string> reasons = new Dictionary<string, string>(StringComparer.Ordinal);
            string? preferredModel = mission.PreferredModel;
            bool pinSatisfied = IsConcretePin(preferredModel) && idleCaptains.Any(c => c != null && RunsModel(c, preferredModel!));
            List<CaptainTierEnum> order = TierOrderFor(tiers, mission);
            foreach (Captain captain in idleCaptains)
            {
                if (captain == null) continue;
                if (JudgeChallenge.IsCaptainExcluded(mission, captain))
                    reasons[captain.Id] = ReasonChallengerExcluded;
                else if (!MissionService.CaptainAllowsPersona(captain, mission.Persona))
                    reasons[captain.Id] = ReasonPersonaNotAllowed;
                else if (pinSatisfied && !RunsModel(captain, preferredModel!))
                    reasons[captain.Id] = ReasonModelPinMismatch;
                else if (!order.Contains(CaptainTierSelector.EffectiveTier(captain)))
                    reasons[captain.Id] = ReasonBelowTierFloor;
            }
            return reasons;
        }

        /// <summary>
        /// The tiers the mission may land on, in the order they are tried: at or above the persona minimum
        /// and preferredModel floor (a tier selector, or the roster tier of a
        /// pinned model no idle captain runs) and every tier above it.
        /// </summary>
        /// <param name="tiers">Model tier settings.</param>
        /// <param name="mission">The mission being assigned.</param>
        /// <returns>The ordered tiers.</returns>
        public static List<CaptainTierEnum> TierOrderFor(ModelTierSettings tiers, Mission mission)
        {
            if (tiers == null) throw new ArgumentNullException(nameof(tiers));
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            CaptainTierEnum? minimumTier = tiers.MinimumTierForPersona(mission.Persona);
            CaptainTierEnum? floor = null;
            string? preferredModel = mission.PreferredModel;
            if (!String.IsNullOrWhiteSpace(preferredModel))
            {
                floor = PreferredModelTierSelector.IsTierSelector(preferredModel)
                    ? PreferredModelTierSelector.FloorOf(preferredModel)
                    : PreferredModelTierSelector.TierOfModel(preferredModel, tiers);
            }
            return PreferredModelTierSelector.TierOrder(floor, minimumTier);
        }

        /// <summary>
        /// Name the captains that lost the choice to <paramref name="chosen"/> on a slower median stage duration: the
        /// candidates of the chosen captain's tier with figures and a slower median that tie with it on every other
        /// key (TieBreak), or every slower or unmeasured candidate of the tier (Fastest). Returns null when speed did
        /// not decide the choice.
        /// </summary>
        /// <param name="tiers">Model tier settings.</param>
        /// <param name="mission">The mission being assigned.</param>
        /// <param name="candidates">Candidates the choice was made from.</param>
        /// <param name="chosen">The chosen captain.</param>
        /// <param name="speed">Stage speed snapshot.</param>
        /// <returns>The explanation, or null.</returns>
        public static StageSpeedExplanation? ExplainSpeed(ModelTierSettings tiers, Mission mission, List<Captain> candidates, Captain? chosen, StageSpeedSnapshot? speed)
        {
            if (tiers == null) throw new ArgumentNullException(nameof(tiers));
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (candidates == null || chosen == null || speed == null || !speed.IsActive) return null;
            if (!speed.TryGetP50(chosen.Id, out long chosenP50)) return null;

            Dictionary<string, string> excluded = ExplainExclusions(tiers, mission, candidates);
            if (excluded.ContainsKey(chosen.Id)) return null;

            CaptainTierEnum tier = CaptainTierSelector.EffectiveTier(chosen);
            bool chosenSkipped = MissionService.IsCaptainOnRetrySkipList(mission.RetrySkipCaptainIds, chosen.Id);
            List<Captain> tierPeers = new List<Captain>();
            foreach (Captain candidate in candidates)
            {
                if (candidate == null) continue;
                if (excluded.ContainsKey(candidate.Id)) continue;
                if (CaptainTierSelector.EffectiveTier(candidate) != tier) continue;
                if (!chosenSkipped && MissionService.IsCaptainOnRetrySkipList(mission.RetrySkipCaptainIds, candidate.Id)) continue;
                tierPeers.Add(candidate);
            }

            List<long> chosenKey = RankKey(tiers, mission, chosen);
            if (speed.Strategy != StageSpeedStrategyEnum.Fastest)
            {
                // Under TieBreak, Pick uses speed only when every equal-ranked peer in the tier has figures.
                foreach (Captain peer in tierPeers)
                {
                    if (Compare(RankKey(tiers, mission, peer), chosenKey) == 0 && !speed.TryGetP50(peer.Id, out _))
                        return null;
                }
            }

            StageSpeedExplanation explanation = new StageSpeedExplanation { ChosenCaptainId = chosen.Id };
            string? runnerUpText = null;
            foreach (Captain other in tierPeers)
            {
                if (other.Id == chosen.Id) continue;
                bool known = speed.TryGetP50(other.Id, out long otherP50);
                if (speed.Strategy == StageSpeedStrategyEnum.Fastest)
                {
                    if (known && otherP50 <= chosenP50) continue;
                }
                else
                {
                    if (!known || otherP50 <= chosenP50 || Compare(RankKey(tiers, mission, other), chosenKey) != 0) continue;
                }

                explanation.SlowerCaptainIds.Add(other.Id);
                if (runnerUpText == null)
                    runnerUpText = other.Id + " (" + (known ? StageTimeBudget.Describe(otherP50) : "no figures") + ")";
            }

            if (explanation.SlowerCaptainIds.Count == 0) return null;
            explanation.Note = "Captain " + chosen.Id + " chosen on stage speed (" + speed.Strategy + "): p50 " + StageTimeBudget.Describe(chosenP50)
                + " for " + (String.IsNullOrWhiteSpace(speed.Persona) ? "this stage" : speed.Persona) + ", ahead of " + runnerUpText
                + (explanation.SlowerCaptainIds.Count > 1 ? " and " + (explanation.SlowerCaptainIds.Count - 1) + " more" : String.Empty) + ".";
            return explanation;
        }

        #endregion

        #region Private-Methods

        private static bool IsConcretePin(string? preferredModel)
        {
            return !String.IsNullOrWhiteSpace(preferredModel) && !PreferredModelTierSelector.IsTierSelector(preferredModel);
        }

        private static bool RunsModel(Captain captain, string model)
        {
            return !String.IsNullOrEmpty(captain.Model) && String.Equals(captain.Model, model, StringComparison.OrdinalIgnoreCase);
        }

        private static Captain PickAvoidingRetrySkips(ModelTierSettings tiers, Mission mission, List<Captain> candidates, Func<int, int> randomPick, StageSpeedSnapshot? speed)
        {
            List<Captain> notSkipped = candidates.Where(c => !MissionService.IsCaptainOnRetrySkipList(mission.RetrySkipCaptainIds, c.Id)).ToList();
            return Pick(tiers, mission, notSkipped.Count > 0 ? notSkipped : candidates, randomPick, speed);
        }

        private static List<long> RankKey(ModelTierSettings tiers, Mission mission, Captain captain)
        {
            CaptainRankingFactors factors = RankingFactors(tiers, mission, captain);
            return new List<long>
            {
                factors.CapabilityScore ?? 0,
                factors.PreferenceRank,
                factors.ExternalProviderPreferred ? 1 : 0,
                factors.PersonaPreferred ? 1 : 0
            };
        }

        // Rank candidates of one tier: capability-hint fit (when the hint maps to a profile dimension), then
        // preference rank, then external-provider service (when preferred), then a matching preferred persona.
        // Under the Fastest speed strategy the median stage duration ranks first (unmeasured captains last); under
        // TieBreak it decides only between captains equal on every other key that all have figures. Captains equal
        // on every key are peers.
        private static Captain Pick(ModelTierSettings tiers, Mission mission, List<Captain> candidates, Func<int, int> randomPick, StageSpeedSnapshot? speed)
        {
            bool speedActive = speed != null && speed.IsActive;
            bool fastest = speedActive && speed!.Strategy == StageSpeedStrategyEnum.Fastest;
            List<Captain> top = new List<Captain>();
            List<long> best = new List<long>();
            foreach (Captain captain in candidates)
            {
                List<long> key = RankKey(tiers, mission, captain);
                if (fastest)
                    key.Insert(0, speed!.TryGetP50(captain.Id, out long p50) ? -p50 : Int64.MinValue);
                int comparison = best.Count == 0 ? 1 : Compare(key, best);
                if (comparison > 0)
                {
                    best = key;
                    top.Clear();
                    top.Add(captain);
                }
                else if (comparison == 0)
                {
                    top.Add(captain);
                }
            }
            if (top.Count == 1) return top[0];

            if (speedActive && !fastest && top.All(c => speed!.TryGetP50(c.Id, out _)))
            {
                long fastestP50 = top.Min(c => speed!.P50ByCaptain[c.Id]);
                top = top.Where(c => speed!.P50ByCaptain[c.Id] == fastestP50).ToList();
                if (top.Count == 1) return top[0];
            }

            // Equal captains are peers by model: a model is chosen at random, so a model that several captains
            // run is not favoured by its captain count; the first of its captains takes the work.
            List<string> models = new List<string>();
            foreach (Captain captain in top)
            {
                string model = captain.Model ?? String.Empty;
                if (!models.Contains(model, StringComparer.OrdinalIgnoreCase)) models.Add(model);
            }
            string chosen = models.Count == 1 ? models[0] : models[randomPick(models.Count)];
            return top.First(c => String.Equals(c.Model ?? String.Empty, chosen, StringComparison.OrdinalIgnoreCase));
        }

        private static int Compare(List<long> left, List<long> right)
        {
            for (int i = 0; i < left.Count; i++)
            {
                if (left[i] != right[i]) return left[i] > right[i] ? 1 : -1;
            }
            return 0;
        }

        private static bool IsExternalServed(Captain captain)
        {
            return captain.Runtime != AgentRuntimeEnum.OpenCode && !String.IsNullOrWhiteSpace(captain.ApiBaseUrl);
        }

        private static bool PrefersPersona(Captain captain, string? persona)
        {
            return !String.IsNullOrEmpty(persona)
                && !String.IsNullOrEmpty(captain.PreferredPersona)
                && String.Equals(captain.PreferredPersona, persona, StringComparison.OrdinalIgnoreCase);
        }

        private static string? ResolveHintDimension(ModelTierSettings tiers, string? capabilityHint)
        {
            string? hint = PreferredModelTierSelector.NormalizeCapabilityHint(capabilityHint);
            if (hint == null) return null;
            foreach (KeyValuePair<string, string> entry in tiers.CapabilityHintDimensionMap)
            {
                if (String.Equals(entry.Key, hint, StringComparison.OrdinalIgnoreCase) && !String.IsNullOrWhiteSpace(entry.Value))
                    return entry.Value;
            }
            return null;
        }

        private static long ScoreOf(ModelTierSettings tiers, string? model, string dimension)
        {
            if (String.IsNullOrEmpty(model)) return -1;
            foreach (KeyValuePair<string, ModelCapabilityProfile> entry in tiers.ModelCapabilityProfiles)
            {
                if (String.Equals(entry.Key, model, StringComparison.OrdinalIgnoreCase))
                    return entry.Value == null ? -1 : entry.Value.GetDimensionScore(dimension);
            }
            return -1;
        }

        #endregion
    }
}
