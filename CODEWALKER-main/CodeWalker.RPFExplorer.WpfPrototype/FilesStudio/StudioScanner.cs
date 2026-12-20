using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype;

internal static partial class StudioCatalog
{
    internal static List<StudioAsset> Scan(string root, string gta, bool gen9, IProgress<string> progress,
        List<string> errors, CancellationToken token)
    {
        var files = new List<StudioFile>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
        var sources = Directory.Exists(root) ? Directory.EnumerateFiles(root, "*", options) : new[] { root };
        foreach (string source in sources)
        {
            token.ThrowIfCancellationRequested();
            string ext = Path.GetExtension(source).ToLowerInvariant();
            if ((!Supported(ext) && ext != ".rpf") || source.Contains(".rpf-tool-", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var info = new FileInfo(source);
                var pack = PackFor(root, source);
                long stamp = info.LastWriteTimeUtc.Ticks ^ info.Length;
                if (ext != ".rpf")
                {
                    files.Add(new(source, "", pack, info.Length, stamp));
                    continue;
                }

                progress.Report($"Чтение  ·  {pack}    {files.Count:N0}");
                if (!RpfNativeBridge.TrySearchArchives([source], "", "", "", null, null, gta, gen9, token, out var rows, out var error))
                    throw new IOException(error ?? "Не удалось открыть RPF");
                foreach (var row in rows)
                {
                    token.ThrowIfCancellationRequested();
                    if (row.Type != "directory" && Supported(Path.GetExtension(row.Path).ToLowerInvariant()))
                    {
                        var entry = row.Path.Replace('/', '\\').TrimStart('\\');
                        if (entry.Contains(':') || entry.Split('\\').Any(part => part is "." or "..")) continue;
                        string nestedPack = pack;
                        int index = entry.IndexOf(@"dlcpacks\", StringComparison.OrdinalIgnoreCase);
                        if (index >= 0)
                        {
                            int start = index + 9;
                            int end = entry.IndexOf('\\', start);
                            if (end > start) nestedPack = entry[start..end];
                        }
                        files.Add(new(source, entry, nestedPack, row.Size, stamp));
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { errors.Add(source + " — " + ex.Message); }
        }
        progress.Report($"Группировка  ·  {files.Count:N0}");
        var assets = Build(files, token);
        // Keep patches browsable without making the first screen a row of identical models.
        var ordered = assets.OrderBy(a => a.Kind)
            .ThenBy(a => a.File.Pack.StartsWith("patch", StringComparison.OrdinalIgnoreCase))
            .ThenBy(a => a.Kind == StudioKind.Animation && !a.File.LocalName.StartsWith("move_", StringComparison.OrdinalIgnoreCase))
            .ThenBy(a => a.Kind is >= StudioKind.Bag and <= StudioKind.Decal && a.Gender.Length == 0)
            .ThenBy(a => a.Kind is >= StudioKind.Bag and <= StudioKind.Decal && a.File.LocalName.Contains("_000"))
            .ThenByDescending(a => a.Kind == StudioKind.Bag ? a.File.Size : 0)
            .ThenByDescending(a => a.Kind is >= StudioKind.Bag and <= StudioKind.Decal ? a.Variants.Length : 0)
            .ThenBy(a => a.Title, IgnoreCase).ThenBy(a => a.File.Pack, IgnoreCase);
        // Interleave wardrobe packs so a long run of near-identical drawables doesn't hide other DLCs.
        return ordered.GroupBy(a => a.Kind).SelectMany(group =>
        {
            token.ThrowIfCancellationRequested();
            if (group.Key is < StudioKind.Bag or > StudioKind.Decal) return group.AsEnumerable();
            return group.GroupBy(a => a.File.Pack, IgnoreCase)
                .SelectMany(pack => pack.Select((asset, index) => (asset, index)))
                .OrderBy(item => item.index).Select(item => item.asset);
        }).ToList();
    }

    private static bool Supported(string ext) => ext is ".yft" or ".ydr" or ".ydd" or ".ycd" or ".ytd";
}
