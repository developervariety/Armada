namespace Armada.Runtimes.Tools
{
    using System;
    using System.Text;

    /// <summary>
    /// The text of a file as an editing tool read it, with the encoding the file was stored in.
    /// Writing the edited text back with <see cref="Encoding"/> keeps a byte order mark and a
    /// UTF-16 or UTF-32 file in the form the file had.
    /// </summary>
    public sealed class TextFileSnapshot
    {
        #region Public-Members

        /// <summary>
        /// Decoded file text without the byte order mark.
        /// </summary>
        public string Content
        {
            get => _Content;
            set => _Content = value ?? throw new ArgumentNullException(nameof(Content));
        }

        /// <summary>
        /// Encoding of the file. Its preamble is the byte order mark the file had, or empty when the file had none.
        /// </summary>
        public Encoding Encoding
        {
            get => _Encoding;
            set => _Encoding = value ?? throw new ArgumentNullException(nameof(Encoding));
        }

        /// <summary>
        /// Whether the file started with a byte order mark.
        /// </summary>
        public bool HasByteOrderMark => _Encoding.GetPreamble().Length > 0;

        #endregion

        #region Private-Members

        private string _Content = String.Empty;
        private Encoding _Encoding = new UTF8Encoding(false, true);

        #endregion
    }
}
