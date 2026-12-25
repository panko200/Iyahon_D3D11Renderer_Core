using System;
using System.Numerics;
using System.Runtime.InteropServices;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Lighting;

/// <summary>
/// ハーフ解像度 3D レイマーチング・ボリュメトリックフォグ用シェーダー群。
/// 既存のライティングバッファ (b1, t3) およびシャドウマップ配列 (t2, t4) を直接参照し、
/// 全光源・影マップ・高さ減衰・3Dノイズ・Henyey-Greenstein 位相関数を用いた光筋を計算する。
/// </summary>
internal static class VolumetricFogShaderCode
{
    [StructLayout(LayoutKind.Sequential)]
    public struct CbVolFog
    {
        public Vector4 InvCamRow0;
        public Vector4 InvCamRow1;
        public Vector4 InvCamRow2;
        public Vector4 InvCamRow3;
        public Vector4 ScreenParams;       // x = HalfScreenW, y = HalfScreenH, z = RcpVolW, w = RcpVolH
        public Vector4 FogColorAndDensity; // rgb = linear fog color, w = fogDensity
        public Vector4 FogRangeAndHeight;  // x = fogStart, y = fogEnd, z = heightFogStrength, w = heightFogBaseY
        public Vector4 VolParams;          // x = heightFalloff, y = volumetricIntensity, z = anisotropyG, w = maxDist
        public Vector4 NoiseParams;        // x = noiseStrength, y = noiseScale, z = noiseOffset, w = stepCount
        public Vector4 ScatterParams;      // x = fogScattering, y = hasDomLight, z = bgBlend, w = blurDir (0=H, 1=V)
        public Vector4 DomLightDirAndPad;  // xyz = world direction TO dominant light
        public Vector4 DomLightColorAndPad;// rgb = linear dominant light color

        public void SetInvCamera(in Matrix4x4 invCam)
        {
            InvCamRow0 = new Vector4(invCam.M11, invCam.M12, invCam.M13, invCam.M14);
            InvCamRow1 = new Vector4(invCam.M21, invCam.M22, invCam.M23, invCam.M24);
            InvCamRow2 = new Vector4(invCam.M31, invCam.M32, invCam.M33, invCam.M34);
            InvCamRow3 = new Vector4(invCam.M41, invCam.M42, invCam.M43, invCam.M44);
        }
    }

    public const string HlslCode = @"
cbuffer CbVolFog : register(b0)
{
    float4 InvCamRow0;
    float4 InvCamRow1;
    float4 InvCamRow2;
    float4 InvCamRow3;
    float4 ScreenParams;        // x = HalfScreenW, y = HalfScreenH, z = RcpVolW, w = RcpVolH
    float4 FogColorAndDensity;  // rgb = linear fog color, w = fogDensity
    float4 FogRangeAndHeight;   // x = fogStart, y = fogEnd, z = heightFogStrength, w = heightFogBaseY
    float4 VolParams;           // x = heightFalloff, y = volumetricIntensity, z = anisotropyG, w = maxDist
    float4 NoiseParams;         // x = noiseStrength, y = noiseScale, z = noiseOffset, w = stepCount
    float4 ScatterParams;       // x = fogScattering, y = hasDomLight, z = bgBlend, w = blurDir
    float4 DomLightDirAndPad;
    float4 DomLightColorAndPad;
};

cbuffer CbLgt : register(b1)
{
    int    LightCount;
    int    ShadowEntryCount;
    float  UseSimpleLight;
    float  EnableShadow;

    float  AmbientIntensity;
    float  EnableSoftShadow;
    int    ShadowQuality;
    float  ShadowSoftness;

    float4 AmbientColor;
    float4 CameraWorldPosAndPageSize;
    float4 CameraForwardAndRcpPageSize;

    float  EnablePbr;
    float  IblIntensity;
    float  DefaultRoughness;
    float  ShadowNoiseScale;

    float4 SkyColorAndGroundMix;

    float4 CamBasisX;
    float4 CamBasisY;
    float4 CamBasisZ;
    float4 EnvParams;
};

struct GpuLightData
{
    float4 PositionAndType;
    float4 DirectionAndIntensity;
    float4 ColorAndRange;
    float4 SpotAndAreaParams;
    int4   ShadowMeta;
    float4 AreaRightAndSoftness;
};

struct GpuShadowEntry
{
    float4 LvpRow0;
    float4 LvpRow1;
    float4 LvpRow2;
    float4 LvpRow3;
    float4 AtlasUvRect;
    float4 BiasAndParams;
    float4 ExtraParams;
};

Texture2D                        gDepthTex           : register(t0);
Texture2D                        gVolSrcTex          : register(t1);
Texture2DArray<float>            gShadowArray        : register(t2);
StructuredBuffer<GpuLightData>   gLights             : register(t3);
StructuredBuffer<GpuShadowEntry> gShadows            : register(t4);
SamplerState                     gLinear             : register(s0);
SamplerComparisonState           gShadowCmpSampler   : register(s1);
SamplerState                     gPoint              : register(s2);

struct PSInput { float4 Pos : SV_POSITION; float2 UV : TEXCOORD0; };

static const float PI_VF = 3.14159265;

float VolIGN(float2 p)
{
    float3 m = float3(0.06711056, 0.00583715, 52.9829189);
    return frac(m.z * frac(dot(p, m.xy)));
}

float LinearDistFromDepthVF(float d)
{
    return 5.0 / max(0.505 - d, 1e-6);
}

float Hash31(float3 p)
{
    p = frac(p * 0.1031);
    p += dot(p, p.yzx + 33.33);
    return frac((p.x + p.y) * p.z);
}

float Noise3D(float3 x)
{
    float3 i = floor(x);
    float3 f = frac(x);
    f = f * f * (3.0 - 2.0 * f);

    float n000 = Hash31(i + float3(0, 0, 0));
    float n100 = Hash31(i + float3(1, 0, 0));
    float n010 = Hash31(i + float3(0, 1, 0));
    float n110 = Hash31(i + float3(1, 1, 0));
    float n001 = Hash31(i + float3(0, 0, 1));
    float n101 = Hash31(i + float3(1, 0, 1));
    float n011 = Hash31(i + float3(0, 1, 1));
    float n111 = Hash31(i + float3(1, 1, 1));

    float nx00 = lerp(n000, n100, f.x);
    float nx10 = lerp(n010, n110, f.x);
    float nx01 = lerp(n001, n101, f.x);
    float nx11 = lerp(n011, n111, f.x);
    float nxy0 = lerp(nx00, nx10, f.y);
    float nxy1 = lerp(nx01, nx11, f.y);
    return lerp(nxy0, nxy1, f.z);
}

float Fbm3D(float3 p)
{
    return Noise3D(p) * 0.667 + Noise3D(p * 2.07 + float3(13.1, 7.7, 5.3)) * 0.333;
}

float EvalHG(float cosTheta, float g)
{
    float gc = clamp(g, -0.85, 0.92);
    float g2 = gc * gc;
    float denom = max(1.0 + g2 - 2.0 * gc * cosTheta, 0.015);
    return min((1.0 - g2) / (4.0 * PI_VF * denom * sqrt(denom)) * 4.0, 8.0);
}

float4 TransformVolShadowLvp(float3 worldPos, GpuShadowEntry e)
{
    return worldPos.x * e.LvpRow0
         + worldPos.y * e.LvpRow1
         + worldPos.z * e.LvpRow2
         + e.LvpRow3;
}

float2 VolLocalToPageUV(float2 localUV, float4 uvRect, float rcpPageSize)
{
    float2 pad = float2(
        min(rcpPageSize, uvRect.z * 0.25),
        min(rcpPageSize, uvRect.w * 0.25)
    );
    float2 minUV = uvRect.xy + pad;
    float2 maxUV = uvRect.xy + uvRect.zw - pad;
    float2 pageUV = uvRect.xy + saturate(localUV) * uvRect.zw;
    return clamp(pageUV, minUV, maxUV);
}

int VolCubeFaceIndex(float3 d)
{
    float3 absD = abs(d);
    if (absD.x >= absD.y && absD.x >= absD.z)
        return (d.x >= 0.0) ? 0 : 1;
    if (absD.y >= absD.x && absD.y >= absD.z)
        return (d.y >= 0.0) ? 2 : 3;
    return (d.z >= 0.0) ? 4 : 5;
}

float SampleVolShadowVisibility(int lightIdx, float3 worldPos)
{
    if (EnableShadow < 0.5) return 1.0;

    int startIdx = gLights[lightIdx].ShadowMeta.x;
    int count = gLights[lightIdx].ShadowMeta.y;
    int mode = gLights[lightIdx].ShadowMeta.z;
    if (startIdx < 0 || count <= 0 || startIdx >= ShadowEntryCount) return 1.0;

    float shadowIntensity = gShadows[startIdx].BiasAndParams.z;
    if (shadowIntensity <= 0.0001) return 1.0;

    int entryIdx = startIdx;
    if (mode == 3)
    {
        float viewDist = dot(worldPos - CameraWorldPosAndPageSize.xyz, CameraForwardAndRcpPageSize.xyz);
        int cIdx = count - 1;
        [unroll]
        for (int c = 0; c < 4; c++)
        {
            if (c < count && (startIdx + c) < ShadowEntryCount && viewDist <= gShadows[startIdx + c].ExtraParams.x)
            {
                cIdx = c;
                break;
            }
        }
        entryIdx = startIdx + cIdx;
    }
    else if (mode == 1)
    {
        if (count < 6 || (startIdx + 5) >= ShadowEntryCount) return 1.0;
        float3 d = worldPos - gLights[lightIdx].PositionAndType.xyz;
        entryIdx = startIdx + VolCubeFaceIndex(d);
    }

    if (entryIdx >= ShadowEntryCount) return 1.0;
    GpuShadowEntry e = gShadows[entryIdx];
    if (e.BiasAndParams.w < 0.0) return 1.0;

    float4 sp = TransformVolShadowLvp(worldPos, e);
    if (mode == 3)
    {
        if (abs(sp.w) < 1e-6) return 1.0;
    }
    else
    {
        if (sp.w <= 0.0001) return 1.0;
    }
    sp.xyz /= sp.w;

    float2 uv = float2(sp.x * 0.5 + 0.5, -sp.y * 0.5 + 0.5);
    float depth = sp.z;
    if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0 || depth <= 0.0 || depth >= 1.0)
        return 1.0;

    float rcpPage = CameraForwardAndRcpPageSize.w;
    float2 puv = VolLocalToPageUV(uv, e.AtlasUvRect, rcpPage);
    float bias = clamp(e.BiasAndParams.x * 2.0, 0.00005, 0.004);
    float vis = gShadowArray.SampleCmpLevelZero(gShadowCmpSampler, float3(puv, e.BiasAndParams.w), depth - bias);
    return lerp(1.0 - shadowIntensity, 1.0, vis);
}

float4 PS_VolumetricFog(PSInput input) : SV_Target
{
    float2 uv = input.UV;
    float fogDensity = FogColorAndDensity.w;
    if (fogDensity <= 0.0001)
        return float4(0.0, 0.0, 0.0, 1.0);

    float3 worldOrigin = 1000.0 * InvCamRow2.xyz + InvCamRow3.xyz;
    float3 raySlopeC = float3(
        (uv.x * 2.0 - 1.0) * ScreenParams.x * 0.001,
        (uv.y * 2.0 - 1.0) * ScreenParams.y * 0.001,
        -1.0);
    float raySlopeLen = length(raySlopeC);
    float3 rayDirC = raySlopeC / raySlopeLen;
    float3 worldDir = normalize(
        rayDirC.x * InvCamRow0.xyz +
        rayDirC.y * InvCamRow1.xyz +
        rayDirC.z * InvCamRow2.xyz);

    float dC = gDepthTex.SampleLevel(gPoint, uv, 0).r;
    float maxDist = max(VolParams.w, 100.0);
    float sceneRayDist = (dC >= 0.5049) ? maxDist : min(LinearDistFromDepthVF(dC) * raySlopeLen, maxDist);

    float tStart = max(FogRangeAndHeight.x, 5.0);
    float tEnd = sceneRayDist;
    if (tEnd <= tStart + 0.5)
        return float4(0.0, 0.0, 0.0, 1.0);

    int steps = clamp((int)NoiseParams.w, 8, 64);
    float span = tEnd - tStart;
    float stepSize = span / float(steps);
    float jitter = VolIGN(input.Pos.xy);

    float3 fogColor = FogColorAndDensity.rgb;
    float baseSigma = (fogDensity * 3.2) / max(FogRangeAndHeight.y - FogRangeAndHeight.x, 100.0);
    float heightStrength = saturate(FogRangeAndHeight.z);
    float heightBaseY = FogRangeAndHeight.w;
    float heightFalloff = max(VolParams.x, 30.0);
    float volIntensity = max(VolParams.y, 0.0);
    float anisoG = VolParams.z;
    float noiseStr = saturate(NoiseParams.x);
    float noiseScale = max(NoiseParams.y, 10.0);
    float noiseOff = NoiseParams.z;
    float scatterMul = max(ScatterParams.x, 0.0);

    float3 ambientScatter = fogColor * (0.28 + 0.55 * max(AmbientIntensity, 0.15));
    int activeLights = (UseSimpleLight < 0.5) ? min(LightCount, 16) : 0;

    float3 inScatter = float3(0.0, 0.0, 0.0);
    float transmittance = 1.0;

    [loop]
    for (int s = 0; s < steps; s++)
    {
        float t = tStart + (float(s) + jitter) * stepSize;
        float3 pW = worldOrigin + worldDir * t;

        float aboveBase = max(0.0, heightBaseY - pW.y);
        float hMul = exp(-aboveBase / heightFalloff);
        float localSigma = baseSigma * lerp(1.0, hMul * 1.6, heightStrength);

        if (noiseStr > 0.001)
        {
            float n3 = Fbm3D(pW / noiseScale + float3(noiseOff * 0.01, 0.0, noiseOff * 0.006));
            localSigma *= lerp(1.0, 0.2 + 1.6 * n3, noiseStr);
        }

        if (localSigma <= 1e-7) continue;

        float3 directScatter = float3(0.0, 0.0, 0.0);
        if (activeLights > 0)
        {
            [loop]
            for (int i = 0; i < activeLights; i++)
            {
                float lightType = gLights[i].PositionAndType.w;
                float3 lightPos = gLights[i].PositionAndType.xyz;
                float3 lightDir = gLights[i].DirectionAndIntensity.xyz;
                float  intensity = gLights[i].DirectionAndIntensity.w;
                float3 lightColor = gLights[i].ColorAndRange.xyz;
                float  range = gLights[i].ColorAndRange.w;
                if (intensity <= 0.0001) continue;

                float3 L;
                float atten = 1.0;
                if (lightType < 0.5)
                {
                    L = -normalize(lightDir);
                }
                else if (lightType > 2.5)
                {
                    float3 forward = normalize(lightDir);
                    float3 toP = pW - lightPos;
                    if (dot(toP, forward) <= 0.0) continue;
                    float dist = length(toP);
                    if (dist >= range) continue;
                    L = -toP / max(dist, 0.001);
                    float falloff = saturate(1.0 - dist / max(range, 0.001));
                    float cosInner = gLights[i].SpotAndAreaParams.x;
                    float cosOuter = gLights[i].SpotAndAreaParams.y;
                    float emitCos = saturate(dot(-L, forward));
                    if (emitCos <= cosOuter) continue;
                    float spreadFade = saturate((emitCos - cosOuter) / max(cosInner - cosOuter, 0.001));
                    atten = falloff * falloff * emitCos * spreadFade;
                }
                else
                {
                    float3 toL = lightPos - pW;
                    float dist = length(toL);
                    if (dist >= range) continue;
                    L = toL / max(dist, 0.001);
                    float falloff = saturate(1.0 - dist / max(range, 0.001));
                    atten = falloff * falloff;
                    if (lightType > 1.5)
                    {
                        float cosInner = gLights[i].SpotAndAreaParams.x;
                        float cosOuter = gLights[i].SpotAndAreaParams.y;
                        float spotCos = dot(-L, normalize(lightDir));
                        if (spotCos <= cosOuter) continue;
                        atten *= saturate((spotCos - cosOuter) / max(cosInner - cosOuter, 0.001));
                    }
                }

                if (atten <= 0.0001) continue;
                float vis = SampleVolShadowVisibility(i, pW);
                if (vis <= 0.0001) continue;

                float hg = EvalHG(dot(worldDir, L), anisoG);
                float phase = lerp(1.0, hg, saturate(scatterMul));
                directScatter += lightColor * intensity * atten * vis * phase * fogColor * 1.4;
            }
        }
        else if (scatterMul > 0.001)
        {
            float hg = EvalHG(dot(worldDir, normalize(DomLightDirAndPad.xyz)), anisoG);
            float phase = lerp(1.0, hg, saturate(scatterMul));
            directScatter += DomLightColorAndPad.rgb * 0.45 * phase * fogColor;
        }

        float stepOd = localSigma * stepSize;
        float stepTrans = exp(-stepOd);
        float3 totalStepScatter = ambientScatter + directScatter * volIntensity;
        inScatter += transmittance * totalStepScatter * (1.0 - stepTrans);
        transmittance *= stepTrans;
        if (transmittance < 0.01)
        {
            transmittance = 0.0;
            break;
        }
    }

    return float4(inScatter, transmittance);
}

float4 BilateralVolFogBlur(PSInput input, float2 stepDir)
{
    float dC = gDepthTex.SampleLevel(gPoint, input.UV, 0).r;
    float distC = (dC >= 0.5049) ? 100000.0 : LinearDistFromDepthVF(dC);
    float4 sum = float4(0.0, 0.0, 0.0, 0.0);
    float wSum = 0.0;
    static const float weights[5] = { 0.227027, 0.194594, 0.121621, 0.054054, 0.016216 };

    [unroll]
    for (int i = -4; i <= 4; i++)
    {
        float2 suv = saturate(input.UV + stepDir * float(i));
        float dS = gDepthTex.SampleLevel(gPoint, suv, 0).r;
        float distS = (dS >= 0.5049) ? 100000.0 : LinearDistFromDepthVF(dS);
        float relDiff = abs(distS - distC) / max(distC * 0.08, 25.0);
        float wDepth = exp(-relDiff * relDiff * 4.0);
        float w = weights[abs(i)] * wDepth;
        float4 s = gVolSrcTex.SampleLevel(gLinear, suv, 0);
        sum += s * w;
        wSum += w;
    }

    return sum / max(wSum, 1e-4);
}

float4 PS_VolFogBlurH(PSInput input) : SV_Target
{
    return BilateralVolFogBlur(input, float2(ScreenParams.z, 0.0));
}

float4 PS_VolFogBlurV(PSInput input) : SV_Target
{
    return BilateralVolFogBlur(input, float2(0.0, ScreenParams.w));
}
";
}
