using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal sealed class NativeModelScene
    {
        public string AppliedYtdName { get; set; }
        public string AppliedYtdTextureName { get; set; }
        public List<NativeMesh> Meshes { get; } = new List<NativeMesh>();
        public List<NativeBone> Bones { get; } = new List<NativeBone>();
        public Dictionary<string, NativeTexturePixels> EmbeddedTextures { get; } = new Dictionary<string, NativeTexturePixels>(StringComparer.OrdinalIgnoreCase);
        public string DirectoryPath { get; internal set; }
        public bool IsPropOrientationCorrected { get; internal set; }
        public bool HasPedMounted { get; internal set; }
        public Vector3 PedPlacementOffset { get; internal set; }
        public bool IsFragment { get; internal set; }
        public bool IsVehicleFragment { get; internal set; }
        public bool IsWorld { get; internal set; }
        public bool IsWeapon { get; internal set; }
        public CodeWalker.GameFiles.Skeleton NativeSkeletonTemplate { get; internal set; }
        public Dictionary<string, Vector3> BonePivotsYUp { get; } = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Matrix4x4> BoneMatricesGta { get; } = new Dictionary<string, Matrix4x4>(StringComparer.OrdinalIgnoreCase);
        public int VertexCount { get; internal set; }
        public int TriangleCount { get; internal set; }

        public static NativeModelScene Load(string path, CancellationToken cancellationToken = default)
        {
            var scene = new NativeModelScene();
            scene.DirectoryPath = Path.GetDirectoryName(Path.GetFullPath(path));
            using var rawStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            using var stream = new BufferedStream(rawStream, 65536);
            using var reader = new BinaryReader(stream, Encoding.UTF8, false);
            if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "RPFS") throw new InvalidDataException("Неверный формат native scene");
            var version = reader.ReadInt32();
            if (version < 1 || version > 7) throw new InvalidDataException("Неподдерживаемая версия native scene: " + version);
            if (version >= 7) scene.IsPropOrientationCorrected = reader.ReadBoolean();
            var meshCount = reader.ReadInt32();
            scene.Meshes.Capacity = Math.Max(0, meshCount);

            for (var m = 0; m < meshCount; m++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mesh = new NativeMesh { Name = reader.ReadString(), Material = reader.ReadString() };
                if (version >= 5)
                {
                    mesh.Shader = reader.ReadString();
                    if (version >= 6)
                    {
                        mesh.ShaderFileName = reader.ReadString(); mesh.ShaderFileHash = reader.ReadUInt32(); mesh.RenderBucket = reader.ReadByte();
                        mesh.ShaderBucket = reader.ReadString(); mesh.EmissiveStrength = reader.ReadSingle();
                    }
                    var textureCount = reader.ReadInt32();
                    for (var textureIndex = 0; textureIndex < textureCount; textureIndex++)
                    {
                        var texture = new NativeTextureReference();
                        if (version >= 6) { texture.SamplerName = reader.ReadString(); texture.SamplerHash = reader.ReadUInt32(); }
                        texture.Name = reader.ReadString(); texture.Source = reader.ReadString(); texture.Status = reader.ReadString();
                        texture.Format = reader.ReadString(); texture.Dimensions = reader.ReadString(); texture.FileName = reader.ReadString(); mesh.Textures.Add(texture);
                    }
                }
                if (version >= 2) mesh.TextureFile = reader.ReadString();
                if (version >= 3) mesh.LodName = reader.ReadString();
                var vertexCount = reader.ReadInt32();
                var indexCount = reader.ReadInt32();
                var hasNormals = reader.ReadBoolean();
                var hasUv = reader.ReadBoolean();
                mesh.Positions = ReadUnmanagedArray<Vector3>(reader, vertexCount);
                mesh.Normals = hasNormals ? ReadUnmanagedArray<Vector3>(reader, vertexCount) : new Vector3[vertexCount];
                mesh.Uv = hasUv ? ReadUnmanagedArray<Vector2>(reader, vertexCount) : new Vector2[vertexCount];
                mesh.Indices = ReadUnmanagedArray<uint>(reader, indexCount);
                scene.Meshes.Add(mesh);
                scene.VertexCount += vertexCount;
                scene.TriangleCount += indexCount / 3;
            }
            if (version >= 4)
            {
                var boneCount = reader.ReadInt32();
                scene.Bones.Capacity = Math.Max(0, boneCount);
                for (var i = 0; i < boneCount; i++) scene.Bones.Add(new NativeBone
                {
                    Name = reader.ReadString(), ParentIndex = reader.ReadInt16(),
                    Position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle())
                });
            }
            return scene;
        }

        private static T[] ReadUnmanagedArray<T>(BinaryReader reader, int count) where T : unmanaged
        {
            if (count <= 0) return Array.Empty<T>();
            var values = new T[count];
            var bytes = MemoryMarshal.AsBytes(values.AsSpan());
            var offset = 0;
            while (offset < bytes.Length)
            {
                var read = reader.Read(bytes.Slice(offset));
                if (read <= 0) throw new EndOfStreamException("Неожиданный конец файла native scene");
                offset += read;
            }
            return values;
        }
    }

    internal sealed class NativeMesh
    {
        public string Name { get; set; }
        public string Material { get; set; }
        public string Shader { get; set; }
        public string ShaderFileName { get; set; }
        public uint ShaderFileHash { get; set; }
        public byte RenderBucket { get; set; }
        public string ShaderBucket { get; set; } = "Basic";
        public float EmissiveStrength { get; set; }
        public string TextureFile { get; set; }
        public List<NativeTextureReference> Textures { get; } = new List<NativeTextureReference>();
        public string LodName { get; set; } = "High";
        public string DrawableName { get; set; }
        public uint DrawableHash { get; set; }
        public string ComponentName { get; set; }
        public bool IsPedMesh { get; set; }
        public string BoneName { get; set; } = string.Empty;
        public string PartGroup { get; set; } = string.Empty;
        public Vector3 PartPivot { get; set; }
        public bool IsVehiclePaint { get; set; }
        public bool IsHitboxMesh { get; set; }
        public bool IsTuningModMesh { get; set; }
        public string TuningModCategory { get; set; } = string.Empty;
        public bool IsWeaponAttachment { get; set; }
        public string WeaponAttachmentCategory { get; set; } = string.Empty;
        public bool IsDynamicSkinned { get; set; }
        public ushort[] SkinBoneIndices { get; set; }
        public ushort[] SkinBoneTags { get; set; }
        public bool SkinIndicesAreTags { get; set; }
        public float[] SkinBoneWeights { get; set; }
        public string PedPropBoneName { get; set; } = string.Empty;
        public Vector3[] Positions { get; set; }
        public Vector3[] Normals { get; set; }
        public Vector3[] GtaPositions { get; set; }
        public Vector3[] GtaNormals { get; set; }
        public Vector2[] Uv { get; set; }
        public uint[] Indices { get; set; }
    }

    internal sealed class NativeTextureReference
    {
        public string Name { get; set; }
        public string SamplerName { get; set; }
        public uint SamplerHash { get; set; }
        public string Source { get; set; }
        public string Status { get; set; }
        public string Format { get; set; }
        public string Dimensions { get; set; }
        public string FileName { get; set; }
        public Texture ResolvedTexture { get; set; }
    }

    internal sealed class NativeTexturePixels
    {
        public NativeTexturePixels(int width, int height, byte[] pixels)
        {
            Width = width;
            Height = height;
            Pixels = pixels;
        }

        public int Width { get; }
        public int Height { get; }
        public byte[] Pixels { get; }
    }

    internal sealed class NativeBone
    {
        public string Name { get; set; }
        public short ParentIndex { get; set; }
        public uint Tag { get; set; }
        public Vector3 Position { get; set; }
    }
}
