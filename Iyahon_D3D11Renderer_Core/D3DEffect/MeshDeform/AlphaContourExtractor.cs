using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.MeshDeform;

/// <summary>
/// GPU 上の入力テクスチャからアルファ輪郭をダウンサンプル抽出し、
/// Marching Squares + Douglas-Peucker で閉ポリライン群 (UV空間 0..1) を生成する。
/// </summary>
internal sealed class AlphaContourExtractor : IDisposable
{
    private const int MaxGridDim = 200;
    private const int MinGridDim = 16;

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtractCb
    {
        public int OutW;
        public int OutH;
        public int _pad0;
        public int _pad1;
    }

    // ASCII only for D3DCompile compatibility
    internal const string ComputeShaderSource = @"
cbuffer ExtractCb : register(b0)
{
    int OutW;
    int OutH;
    int _pad0;
    int _pad1;
};

Texture2D<float4> gSrc : register(t0);
RWTexture2D<unorm float> gDst : register(u0);
SamplerState gSamp : register(s0);

[numthreads(8, 8, 1)]
void CS_ExtractAlpha(uint3 id : SV_DispatchThreadID)
{
    if ((int)id.x >= OutW || (int)id.y >= OutH)
        return;
    float2 uv = (float2(id.xy) + 0.5) / float2(OutW, OutH);
    gDst[id.xy] = gSrc.SampleLevel(gSamp, uv, 0).a;
}
";

    private IntPtr _devicePtr;
    private ID3D11ComputeShader? _cs;
    private ID3D11Buffer? _cb;
    private ID3D11SamplerState? _sampler;
    private ID3D11Texture2D? _uavTex;
    private ID3D11UnorderedAccessView? _uav;
    private ID3D11Texture2D? _stagingTex;
    private int _allocW;
    private int _allocH;
    private byte[] _alphaBuffer = Array.Empty<byte>();

    private IntPtr _lastSrvPtr;
    private long _lastFrameSeq;
    private bool _hasValidCache;
    private int _lastTexW;
    private int _lastTexH;
    private float _lastThreshold = -1f;
    private ulong _lastHash;
    private List<List<Vector2>> _cachedLoops = new();

    public int LastGridWidth { get; private set; }
    public int LastGridHeight { get; private set; }

    public unsafe IReadOnlyList<List<Vector2>> ExtractContours(
        ID3D11Device device,
        ID3D11DeviceContext ctx,
        ID3D11ShaderResourceView inputSrv,
        int texW,
        int texH,
        float alphaThreshold,
        bool reuseLastIfSameSrv,
        out ulong contourHash,
        long frameSequenceId = 0)
    {
        ComputeGridSize(texW, texH, out int gw, out int gh);
        LastGridWidth = gw;
        LastGridHeight = gh;

        bool canReuseFrame = reuseLastIfSameSrv || (frameSequenceId != 0 && frameSequenceId == _lastFrameSeq);
        if (canReuseFrame &&
            _hasValidCache &&
            _lastSrvPtr == inputSrv.NativePointer &&
            _lastTexW == texW &&
            _lastTexH == texH &&
            MathF.Abs(_lastThreshold - alphaThreshold) < 1e-4f)
        {
            contourHash = _lastHash;
            return _cachedLoops;
        }

        EnsureDeviceResources(device, gw, gh);
        if (_cs == null || _uav == null || _uavTex == null || _stagingTex == null || _cb == null || _sampler == null)
        {
            contourHash = 0;
            return Array.Empty<List<Vector2>>();
        }

        var cb = new ExtractCb { OutW = gw, OutH = gh };
        ctx.UpdateSubresource(in cb, _cb);

        ctx.CSSetShader(_cs);
        ctx.CSSetConstantBuffer(0, _cb);
        ctx.CSSetShaderResource(0, inputSrv);
        ctx.CSSetSampler(0, _sampler);
        ctx.CSSetUnorderedAccessView(0, _uav);
        ctx.Dispatch((gw + 7) / 8, (gh + 7) / 8, 1);

        ctx.CSSetUnorderedAccessView(0, null!);
        ctx.CSSetShaderResource(0, null!);
        ctx.CSSetSampler(0, null!);
        ctx.CSSetConstantBuffer(0, null!);
        ctx.CSSetShader(null!);

        ctx.CopyResource(_stagingTex, _uavTex);

        int byteCount = gw * gh;
        if (_alphaBuffer.Length != byteCount)
            _alphaBuffer = new byte[byteCount];

        ctx.Map(_stagingTex, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mapped);
        try
        {
            byte* srcBase = (byte*)mapped.DataPointer.ToPointer();
            int pitch = (int)mapped.RowPitch;
            for (int y = 0; y < gh; y++)
            {
                new ReadOnlySpan<byte>(srcBase + y * pitch, gw).CopyTo(_alphaBuffer.AsSpan(y * gw, gw));
            }
        }
        finally
        {
            ctx.Unmap(_stagingTex, 0);
        }

        ulong hash = ComputeAlphaHash(_alphaBuffer, gw, gh, alphaThreshold);
        _lastSrvPtr = inputSrv.NativePointer;
        _lastFrameSeq = frameSequenceId;
        _lastTexW = texW;
        _lastTexH = texH;
        _lastThreshold = alphaThreshold;

        if (hash == _lastHash && _hasValidCache)
        {
            contourHash = hash;
            return _cachedLoops;
        }

        _cachedLoops = ExtractContoursFromAlpha(_alphaBuffer, gw, gh, alphaThreshold);
        _hasValidCache = true;
        _lastHash = hash;
        contourHash = hash;
        return _cachedLoops;
    }

    public static void ComputeGridSize(int texW, int texH, out int gw, out int gh)
    {
        int w = Math.Max(1, texW);
        int h = Math.Max(1, texH);
        if (w >= h)
        {
            gw = Math.Clamp(w, MinGridDim, MaxGridDim);
            gh = Math.Clamp((int)MathF.Round((float)gw * h / w), MinGridDim, MaxGridDim);
        }
        else
        {
            gh = Math.Clamp(h, MinGridDim, MaxGridDim);
            gw = Math.Clamp((int)MathF.Round((float)gh * w / h), MinGridDim, MaxGridDim);
        }
    }

    private static ulong ComputeAlphaHash(byte[] alpha, int gw, int gh, float threshold)
    {
        const ulong OffsetBasis = 14695981039346656037UL;
        const ulong Prime = 1099511628211UL;
        ulong h = OffsetBasis;
        h = (h ^ (uint)gw) * Prime;
        h = (h ^ (uint)gh) * Prime;
        h = (h ^ (uint)BitConverter.SingleToInt32Bits(threshold)) * Prime;
        for (int i = 0; i < alpha.Length; i++)
        {
            h ^= alpha[i];
            h *= Prime;
        }
        return h;
    }

    private void EnsureDeviceResources(ID3D11Device device, int gw, int gh)
    {
        if (_devicePtr != device.NativePointer)
        {
            Dispose();
            var csBytes = ShaderBytecodeCache.GetOrCompile(
                "AlphaContour_CS", ComputeShaderSource, "CS_ExtractAlpha", "cs_5_0", "alpha_contour_cs");
            if (csBytes == null)
                return;

            _cs = device.CreateComputeShader(csBytes);
            _cb = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<ExtractCb>(), BindFlags.ConstantBuffer));
            _sampler = device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                ComparisonFunction = ComparisonFunction.Always,
                MaxLOD = float.MaxValue,
            });
            _devicePtr = device.NativePointer;
        }

        if (_uavTex == null || _allocW != gw || _allocH != gh)
        {
            _uav?.Dispose(); _uav = null;
            _uavTex?.Dispose(); _uavTex = null;
            _stagingTex?.Dispose(); _stagingTex = null;

            _uavTex = device.CreateTexture2D(new Texture2DDescription
            {
                Width = gw,
                Height = gh,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.UnorderedAccess,
            });
            _uav = device.CreateUnorderedAccessView(_uavTex);

            _stagingTex = device.CreateTexture2D(new Texture2DDescription
            {
                Width = gw,
                Height = gh,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                CPUAccessFlags = CpuAccessFlags.Read,
                BindFlags = BindFlags.None,
            });

            _allocW = gw;
            _allocH = gh;
        }
    }

    private readonly struct Segment
    {
        public readonly Vector2 A;
        public readonly Vector2 B;
        public Segment(Vector2 a, Vector2 b) { A = a; B = b; }
    }

    /// <summary>
    /// R8 グリッドから閉輪郭ポリライン群 (UV 0..1) を抽出する純CPUメソッド。
    /// 外側法線が UV (Y下向き) 基準で (+dy, -dx) となる向きに各線分を整列する。
    /// </summary>
    public static List<List<Vector2>> ExtractContoursFromAlpha(
        ReadOnlySpan<byte> alpha,
        int gridW,
        int gridH,
        float alphaThreshold)
    {
        if (gridW <= 0 || gridH <= 0 || alpha.Length < gridW * gridH)
            return new List<List<Vector2>>();

        float thresh = Math.Clamp(alphaThreshold, 0.01f, 0.99f);
        float invW = 1f / gridW;
        float invH = 1f / gridH;

        static float SampleCell(ReadOnlySpan<byte> src, int w, int h, int x, int y)
        {
            if ((uint)x >= (uint)w || (uint)y >= (uint)h)
                return 0f;
            return src[y * w + x] * (1f / 255f);
        }

        Vector2 GridPoint(float gx, float gy) =>
            new(Math.Clamp((gx + 0.5f) * invW, 0f, 1f),
                Math.Clamp((gy + 0.5f) * invH, 0f, 1f));

        static float EdgeFrac(float a, float b, float t)
        {
            float denom = b - a;
            if (MathF.Abs(denom) < 1e-5f) return 0.5f;
            return Math.Clamp((t - a) / denom, 0.02f, 0.98f);
        }

        var segments = new List<Segment>(gridW + gridH);

        // 1セル分のゼロパディングを含め [-1..gridW-1] × [-1..gridH-1] を走査
        for (int cy = -1; cy < gridH; cy++)
        {
            for (int cx = -1; cx < gridW; cx++)
            {
                float a0 = SampleCell(alpha, gridW, gridH, cx, cy);         // TL (0)
                float a1 = SampleCell(alpha, gridW, gridH, cx + 1, cy);     // TR (1)
                float a2 = SampleCell(alpha, gridW, gridH, cx + 1, cy + 1); // BR (2)
                float a3 = SampleCell(alpha, gridW, gridH, cx, cy + 1);     // BL (3)

                int mask = (a0 > thresh ? 1 : 0)
                         | (a1 > thresh ? 2 : 0)
                         | (a2 > thresh ? 4 : 0)
                         | (a3 > thresh ? 8 : 0);

                if (mask == 0 || mask == 15) continue;

                Vector2 E0() => GridPoint(cx + EdgeFrac(a0, a1, thresh), cy);         // Top
                Vector2 E1() => GridPoint(cx + 1, cy + EdgeFrac(a1, a2, thresh));     // Right
                Vector2 E2() => GridPoint(cx + EdgeFrac(a3, a2, thresh), cy + 1);     // Bottom
                Vector2 E3() => GridPoint(cx, cy + EdgeFrac(a0, a3, thresh));         // Left

                // 向き規則: UV (X右, Y下) 空間で (+dy, -dx) が外側(低アルファ側)を指す向き
                void Emit(Vector2 p0, Vector2 p1, float refX, float refY, bool refInside)
                {
                    Vector2 d = p1 - p0;
                    if (d.LengthSquared() < 1e-12f) return;
                    Vector2 mid = (p0 + p1) * 0.5f;
                    Vector2 corner = GridPoint(refX, refY);
                    Vector2 outHint = new(d.Y, -d.X);
                    float dot = Vector2.Dot(corner - mid, outHint);
                    // refInside == true なら corner は内側なので dot < 0 のとき正しい向き
                    bool flip = refInside ? (dot > 0f) : (dot < 0f);
                    segments.Add(flip ? new Segment(p1, p0) : new Segment(p0, p1));
                }

                switch (mask)
                {
                    case 1: Emit(E0(), E3(), cx, cy, true); break;
                    case 2: Emit(E1(), E0(), cx + 1, cy, true); break;
                    case 3: Emit(E1(), E3(), cx, cy, true); break;
                    case 4: Emit(E2(), E1(), cx + 1, cy + 1, true); break;
                    case 5:
                        if (0.25f * (a0 + a1 + a2 + a3) > thresh)
                        {
                            Emit(E0(), E1(), cx + 1, cy, false);
                            Emit(E2(), E3(), cx, cy + 1, false);
                        }
                        else
                        {
                            Emit(E0(), E3(), cx, cy, true);
                            Emit(E2(), E1(), cx + 1, cy + 1, true);
                        }
                        break;
                    case 6: Emit(E2(), E0(), cx + 1, cy, true); break;
                    case 7: Emit(E2(), E3(), cx, cy + 1, false); break;
                    case 8: Emit(E3(), E2(), cx, cy + 1, true); break;
                    case 9: Emit(E0(), E2(), cx, cy, true); break;
                    case 10:
                        if (0.25f * (a0 + a1 + a2 + a3) > thresh)
                        {
                            Emit(E3(), E0(), cx, cy, false);
                            Emit(E1(), E2(), cx + 1, cy + 1, false);
                        }
                        else
                        {
                            Emit(E1(), E0(), cx + 1, cy, true);
                            Emit(E3(), E2(), cx, cy + 1, true);
                        }
                        break;
                    case 11: Emit(E1(), E2(), cx + 1, cy + 1, false); break;
                    case 12: Emit(E3(), E1(), cx, cy + 1, true); break;
                    case 13: Emit(E0(), E1(), cx + 1, cy, false); break;
                    case 14: Emit(E3(), E0(), cx, cy, false); break;
                }
            }
        }

        if (segments.Count == 0)
            return new List<List<Vector2>>();

        var rawLoops = ChainSegments(segments);
        if (rawLoops.Count == 0)
            return rawLoops;

        int maxDim = Math.Max(gridW, gridH);
        float[] tolerances = { 0.30f / maxDim, 0.60f / maxDim, 1.10f / maxDim, 1.80f / maxDim };
        for (int ti = 0; ti < tolerances.Length; ti++)
        {
            var simplified = new List<List<Vector2>>(rawLoops.Count);
            int totalPts = 0;
            for (int li = 0; li < rawLoops.Count; li++)
            {
                var loop = SimplifyClosedLoop(rawLoops[li], tolerances[ti]);
                if (loop.Count >= 3)
                {
                    simplified.Add(loop);
                    totalPts += loop.Count;
                }
            }
            if (totalPts <= 2000 || ti == tolerances.Length - 1)
                return simplified;
        }

        return rawLoops;
    }

    private static List<List<Vector2>> ChainSegments(List<Segment> segments)
    {
        static long KeyOf(Vector2 p)
        {
            long ix = (long)MathF.Round(p.X * 65536f);
            long iy = (long)MathF.Round(p.Y * 65536f);
            return (ix << 32) ^ (uint)iy;
        }

        var startBuckets = new Dictionary<long, Queue<int>>(segments.Count);
        for (int i = 0; i < segments.Count; i++)
        {
            long k = KeyOf(segments[i].A);
            if (!startBuckets.TryGetValue(k, out var q))
            {
                q = new Queue<int>();
                startBuckets[k] = q;
            }
            q.Enqueue(i);
        }

        var used = new bool[segments.Count];
        var loops = new List<List<Vector2>>();

        for (int i = 0; i < segments.Count; i++)
        {
            if (used[i]) continue;
            used[i] = true;

            var loop = new List<Vector2> { segments[i].A };
            Vector2 cur = segments[i].B;
            long startKey = KeyOf(segments[i].A);

            int safety = segments.Count + 4;
            while (safety-- > 0)
            {
                long curKey = KeyOf(cur);
                if (curKey == startKey && loop.Count >= 3)
                    break;

                loop.Add(cur);
                int nextIdx = -1;
                if (startBuckets.TryGetValue(curKey, out var q))
                {
                    while (q.Count > 0)
                    {
                        int cand = q.Dequeue();
                        if (!used[cand])
                        {
                            nextIdx = cand;
                            break;
                        }
                    }
                }

                if (nextIdx < 0)
                    break;

                used[nextIdx] = true;
                cur = segments[nextIdx].B;
            }

            if (loop.Count >= 3)
                loops.Add(loop);
        }

        return loops;
    }

    private static List<Vector2> SimplifyClosedLoop(List<Vector2> loop, float tol)
    {
        int n = loop.Count;
        if (n <= 4) return new List<Vector2>(loop);

        // 最も離れた2点を見つけて2つの開区間に分けて Douglas-Peucker
        int a = 0, b = n / 2;
        float bestD2 = -1f;
        Vector2 p0 = loop[0];
        for (int i = 1; i < n; i++)
        {
            float d2 = Vector2.DistanceSquared(p0, loop[i]);
            if (d2 > bestD2)
            {
                bestD2 = d2;
                b = i;
            }
        }

        var arc1 = new List<Vector2>(b - a + 1);
        for (int i = a; i <= b; i++) arc1.Add(loop[i]);

        var arc2 = new List<Vector2>(n - b + a + 1);
        for (int i = b; i < n; i++) arc2.Add(loop[i]);
        arc2.Add(loop[0]);

        var simp1 = DouglasPeuckerOpen(arc1, tol);
        var simp2 = DouglasPeuckerOpen(arc2, tol);

        var result = new List<Vector2>(simp1.Count + simp2.Count);
        for (int i = 0; i < simp1.Count - 1; i++) result.Add(simp1[i]);
        for (int i = 0; i < simp2.Count - 1; i++) result.Add(simp2[i]);

        if (result.Count < 3)
            return new List<Vector2>(loop);
        return result;
    }

    private static List<Vector2> DouglasPeuckerOpen(List<Vector2> pts, float tol)
    {
        int count = pts.Count;
        if (count <= 2) return new List<Vector2>(pts);

        var keep = new bool[count];
        keep[0] = true;
        keep[count - 1] = true;
        float tolSq = tol * tol;

        var stack = new Stack<(int start, int end)>();
        stack.Push((0, count - 1));

        while (stack.Count > 0)
        {
            var (start, end) = stack.Pop();
            if (end - start <= 1) continue;

            Vector2 a = pts[start];
            Vector2 b = pts[end];
            Vector2 ab = b - a;
            float abLenSq = ab.LengthSquared();

            int maxIdx = -1;
            float maxDistSq = -1f;
            for (int i = start + 1; i < end; i++)
            {
                float d2;
                if (abLenSq < 1e-12f)
                {
                    d2 = Vector2.DistanceSquared(pts[i], a);
                }
                else
                {
                    float t = Vector2.Dot(pts[i] - a, ab) / abLenSq;
                    Vector2 proj = a + ab * t;
                    d2 = Vector2.DistanceSquared(pts[i], proj);
                }
                if (d2 > maxDistSq)
                {
                    maxDistSq = d2;
                    maxIdx = i;
                }
            }

            if (maxIdx > start && maxDistSq > tolSq)
            {
                keep[maxIdx] = true;
                stack.Push((start, maxIdx));
                stack.Push((maxIdx, end));
            }
        }

        var outPts = new List<Vector2>(count);
        for (int i = 0; i < count; i++)
            if (keep[i]) outPts.Add(pts[i]);
        return outPts;
    }

    public void Dispose()
    {
        _uav?.Dispose(); _uav = null;
        _uavTex?.Dispose(); _uavTex = null;
        _stagingTex?.Dispose(); _stagingTex = null;
        _sampler?.Dispose(); _sampler = null;
        _cb?.Dispose(); _cb = null;
        _cs?.Dispose(); _cs = null;
        _allocW = 0;
        _allocH = 0;
        _lastSrvPtr = IntPtr.Zero;
        _lastFrameSeq = 0;
        _hasValidCache = false;
        _lastHash = 0;
        _cachedLoops.Clear();
        _devicePtr = IntPtr.Zero;
    }
}
