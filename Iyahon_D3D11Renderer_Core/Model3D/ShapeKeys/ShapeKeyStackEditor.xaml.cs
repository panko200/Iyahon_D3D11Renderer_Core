using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using YukkuriMovieMaker.Commons;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.ShapeKeys;

/// <summary>
/// 「D3D11 3Dモデル」の図形UIからシェイプキーを検索・追加・アニメーション編集できるカスタムエディター。
/// </summary>
public partial class ShapeKeyStackEditor : UserControl, IPropertyEditorControl2, IPropertyEditorControl
{
    private sealed class PickerItem
    {
        public string Name { get; init; } = string.Empty;
        public string CategoryText { get; init; } = string.Empty;
    }

    public static readonly DependencyProperty ShapeKeysProperty =
        DependencyProperty.Register(
            nameof(ShapeKeys),
            typeof(ImmutableList<ShapeKeyTrackEntry>),
            typeof(ShapeKeyStackEditor),
            new FrameworkPropertyMetadata(
                ImmutableList<ShapeKeyTrackEntry>.Empty,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                (sender, _) =>
                {
                    if (sender is ShapeKeyStackEditor editor)
                        editor.RebuildRows();
                }));

    public static readonly DependencyProperty TargetTracksProperty =
        DependencyProperty.Register(
            nameof(TargetTracks),
            typeof(IEnumerable<ShapeKeyTrackEntry>),
            typeof(ShapeKeyStackEditor),
            new PropertyMetadata(null));

    private static readonly Brush SelectedBackground = Frozen(Color.FromArgb(0x3A, 0x60, 0xA5, 0xFA));
    private static readonly Brush HoverBackground = Frozen(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
    private static readonly Brush SelectedAccent = Frozen(Color.FromRgb(0x60, 0xA5, 0xFA));

    private ItemProperty[]? properties;
    private int selectedIndex = -1;
    private readonly List<Border> rows = new();
    private bool suppressToggleEvent;
    private List<PickerItem> allPickerItems = new();

    public event EventHandler? BeginEdit;
    public event EventHandler? EndEdit;

    public ImmutableList<ShapeKeyTrackEntry> ShapeKeys
    {
        get => (ImmutableList<ShapeKeyTrackEntry>)GetValue(ShapeKeysProperty);
        set => SetValue(ShapeKeysProperty, value);
    }

    public IEnumerable<ShapeKeyTrackEntry>? TargetTracks
    {
        get => (IEnumerable<ShapeKeyTrackEntry>?)GetValue(TargetTracksProperty);
        set => SetValue(TargetTracksProperty, value);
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

    public ShapeKeyStackEditor()
    {
        InitializeComponent();
    }

    internal void SelectIndex(int index)
    {
        var list = ShapeKeys ?? ImmutableList<ShapeKeyTrackEntry>.Empty;
        selectedIndex = list.Count == 0 ? -1 : Math.Clamp(index, 0, list.Count - 1);
        UpdateSelectionVisuals();
        UpdateTargetTracks();
        UpdateButtonState();
    }

    private D3DModelShapeParameter? GetOwnerParameter()
    {
        if (properties is { Length: > 0 })
            return properties[0].PropertyOwner as D3DModelShapeParameter;
        return null;
    }

    private void RebuildRows()
    {
        rowsPanel.Children.Clear();
        rows.Clear();

        var list = ShapeKeys ?? ImmutableList<ShapeKeyTrackEntry>.Empty;
        emptyHintText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        for (int i = 0; i < list.Count; i++)
        {
            int idx = i;
            var entry = list[i];

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var cb = new CheckBox
            {
                IsChecked = entry.IsEnabled,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 6, 0),
                ToolTip = "有効/無効",
            };
            cb.Checked += (_, _) => OnRowToggleChanged(idx, true);
            cb.Unchecked += (_, _) => OnRowToggleChanged(idx, false);
            Grid.SetColumn(cb, 0);
            rowGrid.Children.Add(cb);

            var title = new TextBlock
            {
                Text = entry.KeyName,
                FontSize = 11.5,
                Opacity = entry.IsEnabled ? 1.0 : 0.45,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(title, 1);
            rowGrid.Children.Add(title);

            var valText = new TextBlock
            {
                Text = $"{entry.Weight.Values.FirstOrDefault()?.Value ?? 0:0.#}%",
                FontSize = 10.5,
                Opacity = 0.72,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 4, 0),
            };
            Grid.SetColumn(valText, 2);
            rowGrid.Children.Add(valText);

            var border = new Border
            {
                Child = rowGrid,
                Padding = new Thickness(2, 3, 4, 3),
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
                if (selectedIndex != idx) border.Background = HoverBackground;
            };
            border.MouseLeave += (_, _) =>
            {
                if (selectedIndex != idx) border.Background = Brushes.Transparent;
            };

            rows.Add(border);
            rowsPanel.Children.Add(border);
        }

        if (list.Count == 0) selectedIndex = -1;
        else if (selectedIndex < 0 || selectedIndex >= list.Count) selectedIndex = 0;

        UpdateSelectionVisuals();
        UpdateTargetTracks();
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

    private void UpdateTargetTracks()
    {
        if (properties is null || properties.Length == 0 || selectedIndex < 0)
        {
            TargetTracks = null;
            return;
        }

        var targets = new List<ShapeKeyTrackEntry>(properties.Length);
        foreach (var prop in properties)
        {
            var list = prop.GetValue<ImmutableList<ShapeKeyTrackEntry>>();
            if (list is not null && selectedIndex < list.Count)
                targets.Add(list[selectedIndex]);
        }
        TargetTracks = targets.Count > 0 ? targets : null;
    }

    private void UpdateButtonState()
    {
        int count = (ShapeKeys ?? ImmutableList<ShapeKeyTrackEntry>.Empty).Count;
        bool hasSel = selectedIndex >= 0 && selectedIndex < count;
        removeButton.IsEnabled = hasSel;
        upButton.IsEnabled = hasSel && selectedIndex > 0;
        downButton.IsEnabled = hasSel && selectedIndex < count - 1;
        resetAllButton.IsEnabled = count > 0;
    }

    private void OnRowToggleChanged(int index, bool enabled)
    {
        if (suppressToggleEvent) return;
        var list = ShapeKeys ?? ImmutableList<ShapeKeyTrackEntry>.Empty;
        if (index < 0 || index >= list.Count) return;

        BeginEdit?.Invoke(this, EventArgs.Empty);
        try
        {
            if (properties is { Length: > 0 })
            {
                foreach (var prop in properties)
                {
                    var propList = prop.GetValue<ImmutableList<ShapeKeyTrackEntry>>();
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

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        var owner = GetOwnerParameter();
        var available = owner != null
            ? ModelGpuCache.GetAvailableShapeKeys(owner.FilePath, owner.CustomShapeKeysData)
            : Array.Empty<ShapeKeyData>();

        allPickerItems = available
            .Select(k => new PickerItem { Name = k.Name, CategoryText = ShapeKeyData.CategoryLabel(k.Category) })
            .ToList();

        pickerSearchBox.Text = string.Empty;
        ApplyPickerFilter();
        pickerPopup.IsOpen = true;
        pickerSearchBox.Focus();
    }

    private void ApplyPickerFilter()
    {
        string q = (pickerSearchBox.Text ?? string.Empty).Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? allPickerItems
            : allPickerItems.Where(it => it.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                         it.CategoryText.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        pickerListBox.ItemsSource = filtered;
        pickerCountText.Text = filtered.Count == 0
            ? (allPickerItems.Count == 0 ? "このモデルにシェイプキーはありません" : "一致するキーがありません")
            : $"{filtered.Count} / {allPickerItems.Count} 件（ダブルクリックで追加）";
    }

    private void PickerSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        => ApplyPickerFilter();

    private void PickerListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (pickerListBox.SelectedItem is PickerItem item)
        {
            AddTrack(item.Name);
            pickerPopup.IsOpen = false;
        }
    }

    private void PickerListBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && pickerListBox.SelectedItem is PickerItem item)
        {
            AddTrack(item.Name);
            pickerPopup.IsOpen = false;
            e.Handled = true;
        }
    }

    private void AddTrack(string keyName)
    {
        if (string.IsNullOrWhiteSpace(keyName)) return;

        BeginEdit?.Invoke(this, EventArgs.Empty);
        int nextIdx = 0;
        try
        {
            if (properties is { Length: > 0 })
            {
                foreach (var prop in properties)
                {
                    var cur = prop.GetValue<ImmutableList<ShapeKeyTrackEntry>>() ?? ImmutableList<ShapeKeyTrackEntry>.Empty;
                    int exist = cur.FindIndex(t => string.Equals(t.KeyName, keyName, StringComparison.Ordinal));
                    if (exist >= 0)
                    {
                        nextIdx = exist;
                        continue;
                    }
                    var updated = cur.Add(new ShapeKeyTrackEntry(keyName, 0.0));
                    prop.SetValue(updated);
                    nextIdx = updated.Count - 1;
                }
            }
            else
            {
                var cur = ShapeKeys ?? ImmutableList<ShapeKeyTrackEntry>.Empty;
                int exist = cur.FindIndex(t => string.Equals(t.KeyName, keyName, StringComparison.Ordinal));
                if (exist >= 0)
                {
                    nextIdx = exist;
                }
                else
                {
                    var updated = cur.Add(new ShapeKeyTrackEntry(keyName, 0.0));
                    ShapeKeys = updated;
                    nextIdx = updated.Count - 1;
                }
            }
        }
        finally
        {
            EndEdit?.Invoke(this, EventArgs.Empty);
        }

        RebuildRows();
        SelectIndex(nextIdx);
    }

    private void PresetButton_Click(object sender, RoutedEventArgs e)
    {
        var owner = GetOwnerParameter();
        if (owner == null) return;
        var available = ModelGpuCache.GetAvailableShapeKeys(owner.FilePath, owner.CustomShapeKeysData);
        if (available.Length == 0) return;

        string[] priority =
        {
            "あ", "い", "う", "え", "お",
            "vrc.v_aa", "vrc.v_ih", "vrc.v_ou", "vrc.v_e", "vrc.v_oh",
            "aa", "ih", "ou", "ee", "oh",
            "まばたき", "ウィンク", "ウィンク右", "blink", "blinkLeft", "blinkRight",
            "笑い", "怒り", "悲しい", "驚き", "困る", "happy", "joy", "angry", "sad", "sorrow", "fun", "surprised",
        };

        var toAdd = new List<string>();
        foreach (string p in priority)
        {
            var match = available.FirstOrDefault(k => string.Equals(k.Name, p, StringComparison.OrdinalIgnoreCase));
            if (match != null && !toAdd.Contains(match.Name, StringComparer.Ordinal))
                toAdd.Add(match.Name);
        }
        if (toAdd.Count == 0)
        {
            foreach (var k in available.Where(k => k.Category is ShapeKeyCategory.LipSync or ShapeKeyCategory.Eye or ShapeKeyCategory.Expression).Take(8))
                toAdd.Add(k.Name);
        }
        foreach (string name in toAdd)
            AddTrack(name);
    }

    private void ResetAllButton_Click(object sender, RoutedEventArgs e)
    {
        BeginEdit?.Invoke(this, EventArgs.Empty);
        try
        {
            if (properties is { Length: > 0 })
            {
                foreach (var prop in properties)
                {
                    var cur = prop.GetValue<ImmutableList<ShapeKeyTrackEntry>>();
                    if (cur == null) continue;
                    foreach (var t in cur)
                        t.Weight.Values[0].Value = 0.0;
                }
            }
            else if (ShapeKeys != null)
            {
                foreach (var t in ShapeKeys)
                    t.Weight.Values[0].Value = 0.0;
            }
        }
        finally
        {
            EndEdit?.Invoke(this, EventArgs.Empty);
        }
        RebuildRows();
    }

    private void RemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (selectedIndex < 0) return;
        int idx = selectedIndex;
        BeginEdit?.Invoke(this, EventArgs.Empty);
        try
        {
            if (properties is { Length: > 0 })
            {
                foreach (var prop in properties)
                {
                    var cur = prop.GetValue<ImmutableList<ShapeKeyTrackEntry>>() ?? ImmutableList<ShapeKeyTrackEntry>.Empty;
                    if (idx < cur.Count)
                        prop.SetValue(cur.RemoveAt(idx));
                }
            }
            else
            {
                var cur = ShapeKeys ?? ImmutableList<ShapeKeyTrackEntry>.Empty;
                if (idx < cur.Count)
                    ShapeKeys = cur.RemoveAt(idx);
            }
        }
        finally
        {
            EndEdit?.Invoke(this, EventArgs.Empty);
        }

        RebuildRows();
        SelectIndex(Math.Min(idx, (ShapeKeys?.Count ?? 1) - 1));
    }

    private void UpButton_Click(object sender, RoutedEventArgs e)
        => MoveSelected(-1);

    private void DownButton_Click(object sender, RoutedEventArgs e)
        => MoveSelected(+1);

    private void MoveSelected(int delta)
    {
        int idx = selectedIndex;
        int target = idx + delta;
        var list = ShapeKeys ?? ImmutableList<ShapeKeyTrackEntry>.Empty;
        if (idx < 0 || target < 0 || target >= list.Count) return;

        BeginEdit?.Invoke(this, EventArgs.Empty);
        try
        {
            if (properties is { Length: > 0 })
            {
                foreach (var prop in properties)
                {
                    var cur = prop.GetValue<ImmutableList<ShapeKeyTrackEntry>>() ?? ImmutableList<ShapeKeyTrackEntry>.Empty;
                    if (idx < cur.Count && target < cur.Count)
                    {
                        var item = cur[idx];
                        var next = cur.RemoveAt(idx).Insert(target, item);
                        prop.SetValue(next);
                    }
                }
            }
            else
            {
                var item = list[idx];
                ShapeKeys = list.RemoveAt(idx).Insert(target, item);
            }
        }
        finally
        {
            EndEdit?.Invoke(this, EventArgs.Empty);
        }

        RebuildRows();
        SelectIndex(target);
    }

    private void ListResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double next = Math.Clamp(listRow.ActualHeight + e.VerticalChange, listRow.MinHeight, listRow.MaxHeight);
        listRow.Height = new GridLength(next);
    }

    private void Editor_BeginEdit(object? sender, EventArgs e)
        => BeginEdit?.Invoke(this, e);

    private void Editor_EndEdit(object? sender, EventArgs e)
    {
        EndEdit?.Invoke(this, e);
        RebuildRows();
    }

    public void SetEditorInfo(IEditorInfo? info)
    {
        trackEditor.SetEditorInfo(info);
    }

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
