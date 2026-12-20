using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype;

// One lazy, read-only dependency index per catalog generation. Keep only the
// identifiers from each YTYP, not its Meta blocks or its full interior graph.
internal sealed class StudioWorldIndex
{
    internal sealed record Definition(StudioFile File, uint Name, uint Asset, uint Dictionary, uint Texture,
        bool Fragment, bool Interior, float Radius)
    {
        internal static Definition From(StudioFile file, Archetype a) =>
            new(file, a.BaseArchetypeDef.name.Hash, a.Hash.Hash, a.DrawableDict.Hash, a.TextureDict.Hash,
                a.BaseArchetypeDef.assetType == rage__fwArchetypeDef__eAssetType.ASSET_TYPE_FRAGMENT,
                a is MloArchetype, a.BSRadius);
    }

    private readonly Dictionary<(uint, string), StudioFile> files = new();
    private readonly Dictionary<uint, Definition> types = new();
    private readonly Dictionary<(uint, string), List<StudioFile>> duplicates = new();
    private readonly Dictionary<uint, List<Definition>> overrides = new();
    private readonly StudioPreview loader;
    private readonly Dictionary<uint, uint> parents = new();
    private readonly HashSet<string> localSources = new(StringComparer.OrdinalIgnoreCase);
    internal bool IsLocal(StudioFile file) => localSources.Contains(file.Source);

    internal StudioWorldIndex(StudioPreview loader, List<StudioAsset> entries, string root, ExplorerSettings settings, bool rebuild, CancellationToken token)
    {
        this.loader = loader;
        var catalogs = new List<List<StudioAsset>> { entries };
        string gta = settings.GtaPath;
        var errors = new List<string>();
        bool hasGame = Directory.Exists(gta);
        bool inGame = hasGame && StudioPackSources.Contains(gta, root);
        if (!inGame)
        {
            // A standalone dlc.rpf may use a prop library in another pack.
            // Only search sibling DLCs, never other source-picker entries.
            var peers = StudioPackSources.Siblings(root, errors, token);
            if (peers.Count > 0)
                catalogs.Add(StudioCatalog.Scan(root, gta, settings.GtaGen9, null, [], errors, token, rebuild, peers));
            foreach (var catalog in catalogs)
                foreach (var item in catalog) localSources.Add(item.File.Source);
        }
        if (hasGame && !Path.TrimEndingDirectorySeparator(Path.GetFullPath(gta))
            .Equals(Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
            catalogs.Add(StudioCatalog.Scan(gta, gta, settings.GtaGen9, null, [], errors, token));
        if (errors.Count > 0) AppLog.Write("[Studio World] " + errors[0]);

        var libraries = new List<StudioFile>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var catalog in catalogs)
        foreach (var item in catalog)
        {
            token.ThrowIfCancellationRequested();
            var file = item.File;
            var ext = file.Extension;
            if (ext is (".ymt" or ".meta") && file.LocalName.ToLowerInvariant() is ("gtxd.ymt" or "mph4_gtxd.ymt" or "gtxd.meta"))
            {
                ReadParents(file, token);
                continue;
            }
            if (ext is not (".ydr" or ".yft" or ".ydd" or ".ytd" or ".ytyp")) continue;
            if (catalogs.Count > 1 && !paths.Add(file.FullPath)) continue;
            if (ext == ".ytyp") { libraries.Add(file); continue; }
            var key = (JenkHash.GenHash(Path.GetFileNameWithoutExtension(file.LocalName).ToLowerInvariant()), ext);
            if (files.TryAdd(key, file)) continue;
            if (!duplicates.TryGetValue(key, out var list)) duplicates[key] = list = [files[key]];
            list.Add(file);
        }

        foreach (var archive in libraries.GroupBy(f => f.Source, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var group = archive.OrderBy(f => f.Entry, StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var def in Definitions(group, settings.GtaGen9, rebuild, token))
            {
                Add(def.Name, def);
                if (def.Asset != def.Name) Add(def.Asset, def);
            }
        }
    }

    private void ReadParents(StudioFile file, CancellationToken token)
    {
        try
        {
            var gtxd = new GtxdFile();
            gtxd.Load(loader.Read(file, token), new RpfBinaryFileEntry { Name = file.LocalName, NameLower = file.LocalName.ToLowerInvariant() });
            if (gtxd.TxdRelationships == null) return;
            foreach (var (child, parent) in gtxd.TxdRelationships)
                parents.TryAdd(JenkHash.GenHash(child.ToLowerInvariant()), JenkHash.GenHash(parent.ToLowerInvariant()));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLog.Write($"[Studio World] {file.FullPath}  {ex.Message}");
        }
    }

    internal IEnumerable<StudioFile> Dictionaries(StudioFile dictionary)
    {
        if (dictionary == null) yield break;
        yield return dictionary;
        var hash = JenkHash.GenHash(Path.GetFileNameWithoutExtension(dictionary.LocalName).ToLowerInvariant());
        foreach (var id in StudioCatalog.TextureParents(hash, parents))
            if (Find(id, ".ytd", dictionary) is { } parent) yield return parent;
    }

    private List<Definition> Definitions(StudioFile[] group, bool gen9, bool rebuild, CancellationToken token)
    {
        string path = null;
        var definitions = new List<Definition>();
        try
        {
            path = Path.Combine(CacheManager.ForSource("StudioIndex", group[0].Source),
                gen9 ? "world-gen9-v1.bin" : "world-legacy-v1.bin");
            if (!rebuild && File.Exists(path))
            {
                using var input = new BinaryReader(File.OpenRead(path));
                if (input.ReadInt64() == group[0].Stamp && input.ReadInt32() == group.Length)
                {
                    foreach (var file in group)
                    {
                        token.ThrowIfCancellationRequested();
                        if (input.ReadString() != file.Entry) throw new InvalidDataException();
                        int count = input.ReadInt32();
                        if (count < 0 || count > (input.BaseStream.Length - input.BaseStream.Position) / 22)
                            throw new InvalidDataException();
                        for (int i = 0; i < count; i++)
                            definitions.Add(new(file, input.ReadUInt32(), input.ReadUInt32(), input.ReadUInt32(),
                                input.ReadUInt32(), input.ReadBoolean(), input.ReadBoolean(), input.ReadSingle()));
                    }
                    if (input.BaseStream.Position == input.BaseStream.Length) return definitions;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException)
        {
            AppLog.Write("[Studio World] " + ex.Message);
        }

        definitions.Clear();
        foreach (var file in group)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (var a in ReadTypes(file, token)) definitions.Add(Definition.From(file, a));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                path = null; // Retry incomplete libraries on the next scan.
                AppLog.Write($"[Studio World] {file.FullPath}  {ex.Message}");
            }
        }
        if (path == null) return definitions;
        try
        {
            string temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                using (var output = new BinaryWriter(File.Create(temp)))
                {
                    output.Write(group[0].Stamp);
                    output.Write(group.Length);
                    int start = 0;
                    foreach (var file in group)
                    {
                        token.ThrowIfCancellationRequested();
                        output.Write(file.Entry);
                        int end = start;
                        while (end < definitions.Count && definitions[end].File == file) end++;
                        output.Write(end - start);
                        for (; start < end; start++)
                        {
                            var d = definitions[start];
                            output.Write(d.Name);
                            output.Write(d.Asset);
                            output.Write(d.Dictionary);
                            output.Write(d.Texture);
                            output.Write(d.Fragment);
                            output.Write(d.Interior);
                            output.Write(d.Radius);
                        }
                    }
                }
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write("[Studio World] " + ex.Message);
        }
        return definitions;
    }

    private void Add(uint hash, Definition def)
    {
        if (hash == 0 || types.TryAdd(hash, def)) return;
        if (!overrides.TryGetValue(hash, out var list)) overrides[hash] = list = [types[hash]];
        list.Add(def);
    }

    internal Archetype[] ReadTypes(StudioFile file, CancellationToken token)
    {
        var resource = loader.Resource(file, token);
        var library = new YtypFile();
        library.Load(resource.Data, resource.CreateEntry(file.LocalName));
        return library.AllArchetypes ?? [];
    }

    private StudioFile Best(IEnumerable<StudioFile> candidates, StudioFile owner) =>
        candidates.OrderBy(f => StudioPackSources.Rank(f, owner, IsLocal(f)))
            .ThenBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase).First();

    internal Definition Resolve(uint hash, StudioFile owner) =>
        overrides.TryGetValue(hash, out var list)
            ? list.OrderBy(a => StudioPackSources.Rank(a.File, owner, IsLocal(a.File)))
                .ThenBy(a => a.File.FullPath, StringComparer.OrdinalIgnoreCase).First()
            : types.GetValueOrDefault(hash);

    private StudioFile Find(uint hash, string extension, StudioFile owner) =>
        duplicates.TryGetValue((hash, extension), out var list) ? Best(list, owner) : files.GetValueOrDefault((hash, extension));

    internal StudioFile Model(Definition def)
    {
        if (def.Dictionary != 0 && Find(def.Dictionary, ".ydd", def.File) is { } dictionary) return dictionary;
        return Find(def.Asset, def.Fragment ? ".yft" : ".ydr", def.File)
            ?? Find(def.Asset, def.Fragment ? ".ydr" : ".yft", def.File);
    }

    internal StudioFile Texture(Definition def, StudioFile model)
    {
        // A YTYP can refer to a virtual TXD. Its parent in gtxd.ymt is
        // meaningful even when the child has no physical YTD on disk.
        var hash = def.Texture != 0 ? def.Texture : def.Asset;
        if (Find(hash, ".ytd", model) is { } own) return own;
        foreach (var id in StudioCatalog.TextureParents(hash, parents))
            if (Find(id, ".ytd", model) is { } parent) return parent;
        return hash != def.Asset ? Find(def.Asset, ".ytd", model) : null;
    }
}
