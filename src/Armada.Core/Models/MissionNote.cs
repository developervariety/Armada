namespace Armada.Core.Models
{
    using System;
    using Armada.Core.Enums;

    /// <summary>
    /// A typed note attached to a mission. Notes hold orchestration text (review feedback, reviewer guidance, handoff
    /// notes, blocked-verifier findings) that the captain's brief renders after the mission description.
    /// </summary>
    public class MissionNote
    {
        #region Public-Members

        /// <summary>
        /// Note id.
        /// </summary>
        public string Id
        {
            get => _Id;
            set => _Id = String.IsNullOrWhiteSpace(value) ? throw new ArgumentNullException(nameof(Id)) : value;
        }

        /// <summary>
        /// Mission the note belongs to.
        /// </summary>
        public string MissionId { get; set; } = String.Empty;

        /// <summary>
        /// Note kind.
        /// </summary>
        public MissionNoteKindEnum Kind { get; set; } = MissionNoteKindEnum.OrchestratorNote;

        /// <summary>
        /// Key that makes the note unique within its mission and kind.
        /// </summary>
        public string NoteKey { get; set; } = String.Empty;

        /// <summary>
        /// Note text as the brief renders it.
        /// </summary>
        public string Content { get; set; } = String.Empty;

        /// <summary>
        /// Creation time.
        /// </summary>
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Last update time.
        /// </summary>
        public DateTime LastUpdateUtc { get; set; } = DateTime.UtcNow;

        #endregion

        #region Private-Members

        private string _Id = Constants.IdGenerator.GenerateKSortable(Constants.MissionNoteIdPrefix, 24);

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        public MissionNote()
        {
        }

        /// <summary>
        /// Instantiate a note for a mission.
        /// </summary>
        /// <param name="missionId">Mission id.</param>
        /// <param name="kind">Note kind.</param>
        /// <param name="noteKey">Key unique within the mission and kind.</param>
        /// <param name="content">Note text.</param>
        public MissionNote(string missionId, MissionNoteKindEnum kind, string noteKey, string content)
        {
            MissionId = missionId ?? throw new ArgumentNullException(nameof(missionId));
            Kind = kind;
            NoteKey = noteKey ?? throw new ArgumentNullException(nameof(noteKey));
            Content = content ?? throw new ArgumentNullException(nameof(content));
        }

        #endregion
    }
}
