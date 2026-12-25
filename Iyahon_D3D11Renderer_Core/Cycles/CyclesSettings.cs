using System;
using System.ComponentModel.DataAnnotations;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Cycles;

public enum RenderEngineMode
{
    [Display(Name = "EEVEE（リアルタイム・高速）")]
    Eevee = 0,

    [Display(Name = "Cycles（物理パストレーシング・高画質）")]
    Cycles = 1,

    [Display(Name = "Workbench（超軽量・MatCap/スタジオ/フラット・Cavity/輪郭線）")]
    Workbench = 2,
}

public enum CyclesPreviewScale
{
    [Display(Name = "100%（原寸・高精細）")]
    Full = 100,

    [Display(Name = "75%（バランス）")]
    Scale75 = 75,

    [Display(Name = "50%（高速プレビュー）")]
    Half = 50,
}

public enum CyclesDenoiserMode
{
    [Display(Name = "GPU A-Trous SVGF（内蔵・高速）")]
    ATrousSvgf = 0,

    [Display(Name = "OIDN 自動（OpenImageDenoise 導入時優先）")]
    OidnAuto = 1,

    [Display(Name = "OIDN（書き出し時のみ / 編集時はSVGF）")]
    OidnExportOnly = 2,
}

public enum CyclesTraceBackendMode
{
    [Display(Name = "自動（DXR 1.1 RTコア優先 / 非対応時はD3D11）")]
    AutoDxr = 0,

    [Display(Name = "D3D11 Compute (BVH2) 固定")]
    ForceD3D11 = 1,
}

public struct CyclesRenderParams
{
    public bool Enabled;
    public int PreviewSamples;
    public int RenderSamples;
    public int MaxBounces;
    public bool EnableDenoise;
    public float ClampIndirect;
    public float DenoiseStrength;
    public CyclesPreviewScale PreviewScale;
    public bool IsExporting;
    public long FrameIndex;
    public int MaxDiffuseBounces;
    public int MaxGlossyBounces;
    public int MaxTransmissionBounces;
    public int MaxTransparentBounces;
    public float FilterGlossy;
    public float NoiseThreshold;
    public bool TransparentGlass;
    public CyclesDenoiserMode DenoiserMode;
    public string? OidnDllPath;
    public bool LockNoiseSeed;
    public float TemporalStabilize;
    public bool EnableMotionBlur;
    public float MotionBlurShutter;
    public System.Numerics.Matrix4x4? PrevCameraMatrixOverride;
    public CyclesTraceBackendMode TraceBackendMode;

    public readonly int ActiveSampleCount => Math.Clamp(IsExporting ? RenderSamples : PreviewSamples, 1, 1024);
}
