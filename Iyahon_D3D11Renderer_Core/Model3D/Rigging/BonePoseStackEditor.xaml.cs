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
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging;

/// <summary>
/// 「D3D11 3Dモデル」の図形UIからボーンを検索・追加・アニメーション編集できるカスタムエディター。
/// </summary>
public partial class BonePoseStackEditor : UserControl, IPropertyEditorControl2, IPropertyEditorControl
{
    private sealed class PickerItem
    {
        public string Name { get; init; } = string.Empty;
        public bool IsIk { get; init; }
        public bool IsMajor { get; init; }
        public Visibility IkVisibility => IsIk ? Visibility.Visible : Visibility.Collapsed;
        public Visibility MajorVisibility => IsMajor ? Visibility.Visible : Visibility.Collapsed;
    }

    public static readonly DependencyProperty BoneTracksProperty =
        DependencyProperty.Register(
            nameof(BoneTracks),
            typeof(ImmutableList<BoneTrackEntry>),
            typeof(BonePoseStackEditor),
            new FrameworkPropertyMetadata(
                ImmutableList<BoneTrackEntry>.Empty,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                (sender, _) =>
                {
                    if (sender is BonePoseStackEditor editor)
                        editor.RebuildRows();
                }));

    public static readonly DependencyProperty TargetTracksProperty =
        DependencyProperty.Register(
            nameof(TargetTracks),
            typeof(IEnumerable<BoneTrackEntry>),
            typeof(BonePoseStackEditor),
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

    public ImmutableList<BoneTrackEntry> BoneTracks
    {
        get => (ImmutableList<BoneTrackEntry>)GetValue(BoneTracksProperty);
        set => SetValue(BoneTracksProperty, value);
    }

    public IEnumerable<BoneTrackEntry>? TargetTracks
    {
        get => (IEnumerable<BoneTrackEntry>?)GetValue(TargetTracksProperty);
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

    public BonePoseStackEditor()
    {
        InitializeComponent();
    }

    public void SetEditorInfo(IEditorInfo? info)
    {
        trackEditor.SetEditorInfo(info);
    }

    internal void SelectIndex(int index)
    {
        var list = BoneTracks ?? ImmutableList<BoneTrackEntry>.Empty;
        selectedIndex = list.Count == 0 ? -1 : Math.Clamp(index, 0, list.Count - 1);
        UpdateSelectionVisuals();
        UpdateTargetTracks();
        UpdateButtonState();
    }

    private ID3DModelTransformParameter? GetOwnerParameter()
    {
        if (properties is { Length: > 0 })
            return properties[0].PropertyOwner as ID3DModelTransformParameter;
        return null;
    }

    private void RebuildRows()
    {
        rowsPanel.Children.Clear();
        rows.Clear();

        var list = BoneTracks ?? ImmutableList<BoneTrackEntry>.Empty;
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
                Text = entry.BoneName,
                FontSize = 11.5,
                Opacity = entry.IsEnabled ? 1.0 : 0.45,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(title, 1);
            rowGrid.Children.Add(title);

            var rx = entry.RotX.Values.FirstOrDefault()?.Value ?? 0;
            var ry = entry.RotY.Values.FirstOrDefault()?.Value ?? 0;
            var rz = entry.RotZ.Values.FirstOrDefault()?.Value ?? 0;
            var valText = new TextBlock
            {
                Text = $"{rx:0},{ry:0},{rz:0}°",
                FontSize = 10,
                Opacity = 0.72,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 6, 0),
            };
            Grid.SetColumn(valText, 2);
            rowGrid.Children.Add(valText);

            var row = new Border
            {
                Child = rowGrid,
                Padding = new Thickness(2, 3, 2, 3),
                BorderThickness = new Thickness(2, 0, 0, 0),
                BorderBrush = Brushes.Transparent,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
            };
            row.MouseLeftButtonDown += (_, _) => SelectIndex(idx);
            row.MouseEnter += (_, _) =>
            {
                if (idx != selectedIndex) row.Background = HoverBackground;
            };
            row.MouseLeave += (_, _) =>
            {
                if (idx != selectedIndex) row.Background = Brushes.Transparent;
            };

            rows.Add(row);
            rowsPanel.Children.Add(row);
        }

        if (selectedIndex >= list.Count) selectedIndex = list.Count - 1;
        if (selectedIndex < 0 && list.Count > 0) selectedIndex = 0;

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
        var list = BoneTracks ?? ImmutableList<BoneTrackEntry>.Empty;
        if (selectedIndex >= 0 && selectedIndex < list.Count)
            TargetTracks = new[] { list[selectedIndex] };
        else
            TargetTracks = Array.Empty<BoneTrackEntry>();
    }

    private void UpdateButtonState()
    {
        var list = BoneTracks ?? ImmutableList<BoneTrackEntry>.Empty;
        bool hasSel = selectedIndex >= 0 && selectedIndex < list.Count;
        removeButton.IsEnabled = hasSel;
        upButton.IsEnabled = hasSel && selectedIndex > 0;
        downButton.IsEnabled = hasSel && selectedIndex < list.Count - 1;
        resetAllButton.IsEnabled = list.Count > 0;
    }

    private void OnRowToggleChanged(int idx, bool enabled)
    {
        if (suppressToggleEvent) return;
        var list = BoneTracks ?? ImmutableList<BoneTrackEntry>.Empty;
        if (idx < 0 || idx >= list.Count) return;

        suppressToggleEvent = true;
        try
        {
            BeginEdit?.Invoke(this, EventArgs.Empty);
            var clone = list[idx].Clone();
            clone.IsEnabled = enabled;
            BoneTracks = list.SetItem(idx, clone);
            EndEdit?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            suppressToggleEvent = false;
        }
    }

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        var owner = GetOwnerParameter();
        var baseSkel = owner != null ? ModelGpuCache.GetSkeleton(owner.FilePath) : null;
        var skel = owner != null ? owner.ResolveEffectiveSkeleton(baseSkel) : null;
        if (skel == null || skel.Bones.Length == 0)
        {
            allPickerItems = new List<PickerItem>();
            pickerCountText.Text = "ボーン付き3Dモデルが見つかりません";
            pickerListBox.ItemsSource = allPickerItems;
            pickerPopup.IsOpen = true;
            return;
        }

        var existing = new HashSet<string>((BoneTracks ?? ImmutableList<BoneTrackEntry>.Empty).Select(k => k.BoneName), StringComparer.Ordinal);
        var items = new List<PickerItem>();

        if (skel.TwoBoneIks != null)
        {
            for (int i = 0; i < skel.TwoBoneIks.Count; i++)
            {
                var ik = skel.TwoBoneIks[i];
                if (!ik.Enabled || existing.Contains(ik.TrackKey)) continue;
                items.Add(new PickerItem
                {
                    Name = ik.TrackKey,
                    IsIk = true,
                    IsMajor = true,
                });
            }
        }

        var boneItems = skel.TopologicalOrder
            .Select(i => new { Index = i, Bone = skel.Bones[i] })
            .Where(x => x.Bone.IsVisible && !existing.Contains(x.Bone.Name))
            .Select(x => new PickerItem
            {
                Name = x.Bone.Name,
                IsIk = x.Bone.IsIk,
                IsMajor = skel.IsMajorBone(x.Index),
            })
            .OrderByDescending(x => x.IsMajor)
            .ThenByDescending(x => x.IsIk);
        items.AddRange(boneItems);
        allPickerItems = items;

        pickerSearchBox.Text = string.Empty;
        ApplyPickerFilter();
        pickerPopup.IsOpen = true;
        Dispatcher.BeginInvoke(() => pickerSearchBox.Focus());
    }

    private void ApplyPickerFilter()
    {
        string q = (pickerSearchBox.Text ?? string.Empty).Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? allPickerItems
            : allPickerItems.Where(x => x.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        pickerListBox.ItemsSource = filtered;
        pickerCountText.Text = $"{filtered.Count} / {allPickerItems.Count} 本（ダブルクリック/Enterで追加）";
    }

    private void PickerSearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyPickerFilter();

    private void PickerListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (pickerListBox.SelectedItem is PickerItem item)
            CommitAddBone(item.Name);
    }

    private void PickerListBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && pickerListBox.SelectedItem is PickerItem item)
        {
            CommitAddBone(item.Name);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            pickerPopup.IsOpen = false;
            e.Handled = true;
        }
    }

    private void CommitAddBone(string boneName)
    {
        pickerPopup.IsOpen = false;
        var list = BoneTracks ?? ImmutableList<BoneTrackEntry>.Empty;
        if (list.Any(x => string.Equals(x.BoneName, boneName, StringComparison.Ordinal)))
            return;

        BeginEdit?.Invoke(this, EventArgs.Empty);
        var next = list.Add(new BoneTrackEntry(boneName, System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero));
        BoneTracks = next;
        SelectIndex(next.Count - 1);
        EndEdit?.Invoke(this, EventArgs.Empty);
    }

    private void ResetAllButton_Click(object sender, RoutedEventArgs e)
    {
        var list = BoneTracks ?? ImmutableList<BoneTrackEntry>.Empty;
        if (list.Count == 0) return;

        BeginEdit?.Invoke(this, EventArgs.Empty);
        var builder = ImmutableList.CreateBuilder<BoneTrackEntry>();
        foreach (var entry in list)
        {
            var c = entry.Clone();
            foreach (var v in c.RotX.Values) v.Value = 0;
            foreach (var v in c.RotY.Values) v.Value = 0;
            foreach (var v in c.RotZ.Values) v.Value = 0;
            foreach (var v in c.PosX.Values) v.Value = 0;
            foreach (var v in c.PosY.Values) v.Value = 0;
            foreach (var v in c.PosZ.Values) v.Value = 0;
            builder.Add(c);
        }
        BoneTracks = builder.ToImmutable();
        EndEdit?.Invoke(this, EventArgs.Empty);
    }

    private void UpButton_Click(object sender, RoutedEventArgs e)
    {
        var list = BoneTracks ?? ImmutableList<BoneTrackEntry>.Empty;
        if (selectedIndex <= 0 || selectedIndex >= list.Count) return;

        BeginEdit?.Invoke(this, EventArgs.Empty);
        var item = list[selectedIndex];
        var next = list.RemoveAt(selectedIndex).Insert(selectedIndex - 1, item);
        selectedIndex--;
        BoneTracks = next;
        EndEdit?.Invoke(this, EventArgs.Empty);
    }

    private void DownButton_Click(object sender, RoutedEventArgs e)
    {
        var list = BoneTracks ?? ImmutableList<BoneTrackEntry>.Empty;
        if (selectedIndex < 0 || selectedIndex >= list.Count - 1) return;

        BeginEdit?.Invoke(this, EventArgs.Empty);
        var item = list[selectedIndex];
        var next = list.RemoveAt(selectedIndex).Insert(selectedIndex + 1, item);
        selectedIndex++;
        BoneTracks = next;
        EndEdit?.Invoke(this, EventArgs.Empty);
    }

    private void RemoveButton_Click(object sender, RoutedEventArgs e)
    {
        var list = BoneTracks ?? ImmutableList<BoneTrackEntry>.Empty;
        if (selectedIndex < 0 || selectedIndex >= list.Count) return;

        BeginEdit?.Invoke(this, EventArgs.Empty);
        BoneTracks = list.RemoveAt(selectedIndex);
        EndEdit?.Invoke(this, EventArgs.Empty);
    }

    private void ListResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double h = listRow.Height.Value + e.VerticalChange;
        listRow.Height = new GridLength(Math.Clamp(h, listRow.MinHeight, listRow.MaxHeight));
    }

    private void Editor_BeginEdit(object? sender, EventArgs e) => BeginEdit?.Invoke(this, e);
    private void Editor_EndEdit(object? sender, EventArgs e) => EndEdit?.Invoke(this, e);

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
