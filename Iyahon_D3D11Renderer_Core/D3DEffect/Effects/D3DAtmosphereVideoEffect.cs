using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Numerics;
using System.Windows.Media;
using Iyahon_D3D11Renderer_Core.Lighting;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.ItemEditor.CustomVisibilityAttributes;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.Effects;

/// <summary>
/// 距離フォグ／高さフォグおよびスクリーン空間ゴッドレイ（光筋）をアニメーション制御するエフェクト。
/// グループ制御アイテムやカメラ近傍のアイテムに適用してシーン全体の大気を演出できます。
/// </summary>
[VideoEffect("D3D大気・フォグ", new[] { "D3D" }, new[] { "3D", "D3D", "フォグ", "霧", "大気", "ゴッドレイ", "光筋", "ボリューメトリック" })]
public class D3DAtmosphereVideoEffect : VideoEffectBase
{
    public override string Label => "D3D大気・フォグ";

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
    private bool enableFog = true;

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
    public Animation GodRayIntensity { get; } = new Animation(60.0, 0.0, 300.0);

    [Display(GroupName = "ゴッドレイ（光筋）", Name = "減衰率")]
    [AnimationSlider("F2", "", 0.80, 0.99)]
    public Animation GodRayDecay { get; } = new Animation(0.95, 0.80, 0.99);

    [Display(GroupName = "ゴッドレイ（光筋）", Name = "散乱長さ")]
    [AnimationSlider("F2", "", 0.1, 2.0)]
    public Animation GodRayDensity { get; } = new Animation(0.90, 0.1, 2.0);

    [Display(GroupName = "ゴッドレイ（光筋）", Name = "光筋の色")]
    [ColorPicker]
    public Color GodRayColor
    {
        get => godRayColor;
        set => Set(ref godRayColor, value);
    }
    private Color godRayColor = Color.FromRgb(255, 242, 214);

    public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices)
        => new D3DPassthroughProcessor();

    public AtmosphereParameters Evaluate(long frame, long length, int fps)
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
            HeightFogBaseY = BlenderAxisContext.IsBlenderAxisActive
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

    protected override IEnumerable<IAnimatable> GetAnimatables() =>
        new IAnimatable[]
        {
            FogDensity, FogStart, FogEnd, HeightFogStrength, HeightFogBaseY,
            HeightFogFalloff, FogScattering, FogAnisotropy, FogBackgroundBlend,
            VolumetricIntensity, VolumetricMaxDistance, VolumetricNoiseStrength, VolumetricNoiseScale, VolumetricNoiseOffset,
            GodRayIntensity, GodRayDecay, GodRayDensity
        };

    public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription)
        => Array.Empty<string>();
}
