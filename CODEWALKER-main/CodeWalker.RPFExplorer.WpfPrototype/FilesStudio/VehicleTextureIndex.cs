using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace CodeWalker.RpfExplorer.WpfPrototype;

// vehicles.meta can name a different TXD for the model. Its parent can be
// declared in another pack, and may itself inherit a shared interior.
internal sealed class VehicleTextureIndex
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<string, List<(StudioFile File, string Value)>> aliases = new(Names), parents = new(Names);
    private readonly Dictionary<string, List<StudioFile>> dictionaries = new(Names);
    private readonly HashSet<string> local = new(Names);

    internal void Add(StudioFile file, bool isLocal, string metadata = null)
    {
        if (isLocal) local.Add(file.Source);
        if (metadata == null)
        {
            string key = Path.GetFileNameWithoutExtension(file.LocalName);
            if (!dictionaries.TryGetValue(key, out var files)) dictionaries[key] = files = [];
            files.Add(file);
            return;
        }

        var root = XDocument.Parse(metadata.Trim('\0', '\uFEFF')).Root;
        if (root == null) return;
        foreach (var item in root.Elements().SelectMany(e => e.Elements("Item")))
        {
            Link(aliases, "modelName", "txdName");
            Link(parents, "child", "parent");

            void Link(Dictionary<string, List<(StudioFile, string)>> links, string keyName, string valueName)
            {
                string key = item.Element(keyName)?.Value.Trim(), value = item.Element(valueName)?.Value.Trim();
                if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(value) || Names.Equals(value, "null")) return;
                if (!links.TryGetValue(key, out var list)) links[key] = list = [];
                list.Add((file, value));
            }
        }
    }

    internal StudioFile[] Resolve(StudioFile owner, StudioFile preferred = null)
    {
        var result = new List<StudioFile>();
        var seen = new HashSet<string>(Names);
        string name = Path.GetFileNameWithoutExtension(owner.LocalName);
        if (name.EndsWith("_hi", StringComparison.OrdinalIgnoreCase)) name = name[..^3];
        string key = Pick(aliases, name) ?? name;
        for (int i = 0; key != null && i < 16 && seen.Add(key); i++)
        {
            AddDictionary(key + "+hi");
            AddDictionary(key);
            key = Pick(parents, key) ?? (i == 0 ? Pick(parents, name) : null);
        }
        if (seen.Add("vehshare")) AddDictionary("vehshare");
        return result.ToArray();

        int Rank(StudioFile file)
        {
            var rank = StudioPackSources.Rank(file, owner, local.Contains(file.Source));
            if (rank == 9 && file.Pack.StartsWith("patch", StringComparison.OrdinalIgnoreCase)) return 7;
            return rank;
        }

        string Pick(Dictionary<string, List<(StudioFile File, string Value)>> links, string child)
            => links.TryGetValue(child, out var values)
                ? values.OrderBy(x => Rank(x.File)).ThenByDescending(x => StudioCatalog.ReleaseOrder(x.File.Pack))
                    .ThenBy(x => x.File.FullPath, Names).First().Value : null;

        void AddDictionary(string txd)
        {
            if (!dictionaries.TryGetValue(txd, out var files)) return;
            var best = files.OrderBy(Rank).ThenByDescending(f => StudioCatalog.ReleaseOrder(f.Pack))
                .ThenBy(f => f.FullPath, Names).First();
            if (!Names.Equals(best.FullPath, preferred?.FullPath)) result.Add(best);
        }
    }
}
