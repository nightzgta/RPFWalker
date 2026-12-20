using CodeWalker.GameFiles;
using CodeWalker.ModelViewer;
using CodeWalker.Utils;
using SharpDX;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Builds NativeModelScene objects directly in-process via ModelViewerSceneAdapter
    /// with decoded BGRA32 texture buffers in memory, avoiding external converter spawn
    /// and PNG encode/decode disk round-trips on open.
    /// </summary>
    internal static class InProcessModelSceneLoader
    {
        private const int MaxCacheEntries = 4;
        private static readonly object cacheLock = new object();
        private static readonly Dictionary<string, LinkedListNode<CachedSceneEntry>> cacheByPath =
            new Dictionary<string, LinkedListNode<CachedSceneEntry>>(StringComparer.OrdinalIgnoreCase);
        private static readonly LinkedList<CachedSceneEntry> cacheLru = new LinkedList<CachedSceneEntry>();

        private sealed class CachedSceneEntry
        {
            public string Key { get; init; }
            public long DependencyStampTicks { get; init; }
            public NativeModelScene Scene { get; init; }
        }

        public static void ClearCache()
        {
            lock (cacheLock)
            {
                cacheByPath.Clear();
                cacheLru.Clear();
            }
        }

        public static NativeModelScene LoadOrGetCached(
            string extractedPath,
            string sceneDirectory,
            out bool cacheHit,
            CancellationToken cancellationToken = default,
            string preferredYtdPath = null,
            Func<RpfPreviewResource> readArchiveModel = null,
            StudioFile[] vehicleFiles = null)
        {
            if (string.IsNullOrWhiteSpace(extractedPath)) throw new ArgumentNullException(nameof(extractedPath));
            var fullPath = Path.GetFullPath(extractedPath);
            if (readArchiveModel == null && !File.Exists(fullPath)) throw new FileNotFoundException("Файл модели не найден.", fullPath);

            var hasPreferredYtd = !string.IsNullOrWhiteSpace(preferredYtdPath) && File.Exists(preferredYtdPath);
            var fullPreferredYtd = hasPreferredYtd ? Path.GetFullPath(preferredYtdPath) : null;
            var cacheKey = fullPreferredYtd != null ? $"{fullPath}|ytd:{fullPreferredYtd}" : fullPath;

            cancellationToken.ThrowIfCancellationRequested();
            if (vehicleFiles != null)
                foreach (var file in vehicleFiles) cacheKey += $"|vehicle:{file.FullPath}:{file.Stamp:X}";
            var dependencyStamp = ComputeDependencyStampTicks(fullPath, fullPreferredYtd);

            lock (cacheLock)
            {
                if (cacheByPath.TryGetValue(cacheKey, out var existingNode))
                {
                    if (existingNode.Value.DependencyStampTicks == dependencyStamp)
                    {
                        cacheLru.Remove(existingNode);
                        cacheLru.AddFirst(existingNode);
                        cacheHit = true;
                        return existingNode.Value.Scene;
                    }

                    cacheLru.Remove(existingNode);
                    cacheByPath.Remove(cacheKey);
                }
            }

            cacheHit = false;
            var built = BuildScene(fullPath, sceneDirectory, cancellationToken, fullPreferredYtd, readArchiveModel, vehicleFiles);

            lock (cacheLock)
            {
                if (cacheByPath.TryGetValue(cacheKey, out var raceNode))
                {
                    cacheLru.Remove(raceNode);
                    cacheByPath.Remove(cacheKey);
                }

                var entry = new CachedSceneEntry
                {
                    Key = cacheKey,
                    DependencyStampTicks = dependencyStamp,
                    Scene = built
                };
                var node = new LinkedListNode<CachedSceneEntry>(entry);
                cacheLru.AddFirst(node);
                cacheByPath[cacheKey] = node;

                while (cacheLru.Count > MaxCacheEntries && cacheLru.Last != null)
                {
                    var evicted = cacheLru.Last;
                    cacheLru.RemoveLast();
                    cacheByPath.Remove(evicted.Value.Key);
                }
            }

            return built;
        }

        private static long ComputeDependencyStampTicks(string fullPath, string preferredYtdPath = null)
        {
            var model = new FileInfo(fullPath);
            var fingerprint = model.Exists ? model.LastWriteTimeUtc.Ticks ^ model.Length : 0L;
            var directory = model.Directory;
            if (directory?.Exists == true)
            {
                foreach (var dependency in directory.EnumerateFiles("*.ytd").OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase))
                    Include(dependency);
            }
            if (!string.IsNullOrEmpty(preferredYtdPath)) Include(new FileInfo(preferredYtdPath));
            return fingerprint;

            void Include(FileInfo dependency)
            {
                if (!dependency.Exists) return;
                fingerprint = unchecked((fingerprint * 1099511628211L) ^
                    dependency.LastWriteTimeUtc.Ticks ^ dependency.Length ^
                    StringComparer.OrdinalIgnoreCase.GetHashCode(dependency.Name));
            }
        }

        private static readonly object jenkSeedLock = new object();
        private static bool knownVehicleShadersSeeded;

        private static readonly string[] KnownVehicleShaderNames =
        {
            "vehicle_paint1.sps", "vehicle_paint2.sps", "vehicle_paint3.sps", "vehicle_paint4.sps",
            "vehicle_paint5.sps", "vehicle_paint6.sps", "vehicle_paint7.sps", "vehicle_paint8.sps", "vehicle_paint9.sps",
            "vehicle_paint1_enveff.sps", "vehicle_paint2_enveff.sps", "vehicle_paint3_enveff.sps", "vehicle_paint4_enveff.sps",
            "vehicle_paint5_enveff.sps", "vehicle_paint6_enveff.sps", "vehicle_paint7_enveff.sps", "vehicle_paint8_enveff.sps", "vehicle_paint9_enveff.sps",
            "vehicle_mesh.sps", "vehicle_mesh_enveff.sps", "vehicle_mesh2_enveff.sps", "vehicle_mesh_emissive.sps", "vehicle_mesh2_emissive.sps",
            "vehicle_basic.sps", "vehicle_basic_enveff.sps",
            "vehicle_vehglass.sps", "vehicle_vehglass_inner.sps", "vehicle_vehglass_crack.sps", "vehicle_vehglass_crack_inner.sps",
            "vehicle_tire.sps", "vehicle_tire_emissive.sps", "vehicle_tire_purple.sps",
            "vehicle_lightsemissive.sps", "vehicle_lightsemissive_siren.sps", "vehicle_lightsemissive_opaque.sps", "vehicle_emissive_opaque.sps",
            "vehicle_chrome.sps", "vehicle_chrome_enveff.sps", "vehicle_metallic.sps", "vehicle_metallic_enveff.sps",
            "vehicle_interior.sps", "vehicle_interior2.sps", "vehicle_shuts.sps", "vehicle_generic_smallspecmap.sps",
            "vehicle_badges.sps", "vehicle_decal.sps", "vehicle_decal2.sps", "vehicle_detail.sps",
            "vehicle_dash_emissive.sps", "vehicle_dash_emissive_opaque.sps", "vehicle_licenseplate.sps",
            "vehicle_cloth.sps", "vehicle_cloth2.sps", "vehicle_track.sps", "vehicle_track2.sps", "vehicle_track_siren.sps",
            "DiffuseSampler", "BumpSampler", "SpecSampler", "DetailSampler", "EnvironmentSampler", "SpecSampler2", "DirtSampler", "DiffuseSampler2",
            "diffusesampler", "bumpsampler", "specsampler", "detailsampler", "environmentsampler", "specsampler2", "dirtsampler", "diffusesampler2"
        };

        private static void EnsureKnownVehicleShadersInJenkIndex()
        {
            if (knownVehicleShadersSeeded) return;
            lock (jenkSeedLock)
            {
                if (knownVehicleShadersSeeded) return;
                foreach (var shaderName in KnownVehicleShaderNames)
                {
                    JenkIndex.Ensure(shaderName);
                    if (shaderName.EndsWith(".sps", StringComparison.OrdinalIgnoreCase))
                    {
                        JenkIndex.Ensure(shaderName.Substring(0, shaderName.Length - 4));
                    }
                }
                knownVehicleShadersSeeded = true;
            }
        }

        private static NativeModelScene BuildScene(string fullPath, string sceneDirectory, CancellationToken cancellationToken, string preferredYtdPath, Func<RpfPreviewResource> readArchiveModel, StudioFile[] vehicleFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureKnownVehicleShadersInJenkIndex();
            var name = Path.GetFileName(fullPath);
            var resourceWatch = System.Diagnostics.Stopwatch.StartNew();
            var resource = readArchiveModel?.Invoke();
            var packedData = resource == null ? File.ReadAllBytes(fullPath) : null;
            var readMs = resourceWatch.Elapsed.TotalMilliseconds;
            resourceWatch.Restart();
            resource ??= RpfPreviewResource.FromPacked(packedData);
            var entry = resource.CreateEntry(fullPath);

            var unpackMs = resourceWatch.Elapsed.TotalMilliseconds;
            resourceWatch.Restart();
            var adapter = new ModelViewerSceneAdapter(null, null, null);
            var session = adapter.Open(entry, resource.Data);
            var parseMs = resourceWatch.Elapsed.TotalMilliseconds;
            resourceWatch.Restart();
            var result = BuildSceneFromSession(fullPath, sceneDirectory, cancellationToken, preferredYtdPath, adapter, session, vehicleFiles: vehicleFiles);
            AppLog.Write(FormattableString.Invariant(
                $"[MODEL_VIEWER] {name} resourceReadMs={readMs:F1} resourceUnpackMs={unpackMs:F1} resourceParseMs={parseMs:F1} sceneBuildMs={resourceWatch.Elapsed.TotalMilliseconds:F1}"));
            return result;
        }

        internal static NativeModelScene LoadParticleDrawable(string sourcePath, ParticleDrawable model, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            EnsureKnownVehicleShadersInJenkIndex();
            var name = model.Name?.Value ?? model.NameHash.ToString();
            var adapter = new ModelViewerSceneAdapter(null, null, null);
            var session = adapter.OpenParticleDrawable(name, model);
            return BuildSceneFromSession(sourcePath, null, token, null, adapter, session);
        }

        // A map can reference hundreds of unrelated drawables. Use only its
        // assigned dictionary and exact sampler matches, without sibling probing.
        internal static NativeModelScene LoadWorldModel(string path, RpfPreviewResource resource,
            IReadOnlyList<Texture> textures, Func<Texture, NativeTexturePixels> decode, HashSet<uint> drawables, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var adapter = new ModelViewerSceneAdapter(null, null, null);
            var session = adapter.Open(resource.CreateEntry(path), resource.Data);
            return BuildSceneFromSession(path, null, token, null, adapter, session, textures, decode, drawables);
        }

        private static NativeModelScene BuildSceneFromSession(string fullPath, string sceneDirectory, CancellationToken cancellationToken,
            string preferredYtdPath, ModelViewerSceneAdapter adapter, ModelViewerSession session,
            IReadOnlyList<Texture> worldTextures = null, Func<Texture, NativeTexturePixels> decode = null,
            HashSet<uint> drawables = null, StudioFile[] vehicleFiles = null)
        {
            var name = Path.GetFileName(fullPath);
            var propCorrection = session.UsePreviewOrientationCorrection || ModelTextureMatcher.NeedsPropOrientationCorrection(name)
                || (session.Ydd != null && name.EndsWith("_p.ydd", StringComparison.OrdinalIgnoreCase) &&
                    session.Ydd.Dict?.Keys.Any(StudioPedParts.IsProp) == true);

            Texture diffuseTexture = null;

            var siblingTexturesByKey = new Dictionary<string, (Texture Texture, string SourceName)>(StringComparer.OrdinalIgnoreCase);
            var preferredTexturesByKey = new Dictionary<string, (Texture Texture, string SourceName)>(StringComparer.OrdinalIgnoreCase);
            Texture siblingPrimaryDiffuse = null;
            string siblingPrimaryDiffuseSource = string.Empty;
            Texture preferredPrimaryDiffuse = null;
            string preferredPrimaryDiffuseSource = string.Empty;
            Texture variantDiffuse = null;
            string variantDiffuseSource = null;
            var hasPreferredOverride = !string.IsNullOrWhiteSpace(preferredYtdPath) && File.Exists(preferredYtdPath);
            var preferredIsVariant = hasPreferredOverride && ModelTextureMatcher.IsVariantDictionary(preferredYtdPath);
            var hasMatchedSiblingYtd = false;
            var orderedYtdCandidates = new List<string>();
            if (hasPreferredOverride)
            {
                orderedYtdCandidates.Add(preferredYtdPath);
            }
            var modelFolder = Path.GetDirectoryName(fullPath);
            if (worldTextures != null)
            {
                foreach (var tex in worldTextures)
                {
                    var key = ModelTextureMatcher.NormalizeTextureKey(tex.Name);
                    if (!string.IsNullOrEmpty(key)) siblingTexturesByKey.TryAdd(key, (tex, "world.ytd"));
                }
            }
            else if (!string.IsNullOrEmpty(modelFolder) && Directory.Exists(modelFolder))
            {
                var matchedYtds = ModelTextureMatcher.FindMatchingYtdNames(
                    name,
                    Directory.EnumerateFiles(modelFolder, "*.ytd"),
                    Path.GetFileName);
                hasMatchedSiblingYtd = matchedYtds.Count > 0 || hasPreferredOverride;
                foreach (var siblingYtdPath in matchedYtds.Take(4))
                {
                    if (hasPreferredOverride && string.Equals(Path.GetFullPath(siblingYtdPath), Path.GetFullPath(preferredYtdPath), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    orderedYtdCandidates.Add(siblingYtdPath);
                }
            }

            foreach (var siblingYtdPath in orderedYtdCandidates)
            {
                var isPreferredFile = hasPreferredOverride &&
                    string.Equals(Path.GetFullPath(siblingYtdPath), Path.GetFullPath(preferredYtdPath), StringComparison.OrdinalIgnoreCase);
                try
                {
                    var ytdFile = YtdTextureDecoder.LoadYtd(siblingYtdPath);
                    var texturesInDict = YtdTextureDecoder.GetTextures(ytdFile);
                    if (texturesInDict.Count == 0) continue;

                    var sourceFileName = Path.GetFileName(siblingYtdPath);
                    var rankedDiffuse = ModelTextureMatcher.SelectVariantDiffuse(sourceFileName, texturesInDict);
                    if (rankedDiffuse != null && variantDiffuse == null)
                    {
                        variantDiffuse = rankedDiffuse;
                        variantDiffuseSource = sourceFileName;
                    }
                    if (isPreferredFile && rankedDiffuse != null)
                    {
                        preferredPrimaryDiffuse = rankedDiffuse;
                        preferredPrimaryDiffuseSource = sourceFileName;
                    }
                    foreach (var tex in texturesInDict)
                    {
                        var key = ModelTextureMatcher.NormalizeTextureKey(tex.Name);
                        if (!string.IsNullOrEmpty(key))
                        {
                            if (!siblingTexturesByKey.ContainsKey(key)) siblingTexturesByKey[key] = (tex, sourceFileName);
                            if (isPreferredFile && !preferredTexturesByKey.ContainsKey(key)) preferredTexturesByKey[key] = (tex, sourceFileName);
                        }
                        if (YtdTextureDecoder.GetTextureSortPriority(tex.Name) == 0)
                        {
                            if (siblingPrimaryDiffuse == null)
                            {
                                siblingPrimaryDiffuse = tex;
                                siblingPrimaryDiffuseSource = sourceFileName;
                            }
                            if (isPreferredFile && !preferredIsVariant && preferredPrimaryDiffuse == null)
                            {
                                preferredPrimaryDiffuse = tex;
                                preferredPrimaryDiffuseSource = sourceFileName;
                            }
                        }
                    }

                    if (siblingPrimaryDiffuse == null)
                    {
                        siblingPrimaryDiffuse = YtdTextureDecoder.SelectBestThumbnailTexture(ytdFile) ?? texturesInDict[0];
                        siblingPrimaryDiffuseSource = sourceFileName;
                    }
                    if (isPreferredFile && !preferredIsVariant && preferredPrimaryDiffuse == null)
                    {
                        preferredPrimaryDiffuse = YtdTextureDecoder.SelectBestThumbnailTexture(ytdFile) ?? texturesInDict[0];
                        preferredPrimaryDiffuseSource = sourceFileName;
                    }
                }
                catch
                {
                    // Corrupt or locked sibling YTD must not block opening geometry.
                }
            }

            var isFragmentDocument = session.Kind == ModelViewerDocumentKind.Fragment;
            var distinctShaderCount = session.Materials
                .Select(m => m?.ShaderFileName ?? m?.ShaderName ?? string.Empty)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            var allowRandomDiffuseFallback = worldTextures == null && !isFragmentDocument && (distinctShaderCount <= 1 || (hasMatchedSiblingYtd && siblingPrimaryDiffuse != null));

            if (hasPreferredOverride && preferredPrimaryDiffuse != null)
            {
                diffuseTexture = preferredPrimaryDiffuse;
            }
            else if (allowRandomDiffuseFallback)
            {
                diffuseTexture = variantDiffuse ?? siblingPrimaryDiffuse;
            }

            var scene = new NativeModelScene
            {
                DirectoryPath = !string.IsNullOrWhiteSpace(sceneDirectory)
                    ? Path.GetFullPath(sceneDirectory)
                    : Path.GetDirectoryName(fullPath),
                IsPropOrientationCorrected = propCorrection,
                IsFragment = isFragmentDocument
            };

            var registeredTextures = new Dictionary<Texture, string>(ReferenceEqualityComparer.Instance);
            var registeredSharedTextures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var invalidChars = Path.GetInvalidFileNameChars();

            string RegisterEmbeddedTexture(Texture texture, string keyName)
            {
                if (texture == null) return null;
                if (registeredTextures.TryGetValue(texture, out var cachedKey)) return cachedKey;

                try
                {
                    if (decode != null)
                    {
                        var mip = decode(texture);
                        if (mip == null) return null;
                        scene.EmbeddedTextures[keyName] = mip;
                        registeredTextures[texture] = keyName;
                        return keyName;
                    }
                    var pixels = YtdTextureDecoder.DecodeMipPixels(texture, 0);
                    if (pixels == null || texture.Width <= 0 || texture.Height <= 0 || pixels.Length < texture.Width * texture.Height * 4)
                    {
                        return null;
                    }

                    scene.EmbeddedTextures[keyName] = new NativeTexturePixels(texture.Width, texture.Height, pixels);
                    registeredTextures[texture] = keyName;
                    return keyName;
                }
                catch
                {
                    return null;
                }
            }

            string RegisterSharedTexture(string textureName, NativeTexturePixels sharedPixels)
            {
                if (sharedPixels == null) return null;
                var norm = ModelTextureMatcher.NormalizeTextureKey(textureName);
                if (string.IsNullOrEmpty(norm)) return null;
                if (registeredSharedTextures.TryGetValue(norm, out var existing)) return existing;
                var memKey = $"__shared_{norm}.png";
                scene.EmbeddedTextures[memKey] = sharedPixels;
                registeredSharedTextures[norm] = memKey;
                return memKey;
            }

            var diffuseFileKey = allowRandomDiffuseFallback ? RegisterEmbeddedTexture(diffuseTexture, "diffuse.png") : null;

            var fragment = session.Yft?.Fragment;
            var primarySkeleton = fragment?.Drawable?.Skeleton;
            primarySkeleton?.ResetBoneTransforms();

            if (primarySkeleton?.Bones?.Items != null)
            {
                foreach (var bone in primarySkeleton.Bones.Items)
                {
                    if (bone == null || string.IsNullOrWhiteSpace(bone.Name)) continue;
                    var pYUp = ConvertGtaVector(bone.AnimTransform.TranslationVector, propCorrection);
                    if (!scene.BonePivotsYUp.ContainsKey(bone.Name)) scene.BonePivotsYUp[bone.Name] = pYUp;
                    if (!scene.BoneMatricesGta.ContainsKey(bone.Name)) scene.BoneMatricesGta[bone.Name] = ToNumericsMatrix(bone.AnimTransform);
                }
            }

            var hasVehicleBone = primarySkeleton?.Bones?.Items?.Any(b => b != null && IsKnownVehicleBoneName(b.Name)) == true;
            var hasVehicleShader = session.Materials.Any(m =>
                ((m?.ShaderFileName ?? m?.ShaderName) ?? string.Empty).IndexOf("vehicle_", StringComparison.OrdinalIgnoreCase) >= 0);
            scene.IsVehicleFragment = isFragmentDocument && (hasVehicleBone || hasVehicleShader);
            if (scene.IsVehicleFragment && vehicleFiles != null)
            {
                foreach (var file in vehicleFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var texture in VehicleTextureLibrary.Read(file, cancellationToken))
                    {
                        var key = ModelTextureMatcher.NormalizeTextureKey(texture.Name);
                        if (!string.IsNullOrEmpty(key)) siblingTexturesByKey.TryAdd(key, (texture, file.LocalName));
                    }
                }
            }

            var fragChildByDrawable = new Dictionary<DrawableBase, FragPhysTypeChild>(ReferenceEqualityComparer.Instance);
            var damagedChildDrawables = new HashSet<DrawableBase>(ReferenceEqualityComparer.Instance);
            var fragChildren = fragment?.PhysicsLODGroup?.PhysicsLOD1?.Children?.data_items;
            if (fragChildren != null)
            {
                foreach (var child in fragChildren)
                {
                    if (child == null) continue;
                    if (child.Drawable1 != null && !fragChildByDrawable.ContainsKey(child.Drawable1))
                    {
                        fragChildByDrawable[child.Drawable1] = child;
                    }
                    if (child.Drawable2 != null)
                    {
                        if (child.Drawable1 != null)
                        {
                            damagedChildDrawables.Add(child.Drawable2);
                        }
                        else if (!fragChildByDrawable.ContainsKey(child.Drawable2))
                        {
                            fragChildByDrawable[child.Drawable2] = child;
                        }
                    }
                }
            }

            var drawableHashes = new Dictionary<DrawableBase, uint>();
            if (session.Ydd?.Dict != null)
                foreach (var (hash, drawable) in session.Ydd.Dict)
                    if (drawable != null) drawableHashes[drawable] = hash;

            var visibleMeshes = session.Meshes
                .Where(m => m?.OwnerDrawable == null || !damagedChildDrawables.Contains(m.OwnerDrawable))
                .Where(m => drawables == null || (m?.OwnerDrawable != null && drawables.Contains(drawableHashes.GetValueOrDefault(m.OwnerDrawable))))
                .ToList();
            scene.Meshes.Capacity = visibleMeshes.Count;

            var emittedWheelBoneTags = new HashSet<ushort>();
            var frontWheelTemplates = new List<(NativeMesh Mesh, Vector3[] RawPositions, Vector3[] RawNormals, bool HasNormals, uint[] Indices, FragPhysTypeChild SourceChild)>();
            var rearWheelTemplates = new List<(NativeMesh Mesh, Vector3[] RawPositions, Vector3[] RawNormals, bool HasNormals, uint[] Indices, FragPhysTypeChild SourceChild)>();

            for (var meshIndex = 0; meshIndex < visibleMeshes.Count; meshIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = visibleMeshes[meshIndex];
                var geometry = item.Geometry;
                var vertices = geometry?.VertexData;
                var indices = geometry?.IndexBuffer?.Indices;
                var vertexCount = vertices?.VertexCount ?? 0;
                var indexCount = indices?.Length ?? 0;

                var material = session.Materials.FirstOrDefault(x => ReferenceEquals(x.Geometry, geometry));
                var nativeMesh = new NativeMesh
                {
                    Name = item.DisplayName ?? "Mesh",
                    DrawableName = (item.OwnerDrawable as Drawable)?.Name,
                    DrawableHash = item.OwnerDrawable == null ? 0 : drawableHashes.GetValueOrDefault(item.OwnerDrawable),
                    Material = item.MaterialName ?? "Material",
                    Shader = material?.ShaderName ?? item.MaterialName ?? "Shader",
                    ShaderFileName = material?.ShaderFileName ?? string.Empty,
                    ShaderFileHash = material?.ShaderFileHash ?? 0,
                    RenderBucket = material?.RenderBucket ?? 0,
                    ShaderBucket = material?.ShaderBucket ?? "Basic",
                    EmissiveStrength = GetEmissiveStrength(material?.Shader),
                    LodName = item.LodName ?? "High"
                };

                var isVehiclePaint = isFragmentDocument &&
                    ((nativeMesh.ShaderFileName?.IndexOf("vehicle_paint", StringComparison.OrdinalIgnoreCase) ?? -1) >= 0 ||
                     (nativeMesh.Shader?.IndexOf("vehicle_paint", StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);
                nativeMesh.IsVehiclePaint = isVehiclePaint;

                var textureReferences = material?.TextureReferences?.Where(x => x != null).ToList() ?? new List<ModelViewerTextureItem>();
                var exportedTextures = new List<(ModelViewerTextureItem Item, string Key)>(textureReferences.Count);

                for (var textureIndex = 0; textureIndex < textureReferences.Count; textureIndex++)
                {
                    var textureItem = textureReferences[textureIndex];
                    var resolvedTex = textureItem.ResolvedTexture;
                    var resolvedSource = textureItem.SourceName ?? string.Empty;
                    var resolvedStatus = textureItem.Status ?? string.Empty;
                    var resolvedFormat = textureItem.FormatName ?? string.Empty;
                    var resolvedDimensions = textureItem.DimensionsText ?? string.Empty;
                    string sharedKey = null;

                    var lookupKey = ModelTextureMatcher.NormalizeTextureKey(textureItem.DisplayName);
                    if (!isFragmentDocument && (!hasPreferredOverride || preferredPrimaryDiffuse == null) && variantDiffuse != null &&
                        IsDiffuseSampler(textureItem.SamplerName) &&
                        ModelTextureMatcher.IsVariantDiffuseReference(textureItem.DisplayName, variantDiffuseSource))
                    {
                        resolvedTex = variantDiffuse;
                        resolvedSource = variantDiffuseSource;
                        resolvedStatus = "Resolved";
                        resolvedFormat = resolvedTex.Format.ToString();
                        resolvedDimensions = $"{resolvedTex.Width}x{resolvedTex.Height}";
                    }
                    if (hasPreferredOverride)
                    {
                        if (preferredIsVariant && IsDiffuseSampler(textureItem.SamplerName) &&
                            ModelTextureMatcher.IsVariantDiffuseReference(textureItem.DisplayName, preferredYtdPath))
                        {
                            if (preferredPrimaryDiffuse != null)
                            {
                                resolvedTex = preferredPrimaryDiffuse;
                                resolvedSource = preferredPrimaryDiffuseSource;
                            }
                        }
                        else if (!string.IsNullOrEmpty(lookupKey) && preferredTexturesByKey.TryGetValue(lookupKey, out var prefExact))
                        {
                            resolvedTex = prefExact.Texture;
                            resolvedSource = prefExact.SourceName;
                        }
                        // Vehicle dictionaries contain unrelated surfaces. Leave missing samplers to shared textures and material fallbacks.
                        else if (!scene.IsVehicleFragment && preferredPrimaryDiffuse != null &&
                            (IsDiffuseSampler(textureItem.SamplerName) ||
                             IsColourTextureName(textureItem.DisplayName) ||
                             string.Equals(textureItem.DisplayName, "Base_color", StringComparison.OrdinalIgnoreCase)))
                        {
                            resolvedTex = preferredPrimaryDiffuse;
                            resolvedSource = preferredPrimaryDiffuseSource;
                        }
                        if (resolvedTex != null)
                        {
                            resolvedStatus = "Resolved";
                            resolvedFormat = resolvedTex.Format.ToString();
                            resolvedDimensions = $"{resolvedTex.Width}x{resolvedTex.Height}";
                        }
                    }

                    if (resolvedTex == null && siblingTexturesByKey.Count > 0)
                    {
                        if (!string.IsNullOrEmpty(lookupKey) && siblingTexturesByKey.TryGetValue(lookupKey, out var exact))
                        {
                            resolvedTex = exact.Texture;
                            resolvedSource = exact.SourceName;
                        }
                        else if (allowRandomDiffuseFallback && (IsDiffuseSampler(textureItem.SamplerName) || IsColourTextureName(textureItem.DisplayName) || string.Equals(textureItem.DisplayName, "Base_color", StringComparison.OrdinalIgnoreCase)))
                        {
                            resolvedTex = diffuseTexture ?? siblingPrimaryDiffuse;
                            if (resolvedTex != null && string.IsNullOrWhiteSpace(resolvedSource))
                            {
                                resolvedSource = ReferenceEquals(resolvedTex, variantDiffuse) ? variantDiffuseSource : siblingPrimaryDiffuseSource;
                            }
                        }

                        if (resolvedTex != null)
                        {
                            resolvedStatus = "Resolved";
                            resolvedFormat = resolvedTex.Format.ToString();
                            resolvedDimensions = $"{resolvedTex.Width}x{resolvedTex.Height}";
                        }
                    }

                    if (worldTextures == null && resolvedTex == null && !string.IsNullOrWhiteSpace(textureItem.DisplayName))
                    {
                        var skipSharedPaintOverlay = isVehiclePaint &&
                            (string.Equals(textureItem.SamplerName, "DiffuseSampler2", StringComparison.OrdinalIgnoreCase) ||
                             textureItem.DisplayName.IndexOf("template", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             textureItem.DisplayName.IndexOf("dirt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             textureItem.DisplayName.IndexOf("smallspecmap", StringComparison.OrdinalIgnoreCase) >= 0);

                        if (!skipSharedPaintOverlay && SharedVehicleTextureStore.TryResolve(textureItem.DisplayName, out var sharedPixels, out var sharedSource))
                        {
                            sharedKey = RegisterSharedTexture(textureItem.DisplayName, sharedPixels);
                            if (!string.IsNullOrEmpty(sharedKey))
                            {
                                resolvedStatus = "Shared";
                                resolvedSource = sharedSource;
                                resolvedFormat = "Portable";
                                resolvedDimensions = $"{sharedPixels.Width}x{sharedPixels.Height}";
                            }
                        }
                    }

                    var safeName = string.Concat((textureItem.DisplayName ?? "texture").Select(ch => invalidChars.Contains(ch) ? '_' : ch));
                    var textureKey = !string.IsNullOrEmpty(sharedKey)
                        ? sharedKey
                        : RegisterEmbeddedTexture(resolvedTex, $"mesh{meshIndex}_tex{textureIndex}_{safeName}.png");
                    exportedTextures.Add((textureItem, textureKey ?? string.Empty));
                    nativeMesh.Textures.Add(new NativeTextureReference
                    {
                        SamplerName = textureItem.SamplerName ?? string.Empty,
                        SamplerHash = textureItem.SamplerHash,
                        Name = textureItem.DisplayName ?? "Texture",
                        Source = resolvedSource,
                        Status = resolvedStatus,
                        Format = resolvedFormat,
                        Dimensions = resolvedDimensions,
                        FileName = textureKey ?? string.Empty,
                        ResolvedTexture = resolvedTex
                    });
                }

                bool IsAllowedVehiclePrimary((ModelViewerTextureItem Item, string Key) candidate)
                {
                    if (string.IsNullOrEmpty(candidate.Key)) return false;
                    var texName = candidate.Item?.DisplayName ?? string.Empty;
                    if (isFragmentDocument && texName.IndexOf("smallspecmap", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return false;
                    }
                    if (!isVehiclePaint) return true;
                    var samp = candidate.Item?.SamplerName ?? string.Empty;
                    if (samp.Equals("DiffuseSampler2", StringComparison.OrdinalIgnoreCase) ||
                        texName.IndexOf("template", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        texName.IndexOf("dirt", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return false;
                    }
                    return true;
                }

                var primary = exportedTextures.FirstOrDefault(x => IsAllowedVehiclePrimary(x) && IsDiffuseSampler(x.Item.SamplerName));
                if (worldTextures != null && string.IsNullOrEmpty(primary.Key))
                {
                    // Terrain and water foam have their own base-colour samplers.
                    primary = exportedTextures.FirstOrDefault(x => !string.IsNullOrEmpty(x.Key) &&
                        (string.Equals(x.Item.SamplerName, "TextureSampler_layer0", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(x.Item.SamplerName, "FoamSampler", StringComparison.OrdinalIgnoreCase)));
                }
                if (string.IsNullOrEmpty(primary.Key))
                {
                    primary = exportedTextures.FirstOrDefault(x => IsAllowedVehiclePrimary(x) && IsColourTextureName(x.Item.DisplayName));
                }
                if (!string.IsNullOrEmpty(primary.Key))
                {
                    nativeMesh.TextureFile = primary.Key;
                    var bound = nativeMesh.Textures.FirstOrDefault(texture => texture.FileName == primary.Key && texture.ResolvedTexture != null);
                    if (bound != null && bound.Source.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase) &&
                        (scene.AppliedYtdName == null || bound.Source.Equals(preferredPrimaryDiffuseSource, StringComparison.OrdinalIgnoreCase) ||
                         bound.Source.Equals(variantDiffuseSource, StringComparison.OrdinalIgnoreCase)))
                    {
                        scene.AppliedYtdName = bound.Source;
                        scene.AppliedYtdTextureName = bound.ResolvedTexture.Name;
                    }
                }
                else if (isFragmentDocument)
                {
                    nativeMesh.TextureFile = GetOrRegisterVehicleFallbackTexture(scene, nativeMesh);
                }
                else
                {
                    nativeMesh.TextureFile = (textureReferences.Count > 0 || distinctShaderCount <= 1)
                        ? (diffuseFileKey ?? string.Empty)
                        : string.Empty;
                    if (nativeMesh.TextureFile.Length > 0 && diffuseTexture != null && scene.AppliedYtdName == null)
                    {
                        scene.AppliedYtdName = ReferenceEquals(diffuseTexture, preferredPrimaryDiffuse) ? preferredPrimaryDiffuseSource :
                            ReferenceEquals(diffuseTexture, variantDiffuse) ? variantDiffuseSource : siblingPrimaryDiffuseSource;
                        scene.AppliedYtdTextureName = diffuseTexture.Name;
                    }
                }

                var flags = vertices?.Info?.Flags ?? 0;
                var normalType = vertices?.Info?.GetComponentType(3) ?? VertexComponentType.Nothing;
                var hasNormals = (flags & (1 << 3)) != 0 && FreemodePedService.IsSupportedNormalType(normalType);
                var uvComponent = FindFirstComponent(flags, 6, 13);
                var uvType = uvComponent >= 0 ? vertices.Info.GetComponentType(uvComponent) : VertexComponentType.Nothing;
                var hasUv = uvComponent >= 0 && (uvType == VertexComponentType.Float2 || uvType == VertexComponentType.Half2);
                FragPhysTypeChild fragChild = null;
                if (item.OwnerDrawable != null) fragChildByDrawable.TryGetValue(item.OwnerDrawable, out fragChild);
                var isWheelChild = fragChild != null && IsWheelBone(fragChild.BoneTag, fragChild.GroupName);
                var skin = CreateSkinContext(item, fragChild, primarySkeleton, out var fragTransformIsRightMirror);
                if (scene.IsVehicleFragment)
                {
                    AssignMeshVehicleBoneAndPartGroup(nativeMesh, item, fragChild, primarySkeleton, vertices, propCorrection);
                }
                else if (item.Model is { HasSkin: 0 } rigid &&
                    item.OwnerDrawable?.Skeleton?.Bones?.Items is { } rigidBones &&
                    rigid.BoneIndex < rigidBones.Length)
                {
                    nativeMesh.BoneName = rigidBones[rigid.BoneIndex]?.Name ?? string.Empty;
                }

                var rawPositions = isWheelChild ? new Vector3[vertexCount] : null;
                var rawNormals = isWheelChild && hasNormals ? new Vector3[vertexCount] : null;
                var positions = new NumericsVector3[vertexCount];
                var gtaPositions = new NumericsVector3[vertexCount];
                for (var i = 0; i < vertexCount; i++)
                {
                    var p = vertices.GetVector3(i, 0);
                    if (rawPositions != null) rawPositions[i] = p;
                    if (skin != null) p = skin.TransformPosition(vertices, i, p);
                    gtaPositions[i] = new NumericsVector3(p.X, p.Y, p.Z);
                    positions[i] = ConvertGtaVector(p, propCorrection);
                }

                var indexArray = new uint[indexCount];
                if (indexCount > 0)
                {
                    for (var i = 0; i < indexCount; i++) indexArray[i] = indices[i];
                    if (fragTransformIsRightMirror) SwapTriangleWinding(indexArray);
                }

                var normals = new NumericsVector3[vertexCount];
                var gtaNormals = new NumericsVector3[vertexCount];
                var validNormalCount = 0;
                if (hasNormals)
                {
                    for (var i = 0; i < vertexCount; i++)
                    {
                        var n = FreemodePedService.DecodeVertexNormal(vertices, normalType, i);
                        if (rawNormals != null) rawNormals[i] = n;
                        if (skin != null) n = skin.TransformNormal(vertices, i, n);
                        if (n.LengthSquared() > 0.000001f)
                        {
                            n.Normalize();
                            validNormalCount++;
                        }
                        else
                        {
                            n = Vector3.UnitZ;
                        }
                        gtaNormals[i] = new NumericsVector3(n.X, n.Y, n.Z);
                        normals[i] = ConvertGtaVector(n, propCorrection);
                    }
                }

                if (!hasNormals || validNormalCount * 2 < vertexCount)
                {
                    gtaNormals = FreemodePedService.ComputeSmoothVertexNormals(gtaPositions, indexArray);
                    normals = FreemodePedService.ComputeSmoothVertexNormals(positions, indexArray);
                }

                var uvs = new NumericsVector2[vertexCount];
                if (hasUv)
                {
                    for (var i = 0; i < vertexCount; i++)
                    {
                        var uv = uvType == VertexComponentType.Half2
                            ? ToVector2(vertices.GetHalf2(i, uvComponent))
                            : vertices.GetVector2(i, uvComponent);
                        // Keep the same WebGL-style -V convention as .rpfscene so PrepareScene flips once.
                        uvs[i] = new NumericsVector2(uv.X, -uv.Y);
                    }
                }

                nativeMesh.Positions = positions;
                nativeMesh.Normals = normals;
                nativeMesh.GtaPositions = gtaPositions;
                nativeMesh.GtaNormals = gtaNormals;
                nativeMesh.Uv = uvs;
                nativeMesh.Indices = indexArray;

                if (!isFragmentDocument && !scene.IsWeapon && (flags & 6u) == 6u && geometry?.BoneIds != null && geometry.BoneIds.Length > 0)
                {
                    if (FreemodePedService.TryExtractVertexSkinning(
                        item.OwnerDrawable,
                        geometry,
                        vertices,
                        vertexCount,
                        out var skinIds,
                        out var skinWeights,
                        out var idsAreTags))
                    {
                        nativeMesh.SkinIndicesAreTags = idsAreTags;
                        nativeMesh.SkinBoneWeights = skinWeights;
                        if (idsAreTags) nativeMesh.SkinBoneTags = skinIds;
                        else nativeMesh.SkinBoneIndices = skinIds;
                    }
                }

                if (scene.IsVehicleFragment &&
                    !isWheelChild &&
                    string.IsNullOrEmpty(nativeMesh.PartGroup) &&
                    TryAppendSplitSkinnedVehicleMeshes(
                        scene,
                        nativeMesh,
                        item,
                        primarySkeleton,
                        vertices,
                        propCorrection))
                {
                    continue;
                }

                scene.Meshes.Add(nativeMesh);
                scene.VertexCount += vertexCount;
                scene.TriangleCount += indexCount / 3;

                if (isWheelChild && vertexCount > 0)
                {
                    emittedWheelBoneTags.Add(ResolveWheelBoneTag(fragChild.BoneTag, fragChild.GroupName));
                    var tpl = (nativeMesh, rawPositions, rawNormals, hasNormals && validNormalCount * 2 >= vertexCount, indexArray, fragChild);
                    if (IsFrontWheelTag(fragChild.BoneTag, fragChild.GroupName)) frontWheelTemplates.Add(tpl);
                    else rearWheelTemplates.Add(tpl);
                }
            }

            if (isFragmentDocument && (frontWheelTemplates.Count > 0 || rearWheelTemplates.Count > 0))
            {
                AppendInstancedVehicleWheels(
                    scene, fragment, primarySkeleton,
                    frontWheelTemplates, rearWheelTemplates,
                    emittedWheelBoneTags, propCorrection);
            }

            if (isFragmentDocument && fragment != null)
            {
                AppendFragmentHitboxMeshes(scene, fragment, propCorrection);
            }

            var skeleton = visibleMeshes.Select(x => x.OwnerDrawable?.Skeleton).FirstOrDefault(x => x?.Bones?.Items != null) ?? primarySkeleton;
            var bones = skeleton?.Bones?.Items;
            if (bones != null)
            {
                scene.Bones.Capacity = bones.Length;
                skeleton.ResetBoneTransforms();
                foreach (var bone in bones)
                {
                    var animM = bone.AnimTransform;
                    animM.Column4 = Vector4.UnitW;
                    var p = animM.TranslationVector;
                    var pYUp = ConvertGtaVector(p, propCorrection);
                    if (!string.IsNullOrWhiteSpace(bone.Name))
                    {
                        if (!scene.BonePivotsYUp.ContainsKey(bone.Name)) scene.BonePivotsYUp[bone.Name] = pYUp;
                        if (!scene.BoneMatricesGta.ContainsKey(bone.Name)) scene.BoneMatricesGta[bone.Name] = ToNumericsMatrix(animM);
                    }
                    scene.Bones.Add(new NativeBone
                    {
                        Name = bone.Name ?? "Bone",
                        ParentIndex = bone.ParentIndex,
                        Tag = bone.Tag,
                        Position = pYUp
                    });
                }
            }

            scene.NativeSkeletonTemplate = skeleton;
            scene.IsWeapon = DetectWeaponModel(fullPath, scene.Bones);

            return scene;
        }

        private static bool DetectWeaponModel(string fullPath, List<NativeBone> bones)
        {
            var stem = Path.GetFileNameWithoutExtension(fullPath ?? string.Empty).ToLowerInvariant();
            if (stem.EndsWith("_hi", StringComparison.Ordinal) || stem.EndsWith("+hi", StringComparison.Ordinal))
                stem = stem[..^3];
            if (!string.IsNullOrEmpty(stem))
            {
                var isAttachment = stem.StartsWith("w_at_", StringComparison.Ordinal) ||
                                   (stem.Length > 5 && stem.IndexOf("_mag", 5, StringComparison.Ordinal) >= 0) ||
                                   stem.Contains("_boxmag", StringComparison.Ordinal) ||
                                   stem.Contains("_clip", StringComparison.Ordinal) ||
                                   stem.Contains("_drum", StringComparison.Ordinal) ||
                                   stem.Contains("_camo", StringComparison.Ordinal) ||
                                   stem.Contains("_barrel", StringComparison.Ordinal) ||
                                   stem.EndsWith("_sight", StringComparison.Ordinal) ||
                                   stem.EndsWith("_supp", StringComparison.Ordinal) ||
                                   stem.EndsWith("_shell", StringComparison.Ordinal) ||
                                   stem.EndsWith("_rocket", StringComparison.Ordinal) ||
                                   stem.EndsWith("_40mm", StringComparison.Ordinal) ||
                                   stem.EndsWith("_fmj", StringComparison.Ordinal) ||
                                   stem.EndsWith("_ap2", StringComparison.Ordinal) ||
                                   stem.StartsWith("w_ex_vehicle", StringComparison.Ordinal) ||
                                   stem is "w_lr_firework_final" or "w_me_bottle_s" or "w_me_flashlight_flash";
                if (isAttachment) return false;
                if (stem.StartsWith("w_ar_", StringComparison.Ordinal) ||
                     stem.StartsWith("w_pi_", StringComparison.Ordinal) ||
                     stem.StartsWith("w_sg_", StringComparison.Ordinal) ||
                     stem.StartsWith("w_sr_", StringComparison.Ordinal) ||
                     stem.StartsWith("w_sb_", StringComparison.Ordinal) ||
                     stem.StartsWith("w_mg_", StringComparison.Ordinal) ||
                     stem.StartsWith("w_me_", StringComparison.Ordinal) ||
                     stem.StartsWith("w_ex_", StringComparison.Ordinal) ||
                     stem.StartsWith("w_lr_", StringComparison.Ordinal) ||
                     stem.StartsWith("w_am_", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            if (bones != null && bones.Count > 0)
            {
                foreach (var b in bones)
                {
                    var bn = b?.Name;
                    if (string.IsNullOrWhiteSpace(bn)) continue;
                    if (bn.Equals("Gun_Root", StringComparison.OrdinalIgnoreCase) ||
                        bn.Equals("WAPClip", StringComparison.OrdinalIgnoreCase) ||
                        bn.Equals("Gun_Muzzle", StringComparison.OrdinalIgnoreCase) ||
                        bn.StartsWith("WAPScop", StringComparison.OrdinalIgnoreCase) ||
                        bn.StartsWith("WAPSupp", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool TryAppendSplitSkinnedVehicleMeshes(
            NativeModelScene scene,
            NativeMesh sourceMesh,
            ModelViewerMeshItem item,
            Skeleton primarySkeleton,
            VertexData vertices,
            bool propCorrection)
        {
            var boneIds = item?.Geometry?.BoneIds;
            var bones = primarySkeleton?.Bones?.Items;
            var indexArray = sourceMesh?.Indices;
            var vertexCount = sourceMesh?.Positions?.Length ?? 0;
            if (item?.Model == null || item.Model.HasSkin == 0 ||
                boneIds == null || boneIds.Length <= 1 ||
                bones == null || vertices == null || (vertices.Info.Flags & 6u) != 6u ||
                vertexCount == 0 || indexArray == null || indexArray.Length < 3)
            {
                return false;
            }

            var vertGroup = new string[vertexCount];
            var vertBoneName = new string[vertexCount];
            var groupPivots = new Dictionary<string, (string BoneName, NumericsVector3 Pivot)>(StringComparer.OrdinalIgnoreCase);

            for (var v = 0; v < vertexCount; v++)
            {
                var w = vertices.GetUByte4(v, 1);
                var idx = vertices.GetUByte4(v, 2);
                var bestPalIdx = w.R >= w.G && w.R >= w.B && w.R >= w.A ? idx.R
                    : (w.G >= w.B && w.G >= w.A ? idx.G : (w.B >= w.A ? idx.B : idx.A));
                var skelIdx = bestPalIdx < boneIds.Length ? boneIds[bestPalIdx] : boneIds[0];
                if (skelIdx >= bones.Length)
                {
                    vertGroup[v] = string.Empty;
                    vertBoneName[v] = string.Empty;
                    continue;
                }

                var bone = bones[skelIdx];
                vertBoneName[v] = bone?.Name ?? string.Empty;
                if (TryResolveMovablePartFromHierarchy(bone, propCorrection, out var group, out var pivot) &&
                    !string.IsNullOrEmpty(group))
                {
                    vertGroup[v] = group;
                    if (!groupPivots.ContainsKey(group))
                    {
                        groupPivots[group] = (bone?.Name ?? group, pivot);
                    }
                }
                else
                {
                    vertGroup[v] = string.Empty;
                }
            }

            if (groupPivots.Count == 0) return false;

            var trianglesByGroup = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            for (var ti = 0; ti + 2 < indexArray.Length; ti += 3)
            {
                var i0 = (int)indexArray[ti];
                var i1 = (int)indexArray[ti + 1];
                var i2 = (int)indexArray[ti + 2];
                var g = string.Empty;
                if ((uint)i0 < (uint)vertexCount && vertGroup[i0].Length > 0) g = vertGroup[i0];
                else if ((uint)i1 < (uint)vertexCount && vertGroup[i1].Length > 0) g = vertGroup[i1];
                else if ((uint)i2 < (uint)vertexCount && vertGroup[i2].Length > 0) g = vertGroup[i2];

                if (!trianglesByGroup.TryGetValue(g, out var triList))
                {
                    triList = new List<int>();
                    trianglesByGroup[g] = triList;
                }
                triList.Add(i0);
                triList.Add(i1);
                triList.Add(i2);
            }

            if (trianglesByGroup.Count <= 1) return false;

            foreach (var kv in trianglesByGroup)
            {
                var grp = kv.Key;
                var srcIndices = kv.Value;
                if (srcIndices.Count < 3) continue;

                var remap = new Dictionary<int, uint>(srcIndices.Count);
                var compactPos = new List<NumericsVector3>();
                var compactNorm = new List<NumericsVector3>();
                var compactGtaPos = new List<NumericsVector3>();
                var compactGtaNorm = new List<NumericsVector3>();
                var compactUv = new List<NumericsVector2>();
                var outIndices = new uint[srcIndices.Count];

                for (var k = 0; k < srcIndices.Count; k++)
                {
                    var oldIdx = srcIndices[k];
                    if (!remap.TryGetValue(oldIdx, out var newIdx))
                    {
                        newIdx = (uint)compactPos.Count;
                        remap[oldIdx] = newIdx;
                        compactPos.Add(sourceMesh.Positions[oldIdx]);
                        compactNorm.Add(sourceMesh.Normals[oldIdx]);
                        compactGtaPos.Add(sourceMesh.GtaPositions[oldIdx]);
                        compactGtaNorm.Add(sourceMesh.GtaNormals[oldIdx]);
                        compactUv.Add(sourceMesh.Uv[oldIdx]);
                    }
                    outIndices[k] = newIdx;
                }

                var hasGroupInfo = groupPivots.TryGetValue(grp, out var info);
                var subMesh = new NativeMesh
                {
                    Name = string.IsNullOrEmpty(grp) ? sourceMesh.Name : $"{sourceMesh.Name} · {grp}",
                    Material = sourceMesh.Material,
                    Shader = sourceMesh.Shader,
                    ShaderFileName = sourceMesh.ShaderFileName,
                    ShaderFileHash = sourceMesh.ShaderFileHash,
                    RenderBucket = sourceMesh.RenderBucket,
                    ShaderBucket = sourceMesh.ShaderBucket,
                    EmissiveStrength = sourceMesh.EmissiveStrength,
                    TextureFile = sourceMesh.TextureFile,
                    LodName = sourceMesh.LodName,
                    ComponentName = sourceMesh.ComponentName,
                    IsPedMesh = sourceMesh.IsPedMesh,
                    BoneName = hasGroupInfo ? info.BoneName : sourceMesh.BoneName,
                    PartGroup = grp,
                    PartPivot = hasGroupInfo ? info.Pivot : sourceMesh.PartPivot,
                    IsVehiclePaint = sourceMesh.IsVehiclePaint,
                    IsHitboxMesh = sourceMesh.IsHitboxMesh,
                    Positions = compactPos.ToArray(),
                    Normals = compactNorm.ToArray(),
                    GtaPositions = compactGtaPos.ToArray(),
                    GtaNormals = compactGtaNorm.ToArray(),
                    Uv = compactUv.ToArray(),
                    Indices = outIndices
                };
                subMesh.Textures.AddRange(sourceMesh.Textures);
                scene.Meshes.Add(subMesh);
                scene.VertexCount += subMesh.Positions.Length;
                scene.TriangleCount += subMesh.Indices.Length / 3;
            }

            return true;
        }

        private static NumericsVector3 ConvertGtaVector(Vector3 value, bool propCorrection)
        {
            return propCorrection
                ? new NumericsVector3(value.Z, value.X, value.Y)
                : new NumericsVector3(value.X, value.Z, -value.Y);
        }

        private static bool IsColourTextureName(string name) =>
            YtdTextureDecoder.GetTextureSortPriority(name) == 0;

        private static bool IsDiffuseSampler(string name) => !string.IsNullOrWhiteSpace(name)
            && (name.StartsWith("DiffuseSampler", StringComparison.OrdinalIgnoreCase)
                || name.Equals("BaseSampler", StringComparison.OrdinalIgnoreCase)
                || name.Equals("ColorSampler", StringComparison.OrdinalIgnoreCase));

        private static float GetEmissiveStrength(ShaderFX shader)
        {
            var parameters = shader?.ParametersList?.Parameters;
            var hashes = shader?.ParametersList?.Hashes;
            if (parameters != null && hashes != null)
            {
                for (var index = 0; index < parameters.Length && index < hashes.Length; index++)
                {
                    if ((uint)hashes[index] != (uint)ShaderParamNames.emissiveMultiplier) continue;
                    if (parameters[index].Data is Vector4 vector) return Math.Max(0, Math.Max(vector.X, Math.Max(vector.Y, vector.Z)));
                }
            }

            switch (shader?.FileName.Hash ?? 0)
            {
                case 179247185:
                case 1314864030:
                case 1478174766:
                case 3733846327:
                case 3174327089:
                case 1436689415:
                case 3924045432:
                case 837003310:
                case 485710087:
                case 2055615352:
                case 15603050:
                    return 1;
                default:
                    return 0;
            }
        }

        private static int FindFirstComponent(uint flags, int first, int last)
        {
            for (var component = first; component <= last; component++)
            {
                if ((flags & (1u << component)) != 0) return component;
            }
            return -1;
        }

        private static Vector3 ToVector3(Vector4 value) => new Vector3(value.X, value.Y, value.Z);
        private static Vector2 ToVector2(Half2 value) => new Vector2((float)value.X, (float)value.Y);

        private static SkinContext CreateSkinContext(
            ModelViewerMeshItem item,
            FragPhysTypeChild fragChild,
            Skeleton primarySkeleton,
            out bool mirroredWinding)
        {
            mirroredWinding = false;
            var model = item.Model;
            if (model == null) return null;

            if (model.HasSkin > 0)
            {
                var skeleton = item.OwnerDrawable?.Skeleton;
                if (skeleton?.Bones?.Items == null) return null;
                skeleton.ResetBoneTransforms();
                var palette = skeleton.BoneTransforms;
                if (palette == null || palette.Length == 0) return null;

                var boneIds = item.Geometry?.BoneIds;
                if (boneIds != null && boneIds.Length > 0)
                {
                    var remapped = new Matrix3_s[boneIds.Length];
                    for (var i = 0; i < boneIds.Length; i++)
                    {
                        remapped[i] = boneIds[i] < palette.Length ? palette[boneIds[i]] : IdentityMatrix();
                    }
                    palette = remapped;
                }
                return new SkinContext(palette, true, Matrix.Identity);
            }

            if (fragChild != null)
            {
                var childTransform = ResolveFragmentChildTransform(fragChild, primarySkeleton);
                return new SkinContext(null, false, childTransform);
            }

            var ownSkeleton = item.OwnerDrawable?.Skeleton;
            if (ownSkeleton?.Bones?.Items == null) return null;
            ownSkeleton.ResetBoneTransforms();
            var boneIndex = model.BoneIndex;
            var modelTransform = boneIndex < ownSkeleton.Bones.Items.Length
                ? ownSkeleton.Bones.Items[boneIndex].AnimTransform
                : Matrix.Identity;
            return new SkinContext(null, false, modelTransform);
        }

        private static Matrix ResolveFragmentChildTransform(FragPhysTypeChild child, Skeleton primarySkeleton)
        {
            if (child == null) return Matrix.Identity;

            var lod = child.OwnerFragPhysLod;
            var matrices = lod?.FragTransforms?.Matrices;
            var idx = child.OwnerFragPhysIndex;
            if (matrices != null && idx < matrices.Length)
            {
                var m = matrices[idx];
                m.Column4 = Vector4.UnitW;
                if (lod != null)
                {
                    m.Row4 += new Vector4(lod.PositionOffset, 0f);
                }
                if (m.TranslationVector.LengthSquared() > 0.0001f || !IsWheelBone(child.BoneTag, child.GroupName))
                {
                    return m;
                }
            }

            var bone = FindBoneInSkeleton(primarySkeleton, child.BoneTag, child.GroupName);
            if (bone == null) return Matrix.Identity;
            var bm = bone.AnimTransform;
            bm.Column4 = Vector4.UnitW;
            return bm;
        }

        private static Bone FindBoneInSkeleton(Skeleton skeleton, ushort boneTag, string groupName)
        {
            if (skeleton == null) return null;
            if (boneTag != 0 && skeleton.BonesMap != null && skeleton.BonesMap.TryGetValue(boneTag, out var byTag))
            {
                return byTag;
            }
            if (!string.IsNullOrWhiteSpace(groupName) && skeleton.Bones?.Items != null)
            {
                foreach (var b in skeleton.Bones.Items)
                {
                    if (b != null && string.Equals(b.Name, groupName, StringComparison.OrdinalIgnoreCase))
                    {
                        return b;
                    }
                }
            }
            return null;
        }

        private static ushort ResolveWheelBoneTag(ushort boneTag, string groupName)
        {
            if (boneTag != 0) return boneTag;
            if (string.IsNullOrWhiteSpace(groupName)) return 0;
            switch (groupName.ToLowerInvariant())
            {
                case "wheel_lf": return 27922;
                case "wheel_rf": return 26418;
                case "wheel_lr": return 27902;
                case "wheel_rr": return 26398;
                case "wheel_lm1": return 29921;
                case "wheel_lm2": return 29922;
                case "wheel_lm3": return 29923;
                case "wheel_rm1": return 5857;
                case "wheel_rm2": return 5858;
                case "wheel_rm3": return 5859;
                default: return 0;
            }
        }

        private static bool IsWheelBone(ushort boneTag, string groupName) =>
            ResolveWheelBoneTag(boneTag, groupName) != 0;

        private static bool IsFrontWheelTag(ushort boneTag, string groupName)
        {
            var tag = ResolveWheelBoneTag(boneTag, groupName);
            return tag == 27922 || tag == 26418;
        }

        private static bool IsRightWheelTag(ushort boneTag, string groupName)
        {
            var tag = ResolveWheelBoneTag(boneTag, groupName);
            return tag == 26418 || tag == 26398 || tag == 5857 || tag == 5858 || tag == 5859;
        }

        private static void SwapTriangleWinding(uint[] indices)
        {
            if (indices == null) return;
            for (var i = 0; i + 2 < indices.Length; i += 3)
            {
                var tmp = indices[i + 1];
                indices[i + 1] = indices[i + 2];
                indices[i + 2] = tmp;
            }
        }

        private static readonly (ushort Tag, string Name, bool IsFront, bool IsRight)[] VehicleWheelSlots =
        {
            (27922, "wheel_lf", true, false),
            (26418, "wheel_rf", true, true),
            (27902, "wheel_lr", false, false),
            (26398, "wheel_rr", false, true),
            (29921, "wheel_lm1", false, false),
            (5857,  "wheel_rm1", false, true),
            (29922, "wheel_lm2", false, false),
            (5858,  "wheel_rm2", false, true),
            (29923, "wheel_lm3", false, false),
            (5859,  "wheel_rm3", false, true)
        };

        private static void AppendInstancedVehicleWheels(
            NativeModelScene scene,
            FragType fragment,
            Skeleton primarySkeleton,
            List<(NativeMesh Mesh, Vector3[] RawPositions, Vector3[] RawNormals, bool HasNormals, uint[] Indices, FragPhysTypeChild SourceChild)> frontTemplates,
            List<(NativeMesh Mesh, Vector3[] RawPositions, Vector3[] RawNormals, bool HasNormals, uint[] Indices, FragPhysTypeChild SourceChild)> rearTemplates,
            HashSet<ushort> emittedWheelBoneTags,
            bool propCorrection)
        {
            var fragChildren = fragment?.PhysicsLODGroup?.PhysicsLOD1?.Children?.data_items;

            foreach (var slot in VehicleWheelSlots)
            {
                if (emittedWheelBoneTags.Contains(slot.Tag)) continue;

                FragPhysTypeChild targetChild = null;
                if (fragChildren != null)
                {
                    targetChild = fragChildren.FirstOrDefault(c => c != null &&
                        (c.BoneTag == slot.Tag || string.Equals(c.GroupName, slot.Name, StringComparison.OrdinalIgnoreCase)));
                }
                var targetBone = FindBoneInSkeleton(primarySkeleton, slot.Tag, slot.Name);
                if (targetChild == null && targetBone == null) continue;

                var targetMatrix = targetChild != null
                    ? ResolveFragmentChildTransform(targetChild, primarySkeleton)
                    : targetBone.AnimTransform;
                targetMatrix.Column4 = Vector4.UnitW;
                if (targetMatrix.TranslationVector.LengthSquared() < 0.0001f)
                {
                    if (targetBone != null && targetBone.AnimTransform.TranslationVector.LengthSquared() >= 0.0001f)
                    {
                        targetMatrix = targetBone.AnimTransform;
                        targetMatrix.Column4 = Vector4.UnitW;
                    }
                    else
                    {
                        continue;
                    }
                }

                var templates = slot.IsFront
                    ? (frontTemplates.Count > 0 ? frontTemplates : rearTemplates)
                    : (rearTemplates.Count > 0 ? rearTemplates : frontTemplates);

                foreach (var tpl in templates)
                {
                    var sourceIsRight = IsRightWheelTag(tpl.SourceChild.BoneTag, tpl.SourceChild.GroupName);
                    var mirrorX = slot.IsRight != sourceIsRight;
                    var worldMatrix = mirrorX ? Matrix.Scaling(-1f, 1f, 1f) * targetMatrix : targetMatrix;

                    var vCount = tpl.RawPositions.Length;
                    var positions = new NumericsVector3[vCount];
                    var gtaPositions = new NumericsVector3[vCount];
                    for (var i = 0; i < vCount; i++)
                    {
                        var tp = Vector3.TransformCoordinate(tpl.RawPositions[i], worldMatrix);
                        gtaPositions[i] = new NumericsVector3(tp.X, tp.Y, tp.Z);
                        positions[i] = ConvertGtaVector(tp, propCorrection);
                    }

                    var indexArray = (uint[])tpl.Indices.Clone();
                    if (mirrorX) SwapTriangleWinding(indexArray);

                    NumericsVector3[] normals;
                    NumericsVector3[] gtaNormals;
                    if (tpl.HasNormals && tpl.RawNormals != null)
                    {
                        normals = new NumericsVector3[vCount];
                        gtaNormals = new NumericsVector3[vCount];
                        for (var i = 0; i < vCount; i++)
                        {
                            var tn = Vector3.TransformNormal(tpl.RawNormals[i], worldMatrix);
                            if (tn.LengthSquared() > 0.000001f) tn.Normalize();
                            else tn = Vector3.UnitZ;
                            gtaNormals[i] = new NumericsVector3(tn.X, tn.Y, tn.Z);
                            normals[i] = ConvertGtaVector(tn, propCorrection);
                        }
                    }
                    else
                    {
                        gtaNormals = FreemodePedService.ComputeSmoothVertexNormals(gtaPositions, indexArray);
                        normals = FreemodePedService.ComputeSmoothVertexNormals(positions, indexArray);
                    }

                    var clone = new NativeMesh
                    {
                        Name = slot.Name + " · " + tpl.Mesh.Name,
                        Material = tpl.Mesh.Material,
                        Shader = tpl.Mesh.Shader,
                        ShaderFileName = tpl.Mesh.ShaderFileName,
                        ShaderFileHash = tpl.Mesh.ShaderFileHash,
                        RenderBucket = tpl.Mesh.RenderBucket,
                        ShaderBucket = tpl.Mesh.ShaderBucket,
                        EmissiveStrength = tpl.Mesh.EmissiveStrength,
                        LodName = tpl.Mesh.LodName,
                        TextureFile = tpl.Mesh.TextureFile,
                        BoneName = slot.Name,
                        PartGroup = slot.Name,
                        PartPivot = ConvertGtaVector(targetMatrix.TranslationVector, propCorrection),
                        Positions = positions,
                        Normals = normals,
                        GtaPositions = gtaPositions,
                        GtaNormals = gtaNormals,
                        Uv = tpl.Mesh.Uv,
                        Indices = indexArray
                    };
                    clone.Textures.AddRange(tpl.Mesh.Textures);
                    scene.Meshes.Add(clone);
                    scene.VertexCount += vCount;
                    scene.TriangleCount += indexArray.Length / 3;
                }
            }
        }

        private static string GetOrRegisterVehicleFallbackTexture(NativeModelScene scene, NativeMesh mesh)
        {
            var s = ((mesh.ShaderFileName ?? string.Empty) + " " + (mesh.Shader ?? string.Empty)).ToLowerInvariant();
            string key;
            byte b, g, r, a;

            if (s.Contains("glass"))
            {
                key = "__veh_fallback_glass.png";
                b = 34; g = 25; r = 20; a = 115;
                mesh.ShaderBucket = "Alpha";
                mesh.RenderBucket = 1;
            }
            else if (s.Contains("paint"))
            {
                key = "__veh_fallback_paint.png";
                b = 152; g = 138; r = 124; a = 255;
            }
            else if (s.Contains("chrome") || s.Contains("metallic"))
            {
                key = "__veh_fallback_chrome.png";
                b = 210; g = 205; r = 198; a = 255;
            }
            else if (s.Contains("tire"))
            {
                key = "__veh_fallback_tire.png";
                b = 44; g = 40; r = 38; a = 255;
            }
            else if (s.Contains("light") || s.Contains("emissive") && !s.Contains("dash"))
            {
                key = "__veh_fallback_light.png";
                b = 220; g = 214; r = 208; a = 255;
            }
            else if (s.Contains("dash"))
            {
                key = "__veh_fallback_dash.png";
                b = 40; g = 36; r = 34; a = 255;
            }
            else if (s.Contains("badge") || s.Contains("decal"))
            {
                key = "__veh_fallback_badge.png";
                b = 104; g = 98; r = 92; a = 255;
            }
            else
            {
                key = "__veh_fallback_trim.png";
                b = 64; g = 58; r = 54; a = 255;
            }

            if (!scene.EmbeddedTextures.ContainsKey(key))
            {
                scene.EmbeddedTextures[key] = new NativeTexturePixels(1, 1, new[] { b, g, r, a });
            }
            return key;
        }

        private static NumericsMatrix4x4 ToNumericsMatrix(Matrix m) => new NumericsMatrix4x4(
            m.M11, m.M12, m.M13, m.M14,
            m.M21, m.M22, m.M23, m.M24,
            m.M31, m.M32, m.M33, m.M34,
            m.M41, m.M42, m.M43, m.M44);

        private static Matrix ToSharpDxMatrix(NumericsMatrix4x4 m) => new Matrix(
            m.M11, m.M12, m.M13, m.M14,
            m.M21, m.M22, m.M23, m.M24,
            m.M31, m.M32, m.M33, m.M34,
            m.M41, m.M42, m.M43, m.M44);

        private static bool IsKnownVehicleBoneName(string boneName)
        {
            if (string.IsNullOrWhiteSpace(boneName)) return false;
            switch (boneName.ToLowerInvariant())
            {
                case "wheel_lf":
                case "wheel_rf":
                case "wheel_lr":
                case "wheel_rr":
                case "bonnet":
                case "boot":
                case "door_dside_f":
                case "door_pside_f":
                case "door_dside_r":
                case "door_pside_r":
                case "headlight_l":
                case "taillight_l":
                case "windscreen":
                    return true;
                default:
                    return false;
            }
        }

        private static string MatchMovableVehiclePartGroup(string boneName)
        {
            if (string.IsNullOrWhiteSpace(boneName)) return null;
            switch (boneName.ToLowerInvariant())
            {
                case "door_dside_f": return "door_dside_f";
                case "door_pside_f": return "door_pside_f";
                case "door_dside_r": return "door_dside_r";
                case "door_pside_r": return "door_pside_r";
                case "bonnet": return "bonnet";
                case "boot": return "boot";
                case "wheel_lf": return "wheel_lf";
                case "wheel_rf": return "wheel_rf";
                case "wheel_lr": return "wheel_lr";
                case "wheel_rr": return "wheel_rr";
                default: return null;
            }
        }

        private static bool TryResolveMovablePartFromHierarchy(Bone bone, bool propCorrection, out string partGroup, out NumericsVector3 pivot)
        {
            partGroup = null;
            pivot = NumericsVector3.Zero;
            var cur = bone;
            var guard = 0;
            while (cur != null && guard++ < 16)
            {
                var matched = MatchMovableVehiclePartGroup(cur.Name);
                if (!string.IsNullOrEmpty(matched))
                {
                    partGroup = matched;
                    pivot = ConvertGtaVector(cur.AnimTransform.TranslationVector, propCorrection);
                    return true;
                }
                cur = cur.Parent;
            }
            return false;
        }

        private static void AssignMeshVehicleBoneAndPartGroup(
            NativeMesh nativeMesh,
            ModelViewerMeshItem item,
            FragPhysTypeChild fragChild,
            Skeleton primarySkeleton,
            VertexData vertices,
            bool propCorrection)
        {
            Bone resolvedBone = null;
            if (fragChild != null)
            {
                resolvedBone = FindBoneInSkeleton(primarySkeleton, fragChild.BoneTag, fragChild.GroupName);
            }
            else if (item.Model != null && primarySkeleton?.Bones?.Items != null)
            {
                var bones = primarySkeleton.Bones.Items;
                if (item.Model.HasSkin == 0)
                {
                    if (item.Model.BoneIndex < bones.Length) resolvedBone = bones[item.Model.BoneIndex];
                }
                else if (item.Geometry?.BoneIds != null && item.Geometry.BoneIds.Length > 0)
                {
                    var boneIds = item.Geometry.BoneIds;
                    if (boneIds.Length == 1 && boneIds[0] < bones.Length)
                    {
                        resolvedBone = bones[boneIds[0]];
                    }
                    else if (vertices != null && (vertices.Info.Flags & 6u) == 6u && vertices.VertexCount > 0)
                    {
                        string uniformGroup = null;
                        NumericsVector3 uniformPivot = NumericsVector3.Zero;
                        Bone firstDominantBone = null;
                        var mixed = false;
                        var sampleStep = Math.Max(1, vertices.VertexCount / 16);
                        for (var v = 0; v < vertices.VertexCount; v += sampleStep)
                        {
                            var w = vertices.GetUByte4(v, 1);
                            var idx = vertices.GetUByte4(v, 2);
                            var bestPalIdx = w.R >= w.G && w.R >= w.B && w.R >= w.A ? idx.R
                                : (w.G >= w.B && w.G >= w.A ? idx.G : (w.B >= w.A ? idx.B : idx.A));
                            var skelIdx = bestPalIdx < boneIds.Length ? boneIds[bestPalIdx] : boneIds[0];
                            if (skelIdx >= bones.Length) continue;
                            var b = bones[skelIdx];
                            firstDominantBone ??= b;
                            TryResolveMovablePartFromHierarchy(b, propCorrection, out var g, out var pv);
                            g ??= string.Empty;
                            if (uniformGroup == null)
                            {
                                uniformGroup = g;
                                uniformPivot = pv;
                            }
                            else if (!string.Equals(uniformGroup, g, StringComparison.OrdinalIgnoreCase))
                            {
                                mixed = true;
                                break;
                            }
                        }

                        if (!mixed && firstDominantBone != null)
                        {
                            resolvedBone = firstDominantBone;
                            if (!string.IsNullOrEmpty(uniformGroup))
                            {
                                nativeMesh.PartGroup = uniformGroup;
                                nativeMesh.PartPivot = uniformPivot;
                            }
                        }
                    }
                }
            }

            if (resolvedBone == null && fragChild != null && !string.IsNullOrWhiteSpace(fragChild.GroupName))
            {
                nativeMesh.BoneName = fragChild.GroupName;
                var mg = MatchMovableVehiclePartGroup(fragChild.GroupName);
                if (!string.IsNullOrEmpty(mg)) nativeMesh.PartGroup = mg;
                return;
            }

            if (resolvedBone != null)
            {
                nativeMesh.BoneName = resolvedBone.Name ?? string.Empty;
                if (string.IsNullOrEmpty(nativeMesh.PartGroup) &&
                    TryResolveMovablePartFromHierarchy(resolvedBone, propCorrection, out var group, out var pivot))
                {
                    nativeMesh.PartGroup = group;
                    nativeMesh.PartPivot = pivot;
                }
            }
        }

        private static void AppendFragmentHitboxMeshes(NativeModelScene scene, FragType fragment, bool propCorrection)
        {
            var rootBound = fragment?.PhysicsLODGroup?.PhysicsLOD1?.Bound
                ?? fragment?.PhysicsLODGroup?.PhysicsLOD2?.Bound
                ?? fragment?.PhysicsLODGroup?.PhysicsLOD3?.Bound
                ?? fragment?.Drawable?.Bound;
            if (rootBound == null) return;

            const string HitboxTexKey = "__veh_hitbox_overlay.png";
            if (!scene.EmbeddedTextures.ContainsKey(HitboxTexKey))
            {
                scene.EmbeddedTextures[HitboxTexKey] = new NativeTexturePixels(1, 1, new byte[] { 240, 178, 56, 84 });
            }

            var gtaPos = new List<NumericsVector3>();
            var pos = new List<NumericsVector3>();
            var indices = new List<uint>();

            void AddTri(Vector3 a, Vector3 b, Vector3 c, Matrix xf)
            {
                var ta = Vector3.TransformCoordinate(a, xf);
                var tb = Vector3.TransformCoordinate(b, xf);
                var tc = Vector3.TransformCoordinate(c, xf);
                var baseIdx = (uint)pos.Count;
                gtaPos.Add(new NumericsVector3(ta.X, ta.Y, ta.Z));
                gtaPos.Add(new NumericsVector3(tb.X, tb.Y, tb.Z));
                gtaPos.Add(new NumericsVector3(tc.X, tc.Y, tc.Z));
                pos.Add(ConvertGtaVector(ta, propCorrection));
                pos.Add(ConvertGtaVector(tb, propCorrection));
                pos.Add(ConvertGtaVector(tc, propCorrection));
                indices.Add(baseIdx);
                indices.Add(baseIdx + 1);
                indices.Add(baseIdx + 2);
            }

            void AddBox(Vector3 bmin, Vector3 bmax, Matrix xf)
            {
                var c = new[]
                {
                    new Vector3(bmin.X, bmin.Y, bmin.Z),
                    new Vector3(bmax.X, bmin.Y, bmin.Z),
                    new Vector3(bmax.X, bmax.Y, bmin.Z),
                    new Vector3(bmin.X, bmax.Y, bmin.Z),
                    new Vector3(bmin.X, bmin.Y, bmax.Z),
                    new Vector3(bmax.X, bmin.Y, bmax.Z),
                    new Vector3(bmax.X, bmax.Y, bmax.Z),
                    new Vector3(bmin.X, bmax.Y, bmax.Z)
                };
                int[] boxTris = { 0,2,1, 0,3,2, 4,5,6, 4,6,7, 0,1,5, 0,5,4, 2,3,7, 2,7,6, 1,2,6, 1,6,5, 3,0,4, 3,4,7 };
                for (var i = 0; i < boxTris.Length; i += 3)
                {
                    AddTri(c[boxTris[i]], c[boxTris[i + 1]], c[boxTris[i + 2]], xf);
                }
            }

            void VisitBound(Bounds b, Matrix parentXf, int depth)
            {
                if (b == null || depth > 4) return;
                if (b is BoundComposite comp && comp.Children?.data_items != null)
                {
                    var items = comp.Children.data_items;
                    var xfs = comp.ChildrenTransformation1;
                    for (var i = 0; i < items.Length; i++)
                    {
                        var child = items[i];
                        if (child == null) continue;
                        var m = Matrix.Identity;
                        if (xfs != null && i < xfs.Length)
                        {
                            var s = xfs[i];
                            m = new Matrix(
                                s.Column1.X, s.Column1.Y, s.Column1.Z, 0f,
                                s.Column2.X, s.Column2.Y, s.Column2.Z, 0f,
                                s.Column3.X, s.Column3.Y, s.Column3.Z, 0f,
                                s.Column4.X, s.Column4.Y, s.Column4.Z, 1f);
                        }
                        VisitBound(child, m * parentXf, depth + 1);
                    }
                    return;
                }

                if (b is BoundGeometry geom && geom.Polygons != null && geom.Polygons.Length > 0 && geom.Polygons.Length <= 2400)
                {
                    var added = 0;
                    foreach (var poly in geom.Polygons)
                    {
                        if (poly is BoundPolygonTriangle tri)
                        {
                            AddTri(tri.Vertex1, tri.Vertex2, tri.Vertex3, parentXf);
                            added++;
                        }
                    }
                    if (added > 0) return;
                }

                if ((b.BoxMax - b.BoxMin).LengthSquared() > 1e-6f)
                {
                    AddBox(b.BoxMin, b.BoxMax, parentXf);
                }
                else if (b.SphereRadius > 0.005f)
                {
                    var r = new Vector3(b.SphereRadius);
                    AddBox(b.SphereCenter - r, b.SphereCenter + r, parentXf);
                }
            }

            VisitBound(rootBound, Matrix.Identity, 0);
            if (pos.Count < 3 || indices.Count < 3) return;

            var posArr = pos.ToArray();
            var gtaPosArr = gtaPos.ToArray();
            var idxArr = indices.ToArray();
            var norms = FreemodePedService.ComputeSmoothVertexNormals(posArr, idxArr);
            var gtaNorms = FreemodePedService.ComputeSmoothVertexNormals(gtaPosArr, idxArr);
            var uvs = new NumericsVector2[posArr.Length];

            scene.Meshes.Add(new NativeMesh
            {
                Name = "Hitbox / Collision",
                Material = "Hitbox",
                Shader = "hitbox_bounds",
                ShaderBucket = "Alpha",
                RenderBucket = 2,
                LodName = "High",
                TextureFile = HitboxTexKey,
                PartGroup = "hitbox",
                IsHitboxMesh = true,
                Positions = posArr,
                Normals = norms,
                GtaPositions = gtaPosArr,
                GtaNormals = gtaNorms,
                Uv = uvs,
                Indices = idxArr
            });
        }

        public static List<NativeMesh> LoadTuningModMeshes(
            string modPath,
            NativeModelScene baseVehicleScene,
            string attachBoneName,
            string category,
            CancellationToken cancellationToken = default)
        {
            return LoadMountedAssetMeshes(
                modPath,
                baseVehicleScene,
                attachBoneName,
                componentAnchorBone: null,
                category: category,
                extraSearchDirs: null,
                isWeaponAttachment: false,
                cancellationToken: cancellationToken);
        }

        public static List<NativeMesh> LoadWeaponAttachmentMeshes(
            string attachmentPath,
            NativeModelScene baseWeaponScene,
            string weaponAttachBone,
            string componentAnchorBone,
            string category,
            IEnumerable<string> extraSearchDirs,
            CancellationToken cancellationToken = default)
        {
            return LoadMountedAssetMeshes(
                attachmentPath,
                baseWeaponScene,
                weaponAttachBone,
                componentAnchorBone,
                category,
                extraSearchDirs,
                isWeaponAttachment: true,
                cancellationToken: cancellationToken);
        }

        private static List<NativeMesh> LoadMountedAssetMeshes(
            string assetPath,
            NativeModelScene baseScene,
            string attachBoneName,
            string componentAnchorBone,
            string category,
            IEnumerable<string> extraSearchDirs,
            bool isWeaponAttachment,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(assetPath) || !File.Exists(assetPath) || baseScene == null)
            {
                return new List<NativeMesh>();
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!isWeaponAttachment) EnsureKnownVehicleShadersInJenkIndex();

            var data = File.ReadAllBytes(assetPath);
            var name = Path.GetFileName(assetPath);
            var lower = name.ToLowerInvariant();
            RpfResourceFileEntry entry;
            if (data.Length >= 16 && BitConverter.ToUInt32(data, 0) == 0x37435352)
            {
                entry = RpfFile.CreateResourceFileEntry(ref data, 0);
                data = ResourceBuilder.Decompress(data);
            }
            else
            {
                entry = new RpfResourceFileEntry();
            }
            entry.Name = name;
            entry.NameLower = lower;
            entry.Path = assetPath;
            entry.NameHash = JenkHash.GenHash(lower);
            entry.ShortNameHash = JenkHash.GenHash(Path.GetFileNameWithoutExtension(lower) ?? lower);

            var adapter = new ModelViewerSceneAdapter(null, null, null);
            var session = adapter.Open(entry, data);

            var siblingTexturesByKey = new Dictionary<string, (Texture Texture, string SourceName)>(StringComparer.OrdinalIgnoreCase);
            var searchDirs = new List<string>();
            if (!string.IsNullOrWhiteSpace(Path.GetDirectoryName(assetPath))) searchDirs.Add(Path.GetDirectoryName(assetPath));
            if (!string.IsNullOrWhiteSpace(baseScene.DirectoryPath)) searchDirs.Add(baseScene.DirectoryPath);
            if (extraSearchDirs != null) searchDirs.AddRange(extraSearchDirs.Where(d => !string.IsNullOrWhiteSpace(d)));

            var stemNoExt = Path.GetFileNameWithoutExtension(name) ?? string.Empty;
            var neededKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var mat in session.Materials)
            {
                foreach (var tr in mat.TextureReferences)
                {
                    if (tr?.ResolvedTexture != null) continue;
                    var norm = ModelTextureMatcher.NormalizeTextureKey(tr?.DisplayName);
                    if (!string.IsNullOrEmpty(norm) && !baseScene.EmbeddedTextures.ContainsKey(norm))
                    {
                        neededKeys.Add(norm);
                    }
                }
            }

            var hasStemMatchYtd = false;
            var orderedYtds = searchDirs
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .SelectMany(dir => Directory.EnumerateFiles(dir, "*.ytd"))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(p => Path.GetFileNameWithoutExtension(p).Equals(stemNoExt, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(p =>
                {
                    var ytdStem = Path.GetFileNameWithoutExtension(p) ?? string.Empty;
                    return !string.IsNullOrEmpty(ytdStem) &&
                           (stemNoExt.StartsWith(ytdStem, StringComparison.OrdinalIgnoreCase) ||
                            ytdStem.StartsWith(stemNoExt, StringComparison.OrdinalIgnoreCase));
                })
                .ThenByDescending(p => p.Contains("+hi", StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var ytdPath in orderedYtds)
            {
                if (neededKeys.Count == 0 && hasStemMatchYtd)
                {
                    break;
                }

                var ytdStem = Path.GetFileNameWithoutExtension(ytdPath) ?? string.Empty;
                var isRelatedStem = string.Equals(ytdStem, stemNoExt, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ytdStem, stemNoExt + "+hi", StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(ytdStem) && (stemNoExt.StartsWith(ytdStem + "_", StringComparison.OrdinalIgnoreCase) || ytdStem.StartsWith(stemNoExt, StringComparison.OrdinalIgnoreCase)));
                if (hasStemMatchYtd && !isRelatedStem && neededKeys.All(k => siblingTexturesByKey.ContainsKey(k)))
                {
                    break;
                }
                // After checking matching/prefix YTDs, do not brute-force decode 20+ unrelated attachment YTDs when texture refs belong elsewhere or are already covered
                if (hasStemMatchYtd && !isRelatedStem)
                {
                    continue;
                }

                try
                {
                    var ytd = YtdTextureDecoder.LoadYtd(ytdPath);
                    var sourceFileName = Path.GetFileName(ytdPath);
                    if (isRelatedStem)
                    {
                        hasStemMatchYtd = true;
                    }

                    foreach (var tex in YtdTextureDecoder.GetTextures(ytd))
                    {
                        var key = ModelTextureMatcher.NormalizeTextureKey(tex.Name);
                        if (!string.IsNullOrEmpty(key) && !siblingTexturesByKey.ContainsKey(key))
                        {
                            siblingTexturesByKey[key] = (tex, sourceFileName);
                            neededKeys.Remove(key);
                        }
                    }

                    if (neededKeys.Count == 0 && (isRelatedStem || hasStemMatchYtd))
                    {
                        break;
                    }
                }
                catch { }
            }

            var targetBoneMatrix = Matrix.Identity;
            if (!string.IsNullOrWhiteSpace(attachBoneName) &&
                TryFindBoneMatrix(baseScene.BoneMatricesGta, attachBoneName, out var bm))
            {
                targetBoneMatrix = ToSharpDxMatrix(bm);
                targetBoneMatrix.Column4 = Vector4.UnitW;
            }

            var anchorInverse = Matrix.Identity;
            if (isWeaponAttachment)
            {
                var attSkeleton = session.Meshes.Select(m => m?.OwnerDrawable?.Skeleton).FirstOrDefault(s => s?.Bones?.Items != null);
                attSkeleton?.ResetBoneTransforms();
                if (attSkeleton?.Bones?.Items != null)
                {
                    Bone anchorBone = null;
                    if (!string.IsNullOrWhiteSpace(componentAnchorBone))
                    {
                        anchorBone = attSkeleton.Bones.Items.FirstOrDefault(b =>
                            b != null && string.Equals(b.Name, componentAnchorBone, StringComparison.OrdinalIgnoreCase));
                    }
                    anchorBone ??= attSkeleton.Bones.Items.FirstOrDefault(b =>
                        b != null && !string.IsNullOrWhiteSpace(b.Name) &&
                        b.Name.StartsWith("AAP", StringComparison.OrdinalIgnoreCase));

                    if (anchorBone != null)
                    {
                        var am = anchorBone.AnimTransform;
                        am.Column4 = Vector4.UnitW;
                        Matrix.Invert(ref am, out anchorInverse);
                        anchorInverse.Column4 = Vector4.UnitW;
                    }
                }
            }

            var attachGta = anchorInverse * targetBoneMatrix;

            string partGroup = string.Empty;
            var partPivot = NumericsVector3.Zero;
            if (!isWeaponAttachment)
            {
                var matchedGroup = MatchMovableVehiclePartGroup(attachBoneName);
                if (!string.IsNullOrEmpty(matchedGroup))
                {
                    partGroup = matchedGroup;
                    baseScene.BonePivotsYUp.TryGetValue(matchedGroup, out partPivot);
                }
            }

            var modRegistered = new Dictionary<Texture, string>(ReferenceEqualityComparer.Instance);
            var result = new List<NativeMesh>();
            var invalidChars = Path.GetInvalidFileNameChars();
            var stem = Path.GetFileNameWithoutExtension(name);
            var meshes = session.Meshes.ToList();

            for (var meshIdx = 0; meshIdx < meshes.Count; meshIdx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = meshes[meshIdx];
                if (!string.Equals(item.LodName, "High", StringComparison.OrdinalIgnoreCase) &&
                    meshes.Any(m => string.Equals(m.LodName, "High", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var geometry = item.Geometry;
                var vertices = geometry?.VertexData;
                var indices = geometry?.IndexBuffer?.Indices;
                var vertexCount = vertices?.VertexCount ?? 0;
                var indexCount = indices?.Length ?? 0;
                if (vertexCount == 0 || indexCount == 0) continue;

                var material = session.Materials.FirstOrDefault(x => ReferenceEquals(x.Geometry, geometry));
                var nativeMesh = new NativeMesh
                {
                    Name = $"{stem} · {item.DisplayName ?? "Mesh"}",
                    Material = item.MaterialName ?? "Material",
                    Shader = material?.ShaderName ?? item.MaterialName ?? "Shader",
                    ShaderFileName = material?.ShaderFileName ?? string.Empty,
                    ShaderFileHash = material?.ShaderFileHash ?? 0,
                    RenderBucket = material?.RenderBucket ?? 0,
                    ShaderBucket = material?.ShaderBucket ?? "Basic",
                    EmissiveStrength = GetEmissiveStrength(material?.Shader),
                    LodName = "High",
                    BoneName = attachBoneName ?? string.Empty,
                    PartGroup = partGroup,
                    PartPivot = partPivot,
                    IsTuningModMesh = !isWeaponAttachment,
                    TuningModCategory = !isWeaponAttachment ? (category ?? string.Empty) : string.Empty,
                    IsWeaponAttachment = isWeaponAttachment,
                    WeaponAttachmentCategory = isWeaponAttachment ? (category ?? string.Empty) : string.Empty
                };

                var isVehiclePaint = !isWeaponAttachment &&
                    ((nativeMesh.ShaderFileName?.IndexOf("vehicle_paint", StringComparison.OrdinalIgnoreCase) ?? -1) >= 0 ||
                     (nativeMesh.Shader?.IndexOf("vehicle_paint", StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);
                nativeMesh.IsVehiclePaint = isVehiclePaint;

                var textureRefs = material?.TextureReferences?.Where(x => x != null).ToList() ?? new List<ModelViewerTextureItem>();
                var exported = new List<(ModelViewerTextureItem Item, string Key)>(textureRefs.Count);
                for (var ti = 0; ti < textureRefs.Count; ti++)
                {
                    var textureItem = textureRefs[ti];
                    var resolvedTex = textureItem.ResolvedTexture;
                    var resolvedSource = textureItem.SourceName ?? string.Empty;
                    var resolvedStatus = textureItem.Status ?? string.Empty;
                    var resolvedFormat = textureItem.FormatName ?? string.Empty;
                    var resolvedDimensions = textureItem.DimensionsText ?? string.Empty;
                    string texKey = null;

                    if (resolvedTex == null && !string.IsNullOrWhiteSpace(textureItem.DisplayName))
                    {
                        var norm = ModelTextureMatcher.NormalizeTextureKey(textureItem.DisplayName);
                        if (!string.IsNullOrEmpty(norm) && siblingTexturesByKey.TryGetValue(norm, out var exact))
                        {
                            resolvedTex = exact.Texture;
                            resolvedSource = exact.SourceName;
                            resolvedStatus = "Resolved";
                            resolvedFormat = resolvedTex.Format.ToString();
                            resolvedDimensions = $"{resolvedTex.Width}x{resolvedTex.Height}";
                        }
                        else if (!isWeaponAttachment)
                        {
                            var skipSharedOverlay = isVehiclePaint &&
                                (string.Equals(textureItem.SamplerName, "DiffuseSampler2", StringComparison.OrdinalIgnoreCase) ||
                                 textureItem.DisplayName.IndexOf("template", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 textureItem.DisplayName.IndexOf("dirt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 textureItem.DisplayName.IndexOf("smallspecmap", StringComparison.OrdinalIgnoreCase) >= 0);
                            if (!skipSharedOverlay && SharedVehicleTextureStore.TryResolve(textureItem.DisplayName, out var spx, out var ssrc))
                            {
                                var skey = $"__shared_{norm}.png";
                                if (!baseScene.EmbeddedTextures.ContainsKey(skey))
                                {
                                    baseScene.EmbeddedTextures[skey] = spx;
                                }
                                texKey = skey;
                                resolvedStatus = "Shared";
                                resolvedSource = ssrc;
                                resolvedFormat = "Portable";
                                resolvedDimensions = $"{spx.Width}x{spx.Height}";
                            }
                        }
                    }

                    if (string.IsNullOrEmpty(texKey) && resolvedTex != null)
                    {
                        if (!modRegistered.TryGetValue(resolvedTex, out texKey))
                        {
                            try
                            {
                                var pix = YtdTextureDecoder.DecodeMipPixels(resolvedTex, 0);
                                if (pix != null && resolvedTex.Width > 0 && resolvedTex.Height > 0)
                                {
                                    var safe = string.Concat((textureItem.DisplayName ?? "tex").Select(ch => invalidChars.Contains(ch) ? '_' : ch));
                                    texKey = $"__mod_{stem}_{meshIdx}_{ti}_{safe}.png";
                                    baseScene.EmbeddedTextures[texKey] = new NativeTexturePixels(resolvedTex.Width, resolvedTex.Height, pix);
                                    modRegistered[resolvedTex] = texKey;
                                }
                            }
                            catch { texKey = null; }
                        }
                    }

                    exported.Add((textureItem, texKey ?? string.Empty));
                    nativeMesh.Textures.Add(new NativeTextureReference
                    {
                        SamplerName = textureItem.SamplerName ?? string.Empty,
                        SamplerHash = textureItem.SamplerHash,
                        Name = textureItem.DisplayName ?? "Texture",
                        Source = resolvedSource,
                        Status = resolvedStatus,
                        Format = resolvedFormat,
                        Dimensions = resolvedDimensions,
                        FileName = texKey ?? string.Empty,
                        ResolvedTexture = resolvedTex
                    });
                }

                var primary = exported.FirstOrDefault(x =>
                    x.Key.Length > 0 &&
                    (!isVehiclePaint || (!string.Equals(x.Item.SamplerName, "DiffuseSampler2", StringComparison.OrdinalIgnoreCase) &&
                                         (x.Item.DisplayName ?? string.Empty).IndexOf("template", StringComparison.OrdinalIgnoreCase) < 0)) &&
                    (IsDiffuseSampler(x.Item.SamplerName) || IsColourTextureName(x.Item.DisplayName)));

                if (!string.IsNullOrEmpty(primary.Key))
                {
                    nativeMesh.TextureFile = primary.Key;
                }
                else if (!isWeaponAttachment)
                {
                    nativeMesh.TextureFile = GetOrRegisterVehicleFallbackTexture(baseScene, nativeMesh);
                }
                else
                {
                    const string fallbackKey = "__att_fallback_gunmetal.png";
                    if (!baseScene.EmbeddedTextures.ContainsKey(fallbackKey))
                    {
                        baseScene.EmbeddedTextures[fallbackKey] = new NativeTexturePixels(1, 1, new byte[] { 68, 66, 62, 255 });
                    }
                    nativeMesh.TextureFile = fallbackKey;
                }

                var flags = vertices.Info?.Flags ?? 0;
                var normalType = vertices.Info?.GetComponentType(3) ?? VertexComponentType.Nothing;
                var hasNormals = (flags & (1 << 3)) != 0 && FreemodePedService.IsSupportedNormalType(normalType);
                var uvComp = FindFirstComponent(flags, 6, 13);
                var uvType = uvComp >= 0 ? vertices.Info.GetComponentType(uvComp) : VertexComponentType.Nothing;
                var hasUv = uvComp >= 0 && (uvType == VertexComponentType.Float2 || uvType == VertexComponentType.Half2);
                var skin = CreateSkinContext(item, null, item.OwnerDrawable?.Skeleton, out _);

                var positions = new NumericsVector3[vertexCount];
                var gtaPositions = new NumericsVector3[vertexCount];
                var normals = new NumericsVector3[vertexCount];
                var gtaNormals = new NumericsVector3[vertexCount];
                for (var i = 0; i < vertexCount; i++)
                {
                    var p = vertices.GetVector3(i, 0);
                    if (skin != null) p = skin.TransformPosition(vertices, i, p);
                    p = Vector3.TransformCoordinate(p, attachGta);
                    gtaPositions[i] = new NumericsVector3(p.X, p.Y, p.Z);
                    positions[i] = ConvertGtaVector(p, false);
                }

                var indexArray = new uint[indexCount];
                for (var i = 0; i < indexCount; i++) indexArray[i] = indices[i];

                var validNorms = 0;
                if (hasNormals)
                {
                    for (var i = 0; i < vertexCount; i++)
                    {
                        var n = FreemodePedService.DecodeVertexNormal(vertices, normalType, i);
                        if (skin != null) n = skin.TransformNormal(vertices, i, n);
                        n = Vector3.TransformNormal(n, attachGta);
                        if (n.LengthSquared() > 1e-6f) { n.Normalize(); validNorms++; }
                        else n = Vector3.UnitZ;
                        gtaNormals[i] = new NumericsVector3(n.X, n.Y, n.Z);
                        normals[i] = ConvertGtaVector(n, false);
                    }
                }
                if (!hasNormals || validNorms * 2 < vertexCount)
                {
                    gtaNormals = FreemodePedService.ComputeSmoothVertexNormals(gtaPositions, indexArray);
                    normals = FreemodePedService.ComputeSmoothVertexNormals(positions, indexArray);
                }

                var uvs = new NumericsVector2[vertexCount];
                if (hasUv)
                {
                    for (var i = 0; i < vertexCount; i++)
                    {
                        var uv = uvType == VertexComponentType.Half2 ? ToVector2(vertices.GetHalf2(i, uvComp)) : vertices.GetVector2(i, uvComp);
                        uvs[i] = new NumericsVector2(uv.X, -uv.Y);
                    }
                }

                nativeMesh.Positions = positions;
                nativeMesh.Normals = normals;
                nativeMesh.GtaPositions = gtaPositions;
                nativeMesh.GtaNormals = gtaNormals;
                nativeMesh.Uv = uvs;
                nativeMesh.Indices = indexArray;
                result.Add(nativeMesh);
            }

            return result;
        }

        private static bool TryFindBoneMatrix(
            Dictionary<string, NumericsMatrix4x4> boneMatrices,
            string attachBoneName,
            out NumericsMatrix4x4 matrix)
        {
            matrix = NumericsMatrix4x4.Identity;
            if (boneMatrices == null || string.IsNullOrWhiteSpace(attachBoneName)) return false;
            if (boneMatrices.TryGetValue(attachBoneName, out matrix)) return true;

            var underscoreIdx = attachBoneName.LastIndexOf('_');
            if (underscoreIdx > 0 && int.TryParse(attachBoneName.Substring(underscoreIdx + 1), out _))
            {
                var baseBone = attachBoneName.Substring(0, underscoreIdx);
                if (boneMatrices.TryGetValue(baseBone, out matrix)) return true;
            }
            return false;
        }

        private static Matrix3_s IdentityMatrix() => new Matrix3_s(new[] { 1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f, 0f });

        private sealed class SkinContext
        {
            private readonly Matrix3_s[] palette;
            private readonly bool skinned;
            private readonly Matrix modelTransform;

            public SkinContext(Matrix3_s[] palette, bool skinned, Matrix modelTransform)
            {
                this.palette = palette;
                this.skinned = skinned;
                this.modelTransform = modelTransform;
            }

            public Vector3 TransformPosition(VertexData vertices, int vertex, Vector3 value)
            {
                if (!skinned) return Vector3.TransformCoordinate(value, modelTransform);
                return Blend(vertices, vertex, value, 1.0f);
            }

            public Vector3 TransformNormal(VertexData vertices, int vertex, Vector3 value)
            {
                if (!skinned) return Vector3.TransformNormal(value, modelTransform);
                return Blend(vertices, vertex, value, 0.0f);
            }

            private Vector3 Blend(VertexData vertices, int vertex, Vector3 value, float positionW)
            {
                if (palette == null || (vertices.Info.Flags & 6u) != 6u) return value;
                var weights = vertices.GetUByte4(vertex, 1);
                var indices = vertices.GetUByte4(vertex, 2);
                var total = Math.Max(1.0f, weights.R + weights.G + weights.B + weights.A);
                var result = Vector3.Zero;
                Add(ref result, value, positionW, indices.R, weights.R / total);
                Add(ref result, value, positionW, indices.G, weights.G / total);
                Add(ref result, value, positionW, indices.B, weights.B / total);
                Add(ref result, value, positionW, indices.A, weights.A / total);
                return result;
            }

            private void Add(ref Vector3 result, Vector3 value, float w, int index, float weight)
            {
                if (weight <= 0 || index < 0 || index >= palette.Length) return;
                var m = palette[index];
                result.X += (value.X * m.Row1.X + value.Y * m.Row1.Y + value.Z * m.Row1.Z + w * m.Row1.W) * weight;
                result.Y += (value.X * m.Row2.X + value.Y * m.Row2.Y + value.Z * m.Row2.Z + w * m.Row2.W) * weight;
                result.Z += (value.X * m.Row3.X + value.Y * m.Row3.Y + value.Z * m.Row3.Z + w * m.Row3.W) * weight;
            }
        }
    }
}
