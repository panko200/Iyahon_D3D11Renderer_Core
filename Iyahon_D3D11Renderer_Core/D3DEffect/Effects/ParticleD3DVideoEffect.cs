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
using YukkuriMovieMaker.Plugin.Effects;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.Effects;

/// <summary>
/// YMM4 のエフェクト一覧に「D3Dパーティクル」として表示される GPU インスタンシング 3D パーティクル映像エフェクト。
/// Particles3D 風の直感的なパラメータ設計（終端値/力、軌道固定、3D個別拡大/回転、不透明度マップ、HSL色ランダム等）と
/// GPU インスタンシングによる超軽量描画・元アイテム（3Dモデル/図形/画像）放出を両立している。
/// </summary>
[VideoEffect(
    "D3Dパーティクル",
    new[] { "D3D" },
    new[] { "3D", "D3D", "パーティクル", "Particle", "Furikake", "Particles3D", "雪", "桜", "火花", "紙吹雪", "エフェクト" })]
public class ParticleD3DVideoEffect : VideoEffectBase, ID3DVideoEffect
{
    public override string Label => Preset == ParticlePreset.Custom
        ? "D3Dパーティクル"
        : $"D3Dパーティクル ({GetPresetLabel(Preset)})";

    public string D3DEffectId => typeof(ParticleD3DEffect).FullName ?? "";

    private static string GetPresetLabel(ParticlePreset preset) => preset switch
    {
        ParticlePreset.Snow => "雪",
        ParticlePreset.Sakura => "桜吹雪",
        ParticlePreset.Confetti => "紙吹雪",
        ParticlePreset.Sparks => "火花",
        ParticlePreset.Fireflies => "ホタル",
        ParticlePreset.Rain => "雨",
        ParticlePreset.Stardust => "星屑",
        ParticlePreset.Smoke => "煙",
        ParticlePreset.BurstExplosion => "爆発",
        ParticlePreset.DissolveSource => "粒子化",
        _ => "カスタム",
    };

    // ── 表示制御用ヘルパー（getterのみ、ShowPropertyEditorWhen 用） ──

    private bool IsCustom => Preset == ParticlePreset.Custom;
    public bool IsCustomContinuousUI => IsCustom && EmissionMode == ParticleEmissionMode.Continuous;
    public bool IsCustomLifeDurUI => IsCustom && EmissionMode != ParticleEmissionMode.FrameInterval;
    public bool IsCustomFrameIntervalUI => IsCustom && EmissionMode == ParticleEmissionMode.FrameInterval;
    public bool IsCustomEndPosUI => IsCustom && CalculationMode == ParticleCalculationMode.EndPosition;
    public bool IsCustomForceUI => IsCustom && CalculationMode == ParticleCalculationMode.Force;
    public bool IsCustomRandPosXUI => IsCustom && RandomPosToggleX;
    public bool IsCustomRandPosYUI => IsCustom && RandomPosToggleY;
    public bool IsCustomRandPosZUI => IsCustom && RandomPosToggleZ;
    public bool IsCustomRandPosEndXUI => IsCustom && RandomPosToggleX && CalculationMode == ParticleCalculationMode.EndPosition;
    public bool IsCustomRandPosEndYUI => IsCustom && RandomPosToggleY && CalculationMode == ParticleCalculationMode.EndPosition;
    public bool IsCustomRandPosEndZUI => IsCustom && RandomPosToggleZ && CalculationMode == ParticleCalculationMode.EndPosition;
    public bool IsCustomCurveUI => IsCustom && CurveToggle;
    public bool IsCustomRandScaleUI => IsCustom && RandomScaleToggle;
    public bool IsCustomStretchUI => IsCustom && (OrientationMode == ParticleOrientationMode.VelocityAligned || OrientationMode == ParticleOrientationMode.VelocityAligned2D);
    public bool IsCustomRandRotXUI => IsCustom && RandomRotToggleX;
    public bool IsCustomRandRotYUI => IsCustom && RandomRotToggleY;
    public bool IsCustomRandRotZUI => IsCustom && RandomRotToggleZ;
    public bool IsCustomOpacityMapUI => IsCustom && OpacityMapToggle;
    public bool IsCustomFadeEnvUI => IsCustom && !OpacityMapToggle;
    public bool IsCustomRandOpacityUI => IsCustom && RandomOpacityToggle;
    public bool IsCustomRandColorUI => IsCustom && RandomColorToggle;

    private void NotifyAllVisibility()
    {
        OnPropertyChanged(nameof(IsCustomContinuousUI));
        OnPropertyChanged(nameof(IsCustomLifeDurUI));
        OnPropertyChanged(nameof(IsCustomFrameIntervalUI));
        OnPropertyChanged(nameof(IsCustomEndPosUI));
        OnPropertyChanged(nameof(IsCustomForceUI));
        OnPropertyChanged(nameof(IsCustomRandPosXUI));
        OnPropertyChanged(nameof(IsCustomRandPosYUI));
        OnPropertyChanged(nameof(IsCustomRandPosZUI));
        OnPropertyChanged(nameof(IsCustomRandPosEndXUI));
        OnPropertyChanged(nameof(IsCustomRandPosEndYUI));
        OnPropertyChanged(nameof(IsCustomRandPosEndZUI));
        OnPropertyChanged(nameof(IsCustomCurveUI));
        OnPropertyChanged(nameof(IsCustomRandScaleUI));
        OnPropertyChanged(nameof(IsCustomStretchUI));
        OnPropertyChanged(nameof(IsCustomRandRotXUI));
        OnPropertyChanged(nameof(IsCustomRandRotYUI));
        OnPropertyChanged(nameof(IsCustomRandRotZUI));
        OnPropertyChanged(nameof(IsCustomOpacityMapUI));
        OnPropertyChanged(nameof(IsCustomFadeEnvUI));
        OnPropertyChanged(nameof(IsCustomRandOpacityUI));
        OnPropertyChanged(nameof(IsCustomRandColorUI));
    }

    // ══════════════════════════════════════════════════════
    // 1. 基本・プリセット（常に表示）
    // ══════════════════════════════════════════════════════

    [Display(GroupName = "基本・プリセット", Name = "プリセット", Description = "用途別のプリセットを選ぶか、「カスタム（詳細設定）」で全パラメータを細かく調整します。", Order = 1)]
    [EnumComboBox]
    public ParticlePreset Preset
    {
        get => _preset;
        set
        {
            if (Set(ref _preset, value))
                NotifyAllVisibility();
        }
    }
    private ParticlePreset _preset = ParticlePreset.Custom;

    [Display(GroupName = "基本・プリセット", Name = "パーティクル数", Description = "同時に発生させる最大粒子数です（GPUインスタンシングにより数万個でも超軽量に描画されます）。", Order = 2)]
    [AnimationSlider("F0", "個", 1, 5000)]
    public Animation ParticleCount { get; } = new Animation(150, 1, 50000);

    [Display(GroupName = "基本・プリセット", Name = "再生速度", Description = "時間経過の倍率です（0%で時間停止、200%で2倍速）。", Order = 3)]
    [AnimationSlider("F0", "%", 0, 300)]
    public Animation TimeScale { get; } = new Animation(100, 0, 1000);

    [Display(GroupName = "基本・プリセット", Name = "サイズ倍率", Description = "全体の粒子サイズ倍率です。", Order = 4)]
    [AnimationSlider("F0", "%", 10, 300)]
    public Animation SizeScale { get; } = new Animation(100, 1, 1000);

    [Display(GroupName = "基本・プリセット", Name = "発生範囲倍率", Description = "エミッター発生範囲全体の倍率です。", Order = 5)]
    [AnimationSlider("F0", "%", 10, 300)]
    public Animation AreaScale { get; } = new Animation(100, 1, 1000);

    [Display(GroupName = "基本・プリセット", Name = "元アイテム表示", Description = "パーティクルと同時に元のレイヤー本体も描画します。", Order = 6)]
    [ToggleSlider]
    public bool ShowOriginal
    {
        get => _showOriginal;
        set => Set(ref _showOriginal, value);
    }
    private bool _showOriginal = false;

    [Display(GroupName = "基本・プリセット", Name = "影を落とす", Description = "D3D11光源からの影マップにパーティクルを書き込みます。", Order = 7)]
    [ToggleSlider]
    public bool CastShadow
    {
        get => _castShadow;
        set => Set(ref _castShadow, value);
    }
    private bool _castShadow = false;

    [Display(GroupName = "移動・物理", Name = "共通風を適用", Description = "ONにすると、D3D11環境アイテムの「風・物理フィールド」の影響をパーティクルに反映します。", Order = 54)]
    [ToggleSlider]
    public bool AffectBySceneWind
    {
        get => _affectBySceneWind;
        set => Set(ref _affectBySceneWind, value);
    }
    private bool _affectBySceneWind = true;

    [Display(GroupName = "基本・プリセット", Name = "シード値", Description = "乱数パターンを変更します。", Order = 8)]
    [AnimationSlider("F0", "", 0, 1000)]
    public Animation Seed { get; } = new Animation(1, 0, 100000);

    [Display(GroupName = "基本・プリセット", Name = "元アイテム使用", Description = "ONにすると「雪」「桜」「爆発」等のプリセット選択時も、元の3Dモデル/図形/画像そのものを粒子として飛ばします。", Order = 9)]
    [ToggleSlider]
    public bool UseSourceItemInPreset
    {
        get => _useSourceItemInPreset;
        set => Set(ref _useSourceItemInPreset, value);
    }
    private bool _useSourceItemInPreset = false;

    // ══════════════════════════════════════════════════════
    // 2. 発生・ライフサイクル
    // ══════════════════════════════════════════════════════

    [Display(GroupName = "発生・ライフサイクル", Name = "発生形状", Order = 10)]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public ParticleEmitterShape EmitterShape
    {
        get => _emitterShape;
        set => Set(ref _emitterShape, value);
    }
    private ParticleEmitterShape _emitterShape = ParticleEmitterShape.Box;

    [Display(GroupName = "発生・ライフサイクル", Name = "発生モード", Description = "「連続ループ」「一斉バースト」「フレーム周期発生 (Cycle/Travel)」から選択します。", Order = 11)]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public ParticleEmissionMode EmissionMode
    {
        get => _emissionMode;
        set
        {
            if (Set(ref _emissionMode, value))
                NotifyAllVisibility();
        }
    }
    private ParticleEmissionMode _emissionMode = ParticleEmissionMode.Continuous;

    [Display(GroupName = "発生・ライフサイクル", Name = "軌道固定", Description = "ONにすると座標・角度・拡大率・重力などをアニメーションさせた際、粒子が生まれた瞬間の値で軌道を固定します。", Order = 12)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public bool FixedTrajectory
    {
        get => _fixedTrajectory;
        set => Set(ref _fixedTrajectory, value);
    }
    private bool _fixedTrajectory = true;

    [Display(GroupName = "発生・ライフサイクル", Name = "開始時展開", Description = "ONにすると開始フレーム時点で既に空間に粒子が舞っている状態から始まります。", Order = 13)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCustomContinuousUI), true)]
    public bool Prewarm
    {
        get => _prewarm;
        set => Set(ref _prewarm, value);
    }
    private bool _prewarm = true;

    [Display(GroupName = "発生・ライフサイクル", Name = "寿命", Order = 14)]
    [AnimationSlider("F2", "秒", 0.1, 15)]
    [ShowPropertyEditorWhen(nameof(IsCustomLifeDurUI), true)]
    public Animation Lifetime { get; } = new Animation(3.5, 0.05, 120);

    [Display(GroupName = "発生・ライフサイクル", Name = "寿命ランダム", Order = 15)]
    [AnimationSlider("F0", "%", 0, 85)]
    [ShowPropertyEditorWhen(nameof(IsCustomLifeDurUI), true)]
    public Animation LifeRandom { get; } = new Animation(35, 0, 85);

    [Display(GroupName = "発生・ライフサイクル", Name = "生成フレーム周期", Description = "何フレームごとに次の粒子を発生させるかを指定します。", Order = 16)]
    [AnimationSlider("F2", "f", 0.1, 30)]
    [ShowPropertyEditorWhen(nameof(IsCustomFrameIntervalUI), true)]
    public Animation CycleTime { get; } = new Animation(2.0, 0.05, 1000);

    [Display(GroupName = "発生・ライフサイクル", Name = "個体移動フレーム", Description = "1つの粒子が誕生してから消えるまでのフレーム数です。", Order = 17)]
    [AnimationSlider("F0", "f", 5, 600)]
    [ShowPropertyEditorWhen(nameof(IsCustomFrameIntervalUI), true)]
    public Animation TravelTime { get; } = new Animation(120, 1, 10000);

    [Display(GroupName = "発生・ライフサイクル", Name = "ループ", Description = "ONにすると全粒子の発生サイクルを繰り返します。", Order = 18)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCustomFrameIntervalUI), true)]
    public bool LoopToggle
    {
        get => _loopToggle;
        set => Set(ref _loopToggle, value);
    }
    private bool _loopToggle = true;

    [Display(GroupName = "発生・ライフサイクル", Name = "発生幅 X", Order = 19)]
    [AnimationSlider("F0", "px", 0, 3000)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation EmitterSizeX { get; } = new Animation(800, 0, 20000);

    [Display(GroupName = "発生・ライフサイクル", Name = "発生高さ Y", Order = 20)]
    [AnimationSlider("F0", "px", 0, 3000)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation EmitterSizeY { get; } = new Animation(500, 0, 20000);

    [Display(GroupName = "発生・ライフサイクル", Name = "発生奥行 Z", Order = 21)]
    [AnimationSlider("F0", "px", 0, 3000)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation EmitterSizeZ { get; } = new Animation(400, 0, 20000);

    // ══════════════════════════════════════════════════════
    // 3. 移動・物理
    // ══════════════════════════════════════════════════════

    [Display(GroupName = "移動・物理", Name = "計算方式", Description = "「力・物理発射 (Force)」または始点→終点を直接指定する「最終地点指定 (EndPosition)」を選びます。", Order = 30)]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public ParticleCalculationMode CalculationMode
    {
        get => _calculationMode;
        set
        {
            if (Set(ref _calculationMode, value))
                NotifyAllVisibility();
        }
    }
    private ParticleCalculationMode _calculationMode = ParticleCalculationMode.Force;

    [Display(GroupName = "移動・物理", Name = "初期 X", Order = 31)]
    [AnimationSlider("F0", "px", -2000, 2000)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation StartX { get; } = new Animation(0, -50000, 50000);

    [Display(GroupName = "移動・物理", Name = "初期 Y", Order = 32)]
    [AnimationSlider("F0", "px", -2000, 2000)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation StartY { get; } = new Animation(0, -50000, 50000);

    [Display(GroupName = "移動・物理", Name = "初期 Z", Order = 33)]
    [AnimationSlider("F0", "px", -2000, 2000)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation StartZ { get; } = new Animation(0, -50000, 50000);

    [Display(GroupName = "移動・物理", Name = "終端 X", Order = 34)]
    [AnimationSlider("F0", "px", -2000, 2000)]
    [ShowPropertyEditorWhen(nameof(IsCustomEndPosUI), true)]
    public Animation EndX { get; } = new Animation(0, -50000, 50000);

    [Display(GroupName = "移動・物理", Name = "終端 Y", Order = 35)]
    [AnimationSlider("F0", "px", -2000, 2000)]
    [ShowPropertyEditorWhen(nameof(IsCustomEndPosUI), true)]
    public Animation EndY { get; } = new Animation(300, -50000, 50000);

    [Display(GroupName = "移動・物理", Name = "終端 Z", Order = 36)]
    [AnimationSlider("F0", "px", -2000, 2000)]
    [ShowPropertyEditorWhen(nameof(IsCustomEndPosUI), true)]
    public Animation EndZ { get; } = new Animation(0, -50000, 50000);

    [Display(GroupName = "移動・物理", Name = "X初期終端同期", Description = "ONにすると「終端X」が「初期X」からの相対移動量になります。", Order = 37)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCustomEndPosUI), true)]
    public bool SyncStartEndPosX { get => _syncSEPosX; set => Set(ref _syncSEPosX, value); }
    private bool _syncSEPosX = false;

    [Display(GroupName = "移動・物理", Name = "Y初期終端同期", Description = "ONにすると「終端Y」が「初期Y」からの相対移動量になります。", Order = 38)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCustomEndPosUI), true)]
    public bool SyncStartEndPosY { get => _syncSEPosY; set => Set(ref _syncSEPosY, value); }
    private bool _syncSEPosY = false;

    [Display(GroupName = "移動・物理", Name = "Z初期終端同期", Description = "ONにすると「終端Z」が「初期Z」からの相対移動量になります。", Order = 39)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCustomEndPosUI), true)]
    public bool SyncStartEndPosZ { get => _syncSEPosZ; set => Set(ref _syncSEPosZ, value); }
    private bool _syncSEPosZ = false;

    [Display(GroupName = "移動・物理", Name = "終端値に到着", Description = "ONにすると重力の弧を描きつつ、寿命終端で必ず指定の終端位置に到達します。", Order = 40)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCustomEndPosUI), true)]
    public bool GravityArriveAtEnd { get => _gravityArriveAtEnd; set => Set(ref _gravityArriveAtEnd, value); }
    private bool _gravityArriveAtEnd = true;

    [Display(GroupName = "移動・物理", Name = "発射速度", Order = 41)]
    [AnimationSlider("F0", "px/s", 0, 1500)]
    [ShowPropertyEditorWhen(nameof(IsCustomForceUI), true)]
    public Animation Speed { get; } = new Animation(90, 0, 10000);

    [Display(GroupName = "移動・物理", Name = "初速ランダム", Order = 42)]
    [AnimationSlider("F0", "%", 0, 100)]
    [ShowPropertyEditorWhen(nameof(IsCustomForceUI), true)]
    public Animation SpeedRandom { get; } = new Animation(40, 0, 100);

    [Display(GroupName = "移動・物理", Name = "発射方向 X", Description = "上下の発射角度です（-90°で真下へ発射、+90°で真上へ発射）。", Order = 43)]
    [AnimationSlider("F1", "°", -180, 180)]
    [ShowPropertyEditorWhen(nameof(IsCustomForceUI), true)]
    public Animation ForcePitch { get; } = new Animation(-90, -3600, 3600);

    [Display(GroupName = "移動・物理", Name = "発射方向 Y", Description = "左右の発射角度です。", Order = 44)]
    [AnimationSlider("F1", "°", -180, 180)]
    [ShowPropertyEditorWhen(nameof(IsCustomForceUI), true)]
    public Animation ForceYaw { get; } = new Animation(0, -3600, 3600);

    [Display(GroupName = "移動・物理", Name = "発射方向 Z", Description = "発射ベクトルの傾き（ロール）です。", Order = 45)]
    [AnimationSlider("F1", "°", -180, 180)]
    [ShowPropertyEditorWhen(nameof(IsCustomForceUI), true)]
    public Animation ForceRoll { get; } = new Animation(0, -3600, 3600);

    [Display(GroupName = "移動・物理", Name = "コーン拡散角度", Description = "発射方向を中心とした円錐状の広がり角度です。", Order = 46)]
    [AnimationSlider("F0", "°", 0, 180)]
    [ShowPropertyEditorWhen(nameof(IsCustomForceUI), true)]
    public Animation SpreadAngle { get; } = new Animation(180, 0, 180);

    [Display(GroupName = "移動・物理", Name = "方向ランダムX", Order = 47)]
    [AnimationSlider("F1", "°", 0, 360)]
    [ShowPropertyEditorWhen(nameof(IsCustomForceUI), true)]
    public Animation ForceRandomPitch { get; } = new Animation(0, 0, 3600);

    [Display(GroupName = "移動・物理", Name = "方向ランダムY", Order = 48)]
    [AnimationSlider("F1", "°", 0, 360)]
    [ShowPropertyEditorWhen(nameof(IsCustomForceUI), true)]
    public Animation ForceRandomYaw { get; } = new Animation(0, 0, 3600);

    [Display(GroupName = "移動・物理", Name = "方向ランダムZ", Order = 49)]
    [AnimationSlider("F1", "°", 0, 360)]
    [ShowPropertyEditorWhen(nameof(IsCustomForceUI), true)]
    public Animation ForceRandomRoll { get; } = new Animation(0, 0, 3600);

    [Display(GroupName = "移動・物理", Name = "重力 X", Order = 50)]
    [AnimationSlider("F0", "px/s²", -1000, 1000)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation GravityX { get; } = new Animation(0, -10000, 10000);

    [Display(GroupName = "移動・物理", Name = "重力 Y", Order = 51)]
    [AnimationSlider("F0", "px/s²", -1000, 1000)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation GravityY { get; } = new Animation(60, -10000, 10000);

    [Display(GroupName = "移動・物理", Name = "重力 Z", Order = 52)]
    [AnimationSlider("F0", "px/s²", -1000, 1000)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation GravityZ { get; } = new Animation(0, -10000, 10000);

    [Display(GroupName = "移動・物理", Name = "空気抵抗", Description = "移動速度に対する減速・抵抗感です。力モードでは指数減衰、最終地点モードでは初速速め→終端に向けて減速します。", Order = 53)]
    [AnimationSlider("F0", "%", 0, 100)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation AirResistance { get; } = new Animation(0, 0, 100);

    // ══════════════════════════════════════════════════════
    // 4. 座標ランダム・軌道ブレ
    // ══════════════════════════════════════════════════════

    [Display(GroupName = "座標ランダム・軌道ブレ", Name = "X座標ランダム", Order = 60)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public bool RandomPosToggleX { get => _randPosX; set { if (Set(ref _randPosX, value)) NotifyAllVisibility(); } }
    private bool _randPosX = false;

    [Display(GroupName = "座標ランダム・軌道ブレ", Name = "X乱数同期", Order = 61)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCustomRandPosEndXUI), true)]
    public bool RandomPosSyncSEX { get => _randPosSEX; set => Set(ref _randPosSEX, value); }
    private bool _randPosSEX = true;

    [Display(GroupName = "座標ランダム・軌道ブレ", Name = "初期Xランダム", Order = 62)]
    [AnimationSlider("F0", "px", 0, 3000)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandPosXUI), true)]
    public Animation RandomStartPosRangeX { get; } = new Animation(0, 0, 50000);

    [Display(GroupName = "座標ランダム・軌道ブレ", Name = "終端Xランダム", Order = 63)]
    [AnimationSlider("F0", "px", 0, 3000)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandPosEndXUI), true)]
    public Animation RandomEndPosRangeX { get; } = new Animation(0, 0, 50000);

    [Display(GroupName = "座標ランダム・軌道ブレ", Name = "Y座標ランダム", Order = 64)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public bool RandomPosToggleY { get => _randPosY; set { if (Set(ref _randPosY, value)) NotifyAllVisibility(); } }
    private bool _randPosY = false;

    [Display(GroupName = "座標ランダム・軌道ブレ", Name = "Y乱数同期", Order = 65)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCustomRandPosEndYUI), true)]
    public bool RandomPosSyncSEY { get => _randPosSEY; set => Set(ref _randPosSEY, value); }
    private bool _randPosSEY = true;

    [Display(GroupName = "座標ランダム・軌道ブレ", Name = "初期Yランダム", Order = 66)]
    [AnimationSlider("F0", "px", 0, 3000)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandPosYUI), true)]
    public Animation RandomStartPosRangeY { get; } = new Animation(0, 0, 50000);

    [Display(GroupName = "座標ランダム・軌道ブレ", Name = "終端Yランダム", Order = 67)]
    [AnimationSlider("F0", "px", 0, 3000)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandPosEndYUI), true)]
    public Animation RandomEndPosRangeY { get; } = new Animation(0, 0, 50000);

    [Display(GroupName = "座標ランダム・軌道ブレ", Name = "Z座標ランダム", Order = 68)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public bool RandomPosToggleZ { get => _randPosZ; set { if (Set(ref _randPosZ, value)) NotifyAllVisibility(); } }
    private bool _randPosZ = false;

    [Display(GroupName = "座標ランダム・軌道ブレ", Name = "Z乱数同期", Order = 69)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCustomRandPosEndZUI), true)]
    public bool RandomPosSyncSEZ { get => _randPosSEZ; set => Set(ref _randPosSEZ, value); }
    private bool _randPosSEZ = true;

    [Display(GroupName = "座標ランダム・軌道ブレ", Name = "初期Zランダム", Order = 70)]
    [AnimationSlider("F0", "px", 0, 3000)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandPosZUI), true)]
    public Animation RandomStartPosRangeZ { get; } = new Animation(0, 0, 50000);

    [Display(GroupName = "座標ランダム・軌道ブレ", Name = "終端Zランダム", Order = 71)]
    [AnimationSlider("F0", "px", 0, 3000)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandPosEndZUI), true)]
    public Animation RandomEndPosRangeZ { get; } = new Animation(0, 0, 50000);

    [Display(GroupName = "座標ランダム・軌道ブレ", Name = "軌道ブレ", Description = "ONにすると発射から消滅までの中間軌道に滑らかなベジェ弧状の個体ブレを与えます（終端にはズレなく到着します）。", Order = 72)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public bool CurveToggle { get => _curveToggle; set { if (Set(ref _curveToggle, value)) NotifyAllVisibility(); } }
    private bool _curveToggle = false;

    [Display(GroupName = "座標ランダム・軌道ブレ", Name = "軌道ブレ幅", Order = 73)]
    [AnimationSlider("F0", "px", 0, 1000)]
    [ShowPropertyEditorWhen(nameof(IsCustomCurveUI), true)]
    public Animation CurveRange { get; } = new Animation(200, 0, 10000);

    [Display(GroupName = "座標ランダム・軌道ブレ", Name = "乱流強さ", Order = 74)]
    [AnimationSlider("F0", "px", 0, 500)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation TurbulenceStrength { get; } = new Animation(0, 0, 5000);

    [Display(GroupName = "座標ランダム・軌道ブレ", Name = "乱流周波数", Order = 75)]
    [AnimationSlider("F2", "Hz", 0.05, 5)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation TurbulenceFreq { get; } = new Animation(0.8, 0.05, 20);

    [Display(GroupName = "座標ランダム・軌道ブレ", Name = "ひらひら揺れ", Order = 76)]
    [AnimationSlider("F0", "px", 0, 300)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation FlutterStrength { get; } = new Animation(0, 0, 2000);

    // ══════════════════════════════════════════════════════
    // 5. 形状・サイズ
    // ══════════════════════════════════════════════════════

    [Display(GroupName = "形状・サイズ", Name = "粒子形状", Description = "デフォルトの「元アイテム」では3DモデルやD3D図形・画像そのものを大量に飛ばします。", Order = 80)]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public ParticleShapeMode ShapeMode
    {
        get => _shapeMode;
        set => Set(ref _shapeMode, value);
    }
    private ParticleShapeMode _shapeMode = ParticleShapeMode.SourceTexture;

    [Display(GroupName = "形状・サイズ", Name = "向きモード", Description = "「3D自由回転」「XYZ軸ビルボード」「Y軸ビルボード」「進行方向を向く(3D/2D)」から選択します。", Order = 81)]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public ParticleOrientationMode OrientationMode
    {
        get => _orientationMode;
        set
        {
            if (Set(ref _orientationMode, value))
                NotifyAllVisibility();
        }
    }
    private ParticleOrientationMode _orientationMode = ParticleOrientationMode.Free3D;

    [Display(GroupName = "形状・サイズ", Name = "基準サイズ", Description = "2D/図形はpx単位、3Dモデル/3D図形は元サイズ比の%(100=等倍)になります。", Order = 82)]
    [AnimationSlider("F1", "px / %", 1, 300)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation ParticleSize { get; } = new Animation(40, 0.5, 5000);

    [Display(GroupName = "形状・サイズ", Name = "初期拡大率 X", Order = 83)]
    [AnimationSlider("F1", "%", 0, 300)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation ScaleStartX { get; } = new Animation(100, 0, 2000);

    [Display(GroupName = "形状・サイズ", Name = "初期拡大率 Y", Order = 84)]
    [AnimationSlider("F1", "%", 0, 300)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation ScaleStartY { get; } = new Animation(100, 0, 2000);

    [Display(GroupName = "形状・サイズ", Name = "初期拡大率 Z", Order = 85)]
    [AnimationSlider("F1", "%", 0, 300)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation ScaleStartZ { get; } = new Animation(100, 0, 2000);

    [Display(GroupName = "形状・サイズ", Name = "終端拡大率 X", Order = 86)]
    [AnimationSlider("F1", "%", 0, 300)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation ScaleEndX { get; } = new Animation(100, 0, 2000);

    [Display(GroupName = "形状・サイズ", Name = "終端拡大率 Y", Order = 87)]
    [AnimationSlider("F1", "%", 0, 300)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation ScaleEndY { get; } = new Animation(100, 0, 2000);

    [Display(GroupName = "形状・サイズ", Name = "終端拡大率 Z", Order = 88)]
    [AnimationSlider("F1", "%", 0, 300)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation ScaleEndZ { get; } = new Animation(100, 0, 2000);

    [Display(GroupName = "形状・サイズ", Name = "拡大率ランダム", Order = 89)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public bool RandomScaleToggle { get => _randScaleToggle; set { if (Set(ref _randScaleToggle, value)) NotifyAllVisibility(); } }
    private bool _randScaleToggle = false;

    [Display(GroupName = "形状・サイズ", Name = "拡大乱数同期", Order = 90)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCustomRandScaleUI), true)]
    public bool RandomScaleSyncSE { get => _randScaleSE; set => Set(ref _randScaleSE, value); }
    private bool _randScaleSE = true;

    [Display(GroupName = "形状・サイズ", Name = "XYZ拡大同期", Description = "ONにすると縦横奥の比率を保ったまま均一にサイズが変わります。", Order = 91)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCustomRandScaleUI), true)]
    public bool RandomScaleSyncXYZ { get => _randScaleXYZ; set => Set(ref _randScaleXYZ, value); }
    private bool _randScaleXYZ = true;

    [Display(GroupName = "形状・サイズ", Name = "初期拡大乱数", Order = 92)]
    [AnimationSlider("F1", "%", 0, 200)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandScaleUI), true)]
    public Animation RandomStartScaleRange { get; } = new Animation(40, 0, 1000);

    [Display(GroupName = "形状・サイズ", Name = "終端拡大乱数", Order = 93)]
    [AnimationSlider("F1", "%", 0, 200)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandScaleUI), true)]
    public Animation RandomEndScaleRange { get; } = new Animation(0, 0, 1000);

    [Display(GroupName = "形状・サイズ", Name = "速度伸縮", Order = 94)]
    [AnimationSlider("F2", "", 0, 5)]
    [ShowPropertyEditorWhen(nameof(IsCustomStretchUI), true)]
    public Animation VelocityStretch { get; } = new Animation(1.0, 0, 20);

    [Display(GroupName = "形状・サイズ", Name = "元画像の色を使用", Description = "発生形状「元画像の不透明部分」時に元ピクセルの色を粒子に反映します。", Order = 95)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public bool UseSourceColor
    {
        get => _useSourceColor;
        set => Set(ref _useSourceColor, value);
    }
    private bool _useSourceColor = false;

    // ══════════════════════════════════════════════════════
    // 6. 回転
    // ══════════════════════════════════════════════════════

    [Display(GroupName = "回転", Name = "初期回転 X", Order = 100)]
    [AnimationSlider("F1", "°", -180, 180)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation RotStartX { get; } = new Animation(0, -36000, 36000);

    [Display(GroupName = "回転", Name = "初期回転 Y", Order = 101)]
    [AnimationSlider("F1", "°", -180, 180)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation RotStartY { get; } = new Animation(0, -36000, 36000);

    [Display(GroupName = "回転", Name = "初期回転 Z", Order = 102)]
    [AnimationSlider("F1", "°", -180, 180)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation RotStartZ { get; } = new Animation(0, -36000, 36000);

    [Display(GroupName = "回転", Name = "終端回転 X", Order = 103)]
    [AnimationSlider("F1", "°", -180, 180)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation RotEndX { get; } = new Animation(0, -36000, 36000);

    [Display(GroupName = "回転", Name = "終端回転 Y", Order = 104)]
    [AnimationSlider("F1", "°", -180, 180)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation RotEndY { get; } = new Animation(0, -36000, 36000);

    [Display(GroupName = "回転", Name = "終端回転 Z", Order = 105)]
    [AnimationSlider("F1", "°", -180, 180)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation RotEndZ { get; } = new Animation(0, -36000, 36000);

    [Display(GroupName = "回転", Name = "3D持続回転速度", Description = "各粒子にランダム軸の持続スピンを追加します（0にすると初期→終端角度のみで正確に回転します）。", Order = 106)]
    [AnimationSlider("F0", "°/s", 0, 720)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation RotationSpeed3D { get; } = new Animation(90, -3600, 3600);

    [Display(GroupName = "回転", Name = "X回転ランダム", Order = 107)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public bool RandomRotToggleX { get => _randRotX; set { if (Set(ref _randRotX, value)) NotifyAllVisibility(); } }
    private bool _randRotX = false;

    [Display(GroupName = "回転", Name = "X回転同期", Order = 108)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCustomRandRotXUI), true)]
    public bool RandomRotSyncSEX { get => _randRotSEX; set => Set(ref _randRotSEX, value); }
    private bool _randRotSEX = true;

    [Display(GroupName = "回転", Name = "初期X回転乱数", Order = 109)]
    [AnimationSlider("F1", "°", 0, 360)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandRotXUI), true)]
    public Animation RandomStartRotRangeX { get; } = new Animation(0, 0, 3600);

    [Display(GroupName = "回転", Name = "終端X回転乱数", Order = 110)]
    [AnimationSlider("F1", "°", 0, 360)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandRotXUI), true)]
    public Animation RandomEndRotRangeX { get; } = new Animation(0, 0, 3600);

    [Display(GroupName = "回転", Name = "Y回転ランダム", Order = 111)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public bool RandomRotToggleY { get => _randRotY; set { if (Set(ref _randRotY, value)) NotifyAllVisibility(); } }
    private bool _randRotY = false;

    [Display(GroupName = "回転", Name = "Y回転同期", Order = 112)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCustomRandRotYUI), true)]
    public bool RandomRotSyncSEY { get => _randRotSEY; set => Set(ref _randRotSEY, value); }
    private bool _randRotSEY = true;

    [Display(GroupName = "回転", Name = "初期Y回転乱数", Order = 113)]
    [AnimationSlider("F1", "°", 0, 360)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandRotYUI), true)]
    public Animation RandomStartRotRangeY { get; } = new Animation(0, 0, 3600);

    [Display(GroupName = "回転", Name = "終端Y回転乱数", Order = 114)]
    [AnimationSlider("F1", "°", 0, 360)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandRotYUI), true)]
    public Animation RandomEndRotRangeY { get; } = new Animation(0, 0, 3600);

    [Display(GroupName = "回転", Name = "Z回転ランダム", Order = 115)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public bool RandomRotToggleZ { get => _randRotZ; set { if (Set(ref _randRotZ, value)) NotifyAllVisibility(); } }
    private bool _randRotZ = false;

    [Display(GroupName = "回転", Name = "Z回転同期", Order = 116)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(IsCustomRandRotZUI), true)]
    public bool RandomRotSyncSEZ { get => _randRotSEZ; set => Set(ref _randRotSEZ, value); }
    private bool _randRotSEZ = true;

    [Display(GroupName = "回転", Name = "初期Z回転乱数", Order = 117)]
    [AnimationSlider("F1", "°", 0, 360)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandRotZUI), true)]
    public Animation RandomStartRotRangeZ { get; } = new Animation(0, 0, 3600);

    [Display(GroupName = "回転", Name = "終端Z回転乱数", Order = 118)]
    [AnimationSlider("F1", "°", 0, 360)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandRotZUI), true)]
    public Animation RandomEndRotRangeZ { get; } = new Animation(0, 0, 3600);

    // ══════════════════════════════════════════════════════
    // 7. 不透明度・フェード
    // ══════════════════════════════════════════════════════

    [Display(GroupName = "不透明度・フェード", Name = "初期不透明度", Order = 120)]
    [AnimationSlider("F1", "%", 0, 100)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation StartOpacity { get; } = new Animation(100, 0, 100);

    [Display(GroupName = "不透明度・フェード", Name = "終端不透明度", Order = 121)]
    [AnimationSlider("F1", "%", 0, 100)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation EndOpacity { get; } = new Animation(100, 0, 100);

    [Display(GroupName = "不透明度・フェード", Name = "透明度マップ", Description = "ONにすると初期→中間→終端の3点カーブで滑らかにフェードさせます（例: 0% → 100% → 0%）。", Order = 122)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public bool OpacityMapToggle { get => _opacityMapToggle; set { if (Set(ref _opacityMapToggle, value)) NotifyAllVisibility(); } }
    private bool _opacityMapToggle = false;

    [Display(GroupName = "不透明度・フェード", Name = "中間不透明度", Order = 123)]
    [AnimationSlider("F1", "%", 0, 100)]
    [ShowPropertyEditorWhen(nameof(IsCustomOpacityMapUI), true)]
    public Animation OpacityMapMidPoint { get; } = new Animation(100, 0, 100);

    [Display(GroupName = "不透明度・フェード", Name = "マップイーズ強さ", Order = 124)]
    [AnimationSlider("F2", "", 0, 1)]
    [ShowPropertyEditorWhen(nameof(IsCustomOpacityMapUI), true)]
    public Animation OpacityMapEase { get; } = new Animation(0.7, 0, 1);

    [Display(GroupName = "不透明度・フェード", Name = "フェードイン", Order = 125)]
    [AnimationSlider("F0", "%", 0, 50)]
    [ShowPropertyEditorWhen(nameof(IsCustomFadeEnvUI), true)]
    public Animation FadeIn { get; } = new Animation(15, 0, 50);

    [Display(GroupName = "不透明度・フェード", Name = "フェードアウト", Order = 126)]
    [AnimationSlider("F0", "%", 0, 90)]
    [ShowPropertyEditorWhen(nameof(IsCustomFadeEnvUI), true)]
    public Animation FadeOut { get; } = new Animation(30, 0, 90);

    [Display(GroupName = "不透明度・フェード", Name = "不透明度ランダム", Order = 127)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public bool RandomOpacityToggle { get => _randOpacityToggle; set { if (Set(ref _randOpacityToggle, value)) NotifyAllVisibility(); } }
    private bool _randOpacityToggle = false;

    [Display(GroupName = "不透明度・フェード", Name = "透明度乱数最小", Order = 128)]
    [AnimationSlider("F1", "%", 0, 100)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandOpacityUI), true)]
    public Animation RandomOpacityMin { get; } = new Animation(50, 0, 100);

    [Display(GroupName = "不透明度・フェード", Name = "透明度乱数最大", Order = 129)]
    [AnimationSlider("F1", "%", 0, 100)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandOpacityUI), true)]
    public Animation RandomOpacityMax { get; } = new Animation(100, 0, 100);

    [Display(GroupName = "不透明度・フェード", Name = "きらめき", Order = 130)]
    [AnimationSlider("F0", "%", 0, 100)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation TwinkleStrength { get; } = new Animation(0, 0, 100);

    // ══════════════════════════════════════════════════════
    // 8. 色・ライティング
    // ══════════════════════════════════════════════════════

    [Display(GroupName = "色・ライティング", Name = "合成モード", Order = 140)]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public ParticleBlendMode BlendMode
    {
        get => _blendMode;
        set => Set(ref _blendMode, value);
    }
    private ParticleBlendMode _blendMode = ParticleBlendMode.Alpha;

    [Display(GroupName = "色・ライティング", Name = "開始色", Order = 141)]
    [ColorPicker]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Color ColorStart
    {
        get => _colorStart;
        set => Set(ref _colorStart, value);
    }
    private Color _colorStart = Colors.White;

    [Display(GroupName = "色・ライティング", Name = "終了色", Order = 142)]
    [ColorPicker]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Color ColorEnd
    {
        get => _colorEnd;
        set => Set(ref _colorEnd, value);
    }
    private Color _colorEnd = Colors.White;

    [Display(GroupName = "色・ライティング", Name = "色ランダム", Order = 143)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public bool RandomColorToggle { get => _randColorToggle; set { if (Set(ref _randColorToggle, value)) NotifyAllVisibility(); } }
    private bool _randColorToggle = false;

    [Display(GroupName = "色・ライティング", Name = "色相ランダム", Order = 144)]
    [AnimationSlider("F1", "°", 0, 360)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandColorUI), true)]
    public Animation RandomHueRange { get; } = new Animation(0, 0, 360);

    [Display(GroupName = "色・ライティング", Name = "彩度ランダム", Order = 145)]
    [AnimationSlider("F1", "%", 0, 100)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandColorUI), true)]
    public Animation RandomSatRange { get; } = new Animation(0, 0, 100);

    [Display(GroupName = "色・ライティング", Name = "輝度ランダム", Order = 146)]
    [AnimationSlider("F1", "%", 0, 100)]
    [ShowPropertyEditorWhen(nameof(IsCustomRandColorUI), true)]
    public Animation RandomLumRange { get; } = new Animation(0, 0, 100);

    [Display(GroupName = "色・ライティング", Name = "自己発光強さ", Order = 147)]
    [AnimationSlider("F2", "", 0, 5)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation EmissiveIntensity { get; } = new Animation(0.0, 0, 20);

    [Display(GroupName = "色・ライティング", Name = "光の影響度", Order = 148)]
    [AnimationSlider("F0", "%", 0, 100)]
    [ShowPropertyEditorWhen(nameof(Preset), ParticlePreset.Custom)]
    public Animation LightingInfluence { get; } = new Animation(50, 0, 100);

    // ══════════════════════════════════════════════════════
    // ConfigureEffect & Trajectory Sampling
    // ══════════════════════════════════════════════════════

    private GpuTrajectoryFrame EvaluateTrajectorySample(long sampleFrame, long length, int fps, bool useBlender)
    {
        const float Deg2Rad = MathF.PI / 180f;
        float sx = (float)StartX.GetValue(sampleFrame, length, fps);
        float sy = (float)StartY.GetValue(sampleFrame, length, fps);
        float sz = (float)StartZ.GetValue(sampleFrame, length, fps);

        float ex = (float)EndX.GetValue(sampleFrame, length, fps);
        float ey = (float)EndY.GetValue(sampleFrame, length, fps);
        float ez = (float)EndZ.GetValue(sampleFrame, length, fps);
        if (SyncStartEndPosX) ex += sx;
        if (SyncStartEndPosY) ey += sy;
        if (SyncStartEndPosZ) ez += sz;

        float gx = (float)GravityX.GetValue(sampleFrame, length, fps);
        float gy = (float)GravityY.GetValue(sampleFrame, length, fps);
        float gz = (float)GravityZ.GetValue(sampleFrame, length, fps);

        Vector3 sPos = new(sx, sy, sz);
        Vector3 ePos = new(ex, ey, ez);
        Vector3 gVec = new(gx, gy, gz);
        if (useBlender)
        {
            sPos = BlenderAxisMath.BlenderToWorld(sPos);
            ePos = BlenderAxisMath.BlenderToWorld(ePos);
            gVec = BlenderAxisMath.BlenderToWorld(gVec);
        }

        float fp = (float)ForcePitch.GetValue(sampleFrame, length, fps) * Deg2Rad;
        float fy = (float)ForceYaw.GetValue(sampleFrame, length, fps) * Deg2Rad;
        float fr = (float)ForceRoll.GetValue(sampleFrame, length, fps) * Deg2Rad;
        float spd = (float)Speed.GetValue(sampleFrame, length, fps);

        float ssx = (float)ScaleStartX.GetValue(sampleFrame, length, fps) / 100f;
        float ssy = (float)ScaleStartY.GetValue(sampleFrame, length, fps) / 100f;
        float ssz = (float)ScaleStartZ.GetValue(sampleFrame, length, fps) / 100f;
        float sex = (float)ScaleEndX.GetValue(sampleFrame, length, fps) / 100f;
        float sey = (float)ScaleEndY.GetValue(sampleFrame, length, fps) / 100f;
        float sez = (float)ScaleEndZ.GetValue(sampleFrame, length, fps) / 100f;

        Vector3 scS = useBlender ? new Vector3(ssx, ssz, ssy) : new Vector3(ssx, ssy, ssz);
        Vector3 scE = useBlender ? new Vector3(sex, sez, sey) : new Vector3(sex, sey, sez);

        float rsx = (float)RotStartX.GetValue(sampleFrame, length, fps) * Deg2Rad;
        float rsy = (float)RotStartY.GetValue(sampleFrame, length, fps) * Deg2Rad;
        float rsz = (float)RotStartZ.GetValue(sampleFrame, length, fps) * Deg2Rad;
        float rex = (float)RotEndX.GetValue(sampleFrame, length, fps) * Deg2Rad;
        float rey = (float)RotEndY.GetValue(sampleFrame, length, fps) * Deg2Rad;
        float rez = (float)RotEndZ.GetValue(sampleFrame, length, fps) * Deg2Rad;

        Vector3 rotS = useBlender ? new Vector3(rsx, -rsz, -rsy) : new Vector3(rsx, rsy, rsz);
        Vector3 rotE = useBlender ? new Vector3(rex, -rez, -rey) : new Vector3(rex, rey, rez);

        float opS = Math.Clamp((float)StartOpacity.GetValue(sampleFrame, length, fps) / 100f, 0f, 1f);
        float opM = Math.Clamp((float)OpacityMapMidPoint.GetValue(sampleFrame, length, fps) / 100f, 0f, 1f);
        float opE = Math.Clamp((float)EndOpacity.GetValue(sampleFrame, length, fps) / 100f, 0f, 1f);

        return new GpuTrajectoryFrame
        {
            StartPosAndSpeed = new Vector4(sPos, spd),
            EndPosAndOpStart = new Vector4(ePos, opS),
            GravityAndOpMid = new Vector4(gVec, opM),
            ForceRadAndOpEnd = new Vector4(fp, fy, fr, opE),
            ScaleStartAndPad = new Vector4(scS, 0f),
            ScaleEndAndPad = new Vector4(scE, 0f),
            RotStartRadAndPad = new Vector4(rotS, 0f),
            RotEndRadAndPad = new Vector4(rotE, 0f),
        };
    }

    public void ConfigureEffect(ID3DEffect effect, long frame, long length, int fps)
    {
        if (effect is not ParticleD3DEffect particle) return;

        int count = Math.Clamp((int)Math.Round(ParticleCount.GetValue(frame, length, fps)), 1, 50000);
        uint seed = unchecked((uint)Math.Max(0, (int)Math.Round(Seed.GetValue(frame, length, fps))));
        float safeFps = MathF.Max(1f, fps);
        float timeSec = frame / safeFps;
        float timeScale = (float)TimeScale.GetValue(frame, length, fps) / 100f;
        float sizeScale = (float)SizeScale.GetValue(frame, length, fps) / 100f;
        float areaScale = (float)AreaScale.GetValue(frame, length, fps) / 100f;

        var custom = ParticleSimulationConfig.CreateDefault();
        bool useBlender = BlenderAxisContext.IsBlenderAxisActive;
        custom.AffectBySceneWind = AffectBySceneWind;
        custom.Fps = safeFps;
        custom.EmitterShape = EmitterShape;
        custom.EmissionMode = EmissionMode;
        custom.FixedTrajectory = FixedTrajectory;
        Vector3 rawEmitterSize = new(
            (float)EmitterSizeX.GetValue(frame, length, fps),
            (float)EmitterSizeY.GetValue(frame, length, fps),
            (float)EmitterSizeZ.GetValue(frame, length, fps));
        custom.EmitterSize = useBlender ? BlenderAxisMath.SwapAbsYZ(rawEmitterSize) : rawEmitterSize;
        custom.Lifetime = (float)Lifetime.GetValue(frame, length, fps);
        custom.LifeRandom = (float)LifeRandom.GetValue(frame, length, fps) / 100f;
        custom.CycleTimeFrames = (float)CycleTime.GetValue(frame, length, fps);
        custom.TravelTimeFrames = (float)TravelTime.GetValue(frame, length, fps);
        custom.LoopToggle = LoopToggle;

        custom.CalculationMode = CalculationMode;
        float startX = (float)StartX.GetValue(frame, length, fps);
        float startY = (float)StartY.GetValue(frame, length, fps);
        float startZ = (float)StartZ.GetValue(frame, length, fps);
        float endX = (float)EndX.GetValue(frame, length, fps);
        float endY = (float)EndY.GetValue(frame, length, fps);
        float endZ = (float)EndZ.GetValue(frame, length, fps);
        if (SyncStartEndPosX) endX += startX;
        if (SyncStartEndPosY) endY += startY;
        if (SyncStartEndPosZ) endZ += startZ;
        Vector3 rawStart = new(startX, startY, startZ);
        Vector3 rawEnd = new(endX, endY, endZ);
        custom.StartPos = useBlender ? BlenderAxisMath.BlenderToWorld(rawStart) : rawStart;
        custom.EndPos = useBlender ? BlenderAxisMath.BlenderToWorld(rawEnd) : rawEnd;
        custom.GravityArriveAtEnd = GravityArriveAtEnd;

        custom.Speed = (float)Speed.GetValue(frame, length, fps);
        custom.SpeedRandom = (float)SpeedRandom.GetValue(frame, length, fps) / 100f;
        custom.SpreadAngleDeg = (float)SpreadAngle.GetValue(frame, length, fps);
        custom.UseForceAngles = true;
        custom.ForceAnglesDeg = new Vector3(
            (float)ForcePitch.GetValue(frame, length, fps),
            (float)ForceYaw.GetValue(frame, length, fps),
            (float)ForceRoll.GetValue(frame, length, fps));
        custom.ForceRandomAnglesDeg = new Vector3(
            (float)ForceRandomPitch.GetValue(frame, length, fps),
            (float)ForceRandomYaw.GetValue(frame, length, fps),
            (float)ForceRandomRoll.GetValue(frame, length, fps));
        custom.EmitDirection = ParticleSimulationMath.ComputeForceDirection(custom.ForceAnglesDeg * (MathF.PI / 180f));

        Vector3 rawGravity = new(
            (float)GravityX.GetValue(frame, length, fps),
            (float)GravityY.GetValue(frame, length, fps),
            (float)GravityZ.GetValue(frame, length, fps));
        custom.Gravity = useBlender ? BlenderAxisMath.BlenderToWorld(rawGravity) : rawGravity;

        float airRes = Math.Clamp((float)AirResistance.GetValue(frame, length, fps) / 100f, 0f, 1f);
        custom.AirResistance = airRes;
        custom.Drag = airRes > 1e-4f ? -MathF.Log(1f - MathF.Min(0.99f, airRes)) * 2.0f : 0f;

        Vector3 rawRandPosEn = new(RandomPosToggleX ? 1f : 0f, RandomPosToggleY ? 1f : 0f, RandomPosToggleZ ? 1f : 0f);
        Vector3 rawRandPosSync = new(RandomPosSyncSEX ? 1f : 0f, RandomPosSyncSEY ? 1f : 0f, RandomPosSyncSEZ ? 1f : 0f);
        Vector3 rawRandStartPos = new(
            (float)RandomStartPosRangeX.GetValue(frame, length, fps),
            (float)RandomStartPosRangeY.GetValue(frame, length, fps),
            (float)RandomStartPosRangeZ.GetValue(frame, length, fps));
        Vector3 rawRandEndPos = new(
            (float)RandomEndPosRangeX.GetValue(frame, length, fps),
            (float)RandomEndPosRangeY.GetValue(frame, length, fps),
            (float)RandomEndPosRangeZ.GetValue(frame, length, fps));
        custom.RandomPosEnabled = useBlender ? new Vector3(rawRandPosEn.X, rawRandPosEn.Z, rawRandPosEn.Y) : rawRandPosEn;
        custom.RandomPosSyncSE = useBlender ? new Vector3(rawRandPosSync.X, rawRandPosSync.Z, rawRandPosSync.Y) : rawRandPosSync;
        custom.RandomStartPosRange = useBlender ? new Vector3(rawRandStartPos.X, rawRandStartPos.Z, rawRandStartPos.Y) : rawRandStartPos;
        custom.RandomEndPosRange = useBlender ? new Vector3(rawRandEndPos.X, rawRandEndPos.Z, rawRandEndPos.Y) : rawRandEndPos;
        custom.CurveRange = CurveToggle ? MathF.Max(0f, (float)CurveRange.GetValue(frame, length, fps)) : 0f;

        custom.TurbulenceStrength = (float)TurbulenceStrength.GetValue(frame, length, fps);
        custom.TurbulenceFreq = (float)TurbulenceFreq.GetValue(frame, length, fps);
        custom.FlutterStrength = (float)FlutterStrength.GetValue(frame, length, fps);

        custom.ShapeMode = ShapeMode;
        custom.OrientationMode = OrientationMode;
        custom.SizeBase = (float)ParticleSize.GetValue(frame, length, fps);
        custom.SizeRandom = 0f;
        custom.SizeStartMul = 1f;
        custom.SizeEndMul = 1f;
        custom.AspectRatio = 1f;
        Vector3 rawScaleStart = new(
            (float)ScaleStartX.GetValue(frame, length, fps) / 100f,
            (float)ScaleStartY.GetValue(frame, length, fps) / 100f,
            (float)ScaleStartZ.GetValue(frame, length, fps) / 100f);
        Vector3 rawScaleEnd = new(
            (float)ScaleEndX.GetValue(frame, length, fps) / 100f,
            (float)ScaleEndY.GetValue(frame, length, fps) / 100f,
            (float)ScaleEndZ.GetValue(frame, length, fps) / 100f);
        custom.ScaleStart = useBlender ? new Vector3(rawScaleStart.X, rawScaleStart.Z, rawScaleStart.Y) : rawScaleStart;
        custom.ScaleEnd = useBlender ? new Vector3(rawScaleEnd.X, rawScaleEnd.Z, rawScaleEnd.Y) : rawScaleEnd;
        custom.RandomScaleEnabled = RandomScaleToggle;
        custom.RandomScaleSyncSE = RandomScaleSyncSE;
        custom.RandomScaleSyncXYZ = RandomScaleSyncXYZ;
        custom.RandomStartScaleRange = (float)RandomStartScaleRange.GetValue(frame, length, fps) / 100f;
        custom.RandomEndScaleRange = (float)RandomEndScaleRange.GetValue(frame, length, fps) / 100f;
        custom.VelocityStretch = (float)VelocityStretch.GetValue(frame, length, fps);
        custom.UseSourceColor = UseSourceColor;

        Vector3 rawRotStart = new(
            (float)RotStartX.GetValue(frame, length, fps),
            (float)RotStartY.GetValue(frame, length, fps),
            (float)RotStartZ.GetValue(frame, length, fps));
        Vector3 rawRotEnd = new(
            (float)RotEndX.GetValue(frame, length, fps),
            (float)RotEndY.GetValue(frame, length, fps),
            (float)RotEndZ.GetValue(frame, length, fps));
        custom.RotStartDeg = useBlender ? new Vector3(rawRotStart.X, -rawRotStart.Z, -rawRotStart.Y) : rawRotStart;
        custom.RotEndDeg = useBlender ? new Vector3(rawRotEnd.X, -rawRotEnd.Z, -rawRotEnd.Y) : rawRotEnd;
        custom.RotationSpeed3DDeg = (float)RotationSpeed3D.GetValue(frame, length, fps);
        Vector3 rawRandRotEn = new(RandomRotToggleX ? 1f : 0f, RandomRotToggleY ? 1f : 0f, RandomRotToggleZ ? 1f : 0f);
        Vector3 rawRandRotSync = new(RandomRotSyncSEX ? 1f : 0f, RandomRotSyncSEY ? 1f : 0f, RandomRotSyncSEZ ? 1f : 0f);
        Vector3 rawRandStartRot = new(
            (float)RandomStartRotRangeX.GetValue(frame, length, fps),
            (float)RandomStartRotRangeY.GetValue(frame, length, fps),
            (float)RandomStartRotRangeZ.GetValue(frame, length, fps));
        Vector3 rawRandEndRot = new(
            (float)RandomEndRotRangeX.GetValue(frame, length, fps),
            (float)RandomEndRotRangeY.GetValue(frame, length, fps),
            (float)RandomEndRotRangeZ.GetValue(frame, length, fps));
        custom.RandomRotEnabled = useBlender ? new Vector3(rawRandRotEn.X, rawRandRotEn.Z, rawRandRotEn.Y) : rawRandRotEn;
        custom.RandomRotSyncSE = useBlender ? new Vector3(rawRandRotSync.X, rawRandRotSync.Z, rawRandRotSync.Y) : rawRandRotSync;
        custom.RandomStartRotRangeDeg = useBlender ? new Vector3(rawRandStartRot.X, rawRandStartRot.Z, rawRandStartRot.Y) : rawRandStartRot;
        custom.RandomEndRotRangeDeg = useBlender ? new Vector3(rawRandEndRot.X, rawRandEndRot.Z, rawRandEndRot.Y) : rawRandEndRot;

        custom.StartOpacity = Math.Clamp((float)StartOpacity.GetValue(frame, length, fps) / 100f, 0f, 1f);
        custom.EndOpacity = Math.Clamp((float)EndOpacity.GetValue(frame, length, fps) / 100f, 0f, 1f);
        custom.OpacityMapEnabled = OpacityMapToggle;
        custom.OpacityMapMid = Math.Clamp((float)OpacityMapMidPoint.GetValue(frame, length, fps) / 100f, 0f, 1f);
        custom.OpacityMapEase = Math.Clamp((float)OpacityMapEase.GetValue(frame, length, fps), 0f, 1f);
        custom.FadeInFrac = (float)FadeIn.GetValue(frame, length, fps) / 100f;
        custom.FadeOutFrac = (float)FadeOut.GetValue(frame, length, fps) / 100f;
        custom.RandomOpacityEnabled = RandomOpacityToggle;
        custom.RandomOpacityMin = Math.Clamp((float)RandomOpacityMin.GetValue(frame, length, fps) / 100f, 0f, 1f);
        custom.RandomOpacityMax = Math.Clamp((float)RandomOpacityMax.GetValue(frame, length, fps) / 100f, 0f, 1f);
        custom.TwinkleStrength = (float)TwinkleStrength.GetValue(frame, length, fps) / 100f;

        custom.BlendMode = BlendMode;
        custom.ColorStartLinear = ParticleSimulationConfig.SrgbToLinear(ColorStart);
        custom.ColorEndLinear = ParticleSimulationConfig.SrgbToLinear(ColorEnd);
        custom.HueVariation = RandomColorToggle ? ((float)RandomHueRange.GetValue(frame, length, fps) / 360f) * 0.5f : 0f;
        custom.RandomSatRange = RandomColorToggle ? (float)RandomSatRange.GetValue(frame, length, fps) / 100f : 0f;
        custom.RandomLumRange = RandomColorToggle ? (float)RandomLumRange.GetValue(frame, length, fps) / 100f : 0f;
        custom.EmissiveIntensity = (float)EmissiveIntensity.GetValue(frame, length, fps);
        custom.LightingInfluence = (float)LightingInfluence.GetValue(frame, length, fps) / 100f;

        if (Preset == ParticlePreset.Custom && FixedTrajectory)
        {
            float maxLifeSec = EmissionMode == ParticleEmissionMode.FrameInterval
                ? MathF.Max(0.05f, custom.TravelTimeFrames / safeFps)
                : MathF.Max(0.05f, custom.Lifetime * (1f + Math.Clamp(custom.LifeRandom, 0f, 0.85f)));

            float scaledNow = timeSec * MathF.Max(0f, timeScale);
            float winStart = scaledNow - maxLifeSec;
            float winSpan = MathF.Max(0.01f, maxLifeSec);
            int sampleCount = Math.Clamp((int)MathF.Ceiling(maxLifeSec * safeFps) + 1, 2, ParticleTrajectoryGpuBuffer.MaxTrajectorySamples);

            var samples = new GpuTrajectoryFrame[sampleCount];
            var hc = new HashCode();
            hc.Add(sampleCount);
            hc.Add(winStart);
            hc.Add(winSpan);
            hc.Add(useBlender);

            long maxFrame = Math.Max(0L, length);
            for (int i = 0; i < sampleCount; i++)
            {
                float tNorm = i / (float)(sampleCount - 1);
                float sampleScaledSec = winStart + winSpan * tNorm;
                long sampleFrame = timeScale > 1e-4f
                    ? Math.Clamp((long)MathF.Round((sampleScaledSec / timeScale) * safeFps), 0L, maxFrame)
                    : Math.Clamp(frame, 0L, maxFrame);

                var s = EvaluateTrajectorySample(sampleFrame, length, fps, useBlender);
                samples[i] = s;
                hc.Add(s.StartPosAndSpeed);
                hc.Add(s.EndPosAndOpStart);
                hc.Add(s.GravityAndOpMid);
                hc.Add(s.ForceRadAndOpEnd);
                hc.Add(s.ScaleStartAndPad);
                hc.Add(s.ScaleEndAndPad);
                hc.Add(s.RotStartRadAndPad);
                hc.Add(s.RotEndRadAndPad);
            }

            custom.TrajectoryFrames = samples;
            custom.TrajWindowStartSec = winStart;
            custom.TrajWindowInvSpan = 1f / winSpan;
            custom.TrajectoryHash = hc.ToHashCode();
        }
        else
        {
            custom.TrajectoryFrames = null;
            custom.TrajWindowStartSec = 0f;
            custom.TrajWindowInvSpan = 0f;
            custom.TrajectoryHash = 0;
        }

        particle.Config = ParticlePresetCatalog.ResolvePreset(
            Preset, in custom, count, seed, timeSec, timeScale, sizeScale, areaScale, Prewarm, ShowOriginal, CastShadow, UseSourceItemInPreset);
    }

    public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices)
        => new D3DPassthroughProcessor();

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return ParticleCount;
        yield return TimeScale;
        yield return SizeScale;
        yield return AreaScale;
        yield return Seed;
        yield return Lifetime;
        yield return LifeRandom;
        yield return CycleTime;
        yield return TravelTime;
        yield return EmitterSizeX;
        yield return EmitterSizeY;
        yield return EmitterSizeZ;
        yield return StartX;
        yield return StartY;
        yield return StartZ;
        yield return EndX;
        yield return EndY;
        yield return EndZ;
        yield return Speed;
        yield return SpeedRandom;
        yield return ForcePitch;
        yield return ForceYaw;
        yield return ForceRoll;
        yield return SpreadAngle;
        yield return ForceRandomPitch;
        yield return ForceRandomYaw;
        yield return ForceRandomRoll;
        yield return GravityX;
        yield return GravityY;
        yield return GravityZ;
        yield return AirResistance;
        yield return RandomStartPosRangeX;
        yield return RandomEndPosRangeX;
        yield return RandomStartPosRangeY;
        yield return RandomEndPosRangeY;
        yield return RandomStartPosRangeZ;
        yield return RandomEndPosRangeZ;
        yield return CurveRange;
        yield return TurbulenceStrength;
        yield return TurbulenceFreq;
        yield return FlutterStrength;
        yield return ParticleSize;
        yield return ScaleStartX;
        yield return ScaleStartY;
        yield return ScaleStartZ;
        yield return ScaleEndX;
        yield return ScaleEndY;
        yield return ScaleEndZ;
        yield return RandomStartScaleRange;
        yield return RandomEndScaleRange;
        yield return VelocityStretch;
        yield return RotStartX;
        yield return RotStartY;
        yield return RotStartZ;
        yield return RotEndX;
        yield return RotEndY;
        yield return RotEndZ;
        yield return RotationSpeed3D;
        yield return RandomStartRotRangeX;
        yield return RandomEndRotRangeX;
        yield return RandomStartRotRangeY;
        yield return RandomEndRotRangeY;
        yield return RandomStartRotRangeZ;
        yield return RandomEndRotRangeZ;
        yield return StartOpacity;
        yield return EndOpacity;
        yield return OpacityMapMidPoint;
        yield return OpacityMapEase;
        yield return FadeIn;
        yield return FadeOut;
        yield return RandomOpacityMin;
        yield return RandomOpacityMax;
        yield return TwinkleStrength;
        yield return RandomHueRange;
        yield return RandomSatRange;
        yield return RandomLumRange;
        yield return EmissiveIntensity;
        yield return LightingInfluence;
    }

    public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription)
        => Array.Empty<string>();
}
