#nullable enable
namespace Iyahon_D3D11Renderer_Core.Cycles;

/// <summary>
/// Cycles GPU パストレーシングおよび A-Trous ウェーブレットデノイザーの HLSL (cs_5_0) コード。
/// FXC の文字列リテラル／コンパイル互換性のためシェーダーコード内コメントは ASCII のみとする。
/// </summary>
internal static class CyclesShaderCode
{
    public const string PathTraceHlsl = @"
// Cycles Path Tracer Compute Shader (cs_5_0)
cbuffer CbCyclesFrame : register(b0)
{
    row_major float4x4 InvCameraMatrix;
    row_major float4x4 CameraMatrix;

    float4 CameraPosAndHalfW;             // xyz = camPos, w = HalfW
    float4 ScreenAndHalfH;                // x = traceW, y = traceH, z = HalfH, w = clampIndirect

    int    SamplesThisPass;
    int    MaxBounces;
    int    SampleOffset;
    int    FrameSeed;

    int    TlasRootNode;
    int    LightCount;
    int    TotalSamples;
    float  UseSimpleLight;

    float4 EnvParams0;                    // x = hasEnvMap, y = envRotRad, z = envExposure, w = envMaxMip
    float4 EnvParams1;                    // x = iblIntensity, y = ambientIntensity, z = showSkybox, w = skyboxBlur
    float4 SkyColorAndRefl;               // rgb = skyColorLinear, w = envReflectionIntensity
    float4 AmbientColorAndDefaultRough;   // rgb = ambientColorLinear, w = defaultRoughness
    float4 DofParams;                     // x = enabled, y = focusDistance, z = apertureRadius, w = pad
    float4 FogParams0;                    // rgb = fogColorLinear, w = fogDensity
    float4 FogParams1;                    // x = fogStart, y = fogEnd, z = heightFogStrength, w = heightFogBaseY
    float4 FogParams2;                    // x = fogMode, y = heightFalloff, z = fogScattering, w = fogBgBlend

    int    MaxDiffuseBounces;
    int    MaxGlossyBounces;
    int    MaxTransmissionBounces;
    int    MaxTransparentBounces;

    float  FilterGlossy;
    float  NoiseThreshold;
    float  TransparentGlass;
    float  TotalEmissivePower;

    int    EmissiveTriCount;
    int    MinAdaptiveSamples;
    int    VolStepCount;
    int    _padExtra;

    float4 VolParams0;                    // x=VolIntensity, y=VolMaxDist, z=FogAnisotropy, w=VolNoiseStrength
    float4 VolParams1;                    // x=VolNoiseScale, y=VolNoiseOffset, z=pad, w=pad
    row_major float4x4 PrevInvCameraMatrix;
    float4 DofBokehParams;                // x=blades, y=rotRad, z=anamorphicRatio, w=motionBlurShutter
};

struct CyclesBvhNode
{
    float3 BoundsMin;
    int    LeftFirst;
    float3 BoundsMax;
    int    TriCount;
};

struct CyclesTriPos
{
    float3 P0;
    int    LocalPartIdx;
    float3 E1;
    float  _pad1;
    float3 E2;
    float  _pad2;
};

struct CyclesTriAttr
{
    float3 N0;
    float  U0;
    float3 N1;
    float  V0;
    float3 N2;
    float  U1;
    float  V1;
    float  U2;
    float  V2;
    uint   PackedColor;
};

struct CyclesInstance
{
    row_major float4x4 InvWorld;
    row_major float4x4 World;
    float3 WorldBoundsMin;
    int    BlasRootNode;
    float3 WorldBoundsMax;
    int    TriBaseOffset;
    int    MaterialBaseOffset;
    int    Flags;
    float  Opacity;
    float  _pad;
};

struct CyclesMaterial
{
    float4 BaseColor;
    float4 EmissiveColor;
    float4 PbrParams;         // x = Metallic, y = Roughness, z = Transmission, w = Ior
    float4 CoatAndSubsurface; // x = CoatWeight, y = CoatRoughness, z = SubsurfaceWeight, w = SheenWeight

    int    AlbedoSlice;
    int    NormalSlice;
    int    RoughMetalSlice;
    int    EmissiveSlice;

    int    TransmissionSlice;
    int    RoughMetalPacking;
    float  NormalScale;
    int    Flags;

    float4 LayerUvTransform;
    float4 LayerUvExtra;
    float4 SheenAndExtra;
};

struct CyclesLight
{
    float4 PositionAndType;       // w: 0=Dir, 1=Point, 2=Spot, 3=Area
    float4 DirectionAndIntensity;
    float4 ColorAndRange;
    float4 SpotAndAreaParams;     // x=cosInner, y=cosOuter, z=areaW, w=areaH
    float4 AreaRightAndSoftness;  // xyz=areaRight, w=softness
    float4 AreaUpAndShadow;       // xyz=areaUp, w=shadowIntensity
    float4 Extra;                 // x=castShadow, y=lightRadius
};

struct CyclesEmissiveTri
{
    float3 P0;
    float  Cdf;
    float3 E1;
    float  Area;
    float3 E2;
    float  Pdf;
    float3 Radiance;
    float  _pad;
};

StructuredBuffer<CyclesBvhNode>     gTlasNodes     : register(t0);
StructuredBuffer<CyclesInstance>    gInstances     : register(t1);
StructuredBuffer<CyclesBvhNode>     gBlasNodes     : register(t2);
StructuredBuffer<CyclesTriPos>      gTriPos        : register(t3);
StructuredBuffer<CyclesTriAttr>     gTriAttr       : register(t4);
StructuredBuffer<CyclesMaterial>    gMaterials     : register(t5);
StructuredBuffer<CyclesLight>       gLights        : register(t6);
Texture2DArray<float4>              gTexArray      : register(t7);
Texture2D<float4>                   gEnvMap        : register(t8);
StructuredBuffer<float>             gEnvMarginal   : register(t9);
StructuredBuffer<float>             gEnvCond       : register(t10);
StructuredBuffer<float>             gEnvPdf        : register(t11);
StructuredBuffer<CyclesEmissiveTri> gEmissiveTris  : register(t12);

SamplerState gLinearWrap  : register(s0);
SamplerState gLinearClamp : register(s1);
SamplerState gEnvSampler  : register(s2);

RWTexture2D<float4> gAccum          : register(u0);
RWTexture2D<float4> gAlbedoAov      : register(u1);
RWTexture2D<float4> gNormalDepthAov : register(u2);
RWTexture2D<float4> gStats          : register(u3);

static const float PI_C = 3.14159265;
static const float TWO_PI_C = 6.28318530;

static const int INST_DISABLE_SHADOW = 1;
static const int INST_CULL_BACKFACE  = 2;
static const int INST_NEGATIVE_DET   = 8;
static const int INST_ALL_OPAQUE     = 16;

static const int MAT_FORCE_OPAQUE   = 1;
static const int MAT_CLAMP_UV       = 2;
static const int MAT_IS_DIFFUSE_ONLY= 4;
static const int MAT_HAS_VCOLOR     = 8;
static const int MAT_PREMULTIPLIED  = 16;
static const int MAT_LAYER_ALBEDO   = 32;
static const int MAT_LAYER_EMISSIVE = 64;
static const int MAT_SHADOW_CATCHER = 128;
static const int MAT_EMISSIVE_NEE   = 256;
static const int MAT_OPAQUE_SHADOW  = 512;
static const int MAT_UNLIT          = 1024;
static const int MAT_ALPHA_MASK     = 2048;

// --- RNG (PCG32 + Owen-scrambled Sobol-Burley QMC) ---

uint PcgHash(inout uint state)
{
    state = state * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

float Rand01(inout uint state)
{
    return float(PcgHash(state) & 0x00FFFFFFu) * (1.0 / 16777216.0);
}

float2 R2Sequence(uint idx, uint seed)
{
    uint h1 = seed * 747796405u + 2891336453u;
    h1 = ((h1 >> ((h1 >> 28u) + 4u)) ^ h1) * 277803737u;
    uint h2 = h1 * 747796405u + 2891336453u;
    h2 = ((h2 >> ((h2 >> 28u) + 4u)) ^ h2) * 277803737u;
    float2 u0 = float2(float(h1 & 0x00FFFFFFu), float(h2 & 0x00FFFFFFu)) * (1.0 / 16777216.0);
    float n = float(idx + 1u);
    return frac(u0 + float2(0.7548776662, 0.5698402909) * n);
}

float2 QmcRand2D(int sampleIdx, int bounce, uint dimSalt, uint qmcSeed, inout uint rng)
{
    if (bounce <= 1)
        return R2Sequence(uint(sampleIdx), qmcSeed ^ dimSalt ^ (uint(bounce + 1) * 0x9E3779B1u));
    return float2(Rand01(rng), Rand01(rng));
}

// --- Color helpers ---

float SrgbToLinScalar(float x)
{
    x = max(x, 0.0);
    return (x <= 0.04045) ? (x / 12.92) : pow((x + 0.055) / 1.055, 2.4);
}

float3 SrgbToLin(float3 c)
{
    return float3(SrgbToLinScalar(c.x), SrgbToLinScalar(c.y), SrgbToLinScalar(c.z));
}

float4 UnpackRGBA8(uint packed)
{
    return float4(
        float(packed & 0xFFu) / 255.0,
        float((packed >> 8u) & 0xFFu) / 255.0,
        float((packed >> 16u) & 0xFFu) / 255.0,
        float((packed >> 24u) & 0xFFu) / 255.0);
}

float2 TransformLayerUv(float2 uv, CyclesMaterial mat)
{
    float2 centered = uv - float2(0.5, 0.5);
    float s, c;
    sincos(mat.LayerUvExtra.x, s, c);
    float2 rot = float2(centered.x * c - centered.y * s, centered.x * s + centered.y * c) + float2(0.5, 0.5);
    if (mat.LayerUvExtra.y > 0.5)
        rot.y = 1.0 - rot.y;
    return rot * mat.LayerUvTransform.xy + mat.LayerUvTransform.zw;
}

float4 SampleAtlas(int slice, float2 uv, bool clampUv)
{
    if (clampUv)
        return gTexArray.SampleLevel(gLinearClamp, float3(saturate(uv), float(slice)), 0);
    return gTexArray.SampleLevel(gLinearWrap, float3(uv, float(slice)), 0);
}

// --- Environment ---

float2 DirToEquirect(float3 dir, float rotRad)
{
    float3 d = normalize(dir);
    float s, c;
    sincos(rotRad, s, c);
    float3 r = float3(d.x * c + d.z * s, d.y, -d.x * s + d.z * c);
    float u = atan2(r.x, -r.z) * (1.0 / TWO_PI_C) + 0.5;
    float v = acos(clamp(-r.y, -1.0, 1.0)) * (1.0 / PI_C);
    float2 uv = float2(u, v);
    return uv;
}

float3 EquirectToDir(float2 uv, float rotRad)
{
    float phi = (uv.x - 0.5) * TWO_PI_C;
    float theta = clamp(uv.y, 0.0005, 0.9995) * PI_C;
    float sT = sin(theta);
    float3 r = float3(sT * sin(phi), -cos(theta), -sT * cos(phi));
    float s, c;
    sincos(rotRad, s, c);
    return normalize(float3(r.x * c - r.z * s, r.y, r.x * s + r.z * c));
}

float EvalEnvPdf(float3 dir)
{
    float2 uv = DirToEquirect(dir, EnvParams0.y);
    int ix = clamp(int(frac(uv.x) * 128.0), 0, 127);
    int iy = clamp(int(saturate(uv.y) * 64.0), 0, 63);
    return max(gEnvPdf[iy * 128 + ix], 1e-5);
}

void SampleEnvImportance(float2 uIn, out float3 outDir, out float3 outRad, out float outPdf)
{
    float u1 = uIn.x;
    float u2 = uIn.y;

    int lo = 0;
    int hi = 63;
    for (int s = 0; s < 6; s++)
    {
        int mid = (lo + hi) >> 1;
        if (u1 <= gEnvMarginal[mid]) hi = mid;
        else lo = mid + 1;
    }
    int iy = clamp(lo, 0, 63);
    float cdfPrevY = (iy > 0) ? gEnvMarginal[iy - 1] : 0.0;
    float cdfCurY  = gEnvMarginal[iy];
    float dv = saturate((u1 - cdfPrevY) / max(cdfCurY - cdfPrevY, 1e-6));
    float v = (float(iy) + dv) * (1.0 / 64.0);

    int rowBase = iy * 128;
    lo = 0;
    hi = 127;
    for (int s2 = 0; s2 < 7; s2++)
    {
        int mid2 = (lo + hi) >> 1;
        if (u2 <= gEnvCond[rowBase + mid2]) hi = mid2;
        else lo = mid2 + 1;
    }
    int ix = clamp(lo, 0, 127);
    float cdfPrevX = (ix > 0) ? gEnvCond[rowBase + ix - 1] : 0.0;
    float cdfCurX  = gEnvCond[rowBase + ix];
    float du = saturate((u2 - cdfPrevX) / max(cdfCurX - cdfPrevX, 1e-6));
    float u = (float(ix) + du) * (1.0 / 128.0);

    outDir = EquirectToDir(float2(u, v), EnvParams0.y);
    outPdf = max(gEnvPdf[rowBase + ix], 1e-5);
    float2 eqUv = float2(u, v);
    outRad = min(gEnvMap.SampleLevel(gEnvSampler, eqUv, 0.0).rgb * max(EnvParams0.z, 0.0), 128.0);
}

float3 EvalProceduralSky(float3 dir, float blurAmount)
{
    float3 d = normalize(dir);
    float up = -d.y; // YMM4: -Y is UP
    float3 groundCol = AmbientColorAndDefaultRough.rgb * 0.85;
    float3 horizonCol = float3(0.42, 0.45, 0.49);
    float3 skyCol = SkyColorAndRefl.rgb * 1.15;

    float3 sharp = (up >= 0.0)
        ? lerp(horizonCol, skyCol, pow(up, 0.6))
        : lerp(horizonCol, groundCol, pow(-up, 0.7));

    float3 softboxDir = normalize(float3(0.35, -0.82, 0.45));
    float softboxSpec = smoothstep(0.65, 0.97, dot(d, softboxDir));
    float windowPanel = smoothstep(0.55, 0.92, dot(d, normalize(float3(-0.78, -0.35, 0.52))));
    float gloss = pow(saturate(1.0 - blurAmount), 2.0);
    sharp += float3(0.65, 0.63, 0.60) * softboxSpec * (0.20 + 0.80 * gloss);
    sharp += float3(0.30, 0.36, 0.44) * windowPanel * (0.15 + 0.65 * gloss);

    float3 hemi = lerp(horizonCol, (up >= 0.0 ? skyCol : groundCol), abs(up) * 0.7);
    return lerp(sharp, hemi, saturate(blurAmount * 0.92));
}

float3 SampleEnvironment(float3 dir, float mipHint)
{
    if (EnvParams0.x > 0.5)
    {
        float2 uv = DirToEquirect(dir, EnvParams0.y);
        float mip = clamp(mipHint * EnvParams0.w, 0.0, EnvParams0.w);
        return min(gEnvMap.SampleLevel(gEnvSampler, uv, mip).rgb * max(EnvParams0.z, 0.0), 128.0);
    }
    return EvalProceduralSky(dir, mipHint) * max(EnvParams0.z, 0.0);
}

// --- Orthonormal basis & Sampling ---

void BuildOnb(float3 N, out float3 T, out float3 B)
{
    float s = (N.z >= 0.0) ? 1.0 : -1.0;
    float a = -1.0 / (s + N.z);
    float b = N.x * N.y * a;
    T = float3(1.0 + s * N.x * N.x * a, s * b, -s * N.x);
    B = float3(b, s + N.y * N.y * a, -N.y);
}

float3 SampleCosineHemisphereU(float3 N, float2 u)
{
    float phi = TWO_PI_C * u.x;
    float cosTheta = sqrt(u.y);
    float sinTheta = sqrt(max(0.0, 1.0 - u.y));
    float s, c;
    sincos(phi, s, c);
    float3 T, B;
    BuildOnb(N, T, B);
    return normalize(T * (c * sinTheta) + B * (s * sinTheta) + N * cosTheta);
}

float3 SampleCosineHemisphere(float3 N, inout uint rng)
{
    return SampleCosineHemisphereU(N, float2(Rand01(rng), Rand01(rng)));
}

// Heitz GGX VNDF sampling
float3 SampleGgxVndfU(float3 Vworld, float3 N, float roughness, float2 u)
{
    float a = clamp(roughness * roughness, 0.001, 1.0);
    float3 T, B;
    BuildOnb(N, T, B);

    float3 V = float3(dot(Vworld, T), dot(Vworld, B), dot(Vworld, N));
    if (V.z <= 0.0001) return N;

    float3 Vh = normalize(float3(a * V.x, a * V.y, V.z));
    float lensq = Vh.x * Vh.x + Vh.y * Vh.y;
    float3 T1 = lensq > 1e-7 ? float3(-Vh.y, Vh.x, 0.0) * rsqrt(lensq) : float3(1.0, 0.0, 0.0);
    float3 T2 = cross(Vh, T1);

    float r = sqrt(u.x);
    float phi = TWO_PI_C * u.y;
    float s, c;
    sincos(phi, s, c);
    float t1 = r * c;
    float t2 = r * s;
    float sel = 0.5 * (1.0 + Vh.z);
    t2 = lerp(sqrt(max(0.0, 1.0 - t1 * t1)), t2, sel);

    float3 Nh = t1 * T1 + t2 * T2 + sqrt(max(0.0, 1.0 - t1 * t1 - t2 * t2)) * Vh;
    float3 Hlocal = normalize(float3(a * Nh.x, a * Nh.y, max(0.0, Nh.z)));
    return normalize(T * Hlocal.x + B * Hlocal.y + N * Hlocal.z);
}

float3 SampleGgxVndf(float3 Vworld, float3 N, float roughness, inout uint rng)
{
    return SampleGgxVndfU(Vworld, N, roughness, float2(Rand01(rng), Rand01(rng)));
}

void ComputeAnisoAlpha(float roughness, float anisotropic, out float ax, out float ay)
{
    float r2 = clamp(roughness * roughness, 0.002, 1.0);
    float aspect = sqrt(max(1.0 - 0.9 * saturate(anisotropic), 0.02));
    ax = max(r2 / aspect, 0.001);
    ay = max(r2 * aspect, 0.001);
}

float D_GGX_Aniso(float3 H, float3 N, float3 T, float3 B, float ax, float ay)
{
    float th = dot(T, H);
    float bh = dot(B, H);
    float nh = saturate(dot(N, H));
    float d = (th * th) / (ax * ax) + (bh * bh) / (ay * ay) + nh * nh;
    return 1.0 / max(PI_C * ax * ay * d * d, 1e-6);
}

float G1_Smith_Aniso(float3 W, float3 N, float3 T, float3 B, float ax, float ay)
{
    float wz = max(dot(N, W), 0.0001);
    float wx = dot(T, W);
    float wy = dot(B, W);
    return (2.0 * wz) / max(wz + sqrt(wz * wz + ax * ax * wx * wx + ay * ay * wy * wy), 1e-5);
}

float3 SampleGgxVndfAnisoU(float3 Vworld, float3 N, float3 T, float3 B, float ax, float ay, float2 u)
{
    float3 V = float3(dot(Vworld, T), dot(Vworld, B), dot(Vworld, N));
    if (V.z <= 0.0001) return N;

    float3 Vh = normalize(float3(ax * V.x, ay * V.y, V.z));
    float lensq = Vh.x * Vh.x + Vh.y * Vh.y;
    float3 T1 = lensq > 1e-7 ? float3(-Vh.y, Vh.x, 0.0) * rsqrt(lensq) : float3(1.0, 0.0, 0.0);
    float3 T2 = cross(Vh, T1);

    float r = sqrt(u.x);
    float phi = TWO_PI_C * u.y;
    float s, c;
    sincos(phi, s, c);
    float t1 = r * c;
    float t2 = r * s;
    float sel = 0.5 * (1.0 + Vh.z);
    t2 = lerp(sqrt(max(0.0, 1.0 - t1 * t1)), t2, sel);

    float3 Nh = t1 * T1 + t2 * T2 + sqrt(max(0.0, 1.0 - t1 * t1 - t2 * t2)) * Vh;
    float3 Hlocal = normalize(float3(ax * Nh.x, ay * Nh.y, max(0.0, Nh.z)));
    return normalize(T * Hlocal.x + B * Hlocal.y + N * Hlocal.z);
}

float3 SampleGgxVndfAniso(float3 Vworld, float3 N, float3 T, float3 B, float ax, float ay, inout uint rng)
{
    return SampleGgxVndfAnisoU(Vworld, N, T, B, ax, ay, float2(Rand01(rng), Rand01(rng)));
}

// --- Ray / AABB & BVH Traversal ---

float RayAabbDist(float3 origin, float3 invDir, float3 bMin, float3 bMax, float tMax)
{
    float3 t0 = (bMin - origin) * invDir;
    float3 t1 = (bMax - origin) * invDir;
    float3 tMin = min(t0, t1);
    float3 tMaxV = max(t0, t1);
    float enter = max(max(tMin.x, tMin.y), max(tMin.z, 0.0));
    float exit  = min(min(tMaxV.x, tMaxV.y), min(tMaxV.z, tMax));
    return (enter <= exit) ? enter : 1e30;
}

float3 SafeInvDir(float3 d)
{
    return float3(
        abs(d.x) > 1e-8 ? (1.0 / d.x) : (d.x >= 0.0 ? 1e8 : -1e8),
        abs(d.y) > 1e-8 ? (1.0 / d.y) : (d.y >= 0.0 ? 1e8 : -1e8),
        abs(d.z) > 1e-8 ? (1.0 / d.z) : (d.z >= 0.0 ? 1e8 : -1e8));
}

struct HitInfo
{
    float  t;
    int    instIdx;
    int    triIdx;
    float  u;
    float  v;
    bool   hit;
};

HitInfo TraceClosestHit(float3 rayOrigin, float3 rayDir, float tMax, int skipInst, int skipTri)
{
    HitInfo best;
    best.t = tMax;
    best.instIdx = -1;
    best.triIdx = -1;
    best.u = 0.0;
    best.v = 0.0;
    best.hit = false;

    uint numTlas, tStride;
    gTlasNodes.GetDimensions(numTlas, tStride);
    uint numInst, iStride;
    gInstances.GetDimensions(numInst, iStride);
    if (TlasRootNode < 0 || numTlas == 0 || numInst == 0)
        return best;

    float3 invWorldDir = SafeInvDir(rayDir);
    if (RayAabbDist(rayOrigin, invWorldDir, gTlasNodes[TlasRootNode].BoundsMin, gTlasNodes[TlasRootNode].BoundsMax, best.t) > best.t)
        return best;

    int tStack[24];
    int tsp = 0;
    int tCur = TlasRootNode;

    [loop]
    for (int iter = 0; iter < 512; iter++)
    {
        CyclesBvhNode tNode = gTlasNodes[tCur];
        if (tNode.TriCount > 0)
        {
            for (int ii = 0; ii < tNode.TriCount; ii++)
            {
                int instIdx = tNode.LeftFirst + ii;
                CyclesInstance inst = gInstances[instIdx];

                float3 lOrig = mul(float4(rayOrigin, 1.0), inst.InvWorld).xyz;
                float3 lDir  = mul(float4(rayDir, 0.0), inst.InvWorld).xyz;
                float3 lInv  = SafeInvDir(lDir);

                if (RayAabbDist(lOrig, lInv, gBlasNodes[inst.BlasRootNode].BoundsMin, gBlasNodes[inst.BlasRootNode].BoundsMax, best.t) <= best.t)
                {
                    int bStack[36];
                    int bsp = 0;
                    int bCur = inst.BlasRootNode;
                    bool cullBack = (inst.Flags & INST_CULL_BACKFACE) != 0;
                    bool negDet   = (inst.Flags & INST_NEGATIVE_DET) != 0;

                    [loop]
                    for (int bIter = 0; bIter < 2048; bIter++)
                    {
                        CyclesBvhNode bNode = gBlasNodes[bCur];
                        if (bNode.TriCount > 0)
                        {
                            for (int k = 0; k < bNode.TriCount; k++)
                            {
                                int triIdx = bNode.LeftFirst + k;
                                if (instIdx == skipInst && triIdx == skipTri) continue;
                                CyclesTriPos tri = gTriPos[triIdx];
                                float3 pvec = cross(lDir, tri.E2);
                                float det = dot(tri.E1, pvec);
                                if (abs(det) < 1e-8) continue;
                                if (cullBack)
                                {
                                    float orientedDet = negDet ? -det : det;
                                    if (orientedDet > 0.0) continue; // backface in RH Y-flip convention
                                }
                                float invDet = 1.0 / det;
                                float3 tvec = lOrig - tri.P0;
                                float u = dot(tvec, pvec) * invDet;
                                if (u < 0.0 || u > 1.0) continue;
                                float3 qvec = cross(tvec, tri.E1);
                                float v = dot(lDir, qvec) * invDet;
                                if (v < 0.0 || u + v > 1.0) continue;
                                float tHit = dot(tri.E2, qvec) * invDet;
                                if (tHit > 1e-4 && tHit < best.t)
                                {
                                    best.t = tHit;
                                    best.instIdx = instIdx;
                                    best.triIdx = triIdx;
                                    best.u = u;
                                    best.v = v;
                                    best.hit = true;
                                }
                            }
                            if (bsp == 0) break;
                            bCur = bStack[--bsp];
                        }
                        else
                        {
                            int left = bCur + 1;
                            int right = bNode.LeftFirst;
                            float tL = RayAabbDist(lOrig, lInv, gBlasNodes[left].BoundsMin, gBlasNodes[left].BoundsMax, best.t);
                            float tR = RayAabbDist(lOrig, lInv, gBlasNodes[right].BoundsMin, gBlasNodes[right].BoundsMax, best.t);
                            bool hL = tL <= best.t;
                            bool hR = tR <= best.t;
                            if (hL && hR)
                            {
                                if (tL <= tR)
                                {
                                    if (bsp < 36) bStack[bsp++] = right;
                                    bCur = left;
                                }
                                else
                                {
                                    if (bsp < 36) bStack[bsp++] = left;
                                    bCur = right;
                                }
                            }
                            else if (hL) bCur = left;
                            else if (hR) bCur = right;
                            else
                            {
                                if (bsp == 0) break;
                                bCur = bStack[--bsp];
                            }
                        }
                    }
                }
            }
            if (tsp == 0) break;
            tCur = tStack[--tsp];
        }
        else
        {
            int tL = tCur + 1;
            int tR = tNode.LeftFirst;
            float dL = RayAabbDist(rayOrigin, invWorldDir, gTlasNodes[tL].BoundsMin, gTlasNodes[tL].BoundsMax, best.t);
            float dR = RayAabbDist(rayOrigin, invWorldDir, gTlasNodes[tR].BoundsMin, gTlasNodes[tR].BoundsMax, best.t);
            bool hL = dL <= best.t;
            bool hR = dR <= best.t;
            if (hL && hR)
            {
                if (dL <= dR)
                {
                    if (tsp < 24) tStack[tsp++] = tR;
                    tCur = tL;
                }
                else
                {
                    if (tsp < 24) tStack[tsp++] = tL;
                    tCur = tR;
                }
            }
            else if (hL) tCur = tL;
            else if (hR) tCur = tR;
            else
            {
                if (tsp == 0) break;
                tCur = tStack[--tsp];
            }
        }
    }

    return best;
}

float3 TraceShadowRay(float3 rayOrigin, float3 rayDir, float maxDist, int skipInst, int skipTri, inout uint rng)
{
    uint numTlas, tStride;
    gTlasNodes.GetDimensions(numTlas, tStride);
    uint numInst, iStride;
    gInstances.GetDimensions(numInst, iStride);
    if (TlasRootNode < 0 || numTlas == 0 || numInst == 0)
        return float3(1.0, 1.0, 1.0);

    float3 invWorldDir = SafeInvDir(rayDir);
    if (RayAabbDist(rayOrigin, invWorldDir, gTlasNodes[TlasRootNode].BoundsMin, gTlasNodes[TlasRootNode].BoundsMax, maxDist) > maxDist)
        return float3(1.0, 1.0, 1.0);

    float3 visibility = float3(1.0, 1.0, 1.0);
    int tStack[24];
    int tsp = 0;
    int tCur = TlasRootNode;

    [loop]
    for (int iter = 0; iter < 512; iter++)
    {
        CyclesBvhNode tNode = gTlasNodes[tCur];
        if (tNode.TriCount > 0)
        {
            for (int ii = 0; ii < tNode.TriCount; ii++)
            {
                int instIdx = tNode.LeftFirst + ii;
                CyclesInstance inst = gInstances[instIdx];
                if ((inst.Flags & INST_DISABLE_SHADOW) != 0) continue;
                bool instAllOpaque = (inst.Flags & INST_ALL_OPAQUE) != 0;

                float3 lOrig = mul(float4(rayOrigin, 1.0), inst.InvWorld).xyz;
                float3 lDir  = mul(float4(rayDir, 0.0), inst.InvWorld).xyz;
                float3 lInv  = SafeInvDir(lDir);

                if (RayAabbDist(lOrig, lInv, gBlasNodes[inst.BlasRootNode].BoundsMin, gBlasNodes[inst.BlasRootNode].BoundsMax, maxDist) <= maxDist)
                {
                    int bStack[36];
                    int bsp = 0;
                    int bCur = inst.BlasRootNode;

                    [loop]
                    for (int bIter = 0; bIter < 2048; bIter++)
                    {
                        CyclesBvhNode bNode = gBlasNodes[bCur];
                        if (bNode.TriCount > 0)
                        {
                            for (int k = 0; k < bNode.TriCount; k++)
                            {
                                int triIdx = bNode.LeftFirst + k;
                                if (instIdx == skipInst && triIdx == skipTri) continue;
                                CyclesTriPos tri = gTriPos[triIdx];
                                float3 pvec = cross(lDir, tri.E2);
                                float det = dot(tri.E1, pvec);
                                if (abs(det) < 1e-8) continue;
                                float invDet = 1.0 / det;
                                float3 tvec = lOrig - tri.P0;
                                float u = dot(tvec, pvec) * invDet;
                                if (u < 0.0 || u > 1.0) continue;
                                float3 qvec = cross(tvec, tri.E1);
                                float v = dot(lDir, qvec) * invDet;
                                if (v < 0.0 || u + v > 1.0) continue;
                                float tHit = dot(tri.E2, qvec) * invDet;
                                if (tHit > 1e-3 && tHit < maxDist)
                                {
                                    if (instAllOpaque)
                                        return float3(0.0, 0.0, 0.0);

                                    int matIdx = inst.MaterialBaseOffset + tri.LocalPartIdx;
                                    CyclesMaterial mat = gMaterials[matIdx];
                                    if ((mat.Flags & MAT_SHADOW_CATCHER) != 0) continue;
                                    if ((mat.Flags & MAT_OPAQUE_SHADOW) != 0 && inst.Opacity >= 0.999)
                                        return float3(0.0, 0.0, 0.0);

                                    float alpha = mat.BaseColor.a;
                                    float3 texRgb = float3(1.0, 1.0, 1.0);
                                    if (mat.AlbedoSlice >= 0)
                                    {
                                        CyclesTriAttr attr = gTriAttr[triIdx];
                                        float w = 1.0 - u - v;
                                        float2 uv = float2(attr.U0, attr.V0) * w + float2(attr.U1, attr.V1) * u + float2(attr.U2, attr.V2) * v;
                                        if ((mat.Flags & MAT_LAYER_ALBEDO) != 0)
                                            uv = TransformLayerUv(uv, mat);
                                        else if (abs(mat.LayerUvTransform.x - 1.0) > 1e-4)
                                            uv *= mat.LayerUvTransform.xy;
                                        float4 s = SampleAtlas(mat.AlbedoSlice, uv, (mat.Flags & MAT_CLAMP_UV) != 0);
                                        if ((mat.Flags & MAT_FORCE_OPAQUE) == 0)
                                            alpha *= s.a;
                                        if (mat.PbrParams.z > 0.01)
                                            texRgb = ((mat.Flags & MAT_PREMULTIPLIED) != 0 && s.a > 1e-4) ? SrgbToLin(s.rgb / s.a) : SrgbToLin(s.rgb);
                                    }
                                    alpha *= inst.Opacity;
                                    float trans = mat.PbrParams.z;
                                    if ((mat.Flags & MAT_ALPHA_MASK) != 0)
                                    {
                                        if (alpha < max(mat.SheenAndExtra.w, 0.05))
                                            continue;
                                        return float3(0.0, 0.0, 0.0);
                                    }
                                    if (alpha > 0.01)
                                    {
                                        if (trans > 0.01)
                                        {
                                            float3 glassTint = saturate(texRgb * mat.BaseColor.rgb);
                                            float3 lGeo = cross(tri.E1, tri.E2);
                                            float gg = dot(lGeo, lGeo);
                                            float dd = dot(lDir, lDir);
                                            float cosInc = (gg > 1e-16 && dd > 1e-16) ? abs(dot(lGeo, lDir)) * rsqrt(gg * dd) : 1.0;
                                            float iorG = max(mat.PbrParams.w, 1.01);
                                            float f0 = (iorG - 1.0) / (iorG + 1.0);
                                            float f02 = f0 * f0;
                                            float fresnelRefl = f02 + (1.0 - f02) * pow(saturate(1.0 - cosInc), 5.0);
                                            float causticBoost = lerp(1.0, 1.0 + 0.35 * cosInc * cosInc * (1.0 - mat.PbrParams.y), trans);
                                            float3 transColor = glassTint * saturate((1.0 - fresnelRefl) * causticBoost) * (0.25 + 0.75 * trans);
                                            float3 passThrough = lerp(float3(1.0, 1.0, 1.0) - saturate(alpha), transColor, saturate(alpha) * trans);
                                            visibility *= saturate(passThrough);
                                        }
                                        else
                                        {
                                            visibility *= (1.0 - saturate(alpha));
                                        }
                                        if (max(visibility.r, max(visibility.g, visibility.b)) < 0.01)
                                            return float3(0.0, 0.0, 0.0);
                                    }
                                }
                            }
                            if (bsp == 0) break;
                            bCur = bStack[--bsp];
                        }
                        else
                        {
                            int left = bCur + 1;
                            int right = bNode.LeftFirst;
                            float tL = RayAabbDist(lOrig, lInv, gBlasNodes[left].BoundsMin, gBlasNodes[left].BoundsMax, maxDist);
                            float tR = RayAabbDist(lOrig, lInv, gBlasNodes[right].BoundsMin, gBlasNodes[right].BoundsMax, maxDist);
                            bool hL = tL <= maxDist;
                            bool hR = tR <= maxDist;
                            if (hL && hR)
                            {
                                if (tL <= tR)
                                {
                                    if (bsp < 36) bStack[bsp++] = right;
                                    bCur = left;
                                }
                                else
                                {
                                    if (bsp < 36) bStack[bsp++] = left;
                                    bCur = right;
                                }
                            }
                            else if (hL) bCur = left;
                            else if (hR) bCur = right;
                            else
                            {
                                if (bsp == 0) break;
                                bCur = bStack[--bsp];
                            }
                        }
                    }
                }
            }
            if (tsp == 0) break;
            tCur = tStack[--tsp];
        }
        else
        {
            int tL = tCur + 1;
            int tR = tNode.LeftFirst;
            float dL = RayAabbDist(rayOrigin, invWorldDir, gTlasNodes[tL].BoundsMin, gTlasNodes[tL].BoundsMax, maxDist);
            float dR = RayAabbDist(rayOrigin, invWorldDir, gTlasNodes[tR].BoundsMin, gTlasNodes[tR].BoundsMax, maxDist);
            bool hL = dL <= maxDist;
            bool hR = dR <= maxDist;
            if (hL && hR)
            {
                if (dL <= dR)
                {
                    if (tsp < 24) tStack[tsp++] = tR;
                    tCur = tL;
                }
                else
                {
                    if (tsp < 24) tStack[tsp++] = tL;
                    tCur = tR;
                }
            }
            else if (hL) tCur = tL;
            else if (hR) tCur = tR;
            else
            {
                if (tsp == 0) break;
                tCur = tStack[--tsp];
            }
        }
    }

    return visibility;
}

// --- BSDF evaluation (Direct Lighting / NEE) ---

float D_GGX(float ndh, float roughness)
{
    float a = max(roughness * roughness, 0.002);
    float a2 = a * a;
    float d = ndh * ndh * (a2 - 1.0) + 1.0;
    return a2 / max(PI_C * d * d, 1e-6);
}

float G_Smith(float ndv, float ndl, float roughness)
{
    float r = roughness + 1.0;
    float k = (r * r) * 0.125;
    float gv = ndv / max(ndv * (1.0 - k) + k, 1e-5);
    float gl = ndl / max(ndl * (1.0 - k) + k, 1e-5);
    return gv * gl;
}

float3 F_Schlick(float cosT, float3 F0)
{
    float x = saturate(1.0 - cosT);
    float x2 = x * x;
    return F0 + (1.0 - F0) * (x2 * x2 * x);
}

float FresnelDielectric(float cosI, float eta)
{
    float sinT2 = eta * eta * max(0.0, 1.0 - cosI * cosI);
    if (sinT2 >= 1.0) return 1.0;
    float cosT = sqrt(1.0 - sinT2);
    float rs = (eta * cosI - cosT) / max(eta * cosI + cosT, 1e-5);
    float rp = (cosI - eta * cosT) / max(cosI + eta * cosT, 1e-5);
    return 0.5 * (rs * rs + rp * rp);
}

float EvalSheenTerm(float ndv, float ndl, float ndh, float sheenWeight)
{
    if (sheenWeight <= 0.001) return 0.0;
    float r = 0.35;
    float invR = 1.0 / r;
    float sin2 = max(1.0 - ndh * ndh, 1e-5);
    float D = (2.0 + invR) * pow(sin2, invR * 0.5) / TWO_PI_C;
    float G = 1.0 / max(1.0 + ndv + ndl, 0.5);
    return D * G * sheenWeight * 0.35;
}

float3 EvalBsdfPhysical(float3 albedo, float3 N, float3 T, float3 B, float3 V, float3 L, float metallic, float roughness, float anisotropic, float clearcoat, float transmission, float ior, float subsurface, float3 sssColor, float sheen)
{
    float ndlRaw = dot(N, L);
    float ndl = saturate(ndlRaw);
    float ndv = max(dot(N, V), 0.001);

    float3 wrapDiff = float3(0.0, 0.0, 0.0);
    if (subsurface > 0.001)
    {
        float wrap = 0.55 * saturate(subsurface);
        float wrapNdl = saturate((ndlRaw + wrap) / (1.0 + wrap));
        float3 sTint = (dot(sssColor, sssColor) > 1e-4) ? sssColor : float3(1.0, 0.35, 0.2);
        wrapDiff = sTint * albedo * (wrapNdl * (1.0 / PI_C));
    }

    if (ndl <= 0.0)
        return wrapDiff * saturate(subsurface) * (1.0 - metallic) * (1.0 - transmission);

    float3 H = normalize(V + L);
    float ndh = saturate(dot(N, H));
    float vdh = saturate(dot(V, H));

    float f0s = clamp(((ior - 1.0) / (ior + 1.0)), 0.0, 0.99);
    float f0d = f0s * f0s;
    float3 F0 = lerp(float3(f0d, f0d, f0d), albedo, metallic);
    float3 F = F_Schlick(vdh, F0);
    float D, G;
    if (anisotropic > 0.001)
    {
        float ax, ay;
        ComputeAnisoAlpha(roughness, anisotropic, ax, ay);
        D = D_GGX_Aniso(H, N, T, B, ax, ay);
        G = G1_Smith_Aniso(V, N, T, B, ax, ay) * G1_Smith_Aniso(L, N, T, B, ax, ay);
    }
    else
    {
        D = D_GGX(ndh, roughness);
        G = G_Smith(ndv, ndl, roughness);
    }

    float3 spec = (D * G * F) / max(4.0 * ndv * ndl, 1e-4);
    float3 kD = (1.0 - F) * (1.0 - metallic) * (1.0 - transmission);
    float3 stdDiff = kD * albedo * (1.0 / PI_C) * ndl;
    float3 diff = (subsurface > 0.001)
        ? lerp(stdDiff, kD * wrapDiff, saturate(subsurface) * 0.75)
        : stdDiff;
    float3 res = diff + spec * ndl;

    if (sheen > 0.001)
    {
        float shVal = EvalSheenTerm(ndv, ndl, ndh, sheen) * ndl * (1.0 - metallic * 0.7);
        float3 sheenCol = lerp(float3(1.0, 1.0, 1.0), albedo, 0.35);
        res += sheenCol * shVal;
    }

    if (clearcoat > 0.001)
    {
        float cc = saturate(clearcoat);
        float Fc = F_Schlick(vdh, float3(0.04, 0.04, 0.04)).x * cc;
        float Dc = D_GGX(ndh, 0.08);
        float Gc = G_Smith(ndv, ndl, 0.08);
        float ccSpec = (Dc * Gc * Fc) / max(4.0 * ndv * ndl, 1e-4);
        res = res * (1.0 - Fc) + float3(ccSpec, ccSpec, ccSpec) * ndl;
    }

    return res;
}

float G1_Smith_Vndf(float cosT, float roughness)
{
    float a = clamp(roughness * roughness, 0.001, 1.0);
    float a2 = a * a;
    return (2.0 * cosT) / max(cosT + sqrt(a2 + (1.0 - a2) * cosT * cosT), 1e-4);
}

float EvalBsdfPdf(float3 N, float3 T, float3 B, float3 V, float3 L, float3 F0, float metallic, float roughness, float anisotropic, float clearcoat)
{
    float ndl = saturate(dot(N, L));
    float ndv = max(dot(N, V), 0.001);
    if (ndl <= 0.0) return 1e-5;

    float3 H = normalize(V + L);
    float ndh = saturate(dot(N, H));

    float ccProb = (clearcoat > 0.001) ? saturate(clearcoat) * 0.25 : 0.0;
    float3 Fapprox = F_Schlick(ndv, F0);
    float rawSpec = clamp(lerp(0.15, 0.95, max(metallic, max(Fapprox.r, max(Fapprox.g, Fapprox.b)))), 0.10, 0.95);
    float specProb = (1.0 - ccProb) * rawSpec;
    float diffProb = max(1.0 - ccProb - specProb, 0.0);

    float rC = max(roughness, 0.03);
    float pdfSpec;
    if (anisotropic > 0.001)
    {
        float ax, ay;
        ComputeAnisoAlpha(rC, anisotropic, ax, ay);
        pdfSpec = G1_Smith_Aniso(V, N, T, B, ax, ay) * D_GGX_Aniso(H, N, T, B, ax, ay) / max(4.0 * ndv, 1e-4);
    }
    else
    {
        pdfSpec = G1_Smith_Vndf(ndv, rC) * D_GGX(ndh, rC) / max(4.0 * ndv, 1e-4);
    }
    float pdfDiff = ndl * (1.0 / PI_C);
    float pdfCc   = (ccProb > 0.0) ? (G1_Smith_Vndf(ndv, 0.08) * D_GGX(ndh, 0.08) / max(4.0 * ndv, 1e-4)) : 0.0;
    return max(diffProb * pdfDiff + specProb * pdfSpec + ccProb * pdfCc, 1e-5);
}

float3 EvalBsdf(float3 albedo, float3 N, float3 T, float3 B, float3 V, float3 L, float metallic, float roughness, float anisotropic, float clearcoat, float transmission, float ior, float subsurface, float3 sssColor, float sheen)
{
    // Scale YMM4 explicit lights by PI to align with EEVEE intensity convention
    return EvalBsdfPhysical(albedo, N, T, B, V, L, metallic, roughness, anisotropic, clearcoat, transmission, ior, subsurface, sssColor, sheen) * PI_C;
}

float3 EvalSssBackColor(float3 albedo, float subsurface, float3 sssColor, float metallic, float3 Ns, float3 L, float thickness)
{
    if (subsurface <= 0.001 || metallic > 0.95)
        return float3(0.0, 0.0, 0.0);
    float backNdl = saturate(-dot(Ns, L));
    if (backNdl <= 0.001)
        return float3(0.0, 0.0, 0.0);
    float3 sTint = (dot(sssColor, sssColor) > 1e-4) ? sssColor : float3(1.0, 0.35, 0.2);
    float3 sigma = max(float3(1.0, 1.0, 1.0) - sTint * 0.85, 0.05);
    float3 trans = exp(-thickness * 0.025 * sigma);
    return trans * sTint * albedo * (backNdl * (1.0 / PI_C) * saturate(subsurface) * (1.0 - metallic));
}

void SampleEmissiveTri(inout uint rng, out CyclesEmissiveTri outTri)
{
    float u = Rand01(rng);
    int lo = 0;
    int hi = max(0, EmissiveTriCount - 1);
    [loop]
    for (int bs = 0; bs < 12; bs++)
    {
        if (lo >= hi) break;
        int mid = (lo + hi) >> 1;
        if (u <= gEmissiveTris[mid].Cdf) hi = mid;
        else lo = mid + 1;
    }
    outTri = gEmissiveTris[clamp(lo, 0, max(0, EmissiveTriCount - 1))];
}

int SampleLightByCdf(inout uint rng)
{
    float u = Rand01(rng);
    int lo = 0;
    int hi = max(0, LightCount - 1);
    [loop]
    for (int bs = 0; bs < 10; bs++)
    {
        if (lo >= hi) break;
        int mid = (lo + hi) >> 1;
        if (u <= gLights[mid].Extra.z) hi = mid;
        else lo = mid + 1;
    }
    return clamp(lo, 0, max(0, LightCount - 1));
}

float3 EvalDirectLights(int sampleIdx, uint qmcSeed, int bounce, float3 worldPos, float3 shadowOrigin, float rayEps, float sssBackDist, int skipInst, int skipTri, float3 Ng, float3 Ns, float3 surfT, float3 surfB, float3 V, float3 albedo, float metallic, float roughness, float anisotropic, float clearcoat, float transmission, float ior, float subsurface, float3 sssColor, float sheen, bool needUnocc, inout uint rng, out float3 outUnocc)
{
    float3 sum = float3(0.0, 0.0, 0.0);
    outUnocc = float3(0.0, 0.0, 0.0);

    bool hasExplicit = (LightCount > 0) || (UseSimpleLight > 0.5 && EnvParams0.x <= 0.5);
    bool hasEmissive = (EmissiveTriCount > 0 && TotalEmissivePower > 1e-5);
    bool hasEnvNee   = (DofParams.w > 0.5 && EnvParams0.x > 0.5 && EnvParams1.x > 0.001);

    int activeKinds = (hasExplicit ? 1 : 0) + (hasEmissive ? 1 : 0) + (hasEnvNee ? 1 : 0);
    float kindWeight = 1.0;
    bool doExplicit = hasExplicit;
    bool doEmissive = hasEmissive;
    bool doEnvNee   = hasEnvNee;
    if (bounce >= 1 && activeKinds >= 2)
    {
        kindWeight = float(activeKinds);
        int pick = min(int(Rand01(rng) * float(activeKinds)), activeKinds - 1);
        doExplicit = false;
        doEmissive = false;
        doEnvNee   = false;
        int slot = 0;
        if (hasExplicit) { if (pick == slot) doExplicit = true; slot++; }
        if (hasEmissive) { if (pick == slot) doEmissive = true; slot++; }
        if (hasEnvNee)   { if (pick == slot) doEnvNee   = true; }
    }

    if (doExplicit && LightCount <= 0)
    {
        float3 keyDir = -normalize(float3(0.3, -0.5, -1.0));
        float2 uKey = QmcRand2D(sampleIdx, bounce, 0x31415926u, qmcSeed, rng);
        float3 jitterDir = normalize(keyDir + float3(uKey.x - 0.5, uKey.y - 0.5, Rand01(rng) - 0.5) * 0.10);
        bool backSss = (subsurface > 0.001 && dot(Ns, jitterDir) < 0.0);
        if (dot(Ns, jitterDir) > 0.0 || backSss)
        {
            float thickness = (backSss && sssBackDist > 0.0) ? min(sssBackDist / max(abs(dot(Ng, jitterDir)), 0.35), 180.0) : 0.0;
            float3 noShad = backSss
                ? EvalSssBackColor(albedo, subsurface, sssColor, metallic, Ns, jitterDir, thickness) * (1.85 * kindWeight)
                : EvalBsdfPhysical(albedo, Ns, surfT, surfB, V, jitterDir, metallic, roughness, anisotropic, clearcoat, transmission, ior, subsurface, sssColor, sheen) * (1.85 * kindWeight);
            if (needUnocc) outUnocc += noShad;
            float3 sOrig = backSss ? ((thickness > 0.0) ? (worldPos + jitterDir * (thickness + rayEps * 2.0)) : (worldPos - Ng * rayEps)) : shadowOrigin;
            float3 vis = TraceShadowRay(sOrig, jitterDir, 50000.0, skipInst, skipTri, rng);
            sum += noShad * vis;
        }
    }
    else if (doExplicit)
    {
        int candCount = (LightCount == 1) ? 1 : min(LightCount, 12);
        bool useReservoir = (LightCount > 2) || (bounce >= 1 && LightCount > 1);
        float  rWSum = 0.0;
        float  rWinW = 0.0;
        float3 rWinNoShad = float3(0.0, 0.0, 0.0);
        float3 rWinSOrig = shadowOrigin;
        float3 rWinDir = float3(0.0, 1.0, 0.0);
        float  rWinSMax = 0.0;
        float  rWinShInt = 0.0;
        bool   rWinCast = false;

        [loop]
        for (int iter = 0; iter < candCount; iter++)
        {
            int i = (LightCount <= 12) ? iter : SampleLightByCdf(rng);
            float candInvPdf = (LightCount <= 12) ? 1.0 : (1.0 / max(gLights[i].Extra.w * float(candCount), 1e-5));
            CyclesLight light = gLights[i];
            float intensity = light.DirectionAndIntensity.w;
            if (intensity <= 0.0001) continue;

            float lType = light.PositionAndType.w;
            float3 lColor = light.ColorAndRange.rgb;
            float range = max(light.ColorAndRange.w, 1.0);

            float3 L;
            float maxDist = 50000.0;
            float attenuation = 1.0;

            float2 uLight = (candCount <= 2 && bounce == 0)
                ? QmcRand2D(sampleIdx, bounce, 0x456789ABu ^ (uint(iter + 1) * 0x27d4eb2du), qmcSeed, rng)
                : float2(Rand01(rng), Rand01(rng));
            if (lType < 0.5)
            {
                // Directional with subtle sun disk jitter for soft shadows
                float3 baseDir = -normalize(light.DirectionAndIntensity.xyz);
                float3 lT, lB;
                BuildOnb(baseDir, lT, lB);
                float r1 = uLight.x * TWO_PI_C;
                float r2 = sqrt(uLight.y) * light.Extra.y * max(light.AreaRightAndSoftness.w, 0.2);
                float s, c;
                sincos(r1, s, c);
                L = normalize(baseDir + (lT * c + lB * s) * r2);
                maxDist = 50000.0;
            }
            else if (lType > 2.5)
            {
                // Area light: sample random point on rectangular emitter
                float3 lPos = light.PositionAndType.xyz;
                float3 forward = normalize(light.DirectionAndIntensity.xyz);
                float3 rightB = normalize(light.AreaRightAndSoftness.xyz);
                float3 upB = normalize(light.AreaUpAndShadow.xyz);
                float rx = (uLight.x - 0.5) * light.SpotAndAreaParams.z;
                float ry = (uLight.y - 0.5) * light.SpotAndAreaParams.w;
                float3 samplePt = lPos + rightB * rx + upB * ry;

                float3 toLight = samplePt - worldPos;
                float dist = length(toLight);
                if (dist >= range) continue;
                L = toLight / max(dist, 0.001);
                maxDist = dist;

                float emitCos = dot(-L, forward);
                float cosOuter = light.SpotAndAreaParams.y;
                if (emitCos <= cosOuter) continue;
                float cosInner = light.SpotAndAreaParams.x;
                float spread = saturate((emitCos - cosOuter) / max(cosInner - cosOuter, 0.001));
                float falloff = saturate(1.0 - dist / range);
                attenuation = falloff * falloff * emitCos * spread;
            }
            else
            {
                // Point or Spot light: sample sphere of radius lightRadius for true PCSS soft shadows
                float3 lPos = light.PositionAndType.xyz;
                float r = light.Extra.y * max(light.AreaRightAndSoftness.w, 0.1);
                float z = 1.0 - 2.0 * uLight.x;
                float rr = sqrt(max(0.0, 1.0 - z * z));
                float phi = TWO_PI_C * uLight.y;
                float s, c;
                sincos(phi, s, c);
                float3 samplePt = lPos + float3(rr * c, rr * s, z) * r;

                float3 toLight = samplePt - worldPos;
                float dist = length(toLight);
                if (dist >= range) continue;
                L = toLight / max(dist, 0.001);
                maxDist = dist;

                float falloff = saturate(1.0 - dist / range);
                attenuation = falloff * falloff;

                if (lType > 1.5)
                {
                    float spotCos = dot(-L, normalize(light.DirectionAndIntensity.xyz));
                    float cosOuter = light.SpotAndAreaParams.y;
                    if (spotCos <= cosOuter) continue;
                    float cosInner = light.SpotAndAreaParams.x;
                    attenuation *= saturate((spotCos - cosOuter) / max(cosInner - cosOuter, 0.001));
                }
            }

            if (attenuation <= 0.0001) continue;
            bool backSss = (subsurface > 0.001 && dot(Ns, L) < 0.0);
            if (dot(Ns, L) <= 0.0 && !backSss) continue;

            float thickness = (backSss && sssBackDist > 0.0) ? min(sssBackDist / max(abs(dot(Ng, L)), 0.35), 180.0) : 0.0;
            float3 bsdf = backSss
                ? EvalSssBackColor(albedo, subsurface, sssColor, metallic, Ns, L, thickness) * PI_C
                : EvalBsdf(albedo, Ns, surfT, surfB, V, L, metallic, roughness, anisotropic, clearcoat, transmission, ior, subsurface, sssColor, sheen);
            float3 lightNoShad = bsdf * lColor * (intensity * attenuation * candInvPdf * kindWeight);
            if (needUnocc) outUnocc += lightNoShad;

            bool castShad = (light.Extra.x > 0.5);
            float shInt = saturate(light.AreaUpAndShadow.w);
            float3 sOrig = backSss ? ((thickness > 0.0) ? (worldPos + L * (thickness + rayEps * 2.0)) : (worldPos - Ng * rayEps)) : shadowOrigin;
            float sMaxDist = backSss ? max(maxDist - thickness - rayEps * 2.0, 0.001) : max(maxDist - 0.01, 0.001);

            if (!useReservoir)
            {
                float3 vis = float3(1.0, 1.0, 1.0);
                if (castShad && shInt > 0.0001)
                {
                    float3 rawVis = TraceShadowRay(sOrig, L, sMaxDist, skipInst, skipTri, rng);
                    vis = lerp(float3(1.0 - shInt, 1.0 - shInt, 1.0 - shInt), float3(1.0, 1.0, 1.0), rawVis);
                }
                if (max(vis.r, max(vis.g, vis.b)) > 0.0001)
                    sum += lightNoShad * vis;
            }
            else
            {
                float w = max(dot(lightNoShad, float3(0.2126, 0.7152, 0.0722)), 0.0);
                if (w > 1e-7)
                {
                    rWSum += w;
                    if (Rand01(rng) * rWSum <= w)
                    {
                        rWinW = w;
                        rWinNoShad = lightNoShad;
                        rWinSOrig = sOrig;
                        rWinDir = L;
                        rWinSMax = sMaxDist;
                        rWinShInt = shInt;
                        rWinCast = castShad;
                    }
                }
            }
        }

        if (useReservoir && rWinW > 1e-7)
        {
            float3 est = rWinNoShad * (rWSum / rWinW);
            float3 vis = float3(1.0, 1.0, 1.0);
            if (rWinCast && rWinShInt > 0.0001)
            {
                float3 rawVis = TraceShadowRay(rWinSOrig, rWinDir, rWinSMax, skipInst, skipTri, rng);
                vis = lerp(float3(1.0 - rWinShInt, 1.0 - rWinShInt, 1.0 - rWinShInt), float3(1.0, 1.0, 1.0), rawVis);
            }
            if (max(vis.r, max(vis.g, vis.b)) > 0.0001)
                sum += est * vis;
        }
    }

    // Emissive Mesh Light NEE + Power Heuristic MIS
    if (doEmissive)
    {
        CyclesEmissiveTri em;
        SampleEmissiveTri(rng, em);
        float2 uEm = QmcRand2D(sampleIdx, bounce, 0x5A5A5A5Au, qmcSeed, rng);
        float sq = sqrt(uEm.x);
        float3 samplePt = em.P0 + em.E1 * (1.0 - sq) + em.E2 * (sq * uEm.y);
        float3 toLight = samplePt - worldPos;
        float dist2 = dot(toLight, toLight);
        float dist = sqrt(max(dist2, 1e-6));
        float3 L = toLight / dist;
        float3 lightGeo = cross(em.E1, em.E2);
        float lightLenSq = dot(lightGeo, lightGeo);
        if (dist > 0.05 && lightLenSq > 1e-12)
        {
            float3 lightNorm = lightGeo * rsqrt(lightLenSq);
            float cosLight = abs(dot(lightNorm, -L));
            if (cosLight > 1e-4 && (dot(Ns, L) > 0.0 || subsurface > 0.001))
            {
                float pdfLight = em.Pdf * dist2 / cosLight;
                float f0s = clamp(((ior - 1.0) / (ior + 1.0)), 0.0, 0.99);
                float3 F0 = lerp(float3(f0s * f0s, f0s * f0s, f0s * f0s), albedo, metallic);
                float pdfBsdf = EvalBsdfPdf(Ns, surfT, surfB, V, L, F0, metallic, roughness, anisotropic, clearcoat);
                float pL2 = pdfLight * pdfLight;
                float pB2 = pdfBsdf * pdfBsdf;
                float misW = pL2 / max(pL2 + pB2, 1e-8);
                float3 bsdf = EvalBsdfPhysical(albedo, Ns, surfT, surfB, V, L, metallic, roughness, anisotropic, clearcoat, transmission, ior, subsurface, sssColor, sheen);
                float3 emNoShad = bsdf * em.Radiance * ((misW * kindWeight) / max(pdfLight, 1e-5));
                if (needUnocc) outUnocc += emNoShad;
                float3 vis = TraceShadowRay(shadowOrigin, L, max(dist * 0.998, 0.001), skipInst, skipTri, rng);
                sum += emNoShad * vis;
            }
        }
    }

    // HDRI Environment Map Importance Sampling + MIS (Power Heuristic)
    if (doEnvNee)
    {
        float3 envDir, envRad;
        float pdfEnv;
        float2 uEnv = QmcRand2D(sampleIdx, bounce, 0x77777777u, qmcSeed, rng);
        SampleEnvImportance(uEnv, envDir, envRad, pdfEnv);
        if (dot(Ns, envDir) > 0.0)
        {
            float f0s = clamp(((ior - 1.0) / (ior + 1.0)), 0.0, 0.99);
            float3 F0 = lerp(float3(f0s * f0s, f0s * f0s, f0s * f0s), albedo, metallic);
            float pdfBsdf = EvalBsdfPdf(Ns, surfT, surfB, V, envDir, F0, metallic, roughness, anisotropic, clearcoat);
            float pE2 = pdfEnv * pdfEnv;
            float pB2 = pdfBsdf * pdfBsdf;
            float misW = pE2 / max(pE2 + pB2, 1e-8);
            float3 bsdf = EvalBsdfPhysical(albedo, Ns, surfT, surfB, V, envDir, metallic, roughness, anisotropic, clearcoat, transmission, ior, subsurface, sssColor, sheen);
            float3 envNoShad = bsdf * envRad * ((EnvParams1.x * misW * kindWeight) / max(pdfEnv, 1e-5));
            if (needUnocc) outUnocc += envNoShad;
            float3 vis = TraceShadowRay(shadowOrigin, envDir, 50000.0, skipInst, skipTri, rng);
            sum += envNoShad * vis;
        }
    }

    return sum;
}

float Hash31(float3 p)
{
    p = frac(p * float3(0.1031, 0.1030, 0.0973));
    p += dot(p, p.yxz + 33.33);
    return frac((p.x + p.y) * p.z);
}

float VolNoise3D(float3 p)
{
    float3 i = floor(p);
    float3 f = frac(p);
    f = f * f * (3.0 - 2.0 * f);
    float n000 = Hash31(i + float3(0.0, 0.0, 0.0));
    float n100 = Hash31(i + float3(1.0, 0.0, 0.0));
    float n010 = Hash31(i + float3(0.0, 1.0, 0.0));
    float n110 = Hash31(i + float3(1.0, 1.0, 0.0));
    float n001 = Hash31(i + float3(0.0, 0.0, 1.0));
    float n101 = Hash31(i + float3(1.0, 0.0, 1.0));
    float n011 = Hash31(i + float3(0.0, 1.0, 1.0));
    float n111 = Hash31(i + float3(1.0, 1.0, 1.0));
    float nx00 = lerp(n000, n100, f.x);
    float nx10 = lerp(n010, n110, f.x);
    float nx01 = lerp(n001, n101, f.x);
    float nx11 = lerp(n011, n111, f.x);
    return lerp(lerp(nx00, nx10, f.y), lerp(nx01, nx11, f.y), f.z);
}

float HenyeyGreenstein(float cosTheta, float g)
{
    float gc = clamp(g, -0.9, 0.9);
    float g2 = gc * gc;
    float denom = max(1.0 + g2 - 2.0 * gc * cosTheta, 1e-4);
    return (1.0 - g2) / (4.0 * PI_C * denom * sqrt(denom));
}

void ApplyVolumetricScattering(float3 camPos, float3 rayDir, float maxDist, bool isBg, inout uint rng, inout float3 radiance, inout float sampleAlpha)
{
    float fogDensity = FogParams0.w;
    if (fogDensity <= 0.0001) return;

    float tStart = max(FogParams1.x, 5.0);
    float maxRange = max(VolParams0.y, 100.0);
    float tEnd = isBg ? maxRange : min(maxDist, maxRange);
    if (tEnd <= tStart + 0.5) return;

    int steps = clamp(VolStepCount / 2, 8, 20);
    float dt = (tEnd - tStart) / float(steps);
    float baseSigma = (fogDensity * 3.2) / max(max(FogParams1.y, tStart + 100.0) - tStart, 100.0);
    float g = VolParams0.z;
    float volInt = max(VolParams0.x, 0.0);
    float scatterMul = saturate(FogParams2.z);
    float noiseStr = saturate(VolParams0.w);
    float noiseScale = 1.0 / max(VolParams1.x, 10.0);

    float trans = 1.0;
    float3 inScatter = float3(0.0, 0.0, 0.0);
    float3 fogCol = FogParams0.rgb;
    float3 ambientScatter = fogCol * (0.28 + 0.55 * max(EnvParams1.y, 0.15));

    [loop]
    for (int s = 0; s < steps; s++)
    {
        float t = tStart + (float(s) + Rand01(rng)) * dt;
        float3 P = camPos + rayDir * t;

        float hFactor = 1.0;
        if (FogParams1.z > 0.001)
        {
            float a = max(0.0, FogParams1.w - P.y) / max(FogParams2.y, 1.0);
            hFactor = lerp(1.0, clamp(exp(-a) * 1.6, 0.05, 2.0), FogParams1.z);
        }

        float nFactor = 1.0;
        if (noiseStr > 0.001)
        {
            float3 np = P * noiseScale + float3(VolParams1.y * 0.01, 0.0, VolParams1.y * 0.006);
            float n3 = VolNoise3D(np) * 0.667 + VolNoise3D(np * 2.07 + float3(13.1, 7.7, 5.3)) * 0.333;
            nFactor = lerp(1.0, clamp(0.2 + 1.6 * n3, 0.1, 2.0), noiseStr);
        }

        float sigma = baseSigma * hFactor * nFactor;
        float stepTrans = exp(-sigma * dt);

        float3 volL = float3(0.0, 1.0, 0.0);
        float3 volColor = float3(0.0, 0.0, 0.0);
        float  volMaxDist = 50000.0;
        bool   volTraceShadow = false;
        bool   volSampleValid = false;

        if (LightCount > 0)
        {
            int lIdx = (LightCount == 1) ? 0 : SampleLightByCdf(rng);
            float lInvPdf = (LightCount == 1) ? 1.0 : (1.0 / max(gLights[lIdx].Extra.w, 1e-5));
            CyclesLight light = gLights[lIdx];
            float intensity = light.DirectionAndIntensity.w;
            if (intensity > 0.0001)
            {
                float lType = light.PositionAndType.w;
                float range = max(light.ColorAndRange.w, 1.0);
                float att = 1.0;
                if (lType < 0.5)
                {
                    volL = -normalize(light.DirectionAndIntensity.xyz);
                }
                else if (lType > 2.5)
                {
                    float3 forward = normalize(light.DirectionAndIntensity.xyz);
                    float3 toP = P - light.PositionAndType.xyz;
                    if (dot(toP, forward) > 0.0)
                    {
                        float dist = length(toP);
                        if (dist < range)
                        {
                            volL = -toP / max(dist, 0.001);
                            volMaxDist = dist;
                            float fl = saturate(1.0 - dist / range);
                            float cosInner = light.SpotAndAreaParams.x;
                            float cosOuter = light.SpotAndAreaParams.y;
                            float emitCos = saturate(dot(-volL, forward));
                            if (emitCos > cosOuter)
                                att = fl * fl * emitCos * saturate((emitCos - cosOuter) / max(cosInner - cosOuter, 0.001));
                            else
                                att = 0.0;
                        }
                        else att = 0.0;
                    }
                    else att = 0.0;
                }
                else
                {
                    float3 toL = light.PositionAndType.xyz - P;
                    float dist = length(toL);
                    if (dist < range)
                    {
                        volL = toL / max(dist, 0.001);
                        volMaxDist = dist;
                        float fl = saturate(1.0 - dist / range);
                        att = fl * fl;
                        if (lType > 1.5)
                        {
                            float cAng = dot(-volL, normalize(light.DirectionAndIntensity.xyz));
                            att *= saturate((cAng - light.SpotAndAreaParams.y) / max(light.SpotAndAreaParams.x - light.SpotAndAreaParams.y, 0.001));
                        }
                    }
                    else att = 0.0;
                }
                if (att > 0.0001)
                {
                    float hg = min(HenyeyGreenstein(dot(rayDir, volL), g) * 4.0, 8.0);
                    float phase = lerp(1.0, hg, scatterMul);
                    volColor = light.ColorAndRange.rgb * (intensity * att * phase * lInvPdf * volInt * 1.4);
                    volTraceShadow = (light.Extra.x > 0.5);
                    volSampleValid = true;
                }
            }
        }
        else if (DofParams.w > 0.5 && EnvParams0.x > 0.5 && EnvParams1.x > 0.001)
        {
            float3 envRad;
            float pdfEnv;
            SampleEnvImportance(float2(Rand01(rng), Rand01(rng)), volL, envRad, pdfEnv);
            float hg = min(HenyeyGreenstein(dot(rayDir, volL), g) * 4.0, 8.0);
            float phase = lerp(1.0, hg, scatterMul);
            volColor = envRad * (EnvParams1.x * phase * volInt * 1.4 / max(pdfEnv, 1e-4));
            volTraceShadow = true;
            volSampleValid = true;
        }
        else if (UseSimpleLight > 0.5)
        {
            volL = -normalize(float3(0.3, -0.5, -1.0));
            float hg = min(HenyeyGreenstein(dot(rayDir, volL), g) * 4.0, 8.0);
            float phase = lerp(1.0, hg, scatterMul);
            volColor = float3(1.0, 0.98, 0.95) * (0.45 * phase * volInt);
            volTraceShadow = true;
            volSampleValid = true;
        }

        float3 directScatter = float3(0.0, 0.0, 0.0);
        if (volSampleValid)
        {
            float3 vis = volTraceShadow ? TraceShadowRay(P, volL, volMaxDist, -1, -1, rng) : float3(1.0, 1.0, 1.0);
            directScatter = volColor * vis * fogCol;
        }

        inScatter += trans * (ambientScatter + directScatter) * (1.0 - stepTrans);
        trans *= stepTrans;
        if (trans < 0.01)
        {
            trans = 0.0;
            break;
        }
    }

    if (isBg)
    {
        float bgBlend = saturate(FogParams2.w);
        trans = lerp(1.0, trans, bgBlend);
        inScatter *= bgBlend;
    }

    if (isBg && EnvParams1.z < 0.5)
    {
        float volAlpha = saturate((1.0 - trans) + max(inScatter.r, max(inScatter.g, inScatter.b)) * 0.35);
        if (volAlpha > 1e-4)
        {
            float3 premul = radiance * sampleAlpha * trans + inScatter;
            sampleAlpha = saturate(sampleAlpha + volAlpha);
            radiance = premul / max(sampleAlpha, 1e-4);
        }
    }
    else
    {
        radiance = radiance * trans + inScatter;
    }
}

float3 ComputeFogOnSegment(float3 color, float3 camPos, float3 hitPos, float dist, bool isBg)
{
    float fogDensity = FogParams0.w;
    if (fogDensity <= 0.0001) return color;

    float fogStart = FogParams1.x;
    float fogEnd   = max(FogParams1.y, fogStart + 50.0);
    float effDist  = isBg ? fogEnd : dist;
    float pathLen  = max(effDist - fogStart, 0.0);
    if (pathLen <= 0.01) return color;

    float trans = 1.0;
    if (FogParams2.x > 1.5)
    {
        float distF = saturate((effDist - fogStart) / (fogEnd - fogStart));
        float h = exp(-max(0.0, FogParams1.w - hitPos.y) / max(FogParams2.y, 1.0));
        trans = 1.0 - saturate(distF * fogDensity * lerp(1.0, h * 1.4, FogParams1.z));
    }
    else
    {
        float sigma = (fogDensity * 3.2) / max(fogEnd - fogStart, 100.0);
        float a0 = max(0.0, FogParams1.w - camPos.y) / max(FogParams2.y, 1.0);
        float a1 = max(0.0, FogParams1.w - hitPos.y) / max(FogParams2.y, 1.0);
        float hAvg = (abs(a1 - a0) < 1e-4) ? exp(-0.5 * (a0 + a1)) : saturate((exp(-a0) - exp(-a1)) / (a1 - a0));
        trans = exp(-sigma * pathLen * lerp(1.0, clamp(hAvg * 1.6, 0.05, 2.0), FogParams1.z));
    }

    float3 scatter = FogParams0.rgb;
    if (isBg)
    {
        trans = lerp(1.0, trans, saturate(FogParams2.w));
    }
    return color * trans + scatter * (1.0 - trans);
}

float2 SampleApertureLens(float2 uLens)
{
    float u1 = uLens.x;
    float u2 = uLens.y;
    float blades = DofBokehParams.x;
    float2 lens;
    if (blades >= 2.5)
    {
        float n = floor(blades + 0.5);
        float sector = floor(u1 * n);
        float f = frac(u1 * n);
        float a0 = sector * (TWO_PI_C / n);
        float a1 = (sector + 1.0) * (TWO_PI_C / n);
        float s0, c0, s1, c1;
        sincos(a0, s0, c0);
        sincos(a1, s1, c1);
        float sr = sqrt(f);
        lens = float2(c0, s0) * (sr * (1.0 - u2)) + float2(c1, s1) * (sr * u2);
    }
    else
    {
        float r = sqrt(u1);
        float phi = TWO_PI_C * u2;
        float s, c;
        sincos(phi, s, c);
        lens = float2(c, s) * r;
    }

    float aniso = clamp(DofBokehParams.z, 0.25, 4.0);
    float invSq = rsqrt(aniso);
    lens.x *= invSq;
    lens.y /= invSq;

    float rot = DofBokehParams.y;
    if (abs(rot) > 1e-4)
    {
        float rs, rc;
        sincos(rot, rs, rc);
        lens = float2(lens.x * rc - lens.y * rs, lens.x * rs + lens.y * rc);
    }
    return lens;
}

[numthreads(8, 8, 1)]
void CS_CyclesPathTrace(uint3 dtid : SV_DispatchThreadID)
{
    int width  = int(ScreenAndHalfH.x);
    int height = int(ScreenAndHalfH.y);
    if (int(dtid.x) >= width || int(dtid.y) >= height)
        return;

    int2 px = int2(dtid.xy);
    float4 prevStats = (SampleOffset > 0) ? gStats[px] : float4(0.0, 0.0, 0.0, 0.0);
    if (SampleOffset > 0 && NoiseThreshold > 0.0001 && prevStats.w > 0.5)
        return;

    uint rng = (uint(px.x) * 1973u) ^ (uint(px.y) * 9277u) ^ (uint(FrameSeed) * 26699u) ^ (uint(SampleOffset) * 19349663u) ^ 0x9E3779B9u;
    PcgHash(rng);
    uint qmcSeed = (uint(px.x) * 374761393u) ^ (uint(px.y) * 668265263u) ^ (uint(FrameSeed) * 2246822519u) ^ 0x9E3779B9u;

    float3 accumCol = float3(0.0, 0.0, 0.0);
    float  accumAlpha = 0.0;
    float  batchLum = 0.0;
    float  batchLum2 = 0.0;
    float  batchSamples = 0.0;
    float3 aovAlbedo = float3(0.0, 0.0, 0.0);
    float3 aovSky    = float3(0.0, 0.0, 0.0);
    float3 aovNormal = float3(0.0, 0.0, 0.0);
    float  aovDepth  = 1e6;
    float  aovRough  = 0.0;
    float  aovHitWeight = 0.0;
    float  aovSkyWeight = 0.0;

    float3 camOrigin = mul(float4(0.0, 0.0, 1000.0, 1.0), InvCameraMatrix).xyz;
    float3 camRight  = normalize(mul(float4(1.0, 0.0, 0.0, 0.0), InvCameraMatrix).xyz);
    float3 camUp     = normalize(mul(float4(0.0, 1.0, 0.0, 0.0), InvCameraMatrix).xyz);

    int totalBounceCap = max(MaxBounces, max(MaxDiffuseBounces, max(MaxGlossyBounces, MaxTransmissionBounces)));

    for (int sIdx = 0; sIdx < SamplesThisPass; sIdx++)
    {
        int globalS = SampleOffset + sIdx;
        float2 jit = R2Sequence(uint(globalS), qmcSeed ^ 0x11111111u);
        float2 uv = (float2(px) + jit) / float2(float(width), float(height));

        float3 rayCam = normalize(float3(
            (uv.x * 2.0 - 1.0) * CameraPosAndHalfW.w,
            (uv.y * 2.0 - 1.0) * ScreenAndHalfH.z,
            -1000.0));
        float3 rayOrigin = camOrigin;
        float3 rayRight  = camRight;
        float3 rayUp     = camUp;
        float3 rayDir    = normalize(mul(float4(rayCam, 0.0), InvCameraMatrix).xyz);

        if (DofBokehParams.w > 0.001)
        {
            float mbW = 1.0 - Rand01(rng) * saturate(DofBokehParams.w);
            float3 prevOrigin = mul(float4(0.0, 0.0, 1000.0, 1.0), PrevInvCameraMatrix).xyz;
            float3 prevRight  = normalize(mul(float4(1.0, 0.0, 0.0, 0.0), PrevInvCameraMatrix).xyz);
            float3 prevUp     = normalize(mul(float4(0.0, 1.0, 0.0, 0.0), PrevInvCameraMatrix).xyz);
            float3 prevDir    = normalize(mul(float4(rayCam, 0.0), PrevInvCameraMatrix).xyz);
            rayOrigin = lerp(prevOrigin, rayOrigin, mbW);
            rayRight  = normalize(lerp(prevRight, rayRight, mbW));
            rayUp     = normalize(lerp(prevUp, rayUp, mbW));
            rayDir    = normalize(lerp(prevDir, rayDir, mbW));
        }

        if (DofParams.x > 0.5 && DofParams.z > 0.001)
        {
            float3 focusPt = rayOrigin + rayDir * max(DofParams.y, 1.0);
            float2 uLens = R2Sequence(uint(globalS), qmcSeed ^ 0x22222222u);
            float2 lensOff = SampleApertureLens(uLens) * DofParams.z;
            rayOrigin += rayRight * lensOff.x + rayUp * lensOff.y;
            rayDir = normalize(focusPt - rayOrigin);
        }

        float3 primaryOrigin = rayOrigin;
        float3 primaryDir    = rayDir;

        float3 radiance = float3(0.0, 0.0, 0.0);
        float3 throughput = float3(1.0, 1.0, 1.0);
        float  sampleAlpha = 0.0;
        bool   primaryDone = false;
        bool   primaryHit = false;
        bool   prevWasDelta = true;
        float  prevBsdfPdf = 1.0;
        float3 primaryPos = primaryOrigin + primaryDir * FogParams1.y;
        float  primaryDist = FogParams1.y;
        int    alphaSkipCount = 0;
        int    emptySkipCount = 0;
        int    diffBounces = 0;
        int    glossyBounces = 0;
        int    transBounces = 0;
        float  pathRoughness = 0.0;
        bool   glassTransparentPath = false;
        int    skipInst = -1;
        int    skipTri  = -1;

        [loop]
        for (int bounce = 0; bounce <= totalBounceCap; bounce++)
        {
            HitInfo hit = TraceClosestHit(rayOrigin, rayDir, 100000.0, skipInst, skipTri);
            if (!hit.hit)
            {
                if (!primaryDone)
                {
                    if (EnvParams1.z > 0.5)
                    {
                        float3 sky = SampleEnvironment(rayDir, EnvParams1.w);
                        radiance += throughput * sky;
                        sampleAlpha = 1.0;
                        float3 safeSky = max(sky, float3(0.0, 0.0, 0.0));
                        aovSky += saturate(safeSky / (1.0 + safeSky));
                        aovSkyWeight += 1.0;
                    }
                    else
                    {
                        sampleAlpha = 0.0;
                    }
                    primaryDone = true;
                }
                else if (glassTransparentPath && EnvParams1.z < 0.5)
                {
                    sampleAlpha = saturate(1.0 - max(throughput.r, max(throughput.g, throughput.b)) * 0.65);
                }
                else
                {
                    float envScale = (LightCount > 0 && EnvParams0.x < 0.5) ? EnvParams1.y : EnvParams1.x;
                    float3 sky = SampleEnvironment(rayDir, 0.05) * max(envScale, 0.0);
                    if (!prevWasDelta && DofParams.w > 0.5 && EnvParams0.x > 0.5)
                    {
                        float pdfEnv = EvalEnvPdf(rayDir);
                        float pB2 = prevBsdfPdf * prevBsdfPdf;
                        float pE2 = pdfEnv * pdfEnv;
                        sky *= (pB2 / max(pB2 + pE2, 1e-8));
                    }
                    if (bounce > 0 && ScreenAndHalfH.w > 0.001)
                        sky = min(sky, ScreenAndHalfH.w);
                    radiance += throughput * sky;
                }
                break;
            }

            CyclesInstance inst = gInstances[hit.instIdx];
            CyclesTriPos triPos = gTriPos[hit.triIdx];
            CyclesTriAttr attr  = gTriAttr[hit.triIdx];
            CyclesMaterial mat  = gMaterials[inst.MaterialBaseOffset + triPos.LocalPartIdx];

            float3 hitPos = rayOrigin + rayDir * hit.t;
            float wBary = 1.0 - hit.u - hit.v;
            float2 hitUv = float2(attr.U0, attr.V0) * wBary + float2(attr.U1, attr.V1) * hit.u + float2(attr.U2, attr.V2) * hit.v;

            // Sample Albedo & Alpha
            float4 texCol = float4(1.0, 1.0, 1.0, 1.0);
            if (mat.AlbedoSlice >= 0)
            {
                float2 albedoUv = ((mat.Flags & MAT_LAYER_ALBEDO) != 0)
                    ? TransformLayerUv(hitUv, mat)
                    : (abs(mat.LayerUvTransform.x - 1.0) > 1e-4 ? hitUv * mat.LayerUvTransform.xy : hitUv);
                float4 s = SampleAtlas(mat.AlbedoSlice, albedoUv, (mat.Flags & MAT_CLAMP_UV) != 0);
                if ((mat.Flags & MAT_PREMULTIPLIED) != 0)
                {
                    float sa = s.a;
                    texCol = (sa > 1e-4) ? float4(SrgbToLin(s.rgb / sa), sa) : float4(0.0, 0.0, 0.0, 0.0);
                }
                else
                {
                    texCol = float4(SrgbToLin(s.rgb), s.a);
                }
            }

            float4 vc = float4(1.0, 1.0, 1.0, 1.0);
            if ((mat.Flags & MAT_HAS_VCOLOR) != 0)
                vc = UnpackRGBA8(attr.PackedColor);

            float alpha = saturate(texCol.a * mat.BaseColor.a * vc.a * inst.Opacity);
            if ((mat.Flags & MAT_FORCE_OPAQUE) != 0) alpha = 1.0;

            // Alpha cutout / pass-through without consuming a bounce
            bool isAlphaMaskMat = (mat.Flags & MAT_ALPHA_MASK) != 0;
            if (isAlphaMaskMat ? (alpha < max(mat.SheenAndExtra.w, 0.05)) : (alpha < 0.05))
            {
                if (emptySkipCount < max(MaxTransparentBounces * 2, 64))
                {
                    emptySkipCount++;
                    skipInst = hit.instIdx;
                    skipTri = hit.triIdx;
                    rayOrigin = hitPos + rayDir * 1e-4;
                    bounce--;
                    continue;
                }
                if (!primaryDone)
                {
                    if (EnvParams1.z > 0.5)
                    {
                        float3 sky = SampleEnvironment(rayDir, EnvParams1.w);
                        radiance += throughput * sky;
                        sampleAlpha = 1.0;
                        float3 safeSky = max(sky, float3(0.0, 0.0, 0.0));
                        aovSky += saturate(safeSky / (1.0 + safeSky));
                        aovSkyWeight += 1.0;
                    }
                    else
                    {
                        sampleAlpha = 0.0;
                    }
                    primaryDone = true;
                }
                else
                {
                    float envScale = (LightCount > 0 && EnvParams0.x < 0.5) ? EnvParams1.y : EnvParams1.x;
                    float3 sky = SampleEnvironment(rayDir, 0.05) * max(envScale, 0.0);
                    if (bounce > 0 && ScreenAndHalfH.w > 0.001)
                        sky = min(sky, ScreenAndHalfH.w);
                    radiance += throughput * sky;
                }
                break;
            }
            if (!isAlphaMaskMat && alpha < 0.999 && Rand01(rng) > alpha)
            {
                if (alphaSkipCount < max(MaxTransparentBounces, 1))
                {
                    alphaSkipCount++;
                    skipInst = hit.instIdx;
                    skipTri = hit.triIdx;
                    rayOrigin = hitPos + rayDir * 0.005;
                    bounce--;
                    continue;
                }
                if (!primaryDone)
                {
                    if (EnvParams1.z > 0.5)
                    {
                        radiance += throughput * SampleEnvironment(rayDir, EnvParams1.w);
                        sampleAlpha = 1.0;
                    }
                    else
                    {
                        sampleAlpha = 0.0;
                    }
                    primaryDone = true;
                    break;
                }
                // Secondary skip cap reached on partially opaque surface: fall through and shade instead of going black
            }

            float3 baseColor = texCol.rgb * mat.BaseColor.rgb * vc.rgb;

            // Geometric and two-sided Shading normals
            float3 V = -rayDir;
            float3 wE1 = mul(triPos.E1, (float3x3)inst.World);
            float3 wE2 = mul(triPos.E2, (float3x3)inst.World);
            float3 rawNg = cross(wE1, wE2);
            if ((inst.Flags & INST_NEGATIVE_DET) != 0) rawNg = -rawNg;
            float3 Ng = normalize(dot(rawNg, rawNg) > 1e-12 ? rawNg : V);
            bool frontFace = dot(Ng, V) >= 0.0;
            if (!frontFace) Ng = -Ng;

            // Transform each vertex normal to unit world space BEFORE barycentric interpolation
            // (avoids severe weight skew under non-uniform WorldMatrix scale such as 2D effects)
            float3 wN0r = mul((float3x3)inst.InvWorld, attr.N0);
            float3 wN1r = mul((float3x3)inst.InvWorld, attr.N1);
            float3 wN2r = mul((float3x3)inst.InvWorld, attr.N2);
            float3 wN0 = (dot(wN0r, wN0r) > 1e-18) ? normalize(wN0r) : Ng;
            float3 wN1 = (dot(wN1r, wN1r) > 1e-18) ? normalize(wN1r) : Ng;
            float3 wN2 = (dot(wN2r, wN2r) > 1e-18) ? normalize(wN2r) : Ng;
            if (dot(wN0 + wN1 + wN2, Ng) < 0.0)
            {
                wN0 = -wN0;
                wN1 = -wN1;
                wN2 = -wN2;
            }

            float3 NsRaw = wN0 * wBary + wN1 * hit.u + wN2 * hit.v;
            float3 Ns = (dot(NsRaw, NsRaw) > 1e-12) ? normalize(NsRaw) : Ng;
            float ngDot = dot(Ns, Ng);
            if (ngDot < 0.02) Ns = normalize(Ns + Ng * (0.02 - ngDot));
            float nvDot = dot(Ns, V);
            if (nvDot < 0.01) Ns = normalize(Ns + V * (0.01 - nvDot));

            // Shadow Terminator Geometry Offset (Chiang et al. 2019) - opaque solids only
            float3 termOffset = float3(0.0, 0.0, 0.0);
            if ((mat.Flags & MAT_OPAQUE_SHADOW) != 0)
            {
                float3 wP0 = mul(float4(triPos.P0, 1.0), inst.World).xyz;
                float3 wP1 = wP0 + wE1;
                float3 wP2 = wP0 + wE2;
                float d0 = min(0.0, dot(hitPos - wP0, wN0));
                float d1 = min(0.0, dot(hitPos - wP1, wN1));
                float d2 = min(0.0, dot(hitPos - wP2, wN2));
                termOffset = -(wBary * d0 * wN0 + hit.u * d1 * wN1 + hit.v * d2 * wN2);
                if (dot(termOffset, Ng) <= 0.0 || dot(termOffset, termOffset) <= 1e-12)
                {
                    termOffset = float3(0.0, 0.0, 0.0);
                }
                else
                {
                    float maxTerm = 0.5 * sqrt(max(dot(wE1, wE1), dot(wE2, wE2)));
                    float tLen = length(termOffset);
                    if (tLen > maxTerm && maxTerm > 1e-5)
                        termOffset *= (maxTerm / tLen);
                }
            }
            float rayEps = max(0.01, hit.t * 1e-4);
            float3 shadowPos = hitPos + termOffset + Ng * rayEps;

            // Analytical Normal Map from triangle edges
            if (mat.NormalSlice >= 0 && mat.NormalScale > 0.001)
            {
                float2 dUv1 = float2(attr.U1 - attr.U0, attr.V1 - attr.V0);
                float2 dUv2 = float2(attr.U2 - attr.U0, attr.V2 - attr.V0);
                float uvDet = dUv1.x * dUv2.y - dUv1.y * dUv2.x;
                if (abs(uvDet) > 1e-7)
                {
                    float rDet = 1.0 / uvDet;
                    float3 rawT = (wE1 * dUv2.y - wE2 * dUv1.y) * rDet;
                    float3 rawB = (wE2 * dUv1.x - wE1 * dUv2.x) * rDet;
                    float3 orthoT = rawT - Ns * dot(rawT, Ns);
                    float tLenSq = dot(orthoT, orthoT);
                    if (tLenSq > 1e-12)
                    {
                        float3 T = orthoT * rsqrt(tLenSq);
                        float3 B = cross(Ns, T);
                        if (dot(B, rawB) < 0.0) B = -B;
                        float2 detailUv = hitUv * max(mat.LayerUvTransform.x, 0.001);
                        float4 m = SampleAtlas(mat.NormalSlice, detailUv, false);
                        float2 nxy = m.xy * 2.0 - 1.0;
                        float nz = (m.z > 0.05) ? (m.z * 2.0 - 1.0) : sqrt(saturate(1.0 - dot(nxy, nxy)));
                        float3 mapN = normalize(float3(nxy * mat.NormalScale, max(nz, 0.001)));
                        Ns = normalize(T * mapN.x + B * mapN.y + Ns * mapN.z);
                        float ngDotM = dot(Ns, Ng);
                        if (ngDotM < 0.02) Ns = normalize(Ns + Ng * (0.02 - ngDotM));
                        float nvDotM = dot(Ns, V);
                        if (nvDotM < 0.01) Ns = normalize(Ns + V * (0.01 - nvDotM));
                    }
                }
            }

            float3 surfT, surfB;
            BuildOnb(Ns, surfT, surfB);
            {
                float2 dUv1A = float2(attr.U1 - attr.U0, attr.V1 - attr.V0);
                float2 dUv2A = float2(attr.U2 - attr.U0, attr.V2 - attr.V0);
                float uvDetA = dUv1A.x * dUv2A.y - dUv1A.y * dUv2A.x;
                if (abs(uvDetA) > 1e-7)
                {
                    float3 rawTa = (wE1 * dUv2A.y - wE2 * dUv1A.y) / uvDetA;
                    float3 orthoTa = rawTa - Ns * dot(rawTa, Ns);
                    float lenSqA = dot(orthoTa, orthoTa);
                    if (lenSqA > 1e-12)
                    {
                        surfT = orthoTa * rsqrt(lenSqA);
                        surfB = normalize(cross(Ns, surfT));
                    }
                }
            }
            float anisotropic = saturate(mat.LayerUvExtra.z);
            float anisoRotRad = mat.LayerUvExtra.w;
            if (abs(anisoRotRad) > 1e-4)
            {
                float rsA, rcA;
                sincos(anisoRotRad, rsA, rcA);
                float3 rotT = normalize(surfT * rcA + surfB * rsA);
                float3 rotB = normalize(cross(Ns, rotT));
                surfT = rotT;
                surfB = rotB;
            }

            float metallic = mat.PbrParams.x;
            float roughness = mat.PbrParams.y;
            if (mat.RoughMetalSlice >= 0)
            {
                float2 rmUv = hitUv * max(mat.LayerUvTransform.x, 0.001);
                float4 rm = SampleAtlas(mat.RoughMetalSlice, rmUv, false);
                if (mat.RoughMetalPacking == 1) { roughness = clamp(roughness * rm.g, 0.02, 1.0); metallic = saturate(metallic * rm.b); }
                else if (mat.RoughMetalPacking == 2) { roughness = clamp(rm.r, 0.02, 1.0); }
                else if (mat.RoughMetalPacking == 3) { metallic = saturate(rm.r); }
                else if (mat.RoughMetalPacking == 4) { roughness = clamp(1.0 - rm.r, 0.02, 1.0); }
            }

            float transmission = mat.PbrParams.z;
            if (mat.TransmissionSlice >= 0)
                transmission *= SampleAtlas(mat.TransmissionSlice, hitUv, false).r;
            float ior = max(mat.PbrParams.w, 1.01);
            float clearcoat = mat.CoatAndSubsurface.x;
            float subsurface = mat.CoatAndSubsurface.z;
            float sheen = mat.CoatAndSubsurface.w;
            float3 sssColor = mat.SheenAndExtra.rgb;

            if (bounce > 0 && FilterGlossy > 0.001)
            {
                float regRough = min(pathRoughness * FilterGlossy * 0.45, 0.65);
                roughness = max(roughness, regRough);
            }

            float3 emissive = mat.EmissiveColor.rgb;
            if (mat.EmissiveSlice >= 0)
            {
                float4 emTex = SampleAtlas(mat.EmissiveSlice, hitUv, false);
                float3 emMul = ((mat.Flags & MAT_LAYER_EMISSIVE) != 0)
                    ? max(mat.EmissiveColor.rgb, float3(1.0, 1.0, 1.0))
                    : mat.EmissiveColor.rgb;
                emissive = SrgbToLin(emTex.rgb) * emMul;
            }

            bool isShadowCatcher = (!primaryDone && (mat.Flags & MAT_SHADOW_CATCHER) != 0);
            if (!primaryDone)
            {
                primaryDone = true;
                primaryHit = true;
                primaryPos = hitPos;
                primaryDist = length(hitPos - primaryOrigin);
                sampleAlpha = 1.0;
                aovAlbedo += isShadowCatcher ? float3(1.0, 1.0, 1.0) : baseColor;
                aovNormal += Ns;
                aovDepth = min(aovDepth, length(hitPos - camOrigin));
                aovRough += clamp(roughness, 0.0, 1.0);
                aovHitWeight += 1.0;
            }

            if ((mat.Flags & MAT_UNLIT) != 0)
            {
                float3 unlitRad = throughput * (baseColor + emissive);
                if (bounce > 0 && ScreenAndHalfH.w > 0.001)
                    unlitRad = min(unlitRad, ScreenAndHalfH.w);
                radiance += unlitRad;
                break;
            }

            // Emissive contribution (with MIS weight when NEE also samples this triangle)
            if (!isShadowCatcher)
            {
                float3 emContrib = throughput * emissive;
                if (bounce > 0 && !prevWasDelta && (mat.Flags & MAT_EMISSIVE_NEE) != 0 && TotalEmissivePower > 1e-5)
                {
                    float emLum = max(dot(emissive, float3(0.2126, 0.7152, 0.0722)), 1e-5);
                    float cosLight = max(abs(dot(Ng, -rayDir)), 1e-4);
                    float pdfLight = (emLum / TotalEmissivePower) * (hit.t * hit.t) / cosLight;
                    float pB2 = prevBsdfPdf * prevBsdfPdf;
                    float pL2 = pdfLight * pdfLight;
                    emContrib *= (pB2 / max(pB2 + pL2, 1e-8));
                }
                if (bounce > 0 && ScreenAndHalfH.w > 0.001)
                    emContrib = min(emContrib, ScreenAndHalfH.w);
                radiance += emContrib;
            }

            float sssBackDist = 0.0;
            if (!isShadowCatcher && subsurface > 0.001)
            {
                HitInfo backHit = TraceClosestHit(hitPos - Ng * rayEps, -Ng, 120.0, hit.instIdx, hit.triIdx);
                sssBackDist = backHit.hit ? backHit.t : 0.0;
            }

            // Direct lighting (Next-Event Estimation & Shadow Catcher)
            if (isShadowCatcher || transmission < 0.99)
            {
                float3 unocc = float3(0.0, 0.0, 0.0);
                float3 direct = EvalDirectLights(globalS, qmcSeed, bounce, hitPos, shadowPos, rayEps, sssBackDist, hit.instIdx, hit.triIdx, Ng, Ns, surfT, surfB, V, baseColor, metallic, roughness, anisotropic, clearcoat, transmission, ior, isShadowCatcher ? 0.0 : subsurface, sssColor, sheen, isShadowCatcher, rng, unocc);
                if (isShadowCatcher)
                {
                    float lumUnocc = dot(unocc, float3(0.2126, 0.7152, 0.0722));
                    float lumOcc   = dot(direct, float3(0.2126, 0.7152, 0.0722));
                    float shadowRatio = 1.0;
                    if (lumUnocc > 1e-4)
                    {
                        shadowRatio = saturate(lumOcc / lumUnocc);
                    }
                    else
                    {
                        float3 aoDir = SampleCosineHemisphere(Ns, rng);
                        float3 aoVis = TraceShadowRay(shadowPos, aoDir, 5000.0, hit.instIdx, hit.triIdx, rng);
                        shadowRatio = lerp(0.15, 1.0, saturate(dot(aoVis, float3(0.2126, 0.7152, 0.0722))));
                    }

                    if (EnvParams1.z > 0.5)
                    {
                        radiance = SampleEnvironment(rayDir, EnvParams1.w) * shadowRatio;
                        sampleAlpha = 1.0;
                    }
                    else
                    {
                        sampleAlpha = saturate((1.0 - shadowRatio) * inst.Opacity);
                        float3 tintExcess = max(direct - lumOcc, 0.0);
                        radiance = (lumUnocc > 1e-4) ? (tintExcess / lumUnocc) : float3(0.0, 0.0, 0.0);
                    }
                    break;
                }

                float3 directContrib = throughput * direct;
                if (bounce > 0 && ScreenAndHalfH.w > 0.001)
                    directContrib = min(directContrib, ScreenAndHalfH.w);
                radiance += directContrib;
            }

            if (bounce >= totalBounceCap)
                break;

            // Next Bounce BSDF Importance Sampling
            float ndv = max(dot(Ns, V), 0.001);
            float3 nextDir;
            float3 bsdfWeight = float3(1.0, 1.0, 1.0);
            bool isTransmissionEvent = false;
            bool isDeltaEvent = false;
            int lobeKind = 0; // 0=diffuse, 1=glossy, 2=transmission
            float lobeRoughness = roughness;
            float f0s = clamp((ior - 1.0) / (ior + 1.0), 0.0, 0.99);
            float3 F0 = lerp(float3(f0s * f0s, f0s * f0s, f0s * f0s), baseColor, metallic);

            if (transmission > 0.001 && Rand01(rng) < transmission)
            {
                float eta = frontFace ? (1.0 / ior) : ior;
                float3 H = roughness > 0.04 ? SampleGgxVndf(V, Ns, roughness, rng) : Ns;
                float cosI = clamp(dot(V, H), 0.0, 1.0);
                float F = FresnelDielectric(cosI, eta);
                isDeltaEvent = true;
                if (Rand01(rng) < F)
                {
                    nextDir = reflect(-V, H);
                    lobeKind = 1;
                }
                else
                {
                    float3 refracted = refract(-V, H, eta);
                    if (dot(refracted, refracted) < 1e-6)
                    {
                        nextDir = reflect(-V, H);
                        lobeKind = 1;
                    }
                    else
                    {
                        nextDir = normalize(refracted);
                        bsdfWeight = baseColor;
                        isTransmissionEvent = true;
                        lobeKind = 2;
                        if (TransparentGlass > 0.5)
                            glassTransparentPath = true;
                    }
                }
            }
            else
            {
                glassTransparentPath = false;
                float ccProb = (clearcoat > 0.001) ? saturate(clearcoat) * 0.25 : 0.0;
                float3 Fapprox = F_Schlick(ndv, F0);
                float rawSpec = clamp(lerp(0.15, 0.95, max(metallic, max(Fapprox.r, max(Fapprox.g, Fapprox.b)))), 0.10, 0.95);
                float specProb = (1.0 - ccProb) * rawSpec;
                float diffProb = max(1.0 - ccProb - specProb, 0.05);
                float choice = Rand01(rng);

                float2 uBsdf = QmcRand2D(globalS, bounce, 0x89ABCDEFu, qmcSeed, rng);
                if (choice < ccProb)
                {
                    lobeKind = 1;
                    lobeRoughness = 0.08;
                    float3 H = SampleGgxVndfU(V, Ns, 0.08, uBsdf);
                    nextDir = reflect(-V, H);
                    float ndl = saturate(dot(Ns, nextDir));
                    if (ndl <= 0.0)
                    {
                        lobeKind = 0;
                        lobeRoughness = 1.0;
                        nextDir = SampleCosineHemisphereU(Ns, uBsdf);
                        bsdfWeight = float3(0.0, 0.0, 0.0);
                    }
                    else
                    {
                        float vdh = saturate(dot(V, H));
                        float Fc = F_Schlick(vdh, float3(0.04, 0.04, 0.04)).x * saturate(clearcoat);
                        float g1L_cc = G1_Smith_Vndf(ndl, 0.08);
                        bsdfWeight = float3(Fc, Fc, Fc) * (g1L_cc / max(ccProb, 1e-4));
                    }
                }
                else if (choice < ccProb + specProb)
                {
                    lobeKind = 1;
                    float rC = max(roughness, 0.03);
                    lobeRoughness = rC;
                    float3 H;
                    if (anisotropic > 0.001)
                    {
                        float ax, ay;
                        ComputeAnisoAlpha(rC, anisotropic, ax, ay);
                        H = SampleGgxVndfAnisoU(V, Ns, surfT, surfB, ax, ay, uBsdf);
                    }
                    else
                    {
                        H = SampleGgxVndfU(V, Ns, rC, uBsdf);
                    }
                    nextDir = reflect(-V, H);
                    float ndl = saturate(dot(Ns, nextDir));
                    if (ndl <= 0.0)
                    {
                        lobeKind = 0;
                        lobeRoughness = 1.0;
                        nextDir = SampleCosineHemisphereU(Ns, uBsdf);
                        bsdfWeight = baseColor * ((1.0 - Fapprox) * (1.0 - metallic));
                    }
                    else
                    {
                        float vdh = saturate(dot(V, H));
                        float3 F = F_Schlick(vdh, F0);
                        float g1L;
                        if (anisotropic > 0.001)
                        {
                            float ax, ay;
                            ComputeAnisoAlpha(rC, anisotropic, ax, ay);
                            g1L = G1_Smith_Aniso(nextDir, Ns, surfT, surfB, ax, ay);
                        }
                        else
                        {
                            g1L = G1_Smith_Vndf(ndl, rC);
                        }
                        bsdfWeight = F * (g1L / max(specProb, 0.05));
                    }
                }
                else
                {
                    lobeKind = 0;
                    lobeRoughness = 1.0;
                    nextDir = SampleCosineHemisphereU(Ns, uBsdf);
                    float3 sTint = (dot(sssColor, sssColor) > 1e-4) ? lerp(float3(1.0, 1.0, 1.0), sssColor, saturate(subsurface) * 0.65) : float3(1.0, 1.0, 1.0);
                    bsdfWeight = baseColor * sTint * ((1.0 - Fapprox) * (1.0 - metallic) / diffProb);
                }
            }

            if (lobeKind == 0)
            {
                diffBounces++;
                if (diffBounces > MaxDiffuseBounces) break;
            }
            else if (lobeKind == 1)
            {
                glossyBounces++;
                if (glossyBounces > MaxGlossyBounces) break;
            }
            else
            {
                transBounces++;
                if (transBounces > MaxTransmissionBounces) break;
            }
            if (transBounces == 0 && (bounce + 1) >= MaxBounces)
                break;
            pathRoughness = max(pathRoughness, lobeRoughness);

            prevWasDelta = isDeltaEvent;
            prevBsdfPdf = isDeltaEvent ? 1.0 : EvalBsdfPdf(Ns, surfT, surfB, V, nextDir, F0, metallic, roughness, anisotropic, clearcoat);

            throughput *= bsdfWeight;
            bool hasConvexLift = dot(termOffset, Ng) > 1e-5;
            if (!isTransmissionEvent)
            {
                float minNgDot = hasConvexLift ? -0.25 : 0.0;
                if (dot(nextDir, Ng) <= minNgDot)
                    nextDir = normalize(nextDir + Ng * ((minNgDot - dot(nextDir, Ng)) + 0.04));
            }

            // Russian Roulette from bounce 2 to balance speed and indirect convergence
            if (bounce >= 2)
            {
                float pSurvive = clamp(max(throughput.r, max(throughput.g, throughput.b)), 0.10, 0.92);
                if (Rand01(rng) > pSurvive)
                    break;
                throughput /= pSurvive;
            }

            rayOrigin = isTransmissionEvent ? (hitPos - Ng * rayEps) : shadowPos;
            rayDir = nextDir;
            skipInst = hit.instIdx;
            skipTri = hit.triIdx;
        }

        if (FogParams0.w > 0.0001 && (primaryHit || FogParams2.w > 0.001))
        {
            if (abs(FogParams2.x - 1.0) < 0.25)
            {
                float maxVolDist = primaryHit ? primaryDist : max(VolParams0.y, 100.0);
                ApplyVolumetricScattering(primaryOrigin, primaryDir, maxVolDist, !primaryHit, rng, radiance, sampleAlpha);
            }
            else if (primaryHit)
            {
                radiance = ComputeFogOnSegment(radiance, primaryOrigin, primaryPos, primaryDist, false);
            }
            else if (EnvParams1.z > 0.5)
            {
                radiance = ComputeFogOnSegment(radiance, primaryOrigin, primaryOrigin + primaryDir * FogParams1.y, FogParams1.y, true);
            }
            else
            {
                float3 fg = ComputeFogOnSegment(float3(0.0, 0.0, 0.0), primaryOrigin, primaryOrigin + primaryDir * FogParams1.y, FogParams1.y, true);
                float fgAlpha = saturate((1.0 - exp(-FogParams0.w * 2.0)) * FogParams2.w);
                radiance += fg;
                sampleAlpha = fgAlpha;
            }
        }

        if (!any(isnan(radiance)) && !any(isinf(radiance)))
        {
            float3 safeRad = max(radiance, 0.0);
            accumCol += safeRad * sampleAlpha;
            accumAlpha += sampleAlpha;
            float sLum = dot(safeRad * sampleAlpha, float3(0.2126, 0.7152, 0.0722));
            batchLum += sLum;
            batchLum2 += sLum * sLum;
            batchSamples += 1.0;
        }
    }

    float4 prev = (SampleOffset > 0) ? gAccum[px] : float4(0.0, 0.0, 0.0, 0.0);
    gAccum[px] = prev + float4(accumCol, accumAlpha);

    float totLum = prevStats.x + batchLum;
    float totLum2 = prevStats.y + batchLum2;
    float totN = prevStats.z + batchSamples;
    float converged = prevStats.w;
    if (NoiseThreshold > 0.0001 && totN >= float(max(MinAdaptiveSamples, 4)))
    {
        float meanL = totLum / max(totN, 1.0);
        float varL = max(0.0, totLum2 / max(totN, 1.0) - meanL * meanL);
        float stdErr = sqrt(varL / max(totN, 1.0));
        if (stdErr <= NoiseThreshold * max(meanL, 0.1))
            converged = 1.0;
    }
    gStats[px] = float4(totLum, totLum2, totN, converged);

    if (SampleOffset == 0)
    {
        if (aovHitWeight > 0.5)
        {
            float primRough = saturate(aovRough / aovHitWeight);
            gAlbedoAov[px] = float4(aovAlbedo / aovHitWeight, 0.5 + 0.5 * primRough);
            gNormalDepthAov[px] = float4(normalize(aovNormal), aovDepth);
        }
        else
        {
            float3 skyAlb = (aovSkyWeight > 0.5) ? (aovSky / aovSkyWeight) : float3(0.0, 0.0, 0.0);
            gAlbedoAov[px] = float4(skyAlb, 0.0);
            gNormalDepthAov[px] = float4(0.0, 0.0, 1.0, 1e6);
        }
    }
    else if (aovHitWeight > 0.5)
    {
        float4 prevAlb = gAlbedoAov[px];
        float4 prevND = gNormalDepthAov[px];
        float3 curAlb = aovAlbedo / aovHitWeight;
        float curRough = saturate(aovRough / aovHitWeight);
        float3 curN = normalize(aovNormal);
        if (prevAlb.a < 0.45)
        {
            gAlbedoAov[px] = float4(curAlb, 0.5 + 0.5 * curRough);
            gNormalDepthAov[px] = float4(curN, aovDepth);
        }
        else
        {
            float wNew = saturate(aovHitWeight / max(float(SampleOffset) + aovHitWeight, 1.0));
            float3 mixAlb = lerp(prevAlb.rgb, curAlb, wNew);
            float mixRough = lerp(saturate((prevAlb.a - 0.5) * 2.0), curRough, wNew);
            float3 mixN = lerp(prevND.rgb, curN, wNew);
            float nLen = length(mixN);
            mixN = (nLen > 1e-4) ? (mixN / nLen) : curN;
            gAlbedoAov[px] = float4(mixAlb, 0.5 + 0.5 * mixRough);
            gNormalDepthAov[px] = float4(mixN, min(prevND.a, aovDepth));
        }
    }
}
";

    public const string DenoiseAndResolveHlsl = @"
// Cycles A-Trous Wavelet Denoiser & Upscale Resolve Compute Shaders (cs_5_0)
cbuffer CbCyclesDenoise : register(b0)
{
    int   Width;
    int   Height;
    int   StepSize;
    int   PassIndex;

    float SigmaNormal;
    float SigmaDepth;
    float SigmaColor;
    float DenoiseStrength;

    int   OutWidth;
    int   OutHeight;
    int   Mode;
    float TotalSamplesInv;
};

Texture2D<float4> gAccum        : register(t0);
Texture2D<float4> gAlbedoAov    : register(t1);
Texture2D<float4> gNormalDepth  : register(t2);
Texture2D<float4> gPingSrc      : register(t3);
Texture2D<float4> gStats        : register(t4);
Texture2D<float>  gVarSrc       : register(t5);
SamplerState      gLinearClamp  : register(s0);

RWTexture2D<float4> uPingDst    : register(u0);
RWTexture2D<float4> uOutHdr     : register(u1);
RWTexture2D<float>  uVarDst     : register(u2);

static const float KernelWeights[3] = { 0.375, 0.25, 0.0625 };

[numthreads(8, 8, 1)]
void CS_CyclesDenoiseInit(uint3 dtid : SV_DispatchThreadID)
{
    if (int(dtid.x) >= Width || int(dtid.y) >= Height) return;
    int2 px = int2(dtid.xy);

    float4 st = gStats[px];
    float stN = max(st.z, 1.0);
    float invN = 1.0 / stN;
    float4 acc = gAccum[px] * invN;
    float4 alb = gAlbedoAov[px];

    float alpha = saturate(acc.a);
    float3 straight = (alpha > 1e-4) ? (acc.rgb / alpha) : float3(0.0, 0.0, 0.0);

    // 3x3 outlier firefly suppression on foreground hits before SVGF A-Trous
    if (alb.a >= 0.45 && alpha > 1e-4)
    {
        float4 cND = gNormalDepth[px];
        float cLum = dot(straight, float3(0.2126, 0.7152, 0.0722));
        float sumL = 0.0;
        float sumL2 = 0.0;
        float cnt = 0.0;
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                int2 q = clamp(px + int2(dx, dy), int2(0, 0), int2(Width - 1, Height - 1));
                float4 qAlb = gAlbedoAov[q];
                if (qAlb.a < 0.45) continue;
                float4 qND = gNormalDepth[q];
                if (dot(cND.xyz, qND.xyz) < 0.6) continue;
                float qInvN = 1.0 / max(gStats[q].z, 1.0);
                float4 qAcc = gAccum[q] * qInvN;
                float qa = saturate(qAcc.a);
                if (qa <= 1e-4) continue;
                float qLum = dot(qAcc.rgb / qa, float3(0.2126, 0.7152, 0.0722));
                sumL += qLum;
                sumL2 += qLum * qLum;
                cnt += 1.0;
            }
        }
        if (cnt >= 3.0)
        {
            float meanL = sumL / cnt;
            float stdL = sqrt(max(0.0, sumL2 / cnt - meanL * meanL));
            float maxL = meanL + 2.5 * stdL + 0.5;
            if (cLum > maxL && cLum > 1e-4)
                straight *= (maxL / cLum);
        }
    }

    // Demodulate only hit surfaces (alb.a >= 0.45 encodes 0.5 + 0.5 * roughness)
    float3 demod = (alb.a >= 0.45) ? (straight / max(alb.rgb, float3(0.06, 0.06, 0.06))) : straight;
    demod = max(demod, 0.0);
    uPingDst[px] = float4(demod, alpha);

    // Initialize demodulated luminance variance for SVGF A-Trous
    float invAlbLum = (alb.a >= 0.45) ? (1.0 / max(dot(max(alb.rgb, float3(0.06, 0.06, 0.06)), float3(0.2126, 0.7152, 0.0722)), 0.06)) : 1.0;
    float stMean = st.x * invN;
    float stVarRaw = max(0.0, st.y * invN - stMean * stMean);
    float initVar = stVarRaw * invAlbLum * invAlbLum;
    float demodLum = dot(demod, float3(0.2126, 0.7152, 0.0722));
    if (alb.a >= 0.45 && stN < 4.5)
    {
        initVar = max(initVar, 0.35 * demodLum * demodLum + 0.04);
    }
    uVarDst[px] = clamp(initVar, 0.0, 2500.0);
}

[numthreads(8, 8, 1)]
void CS_CyclesDenoiseStep(uint3 dtid : SV_DispatchThreadID)
{
    if (int(dtid.x) >= Width || int(dtid.y) >= Height) return;
    int2 px = int2(dtid.xy);

    float4 centerCol = gPingSrc[px];
    float4 centerAlb = gAlbedoAov[px];
    float4 centerND  = gNormalDepth[px];

    // Background / empty pixels keep sharp silhouettes without blurring across object boundary
    if (centerAlb.a < 0.45)
    {
        uPingDst[px] = centerCol;
        uVarDst[px] = 0.0;
        return;
    }

    float3 cNorm  = centerND.xyz;
    float  cDepth = max(centerND.w, 1.0);
    float  cLum   = dot(centerCol.rgb, float3(0.2126, 0.7152, 0.0722));
    float  cRough = saturate((centerAlb.a - 0.5) * 2.0);
    float  depthScale = max(cDepth * 0.05, 5.0);

    // SVGF 3x3 Gaussian variance pre-filter
    static const float varGauss[3] = { 0.5, 0.25, 0.0625 };
    float vSum = 0.0;
    float vW   = 0.0;
    for (int vy = -1; vy <= 1; vy++)
    {
        for (int vx = -1; vx <= 1; vx++)
        {
            int2 vq = clamp(px + int2(vx, vy), int2(0, 0), int2(Width - 1, Height - 1));
            if (gAlbedoAov[vq].a < 0.45) continue;
            float gw = varGauss[abs(vx) + abs(vy)];
            vSum += gVarSrc[vq] * gw;
            vW += gw;
        }
    }
    float filteredVar = (vW > 1e-5) ? (vSum / vW) : gVarSrc[px];
    float varStd = sqrt(max(filteredVar, 1e-5));
    float lumSigma = max(SigmaColor * (0.25 + varStd * 1.4), 0.12 + cLum * 0.15);

    float3 sumCol = float3(0.0, 0.0, 0.0);
    float  sumAlpha = 0.0;
    float  sumVarW = 0.0;
    float  sumW   = 0.0;

    for (int dy = -2; dy <= 2; dy++)
    {
        for (int dx = -2; dx <= 2; dx++)
        {
            int2 q = clamp(px + int2(dx, dy) * StepSize, int2(0, 0), int2(Width - 1, Height - 1));
            float kW = KernelWeights[abs(dx)] * KernelWeights[abs(dy)];

            float4 qCol = gPingSrc[q];
            float4 qAlb = gAlbedoAov[q];
            if (qAlb.a < 0.45) continue;

            float4 qND = gNormalDepth[q];
            float3 dAlb = centerAlb.rgb - qAlb.rgb;
            float wAlb = exp(-dot(dAlb, dAlb) * 18.0);

            float ndot = saturate(dot(cNorm, qND.xyz));
            float wNorm = pow(ndot, SigmaNormal);

            float dDepth = abs(cDepth - qND.w) / depthScale;
            float wDepth = exp(-dDepth * dDepth * SigmaDepth);

            float qRough = saturate((qAlb.a - 0.5) * 2.0);
            float dRough = abs(cRough - qRough);
            float wRough = exp(-dRough * dRough * 28.0);

            float qLum = dot(qCol.rgb, float3(0.2126, 0.7152, 0.0722));
            float wLum = exp(-abs(cLum - qLum) / lumSigma);

            float w = kW * wAlb * wNorm * wDepth * wRough * wLum;
            sumCol += qCol.rgb * w;
            sumAlpha += qCol.a * w;
            sumVarW += w * w * gVarSrc[q];
            sumW   += w;
        }
    }

    float3 filtered = (sumW > 1e-5) ? (sumCol / sumW) : centerCol.rgb;
    float  filtAlpha = (sumW > 1e-5) ? (sumAlpha / sumW) : centerCol.a;
    float  outVar = (sumW > 1e-5) ? (sumVarW / (sumW * sumW)) : filteredVar;
    float  str = saturate(DenoiseStrength);
    float3 blended  = lerp(centerCol.rgb, filtered, str);
    float  blendedA = lerp(centerCol.a, filtAlpha, str);
    uPingDst[px] = float4(blended, saturate(blendedA));
    uVarDst[px] = clamp(lerp(filteredVar, outVar, str), 0.0, 2500.0);
}

[numthreads(8, 8, 1)]
void CS_CyclesResolve(uint3 dtid : SV_DispatchThreadID)
{
    if (int(dtid.x) >= OutWidth || int(dtid.y) >= OutHeight) return;
    int2 outPx = int2(dtid.xy);

    float4 finalPremul;
    if (OutWidth == Width && OutHeight == Height)
    {
        if (Mode == 4)
        {
            float4 d = gPingSrc[outPx];
            finalPremul = float4(max(d.rgb, 0.0), saturate(d.a));
        }
        else if (Mode == 3)
        {
            float invN = 1.0 / max(gStats[outPx].z, 1.0);
            float4 acc = gAccum[outPx] * invN;
            finalPremul = float4(max(acc.rgb, 0.0), saturate(acc.a));
        }
        else
        {
            float4 d = gPingSrc[outPx];
            float4 alb = gAlbedoAov[outPx];
            float alpha = saturate(d.a);
            float3 remod = (alb.a >= 0.45) ? (d.rgb * max(alb.rgb, float3(0.06, 0.06, 0.06))) : d.rgb;
            finalPremul = float4(max(remod, 0.0) * alpha, alpha);
        }
    }
    else
    {
        float2 uv = (float2(outPx) + 0.5) / float2(float(OutWidth), float(OutHeight));
        if (Mode == 4)
        {
            float4 d = gPingSrc.SampleLevel(gLinearClamp, uv, 0);
            finalPremul = float4(max(d.rgb, 0.0), saturate(d.a));
        }
        else if (Mode == 3)
        {
            float invN = 1.0 / max(gStats.SampleLevel(gLinearClamp, uv, 0).z, 1.0);
            float4 acc = gAccum.SampleLevel(gLinearClamp, uv, 0) * invN;
            finalPremul = float4(max(acc.rgb, 0.0), saturate(acc.a));
        }
        else
        {
            float4 d = gPingSrc.SampleLevel(gLinearClamp, uv, 0);
            float4 alb = gAlbedoAov.SampleLevel(gLinearClamp, uv, 0);
            float alpha = saturate(d.a);
            float3 remod = (alb.a >= 0.45) ? (d.rgb * max(alb.rgb, float3(0.06, 0.06, 0.06))) : d.rgb;
            finalPremul = float4(max(remod, 0.0) * alpha, alpha);
        }
    }

    uOutHdr[outPx] = finalPremul;
}
";

    public const string TemporalStabilizeHlsl = @"
// Cycles Temporal Stabilization Compute Shader (cs_5_0)
cbuffer CbCyclesTemporal : register(b0)
{
    float4x4 InvCameraMatrix;
    float4x4 PrevCameraMatrix;
    float4   ScreenAndHalf; // x=Width, y=Height, z=HalfScreenW, w=HalfScreenH
    float4   TempParams;    // x=BlendAlpha, y=HasHistory, z=IsOidnDirect, w=0
    float4   PrevHalf;      // x=PrevHalfScreenW, y=PrevHalfScreenH, z=0, w=0
};

Texture2D<float4> gCurHdr          : register(t0);
Texture2D<float4> gHistHdr         : register(t1);
Texture2D<float4> gCurNormalDepth  : register(t2);
Texture2D<float4> gHistNormalDepth : register(t3);
SamplerState      gLinearClamp     : register(s0);

RWTexture2D<float4> uTempOut : register(u0);

[numthreads(8, 8, 1)]
void CS_CyclesTemporalStabilize(uint3 dtid : SV_DispatchThreadID)
{
    int w = int(ScreenAndHalf.x);
    int h = int(ScreenAndHalf.y);
    int x = int(dtid.x);
    int y = int(dtid.y);
    if (x >= w || y >= h) return;

    int2 px = int2(x, y);
    float4 cur = gCurHdr[px];
    if (any(isnan(cur)) || any(isinf(cur)))
        cur = float4(0.0, 0.0, 0.0, 0.0);

    float blend = saturate(TempParams.x);
    if (TempParams.y < 0.5 || blend <= 0.001)
    {
        uTempOut[px] = cur;
        return;
    }

    float4 curND = gCurNormalDepth[px];
    float curDepth = curND.w;
    if (curDepth >= 1e5 || any(isnan(curND)) || any(isinf(curND)))
    {
        uTempOut[px] = cur;
        return;
    }

    float2 uv = (float2(px) + 0.5) / ScreenAndHalf.xy;
    float3 rayCam = normalize(float3(
        (uv.x * 2.0 - 1.0) * ScreenAndHalf.z,
        (uv.y * 2.0 - 1.0) * ScreenAndHalf.w,
        -1000.0));
    float3 camOrigin = mul(float4(0.0, 0.0, 1000.0, 1.0), InvCameraMatrix).xyz;
    float3 rayDir = normalize(mul(float4(rayCam, 0.0), InvCameraMatrix).xyz);
    float3 worldPos = camOrigin + rayDir * curDepth;

    float3 prevCamPos = mul(float4(worldPos, 1.0), PrevCameraMatrix).xyz;
    float distZ = 1000.0 - prevCamPos.z;
    if (distZ <= 1.0)
    {
        uTempOut[px] = cur;
        return;
    }

    float2 prevUv = float2(
        (prevCamPos.x * 1000.0 / (distZ * max(PrevHalf.x, 1e-4))) * 0.5 + 0.5,
        (prevCamPos.y * 1000.0 / (distZ * max(PrevHalf.y, 1e-4))) * 0.5 + 0.5);
    if (prevUv.x < 0.0 || prevUv.x > 1.0 || prevUv.y < 0.0 || prevUv.y > 1.0)
    {
        uTempOut[px] = cur;
        return;
    }

    int2 maxPx = int2(w - 1, h - 1);
    int2 prevPx = clamp(int2(prevUv * ScreenAndHalf.xy), int2(0, 0), maxPx);
    float4 histND = gHistNormalDepth[prevPx];
    float expectedPrevDepth = length(prevCamPos - float3(0.0, 0.0, 1000.0));
    float depthTol = max(expectedPrevDepth * 0.08, 12.0);
    if (abs(histND.w - expectedPrevDepth) > depthTol)
    {
        uTempOut[px] = cur;
        return;
    }

    float cLenSq = dot(curND.xyz, curND.xyz);
    float hLenSq = dot(histND.xyz, histND.xyz);
    if (cLenSq > 1e-4 && hLenSq > 1e-4)
    {
        float3 cN = curND.xyz * rsqrt(cLenSq);
        float3 hN = histND.xyz * rsqrt(hLenSq);
        if (dot(cN, hN) < 0.85)
        {
            uTempOut[px] = cur;
            return;
        }
    }

    float4 hist = gHistHdr.SampleLevel(gLinearClamp, prevUv, 0);
    if (any(isnan(hist)) || any(isinf(hist)) || abs(hist.a - cur.a) > 0.15)
    {
        uTempOut[px] = cur;
        return;
    }

    float3 m1 = float3(0.0, 0.0, 0.0);
    float3 m2 = float3(0.0, 0.0, 0.0);
    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            int2 q = clamp(px + int2(dx, dy), int2(0, 0), maxPx);
            float3 c = max(gCurHdr[q].rgb, 0.0);
            if (any(isnan(c)) || any(isinf(c))) c = float3(0.0, 0.0, 0.0);
            m1 += c;
            m2 += c * c;
        }
    }
    m1 /= 9.0;
    float3 var = max(float3(0.0, 0.0, 0.0), m2 / 9.0 - m1 * m1);
    float3 sigma = sqrt(var);
    float3 boxMin = max(float3(0.0, 0.0, 0.0), m1 - 1.5 * sigma);
    float3 boxMax = m1 + 1.5 * sigma;
    float3 clampedHist = clamp(max(hist.rgb, 0.0), boxMin, boxMax);

    float3 outRgb = lerp(max(cur.rgb, 0.0), clampedHist, blend);
    float outA = saturate(lerp(cur.a, hist.a, blend * 0.5));
    uTempOut[px] = float4(outRgb, outA);
}
";
}
