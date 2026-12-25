using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Windows.Input;
using Iyahon_D3D11Renderer_Core.Model3D.Rigging;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Viewport3D.Rigging;

internal enum BoneModalMode
{
    None = 0,
    Rotate = 1,
    Move = 2,
}

internal enum BoneAxisLock
{
    None = 0,
    X = 1,
    Y = 2,
    Z = 3,
}

/// <summary>
/// Manages X-Ray bone skeleton visualization, screen-space picking,
/// live pose preview overrides, and interactive R/G + X/Y/Z modal pose editing.
/// </summary>
internal sealed class ViewportBonePoseController
{
    private const float PickRadiusPx = 14f;

    private static readonly Vector4 ColNormalLine = new(0.55f, 0.78f, 0.98f, 0.80f);
    private static readonly Vector4 ColNormalFill = new(0.32f, 0.62f, 0.95f, 0.28f);
    private static readonly Vector4 ColIkLine = new(0.98f, 0.72f, 0.24f, 0.95f);
    private static readonly Vector4 ColIkFill = new(0.98f, 0.65f, 0.14f, 0.36f);
    private static readonly Vector4 ColKeyedLine = new(0.35f, 0.92f, 0.55f, 0.92f);
    private static readonly Vector4 ColKeyedFill = new(0.22f, 0.80f, 0.45f, 0.34f);
    private static readonly Vector4 ColHoverLine = new(1.00f, 1.00f, 1.00f, 0.98f);
    private static readonly Vector4 ColHoverFill = new(0.92f, 0.96f, 1.00f, 0.42f);
    private static readonly Vector4 ColSelectedLine = new(1.00f, 0.84f, 0.16f, 1.00f);
    private static readonly Vector4 ColSelectedFill = new(1.00f, 0.78f, 0.12f, 0.48f);

    public bool UseBlenderAxis { get; set; }
    public bool ShowBonesOverlay { get; set; } = true;
    public bool MajorBonesOnly { get; set; } = true;
    public bool AutoKeyEnabled { get; set; } = true;

    public string? SelectedBoneName { get; set; }
    public string? HoveredBoneName { get; private set; }

    // Live per-bone overrides shown immediately in viewport before/during commit
    private readonly Dictionary<string, BoneLocalTransform> _liveOverrides = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, BoneLocalTransform> LiveOverrides => _liveOverrides;

    // Modal transform state (R / G + X / Y / Z)
    public BoneModalMode ModalMode { get; private set; } = BoneModalMode.None;
    public BoneAxisLock AxisLock { get; private set; } = BoneAxisLock.None;
    public bool AxisLocalSpace { get; private set; } = true;
    public bool IsModalActive => ModalMode != BoneModalMode.None;

    private string? _modalBoneName;
    private Vector2 _modalStartMousePx;
    private Vector2 _lastModalMousePx;
    private BoneLocalTransform _modalStartLocal;
    private Quaternion _modalBoneWorldRot = Quaternion.Identity;
    private Matrix4x4 _modalParentWorld = Matrix4x4.Identity;
    private Matrix4x4 _modalModelWorld = Matrix4x4.Identity;
    private bool _modalModified;
    private string _modalNumericBuffer = string.Empty;
    private float _modalDisplayValue;

    // Cached last rendered skeleton & world transform for instant picking
    public SkeletonData? LastSkeleton { get; private set; }
    public Matrix4x4[]? LastPosedWorldMatrices { get; private set; }
    public Matrix4x4 LastModelWorldMatrix { get; private set; } = Matrix4x4.Identity;
    public YukkuriMovieMaker.Project.Items.IVideoItem? LastItem { get; private set; }

    public event Action? SelectionChanged;
    public event Action? PosePreviewChanged;
    public event Action<string, BoneLocalTransform>? PoseCommitted;

    public void UpdateLastPoseSnapshot(
        YukkuriMovieMaker.Project.Items.IVideoItem? item,
        SkeletonData? skeleton,
        Matrix4x4[]? posedWorldMats,
        in Matrix4x4 modelWorld)
    {
        LastItem = item;
        LastSkeleton = skeleton;
        LastPosedWorldMatrices = posedWorldMats;
        LastModelWorldMatrix = modelWorld;
    }

    public void SetPreviewOverride(string boneName, BoneLocalTransform transform)
    {
        if (string.IsNullOrEmpty(boneName)) return;
        if (transform.IsIdentity)
            _liveOverrides.Remove(boneName);
        else
            _liveOverrides[boneName] = transform;
        PosePreviewChanged?.Invoke();
    }

    public void ClearPreviewOverride(string boneName)
    {
        if (_liveOverrides.Remove(boneName))
            PosePreviewChanged?.Invoke();
    }

    public void ClearAllPreviewOverrides()
    {
        if (_liveOverrides.Count > 0)
        {
            _liveOverrides.Clear();
            PosePreviewChanged?.Invoke();
        }
    }

    public void ClearHover()
    {
        if (HoveredBoneName != null)
            HoveredBoneName = null;
    }

    public void SelectBone(string? boneName)
    {
        if (!string.Equals(SelectedBoneName, boneName, StringComparison.Ordinal))
        {
            SelectedBoneName = boneName;
            SelectionChanged?.Invoke();
        }
    }

    public bool UpdateHover(Vector2 mousePx, ViewportCamera camera, float width, float height)
    {
        string? hit = TryPickBone(mousePx, camera, width, height);
        if (!string.Equals(HoveredBoneName, hit, StringComparison.Ordinal))
        {
            HoveredBoneName = hit;
            return true;
        }
        return false;
    }

    public string? TryPickBone(Vector2 mousePx, ViewportCamera camera, float width, float height)
    {
        var skel = LastSkeleton;
        var worldMats = LastPosedWorldMatrices;
        if (!ShowBonesOverlay || skel == null || worldMats == null || width <= 0f || height <= 0f)
            return null;

        Matrix4x4 viewProj = camera.GetViewProjectionMatrix(width / height);
        Matrix4x4 modelW = LastModelWorldMatrix;

        float bestDist = PickRadiusPx;
        string? bestName = null;

        // Check 2-bone analytical IK target handles first (slightly larger pick radius)
        if (skel.TwoBoneIks != null && skel.TwoBoneIks.Count > 0)
        {
            float bestIkDist = PickRadiusPx + 5f;
            for (int ci = 0; ci < skel.TwoBoneIks.Count; ci++)
            {
                var c = skel.TwoBoneIks[ci];
                if (!c.Enabled) continue;
                int tipIdx = skel.FindBoneIndex(c.TipBoneName);
                if (tipIdx < 0 || tipIdx >= worldMats.Length) continue;
                Vector3 tipW = Vector3.Transform(worldMats[tipIdx].Translation, modelW);
                if (!ProjectToScreen(tipW, in viewProj, width, height, out Vector2 sTip)) continue;
                float d = Vector2.Distance(mousePx, sTip);
                if (d < bestIkDist)
                {
                    bestIkDist = d;
                    bestName = c.TrackKey;
                }
            }
            if (bestName != null) return bestName;
        }

        int n = Math.Min(skel.Bones.Length, worldMats.Length);
        for (int i = 0; i < n; i++)
        {
            var b = skel.Bones[i];
            if (!b.IsVisible) continue;
            if (MajorBonesOnly && !skel.IsMajorBone(i)) continue;

            ComputeBoneSegmentWorld(b, i, skel, worldMats, in modelW, out Vector3 headW, out Vector3 tailW);
            if (!ProjectToScreen(headW, in viewProj, width, height, out Vector2 sHead)) continue;
            if (!ProjectToScreen(tailW, in viewProj, width, height, out Vector2 sTail)) sTail = sHead;

            float d = DistancePointToSegment(mousePx, sHead, sTail);
            if (d < bestDist)
            {
                bestDist = d;
                bestName = b.Name;
            }
        }
        return bestName;
    }

    private bool _modalIsTwoBoneIk;
    private bool _modalNeedsStartLatch;
    private Vector3 _modalPivotWorld;

    public bool BeginModal(
        BoneModalMode mode,
        Vector2 startMousePx,
        BoneLocalTransform initialLocalPose)
    {
        var skel = LastSkeleton;
        var worldMats = LastPosedWorldMatrices;
        if (skel == null || worldMats == null || string.IsNullOrEmpty(SelectedBoneName))
            return false;

        if (SelectedBoneName.StartsWith(TwoBoneIkConstraint.TrackPrefix, StringComparison.Ordinal))
        {
            var ik = skel.TwoBoneIks?.Find(c => string.Equals(c.TrackKey, SelectedBoneName, StringComparison.Ordinal));
            if (ik == null) return false;
            int tipIdx = skel.FindBoneIndex(ik.TipBoneName);
            if (tipIdx < 0 || tipIdx >= worldMats.Length) return false;

            _modalIsTwoBoneIk = true;
            ModalMode = mode;
            AxisLock = BoneAxisLock.None;
            AxisLocalSpace = false;
            _modalBoneName = ik.TrackKey;
            _modalStartMousePx = startMousePx;
            _lastModalMousePx = startMousePx;
            _modalNeedsStartLatch = startMousePx.X < -2000f || startMousePx.X > 10000f || startMousePx.Y < -2000f || startMousePx.Y > 10000f;
            _modalStartLocal = initialLocalPose;
            _modalModelWorld = LastModelWorldMatrix;
            _modalPivotWorld = Vector3.Transform(worldMats[tipIdx].Translation, _modalModelWorld);
            _modalModified = false;
            _modalNumericBuffer = string.Empty;
            _modalDisplayValue = 0f;
            _modalBoneWorldRot = Matrix4x4.Decompose(worldMats[tipIdx] * _modalModelWorld, out _, out var wRotIk, out _)
                ? Quaternion.Normalize(wRotIk)
                : Quaternion.Identity;
            _modalParentWorld = Matrix4x4.Identity;
            return true;
        }

        int bIdx = skel.FindBoneIndex(SelectedBoneName);
        if (bIdx < 0 || bIdx >= worldMats.Length)
            return false;

        _modalIsTwoBoneIk = false;
        var bone = skel.Bones[bIdx];

        ModalMode = mode;
        AxisLock = BoneAxisLock.None;
        AxisLocalSpace = true;
        _modalBoneName = bone.Name;
        _modalStartMousePx = startMousePx;
        _lastModalMousePx = startMousePx;
        _modalNeedsStartLatch = startMousePx.X < -2000f || startMousePx.X > 10000f || startMousePx.Y < -2000f || startMousePx.Y > 10000f;
        _modalStartLocal = initialLocalPose;
        _modalModelWorld = LastModelWorldMatrix;
        _modalPivotWorld = Vector3.Transform(worldMats[bIdx].Translation, _modalModelWorld);
        _modalModified = false;
        _modalNumericBuffer = string.Empty;
        _modalDisplayValue = 0f;

        Matrix4x4 fullBoneW = worldMats[bIdx] * _modalModelWorld;
        if (Matrix4x4.Decompose(fullBoneW, out _, out var wRot, out _))
            _modalBoneWorldRot = Quaternion.Normalize(wRot);
        else
            _modalBoneWorldRot = Quaternion.Identity;

        _modalParentWorld = (bone.ParentIndex >= 0 && bone.ParentIndex < worldMats.Length)
            ? worldMats[bone.ParentIndex]
            : Matrix4x4.Identity;

        return true;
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

    public bool ReapplyModal(ViewportCamera camera, bool shiftFine, float viewportHeightPx = 720f)
        => UpdateModal(_lastModalMousePx, camera, shiftFine, viewportHeightPx);

    public string BuildModalStatusText()
    {
        if (!IsModalActive) return string.Empty;
        string op = ModalMode == BoneModalMode.Rotate ? "回転 (R)" : "移動 (G)";
        string axis = AxisLock switch
        {
            BoneAxisLock.X => AxisLocalSpace ? " [ローカルX]" : " [ワールドX]",
            BoneAxisLock.Y => AxisLocalSpace ? " [ローカルY]" : " [ワールドY]",
            BoneAxisLock.Z => AxisLocalSpace ? " [ローカルZ]" : " [ワールドZ]",
            _ => " [自由]",
        };
        string val = !string.IsNullOrEmpty(_modalNumericBuffer)
            ? $"  入力: {_modalNumericBuffer}"
            : (ModalMode == BoneModalMode.Rotate ? $"  {_modalDisplayValue:F1}°" : $"  {_modalDisplayValue:F2}");
        return $"[ボーン{op}] {_modalBoneName}{axis}{val} | X/Y/Z: 軸固定  Shift: 微調整  数値入力可  左クリック/Enter: 確定  右クリック/Esc: 取消";
    }

    private Vector3 ResolveConstraintAxis(BoneAxisLock lockMode)
    {
        if (AxisLocalSpace)
        {
            Vector3 localBase = lockMode switch
            {
                BoneAxisLock.X => Vector3.UnitX,
                BoneAxisLock.Y => UseBlenderAxis ? -Vector3.UnitZ : Vector3.UnitY,
                BoneAxisLock.Z => UseBlenderAxis ? Vector3.UnitY : Vector3.UnitZ,
                _ => Vector3.UnitX,
            };
            return Vector3.Transform(localBase, _modalBoneWorldRot);
        }
        return lockMode switch
        {
            BoneAxisLock.X => Vector3.UnitX,
            BoneAxisLock.Y => UseBlenderAxis ? -Vector3.UnitZ : Vector3.UnitY,
            BoneAxisLock.Z => UseBlenderAxis ? -Vector3.UnitY : Vector3.UnitZ,
            _ => Vector3.UnitX,
        };
    }

    public void CycleAxisLock(BoneAxisLock requested)
    {
        if (!IsModalActive) return;
        if (AxisLock == requested)
        {
            if (AxisLocalSpace)
                AxisLocalSpace = false;
            else
            {
                AxisLock = BoneAxisLock.None;
                AxisLocalSpace = true;
            }
        }
        else
        {
            AxisLock = requested;
            AxisLocalSpace = true;
        }
    }

    public bool UpdateModal(Vector2 mousePx, ViewportCamera camera, bool shiftFine, float viewportHeightPx = 720f)
    {
        if (!IsModalActive || string.IsNullOrEmpty(_modalBoneName))
            return false;

        if (_modalNeedsStartLatch)
        {
            _modalStartMousePx = mousePx;
            _modalNeedsStartLatch = false;
        }
        _lastModalMousePx = mousePx;
        float dx = mousePx.X - _modalStartMousePx.X;
        float dy = mousePx.Y - _modalStartMousePx.Y;
        float fine = shiftFine ? 0.2f : 1.0f;

        float numVal = 0f;
        bool hasNum = !string.IsNullOrEmpty(_modalNumericBuffer) &&
                      float.TryParse(_modalNumericBuffer, NumberStyles.Float, CultureInfo.InvariantCulture, out numVal) &&
                      float.IsFinite(numVal);

        if (ModalMode == BoneModalMode.Rotate)
        {
            float angleRad = hasNum
                ? numVal * (MathF.PI / 180f)
                : (dx - dy * 0.4f) * 0.012f * fine;
            _modalDisplayValue = angleRad * (180f / MathF.PI);
            camera.GetCameraAxes(out _, out _, out var camFwd);

            Vector3 worldAxis = AxisLock != BoneAxisLock.None ? ResolveConstraintAxis(AxisLock) : camFwd;
            if (worldAxis.LengthSquared() < 1e-6f) worldAxis = Vector3.UnitZ;
            worldAxis = Vector3.Normalize(worldAxis);

            // Convert world axis into bone's local delta rotation space
            Vector3 localAxis = Vector3.Transform(worldAxis, Quaternion.Conjugate(_modalBoneWorldRot));
            if (localAxis.LengthSquared() < 1e-6f) localAxis = Vector3.UnitZ;
            localAxis = Vector3.Normalize(localAxis);

            Quaternion deltaQ = Quaternion.CreateFromAxisAngle(localAxis, angleRad);
            Quaternion startQ = _modalStartLocal.HasRotation ? _modalStartLocal.RotationDelta : Quaternion.Identity;
            var next = BoneLocalTransform.FromPose(
                _modalStartLocal.HasPosition ? _modalStartLocal.PositionDelta : Vector3.Zero,
                Quaternion.Normalize(startQ * deltaQ));
            _liveOverrides[_modalBoneName] = next;
            _modalModified = true;
            PosePreviewChanged?.Invoke();
            return true;
        }

        if (ModalMode == BoneModalMode.Move)
        {
            camera.GetCameraAxes(out var camRight, out var camUp, out _);
            Vector3 worldMove;
            if (hasNum)
            {
                Vector3 axis = AxisLock != BoneAxisLock.None ? ResolveConstraintAxis(AxisLock) : camRight;
                worldMove = axis * numVal;
                _modalDisplayValue = numVal;
            }
            else
            {
                camera.GetCameraAxes(out _, out _, out var camFwd);
                float depthW = MathF.Max(10f, Vector3.Dot(_modalPivotWorld - camera.CameraPosition, camFwd));
                float worldH = camera.IsOrthographic
                    ? MathF.Max(10f, camera.Distance * camera.OrthoScale)
                    : 2f * depthW * MathF.Tan((camera.FovDegrees * MathF.PI / 180f) * 0.5f);
                float unitsPerPx = worldH / MathF.Max(1f, viewportHeightPx);
                float distScale = unitsPerPx * fine;
                worldMove = AxisLock switch
                {
                    BoneAxisLock.X => ResolveConstraintAxis(BoneAxisLock.X) * (dx * distScale),
                    BoneAxisLock.Y => ResolveConstraintAxis(BoneAxisLock.Y) * ((UseBlenderAxis ? dx : -dy) * distScale),
                    BoneAxisLock.Z => ResolveConstraintAxis(BoneAxisLock.Z) * ((UseBlenderAxis ? -dy : dx) * distScale),
                    _ => (camRight * dx - camUp * dy) * distScale,
                };
            }

            // Convert world delta into parent bone's local space (or model space for 2-bone IK targets)
            Vector3 localMove = worldMove;
            Matrix4x4 spaceMat = _modalIsTwoBoneIk ? _modalModelWorld : (_modalParentWorld * _modalModelWorld);
            if (MathF.Abs(spaceMat.GetDeterminant()) > 1e-12f && Matrix4x4.Invert(spaceMat, out var invSpace))
                localMove = Vector3.TransformNormal(worldMove, invSpace);
            if (!float.IsFinite(localMove.X) || !float.IsFinite(localMove.Y) || !float.IsFinite(localMove.Z))
                localMove = Vector3.Zero;
            if (!hasNum)
                _modalDisplayValue = localMove.Length();

            Vector3 startP = _modalStartLocal.HasPosition ? _modalStartLocal.PositionDelta : Vector3.Zero;
            Quaternion startQ = _modalStartLocal.HasRotation ? _modalStartLocal.RotationDelta : Quaternion.Identity;
            var next = BoneLocalTransform.FromPose(startP + localMove, startQ);
            _liveOverrides[_modalBoneName] = next;
            _modalModified = true;
            PosePreviewChanged?.Invoke();
            return true;
        }

        return false;
    }

    public bool CommitModal()
    {
        if (!IsModalActive || string.IsNullOrEmpty(_modalBoneName))
            return false;

        string bName = _modalBoneName;
        bool didModify = _modalModified;
        BoneLocalTransform finalPose = _liveOverrides.TryGetValue(bName, out var lp) ? lp : _modalStartLocal;

        ModalMode = BoneModalMode.None;
        AxisLock = BoneAxisLock.None;
        _modalBoneName = null;
        _modalModified = false;
        _modalNumericBuffer = string.Empty;

        if (didModify)
            PoseCommitted?.Invoke(bName, finalPose);

        return didModify;
    }

    public void CancelModal()
    {
        if (!IsModalActive) return;
        string? bName = _modalBoneName;
        ModalMode = BoneModalMode.None;
        AxisLock = BoneAxisLock.None;
        _modalBoneName = null;
        _modalModified = false;
        _modalNumericBuffer = string.Empty;

        if (!string.IsNullOrEmpty(bName))
        {
            if (_modalStartLocal.IsIdentity)
                _liveOverrides.Remove(bName);
            else
                _liveOverrides[bName] = _modalStartLocal;
            PosePreviewChanged?.Invoke();
        }
    }

    public void BuildBoneOverlayGeometry(
        List<Viewport3DRenderer.OverlayVertex> lines,
        List<Viewport3DRenderer.OverlayVertex> tris,
        in Matrix4x4 modelWorld,
        SkeletonData skeleton,
        Matrix4x4[]? posedWorldMatrices,
        HashSet<string>? keyedBoneNames = null,
        bool dimmedMode = false,
        string? overrideSelectedBone = null)
    {
        if (!ShowBonesOverlay || skeleton.Bones.Length == 0 || posedWorldMatrices == null)
            return;

        string? activeSel = !string.IsNullOrEmpty(overrideSelectedBone) ? overrideSelectedBone : SelectedBoneName;
        int n = Math.Min(skeleton.Bones.Length, posedWorldMatrices.Length);
        for (int i = 0; i < n; i++)
        {
            var b = skeleton.Bones[i];
            if (!b.IsVisible) continue;
            if (MajorBonesOnly && !skeleton.IsMajorBone(i)) continue;

            ComputeBoneSegmentWorld(b, i, skeleton, posedWorldMatrices, in modelWorld, out Vector3 headW, out Vector3 tailW);

            bool isSelected = string.Equals(activeSel, b.Name, StringComparison.Ordinal);
            bool isHovered = string.Equals(HoveredBoneName, b.Name, StringComparison.Ordinal);
            bool isKeyed = keyedBoneNames != null && keyedBoneNames.Contains(b.Name);

            Vector4 lineCol = isSelected ? ColSelectedLine
                            : isHovered ? ColHoverLine
                            : dimmedMode ? new Vector4(0.65f, 0.72f, 0.85f, 0.20f)
                            : b.IsIk ? ColIkLine
                            : isKeyed ? ColKeyedLine
                            : ColNormalLine;
            Vector4 fillCol = isSelected ? ColSelectedFill
                            : isHovered ? ColHoverFill
                            : dimmedMode ? Vector4.Zero
                            : b.IsIk ? ColIkFill
                            : isKeyed ? ColKeyedFill
                            : ColNormalFill;

            AddOctahedralBone(lines, tris, headW, tailW, lineCol, fillCol);

            // Subtle parent connection dashed/thin line if detached
            if (b.ParentIndex >= 0 && b.ParentIndex < n && (!MajorBonesOnly || skeleton.IsMajorBone(b.ParentIndex)))
            {
                Vector3 pHeadW = Vector3.Transform(posedWorldMatrices[b.ParentIndex].Translation, modelWorld);
                if (Vector3.DistanceSquared(pHeadW, headW) > 1e-2f)
                {
                    var pCol = new Vector4(lineCol.X, lineCol.Y, lineCol.Z, lineCol.W * 0.25f);
                    lines.Add(Ov(pHeadW, pCol));
                    lines.Add(Ov(headW, pCol));
                }
            }

            // Local XYZ axes indicator on the selected bone
            if (isSelected)
            {
                float axisLen = MathF.Max(18f, Vector3.Distance(headW, tailW) * 0.65f);
                Matrix4x4 fullW = posedWorldMatrices[i] * modelWorld;
                Vector3 baseY = UseBlenderAxis ? -Vector3.UnitZ : Vector3.UnitY;
                Vector3 baseZ = UseBlenderAxis ? Vector3.UnitY : Vector3.UnitZ;
                Vector3 ax = NormalizeOrDefault(Vector3.TransformNormal(Vector3.UnitX, fullW), Vector3.UnitX);
                Vector3 ay = NormalizeOrDefault(Vector3.TransformNormal(baseY, fullW), baseY);
                Vector3 az = NormalizeOrDefault(Vector3.TransformNormal(baseZ, fullW), baseZ);

                lines.Add(Ov(headW, new Vector4(1f, 0.25f, 0.25f, 1f)));
                lines.Add(Ov(headW + ax * axisLen, new Vector4(1f, 0.25f, 0.25f, 1f)));
                lines.Add(Ov(headW, new Vector4(0.25f, 1f, 0.35f, 1f)));
                lines.Add(Ov(headW + ay * axisLen, new Vector4(0.25f, 1f, 0.35f, 1f)));
                lines.Add(Ov(headW, new Vector4(0.30f, 0.60f, 1f, 1f)));
                lines.Add(Ov(headW + az * axisLen, new Vector4(0.30f, 0.60f, 1f, 1f)));

                if (IsModalActive && AxisLock != BoneAxisLock.None)
                {
                    Vector3 gAxis = NormalizeOrDefault(ResolveConstraintAxis(AxisLock), Vector3.UnitX);
                    Vector4 gCol = AxisLock switch
                    {
                        BoneAxisLock.X => new Vector4(1f, 0.25f, 0.25f, 0.90f),
                        BoneAxisLock.Y => new Vector4(0.25f, 1f, 0.35f, 0.90f),
                        _ => new Vector4(0.30f, 0.60f, 1f, 0.90f),
                    };
                    lines.Add(Ov(headW - gAxis * 5000f, gCol));
                    lines.Add(Ov(headW + gAxis * 5000f, gCol));
                }
            }
        }

        // Draw 2-bone analytical IK target diamonds & pole hints
        if (skeleton.TwoBoneIks != null && skeleton.TwoBoneIks.Count > 0)
        {
            for (int ci = 0; ci < skeleton.TwoBoneIks.Count; ci++)
            {
                var c = skeleton.TwoBoneIks[ci];
                if (!c.Enabled) continue;
                int tipIdx = skeleton.FindBoneIndex(c.TipBoneName);
                int midIdx = skeleton.FindBoneIndex(c.MidBoneName);
                if (tipIdx < 0 || tipIdx >= n) continue;

                bool isSel = string.Equals(SelectedBoneName, c.TrackKey, StringComparison.Ordinal);
                bool isHov = string.Equals(HoveredBoneName, c.TrackKey, StringComparison.Ordinal);
                bool isKeyed = keyedBoneNames != null && keyedBoneNames.Contains(c.TrackKey);

                Vector4 lCol = isSel ? ColSelectedLine : isHov ? ColHoverLine : isKeyed ? ColKeyedLine : ColIkLine;
                Vector4 fCol = isSel ? ColSelectedFill : isHov ? ColHoverFill : isKeyed ? ColKeyedFill : ColIkFill;

                Vector3 tipW = Vector3.Transform(posedWorldMatrices[tipIdx].Translation, modelWorld);
                float sz = isSel ? 12f : 9f;
                AddIkTargetDiamond(lines, tris, tipW, sz, lCol, fCol);

                if (c.UsePoleTarget && midIdx >= 0 && midIdx < n)
                {
                    Vector3 midW = Vector3.Transform(posedWorldMatrices[midIdx].Translation, modelWorld);
                    Vector3 poleM = TwoBoneIkSolver.ComputeWorldPoleHintPosition(skeleton, c, posedWorldMatrices);
                    Vector3 poleW = Vector3.Transform(poleM, modelWorld);
                    var pCol = new Vector4(lCol.X, lCol.Y, lCol.Z, 0.55f);
                    lines.Add(Ov(midW, pCol));
                    lines.Add(Ov(poleW, pCol));
                    AddIkTargetDiamond(lines, tris, poleW, 4.5f, pCol, new Vector4(fCol.X, fCol.Y, fCol.Z, 0.35f));
                }
            }
        }
    }

    private static void AddIkTargetDiamond(
        List<Viewport3DRenderer.OverlayVertex> lines,
        List<Viewport3DRenderer.OverlayVertex> tris,
        Vector3 c,
        float r,
        Vector4 lineCol,
        Vector4 fillCol)
    {
        Vector3 px = c + Vector3.UnitX * r;
        Vector3 nx = c - Vector3.UnitX * r;
        Vector3 py = c + Vector3.UnitY * r;
        Vector3 ny = c - Vector3.UnitY * r;
        Vector3 pz = c + Vector3.UnitZ * r;
        Vector3 nz = c - Vector3.UnitZ * r;

        tris.Add(Ov(py, fillCol)); tris.Add(Ov(px, fillCol)); tris.Add(Ov(pz, fillCol));
        tris.Add(Ov(py, fillCol)); tris.Add(Ov(pz, fillCol)); tris.Add(Ov(nx, fillCol));
        tris.Add(Ov(py, fillCol)); tris.Add(Ov(nx, fillCol)); tris.Add(Ov(nz, fillCol));
        tris.Add(Ov(py, fillCol)); tris.Add(Ov(nz, fillCol)); tris.Add(Ov(px, fillCol));
        tris.Add(Ov(ny, fillCol)); tris.Add(Ov(pz, fillCol)); tris.Add(Ov(px, fillCol));
        tris.Add(Ov(ny, fillCol)); tris.Add(Ov(nx, fillCol)); tris.Add(Ov(pz, fillCol));
        tris.Add(Ov(ny, fillCol)); tris.Add(Ov(nz, fillCol)); tris.Add(Ov(nx, fillCol));
        tris.Add(Ov(ny, fillCol)); tris.Add(Ov(px, fillCol)); tris.Add(Ov(nz, fillCol));

        void Edge(Vector3 a, Vector3 b) { lines.Add(Ov(a, lineCol)); lines.Add(Ov(b, lineCol)); }
        Edge(py, px); Edge(py, nx); Edge(py, pz); Edge(py, nz);
        Edge(ny, px); Edge(ny, nx); Edge(ny, pz); Edge(ny, nz);
    }

    private static void ComputeBoneSegmentWorld(
        SkeletonBone b,
        int idx,
        SkeletonData skel,
        Matrix4x4[] worldMats,
        in Matrix4x4 modelWorld,
        out Vector3 headW,
        out Vector3 tailW)
    {
        headW = Vector3.Transform(worldMats[idx].Translation, modelWorld);
        if (b.PrimaryChildIndex >= 0 && b.PrimaryChildIndex < worldMats.Length)
        {
            tailW = Vector3.Transform(worldMats[b.PrimaryChildIndex].Translation, modelWorld);
        }
        else
        {
            Vector3 posedLocalTail = Vector3.TransformNormal(b.RestLocalTailOffset, worldMats[idx]) + worldMats[idx].Translation;
            tailW = Vector3.Transform(posedLocalTail, modelWorld);
        }
        if (Vector3.DistanceSquared(headW, tailW) < 1e-3f)
            tailW = headW + Vector3.UnitY * 14f;
    }

    private static void AddOctahedralBone(
        List<Viewport3DRenderer.OverlayVertex> lines,
        List<Viewport3DRenderer.OverlayVertex> tris,
        Vector3 head,
        Vector3 tail,
        Vector4 lineCol,
        Vector4 fillCol)
    {
        Vector3 axis = tail - head;
        float len = axis.Length();
        if (len < 1e-3f) return;

        Vector3 dir = axis / len;
        Vector3 refUp = MathF.Abs(Vector3.Dot(dir, Vector3.UnitY)) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        Vector3 side1 = Vector3.Normalize(Vector3.Cross(dir, refUp));
        Vector3 side2 = Vector3.Normalize(Vector3.Cross(dir, side1));

        float halfW = Math.Clamp(len * 0.14f, 1.0f, 12.0f);
        Vector3 mid = head + dir * (len * 0.22f);

        Vector3 c0 = mid + side1 * halfW;
        Vector3 c1 = mid + side2 * halfW;
        Vector3 c2 = mid - side1 * halfW;
        Vector3 c3 = mid - side2 * halfW;

        // Filled octahedron faces (semi-transparent X-Ray)
        tris.Add(Ov(head, fillCol)); tris.Add(Ov(c0, fillCol)); tris.Add(Ov(c1, fillCol));
        tris.Add(Ov(head, fillCol)); tris.Add(Ov(c1, fillCol)); tris.Add(Ov(c2, fillCol));
        tris.Add(Ov(head, fillCol)); tris.Add(Ov(c2, fillCol)); tris.Add(Ov(c3, fillCol));
        tris.Add(Ov(head, fillCol)); tris.Add(Ov(c3, fillCol)); tris.Add(Ov(c0, fillCol));

        tris.Add(Ov(tail, fillCol)); tris.Add(Ov(c1, fillCol)); tris.Add(Ov(c0, fillCol));
        tris.Add(Ov(tail, fillCol)); tris.Add(Ov(c2, fillCol)); tris.Add(Ov(c1, fillCol));
        tris.Add(Ov(tail, fillCol)); tris.Add(Ov(c3, fillCol)); tris.Add(Ov(c2, fillCol));
        tris.Add(Ov(tail, fillCol)); tris.Add(Ov(c0, fillCol)); tris.Add(Ov(c3, fillCol));

        // Wire edges
        void Edge(Vector3 a, Vector3 b)
        {
            lines.Add(Ov(a, lineCol));
            lines.Add(Ov(b, lineCol));
        }
        Edge(head, c0); Edge(head, c1); Edge(head, c2); Edge(head, c3);
        Edge(tail, c0); Edge(tail, c1); Edge(tail, c2); Edge(tail, c3);
        Edge(c0, c1); Edge(c1, c2); Edge(c2, c3); Edge(c3, c0);
    }

    private static bool ProjectToScreen(Vector3 worldPos, in Matrix4x4 viewProj, float w, float h, out Vector2 screenPx)
    {
        Vector4 clip = Vector4.Transform(new Vector4(worldPos, 1f), viewProj);
        if (clip.W <= 1e-4f)
        {
            screenPx = default;
            return false;
        }
        float invW = 1f / clip.W;
        screenPx = new Vector2(
            (clip.X * invW * 0.5f + 0.5f) * w,
            (0.5f - clip.Y * invW * 0.5f) * h);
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

    private static Viewport3DRenderer.OverlayVertex Ov(Vector3 pos, Vector4 col)
        => new() { Position = pos, Color = col };

    private static Vector3 NormalizeOrDefault(Vector3 v, Vector3 fallback)
    {
        float lenSq = v.LengthSquared();
        return lenSq > 1e-8f ? v / MathF.Sqrt(lenSq) : fallback;
    }
}
