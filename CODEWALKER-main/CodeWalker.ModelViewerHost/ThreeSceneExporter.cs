using CodeWalker.ModelViewer;
using CodeWalker.GameFiles;
using CodeWalker.Utils;
using SharpDX;
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace CodeWalker.ModelViewerHost
{
    internal static class ThreeSceneExporter
    {
        public static SceneExportStats Export(ModelViewerSession session, string outputPath, Texture diffuseTexture = null)
        {
            var stats = new SceneExportStats();
            var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var exportedTextureFiles = new System.Collections.Generic.Dictionary<Texture, string>();
            string ExportUniqueTexture(Texture texture, string fileName)
            {
                if (texture == null) return null;
                if (exportedTextureFiles.TryGetValue(texture, out var cachedFile)) return cachedFile;
                var exportedFile = ExportTexture(texture, directory, fileName);
                exportedTextureFiles[texture] = exportedFile;
                return exportedFile;
            }
            var diffuseFileName = ExportUniqueTexture(diffuseTexture, "diffuse.png");

            using (var rawStream = File.Create(outputPath))
            using (var stream = new BufferedStream(rawStream, 65536))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, false))
            {
                var propCorrection = session.UsePreviewOrientationCorrection;
                writer.Write(new[] { (byte)'R', (byte)'P', (byte)'F', (byte)'S' });
                writer.Write(7);
                writer.Write(propCorrection);
                var visibleMeshes = session.Meshes.ToList();
                writer.Write(visibleMeshes.Count);
                var meshIndex = 0;
                foreach (var item in visibleMeshes)
                {
                    var geometry = item.Geometry;
                    var vertices = geometry?.VertexData;
                    var indices = geometry?.IndexBuffer?.Indices;
                    var vertexCount = vertices?.VertexCount ?? 0;
                    var indexCount = indices?.Length ?? 0;
                    writer.Write(item.DisplayName ?? "Mesh");
                    writer.Write(item.MaterialName ?? "Material");
                    var material = session.Materials.FirstOrDefault(x => ReferenceEquals(x.Geometry, item.Geometry));
                    writer.Write(material?.ShaderName ?? item.MaterialName ?? "Shader");
                    writer.Write(material?.ShaderFileName ?? string.Empty);
                    writer.Write(material?.ShaderFileHash ?? 0);
                    writer.Write(material?.RenderBucket ?? 0);
                    writer.Write(material?.ShaderBucket ?? "Basic");
                    writer.Write(GetEmissiveStrength(material?.Shader));
                    var textureReferences = material?.TextureReferences?.Where(x => x != null).ToList() ?? new System.Collections.Generic.List<ModelViewerTextureItem>();
                    writer.Write(textureReferences.Count);
                    var exportedTextures = new System.Collections.Generic.List<Tuple<ModelViewerTextureItem, string>>();
                    for (var textureIndex = 0; textureIndex < textureReferences.Count; textureIndex++)
                    {
                        var textureItem = textureReferences[textureIndex];
                        var safeTextureName = string.Concat((textureItem.DisplayName ?? "texture").Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
                        var textureFileName = ExportUniqueTexture(textureItem.ResolvedTexture, "mesh" + meshIndex + "_tex" + textureIndex + "_" + safeTextureName + ".png");
                        exportedTextures.Add(Tuple.Create(textureItem, textureFileName ?? string.Empty));
                        writer.Write(textureItem.SamplerName ?? string.Empty);
                        writer.Write(textureItem.SamplerHash);
                        writer.Write(textureItem.DisplayName ?? "Texture");
                        writer.Write(textureItem.SourceName ?? string.Empty);
                        writer.Write(textureItem.Status ?? string.Empty);
                        writer.Write(textureItem.FormatName ?? string.Empty);
                        writer.Write(textureItem.DimensionsText ?? string.Empty);
                        writer.Write(textureFileName ?? string.Empty);
                    }
                    var primary = exportedTextures.FirstOrDefault(x => x.Item2.Length > 0 && IsDiffuseSampler(x.Item1.SamplerName))
                        ?? exportedTextures.FirstOrDefault(x => x.Item2.Length > 0 && IsColourTextureName(x.Item1.DisplayName));
                    writer.Write(primary?.Item2 ?? diffuseFileName ?? string.Empty);
                    writer.Write(item.LodName ?? "High");
                    writer.Write(vertexCount);
                    writer.Write(indexCount);

                    var flags = vertices?.Info?.Flags ?? 0;
                    var normalType = vertices?.Info?.GetComponentType(3) ?? VertexComponentType.Nothing;
                    var hasNormals = (flags & (1 << 3)) != 0 && (normalType == VertexComponentType.Float3 || normalType == VertexComponentType.RGBA8SNorm);
                    var uvComponent = FindFirstComponent(flags, 6, 13);
                    var uvType = uvComponent >= 0 ? vertices.Info.GetComponentType(uvComponent) : VertexComponentType.Nothing;
                    var hasUv = uvComponent >= 0 && (uvType == VertexComponentType.Float2 || uvType == VertexComponentType.Half2);
                    var skin = CreateSkinContext(item);
                    writer.Write(hasNormals);
                    writer.Write(hasUv);
                    for (var i = 0; i < vertexCount; i++)
                    {
                        var p = vertices.GetVector3(i, 0);
                        if (skin != null) p = skin.TransformPosition(vertices, i, p);
                        if (propCorrection) { writer.Write(p.Z); writer.Write(p.X); writer.Write(p.Y); }
                        else { writer.Write(p.X); writer.Write(p.Z); writer.Write(-p.Y); }
                    }
                    if (hasNormals)
                    {
                        for (var i = 0; i < vertexCount; i++)
                        {
                            var n = normalType == VertexComponentType.RGBA8SNorm
                                ? ToVector3(vertices.GetRGBA8SNorm(i, 3))
                                : vertices.GetVector3(i, 3);
                            if (skin != null) n = skin.TransformNormal(vertices, i, n);
                            if (n.LengthSquared() > 0.000001f) n.Normalize();
                            if (propCorrection) { writer.Write(n.Z); writer.Write(n.X); writer.Write(n.Y); }
                            else { writer.Write(n.X); writer.Write(n.Z); writer.Write(-n.Y); }
                        }
                    }
                    if (hasUv)
                    {
                        for (var i = 0; i < vertexCount; i++)
                        {
                            var uv = uvType == VertexComponentType.Half2
                                ? ToVector2(vertices.GetHalf2(i, uvComponent))
                                : vertices.GetVector2(i, uvComponent);
                            writer.Write(uv.X); writer.Write(-uv.Y);
                        }
                    }
                    for (var i = 0; i < indexCount; i++) writer.Write((uint)indices[i]);
                    stats.Meshes++;
                    stats.Vertices += vertexCount;
                    stats.Triangles += indexCount / 3;
                    meshIndex++;
                }
                var skeleton = visibleMeshes.Select(x => x.OwnerDrawable?.Skeleton).FirstOrDefault(x => x?.Bones?.Items != null);
                var bones = skeleton?.Bones?.Items;
                writer.Write(bones?.Length ?? 0);
                if (bones != null)
                {
                    skeleton.ResetBoneTransforms();
                    foreach (var bone in bones)
                    {
                        var p = bone.AnimTransform.TranslationVector;
                        writer.Write(bone.Name ?? "Bone");
                        writer.Write(bone.ParentIndex);
                        if (propCorrection) { writer.Write(p.Z); writer.Write(p.X); writer.Write(p.Y); }
                        else { writer.Write(p.X); writer.Write(p.Z); writer.Write(-p.Y); }
                    }
                }
            }
            return stats;
        }

        internal static string ExportTexture(Texture texture, string directory, string fileName)
        {
            if (texture == null || string.IsNullOrEmpty(directory)) return null;
            try
            {
                var pixels = DDSIO.GetPixels(texture, 0);
                if (pixels == null || pixels.Length < texture.Width * texture.Height * 4) return null;
                var path = Path.Combine(directory, fileName);
                using (var bitmap = new Bitmap(texture.Width, texture.Height, PixelFormat.Format32bppArgb))
                {
                    var bounds = new System.Drawing.Rectangle(0, 0, bitmap.Width, bitmap.Height);
                    var data = bitmap.LockBits(bounds, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                    try { Marshal.Copy(pixels, 0, data.Scan0, bitmap.Width * bitmap.Height * 4); }
                    finally { bitmap.UnlockBits(data); }
                    bitmap.Save(path, ImageFormat.Png);
                }
                return fileName;
            }
            catch { return null; }
        }

        private static bool IsColourTextureName(string name)
        {
            name = name ?? string.Empty;
            if (name.IndexOf("normal", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("spec", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("bump", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return name.IndexOf("diff", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("albedo", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("base", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("colour", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("color", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsDiffuseSampler(string name) => !string.IsNullOrWhiteSpace(name) &&
            (name.StartsWith("DiffuseSampler", StringComparison.OrdinalIgnoreCase) || name.Equals("BaseSampler", StringComparison.OrdinalIgnoreCase) || name.Equals("ColorSampler", StringComparison.OrdinalIgnoreCase));

        private static float GetEmissiveStrength(ShaderFX shader)
        {
            var parameters = shader?.ParametersList?.Parameters; var hashes = shader?.ParametersList?.Hashes;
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
                case 179247185: case 1314864030: case 1478174766: case 3733846327: case 3174327089:
                case 1436689415: case 3924045432: case 837003310: case 485710087: case 2055615352: case 15603050:
                    return 1;
                default: return 0;
            }
        }

        private static int FindFirstComponent(uint flags, int first, int last)
        {
            for (var component = first; component <= last; component++)
                if ((flags & (1u << component)) != 0) return component;
            return -1;
        }

        private static Vector3 ToVector3(Vector4 value) => new Vector3(value.X, value.Y, value.Z);
        private static Vector2 ToVector2(Half2 value) => new Vector2((float)value.X, (float)value.Y);

        private static SkinContext CreateSkinContext(ModelViewerMeshItem item)
        {
            var model = item.Model;
            var skeleton = item.OwnerDrawable?.Skeleton;
            if (model == null || skeleton?.Bones?.Items == null) return null;
            skeleton.ResetBoneTransforms();
            var palette = skeleton.BoneTransforms;
            if (palette == null || palette.Length == 0) return null;

            if (model.HasSkin > 0)
            {
                var boneIds = item.Geometry?.BoneIds;
                if (boneIds != null && boneIds.Length > 0)
                {
                    var remapped = new Matrix3_s[boneIds.Length];
                    for (var i = 0; i < boneIds.Length; i++)
                        remapped[i] = boneIds[i] < palette.Length ? palette[boneIds[i]] : IdentityMatrix();
                    palette = remapped;
                }
                return new SkinContext(palette, true, Matrix.Identity);
            }

            var boneIndex = model.BoneIndex;
            var modelTransform = boneIndex < skeleton.Bones.Items.Length ? skeleton.Bones.Items[boneIndex].AnimTransform : Matrix.Identity;
            return new SkinContext(null, false, modelTransform);
        }

        private static Matrix3_s IdentityMatrix() => new Matrix3_s(new[] { 1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f, 0f });

        private sealed class SkinContext
        {
            private readonly Matrix3_s[] palette;
            private readonly bool skinned;
            private readonly Matrix modelTransform;
            public SkinContext(Matrix3_s[] palette, bool skinned, Matrix modelTransform) { this.palette = palette; this.skinned = skinned; this.modelTransform = modelTransform; }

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

    internal sealed class SceneExportStats
    {
        public int Meshes;
        public int Vertices;
        public int Triangles;
    }
}
