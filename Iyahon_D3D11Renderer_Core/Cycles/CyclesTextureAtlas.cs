using System;
using System.Collections.Generic;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Cycles;

/// <summary>
/// Cycles Compute Shader が任意枚数の Albedo / Normal / ORM / Emissive / 2Dレイヤーテクスチャを
/// 単一バインドで参照できるよう GPU Texture2DArray にブリット集約するアトラスマネージャ。
/// </summary>
internal sealed class CyclesTextureAtlas : IDisposable
{
    public const int MaxSlices = 1024;

    private const string BlitShaderSource = @"
Texture2D    gSrc          : register(t0);
SamplerState gLinearClamp  : register(s0);

struct VSOut
{
    float4 Pos : SV_POSITION;
    float2 UV  : TEXCOORD0;
};

VSOut VS_AtlasBlit(uint vid : SV_VertexID)
{
    VSOut o;
    float2 uv = float2((vid << 1) & 2, vid & 2);
    o.Pos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
    o.UV = uv;
    return o;
}

float4 PS_AtlasBlit(VSOut input) : SV_Target
{
    return gSrc.Sample(gLinearClamp, input.UV);
}
";

    private readonly struct SlotRequest
    {
        public readonly ID3D11ShaderResourceView Srv;
        public readonly IntPtr Ptr;
        public readonly bool IsDynamic;
        public SlotRequest(ID3D11ShaderResourceView srv, IntPtr ptr, bool isDynamic)
        {
            Srv = srv;
            Ptr = ptr;
            IsDynamic = isDynamic;
        }
    }

    private IntPtr _devicePtr;
    private ID3D11VertexShader? _vs;
    private ID3D11PixelShader? _ps;
    private ID3D11SamplerState? _samplerLinear;
    private ID3D11BlendState? _blendCopy;
    private ID3D11RasterizerState? _rasterNoCull;
    private ID3D11DepthStencilState? _depthDisabled;

    private ID3D11Texture2D? _arrayTex;
    private ID3D11ShaderResourceView? _arraySrv;
    private ID3D11RenderTargetView?[] _sliceRtvs = Array.Empty<ID3D11RenderTargetView?>();
    private int _sliceSize;
    private int _capacity;

    private readonly List<SlotRequest> _frameRequests = new();
    private readonly Dictionary<IntPtr, int> _ptrToSlice = new();
    private readonly Dictionary<IntPtr, int> _srcDimCache = new();
    private readonly IntPtr[] _cachedSlicePtrs = new IntPtr[MaxSlices];
    private ulong _version;
    private bool _disposed;

    public ID3D11ShaderResourceView? ArraySrv => _arraySrv;
    public ID3D11Texture2D? ArrayTex => _arrayTex;
    public int SliceSize => _sliceSize;
    public int Capacity => _capacity;
    public ulong Version => _version;
    public int SliceCount => _frameRequests.Count;

    public void BeginFrame()
    {
        _frameRequests.Clear();
        _ptrToSlice.Clear();
    }

    public int RegisterTexture(ID3D11ShaderResourceView? srv, bool isDynamic)
    {
        if (srv == null || srv.NativePointer == IntPtr.Zero)
            return -1;

        IntPtr ptr = srv.NativePointer;
        if (_ptrToSlice.TryGetValue(ptr, out int existingIdx))
            return existingIdx;

        if (_frameRequests.Count >= MaxSlices)
            return -1;

        int slice = _frameRequests.Count;
        _ptrToSlice[ptr] = slice;
        _frameRequests.Add(new SlotRequest(srv, ptr, isDynamic));
        return slice;
    }

    public void Commit(ID3D11Device device, ID3D11DeviceContext ctx)
    {
        if (_disposed) return;

        EnsurePipeline(device);

        int count = _frameRequests.Count;
        if (count == 0)
        {
            // 空でも CS t7 にバインドできるよう 1x1x1 ダミーを確保
            EnsureArrayCapacity(device, minSlices: 1, sliceSize: 64);
            return;
        }

        int alignedCap = Math.Min(MaxSlices, ((Math.Max(1, count) + 31) / 32) * 32);
        int userMaxTex = (int)D3D11RendererSettings.Default.ModelMaxTextureSize;
        int hardMax = userMaxTex > 0 ? Math.Min(2048, userMaxTex) : 2048;

        int maxSrcDim = 64;
        for (int i = 0; i < count; i++)
        {
            int d = QuerySourceMaxDim(_frameRequests[i].Srv);
            if (d > maxSrcDim) maxSrcDim = d;
            if (maxSrcDim >= hardMax) { maxSrcDim = hardMax; break; }
        }
        int clampedMaxSrc = NextPow2Clamped(Math.Min(maxSrcDim, hardMax), 64, 2048);

        int budgetSlice;
        if ((long)alignedCap * 2048L * 2048L * 4L <= 512L * 1024L * 1024L)
            budgetSlice = 2048;
        else if ((long)alignedCap * 1024L * 1024L * 4L <= 768L * 1024L * 1024L)
            budgetSlice = 1024;
        else if ((long)alignedCap * 512L * 512L * 4L <= 768L * 1024L * 1024L)
            budgetSlice = 512;
        else
            budgetSlice = 256;

        int targetSliceSize = Math.Min(budgetSlice, clampedMaxSrc);
        bool recreated = EnsureArrayCapacity(device, count, targetSliceSize);

        if (_vs == null || _ps == null || _arrayTex == null) return;

        // 必要スライスだけブリット描画
        bool beganPipeline = false;
        for (int i = 0; i < count; i++)
        {
            var req = _frameRequests[i];
            if (req.Srv.NativePointer == IntPtr.Zero) continue;

            bool needsBlit = recreated || req.IsDynamic || _cachedSlicePtrs[i] != req.Ptr;
            if (!needsBlit) continue;

            var rtv = _sliceRtvs[i];
            if (rtv == null) continue;

            if (!beganPipeline)
            {
                beganPipeline = true;
                ctx.OMSetBlendState(_blendCopy, null, unchecked((int)0xFFFFFFFF));
                ctx.OMSetDepthStencilState(_depthDisabled, 0);
                ctx.RSSetState(_rasterNoCull);
                ctx.RSSetViewport(new Viewport(0, 0, _sliceSize, _sliceSize, 0f, 1f));
                ctx.IASetInputLayout(null);
                ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                ctx.VSSetShader(_vs);
                ctx.PSSetShader(_ps);
                ctx.PSSetSampler(0, _samplerLinear);
            }

            ctx.OMSetRenderTargets(rtv, null);
            ctx.PSSetShaderResource(0, req.Srv);
            ctx.Draw(3, 0);
            _cachedSlicePtrs[i] = req.Ptr;
        }

        if (beganPipeline)
        {
            ctx.PSSetShaderResource(0, null!);
            ctx.OMSetRenderTargets(0, Array.Empty<ID3D11RenderTargetView>(), null);
            _version++;
        }
    }

    private void EnsurePipeline(ID3D11Device device)
    {
        if (_vs != null && _devicePtr == device.NativePointer) return;

        ReleasePipeline();
        _devicePtr = device.NativePointer;

        var vsBytes = ShaderBytecodeCache.GetOrCompile("Cycles_VS_AtlasBlit", BlitShaderSource, "VS_AtlasBlit", "vs_5_0", "cycles_atlas");
        var psBytes = ShaderBytecodeCache.GetOrCompile("Cycles_PS_AtlasBlit_v2", BlitShaderSource, "PS_AtlasBlit", "ps_5_0", "cycles_atlas");
        if (vsBytes != null && psBytes != null)
        {
            _vs = device.CreateVertexShader(vsBytes);
            _ps = device.CreatePixelShader(psBytes);
        }

        _samplerLinear = device.CreateSamplerState(new SamplerDescription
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
    }

    private bool EnsureArrayCapacity(ID3D11Device device, int minSlices, int sliceSize)
    {
        int aligned = ((Math.Max(1, minSlices) + 31) / 32) * 32;
        int targetCap = Math.Min(MaxSlices, aligned);
        if (_arrayTex != null && _devicePtr == device.NativePointer && _capacity >= targetCap && _sliceSize == sliceSize)
            return false;

        ReleaseArray();
        _capacity = targetCap;
        _sliceSize = sliceSize;

        _arrayTex = device.CreateTexture2D(new Texture2DDescription
        {
            Width = sliceSize,
            Height = sliceSize,
            MipLevels = 1,
            ArraySize = targetCap,
            Format = Format.R8G8B8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        });

        _arraySrv = device.CreateShaderResourceView(_arrayTex, new ShaderResourceViewDescription
        {
            Format = Format.R8G8B8A8_UNorm,
            ViewDimension = ShaderResourceViewDimension.Texture2DArray,
            Texture2DArray = new Texture2DArrayShaderResourceView
            {
                MipLevels = 1,
                MostDetailedMip = 0,
                FirstArraySlice = 0,
                ArraySize = targetCap,
            },
        });

        _sliceRtvs = new ID3D11RenderTargetView?[targetCap];
        for (int i = 0; i < targetCap; i++)
        {
            _sliceRtvs[i] = device.CreateRenderTargetView(_arrayTex, new RenderTargetViewDescription
            {
                Format = Format.R8G8B8A8_UNorm,
                ViewDimension = RenderTargetViewDimension.Texture2DArray,
                Texture2DArray = new Texture2DArrayRenderTargetView
                {
                    MipSlice = 0,
                    FirstArraySlice = i,
                    ArraySize = 1,
                },
            });
            _cachedSlicePtrs[i] = IntPtr.Zero;
        }
        _version++;
        return true;
    }

    private void ReleaseArray()
    {
        for (int i = 0; i < _sliceRtvs.Length; i++)
        {
            _sliceRtvs[i]?.Dispose();
            _sliceRtvs[i] = null;
        }
        _sliceRtvs = Array.Empty<ID3D11RenderTargetView?>();
        _arraySrv?.Dispose(); _arraySrv = null;
        _arrayTex?.Dispose(); _arrayTex = null;
        _capacity = 0;
        Array.Clear(_cachedSlicePtrs, 0, _cachedSlicePtrs.Length);
    }

    private void ReleasePipeline()
    {
        ReleaseArray();
        _vs?.Dispose(); _vs = null;
        _ps?.Dispose(); _ps = null;
        _samplerLinear?.Dispose(); _samplerLinear = null;
        _blendCopy?.Dispose(); _blendCopy = null;
        _rasterNoCull?.Dispose(); _rasterNoCull = null;
        _depthDisabled?.Dispose(); _depthDisabled = null;
        _devicePtr = IntPtr.Zero;
    }

    private int QuerySourceMaxDim(ID3D11ShaderResourceView srv)
    {
        IntPtr ptr = srv.NativePointer;
        if (ptr == IntPtr.Zero) return 1024;
        if (_srcDimCache.TryGetValue(ptr, out int cached))
            return cached;

        if (_srcDimCache.Count > 4096)
            _srcDimCache.Clear();

        int maxDim = 1024;
        try
        {
            using var res = srv.Resource;
            using var tex2d = res?.QueryInterfaceOrNull<ID3D11Texture2D>();
            if (tex2d != null)
            {
                var desc = tex2d.Description;
                maxDim = Math.Max(desc.Width, desc.Height);
            }
        }
        catch
        {
            maxDim = 1024;
        }
        _srcDimCache[ptr] = maxDim;
        return maxDim;
    }

    private static int NextPow2Clamped(int value, int min, int max)
    {
        int p = min;
        while (p < value && p < max)
            p <<= 1;
        return Math.Clamp(p, min, max);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _srcDimCache.Clear();
        ReleasePipeline();
    }
}
