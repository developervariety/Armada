namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Settings;

    /// <summary>
    /// Smart Routing: the Legacy Routing order, restricted by optional persona routes, filtered by account usage
    /// (Exhausted removed, Low and Reserve demoted), and grouped by the persona's model preference with the
    /// capacity decision choosing the group tried first. It never re-ranks captains inside a group, and it never
    /// admits a captain the Legacy Routing eligibility layer (persona lock and tier floor) excluded. When a persona
    /// names models, the lists are authoritative: a captain whose model is on none of them never takes that
    /// persona's work, and the mission waits with <see cref="ReasonPersonaModelListExcludes"/> instead, while any
    /// listed captain that may serve the persona can take work (a busy one included). When none can, the lists are
    /// dead for the mission and every admitted captain is reachable.
    /// </summary>
    public static class SmartRoutingSelector
    {
        #region Public-Members

        /// <summary>Smart Routing is disabled; the Legacy Routing order stands.</summary>
        public const string ReasonDisabled = "usage_routing_disabled";

        /// <summary>No captain passed the Legacy Routing constraints.</summary>
        public const string ReasonNoLegacyCandidate = "no_legacy_candidate";

        /// <summary>Every candidate was removed by usage or account capacity.</summary>
        public const string ReasonUsageBlocked = "usage_exhausted_or_account_capacity";

        /// <summary>The first candidate keeps its Legacy Routing position.</summary>
        public const string ReasonLegacyOrder = "legacy_order_with_allowance";

        /// <summary>Only demoted (Low or Reserve) candidates remain.</summary>
        public const string ReasonDemotedOnly = "low_allowance_no_normal_fallback";

        /// <summary>Prefix of the reason when a persona model group supplied the captain.</summary>
        public const string ReasonGroupPrefix = "persona_models_";

        /// <summary>
        /// The persona names models and no listed captain can take the mission now; the idle captains whose model
        /// is on none of the lists are not candidates, so the mission waits.
        /// </summary>
        public const string ReasonPersonaModelListExcludes = "persona_model_list_excludes";

        /// <summary>Verdict layer: the persona model lists.</summary>
        public const string LayerPersonaModels = "persona_models";

        /// <summary>Layer name for a captain that lost an otherwise equal choice on stage speed.</summary>
        public const string LayerStageSpeed = "stage_speed";

        #endregion

        #region Public-Methods

        /// <summary>
        /// Order the pool for the mission. When the policy is disabled the result is the Legacy Routing order and
        /// nothing else runs. Never throws for a decision failure.
        /// </summary>
        /// <param name="request">The selection inputs.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The decision; its first candidate is the choice.</returns>
        public static async Task<UsageRoutingDecision> SelectAsync(SmartRoutingRequest request, CancellationToken token = default)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            UsageRoutingDecision decision = new UsageRoutingDecision();
            Mission mission = request.Mission;
            UsageRoutingSettings policy = request.Policy;

            if (!policy.Enabled)
            {
                decision.LegacyOrder = LegacyCaptainSelector.Order(request.Tiers, mission, request.Pool, request.NarrowToLowestTier, request.RandomPick, request.Speed);
                decision.Candidates = new List<Captain>(decision.LegacyOrder);
                decision.Verdicts.AddRange(EligibilityVerdicts(request.Tiers, mission, request.Pool));
                decision.Reason = ReasonDisabled;
                if (decision.Candidates.Count > 0)
                    decision.SpeedExplanation = LegacyCaptainSelector.ExplainSpeed(request.Tiers, mission, decision.Candidates, decision.Candidates[0], request.Speed);
                return decision;
            }

            List<UsageRouteSettings>? routes = UsageRoutingService.FindPersonaRoutes(policy, mission.Persona);
            decision.HasPersonaRoutes = routes != null;
            List<Captain> restricted = new List<Captain>();
            List<SmartRoutingCaptainVerdict> outside = new List<SmartRoutingCaptainVerdict>();
            foreach (Captain captain in request.Pool)
            {
                if (UsageRoutingService.PersonaRoutesAdmit(policy, mission.Persona, captain)) restricted.Add(captain);
                else outside.Add(new SmartRoutingCaptainVerdict { CaptainId = captain.Id, Model = captain.Model, Layer = UsageRoutingService.LayerRoutes, Outcome = UsageRoutingService.OutcomeOutsideRoutes, Reason = UsageRoutingService.ReasonOutsideRoutes });
            }

            decision.LegacyOrder = LegacyCaptainSelector.Order(request.Tiers, mission, restricted, request.NarrowToLowestTier, request.RandomPick, request.Speed);
            List<Captain> kept = new List<Captain>();
            List<Captain> demoted = new List<Captain>();
            foreach (Captain captain in decision.LegacyOrder)
            {
                SmartRoutingCaptainVerdict verdict = request.Usage.ClassifyCaptain(policy, mission, captain, request.BusyCaptainIds, request.NowUtc);
                decision.Verdicts.Add(verdict);
                if (verdict.Outcome == UsageRoutingService.OutcomeKept) kept.Add(captain);
                else if (verdict.Outcome == UsageRoutingService.OutcomeDemoted) demoted.Add(captain);
            }
            decision.Verdicts.AddRange(outside);
            decision.Verdicts.AddRange(EligibilityVerdicts(request.Tiers, mission, restricted));

            // The retry skip list outranks demotion: a retry avoids the captain that just failed while any other
            // usable captain remains, exactly as Legacy Routing does over its own pool.
            List<Captain> usable = kept.Concat(demoted).ToList();
            if (usable.Any(c => !MissionService.IsCaptainOnRetrySkipList(mission.RetrySkipCaptainIds, c.Id)))
            {
                kept = kept.Where(c => !MissionService.IsCaptainOnRetrySkipList(mission.RetrySkipCaptainIds, c.Id)).ToList();
                demoted = demoted.Where(c => !MissionService.IsCaptainOnRetrySkipList(mission.RetrySkipCaptainIds, c.Id)).ToList();
            }
            List<Captain> filtered = kept.Concat(demoted).ToList();
            HashSet<string> cursorApiAvailable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Captain captain in filtered)
            {
                UsageAccountSettings? account = policy.Accounts.FirstOrDefault(a => a != null
                    && a.CaptainIds.Contains(captain.Id, StringComparer.OrdinalIgnoreCase));
                if (account != null && request.Usage.HasAvailableCursorApiPool(account, captain.Model, request.NowUtc))
                    cursorApiAvailable.Add(captain.Id);
            }
            if (cursorApiAvailable.Count > 0)
                filtered = filtered.OrderByDescending(captain => cursorApiAvailable.Contains(captain.Id)).ToList();

            PersonaModelSettings? models = UsageRoutingService.FindPersonaModels(policy, mission.Persona);
            int excludedByLists = 0;
            bool concretePin = !String.IsNullOrEmpty(mission.PreferredModel) && !PreferredModelTierSelector.IsTierSelector(mission.PreferredModel);
            string groupReason = String.Empty;
            if (models != null && !concretePin)
            {
                decision.HasPersonaModels = true;
                CapacityReading reading = request.Capacity != null
                    ? await request.Capacity.ResolveAsync(mission, models, request.WorkText, request.UseCapacityCache, token).ConfigureAwait(false)
                    : new CapacityReading
                    {
                        Choice = CapacityChoiceEnum.Default,
                        Source = models.Lighter.Count == 0 && models.Stronger.Count == 0 ? CapacityEscalationResolver.SourceNoAlternative : CapacityEscalationResolver.SourceNoAdapter
                    };
                decision.Capacity = reading.Choice;
                decision.CapacitySource = reading.Source;

                List<CapacityChoiceEnum> order = new List<CapacityChoiceEnum> { reading.Choice };
                foreach (CapacityChoiceEnum next in new[] { CapacityChoiceEnum.Default, CapacityChoiceEnum.Stronger, CapacityChoiceEnum.Lighter })
                    if (!order.Contains(next)) order.Add(next);

                // Captains with an available Cursor API pool already lead the filtered order, so they lead within
                // their own list group and never ahead of a group tried earlier.
                HashSet<string> placed = new HashSet<string>(StringComparer.Ordinal);
                List<Captain> grouped = new List<Captain>();
                List<string> chosenModels = reading.Choice == CapacityChoiceEnum.Lighter ? models.Lighter
                    : reading.Choice == CapacityChoiceEnum.Stronger ? models.Stronger : models.Default;
                // The chosen list matched nothing only when eligibility admitted captains and none runs a listed
                // model. With no admitted captain at all the mission waits for capacity, not for a list, and the
                // list must not be reported dead.
                if (chosenModels.Count > 0
                    && decision.LegacyOrder.Count > 0
                    && !decision.LegacyOrder.Any(captain => chosenModels.Contains(captain.Model ?? String.Empty, StringComparer.OrdinalIgnoreCase)))
                {
                    decision.MatchedNothing = true;
                    List<Captain> serving = (request.Roster ?? request.Pool)
                        .Where(captain => PersonaModelListHealth.CanTakeWork(captain, request.NowUtc)
                            && MissionService.CaptainServesTenant(captain, mission.TenantId))
                        .ToList();
                    foreach (string model in chosenModels)
                    {
                        if (String.IsNullOrWhiteSpace(model)) continue;
                        if (PersonaModelListHealth.ModelHasEligibleCaptain(request.Tiers, mission.Persona, model, serving)) continue;
                        decision.DeadListEntries.Add(new DeadPersonaModelEntry
                        {
                            Persona = mission.Persona ?? String.Empty,
                            List = TypedCapacityEscalationAdapter.OptionName(reading.Choice),
                            Model = model.Trim()
                        });
                    }
                }
                foreach (CapacityChoiceEnum choice in order)
                {
                    List<string> list = choice == CapacityChoiceEnum.Lighter ? models.Lighter : choice == CapacityChoiceEnum.Stronger ? models.Stronger : models.Default;
                    SmartRoutingModelGroup group = new SmartRoutingModelGroup { Name = TypedCapacityEscalationAdapter.OptionName(choice), Models = new List<string>(list) };
                    foreach (Captain captain in filtered)
                    {
                        if (placed.Contains(captain.Id) || !list.Contains(captain.Model ?? String.Empty, StringComparer.OrdinalIgnoreCase)) continue;
                        placed.Add(captain.Id);
                        group.CaptainIds.Add(captain.Id);
                        grouped.Add(captain);
                    }
                    if (groupReason.Length == 0 && group.CaptainIds.Count > 0) groupReason = ReasonGroupPrefix + group.Name;
                    decision.Groups.Add(group);
                }
                bool listsServe = !NamesModels(models)
                    || PersonaModelListHealth.ListsHaveServingCaptain(request.Tiers, policy, mission, request.Roster ?? request.Pool, request.NowUtc);
                if (NamesModels(models) && listsServe)
                {
                    // The persona names its models, so a captain whose model is on none of the lists is not a
                    // candidate, whatever its persona lock or preferred persona say.
                    foreach (Captain captain in filtered)
                    {
                        if (PersonaModelListsAdmit(policy, mission, captain)) continue;
                        excludedByLists++;
                        decision.Verdicts.Add(new SmartRoutingCaptainVerdict
                        {
                            CaptainId = captain.Id,
                            Model = captain.Model,
                            Layer = LayerPersonaModels,
                            Outcome = UsageRoutingService.OutcomeExcluded,
                            Reason = ReasonPersonaModelListExcludes
                        });
                    }
                }
                else
                {
                    // Lists that name no model, or name only models no captain that may serve the persona runs
                    // and can take work, restrict nothing: waiting for them would never end, so every admitted
                    // captain stays reachable and the fallback is recorded.
                    decision.ListsDeadFallback = NamesModels(models);
                    SmartRoutingModelGroup unlisted = new SmartRoutingModelGroup { Name = "unlisted" };
                    foreach (Captain captain in filtered)
                    {
                        if (placed.Contains(captain.Id)) continue;
                        unlisted.CaptainIds.Add(captain.Id);
                        grouped.Add(captain);
                    }
                    if (groupReason.Length == 0 && unlisted.CaptainIds.Count > 0) groupReason = ReasonGroupPrefix + unlisted.Name;
                    decision.Groups.Add(unlisted);
                }
                decision.Candidates = grouped;
            }
            else
            {
                decision.Candidates = filtered;
            }

            if (decision.Candidates.Count > 0)
            {
                Captain first = decision.Candidates[0];
                bool firstDemoted = demoted.Contains(first);
                bool firstCursorApi = cursorApiAvailable.Contains(first.Id);
                HashSet<string>? firstGroupCaptainIds = null;
                if (decision.Groups.Count > 0)
                {
                    SmartRoutingModelGroup? firstGroup = decision.Groups.FirstOrDefault(g => g.CaptainIds.Contains(first.Id));
                    if (firstGroup != null)
                        firstGroupCaptainIds = new HashSet<string>(firstGroup.CaptainIds, StringComparer.Ordinal);
                }

                List<Captain> speedPeers = decision.Candidates
                    .Where(c => demoted.Contains(c) == firstDemoted
                        && cursorApiAvailable.Contains(c.Id) == firstCursorApi
                        && (firstGroupCaptainIds == null || firstGroupCaptainIds.Contains(c.Id)))
                    .ToList();
                decision.SpeedExplanation = LegacyCaptainSelector.ExplainSpeed(request.Tiers, mission, speedPeers, first, request.Speed);
                if (decision.SpeedExplanation != null)
                {
                    foreach (string slower in decision.SpeedExplanation.SlowerCaptainIds)
                    {
                        Captain? lost = speedPeers.FirstOrDefault(c => c.Id == slower);
                        decision.Verdicts.Add(new SmartRoutingCaptainVerdict
                        {
                            CaptainId = slower,
                            Model = lost?.Model,
                            Layer = LayerStageSpeed,
                            Outcome = UsageRoutingService.OutcomeKept,
                            Reason = LegacyCaptainSelector.ReasonSlowerStageDuration
                        });
                    }
                }
                if (decision.ListsDeadFallback)
                    decision.Reason = PersonaModelListHealth.ReasonDeadFallbackPrefix + first.Id;
                else if (decision.MatchedNothing)
                    decision.Reason = PersonaModelListHealth.ReasonMatchedNothing;
                else if (groupReason.StartsWith(ReasonGroupPrefix, StringComparison.Ordinal)
                    && !groupReason.EndsWith("unlisted", StringComparison.Ordinal))
                    decision.Reason = PersonaModelListHealth.ReasonAppliedPrefix + groupReason.Substring(ReasonGroupPrefix.Length) + ":" + first.Id
                        + (firstDemoted ? "_" + ReasonDemotedOnly : String.Empty);
                else
                    decision.Reason = groupReason.Length > 0 ? groupReason + (firstDemoted ? "_" + ReasonDemotedOnly : String.Empty)
                        : firstDemoted ? ReasonDemotedOnly : ReasonLegacyOrder;
            }
            else if (decision.LegacyOrder.Count == 0)
            {
                decision.Reason = ReasonNoLegacyCandidate;
            }
            else if (excludedByLists > 0)
            {
                decision.Reason = ReasonPersonaModelListExcludes;
            }
            else
            {
                // A login problem or provider hold names the account, not its allowance; report the first such code
                // so a waiting mission says why instead of reading as a generic allowance shortage.
                SmartRoutingCaptainVerdict? account = decision.Verdicts.FirstOrDefault(v => v.Outcome == UsageRoutingService.OutcomeRemoved && v.Reason.StartsWith("account_", StringComparison.Ordinal));
                decision.Reason = account?.Reason ?? ReasonUsageBlocked;
            }
            return decision;
        }

        /// <summary>
        /// Whether the persona model lists let a captain take the mission: true when the policy is disabled, the
        /// persona names no model, the mission pins a concrete model, or the captain's model is on one of the
        /// persona's lists. Live assignment and the dispatch preview both apply this rule.
        /// </summary>
        /// <param name="policy">Smart Routing policy.</param>
        /// <param name="mission">The mission (or dispatch probe) being assigned.</param>
        /// <param name="captain">The candidate captain.</param>
        /// <returns>True when the lists admit the captain.</returns>
        public static bool PersonaModelListsAdmit(UsageRoutingSettings policy, Mission mission, Captain captain)
        {
            if (policy == null) throw new ArgumentNullException(nameof(policy));
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (captain == null) throw new ArgumentNullException(nameof(captain));
            if (!policy.Enabled) return true;
            if (!String.IsNullOrEmpty(mission.PreferredModel) && !PreferredModelTierSelector.IsTierSelector(mission.PreferredModel)) return true;
            PersonaModelSettings? models = UsageRoutingService.FindPersonaModels(policy, mission.Persona);
            if (models == null || !NamesModels(models)) return true;
            string model = captain.Model ?? String.Empty;
            return models.Default.Contains(model, StringComparer.OrdinalIgnoreCase)
                || models.Stronger.Contains(model, StringComparer.OrdinalIgnoreCase)
                || models.Lighter.Contains(model, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Whether the persona model lists let a captain take the mission, given the fleet: the captain is admitted
        /// by <see cref="PersonaModelListsAdmit(UsageRoutingSettings, Mission, Captain)"/>, or no captain of the
        /// roster that may serve the persona runs a listed model and can take work, so the lists fall back to every
        /// admitted captain. Live assignment and the dispatch preview both apply this rule.
        /// </summary>
        /// <param name="policy">Smart Routing policy.</param>
        /// <param name="mission">The mission (or dispatch probe) being assigned.</param>
        /// <param name="captain">The candidate captain.</param>
        /// <param name="tiers">Model tier settings for the persona floor.</param>
        /// <param name="roster">Every captain of the fleet, busy ones included.</param>
        /// <param name="nowUtc">The evaluation time.</param>
        /// <returns>True when the lists admit the captain.</returns>
        public static bool PersonaModelListsAdmit(
            UsageRoutingSettings policy,
            Mission mission,
            Captain captain,
            ModelTierSettings tiers,
            IReadOnlyList<Captain> roster,
            DateTime nowUtc)
        {
            return PersonaModelListsAdmit(policy, mission, captain)
                || !PersonaModelListHealth.ListsHaveServingCaptain(tiers, policy, mission, roster, nowUtc);
        }

        #endregion

        #region Private-Methods

        private static bool NamesModels(PersonaModelSettings models)
        {
            return models.Default.Count + models.Stronger.Count + models.Lighter.Count > 0;
        }

        // The eligibility layer runs before Smart Routing and decides membership: a captain it excludes is never
        // reordered into the choice, whatever the persona model lists or the capacity reading say.
        private static List<SmartRoutingCaptainVerdict> EligibilityVerdicts(ModelTierSettings tiers, Mission mission, List<Captain> pool)
        {
            List<SmartRoutingCaptainVerdict> verdicts = new List<SmartRoutingCaptainVerdict>();
            Dictionary<string, string> reasons = LegacyCaptainSelector.ExplainExclusions(tiers, mission, pool);
            foreach (Captain captain in pool)
            {
                if (captain == null || !reasons.TryGetValue(captain.Id, out string? reason)) continue;
                verdicts.Add(new SmartRoutingCaptainVerdict
                {
                    CaptainId = captain.Id,
                    Model = captain.Model,
                    Layer = LegacyCaptainSelector.LayerEligibility,
                    Outcome = UsageRoutingService.OutcomeExcluded,
                    Reason = reason
                });
            }
            return verdicts;
        }

        #endregion
    }
}
