using CodeWalker.ModernImaging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Fast lazy-indexed store for compact portable shared vehicle textures
    /// (GTAV vehshare* + server-common vehicle material/trim/wheel/brand YTDs).
    /// Reads only the small header directory on first lookup (< 3 ms) and decodes
    /// individual compressed entries on demand.
    /// </summary>
    internal static class SharedVehicleTextureStore
    {
        private const string PackMagic = "RPFV";
        private static readonly object Sync = new object();
        private static bool initialized;
        private static string resolvedPackPath;
        private static Dictionary<string, PackEntry> entriesByKey;
        private static readonly Dictionary<string, NativeTexturePixels> decodedCache =
            new Dictionary<string, NativeTexturePixels>(StringComparer.OrdinalIgnoreCase);

        private sealed class PackEntry
        {
            public string Key { get; init; }
            public string SourceName { get; init; }
            public int Width { get; init; }
            public int Height { get; init; }
            public long Offset { get; init; }
            public int Length { get; init; }
        }

        public static bool TryResolve(string textureName, out NativeTexturePixels pixels, out string sourceName)
        {
            pixels = null;
            sourceName = string.Empty;
            var key = ModelTextureMatcher.NormalizeTextureKey(textureName);
            if (string.IsNullOrEmpty(key)) return false;

            EnsureInitialized();
            if (entriesByKey == null || !entriesByKey.TryGetValue(key, out var entry))
            {
                return false;
            }

            sourceName = entry.SourceName;
            lock (Sync)
            {
                if (decodedCache.TryGetValue(key, out pixels)) return pixels != null;
            }

            try
            {
                byte[] encodedBytes;
                using (var fs = new FileStream(resolvedPackPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    fs.Seek(entry.Offset, SeekOrigin.Begin);
                    encodedBytes = new byte[entry.Length];
                    var read = 0;
                    while (read < encodedBytes.Length)
                    {
                        var n = fs.Read(encodedBytes, read, encodedBytes.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read != encodedBytes.Length) return false;
                }

                using var ms = new MemoryStream(encodedBytes, writable: false);
                var (bgra, width, height) = RasterImage.ReadBgra(ms);
                if (width <= 16 && height <= 16 && ShouldDarkenWhitePlaceholder(key) && IsMostlyWhite(bgra))
                {
                    // Some shared packs store a flat white vertex-tinted placeholder for black tires/trim; keep it dark charcoal.
                    for (var i = 0; i + 3 < bgra.Length; i += 4)
                    {
                        bgra[i + 0] = 28;
                        bgra[i + 1] = 26;
                        bgra[i + 2] = 25;
                        bgra[i + 3] = 255;
                    }
                }
                pixels = new NativeTexturePixels(width, height, bgra);

                lock (Sync)
                {
                    if (decodedCache.Count > 512) decodedCache.Clear();
                    decodedCache[key] = pixels;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool ShouldDarkenWhitePlaceholder(string normalizedKey)
        {
            if (string.IsNullOrWhiteSpace(normalizedKey)) return false;
            return string.Equals(normalizedKey, "black", StringComparison.OrdinalIgnoreCase) ||
                   normalizedKey.IndexOf("black", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   normalizedKey.IndexOf("antichrome", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   normalizedKey.IndexOf("charcoal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   normalizedKey.IndexOf("carbon", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   normalizedKey.IndexOf("tire", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   normalizedKey.IndexOf("tyre", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   normalizedKey.IndexOf("tread", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   normalizedKey.IndexOf("sidewall", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   normalizedKey.IndexOf("rubber", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsMostlyWhite(byte[] bgra)
        {
            if (bgra == null || bgra.Length < 4) return false;
            var step = Math.Max(4, (bgra.Length / 64) * 4);
            for (var i = 0; i + 3 < bgra.Length; i += step)
            {
                if (bgra[i] <= 210 || bgra[i + 1] <= 210 || bgra[i + 2] <= 210)
                {
                    return false;
                }
            }
            return true;
        }

        private static void EnsureInitialized()
        {
            if (initialized) return;
            lock (Sync)
            {
                if (initialized) return;
                initialized = true;
                entriesByKey = new Dictionary<string, PackEntry>(StringComparer.OrdinalIgnoreCase);

                var packPath = LocatePackFile();
                if (string.IsNullOrEmpty(packPath) || !File.Exists(packPath)) return;
                resolvedPackPath = packPath;

                try
                {
                    using var fs = new FileStream(packPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var reader = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);
                    var magic = Encoding.ASCII.GetString(reader.ReadBytes(4));
                    if (magic != PackMagic) return;
                    var version = reader.ReadInt32();
                    if (version != 1) return;
                    var count = reader.ReadInt32();
                    for (var i = 0; i < count; i++)
                    {
                        var key = reader.ReadString();
                        var source = reader.ReadString();
                        var w = reader.ReadInt32();
                        var h = reader.ReadInt32();
                        var offset = reader.ReadInt64();
                        var len = reader.ReadInt32();
                        if (!string.IsNullOrEmpty(key) && len > 0 && !entriesByKey.ContainsKey(key))
                        {
                            entriesByKey[key] = new PackEntry
                            {
                                Key = key,
                                SourceName = source,
                                Width = w,
                                Height = h,
                                Offset = offset,
                                Length = len
                            };
                        }
                    }
                }
                catch
                {
                    entriesByKey.Clear();
                }
            }
        }

        private static string LocatePackFile()
        {
            var packaged = Path.Combine(PackagedAssets.DirectoryPath, "SharedVehicleTextures", "vehshare_portable.rpfpack");
            if (File.Exists(packaged)) return packaged;
            const string Relative = @"PortableAssets\SharedVehicleTextures\vehshare_portable.rpfpack";
            var asmDir = Path.GetDirectoryName(typeof(SharedVehicleTextureStore).Assembly.Location);
            foreach (var root in new[] { asmDir, AppContext.BaseDirectory, Environment.CurrentDirectory })
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                var dir = new DirectoryInfo(root);
                for (var depth = 0; depth < 6 && dir != null; depth++)
                {
                    var candidate = Path.Combine(dir.FullName, Relative);
                    if (File.Exists(candidate)) return candidate;
                    var codeWalkerCandidate = Path.Combine(dir.FullName, "CODEWALKER-main", Relative);
                    if (File.Exists(codeWalkerCandidate)) return codeWalkerCandidate;
                    dir = dir.Parent;
                }
            }
            return null;
        }
    }
}
