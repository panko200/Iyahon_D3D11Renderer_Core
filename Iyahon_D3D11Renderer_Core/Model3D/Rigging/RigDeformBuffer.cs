using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Iyahon_D3D11Renderer_Core.Model3D.ShapeKeys;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging;

/// <summary>
/// Unified per-item real-time deformer for Shape Keys (CPU sparse morph),
/// GPU Compute Skinning (CS_SkinVertices), or both combined.
/// Provides zero-readback GPU VB output for EEVEE/Workbench/Viewport and lazy CPU skinning for Cycles.
/// </summary>
internal sealed class RigDeformBuffer : IDisposable
{
    private const string SkinShaderSource = @"
struct ModelVertex
{
    float3 Position;
    float3 Normal;
    float2 TexCoord;
    float4 Color;
};

struct VertexSkinData
{
    uint4 Bones;
    float4 Weights;
};

struct BoneMatrixData
{
    row_major float4x4 Mat;
};

cbuffer CbSkin : register(b0)
{
    uint VertexCount;
    uint BoneCount;
    uint _pad0;
    uint _pad1;
};

StructuredBuffer<ModelVertex> gBaseVerts : register(t0);
StructuredBuffer<VertexSkinData> gSkin : register(t1);
StructuredBuffer<BoneMatrixData> gBones : register(t2);
RWByteAddressBuffer gOutVerts : register(u0);

[numthreads(64, 1, 1)]
void CS_SkinVertices(uint3 dtid : SV_DispatchThreadID)
{
    uint idx = dtid.x;
    if (idx >= VertexCount) return;

    ModelVertex v = gBaseVerts[idx];
    VertexSkinData s = gSkin[idx];

    float totalW = s.Weights.x + s.Weights.y + s.Weights.z + s.Weights.w;
    float3 outPos = v.Position;
    float3 outNorm = v.Normal;

    if (totalW > 1e-4)
    {
        float invW = 1.0 / totalW;
        float4 p4 = float4(v.Position, 1.0);
        float4 n4 = float4(v.Normal, 0.0);
        float3 accP = float3(0.0, 0.0, 0.0);
        float3 accN = float3(0.0, 0.0, 0.0);

        [unroll]
        for (int k = 0; k < 4; k++)
        {
            float w = s.Weights[k];
            uint b = s.Bones[k];
            if (w > 1e-6 && b < BoneCount)
            {
                float4x4 m = gBones[b].Mat;
                accP += mul(p4, m).xyz * w;
                accN += mul(n4, m).xyz * w;
            }
        }

        outPos = accP * invW;
        float nLenSq = dot(accN, accN);
        outNorm = (nLenSq > 1e-12) ? (accN * rsqrt(nLenSq)) : v.Normal;
    }

    uint byteOff = idx * 48;
    gOutVerts.Store4(byteOff + 0,  asuint(float4(outPos, outNorm.x)));
    gOutVerts.Store4(byteOff + 16, asuint(float4(outNorm.y, outNorm.z, v.TexCoord.x, v.TexCoord.y)));
    gOutVerts.Store4(byteOff + 32, asuint(v.Color));
}
";

    [StructLayout(LayoutKind.Sequential)]
    private struct CbSkin
    {
        public uint VertexCount;
        public uint BoneCount;
        public uint Pad0;
        public uint Pad1;
    }

    private static readonly int VertexStride = Marshal.SizeOf<ModelVertex>();
    private static readonly int MatrixSize = Marshal.SizeOf<Matrix4x4>();

    private IntPtr _devicePtr;
    private bool _deviceInitialized;
    private readonly object _syncLock = new();
    private ID3D11ComputeShader? _csSkin;
    private ID3D11Buffer? _cbSkin;

    // Shape-key-only dynamic VB (or morph source buffer when combined with skinning)
    private ID3D11Buffer? _morphVb;
    private ID3D11Buffer? _morphStructBuf;
    private ID3D11ShaderResourceView? _morphStructSrv;
    private int _morphVbCap;
    private int _morphStructCap;
    private ModelVertex[]? _morphWorkVerts;
    private readonly ShapeKeyApplyScratch _morphScratch = new();
    private readonly SkeletonPoseScratch _poseScratch = new();
    private readonly SpringBone.SpringBoneSolver _springSolver = new();

    // GPU compute skinning output (VB + UAV raw buffer)
    private ID3D11Buffer? _skinOutVb;
    private ID3D11UnorderedAccessView? _skinOutUav;
    private int _skinOutCap;

    // Bone palette StructuredBuffer
    private ID3D11Buffer? _boneMatBuf;
    private ID3D11ShaderResourceView? _boneMatSrv;
    private int _boneMatCap;

    // Caching
    private IntPtr _lastBaseVbPtr;
    private int _lastVertCount;
    private ulong _lastMorphSig;
    private ulong _lastMorphVbSig;
    private ulong _lastMorphStructSig;
    private ulong _lastFullSig;
    private bool _hasValidDeform;
    private string? _lastCustomRaw;
    private CustomShapeKeyStore? _lastCustomStore;
    private ShapeKeyData[]? _lastMergedKeys;
    private ShapeKeyData[]? _lastBaseKeys;

    // Custom rig / weights (Phase 15)
    private string? _lastCustomRigRaw;
    private SkeletonData? _lastCustomRigBaseSkel;
    private int _lastCustomRigVertCount;
    private SkeletonData? _effectiveSkeleton;
    private VertexSkinData[]? _lastUploadedWeightsRef;
    private ID3D11Buffer? _customSkinWeightsBuf;
    private ID3D11ShaderResourceView? _customSkinWeightsSrv;
    private int _customSkinWeightsCap;
    private ID3D11ShaderResourceView? _activeSkinWeightsSrv;
    private ulong _lastCustomRigSig;

    // Reusable CPU pose/skin buffers
    private Matrix4x4[]? _skinMats;
    private Matrix4x4[]? _worldMats;
    private ModelVertex[]? _cpuSkinnedVerts;
    private bool _cpuSkinnedDirty = true;
    private ModelVertex[]? _lastMorphResultRef;
    private SkeletonData? _lastSkeletonRef;
    private long _lastSpringFrame = long.MinValue;
    private ulong _lastSpringSettingsSig;
    private Matrix4x4 _lastSpringWorld = Matrix4x4.Identity;
    private bool _lastSpringHasWorld;
    private SpringBone.SpringBoneSolver? _lastExternalSolver;

    public Matrix4x4[]? LastWorldBoneMatrices => _worldMats;
    public SkeletonData? LastEffectiveSkeleton => _effectiveSkeleton;
    public ID3D11ShaderResourceView? LastActiveSkinWeightsSrv => _activeSkinWeightsSrv;

    public bool EnsureWeightHeatmapResources(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        CachedGpuModel baseModel,
        string? customRigRawData,
        out SkeletonData? skel,
        out ID3D11ShaderResourceView? weightsSrv,
        VertexSkinData[]? livePaintWeights = null)
    {
        lock (_syncLock)
        {
            skel = null;
            weightsSrv = null;
            if (baseModel.CpuVertices == null || baseModel.CpuVertices.Length == 0)
                return false;
            EnsureEffectiveSkeletonLocked(d3d, ctx, baseModel, customRigRawData);
            skel = _effectiveSkeleton;
            if (livePaintWeights != null && livePaintWeights.Length == baseModel.CpuVertices.Length)
            {
                UploadCustomSkinWeights(d3d, ctx, livePaintWeights);
                _lastUploadedWeightsRef = null;
                _activeSkinWeightsSrv = _customSkinWeightsSrv;
            }
            weightsSrv = _activeSkinWeightsSrv;
            return skel != null && weightsSrv != null && weightsSrv.NativePointer != IntPtr.Zero;
        }
    }

    private void EnsureEffectiveSkeletonLocked(ID3D11Device d3d, ID3D11DeviceContext ctx, CachedGpuModel baseModel, string? customRigRawData)
    {
        string normRig = customRigRawData ?? string.Empty;
        int vCount = baseModel.CpuVertices?.Length ?? 0;

        bool changed = !string.Equals(_lastCustomRigRaw, normRig, StringComparison.Ordinal)
                    || !ReferenceEquals(_lastCustomRigBaseSkel, baseModel.Skeleton)
                    || _lastCustomRigVertCount != vCount;

        if (changed)
        {
            _lastCustomRigRaw = normRig;
            _lastCustomRigBaseSkel = baseModel.Skeleton;
            _lastCustomRigVertCount = vCount;
            _lastCustomRigSig = ComputeStringHash64(normRig);
            _lastUploadedWeightsRef = null;
            _activeSkinWeightsSrv = null;

            if (string.IsNullOrEmpty(normRig))
            {
                _effectiveSkeleton = baseModel.Skeleton;
            }
            else
            {
                var store = CustomRigStore.Deserialize(normRig);
                _effectiveSkeleton = store.ResolveEffectiveSkeleton(
                    baseModel.Skeleton, baseModel.CpuVertices, baseModel.CpuIndices);
            }
            _effectiveSkeleton?.EnsureAutoSpringBones(baseModel.CpuVertices);
        }

        var skel = _effectiveSkeleton;
        if (skel?.VertexWeights == null || skel.VertexWeights.Length != vCount || vCount == 0)
        {
            _activeSkinWeightsSrv = null;
            return;
        }

        if (ReferenceEquals(skel.VertexWeights, baseModel.Skeleton?.VertexWeights))
        {
            if (baseModel.GetOrCreateSkinGpuResources(d3d, out _, out var baseWeightsSrv))
                _activeSkinWeightsSrv = baseWeightsSrv;
            else
                _activeSkinWeightsSrv = null;
            return;
        }

        if (!ReferenceEquals(_lastUploadedWeightsRef, skel.VertexWeights) || _customSkinWeightsSrv == null)
        {
            UploadCustomSkinWeights(d3d, ctx, skel.VertexWeights);
            _lastUploadedWeightsRef = skel.VertexWeights;
        }
        _activeSkinWeightsSrv = _customSkinWeightsSrv;
    }

    private unsafe void UploadCustomSkinWeights(ID3D11Device d3d, ID3D11DeviceContext ctx, VertexSkinData[] weights)
    {
        int count = weights.Length;
        int stride = Marshal.SizeOf<VertexSkinData>();
        if (_customSkinWeightsBuf == null || _customSkinWeightsSrv == null || _customSkinWeightsCap < count)
        {
            _customSkinWeightsSrv?.Dispose(); _customSkinWeightsSrv = null;
            _customSkinWeightsBuf?.Dispose(); _customSkinWeightsBuf = null;
            int cap = Math.Max(count, 64);
            _customSkinWeightsBuf = d3d.CreateBuffer(new BufferDescription
            {
                ByteWidth = cap * stride,
                BindFlags = BindFlags.ShaderResource,
                Usage = ResourceUsage.Default,
                MiscFlags = ResourceOptionFlags.BufferStructured,
                StructureByteStride = stride,
            });
            _customSkinWeightsSrv = d3d.CreateShaderResourceView(_customSkinWeightsBuf, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = ShaderResourceViewDimension.Buffer,
                Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = cap },
            });
            _customSkinWeightsCap = cap;
        }

        if (_customSkinWeightsBuf == null || _customSkinWeightsBuf.NativePointer == IntPtr.Zero)
            return;

        fixed (VertexSkinData* wPtr = weights)
        {
            if (count == _customSkinWeightsCap)
                ctx.UpdateSubresource(_customSkinWeightsBuf, 0, null, (IntPtr)wPtr, count * stride, 0);
            else
                ctx.UpdateSubresource(_customSkinWeightsBuf, 0, new Vortice.Mathematics.Box(0, 0, 0, count * stride, 1, 1), (IntPtr)wPtr, count * stride, 0);
        }
    }

    private static ulong ComputeStringHash64(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0UL;
        ulong h = 14695981039346656037UL;
        unchecked
        {
            for (int i = 0; i < s.Length; i++)
            {
                h ^= s[i];
                h *= 1099511628211UL;
            }
        }
        return h == 0 ? 1UL : h;
    }

    public unsafe bool TryDeform(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        CachedGpuModel baseModel,
        string? customShapeRawData,
        IReadOnlyList<(string Name, float Weight)>? shapeWeights,
        IReadOnlyDictionary<string, BoneLocalTransform>? bonePose,
        float rigBlendWeight,
        out ID3D11Buffer? outVb,
        out Func<ModelVertex[]?>? lazyCpuResolver,
        out ulong signature)
        => TryDeform(
            d3d, ctx, baseModel, customShapeRawData, shapeWeights, bonePose, rigBlendWeight,
            out outVb, out lazyCpuResolver, out signature, customRigRawData: null,
            SpringBone.SpringBoneSettings.Disabled, 0L, 60, Matrix4x4.Identity, hasWorldMatrix: false);

    public unsafe bool TryDeform(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        CachedGpuModel baseModel,
        string? customShapeRawData,
        IReadOnlyList<(string Name, float Weight)>? shapeWeights,
        IReadOnlyDictionary<string, BoneLocalTransform>? bonePose,
        float rigBlendWeight,
        out ID3D11Buffer? outVb,
        out Func<ModelVertex[]?>? lazyCpuResolver,
        out ulong signature,
        string? customRigRawData)
        => TryDeform(
            d3d, ctx, baseModel, customShapeRawData, shapeWeights, bonePose, rigBlendWeight,
            out outVb, out lazyCpuResolver, out signature, customRigRawData,
            SpringBone.SpringBoneSettings.Disabled, 0L, 60, Matrix4x4.Identity, hasWorldMatrix: false);

    public unsafe bool TryDeform(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        CachedGpuModel baseModel,
        string? customShapeRawData,
        IReadOnlyList<(string Name, float Weight)>? shapeWeights,
        IReadOnlyDictionary<string, BoneLocalTransform>? bonePose,
        float rigBlendWeight,
        out ID3D11Buffer? outVb,
        out Func<ModelVertex[]?>? lazyCpuResolver,
        out ulong signature,
        string? customRigRawData,
        in SpringBone.SpringBoneSettings springSettings,
        long sceneFrame,
        int fps,
        in Matrix4x4 modelWorldMatrix,
        bool hasWorldMatrix,
        SpringBone.SpringBoneSolver? externalSpringSolver = null)
    {
        lock (_syncLock)
        {
            return TryDeformLocked(
                d3d, ctx, baseModel, customShapeRawData, shapeWeights, bonePose, rigBlendWeight,
                out outVb, out lazyCpuResolver, out signature, customRigRawData,
                in springSettings, sceneFrame, fps, in modelWorldMatrix, hasWorldMatrix, externalSpringSolver);
        }
    }

    private unsafe bool TryDeformLocked(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        CachedGpuModel baseModel,
        string? customShapeRawData,
        IReadOnlyList<(string Name, float Weight)>? shapeWeights,
        IReadOnlyDictionary<string, BoneLocalTransform>? bonePose,
        float rigBlendWeight,
        out ID3D11Buffer? outVb,
        out Func<ModelVertex[]?>? lazyCpuResolver,
        out ulong signature,
        string? customRigRawData,
        in SpringBone.SpringBoneSettings springSettings,
        long sceneFrame,
        int fps,
        in Matrix4x4 modelWorldMatrix,
        bool hasWorldMatrix,
        SpringBone.SpringBoneSolver? externalSpringSolver = null)
    {
        outVb = null;
        lazyCpuResolver = null;
        signature = 0;

        var baseVerts = baseModel.CpuVertices;
        if (baseVerts == null || baseVerts.Length == 0)
            return false;

        EnsureDeviceResources(d3d);
        EnsureEffectiveSkeletonLocked(d3d, ctx, baseModel, customRigRawData);

        bool hasMorphWeights = ShapeKeyEvaluator.HasActiveWeights(shapeWeights);
        var skeleton = _effectiveSkeleton;
        bool hasSkelWeights = skeleton != null
            && skeleton.Bones.Length > 0
            && skeleton.VertexWeights != null
            && skeleton.VertexWeights.Length == baseVerts.Length;
        bool hasSpring = hasSkelWeights
            && springSettings.Enabled
            && skeleton!.GetEffectiveSpringChains().Length > 0;
        bool hasActiveSkin = hasSkelWeights
            && ((bonePose != null && bonePose.Count > 0 && rigBlendWeight > 1e-4f) || hasSpring);

        if (!hasMorphWeights && !hasActiveSkin)
        {
            _hasValidDeform = false;
            _lastFullSig = 0;
            _lastMorphSig = 0;
            return false;
        }

        int vCount = baseVerts.Length;
        IntPtr baseVbPtr = baseModel.VertexBuffer.NativePointer;

        // 1. Resolve merged shape keys if custom store or base keys changed
        bool anyMorphed = false;
        ulong morphSig = 0;
        if (hasMorphWeights)
        {
            string normCustom = customShapeRawData ?? string.Empty;
            if (!string.Equals(_lastCustomRaw, normCustom, StringComparison.Ordinal))
            {
                _lastCustomRaw = normCustom;
                _lastCustomStore = string.IsNullOrEmpty(normCustom) ? null : CustomShapeKeyStore.Deserialize(normCustom);
                _lastMergedKeys = null;
                _lastMorphSig = 0;
            }
            if (_lastMergedKeys == null || !ReferenceEquals(_lastBaseKeys, baseModel.ShapeKeys))
            {
                _lastBaseKeys = baseModel.ShapeKeys;
                _lastMergedKeys = CustomShapeKeyStore.MergeWithBase(baseModel.ShapeKeys, _lastCustomStore);
                _lastMorphSig = 0;
            }
            if (_lastMergedKeys.Length > 0)
            {
                morphSig = ShapeKeyEvaluator.ComputeSignature(shapeWeights!, normCustom);
                anyMorphed = true;
            }
        }

        if (!anyMorphed && !hasActiveSkin)
        {
            _hasValidDeform = false;
            _lastFullSig = 0;
            _lastMorphSig = 0;
            return false;
        }

        ulong basePoseSig = (bonePose != null && bonePose.Count > 0 && rigBlendWeight > 1e-4f)
            ? ComputePoseSignature(bonePose, rigBlendWeight)
            : 0UL;
        ulong skinSig = hasActiveSkin ? CombineSignatures(basePoseSig, _lastCustomRigSig) : 0UL;
        ulong springReqSig = hasSpring ? springSettings.ComputeHash() : 0UL;
        ulong fullSig = CombineSignatures(morphSig, skinSig);
        if (hasSpring)
            fullSig = CombineSignatures(fullSig, springReqSig);
        signature = fullSig;

        bool springStateChanged = hasSpring && (
            _lastSpringFrame != sceneFrame ||
            _lastSpringSettingsSig != springReqSig ||
            _lastSpringHasWorld != hasWorldMatrix ||
            _lastSpringWorld != modelWorldMatrix ||
            !ReferenceEquals(_lastExternalSolver, externalSpringSolver));

        // Fast cache hit
        if (_hasValidDeform &&
            !springStateChanged &&
            _lastBaseVbPtr == baseVbPtr &&
            _lastVertCount == vCount &&
            _lastFullSig == fullSig)
        {
            if (hasActiveSkin && _skinOutVb != null)
            {
                outVb = _skinOutVb;
                lazyCpuResolver = BuildLazyCpuSkinResolver();
                return true;
            }
            if (anyMorphed && _morphVb != null)
            {
                outVb = _morphVb;
                var cachedMorph = _morphWorkVerts;
                lazyCpuResolver = cachedMorph != null ? () => cachedMorph : null;
                return true;
            }
        }

        // 2. Apply shape keys in bind pose (only when morph signature changed)
        ModelVertex[]? morphVerts = baseVerts;
        bool morphActuallyDeformed = false;
        if (anyMorphed)
        {
            if (_lastBaseVbPtr == baseVbPtr && _lastVertCount == vCount && _lastMorphSig == morphSig && _morphWorkVerts != null)
            {
                morphVerts = _morphWorkVerts;
                morphActuallyDeformed = true;
            }
            else
            {
                morphVerts = ShapeKeyEvaluator.Apply(
                    baseVerts,
                    baseModel.CpuIndices,
                    _lastMergedKeys!,
                    shapeWeights!,
                    ref _morphWorkVerts,
                    out morphActuallyDeformed,
                    _morphScratch);
                _lastMorphSig = morphActuallyDeformed ? morphSig : 0UL;
                _lastMorphVbSig = 0;
                _lastMorphStructSig = 0;
            }

            if (morphActuallyDeformed)
            {
                if (hasActiveSkin)
                {
                    if (_morphStructSrv == null || _lastMorphStructSig != morphSig || _lastBaseVbPtr != baseVbPtr || _lastVertCount != vCount)
                    {
                        UploadMorphStructuredBuffer(d3d, ctx, morphVerts);
                        _lastMorphStructSig = morphSig;
                    }
                }
                else
                {
                    if (_morphVb == null || _lastMorphVbSig != morphSig || _lastBaseVbPtr != baseVbPtr || _lastVertCount != vCount)
                    {
                        UploadMorphDynamicVb(d3d, ctx, morphVerts);
                        _lastMorphVbSig = morphSig;
                    }
                }
            }
        }
        else
        {
            _lastMorphSig = 0;
        }

        if (!morphActuallyDeformed && !hasActiveSkin)
        {
            _hasValidDeform = false;
            _lastFullSig = 0;
            return false;
        }

        // 3. Shape-keys-only path
        if (!hasActiveSkin)
        {
            _lastBaseVbPtr = baseVbPtr;
            _lastVertCount = vCount;
            _lastFullSig = fullSig;
            _hasValidDeform = true;
            outVb = _morphVb;
            var mv = morphVerts;
            lazyCpuResolver = () => mv;
            return _morphVb != null;
        }

        // 4. GPU Compute Skinning path (with or without prior shape keys)
        var skel = skeleton!;
        int boneCount = skel.Bones.Length;
        if (_skinMats == null || _skinMats.Length < boneCount)
            _skinMats = new Matrix4x4[boneCount];
        if (_worldMats == null || _worldMats.Length < boneCount)
            _worldMats = new Matrix4x4[boneCount];

        SkeletonPoseSolver.EvaluateBoneSkinMatrices(skel, bonePose, rigBlendWeight, _skinMats, _worldMats, _poseScratch);

        if (hasSpring)
        {
            var activeSolver = externalSpringSolver ?? _springSolver;
            ulong springOutSig = activeSolver.Apply(
                skel, _worldMats, _skinMats, skinSig,
                in springSettings, sceneFrame, fps, in modelWorldMatrix, hasWorldMatrix);
            signature = CombineSignatures(fullSig, springOutSig);
            _lastSpringFrame = sceneFrame;
            _lastSpringSettingsSig = springReqSig;
            _lastSpringWorld = modelWorldMatrix;
            _lastSpringHasWorld = hasWorldMatrix;
            _lastExternalSolver = externalSpringSolver;
        }
        else
        {
            _lastSpringFrame = long.MinValue;
            _lastSpringSettingsSig = 0UL;
            _lastExternalSolver = null;
        }

        ID3D11ShaderResourceView? baseVertsSrv = null;
        ID3D11ShaderResourceView? skinWeightsSrv = _activeSkinWeightsSrv;
        bool hasGpuInputs = baseModel.GetOrCreateBaseVertsSrv(d3d, out baseVertsSrv)
            && baseVertsSrv != null
            && skinWeightsSrv != null
            && _csSkin != null
            && _cbSkin != null;
        if (!hasGpuInputs)
        {
            // Fallback to CPU skinning VB upload if GPU resources cannot be created
            var cpuVerts = SkinVerticesCpu(morphVerts, skel.VertexWeights!, _skinMats, ref _cpuSkinnedVerts);
            UploadMorphDynamicVb(d3d, ctx, cpuVerts);
            _lastMorphVbSig = 0;
            _lastBaseVbPtr = baseVbPtr;
            _lastVertCount = vCount;
            _lastFullSig = fullSig;
            _hasValidDeform = _morphVb != null;
            outVb = _morphVb;
            lazyCpuResolver = () => cpuVerts;
            return _hasValidDeform;
        }

        EnsureSkinOutputBuffer(d3d, vCount);
        EnsureBoneMatrixBuffer(d3d, boneCount);
        UploadBoneMatrices(ctx, _skinMats, boneCount);

        var cb = new CbSkin { VertexCount = (uint)vCount, BoneCount = (uint)boneCount };
        ctx.UpdateSubresource(in cb, _cbSkin!);

        var inputVertsSrv = morphActuallyDeformed && _morphStructSrv != null
            ? _morphStructSrv
            : baseVertsSrv!;

        // Unbind IA vertex buffers before attaching _skinOutVb as UAV to prevent IA-VB <-> CS-UAV hazard
        ctx.IASetVertexBuffer(0, null!, 0, 0);
        ctx.IASetVertexBuffer(1, null!, 0, 0);

        ctx.CSSetShader(_csSkin);
        ctx.CSSetConstantBuffer(0, _cbSkin);
        ctx.CSSetShaderResources(0, new[] { inputVertsSrv, skinWeightsSrv!, _boneMatSrv! });
        ctx.CSSetUnorderedAccessView(0, _skinOutUav!);
        ctx.Dispatch((vCount + 63) / 64, 1, 1);

        // CRITICAL: immediately unbind UAV, SRVs, and CB0 before IA stage binds _skinOutVb as VertexBuffer
        ctx.CSSetUnorderedAccessView(0, null!);
        ctx.CSSetShaderResources(0, new ID3D11ShaderResourceView[] { null!, null!, null! });
        ctx.CSSetConstantBuffer(0, null!);
        ctx.CSSetShader(null!);

        _lastMorphResultRef = morphVerts;
        _lastSkeletonRef = skel;
        _cpuSkinnedDirty = true;
        _lastBaseVbPtr = baseVbPtr;
        _lastVertCount = vCount;
        _lastFullSig = fullSig;
        _hasValidDeform = true;

        outVb = _skinOutVb;
        lazyCpuResolver = BuildLazyCpuSkinResolver();
        return _skinOutVb != null;
    }

    private Func<ModelVertex[]?> BuildLazyCpuSkinResolver()
    {
        return () =>
        {
            var src = _lastMorphResultRef;
            var skel = _lastSkeletonRef;
            var mats = _skinMats;
            if (src == null || skel?.VertexWeights == null || mats == null)
                return _cpuSkinnedVerts;
            if (!_cpuSkinnedDirty && _cpuSkinnedVerts != null && _cpuSkinnedVerts.Length == src.Length)
                return _cpuSkinnedVerts;
            var res = SkinVerticesCpu(src, skel.VertexWeights, mats, ref _cpuSkinnedVerts);
            _cpuSkinnedDirty = false;
            return res;
        };
    }

    public static ModelVertex[] SkinVerticesCpu(
        ModelVertex[] baseVerts,
        VertexSkinData[] skinWeights,
        Matrix4x4[] boneMatrices,
        ref ModelVertex[]? workBuf)
    {
        int n = baseVerts.Length;
        if (workBuf == null || workBuf.Length != n)
            workBuf = new ModelVertex[n];

        int boneCount = boneMatrices.Length;
        for (int i = 0; i < n; i++)
        {
            var v = baseVerts[i];
            var s = i < skinWeights.Length ? skinWeights[i] : default;
            float totalW = s.Weight0 + s.Weight1 + s.Weight2 + s.Weight3;

            if (totalW > 1e-4f)
            {
                float invW = 1f / totalW;
                Vector3 accP = Vector3.Zero;
                Vector3 accN = Vector3.Zero;

                if (s.Weight0 > 1e-6f && s.Bone0 < (uint)boneCount)
                {
                    var m = boneMatrices[s.Bone0];
                    accP += Vector3.Transform(v.Position, m) * s.Weight0;
                    accN += Vector3.TransformNormal(v.Normal, m) * s.Weight0;
                }
                if (s.Weight1 > 1e-6f && s.Bone1 < (uint)boneCount)
                {
                    var m = boneMatrices[s.Bone1];
                    accP += Vector3.Transform(v.Position, m) * s.Weight1;
                    accN += Vector3.TransformNormal(v.Normal, m) * s.Weight1;
                }
                if (s.Weight2 > 1e-6f && s.Bone2 < (uint)boneCount)
                {
                    var m = boneMatrices[s.Bone2];
                    accP += Vector3.Transform(v.Position, m) * s.Weight2;
                    accN += Vector3.TransformNormal(v.Normal, m) * s.Weight2;
                }
                if (s.Weight3 > 1e-6f && s.Bone3 < (uint)boneCount)
                {
                    var m = boneMatrices[s.Bone3];
                    accP += Vector3.Transform(v.Position, m) * s.Weight3;
                    accN += Vector3.TransformNormal(v.Normal, m) * s.Weight3;
                }

                v.Position = accP * invW;
                float nLenSq = accN.LengthSquared();
                v.Normal = nLenSq > 1e-12f ? accN / MathF.Sqrt(nLenSq) : v.Normal;
            }

            workBuf[i] = v;
        }
        return workBuf;
    }

    private void EnsureDeviceResources(ID3D11Device d3d)
    {
        if (_deviceInitialized && _devicePtr == d3d.NativePointer && _cbSkin != null)
            return;

        DisposeLocked();
        _devicePtr = d3d.NativePointer;

        var csBytes = ShaderBytecodeCache.GetOrCompile("Rig_CS_SkinVertices", SkinShaderSource, "CS_SkinVertices", "cs_5_0", "rig_skin_cs");
        if (csBytes is { Length: > 0 })
            _csSkin = d3d.CreateComputeShader(csBytes);

        _cbSkin = d3d.CreateBuffer(new BufferDescription
        {
            ByteWidth = Marshal.SizeOf<CbSkin>(),
            BindFlags = BindFlags.ConstantBuffer,
            Usage = ResourceUsage.Default,
        });
        _deviceInitialized = true;
    }

    private unsafe void UploadMorphDynamicVb(ID3D11Device d3d, ID3D11DeviceContext ctx, ModelVertex[] verts)
    {
        int vCount = verts.Length;
        if (_morphVb == null || _morphVb.NativePointer == IntPtr.Zero || _morphVbCap < vCount)
        {
            _morphVb?.Dispose();
            _morphVb = d3d.CreateBuffer(new BufferDescription
            {
                ByteWidth = vCount * VertexStride,
                BindFlags = BindFlags.VertexBuffer,
                Usage = ResourceUsage.Dynamic,
                CPUAccessFlags = CpuAccessFlags.Write,
            });
            _morphVbCap = vCount;
        }

        var mapped = ctx.Map(_morphVb, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            long byteCount = (long)vCount * VertexStride;
            fixed (ModelVertex* src = verts)
                Buffer.MemoryCopy(src, (void*)mapped.DataPointer, byteCount, byteCount);
        }
        finally
        {
            ctx.Unmap(_morphVb, 0);
        }
    }

    private unsafe void UploadMorphStructuredBuffer(ID3D11Device d3d, ID3D11DeviceContext ctx, ModelVertex[] verts)
    {
        int vCount = verts.Length;
        if (_morphStructBuf == null || _morphStructSrv == null || _morphStructCap < vCount)
        {
            _morphStructSrv?.Dispose();
            _morphStructBuf?.Dispose();
            _morphStructBuf = d3d.CreateBuffer(new BufferDescription
            {
                ByteWidth = vCount * VertexStride,
                BindFlags = BindFlags.ShaderResource,
                Usage = ResourceUsage.Dynamic,
                CPUAccessFlags = CpuAccessFlags.Write,
                MiscFlags = ResourceOptionFlags.BufferStructured,
                StructureByteStride = VertexStride,
            });
            _morphStructSrv = d3d.CreateShaderResourceView(_morphStructBuf, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = ShaderResourceViewDimension.Buffer,
                Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = vCount },
            });
            _morphStructCap = vCount;
        }

        var mapped = ctx.Map(_morphStructBuf, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            long byteCount = (long)vCount * VertexStride;
            fixed (ModelVertex* src = verts)
                Buffer.MemoryCopy(src, (void*)mapped.DataPointer, byteCount, byteCount);
        }
        finally
        {
            ctx.Unmap(_morphStructBuf, 0);
        }
    }

    private void EnsureSkinOutputBuffer(ID3D11Device d3d, int vCount)
    {
        if (_skinOutVb != null && _skinOutUav != null && _skinOutCap >= vCount)
            return;

        _skinOutUav?.Dispose();
        _skinOutVb?.Dispose();
        int cap = Math.Max(vCount, 64);
        int byteWidth = cap * VertexStride;

        _skinOutVb = d3d.CreateBuffer(new BufferDescription
        {
            ByteWidth = byteWidth,
            BindFlags = BindFlags.VertexBuffer | BindFlags.UnorderedAccess,
            Usage = ResourceUsage.Default,
            MiscFlags = ResourceOptionFlags.BufferAllowRawViews,
        });
        _skinOutUav = d3d.CreateUnorderedAccessView(_skinOutVb, new UnorderedAccessViewDescription
        {
            Format = Format.R32_Typeless,
            ViewDimension = UnorderedAccessViewDimension.Buffer,
            Buffer = new BufferUnorderedAccessView
            {
                FirstElement = 0,
                NumElements = byteWidth / 4,
                Flags = BufferUnorderedAccessViewFlags.Raw,
            },
        });
        _skinOutCap = cap;
    }

    private void EnsureBoneMatrixBuffer(ID3D11Device d3d, int boneCount)
    {
        if (_boneMatBuf != null && _boneMatSrv != null && _boneMatCap >= boneCount)
            return;

        _boneMatSrv?.Dispose();
        _boneMatBuf?.Dispose();
        int cap = Math.Max(boneCount, 16);
        _boneMatBuf = d3d.CreateBuffer(new BufferDescription
        {
            ByteWidth = cap * MatrixSize,
            BindFlags = BindFlags.ShaderResource,
            Usage = ResourceUsage.Dynamic,
            CPUAccessFlags = CpuAccessFlags.Write,
            MiscFlags = ResourceOptionFlags.BufferStructured,
            StructureByteStride = MatrixSize,
        });
        _boneMatSrv = d3d.CreateShaderResourceView(_boneMatBuf, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = ShaderResourceViewDimension.Buffer,
            Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = cap },
        });
        _boneMatCap = cap;
    }

    private unsafe void UploadBoneMatrices(ID3D11DeviceContext ctx, Matrix4x4[] mats, int count)
    {
        var mapped = ctx.Map(_boneMatBuf!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            long byteCount = (long)count * MatrixSize;
            fixed (Matrix4x4* src = mats)
                Buffer.MemoryCopy(src, (void*)mapped.DataPointer, byteCount, byteCount);
        }
        finally
        {
            ctx.Unmap(_boneMatBuf!, 0);
        }
    }

    internal static ulong ComputePoseSignature(IReadOnlyDictionary<string, BoneLocalTransform> pose, float blendWeight)
    {
        ulong h = 14695981039346656037UL;
        unchecked
        {
            h ^= (uint)(int)MathF.Round(blendWeight * 10000f);
            h *= 1099511628211UL;
            foreach (var kv in pose)
            {
                var t = kv.Value;
                if (t.IsIdentity) continue;
                for (int i = 0; i < kv.Key.Length; i++)
                {
                    h ^= kv.Key[i];
                    h *= 1099511628211UL;
                }
                h ^= (uint)(int)MathF.Round(t.PositionDelta.X * 10000f); h *= 1099511628211UL;
                h ^= (uint)(int)MathF.Round(t.PositionDelta.Y * 10000f); h *= 1099511628211UL;
                h ^= (uint)(int)MathF.Round(t.PositionDelta.Z * 10000f); h *= 1099511628211UL;
                h ^= (uint)(int)MathF.Round(t.RotationDelta.X * 10000f); h *= 1099511628211UL;
                h ^= (uint)(int)MathF.Round(t.RotationDelta.Y * 10000f); h *= 1099511628211UL;
                h ^= (uint)(int)MathF.Round(t.RotationDelta.Z * 10000f); h *= 1099511628211UL;
                h ^= (uint)(int)MathF.Round(t.RotationDelta.W * 10000f); h *= 1099511628211UL;
            }
        }
        return h == 0 ? 1UL : h;
    }

    private static ulong CombineSignatures(ulong a, ulong b)
    {
        unchecked
        {
            ulong h = a ^ (b * 0x9E3779B97F4A7C15UL + 0x517CC1B727220A95UL + (a << 6) + (a >> 2));
            return h == 0 ? 1UL : h;
        }
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            DisposeLocked();
        }
    }

    private void DisposeLocked()
    {
        _morphVb?.Dispose(); _morphVb = null;
        _morphStructSrv?.Dispose(); _morphStructSrv = null;
        _morphStructBuf?.Dispose(); _morphStructBuf = null;
        _skinOutUav?.Dispose(); _skinOutUav = null;
        _skinOutVb?.Dispose(); _skinOutVb = null;
        _boneMatSrv?.Dispose(); _boneMatSrv = null;
        _boneMatBuf?.Dispose(); _boneMatBuf = null;
        _customSkinWeightsSrv?.Dispose(); _customSkinWeightsSrv = null;
        _customSkinWeightsBuf?.Dispose(); _customSkinWeightsBuf = null;
        _activeSkinWeightsSrv = null;
        _lastUploadedWeightsRef = null;
        _lastCustomRigRaw = null;
        _lastCustomRigBaseSkel = null;
        _lastCustomRigVertCount = 0;
        _customSkinWeightsCap = 0;
        _effectiveSkeleton = null;
        _cbSkin?.Dispose(); _cbSkin = null;
        _csSkin?.Dispose(); _csSkin = null;

        _morphVbCap = 0;
        _morphStructCap = 0;
        _skinOutCap = 0;
        _boneMatCap = 0;
        _devicePtr = IntPtr.Zero;
        _deviceInitialized = false;
        _hasValidDeform = false;
        _lastBaseVbPtr = IntPtr.Zero;
        _lastVertCount = 0;
        _lastMorphSig = 0;
        _lastMorphVbSig = 0;
        _lastMorphStructSig = 0;
        _lastFullSig = 0;
        _cpuSkinnedDirty = true;
    }
}
