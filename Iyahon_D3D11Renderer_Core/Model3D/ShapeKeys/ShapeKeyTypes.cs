using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.ShapeKeys;

internal enum ShapeKeyCategory
{
    Other = 0,
    LipSync = 1,
    Eye = 2,
    Brow = 3,
    Expression = 4,
    Custom = 5,
}

internal sealed class ShapeKeyData
{
    private sealed record AffectedTrianglesCache(uint[] IndicesRef, int VertexCount, int[] TriOffsets);

    public string Name = string.Empty;
    public ShapeKeyCategory Category;
    public bool IsCustom;
    public int SourceVertexCount;
    public int[] VertexIndices = Array.Empty<int>();
    public Vector3[] PositionDeltas = Array.Empty<Vector3>();
    public Vector3[]? NormalDeltas;

    private volatile AffectedTrianglesCache? _affectedTrisCache;

    public bool HasDeltas => VertexIndices.Length > 0 && PositionDeltas.Length == VertexIndices.Length;

    internal int[] GetOrBuildAffectedTriangles(uint[] indices, int vCount)
    {
        var cached = _affectedTrisCache;
        if (cached != null && ReferenceEquals(cached.IndicesRef, indices) && cached.VertexCount == vCount)
            return cached.TriOffsets;

        var touched = new bool[vCount];
        for (int i = 0; i < VertexIndices.Length; i++)
        {
            int vi = VertexIndices[i];
            if ((uint)vi < (uint)vCount)
                touched[vi] = true;
        }

        var tris = new List<int>(Math.Min(VertexIndices.Length * 4, indices.Length / 3));
        int triCount = indices.Length / 3;
        for (int t = 0; t < triCount; t++)
        {
            int off = t * 3;
            uint i0 = indices[off];
            uint i1 = indices[off + 1];
            uint i2 = indices[off + 2];
            if (i0 >= (uint)vCount || i1 >= (uint)vCount || i2 >= (uint)vCount)
                continue;
            if (touched[i0] || touched[i1] || touched[i2])
                tris.Add(off);
        }

        var arr = tris.ToArray();
        _affectedTrisCache = new AffectedTrianglesCache(indices, vCount, arr);
        return arr;
    }

    public static ShapeKeyCategory Classify(string name, int pmxPanel = -1, bool isCustom = false)
    {
        if (isCustom) return ShapeKeyCategory.Custom;
        if (pmxPanel == 1) return ShapeKeyCategory.Brow;
        if (pmxPanel == 2) return ShapeKeyCategory.Eye;
        if (pmxPanel == 3) return ShapeKeyCategory.LipSync;

        if (string.IsNullOrWhiteSpace(name)) return ShapeKeyCategory.Other;
        string s = name.Trim();
        string lower = s.ToLowerInvariant();

        // LipSync / Mouth
        if (s is "あ" or "い" or "う" or "え" or "お" or "ワ" or "ω" or "▲" or "∧" or "口" ||
            s.Contains("口", StringComparison.Ordinal) ||
            lower.StartsWith("vrc.v_", StringComparison.Ordinal) ||
            lower is "aa" or "ih" or "ou" or "ee" or "oh" or "a" or "i" or "u" or "e" or "o" ||
            lower.Contains("mouth", StringComparison.Ordinal) ||
            lower.Contains("jawopen", StringComparison.Ordinal) ||
            lower.Contains("lipsync", StringComparison.Ordinal) ||
            lower.Contains("viseme", StringComparison.Ordinal))
            return ShapeKeyCategory.LipSync;

        // Eye / Blink / Wink
        if (s.Contains("まばたき", StringComparison.Ordinal) ||
            s.Contains("瞬き", StringComparison.Ordinal) ||
            s.Contains("ウィンク", StringComparison.Ordinal) ||
            s.Contains("ウインク", StringComparison.Ordinal) ||
            s.Contains("瞳", StringComparison.Ordinal) ||
            s.Contains("目", StringComparison.Ordinal) ||
            s.Contains("じと", StringComparison.Ordinal) ||
            s.Contains("ジト", StringComparison.Ordinal) ||
            s.Contains("なごみ", StringComparison.Ordinal) ||
            s.Contains("はぅ", StringComparison.Ordinal) ||
            lower.Contains("blink", StringComparison.Ordinal) ||
            lower.Contains("wink", StringComparison.Ordinal) ||
            lower.Contains("eye", StringComparison.Ordinal) ||
            lower.Contains("pupil", StringComparison.Ordinal) ||
            lower.Contains("iris", StringComparison.Ordinal))
            return ShapeKeyCategory.Eye;

        // Brow
        if (s.Contains("眉", StringComparison.Ordinal) ||
            s.Contains("まゆ", StringComparison.Ordinal) ||
            lower.Contains("brow", StringComparison.Ordinal) ||
            lower.Contains("eyebrow", StringComparison.Ordinal))
            return ShapeKeyCategory.Brow;

        // Expression / Emotion
        if (s.Contains("笑", StringComparison.Ordinal) ||
            s.Contains("怒", StringComparison.Ordinal) ||
            s.Contains("悲", StringComparison.Ordinal) ||
            s.Contains("驚", StringComparison.Ordinal) ||
            s.Contains("困", StringComparison.Ordinal) ||
            s.Contains("嬉", StringComparison.Ordinal) ||
            s.Contains("楽", StringComparison.Ordinal) ||
            s.Contains("照", StringComparison.Ordinal) ||
            lower.Contains("happy", StringComparison.Ordinal) ||
            lower.Contains("joy", StringComparison.Ordinal) ||
            lower.Contains("smile", StringComparison.Ordinal) ||
            lower.Contains("angry", StringComparison.Ordinal) ||
            lower.Contains("anger", StringComparison.Ordinal) ||
            lower.Contains("sad", StringComparison.Ordinal) ||
            lower.Contains("sorrow", StringComparison.Ordinal) ||
            lower.Contains("fun", StringComparison.Ordinal) ||
            lower.Contains("surprise", StringComparison.Ordinal) ||
            lower.Contains("relax", StringComparison.Ordinal) ||
            lower.Contains("fcl_", StringComparison.Ordinal) ||
            lower.Contains("neutral", StringComparison.Ordinal))
            return ShapeKeyCategory.Expression;

        return ShapeKeyCategory.Other;
    }

    public static string CategoryLabel(ShapeKeyCategory cat) => cat switch
    {
        ShapeKeyCategory.LipSync => "口",
        ShapeKeyCategory.Eye => "目",
        ShapeKeyCategory.Brow => "眉",
        ShapeKeyCategory.Expression => "表情",
        ShapeKeyCategory.Custom => "カスタム",
        _ => "その他",
    };

    public ShapeKeyData Clone() => new()
    {
        Name = Name,
        Category = Category,
        IsCustom = IsCustom,
        SourceVertexCount = SourceVertexCount,
        VertexIndices = (int[])VertexIndices.Clone(),
        PositionDeltas = (Vector3[])PositionDeltas.Clone(),
        NormalDeltas = NormalDeltas != null ? (Vector3[])NormalDeltas.Clone() : null,
    };
}

internal sealed class ShapeKeyAccumulator
{
    private readonly Dictionary<int, (Vector3 Pos, Vector3 Norm)> _map = new();
    public string Name { get; }
    public ShapeKeyCategory Category { get; set; }
    public bool HasNormals { get; private set; }

    public ShapeKeyAccumulator(string name, ShapeKeyCategory category)
    {
        Name = name;
        Category = category;
    }

    public void AddDelta(int vertexIndex, Vector3 dPos, Vector3 dNorm, bool hasNormal)
    {
        if (vertexIndex < 0) return;
        if (dPos.LengthSquared() <= 1e-10f && (!hasNormal || dNorm.LengthSquared() <= 1e-10f))
            return;

        if (hasNormal && dNorm.LengthSquared() > 1e-10f)
            HasNormals = true;

        if (_map.TryGetValue(vertexIndex, out var cur))
            _map[vertexIndex] = (cur.Pos + dPos, cur.Norm + (hasNormal ? dNorm : Vector3.Zero));
        else
            _map[vertexIndex] = (dPos, hasNormal ? dNorm : Vector3.Zero);
    }

    public int Count => _map.Count;

    public ShapeKeyData Build(int sourceVertexCount)
    {
        int n = _map.Count;
        var indices = new int[n];
        var posDeltas = new Vector3[n];
        var normDeltas = HasNormals ? new Vector3[n] : null;
        int k = 0;
        foreach (var kv in _map)
        {
            indices[k] = kv.Key;
            posDeltas[k] = kv.Value.Pos;
            if (normDeltas != null) normDeltas[k] = kv.Value.Norm;
            k++;
        }
        return new ShapeKeyData
        {
            Name = Name,
            Category = Category,
            IsCustom = false,
            SourceVertexCount = sourceVertexCount,
            VertexIndices = indices,
            PositionDeltas = posDeltas,
            NormalDeltas = normDeltas,
        };
    }

    public static ShapeKeyData[] BuildAll(Dictionary<string, ShapeKeyAccumulator> accs, int sourceVertexCount)
    {
        if (accs.Count == 0) return Array.Empty<ShapeKeyData>();
        var list = new List<ShapeKeyData>(accs.Count);
        foreach (var acc in accs.Values)
        {
            if (acc.Count > 0)
                list.Add(acc.Build(sourceVertexCount));
        }
        return list.Count == 0 ? Array.Empty<ShapeKeyData>() : list.ToArray();
    }
}

internal sealed class CustomShapeKeyStore
{
    private const string MagicPrefix = "ISK1:";

    private sealed class StoreDto
    {
        public int v { get; set; } = 1;
        public List<KeyDto> k { get; set; } = new();
    }

    private sealed class KeyDto
    {
        public string n { get; set; } = string.Empty;
        public int c { get; set; } = (int)ShapeKeyCategory.Custom;
        public int vc { get; set; }
        public string i { get; set; } = string.Empty; // base64 int[]
        public string p { get; set; } = string.Empty; // base64 float[3*N]
    }

    public List<ShapeKeyData> Keys { get; } = new();

    public void SetOrUpdate(ShapeKeyData key)
    {
        key.IsCustom = true;
        if (key.Category == ShapeKeyCategory.Other)
            key.Category = ShapeKeyCategory.Custom;

        int existingIdx = FindIndex(key.Name);
        if (existingIdx >= 0)
            Keys[existingIdx] = key;
        else
            Keys.Add(key);
    }

    public bool Remove(string name)
    {
        int idx = FindIndex(name);
        if (idx < 0) return false;
        Keys.RemoveAt(idx);
        return true;
    }

    public ShapeKeyData? Find(string name)
    {
        int idx = FindIndex(name);
        return idx >= 0 ? Keys[idx] : null;
    }

    private int FindIndex(string name)
    {
        for (int i = 0; i < Keys.Count; i++)
        {
            if (string.Equals(Keys[i].Name, name, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    public string Serialize()
    {
        if (Keys.Count == 0) return string.Empty;

        var dto = new StoreDto();
        for (int k = 0; k < Keys.Count; k++)
        {
            var sk = Keys[k];
            int count = Math.Min(sk.VertexIndices.Length, sk.PositionDeltas.Length);

            var idxBytes = new byte[count * sizeof(int)];
            Buffer.BlockCopy(sk.VertexIndices, 0, idxBytes, 0, idxBytes.Length);

            var posFloats = new float[count * 3];
            for (int j = 0; j < count; j++)
            {
                var d = sk.PositionDeltas[j];
                posFloats[j * 3 + 0] = d.X;
                posFloats[j * 3 + 1] = d.Y;
                posFloats[j * 3 + 2] = d.Z;
            }
            var posBytes = new byte[posFloats.Length * sizeof(float)];
            Buffer.BlockCopy(posFloats, 0, posBytes, 0, posBytes.Length);

            dto.k.Add(new KeyDto
            {
                n = sk.Name,
                c = (int)sk.Category,
                vc = sk.SourceVertexCount,
                i = Convert.ToBase64String(idxBytes),
                p = Convert.ToBase64String(posBytes),
            });
        }

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(dto);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            gz.Write(jsonBytes, 0, jsonBytes.Length);
        }
        return MagicPrefix + Convert.ToBase64String(ms.ToArray());
    }

    public static CustomShapeKeyStore Deserialize(string? raw)
    {
        var store = new CustomShapeKeyStore();
        if (string.IsNullOrWhiteSpace(raw) || !raw.StartsWith(MagicPrefix, StringComparison.Ordinal))
            return store;

        try
        {
            byte[] gzBytes = Convert.FromBase64String(raw.Substring(MagicPrefix.Length));
            using var inMs = new MemoryStream(gzBytes);
            using var gz = new GZipStream(inMs, CompressionMode.Decompress);
            var dto = JsonSerializer.Deserialize<StoreDto>(gz);
            if (dto?.k == null) return store;

            for (int k = 0; k < dto.k.Count; k++)
            {
                var kd = dto.k[k];
                if (string.IsNullOrWhiteSpace(kd.n)) continue;

                int[] indices = Array.Empty<int>();
                Vector3[] posDeltas = Array.Empty<Vector3>();
                if (!string.IsNullOrEmpty(kd.i) && !string.IsNullOrEmpty(kd.p))
                {
                    byte[] idxBytes = Convert.FromBase64String(kd.i);
                    byte[] posBytes = Convert.FromBase64String(kd.p);
                    int count = Math.Min(idxBytes.Length / sizeof(int), posBytes.Length / (3 * sizeof(float)));
                    if (count > 0)
                    {
                        indices = new int[count];
                        Buffer.BlockCopy(idxBytes, 0, indices, 0, count * sizeof(int));

                        var posFloats = new float[count * 3];
                        Buffer.BlockCopy(posBytes, 0, posFloats, 0, posFloats.Length * sizeof(float));

                        posDeltas = new Vector3[count];
                        for (int j = 0; j < count; j++)
                        {
                            posDeltas[j] = new Vector3(
                                posFloats[j * 3 + 0],
                                posFloats[j * 3 + 1],
                                posFloats[j * 3 + 2]);
                        }
                    }
                }

                store.Keys.Add(new ShapeKeyData
                {
                    Name = kd.n,
                    Category = Enum.IsDefined(typeof(ShapeKeyCategory), kd.c)
                        ? (ShapeKeyCategory)kd.c
                        : ShapeKeyCategory.Custom,
                    IsCustom = true,
                    SourceVertexCount = kd.vc,
                    VertexIndices = indices,
                    PositionDeltas = posDeltas,
                    NormalDeltas = null,
                });
            }
        }
        catch (Exception ex)
        {
            ModelLoadHelper.Log($"CustomShapeKeyStore deserialize failed: {ex.Message}");
        }

        return store;
    }

    public static ShapeKeyData[] MergeWithBase(ShapeKeyData[]? baseKeys, CustomShapeKeyStore? custom)
    {
        bool hasBase = baseKeys is { Length: > 0 };
        bool hasCustom = custom != null && custom.Keys.Count > 0;
        if (!hasBase && !hasCustom) return Array.Empty<ShapeKeyData>();
        if (!hasCustom) return baseKeys!;

        var result = new List<ShapeKeyData>((baseKeys?.Length ?? 0) + custom!.Keys.Count);
        var idxByName = new Dictionary<string, int>(StringComparer.Ordinal);

        if (baseKeys != null)
        {
            for (int i = 0; i < baseKeys.Length; i++)
            {
                idxByName[baseKeys[i].Name] = result.Count;
                result.Add(baseKeys[i]);
            }
        }

        for (int i = 0; i < custom.Keys.Count; i++)
        {
            var ck = custom.Keys[i];
            if (idxByName.TryGetValue(ck.Name, out int existingIdx))
            {
                result[existingIdx] = ck;
            }
            else
            {
                idxByName[ck.Name] = result.Count;
                result.Add(ck);
            }
        }

        return result.ToArray();
    }
}

internal sealed class ShapeKeyApplyScratch
{
    public Vector3[]? NormalAccum;
    public int[]? PosStamp;
    public int[]? NormStamp;
    public int[]? TriStamp;
    public int StampGen;
    public List<int>? TouchedPosList;
    public List<int>? TouchedNormList;

    public int BeginPass(int vCount, int triCount, bool needPos, bool needNorm, bool needTriDedup)
    {
        if (StampGen >= int.MaxValue - 1)
        {
            StampGen = 1;
            if (PosStamp != null) Array.Clear(PosStamp, 0, PosStamp.Length);
            if (NormStamp != null) Array.Clear(NormStamp, 0, NormStamp.Length);
            if (TriStamp != null) Array.Clear(TriStamp, 0, TriStamp.Length);
        }
        else
        {
            StampGen++;
        }

        if (needPos)
        {
            if (PosStamp == null || PosStamp.Length < vCount)
                PosStamp = new int[vCount];
            if (NormalAccum == null || NormalAccum.Length < vCount)
                NormalAccum = new Vector3[vCount];
            (TouchedPosList ??= new List<int>(256)).Clear();
        }
        if (needNorm)
        {
            if (NormStamp == null || NormStamp.Length < vCount)
                NormStamp = new int[vCount];
            (TouchedNormList ??= new List<int>(256)).Clear();
        }
        if (needTriDedup)
        {
            if (TriStamp == null || TriStamp.Length < triCount)
                TriStamp = new int[triCount];
        }
        return StampGen;
    }
}

internal static class ShapeKeyEvaluator
{
    public static ModelVertex[] Apply(
        ModelVertex[] baseVertices,
        uint[]? indices,
        ShapeKeyData[]? keys,
        IReadOnlyList<(string Name, float Weight)> weights,
        ref ModelVertex[]? workBuffer,
        out bool anyDeformed)
        => Apply(baseVertices, indices, keys, weights, ref workBuffer, out anyDeformed, scratch: null);

    public static ModelVertex[] Apply(
        ModelVertex[] baseVertices,
        uint[]? indices,
        ShapeKeyData[]? keys,
        IReadOnlyList<(string Name, float Weight)> weights,
        ref ModelVertex[]? workBuffer,
        out bool anyDeformed,
        ShapeKeyApplyScratch? scratch)
    {
        anyDeformed = false;
        if (baseVertices.Length == 0 || keys == null || keys.Length == 0 || weights.Count == 0)
            return baseVertices;

        // Build fast lookup once per call only if we have active weights
        List<(ShapeKeyData Key, float Weight)>? active = null;
        int keysNeedingNormalRecalc = 0;
        bool anyHasNormDeltas = false;
        bool hasValidIndices = indices is { Length: >= 3 };

        for (int w = 0; w < weights.Count; w++)
        {
            var (name, wt) = weights[w];
            if (string.IsNullOrEmpty(name) || !float.IsFinite(wt) || MathF.Abs(wt) <= 1e-4f)
                continue;

            ShapeKeyData? match = FindKey(keys, name);
            if (match == null || !match.HasDeltas)
                continue;

            active ??= new List<(ShapeKeyData, float)>(Math.Min(weights.Count, 16));
            active.Add((match, wt));
            bool hasNorm = match.NormalDeltas != null && match.NormalDeltas.Length == match.VertexIndices.Length;
            if (hasNorm)
                anyHasNormDeltas = true;
            else if (hasValidIndices)
                keysNeedingNormalRecalc++;
        }

        if (active == null || active.Count == 0)
            return baseVertices;

        int vCount = baseVertices.Length;
        if (workBuffer == null || workBuffer.Length != vCount)
            workBuffer = new ModelVertex[vCount];
        Array.Copy(baseVertices, workBuffer, vCount);

        bool needNormalRecalc = keysNeedingNormalRecalc > 0 && hasValidIndices;
        bool needTriDedup = keysNeedingNormalRecalc > 1;
        int triCount = hasValidIndices ? indices!.Length / 3 : 0;

        scratch ??= new ShapeKeyApplyScratch();
        int stamp = scratch.BeginPass(vCount, triCount, needNormalRecalc, anyHasNormDeltas, needTriDedup);
        int[]? posStamp = needNormalRecalc ? scratch.PosStamp : null;
        Vector3[]? normAccum = needNormalRecalc ? scratch.NormalAccum : null;
        List<int>? touchedPosList = needNormalRecalc ? scratch.TouchedPosList : null;
        int[]? normStamp = anyHasNormDeltas ? scratch.NormStamp : null;
        List<int>? touchedNormList = anyHasNormDeltas ? scratch.TouchedNormList : null;
        int[]? triStamp = needTriDedup ? scratch.TriStamp : null;

        for (int a = 0; a < active.Count; a++)
        {
            var (key, wt) = active[a];
            bool hasNorm = key.NormalDeltas != null && key.NormalDeltas.Length == key.VertexIndices.Length;
            var kIdx = key.VertexIndices;
            var kPos = key.PositionDeltas;
            var kNorm = key.NormalDeltas;

            for (int i = 0; i < kIdx.Length; i++)
            {
                int vi = kIdx[i];
                if ((uint)vi >= (uint)vCount) continue;

                workBuffer[vi].Position += kPos[i] * wt;
                if (posStamp != null && !hasNorm && posStamp[vi] != stamp)
                {
                    posStamp[vi] = stamp;
                    normAccum![vi] = Vector3.Zero;
                    touchedPosList!.Add(vi);
                }

                if (hasNorm && kNorm != null)
                {
                    workBuffer[vi].Normal += kNorm[i] * wt;
                    if (normStamp![vi] != stamp)
                    {
                        normStamp[vi] = stamp;
                        touchedNormList!.Add(vi);
                    }
                }
            }
            anyDeformed = true;
        }

        if (!anyDeformed)
            return baseVertices;

        if (touchedNormList != null && touchedNormList.Count > 0)
        {
            for (int i = 0; i < touchedNormList.Count; i++)
            {
                int vi = touchedNormList[i];
                float lenSq = workBuffer[vi].Normal.LengthSquared();
                if (lenSq > 1e-12f && float.IsFinite(lenSq))
                    workBuffer[vi].Normal /= MathF.Sqrt(lenSq);
                else
                    workBuffer[vi].Normal = baseVertices[vi].Normal;
            }
        }

        // For keys without authored NormalDeltas (PMX & custom keys), recompute smooth normals on affected triangles only
        if (needNormalRecalc && posStamp != null && normAccum != null && touchedPosList != null && indices != null)
        {
            for (int a = 0; a < active.Count; a++)
            {
                var key = active[a].Key;
                bool hasNorm = key.NormalDeltas != null && key.NormalDeltas.Length == key.VertexIndices.Length;
                if (hasNorm) continue;

                int[] affectedTris = key.GetOrBuildAffectedTriangles(indices, vCount);
                for (int ti = 0; ti < affectedTris.Length; ti++)
                {
                    int off = affectedTris[ti];
                    if (triStamp != null)
                    {
                        int triIdx = off / 3;
                        if (triStamp[triIdx] == stamp) continue;
                        triStamp[triIdx] = stamp;
                    }

                    int i0 = (int)indices[off];
                    int i1 = (int)indices[off + 1];
                    int i2 = (int)indices[off + 2];

                    Vector3 p0 = workBuffer[i0].Position;
                    Vector3 p1 = workBuffer[i1].Position;
                    Vector3 p2 = workBuffer[i2].Position;
                    Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
                    if (!float.IsFinite(cross.X) || !float.IsFinite(cross.Y) || !float.IsFinite(cross.Z))
                        continue;

                    if (posStamp[i0] == stamp) normAccum[i0] += cross;
                    if (posStamp[i1] == stamp) normAccum[i1] += cross;
                    if (posStamp[i2] == stamp) normAccum[i2] += cross;
                }
            }

            for (int i = 0; i < touchedPosList.Count; i++)
            {
                int vi = touchedPosList[i];
                Vector3 n = normAccum[vi];
                float lenSq = n.LengthSquared();
                if (lenSq > 1e-12f)
                    workBuffer[vi].Normal = n / MathF.Sqrt(lenSq);
            }
        }

        return workBuffer;
    }

    private static ShapeKeyData? FindKey(ShapeKeyData[] keys, string name)
    {
        for (int i = 0; i < keys.Length; i++)
        {
            if (string.Equals(keys[i].Name, name, StringComparison.Ordinal))
                return keys[i];
        }
        for (int i = 0; i < keys.Length; i++)
        {
            if (string.Equals(keys[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return keys[i];
        }
        return null;
    }

    public static bool HasActiveWeights(IReadOnlyList<(string Name, float Weight)>? weights)
    {
        if (weights == null || weights.Count == 0) return false;
        for (int i = 0; i < weights.Count; i++)
        {
            float wt = weights[i].Weight;
            if (!string.IsNullOrEmpty(weights[i].Name) && float.IsFinite(wt) && MathF.Abs(wt) > 1e-4f)
                return true;
        }
        return false;
    }

    public static ulong ComputeSignature(IReadOnlyList<(string Name, float Weight)> weights, string? customRawData)
    {
        ulong h = 14695981039346656037UL;
        unchecked
        {
            for (int i = 0; i < weights.Count; i++)
            {
                var (name, wt) = weights[i];
                if (string.IsNullOrEmpty(name) || !float.IsFinite(wt) || MathF.Abs(wt) <= 1e-4f)
                    continue;
                int q = (int)MathF.Round(wt * 10000f);
                for (int c = 0; c < name.Length; c++)
                {
                    h ^= name[c];
                    h *= 1099511628211UL;
                }
                h ^= 0xFFUL;
                h *= 1099511628211UL;
                h ^= (uint)q;
                h *= 1099511628211UL;
            }

            if (!string.IsNullOrEmpty(customRawData))
            {
                h ^= (uint)customRawData.Length;
                h *= 1099511628211UL;
                int step = Math.Max(1, customRawData.Length / 64);
                for (int c = 0; c < customRawData.Length; c += step)
                {
                    h ^= customRawData[c];
                    h *= 1099511628211UL;
                }
            }
        }
        return h == 0 ? 1UL : h;
    }
}
