using System.Numerics;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modeling;
using YukkuriMovieMaker.Commons;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D;

/// <summary>
/// Viewport3D / MeshEditSession / Manipulator から共通に扱う 3D形状パラメータ契約。
/// D3DModelShapeParameter と D3DPrimitiveShapeParameter の双方が実装する。
/// </summary>
internal interface ID3DModelTransformParameter
{
    Animation ModelScale { get; }
    Animation ScaleX { get; }
    Animation ScaleY { get; }
    Animation ScaleZ { get; }
    Animation LocalRotX { get; }
    Animation LocalRotY { get; }
    Animation LocalRotZ { get; }

    bool NormalizeSize { get; }
    bool GroundToOrigin { get; }
    Animation UnitScale { get; }

    string FilePath { get; }
    string EmbeddedMeshData { get; set; }
    string ModifierStackData { get; set; }
    string PartVisibilityData { get => string.Empty; set { } }
    string CustomShapeKeysData { get => string.Empty; set { } }
    string CustomRigData { get => string.Empty; set { } }
    string VmdFilePath { get => string.Empty; set { } }
    string BonePoseTimelineData { get => string.Empty; set { } }
    Animation RigPoseWeight { get; }
    System.Collections.Immutable.ImmutableList<Rigging.BoneTrackEntry> BoneTracks { get; set; }

    Rigging.CustomRigStore GetParsedCustomRigStore()
        => Rigging.CustomRigStore.Deserialize(CustomRigData);

    Rigging.SkeletonData? ResolveEffectiveSkeleton(
        Rigging.SkeletonData? baseSkel,
        ModelVertex[]? vertices = null,
        uint[]? indices = null)
        => baseSkel;

    Rigging.BonePoseTimeline GetParsedBonePoseTimeline()
        => Rigging.BonePoseTimeline.Deserialize(BonePoseTimelineData);

    Rigging.BonePoseTimeline CloneBonePoseTimeline()
        => Rigging.BonePoseTimeline.Deserialize(BonePoseTimelineData);

    System.Collections.Generic.IReadOnlyList<(string Name, float Weight)> EvaluateShapeKeyWeights(long frame, long length, int fps)
        => System.Array.Empty<(string Name, float Weight)>();

    void EvaluateRigState(
        long frame,
        long length,
        int fps,
        Rigging.SkeletonData? skeleton,
        ShapeKeys.ShapeKeyData[]? availableKeys,
        out System.Collections.Generic.Dictionary<string, Rigging.BoneLocalTransform>? bonePose,
        out float rigWeight,
        out System.Collections.Generic.List<(string Name, float Weight)>? mergedShapeWeights)
    {
        bonePose = null;
        rigWeight = 1f;
        var sk = EvaluateShapeKeyWeights(frame, length, fps);
        mergedShapeWeights = sk.Count > 0 ? new System.Collections.Generic.List<(string, float)>(sk) : null;
    }

    void EvaluateRigStateWithLiveOverrides(
        long frame,
        long length,
        int fps,
        Rigging.SkeletonData? skeleton,
        ShapeKeys.ShapeKeyData[]? availableKeys,
        System.Collections.Generic.IReadOnlyDictionary<string, Rigging.BoneLocalTransform>? liveOverrides,
        out System.Collections.Generic.Dictionary<string, Rigging.BoneLocalTransform>? bonePose,
        out float rigWeight,
        out System.Collections.Generic.List<(string Name, float Weight)>? mergedShapeWeights)
        => EvaluateRigState(frame, length, fps, skeleton, availableKeys, out bonePose, out rigWeight, out mergedShapeWeights);

    EditableMesh CreateDefaultEditableMesh();
}

/// <summary>
/// DepthSortRendererPatch からモデルの現在データ・パスを取得するための共通ソース契約。
/// </summary>
internal interface ID3DBuiltInModelSource
{
    string FilePath { get; }
    string EmbeddedMeshData { get; }
    string ModifierStackData { get; }
    string PartVisibilityData => string.Empty;
    string CustomShapeKeysData => string.Empty;
    string CustomRigData => string.Empty;
    System.Collections.Generic.IReadOnlyList<(string Name, float Weight)> LastShapeKeyWeights
        => System.Array.Empty<(string Name, float Weight)>();
    System.Collections.Generic.IReadOnlyDictionary<string, Rigging.BoneLocalTransform>? LastBonePose => null;
    float LastRigWeight => 1f;
    bool NeedsRigRuntimeContext => false;
    Rigging.AutoLipSyncMode ActiveLipSyncMode => Rigging.AutoLipSyncMode.Off;
    string ActiveLipSyncCharacterName => string.Empty;
    float ActiveLipSyncGain => 1f;
    ObjModelData? BaseModelData => LastModelData;
    ObjModelData? LastModelData { get; }
    ObjModelData? ResolveDeformedModelData(
        Vortice.Direct3D11.ID3D11Device? d3d,
        Vortice.Direct3D11.ID3D11DeviceContext? ctx)
        => LastModelData;
    ObjModelData? ResolveDeformedModelData(
        Vortice.Direct3D11.ID3D11Device? d3d,
        Vortice.Direct3D11.ID3D11DeviceContext? ctx,
        in Rigging.RigRuntimeContext runtimeCtx)
        => ResolveDeformedModelData(d3d, ctx);
}
