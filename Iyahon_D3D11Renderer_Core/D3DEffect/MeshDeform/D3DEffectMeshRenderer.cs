using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Iyahon_D3D11Renderer_Core.Lighting;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modeling;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modifiers;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.MeshDeform;

internal interface IEffectLocalBoundsProvider
{
    bool TryGetDeformedLocalBounds(out Vector3 min, out Vector3 max);
}

/// <summary>
/// 任意の EditableMesh を ID3DEffect コンテキスト上で高速に D3D11 描画するための共有メッシュレンダラー＆ビルダー。
/// 2Dレイヤー、立方体、球、ソリッド押し出しメッシュとモディファイア／ラティス変形に対応する。
/// </summary>
internal sealed class D3DEffectMeshRenderer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct EffectMeshVertex
    {
        public Vector3 Position;
        public Vector2 TexCoord;
        public Vector3 Normal;
        public Vector4 Color;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EffectMeshCb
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
        public float Attenuation;        // 4
        public int SideMode;             // 4  -> 224 (0=Tex, 1=ExtrudeImageSide, 2=ExtrudeSolidSide)
        public Vector4 SideColor;        // 16 -> 240
        public Vector4 MaterialParams;   // 16 -> 256
        public Vector4 TintColor;        // 16 -> 272
        public Vector4 EmissiveColor;    // 16 -> 288
        public Vector4 DetailParams;     // 16 -> 304
        public float ShapeAlphaThreshold;// 4
        public float FillAlpha;          // 4
        public float _pad0;              // 4
        public float _pad1;              // 4  -> 320 bytes (16x)
    }

    // ASCII only for D3DCompile compatibility
    internal const string ShaderSource = @"
cbuffer EffectMeshCb : register(b0)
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
    float Attenuation;
    int SideMode;
    float4 SideColor;
    float4 MaterialParams;
    float4 TintColor;
    float4 EmissiveColor;
    float4 DetailParams;
    float ShapeAlphaThreshold;
    float FillAlpha;
    float _pad0;
    float _pad1;
};
" + LightingShaderCode.HlslCode + @"

struct VSInput  { float3 Pos : POSITION; float2 UV : TEXCOORD0; float3 Norm : NORMAL; float4 Col : COLOR; };
struct PSInput  { float4 Pos : SV_POSITION; float2 UV : TEXCOORD0; float3 Norm : TEXCOORD1; float4 Col : COLOR; float Op : TEXCOORD2; float3 WorldPos : TEXCOORD3; };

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

PSInput VS_EffectMesh(VSInput input)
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
    o.Col = input.Col;
    o.Op = Opacity;
    o.WorldPos = worldPos.xyz;
    return o;
}

float3 AlignEffectMeshNormal(float3 n, float3 worldPos, float3 V)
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

float4 SampleSurfaceStraightAndAlpha(PSInput input, out float3 straightSrgb, out float outAlpha)
{
    if (SideMode == 2)
    {
        straightSrgb = SideColor.rgb * input.Col.rgb;
        outAlpha = saturate(SideColor.a * input.Op * TintColor.a);
        return float4(straightSrgb * outAlpha, outAlpha);
    }
    if (SideMode == 1)
    {
        float4 c = gTex.SampleLevel(gSampler, input.UV, 0);
        straightSrgb = (c.a > 1e-4) ? (c.rgb / c.a) : c.rgb;
        straightSrgb *= input.Col.rgb;
        outAlpha = saturate(input.Op * TintColor.a);
        return float4(straightSrgb * outAlpha, outAlpha);
    }
    float4 tex = gTex.Sample(gSampler, input.UV);
    float srcA = tex.a;
    if (FillAlpha > 0.5)
    {
        if (srcA < ShapeAlphaThreshold)
        {
            straightSrgb = float3(0.0, 0.0, 0.0);
            outAlpha = 0.0;
            return float4(0.0, 0.0, 0.0, 0.0);
        }
        straightSrgb = ((srcA > 1e-4) ? (tex.rgb / srcA) : tex.rgb) * input.Col.rgb;
        outAlpha = saturate(input.Op * TintColor.a);
        return float4(straightSrgb * outAlpha, outAlpha);
    }
    if (ShapeAlphaThreshold > 0.0 && srcA < ShapeAlphaThreshold)
    {
        straightSrgb = float3(0.0, 0.0, 0.0);
        outAlpha = 0.0;
        return float4(0.0, 0.0, 0.0, 0.0);
    }
    float a = saturate(srcA * input.Op * TintColor.a);
    straightSrgb = (srcA > 1e-5) ? (tex.rgb / srcA) : float3(0.0, 0.0, 0.0);
    straightSrgb *= input.Col.rgb;
    outAlpha = a;
    return float4(straightSrgb * a, a);
}

float4 ApplyEffectMeshLighting(
    float3 straightSrgb,
    float a,
    PSInput input,
    out float3 outAlbedoLin,
    out float3 outNormal,
    out float outRough,
    out float outMetal,
    out float outClearcoat)
{
    float3 albedoLinear = SrgbToLinearUnclamped(straightSrgb) * TintColor.rgb;
    bool isUnlit = (MaterialParams.w < -0.5);
    float roughness = (MaterialParams.w > 0.5) ? MaterialParams.y : clamp(DefaultRoughness * 0.85, 0.15, 0.90);
    float metallic = (MaterialParams.w > 0.5) ? MaterialParams.x : 0.0;
    float clearcoat = (MaterialParams.w > 0.5) ? MaterialParams.z : 0.0;

    float2 dUv = input.UV * max(DetailParams.w, 0.001);
    float3 n = normalize(input.Norm);
    float3 V = CameraWorldPosAndPageSize.xyz - input.WorldPos;
    float vLenSq = dot(V, V);
    V = (vLenSq > 1e-6) ? (V * rsqrt(vLenSq)) : float3(0.0, 0.0, -1.0);
    n = AlignEffectMeshNormal(n, input.WorldPos, V);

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
    {
        litLinear = albedoLinear;
    }
    else
    {
        if (UseSimpleLight > 0.5)
            litLinear = CalcSimpleLgtPbrEx(albedoLinear, n, input.WorldPos, metallic, roughness, clearcoat, LightIntensity);
        else
            litLinear = CalcDynamicLgtPbrEx(albedoLinear, n, input.WorldPos, input.Pos.xy, metallic, roughness, clearcoat);

        if (SideMode == 1)
        {
            float sideFade = lerp(1.0, saturate(1.0 - input.Col.a), Attenuation);
            litLinear *= sideFade;
        }
    }

    if (EmissiveColor.w > 0.0)
        litLinear += EmissiveColor.rgb * EmissiveColor.w;

    outAlbedoLin = albedoLinear;
    outNormal = n;
    outRough = roughness;
    outMetal = metallic;
    outClearcoat = clearcoat;
    return float4(litLinear * a, a);
}

OpaqueMrtOutput PS_EffectMesh_Opaque(PSInput input)
{
    float3 straightSrgb;
    float a;
    SampleSurfaceStraightAndAlpha(input, straightSrgb, a);
    clip(a - AlphaThreshold);
    clip(AlphaMax - a);
    float3 albedoLin, n;
    float r, m, cc;
    float4 col = ApplyEffectMeshLighting(straightSrgb, a, input, albedoLin, n, r, m, cc);
    return PackOpaqueMrt(col, n, albedoLin, r, m, cc);
}

float4 PS_EffectMesh_SemiTrans(PSInput input) : SV_Target
{
    float3 straightSrgb;
    float a;
    SampleSurfaceStraightAndAlpha(input, straightSrgb, a);
    clip(a - 0.004);
    clip(0.999 - a);
    float3 albedoLin, n;
    float r, m, cc;
    return ApplyEffectMeshLighting(straightSrgb, a, input, albedoLin, n, r, m, cc);
}

OITOutput PS_EffectMesh_OIT(PSInput input)
{
    float3 straightSrgb;
    float a;
    SampleSurfaceStraightAndAlpha(input, straightSrgb, a);
    clip(a - 0.004);
    clip(0.999 - a);

    float3 albedoLin, n;
    float r, m, cc;
    float4 c = ApplyEffectMeshLighting(straightSrgb, a, input, albedoLin, n, r, m, cc);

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

void PS_EffectMesh_DepthOnly(PSInput input)
{
    float3 straightSrgb;
    float a;
    SampleSurfaceStraightAndAlpha(input, straightSrgb, a);
    clip(a - AlphaThreshold);
    clip(AlphaMax - a);
}
";

    private IntPtr _devicePtr;
    private ID3D11VertexShader? _vs;
    private ID3D11PixelShader? _psOpaque;
    private ID3D11PixelShader? _psSemiTrans;
    private ID3D11PixelShader? _psOit;
    private ID3D11PixelShader? _psDepthOnly;
    private ID3D11InputLayout? _inputLayout;
    private ID3D11Buffer? _cbBuffer;
    private ID3D11SamplerState? _sampler;
    private ID3D11SamplerState? _detailSampler;

    private ID3D11Buffer? _vb;
    private ID3D11Buffer? _ib;
    private int _vbCap;
    private int _ibCap;
    private EffectMeshVertex[] _cpuVerts = Array.Empty<EffectMeshVertex>();
    private uint[] _cpuIndices = Array.Empty<uint>();

    private string _lastMeshCacheKey = string.Empty;

    public int CapIndexStart => 0;
    public int CapIndexCount { get; private set; }
    public int SideIndexStart { get; private set; }
    public int SideIndexCount { get; private set; }
    public int TotalIndexCount => CapIndexCount + SideIndexCount;
    public bool HasLastLocalBounds { get; private set; }
    public Vector3 LastLocalBoundsMin { get; private set; }
    public Vector3 LastLocalBoundsMax { get; private set; }

    public bool IsMeshCached(string cacheKey) =>
        _vb != null && _ib != null && string.Equals(_lastMeshCacheKey, cacheKey, StringComparison.Ordinal);

    public static bool HasEnabledModifiersCached(
        string? json,
        ref string lastCheckedJson,
        ref bool lastHasEnabled)
    {
        if (string.IsNullOrWhiteSpace(json))
            return false;
        if (string.Equals(json, lastCheckedJson, StringComparison.Ordinal))
            return lastHasEnabled;
        lastCheckedJson = json;
        lastHasEnabled = MeshModifierStack.HasAnyEnabledModifiers(json);
        return lastHasEnabled;
    }

    public static string BuildLatticeCacheKey(in Lattice3DData lat)
    {
        var sb = new StringBuilder(128);
        sb.Append(lat.CountX).Append('x').Append(lat.CountY).Append('x').Append(lat.CountZ)
          .Append(':').Append((int)lat.Interpolation).Append(':').AppendFormat(CultureInfo.InvariantCulture, "{0:G5}:", lat.Strength);
        if (lat.OffsetsPct != null)
        {
            for (int i = 0; i < lat.OffsetsPct.Length; i++)
            {
                var o = lat.OffsetsPct[i];
                sb.AppendFormat(CultureInfo.InvariantCulture, "{0:G5},{1:G5},{2:G5};", o.X, o.Y, o.Z);
            }
        }
        return sb.ToString();
    }

    public static Vector3 ComputeEffectMirrorOrigin(
        float texW,
        float texH,
        float depthZ,
        Vector2 boundsCenter,
        in Effects.CenterPoint3DParameters cp)
    {
        float w = MathF.Max(1f, texW);
        float h = MathF.Max(1f, texH);
        float refScale = 0.5f * MathF.Max(w, h);
        float halfZ = MathF.Abs(depthZ) * 0.5f;

        Vector3 pivotFromTexCenter;
        if (cp.Enabled)
        {
            var localMin = new Vector3(boundsCenter.X - w * 0.5f, boundsCenter.Y - h * 0.5f, -halfZ);
            var localMax = new Vector3(boundsCenter.X + w * 0.5f, boundsCenter.Y + h * 0.5f, +halfZ);
            Vector3 pivotOffset = DepthSortRenderer.ResolveCenterPointOffset(in cp, localMin, localMax);
            pivotFromTexCenter = pivotOffset - new Vector3(boundsCenter.X, boundsCenter.Y, 0f);
        }
        else
        {
            pivotFromTexCenter = new Vector3(-boundsCenter.X, -boundsCenter.Y, 0f);
        }

        return new Vector3(
            pivotFromTexCenter.X / refScale,
            -pivotFromTexCenter.Y / refScale,
            pivotFromTexCenter.Z / refScale);
    }

    public unsafe void UpdateFromEditableMesh(
        ID3D11Device device,
        ID3D11DeviceContext ctx,
        EditableMesh evaluated,
        float texW,
        float texH,
        string cacheKey)
    {
        EnsureShaders(device);
        if (_vs == null) return;

        if (_vb != null && _ib != null && string.Equals(_lastMeshCacheKey, cacheKey, StringComparison.Ordinal))
            return;

        if (evaluated.Faces.Count == 0 || evaluated.Vertices.Count == 0)
        {
            CapIndexCount = 0;
            SideIndexStart = 0;
            SideIndexCount = 0;
            HasLastLocalBounds = false;
            _lastMeshCacheKey = cacheKey;
            return;
        }

        float w = MathF.Max(1f, texW);
        float h = MathF.Max(1f, texH);
        float refScale = 0.5f * MathF.Max(w, h);
        float scaleX = refScale / w;
        float scaleY = refScale / h;

        var verts = new List<EffectMeshVertex>(evaluated.Faces.Count * 4);
        var capIdx = new List<uint>(evaluated.Faces.Count * 3);
        var sideIdx = new List<uint>(evaluated.Faces.Count * 3);

        Vector3 bMin = new(float.MaxValue);
        Vector3 bMax = new(float.MinValue);

        for (int fi = 0; fi < evaluated.Faces.Count; fi++)
        {
            var f = evaluated.Faces[fi];
            var vi = f.VertexIndices;
            int n = vi.Count;
            if (n < 3) continue;

            bool hasFaceUvs = f.FaceUVs.Count == n;
            bool hasCornerNorms = f.FaceCornerNormals != null && f.FaceCornerNormals.Count == n;
            bool isSide = f.MaterialIndex != 0;
            var targetIndices = isSide ? sideIdx : capIdx;

            uint baseVert = (uint)verts.Count;
            for (int c = 0; c < n; c++)
            {
                int vIndex = vi[c];
                if ((uint)vIndex >= (uint)evaluated.Vertices.Count)
                {
                    baseVert = uint.MaxValue;
                    break;
                }

                var ev = evaluated.Vertices[vIndex];
                Vector2 uv = hasFaceUvs ? f.FaceUVs[c] : ev.UV;

                Vector3 emN;
                if (hasCornerNorms)
                    emN = f.FaceCornerNormals![c];
                else if (!f.Smooth && f.FaceNormal.LengthSquared() > 1e-8f)
                    emN = f.FaceNormal;
                else
                    emN = ev.Normal;

                Vector3 localPos = new(ev.Position.X * scaleX, -ev.Position.Y * scaleY, ev.Position.Z * refScale);
                Vector3 localNormRaw = new(emN.X * w, -emN.Y * h, emN.Z);
                float nLenSq = localNormRaw.LengthSquared();
                Vector3 localNorm = nLenSq > 1e-12f
                    ? localNormRaw / MathF.Sqrt(nLenSq)
                    : new Vector3(0f, 0f, -1f);

                bMin = Vector3.Min(bMin, localPos);
                bMax = Vector3.Max(bMax, localPos);

                verts.Add(new EffectMeshVertex
                {
                    Position = localPos,
                    TexCoord = uv,
                    Normal = localNorm,
                    Color = ev.Color,
                });
            }

            if (baseVert == uint.MaxValue) continue;

            for (int c = 1; c + 1 < n; c++)
            {
                targetIndices.Add(baseVert);
                targetIndices.Add(baseVert + (uint)c);
                targetIndices.Add(baseVert + (uint)(c + 1));
            }
        }

        CapIndexCount = capIdx.Count;
        SideIndexStart = capIdx.Count;
        SideIndexCount = sideIdx.Count;
        int totalIndices = CapIndexCount + SideIndexCount;

        if (verts.Count == 0 || totalIndices == 0)
        {
            HasLastLocalBounds = false;
            _lastMeshCacheKey = cacheKey;
            return;
        }

        HasLastLocalBounds = true;
        LastLocalBoundsMin = bMin;
        LastLocalBoundsMax = bMax;

        EnsureGpuBuffers(device, verts.Count, totalIndices);

        verts.CopyTo(_cpuVerts);
        capIdx.CopyTo(_cpuIndices, 0);
        sideIdx.CopyTo(_cpuIndices, SideIndexStart);

        ctx.Map(_vb!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None, out var vMap);
        try
        {
            var src = MemoryMarshal.AsBytes(_cpuVerts.AsSpan(0, verts.Count));
            var dst = new Span<byte>(vMap.DataPointer.ToPointer(), src.Length);
            src.CopyTo(dst);
        }
        finally
        {
            ctx.Unmap(_vb!, 0);
        }

        ctx.Map(_ib!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None, out var iMap);
        try
        {
            var src = MemoryMarshal.AsBytes(_cpuIndices.AsSpan(0, totalIndices));
            var dst = new Span<byte>(iMap.DataPointer.ToPointer(), src.Length);
            src.CopyTo(dst);
        }
        finally
        {
            ctx.Unmap(_ib!, 0);
        }

        _lastMeshCacheKey = cacheKey;
    }

    public void DrawAll(
        ID3D11DeviceContext ctx,
        ID3D11ShaderResourceView inputSrv,
        D3DRenderContext renderContext,
        float alphaThreshold,
        float lightIntensity,
        float attenuation,
        in Vector4 sideColor,
        float shapeAlphaThreshold = 0f,
        bool fillAlpha = false)
    {
        if (CapIndexCount > 0)
            DrawRange(ctx, inputSrv, renderContext, 0, CapIndexCount, sideMode: 0, alphaThreshold, lightIntensity, attenuation, in sideColor, shapeAlphaThreshold, fillAlpha);
        if (SideIndexCount > 0)
            DrawRange(ctx, inputSrv, renderContext, SideIndexStart, SideIndexCount, sideMode: 0, alphaThreshold, lightIntensity, attenuation, in sideColor, shapeAlphaThreshold, fillAlpha);
    }

    public void DrawRange(
        ID3D11DeviceContext ctx,
        ID3D11ShaderResourceView inputSrv,
        D3DRenderContext renderContext,
        int indexStart,
        int indexCount,
        int sideMode,
        float alphaThreshold,
        float lightIntensity,
        float attenuation,
        in Vector4 sideColor,
        float shapeAlphaThreshold = 0f,
        bool fillAlpha = false)
    {
        if (indexCount <= 0 || _vb == null || _ib == null || _vs == null || _psOpaque == null)
            return;

        float alphaMin = alphaThreshold;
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
        var cb = new EffectMeshCb
        {
            WorldMatrix = renderContext.WorldMatrix,
            ViewProjMatrix = renderContext.ViewProjectionMatrix,
            NormalMatrix = renderContext.NormalMatrix,
            HalfWidth = renderContext.HalfScreenWidth,
            HalfHeight = renderContext.HalfScreenHeight,
            Opacity = renderContext.Opacity,
            AlphaThreshold = alphaMin,
            LightIntensity = lightIntensity,
            AlphaMax = alphaMax,
            Attenuation = attenuation,
            SideMode = sideMode,
            SideColor = sideColor,
            MaterialParams = renderContext.DisableLighting
                ? new Vector4(mat.Metallic, mat.Roughness, mat.Clearcoat, -1f)
                : (hasMat
                    ? new Vector4(mat.Metallic, mat.Roughness, mat.Clearcoat, 1f)
                    : Vector4.Zero),
            TintColor = hasMat ? mat.TintColor : Vector4.One,
            EmissiveColor = hasMat ? mat.EmissiveColor : Vector4.Zero,
            DetailParams = hasMat
                ? new Vector4(
                    mat.NormalStrength,
                    renderContext.NormalMapSrv != null ? 1f : 0f,
                    renderContext.RoughnessMapSrv != null ? 2f : 0f,
                    mat.UvScale > 0f ? mat.UvScale : 1f)
                : new Vector4(1f, 0f, 0f, 1f),
            ShapeAlphaThreshold = shapeAlphaThreshold,
            FillAlpha = fillAlpha ? 1f : 0f,
        };
        ctx.UpdateSubresource(in cb, _cbBuffer!);

        ctx.IASetInputLayout(_inputLayout);
        ctx.IASetVertexBuffer(0, _vb, Marshal.SizeOf<EffectMeshVertex>(), 0);
        ctx.IASetIndexBuffer(_ib, Format.R32_UInt, 0);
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

        ctx.DrawIndexed(indexCount, indexStart, 0);

        ctx.PSSetShaderResource(1, null!);
        ctx.PSSetShaderResource(6, null!);
    }

    private void EnsureShaders(ID3D11Device device)
    {
        if (_devicePtr == device.NativePointer && _vs != null)
            return;

        if (_devicePtr != IntPtr.Zero && _devicePtr != device.NativePointer)
            Dispose();

        var vsBytes = ShaderBytecodeCache.GetOrCompile("EffectMesh_VS", ShaderSource, "VS_EffectMesh", "vs_5_0", "effect_mesh_shader");
        var psOpaqueBytes = ShaderBytecodeCache.GetOrCompile("EffectMesh_PS_Opaque", ShaderSource, "PS_EffectMesh_Opaque", "ps_5_0", "effect_mesh_shader");
        var psSemiBytes = ShaderBytecodeCache.GetOrCompile("EffectMesh_PS_Semi", ShaderSource, "PS_EffectMesh_SemiTrans", "ps_5_0", "effect_mesh_shader");
        var psOitBytes = ShaderBytecodeCache.GetOrCompile("EffectMesh_PS_OIT", ShaderSource, "PS_EffectMesh_OIT", "ps_5_0", "effect_mesh_shader");
        var psDepthBytes = ShaderBytecodeCache.GetOrCompile("EffectMesh_PS_Depth", ShaderSource, "PS_EffectMesh_DepthOnly", "ps_5_0", "effect_mesh_shader");

        if (vsBytes == null || psOpaqueBytes == null || psSemiBytes == null || psOitBytes == null || psDepthBytes == null)
            return;

        _vs = device.CreateVertexShader(vsBytes);
        _inputLayout = device.CreateInputLayout(new[]
        {
            new InputElementDescription("POSITION", 0, Format.R32G32B32_Float,    0, 0),
            new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float,      12, 0),
            new InputElementDescription("NORMAL",   0, Format.R32G32B32_Float,   20, 0),
            new InputElementDescription("COLOR",    0, Format.R32G32B32A32_Float,32, 0),
        }, vsBytes);

        _psOpaque = device.CreatePixelShader(psOpaqueBytes);
        _psSemiTrans = device.CreatePixelShader(psSemiBytes);
        _psOit = device.CreatePixelShader(psOitBytes);
        _psDepthOnly = device.CreatePixelShader(psDepthBytes);

        _cbBuffer = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<EffectMeshCb>(), BindFlags.ConstantBuffer));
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

        _devicePtr = device.NativePointer;
    }

    private void EnsureGpuBuffers(ID3D11Device device, int vertCount, int indexCount)
    {
        if (_vb == null || vertCount > _vbCap)
        {
            _vb?.Dispose();
            _vbCap = Math.Max(vertCount, Math.Max(256, _vbCap * 2));
            _cpuVerts = new EffectMeshVertex[_vbCap];
            _vb = device.CreateBuffer(new BufferDescription(
                Marshal.SizeOf<EffectMeshVertex>() * _vbCap,
                BindFlags.VertexBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));
        }

        if (_ib == null || indexCount > _ibCap)
        {
            _ib?.Dispose();
            _ibCap = Math.Max(indexCount, Math.Max(512, _ibCap * 2));
            _cpuIndices = new uint[_ibCap];
            _ib = device.CreateBuffer(new BufferDescription(
                sizeof(uint) * _ibCap,
                BindFlags.IndexBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));
        }
    }

    // ── EditableMesh Builders (Y-up 単位正規化座標) ──

    private static (float refScale, float hx, float hy) ComputeNormalizedHalfExtents(float texW, float texH)
    {
        float w = MathF.Max(1f, texW);
        float h = MathF.Max(1f, texH);
        float refScale = 0.5f * MathF.Max(w, h);
        return (refScale, 0.5f * w / refScale, 0.5f * h / refScale);
    }

    public static EditableMesh BuildQuad2DMesh(float texW, float texH, int subdiv = 24)
    {
        int sub = Math.Clamp(subdiv, 2, 64);
        int row = sub + 1;
        var (_, hx, hy) = ComputeNormalizedHalfExtents(texW, texH);

        var mesh = new EditableMesh
        {
            HasRefBounds = true,
            RefBoundsMin = new Vector3(-hx, -hy, 0f),
            RefBoundsMax = new Vector3(+hx, +hy, 0f),
            RefCenter = Vector3.Zero,
            RefScale = 1f,
        };
        mesh.Materials.Add(new EditableMaterial { Name = "Surface" });

        for (int iy = 0; iy < row; iy++)
        {
            float v = (float)iy / sub;
            float y = (0.5f - v) * (2f * hy);
            for (int ix = 0; ix < row; ix++)
            {
                float u = (float)ix / sub;
                float x = (u - 0.5f) * (2f * hx);
                mesh.Vertices.Add(new EditableVertex
                {
                    Position = new Vector3(x, y, 0f),
                    UV = new Vector2(u, v),
                    Normal = new Vector3(0f, 0f, -1f),
                    Color = Vector4.One,
                });
            }
        }

        for (int y = 0; y < sub; y++)
        {
            int r0 = y * row;
            int r1 = (y + 1) * row;
            for (int x = 0; x < sub; x++)
            {
                mesh.Faces.Add(new EditableFace
                {
                    VertexIndices = new List<int> { r0 + x, r0 + x + 1, r1 + x + 1, r1 + x },
                    FaceUVs = new List<Vector2>
                    {
                        mesh.Vertices[r0 + x].UV,
                        mesh.Vertices[r0 + x + 1].UV,
                        mesh.Vertices[r1 + x + 1].UV,
                        mesh.Vertices[r1 + x].UV,
                    },
                    MaterialIndex = 0,
                    Smooth = true,
                    FaceNormal = new Vector3(0f, 0f, -1f),
                });
            }
        }
        return mesh;
    }

    private static readonly (Vector3 v0, Vector3 v1, Vector3 v2, Vector3 v3, Vector3 n)[] CubeFaces =
    {
        (new(-0.5f, -0.5f, -0.5f), new( 0.5f, -0.5f, -0.5f), new(-0.5f,  0.5f, -0.5f), new( 0.5f,  0.5f, -0.5f), new(0, 0, -1)),
        (new( 0.5f, -0.5f,  0.5f), new(-0.5f, -0.5f,  0.5f), new( 0.5f,  0.5f,  0.5f), new(-0.5f,  0.5f,  0.5f), new(0, 0, 1)),
        (new( 0.5f, -0.5f, -0.5f), new( 0.5f, -0.5f,  0.5f), new( 0.5f,  0.5f, -0.5f), new( 0.5f,  0.5f,  0.5f), new(1, 0, 0)),
        (new(-0.5f, -0.5f,  0.5f), new(-0.5f, -0.5f, -0.5f), new(-0.5f,  0.5f,  0.5f), new(-0.5f,  0.5f, -0.5f), new(-1, 0, 0)),
        (new(-0.5f, -0.5f,  0.5f), new( 0.5f, -0.5f,  0.5f), new(-0.5f, -0.5f, -0.5f), new( 0.5f, -0.5f, -0.5f), new(0, -1, 0)),
        (new(-0.5f,  0.5f, -0.5f), new( 0.5f,  0.5f, -0.5f), new(-0.5f,  0.5f,  0.5f), new( 0.5f,  0.5f,  0.5f), new(0, 1, 0)),
    };

    public static EditableMesh BuildCubeMesh(float texW, float texH, float depthScale, int faceSubdiv = 10)
    {
        int sub = Math.Clamp(faceSubdiv, 1, 32);
        int row = sub + 1;
        var (refScale, hx, hy) = ComputeNormalizedHalfExtents(texW, texH);
        float safeDepth = MathF.Abs(depthScale) < 1e-4f ? 1e-4f : depthScale;
        float hz = 0.5f * safeDepth / refScale;

        var mesh = new EditableMesh
        {
            HasRefBounds = true,
            RefBoundsMin = new Vector3(-hx, -hy, -MathF.Abs(hz)),
            RefBoundsMax = new Vector3(+hx, +hy, +MathF.Abs(hz)),
            RefCenter = Vector3.Zero,
            RefScale = 1f,
        };
        mesh.Materials.Add(new EditableMaterial { Name = "Surface" });

        for (int f = 0; f < 6; f++)
        {
            var (v0, v1, v2, v3, nD3D) = CubeFaces[f];
            Vector3 emNorm = Vector3.Normalize(new Vector3(nD3D.X, -nD3D.Y, nD3D.Z));
            int fBase = mesh.Vertices.Count;

            for (int iy = 0; iy < row; iy++)
            {
                float t = (float)iy / sub;
                for (int ix = 0; ix < row; ix++)
                {
                    float s = (float)ix / sub;
                    Vector3 p = Vector3.Lerp(Vector3.Lerp(v0, v1, s), Vector3.Lerp(v2, v3, s), t);
                    mesh.Vertices.Add(new EditableVertex
                    {
                        Position = new Vector3(p.X * (2f * hx), -p.Y * (2f * hy), p.Z * (2f * hz)),
                        UV = new Vector2(s, t),
                        Normal = emNorm,
                        Color = Vector4.One,
                    });
                }
            }

            for (int iy = 0; iy < sub; iy++)
            {
                int r0 = fBase + iy * row;
                int r1 = fBase + (iy + 1) * row;
                for (int ix = 0; ix < sub; ix++)
                {
                    mesh.Faces.Add(new EditableFace
                    {
                        VertexIndices = new List<int> { r0 + ix, r0 + ix + 1, r1 + ix + 1, r1 + ix },
                        FaceUVs = new List<Vector2>
                        {
                            mesh.Vertices[r0 + ix].UV,
                            mesh.Vertices[r0 + ix + 1].UV,
                            mesh.Vertices[r1 + ix + 1].UV,
                            mesh.Vertices[r1 + ix].UV,
                        },
                        MaterialIndex = 0,
                        Smooth = true,
                        FaceNormal = emNorm,
                    });
                }
            }
        }
        return mesh;
    }

    public static EditableMesh BuildSphereMesh(float texW, float texH, float depthScale, int stacks = 24, int slices = 32)
    {
        int st = Math.Clamp(stacks, 8, 64);
        int sl = Math.Clamp(slices, 12, 64);
        int row = sl + 1;
        var (refScale, hx, hy) = ComputeNormalizedHalfExtents(texW, texH);
        float sphereRadius = MathF.Min(MathF.Max(1f, texW), MathF.Max(1f, texH));
        float safeDepthZ = sphereRadius * (MathF.Abs(depthScale) < 1e-4f ? 1e-4f : depthScale);
        float hz = 0.5f * safeDepthZ / refScale;

        var mesh = new EditableMesh
        {
            HasRefBounds = true,
            RefBoundsMin = new Vector3(-hx, -hy, -MathF.Abs(hz)),
            RefBoundsMax = new Vector3(+hx, +hy, +MathF.Abs(hz)),
            RefCenter = Vector3.Zero,
            RefScale = 1f,
        };
        mesh.Materials.Add(new EditableMaterial { Name = "Surface" });

        for (int stack = 0; stack <= st; stack++)
        {
            float phi = MathF.PI * stack / st;
            float yD3D = MathF.Cos(phi) * 0.5f;
            float r = MathF.Sin(phi) * 0.5f;
            float v = (float)stack / st;

            for (int slice = 0; slice <= sl; slice++)
            {
                float theta = 2f * MathF.PI * slice / sl;
                float x = r * MathF.Cos(theta);
                float z = r * MathF.Sin(theta);
                float u = (float)slice / sl;

                Vector3 emPos = new(x * (2f * hx), -yD3D * (2f * hy), z * (2f * hz));
                Vector3 emNorm = Vector3.Normalize(new Vector3(x, -yD3D, z));
                mesh.Vertices.Add(new EditableVertex
                {
                    Position = emPos,
                    UV = new Vector2(u, v),
                    Normal = emNorm,
                    Color = Vector4.One,
                });
            }
        }

        for (int stack = 0; stack < st; stack++)
        {
            int r0 = stack * row;
            int r1 = (stack + 1) * row;
            for (int slice = 0; slice < sl; slice++)
            {
                mesh.Faces.Add(new EditableFace
                {
                    VertexIndices = new List<int> { r0 + slice, r1 + slice, r1 + slice + 1, r0 + slice + 1 },
                    FaceUVs = new List<Vector2>
                    {
                        mesh.Vertices[r0 + slice].UV,
                        mesh.Vertices[r1 + slice].UV,
                        mesh.Vertices[r1 + slice + 1].UV,
                        mesh.Vertices[r0 + slice + 1].UV,
                    },
                    MaterialIndex = 0,
                    Smooth = true,
                    FaceNormal = mesh.Vertices[r0 + slice].Normal,
                });
            }
        }
        return mesh;
    }

    /// <summary>
    /// 閉輪郭ポリライン群 (UV空間) と厚みから、前面・背面キャップ (Mat=0) と
    /// Z方向分割済みの連続側面壁 (Mat=1) を持つソリッドな押し出し EditableMesh を生成する。
    /// </summary>
    public static EditableMesh BuildSolidExtrusionMesh(
        IReadOnlyList<List<Vector2>> contourLoops,
        float texW,
        float texH,
        float thickness,
        int capSubdiv = 20,
        int zSteps = 12,
        int gridW = 200,
        int gridH = 200)
    {
        int sub = Math.Clamp(capSubdiv, 1, 48);
        int zSegs = Math.Clamp(zSteps, 1, 32);
        var (refScale, hx, hy) = ComputeNormalizedHalfExtents(texW, texH);
        float thick = MathF.Abs(thickness) < 1e-4f ? 1e-4f : thickness;
        float hz = 0.5f * thick / refScale;

        var mesh = new EditableMesh
        {
            HasRefBounds = true,
            RefBoundsMin = new Vector3(-hx, -hy, -MathF.Abs(hz)),
            RefBoundsMax = new Vector3(+hx, +hy, +MathF.Abs(hz)),
            RefCenter = Vector3.Zero,
            RefScale = 1f,
        };
        mesh.Materials.Add(new EditableMaterial { Name = "Caps" });
        mesh.Materials.Add(new EditableMaterial { Name = "Side" });

        // 1. Front Cap (w=0, z=-hz) & Back Cap (w=1, z=+hz)
        int row = sub + 1;
        void AddCap(float zVal, float wCol, Vector3 norm, bool flipWinding)
        {
            int vBase = mesh.Vertices.Count;
            for (int iy = 0; iy < row; iy++)
            {
                float v = (float)iy / sub;
                float y = (0.5f - v) * (2f * hy);
                for (int ix = 0; ix < row; ix++)
                {
                    float u = (float)ix / sub;
                    float x = (u - 0.5f) * (2f * hx);
                    mesh.Vertices.Add(new EditableVertex
                    {
                        Position = new Vector3(x, y, zVal),
                        UV = new Vector2(u, v),
                        Normal = norm,
                        Color = new Vector4(1f, 1f, 1f, wCol),
                    });
                }
            }

            for (int y = 0; y < sub; y++)
            {
                int r0 = vBase + y * row;
                int r1 = vBase + (y + 1) * row;
                for (int x = 0; x < sub; x++)
                {
                    var indices = flipWinding
                        ? new List<int> { r0 + x, r1 + x, r1 + x + 1, r0 + x + 1 }
                        : new List<int> { r0 + x, r0 + x + 1, r1 + x + 1, r1 + x };
                    var uvs = new List<Vector2>
                    {
                        mesh.Vertices[indices[0]].UV,
                        mesh.Vertices[indices[1]].UV,
                        mesh.Vertices[indices[2]].UV,
                        mesh.Vertices[indices[3]].UV,
                    };
                    mesh.Faces.Add(new EditableFace
                    {
                        VertexIndices = indices,
                        FaceUVs = uvs,
                        MaterialIndex = 0,
                        Smooth = true,
                        FaceNormal = norm,
                    });
                }
            }
        }

        bool negThick = hz < 0f;
        AddCap(-hz, 0f, new Vector3(0f, 0f, negThick ? 1f : -1f), flipWinding: negThick);
        AddCap(+hz, 1f, new Vector3(0f, 0f, negThick ? -1f : 1f), flipWinding: !negThick);

        // 2. Connected Z-subdivided Side Walls (MaterialIndex = 1)
        Vector2 nudge = new(1.5f / Math.Max(16, gridW), 1.5f / Math.Max(16, gridH));
        for (int li = 0; li < contourLoops.Count; li++)
        {
            var loop = contourLoops[li];
            int count = loop.Count;
            if (count < 3) continue;

            var segNormalsUv = new Vector2[count];
            for (int i = 0; i < count; i++)
            {
                Vector2 d = loop[(i + 1) % count] - loop[i];
                Vector2 nUv = new(d.Y, -d.X);
                float lenSq = nUv.LengthSquared();
                segNormalsUv[i] = lenSq > 1e-12f ? nUv / MathF.Sqrt(lenSq) : Vector2.UnitX;
            }

            // Sharp corner detection (< 49 deg dot < 0.65) vs smooth contour curve
            var vNormA = new Vector2[count];
            var vNormB = new Vector2[count];
            var isSharp = new bool[count];
            for (int i = 0; i < count; i++)
            {
                Vector2 nPrev = segNormalsUv[(i - 1 + count) % count];
                Vector2 nNext = segNormalsUv[i];
                if (Vector2.Dot(nPrev, nNext) >= 0.65f)
                {
                    Vector2 avg = nPrev + nNext;
                    float lenSq = avg.LengthSquared();
                    Vector2 sm = lenSq > 1e-12f ? avg / MathF.Sqrt(lenSq) : nNext;
                    vNormA[i] = sm;
                    vNormB[i] = sm;
                    isSharp[i] = false;
                }
                else
                {
                    vNormA[i] = nPrev;
                    vNormB[i] = nNext;
                    isSharp[i] = true;
                }
            }

            Vector3 UvNormalToEditable(Vector2 nUv)
            {
                Vector3 v = new(nUv.X * (2f * hx), -nUv.Y * (2f * hy), 0f);
                float lSq = v.LengthSquared();
                return lSq > 1e-12f ? v / MathF.Sqrt(lSq) : Vector3.UnitX;
            }

            int zRows = zSegs + 1;
            var startCols = new int[count];
            var endCols = new int[count];
            for (int i = 0; i < count; i++)
            {
                Vector2 pt = loop[i];
                float emX = (pt.X - 0.5f) * (2f * hx);
                float emY = (0.5f - pt.Y) * (2f * hy);

                int EmitColumn(Vector2 nUv)
                {
                    int colBase = mesh.Vertices.Count;
                    Vector2 sampleUv = Vector2.Clamp(pt - nUv * nudge, Vector2.Zero, Vector2.One);
                    Vector3 emN = UvNormalToEditable(nUv);
                    for (int iz = 0; iz <= zSegs; iz++)
                    {
                        float wCol = (float)iz / zSegs;
                        float z = (wCol - 0.5f) * (2f * hz);
                        mesh.Vertices.Add(new EditableVertex
                        {
                            Position = new Vector3(emX, emY, z),
                            UV = sampleUv,
                            Normal = emN,
                            Color = new Vector4(1f, 1f, 1f, wCol),
                        });
                    }
                    return colBase;
                }

                if (isSharp[i])
                {
                    endCols[i] = EmitColumn(vNormA[i]);
                    startCols[i] = EmitColumn(vNormB[i]);
                }
                else
                {
                    int col = EmitColumn(vNormA[i]);
                    endCols[i] = col;
                    startCols[i] = col;
                }
            }

            for (int i = 0; i < count; i++)
            {
                int next = (i + 1) % count;
                int c0 = startCols[i];
                int c1 = endCols[next];
                Vector3 segEmNorm = UvNormalToEditable(segNormalsUv[i]);

                for (int iz = 0; iz < zSegs; iz++)
                {
                    int v00 = c0 + iz;
                    int v01 = c0 + iz + 1;
                    int v10 = c1 + iz;
                    int v11 = c1 + iz + 1;

                    var fIdx = negThick
                        ? new List<int> { v00, v10, v11, v01 }
                        : new List<int> { v00, v01, v11, v10 };

                    mesh.Faces.Add(new EditableFace
                    {
                        VertexIndices = fIdx,
                        FaceUVs = new List<Vector2>
                        {
                            mesh.Vertices[fIdx[0]].UV,
                            mesh.Vertices[fIdx[1]].UV,
                            mesh.Vertices[fIdx[2]].UV,
                            mesh.Vertices[fIdx[3]].UV,
                        },
                        MaterialIndex = 1,
                        Smooth = true,
                        FaceNormal = segEmNorm,
                    });
                }
            }
        }

        return mesh;
    }

    public static void ApplyLatticeToEditableMesh(EditableMesh mesh, in Lattice3DData lattice)
    {
        if (mesh.Vertices.Count == 0 || !Lattice3DSolver.HasAnyNonZeroOffset(in lattice))
            return;

        Vector3 bMin, bMax;
        if (mesh.HasRefBounds)
        {
            bMin = mesh.RefBoundsMin;
            bMax = mesh.RefBoundsMax;
        }
        else
        {
            bMin = new Vector3(float.MaxValue);
            bMax = new Vector3(float.MinValue);
            for (int i = 0; i < mesh.Vertices.Count; i++)
            {
                var p = mesh.Vertices[i].Position;
                bMin = Vector3.Min(bMin, p);
                bMax = Vector3.Max(bMax, p);
            }
        }

        float spanX = MathF.Max(bMax.X - bMin.X, 1e-4f);
        float spanY = MathF.Max(bMax.Y - bMin.Y, 1e-4f);
        float rawSpanZ = bMax.Z - bMin.Z;
        bool flatZ = rawSpanZ <= 1e-4f;
        float spanZ = flatZ ? 0.5f * (spanX + spanY) : rawSpanZ;

        for (int i = 0; i < mesh.Vertices.Count; i++)
        {
            Vector3 p = mesh.Vertices[i].Position;
            float u = (p.X - bMin.X) / spanX;
            float v = (bMax.Y - p.Y) / spanY;
            float w = flatZ ? 0.5f : (p.Z - bMin.Z) / rawSpanZ;
            Vector3 d = Lattice3DSolver.EvaluateDisplacementFraction(in lattice, u, v, w);
            mesh.Vertices[i].Position = p + new Vector3(d.X * spanX, -d.Y * spanY, d.Z * spanZ);
        }

        for (int fi = 0; fi < mesh.Faces.Count; fi++)
            mesh.Faces[fi].FaceCornerNormals = null;
        mesh.RecalculateNormals();
    }

    public void Dispose()
    {
        _vb?.Dispose(); _vb = null; _vbCap = 0;
        _ib?.Dispose(); _ib = null; _ibCap = 0;
        _sampler?.Dispose(); _sampler = null;
        _detailSampler?.Dispose(); _detailSampler = null;
        _cbBuffer?.Dispose(); _cbBuffer = null;
        _inputLayout?.Dispose(); _inputLayout = null;
        _psOpaque?.Dispose(); _psOpaque = null;
        _psSemiTrans?.Dispose(); _psSemiTrans = null;
        _psOit?.Dispose(); _psOit = null;
        _psDepthOnly?.Dispose(); _psDepthOnly = null;
        _vs?.Dispose(); _vs = null;
        _lastMeshCacheKey = string.Empty;
        HasLastLocalBounds = false;
        _devicePtr = IntPtr.Zero;
    }
}
