using System.Numerics;
using CodeWalker.RpfExplorer.WpfPrototype;
using static CodeWalker.RpfExplorer.WpfPrototype.StudioKind;

const string root = @"D:\Game\update\x64\dlcpacks";
const string dlc = root + @"\alpha\dlc.rpf";
const string folder = @"dlc.rpf\stream\";
const string male = folder + "mp_m_freemode_01_demo^";
const string female = folder + "mp_f_freemode_01_demo^";

static StudioFile Entry(string name, string archive = dlc) =>
    new(archive, name, StudioCatalog.PackFor(root, archive), 120, 1);
static void Check(bool ok, string description)
{
    if (!ok) throw new Exception(description);
}

string[] timeline = ["x64v.rpf", "mpbeach", "mpChristmas", "mpvalentines", "mpbusiness", "mpbusiness2",
    "mphipster", "mpindependence", "mppilot", "mplts", "mpchristmas2", "mpheist", "mpluxe", "mpluxe2",
    "mpreplay", "mplowrider", "mphalloween", "mpapartment", "mpxmas_604490", "mpsecurity", "mp2023_02", "mp2024_01", "custom"];
Check(timeline.Reverse().OrderBy(StudioCatalog.ReleaseOrder).SequenceEqual(timeline), "release order");
Check(StudioCatalog.ReleaseOrder("mp2025_02_g9ec") == StudioCatalog.ReleaseOrder("mp2025_02"), "Gen9 order");

var vehicleIndex = new VehicleTextureIndex();
var exterior = Entry("exterior.ytd");
var cabin = Entry("cabin.ytd", root + @"\beta\dlc.rpf");
var shared = Entry("vehshare.ytd", @"D:\Game\x64e.rpf");
vehicleIndex.Add(Entry("vehicles.meta"), true, """
    <CVehicleModelInfo__InitDataList>
        <InitDatas><Item><modelName>test</modelName><txdName>exterior</txdName></Item></InitDatas>
        <txdRelationships>
            <Item><child>exterior</child><parent>cabin</parent></Item>
            <Item><child>cabin</child><parent>exterior</parent></Item>
        </txdRelationships>
    </CVehicleModelInfo__InitDataList>
    """);
vehicleIndex.Add(cabin, true);
vehicleIndex.Add(exterior, true);
vehicleIndex.Add(shared, false);
vehicleIndex.Add(Entry("cabin.ytd", @"D:\Game\x64e.rpf"), false);
Check(vehicleIndex.Resolve(Entry("test_hi.yft")).SequenceEqual([exterior, cabin, shared]), "HD alias, cross-pack parent, cycle and shared fallback");
Check(vehicleIndex.Resolve(Entry("test.yft"), exterior).SequenceEqual([cabin, shared]), "preferred dictionary only once");

var txdParents = new Dictionary<uint, uint> { [10] = 20, [20] = 30, [30] = 20 };
Check(StudioCatalog.TextureParents(10, txdParents).SequenceEqual(new uint[] { 20, 30 }), "virtual TXD parents and parent cycle");
Check(!StudioCatalog.TextureParents(99, txdParents).Any(), "unknown TXD");

var placement = new StudioPlacement(new(2, 2, 4), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2), new(10, 20, 30));
Check(Vector3.Distance(placement.Point(new(1, 0, 1)), new(10, 34, -22)) < .0001f, "GTA scale, world rotation, translation, Y up");
Check(Vector3.Distance(placement.Normal(new(1, 0, 1)), Vector3.Normalize(new(0, 1, -2))) < .0001f, "inverse transpose for normal");
Check(new StudioPlacement(Vector3.Zero, default, Vector3.Zero).Point(Vector3.UnitZ) == Vector3.UnitY, "uninitialized transform");

var files = new List<StudioFile>
{
    Entry(male + "hand_002_u_1.ydd"), Entry(male + "hand_diff_002_b_uni.ytd"),
    Entry(male + "hand_diff_002_a_uni.ytd"), Entry(female + "hand_diff_002_c_uni.ytd"),
    Entry(male + "hand_diff_002_d_uni.ytd", root + @"\beta\dlc.rpf"),
    Entry(male + "hand_diff_012_a_uni.ytd"), Entry(female + "p_eyes_002.ydd"),
    Entry(@"dlc.rpf\vehicles\alpha.rpf\sedan.yft"), Entry(@"dlc.rpf\vehicles\alpha.rpf\sedan_hi.yft"),
    Entry(@"dlc.rpf\vehicles\alpha.rpf\sedan.ytd"), Entry(@"dlc.rpf\sedan_mods.rpf\sedan_bumf_1.yft"),
    Entry(folder + "w_ar_example.ydr"), Entry(folder + "w_ar_example_hi.ydr"),
    Entry(folder + "w_ar_example_mag1.ydr"), Entry(folder + "w_at_scope.ydr"),
    Entry(folder + "w_am_case.ydr"), Entry(folder + "prop_bench.yft"), Entry(folder + "mystery.yft"),
    Entry(folder + "move_test.ycd"), Entry(@"dlc.rpf\streamedpeds_ig.rpf\ig_pilot\hand_000_u.ydd"),
    Entry(@"dlc.rpf\pedprops.rpf\a_f_y_tourist_01_p.ydd"),
    new(@"D:\mods\pack\stream\mp_f_freemode_01_foo^jbib_012_u.ydd", "", "pack", 1, 0)
};
var formats = new Dictionary<string, StudioKind>
{
    ["prop_test.YMAP"] = Map, ["w_ar_test.ytyp"] = Archetype, ["ig_one.ybn"] = Collision,
    ["city.ipl"] = Map, ["car.ide"] = Archetype, ["cloud.ypt"] = Particles, ["clip.yvr"] = Recording, ["map.ynv"] = NavMesh, ["city.ynd"] = Roads,
    ["text.gxt2"] = Localization, ["dlc.rpf"] = Archive, ["audio.awc"] = Sound, ["test.ysc"] = Script,
    ["unknown.x-new"] = Other, ["readme"] = Other, ["cars.meta"] = Metadata, ["particle.fxc"] = Shader
};
foreach (var name in formats.Keys) files.Add(Entry(@"dlc.rpf\demo_mods.rpf\" + name));
files.Add(Entry(folder + "a_f_y_beach_01.ydd"));
files.Add(Entry(folder + "a_f_y_beach_01.yft"));
var catalog = StudioCatalog.Build(files, default);
Check(files.Count == catalog.Count && files.ToHashSet().SetEquals(catalog.Select(a => a.File)), "every path including companions");
foreach (var (name, kind) in formats)
{
    var asset = catalog.Single(a => a.File.Name == name);
    Check(asset.Kind == kind && asset.HasPreview == (asset.File.Extension is ".ymap" or ".ytyp"), name + " resource classification");
}
Check(catalog.Single(a => a.File.Name == "readme").File.HasExtension(""), "extensionless files");
Check(catalog.Single(a => a.File.Name == "prop_test.YMAP").File.HasExtension(".ymap"), "case insensitive filter");
Check(catalog.Count(a => a.Kind == HighDetail) == 2, "HD models separately searchable");
Check(catalog.Single(a => a.Kind == PedFragment).File.Name == "a_f_y_beach_01.yft", "paired PED fragment");
var bag = catalog.Single(a => a.Kind == Bag);
Check(bag.File.Pack == "alpha" && bag.Gender == "М", "pack and gender");
Check(bag.File.FullPath == dlc + @"\stream\mp_m_freemode_01_demo^hand_002_u_1.ydd", "archive prefix");
Check(bag.Variants.Length == 2 && bag.Texture.LocalName == "hand_diff_002_a_uni.ytd", "scope, slot, variant order");
Check(catalog.Single(a => a.Kind == Vehicle).Texture.Name == "sedan.ytd", "HD pairing and YTD");
Check(catalog.Single(a => a.Kind == Weapon).File.Name == "w_ar_example.ydr", "weapon and HD pairing");
Check(catalog.Single(a => a.Kind == Glasses).Gender == "Ж" && catalog.Single(a => a.Kind == Top).Gender == "Ж", "FiveM prefix");
Check(catalog.Count(a => a.Kind == Attachment) == 2 && catalog.Count(a => a.Kind == Prop) == 2, "attachments vs objects");
Check(catalog.Count(a => a.Kind == PedPart) == 2, "NPC parts");
Check(catalog.Single(a => a.File.Name == "mystery.yft").Kind == Other, "unknown fragment");
Check(catalog.Count(a => a.Kind == Tuning) == 1 && catalog.Count(a => a.Kind == Animation) == 1, "mods and YCD");
Check(catalog.Count(a => a.Kind == Texture) == 6, "YTDs remain browseable");
Check(StudioCatalog.PackFor(@"D:\Game", @"D:\Game\x64e.rpf") == "x64e.rpf", "base game archive");
Check(StudioCatalog.PackFor(@"D:\Game", dlc) == "alpha", "pack from GTA root");
Check(!StudioCatalog.ValidEntry(@"dlc.rpf\..\outside.ydr") && !StudioCatalog.ValidEntry(@"C:\outside.ydr"), "entry scope");

const string custom = @"C:\Demo Folder\Wardrobe 73";
Check(StudioCatalog.PackFor(custom, custom + @"\dlcpacks\test\dlc.rpf") == "test", "nested DLC");
Check(StudioCatalog.PackFor(custom, custom + @"\assets\other\dlc.rpf") == "other", "pack without dlcpacks");
Check(StudioCatalog.PackFor(custom, custom + @"\metadata.json") == StudioCatalog.RootFiles, "root files are not DLC");
Check(StudioCatalog.PackFor(custom, custom + @"\custom\stream\item.ydd") == "custom", "loose collection");
var clothes = StudioCatalog.Build([
    Entry(male + "jbib_104_u.ydd"), Entry(male + "jbib_diff_104_⟦80⟧_uni.ytd"),
    Entry(male + "jbib_diff_104_⟦81⟧_uni.ytd"), Entry(female + "lowr_009_u.ydd"),
    Entry(folder + "effect.ycd")
], default);
Check(StudioCatalog.WardrobeFirst(clothes) && !StudioCatalog.WardrobeFirst(catalog), "content-aware sort");
Check(clothes[0].Variants.Select(v => v.FullPath).Distinct().Count() == 2, "extended swatches");

string index = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".bin");
var source = new StudioCatalog.Source(dlc, 120, 304);
try
{
    var archive = StudioCatalog.Build(files.Where(f => f.Source == dlc).ToList(), default);
    StudioIndex.Write(index, source, false, archive, default);
    var restored = StudioIndex.Read(index, source, false, 1, default);
    Check(restored.Count == archive.Count, "index count");
    for (int i = 0; i < restored.Count; i++)
    {
        var a = restored[i];
        var b = archive[i];
        Check(a.File.FullPath == b.File.FullPath && a.File.Pack == b.File.Pack && a.Kind == b.Kind &&
              a.Title == b.Title && a.Gender == b.Gender && a.File.Size == b.File.Size &&
              a.Variants.Select(v => v.FullPath).SequenceEqual(b.Variants.Select(v => v.FullPath)), "index round trip");
    }
    Check(StudioIndex.Read(index, source with { Modified = 305 }, false, 1, default) == null, "changed date");
    Check(StudioIndex.Read(index, source with { Size = 121 }, false, 1, default) == null, "changed size");
    Check(StudioIndex.Read(index, source, true, 1, default) == null, "different generation");
    using (var stream = File.OpenWrite(index)) stream.SetLength(stream.Length - 1);
    Check(StudioIndex.Read(index, source, false, 1, default) == null, "truncated index");
    try
    {
        StudioIndex.Write(index, source, false, archive, new CancellationToken(true));
        throw new Exception("write was not cancelled");
    }
    catch (OperationCanceledException) { }
}
finally { File.Delete(index); }
var sandbox = Directory.CreateTempSubdirectory("studio-sources-");
try
{
    string CreatePack(string server, string pack)
    {
        var dir = sandbox.CreateSubdirectory(Path.Combine(server, pack));
        var file = Path.Combine(dir.FullName, "dlc.rpf");
        File.WriteAllBytes(file, []);
        return file;
    }
    var selected = CreatePack("server", "maps");
    var peer = CreatePack("server", "props");
    var unrelated = CreatePack("server-other", "props");
    CreatePack("server", ".rpf-tool-temp");
    var collection = Path.Combine(sandbox.FullName, "server");
    Check(StudioPackSources.Contains(collection, selected), "member of collection");
    Check(!StudioPackSources.Contains(collection, unrelated), "similar sibling name");
    foreach (var path in new[] { selected, Path.GetDirectoryName(selected) })
        Check(StudioPackSources.Siblings(path, [], default).Single().Path == peer, "single pack can use sibling library");
    Check(StudioPackSources.Siblings(collection, [], default).Count == 0, "server isolation");
    var owner = Entry("stream.ytyp", selected);
    var near = Entry("object.ydr", selected);
    var external = Entry("object.ydr", peer);
    Check(StudioPackSources.Rank(near, owner, true) < StudioPackSources.Rank(external, owner, true), "prefer same pack");
    Check(StudioPackSources.Rank(external, owner, true) < StudioPackSources.Rank(near, owner, false), "prefer server override");
    try
    {
        StudioPackSources.Siblings(selected, [], new CancellationToken(true));
        throw new Exception("peer discovery was not cancelled");
    }
    catch (OperationCanceledException) { }
}
finally { sandbox.Delete(recursive: true); }
Console.WriteLine("Studio catalog, source and index checks passed.");
