using System;
using System.Runtime.InteropServices;
using Iyahon_D3D11Renderer_Core.Lighting;
using Vortice.Direct3D11;
using Vortice.DXGI;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Cycles;

/// <summary>
/// Phase 9A D3D11 Compute Shader パストレーシングバックエンド。
/// 静的ジオメトリ（BLAS / TriPos / TriAttr）の GPU バッファ転送をキャッシュし、
/// 未変更フレームでの PCIe 再転送をスキップする。
/// </summary>
internal sealed class D3D11CyclesTraceBackend : ICyclesTraceBackend
{
    private IntPtr _devicePtr;
    private bool _disposed;

    private ID3D11ComputeShader? _csPathTrace;
    private ID3D11Buffer? _cbFrame;
    private ID3D11SamplerState? _samplerLinearWrap;
    private ID3D11SamplerState? _samplerLinearClamp;
    private ID3D11Texture2D? _dummyEnvTex;
    private ID3D11ShaderResourceView? _dummyEnvSrv;

    private readonly DynamicStructuredBuffer<CyclesBvhNode> _tlasBuf = new();
    private readonly DynamicStructuredBuffer<CyclesInstance> _instanceBuf = new();
    private readonly DynamicStructuredBuffer<CyclesBvhNode> _blasBuf = new();
    private readonly DynamicStructuredBuffer<CyclesTriPos> _triPosBuf = new();
    private readonly DynamicStructuredBuffer<CyclesTriAttr> _triAttrBuf = new();
    private readonly DynamicStructuredBuffer<CyclesMaterial> _materialBuf = new();
    private readonly DynamicStructuredBuffer<CyclesLight> _lightBuf = new();
    private readonly DynamicStructuredBuffer<CyclesEmissiveTri> _emissiveTriBuf = new();

    private bool _hasUploadedGeometry;
    private ulong _lastGeomSig;

    public string BackendName => "D3D11 Compute (BVH2)";
    public bool LastGeometryUploaded { get; private set; }

    public bool EnsureReady(ID3D11Device d3d)
    {
        if (_disposed) return false;
        if (_csPathTrace != null && _devicePtr == d3d.NativePointer)
            return true;

        ReleaseDeviceResources();
        _devicePtr = d3d.NativePointer;

        var ptBytes = ShaderBytecodeCache.GetOrCompile(
            "Cycles_CS_PathTrace", CyclesShaderCode.PathTraceHlsl, "CS_CyclesPathTrace", "cs_5_0", "cycles_pt");
        if (ptBytes != null) _csPathTrace = d3d.CreateComputeShader(ptBytes);

        _cbFrame = d3d.CreateBuffer(new BufferDescription(Marshal.SizeOf<CbCyclesFrame>(), BindFlags.ConstantBuffer));

        _samplerLinearWrap = d3d.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Wrap,
            AddressV = TextureAddressMode.Wrap,
            AddressW = TextureAddressMode.Wrap,
            MaxLOD = float.MaxValue,
        });

        _samplerLinearClamp = d3d.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            MaxLOD = float.MaxValue,
        });

        _dummyEnvTex = CreateDummyEnvTexture(d3d);
        _dummyEnvSrv = d3d.CreateShaderResourceView(_dummyEnvTex);

        return _csPathTrace != null && _cbFrame != null;
    }

    public void UploadScene(ID3D11Device d3d, ID3D11DeviceContext ctx, CyclesSceneData scene, bool geometryChanged)
    {
        bool needGeomUpload = geometryChanged
            || !_hasUploadedGeometry
            || _lastGeomSig != scene.GeometrySignature
            || _blasBuf.ShaderResourceView == null
            || _triPosBuf.ShaderResourceView == null
            || _triAttrBuf.ShaderResourceView == null;

        _tlasBuf.Update(d3d, ctx, scene.TlasNodes.AsSpan());
        _instanceBuf.Update(d3d, ctx, scene.Instances.AsSpan());

        if (needGeomUpload)
        {
            _blasBuf.Update(d3d, ctx, scene.BlasNodes.AsSpan());
            _triPosBuf.Update(d3d, ctx, scene.TriPos.AsSpan());
            _triAttrBuf.Update(d3d, ctx, scene.TriAttr.AsSpan());
            _lastGeomSig = scene.GeometrySignature;
            _hasUploadedGeometry = true;
            LastGeometryUploaded = true;
        }
        else
        {
            LastGeometryUploaded = false;
        }

        _materialBuf.Update(d3d, ctx, scene.Materials.AsSpan());
        _lightBuf.Update(d3d, ctx, scene.Lights.AsSpan());
        _emissiveTriBuf.Update(d3d, ctx, scene.EmissiveTris.AsSpan());
    }

    public void TraceSamples(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        in CyclesTraceDispatchInputs inputs,
        in CbCyclesFrame baseFrameCb)
    {
        if (_csPathTrace == null || _cbFrame == null) return;

        int groupsX = (inputs.TraceWidth + 7) / 8;
        int groupsY = (inputs.TraceHeight + 7) / 8;

        ctx.OMSetRenderTargets(0, Array.Empty<ID3D11RenderTargetView>(), null);
        ctx.CSSetShader(_csPathTrace);
        ctx.CSSetConstantBuffer(0, _cbFrame);
        ctx.CSSetShaderResources(0, new ID3D11ShaderResourceView[]
        {
            _tlasBuf.ShaderResourceView!,
            _instanceBuf.ShaderResourceView!,
            _blasBuf.ShaderResourceView!,
            _triPosBuf.ShaderResourceView!,
            _triAttrBuf.ShaderResourceView!,
            _materialBuf.ShaderResourceView!,
            _lightBuf.ShaderResourceView!,
            inputs.Atlas.ArraySrv!,
            inputs.EnvSrv ?? _dummyEnvSrv!,
            inputs.EnvImportance.MarginalCdfSrv!,
            inputs.EnvImportance.CondCdfSrv!,
            inputs.EnvImportance.PdfSrv!,
            _emissiveTriBuf.ShaderResourceView!,
        });
        ctx.CSSetSamplers(0, new[]
        {
            _samplerLinearWrap!,
            _samplerLinearClamp!,
            inputs.EnvSampler ?? _samplerLinearClamp!,
        });
        ctx.CSSetUnorderedAccessViews(0, new[]
        {
            inputs.AccumUav,
            inputs.AlbedoUav,
            inputs.NormalDepthUav,
            inputs.StatsUav,
        });

        int totalSamples = inputs.TotalSamples;
        int batchSize = Math.Max(1, inputs.BatchSize);
        int batchesDone = 0;

        for (int sampleOffset = 0; sampleOffset < totalSamples; sampleOffset += batchSize)
        {
            int count = Math.Min(batchSize, totalSamples - sampleOffset);
            var frameCb = baseFrameCb;
            frameCb.SamplesThisPass = count;
            frameCb.SampleOffset = sampleOffset;
            frameCb.FrameSeed = baseFrameCb.FrameSeed;

            ctx.UpdateSubresource(in frameCb, _cbFrame);
            ctx.Dispatch(groupsX, groupsY, 1);

            batchesDone++;
            if ((batchesDone & 1) == 0 && sampleOffset + count < totalSamples)
            {
                ctx.Flush();
            }
        }

        ClearComputeBindings(ctx);
    }

    internal static void ClearComputeBindings(ID3D11DeviceContext ctx)
    {
        ctx.CSSetShader(null);
        ctx.CSSetUnorderedAccessViews(0, new ID3D11UnorderedAccessView[] { null!, null!, null!, null! });
        ctx.CSSetShaderResources(0, new ID3D11ShaderResourceView[] { null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null! });
        ctx.CSSetSamplers(0, new ID3D11SamplerState[] { null!, null!, null! });
        ctx.CSSetConstantBuffer(0, null);
    }

    private static unsafe ID3D11Texture2D CreateDummyEnvTexture(ID3D11Device device)
    {
        uint blackPixel = 0xFF000000u;
        return device.CreateTexture2D(new Texture2DDescription
        {
            Width = 1,
            Height = 1,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R8G8B8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Immutable,
            BindFlags = BindFlags.ShaderResource,
        }, new[] { new SubresourceData((IntPtr)(&blackPixel), 4) });
    }

    private void ReleaseDeviceResources()
    {
        _csPathTrace?.Dispose(); _csPathTrace = null;
        _cbFrame?.Dispose(); _cbFrame = null;
        _samplerLinearWrap?.Dispose(); _samplerLinearWrap = null;
        _samplerLinearClamp?.Dispose(); _samplerLinearClamp = null;
        _dummyEnvSrv?.Dispose(); _dummyEnvSrv = null;
        _dummyEnvTex?.Dispose(); _dummyEnvTex = null;
        _hasUploadedGeometry = false;
        _lastGeomSig = 0;
        _devicePtr = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseDeviceResources();
        _tlasBuf.Dispose();
        _instanceBuf.Dispose();
        _blasBuf.Dispose();
        _triPosBuf.Dispose();
        _triAttrBuf.Dispose();
        _materialBuf.Dispose();
        _lightBuf.Dispose();
        _emissiveTriBuf.Dispose();
    }
}
