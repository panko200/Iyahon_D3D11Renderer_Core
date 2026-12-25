using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Iyahon_D3D11Renderer_Core.Model3D;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modeling;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Viewport3D.Modifiers;

public enum MeshModifierType
{
    Mirror = 10,
    Solidify = 20,
    Boolean = 30,
    Array = 40,
    Triangulate = 45,
    Bevel = 50,
    Shrinkwrap = 60,
    SubdivisionSimple = 70,
    SubdivisionCatmullClark = 80,
    SimpleDeform = 85,
    Displace = 90,
    Lattice = 95,
    GeometryNodes = 100
}

public enum SimpleDeformModeKind
{
    [Display(Name = "ツイスト (Twist)")]
    Twist = 0,
    [Display(Name = "ベンド (Bend)")]
    Bend = 1,
    [Display(Name = "テーパー (Taper)")]
    Taper = 2,
    [Display(Name = "ストレッチ (Stretch)")]
    Stretch = 3
}

public enum SimpleDeformAxisKind
{
    [Display(Name = "X 軸")]
    X = 0,
    [Display(Name = "Y 軸")]
    Y = 1,
    [Display(Name = "Z 軸")]
    Z = 2
}

public enum TriangulateQuadMethod
{
    [Display(Name = "ビューティ (Beauty)")]
    Beauty = 0,
    [Display(Name = "固定 (Fixed)")]
    Fixed = 1,
    [Display(Name = "交互固定 (Fixed Alternate)")]
    FixedAlternate = 2,
    [Display(Name = "最短対角線 (Shortest)")]
    ShortestDiagonal = 3,
    [Display(Name = "最長対角線 (Longest)")]
    LongestDiagonal = 4
}

public enum TriangulateNgonMethod
{
    [Display(Name = "ビューティ (Beauty)")]
    Beauty = 0,
    [Display(Name = "クリップ (Clip)")]
    Clip = 1
}

public enum BooleanOperationKind
{
    [Display(Name = "差分 (Difference)")]
    Difference = 0,
    [Display(Name = "結合 (Union)")]
    Union = 1,
    [Display(Name = "交差 (Intersect)")]
    Intersect = 2
}

public enum ModifierTargetSourceKind
{
    [Display(Name = "別レイヤーの3D")]
    SceneLayer = 0,
    [Display(Name = "内蔵プリミティブ")]
    BuiltInPrimitive = 1
}

public enum ShrinkwrapModeKind
{
    [Display(Name = "最近接表面点")]
    NearestSurfacePoint = 0,
    [Display(Name = "法線投影")]
    ProjectNormal = 1,
    [Display(Name = "最近接頂点")]
    NearestVertex = 2,
    [Display(Name = "指定軸投影")]
    ProjectAxis = 3
}

public enum ShrinkwrapSnapKind
{
    [Display(Name = "表面上")]
    OnSurface = 0,
    [Display(Name = "表面外側")]
    OutsideSurface = 1,
    [Display(Name = "内側に保つ")]
    Inside = 2,
    [Display(Name = "外側に保つ")]
    Outside = 3
}

public enum DisplaceTextureKind
{
    [Display(Name = "ノイズ (Noise)")]
    Noise = 0,
    [Display(Name = "ボロノイ (Voronoi)")]
    Voronoi = 1,
    [Display(Name = "ウェーブ (Wave)")]
    Wave = 2,
    [Display(Name = "チェッカー (Checker)")]
    Checker = 3,
    [Display(Name = "画像ファイル")]
    Image = 4
}

public enum DisplaceDirectionKind
{
    [Display(Name = "法線 (Normal)")]
    Normal = 0,
    [Display(Name = "X 軸")]
    X = 1,
    [Display(Name = "Y 軸")]
    Y = 2,
    [Display(Name = "Z 軸")]
    Z = 3
}

public enum DisplaceCoordKind
{
    [Display(Name = "ローカル座標")]
    Object = 0,
    [Display(Name = "UV 座標")]
    UV = 1
}

public enum ModifierAxisKind
{
    [Display(Name = "+X 軸")]
    X = 0,
    [Display(Name = "+Y 軸")]
    Y = 1,
    [Display(Name = "+Z 軸")]
    Z = 2,
    [Display(Name = "-X 軸")]
    NegX = 3,
    [Display(Name = "-Y 軸")]
    NegY = 4,
    [Display(Name = "-Z 軸")]
    NegZ = 5
}

/// <summary>
/// 非破壊モディファイアスタック内の1エントリを表すシリアライズ可能モデル。
/// </summary>
public sealed class MeshModifierItem
{
    public int Id { get; set; }
    public MeshModifierType Type { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public bool Expanded { get; set; } = true;

    // ── ミラー (Mirror) ──
    public bool MirrorX { get; set; } = true;
    public bool MirrorY { get; set; }
    public bool MirrorZ { get; set; }
    public bool MirrorBisectX { get; set; }
    public bool MirrorBisectY { get; set; }
    public bool MirrorBisectZ { get; set; }
    public bool MirrorFlipX { get; set; }
    public bool MirrorFlipY { get; set; }
    public bool MirrorFlipZ { get; set; }
    public bool MirrorMerge { get; set; } = true;
    public float MirrorMergeThreshold { get; set; } = 0.002f;
    public bool MirrorClip { get; set; }
    public float MirrorOriginX { get; set; }
    public float MirrorOriginY { get; set; }
    public float MirrorOriginZ { get; set; }

    // ── ソリッド化 (Solidify) ──
    public float SolidifyThickness { get; set; } = 0.08f;
    public float SolidifyOffset { get; set; } = -1.0f;
    public bool SolidifyFillRim { get; set; } = true;
    public bool SolidifyOnlyRim { get; set; }
    public bool SolidifyEvenThickness { get; set; } = true;
    public bool SolidifyFlipNormals { get; set; }
    public int SolidifyMaterialOffset { get; set; }
    public int SolidifyRimMaterialOffset { get; set; }

    // ── ブーリアン / シュリンクラップ共通ターゲット ──
    public BooleanOperationKind BooleanOperation { get; set; } = BooleanOperationKind.Difference;
    public ModifierTargetSourceKind TargetSource { get; set; } = ModifierTargetSourceKind.BuiltInPrimitive;
    public int TargetLayer { get; set; }
    public D3DPrimitiveShapeKind TargetPrimitive { get; set; } = D3DPrimitiveShapeKind.UvSphere;
    public float TargetPosX { get; set; } = 0.25f;
    public float TargetPosY { get; set; } = 0.25f;
    public float TargetPosZ { get; set; } = 0.25f;
    public float TargetRotX { get; set; }
    public float TargetRotY { get; set; }
    public float TargetRotZ { get; set; }
    public float TargetScaleX { get; set; } = 0.7f;
    public float TargetScaleY { get; set; } = 0.7f;
    public float TargetScaleZ { get; set; } = 0.7f;

    // ── 配列 (Array) ──
    public int ArrayCount { get; set; } = 3;
    public bool ArrayUseRelativeOffset { get; set; } = true;
    public float ArrayRelX { get; set; } = 1.1f;
    public float ArrayRelY { get; set; }
    public float ArrayRelZ { get; set; }
    public bool ArrayUseConstantOffset { get; set; }
    public float ArrayConstX { get; set; }
    public float ArrayConstY { get; set; }
    public float ArrayConstZ { get; set; }
    public float ArrayRotX { get; set; }
    public float ArrayRotY { get; set; }
    public float ArrayRotZ { get; set; }
    public float ArrayScale { get; set; } = 1.0f;
    public bool ArrayMerge { get; set; }
    public float ArrayMergeThreshold { get; set; } = 0.002f;

    // ── ベベル (Bevel) ──
    public float BevelAmount { get; set; } = 0.08f;
    public int BevelSegments { get; set; } = 2;
    public float BevelAngleLimitDeg { get; set; } = 30f;
    public float BevelProfile { get; set; } = 0.5f;
    public bool BevelClampOverlap { get; set; } = true;
    public bool BevelSmooth { get; set; } = true;

    // ── シュリンクラップ (Shrinkwrap) ──
    public ShrinkwrapModeKind ShrinkwrapMode { get; set; } = ShrinkwrapModeKind.NearestSurfacePoint;
    public ShrinkwrapSnapKind ShrinkwrapSnap { get; set; } = ShrinkwrapSnapKind.OnSurface;
    public ModifierAxisKind ShrinkwrapAxis { get; set; } = ModifierAxisKind.NegY;
    public float ShrinkwrapOffset { get; set; } = 0.01f;
    public float ShrinkwrapMix { get; set; } = 1.0f;

    // ── 細分化 (Subdivision) ──
    public int SubdivLevels { get; set; } = 1;
    public bool SubdivSmoothShading { get; set; } = true;
    public bool SubdivKeepCorners { get; set; }

    // ── ディスプレイス (Displace) ──
    public DisplaceTextureKind DisplaceTexture { get; set; } = DisplaceTextureKind.Noise;
    public DisplaceDirectionKind DisplaceDirection { get; set; } = DisplaceDirectionKind.Normal;
    public DisplaceCoordKind DisplaceCoord { get; set; } = DisplaceCoordKind.Object;
    public float DisplaceStrength { get; set; } = 0.15f;
    public float DisplaceMidlevel { get; set; } = 0.5f;
    public float DisplaceScale { get; set; } = 4.0f;
    public float DisplaceDetail { get; set; } = 2.0f;
    public float DisplaceOffsetX { get; set; }
    public float DisplaceOffsetY { get; set; }
    public float DisplaceOffsetZ { get; set; }
    public string DisplaceImagePath { get; set; } = string.Empty;

    // ── 三角形化 (Triangulate) ──
    public TriangulateQuadMethod TriangulateQuadMethod { get; set; } = TriangulateQuadMethod.Beauty;
    public TriangulateNgonMethod TriangulateNgonMethod { get; set; } = TriangulateNgonMethod.Beauty;
    public int TriangulateMinVertices { get; set; } = 4;
    public bool TriangulateKeepNormals { get; set; }

    // ── シンプル変形 (Simple Deform) ──
    public SimpleDeformModeKind SimpleDeformMode { get; set; } = SimpleDeformModeKind.Twist;
    public SimpleDeformAxisKind SimpleDeformAxis { get; set; } = SimpleDeformAxisKind.Y;
    public float SimpleDeformAngleDeg { get; set; } = 45f;
    public float SimpleDeformFactor { get; set; } = 0.5f;
    public float SimpleDeformLimitMin { get; set; } = 0.0f;
    public float SimpleDeformLimitMax { get; set; } = 1.0f;
    public bool SimpleDeformLockX { get; set; }
    public bool SimpleDeformLockY { get; set; }
    public bool SimpleDeformLockZ { get; set; }

    // ── 3Dメッシュ変形 (Lattice FFD) ──
    public int LatticeCountX { get; set; } = 2;
    public int LatticeCountY { get; set; } = 2;
    public int LatticeCountZ { get; set; } = 2;
    public int LatticeInterpolation { get; set; } = 1;
    public float LatticeStrength { get; set; } = 1f;
    public bool LatticeAutoSubdivide { get; set; } = true;
    public int LatticeSubdivideCount { get; set; }
    public float[]? LatticeOffsets { get; set; }

    // ── ジオメトリノード (Geometry Nodes) ──
    public string GeometryNodesJson { get; set; } = string.Empty;

    [JsonIgnore]
    public bool IsSceneDependent =>
        ((Type == MeshModifierType.Boolean || Type == MeshModifierType.Shrinkwrap) &&
         TargetSource == ModifierTargetSourceKind.SceneLayer) ||
        (Type == MeshModifierType.GeometryNodes &&
         (GeometryNodes.GeometryNodeGraph.HasObjectInfoDependencySerialized(GeometryNodesJson) ||
          GeometryNodes.GeometryNodeGraph.HasLayerTextureDependencySerialized(GeometryNodesJson) ||
          GeometryNodes.GeometryNodeGraph.HasAudioDependencySerialized(GeometryNodesJson) ||
          GeometryNodes.GeometryNodeGraph.HasCameraDependencySerialized(GeometryNodesJson)));

    [JsonIgnore]
    public bool IsTimeDependent =>
        Type == MeshModifierType.GeometryNodes &&
        (GeometryNodes.GeometryNodeGraph.HasTimeDependencySerialized(GeometryNodesJson) ||
         GeometryNodes.GeometryNodeGraph.HasLayerTextureDependencySerialized(GeometryNodesJson) ||
         GeometryNodes.GeometryNodeGraph.HasAudioDependencySerialized(GeometryNodesJson) ||
         GeometryNodes.GeometryNodeGraph.HasCameraFollowDependencySerialized(GeometryNodesJson));

    public static string GetTypeDisplayName(MeshModifierType type) => type switch
    {
        MeshModifierType.Mirror => "ミラー",
        MeshModifierType.Solidify => "ソリッド化",
        MeshModifierType.Boolean => "ブーリアン",
        MeshModifierType.Array => "配列",
        MeshModifierType.Triangulate => "三角形化",
        MeshModifierType.Bevel => "ベベル",
        MeshModifierType.Shrinkwrap => "シュリンクラップ",
        MeshModifierType.SubdivisionSimple => "細分化",
        MeshModifierType.SubdivisionCatmullClark => "細分化 (曲面)",
        MeshModifierType.SimpleDeform => "シンプル変形",
        MeshModifierType.Displace => "ディスプレイス",
        MeshModifierType.Lattice => "3Dメッシュ変形",
        MeshModifierType.GeometryNodes => "ジオメトリノード",
        _ => "モディファイア"
    };

    public static MeshModifierItem CreateDefault(MeshModifierType type)
    {
        var item = new MeshModifierItem
        {
            Type = type,
            Name = GetTypeDisplayName(type),
            Enabled = true,
            Expanded = true,
        };
        if (type == MeshModifierType.Shrinkwrap)
        {
            item.TargetPosX = 0f;
            item.TargetPosY = 0f;
            item.TargetPosZ = 0f;
            item.TargetScaleX = 0.9f;
            item.TargetScaleY = 0.9f;
            item.TargetScaleZ = 0.9f;
        }
        else if (type == MeshModifierType.GeometryNodes)
        {
            item.GeometryNodesJson = GeometryNodes.GeometryNodeGraph.CreateDefaultPassthrough().Serialize();
        }
        return item;
    }

    public MeshModifierItem Clone() => new()
    {
        Id = Id,
        Type = Type,
        Name = Name,
        Enabled = Enabled,
        Expanded = Expanded,
        MirrorX = MirrorX,
        MirrorY = MirrorY,
        MirrorZ = MirrorZ,
        MirrorBisectX = MirrorBisectX,
        MirrorBisectY = MirrorBisectY,
        MirrorBisectZ = MirrorBisectZ,
        MirrorFlipX = MirrorFlipX,
        MirrorFlipY = MirrorFlipY,
        MirrorFlipZ = MirrorFlipZ,
        MirrorMerge = MirrorMerge,
        MirrorMergeThreshold = MirrorMergeThreshold,
        MirrorClip = MirrorClip,
        MirrorOriginX = MirrorOriginX,
        MirrorOriginY = MirrorOriginY,
        MirrorOriginZ = MirrorOriginZ,
        SolidifyThickness = SolidifyThickness,
        SolidifyOffset = SolidifyOffset,
        SolidifyFillRim = SolidifyFillRim,
        SolidifyOnlyRim = SolidifyOnlyRim,
        SolidifyEvenThickness = SolidifyEvenThickness,
        SolidifyFlipNormals = SolidifyFlipNormals,
        SolidifyMaterialOffset = SolidifyMaterialOffset,
        SolidifyRimMaterialOffset = SolidifyRimMaterialOffset,
        TriangulateQuadMethod = TriangulateQuadMethod,
        TriangulateNgonMethod = TriangulateNgonMethod,
        TriangulateMinVertices = TriangulateMinVertices,
        TriangulateKeepNormals = TriangulateKeepNormals,
        BooleanOperation = BooleanOperation,
        TargetSource = TargetSource,
        TargetLayer = TargetLayer,
        TargetPrimitive = TargetPrimitive,
        TargetPosX = TargetPosX,
        TargetPosY = TargetPosY,
        TargetPosZ = TargetPosZ,
        TargetRotX = TargetRotX,
        TargetRotY = TargetRotY,
        TargetRotZ = TargetRotZ,
        TargetScaleX = TargetScaleX,
        TargetScaleY = TargetScaleY,
        TargetScaleZ = TargetScaleZ,
        ArrayCount = ArrayCount,
        ArrayUseRelativeOffset = ArrayUseRelativeOffset,
        ArrayRelX = ArrayRelX,
        ArrayRelY = ArrayRelY,
        ArrayRelZ = ArrayRelZ,
        ArrayUseConstantOffset = ArrayUseConstantOffset,
        ArrayConstX = ArrayConstX,
        ArrayConstY = ArrayConstY,
        ArrayConstZ = ArrayConstZ,
        ArrayRotX = ArrayRotX,
        ArrayRotY = ArrayRotY,
        ArrayRotZ = ArrayRotZ,
        ArrayScale = ArrayScale,
        ArrayMerge = ArrayMerge,
        ArrayMergeThreshold = ArrayMergeThreshold,
        BevelAmount = BevelAmount,
        BevelSegments = BevelSegments,
        BevelAngleLimitDeg = BevelAngleLimitDeg,
        BevelProfile = BevelProfile,
        BevelClampOverlap = BevelClampOverlap,
        BevelSmooth = BevelSmooth,
        ShrinkwrapMode = ShrinkwrapMode,
        ShrinkwrapSnap = ShrinkwrapSnap,
        ShrinkwrapAxis = ShrinkwrapAxis,
        ShrinkwrapOffset = ShrinkwrapOffset,
        ShrinkwrapMix = ShrinkwrapMix,
        SubdivLevels = SubdivLevels,
        SubdivSmoothShading = SubdivSmoothShading,
        SubdivKeepCorners = SubdivKeepCorners,
        SimpleDeformMode = SimpleDeformMode,
        SimpleDeformAxis = SimpleDeformAxis,
        SimpleDeformAngleDeg = SimpleDeformAngleDeg,
        SimpleDeformFactor = SimpleDeformFactor,
        SimpleDeformLimitMin = SimpleDeformLimitMin,
        SimpleDeformLimitMax = SimpleDeformLimitMax,
        SimpleDeformLockX = SimpleDeformLockX,
        SimpleDeformLockY = SimpleDeformLockY,
        SimpleDeformLockZ = SimpleDeformLockZ,
        DisplaceTexture = DisplaceTexture,
        DisplaceDirection = DisplaceDirection,
        DisplaceCoord = DisplaceCoord,
        DisplaceStrength = DisplaceStrength,
        DisplaceMidlevel = DisplaceMidlevel,
        DisplaceScale = DisplaceScale,
        DisplaceDetail = DisplaceDetail,
        DisplaceOffsetX = DisplaceOffsetX,
        DisplaceOffsetY = DisplaceOffsetY,
        DisplaceOffsetZ = DisplaceOffsetZ,
        DisplaceImagePath = DisplaceImagePath ?? string.Empty,
        LatticeCountX = LatticeCountX,
        LatticeCountY = LatticeCountY,
        LatticeCountZ = LatticeCountZ,
        LatticeInterpolation = LatticeInterpolation,
        LatticeStrength = LatticeStrength,
        LatticeAutoSubdivide = LatticeAutoSubdivide,
        LatticeSubdivideCount = LatticeSubdivideCount,
        LatticeOffsets = LatticeOffsets != null ? (float[])LatticeOffsets.Clone() : null,
        GeometryNodesJson = GeometryNodesJson ?? string.Empty,
    };

    internal void AppendContentKey(StringBuilder sb)
    {
        sb.Append((int)Type).Append(':');
        switch (Type)
        {
            case MeshModifierType.Mirror:
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "{0}{1}{2}:{3}{4}{5}:{6}{7}{8}:{9}:{10:G5}:{11}:{12:G5},{13:G5},{14:G5}",
                    MirrorX ? 1 : 0, MirrorY ? 1 : 0, MirrorZ ? 1 : 0,
                    MirrorBisectX ? 1 : 0, MirrorBisectY ? 1 : 0, MirrorBisectZ ? 1 : 0,
                    MirrorFlipX ? 1 : 0, MirrorFlipY ? 1 : 0, MirrorFlipZ ? 1 : 0,
                    MirrorMerge ? 1 : 0, MirrorMergeThreshold, MirrorClip ? 1 : 0,
                    MirrorOriginX, MirrorOriginY, MirrorOriginZ);
                break;

            case MeshModifierType.Solidify:
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "{0:G5}:{1:G5}:{2}{3}{4}{5}:{6},{7}",
                    SolidifyThickness, SolidifyOffset,
                    SolidifyFillRim ? 1 : 0, SolidifyOnlyRim ? 1 : 0,
                    SolidifyEvenThickness ? 1 : 0, SolidifyFlipNormals ? 1 : 0,
                    SolidifyMaterialOffset, SolidifyRimMaterialOffset);
                break;

            case MeshModifierType.Triangulate:
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "{0}:{1}:{2}:{3}",
                    (int)TriangulateQuadMethod, (int)TriangulateNgonMethod,
                    TriangulateMinVertices, TriangulateKeepNormals ? 1 : 0);
                break;

            case MeshModifierType.Boolean:
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "{0}:{1}:{2}:{3}:{4:G4},{5:G4},{6:G4}:{7:G4},{8:G4},{9:G4}:{10:G4},{11:G4},{12:G4}",
                    (int)BooleanOperation, (int)TargetSource, TargetLayer, (int)TargetPrimitive,
                    TargetPosX, TargetPosY, TargetPosZ,
                    TargetRotX, TargetRotY, TargetRotZ,
                    TargetScaleX, TargetScaleY, TargetScaleZ);
                break;

            case MeshModifierType.Array:
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "{0}:{1}:{2:G5},{3:G5},{4:G5}:{5}:{6:G5},{7:G5},{8:G5}:{9:G4},{10:G4},{11:G4}:{12:G5}:{13}:{14:G5}",
                    ArrayCount, ArrayUseRelativeOffset ? 1 : 0, ArrayRelX, ArrayRelY, ArrayRelZ,
                    ArrayUseConstantOffset ? 1 : 0, ArrayConstX, ArrayConstY, ArrayConstZ,
                    ArrayRotX, ArrayRotY, ArrayRotZ, ArrayScale,
                    ArrayMerge ? 1 : 0, ArrayMergeThreshold);
                break;

            case MeshModifierType.Bevel:
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "{0:G5}:{1}:{2:G4}:{3:G4}:{4}{5}",
                    BevelAmount, BevelSegments, BevelAngleLimitDeg, BevelProfile,
                    BevelClampOverlap ? 1 : 0, BevelSmooth ? 1 : 0);
                break;

            case MeshModifierType.Shrinkwrap:
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "{0}:{1}:{2}:{3:G5}:{4:G4}:{5}:{6}:{7}:{8:G4},{9:G4},{10:G4}:{11:G4},{12:G4},{13:G4}:{14:G4},{15:G4},{16:G4}",
                    (int)ShrinkwrapMode, (int)ShrinkwrapSnap, (int)ShrinkwrapAxis, ShrinkwrapOffset, ShrinkwrapMix,
                    (int)TargetSource, TargetLayer, (int)TargetPrimitive,
                    TargetPosX, TargetPosY, TargetPosZ,
                    TargetRotX, TargetRotY, TargetRotZ,
                    TargetScaleX, TargetScaleY, TargetScaleZ);
                break;

            case MeshModifierType.SubdivisionSimple:
            case MeshModifierType.SubdivisionCatmullClark:
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "{0}:{1}{2}", SubdivLevels, SubdivSmoothShading ? 1 : 0, SubdivKeepCorners ? 1 : 0);
                break;

            case MeshModifierType.SimpleDeform:
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "{0}:{1}:{2:G5}:{3:G5}:{4:G4}:{5:G4}:{6}{7}{8}",
                    (int)SimpleDeformMode, (int)SimpleDeformAxis,
                    SimpleDeformAngleDeg, SimpleDeformFactor,
                    SimpleDeformLimitMin, SimpleDeformLimitMax,
                    SimpleDeformLockX ? 1 : 0, SimpleDeformLockY ? 1 : 0, SimpleDeformLockZ ? 1 : 0);
                break;

            case MeshModifierType.Displace:
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "{0}:{1}:{2}:{3:G5}:{4:G5}:{5:G5}:{6:G4}:{7:G4},{8:G4},{9:G4}:{10}",
                    (int)DisplaceTexture, (int)DisplaceDirection, (int)DisplaceCoord,
                    DisplaceStrength, DisplaceMidlevel, DisplaceScale, DisplaceDetail,
                    DisplaceOffsetX, DisplaceOffsetY, DisplaceOffsetZ, DisplaceImagePath ?? string.Empty);
                break;

            case MeshModifierType.Lattice:
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "{0},{1},{2}:{3}:{4:G5}:{5}:{6}:",
                    LatticeCountX, LatticeCountY, LatticeCountZ, LatticeInterpolation, LatticeStrength,
                    LatticeAutoSubdivide ? 1 : 0, LatticeSubdivideCount);
                if (LatticeOffsets != null)
                {
                    for (int li = 0; li < LatticeOffsets.Length; li++)
                    {
                        if (li > 0) sb.Append(',');
                        sb.AppendFormat(CultureInfo.InvariantCulture, "{0:G5}", LatticeOffsets[li]);
                    }
                }
                break;

            case MeshModifierType.GeometryNodes:
            {
                string gn = GeometryNodesJson ?? string.Empty;
                sb.Append(ModelGpuCache.ComputeStringHash64(gn));
                sb.Append(':');
                sb.Append(gn.Length);
                break;
            }
        }
    }
}

/// <summary>
/// 3Dオブジェクト単位の非破壊モディファイアスタックと JSON シリアライズ。
/// </summary>
public sealed class MeshModifierStack
{
    private const string MagicPrefix = "IMOD1:";

    public int NextId { get; set; } = 1;
    public List<MeshModifierItem> Items { get; set; } = new();

    [JsonIgnore]
    public bool HasEnabledModifiers
    {
        get
        {
            for (int i = 0; i < Items.Count; i++)
                if (Items[i].Enabled) return true;
            return false;
        }
    }

    [JsonIgnore]
    public bool HasSceneDependentEnabledModifiers
    {
        get
        {
            for (int i = 0; i < Items.Count; i++)
                if (Items[i].Enabled && Items[i].IsSceneDependent) return true;
            return false;
        }
    }

    [JsonIgnore]
    public bool HasTimeDependentEnabledModifiers
    {
        get
        {
            for (int i = 0; i < Items.Count; i++)
                if (Items[i].Enabled && Items[i].IsTimeDependent) return true;
            return false;
        }
    }

    public MeshModifierItem AddModifier(MeshModifierType type)
    {
        var item = MeshModifierItem.CreateDefault(type);
        item.Id = Math.Max(1, NextId++);
        Items.Add(item);
        return item;
    }

    public string Serialize()
    {
        if (Items.Count == 0) return string.Empty;
        return MagicPrefix + JsonSerializer.Serialize(this);
    }

    public static bool TryDeserialize(string? data, out MeshModifierStack stack)
    {
        stack = new MeshModifierStack();
        if (string.IsNullOrWhiteSpace(data))
            return false;

        string json = data.StartsWith(MagicPrefix, StringComparison.Ordinal)
            ? data.Substring(MagicPrefix.Length)
            : data;

        try
        {
            var parsed = JsonSerializer.Deserialize<MeshModifierStack>(json);
            if (parsed == null)
                return false;
            parsed.Items ??= new List<MeshModifierItem>();
            int maxId = 0;
            for (int i = 0; i < parsed.Items.Count; i++)
            {
                var it = parsed.Items[i];
                if (it == null)
                {
                    parsed.Items.RemoveAt(i--);
                    continue;
                }
                if (it.Id <= 0) it.Id = ++maxId;
                else if (it.Id > maxId) maxId = it.Id;
                if (string.IsNullOrWhiteSpace(it.Name))
                    it.Name = MeshModifierItem.GetTypeDisplayName(it.Type);
            }
            if (parsed.NextId <= maxId)
                parsed.NextId = maxId + 1;
            stack = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public MeshModifierStack Clone()
    {
        var copy = new MeshModifierStack { NextId = NextId };
        copy.Items.Capacity = Items.Count;
        for (int i = 0; i < Items.Count; i++)
            copy.Items.Add(Items[i].Clone());
        return copy;
    }

    public string ComputeEnabledContentKey(Shading.ShaderEvalTime? evalTime = null)
    {
        if (!HasEnabledModifiers) return string.Empty;
        var sb = new StringBuilder(128);
        for (int i = 0; i < Items.Count; i++)
        {
            if (!Items[i].Enabled) continue;
            if (sb.Length > 0) sb.Append('|');
            Items[i].AppendContentKey(sb);
        }
        if (HasTimeDependentEnabledModifiers && evalTime.HasValue)
        {
            sb.AppendFormat(CultureInfo.InvariantCulture, "|GT:{0}:{1}:{2}",
                evalTime.Value.Frame, evalTime.Value.Length, evalTime.Value.Fps);
        }
        for (int i = 0; i < Items.Count; i++)
        {
            if (Items[i].Enabled && Items[i].Type == MeshModifierType.GeometryNodes)
            {
                sb.Append(BlenderAxisContext.IsBlenderAxisActive ? "|BL1" : "|BL0");
                break;
            }
        }
        return sb.ToString();
    }

    public static bool HasAnyEnabledModifiers(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return false;
        return TryDeserialize(data, out var stack) && stack.HasEnabledModifiers;
    }

    public static bool HasSceneDependentModifiers(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return false;
        return TryDeserialize(data, out var stack) && stack.HasSceneDependentEnabledModifiers;
    }

    public static bool HasTimeDependentModifiers(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return false;
        return TryDeserialize(data, out var stack) && stack.HasTimeDependentEnabledModifiers;
    }

    public static string MergeSerialized(string? staticJson, string? animatedJson)
    {
        if (string.IsNullOrWhiteSpace(animatedJson) ||
            !TryDeserialize(animatedJson, out var animStack) ||
            animStack.Items.Count == 0)
        {
            return staticJson ?? string.Empty;
        }

        if (!TryDeserialize(staticJson, out var merged))
            merged = new MeshModifierStack();

        for (int i = 0; i < animStack.Items.Count; i++)
        {
            var copy = animStack.Items[i].Clone();
            copy.Id = Math.Max(1, merged.NextId++);
            merged.Items.Add(copy);
        }
        return merged.Serialize();
    }

    public static void ApplyMirrorOrigin(MeshModifierStack stack, Vector3 origin)
    {
        for (int i = 0; i < stack.Items.Count; i++)
        {
            var m = stack.Items[i];
            if (m.Type != MeshModifierType.Mirror) continue;
            m.MirrorOriginX = origin.X;
            m.MirrorOriginY = origin.Y;
            m.MirrorOriginZ = origin.Z;
        }
    }

    public static string WithMirrorOrigin(string? serialized, Vector3 origin)
    {
        if (origin.LengthSquared() < 1e-10f || string.IsNullOrWhiteSpace(serialized))
            return serialized ?? string.Empty;
        if (!TryDeserialize(serialized, out var stack))
            return serialized;
        bool hasMirror = false;
        for (int i = 0; i < stack.Items.Count; i++)
        {
            if (stack.Items[i].Enabled && stack.Items[i].Type == MeshModifierType.Mirror)
            {
                hasMirror = true;
                break;
            }
        }
        if (!hasMirror)
            return serialized;
        ApplyMirrorOrigin(stack, origin);
        return stack.Serialize();
    }
}

/// <summary>
/// 他レイヤーの 3D オブジェクトを Boolean / Shrinkwrap ターゲットとして参照するための情報。
/// </summary>
internal sealed class SceneModifierTarget
{
    public int Layer { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public string BaseKey { get; init; } = string.Empty;
    public Matrix4x4 ModelToWorld { get; init; } = Matrix4x4.Identity;
    public float UnitPixelScale { get; init; } = 1f;
    public Func<EditableMesh?>? ResolveBaseMesh { get; init; }
    public string ModifierStackData { get; init; } = string.Empty;
}

/// <summary>
/// フレーム / ビューポート単位のシーン内他レイヤー参照解決コンテキスト。
/// </summary>
internal sealed class SceneModifierContext
{
    private readonly Dictionary<int, SceneModifierTarget> _targetsByLayer = new();

    public Vortice.Direct3D11.ID3D11Device? Device { get; set; }
    public Vortice.Direct3D11.ID3D11DeviceContext? DeviceContext { get; set; }
    public GeometryNodes.AudioFrameMetrics? AudioMetrics { get; set; }
    public Matrix4x4? SceneCameraMatrix { get; set; }
    public Matrix4x4? CameraOverrideMatrix { get; set; }

    public void RegisterTarget(SceneModifierTarget target)
    {
        _targetsByLayer[target.Layer] = target;
    }

    public bool TryGetTarget(int layer, out SceneModifierTarget? target)
        => _targetsByLayer.TryGetValue(layer, out target);

    public IEnumerable<SceneModifierTarget> AllTargets => _targetsByLayer.Values;

    public string ComputeSceneTargetsCacheKey(
        MeshModifierStack stack,
        int selfLayer,
        in Matrix4x4 selfModelToWorld)
    {
        if (!stack.HasSceneDependentEnabledModifiers || !Matrix4x4.Invert(selfModelToWorld, out var invSelf))
            return string.Empty;

        var sb = new StringBuilder(128);
        for (int i = 0; i < stack.Items.Count; i++)
        {
            var mod = stack.Items[i];
            if (!mod.Enabled || !mod.IsSceneDependent) continue;

            if (mod.Type == MeshModifierType.GeometryNodes)
            {
                var objLayers = GeometryNodes.GeometryNodeGraph.GetReferencedObjectLayersSerialized(mod.GeometryNodesJson);
                for (int li = 0; li < objLayers.Count; li++)
                {
                    int tl = objLayers[li];
                    if (tl == selfLayer || !_targetsByLayer.TryGetValue(tl, out var tgtObj))
                    {
                        sb.Append($"gn-missing:{tl};");
                        continue;
                    }
                    var relObj = tgtObj.ModelToWorld * invSelf;
                    sb.AppendFormat(
                        CultureInfo.InvariantCulture,
                        "GNL{0}[{1}|{2}|{3},{4},{5},{6},{7},{8},{9},{10},{11},{12},{13},{14},{15},{16},{17},{18}];",
                        tgtObj.Layer, tgtObj.BaseKey, tgtObj.ModifierStackData,
                        Q(relObj.M11), Q(relObj.M12), Q(relObj.M13), Q(relObj.M14),
                        Q(relObj.M21), Q(relObj.M22), Q(relObj.M23), Q(relObj.M24),
                        Q(relObj.M31), Q(relObj.M32), Q(relObj.M33), Q(relObj.M34),
                        Q(relObj.M41), Q(relObj.M42), Q(relObj.M43), Q(relObj.M44));
                }

                var texLayers = GeometryNodes.GeometryNodeGraph.GetReferencedLayerTextureLayersSerialized(mod.GeometryNodesJson);
                if (texLayers.Count > 0)
                {
                    long seq = Shading.LayerTextureRegistry.GetFrameSequence(Device);
                    sb.Append("GNT").Append(seq).Append('[');
                    for (int ti = 0; ti < texLayers.Count; ti++)
                    {
                        if (ti > 0) sb.Append(',');
                        sb.Append(texLayers[ti]);
                    }
                    sb.Append("];");
                }

                if (GeometryNodes.GeometryNodeGraph.HasAudioDependencySerialized(mod.GeometryNodesJson))
                {
                    var am = AudioMetrics ?? GeometryNodes.AudioFrameMetrics.Silent;
                    sb.AppendFormat(CultureInfo.InvariantCulture, "GNA{0}:{1}:{2};",
                        am.Frame, Q(am.Level), Q(am.Peak));
                }

                if (GeometryNodes.GeometryNodeGraph.HasCameraDependencySerialized(mod.GeometryNodesJson))
                {
                    var cm = SceneCameraMatrix ?? Matrix4x4.Identity;
                    sb.AppendFormat(
                        CultureInfo.InvariantCulture,
                        "GNC[{0},{1},{2},{3},{4},{5},{6},{7},{8},{9},{10},{11}];",
                        Q(cm.M11), Q(cm.M12), Q(cm.M13),
                        Q(cm.M21), Q(cm.M22), Q(cm.M23),
                        Q(cm.M31), Q(cm.M32), Q(cm.M33),
                        Q(cm.M41), Q(cm.M42), Q(cm.M43));
                }
                continue;
            }

            if (mod.TargetLayer == selfLayer || !_targetsByLayer.TryGetValue(mod.TargetLayer, out var tgt))
            {
                sb.Append($"missing:{mod.TargetLayer};");
                continue;
            }
            var rel = tgt.ModelToWorld * invSelf;
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "L{0}[{1}|{2}|{3},{4},{5},{6},{7},{8},{9},{10},{11},{12},{13},{14},{15},{16},{17},{18}];",
                tgt.Layer, tgt.BaseKey, tgt.ModifierStackData,
                Q(rel.M11), Q(rel.M12), Q(rel.M13), Q(rel.M14),
                Q(rel.M21), Q(rel.M22), Q(rel.M23), Q(rel.M24),
                Q(rel.M31), Q(rel.M32), Q(rel.M33), Q(rel.M34),
                Q(rel.M41), Q(rel.M42), Q(rel.M43), Q(rel.M44));
        }
        return sb.ToString();
    }

    public bool TryResolveTargetMeshOriginalSpace(
        int targetLayer,
        int requesterLayer,
        out EditableMesh? targetMesh,
        HashSet<int>? visitingLayers = null)
        => TryResolveTargetEvaluatedMesh(targetLayer, requesterLayer, visitingLayers, out targetMesh, out _);

    private bool TryResolveTargetEvaluatedMesh(
        int targetLayer,
        int requesterLayer,
        HashSet<int>? visitingLayers,
        out EditableMesh? evaluatedTarget,
        out SceneModifierTarget? resolvedTarget)
    {
        evaluatedTarget = null;
        resolvedTarget = null;
        if (targetLayer == requesterLayer) return false;
        if (!_targetsByLayer.TryGetValue(targetLayer, out var tgt)) return false;

        visitingLayers ??= new HashSet<int>();
        if (!visitingLayers.Add(targetLayer))
            return false;

        try
        {
            var baseMesh = tgt.ResolveBaseMesh?.Invoke();
            if (baseMesh == null || baseMesh.Vertices.Count == 0)
                return false;

            if (MeshModifierStack.TryDeserialize(tgt.ModifierStackData, out var targetStack) &&
                targetStack.HasEnabledModifiers)
            {
                evaluatedTarget = MeshModifierEvaluator.Evaluate(
                    baseMesh, targetStack, this, tgt.Layer, tgt.ModelToWorld, visitingLayers);
            }
            else
            {
                evaluatedTarget = baseMesh.Clone();
            }

            resolvedTarget = tgt;
            return true;
        }
        finally
        {
            visitingLayers.Remove(targetLayer);
        }
    }

    public bool TryResolveTargetMeshInLocalSpace(
        int targetLayer,
        int requesterLayer,
        in Matrix4x4 requesterModelToWorld,
        out EditableMesh? targetMeshInRequesterLocal,
        out string cacheToken,
        HashSet<int>? visitingLayers = null)
    {
        targetMeshInRequesterLocal = null;
        cacheToken = string.Empty;

        if (!Matrix4x4.Invert(requesterModelToWorld, out var invReq))
            return false;
        if (!TryResolveTargetEvaluatedMesh(targetLayer, requesterLayer, visitingLayers, out var evaluatedTarget, out var tgt) ||
            evaluatedTarget == null || tgt == null)
        {
            return false;
        }

        var relMat = tgt.ModelToWorld * invReq;
        TransformMeshInPlace(evaluatedTarget, relMat);

        cacheToken = string.Format(
            CultureInfo.InvariantCulture,
            "L{0}:{1}:{2}:{3},{4},{5},{6},{7},{8},{9},{10},{11},{12},{13},{14}",
            tgt.Layer, tgt.BaseKey, tgt.ModifierStackData,
            Q(relMat.M11), Q(relMat.M12), Q(relMat.M13),
            Q(relMat.M21), Q(relMat.M22), Q(relMat.M23),
            Q(relMat.M31), Q(relMat.M32), Q(relMat.M33),
            Q(relMat.M41), Q(relMat.M42), Q(relMat.M43));

        targetMeshInRequesterLocal = evaluatedTarget;
        return true;
    }

    internal static void TransformMeshInPlace(EditableMesh mesh, in Matrix4x4 mat)
    {
        bool flipWinding = mat.GetDeterminant() < 0f;
        for (int i = 0; i < mesh.Vertices.Count; i++)
        {
            var v = mesh.Vertices[i];
            v.Position = Vector3.Transform(v.Position, mat);
            Vector3 n = Vector3.TransformNormal(v.Normal, mat);
            float lsq = n.LengthSquared();
            v.Normal = lsq > 1e-10f ? n / MathF.Sqrt(lsq) : Vector3.UnitY;
        }
        if (flipWinding)
        {
            for (int fi = 0; fi < mesh.Faces.Count; fi++)
            {
                var f = mesh.Faces[fi];
                f.VertexIndices.Reverse();
                f.FaceUVs.Reverse();
                f.FaceCornerNormals?.Reverse();
            }
        }
        for (int fi = 0; fi < mesh.Faces.Count; fi++)
        {
            var cn = mesh.Faces[fi].FaceCornerNormals;
            if (cn != null)
            {
                for (int k = 0; k < cn.Count; k++)
                {
                    Vector3 t = Vector3.TransformNormal(cn[k], mat);
                    float lsq = t.LengthSquared();
                    cn[k] = lsq > 1e-10f ? t / MathF.Sqrt(lsq) : Vector3.UnitY;
                }
            }
        }
        mesh.RecalculateNormals();
    }

    private static long Q(float v) => (long)Math.Round(v * 10000.0);
}
