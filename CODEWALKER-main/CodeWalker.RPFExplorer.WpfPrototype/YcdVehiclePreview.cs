using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using CodeWalker.GameFiles;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal sealed class YcdVehiclePreview
    {
        private readonly Skeleton skeleton;
        private readonly Dictionary<ushort, Matrix4x4> inverseBind = new();
        private readonly List<(int Index, ushort Tag)> meshBones = new();
        private readonly List<(int MeshIndex, Matrix4x4 LocalTransform)> transforms = new();
        public NativeModelScene Scene { get; }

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

        private YcdVehiclePreview(NativeModelScene scene, Skeleton skeleton)
        {
            Scene = scene;
            this.skeleton = skeleton;
            skeleton.ResetBoneTransforms();
            var tagsByName = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
            foreach (var bone in skeleton.Bones.Items)
            {
                if (bone == null) continue;
                if (Matrix4x4.Invert(ToNumerics(bone), out var inverse)) inverseBind[bone.Tag] = inverse;
                if (!string.IsNullOrWhiteSpace(bone.Name)) tagsByName[bone.Name] = bone.Tag;
            }
            for (var index = 0; index < scene.Meshes.Count; index++)
            {
                var name = scene.Meshes[index].BoneName;
                if (!string.IsNullOrWhiteSpace(name) && tagsByName.TryGetValue(name, out var tag))
                    meshBones.Add((index, tag));
            }
        }

        private static Matrix4x4 ToNumerics(Bone bone)
        {
            var m = bone.AnimTransform;
            return new Matrix4x4(m.M11, m.M12, m.M13, 0f, m.M21, m.M22, m.M23, 0f,
                m.M31, m.M32, m.M33, 0f, m.M41, m.M42, m.M43, 1f);
        }

        public static async Task<YcdVehiclePreview> LoadAsync(string sourcePath, string sourceArchivePath, string sourceEntryPath, CancellationToken token)
        {
            var ycdStem = Path.GetFileNameWithoutExtension(sourcePath ?? string.Empty);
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
                        var extracted = await backend.ExtractForPreviewAsync(sourceArchivePath, texture.Path, cache, token);
                        if (!extracted.Equals(target, StringComparison.OrdinalIgnoreCase)) File.Copy(extracted, target, overwrite: true);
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
                        .FirstOrDefault(f => Path.GetFileName(f).IndexOf(carStem, StringComparison.OrdinalIgnoreCase) >= 0);
                }
            }

            if (string.IsNullOrEmpty(resolvedYftPath) || !File.Exists(resolvedYftPath) || token.IsCancellationRequested) return null;

            var scene = await Task.Run(() => InProcessModelSceneLoader.LoadOrGetCached(resolvedYftPath, null, out _, token), token);
            if (scene == null || scene.Meshes.Count == 0 || token.IsCancellationRequested) return null;

            var skeleton = scene.NativeSkeletonTemplate?.Clone();
            return skeleton?.BonesMap != null ? new YcdVehiclePreview(scene, skeleton) : null;
        }

        public void Apply(NativeModelRenderer renderer, WeaponPedAnimationController.StanceClip clip, float elapsed)
        {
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
