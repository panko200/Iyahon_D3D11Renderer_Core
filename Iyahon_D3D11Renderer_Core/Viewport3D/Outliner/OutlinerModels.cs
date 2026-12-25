using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Iyahon_D3D11Renderer_Core.Lighting;
using Iyahon_D3D11Renderer_Core.Model3D;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modifiers;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Viewport3D.Outliner;

public enum OutlinerScope
{
    CurrentFrame,
    AllFrames,
}

public enum OutlinerItemCategory
{
    All,
    Model3D,
    Light,
    Environment,
    Item2D,
    Group,
}

public enum OutlinerEntryKind
{
    SceneItem,
    ModelPart,
}

internal sealed class OutlinerEntry
{
    public OutlinerEntryKind EntryKind { get; init; } = OutlinerEntryKind.SceneItem;
    public required IItem Item { get; init; }
    public IItem? ParentGroup { get; init; }
    public string? PartKey { get; init; }
    public int PartTriCount { get; init; }
    public bool CanSeparateOrDeletePart { get; init; }
    public int Depth { get; init; }
    public int Layer { get; init; }
    public int Frame { get; init; }
    public int Length { get; init; }
    public bool IsInCurrentFrame { get; init; }

    public bool IsSelected { get; init; }
    public bool IsHidden { get; init; }
    public bool IsLocked { get; init; }
    public bool IsLayerHidden { get; init; }
    public bool IsLightingDisabled { get; init; }

    public OutlinerItemCategory Category { get; init; }
    public string IconGlyph { get; init; } = "▭";
    public string IconBrushHex { get; init; } = "#94A3B8";
    public string DisplayName { get; init; } = string.Empty;
    public string SubInfo { get; init; } = string.Empty;
    public string BadgesText { get; init; } = string.Empty;

    public bool HasChildren { get; init; }
    public bool IsExpanded { get; init; } = true;
    public bool IsEditable3DModel { get; init; }
}

internal sealed class OutlinerSnapshot
{
    public static readonly OutlinerSnapshot Empty = new()
    {
        VisibleEntries = Array.Empty<OutlinerEntry>(),
        TotalActiveCount = 0,
        TotalSceneCount = 0,
        StructureSignature = 0,
        SelectionSignature = 0,
    };

    public required IReadOnlyList<OutlinerEntry> VisibleEntries { get; init; }
    public int TotalActiveCount { get; init; }
    public int TotalSceneCount { get; init; }
    public ulong StructureSignature { get; init; }
    public ulong SelectionSignature { get; init; }
}

internal static class OutlinerTreeBuilder
{
    private sealed class TempNode
    {
        public required IVideoItem Item;
        public TempNode? Parent;
        public readonly List<TempNode> Children = new();
        public List<PartSummary>? ModelParts;
        public bool IsInCurrentFrame;
        public bool IsSelected;
        public bool IsHidden;
        public bool IsLocked;
        public bool IsLayerHidden;
        public bool IsLightingDisabled;
        public OutlinerItemCategory Category;
        public string IconGlyph = "▭";
        public string IconBrushHex = "#94A3B8";
        public string DefaultName = string.Empty;
        public string DisplayName = string.Empty;
        public string SubInfo = string.Empty;
        public string BadgesText = string.Empty;
        public bool IsEditable3DModel;
        public bool MatchesDirect;
        public bool AnyPartMatchesSearch;
        public bool KeepInTree;
    }

    internal readonly record struct PartSummary(
        string PartKey,
        string DisplayName,
        int TriCount,
        bool IsHidden);

    private static readonly object s_embCacheLock = new();
    private static readonly List<((int Hash, int Length) Key, List<(string PartKey, int TriCount)> Parts)> s_embPartCache = new();
    private const int MaxEmbPartCache = 32;

    private static List<(string PartKey, int TriCount)> GetEmbeddedPartSummaryCached(string embedded)
    {
        var key = (embedded.GetHashCode(StringComparison.Ordinal), embedded.Length);
        lock (s_embCacheLock)
        {
            for (int i = s_embPartCache.Count - 1; i >= 0; i--)
            {
                if (s_embPartCache[i].Key == key)
                {
                    var hit = s_embPartCache[i];
                    s_embPartCache.RemoveAt(i);
                    s_embPartCache.Add(hit);
                    return hit.Parts;
                }
            }
        }

        var list = new List<(string PartKey, int TriCount)>();
        if (Viewport3D.Modeling.EditableMesh.TryDeserialize(embedded, out var mesh) && mesh != null)
        {
            var map = new Dictionary<string, int>(StringComparer.Ordinal);
            var order = new List<string>();
            for (int fi = 0; fi < mesh.Faces.Count; fi++)
            {
                var f = mesh.Faces[fi];
                int tris = Math.Max(0, f.VertexIndices.Count - 2);
                if (tris <= 0) continue;
                string pk;
                if (mesh.Parts.Count > 0)
                {
                    int pi = Math.Clamp(f.PartIndex, 0, mesh.Parts.Count - 1);
                    pk = string.IsNullOrWhiteSpace(mesh.Parts[pi].Name) ? $"Part_{pi}" : mesh.Parts[pi].Name;
                }
                else
                {
                    int mi = Math.Clamp(f.MaterialIndex, 0, Math.Max(0, mesh.Materials.Count - 1));
                    string mName = mi < mesh.Materials.Count ? mesh.Materials[mi].Name : string.Empty;
                    pk = ModelPartVisibilityStore.ResolvePartKey(null, mName, mi);
                }
                if (!map.TryGetValue(pk, out int acc))
                {
                    order.Add(pk);
                    map[pk] = tris;
                }
                else
                {
                    map[pk] = acc + tris;
                }
            }
            for (int i = 0; i < order.Count; i++)
                list.Add((order[i], map[order[i]]));
        }

        lock (s_embCacheLock)
        {
            s_embPartCache.Add((key, list));
            while (s_embPartCache.Count > MaxEmbPartCache)
                s_embPartCache.RemoveAt(0);
        }
        return list;
    }

    public static string GetPrimitiveDisplayName(D3DPrimitiveShapeKind kind) => kind switch
    {
        D3DPrimitiveShapeKind.Cube => "立方体",
        D3DPrimitiveShapeKind.UvSphere => "UV球",
        D3DPrimitiveShapeKind.IcoSphere => "ICO球",
        D3DPrimitiveShapeKind.Circle => "円",
        D3DPrimitiveShapeKind.Cylinder => "円柱",
        D3DPrimitiveShapeKind.Cone => "円錐",
        D3DPrimitiveShapeKind.Torus => "トーラス",
        D3DPrimitiveShapeKind.BezierCurve => "3Dベジェ曲線",
        D3DPrimitiveShapeKind.Noise3D => "3Dノイズ",
        _ => kind.ToString(),
    };

    public static string GetLightDisplayName(LightType type) => type switch
    {
        LightType.Directional => "ディレクショナル光源",
        LightType.Point => "ポイント光源",
        LightType.Spot => "スポットライト",
        LightType.Area => "エリアライト",
        _ => "D3D11光源",
    };

    public static OutlinerSnapshot Build(
        Timeline? timeline,
        OutlinerScope scope,
        OutlinerItemCategory categoryFilter,
        string? searchText,
        bool hierarchical,
        IReadOnlySet<IItem>? collapsedGroups,
        IReadOnlySet<IItem>? expandedModels = null)
    {
        if (timeline == null)
            return OutlinerSnapshot.Empty;

        var rawItems = timeline.Items;
        int curFrame = timeline.CurrentFrame;
        var selectedSet = new HashSet<IItem>(timeline.SelectedItems);

        int totalSceneCount = 0;
        int totalActiveCount = 0;
        var candidates = new List<TempNode>(rawItems.Count);
        var groupNodes = new List<TempNode>();

        for (int i = 0; i < rawItems.Count; i++)
        {
            if (rawItems[i] is not IVideoItem vItem) continue;
            totalSceneCount++;

            bool inFrame = vItem.Frame <= curFrame && curFrame < vItem.Frame + vItem.Length;
            if (inFrame) totalActiveCount++;
            if (scope == OutlinerScope.CurrentFrame && !inFrame)
                continue;

            bool layerHidden = false;
            try
            {
                layerHidden = !timeline.LayerSettings.IsVisibles[vItem.Layer];
            }
            catch { }

            var node = ClassifyItem(vItem, inFrame, selectedSet.Contains(vItem), layerHidden);
            candidates.Add(node);
            if (vItem is GroupItem)
                groupNodes.Add(node);
        }

        // Build hierarchy using innermost covering GroupItem (largest GroupItem.Layer < item.Layer)
        var roots = new List<TempNode>();
        if (hierarchical && groupNodes.Count > 0)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                var n = candidates[i];
                var item = n.Item;
                TempNode? bestParent = null;
                int bestLayer = int.MinValue;

                for (int gIdx = 0; gIdx < groupNodes.Count; gIdx++)
                {
                    var gn = groupNodes[gIdx];
                    if (ReferenceEquals(gn, n)) continue;
                    var g = (GroupItem)gn.Item;
                    if (g.Layer < item.Layer && item.Layer <= g.Layer + g.GroupRange)
                    {
                        bool overlapFrame = g.Frame < item.Frame + item.Length && item.Frame < g.Frame + g.Length;
                        if (overlapFrame && g.Layer > bestLayer)
                        {
                            bestLayer = g.Layer;
                            bestParent = gn;
                        }
                    }
                }

                if (bestParent != null)
                {
                    n.Parent = bestParent;
                    bestParent.Children.Add(n);
                }
                else
                {
                    roots.Add(n);
                }
            }
        }
        else
        {
            roots.AddRange(candidates);
        }

        static int CompareNodes(TempNode a, TempNode b)
        {
            int c = a.Item.Layer.CompareTo(b.Item.Layer);
            if (c != 0) return c;
            return a.Item.Frame.CompareTo(b.Item.Frame);
        }

        roots.Sort(CompareNodes);
        for (int i = 0; i < candidates.Count; i++)
        {
            if (candidates[i].Children.Count > 1)
                candidates[i].Children.Sort(CompareNodes);
        }

        string trimmedSearch = (searchText ?? string.Empty).Trim();
        bool hasSearch = trimmedSearch.Length > 0;
        bool hasCatFilter = categoryFilter != OutlinerItemCategory.All;
        bool forceExpand = hasSearch || hasCatFilter;

        bool ComputeMatch(TempNode node)
        {
            bool catOk = !hasCatFilter || node.Category == categoryFilter;
            bool textOk = true;
            node.AnyPartMatchesSearch = false;
            if (hasSearch)
            {
                string layerTag = $"L{node.Item.Layer}";
                textOk = node.DisplayName.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase)
                    || node.SubInfo.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase)
                    || (node.Item.Remark?.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase) ?? false)
                    || layerTag.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase)
                    || node.BadgesText.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase);

                if (node.ModelParts != null)
                {
                    for (int pi = 0; pi < node.ModelParts.Count; pi++)
                    {
                        var mp = node.ModelParts[pi];
                        if (mp.DisplayName.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase) ||
                            mp.PartKey.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase))
                        {
                            node.AnyPartMatchesSearch = true;
                            break;
                        }
                    }
                }
            }
            node.MatchesDirect = catOk && (textOk || node.AnyPartMatchesSearch);

            bool anyChildKept = false;
            for (int i = 0; i < node.Children.Count; i++)
            {
                if (ComputeMatch(node.Children[i]))
                    anyChildKept = true;
            }
            node.KeepInTree = node.MatchesDirect || anyChildKept;
            return node.KeepInTree;
        }

        for (int i = 0; i < roots.Count; i++)
            ComputeMatch(roots[i]);

        var result = new List<OutlinerEntry>(candidates.Count);
        void Flatten(TempNode node, int depth)
        {
            if (!node.KeepInTree) return;
            bool hasKeptGroupChildren = false;
            for (int i = 0; i < node.Children.Count; i++)
            {
                if (node.Children[i].KeepInTree)
                {
                    hasKeptGroupChildren = true;
                    break;
                }
            }
            bool hasModelParts = node.ModelParts is { Count: > 0 };
            bool isGroupNode = node.Item is GroupItem;
            bool hasChildren = hasKeptGroupChildren || hasModelParts;

            bool isExpanded;
            if (isGroupNode)
                isExpanded = forceExpand || collapsedGroups == null || !collapsedGroups.Contains(node.Item);
            else if (hasModelParts)
                isExpanded = node.AnyPartMatchesSearch || (expandedModels != null && expandedModels.Contains(node.Item));
            else
                isExpanded = true;

            result.Add(new OutlinerEntry
            {
                EntryKind = OutlinerEntryKind.SceneItem,
                Item = node.Item,
                ParentGroup = node.Parent?.Item,
                Depth = depth,
                Layer = node.Item.Layer,
                Frame = node.Item.Frame,
                Length = node.Item.Length,
                IsInCurrentFrame = node.IsInCurrentFrame,
                IsSelected = node.IsSelected,
                IsHidden = node.IsHidden,
                IsLocked = node.IsLocked,
                IsLayerHidden = node.IsLayerHidden,
                IsLightingDisabled = node.IsLightingDisabled,
                Category = node.Category,
                IconGlyph = node.IconGlyph,
                IconBrushHex = node.IconBrushHex,
                DisplayName = node.DisplayName,
                SubInfo = node.SubInfo,
                BadgesText = node.BadgesText,
                HasChildren = hasChildren,
                IsExpanded = isExpanded,
                IsEditable3DModel = node.IsEditable3DModel,
            });

            if (hasModelParts && isExpanded && node.ModelParts != null)
            {
                bool canSepDel = node.ModelParts.Count > 1 && !node.IsLocked;
                for (int pi = 0; pi < node.ModelParts.Count; pi++)
                {
                    var mp = node.ModelParts[pi];
                    if (hasSearch && node.AnyPartMatchesSearch &&
                        !mp.DisplayName.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase) &&
                        !mp.PartKey.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    result.Add(new OutlinerEntry
                    {
                        EntryKind = OutlinerEntryKind.ModelPart,
                        Item = node.Item,
                        ParentGroup = node.Item,
                        PartKey = mp.PartKey,
                        PartTriCount = mp.TriCount,
                        CanSeparateOrDeletePart = canSepDel,
                        Depth = depth + 1,
                        Layer = node.Item.Layer,
                        Frame = node.Item.Frame,
                        Length = node.Item.Length,
                        IsInCurrentFrame = node.IsInCurrentFrame,
                        IsSelected = false,
                        IsHidden = mp.IsHidden || node.IsHidden,
                        IsLocked = node.IsLocked,
                        IsLayerHidden = node.IsLayerHidden,
                        IsLightingDisabled = node.IsLightingDisabled,
                        Category = OutlinerItemCategory.Model3D,
                        IconGlyph = "▫",
                        IconBrushHex = "#93C5FD",
                        DisplayName = mp.DisplayName,
                        SubInfo = mp.PartKey != mp.DisplayName ? mp.PartKey : string.Empty,
                        BadgesText = string.Empty,
                        HasChildren = false,
                        IsExpanded = false,
                        IsEditable3DModel = true,
                    });
                }
            }

            if (hasKeptGroupChildren && isExpanded)
            {
                for (int i = 0; i < node.Children.Count; i++)
                    Flatten(node.Children[i], depth + 1);
            }
        }

        for (int i = 0; i < roots.Count; i++)
            Flatten(roots[i], 0);

        ulong structSig = 14695981039346656037UL;
        ulong selSig = 14695981039346656037UL;
        FoldLong(ref structSig, result.Count);
        FoldLong(ref structSig, totalActiveCount);
        FoldLong(ref structSig, totalSceneCount);
        FoldLong(ref selSig, result.Count);

        for (int i = 0; i < result.Count; i++)
        {
            var e = result[i];
            FoldLong(ref structSig, (long)e.EntryKind);
            FoldLong(ref structSig, RuntimeHelpers.GetHashCode(e.Item));
            FoldString(ref structSig, e.PartKey);
            FoldLong(ref structSig, e.PartTriCount);
            FoldLong(ref structSig, e.Layer);
            FoldLong(ref structSig, e.Depth);
            FoldLong(ref structSig, e.Frame);
            FoldLong(ref structSig, e.Length);
            FoldBool(ref structSig, e.IsExpanded);
            FoldBool(ref structSig, e.HasChildren);
            FoldBool(ref structSig, e.IsHidden);
            FoldBool(ref structSig, e.IsLocked);
            FoldBool(ref structSig, e.IsLayerHidden);
            FoldBool(ref structSig, e.IsLightingDisabled);
            FoldBool(ref structSig, e.IsInCurrentFrame);
            FoldString(ref structSig, e.DisplayName);
            FoldString(ref structSig, e.SubInfo);
            FoldString(ref structSig, e.BadgesText);

            FoldLong(ref selSig, (long)e.EntryKind);
            FoldLong(ref selSig, RuntimeHelpers.GetHashCode(e.Item));
            FoldString(ref selSig, e.PartKey);
            FoldBool(ref selSig, e.IsSelected);
        }

        return new OutlinerSnapshot
        {
            VisibleEntries = result,
            TotalActiveCount = totalActiveCount,
            TotalSceneCount = totalSceneCount,
            StructureSignature = structSig,
            SelectionSignature = selSig,
        };
    }

    private static TempNode ClassifyItem(IVideoItem vItem, bool inFrame, bool isSelected, bool layerHidden)
    {
        var category = OutlinerItemCategory.Item2D;
        string glyph = "▭";
        string hex = "#94A3B8";
        string defaultName;
        bool isEditable3D = false;
        var badges = new List<string>(4);
        List<PartSummary>? modelParts = null;

        if (vItem is GroupItem g)
        {
            category = OutlinerItemCategory.Group;
            glyph = "📁";
            hex = "#A78BFA";
            defaultName = $"グループ制御 (範囲 {g.GroupRange})";
        }
        else if (vItem is ShapeItem si)
        {
            switch (si.ShapeParameter)
            {
                case D3DModelShapeParameter mp:
                    category = OutlinerItemCategory.Model3D;
                    glyph = "◈";
                    hex = "#F59E0B";
                    isEditable3D = true;
                    defaultName = !string.IsNullOrWhiteSpace(mp.FilePath)
                        ? Path.GetFileNameWithoutExtension(mp.FilePath)
                        : "3Dモデル (未指定)";
                    if (string.IsNullOrWhiteSpace(defaultName))
                        defaultName = "3Dモデル";
                    CollectModelBadges(mp, badges);
                    modelParts = ResolvePartSummaries(mp);
                    break;

                case D3DPrimitiveShapeParameter pp:
                    category = OutlinerItemCategory.Model3D;
                    glyph = "⬡";
                    hex = "#38BDF8";
                    isEditable3D = true;
                    defaultName = GetPrimitiveDisplayName(pp.ShapeKind);
                    CollectModelBadges(pp, badges);
                    if (!string.IsNullOrWhiteSpace(pp.EmbeddedMeshData))
                        modelParts = ResolvePartSummaries(pp);
                    break;

                case D3DLightShapeParameter lp:
                    category = OutlinerItemCategory.Light;
                    glyph = "☀";
                    hex = "#FACC15";
                    defaultName = GetLightDisplayName(lp.LightType);
                    break;

                case D3DEnvironmentShapeParameter:
                    category = OutlinerItemCategory.Environment;
                    glyph = "🌐";
                    hex = "#2DD4BF";
                    defaultName = "D3D11環境";
                    break;

                default:
                    defaultName = SafeLabel(vItem);
                    break;
            }
        }
        else
        {
            defaultName = SafeLabel(vItem);
        }

        bool isUnlit = false;
        try
        {
            isUnlit = DepthSortRendererPatch.IsLightingDisabledForItem(vItem);
        }
        catch { }
        if (isUnlit)
            badges.Add("Unlit");

        string remark = vItem.Remark?.Trim() ?? string.Empty;
        string displayName = remark.Length > 0 ? remark : defaultName;
        string subInfo = remark.Length > 0 ? defaultName : string.Empty;

        return new TempNode
        {
            Item = vItem,
            ModelParts = modelParts,
            IsInCurrentFrame = inFrame,
            IsSelected = isSelected,
            IsHidden = vItem.IsHidden,
            IsLocked = vItem.IsLocked,
            IsLayerHidden = layerHidden,
            IsLightingDisabled = isUnlit,
            Category = category,
            IconGlyph = glyph,
            IconBrushHex = hex,
            DefaultName = defaultName,
            DisplayName = displayName,
            SubInfo = subInfo,
            BadgesText = badges.Count > 0 ? string.Join(" ", badges) : string.Empty,
            IsEditable3DModel = isEditable3D,
        };
    }

    private static List<PartSummary>? ResolvePartSummaries(ID3DModelTransformParameter mp)
    {
        ModelPartVisibilityStore.TryDeserialize(mp.PartVisibilityData, out var visStore);

        if (!string.IsNullOrWhiteSpace(mp.EmbeddedMeshData))
        {
            var raw = GetEmbeddedPartSummaryCached(mp.EmbeddedMeshData);
            if (raw.Count == 0) return null;
            var res = new List<PartSummary>(raw.Count);
            for (int i = 0; i < raw.Count; i++)
            {
                var r = raw[i];
                res.Add(new PartSummary(r.PartKey, visStore.GetDisplayName(r.PartKey), r.TriCount, visStore.IsHidden(r.PartKey)));
            }
            return res;
        }

        if (!string.IsNullOrWhiteSpace(mp.FilePath))
        {
            var loaded = ModelGpuCache.TryGetLoadedPartSummary(mp.FilePath, allowDiskParse: false);
            if (loaded == null || loaded.Count == 0) return null;
            var res = new List<PartSummary>(loaded.Count);
            for (int i = 0; i < loaded.Count; i++)
            {
                var r = loaded[i];
                res.Add(new PartSummary(r.PartKey, visStore.GetDisplayName(r.PartKey), r.TriCount, visStore.IsHidden(r.PartKey)));
            }
            return res;
        }

        return null;
    }

    private static void CollectModelBadges(ID3DModelTransformParameter mp, List<string> badges)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(mp.ModifierStackData) &&
                MeshModifierStack.TryDeserialize(mp.ModifierStackData, out var stack) &&
                stack.Items.Count > 0)
            {
                int modCount = stack.Items.Count;
                bool hasGn = false;
                for (int i = 0; i < modCount; i++)
                {
                    if (stack.Items[i].Type == MeshModifierType.GeometryNodes)
                    {
                        hasGn = true;
                        break;
                    }
                }
                badges.Add($"Mod×{modCount}");
                if (hasGn) badges.Add("GN");
            }
        }
        catch { }

        bool hasRig = !string.IsNullOrEmpty(mp.CustomRigData)
            || !string.IsNullOrEmpty(mp.BonePoseTimelineData)
            || mp.BoneTracks.Count > 0;
        if (hasRig)
            badges.Add("Rig");
    }

    private static string SafeLabel(IVideoItem item)
    {
        try
        {
            string? label = item.Label?.Trim();
            if (!string.IsNullOrEmpty(label))
            {
                int nl = label.IndexOfAny(new[] { '\r', '\n' });
                if (nl >= 0) label = label[..nl].Trim();
                if (label.Length > 0) return label;
            }
        }
        catch { }
        return item.GetType().Name;
    }

    private static void FoldLong(ref ulong h, long v)
    {
        unchecked
        {
            h ^= (ulong)v;
            h *= 1099511628211UL;
        }
    }

    private static void FoldBool(ref ulong h, bool v) => FoldLong(ref h, v ? 1L : 0L);

    private static void FoldString(ref ulong h, string? s)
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
}
