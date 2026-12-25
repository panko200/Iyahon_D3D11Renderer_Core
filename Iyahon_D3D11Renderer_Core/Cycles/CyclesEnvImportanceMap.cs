using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Cycles;

/// <summary>
/// HDRI 環境マップ (Equirectangular) 用の 64x32 2D-CDF 重要度サンプリングテーブル構築＆GPUキャッシュ。
/// </summary>
internal sealed class CyclesEnvImportanceMap : IDisposable
{
    public const int EnvW = 128;
    public const int EnvH = 64;

    private const string DownsampleHlsl = @"
Texture2D    gSrcEnv      : register(t0);
SamplerState gLinearClamp : register(s0);

struct VSOut
{
    float4 Pos : SV_POSITION;
    float2 UV  : TEXCOORD0;
};

VSOut VS_EnvCdf(uint vid : SV_VertexID)
{
    VSOut o;
    float2 uv = float2((vid << 1) & 2, vid & 2);
    o.Pos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
    o.UV = uv;
    return o;
}

float4 PS_EnvCdf(VSOut input) : SV_Target
{
    return gSrcEnv.SampleLevel(gLinearClamp, input.UV, 0.0);
}
";

    private IntPtr _devicePtr;
    private IntPtr _cachedEnvSrvPtr;
    private bool _hasValidCdf;
    private bool _disposed;

    private ID3D11VertexShader? _vs;
    private ID3D11PixelShader? _ps;
    private ID3D11SamplerState? _samplerLinearClamp;
    private ID3D11BlendState? _blendCopy;
    private ID3D11RasterizerState? _rasterNoCull;
    private ID3D11DepthStencilState? _depthDisabled;

    private ID3D11Texture2D? _downsampleTex;
    private ID3D11RenderTargetView? _downsampleRtv;
    private ID3D11Texture2D? _stagingTex;

    private ID3D11Buffer? _marginalBuf;
    private ID3D11ShaderResourceView? _marginalSrv;
    private ID3D11Buffer? _condBuf;
    private ID3D11ShaderResourceView? _condSrv;
    private ID3D11Buffer? _pdfBuf;
    private ID3D11ShaderResourceView? _pdfSrv;

    private ID3D11Buffer? _dummyBuf;
    private ID3D11ShaderResourceView? _dummySrv;

    private static readonly float[] s_dummyOne = new[] { 1.0f };
    private float[] _marginalData = s_dummyOne;
    private float[] _condData = s_dummyOne;
    private float[] _pdfData = s_dummyOne;
    private ulong _version = 1;

    public bool HasValidCdf => _hasValidCdf;
    public ID3D11ShaderResourceView? MarginalCdfSrv => _hasValidCdf ? _marginalSrv : _dummySrv;
    public ID3D11ShaderResourceView? CondCdfSrv => _hasValidCdf ? _condSrv : _dummySrv;
    public ID3D11ShaderResourceView? PdfSrv => _hasValidCdf ? _pdfSrv : _dummySrv;
    public float[] MarginalCdfData => _hasValidCdf ? _marginalData : s_dummyOne;
    public float[] CondCdfData => _hasValidCdf ? _condData : s_dummyOne;
    public float[] PdfData => _hasValidCdf ? _pdfData : s_dummyOne;
    public ulong Version => _version;

    public void EnsureInitialized(ID3D11Device device)
    {
        if (_disposed) return;
        EnsurePipeline(device);
    }

    public unsafe void EnsureForEnvMap(ID3D11Device device, ID3D11DeviceContext ctx, ID3D11ShaderResourceView? envSrv)
    {
        if (_disposed) return;
        EnsurePipeline(device);

        if (envSrv == null || envSrv.NativePointer == IntPtr.Zero)
        {
            if (_hasValidCdf || _cachedEnvSrvPtr != IntPtr.Zero)
                _version++;
            _hasValidCdf = false;
            _cachedEnvSrvPtr = IntPtr.Zero;
            return;
        }

        if (_hasValidCdf && _devicePtr == device.NativePointer && _cachedEnvSrvPtr == envSrv.NativePointer)
            return;

        if (_vs == null || _ps == null || _downsampleRtv == null || _downsampleTex == null || _stagingTex == null)
        {
            _hasValidCdf = false;
            return;
        }

        // Downsample envSrv into 64x32 FP16 target via full-screen triangle
        ctx.OMSetBlendState(_blendCopy, null, unchecked((int)0xFFFFFFFF));
        ctx.OMSetDepthStencilState(_depthDisabled, 0);
        ctx.RSSetState(_rasterNoCull);
        ctx.RSSetViewport(new Viewport(0, 0, EnvW, EnvH, 0f, 1f));
        ctx.IASetInputLayout(null);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.VSSetShader(_vs);
        ctx.PSSetShader(_ps);
        ctx.PSSetSampler(0, _samplerLinearClamp);
        ctx.PSSetShaderResource(0, envSrv);
        ctx.OMSetRenderTargets(_downsampleRtv, null);
        ctx.Draw(3, 0);

        ctx.PSSetShaderResource(0, null!);
        ctx.OMSetRenderTargets(0, Array.Empty<ID3D11RenderTargetView>(), null);

        ctx.CopyResource(_stagingTex, _downsampleTex);

        var weights = new float[EnvW * EnvH];
        var mapped = ctx.Map(_stagingTex, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            byte* basePtr = (byte*)mapped.DataPointer.ToPointer();
            for (int y = 0; y < EnvH; y++)
            {
                float sinTheta = MathF.Max(MathF.Sin(((y + 0.5f) / EnvH) * MathF.PI), 1e-4f);
                Half* row = (Half*)(basePtr + y * mapped.RowPitch);
                for (int x = 0; x < EnvW; x++)
                {
                    float r = MathF.Max(0f, (float)row[x * 4 + 0]);
                    float g = MathF.Max(0f, (float)row[x * 4 + 1]);
                    float b = MathF.Max(0f, (float)row[x * 4 + 2]);
                    float lum = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                    if (!float.IsFinite(lum)) lum = 0f;
                    lum = MathF.Min(lum, 256f);
                    weights[y * EnvW + x] = MathF.Max(lum, 1e-4f) * sinTheta;
                }
            }
        }
        finally
        {
            ctx.Unmap(_stagingTex, 0);
        }

        // Build 2D CDF & Solid-Angle PDF
        var marginalCdf = new float[EnvH];
        var condCdf = new float[EnvW * EnvH];
        var pdf = new float[EnvW * EnvH];

        double totalSum = 0.0;
        var rowSums = new double[EnvH];
        for (int y = 0; y < EnvH; y++)
        {
            double rowSum = 0.0;
            int rowBase = y * EnvW;
            for (int x = 0; x < EnvW; x++)
                rowSum += weights[rowBase + x];

            rowSums[y] = rowSum;
            totalSum += rowSum;

            double accum = 0.0;
            double invRow = rowSum > 1e-12 ? 1.0 / rowSum : 0.0;
            for (int x = 0; x < EnvW; x++)
            {
                accum += weights[rowBase + x];
                condCdf[rowBase + x] = (x == EnvW - 1) ? 1.0f : (float)Math.Clamp(accum * invRow, 0.0, 1.0);
            }
        }

        double mAccum = 0.0;
        double invTotal = totalSum > 1e-12 ? 1.0 / totalSum : 0.0;
        double avgWeight = totalSum / (EnvW * EnvH);
        for (int y = 0; y < EnvH; y++)
        {
            mAccum += rowSums[y];
            marginalCdf[y] = (y == EnvH - 1) ? 1.0f : (float)Math.Clamp(mAccum * invTotal, 0.0, 1.0);

            float sinTheta = MathF.Max(MathF.Sin(((y + 0.5f) / EnvH) * MathF.PI), 1e-4f);
            double denom = 2.0 * Math.PI * Math.PI * sinTheta * Math.Max(avgWeight, 1e-12);
            int rowBase = y * EnvW;
            for (int x = 0; x < EnvW; x++)
            {
                pdf[rowBase + x] = (float)(weights[rowBase + x] / denom);
            }
        }

        UploadFloatBuffer(device, ref _marginalBuf, ref _marginalSrv, marginalCdf);
        UploadFloatBuffer(device, ref _condBuf, ref _condSrv, condCdf);
        UploadFloatBuffer(device, ref _pdfBuf, ref _pdfSrv, pdf);

        _marginalData = marginalCdf;
        _condData = condCdf;
        _pdfData = pdf;
        _version++;
        _cachedEnvSrvPtr = envSrv.NativePointer;
        _hasValidCdf = true;
    }

    private static unsafe void UploadFloatBuffer(
        ID3D11Device device,
        ref ID3D11Buffer? buf,
        ref ID3D11ShaderResourceView? srv,
        float[] data)
    {
        srv?.Dispose(); srv = null;
        buf?.Dispose(); buf = null;

        int byteWidth = data.Length * sizeof(float);
        fixed (float* p = data)
        {
            buf = device.CreateBuffer(new BufferDescription
            {
                ByteWidth = byteWidth,
                Usage = ResourceUsage.Immutable,
                BindFlags = BindFlags.ShaderResource,
                MiscFlags = ResourceOptionFlags.BufferStructured,
                StructureByteStride = sizeof(float),
            }, new SubresourceData((IntPtr)p, byteWidth));
        }

        srv = device.CreateShaderResourceView(buf, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = ShaderResourceViewDimension.Buffer,
            Buffer = new BufferShaderResourceView
            {
                FirstElement = 0,
                NumElements = data.Length,
            },
        });
    }

    private unsafe void EnsurePipeline(ID3D11Device device)
    {
        if (_dummySrv != null && _devicePtr == device.NativePointer)
            return;

        ReleasePipeline();
        _devicePtr = device.NativePointer;

        var vsBytes = ShaderBytecodeCache.GetOrCompile("Cycles_VS_EnvCdf", DownsampleHlsl, "VS_EnvCdf", "vs_5_0", "cycles_envcdf");
        var psBytes = ShaderBytecodeCache.GetOrCompile("Cycles_PS_EnvCdf", DownsampleHlsl, "PS_EnvCdf", "ps_5_0", "cycles_envcdf");
        if (vsBytes != null && psBytes != null)
        {
            _vs = device.CreateVertexShader(vsBytes);
            _ps = device.CreatePixelShader(psBytes);
        }

        _samplerLinearClamp = device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            MaxLOD = float.MaxValue,
        });

        var blendDesc = new BlendDescription();
        blendDesc.RenderTarget[0] = new RenderTargetBlendDescription
        {
            IsBlendEnabled = false,
            RenderTargetWriteMask = ColorWriteEnable.All,
        };
        _blendCopy = device.CreateBlendState(blendDesc);

        _rasterNoCull = device.CreateRasterizerState(new RasterizerDescription
        {
            FillMode = FillMode.Solid,
            CullMode = CullMode.None,
            DepthClipEnable = false,
        });

        _depthDisabled = device.CreateDepthStencilState(new DepthStencilDescription
        {
            DepthEnable = false,
            DepthWriteMask = DepthWriteMask.Zero,
        });

        _downsampleTex = device.CreateTexture2D(new Texture2DDescription
        {
            Width = EnvW,
            Height = EnvH,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R16G16B16A16_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        });
        _downsampleRtv = device.CreateRenderTargetView(_downsampleTex);

        _stagingTex = device.CreateTexture2D(new Texture2DDescription
        {
            Width = EnvW,
            Height = EnvH,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R16G16B16A16_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
            BindFlags = BindFlags.None,
        });

        UploadFloatBuffer(device, ref _dummyBuf, ref _dummySrv, new[] { 1.0f });
    }

    private void ReleasePipeline()
    {
        _hasValidCdf = false;
        _cachedEnvSrvPtr = IntPtr.Zero;

        _marginalSrv?.Dispose(); _marginalSrv = null;
        _marginalBuf?.Dispose(); _marginalBuf = null;
        _condSrv?.Dispose(); _condSrv = null;
        _condBuf?.Dispose(); _condBuf = null;
        _pdfSrv?.Dispose(); _pdfSrv = null;
        _pdfBuf?.Dispose(); _pdfBuf = null;
        _dummySrv?.Dispose(); _dummySrv = null;
        _dummyBuf?.Dispose(); _dummyBuf = null;

        _downsampleRtv?.Dispose(); _downsampleRtv = null;
        _downsampleTex?.Dispose(); _downsampleTex = null;
        _stagingTex?.Dispose(); _stagingTex = null;

        _vs?.Dispose(); _vs = null;
        _ps?.Dispose(); _ps = null;
        _samplerLinearClamp?.Dispose(); _samplerLinearClamp = null;
        _blendCopy?.Dispose(); _blendCopy = null;
        _rasterNoCull?.Dispose(); _rasterNoCull = null;
        _depthDisabled?.Dispose(); _depthDisabled = null;

        _devicePtr = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleasePipeline();
    }
}
