namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using Armada.Core.Models;

    /// <summary>Contract checks for versioned plans.</summary>
    public static partial class ArchitectVersionedPlanParser
    {
        private static List<string> Validate(VersionedArchitectPlan plan)
        {
            List<string> errors = new List<string>();
            if (plan.ContractVersion != 2 && plan.ContractVersion != 3 && plan.ContractVersion != 4)
            {
                errors.Add("contractVersion must be 2, 3 or 4; unversioned JSON is not supported");
                return errors;
            }
            if (plan.Requirements.Count == 0 || plan.Requirements.Any(String.IsNullOrWhiteSpace)) errors.Add("requirements are required");
            if (plan.Requirements.Distinct(StringComparer.Ordinal).Count() != plan.Requirements.Count) errors.Add("requirement IDs must be unique");
            if (plan.Decisions.Count == 0 || plan.Decisions.Any(String.IsNullOrWhiteSpace)) errors.Add("decisions are required");
            if (plan.Missions.Count == 0) errors.Add("missions are required");

            HashSet<string> titles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> criteriaIds = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> covered = new HashSet<string>(StringComparer.Ordinal);
            HashSet<int> checkedDecisions = new HashSet<int>();
            for (int i = 0; i < plan.Missions.Count; i++)
                ValidateMission(plan, plan.Missions[i], i, titles, criteriaIds, covered, checkedDecisions, errors);

            // Integration brings two or more slices together. A change that fits one slice has nothing to integrate,
            // and an integration slice there costs a full extra Worker, Test Engineer and Judge round that changes nothing.
            VersionedArchitectPlanMission final = plan.Missions.LastOrDefault()!;
            if (plan.Missions.Count >= 2 && final != null && (final.Kind != "integration" || !final.WaitForOtherMissions))
                errors.Add("with two or more missions, the final mission must be integration with waitForOtherMissions=true");
            if (plan.Missions.Count == 1 && final != null && (final.Kind == "integration" || final.WaitForOtherMissions))
                errors.Add("a single-mission plan has nothing to integrate: make it an implementation or investigation mission with waitForOtherMissions=false");
            foreach (string id in plan.Requirements)
                if (!covered.Contains(id)) errors.Add("requirement " + id + " has no acceptance criterion");
            if (plan.ContractVersion >= 3)
                for (int i = 1; i <= plan.Decisions.Count; i++)
                    if (!checkedDecisions.Contains(i)) errors.Add("decision D" + i + " has no named acceptance check");
            return errors;
        }

        private static void ValidateMission(VersionedArchitectPlan plan, VersionedArchitectPlanMission? mission, int i,
            HashSet<string> titles, HashSet<string> ids, HashSet<string> covered, HashSet<int> checkedDecisions, List<string> errors)
        {
            string prefix = "mission " + (i + 1) + ": ";
            if (mission == null) { errors.Add(prefix + "definition is null"); return; }
            if (String.IsNullOrWhiteSpace(mission.Title) || IsPlaceholder(mission.Title)
                || !titles.Add(mission.Title.Trim())) errors.Add(prefix + "real unique title required");
            if (String.IsNullOrWhiteSpace(mission.Description)) errors.Add(prefix + "description required");
            if (mission.Kind != "implementation" && mission.Kind != "investigation" && mission.Kind != "integration") errors.Add(prefix + "invalid kind");
            if (mission.DependsOn.HasValue && (mission.DependsOn.Value < 1 || mission.DependsOn.Value > i)) errors.Add(prefix + "dependsOn must name an earlier mission");
            if (mission.WaitForOtherMissions && (i != plan.Missions.Count - 1 || mission.Kind != "integration")) errors.Add(prefix + "only final integration may wait for other missions");
            CheckIndexes(mission.DecisionIndexes, plan.Decisions.Count, prefix + "decisionIndexes", errors);
            if (mission.ValidationCommands.Count == 0 || mission.ValidationCommands.Any(String.IsNullOrWhiteSpace)) errors.Add(prefix + "validationCommands required");
            if (mission.AcceptanceCriteria.Count == 0) errors.Add(prefix + "acceptanceCriteria required");
            foreach (VersionedArchitectAcceptanceCriterion? criterion in mission.AcceptanceCriteria)
                ValidateCriterion(plan, mission, criterion, prefix, ids, covered, checkedDecisions, errors);
            if (plan.ContractVersion == 4) ValidatePaths(mission, prefix, errors);
        }

        // Contract version 4: owned and read paths are relative repository paths or globs. A path under .armada/ is
        // orchestration state and may never be owned by a slice.
        private static void ValidatePaths(VersionedArchitectPlanMission mission, string prefix, List<string> errors)
        {
            foreach (string? path in mission.OwnedPaths ?? new List<string>())
            {
                string? normalized = SliceOwnershipGate.NormalizePath(path);
                if (normalized == null) { errors.Add(prefix + "ownedPaths entries must be relative repository paths or globs"); continue; }
                if (SliceOwnershipGate.IsOrchestrationPath(normalized)) errors.Add(prefix + "ownedPaths may not own .armada/ paths (" + normalized + ")");
            }

            foreach (string? path in mission.ReadsPaths ?? new List<string>())
            {
                if (SliceOwnershipGate.NormalizePath(path) == null) errors.Add(prefix + "readsPaths entries must be relative repository paths or globs");
            }
        }

        // A slice is every planned mission except the final integration mission, which only brings slices together.
        private static int CountSlices(VersionedArchitectPlan plan)
        {
            int count = plan.Missions.Count;
            VersionedArchitectPlanMission? final = plan.Missions.LastOrDefault();
            if (count >= 2 && final != null && final.Kind == "integration" && final.WaitForOtherMissions) count--;
            return count;
        }

        // The slice cap is a soft limit: 0 means none, and the caller decides what an over-cap plan costs.
        private static bool IsOverSliceCap(VersionedArchitectPlan plan, int maxSlices)
        {
            return maxSlices > 0 && CountSlices(plan) > maxSlices;
        }

        private static bool IsPlaceholder(string title)
        {
            string trimmed = title.Trim();
            return trimmed.StartsWith("<", StringComparison.Ordinal) && trimmed.EndsWith(">", StringComparison.Ordinal);
        }

        private static void CheckIndexes(List<int>? indexes, int max, string field, List<string> errors)
        {
            if (indexes == null) return;
            if (indexes.Any(index => index < 1 || index > max) || indexes.Distinct().Count() != indexes.Count)
                errors.Add(field + " must contain unique valid 1-based indexes");
        }
    }
}
