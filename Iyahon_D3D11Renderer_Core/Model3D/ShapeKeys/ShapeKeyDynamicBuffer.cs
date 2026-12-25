using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.ShapeKeys;

/// <summary>
/// Per-item reusable dynamic vertex buffer for real-time CPU sparse shape key deformation.
/// Zero allocation and zero GPU upload when weights & custom store are unchanged.
/// </summary>
internal sealed class ShapeKeyDynamicBuffer : IDisposable
{
    private static readonly int VertexStride = Marshal.SizeOf<ModelVertex>();

    private ID3D11Buffer? _vb;
    private IntPtr _devicePtr;
    private int _vertexCount;
    private IntPtr _lastBaseVbPtr;
    private ulong _lastSignature;
    private ModelVertex[]? _workVerts;
    private bool _hasValidDeform;
    private string? _lastCustomRaw;
    private CustomShapeKeyStore? _lastCustomStore;
    private ShapeKeyData[]? _lastMergedKeys;
    private ShapeKeyData[]? _lastBaseKeys;

    public unsafe bool TryDeform(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        CachedGpuModel baseModel,
        string? customRawData,
        IReadOnlyList<(string Name, float Weight)> activeWeights,
        out ID3D11Buffer? dynamicVb,
        out ModelVertex[]? deformedVerts,
        out ulong signature)
    {
        dynamicVb = null;
        deformedVerts = null;
        signature = 0;

        if (!ShapeKeyEvaluator.HasActiveWeights(activeWeights))
            return false;

        var baseVerts = baseModel.CpuVertices;
        if (baseVerts == null || baseVerts.Length == 0)
            return false;

        string normCustom = customRawData ?? string.Empty;
        if (!string.Equals(_lastCustomRaw, normCustom, StringComparison.Ordinal))
        {
            _lastCustomRaw = normCustom;
            _lastCustomStore = string.IsNullOrEmpty(normCustom) ? null : CustomShapeKeyStore.Deserialize(normCustom);
            _lastMergedKeys = null;
        }

        if (_lastMergedKeys == null || !ReferenceEquals(_lastBaseKeys, baseModel.ShapeKeys))
        {
            _lastBaseKeys = baseModel.ShapeKeys;
            _lastMergedKeys = CustomShapeKeyStore.MergeWithBase(baseModel.ShapeKeys, _lastCustomStore);
        }

        if (_lastMergedKeys.Length == 0)
            return false;

        ulong sig = ShapeKeyEvaluator.ComputeSignature(activeWeights, normCustom);
        IntPtr devPtr = d3d.NativePointer;
        IntPtr baseVbPtr = baseModel.VertexBuffer.NativePointer;

        if (_hasValidDeform &&
            _vb != null &&
            _vb.NativePointer != IntPtr.Zero &&
            _devicePtr == devPtr &&
            _lastBaseVbPtr == baseVbPtr &&
            _vertexCount == baseVerts.Length &&
            _lastSignature == sig &&
            _workVerts != null)
        {
            dynamicVb = _vb;
            deformedVerts = _workVerts;
            signature = sig;
            return true;
        }

        var result = ShapeKeyEvaluator.Apply(
            baseVerts,
            baseModel.CpuIndices,
            _lastMergedKeys,
            activeWeights,
            ref _workVerts,
            out bool anyDeformed);

        if (!anyDeformed)
        {
            _hasValidDeform = false;
            return false;
        }

        if (_vb == null || _vb.NativePointer == IntPtr.Zero || _devicePtr != devPtr || _vertexCount != baseVerts.Length)
        {
            _vb?.Dispose();
            _vb = null;
            _devicePtr = devPtr;
            _vertexCount = baseVerts.Length;
            _vb = d3d.CreateBuffer(new BufferDescription
            {
                ByteWidth = baseVerts.Length * VertexStride,
                BindFlags = BindFlags.VertexBuffer,
                Usage = ResourceUsage.Dynamic,
                CPUAccessFlags = CpuAccessFlags.Write,
            });
        }

        var mapped = ctx.Map(_vb, 0, MapMode.WriteDiscard, MapFlags.None);
        try
        {
            long byteCount = (long)result.Length * VertexStride;
            fixed (ModelVertex* src = result)
            {
                Buffer.MemoryCopy(src, (void*)mapped.DataPointer, byteCount, byteCount);
            }
        }
        finally
        {
            ctx.Unmap(_vb, 0);
        }

        _lastBaseVbPtr = baseVbPtr;
        _lastSignature = sig;
        _hasValidDeform = true;
        dynamicVb = _vb;
        deformedVerts = result;
        signature = sig;
        return true;
    }

    public void Dispose()
    {
        _vb?.Dispose();
        _vb = null;
        _workVerts = null;
        _hasValidDeform = false;
        _devicePtr = IntPtr.Zero;
        _lastBaseVbPtr = IntPtr.Zero;
        _vertexCount = 0;
        _lastSignature = 0;
    }
}
