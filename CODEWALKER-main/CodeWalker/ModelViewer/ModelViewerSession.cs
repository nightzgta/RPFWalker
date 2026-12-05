using CodeWalker.GameFiles;
using SharpDX;
using System.Collections.Generic;
using System.Linq;

namespace CodeWalker.ModelViewer
{
    public enum ModelViewerDocumentKind
    {
        Drawable,
        DrawableDictionary,
        Fragment,
        Bounds,
        Particles,
        NavMesh
    }

    public enum ModelViewerNodeKind
    {
        Document,
        Drawable,
        Lod,
        Model,
        Geometry,
        Bounds,
        NavMesh
    }

    public sealed class ModelViewerFocusBounds
    {
        public Vector3 Center { get; set; }
        public float Radius { get; set; }
        public bool IsValid => Radius > 0.0001f;

        public static ModelViewerFocusBounds Empty => new ModelViewerFocusBounds();
    }

    public sealed class ModelViewerNode
    {
        public string Key { get; set; }
        public string DisplayName { get; set; }
        public string Details { get; set; }
        public ModelViewerNodeKind Kind { get; set; }
        public object Source { get; set; }
        public ModelViewerFocusBounds FocusBounds { get; set; } = ModelViewerFocusBounds.Empty;
        public bool Visible { get; set; } = true;
        public List<ModelViewerNode> Children { get; } = new List<ModelViewerNode>();

        public override string ToString() => DisplayName;
    }

    public sealed class ModelViewerMeshItem
    {
        public string Key { get; set; }
        public string DisplayName { get; set; }
        public string LodName { get; set; }
        public DrawableBase OwnerDrawable { get; set; }
        public DrawableModel Model { get; set; }
        public DrawableGeometry Geometry { get; set; }
        public string MaterialName { get; set; }
        public int VerticesCount { get; set; }
        public int TrianglesCount { get; set; }
        public bool Visible { get; set; } = true;
        public ModelViewerFocusBounds FocusBounds { get; set; } = ModelViewerFocusBounds.Empty;

        public object PropertiesObject => (object)Geometry ?? (object)Model ?? OwnerDrawable;
    }

    public sealed class ModelViewerMaterialItem
    {
        public string Key { get; set; }
        public string DisplayName { get; set; }
        public string ShaderName { get; set; }
        public string ShaderFileName { get; set; }
        public uint ShaderFileHash { get; set; }
        public byte RenderBucket { get; set; }
        public string ShaderBucket { get; set; }
        public DrawableBase OwnerDrawable { get; set; }
        public DrawableModel Model { get; set; }
        public DrawableGeometry Geometry { get; set; }
        public ShaderFX Shader { get; set; }
        public ModelViewerFocusBounds FocusBounds { get; set; } = ModelViewerFocusBounds.Empty;
        public List<ModelViewerTextureItem> TextureReferences { get; } = new List<ModelViewerTextureItem>();

        public object PropertiesObject => (object)Shader ?? (object)Geometry ?? (object)Model ?? OwnerDrawable;
    }

    public sealed class ModelViewerTextureSet
    {
        public string DisplayName { get; set; }
        public TextureDictionary TextureDictionary { get; set; }
        public YtdFile YtdFile { get; set; }
        public DrawableBase OwnerDrawable { get; set; }
        public GameFile OwnerFile { get; set; }
    }

    public sealed class ModelViewerExistingYtdCandidate
    {
        public string DisplayName { get; set; }
        public string VariantLabel { get; set; }
        public string VariantToken { get; set; }
        public int VariantLetterIndex { get; set; } = -1;
        public bool IsDefault { get; set; }
        public RpfFileEntry Entry { get; set; }
        public string FilePath { get; set; }

        public string Identifier => Entry?.NameLower ?? FilePath?.ToLowerInvariant() ?? DisplayName;

        public override string ToString() => DisplayName;
    }

    public sealed class ModelViewerTextureItem
    {
        public string Key { get; set; }
        public string DisplayName { get; set; }
        public string SamplerName { get; set; }
        public uint SamplerHash { get; set; }
        public string SourceName { get; set; }
        public string Status { get; set; }
        public string FormatName { get; set; }
        public string DimensionsText { get; set; }
        public string SourceChain { get; set; }
        public string ParentChain { get; set; }
        public string RelationSummary { get; set; }
        public long MemoryUsageBytes { get; set; }
        public int MipCount { get; set; }
        public bool ResolvedFromParentChain { get; set; }
        public TextureBase TextureRef { get; set; }
        public Texture ResolvedTexture { get; set; }
        public YtdFile SourceYtd { get; set; }
        public TextureDictionary SourceDictionary { get; set; }
        public DrawableBase OwnerDrawable { get; set; }
        public ModelViewerFocusBounds FocusBounds { get; set; } = ModelViewerFocusBounds.Empty;

        public object PropertiesObject => (object)ResolvedTexture ?? TextureRef;
    }

    public sealed class ModelViewerDiagnostics
    {
        private readonly HashSet<string> seen = new HashSet<string>();
        public List<string> Items { get; } = new List<string>();

        public void Add(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            if (!seen.Add(message)) return;
            Items.Add(message);
        }
    }

    public sealed class ModelViewerSelectionState
    {
        public string Summary { get; set; }
        public object PropertiesObject { get; set; }
        public ModelViewerFocusBounds FocusBounds { get; set; } = ModelViewerFocusBounds.Empty;
    }

    public sealed class ModelViewerSession
    {
        public ModelViewerDocumentKind Kind { get; set; }
        public string FileName { get; set; }
        public string FileTypeName { get; set; }
        public RpfFileEntry Entry { get; set; }
        public object SourceFile { get; set; }
        public uint PrimaryHash { get; set; }
        public Archetype PrimaryArchetype { get; set; }
        public bool HasLights { get; set; }
        public bool UsePreviewOrientationCorrection { get; set; }
        public float PreviewOrientationCorrectionDegrees { get; set; }
        public float PreviewFacingCorrectionDegrees { get; set; }
        public ModelViewerFocusBounds DocumentBounds { get; set; } = ModelViewerFocusBounds.Empty;
        public ModelViewerDiagnostics Diagnostics { get; } = new ModelViewerDiagnostics();
        public List<ModelViewerNode> RootNodes { get; } = new List<ModelViewerNode>();
        public List<ModelViewerMeshItem> Meshes { get; } = new List<ModelViewerMeshItem>();
        public List<ModelViewerMaterialItem> Materials { get; } = new List<ModelViewerMaterialItem>();
        public List<ModelViewerTextureItem> Textures { get; } = new List<ModelViewerTextureItem>();
        public List<ModelViewerTextureSet> TextureSets { get; } = new List<ModelViewerTextureSet>();
        public List<ModelViewerExistingYtdCandidate> ExistingYtdCandidates { get; } = new List<ModelViewerExistingYtdCandidate>();
        public ModelViewerSelectionState Selection { get; set; } = new ModelViewerSelectionState();

        public YdrFile Ydr => SourceFile as YdrFile;
        public YddFile Ydd => SourceFile as YddFile;
        public YftFile Yft => SourceFile as YftFile;
        public YbnFile Ybn => SourceFile as YbnFile;
        public YptFile Ypt => SourceFile as YptFile;
        public YnvFile Ynv => SourceFile as YnvFile;

        public int LodCount => Meshes.Select(m => m.LodName).Distinct().Count();
        public ModelViewerExistingYtdCandidate DefaultExistingYtd => ExistingYtdCandidates.FirstOrDefault(c => c.IsDefault) ?? ExistingYtdCandidates.FirstOrDefault();

        public IEnumerable<ModelViewerNode> TraverseNodes()
        {
            foreach (var root in RootNodes)
            {
                foreach (var node in TraverseNodes(root))
                {
                    yield return node;
                }
            }
        }

        private IEnumerable<ModelViewerNode> TraverseNodes(ModelViewerNode node)
        {
            yield return node;
            foreach (var child in node.Children)
            {
                foreach (var nested in TraverseNodes(child))
                {
                    yield return nested;
                }
            }
        }

        public IEnumerable<DrawableBase> EnumerateDrawables()
        {
            switch (Kind)
            {
                case ModelViewerDocumentKind.Drawable:
                    if (Ydr?.Drawable != null) yield return Ydr.Drawable;
                    yield break;
                case ModelViewerDocumentKind.DrawableDictionary:
                    if (Ydd?.Dict != null)
                    {
                        foreach (var drawable in Ydd.Dict.Values)
                        {
                            if (drawable != null) yield return drawable;
                        }
                    }
                    yield break;
                case ModelViewerDocumentKind.Fragment:
                    var fragment = Yft?.Fragment;
                    if (fragment?.Drawable != null) yield return fragment.Drawable;
                    if (fragment?.DrawableCloth != null) yield return fragment.DrawableCloth;
                    if (fragment?.DrawableArray?.data_items != null)
                    {
                        foreach (var drawable in fragment.DrawableArray.data_items)
                        {
                            if (drawable != null) yield return drawable;
                        }
                    }
                    var children = fragment?.PhysicsLODGroup?.PhysicsLOD1?.Children?.data_items;
                    if (children != null)
                    {
                        foreach (var child in children)
                        {
                            if (child?.Drawable1 != null) yield return child.Drawable1;
                            if (child?.Drawable2 != null) yield return child.Drawable2;
                        }
                    }
                    yield break;
                case ModelViewerDocumentKind.Particles:
                    if (Ypt?.DrawableDict != null)
                    {
                        foreach (var drawable in Ypt.DrawableDict.Values)
                        {
                            if (drawable != null) yield return drawable;
                        }
                    }
                    yield break;
            }
        }
    }
}
