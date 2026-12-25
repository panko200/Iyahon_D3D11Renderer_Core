using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.Effects;

/// <summary>
/// 入力テクスチャの不透明ピクセル位置と色を超軽量 CS (最大 128x128) でサンプリングし、
/// VS の StructuredBuffer (t7) 用 SRV としてキャッシュ提供するヘルパー。
/// </summary>
internal sealed class ParticleSpawnPointExtractor : IDisposable
{
    private const int MaxGridDim = 128;
    private const int MinGridDim = 16;
    private const int MaxSpawnPoints = 4096;

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtractCb
    {
        public int OutW;
        public int OutH;
        public int _pad0;
        public int _pad1;
    }

    // ASCII only for D3DCompile compatibility
    private const string ComputeShaderSource = @"
cbuffer ExtractCb : register(b0)
{
    int OutW;
    int OutH;
    int _pad0;
    int _pad1;
};

Texture2D<float4> gSrc : register(t0);
RWTexture2D<unorm float4> gDst : register(u0);
SamplerState gSamp : register(s0);

[numthreads(8, 8, 1)]
void CS_ExtractSpawnRgba(uint3 id : SV_DispatchThreadID)
{
    if ((int)id.x >= OutW || (int)id.y >= OutH)
        return;
    float2 uv = (float2(id.xy) + 0.5) / float2(OutW, OutH);
    gDst[id.xy] = saturate(gSrc.SampleLevel(gSamp, uv, 0));
}
";

    private IntPtr _devicePtr;
    private ID3D11ComputeShader? _cs;
    private ID3D11Buffer? _cb;
    private ID3D11SamplerState? _sampler;
    private ID3D11Texture2D? _uavTex;
    private ID3D11UnorderedAccessView? _uav;
    private ID3D11Texture2D? _stagingTex;
    private int _allocW;
    private int _allocH;

    private ID3D11Buffer? _spawnBuffer;
    private ID3D11ShaderResourceView? _spawnSrv;
    private int _spawnCapacity;

    private ID3D11Buffer? _dummyBuffer;
    private ID3D11ShaderResourceView? _dummySrv;

    private IntPtr _lastSrvPtr;
    private int _lastTexW;
    private int _lastTexH;
    private long _lastFrameSeq = -1;
    private GpuParticleSpawnPoint[] _lastPoints = Array.Empty<GpuParticleSpawnPoint>();

    public int LastPointCount => _lastPoints.Length;
    public GpuParticleSpawnPoint[] LastPoints => _lastPoints;

    public ID3D11ShaderResourceView? GetDummySrv(ID3D11Device device)
    {
        EnsureInitialized(device);
        return _dummySrv;
    }

    public ID3D11ShaderResourceView? ExtractOrReuse(
        ID3D11Device device,
        ID3D11DeviceContext ctx,
        ID3D11ShaderResourceView inputSrv,
        int texW,
        int texH,
        long frameSeq,
        out int pointCount)
    {
        EnsureInitialized(device);

        if (_cs == null || _cb == null || _sampler == null)
        {
            pointCount = 0;
            return _dummySrv;
        }

        if (_spawnSrv != null &&
            _lastSrvPtr == inputSrv.NativePointer &&
            _lastTexW == texW &&
            _lastTexH == texH &&
            frameSeq > 0 &&
            _lastFrameSeq == frameSeq)
        {
            pointCount = _lastPoints.Length;
            return pointCount > 0 ? _spawnSrv : _dummySrv;
        }

        ComputeGridSize(Math.Max(1, texW), Math.Max(1, texH), out int gridW, out int gridH);
        EnsureTargets(device, gridW, gridH);

        if (_uavTex == null || _uav == null || _stagingTex == null)
        {
            pointCount = 0;
            return _dummySrv;
        }

        var cbData = new ExtractCb { OutW = gridW, OutH = gridH };
        ctx.UpdateSubresource(in cbData, _cb);

        ctx.CSSetShader(_cs);
        ctx.CSSetConstantBuffer(0, _cb);
        ctx.CSSetShaderResource(0, inputSrv);
        ctx.CSSetSampler(0, _sampler);
        ctx.CSSetUnorderedAccessView(0, _uav);
        ctx.Dispatch((gridW + 7) / 8, (gridH + 7) / 8, 1);

        ctx.CSSetUnorderedAccessView(0, null!);
        ctx.CSSetShaderResource(0, null!);
        ctx.CSSetConstantBuffer(0, null!);
        ctx.CSSetShader(null);

        ctx.CopyResource(_stagingTex, _uavTex);

        var candidates = new List<GpuParticleSpawnPoint>(1024);
        unsafe
        {
            var mapped = ctx.Map(_stagingTex, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                byte* basePtr = (byte*)mapped.DataPointer.ToPointer();
                int rowPitch = mapped.RowPitch;
                for (int y = 0; y < gridH; y++)
                {
                    byte* row = basePtr + y * rowPitch;
                    float v = (y + 0.5f) / gridH;
                    for (int x = 0; x < gridW; x++)
                    {
                        byte* px = row + x * 4;
                        byte aByte = px[3];
                        if (aByte < 26)
                            continue;

                        float a = aByte / 255f;
                        float rSrgb = Math.Clamp((px[0] / 255f) / a, 0f, 1f);
                        float gSrgb = Math.Clamp((px[1] / 255f) / a, 0f, 1f);
                        float bSrgb = Math.Clamp((px[2] / 255f) / a, 0f, 1f);

                        candidates.Add(new GpuParticleSpawnPoint
                        {
                            Uv = new Vector2((x + 0.5f) / gridW, v),
                            LinearColor = new Vector4(
                                ParticleSimulationConfig.SrgbChannelToLinear(rSrgb),
                                ParticleSimulationConfig.SrgbChannelToLinear(gSrgb),
                                ParticleSimulationConfig.SrgbChannelToLinear(bSrgb),
                                a),
                        });
                    }
                }
            }
            finally
            {
                ctx.Unmap(_stagingTex, 0);
            }
        }

        if (candidates.Count == 0)
        {
            _lastPoints = Array.Empty<GpuParticleSpawnPoint>();
            _lastSrvPtr = inputSrv.NativePointer;
            _lastTexW = texW;
            _lastTexH = texH;
            _lastFrameSeq = frameSeq;
            pointCount = 0;
            return _dummySrv;
        }

        GpuParticleSpawnPoint[] finalPoints;
        if (candidates.Count <= MaxSpawnPoints)
        {
            finalPoints = candidates.ToArray();
        }
        else
        {
            finalPoints = new GpuParticleSpawnPoint[MaxSpawnPoints];
            double step = (double)candidates.Count / MaxSpawnPoints;
            for (int i = 0; i < MaxSpawnPoints; i++)
                finalPoints[i] = candidates[Math.Min(candidates.Count - 1, (int)(i * step))];
        }

        UploadSpawnPoints(device, ctx, finalPoints);

        _lastPoints = finalPoints;
        _lastSrvPtr = inputSrv.NativePointer;
        _lastTexW = texW;
        _lastTexH = texH;
        _lastFrameSeq = frameSeq;

        pointCount = _lastPoints.Length;
        return _spawnSrv ?? _dummySrv;
    }

    private static void ComputeGridSize(int texW, int texH, out int gridW, out int gridH)
    {
        if (texW >= texH)
        {
            gridW = Math.Clamp(texW / 4, MinGridDim, MaxGridDim);
            gridH = Math.Clamp((int)MathF.Round(gridW * (texH / (float)Math.Max(1, texW))), MinGridDim, MaxGridDim);
        }
        else
        {
            gridH = Math.Clamp(texH / 4, MinGridDim, MaxGridDim);
            gridW = Math.Clamp((int)MathF.Round(gridH * (texW / (float)Math.Max(1, texH))), MinGridDim, MaxGridDim);
        }
    }

    private void EnsureInitialized(ID3D11Device device)
    {
        if (_devicePtr == device.NativePointer && _cs != null)
            return;

        DisposeDeviceResources();
        _devicePtr = device.NativePointer;

        var csBytes = ShaderBytecodeCache.GetOrCompile(
            "Particle_CS_SpawnRgba", ComputeShaderSource, "CS_ExtractSpawnRgba", "cs_5_0", "particle_spawn");
        if (csBytes != null)
            _cs = device.CreateComputeShader(csBytes);

        _cb = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<ExtractCb>(), BindFlags.ConstantBuffer));
        _sampler = device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            ComparisonFunction = ComparisonFunction.Always,
            MaxLOD = float.MaxValue,
        });

        unsafe
        {
            var dummy = new GpuParticleSpawnPoint { Uv = new Vector2(0.5f, 0.5f), LinearColor = Vector4.One };
            int stride = Marshal.SizeOf<GpuParticleSpawnPoint>();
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
    }

    private void EnsureTargets(ID3D11Device device, int w, int h)
    {
        if (_uavTex != null && _allocW == w && _allocH == h)
            return;

        _uav?.Dispose(); _uav = null;
        _uavTex?.Dispose(); _uavTex = null;
        _stagingTex?.Dispose(); _stagingTex = null;

        _uavTex = device.CreateTexture2D(new Texture2DDescription
        {
            Width = w,
            Height = h,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R8G8B8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.UnorderedAccess,
        });
        _uav = device.CreateUnorderedAccessView(_uavTex);

        _stagingTex = device.CreateTexture2D(new Texture2DDescription
        {
            Width = w,
            Height = h,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R8G8B8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
        });

        _allocW = w;
        _allocH = h;
    }

    private unsafe void UploadSpawnPoints(ID3D11Device device, ID3D11DeviceContext ctx, GpuParticleSpawnPoint[] points)
    {
        int stride = Marshal.SizeOf<GpuParticleSpawnPoint>();
        if (_spawnBuffer == null || _spawnCapacity < points.Length)
        {
            _spawnSrv?.Dispose(); _spawnSrv = null;
            _spawnBuffer?.Dispose(); _spawnBuffer = null;

            _spawnCapacity = Math.Max(points.Length, 256);
            _spawnBuffer = device.CreateBuffer(new BufferDescription(
                stride * _spawnCapacity,
                BindFlags.ShaderResource,
                ResourceUsage.Dynamic,
                CpuAccessFlags.Write,
                ResourceOptionFlags.BufferStructured,
                stride));
            _spawnSrv = device.CreateShaderResourceView(_spawnBuffer, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = ShaderResourceViewDimension.Buffer,
                Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = _spawnCapacity },
            });
        }

        var mapped = ctx.Map(_spawnBuffer, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var src = MemoryMarshal.AsBytes(points.AsSpan());
            var dst = new Span<byte>(mapped.DataPointer.ToPointer(), src.Length);
            src.CopyTo(dst);
        }
        finally
        {
            ctx.Unmap(_spawnBuffer, 0);
        }
    }

    private void DisposeDeviceResources()
    {
        _uav?.Dispose(); _uav = null;
        _uavTex?.Dispose(); _uavTex = null;
        _stagingTex?.Dispose(); _stagingTex = null;
        _allocW = 0; _allocH = 0;

        _spawnSrv?.Dispose(); _spawnSrv = null;
        _spawnBuffer?.Dispose(); _spawnBuffer = null;
        _spawnCapacity = 0;

        _dummySrv?.Dispose(); _dummySrv = null;
        _dummyBuffer?.Dispose(); _dummyBuffer = null;

        _cs?.Dispose(); _cs = null;
        _cb?.Dispose(); _cb = null;
        _sampler?.Dispose(); _sampler = null;

        _lastSrvPtr = IntPtr.Zero;
        _lastFrameSeq = -1;
        _lastPoints = Array.Empty<GpuParticleSpawnPoint>();
        _devicePtr = IntPtr.Zero;
    }

    public void Dispose()
    {
        DisposeDeviceResources();
    }
}
