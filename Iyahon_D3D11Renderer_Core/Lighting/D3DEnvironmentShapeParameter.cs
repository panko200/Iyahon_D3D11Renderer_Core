using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Numerics;
using System.Windows.Media;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.ItemEditor.CustomVisibilityAttributes;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Shape;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Settings;
using Iyahon_D3D11Renderer_Core.Cycles;
using Iyahon_D3D11Renderer_Core.Workbench;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Lighting;

/// <summary>
/// D3D11環境のパラメータ。
/// HDRI環境マップ／スカイボックス／IBL・環境光／フォグ／ゴッドレイをタイムライン上でアニメーション制御する。
/// </summary>
internal class D3DEnvironmentShapeParameter : ShapeParameterBase
{
    private const string EnvFileFilter = "*.hdr;*.pic;*.png;*.jpg;*.jpeg;*.dds;*.bmp;*.tif;*.tiff;*.tga";

    // ── 座標系 ──

    [Display(GroupName = "座標系", Name = "Blender軸", Description = "ONにすると、この環境アイテムがある区間ではD3D11空間の座標軸・回転・3DビューポートをBlender準拠（+X=右, +Y=奥, +Z=上）に切り替えます。")]
    [ToggleSlider]
    public bool UseBlenderAxis
    {
        get => useBlenderAxis;
        set
        {
            if (Set(ref useBlenderAxis, value))
            {
                DepthSortVideoPlayerPatch.SetTimelineChanged();
                CameraPath.D3DCameraPathViewportBridge.NotifyPropertyEdited();
            }
        }
    }
    private bool useBlenderAxis = false;

    // ── レンダリングエンジン (EEVEE / Cycles / Workbench) ──

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "エンジン上書き", Description = "ONにするとグローバル設定の代わりにこのアイテム区間のレンダリングエンジン（EEVEE / Cycles / Workbench）と描画設定を上書きします。")]
    [ToggleSlider]
    public bool OverrideRenderEngine
    {
        get => overrideRenderEngine;
        set
        {
            if (Set(ref overrideRenderEngine, value))
                NotifyRenderEngineVisibility();
        }
    }
    private bool overrideRenderEngine = false;

    public bool IsCyclesOverride => OverrideRenderEngine && RenderEngine == RenderEngineMode.Cycles;
    public bool IsWorkbenchOverride => OverrideRenderEngine && RenderEngine == RenderEngineMode.Workbench;
    public bool IsWorkbenchStudio => IsWorkbenchOverride && WorkbenchLighting == WorkbenchLightingMode.Studio;
    public bool IsWorkbenchMatCap => IsWorkbenchOverride && WorkbenchLighting == WorkbenchLightingMode.MatCap;
    public bool IsWorkbenchMatCapCustom => IsWorkbenchMatCap && WorkbenchMatCapPreset == WorkbenchMatCapPreset.Custom;
    public bool IsWorkbenchSingleColor => IsWorkbenchOverride && WorkbenchColorMode == WorkbenchColorMode.Single;
    public bool IsWorkbenchShadowOn => IsWorkbenchOverride && WorkbenchEnableShadow;
    public bool IsWorkbenchCavityOn => IsWorkbenchOverride && WorkbenchEnableCavity;
    public bool IsWorkbenchOutlineOn => IsWorkbenchOverride && WorkbenchEnableOutline;
    public bool IsWorkbenchSolidBg => IsWorkbenchOverride && WorkbenchBackgroundMode == WorkbenchBackgroundMode.SolidColor;

    private void NotifyRenderEngineVisibility()
    {
        OnPropertyChanged(nameof(IsCyclesOverride));
        OnPropertyChanged(nameof(IsWorkbenchOverride));
        OnPropertyChanged(nameof(IsWorkbenchStudio));
        OnPropertyChanged(nameof(IsWorkbenchMatCap));
        OnPropertyChanged(nameof(IsWorkbenchMatCapCustom));
        OnPropertyChanged(nameof(IsWorkbenchSingleColor));
        OnPropertyChanged(nameof(IsWorkbenchShadowOn));
        OnPropertyChanged(nameof(IsWorkbenchCavityOn));
        OnPropertyChanged(nameof(IsWorkbenchOutlineOn));
        OnPropertyChanged(nameof(IsWorkbenchSolidBg));
    }

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "描画エンジン")]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(OverrideRenderEngine), true)]
    public RenderEngineMode RenderEngine
    {
        get => renderEngine;
        set
        {
            if (Set(ref renderEngine, value))
                NotifyRenderEngineVisibility();
        }
    }
    private RenderEngineMode renderEngine = RenderEngineMode.Eevee;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "編集サンプル数", Description = "タイムライン編集中・プレビュー時の1ピクセルあたりのパス数です。")]
    [TextBoxSlider("F0", "spp", 1, 128)]
    [Range(1, 512)]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public int CyclesPreviewSamples
    {
        get => cyclesPreviewSamples;
        set => Set(ref cyclesPreviewSamples, Math.Clamp(value, 1, 512));
    }
    private int cyclesPreviewSamples = 8;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "出力サンプル数", Description = "動画書き出し時の1ピクセルあたりのパス数です。多いほどノイズが減ります。")]
    [TextBoxSlider("F0", "spp", 1, 512)]
    [Range(1, 1024)]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public int CyclesRenderSamples
    {
        get => cyclesRenderSamples;
        set => Set(ref cyclesRenderSamples, Math.Clamp(value, 1, 1024));
    }
    private int cyclesRenderSamples = 64;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "最大バウンス回数", Description = "光の最大反射・屈折回数です。ガラスや間接光を豊かにする場合は4〜8推奨。")]
    [TextBoxSlider("F0", "回", 1, 12)]
    [Range(1, 12)]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public int CyclesMaxBounces
    {
        get => cyclesMaxBounces;
        set => Set(ref cyclesMaxBounces, Math.Clamp(value, 1, 12));
    }
    private int cyclesMaxBounces = 4;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "デノイズ", Description = "パストレーシング特有の粒子ノイズを法線・アルベドエッジ保持ウェーブレットフィルタで滑らかに除去します。")]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public bool CyclesEnableDenoise
    {
        get => cyclesEnableDenoise;
        set => Set(ref cyclesEnableDenoise, value);
    }
    private bool cyclesEnableDenoise = true;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "間接光上限", Description = "ファイアフライ（白い点ノイズ）を抑えるための間接光の輝度上限です。")]
    [TextBoxSlider("F1", "", 0, 50)]
    [Range(0, 100)]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public double CyclesClampIndirect
    {
        get => cyclesClampIndirect;
        set => Set(ref cyclesClampIndirect, Math.Clamp(value, 0.0, 100.0));
    }
    private double cyclesClampIndirect = 10.0;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "プレビュー解像度")]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public CyclesPreviewScale CyclesPreviewScale
    {
        get => cyclesPreviewScale;
        set => Set(ref cyclesPreviewScale, value);
    }
    private CyclesPreviewScale cyclesPreviewScale = CyclesPreviewScale.Full;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "拡散バウンス")]
    [TextBoxSlider("F0", "回", 0, 12)]
    [Range(0, 12)]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public int CyclesMaxDiffuseBounces
    {
        get => cyclesMaxDiffuseBounces;
        set => Set(ref cyclesMaxDiffuseBounces, Math.Clamp(value, 0, 12));
    }
    private int cyclesMaxDiffuseBounces = 4;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "光沢バウンス")]
    [TextBoxSlider("F0", "回", 0, 12)]
    [Range(0, 12)]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public int CyclesMaxGlossyBounces
    {
        get => cyclesMaxGlossyBounces;
        set => Set(ref cyclesMaxGlossyBounces, Math.Clamp(value, 0, 12));
    }
    private int cyclesMaxGlossyBounces = 4;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "透過バウンス")]
    [TextBoxSlider("F0", "回", 0, 16)]
    [Range(0, 16)]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public int CyclesMaxTransmissionBounces
    {
        get => cyclesMaxTransmissionBounces;
        set => Set(ref cyclesMaxTransmissionBounces, Math.Clamp(value, 0, 16));
    }
    private int cyclesMaxTransmissionBounces = 8;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "透明バウンス")]
    [TextBoxSlider("F0", "回", 1, 128)]
    [Range(1, 128)]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public int CyclesMaxTransparentBounces
    {
        get => cyclesMaxTransparentBounces;
        set => Set(ref cyclesMaxTransparentBounces, Math.Clamp(value, 1, 128));
    }
    private int cyclesMaxTransparentBounces = 32;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "光沢ノイズ抑制")]
    [TextBoxSlider("F2", "", 0, 5)]
    [Range(0, 10)]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public double CyclesFilterGlossy
    {
        get => cyclesFilterGlossy;
        set => Set(ref cyclesFilterGlossy, Math.Clamp(value, 0.0, 10.0));
    }
    private double cyclesFilterGlossy = 1.0;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "ノイズ閾値")]
    [TextBoxSlider("F3", "", 0, 0.1)]
    [Range(0, 0.2)]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public double CyclesNoiseThreshold
    {
        get => cyclesNoiseThreshold;
        set => Set(ref cyclesNoiseThreshold, Math.Clamp(value, 0.0, 0.2));
    }
    private double cyclesNoiseThreshold = 0.015;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "透過ガラス背景")]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public bool CyclesTransparentGlass
    {
        get => cyclesTransparentGlass;
        set => Set(ref cyclesTransparentGlass, value);
    }
    private bool cyclesTransparentGlass = false;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "デノイズ方式")]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public CyclesDenoiserMode CyclesDenoiserMode
    {
        get => cyclesDenoiserMode;
        set => Set(ref cyclesDenoiserMode, value);
    }
    private CyclesDenoiserMode cyclesDenoiserMode = CyclesDenoiserMode.OidnAuto;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "ノイズ固定")]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public bool CyclesLockNoiseSeed
    {
        get => cyclesLockNoiseSeed;
        set => Set(ref cyclesLockNoiseSeed, value);
    }
    private bool cyclesLockNoiseSeed = true;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "時間方向安定化")]
    [TextBoxSlider("F2", "", 0, 0.90)]
    [Range(0, 0.90)]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public double CyclesTemporalStabilize
    {
        get => cyclesTemporalStabilize;
        set => Set(ref cyclesTemporalStabilize, Math.Clamp(value, 0.0, 0.90));
    }
    private double cyclesTemporalStabilize = 0.45;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "モーションブラー")]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public bool CyclesEnableMotionBlur
    {
        get => cyclesEnableMotionBlur;
        set => Set(ref cyclesEnableMotionBlur, value);
    }
    private bool cyclesEnableMotionBlur = false;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "シャッター長")]
    [TextBoxSlider("F2", "", 0, 1)]
    [Range(0, 1)]
    [ShowPropertyEditorWhen(nameof(IsCyclesOverride), true)]
    public double CyclesMotionBlurShutter
    {
        get => cyclesMotionBlurShutter;
        set => Set(ref cyclesMotionBlurShutter, Math.Clamp(value, 0.0, 1.0));
    }
    private double cyclesMotionBlurShutter = 0.5;

    // ── Workbench 設定 ──

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "ライティング")]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchOverride), true)]
    public WorkbenchLightingMode WorkbenchLighting
    {
        get => workbenchLighting;
        set
        {
            if (Set(ref workbenchLighting, value))
                NotifyRenderEngineVisibility();
        }
    }
    private WorkbenchLightingMode workbenchLighting = WorkbenchLightingMode.Studio;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "スタジオ種類")]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchStudio), true)]
    public WorkbenchStudioPreset WorkbenchStudioPreset
    {
        get => workbenchStudioPreset;
        set => Set(ref workbenchStudioPreset, value);
    }
    private WorkbenchStudioPreset workbenchStudioPreset = WorkbenchStudioPreset.Default;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "スタジオ回転")]
    [AnimationSlider("F1", "°", 0, 360)]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchStudio), true)]
    public Animation WorkbenchStudioRotation { get; } = new Animation(0.0, -36000.0, 36000.0);

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "ハイライト")]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchStudio), true)]
    public bool WorkbenchEnableSpecular
    {
        get => workbenchEnableSpecular;
        set => Set(ref workbenchEnableSpecular, value);
    }
    private bool workbenchEnableSpecular = true;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "MatCap種類")]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchMatCap), true)]
    public WorkbenchMatCapPreset WorkbenchMatCapPreset
    {
        get => workbenchMatCapPreset;
        set
        {
            if (Set(ref workbenchMatCapPreset, value))
                NotifyRenderEngineVisibility();
        }
    }
    private WorkbenchMatCapPreset workbenchMatCapPreset = WorkbenchMatCapPreset.Clay;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "MatCap画像")]
    [FileSelector(FileGroupType.None, CustomFilterName = "画像ファイル", CustomFilterValue = "*.png;*.jpg;*.jpeg;*.bmp;*.tga;*.tif;*.tiff;*.dds")]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchMatCapCustom), true)]
    public string WorkbenchMatCapPath
    {
        get => workbenchMatCapPath;
        set => Set(ref workbenchMatCapPath, value ?? string.Empty);
    }
    private string workbenchMatCapPath = string.Empty;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "MatCap反転")]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchMatCap), true)]
    public bool WorkbenchFlipMatCap
    {
        get => workbenchFlipMatCap;
        set => Set(ref workbenchFlipMatCap, value);
    }
    private bool workbenchFlipMatCap = false;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "カラー方式")]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchOverride), true)]
    public WorkbenchColorMode WorkbenchColorMode
    {
        get => workbenchColorMode;
        set
        {
            if (Set(ref workbenchColorMode, value))
                NotifyRenderEngineVisibility();
        }
    }
    private WorkbenchColorMode workbenchColorMode = WorkbenchColorMode.Texture;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "単色カラー")]
    [ColorPicker]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchSingleColor), true)]
    public Color WorkbenchSingleColor
    {
        get => workbenchSingleColor;
        set => Set(ref workbenchSingleColor, value);
    }
    private Color workbenchSingleColor = Color.FromRgb(220, 220, 220);

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "シャドウ")]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchOverride), true)]
    public bool WorkbenchEnableShadow
    {
        get => workbenchEnableShadow;
        set
        {
            if (Set(ref workbenchEnableShadow, value))
                NotifyRenderEngineVisibility();
        }
    }
    private bool workbenchEnableShadow = true;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "影の濃さ")]
    [AnimationSlider("F2", "", 0, 1)]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchShadowOn), true)]
    public Animation WorkbenchShadowIntensity { get; } = new Animation(0.50, 0.0, 1.0);

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "Cavity有効")]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchOverride), true)]
    public bool WorkbenchEnableCavity
    {
        get => workbenchEnableCavity;
        set
        {
            if (Set(ref workbenchEnableCavity, value))
                NotifyRenderEngineVisibility();
        }
    }
    private bool workbenchEnableCavity = true;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "Cavity方式")]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchCavityOn), true)]
    public WorkbenchCavityType WorkbenchCavityType
    {
        get => workbenchCavityType;
        set => Set(ref workbenchCavityType, value);
    }
    private WorkbenchCavityType workbenchCavityType = WorkbenchCavityType.Both;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "稜線の強さ")]
    [AnimationSlider("F2", "", 0, 2.5)]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchCavityOn), true)]
    public Animation WorkbenchCavityRidge { get; } = new Animation(0.80, 0.0, 2.5);

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "谷の強さ")]
    [AnimationSlider("F2", "", 0, 2.5)]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchCavityOn), true)]
    public Animation WorkbenchCavityValley { get; } = new Animation(0.90, 0.0, 2.5);

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "輪郭線有効")]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchOverride), true)]
    public bool WorkbenchEnableOutline
    {
        get => workbenchEnableOutline;
        set
        {
            if (Set(ref workbenchEnableOutline, value))
                NotifyRenderEngineVisibility();
        }
    }
    private bool workbenchEnableOutline = false;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "輪郭線の色")]
    [ColorPicker]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchOutlineOn), true)]
    public Color WorkbenchOutlineColor
    {
        get => workbenchOutlineColor;
        set => Set(ref workbenchOutlineColor, value);
    }
    private Color workbenchOutlineColor = Color.FromRgb(26, 26, 26);

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "輪郭線の太さ")]
    [AnimationSlider("F1", "px", 0.5, 100.0)]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchOutlineOn), true)]
    public Animation WorkbenchOutlineThickness { get; } = new Animation(1.5, 0.5, 100.0);

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "X-Ray透明度")]
    [AnimationSlider("F2", "", 0.05, 1.0)]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchOverride), true)]
    public Animation WorkbenchXRayAlpha { get; } = new Animation(1.0, 0.05, 1.0);

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "背景モード")]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchOverride), true)]
    public WorkbenchBackgroundMode WorkbenchBackgroundMode
    {
        get => workbenchBackgroundMode;
        set
        {
            if (Set(ref workbenchBackgroundMode, value))
                NotifyRenderEngineVisibility();
        }
    }
    private WorkbenchBackgroundMode workbenchBackgroundMode = WorkbenchBackgroundMode.Transparent;

    [Display(GroupName = "レンダリングエンジン (EEVEE / Cycles / Workbench)", Name = "背景色")]
    [ColorPicker]
    [ShowPropertyEditorWhen(nameof(IsWorkbenchSolidBg), true)]
    public Color WorkbenchBackgroundColor
    {
        get => workbenchBackgroundColor;
        set => Set(ref workbenchBackgroundColor, value);
    }
    private Color workbenchBackgroundColor = Color.FromRgb(56, 56, 56);

    // ── HDRI環境マップ (IBL) ──

    [Display(GroupName = "HDRI環境マップ (IBL)", Name = "環境マップ上書", Description = "ONにするとグローバル設定の代わりにこのアイテムのHDRI環境マップ・スカイボックス設定を使用します。")]
    [ToggleSlider]
    public bool OverrideEnvironmentMap
    {
        get => overrideEnvironmentMap;
        set => Set(ref overrideEnvironmentMap, value);
    }
    private bool overrideEnvironmentMap = true;

    [Display(GroupName = "HDRI環境マップ (IBL)", Name = "HDRI画像", Description = "360° Equirectangular 形式の .hdr / .dds / .png / .jpg 等を指定します（未指定でスタジオIBL）。")]
    [FileSelector(FileGroupType.None, CustomFilterName = "HDRI / 画像ファイル", CustomFilterValue = EnvFileFilter)]
    [ShowPropertyEditorWhen(nameof(OverrideEnvironmentMap), true)]
    public string EnvironmentMapPath
    {
        get => environmentMapPath;
        set => Set(ref environmentMapPath, value ?? string.Empty);
    }
    private string environmentMapPath = string.Empty;

    [Display(GroupName = "HDRI環境マップ (IBL)", Name = "水平回転")]
    [AnimationSlider("F1", "°", 0, 360)]
    [ShowPropertyEditorWhen(nameof(OverrideEnvironmentMap), true)]
    public Animation EnvironmentRotation { get; } = new Animation(0.0, -36000.0, 36000.0);

    [Display(GroupName = "HDRI環境マップ (IBL)", Name = "明るさ倍率")]
    [AnimationSlider("F2", "", 0.1, 5.0)]
    [ShowPropertyEditorWhen(nameof(OverrideEnvironmentMap), true)]
    public Animation EnvironmentExposure { get; } = new Animation(1.0, 0.0, 10.0);

    [Display(GroupName = "HDRI環境マップ (IBL)", Name = "環境反射強度", Description = "HDRIの鏡面映り込み（反射）の強さ倍率です。背景のスカイボックスや環境光を変えずに、モデルへの映り込みだけを抑えたい場合は下げてください（0で反射オフ）。")]
    [AnimationSlider("F2", "", 0.0, 2.0)]
    [ShowPropertyEditorWhen(nameof(OverrideEnvironmentMap), true)]
    public Animation EnvironmentReflectionIntensity { get; } = new Animation(1.0, 0.0, 5.0);

    [Display(GroupName = "HDRI環境マップ (IBL)", Name = "スカイボックス", Description = "ONにすると背景に360°環境マップ（未指定時は手続き型空背景）を不透明描画します。")]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(OverrideEnvironmentMap), true)]
    public bool ShowSkybox
    {
        get => showSkybox;
        set => Set(ref showSkybox, value);
    }
    private bool showSkybox = false;

    [Display(GroupName = "HDRI環境マップ (IBL)", Name = "背景ぼかし")]
    [AnimationSlider("F0", "%", 0, 100)]
    [ShowPropertyEditorWhen(nameof(OverrideEnvironmentMap), true)]
    public Animation SkyboxBlur { get; } = new Animation(0.0, 0.0, 100.0);

    // ── 環境光・IBL・空色 ──

    [Display(GroupName = "環境光・IBL・空色", Name = "環境光を上書き", Description = "ONにするとIBL強度・アンビエント強度・手続き型空色をこのアイテムで制御します。")]
    [ToggleSlider]
    public bool OverrideIblAndAmbient
    {
        get => overrideIblAndAmbient;
        set => Set(ref overrideIblAndAmbient, value);
    }
    private bool overrideIblAndAmbient = false;

    [Display(GroupName = "環境光・IBL・空色", Name = "IBL 強度")]
    [AnimationSlider("F2", "", 0, 2)]
    [ShowPropertyEditorWhen(nameof(OverrideIblAndAmbient), true)]
    public Animation IblIntensity { get; } = new Animation(0.65, 0.0, 5.0);

    [Display(GroupName = "環境光・IBL・空色", Name = "環境光強度")]
    [AnimationSlider("F2", "", 0, 2)]
    [ShowPropertyEditorWhen(nameof(OverrideIblAndAmbient), true)]
    public Animation AmbientIntensity { get; } = new Animation(0.30, 0.0, 5.0);

    [Display(GroupName = "環境光・IBL・空色", Name = "空の色")]
    [ColorPicker]
    [ShowPropertyEditorWhen(nameof(OverrideIblAndAmbient), true)]
    public Color SkyColor
    {
        get => skyColor;
        set => Set(ref skyColor, value);
    }
    private Color skyColor = Color.FromRgb(214, 226, 243);

    // ── 距離・高さフォグ ──

    [Display(GroupName = "距離・高さフォグ", Name = "フォグ有効")]
    [ToggleSlider]
    public bool EnableFog
    {
        get => enableFog;
        set
        {
            if (Set(ref enableFog, value))
                OnPropertyChanged(nameof(IsVolumetricFogEnabled));
        }
    }
    private bool enableFog = false;

    public bool IsVolumetricFogEnabled => EnableFog && FogMode == FogMode.Volumetric;

    [Display(GroupName = "距離・高さフォグ", Name = "フォグ方式", Description = "「指数」は自然で滑らかな遠近霧、「ボリュメトリック」は影・光源に反応する3D光筋を描画します。")]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(EnableFog), true)]
    public FogMode FogMode
    {
        get => fogMode;
        set
        {
            if (Set(ref fogMode, value))
                OnPropertyChanged(nameof(IsVolumetricFogEnabled));
        }
    }
    private FogMode fogMode = FogMode.Exponential;

    [Display(GroupName = "距離・高さフォグ", Name = "フォグの色")]
    [ColorPicker]
    [ShowPropertyEditorWhen(nameof(EnableFog), true)]
    public Color FogColor
    {
        get => fogColor;
        set => Set(ref fogColor, value);
    }
    private Color fogColor = Color.FromRgb(184, 204, 224);

    [Display(GroupName = "距離・高さフォグ", Name = "最大濃度")]
    [AnimationSlider("F0", "%", 0, 100)]
    [ShowPropertyEditorWhen(nameof(EnableFog), true)]
    public Animation FogDensity { get; } = new Animation(25.0, 0.0, 100.0);

    [Display(GroupName = "距離・高さフォグ", Name = "開始距離")]
    [AnimationSlider("F0", "px", 0, 10000)]
    [ShowPropertyEditorWhen(nameof(EnableFog), true)]
    public Animation FogStart { get; } = new Animation(800.0, 0.0, 20000.0);

    [Display(GroupName = "距離・高さフォグ", Name = "最大距離")]
    [AnimationSlider("F0", "px", 100, 20000)]
    [ShowPropertyEditorWhen(nameof(EnableFog), true)]
    public Animation FogEnd { get; } = new Animation(4000.0, 100.0, 50000.0);

    [Display(GroupName = "距離・高さフォグ", Name = "高さフォグ倍率", Description = "Y座標が低い位置（床面付近）ほど霧を濃くする割合です。")]
    [AnimationSlider("F0", "%", 0, 100)]
    [ShowPropertyEditorWhen(nameof(EnableFog), true)]
    public Animation HeightFogStrength { get; } = new Animation(0.0, 0.0, 100.0);

    [Display(GroupName = "距離・高さフォグ", Name = "基準高さ Y")]
    [AnimationSlider("F0", "px", -2000, 2000)]
    [ShowPropertyEditorWhen(nameof(EnableFog), true)]
    public Animation HeightFogBaseY { get; } = new Animation(300.0, -5000.0, 5000.0);

    [Display(GroupName = "距離・高さフォグ", Name = "高さ減衰距離", Description = "基準高さから上方向に霧が薄まるスケール（px）です。")]
    [AnimationSlider("F0", "px", 50, 2000)]
    [ShowPropertyEditorWhen(nameof(EnableFog), true)]
    public Animation HeightFogFalloff { get; } = new Animation(400.0, 30.0, 5000.0);

    [Display(GroupName = "距離・高さフォグ", Name = "光の散乱", Description = "光源方向を見たときに霧が光って滲む散乱効果の強さです。")]
    [AnimationSlider("F0", "%", 0, 300)]
    [ShowPropertyEditorWhen(nameof(EnableFog), true)]
    public Animation FogScattering { get; } = new Animation(50.0, 0.0, 300.0);

    [Display(GroupName = "距離・高さフォグ", Name = "散乱指向性", Description = "値が大きいほど光源の周囲に鋭い光の滲みが出ます。")]
    [AnimationSlider("F2", "", -0.5, 0.95)]
    [ShowPropertyEditorWhen(nameof(EnableFog), true)]
    public Animation FogAnisotropy { get; } = new Animation(0.65, -0.5, 0.95);

    [Display(GroupName = "距離・高さフォグ", Name = "背景適用率", Description = "背景（スカイボックスや透過背景）に霧を馴染ませる割合です。")]
    [AnimationSlider("F0", "%", 0, 100)]
    [ShowPropertyEditorWhen(nameof(EnableFog), true)]
    public Animation FogBackgroundBlend { get; } = new Animation(70.0, 0.0, 100.0);

    // ── ボリュメトリックフォグ ──

    [Display(GroupName = "ボリュメトリックフォグ", Name = "光筋の強さ", Description = "3Dレイマーチで光源と影から発生する立体的な光筋の明るさです。")]
    [AnimationSlider("F0", "%", 0, 500)]
    [ShowPropertyEditorWhen(nameof(IsVolumetricFogEnabled), true)]
    public Animation VolumetricIntensity { get; } = new Animation(100.0, 0.0, 500.0);

    [Display(GroupName = "ボリュメトリックフォグ", Name = "最大距離")]
    [AnimationSlider("F0", "px", 200, 20000)]
    [ShowPropertyEditorWhen(nameof(IsVolumetricFogEnabled), true)]
    public Animation VolumetricMaxDistance { get; } = new Animation(4000.0, 200.0, 20000.0);

    [Display(GroupName = "ボリュメトリックフォグ", Name = "サンプリング品質")]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(IsVolumetricFogEnabled), true)]
    public VolumetricFogQuality VolumetricQuality
    {
        get => volumetricQuality;
        set => Set(ref volumetricQuality, value);
    }
    private VolumetricFogQuality volumetricQuality = VolumetricFogQuality.Medium;

    [Display(GroupName = "ボリュメトリックフォグ", Name = "霧の揺らぎ")]
    [AnimationSlider("F0", "%", 0, 100)]
    [ShowPropertyEditorWhen(nameof(IsVolumetricFogEnabled), true)]
    public Animation VolumetricNoiseStrength { get; } = new Animation(25.0, 0.0, 100.0);

    [Display(GroupName = "ボリュメトリックフォグ", Name = "ノイズサイズ")]
    [AnimationSlider("F0", "px", 30, 3000)]
    [ShowPropertyEditorWhen(nameof(IsVolumetricFogEnabled), true)]
    public Animation VolumetricNoiseScale { get; } = new Animation(300.0, 30.0, 3000.0);

    [Display(GroupName = "ボリュメトリックフォグ", Name = "ノイズ流れ", Description = "アニメーションさせると霧がゆっくり流れます。")]
    [AnimationSlider("F0", "", -1000, 1000)]
    [ShowPropertyEditorWhen(nameof(IsVolumetricFogEnabled), true)]
    public Animation VolumetricNoiseOffset { get; } = new Animation(0.0, -10000.0, 10000.0);

    // ── ゴッドレイ（光筋） ──

    [Display(GroupName = "ゴッドレイ（光筋）", Name = "ゴッドレイ有効", Description = "画面内の光源や明るい空から光の筋を放射状に伸ばします。")]
    [ToggleSlider]
    public bool EnableGodRays
    {
        get => enableGodRays;
        set => Set(ref enableGodRays, value);
    }
    private bool enableGodRays = false;

    [Display(GroupName = "ゴッドレイ（光筋）", Name = "光筋の強さ")]
    [AnimationSlider("F0", "%", 0, 300)]
    [ShowPropertyEditorWhen(nameof(EnableGodRays), true)]
    public Animation GodRayIntensity { get; } = new Animation(60.0, 0.0, 300.0);

    [Display(GroupName = "ゴッドレイ（光筋）", Name = "減衰率")]
    [AnimationSlider("F2", "", 0.80, 0.99)]
    [ShowPropertyEditorWhen(nameof(EnableGodRays), true)]
    public Animation GodRayDecay { get; } = new Animation(0.95, 0.80, 0.99);

    [Display(GroupName = "ゴッドレイ（光筋）", Name = "散乱長さ")]
    [AnimationSlider("F2", "", 0.1, 2.0)]
    [ShowPropertyEditorWhen(nameof(EnableGodRays), true)]
    public Animation GodRayDensity { get; } = new Animation(0.90, 0.1, 2.0);

    [Display(GroupName = "ゴッドレイ（光筋）", Name = "光筋の色")]
    [ColorPicker]
    [ShowPropertyEditorWhen(nameof(EnableGodRays), true)]
    public Color GodRayColor
    {
        get => godRayColor;
        set => Set(ref godRayColor, value);
    }
    private Color godRayColor = Color.FromRgb(255, 242, 214);

    // ── 風・物理フィールド ──

    [Display(GroupName = "風・物理フィールド", Name = "共通の風有効", Description = "ONにすると、この環境アイテムが存在する時間軸区間で、髪・スカート物理（SpringBone）や D3Dパーティクル等に共通の風を適用します。")]
    [ToggleSlider]
    public bool EnableSceneWind
    {
        get => enableSceneWind;
        set
        {
            if (Set(ref enableSceneWind, value))
                DepthSortVideoPlayerPatch.SetTimelineChanged();
        }
    }
    private bool enableSceneWind = false;

    [Display(GroupName = "風・物理フィールド", Name = "風の強さ", Description = "シーン全体の風速倍率です。")]
    [AnimationSlider("F2", "", 0, 5)]
    [ShowPropertyEditorWhen(nameof(EnableSceneWind), true)]
    public Animation WindStrength { get; } = new Animation(1.0, 0.0, 10.0);

    [Display(GroupName = "風・物理フィールド", Name = "風向き (水平)", Description = "水平方向の風向きです（0°=+Z奥, 90°=+X右, 180°=-Z手前）。")]
    [AnimationSlider("F1", "°", 0, 360)]
    [ShowPropertyEditorWhen(nameof(EnableSceneWind), true)]
    public Animation WindDirection { get; } = new Animation(0.0, -36000.0, 36000.0);

    [Display(GroupName = "風・物理フィールド", Name = "風向き (上下)", Description = "上下方向の風向きです（+で吹き上げ、-で吹き下ろし）。")]
    [AnimationSlider("F1", "°", -90, 90)]
    [ShowPropertyEditorWhen(nameof(EnableSceneWind), true)]
    public Animation WindElevation { get; } = new Animation(0.0, -90.0, 90.0);

    [Display(GroupName = "風・物理フィールド", Name = "乱流の強さ", Description = "突風や渦状の揺らぎの強さです。")]
    [AnimationSlider("F2", "", 0, 2)]
    [ShowPropertyEditorWhen(nameof(EnableSceneWind), true)]
    public Animation WindTurbulence { get; } = new Animation(0.4, 0.0, 5.0);

    [Display(GroupName = "風・物理フィールド", Name = "乱流の周波数", Description = "風が変化する速さ (Hz) です。")]
    [AnimationSlider("F2", "Hz", 0.1, 5)]
    [ShowPropertyEditorWhen(nameof(EnableSceneWind), true)]
    public Animation WindTurbulenceFreq { get; } = new Animation(1.0, 0.05, 10.0);

    [Display(GroupName = "風・物理フィールド", Name = "乱流スケール", Description = "場所ごとの風向きの変化波長 (px) です。")]
    [AnimationSlider("F0", "px", 50, 1500)]
    [ShowPropertyEditorWhen(nameof(EnableSceneWind), true)]
    public Animation WindTurbulenceScale { get; } = new Animation(300.0, 20.0, 5000.0);

    // ── コンストラクタ ──

    public D3DEnvironmentShapeParameter(SharedDataStore? sharedData) : base(sharedData) { }
    public D3DEnvironmentShapeParameter() : this(null) { }

    // ── 評価メソッド ──

    public EnvironmentParameters EvaluateEnvironment(long frame, long length, int fps)
    {
        return new EnvironmentParameters
        {
            Enabled = OverrideEnvironmentMap || OverrideIblAndAmbient || UseBlenderAxis || OverrideRenderEngine || EnableSceneWind,
            OverrideEnvironmentMap = OverrideEnvironmentMap,
            EnvironmentMapPath = string.IsNullOrWhiteSpace(EnvironmentMapPath) ? null : EnvironmentMapPath,
            RotationDeg = (float)EnvironmentRotation.GetValue(frame, length, fps),
            Exposure = Math.Clamp((float)EnvironmentExposure.GetValue(frame, length, fps), 0f, 10f),
            ReflectionIntensity = Math.Clamp((float)EnvironmentReflectionIntensity.GetValue(frame, length, fps), 0f, 5f),
            ShowSkybox = ShowSkybox,
            SkyboxBlur = Math.Clamp((float)SkyboxBlur.GetValue(frame, length, fps) / 100f, 0f, 1f),
            OverrideIblAndAmbient = OverrideIblAndAmbient,
            IblIntensity = Math.Clamp((float)IblIntensity.GetValue(frame, length, fps), 0f, 5f),
            AmbientIntensity = Math.Clamp((float)AmbientIntensity.GetValue(frame, length, fps), 0f, 5f),
            SkyColorLinear = new Vector3(
                SrgbByteToLinear(SkyColor.R),
                SrgbByteToLinear(SkyColor.G),
                SrgbByteToLinear(SkyColor.B)),
            FallbackCameraMatrix = default,
            UseBlenderAxis = UseBlenderAxis,
            OverrideRenderEngine = OverrideRenderEngine,
            RenderEngine = RenderEngine,
            CyclesPreviewSamples = Math.Clamp(CyclesPreviewSamples, 1, 512),
            CyclesRenderSamples = Math.Clamp(CyclesRenderSamples, 1, 1024),
            CyclesMaxBounces = Math.Clamp(CyclesMaxBounces, 1, 12),
            CyclesEnableDenoise = CyclesEnableDenoise,
            CyclesClampIndirect = Math.Clamp((float)CyclesClampIndirect, 0f, 100f),
            CyclesPreviewScale = CyclesPreviewScale,
            CyclesMaxDiffuseBounces = Math.Clamp(CyclesMaxDiffuseBounces, 0, 12),
            CyclesMaxGlossyBounces = Math.Clamp(CyclesMaxGlossyBounces, 0, 12),
            CyclesMaxTransmissionBounces = Math.Clamp(CyclesMaxTransmissionBounces, 0, 16),
            CyclesMaxTransparentBounces = Math.Clamp(CyclesMaxTransparentBounces, 1, 128),
            CyclesFilterGlossy = Math.Clamp((float)CyclesFilterGlossy, 0f, 10f),
            CyclesNoiseThreshold = Math.Clamp((float)CyclesNoiseThreshold, 0f, 0.2f),
            CyclesTransparentGlass = CyclesTransparentGlass,
            CyclesDenoiserMode = CyclesDenoiserMode,
            CyclesLockNoiseSeed = CyclesLockNoiseSeed,
            CyclesTemporalStabilize = Math.Clamp((float)CyclesTemporalStabilize, 0f, 0.90f),
            CyclesEnableMotionBlur = CyclesEnableMotionBlur,
            CyclesMotionBlurShutter = Math.Clamp((float)CyclesMotionBlurShutter, 0f, 1f),
            WorkbenchLighting = WorkbenchLighting,
            WorkbenchStudioPreset = WorkbenchStudioPreset,
            WorkbenchStudioRotation = (float)WorkbenchStudioRotation.GetValue(frame, length, fps),
            WorkbenchEnableSpecular = WorkbenchEnableSpecular,
            WorkbenchMatCapPreset = WorkbenchMatCapPreset,
            WorkbenchMatCapCustomPath = string.IsNullOrWhiteSpace(WorkbenchMatCapPath) ? null : WorkbenchMatCapPath,
            WorkbenchFlipMatCap = WorkbenchFlipMatCap,
            WorkbenchColorMode = WorkbenchColorMode,
            WorkbenchSingleColorLinear = new Vector3(
                SrgbByteToLinear(WorkbenchSingleColor.R),
                SrgbByteToLinear(WorkbenchSingleColor.G),
                SrgbByteToLinear(WorkbenchSingleColor.B)),
            WorkbenchEnableShadow = WorkbenchEnableShadow,
            WorkbenchShadowIntensity = Math.Clamp((float)WorkbenchShadowIntensity.GetValue(frame, length, fps), 0f, 1f),
            WorkbenchEnableCavity = WorkbenchEnableCavity,
            WorkbenchCavityType = WorkbenchCavityType,
            WorkbenchCavityRidge = Math.Clamp((float)WorkbenchCavityRidge.GetValue(frame, length, fps), 0f, 2.5f),
            WorkbenchCavityValley = Math.Clamp((float)WorkbenchCavityValley.GetValue(frame, length, fps), 0f, 2.5f),
            WorkbenchEnableOutline = WorkbenchEnableOutline,
            WorkbenchOutlineColorLinear = new Vector3(
                SrgbByteToLinear(WorkbenchOutlineColor.R),
                SrgbByteToLinear(WorkbenchOutlineColor.G),
                SrgbByteToLinear(WorkbenchOutlineColor.B)),
            WorkbenchOutlineThickness = Math.Clamp((float)WorkbenchOutlineThickness.GetValue(frame, length, fps), 0.5f, 100.0f),
            WorkbenchXRayAlpha = Math.Clamp((float)WorkbenchXRayAlpha.GetValue(frame, length, fps), 0.05f, 1.0f),
            WorkbenchBackgroundMode = WorkbenchBackgroundMode,
            WorkbenchBackgroundColorLinear = new Vector3(
                SrgbByteToLinear(WorkbenchBackgroundColor.R),
                SrgbByteToLinear(WorkbenchBackgroundColor.G),
                SrgbByteToLinear(WorkbenchBackgroundColor.B)),
            PhysicsField = new ScenePhysicsField
            {
                Gravity = new Vector3(0f, -9.81f, 0f),
                TimeScale = 1f,
                Wind = new SceneWindField
                {
                    Enabled = EnableSceneWind,
                    Strength = Math.Clamp((float)WindStrength.GetValue(frame, length, fps), 0f, 10f),
                    DirectionAzimuthDeg = (float)WindDirection.GetValue(frame, length, fps),
                    DirectionElevationDeg = Math.Clamp((float)WindElevation.GetValue(frame, length, fps), -90f, 90f),
                    TurbulenceStrength = Math.Clamp((float)WindTurbulence.GetValue(frame, length, fps), 0f, 5f),
                    TurbulenceFrequency = Math.Clamp((float)WindTurbulenceFreq.GetValue(frame, length, fps), 0.05f, 10f),
                    TurbulenceScale = Math.Clamp((float)WindTurbulenceScale.GetValue(frame, length, fps), 20f, 5000f),
                    Seed = 0,
                },
            },
        };
    }

    public AtmosphereParameters EvaluateAtmosphere(long frame, long length, int fps)
    {
        float fogStart = MathF.Max(0f, (float)FogStart.GetValue(frame, length, fps));
        float fogEnd = MathF.Max(fogStart + 50f, (float)FogEnd.GetValue(frame, length, fps));

        return new AtmosphereParameters
        {
            Enabled = EnableFog || EnableGodRays,
            EnableFog = EnableFog,
            FogColor = new Vector3(
                SrgbByteToLinear(FogColor.R),
                SrgbByteToLinear(FogColor.G),
                SrgbByteToLinear(FogColor.B)),
            FogDensity = Math.Clamp((float)FogDensity.GetValue(frame, length, fps) / 100f, 0f, 1f),
            FogStart = fogStart,
            FogEnd = fogEnd,
            HeightFogStrength = Math.Clamp((float)HeightFogStrength.GetValue(frame, length, fps) / 100f, 0f, 1f),
            HeightFogBaseY = UseBlenderAxis
                ? -(float)HeightFogBaseY.GetValue(frame, length, fps)
                : (float)HeightFogBaseY.GetValue(frame, length, fps),
            FogMode = FogMode,
            HeightFogFalloff = Math.Clamp((float)HeightFogFalloff.GetValue(frame, length, fps), 30f, 5000f),
            FogScattering = Math.Clamp((float)FogScattering.GetValue(frame, length, fps) / 100f, 0f, 3f),
            FogAnisotropy = Math.Clamp((float)FogAnisotropy.GetValue(frame, length, fps), -0.5f, 0.95f),
            FogBackgroundBlend = Math.Clamp((float)FogBackgroundBlend.GetValue(frame, length, fps) / 100f, 0f, 1f),
            VolumetricIntensity = Math.Clamp((float)VolumetricIntensity.GetValue(frame, length, fps) / 100f, 0f, 5f),
            VolumetricMaxDistance = Math.Clamp((float)VolumetricMaxDistance.GetValue(frame, length, fps), 200f, 20000f),
            VolumetricStepCount = (int)VolumetricQuality,
            VolumetricNoiseStrength = Math.Clamp((float)VolumetricNoiseStrength.GetValue(frame, length, fps) / 100f, 0f, 1f),
            VolumetricNoiseScale = Math.Clamp((float)VolumetricNoiseScale.GetValue(frame, length, fps), 30f, 3000f),
            VolumetricNoiseOffset = (float)VolumetricNoiseOffset.GetValue(frame, length, fps),
            EnableGodRays = EnableGodRays,
            GodRayIntensity = Math.Clamp((float)GodRayIntensity.GetValue(frame, length, fps) / 100f, 0f, 3f),
            GodRayDecay = Math.Clamp((float)GodRayDecay.GetValue(frame, length, fps), 0.80f, 0.99f),
            GodRayDensity = Math.Clamp((float)GodRayDensity.GetValue(frame, length, fps), 0.1f, 2.0f),
            GodRayColor = new Vector3(
                SrgbByteToLinear(GodRayColor.R),
                SrgbByteToLinear(GodRayColor.G),
                SrgbByteToLinear(GodRayColor.B)),
        };
    }

    private static float SrgbByteToLinear(byte b)
    {
        float x = b / 255f;
        return x <= 0.04045f ? x / 12.92f : MathF.Pow((x + 0.055f) / 1.055f, 2.4f);
    }

    // ── IShapeParameter 実装 ──

    public override IEnumerable<string> CreateMaskExoFilter(
        int keyFrameIndex, ExoOutputDescription desc, ShapeMaskExoOutputDescription shapeMaskDesc)
        => Array.Empty<string>();

    public override IEnumerable<string> CreateShapeItemExoFilter(
        int keyFrameIndex, ExoOutputDescription desc)
        => Array.Empty<string>();

    public override IShapeSource CreateShapeSource(IGraphicsDevicesAndContext devices)
        => new D3DEnvironmentShapeSource(devices, this);

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return WorkbenchStudioRotation;
        yield return WorkbenchShadowIntensity;
        yield return WorkbenchCavityRidge;
        yield return WorkbenchCavityValley;
        yield return WorkbenchOutlineThickness;
        yield return WorkbenchXRayAlpha;
        yield return EnvironmentRotation;
        yield return EnvironmentExposure;
        yield return EnvironmentReflectionIntensity;
        yield return SkyboxBlur;
        yield return IblIntensity;
        yield return AmbientIntensity;
        yield return FogDensity;
        yield return FogStart;
        yield return FogEnd;
        yield return HeightFogStrength;
        yield return HeightFogBaseY;
        yield return HeightFogFalloff;
        yield return FogScattering;
        yield return FogAnisotropy;
        yield return FogBackgroundBlend;
        yield return VolumetricIntensity;
        yield return VolumetricMaxDistance;
        yield return VolumetricNoiseStrength;
        yield return VolumetricNoiseScale;
        yield return VolumetricNoiseOffset;
        yield return GodRayIntensity;
        yield return GodRayDecay;
        yield return GodRayDensity;
        yield return WindStrength;
        yield return WindDirection;
        yield return WindElevation;
        yield return WindTurbulence;
        yield return WindTurbulenceFreq;
        yield return WindTurbulenceScale;
    }

    protected override void LoadSharedData(SharedDataStore store)
    {
        var data = store.Load<SharedData>();
        if (data is null) return;
        data.CopyTo(this);
    }

    protected override void SaveSharedData(SharedDataStore store)
        => store.Save(new SharedData(this));

    // ── SharedData ──

    private class SharedData
    {
        public bool UseBlenderAxis { get; set; } = false;

        public bool OverrideRenderEngine { get; set; } = false;
        public RenderEngineMode RenderEngine { get; set; } = RenderEngineMode.Eevee;
        public int CyclesPreviewSamples { get; set; } = 8;
        public int CyclesRenderSamples { get; set; } = 64;
        public int CyclesMaxBounces { get; set; } = 4;
        public bool CyclesEnableDenoise { get; set; } = true;
        public double CyclesClampIndirect { get; set; } = 10.0;
        public CyclesPreviewScale CyclesPreviewScale { get; set; } = CyclesPreviewScale.Full;
        public int CyclesMaxDiffuseBounces { get; set; } = 4;
        public int CyclesMaxGlossyBounces { get; set; } = 4;
        public int CyclesMaxTransmissionBounces { get; set; } = 8;
        public int CyclesMaxTransparentBounces { get; set; } = 32;
        public double CyclesFilterGlossy { get; set; } = 1.0;
        public double CyclesNoiseThreshold { get; set; } = 0.015;
        public bool CyclesTransparentGlass { get; set; } = false;
        public CyclesDenoiserMode CyclesDenoiserMode { get; set; } = CyclesDenoiserMode.OidnAuto;
        public bool CyclesLockNoiseSeed { get; set; } = true;
        public double CyclesTemporalStabilize { get; set; } = 0.45;
        public bool CyclesEnableMotionBlur { get; set; } = false;
        public double CyclesMotionBlurShutter { get; set; } = 0.5;

        public WorkbenchLightingMode WorkbenchLighting { get; set; } = WorkbenchLightingMode.Studio;
        public WorkbenchStudioPreset WorkbenchStudioPreset { get; set; } = WorkbenchStudioPreset.Default;
        public Animation WorkbenchStudioRotation { get; } = new Animation(0.0, -36000.0, 36000.0);
        public bool WorkbenchEnableSpecular { get; set; } = true;
        public WorkbenchMatCapPreset WorkbenchMatCapPreset { get; set; } = WorkbenchMatCapPreset.Clay;
        public string WorkbenchMatCapPath { get; set; } = string.Empty;
        public bool WorkbenchFlipMatCap { get; set; } = false;
        public WorkbenchColorMode WorkbenchColorMode { get; set; } = WorkbenchColorMode.Texture;
        public Color WorkbenchSingleColor { get; set; } = Color.FromRgb(220, 220, 220);
        public bool WorkbenchEnableShadow { get; set; } = true;
        public Animation WorkbenchShadowIntensity { get; } = new Animation(0.50, 0.0, 1.0);
        public bool WorkbenchEnableCavity { get; set; } = true;
        public WorkbenchCavityType WorkbenchCavityType { get; set; } = WorkbenchCavityType.Both;
        public Animation WorkbenchCavityRidge { get; } = new Animation(0.80, 0.0, 2.5);
        public Animation WorkbenchCavityValley { get; } = new Animation(0.90, 0.0, 2.5);
        public bool WorkbenchEnableOutline { get; set; } = false;
        public Color WorkbenchOutlineColor { get; set; } = Color.FromRgb(26, 26, 26);
        public Animation WorkbenchOutlineThickness { get; } = new Animation(1.5, 0.5, 100.0);
        public Animation WorkbenchXRayAlpha { get; } = new Animation(1.0, 0.05, 1.0);
        public WorkbenchBackgroundMode WorkbenchBackgroundMode { get; set; } = WorkbenchBackgroundMode.Transparent;
        public Color WorkbenchBackgroundColor { get; set; } = Color.FromRgb(56, 56, 56);

        public bool OverrideEnvironmentMap { get; set; } = true;
        public string EnvironmentMapPath { get; set; } = string.Empty;
        public Animation EnvironmentRotation { get; } = new Animation(0.0, -36000.0, 36000.0);
        public Animation EnvironmentExposure { get; } = new Animation(1.0, 0.0, 10.0);
        public Animation EnvironmentReflectionIntensity { get; } = new Animation(1.0, 0.0, 5.0);
        public bool ShowSkybox { get; set; } = false;
        public Animation SkyboxBlur { get; } = new Animation(0.0, 0.0, 100.0);

        public bool OverrideIblAndAmbient { get; set; } = false;
        public Animation IblIntensity { get; } = new Animation(0.65, 0.0, 5.0);
        public Animation AmbientIntensity { get; } = new Animation(0.30, 0.0, 5.0);
        public Color SkyColor { get; set; } = Color.FromRgb(214, 226, 243);

        public bool EnableFog { get; set; } = false;
        public FogMode FogMode { get; set; } = FogMode.Exponential;
        public Color FogColor { get; set; } = Color.FromRgb(184, 204, 224);
        public Animation FogDensity { get; } = new Animation(25.0, 0.0, 100.0);
        public Animation FogStart { get; } = new Animation(800.0, 0.0, 20000.0);
        public Animation FogEnd { get; } = new Animation(4000.0, 100.0, 50000.0);
        public Animation HeightFogStrength { get; } = new Animation(0.0, 0.0, 100.0);
        public Animation HeightFogBaseY { get; } = new Animation(300.0, -5000.0, 5000.0);
        public Animation HeightFogFalloff { get; } = new Animation(400.0, 30.0, 5000.0);
        public Animation FogScattering { get; } = new Animation(50.0, 0.0, 300.0);
        public Animation FogAnisotropy { get; } = new Animation(0.65, -0.5, 0.95);
        public Animation FogBackgroundBlend { get; } = new Animation(70.0, 0.0, 100.0);
        public Animation VolumetricIntensity { get; } = new Animation(100.0, 0.0, 500.0);
        public Animation VolumetricMaxDistance { get; } = new Animation(4000.0, 200.0, 20000.0);
        public VolumetricFogQuality VolumetricQuality { get; set; } = VolumetricFogQuality.Medium;
        public Animation VolumetricNoiseStrength { get; } = new Animation(25.0, 0.0, 100.0);
        public Animation VolumetricNoiseScale { get; } = new Animation(300.0, 30.0, 3000.0);
        public Animation VolumetricNoiseOffset { get; } = new Animation(0.0, -10000.0, 10000.0);

        public bool EnableGodRays { get; set; } = false;
        public Animation GodRayIntensity { get; } = new Animation(60.0, 0.0, 300.0);
        public Animation GodRayDecay { get; } = new Animation(0.95, 0.80, 0.99);
        public Animation GodRayDensity { get; } = new Animation(0.90, 0.1, 2.0);
        public Color GodRayColor { get; set; } = Color.FromRgb(255, 242, 214);

        public bool EnableSceneWind { get; set; } = false;
        public Animation WindStrength { get; } = new Animation(1.0, 0.0, 10.0);
        public Animation WindDirection { get; } = new Animation(0.0, -36000.0, 36000.0);
        public Animation WindElevation { get; } = new Animation(0.0, -90.0, 90.0);
        public Animation WindTurbulence { get; } = new Animation(0.4, 0.0, 5.0);
        public Animation WindTurbulenceFreq { get; } = new Animation(1.0, 0.05, 10.0);
        public Animation WindTurbulenceScale { get; } = new Animation(300.0, 20.0, 5000.0);

        public SharedData() { }

        public SharedData(D3DEnvironmentShapeParameter p)
        {
            UseBlenderAxis = p.UseBlenderAxis;
            OverrideRenderEngine = p.OverrideRenderEngine;
            RenderEngine = p.RenderEngine;
            CyclesPreviewSamples = p.CyclesPreviewSamples;
            CyclesRenderSamples = p.CyclesRenderSamples;
            CyclesMaxBounces = p.CyclesMaxBounces;
            CyclesEnableDenoise = p.CyclesEnableDenoise;
            CyclesClampIndirect = p.CyclesClampIndirect;
            CyclesPreviewScale = p.CyclesPreviewScale;
            CyclesMaxDiffuseBounces = p.CyclesMaxDiffuseBounces;
            CyclesMaxGlossyBounces = p.CyclesMaxGlossyBounces;
            CyclesMaxTransmissionBounces = p.CyclesMaxTransmissionBounces;
            CyclesMaxTransparentBounces = p.CyclesMaxTransparentBounces;
            CyclesFilterGlossy = p.CyclesFilterGlossy;
            CyclesNoiseThreshold = p.CyclesNoiseThreshold;
            CyclesTransparentGlass = p.CyclesTransparentGlass;
            CyclesDenoiserMode = p.CyclesDenoiserMode;
            CyclesLockNoiseSeed = p.CyclesLockNoiseSeed;
            CyclesTemporalStabilize = p.CyclesTemporalStabilize;
            CyclesEnableMotionBlur = p.CyclesEnableMotionBlur;
            CyclesMotionBlurShutter = p.CyclesMotionBlurShutter;
            WorkbenchLighting = p.WorkbenchLighting;
            WorkbenchStudioPreset = p.WorkbenchStudioPreset;
            WorkbenchStudioRotation.CopyFrom(p.WorkbenchStudioRotation);
            WorkbenchEnableSpecular = p.WorkbenchEnableSpecular;
            WorkbenchMatCapPreset = p.WorkbenchMatCapPreset;
            WorkbenchMatCapPath = p.WorkbenchMatCapPath;
            WorkbenchFlipMatCap = p.WorkbenchFlipMatCap;
            WorkbenchColorMode = p.WorkbenchColorMode;
            WorkbenchSingleColor = p.WorkbenchSingleColor;
            WorkbenchEnableShadow = p.WorkbenchEnableShadow;
            WorkbenchShadowIntensity.CopyFrom(p.WorkbenchShadowIntensity);
            WorkbenchEnableCavity = p.WorkbenchEnableCavity;
            WorkbenchCavityType = p.WorkbenchCavityType;
            WorkbenchCavityRidge.CopyFrom(p.WorkbenchCavityRidge);
            WorkbenchCavityValley.CopyFrom(p.WorkbenchCavityValley);
            WorkbenchEnableOutline = p.WorkbenchEnableOutline;
            WorkbenchOutlineColor = p.WorkbenchOutlineColor;
            WorkbenchOutlineThickness.CopyFrom(p.WorkbenchOutlineThickness);
            WorkbenchXRayAlpha.CopyFrom(p.WorkbenchXRayAlpha);
            WorkbenchBackgroundMode = p.WorkbenchBackgroundMode;
            WorkbenchBackgroundColor = p.WorkbenchBackgroundColor;
            OverrideEnvironmentMap = p.OverrideEnvironmentMap;
            EnvironmentMapPath = p.EnvironmentMapPath;
            EnvironmentRotation.CopyFrom(p.EnvironmentRotation);
            EnvironmentExposure.CopyFrom(p.EnvironmentExposure);
            EnvironmentReflectionIntensity.CopyFrom(p.EnvironmentReflectionIntensity);
            ShowSkybox = p.ShowSkybox;
            SkyboxBlur.CopyFrom(p.SkyboxBlur);
            OverrideIblAndAmbient = p.OverrideIblAndAmbient;
            IblIntensity.CopyFrom(p.IblIntensity);
            AmbientIntensity.CopyFrom(p.AmbientIntensity);
            SkyColor = p.SkyColor;
            EnableFog = p.EnableFog;
            FogMode = p.FogMode;
            FogColor = p.FogColor;
            FogDensity.CopyFrom(p.FogDensity);
            FogStart.CopyFrom(p.FogStart);
            FogEnd.CopyFrom(p.FogEnd);
            HeightFogStrength.CopyFrom(p.HeightFogStrength);
            HeightFogBaseY.CopyFrom(p.HeightFogBaseY);
            HeightFogFalloff.CopyFrom(p.HeightFogFalloff);
            FogScattering.CopyFrom(p.FogScattering);
            FogAnisotropy.CopyFrom(p.FogAnisotropy);
            FogBackgroundBlend.CopyFrom(p.FogBackgroundBlend);
            VolumetricIntensity.CopyFrom(p.VolumetricIntensity);
            VolumetricMaxDistance.CopyFrom(p.VolumetricMaxDistance);
            VolumetricQuality = p.VolumetricQuality;
            VolumetricNoiseStrength.CopyFrom(p.VolumetricNoiseStrength);
            VolumetricNoiseScale.CopyFrom(p.VolumetricNoiseScale);
            VolumetricNoiseOffset.CopyFrom(p.VolumetricNoiseOffset);
            EnableGodRays = p.EnableGodRays;
            GodRayIntensity.CopyFrom(p.GodRayIntensity);
            GodRayDecay.CopyFrom(p.GodRayDecay);
            GodRayDensity.CopyFrom(p.GodRayDensity);
            GodRayColor = p.GodRayColor;
            EnableSceneWind = p.EnableSceneWind;
            WindStrength.CopyFrom(p.WindStrength);
            WindDirection.CopyFrom(p.WindDirection);
            WindElevation.CopyFrom(p.WindElevation);
            WindTurbulence.CopyFrom(p.WindTurbulence);
            WindTurbulenceFreq.CopyFrom(p.WindTurbulenceFreq);
            WindTurbulenceScale.CopyFrom(p.WindTurbulenceScale);
        }

        public void CopyTo(D3DEnvironmentShapeParameter p)
        {
            p.UseBlenderAxis = UseBlenderAxis;
            p.OverrideRenderEngine = OverrideRenderEngine;
            p.RenderEngine = RenderEngine;
            p.CyclesPreviewSamples = Math.Clamp(CyclesPreviewSamples, 1, 512);
            p.CyclesRenderSamples = Math.Clamp(CyclesRenderSamples, 1, 1024);
            p.CyclesMaxBounces = Math.Clamp(CyclesMaxBounces, 1, 12);
            p.CyclesEnableDenoise = CyclesEnableDenoise;
            p.CyclesClampIndirect = Math.Clamp(CyclesClampIndirect, 0.0, 100.0);
            p.CyclesPreviewScale = CyclesPreviewScale;
            p.CyclesMaxDiffuseBounces = Math.Clamp(CyclesMaxDiffuseBounces, 0, 12);
            p.CyclesMaxGlossyBounces = Math.Clamp(CyclesMaxGlossyBounces, 0, 12);
            p.CyclesMaxTransmissionBounces = Math.Clamp(CyclesMaxTransmissionBounces, 0, 16);
            p.CyclesMaxTransparentBounces = Math.Clamp(CyclesMaxTransparentBounces, 1, 128);
            p.CyclesFilterGlossy = Math.Clamp(CyclesFilterGlossy, 0.0, 10.0);
            p.CyclesNoiseThreshold = Math.Clamp(CyclesNoiseThreshold, 0.0, 0.2);
            p.CyclesTransparentGlass = CyclesTransparentGlass;
            p.CyclesDenoiserMode = CyclesDenoiserMode;
            p.CyclesLockNoiseSeed = CyclesLockNoiseSeed;
            p.CyclesTemporalStabilize = Math.Clamp(CyclesTemporalStabilize, 0.0, 0.90);
            p.CyclesEnableMotionBlur = CyclesEnableMotionBlur;
            p.CyclesMotionBlurShutter = Math.Clamp(CyclesMotionBlurShutter, 0.0, 1.0);
            p.WorkbenchLighting = WorkbenchLighting;
            p.WorkbenchStudioPreset = WorkbenchStudioPreset;
            p.WorkbenchStudioRotation.CopyFrom(WorkbenchStudioRotation);
            p.WorkbenchEnableSpecular = WorkbenchEnableSpecular;
            p.WorkbenchMatCapPreset = WorkbenchMatCapPreset;
            p.WorkbenchMatCapPath = WorkbenchMatCapPath ?? string.Empty;
            p.WorkbenchFlipMatCap = WorkbenchFlipMatCap;
            p.WorkbenchColorMode = WorkbenchColorMode;
            p.WorkbenchSingleColor = WorkbenchSingleColor;
            p.WorkbenchEnableShadow = WorkbenchEnableShadow;
            p.WorkbenchShadowIntensity.CopyFrom(WorkbenchShadowIntensity);
            p.WorkbenchEnableCavity = WorkbenchEnableCavity;
            p.WorkbenchCavityType = WorkbenchCavityType;
            p.WorkbenchCavityRidge.CopyFrom(WorkbenchCavityRidge);
            p.WorkbenchCavityValley.CopyFrom(WorkbenchCavityValley);
            p.WorkbenchEnableOutline = WorkbenchEnableOutline;
            p.WorkbenchOutlineColor = WorkbenchOutlineColor;
            p.WorkbenchOutlineThickness.CopyFrom(WorkbenchOutlineThickness);
            p.WorkbenchXRayAlpha.CopyFrom(WorkbenchXRayAlpha);
            p.WorkbenchBackgroundMode = WorkbenchBackgroundMode;
            p.WorkbenchBackgroundColor = WorkbenchBackgroundColor;
            p.OverrideEnvironmentMap = OverrideEnvironmentMap;
            p.EnvironmentMapPath = EnvironmentMapPath ?? string.Empty;
            p.EnvironmentRotation.CopyFrom(EnvironmentRotation);
            p.EnvironmentExposure.CopyFrom(EnvironmentExposure);
            p.EnvironmentReflectionIntensity.CopyFrom(EnvironmentReflectionIntensity);
            p.ShowSkybox = ShowSkybox;
            p.SkyboxBlur.CopyFrom(SkyboxBlur);
            p.OverrideIblAndAmbient = OverrideIblAndAmbient;
            p.IblIntensity.CopyFrom(IblIntensity);
            p.AmbientIntensity.CopyFrom(AmbientIntensity);
            p.SkyColor = SkyColor;
            p.EnableFog = EnableFog;
            p.FogMode = FogMode;
            p.FogColor = FogColor;
            p.FogDensity.CopyFrom(FogDensity);
            p.FogStart.CopyFrom(FogStart);
            p.FogEnd.CopyFrom(FogEnd);
            p.HeightFogStrength.CopyFrom(HeightFogStrength);
            p.HeightFogBaseY.CopyFrom(HeightFogBaseY);
            p.HeightFogFalloff.CopyFrom(HeightFogFalloff);
            p.FogScattering.CopyFrom(FogScattering);
            p.FogAnisotropy.CopyFrom(FogAnisotropy);
            p.FogBackgroundBlend.CopyFrom(FogBackgroundBlend);
            p.VolumetricIntensity.CopyFrom(VolumetricIntensity);
            p.VolumetricMaxDistance.CopyFrom(VolumetricMaxDistance);
            p.VolumetricQuality = VolumetricQuality;
            p.VolumetricNoiseStrength.CopyFrom(VolumetricNoiseStrength);
            p.VolumetricNoiseScale.CopyFrom(VolumetricNoiseScale);
            p.VolumetricNoiseOffset.CopyFrom(VolumetricNoiseOffset);
            p.EnableGodRays = EnableGodRays;
            p.GodRayIntensity.CopyFrom(GodRayIntensity);
            p.GodRayDecay.CopyFrom(GodRayDecay);
            p.GodRayDensity.CopyFrom(GodRayDensity);
            p.GodRayColor = GodRayColor;
            p.EnableSceneWind = EnableSceneWind;
            p.WindStrength.CopyFrom(WindStrength);
            p.WindDirection.CopyFrom(WindDirection);
            p.WindElevation.CopyFrom(WindElevation);
            p.WindTurbulence.CopyFrom(WindTurbulence);
            p.WindTurbulenceFreq.CopyFrom(WindTurbulenceFreq);
            p.WindTurbulenceScale.CopyFrom(WindTurbulenceScale);
        }
    }
}
