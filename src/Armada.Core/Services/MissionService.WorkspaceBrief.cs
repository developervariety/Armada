namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using System.Text.RegularExpressions;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Context;
    using Armada.Core.Enums;
    using Armada.Core.Harbor;
    using Armada.Core.Models;

    public partial class MissionService
    {
        private async Task WriteWorkspaceBriefFilesAsync(string worktree, string folder, List<ContextBriefFile> files, CancellationToken token)
        {
            if (!HarborCheckoutAddress.IsHarbor(worktree))
            {
                await WriteBriefFilesAsync(worktree, folder, files, token).ConfigureAwait(false);
                return;
            }
            HarborCheckoutAddress.TryParse(worktree, out HarborCheckoutAddress? parsed);
            Dock? dock = parsed == null ? null : await _Database.Docks.ReadAsync(parsed.DockId, token).ConfigureAwait(false);
            HarborCheckoutBinding binding = dock?.HostCheckout ?? throw new InvalidOperationException("harbor_checkout_binding_missing");
            HarborCheckoutService owner = RequireHarborCheckouts();
            HarborWorkspaceOperationResult stat = await owner.StatAsync(worktree, folder, token).ConfigureAwait(false);
            using (HarborCheckoutOperationScope scope = new HarborCheckoutOperationScope("brief-files:" + binding.Revision, binding.BaseCommit))
            {
                if (stat.Exists)
                {
                    HarborWorkspaceOperationRequest list = HarborCheckoutService.CreateRequest(dock!, HarborWorkspaceOperationEnum.EnumerateFiles);
                    list.RelativePath = folder;
                    list.Recursive = true;
                    HarborWorkspaceOperationResult prior = await owner.ExecuteAsync(dock!, list, token).ConfigureAwait(false);
                    HashSet<string> retained = new HashSet<string>(files.ConvertAll(file => file.RelativePath.Replace('\\', '/')), StringComparer.Ordinal);
                    foreach (string path in prior.Paths)
                    {
                        if (retained.Contains(path)) continue;
                        HarborWorkspaceOperationRequest remove = HarborCheckoutService.CreateRequest(dock!, HarborWorkspaceOperationEnum.DeleteFile);
                        remove.RelativePath = path;
                        await owner.ExecuteAsync(dock!, remove, token).ConfigureAwait(false);
                    }
                }
                foreach (ContextBriefFile file in files)
                    await owner.WriteTextAsync(worktree, file.RelativePath, file.Content, true, token).ConfigureAwait(false);
            }
        }

        private async Task<List<string>> FindUnstagedWorkspaceBriefingPathsAsync(string? text, string worktree, CancellationToken token)
        {
            if (!HarborCheckoutAddress.IsHarbor(worktree)) return FindUnstagedBriefingPaths(text, worktree);
            List<string> absent = new List<string>();
            if (String.IsNullOrEmpty(text)) return absent;
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match match in _BriefingPathPattern.Matches(text))
            {
                string path = match.Value.TrimEnd('.');
                if (!seen.Add(path)) continue;
                HarborWorkspaceOperationResult stat = await RequireHarborCheckouts().StatAsync(worktree, path, token).ConfigureAwait(false);
                if (!stat.Exists) absent.Add(path);
            }
            return absent;
        }

        /// <summary>Event recorded when an Architect brief is sized; its payload carries the size class and the slice cap.</summary>
        public const string ArchitectSizedEventType = "mission.architect_sized";

        /// <summary>
        /// Strip any appended Architect slice-cap correction section so correction reruns measure only the original request.
        /// </summary>
        internal static string StripArchitectSliceCapCorrection(string? description)
        {
            if (String.IsNullOrEmpty(description)) return String.Empty;
            int idx = description!.IndexOf(ArchitectSliceCapCorrectionHeading, StringComparison.Ordinal);
            return idx < 0 ? description : description.Substring(0, idx).TrimEnd();
        }

        /// <summary>
        /// The Sizing block of an Architect brief. The probe measures the request against the dock checkout without a
        /// model call, the cap comes from the voyage's pipeline or the server setting for the size class, and the
        /// decision is recorded as a <c>mission.architect_sized</c> event so the plan is checked against the same cap.
        /// Returns empty for every other persona.
        /// </summary>
        private async Task<string> BuildArchitectSizingSectionAsync(Mission mission, Vessel vessel, string worktreePath, CancellationToken token)
        {
            if (!String.Equals(mission.Persona, "Architect", StringComparison.OrdinalIgnoreCase)) return String.Empty;
            try
            {
                string? localRoot = HarborCheckoutAddress.IsHarbor(worktreePath) ? null : worktreePath;
                bool isCorrectionRerun = !String.IsNullOrEmpty(mission.Description)
                    && mission.Description.Contains(ArchitectSliceCapCorrectionHeading, StringComparison.Ordinal);
                string sizingDescription = StripArchitectSliceCapCorrection(mission.Description);
                ArchitectSizeProbeResult probe = await ArchitectSizeProbe.MeasureAsync(sizingDescription, localRoot, token).ConfigureAwait(false);
                int cap;
                string source;
                ArchitectSliceCapDecision? recorded = isCorrectionRerun
                    ? await TryReadRecordedArchitectSizingAsync(mission.Id, token).ConfigureAwait(false)
                    : null;
                if (recorded != null)
                {
                    cap = recorded.Cap;
                    source = recorded.Source;
                    probe.Size = recorded.Size;
                }
                else
                {
                    Pipeline? pipeline = await ReadVoyagePipelineAsync(mission.VoyageId, token).ConfigureAwait(false);
                    cap = ArchitectSizeProbe.ResolveSliceCap(_Settings, pipeline, probe.Size, out source);
                    await RecordArchitectSizedAsync(mission, probe, cap, source, token).ConfigureAwait(false);
                }
                int maxMissions = ResolveArchitectMissionLimit(vessel);
                return ArchitectSizeProbe.RenderSection(probe, cap, source, maxMissions);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not size Architect mission " + mission.Id + "; the brief has no Sizing block and the plan uses the Medium cap: " + ex.Message);
                return String.Empty;
            }
        }

        private int ResolveArchitectMissionLimit(Vessel? vessel)
        {
            int maximum = _Settings.Architect.MaxMissionsPerVoyage;
            if (vessel?.ArchitectMaxMissionsPerVoyage.HasValue == true)
                maximum = Math.Max(1, Math.Min(50, vessel.ArchitectMaxMissionsPerVoyage.Value));
            return maximum;
        }

        private async Task RecordArchitectSizedAsync(Mission mission, ArchitectSizeProbeResult probe, int cap, string source, CancellationToken token)
        {
            ArmadaEvent evt = new ArmadaEvent(ArchitectSizedEventType,
                "Architect mission " + mission.Id + " sized " + probe.Size + " (" + probe.Reason + "); slice cap "
                + (cap > 0 ? cap.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none") + " from " + source);
            EventOwnerScope.ApplyFromMission(evt, mission);
            evt.EntityType = "mission";
            evt.EntityId = mission.Id;
            evt.MissionId = mission.Id;
            evt.VesselId = mission.VesselId;
            evt.VoyageId = mission.VoyageId;
            evt.Payload = JsonSerializer.Serialize(new ArchitectSliceCapDecision { Size = probe.Size, Cap = cap, Source = source });
            await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
        }
    }
}
