using System;
using System.ComponentModel.DataAnnotations;
using System.Numerics;
using System.Runtime.InteropServices;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Lighting;

public enum FogMode
{
    [Display(Name = "指数（物理・推奨）")]
    Exponential = 0,
    [Display(Name = "ボリュメトリック（3D光筋・影対応）")]
    Volumetric = 1,
    [Display(Name = "リニア（従来互換）")]
    Linear = 2,
}

public enum VolumetricFogQuality
{
    [Display(Name = "軽量（16ステップ）")]
    Low = 16,
    [Display(Name = "標準（32ステップ・推奨）")]
    Medium = 32,
    [Display(Name = "高品質（48ステップ）")]
    High = 48,
}

public enum LightType
{
    Directional = 0,
    Point = 1,
    Spot = 2,
    Area = 3,
}

public sealed class LightData
{
    public LightType Type { get; set; } = LightType.Directional;
    public Vector3 Position { get; set; } = Vector3.Zero;
    public Vector3 Direction { get; set; } = Vector3.Normalize(new Vector3(0.3f, -0.7f, -1.0f));
    public Vector3 AreaRight { get; set; } = Vector3.UnitX;
    public bool HasExplicitAreaRight { get; set; } = false;
    public Vector3 Color { get; set; } = Vector3.One;
    public float Intensity { get; set; } = 1.0f;
    public float Range { get; set; } = 5000f;
    public float SpotInnerAngle { get; set; } = 15f;
    public float SpotOuterAngle { get; set; } = 30f;
    public float AreaWidth { get; set; } = 200f;
    public float AreaHeight { get; set; } = 200f;
    public float AreaInnerAngle { get; set; } = 55f;
    public float AreaOuterAngle { get; set; } = 70f;
    public bool CastShadow { get; set; } = false;
    public float ShadowIntensity { get; set; } = 1.0f;
    public float ShadowBias { get; set; } = 0.0005f;
    public float ShadowNormalBias { get; set; } = 1.5f;
    public float ShadowSoftness { get; set; } = 1.0f;
    public bool ShowGizmo { get; set; } = true;
    public int Layer { get; set; } = 0;
}

/// <summary>
/// ライティング定数バッファヘッダ (b1)。176 bytes (16Bアライン済)。
/// 実データの配列は StructuredBuffer (t3: Lights, t4: Shadows) に格納し、8個制限を完全撤廃する。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CbLightingHeader
{
    public int LightCount;
    public int ShadowEntryCount;
    public float UseSimpleLight;
    public float EnableShadow;

    public float AmbientIntensity;
    public float EnableSoftShadow;
    public int ShadowQuality;
    public float ShadowSoftness;

    public Vector4 AmbientColor;
    public Vector4 CameraWorldPosAndPageSize;   // xyz = camWorldPos, w = pageSize
    public Vector4 CameraForwardAndRcpPageSize; // xyz = camForward,  w = 1f / pageSize

    public float EnablePbr;
    public float IblIntensity;
    public float DefaultRoughness;
    public float ShadowNoiseScale;

    public Vector4 SkyColorAndGroundMix;        // rgb = linear sky tint, w = ground mix

    public Vector4 CamBasisX;                   // xyz = camera-normal transform basis col0, w = HasEnvMap (0 or 1)
    public Vector4 CamBasisY;                   // xyz = camera-normal transform basis col1, w = EnvRotationRad
    public Vector4 CamBasisZ;                   // xyz = camera-normal transform basis col2, w = EnvMaxMip
    public Vector4 EnvParams;                   // x = EnvExposure, y = EnvReflectionIntensity, z = HasExplicitReflectionScale (1 if set), w = reserved
}

/// <summary>
/// 大気・フォグ・ゴッドレイ用シーンパラメータ。
/// </summary>
public struct AtmosphereParameters
{
    public bool Enabled;
    public bool EnableFog;
    public Vector3 FogColor;
    public float FogDensity;
    public float FogStart;
    public float FogEnd;
    public float HeightFogStrength;
    public float HeightFogBaseY;
    public FogMode FogMode;
    public float HeightFogFalloff;
    public float FogScattering;
    public float FogAnisotropy;
    public float FogBackgroundBlend;
    public float VolumetricIntensity;
    public float VolumetricMaxDistance;
    public int VolumetricStepCount;
    public float VolumetricNoiseStrength;
    public float VolumetricNoiseScale;
    public float VolumetricNoiseOffset;
    public bool EnableGodRays;
    public float GodRayIntensity;
    public float GodRayDecay;
    public float GodRayDensity;
    public Vector3 GodRayColor;
}

/// <summary>
/// タイムライン区間内で共有される 3D 風フィールド。
/// SpringBone・パーティクル・今後の 3D 物理演算の共通入力として利用する。
/// </summary>
public struct SceneWindField
{
    public bool Enabled;
    public float Strength;
    public float DirectionAzimuthDeg;   // 0=+Z(奥), 90=+X(右), 180=-Z(手前)
    public float DirectionElevationDeg; // +90=上(Y-up), -90=下
    public float TurbulenceStrength;
    public float TurbulenceFrequency;   // Hz
    public float TurbulenceScale;       // spatial scale in px
    public int Seed;

    public readonly bool IsActive => Enabled && Strength > 1e-4f;

    public readonly Vector3 GetBaseDirectionYUp()
    {
        float az = DirectionAzimuthDeg * (MathF.PI / 180f);
        float el = Math.Clamp(DirectionElevationDeg, -90f, 90f) * (MathF.PI / 180f);
        float cosEl = MathF.Cos(el);
        return new Vector3(MathF.Sin(az) * cosEl, MathF.Sin(el), MathF.Cos(az) * cosEl);
    }

    public readonly Vector3 GetBaseDirectionYmm()
    {
        Vector3 yUp = GetBaseDirectionYUp();
        return new Vector3(yUp.X, -yUp.Y, yUp.Z);
    }

    public readonly Vector3 EvaluateWindAccelYUp(in Vector3 worldPosYUp, float timeSec, float phaseOffset)
    {
        if (!IsActive) return Vector3.Zero;

        Vector3 baseDir = GetBaseDirectionYUp();
        float freq = MathF.Max(0.05f, TurbulenceFrequency > 0f ? TurbulenceFrequency : 1f);
        float invScale = 1f / MathF.Max(20f, TurbulenceScale > 0f ? TurbulenceScale : 300f);
        float seedOff = Seed * 1.6180339f;

        float spatial = worldPosYUp.X * invScale * 1.13f + worldPosYUp.Y * invScale * 0.71f + worldPosYUp.Z * invScale * 0.97f;
        float t = timeSec * freq * 2.0f * MathF.PI;
        float gust = 0.5f + 0.5f * (0.62f * MathF.Sin(t * 0.43f + spatial + phaseOffset + seedOff)
                                  + 0.38f * MathF.Sin(t * 1.07f + spatial * 1.73f + phaseOffset * 0.61f + seedOff));

        float turbStr = MathF.Max(0f, TurbulenceStrength);
        float gustFactor = 1f + turbStr * (gust - 0.35f) * 1.15f;
        Vector3 wind = baseDir * (Strength * MathF.Max(0f, gustFactor));

        if (turbStr > 1e-4f)
        {
            float tx = MathF.Sin(t * 0.89f + worldPosYUp.Z * invScale * 1.9f + phaseOffset * 1.37f + seedOff * 2.1f);
            float ty = MathF.Sin(t * 1.31f + worldPosYUp.X * invScale * 1.7f + phaseOffset * 0.91f + seedOff * 3.3f) * 0.5f;
            float tz = MathF.Cos(t * 0.73f + worldPosYUp.Y * invScale * 1.5f + phaseOffset * 1.83f + seedOff * 1.7f);
            wind += new Vector3(tx, ty, tz) * (Strength * turbStr * 0.38f);
        }

        return wind;
    }

    public readonly ulong ComputeHash()
    {
        if (!IsActive) return 0UL;
        unchecked
        {
            ulong h = 14695981039346656037UL;
            h = (h ^ 1UL) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(MathF.Round(Strength, 3))) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(MathF.Round(DirectionAzimuthDeg, 2))) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(MathF.Round(DirectionElevationDeg, 2))) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(MathF.Round(TurbulenceStrength, 3))) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(MathF.Round(TurbulenceFrequency, 3))) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(MathF.Round(TurbulenceScale, 1))) * 1099511628211UL;
            h = (h ^ (uint)Seed) * 1099511628211UL;
            return h == 0UL ? 1UL : h;
        }
    }
}

/// <summary>
/// 将来の 3D 剛体/布/流体物理演算でも共有するタイムライン物理フィールド。
/// </summary>
public struct ScenePhysicsField
{
    public SceneWindField Wind;
    public Vector3 Gravity;
    public float TimeScale;

    public static ScenePhysicsField Default => new()
    {
        Gravity = new Vector3(0f, -9.81f, 0f),
        TimeScale = 1f,
    };

    public readonly bool HasWind => Wind.IsActive;
}

/// <summary>
/// HDRI 環境マップ・スカイボックス・環境光・IBL用シーンパラメータ。
/// </summary>
public struct EnvironmentParameters
{
    public bool Enabled;
    public bool OverrideEnvironmentMap;
    public string? EnvironmentMapPath;
    public float RotationDeg;
    public float Exposure;
    public float? ReflectionIntensity;
    public bool ShowSkybox;
    public float SkyboxBlur;
    public bool OverrideIblAndAmbient;
    public float IblIntensity;
    public float AmbientIntensity;
    public Vector3 SkyColorLinear;
    public Matrix4x4 FallbackCameraMatrix;
    public float FallbackPerspectiveDistance;
    public bool UseBlenderAxis;
    public ScenePhysicsField PhysicsField;

    // ── Cycles パストレーシング設定 ──
    public bool OverrideRenderEngine;
    public Cycles.RenderEngineMode RenderEngine;
    public int CyclesPreviewSamples;
    public int CyclesRenderSamples;
    public int CyclesMaxBounces;
    public bool CyclesEnableDenoise;
    public float CyclesClampIndirect;
    public Cycles.CyclesPreviewScale CyclesPreviewScale;
    public int CyclesMaxDiffuseBounces;
    public int CyclesMaxGlossyBounces;
    public int CyclesMaxTransmissionBounces;
    public int CyclesMaxTransparentBounces;
    public float CyclesFilterGlossy;
    public float CyclesNoiseThreshold;
    public bool CyclesTransparentGlass;
    public Cycles.CyclesDenoiserMode CyclesDenoiserMode;
    public string? CyclesOidnDllPath;
    public bool CyclesLockNoiseSeed;
    public float CyclesTemporalStabilize;
    public bool CyclesEnableMotionBlur;
    public float CyclesMotionBlurShutter;
    public bool IsExporting;
    public long SceneFrame;

    // ── Workbench レンダリング設定 ──
    public Workbench.WorkbenchLightingMode WorkbenchLighting;
    public Workbench.WorkbenchStudioPreset WorkbenchStudioPreset;
    public float WorkbenchStudioRotation;
    public bool WorkbenchEnableSpecular;
    public Workbench.WorkbenchMatCapPreset WorkbenchMatCapPreset;
    public string? WorkbenchMatCapCustomPath;
    public bool WorkbenchFlipMatCap;
    public Workbench.WorkbenchColorMode WorkbenchColorMode;
    public Vector3 WorkbenchSingleColorLinear;
    public bool WorkbenchEnableShadow;
    public float WorkbenchShadowIntensity;
    public bool WorkbenchEnableCavity;
    public Workbench.WorkbenchCavityType WorkbenchCavityType;
    public float WorkbenchCavityRidge;
    public float WorkbenchCavityValley;
    public bool WorkbenchEnableOutline;
    public Vector3 WorkbenchOutlineColorLinear;
    public float WorkbenchOutlineThickness;
    public float WorkbenchXRayAlpha;
    public Workbench.WorkbenchBackgroundMode WorkbenchBackgroundMode;
    public Vector3 WorkbenchBackgroundColorLinear;
}

/// <summary>
/// StructuredBuffer&lt;GpuLightData&gt; (t3) の1要素。96 bytes。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuLightData
{
    public Vector4 PositionAndType;       // xyz = pos, w = (float)Type
    public Vector4 DirectionAndIntensity; // xyz = normDir, w = Intensity
    public Vector4 ColorAndRange;         // rgb = linear color, w = Range
    public Vector4 SpotAndAreaParams;     // x = cosInner, y = cosOuter, z = AreaWidth, w = AreaHeight
    public int ShadowStartIndex;          // -1 if no shadow
    public int ShadowCount;               // 1 (Spot/Area), 1..4 (Dir CSM), 6 (Point)
    public int ShadowMode;                // 0=Spot, 1=Point, 2=AreaPCSS, 3=DirCSM
    public int _pad0;
    public Vector4 AreaRightAndSoftness;  // xyz = areaRight, w = perLightShadowSoftness

    private static float SrgbToLinearScalar(float x)
    {
        x = MathF.Max(0f, x);
        return x <= 0.04045f ? x / 12.92f : MathF.Pow((x + 0.055f) / 1.055f, 2.4f);
    }

    public static GpuLightData FromLightData(
        LightData light,
        Vector3 areaRight,
        int shadowStartIndex,
        int shadowCount,
        int shadowMode)
    {
        float d2r = MathF.PI / 180f;
        Vector3 dir = light.Direction.LengthSquared() > 1e-6f
            ? Vector3.Normalize(light.Direction)
            : new Vector3(0f, -1f, 0f);

        float outerDeg;
        float innerDeg;
        if (light.Type == LightType.Area)
        {
            outerDeg = Math.Clamp(light.AreaOuterAngle, 5f, 80f);
            innerDeg = Math.Clamp(light.AreaInnerAngle, 0f, outerDeg);
        }
        else
        {
            outerDeg = Math.Clamp(light.SpotOuterAngle, 0.1f, 89.5f);
            innerDeg = Math.Clamp(light.SpotInnerAngle, 0f, outerDeg);
        }

        var linearColor = new Vector3(
            SrgbToLinearScalar(light.Color.X),
            SrgbToLinearScalar(light.Color.Y),
            SrgbToLinearScalar(light.Color.Z));

        return new GpuLightData
        {
            PositionAndType = new Vector4(light.Position, (float)light.Type),
            DirectionAndIntensity = new Vector4(dir, light.Intensity),
            ColorAndRange = new Vector4(linearColor, light.Range),
            SpotAndAreaParams = new Vector4(
                MathF.Cos(innerDeg * d2r),
                MathF.Cos(outerDeg * d2r),
                light.AreaWidth,
                light.AreaHeight),
            ShadowStartIndex = shadowStartIndex,
            ShadowCount = shadowCount,
            ShadowMode = shadowMode,
            _pad0 = 0,
            AreaRightAndSoftness = new Vector4(areaRight, light.ShadowSoftness),
        };
    }
}

/// <summary>
/// StructuredBuffer&lt;GpuShadowEntry&gt; (t4) の1要素。112 bytes。
/// row_major 4x4行列の FXC パッキング差異を根絶するため行ベクトル4本で明示格納する。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuShadowEntry
{
    public Vector4 LvpRow0;
    public Vector4 LvpRow1;
    public Vector4 LvpRow2;
    public Vector4 LvpRow3;
    public Vector4 AtlasUvRect;   // xy = offset [0..1], zw = scale (0..1]
    public Vector4 BiasAndParams; // x = depthBias, y = normalBiasScale, z = shadowIntensity, w = sliceIndex
    public Vector4 ExtraParams;   // DirCSM: (splitFar, blendWidth, worldUnitsPerTexel, tileRes)
                                  // Spot/Point: (nearPlane, farPlane, tanHalfFov, tileRes)
                                  // Area: (nearPlane, farPlane, tanHalfFov, lightRadiusWorld)

    public void SetLightViewProj(in Matrix4x4 m)
    {
        LvpRow0 = new Vector4(m.M11, m.M12, m.M13, m.M14);
        LvpRow1 = new Vector4(m.M21, m.M22, m.M23, m.M24);
        LvpRow2 = new Vector4(m.M31, m.M32, m.M33, m.M34);
        LvpRow3 = new Vector4(m.M41, m.M42, m.M43, m.M44);
    }
}
