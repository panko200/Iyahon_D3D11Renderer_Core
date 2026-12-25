using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Iyahon_D3D11Renderer_Core.Lighting;
using Iyahon_D3D11Renderer_Core.Model3D;
using Iyahon_D3D11Renderer_Core.Model3D.Parsers;
using YukkuriMovieMaker.Project.Items;
using Style = System.Windows.Style;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Viewport3D.Outliner;

public partial class OutlinerPanelControl : UserControl
{
    private Viewport3DViewModel? _vm;
    private readonly ContextMenu _addObjectMenu;
    private readonly HashSet<IItem> _collapsedGroups = new();
    private readonly HashSet<IItem> _expandedModels = new();
    private readonly Dictionary<IItem, RowVisualRefs> _rowMap = new();
    private readonly Dictionary<(IItem Item, string PartKey), RowVisualRefs> _partRowMap = new();
    private readonly List<IItem> _lastVisibleOrder = new();
    private readonly Dictionary<string, SolidColorBrush> _brushCache = new(StringComparer.Ordinal);
    private IItem? _anchorItem;
    private IItem? _renamingItem;
    private string? _renamingPartKey;
    private (IItem Item, string PartKey)? _selectedPart;
    private ulong _lastStructureSig;
    private ulong _lastSelectionSig;
    private bool _refreshQueued;

    private static readonly SolidColorBrush SelectedRowBg = CreateFrozen("#2563EB");
    private static readonly SolidColorBrush SelectedRowBorder = CreateFrozen("#60A5FA");
    private static readonly SolidColorBrush NormalRowBg = CreateFrozen("#00000000");
    private static readonly SolidColorBrush NormalRowBorder = CreateFrozen("#00000000");
    private static readonly SolidColorBrush LayerBadgeBg = CreateFrozen("#232833");
    private static readonly SolidColorBrush LayerBadgeFg = CreateFrozen("#93C5FD");
    private static readonly SolidColorBrush BadgeBg = CreateFrozen("#2B3240");
    private static readonly SolidColorBrush BadgeFg = CreateFrozen("#FCD34D");
    private static readonly SolidColorBrush NameNormalFg = CreateFrozen("#E5E7EB");
    private static readonly SolidColorBrush NameDimFg = CreateFrozen("#7E8796");
    private static readonly SolidColorBrush SubInfoFg = CreateFrozen("#7C8798");
    private static readonly SolidColorBrush DropHighlightBorder = CreateFrozen("#60A5FA");
    private static readonly SolidColorBrush TransparentBorder = CreateFrozen("#00000000");
    private static readonly SolidColorBrush ToggleActiveFg = CreateFrozen("#E5E7EB");
    private static readonly SolidColorBrush ToggleMutedFg = CreateFrozen("#555E6E");
    private static readonly SolidColorBrush ToggleLockedFg = CreateFrozen("#F59E0B");

    private sealed class RowVisualRefs
    {
        public required OutlinerEntry Entry;
        public required Border RootBorder;
        public required Grid ContentGrid;
        public required TextBlock NameText;
    }

    public OutlinerPanelControl()
    {
        InitializeComponent();
        _addObjectMenu = BuildAddObjectMenu(this);
    }

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }

    private SolidColorBrush GetBrush(string hex)
    {
        if (!_brushCache.TryGetValue(hex, out var b))
        {
            b = CreateFrozen(hex);
            _brushCache[hex] = b;
        }
        return b;
    }

    public void BindViewModel(Viewport3DViewModel? vm)
    {
        if (ReferenceEquals(_vm, vm)) return;
        if (_vm != null)
            _vm.OutlinerChanged -= OnViewModelOutlinerChanged;

        _vm = vm;
        _collapsedGroups.Clear();
        _expandedModels.Clear();
        _anchorItem = null;
        _renamingItem = null;
        _renamingPartKey = null;
        _selectedPart = null;
        _lastStructureSig = 0;
        _lastSelectionSig = 0;

        if (_vm != null)
            _vm.OutlinerChanged += OnViewModelOutlinerChanged;

        RefreshFromViewModel(forceRebuild: true);
    }

    private void OnViewModelOutlinerChanged()
    {
        if (_refreshQueued) return;
        if (!Dispatcher.CheckAccess())
        {
            _refreshQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                _refreshQueued = false;
                RefreshFromViewModel(forceRebuild: false);
            }));
            return;
        }
        RefreshFromViewModel(forceRebuild: false);
    }

    internal OutlinerScope CurrentScope => ScopeAllFrames.IsChecked == true
        ? OutlinerScope.AllFrames
        : OutlinerScope.CurrentFrame;

    internal OutlinerItemCategory CurrentCategoryFilter
    {
        get
        {
            if (FilterModel3D.IsChecked == true) return OutlinerItemCategory.Model3D;
            if (FilterLight.IsChecked == true) return OutlinerItemCategory.Light;
            if (FilterEnv.IsChecked == true) return OutlinerItemCategory.Environment;
            if (FilterItem2D.IsChecked == true) return OutlinerItemCategory.Item2D;
            return OutlinerItemCategory.All;
        }
    }

    internal bool IsHierarchical => BtnToggleHierarchy.IsChecked == true;

    public void RefreshFromViewModel(bool forceRebuild = false)
    {
        if (_vm == null)
        {
            RowsPanel.Children.Clear();
            _rowMap.Clear();
            _lastVisibleOrder.Clear();
            CountBadgeText.Text = "0";
            EmptyHintText.Visibility = Visibility.Visible;
            return;
        }

        if (_renamingItem != null && !forceRebuild)
            return;

        _selectedPart = (_vm.HasSelectedModelPart && _vm.SelectedModelPartItem != null && !string.IsNullOrEmpty(_vm.SelectedModelPartKey))
            ? (_vm.SelectedModelPartItem, _vm.SelectedModelPartKey)
            : null;

        var snap = OutlinerTreeBuilder.Build(
            _vm.Timeline,
            CurrentScope,
            CurrentCategoryFilter,
            SearchBox.Text,
            IsHierarchical,
            _collapsedGroups,
            _expandedModels);

        CountBadgeText.Text = CurrentScope == OutlinerScope.CurrentFrame
            ? $"{snap.TotalActiveCount}"
            : $"{snap.TotalActiveCount}/{snap.TotalSceneCount}";

        if (!forceRebuild && snap.StructureSignature == _lastStructureSig &&
            (_rowMap.Count + _partRowMap.Count) == snap.VisibleEntries.Count)
        {
            if (snap.SelectionSignature != _lastSelectionSig)
            {
                _lastSelectionSig = snap.SelectionSignature;
                for (int i = 0; i < snap.VisibleEntries.Count; i++)
                {
                    var e = snap.VisibleEntries[i];
                    if (e.EntryKind == OutlinerEntryKind.SceneItem && _rowMap.TryGetValue(e.Item, out var r))
                    {
                        r.Entry = e;
                        ApplyRowSelectionVisual(r.RootBorder, e.IsSelected);
                    }
                    else if (e.EntryKind == OutlinerEntryKind.ModelPart && e.PartKey != null &&
                             _partRowMap.TryGetValue((e.Item, e.PartKey), out var pr))
                    {
                        pr.Entry = e;
                        bool partSel = _selectedPart.HasValue &&
                            ReferenceEquals(_selectedPart.Value.Item, e.Item) &&
                            string.Equals(_selectedPart.Value.PartKey, e.PartKey, StringComparison.Ordinal);
                        ApplyRowSelectionVisual(pr.RootBorder, partSel);
                    }
                }
            }
            return;
        }

        _lastStructureSig = snap.StructureSignature;
        _lastSelectionSig = snap.SelectionSignature;
        _rowMap.Clear();
        _partRowMap.Clear();
        _lastVisibleOrder.Clear();
        RowsPanel.Children.Clear();

        if (snap.VisibleEntries.Count == 0)
        {
            EmptyHintText.Visibility = Visibility.Visible;
            return;
        }

        EmptyHintText.Visibility = Visibility.Collapsed;
        for (int i = 0; i < snap.VisibleEntries.Count; i++)
        {
            var entry = snap.VisibleEntries[i];
            if (entry.EntryKind == OutlinerEntryKind.SceneItem)
                _lastVisibleOrder.Add(entry.Item);
            var row = BuildRow(entry);
            RowsPanel.Children.Add(row);
        }
    }

    private static void ApplyRowSelectionVisual(Border bd, bool selected)
    {
        bd.Background = selected ? SelectedRowBg : NormalRowBg;
        bd.BorderBrush = selected ? SelectedRowBorder : NormalRowBorder;
    }

    private UIElement BuildRow(OutlinerEntry entry)
    {
        bool isPart = entry.EntryKind == OutlinerEntryKind.ModelPart;
        bool isPartSelected = isPart && _selectedPart.HasValue &&
            ReferenceEquals(_selectedPart.Value.Item, entry.Item) &&
            string.Equals(_selectedPart.Value.PartKey, entry.PartKey, StringComparison.Ordinal);

        var bd = new Border
        {
            Margin = new Thickness(0, 0.5, 0, 0.5),
            Padding = new Thickness(4 + entry.Depth * 14, 2, 3, 2),
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Tag = entry,
            Opacity = entry.IsInCurrentFrame ? (isPart && entry.IsHidden ? 0.55 : 1.0) : 0.62,
            ToolTip = BuildRowTooltip(entry),
        };
        ApplyRowSelectionVisual(bd, isPart ? isPartSelected : entry.IsSelected);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });  // expand arrow
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(15) });  // category icon
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });     // layer badge
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // name
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });     // badges / tri count
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(19) });  // visibility
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(isPart ? 4 : 19) });  // lock

        // Expand/collapse button for GroupItems & 3D Models
        if (entry.HasChildren)
        {
            var expBtn = new Button
            {
                Content = entry.IsExpanded ? "▾" : "▸",
                Width = 14,
                Height = 18,
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = NameNormalFg,
                BorderThickness = new Thickness(0),
                FontSize = 10,
                Focusable = false,
                Cursor = Cursors.Hand,
            };
            expBtn.Click += (_, e) =>
            {
                e.Handled = true;
                if (entry.Item is YukkuriMovieMaker.Project.Items.GroupItem)
                {
                    if (!_collapsedGroups.Remove(entry.Item))
                        _collapsedGroups.Add(entry.Item);
                }
                else
                {
                    if (!_expandedModels.Remove(entry.Item))
                    {
                        _expandedModels.Add(entry.Item);
                        if (entry.Item is ShapeItem si && si.ShapeParameter is D3DModelShapeParameter mp && !string.IsNullOrWhiteSpace(mp.FilePath))
                            ModelGpuCache.TryGetLoadedPartSummary(mp.FilePath, allowDiskParse: true);
                    }
                }
                RefreshFromViewModel(forceRebuild: true);
            };
            Grid.SetColumn(expBtn, 0);
            grid.Children.Add(expBtn);
        }

        // Category icon
        var iconTb = new TextBlock
        {
            Text = entry.IconGlyph,
            Foreground = GetBrush(entry.IconBrushHex),
            FontSize = isPart ? 10 : 10.5,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false,
        };
        Grid.SetColumn(iconTb, 1);
        grid.Children.Add(iconTb);

        // Layer badge (omitted on sub-part rows for clean hierarchy look)
        if (!isPart)
        {
            var layerBd = new Border
            {
                Background = LayerBadgeBg,
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(3, 0, 3, 0),
                Margin = new Thickness(1, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = $"L{entry.Layer}",
                    Foreground = LayerBadgeFg,
                    FontSize = 8.8,
                    VerticalAlignment = VerticalAlignment.Center,
                }
            };
            Grid.SetColumn(layerBd, 2);
            grid.Children.Add(layerBd);
        }

        // Name TextBlock
        bool dimmed = entry.IsHidden || entry.IsLayerHidden || !entry.IsInCurrentFrame;
        var nameTb = new TextBlock
        {
            Text = entry.DisplayName,
            Foreground = dimmed ? NameDimFg : NameNormalFg,
            FontStyle = dimmed ? FontStyles.Italic : FontStyles.Normal,
            FontSize = isPart ? 10.1 : 10.6,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(isPart ? 2 : 0, 0, 3, 0),
            IsHitTestVisible = false,
        };
        Grid.SetColumn(nameTb, 3);
        grid.Children.Add(nameTb);

        // Compact badges (ModxN / GN / Rig / Unlit) or triangle count for sub-parts
        if (isPart && entry.PartTriCount > 0)
        {
            string triText = entry.PartTriCount >= 1000
                ? $"{entry.PartTriCount / 1000f:0.0}k△"
                : $"{entry.PartTriCount}△";
            var triTb = new TextBlock
            {
                Text = triText,
                Foreground = SubInfoFg,
                FontSize = 8.6,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 4, 0),
                IsHitTestVisible = false,
            };
            Grid.SetColumn(triTb, 4);
            grid.Children.Add(triTb);
        }
        else if (!string.IsNullOrEmpty(entry.BadgesText))
        {
            var badgeBd = new Border
            {
                Background = BadgeBg,
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(3, 0, 3, 0),
                Margin = new Thickness(1, 0, 3, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = entry.BadgesText,
                    Foreground = BadgeFg,
                    FontSize = 8.4,
                    VerticalAlignment = VerticalAlignment.Center,
                }
            };
            Grid.SetColumn(badgeBd, 4);
            grid.Children.Add(badgeBd);
        }

        // Visibility button (eye)
        var visBtn = new Button
        {
            Content = entry.IsHidden ? "⊘" : "👁",
            Width = 18,
            Height = 18,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = (entry.IsHidden || entry.IsLayerHidden) ? ToggleMutedFg : ToggleActiveFg,
            BorderThickness = new Thickness(0),
            FontSize = 10,
            Focusable = false,
            Cursor = Cursors.Hand,
            ToolTip = entry.IsHidden ? "表示にする" : (isPart ? "このパーツを非表示にする" : "非表示にする [H]"),
        };
        visBtn.Click += (_, e) =>
        {
            e.Handled = true;
            if (isPart && !string.IsNullOrEmpty(entry.PartKey))
                _vm?.ToggleModelPartHidden(entry.Item, entry.PartKey);
            else
                _vm?.ToggleItemHidden(entry.Item);
        };
        Grid.SetColumn(visBtn, 5);
        grid.Children.Add(visBtn);

        // Lock button (SceneItem only)
        if (!isPart)
        {
            var lockBtn = new Button
            {
                Content = entry.IsLocked ? "🔒" : "·",
                Width = 18,
                Height = 18,
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = entry.IsLocked ? ToggleLockedFg : ToggleMutedFg,
                BorderThickness = new Thickness(0),
                FontSize = entry.IsLocked ? 9.5 : 13,
                Focusable = false,
                Cursor = Cursors.Hand,
                ToolTip = entry.IsLocked ? "ロックを解除" : "ロックする",
            };
            lockBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _vm?.ToggleItemLocked(entry.Item);
            };
            Grid.SetColumn(lockBtn, 6);
            grid.Children.Add(lockBtn);
        }

        bd.Child = grid;

        bd.MouseLeftButtonDown += (_, e) =>
        {
            if (_vm == null) return;
            e.Handled = true;
            Focus();

            if (isPart && !string.IsNullOrEmpty(entry.PartKey))
            {
                _selectedPart = (entry.Item, entry.PartKey);
                if (e.ClickCount >= 2)
                {
                    _vm.SelectModelPartInObjectMode(entry.Item, entry.PartKey);
                    _vm.FocusSelectedModelPart();
                    return;
                }
                _vm.SelectModelPartInObjectMode(entry.Item, entry.PartKey);
                RefreshFromViewModel(forceRebuild: true);
                return;
            }

            _selectedPart = null;
            if (e.ClickCount >= 2)
            {
                _vm.FocusOutlinerItem(entry.Item);
                return;
            }

            var mods = Keyboard.Modifiers;
            bool ctrl = (mods & ModifierKeys.Control) != 0;
            bool shift = (mods & ModifierKeys.Shift) != 0;
            _vm.SelectOutlinerItem(entry.Item, ctrl, shift, _lastVisibleOrder, _anchorItem);
            if (!shift) _anchorItem = entry.Item;
        };

        bd.MouseRightButtonDown += (_, e) =>
        {
            if (_vm == null) return;
            e.Handled = true;
            Focus();

            if (isPart && !string.IsNullOrEmpty(entry.PartKey))
            {
                _selectedPart = (entry.Item, entry.PartKey);
                _vm.SelectModelPartInObjectMode(entry.Item, entry.PartKey);
                var pMenu = BuildPartContextMenu(entry);
                pMenu.PlacementTarget = bd;
                pMenu.Placement = PlacementMode.MousePoint;
                pMenu.IsOpen = true;
                return;
            }

            _selectedPart = null;
            if (!entry.IsSelected)
            {
                _vm.SelectOutlinerItem(entry.Item, ctrlToggle: false, shiftRange: false);
                _anchorItem = entry.Item;
            }
            var menu = BuildRowContextMenu(entry);
            menu.PlacementTarget = bd;
            menu.Placement = PlacementMode.MousePoint;
            menu.IsOpen = true;
        };

        var refs = new RowVisualRefs
        {
            Entry = entry,
            RootBorder = bd,
            ContentGrid = grid,
            NameText = nameTb,
        };
        if (isPart && !string.IsNullOrEmpty(entry.PartKey))
            _partRowMap[(entry.Item, entry.PartKey)] = refs;
        else
            _rowMap[entry.Item] = refs;

        return bd;
    }

    private static string BuildRowTooltip(OutlinerEntry entry)
    {
        var parts = new List<string>(5)
        {
            $"L{entry.Layer} | {entry.DisplayName}"
        };
        if (!string.IsNullOrEmpty(entry.SubInfo))
            parts.Add($"種別: {entry.SubInfo}");
        parts.Add($"フレーム: {entry.Frame} 〜 {entry.Frame + entry.Length}");
        if (!string.IsNullOrEmpty(entry.BadgesText))
            parts.Add($"状態: {entry.BadgesText}");
        if (entry.IsLayerHidden)
            parts.Add("※タイムラインのレイヤー自体が非表示です");
        return string.Join("\n", parts);
    }

    private ContextMenu BuildPartContextMenu(OutlinerEntry entry)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("OutDarkContextMenu") };
        string pk = entry.PartKey ?? string.Empty;
        void AddItem(string header, Action action, bool enabled = true)
        {
            var mi = new MenuItem
            {
                Style = (Style)FindResource("OutDarkMenuItem"),
                Header = header,
                IsEnabled = enabled,
            };
            mi.Click += (_, _) => action();
            menu.Items.Add(mi);
        }

        AddItem("オブジェクトモードで選択 (G/R/S)", () => _vm?.SelectModelPartInObjectMode(entry.Item, pk));
        AddItem("トランスフォームをリセット (Alt+G/R/S)", () =>
        {
            _vm?.SelectModelPartInObjectMode(entry.Item, pk);
            _vm?.ResetSelectedModelPartTransform(true, true, true);
        });
        AddItem("編集モードで面を選択", () => _vm?.SelectModelPartInEditMode(entry.Item, pk));
        AddItem(entry.IsHidden ? "パーツを表示" : "パーツを非表示", () => _vm?.ToggleModelPartHidden(entry.Item, pk));
        AddItem("名前を変更 [F2]", () => BeginInlineRename(entry.Item, pk));
        menu.Items.Add(new Separator { Style = (Style)FindResource("OutDarkMenuSeparator") });
        AddItem("別アイテムに分離 (Separate)", () => _vm?.SeparateModelPartToNewItem(entry.Item, pk), entry.CanSeparateOrDeletePart);
        AddItem("パーツを削除", () => _vm?.DeleteModelPart(entry.Item, pk), entry.CanSeparateOrDeletePart);
        return menu;
    }

    private ContextMenu BuildRowContextMenu(OutlinerEntry entry)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("OutDarkContextMenu") };
        void AddItem(string header, Action action, bool enabled = true)
        {
            var mi = new MenuItem
            {
                Style = (Style)FindResource("OutDarkMenuItem"),
                Header = header,
                IsEnabled = enabled,
            };
            mi.Click += (_, _) => action();
            menu.Items.Add(mi);
        }

        if (entry.IsEditable3DModel && _vm?.CanJoinSelectedModels() == true)
        {
            AddItem("🔗 選択中の3Dアイテムを統合 [Ctrl+J]", () => _vm?.JoinSelectedModels());
            menu.Items.Add(new Separator { Style = (Style)FindResource("OutDarkMenuSeparator") });
        }

        AddItem("カメラ注目 [F]", () => _vm?.FocusOutlinerItem(entry.Item));
        if (!entry.IsInCurrentFrame)
            AddItem("このアイテムのフレームへ移動", () => _vm?.FocusOutlinerItem(entry.Item));
        AddItem("名前を変更 [F2]", () => BeginInlineRename(entry.Item));
        AddItem("複製 [Shift+D]", () => _vm?.DuplicateSelectedItems());
        menu.Items.Add(new Separator { Style = (Style)FindResource("OutDarkMenuSeparator") });

        AddItem("レイヤー上へ (-1)", () => _vm?.MoveItemLayer(entry.Item, -1), !entry.IsLocked && entry.Layer > 0);
        AddItem("レイヤー下へ (+1)", () => _vm?.MoveItemLayer(entry.Item, +1), !entry.IsLocked && entry.Layer < 999);
        AddItem(entry.IsHidden ? "表示にする" : "非表示にする [H]", () => _vm?.ToggleItemHidden(entry.Item));
        AddItem(entry.IsLocked ? "ロック解除" : "ロック", () => _vm?.ToggleItemLocked(entry.Item));
        AddItem(entry.IsLightingDisabled ? "ライティング有効化" : "ライティング無効化 (Unlit)", () => _vm?.ToggleItemDisableLighting(entry.Item));

        if (entry.IsEditable3DModel)
        {
            menu.Items.Add(new Separator { Style = (Style)FindResource("OutDarkMenuSeparator") });
            void AddSubPart(string label, Modeling.EditablePrimitiveType pType)
            {
                AddItem($"+ サブパーツ: {label}", () =>
                {
                    if (_vm?.AddSubPartPrimitiveToItem(entry.Item, pType) == true)
                    {
                        _expandedModels.Add(entry.Item);
                        RefreshFromViewModel(forceRebuild: true);
                    }
                }, !entry.IsLocked);
            }
            AddSubPart("立方体", Modeling.EditablePrimitiveType.Cube);
            AddSubPart("UV球", Modeling.EditablePrimitiveType.UvSphere);
            AddSubPart("円柱", Modeling.EditablePrimitiveType.Cylinder);
            AddSubPart("円錐", Modeling.EditablePrimitiveType.Cone);
            AddSubPart("トーラス", Modeling.EditablePrimitiveType.Torus);
            AddSubPart("平面", Modeling.EditablePrimitiveType.Plane);

            if (_vm is { IsModelEditMode: true } && _vm.EditSession.IsActive &&
                ReferenceEquals(_vm.EditSession.TargetItem, entry.Item) &&
                _vm.EditSession.Selection.Faces.Count > 0)
            {
                AddItem("選択面を新規パーツ化", () =>
                {
                    if (_vm.CreatePartFromEditSelection())
                    {
                        _expandedModels.Add(entry.Item);
                        RefreshFromViewModel(forceRebuild: true);
                    }
                });
            }

            menu.Items.Add(new Separator { Style = (Style)FindResource("OutDarkMenuSeparator") });
            AddItem("モデル編集 [Tab]", () => _vm?.OpenPanelForItem(entry.Item, "Edit"));
            AddItem("トランスフォーム [N]", () => _vm?.OpenPanelForItem(entry.Item, "Transform"));
            AddItem("モディファイア", () => _vm?.OpenPanelForItem(entry.Item, "Modifier"));
            AddItem("マテリアル", () => _vm?.OpenPanelForItem(entry.Item, "Material"));
            AddItem("リグ・アニメ", () => _vm?.OpenPanelForItem(entry.Item, "Rig"));
        }

        menu.Items.Add(new Separator { Style = (Style)FindResource("OutDarkMenuSeparator") });
        var targets = _vm?.Timeline?.SelectedItems.Contains(entry.Item) == true
            ? _vm.Timeline.SelectedItems.ToArray()
            : new[] { entry.Item };
        AddItem("削除 [Del]", () => _vm?.DeleteItemsFromOutliner(targets), !entry.IsLocked);
        return menu;
    }

    internal static ContextMenu BuildAddObjectMenu(FrameworkElement styleHost)
    {
        var vmProvider = () => styleHost.DataContext as Viewport3DViewModel;
        var menu = new ContextMenu { Style = (Style)styleHost.FindResource("OutDarkContextMenu") };
        var sepStyle = (Style)styleHost.FindResource("OutDarkMenuSeparator");
        var itemStyle = (Style)styleHost.FindResource("OutDarkMenuItem");

        void AddHeader(string text)
        {
            menu.Items.Add(new MenuItem { Style = itemStyle, Header = $"── {text} ──", IsEnabled = false });
        }
        void AddAction(string header, Action<Viewport3DViewModel> action)
        {
            var mi = new MenuItem { Style = itemStyle, Header = header };
            mi.Click += (_, _) =>
            {
                if (vmProvider() is { } vm) action(vm);
            };
            menu.Items.Add(mi);
        }

        AddAction("📂 3Dモデルを読み込む...", vm => vm.ImportModelFilesDialog());
        menu.Items.Add(new Separator { Style = sepStyle });

        AddHeader("3D図形 (プリミティブ)");
        AddAction("立方体 (Cube)", vm => vm.AddPrimitiveItem(D3DPrimitiveShapeKind.Cube));
        AddAction("UV球 (UV Sphere)", vm => vm.AddPrimitiveItem(D3DPrimitiveShapeKind.UvSphere));
        AddAction("ICO球 (Ico Sphere)", vm => vm.AddPrimitiveItem(D3DPrimitiveShapeKind.IcoSphere));
        AddAction("円 (Circle)", vm => vm.AddPrimitiveItem(D3DPrimitiveShapeKind.Circle));
        AddAction("円柱 (Cylinder)", vm => vm.AddPrimitiveItem(D3DPrimitiveShapeKind.Cylinder));
        AddAction("円錐 (Cone)", vm => vm.AddPrimitiveItem(D3DPrimitiveShapeKind.Cone));
        AddAction("トーラス (Torus)", vm => vm.AddPrimitiveItem(D3DPrimitiveShapeKind.Torus));
        AddAction("3Dベジェ曲線 (Bezier)", vm => vm.AddPrimitiveItem(D3DPrimitiveShapeKind.BezierCurve));
        AddAction("3Dノイズ (Noise3D)", vm => vm.AddPrimitiveItem(D3DPrimitiveShapeKind.Noise3D));

        menu.Items.Add(new Separator { Style = sepStyle });
        AddHeader("光源");
        AddAction("☀ ディレクショナル光源", vm => vm.AddLightItem(LightType.Directional));
        AddAction("● ポイント光源", vm => vm.AddLightItem(LightType.Point));
        AddAction("▾ スポットライト", vm => vm.AddLightItem(LightType.Spot));
        AddAction("▭ エリアライト", vm => vm.AddLightItem(LightType.Area));

        menu.Items.Add(new Separator { Style = sepStyle });
        AddAction("🌐 D3D11環境", vm => vm.AddEnvironmentItem());
        AddAction("📁 グループ制御", vm => vm.AddGroupControlItem());

        return menu;
    }

    public void BeginInlineRename(IItem item, string? partKey = null)
    {
        if (_vm == null) return;
        RowVisualRefs? row = null;
        if (!string.IsNullOrEmpty(partKey))
            _partRowMap.TryGetValue((item, partKey), out row);
        else
            _rowMap.TryGetValue(item, out row);
        if (row == null) return;

        _renamingItem = item;
        _renamingPartKey = partKey;

        var tb = new TextBox
        {
            Text = row.Entry.DisplayName,
            Background = CreateFrozen("#111318"),
            Foreground = NameNormalFg,
            CaretBrush = NameNormalFg,
            BorderBrush = SelectedRowBorder,
            BorderThickness = new Thickness(1),
            FontSize = 10.5,
            Padding = new Thickness(2, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Focusable = true,
        };
        InputMethod.SetIsInputMethodEnabled(tb, true);

        row.NameText.Visibility = Visibility.Collapsed;
        Grid.SetColumn(tb, 3);
        row.ContentGrid.Children.Add(tb);

        bool finished = false;
        void Finish(bool commit)
        {
            if (finished) return;
            finished = true;
            string newText = tb.Text;
            string? pk = _renamingPartKey;
            row.ContentGrid.Children.Remove(tb);
            row.NameText.Visibility = Visibility.Visible;
            _renamingItem = null;
            _renamingPartKey = null;
            if (commit)
            {
                if (!string.IsNullOrEmpty(pk))
                    _vm?.RenameModelPart(item, pk, newText);
                else
                    _vm?.RenameItem(item, newText);
            }
            else
            {
                RefreshFromViewModel(forceRebuild: true);
            }
            Focus();
        }

        tb.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Return)
            {
                e.Handled = true;
                Finish(commit: true);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Finish(commit: false);
            }
        };
        tb.LostKeyboardFocus += (_, _) => Finish(commit: true);

        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            tb.Focus();
            tb.SelectAll();
        }));
    }

    private void OnAddObjectClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _addObjectMenu.PlacementTarget = BtnAddObject;
        _addObjectMenu.Placement = PlacementMode.Bottom;
        _addObjectMenu.IsOpen = true;
    }

    private void OnToggleHierarchyClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        RefreshFromViewModel(forceRebuild: true);
    }

    private void OnUnhideAllClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _vm?.UnhideAllCurrentFrameItems();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        bool hasText = !string.IsNullOrEmpty(SearchBox.Text);
        SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        BtnClearSearch.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        RefreshFromViewModel(forceRebuild: true);
    }

    private void OnSearchBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            SearchBox.Text = string.Empty;
            Focus();
        }
        else if (e.Key is Key.Enter or Key.Return)
        {
            e.Handled = true;
            Focus();
        }
    }

    private void OnClearSearchClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        SearchBox.Text = string.Empty;
        RefreshFromViewModel(forceRebuild: true);
    }

    private void OnScopeChanged(object sender, RoutedEventArgs e)
        => RefreshFromViewModel(forceRebuild: true);

    private void OnFilterChanged(object sender, RoutedEventArgs e)
        => RefreshFromViewModel(forceRebuild: true);

    private void OnTreeEmptyMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, TreeDropBorder) || ReferenceEquals(e.OriginalSource, RowsPanel))
        {
            Focus();
            _vm?.ClearSelection();
        }
    }

    private void OnPanelPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm == null || _renamingItem != null || SearchBox.IsKeyboardFocusWithin)
            return;

        if (Keyboard.FocusedElement is TextBoxBase)
            return;

        var mods = Keyboard.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) != 0;
        bool shift = (mods & ModifierKeys.Shift) != 0;
        bool alt = (mods & ModifierKeys.Alt) != 0;

        if (e.Key == Key.F2 && !ctrl && !alt && !shift)
        {
            if (_selectedPart.HasValue)
            {
                BeginInlineRename(_selectedPart.Value.Item, _selectedPart.Value.PartKey);
                e.Handled = true;
                return;
            }
            var sel = _vm.Timeline?.SelectedItem;
            if (sel != null)
            {
                BeginInlineRename(sel);
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.J && ctrl && !alt && !shift)
        {
            if (_vm.JoinSelectedModels())
                e.Handled = true;
            return;
        }

        if (e.Key == Key.Delete && !ctrl && !alt)
        {
            if (_vm.Timeline != null && !_vm.Timeline.SelectedItems.IsEmpty)
            {
                _vm.DeleteItemsFromOutliner(_vm.Timeline.SelectedItems.ToArray());
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.F && !ctrl && !alt && !shift)
        {
            var sel = _vm.Timeline?.SelectedItem;
            if (sel != null) _vm.FocusOutlinerItem(sel);
            else _vm.FocusSelected();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.H && !ctrl)
        {
            if (alt && !shift) _vm.UnhideAllCurrentFrameItems();
            else if (shift && !alt) _vm.IsolateSelectedItems();
            else if (!shift && !alt) _vm.HideSelectedItems();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.D && (ctrl || shift) && !alt)
        {
            _vm.DuplicateSelectedItems();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.A && ctrl && !alt && !shift)
        {
            _vm.SelectAllCurrentFrameItems();
            e.Handled = true;
            return;
        }

        if (e.Key is Key.Up or Key.Down && !ctrl && !alt && _lastVisibleOrder.Count > 0)
        {
            int delta = e.Key == Key.Down ? 1 : -1;
            var cur = _vm.Timeline?.SelectedItem;
            int idx = cur != null ? _lastVisibleOrder.IndexOf(cur) : -1;
            int nextIdx = idx < 0 ? (delta > 0 ? 0 : _lastVisibleOrder.Count - 1) : Math.Clamp(idx + delta, 0, _lastVisibleOrder.Count - 1);
            var target = _lastVisibleOrder[nextIdx];
            _vm.SelectOutlinerItem(target, ctrlToggle: false, shiftRange: false);
            _anchorItem = target;
            e.Handled = true;
        }
    }

    private static bool HasSupportedModelFile(IDataObject data, out string[] files)
    {
        files = Array.Empty<string>();
        if (!data.GetDataPresent(DataFormats.FileDrop))
            return false;
        if (data.GetData(DataFormats.FileDrop) is not string[] dropped || dropped.Length == 0)
            return false;

        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pat in ModelParserDispatcher.FileDialogFilter.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string ext = pat.TrimStart('*').Trim();
            if (ext.StartsWith('.')) exts.Add(ext);
        }

        var matched = dropped.Where(p => exts.Contains(Path.GetExtension(p))).ToArray();
        if (matched.Length == 0) return false;
        files = matched;
        return true;
    }

    private void OnTreeDragOver(object sender, DragEventArgs e)
    {
        if (HasSupportedModelFile(e.Data, out _))
        {
            e.Effects = DragDropEffects.Copy;
            TreeDropBorder.BorderBrush = DropHighlightBorder;
        }
        else
        {
            e.Effects = DragDropEffects.None;
            TreeDropBorder.BorderBrush = TransparentBorder;
        }
        e.Handled = true;
    }

    private void OnTreeDragLeave(object sender, DragEventArgs e)
    {
        TreeDropBorder.BorderBrush = TransparentBorder;
    }

    private void OnTreeDrop(object sender, DragEventArgs e)
    {
        TreeDropBorder.BorderBrush = TransparentBorder;
        if (_vm != null && HasSupportedModelFile(e.Data, out var files))
        {
            _vm.AddModelItemsFromPaths(files);
            e.Handled = true;
        }
    }
}
