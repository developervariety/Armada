namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>Owned staged Check identity, provenance and explicit output coverage; not a live tool response.</summary>
    public sealed class StagedCheckSnapshot
    {
        #region Public-Members

        /// <summary>Wire schema version.</summary>
        public int Version { get; set; } = 1;

        /// <summary>UTC time the snapshot was built.</summary>
        public DateTime SnapshotUtc { get; set; } = default;

        /// <summary>Explicit staged-copy provenance, never a live tool-read claim.</summary>
        public string RecordKind { get; set; } = String.Empty;

        /// <summary>Native Check record identifier.</summary>
        public string CheckId { get; set; } = String.Empty;

        /// <summary>Vessel owning this Check.</summary>
        public string? VesselId { get; set; } = null;

        /// <summary>Mission linked to this Check.</summary>
        public string? MissionId { get; set; } = null;

        /// <summary>Voyage linked to this Check.</summary>
        public string? VoyageId { get; set; } = null;

        /// <summary>Native Check type.</summary>
        public string Type { get; set; } = String.Empty;

        /// <summary>Recorded execution or import source.</summary>
        public string Source { get; set; } = String.Empty;

        /// <summary>Observed Check state at snapshot time.</summary>
        public string Status { get; set; } = String.Empty;

        /// <summary>Exact commit measured by the Check.</summary>
        public string? CommitHash { get; set; } = null;

        /// <summary>Safe command disclosure; redacted or truncated text is not executable proof.</summary>
        public string Command { get; set; } = String.Empty;

        /// <summary>Digest of the original native command, not the displayed command.</summary>
        public string RawCommandSha256 { get; set; } = String.Empty;

        /// <summary>Whether the command is complete or withheld, redacted or truncated.</summary>
        public string CommandDisclosure { get; set; } = String.Empty;

        /// <summary>Observed process exit code, when recorded.</summary>
        public int? ExitCode { get; set; } = null;

        /// <summary>Earlier gate evidence adopted without executing this Check command.</summary>
        public StagedCheckAdoptionSnapshot? Adoption { get; set; } = null;

        /// <summary>Recorded start time, when any command started.</summary>
        public DateTime? StartedUtc { get; set; } = null;

        /// <summary>Recorded completion time.</summary>
        public DateTime? CompletedUtc { get; set; } = null;

        /// <summary>Whether native output exists, is empty, or was not recorded.</summary>
        public string OutputAvailability { get; set; } = String.Empty;

        /// <summary>Character length of the original native output.</summary>
        public int? RawOutputChars { get; set; } = null;

        /// <summary>Digest of original native output; it is not the delivered-copy digest.</summary>
        public string? RawOutputSha256 { get; set; } = null;

        /// <summary>Character length after profile-value and secret redaction.</summary>
        public int? RedactedOutputChars { get; set; } = null;

        /// <summary>Digest of the complete redacted output before head/tail bounds.</summary>
        public string? RedactedOutputSha256 { get; set; } = null;

        /// <summary>Whether privacy rules changed the native output.</summary>
        public bool OutputRedacted { get; set; } = false;

        /// <summary>Whether the complete redacted output, including an empty output, was staged.</summary>
        public bool CompleteOutputStaged { get; set; } = false;

        /// <summary>Explicit complete, bounded-head/tail, or unavailable coverage.</summary>
        public string OutputCoverage { get; set; } = String.Empty;

        /// <summary>Characters delivered from the head of the redacted output.</summary>
        public int? StagedHeadChars { get; set; } = null;

        /// <summary>Characters delivered from the tail when the middle is omitted.</summary>
        public int StagedTailChars { get; set; } = 0;

        /// <summary>Redacted output characters omitted by the snapshot bound.</summary>
        public int OmittedRedactedChars { get; set; } = 0;

        /// <summary>Digest of the delivered body before per-part reader headings.</summary>
        public string StagedBodySha256 { get; set; } = String.Empty;

        /// <summary>Ordered owned output files with exact delivered-byte hashes.</summary>
        public List<StagedCheckOutputPart> OutputParts { get; set; } = new List<StagedCheckOutputPart>();

        #endregion
    }
}
