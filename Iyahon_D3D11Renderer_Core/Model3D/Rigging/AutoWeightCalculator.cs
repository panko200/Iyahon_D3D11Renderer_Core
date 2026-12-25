using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging;

internal enum WeightBrushMode
{
    Add = 0,
    Subtract = 1,
    Set = 2,
    Smooth = 3,
}

/// <summary>
/// Fast automatic bone weight binding (segment-distance falloff + position-welded Jacobi smoothing)
/// and interactive 3D weight brush strokes with optional X-mirroring.
/// </summary>
internal static class AutoWeightCalculator
{
    public static VertexSkinData[] ComputeAutomaticWeights(
        ModelVertex[] vertices,
        uint[]? indices,
        SkeletonData skeleton,
        float falloffPower = 4.0f,
        int smoothIterations = 5,
        float smoothLambda = 0.5f)
    {
        int vCount = vertices.Length;
        var weights = new VertexSkinData[vCount];
        if (vCount == 0 || skeleton.Bones.Length == 0)
            return weights;

        var bones = skeleton.Bones;
        var deformBoneIdx = new List<int>(bones.Length);
        for (int i = 0; i < bones.Length; i++)
        {
            if (bones[i].IsVisible && !bones[i].IsIk)
                deformBoneIdx.Add(i);
        }
        if (deformBoneIdx.Count == 0)
        {
            for (int i = 0; i < bones.Length; i++)
                deformBoneIdx.Add(i);
        }

        // Compute model bounding box diagonal for scale-invariant epsilon
        Vector3 bMin = new(float.MaxValue);
        Vector3 bMax = new(float.MinValue);
        for (int i = 0; i < vCount; i++)
        {
            var p = vertices[i].Position;
            bMin = Vector3.Min(bMin, p);
            bMax = Vector3.Max(bMax, p);
        }
        float diag = MathF.Max(1e-4f, Vector3.Distance(bMin, bMax));

        int bCount = deformBoneIdx.Count;
        var segHeads = new Vector3[bCount];
        var segDirs = new Vector3[bCount];
        var segLenSq = new float[bCount];
        var segEps = new float[bCount];

        for (int bi = 0; bi < bCount; bi++)
        {
            var b = bones[deformBoneIdx[bi]];
            Vector3 head = b.RestWorldPosition;
            Vector3 tail = b.RestTailPosition;
            Vector3 d = tail - head;
            float lSq = d.LengthSquared();
            float len = MathF.Sqrt(lSq);
            segHeads[bi] = head;
            segDirs[bi] = d;
            segLenSq[bi] = lSq;
            segEps[bi] = MathF.Max(len * 0.02f, diag * 1e-4f);
        }

        float pwr = Math.Clamp(falloffPower, 1.0f, 12.0f);
        int[] boneIndicesArr = deformBoneIdx.ToArray();

        Parallel.For(0, vCount, vi =>
        {
            Vector3 pos = vertices[vi].Position;
            VertexSkinData s = default;

            // Keep top 4 closest bones in local variables before adding to VertexSkinData
            float d0 = float.MaxValue, d1 = float.MaxValue, d2 = float.MaxValue, d3 = float.MaxValue;
            int i0 = -1, i1 = -1, i2 = -1, i3 = -1;
            float e0 = 1e-4f, e1 = 1e-4f, e2 = 1e-4f, e3 = 1e-4f;

            for (int bi = 0; bi < bCount; bi++)
            {
                Vector3 v = pos - segHeads[bi];
                float lSq = segLenSq[bi];
                float t = lSq > 1e-10f ? Math.Clamp(Vector3.Dot(v, segDirs[bi]) / lSq, 0f, 1f) : 0f;
                Vector3 closest = segHeads[bi] + segDirs[bi] * t;
                float dist = Vector3.Distance(pos, closest);
                float weightedDist = dist + segEps[bi];

                if (weightedDist < d0)
                {
                    d3 = d2; i3 = i2; e3 = e2;
                    d2 = d1; i2 = i1; e2 = e1;
                    d1 = d0; i1 = i0; e1 = e0;
                    d0 = weightedDist; i0 = boneIndicesArr[bi]; e0 = weightedDist;
                }
                else if (weightedDist < d1)
                {
                    d3 = d2; i3 = i2; e3 = e2;
                    d2 = d1; i2 = i1; e2 = e1;
                    d1 = weightedDist; i1 = boneIndicesArr[bi]; e1 = weightedDist;
                }
                else if (weightedDist < d2)
                {
                    d3 = d2; i3 = i2; e3 = e2;
                    d2 = weightedDist; i2 = boneIndicesArr[bi]; e2 = weightedDist;
                }
                else if (weightedDist < d3)
                {
                    d3 = weightedDist; i3 = boneIndicesArr[bi]; e3 = weightedDist;
                }
            }

            if (i0 >= 0) s.AddWeight(i0, 1f / MathF.Pow(e0, pwr));
            if (i1 >= 0) s.AddWeight(i1, 1f / MathF.Pow(e1, pwr));
            if (i2 >= 0) s.AddWeight(i2, 1f / MathF.Pow(e2, pwr));
            if (i3 >= 0) s.AddWeight(i3, 1f / MathF.Pow(e3, pwr));
            s.Normalize();
            weights[vi] = s;
        });

        int iters = Math.Clamp(smoothIterations, 0, 32);
        if (iters > 0 && indices is { Length: >= 3 })
        {
            var adj = BuildAdjacency(vertices, indices);
            var nextBuf = new VertexSkinData[vCount];
            float lam = Math.Clamp(smoothLambda, 0.05f, 0.95f);

            for (int iter = 0; iter < iters; iter++)
            {
                Parallel.For(0, vCount, vi =>
                {
                    int[] neighbors = adj[vi];
                    if (neighbors.Length == 0)
                    {
                        nextBuf[vi] = weights[vi];
                        return;
                    }
                    nextBuf[vi] = SmoothVertex(weights, vi, neighbors, lam);
                });
                (weights, nextBuf) = (nextBuf, weights);
            }
        }

        return weights;
    }

    public static int[][] BuildAdjacency(ModelVertex[] vertices, uint[]? indices)
    {
        int vCount = vertices.Length;
        var sets = new HashSet<int>[vCount];
        for (int i = 0; i < vCount; i++)
            sets[i] = new HashSet<int>();

        if (indices != null && indices.Length >= 3)
        {
            for (int t = 0; t + 2 < indices.Length; t += 3)
            {
                int a = (int)indices[t];
                int b = (int)indices[t + 1];
                int c = (int)indices[t + 2];
                if ((uint)a >= (uint)vCount || (uint)b >= (uint)vCount || (uint)c >= (uint)vCount)
                    continue;
                if (a != b) { sets[a].Add(b); sets[b].Add(a); }
                if (b != c) { sets[b].Add(c); sets[c].Add(b); }
                if (c != a) { sets[c].Add(a); sets[a].Add(c); }
            }
        }

        // Weld vertices sharing the same spatial position so UV seams smooth seamlessly
        Vector3 bMin = new(float.MaxValue);
        Vector3 bMax = new(float.MinValue);
        for (int i = 0; i < vCount; i++)
        {
            var p = vertices[i].Position;
            bMin = Vector3.Min(bMin, p);
            bMax = Vector3.Max(bMax, p);
        }
        float diag = MathF.Max(1e-4f, Vector3.Distance(bMin, bMax));
        float invCell = 1f / (diag * 1e-4f);

        var posMap = new Dictionary<(long, long, long), int>(vCount);
        var rep = new int[vCount];
        for (int i = 0; i < vCount; i++)
        {
            var p = vertices[i].Position;
            var key = (
                (long)MathF.Round(p.X * invCell),
                (long)MathF.Round(p.Y * invCell),
                (long)MathF.Round(p.Z * invCell));
            if (posMap.TryGetValue(key, out int root))
            {
                rep[i] = root;
                if (root != i)
                {
                    sets[i].Add(root);
                    sets[root].Add(i);
                }
            }
            else
            {
                posMap[key] = i;
                rep[i] = i;
            }
        }

        var adj = new int[vCount][];
        for (int i = 0; i < vCount; i++)
        {
            if (sets[i].Count == 0)
            {
                adj[i] = Array.Empty<int>();
                continue;
            }
            var arr = new int[sets[i].Count];
            sets[i].CopyTo(arr);
            adj[i] = arr;
        }
        return adj;
    }

    public static bool ApplyBrushStroke(
        ModelVertex[] vertices,
        VertexSkinData[] weights,
        int targetBoneIdx,
        Vector3 hitPosModel,
        float radiusModel,
        WeightBrushMode mode,
        float strength,
        float targetValue,
        bool mirrorX,
        int mirrorBoneIdx,
        int[][]? adjacency = null,
        SkeletonData? skeleton = null)
    {
        if (targetBoneIdx < 0 || radiusModel <= 1e-6f || vertices.Length == 0 || weights.Length != vertices.Length)
            return false;

        float rSq = radiusModel * radiusModel;
        float invR = 1f / radiusModel;
        float str = Math.Clamp(strength, 0.01f, 1f);
        float tgt = Math.Clamp(targetValue, 0f, 1f);

        int primaryFallback = ResolveFallbackBoneIndex(skeleton, targetBoneIdx);
        bool modified = ApplySingleBrush(
            vertices, weights, targetBoneIdx, hitPosModel, rSq, invR, mode, str, tgt, adjacency, primaryFallback);

        if (mirrorX)
        {
            int mBone = mirrorBoneIdx >= 0 ? mirrorBoneIdx : targetBoneIdx;
            var mirrorPos = new Vector3(-hitPosModel.X, hitPosModel.Y, hitPosModel.Z);
            if (Vector3.DistanceSquared(mirrorPos, hitPosModel) > 1e-8f || mBone != targetBoneIdx)
            {
                int mirrorFallback = ResolveFallbackBoneIndex(skeleton, mBone);
                modified |= ApplySingleBrush(
                    vertices, weights, mBone, mirrorPos, rSq, invR, mode, str, tgt, adjacency, mirrorFallback);
            }
        }

        return modified;
    }

    public static int ResolveFallbackBoneIndex(SkeletonData? skeleton, int boneIdx)
    {
        if (skeleton == null || skeleton.Bones.Length <= 1 || (uint)boneIdx >= (uint)skeleton.Bones.Length)
            return -1;

        var bones = skeleton.Bones;
        var b = bones[boneIdx];
        if ((uint)b.ParentIndex < (uint)bones.Length && b.ParentIndex != boneIdx)
            return b.ParentIndex;
        if ((uint)b.PrimaryChildIndex < (uint)bones.Length && b.PrimaryChildIndex != boneIdx)
            return b.PrimaryChildIndex;

        for (int i = 0; i < bones.Length; i++)
        {
            if (i != boneIdx && bones[i].ParentIndex == boneIdx)
                return i;
        }
        return boneIdx == 0 ? 1 : 0;
    }

    private static bool ApplySingleBrush(
        ModelVertex[] vertices,
        VertexSkinData[] weights,
        int boneIdx,
        Vector3 center,
        float rSq,
        float invR,
        WeightBrushMode mode,
        float strength,
        float targetValue,
        int[][]? adjacency,
        int fallbackBoneIdx)
    {
        bool any = false;
        int n = vertices.Length;

        if (mode == WeightBrushMode.Smooth)
        {
            if (adjacency == null) return false;
            var updates = new List<(int idx, VertexSkinData data)>();
            for (int i = 0; i < n; i++)
            {
                float dSq = Vector3.DistanceSquared(vertices[i].Position, center);
                if (dSq >= rSq) continue;
                var nb = adjacency[i];
                if (nb.Length == 0) continue;

                float t = MathF.Sqrt(dSq) * invR;
                float falloff = (1f - t * t);
                falloff *= falloff;
                float lam = Math.Clamp(strength * falloff, 0f, 1f);
                if (lam <= 1e-4f) continue;

                updates.Add((i, SmoothVertex(weights, i, nb, lam)));
                any = true;
            }
            for (int k = 0; k < updates.Count; k++)
                weights[updates[k].idx] = updates[k].data;
            return any;
        }

        for (int i = 0; i < n; i++)
        {
            float dSq = Vector3.DistanceSquared(vertices[i].Position, center);
            if (dSq >= rSq) continue;

            float t = MathF.Sqrt(dSq) * invR;
            float falloff = 1f - t * t;
            falloff *= falloff;
            float amount = strength * falloff;
            if (amount <= 1e-4f) continue;

            var s = weights[i];
            float curW = GetBoneWeight(in s, boneIdx);
            float nextW = mode switch
            {
                WeightBrushMode.Add => Math.Clamp(curW + amount, 0f, 1f),
                WeightBrushMode.Subtract => Math.Clamp(curW - amount, 0f, 1f),
                WeightBrushMode.Set => Math.Clamp(curW + (targetValue - curW) * amount, 0f, 1f),
                _ => curW,
            };

            if (MathF.Abs(nextW - curW) <= 1e-5f) continue;
            SetBoneWeightAndRenormalize(weights, i, boneIdx, nextW, adjacency, fallbackBoneIdx);
            any = true;
        }
        return any;
    }

    public static float GetBoneWeight(in VertexSkinData s, int boneIdx)
    {
        float sum = 0f;
        uint b = (uint)boneIdx;
        if (s.Weight0 > 0f && s.Bone0 == b) sum += s.Weight0;
        if (s.Weight1 > 0f && s.Bone1 == b) sum += s.Weight1;
        if (s.Weight2 > 0f && s.Bone2 == b) sum += s.Weight2;
        if (s.Weight3 > 0f && s.Bone3 == b) sum += s.Weight3;
        return sum;
    }

    private static void SetBoneWeightAndRenormalize(
        VertexSkinData[] weights,
        int vertIdx,
        int boneIdx,
        float newW,
        int[][]? adjacency,
        int fallbackBoneIdx)
    {
        var s = weights[vertIdx];
        uint b = (uint)boneIdx;
        float w0 = (s.Weight0 > 0f && s.Bone0 != b) ? s.Weight0 : 0f;
        float w1 = (s.Weight1 > 0f && s.Bone1 != b) ? s.Weight1 : 0f;
        float w2 = (s.Weight2 > 0f && s.Bone2 != b) ? s.Weight2 : 0f;
        float w3 = (s.Weight3 > 0f && s.Bone3 != b) ? s.Weight3 : 0f;

        float otherSum = w0 + w1 + w2 + w3;
        float remain = Math.Clamp(1f - newW, 0f, 1f);
        VertexSkinData res = default;

        if (otherSum > 1e-5f)
        {
            float scale = remain / otherSum;
            if (w0 > 0f) res.AddWeight((int)s.Bone0, w0 * scale);
            if (w1 > 0f) res.AddWeight((int)s.Bone1, w1 * scale);
            if (w2 > 0f) res.AddWeight((int)s.Bone2, w2 * scale);
            if (w3 > 0f) res.AddWeight((int)s.Bone3, w3 * scale);
            if (newW > 1e-5f)
                res.AddWeight(boneIdx, newW);
            res.Normalize();
            weights[vertIdx] = res;
            return;
        }

        if (remain <= 1e-5f)
        {
            res.AddWeight(boneIdx, 1f);
            res.Normalize();
            weights[vertIdx] = res;
            return;
        }

        // Sole bone on this vertex is being reduced below 1.0: redistribute remainder to neighbor bones first
        if (adjacency != null && (uint)vertIdx < (uint)adjacency.Length)
        {
            var nb = adjacency[vertIdx];
            if (nb != null && nb.Length > 0)
            {
                Span<int> nbIds = stackalloc int[8];
                Span<float> nbVals = stackalloc float[8];
                int nbCount = 0;

                static void AccumNb(Span<int> ids, Span<float> vals, ref int count, int id, float w, uint exclude)
                {
                    if (w <= 1e-6f || (uint)id == exclude) return;
                    for (int k = 0; k < count; k++)
                    {
                        if (ids[k] == id) { vals[k] += w; return; }
                    }
                    if (count < ids.Length)
                    {
                        ids[count] = id;
                        vals[count] = w;
                        count++;
                        return;
                    }
                    int minI = 0;
                    for (int k = 1; k < count; k++)
                        if (vals[k] < vals[minI]) minI = k;
                    if (w > vals[minI])
                    {
                        ids[minI] = id;
                        vals[minI] = w;
                    }
                }

                for (int ni = 0; ni < nb.Length; ni++)
                {
                    int nIdx = nb[ni];
                    if ((uint)nIdx >= (uint)weights.Length) continue;
                    var ns = weights[nIdx];
                    if (ns.Weight0 > 0f) AccumNb(nbIds, nbVals, ref nbCount, (int)ns.Bone0, ns.Weight0, b);
                    if (ns.Weight1 > 0f) AccumNb(nbIds, nbVals, ref nbCount, (int)ns.Bone1, ns.Weight1, b);
                    if (ns.Weight2 > 0f) AccumNb(nbIds, nbVals, ref nbCount, (int)ns.Bone2, ns.Weight2, b);
                    if (ns.Weight3 > 0f) AccumNb(nbIds, nbVals, ref nbCount, (int)ns.Bone3, ns.Weight3, b);
                }

                float nbSum = 0f;
                for (int k = 0; k < nbCount; k++) nbSum += nbVals[k];
                if (nbSum > 1e-5f)
                {
                    float scale = remain / nbSum;
                    for (int k = 0; k < nbCount; k++)
                        res.AddWeight(nbIds[k], nbVals[k] * scale);
                    if (newW > 1e-5f)
                        res.AddWeight(boneIdx, newW);
                    res.Normalize();
                    weights[vertIdx] = res;
                    return;
                }
            }
        }

        if (fallbackBoneIdx >= 0 && fallbackBoneIdx != boneIdx)
        {
            res.AddWeight(fallbackBoneIdx, remain);
            if (newW > 1e-5f)
                res.AddWeight(boneIdx, newW);
            res.Normalize();
            weights[vertIdx] = res;
            return;
        }

        // Single-bone rig / no fallback available: keep partial weight unnormalized so erase works smoothly
        if (newW <= 1e-5f)
        {
            weights[vertIdx] = default;
            return;
        }
        res.AddWeight(boneIdx, newW);
        weights[vertIdx] = res;
    }

    private static VertexSkinData SmoothVertex(
        VertexSkinData[] weights, int selfIdx, int[] neighbors, float lambda)
    {
        Span<int> ids = stackalloc int[16];
        Span<float> vals = stackalloc float[16];
        int count = 0;

        static void Accum(Span<int> ids, Span<float> vals, ref int count, int b, float w)
        {
            if (w <= 1e-6f) return;
            for (int i = 0; i < count; i++)
            {
                if (ids[i] == b)
                {
                    vals[i] += w;
                    return;
                }
            }
            if (count < ids.Length)
            {
                ids[count] = b;
                vals[count] = w;
                count++;
                return;
            }
            // Replace smallest slot
            int minI = 0;
            for (int i = 1; i < count; i++)
                if (vals[i] < vals[minI]) minI = i;
            if (w > vals[minI])
            {
                ids[minI] = b;
                vals[minI] = w;
            }
        }

        float selfScale = 1f - lambda;
        var self = weights[selfIdx];
        if (self.Weight0 > 0f) Accum(ids, vals, ref count, (int)self.Bone0, self.Weight0 * selfScale);
        if (self.Weight1 > 0f) Accum(ids, vals, ref count, (int)self.Bone1, self.Weight1 * selfScale);
        if (self.Weight2 > 0f) Accum(ids, vals, ref count, (int)self.Bone2, self.Weight2 * selfScale);
        if (self.Weight3 > 0f) Accum(ids, vals, ref count, (int)self.Bone3, self.Weight3 * selfScale);

        float nbScale = lambda / neighbors.Length;
        for (int ni = 0; ni < neighbors.Length; ni++)
        {
            var ns = weights[neighbors[ni]];
            if (ns.Weight0 > 0f) Accum(ids, vals, ref count, (int)ns.Bone0, ns.Weight0 * nbScale);
            if (ns.Weight1 > 0f) Accum(ids, vals, ref count, (int)ns.Bone1, ns.Weight1 * nbScale);
            if (ns.Weight2 > 0f) Accum(ids, vals, ref count, (int)ns.Bone2, ns.Weight2 * nbScale);
            if (ns.Weight3 > 0f) Accum(ids, vals, ref count, (int)ns.Bone3, ns.Weight3 * nbScale);
        }

        VertexSkinData res = default;
        for (int i = 0; i < count; i++)
        {
            if (vals[i] >= 0.004f)
                res.AddWeight(ids[i], vals[i]);
        }
        res.Normalize();
        return res.TotalWeight > 1e-5f ? res : self;
    }

    public static int FindMirrorBoneIndex(SkeletonData skeleton, int boneIdx)
    {
        if ((uint)boneIdx >= (uint)skeleton.Bones.Length) return -1;
        string name = skeleton.Bones[boneIdx].Name;
        if (string.IsNullOrEmpty(name)) return -1;

        static int TrySwapSuffix(SkeletonData s, string n, string a, string b)
        {
            if (n.EndsWith(a, StringComparison.OrdinalIgnoreCase))
            {
                int idx = s.FindBoneIndex(n[..^a.Length] + b);
                if (idx >= 0) return idx;
            }
            if (n.EndsWith(b, StringComparison.OrdinalIgnoreCase))
            {
                int idx = s.FindBoneIndex(n[..^b.Length] + a);
                if (idx >= 0) return idx;
            }
            return -1;
        }

        int m;
        if ((m = TrySwapSuffix(skeleton, name, "_L", "_R")) >= 0) return m;
        if ((m = TrySwapSuffix(skeleton, name, ".L", ".R")) >= 0) return m;

        if (name.StartsWith("Left", StringComparison.OrdinalIgnoreCase))
        {
            if ((m = skeleton.FindBoneIndex("Right" + name[4..])) >= 0) return m;
        }
        else if (name.StartsWith("Right", StringComparison.OrdinalIgnoreCase))
        {
            if ((m = skeleton.FindBoneIndex("Left" + name[5..])) >= 0) return m;
        }
        else if (name.StartsWith("左", StringComparison.Ordinal))
        {
            if ((m = skeleton.FindBoneIndex("右" + name[1..])) >= 0) return m;
        }
        else if (name.StartsWith("右", StringComparison.Ordinal))
        {
            if ((m = skeleton.FindBoneIndex("左" + name[1..])) >= 0) return m;
        }

        return -1;
    }
}
