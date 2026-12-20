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
var catalog = StudioCatalog.Build(files, default);
var bag = catalog.Single(a => a.Kind == Bag);
Check(bag.File.Pack == "alpha" && bag.Gender == "М", "pack and gender");
Check(bag.File.FullPath == dlc + @"\stream\mp_m_freemode_01_demo^hand_002_u_1.ydd", "archive prefix");
Check(bag.Variants.Length == 2 && bag.Texture.LocalName == "hand_diff_002_a_uni.ytd", "scope, slot, variant order");
Check(catalog.Single(a => a.Kind == Vehicle).Texture.Name == "sedan.ytd", "HD pairing and YTD");
Check(catalog.Single(a => a.Kind == Weapon).File.Name == "w_ar_example.ydr", "weapon and HD pairing");
Check(catalog.Single(a => a.Kind == Glasses).Gender == "Ж" && catalog.Single(a => a.Kind == Top).Gender == "Ж", "FiveM prefix");
Check(catalog.Count(a => a.Kind == Attachment) == 2 && catalog.Count(a => a.Kind == Prop) == 2, "attachments vs objects");
Check(catalog.Count(a => a.Kind == PedPart) == 2, "NPC parts");
Check(catalog.Single(a => a.Kind == Other).File.Name == "mystery.yft", "unknown fragment");
Check(catalog.Count(a => a.Kind == Tuning) == 1 && catalog.Count(a => a.Kind == Animation) == 1, "mods and YCD");
Check(catalog.Count(a => a.Kind == Texture) == 6, "YTDs remain browseable");
Check(catalog.Where(a => a.UseVehicleViewer).Select(a => a.File.Name).Order()
    .SequenceEqual(new[] { "mystery.yft", "sedan.yft" }), "native vehicle viewer for cars and unclassified YFTs only");
Console.WriteLine("Studio catalog checks passed.");
