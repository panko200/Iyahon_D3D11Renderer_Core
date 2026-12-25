using System.Numerics;
using System.Runtime.InteropServices;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Cycles;

/// <summary>
/// 2-Level BVH 共通ノード (32 bytes)。
/// TriCount &gt; 0 なら葉ノード (LeftFirst = 最初の三角形/インスタンスインデックス)、
/// TriCount == 0 なら内部ノード (LeftFirst = 左子ノード、右子は LeftFirst + 1)。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CyclesBvhNode
{
    public Vector3 BoundsMin;
    public int LeftFirst;
    public Vector3 BoundsMax;
    public int TriCount;
}

/// <summary>
/// 交差判定用三角形位置データ (48 bytes, 16B アライン)。
/// E1 = P1 - P0, E2 = P2 - P0。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CyclesTriPos
{
    public Vector3 P0;
    public int LocalPartIdx;
    public Vector3 E1;
    public float _pad1;
    public Vector3 E2;
    public float _pad2;
}

/// <summary>
/// シェーディング用三角形頂点属性データ (64 bytes, 16B アライン)。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CyclesTriAttr
{
    public Vector3 N0;
    public float U0;
    public Vector3 N1;
    public float V0;
    public Vector3 N2;
    public float U1;
    public float V1;
    public float U2;
    public float V2;
    public uint PackedColor;
}

internal static class CyclesInstanceFlags
{
    public const int None = 0;
    public const int DisableShadow = 1 << 0;
    public const int CullBackface = 1 << 1;
    public const int Is2DQuad = 1 << 2;
    public const int NegativeDet = 1 << 3;
    public const int AllOpaque = 1 << 4;
}

/// <summary>
/// TLAS インスタンス (176 bytes, 16B アライン)。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CyclesInstance
{
    public Matrix4x4 InvWorld;
    public Matrix4x4 World;
    public Vector3 WorldBoundsMin;
    public int BlasRootNode;
    public Vector3 WorldBoundsMax;
    public int TriBaseOffset;
    public int MaterialBaseOffset;
    public int Flags;
    public float Opacity;
    public float _pad;
}

internal static class CyclesMaterialFlags
{
    public const int None = 0;
    public const int ForceOpaque = 1 << 0;
    public const int ClampUv = 1 << 1;
    public const int IsDiffuseOnly = 1 << 2;
    public const int HasVertexColor = 1 << 3;
    public const int IsPremultiplied = 1 << 4;
    public const int HasLayerAlbedo = 1 << 5;
    public const int HasLayerEmissive = 1 << 6;
    public const int ShadowCatcher = 1 << 7;
    public const int EmissiveNee = 1 << 8;
    public const int OpaqueShadow = 1 << 9;
    public const int Unlit = 1 << 10;
    public const int AlphaMask = 1 << 11;
}

/// <summary>
/// PBR マテリアル定義 (160 bytes, 16B アライン)。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CyclesMaterial
{
    public Vector4 BaseColor;         // linear rgb, a = alpha
    public Vector4 EmissiveColor;     // xyz = linear emissive * strength, w = strength
    public Vector4 PbrParams;         // x = Metallic, y = Roughness, z = Transmission, w = Ior
    public Vector4 CoatAndSubsurface; // x = CoatWeight, y = CoatRoughness, z = SubsurfaceWeight, w = SheenWeight

    public int AlbedoSlice;           // -1 if none
    public int NormalSlice;           // -1 if none
    public int RoughMetalSlice;       // -1 if none
    public int EmissiveSlice;         // -1 if none

    public int TransmissionSlice;     // -1 if none
    public int RoughMetalPacking;     // 0=none, 1=ORM, 2=Rough, 3=Metal, 4=Gloss
    public float NormalScale;
    public int Flags;                 // CyclesMaterialFlags

    public Vector4 LayerUvTransform;  // x=ScaleX, y=ScaleY, z=OffsetX, w=OffsetY
    public Vector4 LayerUvExtra;      // x=RotRad, y=FlipV, z=Anisotropic (0..1), w=AnisoRotRad
    public Vector4 SheenAndExtra;     // rgb = linear tint, w = AlphaCutoff
}

/// <summary>
/// 発光メッシュ NEE + MIS 用ワールド空間三角形 (64 bytes, 16B アライン)。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CyclesEmissiveTri
{
    public Vector3 P0;
    public float Cdf;
    public Vector3 E1;
    public float Area;
    public Vector3 E2;
    public float Pdf;
    public Vector3 Radiance;
    public float _pad;
}

/// <summary>
/// パストレーシング用光源定義 (112 bytes, 16B アライン)。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CyclesLight
{
    public Vector4 PositionAndType;       // xyz = pos, w = Type (0=Dir, 1=Point, 2=Spot, 3=Area)
    public Vector4 DirectionAndIntensity; // xyz = normDir, w = Intensity
    public Vector4 ColorAndRange;         // rgb = linear color, w = Range
    public Vector4 SpotAndAreaParams;     // x = cosInner, y = cosOuter, z = areaW, w = areaH
    public Vector4 AreaRightAndSoftness;  // xyz = areaRight, w = softness
    public Vector4 AreaUpAndShadow;       // xyz = areaUp, w = shadowIntensity
    public Vector4 Extra;                 // x = castShadow (0/1), y = lightRadius, z = powerCdf, w = powerPdf
}

/// <summary>
/// Cycles パストレーシング定数バッファ (480 bytes, 16B アライン)。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CbCyclesFrame
{
    public Matrix4x4 InvCameraMatrix;     // 64
    public Matrix4x4 CameraMatrix;        // 128

    public Vector4 CameraPosAndHalfW;     // 144 : xyz = camWorldPos, w = HalfW
    public Vector4 ScreenAndHalfH;        // 160 : x = traceW, y = traceH, z = HalfH, w = clampIndirect

    public int SamplesThisPass;           // 164
    public int MaxBounces;                // 168
    public int SampleOffset;              // 172
    public int FrameSeed;                 // 176

    public int TlasRootNode;              // 180
    public int LightCount;                // 184
    public int TotalSamples;              // 188
    public float UseSimpleLight;          // 192

    public Vector4 EnvParams0;            // 208 : x = hasEnvMap, y = envRotRad, z = envExposure, w = envMaxMip
    public Vector4 EnvParams1;            // 224 : x = iblIntensity, y = ambientIntensity, z = showSkybox, w = skyboxBlur
    public Vector4 SkyColorAndRefl;       // 240 : rgb = skyColorLinear, w = envReflectionIntensity
    public Vector4 AmbientColorAndDefaultRough; // 256 : rgb = ambientColorLinear, w = defaultRoughness
    public Vector4 DofParams;             // 272 : x = enabled, y = focusDistance, z = apertureRadius, w = focalLengthOrPad
    public Vector4 FogParams0;            // 288 : rgb = fogColorLinear, w = fogDensity
    public Vector4 FogParams1;            // 304 : x = fogStart, y = fogEnd, z = heightFogStrength, w = heightFogBaseY
    public Vector4 FogParams2;            // 320 : x = fogMode, y = heightFalloff, z = fogScattering, w = fogBgBlend

    public int MaxDiffuseBounces;         // 324
    public int MaxGlossyBounces;          // 328
    public int MaxTransmissionBounces;    // 332
    public int MaxTransparentBounces;     // 336

    public float FilterGlossy;            // 340
    public float NoiseThreshold;          // 344
    public float TransparentGlass;        // 348
    public float TotalEmissivePower;      // 352

    public int EmissiveTriCount;          // 356
    public int MinAdaptiveSamples;        // 360
    public int VolStepCount;              // 364
    public int _padExtra;                 // 368

    public Vector4 VolParams0;            // 384 : x = VolIntensity, y = VolMaxDist, z = FogAnisotropy, w = VolNoiseStrength
    public Vector4 VolParams1;            // 400 : x = VolNoiseScale, y = VolNoiseOffset, z = pad, w = pad
    public Matrix4x4 PrevInvCameraMatrix; // 464 : Previous frame inverse camera matrix for Motion Blur
    public Vector4 DofBokehParams;        // 480 : x = ApertureBlades, y = ApertureRotRad, z = AnamorphicRatio, w = MotionBlurShutter
}

/// <summary>
/// A-Trous ウェーブレットデノイズ / リゾルブ用定数バッファ (48 bytes, 16B アライン)。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CbCyclesDenoise
{
    public int Width;
    public int Height;
    public int StepSize;
    public int PassIndex;

    public float SigmaNormal;
    public float SigmaDepth;
    public float SigmaColor;
    public float DenoiseStrength;

    public int OutWidth;
    public int OutHeight;
    public int Mode; // 0 = Demodulate + A-Trous pass 0, 1 = A-Trous ping-pong, 2 = Remodulate + Upscale Resolve, 3 = NoDenoise Resolve
    public float TotalSamplesInv;
}
