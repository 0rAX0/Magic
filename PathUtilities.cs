using System;
using System.IO;
using System.Text.RegularExpressions;

namespace Magic
{
    internal static class PathUtilities
    {
        // A drive letter followed by a separator, or a network share. "C:games" and "\games" are relative.
        private static readonly Regex AbsolutePathPattern =
            new Regex(@"^(?:[a-z]:[\\/]|[\\/]{2}[^\\/])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool IsAbsolute(string path)
        {
            return path != null && AbsolutePathPattern.IsMatch(path);
        }

        public static string Normalize(string path)
        {
            var trimmed = Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // A drive root keeps its separator: "C:" alone means the current folder on C:.
            return trimmed.EndsWith(":", StringComparison.Ordinal)
                ? trimmed + Path.DirectorySeparatorChar
                : trimmed;
        }

        // The root must already be normalized.
        public static bool IsSameOrUnder(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            string normalizedPath;
            try
            {
                normalizedPath = Normalize(path);
            }
            catch (Exception)
            {
                return false;
            }

            var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            return string.Equals(normalizedPath, root, StringComparison.OrdinalIgnoreCase) ||
                   normalizedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
    }
}
