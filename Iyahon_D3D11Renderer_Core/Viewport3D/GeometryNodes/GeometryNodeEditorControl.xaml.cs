#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Iyahon_D3D11Renderer_Core.Viewport3D.GeometryNodes
{
    /// <summary>
    /// Blender Geometry Nodes 互換のビジュアルノードグラフエディタ。
    /// 選択中オブジェクトの <see cref="Modifiers.MeshModifierType.GeometryNodes"/> を編集します。
    /// </summary>
    public partial class GeometryNodeEditorControl : UserControl
    {
        private Viewport3DViewModel? _vm;
        private GeometryNodeGraph? _graph;

        private readonly Dictionary<int, FrameworkElement> _nodeCards = new();
        private readonly Dictionary<(int nodeId, string socketName, bool isOutput), Ellipse> _pinEllipses = new();
        private readonly Dictionary<(int nodeId, string socketName, bool isOutput), Point> _pinRelOffsets = new();

        private readonly HashSet<int> _selectedNodeIds = new();
        private int _primarySelectedNodeId = -1;

        // パン＆ズーム
        private double _zoom = 1.0;
        private Point _pan = new(80, 48);
        private bool _isPanning;
        private Point _panStartScreen;
        private Point _panStartOrigin;

        // 右クリック vs 右ドラッグメニュー判定
        private bool _rightButtonDown;
        private Point _rightDownPos;

        // ノードドラッグ
        private bool _isDraggingNode;
        private Point _dragStartWorld;
        private readonly Dictionary<int, Point> _dragStartNodePositions = new();
        private bool _nodeMoveHasChanged;

        // ボックス範囲選択
        private bool _isBoxSelecting;
        private bool _boxSelectAdditive;
        private Point _boxStartScreen;
        private HashSet<int> _boxInitialSelection = new();

        // ワイヤー接続ドラッグ
        private bool _isWiring;
        private int _wireSourceNodeId;
        private string _wireSourceSocket = string.Empty;
        private bool _wireSourceIsOutput;
        private Path? _previewWirePath;

        // 再評価デバウンス
        private readonly DispatcherTimer _evalTimer;
        private Action<GeometryNodeGraph>? _pendingInteractiveMutate;
        private bool _pendingCommitUndo;
        private bool _suppressUiEvents;
        private bool _suppressSelfRefresh;
        private Point _lastContextWorldPos = new(160, 120);
        private GeoNodeLink? _hoveredInsertLink;
        private ContextMenu? _activeContextMenu;

        public GeometryNodeEditorControl()
        {
            InitializeComponent();
            UpdatePanZoomTransform();

            _evalTimer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(70)
            };
            _evalTimer.Tick += EvalTimer_Tick;
        }

        public void BindViewModel(Viewport3DViewModel? vm)
        {
            if (_vm != null)
            {
                _vm.GeometryNodesGraphChanged -= OnViewModelGeometryNodesChanged;
            }

            _vm = vm;
            if (_vm != null)
            {
                _vm.GeometryNodesGraphChanged += OnViewModelGeometryNodesChanged;
                RefreshFromActiveTarget();
            }
            else
            {
                _graph = null;
                RebuildVisualGraph();
            }
        }

        private void OnViewModelGeometryNodesChanged(object? sender, EventArgs e)
        {
            if (_suppressSelfRefresh) return;
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(RefreshFromActiveTarget);
                return;
            }
            RefreshFromActiveTarget();
        }

        public void RefreshFromActiveTarget()
        {
            _suppressUiEvents = true;
            try
            {
                var mod = _vm?.GetActiveGeometryNodesModifier();
                if (mod != null && GeometryNodeGraph.TryDeserialize(mod.GeometryNodesJson, out var parsed))
                {
                    _graph = parsed;
                }
                else
                {
                    _graph = null;
                }

                if (_graph != null)
                {
                    var validIds = new HashSet<int>(_graph.Nodes.Select(n => n.Id));
                    _selectedNodeIds.IntersectWith(validIds);
                    if (!validIds.Contains(_primarySelectedNodeId))
                    {
                        _primarySelectedNodeId = _selectedNodeIds.Count > 0 ? _selectedNodeIds.First() : -1;
                    }
                }
                else
                {
                    _selectedNodeIds.Clear();
                    _primarySelectedNodeId = -1;
                }

                RebuildVisualGraph();
            }
            finally
            {
                _suppressUiEvents = false;
            }
        }

        private void UpdatePanZoomTransform()
        {
            var m = Matrix.Identity;
            m.Scale(_zoom, _zoom);
            m.Translate(_pan.X, _pan.Y);
            PanZoomTransform.Matrix = m;
        }

        private Point ScreenToWorld(Point screenPt)
            => new((screenPt.X - _pan.X) / _zoom, (screenPt.Y - _pan.Y) / _zoom);

        private void FlushPendingInteractiveMutate(bool commitUndo)
        {
            _evalTimer.Stop();
            if (_pendingInteractiveMutate != null && _vm != null)
            {
                var action = _pendingInteractiveMutate;
                _pendingInteractiveMutate = null;
                bool doCommit = commitUndo || _pendingCommitUndo;
                _pendingCommitUndo = false;
                _suppressSelfRefresh = true;
                try
                {
                    _vm.MutateActiveGeometryNodeGraph(action, recordUndo: doCommit, coalesceTag: doCommit ? null : "GeoNodeParam");
                }
                finally
                {
                    _suppressSelfRefresh = false;
                }
            }
            else if (commitUndo && _vm != null)
            {
                _suppressSelfRefresh = true;
                try
                {
                    _vm.CommitGeometryNodesUndo();
                }
                finally
                {
                    _suppressSelfRefresh = false;
                }
            }
        }

        private void EvalTimer_Tick(object? sender, EventArgs e)
        {
            _evalTimer.Stop();
            if (_pendingInteractiveMutate == null || _vm == null) return;
            var action = _pendingInteractiveMutate;
            _pendingInteractiveMutate = null;
            bool doCommit = _pendingCommitUndo;
            _pendingCommitUndo = false;
            _suppressSelfRefresh = true;
            try
            {
                _vm.MutateActiveGeometryNodeGraph(action, recordUndo: doCommit, coalesceTag: "GeoNodeParam");
            }
            finally
            {
                _suppressSelfRefresh = false;
            }
        }

        private void ScheduleParamMutate(Action<GeometryNodeGraph> mutate, bool immediate = false, bool recordUndo = false)
        {
            if (_suppressUiEvents || _vm == null) return;
            if (immediate)
            {
                _evalTimer.Stop();
                _pendingInteractiveMutate = null;
                _pendingCommitUndo = false;
                _suppressSelfRefresh = true;
                try
                {
                    _vm.MutateActiveGeometryNodeGraph(mutate, recordUndo: recordUndo);
                }
                finally
                {
                    _suppressSelfRefresh = false;
                }
                return;
            }

            _pendingInteractiveMutate = mutate;
            if (recordUndo) _pendingCommitUndo = true;
            _evalTimer.Stop();
            _evalTimer.Start();
        }

        #region Graph Visual Builder

        private void RebuildVisualGraph()
        {
            NodesCanvas.Children.Clear();
            LinksCanvas.Children.Clear();
            _nodeCards.Clear();
            _pinEllipses.Clear();
            _pinRelOffsets.Clear();

            if (_graph == null) return;

            foreach (var node in _graph.Nodes)
            {
                var card = BuildNodeCard(node);
                Canvas.SetLeft(card, node.X);
                Canvas.SetTop(card, node.Y);
                NodesCanvas.Children.Add(card);
                _nodeCards[node.Id] = card;
            }

            Dispatcher.BeginInvoke(() =>
            {
                CacheAllPinOffsets();
                RedrawAllLinks();
            }, DispatcherPriority.Loaded);
        }

        private void CacheAllPinOffsets()
        {
            _pinRelOffsets.Clear();
            foreach (var kv in _pinEllipses)
            {
                if (!_nodeCards.TryGetValue(kv.Key.nodeId, out var card)) continue;
                try
                {
                    if (!kv.Value.IsLoaded || !card.IsLoaded) continue;
                    var pt = kv.Value.TransformToAncestor(card)
                        .Transform(new Point(kv.Value.Width * 0.5, kv.Value.Height * 0.5));
                    _pinRelOffsets[kv.Key] = pt;
                }
                catch
                {
                    // ignored during teardown
                }
            }
        }

        private FrameworkElement BuildNodeCard(GeoNodeData node)
        {
            var spec = GeoNodeRegistry.GetSpec(node.Type);
            bool isSelected = _selectedNodeIds.Contains(node.Id);
            bool isPrimary = node.Id == _primarySelectedNodeId;

            var cardBorder = new Border
            {
                Width = spec.DefaultWidth,
                Background = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x2C)),
                BorderBrush = new SolidColorBrush(isPrimary
                    ? Color.FromRgb(0xF5, 0x9E, 0x0B)
                    : isSelected ? Color.FromRgb(0x64, 0xA8, 0xF4) : Color.FromRgb(0x3D, 0x43, 0x4E)),
                BorderThickness = new Thickness(isSelected ? 2 : 1),
                CornerRadius = new CornerRadius(6),
                SnapsToDevicePixels = true
            };

            cardBorder.MouseLeftButtonDown += (s, e) =>
            {
                if (e.Handled) return;
                bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                SelectNode(node.Id, additive: shift);
            };

            var rootStack = new StackPanel();

            // ヘッダー（ドラッグ移動用）
            var headerColor = ParseColor(spec.HeaderColorHex, Color.FromRgb(0x45, 0x4B, 0x56));
            var headerBorder = new Border
            {
                Background = new SolidColorBrush(headerColor),
                CornerRadius = new CornerRadius(5, 5, 0, 0),
                Padding = new Thickness(8, 5, 8, 5),
                Cursor = Cursors.SizeAll
            };

            var headerGrid = new Grid();
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleTb = new TextBlock
            {
                Text = spec.Title,
                Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold,
                FontSize = 11.5,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            headerGrid.Children.Add(titleTb);

            if (node.Type != GeoNodeType.GroupInput && node.Type != GeoNodeType.GroupOutput)
            {
                var closeBtn = new TextBlock
                {
                    Text = "×",
                    Foreground = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    Cursor = Cursors.Hand,
                    Margin = new Thickness(6, -1, 0, 0),
                    ToolTip = "ノードを削除"
                };
                Grid.SetColumn(closeBtn, 1);
                closeBtn.MouseLeftButtonDown += (s, e) =>
                {
                    e.Handled = true;
                    _vm?.MutateActiveGeometryNodeGraph(g => g.RemoveNode(node.Id), recordUndo: true);
                };
                headerGrid.Children.Add(closeBtn);
            }

            headerBorder.Child = headerGrid;
            headerBorder.MouseLeftButtonDown += (s, e) =>
            {
                e.Handled = true;
                Focus();
                bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                if (shift)
                {
                    SelectNode(node.Id, additive: true);
                }
                else if (!_selectedNodeIds.Contains(node.Id))
                {
                    SelectNode(node.Id, additive: false);
                }
                else
                {
                    _primarySelectedNodeId = node.Id;
                    UpdateSelectionVisuals();
                }

                if (_graph == null || _selectedNodeIds.Count == 0) return;
                _isDraggingNode = true;
                _nodeMoveHasChanged = false;
                _dragStartWorld = ScreenToWorld(e.GetPosition(GraphSurface));
                _dragStartNodePositions.Clear();
                foreach (int id in _selectedNodeIds)
                {
                    var n = _graph.FindNode(id);
                    if (n != null) _dragStartNodePositions[id] = new Point(n.X, n.Y);
                }
                GraphSurface.CaptureMouse();
            };

            rootStack.Children.Add(headerBorder);

            var bodyStack = new StackPanel
            {
                Margin = new Thickness(0, 4, 0, 6)
            };

            // 出力ソケット一覧
            foreach (var outSock in spec.Outputs)
            {
                bodyStack.Children.Add(BuildOutputRow(node, outSock));
            }

            // モード選択肢 (Enum ComboBox)
            foreach (var modeOpt in spec.ModeOptions)
            {
                bodyStack.Children.Add(BuildModeOptionRow(node, modeOpt));
            }

            if (node.Type == GeoNodeType.ColorRamp)
            {
                BuildColorRampInlineSection(bodyStack, node);
            }
            else if (node.Type == GeoNodeType.ObjectInfo)
            {
                BuildObjectInfoPickerRow(bodyStack, node);
            }

            // 入力ソケット一覧
            foreach (var inSock in spec.Inputs)
            {
                bodyStack.Children.Add(BuildInputRow(node, inSock));
            }

            rootStack.Children.Add(bodyStack);
            cardBorder.Child = rootStack;
            return cardBorder;
        }

        private void BuildObjectInfoPickerRow(StackPanel bodyStack, GeoNodeData node)
        {
            var pickBtn = new Button
            {
                Style = (Style)FindResource("NodeToolBtn"),
                Content = "シーンから対象を選択 ▾",
                Margin = new Thickness(8, 2, 8, 4),
                Padding = new Thickness(6, 2, 6, 2),
                FontSize = 10.5
            };
            pickBtn.Click += (s, e) =>
            {
                e.Handled = true;
                if (_vm == null) return;
                var targets = _vm.GetAvailableSceneModifierTargets();
                var menu = new ContextMenu
                {
                    Style = (Style)FindResource("DarkContextMenu"),
                    PlacementTarget = pickBtn,
                    Placement = PlacementMode.Bottom
                };
                var itemStyle = (Style)FindResource("DarkMenuItem");
                if (targets.Count == 0)
                {
                    menu.Items.Add(new MenuItem
                    {
                        Header = "(他に3Dモデル/図形がありません)",
                        Style = itemStyle,
                        IsEnabled = false
                    });
                }
                else
                {
                    foreach (var tgt in targets)
                    {
                        int layer = tgt.Layer;
                        var mi = new MenuItem
                        {
                            Header = $"Layer {layer}: {tgt.Label}",
                            Style = itemStyle
                        };
                        mi.Click += (_, _) =>
                        {
                            _vm?.MutateActiveGeometryNodeGraph(g =>
                            {
                                var tn = g.FindNode(node.Id);
                                tn?.SetInt("Layer", layer);
                            }, recordUndo: true);
                        };
                        menu.Items.Add(mi);
                    }
                }
                _activeContextMenu = menu;
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => menu.IsOpen = true));
            };
            bodyStack.Children.Add(pickBtn);
        }

        private void BuildColorRampInlineSection(StackPanel bodyStack, GeoNodeData node)
        {
            var stops = GeoRampStop.ParseRampStops(node.GetString("RampStops", ""));

            var gradBrush = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
            void RefreshGradient(List<GeoRampStop> curStops)
            {
                gradBrush.GradientStops.Clear();
                foreach (var st in curStops.OrderBy(s => s.Position))
                {
                    byte r = (byte)Math.Clamp((int)MathF.Round(st.R * 255f), 0, 255);
                    byte g = (byte)Math.Clamp((int)MathF.Round(st.G * 255f), 0, 255);
                    byte b = (byte)Math.Clamp((int)MathF.Round(st.B * 255f), 0, 255);
                    gradBrush.GradientStops.Add(new GradientStop(Color.FromRgb(r, g, b), st.Position));
                }
            }
            RefreshGradient(stops);

            var gradBar = new Border
            {
                Height = 14,
                Margin = new Thickness(8, 3, 8, 4),
                CornerRadius = new CornerRadius(3),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x45, 0x4C, 0x5A)),
                BorderThickness = new Thickness(1),
                Background = gradBrush
            };
            bodyStack.Children.Add(gradBar);

            var btnRow = new UniformGrid { Columns = 3, Margin = new Thickness(8, 0, 8, 4) };
            var toolBtnStyle = (Style)FindResource("NodeToolBtn");

            var addStopBtn = new Button { Style = toolBtnStyle, Content = "+ 追加", Padding = new Thickness(2, 2, 2, 2), Margin = new Thickness(0, 0, 2, 0), FontSize = 10 };
            addStopBtn.Click += (s, e) =>
            {
                e.Handled = true;
                _vm?.MutateActiveGeometryNodeGraph(g =>
                {
                    var tn = g.FindNode(node.Id);
                    if (tn == null) return;
                    var cur = GeoRampStop.ParseRampStops(tn.GetString("RampStops", ""));
                    cur.Add(new GeoRampStop(0.5f, 0.5f));
                    cur.Sort((a, b) => a.Position.CompareTo(b.Position));
                    tn.SetString("RampStops", GeoRampStop.SerializeRampStops(cur));
                }, recordUndo: true);
            };
            btnRow.Children.Add(addStopBtn);

            var flipBtn = new Button { Style = toolBtnStyle, Content = "反転", Padding = new Thickness(2, 2, 2, 2), Margin = new Thickness(1, 0, 1, 0), FontSize = 10 };
            flipBtn.Click += (s, e) =>
            {
                e.Handled = true;
                _vm?.MutateActiveGeometryNodeGraph(g =>
                {
                    var tn = g.FindNode(node.Id);
                    if (tn == null) return;
                    var cur = GeoRampStop.ParseRampStops(tn.GetString("RampStops", ""));
                    foreach (var st in cur) st.Position = Math.Clamp(1f - st.Position, 0f, 1f);
                    cur.Sort((a, b) => a.Position.CompareTo(b.Position));
                    tn.SetString("RampStops", GeoRampStop.SerializeRampStops(cur));
                }, recordUndo: true);
            };
            btnRow.Children.Add(flipBtn);

            var resetBtn = new Button { Style = toolBtnStyle, Content = "初期化", Padding = new Thickness(2, 2, 2, 2), Margin = new Thickness(2, 0, 0, 0), FontSize = 10 };
            resetBtn.Click += (s, e) =>
            {
                e.Handled = true;
                _vm?.MutateActiveGeometryNodeGraph(g =>
                {
                    var tn = g.FindNode(node.Id);
                    tn?.SetString("RampStops", GeoRampStop.SerializeRampStops(GeoRampStop.CreateDefaultStops()));
                }, recordUndo: true);
            };
            btnRow.Children.Add(resetBtn);
            bodyStack.Children.Add(btnRow);

            for (int i = 0; i < stops.Count; i++)
            {
                int stopIdx = i;
                var stop = stops[i];
                var row = new Grid { Margin = new Thickness(8, 1.5, 8, 1.5) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                if (stops.Count > 2)
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                byte sr = (byte)Math.Clamp((int)MathF.Round(stop.R * 255f), 0, 255);
                byte sg = (byte)Math.Clamp((int)MathF.Round(stop.G * 255f), 0, 255);
                byte sb = (byte)Math.Clamp((int)MathF.Round(stop.B * 255f), 0, 255);
                var swatch = new Border
                {
                    Width = 14,
                    Height = 18,
                    CornerRadius = new CornerRadius(2),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0x4A, 0x52, 0x62)),
                    BorderThickness = new Thickness(1),
                    Background = new SolidColorBrush(Color.FromRgb(sr, sg, sb)),
                    VerticalAlignment = VerticalAlignment.Center
                };
                row.Children.Add(swatch);

                void MutateStop(float? newPos, float? newLum, bool commit)
                {
                    if (newPos.HasValue) stops[stopIdx].Position = Math.Clamp(newPos.Value, 0f, 1f);
                    if (newLum.HasValue)
                    {
                        float c = Math.Clamp(newLum.Value, 0f, 1f);
                        stops[stopIdx].Brightness = c;
                        stops[stopIdx].R = c;
                        stops[stopIdx].G = c;
                        stops[stopIdx].B = c;
                        byte cb = (byte)Math.Clamp((int)MathF.Round(c * 255f), 0, 255);
                        swatch.Background = new SolidColorBrush(Color.FromRgb(cb, cb, cb));
                    }
                    RefreshGradient(stops);
                    string ser = GeoRampStop.SerializeRampStops(stops);
                    node.SetString("RampStops", ser);
                    ScheduleParamMutate(g =>
                    {
                        var tn = g.FindNode(node.Id);
                        tn?.SetString("RampStops", ser);
                    }, immediate: commit, recordUndo: commit);
                }

                var posBar = CreateBlenderSliderBar("位置", stop.Position, 0.0, 1.0, false,
                    val => MutateStop((float)val, null, commit: false),
                    val => MutateStop((float)val, null, commit: true));
                posBar.Margin = new Thickness(3, 0, 2, 0);
                Grid.SetColumn(posBar, 1);
                row.Children.Add(posBar);

                var lumBar = CreateBlenderSliderBar("値", stop.Brightness, 0.0, 1.0, false,
                    val => MutateStop(null, (float)val, commit: false),
                    val => MutateStop(null, (float)val, commit: true));
                lumBar.Margin = new Thickness(2, 0, 0, 0);
                Grid.SetColumn(lumBar, 2);
                row.Children.Add(lumBar);

                if (stops.Count > 2)
                {
                    var delBtn = new Button
                    {
                        Style = toolBtnStyle,
                        Content = "-",
                        Width = 18,
                        Height = 18,
                        Padding = new Thickness(0),
                        Margin = new Thickness(3, 0, 0, 0),
                        FontSize = 11
                    };
                    delBtn.Click += (s, e) =>
                    {
                        e.Handled = true;
                        _vm?.MutateActiveGeometryNodeGraph(g =>
                        {
                            var tn = g.FindNode(node.Id);
                            if (tn == null) return;
                            var cur = GeoRampStop.ParseRampStops(tn.GetString("RampStops", ""));
                            if (cur.Count > 2 && stopIdx < cur.Count)
                            {
                                cur.RemoveAt(stopIdx);
                                tn.SetString("RampStops", GeoRampStop.SerializeRampStops(cur));
                            }
                        }, recordUndo: true);
                    };
                    Grid.SetColumn(delBtn, 3);
                    row.Children.Add(delBtn);
                }

                bodyStack.Children.Add(row);
            }
        }

        private UIElement BuildOutputRow(GeoNodeData node, GeoSocketDef sock)
        {
            var grid = new Grid { Margin = new Thickness(8, 2, -6, 2), MinHeight = 20 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock
            {
                Text = sock.Label,
                Foreground = new SolidColorBrush(Color.FromRgb(0xD2, 0xD6, 0xDF)),
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            grid.Children.Add(label);

            var pin = CreatePinEllipse(sock.Kind);
            Grid.SetColumn(pin, 1);
            grid.Children.Add(pin);
            _pinEllipses[(node.Id, sock.Name, true)] = pin;

            pin.MouseLeftButtonDown += (s, e) =>
            {
                e.Handled = true;
                StartWiring(node.Id, sock.Name, isOutput: true);
            };
            pin.MouseLeftButtonUp += (s, e) =>
            {
                if (_isWiring)
                {
                    e.Handled = true;
                    CompleteWiring(node.Id, sock.Name, targetIsOutput: true);
                }
            };

            return grid;
        }

        private UIElement BuildModeOptionRow(GeoNodeData node, GeoNodeModeOption opt)
        {
            var container = new Grid { Margin = new Thickness(8, 3, 8, 3) };
            container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
            container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var lbl = new TextBlock
            {
                Text = opt.Label,
                Foreground = new SolidColorBrush(Color.FromRgb(0xA4, 0xAC, 0xBA)),
                FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            container.Children.Add(lbl);

            var combo = new ComboBox
            {
                Style = (Style)FindResource("DarkNodeCombo"),
                Height = 22,
                FontSize = 10.5
            };
            foreach (var choice in opt.Choices)
            {
                combo.Items.Add(new ComboBoxItem { Content = choice.Label, Tag = choice.Value });
            }

            string currentVal = node.GetString(opt.ParamKey, opt.DefaultValue);
            foreach (ComboBoxItem item in combo.Items)
            {
                if (string.Equals(item.Tag as string, currentVal, StringComparison.Ordinal))
                {
                    combo.SelectedItem = item;
                    break;
                }
            }
            if (combo.SelectedItem == null && combo.Items.Count > 0) combo.SelectedIndex = 0;

            combo.SelectionChanged += (s, e) =>
            {
                if (_suppressUiEvents) return;
                if (combo.SelectedItem is ComboBoxItem sel && sel.Tag is string v)
                {
                    node.SetString(opt.ParamKey, v);
                    ScheduleParamMutate(g =>
                    {
                        var target = g.FindNode(node.Id);
                        target?.SetString(opt.ParamKey, v);
                    }, immediate: true, recordUndo: true);
                }
            };

            Grid.SetColumn(combo, 1);
            container.Children.Add(combo);
            return container;
        }

        private UIElement BuildInputRow(GeoNodeData node, GeoSocketDef sock)
        {
            bool isLinked = _graph?.FindLinkTo(node.Id, sock.Name) != null;

            var outer = new StackPanel { Margin = new Thickness(-6, 2, 8, 2) };

            var topGrid = new Grid { MinHeight = 20 };
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var pin = CreatePinEllipse(sock.Kind);
            topGrid.Children.Add(pin);
            _pinEllipses[(node.Id, sock.Name, false)] = pin;

            pin.MouseLeftButtonDown += (s, e) =>
            {
                e.Handled = true;
                var existing = _graph?.FindLinkTo(node.Id, sock.Name);
                if (existing != null)
                {
                    int fromId = existing.FromNodeId;
                    string fromSock = existing.FromSocket;
                    _vm?.MutateActiveGeometryNodeGraph(g => g.DisconnectInput(node.Id, sock.Name), recordUndo: true);
                    StartWiring(fromId, fromSock, isOutput: true);
                }
                else
                {
                    StartWiring(node.Id, sock.Name, isOutput: false);
                }
            };
            pin.MouseLeftButtonUp += (s, e) =>
            {
                if (_isWiring)
                {
                    e.Handled = true;
                    CompleteWiring(node.Id, sock.Name, targetIsOutput: false);
                }
            };

            // リンク済みまたは Geometry ソケットはラベルのみ表示
            if (isLinked || sock.Kind == GeoSocketKind.Geometry)
            {
                var lbl = new TextBlock
                {
                    Text = sock.Label,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xCD, 0xD6)),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0)
                };
                Grid.SetColumn(lbl, 1);
                topGrid.Children.Add(lbl);
                outer.Children.Add(topGrid);
                return outer;
            }

            string paramKey = string.IsNullOrEmpty(sock.ParamKey) ? sock.Name : sock.ParamKey;

            // 未接続スカラー/Bool/Int/Vector のインライン編集UI
            if (sock.Kind == GeoSocketKind.Bool)
            {
                var cb = new CheckBox
                {
                    Content = sock.Label,
                    IsChecked = node.GetBool(paramKey, sock.DefaultBool),
                    Foreground = new SolidColorBrush(Color.FromRgb(0xD2, 0xD6, 0xDF)),
                    FontSize = 11,
                    Margin = new Thickness(6, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                cb.Checked += (s, e) => OnBoolChanged(node.Id, paramKey, true);
                cb.Unchecked += (s, e) => OnBoolChanged(node.Id, paramKey, false);
                Grid.SetColumn(cb, 1);
                topGrid.Children.Add(cb);
                outer.Children.Add(topGrid);
            }
            else if (sock.Kind == GeoSocketKind.Float || sock.Kind == GeoSocketKind.Int)
            {
                bool isInt = sock.Kind == GeoSocketKind.Int || sock.IsIntegerSlider;
                double initial = sock.Kind == GeoSocketKind.Int
                    ? node.GetInt(paramKey, sock.DefaultInt)
                    : node.GetFloat(paramKey, sock.DefaultFloat);

                var sliderBar = CreateBlenderSliderBar(
                    sock.Label,
                    initial,
                    sock.Min,
                    sock.Max,
                    isInt,
                    onValueChanging: val =>
                    {
                        if (isInt) node.SetInt(paramKey, (int)Math.Round(val));
                        else node.SetFloat(paramKey, (float)val);

                        ScheduleParamMutate(g =>
                        {
                            var t = g.FindNode(node.Id);
                            if (t == null) return;
                            if (isInt) t.SetInt(paramKey, (int)Math.Round(val));
                            else t.SetFloat(paramKey, (float)val);
                        }, immediate: false, recordUndo: false);
                    },
                    onValueCommitted: val =>
                    {
                        if (isInt) node.SetInt(paramKey, (int)Math.Round(val));
                        else node.SetFloat(paramKey, (float)val);

                        ScheduleParamMutate(g =>
                        {
                            var t = g.FindNode(node.Id);
                            if (t == null) return;
                            if (isInt) t.SetInt(paramKey, (int)Math.Round(val));
                            else t.SetFloat(paramKey, (float)val);
                        }, immediate: true, recordUndo: true);
                    });

                sliderBar.Margin = new Thickness(6, 0, 0, 0);
                Grid.SetColumn(sliderBar, 1);
                topGrid.Children.Add(sliderBar);
                outer.Children.Add(topGrid);
            }
            else if (sock.Kind == GeoSocketKind.Vector)
            {
                var lbl = new TextBlock
                {
                    Text = sock.Label,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xCD, 0xD6)),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0)
                };
                Grid.SetColumn(lbl, 1);
                topGrid.Children.Add(lbl);
                outer.Children.Add(topGrid);

                Vector3 defaultVec = ToVector3(sock.DefaultVector);
                Vector3 vec = node.GetVector(paramKey, defaultVec);
                string[] axisLabels = { "X", "Y", "Z" };
                for (int axis = 0; axis < 3; axis++)
                {
                    int axIdx = axis;
                    float axVal = axis == 0 ? vec.X : axis == 1 ? vec.Y : vec.Z;
                    var axBar = CreateBlenderSliderBar(
                        axisLabels[axis],
                        axVal,
                        sock.Min,
                        sock.Max,
                        isInteger: false,
                        onValueChanging: val =>
                        {
                            var cur = node.GetVector(paramKey, defaultVec);
                            cur = SetAxis(cur, axIdx, (float)val);
                            node.SetVector(paramKey, cur);
                            ScheduleParamMutate(g =>
                            {
                                var t = g.FindNode(node.Id);
                                if (t != null) t.SetVector(paramKey, SetAxis(t.GetVector(paramKey, defaultVec), axIdx, (float)val));
                            }, immediate: false, recordUndo: false);
                        },
                        onValueCommitted: val =>
                        {
                            var cur = node.GetVector(paramKey, defaultVec);
                            cur = SetAxis(cur, axIdx, (float)val);
                            node.SetVector(paramKey, cur);
                            ScheduleParamMutate(g =>
                            {
                                var t = g.FindNode(node.Id);
                                if (t != null) t.SetVector(paramKey, SetAxis(t.GetVector(paramKey, defaultVec), axIdx, (float)val));
                            }, immediate: true, recordUndo: true);
                        });
                    axBar.Margin = new Thickness(16, 2, 0, 0);
                    outer.Children.Add(axBar);
                }
            }

            return outer;
        }

        private static Vector3 ToVector3(float[]? arr)
            => arr != null && arr.Length >= 3 ? new Vector3(arr[0], arr[1], arr[2]) : Vector3.Zero;

        private static Vector3 SetAxis(Vector3 v, int axis, float val) => axis switch
        {
            0 => new Vector3(val, v.Y, v.Z),
            1 => new Vector3(v.X, val, v.Z),
            _ => new Vector3(v.X, v.Y, val)
        };

        private void OnBoolChanged(int nodeId, string paramKey, bool value)
        {
            if (_suppressUiEvents) return;
            ScheduleParamMutate(g =>
            {
                var t = g.FindNode(nodeId);
                t?.SetBool(paramKey, value);
            }, immediate: true, recordUndo: true);
        }

        private static Ellipse CreatePinEllipse(GeoSocketKind kind)
        {
            Color c = kind switch
            {
                GeoSocketKind.Geometry => Color.FromRgb(0x00, 0xD6, 0xA3),
                GeoSocketKind.Float => Color.FromRgb(0xA1, 0xA1, 0xA1),
                GeoSocketKind.Int => Color.FromRgb(0x59, 0x8C, 0x5C),
                GeoSocketKind.Bool => Color.FromRgb(0xCC, 0xA6, 0xD6),
                GeoSocketKind.Vector => Color.FromRgb(0x63, 0x63, 0xC7),
                _ => Colors.White
            };

            return new Ellipse
            {
                Width = 11,
                Height = 11,
                Fill = new SolidColorBrush(c),
                Stroke = new SolidColorBrush(Color.FromRgb(0x14, 0x16, 0x19)),
                StrokeThickness = 1.5,
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        private FrameworkElement CreateBlenderSliderBar(
            string label,
            double initialValue,
            double min,
            double max,
            bool isInteger,
            Action<double> onValueChanging,
            Action<double> onValueCommitted)
        {
            double current = Math.Clamp(initialValue, min, max);
            if (isInteger) current = Math.Round(current);

            var host = new Grid
            {
                Height = 20,
                Background = new SolidColorBrush(Color.FromRgb(0x2F, 0x33, 0x3C)),
                ClipToBounds = true,
                Cursor = Cursors.SizeWE
            };

            var border = new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x41, 0x47, 0x54)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Child = host
            };

            double span = Math.Max(1e-6, max - min);
            var fillRect = new Rectangle
            {
                Fill = new SolidColorBrush(Color.FromRgb(0x3D, 0x68, 0x9C)),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            host.Children.Add(fillRect);

            var contentGrid = new Grid { Margin = new Thickness(6, 0, 6, 0), IsHitTestVisible = false };
            contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameTb = new TextBlock
            {
                Text = label,
                Foreground = new SolidColorBrush(Color.FromRgb(0xD8, 0xDC, 0xE3)),
                FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var valTb = new TextBlock
            {
                Foreground = Brushes.White,
                FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0)
            };
            Grid.SetColumn(valTb, 1);
            contentGrid.Children.Add(nameTb);
            contentGrid.Children.Add(valTb);
            host.Children.Add(contentGrid);

            void UpdateVisual()
            {
                double frac = Math.Clamp((current - min) / span, 0.0, 1.0);
                fillRect.Width = Math.Max(0, host.ActualWidth * frac);
                valTb.Text = isInteger
                    ? ((int)Math.Round(current)).ToString(CultureInfo.InvariantCulture)
                    : current.ToString("0.###", CultureInfo.InvariantCulture);
            }

            host.SizeChanged += (s, e) => UpdateVisual();
            UpdateVisual();

            bool dragging = false;
            bool moved = false;
            Point dragStart = default;
            double dragStartVal = current;

            host.MouseLeftButtonDown += (s, e) =>
            {
                e.Handled = true;
                if (e.ClickCount == 2)
                {
                    OpenInlineNumberEditor(border, host, current, min, max, isInteger, v =>
                    {
                        current = v;
                        UpdateVisual();
                        onValueCommitted(current);
                    });
                    return;
                }

                dragging = true;
                moved = false;
                dragStart = e.GetPosition(host);
                dragStartVal = current;
                host.CaptureMouse();
            };

            host.MouseMove += (s, e) =>
            {
                if (!dragging) return;
                var curPt = e.GetPosition(host);
                double dx = curPt.X - dragStart.X;
                if (Math.Abs(dx) > 2.0) moved = true;
                if (!moved) return;

                bool fine = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                double sensitivity = fine ? 0.15 : 1.0;
                double width = Math.Max(80.0, host.ActualWidth);
                double next = dragStartVal + (dx / width) * span * sensitivity;
                next = Math.Clamp(next, min, max);
                if (isInteger) next = Math.Round(next);

                if (Math.Abs(next - current) > 1e-6)
                {
                    current = next;
                    UpdateVisual();
                    onValueChanging(current);
                }
            };

            host.MouseLeftButtonUp += (s, e) =>
            {
                if (!dragging) return;
                dragging = false;
                host.ReleaseMouseCapture();
                if (!moved)
                {
                    OpenInlineNumberEditor(border, host, current, min, max, isInteger, v =>
                    {
                        current = v;
                        UpdateVisual();
                        onValueCommitted(current);
                    });
                }
                else
                {
                    onValueCommitted(current);
                }
            };

            return border;
        }

        private static void OpenInlineNumberEditor(
            Border border,
            Grid host,
            double current,
            double min,
            double max,
            bool isInteger,
            Action<double> onAccepted)
        {
            var tb = new TextBox
            {
                Text = isInteger
                    ? ((int)Math.Round(current)).ToString(CultureInfo.InvariantCulture)
                    : current.ToString("0.####", CultureInfo.InvariantCulture),
                Background = new SolidColorBrush(Color.FromRgb(0x18, 0x1A, 0x1F)),
                Foreground = Brushes.White,
                CaretBrush = Brushes.White,
                BorderThickness = new Thickness(0),
                FontSize = 10.5,
                Padding = new Thickness(4, 1, 4, 1),
                VerticalContentAlignment = VerticalAlignment.Center
            };

            bool closed = false;
            void Commit(bool accept)
            {
                if (closed) return;
                closed = true;
                host.Children.Remove(tb);
                border.BorderBrush = new SolidColorBrush(Color.FromRgb(0x41, 0x47, 0x54));
                if (accept && double.TryParse(tb.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                {
                    parsed = Math.Clamp(parsed, min, max);
                    if (isInteger) parsed = Math.Round(parsed);
                    onAccepted(parsed);
                }
            }

            tb.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { e.Handled = true; Commit(true); }
                else if (e.Key == Key.Escape) { e.Handled = true; Commit(false); }
            };
            tb.LostFocus += (s, e) => Commit(true);

            border.BorderBrush = new SolidColorBrush(Color.FromRgb(0x64, 0xA8, 0xF4));
            host.Children.Add(tb);
            tb.Focus();
            tb.SelectAll();
        }

        private static Color ParseColor(string hex, Color fallback)
        {
            try
            {
                return (Color)ColorConverter.ConvertFromString(hex);
            }
            catch
            {
                return fallback;
            }
        }

        #endregion

        #region Selection & Links Rendering

        private void SelectNode(int nodeId, bool additive)
        {
            if (additive)
            {
                if (_selectedNodeIds.Contains(nodeId))
                {
                    _selectedNodeIds.Remove(nodeId);
                    if (_primarySelectedNodeId == nodeId)
                    {
                        _primarySelectedNodeId = _selectedNodeIds.Count > 0 ? _selectedNodeIds.First() : -1;
                    }
                }
                else
                {
                    _selectedNodeIds.Add(nodeId);
                    _primarySelectedNodeId = nodeId;
                }
            }
            else
            {
                _selectedNodeIds.Clear();
                _selectedNodeIds.Add(nodeId);
                _primarySelectedNodeId = nodeId;
            }

            UpdateSelectionVisuals();
        }

        private void UpdateSelectionVisuals()
        {
            foreach (var kv in _nodeCards)
            {
                if (kv.Value is Border border)
                {
                    bool isSel = _selectedNodeIds.Contains(kv.Key);
                    bool isPrimary = kv.Key == _primarySelectedNodeId;
                    border.BorderBrush = new SolidColorBrush(isPrimary
                        ? Color.FromRgb(0xF5, 0x9E, 0x0B)
                        : isSel ? Color.FromRgb(0x64, 0xA8, 0xF4) : Color.FromRgb(0x3D, 0x43, 0x4E));
                    border.BorderThickness = new Thickness(isSel ? 2 : 1);
                }
            }
        }

        private bool TryGetPinCenterInWorld(int nodeId, string socketName, bool isOutput, out Point pt)
        {
            if (_pinRelOffsets.TryGetValue((nodeId, socketName, isOutput), out var rel) &&
                _nodeCards.TryGetValue(nodeId, out var card))
            {
                double x = Canvas.GetLeft(card);
                double y = Canvas.GetTop(card);
                if (double.IsNaN(x)) x = 0;
                if (double.IsNaN(y)) y = 0;
                pt = new Point(x + rel.X, y + rel.Y);
                return true;
            }

            if (_pinEllipses.TryGetValue((nodeId, socketName, isOutput), out var ell) && ell.IsLoaded)
            {
                try
                {
                    pt = ell.TransformToAncestor(WorldCanvas).Transform(new Point(ell.Width * 0.5, ell.Height * 0.5));
                    return true;
                }
                catch { }
            }

            pt = default;
            return false;
        }

        private void RedrawAllLinks()
        {
            LinksCanvas.Children.Clear();
            if (_graph == null) return;

            foreach (var link in _graph.Links)
            {
                if (!TryGetPinCenterInWorld(link.FromNodeId, link.FromSocket, isOutput: true, out var p1)) continue;
                if (!TryGetPinCenterInWorld(link.ToNodeId, link.ToSocket, isOutput: false, out var p2)) continue;

                var fromNode = _graph.FindNode(link.FromNodeId);
                GeoSocketKind kind = GeoSocketKind.Float;
                if (fromNode != null)
                {
                    var spec = GeoNodeRegistry.GetSpec(fromNode.Type);
                    var sdef = spec.Outputs.FirstOrDefault(o => string.Equals(o.Name, link.FromSocket, StringComparison.Ordinal));
                    if (sdef != null) kind = sdef.Kind;
                }

                bool isInsertHighlight = ReferenceEquals(link, _hoveredInsertLink);
                Color strokeColor = isInsertHighlight
                    ? Color.FromRgb(0xFA, 0xCC, 0x15)
                    : kind switch
                    {
                        GeoSocketKind.Geometry => Color.FromRgb(0x00, 0xD6, 0xA3),
                        GeoSocketKind.Int => Color.FromRgb(0x6D, 0xB8, 0x72),
                        GeoSocketKind.Bool => Color.FromRgb(0xCC, 0xA6, 0xD6),
                        GeoSocketKind.Vector => Color.FromRgb(0x7C, 0x82, 0xEB),
                        _ => Color.FromRgb(0xC2, 0xC6, 0xCE)
                    };

                var path = BuildBezierWirePath(p1, p2, strokeColor, thickness: isInsertHighlight ? 4.0 : 2.2);
                LinksCanvas.Children.Add(path);
            }

            if (_previewWirePath != null)
            {
                LinksCanvas.Children.Add(_previewWirePath);
            }
        }

        internal static bool TryFindAutoInsertSockets(
            GeometryNodeGraph graph,
            GeoNodeData node,
            GeoNodeLink link,
            out string inSocketName,
            out string outSocketName)
        {
            inSocketName = string.Empty;
            outSocketName = string.Empty;
            if (node.Type is GeoNodeType.GroupInput or GeoNodeType.GroupOutput)
                return false;
            if (link.FromNodeId == node.Id || link.ToNodeId == node.Id)
                return false;

            // 既に他に接続されているノードは誤挿入しない
            if (graph.Links.Any(l => l.FromNodeId == node.Id || l.ToNodeId == node.Id))
                return false;

            var fromNode = graph.FindNode(link.FromNodeId);
            var toNode = graph.FindNode(link.ToNodeId);
            if (fromNode == null || toNode == null) return false;

            var fromSpec = GeoNodeRegistry.GetSpec(fromNode.Type);
            var toSpec = GeoNodeRegistry.GetSpec(toNode.Type);
            var fromDef = fromSpec.Outputs.FirstOrDefault(o => string.Equals(o.Name, link.FromSocket, StringComparison.Ordinal));
            var toDef = toSpec.Inputs.FirstOrDefault(i => string.Equals(i.Name, link.ToSocket, StringComparison.Ordinal));
            if (fromDef == null || toDef == null) return false;

            var nodeSpec = GeoNodeRegistry.GetSpec(node.Type);
            if (nodeSpec.Inputs.Count == 0 || nodeSpec.Outputs.Count == 0)
                return false;

            static bool IsNumeric(GeoSocketKind k) => k is GeoSocketKind.Float or GeoSocketKind.Int or GeoSocketKind.Bool or GeoSocketKind.Vector;

            GeoSocketDef? pickedIn = nodeSpec.Inputs.FirstOrDefault(s => s.Kind == fromDef.Kind);
            if (pickedIn == null && IsNumeric(fromDef.Kind))
            {
                pickedIn = nodeSpec.Inputs.FirstOrDefault(s => IsNumeric(s.Kind));
            }
            if (pickedIn == null) return false;

            GeoSocketDef? pickedOut = nodeSpec.Outputs.FirstOrDefault(s => s.Kind == toDef.Kind);
            if (pickedOut == null && IsNumeric(toDef.Kind))
            {
                pickedOut = nodeSpec.Outputs.FirstOrDefault(s => IsNumeric(s.Kind));
            }
            if (pickedOut == null) return false;

            inSocketName = pickedIn.Name;
            outSocketName = pickedOut.Name;
            return true;
        }

        private GeoNodeLink? FindHoveredAutoInsertLink(GeoNodeData draggedNode)
        {
            if (_graph == null || !_nodeCards.TryGetValue(draggedNode.Id, out var card))
                return null;

            double cw = card.ActualWidth > 0 ? card.ActualWidth : GeoNodeRegistry.GetSpec(draggedNode.Type).DefaultWidth;
            double ch = card.ActualHeight > 0 ? card.ActualHeight : 110;
            var cardRect = new Rect(draggedNode.X, draggedNode.Y, cw, ch);
            var cardCenter = new Point(draggedNode.X + cw * 0.5, draggedNode.Y + ch * 0.5);

            GeoNodeLink? best = null;
            double bestDist2 = double.MaxValue;

            foreach (var link in _graph.Links)
            {
                if (!TryFindAutoInsertSockets(_graph, draggedNode, link, out _, out _))
                    continue;
                if (!TryGetPinCenterInWorld(link.FromNodeId, link.FromSocket, isOutput: true, out var p1))
                    continue;
                if (!TryGetPinCenterInWorld(link.ToNodeId, link.ToSocket, isOutput: false, out var p2))
                    continue;

                double dx = Math.Max(42.0, Math.Abs(p2.X - p1.X) * 0.52);
                var c1 = new Point(p1.X + dx, p1.Y);
                var c2 = new Point(p2.X - dx, p2.Y);

                for (int s = 1; s <= 15; s++)
                {
                    double t = s / 16.0;
                    double omt = 1.0 - t;
                    double x = omt * omt * omt * p1.X
                             + 3 * omt * omt * t * c1.X
                             + 3 * omt * t * t * c2.X
                             + t * t * t * p2.X;
                    double y = omt * omt * omt * p1.Y
                             + 3 * omt * omt * t * c1.Y
                             + 3 * omt * t * t * c2.Y
                             + t * t * t * p2.Y;
                    var sample = new Point(x, y);
                    if (cardRect.Contains(sample))
                    {
                        double d2 = (sample.X - cardCenter.X) * (sample.X - cardCenter.X)
                                  + (sample.Y - cardCenter.Y) * (sample.Y - cardCenter.Y);
                        if (d2 < bestDist2)
                        {
                            bestDist2 = d2;
                            best = link;
                        }
                    }
                }
            }

            return best;
        }

        private static Path BuildBezierWirePath(Point p1, Point p2, Color color, double thickness, bool dashed = false)
        {
            double dx = Math.Max(42.0, Math.Abs(p2.X - p1.X) * 0.52);
            var c1 = new Point(p1.X + dx, p1.Y);
            var c2 = new Point(p2.X - dx, p2.Y);

            var fig = new PathFigure { StartPoint = p1, IsClosed = false };
            fig.Segments.Add(new BezierSegment(c1, c2, p2, isStroked: true));
            var geom = new PathGeometry();
            geom.Figures.Add(fig);

            var path = new Path
            {
                Data = geom,
                Stroke = new SolidColorBrush(color),
                StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            if (dashed) path.StrokeDashArray = new DoubleCollection { 4, 3 };
            return path;
        }

        #endregion

        #region Wiring & Canvas Interaction

        private void StartWiring(int nodeId, string socketName, bool isOutput)
        {
            _isWiring = true;
            _wireSourceNodeId = nodeId;
            _wireSourceSocket = socketName;
            _wireSourceIsOutput = isOutput;

            if (TryGetPinCenterInWorld(nodeId, socketName, isOutput, out var startPt))
            {
                _previewWirePath = BuildBezierWirePath(startPt, startPt, Color.FromRgb(0xFA, 0xCC, 0x15), 2.0, dashed: true);
                RedrawAllLinks();
            }
            GraphSurface.CaptureMouse();
        }

        private void CompleteWiring(int targetNodeId, string targetSocket, bool targetIsOutput)
        {
            _isWiring = false;
            _previewWirePath = null;
            GraphSurface.ReleaseMouseCapture();

            if (_wireSourceIsOutput == targetIsOutput || _wireSourceNodeId == targetNodeId)
            {
                RedrawAllLinks();
                return;
            }

            int fromId = _wireSourceIsOutput ? _wireSourceNodeId : targetNodeId;
            string fromSock = _wireSourceIsOutput ? _wireSourceSocket : targetSocket;
            int toId = _wireSourceIsOutput ? targetNodeId : _wireSourceNodeId;
            string toSock = _wireSourceIsOutput ? targetSocket : _wireSourceSocket;

            _vm?.MutateActiveGeometryNodeGraph(g => g.Connect(fromId, fromSock, toId, toSock), recordUndo: true);
        }

        private void GraphSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            Focus();
            if (_graph == null) return;

            if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0)
            {
                BeginPan(e.GetPosition(GraphSurface));
                e.Handled = true;
                return;
            }

            _isBoxSelecting = true;
            _boxSelectAdditive = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            _boxStartScreen = e.GetPosition(GraphSurface);
            _boxInitialSelection = new HashSet<int>(_selectedNodeIds);
            SelectionBoxRect.Visibility = Visibility.Visible;
            Canvas.SetLeft(SelectionBoxRect, _boxStartScreen.X);
            Canvas.SetTop(SelectionBoxRect, _boxStartScreen.Y);
            SelectionBoxRect.Width = 0;
            SelectionBoxRect.Height = 0;
            GraphSurface.CaptureMouse();
            e.Handled = true;
        }

        private void GraphSurface_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                BeginPan(e.GetPosition(GraphSurface));
                e.Handled = true;
            }
        }

        private void GraphSurface_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Middle && _isPanning)
            {
                _isPanning = false;
                GraphSurface.ReleaseMouseCapture();
                e.Handled = true;
            }
        }

        private void BeginPan(Point screenPt)
        {
            _isPanning = true;
            _panStartScreen = screenPt;
            _panStartOrigin = _pan;
            GraphSurface.CaptureMouse();
        }

        private void GraphSurface_MouseMove(object sender, MouseEventArgs e)
        {
            var curScreen = e.GetPosition(GraphSurface);

            if (_isPanning)
            {
                _pan = new Point(_panStartOrigin.X + (curScreen.X - _panStartScreen.X), _panStartOrigin.Y + (curScreen.Y - _panStartScreen.Y));
                UpdatePanZoomTransform();
                return;
            }

            if (_isDraggingNode && _graph != null)
            {
                var curWorld = ScreenToWorld(curScreen);
                double dx = curWorld.X - _dragStartWorld.X;
                double dy = curWorld.Y - _dragStartWorld.Y;
                if (Math.Abs(dx) > 0.5 || Math.Abs(dy) > 0.5) _nodeMoveHasChanged = true;

                foreach (var kv in _dragStartNodePositions)
                {
                    var node = _graph.FindNode(kv.Key);
                    if (node == null) continue;
                    node.X = (float)(kv.Value.X + dx);
                    node.Y = (float)(kv.Value.Y + dy);
                    if (_nodeCards.TryGetValue(kv.Key, out var card))
                    {
                        Canvas.SetLeft(card, node.X);
                        Canvas.SetTop(card, node.Y);
                    }
                }

                _hoveredInsertLink = null;
                if (_dragStartNodePositions.Count == 1 && _nodeMoveHasChanged)
                {
                    int onlyId = _dragStartNodePositions.Keys.First();
                    var single = _graph.FindNode(onlyId);
                    if (single != null)
                        _hoveredInsertLink = FindHoveredAutoInsertLink(single);
                }

                RedrawAllLinks();
                return;
            }

            if (_isBoxSelecting && _graph != null)
            {
                double x = Math.Min(_boxStartScreen.X, curScreen.X);
                double y = Math.Min(_boxStartScreen.Y, curScreen.Y);
                double w = Math.Abs(curScreen.X - _boxStartScreen.X);
                double h = Math.Abs(curScreen.Y - _boxStartScreen.Y);
                Canvas.SetLeft(SelectionBoxRect, x);
                Canvas.SetTop(SelectionBoxRect, y);
                SelectionBoxRect.Width = w;
                SelectionBoxRect.Height = h;

                var w1 = ScreenToWorld(new Point(x, y));
                var w2 = ScreenToWorld(new Point(x + w, y + h));
                var boxRect = new Rect(w1, w2);

                _selectedNodeIds.Clear();
                if (_boxSelectAdditive)
                {
                    foreach (int id in _boxInitialSelection) _selectedNodeIds.Add(id);
                }

                foreach (var kv in _nodeCards)
                {
                    double nx = Canvas.GetLeft(kv.Value);
                    double ny = Canvas.GetTop(kv.Value);
                    double nw = kv.Value.ActualWidth > 0 ? kv.Value.ActualWidth : 190;
                    double nh = kv.Value.ActualHeight > 0 ? kv.Value.ActualHeight : 80;
                    if (boxRect.IntersectsWith(new Rect(nx, ny, nw, nh)))
                    {
                        _selectedNodeIds.Add(kv.Key);
                        _primarySelectedNodeId = kv.Key;
                    }
                }
                UpdateSelectionVisuals();
                return;
            }

            if (_isWiring)
            {
                var cursorWorld = ScreenToWorld(curScreen);
                if (TryGetPinCenterInWorld(_wireSourceNodeId, _wireSourceSocket, _wireSourceIsOutput, out var pinPt))
                {
                    var p1 = _wireSourceIsOutput ? pinPt : cursorWorld;
                    var p2 = _wireSourceIsOutput ? cursorWorld : pinPt;
                    _previewWirePath = BuildBezierWirePath(p1, p2, Color.FromRgb(0xFA, 0xCC, 0x15), 2.0, dashed: true);
                    RedrawAllLinks();
                }
            }
        }

        private void GraphSurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_isPanning)
            {
                _isPanning = false;
                GraphSurface.ReleaseMouseCapture();
                return;
            }

            if (_isDraggingNode)
            {
                _isDraggingNode = false;
                var insertCandidate = _hoveredInsertLink;
                _hoveredInsertLink = null;
                GraphSurface.ReleaseMouseCapture();
                if (_nodeMoveHasChanged && _graph != null && _vm != null)
                {
                    var movedSnapshot = _dragStartNodePositions.Keys
                        .Select(id => _graph.FindNode(id))
                        .Where(n => n != null)
                        .Select(n => (n!.Id, n.X, n.Y))
                        .ToList();

                    if (insertCandidate != null && movedSnapshot.Count == 1)
                    {
                        int singleId = movedSnapshot[0].Id;
                        var draggedNode = _graph.FindNode(singleId);
                        if (draggedNode != null &&
                            TryFindAutoInsertSockets(_graph, draggedNode, insertCandidate, out string inSock, out string outSock))
                        {
                            var candFrom = insertCandidate.FromNodeId;
                            var candFromSock = insertCandidate.FromSocket;
                            var candTo = insertCandidate.ToNodeId;
                            var candToSock = insertCandidate.ToSocket;
                            float nx = movedSnapshot[0].X;
                            float ny = movedSnapshot[0].Y;

                            _vm.MutateActiveGeometryNodeGraph(g =>
                            {
                                var target = g.FindNode(singleId);
                                if (target == null) return;
                                target.X = nx;
                                target.Y = ny;
                                g.DisconnectInput(candTo, candToSock);
                                g.Connect(candFrom, candFromSock, target.Id, inSock);
                                g.Connect(target.Id, outSock, candTo, candToSock);
                            }, recordUndo: true);
                            return;
                        }
                    }

                    _suppressSelfRefresh = true;
                    try
                    {
                        _vm.MutateActiveGeometryNodeGraph(g =>
                        {
                            foreach (var item in movedSnapshot)
                            {
                                var target = g.FindNode(item.Id);
                                if (target != null)
                                {
                                    target.X = item.X;
                                    target.Y = item.Y;
                                }
                            }
                        }, recordUndo: true);
                    }
                    finally
                    {
                        _suppressSelfRefresh = false;
                    }
                    RedrawAllLinks();
                }
                return;
            }

            if (_isBoxSelecting)
            {
                _isBoxSelecting = false;
                SelectionBoxRect.Visibility = Visibility.Collapsed;
                GraphSurface.ReleaseMouseCapture();
                if ((_boxStartScreen - e.GetPosition(GraphSurface)).Length < 4 && !_boxSelectAdditive)
                {
                    _selectedNodeIds.Clear();
                    _primarySelectedNodeId = -1;
                    UpdateSelectionVisuals();
                }
                return;
            }

            if (_isWiring)
            {
                // ドロップ先のピンが MouseLeftButtonUp で拾われなかった場合はヒットテストで補完
                var pt = e.GetPosition(WorldCanvas);
                foreach (var kv in _pinEllipses)
                {
                    if (kv.Key.isOutput == _wireSourceIsOutput || kv.Key.nodeId == _wireSourceNodeId) continue;
                    if (TryGetPinCenterInWorld(kv.Key.nodeId, kv.Key.socketName, kv.Key.isOutput, out var pinPt))
                    {
                        if ((pinPt - pt).Length <= 14.0)
                        {
                            CompleteWiring(kv.Key.nodeId, kv.Key.socketName, kv.Key.isOutput);
                            return;
                        }
                    }
                }

                _isWiring = false;
                _previewWirePath = null;
                GraphSurface.ReleaseMouseCapture();
                RedrawAllLinks();
            }
        }

        private void GraphSurface_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            _rightButtonDown = true;
            _rightDownPos = e.GetPosition(GraphSurface);
            _lastContextWorldPos = ScreenToWorld(_rightDownPos);
        }

        private void GraphSurface_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_rightButtonDown) return;
            _rightButtonDown = false;
            var cur = e.GetPosition(GraphSurface);
            if ((cur - _rightDownPos).Length < 5)
            {
                _lastContextWorldPos = ScreenToWorld(cur);
                OpenAddNodeContextMenu(GraphSurface, _lastContextWorldPos);
                e.Handled = true;
            }
        }

        private void GraphSurface_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            double factor = e.Delta > 0 ? 1.12 : 1.0 / 1.12;
            double nextZoom = Math.Clamp(_zoom * factor, 0.35, 2.2);
            var mouseScreen = e.GetPosition(GraphSurface);
            var worldBefore = ScreenToWorld(mouseScreen);
            _zoom = nextZoom;
            _pan = new Point(mouseScreen.X - worldBefore.X * _zoom, mouseScreen.Y - worldBefore.Y * _zoom);
            UpdatePanZoomTransform();
            e.Handled = true;
        }

        #endregion

        #region Commands & Context Menus

        public void OpenAddNodeMenuAtCursor()
        {
            var pt = Mouse.GetPosition(GraphSurface);
            if (pt.X < 0 || pt.Y < 0 || pt.X > GraphSurface.ActualWidth || pt.Y > GraphSurface.ActualHeight)
            {
                pt = new Point(GraphSurface.ActualWidth * 0.45, GraphSurface.ActualHeight * 0.45);
            }
            _lastContextWorldPos = ScreenToWorld(pt);
            OpenAddNodeContextMenu(GraphSurface, _lastContextWorldPos);
        }

        public void DeleteSelectedNodes()
        {
            if (_graph == null || _selectedNodeIds.Count == 0 || _vm == null) return;
            var targets = _selectedNodeIds.ToList();
            _vm.MutateActiveGeometryNodeGraph(g =>
            {
                foreach (int id in targets) g.RemoveNode(id);
            }, recordUndo: true);
        }

        public void DuplicateSelectedNodes()
        {
            if (_graph == null || _selectedNodeIds.Count == 0 || _vm == null) return;
            var copyIds = _selectedNodeIds
                .Where(id =>
                {
                    var n = _graph.FindNode(id);
                    return n != null && n.Type != GeoNodeType.GroupInput && n.Type != GeoNodeType.GroupOutput;
                })
                .ToList();
            if (copyIds.Count == 0) return;

            GeoNodeClipboard.CopySubgraph(_graph, copyIds);
            var center = new Point(_lastContextWorldPos.X + 40, _lastContextWorldPos.Y + 40);
            _vm.MutateActiveGeometryNodeGraph(g =>
            {
                var pastedIds = GeoNodeClipboard.Paste(g, new Vector2((float)center.X, (float)center.Y));
                _selectedNodeIds.Clear();
                foreach (int id in pastedIds)
                {
                    _selectedNodeIds.Add(id);
                    _primarySelectedNodeId = id;
                }
            }, recordUndo: true);
        }

        public void CopySelectedNodes()
        {
            if (_graph == null || _selectedNodeIds.Count == 0) return;
            GeoNodeClipboard.CopySubgraph(_graph, _selectedNodeIds);
        }

        public void PasteNodesAtCursorOrOffset()
        {
            if (!GeoNodeClipboard.HasData || _vm == null) return;
            if (_graph == null) _vm.EnsureGeometryNodesModifier();
            var pt = ScreenToWorld(Mouse.GetPosition(GraphSurface));
            if (double.IsNaN(pt.X) || double.IsInfinity(pt.X)) pt = _lastContextWorldPos;

            _vm.MutateActiveGeometryNodeGraph(g =>
            {
                var pastedIds = GeoNodeClipboard.Paste(g, new Vector2((float)pt.X, (float)pt.Y));
                _selectedNodeIds.Clear();
                foreach (int id in pastedIds)
                {
                    _selectedNodeIds.Add(id);
                    _primarySelectedNodeId = id;
                }
            }, recordUndo: true);
        }

        public void SelectAllNodes()
        {
            if (_graph == null) return;
            _selectedNodeIds.Clear();
            foreach (var n in _graph.Nodes)
            {
                _selectedNodeIds.Add(n.Id);
                _primarySelectedNodeId = n.Id;
            }
            UpdateSelectionVisuals();
        }

        public void CancelTransientInteractions()
        {
            FlushPendingInteractiveMutate(commitUndo: true);
            if (_isWiring)
            {
                _isWiring = false;
                _previewWirePath = null;
                GraphSurface.ReleaseMouseCapture();
                RedrawAllLinks();
            }
            if (_isDraggingNode)
            {
                _isDraggingNode = false;
                _hoveredInsertLink = null;
                GraphSurface.ReleaseMouseCapture();
                RedrawAllLinks();
            }
            if (_isBoxSelecting)
            {
                _isBoxSelecting = false;
                SelectionBoxRect.Visibility = Visibility.Collapsed;
                GraphSurface.ReleaseMouseCapture();
            }
            if (_isPanning)
            {
                _isPanning = false;
                GraphSurface.ReleaseMouseCapture();
            }
        }

        private void FrameAllNodes()
        {
            if (_graph == null || _graph.Nodes.Count == 0) return;
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var n in _graph.Nodes)
            {
                double w = _nodeCards.TryGetValue(n.Id, out var c) && c.ActualWidth > 0 ? c.ActualWidth : 200;
                double h = _nodeCards.TryGetValue(n.Id, out var c2) && c2.ActualHeight > 0 ? c2.ActualHeight : 140;
                minX = Math.Min(minX, n.X);
                minY = Math.Min(minY, n.Y);
                maxX = Math.Max(maxX, n.X + w);
                maxY = Math.Max(maxY, n.Y + h);
            }

            double viewW = Math.Max(200, GraphSurface.ActualWidth);
            double viewH = Math.Max(150, GraphSurface.ActualHeight);
            double gw = Math.Max(120, maxX - minX + 80);
            double gh = Math.Max(100, maxY - minY + 80);
            _zoom = Math.Clamp(Math.Min(viewW / gw, viewH / gh), 0.4, 1.35);
            double cx = (minX + maxX) * 0.5;
            double cy = (minY + maxY) * 0.5;
            _pan = new Point(viewW * 0.5 - cx * _zoom, viewH * 0.5 - cy * _zoom);
            UpdatePanZoomTransform();
        }

        private void OpenAddNodeContextMenu(FrameworkElement placementTarget, Point worldPos, bool placementBottom = false)
        {
            if (_vm == null || !_vm.HasGeometryNodesTarget) return;

            var menu = new ContextMenu
            {
                Style = (Style)FindResource("DarkContextMenu"),
                PlacementTarget = placementTarget,
                Placement = placementBottom ? PlacementMode.Bottom : PlacementMode.MousePoint
            };

            var itemStyle = (Style)FindResource("DarkMenuItem");
            var sepStyle = (Style)FindResource("DarkMenuSeparator");

            var grouped = GeoNodeRegistry.AllAddableSpecs()
                .GroupBy(s => s.Category);

            foreach (var group in grouped)
            {
                var catItem = new MenuItem
                {
                    Header = group.Key,
                    Style = itemStyle
                };

                foreach (var spec in group)
                {
                    var captured = spec;
                    var sub = new MenuItem
                    {
                        Header = captured.Title,
                        Style = itemStyle
                    };
                    sub.Click += (s, e) =>
                    {
                        _vm?.EnsureGeometryNodesModifier();
                        _vm?.MutateActiveGeometryNodeGraph(g =>
                        {
                            var added = g.AddNode(captured.Type, (float)worldPos.X, (float)worldPos.Y);
                            _selectedNodeIds.Clear();
                            _selectedNodeIds.Add(added.Id);
                            _primarySelectedNodeId = added.Id;
                        }, recordUndo: true);
                    };
                    catItem.Items.Add(sub);
                }

                menu.Items.Add(catItem);
            }

            if (_selectedNodeIds.Count > 0)
            {
                menu.Items.Add(new Separator { Style = sepStyle });
                var delItem = new MenuItem { Header = "選択ノードを削除 (Del)", Style = itemStyle };
                delItem.Click += (s, e) => DeleteSelectedNodes();
                menu.Items.Add(delItem);
            }

            _activeContextMenu = menu;
            if (placementBottom)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => menu.IsOpen = true));
            }
            else
            {
                menu.IsOpen = true;
            }
        }

        #endregion

        #region Toolbar Click Handlers

        private void NewGraphBtn_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (_vm == null || !_vm.HasGeometryNodesTarget) return;
            _vm.EnsureGeometryNodesModifier();
            _vm.ApplyGeometryNodePreset("Passthrough");
        }

        private void AddNodeBtn_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            double cx = (GraphSurface.ActualWidth * 0.45 - _pan.X) / _zoom;
            double cy = (GraphSurface.ActualHeight * 0.45 - _pan.Y) / _zoom;
            OpenAddNodeContextMenu(AddNodeBtn, new Point(cx, cy), placementBottom: true);
        }

        private void PresetsBtn_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (_vm == null || !_vm.HasGeometryNodesTarget) return;
            var menu = new ContextMenu
            {
                Style = (Style)FindResource("DarkContextMenu"),
                PlacementTarget = PresetsBtn,
                Placement = PlacementMode.Bottom
            };
            var itemStyle = (Style)FindResource("DarkMenuItem");

            var presets = new (string Key, string Label)[]
            {
                ("Passthrough", "パススルー (入力そのまま出力)"),
                ("WaveGrid", "アニメ波グリッド (Scene Time連動)"),
                ("SpiralArray", "螺旋カーブ配列インスタンス"),
                ("SurfaceScatter", "サーフェス散布 (入力メッシュ上へ配置)"),
                ("PulseRing", "脈動トーラスリング (Scene Time連動)"),
                ("CurveTube", "螺旋カーブメッシュ (Curve to Mesh)"),
                ("FaceExplode", "ノイズ面スケール分解 (ColorRamp活用)"),
                ("AudioEqualizer", "音声3Dイコライザー (YMM4音量連動)"),
                ("CameraFlythrough", "螺旋カーブ・カメラ移動 (Scene Time連動)")
            };

            foreach (var p in presets)
            {
                string key = p.Key;
                var mi = new MenuItem { Header = p.Label, Style = itemStyle };
                mi.Click += (s, ev) =>
                {
                    _vm.EnsureGeometryNodesModifier();
                    _vm.ApplyGeometryNodePreset(key);
                };
                menu.Items.Add(mi);
            }

            _activeContextMenu = menu;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => menu.IsOpen = true));
        }

        private void DuplicateNodeBtn_Click(object sender, RoutedEventArgs e) => DuplicateSelectedNodes();
        private void DeleteNodeBtn_Click(object sender, RoutedEventArgs e) => DeleteSelectedNodes();
        private void CopyNodesBtn_Click(object sender, RoutedEventArgs e) => CopySelectedNodes();
        private void PasteNodesBtn_Click(object sender, RoutedEventArgs e) => PasteNodesAtCursorOrOffset();
        private void FrameAllBtn_Click(object sender, RoutedEventArgs e) => FrameAllNodes();

        private void BakeGeometryBtn_Click(object sender, RoutedEventArgs e)
        {
            _vm?.BakeActiveGeometryNodes();
        }

        private void CreateGeometryNodesModifierBtn_Click(object sender, RoutedEventArgs e)
        {
            _vm?.EnsureGeometryNodesModifier();
        }

        #endregion
    }
}
