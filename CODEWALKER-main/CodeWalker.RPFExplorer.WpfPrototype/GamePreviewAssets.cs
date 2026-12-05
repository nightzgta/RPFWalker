using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal static class GamePreviewAssets
    {
        private static readonly ConcurrentDictionary<(string Archive, long Length, long Stamp, string Folder, bool Gen9), RpfNode> Folders = new();
        private static readonly string[] WeaponArchives =
        {
            @"update\update.rpf|dlc_patch\mpgunrunning\x64\models\cdimages\weapons.rpf",
            @"update\x64\dlcpacks\mpgunrunning\dlc.rpf|x64\models\cdimages\weapons.rpf",
            @"x64e.rpf|models\cdimages\weapons.rpf"
        };

        internal static RpfNode Browse(string game, bool gen9, string relativeArchive, string folder)
        {
            if (string.IsNullOrWhiteSpace(game)) return null;
            var archive = new FileInfo(Path.Combine(game, relativeArchive));
            if (!archive.Exists) return null;
            var key = (archive.FullName, archive.Length, archive.LastWriteTimeUtc.Ticks, folder, gen9);
            if (Folders.TryGetValue(key, out var cached)) return cached;
            if (!RpfNativeBridge.TryBrowseArchive(archive.FullName, folder, game, gen9, out var node, out _)) return null;
            Folders.TryAdd(key, node);
            return node;
        }

        internal static string Extract(string game, bool gen9, string relativeArchive, string selector, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(game)) return null;
            var archive = new FileInfo(Path.Combine(game, relativeArchive));
            if (!archive.Exists) return null;
            var cache = CacheManager.ForSource("game-preview", $"{archive.FullName}.{archive.Length}.{archive.LastWriteTimeUtc.Ticks}.{gen9}");
            var expected = Path.Combine(cache, selector);
            token.ThrowIfCancellationRequested();
            if (File.Exists(expected)) return expected;
            if (!RpfNativeBridge.TryExtractToDirectory(archive.FullName, selector, cache, false, game, gen9,
                token, out var files, out _) || files?.Count != 1) return null;
            token.ThrowIfCancellationRequested();
            return files[0];
        }

        internal static string FindWeaponAttachment(string stem, CancellationToken token)
        {
            var settings = ExplorerSettings.Current;
            var game = settings?.GtaPath;
            var gen9 = settings?.GtaGen9 == true;
            if (string.IsNullOrWhiteSpace(game) || !Directory.Exists(game)) return null;
            foreach (var source in WeaponArchives)
            {
                token.ThrowIfCancellationRequested();
                var separator = source.IndexOf('|');
                var archive = source[..separator];
                var folder = source[(separator + 1)..];
                var node = Browse(game, gen9, archive, folder);
                var model = node?.Files.Find(entry => entry.Name.Equals(stem + ".ydr", StringComparison.OrdinalIgnoreCase));
                if (model == null) continue;
                var local = Extract(game, gen9, archive, model.Path, token);
                if (local == null) continue;
                var texture = node.Files.Find(entry => entry.Name.Equals(stem + ".ytd", StringComparison.OrdinalIgnoreCase));
                if (texture != null) Extract(game, gen9, archive, texture.Path, token);
                return local;
            }
            return null;
        }
    }
}
