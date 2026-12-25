using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.Effects;

[StructLayout(LayoutKind.Sequential)]
public struct GpuParticleInstance
{
    public Matrix4x4 World;     // 64
    public Matrix4x4 NormalMat; // 64 -> 128
    public Vector4 ColorTint;   // 16 -> 144 (linear RGB, A=alpha)
    public Vector4 HslShift;    // 16 -> 160 bytes (x=hueTurns, y=satDelta, z=lumDelta, w=0)
}

/// <summary>
/// 3Dモデル / D3D図形パーティクル用のインスタンス行列配列を Compute Shader で生成・キャッシュするバッファ。
/// 1フレーム内の Shadow / Opaque / Transmissive / OIT パス間で結果を共有し、CPU ループゼロで数千個の 3D オブジェクトを飛ばせる。
/// </summary>
internal sealed class ParticleInstanceBuffer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Uint4
    {
        public uint X;
        public uint Y;
        public uint Z;
        public uint W;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CbBuildInstances
    {
        public Matrix4x4 BaseLocalMatrix;  // 64
        public Matrix4x4 BaseNormalMatrix; // 64 -> 128
        public Matrix4x4 EmitterWorld;     // 64 -> 192

        public Vector4 CamRightAndPad;     // 208
        public Vector4 CamDownAndPad;      // 224
        public Vector4 CamWorldPosAndPad;  // 240

        public Vector4 SimTimeParams;      // 256 (x=TimeSec, y=Lifetime, z=LifeRandom, w=BurstStagger)
        public Uint4   SimUintParams;      // 272 (x=Seed, y=EmissionMode, z=EmitterShape, w=ParticleCount)
        public Vector4 SimFlags;           // 288 (x=Prewarm, y=OrientationMode, z=AspectRatio, w=VelocityStretch)

        public Vector4 EmitterSizeAndPad;  // 304
        public Vector4 EmitDirAndPad;      // 320
        public Vector4 Kinematics0;        // 336 (x=Speed, y=SpeedRandom, z=SpreadRad, w=Drag)
        public Vector4 GravityAndTurbStr;  // 352
        public Vector4 TurbFreqAndFlutter; // 368 (x=TurbFreq, y=Flutter, z=SizeBase, w=SizeRandom)
        public Vector4 SizeAndSpin;        // 384 (x=SizeStart, y=SizeEnd, z=RotSpeed3DRad, w=Twinkle)
        public Vector4 FadeAndHue;         // 400 (x=FadeIn, y=FadeOut, z=HueVariation, w=0)
        public Vector4 ColorStartLinear;   // 416
        public Vector4 ColorEndLinear;     // 432

        // Phase 11.6 extension fields (16-byte aligned)
        public Vector4 FrameParams;          // 448 (x=Fps, y=CycleTimeFrames, z=TravelTimeFrames, w=ParticleCount)
        public Vector4 ModeFlags2;           // 464 (x=CalculationMode, y=LoopToggle, z=UseForceAngles, w=GravityArriveAtEnd)
        public Vector4 TrajParams;           // 480 (x=TrajWindowStartSec, y=TrajWindowInvSpan, z=TrajFrameCount, w=AirResistance)
        public Vector4 StartPosAndCurve;     // 496 (xyz=StartPos, w=CurveRange)
        public Vector4 EndPosAndOpMap;       // 512 (xyz=EndPos, w=OpacityMapEnabled)
        public Vector4 ForceAnglesAndPad;    // 528 (xyz=ForceAnglesRad, w=0)
        public Vector4 ForceRandAnglesAndPad;// 544 (xyz=ForceRandomAnglesRad, w=0)
        public Vector4 RandPosFlags;         // 560 (xyz=RandomPosEnabled, w=0)
        public Vector4 RandPosSyncSE;        // 576 (xyz=RandomPosSyncSE, w=0)
        public Vector4 RandStartPosRange;    // 592 (xyz=RandomStartPosRange, w=0)
        public Vector4 RandEndPosRange;      // 608 (xyz=RandomEndPosRange, w=0)
        public Vector4 ScaleStartAndFlags;   // 624 (xyz=ScaleStart, w=RandomScaleEnabled)
        public Vector4 ScaleEndAndSync;      // 640 (xyz=ScaleEnd, w=SyncBits: 1=SyncSE, 2=SyncXYZ)
        public Vector4 RandScaleRangeAndOp;  // 656 (x=RandStartScale, y=RandEndScale, z=StartOpacity, w=EndOpacity)
        public Vector4 RotStartAndOpMid;     // 672 (xyz=RotStartRad, w=OpacityMapMid)
        public Vector4 RotEndAndOpEase;      // 688 (xyz=RotEndRad, w=OpacityMapEase)
        public Vector4 RandRotFlagsAndOpRand;// 704 (xyz=RandomRotEnabled, w=RandomOpacityEnabled)
        public Vector4 RandRotSyncSE;        // 720 (xyz=RandomRotSyncSE, w=0)
        public Vector4 OpRandAndHsl;         // 736 (x=RandomOpMin, y=RandomOpMax, z=RandomSatRange, w=RandomLumRange)
        public Vector4 RandStartRotRange;    // 752 (xyz=RandomStartRotRangeRad, w=0)
        public Vector4 RandEndRotRange;      // 768 (xyz=RandomEndRotRangeRad, w=0)
    }

    // All HLSL comments MUST be strictly ASCII.
    private const string ComputeShaderSource = @"
cbuffer CbBuildInstances : register(b0)
{
    row_major float4x4 BaseLocalMatrix;
    row_major float4x4 BaseNormalMatrix;
    row_major float4x4 EmitterWorld;

    float4 CamRightAndPad;
    float4 CamDownAndPad;
    float4 CamWorldPosAndPad;

    float4 SimTimeParams;
    uint4  SimUintParams;
    float4 SimFlags;

    float4 EmitterSizeAndPad;
    float4 EmitDirAndPad;
    float4 Kinematics0;
    float4 GravityAndTurbStr;
    float4 TurbFreqAndFlutter;
    float4 SizeAndSpin;
    float4 FadeAndHue;
    float4 ColorStartLinear;
    float4 ColorEndLinear;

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

struct GpuParticleInstance
{
    row_major float4x4 World;
    row_major float4x4 NormalMat;
    float4 ColorTint;
    float4 HslShift;
};

StructuredBuffer<GpuTrajectoryFrame> gTrajectory : register(t8);
RWStructuredBuffer<GpuParticleInstance> gInstances : register(u0);

static const float TAU_I = 6.2831853;

uint HashI(uint x)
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
    uint h = HashI(id * 0x9E3779B9u ^ seed * 0x85EBCA6Bu ^ salt * 0xC2B2AE35u);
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
    s = saturate(s + satDelta);
    l = saturate(l + lumDelta);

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

float4x4 MakeEulerMatrix(float3 r)
{
    float cx = cos(r.x), sx = sin(r.x);
    float cy = cos(r.y), sy = sin(r.y);
    float cz = cos(r.z), sz = sin(r.z);

    float4x4 rx = float4x4(
        1.0, 0.0, 0.0, 0.0,
        0.0,  cx,  sx, 0.0,
        0.0, -sx,  cx, 0.0,
        0.0, 0.0, 0.0, 1.0);
    float4x4 ry = float4x4(
         cy, 0.0, -sy, 0.0,
        0.0, 1.0, 0.0, 0.0,
         sy, 0.0,  cy, 0.0,
        0.0, 0.0, 0.0, 1.0);
    float4x4 rz = float4x4(
         cz,  sz, 0.0, 0.0,
        -sz,  cz, 0.0, 0.0,
        0.0, 0.0, 1.0, 0.0,
        0.0, 0.0, 0.0, 1.0);
    return mul(mul(rx, ry), rz);
}

[numthreads(64, 1, 1)]
void CS_BuildParticleInstances(uint3 tid : SV_DispatchThreadID)
{
    uint id = tid.x;
    if (id >= SimUintParams.w)
        return;

    GpuParticleInstance inst;
    inst.World = float4x4(
        1.0, 0.0, 0.0, 0.0,
        0.0, 1.0, 0.0, 0.0,
        0.0, 0.0, 1.0, 0.0,
        0.0, 0.0, 0.0, 1.0);
    inst.NormalMat = inst.World;
    inst.ColorTint = float4(0.0, 0.0, 0.0, 0.0);
    inst.HslShift = float4(0.0, 0.0, 0.0, 0.0);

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
            {
                gInstances[id] = inst;
                return;
            }
            age = relF / fps;
        }
        else
        {
            float ageF = (timeF + 1e-3) - tStartF;
            if (ageF < 0.0 || ageF >= lifeF)
            {
                gInstances[id] = inst;
                return;
            }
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
            {
                gInstances[id] = inst;
                return;
            }
        }
        else
        {
            float phase = Hash01(id, seed, 2u) * life;
            float tEff = (SimFlags.x > 0.5) ? (SimTimeParams.x + phase) : (SimTimeParams.x - phase);
            if (tEff < 0.0)
            {
                gInstances[id] = inst;
                return;
            }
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

    float3 halfEmit = EmitterSizeAndPad.xyz * 0.5;
    float3 localSpawn = float3(0.0, 0.0, 0.0);
    uint eShape = SimUintParams.z;
    if (eShape == 0u)
    {
        localSpawn = float3((u1 * 2.0 - 1.0) * halfEmit.x, (u2 * 2.0 - 1.0) * halfEmit.y, (u3 * 2.0 - 1.0) * halfEmit.z);
    }
    else if (eShape == 1u || eShape == 2u)
    {
        float z = u1 * 2.0 - 1.0;
        float phi = u2 * TAU_I;
        float rSin = sqrt(max(0.0, 1.0 - z * z));
        float rad = (eShape == 2u) ? 1.0 : pow(u3, 1.0 / 3.0);
        localSpawn = float3(rSin * cos(phi) * rad * halfEmit.x, z * rad * halfEmit.y, rSin * sin(phi) * rad * halfEmit.z);
    }
    else if (eShape == 3u)
    {
        float ang = u1 * TAU_I;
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
        localSpawn = float3((u1 * 2.0 - 1.0) * halfEmit.x, (u2 * 2.0 - 1.0) * halfEmit.y, (u3 * 2.0 - 1.0) * halfEmit.z);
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

        float3 p0 = mul(float4(localSpawn + startPos + startOff, 1.0), EmitterWorld).xyz;
        float3 p1 = mul(float4(localSpawn + endPos + endOff, 1.0), EmitterWorld).xyz;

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
            emitAxis = EmitDirAndPad.xyz;
            emitAxis = (dot(emitAxis, emitAxis) > 1e-6) ? normalize(emitAxis) : float3(0.0, -1.0, 0.0);
        }

        float3 refUp = (abs(emitAxis.y) < 0.9) ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
        float3 tan1 = normalize(cross(refUp, emitAxis));
        float3 tan2 = cross(emitAxis, tan1);

        float maxCone = Kinematics0.z;
        float cosTheta = 1.0 - u4 * (1.0 - cos(maxCone));
        float sinTheta = sqrt(max(0.0, 1.0 - cosTheta * cosTheta));
        float phiCone = u5 * TAU_I;
        float3 localDir = emitAxis * cosTheta + (tan1 * cos(phiCone) + tan2 * sin(phiCone)) * sinTheta;

        float spd = max(0.0, forceSpd * (1.0 + (u6 * 2.0 - 1.0) * Kinematics0.y));
        float3 p0 = mul(float4(localSpawn + startPos + startOff, 1.0), EmitterWorld).xyz;
        float3 v0 = mul(float4(localDir * spd, 0.0), EmitterWorld).xyz;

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
    float phX = Hash01(id, seed, 20u + saltBase) * TAU_I;
    float phY = Hash01(id, seed, 21u + saltBase) * TAU_I;
    float phZ = Hash01(id, seed, 22u + saltBase) * TAU_I;
    float w = max(0.05, TurbFreqAndFlutter.x * TAU_I);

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
    float3 scaleMul3 = max(float3(0.005, 0.005, 0.005), pSize3 * 0.01);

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
        float fadeIn = (FadeAndHue.x > 1e-4) ? saturate(lifeT / FadeAndHue.x) : 1.0;
        float fadeOut = (FadeAndHue.y > 1e-4) ? saturate((1.0 - lifeT) / FadeAndHue.y) : 1.0;
        opCurve = saturate(baseOp * fadeIn * fadeOut);
    }
    if (RandRotFlagsAndOpRand.w > 0.5)
    {
        float minO = min(OpRandAndHsl.x, OpRandAndHsl.y);
        float maxO = max(OpRandAndHsl.x, OpRandAndHsl.y);
        opCurve *= lerp(minO, maxO, Hash01(id, seed, 43u + saltBase));
    }
    float twinkle = 1.0 - SizeAndSpin.w * (0.5 - 0.5 * sin(age * 9.0 + phX * 3.0));

    float4 pCol = lerp(ColorStartLinear, ColorEndLinear, lifeT);
    float3 hslShift = float3(0.0, 0.0, 0.0);
    if (FadeAndHue.z > 1e-4 || OpRandAndHsl.z > 1e-4 || OpRandAndHsl.w > 1e-4)
    {
        hslShift.x = (FadeAndHue.z > 1e-4) ? (Hash01(id, seed, 40u + saltBase) * 2.0 - 1.0) * FadeAndHue.z : 0.0;
        hslShift.y = (OpRandAndHsl.z > 1e-4) ? (Hash01(id, seed, 41u + saltBase) * 2.0 - 1.0) * OpRandAndHsl.z : 0.0;
        hslShift.z = (OpRandAndHsl.w > 1e-4) ? (Hash01(id, seed, 42u + saltBase) * 2.0 - 1.0) * OpRandAndHsl.w : 0.0;
    }
    pCol.a = saturate(pCol.a * opCurve * twinkle);
    if (pCol.a <= 0.002)
    {
        gInstances[id] = inst;
        return;
    }

    float3 rStartOff = float3(
        (RandRotFlagsAndOpRand.x > 0.5) ? (Hash01(id, seed, 53u + saltBase) - 0.5) * RandStartRotRange.x : 0.0,
        (RandRotFlagsAndOpRand.y > 0.5) ? (Hash01(id, seed, 54u + saltBase) - 0.5) * RandStartRotRange.y : 0.0,
        (RandRotFlagsAndOpRand.z > 0.5) ? (Hash01(id, seed, 55u + saltBase) - 0.5) * RandStartRotRange.z : 0.0);
    float3 rEndOff = float3(
        (RandRotFlagsAndOpRand.x > 0.5) ? ((RandRotSyncSE.x > 0.5 ? rStartOff.x : 0.0) + (Hash01(id, seed, 56u + saltBase) - 0.5) * RandEndRotRange.x) : 0.0,
        (RandRotFlagsAndOpRand.y > 0.5) ? ((RandRotSyncSE.y > 0.5 ? rStartOff.y : 0.0) + (Hash01(id, seed, 57u + saltBase) - 0.5) * RandEndRotRange.y) : 0.0,
        (RandRotFlagsAndOpRand.z > 0.5) ? ((RandRotSyncSE.z > 0.5 ? rStartOff.z : 0.0) + (Hash01(id, seed, 58u + saltBase) - 0.5) * RandEndRotRange.z) : 0.0);
    float3 rot3 = lerp(rotStartRad + rStartOff, rotEndRad + rEndOff, lifeT);
    if (abs(SizeAndSpin.z) > 1e-4)
    {
        rot3.x += (Hash01(id, seed, 50u + saltBase) * 2.0 - 1.0) * SizeAndSpin.z * age + phX;
        rot3.y += (Hash01(id, seed, 51u + saltBase) * 2.0 - 1.0) * SizeAndSpin.z * age + phY;
        rot3.z += (Hash01(id, seed, 52u + saltBase) * 2.0 - 1.0) * SizeAndSpin.z * age + phZ;
    }

    float3 camRight = CamRightAndPad.xyz;
    float3 camDown  = CamDownAndPad.xyz;
    float3 effScale = scaleMul3;
    float4x4 orientRot;

    int orientMode = (int)(SimFlags.y + 0.5);
    if (orientMode == 0)
    {
        float cR = cos(rot3.z), sR = sin(rot3.z);
        float3 ax = normalize(camRight * cR + camDown * sR);
        float3 ay = normalize(-camRight * sR + camDown * cR);
        float3 az = normalize(cross(ax, ay));
        orientRot = float4x4(
            ax.x, ax.y, ax.z, 0.0,
            ay.x, ay.y, ay.z, 0.0,
            az.x, az.y, az.z, 0.0,
            0.0,  0.0,  0.0,  1.0);
    }
    else if (orientMode == 3)
    {
        float3 toCamXZ = float3(CamWorldPosAndPad.x - pos.x, 0.0, CamWorldPosAndPad.z - pos.z);
        float3 az = (dot(toCamXZ, toCamXZ) > 1e-6) ? normalize(toCamXZ) : float3(0.0, 0.0, 1.0);
        float3 ay = float3(0.0, 1.0, 0.0);
        float3 ax = cross(ay, az);
        ax = (dot(ax, ax) > 1e-6) ? normalize(ax) : float3(1.0, 0.0, 0.0);
        az = normalize(cross(ax, ay));
        float4x4 yBasis = float4x4(
            ax.x, ax.y, ax.z, 0.0,
            ay.x, ay.y, ay.z, 0.0,
            az.x, az.y, az.z, 0.0,
            0.0,  0.0,  0.0,  1.0);
        float4x4 localRoll = MakeEulerMatrix(float3(rot3.x, 0.0, rot3.z));
        orientRot = mul(localRoll, yBasis);
    }
    else if (orientMode == 1)
    {
        float speedMag = length(vel);
        float3 viewDir = normalize(CamWorldPosAndPad.xyz - pos);
        float3 ay = (speedMag > 1e-3) ? (vel / speedMag) : camDown;
        float3 ax = cross(ay, viewDir);
        ax = (dot(ax, ax) < 1e-6) ? camRight : normalize(ax);
        float3 az = normalize(cross(ax, ay));
        float stretch = 1.0 + clamp(speedMag * 0.0025 * max(0.0, SimFlags.w), 0.0, 12.0);
        effScale.y *= stretch;
        orientRot = float4x4(
            ax.x, ax.y, ax.z, 0.0,
            ay.x, ay.y, ay.z, 0.0,
            az.x, az.y, az.z, 0.0,
            0.0,  0.0,  0.0,  1.0);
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
        float3 az = normalize(cross(ax, ay));
        float stretch = 1.0 + clamp(mag2 * 0.0025 * max(0.0, SimFlags.w), 0.0, 12.0);
        effScale.y *= stretch;
        orientRot = float4x4(
            ax.x, ax.y, ax.z, 0.0,
            ay.x, ay.y, ay.z, 0.0,
            az.x, az.y, az.z, 0.0,
            0.0,  0.0,  0.0,  1.0);
    }
    else
    {
        float4x4 rEuler = MakeEulerMatrix(rot3);
        float4x4 rEmit = EmitterWorld;
        rEmit._41 = 0.0; rEmit._42 = 0.0; rEmit._43 = 0.0; rEmit._44 = 1.0;
        rEmit._14 = 0.0; rEmit._24 = 0.0; rEmit._34 = 0.0;
        orientRot = mul(rEuler, rEmit);
    }

    float4x4 scaleMat = float4x4(
        effScale.x, 0.0, 0.0, 0.0,
        0.0, effScale.y, 0.0, 0.0,
        0.0, 0.0, effScale.z, 0.0,
        0.0, 0.0, 0.0, 1.0);
    float4x4 invScaleForNorm = float4x4(
        1.0 / max(0.005, effScale.x), 0.0, 0.0, 0.0,
        0.0, 1.0 / max(0.005, effScale.y), 0.0, 0.0,
        0.0, 0.0, 1.0 / max(0.005, effScale.z), 0.0,
        0.0, 0.0, 0.0, 1.0);

    float4x4 transPos = float4x4(
        1.0, 0.0, 0.0, 0.0,
        0.0, 1.0, 0.0, 0.0,
        0.0, 0.0, 1.0, 0.0,
        pos.x, pos.y, pos.z, 1.0);

    inst.World = mul(mul(BaseLocalMatrix, scaleMat), mul(orientRot, transPos));
    inst.NormalMat = mul(mul(BaseNormalMatrix, invScaleForNorm), orientRot);
    inst.ColorTint = pCol;
    inst.HslShift = float4(hslShift, 0.0);
    gInstances[id] = inst;
}
";

    private sealed class ModelSlot : IDisposable
    {
        public ID3D11Buffer? Buffer;
        public ID3D11UnorderedAccessView? Uav;
        public ID3D11ShaderResourceView? Srv;
        public int Capacity;
        public long LastFrameSeq = -1;
        public int LastCount = -1;
        public int LastHash;

        public void Dispose()
        {
            Srv?.Dispose(); Srv = null;
            Uav?.Dispose(); Uav = null;
            Buffer?.Dispose(); Buffer = null;
            Capacity = 0;
            LastFrameSeq = -1;
            LastCount = -1;
            LastHash = 0;
        }
    }

    private IntPtr _devicePtr;
    private ID3D11ComputeShader? _cs;
    private ID3D11Buffer? _cb;
    private readonly ParticleTrajectoryGpuBuffer _trajBuffer = new();
    private readonly Dictionary<int, ModelSlot> _slots = new();

    public ID3D11ShaderResourceView? EnsureAndBuild(
        ID3D11Device device,
        ID3D11DeviceContext ctx,
        int modelIndex,
        long frameSeq,
        in ParticleSimulationConfig cfg,
        in Matrix4x4 baseLocal,
        in Matrix4x4 baseNormal,
        in Matrix4x4 emitterWorld,
        in Vector3 camRight,
        in Vector3 camDown,
        in Vector3 camWorldPos)
    {
        int count = Math.Clamp(cfg.ParticleCount, 1, 50000);
        EnsurePipeline(device);
        if (_cs == null || _cb == null)
            return null;

        if (!_slots.TryGetValue(modelIndex, out var slot))
        {
            slot = new ModelSlot();
            _slots[modelIndex] = slot;
        }

        EnsureSlotCapacity(device, slot, count);
        if (slot.Srv == null || slot.Uav == null)
            return null;

        int hash = ComputeQuickHash(in cfg, in baseLocal, in emitterWorld, in camRight, in camDown);
        if (frameSeq > 0 && slot.LastFrameSeq == frameSeq && slot.LastCount == count && slot.LastHash == hash)
            return slot.Srv;

        const float Deg2Rad = MathF.PI / 180f;
        int trajCount = cfg.TrajectoryFrames != null ? Math.Min(cfg.TrajectoryFrames.Length, ParticleTrajectoryGpuBuffer.MaxTrajectorySamples) : 0;
        var trajSrv = _trajBuffer.GetOrUploadSrv(device, ctx, cfg.TrajectoryFrames, cfg.TrajectoryHash);

        var cb = new CbBuildInstances
        {
            BaseLocalMatrix = baseLocal,
            BaseNormalMatrix = baseNormal,
            EmitterWorld = emitterWorld,
            CamRightAndPad = new Vector4(camRight, 0f),
            CamDownAndPad = new Vector4(camDown, 0f),
            CamWorldPosAndPad = new Vector4(camWorldPos, 0f),
            SimTimeParams = new Vector4(cfg.TimeSec, MathF.Max(0.05f, cfg.Lifetime), cfg.LifeRandom, cfg.BurstStaggerSec),
            SimUintParams = new Uint4 { X = cfg.Seed, Y = (uint)cfg.EmissionMode, Z = (uint)cfg.EmitterShape, W = (uint)count },
            SimFlags = new Vector4(cfg.Prewarm ? 1f : 0f, (float)(int)cfg.OrientationMode, MathF.Max(0.05f, cfg.AspectRatio), cfg.VelocityStretch),
            EmitterSizeAndPad = new Vector4(cfg.EmitterSize, 0f),
            EmitDirAndPad = new Vector4(cfg.EmitDirection, 0f),
            Kinematics0 = new Vector4(cfg.Speed, cfg.SpeedRandom, Math.Clamp(cfg.SpreadAngleDeg, 0f, 180f) * Deg2Rad, cfg.Drag),
            GravityAndTurbStr = new Vector4(cfg.Gravity, cfg.TurbulenceStrength),
            TurbFreqAndFlutter = new Vector4(cfg.TurbulenceFreq, cfg.FlutterStrength, cfg.SizeBase, cfg.SizeRandom),
            SizeAndSpin = new Vector4(cfg.SizeStartMul, cfg.SizeEndMul, cfg.RotationSpeed3DDeg * Deg2Rad, cfg.TwinkleStrength),
            FadeAndHue = new Vector4(cfg.FadeInFrac, cfg.FadeOutFrac, cfg.HueVariation, 0f),
            ColorStartLinear = cfg.ColorStartLinear,
            ColorEndLinear = cfg.ColorEndLinear,

            FrameParams = new Vector4(MathF.Max(1f, cfg.Fps), cfg.CycleTimeFrames, cfg.TravelTimeFrames, count),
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

        ctx.UpdateSubresource(in cb, _cb);
        ctx.CSSetShader(_cs);
        ctx.CSSetConstantBuffer(0, _cb);
        ctx.CSSetShaderResource(8, trajSrv!);
        ctx.CSSetUnorderedAccessView(0, slot.Uav);
        ctx.Dispatch((count + 63) / 64, 1, 1);

        ctx.CSSetUnorderedAccessView(0, null!);
        ctx.CSSetShaderResource(8, null!);
        ctx.CSSetConstantBuffer(0, null!);
        ctx.CSSetShader(null);

        slot.LastFrameSeq = frameSeq;
        slot.LastCount = count;
        slot.LastHash = hash;
        return slot.Srv;
    }

    private static int ComputeQuickHash(
        in ParticleSimulationConfig cfg,
        in Matrix4x4 baseLocal,
        in Matrix4x4 emitterWorld,
        in Vector3 camRight,
        in Vector3 camDown)
    {
        var hc = new HashCode();
        hc.Add(cfg.TimeSec);
        hc.Add(cfg.Seed);
        hc.Add(cfg.SizeBase);
        hc.Add(cfg.OrientationMode);
        hc.Add(cfg.CalculationMode);
        hc.Add(cfg.EmissionMode);
        hc.Add(cfg.TrajectoryHash);
        hc.Add(cfg.Gravity);
        hc.Add(cfg.TurbulenceStrength);
        hc.Add(cfg.TurbulenceFreq);
        hc.Add(cfg.StartPos);
        hc.Add(cfg.EndPos);
        hc.Add(cfg.ScaleStart);
        hc.Add(cfg.ScaleEnd);
        hc.Add(cfg.RotStartDeg);
        hc.Add(cfg.RotEndDeg);
        hc.Add(cfg.AirResistance);
        hc.Add(cfg.CurveRange);
        hc.Add(cfg.OpacityMapEnabled);
        hc.Add(cfg.ForceAnglesDeg);
        hc.Add(cfg.LoopToggle);
        hc.Add(cfg.CycleTimeFrames);
        hc.Add(cfg.TravelTimeFrames);
        hc.Add(cfg.StartOpacity);
        hc.Add(cfg.EndOpacity);
        hc.Add(cfg.HueVariation);
        hc.Add(cfg.RandomSatRange);
        hc.Add(cfg.RandomLumRange);
        hc.Add(baseLocal.M11);
        hc.Add(baseLocal.M22);
        hc.Add(emitterWorld.M41);
        hc.Add(emitterWorld.M42);
        hc.Add(emitterWorld.M43);
        hc.Add(camRight.X);
        hc.Add(camDown.Y);
        return hc.ToHashCode();
    }

    private void EnsurePipeline(ID3D11Device device)
    {
        if (_devicePtr == device.NativePointer && _cs != null)
            return;

        Dispose();
        _devicePtr = device.NativePointer;

        var csBytes = ShaderBytecodeCache.GetOrCompile(
            "Particle_CS_BuildInstances", ComputeShaderSource, "CS_BuildParticleInstances", "cs_5_0", "particle_inst");
        if (csBytes != null)
            _cs = device.CreateComputeShader(csBytes);

        _cb = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<CbBuildInstances>(), BindFlags.ConstantBuffer));
    }

    private static void EnsureSlotCapacity(ID3D11Device device, ModelSlot slot, int required)
    {
        if (slot.Buffer != null && slot.Capacity >= required)
            return;

        slot.Dispose();
        int cap = Math.Max(required, 256);
        int stride = Marshal.SizeOf<GpuParticleInstance>();

        slot.Buffer = device.CreateBuffer(new BufferDescription(
            stride * cap,
            BindFlags.ShaderResource | BindFlags.UnorderedAccess,
            ResourceUsage.Default,
            CpuAccessFlags.None,
            ResourceOptionFlags.BufferStructured,
            stride));
        slot.Uav = device.CreateUnorderedAccessView(slot.Buffer, new UnorderedAccessViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = UnorderedAccessViewDimension.Buffer,
            Buffer = new BufferUnorderedAccessView { FirstElement = 0, NumElements = cap },
        });
        slot.Srv = device.CreateShaderResourceView(slot.Buffer, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = ShaderResourceViewDimension.Buffer,
            Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = cap },
        });
        slot.Capacity = cap;
    }

    public void Dispose()
    {
        _trajBuffer.Dispose();
        foreach (var s in _slots.Values)
            s.Dispose();
        _slots.Clear();
        _cs?.Dispose(); _cs = null;
        _cb?.Dispose(); _cb = null;
        _devicePtr = IntPtr.Zero;
    }
}
