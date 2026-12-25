using System;
using System.ComponentModel.DataAnnotations;
using System.Numerics;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.MeshDeform;

public enum D3DLatticeInterpolation
{
    [Display(Name = "線形 (Linear)")]
    Linear = 0,

    [Display(Name = "滑らか (Catmull-Rom)")]
    CatmullRom = 1,

    [Display(Name = "Bスプライン (B-Spline)")]
    BSpline = 2,
}

public struct Lattice3DData
{
    public int CountX;
    public int CountY;
    public int CountZ;
    public D3DLatticeInterpolation Interpolation;
    public float Strength;
    public Vector3[] OffsetsPct;
}

/// <summary>
/// 3D ラティス（FFD）制御点グリッドの補間・リサンプリング・配列変換ヘルパー。
/// 座標系は UI / YMM4 準拠 (+X=右, +Y=下, +Z=手前)。
/// </summary>
public static class Lattice3DSolver
{
    public static int Index(int ix, int iy, int iz, int cx, int cy)
        => (iz * cy + iy) * cx + ix;

    public static bool HasAnyNonZeroOffset(in Lattice3DData data)
    {
        if (data.Strength <= 1e-6f || data.OffsetsPct == null || data.OffsetsPct.Length == 0)
            return false;

        int expected = data.CountX * data.CountY * Math.Max(1, data.CountZ);
        int limit = Math.Min(expected, data.OffsetsPct.Length);
        for (int i = 0; i < limit; i++)
        {
            if (data.OffsetsPct[i].LengthSquared() > 1e-8f)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 正規化座標 (u, v, w ∈ [0,1]) における変位比率 (offsetPct / 100f * Strength) を評価する。
    /// </summary>
    public static Vector3 EvaluateDisplacementFraction(in Lattice3DData data, float u, float v, float w)
    {
        if (data.Strength <= 1e-6f || data.OffsetsPct == null)
            return Vector3.Zero;

        int cx = Math.Max(2, data.CountX);
        int cy = Math.Max(2, data.CountY);
        int cz = Math.Max(1, data.CountZ);
        int total = cx * cy * cz;
        if (data.OffsetsPct.Length < total)
            return Vector3.Zero;

        u = Math.Clamp(u, 0f, 1f);
        v = Math.Clamp(v, 0f, 1f);
        w = Math.Clamp(w, 0f, 1f);

        Span<int> ix = stackalloc int[4];
        Span<float> wx = stackalloc float[4];
        int kx = ComputeAxisWeights(u, cx, data.Interpolation, ix, wx);

        Span<int> iy = stackalloc int[4];
        Span<float> wy = stackalloc float[4];
        int ky = ComputeAxisWeights(v, cy, data.Interpolation, iy, wy);

        Span<int> iz = stackalloc int[4];
        Span<float> wz = stackalloc float[4];
        int kz;
        if (cz <= 1)
        {
            iz[0] = 0;
            wz[0] = 1f;
            kz = 1;
        }
        else
        {
            kz = ComputeAxisWeights(w, cz, data.Interpolation, iz, wz);
        }

        Vector3 sum = Vector3.Zero;
        for (int a = 0; a < kz; a++)
        {
            int sliceBase = iz[a] * cy * cx;
            float wza = wz[a];
            for (int b = 0; b < ky; b++)
            {
                int rowBase = sliceBase + iy[b] * cx;
                float wyz = wza * wy[b];
                for (int c = 0; c < kx; c++)
                {
                    sum += data.OffsetsPct[rowBase + ix[c]] * (wyz * wx[c]);
                }
            }
        }

        return sum * (0.01f * data.Strength);
    }

    private static int ComputeAxisWeights(
        float t,
        int count,
        D3DLatticeInterpolation interp,
        Span<int> outIndices,
        Span<float> outWeights)
    {
        if (count <= 1)
        {
            outIndices[0] = 0;
            outWeights[0] = 1f;
            return 1;
        }

        float scaled = Math.Clamp(t, 0f, 1f) * (count - 1);
        int seg = Math.Min((int)MathF.Floor(scaled), count - 2);
        float f = scaled - seg;

        if (interp == D3DLatticeInterpolation.Linear || (interp == D3DLatticeInterpolation.CatmullRom && count == 2))
        {
            outIndices[0] = seg;
            outIndices[1] = seg + 1;
            outWeights[0] = 1f - f;
            outWeights[1] = f;
            return 2;
        }

        float f2 = f * f;
        float f3 = f2 * f;

        if (interp == D3DLatticeInterpolation.BSpline)
        {
            int i0 = Math.Clamp(seg - 1, 0, count - 1);
            int i1 = seg;
            int i2 = seg + 1;
            int i3 = Math.Clamp(seg + 2, 0, count - 1);
            float omf = 1f - f;

            outIndices[0] = i0;
            outIndices[1] = i1;
            outIndices[2] = i2;
            outIndices[3] = i3;
            outWeights[0] = (omf * omf * omf) / 6f;
            outWeights[1] = (3f * f3 - 6f * f2 + 4f) / 6f;
            outWeights[2] = (-3f * f3 + 3f * f2 + 3f * f + 1f) / 6f;
            outWeights[3] = f3 / 6f;
            return 4;
        }

        // Catmull-Rom with reflected phantom endpoints at boundaries: P[-1] = 2*P[0] - P[1]
        // Exact interpolation at control points while avoiding boundary flattening.
        float c0 = 0.5f * (-f + 2f * f2 - f3);
        float c1 = 0.5f * (2f - 5f * f2 + 3f * f3);
        float c2 = 0.5f * (f + 4f * f2 - 3f * f3);
        float c3 = 0.5f * (-f2 + f3);

        if (seg == 0)
        {
            // Phantom i0 = 2*P[0] - P[1] folds c0 into idx0 (+2*c0) and idx1 (-c0)
            outIndices[0] = 0;
            outIndices[1] = 1;
            outIndices[2] = Math.Min(2, count - 1);
            outWeights[0] = c1 + 2f * c0;
            outWeights[1] = c2 - c0;
            outWeights[2] = c3;
            return 3;
        }

        if (seg == count - 2)
        {
            // Phantom i3 = 2*P[count-1] - P[count-2]
            outIndices[0] = count - 3;
            outIndices[1] = count - 2;
            outIndices[2] = count - 1;
            outWeights[0] = c0;
            outWeights[1] = c1 - c3;
            outWeights[2] = c2 + 2f * c3;
            return 3;
        }

        outIndices[0] = seg - 1;
        outIndices[1] = seg;
        outIndices[2] = seg + 1;
        outIndices[3] = seg + 2;
        outWeights[0] = c0;
        outWeights[1] = c1;
        outWeights[2] = c2;
        outWeights[3] = c3;
        return 4;
    }

    public static Vector3[] ResampleOffsets(
        int oldCx, int oldCy, int oldCz,
        Vector3[] oldOffsets,
        int newCx, int newCy, int newCz)
    {
        newCx = Math.Max(2, newCx);
        newCy = Math.Max(2, newCy);
        newCz = Math.Max(1, newCz);

        var result = new Vector3[newCx * newCy * newCz];
        if (oldCx < 2 || oldCy < 2 || oldCz < 1 || oldOffsets.Length < oldCx * oldCy * oldCz)
            return result;

        var src = new Lattice3DData
        {
            CountX = oldCx,
            CountY = oldCy,
            CountZ = oldCz,
            Interpolation = D3DLatticeInterpolation.Linear,
            Strength = 1f,
            OffsetsPct = oldOffsets,
        };

        for (int iz = 0; iz < newCz; iz++)
        {
            float w = newCz <= 1 ? 0.5f : (float)iz / (newCz - 1);
            for (int iy = 0; iy < newCy; iy++)
            {
                float v = (float)iy / (newCy - 1);
                for (int ix = 0; ix < newCx; ix++)
                {
                    float u = (float)ix / (newCx - 1);
                    result[Index(ix, iy, iz, newCx, newCy)] =
                        EvaluateDisplacementFraction(in src, u, v, w) * 100f;
                }
            }
        }
        return result;
    }

    public static float[] FlattenOffsets(Vector3[] offsets)
    {
        var arr = new float[offsets.Length * 3];
        for (int i = 0; i < offsets.Length; i++)
        {
            arr[i * 3] = offsets[i].X;
            arr[i * 3 + 1] = offsets[i].Y;
            arr[i * 3 + 2] = offsets[i].Z;
        }
        return arr;
    }

    public static Vector3[] UnflattenOffsets(float[]? flat, int expectedCount)
    {
        var result = new Vector3[Math.Max(0, expectedCount)];
        if (flat == null || flat.Length == 0) return result;
        int n = Math.Min(result.Length, flat.Length / 3);
        for (int i = 0; i < n; i++)
            result[i] = new Vector3(flat[i * 3], flat[i * 3 + 1], flat[i * 3 + 2]);
        return result;
    }
}
