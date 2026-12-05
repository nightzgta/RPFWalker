using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal sealed class WeaponAttachmentPackage
    {
        public string ArchivePath { get; init; } = string.Empty;
        public string WeaponStem { get; init; } = string.Empty;
        public WeaponArchetypeKind ArchetypeKind { get; init; }
        public List<WeaponAttachmentCategory> Categories { get; } = new List<WeaponAttachmentCategory>();
        public List<string> CompanionYtdEntryPaths { get; } = new List<string>();
    }

    internal enum WeaponArchetypeKind
    {
        Rifle,
        Pistol,
        Smg,
        Shotgun,
        Sniper,
        Mg,
        Launcher,
        MeleeOneHand,
        MeleeTwoHand,
        Throwable,
        Utility
    }

    internal sealed class WeaponAttachmentCategory
    {
        public string Name { get; init; } = string.Empty;
        public List<WeaponAttachmentOption> Options { get; } = new List<WeaponAttachmentOption>();
    }

    internal sealed class WeaponAttachmentOption
    {
        public string DisplayName { get; init; } = string.Empty;
        public string Category { get; init; } = string.Empty;
        public string WeaponAttachBone { get; init; } = string.Empty;
        public string ComponentAnchorBone { get; init; } = string.Empty;
        public string ArchiveEntryPath { get; init; } = string.Empty;
        public string CompanionYtdArchiveEntryPath { get; init; } = string.Empty;
        public string LocalFilePath { get; init; } = string.Empty;
        public bool IsNone { get; init; }
        public bool IsDefault { get; init; }
        public override string ToString() => DisplayName;
    }

    /// <summary>
    /// Discovers compatible magazines and w_at_* attachments for weapon models from the source DLC
    /// (weapons.meta + weaponcomponents.meta + sibling weapons.rpf entries) as well as bundled
    /// portable GTA V standard w_at_* attachments matched to the weapon's WAP* bones.
    /// </summary>
    internal static class WeaponAttachmentService
    {
        private sealed class ComponentDefinition
        {
            public string ComponentName { get; init; } = string.Empty;
            public string ModelStem { get; init; } = string.Empty;
            public string AttachBone { get; init; } = string.Empty;
            public string Label { get; init; } = string.Empty;
        }

        private sealed class ArchiveSearchHit
        {
            public bool IsDirectory { get; init; }
            public string Name { get; init; } = string.Empty;
            public string Path { get; init; } = string.Empty;
        }

        // Authoritative GTA V standard component -> model & anchor mapping (from update.rpf + mpgunrunning weaponcomponents.meta)
        private static readonly Dictionary<string, (string Model, string Anchor, string Label)> StandardComponentsByName =
            new Dictionary<string, (string, string, string)>(StringComparer.OrdinalIgnoreCase)
            {
                ["COMPONENT_AT_SCOPE_MACRO"] = ("w_at_scope_macro", "AAPScop", "Коллиматор Macro"),
                ["COMPONENT_AT_SCOPE_MACRO_2"] = ("w_at_scope_macro", "AAPScop", "Коллиматор Macro 2"),
                ["COMPONENT_AT_SCOPE_MACRO_02"] = ("w_at_scope_macro", "AAPScop", "Коллиматор Macro 02"),
                ["COMPONENT_AT_SCOPE_MACRO_02_MK2"] = ("w_at_scope_macro_2_mk2", "AAPScop", "Голографический Mk2"),
                ["COMPONENT_AT_SCOPE_SMALL"] = ("w_at_scope_small", "AAPScop", "Оптический Small"),
                ["COMPONENT_AT_SCOPE_SMALL_02"] = ("w_at_scope_small", "AAPScop", "Оптический Small 02"),
                ["COMPONENT_AT_SCOPE_MEDIUM"] = ("w_at_scope_medium", "AAPScop", "Оптический Medium"),
                ["COMPONENT_AT_SCOPE_MEDIUM_MK2"] = ("w_at_scope_medium_2", "AAPScop", "Оптический Medium Mk2"),
                ["COMPONENT_AT_SCOPE_LARGE"] = ("w_at_scope_large", "AAPScop", "Снайперский Large"),
                ["COMPONENT_AT_SCOPE_MAX"] = ("w_at_scope_max", "AAPScop", "Дальний прицел Max"),
                ["COMPONENT_AT_SIGHTS"] = ("w_at_sights_1", "AAPScop", "Голографический прицел"),
                ["COMPONENT_AT_SIGHTS_SMG"] = ("w_at_sights_1", "AAPScop", "Голографический прицел SMG"),

                ["COMPONENT_AT_AR_SUPP"] = ("w_at_ar_supp", "AAPSupp", "Глушитель AR"),
                ["COMPONENT_AT_AR_SUPP_02"] = ("w_at_ar_supp_02", "AAPSupp", "Глушитель AR 02"),
                ["COMPONENT_AT_SR_SUPP"] = ("w_at_sr_supp", "AAPSupp", "Глушитель снайп."),
                ["COMPONENT_AT_SR_SUPP_03"] = ("w_at_sr_supp", "AAPSupp", "Глушитель снайп. Mk2"),
                ["COMPONENT_AT_PI_SUPP"] = ("w_at_pi_supp", "AAPSupp", "Глушитель пистол."),
                ["COMPONENT_AT_PI_SUPP_02"] = ("w_at_pi_supp_2", "AAPSupp", "Глушитель пистол. 02"),
                ["COMPONENT_AT_MUZZLE_01"] = ("w_at_muzzle_1", "AAPSupp", "Дульный тормоз 1"),
                ["COMPONENT_AT_MUZZLE_02"] = ("w_at_muzzle_2", "AAPSupp", "Дульный тормоз 2"),

                ["COMPONENT_AT_AR_AFGRIP"] = ("w_at_ar_afgrip", "AAPGrip", "Такт. рукоятка"),
                ["COMPONENT_AT_AR_AFGRIP_02"] = ("w_at_afgrip_2", "AAPGrip", "Такт. рукоятка Mk2"),

                ["COMPONENT_AT_AR_FLSH"] = ("w_at_ar_flsh", "AAPFlsh", "Такт. фонарь AR"),
                ["COMPONENT_AT_PI_FLSH"] = ("w_at_pi_flsh", "AAPFlsh", "Такт. фонарь пист."),
                ["COMPONENT_AT_PI_FLSH_02"] = ("w_at_pi_flsh", "AAPFlsh", "Такт. фонарь пист. 02"),
            };

        public static WeaponArchetypeKind DetectArchetype(string weaponFileName)
        {
            var stem = StripWeaponStem(weaponFileName).ToLowerInvariant();
            if (stem.StartsWith("w_pi_", StringComparison.Ordinal)) return WeaponArchetypeKind.Pistol;
            if (stem.StartsWith("w_sb_", StringComparison.Ordinal)) return WeaponArchetypeKind.Smg;
            if (stem.StartsWith("w_sg_", StringComparison.Ordinal)) return WeaponArchetypeKind.Shotgun;
            if (stem.StartsWith("w_sr_", StringComparison.Ordinal)) return WeaponArchetypeKind.Sniper;
            if (stem.StartsWith("w_mg_", StringComparison.Ordinal)) return WeaponArchetypeKind.Mg;
            if (stem.StartsWith("w_lr_", StringComparison.Ordinal)) return WeaponArchetypeKind.Launcher;
            if (stem.StartsWith("w_me_", StringComparison.Ordinal))
            {
                return stem.StartsWith("w_me_bat", StringComparison.Ordinal) ||
                       stem.StartsWith("w_me_gclub", StringComparison.Ordinal) ||
                       stem.StartsWith("w_me_poolcue", StringComparison.Ordinal) ||
                       stem.StartsWith("w_me_candy", StringComparison.Ordinal)
                    ? WeaponArchetypeKind.MeleeTwoHand
                    : WeaponArchetypeKind.MeleeOneHand;
            }
            if (stem.StartsWith("w_ex_", StringComparison.Ordinal) ||
                stem.StartsWith("w_am_baseball", StringComparison.Ordinal) ||
                stem.StartsWith("w_am_flare", StringComparison.Ordinal)) return WeaponArchetypeKind.Throwable;
            if (stem.StartsWith("w_am_", StringComparison.Ordinal)) return WeaponArchetypeKind.Utility;
            return WeaponArchetypeKind.Rifle;
        }

        private static bool SupportsFirearmAttachments(WeaponArchetypeKind archetype) =>
            archetype is WeaponArchetypeKind.Rifle or WeaponArchetypeKind.Pistol or WeaponArchetypeKind.Smg or
                WeaponArchetypeKind.Shotgun or WeaponArchetypeKind.Sniper or WeaponArchetypeKind.Mg or WeaponArchetypeKind.Launcher;

        public static async Task<WeaponAttachmentPackage> DiscoverAsync(
            string archivePath,
            string extractedWeaponPath,
            string modelFileName,
            NativeModelScene baseWeaponScene,
            CancellationToken cancellationToken = default)
        {
            var stem = StripWeaponStem(modelFileName);
            var archetype = DetectArchetype(modelFileName);
            var pkg = new WeaponAttachmentPackage
            {
                ArchivePath = archivePath ?? string.Empty,
                WeaponStem = stem,
                ArchetypeKind = archetype
            };

            var availableBones = baseWeaponScene?.BoneMatricesGta?.Keys != null
                ? new HashSet<string>(baseWeaponScene.BoneMatricesGta.Keys, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var dlcComponents = new Dictionary<string, ComponentDefinition>(StringComparer.OrdinalIgnoreCase);
            var weaponAttachPoints = new List<(string WeaponBone, List<(string CompName, bool IsDefault)> Components)>();
            var archiveYdrByStem = new Dictionary<string, ArchiveSearchHit>(StringComparer.OrdinalIgnoreCase);
            var archiveYtdByStem = new Dictionary<string, ArchiveSearchHit>(StringComparer.OrdinalIgnoreCase);
            var localYdrByStem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // Scan local directory around extracted weapon for sibling magazines/components
            var localDir = Path.GetDirectoryName(extractedWeaponPath);
            if (!string.IsNullOrWhiteSpace(localDir) && Directory.Exists(localDir))
            {
                foreach (var f in Directory.EnumerateFiles(localDir, "*.ydr"))
                {
                    var st = Path.GetFileNameWithoutExtension(f);
                    if (!string.IsNullOrEmpty(st) && !localYdrByStem.ContainsKey(st))
                    {
                        localYdrByStem[st] = f;
                    }
                }
            }

            // Scan parent RPF archive if weapon came from an archive
            if (!string.IsNullOrWhiteSpace(archivePath) && File.Exists(archivePath))
            {
                var entries = await SearchArchiveEntriesAsync(archivePath, cancellationToken);
                foreach (var e in entries)
                {
                    if (e.IsDirectory) continue;
                    if (e.Name.EndsWith(".ydr", StringComparison.OrdinalIgnoreCase))
                    {
                        var st = Path.GetFileNameWithoutExtension(e.Name);
                        if (!string.IsNullOrEmpty(st) && !archiveYdrByStem.ContainsKey(st)) archiveYdrByStem[st] = e;
                    }
                    else if (e.Name.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase))
                    {
                        var st = Path.GetFileNameWithoutExtension(e.Name);
                        if (!string.IsNullOrEmpty(st) && !archiveYtdByStem.ContainsKey(st)) archiveYtdByStem[st] = e;
                        if (st.StartsWith(stem, StringComparison.OrdinalIgnoreCase) &&
                            !pkg.CompanionYtdEntryPaths.Contains(e.Path, StringComparer.OrdinalIgnoreCase))
                        {
                            pkg.CompanionYtdEntryPaths.Add(e.Path);
                        }
                    }
                }

                var cacheDir = Path.Combine(Path.GetTempPath(), "RpfExplorerWpf", "WeaponMeta", ComputeHashKey(archivePath));
                var wcEntry = entries.FirstOrDefault(e => e.Name.Equals("weaponcomponents.meta", StringComparison.OrdinalIgnoreCase));
                if (wcEntry != null)
                {
                    var wcPath = await VehicleTuningService.ExtractEntryToCacheAsync(archivePath, wcEntry.Path, cacheDir, cancellationToken);
                    if (!string.IsNullOrEmpty(wcPath) && File.Exists(wcPath))
                    {
                        ParseWeaponComponentsMeta(wcPath, dlcComponents);
                    }
                }

                var wmEntry = entries.FirstOrDefault(e => e.Name.Equals("weapons.meta", StringComparison.OrdinalIgnoreCase));
                if (wmEntry != null)
                {
                    var wmPath = await VehicleTuningService.ExtractEntryToCacheAsync(archivePath, wmEntry.Path, cacheDir, cancellationToken);
                    if (!string.IsNullOrEmpty(wmPath) && File.Exists(wmPath))
                    {
                        ParseWeaponsMeta(wmPath, stem, weaponAttachPoints);
                    }
                }
            }

            // Build portable attachment lookup
            var portableYdrByStem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var portableDir = LocatePortableAttachmentsDir();
            if (!string.IsNullOrEmpty(portableDir) && Directory.Exists(portableDir))
            {
                foreach (var f in Directory.EnumerateFiles(portableDir, "*.ydr"))
                {
                    var st = Path.GetFileNameWithoutExtension(f);
                    if (!string.IsNullOrEmpty(st) && !portableYdrByStem.ContainsKey(st)) portableYdrByStem[st] = f;
                }
            }

            var grouped = new Dictionary<string, List<WeaponAttachmentOption>>(StringComparer.OrdinalIgnoreCase);
            var seenModelsPerCategory = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddOption(string category, WeaponAttachmentOption opt)
            {
                if (opt == null || string.IsNullOrWhiteSpace(opt.DisplayName)) return;
                var dedupeKey = category + "|" + (string.IsNullOrEmpty(opt.LocalFilePath) ? Path.GetFileNameWithoutExtension(opt.ArchiveEntryPath) : Path.GetFileNameWithoutExtension(opt.LocalFilePath));
                if (!seenModelsPerCategory.Add(dedupeKey)) return;
                if (!grouped.TryGetValue(category, out var list))
                {
                    list = new List<WeaponAttachmentOption>();
                    grouped[category] = list;
                }
                list.Add(opt);
            }

            bool TryResolveModelSource(string modelStem, out string archiveEntryPath, out string ytdEntryPath, out string localPath)
            {
                archiveEntryPath = string.Empty;
                ytdEntryPath = string.Empty;
                localPath = string.Empty;
                if (string.IsNullOrWhiteSpace(modelStem)) return false;

                if (archiveYdrByStem.TryGetValue(modelStem, out var hit))
                {
                    archiveEntryPath = hit.Path;
                    if (archiveYtdByStem.TryGetValue(modelStem, out var ytdHit))
                    {
                        ytdEntryPath = ytdHit.Path;
                    }
                    return true;
                }
                if (localYdrByStem.TryGetValue(modelStem, out var lf))
                {
                    localPath = lf;
                    return true;
                }
                localPath = GamePreviewAssets.FindWeaponAttachment(modelStem, cancellationToken);
                if (!string.IsNullOrEmpty(localPath)) return true;
                if (portableYdrByStem.TryGetValue(modelStem, out var pf))
                {
                    localPath = pf;
                    return true;
                }
                return false;
            }

            // 1. Add options discovered from weapons.meta <AttachPoints>
            foreach (var ap in weaponAttachPoints)
            {
                var attachBone = ResolveMatchingWeaponBone(availableBones, ap.WeaponBone);
                if (string.IsNullOrEmpty(attachBone)) attachBone = ap.WeaponBone;

                foreach (var (compName, isDef) in ap.Components)
                {
                    string modelStem = null;
                    string anchor = null;
                    string label = null;

                    if (dlcComponents.TryGetValue(compName, out var dlcDef))
                    {
                        modelStem = dlcDef.ModelStem;
                        anchor = dlcDef.AttachBone;
                        label = dlcDef.Label;
                    }
                    else if (StandardComponentsByName.TryGetValue(compName, out var stdDef))
                    {
                        modelStem = stdDef.Model;
                        anchor = stdDef.Anchor;
                        label = stdDef.Label;
                    }

                    if (string.IsNullOrWhiteSpace(modelStem)) continue;
                    if (!TryResolveModelSource(modelStem, out var archEntry, out var ytdEntry, out var locPath)) continue;

                    var category = CategoryForWeaponBone(attachBone, modelStem);
                    var display = !string.IsNullOrWhiteSpace(label) && !label.Equals(modelStem, StringComparison.OrdinalIgnoreCase)
                        ? $"{label} ({modelStem})"
                        : modelStem;

                    AddOption(category, new WeaponAttachmentOption
                    {
                        DisplayName = display,
                        Category = category,
                        WeaponAttachBone = attachBone,
                        ComponentAnchorBone = string.IsNullOrWhiteSpace(anchor) ? DefaultAnchorForBone(attachBone) : anchor,
                        ArchiveEntryPath = archEntry,
                        CompanionYtdArchiveEntryPath = ytdEntry,
                        LocalFilePath = locPath,
                        IsDefault = isDef
                    });
                }
            }

            // 2. Auto-detect sibling magazines (<stem>_mag1, <stem>_mag2, <stem>_clip*, <stem>_drum*)
            var clipBone = ResolveMatchingWeaponBone(availableBones, "WAPClip");
            if (!string.IsNullOrEmpty(clipBone) || SupportsFirearmAttachments(archetype))
            {
                var targetClipBone = !string.IsNullOrEmpty(clipBone) ? clipBone : "WAPClip";
                var siblingStems = archiveYdrByStem.Keys
                    .Concat(localYdrByStem.Keys)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(s => s.StartsWith(stem + "_mag", StringComparison.OrdinalIgnoreCase) ||
                                s.StartsWith(stem + "_clip", StringComparison.OrdinalIgnoreCase) ||
                                s.StartsWith(stem + "_drum", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(s => s, StringComparer.OrdinalIgnoreCase);

                foreach (var ms in siblingStems)
                {
                    if (!TryResolveModelSource(ms, out var archEntry, out var ytdEntry, out var locPath)) continue;
                    var isMag1 = ms.EndsWith("_mag1", StringComparison.OrdinalIgnoreCase) || ms.EndsWith("_clip1", StringComparison.OrdinalIgnoreCase);
                    var suffix = ms.Length > stem.Length + 1 ? ms.Substring(stem.Length + 1).ToUpperInvariant() : ms;
                    AddOption("Магазин", new WeaponAttachmentOption
                    {
                        DisplayName = $"{suffix} ({ms})",
                        Category = "Магазин",
                        WeaponAttachBone = targetClipBone,
                        ComponentAnchorBone = "AAPClip",
                        ArchiveEntryPath = archEntry,
                        CompanionYtdArchiveEntryPath = ytdEntry,
                        LocalFilePath = locPath,
                        IsDefault = isMag1
                    });
                }
            }

            // 3. Ensure compatible portable GTA V w_at_* options are offered for every present WAP* bone
            AddStandardPortableFallbacks(availableBones, archetype, TryResolveModelSource, AddOption);

            var categoryOrder = new[]
            {
                "Магазин",
                "Прицел",
                "Глушитель / Дуло",
                "Рукоятка",
                "Фонарик / ЛЦУ"
            };

            foreach (var kv in grouped.OrderBy(k =>
            {
                var idx = Array.IndexOf(categoryOrder, k.Key);
                return idx >= 0 ? idx : 99;
            }))
            {
                var cat = new WeaponAttachmentCategory { Name = kv.Key };
                var noneLabel = string.Equals(kv.Key, "Магазин", StringComparison.OrdinalIgnoreCase)
                    ? "Без магазина"
                    : "Без обвеса";
                cat.Options.Add(new WeaponAttachmentOption
                {
                    DisplayName = noneLabel,
                    Category = kv.Key,
                    IsNone = true
                });
                foreach (var opt in kv.Value) cat.Options.Add(opt);
                pkg.Categories.Add(cat);
            }

            return pkg;
        }

        private delegate bool ModelSourceResolver(string stem, out string archivePath, out string ytdPath, out string localPath);

        private static void AddStandardPortableFallbacks(
            HashSet<string> availableBones,
            WeaponArchetypeKind archetype,
            ModelSourceResolver resolve,
            Action<string, WeaponAttachmentOption> addOption)
        {
            if (availableBones.Count == 0 || !SupportsFirearmAttachments(archetype)) return;

            IEnumerable<(string Category, string BoneHint, string Model, string Anchor, string Label)> candidates;
            if (archetype == WeaponArchetypeKind.Pistol)
            {
                candidates = new[]
                {
                    ("Прицел", "WAPScop", "w_at_scope_macro", "AAPScop", "Коллиматор Macro"),
                    ("Прицел", "WAPScop", "w_at_sights_1", "AAPScop", "Голографический"),
                    ("Глушитель / Дуло", "WAPSupp", "w_at_pi_supp", "AAPSupp", "Глушитель пистол."),
                    ("Глушитель / Дуло", "WAPSupp", "w_at_pi_supp_2", "AAPSupp", "Глушитель пистол. 02"),
                    ("Фонарик / ЛЦУ", "WAPFlshLasr", "w_at_pi_flsh", "AAPFlsh", "Такт. фонарь пист."),
                };
            }
            else if (archetype == WeaponArchetypeKind.Sniper)
            {
                candidates = new[]
                {
                    ("Прицел", "WAPScop", "w_at_scope_large", "AAPScop", "Снайперский Large"),
                    ("Прицел", "WAPScop", "w_at_scope_max", "AAPScop", "Дальний прицел Max"),
                    ("Прицел", "WAPScop", "w_at_scope_medium", "AAPScop", "Оптический Medium"),
                    ("Глушитель / Дуло", "WAPSupp", "w_at_sr_supp", "AAPSupp", "Глушитель снайп."),
                    ("Глушитель / Дуло", "WAPSupp", "w_at_ar_supp_02", "AAPSupp", "Глушитель 02"),
                    ("Рукоятка", "WAPGrip", "w_at_ar_afgrip", "AAPGrip", "Такт. рукоятка"),
                    ("Фонарик / ЛЦУ", "WAPFlshLasr", "w_at_ar_flsh", "AAPFlsh", "Такт. фонарь"),
                };
            }
            else
            {
                candidates = new[]
                {
                    ("Прицел", "WAPScop", "w_at_scope_macro_2_mk2", "AAPScop", "Голографический Mk2"),
                    ("Прицел", "WAPScop", "w_at_scope_macro", "AAPScop", "Коллиматор Macro"),
                    ("Прицел", "WAPScop", "w_at_scope_medium", "AAPScop", "Оптический Medium"),
                    ("Прицел", "WAPScop", "w_at_scope_medium_2", "AAPScop", "Оптический Medium Mk2"),
                    ("Прицел", "WAPScop", "w_at_scope_small", "AAPScop", "Оптический Small"),
                    ("Прицел", "WAPScop", "w_at_sights_1", "AAPScop", "Голографический"),
                    ("Глушитель / Дуло", "WAPSupp", "w_at_ar_supp", "AAPSupp", "Глушитель AR"),
                    ("Глушитель / Дуло", "WAPSupp", "w_at_ar_supp_02", "AAPSupp", "Глушитель AR 02"),
                    ("Глушитель / Дуло", "WAPSupp", "w_at_muzzle_1", "AAPSupp", "Дульный тормоз 1"),
                    ("Глушитель / Дуло", "WAPSupp", "w_at_muzzle_2", "AAPSupp", "Дульный тормоз 2"),
                    ("Рукоятка", "WAPGrip", "w_at_ar_afgrip", "AAPGrip", "Такт. рукоятка"),
                    ("Рукоятка", "WAPGrip", "w_at_afgrip_2", "AAPGrip", "Такт. рукоятка Mk2"),
                    ("Фонарик / ЛЦУ", "WAPFlshLasr", "w_at_ar_flsh", "AAPFlsh", "Такт. фонарь AR"),
                };
            }

            foreach (var c in candidates)
            {
                var bone = ResolveMatchingWeaponBone(availableBones, c.BoneHint);
                if (string.IsNullOrEmpty(bone)) continue;
                if (!resolve(c.Model, out var archEntry, out var ytdEntry, out var locPath)) continue;

                addOption(c.Category, new WeaponAttachmentOption
                {
                    DisplayName = $"{c.Label} ({c.Model})",
                    Category = c.Category,
                    WeaponAttachBone = bone,
                    ComponentAnchorBone = c.Anchor,
                    ArchiveEntryPath = archEntry,
                    CompanionYtdArchiveEntryPath = ytdEntry,
                    LocalFilePath = locPath
                });
            }
        }

        private static string ResolveMatchingWeaponBone(HashSet<string> availableBones, string hint)
        {
            if (availableBones == null || availableBones.Count == 0 || string.IsNullOrWhiteSpace(hint)) return null;
            if (availableBones.Contains(hint)) return hint;
            var baseHint = hint.Split('_')[0];
            foreach (var candidate in new[] { baseHint + "_2", baseHint + "_3", baseHint })
            {
                if (availableBones.Contains(candidate)) return candidate;
            }
            return availableBones.FirstOrDefault(b => b.StartsWith(baseHint, StringComparison.OrdinalIgnoreCase));
        }

        private static string CategoryForWeaponBone(string attachBone, string modelStem)
        {
            var b = (attachBone ?? string.Empty).ToLowerInvariant();
            var m = (modelStem ?? string.Empty).ToLowerInvariant();
            if (b.Contains("clip") || m.Contains("_mag") || m.Contains("_clip")) return "Магазин";
            if (b.Contains("scop") || m.Contains("scope") || m.Contains("sight")) return "Прицел";
            if (b.Contains("supp") || b.Contains("barrel") || m.Contains("supp") || m.Contains("muzzle")) return "Глушитель / Дуло";
            if (b.Contains("grip") || m.Contains("grip")) return "Рукоятка";
            if (b.Contains("flsh") || b.Contains("lasr") || m.Contains("flsh")) return "Фонарик / ЛЦУ";
            return "Прочее";
        }

        private static string DefaultAnchorForBone(string attachBone)
        {
            var b = (attachBone ?? string.Empty).ToLowerInvariant();
            if (b.Contains("clip")) return "AAPClip";
            if (b.Contains("scop")) return "AAPScop";
            if (b.Contains("supp")) return "AAPSupp";
            if (b.Contains("grip")) return "AAPGrip";
            if (b.Contains("flsh")) return "AAPFlsh";
            return string.Empty;
        }

        internal static string LocatePortableAttachmentsDir()
        {
            var packaged = Path.Combine(PackagedAssets.DirectoryPath, "WeaponAttachments");
            if (Directory.Exists(packaged)) return packaged;
            const string Relative = @"PortableAssets\WeaponAttachments";
            var asmDir = Path.GetDirectoryName(typeof(WeaponAttachmentService).Assembly.Location);
            foreach (var root in new[] { asmDir, AppContext.BaseDirectory, Environment.CurrentDirectory })
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                var dir = new DirectoryInfo(root);
                for (var depth = 0; depth < 6 && dir != null; depth++)
                {
                    var candidate = Path.Combine(dir.FullName, Relative);
                    if (Directory.Exists(candidate)) return candidate;
                    var cwCandidate = Path.Combine(dir.FullName, "CODEWALKER-main", Relative);
                    if (Directory.Exists(cwCandidate)) return cwCandidate;
                    dir = dir.Parent;
                }
            }
            return null;
        }

        private static void ParseWeaponComponentsMeta(string xmlPath, Dictionary<string, ComponentDefinition> target)
        {
            try
            {
                var doc = XDocument.Load(xmlPath);
                foreach (var item in doc.Descendants("Item"))
                {
                    var name = item.Element("Name")?.Value?.Trim();
                    var model = item.Element("Model")?.Value?.Trim();
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(model)) continue;
                    target[name] = new ComponentDefinition
                    {
                        ComponentName = name,
                        ModelStem = Path.GetFileNameWithoutExtension(model),
                        AttachBone = item.Element("AttachBone")?.Value?.Trim() ?? string.Empty,
                        Label = Path.GetFileNameWithoutExtension(model)
                    };
                }
            }
            catch
            {
            }
        }

        private static void ParseWeaponsMeta(
            string xmlPath,
            string weaponModelStem,
            List<(string WeaponBone, List<(string CompName, bool IsDefault)> Components)> target)
        {
            try
            {
                var doc = XDocument.Load(xmlPath);
                foreach (var item in doc.Descendants("Item"))
                {
                    var typeAttr = item.Attribute("type")?.Value ?? string.Empty;
                    if (!typeAttr.Equals("CWeaponInfo", StringComparison.OrdinalIgnoreCase)) continue;
                    var model = item.Element("Model")?.Value?.Trim();
                    if (!string.Equals(model, weaponModelStem, StringComparison.OrdinalIgnoreCase)) continue;

                    var attachPoints = item.Element("AttachPoints");
                    if (attachPoints == null) continue;
                    foreach (var ap in attachPoints.Elements("Item"))
                    {
                        var bone = ap.Element("AttachBone")?.Value?.Trim();
                        if (string.IsNullOrWhiteSpace(bone)) continue;
                        var list = new List<(string CompName, bool IsDefault)>();
                        var compsEl = ap.Element("Components");
                        if (compsEl != null)
                        {
                            foreach (var compItem in compsEl.Elements("Item"))
                            {
                                var cname = compItem.Element("Name")?.Value?.Trim();
                                if (string.IsNullOrWhiteSpace(cname)) continue;
                                var isDef = string.Equals(compItem.Element("Default")?.Attribute("value")?.Value, "true", StringComparison.OrdinalIgnoreCase);
                                list.Add((cname, isDef));
                            }
                        }
                        if (list.Count > 0) target.Add((bone, list));
                    }
                    break;
                }
            }
            catch
            {
            }
        }

        private static async Task<List<ArchiveSearchHit>> SearchArchiveEntriesAsync(string archivePath, CancellationToken cancellationToken)
        {
            var list = new List<ArchiveSearchHit>();
            try
            {
                var cliArgs = new List<string> { "search", archivePath, "." };
                RpfCliContext.FromSettings(ExplorerSettings.Current)?.AppendArguments(cliArgs);
                var psi = new ProcessStartInfo
                {
                    FileName = ConverterExecutable.Cli,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                foreach (var arg in cliArgs) psi.ArgumentList.Add(arg);

                using var proc = Process.Start(psi);
                if (proc == null) return list;
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                await proc.WaitForExitAsync(cancellationToken);
                var stdout = await stdoutTask;

                var jsonLine = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault(l => l.TrimStart().StartsWith("{", StringComparison.Ordinal));
                if (string.IsNullOrEmpty(jsonLine)) return list;

                using var doc = JsonDocument.Parse(jsonLine);
                if (!doc.RootElement.TryGetProperty("results", out var results)) return list;
                foreach (var item in results.EnumerateArray())
                {
                    var type = item.TryGetProperty("type", out var t) ? t.GetString() : string.Empty;
                    var name = item.TryGetProperty("name", out var n) ? n.GetString() : string.Empty;
                    var path = item.TryGetProperty("path", out var p) ? p.GetString() : string.Empty;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path)) continue;
                    list.Add(new ArchiveSearchHit
                    {
                        IsDirectory = string.Equals(type, "directory", StringComparison.OrdinalIgnoreCase),
                        Name = name,
                        Path = path
                    });
                }
            }
            catch
            {
            }
            return list;
        }

        private static string StripWeaponStem(string fileName)
        {
            var stem = Path.GetFileNameWithoutExtension(fileName ?? string.Empty);
            if (stem.EndsWith("_hi", StringComparison.OrdinalIgnoreCase) || stem.EndsWith("+hi", StringComparison.OrdinalIgnoreCase))
            {
                stem = stem.Substring(0, stem.Length - 3);
            }
            return stem;
        }

        private static string ComputeHashKey(string value)
        {
            using var sha = SHA256.Create();
            var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(value.ToLowerInvariant()));
            var sb = new StringBuilder(16);
            for (var i = 0; i < 8; i++) sb.Append(bytes[i].ToString("x2"));
            return sb.ToString();
        }
    }
}
