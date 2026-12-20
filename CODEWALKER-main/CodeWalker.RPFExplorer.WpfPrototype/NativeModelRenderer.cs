using CodeWalker.ModernImaging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using CodeWalker.RpfExplorer.WpfPrototype.Rendering;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal sealed partial class NativeModelRenderer : IDisposable
    {
        private const string ShaderSource = @"
cbuffer Camera : register(b0) { row_major float4x4 transform; row_major float4x4 modelTransform; };
struct VSInput { float3 position : POSITION; float3 normal : NORMAL; float2 uv : TEXCOORD0; };
struct PSInput { float4 position : SV_POSITION; float3 worldPosition : TEXCOORD1; float3 normal : NORMAL; float2 uv : TEXCOORD0; };
PSInput VSMain(VSInput input) {
    PSInput o;
    float4 wp = mul(float4(input.position, 1), modelTransform);
    o.position = mul(wp, transform);
    o.worldPosition = wp.xyz;
    o.normal = normalize(mul(input.normal, (float3x3)modelTransform));
    o.uv = input.uv;
    return o;
}
Texture2D diffuseMap : register(t0); Texture2D normalMap : register(t1); Texture2D specMap : register(t2); Texture2D detailMap : register(t3); Texture2D maskMap : register(t4); Texture2D environmentMap : register(t5); SamplerState diffuseSampler : register(s0);
cbuffer Lighting : register(b1) {
    float4 keyDirIntensity;
    float4 keyColor;
    float4 fillDirIntensity;
    float4 fillColor;
    float4 rimDirIntensity;
    float4 rimColor;
    float4 hemiSky;
    float4 hemiGround; // rgb = irradiance, w = optional world-space cut height
    float4 cameraPos;
    float4 materialFlags;
    float4 effects;
    float4 samplerFlags;
    float4 pbrParams;
};
static const float PI = 3.14159265f;
float3 NeutralToneMapping(float3 color) {
    const float startCompression = 0.76f;
    const float desaturation = 0.15f;
    float x = min(color.r, min(color.g, color.b));
    float offset = x < 0.08f ? x - 6.25f * x * x : 0.04f;
    color -= offset;
    float peak = max(color.r, max(color.g, color.b));
    if (peak < startCompression) return max(color, 0.0f);
    const float d = 1.0f - startCompression;
    float newPeak = 1.0f - d * d / (peak + d - startCompression);
    color *= newPeak / max(peak, 1e-6f);
    float g = 1.0f - 1.0f / (desaturation * (peak - newPeak) + 1.0f);
    return saturate(lerp(color, float3(newPeak, newPeak, newPeak), g));
}
float3 LinearToSrgb(float3 c) {
    c = saturate(c);
    float3 lo = c * 12.92f;
    float3 hi = 1.055f * pow(max(c, 1e-6f), 1.0f / 2.4f) - 0.055f;
    return lerp(lo, hi, step(0.0031308f, c));
}
float3 EnvBRDFApprox(float3 f0, float roughness, float NdotV) {
    const float4 c0 = float4(-1.0f, -0.0275f, -0.572f, 0.022f);
    const float4 c1 = float4(1.0f, 0.0425f, 1.04f, -0.04f);
    float4 r = roughness * c0 + c1;
    float a004 = min(r.x * r.x, exp2(-9.28f * NdotV)) * r.x + r.y;
    float2 AB = float2(-1.04f, 1.04f) * a004 + r.zw;
    return f0 * AB.x + AB.y;
}
float DistributionGGX(float NdotH, float a2) {
    float d = (NdotH * NdotH) * (a2 - 1.0f) + 1.0f;
    return a2 / (PI * max(d * d, 1e-6f));
}
float VisSmithGGX(float NdotV, float NdotL, float a2) {
    float ggxV = NdotL * sqrt(max(NdotV * NdotV * (1.0f - a2) + a2, 1e-6f));
    float ggxL = NdotV * sqrt(max(NdotL * NdotL * (1.0f - a2) + a2, 1e-6f));
    return 0.5f / max(ggxV + ggxL, 1e-5f);
}
float3 EvalDirectLight(float3 n, float3 v, float3 l, float3 lightRgb, float intensity, float3 diffuseColor, float3 f0, float a2) {
    if (intensity <= 0.0001f) return 0.0f;
    float NdotL = saturate(dot(n, l));
    if (NdotL <= 0.0001f) return 0.0f;
    float NdotV = max(saturate(dot(n, v)), 1e-4f);
    float3 h = normalize(l + v);
    float NdotH = saturate(dot(n, h));
    float VdotH = saturate(dot(v, h));
    float D = DistributionGGX(NdotH, a2);
    float Vis = VisSmithGGX(NdotV, NdotL, a2);
    float3 F = f0 + (1.0f - f0) * pow(1.0f - VdotH, 5.0f);
    float3 spec = (D * Vis) * F;
    float3 diff = diffuseColor * (1.0f / PI);
    return (diff + spec) * (lightRgb * (intensity * NdotL));
}
float3 EvalRoomEnv(float3 n, float3 v, float3 diffuseColor, float3 f0, float roughness, float envIntensity) {
    if (envIntensity <= 0.0001f) return 0.0f;
    float3 baseDiff = lerp(float3(0.24f, 0.24f, 0.25f), float3(0.86f, 0.87f, 0.90f), saturate(n.y * 0.5f + 0.5f)) * 0.58f;
    const float3 pDirs[6] = {
        float3(0.00f, 1.00f, 0.00f),
        float3(-0.03f, 0.52f, 0.85f),
        float3(-0.69f, 0.62f, 0.35f),
        float3(-0.63f, 0.71f, -0.32f),
        float3(0.77f, 0.63f, -0.09f),
        float3(0.18f, 0.66f, -0.73f)
    };
    const float pWeights[6] = { 0.45f, 0.40f, 0.36f, 0.36f, 0.24f, 0.24f };
    float3 softboxDiff = 0.0f;
    float3 softboxSpec = 0.0f;
    float3 r = reflect(-v, n);
    float specExp = lerp(30.0f, 2.8f, roughness * roughness);
    float normFactor = lerp(1.1f, 0.38f, roughness);
    [unroll]
    for (int i = 0; i < 6; i++) {
        float wrap = saturate(dot(n, pDirs[i]) * 0.52f + 0.48f);
        softboxDiff += pWeights[i] * wrap;
        float rDot = saturate(dot(r, pDirs[i]));
        softboxSpec += pWeights[i] * pow(rDot, specExp) * normFactor;
    }
    float3 envDiff = (baseDiff + softboxDiff * 0.46f) * (diffuseColor * (1.0f / PI));
    float3 baseSpec = lerp(float3(0.22f, 0.22f, 0.24f), float3(0.75f, 0.76f, 0.79f), saturate(r.y * 0.5f + 0.5f)) * 0.48f;
    float NdotV = max(saturate(dot(n, v)), 0.04f);
    float3 brdf = EnvBRDFApprox(f0, roughness, NdotV);
    float3 envSpec = (baseSpec + softboxSpec) * brdf;
    return (envDiff + envSpec) * envIntensity;
}
float4 PSMain(PSInput input) : SV_TARGET {
    clip(hemiGround.w - input.worldPosition.y);
    float3 n = normalize(input.normal);
    float3 viewDir = normalize(cameraPos.xyz - input.worldPosition);
    if (dot(n, viewDir) < 0) n = -n;
    int displayMode = (int)cameraPos.w;
    if (displayMode == 4) return float4(0.39f, 0.65f, 1.0f, 1.0f);
    if (displayMode == 5) return float4(float3(0.77f, 0.79f, 0.83f) * (0.32f + 0.68f * saturate(dot(n, viewDir))), 1.0f);
    if (displayMode == 1) return float4(diffuseMap.Sample(diffuseSampler, input.uv).rgb, 1.0f);
    if (displayMode == 3) {
        float alpha = diffuseMap.Sample(diffuseSampler, input.uv).a;
        return float4(alpha, alpha, alpha, 1.0f);
    }
    float3 strand = 0;
    if (materialFlags.x > .5 || effects.z > .5) {
        float3 dp1 = ddx(input.worldPosition);
        float3 dp2 = ddy(input.worldPosition);
        float2 duv1 = ddx(input.uv);
        float2 duv2 = ddy(input.uv);
        float3 dp2perp = cross(dp2, n);
        float3 dp1perp = cross(n, dp1);
        float3 T = dp2perp * duv1.x + dp1perp * duv2.x;
        float3 B = dp2perp * duv1.y + dp1perp * duv2.y;
        float maxLenSq = max(dot(T, T), dot(B, B));
        // Screen derivatives on small UV islands are much smaller than a texel.
        if (effects.z > .5 && dot(B,B) > 1e-20f) strand = normalize(B);
        if (materialFlags.x > .5 && maxLenSq > (effects.z > .5 ? 1e-20f : 1e-6f)) {
            float invmax = rsqrt(maxLenSq);
            float2 mapXY = (normalMap.Sample(diffuseSampler, input.uv).xy * 2.0f - 1.0f) * pbrParams.y;
            float lenXY = length(mapXY);
            if (lenXY > 0.94f) mapXY *= (0.94f / lenXY);
            float mapZ = sqrt(saturate(1.0f - dot(mapXY, mapXY)));
            n = normalize(mapXY.x * (T * invmax) + mapXY.y * (B * invmax) + mapZ * n);
        }
    }

    if (displayMode == 2) return float4(n * 0.5f + 0.5f, 1.0f);
    float4 albedo = diffuseMap.Sample(diffuseSampler, input.uv);
    if (effects.w > 1.5f) {
        // Dirt decals pack independent masks in RGB, not visible base colour.
        float dirt = max(albedo.r, max(albedo.g, albedo.b));
        albedo = float4(.045f, .036f, .027f, .52f * dirt);
    }
    if (samplerFlags.w > 0.5f && samplerFlags.w < 1.5f) {
        albedo = float4(0.10f, 0.13f, 0.17f, 0.24f);
    }
    if (samplerFlags.x > .5) {
        float3 detail = detailMap.Sample(diffuseSampler, input.uv * 4).rgb;
        albedo.rgb *= lerp(1, detail * 2, .42);
    }
    float cutoff = pbrParams.w > 0.001f ? pbrParams.w : (materialFlags.w > .5 ? 0.40f : 0.0f);
    if (cutoff > 0.001f) clip(albedo.a - cutoff);

    // Dense strands write depth first, then blend only the translucent fringe.
    if (effects.z > 1.5f && albedo.a >= .83f) discard;
    float specSample = materialFlags.y > .5 ? specMap.Sample(diffuseSampler, input.uv).r : 0.0f;
    float roughness = materialFlags.y > .5
        ? clamp(lerp(pbrParams.x, 0.34f, specSample * 0.72f), 0.25f, 0.95f)
        : pbrParams.x;
    float alpha = roughness * roughness;
    float a2 = max(alpha * alpha, 0.002f);
    float3 f0 = lerp(float3(0.04f, 0.04f, 0.04f), float3(0.068f, 0.068f, 0.068f), specSample);

    float hemiT = n.y * .5f + .5f;
    float3 hemiIrradiance = lerp(hemiGround.rgb, hemiSky.rgb, hemiT) * hemiSky.w;
    float3 colour = albedo.rgb * (hemiIrradiance * (1.0f / PI));

    colour += EvalDirectLight(n, viewDir, normalize(keyDirIntensity.xyz), keyColor.rgb, keyDirIntensity.w, albedo.rgb, f0, a2);
    colour += EvalDirectLight(n, viewDir, normalize(fillDirIntensity.xyz), fillColor.rgb, fillDirIntensity.w, albedo.rgb, f0, a2);
    colour += EvalDirectLight(n, viewDir, normalize(rimDirIntensity.xyz), rimColor.rgb, rimDirIntensity.w, albedo.rgb, f0, a2);
    colour += EvalRoomEnv(n, viewDir, albedo.rgb, f0, roughness, pbrParams.z);

    if (effects.z > .5) {
        float3 h = normalize(viewDir + normalize(keyDirIntensity.xyz));
        float longitudinal = dot(strand, h);
        float highlight = pow(saturate(1.0f - longitudinal * longitudinal), 22.0f);
        float wrap = saturate(.5f + .5f * dot(n, normalize(keyDirIntensity.xyz)));
        float rim = pow(1.0f - saturate(dot(n,viewDir)), 3.0f);
        colour += albedo.rgb * (.24f + .28f * wrap + .35f * rim);
        colour += keyColor.rgb * (.008f + .045f * specSample) * highlight * wrap * dot(strand,strand);
    }
    if (samplerFlags.z > .5 && effects.x > 0.0f) {
        float mask = samplerFlags.y > .5 ? maskMap.Sample(diffuseSampler, input.uv).r : 1.0f;
        float fresnel = pow(1.0f - saturate(abs(dot(n, viewDir))), 3.0f) * effects.x * mask;
        float3 envTex = environmentMap.Sample(diffuseSampler, float2(.5f + n.x * .5f, .5f - n.y * .5f)).rgb;
        colour += envTex * fresnel * 0.45f;
    }

    colour += albedo.rgb * materialFlags.z;
    if (effects.w > .5) colour = max(colour, albedo.rgb * 0.38f);
    if (samplerFlags.w > 1.5f) {
        float maxC = max(albedo.r, max(albedo.g, albedo.b));
        float chroma = maxC - min(albedo.r, min(albedo.g, albedo.b));
        float reticle = saturate(max((chroma - 0.12f) * 3.2f, (maxC - 0.35f) * 2.5f));
        colour += albedo.rgb * (2.2f * reticle);
        colour = NeutralToneMapping(colour * keyColor.w);
        colour = LinearToSrgb(colour);
        float glassAlpha = lerp(0.18f, saturate(max(albedo.a, 0.88f)), reticle);
        return float4(colour, glassAlpha);
    }
    colour = NeutralToneMapping(colour * keyColor.w);
    colour = LinearToSrgb(colour);
    float outAlpha = (effects.y > .5 || materialFlags.w > .5 || effects.z > .5) ? saturate(albedo.a) : 1.0f;
    return float4(colour, outAlpha);
}";
        private const string LineShaderSource = @"
cbuffer Camera : register(b0) { row_major float4x4 transform; };
cbuffer GridData : register(b1) { float4 gridCameraPos; float4 gridFocusPos; float4 gridTheme; };
struct VSColoredLineIn { float3 position : POSITION; float4 color : COLOR0; };
struct PSColoredLineIn { float4 position : SV_POSITION; float3 worldPos : TEXCOORD0; float4 color : COLOR0; };
PSColoredLineIn VSColoredLine(VSColoredLineIn input) {
    PSColoredLineIn o;
    o.position = mul(float4(input.position, 1), transform);
    o.worldPos = input.position;
    o.color = input.color;
    return o;
}
float4 PSGridFade(PSColoredLineIn input) : SV_TARGET {
    float2 xz = input.worldPos.xz;
    float camDist = length(xz - gridFocusPos.xz);
    float3 viewRay = gridCameraPos.xyz - input.worldPos;
    float absViewY = abs(viewRay.y) / max(length(viewRay), 1e-4f);
    float angleFade = smoothstep(0.015f, 0.14f, absViewY);
    float scaleStep = gridTheme.w > 0.5f ? gridTheme.w : 1.0f;

    float2 minorCoord = xz / (0.25f * scaleStep);
    float2 minorDeriv = max(fwidth(minorCoord), float2(1e-4f, 1e-4f));
    float2 minorGrid = abs(frac(minorCoord - 0.5f) - 0.5f) / minorDeriv;
    float minorLine = 1.0f - min(min(minorGrid.x, minorGrid.y), 1.0f);

    float2 majorCoord = xz / (1.0f * scaleStep);
    float2 majorDeriv = max(fwidth(majorCoord), float2(1e-4f, 1e-4f));
    float2 majorGrid = abs(frac(majorCoord - 0.5f) - 0.5f) / majorDeriv;
    float majorLine = 1.0f - min(min(majorGrid.x, majorGrid.y), 1.0f);

    float2 derivWorld = max(fwidth(xz), float2(1e-4f, 1e-4f));
    float axisX = 1.0f - min(abs(xz.y) / (derivWorld.y * 1.15f), 1.0f);
    float axisZ = 1.0f - min(abs(xz.x) / (derivWorld.x * 1.15f), 1.0f);

    float minorFade = (1.0f - smoothstep(3.5f * scaleStep, 12.0f * scaleStep, camDist)) * angleFade;
    float majorFade = (1.0f - smoothstep(9.0f * scaleStep, 46.0f * scaleStep, camDist)) * angleFade;
    float axisFade = (1.0f - smoothstep(14.0f * scaleStep, 60.0f * scaleStep, camDist)) * angleFade;

    float minorAlpha = minorLine * 0.085f * minorFade;
    float majorAlpha = majorLine * 0.19f * majorFade;
    float axisXAlpha = axisX * 0.38f * axisFade;
    float axisZAlpha = axisZ * 0.38f * axisFade;

    float3 gridBaseColor = gridTheme.rgb;
    float3 col = gridBaseColor;
    float a = max(minorAlpha, majorAlpha);
    if (axisXAlpha > a) {
        col = float3(0.74f, 0.30f, 0.32f);
        a = axisXAlpha;
    }
    if (axisZAlpha > a) {
        col = float3(0.30f, 0.54f, 0.78f);
        a = axisZAlpha;
    }
    if (a < 0.003f) discard;
    return float4(col, a);
}
float4 PSContactShadow(PSColoredLineIn input) : SV_TARGET {
    float2 centered = input.color.xy * 2.0f - 1.0f;
    float d = length(centered);
    float a = pow(saturate(1.0f - d), 1.65f) * input.color.a;
    return float4(0.0f, 0.0f, 0.0f, a);
}
struct PSBackdropIn { float4 position : SV_POSITION; float2 uv : TEXCOORD0; };
PSBackdropIn VSBackdrop(uint id : SV_VertexID) {
    PSBackdropIn o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.position = float4(uv * float2(2.0f, -2.0f) + float2(-1.0f, 1.0f), 0.9999f, 1.0f);
    o.uv = uv;
    return o;
}
float4 PSBackdrop(PSBackdropIn input) : SV_TARGET {
    float2 d = (input.uv - float2(0.5f, 0.44f)) * float2(1.45f, 1.25f);
    float glow = saturate(1.0f - dot(d, d) * 0.95f);
    float3 darkEdge = float3(0.055f, 0.056f, 0.062f);
    float3 studioMid = float3(0.118f, 0.124f, 0.138f);
    return float4(lerp(darkEdge, studioMid, glow * glow), 1.0f);
}
float4 VSLine(float3 position : POSITION) : SV_POSITION { return mul(float4(position,1),transform); }
float4 PSBounds() : SV_TARGET { return float4(.88,.64,.16,1); }
struct VSSkelIn { float3 position : POSITION; float3 normal : NORMAL; float4 color : COLOR0; };
struct PSSkelIn { float4 position : SV_POSITION; float3 normal : NORMAL; float4 color : COLOR0; };
PSSkelIn VSSkeleton3D(VSSkelIn input) {
    PSSkelIn o;
    o.position = mul(float4(input.position, 1), transform);
    o.normal = input.normal;
    o.color = input.color;
    return o;
}
float4 PSSkeleton3D(PSSkelIn input) : SV_TARGET {
    float3 n = normalize(input.normal);
    float3 keyL = normalize(float3(0.45, 0.80, 0.38));
    float3 rimL = normalize(float3(-0.65, 0.35, -0.66));
    float ndl = saturate(abs(dot(n, keyL)) * 0.72 + saturate(dot(n, rimL)) * 0.25);
    float hemi = 0.42 + 0.30 * (n.y * 0.5 + 0.5);
    float3 lit = input.color.rgb * (hemi + ndl * 0.68);
    return float4(saturate(lit), input.color.a);
}
Texture2D particleTex : register(t0);
SamplerState particleSamp : register(s0);
struct VSParticleIn { float3 position : POSITION; float2 uv : TEXCOORD0; float4 col : COLOR0; };
struct PSParticleIn { float4 position : SV_POSITION; float2 uv : TEXCOORD0; float4 col : COLOR0; };
PSParticleIn VSParticle(VSParticleIn input) {
    PSParticleIn o;
    o.position = mul(float4(input.position, 1), transform);
    o.uv = input.uv;
    o.col = input.col;
    return o;
}
float4 PSParticle(PSParticleIn input) : SV_TARGET {
    float4 tex = particleTex.Sample(particleSamp, input.uv);
    float3 rgb = pow(max(tex.rgb * input.col.rgb, float3(0.0f, 0.0f, 0.0f)), 1.0f / 2.2f);
    float a = saturate(tex.a * input.col.a);
    if (a < 0.004f) discard;
    return float4(rgb, a);
}";

        private static readonly Lazy<CompiledShaderBytecodes> CachedShaders = new Lazy<CompiledShaderBytecodes>(CompileAllShaderBytecodes, LazyThreadSafetyMode.ExecutionAndPublication);
        private static int shaderWarmupScheduled;

        private readonly DrawingSurface surface;
        private readonly List<GpuMesh> gpuMeshes = new List<GpuMesh>();
        private readonly Dictionary<string, TextureGpuResource> sharedSceneTextures = new Dictionary<string, TextureGpuResource>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, TextureGpuResource> particleTextureCache = new Dictionary<string, TextureGpuResource>(StringComparer.OrdinalIgnoreCase);
        private IReadOnlyList<ParticleRenderBatch> particleBatches = Array.Empty<ParticleRenderBatch>();
        private ID3D11Buffer particleVertexBuffer;
        private int particleVertexCapacity;
        private TextureGpuResource fallbackParticleTexture;
        private GpuMesh[] sortedDrawOrder = Array.Empty<GpuMesh>();
        private PreparedModelScene preparedScene;
        private NativeModelScene scene;
        private ID3D11Device1 device;
        private ID3D11DeviceContext1 deviceContext;
        private ID3D11VertexShader vertexShader;
        private ID3D11PixelShader pixelShader;
        private ID3D11InputLayout inputLayout;
        private ID3D11Buffer cameraBuffer;
        private ID3D11Buffer lightingBuffer;
        private ID3D11Buffer gridCameraBuffer;
        private ID3D11Texture2D msaaColorTex;
        private ID3D11RenderTargetView msaaRtv;
        private ID3D11Texture2D msaaDepthTex;
        private ID3D11DepthStencilView msaaDsv;
        private int msaaSampleCount = 1;
        internal bool UseMultisampling { get; set; } = true;
        private readonly bool renderOnDemand;
        private int frameRequested = 1;
        private ID3D11Texture2D lastFrameTarget;
        private int msaaWidth;
        private int msaaHeight;
        private ID3D11Texture2D diffuseTexture;
        private ID3D11ShaderResourceView diffuseView;
        private ID3D11SamplerState sampler;
        private ID3D11RasterizerState solidState;
        private ID3D11RasterizerState solidBackCullState;
        private ID3D11RasterizerState wireState;
        private ID3D11BlendState alphaBlendState;
        private ID3D11BlendState additiveBlendState;
        private ID3D11DepthStencilState depthReadState;
        private ID3D11DepthStencilState depthDisabledState;
        private ID3D11VertexShader lineVertexShader;
        private ID3D11VertexShader coloredLineVertexShader;
        private ID3D11VertexShader skeleton3DVertexShader;
        private ID3D11VertexShader backdropVertexShader;
        private ID3D11VertexShader particleVertexShader;
        private ID3D11PixelShader gridPixelShader;
        private ID3D11PixelShader contactShadowPixelShader;
        private ID3D11PixelShader backdropPixelShader;
        private ID3D11PixelShader boundsPixelShader;
        private ID3D11PixelShader skeletonPixelShader;
        private ID3D11PixelShader particlePixelShader;
        private ID3D11InputLayout lineInputLayout;
        private ID3D11InputLayout coloredLineInputLayout;
        private ID3D11InputLayout skeleton3DInputLayout;
        private ID3D11InputLayout particleInputLayout;
        private ID3D11Buffer gridBuffer;
        private ID3D11Buffer contactShadowBuffer;
        private ID3D11Buffer boundsBuffer;
        private ID3D11Buffer skeletonBuffer;
        private uint gridVertexCount;
        private uint contactShadowVertexCount;
        private uint boundsVertexCount;
        private uint skeletonVertexCount;
        private const float DefaultYawRadians = 235f * MathF.PI / 180f;
        private const float PropYawRadians = 212f * MathF.PI / 180f;
        private const float PedYawRadians = 188f * MathF.PI / 180f;
        private const float DefaultPitchRadians = 6f * MathF.PI / 180f;
        private const float StudioFovRadians = ModelRenderCamera.DefaultFovRadians;
        internal const double StudioFovDegrees = StudioFovRadians * 180 / Math.PI;

        private bool showGrid = true;
        private bool cameraLight = true;
        private string lightingMode = "Studio";
        private string diffuseOverridePath;
        private bool wireframe;
        private bool showBounds;
        private bool showSkeleton;
        private bool showHitboxes;
        private readonly Dictionary<string, Matrix4x4> partGroupTransforms = new Dictionary<string, Matrix4x4>(StringComparer.OrdinalIgnoreCase);
        private (byte R, byte G, byte B)? customPaintRgb;
        private string activeLod = "High";
        private int materialDisplayMode;
        private bool isPropOrientationCorrected;
        private bool hasPedMounted;
        private float yaw = DefaultYawRadians;
        private float pitch = DefaultPitchRadians;
        private float distance = 3.65f;
        private float targetYaw = DefaultYawRadians;
        private float targetPitch = DefaultPitchRadians;
        private float targetDistance = 3.65f;
        private int alignedViewAxis;
        private bool orthographicView;
        private float exposure = 1.00f;
        private float lightIntensity = 1.90f;
        private float ambientIntensity = 0.45f;
        private float sunAzimuthDegrees = 38f;
        private float sunElevationDegrees = 48f;
        private Color4 backgroundColour = new Color4(0.102f, 0.102f, 0.106f, 1f);
        private bool transparentBackground;
        private Vector3 presetLightDirection = Vector3.Normalize(new Vector3(2.4f, 4.2f, 3.1f));
        private string materialFilter;
        private System.Windows.Point lastMouse;
        private bool rotating;
        private bool panning;
        private Vector3 cameraTarget;
        private Vector3 targetCameraTarget;
        private bool isInspectingModSpot;
        private bool modFlightActive;
        private const float ModInstallDurationSeconds = 0.36f;
        private Vector3 sceneBoundsCenter;
        private float sceneBoundsRadius = 1.0f;
        private Vector3 normalizationCenter;
        private float normalizationScale = 1;
        private NativeAnimationClip animation;
        private readonly Stopwatch cameraClock = Stopwatch.StartNew();
        private readonly Stopwatch animationClock = Stopwatch.StartNew();
        private readonly Stopwatch firstFrameWaitWatch = new Stopwatch();
        private bool awaitingFirstSceneFrame;
        private double pendingGpuUploadMs;
        private bool animationPlaying;
        private bool animationLoop = true;
        private float animationTime;
        private float animationSpeed = 1;
        private bool disposed;

        internal event Action<FirstFrameMetrics> FirstFrameRendered;
        internal double LastGpuUploadMs { get; private set; }
        internal bool IsInspectingModSpot => isInspectingModSpot;
        internal bool HasActiveVisualAnimations => modFlightActive || IsCameraDampingActive() || HasAnimatingTuningMods();
        internal Vector3 CurrentTargetPoint => targetCameraTarget;
        internal float CurrentTargetDistance => targetDistance;
        internal float DefaultFitDistance => ComputeDefaultFitDistance();
        internal int AlignedViewAxis => alignedViewAxis;
        internal bool IsOrthographic => orthographicView;
        internal bool IsSkeletonVisible => showSkeleton;
        private ModelRenderCamera? renderPreview;
        internal (Vector3 Right, Vector3 Up, Vector3 Back) ViewBasis => GetViewBasis(yaw, pitch);

        private static (Vector3 Right, Vector3 Up, Vector3 Back) GetViewBasis(float viewYaw, float viewPitch)
        {
            var (sinYaw, cosYaw) = MathF.SinCos(viewYaw);
            var (sinPitch, cosPitch) = MathF.SinCos(viewPitch);
            // Derive the up vector from yaw even when looking straight down or up.
            var right = new Vector3(-cosYaw, 0f, -sinYaw);
            var back = new Vector3(sinYaw * cosPitch, sinPitch, -cosYaw * cosPitch);
            return (right, Vector3.Cross(back, right), back);
        }

        public NativeModelRenderer(DrawingSurface surface, bool renderOnDemand = false)
        {
            this.surface = surface;
            this.renderOnDemand = renderOnDemand;
            surface.LoadContent += LoadContent;
            surface.Draw += Draw;
            surface.UnloadContent += UnloadContent;
            surface.MouseDown += (_, e) =>
            {
                if (rotating || panning) return;
                rotating = e.ChangedButton == MouseButton.Left;
                panning = e.ChangedButton is MouseButton.Middle or MouseButton.Right;
                if (!rotating && !panning) return;
                OnUserCameraInteractionStart(resetDistanceToDefault: true);
                lastMouse = e.GetPosition(surface);
                surface.CaptureMouse();
            };
            surface.MouseUp += (_, e) =>
            {
                if (rotating ? e.ChangedButton != MouseButton.Left : e.ChangedButton is not (MouseButton.Middle or MouseButton.Right)) return;
                rotating = panning = false;
                if (surface.IsMouseCaptured) surface.ReleaseMouseCapture();
            };
            surface.LostMouseCapture += (_, _) => { rotating = panning = false; };
            surface.MouseMove += (_, e) =>
            {
                var p = e.GetPosition(surface); var dx = (float)(p.X - lastMouse.X); var dy = (float)(p.Y - lastMouse.Y);
                var fine = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 0.38f : 1.0f;
                var sens = (float)Math.Clamp(ExplorerSettings.Current.ModelCameraSensitivity, 0.25, 3.0);
                var ySign = ExplorerSettings.Current.ModelInvertY ? -1.0f : 1.0f;
                if (rotating)
                {
                    if (Math.Abs(dx) + Math.Abs(dy) == 0) return;
                    OnUserCameraInteractionStart(resetDistanceToDefault: true);
                    SetPerspective();
                    targetYaw += dx * .0092f * fine * sens;
                    targetPitch = Math.Clamp(targetPitch + dy * ySign * .0092f * fine * sens, -1.50f, 1.50f);
                }
                else if (panning)
                {
                    OnUserCameraInteractionStart(resetDistanceToDefault: true);
                    PanView(dx * fine * sens, dy * fine * sens);
                }
                else return;
                lastMouse = p; RequestFrame();
            };
            surface.MouseWheel += (_, e) =>
            {
                var fine = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 0.45f : 1.0f;
                var zoomMult = (float)Math.Clamp(ExplorerSettings.Current.ModelZoomSpeed, 0.4, 2.5);
                ZoomView(e.Delta / 120f * fine * zoomMult);
            };
        }

        private void PanView(float dx, float dy)
        {
            var (right, up, _) = GetViewBasis(targetYaw, targetPitch);
            targetCameraTarget += (-right * dx + up * dy) * (Math.Max(targetDistance, 0.2f) * .00165f);
        }

        private void ZoomView(float steps)
        {
            OnUserCameraInteractionStart(resetDistanceToDefault: false);
            var minDist = Math.Clamp(sceneBoundsRadius * 0.22f, 0.08f, 0.6f);
            var maxDist = Math.Max(24f, sceneBoundsRadius * 16f);
            targetDistance = Math.Clamp(targetDistance * MathF.Pow(.84f, steps), minDist, maxDist);
            RequestFrame();
        }

        internal void ToggleProjection()
        {
            if (orthographicView) SetPerspective();
            else orthographicView = true;
            RequestFrame();
        }

        private void SetPerspective()
        {
            alignedViewAxis = 0;
            orthographicView = false;
        }

        private void OnUserCameraInteractionStart(bool resetDistanceToDefault)
        {
            if (!isInspectingModSpot) return;
            isInspectingModSpot = false;
            targetCameraTarget = sceneBoundsCenter;
            if (resetDistanceToDefault)
            {
                targetDistance = ComputeDefaultFitDistance();
            }
            modFlightActive = true;
            RequestFrame();
        }

        internal static void BeginShaderWarmup()
        {
            if (CachedShaders.IsValueCreated || Interlocked.Exchange(ref shaderWarmupScheduled, 1) != 0) return;
            ThreadPool.QueueUserWorkItem(static state =>
            {
                try { _ = CachedShaders.Value; }
                catch (Exception ex) { AppLog.Write("MODEL SHADER COMPILE FAIL: " + ex); }
            });
        }

        internal static PreparedModelScene PrepareScene(NativeModelScene scene, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Warm up compiled HLSL shader bytecodes on the worker thread so D3D11 LoadContent stays fast.
            _ = CachedShaders.Value;

            var prepared = new PreparedModelScene
            {
                Scene = scene
            };
            if (scene == null || scene.Meshes.Count == 0)
            {
                prepared.GridLines = BuildGridLines(0f);
                prepared.ContactShadowVerts = BuildContactShadowQuad(0f);
                prepared.BoundsLines = Array.Empty<Vector3>();
                prepared.SkeletonMesh = BuildSkeletonMesh(scene?.Bones, Vector3.Zero, 1f);
                prepared.BoundsCenter = Vector3.Zero;
                prepared.BoundsRadius = 1.0f;
                prepared.Meshes = Array.Empty<PreparedMesh>();
                prepared.DrawOrder = Array.Empty<int>();
                return prepared;
            }

            var hasAnyVertex = false;
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);

            var preparedMeshes = new PreparedMesh[scene.Meshes.Count];
            var textures = prepared.Textures;

            string QueueTexture(string fileName, bool srgb) =>
                ResolveAndQueuePreparedTexture(fileName, srgb, scene, textures);

            for (var meshIdx = 0; meshIdx < scene.Meshes.Count; meshIdx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mesh = scene.Meshes[meshIdx];
                var vertices = PackMeshVertices(mesh, out var meshMin, out var meshMax);
                if (vertices.Length > 0 && (!mesh.IsHitboxMesh || !scene.Meshes.Any(m => !m.IsHitboxMesh)))
                {
                    hasAnyVertex = true;
                    min = Vector3.Min(min, meshMin);
                    max = Vector3.Max(max, meshMax);
                }

                var normalRef = FindTexture(mesh, "BumpSampler", "NormalSampler");
                var specRef = FindTexture(mesh, "SpecSampler");
                var detailRef = FindTexture(mesh, "DetailSampler", "highDetailSampler");
                var maskRef = FindTexture(mesh, "MaskSampler");
                var environmentRef = FindTexture(mesh, "EnvironmentSampler");

                preparedMeshes[meshIdx] = new PreparedMesh
                {
                    LodName = mesh.LodName,
                    Material = mesh.Material,
                    Shader = mesh.Shader,
                    ShaderFileHash = mesh.ShaderFileHash,
                    ShaderBucket = mesh.ShaderBucket,
                    RenderBucket = mesh.RenderBucket,
                    EmissiveStrength = mesh.EmissiveStrength,
                    ComponentName = mesh.ComponentName,
                    IsPedMesh = mesh.IsPedMesh,
                    IsDynamicSkinned = mesh.IsDynamicSkinned,
                    BoneName = mesh.BoneName,
                    PartGroup = mesh.PartGroup,
                    IsVehiclePaint = mesh.IsVehiclePaint,
                    IsHitboxMesh = mesh.IsHitboxMesh,
                    ModCategory = mesh.IsWeaponAttachment && !string.IsNullOrEmpty(mesh.WeaponAttachmentCategory)
                        ? ("weapon_att:" + mesh.WeaponAttachmentCategory)
                        : string.Empty,
                    Vertices = vertices,
                    Indices = mesh.Indices ?? Array.Empty<uint>(),
                    DiffuseKey = QueueTexture(mesh.TextureFile, srgb: true),
                    NormalKey = QueueTexture(normalRef?.FileName, srgb: false),
                    SpecKey = QueueTexture(specRef?.FileName, srgb: false),
                    DetailKey = QueueTexture(detailRef?.FileName, srgb: true),
                    MaskKey = QueueTexture(maskRef?.FileName, srgb: false),
                    EnvironmentKey = QueueTexture(environmentRef?.FileName, srgb: true)
                };
            }

            if (!hasAnyVertex && scene.Bones != null)
            {
                foreach (var bone in scene.Bones)
                {
                    hasAnyVertex = true;
                    min = Vector3.Min(min, bone.Position);
                    max = Vector3.Max(max, bone.Position);
                }
            }
            if (!hasAnyVertex)
            {
                min = Vector3.Zero;
                max = Vector3.Zero;
            }

            // Preserve true 1:1 GTA world meters and keep the reference grid at global Y = 0.
            var center = (min + max) * .5f;
            var span = max - min;
            var radius = MathF.Max(span.Length() * 0.5f, 0.08f);
            prepared.NormalizationCenter = Vector3.Zero;
            prepared.NormalizationScale = 1.0f;
            prepared.BoundsMin = min;
            prepared.BoundsMax = max;
            prepared.BoundsCenter = center;
            prepared.BoundsRadius = radius;

            prepared.GridLines = BuildGridLines(0f, MathF.Max(160f, radius * 6f));
            prepared.ContactShadowVerts = MathF.Abs(min.Y) <= 0.35f ? BuildContactShadowQuad(0f) : Array.Empty<ColoredVertex>();
            prepared.BoundsLines = BuildBoundsLines(min, max);
            prepared.SkeletonMesh = BuildSkeletonMesh(scene.Bones, Vector3.Zero, 1.0f);

            prepared.Meshes = preparedMeshes;
            prepared.DrawOrder = Enumerable.Range(0, preparedMeshes.Length)
                .OrderBy(i => IsHairMesh(preparedMeshes[i].ComponentName, preparedMeshes[i].Shader, preparedMeshes[i].ShaderFileHash) ? 2 : (IsTransparentBucket(preparedMeshes[i].ShaderBucket, preparedMeshes[i].RenderBucket, preparedMeshes[i].ShaderFileHash) ? 1 : 0))
                .ThenBy(i => preparedMeshes[i].RenderBucket)
                .ThenBy(i => i)
                .ToArray();

            return prepared;
        }

        private static string ResolveAndQueuePreparedTexture(
            string fileName,
            bool srgb,
            NativeModelScene sourceScene,
            Dictionary<string, PreparedTextureData> textures)
        {
            if (string.IsNullOrWhiteSpace(fileName) || sourceScene == null) return null;
            var prefix = srgb ? "srgb:" : "lin:";
            if (sourceScene.EmbeddedTextures.TryGetValue(fileName, out var embedded)
                && embedded?.Pixels != null
                && embedded.Width > 0
                && embedded.Height > 0)
            {
                var memKey = prefix + "mem:" + fileName;
                if (!textures.ContainsKey(memKey))
                {
                    textures[memKey] = new PreparedTextureData(embedded.Width, embedded.Height, embedded.Pixels, srgb);
                }
                return memKey;
            }
            if (string.IsNullOrWhiteSpace(sourceScene.DirectoryPath)) return null;
            var fullPath = Path.Combine(sourceScene.DirectoryPath, fileName);
            if (!File.Exists(fullPath)) return null;
            var canonical = Path.GetFullPath(fullPath);
            var cacheKey = prefix + canonical;
            if (!textures.ContainsKey(cacheKey))
            {
                var decoded = DecodeTexturePixels(canonical, srgb);
                if (decoded == null) return null;
                textures[cacheKey] = decoded;
            }
            return cacheKey;
        }

        private static NativeVertex[] PackMeshVertices(NativeMesh mesh, out Vector3 meshMin, out Vector3 meshMax)
        {
            var positions = mesh.Positions ?? Array.Empty<Vector3>();
            var normals = mesh.Normals ?? Array.Empty<Vector3>();
            var uvs = mesh.Uv ?? Array.Empty<Vector2>();
            var vertices = new NativeVertex[positions.Length];
            meshMin = new Vector3(float.MaxValue);
            meshMax = new Vector3(float.MinValue);

            if (positions.Length > 0 && RpfNativeBridge.TryPackVerticesAndBounds(positions, normals, uvs, vertices, out var nativeMin, out var nativeMax))
            {
                meshMin = nativeMin;
                meshMax = nativeMax;
                return vertices;
            }

            for (var i = 0; i < vertices.Length; i++)
            {
                var p = positions[i];
                meshMin = Vector3.Min(meshMin, p);
                meshMax = Vector3.Max(meshMax, p);
                var n = i < normals.Length ? normals[i] : Vector3.UnitZ;
                // D3D textures use a top-left origin; the portable scene stores WebGL-style V.
                var sourceUv = i < uvs.Length ? uvs[i] : Vector2.Zero;
                var uv = new Vector2(sourceUv.X, 1f - sourceUv.Y);
                var lenSq = n.LengthSquared();
                vertices[i] = new NativeVertex(p, lenSq > .0001f ? Vector3.Normalize(n) : Vector3.UnitZ, uv);
            }
            return vertices;
        }

        // Some vehicle fragments have distant helper vertices and low-detail components.
        // Frame the visible body, leaving the original vertices and transforms intact.
        internal static void FitVehicle(PreparedModelScene scene)
        {
            var points = scene.Scene.Meshes.Where(m => !m.IsHitboxMesh && m.Positions != null &&
                string.Equals(m.LodName, "High", StringComparison.OrdinalIgnoreCase)).SelectMany(m => m.Positions).ToArray();
            if (points.Length < 100) return;
            var radius = scene.BoundsRadius;
            var values = new float[points.Length];
            int edge = points.Length / 500;
            var min = Vector3.Zero;
            var max = Vector3.Zero;
            for (int axis = 0; axis < 3; axis++)
            {
                for (int i = 0; i < points.Length; i++) values[i] = points[i][axis];
                Array.Sort(values);
                min[axis] = values[edge];
                max[axis] = values[values.Length - 1 - edge];
            }
            if (scene.Scene.IsVehicleFragment)
            {
                var center = (min + max) * .5f;
                scene.ContactShadowVerts = BuildContactShadowQuad(min.Y, (max.X - min.X) * .93f, (max.Z - min.Z) * .82f,
                    .92f, center.X, center.Z);
            }
            float body = Vector3.Distance(min, max) * .5f;
            if (body > .15f && body < radius * .75f)
            {
                scene.BoundsCenter = (min + max) * .5f;
                scene.BoundsRadius = body * 1.05f;
            }
        }

        private float ComputeDefaultFitDistance()
        {
            var fitDist = sceneBoundsRadius / MathF.Sin(StudioFovRadians * 0.5f) * 1.15f;
            return Math.Clamp(fitDist, 0.28f, Math.Max(32f, sceneBoundsRadius * 6f));
        }

        public void SetScene(NativeModelScene value, bool preserveCamera = false)
        {
            SetPreparedScene(value == null ? null : PrepareScene(value), preserveCamera);
        }

        internal void SetPreparedScene(PreparedModelScene prepared, bool preserveCamera = false)
        {
            var wasPedMounted = hasPedMounted;
            preparedScene = prepared;
            scene = prepared?.Scene;
            sceneBoundsCenter = prepared?.BoundsCenter ?? Vector3.Zero;
            sceneBoundsRadius = prepared != null && prepared.BoundsRadius > 0.01f ? prepared.BoundsRadius : 1.0f;
            isPropOrientationCorrected = scene?.IsPropOrientationCorrected == true;
            hasPedMounted = scene?.HasPedMounted == true;
            if (!preserveCamera && (preparedScene == null || !wasPedMounted && !hasPedMounted || wasPedMounted != hasPedMounted))
            {
                ApplyDefaultCamera(snap: true, invalidate: false);
            }
            if (device != null)
            {
                UploadPreparedScene();
            }
            RequestFrame();
        }

        private void ApplyDefaultCamera(bool snap = false, bool invalidate = true)
        {
            SetPerspective();
            isInspectingModSpot = false;
            modFlightActive = false;
            targetYaw = hasPedMounted ? PedYawRadians : (isPropOrientationCorrected ? PropYawRadians : DefaultYawRadians);
            targetPitch = DefaultPitchRadians;
            targetDistance = ComputeDefaultFitDistance();
            targetCameraTarget = sceneBoundsCenter;
            if (snap)
            {
                yaw = targetYaw;
                pitch = targetPitch;
                distance = targetDistance;
                cameraTarget = targetCameraTarget;
            }
            if (invalidate) RequestFrame();
        }

        public void Focus() => ApplyDefaultCamera(snap: false);

        internal void OffsetOrbitYaw(float radians)
        {
            yaw += radians;
            targetYaw += radians;
            RequestFrame();
        }

        public void SetFramingOverride(Vector3 center, float radius, float? yawRadians = null, float? pitchRadians = null, bool snap = true)
        {
            SetPerspective();
            isInspectingModSpot = false;
            modFlightActive = false;
            sceneBoundsCenter = center;
            sceneBoundsRadius = MathF.Max(0.15f, radius);
            var fitDist = sceneBoundsRadius / MathF.Sin(StudioFovRadians * 0.5f) * 1.18f;
            targetCameraTarget = center;
            targetDistance = Math.Clamp(fitDist, 0.28f, Math.Max(32f, sceneBoundsRadius * 6f));
            if (yawRadians.HasValue) targetYaw = yawRadians.Value;
            if (pitchRadians.HasValue) targetPitch = pitchRadians.Value;
            if (snap)
            {
                yaw = targetYaw;
                pitch = targetPitch;
                distance = targetDistance;
                cameraTarget = targetCameraTarget;
            }
            RequestFrame();
        }

        public void FocusPoint(Vector3 point, float? desiredDistance = null)
        {
            targetCameraTarget = point;
            if (desiredDistance.HasValue)
            {
                var minDist = Math.Clamp(sceneBoundsRadius * 0.12f, 0.08f, 0.8f);
                var maxDist = Math.Max(32f, sceneBoundsRadius * 16f);
                targetDistance = Math.Clamp(desiredDistance.Value, minDist, maxDist);
            }
            RequestFrame();
        }

        internal void SetParticleBatches(IReadOnlyList<ParticleRenderBatch> batches)
        {
            particleBatches = batches ?? Array.Empty<ParticleRenderBatch>();
            RequestFrame();
        }

        internal void ClearParticleBatches()
        {
            particleBatches = Array.Empty<ParticleRenderBatch>();
            foreach (var tex in particleTextureCache.Values) tex.Dispose();
            particleTextureCache.Clear();
            RequestFrame();
        }
        public void SetGrid(bool value) { showGrid = value; RequestFrame(); }
        public void SetBounds(bool value) { showBounds = value; RequestFrame(); }
        public void SetSkeleton(bool value) { showSkeleton = value; RequestFrame(); }
        public void SetHitboxesVisible(bool value) { showHitboxes = value; RequestFrame(); }

        public void SetPartGroupTransform(string partGroup, Matrix4x4 localTransform)
        {
            if (string.IsNullOrWhiteSpace(partGroup)) return;
            partGroupTransforms[partGroup] = localTransform;
            foreach (var gm in gpuMeshes)
            {
                if (string.Equals(gm.PartGroup, partGroup, StringComparison.OrdinalIgnoreCase))
                {
                    gm.LocalTransform = localTransform;
                }
            }
            RequestFrame();
        }

        public void ClearPartGroupTransforms()
        {
            partGroupTransforms.Clear();
            foreach (var gm in gpuMeshes) gm.LocalTransform = Matrix4x4.Identity;
            RequestFrame();
        }

        public void SetBoneNameVisible(string boneName, bool visible)
        {
            if (string.IsNullOrWhiteSpace(boneName)) return;
            foreach (var gm in gpuMeshes)
            {
                if (string.Equals(gm.BoneName, boneName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(gm.PartGroup, boneName, StringComparison.OrdinalIgnoreCase))
                {
                    gm.Visible = visible;
                }
            }
            RequestFrame();
        }

        public void SetMeshTransform(int meshIndex, Matrix4x4 localTransform)
        {
            if ((uint)meshIndex >= (uint)gpuMeshes.Count) return;
            gpuMeshes[meshIndex].LocalTransform = localTransform;
            RequestFrame();
        }

        public void SetMultipleMeshTransforms(IReadOnlyList<(int Index, Matrix4x4 Transform)> updates)
        {
            if (updates == null || updates.Count == 0) return;
            for (var i = 0; i < updates.Count; i++)
            {
                var (idx, mat) = updates[i];
                if ((uint)idx < (uint)gpuMeshes.Count)
                {
                    gpuMeshes[idx].LocalTransform = mat;
                }
            }
            RequestFrame();
        }

        public void UpdateMeshVertices(int meshIndex, Vector3[] positionsYUp, Vector3[] normalsYUp)
        {
            if ((uint)meshIndex >= (uint)gpuMeshes.Count) return;
            var gm = gpuMeshes[meshIndex];
            if (gm.BaseVertices == null || positionsYUp == null || positionsYUp.Length != gm.BaseVertices.Length) return;
            gm.UseGpuSkinning = false;

            lock (dynamicVertexLock)
            {
                var verts = gm.DynamicVertexScratch ??= new NativeVertex[gm.BaseVertices.Length];
                for (var i = 0; i < verts.Length; i++)
                {
                    var src = gm.BaseVertices[i];
                    var n = normalsYUp != null && i < normalsYUp.Length ? normalsYUp[i] : src.Normal;
                    verts[i] = new NativeVertex((positionsYUp[i] - normalizationCenter) * normalizationScale, n, src.Uv);
                }
                gm.PendingDynamicVertices = verts;
            }
            RequestFrame();
        }

        public void SetVehiclePaintColor(byte r, byte g, byte b)
        {
            customPaintRgb = (r, g, b);
            ApplyCustomPaintToGpu();
            RequestFrame();
        }

        private void ApplyCustomPaintToGpu()
        {
            if (!customPaintRgb.HasValue || device == null) return;
            const string memKey = "srgb:mem:__veh_fallback_paint.png";
            if (!sharedSceneTextures.TryGetValue(memKey, out var oldTex)) return;
            var (r, g, b) = customPaintRgb.Value;
            var newTex = CreateTextureFromPixels(new[] { b, g, r, (byte)255 }, 1, 1, srgb: true);
            sharedSceneTextures[memKey] = newTex;
            foreach (var gm in gpuMeshes)
            {
                if (ReferenceEquals(gm.DiffuseView, oldTex.View))
                {
                    gm.DiffuseView = newTex.View;
                }
            }
            oldTex.Dispose();
        }
        public void SetLod(string value) { activeLod = string.IsNullOrWhiteSpace(value) ? "High" : value; RequestFrame(); }
        public void SetWireframe(bool value) { wireframe = value; RequestFrame(); }
        public void SetMaterialDisplayMode(int value) { materialDisplayMode = value; RequestFrame(); }
        public void ToggleCameraLight() { cameraLight = !cameraLight; RequestFrame(); }
        public void SetLighting(float direct, float ambient) { lightIntensity = Math.Clamp(direct, 0, 4); ambientIntensity = Math.Clamp(ambient, 0, 2); RequestFrame(); }
        public void SetTransparentBackground(bool value) { transparentBackground = value; RequestFrame(); }

        public void SetBackdropMode(string mode)
        {
            transparentBackground = string.Equals(mode, "transparent", StringComparison.OrdinalIgnoreCase);
            backgroundColour = GetBackdropColor(mode);
            RequestFrame();
        }

        private static Color4 GetBackdropColor(string mode) => mode switch
        {
            "transparent" => new Color4(0, 0, 0, 0),
            "light" => new Color4(0.898f, 0.902f, 0.918f, 1f),
            _ => new Color4(0.102f, 0.102f, 0.106f, 1f)
        };

        internal void SetRenderPreview(ModelRenderCamera? camera)
        {
            renderPreview = camera;
            RequestFrame();
        }

        private float sectionHeight = float.MaxValue;
        internal void SetSectionHeight(float? height)
        {
            sectionHeight = height ?? float.MaxValue;
            RequestFrame();
        }

        public void SetLightingMode(string mode)
        {
            lightingMode = string.Equals(mode, "Studio", StringComparison.OrdinalIgnoreCase) ? "Studio" : "InGame";
            if (lightingMode == "Studio")
            {
                exposure = 1.00f;
                lightIntensity = 1.90f;
                ambientIntensity = 0.45f;
                cameraLight = true;
            }
            else
            {
                exposure = 1.05f;
                lightIntensity = 2.60f;
                ambientIntensity = 0.60f;
                sunAzimuthDegrees = 38f;
                sunElevationDegrees = 48f;
                cameraLight = false;
                presetLightDirection = DirectionFromAngles(sunAzimuthDegrees, sunElevationDegrees);
            }
            RequestFrame();
        }

        public void SetLightingAdjustments(float nextExposure, float nextDirect, float nextAmbient, float nextAzimuthDegrees, float nextElevationDegrees, bool nextFollowCamera)
        {
            exposure = Math.Clamp(nextExposure, 0.25f, 3f);
            lightIntensity = Math.Clamp(nextDirect, 0f, 4f);
            ambientIntensity = Math.Clamp(nextAmbient, 0f, 2f);
            sunAzimuthDegrees = nextAzimuthDegrees;
            sunElevationDegrees = Math.Clamp(nextElevationDegrees, -10f, 89f);
            cameraLight = nextFollowCamera;
            presetLightDirection = DirectionFromAngles(sunAzimuthDegrees, sunElevationDegrees);
            RequestFrame();
        }

        public void SetEnvironmentPreset(string preset)
        {
            if (string.Equals(preset, "Studio", StringComparison.OrdinalIgnoreCase))
            {
                backgroundColour = new Color4(0.102f, 0.102f, 0.106f, 1f);
                SetLightingMode("Studio");
                return;
            }
            if (string.Equals(preset, "Outdoor", StringComparison.OrdinalIgnoreCase) || string.Equals(preset, "InGame", StringComparison.OrdinalIgnoreCase))
            {
                backgroundColour = new Color4(0.102f, 0.102f, 0.106f, 1f);
                SetLightingMode("InGame");
                return;
            }
            if (string.Equals(preset, "Neutral", StringComparison.OrdinalIgnoreCase)) { backgroundColour = new Color4(.09f, .094f, .1f, 1); presetLightDirection = Vector3.Normalize(new Vector3(-.25f, .65f, -.72f)); }
            else if (string.Equals(preset, "Night", StringComparison.OrdinalIgnoreCase)) { backgroundColour = new Color4(.04f, .045f, .06f, 1); presetLightDirection = Vector3.Normalize(new Vector3(.35f, .45f, -.82f)); }
            else { backgroundColour = new Color4(0.102f, 0.102f, 0.106f, 1f); presetLightDirection = DirectionFromAngles(sunAzimuthDegrees, sunElevationDegrees); }
            RequestFrame();
        }

        private static Vector3 DirectionFromAngles(float azimuthDeg, float elevationDeg)
        {
            var az = azimuthDeg * MathF.PI / 180f;
            var el = elevationDeg * MathF.PI / 180f;
            var cosEl = MathF.Cos(el);
            return Vector3.Normalize(new Vector3(MathF.Sin(az) * cosEl, MathF.Sin(el), MathF.Cos(az) * cosEl));
        }

        public void SetMaterialFilter(string material) { materialFilter = string.Equals(material, "Все", StringComparison.OrdinalIgnoreCase) ? null : material; RequestFrame(); }
        public void SetAnimation(NativeAnimationClip value) { animation = value; animationTime = 0; animationClock.Restart(); animationPlaying = value != null; showSkeleton = value != null || showSkeleton; RequestFrame(); }
        public void SetAnimationPlaying(bool value) { animationPlaying = value; animationClock.Restart(); RequestFrame(); }
        public void SetAnimationTime(float value) { animationTime = Math.Clamp(value, 0, animation?.Duration ?? 0); animationClock.Restart(); RequestFrame(); }
        public void SetAnimationOptions(float speed, bool loop) { animationSpeed = Math.Clamp(speed, .1f, 3); animationLoop = loop; }
        public float AnimationTime => animationTime;
        public void SetDiffuseOverride(string path) { diffuseOverridePath = path; if (device != null) LoadDiffuseTexture(); RequestFrame(); }
        public void ResetDiffuseOverride() { diffuseOverridePath = null; if (device != null) LoadDiffuseTexture(); RequestFrame(); }

        public void SetStandardView(string view)
        {
            SetPerspective();
            isInspectingModSpot = false;
            modFlightActive = false;
            targetCameraTarget = sceneBoundsCenter;
            targetPitch = 0f;
            if (string.Equals(view, "front", StringComparison.OrdinalIgnoreCase)) targetYaw = MathF.PI;
            else if (string.Equals(view, "side", StringComparison.OrdinalIgnoreCase)) targetYaw = MathF.PI * .5f;
            else if (string.Equals(view, "top", StringComparison.OrdinalIgnoreCase)) { targetYaw = MathF.PI; targetPitch = 1.30f; }
            else
            {
                targetYaw = hasPedMounted ? PedYawRadians : (isPropOrientationCorrected ? PropYawRadians : DefaultYawRadians);
                targetPitch = DefaultPitchRadians;
            }
            RequestFrame();
        }

        internal void AlignToViewAxis(int axis, bool flipIfAligned = true)
        {
            isInspectingModSpot = false;
            modFlightActive = false;
            alignedViewAxis = flipIfAligned && alignedViewAxis == axis ? -axis : axis;
            orthographicView = true;
            // Render space uses (GTA X, GTA Z, -GTA Y).
            var (desiredYaw, desiredPitch) = alignedViewAxis switch
            {
                1 => (MathF.PI / 2f, 0f),
                -1 => (-MathF.PI / 2f, 0f),
                2 => (0f, 0f),
                -2 => (MathF.PI, 0f),
                3 => (MathF.PI, MathF.PI / 2f),
                _ => (MathF.PI, -MathF.PI / 2f)
            };
            targetYaw = WrapAngleNear(desiredYaw, yaw);
            targetPitch = desiredPitch;
            RequestFrame();
        }

        public void SetMeshVisible(int index, bool visible)
        {
            if (index >= 0 && index < gpuMeshes.Count) { gpuMeshes[index].Visible = visible; RequestFrame(); }
        }

        private void LoadContent(object sender, DrawingSurfaceEventArgs e)
        {
            device = e.Device;
            deviceContext = e.Context;
            var ecoMode = string.Equals(ExplorerSettings.Current.RustPerformanceProfile, "Eco", StringComparison.OrdinalIgnoreCase);
            msaaSampleCount = ecoMode || !UseMultisampling ? 1 : DetectMaxMsaaSamples(device);
            CreateShaders();
            solidState = device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid)
            {
                MultisampleEnable = true,
                AntialiasedLineEnable = true
            });
            solidBackCullState = device.CreateRasterizerState(new RasterizerDescription(CullMode.Back, FillMode.Solid)
            {
                FrontCounterClockwise = true,
                DepthClipEnable = true,
                MultisampleEnable = true,
                AntialiasedLineEnable = true
            });
            wireState = device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Wireframe)
            {
                MultisampleEnable = true,
                AntialiasedLineEnable = true
            });
            cameraBuffer = device.CreateBuffer((uint)Marshal.SizeOf<CameraTransformData>(), BindFlags.ConstantBuffer);
            lightingBuffer = device.CreateBuffer((uint)Marshal.SizeOf<LightingData>(), BindFlags.ConstantBuffer);
            gridCameraBuffer = device.CreateBuffer((uint)Marshal.SizeOf<GridCameraData>(), BindFlags.ConstantBuffer);
            var blendDesc = new BlendDescription();
            blendDesc.RenderTarget[0] = new RenderTargetBlendDescription
            {
                BlendEnable = true,
                SourceBlend = Blend.SourceAlpha,
                DestinationBlend = Blend.InverseSourceAlpha,
                BlendOperation = BlendOperation.Add,
                SourceBlendAlpha = Blend.One,
                DestinationBlendAlpha = Blend.InverseSourceAlpha,
                BlendOperationAlpha = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteEnable.All
            };
            alphaBlendState = device.CreateBlendState(blendDesc);
            var addDesc = new BlendDescription();
            addDesc.RenderTarget[0] = new RenderTargetBlendDescription
            {
                BlendEnable = true,
                SourceBlend = Blend.SourceAlpha,
                DestinationBlend = Blend.One,
                BlendOperation = BlendOperation.Add,
                SourceBlendAlpha = Blend.One,
                DestinationBlendAlpha = Blend.One,
                BlendOperationAlpha = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteEnable.All
            };
            additiveBlendState = device.CreateBlendState(addDesc);
            depthReadState = device.CreateDepthStencilState(DepthStencilDescription.DepthRead);
            depthDisabledState = device.CreateDepthStencilState(new DepthStencilDescription(false, DepthWriteMask.Zero, ComparisonFunction.Always));
            sampler = device.CreateSamplerState(new SamplerDescription(Filter.Anisotropic, TextureAddressMode.Wrap, TextureAddressMode.Wrap, TextureAddressMode.Wrap, 0f, 8));
            LoadDiffuseTexture();
            if (preparedScene != null) UploadPreparedScene();
        }

        private static int DetectMaxMsaaSamples(ID3D11Device1 dev)
        {
            if (dev == null) return 1;
            foreach (var count in new[] { 4, 2 })
            {
                try
                {
                    if (dev.CheckMultisampleQualityLevels(Format.B8G8R8A8_UNorm, (uint)count) > 0 &&
                        dev.CheckMultisampleQualityLevels(Format.D24_UNorm_S8_UInt, (uint)count) > 0)
                    {
                        return count;
                    }
                }
                catch { }
            }
            return 1;
        }

        private bool EnsureMsaaTargets(int width, int height)
        {
            if (device == null || msaaSampleCount <= 1 || width <= 0 || height <= 0) return false;
            if (msaaColorTex != null && msaaRtv != null && msaaDepthTex != null && msaaDsv != null &&
                msaaWidth == width && msaaHeight == height)
            {
                return true;
            }
            DisposeMsaaTargets();
            try
            {
                var sampleDesc = new SampleDescription((uint)msaaSampleCount, 0);
                msaaColorTex = device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = sampleDesc,
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget
                });
                msaaRtv = device.CreateRenderTargetView(msaaColorTex);
                msaaDepthTex = device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.D24_UNorm_S8_UInt,
                    SampleDescription = sampleDesc,
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.DepthStencil
                });
                msaaDsv = device.CreateDepthStencilView(msaaDepthTex);
                msaaWidth = width;
                msaaHeight = height;
                return true;
            }
            catch
            {
                DisposeMsaaTargets();
                msaaSampleCount = 1;
                return false;
            }
        }

        private void DisposeMsaaTargets()
        {
            msaaDsv?.Dispose(); msaaDepthTex?.Dispose(); msaaRtv?.Dispose(); msaaColorTex?.Dispose();
            msaaDsv = null; msaaDepthTex = null; msaaRtv = null; msaaColorTex = null;
            msaaWidth = 0; msaaHeight = 0;
        }

        private static CompiledShaderBytecodes CompileAllShaderBytecodes()
        {
            return new CompiledShaderBytecodes
            {
                VsBytes = CompileBytecode(ShaderSource, "VSMain", "native-model.hlsl", "vs_5_0"),
                SkinVsBytes = CompileBytecode(ShaderSource + SkinShaderSource, "VSSkin", "native-skin.hlsl", "vs_5_0"),
                PsBytes = CompileBytecode(ShaderSource, "PSMain", "native-model.hlsl", "ps_5_0"),
                LineVsBytes = CompileBytecode(LineShaderSource, "VSLine", "native-lines.hlsl", "vs_5_0"),
                ColoredLineVsBytes = CompileBytecode(LineShaderSource, "VSColoredLine", "native-lines.hlsl", "vs_5_0"),
                BackdropVsBytes = CompileBytecode(LineShaderSource, "VSBackdrop", "native-lines.hlsl", "vs_5_0"),
                GridPsBytes = CompileBytecode(LineShaderSource, "PSGridFade", "native-lines.hlsl", "ps_5_0"),
                ContactShadowPsBytes = CompileBytecode(LineShaderSource, "PSContactShadow", "native-lines.hlsl", "ps_5_0"),
                BackdropPsBytes = CompileBytecode(LineShaderSource, "PSBackdrop", "native-lines.hlsl", "ps_5_0"),
                BoundsPsBytes = CompileBytecode(LineShaderSource, "PSBounds", "native-lines.hlsl", "ps_5_0"),
                Skeleton3DVsBytes = CompileBytecode(LineShaderSource, "VSSkeleton3D", "native-lines.hlsl", "vs_5_0"),
                SkeletonPsBytes = CompileBytecode(LineShaderSource, "PSSkeleton3D", "native-lines.hlsl", "ps_5_0"),
                ParticleVsBytes = CompileBytecode(LineShaderSource, "VSParticle", "native-lines.hlsl", "vs_5_0"),
                ParticlePsBytes = CompileBytecode(LineShaderSource, "PSParticle", "native-lines.hlsl", "ps_5_0")
            };
        }

        private static byte[] CompileBytecode(string source, string entryPoint, string fileName, string profile)
        {
            Compiler.Compile(source, Array.Empty<ShaderMacro>(), null, entryPoint, fileName, profile, ShaderFlags.OptimizationLevel3, EffectFlags.None, out var blob, out var errors).CheckError();
            using (errors)
            using (blob)
            {
                return blob.AsBytes();
            }
        }

        private void CreateShaders()
        {
            var shaders = CachedShaders.Value;
            vertexShader = device.CreateVertexShader(shaders.VsBytes);
            inputLayout = device.CreateInputLayout(new[]
            {
                new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                new InputElementDescription("NORMAL", 0, Format.R32G32B32_Float, 12, 0),
                new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 24, 0)
            }, shaders.VsBytes);
            pixelShader = device.CreatePixelShader(shaders.PsBytes);
            CreateSkinPipeline(shaders.SkinVsBytes);

            lineVertexShader = device.CreateVertexShader(shaders.LineVsBytes);
            lineInputLayout = device.CreateInputLayout(new[]
            {
                new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0)
            }, shaders.LineVsBytes);

            coloredLineVertexShader = device.CreateVertexShader(shaders.ColoredLineVsBytes);
            coloredLineInputLayout = device.CreateInputLayout(new[]
            {
                new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                new InputElementDescription("COLOR", 0, Format.R32G32B32A32_Float, 12, 0)
            }, shaders.ColoredLineVsBytes);

            skeleton3DVertexShader = device.CreateVertexShader(shaders.Skeleton3DVsBytes);
            skeleton3DInputLayout = device.CreateInputLayout(new[]
            {
                new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                new InputElementDescription("NORMAL", 0, Format.R32G32B32_Float, 12, 0),
                new InputElementDescription("COLOR", 0, Format.R32G32B32A32_Float, 24, 0)
            }, shaders.Skeleton3DVsBytes);

            backdropVertexShader = device.CreateVertexShader(shaders.BackdropVsBytes);
            gridPixelShader = device.CreatePixelShader(shaders.GridPsBytes);
            contactShadowPixelShader = device.CreatePixelShader(shaders.ContactShadowPsBytes);
            backdropPixelShader = device.CreatePixelShader(shaders.BackdropPsBytes);
            boundsPixelShader = device.CreatePixelShader(shaders.BoundsPsBytes);
            skeletonPixelShader = device.CreatePixelShader(shaders.SkeletonPsBytes);
            particleVertexShader = device.CreateVertexShader(shaders.ParticleVsBytes);
            particleInputLayout = device.CreateInputLayout(new[]
            {
                new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 12, 0),
                new InputElementDescription("COLOR", 0, Format.R32G32B32A32_Float, 20, 0)
            }, shaders.ParticleVsBytes);
            particlePixelShader = device.CreatePixelShader(shaders.ParticlePsBytes);
        }

        private ID3D11ShaderResourceView ResolveSharedTextureView(string key) =>
            !string.IsNullOrEmpty(key) && sharedSceneTextures.TryGetValue(key, out var res) ? res.View : null;

        private string EnsureTextureUploaded(string fileName, bool srgb, NativeModelScene sourceScene)
        {
            if (string.IsNullOrWhiteSpace(fileName) || device == null || sourceScene == null) return null;
            var prefix = srgb ? "srgb:" : "lin:";
            if (sourceScene.EmbeddedTextures.TryGetValue(fileName, out var embedded)
                && embedded?.Pixels != null
                && embedded.Width > 0
                && embedded.Height > 0)
            {
                var memKey = prefix + "mem:" + fileName;
                if (!sharedSceneTextures.ContainsKey(memKey))
                {
                    if (customPaintRgb.HasValue && string.Equals(memKey, "srgb:mem:__veh_fallback_paint.png", StringComparison.Ordinal))
                    {
                        var (r, g, b) = customPaintRgb.Value;
                        sharedSceneTextures[memKey] = CreateTextureFromPixels(new[] { b, g, r, (byte)255 }, 1, 1, srgb: true);
                    }
                    else
                    {
                        sharedSceneTextures[memKey] = CreateTextureFromPixels(embedded.Pixels, embedded.Width, embedded.Height, srgb);
                    }
                }
                return memKey;
            }
            if (string.IsNullOrWhiteSpace(sourceScene.DirectoryPath)) return null;
            var fullPath = Path.Combine(sourceScene.DirectoryPath, fileName);
            if (!File.Exists(fullPath)) return null;
            var canonical = Path.GetFullPath(fullPath);
            var cacheKey = prefix + canonical;
            if (!sharedSceneTextures.ContainsKey(cacheKey))
            {
                var decoded = DecodeTexturePixels(canonical, srgb);
                if (decoded == null) return null;
                sharedSceneTextures[cacheKey] = CreateTextureFromPixels(decoded.Pixels, decoded.Width, decoded.Height, decoded.IsSrgb);
            }
            return cacheKey;
        }

        private GpuMesh CreateGpuMesh(
            string lodName,
            string material,
            string shader,
            uint shaderFileHash,
            string shaderBucket,
            byte renderBucket,
            float emissiveStrength,
            string componentName,
            bool isPedMesh,
            bool isDynamicSkinned,
            string boneName,
            string partGroup,
            bool isVehiclePaint,
            bool isHitboxMesh,
            NativeVertex[] vertices,
            uint[] indices,
            string diffuseKey,
            string normalKey,
            string specKey,
            string detailKey,
            string maskKey,
            string environmentKey,
            string modCategory = "",
            Vector3 modSlideOffset = default,
            float modAnimProgress = 1f)
        {
            var initTransform = !string.IsNullOrEmpty(partGroup) && partGroupTransforms.TryGetValue(partGroup, out var pt)
                ? pt
                : Matrix4x4.Identity;
            return new GpuMesh
            {
                LodName = lodName,
                Material = material,
                Shader = shader,
                ShaderFileHash = shaderFileHash,
                ShaderBucket = shaderBucket,
                RenderBucket = renderBucket,
                EmissiveStrength = emissiveStrength,
                ComponentName = componentName,
                IsPedMesh = isPedMesh,
                IsDynamicSkinned = isDynamicSkinned,
                BoneName = boneName,
                PartGroup = partGroup,
                IsVehiclePaint = isVehiclePaint,
                IsHitboxMesh = isHitboxMesh,
                ModCategory = modCategory ?? string.Empty,
                ModInstallSlideOffset = modSlideOffset,
                ModInstallAnimProgress = modAnimProgress,
                ModInstallStartUtc = DateTime.UtcNow,
                LocalTransform = initTransform,
                BaseVertices = vertices,
                PreferBackfaceCulling = ComputeCcwMajority(vertices, indices),
                VertexBuffer = vertices.Length > 0 ? device.CreateBuffer(vertices, BindFlags.VertexBuffer) : null,
                IndexBuffer = indices.Length > 0 ? device.CreateBuffer(indices, BindFlags.IndexBuffer) : null,
                IndexCount = (uint)indices.Length,
                DiffuseView = ResolveSharedTextureView(diffuseKey),
                NormalView = ResolveSharedTextureView(normalKey),
                SpecView = ResolveSharedTextureView(specKey),
                DetailView = ResolveSharedTextureView(detailKey),
                MaskView = ResolveSharedTextureView(maskKey),
                EnvironmentView = ResolveSharedTextureView(environmentKey),
                Visible = true
            };
        }

        private static GpuMesh[] SortGpuMeshesForDraw(List<GpuMesh> meshes)
        {
            if (meshes == null || meshes.Count == 0) return Array.Empty<GpuMesh>();
            return meshes
                .Select((m, idx) => (Mesh: m, Index: idx))
                .OrderBy(x => IsHairMesh(x.Mesh.ComponentName, x.Mesh.Shader, x.Mesh.ShaderFileHash) ? 2 : (IsTransparentBucket(x.Mesh.ShaderBucket, x.Mesh.RenderBucket, x.Mesh.ShaderFileHash) ? 1 : 0))
                .ThenBy(x => x.Mesh.RenderBucket)
                .ThenBy(x => x.Index)
                .Select(x => x.Mesh)
                .ToArray();
        }

        private void UploadPreparedScene()
        {
            var uploadWatch = Stopwatch.StartNew();
            DisposeMeshes();
            if (preparedScene == null)
            {
                sortedDrawOrder = Array.Empty<GpuMesh>();
                LastGpuUploadMs = 0;
                return;
            }

            if (diffuseTexture == null) LoadDiffuseTexture();

            normalizationCenter = preparedScene.NormalizationCenter;
            normalizationScale = preparedScene.NormalizationScale;

            foreach (var kv in preparedScene.Textures)
            {
                var texData = kv.Value;
                if (texData == null || texData.Pixels == null || texData.Width <= 0 || texData.Height <= 0) continue;
                var gpuTex = CreateTextureFromPixels(texData.Pixels, texData.Width, texData.Height, texData.IsSrgb);
                sharedSceneTextures[kv.Key] = gpuTex;
            }

            foreach (var mesh in preparedScene.Meshes)
            {
                gpuMeshes.Add(CreateGpuMesh(
                    mesh.LodName,
                    mesh.Material,
                    mesh.Shader,
                    mesh.ShaderFileHash,
                    mesh.ShaderBucket,
                    mesh.RenderBucket,
                    mesh.EmissiveStrength,
                    mesh.ComponentName,
                    mesh.IsPedMesh,
                    mesh.IsDynamicSkinned,
                    mesh.BoneName,
                    mesh.PartGroup,
                    mesh.IsVehiclePaint,
                    mesh.IsHitboxMesh,
                    mesh.Vertices,
                    mesh.Indices,
                    mesh.DiffuseKey,
                    mesh.NormalKey,
                    mesh.SpecKey,
                    mesh.DetailKey,
                    mesh.MaskKey,
                    mesh.EnvironmentKey,
                    modCategory: mesh.ModCategory));
            }

            if (customPaintRgb.HasValue) ApplyCustomPaintToGpu();
            sortedDrawOrder = preparedScene.DrawOrder.Select(index => gpuMeshes[index]).ToArray();
            UploadReferenceLines(preparedScene);

            uploadWatch.Stop();
            LastGpuUploadMs = uploadWatch.Elapsed.TotalMilliseconds;
            pendingGpuUploadMs = LastGpuUploadMs;
            awaitingFirstSceneFrame = true;
            firstFrameWaitWatch.Restart();
        }

        internal void UpdateBaseMeshStockVisibility(HashSet<string> hiddenBones)
        {
            for (var i = 0; i < gpuMeshes.Count; i++)
            {
                var gm = gpuMeshes[i];
                if (!string.IsNullOrEmpty(gm.ModCategory)) continue;
                var shouldHide = hiddenBones != null &&
                                 hiddenBones.Count > 0 &&
                                 !string.IsNullOrWhiteSpace(gm.BoneName) &&
                                 hiddenBones.Contains(gm.BoneName);
                gm.Visible = !shouldHide;
            }
            RequestFrame();
        }

        internal void ClearAllTuningModCategories()
        {
            var removed = false;
            for (var i = gpuMeshes.Count - 1; i >= 0; i--)
            {
                if (!string.IsNullOrEmpty(gpuMeshes[i].ModCategory))
                {
                    gpuMeshes[i].Dispose();
                    gpuMeshes.RemoveAt(i);
                    removed = true;
                }
            }
            if (removed)
            {
                sortedDrawOrder = SortGpuMeshesForDraw(gpuMeshes);
            }
            ApplyDefaultCamera(snap: false, invalidate: true);
        }

        internal void ApplyTuningModCategory(
            string category,
            IReadOnlyList<NativeMesh> meshes,
            NativeModelScene textureSourceScene,
            bool animateInstallAndCamera)
        {
            RemoveGpuMeshesByModCategory(category);

            if (meshes == null || meshes.Count == 0 || device == null)
            {
                sortedDrawOrder = SortGpuMeshesForDraw(gpuMeshes);
                RequestFrame();
                return;
            }

            UploadCategoryMeshes(category, meshes, textureSourceScene, computeInstallSlide: animateInstallAndCamera, out var modCenter, out var modRadius, out var hasBounds);

            sortedDrawOrder = SortGpuMeshesForDraw(gpuMeshes);
            if (animateInstallAndCamera && hasBounds)
            {
                FocusModInstallSpot(category, modCenter, modRadius);
            }
            else
            {
                RequestFrame();
            }
        }

        internal void ApplyMountedWeaponAttachmentCategory(
            NativeModelScene liveScene,
            string category,
            IReadOnlyList<NativeMesh> meshes,
            NativeModelScene textureSourceScene)
        {
            var attCatKey = "weapon_att:" + (category ?? string.Empty);
            RemoveGpuMeshesByModCategory(attCatKey);

            if (liveScene?.Meshes != null)
            {
                for (var i = liveScene.Meshes.Count - 1; i >= 0; i--)
                {
                    var m = liveScene.Meshes[i];
                    if (!m.IsPedMesh && m.IsWeaponAttachment &&
                        string.Equals(m.WeaponAttachmentCategory, category, StringComparison.OrdinalIgnoreCase))
                    {
                        liveScene.Meshes.RemoveAt(i);
                    }
                }
            }

            if (meshes != null && meshes.Count > 0)
            {
                foreach (var m in meshes)
                {
                    m.IsPedMesh = false;
                    m.IsDynamicSkinned = false;
                    m.IsWeaponAttachment = true;
                    m.WeaponAttachmentCategory = category;
                    liveScene?.Meshes.Add(m);
                }
                if (device != null)
                {
                    UploadCategoryMeshes(attCatKey, meshes, textureSourceScene, computeInstallSlide: false, out _, out _, out _);
                }
            }

            sortedDrawOrder = SortGpuMeshesForDraw(gpuMeshes);
            RequestFrame();
        }

        internal void ClearMountedWeaponAttachmentCategories(NativeModelScene liveScene)
        {
            for (var i = gpuMeshes.Count - 1; i >= 0; i--)
            {
                if (!string.IsNullOrEmpty(gpuMeshes[i].ModCategory) &&
                    gpuMeshes[i].ModCategory.StartsWith("weapon_att:", StringComparison.OrdinalIgnoreCase))
                {
                    gpuMeshes[i].Dispose();
                    gpuMeshes.RemoveAt(i);
                }
            }

            if (liveScene?.Meshes != null)
            {
                for (var i = liveScene.Meshes.Count - 1; i >= 0; i--)
                {
                    var m = liveScene.Meshes[i];
                    if (!m.IsPedMesh && m.IsWeaponAttachment)
                    {
                        liveScene.Meshes.RemoveAt(i);
                    }
                }
            }

            sortedDrawOrder = SortGpuMeshesForDraw(gpuMeshes);
            RequestFrame();
        }

        private void RemoveGpuMeshesByModCategory(string modCategory)
        {
            for (var i = gpuMeshes.Count - 1; i >= 0; i--)
            {
                if (string.Equals(gpuMeshes[i].ModCategory, modCategory, StringComparison.OrdinalIgnoreCase))
                {
                    gpuMeshes[i].Dispose();
                    gpuMeshes.RemoveAt(i);
                }
            }
        }

        private void UploadCategoryMeshes(
            string modCategory,
            IReadOnlyList<NativeMesh> meshes,
            NativeModelScene textureSourceScene,
            bool computeInstallSlide,
            out Vector3 modCenter,
            out float modRadius,
            out bool hasBounds)
        {
            var staged = new List<(NativeMesh Mesh, NativeVertex[] Verts, uint[] Indices, string D, string N, string S, string Det, string M, string Env)>(meshes.Count);
            var modMin = new Vector3(float.MaxValue);
            var modMax = new Vector3(float.MinValue);
            hasBounds = false;

            for (var i = 0; i < meshes.Count; i++)
            {
                var m = meshes[i];
                var verts = PackMeshVertices(m, out var meshMin, out var meshMax);
                if (verts.Length > 0)
                {
                    if (!string.IsNullOrEmpty(m.PartGroup) && partGroupTransforms.TryGetValue(m.PartGroup, out var pt) && pt != Matrix4x4.Identity)
                    {
                        var corners = new[]
                        {
                            Vector3.Transform(new Vector3(meshMin.X, meshMin.Y, meshMin.Z), pt),
                            Vector3.Transform(new Vector3(meshMax.X, meshMin.Y, meshMin.Z), pt),
                            Vector3.Transform(new Vector3(meshMin.X, meshMax.Y, meshMin.Z), pt),
                            Vector3.Transform(new Vector3(meshMax.X, meshMax.Y, meshMin.Z), pt),
                            Vector3.Transform(new Vector3(meshMin.X, meshMin.Y, meshMax.Z), pt),
                            Vector3.Transform(new Vector3(meshMax.X, meshMin.Y, meshMax.Z), pt),
                            Vector3.Transform(new Vector3(meshMin.X, meshMax.Y, meshMax.Z), pt),
                            Vector3.Transform(new Vector3(meshMax.X, meshMax.Y, meshMax.Z), pt)
                        };
                        foreach (var c in corners)
                        {
                            modMin = Vector3.Min(modMin, c);
                            modMax = Vector3.Max(modMax, c);
                        }
                    }
                    else
                    {
                        modMin = Vector3.Min(modMin, meshMin);
                        modMax = Vector3.Max(modMax, meshMax);
                    }
                    hasBounds = true;
                }

                var normalRef = FindTexture(m, "BumpSampler", "NormalSampler");
                var specRef = FindTexture(m, "SpecSampler");
                var detailRef = FindTexture(m, "DetailSampler", "highDetailSampler");
                var maskRef = FindTexture(m, "MaskSampler");
                var environmentRef = FindTexture(m, "EnvironmentSampler");

                staged.Add((
                    m,
                    verts,
                    m.Indices ?? Array.Empty<uint>(),
                    EnsureTextureUploaded(m.TextureFile, true, textureSourceScene),
                    EnsureTextureUploaded(normalRef?.FileName, false, textureSourceScene),
                    EnsureTextureUploaded(specRef?.FileName, false, textureSourceScene),
                    EnsureTextureUploaded(detailRef?.FileName, true, textureSourceScene),
                    EnsureTextureUploaded(maskRef?.FileName, false, textureSourceScene),
                    EnsureTextureUploaded(environmentRef?.FileName, true, textureSourceScene)));
            }

            modCenter = hasBounds ? (modMin + modMax) * 0.5f : sceneBoundsCenter;
            modRadius = hasBounds ? MathF.Max((modMax - modMin).Length() * 0.5f, 0.22f) : sceneBoundsRadius * 0.35f;
            var slideOffset = computeInstallSlide ? ComputeModInstallSlideOffset(modCategory, modCenter) : Vector3.Zero;
            var initialProgress = computeInstallSlide ? 0f : 1f;

            for (var i = 0; i < staged.Count; i++)
            {
                var s = staged[i];
                var m = s.Mesh;
                gpuMeshes.Add(CreateGpuMesh(
                    m.LodName,
                    m.Material,
                    m.Shader,
                    m.ShaderFileHash,
                    m.ShaderBucket,
                    m.RenderBucket,
                    m.EmissiveStrength,
                    m.ComponentName,
                    m.IsPedMesh,
                    m.IsDynamicSkinned,
                    m.BoneName,
                    m.PartGroup,
                    m.IsVehiclePaint,
                    m.IsHitboxMesh,
                    s.Verts,
                    s.Indices,
                    s.D,
                    s.N,
                    s.S,
                    s.Det,
                    s.M,
                    s.Env,
                    modCategory: modCategory,
                    modSlideOffset: slideOffset,
                    modAnimProgress: initialProgress));
            }
        }

        private Vector3 ComputeModInstallSlideOffset(string category, Vector3 modCenter)
        {
            var cat = category ?? string.Empty;
            if (cat.IndexOf("Крыша", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cat.IndexOf("Капот", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return new Vector3(0f, 0.30f, 0f);
            }
            if (cat.IndexOf("Спойлер", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return new Vector3(0f, 0.25f, 0.08f);
            }
            var outward = modCenter - sceneBoundsCenter;
            outward.Y = 0f;
            if (outward.LengthSquared() > 0.04f)
            {
                var dir = Vector3.Normalize(outward);
                return new Vector3(dir.X * 0.26f, 0.06f, dir.Z * 0.26f);
            }
            return new Vector3(0f, 0.26f, 0f);
        }

        private static float WrapAngleNear(float desired, float reference)
        {
            var delta = (desired - reference) % (MathF.PI * 2f);
            if (delta > MathF.PI) delta -= MathF.PI * 2f;
            if (delta < -MathF.PI) delta += MathF.PI * 2f;
            return reference + delta;
        }

        private void FocusModInstallSpot(string category, Vector3 modCenter, float modRadius)
        {
            var defaultDist = ComputeDefaultFitDistance();
            var spotDist = Math.Clamp(Math.Max(modRadius * 3.1f, defaultDist * 0.48f), defaultDist * 0.42f, defaultDist * 0.72f);

            var cat = category ?? string.Empty;
            var rel = modCenter - sceneBoundsCenter;
            var horizLen = new Vector2(rel.X, rel.Z).Length();

            var desiredYaw = yaw;
            var desiredPitch = 0.28f;

            var isOverheadPart =
                cat.IndexOf("Крыша", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cat.IndexOf("Спойлер", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cat.IndexOf("Капот", StringComparison.OrdinalIgnoreCase) >= 0;

            if (isOverheadPart)
            {
                desiredPitch = cat.IndexOf("Крыша", StringComparison.OrdinalIgnoreCase) >= 0 ? 0.48f : 0.38f;
                if (horizLen > sceneBoundsRadius * 0.16f)
                {
                    var rawYaw = MathF.Atan2(rel.X, -rel.Z);
                    var sideA = WrapAngleNear(rawYaw + 0.46f, yaw);
                    var sideB = WrapAngleNear(rawYaw - 0.46f, yaw);
                    desiredYaw = MathF.Abs(sideA - yaw) <= MathF.Abs(sideB - yaw) ? sideA : sideB;
                }
                else
                {
                    desiredYaw = yaw;
                }
            }
            else if (horizLen > sceneBoundsRadius * 0.14f)
            {
                var rawYaw = MathF.Atan2(rel.X, -rel.Z);
                var sideA = WrapAngleNear(rawYaw + 0.42f, yaw);
                var sideB = WrapAngleNear(rawYaw - 0.42f, yaw);
                desiredYaw = MathF.Abs(sideA - yaw) <= MathF.Abs(sideB - yaw) ? sideA : sideB;
                desiredPitch = Math.Clamp(0.22f + Math.Clamp(rel.Y / Math.Max(sceneBoundsRadius, 0.5f), -0.1f, 0.25f), 0.14f, 0.44f);
            }

            targetCameraTarget = modCenter;
            SetPerspective();
            targetDistance = spotDist;
            targetYaw = desiredYaw;
            targetPitch = desiredPitch;
            isInspectingModSpot = true;
            modFlightActive = true;
            RequestFrame();
        }

        private bool HasAnimatingTuningMods()
        {
            for (var i = 0; i < gpuMeshes.Count; i++)
            {
                if (gpuMeshes[i].ModInstallAnimProgress < 1f) return true;
            }
            return false;
        }

        private bool IsCameraDampingActive()
        {
            return MathF.Abs(targetYaw - yaw) >= 2e-4f
                || MathF.Abs(targetPitch - pitch) >= 2e-4f
                || MathF.Abs(targetDistance - distance) >= 5e-4f
                || Vector3.DistanceSquared(cameraTarget, targetCameraTarget) >= 1e-6f;
        }

        private void StepModInstallAnimations()
        {
            if (gpuMeshes.Count == 0) return;
            var now = DateTime.UtcNow;
            for (var i = 0; i < gpuMeshes.Count; i++)
            {
                var gm = gpuMeshes[i];
                if (gm.ModInstallAnimProgress < 1f)
                {
                    var elapsed = (float)(now - gm.ModInstallStartUtc).TotalSeconds;
                    gm.ModInstallAnimProgress = Math.Clamp(elapsed / ModInstallDurationSeconds, 0f, 1f);
                }
            }
        }

        internal void TickContinuousAnimations()
        {
            if (disposed || device == null) return;
            StepModInstallAnimations();
            if (HasActiveVisualAnimations)
            {
                RequestFrame();
            }
        }

        internal void RequestFrame()
        {
            Volatile.Write(ref frameRequested, 1);
            surface.Invalidate();
        }

        private void UploadReferenceLines(PreparedModelScene prepared)
        {
            gridBuffer?.Dispose(); contactShadowBuffer?.Dispose(); boundsBuffer?.Dispose(); skeletonBuffer?.Dispose();
            gridBuffer = null; contactShadowBuffer = null; boundsBuffer = null; skeletonBuffer = null;

            if (prepared.GridLines != null && prepared.GridLines.Length > 0)
            {
                gridBuffer = device.CreateBuffer(prepared.GridLines, BindFlags.VertexBuffer);
                gridVertexCount = (uint)prepared.GridLines.Length;
            }
            else gridVertexCount = 0;

            if (prepared.ContactShadowVerts != null && prepared.ContactShadowVerts.Length > 0)
            {
                contactShadowBuffer = device.CreateBuffer(prepared.ContactShadowVerts, BindFlags.VertexBuffer);
                contactShadowVertexCount = (uint)prepared.ContactShadowVerts.Length;
            }
            else contactShadowVertexCount = 0;

            if (prepared.BoundsLines != null && prepared.BoundsLines.Length > 0)
            {
                boundsBuffer = device.CreateBuffer(prepared.BoundsLines, BindFlags.VertexBuffer);
                boundsVertexCount = (uint)prepared.BoundsLines.Length;
            }
            else boundsVertexCount = 0;

            if (prepared.SkeletonMesh != null && prepared.SkeletonMesh.Length > 0)
            {
                skeletonBuffer = device.CreateBuffer(prepared.SkeletonMesh, BindFlags.VertexBuffer);
                skeletonVertexCount = (uint)prepared.SkeletonMesh.Length;
            }
            else skeletonVertexCount = 0;
        }

        public void SetDynamicBones(IReadOnlyList<NativeBone> bones)
        {
            var mesh = BuildSkeletonMesh(bones, normalizationCenter, normalizationScale);
            if (preparedScene != null)
            {
                preparedScene.SkeletonMesh = mesh;
            }
            if (device != null)
            {
                UploadSkeletonMesh(deviceContext, mesh);
            }
            RequestFrame();
        }

        private static NativeTextureReference FindTexture(NativeMesh mesh, params string[] samplerTokens)
        {
            var semantic = mesh.Textures.FirstOrDefault(texture => samplerTokens.Any(token => (texture.SamplerName ?? string.Empty).IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0));
            if (semantic != null) return semantic;
            return mesh.Textures.FirstOrDefault(texture => samplerTokens.Any(token => (texture.Name ?? string.Empty).IndexOf(token.Replace("Sampler", string.Empty), StringComparison.OrdinalIgnoreCase) >= 0));
        }

        private static ColoredVertex[] BuildGridLines(float floorY, float extent = 160f)
        {
            var c = new Vector4(0.46f, 0.50f, 0.57f, 1f);
            var v0 = new ColoredVertex(new Vector3(-extent, floorY, -extent), c);
            var v1 = new ColoredVertex(new Vector3(extent, floorY, -extent), c);
            var v2 = new ColoredVertex(new Vector3(extent, floorY, extent), c);
            var v3 = new ColoredVertex(new Vector3(-extent, floorY, extent), c);
            return new[] { v0, v1, v2, v0, v2, v3 };
        }

        private static ColoredVertex[] BuildContactShadowQuad(float minY, float hx = .65f, float hz = .45f,
            float alpha = .46f, float x = 0, float z = 0)
        {
            var y = minY - 0.001f;
            var v0 = new ColoredVertex(new Vector3(x - hx, y, z - hz), new Vector4(0f, 0f, 0f, alpha));
            var v1 = new ColoredVertex(new Vector3(x + hx, y, z - hz), new Vector4(1f, 0f, 0f, alpha));
            var v2 = new ColoredVertex(new Vector3(x + hx, y, z + hz), new Vector4(1f, 1f, 0f, alpha));
            var v3 = new ColoredVertex(new Vector3(x - hx, y, z + hz), new Vector4(0f, 1f, 0f, alpha));
            return new[] { v0, v1, v2, v0, v2, v3 };
        }

        private static Vector3[] BuildBoundsLines(Vector3 min, Vector3 max)
        {
            var c = new[]
            {
                new Vector3(min.X, min.Y, min.Z), new Vector3(max.X, min.Y, min.Z), new Vector3(max.X, max.Y, min.Z), new Vector3(min.X, max.Y, min.Z),
                new Vector3(min.X, min.Y, max.Z), new Vector3(max.X, min.Y, max.Z), new Vector3(max.X, max.Y, max.Z), new Vector3(min.X, max.Y, max.Z)
            };
            var edges = new[] { 0, 1, 1, 2, 2, 3, 3, 0, 4, 5, 5, 6, 6, 7, 7, 4, 0, 4, 1, 5, 2, 6, 3, 7 };
            return edges.Select(i => c[i]).ToArray();
        }

        private static SkeletonVertex[] BuildSkeletonMesh(IReadOnlyList<NativeBone> bones, Vector3 center, float scale)
        {
            if (bones == null || bones.Count == 0) return Array.Empty<SkeletonVertex>();
            var positions = new Vector3[bones.Count];
            var parents = new int[bones.Count];
            for (var i = 0; i < bones.Count; i++)
            {
                positions[i] = bones[i].Position;
                parents[i] = bones[i].ParentIndex;
            }
            return BuildSkeletonMeshFromPositions(positions, parents, center, scale);
        }

        private static SkeletonVertex[] BuildSkeletonMeshFromPositions(
            IReadOnlyList<Vector3> positions,
            IReadOnlyList<int> parents,
            Vector3 center,
            float scale)
        {
            if (positions == null || positions.Count == 0) return Array.Empty<SkeletonVertex>();
            var vertices = new List<SkeletonVertex>(positions.Count * 48);
            var jointColor = new Vector4(0.92f, 0.95f, 1f, 0.94f);
            var boneColor = new Vector4(0.64f, 0.72f, 0.84f, 0.86f);

            static void AddTri(List<SkeletonVertex> list, Vector3 v0, Vector3 v1, Vector3 v2, Vector4 color)
            {
                var normal = Vector3.Cross(v1 - v0, v2 - v0);
                var lenSq = normal.LengthSquared();
                normal = lenSq > 1e-10f ? Vector3.Normalize(normal) : Vector3.UnitY;
                list.Add(new SkeletonVertex(v0, normal, color));
                list.Add(new SkeletonVertex(v1, normal, color));
                list.Add(new SkeletonVertex(v2, normal, color));
            }

            static void AddOctahedron(List<SkeletonVertex> list, Vector3 baseTip, Vector3 endTip, Vector3 midCenter, float radius, Vector3 axis, Vector4 color)
            {
                var refVec = MathF.Abs(axis.Y) < 0.92f ? Vector3.UnitY : Vector3.UnitX;
                var right = Vector3.Normalize(Vector3.Cross(axis, refVec));
                var forward = Vector3.Normalize(Vector3.Cross(right, axis));
                var r0 = midCenter + right * radius;
                var r1 = midCenter + forward * radius;
                var r2 = midCenter - right * radius;
                var r3 = midCenter - forward * radius;

                AddTri(list, baseTip, r0, r1, color);
                AddTri(list, baseTip, r1, r2, color);
                AddTri(list, baseTip, r2, r3, color);
                AddTri(list, baseTip, r3, r0, color);

                AddTri(list, endTip, r1, r0, color);
                AddTri(list, endTip, r2, r1, color);
                AddTri(list, endTip, r3, r2, color);
                AddTri(list, endTip, r0, r3, color);
            }

            for (var i = 0; i < positions.Count; i++)
            {
                var p = (positions[i] - center) * scale;
                const float jointRadius = 0.0045f;
                AddOctahedron(vertices, p - Vector3.UnitY * jointRadius, p + Vector3.UnitY * jointRadius, p, jointRadius, Vector3.UnitY, jointColor);

                var parentIdx = parents != null && i < parents.Count ? parents[i] : -1;
                if (parentIdx < 0 || parentIdx >= positions.Count) continue;

                var a = (positions[parentIdx] - center) * scale;
                var diff = p - a;
                var len = diff.Length();
                if (len <= 0.0005f) continue;

                var axis = diff / len;
                var mid = a + axis * (len * 0.22f);
                var radius = Math.Min(len * 0.07f, 0.013f);
                AddOctahedron(vertices, a, p, mid, radius, axis, boneColor);
            }

            return vertices.ToArray();
        }

        private void LoadDiffuseTexture()
        {
            diffuseView?.Dispose(); diffuseTexture?.Dispose(); diffuseView = null; diffuseTexture = null;
            var path = !string.IsNullOrWhiteSpace(diffuseOverridePath) ? diffuseOverridePath : null;
            var decoded = path != null && File.Exists(path) ? DecodeTexturePixels(path) : null;
            var created = decoded != null
                ? CreateTextureFromPixels(decoded.Pixels, decoded.Width, decoded.Height)
                : CreateTextureFromPixels(new byte[] { 210, 205, 195, 255 }, 1, 1);
            diffuseTexture = created.Texture;
            diffuseView = created.View;
        }

        private static PreparedTextureData DecodeTexturePixels(string path, bool srgb = true)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var converted = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
                var width = converted.PixelWidth;
                var height = converted.PixelHeight;
                if (width <= 0 || height <= 0) return null;
                var stride = width * 4;
                var pixels = new byte[stride * height];
                converted.CopyPixels(pixels, stride, 0);
                return new PreparedTextureData(width, height, pixels, srgb);
            }
            catch
            {
                return null;
            }
        }

        private TextureGpuResource CreateTextureFromPixels(byte[] pixels, int width, int height, bool srgb = true)
        {
            var stride = width * 4;
            var format = srgb ? Format.B8G8R8A8_UNorm_SRgb : Format.B8G8R8A8_UNorm;
            var canMip = width >= 4 && height >= 4 && deviceContext != null;
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                if (canMip)
                {
                    var texture = device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = (uint)width,
                        Height = (uint)height,
                        MipLevels = 0,
                        ArraySize = 1,
                        Format = format,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
                        MiscFlags = ResourceOptionFlags.GenerateMips
                    });
                    deviceContext.UpdateSubresource(texture, 0, null, handle.AddrOfPinnedObject(), (uint)stride, (uint)pixels.Length);
                    var view = device.CreateShaderResourceView(texture);
                    deviceContext.GenerateMips(view);
                    return new TextureGpuResource(texture, view);
                }

                var data = new SubresourceData(handle.AddrOfPinnedObject(), (uint)stride, (uint)pixels.Length);
                var flatTexture = device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = format,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.ShaderResource
                }, new[] { data });
                var flatView = device.CreateShaderResourceView(flatTexture);
                return new TextureGpuResource(flatTexture, flatView);
            }
            finally { handle.Free(); }
        }

        private void StepCameraDamping()
        {
            StepModInstallAnimations();
            var dt = Math.Clamp((float)cameraClock.Elapsed.TotalSeconds, 0.001f, 0.05f);
            cameraClock.Restart();
            var orbitT = 1f - MathF.Exp(-34f * dt);
            var flightT = 1f - MathF.Exp(-9.5f * dt);
            var zoomT = modFlightActive ? flightT : (1f - MathF.Exp(-28f * dt));
            var angleT = (modFlightActive && !rotating) ? flightT : orbitT;
            var panT = modFlightActive ? flightT : orbitT;

            yaw = MathF.Abs(targetYaw - yaw) < 2e-4f ? targetYaw : yaw + (targetYaw - yaw) * angleT;
            pitch = MathF.Abs(targetPitch - pitch) < 2e-4f ? targetPitch : pitch + (targetPitch - pitch) * angleT;
            distance = MathF.Abs(targetDistance - distance) < 5e-4f ? targetDistance : distance + (targetDistance - distance) * zoomT;
            cameraTarget = Vector3.DistanceSquared(cameraTarget, targetCameraTarget) < 1e-6f
                ? targetCameraTarget
                : Vector3.Lerp(cameraTarget, targetCameraTarget, panT);

            if (modFlightActive && !IsCameraDampingActive())
            {
                modFlightActive = false;
            }
            if (IsCameraDampingActive()) RequestFrame();
        }

        internal bool CaptureOffscreenPng(string outputPath, int width, int height, string backdropMode, bool includeGrid = false)
            => CaptureOffscreen(outputPath, new ModelRenderCamera(width, height, 1f, StudioFovRadians, backdropMode),
                null, includeGrid, useCurrentCamera: false);

        internal bool CaptureOffscreen(string outputPath, ModelRenderCamera camera, int? webpQuality,
            bool includeGrid = false, bool useCurrentCamera = true, Action<BitmapSource> onBitmap = null)
        {
            var hasParticles = particleBatches != null && particleBatches.Count > 0;
            var hasSkeleton = showSkeleton && (skeletonVertexCount > 0 || animation != null);
            if (disposed || device == null || (gpuMeshes.Count == 0 && !hasParticles && !hasSkeleton) || (onBitmap == null && string.IsNullOrWhiteSpace(outputPath))) return false;

            var context = deviceContext;
            var clearColor = GetBackdropColor(camera.Backdrop);
            var width = camera.Width;
            var height = camera.Height;

            ID3D11Texture2D colorTex = null;
            ID3D11RenderTargetView rtv = null;
            ID3D11Texture2D depthTex = null;
            ID3D11DepthStencilView dsv = null;
            ID3D11Texture2D stagingTex = null;

            try
            {
                colorTex = device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget
                });
                rtv = device.CreateRenderTargetView(colorTex);

                depthTex = device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.D24_UNorm_S8_UInt,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.DepthStencil
                });
                dsv = device.CreateDepthStencilView(depthTex);

                stagingTex = device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging,
                    BindFlags = BindFlags.None,
                    CPUAccessFlags = CpuAccessFlags.Read
                });

                if (!useCurrentCamera)
                {
                    StepModInstallAnimations();
                    yaw = targetYaw;
                    pitch = targetPitch;
                    distance = targetDistance;
                    cameraTarget = targetCameraTarget;
                }

                context.OMSetRenderTargets(rtv, dsv);
                if (msaaSampleCount > 1)
                {
                    ID3D11Texture2D msaaPngColor = null;
                    ID3D11RenderTargetView msaaPngRtv = null;
                    ID3D11Texture2D msaaPngDepth = null;
                    ID3D11DepthStencilView msaaPngDsv = null;
                    try
                    {
                        var sampleDesc = new SampleDescription((uint)msaaSampleCount, 0);
                        msaaPngColor = device.CreateTexture2D(new Texture2DDescription
                        {
                            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
                            Format = Format.B8G8R8A8_UNorm, SampleDescription = sampleDesc,
                            Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget
                        });
                        msaaPngRtv = device.CreateRenderTargetView(msaaPngColor);
                        msaaPngDepth = device.CreateTexture2D(new Texture2DDescription
                        {
                            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
                            Format = Format.D24_UNorm_S8_UInt, SampleDescription = sampleDesc,
                            Usage = ResourceUsage.Default, BindFlags = BindFlags.DepthStencil
                        });
                        msaaPngDsv = device.CreateDepthStencilView(msaaPngDepth);
                        context.OMSetRenderTargets(msaaPngRtv, msaaPngDsv);
                        RenderScenePass(context, width, height, msaaPngRtv, msaaPngDsv, clearColor, includeGrid,
                            camera, advanceAnimation: !useCurrentCamera);
                        context.OMSetRenderTargets((ID3D11RenderTargetView)null, null);
                        context.ResolveSubresource(colorTex, 0, msaaPngColor, 0, Format.B8G8R8A8_UNorm);
                    }
                    finally
                    {
                        msaaPngDsv?.Dispose(); msaaPngDepth?.Dispose(); msaaPngRtv?.Dispose(); msaaPngColor?.Dispose();
                    }
                }
                else
                {
                    RenderScenePass(context, width, height, rtv, dsv, clearColor, includeGrid,
                        camera, advanceAnimation: !useCurrentCamera);
                    context.OMSetRenderTargets((ID3D11RenderTargetView)null, null);
                }
                context.CopyResource(stagingTex, colorTex);

                var rowBytes = width * 4;
                var pixels = new byte[rowBytes * height];
                var mapped = context.Map(stagingTex, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    for (var y = 0; y < height; y++)
                    {
                        Marshal.Copy(IntPtr.Add(mapped.DataPointer, y * (int)mapped.RowPitch), pixels, y * rowBytes, rowBytes);
                    }
                }
                finally
                {
                    context.Unmap(stagingTex, 0);
                }

                if (onBitmap != null)
                {
                    var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, rowBytes);
                    image.Freeze();
                    onBitmap(image);
                    return true;
                }
                var dir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                if (webpQuality.HasValue)
                {
                    RasterImage.WriteBgraWebp(outputPath, pixels, width, height, webpQuality.Value);
                }
                else
                {
                    var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, rowBytes);
                    bitmap.Freeze();
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = File.Create(outputPath);
                    encoder.Save(stream);
                }
                return true;
            }
            finally
            {
                stagingTex?.Dispose();
                dsv?.Dispose();
                depthTex?.Dispose();
                rtv?.Dispose();
                colorTex?.Dispose();
                RequestFrame();
            }
        }

        private void Draw(object sender, DrawEventArgs e)
        {
            if (disposed) return;
            if (renderOnDemand && Interlocked.Exchange(ref frameRequested, 0) == 0 &&
                ReferenceEquals(lastFrameTarget, surface.ColorTexture)) return;
            lastFrameTarget = surface.ColorTexture;
            StepCameraDamping();
            var captureFirstFrame = awaitingFirstSceneFrame && preparedScene != null;
            var drawWatch = captureFirstFrame ? Stopwatch.StartNew() : null;

            var width = Math.Max(1, surface.TextureWidth);
            var height = Math.Max(1, surface.TextureHeight);
            var clearColor = renderPreview is { } preview
                ? GetBackdropColor(preview.Backdrop)
                : transparentBackground ? new Color4(0, 0, 0, 0) : backgroundColour;

            if (surface.ColorTexture != null && EnsureMsaaTargets(width, height))
            {
                e.Context.OMSetRenderTargets(msaaRtv, msaaDsv);
                RenderScenePass(e.Context, width, height, msaaRtv, msaaDsv, clearColor, !renderPreview.HasValue, renderPreview, fitFrame: true);
                e.Context.OMSetRenderTargets((ID3D11RenderTargetView)null, null);
                e.Context.ResolveSubresource(surface.ColorTexture, 0, msaaColorTex, 0, Format.B8G8R8A8_UNorm);
                e.Context.OMSetRenderTargets(surface.ColorTextureView, surface.DepthStencilView);
            }
            else
            {
                RenderScenePass(
                    e.Context,
                    width,
                    height,
                    surface.ColorTextureView,
                    surface.DepthStencilView,
                    clearColor,
                    !renderPreview.HasValue,
                    renderPreview,
                    fitFrame: true);
            }

            if (captureFirstFrame)
            {
                drawWatch.Stop();
                firstFrameWaitWatch.Stop();
                awaitingFirstSceneFrame = false;
                var metrics = new FirstFrameMetrics(pendingGpuUploadMs, firstFrameWaitWatch.Elapsed.TotalMilliseconds, drawWatch.Elapsed.TotalMilliseconds);
                FirstFrameRendered?.Invoke(metrics);
            }
        }

        private void RenderScenePass(
            ID3D11DeviceContext context,
            int targetWidth,
            int targetHeight,
            ID3D11RenderTargetView renderTargetView,
            ID3D11DepthStencilView depthStencilView,
            Color4 clearColor,
            bool includeGridAndGuides,
            ModelRenderCamera? renderCamera,
            bool fitFrame = false,
            bool advanceAnimation = true)
        {
            var frame = fitFrame && renderCamera is { } camera
                ? camera.FitFrame(targetWidth, targetHeight)
                : (X: 0d, Y: 0d, Width: (double)targetWidth, Height: (double)targetHeight);
            context.RSSetViewport(new Viewport((float)frame.X, (float)frame.Y, (float)frame.Width, (float)frame.Height, 0f, 1f));
            var isTransparentPass = clearColor.A < 0.5f;
            context.ClearRenderTargetView(renderTargetView, clearColor);
            if (depthStencilView != null) context.ClearDepthStencilView(depthStencilView, DepthStencilClearFlags.Depth, 1, 0);
            if (!isTransparentPass && clearColor.R < 0.25f)
            {
                DrawStudioBackdrop(context);
            }
            var hasParticles = particleBatches != null && particleBatches.Count > 0;
            var hasSkeleton = showSkeleton && (skeletonVertexCount > 0 || animation != null);
            if (vertexShader != null && (gpuMeshes.Count > 0 || hasParticles || hasSkeleton || (includeGridAndGuides && showGrid && gridBuffer != null)))
            {
                context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                context.IASetInputLayout(inputLayout);
                context.VSSetShader(vertexShader);
                context.PSSetShader(pixelShader);
                var aspect = (float)(frame.Width / frame.Height);
                // Match Miami Graphics portrait studio camera & orbit math.
                var world = Matrix4x4.Identity;
                var (camRight, camUp, camBack) = ViewBasis;
                var orthographic = orthographicView;
                var (lensDistance, halfFovTangent) = renderCamera?.GetLens(distance, orthographic)
                    ?? (distance, ModelRenderCamera.DefaultHalfFovTangent);
                var viewDistance = orthographic
                    ? Math.Max(lensDistance, 2f * sceneBoundsRadius + Vector3.Distance(sceneBoundsCenter, cameraTarget) + 1f)
                    : lensDistance;
                var cameraPosition = camBack * viewDistance + cameraTarget;
                var nearPlane = Math.Clamp(lensDistance * 0.004f, 0.004f, 1.5f);
                var farPlane = Math.Max(400f, viewDistance * 25f);
                var view = Matrix4x4.CreateLookAt(cameraPosition, cameraTarget, camUp);
                var orthoHeight = 2f * lensDistance * halfFovTangent;
                var projection = orthographic
                    ? Matrix4x4.CreateOrthographic(orthoHeight * aspect, orthoHeight, nearPlane, farPlane)
                    : Matrix4x4.CreatePerspectiveFieldOfView(2f * MathF.Atan(halfFovTangent), aspect, nearPlane, farPlane);
                var transform = world * view * projection;
                var camData = new CameraTransformData { Transform = transform, ModelTransform = Matrix4x4.Identity };
                context.UpdateSubresource(in camData, cameraBuffer);
                context.VSSetConstantBuffer(0, cameraBuffer);
                if (animation != null) UpdateAnimationSkeleton(context, advanceAnimation);
                if (gpuMeshes.Count > 0)
                {
                    UpdateAnimationMeshes(context);
                    FlushPendingDynamicVertices(context);
                }
                if (!isTransparentPass && scene?.IsVehicleFragment == true) DrawContactShadow(context);
                if (includeGridAndGuides && !isTransparentPass) DrawGridLines(context, cameraPosition, cameraTarget, clearColor.R > 0.5f);

                if (gpuMeshes.Count > 0)
                {
                    context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                    context.IASetInputLayout(inputLayout);
                    context.VSSetShader(vertexShader);
                    context.PSSetShader(pixelShader);
                    context.PSSetSampler(0, sampler);

                Vector3 ToWorldLight(Vector3 localDir)
                {
                    var d = Vector3.Normalize(localDir);
                    return cameraLight
                        ? Vector3.Normalize(camRight * d.X + camUp * d.Y + camBack * d.Z)
                        : d;
                }

                var isStudio = string.Equals(lightingMode, "Studio", StringComparison.OrdinalIgnoreCase);
                var sunDir = cameraLight ? ToWorldLight(presetLightDirection) : presetLightDirection;
                var keyDir = isStudio ? ToWorldLight(new Vector3(-2.2f, 2.4f, 5.4f)) : sunDir;
                var fillDir = isStudio ? ToWorldLight(new Vector3(2.6f, 0.6f, 4.8f)) : Vector3.UnitY;
                var rimDir = isStudio ? ToWorldLight(new Vector3(0.8f, 2.0f, 0.5f)) : Vector3.UnitY;

                var keyRgb = isStudio ? SrgbToLinear(1f, 0.957f, 0.910f) : SrgbToLinear(1f, 0.941f, 0.847f);
                var fillRgb = SrgbToLinear(0.910f, 0.933f, 1f);
                var rimRgb = Vector3.One;
                var skyRgb = isStudio ? Vector3.One : SrgbToLinear(0.663f, 0.753f, 0.871f);
                var groundRgb = isStudio ? SrgbToLinear(0.102f, 0.102f, 0.102f) : SrgbToLinear(0.231f, 0.200f, 0.157f);
                var fillScale = isStudio ? (lightIntensity / 1.9f) * 0.8f : 0f;
                var rimScale = isStudio ? (lightIntensity / 1.9f) * 0.50f : 0f;
                var baseEnvIntensity = isStudio
                    ? 0.38f * Math.Clamp(ambientIntensity / 0.45f, 0.15f, 2.5f)
                    : 0.22f * Math.Clamp(ambientIntensity / 0.60f, 0.15f, 2.5f);

                var lastModelTransform = Matrix4x4.Identity;
                var skinPipelineBound = false;
                var anyNonHitbox = sortedDrawOrder.Any(m => !m.IsHitboxMesh);
                context.RSSetState(wireframe ? wireState : solidState);
                int firstHair = sortedDrawOrder.Length;
                // Hair is the final group in DrawOrder. Replay just this group for edges.
                for (int pass = 0; pass <= 1; pass++)
                for (var i = pass == 0 ? 0 : firstHair; i < sortedDrawOrder.Length; i++)
                {
                    var mesh = sortedDrawOrder[i];
                    if (pass == 1 && !mesh.IsHair) continue;
                    // Normal-only and specular-only decals have no diffuse pass.
                    if (scene?.IsWorld == true && !wireframe)
                    {
                        if (mesh.ShaderFileHash is 341123999u or 3880384844u) continue;
                        // MLO seam covers use bright helper textures. Keep them
                        // inspectable when the user turns the cutaway off.
                        if (sectionHeight < float.MaxValue && mesh.ComponentName?.Contains("ducttapegeo", StringComparison.OrdinalIgnoreCase) == true)
                            continue;
                    }
                    if (mesh.IsHitboxMesh && !showHitboxes && anyNonHitbox) continue;
                    var meshLod = mesh.IsPedMesh || mesh.IsHitboxMesh ? "High" : activeLod;
                    if (!mesh.Visible || mesh.VertexBuffer == null || mesh.IndexBuffer == null ||
                        !string.Equals(mesh.LodName, meshLod, StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrWhiteSpace(materialFilter) && !string.Equals(mesh.Material, materialFilter, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                    var effectiveTransform = mesh.LocalTransform;
                    if (mesh.ModInstallAnimProgress < 1f && mesh.ModInstallSlideOffset != Vector3.Zero)
                    {
                        var t = Math.Clamp(mesh.ModInstallAnimProgress, 0f, 1f);
                        var easeOut = 1f - MathF.Pow(1f - t, 3f);
                        var slide = mesh.ModInstallSlideOffset * (1f - easeOut);
                        effectiveTransform = Matrix4x4.CreateTranslation(slide) * effectiveTransform;
                    }
                    if (effectiveTransform != lastModelTransform)
                    {
                        lastModelTransform = effectiveTransform;
                        camData.ModelTransform = lastModelTransform;
                        context.UpdateSubresource(in camData, cameraBuffer);
                    }
                    var isHair = mesh.IsHair && !wireframe && materialDisplayMode == 0;
                    if (isHair && i < firstHair) firstHair = i;
                    var isHead = string.Equals(mesh.ComponentName, "head", StringComparison.OrdinalIgnoreCase);
                    var isSkinBody = mesh.IsPedMesh &&
                        (string.Equals(mesh.ComponentName, "uppr", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(mesh.ComponentName, "lowr", StringComparison.OrdinalIgnoreCase));
                    var roughness = mesh.IsVehiclePaint ? .32f : isHair ? 0.65f : (isHead || isSkinBody ? 0.74f : 0.80f);
                    var normalScale = isHair ? 0.70f : (isHead ? 0.50f : (isSkinBody ? 0.75f : 0.85f));
                    var envMult = mesh.IsVehiclePaint ? 1.25f : (isHead || isSkinBody) ? 0.70f : (isHair ? 0.85f : 1.00f);
                    var alphaCutoff = isHair ? (pass == 0 ? .83f : .035f) : (mesh.IsCutout ? 0.40f : (mesh.IsTransparent ? 0.02f : 0f));

                    context.PSSetShaderResource(0, !string.IsNullOrWhiteSpace(diffuseOverridePath) ? diffuseView : (mesh.DiffuseView ?? diffuseView));
                    context.PSSetShaderResource(1, mesh.NormalView);
                    context.PSSetShaderResource(2, mesh.SpecView);
                    context.PSSetShaderResource(3, mesh.DetailView);
                    context.PSSetShaderResource(4, mesh.MaskView);
                    context.PSSetShaderResource(5, mesh.EnvironmentView);
                    if (!wireframe)
                    {
                        var cull = mesh.PreferBackfaceCulling && !mesh.IsTransparent && !isHair && !mesh.IsCutout && !mesh.IsDecal && solidBackCullState != null && effectiveTransform.GetDeterminant() > 0f;
                        context.RSSetState(cull ? solidBackCullState : solidState);
                    }
                    bool blend = isHair ? pass == 1 : mesh.IsTransparent;
                    context.OMSetBlendState(blend ? alphaBlendState : null);
                    context.OMSetDepthStencilState(blend ? depthReadState : null, 0);
                    var isMissingDiffGlass = mesh.IsTransparent && string.IsNullOrWhiteSpace(diffuseOverridePath) && mesh.DiffuseView == null;
                    var isWeaponMesh = (preparedScene?.Scene?.IsWeapon == true && !mesh.IsPedMesh) ||
                                       (!string.IsNullOrEmpty(mesh.ModCategory) && mesh.ModCategory.StartsWith("weapon_att:", StringComparison.OrdinalIgnoreCase));
                    var isWeaponReticle = isWeaponMesh && mesh.IsTransparent && !isMissingDiffGlass &&
                        (mesh.ShaderFileHash == 3415875348u ||
                         mesh.ShaderFileHash == 3509415558u ||
                         (mesh.Shader ?? string.Empty).IndexOf("alpha", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         (mesh.Material ?? string.Empty).IndexOf("glass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         (mesh.Material ?? string.Empty).IndexOf("lens", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         (mesh.Material ?? string.Empty).IndexOf("optic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         (mesh.Material ?? string.Empty).IndexOf("sight", StringComparison.OrdinalIgnoreCase) >= 0);
                    var glassMode = isMissingDiffGlass ? 1f : (isWeaponReticle ? 2f : 0f);
                    bool dirtMask = scene?.IsWorld == true && mesh.ShaderFileHash == 2655725442u; // decal_dirt.sps
                    var lighting = new LightingData
                    {
                        KeyDirIntensity = new Vector4(keyDir, lightIntensity),
                        KeyColor = new Vector4(keyRgb, exposure),
                        FillDirIntensity = new Vector4(fillDir, fillScale),
                        FillColor = new Vector4(fillRgb, 0f),
                        RimDirIntensity = new Vector4(rimDir, rimScale),
                        RimColor = new Vector4(rimRgb, 0f),
                        HemiSky = new Vector4(skyRgb, ambientIntensity),
                        HemiGround = new Vector4(groundRgb, sectionHeight),
                        CameraPos = new Vector4(cameraPosition, materialDisplayMode),
                        Flags = new Vector4(mesh.NormalView != null ? 1 : 0, mesh.SpecView != null ? 1 : 0, Math.Clamp(mesh.EmissiveStrength, 0, 4) * .35f, mesh.IsCutout ? 1 : 0),
                        Effects = new Vector4(mesh.EnvironmentView != null ? .24f : 0, mesh.IsTransparent ? 1 : 0, isHair ? 1f + pass : 0f, dirtMask ? 2 : mesh.IsDecal ? 1 : 0),
                        Samplers = new Vector4(mesh.DetailView != null ? 1 : 0, mesh.MaskView != null ? 1 : 0, mesh.EnvironmentView != null ? 1 : 0, glassMode),
                        PbrParams = new Vector4(roughness, normalScale, baseEnvIntensity * envMult, alphaCutoff)
                    };
                    context.UpdateSubresource(in lighting, lightingBuffer);
                    context.PSSetConstantBuffer(1, lightingBuffer);
                    BindMeshVertices(context, mesh, ref skinPipelineBound);
                    context.IASetIndexBuffer(mesh.IndexBuffer, Format.R32_UInt, 0);
                    context.DrawIndexed(mesh.IndexCount, 0, 0);
                }
                }
                context.RSSetState(wireframe ? wireState : solidState);
                if (hasParticles)
                {
                    DrawParticleBatches(context, cameraPosition, camRight, camUp);
                }
                context.OMSetBlendState(null); context.OMSetDepthStencilState(null, 0);
                if (includeGridAndGuides && (gpuMeshes.Count > 0 || skeletonVertexCount > 0)) DrawOverlayGuides(context);
            }
        }

        private void DrawParticleBatches(ID3D11DeviceContext context, Vector3 cameraPosition, Vector3 camRight, Vector3 camUp)
        {
            if (particleBatches == null || particleBatches.Count == 0 ||
                particleVertexShader == null || particlePixelShader == null || particleInputLayout == null || sampler == null)
            {
                return;
            }

            context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            context.IASetInputLayout(particleInputLayout);
            context.VSSetShader(particleVertexShader);
            context.PSSetShader(particlePixelShader);
            context.PSSetSampler(0, sampler);
            context.RSSetState(solidState);
            context.OMSetDepthStencilState(depthReadState, 0);

            foreach (var batch in particleBatches)
            {
                if (batch?.Billboards == null || batch.Billboards.Count == 0) continue;

                var srv = ResolveParticleTextureView(batch);
                context.PSSetShaderResource(0, srv);
                context.OMSetBlendState(batch.Additive ? additiveBlendState : alphaBlendState);

                var billboards = batch.Billboards;
                IReadOnlyList<ParticleBillboard> ordered = billboards;
                if (!batch.Additive && ordered.Count > 1)
                {
                    sortedParticles.Clear();
                    sortedParticles.AddRange(billboards);
                    sortedParticles.Sort((left, right) => Vector3.DistanceSquared(cameraPosition, right.Position)
                        .CompareTo(Vector3.DistanceSquared(cameraPosition, left.Position)));
                    ordered = sortedParticles;
                }

                var vertCount = ordered.Count * 6;
                EnsureParticleVertexBuffer(vertCount);
                if (particleVertexBuffer == null) continue;

                var floatCount = vertCount * 9;
                if (particleUploadFloats.Length < floatCount)
                    particleUploadFloats = new float[Math.Max(floatCount, particleUploadFloats.Length * 2)];
                var floats = particleUploadFloats;
                var f = 0;
                void Emit(Vector3 p, float u, float tv, Vector4 col)
                {
                    floats[f++] = p.X; floats[f++] = p.Y; floats[f++] = p.Z;
                    floats[f++] = u; floats[f++] = tv;
                    floats[f++] = col.X; floats[f++] = col.Y; floats[f++] = col.Z; floats[f++] = col.W;
                }

                for (var i = 0; i < ordered.Count; i++)
                {
                    var bb = ordered[i];
                    var hw = bb.Width * 0.5f;
                    var hh = bb.Height * 0.5f;
                    var cos = MathF.Cos(bb.RotationRad);
                    var sin = MathF.Sin(bb.RotationRad);
                    var rx = (camRight * cos + camUp * sin) * hw;
                    var ry = (-camRight * sin + camUp * cos) * hh;

                    var p0 = bb.Position - rx - ry;
                    var p1 = bb.Position + rx - ry;
                    var p2 = bb.Position + rx + ry;
                    var p3 = bb.Position - rx + ry;

                    var u0 = bb.UvRect.X;
                    var v0 = bb.UvRect.Y;
                    var u1 = bb.UvRect.Z;
                    var v1 = bb.UvRect.W;
                    var col = bb.ColorRgba;

                    Emit(p0, u0, v1, col);
                    Emit(p1, u1, v1, col);
                    Emit(p2, u1, v0, col);
                    Emit(p0, u0, v1, col);
                    Emit(p2, u1, v0, col);
                    Emit(p3, u0, v0, col);
                }

                var mapped = context.Map(particleVertexBuffer, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    Marshal.Copy(floats, 0, mapped.DataPointer, floatCount);
                }
                finally
                {
                    context.Unmap(particleVertexBuffer, 0);
                }

                context.IASetVertexBuffer(0, particleVertexBuffer, (uint)Marshal.SizeOf<ParticleVertex>());
                context.Draw((uint)vertCount, 0);
            }
        }

        private void EnsureParticleVertexBuffer(int requiredVerts)
        {
            if (particleVertexBuffer != null && particleVertexCapacity >= requiredVerts) return;
            particleVertexBuffer?.Dispose();
            particleVertexCapacity = Math.Max(requiredVerts, 512);
            particleVertexBuffer = device.CreateBuffer(new BufferDescription
            {
                ByteWidth = (uint)(particleVertexCapacity * Marshal.SizeOf<ParticleVertex>()),
                Usage = ResourceUsage.Dynamic,
                BindFlags = BindFlags.VertexBuffer,
                CPUAccessFlags = CpuAccessFlags.Write
            });
        }

        private ID3D11ShaderResourceView ResolveParticleTextureView(ParticleRenderBatch batch)
        {
            if (!string.IsNullOrWhiteSpace(batch.TextureKey) &&
                particleTextureCache.TryGetValue(batch.TextureKey, out var cached) &&
                cached?.View != null)
            {
                return cached.View;
            }
            if (!string.IsNullOrWhiteSpace(batch.TextureKey) &&
                batch.TexturePixels?.Pixels != null &&
                batch.TexturePixels.Width > 0 &&
                batch.TexturePixels.Height > 0)
            {
                var uploaded = CreateTextureFromPixels(batch.TexturePixels.Pixels, batch.TexturePixels.Width, batch.TexturePixels.Height, true);
                particleTextureCache[batch.TextureKey] = uploaded;
                return uploaded.View;
            }
            if (fallbackParticleTexture == null)
            {
                const int sz = 64;
                var px = new byte[sz * sz * 4];
                for (var y = 0; y < sz; y++)
                {
                    var dy = (y + 0.5f) / sz * 2f - 1f;
                    for (var x = 0; x < sz; x++)
                    {
                        var dx = (x + 0.5f) / sz * 2f - 1f;
                        var d = MathF.Sqrt(dx * dx + dy * dy);
                        var a = d >= 1f ? 0f : MathF.Pow(1f - d, 1.85f);
                        var o = (y * sz + x) * 4;
                        px[o] = 255; px[o + 1] = 255; px[o + 2] = 255; px[o + 3] = (byte)Math.Clamp(a * 255f, 0f, 255f);
                    }
                }
                fallbackParticleTexture = CreateTextureFromPixels(px, sz, sz, true);
            }
            return fallbackParticleTexture.View;
        }

        private void DrawStudioBackdrop(ID3D11DeviceContext context)
        {
            if (backdropVertexShader == null || backdropPixelShader == null || depthDisabledState == null) return;
            context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            context.IASetInputLayout(null);
            context.VSSetShader(backdropVertexShader);
            context.PSSetShader(backdropPixelShader);
            context.RSSetState(solidState);
            context.OMSetBlendState(null);
            context.OMSetDepthStencilState(depthDisabledState, 0);
            context.Draw(3, 0);
            context.OMSetDepthStencilState(null, 0);
        }

        private void DrawContactShadow(ID3D11DeviceContext context)
        {
            if (contactShadowBuffer == null || coloredLineVertexShader == null || coloredLineInputLayout == null || contactShadowPixelShader == null) return;
            context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            context.IASetInputLayout(coloredLineInputLayout);
            context.VSSetShader(coloredLineVertexShader);
            context.PSSetShader(contactShadowPixelShader);
            context.RSSetState(solidState);
            context.OMSetBlendState(alphaBlendState);
            context.OMSetDepthStencilState(depthReadState, 0);
            context.IASetVertexBuffer(0, contactShadowBuffer, (uint)Marshal.SizeOf<ColoredVertex>());
            context.Draw(contactShadowVertexCount, 0);
            context.OMSetBlendState(null);
            context.OMSetDepthStencilState(null, 0);
        }

        private void DrawGridLines(ID3D11DeviceContext context, Vector3 cameraPos, Vector3 focusPos, bool isLightBackdrop)
        {
            if (!showGrid || gridBuffer == null || gridCameraBuffer == null ||
                coloredLineVertexShader == null || coloredLineInputLayout == null || gridPixelShader == null) return;

            var gridScale = distance > 320f ? 25f : (distance > 120f ? 10f : (distance > 40f ? 4f : (distance > 14f ? 2f : 1f)));
            var gridRgb = isLightBackdrop ? new Vector3(0.32f, 0.34f, 0.38f) : new Vector3(0.46f, 0.49f, 0.54f);
            var gridData = new GridCameraData
            {
                CameraPos = new Vector4(cameraPos, 0f),
                FocusPos = new Vector4(focusPos, 0f),
                ThemeAndScale = new Vector4(gridRgb, gridScale)
            };
            context.UpdateSubresource(in gridData, gridCameraBuffer);
            context.PSSetConstantBuffer(1, gridCameraBuffer);

            context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            context.IASetInputLayout(coloredLineInputLayout);
            context.VSSetShader(coloredLineVertexShader);
            context.PSSetShader(gridPixelShader);
            context.RSSetState(solidState);
            context.OMSetBlendState(alphaBlendState);
            context.OMSetDepthStencilState(depthReadState, 0);
            context.IASetVertexBuffer(0, gridBuffer, (uint)Marshal.SizeOf<ColoredVertex>());
            context.Draw(gridVertexCount, 0);
            context.OMSetBlendState(null);
            context.OMSetDepthStencilState(null, 0);
        }

        private void DrawOverlayGuides(ID3D11DeviceContext context)
        {
            context.RSSetState(solidState);
            if (showBounds && boundsBuffer != null && lineVertexShader != null)
            {
                context.IASetPrimitiveTopology(PrimitiveTopology.LineList);
                context.IASetInputLayout(lineInputLayout);
                context.VSSetShader(lineVertexShader);
                context.PSSetShader(boundsPixelShader);
                context.IASetVertexBuffer(0, boundsBuffer, 12);
                context.Draw(boundsVertexCount, 0);
            }
            if (showSkeleton && skeletonBuffer != null && skeleton3DVertexShader != null && skeleton3DInputLayout != null)
            {
                context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                context.IASetInputLayout(skeleton3DInputLayout);
                context.VSSetShader(skeleton3DVertexShader);
                context.PSSetShader(skeletonPixelShader);
                context.OMSetBlendState(alphaBlendState);
                context.OMSetDepthStencilState(depthDisabledState, 0);
                context.IASetVertexBuffer(0, skeletonBuffer, (uint)Marshal.SizeOf<SkeletonVertex>());
                context.Draw(skeletonVertexCount, 0);
                context.OMSetBlendState(null);
                context.OMSetDepthStencilState(null, 0);
            }
        }

        private void UpdateAnimationSkeleton(ID3D11DeviceContext context, bool advanceAnimation)
        {
            if (animation == null) return;
            if (animationPlaying && advanceAnimation)
            {
                animationTime += (float)animationClock.Elapsed.TotalSeconds * animationSpeed;
                animationClock.Restart();
                if (animationTime > animation.Duration)
                {
                    if (animationLoop) animationTime %= Math.Max(animation.Duration, .001f);
                    else { animationTime = animation.Duration; animationPlaying = false; }
                }
            }
            var positions = animation.Evaluate(animationTime);
            var parents = new int[animation.Bones.Count];
            for (var i = 0; i < animation.Bones.Count; i++)
            {
                parents[i] = animation.Bones[i].ParentIndex;
            }
            UploadSkeletonMesh(context, BuildSkeletonMeshFromPositions(positions, parents, normalizationCenter, normalizationScale));
            if (animationPlaying) RequestFrame();
        }

        private void UploadSkeletonMesh(ID3D11DeviceContext context, SkeletonVertex[] skeletonMesh)
        {
            if (skeletonMesh.Length == 0)
            {
                skeletonBuffer?.Dispose();
                skeletonBuffer = null;
                skeletonVertexCount = 0;
                return;
            }
            if (skeletonBuffer == null || skeletonVertexCount != (uint)skeletonMesh.Length)
            {
                skeletonBuffer?.Dispose();
                skeletonBuffer = device.CreateBuffer(skeletonMesh, BindFlags.VertexBuffer);
                skeletonVertexCount = (uint)skeletonMesh.Length;
            }
            else context.UpdateSubresource(skeletonMesh, skeletonBuffer);
        }

        private void FlushPendingDynamicVertices(ID3D11DeviceContext context)
        {
            for (var i = 0; i < gpuMeshes.Count; i++)
            {
                var gm = gpuMeshes[i];
                if (gm.PendingDynamicVertices == null) continue;
                lock (dynamicVertexLock)
                {
                    if (gm.PendingDynamicVertices != null && gm.VertexBuffer != null)
                        context.UpdateSubresource(gm.PendingDynamicVertices, gm.VertexBuffer);
                    gm.PendingDynamicVertices = null;
                }
            }
        }

        private void UpdateAnimationMeshes(ID3D11DeviceContext context)
        {
            if (animation?.MeshFrames == null || animation.MeshFrames.Length == 0) return;
            var positions = animation.EvaluateMeshes(animationTime);
            for (var meshIndex = 0; meshIndex < gpuMeshes.Count && meshIndex < positions.Length; meshIndex++)
            {
                var mesh = gpuMeshes[meshIndex];
                if (mesh.BaseVertices == null || mesh.VertexBuffer == null || positions[meshIndex].Length != mesh.BaseVertices.Length) continue;
                var vertices = new NativeVertex[mesh.BaseVertices.Length];
                for (var i = 0; i < vertices.Length; i++)
                {
                    var source = mesh.BaseVertices[i];
                    vertices[i] = new NativeVertex((positions[meshIndex][i] - normalizationCenter) * normalizationScale, source.Normal, source.Uv);
                }
                context.UpdateSubresource(vertices, mesh.VertexBuffer);
            }
        }

        private void UnloadContent(object sender, DrawingSurfaceEventArgs e)
        {
            DisposeDeviceResources();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            surface.LoadContent -= LoadContent;
            surface.Draw -= Draw;
            surface.UnloadContent -= UnloadContent;
            DisposeDeviceResources();
        }

        private void DisposeDeviceResources()
        {
            DisposeMsaaTargets();
            DisposeMeshes();
            diffuseView?.Dispose(); diffuseTexture?.Dispose(); sampler?.Dispose(); cameraBuffer?.Dispose(); lightingBuffer?.Dispose(); gridCameraBuffer?.Dispose();
            DisposeSkinPipeline();
            alphaBlendState?.Dispose(); additiveBlendState?.Dispose(); depthReadState?.Dispose(); depthDisabledState?.Dispose();
            gridBuffer?.Dispose(); contactShadowBuffer?.Dispose(); boundsBuffer?.Dispose(); skeletonBuffer?.Dispose(); particleVertexBuffer?.Dispose();
            fallbackParticleTexture?.Dispose();
            foreach (var tex in particleTextureCache.Values) tex.Dispose();
            particleTextureCache.Clear();
            lineInputLayout?.Dispose(); coloredLineInputLayout?.Dispose(); skeleton3DInputLayout?.Dispose(); particleInputLayout?.Dispose();
            skeletonPixelShader?.Dispose(); boundsPixelShader?.Dispose(); backdropPixelShader?.Dispose(); contactShadowPixelShader?.Dispose(); gridPixelShader?.Dispose(); particlePixelShader?.Dispose();
            lineVertexShader?.Dispose(); coloredLineVertexShader?.Dispose(); backdropVertexShader?.Dispose(); skeleton3DVertexShader?.Dispose(); particleVertexShader?.Dispose();
            wireState?.Dispose(); solidState?.Dispose(); solidBackCullState?.Dispose(); inputLayout?.Dispose(); pixelShader?.Dispose(); vertexShader?.Dispose();
            diffuseView = null; diffuseTexture = null; sampler = null; cameraBuffer = null; lightingBuffer = null; gridCameraBuffer = null;
            alphaBlendState = null; additiveBlendState = null; depthReadState = null; depthDisabledState = null;
            gridBuffer = null; contactShadowBuffer = null; boundsBuffer = null; skeletonBuffer = null; particleVertexBuffer = null; particleVertexCapacity = 0; fallbackParticleTexture = null;
            lineInputLayout = null; coloredLineInputLayout = null; skeleton3DInputLayout = null; particleInputLayout = null;
            skeletonPixelShader = null; boundsPixelShader = null; backdropPixelShader = null; contactShadowPixelShader = null; gridPixelShader = null; particlePixelShader = null;
            lineVertexShader = null; coloredLineVertexShader = null; backdropVertexShader = null; skeleton3DVertexShader = null; particleVertexShader = null;
            wireState = null; solidState = null; solidBackCullState = null; inputLayout = null; pixelShader = null; vertexShader = null; device = null;
            deviceContext = null;
        }

        private void DisposeMeshes()
        {
            foreach (var mesh in gpuMeshes) mesh.Dispose();
            gpuMeshes.Clear();
            sortedDrawOrder = Array.Empty<GpuMesh>();
            foreach (var tex in sharedSceneTextures.Values) tex.Dispose();
            sharedSceneTextures.Clear();
        }

        private static bool IsTransparentBucket(string bucket, byte renderBucket = 0, uint shaderHash = 0) =>
            (bucket ?? string.Empty).StartsWith("Alpha", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(bucket, "Glass", StringComparison.OrdinalIgnoreCase) ||
            renderBucket == 1 ||
            shaderHash == 3415875348u ||
            shaderHash == 3509415558u;

        private static bool IsHairMesh(string componentName, string shader, uint shaderHash = 0) =>
            // ped_hair_cutout_alpha, ped_hair_spiked, ped_hair, ped_hair_cutout, ped_hair_alpha.
            shaderHash is 3429132064u or 100720695u or 169565798u or 791066008u or 3097331435u ||
            string.Equals(componentName, "hair", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(shader) && shader.IndexOf("hair", StringComparison.OrdinalIgnoreCase) >= 0);

        private static bool ComputeCcwMajority(NativeVertex[] vertices, uint[] indices)
        {
            if (vertices == null || indices == null || indices.Length < 24) return false;
            var triCount = indices.Length / 3;
            var stride = Math.Max(1, triCount / 6000);
            var ccw = 0;
            var cw = 0;
            for (var t = 0; t < triCount; t += stride)
            {
                var b = t * 3;
                var i0 = indices[b];
                var i1 = indices[b + 1];
                var i2 = indices[b + 2];
                if (i0 >= (uint)vertices.Length || i1 >= (uint)vertices.Length || i2 >= (uint)vertices.Length) continue;
                var p0 = vertices[i0].Position;
                var p1 = vertices[i1].Position;
                var p2 = vertices[i2].Position;
                var faceN = Vector3.Cross(p1 - p0, p2 - p0);
                if (faceN.LengthSquared() < 1e-12f) continue;
                var avgN = vertices[i0].Normal + vertices[i1].Normal + vertices[i2].Normal;
                if (avgN.LengthSquared() < 1e-8f) continue;
                var dot = Vector3.Dot(faceN, avgN);
                if (dot > 0f) ccw++;
                else if (dot < 0f) cw++;
            }
            var total = ccw + cw;
            return total >= 8 && ccw >= 0.9 * total;
        }

        internal readonly struct FirstFrameMetrics
        {
            public FirstFrameMetrics(double gpuUploadMs, double firstFrameMs, double firstFrameDrawMs)
            {
                GpuUploadMs = gpuUploadMs;
                FirstFrameMs = firstFrameMs;
                FirstFrameDrawMs = firstFrameDrawMs;
            }

            public double GpuUploadMs { get; }
            public double FirstFrameMs { get; }
            public double FirstFrameDrawMs { get; }
        }

        internal sealed class PreparedModelScene
        {
            public NativeModelScene Scene { get; set; }
            public PreparedMesh[] Meshes { get; set; }
            public int[] DrawOrder { get; set; }
            public Dictionary<string, PreparedTextureData> Textures { get; } = new Dictionary<string, PreparedTextureData>(StringComparer.OrdinalIgnoreCase);
            public ColoredVertex[] GridLines { get; set; }
            public ColoredVertex[] ContactShadowVerts { get; set; }
            public Vector3[] BoundsLines { get; set; }
            public SkeletonVertex[] SkeletonMesh { get; set; }
            public Vector3 NormalizationCenter { get; set; }
            public float NormalizationScale { get; set; } = 1;
            public Vector3 BoundsMin { get; set; }
            public Vector3 BoundsMax { get; set; }
            public Vector3 BoundsCenter { get; set; }
            public float BoundsRadius { get; set; } = 1;
        }

        internal sealed class PreparedMesh
        {
            public string LodName { get; set; }
            public string Material { get; set; }
            public string Shader { get; set; }
            public uint ShaderFileHash { get; set; }
            public string ShaderBucket { get; set; }
            public byte RenderBucket { get; set; }
            public float EmissiveStrength { get; set; }
            public string ComponentName { get; set; }
            public bool IsPedMesh { get; set; }
            public bool IsDynamicSkinned { get; set; }
            public string BoneName { get; set; }
            public string PartGroup { get; set; }
            public bool IsVehiclePaint { get; set; }
            public bool IsHitboxMesh { get; set; }
            public string ModCategory { get; set; } = string.Empty;
            public NativeVertex[] Vertices { get; set; }
            public uint[] Indices { get; set; }
            public string DiffuseKey { get; set; }
            public string NormalKey { get; set; }
            public string SpecKey { get; set; }
            public string DetailKey { get; set; }
            public string MaskKey { get; set; }
            public string EnvironmentKey { get; set; }
        }

        internal sealed class PreparedTextureData
        {
            public PreparedTextureData(int width, int height, byte[] pixels, bool isSrgb = true)
            {
                Width = width;
                Height = height;
                Pixels = pixels;
                IsSrgb = isSrgb;
            }

            public int Width { get; }
            public int Height { get; }
            public byte[] Pixels { get; }
            public bool IsSrgb { get; }
        }

        private sealed class CompiledShaderBytecodes
        {
            public byte[] VsBytes;
            public byte[] SkinVsBytes;
            public byte[] PsBytes;
            public byte[] LineVsBytes;
            public byte[] ColoredLineVsBytes;
            public byte[] BackdropVsBytes;
            public byte[] GridPsBytes;
            public byte[] ContactShadowPsBytes;
            public byte[] BackdropPsBytes;
            public byte[] BoundsPsBytes;
            public byte[] Skeleton3DVsBytes;
            public byte[] SkeletonPsBytes;
            public byte[] ParticleVsBytes;
            public byte[] ParticlePsBytes;
        }

        internal readonly struct ParticleBillboard
        {
            public ParticleBillboard(Vector3 position, float width, float height, float rotationRad, Vector4 colorRgba, Vector4 uvRect)
            {
                Position = position;
                Width = width;
                Height = height;
                RotationRad = rotationRad;
                ColorRgba = colorRgba;
                UvRect = uvRect;
            }

            public Vector3 Position { get; }
            public float Width { get; }
            public float Height { get; }
            public float RotationRad { get; }
            public Vector4 ColorRgba { get; }
            public Vector4 UvRect { get; }
        }

        internal sealed class ParticleRenderBatch
        {
            public string TextureKey { get; set; }
            public NativeTexturePixels TexturePixels { get; set; }
            public bool Additive { get; set; }
            public IReadOnlyList<ParticleBillboard> Billboards { get; set; }
        }

        private sealed class TextureGpuResource : IDisposable
        {
            public TextureGpuResource(ID3D11Texture2D texture, ID3D11ShaderResourceView view)
            {
                Texture = texture;
                View = view;
            }

            public ID3D11Texture2D Texture { get; }
            public ID3D11ShaderResourceView View { get; }

            public void Dispose()
            {
                View?.Dispose();
                Texture?.Dispose();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        internal readonly struct NativeVertex
        {
            public readonly Vector3 Position;
            public readonly Vector3 Normal;
            public readonly Vector2 Uv;
            public NativeVertex(Vector3 position, Vector3 normal, Vector2 uv) { Position = position; Normal = normal; Uv = uv; }
        }

        [StructLayout(LayoutKind.Sequential)]
        internal readonly struct ColoredVertex
        {
            public readonly Vector3 Position;
            public readonly Vector4 Color;
            public ColoredVertex(Vector3 position, Vector4 color) { Position = position; Color = color; }
        }

        [StructLayout(LayoutKind.Sequential)]
        internal readonly struct SkeletonVertex
        {
            public readonly Vector3 Position;
            public readonly Vector3 Normal;
            public readonly Vector4 Color;
            public SkeletonVertex(Vector3 position, Vector3 normal, Vector4 color) { Position = position; Normal = normal; Color = color; }
        }

        private readonly List<ParticleBillboard> sortedParticles = new();
        private float[] particleUploadFloats = Array.Empty<float>();

        [StructLayout(LayoutKind.Sequential)]
        private readonly struct ParticleVertex
        {
            public readonly Vector3 Position;
            public readonly Vector2 Uv;
            public readonly Vector4 Color;
            public ParticleVertex(Vector3 position, Vector2 uv, Vector4 color) { Position = position; Uv = uv; Color = color; }
        }

        private static Vector3 SrgbToLinear(float r, float g, float b)
        {
            return new Vector3(MathF.Pow(r, 2.2f), MathF.Pow(g, 2.2f), MathF.Pow(b, 2.2f));
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CameraTransformData
        {
            public Matrix4x4 Transform;
            public Matrix4x4 ModelTransform;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LightingData
        {
            public Vector4 KeyDirIntensity;
            public Vector4 KeyColor;
            public Vector4 FillDirIntensity;
            public Vector4 FillColor;
            public Vector4 RimDirIntensity;
            public Vector4 RimColor;
            public Vector4 HemiSky;
            public Vector4 HemiGround;
            public Vector4 CameraPos;
            public Vector4 Flags;
            public Vector4 Effects;
            public Vector4 Samplers;
            public Vector4 PbrParams;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GridCameraData
        {
            public Vector4 CameraPos;
            public Vector4 FocusPos;
            public Vector4 ThemeAndScale;
        }

        private readonly object dynamicVertexLock = new object();

        private sealed class GpuMesh : IDisposable
        {
            public NativeVertex[] BaseVertices;
            public NativeVertex[] PendingDynamicVertices;
            public NativeVertex[] DynamicVertexScratch;
            public ID3D11Buffer VertexBuffer;
            public ID3D11Buffer IndexBuffer;
            public uint IndexCount;
            public string LodName;
            public string Material;
            public string Shader;
            public uint ShaderFileHash;
            public string ShaderBucket;
            public byte RenderBucket;
            public float EmissiveStrength;
            public string ComponentName;
            public bool IsPedMesh;
            public bool IsDynamicSkinned;
            public string BoneName;
            public string PartGroup;
            public bool IsVehiclePaint;
            public bool IsHitboxMesh;
            public string ModCategory = string.Empty;
            public Vector3 ModInstallSlideOffset;
            public float ModInstallAnimProgress = 1f;
            public DateTime ModInstallStartUtc;
            public Matrix4x4 LocalTransform = Matrix4x4.Identity;
            public ID3D11ShaderResourceView DiffuseView;
            public ID3D11ShaderResourceView NormalView;
            public ID3D11ShaderResourceView SpecView;
            public ID3D11ShaderResourceView DetailView;
            public ID3D11ShaderResourceView MaskView;
            public ID3D11ShaderResourceView EnvironmentView;
            public bool Visible;
            public bool PreferBackfaceCulling;
            public bool IsHair => IsHairMesh(ComponentName, Shader, ShaderFileHash);
            public bool IsTransparent => IsTransparentBucket(ShaderBucket, RenderBucket, ShaderFileHash);
            public bool IsCutout => (ShaderBucket ?? string.Empty).StartsWith("Cutout", StringComparison.OrdinalIgnoreCase);
            public bool IsDecal => string.Equals(ShaderBucket, "Decal", StringComparison.OrdinalIgnoreCase);
            public ID3D11Buffer SkinVertexBuffer;
            public NativeMesh SkinSource;
            public int SkinBoneCount;
            public bool UseGpuSkinning;
            public void Dispose() { IndexBuffer?.Dispose(); VertexBuffer?.Dispose(); SkinVertexBuffer?.Dispose(); }
        }
    }
}
