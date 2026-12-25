using System;
using System.Diagnostics;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modeling;
using Vortice.Direct3D11;
using YukkuriMovieMaker.Project.Items;
using Style = System.Windows.Style;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Viewport3D;

public partial class Viewport3DControl : UserControl
{
    private ViewportD3D11Host? _host;
    private Viewport3DViewModel? _vm;
    private bool _registeredBridge;

    private Point _lastMousePos;
    private Point _leftDownPos;
    private Point _lastPickPos = new(-9999, -9999);
    private bool _leftDownActive;
    private bool _leftWasEmptySpace;
    private bool _altLeftDownActive;
    private bool _isOrbitDragging;
    private bool _isPanDragging;
    private bool _isRollDragging;
    private bool _compassDownActive;
    private bool _deferredExternalRenderQueued;
    private long _lastExternalRenderTickMs;
    private long _externalRenderCooldownMs;
    private bool _wasExternalCaptureActive;
    private AxisCompassTarget _compassDownTarget = AxisCompassTarget.None;
    private readonly ToolTip _compassToolTip;
    private readonly ContextMenu _addMeshMenu;
    private readonly ContextMenu _deleteMeshMenu;
    private ContextMenu? _addObjectMenu;
    private ContextMenu? _snapSettingsMenu;
    private GridLength _savedShadingRowHeight = new(1.2, GridUnitType.Star);
    private GridLength _savedOutlinerWidth = new(228, GridUnitType.Pixel);

    public Viewport3DControl()
    {
        InitializeComponent();
        _compassToolTip = new ToolTip
        {
            Style = TryFindResource("DarkToolTipStyle") as Style,
            Placement = PlacementMode.Relative,
            PlacementTarget = ViewportContainer,
            StaysOpen = true,
            IsHitTestVisible = false,
        };
        _addMeshMenu = BuildAddMeshMenu();
        _deleteMeshMenu = BuildDeleteMeshMenu();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnDataContextChanged;
        PreviewMouseMove += OnControlPreviewMouseMove;
        PreviewMouseDown += OnControlPreviewMouseDown;
    }

    private bool IsBonePoseTabActive()
        => _vm != null && !_vm.IsModelEditMode && _vm.IsRigAnimWorkspace && _vm.IsBonePoseSubTabActive && !_vm.IsShapeKeyVertexEditing;

    private bool IsRigEditTabActive()
        => _vm != null && !_vm.IsModelEditMode && _vm.IsRigAnimWorkspace && _vm.IsRigEditSubTabActive && !_vm.IsShapeKeyVertexEditing;

    private Vector2 GetCurrentViewportMousePx()
    {
        if (_host != null && _host.TryGetCursorClientPx(out var win32Px))
            return win32Px;
        return new Vector2((float)_lastMousePos.X, (float)_lastMousePos.Y);
    }

    private float GetCurrentViewportHeightPx()
        => MathF.Max(1f, _host?.PixelHeight ?? 720f);

    private void OnControlPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_vm == null) return;
        if (e.OriginalSource is DependencyObject dep && FindAncestor<ViewportD3D11Host>(dep) != null) return;
        if (_vm.RigEditController.IsBoneModalActive)
        {
            var mousePx = GetCurrentViewportMousePx();
            _vm.RigEditController.UpdateBoneJointModal(mousePx, _vm.Camera, (Keyboard.Modifiers & ModifierKeys.Shift) != 0, GetCurrentViewportHeightPx());
            _vm.UpdateSelectionStatus();
            _vm.MarkDirty();
            return;
        }
        if (!_vm.BonePoseController.IsModalActive) return;
        {
            var mousePx = GetCurrentViewportMousePx();
            _vm.BonePoseController.UpdateModal(mousePx, _vm.Camera, (Keyboard.Modifiers & ModifierKeys.Shift) != 0, GetCurrentViewportHeightPx());
            _vm.UpdateSelectionStatus();
            _vm.MarkDirty();
        }
    }

    private void OnControlPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null) return;
        if (e.OriginalSource is DependencyObject dep && FindAncestor<ViewportD3D11Host>(dep) != null) return;
        if (_vm.RigEditController.IsBoneModalActive)
        {
            if (e.ChangedButton == MouseButton.Left)
            {
                _vm.RigEditController.CommitBoneJointModal();
                _vm.UpdateSelectionStatus();
                _vm.MarkDirty();
                e.Handled = true;
            }
            else if (e.ChangedButton == MouseButton.Right)
            {
                _vm.RigEditController.CancelBoneJointModal();
                _vm.UpdateSelectionStatus();
                _vm.MarkDirty();
                e.Handled = true;
            }
            return;
        }
        if (!_vm.BonePoseController.IsModalActive) return;
        if (e.ChangedButton == MouseButton.Left)
        {
            _vm.BonePoseController.CommitModal();
            _vm.UpdateSelectionStatus();
            _vm.MarkDirty();
            e.Handled = true;
        }
        else if (e.ChangedButton == MouseButton.Right)
        {
            _vm.BonePoseController.CancelModal();
            _vm.UpdateSelectionStatus();
            _vm.MarkDirty();
            e.Handled = true;
        }
    }

    private ContextMenu CreateStyledMenu() => new()
    {
        Style = (Style)FindResource("DarkContextMenu")
    };

    private MenuItem CreateActionItem(string header, Action onClick)
    {
        var mi = new MenuItem
        {
            Style = (Style)FindResource("DarkMenuItem"),
            Header = header
        };
        mi.Click += (_, _) => onClick();
        return mi;
    }

    private ContextMenu BuildAddMeshMenu()
    {
        var menu = CreateStyledMenu();
        void AddPrim(string label, EditablePrimitiveType type)
        {
            menu.Items.Add(CreateActionItem(label, () =>
            {
                if (_vm is { IsModelEditMode: true } && _vm.EditSession.IsActive &&
                    _vm.EditSession.AddPrimitive(type))
                {
                    _vm.MarkDirty();
                }
            }));
        }
        AddPrim("頂点 (Single Vertex)", EditablePrimitiveType.Vertex);
        menu.Items.Add(new Separator { Style = (Style)FindResource("DarkMenuSeparator") });
        AddPrim("平面 (Plane)", EditablePrimitiveType.Plane);
        AddPrim("円 (Circle)", EditablePrimitiveType.Circle);
        AddPrim("立方体 (Cube)", EditablePrimitiveType.Cube);
        AddPrim("UV球 (UV Sphere)", EditablePrimitiveType.UvSphere);
        AddPrim("ICO球 (Ico Sphere)", EditablePrimitiveType.IcoSphere);
        AddPrim("円柱 (Cylinder)", EditablePrimitiveType.Cylinder);
        AddPrim("円錐 (Cone)", EditablePrimitiveType.Cone);
        AddPrim("トーラス (Torus)", EditablePrimitiveType.Torus);
        return menu;
    }

    private ContextMenu BuildDeleteMeshMenu()
    {
        var menu = CreateStyledMenu();
        void AddDel(string label, MeshDeleteMode mode)
        {
            menu.Items.Add(CreateActionItem(label, () =>
            {
                if (_vm is { IsModelEditMode: true } && _vm.EditSession.IsActive &&
                    _vm.EditSession.Delete(mode))
                {
                    _vm.SyncMaterialPropertiesFromSession(rebuildSlots: true);
                    _vm.MarkDirty();
                }
                _host?.FocusHost();
            }));
        }
        AddDel("頂点 (Vertices)", MeshDeleteMode.Vertices);
        AddDel("辺 (Edges)", MeshDeleteMode.Edges);
        AddDel("面 (Faces)", MeshDeleteMode.Faces);
        menu.Items.Add(new Separator { Style = (Style)FindResource("DarkMenuSeparator") });
        AddDel("辺と面のみ (Only Edges & Faces)", MeshDeleteMode.OnlyEdgesAndFaces);
        AddDel("面のみ (Only Faces)", MeshDeleteMode.OnlyFaces);
        return menu;
    }

    private void OnAddMeshButtonClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _addMeshMenu.PlacementTarget = sender as UIElement ?? ViewportContainer;
        _addMeshMenu.Placement = PlacementMode.Bottom;
        _addMeshMenu.IsOpen = true;
    }

    private void OnDeleteMeshButtonClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _deleteMeshMenu.PlacementTarget = sender as UIElement ?? ViewportContainer;
        _deleteMeshMenu.Placement = PlacementMode.Bottom;
        _deleteMeshMenu.IsOpen = true;
    }

    private void OnSnapSettingsButtonClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_vm == null) return;
        var menu = CreateStyledMenu();

        void AddGridItem(string label, float spacing)
        {
            bool cur = MathF.Abs(_vm.GridSpacing - spacing) < 0.5f;
            menu.Items.Add(CreateActionItem((cur ? "✓ " : "   ") + label, () =>
            {
                _vm.GridSpacing = spacing;
                ReturnFocusToViewport();
            }));
        }

        void AddAngleItem(string label, float deg)
        {
            bool cur = MathF.Abs(_vm.AngleSnapDeg - deg) < 0.1f;
            menu.Items.Add(CreateActionItem((cur ? "✓ " : "   ") + label, () =>
            {
                _vm.AngleSnapDeg = deg;
                ReturnFocusToViewport();
            }));
        }

        AddGridItem("グリッド・移動スナップ: 10 px", 10f);
        AddGridItem("グリッド・移動スナップ: 25 px", 25f);
        AddGridItem("グリッド・移動スナップ: 50 px", 50f);
        AddGridItem("グリッド・移動スナップ: 100 px", 100f);
        AddGridItem("グリッド・移動スナップ: 200 px", 200f);
        menu.Items.Add(new Separator { Style = (Style)FindResource("DarkMenuSeparator") });
        AddAngleItem("角度スナップ: 5°", 5f);
        AddAngleItem("角度スナップ: 15°", 15f);
        AddAngleItem("角度スナップ: 30°", 30f);
        AddAngleItem("角度スナップ: 45°", 45f);

        _snapSettingsMenu = menu;
        _snapSettingsMenu.PlacementTarget = sender as UIElement ?? ViewportContainer;
        _snapSettingsMenu.Placement = PlacementMode.Bottom;
        _snapSettingsMenu.IsOpen = true;
    }

    private void ShowOverlapPickMenu(Vector2 mousePx, float vw, float vh, bool toggleSelection)
    {
        if (_vm?.CurrentSnapshot == null) return;
        var hits = _vm.Manipulator.PickAllItems(mousePx, _vm.CurrentSnapshot, _vm.Camera, vw, vh, _vm.RenderOptions.ShowLights);
        if (hits.Count == 0) return;

        var selected = _vm.GetSelectedVideoItems();
        var menu = CreateStyledMenu();
        int total = hits.Count;

        for (int i = 0; i < total; i++)
        {
            var (entry, dist) = hits[i];
            int idx = i + 1;
            bool isSel = false;
            for (int s = 0; s < selected.Count; s++)
            {
                if (ReferenceEquals(selected[s], entry.Item)) { isSel = true; break; }
            }
            string mark = isSel ? "✓ " : "   ";
            string label = $"{mark}[{idx}] L{entry.Layer}: {entry.DisplayName}  (距離 {dist:F0})";
            menu.Items.Add(CreateActionItem(label, () =>
            {
                if (_vm == null) return;
                if (total > 1) _vm.SetOverlapPickHint(idx, total);
                else _vm.ClearOverlapPickHint();
                _vm.SelectPickedItem(entry.Item, toggleSelection);
                ReturnFocusToViewport();
            }));
        }

        menu.PlacementTarget = ViewportContainer;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is Viewport3DViewModel oldVm)
        {
            oldVm.Disposed -= OnViewModelDisposed;
            oldVm.PropertyChanged -= OnViewModelPropertyChanged;
        }
        _vm = e.NewValue as Viewport3DViewModel;
        NodeEditorControl.BindViewModel(_vm);
        GeometryNodeEditorControl.BindViewModel(_vm);
        ModifierPanelControl.BindViewModel(_vm);
        RigAnimPanelControl.BindViewModel(_vm);
        OutlinerPanelControl.BindViewModel(_vm);
        if (_vm != null)
        {
            _vm.Disposed += OnViewModelDisposed;
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            ApplyWorkspaceRowHeight();
            ApplyOutlinerColumnWidth();
            _vm.MarkDirty();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Viewport3DViewModel.ActiveWorkspaceTab)
            or nameof(Viewport3DViewModel.IsShadingWorkspace)
            or nameof(Viewport3DViewModel.IsGeometryNodesWorkspace)
            or nameof(Viewport3DViewModel.IsBottomNodeEditorVisible))
        {
            ApplyWorkspaceRowHeight();
        }
        else if (e.PropertyName == nameof(Viewport3DViewModel.IsOutlinerOpen))
        {
            ApplyOutlinerColumnWidth();
        }
    }

    private void ApplyOutlinerColumnWidth()
    {
        if (_vm == null) return;
        if (_vm.IsOutlinerOpen)
        {
            OutlinerColumn.MinWidth = 170;
            OutlinerColumn.Width = _savedOutlinerWidth.Value > 0 ? _savedOutlinerWidth : new GridLength(228, GridUnitType.Pixel);
            OutlinerPanelControl.RefreshFromViewModel(forceRebuild: false);
        }
        else
        {
            if (OutlinerColumn.ActualWidth > 60)
                _savedOutlinerWidth = new GridLength(OutlinerColumn.ActualWidth, GridUnitType.Pixel);
            OutlinerColumn.MinWidth = 0;
            OutlinerColumn.Width = new GridLength(0);
        }
    }

    private void ApplyWorkspaceRowHeight()
    {
        if (_vm == null) return;
        if (_vm.IsBottomNodeEditorVisible)
        {
            ShadingRow.MinHeight = 150;
            ShadingRow.Height = _savedShadingRowHeight.Value > 0 ? _savedShadingRowHeight : new GridLength(1.2, GridUnitType.Star);
            if (_vm.IsShadingWorkspace)
                NodeEditorControl.RefreshFromActiveMaterial();
            else if (_vm.IsGeometryNodesWorkspace)
                GeometryNodeEditorControl.RefreshFromActiveTarget();
        }
        else
        {
            if (ShadingRow.ActualHeight > 60)
                _savedShadingRowHeight = new GridLength(ShadingRow.ActualHeight, GridUnitType.Pixel);
            ShadingRow.MinHeight = 0;
            ShadingRow.Height = new GridLength(0);
        }
    }

    private void OnViewModelDisposed(object? sender, EventArgs e)
    {
        ComponentDispatcher.ThreadFilterMessage -= OnThreadFilterMessage;
        if (sender is Viewport3DViewModel vm)
        {
            vm.PropertyChanged -= OnViewModelPropertyChanged;
        }
        NodeEditorControl.BindViewModel(null);
        GeometryNodeEditorControl.BindViewModel(null);
        ModifierPanelControl.BindViewModel(null);
        RigAnimPanelControl.BindViewModel(null);
        OutlinerPanelControl.BindViewModel(null);
        CloseCompassTooltip();
        TeardownHost();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_registeredBridge)
        {
            Viewport3DBridge.RegisterViewport();
            _registeredBridge = true;
            DepthSortVideoPlayerPatch.SetTimelineChanged();
        }

        if (_host == null)
        {
            _host = new ViewportD3D11Host();
            _host.Render += OnHostRender;
            _host.MouseAction += OnHostMouseAction;
            _host.KeyAction += OnHostKeyAction;
            _host.KeyDownInterceptor = HandleShortcut;
            _host.DeviceLostOrRecreated += OnHostDeviceReset;
            ViewportContainer.Child = _host;
        }

        ComponentDispatcher.ThreadFilterMessage -= OnThreadFilterMessage;
        ComponentDispatcher.ThreadFilterMessage += OnThreadFilterMessage;

        _vm?.RefreshSnapshotFromBridge();
        _vm?.MarkDirty();
        CompositionTarget.Rendering += OnCompositionRendering;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ComponentDispatcher.ThreadFilterMessage -= OnThreadFilterMessage;
        CompositionTarget.Rendering -= OnCompositionRendering;
        _vm?.Manipulator.CancelModal();
        _vm?.Manipulator.CancelDrag();
        _vm?.BonePoseController.CancelModal();
        if (_vm is { IsModelEditMode: true })
        {
            _vm.EditSession.CancelModalOrLoopCut();
            _vm.EditSession.CancelGizmoDrag();
        }
        CloseCompassTooltip();

        if (_registeredBridge)
        {
            Viewport3DBridge.UnregisterViewport();
            _registeredBridge = false;
        }

        TeardownHost();
    }

    private bool IsOwnTextInputFocused(DependencyObject? source)
        => IsOwnTextInputElement(source) || IsOwnTextInputElement(Keyboard.FocusedElement as DependencyObject);

    private bool IsOwnTextInputElement(DependencyObject? node)
    {
        bool seenTextBox = false;
        for (var cur = node; cur != null;)
        {
            if (cur is TextBoxBase)
                seenTextBox = true;
            if (ReferenceEquals(cur, this))
                return seenTextBox;

            var parent = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : null;
            cur = parent ?? LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        for (var cur = node; cur != null;)
        {
            if (cur is T match)
                return match;

            var parent = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : null;
            cur = parent ?? LogicalTreeHelper.GetParent(cur);
        }
        return null;
    }

    private void ReturnFocusToViewport()
    {
        if (Keyboard.FocusedElement is TextBoxBase)
            Keyboard.ClearFocus();
        _host?.FocusHost();
    }

    private void OnThreadFilterMessage(ref MSG msg, ref bool handled)
    {
        if (handled || !IsVisible || _vm == null)
            return;

        if (IsOwnTextInputFocused(Keyboard.FocusedElement as DependencyObject))
            return;

        bool inEditModal = _vm.IsModelEditMode && _vm.EditSession.IsActive && _vm.EditSession.IsModalOrLoopCut;
        bool inObjectModal = !_vm.IsModelEditMode && (_vm.Manipulator.IsModalActive || _vm.PartManipulator.IsModalActive);
        bool inBoneModal = IsBonePoseTabActive() && _vm.BonePoseController.IsModalActive;
        bool inRigEditModal = IsRigEditTabActive() && _vm.RigEditController.IsBoneModalActive;
        bool inAnyModal = inEditModal || inObjectModal || inBoneModal || inRigEditModal;
        bool inBoneTabReady = (IsBonePoseTabActive() && !string.IsNullOrEmpty(_vm.BonePoseController.SelectedBoneName)) || IsRigEditTabActive();
        bool hostFocused = _host != null && _host.Handle != IntPtr.Zero && msg.hwnd == _host.Handle;
        var mods = Keyboard.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) != 0;
        bool alt = (mods & ModifierKeys.Alt) != 0;
        bool shift = (mods & ModifierKeys.Shift) != 0;

        if (msg.message is 0x0100 or 0x0104) // WM_KEYDOWN / WM_SYSKEYDOWN
        {
            Key wpfKey = ViewportD3D11Host.ResolveKeyFromWin32Message(msg.wParam, msg.lParam);
            if (wpfKey == Key.None) return;

            if (ctrl && !alt && wpfKey is Key.Z or Key.Y &&
                Keyboard.FocusedElement is not TextBoxBase &&
                (hostFocused || IsKeyboardFocusWithin || IsMouseOver))
            {
                if (wpfKey == Key.Y || (wpfKey == Key.Z && shift)) _vm.TryRedo();
                else _vm.TryUndo();
                handled = true;
                return;
            }

            if (OutlinerPanelControl.IsKeyboardFocusWithin && !inAnyModal)
                return;

            if (_vm.IsShadingWorkspace && _vm.EditSession.IsActive && !inAnyModal &&
                (NodeEditorControl.IsKeyboardFocusWithin || NodeEditorControl.IsMouseOver) &&
                Keyboard.FocusedElement is not TextBoxBase)
            {
                if (ctrl && !alt && !shift && wpfKey == Key.C)
                {
                    NodeEditorControl.CopySelectedNodes();
                    handled = true;
                    return;
                }
                if (ctrl && !alt && !shift && wpfKey == Key.V)
                {
                    NodeEditorControl.PasteNodesAtCursorOrOffset();
                    handled = true;
                    return;
                }
                if (shift && !ctrl && !alt && wpfKey == Key.D)
                {
                    NodeEditorControl.DuplicateSelectedNodes();
                    handled = true;
                    return;
                }
                if (ctrl && !alt && !shift && wpfKey == Key.A)
                {
                    NodeEditorControl.SelectAllNodes();
                    handled = true;
                    return;
                }
                if (shift && !ctrl && !alt && wpfKey == Key.A)
                {
                    NodeEditorControl.OpenAddNodeMenuAtCursor();
                    handled = true;
                    return;
                }
                if (!ctrl && !alt && wpfKey is Key.Delete or Key.X)
                {
                    NodeEditorControl.DeleteSelectedNodes();
                    handled = true;
                    return;
                }
                if (!ctrl && !alt && wpfKey == Key.Escape)
                {
                    NodeEditorControl.CancelTransientInteractions();
                    handled = true;
                    return;
                }
            }

            if (_vm.IsGeometryNodesWorkspace && !inAnyModal &&
                (GeometryNodeEditorControl.IsKeyboardFocusWithin || GeometryNodeEditorControl.IsMouseOver) &&
                Keyboard.FocusedElement is not TextBoxBase)
            {
                if (ctrl && !alt && !shift && wpfKey == Key.C)
                {
                    GeometryNodeEditorControl.CopySelectedNodes();
                    handled = true;
                    return;
                }
                if (ctrl && !alt && !shift && wpfKey == Key.V)
                {
                    GeometryNodeEditorControl.PasteNodesAtCursorOrOffset();
                    handled = true;
                    return;
                }
                if (shift && !ctrl && !alt && wpfKey == Key.D)
                {
                    GeometryNodeEditorControl.DuplicateSelectedNodes();
                    handled = true;
                    return;
                }
                if (ctrl && !alt && !shift && wpfKey == Key.A)
                {
                    GeometryNodeEditorControl.SelectAllNodes();
                    handled = true;
                    return;
                }
                if (shift && !ctrl && !alt && wpfKey == Key.A)
                {
                    GeometryNodeEditorControl.OpenAddNodeMenuAtCursor();
                    handled = true;
                    return;
                }
                if (!ctrl && !alt && wpfKey is Key.Delete or Key.X)
                {
                    GeometryNodeEditorControl.DeleteSelectedNodes();
                    handled = true;
                    return;
                }
                if (!ctrl && !alt && wpfKey == Key.Escape)
                {
                    GeometryNodeEditorControl.CancelTransientInteractions();
                    handled = true;
                    return;
                }
            }

            if ((inAnyModal || hostFocused || (inBoneTabReady && (IsKeyboardFocusWithin || IsMouseOver))) && HandleShortcut(wpfKey, mods))
            {
                handled = true;
                return;
            }
        }
        else if (inAnyModal && msg.message is 0x0101 or 0x0102 or 0x0103 or 0x0105 or 0x0106 or 0x010D or 0x010F or 0x0286)
        {
            handled = true;
        }
    }

    private void OnMaterialTextBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return or Key.Escape)
        {
            ReturnFocusToViewport();
            e.Handled = true;
        }
    }

    private void OnMaterialPanelPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!IsOwnTextInputFocused(e.OriginalSource as DependencyObject))
        {
            ReturnFocusToViewport();
        }
    }

    private void OnTransformPanelPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        _vm?.CommitTransformUndoIfDirty();
        if (!IsOwnTextInputFocused(e.OriginalSource as DependencyObject))
        {
            ReturnFocusToViewport();
        }
    }

    private void OnToolbarActionClicked(object sender, RoutedEventArgs e)
    {
        if (sender is TextBoxBase)
            return;
        if (ReferenceEquals(e.OriginalSource, BtnSnapSettings) ||
            ReferenceEquals(e.OriginalSource, BtnEditAddMesh) ||
            ReferenceEquals(e.OriginalSource, BtnEditDeleteMesh))
            return;
        if (e.OriginalSource is DependencyObject dep && IsOwnTextInputFocused(dep))
            return;
        ReturnFocusToViewport();
    }

    private void TeardownHost()
    {
        CloseCompassTooltip();
        if (_host != null)
        {
            _host.Render -= OnHostRender;
            _host.MouseAction -= OnHostMouseAction;
            _host.KeyAction -= OnHostKeyAction;
            _host.KeyDownInterceptor = null;
            _host.DeviceLostOrRecreated -= OnHostDeviceReset;
            ViewportContainer.Child = null;
            _host.Dispose();
            _host = null;
        }
    }

    private void CloseCompassTooltip()
    {
        _compassToolTip.IsOpen = false;
        if (_vm != null && _vm.RenderOptions.HoveredCompassTarget != AxisCompassTarget.None)
        {
            _vm.RenderOptions.HoveredCompassTarget = AxisCompassTarget.None;
            _vm.MarkDirty();
        }
    }

    private void OnHostDeviceReset()
    {
        _vm?.MarkDirty();
    }

    private bool IsExternalMouseCaptureActive()
    {
        if (Mouse.Captured is not DependencyObject cap)
            return false;
        for (DependencyObject? cur = cap; cur != null;)
        {
            if (ReferenceEquals(cur, this))
                return false;
            var parent = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : null;
            cur = parent ?? LogicalTreeHelper.GetParent(cur);
        }
        return true;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (_host == null || _vm == null) return;
        _vm.RefreshSnapshotFromBridge();

        bool externalCapture = IsExternalMouseCaptureActive();
        _vm.Manipulator.IsExternalSliderSyncActive = externalCapture;
        if (!externalCapture)
        {
            if (_wasExternalCaptureActive)
            {
                _wasExternalCaptureActive = false;
                _externalRenderCooldownMs = 0;
                _vm.ResetLiveExternalPollState();
                _vm.MarkDirty();
            }
            if (!_vm.IsDirty) return;

            _vm.ClearDirty();
            _host.RenderFrame();
            return;
        }

        _wasExternalCaptureActive = true;
        _vm.PollLiveSelectedItemChanges();
        if (!_vm.IsDirty || _deferredExternalRenderQueued) return;
        if (_externalRenderCooldownMs > 0 &&
            (Environment.TickCount64 - _lastExternalRenderTickMs) < _externalRenderCooldownMs)
            return;

        _deferredExternalRenderQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _deferredExternalRenderQueued = false;
            if (_host == null || _vm == null || !_vm.IsDirty) return;
            _vm.ClearDirty();
            long t0 = Stopwatch.GetTimestamp();
            _host.RenderFrame();
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            _lastExternalRenderTickMs = Environment.TickCount64;
            _externalRenderCooldownMs = elapsedMs > 10.0 ? Math.Min(33L, (long)Math.Ceiling(elapsedMs * 1.5)) : 0L;
        });
    }

    private void OnHostRender(
        ID3D11Device device,
        ID3D11DeviceContext ctx,
        ID3D11RenderTargetView rtv,
        ID3D11DepthStencilView dsv,
        int width,
        int height)
    {
        if (_vm == null) return;

        if (_host != null)
            _vm.RenderOptions.DpiScale = (float)_host.DpiScaleX;

        var selected = _vm.GetSelectedVideoItems();
        bool useEditMesh = (_vm.IsModelEditMode || _vm.IsShadingWorkspace || _vm.IsMaterialPanelOpen) && _vm.EditSession.IsActive;
        _vm.RenderOptions.ShowEditOverlays = _vm.IsModelEditMode;
        _vm.RenderOptions.ShowObjectGizmoAndBoundsWhenEditActive = _vm.IsLayoutWorkspace && !_vm.IsModelEditMode;
        var activeEdit = useEditMesh ? _vm.EditSession : null;
        var activeCamPath = !_vm.IsModelEditMode ? _vm.FindActiveCameraPathEffect() : null;
        var activeBezier = !_vm.IsModelEditMode ? _vm.FindActiveBezierCurveParameter() : null;
        var activeLattice = !_vm.IsModelEditMode ? _vm.FindActiveMeshDeformEffect() : null;
        var selPartItem = !_vm.IsModelEditMode ? (_vm.SelectedModelPartItem as IVideoItem) : null;
        var selPartKey = !_vm.IsModelEditMode ? _vm.SelectedModelPartKey : null;
        _vm.Renderer.RenderWithSceneTools(
            device, ctx, rtv, dsv, width, height,
            _vm.Camera, _vm.CurrentSnapshot, _vm.Manipulator, selected, _vm.RenderOptions, activeEdit,
            _vm.CameraPathController, activeCamPath,
            _vm.BezierCurveController, activeBezier,
            _vm.LatticeController, activeLattice,
            _vm.ShapeKeyPreviewItem, _vm.ShapeKeyPreviewOverrides,
            _vm.BonePoseController, _vm.IsRigAnimWorkspace && (_vm.IsBonePoseSubTabActive || _vm.IsRigEditSubTabActive) && !_vm.IsShapeKeyVertexEditing,
            _vm.RigEditController, IsRigEditTabActive(),
            _vm.PartManipulator, selPartItem, selPartKey);
    }

    private void OnHostMouseAction(Point pos, ViewportD3D11Host.MouseEventKind kind, int delta)
    {
        if (_vm == null || _host == null) return;

        float vw = Math.Max(1f, _host.PixelWidth);
        float vh = Math.Max(1f, _host.PixelHeight);
        float dpi = MathF.Max(0.5f, (float)_host.DpiScaleX);
        _vm.RenderOptions.DpiScale = dpi;
        var mousePx = new Vector2((float)pos.X, (float)pos.Y);
        var mods = Keyboard.Modifiers;

        bool inEditMode = _vm.IsModelEditMode && _vm.EditSession.IsActive;

        switch (kind)
        {
            case ViewportD3D11Host.MouseEventKind.LeftDown:
            {
                ReturnFocusToViewport();

                _lastMousePos = pos;
                _leftDownPos = pos;
                _leftDownActive = true;
                _leftWasEmptySpace = false;

                if (_vm.RenderOptions.ShowAxisCompass)
                {
                    var hitCompass = AxisCompassGizmo.HitTest(mousePx, _vm.Camera.GetViewMatrix(), vw, vh, dpi, _vm.UseBlenderAxis);
                    if (hitCompass != AxisCompassTarget.None)
                    {
                        _compassToolTip.IsOpen = false;
                        _compassDownActive = true;
                        _compassDownTarget = hitCompass;
                        _vm.RenderOptions.HoveredCompassTarget = hitCompass;
                        _vm.MarkDirty();
                        break;
                    }
                }

                if (!inEditMode && _vm.IsRigAnimWorkspace && _vm.IsBonePoseSubTabActive && _vm.BonePoseController.IsModalActive)
                {
                    _vm.BonePoseController.CommitModal();
                    _vm.UpdateSelectionStatus();
                    _vm.MarkDirty();
                    break;
                }

                if (!inEditMode && _vm.PartManipulator.IsModalActive)
                {
                    if (_vm.PartManipulator.ConfirmModal(out _, out _, out _))
                        _vm.CommitPartTransformUndo();
                    _vm.UpdateSelectionStatus();
                    _vm.MarkDirty();
                    break;
                }
                if (!inEditMode && _vm.Manipulator.IsModalActive)
                {
                    _vm.Manipulator.ConfirmModal(_vm.UndoRedoManager);
                    _vm.NotifyTransformPanelChanged();
                    _vm.MarkDirty();
                    break;
                }

                if ((mods & ModifierKeys.Alt) != 0)
                {
                    _compassToolTip.IsOpen = false;
                    _altLeftDownActive = !inEditMode;
                    _isOrbitDragging = true;
                    break;
                }

                if (_altLeftDownActive)
                {
                    bool wasClick = Math.Abs(pos.X - _leftDownPos.X) + Math.Abs(pos.Y - _leftDownPos.Y) < 4.0;
                    _altLeftDownActive = false;
                    _isOrbitDragging = false;
                    _leftDownActive = false;
                    if (wasClick && _vm.CurrentSnapshot != null)
                    {
                        ShowOverlapPickMenu(mousePx, vw, vh, (mods & ModifierKeys.Control) != 0);
                    }
                    break;
                }

                if (inEditMode)
                {
                    var session = _vm.EditSession;
                    if (session.ActiveModalOp is ModalOpKind.LoopCutPickRing or ModalOpKind.LoopCutSlide)
                    {
                        bool wasSlide = session.ActiveModalOp == ModalOpKind.LoopCutSlide;
                        session.HandleLoopCutLeftClick(mousePx, _vm.Camera, vw, vh);
                        if (wasSlide && !session.IsModalOrLoopCut)
                            _vm.SyncMaterialPropertiesFromSession(rebuildSlots: true);
                        _vm.MarkDirty();
                        break;
                    }
                    if (session.IsModalOrLoopCut)
                    {
                        session.ConfirmModalOrLoopCut();
                        _vm.SyncMaterialPropertiesFromSession(rebuildSlots: true);
                        _vm.MarkDirty();
                        break;
                    }

                    if (session.TryComputeEditGizmo(_vm.Camera, _vm.Manipulator.Space, out var editGizmo))
                    {
                        var hit = editGizmo.HitTest(mousePx, session.EditGizmoMode, _vm.Camera, vw, vh);
                        if (hit != GizmoHandle.None &&
                            session.TryBeginGizmoDrag(hit, mousePx, _vm.Camera, vw, vh, editGizmo))
                        {
                            _compassToolTip.IsOpen = false;
                            _vm.MarkDirty();
                            break;
                        }
                    }

                    if (session.PickAndSelect(mousePx, _vm.Camera, vw, vh, (mods & ModifierKeys.Shift) != 0))
                    {
                        _vm.MarkDirty();
                        break;
                    }

                    _leftWasEmptySpace = true;
                    break;
                }

                var selected = _vm.GetSelectedVideoItems();
                var activeCamPath = _vm.FindActiveCameraPathEffect();
                if (activeCamPath != null &&
                    _vm.CameraPathController.TryBeginDrag(activeCamPath, mousePx, _vm.Camera, vw, vh, mods))
                {
                    _compassToolTip.IsOpen = false;
                    _vm.MarkDirty();
                    break;
                }

                var activeBezier = _vm.FindActiveBezierCurveParameter();
                if (activeBezier != null &&
                    _vm.BezierCurveController.TryBeginDrag(activeBezier, _vm.CurrentSnapshot, selected, _vm.Manipulator, mousePx, _vm.Camera, vw, vh))
                {
                    _compassToolTip.IsOpen = false;
                    _vm.MarkDirty();
                    break;
                }

                if (IsRigEditTabActive())
                {
                    var rc = _vm.RigEditController;
                    if (rc.IsBoneModalActive)
                    {
                        rc.CommitBoneJointModal();
                        _vm.UpdateSelectionStatus();
                        _vm.MarkDirty();
                        break;
                    }
                    if (rc.SubMode == Rigging.RigEditSubMode.WeightPaint &&
                        (mods & ModifierKeys.Control) != 0 &&
                        rc.PickBoneJoint(mousePx, _vm.Camera, vw, vh, out var pickWtBone, out var pickWtPart))
                    {
                        rc.SelectedBoneName = pickWtBone;
                        rc.SelectedJointPart = pickWtPart;
                        _vm.BonePoseController.SelectedBoneName = pickWtBone;
                        _vm.NotifyRigDataChanged();
                        _vm.UpdateSelectionStatus();
                        _compassToolTip.IsOpen = false;
                        _vm.MarkDirty();
                        break;
                    }
                    if (rc.SubMode == Rigging.RigEditSubMode.WeightPaint &&
                        rc.LastModelVertices != null && rc.LastEffectiveSkeleton != null &&
                        !string.IsNullOrEmpty(rc.SelectedBoneName))
                    {
                        rc.BeginPaintStroke(rc.LastModelVertices, rc.LastModelIndices, rc.LastEffectiveSkeleton);
                        rc.LastCursorPx = mousePx;
                        rc.IsCursorInViewport = true;
                        rc.TryPaintAtScreenPoint(mousePx, _vm.Camera, vw, vh, rc.LastModelVertices, rc.LastModelIndices, rc.LastEffectiveSkeleton, rc.LastModelWorld);
                        _compassToolTip.IsOpen = false;
                        _vm.MarkDirty();
                        break;
                    }
                    if (rc.SubMode is Rigging.RigEditSubMode.BoneEdit or Rigging.RigEditSubMode.TwoBoneIk &&
                        rc.PickBoneJoint(mousePx, _vm.Camera, vw, vh, out var hitRigBone, out var hitPart))
                    {
                        rc.SelectedBoneName = hitRigBone;
                        rc.SelectedJointPart = hitPart;
                        _vm.BonePoseController.SelectedBoneName = hitRigBone;
                        _vm.NotifyRigDataChanged();
                        _vm.UpdateSelectionStatus();
                        _compassToolTip.IsOpen = false;
                        _vm.MarkDirty();
                        break;
                    }
                }

                if (!inEditMode && _vm.IsRigAnimWorkspace && _vm.IsBonePoseSubTabActive && _vm.BonePoseController.ShowBonesOverlay)
                {
                    string? hitBone = _vm.BonePoseController.TryPickBone(mousePx, _vm.Camera, vw, vh);
                    if (!string.IsNullOrEmpty(hitBone))
                    {
                        _vm.BonePoseController.SelectBone(hitBone);
                        _compassToolTip.IsOpen = false;
                        _vm.MarkDirty();
                        break;
                    }
                }

                var activeLattice = _vm.FindActiveMeshDeformEffect();
                if (activeLattice != null &&
                    _vm.LatticeController.TryBeginDrag(activeLattice, _vm.CurrentSnapshot, selected, _vm.Manipulator, mousePx, _vm.Camera, vw, vh, mods))
                {
                    _compassToolTip.IsOpen = false;
                    _vm.MarkDirty();
                    break;
                }

                if (_vm.HasSelectedModelPart && _vm.SelectedModelPartItem is IVideoItem partVi && !string.IsNullOrEmpty(_vm.SelectedModelPartKey) &&
                    _vm.PartManipulator.TryComputePartWorldObbAndGizmo(partVi, _vm.SelectedModelPartKey, _vm.CurrentSnapshot, _vm.Manipulator, _vm.Camera, _vm.Manipulator.Space, out _, out _, out _, out var pGizmo))
                {
                    var pHit = pGizmo.HitTest(mousePx, _vm.Manipulator.Mode, _vm.Camera, vw, vh);
                    if (pHit != GizmoHandle.None &&
                        _vm.CurrentSnapshot != null &&
                        _vm.PartManipulator.TryBeginGizmoDrag(pHit, mousePx, partVi, _vm.SelectedModelPartKey, _vm.CurrentSnapshot, _vm.Manipulator, _vm.Camera, vw, vh, pGizmo))
                    {
                        _compassToolTip.IsOpen = false;
                        _vm.MarkDirty();
                        break;
                    }
                }
                else if (_vm.Manipulator.TryComputeGizmo(selected, _vm.CurrentSnapshot, _vm.Camera, out var gizmo))
                {
                    var hit = gizmo.HitTest(mousePx, _vm.Manipulator.Mode, _vm.Camera, vw, vh);
                    if (hit != GizmoHandle.None &&
                        _vm.CurrentSnapshot != null &&
                        _vm.Manipulator.TryBeginDrag(hit, mousePx, selected, _vm.CurrentSnapshot, _vm.Camera, vw, vh, gizmo))
                    {
                        _compassToolTip.IsOpen = false;
                        _vm.MarkDirty();
                        break;
                    }
                }

                if (_vm.CurrentSnapshot != null)
                {
                    bool sameSpot = Math.Abs(pos.X - _lastPickPos.X) <= 5.0 && Math.Abs(pos.Y - _lastPickPos.Y) <= 5.0;
                    var picked = _vm.Manipulator.PickItemWithCycle(
                        mousePx, _vm.CurrentSnapshot, _vm.Camera, vw, vh,
                        _vm.RenderOptions.ShowLights, selected, sameSpot, out int hitIdx, out int totalHits);
                    _lastPickPos = pos;
                    if (picked != null)
                    {
                        if (totalHits > 1) _vm.SetOverlapPickHint(hitIdx, totalHits);
                        else _vm.ClearOverlapPickHint();
                        _vm.ClearSelectedModelPart();
                        _vm.SelectPickedItem(picked.Item, (mods & ModifierKeys.Control) != 0);
                        break;
                    }
                    _vm.ClearSelectedModelPart();
                    _vm.ClearOverlapPickHint();
                }

                _leftWasEmptySpace = true;
                break;
            }

            case ViewportD3D11Host.MouseEventKind.LeftUp:
            {
                if (_compassDownActive)
                {
                    var releasedTarget = _compassDownTarget;
                    bool wasOrbit = _isOrbitDragging;
                    _compassDownActive = false;
                    _compassDownTarget = AxisCompassTarget.None;
                    _isOrbitDragging = false;
                    _leftDownActive = false;
                    if (!wasOrbit && releasedTarget != AxisCompassTarget.None && releasedTarget != AxisCompassTarget.Background)
                    {
                        _vm.ApplyAxisCompassTarget(releasedTarget);
                    }
                    break;
                }

                if (_altLeftDownActive)
                {
                    bool wasClick = Math.Abs(pos.X - _leftDownPos.X) + Math.Abs(pos.Y - _leftDownPos.Y) < 4.0;
                    _altLeftDownActive = false;
                    _isOrbitDragging = false;
                    _leftDownActive = false;
                    if (wasClick && _vm.CurrentSnapshot != null)
                    {
                        ShowOverlapPickMenu(mousePx, vw, vh, (mods & ModifierKeys.Control) != 0);
                    }
                    break;
                }

                if (inEditMode)
                {
                    var session = _vm.EditSession;
                    if (session.IsGizmoDragging)
                    {
                        session.EndGizmoDrag();
                        _vm.MarkDirty();
                    }
                    else if (session.IsBoxSelecting)
                    {
                        session.EndBoxSelect(_vm.Camera, vw, vh, (mods & ModifierKeys.Shift) != 0);
                        _vm.MarkDirty();
                    }
                    else if (_leftDownActive && _leftWasEmptySpace && !_isOrbitDragging)
                    {
                        double moved = Math.Abs(pos.X - _leftDownPos.X) + Math.Abs(pos.Y - _leftDownPos.Y);
                        if (moved < 4.0 && (mods & ModifierKeys.Shift) == 0 && session.Selection.Vertices.Count > 0)
                        {
                            session.Selection.Clear();
                            _vm.MarkDirty();
                        }
                    }
                    _leftDownActive = false;
                    _isOrbitDragging = false;
                    break;
                }

                if (_vm.PartManipulator.IsGizmoDragging)
                {
                    if (_vm.PartManipulator.EndGizmoDrag(out _, out _, out _))
                        _vm.CommitPartTransformUndo();
                    _vm.MarkDirty();
                }
                else if (_vm.CameraPathController.IsDragging)
                {
                    _vm.CameraPathController.EndDrag(_vm.UndoRedoManager);
                    _vm.MarkDirty();
                }
                else if (_vm.BezierCurveController.IsDragging)
                {
                    _vm.BezierCurveController.EndDrag(_vm.UndoRedoManager);
                    _vm.MarkDirty();
                }
                else if (_vm.LatticeController.IsDragging)
                {
                    _vm.LatticeController.EndDrag(_vm.UndoRedoManager);
                    _vm.MarkDirty();
                }
                else if (_vm.RigEditController.IsPainting)
                {
                    _vm.RigEditController.EndPaintStroke();
                    _vm.MarkDirty();
                }
                else if (_vm.Manipulator.IsDragging)
                {
                    _vm.Manipulator.EndDrag(_vm.UndoRedoManager);
                    _vm.NotifyTransformPanelChanged();
                    _vm.MarkDirty();
                }
                else if (_leftDownActive && _leftWasEmptySpace && !_isOrbitDragging)
                {
                    double moved = Math.Abs(pos.X - _leftDownPos.X) + Math.Abs(pos.Y - _leftDownPos.Y);
                    if (moved < 4.0 && (mods & ModifierKeys.Control) == 0)
                    {
                        _vm.SelectPickedItem(null, false);
                        _vm.MarkDirty();
                    }
                }
                _leftDownActive = false;
                _isOrbitDragging = false;
                break;
            }

            case ViewportD3D11Host.MouseEventKind.RightDown:
            {
                ReturnFocusToViewport();
                _compassToolTip.IsOpen = false;
                if (_altLeftDownActive)
                {
                    bool wasClick = Math.Abs(pos.X - _leftDownPos.X) + Math.Abs(pos.Y - _leftDownPos.Y) < 4.0;
                    _altLeftDownActive = false;
                    _isOrbitDragging = false;
                    _leftDownActive = false;
                    if (wasClick && _vm.CurrentSnapshot != null)
                    {
                        ShowOverlapPickMenu(mousePx, vw, vh, (mods & ModifierKeys.Control) != 0);
                    }
                    break;
                }

                if (inEditMode)
                {
                    var session = _vm.EditSession;
                    if (session.ActiveModalOp == ModalOpKind.LoopCutSlide)
                    {
                        session.ConfirmModalOrLoopCut(zeroSlideIfLoopCut: true);
                        _vm.SyncMaterialPropertiesFromSession(rebuildSlots: true);
                        _vm.MarkDirty();
                        break;
                    }
                    if (session.IsModalOrLoopCut)
                    {
                        session.CancelModalOrLoopCut();
                        _vm.SyncMaterialPropertiesFromSession(rebuildSlots: true);
                        _vm.MarkDirty();
                        break;
                    }
                    if (session.IsGizmoDragging)
                    {
                        session.CancelGizmoDrag();
                        _vm.MarkDirty();
                        break;
                    }
                }
                if (!inEditMode && _vm.RigEditController.IsBoneModalActive)
                {
                    _vm.RigEditController.CancelBoneJointModal();
                    _vm.UpdateSelectionStatus();
                    _vm.MarkDirty();
                    break;
                }
                if (!inEditMode && _vm.BonePoseController.IsModalActive)
                {
                    _vm.BonePoseController.CancelModal();
                    _vm.UpdateSelectionStatus();
                    _vm.MarkDirty();
                    break;
                }
                if (!inEditMode && _vm.PartManipulator.IsModalActive)
                {
                    _vm.PartManipulator.CancelModal();
                    _vm.UpdateSelectionStatus();
                    _vm.MarkDirty();
                    break;
                }
                if (!inEditMode && _vm.Manipulator.IsModalActive)
                {
                    _vm.Manipulator.CancelModal();
                    _vm.NotifyTransformPanelChanged();
                    _vm.MarkDirty();
                    break;
                }
                if (_vm.PartManipulator.IsGizmoDragging)
                {
                    _vm.PartManipulator.CancelGizmoDrag();
                    _vm.MarkDirty();
                    break;
                }
                if (_vm.CameraPathController.IsDragging)
                {
                    _vm.CameraPathController.CancelDrag();
                    _vm.MarkDirty();
                    break;
                }
                if (_vm.BezierCurveController.IsDragging)
                {
                    _vm.BezierCurveController.CancelDrag();
                    _vm.MarkDirty();
                    break;
                }
                if (_vm.LatticeController.IsDragging)
                {
                    _vm.LatticeController.CancelDrag();
                    _vm.MarkDirty();
                    break;
                }
                if (_vm.Manipulator.IsDragging)
                {
                    _vm.Manipulator.CancelDrag();
                    _vm.NotifyTransformPanelChanged();
                    _vm.MarkDirty();
                    break;
                }
                _lastMousePos = pos;
                if ((mods & ModifierKeys.Alt) != 0) _isRollDragging = true;
                else if ((mods & ModifierKeys.Shift) != 0) _isPanDragging = true;
                else _isOrbitDragging = true;
                break;
            }

            case ViewportD3D11Host.MouseEventKind.RightUp:
                _isOrbitDragging = false;
                _isPanDragging = false;
                _isRollDragging = false;
                break;

            case ViewportD3D11Host.MouseEventKind.MiddleDown:
                ReturnFocusToViewport();
                _compassToolTip.IsOpen = false;
                _lastMousePos = pos;
                if ((mods & ModifierKeys.Shift) != 0) _isOrbitDragging = true;
                else _isPanDragging = true;
                break;

            case ViewportD3D11Host.MouseEventKind.MiddleUp:
                _isPanDragging = false;
                _isOrbitDragging = false;
                break;

            case ViewportD3D11Host.MouseEventKind.Move:
            {
                float dx = (float)(pos.X - _lastMousePos.X);
                float dy = (float)(pos.Y - _lastMousePos.Y);
                _lastMousePos = pos;

                if (_compassDownActive)
                {
                    double moved = Math.Abs(pos.X - _leftDownPos.X) + Math.Abs(pos.Y - _leftDownPos.Y);
                    if (moved >= 3.0)
                    {
                        _isOrbitDragging = true;
                        _compassDownTarget = AxisCompassTarget.None;
                        _vm.Camera.Orbit(dx, dy);
                        _vm.MarkDirty();
                    }
                    break;
                }

                if (_isRollDragging)
                {
                    _vm.Camera.AddRoll(dx);
                    _vm.MarkDirty();
                    break;
                }
                if (_isOrbitDragging)
                {
                    _vm.Camera.Orbit(dx, dy);
                    _vm.MarkDirty();
                    break;
                }
                if (_isPanDragging)
                {
                    _vm.Camera.Pan(dx, dy, vw, vh);
                    _vm.MarkDirty();
                    break;
                }

                if (_altLeftDownActive)
                {
                    bool wasClick = Math.Abs(pos.X - _leftDownPos.X) + Math.Abs(pos.Y - _leftDownPos.Y) < 4.0;
                    _altLeftDownActive = false;
                    _isOrbitDragging = false;
                    _leftDownActive = false;
                    if (wasClick && _vm.CurrentSnapshot != null)
                    {
                        ShowOverlapPickMenu(mousePx, vw, vh, (mods & ModifierKeys.Control) != 0);
                    }
                    break;
                }

                if (inEditMode)
                {
                    var session = _vm.EditSession;
                    if (session.ActiveModalOp is ModalOpKind.LoopCutPickRing or ModalOpKind.LoopCutSlide)
                    {
                        session.UpdateLoopCutHover(mousePx, _vm.Camera, vw, vh);
                        _vm.MarkDirty();
                        break;
                    }
                    if (session.IsModalOrLoopCut)
                    {
                        session.UpdateModalTransform(mousePx, _vm.Camera, vw, vh, mods);
                        _vm.MarkDirty();
                        break;
                    }
                    if (session.IsGizmoDragging)
                    {
                        session.UpdateGizmoDrag(mousePx, _vm.Camera, vw, vh, mods);
                        _vm.MarkDirty();
                        break;
                    }
                    if (_leftDownActive && _leftWasEmptySpace)
                    {
                        double moved = Math.Abs(pos.X - _leftDownPos.X) + Math.Abs(pos.Y - _leftDownPos.Y);
                        if (!session.IsBoxSelecting && moved >= 4.0)
                        {
                            session.BeginBoxSelect(new Vector2((float)_leftDownPos.X, (float)_leftDownPos.Y));
                        }
                        if (session.IsBoxSelecting)
                        {
                            session.UpdateBoxSelect(mousePx);
                            _vm.MarkDirty();
                        }
                        break;
                    }
                }
                else
                {
                    if (_vm.CameraPathController.IsDragging)
                    {
                        _vm.CameraPathController.UpdateDrag(mousePx, _vm.Camera, vw, vh, mods);
                        _vm.MarkDirty();
                        break;
                    }
                    if (_vm.BezierCurveController.IsDragging)
                    {
                        _vm.BezierCurveController.UpdateDrag(mousePx, _vm.Camera, vw, vh, mods);
                        _vm.MarkDirty();
                        break;
                    }
                    if (_vm.LatticeController.IsDragging)
                    {
                        _vm.LatticeController.UpdateDrag(mousePx, _vm.Camera, vw, vh, mods);
                        _vm.MarkDirty();
                        break;
                    }
                    if (_vm.RigEditController.IsBoneModalActive)
                    {
                        _vm.RigEditController.UpdateBoneJointModal(mousePx, _vm.Camera, (mods & ModifierKeys.Shift) != 0, vh);
                        _vm.UpdateSelectionStatus();
                        _vm.MarkDirty();
                        break;
                    }
                    if (IsRigEditTabActive() && _vm.RigEditController.SubMode == Rigging.RigEditSubMode.WeightPaint)
                    {
                        var rc = _vm.RigEditController;
                        rc.LastCursorPx = mousePx;
                        rc.IsCursorInViewport = true;
                        if (rc.IsPainting && rc.LastModelVertices != null && rc.LastEffectiveSkeleton != null)
                        {
                            rc.TryPaintAtScreenPoint(mousePx, _vm.Camera, vw, vh, rc.LastModelVertices, rc.LastModelIndices, rc.LastEffectiveSkeleton, rc.LastModelWorld);
                        }
                        _vm.MarkDirty();
                        if (rc.IsPainting) break;
                    }
                    if (_vm.BonePoseController.IsModalActive)
                    {
                        _vm.BonePoseController.UpdateModal(mousePx, _vm.Camera, (mods & ModifierKeys.Shift) != 0, vh);
                        _vm.UpdateSelectionStatus();
                        _vm.MarkDirty();
                        break;
                    }
                    if (_vm.PartManipulator.IsModalActive)
                    {
                        _vm.PartManipulator.UpdateModal(mousePx, _vm.Camera, vw, vh, mods);
                        _vm.UpdateSelectionStatus();
                        _vm.MarkDirty();
                        break;
                    }
                    if (_vm.PartManipulator.IsGizmoDragging)
                    {
                        _vm.PartManipulator.UpdateGizmoDrag(mousePx, _vm.Camera, vw, vh, mods);
                        _vm.UpdateSelectionStatus();
                        _vm.MarkDirty();
                        break;
                    }
                    if (_vm.Manipulator.IsModalActive)
                    {
                        _vm.Manipulator.UpdateModal(mousePx, _vm.Camera, vw, vh, mods);
                        _vm.NotifyTransformPanelChanged();
                        _vm.MarkDirty();
                        break;
                    }
                    if (_vm.Manipulator.IsDragging)
                    {
                        _vm.Manipulator.UpdateDrag(mousePx, _vm.Camera, vw, vh, mods);
                        _vm.NotifyTransformPanelChanged();
                        _vm.MarkDirty();
                        break;
                    }

                    // 空白ドラッグで自動的に回転（誤選択・誤移動なし）
                    if (_leftDownActive && _leftWasEmptySpace)
                    {
                        double moved = Math.Abs(pos.X - _leftDownPos.X) + Math.Abs(pos.Y - _leftDownPos.Y);
                        if (moved >= 4.0)
                        {
                            _isOrbitDragging = true;
                            _vm.Camera.Orbit(dx, dy);
                            _vm.MarkDirty();
                        }
                        break;
                    }
                }

                // X-Ray bone hover highlight in Bone Pose sub-tab
                if (!inEditMode && _vm.IsRigAnimWorkspace && _vm.IsBonePoseSubTabActive && _vm.BonePoseController.ShowBonesOverlay)
                {
                    if (_vm.BonePoseController.UpdateHover(mousePx, _vm.Camera, vw, vh))
                        _vm.MarkDirty();
                }

                // 右上 3D コンパス ホバー判定
                AxisCompassTarget compassHover = _vm.RenderOptions.ShowAxisCompass
                    ? AxisCompassGizmo.HitTest(mousePx, _vm.Camera.GetViewMatrix(), vw, vh, dpi, _vm.UseBlenderAxis)
                    : AxisCompassTarget.None;

                if (compassHover != AxisCompassTarget.None)
                {
                    bool changed = false;
                    if (_vm.RenderOptions.HoveredCompassTarget != compassHover)
                    {
                        _vm.RenderOptions.HoveredCompassTarget = compassHover;
                        changed = true;
                    }
                    if (_vm.Manipulator.HoveredHandle != GizmoHandle.None)
                    {
                        _vm.Manipulator.HoveredHandle = GizmoHandle.None;
                        changed = true;
                    }
                    if (inEditMode && _vm.EditSession.HoveredGizmoHandle != GizmoHandle.None)
                    {
                        _vm.EditSession.HoveredGizmoHandle = GizmoHandle.None;
                        changed = true;
                    }

                    string tip = AxisCompassGizmo.GetTooltipText(compassHover, _vm.UseBlenderAxis);
                    if (!string.IsNullOrEmpty(tip))
                    {
                        double dipX = pos.X / Math.Max(0.5, _host.DpiScaleX);
                        double dipY = pos.Y / Math.Max(0.5, _host.DpiScaleY);
                        double maxDipX = Math.Max(4.0, ViewportContainer.ActualWidth - 160.0);
                        _compassToolTip.Content = tip;
                        _compassToolTip.HorizontalOffset = Math.Clamp(dipX - 85.0, 4.0, maxDipX);
                        _compassToolTip.VerticalOffset = Math.Max(4.0, dipY + 18.0);
                        if (!_compassToolTip.IsOpen) _compassToolTip.IsOpen = true;
                    }

                    if (changed) _vm.MarkDirty();
                    break;
                }

                if (_vm.RenderOptions.HoveredCompassTarget != AxisCompassTarget.None || _compassToolTip.IsOpen)
                {
                    _vm.RenderOptions.HoveredCompassTarget = AxisCompassTarget.None;
                    _compassToolTip.IsOpen = false;
                    _vm.MarkDirty();
                }

                // ホバー強調判定
                if (_altLeftDownActive)
                {
                    bool wasClick = Math.Abs(pos.X - _leftDownPos.X) + Math.Abs(pos.Y - _leftDownPos.Y) < 4.0;
                    _altLeftDownActive = false;
                    _isOrbitDragging = false;
                    _leftDownActive = false;
                    if (wasClick && _vm.CurrentSnapshot != null)
                    {
                        ShowOverlapPickMenu(mousePx, vw, vh, (mods & ModifierKeys.Control) != 0);
                    }
                    break;
                }

                if (inEditMode)
                {
                    GizmoHandle newHover = GizmoHandle.None;
                    if (_vm.EditSession.TryComputeEditGizmo(_vm.Camera, _vm.Manipulator.Space, out var eg))
                    {
                        newHover = eg.HitTest(mousePx, _vm.EditSession.EditGizmoMode, _vm.Camera, vw, vh);
                    }
                    if (newHover != _vm.EditSession.HoveredGizmoHandle)
                    {
                        _vm.EditSession.HoveredGizmoHandle = newHover;
                        _vm.MarkDirty();
                    }
                }
                else
                {
                    var selected = _vm.GetSelectedVideoItems();
                    bool cpHoverChanged = _vm.CameraPathController.UpdateHover(_vm.FindActiveCameraPathEffect(), mousePx, _vm.Camera, vw, vh);
                    bool bzHoverChanged = _vm.BezierCurveController.UpdateHover(_vm.FindActiveBezierCurveParameter(), _vm.CurrentSnapshot, selected, _vm.Manipulator, mousePx, _vm.Camera, vw, vh);
                    bool ltHoverChanged = _vm.LatticeController.UpdateHover(_vm.FindActiveMeshDeformEffect(), _vm.CurrentSnapshot, selected, _vm.Manipulator, mousePx, _vm.Camera, vw, vh);

                    GizmoHandle newHover = GizmoHandle.None;
                    if (_vm.HasSelectedModelPart && _vm.SelectedModelPartItem is IVideoItem hPartVi && !string.IsNullOrEmpty(_vm.SelectedModelPartKey) &&
                        _vm.PartManipulator.TryComputePartWorldObbAndGizmo(hPartVi, _vm.SelectedModelPartKey, _vm.CurrentSnapshot, _vm.Manipulator, _vm.Camera, _vm.Manipulator.Space, out _, out _, out _, out var hpGizmo))
                    {
                        var hp = hpGizmo.HitTest(mousePx, _vm.Manipulator.Mode, _vm.Camera, vw, vh);
                        if (hp != _vm.PartManipulator.HoveredHandle)
                        {
                            _vm.PartManipulator.HoveredHandle = hp;
                            _vm.MarkDirty();
                        }
                    }
                    else if (_vm.CameraPathController.HoveredHandle.Kind == CameraPathHandleKind.None &&
                        _vm.BezierCurveController.HoveredHandle.Kind == BezierHandleKind.None &&
                        _vm.LatticeController.HoveredPointIndex < 0 &&
                        _vm.Manipulator.TryComputeGizmo(selected, _vm.CurrentSnapshot, _vm.Camera, out var gizmo))
                    {
                        newHover = gizmo.HitTest(mousePx, _vm.Manipulator.Mode, _vm.Camera, vw, vh);
                    }
                    if (newHover != _vm.Manipulator.HoveredHandle || cpHoverChanged || bzHoverChanged || ltHoverChanged)
                    {
                        _vm.Manipulator.HoveredHandle = newHover;
                        _vm.MarkDirty();
                    }
                }
                break;
            }

            case ViewportD3D11Host.MouseEventKind.Wheel:
                _compassToolTip.IsOpen = false;
                if (inEditMode && _vm.EditSession.ActiveModalOp == ModalOpKind.LoopCutPickRing)
                {
                    _vm.EditSession.AdjustLoopCutCount(delta > 0 ? 1 : -1);
                    _vm.MarkDirty();
                    break;
                }
                if ((mods & ModifierKeys.Shift) != 0)
                    _vm.Camera.AddRoll(delta * 0.1f);
                else
                    _vm.Camera.Zoom(delta);
                _vm.MarkDirty();
                break;

            case ViewportD3D11Host.MouseEventKind.Leave:
            {
                bool dirty = false;
                _compassToolTip.IsOpen = false;
                if (_vm.RenderOptions.HoveredCompassTarget != AxisCompassTarget.None)
                {
                    _vm.RenderOptions.HoveredCompassTarget = AxisCompassTarget.None;
                    dirty = true;
                }
                if (_vm.Manipulator.HoveredHandle != GizmoHandle.None && !_vm.Manipulator.IsDragging)
                {
                    _vm.Manipulator.HoveredHandle = GizmoHandle.None;
                    dirty = true;
                }
                if (inEditMode && _vm.EditSession.HoveredGizmoHandle != GizmoHandle.None && !_vm.EditSession.IsGizmoDragging)
                {
                    _vm.EditSession.HoveredGizmoHandle = GizmoHandle.None;
                    dirty = true;
                }
                if (_vm.RigEditController.IsCursorInViewport)
                {
                    _vm.RigEditController.IsCursorInViewport = false;
                    dirty = true;
                }
                if (dirty) _vm.MarkDirty();
                break;
            }
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (OutlinerPanelControl.IsKeyboardFocusWithin)
            return;

        if (IsOwnTextInputFocused(e.OriginalSource as DependencyObject))
        {
            if (e.Key is Key.Enter or Key.Return or Key.Escape)
            {
                var numSlider = FindAncestor<Controls.NumericTextBoxSlider>(
                    (e.OriginalSource as DependencyObject) ?? (Keyboard.FocusedElement as DependencyObject));
                if (numSlider != null)
                {
                    if (e.Key == Key.Escape) numSlider.CancelTextEdit();
                    else
                    {
                        numSlider.CommitTextEdit();
                        _vm?.CommitTransformUndoIfDirty();
                    }
                }
                ReturnFocusToViewport();
                e.Handled = true;
            }
            return;
        }

        var key = e.Key == Key.ImeProcessed
            ? e.ImeProcessedKey
            : (e.Key == Key.System ? e.SystemKey : e.Key);
        var mods = Keyboard.Modifiers;

        if (_vm is { IsShadingWorkspace: true } && _vm.EditSession.IsActive &&
            (NodeEditorControl.IsKeyboardFocusWithin || NodeEditorControl.IsMouseOver))
        {
            bool ctrl = (mods & ModifierKeys.Control) != 0;
            bool alt = (mods & ModifierKeys.Alt) != 0;
            bool shift = (mods & ModifierKeys.Shift) != 0;
            if (shift && !ctrl && !alt && key == Key.A)
            {
                NodeEditorControl.OpenAddNodeMenuAtCursor();
                e.Handled = true;
                return;
            }
            if (!ctrl && !alt && key is Key.Delete or Key.X)
            {
                NodeEditorControl.DeleteSelectedNode();
                e.Handled = true;
                return;
            }
        }

        if (_vm is { IsGeometryNodesWorkspace: true } &&
            (GeometryNodeEditorControl.IsKeyboardFocusWithin || GeometryNodeEditorControl.IsMouseOver) &&
            Keyboard.FocusedElement is not TextBoxBase)
        {
            bool ctrl = (mods & ModifierKeys.Control) != 0;
            bool alt = (mods & ModifierKeys.Alt) != 0;
            bool shift = (mods & ModifierKeys.Shift) != 0;
            if (shift && !ctrl && !alt && key == Key.A)
            {
                GeometryNodeEditorControl.OpenAddNodeMenuAtCursor();
                e.Handled = true;
                return;
            }
            if (!ctrl && !alt && key is Key.Delete or Key.X)
            {
                GeometryNodeEditorControl.DeleteSelectedNodes();
                e.Handled = true;
                return;
            }
        }

        if (HandleShortcut(key, mods))
        {
            e.Handled = true;
            return;
        }

        if ((_vm is { IsModelEditMode: true } || _vm is { Manipulator.IsModalActive: true } || _vm is { PartManipulator.IsModalActive: true } || _vm is { BonePoseController.IsModalActive: true }) &&
            (mods & (ModifierKeys.Control | ModifierKeys.Alt)) == 0 &&
            ((key >= Key.A && key <= Key.Z) || (key >= Key.D0 && key <= Key.D9) ||
             key is Key.Tab or Key.Enter or Key.Return or Key.Escape or Key.Space))
        {
            e.Handled = true;
        }
    }

    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (IsOwnTextInputFocused(e.OriginalSource as DependencyObject))
            return;

        if ((_vm is { IsModelEditMode: true } || _vm is { Manipulator.IsModalActive: true } || _vm is { PartManipulator.IsModalActive: true } || _vm is { BonePoseController.IsModalActive: true }) &&
            (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0)
        {
            var key = e.Key == Key.ImeProcessed
                ? e.ImeProcessedKey
                : (e.Key == Key.System ? e.SystemKey : e.Key);
            if ((key >= Key.A && key <= Key.Z) || (key >= Key.D0 && key <= Key.D9) ||
                key is Key.Tab or Key.Enter or Key.Return or Key.Escape or Key.Space or Key.Delete)
            {
                e.Handled = true;
            }
        }
    }

    private void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (IsOwnTextInputFocused(e.OriginalSource as DependencyObject))
            return;

        if (_vm is { IsModelEditMode: true } || _vm is { Manipulator.IsModalActive: true } || _vm is { PartManipulator.IsModalActive: true } || _vm is { BonePoseController.IsModalActive: true })
            e.Handled = true;
    }

    private void OnTextInput(object sender, TextCompositionEventArgs e)
    {
        if (IsOwnTextInputFocused(e.OriginalSource as DependencyObject))
            return;

        if (_vm is { IsModelEditMode: true } || _vm is { Manipulator.IsModalActive: true } || _vm is { PartManipulator.IsModalActive: true } || _vm is { BonePoseController.IsModalActive: true })
            e.Handled = true;
    }

    private void OnHostKeyAction(Key key, ModifierKeys mods)
    {
        HandleShortcut(key, mods);
    }

    private bool HandleShortcut(Key key, ModifierKeys mods)
    {
        if (_vm == null) return false;

        // Alt キー併用時の System キー実キー取得
        if (key == Key.System) return false;

        bool ctrl = (mods & ModifierKeys.Control) != 0;
        bool shift = (mods & ModifierKeys.Shift) != 0;
        bool alt = (mods & ModifierKeys.Alt) != 0;

        float vw = Math.Max(1f, _host?.PixelWidth ?? 1280f);
        float vh = Math.Max(1f, _host?.PixelHeight ?? 720f);
        var mousePx = new Vector2((float)_lastMousePos.X, (float)_lastMousePos.Y);

        // 編集モード / オブジェクトモード共通ショートカット
        if (_vm.IsLayoutWorkspace && key == Key.Tab && !ctrl && !alt && !shift)
        {
            _vm.IsModelEditMode = !_vm.IsModelEditMode;
            if (_vm.IsModelEditMode)
                ReturnFocusToViewport();
            return true;
        }

        if (_vm.IsLayoutWorkspace && key == Key.Tab && shift && !ctrl && !alt)
        {
            _vm.IsSnapEnabled = !_vm.IsSnapEnabled;
            return true;
        }

        if (alt && !ctrl && !shift && key == Key.Z)
        {
            _vm.IsXRayEnabled = !_vm.IsXRayEnabled;
            return true;
        }

        if (shift && !ctrl && !alt && key == Key.Z)
        {
            _vm.ToggleWireframeMode();
            return true;
        }

        // Rig Edit shortcuts in Rig & Anim -> Rig Edit sub-tab (Phase 15)
        if (IsRigEditTabActive())
        {
            var rc = _vm.RigEditController;
            if (rc.IsBoneModalActive)
            {
                if (!ctrl && !alt)
                {
                    if (key == Key.X) { rc.CycleAxisLock(Rigging.BoneAxisLock.X); rc.ReapplyBoneJointModal(_vm.Camera, shift, GetCurrentViewportHeightPx()); _vm.UpdateSelectionStatus(); _vm.MarkDirty(); return true; }
                    if (key == Key.Y) { rc.CycleAxisLock(Rigging.BoneAxisLock.Y); rc.ReapplyBoneJointModal(_vm.Camera, shift, GetCurrentViewportHeightPx()); _vm.UpdateSelectionStatus(); _vm.MarkDirty(); return true; }
                    if (key == Key.Z) { rc.CycleAxisLock(Rigging.BoneAxisLock.Z); rc.ReapplyBoneJointModal(_vm.Camera, shift, GetCurrentViewportHeightPx()); _vm.UpdateSelectionStatus(); _vm.MarkDirty(); return true; }
                    if (key is Key.Enter or Key.Return) { rc.CommitBoneJointModal(); _vm.UpdateSelectionStatus(); _vm.MarkDirty(); return true; }
                    if (key == Key.Escape) { rc.CancelBoneJointModal(); _vm.UpdateSelectionStatus(); _vm.MarkDirty(); return true; }
                    if (rc.TryHandleNumericKey(key)) { rc.ReapplyBoneJointModal(_vm.Camera, shift, GetCurrentViewportHeightPx()); _vm.UpdateSelectionStatus(); _vm.MarkDirty(); return true; }
                }
                return true;
            }
            if (rc.SubMode == Rigging.RigEditSubMode.BoneEdit && !ctrl && !alt)
            {
                if (key == Key.G && !string.IsNullOrEmpty(rc.SelectedBoneName) && rc.BeginBoneJointModal(GetCurrentViewportMousePx()))
                {
                    ReturnFocusToViewport();
                    _vm.UpdateSelectionStatus();
                    _vm.MarkDirty();
                    return true;
                }
                if (key == Key.E && !string.IsNullOrEmpty(rc.SelectedBoneName))
                {
                    _vm.ExtrudeSelectedCustomBone();
                    return true;
                }
                if (key is Key.Delete or Key.X && !string.IsNullOrEmpty(rc.SelectedBoneName))
                {
                    _vm.DeleteSelectedCustomBone();
                    return true;
                }
            }
        }

        // Bone pose shortcuts in Rig & Anim -> Bone Pose sub-tab
        if (IsBonePoseTabActive())
        {
            var bc = _vm.BonePoseController;
            if (bc.IsModalActive)
            {
                if (!ctrl && !alt)
                {
                    if (key == Key.X) { bc.CycleAxisLock(Rigging.BoneAxisLock.X); bc.ReapplyModal(_vm.Camera, shift, GetCurrentViewportHeightPx()); _vm.UpdateSelectionStatus(); _vm.MarkDirty(); return true; }
                    if (key == Key.Y) { bc.CycleAxisLock(Rigging.BoneAxisLock.Y); bc.ReapplyModal(_vm.Camera, shift, GetCurrentViewportHeightPx()); _vm.UpdateSelectionStatus(); _vm.MarkDirty(); return true; }
                    if (key == Key.Z) { bc.CycleAxisLock(Rigging.BoneAxisLock.Z); bc.ReapplyModal(_vm.Camera, shift, GetCurrentViewportHeightPx()); _vm.UpdateSelectionStatus(); _vm.MarkDirty(); return true; }
                    if (key == Key.R && bc.ModalMode != Rigging.BoneModalMode.Rotate && !string.IsNullOrEmpty(bc.SelectedBoneName))
                    {
                        bc.CancelModal();
                        var curPose = _vm.GetCurrentBoneLocalPoseOrIdentity(bc.SelectedBoneName);
                        if (bc.BeginModal(Rigging.BoneModalMode.Rotate, GetCurrentViewportMousePx(), curPose))
                            _vm.UpdateSelectionStatus();
                        _vm.MarkDirty();
                        return true;
                    }
                    if (key == Key.G && bc.ModalMode != Rigging.BoneModalMode.Move && !string.IsNullOrEmpty(bc.SelectedBoneName))
                    {
                        bc.CancelModal();
                        var curPose = _vm.GetCurrentBoneLocalPoseOrIdentity(bc.SelectedBoneName);
                        if (bc.BeginModal(Rigging.BoneModalMode.Move, GetCurrentViewportMousePx(), curPose))
                            _vm.UpdateSelectionStatus();
                        _vm.MarkDirty();
                        return true;
                    }
                    if (key is Key.Enter or Key.Return) { bc.CommitModal(); _vm.UpdateSelectionStatus(); _vm.MarkDirty(); return true; }
                    if (key == Key.Escape) { bc.CancelModal(); _vm.UpdateSelectionStatus(); _vm.MarkDirty(); return true; }
                    if (bc.TryHandleModalNumericKey(key)) { bc.ReapplyModal(_vm.Camera, shift, GetCurrentViewportHeightPx()); _vm.UpdateSelectionStatus(); _vm.MarkDirty(); return true; }
                }
                return true;
            }
            else if (!string.IsNullOrEmpty(bc.SelectedBoneName))
            {
                if (alt && !ctrl && !shift)
                {
                    if (key == Key.R) { _vm.ResetBoneRotationOnly(bc.SelectedBoneName); return true; }
                    if (key == Key.G) { _vm.ResetBonePositionOnly(bc.SelectedBoneName); return true; }
                }
                if (!ctrl && !alt)
                {
                    if (key == Key.R)
                    {
                        var curR = _vm.GetCurrentBoneLocalPoseOrIdentity(bc.SelectedBoneName);
                        if (bc.BeginModal(Rigging.BoneModalMode.Rotate, GetCurrentViewportMousePx(), curR))
                        {
                            ReturnFocusToViewport();
                            _vm.UpdateSelectionStatus();
                            _vm.MarkDirty();
                            return true;
                        }
                    }
                    if (key == Key.G)
                    {
                        var curG = _vm.GetCurrentBoneLocalPoseOrIdentity(bc.SelectedBoneName);
                        if (bc.BeginModal(Rigging.BoneModalMode.Move, GetCurrentViewportMousePx(), curG))
                        {
                            ReturnFocusToViewport();
                            _vm.UpdateSelectionStatus();
                            _vm.MarkDirty();
                            return true;
                        }
                    }
                    if (key == Key.I)
                    {
                        var curI = _vm.GetCurrentBoneLocalPoseOrIdentity(bc.SelectedBoneName);
                        _vm.CommitBonePoseDirect(
                            bc.SelectedBoneName,
                            curI.HasPosition ? curI.PositionDelta : Vector3.Zero,
                            curI.HasRotation ? curI.RotationDelta : Quaternion.Identity,
                            forceKeyframe: true);
                        return true;
                    }
                }
            }
        }

        bool inAnyModal = (_vm.IsModelEditMode && _vm.EditSession.IsActive && _vm.EditSession.IsModalOrLoopCut)
                       || (!_vm.IsModelEditMode && (_vm.Manipulator.IsModalActive || _vm.PartManipulator.IsModalActive));
        if (_vm.IsLayoutWorkspace && !inAnyModal && !ctrl && !alt && !shift && key == Key.N)
        {
            _vm.IsTransformPanelOpen = !_vm.IsTransformPanelOpen;
            return true;
        }

        if (ctrl && !alt)
        {
            if (key == Key.J && !shift && !_vm.IsModelEditMode && _vm.IsLayoutWorkspace && !inAnyModal)
            {
                if (_vm.JoinSelectedModels()) return true;
            }
            if (key == Key.Z)
            {
                if (shift) _vm.TryRedo();
                else _vm.TryUndo();
                return true;
            }
            if (key == Key.Y) { _vm.TryRedo(); return true; }
            if (key == Key.NumPad1) { _vm.ApplyPreset(ViewportCameraPreset.Back); return true; }
            if (key == Key.NumPad3) { _vm.ApplyPreset(ViewportCameraPreset.Left); return true; }
            if (key == Key.NumPad7) { _vm.ApplyPreset(ViewportCameraPreset.Bottom); return true; }
        }

        if (!ctrl && !alt)
        {
            switch (key)
            {
                case Key.NumPad0: _vm.MatchYmmCamera(); return true;
                case Key.NumPad1: _vm.ApplyPreset(ViewportCameraPreset.Front); return true;
                case Key.NumPad3: _vm.ApplyPreset(ViewportCameraPreset.Right); return true;
                case Key.NumPad7: _vm.ApplyPreset(ViewportCameraPreset.Top); return true;
                case Key.NumPad5: _vm.ToggleProjection(); return true;
            }
        }

        // ── モデル編集モード中の Blender 風ショートカット ──
        if (_vm.IsModelEditMode && _vm.EditSession.IsActive)
        {
            var session = _vm.EditSession;

            // モーダル移動・回転・拡大縮小中
            if (session.ActiveModalOp is ModalOpKind.Grab or ModalOpKind.Rotate or ModalOpKind.Scale)
            {
                if (!ctrl && !alt)
                {
                    if (key == Key.X)
                    {
                        session.ToggleAxisConstraint(AxisConstraintMode.X, shift);
                        session.ReapplyModalAfterConstraintOrNumeric(_vm.Camera, vw, vh, mods);
                        _vm.MarkDirty();
                        return true;
                    }
                    if (key == Key.Y)
                    {
                        session.ToggleAxisConstraint(AxisConstraintMode.Y, shift);
                        session.ReapplyModalAfterConstraintOrNumeric(_vm.Camera, vw, vh, mods);
                        _vm.MarkDirty();
                        return true;
                    }
                    if (key == Key.Z)
                    {
                        session.ToggleAxisConstraint(AxisConstraintMode.Z, shift);
                        session.ReapplyModalAfterConstraintOrNumeric(_vm.Camera, vw, vh, mods);
                        _vm.MarkDirty();
                        return true;
                    }
                    if (key == Key.Enter || key == Key.Return)
                    {
                        session.ConfirmModalOrLoopCut();
                        _vm.SyncMaterialPropertiesFromSession(rebuildSlots: true);
                        _vm.MarkDirty();
                        return true;
                    }
                    if (key == Key.Escape)
                    {
                        session.CancelModalOrLoopCut();
                        _vm.SyncMaterialPropertiesFromSession(rebuildSlots: true);
                        _vm.MarkDirty();
                        return true;
                    }
                    if (session.TryHandleModalNumericKey(key))
                    {
                        session.ReapplyModalAfterConstraintOrNumeric(_vm.Camera, vw, vh, mods);
                        _vm.MarkDirty();
                        return true;
                    }
                }
                return true;
            }

            // ループカットモード中
            if (session.ActiveModalOp is ModalOpKind.LoopCutPickRing or ModalOpKind.LoopCutSlide)
            {
                if (key == Key.Escape)
                {
                    session.CancelModalOrLoopCut();
                    _vm.SyncMaterialPropertiesFromSession(rebuildSlots: true);
                    _vm.MarkDirty();
                    return true;
                }
                if (key == Key.Enter || key == Key.Return)
                {
                    session.ConfirmModalOrLoopCut();
                    _vm.SyncMaterialPropertiesFromSession(rebuildSlots: true);
                    _vm.MarkDirty();
                    return true;
                }
                if (key == Key.OemPlus || key == Key.Add)
                {
                    session.AdjustLoopCutCount(+1);
                    _vm.MarkDirty();
                    return true;
                }
                if (key == Key.OemMinus || key == Key.Subtract)
                {
                    session.AdjustLoopCutCount(-1);
                    _vm.MarkDirty();
                    return true;
                }
                return true;
            }

            // Ctrl 併用編集操作
            if (ctrl && !alt)
            {
                if (key == Key.R)
                {
                    session.BeginLoopCutMode(mousePx, _vm.Camera, vw, vh);
                    ReturnFocusToViewport();
                    _vm.MarkDirty();
                    return true;
                }
                if (key == Key.I)
                {
                    session.InvertSelection();
                    _vm.MarkDirty();
                    return true;
                }
                return false;
            }

            // Alt 併用編集操作
            if (alt && !ctrl)
            {
                if (key == Key.A)
                {
                    session.Selection.Clear();
                    _vm.MarkDirty();
                    return true;
                }
                if (key == Key.Z)
                {
                    _vm.IsXRayEnabled = !_vm.IsXRayEnabled;
                    return true;
                }
                return false;
            }

            // Shift+A: プリミティブ/頂点追加メニュー
            if (shift && !ctrl && !alt && key == Key.A)
            {
                _addMeshMenu.PlacementTarget = ViewportContainer;
                _addMeshMenu.Placement = PlacementMode.MousePoint;
                _addMeshMenu.IsOpen = true;
                return true;
            }

            if (!ctrl && !alt)
            {
                switch (key)
                {
                    case Key.D1: _vm.CurrentMeshSelectMode = MeshSelectMode.Vertex; return true;
                    case Key.D2: _vm.CurrentMeshSelectMode = MeshSelectMode.Edge; return true;
                    case Key.D3: _vm.CurrentMeshSelectMode = MeshSelectMode.Face; return true;
                    case Key.A:
                        session.ToggleSelectAll();
                        _vm.MarkDirty();
                        return true;
                    case Key.L:
                        session.SelectLinked();
                        _vm.MarkDirty();
                        return true;
                    case Key.G:
                        session.TryBeginModalTransform(ModalOpKind.Grab, mousePx);
                        ReturnFocusToViewport();
                        _vm.MarkDirty();
                        return true;
                    case Key.R:
                        session.TryBeginModalTransform(ModalOpKind.Rotate, mousePx);
                        ReturnFocusToViewport();
                        _vm.MarkDirty();
                        return true;
                    case Key.S:
                        session.TryBeginModalTransform(ModalOpKind.Scale, mousePx);
                        ReturnFocusToViewport();
                        _vm.MarkDirty();
                        return true;
                    case Key.E:
                        if (session.ExtrudeAndBeginMove(mousePx))
                        {
                            _vm.SyncMaterialPropertiesFromSession(rebuildSlots: true);
                        }
                        ReturnFocusToViewport();
                        _vm.MarkDirty();
                        return true;
                    case Key.F:
                        if (session.MakeEdgeOrFace(_vm.Camera))
                        {
                            _vm.SyncMaterialPropertiesFromSession(rebuildSlots: true);
                        }
                        _vm.MarkDirty();
                        return true;
                    case Key.X:
                    case Key.Delete:
                        _deleteMeshMenu.PlacementTarget = ViewportContainer;
                        _deleteMeshMenu.Placement = PlacementMode.MousePoint;
                        _deleteMeshMenu.IsOpen = true;
                        return true;
                    case Key.Q:
                        _vm.ToggleSpace();
                        return true;
                    case Key.OemPeriod:
                    case Key.Decimal:
                        _vm.FocusSelected();
                        return true;
                    case Key.Escape:
                        if (session.IsGizmoDragging)
                        {
                            session.CancelGizmoDrag();
                            _vm.MarkDirty();
                            return true;
                        }
                        return false;
                }
            }

            return false;
        }

        // ── サブパーツ単体操作 (オブジェクトモードのまま G/R/S) ──
        if (_vm.PartManipulator.IsModalActive)
        {
            if (!ctrl && !alt)
            {
                if (key == Key.X) { _vm.PartManipulator.ToggleAxisConstraint(AxisConstraintMode.X, shift); _vm.PartManipulator.ReapplyModal(_vm.Camera, vw, vh, mods); _vm.UpdateSelectionStatus(); _vm.MarkDirty(); return true; }
                if (key == Key.Y) { _vm.PartManipulator.ToggleAxisConstraint(AxisConstraintMode.Y, shift); _vm.PartManipulator.ReapplyModal(_vm.Camera, vw, vh, mods); _vm.UpdateSelectionStatus(); _vm.MarkDirty(); return true; }
                if (key == Key.Z) { _vm.PartManipulator.ToggleAxisConstraint(AxisConstraintMode.Z, shift); _vm.PartManipulator.ReapplyModal(_vm.Camera, vw, vh, mods); _vm.UpdateSelectionStatus(); _vm.MarkDirty(); return true; }
                if (!shift && key is Key.G or Key.R or Key.S && _vm.SelectedModelPartItem is IVideoItem swVi && !string.IsNullOrEmpty(_vm.SelectedModelPartKey) && _vm.CurrentSnapshot != null)
                {
                    var nextOp = key switch { Key.G => ObjectModalOpKind.Grab, Key.R => ObjectModalOpKind.Rotate, _ => ObjectModalOpKind.Scale };
                    _vm.PartManipulator.TryBeginModal(nextOp, mousePx, swVi, _vm.SelectedModelPartKey, _vm.CurrentSnapshot, _vm.Manipulator, _vm.Camera, _vm.Manipulator.Space);
                    _vm.UpdateSelectionStatus();
                    _vm.MarkDirty();
                    return true;
                }
                if (key is Key.Enter or Key.Return)
                {
                    if (_vm.PartManipulator.ConfirmModal(out _, out _, out _))
                        _vm.CommitPartTransformUndo();
                    _vm.UpdateSelectionStatus();
                    _vm.MarkDirty();
                    return true;
                }
                if (key == Key.Escape)
                {
                    _vm.PartManipulator.CancelModal();
                    _vm.UpdateSelectionStatus();
                    _vm.MarkDirty();
                    return true;
                }
                if (_vm.PartManipulator.TryHandleNumericKey(key))
                {
                    _vm.PartManipulator.ReapplyModal(_vm.Camera, vw, vh, mods);
                    _vm.UpdateSelectionStatus();
                    _vm.MarkDirty();
                    return true;
                }
            }
            return true;
        }

        // ── 通常オブジェクトモード: モーダル G/R/S 操作中 ──
        if (_vm.Manipulator.IsModalActive)
        {
            if (!ctrl && !alt)
            {
                if (key == Key.X)
                {
                    _vm.Manipulator.ToggleModalAxisConstraint(AxisConstraintMode.X, shift);
                    _vm.Manipulator.ReapplyModal(_vm.Camera, vw, vh, mods);
                    _vm.NotifyTransformPanelChanged();
                    _vm.MarkDirty();
                    return true;
                }
                if (key == Key.Y)
                {
                    _vm.Manipulator.ToggleModalAxisConstraint(AxisConstraintMode.Y, shift);
                    _vm.Manipulator.ReapplyModal(_vm.Camera, vw, vh, mods);
                    _vm.NotifyTransformPanelChanged();
                    _vm.MarkDirty();
                    return true;
                }
                if (key == Key.Z)
                {
                    _vm.Manipulator.ToggleModalAxisConstraint(AxisConstraintMode.Z, shift);
                    _vm.Manipulator.ReapplyModal(_vm.Camera, vw, vh, mods);
                    _vm.NotifyTransformPanelChanged();
                    _vm.MarkDirty();
                    return true;
                }
                if (!shift && key is Key.G or Key.R or Key.S)
                {
                    var nextOp = key switch
                    {
                        Key.G => ObjectModalOpKind.Grab,
                        Key.R => ObjectModalOpKind.Rotate,
                        _ => ObjectModalOpKind.Scale
                    };
                    if (_vm.Manipulator.TryBeginModal(nextOp, mousePx, _vm.GetSelectedVideoItems(), _vm.CurrentSnapshot, _vm.Camera, vw, vh))
                    {
                        _vm.SyncModeButtons();
                        _vm.NotifyTransformPanelChanged();
                        _vm.MarkDirty();
                    }
                    return true;
                }
                if (key == Key.Enter || key == Key.Return)
                {
                    _vm.Manipulator.ConfirmModal(_vm.UndoRedoManager);
                    _vm.NotifyTransformPanelChanged();
                    _vm.MarkDirty();
                    return true;
                }
                if (key == Key.Escape)
                {
                    _vm.Manipulator.CancelModal();
                    _vm.NotifyTransformPanelChanged();
                    _vm.MarkDirty();
                    return true;
                }
                if (_vm.Manipulator.TryHandleModalNumericKey(key))
                {
                    _vm.Manipulator.ReapplyModal(_vm.Camera, vw, vh, mods);
                    _vm.NotifyTransformPanelChanged();
                    _vm.MarkDirty();
                    return true;
                }
            }
            return true;
        }

        // ── Alt+G / Alt+R / Alt+S / Alt+H: リセット / 再表示 ──
        if (alt && !ctrl && !shift)
        {
            if (_vm.HasSelectedModelPart && key is Key.G or Key.R or Key.S)
            {
                _vm.ResetSelectedModelPartTransform(key == Key.G, key == Key.R, key == Key.S);
                return true;
            }
            switch (key)
            {
                case Key.G: _vm.ResetSelectedPosition(); return true;
                case Key.R: _vm.ResetSelectedRotation(); return true;
                case Key.S: _vm.ResetSelectedScale(); return true;
                case Key.H: _vm.UnhideAllCurrentFrameItems(); return true;
            }
        }

        // ── オブジェクトモード Shift+A / Shift+D / Shift+H ──
        if (shift && !ctrl && !alt && _vm.IsLayoutWorkspace)
        {
            if (key == Key.A)
            {
                _addObjectMenu ??= Outliner.OutlinerPanelControl.BuildAddObjectMenu(OutlinerPanelControl);
                _addObjectMenu.PlacementTarget = ViewportContainer;
                _addObjectMenu.Placement = PlacementMode.MousePoint;
                _addObjectMenu.IsOpen = true;
                return true;
            }
            if (key == Key.D)
            {
                _vm.DuplicateSelectedItems();
                return true;
            }
            if (key == Key.H)
            {
                _vm.IsolateSelectedItems();
                return true;
            }
        }

        // ── 通常オブジェクトモードショートカット ──
        if (!ctrl && !alt && !shift)
        {
            var selectedObj = _vm.GetSelectedVideoItems();
            switch (key)
            {
                case Key.H:
                    _vm.HideSelectedItems();
                    return true;
                case Key.G:
                    if (_vm.HasSelectedModelPart && _vm.SelectedModelPartItem is IVideoItem gpVi && !string.IsNullOrEmpty(_vm.SelectedModelPartKey) && _vm.CurrentSnapshot != null &&
                        _vm.PartManipulator.TryBeginModal(ObjectModalOpKind.Grab, mousePx, gpVi, _vm.SelectedModelPartKey, _vm.CurrentSnapshot, _vm.Manipulator, _vm.Camera, _vm.Manipulator.Space))
                    {
                        _vm.UpdateSelectionStatus();
                        _vm.MarkDirty();
                    }
                    else if (_vm.Manipulator.TryBeginModal(ObjectModalOpKind.Grab, mousePx, selectedObj, _vm.CurrentSnapshot, _vm.Camera, vw, vh))
                    {
                        _vm.SyncModeButtons();
                        _vm.MarkDirty();
                    }
                    else
                    {
                        _vm.SetMode(GizmoMode.Translate);
                    }
                    return true;
                case Key.R:
                    if (_vm.HasSelectedModelPart && _vm.SelectedModelPartItem is IVideoItem rpVi && !string.IsNullOrEmpty(_vm.SelectedModelPartKey) && _vm.CurrentSnapshot != null &&
                        _vm.PartManipulator.TryBeginModal(ObjectModalOpKind.Rotate, mousePx, rpVi, _vm.SelectedModelPartKey, _vm.CurrentSnapshot, _vm.Manipulator, _vm.Camera, _vm.Manipulator.Space))
                    {
                        _vm.UpdateSelectionStatus();
                        _vm.MarkDirty();
                    }
                    else if (_vm.Manipulator.TryBeginModal(ObjectModalOpKind.Rotate, mousePx, selectedObj, _vm.CurrentSnapshot, _vm.Camera, vw, vh))
                    {
                        _vm.SyncModeButtons();
                        _vm.MarkDirty();
                    }
                    else
                    {
                        _vm.SetMode(GizmoMode.Rotate);
                    }
                    return true;
                case Key.S:
                    if (_vm.HasSelectedModelPart && _vm.SelectedModelPartItem is IVideoItem spVi && !string.IsNullOrEmpty(_vm.SelectedModelPartKey) && _vm.CurrentSnapshot != null &&
                        _vm.PartManipulator.TryBeginModal(ObjectModalOpKind.Scale, mousePx, spVi, _vm.SelectedModelPartKey, _vm.CurrentSnapshot, _vm.Manipulator, _vm.Camera, _vm.Manipulator.Space))
                    {
                        _vm.UpdateSelectionStatus();
                        _vm.MarkDirty();
                    }
                    else if (_vm.Manipulator.TryBeginModal(ObjectModalOpKind.Scale, mousePx, selectedObj, _vm.CurrentSnapshot, _vm.Camera, vw, vh))
                    {
                        _vm.SyncModeButtons();
                        _vm.MarkDirty();
                    }
                    else
                    {
                        _vm.SetMode(GizmoMode.Scale);
                    }
                    return true;
                case Key.Z:
                    if (_vm.LatticeController.TrySetDragAxisLock(key))
                    {
                        _vm.MarkDirty();
                        return true;
                    }
                    _vm.ToggleWireframeMode();
                    return true;
            }
        }

        switch (key)
        {
            case Key.D1: if (_vm.IsModelEditMode) { _vm.CurrentMeshSelectMode = MeshSelectMode.Vertex; return true; } return false;
            case Key.D2: if (_vm.IsModelEditMode) { _vm.CurrentMeshSelectMode = MeshSelectMode.Edge; return true; } return false;
            case Key.D3: if (_vm.IsModelEditMode) { _vm.CurrentMeshSelectMode = MeshSelectMode.Face; return true; } return false;
            case Key.W: _vm.SetMode(GizmoMode.Translate); return true;
            case Key.E: _vm.SetMode(GizmoMode.Rotate); return true;
            case Key.Q: _vm.ToggleSpace(); return true;
            case Key.F:
                if (!_vm.IsModelEditMode && _vm.HasSelectedModelPart) { _vm.FocusSelectedModelPart(); return true; }
                _vm.FocusSelected();
                return true;
            case Key.Escape:
                if (_vm.PartManipulator.IsGizmoDragging)
                {
                    _vm.PartManipulator.CancelGizmoDrag();
                    _vm.MarkDirty();
                    return true;
                }
                if (_vm.CameraPathController.IsDragging)
                {
                    _vm.CameraPathController.CancelDrag();
                    _vm.MarkDirty();
                    return true;
                }
                if (_vm.BezierCurveController.IsDragging)
                {
                    _vm.BezierCurveController.CancelDrag();
                    _vm.MarkDirty();
                    return true;
                }
                if (_vm.LatticeController.IsDragging)
                {
                    _vm.LatticeController.CancelDrag();
                    _vm.MarkDirty();
                    return true;
                }
                if (_vm.Manipulator.IsDragging)
                {
                    _vm.Manipulator.CancelDrag();
                    _vm.NotifyTransformPanelChanged();
                    _vm.MarkDirty();
                    return true;
                }
                return false;
            case Key.X:
            case Key.Y:
            case Key.Z:
                if (_vm.LatticeController.TrySetDragAxisLock(key))
                {
                    _vm.MarkDirty();
                    return true;
                }
                return false;
            default:
                return false;
        }
    }
}
