using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal static class CacheManager
    {
        private const long DefaultMaxBytes = 2L * 1024 * 1024 * 1024;
        private static long maxBytes = DefaultMaxBytes;
        private static TimeSpan maxAge = TimeSpan.FromDays(14);
        public static string Root { get; } = Path.Combine(Path.GetTempPath(), "RpfExplorerWpf");

        public static long MaxBytes => maxBytes;
        public static TimeSpan MaxAge => maxAge;

        public static void Configure(int limitMb, int maxAgeDays)
        {
            maxBytes = Math.Clamp((long)Math.Max(64, limitMb) * 1024 * 1024, 64L * 1024 * 1024, 64L * 1024 * 1024 * 1024);
            maxAge = TimeSpan.FromDays(Math.Clamp(maxAgeDays, 1, 365));
        }

        public static string ForSource(string category, string sourcePath)
        {
            var identity = Path.GetFullPath(sourcePath ?? string.Empty).ToLowerInvariant();
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).Substring(0, 24);
            var path = Path.Combine(Root, SafeName(category), hash); Directory.CreateDirectory(path); return path;
        }

        public static Task CleanupAsync() => Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(Root)) return; var root = Path.GetFullPath(Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var directories = Directory.EnumerateDirectories(Root, "*", SearchOption.AllDirectories).Select(path => new DirectoryInfo(path)).OrderByDescending(info => info.FullName.Length).ToList();
                foreach (var info in directories.Where(info => DateTime.UtcNow - info.LastWriteTimeUtc > maxAge)) DeleteSafe(info.FullName, root);
                var categoryRoots = Directory.Exists(Root) ? Directory.EnumerateDirectories(Root).Select(path => new DirectoryInfo(path)).ToList() : new List<DirectoryInfo>();
                var entries = categoryRoots.SelectMany(category => category.EnumerateDirectories()).Select(directory => new { Directory = directory, Bytes = Size(directory) }).OrderBy(item => item.Directory.LastWriteTimeUtc).ToList();
                var total = entries.Sum(item => item.Bytes); foreach (var entry in entries) { if (total <= maxBytes) break; DeleteSafe(entry.Directory.FullName, root); total -= entry.Bytes; }
            }
            catch { }
        });

        private static long Size(DirectoryInfo directory) { try { return directory.EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length); } catch { return 0; } }
        private static void DeleteSafe(string path, string root) { try { var full = Path.GetFullPath(path); if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && Directory.Exists(full)) Directory.Delete(full, true); } catch { } }
        private static string SafeName(string value) => new string((value ?? "cache").Where(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_').ToArray());
    }
}
