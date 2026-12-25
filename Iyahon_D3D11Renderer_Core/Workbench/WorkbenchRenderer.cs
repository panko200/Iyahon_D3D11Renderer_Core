using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Iyahon_D3D11Renderer_Core.Lighting;
using Iyahon_D3D11Renderer_Core.Model3D;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Workbench;

/// <summary>
/// Blender Workbench renderer support:
/// - Per-object CbWorkbench constant buffer (PS b2) + optional custom MatCap texture (PS t11 / s5)
/// - Fast single-pass screen/world Cavity + Object-ID/Depth Silhouette Outline + Solid background composite
/// </summary>
internal sealed class WorkbenchRenderer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct CbWbPost
    {
        public Vector4 SizeParams;    // x=Width, y=Height, z=RcpWidth, w=RcpHeight
        public Vector4 HalfScreen;    // x=HalfScreenW, y=HalfScreenH, z=OutlineThickness, w=EnableOutline
        public Vector4 CavityParams;  // x=EnableCavity, y=CavityType, z=CavityRidge, w=CavityValley
        public Vector4 OutlineColor;  // rgb=OutlineColorLinear, w=IsSolidBg
        public Vector4 BgColor;       // rgb=BackgroundColorLinear, w=UseJfaOutline
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CbWbJfa
    {
        public int Width;
        public int Height;
        public int StepSize;
        public int _pad0;
    }

    private const string JfaShaderSource = @"
cbuffer CbWbJfa : register(b0)
{
    int Width;
    int Height;
    int StepSize;
    int _pad0;
};

Texture2D<float4> gDepth    : register(t0);
Texture2D<float4> gSpecMeta : register(t1);
Texture2D<float4> gJfaSrc   : register(t2);

RWTexture2D<float4> uJfaDst : register(u0);

float LinearDistFromDepthJfa(float d)
{
    return 5.0 / max(0.505 - d, 1e-6);
}

bool IsBackgroundDepthJfa(float d)
{
    return d >= 0.5049;
}

float DecodeObjIdJfa(float4 specMeta)
{
    if (specMeta.a < 0.5) return 0.0;
    return floor(specMeta.r * 255.0 + 0.5) + floor(specMeta.g * 255.0 + 0.5) * 256.0;
}

[numthreads(8, 8, 1)]
void CS_WbEdgeSeed(uint3 dtid : SV_DispatchThreadID)
{
    int x = int(dtid.x);
    int y = int(dtid.y);
    if (x >= Width || y >= Height) return;

    int2 px = int2(x, y);
    float dC = gDepth.Load(int3(px, 0)).r;
    float idC = DecodeObjIdJfa(gSpecMeta.Load(int3(px, 0)));
    bool covC = (idC > 0.5) || (!IsBackgroundDepthJfa(dC));
    if (!covC)
    {
        uJfaDst[px] = float4(-1.0, -1.0, 1e9, 0.0);
        return;
    }

    float zC = IsBackgroundDepthJfa(dC) ? 100000.0 : LinearDistFromDepthJfa(dC);
    float zContourTol = max(45.0, zC * 0.05);
    bool isEdge = false;

    static const int2 offs[4] = {
        int2( 1,  0), int2(-1,  0),
        int2( 0,  1), int2( 0, -1)
    };

    [unroll]
    for (int i = 0; i < 4; i++)
    {
        int2 np = px + offs[i];
        if (np.x < 0 || np.y < 0 || np.x >= Width || np.y >= Height)
        {
            isEdge = true;
            break;
        }
        float dN = gDepth.Load(int3(np, 0)).r;
        float idN = DecodeObjIdJfa(gSpecMeta.Load(int3(np, 0)));
        bool covN = (idN > 0.5) || (!IsBackgroundDepthJfa(dN));
        if (!covN)
        {
            isEdge = true;
            break;
        }
        float zN = IsBackgroundDepthJfa(dN) ? 100000.0 : LinearDistFromDepthJfa(dN);
        if (abs(idN - idC) > 0.5 && zC <= zN + 8.0)
        {
            isEdge = true;
            break;
        }
        if ((zN - zC) > zContourTol)
        {
            isEdge = true;
            break;
        }
    }

    if (isEdge)
        uJfaDst[px] = float4(float(x), float(y), zC, idC);
    else
        uJfaDst[px] = float4(-1.0, -1.0, 1e9, 0.0);
}

[numthreads(8, 8, 1)]
void CS_WbEdgeJfa(uint3 dtid : SV_DispatchThreadID)
{
    int x = int(dtid.x);
    int y = int(dtid.y);
    if (x >= Width || y >= Height) return;

    int2 px = int2(x, y);
    float2 p = float2(float(x), float(y));
    float4 best = gJfaSrc.Load(int3(px, 0));
    float bestDistSq = 1e30;
    if (best.x >= 0.0)
    {
        float2 d0 = p - best.xy;
        bestDistSq = dot(d0, d0);
    }

    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            if (dx == 0 && dy == 0) continue;
            int2 q = px + int2(dx, dy) * StepSize;
            if (q.x < 0 || q.y < 0 || q.x >= Width || q.y >= Height) continue;

            float4 cand = gJfaSrc.Load(int3(q, 0));
            if (cand.x < 0.0) continue;

            float2 diff = p - cand.xy;
            float dSq = dot(diff, diff);
            if (dSq + 1e-4 < bestDistSq || (abs(dSq - bestDistSq) <= 1e-4 && cand.z < best.z))
            {
                best = cand;
                bestDistSq = dSq;
            }
        }
    }

    uJfaDst[px] = best;
}
";

    private const string PostShaderSource = @"
cbuffer CbWbPost : register(b0)
{
    float4 SizeParams;
    float4 HalfScreen;
    float4 CavityParams;
    float4 OutlineColor;
    float4 BgColor;
};

Texture2D    gHdrScene    : register(t0);
Texture2D    gDepth       : register(t1);
Texture2D    gNormalRough : register(t2);
Texture2D    gSpecMeta    : register(t3);
Texture2D    gJfaResult   : register(t4);
SamplerState gLinear      : register(s0);
SamplerState gPoint       : register(s1);

struct VSInput { float3 Pos : POSITION; float2 UV : TEXCOORD0; };
struct PSInput { float4 Pos : SV_POSITION; float2 UV : TEXCOORD0; };

PSInput VS_WbPost(VSInput input)
{
    PSInput o;
    o.Pos = float4(input.Pos.xy, 0.5, 1.0);
    o.UV = input.UV;
    return o;
}

float LinearDistFromDepth(float d)
{
    return 5.0 / max(0.505 - d, 1e-6);
}

bool IsBackgroundDepth(float d)
{
    return d >= 0.5049;
}

float3 ReconstructCamPos(float2 uv, float d)
{
    float dist = LinearDistFromDepth(d);
    float w = dist * 0.001;
    return float3(
        (uv.x * 2.0 - 1.0) * HalfScreen.x * w,
        (uv.y * 2.0 - 1.0) * HalfScreen.y * w,
        1000.0 - dist
    );
}

float DecodeObjId(float4 specMeta)
{
    if (specMeta.a < 0.5) return 0.0;
    return floor(specMeta.r * 255.0 + 0.5) + floor(specMeta.g * 255.0 + 0.5) * 256.0;
}

float2 VogelDiskSample(int idx, int total, float phi)
{
    float golden = 2.39996323;
    float r = sqrt((float(idx) + 0.5) / float(total));
    float theta = float(idx) * golden + phi;
    float s, c;
    sincos(theta, s, c);
    return float2(r * c, r * s);
}

float4 PS_WbPost(PSInput input) : SV_Target
{
    float2 uv = input.UV;
    float2 texel = SizeParams.zw;

    float4 hdr = gHdrScene.SampleLevel(gPoint, uv, 0);
    float dC = gDepth.SampleLevel(gPoint, uv, 0).r;
    float3 nC = gNormalRough.SampleLevel(gPoint, uv, 0).xyz;
    float4 metaC = gSpecMeta.SampleLevel(gPoint, uv, 0);
    float idC = DecodeObjId(metaC);
    bool covC = (idC > 0.5) || (!IsBackgroundDepth(dC)) || (hdr.a > 0.02);
    float zC = IsBackgroundDepth(dC) ? 100000.0 : LinearDistFromDepth(dC);

    float outAlpha = saturate(hdr.a);
    float3 outRgb = max(hdr.rgb, 0.0);

    // 1. Cavity (Screen curvature ridge/valley + World crevice AO)
    if (CavityParams.x > 0.5 && covC && outAlpha > 1e-4 && dot(nC, nC) > 1e-4)
    {
        nC = normalize(nC);
        float3 posC = ReconstructCamPos(uv, dC);
        float cavType = CavityParams.y;
        float ridgeSum = 0.0;
        float valleySum = 0.0;

        // Screen-space curvature (Both=0 or Screen=1)
        if (cavType < 1.5)
        {
            float2 dU = float2(1.25 * texel.x, 0.0);
            float2 dV = float2(0.0, 1.25 * texel.y);

            float dL = gDepth.SampleLevel(gPoint, uv - dU, 0).r;
            float dR = gDepth.SampleLevel(gPoint, uv + dU, 0).r;
            float dUp = gDepth.SampleLevel(gPoint, uv - dV, 0).r;
            float dDn = gDepth.SampleLevel(gPoint, uv + dV, 0).r;

            float zL = LinearDistFromDepth(dL);
            float zR = LinearDistFromDepth(dR);
            float zUp = LinearDistFromDepth(dUp);
            float zDn = LinearDistFromDepth(dDn);

            float3 nL = gNormalRough.SampleLevel(gPoint, uv - dU, 0).xyz;
            float3 nR = gNormalRough.SampleLevel(gPoint, uv + dU, 0).xyz;
            float3 nUp = gNormalRough.SampleLevel(gPoint, uv - dV, 0).xyz;
            float3 nDn = gNormalRough.SampleLevel(gPoint, uv + dV, 0).xyz;

            float idL = DecodeObjId(gSpecMeta.SampleLevel(gPoint, uv - dU, 0));
            float idR = DecodeObjId(gSpecMeta.SampleLevel(gPoint, uv + dU, 0));
            float idUp = DecodeObjId(gSpecMeta.SampleLevel(gPoint, uv - dV, 0));
            float idDn = DecodeObjId(gSpecMeta.SampleLevel(gPoint, uv + dV, 0));

            float zTol = max(28.0, zC * 0.035);
            bool validX = (!IsBackgroundDepth(dL)) && (!IsBackgroundDepth(dR))
                && (abs(zL - zC) < zTol) && (abs(zR - zC) < zTol)
                && (abs(idL - idC) < 0.5) && (abs(idR - idC) < 0.5)
                && dot(nL, nL) > 1e-4 && dot(nR, nR) > 1e-4;
            bool validY = (!IsBackgroundDepth(dUp)) && (!IsBackgroundDepth(dDn))
                && (abs(zUp - zC) < zTol) && (abs(zDn - zC) < zTol)
                && (abs(idUp - idC) < 0.5) && (abs(idDn - idC) < 0.5)
                && dot(nUp, nUp) > 1e-4 && dot(nDn, nDn) > 1e-4;

            float curvX = validX ? (normalize(nR).x - normalize(nL).x) : 0.0;
            float curvY = validY ? (normalize(nDn).y - normalize(nUp).y) : 0.0;
            float curv = (curvX + curvY) * 0.5;

            ridgeSum += saturate(curv * 2.2) * 0.75;
            valleySum += saturate(-curv * 2.6) * 0.75;
        }

        // World-space crevice AO (Both=0 or World=2)
        if (cavType < 0.5 || cavType > 1.5)
        {
            float radPx = clamp(12.0 * min(SizeParams.x, SizeParams.y) / 720.0, 6.0, 16.0);
            float maxWorldRad = max(65.0, zC * 0.12);
            float occ = 0.0;
            float wRidge = 0.0;
            const int taps = 12;

            [unroll]
            for (int i = 0; i < taps; i++)
            {
                float2 offUv = VogelDiskSample(i, taps, 0.35) * radPx * texel;
                float2 nUv = saturate(uv + offUv);
                float dN = gDepth.SampleLevel(gPoint, nUv, 0).r;
                if (IsBackgroundDepth(dN)) continue;

                float3 posN = ReconstructCamPos(nUv, dN);
                float3 diff = posN - posC;
                float dLen = length(diff);
                if (dLen > 1e-3 && dLen < maxWorldRad)
                {
                    float3 dir = diff / dLen;
                    float nDotD = dot(nC, dir);
                    float falloff = 1.0 - smoothstep(maxWorldRad * 0.35, maxWorldRad, dLen);
                    occ += saturate(nDotD - 0.08) * falloff;
                    wRidge += saturate(-nDotD - 0.12) * falloff;
                }
            }
            valleySum += saturate(occ / 3.0);
            ridgeSum += saturate(wRidge / 5.0) * 0.45;
        }

        float mult = clamp(1.0 + ridgeSum * CavityParams.z * 0.42 - valleySum * CavityParams.w * 0.58, 0.22, 1.90);
        outRgb *= mult;
    }

    // 2. Object-ID + Depth Silhouette Outline (JFA for thick outlines > 2.5px, 8+4 tap for thin lines)
    if (HalfScreen.w > 0.5)
    {
        float thickness = max(HalfScreen.z, 0.5);
        float zContourTol = max(45.0, zC * 0.05);
        float edgeHit = 0.0;

        if (BgColor.w > 0.5)
        {
            int2 maxPx = int2(max(int(SizeParams.x) - 1, 0), max(int(SizeParams.y) - 1, 0));
            int2 px = clamp(int2(input.Pos.xy), int2(0, 0), maxPx);
            float4 seed = gJfaResult.Load(int3(px, 0));
            if (seed.x >= 0.0)
            {
                bool expandHere = (!covC)
                    || (abs(seed.w - idC) > 0.5 && seed.z <= zC + 8.0)
                    || ((zC - seed.z) > zContourTol);
                if (expandHere)
                {
                    float dist = length((input.Pos.xy - 0.5) - seed.xy);
                    edgeHit = 1.0 - smoothstep(max(0.0, thickness - 0.75), thickness + 0.5, dist);
                }
            }
        }
        else
        {
            static const float2 dirs[8] = {
                float2( 1.0,  0.0), float2(-1.0,  0.0),
                float2( 0.0,  1.0), float2( 0.0, -1.0),
                float2( 0.7071,  0.7071), float2(-0.7071,  0.7071),
                float2( 0.7071, -0.7071), float2(-0.7071, -0.7071)
            };

            [unroll]
            for (int i = 0; i < 8; i++)
            {
                float2 nUv = saturate(uv + dirs[i] * thickness * texel);
                float4 nMeta = gSpecMeta.SampleLevel(gPoint, nUv, 0);
                float nDepth = gDepth.SampleLevel(gPoint, nUv, 0).r;
                float idN = DecodeObjId(nMeta);
                bool covN = (idN > 0.5) || (!IsBackgroundDepth(nDepth));
                float zN = IsBackgroundDepth(nDepth) ? 100000.0 : LinearDistFromDepth(nDepth);

                if (!covC)
                {
                    if (covN)
                    {
                        edgeHit = 1.0;
                        break;
                    }
                }
                else if (!covN)
                {
                    if (thickness <= 1.1)
                    {
                        edgeHit = max(edgeHit, 0.65);
                    }
                }
                else
                {
                    if (abs(idN - idC) > 0.5 && zN <= zC + 8.0)
                    {
                        edgeHit = 1.0;
                        break;
                    }
                    if ((zC - zN) > zContourTol)
                    {
                        edgeHit = max(edgeHit, 0.85);
                    }
                }
            }

            if (edgeHit < 0.99 && thickness > 1.35)
            {
                [unroll]
                for (int i = 0; i < 4; i++)
                {
                    float2 nUv = saturate(uv + dirs[i] * (thickness * 0.5) * texel);
                    float4 nMeta = gSpecMeta.SampleLevel(gPoint, nUv, 0);
                    float nDepth = gDepth.SampleLevel(gPoint, nUv, 0).r;
                    float idN = DecodeObjId(nMeta);
                    bool covN = (idN > 0.5) || (!IsBackgroundDepth(nDepth));
                    float zN = IsBackgroundDepth(nDepth) ? 100000.0 : LinearDistFromDepth(nDepth);

                    if ((!covC && covN) || (covC && covN && abs(idN - idC) > 0.5 && zN <= zC + 8.0))
                    {
                        edgeHit = 1.0;
                        break;
                    }
                }
            }
        }

        if (edgeHit > 0.01)
        {
            float3 olPremul = OutlineColor.rgb * edgeHit;
            outRgb = outRgb * (1.0 - edgeHit) + olPremul;
            outAlpha = max(outAlpha, edgeHit);
        }
    }

    // 3. Solid Background composite (premultiplied)
    if (OutlineColor.w > 0.5)
    {
        outRgb = outRgb + BgColor.rgb * saturate(1.0 - outAlpha);
        outAlpha = 1.0;
    }

    return float4(outRgb, outAlpha);
}
";

    private IntPtr _devicePointer = IntPtr.Zero;
    private bool _initialized;
    private bool _disposed;

    private ID3D11Buffer? _cbWorkbench;
    private ID3D11Buffer? _cbPost;
    private ID3D11Buffer? _cbJfa;
    private ID3D11SamplerState? _matCapSampler;
    private ID3D11VertexShader? _vsPost;
    private ID3D11PixelShader? _psPost;
    private ID3D11ComputeShader? _csEdgeSeed;
    private ID3D11ComputeShader? _csEdgeJfa;

    private int _targetW;
    private int _targetH;
    private ID3D11Texture2D? _outTex;
    private ID3D11RenderTargetView? _outRtv;
    private ID3D11ShaderResourceView? _outSrv;

    private int _jfaW;
    private int _jfaH;
    private ID3D11Texture2D? _jfaTexA;
    private ID3D11UnorderedAccessView? _jfaUavA;
    private ID3D11ShaderResourceView? _jfaSrvA;
    private ID3D11Texture2D? _jfaTexB;
    private ID3D11UnorderedAccessView? _jfaUavB;
    private ID3D11ShaderResourceView? _jfaSrvB;

    private bool _hasCustomMatCapSrv;

    public static WorkbenchRenderParams Resolve(in EnvironmentParameters environment)
        => WorkbenchRenderParams.Resolve(in environment);

    public void Initialize(ID3D11Device device)
    {
        if (_disposed) return;
        if (_initialized && _devicePointer == device.NativePointer) return;

        Release();
        _devicePointer = device.NativePointer;

        try
        {
            _cbWorkbench = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<CbWorkbench>(), BindFlags.ConstantBuffer));
            _cbPost = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<CbWbPost>(), BindFlags.ConstantBuffer));
            _cbJfa = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<CbWbJfa>(), BindFlags.ConstantBuffer));
            _matCapSampler = device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                MaxLOD = float.MaxValue,
            });

            ShaderBytecodeCache.PrecompileBatch(
                new ShaderCompileSpec("Workbench_VS_Post_v1", PostShaderSource, "VS_WbPost", "vs_5_0", "workbench_post"),
                new ShaderCompileSpec("Workbench_PS_Post_v2", PostShaderSource, "PS_WbPost", "ps_5_0", "workbench_post"),
                new ShaderCompileSpec("Workbench_CS_EdgeSeed_v1", JfaShaderSource, "CS_WbEdgeSeed", "cs_5_0", "workbench_jfa"),
                new ShaderCompileSpec("Workbench_CS_EdgeJfa_v1", JfaShaderSource, "CS_WbEdgeJfa", "cs_5_0", "workbench_jfa"));

            var vsBytes = ShaderBytecodeCache.GetOrCompile(
                "Workbench_VS_Post_v1", PostShaderSource, "VS_WbPost", "vs_5_0", "workbench_post");
            var psBytes = ShaderBytecodeCache.GetOrCompile(
                "Workbench_PS_Post_v2", PostShaderSource, "PS_WbPost", "ps_5_0", "workbench_post");
            var csSeedBytes = ShaderBytecodeCache.GetOrCompile(
                "Workbench_CS_EdgeSeed_v1", JfaShaderSource, "CS_WbEdgeSeed", "cs_5_0", "workbench_jfa");
            var csJfaBytes = ShaderBytecodeCache.GetOrCompile(
                "Workbench_CS_EdgeJfa_v1", JfaShaderSource, "CS_WbEdgeJfa", "cs_5_0", "workbench_jfa");

            if (vsBytes == null || psBytes == null)
            {
                Release();
                return;
            }

            _vsPost = device.CreateVertexShader(vsBytes);
            _psPost = device.CreatePixelShader(psBytes);
            if (csSeedBytes != null) _csEdgeSeed = device.CreateComputeShader(csSeedBytes);
            if (csJfaBytes != null) _csEdgeJfa = device.CreateComputeShader(csJfaBytes);
            _initialized = true;
        }
        catch (Exception ex)
        {
            Iyahon_D3D11Renderer_CorePlugin.Log($"WorkbenchRenderer.Initialize error: {ex.Message}");
            Release();
        }
    }

    public void BeginGeometryPass(ID3D11Device d3d, ID3D11DeviceContext ctx, in WorkbenchRenderParams wb)
    {
        if (!_initialized || _cbWorkbench == null) return;

        ID3D11ShaderResourceView? matCapSrv = null;
        if (wb.LightingMode == WorkbenchLightingMode.MatCap &&
            wb.MatCapPreset == WorkbenchMatCapPreset.Custom &&
            !string.IsNullOrWhiteSpace(wb.MatCapCustomPath))
        {
            matCapSrv = MaterialTextureCache.GetOrLoadSrv(d3d, ctx, wb.MatCapCustomPath);
        }
        _hasCustomMatCapSrv = matCapSrv != null;

        var cb = BuildConstantBuffer(in wb, objectId: 1, colorSeed: 1, is2DQuad: false);
        ctx.UpdateSubresource(in cb, _cbWorkbench);
        ctx.PSSetConstantBuffer(2, _cbWorkbench);
        ctx.PSSetShaderResource(11, matCapSrv!);
        if (_matCapSampler != null)
        {
            ctx.PSSetSampler(5, _matCapSampler);
        }
    }

    public void UpdatePerObject(
        ID3D11DeviceContext ctx,
        in WorkbenchRenderParams wb,
        int objectId,
        int colorSeed,
        bool is2DQuad)
    {
        if (!_initialized || _cbWorkbench == null) return;

        var cb = BuildConstantBuffer(in wb, objectId, colorSeed, is2DQuad);
        ctx.UpdateSubresource(in cb, _cbWorkbench);
        ctx.PSSetConstantBuffer(2, _cbWorkbench);
    }

    public void EndGeometryPass(ID3D11DeviceContext ctx)
    {
        _hasCustomMatCapSrv = false;
        ctx.PSSetConstantBuffer(2, null!);
        ctx.PSSetShaderResource(11, null!);
        ctx.PSSetSampler(5, null!);
    }

    private CbWorkbench BuildConstantBuffer(
        in WorkbenchRenderParams wb,
        int objectId,
        int colorSeed,
        bool is2DQuad)
    {
        int clampedId = Math.Clamp(objectId, 1, 65535);
        float idLo = (clampedId & 0xFF) / 255f;
        float idHi = ((clampedId >> 8) & 0xFF) / 255f;

        Vector3 col = wb.ColorMode == WorkbenchColorMode.ObjectRandom
            ? WorkbenchRenderParams.ComputeRandomObjectColorLinear(colorSeed)
            : wb.SingleColorLinear;

        return new CbWorkbench
        {
            WbParams0 = new Vector4(
                wb.Enabled ? 1f : 0f,
                (float)wb.LightingMode,
                (float)wb.ColorMode,
                (float)wb.StudioPreset),
            WbParams1 = new Vector4(
                wb.StudioRotationDeg * (MathF.PI / 180f),
                wb.EnableSpecular ? 1f : 0f,
                (float)wb.MatCapPreset,
                wb.FlipMatCap ? 1f : 0f),
            WbParams2 = new Vector4(
                wb.EnableShadow ? 1f : 0f,
                Math.Clamp(wb.ShadowIntensity, 0f, 1f),
                _hasCustomMatCapSrv ? 1f : 0f,
                idLo),
            WbSingleOrObjColor = new Vector4(col, idHi),
            WbExtra = new Vector4(is2DQuad ? 1f : 0f, wb.XRayAlpha, 0f, 0f),
        };
    }

    public (ID3D11Texture2D Tex, ID3D11RenderTargetView Rtv, ID3D11ShaderResourceView Srv) ApplyPostPass(
        ID3D11Device device,
        ID3D11DeviceContext ctx,
        ID3D11Texture2D hdrSceneTex,
        ID3D11RenderTargetView hdrSceneRtv,
        ID3D11ShaderResourceView hdrSceneSrv,
        ID3D11ShaderResourceView depthSrv,
        ID3D11ShaderResourceView? gbufNormalRoughSrv,
        ID3D11ShaderResourceView? gbufSpecMetaSrv,
        ID3D11InputLayout quadInputLayout,
        ID3D11Buffer quadVb,
        int vertexStride,
        ID3D11SamplerState samplerLinear,
        ID3D11SamplerState samplerPoint,
        ID3D11BlendState blendOpaqueCopy,
        ID3D11DepthStencilState depthDisabled,
        ID3D11RasterizerState rasterizer,
        int renderWidth,
        int renderHeight,
        int screenWidth,
        int screenHeight,
        in WorkbenchRenderParams wb,
        float perspectiveDistance = 1000f)
    {
        bool needSolidBg = wb.BackgroundMode == WorkbenchBackgroundMode.SolidColor;
        if (!_initialized || _vsPost == null || _psPost == null || _cbPost == null ||
            (!wb.EnableCavity && !wb.EnableOutline && !needSolidBg))
        {
            return (hdrSceneTex, hdrSceneRtv, hdrSceneSrv);
        }

        EnsureOutputTarget(device, renderWidth, renderHeight);
        if (_outTex == null || _outRtv == null || _outSrv == null)
        {
            return (hdrSceneTex, hdrSceneRtv, hdrSceneSrv);
        }

        float clampedThickness = Math.Clamp(wb.OutlineThickness, 0.5f, 100.0f);
        bool useJfa = wb.EnableOutline && clampedThickness > 2.5f &&
            _csEdgeSeed != null && _csEdgeJfa != null && _cbJfa != null;
        ID3D11ShaderResourceView? jfaResultSrv = null;

        if (useJfa)
        {
            jfaResultSrv = RunJfaOutline(
                device, ctx, depthSrv, gbufSpecMetaSrv, renderWidth, renderHeight, clampedThickness);
            useJfa = jfaResultSrv != null;
        }

        float invFovScale = 1000f / DepthSortRenderer.ResolvePerspectiveDistance(perspectiveDistance);
        var cb = new CbWbPost
        {
            SizeParams = new Vector4(
                renderWidth,
                renderHeight,
                1f / Math.Max(1, renderWidth),
                1f / Math.Max(1, renderHeight)),
            HalfScreen = new Vector4(
                screenWidth * 0.5f * invFovScale,
                screenHeight * 0.5f * invFovScale,
                clampedThickness,
                wb.EnableOutline ? 1f : 0f),
            CavityParams = new Vector4(
                wb.EnableCavity ? 1f : 0f,
                (float)wb.CavityType,
                Math.Clamp(wb.CavityRidge, 0f, 2.5f),
                Math.Clamp(wb.CavityValley, 0f, 2.5f)),
            OutlineColor = new Vector4(wb.OutlineColorLinear, needSolidBg ? 1f : 0f),
            BgColor = new Vector4(wb.BackgroundColorLinear, useJfa ? 1f : 0f),
        };
        ctx.UpdateSubresource(in cb, _cbPost);

        ctx.RSSetViewport(new Vortice.Mathematics.Viewport(0, 0, renderWidth, renderHeight, 0f, 1f));
        ctx.RSSetState(rasterizer);
        ctx.OMSetRenderTargets(_outRtv, (ID3D11DepthStencilView?)null);
        ctx.OMSetBlendState(blendOpaqueCopy, null, unchecked((int)0xFFFFFFFF));
        ctx.OMSetDepthStencilState(depthDisabled, 0);

        ctx.IASetInputLayout(quadInputLayout);
        ctx.IASetVertexBuffer(0, quadVb, vertexStride, 0);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);

        ctx.VSSetShader(_vsPost);
        ctx.PSSetShader(_psPost);
        ctx.PSSetConstantBuffer(0, _cbPost);
        ctx.PSSetSampler(0, samplerLinear);
        ctx.PSSetSampler(1, samplerPoint);
        ctx.PSSetShaderResource(0, hdrSceneSrv);
        ctx.PSSetShaderResource(1, depthSrv);
        ctx.PSSetShaderResource(2, gbufNormalRoughSrv!);
        ctx.PSSetShaderResource(3, gbufSpecMetaSrv!);
        ctx.PSSetShaderResource(4, jfaResultSrv!);

        ctx.Draw(4, 0);

        ctx.PSSetShaderResource(0, null!);
        ctx.PSSetShaderResource(1, null!);
        ctx.PSSetShaderResource(2, null!);
        ctx.PSSetShaderResource(3, null!);
        ctx.PSSetShaderResource(4, null!);
        ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!, null);

        return (_outTex, _outRtv, _outSrv);
    }

    private ID3D11ShaderResourceView? RunJfaOutline(
        ID3D11Device device,
        ID3D11DeviceContext ctx,
        ID3D11ShaderResourceView depthSrv,
        ID3D11ShaderResourceView? gbufSpecMetaSrv,
        int w,
        int h,
        float thickness)
    {
        EnsureJfaTargets(device, w, h);
        if (_jfaUavA == null || _jfaSrvA == null || _jfaUavB == null || _jfaSrvB == null ||
            _csEdgeSeed == null || _csEdgeJfa == null || _cbJfa == null)
        {
            return null;
        }

        ctx.OMSetRenderTargets(0, Array.Empty<ID3D11RenderTargetView>(), null);
        int gx = (w + 7) / 8;
        int gy = (h + 7) / 8;

        // Pass 1: seed foreground silhouette / object-ID / depth-contour pixels -> A
        var jfaCb = new CbWbJfa { Width = w, Height = h, StepSize = 1, _pad0 = 0 };
        ctx.UpdateSubresource(in jfaCb, _cbJfa);
        ctx.CSSetConstantBuffer(0, _cbJfa);
        ctx.CSSetShader(_csEdgeSeed);
        ctx.CSSetShaderResource(0, depthSrv);
        ctx.CSSetShaderResource(1, gbufSpecMetaSrv!);
        ctx.CSSetShaderResource(2, null!);
        ctx.CSSetUnorderedAccessView(0, _jfaUavA);
        ctx.Dispatch(gx, gy, 1);

        // Pass 2: JFA flood steps from highest power-of-2 <= ceil(thickness) down to 1
        int radius = Math.Max(1, (int)MathF.Ceiling(thickness));
        int startStep = 1;
        while (startStep * 2 <= radius) startStep *= 2;

        ctx.CSSetShader(_csEdgeJfa);
        ctx.CSSetShaderResource(0, null!);
        ctx.CSSetShaderResource(1, null!);

        ID3D11ShaderResourceView readSrv = _jfaSrvA;
        ID3D11UnorderedAccessView writeUav = _jfaUavB;
        ID3D11ShaderResourceView resultSrv = _jfaSrvA;

        for (int step = startStep; step >= 1; step >>= 1)
        {
            jfaCb.StepSize = step;
            ctx.UpdateSubresource(in jfaCb, _cbJfa);
            ctx.CSSetUnorderedAccessView(0, null!);
            ctx.CSSetShaderResource(2, readSrv);
            ctx.CSSetUnorderedAccessView(0, writeUav);
            ctx.Dispatch(gx, gy, 1);

            bool wroteB = ReferenceEquals(writeUav, _jfaUavB);
            resultSrv = wroteB ? _jfaSrvB : _jfaSrvA;
            (readSrv, writeUav) = wroteB ? (_jfaSrvB, _jfaUavA) : (_jfaSrvA, _jfaUavB);
        }

        ctx.CSSetUnorderedAccessView(0, null!);
        ctx.CSSetShaderResource(2, null!);
        ctx.CSSetConstantBuffer(0, null);
        ctx.CSSetShader(null);

        return resultSrv;
    }

    private void EnsureJfaTargets(ID3D11Device device, int w, int h)
    {
        if (_jfaTexA != null && _jfaTexB != null && _jfaW == w && _jfaH == h) return;

        DisposeJfaTargets();
        _jfaW = w;
        _jfaH = h;

        var desc = new Texture2DDescription
        {
            Width = w,
            Height = h,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R32G32B32A32_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.UnorderedAccess | BindFlags.ShaderResource,
        };
        _jfaTexA = device.CreateTexture2D(desc);
        _jfaUavA = device.CreateUnorderedAccessView(_jfaTexA);
        _jfaSrvA = device.CreateShaderResourceView(_jfaTexA);

        _jfaTexB = device.CreateTexture2D(desc);
        _jfaUavB = device.CreateUnorderedAccessView(_jfaTexB);
        _jfaSrvB = device.CreateShaderResourceView(_jfaTexB);
    }

    private void DisposeJfaTargets()
    {
        _jfaUavA?.Dispose(); _jfaUavA = null;
        _jfaSrvA?.Dispose(); _jfaSrvA = null;
        _jfaTexA?.Dispose(); _jfaTexA = null;
        _jfaUavB?.Dispose(); _jfaUavB = null;
        _jfaSrvB?.Dispose(); _jfaSrvB = null;
        _jfaTexB?.Dispose(); _jfaTexB = null;
        _jfaW = 0;
        _jfaH = 0;
    }

    private void EnsureOutputTarget(ID3D11Device device, int w, int h)
    {
        if (_outTex != null && _targetW == w && _targetH == h) return;

        DisposeTargets();
        _targetW = w;
        _targetH = h;

        _outTex = device.CreateTexture2D(new Texture2DDescription
        {
            Width = w,
            Height = h,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R16G16B16A16_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        });
        _outRtv = device.CreateRenderTargetView(_outTex);
        _outSrv = device.CreateShaderResourceView(_outTex);
    }

    public void DisposeTargets()
    {
        DisposeJfaTargets();
        _outRtv?.Dispose(); _outRtv = null;
        _outSrv?.Dispose(); _outSrv = null;
        _outTex?.Dispose(); _outTex = null;
        _targetW = 0;
        _targetH = 0;
    }

    public void Release()
    {
        DisposeTargets();
        _cbWorkbench?.Dispose(); _cbWorkbench = null;
        _cbPost?.Dispose(); _cbPost = null;
        _cbJfa?.Dispose(); _cbJfa = null;
        _matCapSampler?.Dispose(); _matCapSampler = null;
        _vsPost?.Dispose(); _vsPost = null;
        _psPost?.Dispose(); _psPost = null;
        _csEdgeSeed?.Dispose(); _csEdgeSeed = null;
        _csEdgeJfa?.Dispose(); _csEdgeJfa = null;
        _initialized = false;
        _devicePointer = IntPtr.Zero;
        _hasCustomMatCapSrv = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Release();
    }
}
