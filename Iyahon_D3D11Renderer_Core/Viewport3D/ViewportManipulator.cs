using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Windows.Input;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modeling;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Effects;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.UndoRedo;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Viewport3D;

internal enum ObjectModalOpKind
{
    None,
    Grab,
    Rotate,
    Scale,
}

internal readonly struct PrimaryTransformSnapshot
{
    public bool Valid { get; init; }
    public string DisplayName { get; init; }
    public int Layer { get; init; }
    public bool IsModel { get; init; }
    public bool IsLight { get; init; }
    public Vector3 Position { get; init; }
    public Vector3 RotationOrDir { get; init; }
    public float UniformScaleOrRange { get; init; }
    public Vector3 ModelLocalScale { get; init; }
}

internal sealed class LiveTransformOverride
{
    public Vector3? AnimPos { get; set; }
    public float? AnimZoom { get; set; }
    public float? AnimRotZ { get; set; }
    public Vector3? RotateEffectDeg { get; set; }

    public Vector3? ModelLocalRotDeg { get; set; }
    public Vector3? ModelLocalScale { get; set; }
    public float? ModelMasterScale { get; set; }

    public Vector3? LightDirection { get; set; }
    public float? LightRange { get; set; }
    public Vector2? LightAreaSize { get; set; }
}

internal sealed class ViewportManipulator
{
    private readonly Dictionary<IVideoItem, LiveTransformOverride> _liveOverrides = new();
    private readonly List<DragTargetState> _targets = new();
    private readonly List<(Animation Anim, double[] Values)> _savedAnims = new();
    private readonly List<(IVideoItem Item, IVideoEffect AddedEffect)> _addedEffects = new();

    private GizmoMode _mode = GizmoMode.Translate;
    private GizmoSpace _space = GizmoSpace.World;
    private bool _editKeyFrameOnly;
    private GizmoHandle _hoveredHandle = GizmoHandle.None;
    private GizmoHandle _activeHandle = GizmoHandle.None;

    private TransformGizmoState _dragGizmo;
    private Vector3 _dragPlanePoint;
    private Vector3 _dragPlaneNormal;
    private Vector3 _dragHitStart;
    private Vector3 _dragAxis;
    private float _dragAxisStartParam;
    private Vector3 _dragTurnRight;
    private Vector3 _dragTurnUp;
    private float _dragStartAngle;
    private float _dragScaleStartDist;

    private ObjectModalOpKind _activeModalOp;
    private AxisConstraintMode _modalAxisConstraint;
    private AxisConstraintSpace _modalConstraintSpace;
    private Vector3 _modalPivotWorld;
    private Matrix4x4 _modalWorldBasis = Matrix4x4.Identity;
    private Matrix4x4 _modalLocalBasis = Matrix4x4.Identity;
    private Vector2 _modalStartMousePx;
    private Vector2 _modalLastMousePx;
    private float _modalAccumAngleRad;
    private string _modalNumericBuffer = string.Empty;
    private Vector3 _modalLastTranslationDelta;
    private float _modalLastAngleDeg;
    private float _modalLastScaleRatio = 1f;
    private bool _modalLastSnapActive;

    public GizmoMode Mode
    {
        get => _mode;
        set { if (!IsDragging && !IsModalActive) _mode = value; }
    }

    public GizmoSpace Space
    {
        get => _space;
        set { if (!IsDragging && !IsModalActive) _space = value; }
    }

    public bool EditKeyFrameOnly
    {
        get => _editKeyFrameOnly;
        set { if (!IsDragging && !IsModalActive) _editKeyFrameOnly = value; }
    }

    public GizmoHandle HoveredHandle
    {
        get => _hoveredHandle;
        set => _hoveredHandle = value;
    }

    public GizmoHandle ActiveHandle => _activeHandle;
    public bool IsDragging => _targets.Count > 0 && _activeHandle != GizmoHandle.None;
    public float ActiveDragAngleRad { get; private set; }
    public bool UseBlenderAxis { get; set; }

    public bool SnapEnabled { get; set; }
    public float GridSnapStep { get; set; } = 100f;
    public float AngleSnapDeg { get; set; } = 15f;
    public float ScaleSnapStep { get; set; } = 0.1f;

    public ObjectModalOpKind ActiveModalOp => _activeModalOp;
    public bool IsModalActive => _activeModalOp != ObjectModalOpKind.None && _targets.Count > 0;
    public AxisConstraintMode ModalAxisConstraint => _modalAxisConstraint;
    public AxisConstraintSpace ModalConstraintSpace => _modalConstraintSpace;
    public string ModalNumericBuffer => _modalNumericBuffer;
    public Vector3 ModalPivotWorld => _modalPivotWorld;
    public Matrix4x4 ModalConstraintBasis => _modalConstraintSpace == AxisConstraintSpace.Local ? _modalLocalBasis : _modalWorldBasis;

    private sealed class DragTargetState
    {
        public required IVideoItem Item;
        public required ViewportItemEntry SnapshotEntry;
        public Model3D.ID3DModelTransformParameter? ModelParam;
        public Lighting.D3DLightShapeParameter? LightParam;
        public RotateEffect? Rotate3DEffect;

        public Vector3 StartAnimPos;
        public float StartAnimZoom;
        public float StartAnimRotZ;
        public Vector3 StartRotateEffectDeg;

        public Vector3 StartModelLocalRotDeg;
        public Vector3 StartModelLocalScale;
        public float StartModelMasterScale;
        public Matrix4x4 StartItemRotMatrix;
        public Matrix4x4 StartModelLocalRotMatrix;

        public Vector3 StartLightDir;
        public float StartLightRange;
        public Vector2 StartLightArea;
    }

    public bool IsExternalSliderSyncActive { get; set; }

    public LiveTransformOverride? GetLiveOverride(IVideoItem item)
        => _liveOverrides.TryGetValue(item, out var ov) ? ov : null;

    public DrawDescription GetEffectiveDrawDescription(ViewportItemEntry entry)
    {
        if (!_liveOverrides.TryGetValue(entry.Item, out var ov))
        {
            if (!IsExternalSliderSyncActive || !entry.HasCapturedAnimBaseline)
                return entry.DrawDescription;

            try
            {
                long f = entry.ItemFrame;
                long len = Math.Max(1L, entry.ItemLength);
                int fps = Math.Max(1, entry.Fps);
                var baseDd = entry.DrawDescription;
                Vector3 liveDraw = baseDd.Draw;
                Vector2 liveZoom = baseDd.Zoom;
                Vector3 liveRot = baseDd.Rotation;

                var livePos = new Vector3(
                    (float)entry.Item.X.GetValue(f, len, fps),
                    (float)entry.Item.Y.GetValue(f, len, fps),
                    (float)entry.Item.Z.GetValue(f, len, fps));
                Vector3 posDelta = livePos - entry.CapturedAnimPos;
                liveDraw += entry.UsesBlenderAxis ? BlenderAxisMath.BlenderToWorld(posDelta) : posDelta;

                float liveZoomVal = (float)entry.Item.Zoom.GetValue(f, len, fps);
                if (MathF.Abs(entry.CapturedAnimZoom) > 1e-4f)
                    liveZoom *= liveZoomVal / entry.CapturedAnimZoom;

                float liveRotZ = (float)entry.Item.Rotation.GetValue(f, len, fps);
                liveRot.Z += liveRotZ - entry.CapturedAnimRotZ;

                var eff = Find3DRotateEffect(entry.Item);
                if (eff != null)
                {
                    var liveEffRot = new Vector3(
                        (float)eff.X.GetValue(f, len, fps),
                        (float)eff.Y.GetValue(f, len, fps),
                        (float)eff.Z.GetValue(f, len, fps));
                    liveRot += entry.HasCapturedRotateEffect
                        ? (liveEffRot - entry.CapturedRotateEffectDeg)
                        : liveEffRot;
                }
                else if (entry.HasCapturedRotateEffect)
                {
                    liveRot -= entry.CapturedRotateEffectDeg;
                }

                return baseDd with { Draw = liveDraw, Zoom = liveZoom, Rotation = liveRot };
            }
            catch
            {
                return entry.DrawDescription;
            }
        }

        DragTargetState? active = null;
        if (!entry.HasCapturedAnimBaseline)
        {
            for (int i = 0; i < _targets.Count; i++)
            {
                if (_targets[i].Item == entry.Item)
                {
                    active = _targets[i];
                    break;
                }
            }
        }

        var dd = entry.DrawDescription;
        Vector3 draw = dd.Draw;
        Vector2 zoom = dd.Zoom;
        Vector3 rot = dd.Rotation;

        if (ov.AnimPos is { } targetPos)
        {
            Vector3 captured = entry.HasCapturedAnimBaseline
                ? entry.CapturedAnimPos
                : (active?.StartAnimPos ?? GetCapturedAnimPos(entry));
            Vector3 animDelta = targetPos - captured;
            draw += entry.UsesBlenderAxis ? BlenderAxisMath.BlenderToWorld(animDelta) : animDelta;
        }

        if (ov.AnimZoom is { } targetZoom)
        {
            float capturedZoom = entry.HasCapturedAnimBaseline
                ? entry.CapturedAnimZoom
                : (active?.StartAnimZoom ?? (float)entry.Item.Zoom.GetValue(entry.ItemFrame, entry.ItemLength, entry.Fps));
            float ratio = MathF.Abs(capturedZoom) > 1e-4f ? (targetZoom / capturedZoom) : 1f;
            zoom *= ratio;
        }

        if (ov.AnimRotZ is { } targetRz)
        {
            float capturedRz = entry.HasCapturedAnimBaseline
                ? entry.CapturedAnimRotZ
                : (active?.StartAnimRotZ ?? (float)entry.Item.Rotation.GetValue(entry.ItemFrame, entry.ItemLength, entry.Fps));
            rot.Z += (targetRz - capturedRz);
        }

        if (ov.RotateEffectDeg is { } targetEffRot)
        {
            if (entry.HasCapturedAnimBaseline)
            {
                Vector3 capturedEff = entry.HasCapturedRotateEffect ? entry.CapturedRotateEffectDeg : Vector3.Zero;
                rot += (targetEffRot - capturedEff);
            }
            else if (active != null)
            {
                rot += (targetEffRot - active.StartRotateEffectDeg);
            }
            else
            {
                var eff = Find3DRotateEffect(entry.Item);
                if (eff != null)
                {
                    Vector3 capturedEff = new(
                        (float)eff.X.GetValue(entry.ItemFrame, entry.ItemLength, entry.Fps),
                        (float)eff.Y.GetValue(entry.ItemFrame, entry.ItemLength, entry.Fps),
                        (float)eff.Z.GetValue(entry.ItemFrame, entry.ItemLength, entry.Fps));
                    rot += (targetEffRot - capturedEff);
                }
                else
                {
                    rot += targetEffRot;
                }
            }
        }

        return dd with { Draw = draw, Zoom = zoom, Rotation = rot };
    }

    internal static Vector3 ComputeEffectiveLocalScale(ViewportModelSpec spec, LiveTransformOverride? ov)
    {
        if (ov == null) return spec.LocalScale;
        if (ov.ModelLocalScale is { } ls && ov.ModelMasterScale is { } ms)
            return (ls / 100f) * (ms / 100f);
        if (ov.ModelLocalScale is { } lsOnly)
            return lsOnly / 100f;
        return spec.LocalScale;
    }

    internal void ResolveEffectiveModelLocalTransform(
        ViewportItemEntry entry,
        out Vector3 localScale,
        out Vector3 localRotDeg,
        out bool normalize,
        out bool ground,
        out float unitScale)
    {
        var spec = entry.ModelSpec!;
        localScale = spec.LocalScale;
        localRotDeg = spec.LocalRotationDeg;
        normalize = spec.NormalizeSize;
        ground = spec.GroundToOrigin;
        unitScale = spec.UnitScale;

        if (_liveOverrides.TryGetValue(entry.Item, out var ov))
        {
            if (ov.ModelLocalRotDeg is { } lr) localRotDeg = lr;
            localScale = ComputeEffectiveLocalScale(spec, ov);
        }
        else if (IsExternalSliderSyncActive && GetModelParam(entry.Item) is { } mParam)
        {
            try
            {
                long f = entry.ItemFrame;
                long len = Math.Max(1L, entry.ItemLength);
                int fps = Math.Max(1, entry.Fps);
                normalize = mParam.NormalizeSize;
                ground = mParam.GroundToOrigin;
                unitScale = mParam is Model3D.D3DPrimitiveShapeParameter pp
                    ? pp.EffectiveUnitScale
                    : (float)mParam.UnitScale.GetValue(f, len, fps);
                float master = (float)mParam.ModelScale.GetValue(f, len, fps) / 100f;
                localScale = new Vector3(
                    (float)mParam.ScaleX.GetValue(f, len, fps) / 100f * master,
                    (float)mParam.ScaleY.GetValue(f, len, fps) / 100f * master,
                    (float)mParam.ScaleZ.GetValue(f, len, fps) / 100f * master);
                localRotDeg = new Vector3(
                    (float)mParam.LocalRotX.GetValue(f, len, fps),
                    (float)mParam.LocalRotY.GetValue(f, len, fps),
                    (float)mParam.LocalRotZ.GetValue(f, len, fps));
            }
            catch { }
        }
    }

    public ObjModelData? CreateEffectiveModelData(ViewportItemEntry entry, Model3D.CachedGpuModel cached)
    {
        if (entry.ModelSpec == null) return null;
        var spec = entry.ModelSpec;

        ResolveEffectiveModelLocalTransform(
            entry, out Vector3 localScale, out Vector3 localRot, out bool normalize, out bool ground, out float unitScale);

        var mParam = GetModelParam(entry.Item);

        var renderData = cached.CreateRenderData(
            normalize,
            ground,
            unitScale,
            localScale,
            localRot,
            spec.TintColor,
            spec.OverrideMaterial,
            spec.OverrideMetallic,
            spec.OverrideRoughness,
            spec.EmissiveMultiplier,
            spec.CullBackface);

        if (mParam is Model3D.D3DPrimitiveShapeParameter primParam)
        {
            renderData.Noise3D = primParam.ShapeKind == Model3D.D3DPrimitiveShapeKind.Noise3D
                ? primParam.BuildNoise3DAt(entry.ItemFrame, entry.ItemLength, entry.Fps, cached.BoundsMin, cached.BoundsMax)
                : default;
        }
        else if (spec.Noise3D.Enabled)
        {
            var np = spec.Noise3D;
            np.BoundsMin = cached.BoundsMin;
            np.BoundsMax = cached.BoundsMax;
            renderData.Noise3D = np;
        }

        return renderData;
    }

    public Lighting.LightData GetEffectiveLight(ViewportItemEntry entry, in DrawDescription effectiveDesc)
    {
        var src = entry.Light ?? new Lighting.LightData();
        Vector3 dir = src.Direction;
        float range = src.Range;
        float areaW = src.AreaWidth;
        float areaH = src.AreaHeight;

        if (_liveOverrides.TryGetValue(entry.Item, out var ov))
        {
            if (ov.LightDirection is { } ld) dir = ld;
            if (ov.LightRange is { } lr) range = lr;
            if (ov.LightAreaSize is { } la) { areaW = la.X; areaH = la.Y; }
        }

        return new Lighting.LightData
        {
            Type = src.Type,
            Position = effectiveDesc.Draw,
            Direction = dir,
            AreaRight = src.AreaRight,
            HasExplicitAreaRight = src.HasExplicitAreaRight,
            Color = src.Color,
            Intensity = src.Intensity,
            Range = range,
            SpotInnerAngle = src.SpotInnerAngle,
            SpotOuterAngle = src.SpotOuterAngle,
            AreaWidth = areaW,
            AreaHeight = areaH,
            CastShadow = src.CastShadow,
            ShadowIntensity = src.ShadowIntensity,
            ShadowBias = src.ShadowBias,
            ShadowNormalBias = src.ShadowNormalBias,
            ShadowSoftness = src.ShadowSoftness,
            ShowGizmo = src.ShowGizmo,
            Layer = src.Layer,
        };
    }

    public bool TryComputeGizmo(
        IReadOnlyList<IVideoItem> selectedItems,
        ViewportSceneSnapshot? snapshot,
        ViewportCamera camera,
        out TransformGizmoState gizmo)
    {
        gizmo = default;
        if (snapshot == null || selectedItems.Count == 0)
            return false;

        var entries = new List<ViewportItemEntry>();
        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            if (selectedItems.Contains(snapshot.Items[i].Item))
                entries.Add(snapshot.Items[i]);
        }
        if (entries.Count == 0) return false;

        Vector3 sumOrigin = Vector3.Zero;
        for (int i = 0; i < entries.Count; i++)
        {
            sumOrigin += GetItemWorldPivot(entries[i]);
        }
        Vector3 origin = sumOrigin / entries.Count;

        Matrix4x4 orientation = UseBlenderAxis ? BlenderAxisMath.BlenderWorldBasis : Matrix4x4.Identity;
        if (_space == GizmoSpace.Local && entries.Count == 1)
        {
            orientation = GetItemWorldOrientation(entries[0]);
        }

        gizmo = TransformGizmoState.Create(origin, orientation, camera);
        return true;
    }

    public ViewportItemEntry? PickItem(
        Vector2 mousePx,
        ViewportSceneSnapshot snapshot,
        ViewportCamera camera,
        float vw,
        float vh,
        bool includeLights = true)
    {
        var hits = PickAllItems(mousePx, snapshot, camera, vw, vh, includeLights);
        return hits.Count > 0 ? hits[0].Entry : null;
    }

    public ViewportItemEntry? PickItemWithCycle(
        Vector2 mousePx,
        ViewportSceneSnapshot snapshot,
        ViewportCamera camera,
        float vw,
        float vh,
        bool includeLights,
        IReadOnlyList<IVideoItem> currentlySelected,
        bool isSameSpotRepeat,
        out int hitIndex,
        out int totalHits)
    {
        var hits = PickAllItems(mousePx, snapshot, camera, vw, vh, includeLights);
        totalHits = hits.Count;
        if (hits.Count == 0)
        {
            hitIndex = 0;
            return null;
        }

        if (isSameSpotRepeat && hits.Count > 1 && currentlySelected.Count > 0)
        {
            var cur = currentlySelected[0];
            int curIdx = hits.FindIndex(h => ReferenceEquals(h.Entry.Item, cur));
            if (curIdx >= 0)
            {
                int nextIdx = (curIdx + 1) % hits.Count;
                hitIndex = nextIdx + 1;
                return hits[nextIdx].Entry;
            }
        }

        hitIndex = 1;
        return hits[0].Entry;
    }

    public List<(ViewportItemEntry Entry, float Distance)> PickAllItems(
        Vector2 mousePx,
        ViewportSceneSnapshot snapshot,
        ViewportCamera camera,
        float vw,
        float vh,
        bool includeLights = true)
    {
        var ray = camera.ScreenToRay(mousePx.X, mousePx.Y, vw, vh);
        var hits = new List<(ViewportItemEntry Entry, float Distance)>();

        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var entry = snapshot.Items[i];
            var desc = GetEffectiveDrawDescription(entry);

            if (entry.Kind == ViewportItemKind.Light)
            {
                if (!includeLights) continue;
                var sp = camera.WorldToScreen(desc.Draw, vw, vh);
                if (sp.HasValue && Vector2.Distance(mousePx, sp.Value) <= 18f)
                {
                    float d = Vector3.Distance(ray.Origin, desc.Draw);
                    hits.Add((entry, d));
                }
                continue;
            }

            if (entry.Kind == ViewportItemKind.BuiltInModel && entry.ModelSpec != null)
            {
                var spec = entry.ModelSpec;
                var localScale = spec.LocalScale;
                var localRot = spec.LocalRotationDeg;
                if (_liveOverrides.TryGetValue(entry.Item, out var ov))
                {
                    localScale = ComputeEffectiveLocalScale(spec, ov);
                    localRot = ov.ModelLocalRotDeg ?? spec.LocalRotationDeg;
                }

                var dummyModel = new ObjModelData
                {
                    VertexBuffer = null!,
                    IndexBuffer = null!,
                    Parts = Array.Empty<ObjPartRenderInfo>(),
                    BoundsMin = spec.BoundsMin,
                    BoundsMax = spec.BoundsMax,
                    ModelCenter = spec.ModelCenter,
                    ModelScale = spec.ModelScale,
                    NormalizeSize = spec.NormalizeSize,
                    GroundToOrigin = spec.GroundToOrigin,
                    UnitScale = spec.UnitScale,
                    LocalScale = localScale,
                    LocalRotationDeg = localRot,
                };

                var ri = new RenderItem { DrawDescription = desc, Srv = null, UseBlenderAxis = entry.UsesBlenderAxis, CenterPoint3D = entry.CenterPoint3D };
                var world = DepthSortRenderer.BuildObjModelMatrix(ri, dummyModel);
                Vector3 bMin = dummyModel.BoundsMin;
                Vector3 bMax = dummyModel.BoundsMax;
                if (Vector3.DistanceSquared(bMax, bMin) < 1e-6f)
                {
                    bMin = new Vector3(-1f, -1f, -1f);
                    bMax = new Vector3(1f, 1f, 1f);
                }
                if (ray.IntersectObb(world, bMin, bMax, out float dist))
                {
                    hits.Add((entry, dist));
                }
            }
            else
            {
                float pw = MathF.Max(1f, entry.PixelWidth);
                float ph = MathF.Max(1f, entry.PixelHeight);
                var ri = new RenderItem
                {
                    DrawDescription = desc,
                    Srv = null,
                    PixelWidth = pw,
                    PixelHeight = ph,
                    BoundsCenterX = entry.BoundsCenterX,
                    BoundsCenterY = entry.BoundsCenterY,
                    UseBlenderAxis = entry.UsesBlenderAxis,
                    CenterPoint3D = entry.CenterPoint3D,
                };
                var world = DepthSortRenderer.BuildModelMatrix(ri);
                float halfZ = entry.Kind == ViewportItemKind.D3DEffect ? 0.5f : 0.05f;
                var lMin = new Vector3(-0.5f, -0.5f, -halfZ);
                var lMax = new Vector3(0.5f, 0.5f, halfZ);

                if (ray.IntersectObb(world, lMin, lMax, out float dist))
                {
                    hits.Add((entry, dist));
                }
            }
        }

        hits.Sort((a, b) =>
        {
            int cmp = a.Distance.CompareTo(b.Distance);
            if (cmp != 0) return cmp;
            return b.Entry.Layer.CompareTo(a.Entry.Layer);
        });
        return hits;
    }

    public bool TryBeginDrag(
        GizmoHandle handle,
        Vector2 mousePx,
        IReadOnlyList<IVideoItem> selectedItems,
        ViewportSceneSnapshot snapshot,
        ViewportCamera camera,
        float vw,
        float vh,
        in TransformGizmoState gizmo)
    {
        if (handle == GizmoHandle.None || selectedItems.Count == 0)
            return false;

        var ray = camera.ScreenToRay(mousePx.X, mousePx.Y, vw, vh);
        _dragGizmo = gizmo;
        _activeHandle = handle;
        ActiveDragAngleRad = 0f;

        if (handle is GizmoHandle.MoveX or GizmoHandle.MoveY or GizmoHandle.MoveZ)
        {
            _dragAxis = gizmo.GetAxisVector(handle);
            var param = ray.ClosestParameterOnAxis(gizmo.Origin, _dragAxis);
            if (!param.HasValue) { _activeHandle = GizmoHandle.None; return false; }
            _dragAxisStartParam = param.Value;
        }
        else if (handle is GizmoHandle.PlaneXY or GizmoHandle.PlaneYZ or GizmoHandle.PlaneZX)
        {
            _dragPlanePoint = gizmo.Origin;
            _dragPlaneNormal = gizmo.GetPlaneNormal(handle);
            var hit = ray.IntersectPlaneUnbounded(_dragPlanePoint, _dragPlaneNormal);
            if (!hit.HasValue) { _activeHandle = GizmoHandle.None; return false; }
            _dragHitStart = hit.Value;
        }
        else if (handle == GizmoHandle.MoveFree)
        {
            camera.GetCameraAxes(out _, out _, out var fwd);
            _dragPlanePoint = gizmo.Origin;
            _dragPlaneNormal = -fwd;
            var hit = ray.IntersectPlaneUnbounded(_dragPlanePoint, _dragPlaneNormal);
            if (!hit.HasValue) { _activeHandle = GizmoHandle.None; return false; }
            _dragHitStart = hit.Value;
        }
        else if (handle is GizmoHandle.RotateX or GizmoHandle.RotateY or GizmoHandle.RotateZ)
        {
            _dragAxis = gizmo.GetAxisVector(handle);
            _dragPlanePoint = gizmo.Origin;
            _dragPlaneNormal = _dragAxis;
            var hit = ray.IntersectPlaneUnbounded(_dragPlanePoint, _dragPlaneNormal);
            if (!hit.HasValue)
            {
                // Grazing view: fallback to screen plane perpendicular to camera forward
                camera.GetCameraAxes(out _, out _, out var fwd);
                _dragPlaneNormal = -fwd;
                hit = ray.IntersectPlaneUnbounded(_dragPlanePoint, _dragPlaneNormal);
            }
            if (!hit.HasValue) { _activeHandle = GizmoHandle.None; return false; }

            var (r, u) = BuildPlaneBasis(_dragPlaneNormal);
            _dragTurnRight = r;
            _dragTurnUp = u;
            Vector3 rel = hit.Value - _dragPlanePoint;
            _dragStartAngle = MathF.Atan2(Vector3.Dot(rel, _dragTurnUp), Vector3.Dot(rel, _dragTurnRight));
        }
        else if (handle is GizmoHandle.ScaleX or GizmoHandle.ScaleY or GizmoHandle.ScaleZ or GizmoHandle.ScaleUniform)
        {
            camera.GetCameraAxes(out _, out _, out var fwd);
            _dragPlanePoint = gizmo.Origin;
            _dragPlaneNormal = -fwd;
            var hit = ray.IntersectPlaneUnbounded(_dragPlanePoint, _dragPlaneNormal);
            if (!hit.HasValue) { _activeHandle = GizmoHandle.None; return false; }
            _dragHitStart = hit.Value;
            _dragAxis = handle == GizmoHandle.ScaleUniform ? Vector3.One : gizmo.GetAxisVector(handle);
            _dragScaleStartDist = MathF.Max(10f, Vector3.Distance(_dragHitStart, _dragPlanePoint));
        }

        PrepareDragTargets(selectedItems, snapshot);
        if (_targets.Count == 0)
        {
            _activeHandle = GizmoHandle.None;
            return false;
        }
        return true;
    }

    public void UpdateDrag(
        Vector2 mousePx,
        ViewportCamera camera,
        float vw,
        float vh,
        System.Windows.Input.ModifierKeys modifiers)
    {
        if (!IsDragging) return;

        bool fine = (modifiers & ModifierKeys.Shift) != 0;
        bool snap = SnapEnabled ^ ((modifiers & ModifierKeys.Control) != 0);
        float gStep = MathF.Max(1f, GridSnapStep);
        float aStepDeg = MathF.Max(1f, AngleSnapDeg);
        float sStep = MathF.Max(0.01f, ScaleSnapStep);
        var ray = camera.ScreenToRay(mousePx.X, mousePx.Y, vw, vh);

        switch (_activeHandle)
        {
            case GizmoHandle.MoveX:
            case GizmoHandle.MoveY:
            case GizmoHandle.MoveZ:
            {
                var p = ray.ClosestParameterOnAxis(_dragGizmo.Origin, _dragAxis);
                if (!p.HasValue) return;
                float deltaScalar = p.Value - _dragAxisStartParam;
                if (fine) deltaScalar *= 0.2f;
                if (snap) deltaScalar = MathF.Round(deltaScalar / gStep) * gStep;
                ApplyTranslationDelta(_dragAxis * deltaScalar);
                break;
            }

            case GizmoHandle.PlaneXY:
            case GizmoHandle.PlaneYZ:
            case GizmoHandle.PlaneZX:
            case GizmoHandle.MoveFree:
            {
                var hit = ray.IntersectPlaneUnbounded(_dragPlanePoint, _dragPlaneNormal);
                if (!hit.HasValue) return;
                Vector3 delta = hit.Value - _dragHitStart;
                if (fine) delta *= 0.2f;
                if (snap)
                {
                    delta = new Vector3(
                        MathF.Round(delta.X / gStep) * gStep,
                        MathF.Round(delta.Y / gStep) * gStep,
                        MathF.Round(delta.Z / gStep) * gStep);
                }
                ApplyTranslationDelta(delta);
                break;
            }

            case GizmoHandle.RotateX:
            case GizmoHandle.RotateY:
            case GizmoHandle.RotateZ:
            {
                var hit = ray.IntersectPlaneUnbounded(_dragPlanePoint, _dragPlaneNormal);
                if (!hit.HasValue) return;
                Vector3 rel = hit.Value - _dragPlanePoint;
                if (rel.LengthSquared() < 1e-4f) return;

                float curAngle = MathF.Atan2(Vector3.Dot(rel, _dragTurnUp), Vector3.Dot(rel, _dragTurnRight));
                float deltaRad = WrapAnglePi(curAngle - _dragStartAngle);
                if (fine) deltaRad *= 0.25f;
                if (snap)
                {
                    float stepRad = aStepDeg * (MathF.PI / 180f);
                    deltaRad = MathF.Round(deltaRad / stepRad) * stepRad;
                }
                ActiveDragAngleRad = deltaRad;
                ApplyRotationDelta(_dragAxis, deltaRad);
                break;
            }

            case GizmoHandle.ScaleX:
            case GizmoHandle.ScaleY:
            case GizmoHandle.ScaleZ:
            case GizmoHandle.ScaleUniform:
            {
                var hit = ray.IntersectPlaneUnbounded(_dragPlanePoint, _dragPlaneNormal);
                if (!hit.HasValue) return;

                float ratio;
                if (_activeHandle == GizmoHandle.ScaleUniform)
                {
                    float curDist = Vector3.Distance(hit.Value, _dragPlanePoint);
                    ratio = curDist / _dragScaleStartDist;
                }
                else
                {
                    float projStart = Vector3.Dot(_dragHitStart - _dragPlanePoint, _dragAxis);
                    float projCur = Vector3.Dot(hit.Value - _dragPlanePoint, _dragAxis);
                    float denom = MathF.Abs(projStart) > 5f ? projStart : (_dragGizmo.Scale * 0.5f);
                    ratio = 1f + (projCur - projStart) / denom;
                }

                if (fine) ratio = 1f + (ratio - 1f) * 0.25f;
                if (snap) ratio = MathF.Round(ratio / sStep) * sStep;
                ratio = Math.Clamp(ratio, 0.01f, 50f);
                ApplyScaleRatio(_activeHandle, ratio);
                break;
            }
        }
    }

    public void EndDrag(UndoRedoManager? undoRedoManager)
    {
        if (!IsDragging) return;
        _targets.Clear();
        _savedAnims.Clear();
        _addedEffects.Clear();
        _liveOverrides.Clear();
        _activeHandle = GizmoHandle.None;
        ActiveDragAngleRad = 0f;

        undoRedoManager?.Record();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
    }

    public void CancelDrag()
    {
        if (!IsDragging && _savedAnims.Count == 0) return;

        for (int i = 0; i < _savedAnims.Count; i++)
        {
            var (anim, vals) = _savedAnims[i];
            int cnt = Math.Min(anim.Values.Count, vals.Length);
            for (int k = 0; k < cnt; k++)
            {
                anim.Values[k].Value = vals[k];
            }
        }

        for (int i = 0; i < _addedEffects.Count; i++)
        {
            var (item, eff) = _addedEffects[i];
            if (item.VideoEffects != null && item.VideoEffects.Contains(eff))
            {
                item.VideoEffects = item.VideoEffects.Remove(eff);
            }
        }

        _targets.Clear();
        _savedAnims.Clear();
        _addedEffects.Clear();
        _liveOverrides.Clear();
        _activeHandle = GizmoHandle.None;
        ActiveDragAngleRad = 0f;
        DepthSortVideoPlayerPatch.SetTimelineChanged();
    }

    private void PrepareDragTargets(IReadOnlyList<IVideoItem> selectedItems, ViewportSceneSnapshot snapshot)
    {
        _targets.Clear();
        _savedAnims.Clear();
        _addedEffects.Clear();
        _liveOverrides.Clear();

        for (int i = 0; i < selectedItems.Count; i++)
        {
            var item = selectedItems[i];
            if (item.IsLocked) continue;

            var entry = snapshot.Items.FirstOrDefault(x => x.Item == item);
            if (entry == null) continue;

            long f = entry.ItemFrame;
            long len = entry.ItemLength;
            int fps = entry.Fps;

            var mParam = GetModelParam(item);
            var lParam = GetLightParam(item);
            var rotEff = Find3DRotateEffect(item);

            if ((_activeHandle == GizmoHandle.RotateX || _activeHandle == GizmoHandle.RotateY || _activeModalOp == ObjectModalOpKind.Rotate)
                && mParam == null && lParam == null && rotEff == null)
            {
                rotEff = new RotateEffect { Is3D = true };
                item.VideoEffects = item.VideoEffects.Add(rotEff);
                _addedEffects.Add((item, rotEff));
            }

            Vector3 animPos = new(
                (float)item.X.GetValue(f, len, fps),
                (float)item.Y.GetValue(f, len, fps),
                (float)item.Z.GetValue(f, len, fps));

            Vector3 startEffRot = rotEff != null
                ? new Vector3(
                    (float)rotEff.X.GetValue(f, len, fps),
                    (float)rotEff.Y.GetValue(f, len, fps),
                    (float)rotEff.Z.GetValue(f, len, fps))
                : Vector3.Zero;

            Vector3 startModelRot = mParam != null
                ? new Vector3(
                    (float)mParam.LocalRotX.GetValue(f, len, fps),
                    (float)mParam.LocalRotY.GetValue(f, len, fps),
                    (float)mParam.LocalRotZ.GetValue(f, len, fps))
                : Vector3.Zero;

            Vector3 startModelScale = mParam != null
                ? new Vector3(
                    (float)mParam.ScaleX.GetValue(f, len, fps),
                    (float)mParam.ScaleY.GetValue(f, len, fps),
                    (float)mParam.ScaleZ.GetValue(f, len, fps))
                : new Vector3(100f, 100f, 100f);

            float startMasterScale = mParam != null ? (float)mParam.ModelScale.GetValue(f, len, fps) : 100f;

            Vector3 startLightDirWorld;
            if (lParam != null)
            {
                Vector3 rawDir = new(
                    (float)lParam.DirectionX.GetValue(f, len, fps),
                    (float)lParam.DirectionY.GetValue(f, len, fps),
                    (float)lParam.DirectionZ.GetValue(f, len, fps));
                startLightDirWorld = entry.UsesBlenderAxis ? BlenderAxisMath.BlenderToWorld(rawDir) : rawDir;
                if (startLightDirWorld.LengthSquared() > 1e-6f)
                    startLightDirWorld = Vector3.Normalize(startLightDirWorld);
                else
                    startLightDirWorld = entry.UsesBlenderAxis ? new Vector3(0f, 1f, 0f) : new Vector3(0f, -1f, 0f);
            }
            else
            {
                startLightDirWorld = entry.UsesBlenderAxis ? new Vector3(0f, 1f, 0f) : new Vector3(0f, -1f, 0f);
            }

            float startLightRange = lParam != null ? (float)lParam.Range.GetValue(f, len, fps) : 5000f;
            Vector2 startLightArea = lParam != null
                ? new Vector2((float)lParam.AreaWidth.GetValue(f, len, fps), (float)lParam.AreaHeight.GetValue(f, len, fps))
                : new Vector2(200f, 200f);

            SnapshotAnims(item, mParam, lParam, rotEff);

            _targets.Add(new DragTargetState
            {
                Item = item,
                SnapshotEntry = entry,
                ModelParam = mParam,
                LightParam = lParam,
                Rotate3DEffect = rotEff,
                StartAnimPos = animPos,
                StartAnimZoom = (float)item.Zoom.GetValue(f, len, fps),
                StartAnimRotZ = (float)item.Rotation.GetValue(f, len, fps),
                StartRotateEffectDeg = startEffRot,
                StartModelLocalRotDeg = startModelRot,
                StartModelLocalScale = startModelScale,
                StartModelMasterScale = startMasterScale,
                StartItemRotMatrix = entry.UsesBlenderAxis
                    ? BlenderAxisMath.ComposeItemRotationBlender(entry.DrawDescription.Rotation)
                    : RotationEulerMath.ComposeYmmRotation(entry.DrawDescription.Rotation),
                StartModelLocalRotMatrix = entry.UsesBlenderAxis
                    ? BlenderAxisMath.ComposeModelLocalRotationBlender(startModelRot)
                    : RotationEulerMath.ComposeModelLocalRotation(startModelRot),
                StartLightDir = startLightDirWorld,
                StartLightRange = startLightRange,
                StartLightArea = startLightArea,
            });

            _liveOverrides[item] = new LiveTransformOverride();
        }
    }

    private void SnapshotAnims(
        IVideoItem item,
        Model3D.ID3DModelTransformParameter? mParam,
        Lighting.D3DLightShapeParameter? lParam,
        RotateEffect? rotEff)
    {
        void Save(Animation a) => _savedAnims.Add((a, a.Values.Select(v => v.Value).ToArray()));

        Save(item.X);
        Save(item.Y);
        Save(item.Z);
        Save(item.Zoom);
        Save(item.Rotation);

        if (mParam != null)
        {
            Save(mParam.ModelScale);
            Save(mParam.ScaleX);
            Save(mParam.ScaleY);
            Save(mParam.ScaleZ);
            Save(mParam.LocalRotX);
            Save(mParam.LocalRotY);
            Save(mParam.LocalRotZ);
        }
        if (lParam != null)
        {
            Save(lParam.DirectionX);
            Save(lParam.DirectionY);
            Save(lParam.DirectionZ);
            Save(lParam.Range);
            Save(lParam.AreaWidth);
            Save(lParam.AreaHeight);
        }
        if (rotEff != null)
        {
            Save(rotEff.X);
            Save(rotEff.Y);
            Save(rotEff.Z);
        }
    }

    private void ApplyTranslationDelta(Vector3 worldDelta)
    {
        for (int i = 0; i < _targets.Count; i++)
        {
            var t = _targets[i];
            Vector3 animDelta = t.SnapshotEntry.UsesBlenderAxis
                ? BlenderAxisMath.WorldToBlender(worldDelta)
                : worldDelta;
            Vector3 targetPos = t.StartAnimPos + animDelta;

            SetAnimTarget(t.Item, t.Item.X, t.SnapshotEntry, t.StartAnimPos.X, targetPos.X);
            SetAnimTarget(t.Item, t.Item.Y, t.SnapshotEntry, t.StartAnimPos.Y, targetPos.Y);
            SetAnimTarget(t.Item, t.Item.Z, t.SnapshotEntry, t.StartAnimPos.Z, targetPos.Z);

            _liveOverrides[t.Item].AnimPos = targetPos;
        }
        DepthSortVideoPlayerPatch.SetTimelineChanged();
    }

    private void ApplyRotationDelta(Vector3 worldAxis, float angleRad)
    {
        var worldRotDelta = Matrix4x4.CreateFromAxisAngle(worldAxis, angleRad);

        for (int i = 0; i < _targets.Count; i++)
        {
            var t = _targets[i];
            var ov = _liveOverrides[t.Item];
            bool useBlender = t.SnapshotEntry.UsesBlenderAxis;

            if (t.ModelParam != null)
            {
                var localDelta = RotationEulerMath.WorldDeltaToModelLocalDelta(worldRotDelta, t.StartItemRotMatrix);
                var newLocalMat = RotationEulerMath.Orthonormalize(t.StartModelLocalRotMatrix * localDelta);
                Vector3 deg = useBlender
                    ? BlenderAxisMath.DecomposeModelLocalRotationBlender(newLocalMat)
                    : RotationEulerMath.DecomposeModelLocalRotation(newLocalMat);

                SetAnimTarget(t.Item, t.ModelParam.LocalRotX, t.SnapshotEntry, t.StartModelLocalRotDeg.X, deg.X);
                SetAnimTarget(t.Item, t.ModelParam.LocalRotY, t.SnapshotEntry, t.StartModelLocalRotDeg.Y, deg.Y);
                SetAnimTarget(t.Item, t.ModelParam.LocalRotZ, t.SnapshotEntry, t.StartModelLocalRotDeg.Z, deg.Z);

                ov.ModelLocalRotDeg = deg;
            }
            else if (t.LightParam != null)
            {
                Vector3 newWorldDir = Vector3.TransformNormal(t.StartLightDir, worldRotDelta);
                if (newWorldDir.LengthSquared() > 1e-6f) newWorldDir = Vector3.Normalize(newWorldDir);

                Vector3 startParamDir = useBlender ? BlenderAxisMath.WorldToBlender(t.StartLightDir) : t.StartLightDir;
                Vector3 newParamDir = useBlender ? BlenderAxisMath.WorldToBlender(newWorldDir) : newWorldDir;

                SetAnimTarget(t.Item, t.LightParam.DirectionX, t.SnapshotEntry, startParamDir.X, newParamDir.X);
                SetAnimTarget(t.Item, t.LightParam.DirectionY, t.SnapshotEntry, startParamDir.Y, newParamDir.Y);
                SetAnimTarget(t.Item, t.LightParam.DirectionZ, t.SnapshotEntry, startParamDir.Z, newParamDir.Z);

                ov.LightDirection = newWorldDir;
            }
            else if (t.Rotate3DEffect != null)
            {
                var newMat = RotationEulerMath.Orthonormalize(t.StartItemRotMatrix * worldRotDelta);
                Vector3 decomposed = useBlender
                    ? BlenderAxisMath.DecomposeItemRotationBlender(newMat)
                    : RotationEulerMath.DecomposeYmmRotation(newMat);
                Vector3 deltaWorldDeg = decomposed - t.SnapshotEntry.DrawDescription.Rotation;
                Vector3 targetEff = t.StartRotateEffectDeg + deltaWorldDeg;

                SetAnimTarget(t.Item, t.Rotate3DEffect.X, t.SnapshotEntry, t.StartRotateEffectDeg.X, targetEff.X);
                SetAnimTarget(t.Item, t.Rotate3DEffect.Y, t.SnapshotEntry, t.StartRotateEffectDeg.Y, targetEff.Y);
                SetAnimTarget(t.Item, t.Rotate3DEffect.Z, t.SnapshotEntry, t.StartRotateEffectDeg.Z, targetEff.Z);

                ov.RotateEffectDeg = targetEff;
            }
            else
            {
                float deltaDeg = angleRad * (180f / MathF.PI);
                Vector3 refAxis = useBlender ? Vector3.UnitY : Vector3.UnitZ;
                if (Vector3.Dot(worldAxis, refAxis) < 0f) deltaDeg = -deltaDeg;
                float targetRz = t.StartAnimRotZ + deltaDeg;
                SetAnimTarget(t.Item, t.Item.Rotation, t.SnapshotEntry, t.StartAnimRotZ, targetRz);
                ov.AnimRotZ = targetRz;
            }
        }
        DepthSortVideoPlayerPatch.SetTimelineChanged();
    }

    private void ApplyScaleRatio(GizmoHandle handle, float ratio)
    {
        if (handle == GizmoHandle.ScaleUniform)
        {
            ApplyUniformScale(ratio);
            return;
        }

        ApplyScaleAlongWorldAxis(_dragAxis, excludePlane: false, ratio, areaHintHandle: handle);
    }

    private void ApplyScaleModal(AxisConstraintMode constraint, float ratio)
    {
        if (constraint == AxisConstraintMode.None)
        {
            ApplyUniformScale(ratio);
            return;
        }

        bool exclude = constraint is AxisConstraintMode.ExcludeX or AxisConstraintMode.ExcludeY or AxisConstraintMode.ExcludeZ;
        Vector3 axisWorld = ResolveModalConstraintAxisWorld();
        GizmoHandle areaHint = constraint switch
        {
            AxisConstraintMode.X => GizmoHandle.ScaleX,
            AxisConstraintMode.Y => GizmoHandle.ScaleY,
            AxisConstraintMode.Z => GizmoHandle.ScaleZ,
            _ => GizmoHandle.None,
        };
        ApplyScaleAlongWorldAxis(axisWorld, exclude, ratio, areaHint);
    }

    private void ApplyUniformScale(float ratio)
    {
        for (int i = 0; i < _targets.Count; i++)
        {
            var t = _targets[i];
            var ov = _liveOverrides[t.Item];

            if (t.ModelParam != null)
            {
                float targetMaster = MathF.Max(0.1f, t.StartModelMasterScale * ratio);
                SetAnimTarget(t.Item, t.ModelParam.ModelScale, t.SnapshotEntry, t.StartModelMasterScale, targetMaster);
                SetAnimTarget(t.Item, t.ModelParam.ScaleX, t.SnapshotEntry, t.StartModelLocalScale.X, t.StartModelLocalScale.X);
                SetAnimTarget(t.Item, t.ModelParam.ScaleY, t.SnapshotEntry, t.StartModelLocalScale.Y, t.StartModelLocalScale.Y);
                SetAnimTarget(t.Item, t.ModelParam.ScaleZ, t.SnapshotEntry, t.StartModelLocalScale.Z, t.StartModelLocalScale.Z);
                ov.ModelMasterScale = targetMaster;
                ov.ModelLocalScale = t.StartModelLocalScale;
            }
            else if (t.LightParam != null)
            {
                float targetRange = MathF.Max(1f, t.StartLightRange * ratio);
                SetAnimTarget(t.Item, t.LightParam.Range, t.SnapshotEntry, t.StartLightRange, targetRange);
                SetAnimTarget(t.Item, t.LightParam.AreaWidth, t.SnapshotEntry, t.StartLightArea.X, t.StartLightArea.X);
                SetAnimTarget(t.Item, t.LightParam.AreaHeight, t.SnapshotEntry, t.StartLightArea.Y, t.StartLightArea.Y);
                ov.LightRange = targetRange;
                ov.LightAreaSize = t.StartLightArea;
            }
            else
            {
                float targetZoom = MathF.Max(0.1f, t.StartAnimZoom * ratio);
                SetAnimTarget(t.Item, t.Item.Zoom, t.SnapshotEntry, t.StartAnimZoom, targetZoom);
                ov.AnimZoom = targetZoom;
            }
        }
        DepthSortVideoPlayerPatch.SetTimelineChanged();
    }

    private void ApplyScaleAlongWorldAxis(Vector3 scaleAxisWorld, bool excludePlane, float ratio, GizmoHandle areaHintHandle = GizmoHandle.None)
    {
        float axisLen = scaleAxisWorld.Length();
        Vector3 dirWorld = axisLen > 1e-6f ? scaleAxisWorld / axisLen : Vector3.UnitX;

        for (int i = 0; i < _targets.Count; i++)
        {
            var t = _targets[i];
            var ov = _liveOverrides[t.Item];

            if (t.ModelParam != null)
            {
                Matrix4x4 localOrient = GetTargetStartWorldOrientation(t);
                Vector3 lX = NormalizeOrDefault(new Vector3(localOrient.M11, localOrient.M12, localOrient.M13), Vector3.UnitX);
                Vector3 lY = NormalizeOrDefault(new Vector3(localOrient.M21, localOrient.M22, localOrient.M23), Vector3.UnitY);
                Vector3 lZ = NormalizeOrDefault(new Vector3(localOrient.M31, localOrient.M32, localOrient.M33), Vector3.UnitZ);

                float cX = Vector3.Dot(lX, dirWorld);
                float cY = Vector3.Dot(lY, dirWorld);
                float cZ = Vector3.Dot(lZ, dirWorld);

                float wX = excludePlane ? Math.Clamp(1f - cX * cX, 0f, 1f) : Math.Clamp(cX * cX, 0f, 1f);
                float wY = excludePlane ? Math.Clamp(1f - cY * cY, 0f, 1f) : Math.Clamp(cY * cY, 0f, 1f);
                float wZ = excludePlane ? Math.Clamp(1f - cZ * cZ, 0f, 1f) : Math.Clamp(cZ * cZ, 0f, 1f);

                float mX = MathF.Max(0.01f, 1f + (ratio - 1f) * wX);
                float mY = MathF.Max(0.01f, 1f + (ratio - 1f) * wY);
                float mZ = MathF.Max(0.01f, 1f + (ratio - 1f) * wZ);

                Vector3 s = t.StartModelLocalScale;
                float tx = MathF.Max(0.1f, s.X * mX);
                float ty = MathF.Max(0.1f, s.Y * mY);
                float tz = MathF.Max(0.1f, s.Z * mZ);

                SetAnimTarget(t.Item, t.ModelParam.ModelScale, t.SnapshotEntry, t.StartModelMasterScale, t.StartModelMasterScale);
                SetAnimTarget(t.Item, t.ModelParam.ScaleX, t.SnapshotEntry, s.X, tx);
                SetAnimTarget(t.Item, t.ModelParam.ScaleY, t.SnapshotEntry, s.Y, ty);
                SetAnimTarget(t.Item, t.ModelParam.ScaleZ, t.SnapshotEntry, s.Z, tz);

                ov.ModelMasterScale = t.StartModelMasterScale;
                ov.ModelLocalScale = new Vector3(tx, ty, tz);
            }
            else if (t.LightParam != null)
            {
                GizmoHandle areaHeightHandle = t.SnapshotEntry.UsesBlenderAxis ? GizmoHandle.ScaleZ : GizmoHandle.ScaleY;
                if (!excludePlane && t.SnapshotEntry.Light?.Type == Lighting.LightType.Area && (areaHintHandle == GizmoHandle.ScaleX || areaHintHandle == areaHeightHandle))
                {
                    Vector2 area = t.StartLightArea;
                    if (areaHintHandle == GizmoHandle.ScaleX)
                        area.X = MathF.Max(1f, area.X * ratio);
                    else
                        area.Y = MathF.Max(1f, area.Y * ratio);

                    SetAnimTarget(t.Item, t.LightParam.Range, t.SnapshotEntry, t.StartLightRange, t.StartLightRange);
                    SetAnimTarget(t.Item, t.LightParam.AreaWidth, t.SnapshotEntry, t.StartLightArea.X, area.X);
                    SetAnimTarget(t.Item, t.LightParam.AreaHeight, t.SnapshotEntry, t.StartLightArea.Y, area.Y);
                    ov.LightRange = t.StartLightRange;
                    ov.LightAreaSize = area;
                }
                else
                {
                    float targetRange = MathF.Max(1f, t.StartLightRange * ratio);
                    SetAnimTarget(t.Item, t.LightParam.Range, t.SnapshotEntry, t.StartLightRange, targetRange);
                    SetAnimTarget(t.Item, t.LightParam.AreaWidth, t.SnapshotEntry, t.StartLightArea.X, t.StartLightArea.X);
                    SetAnimTarget(t.Item, t.LightParam.AreaHeight, t.SnapshotEntry, t.StartLightArea.Y, t.StartLightArea.Y);
                    ov.LightRange = targetRange;
                    ov.LightAreaSize = t.StartLightArea;
                }
            }
            else
            {
                float targetZoom = MathF.Max(0.1f, t.StartAnimZoom * ratio);
                SetAnimTarget(t.Item, t.Item.Zoom, t.SnapshotEntry, t.StartAnimZoom, targetZoom);
                ov.AnimZoom = targetZoom;
            }
        }
        DepthSortVideoPlayerPatch.SetTimelineChanged();
    }

    private static Vector3 NormalizeOrDefault(Vector3 v, Vector3 fallback)
    {
        float l = v.Length();
        return l > 1e-6f ? v / l : fallback;
    }

    private static Matrix4x4 GetTargetStartWorldOrientation(DragTargetState t)
    {
        bool useBlender = t.SnapshotEntry.UsesBlenderAxis;
        if (t.ModelParam != null)
        {
            var yFlip = Matrix4x4.CreateScale(1f, -1f, 1f);
            if (useBlender)
            {
                var combined = BlenderAxisMath.BlenderLocalToModelLocal * t.StartModelLocalRotMatrix * yFlip * t.StartItemRotMatrix;
                return BlenderAxisMath.OrthonormalizePreserveHandedness(combined);
            }
            else
            {
                var combined = t.StartModelLocalRotMatrix * yFlip * t.StartItemRotMatrix;
                return RotationEulerMath.Orthonormalize(yFlip * combined);
            }
        }

        if (useBlender)
            return BlenderAxisMath.OrthonormalizePreserveHandedness(BlenderAxisMath.BlenderWorldBasis * t.StartItemRotMatrix);

        return RotationEulerMath.Orthonormalize(t.StartItemRotMatrix);
    }

    public bool TryBeginModal(
        ObjectModalOpKind op,
        Vector2 mousePx,
        IReadOnlyList<IVideoItem> selectedItems,
        ViewportSceneSnapshot? snapshot,
        ViewportCamera camera,
        float vw,
        float vh)
    {
        if (op == ObjectModalOpKind.None || snapshot == null || selectedItems.Count == 0)
            return false;

        if (IsDragging)
            CancelDrag();
        if (IsModalActive)
            CancelModal();

        if (!TryComputeGizmo(selectedItems, snapshot, camera, out var gizmo))
            return false;

        _modalPivotWorld = gizmo.Origin;
        _modalWorldBasis = UseBlenderAxis ? BlenderAxisMath.BlenderWorldBasis : Matrix4x4.Identity;
        _modalLocalBasis = _modalWorldBasis;
        if (selectedItems.Count == 1)
        {
            var entry = snapshot.Items.FirstOrDefault(x => x.Item == selectedItems[0]);
            if (entry != null)
                _modalLocalBasis = GetItemWorldOrientation(entry);
        }

        _activeModalOp = op;
        _modalAxisConstraint = AxisConstraintMode.None;
        _modalConstraintSpace = AxisConstraintSpace.World;
        _modalStartMousePx = mousePx;
        _modalLastMousePx = mousePx;
        _modalAccumAngleRad = 0f;
        _modalNumericBuffer = string.Empty;
        _modalLastTranslationDelta = Vector3.Zero;
        _modalLastAngleDeg = 0f;
        _modalLastScaleRatio = 1f;
        _modalLastSnapActive = false;

        PrepareDragTargets(selectedItems, snapshot);
        if (_targets.Count == 0)
        {
            _activeModalOp = ObjectModalOpKind.None;
            return false;
        }

        _mode = op switch
        {
            ObjectModalOpKind.Grab => GizmoMode.Translate,
            ObjectModalOpKind.Rotate => GizmoMode.Rotate,
            ObjectModalOpKind.Scale => GizmoMode.Scale,
            _ => _mode,
        };
        return true;
    }

    public void ToggleModalAxisConstraint(AxisConstraintMode singleAxis, bool excludePlane)
    {
        if (!IsModalActive) return;

        AxisConstraintMode target = excludePlane
            ? singleAxis switch
            {
                AxisConstraintMode.X => AxisConstraintMode.ExcludeX,
                AxisConstraintMode.Y => AxisConstraintMode.ExcludeY,
                AxisConstraintMode.Z => AxisConstraintMode.ExcludeZ,
                _ => AxisConstraintMode.None
            }
            : singleAxis;

        AxisConstraintSpace primarySpace = _space == GizmoSpace.Local ? AxisConstraintSpace.Local : AxisConstraintSpace.World;
        AxisConstraintSpace secondarySpace = primarySpace == AxisConstraintSpace.Local ? AxisConstraintSpace.World : AxisConstraintSpace.Local;

        if (_modalAxisConstraint != target)
        {
            _modalAxisConstraint = target;
            _modalConstraintSpace = primarySpace;
        }
        else if (_modalConstraintSpace == primarySpace)
        {
            _modalConstraintSpace = secondarySpace;
        }
        else
        {
            _modalAxisConstraint = AxisConstraintMode.None;
            _modalConstraintSpace = primarySpace;
        }
    }

    public bool TryHandleModalNumericKey(Key key)
    {
        if (!IsModalActive) return false;

        if (key == Key.Back)
        {
            if (_modalNumericBuffer.Length > 0)
            {
                _modalNumericBuffer = _modalNumericBuffer[..^1];
                return true;
            }
            return false;
        }

        if (key == Key.OemMinus || key == Key.Subtract)
        {
            _modalNumericBuffer = _modalNumericBuffer.StartsWith("-", StringComparison.Ordinal)
                ? _modalNumericBuffer[1..]
                : "-" + _modalNumericBuffer;
            return true;
        }

        if (key == Key.OemPeriod || key == Key.Decimal)
        {
            if (!_modalNumericBuffer.Contains('.'))
            {
                _modalNumericBuffer += (_modalNumericBuffer.Length == 0 || _modalNumericBuffer == "-")
                    ? "0."
                    : ".";
            }
            return true;
        }

        char digit = key switch
        {
            Key.D0 or Key.NumPad0 => '0',
            Key.D1 or Key.NumPad1 => '1',
            Key.D2 or Key.NumPad2 => '2',
            Key.D3 or Key.NumPad3 => '3',
            Key.D4 or Key.NumPad4 => '4',
            Key.D5 or Key.NumPad5 => '5',
            Key.D6 or Key.NumPad6 => '6',
            Key.D7 or Key.NumPad7 => '7',
            Key.D8 or Key.NumPad8 => '8',
            Key.D9 or Key.NumPad9 => '9',
            _ => '\0'
        };

        if (digit != '\0' && _modalNumericBuffer.Length < 12)
        {
            _modalNumericBuffer += digit;
            return true;
        }

        return false;
    }

    public void UpdateModal(
        Vector2 mousePx,
        ViewportCamera camera,
        float vw,
        float vh,
        ModifierKeys modifiers)
    {
        if (!IsModalActive) return;

        if (_activeModalOp == ObjectModalOpKind.Rotate)
        {
            var pivotPx = camera.WorldToScreen(_modalPivotWorld, vw, vh) ?? _modalStartMousePx;
            Vector2 prevDir = _modalLastMousePx - pivotPx;
            Vector2 curDir = mousePx - pivotPx;
            if (prevDir.LengthSquared() > 1f && curDir.LengthSquared() > 1f)
            {
                float dAng = MathF.Atan2(curDir.Y, curDir.X) - MathF.Atan2(prevDir.Y, prevDir.X);
                if (dAng > MathF.PI) dAng -= MathF.Tau;
                else if (dAng < -MathF.PI) dAng += MathF.Tau;
                float fineRot = (modifiers & ModifierKeys.Shift) != 0 && _modalAxisConstraint == AxisConstraintMode.None
                    ? 0.25f
                    : 1f;
                _modalAccumAngleRad += dAng * fineRot;
            }
        }

        _modalLastMousePx = mousePx;
        ApplyModalWithCurrentInputs(camera, vw, vh, modifiers);
    }

    public void ReapplyModal(
        ViewportCamera camera,
        float vw,
        float vh,
        ModifierKeys modifiers)
    {
        if (!IsModalActive) return;
        ApplyModalWithCurrentInputs(camera, vw, vh, modifiers);
    }

    private Vector3 ResolveModalConstraintAxisWorld()
    {
        var basis = ModalConstraintBasis;
        Vector3 localUnit = _modalAxisConstraint switch
        {
            AxisConstraintMode.X or AxisConstraintMode.ExcludeX => Vector3.UnitX,
            AxisConstraintMode.Y or AxisConstraintMode.ExcludeY => Vector3.UnitY,
            AxisConstraintMode.Z or AxisConstraintMode.ExcludeZ => Vector3.UnitZ,
            _ => Vector3.UnitY
        };
        Vector3 v = Vector3.TransformNormal(localUnit, basis);
        float len = v.Length();
        return len > 1e-6f ? v / len : localUnit;
    }

    private Vector3 ResolveModalNumericFreeDir(Vector3 camRight)
    {
        var basis = ModalConstraintBasis;
        if (_modalAxisConstraint is AxisConstraintMode.X or AxisConstraintMode.Y or AxisConstraintMode.Z)
            return ResolveModalConstraintAxisWorld();

        if (_modalAxisConstraint is AxisConstraintMode.ExcludeX or AxisConstraintMode.ExcludeY or AxisConstraintMode.ExcludeZ)
        {
            Vector3 planeUnit = _modalAxisConstraint == AxisConstraintMode.ExcludeX ? Vector3.UnitY : Vector3.UnitX;
            Vector3 v = Vector3.TransformNormal(planeUnit, basis);
            float len = v.Length();
            if (len > 1e-6f) return v / len;
        }
        return camRight;
    }

    private void ApplyModalWithCurrentInputs(ViewportCamera camera, float vw, float vh, ModifierKeys mods)
    {
        bool hasNum = float.TryParse(_modalNumericBuffer, NumberStyles.Float, CultureInfo.InvariantCulture, out float numVal);
        bool snap = SnapEnabled ^ ((mods & ModifierKeys.Control) != 0);
        bool fine = (mods & ModifierKeys.Shift) != 0 && _modalAxisConstraint == AxisConstraintMode.None;
        _modalLastSnapActive = snap;

        float gStep = MathF.Max(1f, GridSnapStep);
        float aStepDeg = MathF.Max(1f, AngleSnapDeg);
        float sStep = MathF.Max(0.01f, ScaleSnapStep);

        camera.GetCameraAxes(out var camRight, out _, out var camFwd);
        Vector3 axisWorld = ResolveModalConstraintAxisWorld();

        switch (_activeModalOp)
        {
            case ObjectModalOpKind.Grab:
            {
                Vector3 worldDelta = Vector3.Zero;
                if (hasNum)
                {
                    Vector3 dir = ResolveModalNumericFreeDir(camRight);
                    worldDelta = dir * numVal;
                }
                else
                {
                    var r0 = camera.ScreenToRay(_modalStartMousePx.X, _modalStartMousePx.Y, vw, vh);
                    var r1 = camera.ScreenToRay(_modalLastMousePx.X, _modalLastMousePx.Y, vw, vh);

                    if (_modalAxisConstraint is AxisConstraintMode.X or AxisConstraintMode.Y or AxisConstraintMode.Z)
                    {
                        var t0 = r0.ClosestParameterOnAxis(_modalPivotWorld, axisWorld);
                        var t1 = r1.ClosestParameterOnAxis(_modalPivotWorld, axisWorld);
                        if (t0.HasValue && t1.HasValue)
                        {
                            float deltaS = t1.Value - t0.Value;
                            if (fine) deltaS *= 0.2f;
                            if (snap) deltaS = MathF.Round(deltaS / gStep) * gStep;
                            worldDelta = axisWorld * deltaS;
                        }
                    }
                    else
                    {
                        Vector3 planeNorm = _modalAxisConstraint is AxisConstraintMode.ExcludeX or AxisConstraintMode.ExcludeY or AxisConstraintMode.ExcludeZ
                            ? axisWorld
                            : -camFwd;
                        var h0 = r0.IntersectPlaneUnbounded(_modalPivotWorld, planeNorm);
                        var h1 = r1.IntersectPlaneUnbounded(_modalPivotWorld, planeNorm);
                        if (h0.HasValue && h1.HasValue)
                        {
                            worldDelta = h1.Value - h0.Value;
                            if (fine) worldDelta *= 0.2f;
                            if (snap)
                            {
                                var basis = ModalConstraintBasis;
                                Vector3 bx = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitX, basis));
                                Vector3 by = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, basis));
                                Vector3 bz = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, basis));
                                float sx = MathF.Round(Vector3.Dot(worldDelta, bx) / gStep) * gStep;
                                float sy = MathF.Round(Vector3.Dot(worldDelta, by) / gStep) * gStep;
                                float sz = MathF.Round(Vector3.Dot(worldDelta, bz) / gStep) * gStep;
                                worldDelta = bx * sx + by * sy + bz * sz;
                            }
                        }
                    }
                }

                _modalLastTranslationDelta = UseBlenderAxis ? BlenderAxisMath.WorldToBlender(worldDelta) : worldDelta;
                ApplyTranslationDelta(worldDelta);
                break;
            }

            case ObjectModalOpKind.Rotate:
            {
                Vector3 rotAxis = _modalAxisConstraint == AxisConstraintMode.None ? camFwd : axisWorld;
                float angleRad;
                if (hasNum)
                {
                    float signedDeg = (UseBlenderAxis && _modalAxisConstraint != AxisConstraintMode.None) ? -numVal : numVal;
                    angleRad = signedDeg * (MathF.PI / 180f);
                    _modalLastAngleDeg = numVal;
                }
                else
                {
                    angleRad = _modalAccumAngleRad;
                    if (snap)
                    {
                        float stepRad = aStepDeg * (MathF.PI / 180f);
                        angleRad = MathF.Round(angleRad / stepRad) * stepRad;
                    }
                    _modalLastAngleDeg = angleRad * (180f / MathF.PI);
                    if (UseBlenderAxis && _modalAxisConstraint != AxisConstraintMode.None)
                        _modalLastAngleDeg = -_modalLastAngleDeg;
                }

                ApplyRotationDelta(rotAxis, angleRad);
                break;
            }

            case ObjectModalOpKind.Scale:
            {
                float ratio;
                if (hasNum)
                {
                    ratio = numVal;
                }
                else
                {
                    var pivotPx = camera.WorldToScreen(_modalPivotWorld, vw, vh) ?? _modalStartMousePx;
                    Vector2 d0 = _modalStartMousePx - pivotPx;
                    Vector2 d1 = _modalLastMousePx - pivotPx;
                    float len0 = d0.Length();
                    ratio = len0 > 6f
                        ? Vector2.Dot(d1, d0) / (len0 * len0)
                        : 1f + (_modalLastMousePx.X - _modalStartMousePx.X) * 0.01f;
                    if (fine) ratio = 1f + (ratio - 1f) * 0.25f;
                    if (snap) ratio = MathF.Round(ratio / sStep) * sStep;
                }

                ratio = Math.Clamp(ratio, 0.01f, 50f);
                _modalLastScaleRatio = ratio;
                ApplyScaleModal(_modalAxisConstraint, ratio);
                break;
            }
        }
    }

    public void ConfirmModal(UndoRedoManager? undoRedoManager)
    {
        if (!IsModalActive) return;
        _targets.Clear();
        _savedAnims.Clear();
        _addedEffects.Clear();
        _liveOverrides.Clear();
        ResetModalFields();

        undoRedoManager?.Record();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
    }

    public void CancelModal()
    {
        if (!IsModalActive && _activeModalOp == ObjectModalOpKind.None) return;

        for (int i = 0; i < _savedAnims.Count; i++)
        {
            var (anim, vals) = _savedAnims[i];
            int cnt = Math.Min(anim.Values.Count, vals.Length);
            for (int k = 0; k < cnt; k++)
                anim.Values[k].Value = vals[k];
        }

        for (int i = 0; i < _addedEffects.Count; i++)
        {
            var (item, eff) = _addedEffects[i];
            if (item.VideoEffects != null && item.VideoEffects.Contains(eff))
                item.VideoEffects = item.VideoEffects.Remove(eff);
        }

        _targets.Clear();
        _savedAnims.Clear();
        _addedEffects.Clear();
        _liveOverrides.Clear();
        ResetModalFields();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
    }

    private void ResetModalFields()
    {
        _activeModalOp = ObjectModalOpKind.None;
        _modalAxisConstraint = AxisConstraintMode.None;
        _modalConstraintSpace = AxisConstraintSpace.World;
        _modalNumericBuffer = string.Empty;
        _modalAccumAngleRad = 0f;
        _modalLastTranslationDelta = Vector3.Zero;
        _modalLastAngleDeg = 0f;
        _modalLastScaleRatio = 1f;
        _modalLastSnapActive = false;
    }

    public string BuildModalStatusText()
    {
        string opLabel = _activeModalOp switch
        {
            ObjectModalOpKind.Grab => "移動 (G)",
            ObjectModalOpKind.Rotate => "回転 (R)",
            ObjectModalOpKind.Scale => "拡大縮小 (S)",
            _ => string.Empty
        };

        string spaceTag = _modalConstraintSpace == AxisConstraintSpace.Local ? "ローカル" : "ワールド";
        string axisTag = _modalAxisConstraint switch
        {
            AxisConstraintMode.X => $"X軸/{spaceTag}",
            AxisConstraintMode.Y => $"Y軸/{spaceTag}",
            AxisConstraintMode.Z => $"Z軸/{spaceTag}",
            AxisConstraintMode.ExcludeX => $"YZ平面/{spaceTag}",
            AxisConstraintMode.ExcludeY => $"XZ平面/{spaceTag}",
            AxisConstraintMode.ExcludeZ => $"XY平面/{spaceTag}",
            _ => "自由"
        };

        string valStr = _activeModalOp switch
        {
            ObjectModalOpKind.Grab => $"Δ=({_modalLastTranslationDelta.X:+0.0;-0.0;0.0}, {_modalLastTranslationDelta.Y:+0.0;-0.0;0.0}, {_modalLastTranslationDelta.Z:+0.0;-0.0;0.0})",
            ObjectModalOpKind.Rotate => $"角度={_modalLastAngleDeg:+0.0;-0.0;0.0}°",
            ObjectModalOpKind.Scale => $"倍率={_modalLastScaleRatio:F2}x ({_modalLastScaleRatio * 100f:F0}%)",
            _ => string.Empty
        };

        string numTag = string.IsNullOrEmpty(_modalNumericBuffer) ? string.Empty : $" | 数値入力: [{_modalNumericBuffer}_]";
        string snapTag = _modalLastSnapActive ? " | [スナップ]" : string.Empty;
        return $"[{opLabel} | {axisTag}] {valStr}{numTag}{snapTag} | X/Y/Z:軸固定 Shift+X/Y/Z:平面 | 0-9/-/./BS:数値 | Enter/左クリック:確定 | Esc/右クリック:取消";
    }

    public PrimaryTransformSnapshot ReadPrimaryTransform(
        IVideoItem? item,
        ViewportSceneSnapshot? snapshot,
        long fallbackFrame,
        int fallbackFps)
    {
        if (item == null) return default;

        var entry = snapshot?.Items.FirstOrDefault(x => x.Item == item);
        long f = entry?.ItemFrame ?? Math.Max(0, fallbackFrame - item.Frame);
        long len = entry?.ItemLength ?? Math.Max(1, item.Length);
        int fps = entry?.Fps ?? Math.Max(1, fallbackFps);
        bool useBlender = entry?.UsesBlenderAxis ?? UseBlenderAxis;

        var mParam = GetModelParam(item);
        var lParam = GetLightParam(item);
        var rotEff = Find3DRotateEffect(item);

        Vector3 pos = new(
            (float)item.X.GetValue(f, len, fps),
            (float)item.Y.GetValue(f, len, fps),
            (float)item.Z.GetValue(f, len, fps));

        if (_liveOverrides.TryGetValue(item, out var ov) && ov.AnimPos is { } ovPos)
            pos = ovPos;

        Vector3 rotOrDir;
        float uniformVal;
        Vector3 localScale = new(100f, 100f, 100f);

        if (mParam != null)
        {
            rotOrDir = new Vector3(
                (float)mParam.LocalRotX.GetValue(f, len, fps),
                (float)mParam.LocalRotY.GetValue(f, len, fps),
                (float)mParam.LocalRotZ.GetValue(f, len, fps));
            uniformVal = (float)mParam.ModelScale.GetValue(f, len, fps);
            localScale = new Vector3(
                (float)mParam.ScaleX.GetValue(f, len, fps),
                (float)mParam.ScaleY.GetValue(f, len, fps),
                (float)mParam.ScaleZ.GetValue(f, len, fps));

            if (ov != null)
            {
                if (ov.ModelLocalRotDeg is { } lr) rotOrDir = lr;
                if (ov.ModelMasterScale is { } ms) uniformVal = ms;
                if (ov.ModelLocalScale is { } ls) localScale = ls;
            }
        }
        else if (lParam != null)
        {
            rotOrDir = new Vector3(
                (float)lParam.DirectionX.GetValue(f, len, fps),
                (float)lParam.DirectionY.GetValue(f, len, fps),
                (float)lParam.DirectionZ.GetValue(f, len, fps));
            uniformVal = (float)lParam.Range.GetValue(f, len, fps);
            if (ov != null)
            {
                if (ov.LightDirection is { } ld)
                    rotOrDir = useBlender ? BlenderAxisMath.WorldToBlender(ld) : ld;
                if (ov.LightRange is { } lr) uniformVal = lr;
            }
        }
        else
        {
            float baseRz = (float)item.Rotation.GetValue(f, len, fps);
            if (rotEff != null)
            {
                rotOrDir = new Vector3(
                    (float)rotEff.X.GetValue(f, len, fps),
                    (float)rotEff.Y.GetValue(f, len, fps),
                    baseRz + (float)rotEff.Z.GetValue(f, len, fps));
            }
            else
            {
                rotOrDir = new Vector3(0f, 0f, baseRz);
            }
            uniformVal = (float)item.Zoom.GetValue(f, len, fps);

            if (ov != null)
            {
                if (ov.AnimRotZ is { } arz) rotOrDir.Z = arz + (rotEff != null ? (float)rotEff.Z.GetValue(f, len, fps) : 0f);
                if (ov.RotateEffectDeg is { } rdeg) rotOrDir = new Vector3(rdeg.X, rdeg.Y, baseRz + rdeg.Z);
                if (ov.AnimZoom is { } az) uniformVal = az;
            }
        }

        return new PrimaryTransformSnapshot
        {
            Valid = true,
            DisplayName = entry?.DisplayName ?? item.GetType().Name,
            Layer = entry?.Layer ?? item.Layer,
            IsModel = mParam != null,
            IsLight = lParam != null,
            Position = pos,
            RotationOrDir = rotOrDir,
            UniformScaleOrRange = uniformVal,
            ModelLocalScale = localScale,
        };
    }

    public void SetDirectPosition(IVideoItem item, ViewportSceneSnapshot? snapshot, long fallbackFrame, int fallbackFps, int axisIndex, double value)
    {
        if (item.IsLocked) return;
        ResolveTiming(item, snapshot, fallbackFrame, fallbackFps, out long f, out long len, out int fps);
        Animation anim = axisIndex switch
        {
            0 => item.X,
            1 => item.Y,
            _ => item.Z
        };
        SetDirectAnimValue(item, anim, f, len, fps, value);
    }

    public void SetDirectRotationOrDir(IVideoItem item, ViewportSceneSnapshot? snapshot, long fallbackFrame, int fallbackFps, int axisIndex, double value)
    {
        if (item.IsLocked) return;
        ResolveTiming(item, snapshot, fallbackFrame, fallbackFps, out long f, out long len, out int fps);

        var mParam = GetModelParam(item);
        if (mParam != null)
        {
            Animation anim = axisIndex switch
            {
                0 => mParam.LocalRotX,
                1 => mParam.LocalRotY,
                _ => mParam.LocalRotZ
            };
            SetDirectAnimValue(item, anim, f, len, fps, value);
            return;
        }

        var lParam = GetLightParam(item);
        if (lParam != null)
        {
            Animation anim = axisIndex switch
            {
                0 => lParam.DirectionX,
                1 => lParam.DirectionY,
                _ => lParam.DirectionZ
            };
            SetDirectAnimValue(item, anim, f, len, fps, value);
            return;
        }

        var rotEff = Find3DRotateEffect(item);
        if (axisIndex is 0 or 1 && rotEff == null)
        {
            rotEff = new RotateEffect { Is3D = true };
            item.VideoEffects = item.VideoEffects.Add(rotEff);
        }

        if (rotEff != null)
        {
            if (axisIndex == 0) SetDirectAnimValue(item, rotEff.X, f, len, fps, value);
            else if (axisIndex == 1) SetDirectAnimValue(item, rotEff.Y, f, len, fps, value);
            else
            {
                double baseRz = item.Rotation.GetValue(f, len, fps);
                SetDirectAnimValue(item, rotEff.Z, f, len, fps, value - baseRz);
            }
        }
        else
        {
            SetDirectAnimValue(item, item.Rotation, f, len, fps, value);
        }
    }

    public void SetDirectUniformScale(IVideoItem item, ViewportSceneSnapshot? snapshot, long fallbackFrame, int fallbackFps, double value)
    {
        if (item.IsLocked) return;
        ResolveTiming(item, snapshot, fallbackFrame, fallbackFps, out long f, out long len, out int fps);
        double clamped = Math.Max(0.1, value);

        if (GetModelParam(item) is { } mParam)
            SetDirectAnimValue(item, mParam.ModelScale, f, len, fps, clamped);
        else if (GetLightParam(item) is { } lParam)
            SetDirectAnimValue(item, lParam.Range, f, len, fps, clamped);
        else
            SetDirectAnimValue(item, item.Zoom, f, len, fps, clamped);
    }

    public void SetDirectModelLocalScale(IVideoItem item, ViewportSceneSnapshot? snapshot, long fallbackFrame, int fallbackFps, int axisIndex, double value)
    {
        if (item.IsLocked) return;
        var mParam = GetModelParam(item);
        if (mParam == null) return;
        ResolveTiming(item, snapshot, fallbackFrame, fallbackFps, out long f, out long len, out int fps);
        double clamped = Math.Max(0.1, value);
        Animation anim = axisIndex switch
        {
            0 => mParam.ScaleX,
            1 => mParam.ScaleY,
            _ => mParam.ScaleZ
        };
        SetDirectAnimValue(item, anim, f, len, fps, clamped);
    }

    public void ResetSelectedPosition(IReadOnlyList<IVideoItem> items, ViewportSceneSnapshot? snapshot, long fallbackFrame, int fallbackFps, UndoRedoManager? undoRedo)
    {
        bool any = false;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.IsLocked) continue;
            ResolveTiming(item, snapshot, fallbackFrame, fallbackFps, out long f, out long len, out int fps);
            SetDirectAnimValueNoNotify(item, item.X, f, len, fps, 0.0);
            SetDirectAnimValueNoNotify(item, item.Y, f, len, fps, 0.0);
            SetDirectAnimValueNoNotify(item, item.Z, f, len, fps, 0.0);
            any = true;
        }
        if (any)
        {
            undoRedo?.Record();
            DepthSortVideoPlayerPatch.SetTimelineChanged();
        }
    }

    public void ResetSelectedRotation(IReadOnlyList<IVideoItem> items, ViewportSceneSnapshot? snapshot, long fallbackFrame, int fallbackFps, UndoRedoManager? undoRedo)
    {
        bool any = false;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.IsLocked) continue;
            ResolveTiming(item, snapshot, fallbackFrame, fallbackFps, out long f, out long len, out int fps);
            if (GetModelParam(item) is { } mParam)
            {
                SetDirectAnimValueNoNotify(item, mParam.LocalRotX, f, len, fps, 0.0);
                SetDirectAnimValueNoNotify(item, mParam.LocalRotY, f, len, fps, 0.0);
                SetDirectAnimValueNoNotify(item, mParam.LocalRotZ, f, len, fps, 0.0);
            }
            else if (GetLightParam(item) is { } lParam)
            {
                bool useBlender = snapshot?.Items.FirstOrDefault(x => x.Item == item)?.UsesBlenderAxis ?? UseBlenderAxis;
                SetDirectAnimValueNoNotify(item, lParam.DirectionX, f, len, fps, 0.0);
                SetDirectAnimValueNoNotify(item, lParam.DirectionY, f, len, fps, useBlender ? 1.0 : -1.0);
                SetDirectAnimValueNoNotify(item, lParam.DirectionZ, f, len, fps, 0.0);
            }
            else
            {
                SetDirectAnimValueNoNotify(item, item.Rotation, f, len, fps, 0.0);
                if (Find3DRotateEffect(item) is { } rotEff)
                {
                    SetDirectAnimValueNoNotify(item, rotEff.X, f, len, fps, 0.0);
                    SetDirectAnimValueNoNotify(item, rotEff.Y, f, len, fps, 0.0);
                    SetDirectAnimValueNoNotify(item, rotEff.Z, f, len, fps, 0.0);
                }
            }
            any = true;
        }
        if (any)
        {
            undoRedo?.Record();
            DepthSortVideoPlayerPatch.SetTimelineChanged();
        }
    }

    public void ResetSelectedScale(IReadOnlyList<IVideoItem> items, ViewportSceneSnapshot? snapshot, long fallbackFrame, int fallbackFps, UndoRedoManager? undoRedo)
    {
        bool any = false;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.IsLocked) continue;
            ResolveTiming(item, snapshot, fallbackFrame, fallbackFps, out long f, out long len, out int fps);
            if (GetModelParam(item) is { } mParam)
            {
                SetDirectAnimValueNoNotify(item, mParam.ModelScale, f, len, fps, 100.0);
                SetDirectAnimValueNoNotify(item, mParam.ScaleX, f, len, fps, 100.0);
                SetDirectAnimValueNoNotify(item, mParam.ScaleY, f, len, fps, 100.0);
                SetDirectAnimValueNoNotify(item, mParam.ScaleZ, f, len, fps, 100.0);
            }
            else if (GetLightParam(item) is { } lParam)
            {
                SetDirectAnimValueNoNotify(item, lParam.Range, f, len, fps, 1000.0);
            }
            else
            {
                SetDirectAnimValueNoNotify(item, item.Zoom, f, len, fps, 100.0);
            }
            any = true;
        }
        if (any)
        {
            undoRedo?.Record();
            DepthSortVideoPlayerPatch.SetTimelineChanged();
        }
    }

    private static void ResolveTiming(
        IVideoItem item, ViewportSceneSnapshot? snapshot, long fallbackFrame, int fallbackFps,
        out long f, out long len, out int fps)
    {
        var entry = snapshot?.Items.FirstOrDefault(x => x.Item == item);
        f = entry?.ItemFrame ?? Math.Max(0, fallbackFrame - item.Frame);
        len = entry?.ItemLength ?? Math.Max(1, item.Length);
        fps = entry?.Fps ?? Math.Max(1, fallbackFps);
    }

    private void SetDirectAnimValue(IVideoItem item, Animation anim, long itemFrame, long itemLength, int fps, double newEvalValue)
    {
        SetDirectAnimValueNoNotify(item, anim, itemFrame, itemLength, fps, newEvalValue);
        DepthSortVideoPlayerPatch.SetTimelineChanged();
    }

    private void SetDirectAnimValueNoNotify(IVideoItem item, Animation anim, long itemFrame, long itemLength, int fps, double newEvalValue)
    {
        if (!_editKeyFrameOnly || anim.AnimationType == AnimationType.なし || !anim.AnimationType.IsKeyFrameSupported() || anim.Values.Count <= 1)
        {
            double curEval = anim.GetValue(itemFrame, itemLength, fps);
            double delta = newEvalValue - curEval;
            if (Math.Abs(delta) < 1e-6) return;

            if (anim.AnimationType == AnimationType.移動量指定)
            {
                anim.Values[0].Value = Math.Clamp(anim.Values[0].Value + delta, anim.MinValue, anim.MaxValue);
            }
            else
            {
                for (int i = 0; i < anim.Values.Count; i++)
                {
                    anim.Values[i].Value = Math.Clamp(anim.Values[i].Value + delta, anim.MinValue, anim.MaxValue);
                }
            }
            return;
        }

        int kfSlot = FindNearestKeyFrameValueIndex(item, itemFrame, anim.Values.Count);
        double curEvalKf = anim.GetValue(itemFrame, itemLength, fps);
        double diff = newEvalValue - curEvalKf;
        anim.Values[kfSlot].Value = Math.Clamp(anim.Values[kfSlot].Value + diff, anim.MinValue, anim.MaxValue);
    }

    private void SetAnimTarget(
        IVideoItem item,
        Animation anim,
        ViewportItemEntry entry,
        double startEvalValue,
        double newEvalValue)
    {
        if (!_editKeyFrameOnly || anim.AnimationType == AnimationType.なし || !anim.AnimationType.IsKeyFrameSupported() || anim.Values.Count <= 1)
        {
            double curEval = anim.GetValue(entry.ItemFrame, entry.ItemLength, entry.Fps);
            double delta = newEvalValue - curEval;
            if (Math.Abs(delta) < 1e-6) return;

            if (anim.AnimationType == AnimationType.移動量指定)
            {
                anim.Values[0].Value = Math.Clamp(anim.Values[0].Value + delta, anim.MinValue, anim.MaxValue);
            }
            else
            {
                for (int i = 0; i < anim.Values.Count; i++)
                {
                    anim.Values[i].Value = Math.Clamp(anim.Values[i].Value + delta, anim.MinValue, anim.MaxValue);
                }
            }
            return;
        }

        int kfSlot = FindNearestKeyFrameValueIndex(item, entry.ItemFrame, anim.Values.Count);
        double curSlot = anim.Values[kfSlot].Value;
        double diff = newEvalValue - startEvalValue;
        // Adjust saved baseline slot by diff for precise keyframe dragging
        double? savedSlot = FindSavedSlotValue(anim, kfSlot);
        double targetVal = (savedSlot ?? curSlot) + diff;
        anim.Values[kfSlot].Value = Math.Clamp(targetVal, anim.MinValue, anim.MaxValue);
    }

    private double? FindSavedSlotValue(Animation anim, int slot)
    {
        for (int i = 0; i < _savedAnims.Count; i++)
        {
            if (ReferenceEquals(_savedAnims[i].Anim, anim) && (uint)slot < (uint)_savedAnims[i].Values.Length)
                return _savedAnims[i].Values[slot];
        }
        return null;
    }

    private static int FindNearestKeyFrameValueIndex(IVideoItem item, long itemFrame, int valueCount)
    {
        var kfs = item.KeyFrames;
        if (kfs == null || kfs.Frames.Count == 0 || valueCount <= 1)
            return 0;

        int bestIdx = 0;
        long bestDist = Math.Abs(itemFrame - 0);

        for (int i = 0; i < kfs.Frames.Count && (i + 1) < valueCount; i++)
        {
            long d = Math.Abs(itemFrame - kfs.Frames[i]);
            if (d < bestDist)
            {
                bestDist = d;
                bestIdx = i + 1;
            }
        }

        int endIdx = Math.Min(kfs.Frames.Count + 1, valueCount - 1);
        long endDist = Math.Abs(itemFrame - Math.Max(0, item.Length - 1));
        if (endDist < bestDist)
            bestIdx = endIdx;

        return Math.Clamp(bestIdx, 0, valueCount - 1);
    }

    public Vector3 GetItemWorldPivot(ViewportItemEntry entry)
        => GetEffectiveDrawDescription(entry).Draw;

    public Matrix4x4 GetItemWorldOrientation(ViewportItemEntry entry)
    {
        var desc = GetEffectiveDrawDescription(entry);
        bool useBlender = entry.UsesBlenderAxis;
        var itemRot = useBlender
            ? BlenderAxisMath.ComposeItemRotationBlender(desc.Rotation)
            : RotationEulerMath.ComposeYmmRotation(desc.Rotation);

        if (entry.Kind == ViewportItemKind.BuiltInModel && entry.ModelSpec != null)
        {
            Vector3 localDeg = entry.ModelSpec.LocalRotationDeg;
            if (_liveOverrides.TryGetValue(entry.Item, out var ov) && ov.ModelLocalRotDeg is { } lr)
                localDeg = lr;

            var yFlip = Matrix4x4.CreateScale(1f, -1f, 1f);
            if (useBlender)
            {
                var localMat = BlenderAxisMath.ComposeModelLocalRotationBlender(localDeg);
                var combined = BlenderAxisMath.BlenderLocalToModelLocal * localMat * yFlip * itemRot;
                return BlenderAxisMath.OrthonormalizePreserveHandedness(combined);
            }
            else
            {
                var localMat = RotationEulerMath.ComposeModelLocalRotation(localDeg);
                var combined = localMat * yFlip * itemRot;
                // Remove reflection from YFlip so gizmo remains right-handed orthogonal axes along model orientation
                var absMat = yFlip * combined;
                return RotationEulerMath.Orthonormalize(absMat);
            }
        }

        if (useBlender)
        {
            return BlenderAxisMath.OrthonormalizePreserveHandedness(BlenderAxisMath.BlenderWorldBasis * itemRot);
        }

        return RotationEulerMath.Orthonormalize(itemRot);
    }

    public string BuildSelectionStatus(IReadOnlyList<IVideoItem> selectedItems, ViewportSceneSnapshot? snapshot)
    {
        string axisTag = UseBlenderAxis ? "[Blender軸] " : string.Empty;
        if (selectedItems.Count == 0)
            return $"{axisTag}選択なし（左クリックで選択 / 右ドラッグで視点回転 / 中ドラッグで移動 / ホイールで拡大）";

        var primary = selectedItems[0];
        var entry = snapshot?.Items.FirstOrDefault(x => x.Item == primary);
        if (entry == null)
            return $"{axisTag}選択: {primary.GetType().Name} (現在フレーム範囲外)";

        var desc = GetEffectiveDrawDescription(entry);
        Vector3 dispPos = entry.UsesBlenderAxis ? BlenderAxisMath.WorldToBlender(desc.Draw) : desc.Draw;
        string prefix = selectedItems.Count > 1 ? $"{axisTag}選択 {selectedItems.Count}件 [{entry.DisplayName}]" : $"{axisTag}選択: {entry.DisplayName}";

        if (entry.Kind == ViewportItemKind.BuiltInModel && entry.ModelSpec != null)
        {
            Vector3 lr = entry.ModelSpec.LocalRotationDeg;
            float ms = GetModelParam(primary) is { } mp
                ? (float)mp.ModelScale.GetValue(entry.ItemFrame, entry.ItemLength, entry.Fps)
                : 100f;
            if (_liveOverrides.TryGetValue(primary, out var ov))
            {
                if (ov.ModelLocalRotDeg is { } olr) lr = olr;
                if (ov.ModelMasterScale is { } oms) ms = oms;
            }
            return $"{prefix} | X={dispPos.X:F1} Y={dispPos.Y:F1} Z={dispPos.Z:F1} | 回転=({lr.X:F1}°, {lr.Y:F1}°, {lr.Z:F1}°) | 倍率={ms:F0}%";
        }

        if (entry.Kind == ViewportItemKind.Light && entry.Light != null)
        {
            var l = GetEffectiveLight(entry, desc);
            Vector3 dispDir = entry.UsesBlenderAxis ? BlenderAxisMath.WorldToBlender(l.Direction) : l.Direction;
            return $"{prefix} | X={dispPos.X:F1} Y={dispPos.Y:F1} Z={dispPos.Z:F1} | 向き=({dispDir.X:F2}, {dispDir.Y:F2}, {dispDir.Z:F2}) | 範囲={l.Range:F0}";
        }

        return $"{prefix} | X={dispPos.X:F1} Y={dispPos.Y:F1} Z={dispPos.Z:F1} | 回転=({desc.Rotation.X:F1}°, {desc.Rotation.Y:F1}°, {desc.Rotation.Z:F1}°) | 拡大={desc.Zoom.X * 100f:F0}%";
    }

    private static Vector3 GetCapturedAnimPos(ViewportItemEntry entry) => new(
        (float)entry.Item.X.GetValue(entry.ItemFrame, entry.ItemLength, entry.Fps),
        (float)entry.Item.Y.GetValue(entry.ItemFrame, entry.ItemLength, entry.Fps),
        (float)entry.Item.Z.GetValue(entry.ItemFrame, entry.ItemLength, entry.Fps));

    private static Model3D.ID3DModelTransformParameter? GetModelParam(IVideoItem item)
        => item is ShapeItem si ? si.ShapeParameter as Model3D.ID3DModelTransformParameter : null;

    private static Lighting.D3DLightShapeParameter? GetLightParam(IVideoItem item)
        => item is ShapeItem si ? si.ShapeParameter as Lighting.D3DLightShapeParameter : null;

    private static RotateEffect? Find3DRotateEffect(IVideoItem item)
    {
        if (item.VideoEffects == null) return null;
        for (int i = item.VideoEffects.Count - 1; i >= 0; i--)
        {
            if (item.VideoEffects[i] is RotateEffect re && re.IsEnabled)
                return re;
        }
        return null;
    }

    private static (Vector3 Right, Vector3 Up) BuildPlaneBasis(Vector3 normal)
    {
        Vector3 hint = MathF.Abs(normal.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitZ;
        Vector3 right = Vector3.Normalize(Vector3.Cross(hint, normal));
        Vector3 up = Vector3.Cross(normal, right);
        return (right, up);
    }

    private static float WrapAnglePi(float a)
    {
        while (a > MathF.PI) a -= MathF.Tau;
        while (a < -MathF.PI) a += MathF.Tau;
        return a;
    }
}
