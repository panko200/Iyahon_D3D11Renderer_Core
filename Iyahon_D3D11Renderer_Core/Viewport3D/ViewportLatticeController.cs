using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Windows.Input;
using Iyahon_D3D11Renderer_Core.D3DEffect.Effects;
using Iyahon_D3D11Renderer_Core.D3DEffect.MeshDeform;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.UndoRedo;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Viewport3D;

internal enum LatticeDragAxisLock
{
    None,
    X,
    Y,
    Z,
}

/// <summary>
/// D3D11 3Dビューポート上で「D3Dメッシュ変形」の 3Dラティス格子（ケージ）と制御点を表示・ドラッグ操作するコントローラ。
/// 3Dモデル／3D図形および2Dレイヤーの両方に対応。
/// </summary>
internal sealed class ViewportLatticeController
{
    private const float PickRadiusPx = 14f;

    private static readonly Vector4 ColActiveSlice = new(0.22f, 0.74f, 0.97f, 0.88f);
    private static readonly Vector4 ColOtherSlice = new(0.45f, 0.55f, 0.68f, 0.42f);
    private static readonly Vector4 ColDepthStrut = new(0.35f, 0.45f, 0.58f, 0.48f);
    private static readonly Vector4 ColPtDefault = new(0.22f, 0.74f, 0.97f, 0.95f);
    private static readonly Vector4 ColPtFrontZ = new(0.98f, 0.57f, 0.24f, 0.95f);
    private static readonly Vector4 ColPtBackZ = new(0.38f, 0.65f, 0.98f, 0.95f);
    private static readonly Vector4 ColPtSelected = new(0.98f, 0.75f, 0.14f, 1.00f);
    private static readonly Vector4 ColPtHover = new(1.00f, 1.00f, 1.00f, 1.00f);

    private D3DMeshDeformVideoEffect? _dragEffect;
    private int[] _dragIndices = Array.Empty<int>();
    private Matrix4x4 _dragWorld;
    private Matrix4x4 _dragInvWorld;
    private Vector3 _dragSpan;
    private bool _dragIsModel;
    private float _dragStrength = 1f;
    private long _dragFrame;
    private long _dragLength = 60;
    private int _dragFps = 60;
    private Vector3 _dragPlanePoint;
    private Vector3 _dragPlaneNormal;
    private Vector3 _dragStartHit;
    private Vector3 _dragAnchorWorld;
    private LatticeDragAxisLock _axisLock = LatticeDragAxisLock.None;
    private bool _dragModified;
    private readonly List<(int Index, double[] X, double[] Y, double[] Z)> _savedAnims = new();

    public bool UseBlenderAxis { get; set; }
    public int HoveredPointIndex { get; private set; } = -1;
    public bool IsDragging => _dragEffect != null && _dragIndices.Length > 0;

    public bool TryComputeTargetTransform(
        D3DMeshDeformVideoEffect? effect,
        ViewportSceneSnapshot? snapshot,
        IReadOnlyList<IVideoItem> selectedItems,
        ViewportManipulator manipulator,
        out ViewportItemEntry? entry,
        out Matrix4x4 worldMatrix,
        out Vector3 bMin,
        out Vector3 bMax,
        out bool isModel,
        out bool flatZ)
    {
        entry = null;
        worldMatrix = Matrix4x4.Identity;
        bMin = Vector3.Zero;
        bMax = Vector3.Zero;
        isModel = false;
        flatZ = false;

        if (effect == null || snapshot == null || selectedItems.Count == 0)
            return false;

        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var e = snapshot.Items[i];
            if (!selectedItems.Contains(e.Item)) continue;

            if (e.Kind == ViewportItemKind.BuiltInModel && e.ModelSpec != null)
            {
                if (!HasEffectOnItem(e.Item, effect)) continue;
                entry = e;
                isModel = true;
                var sp = e.ModelSpec;
                var effDesc = manipulator.GetEffectiveDrawDescription(e);
                Vector3 lScale = sp.LocalScale;
                Vector3 lRot = sp.LocalRotationDeg;
                if (manipulator.GetLiveOverride(e.Item) is { } ov)
                {
                    lScale = ViewportManipulator.ComputeEffectiveLocalScale(sp, ov);
                    lRot = ov.ModelLocalRotDeg ?? sp.LocalRotationDeg;
                }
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
                    LocalScale = lScale,
                    LocalRotationDeg = lRot,
                };
                worldMatrix = DepthSortRenderer.BuildObjModelMatrix(
                    new RenderItem
                    {
                        DrawDescription = effDesc,
                        Srv = null,
                        UseBlenderAxis = e.UsesBlenderAxis,
                        CenterPoint3D = e.CenterPoint3D,
                    },
                    dummy);

                if (sp.HasRefBounds)
                {
                    bMin = sp.RefBoundsMin;
                    bMax = sp.RefBoundsMax;
                }
                else
                {
                    bMin = sp.BoundsMin;
                    bMax = sp.BoundsMax;
                }
                flatZ = (bMax.Z - bMin.Z) <= 1e-4f;
                return true;
            }

            if (e.Kind == ViewportItemKind.D3DEffect && HasEffectOnItem(e.Item, effect))
            {
                entry = e;
                isModel = false;
                flatZ = true;
                var effDesc = manipulator.GetEffectiveDrawDescription(e);
                worldMatrix = DepthSortRenderer.BuildModelMatrix(
                    new RenderItem
                    {
                        DrawDescription = effDesc,
                        Srv = null,
                        PixelWidth = e.PixelWidth,
                        PixelHeight = e.PixelHeight,
                        BoundsCenterX = e.BoundsCenterX,
                        BoundsCenterY = e.BoundsCenterY,
                        UseBlenderAxis = e.UsesBlenderAxis,
                        CenterPoint3D = e.CenterPoint3D,
                    });
                float refZ = ResolveD3DEffectDepthZ(e);
                bMin = new Vector3(-0.5f, -0.5f, -0.5f * refZ);
                bMax = new Vector3(+0.5f, +0.5f, +0.5f * refZ);
                return true;
            }
        }

        return false;
    }

    private static float ResolveD3DEffectDepthZ(ViewportItemEntry e)
    {
        if (e.D3DVideoEffect is CubeD3DVideoEffect cube)
            return MathF.Max(1f, MathF.Abs((float)cube.DepthScale.GetValue(e.ItemFrame, e.ItemLength, e.Fps)));
        if (e.D3DVideoEffect is SphereD3DVideoEffect sphere)
        {
            float r = MathF.Min(MathF.Max(1f, e.PixelWidth), MathF.Max(1f, e.PixelHeight));
            return MathF.Max(1f, r * MathF.Abs((float)sphere.DepthScale.GetValue(e.ItemFrame, e.ItemLength, e.Fps)));
        }
        if (e.D3DVideoEffect is ExtrusionD3DVideoEffect ext)
            return MathF.Max(1f, MathF.Abs((float)ext.Thickness.GetValue(e.ItemFrame, e.ItemLength, e.Fps)));
        return 0.5f * (MathF.Max(1f, e.PixelWidth) + MathF.Max(1f, e.PixelHeight));
    }

    private static bool HasEffectOnItem(IVideoItem item, D3DMeshDeformVideoEffect target)
    {
        if (item.VideoEffects == null) return false;
        for (int i = 0; i < item.VideoEffects.Count; i++)
        {
            if (ReferenceEquals(item.VideoEffects[i], target))
                return true;
        }
        return false;
    }

    private static Vector3 ComputeLocalHandlePosition(
        int ix, int iy, int iz,
        int cx, int cy, int cz,
        in Vector3 offsetPct,
        float strength,
        in Vector3 bMin,
        in Vector3 bMax,
        bool isModel,
        bool flatZ)
    {
        float u = (float)ix / (cx - 1);
        float v = (float)iy / (cy - 1);
        float w = cz <= 1 ? 0.5f : (float)iz / (cz - 1);

        float spanX = MathF.Max(bMax.X - bMin.X, 1e-4f);
        float spanY = MathF.Max(bMax.Y - bMin.Y, 1e-4f);
        float spanZ = isModel
            ? (flatZ ? 0.5f * (spanX + spanY) : MathF.Max(bMax.Z - bMin.Z, 1e-4f))
            : MathF.Max(bMax.Z - bMin.Z, 1e-4f);

        Vector3 d = offsetPct * (0.01f * strength);
        if (isModel)
        {
            float baseZ = flatZ ? (w - 0.5f) * spanZ : bMin.Z + w * spanZ;
            return new Vector3(
                bMin.X + (u + d.X) * spanX,
                bMax.Y - (v + d.Y) * spanY,
                baseZ + d.Z * spanZ);
        }
        else
        {
            return new Vector3(
                (u - 0.5f) + d.X,
                (v - 0.5f) + d.Y,
                (w - 0.5f) * spanZ + d.Z * spanZ);
        }
    }

    public void BuildOverlays(
        D3DMeshDeformVideoEffect? effect,
        ViewportSceneSnapshot? snapshot,
        IReadOnlyList<IVideoItem> selectedItems,
        ViewportManipulator manipulator,
        List<Viewport3DRenderer.OverlayVertex> depthLines,
        List<Viewport3DRenderer.OverlayVertex> topTris,
        ViewportCamera camera)
    {
        if (effect == null || !effect.IsEnabled || !effect.ShowCageInViewport)
            return;

        if (!TryComputeTargetTransform(
                effect, snapshot, selectedItems, manipulator,
                out var entry, out var world, out var bMin, out var bMax, out bool isModel, out bool flatZ) ||
            entry == null)
        {
            return;
        }

        var lattice = effect.EvaluateLattice(entry.ItemFrame, entry.ItemLength, entry.Fps);
        int cx = lattice.CountX, cy = lattice.CountY, cz = lattice.CountZ;
        var worldPts = new Vector3[cx * cy * cz];
        for (int iz = 0; iz < cz; iz++)
        {
            for (int iy = 0; iy < cy; iy++)
            {
                for (int ix = 0; ix < cx; ix++)
                {
                    int idx = Lattice3DSolver.Index(ix, iy, iz, cx, cy);
                    Vector3 lp = ComputeLocalHandlePosition(
                        ix, iy, iz, cx, cy, cz, lattice.OffsetsPct[idx], lattice.Strength,
                        in bMin, in bMax, isModel, flatZ);
                    worldPts[idx] = Vector3.Transform(lp, world);
                }
            }
        }

        int activeZ = ReferenceEquals(D3DMeshDeformViewportBridge.ActiveEffect, effect)
            ? Math.Clamp(D3DMeshDeformViewportBridge.ActiveZSlice, 0, cz - 1)
            : -1;

        for (int iz = 0; iz < cz; iz++)
        {
            Vector4 lineCol = (iz == activeZ || cz == 1) ? ColActiveSlice : ColOtherSlice;
            for (int iy = 0; iy < cy; iy++)
            {
                for (int ix = 0; ix < cx; ix++)
                {
                    int idx = Lattice3DSolver.Index(ix, iy, iz, cx, cy);
                    Vector3 p0 = worldPts[idx];
                    if (ix + 1 < cx)
                        ViewportOverlayBuilder.AddLine(depthLines, p0, worldPts[Lattice3DSolver.Index(ix + 1, iy, iz, cx, cy)], lineCol);
                    if (iy + 1 < cy)
                        ViewportOverlayBuilder.AddLine(depthLines, p0, worldPts[Lattice3DSolver.Index(ix, iy + 1, iz, cx, cy)], lineCol);
                    if (iz + 1 < cz)
                        ViewportOverlayBuilder.AddLine(depthLines, p0, worldPts[Lattice3DSolver.Index(ix, iy, iz + 1, cx, cy)], ColDepthStrut);
                }
            }
        }

        bool isBridgeTarget = ReferenceEquals(D3DMeshDeformViewportBridge.ActiveEffect, effect);
        float baseDist = camera.IsOrthographic ? camera.Distance * camera.OrthoScale : camera.Distance;

        for (int i = 0; i < worldPts.Length; i++)
        {
            Vector3 wp = worldPts[i];
            float dist = MathF.Max(80f, camera.IsOrthographic ? baseDist : Vector3.Distance(camera.CameraPosition, wp));
            bool isSel = isBridgeTarget && D3DMeshDeformViewportBridge.IsIndexSelected(i);
            bool isHover = HoveredPointIndex == i;
            float r = Math.Clamp(dist * (isSel || isHover ? 0.016f : 0.012f), 4f, 54f);
            float zOff = lattice.OffsetsPct[i].Z;
            Vector4 col = isHover
                ? ColPtHover
                : (isSel ? ColPtSelected : (zOff > 1f ? ColPtFrontZ : (zOff < -1f ? ColPtBackZ : ColPtDefault)));
            ViewportOverlayBuilder.AddCenterDiamond(topTris, wp, r, col);
        }

        if (IsDragging && _axisLock != LatticeDragAxisLock.None)
        {
            Vector3 axis = GetWorldAxisVector(_axisLock);
            Vector4 aCol = _axisLock switch
            {
                LatticeDragAxisLock.X => new(0.95f, 0.30f, 0.30f, 0.90f),
                LatticeDragAxisLock.Y => new(0.30f, 0.90f, 0.40f, 0.90f),
                _ => new(0.30f, 0.55f, 1.00f, 0.90f),
            };
            ViewportOverlayBuilder.AddLine(depthLines, _dragAnchorWorld - axis * 2000f, _dragAnchorWorld + axis * 2000f, aCol);
        }
    }

    private Vector3 GetWorldAxisVector(LatticeDragAxisLock axisLock)
    {
        Vector3 localAxis;
        if (UseBlenderAxis)
        {
            localAxis = axisLock switch
            {
                LatticeDragAxisLock.X => Vector3.UnitX,
                LatticeDragAxisLock.Y => -Vector3.UnitZ,
                LatticeDragAxisLock.Z => _dragIsModel ? Vector3.UnitY : -Vector3.UnitY,
                _ => Vector3.UnitX,
            };
        }
        else
        {
            localAxis = axisLock switch
            {
                LatticeDragAxisLock.X => Vector3.UnitX,
                LatticeDragAxisLock.Y => Vector3.UnitY,
                LatticeDragAxisLock.Z => Vector3.UnitZ,
                _ => Vector3.UnitX,
            };
        }
        Vector3 transformed = Vector3.TransformNormal(localAxis, _dragWorld);
        float len = transformed.Length();
        return len > 1e-6f ? transformed / len : localAxis;
    }

    private int HitTest(
        D3DMeshDeformVideoEffect? effect,
        ViewportSceneSnapshot? snapshot,
        IReadOnlyList<IVideoItem> selectedItems,
        ViewportManipulator manipulator,
        Vector2 mousePx,
        ViewportCamera camera,
        float vw,
        float vh,
        out ViewportItemEntry? hitEntry,
        out Matrix4x4 worldMatrix,
        out Vector3 bMin,
        out Vector3 bMax,
        out bool isModel,
        out bool flatZ,
        out Vector3 hitWorldPos)
    {
        hitEntry = null;
        worldMatrix = Matrix4x4.Identity;
        bMin = Vector3.Zero;
        bMax = Vector3.Zero;
        isModel = false;
        flatZ = false;
        hitWorldPos = Vector3.Zero;

        if (effect == null || !effect.IsEnabled || !effect.ShowCageInViewport)
            return -1;

        if (!TryComputeTargetTransform(
                effect, snapshot, selectedItems, manipulator,
                out hitEntry, out worldMatrix, out bMin, out bMax, out isModel, out flatZ) ||
            hitEntry == null)
        {
            return -1;
        }

        var lattice = effect.EvaluateLattice(hitEntry.ItemFrame, hitEntry.ItemLength, hitEntry.Fps);
        int cx = lattice.CountX, cy = lattice.CountY, cz = lattice.CountZ;

        int bestIdx = -1;
        float bestDist = PickRadiusPx;
        Vector3 bestWorld = Vector3.Zero;

        for (int iz = 0; iz < cz; iz++)
        {
            for (int iy = 0; iy < cy; iy++)
            {
                for (int ix = 0; ix < cx; ix++)
                {
                    int idx = Lattice3DSolver.Index(ix, iy, iz, cx, cy);
                    Vector3 lp = ComputeLocalHandlePosition(
                        ix, iy, iz, cx, cy, cz, lattice.OffsetsPct[idx], lattice.Strength,
                        in bMin, in bMax, isModel, flatZ);
                    Vector3 wp = Vector3.Transform(lp, worldMatrix);
                    if (camera.WorldToScreen(wp, vw, vh) is not { } sp) continue;
                    float d = Vector2.Distance(sp, mousePx);
                    if (d <= bestDist)
                    {
                        bestDist = d;
                        bestIdx = idx;
                        bestWorld = wp;
                    }
                }
            }
        }

        hitWorldPos = bestWorld;
        return bestIdx;
    }

    public bool UpdateHover(
        D3DMeshDeformVideoEffect? effect,
        ViewportSceneSnapshot? snapshot,
        IReadOnlyList<IVideoItem> selectedItems,
        ViewportManipulator manipulator,
        Vector2 mousePx,
        ViewportCamera camera,
        float vw,
        float vh)
    {
        if (IsDragging) return false;
        int next = HitTest(effect, snapshot, selectedItems, manipulator, mousePx, camera, vw, vh,
            out _, out _, out _, out _, out _, out _, out _);
        if (next != HoveredPointIndex)
        {
            HoveredPointIndex = next;
            return true;
        }
        return false;
    }

    public bool TryBeginDrag(
        D3DMeshDeformVideoEffect? effect,
        ViewportSceneSnapshot? snapshot,
        IReadOnlyList<IVideoItem> selectedItems,
        ViewportManipulator manipulator,
        Vector2 mousePx,
        ViewportCamera camera,
        float vw,
        float vh,
        ModifierKeys mods)
    {
        int hitIdx = HitTest(effect, snapshot, selectedItems, manipulator, mousePx, camera, vw, vh,
            out var entry, out var world, out var bMin, out var bMax, out bool isModel, out bool flatZ, out var hitWorld);
        if (hitIdx < 0 || effect == null || entry == null)
            return false;

        if (!Matrix4x4.Invert(world, out var invWorld))
            return false;

        int cx = Math.Max(2, effect.CountX);
        int cy = Math.Max(2, effect.CountY);
        int hitSlice = hitIdx / (cx * cy);

        bool toggleMod = (mods & (ModifierKeys.Shift | ModifierKeys.Control)) != 0;
        var selSet = new SortedSet<int>();
        if (ReferenceEquals(D3DMeshDeformViewportBridge.ActiveEffect, effect))
        {
            foreach (int i in D3DMeshDeformViewportBridge.GetSelectedIndicesSnapshot())
            {
                if ((uint)i < (uint)effect.Points.Count) selSet.Add(i);
            }
        }
        if (toggleMod)
        {
            if (selSet.Contains(hitIdx) && selSet.Count > 1) selSet.Remove(hitIdx);
            else selSet.Add(hitIdx);
        }
        else if (!selSet.Contains(hitIdx))
        {
            selSet.Clear();
            selSet.Add(hitIdx);
        }

        D3DMeshDeformViewportBridge.SetSelection(effect, hitSlice, selSet);

        float spanX = MathF.Max(bMax.X - bMin.X, 1e-4f);
        float spanY = MathF.Max(bMax.Y - bMin.Y, 1e-4f);
        float spanZ = isModel
            ? (flatZ ? 0.5f * (spanX + spanY) : MathF.Max(bMax.Z - bMin.Z, 1e-4f))
            : MathF.Max(bMax.Z - bMin.Z, 1e-4f);

        camera.GetCameraAxes(out _, out _, out var camFwd);
        var ray = camera.ScreenToRay(mousePx.X, mousePx.Y, vw, vh);
        Vector3 startHit = ray.IntersectPlaneUnbounded(hitWorld, camFwd) ?? hitWorld;

        _dragEffect = effect;
        _dragIndices = selSet.ToArray();
        _dragWorld = world;
        _dragInvWorld = invWorld;
        _dragSpan = new Vector3(spanX, spanY, spanZ);
        _dragIsModel = isModel;
        _dragStrength = MathF.Max(1e-3f, (float)(effect.Strength.GetValue(entry.ItemFrame, entry.ItemLength, entry.Fps) * 0.01));
        _dragFrame = entry.ItemFrame;
        _dragLength = entry.ItemLength;
        _dragFps = entry.Fps;
        _dragPlanePoint = hitWorld;
        _dragPlaneNormal = camFwd;
        _dragStartHit = startHit;
        _dragAnchorWorld = hitWorld;
        _axisLock = LatticeDragAxisLock.None;
        _dragModified = false;
        HoveredPointIndex = hitIdx;

        _savedAnims.Clear();
        for (int i = 0; i < _dragIndices.Length; i++)
        {
            int idx = _dragIndices[i];
            if ((uint)idx >= (uint)effect.Points.Count) continue;
            var pt = effect.Points[idx];
            _savedAnims.Add((
                idx,
                pt.X.Values.Select(v => v.Value).ToArray(),
                pt.Y.Values.Select(v => v.Value).ToArray(),
                pt.Z.Values.Select(v => v.Value).ToArray()));
        }

        return true;
    }

    public bool TrySetDragAxisLock(Key key)
    {
        if (!IsDragging) return false;
        LatticeDragAxisLock next = key switch
        {
            Key.X => LatticeDragAxisLock.X,
            Key.Y => LatticeDragAxisLock.Y,
            Key.Z => LatticeDragAxisLock.Z,
            _ => LatticeDragAxisLock.None,
        };
        if (next == LatticeDragAxisLock.None) return false;
        _axisLock = _axisLock == next ? LatticeDragAxisLock.None : next;
        return true;
    }

    public bool UpdateDrag(Vector2 mousePx, ViewportCamera camera, float vw, float vh, ModifierKeys mods)
    {
        if (!IsDragging || _dragEffect == null)
            return false;

        var ray = camera.ScreenToRay(mousePx.X, mousePx.Y, vw, vh);
        Vector3? curHit = ray.IntersectPlaneUnbounded(_dragPlanePoint, _dragPlaneNormal);
        if (!curHit.HasValue)
            return false;

        Vector3 deltaWorld = curHit.Value - _dragStartHit;
        if ((mods & ModifierKeys.Alt) != 0)
        {
            camera.GetCameraAxes(out _, out var camUp, out var camFwd);
            float pushAmount = Vector3.Dot(deltaWorld, camUp);
            deltaWorld = camFwd * pushAmount;
        }
        else if (_axisLock != LatticeDragAxisLock.None)
        {
            Vector3 axis = GetWorldAxisVector(_axisLock);
            deltaWorld = axis * Vector3.Dot(deltaWorld, axis);
        }

        Vector3 deltaLocal = Vector3.TransformNormal(deltaWorld, _dragInvWorld);
        float scaleFactor = 100f / _dragStrength;
        double dPctX = deltaLocal.X / _dragSpan.X * scaleFactor;
        double dPctY = (_dragIsModel ? -deltaLocal.Y : deltaLocal.Y) / _dragSpan.Y * scaleFactor;
        double dPctZ = deltaLocal.Z / _dragSpan.Z * scaleFactor;

        for (int i = 0; i < _savedAnims.Count; i++)
        {
            var (idx, xs, ys, zs) = _savedAnims[i];
            if ((uint)idx >= (uint)_dragEffect.Points.Count) continue;
            var pt = _dragEffect.Points[idx];
            D3DMeshDeformViewportBridge.SetAnimationFromSavedDelta(pt.X, xs, _dragFrame, _dragLength, dPctX);
            D3DMeshDeformViewportBridge.SetAnimationFromSavedDelta(pt.Y, ys, _dragFrame, _dragLength, dPctY);
            D3DMeshDeformViewportBridge.SetAnimationFromSavedDelta(pt.Z, zs, _dragFrame, _dragLength, dPctZ);
        }

        _dragModified = true;
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        D3DMeshDeformViewportBridge.NotifyEditedFromViewport(_dragEffect);
        return true;
    }

    private void RestoreSavedValues()
    {
        if (_dragEffect == null) return;
        for (int i = 0; i < _savedAnims.Count; i++)
        {
            var (idx, xs, ys, zs) = _savedAnims[i];
            if ((uint)idx >= (uint)_dragEffect.Points.Count) continue;
            var pt = _dragEffect.Points[idx];
            for (int k = 0; k < Math.Min(xs.Length, pt.X.Values.Count); k++) pt.X.Values[k].Value = xs[k];
            for (int k = 0; k < Math.Min(ys.Length, pt.Y.Values.Count); k++) pt.Y.Values[k].Value = ys[k];
            for (int k = 0; k < Math.Min(zs.Length, pt.Z.Values.Count); k++) pt.Z.Values[k].Value = zs[k];
        }
    }

    public void EndDrag(UndoRedoManager? undoRedo)
    {
        if (!IsDragging) return;
        if (_dragModified)
            undoRedo?.Record();
        _dragEffect = null;
        _dragIndices = Array.Empty<int>();
        _savedAnims.Clear();
        _axisLock = LatticeDragAxisLock.None;
        _dragModified = false;
    }

    public void CancelDrag()
    {
        if (!IsDragging) return;
        RestoreSavedValues();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        D3DMeshDeformViewportBridge.NotifyEditedFromViewport(_dragEffect);
        _dragEffect = null;
        _dragIndices = Array.Empty<int>();
        _savedAnims.Clear();
        _axisLock = LatticeDragAxisLock.None;
        _dragModified = false;
    }
}
