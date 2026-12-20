using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.RpfExplorer.WpfPrototype;

internal static partial class StudioCatalog
{
    internal sealed record Batch(List<StudioAsset> Added, int Completed, int Cached);

    internal static IEnumerable<Source> Sources(string root, CancellationToken token)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
        IEnumerable<FileInfo> sources = Directory.Exists(root)
            ? new DirectoryInfo(root).EnumerateFiles("*", options) : [new FileInfo(root)];
        foreach (var info in sources)
        {
            token.ThrowIfCancellationRequested();
            string ext = info.Extension.ToLowerInvariant();
            if ((ext == ".rpf" || Supported(ext)) && !info.FullName.Contains(".rpf-tool-", StringComparison.OrdinalIgnoreCase))
                yield return new(info.FullName, info.Length, info.LastWriteTimeUtc.Ticks);
        }
    }

    internal static List<StudioAsset> Scan(string root, string gta, bool gen9, IProgress<Batch> progress, List<Source> manifest,
        List<string> errors, CancellationToken token, bool rebuild = false)
    {
        var all = new List<StudioAsset>();
        var timer = Stopwatch.StartNew();
        int published = 0, completed = 0, cached = 0;

        void Publish(List<StudioAsset> assets, bool hit)
        {
            lock (all)
            {
                completed++;
                if (hit) cached++;
                all.AddRange(assets);
                if (all.Count == published || published > 0 && timer.ElapsedMilliseconds < 350) return;
                progress.Report(new(all.Slice(published, all.Count - published), completed, cached));
                published = all.Count;
                timer.Restart();
            }
        }

        // Filesystem enumeration returns each directory's files together. Keep
        // companion dictionaries in scope while streaming loose mod packs too.
        IEnumerable<Source> Archives()
        {
            var loose = new List<StudioFile>();
            string directory = null;
            foreach (var source in Sources(root, token))
            {
                manifest.Add(source);
                if (source.Path.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
                {
                    yield return source;
                    continue;
                }
                string folder = Path.GetDirectoryName(source.Path);
                if (directory != null && !IgnoreCase.Equals(directory, folder))
                {
                    Publish(Build(loose, token), false);
                    loose.Clear();
                }
                directory = folder;
                loose.Add(new(source.Path, "", PackFor(root, source.Path), source.Size, source.Modified ^ source.Size));
            }
            if (loose.Count > 0) Publish(Build(loose, token), false);
        }

        var parallel = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 3) };
        Parallel.ForEach(Archives(), parallel, info =>
        {
            try
            {
                long stamp = info.Modified ^ info.Size;
                string path = null;
                try { path = Path.Combine(CacheManager.ForSource("StudioIndex", info.Path), gen9 ? "gen9.bin" : "legacy.bin"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Write("[Studio] " + ex.Message); }
                if (!rebuild && StudioIndex.Read(path, info, gen9, stamp, token) is { } hit)
                {
                    Publish(hit, true);
                    return;
                }
                var assets = ReadArchive(info.Path, PackFor(root, info.Path), stamp, gta, gen9, token);
                Publish(assets, false);
                if (path == null) return;
                try { StudioIndex.Write(path, info, gen9, assets, token); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Write("[Studio] " + ex.Message); }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (errors) errors.Add(info.Path + " — " + ex.Message);
            }
        });
        token.ThrowIfCancellationRequested();
        // Sort smaller groups separately. Large resource lists use the source order,
        // with explicit title/size sorting always available in the catalog.
        var result = new List<StudioAsset>(all.Count);
        foreach (var group in all.GroupBy(a => a.Kind).OrderBy(g => g.Key))
        {
            token.ThrowIfCancellationRequested();
            var ordered = group.OrderBy(a => a.File.Pack.StartsWith("patch", StringComparison.OrdinalIgnoreCase));
            if (group.Key is >= StudioKind.Bag and <= StudioKind.Decal)
            {
                result.AddRange(ordered.ThenBy(a => a.Gender.Length == 0).ThenBy(a => a.File.LocalName.Contains("_000"))
                    .ThenByDescending(a => a.Kind == StudioKind.Bag ? a.File.Size : 0)
                    .ThenByDescending(a => a.Variants.Length).ThenBy(a => a.Title, IgnoreCase).ThenBy(a => a.File.Pack, IgnoreCase)
                    .GroupBy(a => a.File.Pack, IgnoreCase)
                    .SelectMany(pack => pack.Select((asset, index) => (asset, index)))
                    .OrderBy(item => item.index).Select(item => item.asset));
            }
            else if (group.Key is StudioKind.Texture or StudioKind.Other or StudioKind.Tuning or StudioKind.Prop)
                result.AddRange(group.GroupBy(a => a.File.Source, IgnoreCase).OrderBy(g => g.Key, IgnoreCase).SelectMany(g => g));
            else
                result.AddRange(ordered.ThenBy(a => a.Kind == StudioKind.Animation && !a.File.LocalName.StartsWith("move_", StringComparison.OrdinalIgnoreCase))
                    .ThenBy(a => a.Title, IgnoreCase).ThenBy(a => a.File.Pack, IgnoreCase));
        }
        return result;
    }

    private static List<StudioAsset> ReadArchive(string source, string pack, long stamp, string gta, bool gen9, CancellationToken token)
    {
        if (!RpfNativeBridge.TrySearchArchives([source], "", "", "", null, null, gta, gen9, token, out var rows, out var error))
            throw new IOException(error ?? "Не удалось открыть RPF");
        var files = new List<StudioFile>();
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (row.Type == "directory" || !Supported(Path.GetExtension(row.Path).ToLowerInvariant())) continue;
            var entry = row.Path.Replace('/', '\\').TrimStart('\\');
            if (!ValidEntry(entry)) continue;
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
        var assets = Build(files, token);
        return assets.OrderBy(a => a.Kind).ThenBy(a => a.Title, IgnoreCase).ToList();
    }

    private static bool Supported(string ext) => ext is ".yft" or ".ydr" or ".ydd" or ".ycd" or ".ytd";
}
