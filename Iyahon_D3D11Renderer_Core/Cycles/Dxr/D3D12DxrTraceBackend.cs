using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Iyahon_D3D11Renderer_Core.Cycles.Dxr.D3D12Native;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Cycles.Dxr;

/// <summary>
/// Phase 9B: Hardware D3D12 / DXR 1.1 (RayQuery) Cycles Trace Backend.
/// Matches the D3D11 adapter LUID, caches DXR BLAS per CyclesBlas.GeometryId,
/// shares textures GPU-to-GPU via NT shared handles, and executes cs_6_5 DXIL.
/// </summary>
internal sealed unsafe class D3D12DxrTraceBackend : ICyclesTraceBackend
{
    private const int MaxCachedBlas = 256;
    private const int CbSlotStride = 512; // 480B aligned up to 256B
    private const int MaxDispatchesPerChunk = 8;
    private const int HeapDescriptorCount = 32; // SRVs 0..12, UAVs 13..16

    private static readonly object s_statusLock = new();
    private static string s_lastStatus = "DXR 1.1: 未初期化（Cycles 初回レンダリング時に判定）";

    public static string GetStatusMessage()
    {
        lock (s_statusLock) return s_lastStatus;
    }

    private static void SetStatus(string msg)
    {
        lock (s_statusLock) s_lastStatus = msg;
    }

    private sealed class GpuBufferPair : IDisposable
    {
        public IntPtr UploadRes;
        public IntPtr DefaultRes;
        public int CapacityBytes;
        public int ElementCount;
        public int StrideBytes;
        public int DefaultState = D3D12_RESOURCE_STATE_COMMON;

        public void ReleaseAll()
        {
            SafeRelease(ref UploadRes);
            SafeRelease(ref DefaultRes);
            CapacityBytes = 0;
            ElementCount = 0;
            DefaultState = D3D12_RESOURCE_STATE_COMMON;
        }

        public void Dispose() => ReleaseAll();
    }

    private sealed class DxrBlasEntry : IDisposable
    {
        public long GeometryId;
        public IntPtr ResultRes;
        public ulong GpuVa;
        public int TriCount;

        public void Dispose()
        {
            SafeRelease(ref ResultRes);
            GpuVa = 0;
        }
    }

    private IntPtr _d3d11DevicePtr;
    private IntPtr _d3d11Device1;
    private IntPtr _d3d11Device5;
    private IntPtr _d3d11Context4;
    private IntPtr _d3d11SharedFence;

    private IntPtr _device5;
    private IntPtr _cmdQueue;
    private IntPtr _cmdAlloc;
    private IntPtr _cmdList;
    private IntPtr _fence;
    private IntPtr _fenceEvent;
    private ulong _fenceValue;

    private IntPtr _d3d12SharedFence;
    private ulong _sharedFenceValue;

    private IntPtr _rootSig;
    private IntPtr _pso;
    private IntPtr _descHeap;
    private uint _descIncSize;
    private ulong _heapCpuStart;
    private ulong _heapGpuStart;

    private IntPtr _cbUploadRes;
    private byte* _cbMappedPtr;
    private ulong _cbGpuBase;

    // Scene buffers
    private readonly GpuBufferPair _instBuf = new();
    private readonly GpuBufferPair _triPosBuf = new();
    private readonly GpuBufferPair _triAttrBuf = new();
    private readonly GpuBufferPair _matBuf = new();
    private readonly GpuBufferPair _lightBuf = new();
    private readonly GpuBufferPair _emissiveBuf = new();
    private readonly GpuBufferPair _envMarginalBuf = new();
    private readonly GpuBufferPair _envCondBuf = new();
    private readonly GpuBufferPair _envPdfBuf = new();
    private IntPtr _dummyUintBuf;

    // DXR Acceleration structures & scratch
    private readonly Dictionary<long, DxrBlasEntry> _blasCache = new();
    private readonly List<long> _blasLru = new();
    private readonly HashSet<long> _usedBlasThisFrame = new();
    private readonly Dictionary<int, ulong> _triBaseToBlasVa = new();
    private IntPtr _tlasResultRes;
    private ulong _tlasResultBytes;
    private ulong _tlasGpuVa;
    private IntPtr _tlasInstanceUploadRes;
    private int _tlasInstanceUploadBytes;
    private IntPtr _scratchRes;
    private ulong _scratchBytes;
    private int _validTlasInstanceCount;
    private readonly List<IntPtr> _pendingRelease = new();

    private bool _hasUploadedGeom;
    private ulong _lastGeomSig;
    private ulong _envCdfVersion;

    // Shared output targets (D3D12 -> D3D11)
    private int _outW;
    private int _outH;
    private IntPtr _d3d12AccumRes;
    private IntPtr _d3d12AlbedoRes;
    private IntPtr _d3d12NormalDepthRes;
    private IntPtr _d3d12StatsRes;
    private ID3D11Texture2D? _d3d11SharedAccumTex;
    private ID3D11Texture2D? _d3d11SharedAlbedoTex;
    private ID3D11Texture2D? _d3d11SharedNormalDepthTex;
    private ID3D11Texture2D? _d3d11SharedStatsTex;

    // Shared Atlas (D3D11 -> D3D12)
    private int _sharedAtlasSize;
    private int _sharedAtlasCap;
    private ulong _atlasVersion = ulong.MaxValue;
    private IntPtr _d3d12AtlasRes;
    private ID3D11Texture2D? _d3d11SharedAtlasTex;
    private IntPtr _dummyAtlasRes;

    // Shared EnvMap (D3D11 -> D3D12)
    private IntPtr _cachedEnvSrvPtr;
    private int _sharedEnvW;
    private int _sharedEnvH;
    private int _sharedEnvMips;
    private uint _sharedEnvFmt;
    private IntPtr _d3d12EnvRes;
    private ID3D11Texture2D? _d3d11SharedEnvTex;
    private IntPtr _dummyEnvRes;

    private string _adapterName = "GPU";
    private bool _disabledByError;
    private bool _disposed;

    public string BackendName => $"D3D12 DXR 1.1 (RayQuery / {_adapterName})";
    public bool LastGeometryUploaded { get; private set; }
    public bool IsDisabled => _disabledByError;

    public void MarkFailed(string reason)
    {
        _disabledByError = true;
        SetStatus($"DXR 1.1 フォールバック中 -> D3D11 Compute ({reason})");
    }

    public bool EnsureReady(ID3D11Device d3d)
    {
        if (_disposed || _disabledByError) return false;
        if (_device5 != IntPtr.Zero && _d3d11DevicePtr == d3d.NativePointer)
            return true;

        ReleaseAll();
        _d3d11DevicePtr = d3d.NativePointer;

        try
        {
            AssertStructLayouts();

            ulong adapterLuid;
            string adapterDescName;
            using (var dxgiDev = d3d.QueryInterface<IDXGIDevice>())
            using (var adapter = dxgiDev.GetAdapter())
            {
                var desc = adapter.Description;
                adapterDescName = desc.Description?.Trim() ?? "GPU";
                var luid = desc.Luid;
                adapterLuid = ((ulong)(uint)luid.HighPart << 32) | (uint)luid.LowPart;
            }
            _adapterName = adapterDescName;

            int hr = CreateDXGIFactory1(in IID_IDXGIFactory4, out IntPtr factory4);
            if (hr < 0 || factory4 == IntPtr.Zero)
                return FailInit($"CreateDXGIFactory1 failed (0x{hr:X8})");

            IntPtr dxgiAdapter1 = IntPtr.Zero;
            try
            {
                hr = DxgiFactory4EnumAdapterByLuid(factory4, adapterLuid, in IID_IDXGIAdapter1, out dxgiAdapter1);
            }
            finally
            {
                SafeRelease(ref factory4);
            }
            if (hr < 0 || dxgiAdapter1 == IntPtr.Zero)
                return FailInit($"EnumAdapterByLuid failed (0x{hr:X8})");

            try
            {
                hr = D3D12CreateDevice(dxgiAdapter1, D3D_FEATURE_LEVEL_12_0, in IID_ID3D12Device5, out _device5);
            }
            finally
            {
                SafeRelease(ref dxgiAdapter1);
            }
            if (hr < 0 || _device5 == IntPtr.Zero)
                return FailInit($"D3D12 非対応 ({_adapterName}, 0x{hr:X8}) — D3D11 Compute で稼働");

            hr = DeviceCheckOptions5(_device5, out var opts5);
            if (hr < 0 || opts5.RaytracingTier < D3D12_RAYTRACING_TIER_1_1)
                return FailInit($"DXR 1.1 非対応 ({_adapterName}, Tier={opts5.RaytracingTier}) — D3D11 Compute で稼働");

            if (QueryInterface(d3d.NativePointer, in IID_ID3D11Device1, out _d3d11Device1) < 0 || _d3d11Device1 == IntPtr.Zero)
                return FailInit("ID3D11Device1 取得失敗");

            QueryInterface(d3d.NativePointer, in IID_ID3D11Device5, out _d3d11Device5);
            QueryInterface(d3d.ImmediateContext.NativePointer, in IID_ID3D11DeviceContext4, out _d3d11Context4);

            var qDesc = new D3D12_COMMAND_QUEUE_DESC { Type = D3D12_COMMAND_LIST_TYPE_DIRECT, Priority = 0, Flags = 0, NodeMask = 0 };
            if ((hr = DeviceCreateCommandQueue(_device5, in qDesc, out _cmdQueue)) < 0)
                return FailInit($"CreateCommandQueue failed (0x{hr:X8})");

            if ((hr = DeviceCreateCommandAllocator(_device5, D3D12_COMMAND_LIST_TYPE_DIRECT, out _cmdAlloc)) < 0)
                return FailInit($"CreateCommandAllocator failed (0x{hr:X8})");

            if ((hr = DeviceCreateCommandList(_device5, D3D12_COMMAND_LIST_TYPE_DIRECT, _cmdAlloc, IntPtr.Zero, out _cmdList)) < 0)
                return FailInit($"CreateCommandList failed (0x{hr:X8})");
            CmdClose(_cmdList);

            if ((hr = DeviceCreateFence(_device5, 0, D3D12_FENCE_FLAG_NONE, out _fence)) < 0)
                return FailInit($"CreateFence failed (0x{hr:X8})");
            _fenceEvent = CreateEventW(IntPtr.Zero, false, false, IntPtr.Zero);
            if (_fenceEvent == IntPtr.Zero)
                return FailInit("CreateEventW failed");

            if (_d3d11Device5 != IntPtr.Zero && _d3d11Context4 != IntPtr.Zero)
            {
                if (DeviceCreateFence(_device5, 0, D3D12_FENCE_FLAG_SHARED, out _d3d12SharedFence) >= 0 && _d3d12SharedFence != IntPtr.Zero)
                {
                    if (DeviceCreateSharedHandle(_device5, _d3d12SharedFence, GENERIC_ALL, out IntPtr hFence) >= 0 && hFence != IntPtr.Zero)
                    {
                        try
                        {
                            D3D11Device5OpenSharedFence(_d3d11Device5, hFence, in IID_ID3D11Fence, out _d3d11SharedFence);
                        }
                        finally
                        {
                            CloseHandle(hFence);
                        }
                    }
                }
            }

            if (!CreateRootSignatureAndPso(out string rootErr))
                return FailInit(rootErr);

            var heapDesc = new D3D12_DESCRIPTOR_HEAP_DESC
            {
                Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV,
                NumDescriptors = HeapDescriptorCount,
                Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
                NodeMask = 0,
            };
            if ((hr = DeviceCreateDescriptorHeap(_device5, in heapDesc, out _descHeap)) < 0)
                return FailInit($"CreateDescriptorHeap failed (0x{hr:X8})");

            _descIncSize = DeviceGetDescriptorHandleIncrementSize(_device5, D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
            _heapCpuStart = HeapGetCpuHandleStart(_descHeap);
            _heapGpuStart = HeapGetGpuHandleStart(_descHeap);

            int cbTotal = CbSlotStride * (MaxDispatchesPerChunk + 2);
            var upHeap = D3D12_HEAP_PROPERTIES.Upload;
            var cbDesc = D3D12_RESOURCE_DESC.Buffer((ulong)cbTotal);
            if ((hr = DeviceCreateCommittedResource(_device5, in upHeap, D3D12_HEAP_FLAG_NONE, in cbDesc, D3D12_RESOURCE_STATE_GENERIC_READ, out _cbUploadRes)) < 0)
                return FailInit($"CB upload buffer failed (0x{hr:X8})");

            if ((hr = ResourceMap(_cbUploadRes, 0, out IntPtr pCb)) < 0)
                return FailInit($"CB map failed (0x{hr:X8})");
            _cbMappedPtr = (byte*)pCb;
            _cbGpuBase = ResourceGetGpuVa(_cbUploadRes);

            if (!CreateDummyResources())
                return FailInit("ダミーリソース作成失敗");

            SetStatus($"DXR 1.1 RTコア有効 ({_adapterName})");
            return true;
        }
        catch (Exception ex)
        {
            return FailInit($"DXR 初期化例外: {ex.Message}");
        }
    }

    private bool FailInit(string msg)
    {
        SetStatus(msg);
        ReleaseAll();
        return false;
    }

    private bool CreateRootSignatureAndPso(out string errDetail)
    {
        errDetail = string.Empty;
        var ranges = stackalloc D3D12_DESCRIPTOR_RANGE[2];
        ranges[0] = new D3D12_DESCRIPTOR_RANGE
        {
            RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV,
            NumDescriptors = 13,
            BaseShaderRegister = 0,
            RegisterSpace = 0,
            OffsetInDescriptorsFromTableStart = 0,
        };
        ranges[1] = new D3D12_DESCRIPTOR_RANGE
        {
            RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_UAV,
            NumDescriptors = 4,
            BaseShaderRegister = 0,
            RegisterSpace = 0,
            OffsetInDescriptorsFromTableStart = 0,
        };

        var rootParams = stackalloc D3D12_ROOT_PARAMETER[3];
        rootParams[0] = new D3D12_ROOT_PARAMETER
        {
            ParameterType = D3D12_ROOT_PARAMETER_TYPE_CBV,
            ShaderRegister = 0,
            RegisterSpace = 0,
            ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL,
        };
        rootParams[1] = new D3D12_ROOT_PARAMETER
        {
            ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE,
            NumDescriptorRanges = 1,
            pDescriptorRanges = (IntPtr)(&ranges[0]),
            ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL,
        };
        rootParams[2] = new D3D12_ROOT_PARAMETER
        {
            ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE,
            NumDescriptorRanges = 1,
            pDescriptorRanges = (IntPtr)(&ranges[1]),
            ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL,
        };

        var samplers = stackalloc D3D12_STATIC_SAMPLER_DESC[3];
        samplers[0] = MakeStaticSampler(0, D3D12_TEXTURE_ADDRESS_MODE_WRAP, D3D12_TEXTURE_ADDRESS_MODE_WRAP);
        samplers[1] = MakeStaticSampler(1, D3D12_TEXTURE_ADDRESS_MODE_CLAMP, D3D12_TEXTURE_ADDRESS_MODE_CLAMP);
        samplers[2] = MakeStaticSampler(2, D3D12_TEXTURE_ADDRESS_MODE_WRAP, D3D12_TEXTURE_ADDRESS_MODE_CLAMP);

        var rsDesc = new D3D12_ROOT_SIGNATURE_DESC
        {
            NumParameters = 3,
            pParameters = (IntPtr)rootParams,
            NumStaticSamplers = 3,
            pStaticSamplers = (IntPtr)samplers,
            Flags = 0,
        };

        int hr = D3D12SerializeRootSignature(in rsDesc, D3D_ROOT_SIGNATURE_VERSION_1_0, out IntPtr blob, out IntPtr errBlob);
        try
        {
            if (hr < 0 || blob == IntPtr.Zero)
            {
                string blobMsg = string.Empty;
                if (errBlob != IntPtr.Zero)
                {
                    void* pErr = BlobGetBufferPointer(errBlob);
                    int len = (int)Math.Min((ulong)BlobGetBufferSize(errBlob), 512ul);
                    if (pErr != null && len > 0)
                        blobMsg = Marshal.PtrToStringAnsi((IntPtr)pErr, len)?.Trim() ?? string.Empty;
                }
                errDetail = $"SerializeRootSignature failed (0x{hr:X8}): {blobMsg}";
                return false;
            }

            hr = DeviceCreateRootSignature(_device5, BlobGetBufferPointer(blob), BlobGetBufferSize(blob), out _rootSig);
            if (hr < 0 || _rootSig == IntPtr.Zero)
            {
                errDetail = $"CreateRootSignature failed (0x{hr:X8})";
                return false;
            }
        }
        finally
        {
            SafeRelease(ref blob);
            SafeRelease(ref errBlob);
        }

        byte[]? dxil = LoadEmbeddedDxil();
        if (dxil == null || dxil.Length == 0)
        {
            errDetail = "LoadEmbeddedDxil returned null/empty";
            return false;
        }

        fixed (byte* pDxil = dxil)
        {
            var psoDesc = new D3D12_COMPUTE_PIPELINE_STATE_DESC
            {
                pRootSignature = _rootSig,
                CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = (IntPtr)pDxil, BytecodeLength = (nuint)dxil.Length },
                NodeMask = 0,
                CachedPSO = default,
                Flags = 0,
            };
            hr = DeviceCreateComputePipelineState(_device5, in psoDesc, out _pso);
            if (hr < 0 || _pso == IntPtr.Zero)
            {
                errDetail = $"CreateComputePipelineState failed (0x{hr:X8}, dxilBytes={dxil.Length})";
                return false;
            }
            return true;
        }
    }

    private static D3D12_STATIC_SAMPLER_DESC MakeStaticSampler(uint reg, uint addrU, uint addrV) => new()
    {
        Filter = D3D12_FILTER_MIN_MAG_MIP_LINEAR,
        AddressU = addrU,
        AddressV = addrV,
        AddressW = addrV,
        MipLODBias = 0f,
        MaxAnisotropy = 1,
        ComparisonFunc = D3D12_COMPARISON_FUNC_NEVER,
        BorderColor = 0,
        MinLOD = 0f,
        MaxLOD = float.MaxValue,
        ShaderRegister = reg,
        RegisterSpace = 0,
        ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL,
    };

    private static byte[]? LoadEmbeddedDxil()
    {
        var asm = typeof(D3D12DxrTraceBackend).Assembly;
        using var stream = asm.GetManifestResourceStream("Iyahon_D3D11Renderer_Core.Cycles.Dxr.CyclesDxrPathTrace.dxil");
        if (stream == null) return null;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private bool CreateDummyResources()
    {
        var upHeap = D3D12_HEAP_PROPERTIES.Upload;
        var bufDesc = D3D12_RESOURCE_DESC.Buffer(64);
        if (DeviceCreateCommittedResource(_device5, in upHeap, D3D12_HEAP_FLAG_NONE, in bufDesc, D3D12_RESOURCE_STATE_GENERIC_READ, out _dummyUintBuf) < 0)
            return false;
        if (ResourceMap(_dummyUintBuf, 0, out IntPtr pBuf) >= 0)
        {
            NativeMemory.Clear((void*)pBuf, 64);
            ResourceUnmap(_dummyUintBuf, 0);
        }

        var defHeap = D3D12_HEAP_PROPERTIES.Default;
        var atlasDesc = D3D12_RESOURCE_DESC.Tex2D(1, 1, 1, 1, (uint)Format.R8G8B8A8_UNorm, D3D12_RESOURCE_FLAG_NONE);
        if (DeviceCreateCommittedResource(_device5, in defHeap, D3D12_HEAP_FLAG_NONE, in atlasDesc, D3D12_RESOURCE_STATE_COMMON, out _dummyAtlasRes) < 0)
            return false;

        var envDesc = D3D12_RESOURCE_DESC.Tex2D(1, 1, 1, 1, (uint)Format.R8G8B8A8_UNorm, D3D12_RESOURCE_FLAG_NONE);
        if (DeviceCreateCommittedResource(_device5, in defHeap, D3D12_HEAP_FLAG_NONE, in envDesc, D3D12_RESOURCE_STATE_COMMON, out _dummyEnvRes) < 0)
            return false;

        return true;
    }

    // ── Scene & Acceleration Structure Upload ───────────────────────────────────────────

    public void UploadScene(ID3D11Device d3d, ID3D11DeviceContext ctx, CyclesSceneData scene, bool geometryChanged)
    {
        if (_device5 == IntPtr.Zero) return;

        BeginCommandList();
        try
        {
            // 1. Ensure DXR BLAS per unique geometryId
            _triBaseToBlasVa.Clear();
            _usedBlasThisFrame.Clear();
            bool builtAnyBlas = false;
            var spans = scene.BlasSpans;
            for (int i = 0; i < spans.Length; i++)
            {
                var sp = spans[i];
                if (sp.TriCount <= 0) continue;
                _usedBlasThisFrame.Add(sp.GeometryId);

                var blas = GetOrBuildBlas(sp, scene.TriPos, ref builtAnyBlas);
                if (blas != null && blas.GpuVa != 0)
                    _triBaseToBlasVa[sp.TriBaseOffset] = blas.GpuVa;
            }
            if (builtAnyBlas)
            {
                var uavB = D3D12_RESOURCE_BARRIER.Uav();
                CmdResourceBarrier(_cmdList, 1, &uavB);
            }

            // 2. Upload geometry attribute/position buffers only when changed
            bool needGeomUpload = geometryChanged
                || !_hasUploadedGeom
                || _lastGeomSig != scene.GeometrySignature
                || _triPosBuf.DefaultRes == IntPtr.Zero
                || _triAttrBuf.DefaultRes == IntPtr.Zero;

            if (needGeomUpload)
            {
                UploadStructuredBuffer(_triPosBuf, scene.TriPos.AsSpan());
                UploadStructuredBuffer(_triAttrBuf, scene.TriAttr.AsSpan());
                _lastGeomSig = scene.GeometrySignature;
                _hasUploadedGeom = true;
                LastGeometryUploaded = true;
            }
            else
            {
                LastGeometryUploaded = false;
            }

            // 3. Per-frame dynamic buffers
            UploadStructuredBuffer(_instBuf, scene.Instances.AsSpan());
            UploadStructuredBuffer(_matBuf, scene.Materials.AsSpan());
            UploadStructuredBuffer(_lightBuf, scene.Lights.AsSpan());
            UploadStructuredBuffer(_emissiveBuf, scene.EmissiveTris.AsSpan());

            // 4. Build DXR TLAS
            BuildTlas(scene.Instances);

            CloseExecuteAndWait();
        }
        finally
        {
            ReleasePendingBuffers();
            EvictUnusedBlasEntries();
        }
    }

    private DxrBlasEntry? GetOrBuildBlas(in CyclesBlasSpan span, CyclesTriPos[] allTriPos, ref bool builtAnyBlas)
    {
        if (_blasCache.TryGetValue(span.GeometryId, out var existing))
        {
            _blasLru.Remove(span.GeometryId);
            _blasLru.Add(span.GeometryId);
            return existing;
        }

        if (span.TriBaseOffset < 0 || span.TriBaseOffset + span.TriCount > allTriPos.Length)
            return null;

        int vertCount = span.TriCount * 3;
        ulong vbBytes = (ulong)vertCount * (ulong)sizeof(Vector3);
        var upHeap = D3D12_HEAP_PROPERTIES.Upload;
        var defHeap = D3D12_HEAP_PROPERTIES.Default;
        var vbDesc = D3D12_RESOURCE_DESC.Buffer(vbBytes);

        if (DeviceCreateCommittedResource(_device5, in upHeap, D3D12_HEAP_FLAG_NONE, in vbDesc, D3D12_RESOURCE_STATE_GENERIC_READ, out IntPtr vbUpload) < 0)
            return null;
        _pendingRelease.Add(vbUpload);

        if (DeviceCreateCommittedResource(_device5, in defHeap, D3D12_HEAP_FLAG_NONE, in vbDesc, D3D12_RESOURCE_STATE_COPY_DEST, out IntPtr vbDef) < 0)
            return null;
        _pendingRelease.Add(vbDef);

        if (ResourceMap(vbUpload, 0, out IntPtr pMapped) < 0)
            return null;
        Vector3* dstV = (Vector3*)pMapped;
        fixed (CyclesTriPos* pTri = allTriPos)
        {
            CyclesTriPos* src = pTri + span.TriBaseOffset;
            for (int i = 0; i < span.TriCount; i++)
            {
                Vector3 p0 = src[i].P0;
                dstV[i * 3 + 0] = p0;
                dstV[i * 3 + 1] = p0 + src[i].E1;
                dstV[i * 3 + 2] = p0 + src[i].E2;
            }
        }
        ResourceUnmap(vbUpload, 0);

        CmdCopyBufferRegion(_cmdList, vbDef, 0, vbUpload, 0, vbBytes);
        var barrier = D3D12_RESOURCE_BARRIER.Transition(vbDef, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        CmdResourceBarrier(_cmdList, 1, &barrier);

        var geomDesc = new D3D12_RAYTRACING_GEOMETRY_DESC
        {
            Type = D3D12_RAYTRACING_GEOMETRY_TYPE_TRIANGLES,
            Flags = D3D12_RAYTRACING_GEOMETRY_FLAG_NO_DUPLICATE_ANYHIT_INVOCATION,
            Transform3x4 = 0,
            IndexFormat = DXGI_FORMAT_UNKNOWN,
            VertexFormat = DXGI_FORMAT_R32G32B32_FLOAT,
            IndexCount = 0,
            VertexCount = (uint)vertCount,
            IndexBuffer = 0,
            VertexBufferAddress = ResourceGetGpuVa(vbDef),
            VertexBufferStride = (ulong)sizeof(Vector3),
        };

        var inputs = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS
        {
            Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL,
            Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE,
            NumDescs = 1,
            DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY,
            DescsPointerOrVa = (ulong)(&geomDesc),
        };

        DeviceGetRaytracingPrebuildInfo(_device5, in inputs, out var prebuild);
        ulong resultBytes = AlignUp(Math.Max(prebuild.ResultDataMaxSizeInBytes, 256ul), 256ul);
        ulong scratchBytes = AlignUp(Math.Max(prebuild.ScratchDataSizeInBytes, 256ul), 256ul);

        var blasDesc = D3D12_RESOURCE_DESC.Buffer(resultBytes, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
        if (DeviceCreateCommittedResource(_device5, in defHeap, D3D12_HEAP_FLAG_NONE, in blasDesc, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, out IntPtr blasRes) < 0)
            return null;

        if (!EnsureScratchSize(scratchBytes))
        {
            SafeRelease(ref blasRes);
            return null;
        }

        var buildDesc = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC
        {
            DestAccelerationStructureData = ResourceGetGpuVa(blasRes),
            Inputs = inputs,
            SourceAccelerationStructureData = 0,
            ScratchAccelerationStructureData = ResourceGetGpuVa(_scratchRes),
        };
        if (builtAnyBlas)
        {
            var scratchBarrier = D3D12_RESOURCE_BARRIER.Uav(_scratchRes);
            CmdResourceBarrier(_cmdList, 1, &scratchBarrier);
        }
        CmdBuildRaytracingAccelerationStructure(_cmdList, in buildDesc);
        builtAnyBlas = true;

        var entry = new DxrBlasEntry
        {
            GeometryId = span.GeometryId,
            ResultRes = blasRes,
            GpuVa = ResourceGetGpuVa(blasRes),
            TriCount = span.TriCount,
        };
        _blasCache[span.GeometryId] = entry;
        _blasLru.Add(span.GeometryId);

        return entry;
    }

    private void EvictUnusedBlasEntries()
    {
        int idx = 0;
        while (_blasLru.Count > MaxCachedBlas && idx < _blasLru.Count)
        {
            long id = _blasLru[idx];
            if (_usedBlasThisFrame.Contains(id))
            {
                idx++;
                continue;
            }
            _blasLru.RemoveAt(idx);
            if (_blasCache.Remove(id, out var oldEntry))
                oldEntry.Dispose();
        }
    }

    private void BuildTlas(CyclesInstance[] instances)
    {
        int totalInst = instances.Length;
        int neededBytes = Math.Max(totalInst, 1) * sizeof(D3D12_RAYTRACING_INSTANCE_DESC);
        if (_tlasInstanceUploadRes == IntPtr.Zero || _tlasInstanceUploadBytes < neededBytes)
        {
            SafeRelease(ref _tlasInstanceUploadRes);
            int allocBytes = (int)AlignUp((ulong)neededBytes, 4096ul);
            var upHeap = D3D12_HEAP_PROPERTIES.Upload;
            var desc = D3D12_RESOURCE_DESC.Buffer((ulong)allocBytes);
            if (DeviceCreateCommittedResource(_device5, in upHeap, D3D12_HEAP_FLAG_NONE, in desc, D3D12_RESOURCE_STATE_GENERIC_READ, out _tlasInstanceUploadRes) < 0)
                throw new InvalidOperationException("TLAS instance upload buffer failed");
            _tlasInstanceUploadBytes = allocBytes;
        }

        int validCount = 0;
        if (ResourceMap(_tlasInstanceUploadRes, 0, out IntPtr pMapped) < 0)
            throw new InvalidOperationException("TLAS instance upload map failed");

        try
        {
            var dst = (D3D12_RAYTRACING_INSTANCE_DESC*)pMapped;
            for (int i = 0; i < totalInst; i++)
            {
                ref readonly var inst = ref instances[i];
                if (!_triBaseToBlasVa.TryGetValue(inst.TriBaseOffset, out ulong blasVa) || blasVa == 0)
                    continue;

                Matrix4x4 m = inst.World;
                D3D12_RAYTRACING_INSTANCE_DESC d = default;
                // Transpose of row-vector Matrix4x4 for DXR row-major 3x4 transform
                d.T00 = m.M11; d.T01 = m.M21; d.T02 = m.M31; d.T03 = m.M41;
                d.T10 = m.M12; d.T11 = m.M22; d.T12 = m.M32; d.T13 = m.M42;
                d.T20 = m.M13; d.T21 = m.M23; d.T22 = m.M33; d.T23 = m.M43;

                uint mask = (inst.Flags & CyclesInstanceFlags.DisableShadow) == 0 ? 0x03u : 0x01u;
                uint flags = (inst.Flags & CyclesInstanceFlags.AllOpaque) != 0
                    ? D3D12_RAYTRACING_INSTANCE_FLAG_FORCE_OPAQUE
                    : D3D12_RAYTRACING_INSTANCE_FLAG_FORCE_NON_OPAQUE;

                if ((inst.Flags & CyclesInstanceFlags.CullBackface) == 0)
                    flags |= D3D12_RAYTRACING_INSTANCE_FLAG_TRIANGLE_CULL_DISABLE;
                else if ((inst.Flags & CyclesInstanceFlags.NegativeDet) == 0)
                    flags |= D3D12_RAYTRACING_INSTANCE_FLAG_TRIANGLE_FRONT_COUNTERCLOCKWISE;

                d.SetIdMaskAndFlags((uint)i, mask, 0u, flags);
                d.AccelerationStructure = blasVa;
                dst[validCount++] = d;
            }
        }
        finally
        {
            ResourceUnmap(_tlasInstanceUploadRes, 0);
        }

        _validTlasInstanceCount = validCount;

        var inputs = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS
        {
            Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_TOP_LEVEL,
            Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE,
            NumDescs = (uint)validCount,
            DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY,
            DescsPointerOrVa = validCount > 0 ? ResourceGetGpuVa(_tlasInstanceUploadRes) : 0ul,
        };

        DeviceGetRaytracingPrebuildInfo(_device5, in inputs, out var prebuild);
        ulong resultBytes = AlignUp(Math.Max(prebuild.ResultDataMaxSizeInBytes, 256ul), 256ul);
        ulong scratchBytes = AlignUp(Math.Max(prebuild.ScratchDataSizeInBytes, 256ul), 256ul);

        if (_tlasResultRes == IntPtr.Zero || _tlasResultBytes < resultBytes)
        {
            SafeRelease(ref _tlasResultRes);
            var defHeap = D3D12_HEAP_PROPERTIES.Default;
            var tlasDesc = D3D12_RESOURCE_DESC.Buffer(resultBytes, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
            if (DeviceCreateCommittedResource(_device5, in defHeap, D3D12_HEAP_FLAG_NONE, in tlasDesc, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, out _tlasResultRes) < 0)
                throw new InvalidOperationException("TLAS result buffer allocation failed");
            _tlasResultBytes = resultBytes;
            _tlasGpuVa = ResourceGetGpuVa(_tlasResultRes);
        }

        if (!EnsureScratchSize(scratchBytes))
            throw new InvalidOperationException("TLAS scratch buffer allocation failed");

        var buildDesc = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC
        {
            DestAccelerationStructureData = _tlasGpuVa,
            Inputs = inputs,
            SourceAccelerationStructureData = 0,
            ScratchAccelerationStructureData = ResourceGetGpuVa(_scratchRes),
        };
        CmdBuildRaytracingAccelerationStructure(_cmdList, in buildDesc);
        var uavB = D3D12_RESOURCE_BARRIER.Uav(_tlasResultRes);
        CmdResourceBarrier(_cmdList, 1, &uavB);
    }

    private bool EnsureScratchSize(ulong neededBytes)
    {
        if (_scratchRes != IntPtr.Zero && _scratchBytes >= neededBytes)
            return true;

        if (_scratchRes != IntPtr.Zero)
            _pendingRelease.Add(_scratchRes); // Keep old scratch alive until fence wait finishes!
        _scratchRes = IntPtr.Zero;

        ulong allocBytes = AlignUp(neededBytes, 65536ul);
        var defHeap = D3D12_HEAP_PROPERTIES.Default;
        var desc = D3D12_RESOURCE_DESC.Buffer(allocBytes, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
        if (DeviceCreateCommittedResource(_device5, in defHeap, D3D12_HEAP_FLAG_NONE, in desc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, out _scratchRes) < 0)
            return false;
        _scratchBytes = allocBytes;
        return true;
    }

    private void UploadStructuredBuffer<T>(GpuBufferPair pair, ReadOnlySpan<T> data) where T : unmanaged
    {
        int elemCount = Math.Max(data.Length, 1);
        int stride = sizeof(T);
        int byteCount = elemCount * stride;

        if (pair.UploadRes == IntPtr.Zero || pair.DefaultRes == IntPtr.Zero || pair.CapacityBytes < byteCount)
        {
            pair.ReleaseAll();
            int allocBytes = (int)AlignUp((ulong)Math.Max(byteCount, 256), 4096ul);
            var upHeap = D3D12_HEAP_PROPERTIES.Upload;
            var defHeap = D3D12_HEAP_PROPERTIES.Default;
            var desc = D3D12_RESOURCE_DESC.Buffer((ulong)allocBytes);

            if (DeviceCreateCommittedResource(_device5, in upHeap, D3D12_HEAP_FLAG_NONE, in desc, D3D12_RESOURCE_STATE_GENERIC_READ, out pair.UploadRes) < 0)
                throw new InvalidOperationException("D3D12 upload buffer failed");
            if (DeviceCreateCommittedResource(_device5, in defHeap, D3D12_HEAP_FLAG_NONE, in desc, D3D12_RESOURCE_STATE_COPY_DEST, out pair.DefaultRes) < 0)
                throw new InvalidOperationException("D3D12 default buffer failed");

            pair.CapacityBytes = allocBytes;
            pair.DefaultState = D3D12_RESOURCE_STATE_COPY_DEST;
        }
        else if (pair.DefaultState != D3D12_RESOURCE_STATE_COPY_DEST)
        {
            var bToCopy = D3D12_RESOURCE_BARRIER.Transition(pair.DefaultRes, pair.DefaultState, D3D12_RESOURCE_STATE_COPY_DEST);
            CmdResourceBarrier(_cmdList, 1, &bToCopy);
            pair.DefaultState = D3D12_RESOURCE_STATE_COPY_DEST;
        }

        if (ResourceMap(pair.UploadRes, 0, out IntPtr pMapped) < 0)
            throw new InvalidOperationException("D3D12 upload buffer map failed");
        try
        {
            if (data.Length > 0)
            {
                fixed (T* pSrc = data)
                    Buffer.MemoryCopy(pSrc, (void*)pMapped, (ulong)pair.CapacityBytes, (ulong)(data.Length * stride));
            }
            else
            {
                NativeMemory.Clear((void*)pMapped, (nuint)stride);
            }
        }
        finally
        {
            ResourceUnmap(pair.UploadRes, 0);
        }

        CmdCopyBufferRegion(_cmdList, pair.DefaultRes, 0, pair.UploadRes, 0, (ulong)byteCount);
        var bToSrv = D3D12_RESOURCE_BARRIER.Transition(pair.DefaultRes, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        CmdResourceBarrier(_cmdList, 1, &bToSrv);
        pair.DefaultState = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
        pair.ElementCount = elemCount;
        pair.StrideBytes = stride;
    }

    // ── Trace Dispatch & D3D11 Interop ──────────────────────────────────────────────────

    public void TraceSamples(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        in CyclesTraceDispatchInputs inputs,
        in CbCyclesFrame baseFrameCb)
    {
        if (_device5 == IntPtr.Zero || _pso == IntPtr.Zero) return;

        // 1. Ensure shared D3D11<->D3D12 output targets
        EnsureSharedOutputs(d3d, inputs.TraceWidth, inputs.TraceHeight);

        bool needD3D11Wait = false;

        // 2. Sync Texture2DArray Atlas (D3D11 -> shared tex)
        IntPtr activeAtlasRes = _dummyAtlasRes;
        int activeAtlasSlices = 1;
        if (inputs.Atlas.ArrayTex != null && inputs.Atlas.Capacity > 0 && inputs.Atlas.SliceSize > 0)
        {
            bool needAtlasCopy = EnsureSharedAtlas(d3d, inputs.Atlas.SliceSize, inputs.Atlas.Capacity)
                || _atlasVersion != inputs.Atlas.Version;
            if (_d3d11SharedAtlasTex != null && _d3d12AtlasRes != IntPtr.Zero)
            {
                if (needAtlasCopy)
                {
                    ctx.CopyResource(_d3d11SharedAtlasTex, inputs.Atlas.ArrayTex);
                    _atlasVersion = inputs.Atlas.Version;
                    needD3D11Wait = true;
                }
                activeAtlasRes = _d3d12AtlasRes;
                activeAtlasSlices = inputs.Atlas.Capacity;
            }
        }

        // 3. Sync EnvMap & Env CDFs
        IntPtr activeEnvRes = _dummyEnvRes;
        uint activeEnvFmt = (uint)Format.R8G8B8A8_UNorm;
        int activeEnvMips = 1;
        if (inputs.EnvSrv != null && inputs.EnvSrv.NativePointer != IntPtr.Zero)
        {
            if (SyncSharedEnvTexture(d3d, ctx, inputs.EnvSrv, ref needD3D11Wait) && _d3d12EnvRes != IntPtr.Zero)
            {
                activeEnvRes = _d3d12EnvRes;
                activeEnvFmt = _sharedEnvFmt;
                activeEnvMips = _sharedEnvMips;
            }
        }

        if (_envCdfVersion != inputs.EnvImportance.Version
            || _envMarginalBuf.DefaultRes == IntPtr.Zero
            || _envCondBuf.DefaultRes == IntPtr.Zero
            || _envPdfBuf.DefaultRes == IntPtr.Zero)
        {
            BeginCommandList();
            UploadStructuredBuffer(_envMarginalBuf, inputs.EnvImportance.MarginalCdfData.AsSpan());
            UploadStructuredBuffer(_envCondBuf, inputs.EnvImportance.CondCdfData.AsSpan());
            UploadStructuredBuffer(_envPdfBuf, inputs.EnvImportance.PdfData.AsSpan());
            CloseExecuteAndWait();
            _envCdfVersion = inputs.EnvImportance.Version;
        }

        // 4. Write Shader-Visible Descriptors (t0..t12, u0..u3)
        WriteDescriptors(activeAtlasRes, activeAtlasSlices, activeEnvRes, activeEnvFmt, activeEnvMips);

        // 5. D3D11 -> D3D12 sync when D3D11 copied Atlas or EnvMap
        if (needD3D11Wait)
        {
            SyncD3D11ToD3D12(d3d, ctx);
        }

        // 6. Dispatch samples in TDR-safe command list chunks
        int groupsX = (inputs.TraceWidth + 7) / 8;
        int groupsY = (inputs.TraceHeight + 7) / 8;
        int totalSamples = inputs.TotalSamples;
        int batchSize = (inputs.TraceWidth * inputs.TraceHeight > 1920 * 1080) ? 2 : 4;

        bool hasAtlasShared = activeAtlasRes == _d3d12AtlasRes;
        bool hasEnvShared = activeEnvRes == _d3d12EnvRes;

        var preBarriers = stackalloc D3D12_RESOURCE_BARRIER[6];
        var postBarriers = stackalloc D3D12_RESOURCE_BARRIER[6];

        int sampleOffset = 0;
        while (sampleOffset < totalSamples)
        {
            BeginCommandList();

            int pb = 0;
            preBarriers[pb++] = D3D12_RESOURCE_BARRIER.Transition(_d3d12AccumRes, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            preBarriers[pb++] = D3D12_RESOURCE_BARRIER.Transition(_d3d12AlbedoRes, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            preBarriers[pb++] = D3D12_RESOURCE_BARRIER.Transition(_d3d12NormalDepthRes, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            preBarriers[pb++] = D3D12_RESOURCE_BARRIER.Transition(_d3d12StatsRes, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            if (hasAtlasShared)
                preBarriers[pb++] = D3D12_RESOURCE_BARRIER.Transition(_d3d12AtlasRes, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
            if (hasEnvShared)
                preBarriers[pb++] = D3D12_RESOURCE_BARRIER.Transition(_d3d12EnvRes, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
            CmdResourceBarrier(_cmdList, (uint)pb, preBarriers);

            CmdSetDescriptorHeaps(_cmdList, _descHeap);
            CmdSetComputeRootSignature(_cmdList, _rootSig);
            CmdSetPipelineState(_cmdList, _pso);
            CmdSetComputeRootDescriptorTable(_cmdList, 1, _heapGpuStart);
            CmdSetComputeRootDescriptorTable(_cmdList, 2, _heapGpuStart + 13ul * _descIncSize);

            int slot = 0;
            while (sampleOffset < totalSamples && slot < MaxDispatchesPerChunk)
            {
                int count = Math.Min(batchSize, totalSamples - sampleOffset);
                var frameCb = baseFrameCb;
                frameCb.SamplesThisPass = count;
                frameCb.SampleOffset = sampleOffset;
                frameCb.FrameSeed = baseFrameCb.FrameSeed;
                frameCb.TlasRootNode = _validTlasInstanceCount > 0 ? 0 : -1;

                *(CbCyclesFrame*)(_cbMappedPtr + slot * CbSlotStride) = frameCb;
                CmdSetComputeRootConstantBufferView(_cmdList, 0, _cbGpuBase + (ulong)(slot * CbSlotStride));
                CmdDispatch(_cmdList, (uint)groupsX, (uint)groupsY, 1);

                var uavB = D3D12_RESOURCE_BARRIER.Uav();
                CmdResourceBarrier(_cmdList, 1, &uavB);

                sampleOffset += count;
                slot++;
            }

            int postN = 0;
            postBarriers[postN++] = D3D12_RESOURCE_BARRIER.Transition(_d3d12AccumRes, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON);
            postBarriers[postN++] = D3D12_RESOURCE_BARRIER.Transition(_d3d12AlbedoRes, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON);
            postBarriers[postN++] = D3D12_RESOURCE_BARRIER.Transition(_d3d12NormalDepthRes, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON);
            postBarriers[postN++] = D3D12_RESOURCE_BARRIER.Transition(_d3d12StatsRes, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON);
            if (hasAtlasShared)
                postBarriers[postN++] = D3D12_RESOURCE_BARRIER.Transition(_d3d12AtlasRes, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON);
            if (hasEnvShared)
                postBarriers[postN++] = D3D12_RESOURCE_BARRIER.Transition(_d3d12EnvRes, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON);
            CmdResourceBarrier(_cmdList, (uint)postN, postBarriers);

            CloseExecuteAndWait();
        }

        // 7. Copy completed trace buffers back into D3D11 textures (D3D12 fence already completed above!)
        ctx.CopyResource(inputs.AccumTex, _d3d11SharedAccumTex!);
        ctx.CopyResource(inputs.AlbedoTex, _d3d11SharedAlbedoTex!);
        ctx.CopyResource(inputs.NormalDepthTex, _d3d11SharedNormalDepthTex!);
        ctx.CopyResource(inputs.StatsTex, _d3d11SharedStatsTex!);
    }

    private void SyncD3D11ToD3D12(ID3D11Device d3d, ID3D11DeviceContext ctx)
    {
        if (_d3d11SharedFence != IntPtr.Zero && _d3d12SharedFence != IntPtr.Zero && _d3d11Context4 != IntPtr.Zero)
        {
            ulong nextVal = ++_sharedFenceValue;
            int hr = D3D11Context4Signal(_d3d11Context4, _d3d11SharedFence, nextVal);
            ctx.Flush();
            if (hr >= 0)
            {
                QueueWait(_cmdQueue, _d3d12SharedFence, nextVal);
                return;
            }
        }

        // Fallback synchronization if ID3D11Fence is unavailable
        ctx.Flush();
        using var query = d3d.CreateQuery(new QueryDescription(QueryType.Event));
        ctx.End(query);
        int spins = 0;
        while (!ctx.GetData(query, AsyncGetDataFlags.DoNotFlush, out int done) || done == 0)
        {
            if (spins++ >= 50000) break;
            System.Threading.Thread.SpinWait(50);
        }
    }

    private void WriteDescriptors(IntPtr atlasRes, int atlasSlices, IntPtr envRes, uint envFmt, int envMips)
    {
        // t0: TLAS
        CreateTlasSrv(0, _tlasGpuVa);
        // t1: Instances
        CreateBufferSrv(1, _instBuf);
        // t2: Dummy unused
        CreateRawBufferSrv(2, _dummyUintBuf, 1, 4);
        // t3..t6
        CreateBufferSrv(3, _triPosBuf);
        CreateBufferSrv(4, _triAttrBuf);
        CreateBufferSrv(5, _matBuf);
        CreateBufferSrv(6, _lightBuf);
        // t7: TexArray
        CreateTex2DArraySrv(7, atlasRes, (uint)Format.R8G8B8A8_UNorm, atlasSlices);
        // t8: EnvMap
        CreateTex2DSrv(8, envRes, envFmt, envMips);
        // t9..t12
        CreateBufferSrv(9, _envMarginalBuf);
        CreateBufferSrv(10, _envCondBuf);
        CreateBufferSrv(11, _envPdfBuf);
        CreateBufferSrv(12, _emissiveBuf);

        // u0..u3: Output UAVs
        CreateTex2DUav(13, _d3d12AccumRes, DXGI_FORMAT_R32G32B32A32_FLOAT);
        CreateTex2DUav(14, _d3d12AlbedoRes, DXGI_FORMAT_R16G16B16A16_FLOAT);
        CreateTex2DUav(15, _d3d12NormalDepthRes, DXGI_FORMAT_R16G16B16A16_FLOAT);
        CreateTex2DUav(16, _d3d12StatsRes, DXGI_FORMAT_R32G32B32A32_FLOAT);
    }

    private ulong CpuHandleAt(int slot) => _heapCpuStart + (ulong)slot * _descIncSize;

    private void CreateTlasSrv(int slot, ulong gpuVa)
    {
        var desc = new D3D12_SHADER_RESOURCE_VIEW_DESC
        {
            Format = DXGI_FORMAT_UNKNOWN,
            ViewDimension = D3D12_SRV_DIMENSION_RAYTRACING_ACCELERATION_STRUCTURE,
            Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
            RaytracingLocation = gpuVa,
        };
        DeviceCreateShaderResourceView(_device5, IntPtr.Zero, in desc, CpuHandleAt(slot));
    }

    private void CreateBufferSrv(int slot, GpuBufferPair buf)
        => CreateRawBufferSrv(slot, buf.DefaultRes, (uint)Math.Max(buf.ElementCount, 1), (uint)Math.Max(buf.StrideBytes, 4));

    private void CreateRawBufferSrv(int slot, IntPtr res, uint count, uint stride)
    {
        var desc = new D3D12_SHADER_RESOURCE_VIEW_DESC
        {
            Format = DXGI_FORMAT_UNKNOWN,
            ViewDimension = D3D12_SRV_DIMENSION_BUFFER,
            Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
            Buffer_FirstElement = 0,
            Buffer_NumElements = count,
            Buffer_StructureByteStride = stride,
            Buffer_Flags = 0,
        };
        DeviceCreateShaderResourceView(_device5, res, in desc, CpuHandleAt(slot));
    }

    private void CreateTex2DSrv(int slot, IntPtr res, uint fmt, int mips)
    {
        var desc = new D3D12_SHADER_RESOURCE_VIEW_DESC
        {
            Format = fmt,
            ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D,
            Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
            Tex2D_MostDetailedMip = 0,
            Tex2D_MipLevels = (uint)Math.Max(mips, 1),
            Tex2D_PlaneSlice = 0,
            Tex2D_ResourceMinLODClamp = 0f,
        };
        DeviceCreateShaderResourceView(_device5, res, in desc, CpuHandleAt(slot));
    }

    private void CreateTex2DArraySrv(int slot, IntPtr res, uint fmt, int arraySize)
    {
        var desc = new D3D12_SHADER_RESOURCE_VIEW_DESC
        {
            Format = fmt,
            ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2DARRAY,
            Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
            Tex2DArray_MostDetailedMip = 0,
            Tex2DArray_MipLevels = 1,
            Tex2DArray_FirstArraySlice = 0,
            Tex2DArray_ArraySize = (uint)Math.Max(arraySize, 1),
            Tex2DArray_PlaneSlice = 0,
            Tex2DArray_ResourceMinLODClamp = 0f,
        };
        DeviceCreateShaderResourceView(_device5, res, in desc, CpuHandleAt(slot));
    }

    private void CreateTex2DUav(int slot, IntPtr res, uint fmt)
    {
        var desc = new D3D12_UNORDERED_ACCESS_VIEW_DESC
        {
            Format = fmt,
            ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D,
            Tex2D_MipSlice = 0,
            Tex2D_PlaneSlice = 0,
        };
        DeviceCreateUnorderedAccessView(_device5, res, in desc, CpuHandleAt(slot));
    }

    // ── Shared Resource Management ──────────────────────────────────────────────────────

    private void EnsureSharedOutputs(ID3D11Device d3d, int w, int h)
    {
        if (_d3d12AccumRes != IntPtr.Zero && _outW == w && _outH == h)
            return;

        ReleaseSharedOutputs();
        _outW = w;
        _outH = h;

        const BindFlags outBind = BindFlags.ShaderResource | BindFlags.UnorderedAccess;
        CreateSharedTex2D(d3d, w, h, 1, 1, Format.R32G32B32A32_Float, outBind, out _d3d12AccumRes, out _d3d11SharedAccumTex);
        CreateSharedTex2D(d3d, w, h, 1, 1, Format.R16G16B16A16_Float, outBind, out _d3d12AlbedoRes, out _d3d11SharedAlbedoTex);
        CreateSharedTex2D(d3d, w, h, 1, 1, Format.R16G16B16A16_Float, outBind, out _d3d12NormalDepthRes, out _d3d11SharedNormalDepthTex);
        CreateSharedTex2D(d3d, w, h, 1, 1, Format.R32G32B32A32_Float, outBind, out _d3d12StatsRes, out _d3d11SharedStatsTex);
    }

    private bool EnsureSharedAtlas(ID3D11Device d3d, int sliceSize, int capacity)
    {
        if (_d3d12AtlasRes != IntPtr.Zero && _sharedAtlasSize == sliceSize && _sharedAtlasCap == capacity)
            return false;

        ReleaseSharedAtlas();
        _sharedAtlasSize = sliceSize;
        _sharedAtlasCap = capacity;
        CreateSharedTex2D(d3d, sliceSize, sliceSize, capacity, 1, Format.R8G8B8A8_UNorm, BindFlags.ShaderResource | BindFlags.RenderTarget, out _d3d12AtlasRes, out _d3d11SharedAtlasTex);
        return true;
    }

    private bool SyncSharedEnvTexture(ID3D11Device d3d, ID3D11DeviceContext ctx, ID3D11ShaderResourceView envSrv, ref bool needD3D11Wait)
    {
        if (_cachedEnvSrvPtr == envSrv.NativePointer && _d3d12EnvRes != IntPtr.Zero)
            return true;

        using var res = envSrv.Resource;
        using var srcTex = res.QueryInterfaceOrNull<ID3D11Texture2D>();
        if (srcTex == null) return false;

        var desc = srcTex.Description;
        uint fmt = (uint)desc.Format;
        int mips = Math.Max(desc.MipLevels, 1);

        if (_d3d12EnvRes == IntPtr.Zero || _sharedEnvW != desc.Width || _sharedEnvH != desc.Height || _sharedEnvMips != mips || _sharedEnvFmt != fmt)
        {
            ReleaseSharedEnv();
            _sharedEnvW = desc.Width;
            _sharedEnvH = desc.Height;
            _sharedEnvMips = mips;
            _sharedEnvFmt = fmt;
            CreateSharedTex2D(d3d, desc.Width, desc.Height, 1, mips, desc.Format, BindFlags.ShaderResource, out _d3d12EnvRes, out _d3d11SharedEnvTex);
        }

        if (_d3d11SharedEnvTex != null)
        {
            ctx.CopyResource(_d3d11SharedEnvTex, srcTex);
            _cachedEnvSrvPtr = envSrv.NativePointer;
            needD3D11Wait = true;
            return true;
        }
        return false;
    }

    private void CreateSharedTex2D(
        ID3D11Device d3d,
        int width,
        int height,
        int arraySize,
        int mipLevels,
        Format format,
        BindFlags bindFlags,
        out IntPtr d3d12Res,
        out ID3D11Texture2D d3d11Tex)
    {
        d3d12Res = IntPtr.Zero;
        d3d11Tex = d3d.CreateTexture2D(new Texture2DDescription
        {
            Width = width,
            Height = height,
            MipLevels = mipLevels,
            ArraySize = arraySize,
            Format = format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = bindFlags,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.Shared | ResourceOptionFlags.SharedNTHandle,
        });

        IntPtr ntHandle = IntPtr.Zero;
        try
        {
            using var dxgiRes = d3d11Tex.QueryInterface<IDXGIResource1>();
            ntHandle = dxgiRes.CreateSharedHandle(null, (Vortice.DXGI.SharedResourceFlags)unchecked((int)0x80000001u), null!);
            int hr = DeviceOpenSharedHandle(_device5, ntHandle, in IID_ID3D12Resource, out d3d12Res);
            if (hr < 0 || d3d12Res == IntPtr.Zero)
            {
                d3d11Tex.Dispose();
                throw new InvalidOperationException($"D3D12 OpenSharedHandle failed (0x{hr:X8}, {width}x{height}x{arraySize}, fmt={format}, bind={bindFlags})");
            }
        }
        finally
        {
            if (ntHandle != IntPtr.Zero)
                CloseHandle(ntHandle);
        }
    }

    // ── Command Submission & Fence Sync ──────────────────────────────────────────────────

    private void BeginCommandList()
    {
        int hr = AllocatorReset(_cmdAlloc);
        if (hr < 0) throw new InvalidOperationException($"Allocator Reset failed (0x{hr:X8})");
        hr = CmdReset(_cmdList, _cmdAlloc, IntPtr.Zero);
        if (hr < 0) throw new InvalidOperationException($"CmdList Reset failed (0x{hr:X8})");
    }

    private void CloseExecuteAndWait()
    {
        int hr = CmdClose(_cmdList);
        if (hr < 0) throw new InvalidOperationException($"CmdList Close failed (0x{hr:X8})");

        QueueExecuteCommandLists(_cmdQueue, _cmdList);

        ulong target = ++_fenceValue;
        hr = QueueSignal(_cmdQueue, _fence, target);
        if (hr < 0)
        {
            int reason = DeviceGetDeviceRemovedReason(_device5);
            throw new InvalidOperationException($"QueueSignal failed (0x{hr:X8}, reason=0x{reason:X8})");
        }

        if (FenceGetCompletedValue(_fence) < target)
        {
            FenceSetEventOnCompletion(_fence, target, _fenceEvent);
            WaitForSingleObject(_fenceEvent, INFINITE_WAIT);
        }
    }

    private void ReleasePendingBuffers()
    {
        for (int i = 0; i < _pendingRelease.Count; i++)
        {
            IntPtr p = _pendingRelease[i];
            SafeRelease(ref p);
        }
        _pendingRelease.Clear();
    }

    private static ulong AlignUp(ulong val, ulong align) => (val + align - 1ul) & ~(align - 1ul);

    private void ReleaseSharedOutputs()
    {
        _d3d11SharedAccumTex?.Dispose(); _d3d11SharedAccumTex = null;
        _d3d11SharedAlbedoTex?.Dispose(); _d3d11SharedAlbedoTex = null;
        _d3d11SharedNormalDepthTex?.Dispose(); _d3d11SharedNormalDepthTex = null;
        _d3d11SharedStatsTex?.Dispose(); _d3d11SharedStatsTex = null;

        SafeRelease(ref _d3d12AccumRes);
        SafeRelease(ref _d3d12AlbedoRes);
        SafeRelease(ref _d3d12NormalDepthRes);
        SafeRelease(ref _d3d12StatsRes);
        _outW = 0;
        _outH = 0;
    }

    private void ReleaseSharedAtlas()
    {
        _d3d11SharedAtlasTex?.Dispose(); _d3d11SharedAtlasTex = null;
        SafeRelease(ref _d3d12AtlasRes);
        _sharedAtlasSize = 0;
        _sharedAtlasCap = 0;
        _atlasVersion = ulong.MaxValue;
    }

    private void ReleaseSharedEnv()
    {
        _d3d11SharedEnvTex?.Dispose(); _d3d11SharedEnvTex = null;
        SafeRelease(ref _d3d12EnvRes);
        _cachedEnvSrvPtr = IntPtr.Zero;
        _sharedEnvW = 0;
        _sharedEnvH = 0;
        _sharedEnvMips = 0;
        _sharedEnvFmt = 0;
    }

    private void ReleaseAll()
    {
        if (_cmdQueue != IntPtr.Zero && _fence != IntPtr.Zero && _fenceEvent != IntPtr.Zero)
        {
            try
            {
                ulong target = ++_fenceValue;
                if (QueueSignal(_cmdQueue, _fence, target) >= 0 && FenceGetCompletedValue(_fence) < target)
                {
                    FenceSetEventOnCompletion(_fence, target, _fenceEvent);
                    WaitForSingleObject(_fenceEvent, 2000);
                }
            }
            catch { }
        }

        ReleasePendingBuffers();
        ReleaseSharedOutputs();
        ReleaseSharedAtlas();
        ReleaseSharedEnv();

        foreach (var entry in _blasCache.Values)
            entry.Dispose();
        _blasCache.Clear();
        _blasLru.Clear();
        _triBaseToBlasVa.Clear();

        SafeRelease(ref _tlasResultRes);
        _tlasResultBytes = 0;
        _tlasGpuVa = 0;
        SafeRelease(ref _tlasInstanceUploadRes);
        _tlasInstanceUploadBytes = 0;
        SafeRelease(ref _scratchRes);
        _scratchBytes = 0;

        _instBuf.Dispose();
        _triPosBuf.Dispose();
        _triAttrBuf.Dispose();
        _matBuf.Dispose();
        _lightBuf.Dispose();
        _emissiveBuf.Dispose();
        _envMarginalBuf.Dispose();
        _envCondBuf.Dispose();
        _envPdfBuf.Dispose();
        SafeRelease(ref _dummyUintBuf);
        SafeRelease(ref _dummyAtlasRes);
        SafeRelease(ref _dummyEnvRes);

        if (_cbUploadRes != IntPtr.Zero && _cbMappedPtr != null)
        {
            ResourceUnmap(_cbUploadRes, 0);
            _cbMappedPtr = null;
        }
        SafeRelease(ref _cbUploadRes);
        SafeRelease(ref _descHeap);
        SafeRelease(ref _pso);
        SafeRelease(ref _rootSig);

        SafeRelease(ref _d3d12SharedFence);
        SafeRelease(ref _d3d11SharedFence);

        if (_fenceEvent != IntPtr.Zero)
        {
            CloseHandle(_fenceEvent);
            _fenceEvent = IntPtr.Zero;
        }
        SafeRelease(ref _fence);
        SafeRelease(ref _cmdList);
        SafeRelease(ref _cmdAlloc);
        SafeRelease(ref _cmdQueue);
        SafeRelease(ref _device5);

        SafeRelease(ref _d3d11Context4);
        SafeRelease(ref _d3d11Device5);
        SafeRelease(ref _d3d11Device1);

        _hasUploadedGeom = false;
        _lastGeomSig = 0;
        _envCdfVersion = 0;
        _d3d11DevicePtr = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseAll();
    }
}
