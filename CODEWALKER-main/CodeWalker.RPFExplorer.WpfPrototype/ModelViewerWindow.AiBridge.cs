// CodeWalker.RPFExplorer.WpfPrototype/ModelViewerWindow.AiBridge.cs
using CodeWalker.AI.Bridge;
using CodeWalker.AI.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Tracks active ModelViewerWindow instances so MCP & AI agents can inspect
    /// whichever 3D Model Viewer is currently open in RPFWalker.
    /// </summary>
    internal static class ModelViewerRegistry
    {
        private static readonly object Sync = new object();
        private static readonly List<ModelViewerWindow> ActiveWindows = new List<ModelViewerWindow>();

        public static void Register(ModelViewerWindow window)
        {
            if (window == null) return;
            lock (Sync)
            {
                ActiveWindows.Remove(window);
                ActiveWindows.Add(window);
            }
        }

        public static void MarkActivated(ModelViewerWindow window)
        {
            if (window == null) return;
            lock (Sync)
            {
                if (ActiveWindows.Remove(window))
                {
                    ActiveWindows.Add(window);
                }
            }
        }

        public static void Unregister(ModelViewerWindow window)
        {
            if (window == null) return;
            lock (Sync)
            {
                ActiveWindows.Remove(window);
            }
        }

        public static ModelViewerWindow GetActive()
        {
            lock (Sync)
            {
                return ActiveWindows.Count > 0 ? ActiveWindows[^1] : null;
            }
        }

        public static IReadOnlyList<ModelViewerWindow> GetAll()
        {
            lock (Sync)
            {
                return ActiveWindows.ToArray();
            }
        }
    }

    public partial class ModelViewerWindow
    {
        private readonly string viewerInstanceId = "mv-" + Guid.NewGuid().ToString("N")[..8];

        internal IEnumerable<System.Windows.Controls.ComboBox> AiCategoryControls =>
            modCategoryComboBoxes.Concat(weaponAttachmentComboBoxes);

        internal string AiViewerId => viewerInstanceId;
        internal string AiDisplayName => displayName;
        internal string AiSourcePath => sourcePath;
        internal string AiSourceArchivePath => sourceArchivePath;

        internal void RegisterForAiBridge()
        {
            ModelViewerRegistry.Register(this);
            Activated += (_, __) => ModelViewerRegistry.MarkActivated(this);
        }

        internal void UnregisterFromAiBridge()
        {
            ModelViewerRegistry.Unregister(this);
        }

        internal async Task WaitForAiSceneReadyAsync(CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            await sceneReady.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }

        internal ViewerStateSnapshot GetAiStateSnapshot()
        {
            var scene = currentScene ?? baseScene;
            return new ViewerStateSnapshot
            {
                IsOpen = true,
                IsSceneLoaded = scene != null,
                ActiveViewerCount = ModelViewerRegistry.GetAll().Count,
                ViewerId = viewerInstanceId,
                WindowTitle = Title,
                DisplayName = displayName,
                SourcePath = sourcePath,
                SourceArchivePath = sourceArchivePath,
                ExtractedPath = extractedPath,
                AssetFormat = Path.GetExtension(displayName ?? string.Empty).TrimStart('.').ToUpperInvariant(),
                FileSizeBytes = fileSizeBytes,
                ActiveLod = renderer?.CurrentActiveLod ?? "High",
                LightingMode = activeLightingMode,
                BackdropMode = activeBackdropMode,
                GridVisible = gridVisible,
                SkeletonVisible = skeletonVisible,
                BoundsVisible = renderer?.CurrentShowBounds ?? false,
                Wireframe = wireframe,
                IsFragment = scene?.IsFragment ?? false,
                IsVehicleFragment = scene?.IsVehicleFragment ?? false,
                IsWeapon = scene?.IsWeapon ?? false,
                HasPedMounted = scene?.HasPedMounted ?? false,
                AppliedYtdName = scene?.AppliedYtdName,
                StatusText = StatusText?.Text ?? string.Empty
            };
        }

        internal ViewerModelInfoSnapshot GetAiModelInfoSnapshot()
        {
            var scene = currentScene ?? baseScene;
            if (scene == null) return null;

            var assetMeshes = scene.Meshes.Where(m => !m.IsPedMesh).ToList();
            if (assetMeshes.Count == 0) assetMeshes = scene.Meshes.ToList();

            var textures = GetAiTexturesSnapshot();
            var materials = GetAiMaterialsSnapshot();
            var lods = assetMeshes
                .Select(m => m.LodName ?? "High")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var parts = assetMeshes
                .Select(m => m.PartGroup)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var info = new ViewerModelInfoSnapshot
            {
                DisplayName = displayName,
                Format = Path.GetExtension(displayName ?? string.Empty).TrimStart('.').ToUpperInvariant(),
                SourcePath = sourcePath,
                SourceArchivePath = sourceArchivePath,
                FileSizeBytes = fileSizeBytes,
                MeshCount = assetMeshes.Count,
                VertexCount = scene.VertexCount,
                TriangleCount = scene.TriangleCount,
                BoneCount = scene.Bones.Count,
                MaterialCount = materials.Count,
                UniqueTextureCount = textures.Count,
                MissingTextureCount = textures.Count(t =>
                    string.Equals(t.Status, "Missing", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(t.Status, "Unresolved", StringComparison.OrdinalIgnoreCase)),
                AvailableLods = lods,
                BoundingBox = renderer?.GetAiBoundsSnapshot() ?? ComputeSceneBounds(assetMeshes),
                IsFragment = scene.IsFragment,
                IsVehicleFragment = scene.IsVehicleFragment,
                IsWeapon = scene.IsWeapon,
                PartGroups = parts
            };

            for (var i = 0; i < Math.Min(scene.Bones.Count, 256); i++)
            {
                var b = scene.Bones[i];
                info.Bones.Add(new ViewerBoneInfo
                {
                    Index = i,
                    Name = b.Name,
                    ParentIndex = b.ParentIndex,
                    Tag = b.Tag,
                    Position = new[] { b.Position.X, b.Position.Y, b.Position.Z }
                });
            }

            return info;
        }

        internal ViewerGeometryInfoSnapshot GetAiGeometryInfoSnapshot()
        {
            var scene = currentScene ?? baseScene;
            if (scene == null) return null;

            var assetMeshes = scene.Meshes.Where(m => !m.IsPedMesh).ToList();
            if (assetMeshes.Count == 0) assetMeshes = scene.Meshes.ToList();

            var dto = new ViewerGeometryInfoSnapshot
            {
                DisplayName = displayName,
                TotalMeshes = assetMeshes.Count,
                TotalVertices = scene.VertexCount,
                TotalTriangles = scene.TriangleCount,
                BoundingBox = renderer?.GetAiBoundsSnapshot() ?? ComputeSceneBounds(assetMeshes)
            };

            for (var i = 0; i < assetMeshes.Count; i++)
            {
                var m = assetMeshes[i];
                dto.Meshes.Add(new ViewerMeshItemSnapshot
                {
                    Index = i,
                    Name = m.Name ?? $"Mesh_{i}",
                    LodName = m.LodName ?? "High",
                    Material = m.Material ?? string.Empty,
                    Shader = m.Shader ?? string.Empty,
                    ShaderFileName = m.ShaderFileName ?? string.Empty,
                    ShaderBucket = m.ShaderBucket ?? string.Empty,
                    VertexCount = m.Positions?.Length ?? 0,
                    TriangleCount = (m.Indices?.Length ?? 0) / 3,
                    HasNormals = m.Normals != null && m.Normals.Length > 0,
                    HasUvs = m.Uv != null && m.Uv.Length > 0,
                    IsSkinned = m.IsDynamicSkinned || (m.SkinBoneIndices != null && m.SkinBoneIndices.Length > 0),
                    BoneName = m.BoneName ?? string.Empty,
                    PartGroup = m.PartGroup ?? string.Empty,
                    IsVehiclePaint = m.IsVehiclePaint,
                    IsHitboxMesh = m.IsHitboxMesh,
                    Bounds = ComputeMeshBounds(m.Positions)
                });
            }

            return dto;
        }

        internal IReadOnlyList<ViewerMaterialInfoSnapshot> GetAiMaterialsSnapshot()
        {
            var scene = currentScene ?? baseScene;
            if (scene == null) return Array.Empty<ViewerMaterialInfoSnapshot>();

            var assetMeshes = scene.Meshes.Where(m => !m.IsPedMesh).ToList();
            if (assetMeshes.Count == 0) assetMeshes = scene.Meshes.ToList();

            return assetMeshes
                .GroupBy(m => m.Material ?? "Material", StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                {
                    var first = group.First();
                    var distinctTex = group
                        .SelectMany(m => m.Textures)
                        .GroupBy(t => (t.SamplerName ?? string.Empty) + "|" + (t.Name ?? string.Empty), StringComparer.OrdinalIgnoreCase)
                        .Select(g => ToTextureRefDto(g.First()))
                        .ToList();

                    return new ViewerMaterialInfoSnapshot
                    {
                        Name = group.Key,
                        Shader = first.Shader ?? string.Empty,
                        ShaderFileName = first.ShaderFileName ?? string.Empty,
                        ShaderFileHash = first.ShaderFileHash,
                        RenderBucket = first.RenderBucket,
                        ShaderBucket = first.ShaderBucket ?? string.Empty,
                        EmissiveStrength = first.EmissiveStrength,
                        MeshCount = group.Count(),
                        MeshNames = group.Select(m => m.Name ?? string.Empty).Take(32).ToList(),
                        Textures = distinctTex
                    };
                })
                .ToList();
        }

        internal IReadOnlyList<ViewerTextureRefSnapshot> GetAiTexturesSnapshot()
        {
            var scene = currentScene ?? baseScene;
            if (scene == null) return Array.Empty<ViewerTextureRefSnapshot>();

            var assetMeshes = scene.Meshes.Where(m => !m.IsPedMesh).ToList();
            if (assetMeshes.Count == 0) assetMeshes = scene.Meshes.ToList();

            return assetMeshes
                .SelectMany(m => m.Textures)
                .GroupBy(t => t.Name ?? "Texture", StringComparer.OrdinalIgnoreCase)
                .Select(g => ToTextureRefDto(g.First()))
                .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        internal IReadOnlyList<ViewerShaderInfoSnapshot> GetAiShadersSnapshot()
        {
            var scene = currentScene ?? baseScene;
            if (scene == null) return Array.Empty<ViewerShaderInfoSnapshot>();

            var assetMeshes = scene.Meshes.Where(m => !m.IsPedMesh).ToList();
            if (assetMeshes.Count == 0) assetMeshes = scene.Meshes.ToList();

            return assetMeshes
                .GroupBy(m => string.IsNullOrWhiteSpace(m.ShaderFileName) ? (m.Shader ?? "unknown") : m.ShaderFileName, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var first = g.First();
                    return new ViewerShaderInfoSnapshot
                    {
                        ShaderName = first.Shader ?? g.Key,
                        ShaderFileName = first.ShaderFileName ?? g.Key,
                        ShaderFileHash = first.ShaderFileHash,
                        RenderBucket = first.RenderBucket,
                        ShaderBucket = first.ShaderBucket ?? string.Empty,
                        UsageCount = g.Count(),
                        SamplerSlots = g.SelectMany(m => m.Textures)
                            .Select(t => t.SamplerName)
                            .Where(s => !string.IsNullOrWhiteSpace(s))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList(),
                        Materials = g.Select(m => m.Material)
                            .Where(s => !string.IsNullOrWhiteSpace(s))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList()
                    };
                })
                .ToList();
        }

        internal ViewerCameraStateSnapshot GetAiCameraStateSnapshot() =>
            renderer?.GetAiCameraSnapshot(activeBackdropMode);

        internal ViewerScreenshotResult CaptureAiScreenshot(string outputPath, int width, int height, bool includeBase64)
        {
            if (renderer == null || currentScene == null)
            {
                return new ViewerScreenshotResult
                {
                    Success = false,
                    Error = "Model Viewer scene is not yet ready for capture."
                };
            }

            var targetPath = string.IsNullOrWhiteSpace(outputPath)
                ? Path.Combine(Path.GetTempPath(), "RpfExplorerWpf", "AiScreenshots",
                    $"{Sanitize(Path.GetFileNameWithoutExtension(displayName))}_{DateTime.UtcNow:yyyyMMdd_HHmmss}.png")
                : outputPath;

            var dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var camera = new ModelRenderCamera(
                Math.Clamp(width, 256, 2048),
                Math.Clamp(height, 256, 2048),
                1.0f,
                ModelRenderCamera.DefaultFovRadians,
                activeBackdropMode ?? "graphite");

            var ok = renderer.CaptureOffscreen(targetPath, camera, null, includeGrid: gridVisible, useCurrentCamera: true);
            if (!ok || !File.Exists(targetPath))
            {
                return new ViewerScreenshotResult
                {
                    Success = false,
                    Error = "D3D11 offscreen screenshot capture returned false."
                };
            }

            var fi = new FileInfo(targetPath);
            string base64 = null;
            if (includeBase64 && fi.Length <= 8L * 1024 * 1024)
            {
                base64 = Convert.ToBase64String(File.ReadAllBytes(targetPath));
            }

            return new ViewerScreenshotResult
            {
                Success = true,
                OutputPath = targetPath,
                Width = camera.Width,
                Height = camera.Height,
                FileSizeBytes = fi.Length,
                Format = "PNG",
                Base64Preview = base64
            };
        }

        private static ViewerTextureRefSnapshot ToTextureRefDto(NativeTextureReference t) => new ViewerTextureRefSnapshot
        {
            Name = t.Name ?? string.Empty,
            SamplerName = t.SamplerName ?? string.Empty,
            SamplerHash = t.SamplerHash,
            Source = t.Source ?? string.Empty,
            Status = t.Status ?? string.Empty,
            Format = t.Format ?? string.Empty,
            Dimensions = t.Dimensions ?? string.Empty,
            FileName = t.FileName ?? string.Empty,
            InferredRole = GtaAssetIntelligenceService.InferTextureRole(t.Name)
        };

        private static BoundingBoxSnapshot ComputeSceneBounds(IReadOnlyList<NativeMesh> meshes)
        {
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            var any = false;
            foreach (var m in meshes)
            {
                if (m.Positions == null) continue;
                foreach (var p in m.Positions)
                {
                    min = Vector3.Min(min, p);
                    max = Vector3.Max(max, p);
                    any = true;
                }
            }
            if (!any) return new BoundingBoxSnapshot();
            var center = (min + max) * 0.5f;
            var dims = max - min;
            return new BoundingBoxSnapshot
            {
                Min = new[] { min.X, min.Y, min.Z },
                Max = new[] { max.X, max.Y, max.Z },
                Center = new[] { center.X, center.Y, center.Z },
                Dimensions = new[] { dims.X, dims.Y, dims.Z },
                BoundingRadius = dims.Length() * 0.5f
            };
        }

        private static BoundingBoxSnapshot ComputeMeshBounds(Vector3[] positions)
        {
            if (positions == null || positions.Length == 0) return new BoundingBoxSnapshot();
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            foreach (var p in positions)
            {
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
            var center = (min + max) * 0.5f;
            var dims = max - min;
            return new BoundingBoxSnapshot
            {
                Min = new[] { min.X, min.Y, min.Z },
                Max = new[] { max.X, max.Y, max.Z },
                Center = new[] { center.X, center.Y, center.Z },
                Dimensions = new[] { dims.X, dims.Y, dims.Z },
                BoundingRadius = dims.Length() * 0.5f
            };
        }
    }
}
