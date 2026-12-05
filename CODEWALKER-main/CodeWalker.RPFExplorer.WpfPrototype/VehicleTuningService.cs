using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using CodeWalker.GameFiles;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Discovers vehicle tuning archives (*_mods.rpf), carcols.meta visibleMods kit metadata,
    /// and companion .ycd animations located alongside or inside the parent DLC archive of a .yft vehicle.
    /// </summary>
    internal sealed class VehicleTuningPackage
    {
        public string ArchivePath { get; init; } = string.Empty;
        public string BaseVehicleStem { get; init; } = string.Empty;
        public string ModsRpfName { get; init; } = string.Empty;
        public string CompanionYcdName { get; init; } = string.Empty;
        public string CompanionYcdEntryPath { get; init; } = string.Empty;
        public List<VehicleModCategory> Categories { get; } = new List<VehicleModCategory>();
    }

    internal sealed class VehicleModCategory
    {
        public string Name { get; init; } = string.Empty;
        public List<VehicleModOption> Options { get; } = new List<VehicleModOption>();
    }

    internal sealed class VehicleModOption
    {
        public string DisplayName { get; init; } = string.Empty;
        public string Category { get; init; } = string.Empty;
        public string EntryPath { get; init; } = string.Empty;
        public string AttachBone { get; init; } = "chassis";
        public bool IsStock { get; init; }
        public List<string> TurnOffBones { get; } = new List<string>();
        public List<(string EntryPath, string AttachBone)> LinkedEntries { get; } = new List<(string, string)>();
        public override string ToString() => DisplayName;
    }

    internal static class VehicleTuningService
    {
        public static async Task<VehicleTuningPackage> DiscoverAsync(
            string archivePath,
            string entryPath,
            string modelFileName,
            CancellationToken cancellationToken = default)
        {
            var baseStem = StripVehicleStem(modelFileName);
            var pkg = new VehicleTuningPackage
            {
                ArchivePath = archivePath ?? string.Empty,
                BaseVehicleStem = baseStem
            };

            if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            {
                return pkg;
            }

            var entries = await SearchArchiveEntriesAsync(archivePath, cancellationToken);
            if (entries.Count == 0) return pkg;

            // Find companion .ycd inside vehicles.rpf or same container (prefer matching va_<stem>.ycd or <stem>*.ycd)
            var ycds = entries
                .Where(e => e.Name.EndsWith(".ycd", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(e => e.Name.IndexOf(baseStem, StringComparison.OrdinalIgnoreCase) >= 0)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (ycds.Count > 0)
            {
                pkg = new VehicleTuningPackage
                {
                    ArchivePath = archivePath,
                    BaseVehicleStem = baseStem,
                    CompanionYcdName = ycds[0].Name,
                    CompanionYcdEntryPath = ycds[0].Path
                };
            }

            // Locate *_mods.rpf in the DLC
            var modEntries = entries
                .Where(e => !e.IsDirectory &&
                            (e.Name.EndsWith(".yft", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith(".ydr", StringComparison.OrdinalIgnoreCase)) &&
                            e.Path.IndexOf("_mods.rpf", StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();

            if (modEntries.Count == 0) return pkg;

            var firstModsSeg = modEntries[0].Path
                .Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(s => s.IndexOf("_mods.rpf", StringComparison.OrdinalIgnoreCase) >= 0) ?? "mods.rpf";

            var result = new VehicleTuningPackage
            {
                ArchivePath = archivePath,
                BaseVehicleStem = baseStem,
                ModsRpfName = firstModsSeg,
                CompanionYcdName = pkg.CompanionYcdName,
                CompanionYcdEntryPath = pkg.CompanionYcdEntryPath
            };

            var modEntryByStem = new Dictionary<string, ArchiveSearchHit>(StringComparer.OrdinalIgnoreCase);
            foreach (var me in modEntries)
            {
                var st = Path.GetFileNameWithoutExtension(me.Name);
                if (!string.IsNullOrEmpty(st) && !modEntryByStem.ContainsKey(st))
                {
                    modEntryByStem[st] = me;
                }
            }

            // Extract and parse carcols.meta if present in the DLC
            var carcolsEntry = entries.FirstOrDefault(e => e.Name.Equals("carcols.meta", StringComparison.OrdinalIgnoreCase));
            var carcolsMods = new Dictionary<string, CarcolsVisibleMod>(StringComparer.OrdinalIgnoreCase);
            if (carcolsEntry != null)
            {
                var cacheDir = Path.Combine(Path.GetTempPath(), "RpfExplorerWpf", "VehTuning", ComputeHashKey(archivePath));
                var carcolsLocal = await ExtractEntryToCacheAsync(archivePath, carcolsEntry.Path, cacheDir, cancellationToken);
                if (!string.IsNullOrEmpty(carcolsLocal) && File.Exists(carcolsLocal))
                {
                    ParseCarcolsVisibleMods(carcolsLocal, carcolsMods);
                }
            }

            var grouped = new Dictionary<string, List<VehicleModOption>>(StringComparer.OrdinalIgnoreCase);
            foreach (var me in modEntries.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
            {
                var stem = Path.GetFileNameWithoutExtension(me.Name);
                carcolsMods.TryGetValue(stem, out var meta);

                var category = meta != null && !string.IsNullOrWhiteSpace(meta.VmtType)
                    ? MapVmtCategory(meta.VmtType, stem)
                    : InferCategoryFromName(stem);
                var attachBone = !string.IsNullOrWhiteSpace(meta?.Bone) ? meta.Bone : InferAttachBone(stem);

                var opt = new VehicleModOption
                {
                    DisplayName = stem,
                    Category = category,
                    EntryPath = me.Path,
                    AttachBone = attachBone
                };
                if (meta != null)
                {
                    opt.TurnOffBones.AddRange(meta.TurnOffBones);
                    foreach (var linkedName in meta.LinkedModels)
                    {
                        if (modEntryByStem.TryGetValue(linkedName, out var linkedHit))
                        {
                            var linkedBone = carcolsMods.TryGetValue(linkedName, out var lm) && !string.IsNullOrWhiteSpace(lm.Bone)
                                ? lm.Bone
                                : attachBone;
                            opt.LinkedEntries.Add((linkedHit.Path, linkedBone));
                        }
                    }
                }

                if (!grouped.TryGetValue(category, out var list))
                {
                    list = new List<VehicleModOption>();
                    grouped[category] = list;
                }
                list.Add(opt);
            }

            var categoryOrder = new[]
            {
                "Спойлер", "Бампер перед", "Бампер зад", "Решётка", "Капот",
                "Пороги", "Выхлоп", "Крыша", "Багажник", "Крылья",
                "Двери", "Кузов / Обвес", "Ливреи", "Прочее"
            };

            foreach (var cat in grouped.OrderBy(kv =>
            {
                var idx = Array.IndexOf(categoryOrder, kv.Key);
                return idx >= 0 ? idx : 99;
            }).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                var vmCat = new VehicleModCategory { Name = cat.Key };
                vmCat.Options.Add(new VehicleModOption { DisplayName = "Сток (без мода)", Category = cat.Key, IsStock = true });
                foreach (var item in cat.Value) vmCat.Options.Add(item);
                result.Categories.Add(vmCat);
            }

            return result;
        }

        public static async Task<string> ExtractEntryToCacheAsync(
            string archivePath,
            string entryPath,
            string destinationRoot,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(archivePath) || string.IsNullOrWhiteSpace(entryPath)) return null;
            var expected = Path.Combine(destinationRoot, entryPath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(expected)) return expected;

            // Fast in-process extraction using cached RpfFile index (~1-2 ms, no rpfcli subprocess overhead)
            var inProcessPath = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return TryExtractEntryInProcess(archivePath, entryPath, destinationRoot);
            }, cancellationToken);
            if (!string.IsNullOrEmpty(inProcessPath) && File.Exists(inProcessPath))
            {
                return inProcessPath;
            }

            Directory.CreateDirectory(destinationRoot);
            var cliArgs = new List<string> { "extract", archivePath, entryPath };
            RpfCliContext.FromSettings(ExplorerSettings.Current)?.AppendArguments(cliArgs);

            var psi = new ProcessStartInfo
            {
                FileName = ConverterExecutable.Cli,
                WorkingDirectory = destinationRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in cliArgs) psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc == null) return null;
            await proc.WaitForExitAsync(cancellationToken);
            if (File.Exists(expected)) return expected;

            var fileName = Path.GetFileName(entryPath);
            var found = Directory.EnumerateFiles(destinationRoot, fileName, SearchOption.AllDirectories).FirstOrDefault();
            return found;
        }

        internal static async Task<List<ArchiveSearchHit>> SearchArchiveEntriesAsync(string archivePath, CancellationToken cancellationToken)
        {
            var cached = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return GetOrBuildArchiveIndex(archivePath);
            }, cancellationToken);
            if (cached != null && cached.Hits.Count > 0)
            {
                return cached.Hits;
            }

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

        private static readonly object ArchiveCacheSync = new object();
        private static readonly List<CachedArchiveIndex> ArchiveCache = new List<CachedArchiveIndex>();
        private const int MaxCachedArchives = 4;

        private static string NormalizeArchiveEntryPath(string path)
        {
            return (path ?? string.Empty).Replace('/', '\\').TrimStart('\\');
        }

        private static CachedArchiveIndex GetOrBuildArchiveIndex(string archivePath)
        {
            if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath)) return null;
            var fullArchivePath = Path.GetFullPath(archivePath);
            DateTime lastWriteUtc;
            try
            {
                lastWriteUtc = File.GetLastWriteTimeUtc(fullArchivePath);
            }
            catch
            {
                return null;
            }

            lock (ArchiveCacheSync)
            {
                for (var i = 0; i < ArchiveCache.Count; i++)
                {
                    var existing = ArchiveCache[i];
                    if (string.Equals(existing.ArchivePath, fullArchivePath, StringComparison.OrdinalIgnoreCase) &&
                        existing.LastWriteUtc == lastWriteUtc)
                    {
                        if (i > 0)
                        {
                            ArchiveCache.RemoveAt(i);
                            ArchiveCache.Insert(0, existing);
                        }
                        return existing;
                    }
                }
            }

            try
            {
                RpfNativeBridge.TryEnsureKeysLoaded(
                    ExplorerSettings.Current?.GtaPath,
                    ExplorerSettings.Current?.GtaGen9 == true,
                    out _);

                var root = new RpfFile(fullArchivePath, Path.GetFileName(fullArchivePath));
                root.ScanStructure(null, null);
                if (root.Root == null) return null;

                var index = new CachedArchiveIndex
                {
                    ArchivePath = fullArchivePath,
                    LastWriteUtc = lastWriteUtc,
                    Root = root
                };

                var stack = new Stack<RpfFile>();
                stack.Push(root);
                while (stack.Count > 0)
                {
                    var cur = stack.Pop();
                    if (cur.AllEntries != null)
                    {
                        foreach (var e in cur.AllEntries)
                        {
                            if (e is RpfDirectoryEntry dir)
                            {
                                var dirPath = NormalizeArchiveEntryPath(dir.Path);
                                if (!string.IsNullOrWhiteSpace(dir.Name) && !string.IsNullOrWhiteSpace(dirPath))
                                {
                                    index.Hits.Add(new ArchiveSearchHit
                                    {
                                        IsDirectory = true,
                                        Name = dir.Name,
                                        Path = dirPath
                                    });
                                }
                            }
                            else if (e is RpfFileEntry fe)
                            {
                                var filePath = NormalizeArchiveEntryPath(fe.Path);
                                if (!string.IsNullOrWhiteSpace(fe.Name) && !string.IsNullOrWhiteSpace(filePath))
                                {
                                    index.Hits.Add(new ArchiveSearchHit
                                    {
                                        IsDirectory = false,
                                        Name = fe.Name,
                                        Path = filePath
                                    });
                                    index.FilesByNormalizedPath[filePath] = fe;
                                    var firstSlash = filePath.IndexOf('\\');
                                    if (firstSlash > 0 && firstSlash + 1 < filePath.Length)
                                    {
                                        var withoutRoot = filePath.Substring(firstSlash + 1);
                                        if (!index.FilesByNormalizedPath.ContainsKey(withoutRoot))
                                        {
                                            index.FilesByNormalizedPath[withoutRoot] = fe;
                                        }
                                    }
                                }
                            }
                        }
                    }

                    if (cur.Children != null)
                    {
                        foreach (var child in cur.Children)
                        {
                            stack.Push(child);
                        }
                    }
                }

                lock (ArchiveCacheSync)
                {
                    ArchiveCache.RemoveAll(a => string.Equals(a.ArchivePath, fullArchivePath, StringComparison.OrdinalIgnoreCase));
                    ArchiveCache.Insert(0, index);
                    while (ArchiveCache.Count > MaxCachedArchives)
                    {
                        ArchiveCache.RemoveAt(ArchiveCache.Count - 1);
                    }
                }
                return index;
            }
            catch
            {
                return null;
            }
        }

        private static string TryExtractEntryInProcess(string archivePath, string entryPath, string destinationRoot)
        {
            var index = GetOrBuildArchiveIndex(archivePath);
            if (index == null) return null;

            var norm = NormalizeArchiveEntryPath(entryPath);
            if (!index.FilesByNormalizedPath.TryGetValue(norm, out var fe))
            {
                var firstSlash = norm.IndexOf('\\');
                if (firstSlash > 0 && firstSlash + 1 < norm.Length)
                {
                    index.FilesByNormalizedPath.TryGetValue(norm.Substring(firstSlash + 1), out fe);
                }
            }
            if (fe == null) return null;

            byte[] data;
            lock (index)
            {
                data = (fe.File ?? index.Root).ExtractFile(fe);
            }
            if (data == null || data.Length == 0) return null;

            if (fe is RpfResourceFileEntry re)
            {
                data = ResourceBuilder.AddResourceHeader(re, ResourceBuilder.Compress(data));
            }

            var safeRel = NormalizeArchiveEntryPath(fe.Path ?? norm);
            var target = Path.Combine(destinationRoot, safeRel);
            var dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(target, data);
            return target;
        }

        private static void ParseCarcolsVisibleMods(string xmlPath, Dictionary<string, CarcolsVisibleMod> target)
        {
            try
            {
                var doc = XDocument.Load(xmlPath);
                foreach (var item in doc.Descendants("visibleMods").Elements("Item"))
                {
                    var modelName = item.Element("modelName")?.Value?.Trim();
                    if (string.IsNullOrWhiteSpace(modelName)) continue;

                    var rec = new CarcolsVisibleMod
                    {
                        ModelName = modelName,
                        VmtType = item.Element("type")?.Value?.Trim() ?? string.Empty,
                        Bone = item.Element("bone")?.Value?.Trim() ?? "chassis"
                    };

                    var linked = item.Element("linkedModels");
                    if (linked != null)
                    {
                        foreach (var l in linked.Elements())
                        {
                            var lv = l.Value?.Trim();
                            if (!string.IsNullOrWhiteSpace(lv)) rec.LinkedModels.Add(lv);
                        }
                    }

                    var turnOff = item.Element("turnOffBones");
                    if (turnOff != null)
                    {
                        foreach (var b in turnOff.Elements())
                        {
                            var bv = b.Value?.Trim();
                            if (!string.IsNullOrWhiteSpace(bv)) rec.TurnOffBones.Add(bv);
                        }
                    }

                    target[modelName] = rec;
                }
            }
            catch
            {
            }
        }

        private static string StripVehicleStem(string fileName)
        {
            var stem = Path.GetFileNameWithoutExtension(fileName ?? string.Empty);
            if (stem.EndsWith("_hi", StringComparison.OrdinalIgnoreCase) || stem.EndsWith("+hi", StringComparison.OrdinalIgnoreCase))
            {
                stem = stem.Substring(0, stem.Length - 3);
            }
            return stem;
        }

        private static string MapVmtCategory(string vmt, string stem)
        {
            switch (vmt.ToUpperInvariant())
            {
                case "VMT_SPOILER": return "Спойлер";
                case "VMT_BUMPER_F": return "Бампер перед";
                case "VMT_BUMPER_R": return "Бампер зад";
                case "VMT_SKIRT": return "Пороги";
                case "VMT_EXHAUST": return "Выхлоп";
                case "VMT_GRILL": return "Решётка";
                case "VMT_BONNET": return "Капот";
                case "VMT_WING_L":
                case "VMT_WING_R": return "Крылья";
                case "VMT_ROOF": return "Крыша";
                case "VMT_CHASSIS":
                case "VMT_CHASSIS2":
                case "VMT_CHASSIS3":
                case "VMT_CHASSIS4":
                case "VMT_CHASSIS5":
                    return InferCategoryFromName(stem, "Кузов / Обвес");
                case "VMT_LIVERY_MOD": return "Ливреи";
                case "VMT_DOOR_L":
                case "VMT_DOOR_R": return "Двери";
                case "VMT_TRUNK": return "Багажник";
                default: return InferCategoryFromName(stem);
            }
        }

        private static string InferCategoryFromName(string stem, string fallback = "Прочее")
        {
            var l = (stem ?? string.Empty).ToLowerInvariant();
            if (l.Contains("livery")) return "Ливреи";
            if (l.Contains("bumper_f") || l.Contains("fbumper")) return "Бампер перед";
            if (l.Contains("bumper_r") || l.Contains("rbumper") || l.Contains("diff")) return "Бампер зад";
            if (l.Contains("spoiler")) return "Спойлер";
            if (l.Contains("grill")) return "Решётка";
            if (l.Contains("bonnet") || l.Contains("hood")) return "Капот";
            if (l.Contains("trunk") || l.Contains("boot")) return "Багажник";
            if (l.Contains("door_")) return "Двери";
            if (l.Contains("skirt")) return "Пороги";
            if (l.Contains("exh")) return "Выхлоп";
            if (l.Contains("roof")) return "Крыша";
            if (l.Contains("wing") || l.Contains("fender") || l.Contains("arch")) return "Крылья";
            if (l.Contains("chs") || l.Contains("chassis")) return "Кузов / Обвес";
            return fallback;
        }

        private static string InferAttachBone(string stem)
        {
            var l = (stem ?? string.Empty).ToLowerInvariant();
            if (l.Contains("door_l_dside") || l.Contains("door_dside_f")) return "door_dside_f";
            if (l.Contains("door_l_pside") || l.Contains("door_pside_f")) return "door_pside_f";
            if (l.Contains("door_r_dside") || l.Contains("door_dside_r")) return "door_dside_r";
            if (l.Contains("door_r_pside") || l.Contains("door_pside_r")) return "door_pside_r";
            if (l.Contains("trunk") || l.Contains("boot")) return "boot";
            if (l.Contains("bonnet") || l.Contains("hood")) return "bonnet";
            return "chassis";
        }

        private static string ComputeHashKey(string path)
        {
            unchecked
            {
                uint h = 2166136261;
                foreach (var ch in (path ?? string.Empty).ToLowerInvariant())
                {
                    h = (h ^ ch) * 16777619;
                }
                return h.ToString("X8");
            }
        }

        private sealed class CachedArchiveIndex
        {
            public string ArchivePath { get; init; } = string.Empty;
            public DateTime LastWriteUtc { get; init; }
            public RpfFile Root { get; init; }
            public Dictionary<string, RpfFileEntry> FilesByNormalizedPath { get; } = new Dictionary<string, RpfFileEntry>(StringComparer.OrdinalIgnoreCase);
            public List<ArchiveSearchHit> Hits { get; } = new List<ArchiveSearchHit>();
        }

        internal sealed class ArchiveSearchHit
        {
            public bool IsDirectory { get; init; }
            public string Name { get; init; } = string.Empty;
            public string Path { get; init; } = string.Empty;
        }

        private sealed class CarcolsVisibleMod
        {
            public string ModelName { get; init; } = string.Empty;
            public string VmtType { get; init; } = string.Empty;
            public string Bone { get; init; } = "chassis";
            public List<string> LinkedModels { get; } = new List<string>();
            public List<string> TurnOffBones { get; } = new List<string>();
        }
    }
}
