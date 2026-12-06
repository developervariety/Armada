namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>One bounded readable staged output file with its delivered-byte identity.</summary>
    public sealed class StagedCheckOutputPart
    {
        #region Public-Members

        /// <summary>Dock-relative path written through the existing owned workspace writer.</summary>
        public string RelativePath { get; set; } = String.Empty;

        /// <summary>SHA256 of the exact delivered file, including its reader heading.</summary>
        public string Sha256 { get; set; } = String.Empty;

        /// <summary>UTF-8 byte length of the exact delivered file.</summary>
        public int Bytes { get; set; } = 0;

        #endregion
    }
}
