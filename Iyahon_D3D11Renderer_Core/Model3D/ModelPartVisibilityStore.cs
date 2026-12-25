using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D;

/// <summary>
/// 3Dモデル内サブパーツの非破壊ローカルトランスフォーム (モデルローカル空間基準)。
/// </summary>
internal struct PartTransformData
{
    public Vector3 Position;
    public Vector3 RotationDeg;
    public Vector3 Scale;

    public static PartTransformData Identity => new()
    {
        Position = Vector3.Zero,
        RotationDeg = Vector3.Zero,
        Scale = Vector3.One,
    };

    public readonly bool IsIdentity =>
        Position.LengthSquared() < 1e-10f &&
        RotationDeg.LengthSquared() < 1e-8f &&
        MathF.Abs(Scale.X - 1f) < 1e-5f &&
        MathF.Abs(Scale.Y - 1f) < 1e-5f &&
        MathF.Abs(Scale.Z - 1f) < 1e-5f;

    public readonly float[] ToArray9() => new[]
    {
        Position.X, Position.Y, Position.Z,
        RotationDeg.X, RotationDeg.Y, RotationDeg.Z,
        Scale.X, Scale.Y, Scale.Z,
    };

    public static PartTransformData FromArray9(float[]? arr)
    {
        if (arr == null || arr.Length < 9) return Identity;
        return new PartTransformData
        {
            Position = new Vector3(Sanitize(arr[0]), Sanitize(arr[1]), Sanitize(arr[2])),
            RotationDeg = new Vector3(Sanitize(arr[3]), Sanitize(arr[4]), Sanitize(arr[5])),
            Scale = new Vector3(SanitizeScale(arr[6]), SanitizeScale(arr[7]), SanitizeScale(arr[8])),
        };
    }

    private static float Sanitize(float v) => float.IsFinite(v) ? v : 0f;
    private static float SanitizeScale(float v) => float.IsFinite(v) ? (MathF.Abs(v) < 1e-4f ? (v < 0f ? -1e-4f : 1e-4f) : v) : 1f;
}

/// <summary>
/// 3Dモデル内のサブパーツ (GLBノード / FBXモデル / OBJグループ / カスタムパーツ) ごとの
/// 表示状態・ユーザーリネーム名・非破壊ローカルトランスフォームを保持する軽量ストア。
/// 元メッシュを EmbeddedMeshData にコピーせず、非破壊・超軽量に .ymmp へ保存できる。
/// </summary>
internal sealed class ModelPartVisibilityStore
{
    public const string MagicPrefix = "IPRT1:";
    private const int MaxBoundsCacheEntries = 256;

    private static readonly object s_boundsLock = new();
    private static readonly Dictionary<(long GeomId, ulong DeformSig, string PartKey), (Vector3 Min, Vector3 Max)> s_boundsCache = new();
    private static readonly Queue<(long GeomId, ulong DeformSig, string PartKey)> s_boundsOrder = new();

    public HashSet<string> HiddenParts { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> RenamedParts { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, PartTransformData> PartTransforms { get; } = new(StringComparer.Ordinal);

    public bool IsEmpty => HiddenParts.Count == 0 && RenamedParts.Count == 0 && PartTransforms.Count == 0;

    public static string ResolvePartKey(string? groupName, string? partName, int fallbackIndex)
    {
        if (!string.IsNullOrWhiteSpace(groupName))
            return groupName.Trim();
        if (!string.IsNullOrWhiteSpace(partName))
            return partName.Trim();
        return $"Part_{fallbackIndex}";
    }

    public bool IsHidden(string partKey)
        => !string.IsNullOrEmpty(partKey) && HiddenParts.Contains(partKey);

    public void SetHidden(string partKey, bool hidden)
    {
        if (string.IsNullOrEmpty(partKey)) return;
        if (hidden) HiddenParts.Add(partKey);
        else HiddenParts.Remove(partKey);
    }

    public string GetDisplayName(string partKey)
    {
        if (!string.IsNullOrEmpty(partKey) &&
            RenamedParts.TryGetValue(partKey, out var custom) &&
            !string.IsNullOrWhiteSpace(custom))
        {
            return custom;
        }
        return partKey;
    }

    public void Rename(string partKey, string? newName)
    {
        if (string.IsNullOrEmpty(partKey)) return;
        string trimmed = (newName ?? string.Empty).Trim();
        if (trimmed.Length == 0 || string.Equals(trimmed, partKey, StringComparison.Ordinal))
            RenamedParts.Remove(partKey);
        else
            RenamedParts[partKey] = trimmed;
    }

    public PartTransformData GetTransform(string partKey)
    {
        if (!string.IsNullOrEmpty(partKey) && PartTransforms.TryGetValue(partKey, out var tf))
            return tf;
        return PartTransformData.Identity;
    }

    public void SetTransform(string partKey, in PartTransformData tf)
    {
        if (string.IsNullOrEmpty(partKey)) return;
        if (tf.IsIdentity)
            PartTransforms.Remove(partKey);
        else
            PartTransforms[partKey] = tf;
    }

    public void ResetTransform(string partKey)
    {
        if (string.IsNullOrEmpty(partKey)) return;
        PartTransforms.Remove(partKey);
    }

    public static Matrix4x4 ComputePartLocalMatrix(in PartTransformData tf, in Vector3 pivotLocal)
    {
        const float Deg2Rad = MathF.PI / 180f;
        return Matrix4x4.CreateTranslation(-pivotLocal)
             * Matrix4x4.CreateScale(tf.Scale)
             * Matrix4x4.CreateRotationX(tf.RotationDeg.X * Deg2Rad)
             * Matrix4x4.CreateRotationY(tf.RotationDeg.Y * Deg2Rad)
             * Matrix4x4.CreateRotationZ(tf.RotationDeg.Z * Deg2Rad)
             * Matrix4x4.CreateTranslation(pivotLocal + tf.Position);
    }

    public static bool TryGetPartLocalBounds(ObjModelData data, string partKey, out Vector3 min, out Vector3 max)
    {
        min = data.BoundsMin;
        max = data.BoundsMax;
        if (data.Parts.Length == 0 || string.IsNullOrWhiteSpace(partKey))
            return false;

        var verts = data.GetResolvedCpuVertices();
        var indices = data.CpuIndices;
        if (verts == null || indices == null || verts.Length == 0 || indices.Length == 0)
            return false;

        var cacheKey = (data.GeometryUniqueId, data.DeformSignature, partKey);
        if (data.GeometryUniqueId != 0)
        {
            lock (s_boundsLock)
            {
                if (s_boundsCache.TryGetValue(cacheKey, out var cached))
                {
                    min = cached.Min;
                    max = cached.Max;
                    return true;
                }
            }
        }

        Vector3 bMin = new(float.MaxValue);
        Vector3 bMax = new(float.MinValue);
        bool found = false;
        for (int i = 0; i < data.Parts.Length; i++)
        {
            ref readonly var p = ref data.Parts[i];
            if (p.IndexCount < 3) continue;
            string pk = ResolvePartKey(p.PartGroupName, p.PartName, i);
            if (!string.Equals(pk, partKey, StringComparison.Ordinal))
                continue;

            int start = Math.Max(0, p.IndexOffset);
            int end = Math.Min(indices.Length, p.IndexOffset + p.IndexCount);
            for (int k = start; k < end; k++)
            {
                uint vi = indices[k];
                if (vi >= (uint)verts.Length) continue;
                Vector3 pos = verts[vi].Position;
                if (!float.IsFinite(pos.X) || !float.IsFinite(pos.Y) || !float.IsFinite(pos.Z)) continue;
                bMin = Vector3.Min(bMin, pos);
                bMax = Vector3.Max(bMax, pos);
                found = true;
            }
        }

        if (!found)
            return false;

        min = bMin;
        max = bMax;
        if (data.GeometryUniqueId != 0)
        {
            lock (s_boundsLock)
            {
                if (!s_boundsCache.ContainsKey(cacheKey))
                {
                    s_boundsCache[cacheKey] = (bMin, bMax);
                    s_boundsOrder.Enqueue(cacheKey);
                    while (s_boundsOrder.Count > MaxBoundsCacheEntries)
                    {
                        var evict = s_boundsOrder.Dequeue();
                        s_boundsCache.Remove(evict);
                    }
                }
            }
        }
        return true;
    }

    public ModelPartVisibilityStore Clone()
    {
        var copy = new ModelPartVisibilityStore();
        foreach (var h in HiddenParts) copy.HiddenParts.Add(h);
        foreach (var kv in RenamedParts) copy.RenamedParts[kv.Key] = kv.Value;
        foreach (var kv in PartTransforms) copy.PartTransforms[kv.Key] = kv.Value;
        return copy;
    }

    private sealed class Dto
    {
        public string[]? h { get; set; }
        public Dictionary<string, string>? r { get; set; }
        public Dictionary<string, float[]>? t { get; set; }
    }

    public string Serialize()
    {
        if (IsEmpty) return string.Empty;
        Dictionary<string, float[]>? tfDict = null;
        if (PartTransforms.Count > 0)
        {
            tfDict = new Dictionary<string, float[]>(PartTransforms.Count, StringComparer.Ordinal);
            foreach (var kv in PartTransforms)
            {
                if (!kv.Value.IsIdentity)
                    tfDict[kv.Key] = kv.Value.ToArray9();
            }
            if (tfDict.Count == 0) tfDict = null;
        }
        if (HiddenParts.Count == 0 && RenamedParts.Count == 0 && tfDict == null)
            return string.Empty;

        var dto = new Dto
        {
            h = HiddenParts.Count > 0 ? new List<string>(HiddenParts).ToArray() : null,
            r = RenamedParts.Count > 0 ? new Dictionary<string, string>(RenamedParts, StringComparer.Ordinal) : null,
            t = tfDict,
        };
        return MagicPrefix + JsonSerializer.Serialize(dto);
    }

    public static bool TryDeserialize(string? data, out ModelPartVisibilityStore store)
    {
        store = new ModelPartVisibilityStore();
        if (string.IsNullOrWhiteSpace(data))
            return false;

        string json = data.StartsWith(MagicPrefix, StringComparison.Ordinal)
            ? data.Substring(MagicPrefix.Length)
            : data;
        try
        {
            var dto = JsonSerializer.Deserialize<Dto>(json);
            if (dto == null) return false;
            if (dto.h != null)
            {
                for (int i = 0; i < dto.h.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(dto.h[i]))
                        store.HiddenParts.Add(dto.h[i]);
                }
            }
            if (dto.r != null)
            {
                foreach (var kv in dto.r)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                        store.RenamedParts[kv.Key] = kv.Value;
                }
            }
            if (dto.t != null)
            {
                foreach (var kv in dto.t)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null) continue;
                    var tf = PartTransformData.FromArray9(kv.Value);
                    if (!tf.IsIdentity)
                        store.PartTransforms[kv.Key] = tf;
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static ObjModelData ApplyToModelData(ObjModelData data, string? partVisibilityData)
    {
        if (string.IsNullOrWhiteSpace(partVisibilityData) || data.Parts.Length == 0)
            return data;

        if (!TryDeserialize(partVisibilityData, out var store) ||
            (store.HiddenParts.Count == 0 && store.PartTransforms.Count == 0))
            return data;

        bool anyChange = false;
        for (int i = 0; i < data.Parts.Length; i++)
        {
            string key = ResolvePartKey(data.Parts[i].PartGroupName, data.Parts[i].PartName, i);
            if (store.HiddenParts.Contains(key) ||
                (store.PartTransforms.TryGetValue(key, out var tfCheck) && !tfCheck.IsIdentity))
            {
                anyChange = true;
                break;
            }
        }
        if (!anyChange)
            return data;

        var filteredParts = new ObjPartRenderInfo[data.Parts.Length];
        Dictionary<string, Matrix4x4>? matCache = store.PartTransforms.Count > 0
            ? new Dictionary<string, Matrix4x4>(StringComparer.Ordinal)
            : null;
        ulong sig = 14695981039346656037UL;
        for (int i = 0; i < data.Parts.Length; i++)
        {
            var p = data.Parts[i];
            string key = ResolvePartKey(p.PartGroupName, p.PartName, i);
            if (store.HiddenParts.Contains(key))
            {
                p.IndexCount = 0;
                p.IndexOffset = 0;
                p.HasPartTransform = false;
                p.PartLocalTransform = Matrix4x4.Identity;
                sig = (sig ^ 0UL) * 1099511628211UL;
            }
            else
            {
                sig = (sig ^ 1UL) * 1099511628211UL;
                sig = (sig ^ (ulong)p.IndexOffset) * 1099511628211UL;
                sig = (sig ^ (ulong)p.IndexCount) * 1099511628211UL;

                if (matCache != null && store.PartTransforms.TryGetValue(key, out var tf) && !tf.IsIdentity)
                {
                    if (!matCache.TryGetValue(key, out var localMat))
                    {
                        Vector3 pivot = TryGetPartLocalBounds(data, key, out var bMin, out var bMax)
                            ? 0.5f * (bMin + bMax)
                            : Vector3.Zero;
                        localMat = ComputePartLocalMatrix(in tf, in pivot);
                        matCache[key] = localMat;
                    }
                    p.HasPartTransform = true;
                    p.PartLocalTransform = localMat;
                    sig = (sig ^ 2UL) * 1099511628211UL;
                    sig = (sig ^ (uint)BitConverter.SingleToInt32Bits(tf.Position.X)) * 1099511628211UL;
                    sig = (sig ^ (uint)BitConverter.SingleToInt32Bits(tf.Position.Y)) * 1099511628211UL;
                    sig = (sig ^ (uint)BitConverter.SingleToInt32Bits(tf.Position.Z)) * 1099511628211UL;
                    sig = (sig ^ (uint)BitConverter.SingleToInt32Bits(tf.RotationDeg.X)) * 1099511628211UL;
                    sig = (sig ^ (uint)BitConverter.SingleToInt32Bits(tf.RotationDeg.Y)) * 1099511628211UL;
                    sig = (sig ^ (uint)BitConverter.SingleToInt32Bits(tf.RotationDeg.Z)) * 1099511628211UL;
                    sig = (sig ^ (uint)BitConverter.SingleToInt32Bits(tf.Scale.X)) * 1099511628211UL;
                    sig = (sig ^ (uint)BitConverter.SingleToInt32Bits(tf.Scale.Y)) * 1099511628211UL;
                    sig = (sig ^ (uint)BitConverter.SingleToInt32Bits(tf.Scale.Z)) * 1099511628211UL;
                }
            }
            filteredParts[i] = p;
        }

        return new ObjModelData
        {
            VertexBuffer = data.VertexBuffer,
            IndexBuffer = data.IndexBuffer,
            Parts = filteredParts,
            BoundsMin = data.BoundsMin,
            BoundsMax = data.BoundsMax,
            BoundingSupportPoints = data.BoundingSupportPoints,
            HasRefBounds = data.HasRefBounds,
            RefBoundsMin = data.RefBoundsMin,
            RefBoundsMax = data.RefBoundsMax,
            ModelCenter = data.ModelCenter,
            ModelScale = data.ModelScale,
            IndexCount = data.IndexCount,
            CpuVertices = data.CpuVertices,
            CpuIndices = data.CpuIndices,
            ResolveCpuVertices = data.ResolveCpuVertices,
            NormalizeSize = data.NormalizeSize,
            GroundToOrigin = data.GroundToOrigin,
            UnitScale = data.UnitScale,
            LocalScale = data.LocalScale,
            LocalRotationDeg = data.LocalRotationDeg,
            TintColor = data.TintColor,
            OverrideMaterial = data.OverrideMaterial,
            OverrideMetallic = data.OverrideMetallic,
            OverrideRoughness = data.OverrideRoughness,
            EmissiveMultiplier = data.EmissiveMultiplier,
            CullBackface = data.CullBackface,
            SmoothNormalBuffer = data.SmoothNormalBuffer,
            ProceduralCacheKey = data.ProceduralCacheKey,
            ProceduralMeshFactory = data.ProceduralMeshFactory,
            ModifierStackData = data.ModifierStackData,
            EmbeddedMeshData = data.EmbeddedMeshData,
            Noise3D = data.Noise3D,
            DeformSignature = data.DeformSignature,
            PartMaskSignature = sig,
            GeometryUniqueId = data.GeometryUniqueId,
        };
    }
}
