using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Iyahon_D3D11Renderer_Core.Lighting;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.Effects;

/// <summary>
/// GPU インスタンシング (DrawInstanced) と解析的ステートレス物理により
/// 数万個の 3D パーティクルを単一ドローコールで超軽量描画する D3D エフェクト。
/// </summary>
public sealed class ParticleD3DEffect : IOitCapableD3DEffect, IPostPassD3DEffect
{
    public string Name => "パーティクル";
    public string Category => "3Dエフェクト";

    public ParticleSimulationConfig Config { get; set; } = ParticleSimulationConfig.CreateDefault();

    public bool UsesPostTransparentPass =>
        Config.ParticleCount > 0 &&
        (Config.BlendMode == ParticleBlendMode.Additive || HasPotentiallySemiTransparentParticles());

    public bool IsPostPassAdditive => Config.BlendMode == ParticleBlendMode.Additive;

    private bool HasPotentiallySemiTransparentParticles()
    {
        return Config.FadeInFrac > 0.001f ||
               Config.FadeOutFrac > 0.001f ||
               Config.TwinkleStrength > 0.001f ||
               Config.StartOpacity < 0.999f ||
               Config.EndOpacity < 0.999f ||
               Config.OpacityMapEnabled ||
               Config.RandomOpacityEnabled ||
               Config.ColorStartLinear.W < 0.999f ||
               Config.ColorEndLinear.W < 0.999f ||
               Config.ShapeMode == ParticleShapeMode.SoftCircle ||
               Config.ShapeMode == ParticleShapeMode.Spark ||
               Config.ShapeMode == ParticleShapeMode.Ring ||
               Config.ShapeMode == ParticleShapeMode.Star ||
               Config.ShapeMode == ParticleShapeMode.Petal ||
               Config.ShapeMode == ParticleShapeMode.SourceTexture;
    }

    public void ComputeLocalBounds(float texW, float texH, out Vector3 localMin, out Vector3 localMax)
    {
        var cfg = Config;
        ParticleSimulationMath.ComputeLocalBounds(in cfg, texW, texH, out localMin, out localMax);
    }

    internal GpuParticleSpawnPoint[] EnsureAndGetSpawnPoints(
        ID3D11Device device,
        ID3D11DeviceContext ctx,
        ID3D11ShaderResourceView inputSrv,
        int texW,
        int texH,
        long frameSeq)
    {
        _spawnExtractor.ExtractOrReuse(device, ctx, inputSrv, texW, texH, frameSeq, out _);
        return _spawnExtractor.LastPoints;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ParticleMeshVertex
    {
        public Vector3 Position;
        public Vector2 TexCoord;
        public Vector3 Normal;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Uint4
    {
        public uint X;
        public uint Y;
        public uint Z;
        public uint W;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ParticleCb
    {
        public Matrix4x4 WorldMatrix;        // 64
        public Matrix4x4 EmitterWorldMatrix; // 128
        public Matrix4x4 ViewProjMatrix;     // 192
        public Matrix4x4 NormalMatrix;       // 256

        public Vector4 CamRightAndHalfW;     // 272 (xyz = camRight, w = HalfWidth)
        public Vector4 CamDownAndHalfH;      // 288 (xyz = camDown,  w = HalfHeight)

        public Vector4 SimTimeParams;        // 304 (x = TimeSec, y = Lifetime, z = LifeRandom, w = BurstStaggerSec)
        public Uint4   SimUintParams;        // 320 (x = Seed, y = EmissionMode, z = EmitterShape, w = SpawnPointCount)
        public Vector4 SimFlags;             // 336 (x = Prewarm, y = ShapeMode, z = OrientationMode, w = BlendMode)

        public Vector4 EmitterSizeAndTexW;   // 352 (xyz = EmitterSize, w = TexWidth)
        public Vector4 EmitDirAndTexH;       // 368 (xyz = EmitDirection, w = TexHeight)
        public Vector4 Kinematics0;          // 384 (x = Speed, y = SpeedRandom, z = SpreadAngleRad, w = Drag)
        public Vector4 GravityAndTurbStr;    // 400 (xyz = Gravity, w = TurbulenceStrength)
        public Vector4 TurbFreqAndFlutter;   // 416 (x = TurbulenceFreq, y = FlutterStrength, z = SizeBase, w = SizeRandom)
        public Vector4 SizeAndSpin;          // 432 (x = SizeStartMul, y = SizeEndMul, z = AspectRatio, w = VelocityStretch)
        public Vector4 FadeAndTwinkle;       // 448 (x = RotationSpeed3DRad, y = FadeInFrac, z = FadeOutFrac, w = TwinkleStrength)

        public Vector4 ColorStartLinear;     // 464
        public Vector4 ColorEndLinear;       // 480
        public Vector4 LookParams;           // 496 (x = HueVariation, y = EmissiveIntensity, z = LightingInfluence, w = UseSourceColor)
        public Vector4 PassParams;           // 512 (x = Opacity, y = AlphaThreshold, z = AlphaMax, w = LightIntensity)

        public Vector4 MaterialParams;       // 528
        public Vector4 TintColor;            // 544
        public Vector4 EmissiveColor;        // 560
        public Vector4 DetailParams;         // 576

        // Phase 11.6 extension fields (16-byte aligned)
        public Vector4 FrameParams;          // 592 (x = Fps, y = CycleTimeFrames, z = TravelTimeFrames, w = ParticleCount)
        public Vector4 ModeFlags2;           // 608 (x = CalculationMode, y = LoopToggle, z = UseForceAngles, w = GravityArriveAtEnd)
        public Vector4 TrajParams;           // 624 (x = TrajWindowStartSec, y = TrajWindowInvSpan, z = TrajFrameCount, w = AirResistance)
        public Vector4 StartPosAndCurve;     // 640 (xyz = StartPos, w = CurveRange)
        public Vector4 EndPosAndOpMap;       // 656 (xyz = EndPos, w = OpacityMapEnabled)
        public Vector4 ForceAnglesAndPad;    // 672 (xyz = ForceAnglesRad, w = 0)
        public Vector4 ForceRandAnglesAndPad;// 688 (xyz = ForceRandomAnglesRad, w = 0)
        public Vector4 RandPosFlags;         // 704 (xyz = RandomPosEnabled, w = 0)
        public Vector4 RandPosSyncSE;        // 720 (xyz = RandomPosSyncSE, w = 0)
        public Vector4 RandStartPosRange;    // 736 (xyz = RandomStartPosRange, w = 0)
        public Vector4 RandEndPosRange;      // 752 (xyz = RandomEndPosRange, w = 0)
        public Vector4 ScaleStartAndFlags;   // 768 (xyz = ScaleStart, w = RandomScaleEnabled)
        public Vector4 ScaleEndAndSync;      // 784 (xyz = ScaleEnd, w = SyncBits: 1=SyncSE, 2=SyncXYZ)
        public Vector4 RandScaleRangeAndOp;  // 800 (x = RandStartScale, y = RandEndScale, z = StartOpacity, w = EndOpacity)
        public Vector4 RotStartAndOpMid;     // 816 (xyz = RotStartRad, w = OpacityMapMid)
        public Vector4 RotEndAndOpEase;      // 832 (xyz = RotEndRad, w = OpacityMapEase)
        public Vector4 RandRotFlagsAndOpRand;// 848 (xyz = RandomRotEnabled, w = RandomOpacityEnabled)
        public Vector4 RandRotSyncSE;        // 864 (xyz = RandomRotSyncSE, w = 0)
        public Vector4 OpRandAndHsl;         // 880 (x = RandomOpMin, y = RandomOpMax, z = RandomSatRange, w = RandomLumRange)
        public Vector4 RandStartRotRange;    // 896 (xyz = RandomStartRotRangeRad, w = 0)
        public Vector4 RandEndRotRange;      // 912 (xyz = RandomEndRotRangeRad, w = 0)
    }

    // All comments in HLSL MUST be strictly ASCII for D3DCompile compatibility.
    private const string ShaderSource = @"
cbuffer ParticleCb : register(b0)
{
    row_major float4x4 WorldMatrix;
    row_major float4x4 EmitterWorldMatrix;
    row_major float4x4 ViewProjMatrix;
    row_major float4x4 NormalMatrix;

    float4 CamRightAndHalfW;
    float4 CamDownAndHalfH;

    float4 SimTimeParams;
    uint4  SimUintParams;
    float4 SimFlags;

    float4 EmitterSizeAndTexW;
    float4 EmitDirAndTexH;
    float4 Kinematics0;
    float4 GravityAndTurbStr;
    float4 TurbFreqAndFlutter;
    float4 SizeAndSpin;
    float4 FadeAndTwinkle;

    float4 ColorStartLinear;
    float4 ColorEndLinear;
    float4 LookParams;
    float4 PassParams;

    float4 MaterialParams;
    float4 TintColor;
    float4 EmissiveColor;
    float4 DetailParams;

    float4 FrameParams;
    float4 ModeFlags2;
    float4 TrajParams;
    float4 StartPosAndCurve;
    float4 EndPosAndOpMap;
    float4 ForceAnglesAndPad;
    float4 ForceRandAnglesAndPad;
    float4 RandPosFlags;
    float4 RandPosSyncSE;
    float4 RandStartPosRange;
    float4 RandEndPosRange;
    float4 ScaleStartAndFlags;
    float4 ScaleEndAndSync;
    float4 RandScaleRangeAndOp;
    float4 RotStartAndOpMid;
    float4 RotEndAndOpEase;
    float4 RandRotFlagsAndOpRand;
    float4 RandRotSyncSE;
    float4 OpRandAndHsl;
    float4 RandStartRotRange;
    float4 RandEndRotRange;
};
" + LightingShaderCode.HlslCode + @"

struct GpuSpawnPoint
{
    float2 Uv;
    float2 Pad;
    float4 LinearColor;
};

struct GpuTrajectoryFrame
{
    float4 StartPosAndSpeed;
    float4 EndPosAndOpStart;
    float4 GravityAndOpMid;
    float4 ForceRadAndOpEnd;
    float4 ScaleStartAndPad;
    float4 ScaleEndAndPad;
    float4 RotStartRadAndPad;
    float4 RotEndRadAndPad;
};

StructuredBuffer<GpuSpawnPoint>      gSpawnPoints : register(t7);
StructuredBuffer<GpuTrajectoryFrame> gTrajectory  : register(t8);
Texture2D    gTex          : register(t0);
Texture2D    gNormalMap    : register(t1);
Texture2D    gRoughMetal   : register(t6);
SamplerState gSampler      : register(s0);
SamplerState gDetailSampler: register(s4);

struct VSInput
{
    float3 Pos  : POSITION;
    float2 UV   : TEXCOORD0;
    float3 Norm : NORMAL;
    uint   InstId : SV_InstanceID;
};

struct PSInput
{
    float4 Pos      : SV_POSITION;
    float2 UV       : TEXCOORD0;
    float3 Norm     : TEXCOORD1;
    float4 Color    : TEXCOORD2;
    float3 WorldPos : TEXCOORD3;
    float3 HslShift : TEXCOORD4;
};

struct OITOutput
{
    float4 Accum  : SV_Target0;
    float  Reveal : SV_Target1;
};

static const float TAU_P = 6.2831853;

uint HashP(uint x)
{
    x ^= x >> 16;
    x *= 0x7FEB352Du;
    x ^= x >> 15;
    x *= 0x846CA68Bu;
    x ^= x >> 16;
    return x;
}

float Hash01(uint id, uint seed, uint salt)
{
    uint h = HashP(id * 0x9E3779B9u ^ seed * 0x85EBCA6Bu ^ salt * 0xC2B2AE35u);
    return (float)(h & 0x00FFFFFFu) * (1.0 / 16777216.0);
}

float3 HslAdjustLinear(float3 linRgb, float hueShiftTurns, float satDelta, float lumDelta)
{
    if (abs(hueShiftTurns) < 1e-4 && abs(satDelta) < 1e-4 && abs(lumDelta) < 1e-4)
        return linRgb;

    float3 c = sqrt(max(linRgb, 0.0));
    float maxC = max(c.r, max(c.g, c.b));
    float minC = min(c.r, min(c.g, c.b));
    float d = maxC - minC;
    float l = 0.5 * (maxC + minC);

    float h = 0.0;
    float s = 0.0;
    if (d > 1e-5)
    {
        s = d / max(1e-5, 1.0 - abs(2.0 * l - 1.0));
        if (maxC == c.r) h = fmod((c.g - c.b) / d + 6.0, 6.0);
        else if (maxC == c.g) h = (c.b - c.r) / d + 2.0;
        else h = (c.r - c.g) / d + 4.0;
        h /= 6.0;
    }

    h = frac(h + hueShiftTurns);
    s = saturate(s * (1.0 + satDelta));
    l = saturate(l * (1.0 + lumDelta));

    float chr = (1.0 - abs(2.0 * l - 1.0)) * s;
    float3 k = clamp(abs(frac(h + float3(0.0, 2.0 / 3.0, 1.0 / 3.0)) * 6.0 - 3.0) - 1.0, 0.0, 1.0);
    float3 srgb = (k - 0.5) * chr + l;
    return srgb * srgb;
}

float3 ComputeForceDir(float3 angRad)
{
    float pitch = angRad.x;
    float yaw = angRad.y;
    float roll = angRad.z;
    float cp = cos(pitch);
    float x = sin(yaw) * cp;
    float y = -sin(pitch);
    float z = cos(yaw) * cp;
    float cr = cos(roll);
    float sr = sin(roll);
    float3 d = float3(x * cr - y * sr, x * sr + y * cr, z);
    return (dot(d, d) > 1e-6) ? normalize(d) : float3(0.0, 1.0, 0.0);
}

GpuTrajectoryFrame SampleTraj(float birthTimeSec)
{
    int count = (int)(TrajParams.z + 0.5);
    if (count > 0)
    {
        int last = count - 1;
        GpuTrajectoryFrame f;
        if (last == 0 || TrajParams.y <= 0.0)
        {
            f = gTrajectory[0];
        }
        else
        {
            float u = saturate((birthTimeSec - TrajParams.x) * TrajParams.y);
            float idxF = u * (float)last;
            int i0 = clamp((int)idxF, 0, last);
            int i1 = min(i0 + 1, last);
            float t = idxF - (float)i0;
            GpuTrajectoryFrame a = gTrajectory[i0];
            GpuTrajectoryFrame b = gTrajectory[i1];
            f.StartPosAndSpeed = lerp(a.StartPosAndSpeed, b.StartPosAndSpeed, t);
            f.EndPosAndOpStart = lerp(a.EndPosAndOpStart, b.EndPosAndOpStart, t);
            f.GravityAndOpMid = lerp(a.GravityAndOpMid, b.GravityAndOpMid, t);
            f.ForceRadAndOpEnd = lerp(a.ForceRadAndOpEnd, b.ForceRadAndOpEnd, t);
            f.ScaleStartAndPad = lerp(a.ScaleStartAndPad, b.ScaleStartAndPad, t);
            f.ScaleEndAndPad = lerp(a.ScaleEndAndPad, b.ScaleEndAndPad, t);
            f.RotStartRadAndPad = lerp(a.RotStartRadAndPad, b.RotStartRadAndPad, t);
            f.RotEndRadAndPad = lerp(a.RotEndRadAndPad, b.RotEndRadAndPad, t);
        }
        return f;
    }

    GpuTrajectoryFrame c;
    c.StartPosAndSpeed = float4(StartPosAndCurve.xyz, Kinematics0.x);
    c.EndPosAndOpStart = float4(EndPosAndOpMap.xyz, RandScaleRangeAndOp.z);
    c.GravityAndOpMid = float4(GravityAndTurbStr.xyz, RotStartAndOpMid.w);
    c.ForceRadAndOpEnd = float4(ForceAnglesAndPad.xyz, RandScaleRangeAndOp.w);
    c.ScaleStartAndPad = float4(ScaleStartAndFlags.xyz, 0.0);
    c.ScaleEndAndPad = float4(ScaleEndAndSync.xyz, 0.0);
    c.RotStartRadAndPad = float4(RotStartAndOpMid.xyz, 0.0);
    c.RotEndRadAndPad = float4(RotEndAndOpEase.xyz, 0.0);
    return c;
}

float3 RotateEulerXYZ(float3 p, float3 r)
{
    float cx = cos(r.x), sx = sin(r.x);
    float cy = cos(r.y), sy = sin(r.y);
    float cz = cos(r.z), sz = sin(r.z);

    float3 a = float3(p.x, p.y * cx - p.z * sx, p.y * sx + p.z * cx);
    float3 b = float3(a.x * cy + a.z * sy, a.y, -a.x * sy + a.z * cy);
    return float3(b.x * cz - b.y * sz, b.x * sz + b.y * cz, b.z);
}

float4 ProjectWorld(float4 worldPos)
{
    float hw = CamRightAndHalfW.w;
    float hh = CamDownAndHalfH.w;
    if (hw > 0.0)
    {
        float4 pos = mul(worldPos, ViewProjMatrix);
        float4 o;
        o.x =  pos.x / hw;
        o.y = -pos.y / hh;
        o.z = -pos.z / 200000.0 + 0.5 * pos.w;
        o.w =  pos.w;
        return o;
    }
    return mul(worldPos, ViewProjMatrix);
}

PSInput VS_Particle(VSInput input)
{
    PSInput o;
    o.Pos = float4(-2.0, -2.0, -2.0, 1.0);
    o.UV = input.UV;
    o.Norm = float3(0.0, 0.0, 1.0);
    o.Color = float4(0.0, 0.0, 0.0, 0.0);
    o.WorldPos = float3(0.0, 0.0, 0.0);
    o.HslShift = float3(0.0, 0.0, 0.0);

    uint id = input.InstId;
    uint seed = SimUintParams.x;
    float age = 0.0;
    float life = 1.0;
    uint cycle = 0u;

    if (SimUintParams.y == 2u)
    {
        float fps = max(1.0, FrameParams.x);
        float cycleF = max(0.01, FrameParams.y);
        float lifeF = max(0.5, FrameParams.z);
        life = lifeF / fps;
        float tStartF = (float)id * cycleF;
        float timeF = SimTimeParams.x * fps;

        if (ModeFlags2.y > 0.5)
        {
            float loopDurF = max(cycleF, max(1.0, FrameParams.w) * cycleF);
            float tInLoopF = (timeF + 1e-3) - floor((timeF + 1e-3) / loopDurF) * loopDurF;
            float relF = tInLoopF - tStartF;
            if (relF < 0.0) relF += loopDurF;
            if (relF >= lifeF)
                return o;
            age = relF / fps;
        }
        else
        {
            float ageF = (timeF + 1e-3) - tStartF;
            if (ageF < 0.0 || ageF >= lifeF)
                return o;
            age = ageF / fps;
        }
    }
    else
    {
        float lifeRand = 1.0 + (Hash01(id, seed, 1u) * 2.0 - 1.0) * clamp(SimTimeParams.z, 0.0, 0.85);
        life = max(0.05, SimTimeParams.y * lifeRand);

        if (SimUintParams.y == 1u)
        {
            float stagger = Hash01(id, seed, 2u) * max(0.0, SimTimeParams.w);
            age = SimTimeParams.x - stagger;
            if (age < 0.0 || age >= life)
                return o;
        }
        else
        {
            float phase = Hash01(id, seed, 2u) * life;
            float tEff = (SimFlags.x > 0.5) ? (SimTimeParams.x + phase) : (SimTimeParams.x - phase);
            if (tEff < 0.0)
                return o;
            cycle = (uint)floor(tEff / life);
            age = tEff - (float)cycle * life;
        }
    }

    float birthTimeSec = SimTimeParams.x - age;
    GpuTrajectoryFrame tf = SampleTraj(birthTimeSec);
    float3 startPos = tf.StartPosAndSpeed.xyz;
    float  forceSpd = tf.StartPosAndSpeed.w;
    float3 endPos = tf.EndPosAndOpStart.xyz;
    float  opStart = tf.EndPosAndOpStart.w;
    float3 gravityVec = tf.GravityAndOpMid.xyz;
    float  opMid = tf.GravityAndOpMid.w;
    float3 forceRad = tf.ForceRadAndOpEnd.xyz;
    float  opEnd = tf.ForceRadAndOpEnd.w;
    float3 scaleStartVec = tf.ScaleStartAndPad.xyz;
    float3 scaleEndVec = tf.ScaleEndAndPad.xyz;
    float3 rotStartRad = tf.RotStartRadAndPad.xyz;
    float3 rotEndRad = tf.RotEndRadAndPad.xyz;

    float lifeT = saturate(age / life);
    uint saltBase = cycle * 31u;

    float u1 = Hash01(id, seed, 10u + saltBase);
    float u2 = Hash01(id, seed, 11u + saltBase);
    float u3 = Hash01(id, seed, 12u + saltBase);
    float u4 = Hash01(id, seed, 13u + saltBase);
    float u5 = Hash01(id, seed, 14u + saltBase);
    float u6 = Hash01(id, seed, 15u + saltBase);

    float3 halfEmit = EmitterSizeAndTexW.xyz * 0.5;
    float texW = max(1.0, EmitterSizeAndTexW.w);
    float texH = max(1.0, EmitDirAndTexH.w);
    float3 localSpawn = float3(0.0, 0.0, 0.0);
    float3 srcLin = float3(1.0, 1.0, 1.0);
    float srcAlpha = 1.0;

    uint eShape = SimUintParams.z;
    if (eShape == 0u)
    {
        localSpawn = float3((u1 * 2.0 - 1.0) * halfEmit.x, (u2 * 2.0 - 1.0) * halfEmit.y, (u3 * 2.0 - 1.0) * halfEmit.z);
    }
    else if (eShape == 1u || eShape == 2u)
    {
        float z = u1 * 2.0 - 1.0;
        float phi = u2 * TAU_P;
        float rSin = sqrt(max(0.0, 1.0 - z * z));
        float rad = (eShape == 2u) ? 1.0 : pow(u3, 1.0 / 3.0);
        localSpawn = float3(rSin * cos(phi) * rad * halfEmit.x, z * rad * halfEmit.y, rSin * sin(phi) * rad * halfEmit.z);
    }
    else if (eShape == 3u)
    {
        float ang = u1 * TAU_P;
        float rad = 0.85 + 0.30 * u2;
        localSpawn = float3(cos(ang) * rad * halfEmit.x, (u3 * 2.0 - 1.0) * halfEmit.y * 0.2, sin(ang) * rad * halfEmit.z);
    }
    else if (eShape == 4u)
    {
        localSpawn = float3((u1 * 2.0 - 1.0) * halfEmit.x, -halfEmit.y, (u3 * 2.0 - 1.0) * halfEmit.z);
    }
    else if (eShape == 5u)
    {
        localSpawn = float3((u1 * 2.0 - 1.0) * 2.0, (u2 * 2.0 - 1.0) * 2.0, (u3 * 2.0 - 1.0) * 2.0);
    }
    else
    {
        uint spCount = SimUintParams.w;
        if (spCount > 0u)
        {
            uint idx = HashP(id ^ (seed * 747796405u + cycle)) % spCount;
            GpuSpawnPoint sp = gSpawnPoints[idx];
            localSpawn = float3((sp.Uv.x - 0.5) * texW, (sp.Uv.y - 0.5) * texH, (u3 * 2.0 - 1.0) * halfEmit.z);
            srcLin = sp.LinearColor.rgb;
            srcAlpha = sp.LinearColor.a;
        }
        else
        {
            localSpawn = float3((u1 - 0.5) * texW, (u2 - 0.5) * texH, (u3 * 2.0 - 1.0) * halfEmit.z);
        }
    }

    float3 startOff = float3(
        (RandPosFlags.x > 0.5) ? (Hash01(id, seed, 60u + saltBase) - 0.5) * RandStartPosRange.x : 0.0,
        (RandPosFlags.y > 0.5) ? (Hash01(id, seed, 61u + saltBase) - 0.5) * RandStartPosRange.y : 0.0,
        (RandPosFlags.z > 0.5) ? (Hash01(id, seed, 62u + saltBase) - 0.5) * RandStartPosRange.z : 0.0);

    float3 pos;
    float3 vel;

    if (ModeFlags2.x > 0.5)
    {
        float3 endOff = float3(
            (RandPosFlags.x > 0.5) ? ((RandPosSyncSE.x > 0.5 ? startOff.x : 0.0) + (Hash01(id, seed, 63u + saltBase) - 0.5) * RandEndPosRange.x) : 0.0,
            (RandPosFlags.y > 0.5) ? ((RandPosSyncSE.y > 0.5 ? startOff.y : 0.0) + (Hash01(id, seed, 64u + saltBase) - 0.5) * RandEndPosRange.y) : 0.0,
            (RandPosFlags.z > 0.5) ? ((RandPosSyncSE.z > 0.5 ? startOff.z : 0.0) + (Hash01(id, seed, 65u + saltBase) - 0.5) * RandEndPosRange.z) : 0.0);

        float3 p0 = mul(float4(localSpawn + startPos + startOff, 1.0), EmitterWorldMatrix).xyz;
        float3 p1 = mul(float4(localSpawn + endPos + endOff, 1.0), EmitterWorldMatrix).xyz;

        float uProg = lifeT;
        float duDt = 1.0 / life;
        if (TrajParams.w > 1e-3)
        {
            float kE = clamp(TrajParams.w, 0.0, 1.0) * 6.0;
            float denom = max(1e-4, 1.0 - exp(-kE));
            float ekU = exp(-kE * lifeT);
            uProg = (1.0 - ekU) / denom;
            duDt = (kE * ekU) / (denom * life);
        }

        pos = lerp(p0, p1, uProg);
        vel = (p1 - p0) * duDt;

        float gTerm = (ModeFlags2.w > 0.5) ? (lifeT * lifeT - lifeT) : (lifeT * lifeT);
        float dgDt = (ModeFlags2.w > 0.5) ? ((2.0 * lifeT - 1.0) / life) : ((2.0 * lifeT) / life);
        pos += gravityVec * gTerm;
        vel += gravityVec * dgDt;
    }
    else
    {
        float3 emitAxis;
        if (eShape == 2u && dot(localSpawn, localSpawn) > 1e-4)
        {
            emitAxis = normalize(localSpawn);
        }
        else if (ModeFlags2.z > 0.5)
        {
            float3 ang = forceRad + float3(
                (Hash01(id, seed, 69u + saltBase) - 0.5) * ForceRandAnglesAndPad.x,
                (Hash01(id, seed, 70u + saltBase) - 0.5) * ForceRandAnglesAndPad.y,
                (Hash01(id, seed, 71u + saltBase) - 0.5) * ForceRandAnglesAndPad.z);
            emitAxis = ComputeForceDir(ang);
        }
        else
        {
            emitAxis = EmitDirAndTexH.xyz;
            emitAxis = (dot(emitAxis, emitAxis) > 1e-6) ? normalize(emitAxis) : float3(0.0, -1.0, 0.0);
        }

        float3 refUp = (abs(emitAxis.y) < 0.9) ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
        float3 tan1 = normalize(cross(refUp, emitAxis));
        float3 tan2 = cross(emitAxis, tan1);

        float maxCone = Kinematics0.z;
        float cosTheta = 1.0 - u4 * (1.0 - cos(maxCone));
        float sinTheta = sqrt(max(0.0, 1.0 - cosTheta * cosTheta));
        float phiCone = u5 * TAU_P;
        float3 localDir = emitAxis * cosTheta + (tan1 * cos(phiCone) + tan2 * sin(phiCone)) * sinTheta;

        float spd = max(0.0, forceSpd * (1.0 + (u6 * 2.0 - 1.0) * Kinematics0.y));
        float3 p0 = mul(float4(localSpawn + startPos + startOff, 1.0), EmitterWorldMatrix).xyz;
        float3 v0 = mul(float4(localDir * spd, 0.0), EmitterWorldMatrix).xyz;

        float k = max(0.0, Kinematics0.w);
        float ekt = (k > 1e-4) ? exp(-k * age) : 1.0;
        float posTermV = (k > 1e-4) ? ((1.0 - ekt) / k) : age;
        float posTermG = (k > 1e-4) ? ((age - posTermV) / k) : (0.5 * age * age);

        pos = p0 + v0 * posTermV + gravityVec * posTermG;
        vel = v0 * ekt + gravityVec * posTermV;
    }

    float curveRange = StartPosAndCurve.w;
    if (abs(curveRange) > 1e-3)
    {
        float3 cOff = float3(
            (Hash01(id, seed, 66u + saltBase) - 0.5) * curveRange,
            (Hash01(id, seed, 67u + saltBase) - 0.5) * curveRange,
            (Hash01(id, seed, 68u + saltBase) - 0.5) * curveRange);
        float arch = 4.0 * lifeT * (1.0 - lifeT);
        float dArchDt = 4.0 * (1.0 - 2.0 * lifeT) / life;
        pos += cOff * arch;
        vel += cOff * dArchDt;
    }

    float ageRamp = saturate(age * 4.0);
    float phX = Hash01(id, seed, 20u + saltBase) * TAU_P;
    float phY = Hash01(id, seed, 21u + saltBase) * TAU_P;
    float phZ = Hash01(id, seed, 22u + saltBase) * TAU_P;
    float w = max(0.05, TurbFreqAndFlutter.x * TAU_P);

    float turbStr = GravityAndTurbStr.w;
    if (abs(turbStr) > 1e-4)
    {
        float3 turb = float3(
            sin(age * w + phX) * cos(age * w * 0.57 + phZ),
            sin(age * w * 0.83 + phY),
            cos(age * w * 0.71 + phZ) * sin(age * w * 0.43 + phX));
        pos += turb * (turbStr * ageRamp);
        vel += float3(
            cos(age * w + phX) * w * turbStr * ageRamp * 0.5,
            cos(age * w * 0.83 + phY) * w * 0.83 * turbStr * ageRamp * 0.5,
            -sin(age * w * 0.71 + phZ) * w * 0.71 * turbStr * ageRamp * 0.5);
    }

    float flt = TurbFreqAndFlutter.y;
    if (abs(flt) > 1e-4)
    {
        float fw = 4.2;
        pos += float3(
            sin(age * fw + phX) * flt * ageRamp,
            sin(age * fw * 1.3 + phY) * flt * 0.35 * ageRamp,
            cos(age * fw * 0.9 + phZ) * flt * ageRamp);
    }

    float3 sStart = scaleStartVec;
    float3 sEnd = scaleEndVec;
    if (ScaleStartAndFlags.w > 0.5)
    {
        int syncBits = (int)(ScaleEndAndSync.w + 0.5);
        bool syncSE = (syncBits & 1) != 0;
        bool syncXYZ = (syncBits & 2) != 0;
        if (syncXYZ)
        {
            float ds = (Hash01(id, seed, 30u + saltBase) - 0.5) * RandScaleRangeAndOp.x;
            float de = (syncSE ? ds : 0.0) + (Hash01(id, seed, 33u + saltBase) - 0.5) * RandScaleRangeAndOp.y;
            sStart += ds.xxx;
            sEnd += de.xxx;
        }
        else
        {
            float3 ds = float3(
                (Hash01(id, seed, 30u + saltBase) - 0.5) * RandScaleRangeAndOp.x,
                (Hash01(id, seed, 31u + saltBase) - 0.5) * RandScaleRangeAndOp.x,
                (Hash01(id, seed, 32u + saltBase) - 0.5) * RandScaleRangeAndOp.x);
            float3 de = float3(
                (syncSE ? ds.x : 0.0) + (Hash01(id, seed, 33u + saltBase) - 0.5) * RandScaleRangeAndOp.y,
                (syncSE ? ds.y : 0.0) + (Hash01(id, seed, 34u + saltBase) - 0.5) * RandScaleRangeAndOp.y,
                (syncSE ? ds.z : 0.0) + (Hash01(id, seed, 35u + saltBase) - 0.5) * RandScaleRangeAndOp.y);
            sStart += ds;
            sEnd += de;
        }
    }
    else if (TurbFreqAndFlutter.w > 1e-4)
    {
        float sizeRand = 1.0 + (Hash01(id, seed, 30u + saltBase) * 2.0 - 1.0) * clamp(TurbFreqAndFlutter.w, 0.0, 0.9);
        sStart *= sizeRand;
        sEnd *= sizeRand;
    }
    float3 sCur = max(float3(0.01, 0.01, 0.01), lerp(sStart, sEnd, lifeT));
    float3 pSize3 = max(float3(0.5, 0.5, 0.5), TurbFreqAndFlutter.z * sCur);

    float opCurve;
    if (EndPosAndOpMap.w > 0.5)
    {
        float power = 1.0 + clamp(RotEndAndOpEase.w, 0.0, 1.0) * 4.0;
        if (lifeT < 0.5)
        {
            float tEase = 1.0 - pow(max(0.0, 1.0 - lifeT * 2.0), power);
            opCurve = lerp(opStart, opMid, tEase);
        }
        else
        {
            float tEase = pow(max(0.0, (lifeT - 0.5) * 2.0), power);
            opCurve = lerp(opMid, opEnd, tEase);
        }
        opCurve = saturate(opCurve);
    }
    else
    {
        float baseOp = lerp(opStart, opEnd, lifeT);
        float fadeIn = (FadeAndTwinkle.y > 1e-4) ? saturate(lifeT / FadeAndTwinkle.y) : 1.0;
        float fadeOut = (FadeAndTwinkle.z > 1e-4) ? saturate((1.0 - lifeT) / FadeAndTwinkle.z) : 1.0;
        opCurve = saturate(baseOp * fadeIn * fadeOut);
    }
    if (RandRotFlagsAndOpRand.w > 0.5)
    {
        float minO = min(OpRandAndHsl.x, OpRandAndHsl.y);
        float maxO = max(OpRandAndHsl.x, OpRandAndHsl.y);
        opCurve *= lerp(minO, maxO, Hash01(id, seed, 43u + saltBase));
    }
    float twinkle = 1.0 - FadeAndTwinkle.w * (0.5 - 0.5 * sin(age * 9.0 + phX * 3.0));

    float4 pCol = lerp(ColorStartLinear, ColorEndLinear, lifeT);
    float3 hslShift = float3(0.0, 0.0, 0.0);
    if (LookParams.x > 1e-4 || OpRandAndHsl.z > 1e-4 || OpRandAndHsl.w > 1e-4)
    {
        hslShift.x = (LookParams.x > 1e-4) ? (Hash01(id, seed, 40u + saltBase) * 2.0 - 1.0) * LookParams.x : 0.0;
        hslShift.y = (OpRandAndHsl.z > 1e-4) ? (Hash01(id, seed, 41u + saltBase) * 2.0 - 1.0) * OpRandAndHsl.z : 0.0;
        hslShift.z = (OpRandAndHsl.w > 1e-4) ? (Hash01(id, seed, 42u + saltBase) * 2.0 - 1.0) * OpRandAndHsl.w : 0.0;
    }
    if (LookParams.w > 0.5)
    {
        pCol.rgb *= srcLin;
        pCol.a *= srcAlpha;
    }
    pCol.a = saturate(pCol.a * opCurve * twinkle * PassParams.x * TintColor.a);
    pCol.rgb *= TintColor.rgb;
    if (pCol.a <= 0.002)
        return o;

    float3 rStartOff = float3(
        (RandRotFlagsAndOpRand.x > 0.5) ? (Hash01(id, seed, 53u + saltBase) - 0.5) * RandStartRotRange.x : 0.0,
        (RandRotFlagsAndOpRand.y > 0.5) ? (Hash01(id, seed, 54u + saltBase) - 0.5) * RandStartRotRange.y : 0.0,
        (RandRotFlagsAndOpRand.z > 0.5) ? (Hash01(id, seed, 55u + saltBase) - 0.5) * RandStartRotRange.z : 0.0);
    float3 rEndOff = float3(
        (RandRotFlagsAndOpRand.x > 0.5) ? ((RandRotSyncSE.x > 0.5 ? rStartOff.x : 0.0) + (Hash01(id, seed, 56u + saltBase) - 0.5) * RandEndRotRange.x) : 0.0,
        (RandRotFlagsAndOpRand.y > 0.5) ? ((RandRotSyncSE.y > 0.5 ? rStartOff.y : 0.0) + (Hash01(id, seed, 57u + saltBase) - 0.5) * RandEndRotRange.y) : 0.0,
        (RandRotFlagsAndOpRand.z > 0.5) ? ((RandRotSyncSE.z > 0.5 ? rStartOff.z : 0.0) + (Hash01(id, seed, 58u + saltBase) - 0.5) * RandEndRotRange.z) : 0.0);
    float3 rot3 = lerp(rotStartRad + rStartOff, rotEndRad + rEndOff, lifeT);
    if (abs(FadeAndTwinkle.x) > 1e-4)
    {
        rot3.x += (Hash01(id, seed, 50u + saltBase) * 2.0 - 1.0) * FadeAndTwinkle.x * age + phX;
        rot3.y += (Hash01(id, seed, 51u + saltBase) * 2.0 - 1.0) * FadeAndTwinkle.x * age + phY;
        rot3.z += (Hash01(id, seed, 52u + saltBase) * 2.0 - 1.0) * FadeAndTwinkle.x * age + phZ;
    }

    float3 camRight = CamRightAndHalfW.xyz;
    float3 camDown  = CamDownAndHalfH.xyz;
    float3 camFwd   = normalize(cross(camDown, camRight));
    if (dot(camFwd, CameraWorldPosAndPageSize.xyz - pos) < 0.0)
        camFwd = -camFwd;

    float3 localVert = input.Pos;
    int shapeMode = (int)(SimFlags.y + 0.5);
    float srcAspect = (shapeMode == 6) ? (texH / texW) : 1.0;
    localVert.y *= srcAspect;

    float3 worldVertOffset;
    float3 worldNorm;
    int orientMode = (int)(SimFlags.z + 0.5);
    if (orientMode == 0)
    {
        float cR = cos(rot3.z), sR = sin(rot3.z);
        float2 scaledXY = localVert.xy * pSize3.xy;
        float2 rotXY = float2(scaledXY.x * cR - scaledXY.y * sR, scaledXY.x * sR + scaledXY.y * cR);
        worldVertOffset = camRight * rotXY.x + camDown * rotXY.y + camFwd * (localVert.z * pSize3.z);
        worldNorm = normalize(camRight * input.Norm.x + camDown * input.Norm.y + camFwd * input.Norm.z);
    }
    else if (orientMode == 3)
    {
        float3 toCamXZ = float3(CameraWorldPosAndPageSize.x - pos.x, 0.0, CameraWorldPosAndPageSize.z - pos.z);
        float3 az = (dot(toCamXZ, toCamXZ) > 1e-6) ? normalize(toCamXZ) : float3(0.0, 0.0, 1.0);
        float3 ay = float3(0.0, 1.0, 0.0);
        float3 ax = cross(ay, az);
        ax = (dot(ax, ax) > 1e-6) ? normalize(ax) : float3(1.0, 0.0, 0.0);
        az = normalize(cross(ax, ay));
        float3 rPos = RotateEulerXYZ(localVert * pSize3, float3(rot3.x, 0.0, rot3.z));
        float3 rNorm = RotateEulerXYZ(input.Norm, float3(rot3.x, 0.0, rot3.z));
        worldVertOffset = ax * rPos.x + ay * rPos.y + az * rPos.z;
        worldNorm = normalize(ax * rNorm.x + ay * rNorm.y + az * rNorm.z);
    }
    else if (orientMode == 1)
    {
        float speedMag = length(vel);
        float3 viewDir = normalize(CameraWorldPosAndPageSize.xyz - pos);
        float3 axisUp = (speedMag > 1e-3) ? (vel / speedMag) : -camDown;
        float3 side = cross(axisUp, viewDir);
        if (dot(side, side) < 1e-6) side = camRight;
        else side = normalize(side);
        float3 fwd = normalize(cross(side, axisUp));

        float stretch = 1.0 + clamp(speedMag * 0.0025 * max(0.0, SizeAndSpin.w), 0.0, 12.0);
        worldVertOffset = side * (localVert.x * pSize3.x) + axisUp * (localVert.y * pSize3.y * stretch) + fwd * (localVert.z * pSize3.z);
        worldNorm = normalize(side * input.Norm.x + axisUp * input.Norm.y + fwd * input.Norm.z);
    }
    else if (orientMode == 4)
    {
        float vx = dot(vel, camRight);
        float vy = dot(vel, camDown);
        float mag2 = sqrt(vx * vx + vy * vy);
        float dx = (mag2 > 1e-3) ? (vx / mag2) : 0.0;
        float dy = (mag2 > 1e-3) ? (vy / mag2) : 1.0;
        float3 ax0 = normalize(dy * camRight - dx * camDown);
        float3 ay0 = normalize(dx * camRight + dy * camDown);
        float cR = cos(rot3.z), sR = sin(rot3.z);
        float3 ax = normalize(ax0 * cR + ay0 * sR);
        float3 ay = normalize(-ax0 * sR + ay0 * cR);
        float stretch = 1.0 + clamp(mag2 * 0.0025 * max(0.0, SizeAndSpin.w), 0.0, 12.0);
        worldVertOffset = ax * (localVert.x * pSize3.x) + ay * (localVert.y * pSize3.y * stretch) + camFwd * (localVert.z * pSize3.z);
        worldNorm = normalize(ax * input.Norm.x + ay * input.Norm.y + camFwd * input.Norm.z);
    }
    else
    {
        float3 rPos = RotateEulerXYZ(localVert * pSize3, rot3);
        float3 rNorm = RotateEulerXYZ(input.Norm, rot3);
        worldVertOffset = mul(float4(rPos, 0.0), EmitterWorldMatrix).xyz;
        worldNorm = normalize(mul(float4(rNorm, 0.0), NormalMatrix).xyz);
    }

    float4 worldPos = float4(pos + worldVertOffset, 1.0);
    o.Pos = ProjectWorld(worldPos);
    o.UV = input.UV;
    o.Norm = worldNorm;
    o.Color = pCol;
    o.WorldPos = worldPos.xyz;
    o.HslShift = hslShift;
    return o;
}

PSInput VS_OriginalQuad(VSInput input)
{
    PSInput o;
    float4 worldPos = mul(float4(input.Pos.x, input.Pos.y, 0.0, 1.0), WorldMatrix);
    o.Pos = ProjectWorld(worldPos);
    o.UV = input.UV;
    o.Norm = normalize(mul(float4(0.0, 0.0, 1.0, 0.0), NormalMatrix).xyz);
    o.Color = float4(TintColor.rgb, PassParams.x * TintColor.a);
    o.WorldPos = worldPos.xyz;
    o.HslShift = float3(0.0, 0.0, 0.0);
    return o;
}

float EvaluateShape(float2 uv, int shapeMode, out float4 texSampleLinear, out bool hasTexColor)
{
    texSampleLinear = float4(1.0, 1.0, 1.0, 1.0);
    hasTexColor = false;

    if (shapeMode == 6)
    {
        float4 c = gTex.Sample(gSampler, uv);
        float a = c.a;
        float3 srgb = (a > 1e-5) ? (c.rgb / a) : float3(0.0, 0.0, 0.0);
        texSampleLinear = float4(SrgbToLinearUnclamped(srgb), a);
        hasTexColor = true;
        return a;
    }
    if (shapeMode == 7 || shapeMode == 8 || shapeMode == 9)
    {
        return 1.0;
    }

    float2 p = uv * 2.0 - 1.0;
    float r = length(p);

    if (shapeMode == 0)
    {
        float s = saturate(1.0 - r);
        return s * s * 0.985;
    }
    if (shapeMode == 1)
    {
        float aa = max(fwidth(r), 0.02);
        return 1.0 - smoothstep(1.0 - aa, 1.0, r);
    }
    if (shapeMode == 2)
    {
        float core = pow(saturate(1.0 - r * 1.15), 2.5);
        float rayX = exp(-abs(p.y) * 9.0) * saturate(1.0 - abs(p.x));
        float rayY = exp(-abs(p.x) * 9.0) * saturate(1.0 - abs(p.y));
        float diag = pow(saturate(1.0 - r * 1.4), 2.0) * 0.45;
        return saturate(max(core, max(rayX + rayY, diag))) * 0.985;
    }
    if (shapeMode == 3)
    {
        float2 q = float2(p.x * 1.25, p.y);
        float rad = length(q - float2(0.0, -0.05));
        float notch = max(0.0, (-q.y - 0.52) - abs(q.x) * 0.55);
        float d = rad + notch * 0.85 - 0.78;
        float aa = max(fwidth(d), 0.03);
        return (1.0 - smoothstep(-aa, aa, d)) * 0.96;
    }
    if (shapeMode == 4)
    {
        float d = length(float2(p.x * 2.2, p.y * 0.85));
        float s = saturate(1.0 - d);
        return s * s * 0.985;
    }
    // shapeMode == 5 (Ring)
    float ringD = abs(r - 0.72);
    float ringAa = max(fwidth(ringD), 0.02);
    return (1.0 - smoothstep(0.10, 0.16 + ringAa, ringD)) * 0.985;
}

float3 ApplyParticleLighting(
    float3 albedoLinear,
    float3 normal,
    PSInput input,
    float lightingInfluence,
    bool isSolid3D,
    out float outRough,
    out float outMetal,
    out float outClearcoat)
{
    bool isUnlit = (MaterialParams.w < -0.5);
    outRough = (MaterialParams.w > 0.5) ? MaterialParams.y : clamp(DefaultRoughness * 0.85, 0.15, 0.90);
    outMetal = (MaterialParams.w > 0.5) ? MaterialParams.x : 0.0;
    outClearcoat = (MaterialParams.w > 0.5) ? MaterialParams.z : 0.0;

    float3 n = normalize(normal);
    if (!isSolid3D)
    {
        float3 toEye = CameraWorldPosAndPageSize.xyz - input.WorldPos;
        if (dot(n, toEye) < 0.0) n = -n;
    }

    float3 litLinear = albedoLinear;
    if (!isUnlit)
    {
        if (lightingInfluence > 1e-4)
        {
            float3 shaded;
            if (UseSimpleLight > 0.5)
                shaded = CalcSimpleLgtPbrEx(albedoLinear, n, input.WorldPos, outMetal, outRough, outClearcoat, PassParams.w);
            else
                shaded = CalcDynamicLgtPbrEx(albedoLinear, n, input.WorldPos, input.Pos.xy, outMetal, outRough, outClearcoat);
            litLinear = lerp(albedoLinear, shaded, lightingInfluence);
        }
        else if (WbParams0.x > 0.5 && SimFlags.w < 0.5)
        {
            // Under Workbench Alpha mode, keep unlit particles softly responsive unless additive
            litLinear = CalcDynamicLgtPbrEx(albedoLinear, n, input.WorldPos, input.Pos.xy, outMetal, outRough, outClearcoat);
        }
    }

    if (LookParams.y > 0.0 && (isUnlit || WbParams0.x < 0.5 || WbParams0.z < 0.5 || SimFlags.w > 0.5))
    {
        litLinear += albedoLinear * LookParams.y;
    }
    if (EmissiveColor.w > 0.0 && (isUnlit || WbParams0.x < 0.5 || WbParams0.z < 0.5 || SimFlags.w > 0.5))
    {
        litLinear += EmissiveColor.rgb * EmissiveColor.w;
    }
    return litLinear;
}

OpaqueMrtOutput PS_Particle_Opaque(PSInput input)
{
    int shapeMode = (int)(SimFlags.y + 0.5);
    float4 texLin;
    bool hasTex;
    float shapeA = EvaluateShape(input.UV, shapeMode, texLin, hasTex);
    float a = input.Color.a * shapeA;
    clip(a - PassParams.y);

    float3 albedo = input.Color.rgb * (hasTex ? texLin.rgb : float3(1.0, 1.0, 1.0));
    albedo = HslAdjustLinear(albedo, input.HslShift.x, input.HslShift.y, input.HslShift.z);
    bool isSolid3D = (shapeMode == 8 || shapeMode == 9);
    float r, m, cc;
    float3 lit = ApplyParticleLighting(albedo, input.Norm, input, LookParams.z, isSolid3D, r, m, cc);
    return PackOpaqueMrt(float4(lit * a, a), normalize(input.Norm), albedo, r, m, cc);
}

OITOutput PS_Particle_OIT(PSInput input)
{
    int shapeMode = (int)(SimFlags.y + 0.5);
    float4 texLin;
    bool hasTex;
    float shapeA = EvaluateShape(input.UV, shapeMode, texLin, hasTex);
    float a = input.Color.a * shapeA;
    clip(a - 0.004);
    clip(0.999 - a);

    float3 albedo = input.Color.rgb * (hasTex ? texLin.rgb : float3(1.0, 1.0, 1.0));
    albedo = HslAdjustLinear(albedo, input.HslShift.x, input.HslShift.y, input.HslShift.z);
    bool isSolid3D = (shapeMode == 8 || shapeMode == 9);
    float r, m, cc;
    float3 lit = ApplyParticleLighting(albedo, input.Norm, input, LookParams.z, isSolid3D, r, m, cc);

    float4 premul = float4(lit * a, a);
    float z = input.Pos.z;
    float weight = clamp(
        pow(min(1.0, premul.a * 10.0) + 0.01, 3.0) *
        1e8 * pow(1.0 - z * 0.9, 3.0),
        1e-2, 3e3);

    OITOutput o;
    o.Accum = premul * weight;
    o.Reveal = premul.a;
    return o;
}

float4 PS_Particle_Post(PSInput input) : SV_Target
{
    int shapeMode = (int)(SimFlags.y + 0.5);
    float4 texLin;
    bool hasTex;
    float shapeA = EvaluateShape(input.UV, shapeMode, texLin, hasTex);
    float a = input.Color.a * shapeA;

    bool isAdditive = (SimFlags.w > 0.5);
    clip(a - (isAdditive ? 0.002 : 0.004));
    if (!isAdditive)
        clip(PassParams.z - a);

    float3 albedo = input.Color.rgb * (hasTex ? texLin.rgb : float3(1.0, 1.0, 1.0));
    albedo = HslAdjustLinear(albedo, input.HslShift.x, input.HslShift.y, input.HslShift.z);
    bool isSolid3D = (shapeMode == 8 || shapeMode == 9);
    float r, m, cc;
    float3 lit = ApplyParticleLighting(albedo, input.Norm, input, LookParams.z, isSolid3D, r, m, cc);
    return float4(lit * a, saturate(a));
}

void PS_Particle_Shadow(PSInput input)
{
    int shapeMode = (int)(SimFlags.y + 0.5);
    float4 texLin;
    bool hasTex;
    float shapeA = EvaluateShape(input.UV, shapeMode, texLin, hasTex);
    float a = input.Color.a * shapeA;
    clip(a - PassParams.y);
}

float4 EvalOriginalTex(PSInput input, out float3 albedoLin, out float3 n, out float r, out float m, out float cc)
{
    float4 c = gTex.Sample(gSampler, input.UV);
    c.rgb *= TintColor.rgb;
    c *= input.Color.a;
    float a = c.a;
    float3 srgb = (a > 1e-5) ? (c.rgb / a) : float3(0.0, 0.0, 0.0);
    albedoLin = SrgbToLinearUnclamped(srgb);
    float3 lit = ApplyParticleLighting(albedoLin, input.Norm, input, 1.0, false, r, m, cc);
    n = normalize(input.Norm);
    return float4(lit * a, a);
}

OpaqueMrtOutput PS_Original_Opaque(PSInput input)
{
    float4 c = gTex.Sample(gSampler, input.UV);
    float a = c.a * input.Color.a;
    clip(a - PassParams.y);
    float3 albedo, n;
    float r, m, cc;
    float4 col = EvalOriginalTex(input, albedo, n, r, m, cc);
    return PackOpaqueMrt(col, n, albedo, r, m, cc);
}

float4 PS_Original_SemiTrans(PSInput input) : SV_Target
{
    float4 c = gTex.Sample(gSampler, input.UV);
    float a = c.a * input.Color.a;
    clip(a - 0.004);
    clip(0.999 - a);
    float3 albedo, n;
    float r, m, cc;
    return EvalOriginalTex(input, albedo, n, r, m, cc);
}

OITOutput PS_Original_OIT(PSInput input)
{
    float4 c = gTex.Sample(gSampler, input.UV);
    float a = c.a * input.Color.a;
    clip(a - 0.004);
    clip(0.999 - a);
    float3 albedo, n;
    float r, m, cc;
    float4 col = EvalOriginalTex(input, albedo, n, r, m, cc);
    float z = input.Pos.z;
    float weight = clamp(pow(min(1.0, col.a * 10.0) + 0.01, 3.0) * 1e8 * pow(1.0 - z * 0.9, 3.0), 1e-2, 3e3);
    OITOutput o;
    o.Accum = col * weight;
    o.Reveal = col.a;
    return o;
}

void PS_Original_DepthOnly(PSInput input)
{
    float4 c = gTex.Sample(gSampler, input.UV);
    float a = c.a * input.Color.a;
    clip(a - PassParams.y);
    clip(PassParams.z - a);
}
";

    private bool _initialized;
    private IntPtr _devicePointer = IntPtr.Zero;

    private ID3D11VertexShader? _vsParticle;
    private ID3D11VertexShader? _vsOriginal;
    private ID3D11PixelShader? _psParticleOpaque;
    private ID3D11PixelShader? _psParticleOit;
    private ID3D11PixelShader? _psParticlePost;
    private ID3D11PixelShader? _psParticleShadow;
    private ID3D11PixelShader? _psOrigOpaque;
    private ID3D11PixelShader? _psOrigSemi;
    private ID3D11PixelShader? _psOrigOit;
    private ID3D11PixelShader? _psOrigDepth;

    private ID3D11InputLayout? _inputLayout;
    private ID3D11Buffer? _meshVb;
    private ID3D11Buffer? _cbBuffer;
    private ID3D11SamplerState? _sampler;
    private ID3D11SamplerState? _detailSampler;
    private ID3D11BlendState? _blendAdditive;

    internal ParticleInstanceBuffer ModelInstanceBuffer { get; } = new();

    private readonly ParticleSpawnPointExtractor _spawnExtractor = new();
    private readonly ParticleTrajectoryGpuBuffer _trajBuffer = new();

    private const int QuadVertStart = 0;
    private const int QuadVertCount = 6;
    private const int CubeVertStart = 6;
    private const int CubeVertCount = 36;
    private const int DiamondVertStart = 42;
    private const int DiamondVertCount = 24;

    public void Initialize(ID3D11Device device, ID3D11DeviceContext ctx)
    {
        if (_initialized && _devicePointer == device.NativePointer) return;
        if (_initialized) Dispose();

        try
        {
            ShaderBytecodeCache.PrecompileBatch(
            new ShaderCompileSpec("Particle_VS_Inst", ShaderSource, "VS_Particle", "vs_5_0", "particle_shader"),
            new ShaderCompileSpec("Particle_VS_Orig", ShaderSource, "VS_OriginalQuad", "vs_5_0", "particle_shader"),
            new ShaderCompileSpec("Particle_PS_Opaque", ShaderSource, "PS_Particle_Opaque", "ps_5_0", "particle_shader"),
            new ShaderCompileSpec("Particle_PS_OIT", ShaderSource, "PS_Particle_OIT", "ps_5_0", "particle_shader"),
            new ShaderCompileSpec("Particle_PS_Post", ShaderSource, "PS_Particle_Post", "ps_5_0", "particle_shader"),
            new ShaderCompileSpec("Particle_PS_Shadow", ShaderSource, "PS_Particle_Shadow", "ps_5_0", "particle_shader"),
            new ShaderCompileSpec("Particle_PS_OrigOp", ShaderSource, "PS_Original_Opaque", "ps_5_0", "particle_shader"),
            new ShaderCompileSpec("Particle_PS_OrigSemi", ShaderSource, "PS_Original_SemiTrans", "ps_5_0", "particle_shader"),
            new ShaderCompileSpec("Particle_PS_OrigOIT", ShaderSource, "PS_Original_OIT", "ps_5_0", "particle_shader"),
            new ShaderCompileSpec("Particle_PS_OrigDep", ShaderSource, "PS_Original_DepthOnly", "ps_5_0", "particle_shader"));

        var vsPartBytes = ShaderBytecodeCache.GetOrCompile("Particle_VS_Inst", ShaderSource, "VS_Particle", "vs_5_0", "particle_shader");
            var vsOrigBytes = ShaderBytecodeCache.GetOrCompile("Particle_VS_Orig", ShaderSource, "VS_OriginalQuad", "vs_5_0", "particle_shader");
            var psPartOpBytes = ShaderBytecodeCache.GetOrCompile("Particle_PS_Opaque", ShaderSource, "PS_Particle_Opaque", "ps_5_0", "particle_shader");
            var psPartOitBytes = ShaderBytecodeCache.GetOrCompile("Particle_PS_OIT", ShaderSource, "PS_Particle_OIT", "ps_5_0", "particle_shader");
            var psPartPostBytes = ShaderBytecodeCache.GetOrCompile("Particle_PS_Post", ShaderSource, "PS_Particle_Post", "ps_5_0", "particle_shader");
            var psPartShadBytes = ShaderBytecodeCache.GetOrCompile("Particle_PS_Shadow", ShaderSource, "PS_Particle_Shadow", "ps_5_0", "particle_shader");

            var psOrigOpBytes = ShaderBytecodeCache.GetOrCompile("Particle_PS_OrigOp", ShaderSource, "PS_Original_Opaque", "ps_5_0", "particle_shader");
            var psOrigSemiBytes = ShaderBytecodeCache.GetOrCompile("Particle_PS_OrigSemi", ShaderSource, "PS_Original_SemiTrans", "ps_5_0", "particle_shader");
            var psOrigOitBytes = ShaderBytecodeCache.GetOrCompile("Particle_PS_OrigOIT", ShaderSource, "PS_Original_OIT", "ps_5_0", "particle_shader");
            var psOrigDepBytes = ShaderBytecodeCache.GetOrCompile("Particle_PS_OrigDep", ShaderSource, "PS_Original_DepthOnly", "ps_5_0", "particle_shader");

            if (vsPartBytes == null || vsOrigBytes == null ||
                psPartOpBytes == null || psPartOitBytes == null || psPartPostBytes == null || psPartShadBytes == null ||
                psOrigOpBytes == null || psOrigSemiBytes == null || psOrigOitBytes == null || psOrigDepBytes == null)
            {
                return;
            }

            _vsParticle = device.CreateVertexShader(vsPartBytes);
            _vsOriginal = device.CreateVertexShader(vsOrigBytes);
            _psParticleOpaque = device.CreatePixelShader(psPartOpBytes);
            _psParticleOit = device.CreatePixelShader(psPartOitBytes);
            _psParticlePost = device.CreatePixelShader(psPartPostBytes);
            _psParticleShadow = device.CreatePixelShader(psPartShadBytes);
            _psOrigOpaque = device.CreatePixelShader(psOrigOpBytes);
            _psOrigSemi = device.CreatePixelShader(psOrigSemiBytes);
            _psOrigOit = device.CreatePixelShader(psOrigOitBytes);
            _psOrigDepth = device.CreatePixelShader(psOrigDepBytes);

            var inputElements = new[]
            {
                new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float,   12, 0),
                new InputElementDescription("NORMAL",   0, Format.R32G32B32_Float, 20, 0),
            };
            _inputLayout = device.CreateInputLayout(inputElements, vsPartBytes);

            CreateMeshBuffer(device);

            _cbBuffer = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<ParticleCb>(), BindFlags.ConstantBuffer));
            _sampler = device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                ComparisonFunction = ComparisonFunction.Always,
                MaxLOD = float.MaxValue,
            });
            _detailSampler = device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Wrap,
                AddressV = TextureAddressMode.Wrap,
                AddressW = TextureAddressMode.Wrap,
                ComparisonFunction = ComparisonFunction.Always,
                MaxLOD = float.MaxValue,
            });

            var addDesc = new BlendDescription { AlphaToCoverageEnable = false, IndependentBlendEnable = false };
            addDesc.RenderTarget[0] = new RenderTargetBlendDescription
            {
                IsBlendEnabled = true,
                SourceBlend = Blend.One,
                DestinationBlend = Blend.One,
                BlendOperation = BlendOperation.Add,
                SourceBlendAlpha = Blend.One,
                DestinationBlendAlpha = Blend.InverseSourceAlpha,
                BlendOperationAlpha = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteEnable.All,
            };
            _blendAdditive = device.CreateBlendState(addDesc);

            _devicePointer = device.NativePointer;
            _initialized = true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Iyahon_D3D11Renderer_Core] ParticleD3DEffect Initialize error: {ex.Message}");
            Dispose();
        }
    }

    private unsafe void CreateMeshBuffer(ID3D11Device device)
    {
        var verts = new List<ParticleMeshVertex>(66);

        // 0..5: Unit Quad [-0.5..0.5] in X/Y, z=0
        AddQuad(verts,
            new Vector3(-0.5f, -0.5f, 0f), new Vector3(0.5f, -0.5f, 0f),
            new Vector3(-0.5f, 0.5f, 0f), new Vector3(0.5f, 0.5f, 0f),
            new Vector3(0f, 0f, 1f));

        // 6..41: Unit Cube3D (6 faces x 6 verts = 36 verts)
        AddQuad(verts, new(-0.5f, -0.5f, -0.5f), new(0.5f, -0.5f, -0.5f), new(-0.5f, 0.5f, -0.5f), new(0.5f, 0.5f, -0.5f), new(0, 0, -1));
        AddQuad(verts, new(0.5f, -0.5f, 0.5f), new(-0.5f, -0.5f, 0.5f), new(0.5f, 0.5f, 0.5f), new(-0.5f, 0.5f, 0.5f), new(0, 0, 1));
        AddQuad(verts, new(0.5f, -0.5f, -0.5f), new(0.5f, -0.5f, 0.5f), new(0.5f, 0.5f, -0.5f), new(0.5f, 0.5f, 0.5f), new(1, 0, 0));
        AddQuad(verts, new(-0.5f, -0.5f, 0.5f), new(-0.5f, -0.5f, -0.5f), new(-0.5f, 0.5f, 0.5f), new(-0.5f, 0.5f, -0.5f), new(-1, 0, 0));
        AddQuad(verts, new(-0.5f, -0.5f, 0.5f), new(0.5f, -0.5f, 0.5f), new(-0.5f, -0.5f, -0.5f), new(0.5f, -0.5f, -0.5f), new(0, -1, 0));
        AddQuad(verts, new(-0.5f, 0.5f, -0.5f), new(0.5f, 0.5f, -0.5f), new(-0.5f, 0.5f, 0.5f), new(0.5f, 0.5f, 0.5f), new(0, 1, 0));

        // 42..65: Unit Diamond3D (Octahedron: 8 tris x 3 verts = 24 verts)
        Vector3 top = new(0f, -0.55f, 0f);
        Vector3 bot = new(0f, 0.55f, 0f);
        Vector3[] ring =
        {
            new( 0.5f, 0f,  0f),
            new( 0f,   0f,  0.5f),
            new(-0.5f, 0f,  0f),
            new( 0f,   0f, -0.5f),
        };
        for (int i = 0; i < 4; i++)
        {
            Vector3 a = ring[i];
            Vector3 b = ring[(i + 1) & 3];
            AddTri(verts, top, b, a, new Vector2(0.5f, 0f), new Vector2(1f, 0.5f), new Vector2(0f, 0.5f));
            AddTri(verts, bot, a, b, new Vector2(0.5f, 1f), new Vector2(0f, 0.5f), new Vector2(1f, 0.5f));
        }

        var arr = verts.ToArray();
        int stride = Marshal.SizeOf<ParticleMeshVertex>();
        fixed (ParticleMeshVertex* p = arr)
        {
            _meshVb = device.CreateBuffer(
                new BufferDescription(stride * arr.Length, BindFlags.VertexBuffer, ResourceUsage.Immutable),
                new SubresourceData((IntPtr)p, stride * arr.Length));
        }
    }

    private static void AddQuad(List<ParticleMeshVertex> list, Vector3 v0, Vector3 v1, Vector3 v2, Vector3 v3, Vector3 n)
    {
        list.Add(new ParticleMeshVertex { Position = v0, TexCoord = new Vector2(0f, 0f), Normal = n });
        list.Add(new ParticleMeshVertex { Position = v1, TexCoord = new Vector2(1f, 0f), Normal = n });
        list.Add(new ParticleMeshVertex { Position = v2, TexCoord = new Vector2(0f, 1f), Normal = n });
        list.Add(new ParticleMeshVertex { Position = v1, TexCoord = new Vector2(1f, 0f), Normal = n });
        list.Add(new ParticleMeshVertex { Position = v3, TexCoord = new Vector2(1f, 1f), Normal = n });
        list.Add(new ParticleMeshVertex { Position = v2, TexCoord = new Vector2(0f, 1f), Normal = n });
    }

    private static void AddTri(List<ParticleMeshVertex> list, Vector3 a, Vector3 b, Vector3 c, Vector2 uvA, Vector2 uvB, Vector2 uvC)
    {
        Vector3 n = Vector3.Normalize(Vector3.Cross(b - a, c - a));
        Vector3 centroid = (a + b + c) / 3f;
        if (Vector3.Dot(n, centroid) < 0f) n = -n;
        list.Add(new ParticleMeshVertex { Position = a, TexCoord = uvA, Normal = n });
        list.Add(new ParticleMeshVertex { Position = b, TexCoord = uvB, Normal = n });
        list.Add(new ParticleMeshVertex { Position = c, TexCoord = uvC, Normal = n });
    }

    public void Render(ID3D11DeviceContext ctx, ID3D11Device device, ID3D11ShaderResourceView inputSrv, D3DRenderContext renderContext)
    {
        if (!_initialized || _vsParticle == null || _meshVb == null || _cbBuffer == null) return;

        var cfg = Config;
        float texW = MathF.Max(1f, renderContext.TextureWidth);
        float texH = MathF.Max(1f, renderContext.TextureHeight);
        var itemWorld = renderContext.WorldMatrix;
        Matrix4x4 emitterWorld = ParticleSimulationMath.BuildEmitterWorldMatrix(in itemWorld, texW, texH);

        ID3D11ShaderResourceView? spawnSrv = _spawnExtractor.GetDummySrv(device);
        int spawnCount = 0;
        if (cfg.EmitterShape == ParticleEmitterShape.SourceImageAlpha)
        {
            spawnSrv = _spawnExtractor.ExtractOrReuse(
                device, ctx, inputSrv, (int)texW, (int)texH, renderContext.FrameSequenceId, out spawnCount);
        }

        if (cfg.ShowOriginal)
        {
            DrawOriginalQuad(device, ctx, inputSrv, renderContext, emitterWorld, spawnCount, spawnSrv);
        }

        int particleCount = Math.Clamp(cfg.ParticleCount, 0, 50000);
        if (particleCount <= 0)
            return;

        if (renderContext.IsShadowPass)
        {
            if (!cfg.CastShadow) return;
            DrawParticlesInternal(device, ctx, inputSrv, renderContext, emitterWorld, spawnCount, spawnSrv, _psParticleShadow!, renderContext.AlphaThreshold, 2.0f);
            return;
        }

        if (renderContext.IsOitPass)
        {
            if (cfg.BlendMode != ParticleBlendMode.Alpha) return;
            DrawParticlesInternal(device, ctx, inputSrv, renderContext, emitterWorld, spawnCount, spawnSrv, _psParticleOit!, 0.004f, 0.999f);
            return;
        }

        if (renderContext.IsSemiTransPass)
        {
            // In main DepthSortRenderer Standard mode (HalfScreenWidth > 0), particles draw in RenderPostPass
            // so alpha particles blend cleanly without stencil cutoff artifacts.
            if (renderContext.HalfScreenWidth > 0f)
                return;

            // 3D Viewport (HalfScreenWidth == 0) renders semi-transparent / additive particles directly here.
            if (cfg.BlendMode == ParticleBlendMode.Additive && _blendAdditive != null)
                ctx.OMSetBlendState(_blendAdditive, null, unchecked((int)0xFFFFFFFF));

            DrawParticlesInternal(device, ctx, inputSrv, renderContext, emitterWorld, spawnCount, spawnSrv, _psParticlePost!, 0.004f, 0.999f);
            return;
        }

        // Opaque pass: draw opaque cores / 3D solid cubes & diamonds in Alpha mode
        if (cfg.BlendMode == ParticleBlendMode.Alpha && CanHaveOpaquePixels(in cfg))
        {
            DrawParticlesInternal(device, ctx, inputSrv, renderContext, emitterWorld, spawnCount, spawnSrv, _psParticleOpaque!, renderContext.AlphaThreshold, 2.0f);
        }
    }

    public void RenderPostPass(ID3D11DeviceContext ctx, ID3D11Device device, ID3D11ShaderResourceView inputSrv, D3DRenderContext renderContext)
    {
        if (!_initialized || _vsParticle == null || _psParticlePost == null || _meshVb == null || _cbBuffer == null)
            return;

        var cfg = Config;
        int particleCount = Math.Clamp(cfg.ParticleCount, 0, 50000);
        if (particleCount <= 0)
            return;

        float texW = MathF.Max(1f, renderContext.TextureWidth);
        float texH = MathF.Max(1f, renderContext.TextureHeight);
        var itemWorld = renderContext.WorldMatrix;
        Matrix4x4 emitterWorld = ParticleSimulationMath.BuildEmitterWorldMatrix(in itemWorld, texW, texH);

        ID3D11ShaderResourceView? spawnSrv = _spawnExtractor.GetDummySrv(device);
        int spawnCount = 0;
        if (cfg.EmitterShape == ParticleEmitterShape.SourceImageAlpha)
        {
            spawnSrv = _spawnExtractor.ExtractOrReuse(
                device, ctx, inputSrv, (int)texW, (int)texH, renderContext.FrameSequenceId, out spawnCount);
        }

        DrawParticlesInternal(device, ctx, inputSrv, renderContext, emitterWorld, spawnCount, spawnSrv, _psParticlePost, 0.004f, 0.999f);
    }

    private static bool CanHaveOpaquePixels(in ParticleSimulationConfig cfg)
    {
        if (cfg.ColorStartLinear.W < 0.999f && cfg.ColorEndLinear.W < 0.999f)
            return false;
        if (cfg.OpacityMapEnabled && cfg.StartOpacity < 0.999f && cfg.OpacityMapMid < 0.999f && cfg.EndOpacity < 0.999f)
            return false;
        if (!cfg.OpacityMapEnabled && cfg.StartOpacity < 0.999f && cfg.EndOpacity < 0.999f)
            return false;
        return cfg.ShapeMode == ParticleShapeMode.Cube3D ||
               cfg.ShapeMode == ParticleShapeMode.Diamond3D ||
               cfg.ShapeMode == ParticleShapeMode.QuadCard ||
               cfg.ShapeMode == ParticleShapeMode.HardCircle ||
               cfg.ShapeMode == ParticleShapeMode.SourceTexture;
    }

    private void DrawOriginalQuad(
        ID3D11Device device,
        ID3D11DeviceContext ctx,
        ID3D11ShaderResourceView inputSrv,
        D3DRenderContext renderContext,
        in Matrix4x4 emitterWorld,
        int spawnCount,
        ID3D11ShaderResourceView? spawnSrv)
    {
        ID3D11PixelShader activePs;
        float alphaMin = renderContext.AlphaThreshold;
        float alphaMax = 2.0f;

        if (renderContext.IsShadowPass)
        {
            activePs = _psOrigDepth!;
        }
        else if (renderContext.IsOitPass)
        {
            activePs = _psOrigOit!;
        }
        else if (renderContext.IsDepthOnlyPass && renderContext.IsSemiTransPass)
        {
            activePs = _psOrigDepth!;
            alphaMin = 0.004f;
            alphaMax = 0.999f;
        }
        else if (renderContext.IsSemiTransPass)
        {
            activePs = _psOrigSemi!;
        }
        else
        {
            activePs = _psOrigOpaque!;
        }

        BindCommonState(device, ctx, inputSrv, renderContext, in emitterWorld, spawnCount, spawnSrv, alphaMin, alphaMax, _vsOriginal!, activePs);
        ctx.Draw(QuadVertCount, QuadVertStart);
        UnbindSrvs(ctx);
    }

    private void DrawParticlesInternal(
        ID3D11Device device,
        ID3D11DeviceContext ctx,
        ID3D11ShaderResourceView inputSrv,
        D3DRenderContext renderContext,
        in Matrix4x4 emitterWorld,
        int spawnCount,
        ID3D11ShaderResourceView? spawnSrv,
        ID3D11PixelShader pixelShader,
        float alphaMin,
        float alphaMax)
    {
        int particleCount = Math.Clamp(Config.ParticleCount, 1, 50000);
        BindCommonState(device, ctx, inputSrv, renderContext, in emitterWorld, spawnCount, spawnSrv, alphaMin, alphaMax, _vsParticle!, pixelShader);

        int vertStart = Config.ShapeMode switch
        {
            ParticleShapeMode.Cube3D => CubeVertStart,
            ParticleShapeMode.Diamond3D => DiamondVertStart,
            _ => QuadVertStart,
        };
        int vertCount = Config.ShapeMode switch
        {
            ParticleShapeMode.Cube3D => CubeVertCount,
            ParticleShapeMode.Diamond3D => DiamondVertCount,
            _ => QuadVertCount,
        };

        ctx.DrawInstanced(vertCount, particleCount, vertStart, 0);
        UnbindSrvs(ctx);
    }

    private void BindCommonState(
        ID3D11Device device,
        ID3D11DeviceContext ctx,
        ID3D11ShaderResourceView inputSrv,
        D3DRenderContext renderContext,
        in Matrix4x4 emitterWorld,
        int spawnCount,
        ID3D11ShaderResourceView? spawnSrv,
        float alphaMin,
        float alphaMax,
        ID3D11VertexShader vs,
        ID3D11PixelShader ps)
    {
        ExtractCameraBasis(renderContext, out Vector3 camRight, out Vector3 camDown);

        var cfg = Config;
        var mat = renderContext.Material;
        bool hasMat = mat.Enabled;
        float texW = MathF.Max(1f, renderContext.TextureWidth);
        float texH = MathF.Max(1f, renderContext.TextureHeight);
        Matrix4x4 emitterNormalMat = MatrixTransformHelper.ComputeNormalMatrix(emitterWorld);
        const float Deg2Rad = MathF.PI / 180f;

        int trajCount = cfg.TrajectoryFrames != null ? Math.Min(cfg.TrajectoryFrames.Length, ParticleTrajectoryGpuBuffer.MaxTrajectorySamples) : 0;
        var trajSrv = _trajBuffer.GetOrUploadSrv(device, ctx, cfg.TrajectoryFrames, cfg.TrajectoryHash);

        var cb = new ParticleCb
        {
            WorldMatrix = renderContext.WorldMatrix,
            EmitterWorldMatrix = emitterWorld,
            ViewProjMatrix = renderContext.ViewProjectionMatrix,
            NormalMatrix = cfg.ShowOriginal && vs == _vsOriginal ? renderContext.NormalMatrix : emitterNormalMat,

            CamRightAndHalfW = new Vector4(camRight, renderContext.HalfScreenWidth),
            CamDownAndHalfH = new Vector4(camDown, renderContext.HalfScreenHeight),

            SimTimeParams = new Vector4(cfg.TimeSec, MathF.Max(0.05f, cfg.Lifetime), cfg.LifeRandom, cfg.BurstStaggerSec),
            SimUintParams = new Uint4 { X = cfg.Seed, Y = (uint)cfg.EmissionMode, Z = (uint)cfg.EmitterShape, W = (uint)Math.Max(0, spawnCount) },
            SimFlags = new Vector4(cfg.Prewarm ? 1f : 0f, (float)(int)cfg.ShapeMode, (float)(int)cfg.OrientationMode, (float)(int)cfg.BlendMode),

            EmitterSizeAndTexW = new Vector4(cfg.EmitterSize, texW),
            EmitDirAndTexH = new Vector4(cfg.EmitDirection, texH),
            Kinematics0 = new Vector4(cfg.Speed, cfg.SpeedRandom, Math.Clamp(cfg.SpreadAngleDeg, 0f, 180f) * Deg2Rad, cfg.Drag),
            GravityAndTurbStr = new Vector4(cfg.Gravity, cfg.TurbulenceStrength),
            TurbFreqAndFlutter = new Vector4(cfg.TurbulenceFreq, cfg.FlutterStrength, cfg.SizeBase, cfg.SizeRandom),
            SizeAndSpin = new Vector4(cfg.SizeStartMul, cfg.SizeEndMul, MathF.Max(0.05f, cfg.AspectRatio), cfg.VelocityStretch),
            FadeAndTwinkle = new Vector4(cfg.RotationSpeed3DDeg * Deg2Rad, cfg.FadeInFrac, cfg.FadeOutFrac, cfg.TwinkleStrength),

            ColorStartLinear = cfg.ColorStartLinear,
            ColorEndLinear = cfg.ColorEndLinear,
            LookParams = new Vector4(cfg.HueVariation, cfg.EmissiveIntensity, Math.Clamp(cfg.LightingInfluence, 0f, 1f), cfg.UseSourceColor ? 1f : 0f),
            PassParams = new Vector4(renderContext.Opacity, alphaMin, alphaMax, cfg.LightIntensity),

            MaterialParams = renderContext.DisableLighting
                ? new Vector4(mat.Metallic, mat.Roughness, mat.Clearcoat, -1f)
                : (hasMat ? new Vector4(mat.Metallic, mat.Roughness, mat.Clearcoat, 1f) : Vector4.Zero),
            TintColor = hasMat ? mat.TintColor : Vector4.One,
            EmissiveColor = hasMat ? mat.EmissiveColor : Vector4.Zero,
            DetailParams = hasMat
                ? new Vector4(mat.NormalStrength, renderContext.NormalMapSrv != null ? 1f : 0f, renderContext.RoughnessMapSrv != null ? 2f : 0f, mat.UvScale > 0f ? mat.UvScale : 1f)
                : new Vector4(1f, 0f, 0f, 1f),

            FrameParams = new Vector4(MathF.Max(1f, cfg.Fps), cfg.CycleTimeFrames, cfg.TravelTimeFrames, Math.Clamp(cfg.ParticleCount, 1, 50000)),
            ModeFlags2 = new Vector4((float)(int)cfg.CalculationMode, cfg.LoopToggle ? 1f : 0f, cfg.UseForceAngles ? 1f : 0f, cfg.GravityArriveAtEnd ? 1f : 0f),
            TrajParams = new Vector4(cfg.TrajWindowStartSec, cfg.TrajWindowInvSpan, trajCount, cfg.AirResistance),
            StartPosAndCurve = new Vector4(cfg.StartPos, cfg.CurveRange),
            EndPosAndOpMap = new Vector4(cfg.EndPos, cfg.OpacityMapEnabled ? 1f : 0f),
            ForceAnglesAndPad = new Vector4(cfg.ForceAnglesDeg * Deg2Rad, 0f),
            ForceRandAnglesAndPad = new Vector4(cfg.ForceRandomAnglesDeg * Deg2Rad, 0f),
            RandPosFlags = new Vector4(cfg.RandomPosEnabled, 0f),
            RandPosSyncSE = new Vector4(cfg.RandomPosSyncSE, 0f),
            RandStartPosRange = new Vector4(cfg.RandomStartPosRange, 0f),
            RandEndPosRange = new Vector4(cfg.RandomEndPosRange, 0f),
            ScaleStartAndFlags = new Vector4(cfg.ScaleStart, cfg.RandomScaleEnabled ? 1f : 0f),
            ScaleEndAndSync = new Vector4(cfg.ScaleEnd, (cfg.RandomScaleSyncSE ? 1f : 0f) + (cfg.RandomScaleSyncXYZ ? 2f : 0f)),
            RandScaleRangeAndOp = new Vector4(cfg.RandomStartScaleRange, cfg.RandomEndScaleRange, cfg.StartOpacity, cfg.EndOpacity),
            RotStartAndOpMid = new Vector4(cfg.RotStartDeg * Deg2Rad, cfg.OpacityMapMid),
            RotEndAndOpEase = new Vector4(cfg.RotEndDeg * Deg2Rad, cfg.OpacityMapEase),
            RandRotFlagsAndOpRand = new Vector4(cfg.RandomRotEnabled, cfg.RandomOpacityEnabled ? 1f : 0f),
            RandRotSyncSE = new Vector4(cfg.RandomRotSyncSE, 0f),
            OpRandAndHsl = new Vector4(cfg.RandomOpacityMin, cfg.RandomOpacityMax, cfg.RandomSatRange, cfg.RandomLumRange),
            RandStartRotRange = new Vector4(cfg.RandomStartRotRangeDeg * Deg2Rad, 0f),
            RandEndRotRange = new Vector4(cfg.RandomEndRotRangeDeg * Deg2Rad, 0f),
        };

        ctx.UpdateSubresource(in cb, _cbBuffer!);

        ctx.IASetInputLayout(_inputLayout);
        ctx.IASetVertexBuffer(0, _meshVb!, Marshal.SizeOf<ParticleMeshVertex>(), 0);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        ctx.VSSetShader(vs);
        ctx.PSSetShader(ps);
        ctx.VSSetConstantBuffer(0, _cbBuffer);
        ctx.PSSetConstantBuffer(0, _cbBuffer);
        ctx.VSSetShaderResource(7, spawnSrv!);
        ctx.VSSetShaderResource(8, trajSrv!);
        ctx.PSSetSampler(0, _sampler);
        ctx.PSSetSampler(4, _detailSampler);
        ctx.PSSetShaderResource(0, inputSrv);
        ctx.PSSetShaderResource(1, renderContext.NormalMapSrv!);
        ctx.PSSetShaderResource(6, renderContext.RoughnessMapSrv!);
    }

    private static void ExtractCameraBasis(D3DRenderContext renderContext, out Vector3 camRight, out Vector3 camDown)
    {
        if (renderContext.HalfScreenWidth > 0f)
        {
            var cam = renderContext.CameraMatrix;
            camRight = new Vector3(cam.M11, cam.M21, cam.M31);
            camDown = new Vector3(cam.M12, cam.M22, cam.M32);
        }
        else
        {
            var vp = renderContext.ViewProjectionMatrix;
            camRight = new Vector3(vp.M11, vp.M21, vp.M31);
            camDown = new Vector3(-vp.M12, -vp.M22, -vp.M32);
        }

        camRight = camRight.LengthSquared() > 1e-6f ? Vector3.Normalize(camRight) : Vector3.UnitX;
        camDown = camDown.LengthSquared() > 1e-6f ? Vector3.Normalize(camDown) : Vector3.UnitY;
    }

    private static void UnbindSrvs(ID3D11DeviceContext ctx)
    {
        ctx.VSSetShaderResource(7, null!);
        ctx.VSSetShaderResource(8, null!);
        ctx.PSSetShaderResource(0, null!);
        ctx.PSSetShaderResource(1, null!);
        ctx.PSSetShaderResource(6, null!);
    }

    public void Dispose()
    {
        _spawnExtractor.Dispose();
        _trajBuffer.Dispose();
        ModelInstanceBuffer.Dispose();
        _vsParticle?.Dispose(); _vsParticle = null;
        _vsOriginal?.Dispose(); _vsOriginal = null;
        _psParticleOpaque?.Dispose(); _psParticleOpaque = null;
        _psParticleOit?.Dispose(); _psParticleOit = null;
        _psParticlePost?.Dispose(); _psParticlePost = null;
        _psParticleShadow?.Dispose(); _psParticleShadow = null;
        _psOrigOpaque?.Dispose(); _psOrigOpaque = null;
        _psOrigSemi?.Dispose(); _psOrigSemi = null;
        _psOrigOit?.Dispose(); _psOrigOit = null;
        _psOrigDepth?.Dispose(); _psOrigDepth = null;
        _inputLayout?.Dispose(); _inputLayout = null;
        _meshVb?.Dispose(); _meshVb = null;
        _cbBuffer?.Dispose(); _cbBuffer = null;
        _sampler?.Dispose(); _sampler = null;
        _detailSampler?.Dispose(); _detailSampler = null;
        _blendAdditive?.Dispose(); _blendAdditive = null;
        _devicePointer = IntPtr.Zero;
        _initialized = false;
    }
}
