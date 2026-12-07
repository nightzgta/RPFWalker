using CodeWalker.GameFiles;
using SharpDX;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace CodeWalker.ModelViewer
{
    public sealed class ModelViewerSceneAdapter
    {
        private static readonly object localFolderIndexSync = new object();
        private static readonly Dictionary<string, LocalFolderTextureIndex> localFolderTextureIndexes = new Dictionary<string, LocalFolderTextureIndex>(StringComparer.OrdinalIgnoreCase);
        private static long localFolderUseSequence;
        private readonly GameFileCache gameFileCache;
        private readonly Action<string> logError;
        private Action<string> logInfo;
        private readonly Dictionary<string, ResolvedTextureReference> externalTextureResolveCache = new Dictionary<string, ResolvedTextureReference>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, RpfFolderTextureIndex> rpfFolderTextureIndexes = new Dictionary<string, RpfFolderTextureIndex>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> validatedRpfFolderTextureIndexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private long rpfFolderUseSequence;
        private int nextKeyId;
        private const int MaxCachedRpfFolders = 8;
        private const int MaxCachedLocalFolders = 8;
        private const int MaxCachedRpfYtds = 64;
        private const int MaxCachedLocalYtds = 32;

        private sealed class ResolvedTextureReference
        {
            public Texture Texture { get; set; }
            public YtdFile SourceYtd { get; set; }
            public TextureDictionary SourceDictionary { get; set; }
            public string SourceName { get; set; }
            public string SourceChain { get; set; }
            public string ParentChain { get; set; }
            public string RelationSummary { get; set; }
            public bool ResolvedFromParentChain { get; set; }
        }

        private sealed class DiffTextureVariantKey
        {
            public string Family { get; set; }
            public string Id { get; set; }
            public string Variant { get; set; }
        }

        private sealed class LocalFolderTextureIndex
        {
            public string FolderPath { get; set; }
            public bool NamesScanned { get; set; }
            public List<string> YtdPaths { get; } = new List<string>();
            public Dictionary<string, string> YtdPathByNameKey { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, LocalYtdFileStamp> FileStamps { get; } = new Dictionary<string, LocalYtdFileStamp>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, CachedLocalYtd> LoadedYtds { get; } = new Dictionary<string, CachedLocalYtd>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<uint, string> TexturePathByHash { get; } = new Dictionary<uint, string>();
            public HashSet<uint> MissingTextureHashes { get; } = new HashSet<uint>();
            public long LastUseSequence { get; set; }
            public bool StampsValid { get; set; }
        }

        private sealed class LocalYtdFileStamp
        {
            public string Path { get; set; }
            public long WriteTicks { get; set; }
            public long Length { get; set; }
            public bool IsValid { get; set; }
        }

        /// <summary>
        /// A parsed .ytd plus the file stamp it was read from. Without the stamp the static cache returned
        /// the first-loaded bytes forever, so editing a sibling .ytd on disk and reopening the model kept
        /// showing the old texture - it looked as if the edit had not saved.
        /// </summary>
        private sealed class CachedLocalYtd
        {
            public YtdFile Ytd { get; set; }
            public long WriteTicks { get; set; }
            public long Length { get; set; }
            public bool StampValid { get; set; }
            public long LastUseSequence { get; set; }
        }

        private sealed class RpfFolderTextureIndex
        {
            public RpfDirectoryEntry Folder { get; set; }
            public ulong Signature { get; set; }
            public long LastUseSequence { get; set; }
            public List<RpfFileEntry> YtdEntries { get; } = new List<RpfFileEntry>();
            // YTD entries keyed by file name without the ".ytd" extension. Clothing component textures
            // live in a YTD named after the texture (e.g. accs_diff_011_a_uni -> accs_diff_011_a_uni.ytd),
            // so this enables an O(1) direct hit instead of loading and scanning every YTD in the folder.
            public Dictionary<string, RpfFileEntry> YtdEntryByNameKey { get; } = new Dictionary<string, RpfFileEntry>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<RpfFileEntry, YtdFile> LoadedYtds { get; } = new Dictionary<RpfFileEntry, YtdFile>();
            public Dictionary<RpfFileEntry, long> LoadedYtdUseSequence { get; } = new Dictionary<RpfFileEntry, long>();
            public Dictionary<uint, RpfFileEntry> TextureEntryByHash { get; } = new Dictionary<uint, RpfFileEntry>();
            public HashSet<uint> MissingTextureHashes { get; } = new HashSet<uint>();
        }

        public ModelViewerSceneAdapter(GameFileCache gameFileCache, Action<string> logError, Action<string> logInfo = null)
        {
            this.gameFileCache = gameFileCache;
            this.logError = logError;
            this.logInfo = logInfo;
        }

        public void SetLogInfo(Action<string> value)
        {
            logInfo = value;
        }

        public static void PrimeLocalFolderTextureScan(string folderPath)
        {
            var normalizedFolderPath = NormalizeLocalFolderPath(folderPath);
            if (string.IsNullOrEmpty(normalizedFolderPath))
            {
                return;
            }

            RefreshLocalFolderIndex(normalizedFolderPath);
        }

        public ModelViewerSession Open(RpfFileEntry entry, byte[] data)
        {
            PrepareOpenCaches(entry);
            var extension = System.IO.Path.GetExtension(entry?.NameLower ?? string.Empty).ToLowerInvariant();
            var sw = logInfo != null ? Stopwatch.StartNew() : null;
            void logParse(string name)
            {
                if (sw == null) return;
                sw.Stop();
                logInfo?.Invoke("Parse " + name + ": " + sw.ElapsedMilliseconds.ToString() + " ms");
            }

            switch (extension)
            {
                case ".ydr":
                    var ydr = RpfFile.GetFile<YdrFile>(entry, data);
                    logParse(".ydr");
                    return BuildForYdr(ydr);
                case ".ydd":
                    var ydd = RpfFile.GetFile<YddFile>(entry, data);
                    logParse(".ydd");
                    return BuildForYdd(ydd);
                case ".yft":
                    var yft = RpfFile.GetFile<YftFile>(entry, data);
                    logParse(".yft");
                    return BuildForYft(yft);
                case ".ybn":
                    var ybn = RpfFile.GetFile<YbnFile>(entry, data);
                    logParse(".ybn");
                    return BuildForYbn(ybn);
                case ".ypt":
                    var ypt = RpfFile.GetFile<YptFile>(entry, data);
                    logParse(".ypt");
                    return BuildForYpt(ypt);
                case ".ynv":
                    var ynv = RpfFile.GetFile<YnvFile>(entry, data);
                    logParse(".ynv");
                    return BuildForYnv(ynv);
                default:
                    throw new NotSupportedException("Unsupported model viewer type: " + extension);
            }
        }

        public ModelViewerSession Rebuild(ModelViewerSession existing)
        {
            if (existing == null) return null;
            PrepareOpenCaches(existing.Entry);
            switch (existing.Kind)
            {
                case ModelViewerDocumentKind.Drawable:
                    return BuildForYdr(existing.Ydr);
                case ModelViewerDocumentKind.DrawableDictionary:
                    return BuildForYdd(existing.Ydd);
                case ModelViewerDocumentKind.Fragment:
                    return BuildForYft(existing.Yft);
                case ModelViewerDocumentKind.Bounds:
                    return BuildForYbn(existing.Ybn);
                case ModelViewerDocumentKind.Particles:
                    return BuildForYpt(existing.Ypt);
                case ModelViewerDocumentKind.NavMesh:
                    return BuildForYnv(existing.Ynv);
                default:
                    return existing;
            }
        }

        private void PrepareOpenCaches(RpfFileEntry entry)
        {
            // Resolve results belong to one model session and may point at a YTD that changed on disk.
            // Parsed folder indexes are validated separately and are deliberately retained.
            externalTextureResolveCache.Clear();
            validatedRpfFolderTextureIndexes.Clear();

            var localFolderPath = GetLocalEntryFolderPath(entry);
            if (!string.IsNullOrEmpty(localFolderPath))
            {
                RefreshLocalFolderIndex(localFolderPath);
            }

            TrimParsedTextureDictionaries();
            TrimFolderCaches();
        }

        /// <summary>
        /// Drops the process-wide local-folder index. It was never cleared, so a folder was enumerated
        /// exactly once per process: .ytd files added afterwards were invisible, and a hash that missed once
        /// stayed in MissingTextureHashes forever.
        /// </summary>
        public static void InvalidateLocalFolderIndexes()
        {
            lock (localFolderIndexSync)
            {
                localFolderTextureIndexes.Clear();
            }
        }

        private void TrimFolderCaches()
        {
            while (rpfFolderTextureIndexes.Count > MaxCachedRpfFolders)
            {
                var oldest = rpfFolderTextureIndexes
                    .OrderBy(pair => pair.Value?.LastUseSequence ?? long.MinValue)
                    .FirstOrDefault();
                if (string.IsNullOrEmpty(oldest.Key)) break;
                rpfFolderTextureIndexes.Remove(oldest.Key);
                validatedRpfFolderTextureIndexes.Remove(oldest.Key);
            }

            lock (localFolderIndexSync)
            {
                while (localFolderTextureIndexes.Count > MaxCachedLocalFolders)
                {
                    var oldest = localFolderTextureIndexes
                        .OrderBy(pair => pair.Value?.LastUseSequence ?? long.MinValue)
                        .FirstOrDefault();
                    if (string.IsNullOrEmpty(oldest.Key)) break;
                    localFolderTextureIndexes.Remove(oldest.Key);
                }
            }
        }

        private void TrimParsedTextureDictionaries()
        {
            var rpfYtdCount = rpfFolderTextureIndexes.Values.Sum(index => index?.LoadedYtds.Count ?? 0);
            while (rpfYtdCount > MaxCachedRpfYtds)
            {
                RpfFolderTextureIndex oldestIndex = null;
                RpfFileEntry oldestEntry = null;
                var oldestUse = long.MaxValue;
                foreach (var index in rpfFolderTextureIndexes.Values)
                {
                    if (index == null) continue;
                    foreach (var entry in index.LoadedYtds.Keys)
                    {
                        var use = index.LoadedYtdUseSequence.TryGetValue(entry, out var value) ? value : long.MinValue;
                        if (use >= oldestUse) continue;
                        oldestUse = use;
                        oldestIndex = index;
                        oldestEntry = entry;
                    }
                }

                if (oldestIndex == null || oldestEntry == null) break;
                oldestIndex.LoadedYtds.Remove(oldestEntry);
                oldestIndex.LoadedYtdUseSequence.Remove(oldestEntry);
                foreach (var textureHash in oldestIndex.TextureEntryByHash
                    .Where(pair => ReferenceEquals(pair.Value, oldestEntry))
                    .Select(pair => pair.Key)
                    .ToArray())
                {
                    oldestIndex.TextureEntryByHash.Remove(textureHash);
                }
                rpfYtdCount--;
            }

            lock (localFolderIndexSync)
            {
                var localYtdCount = localFolderTextureIndexes.Values.Sum(index => index?.LoadedYtds.Count ?? 0);
                while (localYtdCount > MaxCachedLocalYtds)
                {
                    LocalFolderTextureIndex oldestIndex = null;
                    string oldestPath = null;
                    var oldestUse = long.MaxValue;
                    foreach (var index in localFolderTextureIndexes.Values)
                    {
                        if (index == null) continue;
                        foreach (var pair in index.LoadedYtds)
                        {
                            var use = pair.Value?.LastUseSequence ?? long.MinValue;
                            if (use >= oldestUse) continue;
                            oldestUse = use;
                            oldestIndex = index;
                            oldestPath = pair.Key;
                        }
                    }

                    if (oldestIndex == null || string.IsNullOrEmpty(oldestPath)) break;
                    oldestIndex.LoadedYtds.Remove(oldestPath);
                    foreach (var textureHash in oldestIndex.TexturePathByHash
                        .Where(pair => string.Equals(pair.Value, oldestPath, StringComparison.OrdinalIgnoreCase))
                        .Select(pair => pair.Key)
                        .ToArray())
                    {
                        oldestIndex.TexturePathByHash.Remove(textureHash);
                    }
                    localYtdCount--;
                }
            }
        }

        private ModelViewerSession BuildForYdr(YdrFile ydr)
        {
            nextKeyId = 0;
            var session = CreateSession(ModelViewerDocumentKind.Drawable, ydr, "Drawable");
            if (ydr == null) return session;

            session.PrimaryHash = ydr.RpfFileEntry?.ShortNameHash ?? 0;
            session.PrimaryArchetype = TryGetArchetype(session.PrimaryHash);
            session.DocumentBounds = BuildDrawableBounds(ydr.Drawable, session.PrimaryArchetype);
            session.HasLights = ((ydr.Drawable?.LightAttributes?.data_items?.Length ?? 0) > 0);

            AddDrawableHierarchy(session, null, ydr.Drawable, ydr.Name, session.PrimaryHash, session.PrimaryArchetype);
            session.Selection = new ModelViewerSelectionState
            {
                Summary = ydr.Name,
                PropertiesObject = ydr,
                FocusBounds = session.DocumentBounds
            };
            TrackExistingYtdCandidates(session);

            return session;
        }

        private ModelViewerSession BuildForYdd(YddFile ydd)
        {
            var totalSw = logInfo != null ? Stopwatch.StartNew() : null;
            nextKeyId = 0;
            var session = CreateSession(ModelViewerDocumentKind.DrawableDictionary, ydd, "Drawable Dictionary");
            if (ydd == null) return session;

            var yddDisplayName = GetDocumentDisplayName(ydd, "Drawable dictionary");
            var maxBounds = ModelViewerFocusBounds.Empty;
            var drawableIndex = 0;
            var drawableLoopSw = logInfo != null ? Stopwatch.StartNew() : null;
            if (ydd.Dict != null)
            {
                foreach (var kvp in ydd.Dict
                    .Select(k =>
                    {
                        var archetype = TryGetArchetype(k.Key);
                        return new
                        {
                            Hash = k.Key,
                            Drawable = k.Value,
                            Archetype = archetype,
                            Label = ResolveDrawableLabel(k.Key, archetype, ((MetaHash)k.Key).ToCleanString())
                        };
                    })
                    .OrderBy(k => k.Label))
                {
                    drawableIndex++;
                    var label = yddDisplayName;
                    if (drawableIndex > 1)
                    {
                        label += " " + drawableIndex.ToString();
                    }

                    AddDrawableHierarchy(session, null, kvp.Drawable, label, kvp.Hash, kvp.Archetype);
                    maxBounds = ExpandBounds(maxBounds, BuildDrawableBounds(kvp.Drawable, kvp.Archetype));
                    if ((kvp.Drawable?.LightAttributes?.data_items?.Length ?? 0) > 0)
                    {
                        session.HasLights = true;
                    }
                }
            }
            drawableLoopSw?.Stop();
            session.DocumentBounds = maxBounds;
            session.Selection = new ModelViewerSelectionState
            {
                Summary = ydd.Name,
                PropertiesObject = ydd,
                FocusBounds = session.DocumentBounds
            };
            totalSw?.Stop();
            if (logInfo != null)
            {
                logInfo(
                    "BuildForYdd: drawables=" + drawableIndex.ToString()
                    + ", roots=" + session.RootNodes.Count.ToString()
                    + ", meshes=" + session.Meshes.Count.ToString()
                    + ", materials=" + session.Materials.Count.ToString()
                    + ", textures=" + session.Textures.Count.ToString()
                    + ", loop=" + drawableLoopSw.ElapsedMilliseconds.ToString() + " ms"
                    + ", total=" + totalSw.ElapsedMilliseconds.ToString() + " ms");
            }
            TrackExistingYtdCandidates(session);
            return session;
        }

        private ModelViewerSession BuildForYft(YftFile yft)
        {
            nextKeyId = 0;
            var session = CreateSession(ModelViewerDocumentKind.Fragment, yft, "Fragment");
            if (yft == null) return session;

            session.PrimaryHash = yft.RpfFileEntry?.ShortNameHash ?? 0;
            var lowerName = yft.RpfFileEntry?.GetShortNameLower();
            if (!string.IsNullOrEmpty(lowerName) && lowerName.EndsWith("_hi"))
            {
                session.PrimaryHash = JenkHash.GenHash(lowerName.Substring(0, lowerName.Length - 3));
            }
            session.PrimaryArchetype = TryGetArchetype(session.PrimaryHash);
            session.DocumentBounds = BuildDrawableBounds(yft.Fragment?.Drawable, session.PrimaryArchetype);
            session.HasLights = ((yft.Fragment?.LightAttributes?.data_items?.Length ?? 0) > 0);

            var fragment = yft.Fragment;
            if (fragment == null)
            {
                session.Diagnostics.Add("Fragment data is missing.");
            }
            else
            {
                AddDrawableHierarchy(session, null, fragment.Drawable, "Primary drawable", session.PrimaryHash, session.PrimaryArchetype);
                if (fragment.DrawableCloth != null)
                {
                    AddDrawableHierarchy(session, null, fragment.DrawableCloth, "Cloth drawable", session.PrimaryHash, session.PrimaryArchetype);
                }

                var arrayItems = fragment.DrawableArray?.data_items;
                var arrayNames = fragment.DrawableArrayNames?.data_items;
                if (arrayItems != null)
                {
                    for (int i = 0; i < arrayItems.Length; i++)
                    {
                        var drawable = arrayItems[i];
                        if (drawable == null) continue;
                        var name = (arrayNames != null && i < arrayNames.Length) ? arrayNames[i]?.Value : drawable.Name;
                        if (string.IsNullOrWhiteSpace(name)) name = "Drawable array " + (i + 1).ToString();
                        AddDrawableHierarchy(session, null, drawable, name, session.PrimaryHash, session.PrimaryArchetype);
                    }
                }

                var children = fragment.PhysicsLODGroup?.PhysicsLOD1?.Children?.data_items;
                if (children != null)
                {
                    for (int i = 0; i < children.Length; i++)
                    {
                        var child = children[i];
                        if (child?.Drawable1 != null)
                        {
                            AddDrawableHierarchy(session, null, child.Drawable1, child.GroupName + " / Drawable1", session.PrimaryHash, session.PrimaryArchetype);
                        }
                        if (child?.Drawable2 != null)
                        {
                            AddDrawableHierarchy(session, null, child.Drawable2, child.GroupName + " / Drawable2", session.PrimaryHash, session.PrimaryArchetype);
                        }
                    }
                }
            }

            session.Selection = new ModelViewerSelectionState
            {
                Summary = yft.Name,
                PropertiesObject = yft,
                FocusBounds = session.DocumentBounds
            };
            TrackExistingYtdCandidates(session);
            return session;
        }

        private ModelViewerSession BuildForYbn(YbnFile ybn)
        {
            nextKeyId = 0;
            var session = CreateSession(ModelViewerDocumentKind.Bounds, ybn, "Collision Bounds");
            if (ybn == null) return session;

            if (ybn.Bounds == null)
            {
                session.Diagnostics.Add("Collision bounds are missing.");
            }
            else
            {
                var bounds = new ModelViewerNode
                {
                    Key = NextKey("bounds"),
                    DisplayName = "Collision bounds",
                    Details = ybn.Bounds.GetType().Name,
                    Kind = ModelViewerNodeKind.Bounds,
                    Source = ybn.Bounds,
                    FocusBounds = new ModelViewerFocusBounds
                    {
                        Center = ybn.Bounds.SphereCenter,
                        Radius = Math.Max(ybn.Bounds.SphereRadius, 0.5f)
                    }
                };
                session.RootNodes.Add(bounds);
                session.DocumentBounds = bounds.FocusBounds;
            }

            session.Diagnostics.Add("This asset renders collision geometry only.");
            session.Selection = new ModelViewerSelectionState
            {
                Summary = ybn.Name,
                PropertiesObject = ybn,
                FocusBounds = session.DocumentBounds
            };
            return session;
        }

        internal ModelViewerSession OpenParticleDrawable(string name, ParticleDrawable model) =>
            BuildForYpt(new YptFile
            {
                Name = name,
                DrawableDict = new Dictionary<uint, DrawableBase> { [(uint)model.NameHash] = model.Drawable },
                PtfxList = (model.Drawable?.Owner as YptFile)?.PtfxList
            });

        private ModelViewerSession BuildForYpt(YptFile ypt)
        {
            nextKeyId = 0;
            var session = CreateSession(ModelViewerDocumentKind.Particles, ypt, "Particle Effect");
            if (ypt == null) return session;

            var bounds = ModelViewerFocusBounds.Empty;
            if (ypt.DrawableDict != null)
            {
                foreach (var kvp in ypt.DrawableDict
                    .Select(k =>
                    {
                        var archetype = TryGetArchetype(k.Key);
                        return new
                        {
                            Hash = k.Key,
                            Drawable = k.Value,
                            Archetype = archetype,
                            Label = ResolveDrawableLabel(k.Key, archetype, ((MetaHash)k.Key).ToCleanString())
                        };
                    })
                    .OrderBy(k => k.Label))
                {
                    AddDrawableHierarchy(session, null, kvp.Drawable, kvp.Label, kvp.Hash, kvp.Archetype);
                    bounds = ExpandBounds(bounds, BuildDrawableBounds(kvp.Drawable, null));
                }
            }
            else
            {
                session.Diagnostics.Add("Particle drawable dictionary is empty.");
            }

            if (ypt.PtfxList?.TextureDictionary != null)
            {
                session.TextureSets.Add(new ModelViewerTextureSet
                {
                    DisplayName = ypt.Name + " textures",
                    TextureDictionary = ypt.PtfxList.TextureDictionary,
                    OwnerFile = ypt,
                    YtdFile = new YtdFile
                    {
                        Name = ypt.Name + ".embedded.ytd",
                        TextureDict = ypt.PtfxList.TextureDictionary,
                        Loaded = true
                    }
                });
            }

            if (ypt.AllEffects?.Length > 0)
            {
                session.Diagnostics.Add("Particle rules loaded: " + ypt.AllEffects.Length.ToString());
            }

            session.DocumentBounds = bounds;
            session.Selection = new ModelViewerSelectionState
            {
                Summary = ypt.Name,
                PropertiesObject = ypt,
                FocusBounds = session.DocumentBounds
            };
            TrackExistingYtdCandidates(session);
            return session;
        }

        private ModelViewerSession BuildForYnv(YnvFile ynv)
        {
            nextKeyId = 0;
            var session = CreateSession(ModelViewerDocumentKind.NavMesh, ynv, "Nav Mesh");
            if (ynv == null) return session;

            var sectorTree = ynv.Nav?.SectorTree;
            if (sectorTree == null)
            {
                session.Diagnostics.Add("Nav mesh sector tree is missing.");
            }
            else
            {
                var min = sectorTree.AABBMin.XYZ();
                var max = sectorTree.AABBMax.XYZ();
                var center = (min + max) * 0.5f;
                var radius = Math.Max((max - min).Length() * 0.5f, 1.0f);
                var navNode = new ModelViewerNode
                {
                    Key = NextKey("navmesh"),
                    DisplayName = "Nav mesh",
                    Details = "Sector tree preview",
                    Kind = ModelViewerNodeKind.NavMesh,
                    Source = ynv,
                    FocusBounds = new ModelViewerFocusBounds
                    {
                        Center = center,
                        Radius = radius
                    }
                };
                session.RootNodes.Add(navNode);
                session.DocumentBounds = navNode.FocusBounds;
            }

            session.Diagnostics.Add("This asset renders nav mesh data instead of model geometry.");
            session.Selection = new ModelViewerSelectionState
            {
                Summary = ynv.Name,
                PropertiesObject = ynv,
                FocusBounds = session.DocumentBounds
            };
            return session;
        }

        private ModelViewerSession CreateSession(ModelViewerDocumentKind kind, GameFile file, string fileTypeName)
        {
            var session = new ModelViewerSession
            {
                Kind = kind,
                FileName = file?.Name ?? file?.RpfFileEntry?.Name ?? fileTypeName,
                FileTypeName = fileTypeName,
                Entry = file?.RpfFileEntry,
                SourceFile = file,
            };
            ApplyPreviewOrientationCorrection(session);
            return session;
        }

        private static void ApplyPreviewOrientationCorrection(ModelViewerSession session)
        {
            var name = Path.GetFileNameWithoutExtension(session?.FileName ?? string.Empty)?.ToLowerInvariant() ?? string.Empty;
            if (name.StartsWith("p_head_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("p_eyes_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("p_ears_", StringComparison.OrdinalIgnoreCase))
            {
                session.UsePreviewOrientationCorrection = true;
                session.PreviewOrientationCorrectionDegrees = -90.0f;
                session.PreviewFacingCorrectionDegrees = 180.0f;
            }
        }

        private void AddDrawableHierarchy(ModelViewerSession session, ModelViewerNode parent, DrawableBase drawable, string label, uint modelHash, Archetype arch)
        {
            if (drawable == null)
            {
                session.Diagnostics.Add(label + ": drawable data is missing.");
                return;
            }

            var drawableNode = new ModelViewerNode
            {
                Key = NextKey("drawable"),
                DisplayName = label,
                Details = drawable.GetType().Name,
                Kind = ModelViewerNodeKind.Drawable,
                Source = drawable,
                FocusBounds = BuildDrawableBounds(drawable, arch),
                Visible = true
            };
            if (parent != null) parent.Children.Add(drawableNode);
            else session.RootNodes.Add(drawableNode);

            TrackTextureSet(session, drawable, label);

            var modelDisplayIndex = 1;
            AddLodGroup(session, drawableNode, drawable, drawable.DrawableModels?.High, "High", true, modelHash, arch, ref modelDisplayIndex);
            AddLodGroup(session, drawableNode, drawable, drawable.DrawableModels?.Med, "Medium", false, modelHash, arch, ref modelDisplayIndex);
            AddLodGroup(session, drawableNode, drawable, drawable.DrawableModels?.Low, "Low", false, modelHash, arch, ref modelDisplayIndex);
            AddLodGroup(session, drawableNode, drawable, drawable.DrawableModels?.VLow, "Very low", false, modelHash, arch, ref modelDisplayIndex);
        }

        private void AddLodGroup(ModelViewerSession session, ModelViewerNode drawableNode, DrawableBase ownerDrawable, DrawableModel[] models, string lodName, bool defaultVisible, uint modelHash, Archetype arch, ref int modelDisplayIndex)
        {
            if (models == null || models.Length == 0) return;

            // Diagnostics for transparency/blending issues: log every shader & geometry attribute
            // so we can see which render bucket a material falls into without running the renderer.
            var defaultVisibleForLog = defaultVisible;
            for (int modelIndex = 0; modelIndex < models.Length; modelIndex++)
            {
                var model = models[modelIndex];
                if (model == null) continue;
                LogModelShaderSummary(ownerDrawable, model, lodName, modelIndex, defaultVisibleForLog);
                var modelLabel = GetModelDisplayName(lodName, modelIndex, models.Length);
                var modelNode = new ModelViewerNode
                {
                    Key = NextKey("model"),
                    DisplayName = modelLabel,
                    Details = lodName + " / " + (model.Geometries?.Length ?? 0).ToString() + " geometries",
                    Kind = ModelViewerNodeKind.Model,
                    Source = model,
                    Visible = defaultVisible,
                    FocusBounds = BuildModelBounds(model)
                };
                drawableNode.Children.Add(modelNode);
                modelDisplayIndex++;

                if (model.Geometries == null) continue;

                for (int geometryIndex = 0; geometryIndex < model.Geometries.Length; geometryIndex++)
                {
                    var geometry = model.Geometries[geometryIndex];
                    if (geometry == null) continue;

                    var materialName = geometry.Shader?.Name.ToString() ?? "(No shader)";
                    var bounds = BuildGeometryBounds(geometry);

                    var geometryNode = new ModelViewerNode
                    {
                        Key = NextKey("geometry"),
                        DisplayName = "Geometry " + (geometryIndex + 1).ToString(),
                        Details = geometry.VerticesCount.ToString() + " verts / " + geometry.TrianglesCount.ToString() + " tris / " + materialName,
                        Kind = ModelViewerNodeKind.Geometry,
                        Source = geometry,
                        Visible = defaultVisible,
                        FocusBounds = bounds
                    };
                    modelNode.Children.Add(geometryNode);

                    var mesh = new ModelViewerMeshItem
                    {
                        Key = geometryNode.Key,
                        DisplayName = geometryNode.DisplayName,
                        LodName = lodName,
                        OwnerDrawable = ownerDrawable,
                        Model = model,
                        Geometry = geometry,
                        MaterialName = materialName,
                        VerticesCount = geometry.VerticesCount,
                        TrianglesCount = (int)geometry.TrianglesCount,
                        Visible = defaultVisible,
                        FocusBounds = bounds
                    };
                    session.Meshes.Add(mesh);

                    var material = new ModelViewerMaterialItem
                    {
                        Key = NextKey("material"),
                        DisplayName = materialName,
                        ShaderName = materialName,
                        ShaderFileName = geometry.Shader?.FileName.ToString(),
                        ShaderFileHash = geometry.Shader?.FileName.Hash ?? 0,
                        RenderBucket = geometry.Shader?.RenderBucket ?? 0,
                        ShaderBucket = geometry.Shader == null ? "Basic" : ClassifyShaderBucket(geometry.Shader.FileName.Hash, geometry.Shader.RenderBucket),
                        OwnerDrawable = ownerDrawable,
                        Model = model,
                        Geometry = geometry,
                        Shader = geometry.Shader,
                        FocusBounds = bounds
                    };
                    CollectMaterialTextures(session, material, modelHash, arch, defaultVisible, defaultVisible);
                    session.Materials.Add(material);
                }
            }
        }

        // Mirrors ShaderRenderBucket.GroupBatches() so we can log which bucket each shader maps to
        // without invoking the renderer. Lets us diagnose why a material renders semi-transparent.
        // When the shader file isn't in any explicit whitelist, falls back to R*'s RenderBucket byte:
        // 0=Opaque, 1=Alpha, 2=Decal, 3=Fading/alpha, 4=Cutout.
        private static string ClassifyShaderBucket(uint shaderFileHash, byte renderBucket)
        {
            switch (shaderFileHash)
            {
                case 1530399584: //cutout.sps
                case 3190732435: //cutout_um.sps
                case 3959636627: //cutout_tnt.sps
                case 2219447268: //cutout_fence.sps
                case 3091995132: //cutout_fence_normal.sps
                case 3187789425: //cutout_hard.sps
                case 3339370144: //cutout_spec_tnt.sps
                case 1264076685: //normal_cutout.sps
                case 46387092:   //normal_cutout_tnt.sps
                case 748520668:  //normal_cutout_um.sps
                case 807996366:  //normal_spec_cutout.sps
                case 3300978494: //normal_spec_cutout_tnt.sps
                case 582493193:  //trees_lod.sps
                case 2322653400: //trees.sps
                case 3334613197: //trees_tnt.sps
                case 3192134330: //trees_normal.sps
                case 1224713457: //trees_normal_spec.sps
                case 1229591973: //trees_normal_spec_tnt.sps
                case 4265705004: //trees_normal_diffspec.sps
                case 2245870123: //trees_normal_diffspec_tnt.sps
                case 2617558500: //vehicle_cutout.sps
                    return "Cutout";
                case 2021887493: //normal_spec_alpha.sps
                case 1086592620: //normal_spec_reflect_alpha.sps
                case 1436689415: //normal_spec_reflect_emissivenight_alpha.sps
                case 1564459451: //normal_alpha.sps
                case 763839200:  //normal_reflect_alpha.sps
                case 179247185:  //emissive_alpha.sps
                case 1314864030: //emissive_alpha_tnt.sps
                case 1478174766: //emissive_additive_alpha.sps
                case 3733846327: //emissivenight_alpha.sps
                case 3174327089: //emissivestrong_alpha.sps
                case 257450439:  //spec_alpha.sps
                case 2116642565: //spec_reflect_alpha.sps
                case 298255408:  //alpha.sps
                case 181295180:  //reflect_alpha.sps
                case 4237650253: //normal_spec_screendooralpha.sps
                case 1896243360: //normal_screendooralpha.sps
                case 3724703640: //spec_screendooralpha.sps
                case 2161953435: //cloth_spec_alpha.sps
                case 3203310712: //cloth_normal_spec_alpha.sps
                    return "Alpha";
                case 1106229739: //cloth_default.sps
                case 1800418130: //cloth_normal_spec.sps
                case 476099326:  //cloth_spec_cutout.sps
                case 170694389:  //cloth_normal_spec_cutout.sps
                case 38543133:   //cloth_normal_spec_tnt.sps
                case 3986926894: //vehicle_cloth.sps
                    return "Cloth";
                case 3928756789: //glass.sps
                case 4018753208: //glass_pv.sps
                case 2800545026: //glass_pv_env.sps
                case 1263059426: //glass_env.sps
                case 3398951093: //glass_spec.sps
                case 1520288031: //glass_reflect.sps
                case 3924045432: //glass_emissive.sps
                case 837003310:  //glass_emissivenight.sps
                case 485710087:  //glass_emissivenight_alpha.sps
                case 1359281054: //glass_breakable.sps
                case 4237090538: //glass_breakable_screendooralpha.sps
                case 430314084:  //glass_displacement.sps
                case 2866652360: //glass_normal_spec_reflect.sps
                case 2055615352: //glass_emissive_alpha.sps
                case 3096299666: //vehicle_vehglass.sps
                case 588619930:  //vehicle_vehglass_inner.sps
                    return "Glass";
                case 341123999:  //decal_normal_only.sps
                case 2706821972: //mirror_decal.sps
                case 2457676400: //reflect_decal.sps
                case 3880384844: //decal_spec_only.sps
                case 2842248626: //spec_decal.sps
                case 600733812:  //decal_amb_only.sps
                case 2655725442: //decal_dirt.sps
                case 1041778472: //vehicle_decal.sps
                case 1462664157: //vehicle_decal2.sps
                case 15603050:   //vehicle_blurredrotor_emissive.sps
                    return "Decal";
                case 1529202445: //water_river.sps
                case 4064804434: //water_riverlod.sps
                case 2871265627: //water_riverocean.sps
                case 1507348828: //water_rivershallow.sps
                case 3945561843: //water_fountain.sps
                case 4234404348: //water_shallow.sps
                    return "Water";
                case 1077877097: //water_poolenv.sps
                case 3053856997: //water_riverfoam.sps
                case 3066724854: //water_terrainfoam.sps
                case 1471966282: //water_decal.sps
                    return "Water2";
                case 916743331:  //grass_batch.sps
                case 3833671083: //normal_spec_batch.sps
                    return "Batch/Grass";
                case 0: //default
                case 413996436:  //default.sps
                case 1581835696: //default_um.sps
                case 200682448:  //default_tnt.sps
                case 1891750326: //default_spec.sps
                    return "Basic/Default";
                default:
                    // Use the R* RenderBucket byte that the renderer falls back to.
                    switch (renderBucket)
                    {
                        case 1: return "Alpha (RB1 fallback)";
                        case 2: return "Decal (RB2 fallback)";
                        case 3: return "Basic (Fading/RB3)";
                        case 4: return "Cutout (RB4 fallback)";
                        default: return "Basic (RB0 fallback)";
                    }
            }
        }

        // Builds a per-geometry shader diagnostics line. Includes shader name, .sps filename,
        // R*'s RenderBucket byte, the bucket our renderer maps it to, and the diffuse texture name.
        // Logged once per LOD group when the debug console is open.
        private void LogModelShaderSummary(DrawableBase ownerDrawable, DrawableModel model, string lodName, int modelIndex, bool defaultVisible)
        {
            if (logInfo == null) return;
            if (!defaultVisible) return;
            if (model?.Geometries == null) return;

            for (int gi = 0; gi < model.Geometries.Length; gi++)
            {
                var geom = model.Geometries[gi];
                if (geom == null) continue;
                var shader = geom.Shader;
                if (shader == null)
                {
                    logInfo($"Geometry shader [{lodName} m{modelIndex} g{gi}]: (no shader)");
                    continue;
                }

                var shaderName = shader.Name.ToString();
                var shaderFile = shader.FileName.ToString();
                var shaderFileHash = shader.FileName.Hash;
                var rbucket = shader.RenderBucket;
                var bucket = ClassifyShaderBucket(shaderFileHash, rbucket);
                var paramCount = shader.ParametersList?.Parameters?.Length ?? 0;
                var diffuseName = FindDiffuseTextureName(shader);
                var visTag = defaultVisible ? "visible" : "hidden";
                var vertexType = geom.VertexData?.VertexType.ToString() ?? "(none)";
                var vertexStride = geom.VertexStride;

                logInfo(
                    $"Geometry shader [{lodName} m{modelIndex} g{gi}]: "
                    + $"name={shaderName} | file={shaderFile} [{shaderFileHash:X8}] | "
                    + $"bucket={bucket} | renderBucket={rbucket} | params={paramCount} | "
                    + $"diffuse={diffuseName ?? "(none)"} | vertexType={vertexType} | "
                    + $"stride={vertexStride} | lod={visTag}");

                // Full per-parameter dump for shaders where the diffuse lookup failed - these are
                // the materials most likely to render with placeholder/checker textures.
                if (diffuseName == null || diffuseName == "(empty)")
                {
                    LogShaderParameters(shader, lodName, modelIndex, gi);
                }
            }
        }

        private void LogShaderParameters(ShaderFX shader, string lodName, int modelIndex, int gi)
        {
            var parameters = shader?.ParametersList?.Parameters;
            var hashes = shader?.ParametersList?.Hashes;
            if (parameters == null || hashes == null) return;

            for (int i = 0; i < parameters.Length && i < hashes.Length; i++)
            {
                var p = parameters[i];
                if (p == null) continue;
                var nameHash = (uint)hashes[i];
                // ShaderParamNames defines all known sampler/parameter names. Cast then ToString()
                // gives us either the friendly name (e.g. "DiffuseSamplerFur") or the hash.
                var paramName = ((ShaderParamNames)nameHash).ToString();
                string value;
                if (p.DataType == 0) // 0 = texture
                {
                    var tex = p.Data as TextureBase;
                    value = tex == null
                        ? "texture=(null)"
                        : $"texture={tex.Name ?? "(unnamed)"} [{tex.NameHash:X8}]";
                }
                else
                {
                    value = $"vec({p.DataType}x4)={p.Data}";
                }
                logInfo($"  param[{i:D2}] {paramName} [{nameHash:X8}] : {value}");
            }
        }

        private static string FindDiffuseTextureName(ShaderFX shader)
        {
            var parameters = shader?.ParametersList?.Parameters;
            var hashes = shader?.ParametersList?.Hashes;
            if (parameters == null || hashes == null) return null;

            // DiffuseSampler is defined in ShaderParamNames; ParametersList.Hashes is MetaName[].
            // Both enums share the same underlying uint hash values, so cast to uint for comparison.
            var diffuseSamplerHash = (uint)ShaderParamNames.DiffuseSampler;
            for (int i = 0; i < parameters.Length && i < hashes.Length; i++)
            {
                if ((uint)hashes[i] != diffuseSamplerHash) continue;
                var tex = parameters[i].Data as TextureBase;
                if (tex == null) return "(empty)";
                return tex.Name ?? $"[{tex.NameHash:X8}]";
            }
            // Fall back to first texture parameter so we still log SOMETHING for unusual shaders.
            for (int i = 0; i < parameters.Length; i++)
            {
                var tex = parameters[i].Data as TextureBase;
                if (tex != null) return tex.Name ?? $"[{tex.NameHash:X8}]";
            }
            return null;
        }

        private static string GetModelDisplayName(string lodName, int modelIndex, int modelCount)
        {
            string baseName;
            switch ((lodName ?? string.Empty).ToLowerInvariant())
            {
                case "high":
                    baseName = "High Poly";
                    break;
                case "medium":
                    baseName = "Med Poly";
                    break;
                case "low":
                    baseName = "Low Poly";
                    break;
                case "very low":
                    baseName = "VLow Poly";
                    break;
                default:
                    baseName = string.IsNullOrWhiteSpace(lodName) ? "Model" : lodName + " Poly";
                    break;
            }

            return modelCount > 1 ? (baseName + " " + (modelIndex + 1).ToString()) : baseName;
        }

        private void CollectMaterialTextures(ModelViewerSession session, ModelViewerMaterialItem material, uint modelHash, Archetype arch, bool resolveExternalTextures, bool addToSessionTextures)
        {
            var parameters = material.Shader?.ParametersList?.Parameters;
            if (parameters == null) return;
            var hashes = material.Shader?.ParametersList?.Hashes;

            for (int i = 0; i < parameters.Length; i++)
            {
                var textureRef = parameters[i].Data as TextureBase;
                if (textureRef == null) continue;

                var item = BuildTextureItem(session, material.OwnerDrawable, textureRef, modelHash, arch, resolveExternalTextures);
                if (hashes != null && i < hashes.Length)
                {
                    item.SamplerHash = (uint)hashes[i];
                    item.SamplerName = ((ShaderParamNames)item.SamplerHash).ToString();
                }
                material.TextureReferences.Add(item);
                if (addToSessionTextures)
                {
                    session.Textures.Add(item);
                }
            }
        }

        private ModelViewerTextureItem BuildTextureItem(ModelViewerSession session, DrawableBase ownerDrawable, TextureBase textureRef, uint modelHash, Archetype arch, bool resolveExternalTextures)
        {
            var resolvedTexture = textureRef as Texture;
            TextureDictionary sourceDictionary = null;
            YtdFile sourceYtd = null;
            string sourceName = "Embedded";
            string status = "Loaded";
            string sourceChain = "Embedded texture dictionary";
            string parentChain = "No parent chain";
            string relationSummary = "Embedded in drawable";
            bool resolvedFromParentChain = false;

            if (resolvedTexture != null)
            {
                sourceDictionary = ownerDrawable?.ShaderGroup?.TextureDictionary;
                if (sourceDictionary == null && ownerDrawable?.Owner is YptFile yptOwner)
                {
                    sourceDictionary = yptOwner.PtfxList?.TextureDictionary;
                }
                if (sourceDictionary == null)
                {
                    sourceChain = "Embedded standalone texture";
                }
            }
            else
            {
                if (!resolveExternalTextures)
                {
                    sourceName = "Deferred";
                    status = "Deferred";
                    sourceChain = "Hidden LOD texture dependency";
                    parentChain = "Not resolved for hidden LOD";
                    relationSummary = "External texture resolution is skipped for hidden LODs while opening the model";
                }
                else
                {
                    var resolved = TryResolveTexture(textureRef, ownerDrawable, modelHash, arch, session);
                    if (resolved != null)
                    {
                        resolvedTexture = resolved.Texture;
                        sourceYtd = resolved.SourceYtd;
                        sourceDictionary = resolved.SourceDictionary;
                        sourceName = resolved.SourceName ?? "Shared YTD";
                        sourceChain = resolved.SourceChain ?? sourceName;
                        parentChain = resolved.ParentChain ?? parentChain;
                        relationSummary = resolved.RelationSummary ?? relationSummary;
                        resolvedFromParentChain = resolved.ResolvedFromParentChain;
                    }
                    else
                    {
                        sourceName = "Missing";
                        status = "Missing";
                        sourceChain = "Missing texture dependency";
                        parentChain = "Unavailable";
                        relationSummary = "Texture could not be resolved";
                        session.Diagnostics.Add("Missing texture dependency: " + textureRef.Name);
                        logInfo?.Invoke("Texture missing: " + FormatTextureRef(textureRef) + " | model=" + (session.FileName ?? "(unknown)") + " | modelHash=" + modelHash.ToString("X8") + " | txd=" + (arch?.TextureDict.ToString() ?? "(none)"));
                    }
                }
            }

            var memoryUsage = resolvedTexture?.MemoryUsage ?? 0;
            var mipCount = resolvedTexture?.Levels ?? 0;
            var formatName = resolvedTexture?.Format.ToString() ?? "-";
            var dimensionsText = resolvedTexture != null ? (resolvedTexture.Width + " x " + resolvedTexture.Height) : "-";

            logInfo?.Invoke("Texture item: " + FormatTextureRef(textureRef)
                + " | status=" + status
                + " | source=" + sourceName
                + " | resolved=" + (resolvedTexture?.Name ?? "(null)")
                + " | chain=" + sourceChain);

            return new ModelViewerTextureItem
            {
                Key = NextKey("texture"),
                DisplayName = textureRef.Name,
                TextureRef = textureRef,
                ResolvedTexture = resolvedTexture,
                SourceYtd = sourceYtd,
                SourceDictionary = sourceDictionary,
                SourceName = sourceName,
                Status = status,
                FormatName = formatName,
                DimensionsText = dimensionsText,
                SourceChain = sourceChain,
                ParentChain = parentChain,
                RelationSummary = relationSummary,
                MemoryUsageBytes = memoryUsage,
                MipCount = mipCount,
                ResolvedFromParentChain = resolvedFromParentChain,
                OwnerDrawable = ownerDrawable
            };
        }

        private ResolvedTextureReference TryResolveTexture(TextureBase textureRef, DrawableBase ownerDrawable, uint modelHash, Archetype arch, ModelViewerSession session)
        {
            if (textureRef == null) return null;

            var embeddedTexture = ownerDrawable?.ShaderGroup?.TextureDictionary?.Lookup(textureRef.NameHash);
            if (embeddedTexture != null)
            {
                logInfo?.Invoke("Texture resolved embedded dictionary: " + FormatTextureRef(textureRef) + " -> " + (embeddedTexture.Name ?? "(unnamed)"));
                return new ResolvedTextureReference
                {
                    Texture = embeddedTexture,
                    SourceDictionary = ownerDrawable.ShaderGroup.TextureDictionary,
                    SourceName = "Embedded",
                    SourceChain = "Embedded texture dictionary",
                    ParentChain = "No parent chain",
                    RelationSummary = "Resolved from drawable embedded texture dictionary"
                };
            }

            if (ownerDrawable?.Owner is YptFile yptOwner)
            {
                var yptTexture = yptOwner.PtfxList?.TextureDictionary?.Lookup(textureRef.NameHash);
                if (yptTexture != null)
                {
                    logInfo?.Invoke("Texture resolved embedded particle: " + FormatTextureRef(textureRef) + " -> " + (yptTexture.Name ?? "(unnamed)"));
                    return new ResolvedTextureReference
                    {
                        Texture = yptTexture,
                        SourceDictionary = yptOwner.PtfxList.TextureDictionary,
                        SourceName = "Particle embedded",
                        SourceChain = "Embedded particle texture dictionary",
                        ParentChain = "No parent chain",
                        RelationSummary = "Embedded in particle effect"
                    };
                }
            }

            if (IsTextureOverridePlaceholder(textureRef))
            {
                logInfo?.Invoke("Texture resolve skipped placeholder: " + FormatTextureRef(textureRef));
                return null;
            }

            uint txdHash = 0;
            if (arch != null)
            {
                txdHash = arch.TextureDict.Hash;
            }
            if (txdHash == 0)
            {
                txdHash = modelHash;
            }

            var cacheKey = BuildExternalTextureResolveCacheKey(textureRef, txdHash, session);
            if (!string.IsNullOrEmpty(cacheKey) && externalTextureResolveCache.TryGetValue(cacheKey, out var cachedResolved))
            {
                logInfo?.Invoke("Texture resolve cached: " + FormatTextureRef(textureRef) + " | source=" + (cachedResolved?.SourceName ?? "(missing)"));
                return cachedResolved;
            }

            if (txdHash != 0 && gameFileCache != null)
            {
                var sourceYtd = gameFileCache.GetYtd(txdHash);
                logInfo?.Invoke("Texture resolve primary YTD: " + FormatTextureRef(textureRef) + " | txdHash=" + txdHash.ToString("X8") + " | ytd=" + GetTextureSourceName(sourceYtd, "(not found)"));
                if (EnsureLoaded(sourceYtd))
                {
                    var texture = sourceYtd.TextureDict?.Lookup(textureRef.NameHash);
                    if (texture != null)
                    {
                        logInfo?.Invoke("Texture resolved primary YTD: " + FormatTextureRef(textureRef) + " -> " + GetTextureSourceName(sourceYtd, "Primary shared YTD") + " / " + (texture.Name ?? "(unnamed)"));
                        return CacheExternalTextureResolve(cacheKey, new ResolvedTextureReference
                        {
                            Texture = texture,
                            SourceYtd = sourceYtd,
                            SourceDictionary = sourceYtd.TextureDict,
                            SourceName = GetTextureSourceName(sourceYtd, "Primary shared YTD"),
                            SourceChain = BuildSourceChainText(sourceYtd),
                            ParentChain = BuildParentChainText(sourceYtd),
                            RelationSummary = "Resolved from primary shared texture dictionary"
                        });
                    }
                }

                var parentResolved = TryResolveTextureFromParentChain(textureRef.NameHash, txdHash);
                if (parentResolved != null)
                {
                    logInfo?.Invoke("Texture resolved parent chain: " + FormatTextureRef(textureRef) + " -> " + parentResolved.SourceName);
                    return CacheExternalTextureResolve(cacheKey, parentResolved);
                }
            }

            if (ShouldSkipLocalFolderTextureScan(textureRef))
            {
                logInfo?.Invoke("Texture local folder skipped by type: " + FormatTextureRef(textureRef));
                return CacheExternalTextureResolve(cacheKey, null);
            }

            var rpfFolderResolved = TryResolveTextureFromRpfFolder(textureRef, session);
            if (rpfFolderResolved != null)
            {
                logInfo?.Invoke("Texture resolved RPF folder: " + FormatTextureRef(textureRef) + " -> " + rpfFolderResolved.SourceName);
                return CacheExternalTextureResolve(cacheKey, rpfFolderResolved);
            }

            var localFolderResolved = TryResolveTextureFromLocalFolder(textureRef, session);
            if (localFolderResolved != null)
            {
                logInfo?.Invoke("Texture resolved local folder: " + FormatTextureRef(textureRef) + " -> " + localFolderResolved.SourceName);
                return CacheExternalTextureResolve(cacheKey, localFolderResolved);
            }

            var fallbackYtd = gameFileCache?.TryGetTextureDictForTexture(textureRef.NameHash);
            logInfo?.Invoke("Texture resolve fallback lookup: " + FormatTextureRef(textureRef) + " | ytd=" + GetTextureSourceName(fallbackYtd, "(not found)"));
            if (EnsureLoaded(fallbackYtd))
            {
                var texture = fallbackYtd.TextureDict?.Lookup(textureRef.NameHash);
                if (texture != null)
                {
                    logInfo?.Invoke("Texture resolved fallback lookup: " + FormatTextureRef(textureRef) + " -> " + GetTextureSourceName(fallbackYtd, "Shared YTD") + " / " + (texture.Name ?? "(unnamed)"));
                    return CacheExternalTextureResolve(cacheKey, new ResolvedTextureReference
                    {
                        Texture = texture,
                        SourceYtd = fallbackYtd,
                        SourceDictionary = fallbackYtd.TextureDict,
                        SourceName = GetTextureSourceName(fallbackYtd, "Shared YTD"),
                        SourceChain = BuildSourceChainText(fallbackYtd),
                        ParentChain = BuildParentChainText(fallbackYtd),
                        RelationSummary = "Resolved from fallback texture dictionary lookup"
                    });
                }
            }

            return CacheExternalTextureResolve(cacheKey, null);
        }

        private ResolvedTextureReference CacheExternalTextureResolve(string cacheKey, ResolvedTextureReference resolved)
        {
            if (!string.IsNullOrEmpty(cacheKey))
            {
                externalTextureResolveCache[cacheKey] = resolved;
            }
            return resolved;
        }

        private static string BuildExternalTextureResolveCacheKey(TextureBase textureRef, uint txdHash, ModelViewerSession session)
        {
            if (textureRef == null) return null;
            var entry = session?.Entry;
            var entryPath = entry?.Path ?? entry?.NameLower ?? string.Empty;
            var folderPath = entry?.Parent?.Path ?? entry?.Parent?.Name ?? string.Empty;
            return textureRef.NameHash.ToString("X8")
                + "|name=" + (textureRef.Name ?? string.Empty).ToLowerInvariant()
                + "|txd=" + txdHash.ToString("X8")
                + "|entry=" + entryPath.ToLowerInvariant()
                + "|folder=" + folderPath.ToLowerInvariant();
        }

        private ResolvedTextureReference TryResolveTextureFromParentChain(uint textureHash, uint startingTxdHash)
        {
            if (gameFileCache == null || startingTxdHash == 0)
            {
                return null;
            }

            var currentHash = gameFileCache.TryGetParentYtdHash(startingTxdHash);
            while (currentHash != 0)
            {
                var ytd = gameFileCache.GetYtd(currentHash);
                logInfo?.Invoke("Texture resolve parent YTD: hash=" + currentHash.ToString("X8") + " | ytd=" + GetTextureSourceName(ytd, "(not found)"));
                if (EnsureLoaded(ytd))
                {
                    var texture = ytd.TextureDict?.Lookup(textureHash);
                    if (texture != null)
                    {
                        return new ResolvedTextureReference
                        {
                            Texture = texture,
                            SourceYtd = ytd,
                            SourceDictionary = ytd.TextureDict,
                            SourceName = GetTextureSourceName(ytd, "Parent YTD"),
                            SourceChain = BuildSourceChainText(ytd),
                            ParentChain = BuildParentChainText(ytd),
                            RelationSummary = "Resolved from parent texture dictionary chain",
                            ResolvedFromParentChain = true
                        };
                    }
                }

                currentHash = gameFileCache.TryGetParentYtdHash(currentHash);
            }

            return null;
        }

        public bool TryResolveExistingYtdDiffuse(ModelViewerSession session, ModelViewerExistingYtdCandidate candidate, out Texture texture, out string sourceLabel)
        {
            texture = null;
            sourceLabel = null;

            if (session == null || candidate == null)
            {
                return false;
            }

            logInfo?.Invoke("Existing YTD apply requested: " + (candidate.DisplayName ?? candidate.Identifier ?? "(unknown)") + " | variant=" + (candidate.VariantLabel ?? "(none)") + " | default=" + candidate.IsDefault.ToString());
            var ytd = LoadYtdFromCandidate(candidate, forceRpfValidation: true);
            if (!EnsureLoaded(ytd))
            {
                logInfo?.Invoke("Existing YTD load failed: " + (candidate.DisplayName ?? candidate.Identifier ?? "(unknown)"));
                return false;
            }

            texture = SelectPreferredTexture(session, ytd, candidate);
            if (texture == null)
            {
                logInfo?.Invoke("Existing YTD no usable diffuse: " + GetTextureSourceName(ytd, candidate.DisplayName ?? "Existing YTD"));
                return false;
            }

            sourceLabel = candidate.DisplayName + " / " + (texture.Name ?? "texture");
            logInfo?.Invoke("Existing YTD applied: " + GetTextureSourceName(ytd, candidate.DisplayName ?? "Existing YTD") + " | texture=" + (texture.Name ?? "(unnamed)") + " | size=" + texture.Width + "x" + texture.Height + " | format=" + texture.Format);
            return true;
        }

        private bool EnsureLoaded(YtdFile ytd)
        {
            if (ytd == null) return false;
            if (ytd.Loaded || ytd.TextureDict != null) return true;
            var entry = ytd.RpfFileEntry;
            if (entry?.File == null) return false;
            try
            {
                var data = entry.File.ExtractFile(entry);
                ytd.Load(data, entry);
                if (!ytd.Loaded && ytd.TextureDict != null)
                {
                    ytd.Loaded = true;
                }
                return ytd.Loaded || ytd.TextureDict != null;
            }
            catch (Exception ex)
            {
                logError?.Invoke("Texture dictionary load failed for " + (entry?.Name ?? "(unknown)") + ": " + ex.Message);
                return false;
            }
        }

        private void TrackExistingYtdCandidates(ModelViewerSession session)
        {
            session.ExistingYtdCandidates.Clear();

            var entry = session.Entry;
            var variantToken = ExtractVariantToken(entry?.Name);
            if (string.IsNullOrEmpty(variantToken))
            {
                return;
            }

            IEnumerable<ModelViewerExistingYtdCandidate> candidates = null;
            var parent = entry?.Parent;
            if (parent?.Files != null && parent.Files.Count > 0)
            {
                candidates = parent.Files
                    .Where(file => file != null && !ReferenceEquals(file, entry))
                    .Where(file => file.NameLower != null && file.NameLower.EndsWith(".ytd"))
                    .Select(file => BuildExistingYtdCandidate(file, variantToken, entry?.Name))
                    .Where(candidate => candidate != null);
            }
            else
            {
                var localFolderPath = GetLocalEntryFolderPath(entry);
                if (!string.IsNullOrEmpty(localFolderPath))
                {
                    var index = EnsureLocalFolderIndex(localFolderPath);
                    var currentPath = NormalizeLocalFilePath(entry?.Path);
                    candidates = index.YtdPaths
                        .Where(path => !string.Equals(path, currentPath, StringComparison.OrdinalIgnoreCase))
                        .Select(path => BuildExistingYtdCandidate(path, variantToken, entry?.Name))
                        .Where(candidate => candidate != null);
                }
            }

            if (candidates == null)
            {
                return;
            }

            var candidateList = candidates
                .GroupBy(candidate => candidate.Identifier ?? candidate.DisplayName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();

            var preferredTextureNames = GetPreferredExistingYtdTextureNames(session);
            var exactDefault = candidateList
                .FirstOrDefault(candidate => CandidateMatchesPreferredTextureName(candidate, preferredTextureNames));

            var fallbackDefault = exactDefault ?? candidateList
                .Where(candidate => candidate.VariantLetterIndex >= 0 && candidate.VariantLetterIndex <= 25)
                .OrderBy(candidate => candidate.VariantLetterIndex)
                .ThenBy(candidate => candidate.DisplayName, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            if (fallbackDefault == null && candidateList.Count > 0)
            {
                fallbackDefault = candidateList
                    .OrderBy(candidate => candidate.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
            }

            foreach (var candidate in candidateList)
            {
                candidate.IsDefault = ReferenceEquals(candidate, fallbackDefault);
            }

            session.ExistingYtdCandidates.AddRange(candidateList
                .OrderByDescending(candidate => candidate.IsDefault)
                .ThenBy(candidate => candidate.VariantLetterIndex < 0 ? int.MaxValue : candidate.VariantLetterIndex)
                .ThenBy(candidate => candidate.DisplayName, StringComparer.OrdinalIgnoreCase));

            logInfo?.Invoke("Existing YTD candidates for " + (entry?.Name ?? session.FileName ?? "(unknown)") + ": "
                + string.Join(", ", session.ExistingYtdCandidates.Select(candidate =>
                    (candidate.DisplayName ?? "(unnamed)") + "[" + (candidate.VariantLabel ?? "-") + (candidate.IsDefault ? ", default" : string.Empty) + "]")));
        }

        private void TrackTextureSet(ModelViewerSession session, DrawableBase drawable, string label)
        {
            var dictionary = drawable?.ShaderGroup?.TextureDictionary;
            if (dictionary == null) return;
            if (session.TextureSets.Any(t => ReferenceEquals(t.TextureDictionary, dictionary))) return;

            session.TextureSets.Add(new ModelViewerTextureSet
            {
                DisplayName = label + " textures",
                TextureDictionary = dictionary,
                OwnerDrawable = drawable,
                OwnerFile = drawable?.Owner as GameFile,
                YtdFile = new YtdFile
                {
                    Name = session.FileName + ".embedded.ytd",
                    TextureDict = dictionary,
                    Loaded = true
                }
            });
        }

        private Archetype TryGetArchetype(uint hash)
        {
            if (hash == 0 || gameFileCache == null) return null;
            return gameFileCache.GetArchetype(hash);
        }

        private static string GetDocumentDisplayName(GameFile file, string fallback)
        {
            var name = file?.Name ?? file?.RpfFileEntry?.Name ?? fallback;
            if (string.IsNullOrWhiteSpace(name))
            {
                return fallback;
            }

            return System.IO.Path.GetFileNameWithoutExtension(name.Trim());
        }

        private static ModelViewerExistingYtdCandidate BuildExistingYtdCandidate(RpfFileEntry entry, string variantToken, string modelName = null)
        {
            var parts = GetNameParts(entry?.Name);
            if (parts == null || parts.Length == 0)
            {
                return null;
            }

            if (!IsMatchingTextureFamily(parts, GetNameParts(modelName), variantToken))
            {
                return null;
            }

            var tokenIndex = Array.FindIndex(parts, part => string.Equals(part, variantToken, StringComparison.OrdinalIgnoreCase));
            if (tokenIndex < 0)
            {
                return null;
            }

            var variantSuffix = ((tokenIndex + 1) < parts.Length) ? parts[tokenIndex + 1] : null;
            var hasLetterSuffix = !string.IsNullOrEmpty(variantSuffix) && variantSuffix.Length == 1 && char.IsLetter(variantSuffix[0]);
            var letterIndex = hasLetterSuffix ? (char.ToLowerInvariant(variantSuffix[0]) - 'a') : -1;
            return new ModelViewerExistingYtdCandidate
            {
                DisplayName = entry.Name ?? entry.NameLower ?? "Existing YTD",
                VariantToken = variantToken,
                VariantLabel = hasLetterSuffix ? (variantToken + "_" + variantSuffix.ToLowerInvariant()) : variantToken,
                VariantLetterIndex = letterIndex,
                Entry = entry
            };
        }

        private static ModelViewerExistingYtdCandidate BuildExistingYtdCandidate(string filePath, string variantToken, string modelName = null)
        {
            var fileName = Path.GetFileName(filePath);
            var parts = GetNameParts(fileName);
            if (parts == null || parts.Length == 0)
            {
                return null;
            }

            if (!IsMatchingTextureFamily(parts, GetNameParts(modelName), variantToken))
            {
                return null;
            }

            var tokenIndex = Array.FindIndex(parts, part => string.Equals(part, variantToken, StringComparison.OrdinalIgnoreCase));
            if (tokenIndex < 0)
            {
                return null;
            }

            var variantSuffix = ((tokenIndex + 1) < parts.Length) ? parts[tokenIndex + 1] : null;
            var hasLetterSuffix = !string.IsNullOrEmpty(variantSuffix) && variantSuffix.Length == 1 && char.IsLetter(variantSuffix[0]);
            var letterIndex = hasLetterSuffix ? (char.ToLowerInvariant(variantSuffix[0]) - 'a') : -1;
            return new ModelViewerExistingYtdCandidate
            {
                DisplayName = fileName ?? "Existing YTD",
                VariantToken = variantToken,
                VariantLabel = hasLetterSuffix ? (variantToken + "_" + variantSuffix.ToLowerInvariant()) : variantToken,
                VariantLetterIndex = letterIndex,
                FilePath = filePath
            };
        }

        private static string ExtractVariantToken(string name)
        {
            var parts = GetNameParts(name);
            if (parts == null) return null;

            for (int i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                if (part.Length == 3 && part.All(char.IsDigit))
                {
                    return part;
                }
            }

            return null;
        }

        private static string[] GetNameParts(string name)
        {
            var filename = Path.GetFileNameWithoutExtension(name ?? string.Empty);
            if (string.IsNullOrWhiteSpace(filename))
            {
                return null;
            }

            return filename
                .Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Trim())
                .Where(part => !string.IsNullOrEmpty(part))
                .ToArray();
        }

        private static bool IsMatchingTextureFamily(string[] candidateParts, string[] modelParts, string variantToken)
        {
            if (candidateParts == null || candidateParts.Length == 0)
            {
                return false;
            }

            if (modelParts == null || modelParts.Length == 0 || string.IsNullOrWhiteSpace(variantToken))
            {
                return true;
            }

            var modelTokenIndex = Array.FindIndex(modelParts, part => string.Equals(part, variantToken, StringComparison.OrdinalIgnoreCase));
            if (modelTokenIndex <= 0)
            {
                return true;
            }

            var candidateTokenIndex = Array.FindIndex(candidateParts, part => string.Equals(part, variantToken, StringComparison.OrdinalIgnoreCase));
            if (candidateTokenIndex <= 0)
            {
                return false;
            }

            for (int i = 0; i < modelTokenIndex; i++)
            {
                if (i >= candidateTokenIndex)
                {
                    return false;
                }

                if (!string.Equals(candidateParts[i], modelParts[i], StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        private static List<string> GetPreferredExistingYtdTextureNames(ModelViewerSession session)
        {
            return session?.Textures?
                .Select(texture => texture.DisplayName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Where(IsDiffuseLikeName)
                .Where(name => !IsTextureOverridePlaceholderName(name))
                .Select(name => Path.GetFileNameWithoutExtension(name.Trim()))
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList() ?? new List<string>();
        }

        private static bool CandidateMatchesPreferredTextureName(ModelViewerExistingYtdCandidate candidate, IEnumerable<string> preferredTextureNames)
        {
            if (candidate == null || preferredTextureNames == null)
            {
                return false;
            }

            var candidateName = Path.GetFileNameWithoutExtension(candidate.DisplayName ?? candidate.Identifier ?? string.Empty);
            if (string.IsNullOrWhiteSpace(candidateName))
            {
                return false;
            }

            return preferredTextureNames.Any(name => string.Equals(name, candidateName, StringComparison.OrdinalIgnoreCase));
        }

        private static string ResolveDrawableLabel(uint hash, Archetype archetype, string fallback)
        {
            string[] candidates = new[]
            {
                archetype?.AssetName,
                archetype?.Name,
                JenkIndex.TryGetString(hash),
                fallback,
                hash.ToString()
            };

            foreach (var candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                string trimmed = candidate.Trim();
                if (IsNumericOnly(trimmed)) continue;
                return trimmed;
            }

            return hash.ToString();
        }

        private static Texture SelectPreferredTexture(ModelViewerSession session, YtdFile ytd, ModelViewerExistingYtdCandidate candidate)
        {
            var textures = GetTextures(ytd).ToArray();
            if (textures == null || textures.Length == 0)
            {
                return null;
            }

            var explicitCandidateTexture = SelectExplicitCandidateTexture(textures, candidate);
            if (explicitCandidateTexture != null) return explicitCandidateTexture;

            var preferredNames = session?.Textures?
                .Select(texture => texture.DisplayName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList() ?? new List<string>();

            var diffusePreferredNames = preferredNames
                .Where(IsDiffuseLikeName)
                .ToList();

            foreach (var name in diffusePreferredNames)
            {
                var match = textures.FirstOrDefault(texture => string.Equals(texture.Name, name, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;
            }

            var normalizedPreferredNames = preferredNames
                .Select(NormalizeTextureVariantName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var normalizedName in normalizedPreferredNames)
            {
                var match = textures.FirstOrDefault(texture =>
                    string.Equals(NormalizeTextureVariantName(texture.Name), normalizedName, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;
            }

            if (!string.IsNullOrWhiteSpace(candidate?.VariantToken))
            {
                var variantTexture = textures.FirstOrDefault(texture =>
                {
                    var normalized = NormalizeTextureVariantName(texture.Name);
                    return !string.IsNullOrWhiteSpace(normalized)
                        && normalized.Contains("_" + candidate.VariantToken + "_")
                        && IsDiffuseLikeName(texture.Name);
                });
                if (variantTexture != null) return variantTexture;
            }

            var diffuseTexture = textures.FirstOrDefault(texture => IsDiffuseLikeName(texture.Name));
            if (diffuseTexture != null) return diffuseTexture;

            foreach (var name in preferredNames)
            {
                var match = textures.FirstOrDefault(texture => string.Equals(texture.Name, name, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;
            }

            return textures[0];
        }

        private static Texture SelectExplicitCandidateTexture(Texture[] textures, ModelViewerExistingYtdCandidate candidate)
        {
            if (textures == null || textures.Length == 0 || candidate == null)
            {
                return null;
            }

            var candidateNames = GetCandidateTextureNames(candidate)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var candidateName in candidateNames)
            {
                var match = textures.FirstOrDefault(texture =>
                    string.Equals(CleanTextureVariantName(texture.Name), candidateName, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;
            }

            var candidateKeys = candidateNames
                .Select(TryParseDiffTextureVariantKey)
                .Where(key => key != null)
                .ToList();

            foreach (var candidateKey in candidateKeys)
            {
                var match = textures.FirstOrDefault(texture =>
                    IsDiffuseLikeName(texture.Name) &&
                    DiffTextureVariantKeysEqual(TryParseDiffTextureVariantKey(texture.Name), candidateKey));
                if (match != null) return match;
            }

            var explicitVariant = GetExplicitCandidateVariant(candidate);
            if (!string.IsNullOrWhiteSpace(explicitVariant))
            {
                var match = textures.FirstOrDefault(texture =>
                    IsDiffuseLikeName(texture.Name) &&
                    DiffTextureVariantMatches(texture.Name, explicitVariant));
                if (match != null) return match;
            }

            return null;
        }

        private static IEnumerable<string> GetCandidateTextureNames(ModelViewerExistingYtdCandidate candidate)
        {
            if (candidate == null)
            {
                yield break;
            }

            var names = new[]
            {
                candidate.DisplayName,
                candidate.Identifier,
                candidate.Entry?.Name,
                candidate.FilePath
            };

            foreach (var name in names)
            {
                var cleaned = CleanTextureVariantName(name);
                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    yield return cleaned;
                }
            }
        }

        private static string CleanTextureVariantName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            var value = Path.GetFileNameWithoutExtension(name.Trim());
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            var caretIndex = value.LastIndexOf('^');
            if (caretIndex >= 0 && caretIndex < value.Length - 1)
            {
                value = value.Substring(caretIndex + 1);
            }

            return value.Trim().ToLowerInvariant();
        }

        private static DiffTextureVariantKey TryParseDiffTextureVariantKey(string name)
        {
            var cleaned = CleanTextureVariantName(name);
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                return null;
            }

            var parts = cleaned
                .Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Trim().ToLowerInvariant())
                .Where(part => !string.IsNullOrWhiteSpace(part))
                .ToArray();

            for (var i = 0; i < parts.Length - 2; i++)
            {
                if (!string.Equals(parts[i], "diff", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(parts[i], "diffuse", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var id = parts[i + 1];
                var variant = parts[i + 2];
                if (!IsThreeDigitToken(id) || string.IsNullOrWhiteSpace(variant))
                {
                    continue;
                }

                return new DiffTextureVariantKey
                {
                    Family = string.Join("_", parts.Take(i)),
                    Id = id,
                    Variant = variant
                };
            }

            return null;
        }

        private static bool DiffTextureVariantKeysEqual(DiffTextureVariantKey left, DiffTextureVariantKey right)
        {
            if (left == null || right == null)
            {
                return false;
            }

            return string.Equals(left.Id, right.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(left.Variant, right.Variant, StringComparison.OrdinalIgnoreCase) &&
                TextureFamiliesEqual(left.Family, right.Family);
        }

        private static bool TextureFamiliesEqual(string left, string right)
        {
            if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            {
                return false;
            }

            return left.EndsWith("_" + right, StringComparison.OrdinalIgnoreCase) ||
                right.EndsWith("_" + left, StringComparison.OrdinalIgnoreCase);
        }

        private static string GetExplicitCandidateVariant(ModelViewerExistingYtdCandidate candidate)
        {
            var tokens = new[]
            {
                candidate?.VariantLabel,
                candidate?.VariantToken
            };

            foreach (var token in tokens)
            {
                var variant = ExtractExplicitVariantToken(token);
                if (!string.IsNullOrWhiteSpace(variant))
                {
                    return variant;
                }
            }

            return null;
        }

        private static string ExtractExplicitVariantToken(string token)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                return null;
            }

            var parts = token
                .Trim()
                .ToLowerInvariant()
                .Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length == 1)
            {
                return IsThreeDigitToken(parts[0]) ? null : parts[0];
            }

            for (var i = 0; i < parts.Length - 1; i++)
            {
                if (IsThreeDigitToken(parts[i]) && !string.IsNullOrWhiteSpace(parts[i + 1]))
                {
                    return parts[i + 1];
                }
            }

            return null;
        }

        private static bool DiffTextureVariantMatches(string textureName, string variant)
        {
            var key = TryParseDiffTextureVariantKey(textureName);
            return key != null && string.Equals(key.Variant, variant, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsThreeDigitToken(string token)
        {
            return !string.IsNullOrWhiteSpace(token) &&
                token.Length == 3 &&
                token.All(char.IsDigit);
        }

        private static IEnumerable<Texture> GetTextures(YtdFile ytd)
        {
            var dataItems = ytd?.TextureDict?.Textures?.data_items;
            if (dataItems != null)
            {
                foreach (var texture in dataItems)
                {
                    if (texture != null)
                    {
                        yield return texture;
                    }
                }
                yield break;
            }

            var textures = ytd?.TextureDict?.Textures;
            var count = textures?.Count ?? 0;
            for (int i = 0; i < count; i++)
            {
                var texture = textures[i];
                if (texture != null)
                {
                    yield return texture;
                }
            }
        }

        private static string NormalizeTextureVariantName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            var parts = name
                .Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Trim().ToLowerInvariant())
                .Where(part => !string.IsNullOrEmpty(part))
                .ToList();
            if (parts.Count == 0)
            {
                return null;
            }

            for (int i = 0; i < (parts.Count - 1); i++)
            {
                if (parts[i].Length == 3 && parts[i].All(char.IsDigit))
                {
                    var next = parts[i + 1];
                    if (next.Length == 1 && char.IsLetter(next[0]))
                    {
                        parts.RemoveAt(i + 1);
                        break;
                    }
                }
            }

            return "_" + string.Join("_", parts) + "_";
        }

        private static bool IsDiffuseLikeName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            var lower = name.ToLowerInvariant();
            return lower.Contains("diff") || lower.Contains("diffuse") || lower.EndsWith("_d") || lower.EndsWith("_a");
        }

        private static bool IsNumericOnly(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                if (!char.IsDigit(value[i]))
                {
                    return false;
                }
            }
            return value.Length > 0;
        }

        private string NextKey(string prefix)
        {
            nextKeyId++;
            return prefix + ":" + nextKeyId.ToString();
        }

        private string BuildSourceChainText(YtdFile ytd)
        {
            if (ytd == null)
            {
                return "Unavailable";
            }

            var parts = new List<string>();
            var current = ytd;
            while (current != null)
            {
                parts.Add(GetTextureSourceName(current, current.Name ?? current.RpfFileEntry?.Name ?? "YTD"));
                current = gameFileCache?.TryGetParentYtd(current.Key.Hash);
            }

            return string.Join(" -> ", parts.Distinct(StringComparer.OrdinalIgnoreCase));
        }

        private string BuildParentChainText(YtdFile ytd)
        {
            if (ytd == null || gameFileCache == null)
            {
                return "No parent chain";
            }

            var parts = new List<string>();
            var parent = gameFileCache.TryGetParentYtd(ytd.Key.Hash);
            while (parent != null)
            {
                parts.Add(GetTextureSourceName(parent, parent.Name ?? parent.RpfFileEntry?.Name ?? "YTD"));
                parent = gameFileCache.TryGetParentYtd(parent.Key.Hash);
            }

            return parts.Count > 0 ? string.Join(" -> ", parts.Distinct(StringComparer.OrdinalIgnoreCase)) : "No parent chain";
        }

        private static string GetTextureSourceName(YtdFile ytd, string fallback)
        {
            return ytd?.Name ?? ytd?.RpfFileEntry?.Name ?? fallback;
        }

        private static bool IsTextureOverridePlaceholder(TextureBase textureRef)
        {
            return IsTextureOverridePlaceholderName(textureRef?.Name);
        }

        private static bool IsTextureOverridePlaceholderName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;

            return name.Equals("givemechecker", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Base_color", StringComparison.OrdinalIgnoreCase)
                || name.Equals("base_color", StringComparison.OrdinalIgnoreCase)
                || name.IndexOf("checker", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool ShouldSkipLocalFolderTextureScan(TextureBase textureRef)
        {
            var name = textureRef?.Name;
            if (string.IsNullOrWhiteSpace(name)) return false;

            return name.IndexOf("_normal", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("normal_", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("_spec", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("spec_", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private ResolvedTextureReference TryResolveTextureFromRpfFolder(TextureBase textureRef, ModelViewerSession session)
        {
            var folder = session?.Entry?.Parent;
            if (textureRef == null || folder?.Files == null)
            {
                return null;
            }

            var index = EnsureRpfFolderTextureIndex(folder, session.Entry);
            if (index.YtdEntries.Count == 0)
            {
                logInfo?.Invoke("Texture RPF folder scan: no YTD entries | folder=" + (folder.Path ?? "(unknown)"));
                return null;
            }

            RpfFileEntry cachedEntry = null;
            if (index.TextureEntryByHash.TryGetValue(textureRef.NameHash, out cachedEntry))
            {
                var cachedYtd = LoadRpfFolderYtd(index, cachedEntry);
                if (EnsureLoaded(cachedYtd))
                {
                    var cachedTexture = cachedYtd.TextureDict?.Lookup(textureRef.NameHash);
                    if (cachedTexture != null)
                    {
                        logInfo?.Invoke("Texture RPF folder cached: " + FormatTextureRef(textureRef) + " | ytd=" + cachedEntry.Name);
                        return BuildRpfFolderResolvedTexture(cachedTexture, cachedYtd, cachedEntry);
                    }
                }

                index.TextureEntryByHash.Remove(textureRef.NameHash);
            }

            if (index.MissingTextureHashes.Contains(textureRef.NameHash))
            {
                logInfo?.Invoke("Texture RPF folder cached miss: " + FormatTextureRef(textureRef));
                return null;
            }

            // Fast path: the texture almost always lives in a YTD named after it
            // (accs_diff_011_a_uni -> accs_diff_011_a_uni.ytd). Try that single YTD before falling back
            // to loading and scanning every YTD in the folder, which is what made big variant folders slow.
            var textureName = textureRef.Name;
            if (!string.IsNullOrWhiteSpace(textureName) &&
                index.YtdEntryByNameKey.TryGetValue(textureName, out var namedEntry))
            {
                var namedYtd = LoadRpfFolderYtd(index, namedEntry);
                if (EnsureLoaded(namedYtd))
                {
                    var namedTexture = namedYtd.TextureDict?.Lookup(textureRef.NameHash);
                    if (namedTexture != null)
                    {
                        index.TextureEntryByHash[textureRef.NameHash] = namedEntry;
                        index.MissingTextureHashes.Remove(textureRef.NameHash);
                        logInfo?.Invoke("Texture RPF folder name-match: " + FormatTextureRef(textureRef) + " | ytd=" + namedEntry.Name);
                        return BuildRpfFolderResolvedTexture(namedTexture, namedYtd, namedEntry);
                    }
                }
            }

            var variantToken = ExtractVariantToken(session.Entry?.Name);
            var preferredEntries = new List<RpfFileEntry>();
            if (!string.IsNullOrWhiteSpace(variantToken))
            {
                preferredEntries.AddRange(index.YtdEntries.Where(entry => BuildExistingYtdCandidate(entry, variantToken, session.Entry?.Name) != null));
            }

            if (preferredEntries.Count == 0)
            {
                preferredEntries.AddRange(index.YtdEntries);
            }
            else
            {
                preferredEntries.AddRange(index.YtdEntries.Where(entry => !preferredEntries.Contains(entry)));
            }

            foreach (var ytdEntry in preferredEntries)
            {
                logInfo?.Invoke("Texture RPF folder try: " + FormatTextureRef(textureRef) + " | ytd=" + ytdEntry.Name);
                var ytd = LoadRpfFolderYtd(index, ytdEntry);
                if (!EnsureLoaded(ytd))
                {
                    logInfo?.Invoke("Texture RPF folder load failed: " + ytdEntry.Name);
                    continue;
                }

                var texture = ytd.TextureDict?.Lookup(textureRef.NameHash);
                if (texture == null)
                {
                    continue;
                }

                index.TextureEntryByHash[textureRef.NameHash] = ytdEntry;
                index.MissingTextureHashes.Remove(textureRef.NameHash);
                return BuildRpfFolderResolvedTexture(texture, ytd, ytdEntry);
            }

            index.MissingTextureHashes.Add(textureRef.NameHash);
            logInfo?.Invoke("Texture RPF folder miss: " + FormatTextureRef(textureRef) + " | scanned=" + preferredEntries.Count.ToString() + " ytd");
            return null;
        }

        private RpfFolderTextureIndex EnsureRpfFolderTextureIndex(RpfDirectoryEntry folder, RpfFileEntry currentEntry, bool forceValidation = false)
        {
            var currentEntryName = currentEntry?.NameLower ?? string.Empty;
            var excludeCurrentEntry = currentEntryName.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase);
            var archive = folder?.File;
            var physicalPath = archive?.GetPhysicalFilePath();
            var cacheKey = string.IsNullOrWhiteSpace(physicalPath)
                ? null
                : physicalPath.ToLowerInvariant()
                    + "|archive=" + (archive.Path ?? archive.Name ?? string.Empty).ToLowerInvariant()
                    + "|start=" + archive.StartPos.ToString()
                    + "|folder=" + (folder.Path ?? folder.Name ?? string.Empty).ToLowerInvariant()
                    + "|exclude=" + (excludeCurrentEntry ? currentEntryName : string.Empty);

            if (forceValidation && !string.IsNullOrEmpty(cacheKey))
            {
                validatedRpfFolderTextureIndexes.Remove(cacheKey);
            }

            RpfFolderTextureIndex cached = null;
            if (!string.IsNullOrEmpty(cacheKey) && rpfFolderTextureIndexes.TryGetValue(cacheKey, out cached))
            {
                if (validatedRpfFolderTextureIndexes.Contains(cacheKey) && ReferenceEquals(cached.Folder, folder))
                {
                    cached.LastUseSequence = ++rpfFolderUseSequence;
                    return cached;
                }
            }

            var signatureAvailable = TryBuildRpfFolderSignature(folder, out var signature);
            if (cached != null)
            {

                if (signatureAvailable && ReferenceEquals(cached.Folder, folder) && cached.Signature == signature)
                {
                    cached.LastUseSequence = ++rpfFolderUseSequence;
                    validatedRpfFolderTextureIndexes.Add(cacheKey);
                    return cached;
                }

                rpfFolderTextureIndexes.Remove(cacheKey);
            }

            var index = new RpfFolderTextureIndex
            {
                Folder = folder,
                Signature = signature,
                LastUseSequence = ++rpfFolderUseSequence
            };

            index.YtdEntries.AddRange((folder?.Files ?? Enumerable.Empty<RpfFileEntry>())
                .Where(entry => entry != null && !ReferenceEquals(entry, currentEntry))
                .Where(entry => entry.NameLower != null && entry.NameLower.EndsWith(".ytd"))
                .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase));

            foreach (var entry in index.YtdEntries)
            {
                var nameLower = entry.NameLower;
                var nameKey = nameLower.Substring(0, nameLower.Length - 4); // strip ".ytd"
                if (nameKey.Length > 0)
                {
                    index.YtdEntryByNameKey[nameKey] = entry;
                }
            }

            if (!string.IsNullOrEmpty(cacheKey))
            {
                rpfFolderTextureIndexes[cacheKey] = index;
                validatedRpfFolderTextureIndexes.Add(cacheKey);
                TrimFolderCaches();
            }
            return index;
        }

        private static bool TryBuildRpfFolderSignature(RpfDirectoryEntry folder, out ulong signature)
        {
            signature = 14695981039346656037UL;
            var archive = folder?.File;
            var physicalPath = archive?.GetPhysicalFilePath();
            if (archive == null || string.IsNullOrWhiteSpace(physicalPath))
            {
                return false;
            }

            try
            {
                var physicalFile = new FileInfo(physicalPath);
                if (!physicalFile.Exists)
                {
                    return false;
                }

                MixSignature(ref signature, physicalFile.Length);
                MixSignature(ref signature, physicalFile.LastWriteTimeUtc.Ticks);
                MixSignature(ref signature, archive.StartPos);
                MixSignature(ref signature, archive.FileSize);

                foreach (var entry in (folder.Files ?? Enumerable.Empty<RpfFileEntry>())
                    .Where(item => item?.NameLower != null && item.NameLower.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(item => item.NameLower, StringComparer.OrdinalIgnoreCase))
                {
                    MixSignature(ref signature, entry.NameLower);
                    MixSignature(ref signature, entry.FileOffset);
                    MixSignature(ref signature, entry.FileSize);
                    MixSignature(ref signature, entry.H1);
                    MixSignature(ref signature, entry.H2);
                    if (entry is RpfResourceFileEntry resourceEntry)
                    {
                        MixSignature(ref signature, resourceEntry.SystemFlags.Value);
                        MixSignature(ref signature, resourceEntry.GraphicsFlags.Value);
                    }
                    else if (entry is RpfBinaryFileEntry binaryEntry)
                    {
                        MixSignature(ref signature, binaryEntry.FileUncompressedSize);
                        MixSignature(ref signature, binaryEntry.EncryptionType);
                    }
                }

                return true;
            }
            catch
            {
                // An unreadable physical stamp is not grounds for serving potentially stale textures.
                return false;
            }
        }

        private static void MixSignature(ref ulong signature, string value)
        {
            if (value == null)
            {
                MixSignature(ref signature, 0L);
                return;
            }

            for (var i = 0; i < value.Length; i++)
            {
                signature ^= value[i];
                signature *= 1099511628211UL;
            }
            signature ^= 0xFF;
            signature *= 1099511628211UL;
        }

        private static void MixSignature(ref ulong signature, long value)
        {
            unchecked
            {
                for (var i = 0; i < sizeof(long); i++)
                {
                    signature ^= (byte)(value >> (i * 8));
                    signature *= 1099511628211UL;
                }
            }
        }

        private static void MixSignature(ref ulong signature, uint value)
        {
            MixSignature(ref signature, (long)value);
        }

        private YtdFile LoadRpfFolderYtd(RpfFolderTextureIndex index, RpfFileEntry entry)
        {
            if (index == null || entry == null)
            {
                return null;
            }

            if (index.LoadedYtds.TryGetValue(entry, out var cached))
            {
                index.LoadedYtdUseSequence[entry] = ++rpfFolderUseSequence;
                return cached;
            }

            try
            {
                var ytd = new YtdFile(entry);
                if (EnsureLoaded(ytd))
                {
                    index.LoadedYtds[entry] = ytd;
                    index.LoadedYtdUseSequence[entry] = ++rpfFolderUseSequence;
                    return ytd;
                }
            }
            catch (Exception ex)
            {
                logError?.Invoke("RPF folder texture load failed for " + (entry.Name ?? "(unknown)") + ": " + ex.Message);
            }

            return null;
        }

        private static ResolvedTextureReference BuildRpfFolderResolvedTexture(Texture texture, YtdFile ytd, RpfFileEntry entry)
        {
            var sourceName = entry?.Name ?? ytd?.Name ?? "RPF folder YTD";
            return new ResolvedTextureReference
            {
                Texture = texture,
                SourceYtd = ytd,
                SourceDictionary = ytd?.TextureDict,
                SourceName = sourceName,
                SourceChain = "RPF folder YTD -> " + sourceName,
                ParentChain = "No parent chain",
                RelationSummary = "Resolved from sibling YTD in the same RPF folder"
            };
        }

        private ResolvedTextureReference TryResolveTextureFromLocalFolder(TextureBase textureRef, ModelViewerSession session)
        {
            if (textureRef == null || session?.Entry == null)
            {
                return null;
            }

            var localFolderPath = GetLocalEntryFolderPath(session.Entry);
            if (string.IsNullOrEmpty(localFolderPath))
            {
                return null;
            }

            var index = EnsureLocalFolderIndex(localFolderPath);
            if (index.YtdPaths.Count == 0)
            {
                logInfo?.Invoke("Texture local folder scan: no YTD files | folder=" + localFolderPath);
                return null;
            }

            // Fast path for the normal textureName.ytd convention. The full
            // automatic YTD fallback remains below for every other texture.
            string directPath = null;
            if (!string.IsNullOrWhiteSpace(textureRef.Name))
            {
                lock (localFolderIndexSync)
                {
                    index.YtdPathByNameKey.TryGetValue(textureRef.Name, out directPath);
                }
            }
            if (!string.IsNullOrEmpty(directPath))
            {
                var directYtd = LoadLocalYtd(index, directPath);
                if (EnsureLoaded(directYtd))
                {
                    var directTexture = directYtd.TextureDict?.Lookup(textureRef.NameHash);
                    if (directTexture != null)
                    {
                        lock (localFolderIndexSync)
                        {
                            index.TexturePathByHash[textureRef.NameHash] = directPath;
                            index.MissingTextureHashes.Remove(textureRef.NameHash);
                        }
                        logInfo?.Invoke("Texture local folder name-match: " + FormatTextureRef(textureRef) + " | ytd=" + Path.GetFileName(directPath));
                        return new ResolvedTextureReference
                        {
                            Texture = directTexture,
                            SourceYtd = directYtd,
                            SourceDictionary = directYtd.TextureDict,
                            SourceName = Path.GetFileName(directPath),
                            SourceChain = "Local folder YTD -> " + Path.GetFileName(directPath),
                            ParentChain = "No parent chain",
                            RelationSummary = "Resolved from local folder texture name match"
                        };
                    }
                }
            }

            var variantToken = ExtractVariantToken(session.Entry.Name);
            var preferredPaths = new List<string>();
            if (!string.IsNullOrWhiteSpace(variantToken))
            {
                preferredPaths.AddRange(index.YtdPaths.Where(path => BuildExistingYtdCandidate(path, variantToken, session.Entry?.Name) != null));
            }

            var scanPaths = new List<string>();
            var restrictedToModelFamily = preferredPaths.Count > 0;
            if (restrictedToModelFamily)
            {
                scanPaths.AddRange(preferredPaths);
            }
            else
            {
                scanPaths.AddRange(index.YtdPaths);
            }

            string cachedPath = null;
            lock (localFolderIndexSync)
            {
                index.TexturePathByHash.TryGetValue(textureRef.NameHash, out cachedPath);
                if (!restrictedToModelFamily && index.StampsValid && index.MissingTextureHashes.Contains(textureRef.NameHash))
                {
                    logInfo?.Invoke("Texture local folder cached miss: " + FormatTextureRef(textureRef));
                    return null;
                }
            }

            if (!string.IsNullOrEmpty(cachedPath) && scanPaths.Contains(cachedPath, StringComparer.OrdinalIgnoreCase))
            {
                var cachedYtd = LoadLocalYtd(index, cachedPath);
                if (EnsureLoaded(cachedYtd))
                {
                    var cachedTexture = cachedYtd.TextureDict?.Lookup(textureRef.NameHash);
                    if (cachedTexture != null)
                    {
                        logInfo?.Invoke("Texture local folder cached: " + FormatTextureRef(textureRef) + " | ytd=" + Path.GetFileName(cachedPath));
                        return new ResolvedTextureReference
                        {
                            Texture = cachedTexture,
                            SourceYtd = cachedYtd,
                            SourceDictionary = cachedYtd.TextureDict,
                            SourceName = Path.GetFileName(cachedPath),
                            SourceChain = "Local folder YTD -> " + Path.GetFileName(cachedPath),
                            ParentChain = "No parent chain",
                            RelationSummary = "Resolved from local folder texture scan"
                        };
                    }
                }

                lock (localFolderIndexSync)
                {
                    index.TexturePathByHash.Remove(textureRef.NameHash);
                }
            }
            else if (!string.IsNullOrEmpty(cachedPath) && restrictedToModelFamily)
            {
                logInfo?.Invoke("Texture local folder cache ignored outside model family: " + FormatTextureRef(textureRef) + " | cachedYtd=" + Path.GetFileName(cachedPath));
            }

            foreach (var ytdPath in scanPaths)
            {
                logInfo?.Invoke("Texture local folder try: " + FormatTextureRef(textureRef) + " | ytd=" + Path.GetFileName(ytdPath));
                var ytd = LoadLocalYtd(index, ytdPath);
                if (!EnsureLoaded(ytd))
                {
                    logInfo?.Invoke("Texture local folder load failed: " + Path.GetFileName(ytdPath));
                    continue;
                }

                var texture = ytd.TextureDict?.Lookup(textureRef.NameHash);
                if (texture == null)
                {
                    continue;
                }

                lock (localFolderIndexSync)
                {
                    index.TexturePathByHash[textureRef.NameHash] = ytdPath;
                    index.MissingTextureHashes.Remove(textureRef.NameHash);
                }

                return new ResolvedTextureReference
                {
                    Texture = texture,
                    SourceYtd = ytd,
                    SourceDictionary = ytd.TextureDict,
                    SourceName = Path.GetFileName(ytdPath),
                    SourceChain = "Local folder YTD -> " + Path.GetFileName(ytdPath),
                    ParentChain = "No parent chain",
                    RelationSummary = "Resolved from local folder texture scan"
                };
            }

            lock (localFolderIndexSync)
            {
                if (!restrictedToModelFamily && index.StampsValid)
                {
                    index.MissingTextureHashes.Add(textureRef.NameHash);
                }
            }
            logInfo?.Invoke("Texture local folder miss: " + FormatTextureRef(textureRef) + " | scanned=" + scanPaths.Count.ToString() + " ytd" + (restrictedToModelFamily ? " | restricted=model family" : string.Empty));
            return null;
        }

        private static string FormatTextureRef(TextureBase textureRef)
        {
            if (textureRef == null) return "(null texture)";
            var name = string.IsNullOrWhiteSpace(textureRef.Name) ? "(unnamed)" : textureRef.Name;
            return name + " [" + textureRef.NameHash.ToString("X8") + "]";
        }

        private YtdFile LoadYtdFromCandidate(ModelViewerExistingYtdCandidate candidate, bool forceRpfValidation = false)
        {
            if (candidate == null)
            {
                return null;
            }

            if (candidate.Entry != null)
            {
                if (candidate.Entry.Parent != null)
                {
                    var rpfIndex = EnsureRpfFolderTextureIndex(candidate.Entry.Parent, null, forceRpfValidation);
                    return LoadRpfFolderYtd(rpfIndex, candidate.Entry);
                }
                return new YtdFile(candidate.Entry);
            }

            var filePath = NormalizeLocalFilePath(candidate.FilePath);
            if (string.IsNullOrEmpty(filePath))
            {
                return null;
            }

            var folderPath = Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(folderPath))
            {
                return null;
            }

            var index = EnsureLocalFolderIndex(folderPath);
            return LoadLocalYtd(index, filePath);
        }

        private static LocalFolderTextureIndex EnsureLocalFolderIndex(string folderPath)
        {
            var normalizedFolderPath = NormalizeLocalFolderPath(folderPath);
            if (string.IsNullOrEmpty(normalizedFolderPath))
            {
                return new LocalFolderTextureIndex();
            }

            LocalFolderTextureIndex index;
            lock (localFolderIndexSync)
            {
                if (localFolderTextureIndexes.TryGetValue(normalizedFolderPath, out index))
                {
                    index.LastUseSequence = ++localFolderUseSequence;
                    return index;
                }
            }

            return RefreshLocalFolderIndex(normalizedFolderPath);
        }

        private static LocalFolderTextureIndex RefreshLocalFolderIndex(string folderPath)
        {
            var normalizedFolderPath = NormalizeLocalFolderPath(folderPath);
            if (string.IsNullOrEmpty(normalizedFolderPath))
            {
                return new LocalFolderTextureIndex();
            }

            var snapshot = ReadLocalYtdSnapshot(normalizedFolderPath);
            lock (localFolderIndexSync)
            {
                if (!localFolderTextureIndexes.TryGetValue(normalizedFolderPath, out var index))
                {
                    index = new LocalFolderTextureIndex
                    {
                        FolderPath = normalizedFolderPath
                    };
                    localFolderTextureIndexes[normalizedFolderPath] = index;
                }

                index.LastUseSequence = ++localFolderUseSequence;
                if (snapshot != null && LocalYtdSnapshotChanged(index, snapshot))
                {
                    var snapshotByPath = snapshot.ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
                    foreach (var cachedPath in index.LoadedYtds.Keys.ToArray())
                    {
                        if (!snapshotByPath.TryGetValue(cachedPath, out var currentStamp) ||
                            !index.FileStamps.TryGetValue(cachedPath, out var previousStamp) ||
                            !currentStamp.IsValid ||
                            !previousStamp.IsValid ||
                            previousStamp.WriteTicks != currentStamp.WriteTicks ||
                            previousStamp.Length != currentStamp.Length)
                        {
                            index.LoadedYtds.Remove(cachedPath);
                        }
                    }

                    index.YtdPaths.Clear();
                    index.YtdPathByNameKey.Clear();
                    index.FileStamps.Clear();
                    foreach (var stamp in snapshot)
                    {
                        index.YtdPaths.Add(stamp.Path);
                        index.FileStamps[stamp.Path] = stamp;
                        var nameKey = Path.GetFileNameWithoutExtension(stamp.Path);
                        if (!string.IsNullOrWhiteSpace(nameKey) && !index.YtdPathByNameKey.ContainsKey(nameKey))
                        {
                            index.YtdPathByNameKey[nameKey] = stamp.Path;
                        }
                    }

                    // A changed dictionary can make both a previous hit and a previous miss invalid.
                    index.TexturePathByHash.Clear();
                    index.MissingTextureHashes.Clear();
                }

                if (snapshot != null)
                {
                    index.NamesScanned = true;
                    index.StampsValid = snapshot.All(item => item.IsValid);
                }

                while (localFolderTextureIndexes.Count > MaxCachedLocalFolders)
                {
                    var oldest = localFolderTextureIndexes
                        .OrderBy(pair => pair.Value?.LastUseSequence ?? long.MinValue)
                        .FirstOrDefault();
                    if (string.IsNullOrEmpty(oldest.Key)) break;
                    localFolderTextureIndexes.Remove(oldest.Key);
                }

                return index;
            }
        }

        private static List<LocalYtdFileStamp> ReadLocalYtdSnapshot(string folderPath)
        {
            if (!Directory.Exists(folderPath))
            {
                return new List<LocalYtdFileStamp>();
            }

            try
            {
                var result = new List<LocalYtdFileStamp>();
                foreach (var path in Directory.GetFiles(folderPath, "*.ytd", SearchOption.TopDirectoryOnly)
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Select(NormalizeLocalFilePath)
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
                {
                    long writeTicks = 0;
                    long length = 0;
                    var stampValid = false;
                    try
                    {
                        var info = new FileInfo(path);
                        writeTicks = info.LastWriteTimeUtc.Ticks;
                        length = info.Length;
                        stampValid = info.Exists;
                    }
                    catch
                    {
                    }

                    result.Add(new LocalYtdFileStamp
                    {
                        Path = path,
                        WriteTicks = writeTicks,
                        Length = length,
                        IsValid = stampValid
                    });
                }
                return result;
            }
            catch
            {
                // Preserve the previous usable cache when a directory is temporarily unreadable.
                return null;
            }
        }

        private static bool LocalYtdSnapshotChanged(LocalFolderTextureIndex index, List<LocalYtdFileStamp> snapshot)
        {
            if (!index.NamesScanned || index.FileStamps.Count != snapshot.Count)
            {
                return true;
            }

            foreach (var current in snapshot)
            {
                if (!index.FileStamps.TryGetValue(current.Path, out var previous) ||
                    !current.IsValid ||
                    !previous.IsValid ||
                    previous.WriteTicks != current.WriteTicks ||
                    previous.Length != current.Length)
                {
                    return true;
                }
            }

            return false;
        }

        private YtdFile LoadLocalYtd(LocalFolderTextureIndex index, string filePath)
        {
            var normalizedFilePath = NormalizeLocalFilePath(filePath);
            if (index == null || string.IsNullOrEmpty(normalizedFilePath) || !File.Exists(normalizedFilePath))
            {
                return null;
            }

            long currentTicks = 0;
            long currentLength = 0;
            var currentStampValid = false;
            try
            {
                var info = new FileInfo(normalizedFilePath);
                currentTicks = info.LastWriteTimeUtc.Ticks;
                currentLength = info.Length;
                currentStampValid = info.Exists;
            }
            catch
            {
                // An unknown stamp must never make a stale parsed YTD look current.
            }

            lock (localFolderIndexSync)
            {
                if (index.LoadedYtds.TryGetValue(normalizedFilePath, out var cached) && (cached?.Ytd != null))
                {
                    //reuse only while the file on disk is unchanged
                    if (currentStampValid && cached.StampValid &&
                        (cached.WriteTicks == currentTicks) && (cached.Length == currentLength))
                    {
                        cached.LastUseSequence = ++localFolderUseSequence;
                        return cached.Ytd;
                    }
                }
            }

            try
            {
                var data = File.ReadAllBytes(normalizedFilePath);
                try
                {
                    var info = new FileInfo(normalizedFilePath);
                    currentTicks = info.LastWriteTimeUtc.Ticks;
                    currentLength = info.Length;
                    currentStampValid = info.Exists;
                }
                catch
                {
                    currentStampValid = false;
                }

                var ytd = new YtdFile
                {
                    Name = Path.GetFileName(normalizedFilePath),
                    RpfFileEntry = CreateLocalResourceEntry(normalizedFilePath)
                };
                ytd.Load(data);

                lock (localFolderIndexSync)
                {
                    index.LoadedYtds[normalizedFilePath] = new CachedLocalYtd
                    {
                        Ytd = ytd,
                        WriteTicks = currentTicks,
                        Length = currentLength,
                        StampValid = currentStampValid,
                        LastUseSequence = ++localFolderUseSequence
                    };
                    index.FileStamps[normalizedFilePath] = new LocalYtdFileStamp
                    {
                        Path = normalizedFilePath,
                        WriteTicks = currentTicks,
                        Length = currentLength,
                        IsValid = currentStampValid
                    };
                    index.StampsValid = index.FileStamps.Values.All(stamp => stamp.IsValid);
                    //a reload means a previously missing texture may now resolve
                    index.MissingTextureHashes.Clear();
                }

                return ytd;
            }
            catch (Exception ex)
            {
                logError?.Invoke("Local folder texture load failed for " + normalizedFilePath + ": " + ex.Message);
                return null;
            }
        }

        private static RpfResourceFileEntry CreateLocalResourceEntry(string filePath)
        {
            var name = Path.GetFileName(filePath) ?? string.Empty;
            var lowerName = name.ToLowerInvariant();
            return new RpfResourceFileEntry
            {
                Name = name,
                NameLower = lowerName,
                Path = filePath,
                ShortNameHash = JenkHash.GenHash(Path.GetFileNameWithoutExtension(lowerName) ?? string.Empty),
                NameHash = JenkHash.GenHash(lowerName)
            };
        }

        private static string GetLocalEntryFolderPath(RpfFileEntry entry)
        {
            var path = NormalizeLocalFilePath(entry?.Path);
            if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path))
            {
                return null;
            }

            try
            {
                return NormalizeLocalFolderPath(Path.GetDirectoryName(path));
            }
            catch
            {
                return null;
            }
        }

        private static string NormalizeLocalFolderPath(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return null;
            }

            try
            {
                return Path.GetFullPath(folderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return null;
            }
        }

        private static string NormalizeLocalFilePath(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return null;
            }

            try
            {
                return Path.GetFullPath(filePath);
            }
            catch
            {
                return null;
            }
        }

        private static ModelViewerFocusBounds BuildDrawableBounds(DrawableBase drawable, Archetype archetype)
        {
            if (drawable == null) return ModelViewerFocusBounds.Empty;

            var geometryBounds = BuildDrawableGeometryBounds(drawable);
            if (geometryBounds.IsValid)
            {
                return geometryBounds;
            }

            if (archetype != null && archetype.BSRadius > 0.01f)
            {
                return new ModelViewerFocusBounds
                {
                    Center = archetype.BSCenter,
                    Radius = archetype.BSRadius
                };
            }

            return new ModelViewerFocusBounds
            {
                Center = drawable.BoundingCenter,
                Radius = Math.Max(drawable.BoundingSphereRadius, 0.5f)
            };
        }

        private static ModelViewerFocusBounds BuildModelBounds(DrawableModel model)
        {
            if (model?.BoundsData == null || model.BoundsData.Length == 0) return ModelViewerFocusBounds.Empty;

            var min = model.BoundsData[0].Min.XYZ();
            var max = model.BoundsData[0].Max.XYZ();
            for (int i = 1; i < model.BoundsData.Length; i++)
            {
                ExpandMinMax(model.BoundsData[i].Min.XYZ(), model.BoundsData[i].Max.XYZ(), ref min, ref max);
            }

            return BuildBounds(min, max);
        }

        private static ModelViewerFocusBounds BuildGeometryBounds(DrawableGeometry geometry)
        {
            if (geometry == null) return ModelViewerFocusBounds.Empty;
            return BuildBounds(geometry.AABB.Min.XYZ(), geometry.AABB.Max.XYZ());
        }

        private static ModelViewerFocusBounds BuildBounds(Vector3 min, Vector3 max)
        {
            var center = (min + max) * 0.5f;
            var radius = Math.Max((max - min).Length() * 0.5f, 0.5f);
            return new ModelViewerFocusBounds
            {
                Center = center,
                Radius = radius
            };
        }

        private static ModelViewerFocusBounds BuildDrawableGeometryBounds(DrawableBase drawable)
        {
            var models = drawable?.DrawableModels;
            if (models == null) return ModelViewerFocusBounds.Empty;

            var bounds = BuildModelArrayBounds(models.High);
            if (bounds.IsValid) return bounds;

            bounds = BuildModelArrayBounds(models.Med);
            if (bounds.IsValid) return bounds;

            bounds = BuildModelArrayBounds(models.Low);
            if (bounds.IsValid) return bounds;

            bounds = BuildModelArrayBounds(models.VLow);
            return bounds.IsValid ? bounds : ModelViewerFocusBounds.Empty;
        }

        private static ModelViewerFocusBounds BuildModelArrayBounds(DrawableModel[] models)
        {
            if (models == null || models.Length == 0) return ModelViewerFocusBounds.Empty;

            var hasBounds = false;
            var min = Vector3.Zero;
            var max = Vector3.Zero;
            foreach (var model in models)
            {
                var modelBounds = BuildModelBounds(model);
                if (!modelBounds.IsValid) continue;

                var modelMin = modelBounds.Center - new Vector3(modelBounds.Radius);
                var modelMax = modelBounds.Center + new Vector3(modelBounds.Radius);
                if (!hasBounds)
                {
                    min = modelMin;
                    max = modelMax;
                    hasBounds = true;
                }
                else
                {
                    ExpandMinMax(modelMin, modelMax, ref min, ref max);
                }
            }

            return hasBounds ? BuildBounds(min, max) : ModelViewerFocusBounds.Empty;
        }

        private static void ExpandMinMax(Vector3 nextMin, Vector3 nextMax, ref Vector3 min, ref Vector3 max)
        {
            min = new Vector3(
                Math.Min(min.X, nextMin.X),
                Math.Min(min.Y, nextMin.Y),
                Math.Min(min.Z, nextMin.Z));
            max = new Vector3(
                Math.Max(max.X, nextMax.X),
                Math.Max(max.Y, nextMax.Y),
                Math.Max(max.Z, nextMax.Z));
        }

        private static ModelViewerFocusBounds ExpandBounds(ModelViewerFocusBounds current, ModelViewerFocusBounds next)
        {
            if (current == null || !current.IsValid) return next ?? ModelViewerFocusBounds.Empty;
            if (next == null || !next.IsValid) return current;

            var currentMin = current.Center - new Vector3(current.Radius);
            var nextMin = next.Center - new Vector3(next.Radius);
            var currentMax = current.Center + new Vector3(current.Radius);
            var nextMax = next.Center + new Vector3(next.Radius);
            var min = new Vector3(
                Math.Min(currentMin.X, nextMin.X),
                Math.Min(currentMin.Y, nextMin.Y),
                Math.Min(currentMin.Z, nextMin.Z));
            var max = new Vector3(
                Math.Max(currentMax.X, nextMax.X),
                Math.Max(currentMax.Y, nextMax.Y),
                Math.Max(currentMax.Z, nextMax.Z));
            return BuildBounds(min, max);
        }
    }
}
