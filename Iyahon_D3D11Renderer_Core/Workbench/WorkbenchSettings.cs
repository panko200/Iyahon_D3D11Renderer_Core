using System;
using System.ComponentModel.DataAnnotations;
using System.Numerics;
using System.Runtime.InteropServices;
using Iyahon_D3D11Renderer_Core.Cycles;
using Iyahon_D3D11Renderer_Core.Lighting;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Workbench;

public enum WorkbenchLightingMode
{
    [Display(Name = "スタジオ（Studio）")]
    Studio = 0,

    [Display(Name = "マットキャップ（MatCap）")]
    MatCap = 1,

    [Display(Name = "フラット（Flat / 無陰影）")]
    Flat = 2,
}

public enum WorkbenchStudioPreset
{
    [Display(Name = "デフォルト（標準スタジオ）")]
    Default = 0,

    [Display(Name = "アウトドア（自然光）")]
    Outdoor = 1,

    [Display(Name = "リムライト（強輪郭光）")]
    Rim = 2,

    [Display(Name = "ソフト（柔らかクレイ）")]
    Soft = 3,

    [Display(Name = "ペイント（鮮やか均一）")]
    Paint = 4,

    [Display(Name = "シーン光源を使用")]
    SceneLights = 5,
}

public enum WorkbenchMatCapPreset
{
    [Display(Name = "クレイ（標準粘土）")]
    Clay = 0,

    [Display(Name = "ダーククレイ（暗灰モデリング）")]
    BasicDark = 1,

    [Display(Name = "セラミック（光沢陶器）")]
    Ceramic = 2,

    [Display(Name = "パール（真珠光沢）")]
    Pearl = 3,

    [Display(Name = "クローム（金属鏡面）")]
    Chrome = 4,

    [Display(Name = "レッドワックス（彫刻用ワックス）")]
    RedWax = 5,

    [Display(Name = "ジェイド（翡翠・SSS風）")]
    Jade = 6,

    [Display(Name = "トゥーン（アニメ調セル）")]
    Toon = 7,

    [Display(Name = "法線チェック（Normal）")]
    Normal = 8,

    [Display(Name = "カスタム画像（PNG/JPG等）")]
    Custom = 9,
}

public enum WorkbenchColorMode
{
    [Display(Name = "テクスチャ / マテリアル")]
    Texture = 0,

    [Display(Name = "単色（クレイ単色）")]
    Single = 1,

    [Display(Name = "ランダム（オブジェクト別色分け）")]
    ObjectRandom = 2,

    [Display(Name = "法線カラー（Normal）")]
    Normal = 3,
}

public enum WorkbenchCavityType
{
    [Display(Name = "両方（スクリーン曲率＋ワールドAO）")]
    Both = 0,

    [Display(Name = "スクリーン（稜線/谷の曲率）")]
    Screen = 1,

    [Display(Name = "ワールド（隙間アンビエント遮蔽）")]
    World = 2,
}

public enum WorkbenchBackgroundMode
{
    [Display(Name = "透過（YMM4標準）")]
    Transparent = 0,

    [Display(Name = "単色背景（Blender風スタジオ）")]
    SolidColor = 1,

    [Display(Name = "スカイボックス（環境マップ）")]
    Skybox = 2,
}

public struct WorkbenchRenderParams
{
    public bool Enabled;
    public WorkbenchLightingMode LightingMode;
    public WorkbenchStudioPreset StudioPreset;
    public float StudioRotationDeg;
    public bool EnableSpecular;
    public WorkbenchMatCapPreset MatCapPreset;
    public string? MatCapCustomPath;
    public bool FlipMatCap;
    public WorkbenchColorMode ColorMode;
    public Vector3 SingleColorLinear;
    public bool EnableShadow;
    public float ShadowIntensity;
    public bool EnableCavity;
    public WorkbenchCavityType CavityType;
    public float CavityRidge;
    public float CavityValley;
    public bool EnableOutline;
    public Vector3 OutlineColorLinear;
    public float OutlineThickness;
    public float XRayAlpha;
    public WorkbenchBackgroundMode BackgroundMode;
    public Vector3 BackgroundColorLinear;

    public static float SrgbToLinearChannel(float x)
    {
        x = Math.Clamp(x, 0f, 1f);
        return x <= 0.04045f ? x / 12.92f : MathF.Pow((x + 0.055f) / 1.055f, 2.4f);
    }

    public static Vector3 ColorToLinear(System.Windows.Media.Color c)
    {
        return new Vector3(
            SrgbToLinearChannel(c.R / 255f),
            SrgbToLinearChannel(c.G / 255f),
            SrgbToLinearChannel(c.B / 255f));
    }

    public static Vector3 ComputeRandomObjectColorLinear(int seed)
    {
        uint u = (uint)seed;
        u ^= u >> 16;
        u *= 0x85EBCA6Bu;
        u ^= u >> 13;
        u *= 0xC2B2AE35u;
        u ^= u >> 16;

        float h = (u & 0xFFFFu) / 65536f;
        h = (h + (float)((seed & 0xFF) * 0.61803398875)) % 1f;
        if (h < 0f) h += 1f;
        float s = 0.52f + ((u >> 16) & 0xFFu) / 255f * 0.16f;
        float v = 0.80f + ((u >> 24) & 0xFFu) / 255f * 0.12f;

        float h6 = h * 6f;
        int sector = (int)MathF.Floor(h6) % 6;
        float f = h6 - MathF.Floor(h6);
        float p = v * (1f - s);
        float q = v * (1f - f * s);
        float t = v * (1f - (1f - f) * s);

        (float r, float g, float b) = sector switch
        {
            0 => (v, t, p),
            1 => (q, v, p),
            2 => (p, v, t),
            3 => (p, q, v),
            4 => (t, p, v),
            _ => (v, p, q),
        };

        return new Vector3(
            SrgbToLinearChannel(r),
            SrgbToLinearChannel(g),
            SrgbToLinearChannel(b));
    }

    public static WorkbenchRenderParams Resolve(in EnvironmentParameters environment)
    {
        var settings = D3D11RendererSettings.Default;
        RenderEngineMode effectiveEngine = environment.OverrideRenderEngine
            ? environment.RenderEngine
            : settings.RenderEngine;

        if (effectiveEngine != RenderEngineMode.Workbench)
            return default;

        if (environment.OverrideRenderEngine && environment.RenderEngine == RenderEngineMode.Workbench)
        {
            return new WorkbenchRenderParams
            {
                Enabled = true,
                LightingMode = environment.WorkbenchLighting,
                StudioPreset = environment.WorkbenchStudioPreset,
                StudioRotationDeg = environment.WorkbenchStudioRotation,
                EnableSpecular = environment.WorkbenchEnableSpecular,
                MatCapPreset = environment.WorkbenchMatCapPreset,
                MatCapCustomPath = environment.WorkbenchMatCapCustomPath,
                FlipMatCap = environment.WorkbenchFlipMatCap,
                ColorMode = environment.WorkbenchColorMode,
                SingleColorLinear = environment.WorkbenchSingleColorLinear,
                EnableShadow = environment.WorkbenchEnableShadow,
                ShadowIntensity = Math.Clamp(environment.WorkbenchShadowIntensity, 0f, 1f),
                EnableCavity = environment.WorkbenchEnableCavity,
                CavityType = environment.WorkbenchCavityType,
                CavityRidge = Math.Clamp(environment.WorkbenchCavityRidge, 0f, 2.5f),
                CavityValley = Math.Clamp(environment.WorkbenchCavityValley, 0f, 2.5f),
                EnableOutline = environment.WorkbenchEnableOutline,
                OutlineColorLinear = environment.WorkbenchOutlineColorLinear,
                OutlineThickness = Math.Clamp(environment.WorkbenchOutlineThickness, 0.5f, 100.0f),
                XRayAlpha = Math.Clamp(environment.WorkbenchXRayAlpha, 0.05f, 1.0f),
                BackgroundMode = environment.WorkbenchBackgroundMode,
                BackgroundColorLinear = environment.WorkbenchBackgroundColorLinear,
            };
        }

        return new WorkbenchRenderParams
        {
            Enabled = true,
            LightingMode = settings.WorkbenchLighting,
            StudioPreset = settings.WorkbenchStudioPreset,
            StudioRotationDeg = (float)settings.WorkbenchStudioRotation,
            EnableSpecular = settings.WorkbenchEnableSpecular,
            MatCapPreset = settings.WorkbenchMatCapPreset,
            MatCapCustomPath = string.IsNullOrWhiteSpace(settings.WorkbenchMatCapPath) ? null : settings.WorkbenchMatCapPath,
            FlipMatCap = settings.WorkbenchFlipMatCap,
            ColorMode = settings.WorkbenchColorMode,
            SingleColorLinear = ColorToLinear(settings.WorkbenchSingleColor),
            EnableShadow = settings.WorkbenchEnableShadow,
            ShadowIntensity = Math.Clamp((float)settings.WorkbenchShadowIntensity, 0f, 1f),
            EnableCavity = settings.WorkbenchEnableCavity,
            CavityType = settings.WorkbenchCavityType,
            CavityRidge = Math.Clamp((float)settings.WorkbenchCavityRidge, 0f, 2.5f),
            CavityValley = Math.Clamp((float)settings.WorkbenchCavityValley, 0f, 2.5f),
            EnableOutline = settings.WorkbenchEnableOutline,
            OutlineColorLinear = ColorToLinear(settings.WorkbenchOutlineColor),
            OutlineThickness = Math.Clamp((float)settings.WorkbenchOutlineThickness, 0.5f, 100.0f),
            XRayAlpha = Math.Clamp((float)settings.WorkbenchXRayAlpha, 0.05f, 1.0f),
            BackgroundMode = settings.WorkbenchBackgroundMode,
            BackgroundColorLinear = ColorToLinear(settings.WorkbenchBackgroundColor),
        };
    }
}

/// <summary>
/// CbWorkbench constant buffer (PS register b2, 80 bytes = 5 x float4).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CbWorkbench
{
    public Vector4 WbParams0;          // x=Enabled, y=LightingMode, z=ColorMode, w=StudioPreset
    public Vector4 WbParams1;          // x=StudioRotRad, y=EnableSpecular, z=MatCapPreset, w=FlipMatCap
    public Vector4 WbParams2;          // x=EnableShadow, y=ShadowIntensity, z=HasCustomMatCap, w=ObjectIdLo
    public Vector4 WbSingleOrObjColor; // xyz=linear color, w=ObjectIdHi
    public Vector4 WbExtra;            // x=Is2DQuad, y=XRayAlpha, z=0, w=0
}
