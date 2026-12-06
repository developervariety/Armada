namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text;
    using System.Text.RegularExpressions;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Renders the server-authoritative objective brief used by every execution path.
    /// </summary>
    public static class ObjectiveBriefRenderer
    {
        public const int DefaultMaxChars = 16000;
        public const int DefaultMaxPreparationChars = 8000;
        private const int _MaxItemChars = 1200;

        // The scope is the objective's own prose and carries the stage instructions, so it gets a larger bound
        // than one list item; a continuation brief regularly runs past a list item's length.
        private const int _MaxScopeChars = 6000;

        /// <summary>
        /// Render one deterministic objective brief, preserving the full acceptance contract.
        /// </summary>
        public static string Render(Objective objective, int maxChars = DefaultMaxChars)
        {
            return Render(objective, null, maxChars);
        }

        /// <summary>
        /// Render one deterministic objective brief in which each moved preparation anchor names the branch tip
        /// dispatch uses and the commit the preparation was verified at.
        /// </summary>
        public static string Render(Objective objective, IReadOnlyList<ObjectivePreparationAnchorMove>? anchorMoves, int maxChars = DefaultMaxChars)
        {
            if (objective == null) throw new ArgumentNullException(nameof(objective));
            if (maxChars < 256) throw new ArgumentOutOfRangeException(nameof(maxChars), "The objective brief limit must be at least 256 characters.");

            string startMarker = StartMarker(objective.Id);
            const string endMarker = "<!-- /armada-objective-brief -->";
            string preparation = RenderPreparation(
                objective,
                anchorMoves,
                Math.Min(DefaultMaxPreparationChars, Math.Max(80, maxChars / 2)));
            int separatorLength = Environment.NewLine.Length * 2;
            int reservedSuffixChars = endMarker.Length + separatorLength;
            if (!String.IsNullOrWhiteSpace(preparation)) reservedSuffixChars += preparation.Length + separatorLength;
            StringBuilder requiredHeader = new StringBuilder();
            AppendAtomic(requiredHeader, startMarker, Int32.MaxValue, false);
            AppendAtomic(requiredHeader, "# Objective Brief", Int32.MaxValue, true);
            AppendAtomic(requiredHeader, "Objective: " + BoundItem(objective.Title), Int32.MaxValue, true);

            List<string> criteria = objective.AcceptanceCriteria?
                .Where(value => !String.IsNullOrWhiteSpace(value))
                .Select(NormalizeCriterion)
                .ToList() ?? new List<string>();
            long mandatoryContractLength = requiredHeader.Length;
            if (criteria.Count > 0)
            {
                mandatoryContractLength += "## Acceptance Criteria".Length + (long)separatorLength;
                mandatoryContractLength += criteria.Sum(value => (long)"- ".Length + value.Length + (long)separatorLength);
            }

            // Scope prose can contain authorization limits beyond the excerpt. Reserve its read contract
            // with the mandatory header, not inside the section that is about to be shortened.
            string scope = EscapeControlMarkers(objective.Description?.Trim() ?? String.Empty);
            if (scope.Length > 0 && (scope.Length > _MaxScopeChars
                || mandatoryContractLength + reservedSuffixChars + "## Scope".Length + (long)separatorLength * 2 + scope.Length > maxChars))
            {
                string readContract = MissionPromptBuilder.ReadContractPrefix + " Before action, read the complete objective " + BoundItem(objective.Id)
                    + " with armada_get_objective. This scope is shortened; omitted text can limit writes and verification."
                    + " Preserve its source, version and authorization limits in every downstream handoff. If the full objective cannot be read, stop; the excerpt grants no extra authority.";
                AppendAtomic(requiredHeader, readContract, Int32.MaxValue, true);
                mandatoryContractLength += readContract.Length + separatorLength;
            }

            int effectiveLimit = (int)Math.Min(Int32.MaxValue,
                Math.Max((long)maxChars, mandatoryContractLength + reservedSuffixChars));
            int coreLimit = Math.Max(0, effectiveLimit - reservedSuffixChars);
            StringBuilder result = new StringBuilder(Math.Min(effectiveLimit, 4096));
            result.Append(requiredHeader);
            AppendCriteriaSection(result, criteria, coreLimit);
            AppendTextSection(result, "## Scope", objective.Description, coreLimit);
            AppendListSection(result, "## Non-Goals", objective.NonGoals, coreLimit);

            AppendAtomic(result, preparation, effectiveLimit - endMarker.Length - separatorLength, true);

            AppendAtomic(result, endMarker, effectiveLimit, true);
            return result.ToString().TrimEnd();
        }

        private static bool AppendCriteriaSection(StringBuilder builder, IEnumerable<string> criteria, int maxChars)
        {
            List<string> items = criteria.ToList();
            if (items.Count == 0) return true;
            if (!AppendAtomic(builder, "## Acceptance Criteria", maxChars, true)) return false;
            foreach (string item in items)
                if (!AppendAtomic(builder, "- " + item, maxChars, true)) return false;
            return true;
        }

        private static string NormalizeCriterion(string value)
        {
            return Regex.Replace(value.Trim(), @"\s+", " ");
        }

        /// <summary>
        /// Append the authoritative brief after operator-specific instructions. A retry is
        /// idempotent only when the complete rendered brief is already present.
        /// </summary>
        public static string AppendToMissionDescription(string? existing, Objective objective, int maxChars = DefaultMaxChars)
        {
            return AppendToMissionDescription(existing, objective, null, maxChars);
        }

        /// <summary>
        /// Append the authoritative brief, including any verified preparation anchor moves, after
        /// operator-specific instructions. A retry is idempotent only when the complete rendered brief
        /// is already present.
        /// </summary>
        public static string AppendToMissionDescription(
            string? existing,
            Objective objective,
            IReadOnlyList<ObjectivePreparationAnchorMove>? anchorMoves,
            int maxChars = DefaultMaxChars)
        {
            if (objective == null) throw new ArgumentNullException(nameof(objective));
            string current = existing?.TrimEnd() ?? String.Empty;
            string brief = Render(objective, anchorMoves, maxChars);
            if (JudgeAcceptanceWalk.HasCompleteObjectiveBrief(current, brief)) return current;
            current = EscapeOperatorHandoffMarkers(current);
            return String.IsNullOrWhiteSpace(current) ? brief : current + Environment.NewLine + Environment.NewLine + brief;
        }

        private static string EscapeOperatorHandoffMarkers(string value)
        {
            return value.Replace("<!-- ARMADA:HANDOFF:", "&lt;!-- ARMADA:HANDOFF:", StringComparison.Ordinal);
        }

        private static string RenderPreparation(Objective objective, IReadOnlyList<ObjectivePreparationAnchorMove>? anchorMoves, int maxChars)
        {
            const string omittedMarker = "### Incomplete Preparation\n\n- [additional preparation sections omitted]";
            int contentLimit = Math.Max(0, maxChars - omittedMarker.Length - 2);
            StringBuilder result = new StringBuilder(Math.Min(maxChars, 2048));
            ObjectivePreparation preparationModel = objective.Preparation ?? new ObjectivePreparation();
            List<ObjectivePreparationClaim> claims = preparationModel.Claims ?? new List<ObjectivePreparationClaim>();
            bool hasAnchors = HasAnchor(preparationModel.Source) || HasAnchor(preparationModel.Target);
            bool hasContent = hasAnchors
                || preparationModel.RequiredForDispatch
                || (preparationModel.RequiredSiblingInputs?.Count ?? 0) > 0
                || preparationModel.ExecutionRequirements?.HasAny == true
                || claims.Any(claim => claim != null && !String.IsNullOrWhiteSpace(claim.Text))
                || !String.IsNullOrWhiteSpace(objective.RefinementSummary)
                || objective.RolloutConstraints.Any(item => !String.IsNullOrWhiteSpace(item))
                || objective.EvidenceLinks.Any(item => !String.IsNullOrWhiteSpace(item));
            if (!hasContent) return String.Empty;

            bool complete = AppendAtomic(result, "## Prepared Research", contentLimit, false);
            if (preparationModel.RequiredForDispatch)
            {
                List<string> gates = new List<string>
                {
                    "Dispatch requires verified preparation."
                };
                if (preparationModel.RequiredClaimKinds?.Count > 0)
                    gates.Add("Required claim kinds: " + String.Join(", ", preparationModel.RequiredClaimKinds) + ".");
                complete &= AppendListSection(result, "### Required Dispatch Gates", gates, contentLimit);
            }
            if (hasAnchors)
            {
                List<string> anchors = new List<string>();
                if (HasAnchor(preparationModel.Source)) anchors.Add("Source: " + RenderAnchor(preparationModel.Source!, FindMove(anchorMoves, "source")));
                if (HasAnchor(preparationModel.Target)) anchors.Add("Target: " + RenderAnchor(preparationModel.Target!, FindMove(anchorMoves, "target")));
                complete &= AppendListSection(result, "### Source and Target Anchors", anchors, contentLimit);
            }

            if (preparationModel.RequiredSiblingInputs?.Count > 0)
            {
                complete &= AppendListSection(result, "### Required Sibling Inputs",
                    preparationModel.RequiredSiblingInputs.Where(item => item != null).Select(RenderSiblingInput),
                    contentLimit);
            }

            if (preparationModel.ExecutionRequirements?.HasAny == true)
            {
                complete &= AppendListSection(result, "### Execution Environment Requirements",
                    RenderExecutionRequirements(preparationModel.ExecutionRequirements), contentLimit);
            }

            foreach (IGrouping<ObjectivePreparationClaimKindEnum, ObjectivePreparationClaim> group in claims
                .Where(claim => claim != null && !String.IsNullOrWhiteSpace(claim.Text))
                .GroupBy(claim => claim.Kind)
                .OrderBy(group => (int)group.Key))
            {
                List<string> renderedClaims = group.Select(RenderClaim).ToList();
                complete &= AppendListSection(result, "### " + ClaimHeading(group.Key), renderedClaims, contentLimit);
            }

            complete &= AppendTextSection(result, "### Refinement Summary", objective.RefinementSummary, contentLimit);
            complete &= AppendListSection(result, "### Rollout and Execution Constraints", objective.RolloutConstraints, contentLimit);
            complete &= AppendListSection(result, "### Evidence", objective.EvidenceLinks, contentLimit);
            if (!complete) AppendAtomic(result, omittedMarker, maxChars, true);
            return result.ToString().TrimEnd();
        }

        private static IEnumerable<string> RenderExecutionRequirements(ObjectiveExecutionRequirements requirements)
        {
            List<string> lines = new List<string>();
            if (!String.IsNullOrWhiteSpace(requirements.OperatingSystem)) lines.Add("Operating system: " + BoundItem(requirements.OperatingSystem));
            if (!String.IsNullOrWhiteSpace(requirements.Architecture)) lines.Add("Architecture: " + BoundItem(requirements.Architecture));
            if (requirements.Executables?.Count > 0) lines.Add("Executables: " + String.Join(", ", requirements.Executables.Select(BoundItem)));
            if (requirements.DependencyPaths?.Count > 0) lines.Add("Dependency paths: " + String.Join(", ", requirements.DependencyPaths.Select(BoundItem)));
            if (!String.IsNullOrWhiteSpace(requirements.IsolationBoundary)) lines.Add("Isolation boundary: " + BoundItem(requirements.IsolationBoundary));
            if (!String.IsNullOrWhiteSpace(requirements.LicensedContext)) lines.Add("Licensed context: " + BoundItem(requirements.LicensedContext));
            return lines;
        }

        private static string RenderClaim(ObjectivePreparationClaim claim)
        {
            string state = claim.State == ObjectivePreparationClaimStateEnum.NeedsRecheck
                ? "RECHECK REQUIRED" + (String.IsNullOrWhiteSpace(claim.InvalidationReason) ? String.Empty : ": " + claim.InvalidationReason.Trim())
                : "Verified";
            string evidence = claim.EvidenceLinks.Count == 0
                ? String.Empty
                : " Evidence: " + String.Join(", ", claim.EvidenceLinks.Select(BoundItem)) + ".";
            return "[" + state + "] " + BoundItem(claim.Text) + evidence;
        }

        private static string RenderSiblingInput(ObjectivePreparationSiblingInput input)
        {
            string artifacts = input.RequiredArtifactPaths?.Count > 0
                ? "; artifacts: " + String.Join(", ", input.RequiredArtifactPaths.Select(BoundItem))
                : String.Empty;
            string pin = !String.IsNullOrWhiteSpace(input.PinnedCommit)
                ? "; pinned at `" + BoundItem(input.PinnedCommit) + "`"
                : String.Empty;
            return "vessel `" + BoundItem(input.VesselRef) + "` at `" + BoundItem(input.RelativePath) + "`" + artifacts + pin;
        }

        private static string ClaimHeading(ObjectivePreparationClaimKindEnum kind)
        {
            return kind switch
            {
                ObjectivePreparationClaimKindEnum.SourcePath => "Readable Source Paths",
                ObjectivePreparationClaimKindEnum.DispatchEntryPoint => "Dispatch Entry Points",
                ObjectivePreparationClaimKindEnum.ReuseType => "Implementation Types to Reuse",
                ObjectivePreparationClaimKindEnum.CatalogueInput => "Catalogue Inputs",
                ObjectivePreparationClaimKindEnum.ProvisioningRequirement => "Provisioning Requirements",
                ObjectivePreparationClaimKindEnum.ResponseRule => "Response Predicates and Result Rules",
                ObjectivePreparationClaimKindEnum.CleanupRequirement => "Cleanup Requirements",
                ObjectivePreparationClaimKindEnum.ConsumerObligation => "Consumer Obligations",
                ObjectivePreparationClaimKindEnum.LedgerObligation => "Ledger Obligations",
                ObjectivePreparationClaimKindEnum.Uncertainty => "Remaining Uncertainty",
                ObjectivePreparationClaimKindEnum.OwnerDecision => "Recorded Owner Decisions",
                _ => "Preparation Claims"
            };
        }

        private static bool HasAnchor(ObjectivePreparationAnchor? anchor)
        {
            return anchor != null && (!String.IsNullOrWhiteSpace(anchor.VesselId)
                || !String.IsNullOrWhiteSpace(anchor.Ref)
                || !String.IsNullOrWhiteSpace(anchor.ResolvedCommit));
        }

        private static ObjectivePreparationAnchorMove? FindMove(IReadOnlyList<ObjectivePreparationAnchorMove>? moves, string anchor)
        {
            return moves?.FirstOrDefault(move => move != null && String.Equals(move.Anchor, anchor, StringComparison.Ordinal));
        }

        private static string RenderAnchor(ObjectivePreparationAnchor anchor, ObjectivePreparationAnchorMove? move)
        {
            if (move != null)
            {
                List<string> moved = new List<string>();
                if (!String.IsNullOrWhiteSpace(anchor.VesselId)) moved.Add("vessel `" + BoundItem(anchor.VesselId) + "`");
                moved.Add("ref `" + BoundItem(move.Ref) + "`");
                moved.Add("commit `" + BoundItem(move.CurrentCommit) + "`");
                return "[verified revision; branch moved] " + String.Join(", ", moved) + " (verified at `" + BoundItem(move.RecordedCommit)
                    + "`; " + move.ChangedFileCount + " file(s) changed since, none cited, claimed, or assigned by this objective)";
            }

            List<string> parts = new List<string>();
            if (!String.IsNullOrWhiteSpace(anchor.VesselId)) parts.Add("vessel `" + BoundItem(anchor.VesselId) + "`");
            if (!String.IsNullOrWhiteSpace(anchor.Ref)) parts.Add("ref `" + BoundItem(anchor.Ref) + "`");
            if (!String.IsNullOrWhiteSpace(anchor.ResolvedCommit)) parts.Add("commit `" + BoundItem(anchor.ResolvedCommit) + "`");
            string verification = String.IsNullOrWhiteSpace(anchor.ResolvedCommit)
                ? "[unresolved revision; recheck required]"
                : "[verified revision]";
            return verification + " " + String.Join(", ", parts);
        }

        private static bool AppendTextSection(StringBuilder builder, string heading, string? text, int maxChars)
        {
            if (String.IsNullOrWhiteSpace(text)) return true;
            if (!AppendAtomic(builder, heading, maxChars, true)) return false;
            int remaining = maxChars - builder.Length - (Environment.NewLine.Length * 2);
            if (remaining <= 0) return false;
            return AppendAtomic(builder, BoundToLength(EscapeControlMarkers(text.Trim()), Math.Min(_MaxScopeChars, remaining)), maxChars, true);
        }

        private static bool AppendListSection(StringBuilder builder, string heading, IEnumerable<string>? values, int maxChars)
        {
            List<string> items = values?
                .Where(value => !String.IsNullOrWhiteSpace(value))
                .Select(value => BoundItem(value.Trim()))
                .ToList() ?? new List<string>();
            if (items.Count == 0) return true;

            int before = builder.Length;
            if (!AppendAtomic(builder, heading, maxChars, true)) return false;
            int written = 0;
            for (int index = 0; index < items.Count; index++)
            {
                string item = items[index];
                bool hasMore = index < items.Count - 1;
                const string omitted = "- [additional items omitted]";
                int itemLimit = hasMore ? maxChars - omitted.Length - 2 : maxChars;
                if (!AppendAtomic(builder, "- " + item, itemLimit, true))
                {
                    int remaining = itemLimit - builder.Length - (builder.Length > 0 ? 2 : 0);
                    if (remaining > 40)
                    {
                        AppendAtomic(builder, "- " + BoundToLength(item, remaining - 2), itemLimit, true);
                        written++;
                    }
                    break;
                }
                written++;
            }
            if (written == 0)
            {
                builder.Length = before;
                return false;
            }
            if (written < items.Count)
            {
                AppendAtomic(builder, "- [additional items omitted]", maxChars, true);
                return false;
            }
            return true;
        }

        private static bool AppendAtomic(StringBuilder builder, string? value, int maxChars, bool blankLineBefore)
        {
            if (String.IsNullOrWhiteSpace(value)) return true;
            string prefix = blankLineBefore && builder.Length > 0 ? Environment.NewLine + Environment.NewLine : String.Empty;
            string text = value.Trim();
            if (builder.Length + prefix.Length + text.Length > maxChars) return false;
            builder.Append(prefix);
            builder.Append(text);
            return true;
        }

        private static string BoundItem(string value)
        {
            string normalized = EscapeControlMarkers(value.Trim());
            if (normalized.Length <= _MaxItemChars) return normalized;
            return normalized.Substring(0, _MaxItemChars - 24).TrimEnd() + " … [item truncated]";
        }

        private static string BoundToLength(string value, int maxChars)
        {
            const string marker = " … [item truncated]";
            if (value.Length <= maxChars) return value;
            if (maxChars <= marker.Length) return marker.Substring(0, maxChars);
            return value.Substring(0, maxChars - marker.Length).TrimEnd() + marker;
        }

        private static string EscapeControlMarkers(string value)
        {
            return value
                .Replace("<!-- armada-objective-brief:", "&lt;!-- armada-objective-brief:", StringComparison.Ordinal)
                .Replace("<!-- /armada-objective-brief -->", "&lt;!-- /armada-objective-brief --&gt;", StringComparison.Ordinal)
                .Replace("<!-- ARMADA:HANDOFF:", "&lt;!-- ARMADA:HANDOFF:", StringComparison.Ordinal);
        }

        private static string StartMarker(string objectiveId)
        {
            return "<!-- armada-objective-brief:" + objectiveId + " -->";
        }
    }
}
