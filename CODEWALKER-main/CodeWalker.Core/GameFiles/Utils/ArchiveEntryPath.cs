using System;
using System.IO;
using System.Text;

namespace CodeWalker.GameFiles
{
    /// <summary>
    /// Turns a name that came out of an RPF names table into something safe to write to disk.
    ///
    /// Entry names are read verbatim from the archive (RpfFile.ReadHeader: <c>e.Name = namesrdr.ReadString()</c>)
    /// and are only length-limited, never validated. A crafted archive can therefore carry an entry called
    /// <c>..\..\Startup\payload.bat</c>, or a rooted one like <c>C:\Windows\...</c> - and a bare
    /// <see cref="Path.Combine(string,string)"/> would happily write outside the folder the user picked
    /// (a rooted second argument makes Combine discard the first one entirely).
    ///
    /// Every disk write derived from an archive entry name must go through here.
    /// </summary>
    public static class ArchiveEntryPath
    {
        public const string FallbackFileName = "unnamed";

        /// <summary>
        /// Reduces an entry name to a single, valid file name. Directory separators, invalid characters and
        /// control characters are escaped in a reversible <c>_0xNNNN_</c> form rather than dropped, so the
        /// extracted file can still be matched back to its archive entry. Relative specifiers ("." / "..")
        /// and trailing dots/spaces - which Windows strips silently - are neutralised.
        /// </summary>
        public static string SafeFileName(string name)
        {
            if (string.IsNullOrEmpty(name)) return FallbackFileName;

            var invalid = Path.GetInvalidFileNameChars();
            var safe = new StringBuilder(name.Length);
            foreach (var c in name)
            {
                if (char.IsControl(c) || Array.IndexOf(invalid, c) >= 0)
                {
                    safe.Append("_0x");
                    safe.Append(((int)c).ToString("X4"));
                    safe.Append('_');
                }
                else
                {
                    safe.Append(c);
                }
            }

            var result = safe.ToString();

            //"." and ".." contain no invalid characters but still walk the directory tree
            if ((result == ".") || (result == "..")) return FallbackFileName;

            //Windows silently drops trailing dots and spaces, which can turn "a..." into ".."
            result = result.TrimEnd('.', ' ');
            if (string.IsNullOrWhiteSpace(result)) return FallbackFileName;

            return result;
        }

        /// <summary>
        /// Combines <paramref name="rootDirectory"/> with a sanitised <paramref name="entryName"/> and
        /// verifies the result really is inside the root before returning it.
        /// </summary>
        /// <exception cref="InvalidDataException">The name escapes <paramref name="rootDirectory"/>.</exception>
        public static string CombineSafe(string rootDirectory, string entryName)
        {
            if (string.IsNullOrEmpty(rootDirectory))
            {
                throw new ArgumentException("Output folder is required.", nameof(rootDirectory));
            }

            var combined = Path.Combine(rootDirectory, SafeFileName(entryName));
            if (!IsContainedIn(rootDirectory, combined))
            {
                throw new InvalidDataException(
                    "Archive entry name \"" + entryName + "\" resolves outside the chosen folder and was not written.");
            }
            return combined;
        }

        /// <summary>
        /// Rebuilds an entry's folder structure under <paramref name="rootDirectory"/>, sanitising every
        /// segment. Use this instead of <see cref="CombineSafe"/> when extracting many entries: flattening
        /// them onto their file name alone makes same-named files from different folders silently overwrite
        /// each other (two vehshare.ytd in one archive, for instance).
        /// </summary>
        /// <exception cref="InvalidDataException">The path escapes <paramref name="rootDirectory"/>.</exception>
        public static string CombineSafeRelative(string rootDirectory, string entryPath)
        {
            if (string.IsNullOrEmpty(rootDirectory))
            {
                throw new ArgumentException("Output folder is required.", nameof(rootDirectory));
            }
            if (string.IsNullOrWhiteSpace(entryPath)) return CombineSafe(rootDirectory, null);

            var segments = entryPath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            var combined = rootDirectory;
            var any = false;
            foreach (var segment in segments)
            {
                var trimmed = segment.Trim();
                //"." and ".." never contribute a real folder level
                if ((trimmed.Length == 0) || (trimmed == ".") || (trimmed == "..")) continue;
                combined = Path.Combine(combined, SafeFileName(trimmed));
                any = true;
            }

            if (!any) return CombineSafe(rootDirectory, null);

            if (!IsContainedIn(rootDirectory, combined))
            {
                throw new InvalidDataException(
                    "Archive entry path \"" + entryPath + "\" resolves outside the chosen folder and was not written.");
            }
            return combined;
        }

        /// <summary>
        /// True when <paramref name="candidatePath"/> resolves to something strictly inside
        /// <paramref name="rootDirectory"/>. Used as the final containment check before a write.
        /// </summary>
        public static bool IsContainedIn(string rootDirectory, string candidatePath)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory)) return false;
            if (string.IsNullOrWhiteSpace(candidatePath)) return false;

            string root;
            string candidate;
            try
            {
                root = Path.GetFullPath(rootDirectory);
                candidate = Path.GetFullPath(candidatePath);
            }
            catch
            {
                return false; //unresolvable path: treat as unsafe
            }

            if (root.Length == 0) return false;
            if (root[root.Length - 1] != Path.DirectorySeparatorChar)
            {
                root += Path.DirectorySeparatorChar;
            }

            return candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
    }
}
