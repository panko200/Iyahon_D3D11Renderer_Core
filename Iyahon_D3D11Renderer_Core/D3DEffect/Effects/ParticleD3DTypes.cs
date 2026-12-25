using System;
using System.ComponentModel.DataAnnotations;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.Effects;

public enum ParticleCalculationMode
{
    [Display(Name = "力・物理発射 (Force)")]
    Force = 0,

    [Display(Name = "最終地点指定 (EndPosition)")]
    EndPosition = 1,
}

public enum ParticlePreset
{
    [Display(Name = "カスタム（詳細設定）")]
    Custom = 0,

    [Display(Name = "雪 (Snow)")]
    Snow = 1,

    [Display(Name = "桜吹雪 (Sakura Petals)")]
    Sakura = 2,

    [Display(Name = "紙吹雪 (Confetti 3D)")]
    Confetti = 3,

    [Display(Name = "火花 (Sparks)")]
    Sparks = 4,

    [Display(Name = "光の粒 / ホタル (Fireflies)")]
    Fireflies = 5,

    [Display(Name = "雨 (Rain)")]
    Rain = 6,

    [Display(Name = "星屑 (Stardust)")]
    Stardust = 7,

    [Display(Name = "煙 / 湯気 (Smoke)")]
    Smoke = 8,

    [Display(Name = "爆発 / 拡散バースト (Burst)")]
    BurstExplosion = 9,

    [Display(Name = "元画像から粒子化 (Dissolve)")]
    DissolveSource = 10,
}

public enum ParticleEmitterShape
{
    [Display(Name = "直方体 (Box)")]
    Box = 0,

    [Display(Name = "球体内部 (Sphere)")]
    Sphere = 1,

    [Display(Name = "球面 (Sphere Surface)")]
    SphereSurface = 2,

    [Display(Name = "リング (Ring)")]
    Ring = 3,

    [Display(Name = "平面 (Plane)")]
    Plane = 4,

    [Display(Name = "点 / 噴射 (Point)")]
    Point = 5,

    [Display(Name = "元画像の不透明部分 (Source Alpha)")]
    SourceImageAlpha = 6,
}

public enum ParticleEmissionMode
{
    [Display(Name = "連続ループ発生 (Continuous)")]
    Continuous = 0,

    [Display(Name = "一斉バースト発生 (Burst)")]
    Burst = 1,

    [Display(Name = "フレーム周期発生 (Cycle/Travel)")]
    FrameInterval = 2,
}

public enum ParticleShapeMode
{
    [Display(Name = "ソフト円 / ボケ (Soft Circle)")]
    SoftCircle = 0,

    [Display(Name = "ハード円 / ドット (Hard Circle)")]
    HardCircle = 1,

    [Display(Name = "キラキラ星 (Star)")]
    Star = 2,

    [Display(Name = "花びら (Petal)")]
    Petal = 3,

    [Display(Name = "火花 / 線条 (Spark)")]
    Spark = 4,

    [Display(Name = "光輪 (Ring)")]
    Ring = 5,

    [Display(Name = "元アイテム（3Dモデル/図形/画像）")]
    SourceTexture = 6,

    [Display(Name = "カード板 (Quad Card)")]
    QuadCard = 7,

    [Display(Name = "3D立方体 (3D Cube)")]
    Cube3D = 8,

    [Display(Name = "3Dダイヤ / 八面体 (3D Diamond)")]
    Diamond3D = 9,
}

public enum ParticleOrientationMode
{
    [Display(Name = "XYZ軸ビルボード (カメラ正面)")]
    Billboard = 0,

    [Display(Name = "進行方向を向く (3D / 速度伸縮)")]
    VelocityAligned = 1,

    [Display(Name = "3D自由回転 (Free 3D)")]
    Free3D = 2,

    [Display(Name = "Y軸ビルボード (水平のみカメラ向き)")]
    BillboardY = 3,

    [Display(Name = "進行方向を向く (2Dスクリーン)")]
    VelocityAligned2D = 4,
}

public enum ParticleBlendMode
{
    [Display(Name = "通常透過 (Alpha / OIT)")]
    Alpha = 0,

    [Display(Name = "加算発光 (Additive Glow)")]
    Additive = 1,
}

[StructLayout(LayoutKind.Sequential)]
public struct GpuParticleSpawnPoint
{
    public Vector2 Uv;
    public Vector2 Pad;
    public Vector4 LinearColor;
}

/// <summary>
/// GPU 軌道固定 (FixedTrajectory) ルックアップ用のタイムラインサンプル点 (128 bytes)。
/// 発生時刻のアニメーション値を CPU で最大 256 点サンプリングし、VS/CS から線形補間で高速参照する。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuTrajectoryFrame
{
    public Vector4 StartPosAndSpeed;  // xyz = StartPos, w = ForceSpeed
    public Vector4 EndPosAndOpStart;  // xyz = EndPos (同期加算済), w = OpacityStart (0..1)
    public Vector4 GravityAndOpMid;   // xyz = Gravity, w = OpacityMid (0..1)
    public Vector4 ForceRadAndOpEnd;  // xyz = Force(Pitch,Yaw,Roll) rad, w = OpacityEnd (0..1)
    public Vector4 ScaleStartAndPad;  // xyz = ScaleStart (1.0=100%), w = 0
    public Vector4 ScaleEndAndPad;    // xyz = ScaleEnd (1.0=100%), w = 0
    public Vector4 RotStartRadAndPad; // xyz = RotStart (rad), w = 0
    public Vector4 RotEndRadAndPad;   // xyz = RotEnd (rad), w = 0
}

/// <summary>
/// 軌道固定 (t8) 用 Dynamic StructuredBuffer とダミー SRV を管理する軽量バッファ。
/// </summary>
internal sealed class ParticleTrajectoryGpuBuffer : IDisposable
{
    public const int MaxTrajectorySamples = 256;

    private IntPtr _devicePtr;
    private ID3D11Buffer? _dummyBuffer;
    private ID3D11ShaderResourceView? _dummySrv;
    private ID3D11Buffer? _trajBuffer;
    private ID3D11ShaderResourceView? _trajSrv;
    private int _lastHash;
    private int _lastCount;

    public ID3D11ShaderResourceView? GetOrUploadSrv(
        ID3D11Device device,
        ID3D11DeviceContext ctx,
        GpuTrajectoryFrame[]? frames,
        int trajHash)
    {
        EnsureInitialized(device);
        if (frames == null || frames.Length == 0 || _trajBuffer == null || _trajSrv == null)
            return _dummySrv;

        int uploadCount = Math.Min(frames.Length, MaxTrajectorySamples);
        if (_lastHash == trajHash && _lastCount == uploadCount)
            return _trajSrv;

        unsafe
        {
            var mapped = ctx.Map(_trajBuffer, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
            try
            {
                var src = MemoryMarshal.AsBytes(frames.AsSpan(0, uploadCount));
                var dst = new Span<byte>(mapped.DataPointer.ToPointer(), src.Length);
                src.CopyTo(dst);
            }
            finally
            {
                ctx.Unmap(_trajBuffer, 0);
            }
        }

        _lastHash = trajHash;
        _lastCount = uploadCount;
        return _trajSrv;
    }

    private void EnsureInitialized(ID3D11Device device)
    {
        if (_devicePtr == device.NativePointer && _dummySrv != null && _trajSrv != null)
            return;

        Dispose();
        _devicePtr = device.NativePointer;

        int stride = Marshal.SizeOf<GpuTrajectoryFrame>();
        unsafe
        {
            var dummy = default(GpuTrajectoryFrame);
            _dummyBuffer = device.CreateBuffer(
                new BufferDescription(stride, BindFlags.ShaderResource, ResourceUsage.Immutable, CpuAccessFlags.None,
                    ResourceOptionFlags.BufferStructured, stride),
                new SubresourceData((IntPtr)(&dummy), stride));
            _dummySrv = device.CreateShaderResourceView(_dummyBuffer, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = ShaderResourceViewDimension.Buffer,
                Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = 1 },
            });
        }

        _trajBuffer = device.CreateBuffer(new BufferDescription(
            stride * MaxTrajectorySamples,
            BindFlags.ShaderResource,
            ResourceUsage.Dynamic,
            CpuAccessFlags.Write,
            ResourceOptionFlags.BufferStructured,
            stride));
        _trajSrv = device.CreateShaderResourceView(_trajBuffer, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = ShaderResourceViewDimension.Buffer,
            Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = MaxTrajectorySamples },
        });
    }

    public void Dispose()
    {
        _trajSrv?.Dispose(); _trajSrv = null;
        _trajBuffer?.Dispose(); _trajBuffer = null;
        _dummySrv?.Dispose(); _dummySrv = null;
        _dummyBuffer?.Dispose(); _dummyBuffer = null;
        _lastHash = 0;
        _lastCount = 0;
        _devicePtr = IntPtr.Zero;
    }
}

public struct ParticleSimulationConfig
{
    public int ParticleCount;
    public uint Seed;
    public float TimeSec;
    public bool Prewarm;
    public bool ShowOriginal;
    public bool CastShadow;
    public bool AffectBySceneWind;

    public ParticleEmitterShape EmitterShape;
    public Vector3 EmitterSize;

    public ParticleEmissionMode EmissionMode;
    public float Lifetime;
    public float LifeRandom;
    public float BurstStaggerSec;

    public float Speed;
    public float SpeedRandom;
    public float SpreadAngleDeg;
    public Vector3 EmitDirection;
    public float Drag;

    public Vector3 Gravity;
    public float TurbulenceStrength;
    public float TurbulenceFreq;
    public float FlutterStrength;

    public float SizeBase;
    public float SizeRandom;
    public float SizeStartMul;
    public float SizeEndMul;
    public float AspectRatio;
    public float VelocityStretch;

    public float RotationSpeed3DDeg;
    public float FadeInFrac;
    public float FadeOutFrac;
    public float TwinkleStrength;

    public ParticleShapeMode ShapeMode;
    public ParticleOrientationMode OrientationMode;
    public ParticleBlendMode BlendMode;

    public Vector4 ColorStartLinear;
    public Vector4 ColorEndLinear;
    public float HueVariation;
    public float EmissiveIntensity;
    public float LightingInfluence;
    public float LightIntensity;
    public bool UseSourceColor;

    // ── Phase 11.6: Particles3D-style Extensions ──
    public ParticleCalculationMode CalculationMode;
    public float Fps;
    public float CycleTimeFrames;
    public float TravelTimeFrames;
    public bool LoopToggle;
    public bool FixedTrajectory;

    public Vector3 StartPos;
    public Vector3 EndPos;
    public bool UseForceAngles;
    public Vector3 ForceAnglesDeg;
    public Vector3 ForceRandomAnglesDeg;
    public float AirResistance;
    public bool GravityArriveAtEnd;
    public float CurveRange;

    public Vector3 RandomPosEnabled;
    public Vector3 RandomPosSyncSE;
    public Vector3 RandomStartPosRange;
    public Vector3 RandomEndPosRange;

    public Vector3 ScaleStart;
    public Vector3 ScaleEnd;
    public bool RandomScaleEnabled;
    public bool RandomScaleSyncSE;
    public bool RandomScaleSyncXYZ;
    public float RandomStartScaleRange;
    public float RandomEndScaleRange;

    public Vector3 RotStartDeg;
    public Vector3 RotEndDeg;
    public Vector3 RandomRotEnabled;
    public Vector3 RandomRotSyncSE;
    public Vector3 RandomStartRotRangeDeg;
    public Vector3 RandomEndRotRangeDeg;

    public float StartOpacity;
    public float EndOpacity;
    public bool OpacityMapEnabled;
    public float OpacityMapMid;
    public float OpacityMapEase;
    public bool RandomOpacityEnabled;
    public float RandomOpacityMin;
    public float RandomOpacityMax;

    public float RandomSatRange;
    public float RandomLumRange;

    public GpuTrajectoryFrame[]? TrajectoryFrames;
    public float TrajWindowStartSec;
    public float TrajWindowInvSpan;
    public int TrajectoryHash;

    public static ParticleSimulationConfig CreateDefault() => new()
    {
        ParticleCount = 150,
        Seed = 1,
        TimeSec = 0f,
        Prewarm = true,
        ShowOriginal = false,
        CastShadow = false,
        AffectBySceneWind = true,
        EmitterShape = ParticleEmitterShape.Box,
        EmitterSize = new Vector3(800f, 500f, 400f),
        EmissionMode = ParticleEmissionMode.Continuous,
        Lifetime = 3.5f,
        LifeRandom = 0.35f,
        BurstStaggerSec = 0.05f,
        Speed = 90f,
        SpeedRandom = 0.40f,
        SpreadAngleDeg = 180f,
        EmitDirection = new Vector3(0f, 1f, 0f),
        Drag = 0.25f,
        Gravity = new Vector3(0f, 60f, 0f),
        TurbulenceStrength = 45f,
        TurbulenceFreq = 0.8f,
        FlutterStrength = 15f,
        SizeBase = 40f,
        SizeRandom = 0.45f,
        SizeStartMul = 1.0f,
        SizeEndMul = 0.6f,
        AspectRatio = 1.0f,
        VelocityStretch = 1.0f,
        RotationSpeed3DDeg = 90f,
        FadeInFrac = 0.15f,
        FadeOutFrac = 0.30f,
        TwinkleStrength = 0f,
        ShapeMode = ParticleShapeMode.SourceTexture,
        OrientationMode = ParticleOrientationMode.Free3D,
        BlendMode = ParticleBlendMode.Alpha,
        ColorStartLinear = Vector4.One,
        ColorEndLinear = Vector4.One,
        HueVariation = 0f,
        EmissiveIntensity = 0f,
        LightingInfluence = 0.5f,
        LightIntensity = 0.5f,
        UseSourceColor = false,

        CalculationMode = ParticleCalculationMode.Force,
        Fps = 60f,
        CycleTimeFrames = 2f,
        TravelTimeFrames = 120f,
        LoopToggle = true,
        FixedTrajectory = false,
        StartPos = Vector3.Zero,
        EndPos = new Vector3(0f, 300f, 0f),
        UseForceAngles = false,
        ForceAnglesDeg = new Vector3(-90f, 0f, 0f),
        ForceRandomAnglesDeg = Vector3.Zero,
        AirResistance = 0f,
        GravityArriveAtEnd = true,
        CurveRange = 0f,
        RandomPosEnabled = Vector3.Zero,
        RandomPosSyncSE = Vector3.One,
        RandomStartPosRange = Vector3.Zero,
        RandomEndPosRange = Vector3.Zero,
        ScaleStart = Vector3.One,
        ScaleEnd = new Vector3(0.6f, 0.6f, 0.6f),
        RandomScaleEnabled = false,
        RandomScaleSyncSE = false,
        RandomScaleSyncXYZ = true,
        RandomStartScaleRange = 0f,
        RandomEndScaleRange = 0f,
        RotStartDeg = Vector3.Zero,
        RotEndDeg = Vector3.Zero,
        RandomRotEnabled = Vector3.Zero,
        RandomRotSyncSE = Vector3.Zero,
        RandomStartRotRangeDeg = Vector3.Zero,
        RandomEndRotRangeDeg = Vector3.Zero,
        StartOpacity = 1f,
        EndOpacity = 1f,
        OpacityMapEnabled = false,
        OpacityMapMid = 1f,
        OpacityMapEase = 0.7f,
        RandomOpacityEnabled = false,
        RandomOpacityMin = 0.5f,
        RandomOpacityMax = 1f,
        RandomSatRange = 0f,
        RandomLumRange = 0f,
        TrajectoryFrames = null,
        TrajWindowStartSec = 0f,
        TrajWindowInvSpan = 0f,
        TrajectoryHash = 0,
    };

    public static float SrgbChannelToLinear(float c)
    {
        c = Math.Clamp(c, 0f, 1f);
        return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }

    public static Vector4 SrgbToLinear(Color c) => new(
        SrgbChannelToLinear(c.R / 255f),
        SrgbChannelToLinear(c.G / 255f),
        SrgbChannelToLinear(c.B / 255f),
        c.A / 255f);

    public static Vector4 SrgbToLinear(float r, float g, float b, float a = 1f) => new(
        SrgbChannelToLinear(r),
        SrgbChannelToLinear(g),
        SrgbChannelToLinear(b),
        a);
}

public static class ParticlePresetCatalog
{
    public static ParticleSimulationConfig ResolvePreset(
        ParticlePreset preset,
        in ParticleSimulationConfig customBase,
        int count,
        uint seed,
        float timeSec,
        float timeScale,
        float sizeScale,
        float areaScale,
        bool prewarm,
        bool showOriginal,
        bool castShadow,
        bool useSourceItemInPreset = false)
    {
        float scaledTime = timeSec * MathF.Max(0f, timeScale);
        float sScale = MathF.Max(0.05f, sizeScale);
        float aScale = MathF.Max(0.05f, areaScale);
        int clampedCount = Math.Clamp(count, 1, 50000);

        if (preset == ParticlePreset.Custom)
        {
            var cfg = customBase;
            cfg.ParticleCount = clampedCount;
            cfg.Seed = seed;
            cfg.TimeSec = scaledTime;
            cfg.Prewarm = prewarm;
            cfg.ShowOriginal = showOriginal;
            cfg.CastShadow = castShadow;
            cfg.SizeBase *= sScale;
            cfg.EmitterSize *= aScale;
            cfg.Lifetime = MathF.Max(0.05f, cfg.Lifetime);
            return cfg;
        }

        var p = ParticleSimulationConfig.CreateDefault();
        p.ParticleCount = clampedCount;
        p.Seed = seed;
        p.TimeSec = scaledTime;
        p.Prewarm = prewarm;
        p.AffectBySceneWind = customBase.AffectBySceneWind;
        p.ShowOriginal = showOriginal;
        p.CastShadow = castShadow;

        switch (preset)
        {
            case ParticlePreset.Snow:
                p.EmitterShape = ParticleEmitterShape.Box;
                p.EmitterSize = new Vector3(1600f, 900f, 1000f) * aScale;
                p.EmissionMode = ParticleEmissionMode.Continuous;
                p.Lifetime = 5.5f;
                p.LifeRandom = 0.35f;
                p.Speed = 35f;
                p.SpeedRandom = 0.45f;
                p.SpreadAngleDeg = 45f;
                p.EmitDirection = new Vector3(0.15f, 1f, 0f);
                p.Gravity = new Vector3(10f, 95f, 0f);
                p.Drag = 0.6f;
                p.TurbulenceStrength = 55f;
                p.TurbulenceFreq = 0.65f;
                p.FlutterStrength = 28f;
                p.SizeBase = 18f * sScale;
                p.SizeRandom = 0.55f;
                p.SizeStartMul = 0.9f;
                p.SizeEndMul = 0.8f;
                p.ShapeMode = ParticleShapeMode.SoftCircle;
                p.OrientationMode = ParticleOrientationMode.Billboard;
                p.BlendMode = ParticleBlendMode.Alpha;
                p.ColorStartLinear = ParticleSimulationConfig.SrgbToLinear(0.95f, 0.98f, 1f, 0.92f);
                p.ColorEndLinear = ParticleSimulationConfig.SrgbToLinear(0.85f, 0.93f, 1f, 0.85f);
                p.EmissiveIntensity = 0.45f;
                p.LightingInfluence = 0.35f;
                p.FadeInFrac = 0.15f;
                p.FadeOutFrac = 0.25f;
                break;

            case ParticlePreset.Sakura:
                p.EmitterShape = ParticleEmitterShape.Box;
                p.EmitterSize = new Vector3(1600f, 900f, 900f) * aScale;
                p.EmissionMode = ParticleEmissionMode.Continuous;
                p.Lifetime = 5.0f;
                p.LifeRandom = 0.30f;
                p.Speed = 75f;
                p.SpeedRandom = 0.40f;
                p.SpreadAngleDeg = 55f;
                p.EmitDirection = new Vector3(0.6f, 0.7f, 0.1f);
                p.Gravity = new Vector3(35f, 110f, 0f);
                p.Drag = 0.8f;
                p.TurbulenceStrength = 70f;
                p.TurbulenceFreq = 1.1f;
                p.FlutterStrength = 42f;
                p.RotationSpeed3DDeg = 190f;
                p.SizeBase = 24f * sScale;
                p.SizeRandom = 0.35f;
                p.SizeStartMul = 1.0f;
                p.SizeEndMul = 0.9f;
                p.ShapeMode = ParticleShapeMode.Petal;
                p.OrientationMode = ParticleOrientationMode.Free3D;
                p.BlendMode = ParticleBlendMode.Alpha;
                p.ColorStartLinear = ParticleSimulationConfig.SrgbToLinear(1f, 0.74f, 0.85f, 0.96f);
                p.ColorEndLinear = ParticleSimulationConfig.SrgbToLinear(1f, 0.88f, 0.93f, 0.90f);
                p.HueVariation = 0.04f;
                p.EmissiveIntensity = 0.25f;
                p.LightingInfluence = 0.55f;
                p.FadeInFrac = 0.12f;
                p.FadeOutFrac = 0.22f;
                break;

            case ParticlePreset.Confetti:
                p.EmitterShape = ParticleEmitterShape.Box;
                p.EmitterSize = new Vector3(1400f, 600f, 800f) * aScale;
                p.EmissionMode = ParticleEmissionMode.Continuous;
                p.Lifetime = 4.2f;
                p.LifeRandom = 0.25f;
                p.Speed = 120f;
                p.SpeedRandom = 0.45f;
                p.SpreadAngleDeg = 75f;
                p.EmitDirection = new Vector3(0f, 1f, 0f);
                p.Gravity = new Vector3(0f, 160f, 0f);
                p.Drag = 0.9f;
                p.TurbulenceStrength = 50f;
                p.TurbulenceFreq = 1.3f;
                p.FlutterStrength = 55f;
                p.RotationSpeed3DDeg = 320f;
                p.SizeBase = 22f * sScale;
                p.SizeRandom = 0.35f;
                p.AspectRatio = 0.58f;
                p.ShapeMode = ParticleShapeMode.QuadCard;
                p.OrientationMode = ParticleOrientationMode.Free3D;
                p.BlendMode = ParticleBlendMode.Alpha;
                p.ColorStartLinear = ParticleSimulationConfig.SrgbToLinear(1f, 0.28f, 0.35f, 1f);
                p.ColorEndLinear = ParticleSimulationConfig.SrgbToLinear(1f, 0.82f, 0.20f, 1f);
                p.HueVariation = 1.0f;
                p.EmissiveIntensity = 0.2f;
                p.LightingInfluence = 0.7f;
                p.FadeInFrac = 0.08f;
                p.FadeOutFrac = 0.18f;
                break;

            case ParticlePreset.Sparks:
                p.EmitterShape = ParticleEmitterShape.Point;
                p.EmitterSize = new Vector3(40f, 40f, 40f) * aScale;
                p.EmissionMode = ParticleEmissionMode.Continuous;
                p.Lifetime = 1.6f;
                p.LifeRandom = 0.45f;
                p.Speed = 520f;
                p.SpeedRandom = 0.55f;
                p.SpreadAngleDeg = 110f;
                p.EmitDirection = new Vector3(0f, -1f, 0f);
                p.Gravity = new Vector3(0f, 420f, 0f);
                p.Drag = 0.45f;
                p.TurbulenceStrength = 25f;
                p.TurbulenceFreq = 2.2f;
                p.FlutterStrength = 0f;
                p.SizeBase = 14f * sScale;
                p.SizeRandom = 0.45f;
                p.SizeStartMul = 1.1f;
                p.SizeEndMul = 0.25f;
                p.VelocityStretch = 2.4f;
                p.ShapeMode = ParticleShapeMode.Spark;
                p.OrientationMode = ParticleOrientationMode.VelocityAligned;
                p.BlendMode = ParticleBlendMode.Additive;
                p.ColorStartLinear = ParticleSimulationConfig.SrgbToLinear(1f, 0.88f, 0.45f, 1f);
                p.ColorEndLinear = ParticleSimulationConfig.SrgbToLinear(1f, 0.22f, 0.04f, 0.85f);
                p.HueVariation = 0.06f;
                p.EmissiveIntensity = 2.2f;
                p.LightingInfluence = 0f;
                p.FadeInFrac = 0.04f;
                p.FadeOutFrac = 0.40f;
                break;

            case ParticlePreset.Fireflies:
                p.EmitterShape = ParticleEmitterShape.Box;
                p.EmitterSize = new Vector3(1400f, 800f, 900f) * aScale;
                p.EmissionMode = ParticleEmissionMode.Continuous;
                p.Lifetime = 4.8f;
                p.LifeRandom = 0.40f;
                p.Speed = 30f;
                p.SpeedRandom = 0.50f;
                p.SpreadAngleDeg = 180f;
                p.EmitDirection = new Vector3(0f, -1f, 0f);
                p.Gravity = new Vector3(0f, -12f, 0f);
                p.Drag = 0.5f;
                p.TurbulenceStrength = 85f;
                p.TurbulenceFreq = 0.9f;
                p.FlutterStrength = 25f;
                p.SizeBase = 26f * sScale;
                p.SizeRandom = 0.50f;
                p.SizeStartMul = 0.8f;
                p.SizeEndMul = 0.8f;
                p.TwinkleStrength = 0.75f;
                p.ShapeMode = ParticleShapeMode.SoftCircle;
                p.OrientationMode = ParticleOrientationMode.Billboard;
                p.BlendMode = ParticleBlendMode.Additive;
                p.ColorStartLinear = ParticleSimulationConfig.SrgbToLinear(0.75f, 1f, 0.35f, 0.95f);
                p.ColorEndLinear = ParticleSimulationConfig.SrgbToLinear(1f, 0.82f, 0.25f, 0.85f);
                p.HueVariation = 0.12f;
                p.EmissiveIntensity = 1.6f;
                p.LightingInfluence = 0f;
                p.FadeInFrac = 0.22f;
                p.FadeOutFrac = 0.30f;
                break;

            case ParticlePreset.Rain:
                p.EmitterShape = ParticleEmitterShape.Plane;
                p.EmitterSize = new Vector3(1800f, 900f, 1100f) * aScale;
                p.EmissionMode = ParticleEmissionMode.Continuous;
                p.Lifetime = 1.1f;
                p.LifeRandom = 0.20f;
                p.Speed = 1400f;
                p.SpeedRandom = 0.20f;
                p.SpreadAngleDeg = 4f;
                p.EmitDirection = new Vector3(0.08f, 1f, 0f);
                p.Gravity = new Vector3(0f, 600f, 0f);
                p.Drag = 0f;
                p.TurbulenceStrength = 4f;
                p.TurbulenceFreq = 1.0f;
                p.SizeBase = 16f * sScale;
                p.SizeRandom = 0.25f;
                p.VelocityStretch = 4.5f;
                p.ShapeMode = ParticleShapeMode.Spark;
                p.OrientationMode = ParticleOrientationMode.VelocityAligned;
                p.BlendMode = ParticleBlendMode.Alpha;
                p.ColorStartLinear = ParticleSimulationConfig.SrgbToLinear(0.72f, 0.86f, 1f, 0.55f);
                p.ColorEndLinear = ParticleSimulationConfig.SrgbToLinear(0.82f, 0.92f, 1f, 0.35f);
                p.EmissiveIntensity = 0.35f;
                p.LightingInfluence = 0.25f;
                p.FadeInFrac = 0.05f;
                p.FadeOutFrac = 0.15f;
                break;

            case ParticlePreset.Stardust:
                p.EmitterShape = ParticleEmitterShape.Sphere;
                p.EmitterSize = new Vector3(1200f, 800f, 800f) * aScale;
                p.EmissionMode = ParticleEmissionMode.Continuous;
                p.Lifetime = 4.0f;
                p.LifeRandom = 0.40f;
                p.Speed = 40f;
                p.SpeedRandom = 0.60f;
                p.SpreadAngleDeg = 180f;
                p.EmitDirection = new Vector3(0f, -1f, 0f);
                p.Gravity = new Vector3(0f, -15f, 0f);
                p.Drag = 0.4f;
                p.TurbulenceStrength = 45f;
                p.TurbulenceFreq = 0.7f;
                p.RotationSpeed3DDeg = 80f;
                p.TwinkleStrength = 0.85f;
                p.SizeBase = 24f * sScale;
                p.SizeRandom = 0.55f;
                p.ShapeMode = ParticleShapeMode.Star;
                p.OrientationMode = ParticleOrientationMode.Billboard;
                p.BlendMode = ParticleBlendMode.Additive;
                p.ColorStartLinear = ParticleSimulationConfig.SrgbToLinear(0.65f, 0.85f, 1f, 1f);
                p.ColorEndLinear = ParticleSimulationConfig.SrgbToLinear(1f, 0.72f, 0.96f, 0.9f);
                p.HueVariation = 0.35f;
                p.EmissiveIntensity = 1.9f;
                p.LightingInfluence = 0f;
                p.FadeInFrac = 0.20f;
                p.FadeOutFrac = 0.30f;
                break;

            case ParticlePreset.Smoke:
                p.EmitterShape = ParticleEmitterShape.Sphere;
                p.EmitterSize = new Vector3(140f, 80f, 140f) * aScale;
                p.EmissionMode = ParticleEmissionMode.Continuous;
                p.Lifetime = 3.8f;
                p.LifeRandom = 0.30f;
                p.Speed = 95f;
                p.SpeedRandom = 0.30f;
                p.SpreadAngleDeg = 28f;
                p.EmitDirection = new Vector3(0f, -1f, 0f);
                p.Gravity = new Vector3(8f, -55f, 0f);
                p.Drag = 0.55f;
                p.TurbulenceStrength = 60f;
                p.TurbulenceFreq = 0.7f;
                p.RotationSpeed3DDeg = 45f;
                p.SizeBase = 85f * sScale;
                p.SizeRandom = 0.35f;
                p.SizeStartMul = 0.45f;
                p.SizeEndMul = 2.1f;
                p.ShapeMode = ParticleShapeMode.SoftCircle;
                p.OrientationMode = ParticleOrientationMode.Billboard;
                p.BlendMode = ParticleBlendMode.Alpha;
                p.ColorStartLinear = ParticleSimulationConfig.SrgbToLinear(0.86f, 0.88f, 0.92f, 0.42f);
                p.ColorEndLinear = ParticleSimulationConfig.SrgbToLinear(0.65f, 0.68f, 0.74f, 0.20f);
                p.EmissiveIntensity = 0.05f;
                p.LightingInfluence = 0.75f;
                p.FadeInFrac = 0.18f;
                p.FadeOutFrac = 0.45f;
                break;

            case ParticlePreset.BurstExplosion:
                p.EmitterShape = ParticleEmitterShape.SphereSurface;
                p.EmitterSize = new Vector3(30f, 30f, 30f) * aScale;
                p.EmissionMode = ParticleEmissionMode.Burst;
                p.Prewarm = false;
                p.Lifetime = 2.2f;
                p.LifeRandom = 0.30f;
                p.BurstStaggerSec = 0.06f;
                p.Speed = 620f;
                p.SpeedRandom = 0.45f;
                p.SpreadAngleDeg = 180f;
                p.EmitDirection = new Vector3(0f, -1f, 0f);
                p.Gravity = new Vector3(0f, 240f, 0f);
                p.Drag = 1.6f;
                p.TurbulenceStrength = 25f;
                p.TurbulenceFreq = 1.8f;
                p.SizeBase = 24f * sScale;
                p.SizeRandom = 0.45f;
                p.SizeStartMul = 1.25f;
                p.SizeEndMul = 0.15f;
                p.VelocityStretch = 1.6f;
                p.ShapeMode = ParticleShapeMode.Spark;
                p.OrientationMode = ParticleOrientationMode.VelocityAligned;
                p.BlendMode = ParticleBlendMode.Additive;
                p.ColorStartLinear = ParticleSimulationConfig.SrgbToLinear(1f, 0.92f, 0.55f, 1f);
                p.ColorEndLinear = ParticleSimulationConfig.SrgbToLinear(1f, 0.20f, 0.05f, 0.9f);
                p.HueVariation = 0.08f;
                p.EmissiveIntensity = 2.5f;
                p.LightingInfluence = 0f;
                p.FadeInFrac = 0.02f;
                p.FadeOutFrac = 0.45f;
                break;

            case ParticlePreset.DissolveSource:
                p.EmitterShape = ParticleEmitterShape.SourceImageAlpha;
                p.EmitterSize = new Vector3(0f, 0f, 16f) * aScale;
                p.EmissionMode = ParticleEmissionMode.Burst;
                p.Prewarm = false;
                p.ShowOriginal = false;
                p.Lifetime = 2.4f;
                p.LifeRandom = 0.35f;
                p.BurstStaggerSec = 0.35f;
                p.Speed = 140f;
                p.SpeedRandom = 0.50f;
                p.SpreadAngleDeg = 85f;
                p.EmitDirection = new Vector3(0.4f, -0.8f, 0.2f);
                p.Gravity = new Vector3(30f, -90f, 0f);
                p.Drag = 0.5f;
                p.TurbulenceStrength = 65f;
                p.TurbulenceFreq = 1.4f;
                p.RotationSpeed3DDeg = 180f;
                p.SizeBase = 16f * sScale;
                p.SizeRandom = 0.40f;
                p.SizeStartMul = 1.0f;
                p.SizeEndMul = 0.1f;
                p.ShapeMode = ParticleShapeMode.SoftCircle;
                p.OrientationMode = ParticleOrientationMode.Billboard;
                p.BlendMode = ParticleBlendMode.Alpha;
                p.UseSourceColor = true;
                p.ColorStartLinear = Vector4.One;
                p.ColorEndLinear = Vector4.One;
                p.EmissiveIntensity = 0.25f;
                p.LightingInfluence = 0.4f;
                p.FadeInFrac = 0.05f;
                p.FadeOutFrac = 0.35f;
                break;
        }

        if (useSourceItemInPreset)
        {
            p.ShapeMode = ParticleShapeMode.SourceTexture;
            p.BlendMode = ParticleBlendMode.Alpha;
            p.ColorStartLinear = Vector4.One;
            p.ColorEndLinear = Vector4.One;
            p.EmissiveIntensity = 0f;
            p.LightingInfluence = 0.7f;
            if (preset == ParticlePreset.Rain || preset == ParticlePreset.Sparks || preset == ParticlePreset.BurstExplosion)
                p.VelocityStretch = 0.25f;
        }

        p.ScaleStart = new Vector3(p.SizeStartMul, p.SizeStartMul * p.AspectRatio, p.SizeStartMul);
        p.ScaleEnd = new Vector3(p.SizeEndMul, p.SizeEndMul * p.AspectRatio, p.SizeEndMul);
        p.AspectRatio = 1.0f;
        p.StartOpacity = 1.0f;
        p.EndOpacity = 1.0f;
        p.OpacityMapEnabled = false;
        p.FixedTrajectory = false;
        p.TrajectoryFrames = null;
        p.UseForceAngles = false;
        p.CalculationMode = ParticleCalculationMode.Force;

        return p;
    }
}

public static class ParticleSimulationMath
{
    public static void ApplySceneWind(ref ParticleSimulationConfig cfg, in Lighting.SceneWindField wind)
    {
        if (!cfg.AffectBySceneWind || !wind.IsActive) return;
        Vector3 windDirYmm = wind.GetBaseDirectionYmm();
        Vector3 windAccel = windDirYmm * (wind.Strength * 180f);
        cfg.Gravity += windAccel;
        if (cfg.TrajectoryFrames != null && cfg.TrajectoryFrames.Length > 0)
        {
            var src = cfg.TrajectoryFrames;
            var shifted = new GpuTrajectoryFrame[src.Length];
            for (int i = 0; i < src.Length; i++)
            {
                var f = src[i];
                f.GravityAndOpMid = new Vector4(
                    f.GravityAndOpMid.X + windAccel.X,
                    f.GravityAndOpMid.Y + windAccel.Y,
                    f.GravityAndOpMid.Z + windAccel.Z,
                    f.GravityAndOpMid.W);
                shifted[i] = f;
            }
            cfg.TrajectoryFrames = shifted;
            cfg.TrajectoryHash = HashCode.Combine(cfg.TrajectoryHash, wind.ComputeHash());
        }
        float turbBoost = wind.TurbulenceStrength * wind.Strength * 45f;
        if (turbBoost > 1e-3f)
        {
            cfg.TurbulenceStrength = MathF.Max(cfg.TurbulenceStrength, turbBoost) + MathF.Min(cfg.TurbulenceStrength, turbBoost) * 0.35f;
            if (cfg.TurbulenceFreq < 0.05f)
                cfg.TurbulenceFreq = MathF.Max(0.1f, wind.TurbulenceFrequency);
            else
                cfg.TurbulenceFreq = cfg.TurbulenceFreq * 0.5f + wind.TurbulenceFrequency * 0.5f;
        }
    }

    public static uint HashUInt(uint x)
    {
        x ^= x >> 16;
        x *= 0x7FEB352Du;
        x ^= x >> 15;
        x *= 0x846CA68Bu;
        x ^= x >> 16;
        return x;
    }

    public static float Hash01(uint instanceId, uint seed, uint salt)
    {
        uint h = HashUInt(instanceId * 0x9E3779B9u ^ seed * 0x85EBCA6Bu ^ salt * 0xC2B2AE35u);
        return (h & 0x00FFFFFFu) * (1.0f / 16777216.0f);
    }

    public static Vector3 HsvOffset(Vector3 linearRgb, float hueShift)
        => HslAdjustLinear(linearRgb, hueShift, 0f, 0f);

    public static Vector3 HslAdjustLinear(Vector3 linearRgb, float hueShiftTurns, float satDelta, float lumDelta)
    {
        if (MathF.Abs(hueShiftTurns) < 1e-4f && MathF.Abs(satDelta) < 1e-4f && MathF.Abs(lumDelta) < 1e-4f)
            return linearRgb;

        float r = MathF.Sqrt(MathF.Max(0f, linearRgb.X));
        float g = MathF.Sqrt(MathF.Max(0f, linearRgb.Y));
        float b = MathF.Sqrt(MathF.Max(0f, linearRgb.Z));

        float maxC = MathF.Max(r, MathF.Max(g, b));
        float minC = MathF.Min(r, MathF.Min(g, b));
        float delta = maxC - minC;
        float l = 0.5f * (maxC + minC);

        float h = 0f;
        float s = 0f;
        if (delta > 1e-5f)
        {
            s = delta / MathF.Max(1e-5f, 1f - MathF.Abs(2f * l - 1f));
            if (maxC == r) h = ((g - b) / delta) % 6f;
            else if (maxC == g) h = (b - r) / delta + 2f;
            else h = (r - g) / delta + 4f;
            h /= 6f;
            if (h < 0f) h += 1f;
        }

        h = (h + hueShiftTurns) % 1f;
        if (h < 0f) h += 1f;
        s = Math.Clamp(s * (1f + satDelta), 0f, 1f);
        l = Math.Clamp(l * (1f + lumDelta), 0f, 1f);

        float c = (1f - MathF.Abs(2f * l - 1f)) * s;
        float x = c * (1f - MathF.Abs((h * 6f) % 2f - 1f));
        float m = l - 0.5f * c;
        Vector3 rgb = (h * 6f) switch
        {
            < 1f => new Vector3(c, x, 0f),
            < 2f => new Vector3(x, c, 0f),
            < 3f => new Vector3(0f, c, x),
            < 4f => new Vector3(0f, x, c),
            < 5f => new Vector3(x, 0f, c),
            _ => new Vector3(c, 0f, x),
        };
        rgb += new Vector3(m);
        return new Vector3(rgb.X * rgb.X, rgb.Y * rgb.Y, rgb.Z * rgb.Z);
    }

    public static Vector3 ComputeParticleHslShift(uint id, uint seed, uint saltBase, in ParticleSimulationConfig cfg)
    {
        float hShift = cfg.HueVariation > 1e-4f ? (Hash01(id, seed, 40u + saltBase) * 2f - 1f) * cfg.HueVariation : 0f;
        float sShift = cfg.RandomSatRange > 1e-4f ? (Hash01(id, seed, 41u + saltBase) * 2f - 1f) * cfg.RandomSatRange : 0f;
        float lShift = cfg.RandomLumRange > 1e-4f ? (Hash01(id, seed, 42u + saltBase) * 2f - 1f) * cfg.RandomLumRange : 0f;
        return new Vector3(hShift, sShift, lShift);
    }

    public static Vector3 ComputeForceDirection(Vector3 anglesRad)
    {
        float pitch = anglesRad.X;
        float yaw = anglesRad.Y;
        float roll = anglesRad.Z;
        float cp = MathF.Cos(pitch);
        float x = MathF.Sin(yaw) * cp;
        float y = -MathF.Sin(pitch);
        float z = MathF.Cos(yaw) * cp;

        float cr = MathF.Cos(roll);
        float sr = MathF.Sin(roll);
        Vector3 dir = new(x * cr - y * sr, x * sr + y * cr, z);
        return dir.LengthSquared() > 1e-6f ? Vector3.Normalize(dir) : new Vector3(0f, 1f, 0f);
    }

    public static Matrix4x4 BuildEmitterWorldMatrix(in Matrix4x4 itemWorld, float texW, float texH)
    {
        float invW = 1f / MathF.Max(1f, texW);
        float invH = 1f / MathF.Max(1f, texH);
        var m = itemWorld;
        m.M11 *= invW; m.M12 *= invW; m.M13 *= invW;
        m.M21 *= invH; m.M22 *= invH; m.M23 *= invH;
        return m;
    }

    private static float GetMaxLifeSec(in ParticleSimulationConfig cfg)
    {
        if (cfg.EmissionMode == ParticleEmissionMode.FrameInterval)
            return MathF.Max(0.05f, cfg.TravelTimeFrames / MathF.Max(1f, cfg.Fps));
        return MathF.Max(0.05f, cfg.Lifetime * (1f + Math.Clamp(cfg.LifeRandom, 0f, 0.85f)));
    }

    private static void AccumulateConfigLocalExtents(
        in ParticleSimulationConfig cfg,
        out Vector3 pathMin,
        out Vector3 pathMax,
        out float maxScaleComponent)
    {
        Vector3 sMin = cfg.StartPos;
        Vector3 sMax = cfg.StartPos;
        Vector3 eMin = cfg.EndPos;
        Vector3 eMax = cfg.EndPos;
        Vector3 gMinSrc = cfg.Gravity;
        Vector3 gMaxSrc = cfg.Gravity;
        Vector3 scMax = Vector3.Max(cfg.ScaleStart, cfg.ScaleEnd);
        float maxSpeed = cfg.Speed;

        if (cfg.TrajectoryFrames != null && cfg.TrajectoryFrames.Length > 0)
        {
            for (int i = 0; i < cfg.TrajectoryFrames.Length; i++)
            {
                ref readonly var tf = ref cfg.TrajectoryFrames[i];
                var sp = new Vector3(tf.StartPosAndSpeed.X, tf.StartPosAndSpeed.Y, tf.StartPosAndSpeed.Z);
                var ep = new Vector3(tf.EndPosAndOpStart.X, tf.EndPosAndOpStart.Y, tf.EndPosAndOpStart.Z);
                var gv = new Vector3(tf.GravityAndOpMid.X, tf.GravityAndOpMid.Y, tf.GravityAndOpMid.Z);
                var ss = new Vector3(tf.ScaleStartAndPad.X, tf.ScaleStartAndPad.Y, tf.ScaleStartAndPad.Z);
                var se = new Vector3(tf.ScaleEndAndPad.X, tf.ScaleEndAndPad.Y, tf.ScaleEndAndPad.Z);
                sMin = Vector3.Min(sMin, sp);
                sMax = Vector3.Max(sMax, sp);
                eMin = Vector3.Min(eMin, ep);
                eMax = Vector3.Max(eMax, ep);
                gMinSrc = Vector3.Min(gMinSrc, gv);
                gMaxSrc = Vector3.Max(gMaxSrc, gv);
                scMax = Vector3.Max(scMax, Vector3.Max(ss, se));
                maxSpeed = MathF.Max(maxSpeed, tf.StartPosAndSpeed.W);
            }
        }

        if (cfg.RandomScaleEnabled)
            scMax += new Vector3(0.5f * MathF.Max(MathF.Abs(cfg.RandomStartScaleRange), MathF.Abs(cfg.RandomEndScaleRange)));
        else
            scMax *= (1f + MathF.Max(0f, cfg.SizeRandom));

        maxScaleComponent = MathF.Max(0.1f, MathF.Max(scMax.X, MathF.Max(scMax.Y, scMax.Z)));

        Vector3 rStartHalf = cfg.RandomPosEnabled * cfg.RandomStartPosRange * 0.5f;
        Vector3 rEndHalf = cfg.RandomPosEnabled * cfg.RandomEndPosRange * 0.5f +
                           (cfg.RandomPosSyncSE * rStartHalf);
        float curvePad = MathF.Abs(cfg.CurveRange) * 0.5f;

        if (cfg.CalculationMode == ParticleCalculationMode.EndPosition)
        {
            pathMin = Vector3.Min(sMin - rStartHalf, eMin - rEndHalf) - new Vector3(curvePad);
            pathMax = Vector3.Max(sMax + rStartHalf, eMax + rEndHalf) + new Vector3(curvePad);
            // Gravity in EndPosition adds up to g (free) or 0.25*|g| (arriveAtEnd)
            Vector3 gExtMin = Vector3.Min(Vector3.Zero, cfg.GravityArriveAtEnd ? gMinSrc * 0.25f : gMinSrc);
            Vector3 gExtMax = Vector3.Max(Vector3.Zero, cfg.GravityArriveAtEnd ? gMaxSrc * 0.25f : gMaxSrc);
            // Normalize gMin/gMax conservatively in both + and - for ArriveAtEnd (-0.25 * g)
            if (cfg.GravityArriveAtEnd)
            {
                gExtMin = Vector3.Min(gExtMin, -gMaxSrc * 0.25f);
                gExtMax = Vector3.Max(gExtMax, -gMinSrc * 0.25f);
            }
            pathMin += gExtMin;
            pathMax += gExtMax;
        }
        else
        {
            float maxLife = GetMaxLifeSec(in cfg);
            float tMove = cfg.EmissionMode == ParticleEmissionMode.Burst
                ? Math.Clamp(cfg.TimeSec, 0f, maxLife)
                : maxLife;
            float spd = MathF.Max(0f, maxSpeed * (1f + MathF.Max(0f, cfg.SpeedRandom)));
            float k = MathF.Max(0f, cfg.Drag);
            float speedIntegral = k > 1e-4f ? (1f - MathF.Exp(-k * tMove)) / k : tMove;
            float gIntegral = k > 1e-4f ? (tMove - speedIntegral) / k : 0.5f * tMove * tMove;

            Vector3 gExtMin = Vector3.Min(Vector3.Zero, gMinSrc * gIntegral);
            Vector3 gExtMax = Vector3.Max(Vector3.Zero, gMaxSrc * gIntegral);
            float pad = spd * speedIntegral + curvePad;
            pathMin = sMin - rStartHalf + gExtMin - new Vector3(pad);
            pathMax = sMax + rStartHalf + gExtMax + new Vector3(pad);
        }
    }

    public static void ComputeLocalBounds(
        in ParticleSimulationConfig cfg,
        float texW,
        float texH,
        out Vector3 localMin,
        out Vector3 localMax)
    {
        Vector3 halfEmit = new(
            MathF.Max(0f, cfg.EmitterSize.X) * 0.5f,
            MathF.Max(0f, cfg.EmitterSize.Y) * 0.5f,
            MathF.Max(0f, cfg.EmitterSize.Z) * 0.5f);

        if (cfg.EmitterShape == ParticleEmitterShape.SourceImageAlpha)
        {
            halfEmit.X = MathF.Max(halfEmit.X, texW * 0.5f);
            halfEmit.Y = MathF.Max(halfEmit.Y, texH * 0.5f);
        }

        AccumulateConfigLocalExtents(in cfg, out var pathMin, out var pathMax, out float maxScale);
        float maxR = MathF.Max(1f, cfg.SizeBase * maxScale * MathF.Max(1f, cfg.VelocityStretch));
        float extra = MathF.Abs(cfg.TurbulenceStrength) + MathF.Abs(cfg.FlutterStrength) + maxR;

        Vector3 pixMin = -halfEmit + pathMin - new Vector3(extra);
        Vector3 pixMax = halfEmit + pathMax + new Vector3(extra);

        float safeW = MathF.Max(1f, texW);
        float safeH = MathF.Max(1f, texH);
        localMin = new Vector3(pixMin.X / safeW, pixMin.Y / safeH, pixMin.Z);
        localMax = new Vector3(pixMax.X / safeW, pixMax.Y / safeH, pixMax.Z);

        if (cfg.ShowOriginal)
        {
            localMin = Vector3.Min(localMin, new Vector3(-0.5f, -0.5f, -1f));
            localMax = Vector3.Max(localMax, new Vector3(0.5f, 0.5f, 1f));
        }
    }

    public static void ComputeObjParticleWorldBounds(
        in ParticleSimulationConfig cfg,
        in Vector3 modelLocalMin,
        in Vector3 modelLocalMax,
        in Matrix4x4 baseLocal,
        in Matrix4x4 emitterWorld,
        out Vector3 worldMin,
        out Vector3 worldMax)
    {
        Vector3 bMin = new(float.MaxValue);
        Vector3 bMax = new(float.MinValue);
        for (int c = 0; c < 8; c++)
        {
            Vector3 corner = new(
                (c & 1) == 0 ? modelLocalMin.X : modelLocalMax.X,
                (c & 2) == 0 ? modelLocalMin.Y : modelLocalMax.Y,
                (c & 4) == 0 ? modelLocalMin.Z : modelLocalMax.Z);
            Vector3 p = Vector3.Transform(corner, baseLocal);
            bMin = Vector3.Min(bMin, p);
            bMax = Vector3.Max(bMax, p);
        }
        float modelRadius = MathF.Max(1f, Vector3.Distance(bMin, bMax) * 0.5f);

        AccumulateConfigLocalExtents(in cfg, out var pathMin, out var pathMax, out float maxScale);
        float maxObjScale = MathF.Max(0.01f, cfg.SizeBase * maxScale * 0.01f);
        float maxParticleRad = modelRadius * maxObjScale * MathF.Max(1f, cfg.VelocityStretch);

        Vector3 halfEmit = new(
            MathF.Max(0f, cfg.EmitterSize.X) * 0.5f,
            MathF.Max(0f, cfg.EmitterSize.Y) * 0.5f,
            MathF.Max(0f, cfg.EmitterSize.Z) * 0.5f);

        Vector3 lMin = -halfEmit + pathMin;
        Vector3 lMax = halfEmit + pathMax;

        Vector3 wEmitMin = new(float.MaxValue);
        Vector3 wEmitMax = new(float.MinValue);
        for (int c = 0; c < 8; c++)
        {
            Vector3 ec = new(
                (c & 1) == 0 ? lMin.X : lMax.X,
                (c & 2) == 0 ? lMin.Y : lMax.Y,
                (c & 4) == 0 ? lMin.Z : lMax.Z);
            Vector3 wp = Vector3.Transform(ec, emitterWorld);
            wEmitMin = Vector3.Min(wEmitMin, wp);
            wEmitMax = Vector3.Max(wEmitMax, wp);
        }

        float scaleX = new Vector3(emitterWorld.M11, emitterWorld.M12, emitterWorld.M13).Length();
        float scaleY = new Vector3(emitterWorld.M21, emitterWorld.M22, emitterWorld.M23).Length();
        float scaleZ = new Vector3(emitterWorld.M31, emitterWorld.M32, emitterWorld.M33).Length();
        float worldEmitScale = MathF.Max(1f, MathF.Max(scaleX, MathF.Max(scaleY, scaleZ)));
        float extra = MathF.Abs(cfg.TurbulenceStrength) + MathF.Abs(cfg.FlutterStrength) + maxParticleRad * worldEmitScale;

        worldMin = wEmitMin - new Vector3(extra);
        worldMax = wEmitMax + new Vector3(extra);
    }

    public static Matrix4x4 ComputeObjInstanceTransform(
        in ParticleSimulationConfig cfg,
        in Vector3 worldPos,
        in Vector3 worldVel,
        in Vector3 rotRad3D,
        in Vector3 scalePercent3D,
        in Matrix4x4 baseLocal,
        in Matrix4x4 emitterWorld,
        in Vector3 camRight,
        in Vector3 camDown,
        in Vector3 camWorldPos)
    {
        float sx = MathF.Max(0.005f, scalePercent3D.X * 0.01f);
        float sy = MathF.Max(0.005f, scalePercent3D.Y * 0.01f);
        float sz = MathF.Max(0.005f, scalePercent3D.Z * 0.01f);

        Matrix4x4 orientRot;
        Matrix4x4 scaleMat;
        if (cfg.OrientationMode == ParticleOrientationMode.Billboard)
        {
            float cR = MathF.Cos(rotRad3D.Z), sR = MathF.Sin(rotRad3D.Z);
            Vector3 ax = Vector3.Normalize(camRight * cR + camDown * sR);
            Vector3 ay = Vector3.Normalize(-camRight * sR + camDown * cR);
            Vector3 az = Vector3.Normalize(Vector3.Cross(ax, ay));
            orientRot = new Matrix4x4(
                ax.X, ax.Y, ax.Z, 0f,
                ay.X, ay.Y, ay.Z, 0f,
                az.X, az.Y, az.Z, 0f,
                0f, 0f, 0f, 1f);
            scaleMat = Matrix4x4.CreateScale(sx, sy, sz);
        }
        else if (cfg.OrientationMode == ParticleOrientationMode.BillboardY)
        {
            Vector3 toCamXZ = new(camWorldPos.X - worldPos.X, 0f, camWorldPos.Z - worldPos.Z);
            Vector3 az = toCamXZ.LengthSquared() > 1e-6f ? Vector3.Normalize(toCamXZ) : Vector3.UnitZ;
            Vector3 ay = Vector3.UnitY;
            Vector3 ax = Vector3.Cross(ay, az);
            ax = ax.LengthSquared() > 1e-6f ? Vector3.Normalize(ax) : Vector3.UnitX;
            az = Vector3.Normalize(Vector3.Cross(ax, ay));
            Matrix4x4 yBasis = new(
                ax.X, ax.Y, ax.Z, 0f,
                ay.X, ay.Y, ay.Z, 0f,
                az.X, az.Y, az.Z, 0f,
                0f, 0f, 0f, 1f);
            Matrix4x4 localRoll = Matrix4x4.CreateRotationX(rotRad3D.X) * Matrix4x4.CreateRotationZ(rotRad3D.Z);
            orientRot = localRoll * yBasis;
            scaleMat = Matrix4x4.CreateScale(sx, sy, sz);
        }
        else if (cfg.OrientationMode == ParticleOrientationMode.VelocityAligned)
        {
            float sMag = worldVel.Length();
            Vector3 vDir = Vector3.Normalize(camWorldPos - worldPos);
            Vector3 ay = sMag > 1e-3f ? (worldVel / sMag) : camDown;
            Vector3 ax = Vector3.Cross(ay, vDir);
            ax = ax.LengthSquared() > 1e-6f ? Vector3.Normalize(ax) : camRight;
            Vector3 az = Vector3.Normalize(Vector3.Cross(ax, ay));
            float stretch = 1f + Math.Clamp(sMag * 0.0025f * MathF.Max(0f, cfg.VelocityStretch), 0f, 12f);
            orientRot = new Matrix4x4(
                ax.X, ax.Y, ax.Z, 0f,
                ay.X, ay.Y, ay.Z, 0f,
                az.X, az.Y, az.Z, 0f,
                0f, 0f, 0f, 1f);
            scaleMat = Matrix4x4.CreateScale(sx, sy * stretch, sz);
        }
        else if (cfg.OrientationMode == ParticleOrientationMode.VelocityAligned2D)
        {
            float vx = Vector3.Dot(worldVel, camRight);
            float vy = Vector3.Dot(worldVel, camDown);
            float mag2 = MathF.Sqrt(vx * vx + vy * vy);
            float dx = mag2 > 1e-3f ? vx / mag2 : 0f;
            float dy = mag2 > 1e-3f ? vy / mag2 : 1f;
            Vector3 ax0 = Vector3.Normalize(dy * camRight - dx * camDown);
            Vector3 ay0 = Vector3.Normalize(dx * camRight + dy * camDown);
            float cR = MathF.Cos(rotRad3D.Z), sR = MathF.Sin(rotRad3D.Z);
            Vector3 ax = Vector3.Normalize(ax0 * cR + ay0 * sR);
            Vector3 ay = Vector3.Normalize(-ax0 * sR + ay0 * cR);
            Vector3 az = Vector3.Normalize(Vector3.Cross(ax, ay));
            float stretch = 1f + Math.Clamp(mag2 * 0.0025f * MathF.Max(0f, cfg.VelocityStretch), 0f, 12f);
            orientRot = new Matrix4x4(
                ax.X, ax.Y, ax.Z, 0f,
                ay.X, ay.Y, ay.Z, 0f,
                az.X, az.Y, az.Z, 0f,
                0f, 0f, 0f, 1f);
            scaleMat = Matrix4x4.CreateScale(sx, sy * stretch, sz);
        }
        else
        {
            Matrix4x4 rEuler = Matrix4x4.CreateRotationX(rotRad3D.X)
                             * Matrix4x4.CreateRotationY(rotRad3D.Y)
                             * Matrix4x4.CreateRotationZ(rotRad3D.Z);
            Matrix4x4 rEmit = emitterWorld;
            rEmit.M41 = 0f; rEmit.M42 = 0f; rEmit.M43 = 0f; rEmit.M44 = 1f;
            rEmit.M14 = 0f; rEmit.M24 = 0f; rEmit.M34 = 0f;
            orientRot = rEuler * rEmit;
            scaleMat = Matrix4x4.CreateScale(sx, sy, sz);
        }

        return baseLocal * scaleMat * orientRot * Matrix4x4.CreateTranslation(worldPos);
    }

    private static void SampleTrajectoryFrame(
        in ParticleSimulationConfig cfg,
        float birthTimeSec,
        out Vector3 startPos,
        out Vector3 endPos,
        out Vector3 gravity,
        out Vector3 forceRad,
        out float forceSpeed,
        out Vector3 scaleStart,
        out Vector3 scaleEnd,
        out Vector3 rotStartRad,
        out Vector3 rotEndRad,
        out float opStart,
        out float opMid,
        out float opEnd)
    {
        var frames = cfg.TrajectoryFrames;
        if (frames != null && frames.Length > 0)
        {
            int last = frames.Length - 1;
            GpuTrajectoryFrame f;
            if (last == 0 || cfg.TrajWindowInvSpan <= 0f)
            {
                f = frames[0];
            }
            else
            {
                float u = Math.Clamp((birthTimeSec - cfg.TrajWindowStartSec) * cfg.TrajWindowInvSpan, 0f, 1f);
                float idxF = u * last;
                int i0 = Math.Clamp((int)idxF, 0, last);
                int i1 = Math.Min(i0 + 1, last);
                float t = idxF - i0;
                ref readonly var a = ref frames[i0];
                ref readonly var b = ref frames[i1];
                f = new GpuTrajectoryFrame
                {
                    StartPosAndSpeed = Vector4.Lerp(a.StartPosAndSpeed, b.StartPosAndSpeed, t),
                    EndPosAndOpStart = Vector4.Lerp(a.EndPosAndOpStart, b.EndPosAndOpStart, t),
                    GravityAndOpMid = Vector4.Lerp(a.GravityAndOpMid, b.GravityAndOpMid, t),
                    ForceRadAndOpEnd = Vector4.Lerp(a.ForceRadAndOpEnd, b.ForceRadAndOpEnd, t),
                    ScaleStartAndPad = Vector4.Lerp(a.ScaleStartAndPad, b.ScaleStartAndPad, t),
                    ScaleEndAndPad = Vector4.Lerp(a.ScaleEndAndPad, b.ScaleEndAndPad, t),
                    RotStartRadAndPad = Vector4.Lerp(a.RotStartRadAndPad, b.RotStartRadAndPad, t),
                    RotEndRadAndPad = Vector4.Lerp(a.RotEndRadAndPad, b.RotEndRadAndPad, t),
                };
            }

            startPos = new Vector3(f.StartPosAndSpeed.X, f.StartPosAndSpeed.Y, f.StartPosAndSpeed.Z);
            forceSpeed = f.StartPosAndSpeed.W;
            endPos = new Vector3(f.EndPosAndOpStart.X, f.EndPosAndOpStart.Y, f.EndPosAndOpStart.Z);
            opStart = f.EndPosAndOpStart.W;
            gravity = new Vector3(f.GravityAndOpMid.X, f.GravityAndOpMid.Y, f.GravityAndOpMid.Z);
            opMid = f.GravityAndOpMid.W;
            forceRad = new Vector3(f.ForceRadAndOpEnd.X, f.ForceRadAndOpEnd.Y, f.ForceRadAndOpEnd.Z);
            opEnd = f.ForceRadAndOpEnd.W;
            scaleStart = new Vector3(f.ScaleStartAndPad.X, f.ScaleStartAndPad.Y, f.ScaleStartAndPad.Z);
            scaleEnd = new Vector3(f.ScaleEndAndPad.X, f.ScaleEndAndPad.Y, f.ScaleEndAndPad.Z);
            rotStartRad = new Vector3(f.RotStartRadAndPad.X, f.RotStartRadAndPad.Y, f.RotStartRadAndPad.Z);
            rotEndRad = new Vector3(f.RotEndRadAndPad.X, f.RotEndRadAndPad.Y, f.RotEndRadAndPad.Z);
            return;
        }

        const float Deg2Rad = MathF.PI / 180f;
        startPos = cfg.StartPos;
        endPos = cfg.EndPos;
        gravity = cfg.Gravity;
        forceRad = cfg.ForceAnglesDeg * Deg2Rad;
        forceSpeed = cfg.Speed;
        scaleStart = cfg.ScaleStart;
        scaleEnd = cfg.ScaleEnd;
        rotStartRad = cfg.RotStartDeg * Deg2Rad;
        rotEndRad = cfg.RotEndDeg * Deg2Rad;
        opStart = cfg.StartOpacity;
        opMid = cfg.OpacityMapMid;
        opEnd = cfg.EndOpacity;
    }

    public static bool TryEvaluateParticle(
        int instanceId,
        in ParticleSimulationConfig cfg,
        in Matrix4x4 emitterWorld,
        float texW,
        float texH,
        GpuParticleSpawnPoint[]? spawnPoints,
        out Vector3 worldPos,
        out Vector3 worldVel,
        out Vector3 rotRad3D,
        out Vector3 scale3D,
        out Vector4 linearColor)
    {
        worldPos = Vector3.Zero;
        worldVel = Vector3.Zero;
        rotRad3D = Vector3.Zero;
        scale3D = Vector3.Zero;
        linearColor = Vector4.Zero;

        const float Deg2Rad = MathF.PI / 180f;
        uint id = (uint)instanceId;
        float age;
        float life;
        uint cycle = 0u;

        if (cfg.EmissionMode == ParticleEmissionMode.FrameInterval)
        {
            float fps = MathF.Max(1f, cfg.Fps);
            float cycleF = MathF.Max(0.01f, cfg.CycleTimeFrames);
            float lifeF = MathF.Max(0.5f, cfg.TravelTimeFrames);
            life = lifeF / fps;
            float tStartF = id * cycleF;
            float timeF = cfg.TimeSec * fps;

            if (cfg.LoopToggle)
            {
                float loopDurF = MathF.Max(cycleF, Math.Max(1, cfg.ParticleCount) * cycleF);
                float tInLoopF = (timeF + 1e-3f) % loopDurF;
                if (tInLoopF < 0f) tInLoopF += loopDurF;
                float relF = tInLoopF - tStartF;
                if (relF < 0f) relF += loopDurF;
                if (relF >= lifeF) return false;
                age = relF / fps;
            }
            else
            {
                float ageF = (timeF + 1e-3f) - tStartF;
                if (ageF < 0f || ageF >= lifeF) return false;
                age = ageF / fps;
            }
        }
        else
        {
            float lifeRand = 1f + (Hash01(id, cfg.Seed, 1u) * 2f - 1f) * Math.Clamp(cfg.LifeRandom, 0f, 0.85f);
            life = MathF.Max(0.05f, cfg.Lifetime * lifeRand);

            if (cfg.EmissionMode == ParticleEmissionMode.Burst)
            {
                float stagger = Hash01(id, cfg.Seed, 2u) * MathF.Max(0f, cfg.BurstStaggerSec);
                age = cfg.TimeSec - stagger;
                if (age < 0f || age >= life)
                    return false;
            }
            else
            {
                float phase = Hash01(id, cfg.Seed, 2u) * life;
                float tEff = cfg.Prewarm ? (cfg.TimeSec + phase) : (cfg.TimeSec - phase);
                if (tEff < 0f)
                    return false;
                cycle = (uint)MathF.Floor(tEff / life);
                age = tEff - cycle * life;
            }
        }

        float birthTimeSec = cfg.TimeSec - age;
        SampleTrajectoryFrame(
            in cfg, birthTimeSec,
            out var startPos, out var endPos, out var gravity, out var forceRad, out float forceSpeed,
            out var scaleStart, out var scaleEnd, out var rotStartRad, out var rotEndRad,
            out float opStart, out float opMid, out float opEnd);

        float lifeT = Math.Clamp(age / life, 0f, 1f);
        uint saltBase = cycle * 31u;

        float u1 = Hash01(id, cfg.Seed, 10u + saltBase);
        float u2 = Hash01(id, cfg.Seed, 11u + saltBase);
        float u3 = Hash01(id, cfg.Seed, 12u + saltBase);
        float u4 = Hash01(id, cfg.Seed, 13u + saltBase);
        float u5 = Hash01(id, cfg.Seed, 14u + saltBase);
        float u6 = Hash01(id, cfg.Seed, 15u + saltBase);

        Vector3 localSpawn = Vector3.Zero;
        Vector3 srcLinear = Vector3.One;
        Vector3 half = cfg.EmitterSize * 0.5f;

        switch (cfg.EmitterShape)
        {
            case ParticleEmitterShape.Box:
                localSpawn = new Vector3((u1 * 2f - 1f) * half.X, (u2 * 2f - 1f) * half.Y, (u3 * 2f - 1f) * half.Z);
                break;
            case ParticleEmitterShape.Sphere:
            case ParticleEmitterShape.SphereSurface:
            {
                float z = u1 * 2f - 1f;
                float phi = u2 * MathF.Tau;
                float rSin = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
                float rad = cfg.EmitterShape == ParticleEmitterShape.SphereSurface ? 1f : MathF.Cbrt(u3);
                localSpawn = new Vector3(rSin * MathF.Cos(phi) * rad * half.X, z * rad * half.Y, rSin * MathF.Sin(phi) * rad * half.Z);
                break;
            }
            case ParticleEmitterShape.Ring:
            {
                float ang = u1 * MathF.Tau;
                float rad = 0.85f + 0.30f * u2;
                localSpawn = new Vector3(MathF.Cos(ang) * rad * half.X, (u3 * 2f - 1f) * half.Y * 0.2f, MathF.Sin(ang) * rad * half.Z);
                break;
            }
            case ParticleEmitterShape.Plane:
                localSpawn = new Vector3((u1 * 2f - 1f) * half.X, -half.Y, (u3 * 2f - 1f) * half.Z);
                break;
            case ParticleEmitterShape.Point:
                localSpawn = new Vector3((u1 * 2f - 1f) * 2f, (u2 * 2f - 1f) * 2f, (u3 * 2f - 1f) * 2f);
                break;
            case ParticleEmitterShape.SourceImageAlpha:
                if (spawnPoints != null && spawnPoints.Length > 0)
                {
                    int idx = (int)(HashUInt(id ^ (cfg.Seed * 747796405u + cycle)) % (uint)spawnPoints.Length);
                    var sp = spawnPoints[idx];
                    localSpawn = new Vector3((sp.Uv.X - 0.5f) * texW, (sp.Uv.Y - 0.5f) * texH, (u3 * 2f - 1f) * half.Z);
                    srcLinear = new Vector3(sp.LinearColor.X, sp.LinearColor.Y, sp.LinearColor.Z);
                }
                else
                {
                    localSpawn = new Vector3((u1 - 0.5f) * texW, (u2 - 0.5f) * texH, (u3 * 2f - 1f) * half.Z);
                }
                break;
        }

        Vector3 startOff = new(
            cfg.RandomPosEnabled.X > 0.5f ? (Hash01(id, cfg.Seed, 60u + saltBase) - 0.5f) * cfg.RandomStartPosRange.X : 0f,
            cfg.RandomPosEnabled.Y > 0.5f ? (Hash01(id, cfg.Seed, 61u + saltBase) - 0.5f) * cfg.RandomStartPosRange.Y : 0f,
            cfg.RandomPosEnabled.Z > 0.5f ? (Hash01(id, cfg.Seed, 62u + saltBase) - 0.5f) * cfg.RandomStartPosRange.Z : 0f);

        Vector3 pos;
        Vector3 vel;

        if (cfg.CalculationMode == ParticleCalculationMode.EndPosition)
        {
            Vector3 endOff = new(
                cfg.RandomPosEnabled.X > 0.5f
                    ? (cfg.RandomPosSyncSE.X > 0.5f ? startOff.X : 0f) + (Hash01(id, cfg.Seed, 63u + saltBase) - 0.5f) * cfg.RandomEndPosRange.X
                    : 0f,
                cfg.RandomPosEnabled.Y > 0.5f
                    ? (cfg.RandomPosSyncSE.Y > 0.5f ? startOff.Y : 0f) + (Hash01(id, cfg.Seed, 64u + saltBase) - 0.5f) * cfg.RandomEndPosRange.Y
                    : 0f,
                cfg.RandomPosEnabled.Z > 0.5f
                    ? (cfg.RandomPosSyncSE.Z > 0.5f ? startOff.Z : 0f) + (Hash01(id, cfg.Seed, 65u + saltBase) - 0.5f) * cfg.RandomEndPosRange.Z
                    : 0f);

            Vector3 p0 = Vector3.Transform(localSpawn + startPos + startOff, emitterWorld);
            Vector3 p1 = Vector3.Transform(localSpawn + endPos + endOff, emitterWorld);

            float u;
            float duDt;
            if (cfg.AirResistance > 1e-3f)
            {
                float kE = Math.Clamp(cfg.AirResistance, 0f, 1f) * 6.0f;
                float denom = MathF.Max(1e-4f, 1f - MathF.Exp(-kE));
                float ekU = MathF.Exp(-kE * lifeT);
                u = (1f - ekU) / denom;
                duDt = (kE * ekU) / (denom * life);
            }
            else
            {
                u = lifeT;
                duDt = 1f / life;
            }

            pos = Vector3.Lerp(p0, p1, u);
            vel = (p1 - p0) * duDt;

            float gTerm = cfg.GravityArriveAtEnd ? (lifeT * lifeT - lifeT) : (lifeT * lifeT);
            float dgDt = cfg.GravityArriveAtEnd ? ((2f * lifeT - 1f) / life) : ((2f * lifeT) / life);
            pos += gravity * gTerm;
            vel += gravity * dgDt;
        }
        else
        {
            Vector3 emitAxis;
            if (cfg.EmitterShape == ParticleEmitterShape.SphereSurface && localSpawn.LengthSquared() > 1e-4f)
            {
                emitAxis = Vector3.Normalize(localSpawn);
            }
            else if (cfg.UseForceAngles)
            {
                Vector3 ang = forceRad + new Vector3(
                    (Hash01(id, cfg.Seed, 69u + saltBase) - 0.5f) * cfg.ForceRandomAnglesDeg.X * Deg2Rad,
                    (Hash01(id, cfg.Seed, 70u + saltBase) - 0.5f) * cfg.ForceRandomAnglesDeg.Y * Deg2Rad,
                    (Hash01(id, cfg.Seed, 71u + saltBase) - 0.5f) * cfg.ForceRandomAnglesDeg.Z * Deg2Rad);
                emitAxis = ComputeForceDirection(ang);
            }
            else
            {
                emitAxis = cfg.EmitDirection.LengthSquared() > 1e-6f
                    ? Vector3.Normalize(cfg.EmitDirection)
                    : new Vector3(0f, -1f, 0f);
            }

            Vector3 refUp = MathF.Abs(emitAxis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            Vector3 tan1 = Vector3.Normalize(Vector3.Cross(refUp, emitAxis));
            Vector3 tan2 = Vector3.Cross(emitAxis, tan1);
            float maxCone = Math.Clamp(cfg.SpreadAngleDeg, 0f, 180f) * Deg2Rad;
            float cosTheta = 1f - u4 * (1f - MathF.Cos(maxCone));
            float sinTheta = MathF.Sqrt(MathF.Max(0f, 1f - cosTheta * cosTheta));
            float phiCone = u5 * MathF.Tau;
            Vector3 localDir = emitAxis * cosTheta + (tan1 * MathF.Cos(phiCone) + tan2 * MathF.Sin(phiCone)) * sinTheta;

            float spd = MathF.Max(0f, forceSpeed * (1f + (u6 * 2f - 1f) * cfg.SpeedRandom));
            Vector3 p0 = Vector3.Transform(localSpawn + startPos + startOff, emitterWorld);
            Vector3 v0 = Vector3.TransformNormal(localDir * spd, emitterWorld);

            float k = MathF.Max(0f, cfg.Drag);
            float ekt = k > 1e-4f ? MathF.Exp(-k * age) : 1f;
            float posTermV = k > 1e-4f ? (1f - ekt) / k : age;
            float posTermG = k > 1e-4f ? (age - posTermV) / k : 0.5f * age * age;

            pos = p0 + v0 * posTermV + gravity * posTermG;
            vel = v0 * ekt + gravity * posTermV;
        }

        if (MathF.Abs(cfg.CurveRange) > 1e-3f)
        {
            Vector3 cOff = new(
                (Hash01(id, cfg.Seed, 66u + saltBase) - 0.5f) * cfg.CurveRange,
                (Hash01(id, cfg.Seed, 67u + saltBase) - 0.5f) * cfg.CurveRange,
                (Hash01(id, cfg.Seed, 68u + saltBase) - 0.5f) * cfg.CurveRange);
            float arch = 4f * lifeT * (1f - lifeT);
            float dArchDt = 4f * (1f - 2f * lifeT) / life;
            pos += cOff * arch;
            vel += cOff * dArchDt;
        }

        float ageRamp = Math.Clamp(age * 4f, 0f, 1f);
        float phX = Hash01(id, cfg.Seed, 20u + saltBase) * MathF.Tau;
        float phY = Hash01(id, cfg.Seed, 21u + saltBase) * MathF.Tau;
        float phZ = Hash01(id, cfg.Seed, 22u + saltBase) * MathF.Tau;
        float w = MathF.Max(0.05f, cfg.TurbulenceFreq * MathF.Tau);

        if (MathF.Abs(cfg.TurbulenceStrength) > 1e-4f)
        {
            Vector3 turb = new(
                MathF.Sin(age * w + phX) * MathF.Cos(age * w * 0.57f + phZ),
                MathF.Sin(age * w * 0.83f + phY),
                MathF.Cos(age * w * 0.71f + phZ) * MathF.Sin(age * w * 0.43f + phX));
            pos += turb * (cfg.TurbulenceStrength * ageRamp);
            vel += new Vector3(
                MathF.Cos(age * w + phX) * w * cfg.TurbulenceStrength * ageRamp * 0.5f,
                MathF.Cos(age * w * 0.83f + phY) * w * 0.83f * cfg.TurbulenceStrength * ageRamp * 0.5f,
                -MathF.Sin(age * w * 0.71f + phZ) * w * 0.71f * cfg.TurbulenceStrength * ageRamp * 0.5f);
        }

        if (MathF.Abs(cfg.FlutterStrength) > 1e-4f)
        {
            float fw = 4.2f;
            pos += new Vector3(
                MathF.Sin(age * fw + phX) * cfg.FlutterStrength * ageRamp,
                MathF.Sin(age * fw * 1.3f + phY) * cfg.FlutterStrength * 0.35f * ageRamp,
                MathF.Cos(age * fw * 0.9f + phZ) * cfg.FlutterStrength * ageRamp);
        }

        // 3D Scale
        Vector3 sStart = scaleStart;
        Vector3 sEnd = scaleEnd;
        if (cfg.RandomScaleEnabled)
        {
            if (cfg.RandomScaleSyncXYZ)
            {
                float ds = (Hash01(id, cfg.Seed, 30u + saltBase) - 0.5f) * cfg.RandomStartScaleRange;
                float de = (cfg.RandomScaleSyncSE ? ds : 0f) + (Hash01(id, cfg.Seed, 33u + saltBase) - 0.5f) * cfg.RandomEndScaleRange;
                sStart += new Vector3(ds);
                sEnd += new Vector3(de);
            }
            else
            {
                Vector3 ds = new(
                    (Hash01(id, cfg.Seed, 30u + saltBase) - 0.5f) * cfg.RandomStartScaleRange,
                    (Hash01(id, cfg.Seed, 31u + saltBase) - 0.5f) * cfg.RandomStartScaleRange,
                    (Hash01(id, cfg.Seed, 32u + saltBase) - 0.5f) * cfg.RandomStartScaleRange);
                Vector3 de = new(
                    (cfg.RandomScaleSyncSE ? ds.X : 0f) + (Hash01(id, cfg.Seed, 33u + saltBase) - 0.5f) * cfg.RandomEndScaleRange,
                    (cfg.RandomScaleSyncSE ? ds.Y : 0f) + (Hash01(id, cfg.Seed, 34u + saltBase) - 0.5f) * cfg.RandomEndScaleRange,
                    (cfg.RandomScaleSyncSE ? ds.Z : 0f) + (Hash01(id, cfg.Seed, 35u + saltBase) - 0.5f) * cfg.RandomEndScaleRange);
                sStart += ds;
                sEnd += de;
            }
        }
        else if (cfg.SizeRandom > 1e-4f)
        {
            float sizeRand = 1f + (Hash01(id, cfg.Seed, 30u + saltBase) * 2f - 1f) * Math.Clamp(cfg.SizeRandom, 0f, 0.9f);
            sStart *= sizeRand;
            sEnd *= sizeRand;
        }
        Vector3 sCur = Vector3.Lerp(sStart, sEnd, lifeT);
        scale3D = new Vector3(
            MathF.Max(0.5f, cfg.SizeBase * MathF.Max(0.01f, sCur.X)),
            MathF.Max(0.5f, cfg.SizeBase * MathF.Max(0.01f, sCur.Y)),
            MathF.Max(0.5f, cfg.SizeBase * MathF.Max(0.01f, sCur.Z)));

        // Opacity & OpacityMap
        float opCurve;
        if (cfg.OpacityMapEnabled)
        {
            float power = 1f + Math.Clamp(cfg.OpacityMapEase, 0f, 1f) * 4f;
            if (lifeT < 0.5f)
            {
                float tEase = 1f - MathF.Pow(1f - lifeT * 2f, power);
                opCurve = opStart + (opMid - opStart) * tEase;
            }
            else
            {
                float tEase = MathF.Pow((lifeT - 0.5f) * 2f, power);
                opCurve = opMid + (opEnd - opMid) * tEase;
            }
            opCurve = Math.Clamp(opCurve, 0f, 1f);
        }
        else
        {
            float baseOp = opStart + (opEnd - opStart) * lifeT;
            float fadeIn = cfg.FadeInFrac > 1e-4f ? Math.Clamp(lifeT / cfg.FadeInFrac, 0f, 1f) : 1f;
            float fadeOut = cfg.FadeOutFrac > 1e-4f ? Math.Clamp((1f - lifeT) / cfg.FadeOutFrac, 0f, 1f) : 1f;
            opCurve = Math.Clamp(baseOp * fadeIn * fadeOut, 0f, 1f);
        }
        if (cfg.RandomOpacityEnabled)
        {
            float minO = MathF.Min(cfg.RandomOpacityMin, cfg.RandomOpacityMax);
            float maxO = MathF.Max(cfg.RandomOpacityMin, cfg.RandomOpacityMax);
            opCurve *= minO + (maxO - minO) * Hash01(id, cfg.Seed, 43u + saltBase);
        }
        float twinkle = 1f - cfg.TwinkleStrength * (0.5f - 0.5f * MathF.Sin(age * 9f + phX * 3f));

        Vector4 col = Vector4.Lerp(cfg.ColorStartLinear, cfg.ColorEndLinear, lifeT);
        if (cfg.UseSourceColor)
        {
            col.X *= srcLinear.X; col.Y *= srcLinear.Y; col.Z *= srcLinear.Z;
        }
        if (cfg.HueVariation > 1e-4f || cfg.RandomSatRange > 1e-4f || cfg.RandomLumRange > 1e-4f)
        {
            Vector3 hsl = ComputeParticleHslShift(id, cfg.Seed, saltBase, in cfg);
            Vector3 shifted = HslAdjustLinear(new Vector3(col.X, col.Y, col.Z), hsl.X, hsl.Y, hsl.Z);
            col.X = shifted.X; col.Y = shifted.Y; col.Z = shifted.Z;
        }
        col.W = Math.Clamp(col.W * opCurve * twinkle, 0f, 1f);
        if (col.W <= 0.002f)
            return false;

        // 3D Rotation (Start->End + per-axis random + continuous spin)
        Vector3 rStartOff = new(
            cfg.RandomRotEnabled.X > 0.5f ? (Hash01(id, cfg.Seed, 53u + saltBase) - 0.5f) * cfg.RandomStartRotRangeDeg.X * Deg2Rad : 0f,
            cfg.RandomRotEnabled.Y > 0.5f ? (Hash01(id, cfg.Seed, 54u + saltBase) - 0.5f) * cfg.RandomStartRotRangeDeg.Y * Deg2Rad : 0f,
            cfg.RandomRotEnabled.Z > 0.5f ? (Hash01(id, cfg.Seed, 55u + saltBase) - 0.5f) * cfg.RandomStartRotRangeDeg.Z * Deg2Rad : 0f);
        Vector3 rEndOff = new(
            cfg.RandomRotEnabled.X > 0.5f
                ? (cfg.RandomRotSyncSE.X > 0.5f ? rStartOff.X : 0f) + (Hash01(id, cfg.Seed, 56u + saltBase) - 0.5f) * cfg.RandomEndRotRangeDeg.X * Deg2Rad
                : 0f,
            cfg.RandomRotEnabled.Y > 0.5f
                ? (cfg.RandomRotSyncSE.Y > 0.5f ? rStartOff.Y : 0f) + (Hash01(id, cfg.Seed, 57u + saltBase) - 0.5f) * cfg.RandomEndRotRangeDeg.Y * Deg2Rad
                : 0f,
            cfg.RandomRotEnabled.Z > 0.5f
                ? (cfg.RandomRotSyncSE.Z > 0.5f ? rStartOff.Z : 0f) + (Hash01(id, cfg.Seed, 58u + saltBase) - 0.5f) * cfg.RandomEndRotRangeDeg.Z * Deg2Rad
                : 0f);

        Vector3 rCurve = Vector3.Lerp(rotStartRad + rStartOff, rotEndRad + rEndOff, lifeT);
        if (MathF.Abs(cfg.RotationSpeed3DDeg) > 1e-4f)
        {
            float spinRad = cfg.RotationSpeed3DDeg * Deg2Rad;
            rCurve.X += (Hash01(id, cfg.Seed, 50u + saltBase) * 2f - 1f) * spinRad * age + phX;
            rCurve.Y += (Hash01(id, cfg.Seed, 51u + saltBase) * 2f - 1f) * spinRad * age + phY;
            rCurve.Z += (Hash01(id, cfg.Seed, 52u + saltBase) * 2f - 1f) * spinRad * age + phZ;
        }

        worldPos = pos;
        worldVel = vel;
        rotRad3D = rCurve;
        linearColor = col;
        return true;
    }
}
