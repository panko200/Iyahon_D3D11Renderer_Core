using System;
using System.Globalization;
using System.Numerics;
using System.Windows.Input;
using Iyahon_D3D11Renderer_Core.Model3D;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modeling;
using YukkuriMovieMaker.Project.Items;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Viewport3D;

/// <summary>
/// オブジェクトモードのまま 3D モデル内サブパーツ単体を G / R / S および 3D ギズモで
/// 非破壊トランスフォーム (IPRT1:) するマニピュレータ。
/// </summary>
internal sealed class ViewportPartManipulator
{
    public bool UseBlenderAxis { get; set; }
    public GizmoHandle HoveredHandle { get; set; } = GizmoHandle.None;
    public GizmoHandle ActiveHandle { get; private set; } = GizmoHandle.None;
    public bool IsGizmoDragging => ActiveHandle != GizmoHandle.None;
    public ObjectModalOpKind ActiveModalOp { get; private set; } = ObjectModalOpKind.None;
    public bool IsModalActive => ActiveModalOp != ObjectModalOpKind.None;
    public AxisConstraintMode AxisConstraint { get; private set; } = AxisConstraintMode.None;
    public AxisConstraintSpace ConstraintSpace { get; private set; } = AxisConstraintSpace.World;
    public Vector3 ModalPivotWorld { get; private set; }
    public Matrix4x4 ModalConstraintBasis { get; private set; } = Matrix4x4.Identity;
    public string NumericBuffer { get; private set; } = string.Empty;

    private IItem? _activeItem;
    private string? _activePartKey;
    private ID3DModelTransformParameter? _activeParam;
    private string _beforeVisibilityData = string.Empty;
    private PartTransformData _startTransform = PartTransformData.Identity;
    private Matrix4x4 _startModelWorld = Matrix4x4.Identity;
    private Vector3 _pivotLocal;
    private Vector2 _startMousePx;
    private Vector2 _lastMousePx;
    private float _accumAngleRad;

    // Gizmo drag state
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

    public bool TryComputePartWorldObbAndGizmo(
        IVideoItem? item,
        string? partKey,
        ViewportSceneSnapshot? snapshot,
        ViewportManipulator objManip,
        ViewportCamera camera,
        GizmoSpace space,
        out Matrix4x4 partWorld,
        out Vector3 localMin,
        out Vector3 localMax,
        out TransformGizmoState gizmo)
    {
        partWorld = Matrix4x4.Identity;
        localMin = new Vector3(-0.5f);
        localMax = new Vector3(0.5f);
        gizmo = default;

        if (item is not ShapeItem si || si.ShapeParameter is not ID3DModelTransformParameter param)
            return false;
        if (string.IsNullOrWhiteSpace(partKey) || snapshot == null)
            return false;

        ViewportItemEntry? entry = null;
        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            if (ReferenceEquals(snapshot.Items[i].Item, item))
            {
                entry = snapshot.Items[i];
                break;
            }
        }
        if (entry == null || entry.ModelSpec == null)
            return false;

        var desc = objManip.GetEffectiveDrawDescription(entry);
        var sp = entry.ModelSpec;
        var dummy = new ObjModelData
        {
            VertexBuffer = null!,
            IndexBuffer = null!,
            Parts = Array.Empty<ObjPartRenderInfo>(),
            BoundsMin = sp.BoundsMin,
            BoundsMax = sp.BoundsMax,
            ModelCenter = sp.ModelCenter,
            ModelScale = sp.ModelScale,
            NormalizeSize = sp.NormalizeSize,
            GroundToOrigin = sp.GroundToOrigin,
            UnitScale = sp.UnitScale,
            LocalScale = sp.LocalScale,
            LocalRotationDeg = sp.LocalRotationDeg,
        };
        if (objManip.GetLiveOverride(entry.Item) is { } ov)
        {
            dummy = new ObjModelData
            {
                VertexBuffer = null!,
                IndexBuffer = null!,
                Parts = Array.Empty<ObjPartRenderInfo>(),
                BoundsMin = sp.BoundsMin,
                BoundsMax = sp.BoundsMax,
                ModelCenter = sp.ModelCenter,
                ModelScale = sp.ModelScale,
                NormalizeSize = sp.NormalizeSize,
                GroundToOrigin = sp.GroundToOrigin,
                UnitScale = sp.UnitScale,
                LocalScale = ViewportManipulator.ComputeEffectiveLocalScale(sp, ov),
                LocalRotationDeg = ov.ModelLocalRotDeg ?? sp.LocalRotationDeg,
            };
        }

        Matrix4x4 modelWorld = DepthSortRenderer.BuildObjModelMatrix(
            new RenderItem { DrawDescription = desc, Srv = null, UseBlenderAxis = entry.UsesBlenderAxis, CenterPoint3D = entry.CenterPoint3D },
            dummy);

        localMin = sp.BoundsMin;
        localMax = sp.BoundsMax;
        bool boundsFound = false;
        if (!string.IsNullOrWhiteSpace(param.EmbeddedMeshData) &&
            EditableMesh.TryDeserialize(param.EmbeddedMeshData, out var em) &&
            em != null)
        {
            int pIdx = em.FindPartIndex(partKey);
            if (pIdx >= 0)
            {
                Vector3 pMin = new(float.MaxValue);
                Vector3 pMax = new(float.MinValue);
                for (int fi = 0; fi < em.Faces.Count; fi++)
                {
                    var f = em.Faces[fi];
                    if (f.PartIndex != pIdx) continue;
                    for (int k = 0; k < f.VertexIndices.Count; k++)
                    {
                        int vi = f.VertexIndices[k];
                        if ((uint)vi >= (uint)em.Vertices.Count) continue;
                        Vector3 v = em.Vertices[vi].Position;
                        pMin = Vector3.Min(pMin, v);
                        pMax = Vector3.Max(pMax, v);
                        boundsFound = true;
                    }
                }
                if (boundsFound)
                {
                    localMin = pMin;
                    localMax = pMax;
                }
            }
        }
        if (!boundsFound &&
            !string.IsNullOrWhiteSpace(param.FilePath) &&
            ModelGpuCache.TryGetParsedModelOnly(param.FilePath, out var parsed) &&
            parsed != null)
        {
            Vector3 pMin = new(float.MaxValue);
            Vector3 pMax = new(float.MinValue);
            for (int pi = 0; pi < parsed.Parts.Count; pi++)
            {
                var p = parsed.Parts[pi];
                string pk = ModelPartVisibilityStore.ResolvePartKey(p.GroupName, p.Name, pi);
                if (!string.Equals(pk, partKey, StringComparison.Ordinal)) continue;
                int start = Math.Max(0, p.IndexOffset);
                int end = Math.Min(parsed.Indices.Length, p.IndexOffset + p.IndexCount);
                for (int k = start; k < end; k++)
                {
                    uint vi = parsed.Indices[k];
                    if (vi >= (uint)parsed.Vertices.Length) continue;
                    Vector3 v = parsed.Vertices[vi].Position;
                    pMin = Vector3.Min(pMin, v);
                    pMax = Vector3.Max(pMax, v);
                    boundsFound = true;
                }
            }
            if (boundsFound)
            {
                localMin = pMin;
                localMax = pMax;
            }
        }

        if (Vector3.DistanceSquared(localMax, localMin) < 1e-6f)
        {
            localMin = new Vector3(-0.5f);
            localMax = new Vector3(0.5f);
        }

        ModelPartVisibilityStore.TryDeserialize(param.PartVisibilityData, out var store);
        var tf = store.GetTransform(partKey);
        Vector3 pivotLocal = 0.5f * (localMin + localMax);
        Matrix4x4 partLocalMat = tf.IsIdentity ? Matrix4x4.Identity : ModelPartVisibilityStore.ComputePartLocalMatrix(in tf, in pivotLocal);
        partWorld = partLocalMat * modelWorld;

        Vector3 origin = Vector3.Transform(pivotLocal, partWorld);
        Matrix4x4 orientation = UseBlenderAxis ? BlenderAxisMath.BlenderWorldBasis : Matrix4x4.Identity;
        if (space == GizmoSpace.Local)
        {
            Vector3 baseX = Vector3.UnitX;
            Vector3 baseY = UseBlenderAxis ? -Vector3.UnitZ : Vector3.UnitY;
            Vector3 baseZ = UseBlenderAxis ? Vector3.UnitY : Vector3.UnitZ;
            Vector3 axX = SafeNorm(Vector3.TransformNormal(baseX, partWorld), baseX);
            Vector3 axY = SafeNorm(Vector3.TransformNormal(baseY, partWorld), baseY);
            Vector3 axZ = SafeNorm(Vector3.TransformNormal(baseZ, partWorld), baseZ);
            orientation = new Matrix4x4(
                axX.X, axX.Y, axX.Z, 0f,
                axY.X, axY.Y, axY.Z, 0f,
                axZ.X, axZ.Y, axZ.Z, 0f,
                0f, 0f, 0f, 1f);
        }

        gizmo = TransformGizmoState.Create(origin, in orientation, camera);
        return true;
    }

    public bool TryBeginGizmoDrag(
        GizmoHandle handle,
        Vector2 mousePx,
        IVideoItem item,
        string partKey,
        ViewportSceneSnapshot snapshot,
        ViewportManipulator objManip,
        ViewportCamera camera,
        float vw,
        float vh,
        in TransformGizmoState gizmo)
    {
        if (handle == GizmoHandle.None) return false;
        if (item is not ShapeItem si || si.ShapeParameter is not ID3DModelTransformParameter param)
            return false;
        if (!TryComputePartWorldObbAndGizmo(item, partKey, snapshot, objManip, camera, GizmoSpace.World, out var partWorld, out var lMin, out var lMax, out _))
            return false;

        _activeItem = item;
        _activePartKey = partKey;
        _activeParam = param;
        _beforeVisibilityData = param.PartVisibilityData ?? string.Empty;
        ModelPartVisibilityStore.TryDeserialize(_beforeVisibilityData, out var store);
        _startTransform = store.GetTransform(partKey);
        _pivotLocal = 0.5f * (lMin + lMax);
        Matrix4x4 invPartLocal = _startTransform.IsIdentity
            ? Matrix4x4.Identity
            : (Matrix4x4.Invert(ModelPartVisibilityStore.ComputePartLocalMatrix(in _startTransform, in _pivotLocal), out var ip) ? ip : Matrix4x4.Identity);
        _startModelWorld = invPartLocal * partWorld;
        _dragGizmo = gizmo;
        ActiveHandle = handle;

        var ray = camera.ScreenToRay(mousePx.X, mousePx.Y, vw, vh);
        camera.GetCameraAxes(out var camRight, out var camUp, out var camFwd);

        _dragPlanePoint = gizmo.Origin;
        _dragAxis = gizmo.GetAxisVector(handle);
        _dragPlaneNormal = handle switch
        {
            GizmoHandle.PlaneXY or GizmoHandle.PlaneYZ or GizmoHandle.PlaneZX => gizmo.GetPlaneNormal(handle),
            GizmoHandle.RotateX or GizmoHandle.RotateY or GizmoHandle.RotateZ => _dragAxis,
            _ => camFwd
        };

        if (handle is GizmoHandle.MoveX or GizmoHandle.MoveY or GizmoHandle.MoveZ)
        {
            _dragAxisStartParam = ray.ClosestParameterOnAxis(gizmo.Origin, _dragAxis) ?? 0f;
        }
        else if (handle is GizmoHandle.RotateX or GizmoHandle.RotateY or GizmoHandle.RotateZ)
        {
            Vector3 perp = MathF.Abs(Vector3.Dot(_dragAxis, camUp)) < 0.9f ? camUp : camRight;
            _dragTurnRight = SafeNorm(Vector3.Cross(perp, _dragAxis), Vector3.UnitX);
            _dragTurnUp = SafeNorm(Vector3.Cross(_dragAxis, _dragTurnRight), Vector3.UnitY);
            if (ray.IntersectPlaneUnbounded(_dragPlanePoint, _dragPlaneNormal) is { } hit)
            {
                Vector3 v = hit - gizmo.Origin;
                _dragStartAngle = MathF.Atan2(Vector3.Dot(v, _dragTurnUp), Vector3.Dot(v, _dragTurnRight));
            }
            else
            {
                _dragStartAngle = 0f;
            }
        }
        else
        {
            _dragHitStart = ray.IntersectPlaneUnbounded(_dragPlanePoint, _dragPlaneNormal) ?? gizmo.Origin;
            _dragScaleStartDist = MathF.Max(1f, Vector3.Distance(_dragHitStart, gizmo.Origin));
            if (handle == GizmoHandle.ScaleUniform)
            {
                Vector2 cPx = camera.WorldToScreen(gizmo.Origin, vw, vh) ?? mousePx;
                _dragScaleStartDist = MathF.Max(1f, (mousePx - cPx).Length());
            }
        }

        return true;
    }

    public void UpdateGizmoDrag(Vector2 mousePx, ViewportCamera camera, float vw, float vh, ModifierKeys mods)
    {
        if (!IsGizmoDragging || _activeParam == null || string.IsNullOrEmpty(_activePartKey))
            return;

        var ray = camera.ScreenToRay(mousePx.X, mousePx.Y, vw, vh);
        var next = _startTransform;
        bool fine = (mods & ModifierKeys.Shift) != 0;
        float speed = fine ? 0.25f : 1.0f;
        Matrix4x4 invModel = Matrix4x4.Invert(_startModelWorld, out var im) ? im : Matrix4x4.Identity;

        switch (ActiveHandle)
        {
            case GizmoHandle.MoveX:
            case GizmoHandle.MoveY:
            case GizmoHandle.MoveZ:
            {
                if (ray.ClosestParameterOnAxis(_dragGizmo.Origin, _dragAxis) is { } cur)
                {
                    Vector3 deltaW = _dragAxis * ((cur - _dragAxisStartParam) * speed);
                    next.Position = _startTransform.Position + Vector3.TransformNormal(deltaW, invModel);
                }
                break;
            }
            case GizmoHandle.PlaneXY:
            case GizmoHandle.PlaneYZ:
            case GizmoHandle.PlaneZX:
            case GizmoHandle.MoveFree:
            {
                if (ray.IntersectPlaneUnbounded(_dragPlanePoint, _dragPlaneNormal) is { } hit)
                {
                    Vector3 deltaL = Vector3.TransformNormal((hit - _dragHitStart) * speed, invModel);
                    next.Position = _startTransform.Position + deltaL;
                }
                break;
            }
            case GizmoHandle.RotateX:
            case GizmoHandle.RotateY:
            case GizmoHandle.RotateZ:
            {
                if (ray.IntersectPlaneUnbounded(_dragPlanePoint, _dragPlaneNormal) is { } hit)
                {
                    Vector3 v = hit - _dragGizmo.Origin;
                    float curAng = MathF.Atan2(Vector3.Dot(v, _dragTurnUp), Vector3.Dot(v, _dragTurnRight));
                    float deltaDeg = (curAng - _dragStartAngle) * (180f / MathF.PI) * speed;
                    if (ActiveHandle == GizmoHandle.RotateX) next.RotationDeg.X += deltaDeg;
                    else if (ActiveHandle == GizmoHandle.RotateY)
                    {
                        if (UseBlenderAxis) next.RotationDeg.Z -= deltaDeg;
                        else next.RotationDeg.Y += deltaDeg;
                    }
                    else
                    {
                        if (UseBlenderAxis) next.RotationDeg.Y += deltaDeg;
                        else next.RotationDeg.Z += deltaDeg;
                    }
                }
                break;
            }
            case GizmoHandle.ScaleX:
            case GizmoHandle.ScaleY:
            case GizmoHandle.ScaleZ:
            {
                if (ray.IntersectPlaneUnbounded(_dragPlanePoint, _dragPlaneNormal) is { } hit)
                {
                    float cur = MathF.Max(0.05f, Vector3.Distance(hit, _dragGizmo.Origin));
                    float factor = Math.Clamp(1f + ((cur / _dragScaleStartDist) - 1f) * speed, 0.01f, 50f);
                    if (ActiveHandle == GizmoHandle.ScaleX) next.Scale.X = _startTransform.Scale.X * factor;
                    else if (ActiveHandle == GizmoHandle.ScaleY)
                    {
                        if (UseBlenderAxis) next.Scale.Z = _startTransform.Scale.Z * factor;
                        else next.Scale.Y = _startTransform.Scale.Y * factor;
                    }
                    else
                    {
                        if (UseBlenderAxis) next.Scale.Y = _startTransform.Scale.Y * factor;
                        else next.Scale.Z = _startTransform.Scale.Z * factor;
                    }
                }
                break;
            }
            case GizmoHandle.ScaleUniform:
            {
                Vector2 cPx = camera.WorldToScreen(_dragGizmo.Origin, vw, vh) ?? mousePx;
                float cur = MathF.Max(1f, (mousePx - cPx).Length());
                float factor = Math.Clamp(1f + ((cur / _dragScaleStartDist) - 1f) * speed, 0.01f, 50f);
                next.Scale = _startTransform.Scale * factor;
                break;
            }
        }

        WriteLiveTransform(in next);
    }

    public bool EndGizmoDrag(out ID3DModelTransformParameter? param, out string beforeData, out string afterData)
    {
        param = _activeParam;
        beforeData = _beforeVisibilityData;
        afterData = _activeParam?.PartVisibilityData ?? string.Empty;
        bool wasActive = IsGizmoDragging;
        ActiveHandle = GizmoHandle.None;
        _activeItem = null;
        _activePartKey = null;
        _activeParam = null;
        return wasActive && param != null && !string.Equals(beforeData, afterData, StringComparison.Ordinal);
    }

    public void CancelGizmoDrag()
    {
        if (IsGizmoDragging && _activeParam != null)
            _activeParam.PartVisibilityData = _beforeVisibilityData;
        ActiveHandle = GizmoHandle.None;
        _activeItem = null;
        _activePartKey = null;
        _activeParam = null;
    }

    public bool TryBeginModal(
        ObjectModalOpKind op,
        Vector2 mousePx,
        IVideoItem item,
        string partKey,
        ViewportSceneSnapshot snapshot,
        ViewportManipulator objManip,
        ViewportCamera camera,
        GizmoSpace space)
    {
        if (op == ObjectModalOpKind.None) return false;
        if (item is not ShapeItem si || si.ShapeParameter is not ID3DModelTransformParameter param)
            return false;
        if (!TryComputePartWorldObbAndGizmo(item, partKey, snapshot, objManip, camera, space, out var partWorld, out var lMin, out var lMax, out var gizmo))
            return false;

        if (IsModalActive)
            RestoreBeforeTransform();

        _activeItem = item;
        _activePartKey = partKey;
        _activeParam = param;
        _beforeVisibilityData = param.PartVisibilityData ?? string.Empty;
        ModelPartVisibilityStore.TryDeserialize(_beforeVisibilityData, out var store);
        _startTransform = store.GetTransform(partKey);
        _pivotLocal = 0.5f * (lMin + lMax);
        Matrix4x4 invPartLocal = _startTransform.IsIdentity
            ? Matrix4x4.Identity
            : (Matrix4x4.Invert(ModelPartVisibilityStore.ComputePartLocalMatrix(in _startTransform, in _pivotLocal), out var ip) ? ip : Matrix4x4.Identity);
        _startModelWorld = invPartLocal * partWorld;
        ActiveModalOp = op;
        AxisConstraint = AxisConstraintMode.None;
        ConstraintSpace = AxisConstraintSpace.World;
        ModalPivotWorld = gizmo.Origin;
        ModalConstraintBasis = UseBlenderAxis ? BlenderAxisMath.BlenderWorldBasis : Matrix4x4.Identity;
        _startMousePx = mousePx;
        _lastMousePx = mousePx;
        _accumAngleRad = 0f;
        NumericBuffer = string.Empty;
        return true;
    }

    public void ToggleAxisConstraint(AxisConstraintMode axis, bool excludePlane)
    {
        if (!IsModalActive) return;
        AxisConstraintMode target = excludePlane ? axis switch
        {
            AxisConstraintMode.X => AxisConstraintMode.ExcludeX,
            AxisConstraintMode.Y => AxisConstraintMode.ExcludeY,
            _ => AxisConstraintMode.ExcludeZ
        } : axis;

        if (AxisConstraint == target)
        {
            if (ConstraintSpace == AxisConstraintSpace.World)
            {
                ConstraintSpace = AxisConstraintSpace.Local;
                ModalConstraintBasis = UseBlenderAxis
                    ? (BlenderAxisMath.BlenderLocalToModelLocal * _startModelWorld)
                    : _startModelWorld;
            }
            else
            {
                AxisConstraint = AxisConstraintMode.None;
                ConstraintSpace = AxisConstraintSpace.World;
                ModalConstraintBasis = UseBlenderAxis ? BlenderAxisMath.BlenderWorldBasis : Matrix4x4.Identity;
            }
        }
        else
        {
            AxisConstraint = target;
            ConstraintSpace = AxisConstraintSpace.World;
            ModalConstraintBasis = UseBlenderAxis ? BlenderAxisMath.BlenderWorldBasis : Matrix4x4.Identity;
        }
    }

    public bool TryHandleNumericKey(Key key)
    {
        if (!IsModalActive) return false;
        if (key == Key.Back)
        {
            if (NumericBuffer.Length > 0)
                NumericBuffer = NumericBuffer[..^1];
            return true;
        }
        if (key is Key.Subtract or Key.OemMinus)
        {
            NumericBuffer = NumericBuffer.StartsWith('-') ? NumericBuffer[1..] : ("-" + NumericBuffer);
            return true;
        }
        if (key is Key.Decimal or Key.OemPeriod)
        {
            if (!NumericBuffer.Contains('.'))
                NumericBuffer += NumericBuffer.Length == 0 ? "0." : ".";
            return true;
        }
        char digit = key switch
        {
            >= Key.D0 and <= Key.D9 => (char)('0' + (key - Key.D0)),
            >= Key.NumPad0 and <= Key.NumPad9 => (char)('0' + (key - Key.NumPad0)),
            _ => '\0'
        };
        if (digit != '\0')
        {
            NumericBuffer += digit;
            return true;
        }
        return false;
    }

    public void UpdateModal(Vector2 mousePx, ViewportCamera camera, float vw, float vh, ModifierKeys mods)
    {
        if (!IsModalActive) return;
        Vector2 centerPx = camera.WorldToScreen(ModalPivotWorld, vw, vh) ?? _startMousePx;
        Vector2 prevV = _lastMousePx - centerPx;
        Vector2 curV = mousePx - centerPx;
        if (prevV.LengthSquared() > 4f && curV.LengthSquared() > 4f)
        {
            float a0 = MathF.Atan2(prevV.Y, prevV.X);
            float a1 = MathF.Atan2(curV.Y, curV.X);
            float da = a1 - a0;
            while (da > MathF.PI) da -= MathF.PI * 2f;
            while (da < -MathF.PI) da += MathF.PI * 2f;
            _accumAngleRad += da;
        }
        _lastMousePx = mousePx;
        ReapplyModal(camera, vw, vh, mods);
    }

    public void ReapplyModal(ViewportCamera camera, float vw, float vh, ModifierKeys mods)
    {
        if (!IsModalActive || _activeParam == null || string.IsNullOrEmpty(_activePartKey))
            return;

        bool fine = (mods & ModifierKeys.Shift) != 0;
        bool hasNum = double.TryParse(NumericBuffer, NumberStyles.Float, CultureInfo.InvariantCulture, out double numVal);
        var next = _startTransform;
        camera.GetCameraAxes(out var camRight, out var camUp, out _);
        Matrix4x4 invModel = Matrix4x4.Invert(_startModelWorld, out var im) ? im : Matrix4x4.Identity;

        if (ActiveModalOp == ObjectModalOpKind.Grab)
        {
            Vector3 deltaW;
            if (hasNum)
            {
                Vector3 axis = AxisConstraint switch
                {
                    AxisConstraintMode.X => AxisVec(Vector3.UnitX),
                    AxisConstraintMode.Y => AxisVec(Vector3.UnitY),
                    AxisConstraintMode.Z => AxisVec(Vector3.UnitZ),
                    _ => camRight
                };
                deltaW = axis * (float)numVal;
            }
            else
            {
                float dist = camera.IsOrthographic
                    ? camera.Distance * camera.OrthoScale
                    : MathF.Max(10f, Vector3.Distance(ModalPivotWorld, camera.CameraPosition));
                float scale = (dist * 1.1f / MathF.Max(100f, vh)) * (fine ? 0.15f : 1f);
                Vector2 dp = _lastMousePx - _startMousePx;
                deltaW = camRight * (dp.X * scale) - camUp * (dp.Y * scale);
                deltaW = ApplyTranslationConstraint(deltaW);
            }
            next.Position = _startTransform.Position + Vector3.TransformNormal(deltaW, invModel);
        }
        else if (ActiveModalOp == ObjectModalOpKind.Rotate)
        {
            float deg = hasNum ? (float)numVal : (_accumAngleRad * (180f / MathF.PI) * (fine ? 0.2f : 1f));
            if (AxisConstraint == AxisConstraintMode.X) next.RotationDeg.X += deg;
            else if (AxisConstraint == AxisConstraintMode.Y)
            {
                if (UseBlenderAxis) next.RotationDeg.Z -= deg;
                else next.RotationDeg.Y += deg;
            }
            else if (AxisConstraint == AxisConstraintMode.Z)
            {
                if (UseBlenderAxis) next.RotationDeg.Y += deg;
                else next.RotationDeg.Z += deg;
            }
            else
            {
                if (UseBlenderAxis) next.RotationDeg.Y += deg;
                else next.RotationDeg.Z += deg;
            }
        }
        else if (ActiveModalOp == ObjectModalOpKind.Scale)
        {
            float factor;
            if (hasNum)
            {
                factor = Math.Clamp((float)numVal, 0.01f, 100f);
            }
            else
            {
                Vector2 cPx = camera.WorldToScreen(ModalPivotWorld, vw, vh) ?? _startMousePx;
                float startD = MathF.Max(12f, (_startMousePx - cPx).Length());
                float curD = MathF.Max(1f, (_lastMousePx - cPx).Length());
                factor = Math.Clamp(1f + ((curD / startD) - 1f) * (fine ? 0.25f : 1f), 0.01f, 50f);
            }
            if (AxisConstraint == AxisConstraintMode.X) next.Scale.X = _startTransform.Scale.X * factor;
            else if (AxisConstraint == AxisConstraintMode.Y)
            {
                if (UseBlenderAxis) next.Scale.Z = _startTransform.Scale.Z * factor;
                else next.Scale.Y = _startTransform.Scale.Y * factor;
            }
            else if (AxisConstraint == AxisConstraintMode.Z)
            {
                if (UseBlenderAxis) next.Scale.Y = _startTransform.Scale.Y * factor;
                else next.Scale.Z = _startTransform.Scale.Z * factor;
            }
            else if (AxisConstraint == AxisConstraintMode.ExcludeX)
            {
                next.Scale.Y = _startTransform.Scale.Y * factor;
                next.Scale.Z = _startTransform.Scale.Z * factor;
            }
            else if (AxisConstraint == AxisConstraintMode.ExcludeY)
            {
                next.Scale.X = _startTransform.Scale.X * factor;
                if (UseBlenderAxis) next.Scale.Y = _startTransform.Scale.Y * factor;
                else next.Scale.Z = _startTransform.Scale.Z * factor;
            }
            else if (AxisConstraint == AxisConstraintMode.ExcludeZ)
            {
                next.Scale.X = _startTransform.Scale.X * factor;
                if (UseBlenderAxis) next.Scale.Z = _startTransform.Scale.Z * factor;
                else next.Scale.Y = _startTransform.Scale.Y * factor;
            }
            else next.Scale = _startTransform.Scale * factor;
        }

        WriteLiveTransform(in next);
    }

    public bool ConfirmModal(out ID3DModelTransformParameter? param, out string beforeData, out string afterData)
    {
        param = _activeParam;
        beforeData = _beforeVisibilityData;
        afterData = _activeParam?.PartVisibilityData ?? string.Empty;
        bool wasActive = IsModalActive;
        ResetModalState();
        return wasActive && param != null && !string.Equals(beforeData, afterData, StringComparison.Ordinal);
    }

    public void CancelModal()
    {
        if (IsModalActive)
            RestoreBeforeTransform();
        ResetModalState();
    }

    public static bool ResetPartTransform(
        ID3DModelTransformParameter param,
        string partKey,
        bool resetPos,
        bool resetRot,
        bool resetScale,
        out string beforeData,
        out string afterData)
    {
        beforeData = param.PartVisibilityData ?? string.Empty;
        ModelPartVisibilityStore.TryDeserialize(beforeData, out var store);
        var tf = store.GetTransform(partKey);
        if (resetPos) tf.Position = Vector3.Zero;
        if (resetRot) tf.RotationDeg = Vector3.Zero;
        if (resetScale) tf.Scale = Vector3.One;
        store.SetTransform(partKey, in tf);
        afterData = store.Serialize();
        param.PartVisibilityData = afterData;
        return !string.Equals(beforeData, afterData, StringComparison.Ordinal);
    }

    public string BuildModalStatusText(string? partDisplayName)
    {
        string opLabel = ActiveModalOp switch
        {
            ObjectModalOpKind.Grab => "パーツ移動 (G)",
            ObjectModalOpKind.Rotate => "パーツ回転 (R)",
            ObjectModalOpKind.Scale => "パーツ拡大縮小 (S)",
            _ => "パーツ操作"
        };
        string axisLabel = AxisConstraint switch
        {
            AxisConstraintMode.X => ConstraintSpace == AxisConstraintSpace.Local ? " [X(ローカル)]" : " [X]",
            AxisConstraintMode.Y => ConstraintSpace == AxisConstraintSpace.Local ? " [Y(ローカル)]" : " [Y]",
            AxisConstraintMode.Z => ConstraintSpace == AxisConstraintSpace.Local ? " [Z(ローカル)]" : " [Z]",
            AxisConstraintMode.ExcludeX => " [Y・Z面]",
            AxisConstraintMode.ExcludeY => " [X・Z面]",
            AxisConstraintMode.ExcludeZ => " [X・Y面]",
            _ => string.Empty
        };
        string num = string.IsNullOrEmpty(NumericBuffer) ? string.Empty : $" 値:{NumericBuffer}";
        return $"[{opLabel}: {partDisplayName}]{axisLabel}{num} | X/Y/Z: 軸固定 | Shift+軸: 平面固定 | LMB/Enter: 確定 / RMB/Esc: 戻す";
    }

    private void WriteLiveTransform(in PartTransformData tf)
    {
        if (_activeParam == null || string.IsNullOrEmpty(_activePartKey)) return;
        ModelPartVisibilityStore.TryDeserialize(_beforeVisibilityData, out var store);
        store.SetTransform(_activePartKey, in tf);
        _activeParam.PartVisibilityData = store.Serialize();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
    }

    private void RestoreBeforeTransform()
    {
        if (_activeParam != null)
            _activeParam.PartVisibilityData = _beforeVisibilityData;
        DepthSortVideoPlayerPatch.SetTimelineChanged();
    }

    private void ResetModalState()
    {
        ActiveModalOp = ObjectModalOpKind.None;
        AxisConstraint = AxisConstraintMode.None;
        ConstraintSpace = AxisConstraintSpace.World;
        NumericBuffer = string.Empty;
        _activeItem = null;
        _activePartKey = null;
        _activeParam = null;
    }

    private Vector3 AxisVec(Vector3 localOrWorldAxis)
        => ConstraintSpace == AxisConstraintSpace.Local
            ? SafeNorm(Vector3.TransformNormal(localOrWorldAxis, _startModelWorld), localOrWorldAxis)
            : localOrWorldAxis;

    private Vector3 ApplyTranslationConstraint(Vector3 delta)
    {
        return AxisConstraint switch
        {
            AxisConstraintMode.X => Project(delta, AxisVec(Vector3.UnitX)),
            AxisConstraintMode.Y => Project(delta, AxisVec(Vector3.UnitY)),
            AxisConstraintMode.Z => Project(delta, AxisVec(Vector3.UnitZ)),
            AxisConstraintMode.ExcludeX => delta - Project(delta, AxisVec(Vector3.UnitX)),
            AxisConstraintMode.ExcludeY => delta - Project(delta, AxisVec(Vector3.UnitY)),
            AxisConstraintMode.ExcludeZ => delta - Project(delta, AxisVec(Vector3.UnitZ)),
            _ => delta
        };
    }

    private static Vector3 Project(Vector3 v, Vector3 unitAxis) => unitAxis * Vector3.Dot(v, unitAxis);

    private static Vector3 SafeNorm(Vector3 v, Vector3 fallback)
    {
        float lenSq = v.LengthSquared();
        return lenSq > 1e-10f ? v / MathF.Sqrt(lenSq) : fallback;
    }
}
