using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Iyahon_D3D11Renderer_Core.Model3D;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modeling;
using Microsoft.Win32;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.UndoRedo;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Viewport3D;

internal enum MeshSelectMode
{
    Vertex,
    Edge,
    Face,
}

public enum ViewportWorkspaceTab
{
    Layout,
    Shading,
    GeometryNodes,
    RigAnim,
}

public sealed class MaterialSlotItem
{
    public int Index { get; init; }
    public string Name { get; init; } = "Material";
    public Brush ColorSwatch { get; init; } = Brushes.White;
    public int FaceCount { get; init; }
    public string DisplayText => $"[{Index}] {Name} ({FaceCount}面)";
    public override string ToString() => DisplayText;
}

public sealed class Viewport3DViewModel : INotifyPropertyChanged, ITimelineToolViewModel, IToolViewModel, IDisposable
{
    private Timeline? _timeline;
    private UndoRedoManager? _undoRedoManager;
    private ViewportSceneSnapshot? _snapshot;
    private bool _disposed;
    private bool _dirty = true;
    private ulong _lastExternalLiveHash;
    private long _lastExternalLiveSeq = -1;
    private int _refreshPending;
    private bool _isModelEditMode;
    private MeshSelectMode _meshSelectMode = MeshSelectMode.Vertex;
    private string? _editModeNotice;
    private bool _isMaterialPanelOpen;
    private bool _isModifierPanelOpen;
    private bool _isTransformPanelOpen;
    private bool _isOutlinerOpen = true;
    private bool _isXRayEnabled;
    private bool _syncingMaterialUi;
    private bool _syncingTransformUi;
    private bool _transformDirtyForUndo;
    private string _overlapPickHint = string.Empty;
    private bool _mutatingModifierData;
    private bool _mutatingRigData;
    private Model3D.ID3DModelTransformParameter? _watchedModifierParam;
    private ViewportWorkspaceTab _activeWorkspaceTab = ViewportWorkspaceTab.Layout;

    internal ViewportCamera Camera { get; } = new();
    internal ViewportManipulator Manipulator { get; } = new();
    internal Viewport3DRenderer Renderer { get; } = new();
    internal ViewportRenderOptions RenderOptions { get; } = new();
    internal MeshEditSession EditSession { get; } = new();
    internal ViewportCameraPathController CameraPathController { get; } = new();
    internal ViewportBezierCurveController BezierCurveController { get; } = new();
    internal ViewportLatticeController LatticeController { get; } = new();

    public event Action? ShadingGraphChanged;
    public event Action? ModifiersChanged;
    public event EventHandler? GeometryNodesGraphChanged;
    public event Action? ShapeKeysChanged;
    public event Action? BonePoseChanged;
    public event Action? RigDataChanged;
    public event Action? OutlinerChanged;
    internal void NotifyRigDataChanged() => RigDataChanged?.Invoke();

    public bool IsOutlinerOpen
    {
        get => _isOutlinerOpen;
        set
        {
            if (_isOutlinerOpen != value)
            {
                _isOutlinerOpen = value;
                OnPropertyChanged(nameof(IsOutlinerOpen));
                if (value) OutlinerChanged?.Invoke();
            }
        }
    }

    internal Rigging.ViewportBonePoseController BonePoseController { get; } = new();
    internal Rigging.ViewportRigEditController RigEditController { get; } = new();
    private bool _isBonePoseSubTabActive;
    private bool _isRigEditSubTabActive;

    public bool IsBonePoseSubTabActive
    {
        get => _isBonePoseSubTabActive;
        set
        {
            if (_isBonePoseSubTabActive != value)
            {
                _isBonePoseSubTabActive = value;
                if (!value && BonePoseController.IsModalActive)
                    BonePoseController.CancelModal();
                OnPropertyChanged(nameof(IsBonePoseSubTabActive));
                MarkDirty();
            }
        }
    }

    public bool IsRigEditSubTabActive
    {
        get => _isRigEditSubTabActive;
        set
        {
            if (_isRigEditSubTabActive != value)
            {
                _isRigEditSubTabActive = value;
                if (!value)
                {
                    if (RigEditController.IsBoneModalActive)
                        RigEditController.CancelBoneJointModal();
                    if (RigEditController.IsPainting)
                        RigEditController.EndPaintStroke();
                }
                OnPropertyChanged(nameof(IsRigEditSubTabActive));
                RigDataChanged?.Invoke();
                MarkDirty();
            }
        }
    }

    private IVideoItem? _shapeKeyPreviewItem;
    private readonly Dictionary<string, float> _shapeKeyPreviewWeights = new(StringComparer.Ordinal);

    public ViewportWorkspaceTab ActiveWorkspaceTab
    {
        get => _activeWorkspaceTab;
        set => SetWorkspaceTab(value);
    }

    public bool IsLayoutWorkspace => _activeWorkspaceTab == ViewportWorkspaceTab.Layout;
    public bool IsShadingWorkspace => _activeWorkspaceTab == ViewportWorkspaceTab.Shading;
    public bool IsGeometryNodesWorkspace => _activeWorkspaceTab == ViewportWorkspaceTab.GeometryNodes;
    public bool IsRigAnimWorkspace => _activeWorkspaceTab == ViewportWorkspaceTab.RigAnim;
    public bool IsBottomNodeEditorVisible => IsShadingWorkspace || IsGeometryNodesWorkspace;
    public bool IsShapeKeyVertexEditing => EditSession.IsActive && EditSession.IsShapeKeyEditMode;
    public string EditingShapeKeyName => EditSession.EditingShapeKeyName ?? string.Empty;
    public bool IsLeftToolRailVisible => IsLayoutWorkspace || IsShapeKeyVertexEditing;
    public bool HasShadingTarget => EditSession.IsActive;
    public bool IsShadingTargetMissing => !EditSession.IsActive;
    public string ShadingTargetName => EditSession.TargetParameter switch
    {
        D3DPrimitiveShapeParameter p => $"D3D11 図形 ({p.ShapeKind})",
        D3DModelShapeParameter => "D3D11 3Dモデル",
        _ => "未選択"
    };

    public bool HasGeometryNodesTarget => HasModifierTarget;
    public bool IsGeometryNodesTargetMissing => !HasModifierTarget;
    public string GeometryNodesTargetName => ModifierTargetName;
    public bool HasActiveGeometryNodesModifier => GetActiveGeometryNodesModifier() != null;
    public bool IsGeometryNodesModifierMissing => HasModifierTarget && GetActiveGeometryNodesModifier() == null;

    public ObservableCollection<MaterialSlotItem> MaterialSlots { get; } = new();

    internal ViewportPartManipulator PartManipulator { get; } = new();
    public IItem? SelectedModelPartItem { get; private set; }
    public string? SelectedModelPartKey { get; private set; }
    public bool HasSelectedModelPart => SelectedModelPartItem != null && !string.IsNullOrEmpty(SelectedModelPartKey);

    public UndoRedoManager? UndoRedoManager => _undoRedoManager;
    public Timeline? Timeline => _timeline;
    internal ViewportSceneSnapshot? CurrentSnapshot => _snapshot;
    public bool UseBlenderAxis => _snapshot?.Environment.UseBlenderAxis ?? false;

    public bool IsDirty => _dirty;
    public void ClearDirty() => _dirty = false;
    public void MarkRenderDirtyOnly() => _dirty = true;

    public void MarkDirty()
    {
        _dirty = true;
        UpdateSelectionStatus();
    }

    internal void ResetLiveExternalPollState()
    {
        _lastExternalLiveHash = 0;
        _lastExternalLiveSeq = -1;
    }

    internal void PollLiveSelectedItemChanges()
    {
        if (_dirty || _snapshot == null || _timeline == null) return;

        ulong hash = 14695981039346656037UL;
        static void FoldLong(ref ulong h, long v)
        {
            unchecked
            {
                h ^= (ulong)v;
                h *= 1099511628211UL;
            }
        }
        static void FoldDouble(ref ulong h, double v)
        {
            long q = double.IsFinite(v) ? (long)Math.Round(v * 1000.0) : 0L;
            FoldLong(ref h, q);
        }
        static void FoldBool(ref ulong h, bool v) => FoldLong(ref h, v ? 1L : 0L);
        static void FoldString(ref ulong h, string? s)
        {
            if (string.IsNullOrEmpty(s)) { FoldLong(ref h, 0L); return; }
            FoldLong(ref h, s.Length);
            unchecked
            {
                for (int i = 0; i < s.Length; i++)
                {
                    h ^= s[i];
                    h *= 1099511628211UL;
                }
            }
        }

        var selectedItems = _timeline.SelectedItems;
        var snapItems = _snapshot.Items;
        try
        {
            for (int sIdx = 0; sIdx < selectedItems.Count; sIdx++)
            {
                if (selectedItems[sIdx] is not IVideoItem selItem) continue;
                for (int i = 0; i < snapItems.Count; i++)
                {
                    var entry = snapItems[i];
                    if (!ReferenceEquals(entry.Item, selItem)) continue;

                    long f = entry.ItemFrame;
                    long len = Math.Max(1L, entry.ItemLength);
                    int fps = Math.Max(1, entry.Fps);

                    FoldLong(ref hash, entry.Layer);
                    FoldDouble(ref hash, selItem.X.GetValue(f, len, fps));
                    FoldDouble(ref hash, selItem.Y.GetValue(f, len, fps));
                    FoldDouble(ref hash, selItem.Z.GetValue(f, len, fps));
                    FoldDouble(ref hash, selItem.Zoom.GetValue(f, len, fps));
                    FoldDouble(ref hash, selItem.Rotation.GetValue(f, len, fps));
                    FoldDouble(ref hash, selItem.Opacity.GetValue(f, len, fps));

                    if (selItem.VideoEffects != null)
                    {
                        for (int eIdx = selItem.VideoEffects.Count - 1; eIdx >= 0; eIdx--)
                        {
                            if (selItem.VideoEffects[eIdx] is YukkuriMovieMaker.Project.Effects.RotateEffect re && re.IsEnabled)
                            {
                                FoldDouble(ref hash, re.X.GetValue(f, len, fps));
                                FoldDouble(ref hash, re.Y.GetValue(f, len, fps));
                                FoldDouble(ref hash, re.Z.GetValue(f, len, fps));
                                break;
                            }
                        }
                    }

                    var cp = ViewportModelSpec.ResolveLiveCenterPoint3D(entry);
                    FoldBool(ref hash, cp.Enabled);
                    if (cp.Enabled)
                    {
                        FoldLong(ref hash, (long)cp.AlignX);
                        FoldLong(ref hash, (long)cp.AlignY);
                        FoldLong(ref hash, (long)cp.AlignZ);
                        FoldDouble(ref hash, cp.CustomOffset.X);
                        FoldDouble(ref hash, cp.CustomOffset.Y);
                        FoldDouble(ref hash, cp.CustomOffset.Z);
                        FoldBool(ref hash, cp.IsKeepPosition);
                    }

                    if (selItem is ShapeItem si && si.ShapeParameter is ID3DModelTransformParameter mp)
                    {
                        FoldBool(ref hash, mp.NormalizeSize);
                        FoldBool(ref hash, mp.GroundToOrigin);
                        FoldDouble(ref hash, mp.UnitScale.GetValue(f, len, fps));
                        FoldDouble(ref hash, mp.ModelScale.GetValue(f, len, fps));
                        FoldDouble(ref hash, mp.ScaleX.GetValue(f, len, fps));
                        FoldDouble(ref hash, mp.ScaleY.GetValue(f, len, fps));
                        FoldDouble(ref hash, mp.ScaleZ.GetValue(f, len, fps));
                        FoldDouble(ref hash, mp.LocalRotX.GetValue(f, len, fps));
                        FoldDouble(ref hash, mp.LocalRotY.GetValue(f, len, fps));
                        FoldDouble(ref hash, mp.LocalRotZ.GetValue(f, len, fps));

                        FoldDouble(ref hash, mp.RigPoseWeight.GetValue(f, len, fps));
                        FoldLong(ref hash, mp.BonePoseTimelineData?.Length ?? 0);
                        FoldLong(ref hash, mp.CustomRigData?.Length ?? 0);

                        var bTracks = mp.BoneTracks;
                        FoldLong(ref hash, bTracks.Count);
                        for (int b = 0; b < bTracks.Count; b++)
                        {
                            var bt = bTracks[b];
                            FoldBool(ref hash, bt.IsEnabled);
                            FoldString(ref hash, bt.BoneName);
                            FoldDouble(ref hash, bt.RotX.GetValue(f, len, fps));
                            FoldDouble(ref hash, bt.RotY.GetValue(f, len, fps));
                            FoldDouble(ref hash, bt.RotZ.GetValue(f, len, fps));
                            FoldDouble(ref hash, bt.PosX.GetValue(f, len, fps));
                            FoldDouble(ref hash, bt.PosY.GetValue(f, len, fps));
                            FoldDouble(ref hash, bt.PosZ.GetValue(f, len, fps));
                        }

                        if (mp is D3DModelShapeParameter d3dMp)
                        {
                            FoldDouble(ref hash, d3dMp.VmdSpeed.GetValue(f, len, fps));
                            FoldDouble(ref hash, d3dMp.VmdOffsetFrame.GetValue(f, len, fps));
                            FoldBool(ref hash, d3dMp.VmdLoop);
                            FoldBool(ref hash, d3dMp.VmdApplyMorphs);
                            FoldLong(ref hash, d3dMp.VmdFilePath?.GetHashCode() ?? 0);

                            var sKeys = d3dMp.ShapeKeys;
                            FoldLong(ref hash, sKeys.Count);
                            for (int k = 0; k < sKeys.Count; k++)
                            {
                                var sk = sKeys[k];
                                FoldBool(ref hash, sk.IsEnabled);
                                FoldString(ref hash, sk.KeyName);
                                FoldDouble(ref hash, sk.Weight.GetValue(f, len, fps));
                            }
                        }
                    }
                    break;
                }
            }
        }
        catch
        {
            return;
        }

        if (_lastExternalLiveSeq != _snapshot.SequenceId)
        {
            _lastExternalLiveSeq = _snapshot.SequenceId;
            _lastExternalLiveHash = hash;
            return;
        }

        if (hash != _lastExternalLiveHash)
        {
            _lastExternalLiveHash = hash;
            MarkRenderDirtyOnly();
        }
    }

    public bool IsTranslateMode => !IsModelEditMode && Manipulator.Mode == GizmoMode.Translate;
    public bool IsRotateMode => !IsModelEditMode && Manipulator.Mode == GizmoMode.Rotate;
    public bool IsScaleMode => !IsModelEditMode && Manipulator.Mode == GizmoMode.Scale;

    public bool IsEditGizmoTranslate => EditSession.EditGizmoMode == GizmoMode.Translate;
    public bool IsEditGizmoRotate => EditSession.EditGizmoMode == GizmoMode.Rotate;
    public bool IsEditGizmoScale => EditSession.EditGizmoMode == GizmoMode.Scale;

    public bool IsEditOverlayLightweight => EditSession.OverlayDisplayMode == Modeling.EditOverlayDisplayMode.Lightweight;
    public bool IsEditOverlayLod => EditSession.OverlayDisplayMode == Modeling.EditOverlayDisplayMode.Lod;
    public bool IsEditOverlayAll => EditSession.OverlayDisplayMode == Modeling.EditOverlayDisplayMode.All;

    public bool IsXRayEnabled
    {
        get => _isXRayEnabled;
        set
        {
            if (_isXRayEnabled != value)
            {
                _isXRayEnabled = value;
                RenderOptions.IsXRayEnabled = value;
                EditSession.XRayEnabled = value;
                OnPropertyChanged(nameof(IsXRayEnabled));
                MarkDirty();
            }
        }
    }

    internal ViewportShadingMode ShadingMode
    {
        get => RenderOptions.ShadingMode;
        set
        {
            if (RenderOptions.ShadingMode != value)
            {
                RenderOptions.ShadingMode = value;
                OnPropertyChanged(nameof(IsSolidShading));
                OnPropertyChanged(nameof(IsWireframeShading));
                MarkDirty();
            }
        }
    }

    public bool IsSolidShading => RenderOptions.ShadingMode == ViewportShadingMode.Solid;
    public bool IsWireframeShading => RenderOptions.ShadingMode == ViewportShadingMode.Wireframe;

    public void ToggleWireframeMode()
        => ShadingMode = ShadingMode == ViewportShadingMode.Solid ? ViewportShadingMode.Wireframe : ViewportShadingMode.Solid;

    public bool IsSnapEnabled
    {
        get => Manipulator.SnapEnabled;
        set
        {
            if (Manipulator.SnapEnabled != value)
            {
                Manipulator.SnapEnabled = value;
                OnPropertyChanged(nameof(IsSnapEnabled));
                MarkDirty();
            }
        }
    }

    public float GridSpacing
    {
        get => RenderOptions.GridSpacing;
        set
        {
            float clamped = Math.Clamp(value, 10f, 500f);
            if (MathF.Abs(RenderOptions.GridSpacing - clamped) > 0.01f)
            {
                RenderOptions.GridSpacing = clamped;
                Manipulator.GridSnapStep = clamped;
                OnPropertyChanged(nameof(GridSpacing));
                OnPropertyChanged(nameof(SnapBadgeText));
                MarkDirty();
            }
        }
    }

    public float AngleSnapDeg
    {
        get => Manipulator.AngleSnapDeg;
        set
        {
            float clamped = Math.Clamp(value, 1f, 90f);
            if (MathF.Abs(Manipulator.AngleSnapDeg - clamped) > 0.01f)
            {
                Manipulator.AngleSnapDeg = clamped;
                OnPropertyChanged(nameof(AngleSnapDeg));
                OnPropertyChanged(nameof(SnapBadgeText));
                MarkDirty();
            }
        }
    }

    public string SnapBadgeText => $"{GridSpacing:0}px / {AngleSnapDeg:0}°";

    public bool IsTransformPanelOpen
    {
        get => _isTransformPanelOpen;
        set
        {
            if (_isTransformPanelOpen != value)
            {
                _isTransformPanelOpen = value;
                if (value)
                {
                    if (_isMaterialPanelOpen) IsMaterialPanelOpen = false;
                    if (_isModifierPanelOpen) IsModifierPanelOpen = false;
                    NotifyTransformPanelChanged();
                }
                OnPropertyChanged(nameof(IsTransformPanelOpen));
                OnPropertyChanged(nameof(IsLayoutTransformPanelVisible));
            }
        }
    }

    public bool IsLayoutTransformPanelVisible => IsLayoutWorkspace && _isTransformPanelOpen;

    public bool IsMaterialPanelOpen
    {
        get => _isMaterialPanelOpen;
        set
        {
            if (_isMaterialPanelOpen != value)
            {
                _isMaterialPanelOpen = value;
                if (value)
                {
                    if (_isModifierPanelOpen)
                    {
                        _isModifierPanelOpen = false;
                        OnPropertyChanged(nameof(IsModifierPanelOpen));
                        OnPropertyChanged(nameof(IsLayoutModifierPanelVisible));
                    }
                    if (_isTransformPanelOpen)
                    {
                        _isTransformPanelOpen = false;
                        OnPropertyChanged(nameof(IsTransformPanelOpen));
                        OnPropertyChanged(nameof(IsLayoutTransformPanelVisible));
                    }
                }
                if (value && !_isModelEditMode && IsLayoutWorkspace)
                {
                    EnsureMaterialSessionActive();
                    SyncMaterialPropertiesFromSession(rebuildSlots: true);
                    NotifyEditModeStateChanged();
                }
                else if (!value && !_isModelEditMode && !IsShadingWorkspace && EditSession.IsActive)
                {
                    EditSession.Exit(commitChanges: true);
                    SyncMaterialPropertiesFromSession(rebuildSlots: true);
                    NotifyEditModeStateChanged();
                }
                OnPropertyChanged(nameof(IsMaterialPanelOpen));
                OnPropertyChanged(nameof(IsMaterialPanelVisible));
                OnPropertyChanged(nameof(IsLayoutMaterialPanelVisible));
                MarkDirty();
            }
        }
    }

    public bool IsMaterialPanelVisible => _isMaterialPanelOpen;
    public bool IsLayoutMaterialPanelVisible => IsLayoutWorkspace && _isMaterialPanelOpen;

    public bool IsModifierPanelOpen
    {
        get => _isModifierPanelOpen;
        set
        {
            if (_isModifierPanelOpen != value)
            {
                _isModifierPanelOpen = value;
                if (value)
                {
                    if (_isMaterialPanelOpen)
                    {
                        _isMaterialPanelOpen = false;
                        OnPropertyChanged(nameof(IsMaterialPanelOpen));
                        OnPropertyChanged(nameof(IsMaterialPanelVisible));
                        OnPropertyChanged(nameof(IsLayoutMaterialPanelVisible));
                    }
                    if (_isTransformPanelOpen)
                    {
                        _isTransformPanelOpen = false;
                        OnPropertyChanged(nameof(IsTransformPanelOpen));
                        OnPropertyChanged(nameof(IsLayoutTransformPanelVisible));
                    }
                }
                OnPropertyChanged(nameof(IsModifierPanelOpen));
                OnPropertyChanged(nameof(IsLayoutModifierPanelVisible));
                if (value) ModifiersChanged?.Invoke();
            }
        }
    }

    public bool IsLayoutModifierPanelVisible => IsLayoutWorkspace && _isModifierPanelOpen;

    public IVideoItem? ModifierTargetItem => EditSession.IsActive ? EditSession.TargetItem : FindEditableModelItem();

    internal Model3D.ID3DModelTransformParameter? ModifierTargetParameter =>
        EditSession.IsActive
            ? EditSession.TargetParameter
            : (FindEditableModelItem() is ShapeItem si ? si.ShapeParameter as Model3D.ID3DModelTransformParameter : null);

    public bool HasModifierTarget => ModifierTargetParameter != null;

    public string ModifierTargetName => ModifierTargetParameter switch
    {
        D3DPrimitiveShapeParameter p => $"D3D11 図形 ({p.ShapeKind})",
        D3DModelShapeParameter => "D3D11 3Dモデル",
        _ => "3Dモデル / 図形を未選択"
    };

    public int ModifierCount => GetCurrentModifierStack().Items.Count;

    public string ModifierButtonLabel => ModifierCount > 0 ? $"モディファイア ({ModifierCount})" : "モディファイア";

    public bool IsModelEditMode
    {
        get => _isModelEditMode;
        set
        {
            if (_isModelEditMode == value) return;

            if (value)
            {
                var target = FindEditableModelItem();
                if (target == null || (!EditSession.IsActive && !EditSession.Enter(target, _snapshot, Manipulator)) ||
                    (!ReferenceEquals(EditSession.TargetItem, target) && !EditSession.Enter(target, _snapshot, Manipulator)))
                {
                    _isModelEditMode = false;
                    _editModeNotice = "モデル編集: タイムラインまたはビューポートで「D3D11 3Dモデル / D3D11 図形」を選択してください";
                    OnPropertyChanged(nameof(IsModelEditMode));
                    MarkDirty();
                    return;
                }

                _editModeNotice = null;
                Manipulator.CancelModal();
                Manipulator.CancelDrag();
                ClearSelectedModelPart();
                EditSession.SelectMode = ToEditElementMode(_meshSelectMode);
                _isModelEditMode = true;
                RenderOptions.ShowEditOverlays = true;
            }
            else
            {
                if (!IsShadingWorkspace && !IsMaterialPanelOpen)
                    EditSession.Exit(commitChanges: true);
                RenderOptions.ShowEditOverlays = IsLayoutWorkspace;
                _editModeNotice = null;
                _isModelEditMode = false;
            }

            SyncMaterialPropertiesFromSession(rebuildSlots: true);
            SyncWatchedModifierParam();
            NotifyEditModeStateChanged();
            NotifyModifierStateChanged();
            ModifiersChanged?.Invoke();
            MarkDirty();
        }
    }

    internal MeshSelectMode CurrentMeshSelectMode
    {
        get => _meshSelectMode;
        set
        {
            if (_meshSelectMode != value)
            {
                _meshSelectMode = value;
                if (_isModelEditMode && EditSession.IsActive)
                {
                    EditSession.SelectMode = ToEditElementMode(value);
                    EditSession.Selection.SyncByMode(EditSession.Mesh, EditSession.SelectMode);
                }
                OnPropertyChanged(nameof(CurrentMeshSelectMode));
                OnPropertyChanged(nameof(IsVertexSelectMode));
                OnPropertyChanged(nameof(IsEdgeSelectMode));
                OnPropertyChanged(nameof(IsFaceSelectMode));
                MarkDirty();
            }
        }
    }

    private IVideoItem? FindEditableModelItem()
    {
        var selected = GetSelectedVideoItems();
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i] is ShapeItem si && si.ShapeParameter is ID3DModelTransformParameter)
                return selected[i];
        }
        return null;
    }

    private static EditElementMode ToEditElementMode(MeshSelectMode mode) => mode switch
    {
        MeshSelectMode.Edge => EditElementMode.Edge,
        MeshSelectMode.Face => EditElementMode.Face,
        _ => EditElementMode.Vertex,
    };

    private void NotifyEditModeStateChanged()
    {
        OnPropertyChanged(nameof(IsModelEditMode));
        OnPropertyChanged(nameof(IsMaterialPanelVisible));
        OnPropertyChanged(nameof(IsLayoutMaterialPanelVisible));
        OnPropertyChanged(nameof(HasShadingTarget));
        OnPropertyChanged(nameof(IsShadingTargetMissing));
        OnPropertyChanged(nameof(ShadingTargetName));
        OnPropertyChanged(nameof(IsTranslateMode));
        OnPropertyChanged(nameof(IsRotateMode));
        OnPropertyChanged(nameof(IsScaleMode));
        OnPropertyChanged(nameof(IsXRayEnabled));
        OnPropertyChanged(nameof(IsEditGizmoTranslate));
        OnPropertyChanged(nameof(IsEditGizmoRotate));
        OnPropertyChanged(nameof(IsEditGizmoScale));
    }

    public bool IsVertexSelectMode => CurrentMeshSelectMode == MeshSelectMode.Vertex;
    public bool IsEdgeSelectMode => CurrentMeshSelectMode == MeshSelectMode.Edge;
    public bool IsFaceSelectMode => CurrentMeshSelectMode == MeshSelectMode.Face;

    public bool IsWorldSpace => Manipulator.Space == GizmoSpace.World;
    public bool IsLocalSpace => Manipulator.Space == GizmoSpace.Local;
    public bool IsEditAll => !Manipulator.EditKeyFrameOnly;
    public bool IsEditKeyFrameOnly => Manipulator.EditKeyFrameOnly;
    public bool IsPerspective => !Camera.IsOrthographic;
    public bool IsOrthographic => Camera.IsOrthographic;

    public string SpaceLabel => Manipulator.Space == GizmoSpace.World ? "座標: ワールド (Q)" : "座標: ローカル (Q)";
    public string ProjectionLabel => Camera.IsOrthographic ? "平行投影 (5)" : "透視投影 (5)";
    public string KeyFrameModeLabel => Manipulator.EditKeyFrameOnly ? "編集: KF個別" : "編集: 全体";

    public bool ShowGrid
    {
        get => RenderOptions.ShowGrid;
        set
        {
            if (RenderOptions.ShowGrid != value)
            {
                RenderOptions.ShowGrid = value;
                OnPropertyChanged(nameof(ShowGrid));
                MarkDirty();
            }
        }
    }

    public bool ShowCameraFrustum
    {
        get => RenderOptions.ShowCameraFrustum;
        set
        {
            if (RenderOptions.ShowCameraFrustum != value)
            {
                RenderOptions.ShowCameraFrustum = value;
                OnPropertyChanged(nameof(ShowCameraFrustum));
                MarkDirty();
            }
        }
    }

    public bool ShowLights
    {
        get => RenderOptions.ShowLights;
        set
        {
            if (RenderOptions.ShowLights != value)
            {
                RenderOptions.ShowLights = value;
                OnPropertyChanged(nameof(ShowLights));
                MarkDirty();
            }
        }
    }

    private string _statusText = "タイムライン再生または変更を待機中...";
    public string StatusText
    {
        get => _statusText;
        set
        {
            if (_statusText != value)
            {
                _statusText = value;
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    private string _sceneSummaryText = "アイテム: 0";
    public string SceneSummaryText
    {
        get => _sceneSummaryText;
        set
        {
            if (_sceneSummaryText != value)
            {
                _sceneSummaryText = value;
                OnPropertyChanged(nameof(SceneSummaryText));
            }
        }
    }

    public ICommand ModeTranslateCommand { get; }
    public ICommand ModeRotateCommand { get; }
    public ICommand ModeScaleCommand { get; }
    public ICommand ToggleModelEditModeCommand { get; }
    public ICommand SelectVertexModeCommand { get; }
    public ICommand SelectEdgeModeCommand { get; }
    public ICommand SelectFaceModeCommand { get; }
    public ICommand ToggleXRayCommand { get; }
    public ICommand SetSolidShadingCommand { get; }
    public ICommand SetWireframeShadingCommand { get; }
    public ICommand ToggleWireframeCommand { get; }
    public ICommand ToggleSnapCommand { get; }
    public ICommand ToggleOutlinerCommand { get; }
    public ICommand CreatePartFromSelectionCommand { get; }
    public ICommand JoinSelectedModelsCommand { get; }
    public ICommand ToggleTransformPanelCommand { get; }
    public ICommand ResetTransformPositionCommand { get; }
    public ICommand ResetTransformRotationCommand { get; }
    public ICommand ResetTransformScaleCommand { get; }
    public ICommand EditGizmoTranslateCommand { get; }
    public ICommand EditGizmoRotateCommand { get; }
    public ICommand EditGizmoScaleCommand { get; }
    public ICommand SetEditOverlayLightweightCommand { get; }
    public ICommand SetEditOverlayLodCommand { get; }
    public ICommand SetEditOverlayAllCommand { get; }
    public ICommand ExtrudeMeshCommand { get; }
    public ICommand MakeFaceCommand { get; }
    public ICommand SelectAllMeshCommand { get; }
    public ICommand InvertSelectionMeshCommand { get; }
    public ICommand SelectLinkedMeshCommand { get; }
    public ICommand AddPrimitiveCommand { get; }
    public ICommand DeleteMeshCommand { get; }
    public ICommand ShadeSmoothCommand { get; }
    public ICommand ShadeFlatCommand { get; }
    public ICommand AutoSmoothCommand { get; }
    public ICommand ReloadSourceNormalsCommand { get; }
    public ICommand FlipNormalsCommand { get; }
    public ICommand RecalcNormalsCommand { get; }
    public ICommand ExportObjCommand { get; }
    public ICommand AddMaterialSlotCommand { get; }
    public ICommand DuplicateMaterialSlotCommand { get; }
    public ICommand RemoveMaterialSlotCommand { get; }
    public ICommand AssignMaterialCommand { get; }
    public ICommand SelectByMaterialCommand { get; }
    public ICommand ClearMaterialTextureCommand { get; }
    public ICommand ApplyMaterialPresetCommand { get; }
    public ICommand ApplyBaseColorSwatchCommand { get; }
    public ICommand ToggleSpaceCommand { get; }
    public ICommand SetWorldSpaceCommand { get; }
    public ICommand SetLocalSpaceCommand { get; }
    public ICommand ToggleProjectionCommand { get; }
    public ICommand SetPerspectiveCommand { get; }
    public ICommand SetOrthographicCommand { get; }
    public ICommand ToggleKeyFrameModeCommand { get; }
    public ICommand SetEditAllCommand { get; }
    public ICommand SetEditKeyFrameOnlyCommand { get; }
    public ICommand ViewYmmCameraCommand { get; }
    public ICommand ViewFrontCommand { get; }
    public ICommand ViewRightCommand { get; }
    public ICommand ViewTopCommand { get; }
    public ICommand FocusSelectedCommand { get; }
    public ICommand ResetCameraCommand { get; }
    public ICommand SetLayoutWorkspaceCommand { get; }
    public ICommand SetShadingWorkspaceCommand { get; }
    public ICommand SetGeometryNodesWorkspaceCommand { get; }
    public ICommand SetRigAnimWorkspaceCommand { get; }
    public ICommand UndoCommand { get; }
    public ICommand RedoCommand { get; }

    public Viewport3DViewModel()
    {
        Camera.SetPreset(ViewportCameraPreset.Perspective);
        Camera.Distance = 1400f;

        ModeTranslateCommand = new ActionCommand(_ => true, _ => SetMode(GizmoMode.Translate));
        ModeRotateCommand = new ActionCommand(_ => true, _ => SetMode(GizmoMode.Rotate));
        ModeScaleCommand = new ActionCommand(_ => true, _ => SetMode(GizmoMode.Scale));
        ToggleModelEditModeCommand = new ActionCommand(_ => true, _ => IsModelEditMode = !IsModelEditMode);
        SelectVertexModeCommand = new ActionCommand(_ => true, _ => CurrentMeshSelectMode = MeshSelectMode.Vertex);
        SelectEdgeModeCommand = new ActionCommand(_ => true, _ => CurrentMeshSelectMode = MeshSelectMode.Edge);
        SelectFaceModeCommand = new ActionCommand(_ => true, _ => CurrentMeshSelectMode = MeshSelectMode.Face);

        ToggleXRayCommand = new ActionCommand(_ => true, _ => IsXRayEnabled = !IsXRayEnabled);
        SetSolidShadingCommand = new ActionCommand(_ => true, _ => ShadingMode = ViewportShadingMode.Solid);
        SetWireframeShadingCommand = new ActionCommand(_ => true, _ => ShadingMode = ViewportShadingMode.Wireframe);
        ToggleWireframeCommand = new ActionCommand(_ => true, _ => ToggleWireframeMode());
        ToggleSnapCommand = new ActionCommand(_ => true, _ => IsSnapEnabled = !IsSnapEnabled);
        ToggleOutlinerCommand = new ActionCommand(_ => true, _ => IsOutlinerOpen = !IsOutlinerOpen);
        CreatePartFromSelectionCommand = new ActionCommand(_ => IsModelEditMode && EditSession.IsActive && EditSession.Selection.Faces.Count > 0, _ => CreatePartFromEditSelection());
        JoinSelectedModelsCommand = new ActionCommand(_ => CanJoinSelectedModels(), _ => JoinSelectedModels());
        ToggleTransformPanelCommand = new ActionCommand(_ => true, _ => IsTransformPanelOpen = !IsTransformPanelOpen);
        ResetTransformPositionCommand = new ActionCommand(_ => HasTransformTarget, _ => ResetSelectedPosition());
        ResetTransformRotationCommand = new ActionCommand(_ => HasTransformTarget, _ => ResetSelectedRotation());
        ResetTransformScaleCommand = new ActionCommand(_ => HasTransformTarget, _ => ResetSelectedScale());
        EditGizmoTranslateCommand = new ActionCommand(_ => true, _ => SetEditGizmoMode(GizmoMode.Translate));
        EditGizmoRotateCommand = new ActionCommand(_ => true, _ => SetEditGizmoMode(GizmoMode.Rotate));
        EditGizmoScaleCommand = new ActionCommand(_ => true, _ => SetEditGizmoMode(GizmoMode.Scale));
        SetEditOverlayLightweightCommand = new ActionCommand(_ => true, _ => SetEditOverlayDisplayMode(Modeling.EditOverlayDisplayMode.Lightweight));
        SetEditOverlayLodCommand = new ActionCommand(_ => true, _ => SetEditOverlayDisplayMode(Modeling.EditOverlayDisplayMode.Lod));
        SetEditOverlayAllCommand = new ActionCommand(_ => true, _ => SetEditOverlayDisplayMode(Modeling.EditOverlayDisplayMode.All));
        ExtrudeMeshCommand = new ActionCommand(_ => IsModelEditMode && EditSession.IsActive, _ =>
        {
            if (EditSession.ExtrudeAndBeginMove(new Vector2(-1f, -1f)))
            {
                SyncMaterialPropertiesFromSession(rebuildSlots: true);
                MarkDirty();
            }
        });
        MakeFaceCommand = new ActionCommand(_ => IsModelEditMode && EditSession.IsActive, _ =>
        {
            if (EditSession.MakeEdgeOrFace(Camera))
            {
                SyncMaterialPropertiesFromSession(rebuildSlots: true);
                MarkDirty();
            }
        });
        SelectAllMeshCommand = new ActionCommand(_ => IsModelEditMode && EditSession.IsActive, _ =>
        {
            EditSession.ToggleSelectAll();
            MarkDirty();
        });
        InvertSelectionMeshCommand = new ActionCommand(_ => IsModelEditMode && EditSession.IsActive, _ =>
        {
            EditSession.InvertSelection();
            MarkDirty();
        });
        SelectLinkedMeshCommand = new ActionCommand(_ => IsModelEditMode && EditSession.IsActive, _ =>
        {
            EditSession.SelectLinked();
            MarkDirty();
        });
        AddPrimitiveCommand = new ActionCommand(_ => IsModelEditMode && EditSession.IsActive, p =>
        {
            EditablePrimitiveType? primType = p switch
            {
                EditablePrimitiveType t => t,
                string s when Enum.TryParse<EditablePrimitiveType>(s, true, out var parsed) => parsed,
                _ => null
            };
            if (primType.HasValue && EditSession.AddPrimitive(primType.Value))
            {
                SyncMaterialPropertiesFromSession(rebuildSlots: true);
                MarkDirty();
            }
        });
        DeleteMeshCommand = new ActionCommand(_ => IsModelEditMode && EditSession.IsActive, p =>
        {
            MeshDeleteMode? delMode = p switch
            {
                MeshDeleteMode m => m,
                string s when Enum.TryParse<MeshDeleteMode>(s, true, out var parsed) => parsed,
                _ => null
            };
            if (delMode.HasValue && EditSession.Delete(delMode.Value))
            {
                SyncMaterialPropertiesFromSession(rebuildSlots: true);
                MarkDirty();
            }
        });
        ShadeSmoothCommand = new ActionCommand(_ => (IsModelEditMode || IsShadingWorkspace) && EditSession.IsActive, _ =>
        {
            EditSession.SetSelectionSmooth(true);
            MarkDirty();
        });
        ShadeFlatCommand = new ActionCommand(_ => (IsModelEditMode || IsShadingWorkspace) && EditSession.IsActive, _ =>
        {
            EditSession.SetSelectionSmooth(false);
            MarkDirty();
        });
        AutoSmoothCommand = new ActionCommand(_ => (IsModelEditMode || IsShadingWorkspace) && EditSession.IsActive, _ =>
        {
            EditSession.ApplyAutoSmooth(35f);
            MarkDirty();
        });
        ReloadSourceNormalsCommand = new ActionCommand(
            _ => (IsModelEditMode || IsShadingWorkspace) && EditSession.IsActive && !string.IsNullOrWhiteSpace(EditSession.TargetParameter?.FilePath),
            _ =>
            {
                if (EditSession.ReloadNormalsFromSourceFile())
                    MarkDirty();
            });
        FlipNormalsCommand = new ActionCommand(_ => IsModelEditMode && EditSession.IsActive, _ =>
        {
            EditSession.FlipSelectedNormals();
            MarkDirty();
        });
        RecalcNormalsCommand = new ActionCommand(_ => IsModelEditMode && EditSession.IsActive, _ =>
        {
            EditSession.RecalculateNormals();
            MarkDirty();
        });
        ExportObjCommand = new ActionCommand(_ => IsModelEditMode && EditSession.IsActive, _ => ExportCurrentMeshToObj());

        AddMaterialSlotCommand = new ActionCommand(_ => CanEditMaterialNow, _ =>
        {
            if (EditSession.AddMaterialSlot() >= 0)
            {
                if (IsShadingWorkspace) EditSession.EnsureActiveNodeGraph();
                SyncMaterialPropertiesFromSession(rebuildSlots: true);
                ShadingGraphChanged?.Invoke();
                MarkDirty();
            }
        });
        DuplicateMaterialSlotCommand = new ActionCommand(_ => CanEditMaterialNow, _ =>
        {
            if (EditSession.DuplicateMaterialSlot(ActiveMaterialIndex) >= 0)
            {
                if (IsShadingWorkspace) EditSession.EnsureActiveNodeGraph();
                SyncMaterialPropertiesFromSession(rebuildSlots: true);
                ShadingGraphChanged?.Invoke();
                MarkDirty();
            }
        });
        RemoveMaterialSlotCommand = new ActionCommand(_ => CanEditMaterialNow, _ =>
        {
            if (EditSession.RemoveMaterialSlot(ActiveMaterialIndex))
            {
                if (IsShadingWorkspace) EditSession.EnsureActiveNodeGraph();
                SyncMaterialPropertiesFromSession(rebuildSlots: true);
                ShadingGraphChanged?.Invoke();
                MarkDirty();
            }
        });
        AssignMaterialCommand = new ActionCommand(_ => IsModelEditMode && EditSession.IsActive, _ =>
        {
            if (EditSession.AssignMaterialToSelectedFaces(ActiveMaterialIndex))
            {
                SyncMaterialPropertiesFromSession(rebuildSlots: true);
                MarkDirty();
            }
        });
        SelectByMaterialCommand = new ActionCommand(_ => IsModelEditMode && EditSession.IsActive, _ =>
        {
            EditSession.SelectFacesByMaterial(ActiveMaterialIndex);
            MarkDirty();
        });
        ClearMaterialTextureCommand = new ActionCommand(_ => CanEditMaterialNow, _ =>
        {
            if (EditSession.ClearMaterialTexture(ActiveMaterialIndex))
            {
                SyncMaterialPropertiesFromSession(rebuildSlots: false);
                ShadingGraphChanged?.Invoke();
                MarkDirty();
            }
        });
        ApplyMaterialPresetCommand = new ActionCommand(_ => CanEditMaterialNow, p =>
        {
            if (p is string preset) ApplyActiveMaterialPreset(preset);
        });
        ApplyBaseColorSwatchCommand = new ActionCommand(_ => CanEditMaterialNow, p =>
        {
            if (p is string hex) ApplyActiveBaseColorHex(hex);
        });

        SetLayoutWorkspaceCommand = new ActionCommand(_ => true, _ => ActiveWorkspaceTab = ViewportWorkspaceTab.Layout);
        SetShadingWorkspaceCommand = new ActionCommand(_ => true, _ => ActiveWorkspaceTab = ViewportWorkspaceTab.Shading);
        SetGeometryNodesWorkspaceCommand = new ActionCommand(_ => true, _ => ActiveWorkspaceTab = ViewportWorkspaceTab.GeometryNodes);
        SetRigAnimWorkspaceCommand = new ActionCommand(_ => true, _ => ActiveWorkspaceTab = ViewportWorkspaceTab.RigAnim);
        BonePoseController.PosePreviewChanged += () => MarkDirty();
        BonePoseController.SelectionChanged += () => { BonePoseChanged?.Invoke(); MarkDirty(); };
        BonePoseController.PoseCommitted += OnBonePoseCommitted;
        RigEditController.StateChanged += () => { RigDataChanged?.Invoke(); MarkDirty(); };
        RigEditController.BoneRestCommitted += (name, head, tail) => SetBoneRestPositionsByName(name, head, tail, recordUndo: true);
        RigEditController.WeightsCommitted += CommitPaintedWeights;
        UndoCommand = new ActionCommand(_ => true, _ => TryUndo());
        RedoCommand = new ActionCommand(_ => true, _ => TryRedo());

        ToggleSpaceCommand = new ActionCommand(_ => true, _ => ToggleSpace());
        SetWorldSpaceCommand = new ActionCommand(_ => true, _ => SetSpace(GizmoSpace.World));
        SetLocalSpaceCommand = new ActionCommand(_ => true, _ => SetSpace(GizmoSpace.Local));

        ToggleProjectionCommand = new ActionCommand(_ => true, _ => ToggleProjection());
        SetPerspectiveCommand = new ActionCommand(_ => true, _ => SetProjection(false));
        SetOrthographicCommand = new ActionCommand(_ => true, _ => SetProjection(true));

        ToggleKeyFrameModeCommand = new ActionCommand(_ => true, _ => ToggleKeyFrameMode());
        SetEditAllCommand = new ActionCommand(_ => true, _ => SetEditKeyFrameOnly(false));
        SetEditKeyFrameOnlyCommand = new ActionCommand(_ => true, _ => SetEditKeyFrameOnly(true));

        ViewYmmCameraCommand = new ActionCommand(_ => true, _ => MatchYmmCamera());
        ViewFrontCommand = new ActionCommand(_ => true, _ => ApplyPreset(ViewportCameraPreset.Front));
        ViewRightCommand = new ActionCommand(_ => true, _ => ApplyPreset(ViewportCameraPreset.Right));
        ViewTopCommand = new ActionCommand(_ => true, _ => ApplyPreset(ViewportCameraPreset.Top));
        FocusSelectedCommand = new ActionCommand(_ => true, _ => FocusSelected());
        ResetCameraCommand = new ActionCommand(_ => true, _ =>
        {
            Camera.SetPreset(ViewportCameraPreset.Perspective);
            Camera.Target = Vector3.Zero;
            Camera.Distance = 1400f;
            OnPropertyChanged(nameof(ProjectionLabel));
            OnPropertyChanged(nameof(IsPerspective));
            OnPropertyChanged(nameof(IsOrthographic));
            MarkDirty();
        });

        EditSession.SourceModelReloaded += OnEditSessionSourceModelReloaded;
        Viewport3DBridge.FrameUpdated += OnBridgeFrameUpdated;
        CameraPath.D3DCameraPathViewportBridge.StateChanged += OnCameraPathBridgeChanged;
        CameraPath.D3DCameraPathViewportBridge.FocusPathRequested += OnCameraPathFocusRequested;
        CameraPath.D3DCameraPathViewportBridge.FocusKeyframeRequested += OnCameraPathFocusKeyframeRequested;
        CameraPath.D3DCameraPathViewportBridge.AddCurrentViewportCameraRequested += OnCameraPathAddCurrentViewRequested;
        D3DEffect.MeshDeform.D3DMeshDeformViewportBridge.SelectionChanged += OnMeshDeformBridgeChanged;
        Model3D.ViewportBezierCurveBridge.SelectionChangedFromEditor += OnBezierCurveEditorSelectionChanged;
    }

    private void SetWorkspaceTab(ViewportWorkspaceTab tab)
    {
        if (_activeWorkspaceTab == tab) return;
        _activeWorkspaceTab = tab;

        if (tab != ViewportWorkspaceTab.RigAnim && EditSession.IsActive && EditSession.IsShapeKeyEditMode)
        {
            CancelShapeKeyVertexEdit();
        }

        if (tab == ViewportWorkspaceTab.Shading)
        {
            Manipulator.CancelModal();
            Manipulator.CancelDrag();
            EnsureShadingSessionActive();
            RenderOptions.ShowEditOverlays = false;
        }
        else if (tab == ViewportWorkspaceTab.RigAnim)
        {
            RenderOptions.ShowEditOverlays = EditSession.IsActive && EditSession.IsShapeKeyEditMode;
            ShapeKeysChanged?.Invoke();
        }
        else
        {
            if (!_isModelEditMode && !IsMaterialPanelOpen && EditSession.IsActive)
            {
                EditSession.Exit(commitChanges: true);
            }
            else if (EditSession.IsActive && EditSession.IsInteractiveMaterialPreview)
            {
                EditSession.FlushInteractiveMaterialPreview();
            }
            RenderOptions.ShowEditOverlays = true;
        }

        OnPropertyChanged(nameof(ActiveWorkspaceTab));
        OnPropertyChanged(nameof(IsLayoutWorkspace));
        OnPropertyChanged(nameof(IsShadingWorkspace));
        OnPropertyChanged(nameof(IsGeometryNodesWorkspace));
        OnPropertyChanged(nameof(IsRigAnimWorkspace));
        OnPropertyChanged(nameof(IsLeftToolRailVisible));
        OnPropertyChanged(nameof(IsBottomNodeEditorVisible));
        OnPropertyChanged(nameof(IsMaterialPanelVisible));
        OnPropertyChanged(nameof(IsLayoutMaterialPanelVisible));
        OnPropertyChanged(nameof(IsLayoutModifierPanelVisible));
        OnPropertyChanged(nameof(IsLayoutTransformPanelVisible));
        OnPropertyChanged(nameof(HasShadingTarget));
        OnPropertyChanged(nameof(IsShadingTargetMissing));
        OnPropertyChanged(nameof(ShadingTargetName));
        SyncMaterialPropertiesFromSession(rebuildSlots: true);
        SyncWatchedModifierParam();
        NotifyModifierStateChanged();
        ModifiersChanged?.Invoke();
        ShadingGraphChanged?.Invoke();
        GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
        ShapeKeysChanged?.Invoke();
        BonePoseChanged?.Invoke();
        MarkDirty();
    }

    internal int GetActiveItemFrameForRig()
    {
        var item = FindEditableModelItem();
        if (item != null && _timeline != null)
            return Math.Max(0, _timeline.CurrentFrame - item.Frame);
        return _timeline?.CurrentFrame ?? 0;
    }

    internal Model3D.Rigging.BoneLocalTransform GetCurrentBoneLocalPoseOrIdentity(string boneName)
    {
        TryGetCurrentBoneLocalPose(boneName, out var pose);
        return pose;
    }

    internal bool TryGetCurrentBoneLocalPose(string boneName, out Model3D.Rigging.BoneLocalTransform pose)
    {
        pose = Model3D.Rigging.BoneLocalTransform.Identity;
        if (string.IsNullOrEmpty(boneName)) return false;

        if (BonePoseController.LiveOverrides.TryGetValue(boneName, out var live))
        {
            pose = live;
            return true;
        }

        var mp = FindActiveModelParameterForRig();
        if (mp != null)
        {
            var item = FindEditableModelItem();
            int curFrame = GetActiveItemFrameForRig();
            long itemLen = item?.Length ?? 60;
            int fps = _timeline?.VideoInfo.FPS ?? 60;

            var uiTrack = mp.BoneTracks.FirstOrDefault(b => string.Equals(b.BoneName, boneName, StringComparison.Ordinal));
            if (uiTrack != null)
            {
                pose = uiTrack.EvaluateLocalTransform(curFrame, itemLen, fps);
                return true;
            }

            var tl = mp.GetParsedBonePoseTimeline();
            var dict = new Dictionary<string, Model3D.Rigging.BoneLocalTransform>(StringComparer.Ordinal);
            tl.Evaluate(curFrame, dict);
            if (dict.TryGetValue(boneName, out var tlPose))
            {
                pose = tlPose;
                return true;
            }
        }
        return false;
    }

    internal bool TryGetCurrentBoneEulerAndPos(string boneName, out Vector3 eulerDeg, out Vector3 pos, out bool isFromShapeUi)
    {
        eulerDeg = Vector3.Zero;
        pos = Vector3.Zero;
        isFromShapeUi = false;
        if (string.IsNullOrEmpty(boneName)) return false;

        var mp = FindActiveModelParameterForRig();
        var uiTrack = mp?.BoneTracks.FirstOrDefault(b => string.Equals(b.BoneName, boneName, StringComparison.Ordinal));
        isFromShapeUi = uiTrack != null;

        if (BonePoseController.LiveOverrides.TryGetValue(boneName, out var live))
        {
            if (live.HasPosition) pos = live.PositionDelta;
            if (live.HasRotation) eulerDeg = Model3D.Rigging.BoneTrackEntry.QuatToEulerDeg(live.RotationDelta);
            return true;
        }

        if (uiTrack != null)
        {
            var item = FindEditableModelItem();
            int curFrame = GetActiveItemFrameForRig();
            long itemLen = item?.Length ?? 60;
            int fps = _timeline?.VideoInfo.FPS ?? 60;
            eulerDeg = new Vector3(
                (float)uiTrack.RotX.GetValue(curFrame, itemLen, fps),
                (float)uiTrack.RotY.GetValue(curFrame, itemLen, fps),
                (float)uiTrack.RotZ.GetValue(curFrame, itemLen, fps));
            pos = new Vector3(
                (float)uiTrack.PosX.GetValue(curFrame, itemLen, fps),
                (float)uiTrack.PosY.GetValue(curFrame, itemLen, fps),
                (float)uiTrack.PosZ.GetValue(curFrame, itemLen, fps));
            if (UseBlenderAxis)
            {
                pos = BlenderAxisMath.BlenderToModelLocal(pos);
                eulerDeg = new Vector3(eulerDeg.X, eulerDeg.Z, -eulerDeg.Y);
            }
            return true;
        }

        if (mp != null)
        {
            var tl = mp.GetParsedBonePoseTimeline();
            var dict = new Dictionary<string, Model3D.Rigging.BoneLocalTransform>(StringComparer.Ordinal);
            tl.Evaluate(GetActiveItemFrameForRig(), dict);
            if (dict.TryGetValue(boneName, out var tlPose))
            {
                if (tlPose.HasPosition) pos = tlPose.PositionDelta;
                if (tlPose.HasRotation) eulerDeg = Model3D.Rigging.BoneTrackEntry.QuatToEulerDeg(tlPose.RotationDelta);
                return true;
            }
        }
        return false;
    }

    internal void PreviewBonePoseDirect(string boneName, Vector3 posDelta, Quaternion rotDelta)
    {
        if (string.IsNullOrEmpty(boneName)) return;
        BonePoseController.SetPreviewOverride(boneName, Model3D.Rigging.BoneLocalTransform.FromPose(posDelta, rotDelta));
        MarkDirty();
    }

    private void WriteBoneTrackEntryValues(Model3D.Rigging.BoneTrackEntry track, Vector3 posDelta, Vector3 eulerDeg)
    {
        if (UseBlenderAxis)
        {
            posDelta = BlenderAxisMath.ModelLocalToBlender(posDelta);
            eulerDeg = new Vector3(eulerDeg.X, -eulerDeg.Z, eulerDeg.Y);
        }
        var item = FindEditableModelItem();
        long itemFrame = GetActiveItemFrameForRig();
        SetBoneAnimValue(item, track.RotX, itemFrame, eulerDeg.X);
        SetBoneAnimValue(item, track.RotY, itemFrame, eulerDeg.Y);
        SetBoneAnimValue(item, track.RotZ, itemFrame, eulerDeg.Z);
        SetBoneAnimValue(item, track.PosX, itemFrame, posDelta.X);
        SetBoneAnimValue(item, track.PosY, itemFrame, posDelta.Y);
        SetBoneAnimValue(item, track.PosZ, itemFrame, posDelta.Z);
    }

    private static void SetBoneAnimValue(IVideoItem? item, Animation anim, long itemFrame, double newValue)
    {
        double clamped = Math.Clamp(newValue, anim.MinValue, anim.MaxValue);
        if (item == null || anim.Values.Count <= 1 || anim.AnimationType == AnimationType.なし || !anim.AnimationType.IsKeyFrameSupported())
        {
            anim.Values[0].Value = clamped;
            return;
        }

        int slot = FindNearestRigKeyFrameSlot(item, itemFrame, anim.Values.Count);
        anim.Values[slot].Value = clamped;
    }

    private static int FindNearestRigKeyFrameSlot(IVideoItem item, long itemFrame, int valueCount)
    {
        var kfs = item.KeyFrames;
        if (kfs == null || kfs.Frames.Count == 0 || valueCount <= 1)
            return 0;

        int bestIdx = 0;
        long bestDist = Math.Abs(itemFrame);
        for (int i = 0; i < kfs.Frames.Count && (i + 1) < valueCount; i++)
        {
            long d = Math.Abs(itemFrame - kfs.Frames[i]);
            if (d < bestDist)
            {
                bestDist = d;
                bestIdx = i + 1;
            }
        }
        int endIdx = Math.Min(kfs.Frames.Count + 1, valueCount - 1);
        long endDist = Math.Abs(itemFrame - Math.Max(0, item.Length - 1));
        if (endDist < bestDist)
            bestIdx = endIdx;
        return Math.Clamp(bestIdx, 0, valueCount - 1);
    }

    internal void CommitBonePoseFromInspector(string boneName, Vector3 posDelta, Quaternion rotDelta, Vector3 eulerDeg)
    {
        var mp = FindActiveModelParameterForRig();
        if (mp == null || string.IsNullOrEmpty(boneName)) return;

        var uiTrack = mp.BoneTracks.FirstOrDefault(b => string.Equals(b.BoneName, boneName, StringComparison.Ordinal));
        _mutatingRigData = true;
        try
        {
            if (uiTrack != null)
            {
                WriteBoneTrackEntryValues(uiTrack, posDelta, eulerDeg);
            }
            else
            {
                var tl = mp.CloneBonePoseTimeline();
                if (BonePoseController.AutoKeyEnabled)
                    tl.SetKeyframe(GetActiveItemFrameForRig(), boneName, posDelta, rotDelta);
                else
                    tl.SetBoneBasePose(boneName, posDelta, rotDelta);
                mp.BonePoseTimelineData = tl.Serialize();
            }
        }
        finally
        {
            _mutatingRigData = false;
        }

        BonePoseController.ClearPreviewOverride(boneName);
        _undoRedoManager?.Record();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        MarkDirty();
    }

    private void OnBonePoseCommitted(string boneName, Model3D.Rigging.BoneLocalTransform finalPose)
    {
        var mp = FindActiveModelParameterForRig() as D3DModelShapeParameter;
        if (mp == null || string.IsNullOrEmpty(boneName)) return;

        var pos = finalPose.HasPosition ? finalPose.PositionDelta : Vector3.Zero;
        var rot = finalPose.HasRotation ? finalPose.RotationDelta : Quaternion.Identity;
        var uiTrack = mp.BoneTracks.FirstOrDefault(b => string.Equals(b.BoneName, boneName, StringComparison.Ordinal));

        _mutatingRigData = true;
        try
        {
            if (uiTrack != null)
            {
                var euler = Model3D.Rigging.BoneTrackEntry.QuatToEulerDeg(rot);
                WriteBoneTrackEntryValues(uiTrack, pos, euler);
            }
            else
            {
                var tl = mp.CloneBonePoseTimeline();
                if (BonePoseController.AutoKeyEnabled)
                    tl.SetKeyframe(GetActiveItemFrameForRig(), boneName, pos, rot);
                else
                    tl.SetBoneBasePose(boneName, pos, rot);
                mp.BonePoseTimelineData = tl.Serialize();
            }
        }
        finally
        {
            _mutatingRigData = false;
        }

        BonePoseController.ClearPreviewOverride(boneName);
        _undoRedoManager?.Record();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        BonePoseChanged?.Invoke();
        UpdateSelectionStatus();
        MarkDirty();
    }

    internal void CommitBonePoseDirect(string boneName, Vector3 posDelta, Quaternion rotDelta, bool forceKeyframe = false)
    {
        var mp = FindActiveModelParameterForRig();
        if (mp == null || string.IsNullOrEmpty(boneName)) return;

        var uiTrack = mp.BoneTracks.FirstOrDefault(b => string.Equals(b.BoneName, boneName, StringComparison.Ordinal));
        _mutatingRigData = true;
        try
        {
            if (uiTrack != null && !forceKeyframe)
            {
                WriteBoneTrackEntryValues(uiTrack, posDelta, Model3D.Rigging.BoneTrackEntry.QuatToEulerDeg(rotDelta));
            }
            else
            {
                var tl = mp.CloneBonePoseTimeline();
                if (forceKeyframe || BonePoseController.AutoKeyEnabled)
                    tl.SetKeyframe(GetActiveItemFrameForRig(), boneName, posDelta, rotDelta);
                else
                    tl.SetBoneBasePose(boneName, posDelta, rotDelta);
                mp.BonePoseTimelineData = tl.Serialize();
            }
        }
        finally
        {
            _mutatingRigData = false;
        }

        BonePoseController.ClearPreviewOverride(boneName);
        _undoRedoManager?.Record();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        BonePoseChanged?.Invoke();
        MarkDirty();
    }

    internal void RemoveBoneKeyframeAtCurrentFrame(string boneName)
    {
        var mp = FindActiveModelParameterForRig();
        if (mp == null || string.IsNullOrEmpty(boneName)) return;

        var tl = mp.CloneBonePoseTimeline();
        if (tl.RemoveKeyframe(GetActiveItemFrameForRig(), boneName))
        {
            _mutatingRigData = true;
            try
            {
                mp.BonePoseTimelineData = tl.Serialize();
            }
            finally
            {
                _mutatingRigData = false;
            }
            BonePoseController.ClearPreviewOverride(boneName);
            _undoRedoManager?.Record();
            DepthSortVideoPlayerPatch.SetTimelineChanged();
            BonePoseChanged?.Invoke();
            MarkDirty();
        }
    }

    internal void ResetBonePose(string boneName)
    {
        var mp = FindActiveModelParameterForRig();
        if (mp == null || string.IsNullOrEmpty(boneName)) return;

        _mutatingRigData = true;
        try
        {
            var tl = mp.CloneBonePoseTimeline();
            tl.ClearBone(boneName);
            mp.BonePoseTimelineData = tl.Serialize();
            var uiTrack = mp.BoneTracks.FirstOrDefault(b => string.Equals(b.BoneName, boneName, StringComparison.Ordinal));
            if (uiTrack != null)
                WriteBoneTrackEntryValues(uiTrack, Vector3.Zero, Vector3.Zero);
        }
        finally
        {
            _mutatingRigData = false;
        }

        BonePoseController.ClearPreviewOverride(boneName);
        _undoRedoManager?.Record();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        BonePoseChanged?.Invoke();
        MarkDirty();
    }

    internal void ResetBoneRotationOnly(string boneName)
    {
        if (string.IsNullOrEmpty(boneName)) return;
        var cur = GetCurrentBoneLocalPoseOrIdentity(boneName);
        var pos = cur.HasPosition ? cur.PositionDelta : Vector3.Zero;
        CommitBonePoseDirect(boneName, pos, Quaternion.Identity, forceKeyframe: false);
    }

    internal void ResetBonePositionOnly(string boneName)
    {
        if (string.IsNullOrEmpty(boneName)) return;
        var cur = GetCurrentBoneLocalPoseOrIdentity(boneName);
        var rot = cur.HasRotation ? cur.RotationDelta : Quaternion.Identity;
        CommitBonePoseDirect(boneName, Vector3.Zero, rot, forceKeyframe: false);
    }

    internal void ResetAllBonePoses()
    {
        var mp = FindActiveModelParameterForRig();
        if (mp == null) return;

        _mutatingRigData = true;
        try
        {
            mp.BonePoseTimelineData = string.Empty;
            foreach (var tr in mp.BoneTracks)
                WriteBoneTrackEntryValues(tr, Vector3.Zero, Vector3.Zero);
        }
        finally
        {
            _mutatingRigData = false;
        }

        BonePoseController.ClearAllPreviewOverrides();
        _undoRedoManager?.Record();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        BonePoseChanged?.Invoke();
        MarkDirty();
    }

    internal void StepBoneKeyframe(int direction)
    {
        var mp = FindActiveModelParameterForRig();
        var item = FindEditableModelItem();
        if (mp == null || item == null || _timeline == null) return;

        var tl = mp.GetParsedBonePoseTimeline();
        int cur = GetActiveItemFrameForRig();
        int target = tl.FindNearestKeyframe(cur, direction, BonePoseController.SelectedBoneName);
        if (target != cur)
        {
            _timeline.CurrentFrame = item.Frame + target;
            BonePoseController.ClearAllPreviewOverrides();
            BonePoseChanged?.Invoke();
            MarkDirty();
        }
    }

    internal int ActiveTimelineFps => _timeline?.VideoInfo.FPS ?? 60;

    internal void ApplyVideoPoseTimeline(Model3D.Rigging.BonePoseTimeline newTimeline, bool mergeWithExisting)
    {
        var mp = FindActiveModelParameterForRig();
        if (mp == null || newTimeline == null) return;

        _mutatingRigData = true;
        try
        {
            BonePoseController.ClearAllPreviewOverrides();

            Model3D.Rigging.BonePoseTimeline target;
            if (mergeWithExisting)
            {
                target = mp.CloneBonePoseTimeline();
                for (int i = 0; i < newTimeline.Keyframes.Count; i++)
                {
                    var kf = newTimeline.Keyframes[i];
                    foreach (var kv in kf.Bones)
                        target.SetKeyframe(kf.Frame, kv.Key, kv.Value.Pos, kv.Value.Rot);
                }
            }
            else
            {
                target = newTimeline;
            }

            mp.BonePoseTimelineData = target.HasAnyPose ? target.Serialize() : string.Empty;
            if (mp.RigPoseWeight.Values.Count > 0 && mp.RigPoseWeight.Values[0].Value <= 0.1)
                mp.RigPoseWeight.Values[0].Value = 100.0;
        }
        finally
        {
            _mutatingRigData = false;
        }

        _undoRedoManager?.Record();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        BonePoseChanged?.Invoke();
        MarkDirty();
    }

    internal void SetVmdFilePath(string path)
    {
        var mp = FindActiveModelParameterForRig() as D3DModelShapeParameter;
        if (mp == null) return;
        _mutatingRigData = true;
        try
        {
            mp.VmdFilePath = path ?? string.Empty;
        }
        finally
        {
            _mutatingRigData = false;
        }
        _undoRedoManager?.Record();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        BonePoseChanged?.Invoke();
        MarkDirty();
    }

    internal void SetPhase17QuickOption(bool? enableSpring, bool? enableBlink, bool? enableLipSync)
    {
        var mp = FindActiveModelParameterForRig() as D3DModelShapeParameter;
        if (mp == null) return;
        _mutatingRigData = true;
        try
        {
            if (enableSpring.HasValue) mp.EnableSpringBone = enableSpring.Value;
            if (enableBlink.HasValue) mp.EnableAutoBlink = enableBlink.Value;
            if (enableLipSync.HasValue)
                mp.LipSyncMode = enableLipSync.Value
                    ? Model3D.Rigging.AutoLipSyncMode.AutoVoiceAndAudio
                    : Model3D.Rigging.AutoLipSyncMode.Off;
        }
        finally
        {
            _mutatingRigData = false;
        }
        _undoRedoManager?.Record();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        BonePoseChanged?.Invoke();
        MarkDirty();
    }

    internal void AddBoneToModelUi(string boneName)
    {
        var mp = FindActiveModelParameterForRig();
        if (mp == null || string.IsNullOrWhiteSpace(boneName)) return;
        if (mp.BoneTracks.Any(b => string.Equals(b.BoneName, boneName, StringComparison.Ordinal)))
            return;

        Vector3 initPos = Vector3.Zero;
        Vector3 initRotDeg = Vector3.Zero;
        if (TryGetCurrentBoneLocalPose(boneName, out var curPose))
        {
            if (curPose.HasPosition) initPos = curPose.PositionDelta;
            if (curPose.HasRotation) initRotDeg = Model3D.Rigging.BoneTrackEntry.QuatToEulerDeg(curPose.RotationDelta);
        }
        if (UseBlenderAxis)
        {
            initPos = BlenderAxisMath.ModelLocalToBlender(initPos);
            initRotDeg = new Vector3(initRotDeg.X, -initRotDeg.Z, initRotDeg.Y);
        }

        _mutatingRigData = true;
        try
        {
            // Remove duplicate entry from BonePoseTimelineData so the pose does not double-apply
            var tl = mp.CloneBonePoseTimeline();
            tl.ClearBone(boneName);
            mp.BonePoseTimelineData = tl.Serialize();
            BonePoseController.ClearPreviewOverride(boneName);

            var entry = new Model3D.Rigging.BoneTrackEntry(boneName, initPos, initRotDeg);
            mp.BoneTracks = mp.BoneTracks.Add(entry);
        }
        finally
        {
            _mutatingRigData = false;
        }

        _undoRedoManager?.Record();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        BonePoseChanged?.Invoke();
        MarkDirty();
    }

    // ======== Phase 15: Custom Rig Editing, Auto-Weighting, & 2-Bone IK ========

    internal Model3D.Rigging.SkeletonData? GetEffectiveSkeletonForActiveModel()
    {
        var mp = FindActiveModelParameterForRig();
        if (mp == null) return null;
        var baseSkel = ModelGpuCache.GetSkeleton(mp.FilePath);
        return mp.ResolveEffectiveSkeleton(baseSkel, RigEditController.LastModelVertices, RigEditController.LastModelIndices)
            ?? RigEditController.LastEffectiveSkeleton
            ?? baseSkel;
    }

    private void CommitCustomRigStore(ID3DModelTransformParameter mp, Model3D.Rigging.CustomRigStore store, bool recordUndo = true)
    {
        _mutatingRigData = true;
        try
        {
            mp.CustomRigData = store.IsEmpty ? string.Empty : store.Serialize();
        }
        finally
        {
            _mutatingRigData = false;
        }
        if (recordUndo)
            _undoRedoManager?.Record();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        RigDataChanged?.Invoke();
        BonePoseChanged?.Invoke();
        MarkDirty();
    }

    private Model3D.Rigging.CustomRigStore GetOrForkEditableRigStore(ID3DModelTransformParameter mp)
    {
        var store = mp.GetParsedCustomRigStore().Clone();
        if (!store.HasCustomSkeleton)
        {
            var baseSkel = ModelGpuCache.GetSkeleton(mp.FilePath) ?? RigEditController.LastEffectiveSkeleton;
            if (baseSkel != null && baseSkel.Bones.Length > 0)
            {
                var forked = Model3D.Rigging.CustomRigStore.ForkFromBaseSkeleton(baseSkel, store.TwoBoneIks);
                if (store.HasCustomWeights && store.Weights != null)
                {
                    forked.HasCustomWeights = true;
                    forked.Weights = store.Weights;
                }
                return forked;
            }
        }
        return store;
    }

    private void GetActiveModelBounds(out Vector3 bMin, out Vector3 bMax)
    {
        var verts = RigEditController.LastModelVertices;
        if (verts != null && verts.Length > 0)
        {
            bMin = new Vector3(float.MaxValue);
            bMax = new Vector3(float.MinValue);
            for (int i = 0; i < verts.Length; i++)
            {
                bMin = Vector3.Min(bMin, verts[i].Position);
                bMax = Vector3.Max(bMax, verts[i].Position);
            }
            return;
        }
        bMin = new Vector3(-0.5f, 0f, -0.3f);
        bMax = new Vector3(0.5f, 1.8f, 0.3f);
    }

    internal void GenerateHumanoidPresetRig()
    {
        var mp = FindActiveModelParameterForRig();
        if (mp == null) return;
        GetActiveModelBounds(out var bMin, out var bMax);
        var store = Model3D.Rigging.CustomRigStore.CreateHumanoidPreset(bMin, bMax);

        var verts = RigEditController.LastModelVertices;
        var indices = RigEditController.LastModelIndices;
        if (verts != null && verts.Length > 0)
        {
            var tempSkel = store.ResolveEffectiveSkeleton(null, null, null);
            if (tempSkel != null)
            {
                store.Weights = Model3D.Rigging.AutoWeightCalculator.ComputeAutomaticWeights(verts, indices, tempSkel);
                store.HasCustomWeights = true;
            }
        }
        RigEditController.SelectedBoneName = "Hips";
        CommitCustomRigStore(mp, store);
    }

    internal void ForkBaseSkeletonForEditing()
    {
        var mp = FindActiveModelParameterForRig();
        if (mp == null) return;
        var store = GetOrForkEditableRigStore(mp);
        if (!store.HasCustomSkeleton)
        {
            GetActiveModelBounds(out var bMin, out var bMax);
            Vector3 c = 0.5f * (bMin + bMax);
            store.AddBone("Root", null, new Vector3(c.X, bMin.Y, c.Z), c);
        }
        if (string.IsNullOrEmpty(RigEditController.SelectedBoneName) && store.Bones.Count > 0)
            RigEditController.SelectedBoneName = store.Bones[0].Name;
        CommitCustomRigStore(mp, store);
    }

    internal void ResetCustomRigData()
    {
        var mp = FindActiveModelParameterForRig();
        if (mp == null) return;
        RigEditController.SelectedBoneName = null;
        RigEditController.SelectedIkName = null;
        CommitCustomRigStore(mp, new Model3D.Rigging.CustomRigStore());
    }

    internal void AddCustomBone(string? parentName = null)
    {
        var mp = FindActiveModelParameterForRig();
        if (mp == null) return;
        var store = GetOrForkEditableRigStore(mp);
        GetActiveModelBounds(out var bMin, out var bMax);
        Vector3 head = 0.5f * (bMin + bMax);
        float len = MathF.Max(0.15f, (bMax.Y - bMin.Y) * 0.15f);
        if (!string.IsNullOrEmpty(parentName))
        {
            int pIdx = store.FindBoneIndex(parentName);
            if (pIdx >= 0) head = store.Bones[pIdx].TailPos;
        }
        string added = store.AddBone("Bone", parentName, head, head + Vector3.UnitY * len);
        RigEditController.SelectedBoneName = added;
        CommitCustomRigStore(mp, store);
    }

    internal void ExtrudeSelectedCustomBone()
    {
        var mp = FindActiveModelParameterForRig();
        string? sel = RigEditController.SelectedBoneName;
        if (mp == null || string.IsNullOrEmpty(sel)) return;
        var store = GetOrForkEditableRigStore(mp);
        string? child = store.ExtrudeBone(sel);
        if (child != null)
        {
            RigEditController.SelectedBoneName = child;
            CommitCustomRigStore(mp, store);
        }
    }

    internal void DeleteSelectedCustomBone()
    {
        var mp = FindActiveModelParameterForRig();
        string? sel = RigEditController.SelectedBoneName;
        if (mp == null || string.IsNullOrEmpty(sel)) return;
        var store = GetOrForkEditableRigStore(mp);
        if (store.DeleteBone(sel))
        {
            RigEditController.SelectedBoneName = store.Bones.Count > 0 ? store.Bones[0].Name : null;
            CommitCustomRigStore(mp, store);
        }
    }

    internal void RenameSelectedCustomBone(string newName)
    {
        var mp = FindActiveModelParameterForRig();
        string? sel = RigEditController.SelectedBoneName;
        if (mp == null || string.IsNullOrEmpty(sel) || string.IsNullOrWhiteSpace(newName)) return;
        var store = GetOrForkEditableRigStore(mp);
        if (store.RenameBone(sel, newName))
        {
            RigEditController.SelectedBoneName = newName.Trim();
            CommitCustomRigStore(mp, store);
        }
    }

    internal void ReparentSelectedCustomBone(string? newParentName)
    {
        var mp = FindActiveModelParameterForRig();
        string? sel = RigEditController.SelectedBoneName;
        if (mp == null || string.IsNullOrEmpty(sel)) return;
        var store = GetOrForkEditableRigStore(mp);
        if (store.ReparentBone(sel, newParentName))
            CommitCustomRigStore(mp, store);
    }

    internal void SetBoneRestPositionsByName(string boneName, Vector3 head, Vector3 tail, bool recordUndo)
    {
        var mp = FindActiveModelParameterForRig();
        if (mp == null || string.IsNullOrEmpty(boneName)) return;
        var store = GetOrForkEditableRigStore(mp);
        if (store.SetBoneRestPositions(boneName, head, tail))
            CommitCustomRigStore(mp, store, recordUndo);
    }

    internal void ComputeAutomaticWeightsForActiveModel(float falloffPower = 4.0f, int smoothIterations = 5)
    {
        var mp = FindActiveModelParameterForRig();
        var verts = RigEditController.LastModelVertices;
        var indices = RigEditController.LastModelIndices;
        if (mp == null || verts == null || verts.Length == 0) return;
        var effSkel = GetEffectiveSkeletonForActiveModel();
        if (effSkel == null || effSkel.Bones.Length == 0) return;

        var store = mp.GetParsedCustomRigStore().Clone();
        store.Weights = Model3D.Rigging.AutoWeightCalculator.ComputeAutomaticWeights(verts, indices, effSkel, falloffPower, smoothIterations);
        store.HasCustomWeights = true;
        CommitCustomRigStore(mp, store);
    }

    internal void ClearSelectedBoneWeights()
    {
        var mp = FindActiveModelParameterForRig();
        string? sel = RigEditController.SelectedBoneName;
        var verts = RigEditController.LastModelVertices;
        if (mp == null || string.IsNullOrEmpty(sel) || verts == null || verts.Length == 0) return;
        var effSkel = GetEffectiveSkeletonForActiveModel();
        if (effSkel == null) return;
        int boneIdx = effSkel.FindBoneIndex(sel);
        if (boneIdx < 0) return;

        var weights = new Model3D.Rigging.VertexSkinData[verts.Length];
        if (effSkel.VertexWeights != null && effSkel.VertexWeights.Length == verts.Length)
            Array.Copy(effSkel.VertexWeights, weights, verts.Length);

        uint b = (uint)boneIdx;
        for (int i = 0; i < weights.Length; i++)
        {
            var s = weights[i];
            Model3D.Rigging.VertexSkinData ns = default;
            if (s.Weight0 > 0f && s.Bone0 != b) ns.AddWeight((int)s.Bone0, s.Weight0);
            if (s.Weight1 > 0f && s.Bone1 != b) ns.AddWeight((int)s.Bone1, s.Weight1);
            if (s.Weight2 > 0f && s.Bone2 != b) ns.AddWeight((int)s.Bone2, s.Weight2);
            if (s.Weight3 > 0f && s.Bone3 != b) ns.AddWeight((int)s.Bone3, s.Weight3);
            ns.Normalize();
            weights[i] = ns;
        }

        var store = mp.GetParsedCustomRigStore().Clone();
        store.Weights = weights;
        store.HasCustomWeights = true;
        CommitCustomRigStore(mp, store);
    }

    internal void CommitPaintedWeights(Model3D.Rigging.VertexSkinData[] weights)
    {
        var mp = FindActiveModelParameterForRig();
        if (mp == null || weights == null || weights.Length == 0) return;
        var store = mp.GetParsedCustomRigStore().Clone();
        store.Weights = weights;
        store.HasCustomWeights = true;
        CommitCustomRigStore(mp, store, recordUndo: true);
    }

    internal void AutoSetupHumanoidTwoBoneIks()
    {
        var mp = FindActiveModelParameterForRig();
        if (mp == null) return;
        var effSkel = GetEffectiveSkeletonForActiveModel();
        if (effSkel == null) return;
        var generated = Model3D.Rigging.TwoBoneIkSolver.AutoGenerateHumanoidIks(effSkel);
        if (generated.Count == 0) return;

        var store = mp.GetParsedCustomRigStore().Clone();
        foreach (var g in generated)
        {
            int idx = store.TwoBoneIks.FindIndex(x => string.Equals(x.Name, g.Name, StringComparison.Ordinal));
            if (idx >= 0) store.TwoBoneIks[idx] = g;
            else store.TwoBoneIks.Add(g);
        }
        RigEditController.SelectedIkName = generated[0].Name;
        CommitCustomRigStore(mp, store);
    }

    internal void AddTwoBoneIkFromSelectedBone()
    {
        var mp = FindActiveModelParameterForRig();
        string? sel = RigEditController.SelectedBoneName;
        if (mp == null || string.IsNullOrEmpty(sel)) return;
        var effSkel = GetEffectiveSkeletonForActiveModel();
        if (effSkel == null) return;
        var created = Model3D.Rigging.TwoBoneIkSolver.CreateFromTipBone(effSkel, sel);
        if (created == null) return;

        var store = mp.GetParsedCustomRigStore().Clone();
        string baseName = created.Name;
        int n = 1;
        while (store.TwoBoneIks.Any(x => string.Equals(x.Name, created.Name, StringComparison.Ordinal)))
            created.Name = $"{baseName}_{n++}";
        store.TwoBoneIks.Add(created);
        RigEditController.SelectedIkName = created.Name;
        CommitCustomRigStore(mp, store);
    }

    internal void RemoveTwoBoneIk(string ikName)
    {
        var mp = FindActiveModelParameterForRig();
        if (mp == null || string.IsNullOrEmpty(ikName)) return;
        var store = mp.GetParsedCustomRigStore().Clone();
        if (store.TwoBoneIks.RemoveAll(x => string.Equals(x.Name, ikName, StringComparison.Ordinal)) > 0)
        {
            if (string.Equals(RigEditController.SelectedIkName, ikName, StringComparison.Ordinal))
                RigEditController.SelectedIkName = store.TwoBoneIks.Count > 0 ? store.TwoBoneIks[0].Name : null;
            CommitCustomRigStore(mp, store);
        }
    }

    internal void UpdateTwoBoneIk(string ikName, Action<Model3D.Rigging.TwoBoneIkConstraint> mutator, bool recordUndo)
    {
        var mp = FindActiveModelParameterForRig();
        if (mp == null || string.IsNullOrEmpty(ikName)) return;
        var store = mp.GetParsedCustomRigStore().Clone();
        var ik = store.TwoBoneIks.Find(x => string.Equals(x.Name, ikName, StringComparison.Ordinal));
        if (ik == null) return;
        mutator(ik);
        CommitCustomRigStore(mp, store, recordUndo);
    }

    internal void AddTwoBoneIkToShapeUi(string ikName)
    {
        if (string.IsNullOrEmpty(ikName)) return;
        AddBoneToModelUi(Model3D.Rigging.TwoBoneIkConstraint.TrackPrefix + ikName);
    }

    internal IVideoItem? ShapeKeyPreviewItem => _shapeKeyPreviewItem;
    internal IReadOnlyDictionary<string, float> ShapeKeyPreviewOverrides => _shapeKeyPreviewWeights;

    internal IReadOnlyDictionary<string, float> GetShapeKeyPreviewSnapshot()
    {
        var item = FindEditableModelItem();
        if (!ReferenceEquals(item, _shapeKeyPreviewItem))
            return new Dictionary<string, float>();
        return new Dictionary<string, float>(_shapeKeyPreviewWeights, StringComparer.Ordinal);
    }

    internal ID3DModelTransformParameter? FindActiveModelParameterForRig()
    {
        if (EditSession.IsActive && EditSession.IsShapeKeyEditMode && EditSession.TargetParameter != null)
            return EditSession.TargetParameter;
        var item = FindEditableModelItem();
        return item is ShapeItem si && si.ShapeParameter is ID3DModelTransformParameter p ? p : null;
    }

    internal void SetShapeKeyPreviewWeight(string keyName, float weight)
    {
        var item = FindEditableModelItem();
        if (item == null || string.IsNullOrEmpty(keyName)) return;
        if (!ReferenceEquals(_shapeKeyPreviewItem, item))
        {
            _shapeKeyPreviewWeights.Clear();
            _shapeKeyPreviewItem = item;
        }
        if (MathF.Abs(weight) <= 1e-4f)
            _shapeKeyPreviewWeights.Remove(keyName);
        else
            _shapeKeyPreviewWeights[keyName] = weight;
        MarkDirty();
    }

    internal void ResetShapeKeyPreviews()
    {
        _shapeKeyPreviewWeights.Clear();
        MarkDirty();
    }

    internal void AddShapeKeyToModelUi(string keyName)
    {
        var param = FindActiveModelParameterForRig() as D3DModelShapeParameter;
        if (param == null || string.IsNullOrWhiteSpace(keyName)) return;
        if (param.ShapeKeys.Any(k => string.Equals(k.KeyName, keyName, StringComparison.Ordinal)))
            return;

        double initPct = _shapeKeyPreviewWeights.TryGetValue(keyName, out float w) ? Math.Round(w * 100.0, 1) : 0.0;
        param.ShapeKeys = param.ShapeKeys.Add(new Model3D.ShapeKeys.ShapeKeyTrackEntry(keyName, initPct));
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        StatusText = $"シェイプキー「{keyName}」を図形UIに追加しました。";
        MarkDirty();
    }

    internal bool BeginCreateOrEditShapeKey(string keyName)
    {
        var item = FindEditableModelItem();
        if (item is not ShapeItem si || si.ShapeParameter is not ID3DModelTransformParameter param)
        {
            StatusText = "編集する「D3D11 3Dモデル」をタイムラインで選択してください。";
            return false;
        }
        if (string.IsNullOrWhiteSpace(param.FilePath))
        {
            StatusText = "シェイプキー頂点編集はファイル読込済み3Dモデルで対応しています。";
            return false;
        }

        var keys = ModelGpuCache.GetAvailableShapeKeys(param.FilePath, param.CustomShapeKeysData);
        var existing = keys.FirstOrDefault(k => string.Equals(k.Name, keyName, StringComparison.Ordinal));

        bool ok = EditSession.EnterShapeKeyEdit(item, param, _snapshot, Manipulator, keyName, existing);
        if (!ok)
        {
            StatusText = $"シェイプキー「{keyName}」の頂点編集を開始できませんでした。";
            return false;
        }

        _isModelEditMode = true;
        CurrentMeshSelectMode = MeshSelectMode.Vertex;
        EditSession.SelectMode = EditElementMode.Vertex;
        RenderOptions.ShowEditOverlays = true;
        StatusText = $"シェイプキー「{keyName}」の頂点編集中（G/R/Sで移動して「確定して保存」）。";
        OnPropertyChanged(nameof(IsShapeKeyVertexEditing));
        OnPropertyChanged(nameof(EditingShapeKeyName));
        OnPropertyChanged(nameof(IsLeftToolRailVisible));
        NotifyEditModeStateChanged();
        MarkDirty();
        return true;
    }

    internal void CommitShapeKeyVertexEdit()
    {
        if (!EditSession.IsActive || !EditSession.IsShapeKeyEditMode || EditSession.TargetParameter == null)
            return;

        var built = EditSession.BuildEditedShapeKey();
        var param = EditSession.TargetParameter;
        if (built != null)
        {
            var store = Model3D.ShapeKeys.CustomShapeKeyStore.Deserialize(param.CustomShapeKeysData);
            store.SetOrUpdate(built);
            param.CustomShapeKeysData = store.Serialize();
            DepthSortVideoPlayerPatch.SetTimelineChanged();
            StatusText = $"シェイプキー「{built.Name}」を保存しました（移動頂点: {built.VertexIndices.Length}）。";
        }

        _isModelEditMode = false;
        EditSession.Exit(commitChanges: false);
        OnPropertyChanged(nameof(IsShapeKeyVertexEditing));
        OnPropertyChanged(nameof(EditingShapeKeyName));
        OnPropertyChanged(nameof(IsLeftToolRailVisible));
        NotifyEditModeStateChanged();
        ShapeKeysChanged?.Invoke();
        MarkDirty();
    }

    internal void CancelShapeKeyVertexEdit()
    {
        if (!EditSession.IsActive || !EditSession.IsShapeKeyEditMode)
            return;

        _isModelEditMode = false;
        EditSession.Exit(commitChanges: false);
        StatusText = "シェイプキー頂点編集をキャンセルしました。";
        OnPropertyChanged(nameof(IsShapeKeyVertexEditing));
        OnPropertyChanged(nameof(EditingShapeKeyName));
        OnPropertyChanged(nameof(IsLeftToolRailVisible));
        NotifyEditModeStateChanged();
        ShapeKeysChanged?.Invoke();
        MarkDirty();
    }

    internal void DuplicateShapeKey(string sourceName)
    {
        var param = FindActiveModelParameterForRig();
        if (param == null) return;
        var keys = ModelGpuCache.GetAvailableShapeKeys(param.FilePath, param.CustomShapeKeysData);
        var src = keys.FirstOrDefault(k => string.Equals(k.Name, sourceName, StringComparison.Ordinal));
        if (src == null) return;

        string nextName = $"{sourceName}_Copy";
        int suffix = 2;
        while (keys.Any(k => string.Equals(k.Name, nextName, StringComparison.Ordinal)))
            nextName = $"{sourceName}_Copy{suffix++}";

        var copy = src.Clone();
        copy.Name = nextName;
        copy.IsCustom = true;
        copy.Category = Model3D.ShapeKeys.ShapeKeyCategory.Custom;
        var store = Model3D.ShapeKeys.CustomShapeKeyStore.Deserialize(param.CustomShapeKeysData);
        store.SetOrUpdate(copy);
        param.CustomShapeKeysData = store.Serialize();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        StatusText = $"シェイプキー「{nextName}」を複製しました。";
        MarkDirty();
    }

    internal void DeleteCustomShapeKey(string keyName)
    {
        var param = FindActiveModelParameterForRig();
        if (param == null) return;
        var store = Model3D.ShapeKeys.CustomShapeKeyStore.Deserialize(param.CustomShapeKeysData);
        if (!store.Remove(keyName)) return;
        param.CustomShapeKeysData = store.Serialize();
        _shapeKeyPreviewWeights.Remove(keyName);
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        StatusText = $"カスタムシェイプキー「{keyName}」を削除しました。";
        MarkDirty();
    }

    private void EnsureShadingSessionActive()
    {
        var target = FindEditableModelItem();
        if (target != null)
        {
            if (!EditSession.IsActive || !ReferenceEquals(EditSession.TargetItem, target))
            {
                Manipulator.CancelDrag();
                EditSession.Enter(target, _snapshot, Manipulator);
            }
            EditSession.EnsureActiveNodeGraph();
        }
        else if (EditSession.IsActive && !_isModelEditMode)
        {
            EditSession.Exit(commitChanges: true);
        }
    }

    private void EnsureMaterialSessionActive()
    {
        var target = FindEditableModelItem();
        if (target != null)
        {
            if (!EditSession.IsActive || !ReferenceEquals(EditSession.TargetItem, target))
            {
                Manipulator.CancelDrag();
                EditSession.Enter(target, _snapshot, Manipulator);
            }
        }
        else if (EditSession.IsActive && !_isModelEditMode && !IsShadingWorkspace)
        {
            EditSession.Exit(commitChanges: true);
        }
    }

    internal void MutateActiveNodeGraph(
        Action<Shading.MaterialNodeGraph> mutator,
        string? coalesceTag = null,
        bool pushUndo = true,
        string description = "ノード編集",
        bool syncPanel = true)
    {
        if (!EditSession.IsActive) return;
        if (EditSession.UpdateMaterialNodeGraph(ActiveMaterialIndex, mutator, coalesceTag, pushUndo, description))
        {
            if (syncPanel)
                SyncMaterialPropertiesFromSession(rebuildSlots: true);
            MarkDirty();
        }
    }

    internal void MutateActiveNodeGraphInteractive(
        Action<Shading.MaterialNodeGraph> mutator,
        string? coalesceTag = null,
        string description = "ノード編集")
    {
        if (!EditSession.IsActive) return;
        if (EditSession.UpdateMaterialNodeGraphInteractive(ActiveMaterialIndex, mutator, coalesceTag, true, description))
        {
            MarkDirty();
        }
    }

    internal void CommitInteractiveNodeGraph()
    {
        if (!EditSession.IsActive) return;
        EditSession.FlushInteractiveMaterialPreview();
        SyncMaterialPropertiesFromSession(rebuildSlots: false);
        MarkDirty();
    }

    internal void ApplyNodeGraphPreset(string presetKey)
    {
        if (!EditSession.IsActive) return;
        if (EditSession.ApplyNodeGraphPreset(ActiveMaterialIndex, presetKey))
        {
            SyncMaterialPropertiesFromSession(rebuildSlots: true);
            ShadingGraphChanged?.Invoke();
            MarkDirty();
        }
    }

    #region マテリアル編集プロパティ

    private bool CanEditMaterialNow => (IsModelEditMode || IsShadingWorkspace || IsMaterialPanelOpen) && EditSession.IsActive;

    private EditableMaterial? GetActiveMaterial()
    {
        if (!EditSession.IsActive || EditSession.Mesh.Materials.Count == 0) return null;
        int idx = EditSession.ActiveMaterialIndex;
        return (idx >= 0 && idx < EditSession.Mesh.Materials.Count) ? EditSession.Mesh.Materials[idx] : null;
    }

    public int ActiveMaterialIndex
    {
        get => EditSession.IsActive ? EditSession.ActiveMaterialIndex : 0;
        set
        {
            if (_syncingMaterialUi || value < 0 || !CanEditMaterialNow) return;
            if (EditSession.ActiveMaterialIndex != value)
            {
                if (EditSession.IsActive && EditSession.IsInteractiveMaterialPreview)
                    EditSession.FlushInteractiveMaterialPreview();
                EditSession.ActiveMaterialIndex = value;
                if (IsShadingWorkspace) EditSession.EnsureActiveNodeGraph();
                SyncMaterialPropertiesFromSession(rebuildSlots: false);
                ShadingGraphChanged?.Invoke();
                MarkDirty();
            }
        }
    }

    public string ActiveMaterialName
    {
        get => GetActiveMaterial()?.Name ?? "Material";
        set
        {
            if (_syncingMaterialUi || !CanEditMaterialNow) return;
            string cleaned = string.IsNullOrEmpty(value) ? "Material" : value;
            EditSession.UpdateMaterial(ActiveMaterialIndex, m => m.Name = cleaned, coalesceTag: "name");
            OnPropertyChanged(nameof(ActiveMaterialName));
            SyncMaterialPropertiesFromSession(rebuildSlots: true);
            UpdateSelectionStatus();
        }
    }

    public double ActiveMatR
    {
        get => Math.Round((GetActiveMaterial()?.BaseColor.X ?? 1f) * 255.0);
        set => UpdateActiveBaseChannel(0, value);
    }

    public double ActiveMatG
    {
        get => Math.Round((GetActiveMaterial()?.BaseColor.Y ?? 1f) * 255.0);
        set => UpdateActiveBaseChannel(1, value);
    }

    public double ActiveMatB
    {
        get => Math.Round((GetActiveMaterial()?.BaseColor.Z ?? 1f) * 255.0);
        set => UpdateActiveBaseChannel(2, value);
    }

    public double ActiveMatA
    {
        get => Math.Round((GetActiveMaterial()?.BaseColor.W ?? 1f) * 255.0);
        set => UpdateActiveBaseChannel(3, value);
    }

    private void UpdateActiveBaseChannel(int ch, double val255)
    {
        if (_syncingMaterialUi || !CanEditMaterialNow) return;
        float f = Math.Clamp((float)(val255 / 255.0), 0f, 1f);
        EditSession.UpdateMaterial(ActiveMaterialIndex, m =>
        {
            var c = m.BaseColor;
            m.BaseColor = ch switch
            {
                0 => new Vector4(f, c.Y, c.Z, c.W),
                1 => new Vector4(c.X, f, c.Z, c.W),
                2 => new Vector4(c.X, c.Y, f, c.W),
                _ => new Vector4(c.X, c.Y, c.Z, f)
            };
        }, coalesceTag: $"bc{ch}");
        NotifyBaseColorChanged();
        MarkDirty();
    }

    public double ActiveMatMetallic
    {
        get => GetActiveMaterial()?.Metallic ?? 0f;
        set
        {
            if (_syncingMaterialUi || !CanEditMaterialNow) return;
            float f = Math.Clamp((float)value, 0f, 1f);
            EditSession.UpdateMaterial(ActiveMaterialIndex, m => m.Metallic = f, coalesceTag: "metal");
            OnPropertyChanged(nameof(ActiveMatMetallic));
            MarkDirty();
        }
    }

    public double ActiveMatRoughness
    {
        get
        {
            var m = GetActiveMaterial();
            if (m == null) return 0.5;
            return m.Roughness >= 0f ? m.Roughness : 0.5;
        }
        set
        {
            if (_syncingMaterialUi || !CanEditMaterialNow) return;
            float f = Math.Clamp((float)value, 0.04f, 1f);
            EditSession.UpdateMaterial(ActiveMaterialIndex, m => m.Roughness = f, coalesceTag: "rough");
            OnPropertyChanged(nameof(ActiveMatRoughness));
            MarkDirty();
        }
    }

    public double ActiveMatTransmission
    {
        get => GetActiveMaterial()?.Transmission ?? 0f;
        set
        {
            if (_syncingMaterialUi || !CanEditMaterialNow) return;
            float f = Math.Clamp((float)value, 0f, 1f);
            EditSession.UpdateMaterial(ActiveMaterialIndex, m => m.Transmission = f, coalesceTag: "trans");
            OnPropertyChanged(nameof(ActiveMatTransmission));
            MarkDirty();
        }
    }

    public double ActiveMatIor
    {
        get => GetActiveMaterial()?.Ior ?? 1.5f;
        set
        {
            if (_syncingMaterialUi || !CanEditMaterialNow) return;
            float f = Math.Clamp((float)value, 1.0f, 2.5f);
            EditSession.UpdateMaterial(ActiveMaterialIndex, m => m.Ior = f, coalesceTag: "ior");
            OnPropertyChanged(nameof(ActiveMatIor));
            MarkDirty();
        }
    }

    public double ActiveMatEmR
    {
        get => Math.Round((GetActiveMaterial()?.EmissiveColor.X ?? 0f) * 255.0);
        set => UpdateActiveEmissiveChannel(0, value);
    }

    public double ActiveMatEmG
    {
        get => Math.Round((GetActiveMaterial()?.EmissiveColor.Y ?? 0f) * 255.0);
        set => UpdateActiveEmissiveChannel(1, value);
    }

    public double ActiveMatEmB
    {
        get => Math.Round((GetActiveMaterial()?.EmissiveColor.Z ?? 0f) * 255.0);
        set => UpdateActiveEmissiveChannel(2, value);
    }

    public double ActiveMatEmStrength
    {
        get => GetActiveMaterial()?.EmissiveColor.W ?? 0f;
        set
        {
            if (_syncingMaterialUi || !CanEditMaterialNow) return;
            float f = Math.Clamp((float)value, 0f, 20f);
            EditSession.UpdateMaterial(ActiveMaterialIndex, m =>
            {
                var ec = m.EmissiveColor;
                if (f > 0.001f && ec.X <= 0.001f && ec.Y <= 0.001f && ec.Z <= 0.001f)
                    m.EmissiveColor = new Vector4(1f, 1f, 1f, f);
                else
                    m.EmissiveColor = new Vector4(ec.X, ec.Y, ec.Z, f);
            }, coalesceTag: "emW");
            NotifyEmissiveChanged();
            MarkDirty();
        }
    }

    private void UpdateActiveEmissiveChannel(int ch, double val255)
    {
        if (_syncingMaterialUi || !CanEditMaterialNow) return;
        float f = Math.Clamp((float)(val255 / 255.0), 0f, 1f);
        EditSession.UpdateMaterial(ActiveMaterialIndex, m =>
        {
            var ec = m.EmissiveColor;
            m.EmissiveColor = ch switch
            {
                0 => new Vector4(f, ec.Y, ec.Z, ec.W),
                1 => new Vector4(ec.X, f, ec.Z, ec.W),
                _ => new Vector4(ec.X, ec.Y, f, ec.W)
            };
        }, coalesceTag: $"em{ch}");
        NotifyEmissiveChanged();
        MarkDirty();
    }

    public string ActiveMatBaseColorHex
    {
        get
        {
            var c = GetActiveMaterial()?.BaseColor ?? Vector4.One;
            return $"#{ToByte(c.X):X2}{ToByte(c.Y):X2}{ToByte(c.Z):X2}";
        }
    }

    public Brush ActiveMatBaseBrush
    {
        get
        {
            var c = GetActiveMaterial()?.BaseColor ?? Vector4.One;
            return new SolidColorBrush(Color.FromArgb(ToByte(c.W), ToByte(c.X), ToByte(c.Y), ToByte(c.Z)));
        }
    }

    public Brush ActiveMatEmissiveBrush
    {
        get
        {
            var ec = GetActiveMaterial()?.EmissiveColor ?? Vector4.Zero;
            return new SolidColorBrush(Color.FromRgb(ToByte(ec.X), ToByte(ec.Y), ToByte(ec.Z)));
        }
    }

    public bool ActiveMatHasOriginalTexture => (GetActiveMaterial()?.SourcePartIndex ?? -1) >= 0;

    public bool ActiveMatCullBackface
    {
        get => GetActiveMaterial()?.CullBackface ?? false;
        set
        {
            if (_syncingMaterialUi || !CanEditMaterialNow) return;
            EditSession.UpdateMaterial(ActiveMaterialIndex, m => m.CullBackface = value, coalesceTag: null, pushUndo: true);
            OnPropertyChanged(nameof(ActiveMatCullBackface));
            MarkDirty();
        }
    }

    public bool ActiveMatCastShadow
    {
        get => GetActiveMaterial()?.CastShadow ?? true;
        set
        {
            if (_syncingMaterialUi || !CanEditMaterialNow) return;
            EditSession.UpdateMaterial(ActiveMaterialIndex, m => m.CastShadow = value, coalesceTag: null, pushUndo: true);
            OnPropertyChanged(nameof(ActiveMatCastShadow));
            MarkDirty();
        }
    }

    private static byte ToByte(float v) => (byte)Math.Clamp((int)Math.Round(v * 255f), 0, 255);

    private void NotifyBaseColorChanged()
    {
        OnPropertyChanged(nameof(ActiveMatR));
        OnPropertyChanged(nameof(ActiveMatG));
        OnPropertyChanged(nameof(ActiveMatB));
        OnPropertyChanged(nameof(ActiveMatA));
        OnPropertyChanged(nameof(ActiveMatBaseColorHex));
        OnPropertyChanged(nameof(ActiveMatBaseBrush));
        RefreshActiveSlotSwatchInPlace();
    }

    private void NotifyEmissiveChanged()
    {
        OnPropertyChanged(nameof(ActiveMatEmR));
        OnPropertyChanged(nameof(ActiveMatEmG));
        OnPropertyChanged(nameof(ActiveMatEmB));
        OnPropertyChanged(nameof(ActiveMatEmStrength));
        OnPropertyChanged(nameof(ActiveMatEmissiveBrush));
    }

    private void RefreshActiveSlotSwatchInPlace()
    {
        int idx = ActiveMaterialIndex;
        if (idx < 0 || idx >= MaterialSlots.Count || !EditSession.IsActive || idx >= EditSession.Mesh.Materials.Count)
            return;
        var m = EditSession.Mesh.Materials[idx];
        var swatch = new SolidColorBrush(Color.FromArgb(ToByte(m.BaseColor.W), ToByte(m.BaseColor.X), ToByte(m.BaseColor.Y), ToByte(m.BaseColor.Z)));
        _syncingMaterialUi = true;
        try
        {
            MaterialSlots[idx] = new MaterialSlotItem
            {
                Index = idx,
                Name = m.Name,
                ColorSwatch = swatch,
                FaceCount = EditSession.CountFacesUsingMaterial(idx)
            };
            OnPropertyChanged(nameof(ActiveMaterialIndex));
        }
        finally
        {
            _syncingMaterialUi = false;
        }
    }

    private void ApplyActiveMaterialPreset(string preset)
    {
        if (!CanEditMaterialNow) return;
        EditSession.UpdateMaterial(ActiveMaterialIndex, m =>
        {
            switch (preset)
            {
                case "Matte":
                    m.Metallic = 0f; m.Roughness = 1.0f; m.Transmission = 0f;
                    m.EmissiveColor = new Vector4(m.EmissiveColor.X, m.EmissiveColor.Y, m.EmissiveColor.Z, 0f);
                    break;
                case "Plastic":
                    m.Metallic = 0f; m.Roughness = 0.25f; m.Transmission = 0f;
                    m.EmissiveColor = new Vector4(m.EmissiveColor.X, m.EmissiveColor.Y, m.EmissiveColor.Z, 0f);
                    break;
                case "Chrome":
                    m.BaseColor = new Vector4(0.95f, 0.95f, 0.96f, 1f);
                    m.Metallic = 1.0f; m.Roughness = 0.04f; m.Transmission = 0f;
                    m.EmissiveColor = new Vector4(m.EmissiveColor.X, m.EmissiveColor.Y, m.EmissiveColor.Z, 0f);
                    break;
                case "Gold":
                    m.BaseColor = new Vector4(1.0f, 0.78f, 0.34f, 1f);
                    m.Metallic = 1.0f; m.Roughness = 0.15f; m.Transmission = 0f;
                    m.EmissiveColor = new Vector4(m.EmissiveColor.X, m.EmissiveColor.Y, m.EmissiveColor.Z, 0f);
                    break;
                case "Glass":
                    m.BaseColor = Vector4.One;
                    m.Metallic = 0f; m.Roughness = 0.04f; m.Transmission = 1.0f; m.Ior = 1.45f;
                    m.EmissiveColor = new Vector4(m.EmissiveColor.X, m.EmissiveColor.Y, m.EmissiveColor.Z, 0f);
                    break;
                case "Emissive":
                    m.BaseColor = Vector4.One;
                    m.Metallic = 0f; m.Roughness = 0.5f; m.Transmission = 0f;
                    m.EmissiveColor = new Vector4(1f, 1f, 1f, 3.5f);
                    break;
                case "OutlineBackface":
                    m.BaseColor = new Vector4(0f, 0f, 0f, 1f);
                    m.Metallic = 0f; m.Roughness = 1.0f; m.Transmission = 0f;
                    m.EmissiveColor = Vector4.Zero;
                    m.ForceOpaque = true;
                    m.CullBackface = true;
                    m.CastShadow = false;
                    m.SourcePartIndex = -1;
                    m.NodeGraph = null;
                    break;
            }
        });
        SyncMaterialPropertiesFromSession(rebuildSlots: true);
        ShadingGraphChanged?.Invoke();
        MarkDirty();
    }

    private void ApplyActiveBaseColorHex(string hex)
    {
        if (!CanEditMaterialNow || string.IsNullOrWhiteSpace(hex)) return;
        try
        {
            var col = (Color)ColorConverter.ConvertFromString(hex);
            EditSession.UpdateMaterial(ActiveMaterialIndex, m =>
            {
                m.BaseColor = new Vector4(col.R / 255f, col.G / 255f, col.B / 255f, m.BaseColor.W);
            });
            NotifyBaseColorChanged();
            ShadingGraphChanged?.Invoke();
            MarkDirty();
        }
        catch { }
    }

    internal void SyncMaterialPropertiesFromSession(bool rebuildSlots)
    {
        _syncingMaterialUi = true;
        try
        {
            if (rebuildSlots)
            {
                MaterialSlots.Clear();
                if (CanEditMaterialNow)
                {
                    var mats = EditSession.Mesh.Materials;
                    for (int i = 0; i < mats.Count; i++)
                    {
                        var m = mats[i];
                        var swatch = new SolidColorBrush(Color.FromArgb(
                            ToByte(m.BaseColor.W), ToByte(m.BaseColor.X), ToByte(m.BaseColor.Y), ToByte(m.BaseColor.Z)));
                        MaterialSlots.Add(new MaterialSlotItem
                        {
                            Index = i,
                            Name = m.Name,
                            ColorSwatch = swatch,
                            FaceCount = EditSession.CountFacesUsingMaterial(i)
                        });
                    }
                }
            }

            OnPropertyChanged(nameof(ActiveMaterialIndex));
            OnPropertyChanged(nameof(ActiveMaterialName));
            OnPropertyChanged(nameof(ActiveMatR));
            OnPropertyChanged(nameof(ActiveMatG));
            OnPropertyChanged(nameof(ActiveMatB));
            OnPropertyChanged(nameof(ActiveMatA));
            OnPropertyChanged(nameof(ActiveMatBaseColorHex));
            OnPropertyChanged(nameof(ActiveMatBaseBrush));
            OnPropertyChanged(nameof(ActiveMatMetallic));
            OnPropertyChanged(nameof(ActiveMatRoughness));
            OnPropertyChanged(nameof(ActiveMatTransmission));
            OnPropertyChanged(nameof(ActiveMatIor));
            OnPropertyChanged(nameof(ActiveMatEmR));
            OnPropertyChanged(nameof(ActiveMatEmG));
            OnPropertyChanged(nameof(ActiveMatEmB));
            OnPropertyChanged(nameof(ActiveMatEmStrength));
            OnPropertyChanged(nameof(ActiveMatEmissiveBrush));
            OnPropertyChanged(nameof(ActiveMatHasOriginalTexture));
            OnPropertyChanged(nameof(ActiveMatCullBackface));
            OnPropertyChanged(nameof(ActiveMatCastShadow));
        }
        finally
        {
            _syncingMaterialUi = false;
        }
    }

    #endregion

    internal void SetMode(GizmoMode mode)
    {
        if (_isModelEditMode)
        {
            IsModelEditMode = false;
        }
        Manipulator.Mode = mode;
        SyncModeButtons();
        MarkDirty();
    }

    public void SyncModeButtons()
    {
        OnPropertyChanged(nameof(IsTranslateMode));
        OnPropertyChanged(nameof(IsRotateMode));
        OnPropertyChanged(nameof(IsScaleMode));
    }

    #region トランスフォーム数値入力パネル (Nパネル)

    private PrimaryTransformSnapshot GetPrimaryTransformSnapshot()
    {
        var selected = GetSelectedVideoItems();
        if (selected.Count == 0) return default;
        long frame = _snapshot?.CurrentFrame ?? 0;
        int fps = _snapshot?.Fps ?? _timeline?.VideoInfo.FPS ?? 60;
        return Manipulator.ReadPrimaryTransform(selected[0], _snapshot, frame, fps);
    }

    public bool HasTransformTarget => GetPrimaryTransformSnapshot().Valid;
    public bool NoTransformTarget => !HasTransformTarget;
    public bool IsTransformTargetModel => GetPrimaryTransformSnapshot().IsModel;
    public bool IsTransformTargetLight => GetPrimaryTransformSnapshot().IsLight;
    public string TransformTargetName
    {
        get
        {
            var snap = GetPrimaryTransformSnapshot();
            return snap.Valid ? $"L{snap.Layer}: {snap.DisplayName}" : "未選択";
        }
    }

    public string TransformAxisModeTag => UseBlenderAxis ? "Blender軸 (Z-Up)" : "YMM4軸 (Y-Down)";
    public string TransformRotSectionTitle => IsTransformTargetLight ? "向き (Direction)" : "回転 (°)";
    public string TransformScaleLabel => IsTransformTargetLight ? "照射範囲" : (IsTransformTargetModel ? "全体倍率 (%)" : "拡大率 (%)");
    public double TransformScaleMax => IsTransformTargetLight ? 20000.0 : 2000.0;

    public double TransformPosX
    {
        get => GetPrimaryTransformSnapshot().Position.X;
        set => WriteDirectPosition(0, value);
    }

    public double TransformPosY
    {
        get => GetPrimaryTransformSnapshot().Position.Y;
        set => WriteDirectPosition(1, value);
    }

    public double TransformPosZ
    {
        get => GetPrimaryTransformSnapshot().Position.Z;
        set => WriteDirectPosition(2, value);
    }

    public double TransformRotX
    {
        get => GetPrimaryTransformSnapshot().RotationOrDir.X;
        set => WriteDirectRotationOrDir(0, value);
    }

    public double TransformRotY
    {
        get => GetPrimaryTransformSnapshot().RotationOrDir.Y;
        set => WriteDirectRotationOrDir(1, value);
    }

    public double TransformRotZ
    {
        get => GetPrimaryTransformSnapshot().RotationOrDir.Z;
        set => WriteDirectRotationOrDir(2, value);
    }

    public double TransformScaleUniform
    {
        get => GetPrimaryTransformSnapshot().UniformScaleOrRange;
        set => WriteDirectUniformScale(value);
    }

    public double TransformScaleX
    {
        get => GetPrimaryTransformSnapshot().ModelLocalScale.X;
        set => WriteDirectModelLocalScale(0, value);
    }

    public double TransformScaleY
    {
        get => GetPrimaryTransformSnapshot().ModelLocalScale.Y;
        set => WriteDirectModelLocalScale(1, value);
    }

    public double TransformScaleZ
    {
        get => GetPrimaryTransformSnapshot().ModelLocalScale.Z;
        set => WriteDirectModelLocalScale(2, value);
    }

    private void WriteDirectPosition(int axisIndex, double value)
    {
        if (_syncingTransformUi || !double.IsFinite(value)) return;
        var selected = GetSelectedVideoItems();
        if (selected.Count == 0) return;
        long frame = _snapshot?.CurrentFrame ?? 0;
        int fps = _snapshot?.Fps ?? _timeline?.VideoInfo.FPS ?? 60;
        Manipulator.SetDirectPosition(selected[0], _snapshot, frame, fps, axisIndex, value);
        _transformDirtyForUndo = true;
        MarkDirty();
    }

    private void WriteDirectRotationOrDir(int axisIndex, double value)
    {
        if (_syncingTransformUi || !double.IsFinite(value)) return;
        var selected = GetSelectedVideoItems();
        if (selected.Count == 0) return;
        long frame = _snapshot?.CurrentFrame ?? 0;
        int fps = _snapshot?.Fps ?? _timeline?.VideoInfo.FPS ?? 60;
        Manipulator.SetDirectRotationOrDir(selected[0], _snapshot, frame, fps, axisIndex, value);
        _transformDirtyForUndo = true;
        MarkDirty();
    }

    private void WriteDirectUniformScale(double value)
    {
        if (_syncingTransformUi || !double.IsFinite(value)) return;
        var selected = GetSelectedVideoItems();
        if (selected.Count == 0) return;
        long frame = _snapshot?.CurrentFrame ?? 0;
        int fps = _snapshot?.Fps ?? _timeline?.VideoInfo.FPS ?? 60;
        Manipulator.SetDirectUniformScale(selected[0], _snapshot, frame, fps, value);
        _transformDirtyForUndo = true;
        MarkDirty();
    }

    private void WriteDirectModelLocalScale(int axisIndex, double value)
    {
        if (_syncingTransformUi || !double.IsFinite(value)) return;
        var selected = GetSelectedVideoItems();
        if (selected.Count == 0) return;
        long frame = _snapshot?.CurrentFrame ?? 0;
        int fps = _snapshot?.Fps ?? _timeline?.VideoInfo.FPS ?? 60;
        Manipulator.SetDirectModelLocalScale(selected[0], _snapshot, frame, fps, axisIndex, value);
        _transformDirtyForUndo = true;
        MarkDirty();
    }

    public void ResetSelectedPosition()
    {
        var selected = GetSelectedVideoItems();
        if (selected.Count == 0) return;
        long frame = _snapshot?.CurrentFrame ?? 0;
        int fps = _snapshot?.Fps ?? _timeline?.VideoInfo.FPS ?? 60;
        Manipulator.ResetSelectedPosition(selected, _snapshot, frame, fps, _undoRedoManager);
        _transformDirtyForUndo = false;
        NotifyTransformPanelChanged();
        MarkDirty();
    }

    public void ResetSelectedRotation()
    {
        var selected = GetSelectedVideoItems();
        if (selected.Count == 0) return;
        long frame = _snapshot?.CurrentFrame ?? 0;
        int fps = _snapshot?.Fps ?? _timeline?.VideoInfo.FPS ?? 60;
        Manipulator.ResetSelectedRotation(selected, _snapshot, frame, fps, _undoRedoManager);
        _transformDirtyForUndo = false;
        NotifyTransformPanelChanged();
        MarkDirty();
    }

    public void ResetSelectedScale()
    {
        var selected = GetSelectedVideoItems();
        if (selected.Count == 0) return;
        long frame = _snapshot?.CurrentFrame ?? 0;
        int fps = _snapshot?.Fps ?? _timeline?.VideoInfo.FPS ?? 60;
        Manipulator.ResetSelectedScale(selected, _snapshot, frame, fps, _undoRedoManager);
        _transformDirtyForUndo = false;
        NotifyTransformPanelChanged();
        MarkDirty();
    }

    public void CommitTransformUndoIfDirty()
    {
        if (_transformDirtyForUndo)
        {
            _transformDirtyForUndo = false;
            _undoRedoManager?.Record();
        }
    }

    public void NotifyTransformPanelChanged()
    {
        _syncingTransformUi = true;
        try
        {
            OnPropertyChanged(nameof(HasTransformTarget));
            OnPropertyChanged(nameof(NoTransformTarget));
            OnPropertyChanged(nameof(IsTransformTargetModel));
            OnPropertyChanged(nameof(IsTransformTargetLight));
            OnPropertyChanged(nameof(TransformTargetName));
            OnPropertyChanged(nameof(TransformAxisModeTag));
            OnPropertyChanged(nameof(TransformRotSectionTitle));
            OnPropertyChanged(nameof(TransformScaleLabel));
            OnPropertyChanged(nameof(TransformScaleMax));
            OnPropertyChanged(nameof(TransformPosX));
            OnPropertyChanged(nameof(TransformPosY));
            OnPropertyChanged(nameof(TransformPosZ));
            OnPropertyChanged(nameof(TransformRotX));
            OnPropertyChanged(nameof(TransformRotY));
            OnPropertyChanged(nameof(TransformRotZ));
            OnPropertyChanged(nameof(TransformScaleUniform));
            OnPropertyChanged(nameof(TransformScaleX));
            OnPropertyChanged(nameof(TransformScaleY));
            OnPropertyChanged(nameof(TransformScaleZ));
        }
        finally
        {
            _syncingTransformUi = false;
        }
    }

    #endregion

    private void SetEditGizmoMode(GizmoMode mode)
    {
        if (EditSession.EditGizmoMode == mode) return;
        EditSession.EditGizmoMode = mode;
        OnPropertyChanged(nameof(IsEditGizmoTranslate));
        OnPropertyChanged(nameof(IsEditGizmoRotate));
        OnPropertyChanged(nameof(IsEditGizmoScale));
        MarkDirty();
    }

    private void SetEditOverlayDisplayMode(Modeling.EditOverlayDisplayMode mode)
    {
        if (EditSession.OverlayDisplayMode == mode) return;
        EditSession.OverlayDisplayMode = mode;
        OnPropertyChanged(nameof(IsEditOverlayLightweight));
        OnPropertyChanged(nameof(IsEditOverlayLod));
        OnPropertyChanged(nameof(IsEditOverlayAll));
        if (IsModelEditMode)
            StatusText = EditSession.BuildStatusText();
        MarkDirty();
    }

    private void ExportCurrentMeshToObj()
    {
        if (!EditSession.IsActive) return;
        var dlg = new SaveFileDialog
        {
            Filter = "Wavefront OBJ (*.obj)|*.obj",
            DefaultExt = ".obj",
            FileName = "model_edited.obj"
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                EditSession.ExportObj(dlg.FileName);
                StatusText = $"OBJ 保存完了: {System.IO.Path.GetFileName(dlg.FileName)}";
            }
            catch (Exception ex)
            {
                StatusText = $"OBJ 保存失敗: {ex.Message}";
            }
        }
    }

    public void ToggleSpace()
        => SetSpace(Manipulator.Space == GizmoSpace.World ? GizmoSpace.Local : GizmoSpace.World);

    private void SetSpace(GizmoSpace space)
    {
        if (Manipulator.Space == space) return;
        Manipulator.Space = space;
        OnPropertyChanged(nameof(SpaceLabel));
        OnPropertyChanged(nameof(IsWorldSpace));
        OnPropertyChanged(nameof(IsLocalSpace));
        MarkDirty();
    }

    public void ToggleProjection()
        => SetProjection(!Camera.IsOrthographic);

    private void SetProjection(bool orthographic)
    {
        if (Camera.IsOrthographic == orthographic) return;
        Camera.IsOrthographic = orthographic;
        OnPropertyChanged(nameof(ProjectionLabel));
        OnPropertyChanged(nameof(IsPerspective));
        OnPropertyChanged(nameof(IsOrthographic));
        MarkDirty();
    }

    public void ToggleKeyFrameMode()
        => SetEditKeyFrameOnly(!Manipulator.EditKeyFrameOnly);

    private void SetEditKeyFrameOnly(bool kfOnly)
    {
        if (Manipulator.EditKeyFrameOnly == kfOnly) return;
        Manipulator.EditKeyFrameOnly = kfOnly;
        OnPropertyChanged(nameof(KeyFrameModeLabel));
        OnPropertyChanged(nameof(IsEditAll));
        OnPropertyChanged(nameof(IsEditKeyFrameOnly));
        MarkDirty();
    }

    internal void ApplyPreset(ViewportCameraPreset preset)
    {
        Camera.SetPreset(preset);
        OnPropertyChanged(nameof(ProjectionLabel));
        OnPropertyChanged(nameof(IsPerspective));
        OnPropertyChanged(nameof(IsOrthographic));
        MarkDirty();
    }

    internal void ApplyAxisCompassTarget(AxisCompassTarget target)
    {
        if (AxisCompassGizmo.GetPreset(target) is { } preset)
        {
            ApplyPreset(preset);
        }
    }

    public void MatchYmmCamera()
    {
        if (_snapshot != null)
        {
            Camera.MatchYmmCamera(_snapshot.SceneCameraMatrix, _snapshot.VideoHeight, _snapshot.ScenePerspectiveDistance);
        }
        else
        {
            Camera.Reset();
        }
        OnPropertyChanged(nameof(ProjectionLabel));
        OnPropertyChanged(nameof(IsPerspective));
        OnPropertyChanged(nameof(IsOrthographic));
        MarkDirty();
    }

    public void FocusSelected()
    {
        var sel = GetSelectedVideoItems();
        if (_snapshot == null || sel.Count == 0)
        {
            Camera.FocusOn(Vector3.Zero, 400f);
            MarkDirty();
            return;
        }

        Vector3 sum = Vector3.Zero;
        int n = 0;
        for (int i = 0; i < _snapshot.Items.Count; i++)
        {
            var e = _snapshot.Items[i];
            if (sel.Contains(e.Item))
            {
                sum += Manipulator.GetItemWorldPivot(e);
                n++;
            }
        }
        if (n > 0)
        {
            Camera.FocusOn(sum / n, 250f);
            MarkDirty();
        }
    }

    public void RefreshSnapshotFromBridge()
    {
        var next = Viewport3DBridge.TryAcquireLatestSnapshot();
        if (next == null) return;
        if (_snapshot != null && next.SequenceId == _snapshot.SequenceId)
        {
            next.Release();
            return;
        }

        bool prevUseBlender = UseBlenderAxis;
        _snapshot?.Release();
        _snapshot = next;
        Camera.SetVideoHeight(next.VideoHeight);

        bool nextUseBlender = UseBlenderAxis;
        RenderOptions.UseBlenderAxis = nextUseBlender;
        Manipulator.UseBlenderAxis = nextUseBlender;
        PartManipulator.UseBlenderAxis = nextUseBlender;
        BonePoseController.UseBlenderAxis = nextUseBlender;
        RigEditController.UseBlenderAxis = nextUseBlender;
        LatticeController.UseBlenderAxis = nextUseBlender;
        EditSession.UseBlenderAxis = nextUseBlender;
        CameraPathController.UseBlenderAxis = nextUseBlender;

        if (prevUseBlender != nextUseBlender)
        {
            OnPropertyChanged(nameof(UseBlenderAxis));
            ModifiersChanged?.Invoke();
        }

        int modelCount = 0;
        int lightCount = 0;
        for (int i = 0; i < next.Items.Count; i++)
        {
            if (next.Items[i].Kind == ViewportItemKind.BuiltInModel) modelCount++;
            else if (next.Items[i].Kind == ViewportItemKind.Light) lightCount++;
        }
        SceneSummaryText = $"要素: {next.Items.Count} (モデル:{modelCount} 光源:{lightCount}) | {next.VideoWidth}x{next.VideoHeight}"
            + (nextUseBlender ? " | [Blender軸]" : string.Empty);
        if (IsTransformPanelOpen)
            NotifyTransformPanelChanged();
        if (IsRigAnimWorkspace && IsBonePoseSubTabActive && !BonePoseController.IsModalActive)
            BonePoseChanged?.Invoke();
        OutlinerChanged?.Invoke();
        if (Manipulator.IsExternalSliderSyncActive)
            MarkRenderDirtyOnly();
        else
            MarkDirty();
    }

    public IReadOnlyList<IVideoItem> GetSelectedVideoItems()
    {
        if (_timeline == null) return Array.Empty<IVideoItem>();
        return _timeline.SelectedItems.OfType<IVideoItem>().ToArray();
    }

    internal CameraPath.D3DCameraPathVideoEffect? FindActiveCameraPathEffect()
    {
        if (_timeline != null)
        {
            foreach (var item in _timeline.SelectedItems)
            {
                if (item is IVideoItem vi && vi.VideoEffects != null)
                {
                    foreach (var eff in vi.VideoEffects)
                    {
                        if (eff is CameraPath.D3DCameraPathVideoEffect cp && cp.IsEnabled)
                            return cp;
                    }
                }
                else if (item != null)
                {
                    var effProp = item.GetType().GetProperty("Effects");
                    if (effProp?.GetValue(item) is System.Collections.IEnumerable effects)
                    {
                        foreach (var eff in effects)
                        {
                            if (eff is CameraPath.D3DCameraPathVideoEffect cp && cp.IsEnabled)
                                return cp;
                        }
                    }
                }
            }
        }
        return CameraPath.D3DCameraPathViewportBridge.ActiveEffect;
    }

    internal D3DPrimitiveShapeParameter? FindActiveBezierCurveParameter()
    {
        var selected = GetSelectedVideoItems();
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i] is ShapeItem si &&
                si.ShapeParameter is D3DPrimitiveShapeParameter p &&
                p.ShapeKind == D3DPrimitiveShapeKind.BezierCurve &&
                string.IsNullOrWhiteSpace(p.EmbeddedMeshData))
            {
                return p;
            }
        }
        return null;
    }

    internal D3DEffect.Effects.D3DMeshDeformVideoEffect? FindActiveMeshDeformEffect()
    {
        var selected = GetSelectedVideoItems();
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i].VideoEffects is { } effects)
            {
                foreach (var eff in effects)
                {
                    if (eff is D3DEffect.Effects.D3DMeshDeformVideoEffect md && md.IsEnabled && md.ShowCageInViewport)
                        return md;
                }
            }
        }
        return null;
    }

    private void OnMeshDeformBridgeChanged() => MarkDirty();

    private void OnCameraPathBridgeChanged() => MarkDirty();

    private void OnCameraPathFocusRequested(CameraPath.D3DCameraPathVideoEffect effect)
    {
        void DoFocus()
        {
            if (_disposed) return;
            CameraPathController.FocusPath(effect, Camera);
            MarkDirty();
        }
        var disp = Application.Current?.Dispatcher;
        if (disp != null && !disp.CheckAccess()) disp.BeginInvoke(DoFocus);
        else DoFocus();
    }

    private void OnCameraPathFocusKeyframeRequested(CameraPath.D3DCameraPathVideoEffect effect, int index)
    {
        void DoFocus()
        {
            if (_disposed) return;
            CameraPathController.FocusKeyframe(effect, index, Camera);
            MarkDirty();
        }
        var disp = Application.Current?.Dispatcher;
        if (disp != null && !disp.CheckAccess()) disp.BeginInvoke(DoFocus);
        else DoFocus();
    }

    private void OnCameraPathAddCurrentViewRequested(CameraPath.D3DCameraPathVideoEffect effect)
    {
        void DoAdd()
        {
            if (_disposed) return;
            CameraPathController.AddCurrentViewportCamera(effect, Camera, _undoRedoManager);
            MarkDirty();
        }
        var disp = Application.Current?.Dispatcher;
        if (disp != null && !disp.CheckAccess()) disp.BeginInvoke(DoAdd);
        else DoAdd();
    }

    private void OnBezierCurveEditorSelectionChanged(D3DPrimitiveShapeParameter param, int index)
        => MarkDirty();

    public void SelectPickedItem(IVideoItem? item, bool toggle)
    {
        if (_timeline == null) return;

        if (item == null)
        {
            if (!toggle && !_timeline.SelectedItems.IsEmpty)
            {
                _timeline.SelectedItems = ImmutableList<IItem>.Empty;
            }
            return;
        }

        if (toggle)
        {
            _timeline.ToggleSelectionStatus(item);
        }
        else if (!_timeline.SelectedItems.Contains(item) || _timeline.SelectedItems.Count > 1)
        {
            _timeline.SelectItem(item);
        }
        MarkDirty();
    }

    public void SetOverlapPickHint(int index, int total)
    {
        _overlapPickHint = total > 1
            ? $" [重なり {index}/{total}: 同位置再クリックで奥を選択 / Alt+クリックで一覧]"
            : string.Empty;
    }

    public void ClearOverlapPickHint()
    {
        _overlapPickHint = string.Empty;
    }

    public void UpdateSelectionStatus()
    {
        if (IsShadingWorkspace)
        {
            if (EditSession.IsActive)
            {
                string mName = EditSession.Mesh.Materials.ElementAtOrDefault(ActiveMaterialIndex)?.Name ?? "Material";
                StatusText = $"[シェーディング] {ShadingTargetName} | スロット: [{ActiveMaterialIndex}] {mName} | 右クリック/Shift+A: ノード追加 | Del/X: 削除 | Ctrl+Z/Y: 戻す/やり直す";
            }
            else
            {
                StatusText = "[シェーディング] タイムライン上で「D3D11 3Dモデル」または「D3D11 図形」を選択してください";
            }
            return;
        }
        if (IsGeometryNodesWorkspace)
        {
            if (HasGeometryNodesTarget)
            {
                var gnMod = GetActiveGeometryNodesModifier();
                string info = gnMod != null ? "編集可" : "未追加 (+ ジオメトリノードを作成)";
                StatusText = $"[ジオメトリノード] {GeometryNodesTargetName} ({info}) | 右クリック/Shift+A: ノード追加 | Del/X: 削除 | Ctrl+Z/Y: 戻す/やり直す";
            }
            else
            {
                StatusText = "[ジオメトリノード] タイムライン上で「D3D11 3Dモデル」または「D3D11 図形」を選択してください";
            }
            return;
        }
        if (!string.IsNullOrEmpty(_editModeNotice) && !IsModelEditMode)
        {
            StatusText = _editModeNotice;
            return;
        }
        if (IsModelEditMode && EditSession.IsActive)
        {
            StatusText = EditSession.BuildStatusText();
            return;
        }
        if (!IsModelEditMode && HasSelectedModelPart)
        {
            if (PartManipulator.IsModalActive)
            {
                StatusText = PartManipulator.BuildModalStatusText(GetSelectedModelPartDisplayName());
                return;
            }
            StatusText = $"[パーツ選択: {GetSelectedModelPartDisplayName()}] G:移動 R:回転 S:拡大 Alt+G/R/S:リセット | ダブルクリック:注目";
            return;
        }
        if (!IsModelEditMode && Manipulator.IsModalActive)
        {
            StatusText = Manipulator.BuildModalStatusText();
            return;
        }
        if (IsRigAnimWorkspace && IsRigEditSubTabActive && !IsShapeKeyVertexEditing)
        {
            if (RigEditController.IsBoneModalActive)
            {
                StatusText = RigEditController.BuildModalStatusText();
                return;
            }
            if (RigEditController.SubMode == Rigging.RigEditSubMode.WeightPaint)
            {
                string bn = RigEditController.SelectedBoneName ?? "未選択";
                StatusText = $"[ウェイトペイント] ボーン: {bn} | 左ドラッグ: ペイント  モード: {RigEditController.BrushMode}  半径: {RigEditController.BrushRadiusPx:0}px  Ctrl+Z/Y: 戻す/やり直す";
                return;
            }
            if (RigEditController.SubMode == Rigging.RigEditSubMode.BoneEdit)
            {
                string bn = RigEditController.SelectedBoneName ?? "未選択";
                StatusText = $"[骨格編集] ボーン: {bn} | G: 関節移動  E: 子ボーン押出  Del/X: 削除  Ctrl+Z/Y: 戻す/やり直す";
                return;
            }
        }
        if (IsRigAnimWorkspace && IsBonePoseSubTabActive && !IsShapeKeyVertexEditing)
        {
            if (BonePoseController.IsModalActive)
            {
                StatusText = BonePoseController.BuildModalStatusText();
                return;
            }
            if (!string.IsNullOrEmpty(BonePoseController.SelectedBoneName))
            {
                StatusText = $"[ボーン・ポーズ] {BonePoseController.SelectedBoneName} | R: 回転  G: 移動  Alt+R/G: リセット  I: キー登録  Ctrl+Z/Y: 戻す/やり直す";
                return;
            }
        }
        StatusText = Manipulator.BuildSelectionStatus(GetSelectedVideoItems(), _snapshot) + _overlapPickHint;
    }

    public async void TryUndo()
    {
        if (IsModelEditMode && EditSession.IsActive)
        {
            if (EditSession.Undo())
            {
                SyncMaterialPropertiesFromSession(rebuildSlots: true);
                ShadingGraphChanged?.Invoke();
                NotifyModifierStateChanged();
                ModifiersChanged?.Invoke();
                GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
                MarkDirty();
            }
            return;
        }
        if (CanEditMaterialNow && EditSession.Undo())
        {
            SyncMaterialPropertiesFromSession(rebuildSlots: true);
            ShadingGraphChanged?.Invoke();
            NotifyModifierStateChanged();
            ModifiersChanged?.Invoke();
            GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
            MarkDirty();
            return;
        }
        if (_undoRedoManager == null || !_undoRedoManager.IsUndoable) return;
        try
        {
            await _undoRedoManager.UndoAsync();
            BonePoseController.ClearAllPreviewOverrides();
            DepthSortVideoPlayerPatch.SetTimelineChanged();
            NotifyModifierStateChanged();
            ModifiersChanged?.Invoke();
            GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
            ShapeKeysChanged?.Invoke();
            BonePoseChanged?.Invoke();
            RigDataChanged?.Invoke();
            OutlinerChanged?.Invoke();
            NotifyTransformPanelChanged();
            MarkDirty();
        }
        catch { }
    }

    public async void TryRedo()
    {
        if (IsModelEditMode && EditSession.IsActive)
        {
            if (EditSession.Redo())
            {
                SyncMaterialPropertiesFromSession(rebuildSlots: true);
                ShadingGraphChanged?.Invoke();
                NotifyModifierStateChanged();
                ModifiersChanged?.Invoke();
                GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
                MarkDirty();
            }
            return;
        }
        if (CanEditMaterialNow && EditSession.Redo())
        {
            SyncMaterialPropertiesFromSession(rebuildSlots: true);
            ShadingGraphChanged?.Invoke();
            NotifyModifierStateChanged();
            ModifiersChanged?.Invoke();
            GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
            MarkDirty();
            return;
        }
        if (_undoRedoManager == null || !_undoRedoManager.IsRedoable) return;
        try
        {
            await _undoRedoManager.RedoAsync();
            BonePoseController.ClearAllPreviewOverrides();
            DepthSortVideoPlayerPatch.SetTimelineChanged();
            NotifyModifierStateChanged();
            ModifiersChanged?.Invoke();
            GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
            ShapeKeysChanged?.Invoke();
            BonePoseChanged?.Invoke();
            RigDataChanged?.Invoke();
            OutlinerChanged?.Invoke();
            NotifyTransformPanelChanged();
            MarkDirty();
        }
        catch { }
    }

    public void SetTimelineToolInfo(TimelineToolInfo info)
    {
        if (_timeline != null)
        {
            _timeline.PropertyChanged -= OnTimelinePropertyChanged;
            _timeline.LayerSettings.PropertyChanged -= OnLayerSettingsPropertyChanged;
        }

        _timeline = info.Timeline;
        _undoRedoManager = info.UndoRedoManager;

        if (_timeline != null)
        {
            _timeline.PropertyChanged += OnTimelinePropertyChanged;
            _timeline.LayerSettings.PropertyChanged += OnLayerSettingsPropertyChanged;
            Camera.SetVideoHeight(_timeline.VideoInfo.Height);
        }

        DepthSortVideoPlayerPatch.SetTimelineChanged();
        OutlinerChanged?.Invoke();
        MarkDirty();
    }

    private void OnLayerSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        OutlinerChanged?.Invoke();
        MarkDirty();
    }

    private void OnTimelinePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Timeline.Items) or nameof(Timeline.CurrentFrame))
        {
            OutlinerChanged?.Invoke();
            return;
        }

        if (e.PropertyName is nameof(Timeline.SelectedItem) or nameof(Timeline.SelectedItems))
        {
            if (Manipulator.IsModalActive)
                Manipulator.CancelModal();
            ClearOverlapPickHint();
            _editModeNotice = null;
            if ((_isModelEditMode || IsShadingWorkspace || IsMaterialPanelOpen) && EditSession.IsActive)
            {
                var sel = GetSelectedVideoItems();
                if (!sel.Contains(EditSession.TargetItem))
                {
                    var nextTarget = FindEditableModelItem();
                    if (nextTarget != null && EditSession.Enter(nextTarget, _snapshot, Manipulator))
                    {
                        EditSession.SelectMode = ToEditElementMode(_meshSelectMode);
                        if (IsShadingWorkspace) EditSession.EnsureActiveNodeGraph();
                        SyncMaterialPropertiesFromSession(rebuildSlots: true);
                        NotifyEditModeStateChanged();
                        ShadingGraphChanged?.Invoke();
                    }
                    else
                    {
                        if (_isModelEditMode) IsModelEditMode = false;
                        else
                        {
                            EditSession.Exit(commitChanges: true);
                            SyncMaterialPropertiesFromSession(rebuildSlots: true);
                            NotifyEditModeStateChanged();
                            ShadingGraphChanged?.Invoke();
                        }
                        return;
                    }
                }
            }
            else if ((IsShadingWorkspace || IsMaterialPanelOpen) && !EditSession.IsActive)
            {
                if (IsShadingWorkspace) EnsureShadingSessionActive();
                else EnsureMaterialSessionActive();
                SyncMaterialPropertiesFromSession(rebuildSlots: true);
                NotifyEditModeStateChanged();
                ShadingGraphChanged?.Invoke();
            }
            SyncWatchedModifierParam();
            NotifyModifierStateChanged();
            ModifiersChanged?.Invoke();
            GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
            OutlinerChanged?.Invoke();
            NotifyTransformPanelChanged();
            MarkDirty();
        }
    }

    private void OnBridgeFrameUpdated()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _refreshPending, 1) != 0) return;

        var appDisp = Application.Current?.Dispatcher;
        if (appDisp != null && !appDisp.CheckAccess())
        {
            appDisp.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                Volatile.Write(ref _refreshPending, 0);
                if (!_disposed) RefreshSnapshotFromBridge();
            }));
        }
        else
        {
            Volatile.Write(ref _refreshPending, 0);
            RefreshSnapshotFromBridge();
        }
    }

    // ── IToolViewModel ──
    public string? Title => "D3D11 3Dビューポート";
#pragma warning disable CS0067
    public event EventHandler<CreateNewToolViewRequestedEventArgs>? CreateNewToolViewRequested;
#pragma warning restore CS0067
    public ToolState SaveState() => new ToolState();
    public void LoadState(ToolState stateData) { }

    // ── INotifyPropertyChanged ──
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string name)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void OnEditSessionSourceModelReloaded()
    {
        void Apply()
        {
            if (_disposed || !EditSession.IsActive) return;
            if (IsShadingWorkspace) EditSession.EnsureActiveNodeGraph();
            SyncMaterialPropertiesFromSession(rebuildSlots: true);
            SyncWatchedModifierParam();
            NotifyEditModeStateChanged();
            NotifyModifierStateChanged();
            ShadingGraphChanged?.Invoke();
            ModifiersChanged?.Invoke();
            GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
            UpdateSelectionStatus();
            MarkDirty();
        }

        var disp = Application.Current?.Dispatcher;
        if (disp != null && !disp.CheckAccess())
            disp.BeginInvoke(DispatcherPriority.Render, new Action(Apply));
        else
            Apply();
    }

    #region モディファイア管理 (オブジェクトモード / 編集モード共通)

    internal Modifiers.MeshModifierStack GetCurrentModifierStack()
    {
        if (EditSession.IsActive)
            return EditSession.Modifiers;

        var param = ModifierTargetParameter;
        if (param == null)
            return new Modifiers.MeshModifierStack();

        Modifiers.MeshModifierStack.TryDeserialize(param.ModifierStackData, out var stack);
        return stack;
    }

    internal List<(int Layer, string Label)> GetAvailableSceneModifierTargets()
    {
        var list = new List<(int Layer, string Label)>();
        if (_snapshot == null) return list;

        var selfItem = ModifierTargetItem;
        var seenLayers = new HashSet<int>();
        for (int i = 0; i < _snapshot.Items.Count; i++)
        {
            var e = _snapshot.Items[i];
            if (e.Kind != ViewportItemKind.BuiltInModel) continue;
            if (ReferenceEquals(e.Item, selfItem)) continue;
            if (!seenLayers.Add(e.Layer)) continue;
            list.Add((e.Layer, $"L{e.Layer}: {e.DisplayName}"));
        }
        list.Sort((a, b) => a.Layer.CompareTo(b.Layer));
        return list;
    }

    public Modifiers.MeshModifierItem? AddModifier(Modifiers.MeshModifierType type)
    {
        var param = ModifierTargetParameter;
        if (param == null) return null;

        Action<Modifiers.MeshModifierItem>? init = null;
        if (type is Modifiers.MeshModifierType.Boolean or Modifiers.MeshModifierType.Shrinkwrap)
        {
            var others = GetAvailableSceneModifierTargets();
            if (others.Count > 0)
            {
                int targetLayer = others[0].Layer;
                init = m =>
                {
                    m.TargetSource = Modifiers.ModifierTargetSourceKind.SceneLayer;
                    m.TargetLayer = targetLayer;
                };
            }
        }

        Modifiers.MeshModifierItem? added;
        if (EditSession.IsActive)
        {
            added = EditSession.AddModifier(type, init);
        }
        else
        {
            Modifiers.MeshModifierStack.TryDeserialize(param.ModifierStackData, out var stack);
            added = stack.AddModifier(type);
            init?.Invoke(added);
            WriteObjectModifierStack(param, stack, recordUndo: true);
        }

        if (added != null)
        {
            NotifyModifierStateChanged();
            ModifiersChanged?.Invoke();
            GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
            MarkDirty();
        }
        return added;
    }

    public bool RemoveModifier(int modifierId)
    {
        bool ok;
        if (EditSession.IsActive)
        {
            ok = EditSession.RemoveModifier(modifierId);
        }
        else if (ModifierTargetParameter is { } param)
        {
            Modifiers.MeshModifierStack.TryDeserialize(param.ModifierStackData, out var stack);
            int idx = stack.Items.FindIndex(m => m.Id == modifierId);
            if (idx < 0) return false;
            stack.Items.RemoveAt(idx);
            WriteObjectModifierStack(param, stack, recordUndo: true);
            ok = true;
        }
        else return false;

        if (ok)
        {
            NotifyModifierStateChanged();
            ModifiersChanged?.Invoke();
            GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
            MarkDirty();
        }
        return ok;
    }

    public bool MoveModifier(int modifierId, int delta)
    {
        bool ok;
        if (EditSession.IsActive)
        {
            ok = EditSession.MoveModifier(modifierId, delta);
        }
        else if (ModifierTargetParameter is { } param)
        {
            Modifiers.MeshModifierStack.TryDeserialize(param.ModifierStackData, out var stack);
            int idx = stack.Items.FindIndex(m => m.Id == modifierId);
            int nextIdx = idx + delta;
            if (idx < 0 || nextIdx < 0 || nextIdx >= stack.Items.Count || idx == nextIdx) return false;
            var item = stack.Items[idx];
            stack.Items.RemoveAt(idx);
            stack.Items.Insert(nextIdx, item);
            WriteObjectModifierStack(param, stack, recordUndo: true);
            ok = true;
        }
        else return false;

        if (ok)
        {
            NotifyModifierStateChanged();
            ModifiersChanged?.Invoke();
            GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
            MarkDirty();
        }
        return ok;
    }

    public bool ToggleModifier(int modifierId)
    {
        bool ok;
        if (EditSession.IsActive)
        {
            ok = EditSession.ToggleModifier(modifierId);
        }
        else if (ModifierTargetParameter is { } param)
        {
            Modifiers.MeshModifierStack.TryDeserialize(param.ModifierStackData, out var stack);
            int idx = stack.Items.FindIndex(m => m.Id == modifierId);
            if (idx < 0) return false;
            stack.Items[idx].Enabled = !stack.Items[idx].Enabled;
            WriteObjectModifierStack(param, stack, recordUndo: true);
            ok = true;
        }
        else return false;

        if (ok)
        {
            NotifyModifierStateChanged();
            ModifiersChanged?.Invoke();
            GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
            MarkDirty();
        }
        return ok;
    }

    public bool ToggleModifierExpanded(int modifierId)
    {
        bool ok;
        if (EditSession.IsActive)
        {
            ok = EditSession.ToggleModifierExpanded(modifierId);
        }
        else if (ModifierTargetParameter is { } param)
        {
            Modifiers.MeshModifierStack.TryDeserialize(param.ModifierStackData, out var stack);
            int idx = stack.Items.FindIndex(m => m.Id == modifierId);
            if (idx < 0) return false;
            stack.Items[idx].Expanded = !stack.Items[idx].Expanded;
            WriteObjectModifierStack(param, stack, recordUndo: false);
            ok = true;
        }
        else return false;

        if (ok) ModifiersChanged?.Invoke();
        return ok;
    }

    internal bool MutateModifier(
        int modifierId,
        Action<Modifiers.MeshModifierItem> mutator,
        string? coalesceTag = null,
        bool commitUndoRecord = true)
    {
        bool ok;
        if (EditSession.IsActive)
        {
            ok = EditSession.UpdateModifier(modifierId, mutator, coalesceTag, pushUndo: true);
        }
        else if (ModifierTargetParameter is { } param)
        {
            Modifiers.MeshModifierStack.TryDeserialize(param.ModifierStackData, out var stack);
            int idx = stack.Items.FindIndex(m => m.Id == modifierId);
            if (idx < 0) return false;
            mutator(stack.Items[idx]);
            WriteObjectModifierStack(param, stack, recordUndo: commitUndoRecord);
            ok = true;
        }
        else return false;

        if (ok) MarkDirty();
        return ok;
    }

    public void CommitModifierUndoRecord()
    {
        if (!EditSession.IsActive && ModifierTargetParameter != null)
            _undoRedoManager?.Record();
    }

    public bool ApplyModifier(int modifierId)
    {
        var sceneCtx = BuildSceneModifierContextFromSnapshot(out int selfLayer, out var selfWorld);
        if (EditSession.IsActive)
        {
            int curLayer = selfLayer >= 0 ? selfLayer : (EditSession.TargetItem?.Layer ?? -1);
            if (!EditSession.ApplyModifier(modifierId, sceneCtx, curLayer))
                return false;

            SyncMaterialPropertiesFromSession(rebuildSlots: true);
            NotifyModifierStateChanged();
            ModifiersChanged?.Invoke();
            GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
            MarkDirty();
            return true;
        }

        var param = ModifierTargetParameter;
        if (param == null) return false;

        Modifiers.MeshModifierStack.TryDeserialize(param.ModifierStackData, out var stack);
        int idx = stack.Items.FindIndex(m => m.Id == modifierId);
        if (idx < 0) return false;

        var mod = stack.Items[idx];
        var targetItem = ModifierTargetItem;
        Func<EditableMesh>? procFactory = null;
        if (param is D3DPrimitiveShapeParameter primParam && string.IsNullOrWhiteSpace(param.EmbeddedMeshData))
        {
            ViewportItemEntry? snapEntry = null;
            if (_snapshot != null && targetItem != null)
                snapEntry = _snapshot.Items.FirstOrDefault(e => ReferenceEquals(e.Item, targetItem));
            if (snapEntry?.ModelSpec?.ProceduralMeshFactory != null)
                procFactory = snapEntry.ModelSpec.ProceduralMeshFactory;
            else
                procFactory = () => primParam.CreateDefaultEditableMesh();
        }

        var baseMesh = ModelGpuCache.GetOrLoadBaseEditableMesh(
            param.EmbeddedMeshData, param.FilePath, procFactory, out _);
        if (baseMesh == null) return false;

        var prevBlBake = BlenderAxisContext.PushScope(UseBlenderAxis, isMainTimeline: false);
        EditableMesh baked;
        try
        {
            baked = Modifiers.MeshModifierEvaluator.EvaluateSingle(
                baseMesh, mod, sceneCtx, selfLayer, selfWorld, ignoreEnabled: true);
        }
        finally
        {
            BlenderAxisContext.PopScope(prevBlBake);
        }
        baked.SourceFilePath = param.FilePath ?? string.Empty;

        _mutatingModifierData = true;
        try
        {
            param.EmbeddedMeshData = baked.Serialize();
            stack.Items.RemoveAt(idx);
            param.ModifierStackData = stack.Serialize();
        }
        finally
        {
            _mutatingModifierData = false;
        }

        _undoRedoManager?.Record();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        NotifyModifierStateChanged();
        ModifiersChanged?.Invoke();
        GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
        MarkDirty();
        return true;
    }

    public bool SetupSolidifyBackfaceOutline(int modifierId)
    {
        static void ApplyOutlineProps(EditableMaterial m)
        {
            m.Name = "輪郭(背面)";
            m.BaseColor = new Vector4(0f, 0f, 0f, 1f);
            m.Metallic = 0f;
            m.Roughness = 1.0f;
            m.Transmission = 0f;
            m.EmissiveColor = Vector4.Zero;
            m.ForceOpaque = true;
            m.CullBackface = true;
            m.CastShadow = false;
            m.SourcePartIndex = -1;
            m.NodeGraph = null;
        }

        if (EditSession.IsActive)
        {
            var mats = EditSession.Mesh.Materials;
            int outlineSlotIdx = mats.FindIndex(m => (m.CullBackface && !m.CastShadow) || m.Name.Contains("輪郭", StringComparison.Ordinal));
            if (outlineSlotIdx < 0)
            {
                if (mats.Count <= 1)
                    outlineSlotIdx = EditSession.AddMaterialSlot("輪郭(背面)");
                else
                    outlineSlotIdx = mats.Count - 1;
            }
            if (outlineSlotIdx < 0) return false;

            EditSession.UpdateMaterial(outlineSlotIdx, ApplyOutlineProps, coalesceTag: null, pushUndo: true);
            EditSession.UpdateModifier(modifierId, m =>
            {
                m.SolidifyThickness = MathF.Max(MathF.Abs(m.SolidifyThickness), 0.03f);
                m.SolidifyOffset = 1.0f;
                m.SolidifyFlipNormals = true;
                m.SolidifyMaterialOffset = outlineSlotIdx;
            }, coalesceTag: null, pushUndo: true);

            SyncMaterialPropertiesFromSession(rebuildSlots: true);
            NotifyModifierStateChanged();
            ModifiersChanged?.Invoke();
            ShadingGraphChanged?.Invoke();
            MarkDirty();
            return true;
        }

        var param = ModifierTargetParameter;
        if (param == null) return false;

        Modifiers.MeshModifierStack.TryDeserialize(param.ModifierStackData, out var stack);
        int idx = stack.Items.FindIndex(m => m.Id == modifierId);
        if (idx < 0) return false;

        var targetItem = ModifierTargetItem;
        Func<EditableMesh>? procFactory = null;
        if (param is D3DPrimitiveShapeParameter primParam && string.IsNullOrWhiteSpace(param.EmbeddedMeshData))
        {
            ViewportItemEntry? snapEntry = null;
            if (_snapshot != null && targetItem != null)
                snapEntry = _snapshot.Items.FirstOrDefault(e => ReferenceEquals(e.Item, targetItem));
            if (snapEntry?.ModelSpec?.ProceduralMeshFactory != null)
                procFactory = snapEntry.ModelSpec.ProceduralMeshFactory;
            else
                procFactory = () => primParam.CreateDefaultEditableMesh();
        }

        var baseMesh = ModelGpuCache.GetOrLoadBaseEditableMesh(
            param.EmbeddedMeshData, param.FilePath, procFactory, out _);
        if (baseMesh == null) return false;

        int slotIdx = baseMesh.Materials.FindIndex(m => (m.CullBackface && !m.CastShadow) || m.Name.Contains("輪郭", StringComparison.Ordinal));
        if (slotIdx < 0)
        {
            if (baseMesh.Materials.Count <= 1)
            {
                slotIdx = baseMesh.Materials.Count;
                baseMesh.Materials.Add(new EditableMaterial());
            }
            else
            {
                slotIdx = baseMesh.Materials.Count - 1;
            }
        }
        ApplyOutlineProps(baseMesh.Materials[slotIdx]);
        baseMesh.SourceFilePath = param.FilePath ?? string.Empty;

        var mod = stack.Items[idx];
        mod.SolidifyThickness = MathF.Max(MathF.Abs(mod.SolidifyThickness), 0.03f);
        mod.SolidifyOffset = 1.0f;
        mod.SolidifyFlipNormals = true;
        mod.SolidifyMaterialOffset = slotIdx;

        _mutatingModifierData = true;
        try
        {
            param.EmbeddedMeshData = baseMesh.Serialize();
            param.ModifierStackData = stack.Serialize();
        }
        finally
        {
            _mutatingModifierData = false;
        }

        _undoRedoManager?.Record();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        NotifyModifierStateChanged();
        ModifiersChanged?.Invoke();
        GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
        MarkDirty();
        return true;
    }

    private Modifiers.SceneModifierContext? BuildSceneModifierContextFromSnapshot(out int selfLayer, out Matrix4x4 selfWorld)
    {
        selfLayer = -1;
        selfWorld = Matrix4x4.Identity;
        var selfItem = ModifierTargetItem;
        if (selfItem != null) selfLayer = selfItem.Layer;
        if (_snapshot == null) return null;

        var ctx = new Modifiers.SceneModifierContext();
        for (int i = 0; i < _snapshot.Items.Count; i++)
        {
            var entry = _snapshot.Items[i];
            if (entry.Kind != ViewportItemKind.BuiltInModel || entry.ModelSpec == null) continue;

            var effDesc = Manipulator.GetEffectiveDrawDescription(entry);
            var sp = entry.ModelSpec;
            Vector3 lScale = sp.LocalScale;
            Vector3 lRot = sp.LocalRotationDeg;
            if (Manipulator.GetLiveOverride(entry.Item) is { } ov)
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
            Matrix4x4 world = DepthSortRenderer.BuildObjModelMatrix(new RenderItem { DrawDescription = effDesc, Srv = null, UseBlenderAxis = entry.UsesBlenderAxis, CenterPoint3D = entry.CenterPoint3D }, dummy);
            if (ReferenceEquals(entry.Item, selfItem))
                selfWorld = world;

            bool isEdit = EditSession.IsActive && ReferenceEquals(EditSession.TargetItem, entry.Item);
            if (isEdit)
            {
                ctx.RegisterTarget(new Modifiers.SceneModifierTarget
                {
                    Layer = entry.Layer,
                    DisplayName = entry.DisplayName,
                    BaseKey = $"edit:{entry.Item.GetHashCode()}",
                    ModelToWorld = EditSession.ModelToWorld,
                    UnitPixelScale = MathF.Max(1e-4f, sp.NormalizeSize ? 200f * sp.ModelScale : sp.UnitScale),
                    ResolveBaseMesh = () => EditSession.Mesh.Clone(),
                    ModifierStackData = Modifiers.MeshModifierStack.MergeSerialized(EditSession.Modifiers.Serialize(), sp.AnimatedModifierStackData),
                });
            }
            else
            {
                var lp = entry.Item is ShapeItem si ? si.ShapeParameter as Model3D.ID3DModelTransformParameter : null;
                string emb = lp?.EmbeddedMeshData ?? sp.EmbeddedMeshData;
                string modData = ViewportModelSpec.ResolveLiveModifierStackData(entry);
                ctx.RegisterTarget(new Modifiers.SceneModifierTarget
                {
                    Layer = entry.Layer,
                    DisplayName = entry.DisplayName,
                    BaseKey = !string.IsNullOrWhiteSpace(emb) ? $"emb:{emb.GetHashCode(StringComparison.Ordinal)}" : sp.ProceduralCacheKey,
                    ModelToWorld = world,
                    UnitPixelScale = MathF.Max(1e-4f, sp.NormalizeSize ? 200f * sp.ModelScale : sp.UnitScale),
                    ResolveBaseMesh = () => ModelGpuCache.GetOrLoadBaseEditableMesh(emb, sp.FilePath, sp.ProceduralMeshFactory, out _),
                    ModifierStackData = modData,
                });
            }
        }
        return ctx;
    }

    private void WriteObjectModifierStack(Model3D.ID3DModelTransformParameter param, Modifiers.MeshModifierStack stack, bool recordUndo)
    {
        _mutatingModifierData = true;
        try
        {
            param.ModifierStackData = stack.Serialize();
        }
        finally
        {
            _mutatingModifierData = false;
        }
        if (recordUndo) _undoRedoManager?.Record();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
    }

    private void SyncWatchedModifierParam()
    {
        var cur = ModifierTargetParameter;
        if (ReferenceEquals(_watchedModifierParam, cur)) return;
        if (_watchedModifierParam is INotifyPropertyChanged oldNpc)
            oldNpc.PropertyChanged -= OnWatchedModifierParamChanged;
        _watchedModifierParam = cur;
        if (_watchedModifierParam is INotifyPropertyChanged newNpc)
            newNpc.PropertyChanged += OnWatchedModifierParamChanged;
    }

    private void OnWatchedModifierParamChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || _mutatingModifierData || EditSession.IsActive) return;
        if (e.PropertyName is nameof(D3DModelShapeParameter.VmdFilePath)
            or nameof(D3DModelShapeParameter.VmdApplyMorphs)
            or nameof(D3DModelShapeParameter.VmdLoop)
            or nameof(D3DModelShapeParameter.BonePoseTimelineData)
            or nameof(D3DModelShapeParameter.BoneTracks)
            or nameof(D3DModelShapeParameter.CustomRigData)
            or nameof(Model3D.ID3DModelTransformParameter.FilePath))
        {
            if (!_mutatingRigData)
            {
                void RefreshRig()
                {
                    if (_disposed || _mutatingRigData) return;
                    RigDataChanged?.Invoke();
                    BonePoseChanged?.Invoke();
                    MarkDirty();
                }
                if (Application.Current?.Dispatcher is { } rDisp && !rDisp.CheckAccess())
                    rDisp.BeginInvoke(RefreshRig);
                else
                    RefreshRig();
            }
        }

        if (e.PropertyName is nameof(Model3D.ID3DModelTransformParameter.ModifierStackData)
            or nameof(D3DPrimitiveShapeParameter.ShapeKind)
            or nameof(Model3D.ID3DModelTransformParameter.FilePath))
        {
            void Refresh()
            {
                if (_disposed || EditSession.IsActive) return;
                NotifyModifierStateChanged();
                ModifiersChanged?.Invoke();
                GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
                MarkDirty();
            }
            var disp = Application.Current?.Dispatcher;
            if (disp != null && !disp.CheckAccess())
                disp.BeginInvoke(DispatcherPriority.Render, new Action(Refresh));
            else
                Refresh();
        }
    }

    private void NotifyModifierStateChanged()
    {
        OnPropertyChanged(nameof(HasModifierTarget));
        OnPropertyChanged(nameof(ModifierTargetName));
        OnPropertyChanged(nameof(ModifierCount));
        OnPropertyChanged(nameof(ModifierButtonLabel));
        OnPropertyChanged(nameof(IsLayoutModifierPanelVisible));
        OnPropertyChanged(nameof(HasGeometryNodesTarget));
        OnPropertyChanged(nameof(IsGeometryNodesTargetMissing));
        OnPropertyChanged(nameof(GeometryNodesTargetName));
        OnPropertyChanged(nameof(HasActiveGeometryNodesModifier));
        OnPropertyChanged(nameof(IsGeometryNodesModifierMissing));
    }

    public Modifiers.MeshModifierItem? GetActiveGeometryNodesModifier()
    {
        if (!HasModifierTarget) return null;
        var stack = GetCurrentModifierStack();
        return stack.Items.FirstOrDefault(m => m.Type == Modifiers.MeshModifierType.GeometryNodes && m.Enabled)
            ?? stack.Items.FirstOrDefault(m => m.Type == Modifiers.MeshModifierType.GeometryNodes);
    }

    public Modifiers.MeshModifierItem? EnsureGeometryNodesModifier()
    {
        var existing = GetActiveGeometryNodesModifier();
        if (existing != null) return existing;
        return AddModifier(Modifiers.MeshModifierType.GeometryNodes);
    }

    public bool MutateActiveGeometryNodeGraph(
        Action<GeometryNodes.GeometryNodeGraph> mutate,
        bool recordUndo = true,
        string? coalesceTag = null)
    {
        var mod = GetActiveGeometryNodesModifier() ?? EnsureGeometryNodesModifier();
        if (mod == null) return false;

        bool ok = MutateModifier(mod.Id, item =>
        {
            GeometryNodes.GeometryNodeGraph.TryDeserialize(item.GeometryNodesJson, out var graph);
            mutate(graph);
            item.GeometryNodesJson = graph.Serialize();
        }, coalesceTag: coalesceTag, commitUndoRecord: recordUndo);

        if (ok)
        {
            NotifyModifierStateChanged();
            ModifiersChanged?.Invoke();
            GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
        }
        return ok;
    }

    public void CommitGeometryNodesUndo() => CommitModifierUndoRecord();

    public bool ApplyGeometryNodePreset(string presetKey)
    {
        var mod = GetActiveGeometryNodesModifier() ?? EnsureGeometryNodesModifier();
        if (mod == null) return false;

        var presetGraph = GeometryNodes.GeometryNodeGraph.CreatePreset(presetKey);
        string json = presetGraph.Serialize();

        bool ok = MutateModifier(mod.Id, item =>
        {
            item.GeometryNodesJson = json;
        }, coalesceTag: null, commitUndoRecord: true);

        if (ok)
        {
            NotifyModifierStateChanged();
            ModifiersChanged?.Invoke();
            GeometryNodesGraphChanged?.Invoke(this, EventArgs.Empty);
        }
        return ok;
    }

    public bool BakeActiveGeometryNodes()
    {
        var mod = GetActiveGeometryNodesModifier();
        if (mod == null) return false;
        return ApplyModifier(mod.Id);
    }

    #endregion

    #region アウトライナー & シーン管理

    private int ResolveNewItemLength()
    {
        if (_timeline != null)
        {
            for (int i = 0; i < _timeline.SelectedItems.Count; i++)
            {
                if (_timeline.SelectedItems[i] is IVideoItem vi && vi.Length > 0)
                    return vi.Length;
            }
            return Math.Max(60, Math.Max(1, _timeline.VideoInfo.FPS) * 5);
        }
        return 300;
    }

    private int ResolveNewItemTargetLayer()
    {
        if (_timeline != null && _timeline.SelectedItems.Count > 0)
        {
            int maxLayer = -1;
            for (int i = 0; i < _timeline.SelectedItems.Count; i++)
            {
                if (_timeline.SelectedItems[i].Layer > maxLayer)
                    maxLayer = _timeline.SelectedItems[i].Layer;
            }
            if (maxLayer >= 0)
                return Math.Min(Timeline.LayerLimit, maxLayer + 1);
        }
        return 0;
    }

    private void FinalizeTimelineMutation(bool markRenderDirty = true)
    {
        _timeline?.RefreshTimelineLengthAndMaxLayer();
        _undoRedoManager?.Record();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        OutlinerChanged?.Invoke();
        NotifyTransformPanelChanged();
        if (markRenderDirty)
            MarkDirty();
    }

    public bool AddPrimitiveItem(D3DPrimitiveShapeKind kind)
    {
        if (_timeline == null) return false;
        var param = new D3DPrimitiveShapeParameter(null)
        {
            ShapeKind = kind,
        };
        var item = new ShapeItem
        {
            ShapeType2 = typeof(D3DPrimitiveShapePlugin),
            ShapeParameter = param,
            Length = ResolveNewItemLength(),
            Remark = Outliner.OutlinerTreeBuilder.GetPrimitiveDisplayName(kind),
        };
        bool ok = _timeline.TryAddItems(new IItem[] { item }, _timeline.CurrentFrame, ResolveNewItemTargetLayer(), isItemSelectionEnabled: true);
        if (ok)
        {
            StatusText = $"追加: {item.Remark}";
            FinalizeTimelineMutation();
        }
        return ok;
    }

    public bool ImportModelFilesDialog()
    {
        var dlg = new OpenFileDialog
        {
            Title = "3Dモデルを読み込む",
            Multiselect = true,
            Filter = $"3Dモデル ({Model3D.Parsers.ModelParserDispatcher.FileDialogFilter})|{Model3D.Parsers.ModelParserDispatcher.FileDialogFilter}|すべてのファイル (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true || dlg.FileNames.Length == 0)
            return false;
        return AddModelItemsFromPaths(dlg.FileNames) > 0;
    }

    public int AddModelItemsFromPaths(IEnumerable<string> filePaths)
    {
        if (_timeline == null || filePaths == null) return 0;

        var supportedExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pattern in Model3D.Parsers.ModelParserDispatcher.FileDialogFilter.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string ext = pattern.TrimStart('*').Trim();
            if (ext.StartsWith('.')) supportedExts.Add(ext);
        }

        var validPaths = new List<string>();
        foreach (var raw in filePaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string ext = System.IO.Path.GetExtension(raw);
            if (supportedExts.Contains(ext))
                validPaths.Add(raw);
        }
        if (validPaths.Count == 0) return 0;

        int curFrame = _timeline.CurrentFrame;
        int len = ResolveNewItemLength();
        int nextLayer = ResolveNewItemTargetLayer();
        var added = new List<IItem>(validPaths.Count);

        for (int i = 0; i < validPaths.Count; i++)
        {
            string path = validPaths[i];
            var param = new D3DModelShapeParameter(null)
            {
                FilePath = path,
            };
            var item = new ShapeItem
            {
                ShapeType2 = typeof(D3DModelShapePlugin),
                ShapeParameter = param,
                Length = len,
                Remark = System.IO.Path.GetFileNameWithoutExtension(path),
            };
            if (_timeline.TryAddItems(new IItem[] { item }, curFrame, Math.Min(Timeline.LayerLimit, nextLayer), isItemSelectionEnabled: false))
            {
                added.Add(item);
                nextLayer = item.Layer + 1;
            }
        }

        if (added.Count > 0)
        {
            _timeline.SelectItems(added);
            StatusText = added.Count == 1
                ? $"3Dモデル読込: {added[0].Remark}"
                : $"3Dモデル読込: {added.Count} 件";
            FinalizeTimelineMutation();
        }
        return added.Count;
    }

    public bool AddLightItem(Lighting.LightType lightType)
    {
        if (_timeline == null) return false;
        var param = new Lighting.D3DLightShapeParameter(null)
        {
            LightType = lightType,
        };
        var item = new ShapeItem
        {
            ShapeType2 = typeof(Lighting.D3DLightShapePlugin),
            ShapeParameter = param,
            Length = ResolveNewItemLength(),
            Remark = Outliner.OutlinerTreeBuilder.GetLightDisplayName(lightType),
        };
        bool ok = _timeline.TryAddItems(new IItem[] { item }, _timeline.CurrentFrame, ResolveNewItemTargetLayer(), isItemSelectionEnabled: true);
        if (ok)
        {
            StatusText = $"光源追加: {item.Remark}";
            FinalizeTimelineMutation();
        }
        return ok;
    }

    public bool AddEnvironmentItem()
    {
        if (_timeline == null) return false;
        var param = new Lighting.D3DEnvironmentShapeParameter(null);
        var item = new ShapeItem
        {
            ShapeType2 = typeof(Lighting.D3DEnvironmentShapePlugin),
            ShapeParameter = param,
            Length = ResolveNewItemLength(),
            Remark = "D3D11環境",
        };
        bool ok = _timeline.TryAddItems(new IItem[] { item }, _timeline.CurrentFrame, ResolveNewItemTargetLayer(), isItemSelectionEnabled: true);
        if (ok)
        {
            StatusText = "追加: D3D11環境";
            FinalizeTimelineMutation();
        }
        return ok;
    }

    public bool AddGroupControlItem()
    {
        if (_timeline == null) return false;

        int startFrame = _timeline.CurrentFrame;
        int len = ResolveNewItemLength();
        int targetLayer = ResolveNewItemTargetLayer();
        int range = 5;

        var sel = _timeline.SelectedItems;
        if (sel.Count > 0)
        {
            int minFrame = int.MaxValue;
            int maxEnd = int.MinValue;
            int minLayer = int.MaxValue;
            int maxLayer = int.MinValue;
            for (int i = 0; i < sel.Count; i++)
            {
                var s = sel[i];
                if (s.Frame < minFrame) minFrame = s.Frame;
                if (s.Frame + s.Length > maxEnd) maxEnd = s.Frame + s.Length;
                if (s.Layer < minLayer) minLayer = s.Layer;
                if (s.Layer > maxLayer) maxLayer = s.Layer;
            }
            if (minFrame < int.MaxValue && maxEnd > minFrame)
            {
                startFrame = minFrame;
                len = maxEnd - minFrame;
                targetLayer = Math.Max(0, minLayer - 1);
                range = Math.Clamp(Math.Max(3, maxLayer - targetLayer), 1, 999);
            }
        }

        var group = new GroupItem
        {
            Frame = startFrame,
            Length = len,
            GroupRange = range,
            Remark = "グループ",
        };
        bool ok = _timeline.TryAddItems(new IItem[] { group }, startFrame, targetLayer, isItemSelectionEnabled: true);
        if (ok)
        {
            StatusText = $"追加: グループ制御 (範囲 {range})";
            FinalizeTimelineMutation();
        }
        return ok;
    }

    public void SelectOutlinerItem(
        IItem item,
        bool ctrlToggle,
        bool shiftRange,
        IReadOnlyList<IItem>? visibleOrder = null,
        IItem? anchorItem = null)
    {
        if (_timeline == null || item == null) return;

        if (shiftRange && visibleOrder != null && anchorItem != null)
        {
            int aIdx = -1;
            int bIdx = -1;
            for (int i = 0; i < visibleOrder.Count; i++)
            {
                if (ReferenceEquals(visibleOrder[i], anchorItem)) aIdx = i;
                if (ReferenceEquals(visibleOrder[i], item)) bIdx = i;
            }
            if (aIdx >= 0 && bIdx >= 0)
            {
                int lo = Math.Min(aIdx, bIdx);
                int hi = Math.Max(aIdx, bIdx);
                var range = new List<IItem>(hi - lo + 1);
                for (int i = lo; i <= hi; i++)
                    range.Add(visibleOrder[i]);
                _timeline.SelectItems(range);
                OutlinerChanged?.Invoke();
                MarkDirty();
                return;
            }
        }

        if (ctrlToggle)
            _timeline.ToggleSelectionStatus(item);
        else
            _timeline.SelectItem(item);

        ClearSelectedModelPart();
        OutlinerChanged?.Invoke();
        MarkDirty();
    }

    public string GetSelectedModelPartDisplayName()
    {
        if (SelectedModelPartItem is ShapeItem si && si.ShapeParameter is ID3DModelTransformParameter param &&
            !string.IsNullOrEmpty(SelectedModelPartKey))
        {
            ModelPartVisibilityStore.TryDeserialize(param.PartVisibilityData, out var store);
            return store.GetDisplayName(SelectedModelPartKey);
        }
        return SelectedModelPartKey ?? string.Empty;
    }

    public void SelectModelPartInObjectMode(IItem item, string partKey)
    {
        if (_timeline == null || item is not ShapeItem si || si.ShapeParameter is not ID3DModelTransformParameter)
            return;
        if (string.IsNullOrWhiteSpace(partKey)) return;

        PartManipulator.CancelModal();
        PartManipulator.CancelGizmoDrag();
        _timeline.SelectItem(item);
        SelectedModelPartItem = item;
        SelectedModelPartKey = partKey;
        UpdateSelectionStatus();
        OutlinerChanged?.Invoke();
        MarkDirty();
    }

    public void ClearSelectedModelPart()
    {
        if (!HasSelectedModelPart && !PartManipulator.IsModalActive && !PartManipulator.IsGizmoDragging)
            return;
        PartManipulator.CancelModal();
        PartManipulator.CancelGizmoDrag();
        SelectedModelPartItem = null;
        SelectedModelPartKey = null;
        UpdateSelectionStatus();
    }

    public void FocusSelectedModelPart()
    {
        if (SelectedModelPartItem is not IVideoItem vi || string.IsNullOrEmpty(SelectedModelPartKey))
            return;
        if (PartManipulator.TryComputePartWorldObbAndGizmo(
            vi, SelectedModelPartKey, CurrentSnapshot, Manipulator, Camera, Manipulator.Space,
            out var pWorld, out var lMin, out var lMax, out _))
        {
            Vector3 center = Vector3.Transform(0.5f * (lMin + lMax), pWorld);
            Vector3 c0 = Vector3.Transform(lMin, pWorld);
            Vector3 c1 = Vector3.Transform(lMax, pWorld);
            float radius = MathF.Max(20f, Vector3.Distance(c0, c1) * 0.5f);
            Camera.FocusOn(center, radius);
            MarkDirty();
        }
    }

    public void ResetSelectedModelPartTransform(bool resetPos, bool resetRot, bool resetScale)
    {
        if (SelectedModelPartItem is not ShapeItem si || si.ShapeParameter is not ID3DModelTransformParameter param ||
            string.IsNullOrEmpty(SelectedModelPartKey))
            return;
        if (ViewportPartManipulator.ResetPartTransform(param, SelectedModelPartKey, resetPos, resetRot, resetScale, out _, out _))
        {
            CommitPartTransformUndo();
        }
    }

    public void CommitPartTransformUndo()
    {
        _undoRedoManager?.Record();
        DepthSortVideoPlayerPatch.SetTimelineChanged();
        UpdateSelectionStatus();
        OutlinerChanged?.Invoke();
        MarkDirty();
    }

    public void FocusOutlinerItem(IItem item)
    {
        if (_timeline == null || item == null) return;
        if (item.Frame > _timeline.CurrentFrame || _timeline.CurrentFrame >= item.Frame + item.Length)
        {
            _timeline.CurrentFrame = item.Frame;
        }
        if (!_timeline.SelectedItems.Contains(item))
        {
            _timeline.SelectItem(item);
        }
        FocusSelected();
        OutlinerChanged?.Invoke();
        MarkDirty();
    }

    public void ToggleItemHidden(IItem item)
    {
        if (item == null) return;
        item.IsHidden = !item.IsHidden;
        FinalizeTimelineMutation();
    }

    public void HideSelectedItems()
    {
        if (_timeline == null) return;
        bool changed = false;
        foreach (var item in _timeline.SelectedItems)
        {
            if (item is IVideoItem && !item.IsLocked && !item.IsHidden)
            {
                item.IsHidden = true;
                changed = true;
            }
        }
        if (changed) FinalizeTimelineMutation();
    }

    public void IsolateSelectedItems()
    {
        if (_timeline == null) return;
        int curFrame = _timeline.CurrentFrame;
        var selSet = new HashSet<IItem>(_timeline.SelectedItems);
        if (selSet.Count == 0) return;

        bool changed = false;
        foreach (var item in _timeline.Items)
        {
            if (item is not IVideoItem) continue;
            bool inFrame = item.Frame <= curFrame && curFrame < item.Frame + item.Length;
            if (!inFrame) continue;
            if (item is GroupItem) continue;
            if (item is ShapeItem si && si.ShapeParameter is Lighting.D3DEnvironmentShapeParameter) continue;
            if (item.IsLocked) continue;

            if (selSet.Contains(item))
            {
                if (item.IsHidden) { item.IsHidden = false; changed = true; }
            }
            else if (!item.IsHidden)
            {
                item.IsHidden = true;
                changed = true;
            }
        }
        if (changed) FinalizeTimelineMutation();
    }

    public void UnhideAllCurrentFrameItems()
    {
        if (_timeline == null) return;
        int curFrame = _timeline.CurrentFrame;
        bool changed = false;
        foreach (var item in _timeline.Items)
        {
            if (item is not IVideoItem) continue;
            bool inFrame = item.Frame <= curFrame && curFrame < item.Frame + item.Length;
            if (inFrame && item.IsHidden)
            {
                item.IsHidden = false;
                changed = true;
            }
        }
        if (changed) FinalizeTimelineMutation();
    }

    public void ToggleItemLocked(IItem item)
    {
        if (item == null) return;
        item.IsLocked = !item.IsLocked;
        FinalizeTimelineMutation(markRenderDirty: false);
    }

    public void ToggleItemDisableLighting(IItem item)
    {
        if (item is not IVideoItem vi) return;
        bool next = !DepthSortRendererPatch.IsLightingDisabledForItem(vi);
        DepthSortRendererPatch.SetLightingDisabledForItem(vi, next);
        FinalizeTimelineMutation();
    }

    public void RenameItem(IItem item, string newName)
    {
        if (item == null) return;
        string trimmed = (newName ?? string.Empty).Trim();
        if (string.Equals(item.Remark ?? string.Empty, trimmed, StringComparison.Ordinal))
            return;
        item.Remark = trimmed;
        FinalizeTimelineMutation(markRenderDirty: false);
    }

    public int DuplicateSelectedItems()
    {
        if (_timeline == null || _timeline.SelectedItems.IsEmpty) return 0;
        var src = _timeline.SelectedItems.ToArray();
        var clones = new IItem[src.Length];
        int minFrame = int.MaxValue;
        int maxLayer = 0;
        for (int i = 0; i < src.Length; i++)
        {
            clones[i] = src[i].GetClone();
            if (src[i].Frame < minFrame) minFrame = src[i].Frame;
            if (src[i].Layer > maxLayer) maxLayer = src[i].Layer;
        }
        if (minFrame == int.MaxValue) minFrame = _timeline.CurrentFrame;
        int targetLayer = Math.Min(Timeline.LayerLimit, maxLayer + 1);
        if (_timeline.TryAddItems(clones, minFrame, targetLayer, isItemSelectionEnabled: true))
        {
            StatusText = $"複製: {clones.Length} 件";
            FinalizeTimelineMutation();
            return clones.Length;
        }
        return 0;
    }

    public int DeleteItemsFromOutliner(IEnumerable<IItem> items)
    {
        if (_timeline == null || items == null) return 0;
        var toDelete = items.Where(i => i != null && !i.IsLocked).Distinct().ToList();
        if (toDelete.Count == 0) return 0;

        if (EditSession.IsActive && EditSession.TargetItem != null && toDelete.Contains(EditSession.TargetItem))
        {
            if (_isModelEditMode) IsModelEditMode = false;
            else EditSession.Exit(commitChanges: false);
        }

        _timeline.DeleteItems(toDelete);
        StatusText = $"削除: {toDelete.Count} 件";
        FinalizeTimelineMutation();
        return toDelete.Count;
    }

    public bool MoveItemLayer(IItem item, int deltaLayer)
    {
        if (_timeline == null || item == null || item.IsLocked || deltaLayer == 0) return false;
        int step = Math.Sign(deltaLayer);
        int candidate = item.Layer + deltaLayer;
        int end = item.Frame + item.Length;

        while (candidate >= 0 && candidate <= Timeline.LayerLimit)
        {
            bool collides = false;
            for (int i = 0; i < _timeline.Items.Count; i++)
            {
                var other = _timeline.Items[i];
                if (ReferenceEquals(other, item)) continue;
                if (other.Layer != candidate) continue;
                if (other.Frame < end && item.Frame < other.Frame + other.Length)
                {
                    collides = true;
                    break;
                }
            }
            if (!collides)
            {
                item.Layer = candidate;
                FinalizeTimelineMutation();
                return true;
            }
            candidate += step;
        }
        return false;
    }

    public void SelectAllCurrentFrameItems()
    {
        if (_timeline == null) return;
        int curFrame = _timeline.CurrentFrame;
        var list = new List<IItem>();
        for (int i = 0; i < _timeline.Items.Count; i++)
        {
            var it = _timeline.Items[i];
            if (it is IVideoItem && it.Frame <= curFrame && curFrame < it.Frame + it.Length)
                list.Add(it);
        }
        _timeline.SelectItems(list);
        OutlinerChanged?.Invoke();
        MarkDirty();
    }

    public void ClearSelection()
    {
        if (_timeline == null) return;
        _timeline.SelectedItems = ImmutableList<IItem>.Empty;
        OutlinerChanged?.Invoke();
        MarkDirty();
    }

    public void OpenPanelForItem(IItem item, string panelKind)
    {
        if (_timeline == null || item == null) return;
        _timeline.SelectItem(item);
        switch (panelKind)
        {
            case "Edit":
                ActiveWorkspaceTab = ViewportWorkspaceTab.Layout;
                IsModelEditMode = true;
                break;
            case "Transform":
                ActiveWorkspaceTab = ViewportWorkspaceTab.Layout;
                IsTransformPanelOpen = true;
                break;
            case "Modifier":
                ActiveWorkspaceTab = ViewportWorkspaceTab.Layout;
                IsModifierPanelOpen = true;
                break;
            case "Material":
                ActiveWorkspaceTab = ViewportWorkspaceTab.Layout;
                IsMaterialPanelOpen = true;
                break;
            case "Rig":
                ActiveWorkspaceTab = ViewportWorkspaceTab.RigAnim;
                break;
        }
        OutlinerChanged?.Invoke();
        MarkDirty();
    }

    // ── サブパーツ管理 & 複数オブジェクト統合 (Ctrl+J) ──

    private static string GetEditablePrimitiveLabel(EditablePrimitiveType type) => type switch
    {
        EditablePrimitiveType.Cube => "立方体",
        EditablePrimitiveType.UvSphere => "UV球",
        EditablePrimitiveType.IcoSphere => "ICO球",
        EditablePrimitiveType.Plane => "平面",
        EditablePrimitiveType.Circle => "円",
        EditablePrimitiveType.Cylinder => "円柱",
        EditablePrimitiveType.Cone => "円錐",
        EditablePrimitiveType.Torus => "トーラス",
        _ => type.ToString(),
    };

    private string GetDefaultItemDisplayName(IItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.Remark))
            return item.Remark.Trim();
        if (item is ShapeItem si)
        {
            if (si.ShapeParameter is D3DModelShapeParameter mp && !string.IsNullOrWhiteSpace(mp.FilePath))
                return System.IO.Path.GetFileNameWithoutExtension(mp.FilePath);
            if (si.ShapeParameter is D3DPrimitiveShapeParameter pp)
                return Outliner.OutlinerTreeBuilder.GetPrimitiveDisplayName(pp.ShapeKind);
        }
        return "Part";
    }

    private EditableMesh? ResolveEditableMeshForParameter(ID3DModelTransformParameter param, string fallbackPartName)
    {
        Func<EditableMesh>? procFactory = null;
        if (param is D3DPrimitiveShapeParameter primParam && string.IsNullOrWhiteSpace(param.EmbeddedMeshData))
            procFactory = () => primParam.CreateDefaultEditableMesh();

        var mesh = ModelGpuCache.GetOrLoadBaseEditableMesh(
            param.EmbeddedMeshData, param.FilePath, procFactory, out _);
        if (mesh == null) return null;

        if (!mesh.HasRefBounds)
            mesh.CaptureRefBoundsFromCurrentGeometry();
        if (mesh.Parts.Count == 0)
            mesh.Parts.Add(new EditablePart { Name = string.IsNullOrWhiteSpace(fallbackPartName) ? "Base" : fallbackPartName });
        if (string.IsNullOrWhiteSpace(mesh.SourceFilePath) && !string.IsNullOrWhiteSpace(param.FilePath))
            mesh.SourceFilePath = param.FilePath;
        return mesh;
    }

    private Matrix4x4 ResolveWorldMatrixForModelItem(IVideoItem item, ID3DModelTransformParameter param, EditableMesh mesh)
    {
        if (_snapshot != null)
        {
            for (int i = 0; i < _snapshot.Items.Count; i++)
            {
                var entry = _snapshot.Items[i];
                if (entry.Kind != ViewportItemKind.BuiltInModel || entry.ModelSpec == null) continue;
                if (!ReferenceEquals(entry.Item, item)) continue;

                var effDesc = Manipulator.GetEffectiveDrawDescription(entry);
                var sp = entry.ModelSpec;
                Vector3 lScale = sp.LocalScale;
                Vector3 lRot = sp.LocalRotationDeg;
                if (Manipulator.GetLiveOverride(entry.Item) is { } ov)
                {
                    lScale = ViewportManipulator.ComputeEffectiveLocalScale(sp, ov);
                    lRot = ov.ModelLocalRotDeg ?? sp.LocalRotationDeg;
                }
                var dummySnap = new ObjModelData
                {
                    VertexBuffer = null!,
                    IndexBuffer = null!,
                    Parts = Array.Empty<ObjPartRenderInfo>(),
                    BoundsMin = sp.BoundsMin,
                    BoundsMax = sp.BoundsMax,
                    HasRefBounds = sp.HasRefBounds,
                    RefBoundsMin = sp.RefBoundsMin,
                    RefBoundsMax = sp.RefBoundsMax,
                    ModelCenter = sp.ModelCenter,
                    ModelScale = sp.ModelScale,
                    NormalizeSize = sp.NormalizeSize,
                    GroundToOrigin = sp.GroundToOrigin,
                    UnitScale = sp.UnitScale,
                    LocalScale = lScale,
                    LocalRotationDeg = lRot,
                };
                return DepthSortRenderer.BuildObjModelMatrix(new RenderItem
                {
                    DrawDescription = effDesc,
                    Srv = null,
                    UseBlenderAxis = entry.UsesBlenderAxis,
                    CenterPoint3D = entry.CenterPoint3D,
                }, dummySnap);
            }
        }

        // Fallback (headless / before first viewport snapshot)
        long curFrame = _timeline?.CurrentFrame ?? item.Frame;
        long itemFrame = Math.Max(0L, curFrame - item.Frame);
        long itemLen = Math.Max(1L, item.Length);
        int fps = Math.Max(1, _timeline?.VideoInfo.FPS ?? 60);

        float x = (float)item.X.GetValue(itemFrame, itemLen, fps);
        float y = (float)item.Y.GetValue(itemFrame, itemLen, fps);
        float z = (float)item.Z.GetValue(itemFrame, itemLen, fps);
        float zoom = (float)item.Zoom.GetValue(itemFrame, itemLen, fps) / 100f;
        float rotZ = (float)item.Rotation.GetValue(itemFrame, itemLen, fps);
        float rotX = 0f, rotY = 0f;
        if (item.VideoEffects != null)
        {
            for (int ei = item.VideoEffects.Count - 1; ei >= 0; ei--)
            {
                if (item.VideoEffects[ei] is YukkuriMovieMaker.Project.Effects.RotateEffect re && re.IsEnabled)
                {
                    rotX = (float)re.X.GetValue(itemFrame, itemLen, fps);
                    rotY = (float)re.Y.GetValue(itemFrame, itemLen, fps);
                    rotZ += (float)re.Z.GetValue(itemFrame, itemLen, fps);
                    break;
                }
            }
        }

        float unitScale = (float)param.UnitScale.GetValue(itemFrame, itemLen, fps);
        float master = (float)param.ModelScale.GetValue(itemFrame, itemLen, fps) / 100f;
        Vector3 lScaleFb = new(
            (float)param.ScaleX.GetValue(itemFrame, itemLen, fps) / 100f * master,
            (float)param.ScaleY.GetValue(itemFrame, itemLen, fps) / 100f * master,
            (float)param.ScaleZ.GetValue(itemFrame, itemLen, fps) / 100f * master);
        Vector3 lRotFb = new(
            (float)param.LocalRotX.GetValue(itemFrame, itemLen, fps),
            (float)param.LocalRotY.GetValue(itemFrame, itemLen, fps),
            (float)param.LocalRotZ.GetValue(itemFrame, itemLen, fps));

        mesh.ComputeCurrentBounds(out var bMin, out var bMax, out var bCenter, out float bScale);
        var dummyFb = new ObjModelData
        {
            VertexBuffer = null!,
            IndexBuffer = null!,
            Parts = Array.Empty<ObjPartRenderInfo>(),
            BoundsMin = bMin,
            BoundsMax = bMax,
            HasRefBounds = mesh.HasRefBounds,
            RefBoundsMin = mesh.RefBoundsMin,
            RefBoundsMax = mesh.RefBoundsMax,
            ModelCenter = mesh.HasRefBounds ? mesh.RefCenter : bCenter,
            ModelScale = mesh.HasRefBounds ? mesh.RefScale : bScale,
            NormalizeSize = param.NormalizeSize,
            GroundToOrigin = param.GroundToOrigin,
            UnitScale = unitScale,
            LocalScale = lScaleFb,
            LocalRotationDeg = lRotFb,
        };
        var dd = new YukkuriMovieMaker.Player.Video.DrawDescription(
            new Vector3(x, y, z),
            Vector2.Zero,
            new Vector2(zoom, zoom),
            new Vector3(rotX, rotY, rotZ),
            Matrix4x4.Identity,
            default,
            1.0,
            false,
            ImmutableList<YukkuriMovieMaker.Player.Video.VideoEffectController>.Empty);
        return DepthSortRenderer.BuildObjModelMatrix(new RenderItem
        {
            DrawDescription = dd,
            Srv = null,
            UseBlenderAxis = UseBlenderAxis,
        }, dummyFb);
    }

    public bool CanJoinSelectedModels()
    {
        if (_timeline == null) return false;
        int count = 0;
        var sel = _timeline.SelectedItems;
        for (int i = 0; i < sel.Count; i++)
        {
            if (sel[i] is ShapeItem si && !si.IsLocked && si.ShapeParameter is ID3DModelTransformParameter)
            {
                count++;
                if (count >= 2) return true;
            }
        }
        return false;
    }

    public bool JoinSelectedModels()
    {
        if (_timeline == null) return false;
        var targets = new List<(ShapeItem Item, ID3DModelTransformParameter Param)>();
        var sel = _timeline.SelectedItems;
        for (int i = 0; i < sel.Count; i++)
        {
            if (sel[i] is ShapeItem si && !si.IsLocked && si.ShapeParameter is ID3DModelTransformParameter mp)
                targets.Add((si, mp));
        }
        if (targets.Count < 2) return false;

        if (EditSession.IsActive)
        {
            if (_isModelEditMode) IsModelEditMode = false;
            else EditSession.Exit(commitChanges: true);
        }

        var (dstItem, dstParam) = targets[0];
        string dstName = GetDefaultItemDisplayName(dstItem);
        var dstMesh = ResolveEditableMeshForParameter(dstParam, dstName);
        if (dstMesh == null) return false;

        Matrix4x4 dstWorld = ResolveWorldMatrixForModelItem(dstItem, dstParam, dstMesh);
        if (!Matrix4x4.Invert(dstWorld, out var invDstWorld))
            invDstWorld = Matrix4x4.Identity;

        // Bake any enabled modifiers on the target mesh before merging so relative coordinates stay exact
        if (Modifiers.MeshModifierStack.HasAnyEnabledModifiers(dstParam.ModifierStackData) &&
            Modifiers.MeshModifierStack.TryDeserialize(dstParam.ModifierStackData, out var dstStack))
        {
            var prevBlDst = BlenderAxisContext.PushScope(UseBlenderAxis, isMainTimeline: false);
            try { dstMesh = Modifiers.MeshModifierEvaluator.Evaluate(dstMesh, dstStack, null, dstItem.Layer, dstWorld); }
            finally { BlenderAxisContext.PopScope(prevBlDst); }
            if (!dstMesh.HasRefBounds) dstMesh.CaptureRefBoundsFromCurrentGeometry();
            if (dstMesh.Parts.Count == 0) dstMesh.Parts.Add(new EditablePart { Name = dstName });
            dstParam.ModifierStackData = string.Empty;
        }

        // Tag existing target materials with their source file path so textures remain valid after joining
        if (!string.IsNullOrWhiteSpace(dstParam.FilePath))
        {
            for (int mi = 0; mi < dstMesh.Materials.Count; mi++)
            {
                if (string.IsNullOrWhiteSpace(dstMesh.Materials[mi].SourceFilePath))
                    dstMesh.Materials[mi].SourceFilePath = dstParam.FilePath;
            }
        }

        var toDelete = new List<IItem>(targets.Count - 1);
        for (int i = 1; i < targets.Count; i++)
        {
            var (srcItem, srcParam) = targets[i];
            string srcName = GetDefaultItemDisplayName(srcItem);
            var srcMesh = ResolveEditableMeshForParameter(srcParam, srcName);
            if (srcMesh == null) continue;

            Matrix4x4 srcWorld = ResolveWorldMatrixForModelItem(srcItem, srcParam, srcMesh);
            if (Modifiers.MeshModifierStack.HasAnyEnabledModifiers(srcParam.ModifierStackData) &&
                Modifiers.MeshModifierStack.TryDeserialize(srcParam.ModifierStackData, out var srcStack))
            {
                var prevBlSrc = BlenderAxisContext.PushScope(UseBlenderAxis, isMainTimeline: false);
                try { srcMesh = Modifiers.MeshModifierEvaluator.Evaluate(srcMesh, srcStack, null, srcItem.Layer, srcWorld); }
                finally { BlenderAxisContext.PopScope(prevBlSrc); }
            }

            Matrix4x4 relMat = srcWorld * invDstWorld;
            dstMesh.MergeFrom(srcMesh, relMat, srcName, srcParam.FilePath);
            toDelete.Add(srcItem);
        }

        if (toDelete.Count == 0) return false;

        _mutatingModifierData = true;
        try
        {
            dstParam.EmbeddedMeshData = dstMesh.Serialize();
        }
        finally
        {
            _mutatingModifierData = false;
        }

        _timeline.DeleteItems(toDelete);
        _timeline.SelectItem(dstItem);
        StatusText = $"統合完了: {toDelete.Count + 1} オブジェクト → {dstName}";
        FinalizeTimelineMutation();
        return true;
    }

    internal bool AddSubPartPrimitiveToItem(IItem item, EditablePrimitiveType primType, string? customName = null)
    {
        if (item is not ShapeItem si || si.IsLocked || si.ShapeParameter is not ID3DModelTransformParameter param)
            return false;

        if (EditSession.IsActive && ReferenceEquals(EditSession.TargetItem, item))
        {
            EditSession.Exit(commitChanges: true);
            if (_isModelEditMode) _isModelEditMode = false;
        }

        string ownerName = GetDefaultItemDisplayName(item);
        var mesh = ResolveEditableMeshForParameter(param, ownerName);
        if (mesh == null) return false;

        float size = mesh.HasRefBounds && mesh.RefScale > 1e-5f
            ? Math.Clamp(0.55f / mesh.RefScale, 0.05f, 1000f)
            : 0.6f;
        Vector3 center = mesh.HasRefBounds ? mesh.RefCenter : Vector3.Zero;
        string partName = !string.IsNullOrWhiteSpace(customName)
            ? customName.Trim()
            : GetEditablePrimitiveLabel(primType);

        int newMatIdx = mesh.Materials.Count;
        mesh.Materials.Add(new EditableMaterial
        {
            Name = partName,
            BaseColor = Vector4.One,
            Roughness = 0.5f,
            SourcePartIndex = -1,
        });
        mesh.AddPrimitiveAsPart(primType, partName, size, center, newMatIdx);

        _mutatingModifierData = true;
        try
        {
            param.EmbeddedMeshData = mesh.Serialize();
        }
        finally
        {
            _mutatingModifierData = false;
        }

        StatusText = $"サブパーツ追加: {partName}";
        FinalizeTimelineMutation();
        return true;
    }

    public bool CreatePartFromEditSelection(string baseName = "パーツ")
    {
        if (!IsModelEditMode || !EditSession.IsActive) return false;
        string? created = EditSession.CreatePartFromSelectedFaces(baseName);
        if (string.IsNullOrEmpty(created)) return false;
        StatusText = $"パーツ作成: {created}";
        OutlinerChanged?.Invoke();
        MarkDirty();
        return true;
    }

    public void ToggleModelPartHidden(IItem item, string partKey)
    {
        if (item is not ShapeItem si || si.ShapeParameter is not ID3DModelTransformParameter param)
            return;
        if (string.IsNullOrWhiteSpace(partKey)) return;

        ModelPartVisibilityStore.TryDeserialize(param.PartVisibilityData, out var store);
        store.SetHidden(partKey, !store.IsHidden(partKey));
        param.PartVisibilityData = store.Serialize();
        FinalizeTimelineMutation();
    }

    public void RenameModelPart(IItem item, string partKey, string newName)
    {
        if (item is not ShapeItem si || si.ShapeParameter is not ID3DModelTransformParameter param)
            return;
        string trimmed = (newName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(partKey) || trimmed.Length == 0) return;

        if (!string.IsNullOrWhiteSpace(param.EmbeddedMeshData) &&
            EditableMesh.TryDeserialize(param.EmbeddedMeshData, out var mesh) &&
            mesh != null)
        {
            int pIdx = mesh.FindPartIndex(partKey);
            if (pIdx >= 0 && mesh.RenamePart(pIdx, trimmed))
            {
                string actualNewName = mesh.Parts[pIdx].Name;
                if (!string.IsNullOrWhiteSpace(param.PartVisibilityData) &&
                    ModelPartVisibilityStore.TryDeserialize(param.PartVisibilityData, out var vStore))
                {
                    if (vStore.IsHidden(partKey))
                    {
                        vStore.SetHidden(partKey, false);
                        vStore.SetHidden(actualNewName, true);
                    }
                    vStore.RenamedParts.Remove(partKey);
                    param.PartVisibilityData = vStore.Serialize();
                }

                _mutatingModifierData = true;
                try
                {
                    param.EmbeddedMeshData = mesh.Serialize();
                }
                finally
                {
                    _mutatingModifierData = false;
                }
                FinalizeTimelineMutation(markRenderDirty: false);
                return;
            }
        }

        ModelPartVisibilityStore.TryDeserialize(param.PartVisibilityData, out var store);
        store.Rename(partKey, trimmed);
        param.PartVisibilityData = store.Serialize();
        FinalizeTimelineMutation(markRenderDirty: false);
    }

    public bool SelectModelPartInEditMode(IItem item, string partKey)
    {
        if (_timeline == null || item is not ShapeItem si || si.ShapeParameter is not ID3DModelTransformParameter)
            return false;

        _timeline.SelectItem(item);
        ActiveWorkspaceTab = ViewportWorkspaceTab.Layout;
        IsModelEditMode = true;
        if (!EditSession.IsActive) return false;

        CurrentMeshSelectMode = MeshSelectMode.Face;
        int count = EditSession.SelectFacesByPartKey(partKey);
        StatusText = count > 0
            ? $"パーツ選択: {partKey} ({count}面)"
            : $"パーツ '{partKey}' の面が見つかりません";
        OutlinerChanged?.Invoke();
        MarkDirty();
        return count > 0;
    }

    public bool SeparateModelPartToNewItem(IItem item, string partKey)
    {
        if (_timeline == null || item is not ShapeItem si || si.IsLocked || si.ShapeParameter is not ID3DModelTransformParameter param)
            return false;

        if (EditSession.IsActive && ReferenceEquals(EditSession.TargetItem, item))
        {
            EditSession.Exit(commitChanges: true);
            if (_isModelEditMode) _isModelEditMode = false;
        }

        string ownerName = GetDefaultItemDisplayName(item);
        var mesh = ResolveEditableMeshForParameter(param, ownerName);
        if (mesh == null || mesh.Parts.Count <= 1) return false;

        int pIdx = mesh.FindPartIndex(partKey);
        if (pIdx < 0) return false;

        var extracted = mesh.ExtractPartAsMesh(pIdx);
        if (extracted == null) return false;
        if (!mesh.RemovePart(pIdx)) return false;

        var cloneItem = (ShapeItem)si.GetClone();
        if (cloneItem.ShapeParameter is ID3DModelTransformParameter cloneParam)
        {
            cloneParam.EmbeddedMeshData = extracted.Serialize();
            cloneParam.ModifierStackData = string.Empty;
            cloneParam.PartVisibilityData = string.Empty;
        }
        ModelPartVisibilityStore.TryDeserialize(param.PartVisibilityData, out var vStore);
        string sepDisplay = vStore.GetDisplayName(partKey);
        vStore.SetHidden(partKey, false);
        vStore.RenamedParts.Remove(partKey);
        cloneItem.Remark = sepDisplay;

        _mutatingModifierData = true;
        try
        {
            param.EmbeddedMeshData = mesh.Serialize();
            param.PartVisibilityData = vStore.Serialize();
        }
        finally
        {
            _mutatingModifierData = false;
        }

        int targetLayer = Math.Min(Timeline.LayerLimit, item.Layer + 1);
        bool ok = _timeline.TryAddItems(new IItem[] { cloneItem }, item.Frame, targetLayer, isItemSelectionEnabled: true);
        if (ok)
        {
            StatusText = $"パーツ分離: {sepDisplay}";
            FinalizeTimelineMutation();
        }
        return ok;
    }

    public bool DeleteModelPart(IItem item, string partKey)
    {
        if (item is not ShapeItem si || si.IsLocked || si.ShapeParameter is not ID3DModelTransformParameter param)
            return false;

        if (EditSession.IsActive && ReferenceEquals(EditSession.TargetItem, item))
        {
            EditSession.Exit(commitChanges: true);
            if (_isModelEditMode) _isModelEditMode = false;
        }

        string ownerName = GetDefaultItemDisplayName(item);
        var mesh = ResolveEditableMeshForParameter(param, ownerName);
        if (mesh == null || mesh.Parts.Count <= 1) return false;

        int pIdx = mesh.FindPartIndex(partKey);
        if (pIdx < 0 || !mesh.RemovePart(pIdx)) return false;

        ModelPartVisibilityStore.TryDeserialize(param.PartVisibilityData, out var vStore);
        vStore.SetHidden(partKey, false);
        vStore.RenamedParts.Remove(partKey);

        _mutatingModifierData = true;
        try
        {
            param.EmbeddedMeshData = mesh.Serialize();
            param.PartVisibilityData = vStore.Serialize();
        }
        finally
        {
            _mutatingModifierData = false;
        }

        StatusText = $"パーツ削除: {partKey}";
        FinalizeTimelineMutation();
        return true;
    }

    #endregion

    public event EventHandler? Disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_watchedModifierParam is INotifyPropertyChanged oldNpc)
            oldNpc.PropertyChanged -= OnWatchedModifierParamChanged;
        _watchedModifierParam = null;

        EditSession.SourceModelReloaded -= OnEditSessionSourceModelReloaded;
        Viewport3DBridge.FrameUpdated -= OnBridgeFrameUpdated;
        CameraPath.D3DCameraPathViewportBridge.StateChanged -= OnCameraPathBridgeChanged;
        CameraPath.D3DCameraPathViewportBridge.FocusPathRequested -= OnCameraPathFocusRequested;
        CameraPath.D3DCameraPathViewportBridge.FocusKeyframeRequested -= OnCameraPathFocusKeyframeRequested;
        CameraPath.D3DCameraPathViewportBridge.AddCurrentViewportCameraRequested -= OnCameraPathAddCurrentViewRequested;
        D3DEffect.MeshDeform.D3DMeshDeformViewportBridge.SelectionChanged -= OnMeshDeformBridgeChanged;
        Model3D.ViewportBezierCurveBridge.SelectionChangedFromEditor -= OnBezierCurveEditorSelectionChanged;
        if (_timeline != null)
        {
            _timeline.PropertyChanged -= OnTimelinePropertyChanged;
            _timeline.LayerSettings.PropertyChanged -= OnLayerSettingsPropertyChanged;
            _timeline = null;
        }

        EditSession.Dispose();
        _snapshot?.Release();
        _snapshot = null;

        Renderer.Dispose();
        Disposed?.Invoke(this, EventArgs.Empty);
    }
}
