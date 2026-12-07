using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CodeWalker.GameFiles;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal sealed class YcdVehiclePreview
    {
        private readonly Skeleton skeleton;
        private readonly WeaponPedAnimationController deformingRig;
        private readonly Dictionary<ushort, Matrix4x4> inverseBind = new();
        private readonly List<(int Index, ushort Tag)> meshBones = new();
        private readonly List<(int MeshIndex, Matrix4x4 LocalTransform)> transforms = new();
        public NativeModelScene Scene { get; }
        public string ModelName { get; }
        public bool HasAnimatedMeshes => deformingRig != null || meshBones.Count > 0;
        public bool HasSkeleton => skeleton != null;

        private static readonly Matrix4x4 YUpToGtaMatrix = new Matrix4x4(
            1f, 0f, 0f, 0f,
            0f, 0f, 1f, 0f,
            0f, -1f, 0f, 0f,
            0f, 0f, 0f, 1f);

        private static readonly Matrix4x4 GtaToYUpMatrix = new Matrix4x4(
            1f, 0f, 0f, 0f,
            0f, 0f, -1f, 0f,
            0f, 1f, 0f, 0f,
            0f, 0f, 0f, 1f);

        private YcdVehiclePreview(NativeModelScene scene, Skeleton skeleton, string modelPath)
        {
            Scene = CreateSkinnedScene(scene, skeleton) ?? scene;
            ModelName = Path.GetFileNameWithoutExtension(modelPath);
            this.skeleton = skeleton;
            if (skeleton?.Bones?.Items == null) return;
            if (!ReferenceEquals(Scene, scene))
                deformingRig = WeaponPedAnimationController.CreateForYcd(Scene, skeleton.Clone());
            skeleton.ResetBoneTransforms();
            var tagsByName = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
            foreach (var bone in skeleton.Bones.Items)
            {
                if (bone == null) continue;
                if (Matrix4x4.Invert(ToNumerics(bone), out var inverse)) inverseBind[bone.Tag] = inverse;
                if (!string.IsNullOrWhiteSpace(bone.Name)) tagsByName[bone.Name] = bone.Tag;
            }
            for (var index = 0; index < Scene.Meshes.Count; index++)
            {
                var name = Scene.Meshes[index].BoneName;
                if (!Scene.Meshes[index].IsDynamicSkinned && !string.IsNullOrWhiteSpace(name) && tagsByName.TryGetValue(name, out var tag))
                    meshBones.Add((index, tag));
            }
        }

        private static NativeModelScene CreateSkinnedScene(NativeModelScene scene, Skeleton skeleton)
        {
            if (skeleton?.Bones?.Items == null || scene.IsFragment || scene.IsWeapon || scene.IsPropOrientationCorrected ||
                !scene.Meshes.Any(mesh => mesh.SkinBoneWeights != null)) return null;
            var prepared = new NativeModelScene
            {
                DirectoryPath = scene.DirectoryPath,
                NativeSkeletonTemplate = skeleton,
                VertexCount = scene.VertexCount,
                TriangleCount = scene.TriangleCount
            };
            foreach (var texture in scene.EmbeddedTextures) prepared.EmbeddedTextures.Add(texture.Key, texture.Value);
            prepared.Bones.AddRange(scene.Bones);
            var indices = skeleton.Bones.Items.Select((bone, index) => (Bone: bone, Index: (ushort)index))
                .Where(entry => entry.Bone != null).Select(entry => (entry.Bone.Tag, entry.Index))
                .GroupBy(bone => bone.Tag).ToDictionary(group => group.Key, group => group.First().Index);
            foreach (var mesh in scene.Meshes)
            {
                var clone = FreemodePedService.CloneMesh(mesh, mesh.Positions, mesh.Normals, mesh.GtaPositions, mesh.GtaNormals);
                var joints = mesh.SkinIndicesAreTags ? mesh.SkinBoneTags : mesh.SkinBoneIndices;
                if (mesh.GtaPositions != null && joints?.Length == mesh.GtaPositions.Length * 4 &&
                    mesh.SkinBoneWeights?.Length == joints.Length)
                {
                    if (mesh.SkinIndicesAreTags)
                        clone.SkinBoneIndices = joints.Select(tag => indices.GetValueOrDefault(tag)).ToArray();
                    clone.IsDynamicSkinned = true;
                }
                prepared.Meshes.Add(clone);
            }
            return prepared.Meshes.Any(mesh => mesh.IsDynamicSkinned) ? prepared : null;
        }

        private static Matrix4x4 ToNumerics(Bone bone)
        {
            var m = bone.AnimTransform;
            return new Matrix4x4(m.M11, m.M12, m.M13, 0f, m.M21, m.M22, m.M23, 0f,
                m.M31, m.M32, m.M33, 0f, m.M41, m.M42, m.M43, 1f);
        }

        public static async Task<YcdVehiclePreview> LoadAsync(string sourcePath, string sourceArchivePath, string sourceEntryPath, CancellationToken token)
        {
            var ycdStem = Path.GetFileNameWithoutExtension(sourceEntryPath ?? sourcePath ?? string.Empty);
            var carStem = ycdStem.StartsWith("va_", StringComparison.OrdinalIgnoreCase) ? ycdStem.Substring(3) : ycdStem;
            if (string.IsNullOrWhiteSpace(carStem)) return null;

            string resolvedYftPath = null;
            if (!string.IsNullOrWhiteSpace(sourceArchivePath) && File.Exists(sourceArchivePath))
            {
                using var backend = new RpfCliBackend();
                var folder = Path.GetDirectoryName(sourceEntryPath?.Replace('/', '\\'));
                var files = new List<(string Name, string Path)>();
                if (!string.IsNullOrEmpty(folder))
                {
                    try
                    {
                        var contents = await backend.BrowseAsync(sourceArchivePath, folder, null, token);
                        files.AddRange(contents.Files.Select(file => (file.Name, file.Path)));
                    }
                    catch (InvalidOperationException ex) { AppLog.Write("YCD companion folder: " + ex.Message); }
                }

                bool IsModel(string name) => name.Equals(carStem + ".yft", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(carStem + "_hi.yft", StringComparison.OrdinalIgnoreCase);
                if (!files.Any(file => IsModel(file.Name)))
                {
                    var hits = await VehicleTuningService.SearchArchiveEntriesAsync(sourceArchivePath, token);
                    files = hits.Where(hit => !hit.IsDirectory && !hit.Path.Contains("_mods.rpf", StringComparison.OrdinalIgnoreCase))
                        .Select(hit => (hit.Name, hit.Path)).ToList();
                }

                var selected = files.Where(file => IsModel(file.Name))
                    .OrderByDescending(file => file.Name.EndsWith("_hi.yft", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
                if (selected.Path != null)
                {
                    var cache = CacheManager.ForSource("YcdVehicleModel", sourcePath);
                    resolvedYftPath = await backend.ExtractForPreviewAsync(sourceArchivePath, selected.Path, cache, token);
                    var modelDirectory = Path.GetDirectoryName(resolvedYftPath);
                    foreach (var texture in files.Where(file => file.Name.Equals(carStem + ".ytd", StringComparison.OrdinalIgnoreCase) ||
                        file.Name.Equals(carStem + "+hi.ytd", StringComparison.OrdinalIgnoreCase)))
                    {
                        var target = Path.Combine(modelDirectory, texture.Name);
                        if (File.Exists(target)) continue;
                        try
                        {
                            var extracted = await backend.ExtractForPreviewAsync(sourceArchivePath, texture.Path, cache, token);
                            if (File.Exists(extracted) && !extracted.Equals(target, StringComparison.OrdinalIgnoreCase))
                                File.Copy(extracted, target, overwrite: true);
                        }
                        catch (Exception ex) when (IsAssetReadError(ex)) { AppLog.Write("YCD vehicle texture: " + ex.Message); }
                    }
                }
            }

            if (string.IsNullOrEmpty(resolvedYftPath) || !File.Exists(resolvedYftPath))
            {
                var dir = Path.GetDirectoryName(sourcePath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    resolvedYftPath = Directory.EnumerateFiles(dir, "*.yft")
                        .OrderByDescending(f => Path.GetFileName(f).Equals(carStem + "_hi.yft", StringComparison.OrdinalIgnoreCase))
                        .ThenByDescending(f => Path.GetFileName(f).Equals(carStem + ".yft", StringComparison.OrdinalIgnoreCase))
                        .FirstOrDefault(f => Path.GetFileName(f).Equals(carStem + ".yft", StringComparison.OrdinalIgnoreCase) ||
                            Path.GetFileName(f).Equals(carStem + "_hi.yft", StringComparison.OrdinalIgnoreCase));
                }
            }

            if (string.IsNullOrEmpty(resolvedYftPath) || !File.Exists(resolvedYftPath) || token.IsCancellationRequested) return null;

            var scene = await Task.Run(() => InProcessModelSceneLoader.LoadOrGetCached(resolvedYftPath, null, out _, token), token);
            if (scene == null || scene.Meshes.Count == 0 || token.IsCancellationRequested) return null;

            var skeleton = scene.NativeSkeletonTemplate?.Clone();
            return skeleton?.BonesMap != null ? new YcdVehiclePreview(scene, skeleton, resolvedYftPath) : null;
        }

        private static readonly Regex AssetNames = new(
            @"(?:^|[^a-z0-9_])(?<stem>(?:va|prop|v|hei|p|w|a_c|[ausgc]_[mf]_[a-z]|ig|cs|csb|mp|hc)_[a-z0-9_]+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex NumberedPedName = new(
            @"^[ausgc]_[mf]_[a-z]_.+?_\d{2,3}(?=_|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly string[] ModelExtensions = { ".ydd", ".ydr", ".yft" };
        private static readonly string[] VehicleExtensions = { ".yft" };

        internal static bool IsAssetReadError(Exception error) =>
            error is IOException or InvalidOperationException or UnauthorizedAccessException or FormatException or ArgumentException;

        private static IEnumerable<string> RankedStems(string stem)
        {
            if (string.IsNullOrWhiteSpace(stem) || stem.Contains("freemode", StringComparison.OrdinalIgnoreCase)) yield break;
            var vehicle = stem.StartsWith("va_", StringComparison.OrdinalIgnoreCase);
            if (vehicle) stem = stem[3..];
            var ped = NumberedPedName.Match(stem);
            if (ped.Success && ped.Length < stem.Length) yield return ped.Value;
            yield return stem;
            var separator = stem.LastIndexOf('_');
            for (var depth = 0; separator > 3 && depth < 5; depth++)
            {
                stem = stem[..separator];
                // Keep model categories and ped families out of the name candidates.
                if (stem.Count(c => c == '_') < (vehicle ? 0 : 1) ||
                    (!vehicle && stem.Length <= 7) || ped.Success && stem.Length < ped.Length) yield break;
                yield return stem;
                separator = stem.LastIndexOf('_');
            }
        }

        internal static async Task<YcdVehiclePreview> FindCompanionAsync(string ycd, string archive, string selector,
            YcdPreviewEngine.ClipDescriptor clip, CancellationToken token)
        {
            var fileStem = Path.GetFileNameWithoutExtension(selector ?? ycd);
            var vehicle = fileStem?.StartsWith("va_", StringComparison.OrdinalIgnoreCase) == true;
            var types = vehicle ? VehicleExtensions : ModelExtensions;
            var hints = AssetNames.Matches($"{clip.Name}/{clip.AnimationName}/{fileStem}").Cast<Match>()
                .Select(match => match.Groups["stem"].Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToArray();
            using var backend = new RpfCliBackend();
            var settings = ExplorerSettings.Current;
            var game = settings.GtaPath;
            var folder = Path.GetDirectoryName(ycd);
            var pedModel = !vehicle && hints.Length == 0 &&
                fileStem?.StartsWith("move_p_", StringComparison.OrdinalIgnoreCase) != true &&
                fileStem?.EndsWith("@multiplayer", StringComparison.OrdinalIgnoreCase) != true
                    ? await FindPedBindingAsync() : null;

            var stems = hints.SelectMany(RankedStems)
                .Prepend(vehicle ? fileStem[3..] : fileStem)
                .Prepend(pedModel)
                .Where(stem => !string.IsNullOrWhiteSpace(stem) && !stem.Contains("freemode", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (stems.Length == 0) return null;
            var modelNames = stems.SelectMany(stem => vehicle
                ? new[] { stem + "_hi.yft", stem + ".yft" }
                : types.Select(ext => stem + ext)).ToArray();
            var priorities = modelNames.Select((name, index) => (name, index))
                .GroupBy(item => item.name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().index, StringComparer.OrdinalIgnoreCase);
            var queries = stems.Where(stem => stem.Length >= 4 &&
                !stems.Any(other => other.Length < stem.Length && stem.StartsWith(other + "_", StringComparison.OrdinalIgnoreCase))).ToArray();

            var local = modelNames.Select(name => Path.Combine(folder ?? string.Empty, name)).Where(File.Exists);
            var selected = await TryModelsAsync(local);
            if (selected != null) return selected;

            if (File.Exists(archive))
            {
                var location = Path.GetDirectoryName(selector?.Replace('/', '\\'));
                try
                {
                    var files = (await backend.BrowseAsync(archive, location, null, token)).Files;
                    var entries = files.Where(entry => priorities.ContainsKey(entry.Name))
                        .Select(entry => (entry.Name, entry.Path));
                    selected = await TryModelsAsync(await ExtractArchiveModelsAsync(entries, files));
                    if (selected != null) return selected;
                }
                catch (Exception ex) when (IsAssetReadError(ex)) { AppLog.Write("YCD companion folder: " + ex.Message); }

                foreach (var query in queries)
                {
                    var found = await FindEntriesAsync(archive, query);
                    var entries = found.Where(entry => priorities.ContainsKey(entry.Name)).Select(entry => (entry.Name, entry.Path));
                    selected = await TryModelsAsync(await ExtractArchiveModelsAsync(entries, null));
                    if (selected != null) return selected;
                }
            }

            if (!Directory.Exists(game)) return null;
            var gameRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(game)) + Path.DirectorySeparatorChar;
            foreach (var query in queries)
            {
                var matching = await FindEntriesAsync(game, query);
                var paths = new List<string>();
                foreach (var entry in matching.Where(entry =>
                    priorities.ContainsKey(entry.Name) && !string.IsNullOrEmpty(entry.Archive) && File.Exists(entry.Archive))
                    .OrderBy(entry => priorities[entry.Name]).Take(12))
                {
                    try
                    {
                        if (!Path.GetFullPath(entry.Archive).StartsWith(gameRoot, StringComparison.OrdinalIgnoreCase)) continue;
                        var gameArchive = Path.GetRelativePath(game, entry.Archive);
                        var path = await Task.Run(() => GamePreviewAssets.Extract(game, settings.GtaGen9, gameArchive, entry.Path, token), token);
                        if (path == null) continue;
                        paths.Add(path);
                        await Task.Run(() =>
                        {
                            var stem = Path.ChangeExtension(entry.Path, null);
                            if (vehicle && stem.EndsWith("_hi", StringComparison.OrdinalIgnoreCase)) stem = stem[..^3];
                            GamePreviewAssets.Extract(game, settings.GtaGen9, gameArchive, stem + ".ytd", token);
                            if (vehicle) GamePreviewAssets.Extract(game, settings.GtaGen9, gameArchive, stem + "+hi.ytd", token);
                        }, token);
                    }
                    catch (Exception ex) when (IsAssetReadError(ex)) { AppLog.Write("YCD game companion: " + ex.Message); }
                }
                selected = await TryModelsAsync(paths);
                if (selected != null) return selected;
            }
            return null;

            async Task<string> FindPedBindingAsync()
            {
                const string installedMetadataEntry = @"update.rpf\x64\data\peds.ymt";
                const string installedUpdateArchive = @"update\update.rpf";
                var paths = new List<string>();
                if (!string.IsNullOrEmpty(folder))
                {
                    paths.Add(Path.Combine(folder, "peds.meta"));
                    paths.Add(Path.Combine(folder, "peds.ymt"));
                }

                if (File.Exists(archive) && !string.Equals(archive, Path.Combine(game ?? string.Empty, installedUpdateArchive), StringComparison.OrdinalIgnoreCase))
                {
                    var cache = CacheManager.ForSource("YcdPedDefinitions", ycd);
                    var candidates = await FindEntriesAsync(archive, "peds");
                    foreach (var entry in candidates.Where(entry =>
                        entry.Name.Equals("peds.meta", StringComparison.OrdinalIgnoreCase) ||
                        entry.Name.Equals("peds.ymt", StringComparison.OrdinalIgnoreCase)).Take(12))
                    {
                        try { paths.Add(await backend.ExtractForPreviewAsync(archive, entry.Path, cache, token)); }
                        catch (Exception ex) when (IsAssetReadError(ex)) { AppLog.Write("YCD archive ped metadata: " + ex.Message); }
                    }
                }

                var contextual = await Task.Run(() => YcdPedBindings.FindUniqueModel(paths, fileStem), token);
                if (contextual != null || !Directory.Exists(game)) return contextual;
                return await Task.Run(() =>
                {
                    var installed = GamePreviewAssets.Extract(game, settings.GtaGen9, installedUpdateArchive, installedMetadataEntry, token);
                    return YcdPedBindings.FindUniqueModel(new[] { installed }, fileStem);
                }, token);
            }

            async Task<IReadOnlyList<RpfSearchResult>> FindEntriesAsync(string root, string query)
            {
                try { return await backend.SearchAsync(root, query, null, null, null, null, null, token); }
                catch (Exception ex) when (IsAssetReadError(ex))
                {
                    AppLog.Write("YCD companion search: " + ex.Message);
                    return Array.Empty<RpfSearchResult>();
                }
            }

            async Task<List<string>> ExtractArchiveModelsAsync(IEnumerable<(string Name, string Path)> entries, List<RpfNode> files)
            {
                var paths = new List<string>();
                var cache = CacheManager.ForSource("YcdCompanion", ycd);
                foreach (var entry in entries.OrderBy(entry => priorities[entry.Name]).Take(12))
                {
                    try
                    {
                        paths.Add(await backend.ExtractForPreviewAsync(archive, entry.Path, cache, token));
                        var textureName = Path.ChangeExtension(entry.Name, ".ytd");
                        var texture = files?.FirstOrDefault(file => file.Name.Equals(textureName, StringComparison.OrdinalIgnoreCase));
                        await backend.ExtractForPreviewAsync(archive, texture?.Path ?? Path.ChangeExtension(entry.Path, ".ytd"), cache, token);
                    }
                    catch (Exception ex) when (IsAssetReadError(ex)) { AppLog.Write("YCD archive companion: " + ex.Message); }
                }
                return paths;
            }

            async Task<YcdVehiclePreview> TryModelsAsync(IEnumerable<string> paths)
            {
                var existing = paths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                foreach (var path in existing)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var found = await Task.Run(() =>
                        {
                            var scene = InProcessModelSceneLoader.LoadOrGetCached(path, null, out _, token);
                            if (scene?.Meshes == null || scene.Meshes.Count == 0) return null;
                            var rig = scene.NativeSkeletonTemplate?.Clone();
                            if (Path.GetExtension(path).Equals(".ydd", StringComparison.OrdinalIgnoreCase) &&
                                (rig?.BonesMap == null || !YcdPreviewEngine.MatchesSkeleton(clip, rig)))
                            {
                                var sibling = Path.ChangeExtension(path, ".yft");
                                if (existing.Contains(sibling, StringComparer.OrdinalIgnoreCase))
                                {
                                    var entry = FreemodePedService.CreateEntry(sibling, out var data);
                                    var yft = RpfFile.GetFile<YftFile>(entry, data);
                                    rig = yft?.Fragment?.Drawable?.Skeleton?.Clone() ?? rig;
                                }
                            }
                            if (rig?.BonesMap is { Count: > 0 } && !YcdPreviewEngine.MatchesSkeleton(clip, rig))
                            {
                                if (!Path.GetExtension(path).Equals(".ydr", StringComparison.OrdinalIgnoreCase)) return null;
                                rig = null;
                            }
                            return new YcdVehiclePreview(scene, rig, path);
                        }, token);
                        if (found != null) return found;
                    }
                    catch (Exception ex) when (IsAssetReadError(ex))
                    {
                        AppLog.Write("YCD companion model: " + ex.Message);
                    }
                }
                return null;
            }
        }

        public void Apply(NativeModelRenderer renderer, WeaponPedAnimationController.StanceClip clip, float elapsed)
        {
            if (skeleton?.BonesMap == null) return;
            deformingRig?.ApplyYcdPose(renderer, clip, elapsed);
            if (meshBones.Count == 0) return;
            foreach (var bone in skeleton.Bones.Items) bone.ResetAnimTransform();
            clip.PrimarySegment.Apply(skeleton, elapsed, lockToStart: false);
            foreach (var bone in skeleton.Bones.Items) bone.UpdateAnimTransform();

            transforms.Clear();
            foreach (var (index, tag) in meshBones)
            {
                if (!skeleton.BonesMap.TryGetValue(tag, out var bone) ||
                    !inverseBind.TryGetValue(tag, out var bind)) continue;
                transforms.Add((index, YUpToGtaMatrix * bind * ToNumerics(bone) * GtaToYUpMatrix));
            }
            renderer.SetMultipleMeshTransforms(transforms);
        }
    }
}
