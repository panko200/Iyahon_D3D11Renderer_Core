using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using Iyahon_D3D11Renderer_Core.Model3D;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Cycles;

internal sealed class CyclesBlas
{
    public long GeometryId { get; init; }
    public required CyclesBvhNode[] Nodes { get; init; }
    public required CyclesTriPos[] TriPos { get; init; }
    public required CyclesTriAttr[] TriAttr { get; init; }
    public required Vector3 LocalMin { get; init; }
    public required Vector3 LocalMax { get; init; }
    public int TriCount => TriPos.Length;
    public int RootNode => 0;
}

/// <summary>
/// 8-bin SAH (Surface Area Heuristic) に基づく 2-Level BVH (BLAS / TLAS) ビルダー。
/// 最大葉サイズ=4、最大木深さ BLAS=32 / TLAS=20 に制限し、GPU スタックを軽量化しつつスタックあふれを防止する。
/// </summary>
internal static class CyclesBvhBuilder
{
    private const int NumBins = 8;
    private const int MaxLeafTris = 4;
    private const int MaxDepth = 32;
    private const int MaxTlasDepth = 20;
    private static long _nextGeomId;

    private struct TriBuildRecord
    {
        public Vector3 BMin;
        public Vector3 BMax;
        public Vector3 Centroid;
        public CyclesTriPos Pos;
        public CyclesTriAttr Attr;
    }

    private struct TlasBuildRecord
    {
        public Vector3 BMin;
        public Vector3 BMax;
        public Vector3 Centroid;
        public int OrigIndex;
    }

    private struct SahBin
    {
        public Vector3 BMin;
        public Vector3 BMax;
        public int Count;
    }

    public static CyclesBlas BuildBlas(
        ModelVertex[] vertices,
        uint[] indices,
        ReadOnlySpan<(int IndexOffset, int IndexCount)> parts)
    {
        if (vertices.Length == 0 || indices.Length < 3)
            return CreateEmptyBlas();

        int maxTris = indices.Length / 3;
        var records = new List<TriBuildRecord>(maxTris);

        if (parts.Length > 0)
        {
            for (int p = 0; p < parts.Length; p++)
            {
                int start = Math.Max(0, parts[p].IndexOffset);
                int end = Math.Min(indices.Length, start + Math.Max(0, parts[p].IndexCount));
                AppendTrianglesFromRange(vertices, indices, start, end, p, records);
            }
        }
        else
        {
            AppendTrianglesFromRange(vertices, indices, 0, indices.Length, 0, records);
        }

        if (records.Count == 0)
            return CreateEmptyBlas();

        var recArr = records.ToArray();
        var perm = new int[recArr.Length];
        for (int i = 0; i < perm.Length; i++)
            perm[i] = i;

        var nodes = new List<CyclesBvhNode>(Math.Max(16, recArr.Length * 2));
        BuildBlasNode(recArr, perm, 0, recArr.Length, 0, nodes);

        var triPos = new CyclesTriPos[recArr.Length];
        var triAttr = new CyclesTriAttr[recArr.Length];
        for (int i = 0; i < perm.Length; i++)
        {
            ref readonly var r = ref recArr[perm[i]];
            triPos[i] = r.Pos;
            triAttr[i] = r.Attr;
        }

        var root = nodes[0];
        return new CyclesBlas
        {
            GeometryId = Interlocked.Increment(ref _nextGeomId),
            Nodes = nodes.ToArray(),
            TriPos = triPos,
            TriAttr = triAttr,
            LocalMin = root.BoundsMin,
            LocalMax = root.BoundsMax,
        };
    }

    private static CyclesBlas CreateEmptyBlas()
    {
        return new CyclesBlas
        {
            GeometryId = Interlocked.Increment(ref _nextGeomId),
            Nodes = new[]
            {
                new CyclesBvhNode
                {
                    BoundsMin = Vector3.Zero,
                    BoundsMax = Vector3.Zero,
                    LeftFirst = 0,
                    TriCount = 0,
                }
            },
            TriPos = Array.Empty<CyclesTriPos>(),
            TriAttr = Array.Empty<CyclesTriAttr>(),
            LocalMin = Vector3.Zero,
            LocalMax = Vector3.Zero,
        };
    }

    private static void AppendTrianglesFromRange(
        ModelVertex[] vertices,
        uint[] indices,
        int startIndex,
        int endIndex,
        int partIdx,
        List<TriBuildRecord> records)
    {
        int vertCount = vertices.Length;
        for (int idx = startIndex; idx + 2 < endIndex; idx += 3)
        {
            uint i0 = indices[idx];
            uint i1 = indices[idx + 1];
            uint i2 = indices[idx + 2];
            if (i0 >= (uint)vertCount || i1 >= (uint)vertCount || i2 >= (uint)vertCount)
                continue;

            var v0 = vertices[i0];
            var v1 = vertices[i1];
            var v2 = vertices[i2];

            Vector3 p0 = v0.Position;
            Vector3 e1 = v1.Position - p0;
            Vector3 e2 = v2.Position - p0;
            Vector3 cross = Vector3.Cross(e1, e2);
            if (cross.LengthSquared() <= 1e-18f)
                continue;

            Vector3 faceNorm = Vector3.Normalize(cross);
            Vector3 n0 = v0.Normal.LengthSquared() > 1e-8f ? Vector3.Normalize(v0.Normal) : faceNorm;
            Vector3 n1 = v1.Normal.LengthSquared() > 1e-8f ? Vector3.Normalize(v1.Normal) : faceNorm;
            Vector3 n2 = v2.Normal.LengthSquared() > 1e-8f ? Vector3.Normalize(v2.Normal) : faceNorm;

            Vector4 avgCol = (v0.Color + v1.Color + v2.Color) * (1f / 3f);
            // ModelVertex zero-default color means opaque white
            if (avgCol.X == 0f && avgCol.Y == 0f && avgCol.Z == 0f && avgCol.W == 0f)
                avgCol = Vector4.One;
            uint packedColor = PackColorRGBA8(avgCol);

            Vector3 bMin = Vector3.Min(p0, Vector3.Min(v1.Position, v2.Position));
            Vector3 bMax = Vector3.Max(p0, Vector3.Max(v1.Position, v2.Position));
            const float eps = 1e-5f;
            bMin -= new Vector3(eps);
            bMax += new Vector3(eps);

            records.Add(new TriBuildRecord
            {
                BMin = bMin,
                BMax = bMax,
                Centroid = (p0 + v1.Position + v2.Position) * (1f / 3f),
                Pos = new CyclesTriPos
                {
                    P0 = p0,
                    LocalPartIdx = partIdx,
                    E1 = e1,
                    E2 = e2,
                },
                Attr = new CyclesTriAttr
                {
                    N0 = n0,
                    U0 = v0.TexCoord.X,
                    N1 = n1,
                    V0 = v0.TexCoord.Y,
                    N2 = n2,
                    U1 = v1.TexCoord.X,
                    V1 = v1.TexCoord.Y,
                    U2 = v2.TexCoord.X,
                    V2 = v2.TexCoord.Y,
                    PackedColor = packedColor,
                },
            });
        }
    }

    private static uint PackColorRGBA8(Vector4 c)
    {
        uint r = (uint)Math.Clamp((int)MathF.Round(c.X * 255f), 0, 255);
        uint g = (uint)Math.Clamp((int)MathF.Round(c.Y * 255f), 0, 255);
        uint b = (uint)Math.Clamp((int)MathF.Round(c.Z * 255f), 0, 255);
        uint a = (uint)Math.Clamp((int)MathF.Round(c.W * 255f), 0, 255);
        return r | (g << 8) | (b << 16) | (a << 24);
    }

    private static int BuildBlasNode(
        TriBuildRecord[] records,
        int[] perm,
        int start,
        int end,
        int depth,
        List<CyclesBvhNode> nodes)
    {
        int nodeIdx = nodes.Count;
        nodes.Add(default);

        Vector3 bMin = new(float.MaxValue);
        Vector3 bMax = new(float.MinValue);
        Vector3 cMin = new(float.MaxValue);
        Vector3 cMax = new(float.MinValue);

        for (int i = start; i < end; i++)
        {
            ref readonly var r = ref records[perm[i]];
            bMin = Vector3.Min(bMin, r.BMin);
            bMax = Vector3.Max(bMax, r.BMax);
            cMin = Vector3.Min(cMin, r.Centroid);
            cMax = Vector3.Max(cMax, r.Centroid);
        }

        int count = end - start;
        if (count <= MaxLeafTris || depth >= MaxDepth)
        {
            nodes[nodeIdx] = new CyclesBvhNode
            {
                BoundsMin = bMin,
                BoundsMax = bMax,
                LeftFirst = start,
                TriCount = count,
            };
            return nodeIdx;
        }

        // Binned SAH across all 3 axes
        int bestAxis = -1;
        float bestSplitPos = 0f;
        float parentArea = SurfaceArea(bMin, bMax);
        float bestCost = count * parentArea; // cost of making a leaf (traversal=0 vs intersection cost)

        Span<SahBin> bins = stackalloc SahBin[NumBins];
        Span<Vector3> leftMin = stackalloc Vector3[NumBins - 1];
        Span<Vector3> leftMax = stackalloc Vector3[NumBins - 1];
        Span<int> leftCount = stackalloc int[NumBins - 1];
        Span<Vector3> rightMin = stackalloc Vector3[NumBins - 1];
        Span<Vector3> rightMax = stackalloc Vector3[NumBins - 1];
        Span<int> rightCount = stackalloc int[NumBins - 1];

        for (int axis = 0; axis < 3; axis++)
        {
            float cLo = GetAxis(cMin, axis);
            float cHi = GetAxis(cMax, axis);
            if (cHi - cLo < 1e-6f) continue;

            for (int b = 0; b < NumBins; b++)
            {
                bins[b].BMin = new Vector3(float.MaxValue);
                bins[b].BMax = new Vector3(float.MinValue);
                bins[b].Count = 0;
            }

            float scale = NumBins / (cHi - cLo);
            for (int i = start; i < end; i++)
            {
                ref readonly var r = ref records[perm[i]];
                int binIdx = (int)((GetAxis(r.Centroid, axis) - cLo) * scale);
                if (binIdx >= NumBins) binIdx = NumBins - 1;
                if (binIdx < 0) binIdx = 0;
                bins[binIdx].Count++;
                bins[binIdx].BMin = Vector3.Min(bins[binIdx].BMin, r.BMin);
                bins[binIdx].BMax = Vector3.Max(bins[binIdx].BMax, r.BMax);
            }

            Vector3 lMin = new(float.MaxValue), lMax = new(float.MinValue);
            int lSum = 0;
            for (int b = 0; b < NumBins - 1; b++)
            {
                lSum += bins[b].Count;
                if (bins[b].Count > 0)
                {
                    lMin = Vector3.Min(lMin, bins[b].BMin);
                    lMax = Vector3.Max(lMax, bins[b].BMax);
                }
                leftCount[b] = lSum;
                leftMin[b] = lMin;
                leftMax[b] = lMax;
            }

            Vector3 rMin = new(float.MaxValue), rMax = new(float.MinValue);
            int rSum = 0;
            for (int b = NumBins - 1; b >= 1; b--)
            {
                rSum += bins[b].Count;
                if (bins[b].Count > 0)
                {
                    rMin = Vector3.Min(rMin, bins[b].BMin);
                    rMax = Vector3.Max(rMax, bins[b].BMax);
                }
                rightCount[b - 1] = rSum;
                rightMin[b - 1] = rMin;
                rightMax[b - 1] = rMax;
            }

            float binWidth = (cHi - cLo) / NumBins;
            for (int b = 0; b < NumBins - 1; b++)
            {
                if (leftCount[b] == 0 || rightCount[b] == 0) continue;
                float cost = parentArea * 0.125f
                           + leftCount[b] * SurfaceArea(leftMin[b], leftMax[b])
                           + rightCount[b] * SurfaceArea(rightMin[b], rightMax[b]);
                if (cost < bestCost)
                {
                    bestCost = cost;
                    bestAxis = axis;
                    bestSplitPos = cLo + (b + 1) * binWidth;
                }
            }
        }

        int mid;
        if (bestAxis >= 0)
        {
            mid = PartitionBlas(records, perm, start, end, bestAxis, bestSplitPos);
        }
        else
        {
            // Fallback: longest centroid extent median split
            Vector3 ext = cMax - cMin;
            int fallbackAxis = ext.X >= ext.Y && ext.X >= ext.Z ? 0 : (ext.Y >= ext.Z ? 1 : 2);
            float midPos = 0.5f * (GetAxis(cMin, fallbackAxis) + GetAxis(cMax, fallbackAxis));
            mid = PartitionBlas(records, perm, start, end, fallbackAxis, midPos);
        }

        if (mid <= start || mid >= end)
        {
            mid = start + count / 2;
        }

        // Preorder layout so RightChild = LeftChild + subtree size? Wait:
        // If we want Right = Left + 1? Wait: if LeftFirst = leftChild, how do we know RightChild?
        // In 32-byte CyclesBvhNode without RightChild field: if LeftChild = nodeIdx + 1, we need RightChild!
        // Wait: LeftChild is ALWAYS nodeIdx + 1 in depth-first preorder! So LeftFirst stores RIGHT child index!
        // Let's double check:
        // If LeftFirst = rightChildIdx (when TriCount == 0), then Left child is ALWAYS (curNodeIdx + 1),
        // and Right child is LeftFirst! Zero extra bytes needed!
        int leftIdx = BuildBlasNode(records, perm, start, mid, depth + 1, nodes);
        int rightIdx = BuildBlasNode(records, perm, mid, end, depth + 1, nodes);
        // leftIdx is guaranteed == nodeIdx + 1
        nodes[nodeIdx] = new CyclesBvhNode
        {
            BoundsMin = bMin,
            BoundsMax = bMax,
            LeftFirst = rightIdx,
            TriCount = 0,
        };
        _ = leftIdx;
        return nodeIdx;
    }

    private static int PartitionBlas(TriBuildRecord[] records, int[] perm, int start, int end, int axis, float splitPos)
    {
        int i = start;
        int j = end - 1;
        while (i <= j)
        {
            if (GetAxis(records[perm[i]].Centroid, axis) < splitPos)
            {
                i++;
            }
            else
            {
                (perm[i], perm[j]) = (perm[j], perm[i]);
                j--;
            }
        }
        return i;
    }

    public static (CyclesBvhNode[] Nodes, CyclesInstance[] OrderedInstances, int RootNode) BuildTlas(
        CyclesInstance[] instances)
    {
        if (instances.Length == 0)
        {
            return (
                new[]
                {
                    new CyclesBvhNode
                    {
                        BoundsMin = Vector3.Zero,
                        BoundsMax = Vector3.Zero,
                        LeftFirst = 0,
                        TriCount = 0,
                    }
                },
                Array.Empty<CyclesInstance>(),
                -1);
        }

        var recs = new TlasBuildRecord[instances.Length];
        var perm = new int[instances.Length];
        for (int i = 0; i < instances.Length; i++)
        {
            perm[i] = i;
            recs[i] = new TlasBuildRecord
            {
                BMin = instances[i].WorldBoundsMin,
                BMax = instances[i].WorldBoundsMax,
                Centroid = (instances[i].WorldBoundsMin + instances[i].WorldBoundsMax) * 0.5f,
                OrigIndex = i,
            };
        }

        var nodes = new List<CyclesBvhNode>(Math.Max(8, instances.Length * 2));
        BuildTlasNode(recs, perm, 0, recs.Length, 0, nodes);

        var ordered = new CyclesInstance[instances.Length];
        for (int i = 0; i < perm.Length; i++)
            ordered[i] = instances[perm[i]];

        return (nodes.ToArray(), ordered, 0);
    }

    private static int BuildTlasNode(
        TlasBuildRecord[] recs,
        int[] perm,
        int start,
        int end,
        int depth,
        List<CyclesBvhNode> nodes)
    {
        int nodeIdx = nodes.Count;
        nodes.Add(default);

        Vector3 bMin = new(float.MaxValue);
        Vector3 bMax = new(float.MinValue);
        Vector3 cMin = new(float.MaxValue);
        Vector3 cMax = new(float.MinValue);

        for (int i = start; i < end; i++)
        {
            ref readonly var r = ref recs[perm[i]];
            bMin = Vector3.Min(bMin, r.BMin);
            bMax = Vector3.Max(bMax, r.BMax);
            cMin = Vector3.Min(cMin, r.Centroid);
            cMax = Vector3.Max(cMax, r.Centroid);
        }

        int count = end - start;
        if (count <= 1 || depth >= MaxTlasDepth)
        {
            nodes[nodeIdx] = new CyclesBvhNode
            {
                BoundsMin = bMin,
                BoundsMax = bMax,
                LeftFirst = start,
                TriCount = count,
            };
            return nodeIdx;
        }

        Vector3 ext = cMax - cMin;
        int axis = ext.X >= ext.Y && ext.X >= ext.Z ? 0 : (ext.Y >= ext.Z ? 1 : 2);
        float splitPos = 0.5f * (GetAxis(cMin, axis) + GetAxis(cMax, axis));

        int mid;
        if (ext.LengthSquared() < 1e-10f)
        {
            mid = start + count / 2;
        }
        else
        {
            int i = start;
            int j = end - 1;
            while (i <= j)
            {
                if (GetAxis(recs[perm[i]].Centroid, axis) < splitPos)
                    i++;
                else
                {
                    (perm[i], perm[j]) = (perm[j], perm[i]);
                    j--;
                }
            }
            mid = i;
            if (mid <= start || mid >= end)
                mid = start + count / 2;
        }

        int leftIdx = BuildTlasNode(recs, perm, start, mid, depth + 1, nodes);
        int rightIdx = BuildTlasNode(recs, perm, mid, end, depth + 1, nodes);
        nodes[nodeIdx] = new CyclesBvhNode
        {
            BoundsMin = bMin,
            BoundsMax = bMax,
            LeftFirst = rightIdx, // left child is always nodeIdx + 1
            TriCount = 0,
        };
        _ = leftIdx;
        return nodeIdx;
    }

    private static float GetAxis(in Vector3 v, int axis) => axis switch
    {
        0 => v.X,
        1 => v.Y,
        _ => v.Z,
    };

    private static float SurfaceArea(in Vector3 bMin, in Vector3 bMax)
    {
        Vector3 d = Vector3.Max(bMax - bMin, Vector3.Zero);
        return 2f * (d.X * d.Y + d.Y * d.Z + d.Z * d.X);
    }

    /// <summary>
    /// CPU 単体検証用 BLAS BVH レイ交差 (Möller-Trumbore)。
    /// HLSL と完全に同一のルール（左子 = nodeIdx + 1, 右子 = node.LeftFirst）で走査する。
    /// </summary>
    internal static bool CpuIntersectBlas(
        CyclesBlas blas,
        in Vector3 origin,
        in Vector3 dir,
        float tMax,
        out float hitT,
        out int hitTriIdx,
        out float hitU,
        out float hitV)
    {
        hitT = tMax;
        hitTriIdx = -1;
        hitU = 0f;
        hitV = 0f;
        if (blas.TriCount == 0 || blas.Nodes.Length == 0)
            return false;

        Vector3 invDir = new(
            MathF.Abs(dir.X) > 1e-8f ? 1f / dir.X : (dir.X >= 0f ? 1e8f : -1e8f),
            MathF.Abs(dir.Y) > 1e-8f ? 1f / dir.Y : (dir.Y >= 0f ? 1e8f : -1e8f),
            MathF.Abs(dir.Z) > 1e-8f ? 1f / dir.Z : (dir.Z >= 0f ? 1e8f : -1e8f));

        Span<int> stack = stackalloc int[64];
        int sp = 0;
        int cur = 0;

        while (true)
        {
            ref readonly var node = ref blas.Nodes[cur];
            if (node.TriCount > 0)
            {
                for (int t = 0; t < node.TriCount; t++)
                {
                    int triIdx = node.LeftFirst + t;
                    ref readonly var tri = ref blas.TriPos[triIdx];
                    Vector3 pvec = Vector3.Cross(dir, tri.E2);
                    float det = Vector3.Dot(tri.E1, pvec);
                    if (MathF.Abs(det) < 1e-8f) continue;
                    float invDet = 1f / det;
                    Vector3 tvec = origin - tri.P0;
                    float u = Vector3.Dot(tvec, pvec) * invDet;
                    if (u < 0f || u > 1f) continue;
                    Vector3 qvec = Vector3.Cross(tvec, tri.E1);
                    float v = Vector3.Dot(dir, qvec) * invDet;
                    if (v < 0f || u + v > 1f) continue;
                    float dist = Vector3.Dot(tri.E2, qvec) * invDet;
                    if (dist > 1e-5f && dist < hitT)
                    {
                        hitT = dist;
                        hitTriIdx = triIdx;
                        hitU = u;
                        hitV = v;
                    }
                }
                if (sp == 0) break;
                cur = stack[--sp];
            }
            else
            {
                int left = cur + 1;
                int right = node.LeftFirst;
                float tLeft = RayAabb(origin, invDir, blas.Nodes[left].BoundsMin, blas.Nodes[left].BoundsMax, hitT);
                float tRight = RayAabb(origin, invDir, blas.Nodes[right].BoundsMin, blas.Nodes[right].BoundsMax, hitT);

                bool hitL = tLeft < float.MaxValue;
                bool hitR = tRight < float.MaxValue;
                if (hitL && hitR)
                {
                    if (tLeft <= tRight)
                    {
                        stack[sp++] = right;
                        cur = left;
                    }
                    else
                    {
                        stack[sp++] = left;
                        cur = right;
                    }
                }
                else if (hitL)
                {
                    cur = left;
                }
                else if (hitR)
                {
                    cur = right;
                }
                else
                {
                    if (sp == 0) break;
                    cur = stack[--sp];
                }
            }
        }

        return hitTriIdx >= 0;
    }

    private static float RayAabb(in Vector3 origin, in Vector3 invDir, in Vector3 bMin, in Vector3 bMax, float tMax)
    {
        Vector3 t0 = (bMin - origin) * invDir;
        Vector3 t1 = (bMax - origin) * invDir;
        Vector3 tMin = Vector3.Min(t0, t1);
        Vector3 tMaxV = Vector3.Max(t0, t1);
        float enter = MathF.Max(MathF.Max(tMin.X, tMin.Y), MathF.Max(tMin.Z, 0f));
        float exit = MathF.Min(MathF.Min(tMaxV.X, tMaxV.Y), MathF.Min(tMaxV.Z, tMax));
        return enter <= exit ? enter : float.MaxValue;
    }
}
