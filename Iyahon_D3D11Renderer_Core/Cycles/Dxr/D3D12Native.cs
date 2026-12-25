using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Cycles.Dxr;

/// <summary>
/// Zero-dependency minimal raw COM vtable interop for D3D12 / DXR 1.1 (RayQuery)
/// and D3D11 NT-shared-handle synchronization. All vtable slots and struct offsets
/// are matched against Windows SDK 10.0.26100.0 (d3d12.h / d3d11_1.h / d3d11_3.h / d3d11_4.h).
/// </summary>
internal static unsafe class D3D12Native
{
    public const int D3D_FEATURE_LEVEL_12_0 = 0xc000;
    public const uint D3D_ROOT_SIGNATURE_VERSION_1_0 = 1;
    public const uint D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING = 0x1688; // D3D12_ENCODE_SHADER_4_COMPONENT_MAPPING(0,1,2,3)
    public const uint GENERIC_ALL = 0x10000000u;
    public const uint INFINITE_WAIT = 0xFFFFFFFFu;

    // Feature checks
    public const int D3D12_FEATURE_D3D12_OPTIONS5 = 27;
    public const int D3D12_RAYTRACING_TIER_NOT_SUPPORTED = 0;
    public const int D3D12_RAYTRACING_TIER_1_0 = 10;
    public const int D3D12_RAYTRACING_TIER_1_1 = 11;

    // Command list types
    public const int D3D12_COMMAND_LIST_TYPE_DIRECT = 0;
    public const int D3D12_COMMAND_LIST_TYPE_COMPUTE = 2;

    // Heap types & flags
    public const int D3D12_HEAP_TYPE_DEFAULT = 1;
    public const int D3D12_HEAP_TYPE_UPLOAD = 2;
    public const int D3D12_HEAP_FLAG_NONE = 0;
    public const int D3D12_HEAP_FLAG_SHARED = 0x1;

    // Resource dimensions, layouts & flags
    public const int D3D12_RESOURCE_DIMENSION_BUFFER = 1;
    public const int D3D12_RESOURCE_DIMENSION_TEXTURE2D = 3;
    public const int D3D12_TEXTURE_LAYOUT_UNKNOWN = 0;
    public const int D3D12_TEXTURE_LAYOUT_ROW_MAJOR = 1;
    public const int D3D12_RESOURCE_FLAG_NONE = 0;
    public const int D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS = 0x4;
    public const int D3D12_RESOURCE_FLAG_ALLOW_SIMULTANEOUS_ACCESS = 0x20;

    // Resource states
    public const int D3D12_RESOURCE_STATE_COMMON = 0;
    public const int D3D12_RESOURCE_STATE_UNORDERED_ACCESS = 0x8;
    public const int D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE = 0x40;
    public const int D3D12_RESOURCE_STATE_COPY_DEST = 0x400;
    public const int D3D12_RESOURCE_STATE_GENERIC_READ = 0x1 | 0x2 | 0x40 | 0x80 | 0x200 | 0x800;
    public const int D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE = 0x400000;

    // Barriers
    public const uint D3D12_RESOURCE_BARRIER_TYPE_TRANSITION = 0;
    public const uint D3D12_RESOURCE_BARRIER_TYPE_UAV = 2;
    public const uint D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES = 0xFFFFFFFFu;

    // Descriptors
    public const int D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV = 0;
    public const int D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE = 0x1;
    public const uint D3D12_DESCRIPTOR_RANGE_TYPE_SRV = 0;
    public const uint D3D12_DESCRIPTOR_RANGE_TYPE_UAV = 1;
    public const uint D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE = 0;
    public const uint D3D12_ROOT_PARAMETER_TYPE_CBV = 2;
    public const uint D3D12_SHADER_VISIBILITY_ALL = 0;

    public const int D3D12_SRV_DIMENSION_BUFFER = 1;
    public const int D3D12_SRV_DIMENSION_TEXTURE2D = 4;
    public const int D3D12_SRV_DIMENSION_TEXTURE2DARRAY = 5;
    public const int D3D12_SRV_DIMENSION_RAYTRACING_ACCELERATION_STRUCTURE = 11;
    public const int D3D12_UAV_DIMENSION_TEXTURE2D = 4;

    // Samplers
    public const uint D3D12_FILTER_MIN_MAG_MIP_LINEAR = 0x15;
    public const uint D3D12_TEXTURE_ADDRESS_MODE_WRAP = 1;
    public const uint D3D12_TEXTURE_ADDRESS_MODE_CLAMP = 3;
    public const uint D3D12_COMPARISON_FUNC_NEVER = 1;

    // Fence flags
    public const int D3D12_FENCE_FLAG_NONE = 0;
    public const int D3D12_FENCE_FLAG_SHARED = 0x1;

    // DXR constants
    public const int D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_TOP_LEVEL = 0;
    public const int D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL = 1;
    public const int D3D12_ELEMENTS_LAYOUT_ARRAY = 0;
    public const int D3D12_RAYTRACING_GEOMETRY_TYPE_TRIANGLES = 0;
    public const int D3D12_RAYTRACING_GEOMETRY_FLAG_NONE = 0;
    public const int D3D12_RAYTRACING_GEOMETRY_FLAG_OPAQUE = 0x1;
    public const int D3D12_RAYTRACING_GEOMETRY_FLAG_NO_DUPLICATE_ANYHIT_INVOCATION = 0x2;
    public const int D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE = 0x4;
    public const uint D3D12_RAYTRACING_INSTANCE_FLAG_NONE = 0;
    public const uint D3D12_RAYTRACING_INSTANCE_FLAG_TRIANGLE_CULL_DISABLE = 0x1;
    public const uint D3D12_RAYTRACING_INSTANCE_FLAG_TRIANGLE_FRONT_COUNTERCLOCKWISE = 0x2;
    public const uint D3D12_RAYTRACING_INSTANCE_FLAG_FORCE_OPAQUE = 0x4;
    public const uint D3D12_RAYTRACING_INSTANCE_FLAG_FORCE_NON_OPAQUE = 0x8;

    // DXGI formats needed here
    public const uint DXGI_FORMAT_UNKNOWN = 0;
    public const uint DXGI_FORMAT_R32G32B32_FLOAT = 6;
    public const uint DXGI_FORMAT_R32G32B32A32_FLOAT = 2;
    public const uint DXGI_FORMAT_R16G16B16A16_FLOAT = 10;

    // Verified IIDs from Windows SDK 10.0.26100.0
    public static readonly Guid IID_IDXGIFactory4 = new("1bc6ea02-ef36-464f-bf0c-21ca39e5168a");
    public static readonly Guid IID_IDXGIAdapter1 = new("29038f61-3839-4626-91fd-086879011a05");
    public static readonly Guid IID_ID3D12Device5 = new("8b4f173b-2fea-4b80-8f58-4307191ab95d");
    public static readonly Guid IID_ID3D12CommandQueue = new("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
    public static readonly Guid IID_ID3D12CommandAllocator = new("6102dee4-af59-4b09-b999-b44d73f09b24");
    public static readonly Guid IID_ID3D12GraphicsCommandList4 = new("8754318e-d3a9-4541-98cf-645b50dc4874");
    public static readonly Guid IID_ID3D12Resource = new("696442be-a72e-4059-bc79-5b5c98040fad");
    public static readonly Guid IID_ID3D12DescriptorHeap = new("8efb471d-616c-4f49-90f7-127bb763fa51");
    public static readonly Guid IID_ID3D12RootSignature = new("c54a6b66-72df-4ee8-8be5-a946a1429214");
    public static readonly Guid IID_ID3D12PipelineState = new("765a30f3-f624-4c6f-a828-ace948622445");
    public static readonly Guid IID_ID3D12Fence = new("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");
    public static readonly Guid IID_ID3D11Device1 = new("a04bfb29-08ef-43d6-a49c-a9bdbdcbe686");
    public static readonly Guid IID_ID3D11Device5 = new("8ffde202-a0e7-45df-9e01-e837801b5ea0");
    public static readonly Guid IID_ID3D11DeviceContext4 = new("917600da-f58c-4c33-98d8-3e15b390fa24");
    public static readonly Guid IID_ID3D11Fence = new("affde9d1-1df7-4bb7-8a34-0f46251dab80");
    public static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    [DllImport("d3d12.dll", ExactSpelling = true)]
    public static extern int D3D12CreateDevice(IntPtr pAdapter, int minimumFeatureLevel, in Guid riid, out IntPtr ppDevice);

    [DllImport("d3d12.dll", ExactSpelling = true)]
    public static extern int D3D12SerializeRootSignature(
        in D3D12_ROOT_SIGNATURE_DESC pRootSignature,
        uint version,
        out IntPtr ppBlob,
        out IntPtr ppErrorBlob);

    [DllImport("dxgi.dll", ExactSpelling = true)]
    public static extern int CreateDXGIFactory1(in Guid riid, out IntPtr ppFactory);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern IntPtr CreateEventW(
        IntPtr lpEventAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bManualReset,
        [MarshalAs(UnmanagedType.Bool)] bool bInitialState,
        IntPtr lpName);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr hObject);

    // ── Structs ───────────────────────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_FEATURE_DATA_D3D12_OPTIONS5
    {
        public int SRVOnlyTiledResourceTier3;
        public int RenderPassesTier;
        public int RaytracingTier;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_COMMAND_QUEUE_DESC
    {
        public int Type;
        public int Priority;
        public int Flags;
        public uint NodeMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_HEAP_PROPERTIES
    {
        public int Type;
        public int CPUPageProperty;
        public int MemoryPoolPreference;
        public uint CreationNodeMask;
        public uint VisibleNodeMask;

        public static D3D12_HEAP_PROPERTIES Default => new() { Type = D3D12_HEAP_TYPE_DEFAULT, CreationNodeMask = 1, VisibleNodeMask = 1 };
        public static D3D12_HEAP_PROPERTIES Upload => new() { Type = D3D12_HEAP_TYPE_UPLOAD, CreationNodeMask = 1, VisibleNodeMask = 1 };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DXGI_SAMPLE_DESC
    {
        public uint Count;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_RESOURCE_DESC
    {
        public int Dimension;
        public ulong Alignment;
        public ulong Width;
        public uint Height;
        public ushort DepthOrArraySize;
        public ushort MipLevels;
        public uint Format;
        public DXGI_SAMPLE_DESC SampleDesc;
        public int Layout;
        public int Flags;

        public static D3D12_RESOURCE_DESC Buffer(ulong byteSize, int flags = D3D12_RESOURCE_FLAG_NONE) => new()
        {
            Dimension = D3D12_RESOURCE_DIMENSION_BUFFER,
            Alignment = 0,
            Width = Math.Max(byteSize, 16ul),
            Height = 1,
            DepthOrArraySize = 1,
            MipLevels = 1,
            Format = DXGI_FORMAT_UNKNOWN,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
            Flags = flags,
        };

        public static D3D12_RESOURCE_DESC Tex2D(uint width, uint height, ushort arraySize, ushort mipLevels, uint format, int flags) => new()
        {
            Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D,
            Alignment = 0,
            Width = width,
            Height = height,
            DepthOrArraySize = arraySize,
            MipLevels = mipLevels,
            Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN,
            Flags = flags,
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_RANGE
    {
        public nuint Begin;
        public nuint End;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_DESCRIPTOR_HEAP_DESC
    {
        public int Type;
        public uint NumDescriptors;
        public int Flags;
        public uint NodeMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_DESCRIPTOR_RANGE
    {
        public uint RangeType;
        public uint NumDescriptors;
        public uint BaseShaderRegister;
        public uint RegisterSpace;
        public uint OffsetInDescriptorsFromTableStart;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    public struct D3D12_ROOT_PARAMETER
    {
        [FieldOffset(0)] public uint ParameterType;
        // DescriptorTable
        [FieldOffset(8)] public uint NumDescriptorRanges;
        [FieldOffset(16)] public IntPtr pDescriptorRanges;
        // Root Descriptor (CBV/SRV/UAV)
        [FieldOffset(8)] public uint ShaderRegister;
        [FieldOffset(12)] public uint RegisterSpace;
        [FieldOffset(24)] public uint ShaderVisibility;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_STATIC_SAMPLER_DESC
    {
        public uint Filter;
        public uint AddressU;
        public uint AddressV;
        public uint AddressW;
        public float MipLODBias;
        public uint MaxAnisotropy;
        public uint ComparisonFunc;
        public uint BorderColor;
        public float MinLOD;
        public float MaxLOD;
        public uint ShaderRegister;
        public uint RegisterSpace;
        public uint ShaderVisibility;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_ROOT_SIGNATURE_DESC
    {
        public uint NumParameters;
        public IntPtr pParameters;
        public uint NumStaticSamplers;
        public IntPtr pStaticSamplers;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_SHADER_BYTECODE
    {
        public IntPtr pShaderBytecode;
        public nuint BytecodeLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_CACHED_PIPELINE_STATE
    {
        public IntPtr pCachedBlob;
        public nuint CachedBlobSizeInBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_COMPUTE_PIPELINE_STATE_DESC
    {
        public IntPtr pRootSignature;
        public D3D12_SHADER_BYTECODE CS;
        public uint NodeMask;
        public D3D12_CACHED_PIPELINE_STATE CachedPSO;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    public struct D3D12_SHADER_RESOURCE_VIEW_DESC
    {
        [FieldOffset(0)] public uint Format;
        [FieldOffset(4)] public int ViewDimension;
        [FieldOffset(8)] public uint Shader4ComponentMapping;

        // Buffer SRV
        [FieldOffset(16)] public ulong Buffer_FirstElement;
        [FieldOffset(24)] public uint Buffer_NumElements;
        [FieldOffset(28)] public uint Buffer_StructureByteStride;
        [FieldOffset(32)] public uint Buffer_Flags;

        // Texture2D SRV
        [FieldOffset(16)] public uint Tex2D_MostDetailedMip;
        [FieldOffset(20)] public uint Tex2D_MipLevels;
        [FieldOffset(24)] public uint Tex2D_PlaneSlice;
        [FieldOffset(28)] public float Tex2D_ResourceMinLODClamp;

        // Texture2DArray SRV
        [FieldOffset(16)] public uint Tex2DArray_MostDetailedMip;
        [FieldOffset(20)] public uint Tex2DArray_MipLevels;
        [FieldOffset(24)] public uint Tex2DArray_FirstArraySlice;
        [FieldOffset(28)] public uint Tex2DArray_ArraySize;
        [FieldOffset(32)] public uint Tex2DArray_PlaneSlice;
        [FieldOffset(36)] public float Tex2DArray_ResourceMinLODClamp;

        // Raytracing Acceleration Structure SRV
        [FieldOffset(16)] public ulong RaytracingLocation;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    public struct D3D12_UNORDERED_ACCESS_VIEW_DESC
    {
        [FieldOffset(0)] public uint Format;
        [FieldOffset(4)] public int ViewDimension;
        // Tex2D UAV
        [FieldOffset(8)] public uint Tex2D_MipSlice;
        [FieldOffset(12)] public uint Tex2D_PlaneSlice;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    public struct D3D12_RESOURCE_BARRIER
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(4)] public uint Flags;
        [FieldOffset(8)] public IntPtr Resource;
        [FieldOffset(16)] public uint Subresource;
        [FieldOffset(20)] public int StateBefore;
        [FieldOffset(24)] public int StateAfter;

        public static D3D12_RESOURCE_BARRIER Transition(IntPtr res, int before, int after) => new()
        {
            Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION,
            Flags = 0,
            Resource = res,
            Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,
            StateBefore = before,
            StateAfter = after,
        };

        public static D3D12_RESOURCE_BARRIER Uav(IntPtr res = default) => new()
        {
            Type = D3D12_RESOURCE_BARRIER_TYPE_UAV,
            Flags = 0,
            Resource = res,
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_RAYTRACING_GEOMETRY_DESC
    {
        public int Type;
        public int Flags;
        public ulong Transform3x4;
        public uint IndexFormat;
        public uint VertexFormat;
        public uint IndexCount;
        public uint VertexCount;
        public ulong IndexBuffer;
        public ulong VertexBufferAddress;
        public ulong VertexBufferStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_RAYTRACING_INSTANCE_DESC
    {
        public float T00, T01, T02, T03;
        public float T10, T11, T12, T13;
        public float T20, T21, T22, T23;
        public uint InstanceIDAndMask;
        public uint HitGroupAndFlags;
        public ulong AccelerationStructure;

        public void SetIdMaskAndFlags(uint instanceId, uint mask, uint hitGroup, uint flags)
        {
            InstanceIDAndMask = (instanceId & 0x00FFFFFFu) | ((mask & 0xFFu) << 24);
            HitGroupAndFlags = (hitGroup & 0x00FFFFFFu) | ((flags & 0xFFu) << 24);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS
    {
        public int Type;
        public int Flags;
        public uint NumDescs;
        public int DescsLayout;
        public ulong DescsPointerOrVa;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC
    {
        public ulong DestAccelerationStructureData;
        public D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS Inputs;
        public ulong SourceAccelerationStructureData;
        public ulong ScratchAccelerationStructureData;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO
    {
        public ulong ResultDataMaxSizeInBytes;
        public ulong ScratchDataSizeInBytes;
        public ulong UpdateScratchDataSizeInBytes;
    }

    public static void AssertStructLayouts()
    {
        Debug.Assert(Marshal.SizeOf<D3D12_RAYTRACING_INSTANCE_DESC>() == 64);
        Debug.Assert(Marshal.SizeOf<D3D12_RAYTRACING_GEOMETRY_DESC>() == 56);
        Debug.Assert(Marshal.SizeOf<D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS>() == 24);
        Debug.Assert(Marshal.SizeOf<D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC>() == 48);
        Debug.Assert(Marshal.SizeOf<D3D12_ROOT_PARAMETER>() == 32);
        Debug.Assert(Marshal.SizeOf<D3D12_RESOURCE_BARRIER>() == 32);
        Debug.Assert(Marshal.SizeOf<D3D12_SHADER_RESOURCE_VIEW_DESC>() == 40);
        Debug.Assert(Marshal.SizeOf<D3D12_UNORDERED_ACCESS_VIEW_DESC>() == 40);
    }

    // ── COM VTable Helpers ────────────────────────────────────────────────────────────────

    private static void* GetVtblSlot(IntPtr comPtr, int slot)
    {
        void** vtbl = *(void***)comPtr;
        return vtbl[slot];
    }

    public static int QueryInterface(IntPtr comPtr, in Guid iid, out IntPtr ppv)
    {
        fixed (Guid* pIid = &iid)
        fixed (IntPtr* pOut = &ppv)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)GetVtblSlot(comPtr, 0);
            return fn(comPtr, pIid, pOut);
        }
    }

    public static void SafeRelease(ref IntPtr comPtr)
    {
        if (comPtr != IntPtr.Zero)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint>)GetVtblSlot(comPtr, 2);
            fn(comPtr);
            comPtr = IntPtr.Zero;
        }
    }

    // ID3DBlob
    public static void* BlobGetBufferPointer(IntPtr blob)
        => ((delegate* unmanaged[Stdcall]<IntPtr, void*>)GetVtblSlot(blob, 3))(blob);

    public static nuint BlobGetBufferSize(IntPtr blob)
        => ((delegate* unmanaged[Stdcall]<IntPtr, nuint>)GetVtblSlot(blob, 4))(blob);

    // IDXGIFactory4 [26]
    public static int DxgiFactory4EnumAdapterByLuid(IntPtr factory4, ulong luid, in Guid iid, out IntPtr adapter)
    {
        fixed (Guid* pIid = &iid)
        fixed (IntPtr* pOut = &adapter)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, ulong, Guid*, IntPtr*, int>)GetVtblSlot(factory4, 26);
            return fn(factory4, luid, pIid, pOut);
        }
    }

    // ID3D12Device5
    public static int DeviceCheckOptions5(IntPtr device5, out D3D12_FEATURE_DATA_D3D12_OPTIONS5 opts)
    {
        opts = default;
        fixed (D3D12_FEATURE_DATA_D3D12_OPTIONS5* p = &opts)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, int, void*, uint, int>)GetVtblSlot(device5, 13);
            return fn(device5, D3D12_FEATURE_D3D12_OPTIONS5, p, (uint)sizeof(D3D12_FEATURE_DATA_D3D12_OPTIONS5));
        }
    }

    public static int DeviceCreateCommandQueue(IntPtr dev, in D3D12_COMMAND_QUEUE_DESC desc, out IntPtr queue)
    {
        Guid iid = IID_ID3D12CommandQueue;
        fixed (D3D12_COMMAND_QUEUE_DESC* pD = &desc)
        fixed (IntPtr* pQ = &queue)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, D3D12_COMMAND_QUEUE_DESC*, Guid*, IntPtr*, int>)GetVtblSlot(dev, 8);
            return fn(dev, pD, &iid, pQ);
        }
    }

    public static int DeviceCreateCommandAllocator(IntPtr dev, int type, out IntPtr alloc)
    {
        Guid iid = IID_ID3D12CommandAllocator;
        fixed (IntPtr* pA = &alloc)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, int, Guid*, IntPtr*, int>)GetVtblSlot(dev, 9);
            return fn(dev, type, &iid, pA);
        }
    }

    public static int DeviceCreateComputePipelineState(IntPtr dev, in D3D12_COMPUTE_PIPELINE_STATE_DESC desc, out IntPtr pso)
    {
        Guid iid = IID_ID3D12PipelineState;
        fixed (D3D12_COMPUTE_PIPELINE_STATE_DESC* pD = &desc)
        fixed (IntPtr* pP = &pso)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, D3D12_COMPUTE_PIPELINE_STATE_DESC*, Guid*, IntPtr*, int>)GetVtblSlot(dev, 11);
            return fn(dev, pD, &iid, pP);
        }
    }

    public static int DeviceCreateCommandList(IntPtr dev, int type, IntPtr allocator, IntPtr initPso, out IntPtr list)
    {
        Guid iid = IID_ID3D12GraphicsCommandList4;
        fixed (IntPtr* pL = &list)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, int, IntPtr, IntPtr, Guid*, IntPtr*, int>)GetVtblSlot(dev, 12);
            return fn(dev, 0, type, allocator, initPso, &iid, pL);
        }
    }

    public static int DeviceCreateDescriptorHeap(IntPtr dev, in D3D12_DESCRIPTOR_HEAP_DESC desc, out IntPtr heap)
    {
        Guid iid = IID_ID3D12DescriptorHeap;
        fixed (D3D12_DESCRIPTOR_HEAP_DESC* pD = &desc)
        fixed (IntPtr* pH = &heap)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, D3D12_DESCRIPTOR_HEAP_DESC*, Guid*, IntPtr*, int>)GetVtblSlot(dev, 14);
            return fn(dev, pD, &iid, pH);
        }
    }

    public static uint DeviceGetDescriptorHandleIncrementSize(IntPtr dev, int type)
        => ((delegate* unmanaged[Stdcall]<IntPtr, int, uint>)GetVtblSlot(dev, 15))(dev, type);

    public static int DeviceCreateRootSignature(IntPtr dev, void* pBlob, nuint len, out IntPtr rootSig)
    {
        Guid iid = IID_ID3D12RootSignature;
        fixed (IntPtr* pR = &rootSig)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, void*, nuint, Guid*, IntPtr*, int>)GetVtblSlot(dev, 16);
            return fn(dev, 0, pBlob, len, &iid, pR);
        }
    }

    public static void DeviceCreateShaderResourceView(IntPtr dev, IntPtr resource, in D3D12_SHADER_RESOURCE_VIEW_DESC desc, ulong cpuHandle)
    {
        fixed (D3D12_SHADER_RESOURCE_VIEW_DESC* pD = &desc)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, D3D12_SHADER_RESOURCE_VIEW_DESC*, ulong, void>)GetVtblSlot(dev, 18);
            fn(dev, resource, pD, cpuHandle);
        }
    }

    public static void DeviceCreateUnorderedAccessView(IntPtr dev, IntPtr resource, in D3D12_UNORDERED_ACCESS_VIEW_DESC desc, ulong cpuHandle)
    {
        fixed (D3D12_UNORDERED_ACCESS_VIEW_DESC* pD = &desc)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, D3D12_UNORDERED_ACCESS_VIEW_DESC*, ulong, void>)GetVtblSlot(dev, 19);
            fn(dev, resource, IntPtr.Zero, pD, cpuHandle);
        }
    }

    public static int DeviceCreateCommittedResource(
        IntPtr dev,
        in D3D12_HEAP_PROPERTIES heapProps,
        int heapFlags,
        in D3D12_RESOURCE_DESC desc,
        int initState,
        out IntPtr resource)
    {
        Guid iid = IID_ID3D12Resource;
        fixed (D3D12_HEAP_PROPERTIES* pH = &heapProps)
        fixed (D3D12_RESOURCE_DESC* pD = &desc)
        fixed (IntPtr* pR = &resource)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, D3D12_HEAP_PROPERTIES*, int, D3D12_RESOURCE_DESC*, int, IntPtr, Guid*, IntPtr*, int>)GetVtblSlot(dev, 27);
            return fn(dev, pH, heapFlags, pD, initState, IntPtr.Zero, &iid, pR);
        }
    }

    public static int DeviceCreateSharedHandle(IntPtr dev, IntPtr d3d12Obj, uint access, out IntPtr ntHandle)
    {
        fixed (IntPtr* pN = &ntHandle)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, uint, IntPtr, IntPtr*, int>)GetVtblSlot(dev, 31);
            return fn(dev, d3d12Obj, IntPtr.Zero, access, IntPtr.Zero, pN);
        }
    }

    public static int DeviceOpenSharedHandle(IntPtr dev, IntPtr ntHandle, in Guid iid, out IntPtr ppvObj)
    {
        fixed (Guid* pIid = &iid)
        fixed (IntPtr* pp = &ppvObj)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)GetVtblSlot(dev, 32);
            return fn(dev, ntHandle, pIid, pp);
        }
    }

    public static int DeviceCreateFence(IntPtr dev, ulong initialValue, int flags, out IntPtr fence)
    {
        Guid iid = IID_ID3D12Fence;
        fixed (IntPtr* pF = &fence)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, ulong, int, Guid*, IntPtr*, int>)GetVtblSlot(dev, 36);
            return fn(dev, initialValue, flags, &iid, pF);
        }
    }

    public static int DeviceGetDeviceRemovedReason(IntPtr dev)
        => ((delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtblSlot(dev, 37))(dev);

    public static void DeviceGetRaytracingPrebuildInfo(
        IntPtr dev5,
        in D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS inputs,
        out D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO info)
    {
        info = default;
        fixed (D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS* pI = &inputs)
        fixed (D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO* pInfo = &info)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS*, D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO*, void>)GetVtblSlot(dev5, 63);
            fn(dev5, pI, pInfo);
        }
    }

    // ID3D12CommandQueue
    public static void QueueExecuteCommandLists(IntPtr queue, IntPtr cmdList)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, void>)GetVtblSlot(queue, 10);
        fn(queue, 1, &cmdList);
    }

    public static int QueueSignal(IntPtr queue, IntPtr fence, ulong val)
        => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, ulong, int>)GetVtblSlot(queue, 14))(queue, fence, val);

    public static int QueueWait(IntPtr queue, IntPtr fence, ulong val)
        => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, ulong, int>)GetVtblSlot(queue, 15))(queue, fence, val);

    // ID3D12CommandAllocator
    public static int AllocatorReset(IntPtr alloc)
        => ((delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtblSlot(alloc, 8))(alloc);

    // ID3D12Fence
    public static ulong FenceGetCompletedValue(IntPtr fence)
        => ((delegate* unmanaged[Stdcall]<IntPtr, ulong>)GetVtblSlot(fence, 8))(fence);

    public static int FenceSetEventOnCompletion(IntPtr fence, ulong val, IntPtr hEvent)
        => ((delegate* unmanaged[Stdcall]<IntPtr, ulong, IntPtr, int>)GetVtblSlot(fence, 9))(fence, val, hEvent);

    // ID3D12DescriptorHeap (x64 MSVC struct-return ABI: hidden out ptr as first param after this)
    public static ulong HeapGetCpuHandleStart(IntPtr heap)
    {
        ulong ret = 0;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, ulong*, ulong*>)GetVtblSlot(heap, 9);
        fn(heap, &ret);
        return ret;
    }

    public static ulong HeapGetGpuHandleStart(IntPtr heap)
    {
        ulong ret = 0;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, ulong*, ulong*>)GetVtblSlot(heap, 10);
        fn(heap, &ret);
        return ret;
    }

    // ID3D12Resource
    public static int ResourceMap(IntPtr res, uint subresource, out IntPtr pData)
    {
        D3D12_RANGE readEmpty = default;
        fixed (IntPtr* pp = &pData)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, D3D12_RANGE*, IntPtr*, int>)GetVtblSlot(res, 8);
            return fn(res, subresource, &readEmpty, pp);
        }
    }

    public static void ResourceUnmap(IntPtr res, uint subresource)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, D3D12_RANGE*, void>)GetVtblSlot(res, 9);
        fn(res, subresource, null);
    }

    public static ulong ResourceGetGpuVa(IntPtr res)
        => ((delegate* unmanaged[Stdcall]<IntPtr, ulong>)GetVtblSlot(res, 11))(res);

    // ID3D12GraphicsCommandList4
    public static int CmdClose(IntPtr list)
        => ((delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtblSlot(list, 9))(list);

    public static int CmdReset(IntPtr list, IntPtr allocator, IntPtr initPso)
        => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)GetVtblSlot(list, 10))(list, allocator, initPso);

    public static void CmdDispatch(IntPtr list, uint x, uint y, uint z)
        => ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, void>)GetVtblSlot(list, 14))(list, x, y, z);

    public static void CmdCopyBufferRegion(IntPtr list, IntPtr dst, ulong dstOff, IntPtr src, ulong srcOff, ulong numBytes)
        => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, ulong, IntPtr, ulong, ulong, void>)GetVtblSlot(list, 15))(list, dst, dstOff, src, srcOff, numBytes);

    public static void CmdSetPipelineState(IntPtr list, IntPtr pso)
        => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, void>)GetVtblSlot(list, 25))(list, pso);

    public static void CmdResourceBarrier(IntPtr list, uint count, D3D12_RESOURCE_BARRIER* barriers)
        => ((delegate* unmanaged[Stdcall]<IntPtr, uint, D3D12_RESOURCE_BARRIER*, void>)GetVtblSlot(list, 26))(list, count, barriers);

    public static void CmdSetDescriptorHeaps(IntPtr list, IntPtr heap)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, void>)GetVtblSlot(list, 28);
        fn(list, 1, &heap);
    }

    public static void CmdSetComputeRootSignature(IntPtr list, IntPtr rootSig)
        => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, void>)GetVtblSlot(list, 29))(list, rootSig);

    public static void CmdSetComputeRootDescriptorTable(IntPtr list, uint rootParamIndex, ulong baseGpuHandle)
        => ((delegate* unmanaged[Stdcall]<IntPtr, uint, ulong, void>)GetVtblSlot(list, 31))(list, rootParamIndex, baseGpuHandle);

    public static void CmdSetComputeRootConstantBufferView(IntPtr list, uint rootParamIndex, ulong gpuVa)
        => ((delegate* unmanaged[Stdcall]<IntPtr, uint, ulong, void>)GetVtblSlot(list, 37))(list, rootParamIndex, gpuVa);

    public static void CmdBuildRaytracingAccelerationStructure(IntPtr list4, in D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC desc)
    {
        fixed (D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC* pD = &desc)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC*, uint, IntPtr, void>)GetVtblSlot(list4, 72);
            fn(list4, pD, 0, IntPtr.Zero);
        }
    }

    // D3D11 Interop COM VTable helpers
    public static int D3D11Device1OpenSharedResource1(IntPtr dev1, IntPtr ntHandle, in Guid iid, out IntPtr ppRes)
    {
        fixed (Guid* pIid = &iid)
        fixed (IntPtr* pp = &ppRes)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)GetVtblSlot(dev1, 48);
            return fn(dev1, ntHandle, pIid, pp);
        }
    }

    public static int D3D11Device5OpenSharedFence(IntPtr dev5, IntPtr ntHandle, in Guid iid, out IntPtr ppFence)
    {
        fixed (Guid* pIid = &iid)
        fixed (IntPtr* pp = &ppFence)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)GetVtblSlot(dev5, 67);
            return fn(dev5, ntHandle, pIid, pp);
        }
    }

    public static int D3D11Context4Signal(IntPtr ctx4, IntPtr d3d11Fence, ulong val)
        => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, ulong, int>)GetVtblSlot(ctx4, 147))(ctx4, d3d11Fence, val);

    public static int D3D11Context4Wait(IntPtr ctx4, IntPtr d3d11Fence, ulong val)
        => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, ulong, int>)GetVtblSlot(ctx4, 148))(ctx4, d3d11Fence, val);
}
