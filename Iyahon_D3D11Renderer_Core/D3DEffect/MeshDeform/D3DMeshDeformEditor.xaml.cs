using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Linq;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Iyahon_D3D11Renderer_Core.D3DEffect.Effects;
using YukkuriMovieMaker.Commons;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.MeshDeform;

/// <summary>
/// 「D3Dメッシュ変形」の Zスライス切り替え・XY 2Dグリッド直接操作・YMM4アニメーションスライダ統合エディタ。
/// </summary>
public partial class D3DMeshDeformEditor : UserControl, IPropertyEditorControl2, IPropertyEditorControl
{
    public static readonly DependencyProperty PointsProperty =
        DependencyProperty.Register(
            nameof(Points),
            typeof(ImmutableList<D3DMeshDeformPoint>),
            typeof(D3DMeshDeformEditor),
            new FrameworkPropertyMetadata(
                ImmutableList<D3DMeshDeformPoint>.Empty,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                (sender, _) =>
                {
                    if (sender is D3DMeshDeformEditor ed)
                        ed.OnPointsListChanged();
                }));

    public static readonly DependencyProperty TargetPointsProperty =
        DependencyProperty.Register(
            nameof(TargetPoints),
            typeof(IEnumerable<D3DMeshDeformPoint>),
            typeof(D3DMeshDeformEditor),
            new PropertyMetadata(null));

    private static readonly Brush RefBoxBrush = FrozenBrush(Color.FromArgb(0x45, 0x94, 0xA3, 0xB8));
    private static readonly Brush NeighborSliceBrush = FrozenBrush(Color.FromArgb(0x2E, 0x64, 0x74, 0x8B));
    private static readonly Brush ActiveGridBrush = FrozenBrush(Color.FromArgb(0xB0, 0x38, 0xBD, 0xF8));
    private static readonly Brush SelectedStrokeBrush = FrozenBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
    private static readonly Brush HoverStrokeBrush = FrozenBrush(Colors.White);
    private static readonly Brush DefaultStrokeBrush = FrozenBrush(Color.FromRgb(0x0F, 0x17, 0x2A));
    private static readonly Brush NeutralFillBrush = FrozenBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
    private static readonly Brush FrontZFillBrush = FrozenBrush(Color.FromRgb(0xFB, 0x92, 0x3C));
    private static readonly Brush BackZFillBrush = FrozenBrush(Color.FromRgb(0x60, 0xA5, 0xFA));
    private static readonly Brush SelectedFillBrush = FrozenBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
    private static readonly Brush TextLabelBrush = FrozenBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));

    private ItemProperty[]? properties;
    private D3DMeshDeformVideoEffect? effect;
    private IEditorInfo? editorInfo;
    private int activeZSlice;
    private readonly SortedSet<int> selectedIndices = new() { 0 };
    private readonly List<D3DMeshDeformPoint> hookedPoints = new();
    private bool suppressBridgeSync;

    private int hoveredIndex = -1;
    private bool isDragging;
    private Point dragStartMousePx;
    private Point dragLastMousePx;
    private float viewMinU = -0.35f;
    private float viewMaxU = 1.35f;
    private float viewMinV = -0.35f;
    private float viewMaxV = 1.35f;
    private double viewPlotX;
    private double viewPlotY;
    private double viewPlotSize = 100.0;

    public event EventHandler? BeginEdit;
    public event EventHandler? EndEdit;

    public ImmutableList<D3DMeshDeformPoint> Points
    {
        get => (ImmutableList<D3DMeshDeformPoint>)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public IEnumerable<D3DMeshDeformPoint>? TargetPoints
    {
        get => (IEnumerable<D3DMeshDeformPoint>?)GetValue(TargetPointsProperty);
        set => SetValue(TargetPointsProperty, value);
    }

    public ItemProperty[]? Properties
    {
        get => properties;
        set
        {
            if (ReferenceEquals(properties, value)) return;
            properties = value;
            HookEffect();
            OnPointsListChanged();
        }
    }

    public D3DMeshDeformEditor()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        D3DMeshDeformViewportBridge.SelectionChanged -= OnBridgeSelectionChanged;
        D3DMeshDeformViewportBridge.SelectionChanged += OnBridgeSelectionChanged;
        D3DMeshDeformViewportBridge.EditedFromViewport -= OnBridgeEditedFromViewport;
        D3DMeshDeformViewportBridge.EditedFromViewport += OnBridgeEditedFromViewport;
        PushSelectionToBridge();
        RedrawCanvas();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        D3DMeshDeformViewportBridge.SelectionChanged -= OnBridgeSelectionChanged;
        D3DMeshDeformViewportBridge.EditedFromViewport -= OnBridgeEditedFromViewport;
        D3DMeshDeformViewportBridge.ClearActiveEditor(effect);
        UnhookPoints();
    }

    private void OnBridgeSelectionChanged()
    {
        if (suppressBridgeSync || effect == null) return;
        if (!ReferenceEquals(D3DMeshDeformViewportBridge.ActiveEffect, effect)) return;

        Dispatcher.BeginInvoke(() =>
        {
            suppressBridgeSync = true;
            try
            {
                activeZSlice = Math.Clamp(D3DMeshDeformViewportBridge.ActiveZSlice, 0, Math.Max(0, GetCountZ() - 1));
                selectedIndices.Clear();
                foreach (int i in D3DMeshDeformViewportBridge.GetSelectedIndicesSnapshot())
                    selectedIndices.Add(i);
                ClampSelectionAndSlice();
                UpdateSliceHeader();
                UpdateTargetPoints();
                RedrawCanvas();
            }
            finally
            {
                suppressBridgeSync = false;
            }
        });
    }

    private void OnBridgeEditedFromViewport()
    {
        if (isDragging || effect == null) return;
        if (!ReferenceEquals(D3DMeshDeformViewportBridge.ActiveEffect, effect)) return;

        Dispatcher.BeginInvoke(() =>
        {
            UpdateTargetPoints();
            RedrawCanvas();
        });
    }

    private void HookEffect()
    {
        var owner = properties is { Length: > 0 }
            ? properties[0].PropertyOwner as D3DMeshDeformVideoEffect
            : null;

        if (ReferenceEquals(owner, effect))
            return;

        if (effect != null)
        {
            effect.PropertyChanged -= Effect_PropertyChanged;
            D3DMeshDeformViewportBridge.ClearActiveEditor(effect);
        }

        effect = owner;
        if (effect != null)
            effect.PropertyChanged += Effect_PropertyChanged;
    }

    private void Effect_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(D3DMeshDeformVideoEffect.CountX)
            or nameof(D3DMeshDeformVideoEffect.CountY)
            or nameof(D3DMeshDeformVideoEffect.CountZ)
            or nameof(D3DMeshDeformVideoEffect.Interpolation)
            or nameof(D3DMeshDeformVideoEffect.Strength))
        {
            Dispatcher.BeginInvoke(() =>
            {
                ClampSelectionAndSlice();
                UpdateSliceHeader();
                RedrawCanvas();
            });
        }
    }

    private void OnPointsListChanged()
    {
        HookPointAnimations();
        ClampSelectionAndSlice();
        UpdateSliceHeader();
        UpdateTargetPoints();
        PushSelectionToBridge();
        RedrawCanvas();
    }

    private void HookPointAnimations()
    {
        UnhookPoints();
        var list = Points ?? ImmutableList<D3DMeshDeformPoint>.Empty;
        for (int i = 0; i < list.Count; i++)
        {
            var pt = list[i];
            if (pt == null) continue;
            pt.X.PropertyChanged += PointAnimation_PropertyChanged;
            pt.Y.PropertyChanged += PointAnimation_PropertyChanged;
            pt.Z.PropertyChanged += PointAnimation_PropertyChanged;
            hookedPoints.Add(pt);
        }
    }

    private void UnhookPoints()
    {
        for (int i = 0; i < hookedPoints.Count; i++)
        {
            var pt = hookedPoints[i];
            pt.X.PropertyChanged -= PointAnimation_PropertyChanged;
            pt.Y.PropertyChanged -= PointAnimation_PropertyChanged;
            pt.Z.PropertyChanged -= PointAnimation_PropertyChanged;
        }
        hookedPoints.Clear();
    }

    private void PointAnimation_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!isDragging)
            Dispatcher.BeginInvoke(RedrawCanvas);
    }

    private int GetCountX() => effect != null ? Math.Clamp(effect.CountX, 2, 6) : 2;
    private int GetCountY() => effect != null ? Math.Clamp(effect.CountY, 2, 6) : 2;
    private int GetCountZ() => effect != null ? Math.Clamp(effect.CountZ, 1, 6) : 1;

    private (long frame, long length, int fps) GetTiming()
    {
        if (editorInfo != null)
        {
            long f = Math.Max(0, editorInfo.ItemPosition.Frame);
            long len = Math.Max(1, editorInfo.ItemDuration.Frame);
            int fps = Math.Max(1, editorInfo.VideoInfo.FPS);
            return (f, len, fps);
        }
        return (0L, 60L, 60);
    }

    private void ClampSelectionAndSlice()
    {
        int cx = GetCountX();
        int cy = GetCountY();
        int cz = GetCountZ();
        int total = (Points ?? ImmutableList<D3DMeshDeformPoint>.Empty).Count;

        activeZSlice = Math.Clamp(activeZSlice, 0, Math.Max(0, cz - 1));
        selectedIndices.RemoveWhere(i => i < 0 || i >= total);
        if (selectedIndices.Count == 0 && total > 0)
        {
            int fallback = Math.Clamp(activeZSlice * cx * cy, 0, total - 1);
            selectedIndices.Add(fallback);
        }
    }

    private void UpdateSliceHeader()
    {
        int cz = GetCountZ();
        string tag = cz <= 1
            ? "Z 1 / 1 (平面)"
            : (activeZSlice == 0
                ? $"Z 1 / {cz} (奥)"
                : (activeZSlice == cz - 1 ? $"Z {cz} / {cz} (手前)" : $"Z {activeZSlice + 1} / {cz}"));
        sliceLabel.Text = tag;
        prevSliceButton.IsEnabled = cz > 1 && activeZSlice > 0;
        nextSliceButton.IsEnabled = cz > 1 && activeZSlice < cz - 1;
    }

    private void UpdateTargetPoints()
    {
        if (properties is null || properties.Length == 0 || selectedIndices.Count == 0)
        {
            TargetPoints = null;
            return;
        }

        var targets = new List<D3DMeshDeformPoint>();
        foreach (var prop in properties)
        {
            var list = prop.GetValue<ImmutableList<D3DMeshDeformPoint>>();
            if (list is null) continue;
            foreach (int idx in selectedIndices)
            {
                if ((uint)idx < (uint)list.Count)
                    targets.Add(list[idx]);
            }
        }
        TargetPoints = targets.Count > 0 ? targets : null;
    }

    private void PushSelectionToBridge()
    {
        if (suppressBridgeSync) return;
        suppressBridgeSync = true;
        try
        {
            D3DMeshDeformViewportBridge.SetSelection(effect, activeZSlice, selectedIndices);
        }
        finally
        {
            suppressBridgeSync = false;
        }
    }

    private Point GridToCanvas(float u, float v)
    {
        double nx = (u - viewMinU) / Math.Max(1e-4f, viewMaxU - viewMinU);
        double ny = (v - viewMinV) / Math.Max(1e-4f, viewMaxV - viewMinV);
        return new Point(viewPlotX + nx * viewPlotSize, viewPlotY + ny * viewPlotSize);
    }

    private (float du, float dv) PixelDeltaToNormalizedDelta(double dxPx, double dyPx)
    {
        double spanU = Math.Max(1e-4, viewMaxU - viewMinU);
        double spanV = Math.Max(1e-4, viewMaxV - viewMinV);
        return ((float)(dxPx / Math.Max(1.0, viewPlotSize) * spanU), (float)(dyPx / Math.Max(1.0, viewPlotSize) * spanV));
    }

    private void RedrawCanvas()
    {
        latticeCanvas.Children.Clear();
        double cw = latticeCanvas.ActualWidth;
        double ch = latticeCanvas.ActualHeight;
        if (cw < 20.0 || ch < 20.0) return;

        var list = Points ?? ImmutableList<D3DMeshDeformPoint>.Empty;
        int cx = GetCountX();
        int cy = GetCountY();
        int cz = GetCountZ();
        if (list.Count < cx * cy * cz) return;

        var (frame, len, fps) = GetTiming();

        var offsets = new Vector3[list.Count];
        float minU = -0.25f, maxU = 1.25f, minV = -0.25f, maxV = 1.25f;
        for (int iz = 0; iz < cz; iz++)
        {
            for (int iy = 0; iy < cy; iy++)
            {
                float v0 = (float)iy / (cy - 1);
                for (int ix = 0; ix < cx; ix++)
                {
                    float u0 = (float)ix / (cx - 1);
                    int idx = Lattice3DSolver.Index(ix, iy, iz, cx, cy);
                    Vector3 off = list[idx].Evaluate(frame, len, fps);
                    offsets[idx] = off;
                    float pu = u0 + off.X * 0.01f;
                    float pv = v0 + off.Y * 0.01f;
                    minU = MathF.Min(minU, pu - 0.15f);
                    maxU = MathF.Max(maxU, pu + 0.15f);
                    minV = MathF.Min(minV, pv - 0.15f);
                    maxV = MathF.Max(maxV, pv + 0.15f);
                }
            }
        }

        float span = MathF.Max(maxU - minU, maxV - minV);
        float cu = 0.5f * (minU + maxU);
        float cv = 0.5f * (minV + maxV);
        viewMinU = cu - span * 0.5f;
        viewMaxU = cu + span * 0.5f;
        viewMinV = cv - span * 0.5f;
        viewMaxV = cv + span * 0.5f;

        const double pad = 12.0;
        viewPlotSize = Math.Max(16.0, Math.Min(cw - pad * 2.0, ch - pad * 2.0));
        viewPlotX = (cw - viewPlotSize) * 0.5;
        viewPlotY = (ch - viewPlotSize) * 0.5;

        // [0..1] 元の境界ボックス（点線）
        Point rTL = GridToCanvas(0f, 0f);
        Point rBR = GridToCanvas(1f, 1f);
        var refRect = new Rectangle
        {
            Width = Math.Max(0.0, rBR.X - rTL.X),
            Height = Math.Max(0.0, rBR.Y - rTL.Y),
            Stroke = RefBoxBrush,
            StrokeThickness = 1.0,
            StrokeDashArray = new DoubleCollection { 4, 4 },
        };
        Canvas.SetLeft(refRect, rTL.X);
        Canvas.SetTop(refRect, rTL.Y);
        latticeCanvas.Children.Add(refRect);

        // 隣接 Z スライスの薄線
        for (int iz = 0; iz < cz; iz++)
        {
            if (iz == activeZSlice) continue;
            DrawSliceWireframe(iz, cx, cy, offsets, NeighborSliceBrush, 1.0);
        }

        // アクティブ Z スライスの線 & 制御点ハンドル
        DrawSliceWireframe(activeZSlice, cx, cy, offsets, ActiveGridBrush, 1.6);

        for (int iy = 0; iy < cy; iy++)
        {
            float v0 = (float)iy / (cy - 1);
            for (int ix = 0; ix < cx; ix++)
            {
                float u0 = (float)ix / (cx - 1);
                int idx = Lattice3DSolver.Index(ix, iy, activeZSlice, cx, cy);
                Vector3 off = offsets[idx];
                Point p = GridToCanvas(u0 + off.X * 0.01f, v0 + off.Y * 0.01f);

                bool isSel = selectedIndices.Contains(idx);
                bool isHover = hoveredIndex == idx;
                double radius = isSel ? 6.5 : (isHover ? 6.0 : 5.0);
                Brush fill = isSel
                    ? SelectedFillBrush
                    : (off.Z > 1f ? FrontZFillBrush : (off.Z < -1f ? BackZFillBrush : NeutralFillBrush));
                Brush stroke = isHover ? HoverStrokeBrush : (isSel ? SelectedStrokeBrush : DefaultStrokeBrush);

                var dot = new Ellipse
                {
                    Width = radius * 2.0,
                    Height = radius * 2.0,
                    Fill = fill,
                    Stroke = stroke,
                    StrokeThickness = isSel || isHover ? 2.0 : 1.2,
                    Cursor = Cursors.Hand,
                    Tag = idx,
                };
                Canvas.SetLeft(dot, p.X - radius);
                Canvas.SetTop(dot, p.Y - radius);
                latticeCanvas.Children.Add(dot);

                if (MathF.Abs(off.Z) >= 0.5f)
                {
                    var zTag = new TextBlock
                    {
                        Text = $"Z:{off.Z:+0.#;-0.#;0}%",
                        FontSize = 9.0,
                        Foreground = TextLabelBrush,
                        IsHitTestVisible = false,
                    };
                    Canvas.SetLeft(zTag, p.X + radius + 2.0);
                    Canvas.SetTop(zTag, p.Y - radius - 3.0);
                    latticeCanvas.Children.Add(zTag);
                }
            }
        }
    }

    private void DrawSliceWireframe(int iz, int cx, int cy, Vector3[] offsets, Brush stroke, double thickness)
    {
        for (int iy = 0; iy < cy; iy++)
        {
            float v0 = (float)iy / (cy - 1);
            for (int ix = 0; ix < cx; ix++)
            {
                float u0 = (float)ix / (cx - 1);
                int idx = Lattice3DSolver.Index(ix, iy, iz, cx, cy);
                Point p0 = GridToCanvas(u0 + offsets[idx].X * 0.01f, v0 + offsets[idx].Y * 0.01f);

                if (ix + 1 < cx)
                {
                    int idxR = Lattice3DSolver.Index(ix + 1, iy, iz, cx, cy);
                    Point pR = GridToCanvas((float)(ix + 1) / (cx - 1) + offsets[idxR].X * 0.01f, v0 + offsets[idxR].Y * 0.01f);
                    latticeCanvas.Children.Add(new Line
                    {
                        X1 = p0.X, Y1 = p0.Y, X2 = pR.X, Y2 = pR.Y,
                        Stroke = stroke, StrokeThickness = thickness, IsHitTestVisible = false,
                    });
                }
                if (iy + 1 < cy)
                {
                    int idxD = Lattice3DSolver.Index(ix, iy + 1, iz, cx, cy);
                    Point pD = GridToCanvas(u0 + offsets[idxD].X * 0.01f, (float)(iy + 1) / (cy - 1) + offsets[idxD].Y * 0.01f);
                    latticeCanvas.Children.Add(new Line
                    {
                        X1 = p0.X, Y1 = p0.Y, X2 = pD.X, Y2 = pD.Y,
                        Stroke = stroke, StrokeThickness = thickness, IsHitTestVisible = false,
                    });
                }
            }
        }
    }

    private int HitTestHandle(Point mousePx)
    {
        var list = Points ?? ImmutableList<D3DMeshDeformPoint>.Empty;
        int cx = GetCountX();
        int cy = GetCountY();
        int cz = GetCountZ();
        if (list.Count < cx * cy * cz) return -1;

        var (frame, len, fps) = GetTiming();
        int bestIdx = -1;
        double bestDistSq = 14.0 * 14.0;
        for (int iy = 0; iy < cy; iy++)
        {
            float v0 = (float)iy / (cy - 1);
            for (int ix = 0; ix < cx; ix++)
            {
                float u0 = (float)ix / (cx - 1);
                int idx = Lattice3DSolver.Index(ix, iy, activeZSlice, cx, cy);
                Vector3 off = list[idx].Evaluate(frame, len, fps);
                Point p = GridToCanvas(u0 + off.X * 0.01f, v0 + off.Y * 0.01f);
                double dx = mousePx.X - p.X;
                double dy = mousePx.Y - p.Y;
                double d2 = dx * dx + dy * dy;
                if (d2 <= bestDistSq)
                {
                    bestDistSq = d2;
                    bestIdx = idx;
                }
            }
        }
        return bestIdx;
    }

    private void LatticeCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Point pos = e.GetPosition(latticeCanvas);
        int hit = HitTestHandle(pos);
        if (hit < 0) return;

        if (e.ClickCount >= 2)
        {
            MutateSelectedPoints(new[] { hit }, pt => D3DMeshDeformViewportBridge.ResetPointToZero(pt));
            e.Handled = true;
            return;
        }

        bool toggleMod = (Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Control)) != 0;
        if (toggleMod)
        {
            if (selectedIndices.Contains(hit) && selectedIndices.Count > 1)
                selectedIndices.Remove(hit);
            else
                selectedIndices.Add(hit);
        }
        else if (!selectedIndices.Contains(hit))
        {
            selectedIndices.Clear();
            selectedIndices.Add(hit);
        }

        UpdateTargetPoints();
        PushSelectionToBridge();
        RedrawCanvas();

        isDragging = true;
        dragStartMousePx = pos;
        dragLastMousePx = pos;
        latticeCanvas.CaptureMouse();
        BeginEdit?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    private void LatticeCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        Point pos = e.GetPosition(latticeCanvas);
        if (!isDragging)
        {
            int hit = HitTestHandle(pos);
            if (hit != hoveredIndex)
            {
                hoveredIndex = hit;
                RedrawCanvas();
            }
            return;
        }

        double dxPx = pos.X - dragLastMousePx.X;
        double dyPx = pos.Y - dragLastMousePx.Y;
        dragLastMousePx = pos;
        if (Math.Abs(dxPx) < 0.01 && Math.Abs(dyPx) < 0.01) return;

        var (du, dv) = PixelDeltaToNormalizedDelta(dxPx, dyPx);
        var (frame, len, _) = GetTiming();
        bool moveZ = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;

        if (moveZ)
        {
            double dzPct = -dv * 100.0;
            ApplyDeltaToTargets(0.0, 0.0, dzPct, frame, len);
        }
        else
        {
            ApplyDeltaToTargets(du * 100.0, dv * 100.0, 0.0, frame, len);
        }

        RedrawCanvas();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        D3DMeshDeformViewportBridge.NotifyEditedFromViewport(effect);
        e.Handled = true;
    }

    private void LatticeCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!isDragging) return;
        isDragging = false;
        if (latticeCanvas.IsMouseCaptured)
            latticeCanvas.ReleaseMouseCapture();
        EndEdit?.Invoke(this, EventArgs.Empty);
        UpdateTargetPoints();
        RedrawCanvas();
        e.Handled = true;
    }

    private void ApplyDeltaToTargets(double dxPct, double dyPct, double dzPct, long frame, long length)
    {
        if (properties is { Length: > 0 })
        {
            foreach (var prop in properties)
            {
                var list = prop.GetValue<ImmutableList<D3DMeshDeformPoint>>();
                if (list is null) continue;
                foreach (int idx in selectedIndices)
                {
                    if ((uint)idx >= (uint)list.Count) continue;
                    var pt = list[idx];
                    D3DMeshDeformViewportBridge.ApplyAnimationDelta(pt.X, frame, length, dxPct);
                    D3DMeshDeformViewportBridge.ApplyAnimationDelta(pt.Y, frame, length, dyPct);
                    D3DMeshDeformViewportBridge.ApplyAnimationDelta(pt.Z, frame, length, dzPct);
                }
            }
        }
        else
        {
            var list = Points ?? ImmutableList<D3DMeshDeformPoint>.Empty;
            foreach (int idx in selectedIndices)
            {
                if ((uint)idx >= (uint)list.Count) continue;
                var pt = list[idx];
                D3DMeshDeformViewportBridge.ApplyAnimationDelta(pt.X, frame, length, dxPct);
                D3DMeshDeformViewportBridge.ApplyAnimationDelta(pt.Y, frame, length, dyPct);
                D3DMeshDeformViewportBridge.ApplyAnimationDelta(pt.Z, frame, length, dzPct);
            }
        }
    }

    private void MutateSelectedPoints(IEnumerable<int> indices, Action<D3DMeshDeformPoint> action)
    {
        BeginEdit?.Invoke(this, EventArgs.Empty);
        try
        {
            if (properties is { Length: > 0 })
            {
                foreach (var prop in properties)
                {
                    var list = prop.GetValue<ImmutableList<D3DMeshDeformPoint>>();
                    if (list is null) continue;
                    foreach (int idx in indices)
                    {
                        if ((uint)idx < (uint)list.Count)
                            action(list[idx]);
                    }
                }
            }
            else
            {
                var list = Points ?? ImmutableList<D3DMeshDeformPoint>.Empty;
                foreach (int idx in indices)
                {
                    if ((uint)idx < (uint)list.Count)
                        action(list[idx]);
                }
            }
        }
        finally
        {
            EndEdit?.Invoke(this, EventArgs.Empty);
        }

        UpdateTargetPoints();
        RedrawCanvas();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        D3DMeshDeformViewportBridge.NotifyEditedFromViewport(effect);
    }

    private void ApplyPresetCounts(int cx, int cy, int cz)
    {
        BeginEdit?.Invoke(this, EventArgs.Empty);
        try
        {
            if (properties is { Length: > 0 })
            {
                var visited = new HashSet<D3DMeshDeformVideoEffect>();
                foreach (var prop in properties)
                {
                    if (prop.PropertyOwner is D3DMeshDeformVideoEffect owner && visited.Add(owner))
                        owner.ApplyPreset(cx, cy, cz);
                }
            }
            else
            {
                effect?.ApplyPreset(cx, cy, cz);
            }
        }
        finally
        {
            EndEdit?.Invoke(this, EventArgs.Empty);
        }

        ClampSelectionAndSlice();
        UpdateSliceHeader();
        UpdateTargetPoints();
        PushSelectionToBridge();
        RedrawCanvas();
    }

    private void PrevSlice_Click(object sender, RoutedEventArgs e)
    {
        activeZSlice = Math.Max(0, activeZSlice - 1);
        UpdateSliceHeader();
        PushSelectionToBridge();
        RedrawCanvas();
    }

    private void NextSlice_Click(object sender, RoutedEventArgs e)
    {
        activeZSlice = Math.Min(Math.Max(0, GetCountZ() - 1), activeZSlice + 1);
        UpdateSliceHeader();
        PushSelectionToBridge();
        RedrawCanvas();
    }

    private void Preset221_Click(object sender, RoutedEventArgs e) => ApplyPresetCounts(2, 2, 1);
    private void Preset331_Click(object sender, RoutedEventArgs e) => ApplyPresetCounts(3, 3, 1);
    private void Preset222_Click(object sender, RoutedEventArgs e) => ApplyPresetCounts(2, 2, 2);
    private void Preset333_Click(object sender, RoutedEventArgs e) => ApplyPresetCounts(3, 3, 3);

    private void SelectSliceAll_Click(object sender, RoutedEventArgs e)
    {
        int cx = GetCountX();
        int cy = GetCountY();
        int count = (Points ?? ImmutableList<D3DMeshDeformPoint>.Empty).Count;
        int start = activeZSlice * cx * cy;
        int end = Math.Min(count, start + cx * cy);
        if (start >= end) return;

        selectedIndices.Clear();
        for (int i = start; i < end; i++)
            selectedIndices.Add(i);

        UpdateTargetPoints();
        PushSelectionToBridge();
        RedrawCanvas();
    }

    private void ResetSelected_Click(object sender, RoutedEventArgs e)
        => MutateSelectedPoints(selectedIndices.ToArray(), D3DMeshDeformViewportBridge.ResetPointToZero);

    private void ResetAll_Click(object sender, RoutedEventArgs e)
    {
        int n = (Points ?? ImmutableList<D3DMeshDeformPoint>.Empty).Count;
        if (n <= 0) return;
        MutateSelectedPoints(Enumerable.Range(0, n), D3DMeshDeformViewportBridge.ResetPointToZero);
    }

    private void LatticeCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RedrawCanvas();

    private void CanvasResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double next = canvasRow.Height.Value + e.VerticalChange;
        canvasRow.Height = new GridLength(Math.Clamp(next, canvasRow.MinHeight, canvasRow.MaxHeight));
        RedrawCanvas();
    }

    private void Editor_BeginEdit(object? sender, EventArgs e) => BeginEdit?.Invoke(this, EventArgs.Empty);
    private void Editor_EndEdit(object? sender, EventArgs e) => EndEdit?.Invoke(this, EventArgs.Empty);

    public void SetEditorInfo(IEditorInfo? info)
    {
        editorInfo = info;
        pointEditor.SetEditorInfo(info);
        RedrawCanvas();
    }

    private static Brush FrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
