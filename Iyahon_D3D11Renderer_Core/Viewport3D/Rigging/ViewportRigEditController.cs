using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Windows.Input;
using Iyahon_D3D11Renderer_Core.Model3D;
using Iyahon_D3D11Renderer_Core.Model3D.Rigging;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Viewport3D.Rigging;

internal enum RigEditSubMode
{
    BoneEdit = 0,
    WeightPaint = 1,
    TwoBoneIk = 2,
}

internal enum RigJointPart
{
    None = 0,
    Head = 1,
    Tail = 2,
    Body = 3,
}

/// <summary>
/// Manages interactive bone rest-pose editing (Head/Tail/Body G + X/Y/Z),
/// 3D raycast weight painting with X-mirroring &amp; GPU heatmap state,
/// and 2-bone IK target selection overlays.
/// </summary>
internal sealed class ViewportRigEditController
{
    private const float JointPickRadiusPx = 15f;
    private const float BodyPickRadiusPx = 12f;

    private static readonly Vector4 ColHeadNormal = new(0.22f, 0.88f, 0.98f, 0.95f);
    private static readonly Vector4 ColTailNormal = new(0.98f, 0.82f, 0.22f, 0.95f);
    private static readonly Vector4 ColJointSelected = new(1.00f, 0.38f, 0.14f, 1.00f);
    private static readonly Vector4 ColBrushRing = new(1.00f, 0.96f, 0.80f, 0.92f);

    public bool UseBlenderAxis { get; set; }
    public RigEditSubMode SubMode { get; set; } = RigEditSubMode.BoneEdit;
    public bool ShowWeightHeatmap { get; set; } = true;
    public bool MajorBonesOnly { get; set; } = true;
    public WeightBrushMode BrushMode { get; set; } = WeightBrushMode.Add;
    public float BrushRadiusPx { get; set; } = 55f;
    public float BrushStrength { get; set; } = 0.5f;
    public float BrushTargetWeight { get; set; } = 1.0f;
    public bool BrushMirrorX { get; set; }

    public string? SelectedBoneName { get; set; }
    public RigJointPart SelectedJointPart { get; set; } = RigJointPart.Head;
    public string? SelectedIkName { get; set; }

    public Vector2 LastCursorPx { get; set; }
    public bool IsCursorInViewport { get; set; }

    // Weight paint stroke state
    public bool IsPainting { get; private set; }
    private VertexSkinData[]? _paintWorkingWeights;
    private int[][]? _paintAdjacency;
    private ModelVertex[]? _paintVertsRef;
    private bool _paintStrokeDirty;

    // Live bone joint modal state (G + X/Y/Z)
    public bool IsBoneModalActive { get; private set; }
    public BoneAxisLock AxisLock { get; private set; } = BoneAxisLock.None;
    private string? _modalBoneName;
    private RigJointPart _modalPart;
    private Vector2 _modalStartMousePx;
    private Vector2 _lastModalMousePx;
    private bool _modalNeedsStartLatch;
    private Vector3 _modalStartHead;
    private Vector3 _modalStartTail;
    private Vector3 _modalPivotWorld;
    private Matrix4x4 _modalModelWorld = Matrix4x4.Identity;
    private string _modalNumericBuffer = string.Empty;
    private float _modalDisplayValue;
    private bool _modalModified;

    // Live override preview during bone rest-pose modal drag
    public string? LiveRestBoneName => IsBoneModalActive ? _modalBoneName : null;
    public Vector3 LiveRestHead { get; private set; }
    public Vector3 LiveRestTail { get; private set; }

    // Cached render state for hit testing & brush raycasts
    public SkeletonData? LastEffectiveSkeleton { get; set; }
    public Matrix4x4 LastModelWorld { get; set; } = Matrix4x4.Identity;
    public ModelVertex[]? LastModelVertices { get; set; }
    public uint[]? LastModelIndices { get; set; }
    public VertexSkinData[]? ActivePaintWeights => _paintWorkingWeights;

    public event Action? StateChanged;
    public event Action<string, Vector3, Vector3>? BoneRestCommitted;
    public event Action<VertexSkinData[]>? WeightsCommitted;

    public bool IsHeatmapActiveNow =>
        SubMode == RigEditSubMode.WeightPaint && ShowWeightHeatmap && !string.IsNullOrEmpty(SelectedBoneName);

    public bool PickBoneJoint(
        Vector2 mousePx,
        ViewportCamera camera,
        float vw,
        float vh,
        out string? boneName,
        out RigJointPart part)
    {
        boneName = null;
        part = RigJointPart.None;
        var skel = LastEffectiveSkeleton;
        if (skel == null || skel.Bones.Length == 0 || vw <= 0f || vh <= 0f)
            return false;

        Matrix4x4 viewProj = camera.GetViewProjectionMatrix(vw / vh);
        Matrix4x4 modelW = LastModelWorld;

        // First check joints (Head / Tail) for precise grabbing
        bool filterMajor = MajorBonesOnly && skel.Bones.Length > 30;
        float bestJointDist = JointPickRadiusPx;
        for (int i = 0; i < skel.Bones.Length; i++)
        {
            var b = skel.Bones[i];
            if (!b.IsVisible) continue;
            if (filterMajor && !skel.IsMajorBone(i)) continue;
            Vector3 hW = Vector3.Transform(b.RestWorldPosition, modelW);
            Vector3 tW = Vector3.Transform(b.RestTailPosition, modelW);

            if (ProjectToScreen(hW, in viewProj, vw, vh, out Vector2 sH))
            {
                float dH = Vector2.Distance(mousePx, sH);
                if (dH < bestJointDist)
                {
                    bestJointDist = dH;
                    boneName = b.Name;
                    part = RigJointPart.Head;
                }
            }
            if (ProjectToScreen(tW, in viewProj, vw, vh, out Vector2 sT))
            {
                float dT = Vector2.Distance(mousePx, sT);
                if (dT < bestJointDist)
                {
                    bestJointDist = dT;
                    boneName = b.Name;
                    part = RigJointPart.Tail;
                }
            }
        }
        if (boneName != null) return true;

        // Fallback: pick bone body segment
        float bestBodyDist = BodyPickRadiusPx;
        for (int i = 0; i < skel.Bones.Length; i++)
        {
            var b = skel.Bones[i];
            if (!b.IsVisible) continue;
            if (filterMajor && !skel.IsMajorBone(i)) continue;
            Vector3 hW = Vector3.Transform(b.RestWorldPosition, modelW);
            Vector3 tW = Vector3.Transform(b.RestTailPosition, modelW);
            if (!ProjectToScreen(hW, in viewProj, vw, vh, out Vector2 sH)) continue;
            if (!ProjectToScreen(tW, in viewProj, vw, vh, out Vector2 sT)) sT = sH;
            float d = DistancePointToSegment(mousePx, sH, sT);
            if (d < bestBodyDist)
            {
                bestBodyDist = d;
                boneName = b.Name;
                part = RigJointPart.Body;
            }
        }
        return boneName != null;
    }

    public bool BeginBoneJointModal(Vector2 startMousePx, RigJointPart? forcePart = null)
    {
        var skel = LastEffectiveSkeleton;
        if (skel == null || string.IsNullOrEmpty(SelectedBoneName)) return false;
        int idx = skel.FindBoneIndex(SelectedBoneName);
        if (idx < 0) return false;

        var b = skel.Bones[idx];
        IsBoneModalActive = true;
        AxisLock = BoneAxisLock.None;
        _modalBoneName = b.Name;
        _modalPart = forcePart ?? (SelectedJointPart == RigJointPart.None ? RigJointPart.Head : SelectedJointPart);
        _modalStartMousePx = startMousePx;
        _lastModalMousePx = startMousePx;
        _modalNeedsStartLatch = startMousePx.X < -2000f || startMousePx.X > 10000f || startMousePx.Y < -2000f || startMousePx.Y > 10000f;
        _modalStartHead = b.RestWorldPosition;
        _modalStartTail = b.RestTailPosition;
        LiveRestHead = _modalStartHead;
        LiveRestTail = _modalStartTail;
        _modalModelWorld = LastModelWorld;
        Vector3 pivotM = _modalPart == RigJointPart.Tail ? _modalStartTail : _modalStartHead;
        _modalPivotWorld = Vector3.Transform(pivotM, _modalModelWorld);
        _modalNumericBuffer = string.Empty;
        _modalDisplayValue = 0f;
        _modalModified = false;
        StateChanged?.Invoke();
        return true;
    }

    public void CycleAxisLock(BoneAxisLock requested)
    {
        if (!IsBoneModalActive) return;
        AxisLock = AxisLock == requested ? BoneAxisLock.None : requested;
    }

    public bool TryHandleNumericKey(Key key)
    {
        if (!IsBoneModalActive) return false;
        if (key == Key.Back)
        {
            if (_modalNumericBuffer.Length > 0)
            {
                _modalNumericBuffer = _modalNumericBuffer[..^1];
                return true;
            }
            return false;
        }
        if (key is Key.OemMinus or Key.Subtract)
        {
            _modalNumericBuffer = _modalNumericBuffer.StartsWith("-", StringComparison.Ordinal)
                ? _modalNumericBuffer[1..]
                : "-" + _modalNumericBuffer;
            return true;
        }
        if (key is Key.OemPeriod or Key.Decimal)
        {
            if (!_modalNumericBuffer.Contains('.'))
                _modalNumericBuffer += (_modalNumericBuffer.Length == 0 || _modalNumericBuffer == "-") ? "0." : ".";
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
            _ => '\0',
        };
        if (digit != '\0')
        {
            _modalNumericBuffer += digit;
            return true;
        }
        return false;
    }

    public bool ReapplyBoneJointModal(ViewportCamera camera, bool shiftFine, float viewportHeightPx = 720f)
        => UpdateBoneJointModal(_lastModalMousePx, camera, shiftFine, viewportHeightPx);

    public bool UpdateBoneJointModal(Vector2 mousePx, ViewportCamera camera, bool shiftFine, float viewportHeightPx = 720f)
    {
        if (!IsBoneModalActive || string.IsNullOrEmpty(_modalBoneName)) return false;
        if (_modalNeedsStartLatch)
        {
            _modalStartMousePx = mousePx;
            _modalNeedsStartLatch = false;
        }
        _lastModalMousePx = mousePx;
        float dx = mousePx.X - _modalStartMousePx.X;
        float dy = mousePx.Y - _modalStartMousePx.Y;
        float fine = shiftFine ? 0.2f : 1.0f;

        camera.GetCameraAxes(out var camRight, out var camUp, out var camFwd);
        bool hasNum = !string.IsNullOrEmpty(_modalNumericBuffer) &&
                      float.TryParse(_modalNumericBuffer, NumberStyles.Float, CultureInfo.InvariantCulture, out float numVal) &&
                      float.IsFinite(numVal);

        Vector3 modelDelta;
        if (hasNum)
        {
            float.TryParse(_modalNumericBuffer, NumberStyles.Float, CultureInfo.InvariantCulture, out float val);
            Vector3 axis = AxisLock switch
            {
                BoneAxisLock.X => Vector3.UnitX,
                BoneAxisLock.Y => UseBlenderAxis ? -Vector3.UnitZ : Vector3.UnitY,
                BoneAxisLock.Z => UseBlenderAxis ? Vector3.UnitY : Vector3.UnitZ,
                _ => Vector3.UnitX,
            };
            modelDelta = axis * val;
            _modalDisplayValue = val;
        }
        else
        {
            float depthW = MathF.Max(10f, Vector3.Dot(_modalPivotWorld - camera.CameraPosition, camFwd));
            float worldH = camera.IsOrthographic
                ? MathF.Max(10f, camera.Distance * camera.OrthoScale)
                : 2f * depthW * MathF.Tan((camera.FovDegrees * MathF.PI / 180f) * 0.5f);
            float unitsPerPx = worldH / MathF.Max(1f, viewportHeightPx);
            float distScale = unitsPerPx * fine;
            Vector3 worldMove = AxisLock switch
            {
                BoneAxisLock.X => Vector3.UnitX * (dx * distScale),
                BoneAxisLock.Y => UseBlenderAxis
                    ? (-Vector3.UnitZ * (dx * distScale))
                    : (Vector3.UnitY * (-dy * distScale)),
                BoneAxisLock.Z => UseBlenderAxis
                    ? (-Vector3.UnitY * (-dy * distScale))
                    : (Vector3.UnitZ * (dx * distScale)),
                _ => (camRight * dx - camUp * dy) * distScale,
            };

            modelDelta = worldMove;
            if (MathF.Abs(_modalModelWorld.GetDeterminant()) > 1e-12f && Matrix4x4.Invert(_modalModelWorld, out var invModel))
                modelDelta = Vector3.TransformNormal(worldMove, invModel);
            if (!float.IsFinite(modelDelta.X) || !float.IsFinite(modelDelta.Y) || !float.IsFinite(modelDelta.Z))
                modelDelta = Vector3.Zero;
            _modalDisplayValue = modelDelta.Length();
        }

        if (_modalPart == RigJointPart.Head)
        {
            LiveRestHead = _modalStartHead + modelDelta;
            LiveRestTail = _modalStartTail;
        }
        else if (_modalPart == RigJointPart.Tail)
        {
            LiveRestHead = _modalStartHead;
            LiveRestTail = _modalStartTail + modelDelta;
        }
        else
        {
            LiveRestHead = _modalStartHead + modelDelta;
            LiveRestTail = _modalStartTail + modelDelta;
        }
        _modalModified = true;
        return true;
    }

    public bool CommitBoneJointModal()
    {
        if (!IsBoneModalActive || string.IsNullOrEmpty(_modalBoneName)) return false;
        string name = _modalBoneName;
        Vector3 h = LiveRestHead;
        Vector3 t = LiveRestTail;
        bool mod = _modalModified;

        IsBoneModalActive = false;
        AxisLock = BoneAxisLock.None;
        _modalBoneName = null;
        _modalModified = false;
        _modalNumericBuffer = string.Empty;

        if (mod)
            BoneRestCommitted?.Invoke(name, h, t);
        StateChanged?.Invoke();
        return mod;
    }

    public void CancelBoneJointModal()
    {
        if (!IsBoneModalActive) return;
        IsBoneModalActive = false;
        AxisLock = BoneAxisLock.None;
        _modalBoneName = null;
        _modalModified = false;
        _modalNumericBuffer = string.Empty;
        StateChanged?.Invoke();
    }

    public string BuildModalStatusText()
    {
        if (!IsBoneModalActive) return string.Empty;
        string partLabel = _modalPart switch
        {
            RigJointPart.Head => "Head",
            RigJointPart.Tail => "Tail",
            _ => "全体",
        };
        string axisLabel = AxisLock switch
        {
            BoneAxisLock.X => " [X軸]",
            BoneAxisLock.Y => " [Y軸]",
            BoneAxisLock.Z => " [Z軸]",
            _ => " [自由]",
        };
        string val = !string.IsNullOrEmpty(_modalNumericBuffer)
            ? $" 入力:{_modalNumericBuffer}"
            : $" {_modalDisplayValue:F2}";
        return $"[骨格編集 (G)] {_modalBoneName} ({partLabel}){axisLabel}{val} | X/Y/Z: 軸固定  Shift: 微調整  左クリック/Enter: 確定  右クリック/Esc: 取消";
    }

    public void BeginPaintStroke(ModelVertex[]? modelVerts, uint[]? indices, SkeletonData? skel)
    {
        if (modelVerts == null || modelVerts.Length == 0 || skel == null || string.IsNullOrEmpty(SelectedBoneName))
            return;

        int vCount = modelVerts.Length;
        _paintWorkingWeights = new VertexSkinData[vCount];
        if (skel.VertexWeights != null && skel.VertexWeights.Length == vCount)
            Array.Copy(skel.VertexWeights, _paintWorkingWeights, vCount);

        if (!ReferenceEquals(_paintVertsRef, modelVerts) || _paintAdjacency == null || _paintAdjacency.Length != vCount)
        {
            _paintAdjacency = AutoWeightCalculator.BuildAdjacency(modelVerts, indices);
            _paintVertsRef = modelVerts;
        }

        IsPainting = true;
        _paintStrokeDirty = false;
    }

    public bool TryPaintAtScreenPoint(
        Vector2 mousePx,
        ViewportCamera camera,
        float vw,
        float vh,
        ModelVertex[] modelVerts,
        uint[]? indices,
        SkeletonData skel,
        in Matrix4x4 modelWorld)
    {
        if (!IsPainting || _paintWorkingWeights == null || string.IsNullOrEmpty(SelectedBoneName))
            return false;

        int boneIdx = skel.FindBoneIndex(SelectedBoneName);
        if (boneIdx < 0) return false;
        if (!Matrix4x4.Invert(modelWorld, out var invModel)) return false;

        // Build world-space ray from cursor
        Matrix4x4 viewProj = camera.GetViewProjectionMatrix(vw / MathF.Max(1f, vh));
        if (!Matrix4x4.Invert(viewProj, out var invVP)) return false;

        float ndcX = (mousePx.X / MathF.Max(1f, vw)) * 2f - 1f;
        float ndcY = 1f - (mousePx.Y / MathF.Max(1f, vh)) * 2f;

        Vector4 near4 = Vector4.Transform(new Vector4(ndcX, ndcY, 0f, 1f), invVP);
        Vector4 far4 = Vector4.Transform(new Vector4(ndcX, ndcY, 1f, 1f), invVP);
        if (MathF.Abs(near4.W) < 1e-6f || MathF.Abs(far4.W) < 1e-6f) return false;

        Vector3 rayOriginW = new Vector3(near4.X, near4.Y, near4.Z) / near4.W;
        Vector3 rayEndW = new Vector3(far4.X, far4.Y, far4.Z) / far4.W;
        Vector3 rayDirW = Vector3.Normalize(rayEndW - rayOriginW);

        Vector3 rayOriginM = Vector3.Transform(rayOriginW, invModel);
        Vector3 rayDirM = Vector3.Normalize(Vector3.TransformNormal(rayDirW, invModel));

        bool hitFound = false;
        Vector3 hitPosM = Vector3.Zero;
        float bestT = float.MaxValue;

        if (indices != null && indices.Length >= 3)
        {
            for (int t = 0; t + 2 < indices.Length; t += 3)
            {
                int i0 = (int)indices[t];
                int i1 = (int)indices[t + 1];
                int i2 = (int)indices[t + 2];
                if ((uint)i0 >= (uint)modelVerts.Length || (uint)i1 >= (uint)modelVerts.Length || (uint)i2 >= (uint)modelVerts.Length)
                    continue;
                if (RayIntersectsTriangle(rayOriginM, rayDirM, modelVerts[i0].Position, modelVerts[i1].Position, modelVerts[i2].Position, out float distT) &&
                    distT > 0f && distT < bestT)
                {
                    bestT = distT;
                    hitPosM = rayOriginM + rayDirM * distT;
                    hitFound = true;
                }
            }
        }

        if (!hitFound)
        {
            // Fallback: nearest screen-projected vertex inside BrushRadiusPx
            float bestScr = BrushRadiusPx;
            float bestDepth = float.MaxValue;
            for (int i = 0; i < modelVerts.Length; i++)
            {
                Vector3 wp = Vector3.Transform(modelVerts[i].Position, modelWorld);
                if (!ProjectToScreen(wp, in viewProj, vw, vh, out Vector2 sp)) continue;
                float d = Vector2.Distance(mousePx, sp);
                if (d < bestScr)
                {
                    float camDist = Vector3.Distance(camera.CameraPosition, wp);
                    if (camDist < bestDepth)
                    {
                        bestDepth = camDist;
                        bestScr = d;
                        hitPosM = modelVerts[i].Position;
                        hitFound = true;
                    }
                }
            }
        }

        if (!hitFound) return false;

        // Convert screen-space brush radius into model-local radius at hit depth
        Vector3 hitPosW = Vector3.Transform(hitPosM, modelWorld);
        float hitDistW = MathF.Max(1f, Vector3.Distance(camera.CameraPosition, hitPosW));
        float fovRad = MathF.Max(0.1f, camera.FovDegrees * (MathF.PI / 180f));
        float focalPx = (vh * 0.5f) / MathF.Tan(fovRad * 0.5f);
        float worldRadius = BrushRadiusPx * hitDistW / MathF.Max(1f, focalPx);
        float modelScale = MathF.Max(1e-4f, Vector3.TransformNormal(Vector3.UnitX, modelWorld).Length());
        float radiusM = worldRadius / modelScale;

        int mirrorIdx = BrushMirrorX ? AutoWeightCalculator.FindMirrorBoneIndex(skel, boneIdx) : -1;
        bool changed = AutoWeightCalculator.ApplyBrushStroke(
            modelVerts, _paintWorkingWeights, boneIdx, hitPosM, radiusM,
            BrushMode, BrushStrength, BrushTargetWeight, BrushMirrorX, mirrorIdx, _paintAdjacency, skel);

        if (changed)
            _paintStrokeDirty = true;
        return changed;
    }

    public bool EndPaintStroke()
    {
        if (!IsPainting) return false;
        IsPainting = false;
        bool dirty = _paintStrokeDirty;
        var res = _paintWorkingWeights;
        _paintWorkingWeights = null;
        _paintStrokeDirty = false;

        if (dirty && res != null)
            WeightsCommitted?.Invoke(res);
        return dirty;
    }

    public void BuildRigEditOverlays(
        List<Viewport3DRenderer.OverlayVertex> topLines,
        List<Viewport3DRenderer.OverlayVertex> topTris,
        List<Viewport3DRenderer.OverlayVertex> ndcLines,
        int vw,
        int vh,
        in Matrix4x4 modelWorld,
        SkeletonData? skel,
        Matrix4x4[]? posedWorlds)
    {
        if (SubMode == RigEditSubMode.BoneEdit && skel != null)
        {
            bool filterMajor = MajorBonesOnly && skel.Bones.Length > 30;
            for (int i = 0; i < skel.Bones.Length; i++)
            {
                var b = skel.Bones[i];
                if (!b.IsVisible) continue;

                bool isSel = string.Equals(SelectedBoneName, b.Name, StringComparison.Ordinal);
                if (!isSel && filterMajor && !skel.IsMajorBone(i)) continue;

                Vector3 hM = (IsBoneModalActive && string.Equals(_modalBoneName, b.Name, StringComparison.Ordinal))
                    ? LiveRestHead
                    : b.RestWorldPosition;
                Vector3 tM = (IsBoneModalActive && string.Equals(_modalBoneName, b.Name, StringComparison.Ordinal))
                    ? LiveRestTail
                    : b.RestTailPosition;

                Vector3 hW = Vector3.Transform(hM, modelWorld);
                Vector3 tW = Vector3.Transform(tM, modelWorld);
                float len = MathF.Max(8f, Vector3.Distance(hW, tW));

                if (isSel)
                {
                    float r = Math.Clamp(len * 0.12f, 4.5f, 12f);
                    Vector4 hCol = SelectedJointPart is RigJointPart.Head or RigJointPart.Body
                        ? ColJointSelected
                        : ColHeadNormal;
                    Vector4 tCol = SelectedJointPart is RigJointPart.Tail or RigJointPart.Body
                        ? ColJointSelected
                        : ColTailNormal;

                    AddDiamond(topTris, topLines, hW, r, hCol);
                    AddDiamond(topTris, topLines, tW, r * 0.9f, tCol);

                    if (IsBoneModalActive)
                    {
                        var liveCol = new Vector4(1f, 0.55f, 0.12f, 1f);
                        topLines.Add(new Viewport3DRenderer.OverlayVertex { Position = hW, Color = liveCol });
                        topLines.Add(new Viewport3DRenderer.OverlayVertex { Position = tW, Color = liveCol });
                    }
                }
                else
                {
                    float rSmall = Math.Clamp(len * 0.045f, 2.0f, 4.0f);
                    AddDiamond(topTris, topLines, hW, rSmall, new Vector4(0.22f, 0.88f, 0.98f, 0.45f));
                }
            }
        }

        if (SubMode == RigEditSubMode.TwoBoneIk && skel != null && !string.IsNullOrEmpty(SelectedBoneName))
        {
            int tipIdx = skel.FindBoneIndex(SelectedBoneName);
            if (tipIdx >= 0)
            {
                int midIdx = skel.Bones[tipIdx].ParentIndex;
                int rootIdx = (midIdx >= 0 && midIdx < skel.Bones.Length) ? skel.Bones[midIdx].ParentIndex : -1;
                if (midIdx >= 0 && rootIdx >= 0)
                {
                    Vector3 rPos = posedWorlds != null && rootIdx < posedWorlds.Length ? posedWorlds[rootIdx].Translation : skel.Bones[rootIdx].RestWorldPosition;
                    Vector3 mPos = posedWorlds != null && midIdx < posedWorlds.Length ? posedWorlds[midIdx].Translation : skel.Bones[midIdx].RestWorldPosition;
                    Vector3 tPos = posedWorlds != null && tipIdx < posedWorlds.Length ? posedWorlds[tipIdx].Translation : skel.Bones[tipIdx].RestWorldPosition;
                    Vector3 rW = Vector3.Transform(rPos, modelWorld);
                    Vector3 mW = Vector3.Transform(mPos, modelWorld);
                    Vector3 tW = Vector3.Transform(tPos, modelWorld);
                    var chainCol = new Vector4(0.18f, 0.95f, 0.65f, 0.98f);
                    topLines.Add(new Viewport3DRenderer.OverlayVertex { Position = rW, Color = chainCol });
                    topLines.Add(new Viewport3DRenderer.OverlayVertex { Position = mW, Color = chainCol });
                    topLines.Add(new Viewport3DRenderer.OverlayVertex { Position = mW, Color = chainCol });
                    topLines.Add(new Viewport3DRenderer.OverlayVertex { Position = tW, Color = chainCol });
                    AddDiamond(topTris, topLines, rW, 6f, chainCol);
                    AddDiamond(topTris, topLines, mW, 7f, chainCol);
                    AddDiamond(topTris, topLines, tW, 9f, new Vector4(1f, 0.84f, 0.16f, 1f));
                }
            }
        }

        if (SubMode == RigEditSubMode.WeightPaint && IsCursorInViewport && vw > 0 && vh > 0)
        {
            const int segs = 32;
            float rx = (BrushRadiusPx / vw) * 2f;
            float ry = (BrushRadiusPx / vh) * 2f;
            float cx = (LastCursorPx.X / vw) * 2f - 1f;
            float cy = 1f - (LastCursorPx.Y / vh) * 2f;

            for (int s = 0; s < segs; s++)
            {
                float a0 = (s / (float)segs) * MathF.PI * 2f;
                float a1 = ((s + 1) / (float)segs) * MathF.PI * 2f;
                ndcLines.Add(new Viewport3DRenderer.OverlayVertex
                {
                    Position = new Vector3(cx + MathF.Cos(a0) * rx, cy + MathF.Sin(a0) * ry, 0f),
                    Color = ColBrushRing,
                });
                ndcLines.Add(new Viewport3DRenderer.OverlayVertex
                {
                    Position = new Vector3(cx + MathF.Cos(a1) * rx, cy + MathF.Sin(a1) * ry, 0f),
                    Color = ColBrushRing,
                });
            }
        }
    }

    private static void AddDiamond(
        List<Viewport3DRenderer.OverlayVertex> tris,
        List<Viewport3DRenderer.OverlayVertex> lines,
        Vector3 c,
        float r,
        Vector4 col)
    {
        Vector3 px = c + Vector3.UnitX * r;
        Vector3 nx = c - Vector3.UnitX * r;
        Vector3 py = c + Vector3.UnitY * r;
        Vector3 ny = c - Vector3.UnitY * r;
        Vector3 pz = c + Vector3.UnitZ * r;
        Vector3 nz = c - Vector3.UnitZ * r;
        var fill = new Vector4(col.X, col.Y, col.Z, col.W * 0.45f);

        static Viewport3DRenderer.OverlayVertex V(Vector3 p, Vector4 cc) => new() { Position = p, Color = cc };
        void Tri(Vector3 a, Vector3 b, Vector3 d) { tris.Add(V(a, fill)); tris.Add(V(b, fill)); tris.Add(V(d, fill)); }
        Tri(py, px, pz); Tri(py, pz, nx); Tri(py, nx, nz); Tri(py, nz, px);
        Tri(ny, pz, px); Tri(ny, nx, pz); Tri(ny, nz, nx); Tri(ny, px, nz);

        void Edge(Vector3 a, Vector3 b) { lines.Add(V(a, col)); lines.Add(V(b, col)); }
        Edge(py, px); Edge(py, nx); Edge(py, pz); Edge(py, nz);
        Edge(ny, px); Edge(ny, nx); Edge(ny, pz); Edge(ny, nz);
    }

    private static bool RayIntersectsTriangle(
        Vector3 orig, Vector3 dir, Vector3 v0, Vector3 v1, Vector3 v2, out float t)
    {
        t = 0f;
        const float eps = 1e-6f;
        Vector3 e1 = v1 - v0;
        Vector3 e2 = v2 - v0;
        Vector3 h = Vector3.Cross(dir, e2);
        float a = Vector3.Dot(e1, h);
        if (MathF.Abs(a) < eps) return false;

        float f = 1f / a;
        Vector3 s = orig - v0;
        float u = f * Vector3.Dot(s, h);
        if (u < 0f || u > 1f) return false;

        Vector3 q = Vector3.Cross(s, e1);
        float v = f * Vector3.Dot(dir, q);
        if (v < 0f || u + v > 1f) return false;

        t = f * Vector3.Dot(e2, q);
        return t > eps;
    }

    private static bool ProjectToScreen(Vector3 worldPos, in Matrix4x4 viewProj, float w, float h, out Vector2 screenPx)
    {
        Vector4 clip = Vector4.Transform(new Vector4(worldPos, 1f), viewProj);
        if (clip.W <= 1e-4f) { screenPx = default; return false; }
        float invW = 1f / clip.W;
        screenPx = new Vector2((clip.X * invW * 0.5f + 0.5f) * w, (0.5f - clip.Y * invW * 0.5f) * h);
        return true;
    }

    private static float DistancePointToSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq < 1e-5f) return Vector2.Distance(p, a);
        float t = Math.Clamp(Vector2.Dot(p - a, ab) / lenSq, 0f, 1f);
        return Vector2.Distance(p, a + ab * t);
    }
}
