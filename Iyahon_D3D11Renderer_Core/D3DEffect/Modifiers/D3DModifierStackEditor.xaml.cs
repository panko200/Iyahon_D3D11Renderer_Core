using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modifiers;
using YukkuriMovieMaker.Commons;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.Modifiers;

/// <summary>
/// 「D3Dモディファイア」映像エフェクトのモディファイア一覧・並び替え・詳細アニメーション編集 UI。
/// </summary>
public partial class D3DModifierStackEditor : UserControl, IPropertyEditorControl2, IPropertyEditorControl
{
    public static readonly DependencyProperty ModifiersProperty =
        DependencyProperty.Register(
            nameof(Modifiers),
            typeof(ImmutableList<D3DModifierEntry>),
            typeof(D3DModifierStackEditor),
            new FrameworkPropertyMetadata(
                ImmutableList<D3DModifierEntry>.Empty,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                (sender, _) =>
                {
                    if (sender is D3DModifierStackEditor editor)
                        editor.RebuildRows();
                }));

    public static readonly DependencyProperty TargetModifiersProperty =
        DependencyProperty.Register(
            nameof(TargetModifiers),
            typeof(IEnumerable<D3DModifierEntry>),
            typeof(D3DModifierStackEditor),
            new PropertyMetadata(null));

    private static readonly Brush SelectedBackground = Frozen(Color.FromArgb(0x3A, 0x60, 0xA5, 0xFA));
    private static readonly Brush HoverBackground = Frozen(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
    private static readonly Brush SelectedAccent = Frozen(Color.FromRgb(0x60, 0xA5, 0xFA));

    private ItemProperty[]? properties;
    private int selectedIndex = -1;
    private readonly List<Border> rows = new();
    private bool suppressToggleEvent;

    public event EventHandler? BeginEdit;
    public event EventHandler? EndEdit;

    public ImmutableList<D3DModifierEntry> Modifiers
    {
        get => (ImmutableList<D3DModifierEntry>)GetValue(ModifiersProperty);
        set => SetValue(ModifiersProperty, value);
    }

    public IEnumerable<D3DModifierEntry>? TargetModifiers
    {
        get => (IEnumerable<D3DModifierEntry>?)GetValue(TargetModifiersProperty);
        set => SetValue(TargetModifiersProperty, value);
    }

    public ItemProperty[]? Properties
    {
        get => properties;
        set
        {
            if (ReferenceEquals(properties, value)) return;
            properties = value;
            RebuildRows();
            SelectIndex(selectedIndex >= 0 ? selectedIndex : 0);
        }
    }

    public D3DModifierStackEditor()
    {
        InitializeComponent();
        addButton.ContextMenu = BuildAddMenu();
    }

    private ContextMenu BuildAddMenu()
    {
        var menu = new ContextMenu();

        void AddHeader(string title)
        {
            menu.Items.Add(new MenuItem { Header = $"── {title} ──", IsEnabled = false });
        }

        void AddItem(string label, MeshModifierType type)
        {
            var mi = new MenuItem { Header = label };
            mi.Click += (_, _) => AddModifier(type);
            menu.Items.Add(mi);
        }

        AddHeader("変形 (Deform)");
        AddItem("シンプル変形 (Twist / Bend / Taper / Stretch)", MeshModifierType.SimpleDeform);
        AddItem("ディスプレイス (Displace)", MeshModifierType.Displace);
        AddItem("シュリンクラップ (Shrinkwrap)", MeshModifierType.Shrinkwrap);

        menu.Items.Add(new Separator());
        AddHeader("生成 (Generate)");
        AddItem("ミラー (Mirror)", MeshModifierType.Mirror);
        AddItem("配列 (Array)", MeshModifierType.Array);
        AddItem("ベベル (Bevel)", MeshModifierType.Bevel);
        AddItem("ソリッド化 (Solidify)", MeshModifierType.Solidify);
        AddItem("ブーリアン (Boolean)", MeshModifierType.Boolean);
        AddItem("細分化 (曲面 Catmull-Clark)", MeshModifierType.SubdivisionCatmullClark);
        AddItem("細分化 (シンプル)", MeshModifierType.SubdivisionSimple);
        AddItem("三角形化 (Triangulate)", MeshModifierType.Triangulate);

        return menu;
    }

    internal void SelectIndex(int index)
    {
        var list = Modifiers ?? ImmutableList<D3DModifierEntry>.Empty;
        if (list.Count == 0)
        {
            selectedIndex = -1;
        }
        else
        {
            selectedIndex = Math.Clamp(index, 0, list.Count - 1);
        }

        UpdateSelectionVisuals();
        UpdateTargetModifiers();
        UpdateButtonState();
    }

    private void RebuildRows()
    {
        rowsPanel.Children.Clear();
        rows.Clear();

        var list = Modifiers ?? ImmutableList<D3DModifierEntry>.Empty;
        emptyHintText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        for (int i = 0; i < list.Count; i++)
        {
            int idx = i;
            var entry = list[i];

            var rowPanel = new Grid();
            rowPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var cb = new CheckBox
            {
                IsChecked = entry.IsEnabled,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 6, 0),
                ToolTip = "このモディファイアの有効/無効を切り替えます",
            };
            cb.Checked += (_, _) => OnRowToggleChanged(idx, true);
            cb.Unchecked += (_, _) => OnRowToggleChanged(idx, false);
            Grid.SetColumn(cb, 0);
            rowPanel.Children.Add(cb);

            var numText = new TextBlock
            {
                Text = $"{i + 1}.",
                FontSize = 11,
                Opacity = 0.6,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
            };
            Grid.SetColumn(numText, 1);
            rowPanel.Children.Add(numText);

            var titleText = new TextBlock
            {
                Text = entry.TypeDisplayName,
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Opacity = entry.IsEnabled ? 1.0 : 0.45,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(titleText, 2);
            rowPanel.Children.Add(titleText);

            var border = new Border
            {
                Child = rowPanel,
                Padding = new Thickness(2, 4, 6, 4),
                Margin = new Thickness(0, 1, 0, 1),
                CornerRadius = new CornerRadius(3),
                BorderThickness = new Thickness(2, 0, 0, 0),
                BorderBrush = Brushes.Transparent,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
            };
            border.MouseLeftButtonDown += (_, e) =>
            {
                SelectIndex(idx);
                e.Handled = true;
            };
            border.MouseEnter += (_, _) =>
            {
                if (selectedIndex != idx)
                    border.Background = HoverBackground;
            };
            border.MouseLeave += (_, _) =>
            {
                if (selectedIndex != idx)
                    border.Background = Brushes.Transparent;
            };

            rows.Add(border);
            rowsPanel.Children.Add(border);
        }

        if (list.Count == 0)
            selectedIndex = -1;
        else if (selectedIndex < 0 || selectedIndex >= list.Count)
            selectedIndex = 0;

        UpdateSelectionVisuals();
        UpdateTargetModifiers();
        UpdateButtonState();
    }

    private void UpdateSelectionVisuals()
    {
        for (int i = 0; i < rows.Count; i++)
        {
            bool sel = i == selectedIndex;
            rows[i].Background = sel ? SelectedBackground : Brushes.Transparent;
            rows[i].BorderBrush = sel ? SelectedAccent : Brushes.Transparent;
        }
    }

    private void UpdateTargetModifiers()
    {
        if (properties is null || properties.Length == 0 || selectedIndex < 0)
        {
            TargetModifiers = null;
            return;
        }

        var targets = new List<D3DModifierEntry>(properties.Length);
        Type? expectedType = null;
        foreach (var prop in properties)
        {
            var list = prop.GetValue<ImmutableList<D3DModifierEntry>>();
            if (list is not null && selectedIndex >= 0 && selectedIndex < list.Count)
            {
                var item = list[selectedIndex];
                expectedType ??= item.GetType();
                if (item.GetType() == expectedType)
                    targets.Add(item);
            }
        }
        TargetModifiers = targets.Count > 0 ? targets : null;
    }

    private void UpdateButtonState()
    {
        int count = (Modifiers ?? ImmutableList<D3DModifierEntry>.Empty).Count;
        bool hasSel = selectedIndex >= 0 && selectedIndex < count;
        removeButton.IsEnabled = hasSel;
        upButton.IsEnabled = hasSel && selectedIndex > 0;
        downButton.IsEnabled = hasSel && selectedIndex < count - 1;
        duplicateButton.IsEnabled = hasSel;
    }

    private void OnRowToggleChanged(int index, bool enabled)
    {
        if (suppressToggleEvent) return;
        var list = Modifiers ?? ImmutableList<D3DModifierEntry>.Empty;
        if (index < 0 || index >= list.Count) return;

        BeginEdit?.Invoke(this, EventArgs.Empty);
        try
        {
            if (properties is { Length: > 0 })
            {
                foreach (var prop in properties)
                {
                    var propList = prop.GetValue<ImmutableList<D3DModifierEntry>>();
                    if (propList is not null && index < propList.Count)
                        propList[index].IsEnabled = enabled;
                }
            }
            else
            {
                list[index].IsEnabled = enabled;
            }
        }
        finally
        {
            EndEdit?.Invoke(this, EventArgs.Empty);
        }

        suppressToggleEvent = true;
        try { RebuildRows(); }
        finally { suppressToggleEvent = false; }
    }

    private void AddModifier(MeshModifierType type)
    {
        BeginEdit?.Invoke(this, EventArgs.Empty);
        int nextIdx = 0;
        try
        {
            if (properties is { Length: > 0 })
            {
                foreach (var prop in properties)
                {
                    var cur = prop.GetValue<ImmutableList<D3DModifierEntry>>() ?? ImmutableList<D3DModifierEntry>.Empty;
                    var next = cur.Add(D3DModifierEntry.Create(type));
                    prop.SetValue(next);
                    nextIdx = next.Count - 1;
                }
            }
            else
            {
                var cur = Modifiers ?? ImmutableList<D3DModifierEntry>.Empty;
                var next = cur.Add(D3DModifierEntry.Create(type));
                Modifiers = next;
                nextIdx = next.Count - 1;
            }
        }
        finally
        {
            EndEdit?.Invoke(this, EventArgs.Empty);
        }

        SelectIndex(nextIdx);
    }

    private void RemoveButton_Click(object sender, RoutedEventArgs e)
    {
        var list = Modifiers ?? ImmutableList<D3DModifierEntry>.Empty;
        if (selectedIndex < 0 || selectedIndex >= list.Count) return;

        int removeIdx = selectedIndex;
        BeginEdit?.Invoke(this, EventArgs.Empty);
        try
        {
            if (properties is { Length: > 0 })
            {
                foreach (var prop in properties)
                {
                    var cur = prop.GetValue<ImmutableList<D3DModifierEntry>>() ?? ImmutableList<D3DModifierEntry>.Empty;
                    if (removeIdx < cur.Count)
                        prop.SetValue(cur.RemoveAt(removeIdx));
                }
            }
            else
            {
                Modifiers = list.RemoveAt(removeIdx);
            }
        }
        finally
        {
            EndEdit?.Invoke(this, EventArgs.Empty);
        }

        SelectIndex(Math.Max(0, removeIdx - 1));
    }

    private void UpButton_Click(object sender, RoutedEventArgs e)
    {
        var list = Modifiers ?? ImmutableList<D3DModifierEntry>.Empty;
        if (selectedIndex <= 0 || selectedIndex >= list.Count) return;

        int idx = selectedIndex;
        BeginEdit?.Invoke(this, EventArgs.Empty);
        try
        {
            if (properties is { Length: > 0 })
            {
                foreach (var prop in properties)
                {
                    var cur = prop.GetValue<ImmutableList<D3DModifierEntry>>() ?? ImmutableList<D3DModifierEntry>.Empty;
                    if (idx > 0 && idx < cur.Count)
                    {
                        var item = cur[idx];
                        prop.SetValue(cur.RemoveAt(idx).Insert(idx - 1, item));
                    }
                }
            }
            else
            {
                var item = list[idx];
                Modifiers = list.RemoveAt(idx).Insert(idx - 1, item);
            }
        }
        finally
        {
            EndEdit?.Invoke(this, EventArgs.Empty);
        }

        SelectIndex(idx - 1);
    }

    private void DownButton_Click(object sender, RoutedEventArgs e)
    {
        var list = Modifiers ?? ImmutableList<D3DModifierEntry>.Empty;
        if (selectedIndex < 0 || selectedIndex >= list.Count - 1) return;

        int idx = selectedIndex;
        BeginEdit?.Invoke(this, EventArgs.Empty);
        try
        {
            if (properties is { Length: > 0 })
            {
                foreach (var prop in properties)
                {
                    var cur = prop.GetValue<ImmutableList<D3DModifierEntry>>() ?? ImmutableList<D3DModifierEntry>.Empty;
                    if (idx >= 0 && idx < cur.Count - 1)
                    {
                        var item = cur[idx];
                        prop.SetValue(cur.RemoveAt(idx).Insert(idx + 1, item));
                    }
                }
            }
            else
            {
                var item = list[idx];
                Modifiers = list.RemoveAt(idx).Insert(idx + 1, item);
            }
        }
        finally
        {
            EndEdit?.Invoke(this, EventArgs.Empty);
        }

        SelectIndex(idx + 1);
    }

    private void DuplicateButton_Click(object sender, RoutedEventArgs e)
    {
        var list = Modifiers ?? ImmutableList<D3DModifierEntry>.Empty;
        if (selectedIndex < 0 || selectedIndex >= list.Count) return;

        int idx = selectedIndex;
        BeginEdit?.Invoke(this, EventArgs.Empty);
        try
        {
            if (properties is { Length: > 0 })
            {
                foreach (var prop in properties)
                {
                    var cur = prop.GetValue<ImmutableList<D3DModifierEntry>>() ?? ImmutableList<D3DModifierEntry>.Empty;
                    if (idx < cur.Count)
                        prop.SetValue(cur.Insert(idx + 1, cur[idx].Clone()));
                }
            }
            else
            {
                Modifiers = list.Insert(idx + 1, list[idx].Clone());
            }
        }
        finally
        {
            EndEdit?.Invoke(this, EventArgs.Empty);
        }

        SelectIndex(idx + 1);
    }

    private void ListResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double next = listRow.Height.Value + e.VerticalChange;
        listRow.Height = new GridLength(Math.Clamp(next, listRow.MinHeight, listRow.MaxHeight));
    }

    private void Editor_BeginEdit(object? sender, EventArgs e) => BeginEdit?.Invoke(this, EventArgs.Empty);
    private void Editor_EndEdit(object? sender, EventArgs e) => EndEdit?.Invoke(this, EventArgs.Empty);

    public void SetEditorInfo(IEditorInfo? info)
    {
        modifierEditor.SetEditorInfo(info);
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
