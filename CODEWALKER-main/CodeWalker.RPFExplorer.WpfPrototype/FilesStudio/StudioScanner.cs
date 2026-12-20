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

    internal static IEnumerable<Source> Sources(string root, CancellationToken token, Action<string> warning = null)
    {
        if (!Directory.Exists(root))
        {
            var file = new FileInfo(root);
            yield return new(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
            yield break;
        }

        // Enumerate one directory at a time so an inaccessible child can't silently
        // truncate a game scan and loose model/texture pairs stay in the same batch.
        var folders = new Queue<DirectoryInfo>();
        folders.Enqueue(new(root));
        while (folders.TryDequeue(out var directory))
        {
            token.ThrowIfCancellationRequested();
            FileSystemInfo[] items;
            try { items = directory.GetFileSystemInfos(); }
            catch (Exception ex) when (warning != null && ex is IOException or UnauthorizedAccessException)
            {
                warning(directory.FullName + " — " + ex.Message);
                continue;
            }
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                if (item is DirectoryInfo child)
                {
                    if (child.Name.StartsWith(".rpf-tool-", StringComparison.OrdinalIgnoreCase)) continue;
                    if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        if (warning == null) throw new IOException(child.FullName);
                        warning(child.FullName + " — ссылка на папку");
                        continue;
                    }
                    folders.Enqueue(child);
                }
                else if (item is FileInfo info)
                    yield return new(info.FullName, info.Length, info.LastWriteTimeUtc.Ticks);
            }
        }
    }

    internal static List<StudioAsset> Scan(string root, string gta, bool gen9, IProgress<Batch> progress, List<Source> manifest,
        List<string> errors, CancellationToken token, bool rebuild = false, IEnumerable<Source> selection = null)
    {
        var all = new List<StudioAsset>();
        var timer = Stopwatch.StartNew();
        int published = 0, completed = 0, cached = 0;

        void Warn(string message) { lock (errors) errors.Add(message); }

        void Publish(List<StudioAsset> assets, bool hit, StudioAsset container = null)
        {
            lock (all)
            {
                completed++;
                if (hit) cached++;
                all.AddRange(assets);
                if (container != null) all.Add(container);
                if (all.Count == published || published > 0 && timer.ElapsedMilliseconds < 350) return;
                progress?.Report(new(all.Slice(published, all.Count - published), completed, cached));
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
            foreach (var source in selection ?? Sources(root, token, Warn))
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
            long stamp = info.Modified ^ info.Size;
            string pack = PackFor(root, info.Path);
            var container = Resource(new(info.Path, "", pack, info.Size, stamp));
            try
            {
                string path = null;
                try { path = Path.Combine(CacheManager.ForSource("StudioIndex", info.Path), gen9 ? "gen9.bin" : "legacy.bin"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Write("[Studio] " + ex.Message); }
                if (!rebuild && StudioIndex.Read(path, info, gen9, stamp, token) is { } hit)
                {
                    Publish(hit, true, container);
                    return;
                }
                var issues = new List<string>();
                var assets = ReadArchive(info.Path, pack, stamp, gta, gen9, token, issues);
                foreach (var issue in issues) Warn(info.Path + " — " + issue);
                Publish(assets, false, container);
                if (path == null || issues.Count != 0) return;
                try { StudioIndex.Write(path, info, gen9, assets, token); }
                catch (Exception ex) when (ex is not OperationCanceledException) { AppLog.Write("[Studio] " + ex.Message); }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Warn(info.Path + " — " + ex.Message);
                Publish([container], false);
            }
        });
        token.ThrowIfCancellationRequested();
        // Sort smaller groups separately. Large resource lists use the source order,
        // with explicit title/size sorting always available in the catalog.
        var result = new List<StudioAsset>(all.Count);
        bool wardrobe = WardrobeFirst(all);
        int Priority(StudioKind kind) => !wardrobe ? (int)kind : kind == StudioKind.Top ? -1 :
            kind is >= StudioKind.Bag and <= StudioKind.Decal ? (int)kind : 100 + (int)kind;
        foreach (var group in all.GroupBy(a => a.Kind).OrderBy(g => Priority(g.Key)))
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
            else if (group.Key is StudioKind.Map or StudioKind.Archetype)
            {
                // In the default view mix interiors and exterior scenes, ahead
                // of service layers and legacy text formats. Keep every file.
                result.AddRange(ordered.ThenBy(a => a.Title, IgnoreCase).ThenBy(a => a.File.Pack, IgnoreCase)
                    .GroupBy(WorldLayer).OrderBy(g => g.Key)
                    .SelectMany(g => g.GroupBy(a => a.File.Pack, IgnoreCase)
                        .SelectMany(pack => pack.Select((asset, i) => (asset, i)))
                        .OrderBy(t => t.i).Select((t, i) => (t.asset, row: g.Key < 2 ? i : int.MaxValue)))
                    .OrderBy(item => item.row).Select(item => item.asset));
            }
            else if (group.Key is StudioKind.Texture or StudioKind.Other or StudioKind.Tuning or StudioKind.Prop)
                result.AddRange(group.GroupBy(a => a.File.Source, IgnoreCase).OrderBy(g => g.Key, IgnoreCase).SelectMany(g => g));
            else
                result.AddRange(ordered.ThenBy(a => a.Kind == StudioKind.Animation && !a.File.LocalName.StartsWith("move_", StringComparison.OrdinalIgnoreCase))
                    .ThenBy(a => a.Title, IgnoreCase).ThenBy(a => a.File.Pack, IgnoreCase));
        }
        // Preserve the per-category preference within each release. Unknown custom
        // packs retain their original ordering, with no filesystem date guesses.
        var ranks = result.Select(a => a.File.Pack).Distinct(IgnoreCase)
            .ToDictionary(p => p, ReleaseOrder, IgnoreCase);
        if (ranks.Values.Distinct().Skip(1).Any())
            result = result.GroupBy(a => ranks[a.File.Pack]).OrderBy(release => release.Key)
                .SelectMany(release => release).ToList();
        return result;
    }

    private static int WorldLayer(StudioAsset asset)
    {
        if (!asset.IsWorld) return 4;
        var name = asset.File.LocalName.ToLowerInvariant();
        if (name.EndsWith("_placement.ymap")) return 3;
        if (name.Contains("_interior_") || name.StartsWith("v_int_")) return 0;
        if (name.Contains("_grass_") || name.Contains("lodlights") || name.Contains("distantlights") ||
            name.Contains("occl") || name.Contains("_cargen")) return 3;
        if (asset.Kind == StudioKind.Archetype) return name.Contains("_prop_") ? 1 : 2;
        return name.EndsWith("_strm_0.ymap") && asset.File.Size >= 4096 ? 1 : 2;
    }

    private static List<StudioAsset> ReadArchive(string source, string pack, long stamp, string gta, bool gen9, CancellationToken token, List<string> issues)
    {
        if (!RpfNativeBridge.TrySearchArchives([source], "", "", "", null, null, gta, gen9, token, out var rows, out var error))
            throw new IOException(error ?? "Не удалось открыть RPF");
        var files = new List<StudioFile>(rows.Count);
        var opened = new HashSet<string>(IgnoreCase);
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            var entry = row.Path.Replace('/', '\\').TrimStart('\\');
            if (row.Type == "directory")
            {
                if (entry.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)) opened.Add(entry);
                continue;
            }
            if (!ValidEntry(entry)) { issues.Add("Некорректный путь " + entry); continue; }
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
        // The native reader returns the root directory for each opened nested RPF.
        // A container without that row may have failed even if its parent succeeded.
        foreach (var file in files)
            if (file.Entry.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) && !opened.Contains(file.Entry))
                issues.Add("Не удалось прочитать вложенный архив " + file.Entry);
        var assets = Build(files, token);
        return assets.OrderBy(a => a.Kind).ThenBy(a => a.Title, IgnoreCase).ToList();
    }
}
