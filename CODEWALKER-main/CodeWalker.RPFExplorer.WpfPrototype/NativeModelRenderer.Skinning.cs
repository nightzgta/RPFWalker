using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal sealed partial class NativeModelRenderer
    {
        // Keep this in sync with the shader's palette declaration. D3D11 permits up to 64 KiB.
        private const int MaxGpuBones = 512;
        private const string SkinShaderSource = @"
cbuffer PedSkin : register(b2) {
    row_major float4x4 skinMatrices[512];
    float4 skinOffsetScale;
};
struct SkinInput {
    float3 position : POSITION;
    float3 normal : NORMAL;
    float2 uv : TEXCOORD0;
    uint4 bones : BLENDINDICES;
    float4 weights : BLENDWEIGHT;
};
PSInput VSSkin(SkinInput input) {
    float3 position = 0;
    float3 normal = 0;
    [unroll] for (uint k = 0; k < 4; ++k) {
        float weight = input.weights[k];
        if (weight <= 0.0001f) continue;
        row_major float4x4 skin = skinMatrices[input.bones[k]];
        position += mul(float4(input.position, 1), skin).xyz * weight;
        normal += mul(float4(input.normal, 0), skin).xyz * weight;
    }
    VSInput vertex;
    vertex.position = (float3(position.x, position.z, -position.y) + skinOffsetScale.xyz) * skinOffsetScale.w;
    vertex.normal = dot(normal, normal) > 1e-6f ? float3(normal.x, normal.z, -normal.y) : float3(0, 1, 0);
    vertex.uv = input.uv;
    return VSMain(vertex);
}";

        private ID3D11VertexShader skinShader;
        private ID3D11InputLayout skinInputLayout;
        private ID3D11Buffer skinPalette;
        private readonly Matrix4x4[] skinConstants = new Matrix4x4[MaxGpuBones + 1];
        private bool skinPaletteDirty;

        private void CreateSkinPipeline(byte[] shader)
        {
            skinShader = device.CreateVertexShader(shader);
            skinInputLayout = device.CreateInputLayout(new[]
            {
                new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                new InputElementDescription("NORMAL", 0, Format.R32G32B32_Float, 12, 0),
                new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 24, 0),
                new InputElementDescription("BLENDINDICES", 0, Format.R16G16B16A16_UInt, 32, 0),
                new InputElementDescription("BLENDWEIGHT", 0, Format.R32G32B32A32_Float, 40, 0)
            }, shader);
            skinPalette = device.CreateBuffer((uint)(skinConstants.Length * Marshal.SizeOf<Matrix4x4>()), BindFlags.ConstantBuffer);
        }

        private void DisposeSkinPipeline()
        {
            skinPalette?.Dispose();
            skinInputLayout?.Dispose();
            skinShader?.Dispose();
            skinPalette = null;
            skinInputLayout = null;
            skinShader = null;
            skinPaletteDirty = false;
        }

        internal bool SetPedSkinPalette(SharpDX.Matrix[] transforms, Vector3 placement)
        {
            if (skinPalette == null || transforms.Length is 0 or > MaxGpuBones) return false;
            for (var i = 0; i < transforms.Length; i++)
            {
                var matrix = transforms[i];
                skinConstants[i] = new Matrix4x4(
                    matrix.M11, matrix.M12, matrix.M13, matrix.M14,
                    matrix.M21, matrix.M22, matrix.M23, matrix.M24,
                    matrix.M31, matrix.M32, matrix.M33, matrix.M34,
                    matrix.M41, matrix.M42, matrix.M43, matrix.M44);
            }
            var offset = placement - normalizationCenter;
            skinConstants[MaxGpuBones].M11 = offset.X;
            skinConstants[MaxGpuBones].M12 = offset.Y;
            skinConstants[MaxGpuBones].M13 = offset.Z;
            skinConstants[MaxGpuBones].M14 = normalizationScale;
            skinPaletteDirty = true;
            RequestFrame();
            return true;
        }

        internal bool SetGpuSkinnedMesh(int meshIndex, NativeMesh source, int boneCount)
        {
            if ((uint)meshIndex >= (uint)gpuMeshes.Count) return false;
            var gpu = gpuMeshes[meshIndex];
            var positions = source.GtaPositions;
            if (gpu.BaseVertices.Length != positions.Length || source.SkinBoneIndices.Length != positions.Length * 4 ||
                source.SkinBoneWeights.Length != positions.Length * 4) return false;

            if (!ReferenceEquals(gpu.SkinSource, source) || gpu.SkinBoneCount != boneCount)
            {
                var vertices = new SkinVertex[positions.Length];
                var joints = source.SkinBoneIndices;
                var weights = source.SkinBoneWeights;
                var normals = source.GtaNormals;
                for (var i = 0; i < vertices.Length; i++)
                {
                    var offset = i * 4;
                    var normal = normals != null && i < normals.Length ? normals[i] : Vector3.UnitZ;
                    vertices[i] = new SkinVertex(positions[i], normal, gpu.BaseVertices[i].Uv,
                        ValidJoint(offset), ValidJoint(offset + 1), ValidJoint(offset + 2), ValidJoint(offset + 3),
                        new Vector4(weights[offset], weights[offset + 1], weights[offset + 2], weights[offset + 3]));
                }
                if (vertices.Length == 0) return false;
                gpu.SkinVertexBuffer?.Dispose();
                gpu.SkinVertexBuffer = device.CreateBuffer(vertices, BindFlags.VertexBuffer);
                gpu.SkinSource = source;
                gpu.SkinBoneCount = boneCount;

                ushort ValidJoint(int offset) => joints[offset] < boneCount ? joints[offset] : (ushort)0;
            }
            gpu.UseGpuSkinning = true;
            return true;
        }

        private void BindMeshVertices(ID3D11DeviceContext context, GpuMesh mesh, ref bool skinPipelineBound)
        {
            var usesSkin = mesh.UseGpuSkinning;
            if (usesSkin != skinPipelineBound)
            {
                skinPipelineBound = usesSkin;
                context.IASetInputLayout(usesSkin ? skinInputLayout : inputLayout);
                context.VSSetShader(usesSkin ? skinShader : vertexShader);
            }
            if (usesSkin)
            {
                if (skinPaletteDirty)
                {
                    context.UpdateSubresource(skinConstants, skinPalette);
                    skinPaletteDirty = false;
                }
                context.VSSetConstantBuffer(2, skinPalette);
                context.IASetVertexBuffer(0, mesh.SkinVertexBuffer, (uint)Marshal.SizeOf<SkinVertex>());
            }
            else context.IASetVertexBuffer(0, mesh.VertexBuffer, (uint)Marshal.SizeOf<NativeVertex>());
        }

        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct SkinVertex(
            Vector3 Position, Vector3 Normal, Vector2 Uv,
            ushort Joint0, ushort Joint1, ushort Joint2, ushort Joint3, Vector4 Weights);
    }
}
