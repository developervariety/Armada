namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Models;

    public partial class MissionService
    {
        private async Task<ArchitectAsyncParseResult> ParseArchitectOutputAsync(
            Mission architectMission, CancellationToken token)
        {
            ArchitectAsyncParseResult result = new ArchitectAsyncParseResult();
            int maximum = _Settings.Architect.MaxMissionsPerVoyage;
            if (!String.IsNullOrWhiteSpace(architectMission.VesselId))
            {
                Vessel? vessel = String.IsNullOrWhiteSpace(architectMission.TenantId)
                    ? await _Database.Vessels.ReadAsync(architectMission.VesselId!, token).ConfigureAwait(false)
                    : await _Database.Vessels.ReadAsync(architectMission.TenantId!, architectMission.VesselId!, token).ConfigureAwait(false);
                if (vessel?.ArchitectMaxMissionsPerVoyage.HasValue == true)
                    maximum = Math.Max(1, Math.Min(50, vessel.ArchitectMaxMissionsPerVoyage.Value));
            }

            string?[] sources = { architectMission.AgentOutput, architectMission.DiffSnapshot };
            foreach (string? source in sources)
            {
                if (String.IsNullOrWhiteSpace(source) || !ArchitectVersionedPlanParser.ContainsPlanFence(source)) continue;
                ArchitectSliceCapDecision sliceCap = await ResolveArchitectSliceCapAsync(architectMission, token).ConfigureAwait(false);
                result.Missions = CarryReadContract(architectMission, ParseVersionedArchitectOutput(source, maximum, sliceCap.Cap, out string? failure, out ArchitectParseResult? parsed));
                if (result.Missions.Count == 0) result.InvalidPlanReason = failure;
                if (parsed != null)
                {
                    result.SliceCount = parsed.SliceCount;
                    result.MaxSlices = parsed.MaxSlices;
                    result.SliceCapExceeded = parsed.SliceCapExceeded;
                }
                return result;
            }

            List<ParsedArchitectMission> legacy = ParseArchitectOutput(architectMission, out string? fallbackReason);
            string? dependencyFailure = ValidateArchitectMissionDependencies(legacy);
            if (dependencyFailure != null)
            {
                result.InvalidPlanReason = dependencyFailure;
                return result;
            }
            result.Missions = CarryReadContract(architectMission, legacy);
            result.FallbackReason = fallbackReason;
            return result;
        }

        private static string? ValidateArchitectMissionDependencies(List<ParsedArchitectMission> missions)
        {
            HashSet<string> earlierTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < missions.Count; index++)
            {
                string? reference = missions[index].DependsOnReference;
                if (!String.IsNullOrWhiteSpace(reference))
                {
                    string normalized = NormalizeArchitectDependencyReference(reference);
                    bool resolved = TryReadArchitectDependencyIndex(normalized, out int dependencyIndex)
                        ? dependencyIndex > 0 && dependencyIndex <= index
                        : earlierTitles.Contains(normalized);
                    if (!resolved)
                        return "Architect mission '" + missions[index].Title + "' declares dependency '"
                            + reference + "', which must name an earlier mission in the plan.";
                }
                earlierTitles.Add(missions[index].Title);
            }
            return null;
        }

        // Each plan block becomes its own mission brief, so the Architect brief's read contract reaches the
        // captains of the planned work only when every block carries it.
        private static List<ParsedArchitectMission> CarryReadContract(Mission architectMission, List<ParsedArchitectMission> missions)
        {
            List<string> readContract = MissionPromptBuilder.ExtractReadContractLines(architectMission.Description);
            foreach (ParsedArchitectMission mission in missions)
                mission.Description = KeepReadContractLines(mission.Description, readContract);
            return missions;
        }

        private static List<ParsedArchitectMission> ParseVersionedArchitectOutput(
            string source, int maximum, out string? failureReason)
        {
            return ParseVersionedArchitectOutput(source, maximum, 0, out failureReason, out _);
        }

        private static List<ParsedArchitectMission> ParseVersionedArchitectOutput(
            string source, int maximum, int maxSlices, out string? failureReason, out ArchitectParseResult? parsedResult)
        {
            failureReason = null;
            ArchitectParseResult result = new ArchitectOutputParser().Parse(source, maximum, maxSlices);
            parsedResult = result;
            if (result.Verdict != ArchitectParseVerdict.Valid)
            {
                failureReason = result.Errors.Count > 0
                    ? String.Join("; ", result.Errors.Select(error => error.Message))
                    : result.Verdict == ArchitectParseVerdict.OverCap
                        ? "mission count exceeds the configured Architect limit"
                        : result.Verdict.ToString();
                return new List<ParsedArchitectMission>();
            }
            List<ParsedArchitectMission> parsed = new List<ParsedArchitectMission>();
            foreach (ArchitectMissionEntry entry in result.Missions)
            {
                ParsedArchitectMission mission = new ParsedArchitectMission
                {
                    Title = entry.Title,
                    Description = ArchitectDerivedBriefPreamble + "\n\n" + entry.Description,
                    DependsOnReference = entry.DependsOnMissionAlias,
                    WaitForOtherMissions = entry.WaitForOtherMissions,
                    OwnedPaths = entry.OwnedPaths,
                    ReadsPaths = entry.ReadsPaths
                };
                parsed.Add(mission);
            }
            return parsed;
        }

    }
}
