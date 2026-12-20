using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype;

internal static class VehicleTextureLibrary
{
    internal static VehicleTextureIndex Build(ExplorerSettings settings, string root, List<StudioAsset> entries, CancellationToken token)
    {
        var index = new VehicleTextureIndex();
        var loader = new StudioPreview(settings);
        string gta = settings.GtaPath;
        bool game = Directory.Exists(gta);
        bool inGame = game && StudioPackSources.Contains(gta, root);
        var errors = new List<string>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Include(entries, !inGame);
        if (!inGame)
        {
            var peers = StudioPackSources.Siblings(root, errors, token);
            if (peers.Count > 0) Include(StudioCatalog.Scan(root, gta, settings.GtaGen9, null, [], errors, token, selection: peers), true);
        }
        if (game && !Path.TrimEndingDirectorySeparator(gta).Equals(Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
        {
            var sources = StudioCatalog.Sources(gta, token, errors.Add).Where(s =>
                s.Path.Contains(@"\dlcpacks\", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(s.Path).ToLowerInvariant() is "common.rpf" or "update.rpf" or "update2.rpf" or "x64e.rpf" or "x64w.rpf");
            Include(StudioCatalog.Scan(gta, gta, settings.GtaGen9, null, [], errors, token, selection: sources), false);
        }
        if (errors.Count > 0) AppLog.Write("[Vehicle textures] " + errors[0]);
        return index;

        void Include(IEnumerable<StudioAsset> assets, bool local)
        {
            foreach (var asset in assets)
            {
                token.ThrowIfCancellationRequested();
                var f = asset.File;
                bool meta = f.Name.Equals("vehicles.meta", StringComparison.OrdinalIgnoreCase);
                if ((!meta && !f.HasExtension(".ytd")) || !paths.Add(f.FullPath)) continue;
                try { index.Add(f, local, meta ? Encoding.UTF8.GetString(loader.Read(f, token)) : null); }
                catch (Exception ex) when (ex is not OperationCanceledException) { errors.Add(f.FullPath + " " + ex.Message); }
            }
        }
    }

    private static readonly object gate = new();
    private static (string Path, bool Gen9, long Stamp, VehicleTextureIndex Index) cached;

    // Standalone viewer has no open Studio catalog. Reuse the game's archive
    // manifests and include the selected mod archive or loose siblings.
    internal static StudioFile[] ForViewer(string archive, string source, string model, CancellationToken token)
    {
        if (!model.EndsWith(".yft", StringComparison.OrdinalIgnoreCase)) return [];
        try
        {
            var settings = ExplorerSettings.Current;
            string gta = settings.GtaPath;
            string path = File.Exists(archive) ? archive : File.Exists(source) ? source : model;
            bool game = Directory.Exists(gta) && StudioPackSources.Contains(gta, path);
            string root = game ? gta : File.Exists(archive) ? archive : Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(root)) return [];
            string entry = File.Exists(archive) ? source ?? Path.GetFileName(model) : "";
            var owner = new StudioFile(path, entry, StudioCatalog.PackFor(root, path), 0, 0);
            if (game)
            {
                long stamp = File.GetLastWriteTimeUtc(Path.Combine(gta, "update", "update.rpf")).Ticks;
                lock (gate)
                {
                    if (cached.Path != gta || cached.Gen9 != settings.GtaGen9 || cached.Stamp != stamp)
                        cached = (gta, settings.GtaGen9, stamp, Build(settings, path, [], token));
                    return cached.Index.Resolve(owner);
                }
            }
            var entries = File.Exists(archive)
                ? StudioCatalog.Scan(root, gta, settings.GtaGen9, null, [], [], token)
                : Directory.EnumerateFiles(root).Where(p => p.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileName(p).Equals("vehicles.meta", StringComparison.OrdinalIgnoreCase))
                    .Select(p => StudioCatalog.Resource(new(p, "", owner.Pack, 0, File.GetLastWriteTimeUtc(p).Ticks))).ToList();
            return Build(settings, root, entries, token).Resolve(owner);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLog.Write("[Vehicle textures] " + ex.Message);
            return [];
        }
    }

    private static readonly Dictionary<(string Path, long Stamp, bool Gen9), Texture[]> textures = new();

    internal static Texture[] Read(StudioFile file, CancellationToken token)
    {
        var settings = ExplorerSettings.Current;
        var key = (file.FullPath, file.Stamp, settings.GtaGen9);
        lock (textures)
            if (textures.TryGetValue(key, out var hit)) return hit;
        try
        {
            var resource = new StudioPreview(settings).Resource(file, token);
            var result = YtdTextureDecoder.GetTextures(YtdTextureDecoder.LoadYtd(file.LocalName, resource)).ToArray();
            if (resource.Data.Length <= 32 * 1024 * 1024)
                lock (textures)
                {
                    if (textures.Count >= 6) textures.Remove(textures.Keys.First());
                    textures[key] = result;
                }
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLog.Write("[Vehicle textures] " + file.FullPath + " " + ex.Message);
            return [];
        }
    }
}
