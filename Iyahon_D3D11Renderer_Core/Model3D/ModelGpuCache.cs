using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using Iyahon_D3D11Renderer_Core.Model3D.Parsers;
using Vortice.Direct3D11;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D;

internal sealed class CachedGpuModel : IDisposable
{
    private readonly List<ID3D11Texture2D> _ownedTextures;
    private readonly List<ID3D11ShaderResourceView> _ownedSrvs;
    private List<IDisposable> _pinnedNodeResources;
    private readonly ObjPartRenderInfo[] _unsortedParts;
    private readonly int[]? _partMaterialIndices;
    private bool _disposed;

    private static long s_nextGeometryUniqueId;
    public long GeometryUniqueId { get; } = System.Threading.Interlocked.Increment(ref s_nextGeometryUniqueId);
    public IntPtr DevicePtr { get; }
    public ID3D11Buffer VertexBuffer { get; }
    public ID3D11Buffer IndexBuffer { get; }
    public ObjPartRenderInfo[] Parts { get; }
    public Vector3 BoundsMin { get; }
    public Vector3 BoundsMax { get; }
    public Vector3[]? BoundingSupportPoints { get; init; }
    public Matrix4x4? GeometryNodesCameraOverride { get; set; }
    public bool HasRefBounds { get; init; }
    public Vector3 RefBoundsMin { get; init; }
    public Vector3 RefBoundsMax { get; init; }
    public Vector3 ModelCenter { get; }
    public float ModelScale { get; }
    public int IndexCount { get; }
    public long EstimatedGpuBytes { get; }
    public bool IsDisposed => _disposed;
    internal int[]? PartMaterialIndices => _partMaterialIndices;
    internal ObjPartRenderInfo[] UnsortedParts => _unsortedParts;
    internal ObjPartRenderInfo[]? BaseDonorParts { get; }
    internal bool HasTimeDependentMaterial { get; set; }
    internal Viewport3D.Modeling.EditableMesh? SourceEditableMesh { get; set; }
    internal long LastTimeKey { get; set; } = long.MinValue;
    internal object SyncRoot { get; } = new();

    public ObjPartRenderInfo? GetPartByOriginalIndex(int originalIndex)
        => (originalIndex >= 0 && originalIndex < _unsortedParts.Length) ? _unsortedParts[originalIndex] : null;

    public CachedGpuModel(
        IntPtr devicePtr,
        ID3D11Buffer vb,
        ID3D11Buffer ib,
        ObjPartRenderInfo[] parts,
        List<ID3D11Texture2D> ownedTextures,
        List<ID3D11ShaderResourceView> ownedSrvs,
        Vector3 boundsMin,
        Vector3 boundsMax,
        Vector3 modelCenter,
        float modelScale,
        int indexCount,
        long estimatedGpuBytes,
        ObjPartRenderInfo[]? unsortedParts = null,
        int[]? partMaterialIndices = null,
        List<IDisposable>? pinnedNodeResources = null,
        ObjPartRenderInfo[]? baseDonorParts = null)
    {
        DevicePtr = devicePtr;
        VertexBuffer = vb;
        IndexBuffer = ib;
        Parts = parts;
        _unsortedParts = unsortedParts ?? parts;
        _partMaterialIndices = partMaterialIndices;
        _ownedTextures = ownedTextures;
        _ownedSrvs = ownedSrvs;
        _pinnedNodeResources = pinnedNodeResources ?? new List<IDisposable>();
        BaseDonorParts = baseDonorParts;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
        ModelCenter = modelCenter;
        ModelScale = modelScale;
        IndexCount = indexCount;
        EstimatedGpuBytes = estimatedGpuBytes;
    }

    internal void ReplacePinnedNodeResources(List<IDisposable> nextPins)
    {
        List<IDisposable> toDispose;
        lock (SyncRoot)
        {
            if (_disposed)
            {
                toDispose = nextPins;
            }
            else
            {
                toDispose = _pinnedNodeResources;
                _pinnedNodeResources = nextPins;
            }
        }
        foreach (var pin in toDispose)
        {
            try { pin.Dispose(); } catch { }
        }
    }

    internal bool HasDisposedResources()
    {
        if (_disposed || VertexBuffer.NativePointer == IntPtr.Zero || IndexBuffer.NativePointer == IntPtr.Zero)
            return true;
        return ObjModelData.HasDisposedPartResources(Parts) || ObjModelData.HasDisposedPartResources(_unsortedParts);
    }

    private ID3D11Buffer? _smoothNormalBuffer;
    private readonly object _smoothNormalLock = new();
    internal Vector3[]? CpuPositions;
    internal Vector3[]? CpuNormals;
    internal ModelVertex[]? CpuVertices;
    internal uint[]? CpuIndices;
    public ShapeKeys.ShapeKeyData[]? ShapeKeys { get; init; }
    public Rigging.SkeletonData? Skeleton { get; init; }

    private ID3D11Buffer? _skinBaseVertsBuf;
    private ID3D11ShaderResourceView? _skinBaseVertsSrv;
    private ID3D11Buffer? _skinWeightsBuf;
    private ID3D11ShaderResourceView? _skinWeightsSrv;
    private readonly object _skinGpuLock = new();

    public unsafe bool GetOrCreateBaseVertsSrv(
        ID3D11Device? device,
        out ID3D11ShaderResourceView? baseVertsSrv)
    {
        baseVertsSrv = null;
        if (_disposed || device == null || CpuVertices == null || CpuVertices.Length == 0)
            return false;

        if (_skinBaseVertsSrv != null && _skinBaseVertsSrv.NativePointer != IntPtr.Zero)
        {
            baseVertsSrv = _skinBaseVertsSrv;
            return true;
        }

        lock (_skinGpuLock)
        {
            if (_disposed) return false;
            if (_skinBaseVertsSrv != null && _skinBaseVertsSrv.NativePointer != IntPtr.Zero)
            {
                baseVertsSrv = _skinBaseVertsSrv;
                return true;
            }

            try
            {
                int vCount = CpuVertices.Length;
                int vStride = System.Runtime.InteropServices.Marshal.SizeOf<ModelVertex>();
                fixed (ModelVertex* vPtr = CpuVertices)
                {
                    _skinBaseVertsBuf = device.CreateBuffer(new BufferDescription
                    {
                        ByteWidth = vCount * vStride,
                        BindFlags = BindFlags.ShaderResource,
                        Usage = ResourceUsage.Immutable,
                        MiscFlags = Vortice.Direct3D11.ResourceOptionFlags.BufferStructured,
                        StructureByteStride = vStride,
                    }, new SubresourceData(vPtr, vCount * vStride));
                }
                _skinBaseVertsSrv = device.CreateShaderResourceView(_skinBaseVertsBuf, new ShaderResourceViewDescription
                {
                    Format = Vortice.DXGI.Format.Unknown,
                    ViewDimension = Vortice.Direct3D.ShaderResourceViewDimension.Buffer,
                    Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = vCount },
                });
                baseVertsSrv = _skinBaseVertsSrv;
                return true;
            }
            catch (Exception ex)
            {
                ModelLoadHelper.Log($"Base verts GPU SRV creation failed: {ex.Message}");
                try { _skinBaseVertsSrv?.Dispose(); _skinBaseVertsSrv = null; } catch { }
                try { _skinBaseVertsBuf?.Dispose(); _skinBaseVertsBuf = null; } catch { }
                return false;
            }
        }
    }

    public unsafe bool GetOrCreateSkinGpuResources(
        ID3D11Device? device,
        out ID3D11ShaderResourceView? baseVertsSrv,
        out ID3D11ShaderResourceView? skinWeightsSrv)
    {
        baseVertsSrv = null;
        skinWeightsSrv = null;
        if (_disposed || device == null || CpuVertices == null || CpuVertices.Length == 0 ||
            Skeleton?.VertexWeights == null || Skeleton.VertexWeights.Length != CpuVertices.Length)
            return false;

        if (!GetOrCreateBaseVertsSrv(device, out baseVertsSrv) || baseVertsSrv == null)
            return false;

        if (_skinWeightsSrv != null && _skinWeightsSrv.NativePointer != IntPtr.Zero)
        {
            skinWeightsSrv = _skinWeightsSrv;
            return true;
        }

        lock (_skinGpuLock)
        {
            if (_disposed) return false;
            if (_skinWeightsSrv != null && _skinWeightsSrv.NativePointer != IntPtr.Zero)
            {
                skinWeightsSrv = _skinWeightsSrv;
                return true;
            }

            try
            {
                int vCount = CpuVertices.Length;
                int wStride = System.Runtime.InteropServices.Marshal.SizeOf<Rigging.VertexSkinData>();
                fixed (Rigging.VertexSkinData* wPtr = Skeleton.VertexWeights)
                {
                    _skinWeightsBuf = device.CreateBuffer(new BufferDescription
                    {
                        ByteWidth = vCount * wStride,
                        BindFlags = BindFlags.ShaderResource,
                        Usage = ResourceUsage.Immutable,
                        MiscFlags = Vortice.Direct3D11.ResourceOptionFlags.BufferStructured,
                        StructureByteStride = wStride,
                    }, new SubresourceData(wPtr, vCount * wStride));
                }
                _skinWeightsSrv = device.CreateShaderResourceView(_skinWeightsBuf, new ShaderResourceViewDescription
                {
                    Format = Vortice.DXGI.Format.Unknown,
                    ViewDimension = Vortice.Direct3D.ShaderResourceViewDimension.Buffer,
                    Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = vCount },
                });

                skinWeightsSrv = _skinWeightsSrv;
                return true;
            }
            catch (Exception ex)
            {
                ModelLoadHelper.Log($"Skin GPU SRV creation failed: {ex.Message}");
                try { _skinWeightsSrv?.Dispose(); _skinWeightsSrv = null; } catch { }
                try { _skinWeightsBuf?.Dispose(); _skinWeightsBuf = null; } catch { }
                return false;
            }
        }
    }

    public ID3D11Buffer? GetOrCreateSmoothNormalBuffer(ID3D11Device? device, ID3D11DeviceContext? ctx = null)
    {
        if (_disposed || device == null) return null;
        var existing = _smoothNormalBuffer;
        if (existing != null && existing.NativePointer != IntPtr.Zero)
            return existing;

        lock (_smoothNormalLock)
        {
            if (_disposed) return null;
            if (_smoothNormalBuffer != null && _smoothNormalBuffer.NativePointer != IntPtr.Zero)
                return _smoothNormalBuffer;

            if (CpuPositions != null && CpuNormals != null)
            {
                _smoothNormalBuffer = ModelGpuCache.CreateSmoothNormalBufferFromCpu(device, CpuPositions, CpuNormals);
            }
            else if (ctx != null && VertexBuffer != null && VertexBuffer.NativePointer != IntPtr.Zero)
            {
                _smoothNormalBuffer = ModelGpuCache.CreateSmoothNormalBufferFromGpuVb(device, ctx, VertexBuffer);
            }
            return _smoothNormalBuffer;
        }
    }

    public ObjModelData CreateRenderData(
        bool normalizeSize,
        bool groundToOrigin,
        float unitScale,
        Vector3 localScale,
        Vector3 localRotationDeg,
        Vector4 tintColor,
        bool overrideMaterial,
        float overrideMetallic,
        float overrideRoughness,
        float emissiveMultiplier,
        bool cullBackface)
    {
        return new ObjModelData
        {
            VertexBuffer = VertexBuffer,
            IndexBuffer = IndexBuffer,
            Parts = Parts,
            BoundsMin = BoundsMin,
            BoundsMax = BoundsMax,
            BoundingSupportPoints = BoundingSupportPoints,
            HasRefBounds = HasRefBounds,
            RefBoundsMin = RefBoundsMin,
            RefBoundsMax = RefBoundsMax,
            ModelCenter = ModelCenter,
            ModelScale = ModelScale,
            IndexCount = IndexCount,
            CpuVertices = CpuVertices,
            CpuIndices = CpuIndices,
            NormalizeSize = normalizeSize,
            GroundToOrigin = groundToOrigin,
            UnitScale = unitScale,
            LocalScale = localScale,
            LocalRotationDeg = localRotationDeg,
            TintColor = tintColor,
            OverrideMaterial = overrideMaterial,
            OverrideMetallic = overrideMetallic,
            OverrideRoughness = overrideRoughness,
            EmissiveMultiplier = emissiveMultiplier,
            CullBackface = cullBackface,
            SmoothNormalBuffer = _smoothNormalBuffer,
            GeometryUniqueId = GeometryUniqueId,
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        List<IDisposable> pinsToDispose;
        lock (SyncRoot)
        {
            pinsToDispose = _pinnedNodeResources;
            _pinnedNodeResources = new List<IDisposable>();
        }
        foreach (var pin in pinsToDispose)
        {
            try { pin.Dispose(); } catch { }
        }

        foreach (var srv in _ownedSrvs)
        {
            try { srv.Dispose(); } catch { }
        }
        _ownedSrvs.Clear();

        foreach (var tex in _ownedTextures)
        {
            try { tex.Dispose(); } catch { }
        }
        _ownedTextures.Clear();

        try { _skinBaseVertsSrv?.Dispose(); _skinBaseVertsSrv = null; } catch { }
        try { _skinBaseVertsBuf?.Dispose(); _skinBaseVertsBuf = null; } catch { }
        try { _skinWeightsSrv?.Dispose(); _skinWeightsSrv = null; } catch { }
        try { _skinWeightsBuf?.Dispose(); _skinWeightsBuf = null; } catch { }
        try { _smoothNormalBuffer?.Dispose(); _smoothNormalBuffer = null; } catch { }
        try { IndexBuffer.Dispose(); } catch { }
        try { VertexBuffer.Dispose(); } catch { }
    }
}

internal static class ModelGpuCache
{
    private const int MaxCachedModelsPerDevice = 24;

    private readonly record struct CacheKey(
        IntPtr DevicePtr,
        string Path,
        long LastWriteUtcTicks,
        long FileLength,
        int MaxTextureSize);

    private readonly record struct EmbeddedCacheKey(
        IntPtr DevicePtr,
        int DataHash,
        int DataLength,
        string BaseFilePathLower,
        int MaxTextureSize);

    private readonly record struct ModifiedCacheKey(
        IntPtr DevicePtr,
        string BaseSourceKey,
        string ModifierKey,
        string SceneTargetsKey,
        int MaxTextureSize);

    private sealed class ParsedModelCacheEntry
    {
        public string PathLower = string.Empty;
        public long WriteTicks;
        public long FileLength;
        public long LastStatTickMs;
        public ParsedModel Parsed = null!;
        public Viewport3D.Modeling.EditableMesh? BaseEditable;
    }

    private sealed class FileStatEntry
    {
        public string FullLower = string.Empty;
        public long WriteTicks;
        public long FileLength;
        public long LastStatTickMs;
    }

    private const long FileStatCacheTtlMs = 1000;

    private const int MaxEmbeddedModelsPerDevice = 32;
    private const int MaxProceduralModelsPerDevice = 32;
    private const int MaxParsedModels = 6;
    private const int MaxModifiedModelsPerDevice = 32;

    private static readonly object s_lock = new();
    private static readonly List<(CacheKey Key, CachedGpuModel Model)> s_lru = new();
    private static readonly List<(EmbeddedCacheKey Key, string Data, CachedGpuModel Model)> s_embeddedLru = new();
    private static readonly List<(IntPtr DevicePtr, string Key, CachedGpuModel Model)> s_proceduralLru = new();
    private static readonly List<ParsedModelCacheEntry> s_parsedModelLru = new();
    private static readonly Dictionary<string, FileStatEntry> s_fileStatCache = new(StringComparer.Ordinal);
    private static readonly List<(ModifiedCacheKey Key, string? EmbeddedData, CachedGpuModel Model)> s_modifiedLru = new();

    static ModelGpuCache()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ClearAll();
    }

    internal static string ComputeStringHash64(string text)
    {
        ulong h = 14695981039346656037UL;
        unchecked
        {
            for (int i = 0; i < text.Length; i++)
            {
                h ^= text[i];
                h *= 1099511628211UL;
            }
        }
        return h.ToString("X16", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void EvictExcessForDeviceLocked<T>(
        List<T> list,
        int maxPerDevice,
        Func<T, IntPtr> getDevPtr,
        Func<T, CachedGpuModel> getModel,
        IntPtr devPtr)
    {
        int devCount = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (getDevPtr(list[i]) == devPtr)
                devCount++;
        }
        while (devCount > maxPerDevice)
        {
            int removeIdx = -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (getDevPtr(list[i]) == devPtr)
                {
                    removeIdx = i;
                    break;
                }
            }
            if (removeIdx < 0) break;
            var oldModel = getModel(list[removeIdx]);
            list.RemoveAt(removeIdx);
            oldModel.Dispose();
            devCount--;
        }
    }

    public static CachedGpuModel? GetOrBuildProceduralMesh(
        ID3D11Device? device,
        string cacheKey,
        Func<Viewport3D.Modeling.EditableMesh> meshFactory)
    {
        if (device == null || string.IsNullOrWhiteSpace(cacheKey))
            return null;

        IntPtr devPtr = device.NativePointer;
        lock (s_lock)
        {
            EvictStaleEntriesLocked(device);
            for (int i = s_proceduralLru.Count - 1; i >= 0; i--)
            {
                var entry = s_proceduralLru[i];
                if (entry.DevicePtr == devPtr && string.Equals(entry.Key, cacheKey, StringComparison.Ordinal))
                {
                    if (entry.Model.HasDisposedResources())
                    {
                        s_proceduralLru.RemoveAt(i);
                        entry.Model.Dispose();
                        continue;
                    }
                    s_proceduralLru.RemoveAt(i);
                    s_proceduralLru.Add(entry);
                    return entry.Model;
                }
            }
        }

        var mesh = meshFactory();
        var parsed = mesh.ToParsedModel();
        ID3D11Buffer? vb = null;
        ID3D11Buffer? ib = null;
        CachedGpuModel? uploaded = null;
        try
        {
            UploadVertexAndIndexBuffers(device, parsed, out vb, out ib, out long gpuBytes);
            int partCount = parsed.Parts.Count;
            var gpuParts = new ObjPartRenderInfo[partCount];
            for (int i = 0; i < partCount; i++)
            {
                var p = parsed.Parts[i];
                gpuParts[i] = new ObjPartRenderInfo
                {
                    IndexOffset = p.IndexOffset,
                    IndexCount = p.IndexCount,
                    BaseColor = p.BaseColor,
                    EmissiveColor = p.EmissiveColor,
                    Metallic = p.Metallic,
                    Roughness = p.Roughness,
                    Transmission = p.Transmission,
                    Ior = p.Ior > 0f ? p.Ior : 1.5f,
                    ForceOpaque = p.ForceOpaque,
                    AlphaCutoff = p.AlphaCutoff,
                    CullBackface = p.CullBackface,
                    DisableShadow = !p.CastShadow,
                    PartName = p.Name,
                    PartGroupName = p.GroupName,
                };
            }

            var unsortedParts = (ObjPartRenderInfo[])gpuParts.Clone();
            StablePartitionOpaqueFirst(gpuParts);

            uploaded = new CachedGpuModel(
                devPtr,
                vb,
                ib,
                gpuParts,
                new List<ID3D11Texture2D>(),
                new List<ID3D11ShaderResourceView>(),
                parsed.BoundsMin,
                parsed.BoundsMax,
                parsed.ModelCenter,
                parsed.ModelScale,
                parsed.Indices.Length,
                gpuBytes,
                unsortedParts)
            {
                BoundingSupportPoints = ComputeBoundingSupportPoints(parsed),
                HasRefBounds = parsed.HasRefBounds,
                RefBoundsMin = parsed.RefBoundsMin,
                RefBoundsMax = parsed.RefBoundsMax,
                CpuVertices = parsed.Vertices,
                CpuIndices = parsed.Indices,
            };
        }
        catch (Exception ex)
        {
            ModelLoadHelper.Log($"プロシージャル図形GPU生成失敗: {ex.Message}");
            try { ib?.Dispose(); } catch { }
            try { vb?.Dispose(); } catch { }
            return null;
        }

        lock (s_lock)
        {
            for (int i = s_proceduralLru.Count - 1; i >= 0; i--)
            {
                var existing = s_proceduralLru[i];
                if (existing.DevicePtr == devPtr && string.Equals(existing.Key, cacheKey, StringComparison.Ordinal))
                {
                    if (existing.Model.HasDisposedResources())
                    {
                        s_proceduralLru.RemoveAt(i);
                        existing.Model.Dispose();
                        continue;
                    }
                    uploaded.Dispose();
                    s_proceduralLru.RemoveAt(i);
                    s_proceduralLru.Add(existing);
                    return existing.Model;
                }
            }

            s_proceduralLru.Add((devPtr, cacheKey, uploaded));
            EvictExcessForDeviceLocked(s_proceduralLru, MaxProceduralModelsPerDevice, e => e.DevicePtr, e => e.Model, devPtr);
            return uploaded;
        }
    }

    private static string NormalizePathKey(string filePath)
    {
        string trimmed = filePath.Trim();
        try
        {
            return Path.GetFullPath(trimmed).ToLowerInvariant();
        }
        catch
        {
            return trimmed.ToLowerInvariant();
        }
    }

    private static bool TryResolveFileStatCached(string filePath, out string fullLower, out long writeTicks, out long fileLength)
    {
        fullLower = string.Empty;
        writeTicks = 0;
        fileLength = 0;
        if (string.IsNullOrWhiteSpace(filePath)) return false;

        string rawKey = filePath.Trim().ToLowerInvariant();
        long now = Environment.TickCount64;
        lock (s_lock)
        {
            if (s_fileStatCache.TryGetValue(rawKey, out var cached) &&
                (now - cached.LastStatTickMs) < FileStatCacheTtlMs)
            {
                fullLower = cached.FullLower;
                writeTicks = cached.WriteTicks;
                fileLength = cached.FileLength;
                return true;
            }
        }

        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists)
            {
                lock (s_lock) s_fileStatCache.Remove(rawKey);
                return false;
            }
            fullLower = info.FullName.ToLowerInvariant();
            writeTicks = info.LastWriteTimeUtc.Ticks;
            fileLength = info.Length;
        }
        catch
        {
            return false;
        }

        lock (s_lock)
        {
            if (s_fileStatCache.Count > 256)
                s_fileStatCache.Clear();
            s_fileStatCache[rawKey] = new FileStatEntry
            {
                FullLower = fullLower,
                WriteTicks = writeTicks,
                FileLength = fileLength,
                LastStatTickMs = now,
            };
        }
        return true;
    }

    public static CachedGpuModel? GetOrLoad(
        ID3D11Device? device,
        ID3D11DeviceContext? ctx,
        string? filePath,
        int maxTextureSize)
    {
        if (device == null || ctx == null || string.IsNullOrWhiteSpace(filePath))
            return null;

        if (!TryResolveFileStatCached(filePath, out string fullLower, out long writeTicks, out long fileLength))
            return null;

        var key = new CacheKey(device.NativePointer, fullLower, writeTicks, fileLength, maxTextureSize);

        lock (s_lock)
        {
            // 無効化・デバイスロストされたエントリを整理
            EvictStaleEntriesLocked(device);

            for (int i = s_lru.Count - 1; i >= 0; i--)
            {
                if (s_lru[i].Key.Equals(key))
                {
                    var hit = s_lru[i];
                    if (hit.Model.HasDisposedResources())
                    {
                        s_lru.RemoveAt(i);
                        hit.Model.Dispose();
                        continue;
                    }
                    s_lru.RemoveAt(i);
                    s_lru.Add(hit);
                    return hit.Model;
                }
            }
        }

        // ロック外でパース＆GPUアップロード（他フレーム・別モデルをブロックしない）
        var parsed = ModelParserDispatcher.Parse(key.Path);
        if (parsed == null || parsed.Vertices.Length == 0 || parsed.Indices.Length < 3)
            return null;

        var uploaded = UploadToGpu(device, ctx, parsed, maxTextureSize);
        if (uploaded == null)
            return null;

        lock (s_lock)
        {
            for (int i = s_lru.Count - 1; i >= 0; i--)
            {
                if (s_lru[i].Key.Equals(key))
                {
                    var existing = s_lru[i];
                    if (existing.Model.HasDisposedResources())
                    {
                        s_lru.RemoveAt(i);
                        existing.Model.Dispose();
                        continue;
                    }
                    // 競合で既に他スレッドが登録済みなら新しい方を破棄して既存を返す
                    uploaded.Dispose();
                    s_lru.RemoveAt(i);
                    s_lru.Add(existing);
                    return existing.Model;
                }
            }

            s_lru.Add((key, uploaded));
            EvictExcessForDeviceLocked(s_lru, MaxCachedModelsPerDevice, e => e.Key.DevicePtr, e => e.Model, key.DevicePtr);
            return uploaded;
        }
    }

    public static CachedGpuModel? GetOrBuildFromEditableMesh(
        ID3D11Device? device,
        ID3D11DeviceContext? ctx,
        string? embeddedMeshData,
        string? baseFilePath,
        int maxTextureSize)
        => GetOrBuildFromEditableMeshAtTime(device, ctx, embeddedMeshData, baseFilePath, maxTextureSize, null);

    public static CachedGpuModel? GetOrBuildFromEditableMeshAtTime(
        ID3D11Device? device,
        ID3D11DeviceContext? ctx,
        string? embeddedMeshData,
        string? baseFilePath,
        int maxTextureSize,
        Viewport3D.Shading.ShaderEvalTime? evalTime)
    {
        if (device == null || ctx == null || string.IsNullOrWhiteSpace(embeddedMeshData))
            return null;

        string baseLower = string.IsNullOrWhiteSpace(baseFilePath)
            ? string.Empty
            : baseFilePath.Trim().ToLowerInvariant();
        var key = new EmbeddedCacheKey(
            device.NativePointer,
            embeddedMeshData.GetHashCode(StringComparison.Ordinal),
            embeddedMeshData.Length,
            baseLower,
            maxTextureSize);

        CachedGpuModel? hitModel = null;
        lock (s_lock)
        {
            EvictStaleEntriesLocked(device);
            for (int i = s_embeddedLru.Count - 1; i >= 0; i--)
            {
                var entry = s_embeddedLru[i];
                if (entry.Key.Equals(key) && string.Equals(entry.Data, embeddedMeshData, StringComparison.Ordinal))
                {
                    if (entry.Model.HasDisposedResources())
                    {
                        s_embeddedLru.RemoveAt(i);
                        entry.Model.Dispose();
                        continue;
                    }
                    s_embeddedLru.RemoveAt(i);
                    s_embeddedLru.Add(entry);
                    hitModel = entry.Model;
                    break;
                }
            }
        }

        if (hitModel != null)
        {
            if (hitModel.HasTimeDependentMaterial && hitModel.SourceEditableMesh != null && evalTime.HasValue)
            {
                long tKey = ComputeCombinedTimeKey(hitModel.SourceEditableMesh, evalTime.Value);
                if (tKey != hitModel.LastTimeKey)
                {
                    lock (hitModel.SyncRoot)
                    {
                        if (tKey != hitModel.LastTimeKey)
                        {
                            RefreshTransientMaterials(device, ctx, hitModel, hitModel.SourceEditableMesh, null, null, evalTime);
                            hitModel.LastTimeKey = tKey;
                        }
                    }
                }
            }
            return hitModel;
        }

        if (!Viewport3D.Modeling.EditableMesh.TryDeserialize(embeddedMeshData, out var editable) || editable == null)
            return null;

        var parsed = editable.ToParsedModel();
        ParsedModel? baseParsed = !string.IsNullOrWhiteSpace(baseFilePath)
            ? ModelParserDispatcher.Parse(baseFilePath)
            : null;
        CopyPartTexturesFromTemplate(parsed, baseParsed);

        var uploaded = UploadToGpu(device, ctx, parsed, maxTextureSize, evalTime);
        if (uploaded == null)
            return null;

        bool timeDep = HasAnyTimeDependency(editable);
        if (timeDep)
        {
            uploaded.HasTimeDependentMaterial = true;
            uploaded.SourceEditableMesh = editable;
            uploaded.LastTimeKey = evalTime.HasValue ? ComputeCombinedTimeKey(editable, evalTime.Value) : 0L;
        }

        lock (s_lock)
        {
            for (int i = s_embeddedLru.Count - 1; i >= 0; i--)
            {
                var existing = s_embeddedLru[i];
                if (existing.Key.Equals(key) && string.Equals(existing.Data, embeddedMeshData, StringComparison.Ordinal))
                {
                    if (existing.Model.HasDisposedResources())
                    {
                        s_embeddedLru.RemoveAt(i);
                        existing.Model.Dispose();
                        continue;
                    }
                    uploaded.Dispose();
                    s_embeddedLru.RemoveAt(i);
                    s_embeddedLru.Add(existing);
                    return existing.Model;
                }
            }

            s_embeddedLru.Add((key, embeddedMeshData, uploaded));
            EvictExcessForDeviceLocked(s_embeddedLru, MaxEmbeddedModelsPerDevice, e => e.Key.DevicePtr, e => e.Model, key.DevicePtr);
            return uploaded;
        }
    }

    private static bool TryGetParsedModelCached(
        string? filePath,
        out ParsedModel? parsed,
        out Viewport3D.Modeling.EditableMesh? baseEditable,
        out string fileKey)
        => TryGetParsedModelCached(filePath, needEditableMesh: true, out parsed, out baseEditable, out fileKey);

    private static bool TryGetParsedModelCached(
        string? filePath,
        bool needEditableMesh,
        out ParsedModel? parsed,
        out Viewport3D.Modeling.EditableMesh? baseEditable,
        out string fileKey)
    {
        parsed = null;
        baseEditable = null;
        fileKey = string.Empty;
        if (string.IsNullOrWhiteSpace(filePath)) return false;

        string normKey = NormalizePathKey(filePath);
        long now = Environment.TickCount64;
        ParsedModelCacheEntry? hitEntry = null;
        Viewport3D.Modeling.EditableMesh? editTemplate = null;

        lock (s_lock)
        {
            for (int i = s_parsedModelLru.Count - 1; i >= 0; i--)
            {
                var e = s_parsedModelLru[i];
                if (string.Equals(e.PathLower, normKey, StringComparison.Ordinal) &&
                    (now - e.LastStatTickMs) < FileStatCacheTtlMs)
                {
                    s_parsedModelLru.RemoveAt(i);
                    s_parsedModelLru.Add(e);
                    hitEntry = e;
                    editTemplate = e.BaseEditable;
                    break;
                }
            }
        }

        string fullLower = normKey;
        long writeTicks = 0;
        long fileLength = 0;

        if (hitEntry == null)
        {
            if (!TryResolveFileStatCached(filePath, out fullLower, out writeTicks, out fileLength))
                return false;

            lock (s_lock)
            {
                for (int i = s_parsedModelLru.Count - 1; i >= 0; i--)
                {
                    var e = s_parsedModelLru[i];
                    if (e.WriteTicks == writeTicks && e.FileLength == fileLength &&
                        string.Equals(e.PathLower, fullLower, StringComparison.Ordinal))
                    {
                        e.LastStatTickMs = now;
                        s_parsedModelLru.RemoveAt(i);
                        s_parsedModelLru.Add(e);
                        hitEntry = e;
                        editTemplate = e.BaseEditable;
                        break;
                    }
                }
            }
        }

        if (hitEntry != null)
        {
            parsed = hitEntry.Parsed;
            fileKey = $"{hitEntry.PathLower}:{hitEntry.WriteTicks}:{hitEntry.FileLength}";
            if (!needEditableMesh)
                return true;

            if (editTemplate == null)
            {
                editTemplate = Viewport3D.Modeling.EditableMesh.FromParsedModel(hitEntry.Parsed);
                editTemplate.SourceFilePath = filePath;
                lock (s_lock)
                {
                    if (hitEntry.BaseEditable == null)
                        hitEntry.BaseEditable = editTemplate;
                    else
                        editTemplate = hitEntry.BaseEditable;
                }
            }
            baseEditable = editTemplate.Clone();
            return true;
        }

        var newlyParsed = ModelParserDispatcher.Parse(fullLower);
        if (newlyParsed == null || newlyParsed.Vertices.Length == 0 || newlyParsed.Indices.Length < 3)
            return false;

        Viewport3D.Modeling.EditableMesh? newlyEdit = null;
        if (needEditableMesh)
        {
            newlyEdit = Viewport3D.Modeling.EditableMesh.FromParsedModel(newlyParsed);
            newlyEdit.SourceFilePath = filePath;
        }

        ParsedModelCacheEntry? finalEntry = null;
        Viewport3D.Modeling.EditableMesh? finalTemplate = null;
        lock (s_lock)
        {
            for (int i = s_parsedModelLru.Count - 1; i >= 0; i--)
            {
                var e = s_parsedModelLru[i];
                if (e.WriteTicks == writeTicks && e.FileLength == fileLength &&
                    string.Equals(e.PathLower, fullLower, StringComparison.Ordinal))
                {
                    e.LastStatTickMs = now;
                    if (e.BaseEditable == null && newlyEdit != null)
                        e.BaseEditable = newlyEdit;
                    s_parsedModelLru.RemoveAt(i);
                    s_parsedModelLru.Add(e);
                    finalEntry = e;
                    finalTemplate = e.BaseEditable;
                    break;
                }
            }

            if (finalEntry == null)
            {
                finalEntry = new ParsedModelCacheEntry
                {
                    PathLower = fullLower,
                    WriteTicks = writeTicks,
                    FileLength = fileLength,
                    LastStatTickMs = now,
                    Parsed = newlyParsed,
                    BaseEditable = newlyEdit,
                };
                finalTemplate = newlyEdit;
                s_parsedModelLru.Add(finalEntry);
                while (s_parsedModelLru.Count > MaxParsedModels)
                    s_parsedModelLru.RemoveAt(0);
            }
        }

        parsed = finalEntry.Parsed;
        fileKey = $"{finalEntry.PathLower}:{finalEntry.WriteTicks}:{finalEntry.FileLength}";
        if (needEditableMesh)
        {
            if (finalTemplate == null)
            {
                finalTemplate = Viewport3D.Modeling.EditableMesh.FromParsedModel(finalEntry.Parsed);
                finalTemplate.SourceFilePath = filePath;
                lock (s_lock)
                {
                    if (finalEntry.BaseEditable == null)
                        finalEntry.BaseEditable = finalTemplate;
                    else
                        finalTemplate = finalEntry.BaseEditable;
                }
            }
            baseEditable = finalTemplate.Clone();
        }
        return true;
    }

    internal static bool TryGetParsedModelOnly(string? filePath, out ParsedModel? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        return TryGetParsedModelCached(filePath, needEditableMesh: false, out parsed, out _, out _);
    }

    internal static IReadOnlyList<(string PartKey, int TriCount, int MaterialCount)>? TryGetLoadedPartSummary(
        string? filePath,
        bool allowDiskParse = false)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        string normKey = NormalizePathKey(filePath);

        ObjPartRenderInfo[]? loadedParts = null;
        lock (s_lock)
        {
            for (int i = s_lru.Count - 1; i >= 0; i--)
            {
                var e = s_lru[i];
                if (!e.Model.IsDisposed && string.Equals(e.Key.Path, normKey, StringComparison.Ordinal))
                {
                    loadedParts = e.Model.UnsortedParts;
                    break;
                }
            }
        }

        if (loadedParts != null)
        {
            var map = new Dictionary<string, (int Tris, int Mats)>(StringComparer.Ordinal);
            var order = new List<string>();
            for (int i = 0; i < loadedParts.Length; i++)
            {
                ref readonly var p = ref loadedParts[i];
                string pk = ModelPartVisibilityStore.ResolvePartKey(p.PartGroupName, p.PartName, i);
                int tris = Math.Max(0, p.IndexCount / 3);
                if (!map.TryGetValue(pk, out var acc))
                {
                    order.Add(pk);
                    map[pk] = (tris, 1);
                }
                else
                {
                    map[pk] = (acc.Tris + tris, acc.Mats + 1);
                }
            }
            var res = new List<(string, int, int)>(order.Count);
            for (int i = 0; i < order.Count; i++)
            {
                var k = order[i];
                var v = map[k];
                res.Add((k, v.Tris, v.Mats));
            }
            return res;
        }

        ParsedModel? parsed = null;
        lock (s_lock)
        {
            for (int i = s_parsedModelLru.Count - 1; i >= 0; i--)
            {
                var e = s_parsedModelLru[i];
                if (string.Equals(e.PathLower, normKey, StringComparison.Ordinal))
                {
                    parsed = e.Parsed;
                    break;
                }
            }
        }

        if (parsed == null && allowDiskParse)
            TryGetParsedModelOnly(filePath, out parsed);

        if (parsed == null)
            return null;

        var pMap = new Dictionary<string, (int Tris, int Mats)>(StringComparer.Ordinal);
        var pOrder = new List<string>();
        for (int i = 0; i < parsed.Parts.Count; i++)
        {
            var p = parsed.Parts[i];
            string pk = ModelPartVisibilityStore.ResolvePartKey(p.GroupName, p.Name, i);
            int tris = Math.Max(0, p.IndexCount / 3);
            if (!pMap.TryGetValue(pk, out var acc))
            {
                pOrder.Add(pk);
                pMap[pk] = (tris, 1);
            }
            else
            {
                pMap[pk] = (acc.Tris + tris, acc.Mats + 1);
            }
        }
        var pRes = new List<(string, int, int)>(pOrder.Count);
        for (int i = 0; i < pOrder.Count; i++)
        {
            var k = pOrder[i];
            var v = pMap[k];
            pRes.Add((k, v.Tris, v.Mats));
        }
        return pRes;
    }

    private static bool TryFindLoadedGpuModelMetadata(
        string filePath,
        out ShapeKeys.ShapeKeyData[]? shapeKeys,
        out Rigging.SkeletonData? skeleton)
    {
        shapeKeys = null;
        skeleton = null;
        string normKey = NormalizePathKey(filePath);
        lock (s_lock)
        {
            for (int i = s_lru.Count - 1; i >= 0; i--)
            {
                var entry = s_lru[i];
                if (!entry.Model.IsDisposed && string.Equals(entry.Key.Path, normKey, StringComparison.Ordinal))
                {
                    shapeKeys = entry.Model.ShapeKeys;
                    skeleton = entry.Model.Skeleton;
                    return true;
                }
            }
        }
        return false;
    }

    public static ShapeKeys.ShapeKeyData[] GetAvailableShapeKeys(string? filePath, string? customShapeKeysData)
    {
        ShapeKeys.ShapeKeyData[]? baseKeys = null;
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            if (TryFindLoadedGpuModelMetadata(filePath, out var loadedKeys, out _))
                baseKeys = loadedKeys;
            else if (TryGetParsedModelCached(filePath, needEditableMesh: false, out var parsed, out _, out _))
                baseKeys = parsed?.ShapeKeys;
        }

        var custom = string.IsNullOrWhiteSpace(customShapeKeysData)
            ? null
            : ShapeKeys.CustomShapeKeyStore.Deserialize(customShapeKeysData);
        return ShapeKeys.CustomShapeKeyStore.MergeWithBase(baseKeys, custom);
    }

    public static Rigging.SkeletonData? GetSkeleton(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        if (TryFindLoadedGpuModelMetadata(filePath, out _, out var loadedSkel))
            return loadedSkel;
        if (TryGetParsedModelCached(filePath, needEditableMesh: false, out var parsed, out _, out _))
            return parsed?.Skeleton;
        return null;
    }

    internal static Viewport3D.Modeling.EditableMesh? GetOrLoadBaseEditableMesh(
        string? embeddedMeshData,
        string? filePath,
        Func<Viewport3D.Modeling.EditableMesh>? proceduralFactory,
        out ParsedModel? textureTemplate)
    {
        textureTemplate = null;
        if (!string.IsNullOrWhiteSpace(filePath))
            TryGetParsedModelCached(filePath, needEditableMesh: false, out textureTemplate, out _, out _);

        if (!string.IsNullOrWhiteSpace(embeddedMeshData) &&
            Viewport3D.Modeling.EditableMesh.TryDeserialize(embeddedMeshData, out var embMesh) &&
            embMesh != null)
        {
            embMesh.SourceFilePath ??= filePath;
            return embMesh;
        }

        if (proceduralFactory != null)
            return proceduralFactory();

        if (!string.IsNullOrWhiteSpace(filePath) &&
            TryGetParsedModelCached(filePath, needEditableMesh: true, out textureTemplate, out var fileEdit, out _))
            return fileEdit;

        return null;
    }

    public static CachedGpuModel? GetOrBuildWithModifiersAtTime(
        ID3D11Device? device,
        ID3D11DeviceContext? ctx,
        string? embeddedMeshData,
        string? filePath,
        string? proceduralCacheKey,
        Func<Viewport3D.Modeling.EditableMesh>? proceduralFactory,
        string? modifierStackData,
        Viewport3D.Modifiers.SceneModifierContext? sceneCtx,
        int selfLayer,
        Matrix4x4 selfModelToWorld,
        int maxTextureSize,
        Viewport3D.Shading.ShaderEvalTime? evalTime)
    {
        if (device == null || ctx == null) return null;

        bool hasEnabledMods = Viewport3D.Modifiers.MeshModifierStack.TryDeserialize(modifierStackData, out var modStack) &&
                              modStack.HasEnabledModifiers;
        if (!hasEnabledMods)
        {
            if (!string.IsNullOrWhiteSpace(embeddedMeshData))
                return GetOrBuildFromEditableMeshAtTime(device, ctx, embeddedMeshData, filePath, maxTextureSize, evalTime);
            if (!string.IsNullOrWhiteSpace(proceduralCacheKey) && proceduralFactory != null)
                return GetOrBuildProceduralMesh(device, proceduralCacheKey, proceduralFactory);
            if (!string.IsNullOrWhiteSpace(filePath))
                return GetOrLoad(device, ctx, filePath, maxTextureSize);
            return null;
        }

        string baseLower = string.IsNullOrWhiteSpace(filePath) ? string.Empty : filePath.Trim().ToLowerInvariant();
        string baseSourceKey;
        if (!string.IsNullOrWhiteSpace(embeddedMeshData))
        {
            baseSourceKey = $"emb:{ComputeStringHash64(embeddedMeshData)}:{embeddedMeshData.Length}:{baseLower}";
        }
        else if (!string.IsNullOrWhiteSpace(proceduralCacheKey))
        {
            baseSourceKey = $"proc:{proceduralCacheKey}";
        }
        else if (!string.IsNullOrWhiteSpace(filePath))
        {
            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists) return null;
                baseSourceKey = $"file:{info.FullName.ToLowerInvariant()}:{info.LastWriteTimeUtc.Ticks}:{info.Length}";
            }
            catch { return null; }
        }
        else
        {
            return null;
        }

        if (modStack.HasSceneDependentEnabledModifiers)
        {
            sceneCtx ??= new Viewport3D.Modifiers.SceneModifierContext();
            sceneCtx.Device ??= device;
            sceneCtx.DeviceContext ??= ctx;
        }

        string modKey = modStack.ComputeEnabledContentKey(evalTime);
        string sceneKey = (sceneCtx != null && modStack.HasSceneDependentEnabledModifiers)
            ? sceneCtx.ComputeSceneTargetsCacheKey(modStack, selfLayer, selfModelToWorld)
            : string.Empty;

        var cacheKey = new ModifiedCacheKey(device.NativePointer, baseSourceKey, modKey, sceneKey, maxTextureSize);

        CachedGpuModel? hitModel = null;
        lock (s_lock)
        {
            EvictStaleEntriesLocked(device);
            for (int i = s_modifiedLru.Count - 1; i >= 0; i--)
            {
                var entry = s_modifiedLru[i];
                if (entry.Key.Equals(cacheKey) &&
                    string.Equals(entry.EmbeddedData, embeddedMeshData, StringComparison.Ordinal))
                {
                    if (entry.Model.HasDisposedResources())
                    {
                        s_modifiedLru.RemoveAt(i);
                        entry.Model.Dispose();
                        continue;
                    }
                    s_modifiedLru.RemoveAt(i);
                    s_modifiedLru.Add(entry);
                    hitModel = entry.Model;
                    break;
                }
            }
        }

        if (hitModel != null)
        {
            if (hitModel.HasTimeDependentMaterial && hitModel.SourceEditableMesh != null && evalTime.HasValue)
            {
                long tKey = ComputeCombinedTimeKey(hitModel.SourceEditableMesh, evalTime.Value);
                if (tKey != hitModel.LastTimeKey)
                {
                    lock (hitModel.SyncRoot)
                    {
                        if (tKey != hitModel.LastTimeKey)
                        {
                            RefreshTransientMaterials(device, ctx, hitModel, hitModel.SourceEditableMesh, null, null, evalTime);
                            hitModel.LastTimeKey = tKey;
                        }
                    }
                }
            }
            if (sceneCtx != null && hitModel.GeometryNodesCameraOverride is { } cachedCam && sceneCtx.CameraOverrideMatrix == null)
            {
                sceneCtx.CameraOverrideMatrix = cachedCam;
            }
            return hitModel;
        }

        var baseMesh = GetOrLoadBaseEditableMesh(embeddedMeshData, filePath, proceduralFactory, out var textureTemplate);
        if (baseMesh == null) return null;

        var evalMesh = Viewport3D.Modifiers.MeshModifierEvaluator.Evaluate(
            baseMesh, modStack, sceneCtx, selfLayer, selfModelToWorld, null, evalTime);

        var parsed = evalMesh.ToParsedModel();
        CopyPartTexturesFromTemplate(parsed, textureTemplate);

        var uploaded = UploadToGpu(device, ctx, parsed, maxTextureSize, evalTime);
        if (uploaded == null) return null;

        uploaded.GeometryNodesCameraOverride = sceneCtx?.CameraOverrideMatrix;

        if (HasAnyTimeDependency(evalMesh))
        {
            uploaded.HasTimeDependentMaterial = true;
            uploaded.SourceEditableMesh = evalMesh;
            uploaded.LastTimeKey = evalTime.HasValue ? ComputeCombinedTimeKey(evalMesh, evalTime.Value) : 0L;
        }

        lock (s_lock)
        {
            for (int i = s_modifiedLru.Count - 1; i >= 0; i--)
            {
                var existing = s_modifiedLru[i];
                if (existing.Key.Equals(cacheKey) &&
                    string.Equals(existing.EmbeddedData, embeddedMeshData, StringComparison.Ordinal))
                {
                    if (existing.Model.HasDisposedResources())
                    {
                        s_modifiedLru.RemoveAt(i);
                        existing.Model.Dispose();
                        continue;
                    }
                    uploaded.Dispose();
                    s_modifiedLru.RemoveAt(i);
                    s_modifiedLru.Add(existing);
                    return existing.Model;
                }
            }

            s_modifiedLru.Add((cacheKey, embeddedMeshData, uploaded));
            EvictExcessForDeviceLocked(s_modifiedLru, MaxModifiedModelsPerDevice, e => e.Key.DevicePtr, e => e.Model, cacheKey.DevicePtr);
            return uploaded;
        }
    }

    internal static bool HasAnyTimeDependency(Viewport3D.Modeling.EditableMesh? mesh)
    {
        if (mesh == null) return false;
        for (int i = 0; i < mesh.Materials.Count; i++)
        {
            if (Viewport3D.Shading.ShaderNodeEvaluator.IsGraphTimeDependent(mesh.Materials[i].NodeGraph))
                return true;
        }
        return false;
    }

    internal static long ComputeCombinedTimeKey(Viewport3D.Modeling.EditableMesh mesh, Viewport3D.Shading.ShaderEvalTime evalTime)
    {
        unchecked
        {
            long acc = 17;
            for (int i = 0; i < mesh.Materials.Count; i++)
            {
                var ng = mesh.Materials[i].NodeGraph;
                if (Viewport3D.Shading.ShaderNodeEvaluator.IsGraphTimeDependent(ng))
                {
                    long k = Viewport3D.Shading.ShaderNodeEvaluator.ComputeQuantizedTimeKey(ng, evalTime, out _, out _);
                    acc = acc * 31 + k;
                }
            }
            return acc;
        }
    }

    public static CachedGpuModel? BuildTransientGpuModel(
        ID3D11Device? device,
        Viewport3D.Modeling.EditableMesh? mesh,
        CachedGpuModel? textureDonor = null,
        ID3D11DeviceContext? ctx = null,
        int? nodeResolutionOverride = null,
        Viewport3D.Shading.ShaderEvalTime? evalTime = null)
    {
        if (device == null || mesh == null) return null;

        var parsed = mesh.ToParsedModel();
        ID3D11Buffer? vb = null;
        ID3D11Buffer? ib = null;
        var pinnedNodeResources = new List<IDisposable>();
        try
        {
            UploadVertexAndIndexBuffers(device, parsed, out vb, out ib, out long gpuBytes);
            bool canBorrow = textureDonor != null && !textureDonor.IsDisposed && textureDonor.DevicePtr == device.NativePointer;

            int partCount = parsed.Parts.Count;
            var gpuParts = new ObjPartRenderInfo[partCount];
            var partMatIndices = new int[partCount];
            for (int i = 0; i < partCount; i++)
            {
                var p = parsed.Parts[i];
                partMatIndices[i] = p.MaterialSlotIndex;
                int srcIdx = p.SourcePartIndex;
                ObjPartRenderInfo? donor = (canBorrow && srcIdx >= 0) ? textureDonor!.GetPartByOriginalIndex(srcIdx) : null;
                var info = new ObjPartRenderInfo
                {
                    IndexOffset = p.IndexOffset,
                    IndexCount = p.IndexCount,
                    BaseColor = p.BaseColor,
                    EmissiveColor = p.EmissiveColor,
                    Metallic = p.Metallic,
                    Roughness = p.Roughness,
                    Texture = donor is { } dt ? dt.Texture : null,
                    NormalTexture = donor is { } dn ? dn.NormalTexture : null,
                    NormalScale = donor is { } dns ? dns.NormalScale : p.NormalScale,
                    RoughnessMetallicTexture = donor is { } drm ? drm.RoughnessMetallicTexture : null,
                    RoughMetalPacking = donor is { } drmp ? drmp.RoughMetalPacking : 0,
                    EmissiveTexture = donor is { } de ? de.EmissiveTexture : null,
                    Transmission = p.Transmission,
                    Ior = p.Ior > 0f ? p.Ior : 1.5f,
                    TransmissionTexture = donor is { } dtr ? dtr.TransmissionTexture : null,
                    ForceOpaque = p.ForceOpaque,
                    AlphaCutoff = p.AlphaCutoff,
                    CullBackface = p.CullBackface,
                    DisableShadow = !p.CastShadow,
                    PartName = p.Name,
                    PartGroupName = p.GroupName,
                };
                ApplyNodeGraphToPart(device, ctx, p.NodeGraph, ref info, nodeResolutionOverride, evalTime, pinnedNodeResources);
                gpuParts[i] = info;
            }

            var unsortedParts = (ObjPartRenderInfo[])gpuParts.Clone();
            StablePartitionOpaqueFirst(gpuParts);

            ExtractPositionsAndNormals(parsed.Vertices, out var cpuPos, out var cpuNorm);
            return new CachedGpuModel(
                device.NativePointer,
                vb,
                ib,
                gpuParts,
                new List<ID3D11Texture2D>(),
                new List<ID3D11ShaderResourceView>(),
                parsed.BoundsMin,
                parsed.BoundsMax,
                parsed.ModelCenter,
                parsed.ModelScale,
                parsed.Indices.Length,
                gpuBytes,
                unsortedParts,
                partMatIndices,
                pinnedNodeResources)
            {
                CpuPositions = cpuPos,
                CpuNormals = cpuNorm,
                CpuVertices = parsed.Vertices,
                CpuIndices = parsed.Indices,
                BoundingSupportPoints = ComputeBoundingSupportPoints(parsed),
                HasRefBounds = parsed.HasRefBounds,
                RefBoundsMin = parsed.RefBoundsMin,
                RefBoundsMax = parsed.RefBoundsMax,
                HasTimeDependentMaterial = HasAnyTimeDependency(mesh),
                LastTimeKey = evalTime.HasValue ? ComputeCombinedTimeKey(mesh, evalTime.Value) : 0L
            };
        }
        catch (Exception ex)
        {
            ModelLoadHelper.Log($"編集用GPUモデル構築失敗: {ex.Message}");
            foreach (var pin in pinnedNodeResources) { try { pin.Dispose(); } catch { } }
            try { ib?.Dispose(); } catch { }
            try { vb?.Dispose(); } catch { }
            return null;
        }
    }

    public static bool RefreshTransientMaterials(
        ID3D11Device? device,
        ID3D11DeviceContext? ctx,
        CachedGpuModel? model,
        Viewport3D.Modeling.EditableMesh? mesh,
        CachedGpuModel? textureDonor,
        int? nodeResolutionOverride = null,
        Viewport3D.Shading.ShaderEvalTime? evalTime = null)
    {
        if (device == null || model == null || mesh == null || model.IsDisposed || model.DevicePtr != device.NativePointer)
            return false;

        int[]? slotIndices = model.PartMaterialIndices;
        var unsorted = model.UnsortedParts;
        int partCount = unsorted.Length;
        if (slotIndices == null || slotIndices.Length != partCount || model.Parts.Length != partCount)
            return false;

        bool canBorrow = textureDonor != null && !textureDonor.IsDisposed && textureDonor.DevicePtr == device.NativePointer;
        var baseDonor = model.BaseDonorParts;
        var nextUnsorted = new ObjPartRenderInfo[partCount];
        var newPins = new List<IDisposable>();

        try
        {
            for (int i = 0; i < partCount; i++)
            {
                int matIdx = slotIndices[i];
                if (matIdx < 0 || matIdx >= mesh.Materials.Count)
                {
                    foreach (var pin in newPins) { try { pin.Dispose(); } catch { } }
                    return false;
                }

                var mat = mesh.Materials[matIdx];
                ObjPartRenderInfo? donor = (canBorrow && mat.SourcePartIndex >= 0) ? textureDonor!.GetPartByOriginalIndex(mat.SourcePartIndex) : null;
                if (donor == null && baseDonor != null && i < baseDonor.Length)
                    donor = baseDonor[i];
                var prev = unsorted[i];

                var info = new ObjPartRenderInfo
                {
                    IndexOffset = prev.IndexOffset,
                    IndexCount = prev.IndexCount,
                    BaseColor = mat.BaseColor,
                    EmissiveColor = mat.EmissiveColor,
                    Metallic = Math.Clamp(mat.Metallic, 0f, 1f),
                    Roughness = Math.Clamp(mat.Roughness, 0.04f, 1f),
                    Texture = donor is { } dt ? dt.Texture : null,
                    NormalTexture = donor is { } dn ? dn.NormalTexture : null,
                    NormalScale = donor is { } dns ? dns.NormalScale : 1f,
                    RoughnessMetallicTexture = donor is { } drm ? drm.RoughnessMetallicTexture : null,
                    RoughMetalPacking = donor is { } drmp ? drmp.RoughMetalPacking : 0,
                    EmissiveTexture = donor is { } de ? de.EmissiveTexture : null,
                    Transmission = Math.Clamp(mat.Transmission, 0f, 1f),
                    Ior = mat.Ior > 0f ? mat.Ior : 1.5f,
                    TransmissionTexture = donor is { } dtr ? dtr.TransmissionTexture : null,
                    ForceOpaque = mat.ForceOpaque,
                    CullBackface = mat.CullBackface,
                    DisableShadow = !mat.CastShadow,
                    PartName = prev.PartName,
                    PartGroupName = prev.PartGroupName,
                };
                ApplyNodeGraphToPart(device, ctx, mat.NodeGraph, ref info, nodeResolutionOverride, evalTime, newPins);
                nextUnsorted[i] = info;
            }
        }
        catch
        {
            foreach (var pin in newPins) { try { pin.Dispose(); } catch { } }
            return false;
        }

        Array.Copy(nextUnsorted, unsorted, partCount);
        Array.Copy(unsorted, model.Parts, partCount);
        StablePartitionOpaqueFirst(model.Parts);
        model.ReplacePinnedNodeResources(newPins);
        model.HasTimeDependentMaterial = HasAnyTimeDependency(mesh);
        if (evalTime.HasValue)
            model.LastTimeKey = ComputeCombinedTimeKey(mesh, evalTime.Value);
        return true;
    }

    private static void CopyPartTexturesFromTemplate(ParsedModel target, ParsedModel? primaryTemplate)
    {
        Dictionary<string, ParsedModel?>? donorCache = null;

        for (int i = 0; i < target.Parts.Count; i++)
        {
            var dst = target.Parts[i];
            int srcIdx = dst.SourcePartIndex;
            if (srcIdx < 0) continue;

            ParsedModel? template = primaryTemplate;
            if (!string.IsNullOrWhiteSpace(dst.SourceTextureFilePath))
            {
                donorCache ??= new Dictionary<string, ParsedModel?>(StringComparer.OrdinalIgnoreCase);
                if (!donorCache.TryGetValue(dst.SourceTextureFilePath, out template))
                {
                    TryGetParsedModelOnly(dst.SourceTextureFilePath, out template);
                    donorCache[dst.SourceTextureFilePath] = template;
                }
            }

            if (template == null || srcIdx >= template.Parts.Count) continue;

            var src = template.Parts[srcIdx];
            dst.TexturePath = src.TexturePath;
            dst.EmbeddedTextureBytes = src.EmbeddedTextureBytes;
            dst.EmbeddedTextureKey = src.EmbeddedTextureKey;
            dst.EmbeddedTextureExt = src.EmbeddedTextureExt;
            dst.NormalTexturePath = src.NormalTexturePath;
            dst.EmbeddedNormalBytes = src.EmbeddedNormalBytes;
            dst.EmbeddedNormalKey = src.EmbeddedNormalKey;
            dst.EmbeddedNormalExt = src.EmbeddedNormalExt;
            dst.NormalScale = src.NormalScale;
            dst.RoughnessMetallicTexturePath = src.RoughnessMetallicTexturePath;
            dst.EmbeddedRoughMetalBytes = src.EmbeddedRoughMetalBytes;
            dst.EmbeddedRoughMetalKey = src.EmbeddedRoughMetalKey;
            dst.EmbeddedRoughMetalExt = src.EmbeddedRoughMetalExt;
            dst.RoughMetalPacking = src.RoughMetalPacking;
            dst.EmissiveTexturePath = src.EmissiveTexturePath;
            dst.EmbeddedEmissiveBytes = src.EmbeddedEmissiveBytes;
            dst.EmbeddedEmissiveKey = src.EmbeddedEmissiveKey;
            dst.EmbeddedEmissiveExt = src.EmbeddedEmissiveExt;
            dst.TransmissionTexturePath = src.TransmissionTexturePath;
            dst.EmbeddedTransmissionBytes = src.EmbeddedTransmissionBytes;
            dst.EmbeddedTransmissionKey = src.EmbeddedTransmissionKey;
            dst.EmbeddedTransmissionExt = src.EmbeddedTransmissionExt;
        }
    }

    public static void ClearForDevice(IntPtr devicePtr)
    {
        if (devicePtr == IntPtr.Zero) return;
        lock (s_lock)
        {
            for (int i = s_lru.Count - 1; i >= 0; i--)
            {
                if (s_lru[i].Key.DevicePtr == devicePtr)
                {
                    var m = s_lru[i].Model;
                    s_lru.RemoveAt(i);
                    m.Dispose();
                }
            }
            for (int i = s_embeddedLru.Count - 1; i >= 0; i--)
            {
                if (s_embeddedLru[i].Key.DevicePtr == devicePtr)
                {
                    var m = s_embeddedLru[i].Model;
                    s_embeddedLru.RemoveAt(i);
                    m.Dispose();
                }
            }
            for (int i = s_proceduralLru.Count - 1; i >= 0; i--)
            {
                if (s_proceduralLru[i].DevicePtr == devicePtr)
                {
                    var m = s_proceduralLru[i].Model;
                    s_proceduralLru.RemoveAt(i);
                    m.Dispose();
                }
            }
            for (int i = s_modifiedLru.Count - 1; i >= 0; i--)
            {
                if (s_modifiedLru[i].Key.DevicePtr == devicePtr)
                {
                    var m = s_modifiedLru[i].Model;
                    s_modifiedLru.RemoveAt(i);
                    m.Dispose();
                }
            }
        }
        Viewport3D.Shading.ShaderNodeTextureCache.ClearForDevice(devicePtr);
        Viewport3D.Shading.LayerTextureRegistry.ClearForDevice(devicePtr);
    }

    public static void ClearAll()
    {
        lock (s_lock)
        {
            for (int i = 0; i < s_lru.Count; i++)
            {
                s_lru[i].Model.Dispose();
            }
            s_lru.Clear();

            for (int i = 0; i < s_embeddedLru.Count; i++)
            {
                s_embeddedLru[i].Model.Dispose();
            }
            s_embeddedLru.Clear();

            for (int i = 0; i < s_proceduralLru.Count; i++)
            {
                s_proceduralLru[i].Model.Dispose();
            }
            s_proceduralLru.Clear();

            for (int i = 0; i < s_modifiedLru.Count; i++)
            {
                s_modifiedLru[i].Model.Dispose();
            }
            s_modifiedLru.Clear();
            s_parsedModelLru.Clear();
            s_fileStatCache.Clear();
        }
        Viewport3D.Shading.ShaderNodeTextureCache.ClearAll();
        Viewport3D.Shading.LayerTextureRegistry.ClearAll();
    }

    private static void EvictStaleEntriesLocked(ID3D11Device currentDevice)
    {
        IntPtr curPtr = currentDevice.NativePointer;
        bool curLost = false;
        try { curLost = currentDevice.DeviceRemovedReason.Failure; } catch { curLost = true; }

        for (int i = s_lru.Count - 1; i >= 0; i--)
        {
            if (curLost && s_lru[i].Key.DevicePtr == curPtr)
            {
                var m = s_lru[i].Model;
                s_lru.RemoveAt(i);
                m.Dispose();
            }
        }
        for (int i = s_embeddedLru.Count - 1; i >= 0; i--)
        {
            if (curLost && s_embeddedLru[i].Key.DevicePtr == curPtr)
            {
                var m = s_embeddedLru[i].Model;
                s_embeddedLru.RemoveAt(i);
                m.Dispose();
            }
        }
        for (int i = s_proceduralLru.Count - 1; i >= 0; i--)
        {
            if (curLost && s_proceduralLru[i].DevicePtr == curPtr)
            {
                var m = s_proceduralLru[i].Model;
                s_proceduralLru.RemoveAt(i);
                m.Dispose();
            }
        }
        for (int i = s_modifiedLru.Count - 1; i >= 0; i--)
        {
            if (curLost && s_modifiedLru[i].Key.DevicePtr == curPtr)
            {
                var m = s_modifiedLru[i].Model;
                s_modifiedLru.RemoveAt(i);
                m.Dispose();
            }
        }
    }

    private static unsafe void UploadVertexAndIndexBuffers(
        ID3D11Device device,
        ParsedModel model,
        out ID3D11Buffer vb,
        out ID3D11Buffer ib,
        out long gpuBytes)
    {
        var vbData = model.Vertices.Length > 0 ? model.Vertices : new ModelVertex[1];
        int vbSize = vbData.Length * Unsafe.SizeOf<ModelVertex>();
        var vDesc = new BufferDescription(vbSize, BindFlags.VertexBuffer, ResourceUsage.Immutable, CpuAccessFlags.None);
        fixed (ModelVertex* pVerts = vbData)
        {
            vb = device.CreateBuffer(vDesc, new SubresourceData((IntPtr)pVerts));
        }

        var ibData = model.Indices.Length > 0 ? model.Indices : new uint[3];
        int ibSize = ibData.Length * sizeof(uint);
        var iDesc = new BufferDescription(ibSize, BindFlags.IndexBuffer, ResourceUsage.Immutable, CpuAccessFlags.None);
        fixed (uint* pInds = ibData)
        {
            ib = device.CreateBuffer(iDesc, new SubresourceData((IntPtr)pInds));
        }

        gpuBytes = (long)vbSize + ibSize;
    }

    private static readonly Vector3[] s_supportDirs = BuildSupportDirections();

    private static Vector3[] BuildSupportDirections()
    {
        var dirs = new List<Vector3>(62);
        for (int ix = -1; ix <= 1; ix++)
        {
            for (int iy = -1; iy <= 1; iy++)
            {
                for (int iz = -1; iz <= 1; iz++)
                {
                    if (ix == 0 && iy == 0 && iz == 0) continue;
                    dirs.Add(Vector3.Normalize(new Vector3(ix, iy, iz)));
                }
            }
        }
        const int FibCount = 36;
        float goldenAngle = MathF.PI * (3f - MathF.Sqrt(5f));
        for (int i = 0; i < FibCount; i++)
        {
            float y = 1f - (2f * i + 1f) / FibCount;
            float r = MathF.Sqrt(MathF.Max(0f, 1f - y * y));
            float theta = goldenAngle * i;
            dirs.Add(Vector3.Normalize(new Vector3(MathF.Cos(theta) * r, y, MathF.Sin(theta) * r)));
        }
        return dirs.ToArray();
    }

    internal static Vector3[] ComputeBoundingSupportPoints(ParsedModel? model)
    {
        if (model == null || model.Vertices == null || model.Vertices.Length == 0)
            return Array.Empty<Vector3>();

        var verts = model.Vertices;
        if (verts.Length <= s_supportDirs.Length)
        {
            var unique = new List<Vector3>(verts.Length);
            var seen = new HashSet<Vector3>();
            for (int i = 0; i < verts.Length; i++)
            {
                var p = verts[i].Position;
                if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z) && seen.Add(p))
                    unique.Add(p);
            }
            return unique.ToArray();
        }

        int dirCount = s_supportDirs.Length;
        var bestIdx = new int[dirCount];
        var bestDot = new float[dirCount];
        for (int d = 0; d < dirCount; d++)
        {
            bestIdx[d] = -1;
            bestDot[d] = float.MinValue;
        }

        for (int i = 0; i < verts.Length; i++)
        {
            var p = verts[i].Position;
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z))
                continue;

            for (int d = 0; d < dirCount; d++)
            {
                float dot = Vector3.Dot(p, s_supportDirs[d]);
                if (dot > bestDot[d])
                {
                    bestDot[d] = dot;
                    bestIdx[d] = i;
                }
            }
        }

        var result = new List<Vector3>(dirCount);
        var usedIndices = new HashSet<int>();
        var usedPos = new HashSet<Vector3>();
        for (int d = 0; d < dirCount; d++)
        {
            int idx = bestIdx[d];
            if (idx >= 0 && usedIndices.Add(idx))
            {
                var p = verts[idx].Position;
                if (usedPos.Add(p))
                    result.Add(p);
            }
        }
        return result.ToArray();
    }

    internal static void ExtractPositionsAndNormals(
        ModelVertex[] vertices,
        out Vector3[] positions,
        out Vector3[] normals)
    {
        positions = new Vector3[vertices.Length];
        normals = new Vector3[vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            positions[i] = vertices[i].Position;
            normals[i] = vertices[i].Normal;
        }
    }

    internal static Vector3[] ComputeSmoothNormals(Vector3[] positions, Vector3[] normals)
    {
        int n = Math.Min(positions.Length, normals.Length);
        var result = new Vector3[n];
        if (n == 0) return result;

        var accum = new Dictionary<(long X, long Y, long Z), Vector3>(n);
        for (int i = 0; i < n; i++)
        {
            var p = positions[i];
            var key = (
                (long)MathF.Round(p.X * 10000f),
                (long)MathF.Round(p.Y * 10000f),
                (long)MathF.Round(p.Z * 10000f));
            var vNorm = normals[i];
            float lenSq = vNorm.LengthSquared();
            Vector3 unit = (lenSq > 1e-10f && float.IsFinite(lenSq))
                ? vNorm / MathF.Sqrt(lenSq)
                : Vector3.Zero;
            accum.TryGetValue(key, out var sum);
            accum[key] = sum + unit;
        }

        for (int i = 0; i < n; i++)
        {
            var p = positions[i];
            var key = (
                (long)MathF.Round(p.X * 10000f),
                (long)MathF.Round(p.Y * 10000f),
                (long)MathF.Round(p.Z * 10000f));
            Vector3 sum = accum.TryGetValue(key, out var s) ? s : normals[i];
            float lenSq = sum.LengthSquared();
            if (lenSq > 1e-10f && float.IsFinite(lenSq))
            {
                result[i] = sum / MathF.Sqrt(lenSq);
            }
            else
            {
                float fallbackSq = normals[i].LengthSquared();
                result[i] = (fallbackSq > 1e-10f && float.IsFinite(fallbackSq))
                    ? normals[i] / MathF.Sqrt(fallbackSq)
                    : Vector3.UnitY;
            }
        }
        return result;
    }

    internal static unsafe ID3D11Buffer? CreateSmoothNormalBufferFromCpu(
        ID3D11Device device,
        Vector3[]? positions,
        Vector3[]? normals)
    {
        if (device == null || positions == null || normals == null || positions.Length == 0 || positions.Length != normals.Length)
            return null;
        var smooth = ComputeSmoothNormals(positions, normals);
        int byteSize = smooth.Length * Unsafe.SizeOf<Vector3>();
        var desc = new BufferDescription(byteSize, BindFlags.VertexBuffer, ResourceUsage.Immutable, CpuAccessFlags.None);
        fixed (Vector3* p = smooth)
        {
            return device.CreateBuffer(desc, new SubresourceData((IntPtr)p));
        }
    }

    internal static unsafe ID3D11Buffer? CreateSmoothNormalBufferFromGpuVb(
        ID3D11Device device,
        ID3D11DeviceContext ctx,
        ID3D11Buffer? vb)
    {
        if (device == null || ctx == null || vb == null || vb.NativePointer == IntPtr.Zero)
            return null;
        try
        {
            var desc = vb.Description;
            int vertStride = Unsafe.SizeOf<ModelVertex>();
            if (desc.ByteWidth < vertStride) return null;
            int vertCount = desc.ByteWidth / vertStride;

            using var staging = device.CreateBuffer(new BufferDescription(
                desc.ByteWidth, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
            ctx.CopyResource(staging, vb);
            ctx.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mapped);
            var positions = new Vector3[vertCount];
            var normals = new Vector3[vertCount];
            try
            {
                byte* basePtr = (byte*)mapped.DataPointer.ToPointer();
                for (int i = 0; i < vertCount; i++)
                {
                    var mv = Unsafe.ReadUnaligned<ModelVertex>(basePtr + i * vertStride);
                    positions[i] = mv.Position;
                    normals[i] = mv.Normal;
                }
            }
            finally
            {
                ctx.Unmap(staging, 0);
            }
            return CreateSmoothNormalBufferFromCpu(device, positions, normals);
        }
        catch
        {
            return null;
        }
    }

    private static CachedGpuModel? UploadToGpu(
        ID3D11Device device,
        ID3D11DeviceContext ctx,
        ParsedModel model,
        int maxTextureSize,
        Viewport3D.Shading.ShaderEvalTime? evalTime = null)
    {
        ID3D11Buffer? vb = null;
        ID3D11Buffer? ib = null;
        var ownedTextures = new List<ID3D11Texture2D>();
        var ownedSrvs = new List<ID3D11ShaderResourceView>();
        var pinnedNodeResources = new List<IDisposable>();
        var srvDedup = new Dictionary<string, ID3D11ShaderResourceView?>(StringComparer.OrdinalIgnoreCase);

        try
        {
            UploadVertexAndIndexBuffers(device, model, out vb, out ib, out long gpuBytes);

            int partCount = model.Parts.Count;
            var gpuParts = new ObjPartRenderInfo[partCount];
            var baseDonorParts = new ObjPartRenderInfo[partCount];
            var partMatIndices = new int[partCount];

            ID3D11ShaderResourceView? LoadOrDedupTex(
                string? filePath,
                ref byte[]? embBytes,
                string? embKey,
                string? embExt)
            {
                ID3D11ShaderResourceView? srvOut = null;
                if (!string.IsNullOrEmpty(filePath))
                {
                    string texKey = "file:" + filePath;
                    if (!srvDedup.TryGetValue(texKey, out srvOut))
                    {
                        var loaded = ModelTextureLoader.LoadFromFile(device, ctx, filePath, maxTextureSize);
                        if (loaded is { } texRes)
                        {
                            ownedTextures.Add(texRes.Texture);
                            ownedSrvs.Add(texRes.Srv);
                            gpuBytes += texRes.EstimatedBytes;
                            srvOut = texRes.Srv;
                        }
                        srvDedup[texKey] = srvOut!;
                    }
                }
                else if (embBytes != null && !string.IsNullOrEmpty(embKey))
                {
                    if (!srvDedup.TryGetValue(embKey, out srvOut))
                    {
                        var loaded = ModelTextureLoader.LoadFromBytes(
                            device, ctx, embBytes, embExt, maxTextureSize);
                        if (loaded is { } texRes)
                        {
                            ownedTextures.Add(texRes.Texture);
                            ownedSrvs.Add(texRes.Srv);
                            gpuBytes += texRes.EstimatedBytes;
                            srvOut = texRes.Srv;
                        }
                        srvDedup[embKey] = srvOut!;
                    }
                    embBytes = null;
                }
                return srvOut;
            }

            for (int i = 0; i < partCount; i++)
            {
                var p = model.Parts[i];
                partMatIndices[i] = p.MaterialSlotIndex >= 0 ? p.MaterialSlotIndex : i;
                var srv = LoadOrDedupTex(p.TexturePath, ref p.EmbeddedTextureBytes, p.EmbeddedTextureKey, p.EmbeddedTextureExt);
                var normSrv = LoadOrDedupTex(p.NormalTexturePath, ref p.EmbeddedNormalBytes, p.EmbeddedNormalKey, p.EmbeddedNormalExt);
                var rmSrv = LoadOrDedupTex(p.RoughnessMetallicTexturePath, ref p.EmbeddedRoughMetalBytes, p.EmbeddedRoughMetalKey, p.EmbeddedRoughMetalExt);
                var emSrv = LoadOrDedupTex(p.EmissiveTexturePath, ref p.EmbeddedEmissiveBytes, p.EmbeddedEmissiveKey, p.EmbeddedEmissiveExt);
                var trSrv = LoadOrDedupTex(p.TransmissionTexturePath, ref p.EmbeddedTransmissionBytes, p.EmbeddedTransmissionKey, p.EmbeddedTransmissionExt);

                var info = new ObjPartRenderInfo
                {
                    IndexOffset = p.IndexOffset,
                    IndexCount = p.IndexCount,
                    BaseColor = p.BaseColor,
                    EmissiveColor = p.EmissiveColor,
                    Metallic = p.Metallic,
                    Roughness = p.Roughness,
                    Texture = srv,
                    NormalTexture = normSrv,
                    NormalScale = p.NormalScale,
                    RoughnessMetallicTexture = rmSrv,
                    RoughMetalPacking = rmSrv != null ? p.RoughMetalPacking : 0,
                    EmissiveTexture = emSrv,
                    Transmission = p.Transmission,
                    Ior = p.Ior > 0f ? p.Ior : 1.5f,
                    TransmissionTexture = trSrv,
                    ForceOpaque = p.ForceOpaque,
                    AlphaCutoff = p.AlphaCutoff,
                    CullBackface = p.CullBackface,
                    DisableShadow = !p.CastShadow,
                    PartName = p.Name,
                    PartGroupName = p.GroupName,
                };
                baseDonorParts[i] = info;
                ApplyNodeGraphToPart(device, ctx, p, ref info, null, evalTime, pinnedNodeResources);
                gpuParts[i] = info;
            }

            var unsortedParts = (ObjPartRenderInfo[])gpuParts.Clone();
            // 不透明パーツを先頭に安定ソート（Standard / OIT 半透明パス高速化）
            StablePartitionOpaqueFirst(gpuParts);

            return new CachedGpuModel(
                device.NativePointer,
                vb,
                ib,
                gpuParts,
                ownedTextures,
                ownedSrvs,
                model.BoundsMin,
                model.BoundsMax,
                model.ModelCenter,
                model.ModelScale,
                model.Indices.Length,
                gpuBytes,
                unsortedParts,
                partMatIndices,
                pinnedNodeResources,
                baseDonorParts)
            {
                BoundingSupportPoints = ComputeBoundingSupportPoints(model),
                HasRefBounds = true,
                RefBoundsMin = model.BoundsMin,
                RefBoundsMax = model.BoundsMax,
                CpuVertices = model.Vertices,
                CpuIndices = model.Indices,
                ShapeKeys = model.ShapeKeys,
                Skeleton = model.Skeleton,
            };
        }
        catch (Exception ex)
        {
            ModelLoadHelper.Log($"GPUリソース生成失敗: {ex.Message}");
            foreach (var pin in pinnedNodeResources) { try { pin.Dispose(); } catch { } }
            foreach (var srv in ownedSrvs) { try { srv.Dispose(); } catch { } }
            foreach (var tex in ownedTextures) { try { tex.Dispose(); } catch { } }
            try { ib?.Dispose(); } catch { }
            try { vb?.Dispose(); } catch { }
            return null;
        }
    }

    private static void ApplyNodeGraphToPart(
        ID3D11Device device,
        ID3D11DeviceContext? ctx,
        ParsedModelPart p,
        ref ObjPartRenderInfo info,
        int? resolutionOverride = null,
        Viewport3D.Shading.ShaderEvalTime? evalTime = null,
        List<IDisposable>? pinCollector = null)
        => ApplyNodeGraphToPart(device, ctx, p.NodeGraph, ref info, resolutionOverride, evalTime, pinCollector);

    private static void ApplyNodeGraphToPart(
        ID3D11Device device,
        ID3D11DeviceContext? ctx,
        Viewport3D.Shading.MaterialNodeGraph? nodeGraph,
        ref ObjPartRenderInfo info,
        int? resolutionOverride = null,
        Viewport3D.Shading.ShaderEvalTime? evalTime = null,
        List<IDisposable>? pinCollector = null)
    {
        if (nodeGraph == null || ctx == null) return;
        var baked = Viewport3D.Shading.ShaderNodeTextureCache.GetOrBakePinnedAtTime(
            device, ctx, nodeGraph, resolutionOverride, evalTime ?? Viewport3D.Shading.ShaderEvalTime.Default, out var pinLease);
        if (baked == null)
        {
            pinLease?.Dispose();
            return;
        }
        if (pinLease != null)
        {
            if (pinCollector != null)
                pinCollector.Add(pinLease);
            else
                pinLease.Dispose();
        }

        info.BaseColor = baked.BaseColor;
        info.Metallic = baked.Metallic;
        info.Roughness = baked.Roughness;
        info.Transmission = baked.Transmission;
        info.Ior = baked.Ior > 0f ? baked.Ior : 1.5f;
        info.EmissiveColor = baked.EmissiveColor;
        info.ForceOpaque = baked.ForceOpaque;

        info.CoatWeight = baked.CoatWeight;
        info.CoatRoughness = baked.CoatRoughness;
        info.CoatIor = baked.CoatIor;
        info.DiffuseRoughness = baked.DiffuseRoughness;
        info.ThinFilmThickness = baked.ThinFilmThickness;
        info.ThinFilmIor = baked.ThinFilmIor;
        info.Anisotropic = baked.Anisotropic;
        info.AnisotropicRotation = baked.AnisotropicRotation;
        info.SubsurfaceWeight = baked.SubsurfaceWeight;
        info.SubsurfaceScale = baked.SubsurfaceScale;
        info.SubsurfaceColor = baked.SubsurfaceColor;
        info.SheenWeight = baked.SheenWeight;
        info.SheenRoughness = baked.SheenRoughness;
        info.SheenTint = baked.SheenTint;
        info.IsDiffuseOnly = baked.IsDiffuseOnly;

        info.ShaderLutTexture = baked.ShaderLutSrv;
        info.ShaderLutMode = baked.ShaderLutMode;
        info.ShaderLutParamA = baked.ShaderLutParamA;
        info.ShaderLutParamB = baked.ShaderLutParamB;
        info.ShaderLutEmissiveMax = baked.ShaderLutEmissiveMax;

        info.WireframeMode = baked.WireframeMode;
        info.WireframeSize = baked.WireframeSize;
        info.WireframePixelSize = baked.WireframePixelSize;
        info.WireframeBaseColor = baked.WireframeBaseColor;
        info.WireframeEmissiveColor = baked.WireframeEmissiveColor;

        info.LayerTextureAlbedoLayerPlusOne = baked.LayerTextureAlbedoLayerPlusOne;
        info.LayerTextureEmissiveLayerPlusOne = baked.LayerTextureEmissiveLayerPlusOne;
        info.LayerUvTransform = baked.LayerUvTransform;
        info.LayerUvRotationRad = baked.LayerUvRotationRad;
        info.LayerFlipV = baked.LayerFlipV;

        if (baked.LayerTextureAlbedoLayerPlusOne > 0)
            info.Texture = null;
        else if (baked.AlbedoSrv != null)
            info.Texture = baked.AlbedoSrv;

        if (baked.NormalSrv != null)
        {
            info.NormalTexture = baked.NormalSrv;
            info.NormalScale = baked.NormalScale;
        }
        if (baked.OrmSrv != null)
        {
            info.RoughnessMetallicTexture = baked.OrmSrv;
            info.RoughMetalPacking = 1;
        }
        if (baked.EmissiveSrv != null) info.EmissiveTexture = baked.EmissiveSrv;
        if (baked.TransmissionSrv != null) info.TransmissionTexture = baked.TransmissionSrv;
    }

    private static void StablePartitionOpaqueFirst(ObjPartRenderInfo[] parts)
    {
        if (parts.Length <= 1) return;

        var opaque = new List<ObjPartRenderInfo>(parts.Length);
        var trans = new List<ObjPartRenderInfo>(parts.Length);

        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].IsOpaque) opaque.Add(parts[i]);
            else trans.Add(parts[i]);
        }

        if (opaque.Count == 0 || trans.Count == 0) return;

        opaque.CopyTo(parts, 0);
        trans.CopyTo(parts, opaque.Count);
    }
}
