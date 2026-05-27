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
        private readonly GameFileCache gameFileCache;
        private readonly Action<string> logError;
        private readonly Action<string> logInfo;
        private int nextKeyId;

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

        private sealed class LocalFolderTextureIndex
        {
            public string FolderPath { get; set; }
            public bool NamesScanned { get; set; }
            public List<string> YtdPaths { get; } = new List<string>();
            public Dictionary<string, YtdFile> LoadedYtds { get; } = new Dictionary<string, YtdFile>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<uint, string> TexturePathByHash { get; } = new Dictionary<uint, string>();
            public HashSet<uint> MissingTextureHashes { get; } = new HashSet<uint>();
        }

        private sealed class RpfFolderTextureIndex
        {
            public RpfDirectoryEntry Folder { get; set; }
            public List<RpfFileEntry> YtdEntries { get; } = new List<RpfFileEntry>();
            public Dictionary<RpfFileEntry, YtdFile> LoadedYtds { get; } = new Dictionary<RpfFileEntry, YtdFile>();
            public Dictionary<uint, RpfFileEntry> TextureEntryByHash { get; } = new Dictionary<uint, RpfFileEntry>();
            public HashSet<uint> MissingTextureHashes { get; } = new HashSet<uint>();
        }

        public ModelViewerSceneAdapter(GameFileCache gameFileCache, Action<string> logError, Action<string> logInfo = null)
        {
            this.gameFileCache = gameFileCache;
            this.logError = logError;
            this.logInfo = logInfo;
        }

        public static void PrimeLocalFolderTextureScan(string folderPath)
        {
            var normalizedFolderPath = NormalizeLocalFolderPath(folderPath);
            if (string.IsNullOrEmpty(normalizedFolderPath))
            {
                return;
            }

            EnsureLocalFolderIndex(normalizedFolderPath);
        }

        public ModelViewerSession Open(RpfFileEntry entry, byte[] data)
        {
            var extension = System.IO.Path.GetExtension(entry?.NameLower ?? string.Empty).ToLowerInvariant();
            var sw = Stopwatch.StartNew();
            switch (extension)
            {
                case ".ydr":
                    var ydr = RpfFile.GetFile<YdrFile>(entry, data);
                    sw.Stop();
                    logInfo?.Invoke("Parse .ydr: " + sw.ElapsedMilliseconds.ToString() + " ms");
                    return BuildForYdr(ydr);
                case ".ydd":
                    var ydd = RpfFile.GetFile<YddFile>(entry, data);
                    sw.Stop();
                    logInfo?.Invoke("Parse .ydd: " + sw.ElapsedMilliseconds.ToString() + " ms");
                    return BuildForYdd(ydd);
                case ".yft":
                    var yft = RpfFile.GetFile<YftFile>(entry, data);
                    sw.Stop();
                    logInfo?.Invoke("Parse .yft: " + sw.ElapsedMilliseconds.ToString() + " ms");
                    return BuildForYft(yft);
                case ".ybn":
                    var ybn = RpfFile.GetFile<YbnFile>(entry, data);
                    sw.Stop();
                    logInfo?.Invoke("Parse .ybn: " + sw.ElapsedMilliseconds.ToString() + " ms");
                    return BuildForYbn(ybn);
                case ".ypt":
                    var ypt = RpfFile.GetFile<YptFile>(entry, data);
                    sw.Stop();
                    logInfo?.Invoke("Parse .ypt: " + sw.ElapsedMilliseconds.ToString() + " ms");
                    return BuildForYpt(ypt);
                case ".ynv":
                    var ynv = RpfFile.GetFile<YnvFile>(entry, data);
                    sw.Stop();
                    logInfo?.Invoke("Parse .ynv: " + sw.ElapsedMilliseconds.ToString() + " ms");
                    return BuildForYnv(ynv);
                default:
                    throw new NotSupportedException("Unsupported model viewer type: " + extension);
            }
        }

        public ModelViewerSession Rebuild(ModelViewerSession existing)
        {
            if (existing == null) return null;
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
            var totalSw = Stopwatch.StartNew();
            nextKeyId = 0;
            var session = CreateSession(ModelViewerDocumentKind.DrawableDictionary, ydd, "Drawable Dictionary");
            if (ydd == null) return session;

            var yddDisplayName = GetDocumentDisplayName(ydd, "Drawable dictionary");
            var maxBounds = ModelViewerFocusBounds.Empty;
            var drawableIndex = 0;
            var drawableLoopSw = Stopwatch.StartNew();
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
            drawableLoopSw.Stop();
            session.DocumentBounds = maxBounds;
            session.Selection = new ModelViewerSelectionState
            {
                Summary = ydd.Name,
                PropertiesObject = ydd,
                FocusBounds = session.DocumentBounds
            };
            totalSw.Stop();
            logInfo?.Invoke(
                "BuildForYdd: drawables=" + drawableIndex.ToString()
                + ", roots=" + session.RootNodes.Count.ToString()
                + ", meshes=" + session.Meshes.Count.ToString()
                + ", materials=" + session.Materials.Count.ToString()
                + ", textures=" + session.Textures.Count.ToString()
                + ", loop=" + drawableLoopSw.ElapsedMilliseconds.ToString() + " ms"
                + ", total=" + totalSw.ElapsedMilliseconds.ToString() + " ms");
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
            return session;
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

            for (int modelIndex = 0; modelIndex < models.Length; modelIndex++)
            {
                var model = models[modelIndex];
                if (model == null) continue;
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
                        OwnerDrawable = ownerDrawable,
                        Model = model,
                        Geometry = geometry,
                        Shader = geometry.Shader,
                        FocusBounds = bounds
                    };
                    CollectMaterialTextures(session, material, modelHash, arch);
                    session.Materials.Add(material);
                }
            }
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

        private void CollectMaterialTextures(ModelViewerSession session, ModelViewerMaterialItem material, uint modelHash, Archetype arch)
        {
            var parameters = material.Shader?.ParametersList?.Parameters;
            if (parameters == null) return;

            for (int i = 0; i < parameters.Length; i++)
            {
                var textureRef = parameters[i].Data as TextureBase;
                if (textureRef == null) continue;

                    var item = BuildTextureItem(session, material.OwnerDrawable, textureRef, modelHash, arch);
                material.TextureReferences.Add(item);
                session.Textures.Add(item);
            }
        }

        private ModelViewerTextureItem BuildTextureItem(ModelViewerSession session, DrawableBase ownerDrawable, TextureBase textureRef, uint modelHash, Archetype arch)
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
                        return new ResolvedTextureReference
                        {
                            Texture = texture,
                            SourceYtd = sourceYtd,
                            SourceDictionary = sourceYtd.TextureDict,
                            SourceName = GetTextureSourceName(sourceYtd, "Primary shared YTD"),
                            SourceChain = BuildSourceChainText(sourceYtd),
                            ParentChain = BuildParentChainText(sourceYtd),
                            RelationSummary = "Resolved from primary shared texture dictionary"
                        };
                    }
                }

                var parentResolved = TryResolveTextureFromParentChain(textureRef.NameHash, txdHash);
                if (parentResolved != null)
                {
                    logInfo?.Invoke("Texture resolved parent chain: " + FormatTextureRef(textureRef) + " -> " + parentResolved.SourceName);
                    return parentResolved;
                }
            }

            if (ShouldSkipLocalFolderTextureScan(textureRef))
            {
                logInfo?.Invoke("Texture local folder skipped by type: " + FormatTextureRef(textureRef));
                return null;
            }

            var rpfFolderResolved = TryResolveTextureFromRpfFolder(textureRef, session);
            if (rpfFolderResolved != null)
            {
                logInfo?.Invoke("Texture resolved RPF folder: " + FormatTextureRef(textureRef) + " -> " + rpfFolderResolved.SourceName);
                return rpfFolderResolved;
            }

            var localFolderResolved = TryResolveTextureFromLocalFolder(textureRef, session);
            if (localFolderResolved != null)
            {
                logInfo?.Invoke("Texture resolved local folder: " + FormatTextureRef(textureRef) + " -> " + localFolderResolved.SourceName);
                return localFolderResolved;
            }

            var fallbackYtd = gameFileCache?.TryGetTextureDictForTexture(textureRef.NameHash);
            logInfo?.Invoke("Texture resolve fallback lookup: " + FormatTextureRef(textureRef) + " | ytd=" + GetTextureSourceName(fallbackYtd, "(not found)"));
            if (EnsureLoaded(fallbackYtd))
            {
                var texture = fallbackYtd.TextureDict?.Lookup(textureRef.NameHash);
                if (texture != null)
                {
                    logInfo?.Invoke("Texture resolved fallback lookup: " + FormatTextureRef(textureRef) + " -> " + GetTextureSourceName(fallbackYtd, "Shared YTD") + " / " + (texture.Name ?? "(unnamed)"));
                    return new ResolvedTextureReference
                    {
                        Texture = texture,
                        SourceYtd = fallbackYtd,
                        SourceDictionary = fallbackYtd.TextureDict,
                        SourceName = GetTextureSourceName(fallbackYtd, "Shared YTD"),
                        SourceChain = BuildSourceChainText(fallbackYtd),
                        ParentChain = BuildParentChainText(fallbackYtd),
                        RelationSummary = "Resolved from fallback texture dictionary lookup"
                    };
                }
            }

            return null;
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
            var ytd = LoadYtdFromCandidate(candidate);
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
            var variantToken = ExtractVariantToken(entry.Name);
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

        private RpfFolderTextureIndex EnsureRpfFolderTextureIndex(RpfDirectoryEntry folder, RpfFileEntry currentEntry)
        {
            var index = new RpfFolderTextureIndex
            {
                Folder = folder
            };

            index.YtdEntries.AddRange((folder?.Files ?? Enumerable.Empty<RpfFileEntry>())
                .Where(entry => entry != null && !ReferenceEquals(entry, currentEntry))
                .Where(entry => entry.NameLower != null && entry.NameLower.EndsWith(".ytd"))
                .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase));

            return index;
        }

        private YtdFile LoadRpfFolderYtd(RpfFolderTextureIndex index, RpfFileEntry entry)
        {
            if (index == null || entry == null)
            {
                return null;
            }

            if (index.LoadedYtds.TryGetValue(entry, out var cached))
            {
                return cached;
            }

            try
            {
                var ytd = new YtdFile(entry);
                if (EnsureLoaded(ytd))
                {
                    index.LoadedYtds[entry] = ytd;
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
                if (!restrictedToModelFamily && index.MissingTextureHashes.Contains(textureRef.NameHash))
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
                if (!restrictedToModelFamily)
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

        private YtdFile LoadYtdFromCandidate(ModelViewerExistingYtdCandidate candidate)
        {
            if (candidate == null)
            {
                return null;
            }

            if (candidate.Entry != null)
            {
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

                if (!index.NamesScanned)
                {
                    index.YtdPaths.Clear();
                    if (Directory.Exists(normalizedFolderPath))
                    {
                        try
                        {
                            index.YtdPaths.AddRange(
                                Directory.GetFiles(normalizedFolderPath, "*.ytd", SearchOption.TopDirectoryOnly)
                                    .Where(path => !string.IsNullOrWhiteSpace(path))
                                    .Select(NormalizeLocalFilePath)
                                    .Where(path => !string.IsNullOrWhiteSpace(path))
                                    .Distinct(StringComparer.OrdinalIgnoreCase)
                                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase));
                        }
                        catch
                        {
                        }
                    }

                    index.NamesScanned = true;
                }

                return index;
            }
        }

        private YtdFile LoadLocalYtd(LocalFolderTextureIndex index, string filePath)
        {
            var normalizedFilePath = NormalizeLocalFilePath(filePath);
            if (index == null || string.IsNullOrEmpty(normalizedFilePath) || !File.Exists(normalizedFilePath))
            {
                return null;
            }

            lock (localFolderIndexSync)
            {
                if (index.LoadedYtds.TryGetValue(normalizedFilePath, out var cached))
                {
                    return cached;
                }
            }

            try
            {
                var data = File.ReadAllBytes(normalizedFilePath);
                var ytd = new YtdFile
                {
                    Name = Path.GetFileName(normalizedFilePath),
                    RpfFileEntry = CreateLocalResourceEntry(normalizedFilePath)
                };
                ytd.Load(data);

                lock (localFolderIndexSync)
                {
                    index.LoadedYtds[normalizedFilePath] = ytd;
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
