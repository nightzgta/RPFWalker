// CodeWalker.AI/Bridge/BridgeModels.cs
using System;
using System.Collections.Generic;

namespace CodeWalker.AI.Bridge
{
    public sealed class AppStatusSnapshot
    {
        public string ApplicationName { get; set; } = "RPF Walker";
        public string Mode { get; set; } = "Standalone"; // LiveGui or Standalone
        public bool GuiConnected { get; set; }
        public int ProcessId { get; set; } = Environment.ProcessId;
        public string Version { get; set; } = "1.0.3";
        public bool EditMode { get; set; }
        public bool ReadOnlyMcpMode { get; set; } = true;
        public bool OperationRunning { get; set; }
        public string GtaPath { get; set; }
        public bool GtaGen9 { get; set; }
        public bool NativeRustEngineAvailable { get; set; }
        public string ActiveArchivePath { get; set; }
        public string ActiveFolderPath { get; set; }
        public int OpenArchiveCount { get; set; }
        public int OpenViewerCount { get; set; }
        public string StatusBarText { get; set; }
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class OpenDocumentInfo
    {
        public string Kind { get; set; } = string.Empty; // Archive, Folder, ModelViewer, TextureViewer, Preview
        public string Title { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public string SourceArchivePath { get; set; }
        public bool IsActive { get; set; }
    }

    public sealed class ActiveArchiveSnapshot
    {
        public bool HasActiveArchive { get; set; }
        public string ArchivePath { get; set; }
        public string CurrentFolderPath { get; set; }
        public string SelectedEntryName { get; set; }
        public string SelectedEntryPath { get; set; }
        public string SelectedEntryType { get; set; }
        public List<string> SelectedEntries { get; set; } = new List<string>();
        public List<string> OpenRootPaths { get; set; } = new List<string>();
        public int VisibleRowCount { get; set; }
    }

    public sealed class ViewerStateSnapshot
    {
        public bool IsOpen { get; set; }
        public bool IsSceneLoaded { get; set; }
        public int ActiveViewerCount { get; set; }
        public string ViewerId { get; set; }
        public string WindowTitle { get; set; }
        public string DisplayName { get; set; }
        public string SourcePath { get; set; }
        public string SourceArchivePath { get; set; }
        public string ExtractedPath { get; set; }
        public string AssetFormat { get; set; }
        public long FileSizeBytes { get; set; }
        public string ActiveLod { get; set; }
        public string LightingMode { get; set; }
        public string BackdropMode { get; set; }
        public bool GridVisible { get; set; }
        public bool SkeletonVisible { get; set; }
        public bool BoundsVisible { get; set; }
        public bool Wireframe { get; set; }
        public bool IsFragment { get; set; }
        public bool IsVehicleFragment { get; set; }
        public bool IsWeapon { get; set; }
        public bool HasPedMounted { get; set; }
        public string AppliedYtdName { get; set; }
        public string StatusText { get; set; }
    }

    public sealed class ViewerModelInfoSnapshot
    {
        public string DisplayName { get; set; }
        public string Format { get; set; }
        public string SourcePath { get; set; }
        public string SourceArchivePath { get; set; }
        public long FileSizeBytes { get; set; }
        public int MeshCount { get; set; }
        public int VertexCount { get; set; }
        public int TriangleCount { get; set; }
        public int BoneCount { get; set; }
        public int MaterialCount { get; set; }
        public int UniqueTextureCount { get; set; }
        public int MissingTextureCount { get; set; }
        public List<string> AvailableLods { get; set; } = new List<string>();
        public BoundingBoxSnapshot BoundingBox { get; set; }
        public bool IsFragment { get; set; }
        public bool IsVehicleFragment { get; set; }
        public bool IsWeapon { get; set; }
        public List<string> PartGroups { get; set; } = new List<string>();
        public List<ViewerBoneInfo> Bones { get; set; } = new List<ViewerBoneInfo>();
    }

    public sealed class BoundingBoxSnapshot
    {
        public float[] Min { get; set; } = new float[3];
        public float[] Max { get; set; } = new float[3];
        public float[] Center { get; set; } = new float[3];
        public float[] Dimensions { get; set; } = new float[3];
        public float BoundingRadius { get; set; }
    }

    public sealed class ViewerBoneInfo
    {
        public int Index { get; set; }
        public string Name { get; set; }
        public short ParentIndex { get; set; }
        public uint Tag { get; set; }
        public float[] Position { get; set; } = new float[3];
    }

    public sealed class ViewerGeometryInfoSnapshot
    {
        public string DisplayName { get; set; }
        public int TotalMeshes { get; set; }
        public int TotalVertices { get; set; }
        public int TotalTriangles { get; set; }
        public BoundingBoxSnapshot BoundingBox { get; set; }
        public List<ViewerMeshItemSnapshot> Meshes { get; set; } = new List<ViewerMeshItemSnapshot>();
    }

    public sealed class ViewerMeshItemSnapshot
    {
        public int Index { get; set; }
        public string Name { get; set; }
        public string LodName { get; set; }
        public string Material { get; set; }
        public string Shader { get; set; }
        public string ShaderFileName { get; set; }
        public string ShaderBucket { get; set; }
        public int VertexCount { get; set; }
        public int TriangleCount { get; set; }
        public bool HasNormals { get; set; }
        public bool HasUvs { get; set; }
        public bool IsSkinned { get; set; }
        public string BoneName { get; set; }
        public string PartGroup { get; set; }
        public bool IsVehiclePaint { get; set; }
        public bool IsHitboxMesh { get; set; }
        public BoundingBoxSnapshot Bounds { get; set; }
    }

    public sealed class ViewerMaterialInfoSnapshot
    {
        public string Name { get; set; }
        public string Shader { get; set; }
        public string ShaderFileName { get; set; }
        public uint ShaderFileHash { get; set; }
        public byte RenderBucket { get; set; }
        public string ShaderBucket { get; set; }
        public float EmissiveStrength { get; set; }
        public int MeshCount { get; set; }
        public List<string> MeshNames { get; set; } = new List<string>();
        public List<ViewerTextureRefSnapshot> Textures { get; set; } = new List<ViewerTextureRefSnapshot>();
    }

    public sealed class ViewerTextureRefSnapshot
    {
        public string Name { get; set; }
        public string SamplerName { get; set; }
        public uint SamplerHash { get; set; }
        public string Source { get; set; }
        public string Status { get; set; }
        public string Format { get; set; }
        public string Dimensions { get; set; }
        public string FileName { get; set; }
        public string InferredRole { get; set; }
    }

    public sealed class ViewerShaderInfoSnapshot
    {
        public string ShaderName { get; set; }
        public string ShaderFileName { get; set; }
        public uint ShaderFileHash { get; set; }
        public byte RenderBucket { get; set; }
        public string ShaderBucket { get; set; }
        public int UsageCount { get; set; }
        public List<string> SamplerSlots { get; set; } = new List<string>();
        public List<string> Materials { get; set; } = new List<string>();
    }

    public sealed class ViewerCameraStateSnapshot
    {
        public float YawRadians { get; set; }
        public float PitchRadians { get; set; }
        public float YawDegrees { get; set; }
        public float PitchDegrees { get; set; }
        public float Distance { get; set; }
        public float[] Target { get; set; } = new float[3];
        public float[] EyePosition { get; set; } = new float[3];
        public bool IsOrthographic { get; set; }
        public int AlignedViewAxis { get; set; }
        public float FovDegrees { get; set; }
        public string LightingMode { get; set; }
        public string BackdropMode { get; set; }
        public float Exposure { get; set; }
        public float LightIntensity { get; set; }
        public float AmbientIntensity { get; set; }
    }

    public sealed class ViewerScreenshotResult
    {
        public bool Success { get; set; }
        public string OutputPath { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public long FileSizeBytes { get; set; }
        public string Format { get; set; } = "PNG";
        public string Base64Preview { get; set; }
        public string Error { get; set; }
    }

    public sealed class ApplicationSettingsSnapshot
    {
        public string GtaPath { get; set; }
        public bool GtaGen9 { get; set; }
        public string Theme { get; set; }
        public bool StartInEditMode { get; set; }
        public bool UseRustEngine { get; set; }
        public bool UseRustRpfWrite { get; set; }
        public string RustPerformanceProfile { get; set; }
        public bool ConfirmDelete { get; set; }
        public bool ConfirmNestedRpfMutation { get; set; }
        public int CacheLimitMb { get; set; }
        public string ModsPath { get; set; }
        public List<string> Favorites { get; set; } = new List<string>();
        public List<string> Recent { get; set; } = new List<string>();
    }

    public sealed class ApplicationDiagnosticsSnapshot
    {
        public bool GuiConnected { get; set; }
        public string RuntimeVersion { get; set; } = Environment.Version.ToString();
        public string OsDescription { get; set; } = System.Runtime.InteropServices.RuntimeInformation.OSDescription;
        public long WorkingSetMb { get; set; }
        public bool GtaKeysLoaded { get; set; }
        public bool NativeArchiveFixTablesFound { get; set; }
        public string NativeArchiveFixStatus { get; set; }
        public int OpenArchiveCount { get; set; }
        public int OpenViewerCount { get; set; }
        public int PendingPlanCount { get; set; }
        public List<string> RecentErrors { get; set; } = new List<string>();
    }

    public sealed class ApplicationCapabilitiesSnapshot
    {
        public string McpProtocolVersion { get; set; } = "2024-11-05";
        public string ServerName { get; set; } = "rpfwalker-mcp";
        public string ServerVersion { get; set; } = "1.0.3";
        public bool GuiBridgeConnected { get; set; }
        public bool ReadOnlyMode { get; set; }
        public List<string> SupportedAssetFormats { get; set; } = new List<string>();
        public List<string> PartialFormats { get; set; } = new List<string>();
        public int ToolCount { get; set; }
        public int ResourceCount { get; set; }
        public int PromptCount { get; set; }
        public int RegisteredAgentCount { get; set; }
        public List<string> Features { get; set; } = new List<string>();
    }

    public sealed class McpActivityEvent
    {
        public string ToolName { get; set; }
        public string Phase { get; set; } // "started", "completed", "error"
        public string Detail { get; set; }
        public bool Success { get; set; }
        public long DurationMs { get; set; }
        public string Source { get; set; } = "http";
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    }
}
