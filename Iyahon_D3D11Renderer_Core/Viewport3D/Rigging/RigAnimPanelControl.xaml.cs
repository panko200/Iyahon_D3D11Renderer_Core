using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Linq;
using System.Numerics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Iyahon_D3D11Renderer_Core.Model3D;
using Iyahon_D3D11Renderer_Core.Model3D.Rigging;
using Iyahon_D3D11Renderer_Core.Model3D.Rigging.VideoPose;
using Iyahon_D3D11Renderer_Core.Model3D.ShapeKeys;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Viewport3D.Rigging;

public sealed class RigBoneRow
{
    public string Name { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public int Depth { get; init; }
    public bool IsIk { get; init; }
    public bool IsMajor { get; init; }
    public bool IsMovable { get; init; }
    public bool HasKeyBadge { get; init; }
    public bool IsInShapeUi { get; init; }
    public Thickness IndentMargin => new(Math.Min(Depth, 6) * 10, 1, 2, 1);
}

public sealed class RigShapeKeyRow : INotifyPropertyChanged
{
    private double _previewPercent;
    public string Name { get; init; } = string.Empty;
    internal ShapeKeyCategory Category { get; init; }
    public bool IsCustom { get; init; }
    public bool IsInShapeUi { get; init; }

    public bool HasBadge => IsCustom || IsInShapeUi;
    public string BadgeText => IsCustom && IsInShapeUi ? "自作/UI" : (IsCustom ? "カスタム" : "UI");

    public double PreviewPercent
    {
        get => _previewPercent;
        set
        {
            if (Math.Abs(_previewPercent - value) > 0.01)
            {
                _previewPercent = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PreviewPercent)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PreviewText)));
            }
        }
    }

    public string PreviewText => $"{_previewPercent:0}%";
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class RigIkRow
{
    public string Name { get; init; } = string.Empty;
    public bool Enabled { get; init; }
    public string ChainText { get; init; } = string.Empty;
}

public partial class RigAnimPanelControl : UserControl
{
    private Viewport3DViewModel? _vm;
    private List<RigShapeKeyRow> _allRows = new();
    private List<RigBoneRow> _allBoneRows = new();
    private bool _suppressSliderCallback;
    private bool _suppressBoneSliderCallback;
    private bool _suppressBoneSelectCallback;
    private bool _suppressPhase17Callback;
    private bool _suppressRigEditCallbacks;
    private bool _isEditingBoneSlider;
    private bool _pendingBoneRefresh;
    private bool _pendingRigEditRefresh;
    private long _lastExternalBoneRefreshTickMs;
    private DispatcherTimer? _trailingBoneRefreshTimer;
    private string? _cachedEulerBoneName;
    private Vector3 _cachedEulerDeg;
    private string? _lastVmdPath;
    private string _lastVmdInfoText = "未読込";
    private string? _lastBoneListModelPath;
    private string? _lastBoneListCustomRigRaw;
    private int _lastBoneListCount = -1;
    private string _lastBoneBadgeSig = string.Empty;
    private string? _lastBadgeTimelineRaw;
    private ImmutableList<BoneTrackEntry>? _lastBadgeBoneTracksRef;
    private ShapeKeyCategory? _activeCategoryFilter;
    private string? _vpMediaPath;
    private BonePoseTimeline? _vpLastTimeline;
    private SkeletonData? _vpLastSkeleton;
    private CancellationTokenSource? _vpDlCts;
    private CancellationTokenSource? _vpRunCts;

    public RigAnimPanelControl()
    {
        InitializeComponent();
        Unloaded += (_, _) =>
        {
            _vpDlCts?.Cancel();
            _vpRunCts?.Cancel();
            PoseModelManager.ModelsStateChanged -= OnPoseModelsStateChanged;
        };
        Loaded += (_, _) =>
        {
            PoseModelManager.ModelsStateChanged -= OnPoseModelsStateChanged;
            PoseModelManager.ModelsStateChanged += OnPoseModelsStateChanged;
            RefreshVideoPoseModelStatus();
        };
    }

    private void OnPoseModelsStateChanged()
    {
        Dispatcher.BeginInvoke(RefreshVideoPoseModelStatus);
    }

    internal void BindViewModel(Viewport3DViewModel? vm)
    {
        if (_vm != null)
        {
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.ShapeKeysChanged -= OnShapeKeysChanged;
            _vm.BonePoseChanged -= OnBonePoseChanged;
            _vm.RigDataChanged -= OnRigDataChanged;
            _vm.BonePoseController.PosePreviewChanged -= OnBonePosePreviewChanged;
        }
        _trailingBoneRefreshTimer?.Stop();
        _vm = vm;
        if (_vm != null)
        {
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            _vm.ShapeKeysChanged += OnShapeKeysChanged;
            _vm.BonePoseChanged += OnBonePoseChanged;
            _vm.RigDataChanged += OnRigDataChanged;
            _vm.BonePoseController.PosePreviewChanged += OnBonePosePreviewChanged;
            _vm.IsBonePoseSubTabActive = tabBones.IsChecked == true;
            _vm.IsRigEditSubTabActive = tabRigEdit.IsChecked == true;
            RefreshFromActiveModel();
            RefreshBonesFromActiveModel();
            RefreshRigEditPanel();
        }
        else
        {
            _allRows.Clear();
            _allBoneRows.Clear();
            keyListBox.ItemsSource = null;
            boneListBox.ItemsSource = null;
            rigEditBoneList.ItemsSource = null;
            weightBoneList.ItemsSource = null;
            ikListBox.ItemsSource = null;
            targetNameText.Text = "未選択";
            emptyStateText.Visibility = Visibility.Visible;
            boneEmptyText.Visibility = Visibility.Visible;
            countText.Text = "0 件";
            boneCountText.Text = "0 本";
        }
    }

    private void OnRigDataChanged()
    {
        if (_pendingRigEditRefresh) return;
        _pendingRigEditRefresh = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _pendingRigEditRefresh = false;
            RefreshRigEditPanel();
        });
    }

    private static Vector3 InternalPosToUi(Vector3 p, bool bl) => bl ? BlenderAxisMath.ModelLocalToBlender(p) : p;
    private static Vector3 UiPosToInternal(Vector3 p, bool bl) => bl ? BlenderAxisMath.BlenderToModelLocal(p) : p;
    private static Vector3 InternalRotToUi(Vector3 e, bool bl) => bl ? new Vector3(e.X, -e.Z, e.Y) : e;
    private static Vector3 UiRotToInternal(Vector3 e, bool bl) => bl ? new Vector3(e.X, e.Z, -e.Y) : e;

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Viewport3DViewModel.IsRigAnimWorkspace)
            or nameof(Viewport3DViewModel.IsShapeKeyVertexEditing)
            or nameof(Viewport3DViewModel.EditingShapeKeyName))
        {
            UpdateEditBanner();
            if (_vm is { IsRigAnimWorkspace: true })
            {
                RefreshFromActiveModel();
                RefreshBonesFromActiveModel();
            }
        }
        else if (e.PropertyName == nameof(Viewport3DViewModel.UseBlenderAxis))
        {
            _cachedEulerBoneName = null;
            SyncBoneSlidersOnly();
            RefreshRigEditPanel();
        }
    }

    private void OnShapeKeysChanged()
    {
        Dispatcher.BeginInvoke(RefreshFromActiveModel);
    }

    private void OnBonePosePreviewChanged()
    {
        if (_vm == null || _isEditingBoneSlider || !_vm.BonePoseController.IsModalActive)
            return;
        if (Dispatcher.CheckAccess())
            SyncBoneSlidersOnly();
        else
            Dispatcher.BeginInvoke(SyncBoneSlidersOnly);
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

    private void OnBonePoseChanged()
    {
        if (_isEditingBoneSlider || _pendingBoneRefresh) return;

        if (IsExternalMouseCaptureActive())
        {
            long elapsed = Environment.TickCount64 - _lastExternalBoneRefreshTickMs;
            if (elapsed < 66)
            {
                if (_trailingBoneRefreshTimer == null)
                {
                    _trailingBoneRefreshTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
                    {
                        Interval = TimeSpan.FromMilliseconds(70),
                    };
                    _trailingBoneRefreshTimer.Tick += (_, _) =>
                    {
                        _trailingBoneRefreshTimer.Stop();
                        if (_isEditingBoneSlider || _pendingBoneRefresh) return;
                        _lastExternalBoneRefreshTickMs = Environment.TickCount64;
                        RefreshBonesFromActiveModel(preserveListIfUnchanged: true);
                    };
                }
                if (!_trailingBoneRefreshTimer.IsEnabled)
                    _trailingBoneRefreshTimer.Start();
                return;
            }
            _lastExternalBoneRefreshTickMs = Environment.TickCount64;
        }
        else
        {
            _trailingBoneRefreshTimer?.Stop();
        }

        _pendingBoneRefresh = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _pendingBoneRefresh = false;
            if (_isEditingBoneSlider) return;
            RefreshBonesFromActiveModel(preserveListIfUnchanged: true);
        });
    }

    private void UpdateEditBanner()
    {
        bool editing = _vm is { IsShapeKeyVertexEditing: true };
        editBanner.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        editVertsBtn.IsEnabled = !editing && keyListBox.SelectedItem is RigShapeKeyRow;
        createKeyBtn.IsEnabled = !editing && _vm?.FindActiveModelParameterForRig() != null;
        if (editing && _vm != null)
            editBannerTitle.Text = $"頂点編集中: {_vm.EditingShapeKeyName}";
    }

    public void RefreshFromActiveModel()
    {
        if (_vm == null) return;
        var param = _vm.FindActiveModelParameterForRig();
        if (param == null)
        {
            targetNameText.Text = "未選択";
            _allRows.Clear();
            keyListBox.ItemsSource = null;
            emptyStateText.Visibility = Visibility.Visible;
            emptyStateText.Text = "「D3D11 3Dモデル」を選択すると\nシェイプキーが表示されます";
            countText.Text = "0 件";
            UpdateEditBanner();
            return;
        }

        string fileName = string.IsNullOrWhiteSpace(param.FilePath)
            ? "3Dモデル"
            : System.IO.Path.GetFileName(param.FilePath);
        targetNameText.Text = fileName;

        var keys = ModelGpuCache.GetAvailableShapeKeys(param.FilePath, param.CustomShapeKeysData);
        var uiNames = new HashSet<string>(StringComparer.Ordinal);
        if (param is D3DModelShapeParameter mp)
        {
            foreach (var tr in mp.ShapeKeys)
                if (!string.IsNullOrEmpty(tr.KeyName))
                    uiNames.Add(tr.KeyName);
        }

        var previews = _vm.GetShapeKeyPreviewSnapshot();
        _suppressSliderCallback = true;
        try
        {
            _allRows = keys.Select(k => new RigShapeKeyRow
            {
                Name = k.Name,
                Category = k.Category,
                IsCustom = k.IsCustom,
                IsInShapeUi = uiNames.Contains(k.Name),
                PreviewPercent = previews.TryGetValue(k.Name, out float w) ? w * 100.0 : 0.0,
            }).ToList();
        }
        finally
        {
            _suppressSliderCallback = false;
        }

        ApplyFilter();
        UpdateEditBanner();
        UpdateActionButtons();
    }

    private void ApplyFilter()
    {
        string q = (searchBox.Text ?? string.Empty).Trim();
        IEnumerable<RigShapeKeyRow> query = _allRows;
        if (_activeCategoryFilter.HasValue)
            query = query.Where(r => r.Category == _activeCategoryFilter.Value);
        if (!string.IsNullOrEmpty(q))
            query = query.Where(r => r.Name.Contains(q, StringComparison.OrdinalIgnoreCase));

        var filtered = query.ToList();
        keyListBox.ItemsSource = filtered;
        countText.Text = $"{filtered.Count} / {_allRows.Count} 件";
        emptyStateText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (filtered.Count == 0 && _vm?.FindActiveModelParameterForRig() != null)
            emptyStateText.Text = _allRows.Count == 0 ? "このモデルにシェイプキーはありません\n下の「＋ 新規作成」で自作できます" : "検索条件に一致するキーがありません";
    }

    private void UpdateActionButtons()
    {
        var sel = keyListBox.SelectedItem as RigShapeKeyRow;
        bool editing = _vm is { IsShapeKeyVertexEditing: true };
        editVertsBtn.IsEnabled = !editing && sel != null;
        duplicateKeyBtn.IsEnabled = !editing && sel != null;
        deleteKeyBtn.IsEnabled = !editing && sel is { IsCustom: true };
        createKeyBtn.IsEnabled = !editing && _vm?.FindActiveModelParameterForRig() != null;
    }

    private void SubTab_Changed(object sender, RoutedEventArgs e)
    {
        if (shapeKeysPanel == null || bonesPanel == null || rigEditPanel == null || videoPosePanel == null) return;
        bool isShape = tabShapeKeys.IsChecked == true;
        bool isBones = tabBones.IsChecked == true;
        bool isRigEdit = tabRigEdit.IsChecked == true;
        bool isVideoPose = tabVideoPose.IsChecked == true;
        shapeKeysPanel.Visibility = isShape ? Visibility.Visible : Visibility.Collapsed;
        bonesPanel.Visibility = isBones ? Visibility.Visible : Visibility.Collapsed;
        rigEditPanel.Visibility = isRigEdit ? Visibility.Visible : Visibility.Collapsed;
        videoPosePanel.Visibility = isVideoPose ? Visibility.Visible : Visibility.Collapsed;
        if (_vm != null)
        {
            _vm.IsBonePoseSubTabActive = isBones;
            _vm.IsRigEditSubTabActive = isRigEdit;
            if (isBones)
                RefreshBonesFromActiveModel();
            else if (isRigEdit)
                RefreshRigEditPanel();
            else if (isVideoPose)
                RefreshVideoPoseModelStatus();
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void Category_Changed(object sender, RoutedEventArgs e)
    {
        if (keyListBox == null) return;
        if (catAll.IsChecked == true) _activeCategoryFilter = null;
        else if (catLip.IsChecked == true) _activeCategoryFilter = ShapeKeyCategory.LipSync;
        else if (catEye.IsChecked == true) _activeCategoryFilter = ShapeKeyCategory.Eye;
        else if (catBrow.IsChecked == true) _activeCategoryFilter = ShapeKeyCategory.Brow;
        else if (catExpr.IsChecked == true) _activeCategoryFilter = ShapeKeyCategory.Expression;
        else if (catCustom.IsChecked == true) _activeCategoryFilter = ShapeKeyCategory.Custom;
        ApplyFilter();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshFromActiveModel();

    private void KeyListBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActionButtons();

    private void PreviewSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSliderCallback || _vm == null) return;
        if (sender is Slider s && s.Tag is string keyName)
            _vm.SetShapeKeyPreviewWeight(keyName, (float)(e.NewValue / 100.0));
    }

    private void AddToShapeUi_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        if (sender is Button btn && btn.Tag is string keyName)
        {
            _vm.AddShapeKeyToModelUi(keyName);
            RefreshFromActiveModel();
        }
    }

    private void CreateKey_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        string name = (newKeyNameBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(name))
            name = $"Custom_{_allRows.Count(r => r.IsCustom) + 1}";

        if (_vm.BeginCreateOrEditShapeKey(name))
        {
            newKeyNameBox.Text = string.Empty;
            UpdateEditBanner();
        }
    }

    private void EditVertices_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null || keyListBox.SelectedItem is not RigShapeKeyRow row) return;
        if (_vm.BeginCreateOrEditShapeKey(row.Name))
            UpdateEditBanner();
    }

    private void CommitEdit_Click(object sender, RoutedEventArgs e)
    {
        _vm?.CommitShapeKeyVertexEdit();
        RefreshFromActiveModel();
    }

    private void CancelEdit_Click(object sender, RoutedEventArgs e)
    {
        _vm?.CancelShapeKeyVertexEdit();
        RefreshFromActiveModel();
    }

    private void DuplicateKey_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null || keyListBox.SelectedItem is not RigShapeKeyRow row) return;
        _vm.DuplicateShapeKey(row.Name);
        RefreshFromActiveModel();
    }

    private void DeleteKey_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null || keyListBox.SelectedItem is not RigShapeKeyRow row) return;
        _vm.DeleteCustomShapeKey(row.Name);
        RefreshFromActiveModel();
    }

    private void ResetPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        _vm.ResetShapeKeyPreviews();
        _suppressSliderCallback = true;
        try
        {
            foreach (var r in _allRows)
                r.PreviewPercent = 0.0;
        }
        finally
        {
            _suppressSliderCallback = false;
        }
    }

    // ======== Bones & Pose Editor (Phase 14) ========

    private void BoneOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var bc = _vm.BonePoseController;
        bc.ShowBonesOverlay = chkShowBones?.IsChecked == true;
        bc.MajorBonesOnly = chkMajorOnly?.IsChecked == true;
        bc.AutoKeyEnabled = chkAutoKey?.IsChecked == true;
        ApplyBoneFilter();
        _vm.MarkDirty();
    }

    private void RefreshBones_Click(object sender, RoutedEventArgs e) => RefreshBonesFromActiveModel();
    private void BoneSearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyBoneFilter();

    public void RefreshBonesFromActiveModel(bool preserveListIfUnchanged = false)
    {
        if (_vm == null || boneListBox == null) return;
        var param = _vm.FindActiveModelParameterForRig();
        var mp = param as D3DModelShapeParameter;

        // VMD info (cached by file path to avoid repeated disk/cache lookups)
        string curVmdPath = mp?.VmdFilePath ?? string.Empty;
        if (!string.Equals(_lastVmdPath, curVmdPath, StringComparison.Ordinal))
        {
            _lastVmdPath = curVmdPath;
            if (!string.IsNullOrWhiteSpace(curVmdPath))
            {
                var clip = VmdMotionCache.GetOrLoad(curVmdPath);
                string fn = System.IO.Path.GetFileName(curVmdPath);
                _lastVmdInfoText = clip != null
                    ? $"{fn} ({clip.MaxFrame}F / ボーン{clip.BoneTracks.Count} / 表情{clip.MorphTracks.Count})"
                    : $"{fn} (読込失敗)";
            }
            else
            {
                _lastVmdInfoText = "未読込";
            }
        }
        if (!string.Equals(vmdInfoText.Text, _lastVmdInfoText, StringComparison.Ordinal))
            vmdInfoText.Text = _lastVmdInfoText;

        string curModelPath = param?.FilePath ?? string.Empty;
        string curRigRaw = param?.CustomRigData ?? string.Empty;
        string curTlRaw = param?.BonePoseTimelineData ?? string.Empty;
        var curTracks = param?.BoneTracks;

        if (preserveListIfUnchanged &&
            _allBoneRows.Count > 0 &&
            string.Equals(_lastBoneListModelPath, curModelPath, StringComparison.OrdinalIgnoreCase) &&
            ReferenceEquals(_lastBoneListCustomRigRaw, curRigRaw) &&
            ReferenceEquals(_lastBadgeTimelineRaw, curTlRaw) &&
            ReferenceEquals(_lastBadgeBoneTracksRef, curTracks))
        {
            SyncBoneListSelectionOnly();
            SyncBoneSelectionAndSliders();
            return;
        }

        var skel = _vm.GetEffectiveSkeletonForActiveModel();
        if (skel == null || skel.Bones.Length == 0)
        {
            _allBoneRows.Clear();
            _lastBoneListModelPath = curModelPath;
            _lastBoneListCustomRigRaw = curRigRaw;
            _lastBoneListCount = 0;
            _lastBoneBadgeSig = string.Empty;
            _lastBadgeTimelineRaw = curTlRaw;
            _lastBadgeBoneTracksRef = curTracks;
            boneListBox.ItemsSource = null;
            boneEmptyText.Visibility = Visibility.Visible;
            boneCountText.Text = "0 本";
            SyncBoneSelectionAndSliders();
            return;
        }

        var keyed = new HashSet<string>(StringComparer.Ordinal);
        var uiBoneNames = new HashSet<string>(StringComparer.Ordinal);
        if (param != null)
        {
            var tl = param.GetParsedBonePoseTimeline();
            foreach (var kf in tl.Keyframes)
                foreach (var bn in kf.Bones.Keys)
                    keyed.Add(bn);
            foreach (var bn in tl.BasePose.Keys)
                keyed.Add(bn);
            foreach (var bt in param.BoneTracks)
                if (!string.IsNullOrEmpty(bt.BoneName))
                    uiBoneNames.Add(bt.BoneName);
        }

        string badgeSig = string.Join("|", keyed.OrderBy(x => x, StringComparer.Ordinal))
            + "#" + string.Join("|", uiBoneNames.OrderBy(x => x, StringComparer.Ordinal));

        if (preserveListIfUnchanged &&
            string.Equals(_lastBoneListModelPath, curModelPath, StringComparison.OrdinalIgnoreCase) &&
            ReferenceEquals(_lastBoneListCustomRigRaw, curRigRaw) &&
            _lastBoneListCount == skel.Bones.Length &&
            string.Equals(_lastBoneBadgeSig, badgeSig, StringComparison.Ordinal) &&
            _allBoneRows.Count > 0)
        {
            _lastBadgeTimelineRaw = curTlRaw;
            _lastBadgeBoneTracksRef = curTracks;
            SyncBoneListSelectionOnly();
            SyncBoneSelectionAndSliders();
            return;
        }

        _lastBoneListModelPath = curModelPath;
        _lastBoneListCustomRigRaw = curRigRaw;
        _lastBoneListCount = skel.Bones.Length;
        _lastBoneBadgeSig = badgeSig;
        _lastBadgeTimelineRaw = curTlRaw;
        _lastBadgeBoneTracksRef = curTracks;

        // Compute hierarchy depth
        int n = skel.Bones.Length;
        var depths = new int[n];
        for (int k = 0; k < skel.TopologicalOrder.Length; k++)
        {
            int i = skel.TopologicalOrder[k];
            int p = skel.Bones[i].ParentIndex;
            depths[i] = (p >= 0 && p < n) ? depths[p] + 1 : 0;
        }

        var rows = new List<RigBoneRow>(n + (skel.TwoBoneIks?.Count ?? 0));
        if (skel.TwoBoneIks != null)
        {
            for (int ci = 0; ci < skel.TwoBoneIks.Count; ci++)
            {
                var ik = skel.TwoBoneIks[ci];
                if (!ik.Enabled) continue;
                rows.Add(new RigBoneRow
                {
                    Name = ik.TrackKey,
                    DisplayName = ik.TrackKey,
                    Depth = 0,
                    IsIk = true,
                    IsMajor = true,
                    IsMovable = true,
                    HasKeyBadge = keyed.Contains(ik.TrackKey),
                    IsInShapeUi = uiBoneNames.Contains(ik.TrackKey),
                });
            }
        }
        for (int k = 0; k < skel.TopologicalOrder.Length; k++)
        {
            int i = skel.TopologicalOrder[k];
            var b = skel.Bones[i];
            if (!b.IsVisible) continue;
            rows.Add(new RigBoneRow
            {
                Name = b.Name,
                DisplayName = b.Name,
                Depth = depths[i],
                IsIk = b.IsIk,
                IsMajor = skel.IsMajorBone(i),
                IsMovable = b.IsMovable || b.ParentIndex < 0,
                HasKeyBadge = keyed.Contains(b.Name),
                IsInShapeUi = uiBoneNames.Contains(b.Name),
            });
        }
        _allBoneRows = rows;
        ApplyBoneFilter();
        SyncBoneSelectionAndSliders();
    }

    private void SyncBoneListSelectionOnly()
    {
        if (boneListBox?.ItemsSource is not IEnumerable<RigBoneRow> items) return;
        _suppressBoneSelectCallback = true;
        try
        {
            string? selName = _vm?.BonePoseController.SelectedBoneName;
            var match = !string.IsNullOrEmpty(selName)
                ? items.FirstOrDefault(r => string.Equals(r.Name, selName, StringComparison.Ordinal))
                : null;
            if (!ReferenceEquals(boneListBox.SelectedItem, match))
                boneListBox.SelectedItem = match;
        }
        finally
        {
            _suppressBoneSelectCallback = false;
        }
    }

    private void ApplyBoneFilter()
    {
        if (boneListBox == null) return;
        string q = (boneSearchBox.Text ?? string.Empty).Trim();
        bool majorOnly = chkMajorOnly?.IsChecked == true;

        IEnumerable<RigBoneRow> query = _allBoneRows;
        if (majorOnly && string.IsNullOrEmpty(q))
            query = query.Where(r => r.IsMajor);
        if (!string.IsNullOrEmpty(q))
            query = query.Where(r => r.Name.Contains(q, StringComparison.OrdinalIgnoreCase));

        var filtered = query.ToList();
        _suppressBoneSelectCallback = true;
        try
        {
            boneListBox.ItemsSource = filtered;
            string? selName = _vm?.BonePoseController.SelectedBoneName;
            if (!string.IsNullOrEmpty(selName))
                boneListBox.SelectedItem = filtered.FirstOrDefault(r => string.Equals(r.Name, selName, StringComparison.Ordinal));
        }
        finally
        {
            _suppressBoneSelectCallback = false;
        }

        boneCountText.Text = $"{filtered.Count} / {_allBoneRows.Count} 本";
        boneEmptyText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BoneListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressBoneSelectCallback || _vm == null) return;
        if (boneListBox.SelectedItem is RigBoneRow row)
        {
            _cachedEulerBoneName = null;
            _vm.BonePoseController.SelectBone(row.Name);
            _vm.UpdateSelectionStatus();
            SyncBoneSelectionAndSliders();
        }
    }

    private static void SetSliderIfChanged(Iyahon_D3D11Renderer_Core.Controls.NumericTextBoxSlider s, double v)
    {
        if (Math.Abs(s.Value - v) > 1e-4)
            s.Value = v;
    }

    private void SyncBoneSlidersOnly()
    {
        if (_vm == null || _isEditingBoneSlider || boneRotX == null) return;
        string? selName = _vm.BonePoseController.SelectedBoneName;
        if (string.IsNullOrEmpty(selName)) return;

        _vm.TryGetCurrentBoneEulerAndPos(selName, out var eulerDeg, out var pos, out _);
        bool bl = _vm.UseBlenderAxis;
        var uiRot = InternalRotToUi(eulerDeg, bl);
        var uiPos = InternalPosToUi(pos, bl);
        _suppressBoneSliderCallback = true;
        try
        {
            SetSliderIfChanged(boneRotX, uiRot.X);
            SetSliderIfChanged(boneRotY, uiRot.Y);
            SetSliderIfChanged(boneRotZ, uiRot.Z);
            SetSliderIfChanged(bonePosX, uiPos.X);
            SetSliderIfChanged(bonePosY, uiPos.Y);
            SetSliderIfChanged(bonePosZ, uiPos.Z);
        }
        finally
        {
            _suppressBoneSliderCallback = false;
        }
    }

    private void SyncBoneSelectionAndSliders()
    {
        if (_vm == null || selectedBoneTitle == null) return;
        string? selName = _vm.BonePoseController.SelectedBoneName;
        bool hasSel = !string.IsNullOrEmpty(selName);
        string title = hasSel ? $"選択ボーン: {selName}" : "選択ボーン: なし";
        if (!string.Equals(selectedBoneTitle.Text, title, StringComparison.Ordinal))
            selectedBoneTitle.Text = title;

        if (boneRotX.IsEnabled != hasSel) boneRotX.IsEnabled = hasSel;
        if (boneRotY.IsEnabled != hasSel) boneRotY.IsEnabled = hasSel;
        if (boneRotZ.IsEnabled != hasSel) boneRotZ.IsEnabled = hasSel;
        if (bonePosX.IsEnabled != hasSel) bonePosX.IsEnabled = hasSel;
        if (bonePosY.IsEnabled != hasSel) bonePosY.IsEnabled = hasSel;
        if (bonePosZ.IsEnabled != hasSel) bonePosZ.IsEnabled = hasSel;
        if (btnAddBoneKey.IsEnabled != hasSel) btnAddBoneKey.IsEnabled = hasSel;
        if (btnDelBoneKey.IsEnabled != hasSel) btnDelBoneKey.IsEnabled = hasSel;
        if (btnAddBoneToUi.IsEnabled != hasSel) btnAddBoneToUi.IsEnabled = hasSel;

        SyncPhase17QuickBar();

        if (_isEditingBoneSlider) return;

        Vector3 pos = Vector3.Zero;
        Vector3 eulerDeg = Vector3.Zero;
        bool isFromShapeUi = false;
        if (hasSel)
        {
            _vm.TryGetCurrentBoneEulerAndPos(selName!, out eulerDeg, out pos, out isFromShapeUi);
            if (!isFromShapeUi &&
                string.Equals(selName, _cachedEulerBoneName, StringComparison.Ordinal) &&
                !_vm.BonePoseController.IsModalActive)
            {
                Quaternion qCur = EulerDegToQuat(eulerDeg);
                Quaternion qCached = EulerDegToQuat(_cachedEulerDeg);
                if (MathF.Abs(Quaternion.Dot(qCur, qCached)) > 0.9999f)
                    eulerDeg = _cachedEulerDeg;
            }
        }

        bool bl = _vm.UseBlenderAxis;
        var uiRot = InternalRotToUi(eulerDeg, bl);
        var uiPos = InternalPosToUi(pos, bl);
        _suppressBoneSliderCallback = true;
        try
        {
            SetSliderIfChanged(boneRotX, uiRot.X);
            SetSliderIfChanged(boneRotY, uiRot.Y);
            SetSliderIfChanged(boneRotZ, uiRot.Z);
            SetSliderIfChanged(bonePosX, uiPos.X);
            SetSliderIfChanged(bonePosY, uiPos.Y);
            SetSliderIfChanged(bonePosZ, uiPos.Z);
        }
        finally
        {
            _suppressBoneSliderCallback = false;
        }
    }

    private void BoneSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressBoneSliderCallback || _vm == null) return;
        string? selName = _vm.BonePoseController.SelectedBoneName;
        if (string.IsNullOrEmpty(selName)) return;

        _isEditingBoneSlider = true;
        bool bl = _vm.UseBlenderAxis;
        var euler = UiRotToInternal(new Vector3((float)boneRotX.Value, (float)boneRotY.Value, (float)boneRotZ.Value), bl);
        var pos = UiPosToInternal(new Vector3((float)bonePosX.Value, (float)bonePosY.Value, (float)bonePosZ.Value), bl);

        _cachedEulerBoneName = selName;
        _cachedEulerDeg = euler;

        var rot = EulerDegToQuat(euler);
        _vm.PreviewBonePoseDirect(selName, pos, rot);
    }

    private void BoneSlider_ValueCommitted(object sender, EventArgs e)
    {
        if (_suppressBoneSliderCallback || _vm == null) return;
        _isEditingBoneSlider = false;
        string? selName = _vm.BonePoseController.SelectedBoneName;
        if (string.IsNullOrEmpty(selName)) return;

        bool bl = _vm.UseBlenderAxis;
        var euler = UiRotToInternal(new Vector3((float)boneRotX.Value, (float)boneRotY.Value, (float)boneRotZ.Value), bl);
        var pos = UiPosToInternal(new Vector3((float)bonePosX.Value, (float)bonePosY.Value, (float)bonePosZ.Value), bl);

        _cachedEulerBoneName = selName;
        _cachedEulerDeg = euler;

        var rot = EulerDegToQuat(euler);
        _vm.CommitBonePoseFromInspector(selName, pos, rot, euler);
        RefreshBonesFromActiveModel(preserveListIfUnchanged: true);
    }

    private void AddBoneToUiRow_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        if (sender is Button btn && btn.Tag is string boneName)
        {
            _cachedEulerBoneName = null;
            _vm.AddBoneToModelUi(boneName);
            RefreshBonesFromActiveModel();
        }
    }

    private void AddSelectedBoneToUi_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        string? selName = _vm.BonePoseController.SelectedBoneName;
        if (!string.IsNullOrEmpty(selName))
        {
            _cachedEulerBoneName = null;
            _vm.AddBoneToModelUi(selName);
            RefreshBonesFromActiveModel();
        }
    }

    private void LoadVmd_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var dlg = new OpenFileDialog
        {
            Title = "VMDモーションファイルを選択",
            Filter = "MMDモーション (*.vmd)|*.vmd|すべてのファイル (*.*)|*.*",
        };
        if (dlg.ShowDialog() == true)
        {
            _vm.SetVmdFilePath(dlg.FileName);
            RefreshBonesFromActiveModel();
        }
    }

    private void ClearVmd_Click(object sender, RoutedEventArgs e)
    {
        _vm?.SetVmdFilePath(string.Empty);
        RefreshBonesFromActiveModel();
    }

    private void SyncPhase17QuickBar()
    {
        if (_vm == null || springInfoText == null) return;
        var mp = _vm.FindActiveModelParameterForRig() as D3DModelShapeParameter;
        var skel = _vm.GetEffectiveSkeletonForActiveModel();
        bool hasMp = mp != null;

        if (skel != null)
        {
            var chains = skel.GetEffectiveSpringChains();
            string src = skel.HasExplicitSpringBones ? (skel.IsRightHandedSource ? "VRM" : "PMX剛体") : "自動検出";
            string info = $"揺れもの: {chains.Length} ({src})";
            if (!string.Equals(springInfoText.Text, info, StringComparison.Ordinal))
                springInfoText.Text = info;
        }
        else if (!string.Equals(springInfoText.Text, "揺れもの: 0", StringComparison.Ordinal))
        {
            springInfoText.Text = "揺れもの: 0";
        }

        _suppressPhase17Callback = true;
        try
        {
            chkSpringBone.IsEnabled = hasMp;
            chkAutoBlink.IsEnabled = hasMp;
            chkAutoLipSync.IsEnabled = hasMp;
            chkSpringBone.IsChecked = mp?.EnableSpringBone == true;
            chkAutoBlink.IsChecked = mp?.EnableAutoBlink == true;
            chkAutoLipSync.IsChecked = mp != null && mp.LipSyncMode != AutoLipSyncMode.Off;
        }
        finally
        {
            _suppressPhase17Callback = false;
        }
    }

    private void Phase17Toggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressPhase17Callback || _vm == null) return;
        _vm.SetPhase17QuickOption(
            chkSpringBone.IsChecked == true,
            chkAutoBlink.IsChecked == true,
            chkAutoLipSync.IsChecked == true);
    }

    private void AddBoneKey_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        string? selName = _vm.BonePoseController.SelectedBoneName;
        if (string.IsNullOrEmpty(selName)) return;
        bool bl = _vm.UseBlenderAxis;
        var pos = UiPosToInternal(new Vector3((float)bonePosX.Value, (float)bonePosY.Value, (float)bonePosZ.Value), bl);
        var rot = EulerDegToQuat(UiRotToInternal(new Vector3((float)boneRotX.Value, (float)boneRotY.Value, (float)boneRotZ.Value), bl));
        _vm.CommitBonePoseDirect(selName, pos, rot, forceKeyframe: true);
        RefreshBonesFromActiveModel();
    }

    private void DelBoneKey_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        string? selName = _vm.BonePoseController.SelectedBoneName;
        if (string.IsNullOrEmpty(selName)) return;
        _vm.RemoveBoneKeyframeAtCurrentFrame(selName);
        RefreshBonesFromActiveModel();
    }

    private void PrevBoneKey_Click(object sender, RoutedEventArgs e) => _vm?.StepBoneKeyframe(-1);
    private void NextBoneKey_Click(object sender, RoutedEventArgs e) => _vm?.StepBoneKeyframe(1);

    private void ResetBone_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        string? selName = _vm.BonePoseController.SelectedBoneName;
        if (string.IsNullOrEmpty(selName)) return;
        _cachedEulerBoneName = null;
        _vm.ResetBonePose(selName);
        SyncBoneSelectionAndSliders();
    }

    private void ResetAllBones_Click(object sender, RoutedEventArgs e)
    {
        _cachedEulerBoneName = null;
        _vm?.ResetAllBonePoses();
        RefreshBonesFromActiveModel();
    }

    private static Quaternion EulerDegToQuat(Vector3 deg)
    {
        const float d2r = MathF.PI / 180f;
        return Quaternion.Normalize(
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, deg.Z * d2r)
            * Quaternion.CreateFromAxisAngle(Vector3.UnitY, deg.Y * d2r)
            * Quaternion.CreateFromAxisAngle(Vector3.UnitX, deg.X * d2r));
    }

    private static Vector3 QuatToEulerDeg(Quaternion q)
    {
        const float r2d = 180f / MathF.PI;
        q = Quaternion.Normalize(q);
        float rx = MathF.Atan2(2f * (q.W * q.X + q.Y * q.Z), 1f - 2f * (q.X * q.X + q.Y * q.Y));
        float ry = MathF.Asin(Math.Clamp(2f * (q.W * q.Y - q.Z * q.X), -1f, 1f));
        float rz = MathF.Atan2(2f * (q.W * q.Z + q.X * q.Y), 1f - 2f * (q.Y * q.Y + q.Z * q.Z));
        return new Vector3(rx * r2d, ry * r2d, rz * r2d);
    }

    // ======== Rig Edit / Weight Paint / 2-Bone IK (Phase 15) ========

    private void RigEditMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_vm == null || boneEditSubPanel == null || weightPaintSubPanel == null || twoBoneIkSubPanel == null)
            return;
        bool isBone = rigModeBoneEdit.IsChecked == true;
        bool isWt = rigModeWeight.IsChecked == true;
        bool isIk = rigModeIk.IsChecked == true;
        boneEditSubPanel.Visibility = isBone ? Visibility.Visible : Visibility.Collapsed;
        weightPaintSubPanel.Visibility = isWt ? Visibility.Visible : Visibility.Collapsed;
        twoBoneIkSubPanel.Visibility = isIk ? Visibility.Visible : Visibility.Collapsed;
        _vm.RigEditController.SubMode = isWt ? RigEditSubMode.WeightPaint : (isIk ? RigEditSubMode.TwoBoneIk : RigEditSubMode.BoneEdit);
        _vm.UpdateSelectionStatus();
        _vm.MarkDirty();
        RefreshRigEditPanel();
    }

    public void RefreshRigEditPanel()
    {
        if (_vm == null || rigEditBoneList == null || weightBoneList == null || ikListBox == null) return;
        var mp = _vm.FindActiveModelParameterForRig();
        var skel = _vm.GetEffectiveSkeletonForActiveModel();
        var rc = _vm.RigEditController;

        _suppressRigEditCallbacks = true;
        try
        {
            string q = (rigEditSearchBox?.Text ?? string.Empty).Trim();
            bool majorOnly = chkRigEditMajorOnly?.IsChecked == true;
            rc.MajorBonesOnly = majorOnly;
            _vm.BonePoseController.MajorBonesOnly = majorOnly;

            var allRows = new List<RigBoneRow>();
            if (skel != null && skel.Bones.Length > 0)
            {
                int n = skel.Bones.Length;
                var depths = new int[n];
                for (int k = 0; k < skel.TopologicalOrder.Length; k++)
                {
                    int i = skel.TopologicalOrder[k];
                    int p = skel.Bones[i].ParentIndex;
                    depths[i] = (p >= 0 && p < n) ? depths[p] + 1 : 0;
                }
                for (int k = 0; k < skel.TopologicalOrder.Length; k++)
                {
                    int i = skel.TopologicalOrder[k];
                    var b = skel.Bones[i];
                    if (!b.IsVisible) continue;
                    allRows.Add(new RigBoneRow
                    {
                        Name = b.Name,
                        DisplayName = b.Name,
                        Depth = depths[i],
                        IsIk = b.IsIk,
                        IsMajor = skel.IsMajorBone(i),
                    });
                }
            }

            IEnumerable<RigBoneRow> filteredQuery = allRows;
            if (majorOnly && allRows.Count > 30 && string.IsNullOrEmpty(q))
                filteredQuery = filteredQuery.Where(r => r.IsMajor);
            if (!string.IsNullOrEmpty(q))
                filteredQuery = filteredQuery.Where(r => r.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
            var rows = filteredQuery.ToList();

            rigEditBoneList.ItemsSource = rows;
            weightBoneList.ItemsSource = allRows.Count > 30 && majorOnly && string.IsNullOrEmpty(q) ? rows : allRows;

            var selRow = !string.IsNullOrEmpty(rc.SelectedBoneName)
                ? rows.FirstOrDefault(r => string.Equals(r.Name, rc.SelectedBoneName, StringComparison.Ordinal))
                : null;
            rigEditBoneList.SelectedItem = selRow;
            weightBoneList.SelectedItem = !string.IsNullOrEmpty(rc.SelectedBoneName)
                ? ((IEnumerable<RigBoneRow>)weightBoneList.ItemsSource).FirstOrDefault(r => string.Equals(r.Name, rc.SelectedBoneName, StringComparison.Ordinal))
                : null;

            // Parent ComboBox
            var parents = new List<string> { "(なし / ルート)" };
            if (!string.IsNullOrEmpty(rc.SelectedBoneName))
            {
                for (int i = 0; i < allRows.Count; i++)
                    if (!string.Equals(allRows[i].Name, rc.SelectedBoneName, StringComparison.Ordinal))
                        parents.Add(allRows[i].Name);
            }
            editBoneParentCombo.ItemsSource = parents;

            if (!string.IsNullOrEmpty(rc.SelectedBoneName) && skel != null)
            {
                int bIdx = skel.FindBoneIndex(rc.SelectedBoneName);
                if (bIdx >= 0)
                {
                    var b = skel.Bones[bIdx];
                    editBoneNameBox.Text = b.Name;
                    string pName = (b.ParentIndex >= 0 && b.ParentIndex < skel.Bones.Length)
                        ? skel.Bones[b.ParentIndex].Name
                        : "(なし / ルート)";
                    editBoneParentCombo.SelectedItem = pName;
                    bool bl = _vm.UseBlenderAxis;
                    var uiHead = InternalPosToUi(b.RestWorldPosition, bl);
                    var uiTail = InternalPosToUi(b.RestTailPosition, bl);
                    SetSliderIfChanged(headPosX, uiHead.X);
                    SetSliderIfChanged(headPosY, uiHead.Y);
                    SetSliderIfChanged(headPosZ, uiHead.Z);
                    SetSliderIfChanged(tailPosX, uiTail.X);
                    SetSliderIfChanged(tailPosY, uiTail.Y);
                    SetSliderIfChanged(tailPosZ, uiTail.Z);
                }
            }
            else
            {
                editBoneNameBox.Text = string.Empty;
                editBoneParentCombo.SelectedIndex = 0;
            }

            // 2-Bone IK tip ComboBox + live chain preview
            if (ikTipBoneCombo != null)
            {
                var tipCandidates = allRows
                    .Where(r => !majorOnly || allRows.Count <= 30 || r.IsMajor || string.Equals(r.Name, rc.SelectedBoneName, StringComparison.Ordinal))
                    .Select(r => r.Name)
                    .ToList();
                if (!string.IsNullOrEmpty(rc.SelectedBoneName) && !tipCandidates.Contains(rc.SelectedBoneName))
                    tipCandidates.Insert(0, rc.SelectedBoneName);
                ikTipBoneCombo.ItemsSource = tipCandidates;
                ikTipBoneCombo.SelectedItem = !string.IsNullOrEmpty(rc.SelectedBoneName) ? rc.SelectedBoneName : null;

                bool canCreateIk = false;
                if (skel != null && !string.IsNullOrEmpty(rc.SelectedBoneName))
                {
                    int tIdx = skel.FindBoneIndex(rc.SelectedBoneName);
                    int mIdx = (tIdx >= 0 && tIdx < skel.Bones.Length) ? skel.Bones[tIdx].ParentIndex : -1;
                    int rIdx = (mIdx >= 0 && mIdx < skel.Bones.Length) ? skel.Bones[mIdx].ParentIndex : -1;
                    if (tIdx >= 0 && mIdx >= 0 && rIdx >= 0)
                    {
                        ikCandidateChainText.Text = $"チェーン: {skel.Bones[rIdx].Name} → {skel.Bones[mIdx].Name} → {skel.Bones[tIdx].Name}";
                        canCreateIk = true;
                    }
                    else
                    {
                        ikCandidateChainText.Text = "チェーン: 親ボーンが2段以上必要です";
                    }
                }
                else
                {
                    ikCandidateChainText.Text = "チェーン: 先端ボーンを選択してください";
                }
                if (btnAddIkFromBone != null)
                {
                    btnAddIkFromBone.IsEnabled = canCreateIk;
                    btnAddIkFromBone.ToolTip = canCreateIk ? "選択中の3ボーンで2ボーン解析IKを作成します" : "親を2段以上持つボーン（手首・足首など）を選択してください";
                }
            }

            // IK List
            var store = mp?.GetParsedCustomRigStore();
            var ikRows = new List<RigIkRow>();
            if (store != null)
            {
                for (int i = 0; i < store.TwoBoneIks.Count; i++)
                {
                    var ik = store.TwoBoneIks[i];
                    ikRows.Add(new RigIkRow
                    {
                        Name = ik.Name,
                        Enabled = ik.Enabled,
                        ChainText = $"{ik.RootBoneName} → {ik.MidBoneName} → {ik.TipBoneName}",
                    });
                }
            }
            ikListBox.ItemsSource = ikRows;
            var selIkRow = !string.IsNullOrEmpty(rc.SelectedIkName)
                ? ikRows.FirstOrDefault(r => string.Equals(r.Name, rc.SelectedIkName, StringComparison.Ordinal))
                : ikRows.FirstOrDefault();
            ikListBox.SelectedItem = selIkRow;
            var selIk = selIkRow != null && store != null
                ? store.TwoBoneIks.Find(x => string.Equals(x.Name, selIkRow.Name, StringComparison.Ordinal))
                : null;
            selectedIkTitle.Text = selIk != null ? $"選択IK: {selIk.Name}" : "選択IK: なし";
            ikWeightSlider.IsEnabled = selIk != null;
            ikPoleX.IsEnabled = selIk != null;
            ikPoleY.IsEnabled = selIk != null;
            ikPoleZ.IsEnabled = selIk != null;
            if (selIk != null)
            {
                var uiPole = InternalPosToUi(selIk.PoleOffset, _vm.UseBlenderAxis);
                SetSliderIfChanged(ikWeightSlider, selIk.Weight);
                SetSliderIfChanged(ikPoleX, uiPole.X);
                SetSliderIfChanged(ikPoleY, uiPole.Y);
                SetSliderIfChanged(ikPoleZ, uiPole.Z);
            }
        }
        finally
        {
            _suppressRigEditCallbacks = false;
        }
    }

    private void GenHumanoidRig_Click(object sender, RoutedEventArgs e)
    {
        _vm?.GenerateHumanoidPresetRig();
        RefreshRigEditPanel();
        RefreshBonesFromActiveModel();
    }

    private void ForkSkeleton_Click(object sender, RoutedEventArgs e)
    {
        _vm?.ForkBaseSkeletonForEditing();
        RefreshRigEditPanel();
        RefreshBonesFromActiveModel();
    }

    private void AutoWeight_Click(object sender, RoutedEventArgs e)
    {
        _vm?.ComputeAutomaticWeightsForActiveModel();
        RefreshRigEditPanel();
    }

    private void AddCustomBone_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        _vm.AddCustomBone(_vm.RigEditController.SelectedBoneName);
        RefreshRigEditPanel();
        RefreshBonesFromActiveModel();
    }

    private void ExtrudeCustomBone_Click(object sender, RoutedEventArgs e)
    {
        _vm?.ExtrudeSelectedCustomBone();
        RefreshRigEditPanel();
        RefreshBonesFromActiveModel();
    }

    private void DeleteCustomBone_Click(object sender, RoutedEventArgs e)
    {
        _vm?.DeleteSelectedCustomBone();
        RefreshRigEditPanel();
        RefreshBonesFromActiveModel();
    }

    private void ResetCustomRig_Click(object sender, RoutedEventArgs e)
    {
        _vm?.ResetCustomRigData();
        RefreshRigEditPanel();
        RefreshBonesFromActiveModel();
    }

    private void RigEditFilter_Changed(object sender, EventArgs e)
    {
        if (_suppressRigEditCallbacks || _vm == null) return;
        RefreshRigEditPanel();
        _vm.MarkDirty();
    }

    private void IkTipBoneCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRigEditCallbacks || _vm == null) return;
        if (ikTipBoneCombo.SelectedItem is string boneName && !string.IsNullOrEmpty(boneName))
        {
            _vm.RigEditController.SelectedBoneName = boneName;
            _vm.BonePoseController.SelectedBoneName = boneName;
            _vm.UpdateSelectionStatus();
            _vm.MarkDirty();
            RefreshRigEditPanel();
        }
    }

    private void RigEditBoneList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRigEditCallbacks || _vm == null) return;
        if (rigEditBoneList.SelectedItem is RigBoneRow row)
        {
            _vm.RigEditController.SelectedBoneName = row.Name;
            _vm.BonePoseController.SelectedBoneName = row.Name;
            _vm.UpdateSelectionStatus();
            _vm.MarkDirty();
            RefreshRigEditPanel();
        }
    }

    private void WeightBoneList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRigEditCallbacks || _vm == null) return;
        if (weightBoneList.SelectedItem is RigBoneRow row)
        {
            _vm.RigEditController.SelectedBoneName = row.Name;
            _vm.BonePoseController.SelectedBoneName = row.Name;
            _vm.UpdateSelectionStatus();
            _vm.MarkDirty();
            RefreshRigEditPanel();
        }
    }

    private void RenameCustomBone_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        _vm.RenameSelectedCustomBone(editBoneNameBox.Text ?? string.Empty);
        RefreshRigEditPanel();
        RefreshBonesFromActiveModel();
    }

    private void EditBoneParent_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRigEditCallbacks || _vm == null) return;
        if (editBoneParentCombo.SelectedItem is string p)
        {
            string? nextParent = p == "(なし / ルート)" ? null : p;
            _vm.ReparentSelectedCustomBone(nextParent);
            RefreshRigEditPanel();
            RefreshBonesFromActiveModel();
        }
    }

    private void RestJoint_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressRigEditCallbacks || _vm == null) return;
        string? sel = _vm.RigEditController.SelectedBoneName;
        if (string.IsNullOrEmpty(sel)) return;
        bool bl = _vm.UseBlenderAxis;
        var h = UiPosToInternal(new Vector3((float)headPosX.Value, (float)headPosY.Value, (float)headPosZ.Value), bl);
        var t = UiPosToInternal(new Vector3((float)tailPosX.Value, (float)tailPosY.Value, (float)tailPosZ.Value), bl);
        _vm.SetBoneRestPositionsByName(sel, h, t, recordUndo: false);
    }

    private void RestJoint_ValueCommitted(object sender, EventArgs e)
    {
        if (_suppressRigEditCallbacks || _vm == null) return;
        string? sel = _vm.RigEditController.SelectedBoneName;
        if (string.IsNullOrEmpty(sel)) return;
        bool bl = _vm.UseBlenderAxis;
        var h = UiPosToInternal(new Vector3((float)headPosX.Value, (float)headPosY.Value, (float)headPosZ.Value), bl);
        var t = UiPosToInternal(new Vector3((float)tailPosX.Value, (float)tailPosY.Value, (float)tailPosZ.Value), bl);
        _vm.SetBoneRestPositionsByName(sel, h, t, recordUndo: true);
    }

    private void WeightOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_vm == null || chkWeightHeatmap == null || chkBrushMirrorX == null) return;
        _vm.RigEditController.ShowWeightHeatmap = chkWeightHeatmap.IsChecked == true;
        _vm.RigEditController.BrushMirrorX = chkBrushMirrorX.IsChecked == true;
        _vm.MarkDirty();
    }

    private void BrushMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_vm == null || brushAdd == null) return;
        var mode = brushSub.IsChecked == true ? WeightBrushMode.Subtract
                 : brushSet.IsChecked == true ? WeightBrushMode.Set
                 : brushSmooth.IsChecked == true ? WeightBrushMode.Smooth
                 : WeightBrushMode.Add;
        _vm.RigEditController.BrushMode = mode;
        _vm.UpdateSelectionStatus();
        _vm.MarkDirty();
    }

    private void BrushParam_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_vm == null || brushRadiusSlider == null) return;
        _vm.RigEditController.BrushRadiusPx = (float)brushRadiusSlider.Value;
        _vm.RigEditController.BrushStrength = (float)brushStrengthSlider.Value;
        _vm.RigEditController.BrushTargetWeight = (float)brushTargetSlider.Value;
        _vm.UpdateSelectionStatus();
        _vm.MarkDirty();
    }

    private void ClearBoneWeight_Click(object sender, RoutedEventArgs e)
    {
        _vm?.ClearSelectedBoneWeights();
        RefreshRigEditPanel();
    }

    private void AutoSetupIk_Click(object sender, RoutedEventArgs e)
    {
        _vm?.AutoSetupHumanoidTwoBoneIks();
        RefreshRigEditPanel();
        RefreshBonesFromActiveModel();
    }

    private void AddIkFromBone_Click(object sender, RoutedEventArgs e)
    {
        _vm?.AddTwoBoneIkFromSelectedBone();
        RefreshRigEditPanel();
        RefreshBonesFromActiveModel();
    }

    private void IkListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRigEditCallbacks || _vm == null) return;
        if (ikListBox.SelectedItem is RigIkRow row)
        {
            _vm.RigEditController.SelectedIkName = row.Name;
            RefreshRigEditPanel();
        }
    }

    private void IkEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressRigEditCallbacks || _vm == null) return;
        if (sender is CheckBox cb && cb.Tag is string name)
        {
            bool en = cb.IsChecked == true;
            _vm.UpdateTwoBoneIk(name, ik => ik.Enabled = en, recordUndo: true);
            RefreshBonesFromActiveModel();
        }
    }

    private void AddIkToUiRow_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        if (sender is Button btn && btn.Tag is string name)
        {
            _vm.AddTwoBoneIkToShapeUi(name);
            RefreshBonesFromActiveModel();
        }
    }

    private void DeleteIkRow_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        if (sender is Button btn && btn.Tag is string name)
        {
            _vm.RemoveTwoBoneIk(name);
            RefreshRigEditPanel();
            RefreshBonesFromActiveModel();
        }
    }

    private void IkParam_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressRigEditCallbacks || _vm == null) return;
        string? name = _vm.RigEditController.SelectedIkName;
        if (string.IsNullOrEmpty(name)) return;
        float w = (float)ikWeightSlider.Value;
        var po = UiPosToInternal(new Vector3((float)ikPoleX.Value, (float)ikPoleY.Value, (float)ikPoleZ.Value), _vm.UseBlenderAxis);
        _vm.UpdateTwoBoneIk(name, ik => { ik.Weight = w; ik.PoleOffset = po; }, recordUndo: false);
    }

    private void IkParam_Committed(object sender, EventArgs e)
    {
        if (_suppressRigEditCallbacks || _vm == null) return;
        string? name = _vm.RigEditController.SelectedIkName;
        if (string.IsNullOrEmpty(name)) return;
        float w = (float)ikWeightSlider.Value;
        var po = UiPosToInternal(new Vector3((float)ikPoleX.Value, (float)ikPoleY.Value, (float)ikPoleZ.Value), _vm.UseBlenderAxis);
        _vm.UpdateTwoBoneIk(name, ik => { ik.Weight = w; ik.PoleOffset = po; }, recordUndo: true);
    }

    // ======== Phase 16: Video AI Pose Estimation UI Handlers ========

    private void RefreshVideoPoseModelStatus()
    {
        if (vpModelStatusText == null) return;
        vpModelStatusText.Text = PoseModelManager.BuildStatusSummary();
    }

    private async void VpDownloadBasic_Click(object sender, RoutedEventArgs e)
    {
        await RunVpModelDownloadAsync(PoseModelManager.BasicPackIds);
    }

    private async void VpDownload3D_Click(object sender, RoutedEventArgs e)
    {
        await RunVpModelDownloadAsync(PoseModelManager.HighAccuracy3DIds);
    }

    private async System.Threading.Tasks.Task RunVpModelDownloadAsync(PoseModelId[] ids)
    {
        if (_vpDlCts != null) return;
        var cts = new CancellationTokenSource();
        _vpDlCts = cts;

        vpDlBasicBtn.IsEnabled = false;
        vpDl3DBtn.IsEnabled = false;
        vpDlCancelBtn.Visibility = Visibility.Visible;
        vpDlProgress.Visibility = Visibility.Visible;
        vpDlProgress.Value = 0;
        vpDlMsgText.Visibility = Visibility.Visible;
        vpDlMsgText.Text = "モデルをダウンロード準備中...";

        var progress = new Progress<(double Percent, string Message)>(p =>
        {
            vpDlProgress.Value = Math.Clamp(p.Percent, 0, 100);
            vpDlMsgText.Text = p.Message;
        });

        try
        {
            var result = await PoseModelManager.DownloadModelsAsync(ids, progress, null, cts.Token);
            vpDlMsgText.Text = result.Message;
            D3D11RendererSettings.Default.RefreshPoseAiStatus();
            RefreshVideoPoseModelStatus();
        }
        catch (OperationCanceledException)
        {
            vpDlMsgText.Text = "ダウンロードを中止しました。";
        }
        catch (Exception ex)
        {
            vpDlMsgText.Text = $"ダウンロードエラー: {ex.Message}";
        }
        finally
        {
            vpDlBasicBtn.IsEnabled = true;
            vpDl3DBtn.IsEnabled = true;
            vpDlCancelBtn.Visibility = Visibility.Collapsed;
            vpDlProgress.Visibility = Visibility.Collapsed;
            cts.Dispose();
            if (ReferenceEquals(_vpDlCts, cts))
                _vpDlCts = null;
        }
    }

    private void VpDownloadCancel_Click(object sender, RoutedEventArgs e)
    {
        _vpDlCts?.Cancel();
    }

    private void VpSelectMedia_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "ポーズ推定する動画または画像を選択",
            Filter = "動画 / 画像 (*.mp4;*.mov;*.avi;*.mkv;*.webm;*.wmv;*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.mp4;*.mov;*.avi;*.mkv;*.webm;*.wmv;*.png;*.jpg;*.jpeg;*.webp;*.bmp|すべてのファイル (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;

        _vpMediaPath = dlg.FileName;
        vpMediaPathText.Text = Path.GetFileName(dlg.FileName);
        if (VideoFrameReader.TryProbeMedia(dlg.FileName, out var info, out string err))
        {
            vpMediaInfoText.Text = info.IsImage
                ? $"画像 {info.Width}x{info.Height}"
                : $"動画 {info.Width}x{info.Height} | {info.Fps:F1}fps | {info.DurationSeconds:F1}秒 ({info.TotalFrames}F)";
        }
        else
        {
            vpMediaInfoText.Text = $"情報取得失敗: {err}";
        }
    }

    private async void VpRun_Click(object sender, RoutedEventArgs e)
    {
        if (_vpRunCts != null) return;
        if (_vm == null)
        {
            vpRunStatusText.Text = "ビューポートが初期化されていません。";
            return;
        }
        if (string.IsNullOrWhiteSpace(_vpMediaPath) || !File.Exists(_vpMediaPath))
        {
            vpRunStatusText.Text = "先に入力動画または画像を選択してください。";
            return;
        }
        var skel = _vm.GetEffectiveSkeletonForActiveModel();
        if (skel == null || skel.Bones.Length == 0)
        {
            vpRunStatusText.Text = "ボーン付きの 3Dモデル (またはリグ生成済み図形) を選択してください。";
            return;
        }

        double.TryParse(vpStartSecBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double startSec);
        double.TryParse(vpEndSecBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double endSec);
        double sampleFps = 24.0;
        if (vpSampleFpsCombo.SelectedItem is ComboBoxItem fpsItem && fpsItem.Tag is string fpsTag)
            double.TryParse(fpsTag, NumberStyles.Float, CultureInfo.InvariantCulture, out sampleFps);

        var detectorKind = ((vpDetectorCombo.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "Anime" => PersonDetectorKind.Anime,
            "LiveAction" => PersonDetectorKind.LiveAction,
            "FullFrame" => PersonDetectorKind.FullFrame,
            _ => PersonDetectorKind.Auto,
        };
        var modelKind = (vpModelCombo.SelectedItem as ComboBoxItem)?.Tag as string == "Rtmw3dX"
            ? PoseEstimatorModelKind.Rtmw3dX
            : PoseEstimatorModelKind.DwPose;
        var targetPolicy = ((vpTargetCombo.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "Center" => TargetPersonPolicy.Center,
            "Leftmost" => TargetPersonPolicy.Leftmost,
            "Rightmost" => TargetPersonPolicy.Rightmost,
            _ => TargetPersonPolicy.Largest,
        };

        var options = new PoseEstimationOptions
        {
            DetectorKind = detectorKind,
            EstimatorModel = modelKind,
            TargetPolicy = targetPolicy,
            StartSeconds = Math.Max(0.0, startSec),
            EndSeconds = Math.Max(0.0, endSec),
            SampleFps = Math.Clamp(sampleFps, 1.0, 120.0),
            Smoothing = (float)Math.Clamp(vpSmoothSlider.Value, 0.0, 1.0),
            MirrorX = vpChkMirror.IsChecked == true,
            EnableRootMotion = vpChkRootMotion.IsChecked == true,
            EnableFootGrounding = vpChkFootGround.IsChecked == true,
            UpperBodyOnly = vpChkUpperOnly.IsChecked == true,
            EnableFingers = vpChkFingers.IsChecked == true,
            TargetTimelineFps = _vm.ActiveTimelineFps,
            StartFrameOffset = vpChkFromCurrentFrame.IsChecked == true ? _vm.GetActiveItemFrameForRig() : 0,
            MergeIntoExistingTimeline = vpChkMerge.IsChecked == true,
            UseGpuDirectMl = vpChkUseGpu.IsChecked == true,
        };

        if (!PoseModelManager.AreRequiredModelsReady(options, out string missing))
        {
            vpRunStatusText.Text = missing;
            return;
        }

        var cts = new CancellationTokenSource();
        _vpRunCts = cts;

        vpRunBtn.IsEnabled = false;
        vpRunCancelBtn.Visibility = Visibility.Visible;
        vpRunProgress.Visibility = Visibility.Visible;
        vpRunProgress.Value = 0;
        vpRunStatusText.Text = "推定を開始しています...";

        var progress = new Progress<(double Percent, string Message)>(p =>
        {
            vpRunProgress.Value = Math.Clamp(p.Percent, 0, 100);
            vpRunStatusText.Text = p.Message;
        });

        try
        {
            var result = await VideoPosePipeline.RunAsync(_vpMediaPath, skel, options, progress, cts.Token);
            if (result.Success && result.Timeline != null)
            {
                _vpLastTimeline = result.Timeline;
                _vpLastSkeleton = skel;
                vpExportVmdBtn.IsEnabled = true;
                _vm.ApplyVideoPoseTimeline(result.Timeline, options.MergeIntoExistingTimeline);
                vpRunStatusText.Text = result.Message + "（タイムラインへ適用済み）";
                RefreshBonesFromActiveModel();
            }
            else
            {
                vpRunStatusText.Text = result.Message;
            }
        }
        catch (OperationCanceledException)
        {
            vpRunStatusText.Text = "ポーズ推定を中止しました。";
        }
        catch (Exception ex)
        {
            vpRunStatusText.Text = $"推定エラー: {ex.Message}";
        }
        finally
        {
            vpRunBtn.IsEnabled = true;
            vpRunCancelBtn.Visibility = Visibility.Collapsed;
            vpRunProgress.Visibility = Visibility.Collapsed;
            cts.Dispose();
            if (ReferenceEquals(_vpRunCts, cts))
                _vpRunCts = null;
        }
    }

    private void VpRunCancel_Click(object sender, RoutedEventArgs e)
    {
        _vpRunCts?.Cancel();
    }

    private void VpExportVmd_Click(object sender, RoutedEventArgs e)
    {
        if (_vpLastTimeline == null || _vpLastSkeleton == null || _vm == null)
        {
            vpRunStatusText.Text = "先に動画からポーズ推定を実行してください。";
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "推定モーションを VMD ファイルとして保存",
            Filter = "VMD モーション (*.vmd)|*.vmd",
            FileName = "ai_pose_motion.vmd",
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            bool ok = PoseSmootherAndRetargeter.ExportTimelineToVmd(
                _vpLastTimeline, _vpLastSkeleton, dlg.FileName, _vm.ActiveTimelineFps);
            vpRunStatusText.Text = ok
                ? $"VMD保存完了: {Path.GetFileName(dlg.FileName)}"
                : "VMD保存に失敗しました。";
        }
        catch (Exception ex)
        {
            vpRunStatusText.Text = $"VMD保存エラー: {ex.Message}";
        }
    }
}
