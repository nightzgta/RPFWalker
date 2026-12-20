using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype;

internal enum StudioKind
{
    All, Favorites, Vehicle, Weapon, Ped, Animation, Prop, Bag, Top, Pants, Shoes, Hat, Mask, Glasses,
    Accessory, Under, Vest, Hair, Torso, Head, Decal, PedPart, Tuning, Attachment, Texture, HighDetail, PedFragment,
    Map, Archetype, Collision, NavMesh, Roads, Recording, Manifest, Particles, Shader, Cutscene,
    Sound, AudioData, Video, Interface, Images, Localization, Script, Metadata, Config, Archive, Other
}

internal sealed class StudioFile(string source, string entry, string pack, long size, long stamp)
{
    public string Source { get; } = source;
    public string Entry { get; } = entry;
    public string Pack { get; } = pack;
    public long Size { get; } = size;
    public long Stamp { get; } = stamp;
    private string fullPath, name;
    internal string FullPath => fullPath ??= DisplayPath(Source, Entry);
    internal string Name => name ??= Path.GetFileName(Entry.Length == 0 ? Source : Entry);
    internal string Extension => Path.GetExtension(Entry.Length == 0 ? Source : Entry).ToLowerInvariant();
    internal bool HasExtension(string extension) => Path.GetExtension((Entry.Length == 0 ? Source : Entry).AsSpan())
        .Equals(extension.AsSpan(), StringComparison.OrdinalIgnoreCase);
    internal string Format => Extension.Length > 0 ? Extension[1..].ToUpperInvariant() : "Без расширения";
    internal string SizeLabel => Size switch
    {
        >= 1073741824 => $"{Size / 1073741824d:N2} ГБ",
        >= 1048576 => $"{Size / 1048576d:N2} МБ",
        >= 1024 => $"{Size / 1024d:N1} КБ",
        _ => $"{Size:N0} Б"
    };
    // Keep the native entry unmodified for extraction, but don't repeat the physical archive in the UI.
    private static string DisplayPath(string source, string entry)
    {
        if (entry.Length == 0) return source;
        var prefix = Path.GetFileName(source) + "\\";
        if (entry.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) entry = entry[prefix.Length..];
        return source + "\\" + entry;
    }

    // FiveM prefixes separate otherwise identical drawable names in one stream folder.
    internal string LocalName => Name[(Name.LastIndexOf('^') + 1)..];
    internal string Scope => FullPath[..^LocalName.Length];
}

internal sealed class StudioAsset
{
    public StudioFile File { get; init; }
    public StudioKind Kind { get; init; }
    public string Gender { get; init; }
    public string Title { get; init; }
    public StudioFile[] Variants { get; init; } = [];
    internal bool IsWorld => File.Extension is ".ymap" or ".ytyp";
    internal bool HasPreview => File.Extension is ".ymap" or ".ytyp" or ".yft" or ".ydr" or ".ydd" or ".ycd" or ".ytd";
    public int Selection { get; set; }
    public StudioFile Texture => Variants.ElementAtOrDefault(Selection);
}

internal static partial class StudioCatalog
{
    private static readonly Regex Component = new(@"^(p_head|p_eyes|p_ears|p_lwrist|p_rwrist|jbib|lowr|hand|feet|berd|hair|head|accs|teef|task|decl|uppr)_(\d{3,4})(?:_[a-z0-9]+)?(?:_(\d+))?$", RegexOptions.Compiled);
    private static readonly Regex Gender = new(@"(?:^|[\\^_])mp_([mf])_freemode_01(?:$|[\\^_])", RegexOptions.Compiled);
    private static readonly Regex Ped = new(@"^(?:[asug]_[mf]_[myo]_|a_c_|ig_|csb?_|mp_[mf]_|player_(zero|one|two)$)", RegexOptions.Compiled);
    private static readonly Regex Gun = new(@"^w_(pi|ar|sr|sb|mg|lr|sg|ex|me|sl)_", RegexOptions.Compiled);
    private static readonly Regex Attachment = new(@"^w_at_|^w_.*_(mag|boxmag|clip|barrel|camo|scope|supp|grip|stock|muzzle|flsh|sight|slide|shell|drum)(\d|_|$)", RegexOptions.Compiled);
    private static readonly Regex ObjectName = new(@"(^|_)(prop|props|object|obj|propset)_|^v_(res|ret|ind|serv|med|ilev|club|corp|kitch|tre|fx)_", RegexOptions.Compiled);
    private static readonly Regex Diffuse = new(@"^(.+)_diff_(\d{3,4})(?:_|$)", RegexOptions.Compiled);
    private static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;

    internal static bool ValidEntry(string entry) => entry.Length != 0 && !entry.StartsWith('\\') &&
        !entry.Contains('/') && !entry.Contains(':') && !entry.Contains('\0') &&
        !entry.StartsWith(@".\") && !entry.StartsWith(@"..\") && !entry.Contains(@"\.\") && !entry.Contains(@"\..\") &&
        entry != "." && entry != ".." && !entry.EndsWith(@"\.") && !entry.EndsWith(@"\..");

    internal sealed record Source(string Path, long Size, long Modified);

    // Release chronology differs from dlclist.xml (e.g. Business loads before Christmas).
    // Updated packs and their Gen9 equivalents share their release slot.
    private static readonly Dictionary<string, int> Releases = (
        "mpbeach mpchristmas mpvalentines mpbusiness mpbusiness2 mphipster mpindependence mppilot mplts " +
        "spupgrade mppatchesng patchday1ng patchday2ng mpchristmas2 patchday2bng mpheist patchday3ng patchday4ng " +
        "mpluxe patchday5ng mpluxe2 patchday6ng mpreplay patchday7ng mplowrider mphalloween patchday8ng " +
        "mpapartment mpxmas_604490 mpjanuary2016 mpvalentines2 patchday9ng mplowrider2 mpexecutive patchday10ng " +
        "mpstunt patchday11ng mpbiker patchday12ng mpimportexport patchday13ng mpspecialraces patchday14ng " +
        "mpgunrunning patchday15ng mpsmuggler patchday16ng mpchristmas2017 patchday17ng mpassault mpairraces " +
        "patchday18ng mpbattle patchday19ng mpchristmas2018 patchday20ng mpvinewood patchday21ng mpheist3 " +
        "patchday22ng mpsum patchday23ng mpheist4 patchday24ng mptuner patchday25ng mpsecurity patchday26ng " +
        "mpg9ec patchdayg9ecng mpsum2 patchday27ng mpchristmas3 patchday28ng")
        .Split(' ').Select((key, index) => (key, index)).ToDictionary(x => x.key, x => x.index + 1, StringComparer.OrdinalIgnoreCase);

    internal static bool BaseArchive(string pack) => pack.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)
        && (pack.StartsWith("x64", StringComparison.OrdinalIgnoreCase) || pack.StartsWith("update", StringComparison.OrdinalIgnoreCase)
            || pack.Equals("common.rpf", StringComparison.OrdinalIgnoreCase));

    internal static int ReleaseOrder(string pack)
    {
        if (BaseArchive(pack) || pack.Equals("basegame", StringComparison.OrdinalIgnoreCase)) return 0;
        if (Releases.TryGetValue(pack, out int original)) return original;
        var name = pack.Replace("_g9ec", "", StringComparison.OrdinalIgnoreCase)
            .Replace("g9ecng", "ng", StringComparison.OrdinalIgnoreCase);
        if (Releases.TryGetValue(name, out int rank)) return rank;
        int prefix = name.StartsWith("mp", StringComparison.OrdinalIgnoreCase) ? 2 :
            name.StartsWith("patch", StringComparison.OrdinalIgnoreCase) ? 5 : 0;
        if (prefix != 0 && name.Length == prefix + 7 && name[prefix + 4] == '_' &&
            int.TryParse(name.AsSpan(prefix, 4), out int year) && year >= 2023 &&
            int.TryParse(name.AsSpan(prefix + 5), out int part) && part >= 0)
            return year * 100 + part;
        return int.MaxValue;
    }

    internal static IEnumerable<uint> TextureParents(uint hash, IReadOnlyDictionary<uint, uint> parents)
    {
        if (!parents.ContainsKey(hash)) yield break;
        var visited = new HashSet<uint> { hash };
        while (parents.TryGetValue(hash, out hash) && hash != 0 && visited.Add(hash) && visited.Count <= 16)
            yield return hash;
    }

    internal const string RootFiles = "Файлы в корне";

    internal static string PackFor(string root, string source)
    {
        if (!source.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) &&
            IgnoreCase.Equals(Path.GetDirectoryName(source), Path.TrimEndingDirectorySeparator(root))) return RootFiles;
        var segments = source.Split('\\');
        int dlc = Array.FindLastIndex(segments, s => IgnoreCase.Equals(s, "dlcpacks"));
        if (dlc >= 0 && dlc + 2 < segments.Length) return segments[dlc + 1];
        if (IgnoreCase.Equals(Path.GetFileName(source), "dlc.rpf") && Path.GetFileName(Path.GetDirectoryName(source)) is { Length: > 0 } parentName)
            return parentName;
        if (source.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)) return Path.GetFileName(source);
        var relative = Path.GetRelativePath(root, source).Split('\\');
        string parent = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        if (relative.Length > 1 && !IgnoreCase.Equals(relative[0], "stream") && !IgnoreCase.Equals(relative[0], "data")) return relative[0];
        return string.IsNullOrEmpty(parent) ? root : parent;
    }

    // A folder of wearable models often contains a handful of accessory YCDs.
    // Lead with representative models without relying on folder or server names.
    internal static bool WardrobeFirst(IEnumerable<StudioAsset> assets)
    {
        int clothes = 0, others = 0;
        foreach (var a in assets)
        {
            if (a.Kind is >= StudioKind.Bag and <= StudioKind.Decal) clothes++;
            else if (a.Kind is StudioKind.Vehicle or StudioKind.Weapon or StudioKind.Ped or StudioKind.Animation or
                StudioKind.Prop or StudioKind.PedPart or StudioKind.Tuning or StudioKind.Attachment or
                StudioKind.HighDetail or StudioKind.PedFragment or StudioKind.Map or StudioKind.Archetype
                || (a.Kind == StudioKind.Other && a.HasPreview)) others++;
        }
        return clothes > others;
    }

    private static StudioKind ResourceKind(string ext) => ext switch
    {
        ".ymap" or ".ipl" => StudioKind.Map,
        ".ytyp" or ".ide" => StudioKind.Archetype,
        ".ybn" => StudioKind.Collision,
        ".ynv" => StudioKind.NavMesh,
        ".ynd" => StudioKind.Roads,
        ".yvr" or ".ywr" => StudioKind.Recording,
        ".ymf" or ".manifest" => StudioKind.Manifest,
        ".ypt" => StudioKind.Particles,
        ".fxc" or ".sps" => StudioKind.Shader,
        ".cut" => StudioKind.Cutscene,
        ".awc" or ".wav" or ".mp3" or ".ogg" or ".flac" => StudioKind.Sound,
        ".rel" or ".dat54" or ".dat151" or ".dat150" or ".dat149" or ".dat10" or ".dat4" or ".dat15" => StudioKind.AudioData,
        ".bik" or ".bk2" or ".mp4" or ".webm" => StudioKind.Video,
        ".gfx" or ".swf" => StudioKind.Interface,
        ".png" or ".dds" or ".bmp" or ".jpg" or ".jpeg" or ".tga" or ".webp" or ".gif" => StudioKind.Images,
        ".gxt2" or ".gxt" => StudioKind.Localization,
        ".ysc" or ".csc" or ".lua" or ".js" or ".cs" => StudioKind.Script,
        ".ymt" or ".meta" or ".pso" => StudioKind.Metadata,
        ".xml" or ".json" or ".ini" or ".cfg" or ".txt" or ".list" or ".dat" => StudioKind.Config,
        ".rpf" => StudioKind.Archive,
        _ => StudioKind.Other
    };

    internal static StudioAsset Resource(StudioFile file) => new()
    {
        File = file, Kind = ResourceKind(file.Extension), Gender = "",
        Title = Path.GetFileNameWithoutExtension(file.Name) is { Length: > 0 } title ? title : file.Name
    };

    internal static List<StudioAsset> Build(List<StudioFile> files, CancellationToken token)
    {
        var paths = files.Where(f => f.Name.EndsWith(".yft", StringComparison.OrdinalIgnoreCase) ||
            f.Name.EndsWith(".ydd", StringComparison.OrdinalIgnoreCase) || f.Name.EndsWith(".ydr", StringComparison.OrdinalIgnoreCase))
            .Select(f => f.FullPath).ToHashSet(IgnoreCase);
        var textures = new Dictionary<string, StudioFile>(IgnoreCase);
        var colors = new Dictionary<string, List<StudioFile>>(IgnoreCase);
        foreach (var file in files)
        {
            if (!file.Name.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase)) continue;
            textures[file.FullPath] = file;
            if (!file.LocalName.Contains("_diff_", StringComparison.OrdinalIgnoreCase)) continue;
            var diff = Diffuse.Match(Path.GetFileNameWithoutExtension(file.LocalName).ToLowerInvariant());
            if (!diff.Success) continue;
            string key = file.Scope + diff.Groups[1].Value + "_" + diff.Groups[2].Value;
            if (!colors.TryGetValue(key, out var group)) colors[key] = group = new();
            group.Add(file);
        }

        var assets = new List<StudioAsset>(files.Count);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            string ext = file.Extension;
            // Do this before name heuristics: e.g. prop_*.ytyp is an archetype dictionary.
            if (ext is not (".ydd" or ".ydr" or ".yft" or ".ytd" or ".ycd"))
            {
                assets.Add(Resource(file));
                continue;
            }
            string stem = Path.GetFileNameWithoutExtension(file.LocalName).ToLowerInvariant();
            string scope = ext is ".ytd" or ".ycd" ? "" : file.Scope;
            string folder = scope.ToLowerInvariant();
            bool hi = stem.EndsWith("_hi", StringComparison.Ordinal);
            string core = hi ? stem[..^3] : stem;
            bool pair = ext == ".yft" && paths.Contains(scope + core + (hi ? "" : "_hi") + ext);
            var component = ext == ".ydd" ? Component.Match(stem) : Match.Empty;
            var sex = scope.Length > 0 ? Gender.Match(folder) :
                Gender.Match((file.Entry.Length == 0 ? file.Source : file.Entry).ToLowerInvariant());
            string gender = sex.Success ? (sex.Groups[1].Value == "m" ? "М" : "Ж") : "";
            string label = null;
            StudioKind kind;
            StudioFile[] variants = [];
            if (ext == ".ytd") kind = StudioKind.Texture;
            else if (ext == ".ycd") kind = StudioKind.Animation;
            else
            {
                if (component.Success)
                {
                    string slot = component.Groups[1].Value, id = component.Groups[2].Value;
                    bool npc = !sex.Success && (folder.Contains("peds") || folder.Contains(@"\player_") || folder.Contains(@"\ig_"));
                    (kind, label) = Slot(slot, npc);
                    label += " " + id;
                    if (component.Groups[3].Success) label += " · " + component.Groups[3].Value;
                    if (colors.TryGetValue(scope + slot + "_" + id, out var group))
                        variants = group.OrderBy(f => f.Name, IgnoreCase).ToArray();
                }
                else if (folder.Contains(@"_mods.rpf\") || folder.Contains(@"\vehiclemods\") || folder.Contains(@"\vehicle_mods\") || folder.Contains(@"\car_mods\") || folder.EndsWith(@"_mods\")) kind = StudioKind.Tuning;
                else if (core.StartsWith("w_am_", StringComparison.Ordinal) || core.EndsWith("_rocket", StringComparison.Ordinal)) kind = StudioKind.Prop;
                else if (Attachment.IsMatch(core)) kind = StudioKind.Attachment;
                else if (Gun.IsMatch(core)) kind = StudioKind.Weapon;
                else if (ObjectName.IsMatch(stem) || folder.Contains(@"props.rpf\") && !folder.Contains("pedprops")) kind = StudioKind.Prop;
                else if (ext == ".ydd" && (folder.Contains(@"pedprops.rpf\") || stem.EndsWith("_p", StringComparison.Ordinal) && Ped.IsMatch(stem))) kind = StudioKind.PedPart;
                else if ((ext is ".ydd" or ".yft") && (Ped.IsMatch(stem) || folder.Contains("componentpeds_") || folder.Contains("streamedpeds") || folder.Contains(@"\peds\") || folder.Contains(@"cutspeds.rpf\")))
                {
                    kind = ext == ".yft" && paths.Contains(scope + core + ".ydd") ? StudioKind.PedFragment : StudioKind.Ped;
                }
                else if (ext == ".yft" && (pair || folder.Contains(@"vehicles.rpf\") || folder.Contains(@"\vehicles\"))) kind = StudioKind.Vehicle;
                else kind = StudioKind.Other;

                // An HD companion is a level of detail, not another vehicle or weapon.
                if (hi && (kind is StudioKind.Vehicle or StudioKind.Weapon or StudioKind.Attachment or StudioKind.Prop) && paths.Contains(scope + core + ext))
                    kind = StudioKind.HighDetail;
                if (variants.Length == 0 && (textures.TryGetValue(scope + stem + ".ytd", out var same) ||
                    textures.TryGetValue(scope + core + ".ytd", out same) || textures.TryGetValue(scope + core + "+hi.ytd", out same)))
                    variants = [same];
            }
            string title = label ?? (kind switch
            {
                StudioKind.Vehicle => stem.ToUpperInvariant(),
                StudioKind.Weapon => Gun.Replace(stem, "").Replace('_', ' '),
                _ => stem.Replace('_', ' ')
            });
            assets.Add(new StudioAsset { File = file, Kind = kind, Gender = gender, Variants = variants,
                Title = title.Length > 0 ? char.ToUpperInvariant(title[0]) + title[1..] : file.Name });
        }
        return assets;
    }

    private static (StudioKind, string) Slot(string slot, bool npc) => slot switch
    {
        "p_head" => (StudioKind.Hat, "Головной убор"),
        "p_eyes" => (StudioKind.Glasses, "Очки"),
        "p_ears" => (StudioKind.Accessory, "Серьги"),
        "p_lwrist" or "p_rwrist" => (StudioKind.Accessory, "Запястье"),
        "head" => (StudioKind.Head, "Голова"),
        "hair" => (StudioKind.Hair, "Причёска"),
        "jbib" => (StudioKind.Top, "Верх"),
        "lowr" => (StudioKind.Pants, "Низ"),
        "feet" => (StudioKind.Shoes, "Обувь"),
        "uppr" => (StudioKind.Torso, "Торс"),
        "decl" => (StudioKind.Decal, "Нашивка"),
        _ when npc => (StudioKind.PedPart, slot),
        "hand" => (StudioKind.Bag, "Сумка / парашют"),
        "berd" => (StudioKind.Mask, "Маска"),
        "teef" => (StudioKind.Accessory, "Аксессуар"),
        "accs" => (StudioKind.Under, "Поддёвка"),
        "task" => (StudioKind.Vest, "Бронежилет"),
        _ => (StudioKind.PedPart, slot)
    };
}
