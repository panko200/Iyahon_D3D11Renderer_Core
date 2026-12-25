using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Iyahon_D3D11Renderer_Core.D3DEffect.Effects;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect;

/// <summary>
/// Renders isolated silhouette masks into an offscreen target, applies exact
/// circular/JFA dilation + separable Gaussian blur on the GPU, and composites
/// screen-space outlines onto the active HDR render target.
/// </summary>
internal sealed class D3DScreenOutlineHelper : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FsVertex
    {
        public Vector3 Position;
        public Vector2 TexCoord;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CbScreenOutline
    {
        public Vector4 OutlineColor;  // Linear RGB + Alpha
        public Vector4 TexelAndSize;  // x=1/W, y=1/H, z=ThicknessPx, w=BlurPx
        public Vector4 Params;        // x=Quality, y=OutlineOnly, z=Opacity, w=0
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CbOutlineWork
    {
        public int Width;
        public int Height;
        public int StepOrRadius;
        public int _pad0;

        public float RcpWidth;
        public float RcpHeight;
        public float Thickness;
        public float InvTwoSigmaSq;

        public float AxisX;
        public float AxisY;
        public float _pad1;
        public float _pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CbSilQuad
    {
        public Matrix4x4 WorldMatrix;
        public Matrix4x4 ViewProjMatrix;
        public float HalfWidth;
        public float HalfHeight;
        public float Opacity;
        public float AlphaCutoff;
    }

    private const string OutlineShaderSource = @"
cbuffer CbScreenOutline : register(b0)
{
    float4 OutlineColor;
    float4 TexelAndSize;
    float4 Params;
};

Texture2D    gMaskTex         : register(t0);
Texture2D    gOutlineAlphaTex : register(t1);
SamplerState gPointSampler    : register(s0);
SamplerState gLinearSampler   : register(s1);

struct VSIn  { float3 Pos : POSITION; float2 UV : TEXCOORD0; };
struct PSIn  { float4 Pos : SV_POSITION; float2 UV : TEXCOORD0; };

PSIn VS_ScreenOutline(VSIn input)
{
    PSIn o;
    o.Pos = float4(input.Pos, 1.0);
    o.UV = input.UV;
    return o;
}

float4 PS_ScreenOutline(PSIn input) : SV_Target
{
    float centerA = saturate(gMaskTex.SampleLevel(gPointSampler, input.UV, 0).a);
    if (centerA >= 0.995) discard;

    float outlineA = saturate(gOutlineAlphaTex.SampleLevel(gPointSampler, input.UV, 0).r);
    float rimMask = outlineA * (1.0 - centerA);
    float outAlpha = saturate(rimMask * OutlineColor.a * Params.z);
    if (outAlpha <= 0.002) discard;
    return float4(OutlineColor.rgb * outAlpha, outAlpha);
}
";

    private const string OutlineComputeShaderSource = @"
cbuffer CbOutlineWork : register(b0)
{
    int   Width;
    int   Height;
    int   StepOrRadius;
    int   _pad0;

    float RcpWidth;
    float RcpHeight;
    float Thickness;
    float InvTwoSigmaSq;

    float AxisX;
    float AxisY;
    float _pad1;
    float _pad2;
};

Texture2D<float4> gMaskTex : register(t0);
Texture2D<float4> gJfaSrc  : register(t1);
Texture2D<float>  gBlurSrc : register(t2);
SamplerState      gLinear  : register(s0);

RWTexture2D<float>  uAlphaDst : register(u0);
RWTexture2D<float4> uJfaDst   : register(u1);

[numthreads(8, 8, 1)]
void CS_OutlineCopyMask(uint3 dtid : SV_DispatchThreadID)
{
    int x = int(dtid.x);
    int y = int(dtid.y);
    if (x >= Width || y >= Height) return;
    uAlphaDst[int2(x, y)] = saturate(gMaskTex.Load(int3(x, y, 0)).a);
}

[numthreads(8, 8, 1)]
void CS_OutlineDilateSmall(uint3 dtid : SV_DispatchThreadID)
{
    int x = int(dtid.x);
    int y = int(dtid.y);
    if (x >= Width || y >= Height) return;

    int2 px = int2(x, y);
    float best = saturate(gMaskTex.Load(int3(px, 0)).a);
    int r = clamp(StepOrRadius, 1, 4);
    float edgeLo = max(0.0, Thickness - 0.5);
    float edgeHi = Thickness + 0.5;

    for (int dy = -r; dy <= r; dy++)
    {
        for (int dx = -r; dx <= r; dx++)
        {
            if (dx == 0 && dy == 0) continue;
            int nx = x + dx;
            int ny = y + dy;
            if (nx < 0 || ny < 0 || nx >= Width || ny >= Height) continue;
            float dist = sqrt(float(dx * dx + dy * dy));
            float w = 1.0 - smoothstep(edgeLo, edgeHi, dist);
            if (w <= 0.001) continue;
            float a = saturate(gMaskTex.Load(int3(nx, ny, 0)).a);
            best = max(best, a * w);
        }
    }

    uAlphaDst[px] = best;
}

[numthreads(8, 8, 1)]
void CS_OutlineJfaSeed(uint3 dtid : SV_DispatchThreadID)
{
    int x = int(dtid.x);
    int y = int(dtid.y);
    if (x >= Width || y >= Height) return;

    int2 px = int2(x, y);
    float a = saturate(gMaskTex.Load(int3(px, 0)).a);
    if (a >= 0.35)
        uJfaDst[px] = float4(float(x), float(y), a, 1.0);
    else
        uJfaDst[px] = float4(-1.0, -1.0, 0.0, 0.0);
}

[numthreads(8, 8, 1)]
void CS_OutlineJfaStep(uint3 dtid : SV_DispatchThreadID)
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
            int2 q = px + int2(dx, dy) * StepOrRadius;
            if (q.x < 0 || q.y < 0 || q.x >= Width || q.y >= Height) continue;

            float4 cand = gJfaSrc.Load(int3(q, 0));
            if (cand.x < 0.0) continue;

            float2 diff = p - cand.xy;
            float dSq = dot(diff, diff);
            if (dSq < bestDistSq)
            {
                best = cand;
                bestDistSq = dSq;
            }
        }
    }

    uJfaDst[px] = best;
}

[numthreads(8, 8, 1)]
void CS_OutlineJfaResolve(uint3 dtid : SV_DispatchThreadID)
{
    int x = int(dtid.x);
    int y = int(dtid.y);
    if (x >= Width || y >= Height) return;

    int2 px = int2(x, y);
    float centerA = saturate(gMaskTex.Load(int3(px, 0)).a);
    float4 seed = gJfaSrc.Load(int3(px, 0));
    float dilated = 0.0;
    if (seed.x >= 0.0)
    {
        float dist = length(float2(float(x), float(y)) - seed.xy);
        dilated = 1.0 - smoothstep(max(0.0, Thickness - 0.5), Thickness + 0.5, dist);
    }
    uAlphaDst[px] = max(centerA, dilated);
}

[numthreads(8, 8, 1)]
void CS_OutlineGaussianBlur(uint3 dtid : SV_DispatchThreadID)
{
    int x = int(dtid.x);
    int y = int(dtid.y);
    if (x >= Width || y >= Height) return;

    float2 uv = (float2(float(x), float(y)) + 0.5) * float2(RcpWidth, RcpHeight);
    float2 dir = float2(AxisX * RcpWidth, AxisY * RcpHeight);

    float sum = gBlurSrc.SampleLevel(gLinear, uv, 0).r;
    float wSum = 1.0;

    int radius = clamp(StepOrRadius, 1, 125);
    [loop]
    for (int i = 1; i <= radius; i += 2)
    {
        float fi1 = float(i);
        float w1 = exp(-(fi1 * fi1) * InvTwoSigmaSq);
        float fi2 = fi1 + 1.0;
        float w2 = (i + 1 <= radius) ? exp(-(fi2 * fi2) * InvTwoSigmaSq) : 0.0;
        float wPair = w1 + w2;
        if (wPair <= 1e-6) break;

        float off = (fi1 * w1 + fi2 * w2) / wPair;
        float2 dUv = dir * off;
        float sPos = gBlurSrc.SampleLevel(gLinear, uv + dUv, 0).r;
        float sNeg = gBlurSrc.SampleLevel(gLinear, uv - dUv, 0).r;
        sum += (sPos + sNeg) * wPair;
        wSum += 2.0 * wPair;
    }

    uAlphaDst[int2(x, y)] = saturate(sum / max(wSum, 1e-5));
}
";

    private const string SilQuadShaderSource = @"
cbuffer CbSilQuad : register(b0)
{
    row_major float4x4 WorldMatrix;
    row_major float4x4 ViewProjMatrix;
    float HalfWidth;
    float HalfHeight;
    float Opacity;
    float AlphaCutoff;
};

Texture2D    gSourceTex     : register(t0);
SamplerState gLinearSampler : register(s0);

struct VSIn  { float3 Pos : POSITION; float2 UV : TEXCOORD0; };
struct PSIn  { float4 Pos : SV_POSITION; float2 UV : TEXCOORD0; float Op : TEXCOORD1; float Cutoff : TEXCOORD2; };

PSIn VS_SilQuad(VSIn input)
{
    PSIn o;
    float4 worldPos = mul(float4(input.Pos, 1.0), WorldMatrix);
    if (HalfWidth > 0.0)
    {
        float4 pos = mul(worldPos, ViewProjMatrix);
        o.Pos.x =  pos.x / HalfWidth;
        o.Pos.y = -pos.y / HalfHeight;
        o.Pos.z = -pos.z / 200000.0 + 0.5 * pos.w;
        o.Pos.w =  pos.w;
    }
    else
    {
        o.Pos = mul(worldPos, ViewProjMatrix);
    }
    o.UV = input.UV;
    o.Op = Opacity;
    o.Cutoff = AlphaCutoff;
    return o;
}

float4 PS_SilQuad(PSIn input) : SV_Target
{
    float4 c = gSourceTex.Sample(gLinearSampler, input.UV);
    float a = saturate(c.a * input.Op);
    clip(a - input.Cutoff);
    return float4(a, a, a, a);
}
";

    private ID3D11Device? _device;
    private IntPtr _devicePtr;
    private int _maskWidth;
    private int _maskHeight;
    private int _workWidth;
    private int _workHeight;
    private int _jfaWidth;
    private int _jfaHeight;
    private bool _initialized;
    private bool _disposed;

    private ID3D11Texture2D? _maskTex;
    private ID3D11RenderTargetView? _maskRtv;
    private ID3D11ShaderResourceView? _maskSrv;

    private ID3D11Texture2D? _dilatedTex;
    private ID3D11UnorderedAccessView? _dilatedUav;
    private ID3D11ShaderResourceView? _dilatedSrv;

    private ID3D11Texture2D? _blurTempTex;
    private ID3D11UnorderedAccessView? _blurTempUav;
    private ID3D11ShaderResourceView? _blurTempSrv;

    private ID3D11Texture2D? _jfaTexA;
    private ID3D11UnorderedAccessView? _jfaUavA;
    private ID3D11ShaderResourceView? _jfaSrvA;

    private ID3D11Texture2D? _jfaTexB;
    private ID3D11UnorderedAccessView? _jfaUavB;
    private ID3D11ShaderResourceView? _jfaSrvB;

    private ID3D11VertexShader? _vsOutline;
    private ID3D11PixelShader? _psOutline;
    private ID3D11VertexShader? _vsSilQuad;
    private ID3D11PixelShader? _psSilQuad;
    private ID3D11ComputeShader? _csCopyMask;
    private ID3D11ComputeShader? _csDilateSmall;
    private ID3D11ComputeShader? _csJfaSeed;
    private ID3D11ComputeShader? _csJfaStep;
    private ID3D11ComputeShader? _csJfaResolve;
    private ID3D11ComputeShader? _csGaussianBlur;
    private ID3D11InputLayout? _layout;
    private ID3D11Buffer? _fsVb;
    private ID3D11Buffer? _quadVb;
    private ID3D11Buffer? _cbOutline;
    private ID3D11Buffer? _cbWork;
    private ID3D11Buffer? _cbSilQuad;

    private ID3D11SamplerState? _samplerPoint;
    private ID3D11SamplerState? _samplerLinear;
    private ID3D11BlendState? _blendPremul;
    private ID3D11DepthStencilState? _dsReadOnly;
    private ID3D11DepthStencilState? _dsDisabled;
    private ID3D11RasterizerState? _rsCullNone;

    public unsafe void Initialize(ID3D11Device device)
    {
        if (_disposed) return;
        if (_initialized && _devicePtr == device.NativePointer) return;
        ReleaseResources();

        try
        {
            ShaderBytecodeCache.PrecompileBatch(
                new ShaderCompileSpec("ScreenOutline_VS", OutlineShaderSource, "VS_ScreenOutline", "vs_5_0", "outline_screen"),
                new ShaderCompileSpec("ScreenOutline_PS_v2", OutlineShaderSource, "PS_ScreenOutline", "ps_5_0", "outline_screen"),
                new ShaderCompileSpec("SilQuad_VS", SilQuadShaderSource, "VS_SilQuad", "vs_5_0", "outline_silquad"),
                new ShaderCompileSpec("SilQuad_PS", SilQuadShaderSource, "PS_SilQuad", "ps_5_0", "outline_silquad"),
                new ShaderCompileSpec("ScreenOutline_CS_CopyMask_v1", OutlineComputeShaderSource, "CS_OutlineCopyMask", "cs_5_0", "outline_cs"),
                new ShaderCompileSpec("ScreenOutline_CS_DilateSmall_v1", OutlineComputeShaderSource, "CS_OutlineDilateSmall", "cs_5_0", "outline_cs"),
                new ShaderCompileSpec("ScreenOutline_CS_JfaSeed_v1", OutlineComputeShaderSource, "CS_OutlineJfaSeed", "cs_5_0", "outline_cs"),
                new ShaderCompileSpec("ScreenOutline_CS_JfaStep_v1", OutlineComputeShaderSource, "CS_OutlineJfaStep", "cs_5_0", "outline_cs"),
                new ShaderCompileSpec("ScreenOutline_CS_JfaResolve_v1", OutlineComputeShaderSource, "CS_OutlineJfaResolve", "cs_5_0", "outline_cs"),
                new ShaderCompileSpec("ScreenOutline_CS_GaussianBlur_v1", OutlineComputeShaderSource, "CS_OutlineGaussianBlur", "cs_5_0", "outline_cs"));

            var vsBytes = ShaderBytecodeCache.GetOrCompile("ScreenOutline_VS", OutlineShaderSource, "VS_ScreenOutline", "vs_5_0", "outline_screen");
            var psBytes = ShaderBytecodeCache.GetOrCompile("ScreenOutline_PS_v2", OutlineShaderSource, "PS_ScreenOutline", "ps_5_0", "outline_screen");
            var vsQuadBytes = ShaderBytecodeCache.GetOrCompile("SilQuad_VS", SilQuadShaderSource, "VS_SilQuad", "vs_5_0", "outline_silquad");
            var psQuadBytes = ShaderBytecodeCache.GetOrCompile("SilQuad_PS", SilQuadShaderSource, "PS_SilQuad", "ps_5_0", "outline_silquad");

            var csCopyBytes = ShaderBytecodeCache.GetOrCompile("ScreenOutline_CS_CopyMask_v1", OutlineComputeShaderSource, "CS_OutlineCopyMask", "cs_5_0", "outline_cs");
            var csDilSmallBytes = ShaderBytecodeCache.GetOrCompile("ScreenOutline_CS_DilateSmall_v1", OutlineComputeShaderSource, "CS_OutlineDilateSmall", "cs_5_0", "outline_cs");
            var csJfaSeedBytes = ShaderBytecodeCache.GetOrCompile("ScreenOutline_CS_JfaSeed_v1", OutlineComputeShaderSource, "CS_OutlineJfaSeed", "cs_5_0", "outline_cs");
            var csJfaStepBytes = ShaderBytecodeCache.GetOrCompile("ScreenOutline_CS_JfaStep_v1", OutlineComputeShaderSource, "CS_OutlineJfaStep", "cs_5_0", "outline_cs");
            var csJfaResBytes = ShaderBytecodeCache.GetOrCompile("ScreenOutline_CS_JfaResolve_v1", OutlineComputeShaderSource, "CS_OutlineJfaResolve", "cs_5_0", "outline_cs");
            var csBlurBytes = ShaderBytecodeCache.GetOrCompile("ScreenOutline_CS_GaussianBlur_v1", OutlineComputeShaderSource, "CS_OutlineGaussianBlur", "cs_5_0", "outline_cs");

            if (vsBytes == null || psBytes == null || vsQuadBytes == null || psQuadBytes == null ||
                csCopyBytes == null || csDilSmallBytes == null || csJfaSeedBytes == null ||
                csJfaStepBytes == null || csJfaResBytes == null || csBlurBytes == null)
            {
                return;
            }

            _vsOutline = device.CreateVertexShader(vsBytes);
            _psOutline = device.CreatePixelShader(psBytes);
            _vsSilQuad = device.CreateVertexShader(vsQuadBytes);
            _psSilQuad = device.CreatePixelShader(psQuadBytes);

            _csCopyMask = device.CreateComputeShader(csCopyBytes);
            _csDilateSmall = device.CreateComputeShader(csDilSmallBytes);
            _csJfaSeed = device.CreateComputeShader(csJfaSeedBytes);
            _csJfaStep = device.CreateComputeShader(csJfaStepBytes);
            _csJfaResolve = device.CreateComputeShader(csJfaResBytes);
            _csGaussianBlur = device.CreateComputeShader(csBlurBytes);

            _layout = device.CreateInputLayout(new[]
            {
                new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 12, 0),
            }, vsBytes);

            int stride = Marshal.SizeOf<FsVertex>();
            var fsVerts = new FsVertex[]
            {
                new() { Position = new Vector3(-1f, -1f, 0f), TexCoord = new Vector2(0f, 1f) },
                new() { Position = new Vector3( 1f, -1f, 0f), TexCoord = new Vector2(1f, 1f) },
                new() { Position = new Vector3(-1f,  1f, 0f), TexCoord = new Vector2(0f, 0f) },
                new() { Position = new Vector3( 1f,  1f, 0f), TexCoord = new Vector2(1f, 0f) },
            };
            fixed (FsVertex* p = fsVerts)
                _fsVb = device.CreateBuffer(new BufferDescription(stride * 4, BindFlags.VertexBuffer), new SubresourceData((IntPtr)p));

            var qVerts = new FsVertex[]
            {
                new() { Position = new Vector3(-0.5f, -0.5f, 0f), TexCoord = new Vector2(0f, 0f) },
                new() { Position = new Vector3( 0.5f, -0.5f, 0f), TexCoord = new Vector2(1f, 0f) },
                new() { Position = new Vector3(-0.5f,  0.5f, 0f), TexCoord = new Vector2(0f, 1f) },
                new() { Position = new Vector3( 0.5f,  0.5f, 0f), TexCoord = new Vector2(1f, 1f) },
            };
            fixed (FsVertex* p = qVerts)
                _quadVb = device.CreateBuffer(new BufferDescription(stride * 4, BindFlags.VertexBuffer), new SubresourceData((IntPtr)p));

            _cbOutline = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<CbScreenOutline>(), BindFlags.ConstantBuffer));
            _cbWork = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<CbOutlineWork>(), BindFlags.ConstantBuffer));
            _cbSilQuad = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<CbSilQuad>(), BindFlags.ConstantBuffer));

            _samplerPoint = device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.MinMagMipPoint,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                ComparisonFunction = ComparisonFunction.Always,
                MaxLOD = float.MaxValue,
            });
            _samplerLinear = device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                ComparisonFunction = ComparisonFunction.Always,
                MaxLOD = float.MaxValue,
            });

            var premulDesc = new BlendDescription { IndependentBlendEnable = false };
            premulDesc.RenderTarget[0] = new RenderTargetBlendDescription
            {
                IsBlendEnabled = true,
                SourceBlend = Blend.One,
                DestinationBlend = Blend.InverseSourceAlpha,
                BlendOperation = BlendOperation.Add,
                SourceBlendAlpha = Blend.One,
                DestinationBlendAlpha = Blend.InverseSourceAlpha,
                BlendOperationAlpha = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteEnable.All,
            };
            _blendPremul = device.CreateBlendState(premulDesc);

            _dsReadOnly = device.CreateDepthStencilState(new DepthStencilDescription
            {
                DepthEnable = true,
                DepthWriteMask = DepthWriteMask.Zero,
                DepthFunc = ComparisonFunction.LessEqual,
            });
            _dsDisabled = device.CreateDepthStencilState(new DepthStencilDescription
            {
                DepthEnable = false,
                DepthWriteMask = DepthWriteMask.Zero,
            });
            _rsCullNone = device.CreateRasterizerState(new RasterizerDescription
            {
                FillMode = FillMode.Solid,
                CullMode = CullMode.None,
                DepthClipEnable = false,
            });

            _device = device;
            _devicePtr = device.NativePointer;
            _initialized = true;
        }
        catch
        {
            ReleaseResources();
        }
    }

    public bool BeginMaskPass(
        ID3D11Device device,
        ID3D11DeviceContext ctx,
        ID3D11DepthStencilView? sceneDsv,
        int width,
        int height)
    {
        if (!_initialized || _devicePtr != device.NativePointer || width <= 0 || height <= 0)
            return false;

        EnsureMaskTarget(device, width, height);
        if (_maskRtv == null || _maskSrv == null) return false;

        ctx.PSSetShaderResource(0, null!);
        ctx.ClearRenderTargetView(_maskRtv, new Color4(0f, 0f, 0f, 0f));
        ctx.OMSetRenderTargets(_maskRtv, sceneDsv);
        ctx.OMSetBlendState(_blendPremul, null, unchecked((int)0xFFFFFFFF));
        ctx.OMSetDepthStencilState(sceneDsv != null ? _dsReadOnly : _dsDisabled, 0);
        ctx.RSSetState(_rsCullNone);
        return true;
    }

    public void DrawQuadSilhouette(
        ID3D11DeviceContext ctx,
        ID3D11ShaderResourceView sourceSrv,
        in Matrix4x4 worldMatrix,
        in Matrix4x4 viewProjMatrix,
        float halfProjWidth,
        float halfProjHeight,
        float opacity,
        float alphaCutoff)
    {
        if (!_initialized || _vsSilQuad == null || _psSilQuad == null || _quadVb == null || _cbSilQuad == null)
            return;

        ctx.IASetInputLayout(_layout);
        ctx.IASetVertexBuffer(0, _quadVb, Marshal.SizeOf<FsVertex>(), 0);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        ctx.VSSetShader(_vsSilQuad);
        ctx.PSSetShader(_psSilQuad);
        ctx.PSSetSampler(0, _samplerLinear);
        ctx.PSSetShaderResource(0, sourceSrv);

        var cb = new CbSilQuad
        {
            WorldMatrix = worldMatrix,
            ViewProjMatrix = viewProjMatrix,
            HalfWidth = halfProjWidth,
            HalfHeight = halfProjHeight,
            Opacity = opacity,
            AlphaCutoff = alphaCutoff,
        };
        ctx.UpdateSubresource(in cb, _cbSilQuad);
        ctx.VSSetConstantBuffer(0, _cbSilQuad);
        ctx.PSSetConstantBuffer(0, _cbSilQuad);
        ctx.Draw(4, 0);
        ctx.PSSetShaderResource(0, null!);
    }

    public void CompositeOutline(
        ID3D11DeviceContext ctx,
        ID3D11RenderTargetView targetRtv,
        ID3D11DepthStencilView? restoreDsv,
        int width,
        int height,
        in OutlineParameters outline)
    {
        if (!_initialized || _device == null || _maskSrv == null || _vsOutline == null || _psOutline == null ||
            _fsVb == null || _cbOutline == null || _cbWork == null || width <= 0 || height <= 0)
        {
            return;
        }

        float thickness = MathF.Max(0f, outline.Thickness);
        float blurSigma = MathF.Max(0f, outline.Blur);
        if (thickness + blurSigma <= 0.001f || outline.Opacity <= 0.001f)
            return;

        ID3D11ShaderResourceView? outlineAlphaSrv = BuildDilatedAndBlurredOutlineAlpha(
            _device, ctx, width, height, thickness, blurSigma);
        if (outlineAlphaSrv == null)
            return;

        ctx.OMSetRenderTargets(targetRtv, (ID3D11DepthStencilView?)null);
        ctx.OMSetBlendState(_blendPremul, null, unchecked((int)0xFFFFFFFF));
        ctx.OMSetDepthStencilState(_dsDisabled, 0);
        ctx.RSSetState(_rsCullNone);

        ctx.IASetInputLayout(_layout);
        ctx.IASetVertexBuffer(0, _fsVb, Marshal.SizeOf<FsVertex>(), 0);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        ctx.VSSetShader(_vsOutline);
        ctx.PSSetShader(_psOutline);
        ctx.PSSetSampler(0, _samplerPoint);
        ctx.PSSetSampler(1, _samplerLinear);
        ctx.PSSetShaderResource(0, _maskSrv);
        ctx.PSSetShaderResource(1, outlineAlphaSrv);

        var cb = new CbScreenOutline
        {
            OutlineColor = new Vector4(
                SrgbToLinear(outline.Color.X),
                SrgbToLinear(outline.Color.Y),
                SrgbToLinear(outline.Color.Z),
                outline.Color.W),
            TexelAndSize = new Vector4(1f / width, 1f / height, thickness, blurSigma),
            Params = new Vector4(outline.Quality, outline.OutlineOnly ? 1f : 0f, outline.Opacity, 0f),
        };
        ctx.UpdateSubresource(in cb, _cbOutline);
        ctx.PSSetConstantBuffer(0, _cbOutline);
        ctx.Draw(4, 0);

        ctx.PSSetShaderResource(0, null!);
        ctx.PSSetShaderResource(1, null!);
        ctx.OMSetRenderTargets(targetRtv, restoreDsv);
    }

    private ID3D11ShaderResourceView? BuildDilatedAndBlurredOutlineAlpha(
        ID3D11Device device,
        ID3D11DeviceContext ctx,
        int width,
        int height,
        float thickness,
        float blurSigma)
    {
        if (_maskSrv == null || _cbWork == null || _csCopyMask == null || _csDilateSmall == null ||
            _csJfaSeed == null || _csJfaStep == null || _csJfaResolve == null || _csGaussianBlur == null)
        {
            return null;
        }

        EnsureWorkTargets(device, width, height);
        if (_dilatedUav == null || _dilatedSrv == null || _blurTempUav == null || _blurTempSrv == null)
            return null;

        // Unbind RTV/DSV so _maskSrv can be read in CS cleanly
        ctx.OMSetRenderTargets(0, Array.Empty<ID3D11RenderTargetView>(), null);

        int gx = (width + 7) / 8;
        int gy = (height + 7) / 8;
        float rcpW = 1f / Math.Max(1, width);
        float rcpH = 1f / Math.Max(1, height);

        var cb = new CbOutlineWork
        {
            Width = width,
            Height = height,
            RcpWidth = rcpW,
            RcpHeight = rcpH,
            Thickness = thickness,
        };

        ctx.CSSetConstantBuffer(0, _cbWork);
        ctx.CSSetSampler(0, _samplerLinear);

        // Stage 1: Build dilated silhouette alpha into _dilatedTex
        if (thickness <= 0.01f)
        {
            cb.StepOrRadius = 0;
            ctx.UpdateSubresource(in cb, _cbWork);
            ctx.CSSetShader(_csCopyMask);
            ctx.CSSetShaderResource(0, _maskSrv);
            ctx.CSSetShaderResource(1, null!);
            ctx.CSSetShaderResource(2, null!);
            ctx.CSSetUnorderedAccessView(0, _dilatedUav);
            ctx.CSSetUnorderedAccessView(1, null!);
            ctx.Dispatch(gx, gy, 1);
        }
        else if (thickness <= 2.5f)
        {
            cb.StepOrRadius = Math.Clamp((int)MathF.Ceiling(thickness), 1, 4);
            ctx.UpdateSubresource(in cb, _cbWork);
            ctx.CSSetShader(_csDilateSmall);
            ctx.CSSetShaderResource(0, _maskSrv);
            ctx.CSSetShaderResource(1, null!);
            ctx.CSSetShaderResource(2, null!);
            ctx.CSSetUnorderedAccessView(0, _dilatedUav);
            ctx.CSSetUnorderedAccessView(1, null!);
            ctx.Dispatch(gx, gy, 1);
        }
        else
        {
            EnsureJfaTargets(device, width, height);
            if (_jfaUavA == null || _jfaSrvA == null || _jfaUavB == null || _jfaSrvB == null)
            {
                ClearComputeBindings(ctx);
                return null;
            }

            // Seed A
            cb.StepOrRadius = 1;
            ctx.UpdateSubresource(in cb, _cbWork);
            ctx.CSSetShader(_csJfaSeed);
            ctx.CSSetShaderResource(0, _maskSrv);
            ctx.CSSetShaderResource(1, null!);
            ctx.CSSetShaderResource(2, null!);
            ctx.CSSetUnorderedAccessView(0, null!);
            ctx.CSSetUnorderedAccessView(1, _jfaUavA);
            ctx.Dispatch(gx, gy, 1);

            int maxRad = Math.Max(1, (int)MathF.Ceiling(thickness));
            int startStep = 1;
            while (startStep * 2 <= maxRad) startStep *= 2;

            ctx.CSSetShader(_csJfaStep);
            ctx.CSSetShaderResource(0, null!);
            ID3D11ShaderResourceView readSrv = _jfaSrvA;
            ID3D11UnorderedAccessView writeUav = _jfaUavB;
            ID3D11ShaderResourceView jfaResultSrv = _jfaSrvA;

            for (int step = startStep; step >= 1; step >>= 1)
            {
                cb.StepOrRadius = step;
                ctx.UpdateSubresource(in cb, _cbWork);
                ctx.CSSetUnorderedAccessView(1, null!);
                ctx.CSSetShaderResource(1, readSrv);
                ctx.CSSetUnorderedAccessView(1, writeUav);
                ctx.Dispatch(gx, gy, 1);

                bool wroteB = ReferenceEquals(writeUav, _jfaUavB);
                jfaResultSrv = wroteB ? _jfaSrvB : _jfaSrvA;
                (readSrv, writeUav) = wroteB ? (_jfaSrvB, _jfaUavA) : (_jfaSrvA, _jfaUavB);
            }

            // Resolve Euclidean distance -> smooth anti-aliased alpha in _dilatedTex
            cb.StepOrRadius = 0;
            ctx.UpdateSubresource(in cb, _cbWork);
            ctx.CSSetShader(_csJfaResolve);
            ctx.CSSetUnorderedAccessView(1, null!);
            ctx.CSSetShaderResource(0, _maskSrv);
            ctx.CSSetShaderResource(1, jfaResultSrv);
            ctx.CSSetUnorderedAccessView(0, _dilatedUav);
            ctx.Dispatch(gx, gy, 1);
        }

        // Stage 2: Exact separable Gaussian blur ping-ponging _dilatedTex <-> _blurTempTex
        if (blurSigma > 0.01f)
        {
            int passes;
            float sigmaPass;
            if (blurSigma <= 24f)
            {
                passes = 1;
                sigmaPass = blurSigma;
            }
            else if (blurSigma <= 48f)
            {
                passes = 2;
                sigmaPass = blurSigma / MathF.Sqrt(2f);
            }
            else
            {
                passes = 4;
                sigmaPass = blurSigma * 0.5f;
            }

            int blurRadius = Math.Clamp((int)MathF.Ceiling(sigmaPass * 2.5f), 1, 125);
            float invTwoSigmaSq = 1f / MathF.Max(2f * sigmaPass * sigmaPass, 1e-4f);

            cb.StepOrRadius = blurRadius;
            cb.InvTwoSigmaSq = invTwoSigmaSq;

            ctx.CSSetShader(_csGaussianBlur);
            ctx.CSSetShaderResource(0, null!);
            ctx.CSSetShaderResource(1, null!);
            ctx.CSSetUnorderedAccessView(1, null!);

            for (int p = 0; p < passes; p++)
            {
                // Horizontal: _dilatedSrv -> _blurTempUav
                cb.AxisX = 1f;
                cb.AxisY = 0f;
                ctx.UpdateSubresource(in cb, _cbWork);
                ctx.CSSetUnorderedAccessView(0, null!);
                ctx.CSSetShaderResource(2, _dilatedSrv);
                ctx.CSSetUnorderedAccessView(0, _blurTempUav);
                ctx.Dispatch(gx, gy, 1);

                // Vertical: _blurTempSrv -> _dilatedUav
                cb.AxisX = 0f;
                cb.AxisY = 1f;
                ctx.UpdateSubresource(in cb, _cbWork);
                ctx.CSSetUnorderedAccessView(0, null!);
                ctx.CSSetShaderResource(2, _blurTempSrv);
                ctx.CSSetUnorderedAccessView(0, _dilatedUav);
                ctx.Dispatch(gx, gy, 1);
            }
        }

        ClearComputeBindings(ctx);
        return _dilatedSrv;
    }

    private static void ClearComputeBindings(ID3D11DeviceContext ctx)
    {
        ctx.CSSetUnorderedAccessViews(0, new ID3D11UnorderedAccessView[] { null!, null! });
        ctx.CSSetShaderResources(0, new ID3D11ShaderResourceView[] { null!, null!, null! });
        ctx.CSSetSampler(0, null!);
        ctx.CSSetConstantBuffer(0, null);
        ctx.CSSetShader(null);
    }

    public ID3D11RenderTargetView? MaskRtv => _maskRtv;

    private void EnsureMaskTarget(ID3D11Device device, int width, int height)
    {
        if (_maskTex != null && _maskWidth == width && _maskHeight == height)
            return;

        DisposeMaskTarget();
        _maskTex = device.CreateTexture2D(new Texture2DDescription
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R8G8B8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        });
        _maskRtv = device.CreateRenderTargetView(_maskTex);
        _maskSrv = device.CreateShaderResourceView(_maskTex);
        _maskWidth = width;
        _maskHeight = height;
    }

    private void EnsureWorkTargets(ID3D11Device device, int width, int height)
    {
        if (_dilatedTex != null && _blurTempTex != null && _workWidth == width && _workHeight == height)
            return;

        DisposeWorkTargets();
        var desc = new Texture2DDescription
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R16_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.UnorderedAccess | BindFlags.ShaderResource,
        };
        _dilatedTex = device.CreateTexture2D(desc);
        _dilatedUav = device.CreateUnorderedAccessView(_dilatedTex);
        _dilatedSrv = device.CreateShaderResourceView(_dilatedTex);

        _blurTempTex = device.CreateTexture2D(desc);
        _blurTempUav = device.CreateUnorderedAccessView(_blurTempTex);
        _blurTempSrv = device.CreateShaderResourceView(_blurTempTex);

        _workWidth = width;
        _workHeight = height;
    }

    private void EnsureJfaTargets(ID3D11Device device, int width, int height)
    {
        if (_jfaTexA != null && _jfaTexB != null && _jfaWidth == width && _jfaHeight == height)
            return;

        DisposeJfaTargets();
        var desc = new Texture2DDescription
        {
            Width = width,
            Height = height,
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

        _jfaWidth = width;
        _jfaHeight = height;
    }

    private void DisposeWorkTargets()
    {
        _dilatedUav?.Dispose(); _dilatedUav = null;
        _dilatedSrv?.Dispose(); _dilatedSrv = null;
        _dilatedTex?.Dispose(); _dilatedTex = null;
        _blurTempUav?.Dispose(); _blurTempUav = null;
        _blurTempSrv?.Dispose(); _blurTempSrv = null;
        _blurTempTex?.Dispose(); _blurTempTex = null;
        _workWidth = 0;
        _workHeight = 0;
    }

    private void DisposeJfaTargets()
    {
        _jfaUavA?.Dispose(); _jfaUavA = null;
        _jfaSrvA?.Dispose(); _jfaSrvA = null;
        _jfaTexA?.Dispose(); _jfaTexA = null;
        _jfaUavB?.Dispose(); _jfaUavB = null;
        _jfaSrvB?.Dispose(); _jfaSrvB = null;
        _jfaTexB?.Dispose(); _jfaTexB = null;
        _jfaWidth = 0;
        _jfaHeight = 0;
    }

    private void DisposeMaskTarget()
    {
        DisposeWorkTargets();
        DisposeJfaTargets();
        _maskSrv?.Dispose(); _maskSrv = null;
        _maskRtv?.Dispose(); _maskRtv = null;
        _maskTex?.Dispose(); _maskTex = null;
        _maskWidth = 0;
        _maskHeight = 0;
    }

    private static float SrgbToLinear(float x)
    {
        x = MathF.Max(0f, x);
        return x <= 0.04045f ? x / 12.92f : MathF.Pow((x + 0.055f) / 1.055f, 2.4f);
    }

    private void ReleaseResources()
    {
        DisposeMaskTarget();
        _rsCullNone?.Dispose(); _rsCullNone = null;
        _dsDisabled?.Dispose(); _dsDisabled = null;
        _dsReadOnly?.Dispose(); _dsReadOnly = null;
        _blendPremul?.Dispose(); _blendPremul = null;
        _samplerLinear?.Dispose(); _samplerLinear = null;
        _samplerPoint?.Dispose(); _samplerPoint = null;
        _cbSilQuad?.Dispose(); _cbSilQuad = null;
        _cbWork?.Dispose(); _cbWork = null;
        _cbOutline?.Dispose(); _cbOutline = null;
        _quadVb?.Dispose(); _quadVb = null;
        _fsVb?.Dispose(); _fsVb = null;
        _layout?.Dispose(); _layout = null;
        _csGaussianBlur?.Dispose(); _csGaussianBlur = null;
        _csJfaResolve?.Dispose(); _csJfaResolve = null;
        _csJfaStep?.Dispose(); _csJfaStep = null;
        _csJfaSeed?.Dispose(); _csJfaSeed = null;
        _csDilateSmall?.Dispose(); _csDilateSmall = null;
        _csCopyMask?.Dispose(); _csCopyMask = null;
        _psSilQuad?.Dispose(); _psSilQuad = null;
        _vsSilQuad?.Dispose(); _vsSilQuad = null;
        _psOutline?.Dispose(); _psOutline = null;
        _vsOutline?.Dispose(); _vsOutline = null;
        _device = null;
        _devicePtr = IntPtr.Zero;
        _initialized = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseResources();
    }
}
