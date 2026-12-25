using System;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D;

internal sealed class D3DModelShapeSource : IShapeSource, ID3DBuiltInModelSource
{
    private sealed class PendingRigState
    {
        public required CachedGpuModel CachedModel { get; init; }
        public required ObjModelData BaseModelData { get; init; }
        public required string CustomShapeKeysData { get; init; }
        public required string CustomRigData { get; init; }
        public required System.Collections.Generic.IReadOnlyList<(string Name, float Weight)>? ShapeWeights { get; init; }
        public required System.Collections.Generic.Dictionary<string, Rigging.BoneLocalTransform>? BonePose { get; init; }
        public required float RigWeight { get; init; }
        public required bool NeedsDeform { get; init; }
        public required long ItemFrame { get; init; }
        public required long ItemLength { get; init; }
        public required int Fps { get; init; }
        public required Rigging.SpringBone.SpringBoneSettings SpringSettings { get; init; }
        public required Rigging.AutoLipSyncMode LipSyncMode { get; init; }
        public required string LipSyncCharacterName { get; init; }
        public required float LipSyncGain { get; init; }
        public required bool EnableAutoBlink { get; init; }
        public required float AutoBlinkIntervalSec { get; init; }
    }

    private readonly IGraphicsDevicesAndContext _devices;
    private readonly D3DModelShapeParameter _parameter;
    private readonly Rigging.RigDeformBuffer _rigDeformBuf = new();
    private System.Collections.Generic.IReadOnlyList<(string Name, float Weight)> _lastShapeKeyWeights = System.Array.Empty<(string, float)>();
    private System.Collections.Generic.IReadOnlyDictionary<string, Rigging.BoneLocalTransform>? _lastBonePose;
    private float _lastRigWeight = 1f;
    private volatile PendingRigState? _pendingRigState;
    private ObjModelData? _lastDeformedModelData;
    private ID2D1CommandList? _commandList;
    private ID2D1SolidColorBrush? _transparentBrush;
    private Vortice.RawRectF _currentLocalBounds;

    internal D3DModelShapeParameter Parameter => _parameter;
    internal ObjModelData? LastModelData { get; private set; }

    string ID3DBuiltInModelSource.FilePath => _parameter.FilePath;
    string ID3DBuiltInModelSource.EmbeddedMeshData => _parameter.EmbeddedMeshData;
    string ID3DBuiltInModelSource.ModifierStackData => _parameter.ModifierStackData;
    string ID3DBuiltInModelSource.PartVisibilityData => _parameter.PartVisibilityData;
    string ID3DBuiltInModelSource.CustomShapeKeysData => _parameter.CustomShapeKeysData;
    string ID3DBuiltInModelSource.CustomRigData => _parameter.CustomRigData;
    System.Collections.Generic.IReadOnlyList<(string Name, float Weight)> ID3DBuiltInModelSource.LastShapeKeyWeights => _lastShapeKeyWeights;
    System.Collections.Generic.IReadOnlyDictionary<string, Rigging.BoneLocalTransform>? ID3DBuiltInModelSource.LastBonePose => _lastBonePose;
    float ID3DBuiltInModelSource.LastRigWeight => _lastRigWeight;
    bool ID3DBuiltInModelSource.NeedsRigRuntimeContext => _pendingRigState is { } s &&
        (s.SpringSettings.Enabled || s.EnableAutoBlink || s.LipSyncMode != Rigging.AutoLipSyncMode.Off);
    Rigging.AutoLipSyncMode ID3DBuiltInModelSource.ActiveLipSyncMode => _pendingRigState?.LipSyncMode ?? Rigging.AutoLipSyncMode.Off;
    string ID3DBuiltInModelSource.ActiveLipSyncCharacterName => _pendingRigState?.LipSyncCharacterName ?? string.Empty;
    float ID3DBuiltInModelSource.ActiveLipSyncGain => _pendingRigState?.LipSyncGain ?? 1f;
    ObjModelData? ID3DBuiltInModelSource.BaseModelData => _pendingRigState?.BaseModelData ?? LastModelData;
    ObjModelData? ID3DBuiltInModelSource.LastModelData => LastModelData;
    ObjModelData? ID3DBuiltInModelSource.ResolveDeformedModelData(
        Vortice.Direct3D11.ID3D11Device? d3d,
        Vortice.Direct3D11.ID3D11DeviceContext? ctx)
        => ResolveDeformedModelData(d3d, ctx, default);
    ObjModelData? ID3DBuiltInModelSource.ResolveDeformedModelData(
        Vortice.Direct3D11.ID3D11Device? d3d,
        Vortice.Direct3D11.ID3D11DeviceContext? ctx,
        in Rigging.RigRuntimeContext runtimeCtx)
        => ResolveDeformedModelData(d3d, ctx, in runtimeCtx);

    internal ObjModelData? ResolveDeformedModelData(
        Vortice.Direct3D11.ID3D11Device? d3d,
        Vortice.Direct3D11.ID3D11DeviceContext? ctx)
        => ResolveDeformedModelData(d3d, ctx, default);

    internal ObjModelData? ResolveDeformedModelData(
        Vortice.Direct3D11.ID3D11Device? d3d,
        Vortice.Direct3D11.ID3D11DeviceContext? ctx,
        in Rigging.RigRuntimeContext runtimeCtx)
    {
        var state = _pendingRigState;
        if (state == null)
            return LastModelData;

        if (!state.NeedsDeform || d3d == null || ctx == null)
        {
            _lastDeformedModelData = null;
            LastModelData = state.BaseModelData;
            return state.BaseModelData;
        }

        int effFps = runtimeCtx.Fps > 0 ? runtimeCtx.Fps : state.Fps;
        long effSceneFrame = runtimeCtx.SceneFrame;
        var effShapeWeights = state.ShapeWeights;
        if (state.EnableAutoBlink || state.LipSyncMode != Rigging.AutoLipSyncMode.Off)
        {
            float blinkW = state.EnableAutoBlink
                ? Rigging.AutoLipSyncAndBlinkEvaluator.EvaluateAutoBlink(effSceneFrame, effFps, state.AutoBlinkIntervalSec)
                : 0f;
            var merged = Rigging.AutoLipSyncAndBlinkEvaluator.MergeAutoExpressionWeights(
                state.CachedModel.ShapeKeys,
                state.ShapeWeights,
                in runtimeCtx.LipSync,
                blinkW);
            effShapeWeights = merged;
        }

        var springSettings = state.SpringSettings;
        if (runtimeCtx.SceneWind.IsActive)
            springSettings = springSettings with { SceneWind = runtimeCtx.SceneWind };
        var persistentSolver = Rigging.SpringBone.SpringBoneSolverStore.GetForPreview(_parameter);
        if (_rigDeformBuf.TryDeform(
                d3d,
                ctx,
                state.CachedModel,
                state.CustomShapeKeysData,
                effShapeWeights,
                state.BonePose,
                state.RigWeight,
                out var dynVb,
                out var lazyCpuResolver,
                out ulong deformSig,
                state.CustomRigData,
                in springSettings,
                effSceneFrame,
                effFps,
                in runtimeCtx.ModelWorldMatrix,
                runtimeCtx.HasWorldMatrix,
                persistentSolver) &&
            dynVb != null)
        {
            var prev = state.BaseModelData;
            var deformed = new ObjModelData
            {
                VertexBuffer = dynVb,
                IndexBuffer = prev.IndexBuffer,
                Parts = prev.Parts,
                BoundsMin = prev.BoundsMin,
                BoundsMax = prev.BoundsMax,
                BoundingSupportPoints = prev.BoundingSupportPoints,
                HasRefBounds = prev.HasRefBounds,
                RefBoundsMin = prev.RefBoundsMin,
                RefBoundsMax = prev.RefBoundsMax,
                ModelCenter = prev.ModelCenter,
                ModelScale = prev.ModelScale,
                IndexCount = prev.IndexCount,
                CpuVertices = prev.CpuVertices,
                CpuIndices = prev.CpuIndices,
                ResolveCpuVertices = lazyCpuResolver,
                NormalizeSize = prev.NormalizeSize,
                GroundToOrigin = prev.GroundToOrigin,
                UnitScale = prev.UnitScale,
                LocalScale = prev.LocalScale,
                LocalRotationDeg = prev.LocalRotationDeg,
                TintColor = prev.TintColor,
                OverrideMaterial = prev.OverrideMaterial,
                OverrideMetallic = prev.OverrideMetallic,
                OverrideRoughness = prev.OverrideRoughness,
                EmissiveMultiplier = prev.EmissiveMultiplier,
                CullBackface = prev.CullBackface,
                SmoothNormalBuffer = null,
                ProceduralCacheKey = prev.ProceduralCacheKey,
                ProceduralMeshFactory = prev.ProceduralMeshFactory,
                ModifierStackData = prev.ModifierStackData,
                EmbeddedMeshData = prev.EmbeddedMeshData,
                Noise3D = prev.Noise3D,
                DeformSignature = deformSig,
                PartMaskSignature = prev.PartMaskSignature,
                GeometryUniqueId = prev.GeometryUniqueId,
            };
            _lastDeformedModelData = deformed;
            LastModelData = deformed;
            return deformed;
        }

        _lastDeformedModelData = null;
        LastModelData = state.BaseModelData;
        return state.BaseModelData;
    }

    public ID2D1Image Output => _commandList ?? throw new InvalidOperationException("Update() が呼び出されていません。");

    public D3DModelShapeSource(IGraphicsDevicesAndContext devices, D3DModelShapeParameter parameter)
    {
        _devices = devices;
        _parameter = parameter;

        UpdateBoundsOutput(new Vortice.RawRectF(-100f, -100f, 100f, 100f));
    }

    public void Update(TimelineItemSourceDescription desc)
    {
        var frame = desc.ItemPosition.Frame;
        var length = Math.Max(1L, desc.ItemDuration.Frame);
        var fps = desc.FPS;
        var evalTime = new Viewport3D.Shading.ShaderEvalTime(frame, length, fps);

        int maxTexSize = (int)D3D11RendererSettings.Default.ModelMaxTextureSize;
        string embeddedMesh = _parameter.EmbeddedMeshData;
        string path = _parameter.FilePath;
        string modData = _parameter.ModifierStackData;

        CachedGpuModel? cached = null;
        if (Viewport3D.Modifiers.MeshModifierStack.HasAnyEnabledModifiers(modData) &&
            !Viewport3D.Modifiers.MeshModifierStack.HasSceneDependentModifiers(modData))
        {
            cached = ModelGpuCache.GetOrBuildWithModifiersAtTime(
                _devices.D3D.Device,
                _devices.D3D.DeviceContext,
                embeddedMesh,
                path,
                null,
                null,
                modData,
                null,
                -1,
                Matrix4x4.Identity,
                maxTexSize,
                evalTime);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(embeddedMesh))
            {
                cached = ModelGpuCache.GetOrBuildFromEditableMeshAtTime(
                    _devices.D3D.Device, _devices.D3D.DeviceContext, embeddedMesh, path, maxTexSize, evalTime);
            }

            if (cached == null)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    _pendingRigState = null;
                    _lastDeformedModelData = null;
                    LastModelData = null;
                    UpdateBoundsOutput(new Vortice.RawRectF(-100f, -100f, 100f, 100f));
                    return;
                }
                cached = ModelGpuCache.GetOrLoad(_devices.D3D.Device, _devices.D3D.DeviceContext, path, maxTexSize);
            }
        }
        if (cached == null)
        {
            _pendingRigState = null;
            _lastDeformedModelData = null;
            LastModelData = null;
            UpdateBoundsOutput(new Vortice.RawRectF(-100f, -100f, 100f, 100f));
            return;
        }

        float unitScale = (float)_parameter.UnitScale.GetValue(frame, length, fps);
        float master = (float)_parameter.ModelScale.GetValue(frame, length, fps) / 100f;
        float sx = (float)_parameter.ScaleX.GetValue(frame, length, fps) / 100f * master;
        float sy = (float)_parameter.ScaleY.GetValue(frame, length, fps) / 100f * master;
        float sz = (float)_parameter.ScaleZ.GetValue(frame, length, fps) / 100f * master;

        var localRot = new Vector3(
            (float)_parameter.LocalRotX.GetValue(frame, length, fps),
            (float)_parameter.LocalRotY.GetValue(frame, length, fps),
            (float)_parameter.LocalRotZ.GetValue(frame, length, fps));

        var tc = _parameter.TintColor;
        var tint = new Vector4(tc.R / 255f, tc.G / 255f, tc.B / 255f, tc.A / 255f);

        float metallic = (float)_parameter.Metallic.GetValue(frame, length, fps);
        float roughness = (float)_parameter.Roughness.GetValue(frame, length, fps);
        float emissiveMult = (float)_parameter.EmissiveIntensity.GetValue(frame, length, fps);

        ObjModelData baseModelData = cached.CreateRenderData(
            _parameter.NormalizeSize,
            _parameter.GroundToOrigin,
            unitScale,
            new Vector3(sx, sy, sz),
            localRot,
            tint,
            _parameter.OverrideMaterial,
            metallic,
            roughness,
            emissiveMult,
            _parameter.CullBackface);
        baseModelData.ModifierStackData = modData;
        baseModelData.EmbeddedMeshData = embeddedMesh;
        baseModelData = ModelPartVisibilityStore.ApplyToModelData(baseModelData, _parameter.PartVisibilityData);

        var effectiveSkel = _parameter.ResolveEffectiveSkeleton(
            cached.Skeleton, cached.CpuVertices, cached.CpuIndices);

        _parameter.EvaluateRigState(
            frame, length, fps,
            effectiveSkel,
            cached.ShapeKeys,
            out var bonePose,
            out float rigWeight,
            out var mergedWeights);
        _lastShapeKeyWeights = mergedWeights ?? (System.Collections.Generic.IReadOnlyList<(string, float)>)System.Array.Empty<(string, float)>();
        _lastBonePose = bonePose;
        _lastRigWeight = rigWeight;

        var springSettings = _parameter.EvaluateSpringSettings(frame, length, fps);
        var lipSyncMode = _parameter.LipSyncMode;
        string lipSyncChar = _parameter.LipSyncCharacterName;
        float lipSyncGain = (float)_parameter.LipSyncGain.GetValue(frame, length, fps);
        bool enableAutoBlink = _parameter.EnableAutoBlink;
        float autoBlinkInterval = (float)_parameter.AutoBlinkInterval.GetValue(frame, length, fps);

        bool hasMorph = mergedWeights != null && mergedWeights.Count > 0;
        bool hasBone = bonePose != null && bonePose.Count > 0 && effectiveSkel != null && rigWeight > 1e-4f;
        bool needsDeform = hasMorph || hasBone || springSettings.Enabled || enableAutoBlink || lipSyncMode != Rigging.AutoLipSyncMode.Off;

        // Defer GPU Compute Skinning out of YMM4's Parallel.ForEach into ResolveDeformedModelData
        // called inside DepthSortRendererPatch's single-threaded locked render pass.
        _pendingRigState = new PendingRigState
        {
            CachedModel = cached,
            BaseModelData = baseModelData,
            CustomShapeKeysData = _parameter.CustomShapeKeysData,
            CustomRigData = _parameter.CustomRigData,
            ShapeWeights = mergedWeights,
            BonePose = bonePose,
            RigWeight = rigWeight,
            NeedsDeform = needsDeform,
            ItemFrame = frame,
            ItemLength = length,
            Fps = fps,
            SpringSettings = springSettings,
            LipSyncMode = lipSyncMode,
            LipSyncCharacterName = lipSyncChar,
            LipSyncGain = lipSyncGain,
            EnableAutoBlink = enableAutoBlink,
            AutoBlinkIntervalSec = autoBlinkInterval,
        };

        if (!needsDeform)
        {
            _lastDeformedModelData = null;
            LastModelData = baseModelData;
        }
        else if (LastModelData == null)
        {
            LastModelData = baseModelData;
        }
        else if (_lastDeformedModelData != null)
        {
            LastModelData = _lastDeformedModelData;
        }

        UpdateBoundsOutput(DepthSortRenderer.ComputeLocalModelBoundsRect(baseModelData, BlenderAxisContext.IsBlenderAxisActive));
    }

    private void UpdateBoundsOutput(Vortice.RawRectF boundsRect)
    {
        if (_commandList != null &&
            MathF.Abs(boundsRect.Left - _currentLocalBounds.Left) < 0.5f &&
            MathF.Abs(boundsRect.Top - _currentLocalBounds.Top) < 0.5f &&
            MathF.Abs(boundsRect.Right - _currentLocalBounds.Right) < 0.5f &&
            MathF.Abs(boundsRect.Bottom - _currentLocalBounds.Bottom) < 0.5f)
        {
            return;
        }

        var dc = _devices.DeviceContext;
        lock (dc)
        {
            if (_commandList != null &&
                MathF.Abs(boundsRect.Left - _currentLocalBounds.Left) < 0.5f &&
                MathF.Abs(boundsRect.Top - _currentLocalBounds.Top) < 0.5f &&
                MathF.Abs(boundsRect.Right - _currentLocalBounds.Right) < 0.5f &&
                MathF.Abs(boundsRect.Bottom - _currentLocalBounds.Bottom) < 0.5f)
            {
                return;
            }

            _commandList?.Dispose();
            _currentLocalBounds = boundsRect;

            _transparentBrush ??= dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0f));
            _commandList = dc.CreateCommandList();
            dc.Target = _commandList;
            dc.BeginDraw();
            dc.Clear(new Color4(0f, 0f, 0f, 0f));
            dc.FillRectangle(boundsRect, _transparentBrush);
            dc.EndDraw();
            dc.Target = null;
            _commandList.Close();
        }
    }

    public void Dispose()
    {
        _pendingRigState = null;
        _lastDeformedModelData = null;
        LastModelData = null;
        _rigDeformBuf.Dispose();
        _commandList?.Dispose();
        _commandList = null;
        _transparentBrush?.Dispose();
        _transparentBrush = null;
    }
}
