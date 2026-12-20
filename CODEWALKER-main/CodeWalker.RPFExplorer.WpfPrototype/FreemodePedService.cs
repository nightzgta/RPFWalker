using CodeWalker.GameFiles;
using CodeWalker.ModelViewer;
using CodeWalker.Utils;
using SharpDX;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Loads GTA V freemode male/female PED assets and mounts opened drawables/props
    /// onto the matching skeleton slot/anchor bone, matching the reference site's PED fitting logic.
    /// </summary>
    internal static class FreemodePedService
    {
        private static readonly Regex MalePathRegex = new Regex(@"(?:^|[\\/_])mp_m_freemode_01(?:[\\/_]|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex FemalePathRegex = new Regex(@"(?:^|[\\/_])mp_f_freemode_01(?:[\\/_]|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ComponentRegex = new Regex(
            @"(?:^|_)(?<slot>p_(?:head|eyes|ears|lwrist|rwrist)|head|berd|hair|uppr|lowr|hand|feet|teef|accs|task|decl|jbib)_\d{3,4}(?:_|$)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly HashSet<string> DefaultHiddenPedOverlays = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "teef", "accs", "task", "decl"
        };

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        private static readonly object CacheLock = new object();
        private static readonly Dictionary<string, CachedPedBundle> BundleCache = new Dictionary<string, CachedPedBundle>(StringComparer.OrdinalIgnoreCase);
        private static readonly string[] PedComponents =
        {
            "head", "berd", "hair", "uppr", "lowr", "hand", "feet", "teef", "accs", "task", "decl", "jbib"
        };

        public static string DetectGenderHint(string sourcePath, string fileName)
        {
            var combined = (sourcePath ?? string.Empty) + "/" + (fileName ?? string.Empty);
            if (FemalePathRegex.IsMatch(combined)) return "female";
            if (MalePathRegex.IsMatch(combined)) return "male";
            return "male";
        }

        public static bool HasFreemodeHint(string sourcePath, string fileName)
        {
            if (!string.IsNullOrEmpty(DetectComponentSlot(fileName))) return true;
            var combined = (sourcePath ?? string.Empty) + "/" + (fileName ?? string.Empty);
            return combined.IndexOf("freemode", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   combined.IndexOf("mp_m_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   combined.IndexOf("mp_f_", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static string DetectComponentSlot(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return null;
            var stem = Path.GetFileNameWithoutExtension(fileName.Trim()).ToLowerInvariant();
            var match = ComponentRegex.Match(stem);
            return match.Success ? match.Groups["slot"].Value.ToLowerInvariant() : null;
        }

        public static bool IsPropComponent(string component)
        {
            return !string.IsNullOrWhiteSpace(component) &&
                   component.StartsWith("p_", StringComparison.OrdinalIgnoreCase);
        }

        public static string GetPropAnchorBoneName(string component)
        {
            if (string.Equals(component, "p_lwrist", StringComparison.OrdinalIgnoreCase)) return "SKEL_L_Hand";
            if (string.Equals(component, "p_rwrist", StringComparison.OrdinalIgnoreCase)) return "SKEL_R_Hand";
            return "SKEL_Head";
        }

        public static NativeModelScene ComposeWithPed(NativeModelScene userScene, string modelFileName, string gender, CancellationToken cancellationToken = default)
        {
            if (userScene == null) throw new ArgumentNullException(nameof(userScene));
            cancellationToken.ThrowIfCancellationRequested();

            var normalizedGender = string.Equals(gender, "female", StringComparison.OrdinalIgnoreCase) ? "female" : "male";
            return ComposeWithPed(userScene, modelFileName, GetOrLoadPedBundle(normalizedGender, cancellationToken), cancellationToken);
        }

        internal static (NativeModelScene Scene, Skeleton Skeleton) CreateAnimationPreviewPed(string ped, CancellationToken token)
        {
            var bundle = GetOrLoadPedBundle(ped, token);
            var skeleton = bundle.SourceSkeleton?.Clone();
            if (bundle.Meshes.Count == 0 || skeleton == null) return (null, null);

            var scene = ComposeWithPed(new NativeModelScene(), null, bundle, token);
            var levels = scene.Meshes.GroupBy(mesh => mesh.ComponentName ?? string.Empty)
                .ToDictionary(group => group.Key, group => group.Min(mesh => LodRank(mesh.LodName)));
            // The animation viewer displays a single LOD. Don't animate or upload hidden variants.
            scene.Meshes.RemoveAll(mesh => LodRank(mesh.LodName) != levels[mesh.ComponentName ?? string.Empty]);
            foreach (var mesh in scene.Meshes) mesh.LodName = "High";
            scene.VertexCount = scene.Meshes.Sum(mesh => mesh.Positions?.Length ?? 0);
            scene.TriangleCount = scene.Meshes.Sum(mesh => (mesh.Indices?.Length ?? 0) / 3);
            return (scene, skeleton);

            static int LodRank(string lod) => lod?.ToUpperInvariant() switch
            {
                null or "HIGH" => 0,
                "MED" or "MEDIUM" => 1,
                "LOW" => 2,
                "VLOW" => 3,
                _ => 4
            };
        }

        internal static Skeleton GetAnimationSkeleton(string ped, CancellationToken token)
            => GetOrLoadPedBundle(ped, token).SourceSkeleton?.Clone();

        private static NativeModelScene ComposeWithPed(NativeModelScene userScene, string modelFileName, CachedPedBundle bundle, CancellationToken cancellationToken)
        {
            if (bundle.Meshes.Count == 0) throw new FileNotFoundException("Для просмотра на PED укажите папку GTA V в настройках или установите дополнительные ресурсы через Setup.");
            var replacedSlot = DetectComponentSlot(modelFileName);

            var combined = new NativeModelScene
            {
                DirectoryPath = userScene.DirectoryPath,
                IsPropOrientationCorrected = false,
                HasPedMounted = true
            };

            foreach (var kv in bundle.EmbeddedTextures)
            {
                combined.EmbeddedTextures[kv.Key] = kv.Value;
            }
            foreach (var kv in userScene.EmbeddedTextures)
            {
                combined.EmbeddedTextures[kv.Key] = kv.Value;
            }

            foreach (var pedMesh in bundle.Meshes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.IsNullOrEmpty(replacedSlot) &&
                    string.Equals(pedMesh.ComponentName, replacedSlot, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (DefaultHiddenPedOverlays.Contains(pedMesh.ComponentName ?? string.Empty))
                {
                    continue;
                }

                var cloned = CloneMesh(pedMesh, pedMesh.Positions, pedMesh.Normals, pedMesh.GtaPositions, pedMesh.GtaNormals);
                cloned.IsDynamicSkinned = true;
                combined.Meshes.Add(cloned);
                combined.VertexCount += cloned.Positions?.Length ?? 0;
                combined.TriangleCount += (cloned.Indices?.Length ?? 0) / 3;
            }

            var hasAnchor = false;
            var propBoneName = string.Empty;
            var anchorMatrix = Matrix.Identity;
            if (IsPropComponent(replacedSlot))
            {
                var boneName = GetPropAnchorBoneName(replacedSlot);
                if (bundle.BoneAnimTransforms.TryGetValue(boneName, out anchorMatrix))
                {
                    propBoneName = boneName;
                    hasAnchor = true;
                }
                else if (bundle.BoneAnimTransforms.TryGetValue("SKEL_Head", out anchorMatrix))
                {
                    propBoneName = "SKEL_Head";
                    hasAnchor = true;
                }
            }

            var bundleBones = bundle.SourceSkeleton?.Bones?.Items;
            Dictionary<ushort, int> bundleIndexByTag = null;
            if (bundleBones != null && bundleBones.Length > 0)
            {
                bundleIndexByTag = new Dictionary<ushort, int>(bundleBones.Length);
                for (var bi = 0; bi < bundleBones.Length; bi++)
                {
                    if (bundleBones[bi] != null && !bundleIndexByTag.ContainsKey(bundleBones[bi].Tag))
                    {
                        bundleIndexByTag[bundleBones[bi].Tag] = bi;
                    }
                }
            }

            foreach (var userMesh in userScene.Meshes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                NumericsVector3[] nextPositions;
                NumericsVector3[] nextNormals;

                if (userMesh.GtaPositions != null && userMesh.GtaPositions.Length > 0)
                {
                    var count = userMesh.GtaPositions.Length;
                    nextPositions = new NumericsVector3[count];
                    nextNormals = new NumericsVector3[userMesh.GtaNormals?.Length ?? count];

                    for (var i = 0; i < count; i++)
                    {
                        var gp = userMesh.GtaPositions[i];
                        var p = new Vector3(gp.X, gp.Y, gp.Z);
                        if (hasAnchor) p = Vector3.TransformCoordinate(p, anchorMatrix);
                        nextPositions[i] = ToYUp(p);

                        var gn = (userMesh.GtaNormals != null && i < userMesh.GtaNormals.Length)
                            ? userMesh.GtaNormals[i]
                            : NumericsVector3.UnitZ;
                        var n = new Vector3(gn.X, gn.Y, gn.Z);
                        if (hasAnchor) n = Vector3.TransformNormal(n, anchorMatrix);
                        if (n.LengthSquared() > 0.000001f) n.Normalize();
                        else n = Vector3.UnitZ;
                        nextNormals[i] = ToYUp(n);
                    }
                }
                else
                {
                    nextPositions = userMesh.Positions;
                    nextNormals = userMesh.Normals;
                }

                var clonedUser = CloneMesh(userMesh, nextPositions, nextNormals, userMesh.GtaPositions, userMesh.GtaNormals);
                clonedUser.IsPedMesh = false;
                clonedUser.ComponentName = replacedSlot ?? "source";
                if (hasAnchor && !string.IsNullOrEmpty(propBoneName))
                {
                    clonedUser.PedPropBoneName = propBoneName;
                    clonedUser.IsDynamicSkinned = false;
                }
                else if (bundleBones != null && bundleBones.Length > 0 && userMesh.SkinBoneWeights != null &&
                         userMesh.SkinBoneWeights.Length == (clonedUser.GtaPositions?.Length ?? 0) * 4)
                {
                    var mappedIndices = new ushort[userMesh.SkinBoneWeights.Length];
                    if (userMesh.SkinIndicesAreTags && userMesh.SkinBoneTags != null && bundleIndexByTag != null)
                    {
                        for (var k = 0; k < mappedIndices.Length; k++)
                        {
                            var tag = userMesh.SkinBoneTags[k];
                            mappedIndices[k] = (ushort)(bundleIndexByTag.TryGetValue(tag, out var mapped) ? mapped : 0);
                        }
                        clonedUser.SkinBoneIndices = mappedIndices;
                        clonedUser.IsDynamicSkinned = true;
                    }
                    else if (!userMesh.SkinIndicesAreTags && userMesh.SkinBoneIndices != null)
                    {
                        var maxIdx = bundleBones.Length - 1;
                        for (var k = 0; k < mappedIndices.Length; k++)
                        {
                            mappedIndices[k] = (ushort)Math.Clamp((int)userMesh.SkinBoneIndices[k], 0, maxIdx);
                        }
                        clonedUser.SkinBoneIndices = mappedIndices;
                        clonedUser.IsDynamicSkinned = true;
                    }
                }
                // Some hair drawables have rigid geometry or a palette containing
                // only the root. Follow SKEL_Head instead of leaving them in bind pose.
                if (replacedSlot == "hair" && bundleIndexByTag != null &&
                    bundleIndexByTag.TryGetValue(31086, out var head) && clonedUser.GtaPositions is { Length: > 0 } vertices)
                {
                    bool weighted = false;
                    if (clonedUser.IsDynamicSkinned && clonedUser.SkinBoneIndices is { } ids)
                        for (int i = 0; i < ids.Length; i++)
                            if (ids[i] != 0 && clonedUser.SkinBoneWeights[i] > 0) { weighted = true; break; }
                    if (!weighted)
                    {
                        clonedUser.SkinBoneIndices = new ushort[vertices.Length * 4];
                        clonedUser.SkinBoneWeights = new float[vertices.Length * 4];
                        for (int i = 0; i < vertices.Length; i++)
                        {
                            clonedUser.SkinBoneIndices[i * 4] = (ushort)head;
                            clonedUser.SkinBoneWeights[i * 4] = 1f;
                        }
                        clonedUser.IsDynamicSkinned = true;
                    }
                }
                combined.Meshes.Add(clonedUser);
                combined.VertexCount += clonedUser.Positions?.Length ?? 0;
                combined.TriangleCount += (clonedUser.Indices?.Length ?? 0) / 3;
            }

            foreach (var bone in bundle.Bones)
            {
                combined.Bones.Add(new NativeBone
                {
                    Name = bone.Name,
                    ParentIndex = bone.ParentIndex,
                    Tag = bone.Tag,
                    Position = bone.Position
                });
            }

            CenterPedAtOrigin(combined);
            return combined;
        }

        public static NativeModelScene ComposeWeaponWithPed(NativeModelScene weaponScene, string gender, CancellationToken cancellationToken = default)
        {
            if (weaponScene == null) throw new ArgumentNullException(nameof(weaponScene));
            cancellationToken.ThrowIfCancellationRequested();

            var normalizedGender = string.Equals(gender, "female", StringComparison.OrdinalIgnoreCase) ? "female" : "male";
            var bundle = GetOrLoadPedBundle(normalizedGender, cancellationToken);
            if (bundle.Meshes.Count == 0) throw new FileNotFoundException("Для просмотра на PED укажите папку GTA V в настройках или установите дополнительные ресурсы через Setup.");

            var combined = new NativeModelScene
            {
                DirectoryPath = weaponScene.DirectoryPath,
                IsPropOrientationCorrected = false,
                HasPedMounted = true,
                IsWeapon = true,
                NativeSkeletonTemplate = weaponScene.NativeSkeletonTemplate
            };

            foreach (var kv in bundle.EmbeddedTextures) combined.EmbeddedTextures[kv.Key] = kv.Value;
            foreach (var kv in weaponScene.EmbeddedTextures) combined.EmbeddedTextures[kv.Key] = kv.Value;
            foreach (var kv in weaponScene.BonePivotsYUp) combined.BonePivotsYUp[kv.Key] = kv.Value;
            foreach (var kv in weaponScene.BoneMatricesGta) combined.BoneMatricesGta[kv.Key] = kv.Value;

            foreach (var pedMesh in bundle.Meshes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (DefaultHiddenPedOverlays.Contains(pedMesh.ComponentName ?? string.Empty)) continue;

                var cloned = CloneMesh(pedMesh, pedMesh.Positions, pedMesh.Normals, pedMesh.GtaPositions, pedMesh.GtaNormals);
                cloned.IsDynamicSkinned = true;
                combined.Meshes.Add(cloned);
                combined.VertexCount += cloned.Positions?.Length ?? 0;
                combined.TriangleCount += (cloned.Indices?.Length ?? 0) / 3;
            }

            foreach (var weaponMesh in weaponScene.Meshes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var clonedWeapon = CloneMesh(weaponMesh, weaponMesh.Positions, weaponMesh.Normals, weaponMesh.GtaPositions, weaponMesh.GtaNormals);
                clonedWeapon.IsPedMesh = false;
                clonedWeapon.IsDynamicSkinned = false;
                clonedWeapon.IsWeaponAttachment = weaponMesh.IsWeaponAttachment;
                clonedWeapon.WeaponAttachmentCategory = weaponMesh.WeaponAttachmentCategory;
                combined.Meshes.Add(clonedWeapon);
                combined.VertexCount += clonedWeapon.Positions?.Length ?? 0;
                combined.TriangleCount += (clonedWeapon.Indices?.Length ?? 0) / 3;
            }

            foreach (var bone in bundle.Bones)
            {
                combined.Bones.Add(new NativeBone
                {
                    Name = bone.Name,
                    ParentIndex = bone.ParentIndex,
                    Tag = bone.Tag,
                    Position = bone.Position
                });
            }

            CenterPedAtOrigin(combined);
            return combined;
        }

        private static void CenterPedAtOrigin(NativeModelScene scene)
        {
            var center = scene.Bones.FirstOrDefault(bone => bone.Name == "SKEL_Spine2")
                ?? scene.Bones.FirstOrDefault(bone => bone.Name == "SKEL_Spine3")
                ?? scene.Bones.FirstOrDefault(bone => bone.Name == "SKEL_Pelvis");
            if (center == null) return;

            var offset = -center.Position;
            scene.PedPlacementOffset = offset;
            foreach (var mesh in scene.Meshes)
            {
                if (scene.IsWeapon && !mesh.IsPedMesh || mesh.Positions == null) continue;
                // Keep cached meshes and the GTA bind positions used by skinning intact.
                mesh.Positions = Array.ConvertAll(mesh.Positions, position => position + offset);
            }
            foreach (var bone in scene.Bones) bone.Position += offset;
        }

        public static Skeleton GetPedSkeletonClone(string gender, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var normalizedGender = string.Equals(gender, "female", StringComparison.OrdinalIgnoreCase) ? "female" : "male";
            var bundle = GetOrLoadPedBundle(normalizedGender, cancellationToken);
            return bundle.SourceSkeleton?.Clone();
        }

        public static List<NativeBone> GetPedSkeletonBones(string gender, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var normalizedGender = string.Equals(gender, "female", StringComparison.OrdinalIgnoreCase) ? "female" : "male";
            var bundle = GetOrLoadPedBundle(normalizedGender, cancellationToken);
            return bundle.Bones.Select(bone => new NativeBone
            {
                Name = bone.Name,
                ParentIndex = bone.ParentIndex,
                Position = bone.Position
            }).ToList();
        }

        private static CachedPedBundle GetOrLoadPedBundle(string gender, CancellationToken cancellationToken)
        {
            var settings = ExplorerSettings.Current;
            var game = settings?.GtaPath;
            var gen9 = settings?.GtaGen9 == true;
            var source = string.IsNullOrWhiteSpace(game) ? null : new FileInfo(Path.Combine(game, "x64v.rpf"));
            var cacheKey = source?.Exists == true
                ? $"{gender}|{source.FullName}|{source.Length}|{source.LastWriteTimeUtc.Ticks}|{gen9}"
                : $"{gender}|optional";
            lock (CacheLock)
            {
                if (BundleCache.TryGetValue(cacheKey, out var cached)) return cached;
            }

            var built = LoadPedBundleFromDisk(gender, game, gen9, cancellationToken);
            lock (CacheLock)
            {
                if (BundleCache.TryGetValue(cacheKey, out var raceWinner)) return raceWinner;
                if (built.Meshes.Count != 0)
                {
                    if (gender.StartsWith("player_", StringComparison.Ordinal))
                    {
                        foreach (var key in BundleCache.Keys.Where(key => key.StartsWith("player_", StringComparison.Ordinal)).ToArray())
                            BundleCache.Remove(key);
                    }
                    BundleCache[cacheKey] = built;
                }
                return built;
            }
        }

        private static CachedPedBundle LoadPedBundleFromDisk(string gender, string game, bool gen9, CancellationToken cancellationToken)
        {
            var protagonist = gender is "player_zero" or "player_one" or "player_two";
            var pedFolderName = protagonist ? gender : gender == "female" ? "mp_f_freemode_01" : "mp_m_freemode_01";
            var pedRoot = ResolvePedDirectory(pedFolderName);
            const string gameArchive = "x64v.rpf";
            var pedArchive = protagonist ? "streamedpeds_players.rpf" : "streamedpeds_mp.rpf";
            var selector = Path.Combine(@"models\cdimages", pedArchive, pedFolderName);
            var gameFolder = GamePreviewAssets.Browse(game, gen9, gameArchive, selector);
            var fromGame = gameFolder?.Files.Any(entry =>
                entry.Name.Equals("head_000_r.ydd", StringComparison.OrdinalIgnoreCase) ||
                protagonist && entry.Name.Equals("head_000_u.ydd", StringComparison.OrdinalIgnoreCase)) == true;
            PedManifest manifest;
            if (fromGame)
            {
                var files = gameFolder.Files.ToDictionary(entry => entry.Name, StringComparer.OrdinalIgnoreCase);
                var models = new List<PedManifestEntry>();
                var textures = new List<PedManifestEntry>();
                foreach (var component in PedComponents)
                {
                    var variant = component == "lowr" && gender == "male" ? "001" : "000";
                    var modelStem = component + "_" + variant;
                    var model = files.GetValueOrDefault(modelStem + "_r.ydd") ?? files.GetValueOrDefault(modelStem + "_u.ydd");
                    if (model == null) continue;
                    models.Add(new PedManifestEntry { Component = component, File = model.Path });
                    var textureStem = component + "_diff_" + variant + "_a";
                    var texture = files.GetValueOrDefault(textureStem + "_whi.ytd") ?? files.GetValueOrDefault(textureStem + "_uni.ytd")
                        ?? gameFolder.Files.FirstOrDefault(entry => entry.Name.StartsWith(textureStem, StringComparison.OrdinalIgnoreCase) &&
                            entry.Name.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase));
                    if (texture != null) textures.Add(new PedManifestEntry { Component = component, File = texture.Path });
                }
                manifest = new PedManifest { Models = models, Textures = textures };
            }
            else
            {
                var manifestPath = Path.Combine(pedRoot, "manifest.json");
                if (!File.Exists(manifestPath)) return new CachedPedBundle();
                manifest = JsonSerializer.Deserialize<PedManifest>(File.ReadAllText(manifestPath), JsonOptions)
                    ?? throw new InvalidDataException("Не удалось прочитать manifest.json для " + pedFolderName);
            }

            string ResolveFile(string file) => fromGame
                ? GamePreviewAssets.Extract(game, gen9, gameArchive, file, cancellationToken)
                : Path.Combine(pedRoot, file);

            var pedTexturesByKey = new Dictionary<string, Texture>(StringComparer.OrdinalIgnoreCase);
            var pedDiffuseByComponent = new Dictionary<string, Texture>(StringComparer.OrdinalIgnoreCase);

            foreach (var texItem in manifest.Textures ?? Enumerable.Empty<PedManifestEntry>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(texItem?.File)) continue;
                var ytdPath = ResolveFile(texItem.File);
                if (!File.Exists(ytdPath)) continue;

                try
                {
                    var ytdFile = YtdTextureDecoder.LoadYtd(ytdPath);
                    var textures = YtdTextureDecoder.GetTextures(ytdFile);
                    foreach (var tex in textures)
                    {
                        var key = ModelTextureMatcher.NormalizeTextureKey(tex.Name);
                        if (!string.IsNullOrEmpty(key) && !pedTexturesByKey.ContainsKey(key))
                        {
                            pedTexturesByKey[key] = tex;
                        }
                        if (!string.IsNullOrWhiteSpace(texItem.Component) &&
                            !pedDiffuseByComponent.ContainsKey(texItem.Component) &&
                            ModelTextureMatcher.IsDiffuseTextureName(tex.Name))
                        {
                            pedDiffuseByComponent[texItem.Component] = tex;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(texItem.Component) &&
                        !pedDiffuseByComponent.ContainsKey(texItem.Component) &&
                        textures.Count > 0)
                    {
                        pedDiffuseByComponent[texItem.Component] = textures[0];
                    }
                }
                catch
                {
                    // Skip broken texture dictionaries gracefully.
                }
            }

            var bundle = new CachedPedBundle();
            if (protagonist && fromGame)
            {
                var skeletonPath = GamePreviewAssets.Extract(game, gen9, gameArchive,
                    Path.Combine(gameArchive, @"models\cdimages", pedArchive, pedFolderName + ".yft"), cancellationToken);
                if (File.Exists(skeletonPath))
                {
                    var entry = CreateEntry(skeletonPath, out var data);
                    var yft = new YftFile();
                    yft.Load(data, entry);
                    SetBundleSkeleton(bundle, yft.Fragment?.Drawable?.Skeleton);
                }
            }

            var registeredTextures = new Dictionary<Texture, string>(ReferenceEqualityComparer.Instance);
            var invalidChars = Path.GetInvalidFileNameChars();
            var adapter = new ModelViewerSceneAdapter(null, null, null);
            var texSequence = 0;

            string RegisterPedTexture(Texture texture, string labelHint)
            {
                if (texture == null) return null;
                if (registeredTextures.TryGetValue(texture, out var existingKey)) return existingKey;

                try
                {
                    var pixels = YtdTextureDecoder.DecodeMipPixels(texture, 0);
                    if (pixels == null || texture.Width <= 0 || texture.Height <= 0 || pixels.Length < texture.Width * texture.Height * 4)
                    {
                        return null;
                    }

                    var safeLabel = string.Concat((labelHint ?? "tex").Select(ch => invalidChars.Contains(ch) ? '_' : ch));
                    var keyName = $"ped_{gender}_{texSequence++}_{safeLabel}.png";
                    bundle.EmbeddedTextures[keyName] = new NativeTexturePixels(texture.Width, texture.Height, pixels);
                    registeredTextures[texture] = keyName;
                    return keyName;
                }
                catch
                {
                    return null;
                }
            }

            foreach (var modelItem in manifest.Models ?? Enumerable.Empty<PedManifestEntry>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(modelItem?.File)) continue;
                var yddPath = ResolveFile(modelItem.File);
                if (!File.Exists(yddPath)) continue;

                var entry = CreateEntry(yddPath, out var data);
                var session = adapter.Open(entry, data);

                if (bundle.Bones.Count == 0)
                {
                    var skeleton = session.Meshes.Select(m => m.OwnerDrawable?.Skeleton).FirstOrDefault(candidate => candidate?.Bones?.Items != null);
                    SetBundleSkeleton(bundle, skeleton);
                }

                var compName = modelItem.Component ?? "ped";
                pedDiffuseByComponent.TryGetValue(compName, out var componentDiffuseTex);
                var componentDiffuseKey = RegisterPedTexture(componentDiffuseTex, compName + "_diff");

                foreach (var item in session.Meshes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var geometry = item.Geometry;
                    var vertices = geometry?.VertexData;
                    var indices = geometry?.IndexBuffer?.Indices;
                    var vertexCount = vertices?.VertexCount ?? 0;
                    var indexCount = indices?.Length ?? 0;
                    if (vertexCount == 0 || indexCount == 0) continue;

                    var material = session.Materials.FirstOrDefault(x => ReferenceEquals(x.Geometry, geometry));
                    var mesh = new NativeMesh
                    {
                        Name = item.DisplayName ?? compName,
                        Material = item.MaterialName ?? "Material",
                        Shader = material?.ShaderName ?? item.MaterialName ?? "Shader",
                        ShaderFileName = material?.ShaderFileName ?? string.Empty,
                        ShaderFileHash = material?.ShaderFileHash ?? 0,
                        RenderBucket = material?.RenderBucket ?? 0,
                        ShaderBucket = material?.ShaderBucket ?? "Basic",
                        EmissiveStrength = 0f,
                        LodName = item.LodName ?? "High",
                        ComponentName = compName,
                        IsPedMesh = true
                    };

                    var refs = material?.TextureReferences?.Where(x => x != null).ToList() ?? new List<ModelViewerTextureItem>();
                    string primaryMeshDiffuseKey = null;

                    foreach (var texRef in refs)
                    {
                        var resolvedTex = texRef.ResolvedTexture;
                        if (resolvedTex == null)
                        {
                            var lookup = ModelTextureMatcher.NormalizeTextureKey(texRef.DisplayName);
                            if (!string.IsNullOrEmpty(lookup) && pedTexturesByKey.TryGetValue(lookup, out var matchedTex))
                            {
                                resolvedTex = matchedTex;
                            }
                            else if (IsDiffuseSampler(texRef.SamplerName))
                            {
                                resolvedTex = componentDiffuseTex;
                            }
                        }

                        var texKey = RegisterPedTexture(resolvedTex, texRef.DisplayName ?? compName);
                        if (string.IsNullOrEmpty(primaryMeshDiffuseKey) &&
                            !string.IsNullOrEmpty(texKey) &&
                            (IsDiffuseSampler(texRef.SamplerName) || ModelTextureMatcher.IsDiffuseTextureName(texRef.DisplayName)))
                        {
                            primaryMeshDiffuseKey = texKey;
                        }

                        mesh.Textures.Add(new NativeTextureReference
                        {
                            SamplerName = texRef.SamplerName ?? string.Empty,
                            SamplerHash = texRef.SamplerHash,
                            Name = texRef.DisplayName ?? "Texture",
                            Source = resolvedTex != null ? pedFolderName : (texRef.SourceName ?? string.Empty),
                            Status = resolvedTex != null ? "Resolved" : (texRef.Status ?? string.Empty),
                            Format = resolvedTex?.Format.ToString() ?? texRef.FormatName ?? string.Empty,
                            Dimensions = resolvedTex != null ? $"{resolvedTex.Width}x{resolvedTex.Height}" : (texRef.DimensionsText ?? string.Empty),
                            FileName = texKey ?? string.Empty,
                            ResolvedTexture = resolvedTex
                        });
                    }

                    mesh.TextureFile = !string.IsNullOrEmpty(primaryMeshDiffuseKey) ? primaryMeshDiffuseKey : (componentDiffuseKey ?? string.Empty);

                    var flags = vertices?.Info?.Flags ?? 0;
                    var normalType = vertices?.Info?.GetComponentType(3) ?? VertexComponentType.Nothing;
                    var hasNormals = (flags & (1 << 3)) != 0 && IsSupportedNormalType(normalType);
                    var uvComponent = FindFirstComponent(flags, 6, 13);
                    var uvType = uvComponent >= 0 ? vertices.Info.GetComponentType(uvComponent) : VertexComponentType.Nothing;
                    var hasUv = uvComponent >= 0 && (uvType == VertexComponentType.Float2 || uvType == VertexComponentType.Half2);

                    var positions = new NumericsVector3[vertexCount];
                    var gtaPositions = new NumericsVector3[vertexCount];
                    for (var i = 0; i < vertexCount; i++)
                    {
                        var v = vertices.GetVector3(i, 0);
                        gtaPositions[i] = new NumericsVector3(v.X, v.Y, v.Z);
                        positions[i] = ToYUp(v);
                    }

                    var indexArray = new uint[indexCount];
                    for (var i = 0; i < indexCount; i++) indexArray[i] = indices[i];

                    var normals = new NumericsVector3[vertexCount];
                    var gtaNormals = new NumericsVector3[vertexCount];
                    var validNormalCount = 0;
                    if (hasNormals)
                    {
                        for (var i = 0; i < vertexCount; i++)
                        {
                            var n = DecodeVertexNormal(vertices, normalType, i);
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
                            normals[i] = ToYUp(n);
                        }
                    }

                    if (!hasNormals || validNormalCount * 2 < vertexCount)
                    {
                        gtaNormals = ComputeSmoothVertexNormals(gtaPositions, indexArray);
                        normals = ComputeSmoothVertexNormals(positions, indexArray);
                    }

                    var skinBoneIndices = new ushort[vertexCount * 4];
                    var skinBoneWeights = new float[vertexCount * 4];
                    var bundleBones = bundle.SourceSkeleton?.Bones?.Items;
                    if (bundleBones != null && bundleBones.Length > 0)
                    {
                        var bundleIndexByTag = new Dictionary<ushort, int>();
                        for (var bi = 0; bi < bundleBones.Length; bi++)
                        {
                            if (bundleBones[bi] != null && !bundleIndexByTag.ContainsKey(bundleBones[bi].Tag))
                            {
                                bundleIndexByTag[bundleBones[bi].Tag] = bi;
                            }
                        }

                        var localBones = item.OwnerDrawable?.Skeleton?.Bones?.Items;
                        if (TryExtractVertexSkinning(item.OwnerDrawable, geometry, vertices, vertexCount, out var rawIds, out var extractedWeights, out var areTags))
                        {
                            skinBoneWeights = extractedWeights;
                            for (var k = 0; k < skinBoneIndices.Length; k++)
                            {
                                var idVal = (int)rawIds[k];
                                if (areTags)
                                {
                                    skinBoneIndices[k] = (ushort)(bundleIndexByTag.TryGetValue((ushort)idVal, out var mapped) ? mapped : 0);
                                }
                                else
                                {
                                    skinBoneIndices[k] = (ushort)Math.Clamp(idVal, 0, bundleBones.Length - 1);
                                }
                            }
                        }
                        else
                        {
                            var fallbackIdx = (int)(item.Model?.BoneIndex ?? 0);
                            if (localBones != null && (uint)fallbackIdx < (uint)localBones.Length && localBones[fallbackIdx] != null &&
                                bundleIndexByTag.TryGetValue(localBones[fallbackIdx].Tag, out var mappedFallback))
                            {
                                fallbackIdx = mappedFallback;
                            }
                            else
                            {
                                fallbackIdx = Math.Clamp(fallbackIdx, 0, bundleBones.Length - 1);
                            }
                            if (fallbackIdx == 0 && string.Equals(compName, "hair", StringComparison.OrdinalIgnoreCase) &&
                                bundleIndexByTag.TryGetValue(31086, out var headIdx))
                            {
                                fallbackIdx = headIdx;
                            }
                            for (var i = 0; i < vertexCount; i++)
                            {
                                skinBoneIndices[i * 4] = (ushort)fallbackIdx;
                                skinBoneWeights[i * 4] = 1f;
                            }
                        }
                    }

                    var uvs = new NumericsVector2[vertexCount];
                    if (hasUv)
                    {
                        for (var i = 0; i < vertexCount; i++)
                        {
                            var uv = uvType == VertexComponentType.Half2
                                ? ToVector2(vertices.GetHalf2(i, uvComponent))
                                : vertices.GetVector2(i, uvComponent);
                            uvs[i] = new NumericsVector2(uv.X, -uv.Y);
                        }
                    }

                    mesh.Positions = positions;
                    mesh.Normals = normals;
                    mesh.GtaPositions = gtaPositions;
                    mesh.GtaNormals = gtaNormals;
                    mesh.SkinBoneIndices = skinBoneIndices;
                    mesh.SkinBoneWeights = skinBoneWeights;
                    mesh.IsDynamicSkinned = true;
                    mesh.Uv = uvs;
                    mesh.Indices = indexArray;
                    bundle.Meshes.Add(mesh);
                }
            }

            return bundle;
        }

        private static void SetBundleSkeleton(CachedPedBundle bundle, Skeleton skeleton)
        {
            if (skeleton?.Bones?.Items is not { Length: > 0 } bones) return;
            skeleton.ResetBoneTransforms();
            bundle.SourceSkeleton = skeleton.Clone();
            foreach (var bone in bones)
            {
                var transform = bone.AnimTransform;
                if (!string.IsNullOrWhiteSpace(bone.Name)) bundle.BoneAnimTransforms.TryAdd(bone.Name, transform);
                bundle.Bones.Add(new NativeBone
                {
                    Name = bone.Name ?? "Bone",
                    ParentIndex = bone.ParentIndex,
                    Tag = bone.Tag,
                    Position = ToYUp(transform.TranslationVector)
                });
            }
        }

        private static string ResolvePedDirectory(string pedFolderName)
        {
            var asmDir = Path.GetDirectoryName(typeof(FreemodePedService).Assembly.Location);
            var candidates = new[]
            {
                Path.Combine(PackagedAssets.DirectoryPath, "freemode-ped", pedFolderName),
                string.IsNullOrWhiteSpace(asmDir) ? string.Empty : Path.Combine(asmDir, "freemode-ped", pedFolderName),
                Path.Combine(AppContext.BaseDirectory, "freemode-ped", pedFolderName),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "PortableAssets", "freemode-ped", pedFolderName)),
                Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "CODEWALKER-main", "PortableAssets", "freemode-ped", pedFolderName))
            };

            foreach (var dir in candidates)
            {
                if (!string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, "manifest.json"))) return dir;
            }

            return candidates.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d)) ?? candidates[1];
        }

        internal static RpfResourceFileEntry CreateEntry(string fullPath, out byte[] data)
        {
            var name = Path.GetFileName(fullPath);
            var lower = name.ToLowerInvariant();
            data = File.ReadAllBytes(fullPath);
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
            entry.Path = fullPath;
            entry.NameHash = JenkHash.GenHash(lower);
            entry.ShortNameHash = JenkHash.GenHash(Path.GetFileNameWithoutExtension(lower) ?? lower);
            return entry;
        }

        internal static NativeMesh CloneMesh(
            NativeMesh source,
            NumericsVector3[] positions,
            NumericsVector3[] normals,
            NumericsVector3[] gtaPositions,
            NumericsVector3[] gtaNormals)
        {
            var clone = new NativeMesh
            {
                Name = source.Name,
                Material = source.Material,
                Shader = source.Shader,
                ShaderFileName = source.ShaderFileName,
                ShaderFileHash = source.ShaderFileHash,
                RenderBucket = source.RenderBucket,
                ShaderBucket = source.ShaderBucket,
                EmissiveStrength = source.EmissiveStrength,
                TextureFile = source.TextureFile,
                LodName = source.LodName,
                ComponentName = source.ComponentName,
                BoneName = source.BoneName,
                IsPedMesh = source.IsPedMesh,
                IsDynamicSkinned = source.IsDynamicSkinned,
                SkinBoneIndices = source.SkinBoneIndices,
                SkinBoneTags = source.SkinBoneTags,
                SkinIndicesAreTags = source.SkinIndicesAreTags,
                SkinBoneWeights = source.SkinBoneWeights,
                PedPropBoneName = source.PedPropBoneName,
                Positions = positions,
                Normals = normals,
                GtaPositions = gtaPositions,
                GtaNormals = gtaNormals,
                Uv = source.Uv,
                Indices = source.Indices
            };
            clone.Textures.AddRange(source.Textures);
            return clone;
        }

        internal static bool TryExtractVertexSkinning(
            DrawableBase ownerDrawable,
            DrawableGeometry geometry,
            VertexData vertices,
            int vertexCount,
            out ushort[] boneIdsOrTags,
            out float[] weights,
            out bool idsAreTags)
        {
            boneIdsOrTags = null;
            weights = null;
            idsAreTags = false;
            if (vertices == null || geometry == null || vertexCount <= 0) return false;
            var flags = vertices.Info?.Flags ?? 0;
            var geomBoneIds = geometry.BoneIds;
            if ((flags & 6u) != 6u || geomBoneIds == null || geomBoneIds.Length == 0) return false;

            var localBones = ownerDrawable?.Skeleton?.Bones?.Items;
            var hasLocalTags = localBones != null && localBones.Length > 0;
            idsAreTags = hasLocalTags;
            boneIdsOrTags = new ushort[vertexCount * 4];
            weights = new float[vertexCount * 4];

            ushort ResolveId(int paletteIdx)
            {
                if ((uint)paletteIdx >= (uint)geomBoneIds.Length) return 0;
                var localIdx = (int)geomBoneIds[paletteIdx];
                if (hasLocalTags && (uint)localIdx < (uint)localBones.Length && localBones[localIdx] != null)
                {
                    return localBones[localIdx].Tag;
                }
                return (ushort)Math.Max(0, localIdx);
            }

            for (var i = 0; i < vertexCount; i++)
            {
                var w = vertices.GetUByte4(i, 1);
                var idx = vertices.GetUByte4(i, 2);
                var sum = (float)(w.R + w.G + w.B + w.A);
                var off = i * 4;
                if (sum < 0.001f)
                {
                    boneIdsOrTags[off] = ResolveId(0);
                    weights[off] = 1f;
                    continue;
                }

                var invSum = 1f / sum;
                boneIdsOrTags[off + 0] = ResolveId(idx.R);
                boneIdsOrTags[off + 1] = ResolveId(idx.G);
                boneIdsOrTags[off + 2] = ResolveId(idx.B);
                boneIdsOrTags[off + 3] = ResolveId(idx.A);
                weights[off + 0] = w.R * invSum;
                weights[off + 1] = w.G * invSum;
                weights[off + 2] = w.B * invSum;
                weights[off + 3] = w.A * invSum;
            }
            return true;
        }

        private static NumericsVector3 ToYUp(Vector3 value) => new NumericsVector3(value.X, value.Z, -value.Y);
        private static Vector3 ToVector3(Vector4 value) => new Vector3(value.X, value.Y, value.Z);
        private static Vector2 ToVector2(Half2 value) => new Vector2((float)value.X, (float)value.Y);

        internal static bool IsSupportedNormalType(VertexComponentType type)
        {
            return type == VertexComponentType.Float3
                || type == VertexComponentType.Float4
                || type == VertexComponentType.Half4
                || type == VertexComponentType.RGBA8SNorm;
        }

        internal static Vector3 DecodeVertexNormal(VertexData vertices, VertexComponentType normalType, int vertexIndex)
        {
            switch (normalType)
            {
                case VertexComponentType.RGBA8SNorm:
                    return ToVector3(vertices.GetRGBA8SNorm(vertexIndex, 3));
                case VertexComponentType.Half4:
                {
                    var h = vertices.GetHalf4(vertexIndex, 3);
                    return new Vector3((float)h.X, (float)h.Y, (float)h.Z);
                }
                case VertexComponentType.Float4:
                    return ToVector3(vertices.GetVector4(vertexIndex, 3));
                case VertexComponentType.Float3:
                default:
                    return vertices.GetVector3(vertexIndex, 3);
            }
        }

        internal static NumericsVector3[] ComputeSmoothVertexNormals(NumericsVector3[] positions, uint[] indices)
        {
            var vertexCount = positions?.Length ?? 0;
            if (vertexCount == 0) return Array.Empty<NumericsVector3>();

            if (RpfNativeBridge.TryComputeSmoothNormals(positions, indices, out var nativeNormals))
            {
                return nativeNormals;
            }

            var result = new NumericsVector3[vertexCount];

            var smoothedByVertex = new NumericsVector3[vertexCount];
            var weldedNormals = new Dictionary<(int X, int Y, int Z), NumericsVector3>(vertexCount);

            static (int X, int Y, int Z) Quantize(NumericsVector3 p) =>
                ((int)MathF.Round(p.X * 10000f), (int)MathF.Round(p.Y * 10000f), (int)MathF.Round(p.Z * 10000f));

            if (indices != null)
            {
                for (var t = 0; t + 2 < indices.Length; t += 3)
                {
                    var i0 = indices[t];
                    var i1 = indices[t + 1];
                    var i2 = indices[t + 2];
                    if (i0 >= vertexCount || i1 >= vertexCount || i2 >= vertexCount) continue;

                    var p0 = positions[i0];
                    var p1 = positions[i1];
                    var p2 = positions[i2];
                    var faceNormal = NumericsVector3.Cross(p1 - p0, p2 - p0);
                    if (faceNormal.LengthSquared() <= 1e-12f) continue;

                    smoothedByVertex[i0] += faceNormal;
                    smoothedByVertex[i1] += faceNormal;
                    smoothedByVertex[i2] += faceNormal;

                    var k0 = Quantize(p0);
                    var k1 = Quantize(p1);
                    var k2 = Quantize(p2);
                    weldedNormals[k0] = (weldedNormals.TryGetValue(k0, out var a0) ? a0 : NumericsVector3.Zero) + faceNormal;
                    weldedNormals[k1] = (weldedNormals.TryGetValue(k1, out var a1) ? a1 : NumericsVector3.Zero) + faceNormal;
                    weldedNormals[k2] = (weldedNormals.TryGetValue(k2, out var a2) ? a2 : NumericsVector3.Zero) + faceNormal;
                }
            }

            for (var i = 0; i < vertexCount; i++)
            {
                var n = weldedNormals.TryGetValue(Quantize(positions[i]), out var welded) ? welded : smoothedByVertex[i];
                var lenSq = n.LengthSquared();
                result[i] = lenSq > 1e-10f ? NumericsVector3.Normalize(n) : NumericsVector3.UnitY;
            }
            return result;
        }

        private static bool IsDiffuseSampler(string name) => !string.IsNullOrWhiteSpace(name)
            && (name.StartsWith("DiffuseSampler", StringComparison.OrdinalIgnoreCase)
                || name.Equals("BaseSampler", StringComparison.OrdinalIgnoreCase)
                || name.Equals("ColorSampler", StringComparison.OrdinalIgnoreCase));

        private static int FindFirstComponent(uint flags, int first, int last)
        {
            for (var component = first; component <= last; component++)
            {
                if ((flags & (1u << component)) != 0) return component;
            }
            return -1;
        }

        private sealed class PedManifest
        {
            public int Version { get; set; }
            public string Ped { get; set; }
            public List<PedManifestEntry> Models { get; set; }
            public List<PedManifestEntry> Textures { get; set; }
        }

        private sealed class PedManifestEntry
        {
            public string Component { get; set; }
            public string File { get; set; }
        }

        private sealed class CachedPedBundle
        {
            public Skeleton SourceSkeleton { get; set; }
            public List<NativeMesh> Meshes { get; } = new List<NativeMesh>();
            public List<NativeBone> Bones { get; } = new List<NativeBone>();
            public Dictionary<string, NativeTexturePixels> EmbeddedTextures { get; } = new Dictionary<string, NativeTexturePixels>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, Matrix> BoneAnimTransforms { get; } = new Dictionary<string, Matrix>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
