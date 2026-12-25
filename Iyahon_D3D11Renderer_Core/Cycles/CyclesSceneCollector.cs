using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using Iyahon_D3D11Renderer_Core.D3DEffect;
using Iyahon_D3D11Renderer_Core.D3DEffect.Effects;
using Iyahon_D3D11Renderer_Core.D3DEffect.MeshDeform;
using Iyahon_D3D11Renderer_Core.Lighting;
using Iyahon_D3D11Renderer_Core.Model3D;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modeling;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modifiers;
using Iyahon_D3D11Renderer_Core.Viewport3D.Shading;
using Vortice.Direct3D11;
using Vortice.DXGI;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Cycles;

internal readonly record struct CyclesBlasSpan(long GeometryId, int TriBaseOffset, int TriCount);

internal sealed class CyclesSceneData
{
    public CyclesBvhNode[] TlasNodes = Array.Empty<CyclesBvhNode>();
    public CyclesInstance[] Instances = Array.Empty<CyclesInstance>();
    public CyclesBvhNode[] BlasNodes = Array.Empty<CyclesBvhNode>();
    public CyclesTriPos[] TriPos = Array.Empty<CyclesTriPos>();
    public CyclesTriAttr[] TriAttr = Array.Empty<CyclesTriAttr>();
    public CyclesBlasSpan[] BlasSpans = Array.Empty<CyclesBlasSpan>();
    public CyclesMaterial[] Materials = Array.Empty<CyclesMaterial>();
    public CyclesLight[] Lights = Array.Empty<CyclesLight>();
    public CyclesEmissiveTri[] EmissiveTris = Array.Empty<CyclesEmissiveTri>();
    public int EmissiveTriCount;
    public float TotalEmissivePower;
    public int TlasRootNode;
    public ulong GeometrySignature;
    public bool GeometryChanged;
    public int TotalTriCount;
}

/// <summary>
/// 毎フレームの準備済みアイテム・光源・エフェクトを Cycles 用 2-Level BVH + マテリアル配列へ収集する。
/// </summary>
internal sealed class CyclesSceneCollector : IDisposable
{
    private const int MaxCachedBlas = 256;
    private const int MaxEmissiveTris = 4096;

    private readonly struct BlasKey : IEquatable<BlasKey>
    {
        public readonly IntPtr DevicePtr;
        public readonly string Key;

        public BlasKey(IntPtr devPtr, string key)
        {
            DevicePtr = devPtr;
            Key = key;
        }

        public bool Equals(BlasKey other)
            => DevicePtr == other.DevicePtr && string.Equals(Key, other.Key, StringComparison.Ordinal);
        public override bool Equals(object? obj) => obj is BlasKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(DevicePtr, StringComparer.Ordinal.GetHashCode(Key));
    }

    private sealed class BlasCacheEntry
    {
        public required BlasKey Key;
        public required CyclesBlas Blas;
    }

    private readonly List<BlasCacheEntry> _blasLru = new();
    private readonly AlphaContourExtractor _extrusionContour = new();
    private CyclesBlas? _unitQuadBlas;
    private bool _disposed;

    // Frame scratch buffers reused across frames to minimize allocations
    private readonly List<CyclesBvhNode> _frameBlasNodes = new();
    private readonly List<CyclesTriPos> _frameTriPos = new();
    private readonly List<CyclesTriAttr> _frameTriAttr = new();
    private readonly List<CyclesInstance> _frameInstances = new();
    private readonly List<CyclesMaterial> _frameMaterials = new();
    private readonly List<CyclesLight> _frameLights = new();
    private readonly List<CyclesEmissiveTri> _frameEmissiveTris = new();
    private readonly List<long> _frameBlasGeomIds = new();
    private readonly List<long> _prevBlasGeomIds = new();
    private readonly List<CyclesBlasSpan> _frameBlasSpans = new();
    private CyclesBvhNode[]? _cachedBlasNodesArr;
    private CyclesTriPos[]? _cachedTriPosArr;
    private CyclesTriAttr[]? _cachedTriAttrArr;
    private ulong _geomSeqCounter;
    private ulong _prevGeomSig;
    private bool _hasPrevGeom;

    public CyclesSceneData Collect(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        IReadOnlyList<PreparedRenderItem> items,
        IReadOnlyList<LightData> lights,
        CyclesTextureAtlas atlas,
        float defaultRoughness)
    {
        _frameBlasNodes.Clear();
        _frameTriPos.Clear();
        _frameTriAttr.Clear();
        _frameInstances.Clear();
        _frameMaterials.Clear();
        _frameLights.Clear();
        _frameEmissiveTris.Clear();
        _frameBlasGeomIds.Clear();
        _frameBlasSpans.Clear();

        atlas.BeginFrame();

        // Map unique BLAS -> (blasRootNodeOffset, triBaseOffset) within this frame's packed buffers
        var blasOffsets = new Dictionary<CyclesBlas, (int BlasNodeBase, int TriBase)>(32);

        // Pass 1: Prioritize 2D layers and 2D-derived D3D effects so text/image textures are never crowded out
        for (int i = 0; i < items.Count; i++)
        {
            var prep = items[i];
            var item = prep.Item;
            float opacity = Math.Clamp(item.Opacity, 0f, 1f);
            if (opacity <= 1e-4f) continue;

            if (item.ObjModels != null && prep.ObjWorldMatrices != null)
                continue;
            if (item.Srv == null || item.Srv.NativePointer == IntPtr.Zero)
                continue;

            var effect = prep.ConfiguredEffect;
            if (effect != null)
                CollectEffectItem(d3d, ctx, prep, effect, atlas, defaultRoughness, blasOffsets);
            else
                CollectQuad2DItem(d3d, ctx, prep, atlas, defaultRoughness, blasOffsets);
        }

        // Pass 2: 3D models, shapes, and Geometry Nodes objects
        for (int i = 0; i < items.Count; i++)
        {
            var prep = items[i];
            var item = prep.Item;
            float opacity = Math.Clamp(item.Opacity, 0f, 1f);
            if (opacity <= 1e-4f) continue;

            if (item.ObjModels != null && prep.ObjWorldMatrices != null)
            {
                CollectObjModels(d3d, ctx, prep, atlas, defaultRoughness, blasOffsets);
            }
        }

        atlas.Commit(d3d, ctx);

        // Build TLAS over collected instances
        var instArr = _frameInstances.ToArray();
        var (tlasNodes, orderedInstances, rootNode) = CyclesBvhBuilder.BuildTlas(instArr);

        // Convert lights & build Power-weighted Light CDF (Extra.z = cdf, Extra.w = pdf)
        for (int i = 0; i < lights.Count; i++)
        {
            _frameLights.Add(ConvertLight(lights[i]));
        }
        int lCount = _frameLights.Count;
        if (lCount > 0)
        {
            Span<float> lWeights = lCount <= 256 ? stackalloc float[lCount] : new float[lCount];
            float totalW = 0f;
            for (int i = 0; i < lCount; i++)
            {
                var l = _frameLights[i];
                float lum = MathF.Max(0.2126f * l.ColorAndRange.X + 0.7152f * l.ColorAndRange.Y + 0.0722f * l.ColorAndRange.Z, 0.01f);
                float w = lum * MathF.Max(l.DirectionAndIntensity.W, 0.001f);
                float lType = l.PositionAndType.W;
                if (lType < 0.5f) w *= 4.0f;
                else if (lType > 2.5f) w *= Math.Clamp((l.SpotAndAreaParams.Z * l.SpotAndAreaParams.W) * 0.0005f, 0.5f, 4.0f);
                lWeights[i] = w;
                totalW += w;
            }
            float invTotalW = totalW > 1e-6f ? (1f / totalW) : (1f / lCount);
            float runningL = 0f;
            for (int i = 0; i < lCount; i++)
            {
                var l = _frameLights[i];
                float pdf = MathF.Max(lWeights[i] * invTotalW, 1e-6f);
                runningL += lWeights[i] * invTotalW;
                l.Extra.Z = (i == lCount - 1) ? 1.0f : runningL;
                l.Extra.W = pdf;
                _frameLights[i] = l;
            }
        }

        // Build emissive triangle CDF for Mesh Light NEE + MIS
        int emissiveTriCount = _frameEmissiveTris.Count;
        float totalEmissivePower = 0f;
        for (int i = 0; i < emissiveTriCount; i++)
            totalEmissivePower += _frameEmissiveTris[i].Cdf;

        if (emissiveTriCount > 0 && totalEmissivePower > 1e-6f)
        {
            float invPower = 1f / totalEmissivePower;
            float running = 0f;
            for (int i = 0; i < emissiveTriCount; i++)
            {
                var tri = _frameEmissiveTris[i];
                running += tri.Cdf;
                tri.Cdf = (i == emissiveTriCount - 1) ? 1.0f : running * invPower;
                tri.Pdf *= invPower; // Pdf stored luminance -> now luminance / totalEmissivePower
                _frameEmissiveTris[i] = tri;
            }
        }
        else
        {
            emissiveTriCount = 0;
            totalEmissivePower = 0f;
            _frameEmissiveTris.Clear();
        }

        int realTriCount = _frameTriPos.Count;

        // Ensure StructuredBuffers are always non-empty
        if (_frameBlasNodes.Count == 0)
            _frameBlasNodes.Add(default);
        if (_frameTriPos.Count == 0)
            _frameTriPos.Add(default);
        if (_frameTriAttr.Count == 0)
            _frameTriAttr.Add(default);
        if (_frameMaterials.Count == 0)
            _frameMaterials.Add(default);
        if (_frameEmissiveTris.Count == 0)
            _frameEmissiveTris.Add(default);

        bool geomSame = _hasPrevGeom &&
            _frameBlasGeomIds.Count == _prevBlasGeomIds.Count &&
            _cachedBlasNodesArr != null && _cachedBlasNodesArr.Length == _frameBlasNodes.Count &&
            _cachedTriPosArr != null && _cachedTriPosArr.Length == _frameTriPos.Count &&
            _cachedTriAttrArr != null && _cachedTriAttrArr.Length == _frameTriAttr.Count;
        if (geomSame)
        {
            for (int i = 0; i < _frameBlasGeomIds.Count; i++)
            {
                if (_frameBlasGeomIds[i] != _prevBlasGeomIds[i])
                {
                    geomSame = false;
                    break;
                }
            }
        }

        CyclesBvhNode[] blasNodesArr;
        CyclesTriPos[] triPosArr;
        CyclesTriAttr[] triAttrArr;
        ulong geomSig;
        bool geomChanged;
        if (geomSame)
        {
            blasNodesArr = _cachedBlasNodesArr!;
            triPosArr = _cachedTriPosArr!;
            triAttrArr = _cachedTriAttrArr!;
            geomSig = _prevGeomSig;
            geomChanged = false;
        }
        else
        {
            blasNodesArr = _frameBlasNodes.ToArray();
            triPosArr = _frameTriPos.ToArray();
            triAttrArr = _frameTriAttr.ToArray();
            _cachedBlasNodesArr = blasNodesArr;
            _cachedTriPosArr = triPosArr;
            _cachedTriAttrArr = triAttrArr;
            _prevBlasGeomIds.Clear();
            _prevBlasGeomIds.AddRange(_frameBlasGeomIds);
            geomSig = unchecked(++_geomSeqCounter);
            _prevGeomSig = geomSig;
            _hasPrevGeom = true;
            geomChanged = true;
        }

        return new CyclesSceneData
        {
            TlasNodes = tlasNodes,
            Instances = orderedInstances,
            BlasNodes = blasNodesArr,
            TriPos = triPosArr,
            TriAttr = triAttrArr,
            BlasSpans = _frameBlasSpans.ToArray(),
            Materials = _frameMaterials.ToArray(),
            Lights = _frameLights.ToArray(),
            EmissiveTris = _frameEmissiveTris.ToArray(),
            EmissiveTriCount = emissiveTriCount,
            TotalEmissivePower = totalEmissivePower,
            TlasRootNode = rootNode,
            GeometrySignature = geomSig,
            GeometryChanged = geomChanged,
            TotalTriCount = realTriCount,
        };
    }

    private void CollectObjModels(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        PreparedRenderItem prep,
        CyclesTextureAtlas atlas,
        float defaultRoughness,
        Dictionary<CyclesBlas, (int BlasNodeBase, int TriBase)> blasOffsets)
    {
        var item = prep.Item;
        var models = item.ObjModels!;
        var worlds = prep.ObjWorldMatrices!;
        var matOverride = item.Material;
        float opacity = Math.Clamp(item.Opacity, 0f, 1f);
        IntPtr d3dPtr = d3d.NativePointer;

        ID3D11ShaderResourceView? overrideNormalSrv = (matOverride.Enabled && !string.IsNullOrEmpty(matOverride.NormalMapPath))
            ? MaterialTextureCache.GetOrLoadSrv(d3d, ctx, matOverride.NormalMapPath)
            : null;
        ID3D11ShaderResourceView? overrideRoughSrv = (matOverride.Enabled && !string.IsNullOrEmpty(matOverride.RoughnessMapPath))
            ? MaterialTextureCache.GetOrLoadSrv(d3d, ctx, matOverride.RoughnessMapPath)
            : null;

        Vector4 overrideTintSrgb = matOverride.Enabled
            ? new Vector4(
                LinearToSrgb(matOverride.TintColor.X),
                LinearToSrgb(matOverride.TintColor.Y),
                LinearToSrgb(matOverride.TintColor.Z),
                matOverride.TintColor.W)
            : Vector4.One;

        if (prep.ConfiguredEffect is ParticleD3DEffect procParticle &&
            prep.ParticleModelConfig == null)
        {
            if (procParticle.Config.ShowOriginal)
                EmitObjInstances();
            CollectParticleEffectItem(d3d, ctx, prep, procParticle, defaultRoughness, blasOffsets);
            return;
        }

        EmitObjInstances();

        void EmitObjInstances()
        {
            for (int m = 0; m < models.Count && m < worlds.Length; m++)
            {
                var model = models[m];
                if (model.IndexCount < 3 || model.Parts.Length == 0) continue;
                if (model.Noise3D.Enabled) continue;

                int matBase = _frameMaterials.Count;

                bool anyShadow = false;
                bool allCullBack = true;
                bool opaqueAnyShadow = false;
                bool opaqueAllCullBack = true;
                bool alphaAnyShadow = false;
                bool alphaAllCullBack = true;
                bool[] partOpaque = new bool[model.Parts.Length];
                int opaquePartCount = 0;
                int alphaPartCount = 0;
                ulong opaqueMaskHash = 14695981039346656037ul;

                bool anyPartTransformed = false;
                for (int p = 0; p < model.Parts.Length; p++)
                {
                    ref readonly var part = ref model.Parts[p];
                    bool pShadow = !part.DisableShadow;
                    bool pCull = model.CullBackface || part.CullBackface;
                    if (pShadow) anyShadow = true;
                    if (!pCull) allCullBack = false;
                    if (part.IndexCount >= 3 && part.HasPartTransform)
                        anyPartTransformed = true;

                    var cMat = BuildCyclesMaterialFromObjPart(
                        d3d, d3dPtr, model, in part, in matOverride,
                        overrideNormalSrv, overrideRoughSrv, overrideTintSrgb,
                        opacity, defaultRoughness, atlas, item.DisableLighting);
                    _frameMaterials.Add(cMat);

                    bool isOpq = opacity >= 0.999f && (cMat.Flags & CyclesMaterialFlags.OpaqueShadow) != 0;
                    partOpaque[p] = isOpq;
                    opaqueMaskHash = (opaqueMaskHash ^ (isOpq ? 1ul : 0ul)) * 1099511628211ul;

                    if (part.IndexCount >= 3)
                    {
                        if (isOpq)
                        {
                            opaquePartCount++;
                            if (pShadow) opaqueAnyShadow = true;
                            if (!pCull) opaqueAllCullBack = false;
                        }
                        else
                        {
                            alphaPartCount++;
                            if (pShadow) alphaAnyShadow = true;
                            if (!pCull) alphaAllCullBack = false;
                        }
                    }
                }

                if (anyPartTransformed && prep.ParticleModelConfig == null)
                {
                    // Group active parts by sub-part transform key so moving a sub-part never rebuilds BLAS.
                    var groupOrder = new List<string>();
                    var groupIndices = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                    var groupLocalMat = new Dictionary<string, Matrix4x4>(StringComparer.Ordinal);
                    for (int p = 0; p < model.Parts.Length; p++)
                    {
                        ref readonly var prt = ref model.Parts[p];
                        if (prt.IndexCount < 3) continue;
                        string gKey = prt.HasPartTransform
                            ? ModelPartVisibilityStore.ResolvePartKey(prt.PartGroupName, prt.PartName, p)
                            : string.Empty;
                        if (!groupIndices.TryGetValue(gKey, out var list))
                        {
                            list = new List<int>();
                            groupIndices[gKey] = list;
                            groupOrder.Add(gKey);
                            groupLocalMat[gKey] = prt.HasPartTransform ? prt.PartLocalTransform : Matrix4x4.Identity;
                        }
                        list.Add(p);
                    }

                    foreach (var gKey in groupOrder)
                    {
                        var indices = groupIndices[gKey];
                        Matrix4x4 gWorld = string.IsNullOrEmpty(gKey)
                            ? worlds[m]
                            : groupLocalMat[gKey] * worlds[m];

                        bool[] opqMask = new bool[model.Parts.Length];
                        bool[] alpMask = new bool[model.Parts.Length];
                        int opqCnt = 0, alpCnt = 0;
                        bool gOpqShad = false, gOpqCull = true, gAlpShad = false, gAlpCull = true;
                        ulong opqHash = 14695981039346656037ul;
                        ulong alpHash = 14695981039346656037ul;
                        for (int k = 0; k < indices.Count; k++)
                        {
                            int pi = indices[k];
                            ref readonly var prt = ref model.Parts[pi];
                            bool ps = !prt.DisableShadow;
                            bool pc = model.CullBackface || prt.CullBackface;
                            if (partOpaque[pi])
                            {
                                opqMask[pi] = true;
                                opqCnt++;
                                if (ps) gOpqShad = true;
                                if (!pc) gOpqCull = false;
                                opqHash = (opqHash ^ (ulong)(pi + 1)) * 1099511628211ul;
                            }
                            else
                            {
                                alpMask[pi] = true;
                                alpCnt++;
                                if (ps) gAlpShad = true;
                                if (!pc) gAlpCull = false;
                                alpHash = (alpHash ^ (ulong)(pi + 1)) * 1099511628211ul;
                            }
                        }

                        if (opqCnt > 0)
                        {
                            var bOpq = GetOrBuildPartSubsetBlas(d3d, ctx, model, opqMask, opqHash, "SUBO");
                            if (bOpq != null && bOpq.TriCount > 0)
                            {
                                var off = AppendBlasOnce(bOpq, blasOffsets);
                                SubmitSingleObjInstance(bOpq, gWorld, matBase, model.Parts.Length, off.BlasNodeBase, off.TriBase, gOpqShad, gOpqCull, allOpaque: true);
                            }
                        }
                        if (alpCnt > 0)
                        {
                            var bAlp = GetOrBuildPartSubsetBlas(d3d, ctx, model, alpMask, alpHash, "SUBA");
                            if (bAlp != null && bAlp.TriCount > 0)
                            {
                                var off = AppendBlasOnce(bAlp, blasOffsets);
                                SubmitSingleObjInstance(bAlp, gWorld, matBase, model.Parts.Length, off.BlasNodeBase, off.TriBase, gAlpShad, gAlpCull, allOpaque: false);
                            }
                        }
                    }
                    continue;
                }

                CyclesBlas? primaryBlas = null;
                CyclesBlas? alphaBlas = null;
                (int BlasNodeBase, int TriBase) primaryOff = default;
                (int BlasNodeBase, int TriBase) alphaOff = default;
                bool primaryOpaque = false;
                bool primaryAnyShadow = anyShadow;
                bool primaryAllCullBack = allCullBack;

                if (opaquePartCount > 0 && alphaPartCount > 0)
                {
                    primaryBlas = GetOrBuildFilteredModelBlas(d3d, ctx, model, wantOpaque: true, partOpaque, opaqueMaskHash);
                    alphaBlas = GetOrBuildFilteredModelBlas(d3d, ctx, model, wantOpaque: false, partOpaque, opaqueMaskHash);
                    if (primaryBlas != null && primaryBlas.TriCount > 0)
                    {
                        primaryOff = AppendBlasOnce(primaryBlas, blasOffsets);
                        primaryOpaque = true;
                        primaryAnyShadow = opaqueAnyShadow;
                        primaryAllCullBack = opaqueAllCullBack;
                    }
                    else
                    {
                        primaryBlas = null;
                    }
                    if (alphaBlas != null && alphaBlas.TriCount > 0)
                    {
                        alphaOff = AppendBlasOnce(alphaBlas, blasOffsets);
                    }
                    else
                    {
                        alphaBlas = null;
                    }
                    if (primaryBlas == null && alphaBlas == null) continue;
                }
                else
                {
                    primaryBlas = GetOrBuildModelBlas(d3d, ctx, model);
                    if (primaryBlas == null || primaryBlas.TriCount == 0) continue;
                    primaryOff = AppendBlasOnce(primaryBlas, blasOffsets);
                    primaryOpaque = alphaPartCount == 0 && opacity >= 0.999f;
                }

                void SubmitModelBlasPair(Matrix4x4 world, int instMatBase, float? instOpacity = null)
                {
                    if (primaryBlas != null)
                        SubmitSingleObjInstance(primaryBlas, world, instMatBase, model.Parts.Length, primaryOff.BlasNodeBase, primaryOff.TriBase, primaryAnyShadow, primaryAllCullBack, primaryOpaque, instOpacity);
                    if (alphaBlas != null)
                        SubmitSingleObjInstance(alphaBlas, world, instMatBase, model.Parts.Length, alphaOff.BlasNodeBase, alphaOff.TriBase, alphaAnyShadow, alphaAllCullBack, allOpaque: false, instOpacity);
                }

                if (prep.ParticleModelConfig is { } pCfg &&
                    prep.ObjBaseLocalMatrices != null &&
                    m < prep.ObjBaseLocalMatrices.Length)
                {
                    if (pCfg.ShowOriginal)
                        SubmitModelBlasPair(worlds[m], matBase);

                    Matrix4x4 baseLocal = prep.ObjBaseLocalMatrices[m];
                    Matrix4x4 emitterWorld = prep.ObjEmitterWorldMatrix;
                    var cam = item.DrawDescription.Camera;
                    Vector3 camRight = new(cam.M11, cam.M21, cam.M31);
                    Vector3 camDown = new(cam.M12, cam.M22, cam.M32);
                    camRight = camRight.LengthSquared() > 1e-6f ? Vector3.Normalize(camRight) : Vector3.UnitX;
                    camDown = camDown.LengthSquared() > 1e-6f ? Vector3.Normalize(camDown) : Vector3.UnitY;
                    Vector3 camPos = Matrix4x4.Invert(cam, out var invCam)
                        ? Vector3.Transform(new Vector3(0f, 0f, 1000f), invCam)
                        : new Vector3(0f, 0f, 1000f);

                    int cycCount = Math.Clamp(pCfg.ParticleCount, 0, 50000);
                    bool useHslBuckets = pCfg.HueVariation > 1e-4f || pCfg.RandomSatRange > 1e-4f || pCfg.RandomLumRange > 1e-4f;
                    const int ModelHslBuckets = 16;
                    int partCount = model.Parts.Length;
                    int hslMatStart = matBase;
                    if (useHslBuckets && partCount > 0)
                    {
                        hslMatStart = _frameMaterials.Count;
                        for (int b = 0; b < ModelHslBuckets; b++)
                        {
                            float bn = (b / (float)(ModelHslBuckets - 1)) * 2f - 1f;
                            float bH = pCfg.HueVariation > 1e-4f ? bn * pCfg.HueVariation : 0f;
                            float bS = pCfg.RandomSatRange > 1e-4f ? bn * pCfg.RandomSatRange * 0.5f : 0f;
                            float bL = pCfg.RandomLumRange > 1e-4f ? bn * pCfg.RandomLumRange * 0.5f : 0f;
                            for (int p = 0; p < partCount; p++)
                            {
                                var srcMat = _frameMaterials[matBase + p];
                                Vector3 shiftedRgb = ParticleSimulationMath.HslAdjustLinear(
                                    new Vector3(srcMat.BaseColor.X, srcMat.BaseColor.Y, srcMat.BaseColor.Z),
                                    bH, bS, bL);
                                srcMat.BaseColor = new Vector4(shiftedRgb, srcMat.BaseColor.W);
                                _frameMaterials.Add(srcMat);
                            }
                        }
                    }

                    for (int pi = 0; pi < cycCount; pi++)
                    {
                        if (!ParticleSimulationMath.TryEvaluateParticle(
                            pi, in pCfg, in emitterWorld, 100f, 100f, null,
                            out Vector3 pPos, out Vector3 pVel, out Vector3 pRot, out Vector3 pScale3D, out Vector4 pCol))
                            continue;
                        float instAlpha = pCol.W * opacity;
                        if (instAlpha <= 0.01f) continue;

                        int instMatBase = matBase;
                        if (useHslBuckets && partCount > 0)
                        {
                            Vector3 pHsl = ParticleSimulationMath.ComputeParticleHslShift((uint)pi, pCfg.Seed, 0u, in pCfg);
                            float tBucket = pCfg.HueVariation > 1e-4f
                                ? Math.Clamp((pHsl.X / pCfg.HueVariation) * 0.5f + 0.5f, 0f, 1f)
                                : (pCfg.RandomLumRange > 1e-4f
                                    ? Math.Clamp((pHsl.Z / pCfg.RandomLumRange) * 0.5f + 0.5f, 0f, 1f)
                                    : Math.Clamp((pHsl.Y / MathF.Max(1e-4f, pCfg.RandomSatRange)) * 0.5f + 0.5f, 0f, 1f));
                            int bIdx = Math.Clamp((int)MathF.Round(tBucket * (ModelHslBuckets - 1)), 0, ModelHslBuckets - 1);
                            instMatBase = hslMatStart + bIdx * partCount;
                        }

                        Matrix4x4 instWorld = ParticleSimulationMath.ComputeObjInstanceTransform(
                            in pCfg, in pPos, in pVel, in pRot, in pScale3D,
                            in baseLocal, in emitterWorld, in camRight, in camDown, in camPos);
                        SubmitModelBlasPair(instWorld, instMatBase, instAlpha);
                    }
                }
                else
                {
                    SubmitModelBlasPair(worlds[m], matBase);
                }
            }
        }

        void SubmitSingleObjInstance(
            CyclesBlas blas,
            Matrix4x4 world,
            int matBase,
            int partCount,
            int blasNodeBase,
            int triBase,
            bool anyShadow,
            bool allCullBack,
            bool allOpaque,
            float? instOpacity = null)
        {
            if (!Matrix4x4.Invert(world, out var invWorld))
                return;

            float effOp = instOpacity ?? opacity;
            CollectEmissiveTrianglesForInstance(blas, in world, matBase, partCount);
            ComputeWorldBounds(blas.LocalMin, blas.LocalMax, in world, out var wMin, out var wMax);

            int flags = CyclesInstanceFlags.None;
            if (!anyShadow) flags |= CyclesInstanceFlags.DisableShadow;
            if (allCullBack) flags |= CyclesInstanceFlags.CullBackface;
            if (world.GetDeterminant() < 0f) flags |= CyclesInstanceFlags.NegativeDet;
            if (allOpaque && effOp >= 0.999f) flags |= CyclesInstanceFlags.AllOpaque;

            _frameInstances.Add(new CyclesInstance
            {
                InvWorld = invWorld,
                World = world,
                WorldBoundsMin = wMin,
                BlasRootNode = blasNodeBase,
                WorldBoundsMax = wMax,
                TriBaseOffset = triBase,
                MaterialBaseOffset = matBase,
                Flags = flags,
                Opacity = effOp,
            });
        }
    }

    private void CollectQuad2DItem(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        PreparedRenderItem prep,
        CyclesTextureAtlas atlas,
        float defaultRoughness,
        Dictionary<CyclesBlas, (int BlasNodeBase, int TriBase)> blasOffsets)
    {
        var item = prep.Item;
        Matrix4x4 world = prep.WorldMatrix;
        if (!Matrix4x4.Invert(world, out var invWorld))
            return;

        var blas = GetOrCreateUnitQuadBlas();
        var (blasNodeBase, triBase) = AppendBlasOnce(blas, blasOffsets);
        int matBase = _frameMaterials.Count;

        int albedoSlice = atlas.RegisterTexture(item.Srv, isDynamic: true);
        var itemMat = item.Material;
        var cMat = BuildCyclesMaterialFor2DSurface(
            d3d, ctx, in itemMat, albedoSlice,
            Math.Clamp(item.Opacity, 0f, 1f),
            MathF.Max(defaultRoughness, 0.72f),
            isPremultiplied: true,
            clampUv: true,
            sideOverrideBaseColorSrgb: null,
            atlas: atlas,
            disableLighting: item.DisableLighting);
        _frameMaterials.Add(cMat);
        CollectEmissiveTrianglesForInstance(blas, in world, matBase, 1);

        ComputeWorldBounds(blas.LocalMin, blas.LocalMax, in world, out var wMin, out var wMax);
        int flags = CyclesInstanceFlags.Is2DQuad;
        if (world.GetDeterminant() < 0f) flags |= CyclesInstanceFlags.NegativeDet;
        if (Math.Clamp(item.Opacity, 0f, 1f) >= 0.999f && (cMat.Flags & CyclesMaterialFlags.OpaqueShadow) != 0)
            flags |= CyclesInstanceFlags.AllOpaque;

        _frameInstances.Add(new CyclesInstance
        {
            InvWorld = invWorld,
            World = world,
            WorldBoundsMin = wMin,
            BlasRootNode = blasNodeBase,
            WorldBoundsMax = wMax,
            TriBaseOffset = triBase,
            MaterialBaseOffset = matBase,
            Flags = flags,
            Opacity = Math.Clamp(item.Opacity, 0f, 1f),
        });
    }

    private void CollectEffectItem(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        PreparedRenderItem prep,
        ID3DEffect effect,
        CyclesTextureAtlas atlas,
        float defaultRoughness,
        Dictionary<CyclesBlas, (int BlasNodeBase, int TriBase)> blasOffsets)
    {
        var item = prep.Item;
        Matrix4x4 world = prep.WorldMatrix;
        if (!Matrix4x4.Invert(world, out var invWorld))
            return;

        float texW = MathF.Max(1f, item.PixelWidth);
        float texH = MathF.Max(1f, item.PixelHeight);
        var boundsCenter = new Vector2(item.BoundsCenterX, item.BoundsCenterY);

        CyclesBlas? blas = null;
        bool isSolidExtrusion = false;
        int extrusionType = 1;
        Vector4 extrusionSideColorSrgb = Vector4.One;

        switch (effect)
        {
            case CubeD3DEffect cube:
            {
                bool hasMods = MeshModifierStack.HasAnyEnabledModifiers(cube.ModifierStackJson);
                if (hasMods && MeshModifierStack.TryDeserialize(cube.ModifierStackJson, out var modStack))
                {
                    Vector3 mirrorOrigin = D3DEffectMeshRenderer.ComputeEffectMirrorOrigin(texW, texH, cube.DepthScale, boundsCenter, item.CenterPoint3D);
                    string key = $"CYC_CUBE_MOD:{(int)texW}x{(int)texH}:{cube.DepthScale:G5}:{cube.ModifierStackJson}:{mirrorOrigin.X:G5},{mirrorOrigin.Y:G5},{mirrorOrigin.Z:G5}";
                    blas = GetOrBuildEditableBlas(d3d.NativePointer, key, texW, texH, () =>
                    {
                        var baseMesh = D3DEffectMeshRenderer.BuildCubeMesh(texW, texH, cube.DepthScale, faceSubdiv: 10);
                        MeshModifierStack.ApplyMirrorOrigin(modStack, mirrorOrigin);
                        return MeshModifierEvaluator.Evaluate(baseMesh, modStack);
                    });
                }
                else if (cube.Lattice is { } lat && Lattice3DSolver.HasAnyNonZeroOffset(in lat))
                {
                    string key = $"CYC_CUBE_LAT:{(int)texW}x{(int)texH}:{cube.DepthScale:G5}:{D3DEffectMeshRenderer.BuildLatticeCacheKey(in lat)}";
                    blas = GetOrBuildEditableBlas(d3d.NativePointer, key, texW, texH, () =>
                    {
                        var baseMesh = D3DEffectMeshRenderer.BuildCubeMesh(texW, texH, cube.DepthScale, faceSubdiv: 10);
                        D3DEffectMeshRenderer.ApplyLatticeToEditableMesh(baseMesh, in lat);
                        return baseMesh;
                    });
                }
                else
                {
                    string key = $"CYC_CUBE:{(int)texW}x{(int)texH}:{cube.DepthScale:G5}";
                    blas = GetOrBuildEditableBlas(d3d.NativePointer, key, texW, texH,
                        () => D3DEffectMeshRenderer.BuildCubeMesh(texW, texH, cube.DepthScale, faceSubdiv: 1));
                }
                break;
            }
            case SphereD3DEffect sphere:
            {
                bool hasMods = MeshModifierStack.HasAnyEnabledModifiers(sphere.ModifierStackJson);
                if (hasMods && MeshModifierStack.TryDeserialize(sphere.ModifierStackJson, out var modStack))
                {
                    float sphereDepthZ = MathF.Min(texW, texH) * sphere.DepthScale;
                    Vector3 mirrorOrigin = D3DEffectMeshRenderer.ComputeEffectMirrorOrigin(texW, texH, sphereDepthZ, boundsCenter, item.CenterPoint3D);
                    string key = $"CYC_SPH_MOD:{(int)texW}x{(int)texH}:{sphere.DepthScale:G5}:{sphere.ModifierStackJson}:{mirrorOrigin.X:G5},{mirrorOrigin.Y:G5},{mirrorOrigin.Z:G5}";
                    blas = GetOrBuildEditableBlas(d3d.NativePointer, key, texW, texH, () =>
                    {
                        var baseMesh = D3DEffectMeshRenderer.BuildSphereMesh(texW, texH, sphere.DepthScale, stacks: 24, slices: 32);
                        MeshModifierStack.ApplyMirrorOrigin(modStack, mirrorOrigin);
                        return MeshModifierEvaluator.Evaluate(baseMesh, modStack);
                    });
                }
                else if (sphere.Lattice is { } lat && Lattice3DSolver.HasAnyNonZeroOffset(in lat))
                {
                    string key = $"CYC_SPH_LAT:{(int)texW}x{(int)texH}:{sphere.DepthScale:G5}:{D3DEffectMeshRenderer.BuildLatticeCacheKey(in lat)}";
                    blas = GetOrBuildEditableBlas(d3d.NativePointer, key, texW, texH, () =>
                    {
                        var baseMesh = D3DEffectMeshRenderer.BuildSphereMesh(texW, texH, sphere.DepthScale, stacks: 24, slices: 32);
                        D3DEffectMeshRenderer.ApplyLatticeToEditableMesh(baseMesh, in lat);
                        return baseMesh;
                    });
                }
                else
                {
                    string key = $"CYC_SPH:{(int)texW}x{(int)texH}:{sphere.DepthScale:G5}";
                    blas = GetOrBuildEditableBlas(d3d.NativePointer, key, texW, texH,
                        () => D3DEffectMeshRenderer.BuildSphereMesh(texW, texH, sphere.DepthScale, stacks: 24, slices: 32));
                }
                break;
            }
            case ExtrusionD3DEffect ext:
            {
                isSolidExtrusion = true;
                extrusionType = ext.ExtrusionType;
                extrusionSideColorSrgb = ext.SideColor;

                var loops = _extrusionContour.ExtractContours(
                    d3d, ctx, item.Srv!, (int)texW, (int)texH, ext.AlphaThreshold, reuseLastIfSameSrv: false, out ulong contourHash, 0L);

                bool hasMods = MeshModifierStack.HasAnyEnabledModifiers(ext.ModifierStackJson);
                MeshModifierStack? modStack = null;
                if (hasMods && !MeshModifierStack.TryDeserialize(ext.ModifierStackJson, out modStack))
                    modStack = null;
                bool hasLattice = !hasMods && ext.Lattice is { } lat && Lattice3DSolver.HasAnyNonZeroOffset(in lat);

                int capSubdiv = (hasMods || hasLattice) ? 14 : 4;
                int zSteps = (hasMods || hasLattice) ? 8 : 2;
                Vector3 mirrorOrigin = hasMods
                    ? D3DEffectMeshRenderer.ComputeEffectMirrorOrigin(texW, texH, ext.Thickness, boundsCenter, item.CenterPoint3D)
                    : Vector3.Zero;
                string opKey = hasMods
                    ? $"{ext.ModifierStackJson}:{mirrorOrigin.X:G5},{mirrorOrigin.Y:G5},{mirrorOrigin.Z:G5}"
                    : (hasLattice ? ("L:" + D3DEffectMeshRenderer.BuildLatticeCacheKey(ext.Lattice!.Value)) : "SOLID");
                string key = $"CYC_EXT:{contourHash:X16}:{(int)texW}x{(int)texH}:{ext.Thickness:G5}:{opKey}";

                blas = GetOrBuildEditableBlas(d3d.NativePointer, key, texW, texH, () =>
                {
                    var baseMesh = D3DEffectMeshRenderer.BuildSolidExtrusionMesh(
                        loops, texW, texH, ext.Thickness,
                        capSubdiv, zSteps,
                        _extrusionContour.LastGridWidth, _extrusionContour.LastGridHeight);
                    if (hasMods && modStack != null)
                    {
                        MeshModifierStack.ApplyMirrorOrigin(modStack, mirrorOrigin);
                        return MeshModifierEvaluator.Evaluate(baseMesh, modStack);
                    }
                    if (hasLattice)
                    {
                        var latVal = ext.Lattice!.Value;
                        D3DEffectMeshRenderer.ApplyLatticeToEditableMesh(baseMesh, in latVal);
                    }
                    return baseMesh;
                });
                break;
            }
            case MeshDeformD3DEffect md:
            {
                int subdiv = Math.Clamp(md.Subdivide, 4, 64);
                var lat = md.Lattice;
                string key = $"CYC_MD:{(int)texW}x{(int)texH}:{subdiv}:{D3DEffectMeshRenderer.BuildLatticeCacheKey(in lat)}";
                blas = GetOrBuildMeshDeformBlas(d3d.NativePointer, key, texW, texH, subdiv, in lat);
                break;
            }
            case ModifierMeshD3DEffect mod2d:
            {
                bool hasMods = MeshModifierStack.HasAnyEnabledModifiers(mod2d.ModifierStackJson);
                if (hasMods && MeshModifierStack.TryDeserialize(mod2d.ModifierStackJson, out var modStack))
                {
                    Vector3 mirrorOrigin = D3DEffectMeshRenderer.ComputeEffectMirrorOrigin(texW, texH, 0f, boundsCenter, item.CenterPoint3D);
                    string key = $"CYC_M2D_MOD:{(int)texW}x{(int)texH}:{mod2d.ModifierStackJson}:{mirrorOrigin.X:G5},{mirrorOrigin.Y:G5},{mirrorOrigin.Z:G5}";
                    blas = GetOrBuildEditableBlas(d3d.NativePointer, key, texW, texH, () =>
                    {
                        var baseMesh = D3DEffectMeshRenderer.BuildQuad2DMesh(texW, texH, 24);
                        MeshModifierStack.ApplyMirrorOrigin(modStack, mirrorOrigin);
                        return MeshModifierEvaluator.Evaluate(baseMesh, modStack);
                    });
                }
                else if (mod2d.Lattice is { } lat && Lattice3DSolver.HasAnyNonZeroOffset(in lat))
                {
                    string key = $"CYC_M2D_LAT:{(int)texW}x{(int)texH}:{D3DEffectMeshRenderer.BuildLatticeCacheKey(in lat)}";
                    blas = GetOrBuildEditableBlas(d3d.NativePointer, key, texW, texH, () =>
                    {
                        var baseMesh = D3DEffectMeshRenderer.BuildQuad2DMesh(texW, texH, 24);
                        D3DEffectMeshRenderer.ApplyLatticeToEditableMesh(baseMesh, in lat);
                        return baseMesh;
                    });
                }
                else
                {
                    blas = GetOrCreateUnitQuadBlas();
                }
                break;
            }
            case ParticleD3DEffect particle:
            {
                if (particle.Config.ShowOriginal)
                    CollectQuad2DItem(d3d, ctx, prep, atlas, defaultRoughness, blasOffsets);
                CollectParticleEffectItem(d3d, ctx, prep, particle, defaultRoughness, blasOffsets);
                return;
            }
            default:
                // Unsupported D3D effect falls back to 2D quad
                CollectQuad2DItem(d3d, ctx, prep, atlas, defaultRoughness, blasOffsets);
                return;
        }

        if (blas == null || blas.TriCount == 0) return;

        var (blasNodeBase, triBase) = AppendBlasOnce(blas, blasOffsets);
        int matBase = _frameMaterials.Count;

        int albedoSlice = atlas.RegisterTexture(item.Srv, isDynamic: true);
        float opacity = Math.Clamp(item.Opacity, 0f, 1f);
        float baseRough = MathF.Max(defaultRoughness, 0.45f);
        var itemMat = item.Material;

        if (isSolidExtrusion)
        {
            // Part 0 = Caps (Front/Back textured)
            _frameMaterials.Add(BuildCyclesMaterialFor2DSurface(
                d3d, ctx, in itemMat, albedoSlice, opacity, baseRough,
                isPremultiplied: true, clampUv: true, sideOverrideBaseColorSrgb: null, atlas: atlas, disableLighting: item.DisableLighting));

            // Part 1 = Side walls (Image or Solid color)
            if (extrusionType == 2)
            {
                _frameMaterials.Add(BuildCyclesMaterialFor2DSurface(
                    d3d, ctx, in itemMat, -1, opacity, baseRough,
                    isPremultiplied: false, clampUv: true, sideOverrideBaseColorSrgb: extrusionSideColorSrgb, atlas: atlas, disableLighting: item.DisableLighting));
            }
            else
            {
                _frameMaterials.Add(BuildCyclesMaterialFor2DSurface(
                    d3d, ctx, in itemMat, albedoSlice, opacity, baseRough,
                    isPremultiplied: true, clampUv: true, sideOverrideBaseColorSrgb: null, atlas: atlas, disableLighting: item.DisableLighting));
            }
        }
        else
        {
            _frameMaterials.Add(BuildCyclesMaterialFor2DSurface(
                d3d, ctx, in itemMat, albedoSlice, opacity, baseRough,
                isPremultiplied: true, clampUv: true, sideOverrideBaseColorSrgb: null, atlas: atlas, disableLighting: item.DisableLighting));
        }

        int effMatCount = _frameMaterials.Count - matBase;
        CollectEmissiveTrianglesForInstance(blas, in world, matBase, effMatCount);
        ComputeWorldBounds(blas.LocalMin, blas.LocalMax, in world, out var wMin, out var wMax);
        bool allOpaque = opacity >= 0.999f && effMatCount > 0;
        for (int mi = 0; mi < effMatCount && allOpaque; mi++)
        {
            if ((_frameMaterials[matBase + mi].Flags & CyclesMaterialFlags.OpaqueShadow) == 0)
                allOpaque = false;
        }
        int flags = CyclesInstanceFlags.None;
        if (world.GetDeterminant() < 0f) flags |= CyclesInstanceFlags.NegativeDet;
        if (allOpaque) flags |= CyclesInstanceFlags.AllOpaque;

        _frameInstances.Add(new CyclesInstance
        {
            InvWorld = invWorld,
            World = world,
            WorldBoundsMin = wMin,
            BlasRootNode = blasNodeBase,
            WorldBoundsMax = wMax,
            TriBaseOffset = triBase,
            MaterialBaseOffset = matBase,
            Flags = flags,
            Opacity = opacity,
        });
    }

    private void CollectParticleEffectItem(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        PreparedRenderItem prep,
        ParticleD3DEffect particle,
        float defaultRoughness,
        Dictionary<CyclesBlas, (int BlasNodeBase, int TriBase)> blasOffsets)
    {
        var item = prep.Item;
        var cfg = particle.Config;
        int simCount = Math.Clamp(cfg.ParticleCount, 0, 50000);
        if (simCount <= 0) return;

        float texW = MathF.Max(1f, item.PixelWidth);
        float texH = MathF.Max(1f, item.PixelHeight);
        var itemWorld = prep.WorldMatrix;
        Matrix4x4 emitterWorld = ParticleSimulationMath.BuildEmitterWorldMatrix(in itemWorld, texW, texH);
        GpuParticleSpawnPoint[]? spawnPts = null;
        if (cfg.EmitterShape == ParticleEmitterShape.SourceImageAlpha && item.Srv != null)
            spawnPts = particle.EnsureAndGetSpawnPoints(d3d, ctx, item.Srv, (int)texW, (int)texH, 0L);

        var cam = item.DrawDescription.Camera;
        Vector3 camRight = new(cam.M11, cam.M21, cam.M31);
        Vector3 camDown = new(cam.M12, cam.M22, cam.M32);
        camRight = camRight.LengthSquared() > 1e-6f ? Vector3.Normalize(camRight) : Vector3.UnitX;
        camDown = camDown.LengthSquared() > 1e-6f ? Vector3.Normalize(camDown) : Vector3.UnitY;
        Vector3 camPos = Matrix4x4.Invert(cam, out var invCam)
            ? Vector3.Transform(new Vector3(0f, 0f, 1000f), invCam)
            : new Vector3(0f, 0f, 1000f);
        Vector3 camFwd = Vector3.Normalize(Vector3.Cross(camDown, camRight));

        const int Buckets = 8;
        var bucketVerts = new List<ModelVertex>[Buckets];
        var bucketIdx = new List<uint>[Buckets];
        var bucketColorSum = new Vector4[Buckets];
        var bucketCount = new int[Buckets];
        for (int b = 0; b < Buckets; b++)
        {
            bucketVerts[b] = new List<ModelVertex>(64);
            bucketIdx[b] = new List<uint>(96);
        }

        float opacity = Math.Clamp(item.Opacity, 0f, 1f);
        bool isCube = cfg.ShapeMode == ParticleShapeMode.Cube3D;
        bool isDiamond = cfg.ShapeMode == ParticleShapeMode.Diamond3D;
        float srcAspect = cfg.ShapeMode == ParticleShapeMode.SourceTexture ? (texH / MathF.Max(1f, texW)) : 1f;

        static void AppendTri(List<ModelVertex> vs, List<uint> ix, Vector3 a, Vector3 b, Vector3 c, Vector3 n)
        {
            uint vBase = (uint)vs.Count;
            vs.Add(new ModelVertex { Position = a, Normal = n, TexCoord = new Vector2(0f, 0f), Color = Vector4.One });
            vs.Add(new ModelVertex { Position = b, Normal = n, TexCoord = new Vector2(1f, 0f), Color = Vector4.One });
            vs.Add(new ModelVertex { Position = c, Normal = n, TexCoord = new Vector2(0.5f, 1f), Color = Vector4.One });
            ix.Add(vBase); ix.Add(vBase + 1); ix.Add(vBase + 2);
        }

        static void AppendQuad(List<ModelVertex> vs, List<uint> ix, Vector3 v00, Vector3 v10, Vector3 v01, Vector3 v11, Vector3 n)
        {
            uint vBase = (uint)vs.Count;
            vs.Add(new ModelVertex { Position = v00, Normal = n, TexCoord = new Vector2(0f, 0f), Color = Vector4.One });
            vs.Add(new ModelVertex { Position = v10, Normal = n, TexCoord = new Vector2(1f, 0f), Color = Vector4.One });
            vs.Add(new ModelVertex { Position = v01, Normal = n, TexCoord = new Vector2(0f, 1f), Color = Vector4.One });
            vs.Add(new ModelVertex { Position = v11, Normal = n, TexCoord = new Vector2(1f, 1f), Color = Vector4.One });
            ix.Add(vBase); ix.Add(vBase + 1); ix.Add(vBase + 2);
            ix.Add(vBase + 1); ix.Add(vBase + 3); ix.Add(vBase + 2);
        }

        int emittedCount = 0;
        int maxEmit = (isCube || isDiamond) ? 20000 : 50000;
        for (int i = 0; i < simCount; i++)
        {
            if (emittedCount >= maxEmit) break;
            if (!ParticleSimulationMath.TryEvaluateParticle(
                i, in cfg, in emitterWorld, texW, texH, spawnPts,
                out Vector3 pos, out Vector3 vel, out Vector3 rotRad, out Vector3 scale3D, out Vector4 colLin))
                continue;

            float effAlpha = colLin.W * opacity;
            if (effAlpha <= 0.01f) continue;
            emittedCount++;

            int bucket;
            if (cfg.HueVariation > 0.05f || cfg.RandomSatRange > 0.05f || cfg.RandomLumRange > 0.05f || cfg.UseSourceColor)
            {
                float maxC = MathF.Max(colLin.X, MathF.Max(colLin.Y, colLin.Z));
                float minC = MathF.Min(colLin.X, MathF.Min(colLin.Y, colLin.Z));
                float delta = maxC - minC;
                if (delta < 0.06f * MathF.Max(maxC, 0.25f))
                {
                    bucket = 0;
                }
                else
                {
                    float hue6 = maxC == colLin.X
                        ? ((colLin.Y - colLin.Z) / delta + 6f) % 6f
                        : (maxC == colLin.Y
                            ? (colLin.Z - colLin.X) / delta + 2f
                            : (colLin.X - colLin.Y) / delta + 4f);
                    bucket = 1 + Math.Clamp((int)(hue6 * ((Buckets - 1) / 6.0f)), 0, Buckets - 2);
                }
            }
            else
            {
                bucket = (int)Math.Clamp(((long)i * Buckets) / Math.Max(1, simCount), 0, Buckets - 1);
            }
            bucketColorSum[bucket] += new Vector4(colLin.X, colLin.Y, colLin.Z, effAlpha);
            bucketCount[bucket]++;

            var vs = bucketVerts[bucket];
            var ix = bucketIdx[bucket];

            if (isCube || isDiamond)
            {
                Matrix4x4 rotM = Matrix4x4.CreateRotationX(rotRad.X) * Matrix4x4.CreateRotationY(rotRad.Y) * Matrix4x4.CreateRotationZ(rotRad.Z);
                Matrix4x4 xf = Matrix4x4.CreateScale(scale3D.X, scale3D.Y, scale3D.Z) * rotM * Matrix4x4.CreateTranslation(pos);
                if (isCube)
                {
                    ReadOnlySpan<(Vector3 v0, Vector3 v1, Vector3 v2, Vector3 v3, Vector3 n)> faces = new (Vector3, Vector3, Vector3, Vector3, Vector3)[]
                    {
                        (new(-0.5f, -0.5f, -0.5f), new(0.5f, -0.5f, -0.5f), new(-0.5f, 0.5f, -0.5f), new(0.5f, 0.5f, -0.5f), new(0, 0, -1)),
                        (new(0.5f, -0.5f, 0.5f), new(-0.5f, -0.5f, 0.5f), new(0.5f, 0.5f, 0.5f), new(-0.5f, 0.5f, 0.5f), new(0, 0, 1)),
                        (new(0.5f, -0.5f, -0.5f), new(0.5f, -0.5f, 0.5f), new(0.5f, 0.5f, -0.5f), new(0.5f, 0.5f, 0.5f), new(1, 0, 0)),
                        (new(-0.5f, -0.5f, 0.5f), new(-0.5f, -0.5f, -0.5f), new(-0.5f, 0.5f, 0.5f), new(-0.5f, 0.5f, -0.5f), new(-1, 0, 0)),
                        (new(-0.5f, -0.5f, 0.5f), new(0.5f, -0.5f, 0.5f), new(-0.5f, -0.5f, -0.5f), new(0.5f, -0.5f, -0.5f), new(0, -1, 0)),
                        (new(-0.5f, 0.5f, -0.5f), new(0.5f, 0.5f, -0.5f), new(-0.5f, 0.5f, 0.5f), new(0.5f, 0.5f, 0.5f), new(0, 1, 0)),
                    };
                    for (int f = 0; f < 6; f++)
                    {
                        var (a, b, c, d, fn) = faces[f];
                        AppendQuad(vs, ix,
                            Vector3.Transform(a, xf), Vector3.Transform(b, xf),
                            Vector3.Transform(c, xf), Vector3.Transform(d, xf),
                            Vector3.Normalize(Vector3.TransformNormal(fn, rotM)));
                    }
                }
                else
                {
                    Vector3 top = Vector3.Transform(new Vector3(0f, -0.55f, 0f), xf);
                    Vector3 bot = Vector3.Transform(new Vector3(0f, 0.55f, 0f), xf);
                    Vector3[] ring =
                    {
                        Vector3.Transform(new( 0.5f, 0f,  0f), xf),
                        Vector3.Transform(new( 0f,   0f,  0.5f), xf),
                        Vector3.Transform(new(-0.5f, 0f,  0f), xf),
                        Vector3.Transform(new( 0f,   0f, -0.5f), xf),
                    };
                    for (int t = 0; t < 4; t++)
                    {
                        Vector3 ra = ring[t];
                        Vector3 rb = ring[(t + 1) & 3];
                        Vector3 n1 = Vector3.Normalize(Vector3.Cross(rb - top, ra - top));
                        AppendTri(vs, ix, top, rb, ra, n1);
                        Vector3 n2 = Vector3.Normalize(Vector3.Cross(ra - bot, rb - bot));
                        AppendTri(vs, ix, bot, ra, rb, n2);
                    }
                }
            }
            else
            {
                Vector3 axisU, axisV, nQuad;
                float hw = scale3D.X * 0.5f;
                float hh = scale3D.Y * 0.5f * srcAspect;
                if (cfg.OrientationMode == ParticleOrientationMode.VelocityAligned)
                {
                    float sMag = vel.Length();
                    Vector3 vDir = Vector3.Normalize(camPos - pos);
                    Vector3 up = sMag > 1e-3f ? (vel / sMag) : -camDown;
                    Vector3 side = Vector3.Cross(up, vDir);
                    side = side.LengthSquared() > 1e-6f ? Vector3.Normalize(side) : camRight;
                    float stretch = 1f + Math.Clamp(sMag * 0.0025f * MathF.Max(0f, cfg.VelocityStretch), 0f, 12f);
                    axisU = side * hw;
                    axisV = up * (hh * stretch);
                    nQuad = vDir;
                }
                else if (cfg.OrientationMode == ParticleOrientationMode.VelocityAligned2D)
                {
                    float vx = Vector3.Dot(vel, camRight);
                    float vy = Vector3.Dot(vel, camDown);
                    float mag2 = MathF.Sqrt(vx * vx + vy * vy);
                    float dx = mag2 > 1e-3f ? vx / mag2 : 0f;
                    float dy = mag2 > 1e-3f ? vy / mag2 : 1f;
                    Vector3 ax0 = Vector3.Normalize(dy * camRight - dx * camDown);
                    Vector3 ay0 = Vector3.Normalize(dx * camRight + dy * camDown);
                    float cR = MathF.Cos(rotRad.Z), sR = MathF.Sin(rotRad.Z);
                    float stretch = 1f + Math.Clamp(mag2 * 0.0025f * MathF.Max(0f, cfg.VelocityStretch), 0f, 12f);
                    axisU = Vector3.Normalize(ax0 * cR + ay0 * sR) * hw;
                    axisV = Vector3.Normalize(-ax0 * sR + ay0 * cR) * (hh * stretch);
                    nQuad = camFwd;
                }
                else if (cfg.OrientationMode == ParticleOrientationMode.BillboardY)
                {
                    Vector3 toCamXZ = new(camPos.X - pos.X, 0f, camPos.Z - pos.Z);
                    Vector3 az = toCamXZ.LengthSquared() > 1e-6f ? Vector3.Normalize(toCamXZ) : Vector3.UnitZ;
                    Vector3 ay = Vector3.UnitY;
                    Vector3 ax = Vector3.Cross(ay, az);
                    ax = ax.LengthSquared() > 1e-6f ? Vector3.Normalize(ax) : Vector3.UnitX;
                    az = Vector3.Normalize(Vector3.Cross(ax, ay));
                    float cR = MathF.Cos(rotRad.Z), sR = MathF.Sin(rotRad.Z);
                    axisU = (ax * cR + ay * sR) * hw;
                    axisV = (-ax * sR + ay * cR) * hh;
                    nQuad = az;
                }
                else if (cfg.OrientationMode == ParticleOrientationMode.Free3D)
                {
                    Matrix4x4 rotM = Matrix4x4.CreateRotationX(rotRad.X) * Matrix4x4.CreateRotationY(rotRad.Y) * Matrix4x4.CreateRotationZ(rotRad.Z);
                    axisU = Vector3.TransformNormal(Vector3.UnitX, rotM) * hw;
                    axisV = Vector3.TransformNormal(Vector3.UnitY, rotM) * hh;
                    nQuad = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, rotM));
                }
                else
                {
                    float cR = MathF.Cos(rotRad.Z), sR = MathF.Sin(rotRad.Z);
                    axisU = (camRight * cR + camDown * sR) * hw;
                    axisV = (-camRight * sR + camDown * cR) * hh;
                    nQuad = camFwd;
                }

                AppendQuad(vs, ix,
                    pos - axisU - axisV,
                    pos + axisU - axisV,
                    pos - axisU + axisV,
                    pos + axisU + axisV,
                    nQuad);
            }
        }

        var mergedVerts = new List<ModelVertex>();
        var mergedIdx = new List<uint>();
        var parts = new List<(int IndexOffset, int IndexCount)>();
        int matBase = _frameMaterials.Count;
        var itemMat = item.Material;
        float metallic = itemMat.Enabled ? Math.Clamp(itemMat.Metallic, 0f, 1f) : 0f;
        float rough = itemMat.Enabled ? Math.Clamp(itemMat.Roughness, 0.02f, 1f) : Math.Clamp(MathF.Max(defaultRoughness, 0.35f), 0.02f, 1f);
        float clearcoat = itemMat.Enabled ? Math.Clamp(itemMat.Clearcoat, 0f, 1f) : 0f;

        for (int b = 0; b < Buckets; b++)
        {
            if (bucketCount[b] == 0 || bucketIdx[b].Count == 0) continue;

            uint vOff = (uint)mergedVerts.Count;
            int idxStart = mergedIdx.Count;
            mergedVerts.AddRange(bucketVerts[b]);
            for (int k = 0; k < bucketIdx[b].Count; k++)
                mergedIdx.Add(vOff + bucketIdx[b][k]);
            parts.Add((idxStart, bucketIdx[b].Count));

            Vector4 avg = bucketColorSum[b] / bucketCount[b];
            Vector3 emVec = new Vector3(avg.X, avg.Y, avg.Z) * MathF.Max(0f, cfg.EmissiveIntensity);
            if (itemMat.Enabled && itemMat.EmissiveColor.W > 0f)
                emVec += new Vector3(itemMat.EmissiveColor.X, itemMat.EmissiveColor.Y, itemMat.EmissiveColor.Z) * itemMat.EmissiveColor.W;

            float alpha = Math.Clamp(avg.W, 0f, 1f);
            int cFlags = CyclesMaterialFlags.None;
            if (alpha >= 0.999f) cFlags |= CyclesMaterialFlags.OpaqueShadow;
            if (item.DisableLighting) cFlags |= CyclesMaterialFlags.Unlit;

            _frameMaterials.Add(new CyclesMaterial
            {
                BaseColor = new Vector4(avg.X, avg.Y, avg.Z, alpha),
                EmissiveColor = new Vector4(emVec, (cfg.EmissiveIntensity > 0.01f || cfg.BlendMode == ParticleBlendMode.Additive) ? 1f : 0f),
                PbrParams = new Vector4(metallic, rough, 0f, 1.45f),
                CoatAndSubsurface = new Vector4(clearcoat, 0.08f, 0f, 0f),
                AlbedoSlice = -1,
                NormalSlice = -1,
                RoughMetalSlice = -1,
                EmissiveSlice = -1,
                TransmissionSlice = -1,
                RoughMetalPacking = 0,
                NormalScale = 1f,
                Flags = cFlags,
                LayerUvTransform = new Vector4(1f, 1f, 0f, 0f),
                LayerUvExtra = Vector4.Zero,
                SheenAndExtra = new Vector4(0f, 0f, 0f, 0.004f),
            });
        }

        if (mergedIdx.Count < 3 || parts.Count == 0) return;

        var blas = CyclesBvhBuilder.BuildBlas(mergedVerts.ToArray(), mergedIdx.ToArray(), parts.ToArray());
        var (blasNodeBase, triBase) = AppendBlasOnce(blas, blasOffsets);
        int effMatCount = _frameMaterials.Count - matBase;
        CollectEmissiveTrianglesForInstance(blas, Matrix4x4.Identity, matBase, effMatCount);

        bool allOpaque = effMatCount > 0;
        for (int mi = 0; mi < effMatCount && allOpaque; mi++)
        {
            if ((_frameMaterials[matBase + mi].Flags & CyclesMaterialFlags.OpaqueShadow) == 0)
                allOpaque = false;
        }

        _frameInstances.Add(new CyclesInstance
        {
            InvWorld = Matrix4x4.Identity,
            World = Matrix4x4.Identity,
            WorldBoundsMin = blas.LocalMin,
            BlasRootNode = blasNodeBase,
            WorldBoundsMax = blas.LocalMax,
            TriBaseOffset = triBase,
            MaterialBaseOffset = matBase,
            Flags = allOpaque ? CyclesInstanceFlags.AllOpaque : CyclesInstanceFlags.None,
            Opacity = opacity,
        });
    }

    private (int BlasNodeBase, int TriBase) AppendBlasOnce(
        CyclesBlas blas,
        Dictionary<CyclesBlas, (int BlasNodeBase, int TriBase)> offsets)
    {
        if (offsets.TryGetValue(blas, out var existing))
            return existing;

        int nodeBase = _frameBlasNodes.Count;
        int triBase = _frameTriPos.Count;

        for (int i = 0; i < blas.Nodes.Length; i++)
        {
            var n = blas.Nodes[i];
            if (n.TriCount > 0)
            {
                n.LeftFirst += triBase;
            }
            else if (blas.Nodes.Length > 1)
            {
                n.LeftFirst += nodeBase;
            }
            _frameBlasNodes.Add(n);
        }

        _frameTriPos.AddRange(blas.TriPos);
        _frameTriAttr.AddRange(blas.TriAttr);

        var entry = (nodeBase, triBase);
        offsets[blas] = entry;
        _frameBlasGeomIds.Add(blas.GeometryId);
        _frameBlasSpans.Add(new CyclesBlasSpan(blas.GeometryId, triBase, blas.TriPos.Length));
        return entry;
    }

    private CyclesBlas GetOrCreateUnitQuadBlas()
    {
        if (_unitQuadBlas != null)
            return _unitQuadBlas;

        var verts = new ModelVertex[]
        {
            new() { Position = new Vector3(-0.5f, -0.5f, 0f), Normal = new Vector3(0f, 0f, 1f), TexCoord = new Vector2(0f, 0f), Color = Vector4.One },
            new() { Position = new Vector3(+0.5f, -0.5f, 0f), Normal = new Vector3(0f, 0f, 1f), TexCoord = new Vector2(1f, 0f), Color = Vector4.One },
            new() { Position = new Vector3(+0.5f, +0.5f, 0f), Normal = new Vector3(0f, 0f, 1f), TexCoord = new Vector2(1f, 1f), Color = Vector4.One },
            new() { Position = new Vector3(-0.5f, +0.5f, 0f), Normal = new Vector3(0f, 0f, 1f), TexCoord = new Vector2(0f, 1f), Color = Vector4.One },
        };
        uint[] indices = { 0, 1, 2, 0, 2, 3 };
        _unitQuadBlas = CyclesBvhBuilder.BuildBlas(verts, indices, Array.Empty<(int, int)>());
        return _unitQuadBlas;
    }

    private CyclesBlas? GetOrBuildModelBlas(ID3D11Device d3d, ID3D11DeviceContext ctx, ObjModelData model)
    {
        string key = $"OBJ:{model.GeometryUniqueId:X}:{model.VertexBuffer.NativePointer:X}:{model.IndexBuffer.NativePointer:X}:{model.IndexCount}:{model.Parts.Length}:{model.DeformSignature:X}:{model.PartMaskSignature:X}";
        if (TryGetCachedBlas(d3d.NativePointer, key, out var cached))
            return cached;

        ModelVertex[]? verts = model.GetResolvedCpuVertices();
        uint[]? indices = model.CpuIndices;

        if (verts == null || indices == null)
        {
            if (!TryReadbackModelBuffers(d3d, ctx, model.VertexBuffer, model.IndexBuffer, model.IndexCount, out verts, out indices)
                || verts == null || indices == null)
                return null;
        }

        var partRanges = new (int IndexOffset, int IndexCount)[model.Parts.Length];
        for (int i = 0; i < model.Parts.Length; i++)
            partRanges[i] = (model.Parts[i].IndexOffset, model.Parts[i].IndexCount);

        var blas = CyclesBvhBuilder.BuildBlas(verts, indices, partRanges);
        StoreCachedBlas(d3d.NativePointer, key, blas);
        return blas;
    }

    private CyclesBlas? GetOrBuildPartSubsetBlas(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        ObjModelData model,
        bool[] includePart,
        ulong subsetHash,
        string tag)
    {
        // Keyed without PartMaskSignature so transforming a sub-part reuses the same BLAS.
        string key = $"OBJ:{model.GeometryUniqueId:X}:{model.VertexBuffer.NativePointer:X}:{model.IndexBuffer.NativePointer:X}:{model.IndexCount}:{model.Parts.Length}:{model.DeformSignature:X}:{tag}:{subsetHash:X}";
        if (TryGetCachedBlas(d3d.NativePointer, key, out var cached))
            return cached;

        ModelVertex[]? verts = model.GetResolvedCpuVertices();
        uint[]? indices = model.CpuIndices;
        if (verts == null || indices == null)
        {
            if (!TryReadbackModelBuffers(d3d, ctx, model.VertexBuffer, model.IndexBuffer, model.IndexCount, out verts, out indices)
                || verts == null || indices == null)
                return null;
        }

        var partRanges = new (int IndexOffset, int IndexCount)[model.Parts.Length];
        for (int i = 0; i < model.Parts.Length; i++)
            partRanges[i] = includePart[i]
                ? (model.Parts[i].IndexOffset, model.Parts[i].IndexCount)
                : (0, 0);

        var blas = CyclesBvhBuilder.BuildBlas(verts, indices, partRanges);
        StoreCachedBlas(d3d.NativePointer, key, blas);
        return blas;
    }

    private CyclesBlas? GetOrBuildFilteredModelBlas(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        ObjModelData model,
        bool wantOpaque,
        bool[] partOpaque,
        ulong opaqueMaskHash)
    {
        string key = $"OBJ:{model.GeometryUniqueId:X}:{model.VertexBuffer.NativePointer:X}:{model.IndexBuffer.NativePointer:X}:{model.IndexCount}:{model.Parts.Length}:{model.DeformSignature:X}:{model.PartMaskSignature:X}:{(wantOpaque ? "OPQ" : "ALP")}:{opaqueMaskHash:X}";
        if (TryGetCachedBlas(d3d.NativePointer, key, out var cached))
            return cached;

        ModelVertex[]? verts = model.GetResolvedCpuVertices();
        uint[]? indices = model.CpuIndices;

        if (verts == null || indices == null)
        {
            if (!TryReadbackModelBuffers(d3d, ctx, model.VertexBuffer, model.IndexBuffer, model.IndexCount, out verts, out indices)
                || verts == null || indices == null)
                return null;
        }

        var partRanges = new (int IndexOffset, int IndexCount)[model.Parts.Length];
        for (int i = 0; i < model.Parts.Length; i++)
            partRanges[i] = partOpaque[i] == wantOpaque
                ? (model.Parts[i].IndexOffset, model.Parts[i].IndexCount)
                : (0, 0);

        var blas = CyclesBvhBuilder.BuildBlas(verts, indices, partRanges);
        StoreCachedBlas(d3d.NativePointer, key, blas);
        return blas;
    }

    private CyclesBlas GetOrBuildEditableBlas(
        IntPtr devicePtr,
        string key,
        float texW,
        float texH,
        Func<EditableMesh> factory)
    {
        if (TryGetCachedBlas(devicePtr, key, out var cached))
            return cached;

        var mesh = factory();
        var blas = BuildBlasFromEffectEditableMesh(mesh, texW, texH);
        StoreCachedBlas(devicePtr, key, blas);
        return blas;
    }

    private CyclesBlas GetOrBuildMeshDeformBlas(
        IntPtr devicePtr,
        string key,
        float texW,
        float texH,
        int subdiv,
        in Lattice3DData lattice)
    {
        if (TryGetCachedBlas(devicePtr, key, out var cached))
            return cached;

        int rowVerts = subdiv + 1;
        float refZ = 0.5f * (texW + texH);
        bool active = Lattice3DSolver.HasAnyNonZeroOffset(in lattice);
        float invSub = 1f / subdiv;
        float eps = MathF.Min(0.01f, 0.25f * invSub);

        var verts = new ModelVertex[rowVerts * rowVerts];
        for (int iy = 0; iy < rowVerts; iy++)
        {
            float v = iy * invSub;
            for (int ix = 0; ix < rowVerts; ix++)
            {
                float u = ix * invSub;
                Vector3 pos;
                Vector3 norm;
                if (!active)
                {
                    pos = new Vector3(u - 0.5f, v - 0.5f, 0f);
                    norm = new Vector3(0f, 0f, -1f);
                }
                else
                {
                    Vector3 d = Lattice3DSolver.EvaluateDisplacementFraction(in lattice, u, v, 0.5f);
                    pos = new Vector3((u - 0.5f) + d.X, (v - 0.5f) + d.Y, d.Z * refZ);

                    float u1 = MathF.Min(1f, u + eps);
                    float u0 = MathF.Max(0f, u - eps);
                    Vector3 dU1 = Lattice3DSolver.EvaluateDisplacementFraction(in lattice, u1, v, 0.5f);
                    Vector3 dU0 = Lattice3DSolver.EvaluateDisplacementFraction(in lattice, u0, v, 0.5f);
                    Vector3 pU1 = new((u1 - 0.5f + dU1.X) * texW, (v - 0.5f + dU1.Y) * texH, dU1.Z * refZ);
                    Vector3 pU0 = new((u0 - 0.5f + dU0.X) * texW, (v - 0.5f + dU0.Y) * texH, dU0.Z * refZ);

                    float v1 = MathF.Min(1f, v + eps);
                    float v0 = MathF.Max(0f, v - eps);
                    Vector3 dV1 = Lattice3DSolver.EvaluateDisplacementFraction(in lattice, u, v1, 0.5f);
                    Vector3 dV0 = Lattice3DSolver.EvaluateDisplacementFraction(in lattice, u, v0, 0.5f);
                    Vector3 pV1 = new((u - 0.5f + dV1.X) * texW, (v1 - 0.5f + dV1.Y) * texH, dV1.Z * refZ);
                    Vector3 pV0 = new((u - 0.5f + dV0.X) * texW, (v0 - 0.5f + dV0.Y) * texH, dV0.Z * refZ);

                    Vector3 c = Vector3.Cross(pV1 - pV0, pU1 - pU0);
                    if (c.LengthSquared() > 1e-10f)
                    {
                        // Pre-multiply X/Y by texW/texH so mul((float3x3)InvWorld, localNs) restores pixel-space normal direction.
                        Vector3 scaled = new(c.X * texW, c.Y * texH, c.Z);
                        float sLenSq = scaled.LengthSquared();
                        norm = sLenSq > 1e-12f ? scaled / MathF.Sqrt(sLenSq) : new Vector3(0f, 0f, -1f);
                    }
                    else
                    {
                        norm = new Vector3(0f, 0f, -1f);
                    }
                }
                verts[iy * rowVerts + ix] = new ModelVertex
                {
                    Position = pos,
                    Normal = norm,
                    TexCoord = new Vector2(u, v),
                    Color = Vector4.One,
                };
            }
        }

        var indices = new uint[subdiv * subdiv * 6];
        int k = 0;
        for (int y = 0; y < subdiv; y++)
        {
            uint r0 = (uint)(y * rowVerts);
            uint r1 = (uint)((y + 1) * rowVerts);
            for (int x = 0; x < subdiv; x++)
            {
                uint ux = (uint)x;
                indices[k++] = r0 + ux;
                indices[k++] = r1 + ux;
                indices[k++] = r0 + ux + 1;

                indices[k++] = r0 + ux + 1;
                indices[k++] = r1 + ux;
                indices[k++] = r1 + ux + 1;
            }
        }

        var blas = CyclesBvhBuilder.BuildBlas(verts, indices, Array.Empty<(int, int)>());
        StoreCachedBlas(devicePtr, key, blas);
        return blas;
    }

    private static CyclesBlas BuildBlasFromEffectEditableMesh(EditableMesh mesh, float texW, float texH)
    {
        float w = MathF.Max(1f, texW);
        float h = MathF.Max(1f, texH);
        float refScale = 0.5f * MathF.Max(w, h);
        float scaleX = refScale / w;
        float scaleY = refScale / h;

        var verts = new List<ModelVertex>(mesh.Faces.Count * 4);
        var capIdx = new List<uint>(mesh.Faces.Count * 3);
        var sideIdx = new List<uint>(mesh.Faces.Count * 3);

        for (int fi = 0; fi < mesh.Faces.Count; fi++)
        {
            var f = mesh.Faces[fi];
            var vi = f.VertexIndices;
            int n = vi.Count;
            if (n < 3) continue;

            bool hasFaceUvs = f.FaceUVs.Count == n;
            bool hasCornerNorms = f.FaceCornerNormals != null && f.FaceCornerNormals.Count == n;
            var target = f.MaterialIndex != 0 ? sideIdx : capIdx;

            uint baseVert = (uint)verts.Count;
            bool valid = true;
            for (int c = 0; c < n; c++)
            {
                int vIndex = vi[c];
                if ((uint)vIndex >= (uint)mesh.Vertices.Count)
                {
                    valid = false;
                    break;
                }
                var ev = mesh.Vertices[vIndex];
                Vector2 uv = hasFaceUvs ? f.FaceUVs[c] : ev.UV;

                Vector3 emN;
                if (hasCornerNorms)
                    emN = f.FaceCornerNormals![c];
                else if (!f.Smooth && f.FaceNormal.LengthSquared() > 1e-8f)
                    emN = f.FaceNormal;
                else
                    emN = ev.Normal;

                Vector3 localPos = new(ev.Position.X * scaleX, -ev.Position.Y * scaleY, ev.Position.Z * refScale);
                Vector3 localNormRaw = new(emN.X * w, -emN.Y * h, emN.Z);
                float nLenSq = localNormRaw.LengthSquared();
                Vector3 localNorm = nLenSq > 1e-12f ? localNormRaw / MathF.Sqrt(nLenSq) : new Vector3(0f, 0f, -1f);

                verts.Add(new ModelVertex
                {
                    Position = localPos,
                    Normal = localNorm,
                    TexCoord = uv,
                    Color = new Vector4(1f, 1f, 1f, ev.Color.W),
                });
            }

            if (!valid)
            {
                verts.RemoveRange((int)baseVert, verts.Count - (int)baseVert);
                continue;
            }

            for (int c = 1; c + 1 < n; c++)
            {
                target.Add(baseVert);
                target.Add(baseVert + (uint)c);
                target.Add(baseVert + (uint)(c + 1));
            }
        }

        int capCount = capIdx.Count;
        int sideCount = sideIdx.Count;
        var allIdx = new uint[capCount + sideCount];
        capIdx.CopyTo(allIdx, 0);
        sideIdx.CopyTo(allIdx, capCount);

        var parts = sideCount > 0
            ? new (int, int)[] { (0, capCount), (capCount, sideCount) }
            : new (int, int)[] { (0, capCount) };

        return CyclesBvhBuilder.BuildBlas(verts.ToArray(), allIdx, parts);
    }

    private static unsafe bool TryReadbackModelBuffers(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        ID3D11Buffer vb,
        ID3D11Buffer ib,
        int indexCount,
        out ModelVertex[]? verts,
        out uint[]? indices)
    {
        verts = null;
        indices = null;
        if (indexCount < 3 || vb.NativePointer == IntPtr.Zero || ib.NativePointer == IntPtr.Zero)
            return false;

        int vStride = Unsafe.SizeOf<ModelVertex>();
        var vbDesc = vb.Description;
        var ibDesc = ib.Description;
        int vCount = vbDesc.ByteWidth / vStride;
        int iCount = Math.Min(indexCount, ibDesc.ByteWidth / sizeof(uint));
        if (vCount <= 0 || iCount < 3)
            return false;

        try
        {
            using var stagVb = d3d.CreateBuffer(new BufferDescription(vbDesc.ByteWidth, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
            using var stagIb = d3d.CreateBuffer(new BufferDescription(ibDesc.ByteWidth, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
            ctx.CopyResource(stagVb, vb);
            ctx.CopyResource(stagIb, ib);

            verts = new ModelVertex[vCount];
            var mapV = ctx.Map(stagVb, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                var srcSpan = new ReadOnlySpan<ModelVertex>(mapV.DataPointer.ToPointer(), vCount);
                srcSpan.CopyTo(verts);
            }
            finally
            {
                ctx.Unmap(stagVb, 0);
            }

            indices = new uint[iCount];
            var mapI = ctx.Map(stagIb, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                var srcSpan = new ReadOnlySpan<uint>(mapI.DataPointer.ToPointer(), iCount);
                srcSpan.CopyTo(indices);
            }
            finally
            {
                ctx.Unmap(stagIb, 0);
            }

            return true;
        }
        catch
        {
            verts = null;
            indices = null;
            return false;
        }
    }

    private static CyclesMaterial BuildCyclesMaterialFromObjPart(
        ID3D11Device d3d,
        IntPtr d3dPtr,
        ObjModelData model,
        in ObjPartRenderInfo part,
        in MaterialOverrideParameters matOverride,
        ID3D11ShaderResourceView? overrideNormalSrv,
        ID3D11ShaderResourceView? overrideRoughSrv,
        in Vector4 overrideTintSrgb,
        float opacity,
        float defaultRoughness,
        CyclesTextureAtlas atlas,
        bool disableLighting = false)
    {
        var baseColSrgb = part.BaseColor * model.TintColor * overrideTintSrgb;
        var baseColLin = new Vector4(
            SrgbToLinear(baseColSrgb.X),
            SrgbToLinear(baseColSrgb.Y),
            SrgbToLinear(baseColSrgb.Z),
            Math.Clamp(baseColSrgb.W * opacity, 0f, 1f));

        ID3D11ShaderResourceView? layerAlbedoSrv = part.LayerTextureAlbedoLayerPlusOne > 0
            ? ShadingSrvIfValid(LayerTextureRegistry.TryGetSrv(d3d, part.LayerTextureAlbedoLayerPlusOne - 1), d3dPtr)
            : null;
        ID3D11ShaderResourceView? activeAlbedo = layerAlbedoSrv
            ?? (IsSameDevice(part.Texture, d3dPtr) ? part.Texture : null);
        int albedoSlice = atlas.RegisterTexture(activeAlbedo, isDynamic: layerAlbedoSrv != null);

        ID3D11ShaderResourceView? layerEmissiveSrv = part.LayerTextureEmissiveLayerPlusOne > 0
            ? ShadingSrvIfValid(LayerTextureRegistry.TryGetSrv(d3d, part.LayerTextureEmissiveLayerPlusOne - 1), d3dPtr)
            : null;
        ID3D11ShaderResourceView? activeEmissive = layerEmissiveSrv
            ?? (IsSameDevice(part.EmissiveTexture, d3dPtr) ? part.EmissiveTexture : null);

        ID3D11ShaderResourceView? activeNormal = (matOverride.Enabled && IsSameDevice(overrideNormalSrv, d3dPtr))
            ? overrideNormalSrv
            : (IsSameDevice(part.NormalTexture, d3dPtr) ? part.NormalTexture : null);
        float normScale = (matOverride.Enabled && IsSameDevice(overrideNormalSrv, d3dPtr))
            ? matOverride.NormalStrength
            : (part.NormalScale > 0f ? part.NormalScale : 1f);
        int normalSlice = atlas.RegisterTexture(activeNormal, isDynamic: false);

        ID3D11ShaderResourceView? activeRoughMetal = (matOverride.Enabled && IsSameDevice(overrideRoughSrv, d3dPtr))
            ? overrideRoughSrv
            : (IsSameDevice(part.RoughnessMetallicTexture, d3dPtr) ? part.RoughnessMetallicTexture : null);
        int rmPacking = (matOverride.Enabled && IsSameDevice(overrideRoughSrv, d3dPtr))
            ? 2
            : (activeRoughMetal != null ? part.RoughMetalPacking : 0);
        int roughMetalSlice = atlas.RegisterTexture(activeRoughMetal, isDynamic: false);

        ID3D11ShaderResourceView? activeTrans = (matOverride.Enabled && matOverride.Transmission > 0.001f)
            ? null
            : (IsSameDevice(part.TransmissionTexture, d3dPtr) ? part.TransmissionTexture : null);
        int transSlice = atlas.RegisterTexture(activeTrans, isDynamic: false);

        float metallic = matOverride.Enabled
            ? matOverride.Metallic
            : (model.OverrideMaterial ? model.OverrideMetallic : part.Metallic);
        float roughness = matOverride.Enabled
            ? matOverride.Roughness
            : (model.OverrideMaterial ? model.OverrideRoughness : part.Roughness);
        if (roughness < 0f) roughness = defaultRoughness;
        roughness = Math.Clamp(roughness, 0.02f, 1f);
        metallic = Math.Clamp(metallic, 0f, 1f);

        float transmission = matOverride.Enabled
            ? matOverride.Transmission
            : (activeTrans != null ? MathF.Max(part.Transmission, 1f) : part.Transmission);
        float ior = matOverride.Enabled && matOverride.Ior > 1.0f
            ? matOverride.Ior
            : (part.Ior > 1.0f ? part.Ior : 1.5f);
        float coatWeight = matOverride.Enabled ? matOverride.Clearcoat : part.CoatWeight;
        float coatRough = part.CoatRoughness > 0f ? part.CoatRoughness : 0.08f;

        Vector3 emissiveLin = new Vector3(
            SrgbToLinear(part.EmissiveColor.X),
            SrgbToLinear(part.EmissiveColor.Y),
            SrgbToLinear(part.EmissiveColor.Z)) * (part.EmissiveColor.W * model.EmissiveMultiplier);
        if (matOverride.Enabled && matOverride.EmissiveColor.W > 0f)
        {
            emissiveLin += new Vector3(
                matOverride.EmissiveColor.X,
                matOverride.EmissiveColor.Y,
                matOverride.EmissiveColor.Z) * matOverride.EmissiveColor.W;
        }
        float emStrength = MathF.Max(emissiveLin.X, MathF.Max(emissiveLin.Y, emissiveLin.Z));
        int emissiveSlice = (emStrength > 1e-4f || layerEmissiveSrv != null)
            ? atlas.RegisterTexture(activeEmissive, isDynamic: layerEmissiveSrv != null)
            : -1;

        int flags = CyclesMaterialFlags.HasVertexColor;
        if (part.ForceOpaque) flags |= CyclesMaterialFlags.ForceOpaque;
        if (activeAlbedo != null && layerAlbedoSrv == null && ModelTextureLoader.IsFullyOpaqueTexture(activeAlbedo))
            flags |= CyclesMaterialFlags.ForceOpaque;
        if (part.IsDiffuseOnly) flags |= CyclesMaterialFlags.IsDiffuseOnly;
        if (layerAlbedoSrv != null) flags |= CyclesMaterialFlags.HasLayerAlbedo | CyclesMaterialFlags.IsPremultiplied;
        if (layerEmissiveSrv != null) flags |= CyclesMaterialFlags.HasLayerEmissive;
        if (matOverride.Enabled && matOverride.ShadowCatcher) flags |= CyclesMaterialFlags.ShadowCatcher;
        if (disableLighting) flags |= CyclesMaterialFlags.Unlit;
        float clampedTrans = Math.Clamp(transmission, 0f, 1f);
        if ((flags & CyclesMaterialFlags.ShadowCatcher) == 0 && clampedTrans <= 0.01f && baseColLin.W >= 0.999f && ((flags & CyclesMaterialFlags.ForceOpaque) != 0 || albedoSlice < 0))
            flags |= CyclesMaterialFlags.OpaqueShadow;

        bool isAlphaMask = (flags & CyclesMaterialFlags.ForceOpaque) == 0
            && clampedTrans <= 0.01f
            && baseColLin.W >= 0.99f
            && opacity >= 0.99f
            && activeAlbedo != null
            && layerAlbedoSrv == null
            && (part.AlphaCutoff > 0.001f || ModelTextureLoader.IsAlphaCutoutMaskTexture(activeAlbedo));
        float alphaCutoff = 0.004f;
        if (isAlphaMask)
        {
            flags |= CyclesMaterialFlags.AlphaMask;
            alphaCutoff = part.AlphaCutoff > 0.001f ? Math.Clamp(part.AlphaCutoff, 0.05f, 0.95f) : 0.45f;
        }

        float sssWeight = matOverride.Enabled ? Math.Clamp(matOverride.Subsurface, 0f, 1f) : Math.Clamp(part.SubsurfaceWeight, 0f, 1f);
        float sheenWeight = matOverride.Enabled ? Math.Clamp(matOverride.Sheen, 0f, 1f) : Math.Clamp(part.SheenWeight, 0f, 1f);
        float aniso = matOverride.Enabled ? Math.Clamp(matOverride.Anisotropic, 0f, 1f) : 0f;
        float anisoRotRad = matOverride.Enabled ? matOverride.AnisotropicRotationDeg * (MathF.PI / 180f) : 0f;
        Vector3 sssColorLin = (matOverride.Enabled && matOverride.Subsurface > 0.001f)
            ? matOverride.SubsurfaceColor
            : new Vector3(SrgbToLinear(part.SubsurfaceColor.X), SrgbToLinear(part.SubsurfaceColor.Y), SrgbToLinear(part.SubsurfaceColor.Z));

        return new CyclesMaterial
        {
            BaseColor = baseColLin,
            EmissiveColor = new Vector4(emissiveLin, emStrength),
            PbrParams = new Vector4(metallic, roughness, Math.Clamp(transmission, 0f, 1f), ior),
            CoatAndSubsurface = new Vector4(Math.Clamp(coatWeight, 0f, 1f), coatRough, sssWeight, sheenWeight),
            AlbedoSlice = albedoSlice,
            NormalSlice = normalSlice,
            RoughMetalSlice = roughMetalSlice,
            EmissiveSlice = emissiveSlice,
            TransmissionSlice = transSlice,
            RoughMetalPacking = rmPacking,
            NormalScale = normScale,
            Flags = flags,
            LayerUvTransform = part.LayerUvTransform == default ? new Vector4(1f, 1f, 0f, 0f) : part.LayerUvTransform,
            LayerUvExtra = new Vector4(part.LayerUvRotationRad, part.LayerFlipV ? 1f : 0f, aniso, anisoRotRad),
            SheenAndExtra = new Vector4(sssColorLin.X, sssColorLin.Y, sssColorLin.Z, alphaCutoff),
        };
    }

    private static CyclesMaterial BuildCyclesMaterialFor2DSurface(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        in MaterialOverrideParameters mat,
        int albedoSlice,
        float opacity,
        float fallbackRoughness,
        bool isPremultiplied,
        bool clampUv,
        Vector4? sideOverrideBaseColorSrgb,
        CyclesTextureAtlas atlas,
        bool disableLighting = false)
    {
        Vector4 baseColLin;
        if (sideOverrideBaseColorSrgb is { } sideSrgb)
        {
            baseColLin = new Vector4(
                SrgbToLinear(sideSrgb.X),
                SrgbToLinear(sideSrgb.Y),
                SrgbToLinear(sideSrgb.Z),
                Math.Clamp(sideSrgb.W * opacity, 0f, 1f));
        }
        else if (mat.Enabled)
        {
            baseColLin = new Vector4(mat.TintColor.X, mat.TintColor.Y, mat.TintColor.Z, Math.Clamp(mat.TintColor.W * opacity, 0f, 1f));
        }
        else
        {
            baseColLin = new Vector4(1f, 1f, 1f, opacity);
        }

        int normalSlice = -1;
        int roughSlice = -1;
        float metallic = mat.Enabled ? Math.Clamp(mat.Metallic, 0f, 1f) : 0f;
        float roughness = mat.Enabled ? Math.Clamp(mat.Roughness, 0.02f, 1f) : Math.Clamp(fallbackRoughness, 0.02f, 1f);
        float clearcoat = mat.Enabled ? Math.Clamp(mat.Clearcoat, 0f, 1f) : 0f;
        float transmission = mat.Enabled ? Math.Clamp(mat.Transmission, 0f, 1f) : 0f;
        float ior = (mat.Enabled && mat.Ior > 1.0f) ? mat.Ior : 1.45f;
        float normScale = mat.Enabled ? mat.NormalStrength : 1f;
        float uvScale = (mat.Enabled && mat.UvScale > 0f) ? mat.UvScale : 1f;

        if (mat.Enabled && !string.IsNullOrEmpty(mat.NormalMapPath))
        {
            var nSrv = MaterialTextureCache.GetOrLoadSrv(d3d, ctx, mat.NormalMapPath);
            normalSlice = atlas.RegisterTexture(nSrv, isDynamic: false);
        }
        if (mat.Enabled && !string.IsNullOrEmpty(mat.RoughnessMapPath))
        {
            var rSrv = MaterialTextureCache.GetOrLoadSrv(d3d, ctx, mat.RoughnessMapPath);
            roughSlice = atlas.RegisterTexture(rSrv, isDynamic: false);
        }

        Vector3 emLin = (mat.Enabled && mat.EmissiveColor.W > 0f)
            ? new Vector3(mat.EmissiveColor.X, mat.EmissiveColor.Y, mat.EmissiveColor.Z) * mat.EmissiveColor.W
            : Vector3.Zero;

        int flags = CyclesMaterialFlags.None;
        if (isPremultiplied) flags |= CyclesMaterialFlags.IsPremultiplied;
        if (clampUv) flags |= CyclesMaterialFlags.ClampUv;
        if (mat.Enabled && mat.ShadowCatcher) flags |= CyclesMaterialFlags.ShadowCatcher;
        if (disableLighting) flags |= CyclesMaterialFlags.Unlit;
        if ((flags & CyclesMaterialFlags.ShadowCatcher) == 0 && transmission <= 0.01f && baseColLin.W >= 0.999f && albedoSlice < 0)
            flags |= CyclesMaterialFlags.OpaqueShadow;

        float subsurface = mat.Enabled ? Math.Clamp(mat.Subsurface, 0f, 1f) : 0f;
        float sheen = mat.Enabled ? Math.Clamp(mat.Sheen, 0f, 1f) : 0f;
        float aniso = mat.Enabled ? Math.Clamp(mat.Anisotropic, 0f, 1f) : 0f;
        float anisoRotRad = mat.Enabled ? mat.AnisotropicRotationDeg * (MathF.PI / 180f) : 0f;
        Vector3 sssColor = (mat.Enabled && subsurface > 0.001f) ? mat.SubsurfaceColor : Vector3.Zero;

        return new CyclesMaterial
        {
            BaseColor = baseColLin,
            EmissiveColor = new Vector4(emLin, mat.Enabled ? mat.EmissiveColor.W : 0f),
            PbrParams = new Vector4(metallic, roughness, transmission, ior),
            CoatAndSubsurface = new Vector4(clearcoat, 0.08f, subsurface, sheen),
            AlbedoSlice = albedoSlice,
            NormalSlice = normalSlice,
            RoughMetalSlice = roughSlice,
            EmissiveSlice = -1,
            TransmissionSlice = -1,
            RoughMetalPacking = roughSlice >= 0 ? 2 : 0,
            NormalScale = normScale,
            Flags = flags,
            LayerUvTransform = new Vector4(uvScale, uvScale, 0f, 0f),
            LayerUvExtra = new Vector4(0f, 0f, aniso, anisoRotRad),
            SheenAndExtra = new Vector4(sssColor.X, sssColor.Y, sssColor.Z, 0.004f),
        };
    }

    private void CollectEmissiveTrianglesForInstance(
        CyclesBlas blas,
        in Matrix4x4 world,
        int matBase,
        int matCount)
    {
        if (matCount <= 0 || blas.TriPos.Length == 0 || _frameEmissiveTris.Count >= MaxEmissiveTris)
            return;

        bool anyQualifying = false;
        for (int p = 0; p < matCount; p++)
        {
            var m = _frameMaterials[matBase + p];
            if (m.EmissiveSlice < 0 && m.EmissiveColor.W > 0.01f && (m.Flags & CyclesMaterialFlags.ShadowCatcher) == 0)
            {
                anyQualifying = true;
                break;
            }
        }
        if (!anyQualifying)
            return;

        int qualifyingTris = 0;
        var tris = blas.TriPos;
        for (int t = 0; t < tris.Length; t++)
        {
            int localPart = Math.Clamp(tris[t].LocalPartIdx, 0, matCount - 1);
            var m = _frameMaterials[matBase + localPart];
            if (m.EmissiveSlice < 0 && m.EmissiveColor.W > 0.01f && (m.Flags & CyclesMaterialFlags.ShadowCatcher) == 0)
            {
                qualifyingTris++;
            }
        }
        if (qualifyingTris == 0 || _frameEmissiveTris.Count + qualifyingTris > MaxEmissiveTris)
            return;

        for (int p = 0; p < matCount; p++)
        {
            var m = _frameMaterials[matBase + p];
            if (m.EmissiveSlice < 0 && m.EmissiveColor.W > 0.01f && (m.Flags & CyclesMaterialFlags.ShadowCatcher) == 0)
            {
                m.Flags |= CyclesMaterialFlags.EmissiveNee;
                _frameMaterials[matBase + p] = m;
            }
        }

        for (int t = 0; t < tris.Length; t++)
        {
            var tp = tris[t];
            int localPart = Math.Clamp(tp.LocalPartIdx, 0, matCount - 1);
            var m = _frameMaterials[matBase + localPart];
            if ((m.Flags & CyclesMaterialFlags.EmissiveNee) == 0)
                continue;

            Vector3 rad = new(m.EmissiveColor.X, m.EmissiveColor.Y, m.EmissiveColor.Z);
            float lum = 0.2126f * rad.X + 0.7152f * rad.Y + 0.0722f * rad.Z;
            if (lum <= 1e-5f)
                continue;

            Vector3 wP0 = Vector3.Transform(tp.P0, world);
            Vector3 wE1 = Vector3.TransformNormal(tp.E1, world);
            Vector3 wE2 = Vector3.TransformNormal(tp.E2, world);
            float area = 0.5f * Vector3.Cross(wE1, wE2).Length();
            if (area <= 1e-8f)
                continue;

            _frameEmissiveTris.Add(new CyclesEmissiveTri
            {
                P0 = wP0,
                Cdf = area * lum, // temporarily stores triangle radiant power
                E1 = wE1,
                Area = area,
                E2 = wE2,
                Pdf = lum,        // temporarily stores luminance; normalized in Collect
                Radiance = rad,
                _pad = 0f,
            });
        }
    }

    private static CyclesLight ConvertLight(LightData light)
    {
        var (forward, rightBasis, upBasis) = LightManager.ComputeAreaBasis(light);
        const float d2r = MathF.PI / 180f;

        float outerDeg, innerDeg;
        if (light.Type == LightType.Area)
        {
            outerDeg = Math.Clamp(light.AreaOuterAngle, 5f, 80f);
            innerDeg = Math.Clamp(light.AreaInnerAngle, 0f, outerDeg);
        }
        else
        {
            outerDeg = Math.Clamp(light.SpotOuterAngle, 0.1f, 89.5f);
            innerDeg = Math.Clamp(light.SpotInnerAngle, 0f, outerDeg);
        }

        var linearColor = new Vector3(
            SrgbToLinear(light.Color.X),
            SrgbToLinear(light.Color.Y),
            SrgbToLinear(light.Color.Z));

        float lightRadius = light.Type == LightType.Area
            ? LightManager.ComputeAreaLightSize(light)
            : (light.Type == LightType.Directional ? 0.025f : MathF.Max(2f, light.ShadowSoftness * 14f));

        return new CyclesLight
        {
            PositionAndType = new Vector4(light.Position, (float)light.Type),
            DirectionAndIntensity = new Vector4(forward, light.Intensity),
            ColorAndRange = new Vector4(linearColor, MathF.Max(1f, light.Range)),
            SpotAndAreaParams = new Vector4(MathF.Cos(innerDeg * d2r), MathF.Cos(outerDeg * d2r), light.AreaWidth, light.AreaHeight),
            AreaRightAndSoftness = new Vector4(rightBasis, light.ShadowSoftness),
            AreaUpAndShadow = new Vector4(upBasis, light.ShadowIntensity),
            Extra = new Vector4(light.CastShadow ? 1f : 0f, lightRadius, 0f, 0f),
        };
    }

    private static void ComputeWorldBounds(in Vector3 lMin, in Vector3 lMax, in Matrix4x4 world, out Vector3 wMin, out Vector3 wMax)
    {
        wMin = new Vector3(float.MaxValue);
        wMax = new Vector3(float.MinValue);
        for (int c = 0; c < 8; c++)
        {
            var corner = new Vector3(
                (c & 1) == 0 ? lMin.X : lMax.X,
                (c & 2) == 0 ? lMin.Y : lMax.Y,
                (c & 4) == 0 ? lMin.Z : lMax.Z);
            var wp = Vector3.Transform(corner, world);
            wMin = Vector3.Min(wMin, wp);
            wMax = Vector3.Max(wMax, wp);
        }
        const float eps = 1e-3f;
        wMin -= new Vector3(eps);
        wMax += new Vector3(eps);
    }

    private bool TryGetCachedBlas(IntPtr devPtr, string key, out CyclesBlas blas)
    {
        for (int i = _blasLru.Count - 1; i >= 0; i--)
        {
            var e = _blasLru[i];
            if (e.Key.DevicePtr == devPtr && string.Equals(e.Key.Key, key, StringComparison.Ordinal))
            {
                _blasLru.RemoveAt(i);
                _blasLru.Add(e);
                blas = e.Blas;
                return true;
            }
        }
        blas = null!;
        return false;
    }

    private void StoreCachedBlas(IntPtr devPtr, string key, CyclesBlas blas)
    {
        _blasLru.Add(new BlasCacheEntry { Key = new BlasKey(devPtr, key), Blas = blas });
        while (_blasLru.Count > MaxCachedBlas)
            _blasLru.RemoveAt(0);
    }

    private static ID3D11ShaderResourceView? ShadingSrvIfValid(ID3D11ShaderResourceView? srv, IntPtr d3dPtr)
        => (srv != null && srv.NativePointer != IntPtr.Zero && srv.Device.NativePointer == d3dPtr) ? srv : null;

    private static bool IsSameDevice(ID3D11DeviceChild? res, IntPtr d3dPtr)
        => res != null && res.NativePointer != IntPtr.Zero && res.Device.NativePointer == d3dPtr;

    private static float SrgbToLinear(float x)
    {
        x = MathF.Max(0f, x);
        return x <= 0.04045f ? x / 12.92f : MathF.Pow((x + 0.055f) / 1.055f, 2.4f);
    }

    private static float LinearToSrgb(float x)
    {
        x = MathF.Max(0f, x);
        return x <= 0.0031308f ? 12.92f * x : 1.055f * MathF.Pow(x, 1f / 2.4f) - 0.055f;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _blasLru.Clear();
        _extrusionContour.Dispose();
    }
}
