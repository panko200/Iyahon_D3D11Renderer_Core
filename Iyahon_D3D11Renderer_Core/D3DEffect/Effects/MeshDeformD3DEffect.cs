using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Iyahon_D3D11Renderer_Core.D3DEffect.MeshDeform;
using Iyahon_D3D11Renderer_Core.Lighting;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.Effects;

/// <summary>
/// 2Dレイヤー用の3Dメッシュ変形（Lattice FFD）エフェクト。
/// 分割グリッドの各頂点を3Dラティスで変位させ、Z軸立体変形＋PBR陰影を描画する。
/// </summary>
public sealed class MeshDeformD3DEffect : IOitCapableD3DEffect
{
    public string Name => "3Dメッシュ変形";
    public string Category => "3Dオブジェクト";

    public Lattice3DData Lattice { get; set; }
    public int Subdivide { get; set; } = 24;
    public float LightIntensity { get; set; } = 0.5f;

    [StructLayout(LayoutKind.Sequential)]
    private struct MeshDeformVertex
    {
        public Vector3 Position;
        public Vector2 TexCoord;
        public Vector3 Normal;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MeshDeformCb
    {
        public Matrix4x4 WorldMatrix;    // 64
        public Matrix4x4 ViewProjMatrix; // 64 -> 128
        public Matrix4x4 NormalMatrix;   // 64 -> 192
        public float HalfWidth;          // 4
        public float HalfHeight;         // 4
        public float Opacity;            // 4
        public float AlphaThreshold;     // 4  -> 208
        public float LightIntensity;     // 4
        public float AlphaMax;           // 4
        public float _pad0;              // 4
        public float _pad1;              // 4  -> 224
        public Vector4 MaterialParams;   // 16 -> 240
        public Vector4 TintColor;        // 16 -> 256
        public Vector4 EmissiveColor;    // 16 -> 272
        public Vector4 DetailParams;     // 16 -> 288 bytes (16x)
    }

    private bool _initialized;
    private IntPtr _devicePointer = IntPtr.Zero;
    private ID3D11VertexShader? _vs;
    private ID3D11PixelShader? _psOpaque;
    private ID3D11PixelShader? _psSemiTrans;
    private ID3D11PixelShader? _psOit;
    private ID3D11PixelShader? _psDepthOnly;
    private ID3D11InputLayout? _inputLayout;
    private ID3D11Buffer? _vertexBuffer;
    private ID3D11Buffer? _indexBuffer;
    private ID3D11Buffer? _cbBuffer;
    private ID3D11SamplerState? _sampler;
    private ID3D11SamplerState? _detailSampler;
    private int _builtSubdivide = -1;
    private int _indexCount;
    private MeshDeformVertex[] _cpuVerts = Array.Empty<MeshDeformVertex>();

    internal const string ShaderSource = @"
cbuffer MeshDeformCb : register(b0)
{
    row_major float4x4 WorldMatrix;
    row_major float4x4 ViewProjMatrix;
    row_major float4x4 NormalMatrix;
    float HalfWidth;
    float HalfHeight;
    float Opacity;
    float AlphaThreshold;
    float LightIntensity;
    float AlphaMax;
    float _pad0;
    float _pad1;
    float4 MaterialParams;
    float4 TintColor;
    float4 EmissiveColor;
    float4 DetailParams;
};
" + LightingShaderCode.HlslCode + @"

struct VSInput  { float3 Pos : POSITION; float2 UV : TEXCOORD0; float3 Norm : NORMAL; };
struct PSInput  { float4 Pos : SV_POSITION; float2 UV : TEXCOORD0; float3 Norm : TEXCOORD1; float Op : TEXCOORD2; float3 WorldPos : TEXCOORD3; };

struct OITOutput
{
    float4 Accum  : SV_Target0;
    float  Reveal : SV_Target1;
};

Texture2D    gTex          : register(t0);
Texture2D    gNormalMap    : register(t1);
Texture2D    gRoughMetal   : register(t6);
SamplerState gSampler      : register(s0);
SamplerState gDetailSampler: register(s4);

PSInput VS_MeshDeform(VSInput input)
{
    PSInput o;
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
    o.Norm = normalize(mul(float4(input.Norm, 0.0), NormalMatrix).xyz);
    o.Op = Opacity;
    o.WorldPos = worldPos.xyz;
    return o;
}

float3 AlignMeshDeformNormal(float3 n, float3 worldPos, float3 V)
{
    float3 gN = cross(ddx(worldPos), ddy(worldPos));
    float gLenSq = dot(gN, gN);
    if (gLenSq > 1e-12)
    {
        gN *= rsqrt(gLenSq);
        if (dot(gN, V) < 0.0) gN = -gN;
        if (dot(n, gN) < 0.0) n = -n;
    }
    else if (dot(n, V) < 0.0)
    {
        n = -n;
    }
    return n;
}

float4 ApplyMeshDeformLighting(
    float4 c,
    PSInput input,
    out float3 outAlbedoLin,
    out float3 outNormal,
    out float outRough,
    out float outMetal,
    out float outClearcoat)
{
    float a = c.a;
    float3 straightSrgb = (a > 1e-5) ? (c.rgb / a) : float3(0.0, 0.0, 0.0);
    float3 albedoLinear = SrgbToLinearUnclamped(straightSrgb) * TintColor.rgb;
    bool isUnlit = (MaterialParams.w < -0.5);
    float roughness = (MaterialParams.w > 0.5) ? MaterialParams.y : DefaultRoughness;
    float metallic = (MaterialParams.w > 0.5) ? MaterialParams.x : 0.0;
    float clearcoat = (MaterialParams.w > 0.5) ? MaterialParams.z : 0.0;

    float2 dUv = input.UV * max(DetailParams.w, 0.001);
    float3 n = normalize(input.Norm);
    float3 V = CameraWorldPosAndPageSize.xyz - input.WorldPos;
    float vLenSq = dot(V, V);
    V = (vLenSq > 1e-6) ? (V * rsqrt(vLenSq)) : float3(0.0, 0.0, -1.0);
    n = AlignMeshDeformNormal(n, input.WorldPos, V);

    if (!isUnlit && DetailParams.y > 0.5)
    {
        n = PerturbNormalCotangent(n, input.WorldPos, dUv, gNormalMap.SampleLevel(gDetailSampler, dUv, 0), DetailParams.x);
    }
    if (!isUnlit && DetailParams.z > 0.5)
    {
        ApplyRoughMetalSample(gRoughMetal.SampleLevel(gDetailSampler, dUv, 0), DetailParams.z, roughness, metallic);
    }

    float3 litLinear;
    if (isUnlit)
        litLinear = albedoLinear;
    else if (UseSimpleLight > 0.5)
        litLinear = CalcSimpleLgtPbrEx(albedoLinear, n, input.WorldPos, metallic, roughness, clearcoat, LightIntensity);
    else
        litLinear = CalcDynamicLgtPbrEx(albedoLinear, n, input.WorldPos, input.Pos.xy, metallic, roughness, clearcoat);

    if (EmissiveColor.w > 0.0 && (isUnlit || WbParams0.x < 0.5 || WbParams0.z < 0.5))
        litLinear += EmissiveColor.rgb * EmissiveColor.w;

    outAlbedoLin = albedoLinear;
    outNormal = n;
    outRough = roughness;
    outMetal = metallic;
    outClearcoat = clearcoat;
    return float4(litLinear * a, a);
}

OpaqueMrtOutput PS_MeshDeform(PSInput input)
{
    float4 c = gTex.Sample(gSampler, input.UV);
    c *= input.Op * TintColor.a;
    clip(c.a - AlphaThreshold);
    float3 albedoLin, n;
    float r, m, cc;
    float4 col = ApplyMeshDeformLighting(c, input, albedoLin, n, r, m, cc);
    return PackOpaqueMrt(col, n, albedoLin, r, m, cc);
}

float4 PS_MeshDeform_SemiTrans(PSInput input) : SV_Target
{
    float4 c = gTex.Sample(gSampler, input.UV);
    c *= input.Op * TintColor.a;
    clip(c.a - 0.004);
    clip(0.999 - c.a);
    float3 albedoLin, n;
    float r, m, cc;
    return ApplyMeshDeformLighting(c, input, albedoLin, n, r, m, cc);
}

OITOutput PS_MeshDeform_OIT(PSInput input)
{
    float4 c = gTex.Sample(gSampler, input.UV);
    c *= input.Op * TintColor.a;
    clip(c.a - 0.004);
    clip(0.999 - c.a);

    float3 albedoLin, n;
    float r, m, cc;
    c = ApplyMeshDeformLighting(c, input, albedoLin, n, r, m, cc);

    float z = input.Pos.z;
    float weight = clamp(
        pow(min(1.0, c.a * 10.0) + 0.01, 3.0) *
        1e8 * pow(1.0 - z * 0.9, 3.0),
        1e-2, 3e3
    );

    OITOutput o;
    o.Accum = float4(c.rgb, c.a) * weight;
    o.Reveal = c.a;
    return o;
}

void PS_MeshDeform_DepthOnly(PSInput input)
{
    float4 c = gTex.Sample(gSampler, input.UV);
    c *= input.Op * TintColor.a;
    clip(c.a - AlphaThreshold);
    clip(AlphaMax - c.a);
}
";

    public void Initialize(ID3D11Device device, ID3D11DeviceContext ctx)
    {
        if (_initialized && _devicePointer == device.NativePointer) return;
        if (_initialized) Dispose();

        try
        {
            var vsBytes = ShaderBytecodeCache.GetOrCompile("MeshDeform_VS", ShaderSource, "VS_MeshDeform", "vs_5_0", "mesh_deform_shader");
            var psOpaqueBytes = ShaderBytecodeCache.GetOrCompile("MeshDeform_PS_Opaque", ShaderSource, "PS_MeshDeform", "ps_5_0", "mesh_deform_shader");
            var psSemiBytes = ShaderBytecodeCache.GetOrCompile("MeshDeform_PS_Semi", ShaderSource, "PS_MeshDeform_SemiTrans", "ps_5_0", "mesh_deform_shader");
            var psOitBytes = ShaderBytecodeCache.GetOrCompile("MeshDeform_PS_OIT", ShaderSource, "PS_MeshDeform_OIT", "ps_5_0", "mesh_deform_shader");
            var psDepthBytes = ShaderBytecodeCache.GetOrCompile("MeshDeform_PS_Depth", ShaderSource, "PS_MeshDeform_DepthOnly", "ps_5_0", "mesh_deform_shader");

            if (vsBytes == null || psOpaqueBytes == null || psSemiBytes == null || psOitBytes == null || psDepthBytes == null)
                return;

            _vs = device.CreateVertexShader(vsBytes);
            var inputElements = new[]
            {
                new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float,   12, 0),
                new InputElementDescription("NORMAL",   0, Format.R32G32B32_Float, 20, 0),
            };
            _inputLayout = device.CreateInputLayout(inputElements, vsBytes);

            _psOpaque = device.CreatePixelShader(psOpaqueBytes);
            _psSemiTrans = device.CreatePixelShader(psSemiBytes);
            _psOit = device.CreatePixelShader(psOitBytes);
            _psDepthOnly = device.CreatePixelShader(psDepthBytes);

            _cbBuffer = device.CreateBuffer(new BufferDescription(
                Marshal.SizeOf<MeshDeformCb>(), BindFlags.ConstantBuffer));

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

            EnsureGridBuffers(device, Math.Clamp(Subdivide, 4, 64));

            _devicePointer = device.NativePointer;
            _initialized = true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Iyahon_D3D11Renderer_Core] MeshDeformD3DEffect Initialize エラー: {ex.Message}");
            Dispose();
        }
    }

    private unsafe void EnsureGridBuffers(ID3D11Device device, int subdiv)
    {
        if (_builtSubdivide == subdiv && _vertexBuffer != null && _indexBuffer != null)
            return;

        _vertexBuffer?.Dispose();
        _indexBuffer?.Dispose();

        int rowVerts = subdiv + 1;
        int vertCount = rowVerts * rowVerts;
        int vertStride = Marshal.SizeOf<MeshDeformVertex>();
        _cpuVerts = new MeshDeformVertex[vertCount];
        _vertexBuffer = device.CreateBuffer(new BufferDescription(
            vertStride * vertCount, BindFlags.VertexBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));

        var indices = new ushort[subdiv * subdiv * 6];
        int k = 0;
        for (int y = 0; y < subdiv; y++)
        {
            int r0 = y * rowVerts;
            int r1 = (y + 1) * rowVerts;
            for (int x = 0; x < subdiv; x++)
            {
                indices[k++] = (ushort)(r0 + x);
                indices[k++] = (ushort)(r1 + x);
                indices[k++] = (ushort)(r0 + x + 1);

                indices[k++] = (ushort)(r0 + x + 1);
                indices[k++] = (ushort)(r1 + x);
                indices[k++] = (ushort)(r1 + x + 1);
            }
        }
        _indexCount = indices.Length;

        fixed (ushort* pi = indices)
        {
            _indexBuffer = device.CreateBuffer(
                new BufferDescription(sizeof(ushort) * indices.Length, BindFlags.IndexBuffer),
                new SubresourceData((IntPtr)pi, sizeof(ushort) * indices.Length));
        }

        _builtSubdivide = subdiv;
    }

    private unsafe void UpdateVertexGrid(ID3D11DeviceContext ctx, int subdiv, float texW, float texH)
    {
        int rowVerts = subdiv + 1;
        float refZ = 0.5f * (texW + texH);
        var lattice = Lattice;
        bool active = Lattice3DSolver.HasAnyNonZeroOffset(in lattice);

        float invSub = 1f / subdiv;
        float eps = MathF.Min(0.01f, 0.25f * invSub);

        for (int iy = 0; iy < rowVerts; iy++)
        {
            float v = iy * invSub;
            for (int ix = 0; ix < rowVerts; ix++)
            {
                float u = ix * invSub;
                Vector3 pos;
                Vector3 norm;

                if (!active)
                {
                    pos = new Vector3(u - 0.5f, v - 0.5f, 0f);
                    norm = new Vector3(0f, 0f, -1f);
                }
                else
                {
                    Vector3 d = Lattice3DSolver.EvaluateDisplacementFraction(in lattice, u, v, 0.5f);
                    pos = new Vector3((u - 0.5f) + d.X, (v - 0.5f) + d.Y, d.Z * refZ);

                    float u0 = MathF.Max(0f, u - eps);
                    float u1 = MathF.Min(1f, u + eps);
                    float v0 = MathF.Max(0f, v - eps);
                    float v1 = MathF.Min(1f, v + eps);

                    Vector3 dU0 = Lattice3DSolver.EvaluateDisplacementFraction(in lattice, u0, v, 0.5f);
                    Vector3 dU1 = Lattice3DSolver.EvaluateDisplacementFraction(in lattice, u1, v, 0.5f);
                    Vector3 dV0 = Lattice3DSolver.EvaluateDisplacementFraction(in lattice, u, v0, 0.5f);
                    Vector3 dV1 = Lattice3DSolver.EvaluateDisplacementFraction(in lattice, u, v1, 0.5f);

                    Vector3 dpduPix = new(((u1 - u0) + (dU1.X - dU0.X)) * texW, (dU1.Y - dU0.Y) * texH, (dU1.Z - dU0.Z) * refZ);
                    Vector3 dpdvPix = new((dV1.X - dV0.X) * texW, ((v1 - v0) + (dV1.Y - dV0.Y)) * texH, (dV1.Z - dV0.Z) * refZ);

                    Vector3 nPix = Vector3.Cross(dpdvPix, dpduPix);
                    float lenSq = nPix.LengthSquared();
                    if (lenSq > 1e-10f)
                    {
                        // Pre-multiply X/Y by texW/texH so NormalMatrix (= inverse(transpose(S(W,H,1))) = S(1/W,1/H,1)) restores nPix direction.
                        Vector3 scaled = new(nPix.X * texW, nPix.Y * texH, nPix.Z);
                        float sLenSq = scaled.LengthSquared();
                        norm = sLenSq > 1e-12f ? scaled / MathF.Sqrt(sLenSq) : new Vector3(0f, 0f, -1f);
                    }
                    else
                    {
                        norm = new Vector3(0f, 0f, -1f);
                    }
                }

                _cpuVerts[iy * rowVerts + ix] = new MeshDeformVertex
                {
                    Position = pos,
                    TexCoord = new Vector2(u, v),
                    Normal = norm,
                };
            }
        }

        ctx.Map(_vertexBuffer!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None, out var mapped);
        try
        {
            var src = MemoryMarshal.AsBytes(_cpuVerts.AsSpan());
            var dst = new Span<byte>(mapped.DataPointer.ToPointer(), src.Length);
            src.CopyTo(dst);
        }
        finally
        {
            ctx.Unmap(_vertexBuffer!, 0);
        }
    }

    public void ComputeDeformedLocalBounds(float texW, float texH, out Vector3 min, out Vector3 max)
    {
        var lattice = Lattice;
        float w = MathF.Max(1f, texW);
        float h = MathF.Max(1f, texH);
        float refZ = 0.5f * (w + h);

        if (!Lattice3DSolver.HasAnyNonZeroOffset(in lattice))
        {
            min = new Vector3(-0.5f, -0.5f, -1f);
            max = new Vector3(0.5f, 0.5f, 1f);
            return;
        }

        min = new Vector3(-0.5f, -0.5f, -1f);
        max = new Vector3(0.5f, 0.5f, 1f);
        const int Samples = 6;
        for (int iy = 0; iy <= Samples; iy++)
        {
            float v = (float)iy / Samples;
            for (int ix = 0; ix <= Samples; ix++)
            {
                float u = (float)ix / Samples;
                Vector3 d = Lattice3DSolver.EvaluateDisplacementFraction(in lattice, u, v, 0.5f);
                var p = new Vector3((u - 0.5f) + d.X, (v - 0.5f) + d.Y, d.Z * refZ);
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
        }
    }

    public void Render(
        ID3D11DeviceContext ctx,
        ID3D11Device device,
        ID3D11ShaderResourceView inputSrv,
        D3DRenderContext renderContext)
    {
        if (!_initialized || _vs == null || _psOpaque == null) return;

        int subdiv = Math.Clamp(Subdivide, 4, 64);
        EnsureGridBuffers(device, subdiv);
        UpdateVertexGrid(ctx, subdiv, MathF.Max(1f, renderContext.TextureWidth), MathF.Max(1f, renderContext.TextureHeight));

        float alphaMin = renderContext.AlphaThreshold;
        float alphaMax = 2.0f;
        ID3D11PixelShader activePs;
        if (renderContext.IsShadowPass)
        {
            activePs = _psDepthOnly!;
        }
        else if (renderContext.IsOitPass)
        {
            activePs = _psOit!;
        }
        else if (renderContext.IsDepthOnlyPass && renderContext.IsSemiTransPass)
        {
            activePs = _psDepthOnly!;
            alphaMin = 0.004f;
            alphaMax = 0.999f;
        }
        else if (renderContext.IsSemiTransPass)
        {
            activePs = _psSemiTrans!;
        }
        else
        {
            activePs = _psOpaque!;
        }

        var mat = renderContext.Material;
        bool hasMat = mat.Enabled;
        var cb = new MeshDeformCb
        {
            WorldMatrix = renderContext.WorldMatrix,
            ViewProjMatrix = renderContext.ViewProjectionMatrix,
            NormalMatrix = renderContext.NormalMatrix,
            HalfWidth = renderContext.HalfScreenWidth,
            HalfHeight = renderContext.HalfScreenHeight,
            Opacity = renderContext.Opacity,
            AlphaThreshold = alphaMin,
            LightIntensity = LightIntensity,
            AlphaMax = alphaMax,
            MaterialParams = renderContext.DisableLighting
                ? new Vector4(mat.Metallic, mat.Roughness, mat.Clearcoat, -1f)
                : (hasMat ? new Vector4(mat.Metallic, mat.Roughness, mat.Clearcoat, 1f) : Vector4.Zero),
            TintColor = hasMat ? mat.TintColor : Vector4.One,
            EmissiveColor = hasMat ? mat.EmissiveColor : Vector4.Zero,
            DetailParams = hasMat
                ? new Vector4(
                    mat.NormalStrength,
                    renderContext.NormalMapSrv != null ? 1f : 0f,
                    renderContext.RoughnessMapSrv != null ? 2f : 0f,
                    mat.UvScale > 0f ? mat.UvScale : 1f)
                : new Vector4(1f, 0f, 0f, 1f),
        };
        ctx.UpdateSubresource(in cb, _cbBuffer!);

        ctx.IASetInputLayout(_inputLayout);
        ctx.IASetVertexBuffer(0, _vertexBuffer!, Marshal.SizeOf<MeshDeformVertex>(), 0);
        ctx.IASetIndexBuffer(_indexBuffer!, Format.R16_UInt, 0);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        ctx.VSSetShader(_vs);
        ctx.PSSetShader(activePs);
        ctx.VSSetConstantBuffer(0, _cbBuffer);
        ctx.PSSetConstantBuffer(0, _cbBuffer);
        ctx.PSSetSampler(0, _sampler);
        ctx.PSSetSampler(4, _detailSampler);
        ctx.PSSetShaderResource(0, inputSrv);
        ctx.PSSetShaderResource(1, renderContext.NormalMapSrv!);
        ctx.PSSetShaderResource(6, renderContext.RoughnessMapSrv!);

        ctx.DrawIndexed(_indexCount, 0, 0);

        ctx.PSSetShaderResource(1, null!);
        ctx.PSSetShaderResource(6, null!);
    }

    public void Dispose()
    {
        _vs?.Dispose(); _vs = null;
        _psOpaque?.Dispose(); _psOpaque = null;
        _psSemiTrans?.Dispose(); _psSemiTrans = null;
        _psOit?.Dispose(); _psOit = null;
        _psDepthOnly?.Dispose(); _psDepthOnly = null;
        _inputLayout?.Dispose(); _inputLayout = null;
        _vertexBuffer?.Dispose(); _vertexBuffer = null;
        _indexBuffer?.Dispose(); _indexBuffer = null;
        _cbBuffer?.Dispose(); _cbBuffer = null;
        _sampler?.Dispose(); _sampler = null;
        _detailSampler?.Dispose(); _detailSampler = null;
        _builtSubdivide = -1;
        _devicePointer = IntPtr.Zero;
        _initialized = false;
    }
}
