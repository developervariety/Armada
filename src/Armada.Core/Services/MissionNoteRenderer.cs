namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Renders a mission's brief from its stored description and its typed notes. Handoff notes come before the
    /// description; a blocked-verifier finding, reviewer guidance and review feedback follow it, in that order. When a
    /// typed note of a kind exists, a legacy section of the same kind written into the description is left out, so a
    /// mission whose description still holds an older section never shows two.
    /// </summary>
    public static class MissionNoteRenderer
    {
        #region Public-Members

        /// <summary>
        /// Marker that opens a review-feedback section.
        /// </summary>
        public const string ReviewFeedbackMarker = "<!-- ARMADA:REVIEW-FEEDBACK -->";

        /// <summary>
        /// Marker that opens a reviewer-guidance section.
        /// </summary>
        public const string ReviewerGuidanceMarker = "<!-- ARMADA:REVIEWER-GUIDANCE -->";

        /// <summary>
        /// Key of a mission's single review-feedback note.
        /// </summary>
        public const string ReviewFeedbackKey = "review-feedback";

        /// <summary>
        /// Key of a mission's single reviewer-guidance note.
        /// </summary>
        public const string ReviewerGuidanceKey = "reviewer-guidance";

        /// <summary>
        /// Key of a mission's single blocked-verifier finding note.
        /// </summary>
        public const string BlockedVerifierFindingKey = "blocked-verifier-finding";

        #endregion

        #region Private-Members

        private const string _SectionSeparator = "\n\n---\n\n";

        #endregion

        #region Public-Methods

        /// <summary>
        /// Render the brief from a description and its notes.
        /// </summary>
        /// <param name="description">Stored mission description; may be null.</param>
        /// <param name="notes">Typed notes of the mission; may be null.</param>
        /// <returns>The brief a captain reads.</returns>
        public static string Render(string? description, IReadOnlyList<MissionNote>? notes)
        {
            string body = description ?? String.Empty;
            if (notes == null || notes.Count == 0) return body;

            MissionNote? finding = Latest(notes, MissionNoteKindEnum.BlockedVerifierFinding);
            MissionNote? guidance = Latest(notes, MissionNoteKindEnum.ReviewerGuidance);
            MissionNote? feedback = Latest(notes, MissionNoteKindEnum.ReviewFeedback);
            if (feedback != null) body = StripMarkerSection(body, ReviewFeedbackMarker);
            if (guidance != null) body = StripMarkerSection(body, ReviewerGuidanceMarker);
            if (finding != null) body = StripMarkerSection(body, MissionRestartService.BlockedFindingHeading);

            StringBuilder sb = new StringBuilder();
            List<MissionNote> handoff = notes
                .Where(n => n.Kind == MissionNoteKindEnum.OrchestratorNote && !String.IsNullOrWhiteSpace(n.Content))
                .OrderByDescending(n => n.CreatedUtc)
                .ThenByDescending(n => n.Id, StringComparer.Ordinal)
                .ToList();
            foreach (MissionNote note in handoff)
            {
                sb.Append(note.Content.TrimEnd()).Append("\n\n");
            }

            sb.Append(body);
            if (finding != null) AppendSection(sb, finding.Content, "\n\n");
            if (guidance != null) AppendSection(sb, ReviewerGuidanceMarker + "\n" + guidance.Content, _SectionSeparator);
            if (feedback != null) AppendSection(sb, ReviewFeedbackMarker + "\n" + feedback.Content, _SectionSeparator);
            return sb.ToString();
        }

        /// <summary>
        /// Render a mission's brief from the notes already loaded on it.
        /// </summary>
        /// <param name="mission">Mission.</param>
        /// <returns>The brief a captain reads.</returns>
        public static string Render(Mission mission)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            return Render(mission.Description, mission.TypedNotes);
        }

        /// <summary>
        /// Load a mission's typed notes onto it. A driver without typed notes leaves the mission's notes empty.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="mission">Mission to load.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The loaded notes.</returns>
        public static async Task<List<MissionNote>> LoadAsync(DatabaseDriver database, Mission mission, CancellationToken token = default)
        {
            if (database == null) throw new ArgumentNullException(nameof(database));
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            List<MissionNote> notes = database.MissionNotes == null || String.IsNullOrWhiteSpace(mission.Id)
                ? new List<MissionNote>()
                : await database.MissionNotes.EnumerateByMissionAsync(mission.Id, token).ConfigureAwait(false);
            mission.TypedNotes = notes;
            return notes;
        }

        /// <summary>
        /// Read a mission's brief as a captain reads it: the stored description with its typed notes.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="mission">Mission.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The brief.</returns>
        public static async Task<string> EffectiveDescriptionAsync(DatabaseDriver database, Mission mission, CancellationToken token = default)
        {
            List<MissionNote> notes = await LoadAsync(database, mission, token).ConfigureAwait(false);
            return Render(mission.Description, notes);
        }

        /// <summary>
        /// Remove a section that starts at a marker, and any separator line before it, from the end of a text.
        /// </summary>
        /// <param name="text">Text; may be null.</param>
        /// <param name="marker">Marker that opens the section.</param>
        /// <returns>The text before the section.</returns>
        public static string StripMarkerSection(string? text, string marker)
        {
            string current = text ?? String.Empty;
            int index = current.IndexOf(marker, StringComparison.Ordinal);
            if (index < 0) return current;
            string kept = current.Substring(0, index).TrimEnd();
            if (kept.EndsWith("---", StringComparison.Ordinal)) kept = kept.Substring(0, kept.Length - 3).TrimEnd();
            return kept;
        }

        #endregion

        #region Private-Methods

        private static MissionNote? Latest(IReadOnlyList<MissionNote> notes, MissionNoteKindEnum kind)
        {
            MissionNote? latest = null;
            foreach (MissionNote note in notes)
            {
                if (note.Kind != kind || String.IsNullOrWhiteSpace(note.Content)) continue;
                if (latest == null || note.LastUpdateUtc >= latest.LastUpdateUtc) latest = note;
            }

            return latest;
        }

        private static void AppendSection(StringBuilder sb, string section, string separator)
        {
            string trimmed = sb.ToString().TrimEnd();
            sb.Clear().Append(trimmed);
            if (sb.Length > 0) sb.Append(separator);
            sb.Append(section);
        }

        #endregion
    }
}
