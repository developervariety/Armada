namespace Armada.Core.Services
{
    using System;
    using System.IO;

    /// <summary>Resolves declared artifact files and directories within their owning checkout.</summary>
    internal static class SiblingArtifactPath
    {
        internal static string? Resolve(string root, string relativePath)
        {
            if (String.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath)) return null;
            try
            {
                string? resolved = PathContainment.TryResolve(root, relativePath);
                return resolved != null && !String.Equals(Path.TrimEndingDirectorySeparator(resolved),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.Ordinal) ? resolved : null;
            }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (PathTooLongException) { return null; }
        }

        /// <summary>
        /// Whether two paths name the same location, comparing letter case the way the host's default file
        /// system does.
        /// </summary>
        /// <param name="first">A full path.</param>
        /// <param name="second">A full path.</param>
        /// <returns>True when the paths are the same location.</returns>
        internal static bool SameLocation(string first, string second)
        {
            return PathContainment.IsWithinHostCasing(first, second) && PathContainment.IsWithinHostCasing(second, first);
        }

        /// <summary>
        /// Whether two artifact locations overlap: they are the same directory, or either one lies inside the
        /// other. A write, replace or delete at <paramref name="destination"/> refuses an overlap with the source
        /// checkout, because it would change or remove the source tree. Letter case is compared the way the
        /// host's default file system compares it (ignored on Windows and macOS), so a case-only spelling of the
        /// source checkout counts as the same location. A false overlap only refuses the copy; a missed one
        /// would destroy the source, so the wider match is the safe one here.
        /// </summary>
        /// <param name="sourceRoot">The source checkout.</param>
        /// <param name="destination">The location that will be written, replaced or deleted.</param>
        /// <returns>True when the locations overlap.</returns>
        internal static bool Overlaps(string sourceRoot, string destination)
        {
            return PathContainment.IsWithinHostCasing(sourceRoot, destination)
                || PathContainment.IsWithinHostCasing(destination, sourceRoot);
        }

        /// <summary>
        /// Whether <paramref name="root"/> itself, a directory between it and <paramref name="path"/>, or, when
        /// <paramref name="includePath"/> is set, the path itself is a symbolic link. A path can stay inside its
        /// root by text while a linked directory on the way, or a linked root, sends every write through it to
        /// another tree, so a write, replace or delete under the root refuses such a path. The walk stops at the
        /// root: directories above it (such as a system temporary directory reached through a link) are never
        /// read. Only components that exist can be links.
        /// </summary>
        /// <param name="root">The checkout root the path was resolved in.</param>
        /// <param name="path">A full path inside the root.</param>
        /// <param name="includePath">Whether the path itself counts.</param>
        /// <returns>True when the root or a component between the root and the path is a link.</returns>
        internal static bool HasLinkedComponent(string root, string path, bool includePath)
        {
            string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            string current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!PathContainment.IsWithin(normalizedRoot, current)) return true;
            if (!includePath) current = Path.GetDirectoryName(current) ?? normalizedRoot;
            while (current.Length > normalizedRoot.Length && PathContainment.IsWithin(normalizedRoot, current))
            {
                if (IsLink(current)) return true;
                current = Path.GetDirectoryName(current) ?? normalizedRoot;
            }
            return IsLink(normalizedRoot);
        }

        private static bool IsLink(string path)
        {
            // A dangling link does not exist as a directory, so it is read as a file; its target is still read.
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return info.LinkTarget != null;
        }

        internal static SiblingArtifactKindEnum Kind(string? path)
        {
            if (path == null) return SiblingArtifactKindEnum.Missing;
            if (Directory.Exists(path)) return SiblingArtifactKindEnum.Directory;
            return File.Exists(path) ? SiblingArtifactKindEnum.File : SiblingArtifactKindEnum.Missing;
        }
    }
}
