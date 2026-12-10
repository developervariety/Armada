namespace Armada.Runtimes
{
    using System.Collections.Generic;
    using System.Text.Json.Serialization;

    /// <summary>
    /// The file-text arguments of a write_file, edit_file or multi_edit call that context compaction can remove.
    /// </summary>
    public sealed class CompactableToolArguments
    {
        #region Public-Members

        /// <summary>Target file path.</summary>
        [JsonPropertyName("file_path")]
        public string? FilePath { get; set; } = null;

        /// <summary>Whole-file content of a write_file call.</summary>
        [JsonPropertyName("content")]
        public string? Content { get; set; } = null;

        /// <summary>Old text of an edit.</summary>
        [JsonPropertyName("old_string")]
        public string? OldString { get; set; } = null;

        /// <summary>New text of an edit.</summary>
        [JsonPropertyName("new_string")]
        public string? NewString { get; set; } = null;

        /// <summary>Edits of a multi_edit call.</summary>
        [JsonPropertyName("edits")]
        public List<CompactableToolArguments>? Edits { get; set; } = null;

        #endregion
    }
}
