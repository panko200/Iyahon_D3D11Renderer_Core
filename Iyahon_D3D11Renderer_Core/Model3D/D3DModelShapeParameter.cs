using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using System.Windows.Media;
using Iyahon_D3D11Renderer_Core.Model3D.Parsers;
using Iyahon_D3D11Renderer_Core.Model3D.ShapeKeys;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.ItemEditor.CustomVisibilityAttributes;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Shape;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Settings;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D;

internal class D3DModelShapeParameter : ShapeParameterBase, ID3DModelTransformParameter
{
    [Display(GroupName = "モデル設定", Name = "ファイル", Description = "OBJ / GLB / GLTF / VRM / FBX / PMX / PMD / STL / PLY / 3MF を読み込みます。")]
    [FileSelector(FileGroupType.None, CustomFilterName = "3Dモデル", CustomFilterValue = ModelParserDispatcher.FileDialogFilter)]
    public string FilePath
    {
        get => filePath;
        set
        {
            string next = value ?? string.Empty;
            if (!string.Equals(filePath, next, StringComparison.Ordinal))
            {
                string prev = filePath;
                Set(ref filePath, next);
                if (!string.IsNullOrEmpty(embeddedMeshData))
                {
                    bool shouldClear;
                    if (Viewport3D.Modeling.EditableMesh.TryReadSourceFilePath(embeddedMeshData, out var embSourcePath) &&
                        embSourcePath != null)
                    {
                        shouldClear = !string.Equals(embSourcePath, next, StringComparison.OrdinalIgnoreCase);
                    }
                    else
                    {
                        shouldClear = !string.IsNullOrEmpty(prev);
                    }
                    if (shouldClear)
                    {
                        EmbeddedMeshData = string.Empty;
                    }
                }
            }
        }
    }
    private string filePath = string.Empty;

    [Display(GroupName = "モデル設定", Name = "サイズ正規化", Description = "ONにするとモデルの最大幅を基準サイズへ自動正規化します。OFFでモデル原寸×単位スケールを使用します。")]
    [ToggleSlider]
    public bool NormalizeSize
    {
        get => normalizeSize;
        set => Set(ref normalizeSize, value);
    }
    private bool normalizeSize = true;

    [Display(GroupName = "モデル設定", Name = "単位スケール", Description = "サイズ正規化OFF時に 1 ワールド単位を何 px とみなすかを指定します（1m=100 など）。")]
    [AnimationSlider("F1", "px", 0.1, 1000)]
    [ShowPropertyEditorWhen(nameof(NormalizeSize), false)]
    public Animation UnitScale { get; } = new Animation(100.0, 0.1, 10000);

    [Display(GroupName = "モデル設定", Name = "底面基準配置", Description = "ONにするとモデルの底面（接地面）を原点Y=0に合わせて床・机の上に置きやすくします。")]
    [ToggleSlider]
    public bool GroundToOrigin
    {
        get => groundToOrigin;
        set => Set(ref groundToOrigin, value);
    }
    private bool groundToOrigin = false;

    [Display(GroupName = "モデル設定", Name = "倍率")]
    [AnimationSlider("F1", "%", 0, 400)]
    public Animation ModelScale { get; } = new Animation(100.0, 0, 100000);

    [Display(GroupName = "ローカル調整", Name = "拡大率 X")]
    [AnimationSlider("F1", "%", 0, 400)]
    public Animation ScaleX { get; } = new Animation(100.0, 0, 100000);

    [Display(GroupName = "ローカル調整", Name = "拡大率 Y")]
    [AnimationSlider("F1", "%", 0, 400)]
    public Animation ScaleY { get; } = new Animation(100.0, 0, 100000);

    [Display(GroupName = "ローカル調整", Name = "拡大率 Z")]
    [AnimationSlider("F1", "%", 0, 400)]
    public Animation ScaleZ { get; } = new Animation(100.0, 0, 100000);

    [Display(GroupName = "ローカル調整", Name = "モデル回転 X")]
    [AnimationSlider("F1", "°", -360, 360)]
    public Animation LocalRotX { get; } = new Animation(0.0, -100000, 100000);

    [Display(GroupName = "ローカル調整", Name = "モデル回転 Y")]
    [AnimationSlider("F1", "°", -360, 360)]
    public Animation LocalRotY { get; } = new Animation(0.0, -100000, 100000);

    [Display(GroupName = "ローカル調整", Name = "モデル回転 Z")]
    [AnimationSlider("F1", "°", -360, 360)]
    public Animation LocalRotZ { get; } = new Animation(0.0, -100000, 100000);

    [Display(GroupName = "質感・マテリアル", Name = "色合い")]
    [ColorPicker]
    public Color TintColor
    {
        get => tintColor;
        set => Set(ref tintColor, value);
    }
    private Color tintColor = Colors.White;

    [Display(GroupName = "質感・マテリアル", Name = "PBR上書き", Description = "ONにするとモデルのMetallic / Roughnessを一括で指定値に上書きします。")]
    [ToggleSlider]
    public bool OverrideMaterial
    {
        get => overrideMaterial;
        set => Set(ref overrideMaterial, value);
    }
    private bool overrideMaterial = false;

    [Display(GroupName = "質感・マテリアル", Name = "金属度")]
    [AnimationSlider("F2", "", 0, 1)]
    [ShowPropertyEditorWhen(nameof(OverrideMaterial), true)]
    public Animation Metallic { get; } = new Animation(0.0, 0, 1);

    [Display(GroupName = "質感・マテリアル", Name = "粗さ")]
    [AnimationSlider("F2", "", 0.04, 1)]
    [ShowPropertyEditorWhen(nameof(OverrideMaterial), true)]
    public Animation Roughness { get; } = new Animation(0.5, 0.04, 1);

    [Display(GroupName = "質感・マテリアル", Name = "自己発光倍率", Description = "モデルが持つEmissive（発光マテリアル）の強さ倍率です。")]
    [AnimationSlider("F2", "", 0, 10)]
    public Animation EmissiveIntensity { get; } = new Animation(1.0, 0, 20);

    [Display(GroupName = "質感・マテリアル", Name = "背面カリング", Description = "ONにすると裏向きのポリゴンをスキップして高速化します（薄い葉や片面モデルで透ける場合はOFF）。")]
    [ToggleSlider]
    public bool CullBackface
    {
        get => cullBackface;
        set => Set(ref cullBackface, value);
    }
    private bool cullBackface = false;

    [Display(GroupName = "シェイプキー (表情・モーフ)", Description = "モデルの表情・口パク・自作シェイプキーをアニメーションスライダーで制御します。")]
    [ShapeKeyStackEditor]
    public ImmutableList<ShapeKeyTrackEntry> ShapeKeys
    {
        get => shapeKeys;
        set => Set(ref shapeKeys, value ?? ImmutableList<ShapeKeyTrackEntry>.Empty);
    }
    private ImmutableList<ShapeKeyTrackEntry> shapeKeys = ImmutableList<ShapeKeyTrackEntry>.Empty;

    [System.ComponentModel.Browsable(false)]
    public string CustomShapeKeysData
    {
        get => customShapeKeysData;
        set => Set(ref customShapeKeysData, value ?? string.Empty);
    }
    private string customShapeKeysData = string.Empty;

    [System.ComponentModel.Browsable(false)]
    public string CustomRigData
    {
        get => customRigData;
        set
        {
            string next = value ?? string.Empty;
            if (Set(ref customRigData, next))
            {
                _cachedRigStore = null;
                _cachedEffectiveSkel = null;
            }
        }
    }
    private string customRigData = string.Empty;

    private sealed record CachedRigStoreEntry(string Raw, Rigging.CustomRigStore Store);
    private sealed record CachedEffectiveSkelEntry(string Raw, Rigging.SkeletonData? BaseSkel, int VertCount, Rigging.SkeletonData? Effective);
    private volatile CachedRigStoreEntry? _cachedRigStore;
    private volatile CachedEffectiveSkelEntry? _cachedEffectiveSkel;

    public Rigging.CustomRigStore GetParsedCustomRigStore()
    {
        string raw = customRigData ?? string.Empty;
        var cached = _cachedRigStore;
        if (cached == null || !string.Equals(cached.Raw, raw, StringComparison.Ordinal))
        {
            cached = new CachedRigStoreEntry(raw, Rigging.CustomRigStore.Deserialize(raw));
            _cachedRigStore = cached;
        }
        return cached.Store;
    }

    public Rigging.SkeletonData? ResolveEffectiveSkeleton(
        Rigging.SkeletonData? baseSkel,
        ModelVertex[]? vertices = null,
        uint[]? indices = null)
    {
        string raw = customRigData ?? string.Empty;
        if (string.IsNullOrEmpty(raw))
            return baseSkel;

        int vCount = vertices?.Length ?? 0;
        var cached = _cachedEffectiveSkel;
        if (cached != null &&
            string.Equals(cached.Raw, raw, StringComparison.Ordinal) &&
            ReferenceEquals(cached.BaseSkel, baseSkel) &&
            (vCount == 0 || cached.VertCount == vCount))
        {
            return cached.Effective;
        }

        var store = GetParsedCustomRigStore();
        var eff = store.ResolveEffectiveSkeleton(baseSkel, vertices, indices);
        _cachedEffectiveSkel = new CachedEffectiveSkelEntry(raw, baseSkel, vCount, eff);
        return eff;
    }

    [Display(GroupName = "ボーン・モーション (リグ)", Name = "VMDモーション", Description = "MMD用VMDモーションファイル（.vmd）を読み込んでボーンと表情を動かします。PMXは直接適用、GLB/VRM/FBXはHumanoid自動リターゲット対応。")]
    [FileSelector(FileGroupType.None, CustomFilterName = "VMDモーション", CustomFilterValue = "*.vmd")]
    public string VmdFilePath
    {
        get => vmdFilePath;
        set => Set(ref vmdFilePath, value ?? string.Empty);
    }
    private string vmdFilePath = string.Empty;

    [Display(GroupName = "ボーン・モーション (リグ)", Name = "VMD表情も適用", Description = "ONにするとVMDファイルに含まれるモーフ（表情・口パク）キーも自動でシェイプキーへ適用します。")]
    [ToggleSlider]
    public bool VmdApplyMorphs
    {
        get => vmdApplyMorphs;
        set => Set(ref vmdApplyMorphs, value);
    }
    private bool vmdApplyMorphs = true;

    [Display(GroupName = "ボーン・モーション (リグ)", Name = "VMDループ再生", Description = "ONにするとVMDモーション末尾到達後に先頭へループ再生します。")]
    [ToggleSlider]
    public bool VmdLoop
    {
        get => vmdLoop;
        set => Set(ref vmdLoop, value);
    }
    private bool vmdLoop = false;

    [Display(GroupName = "ボーン・モーション (リグ)", Name = "VMD再生速度")]
    [AnimationSlider("F2", "倍", 0, 4)]
    public Animation VmdSpeed { get; } = new Animation(1.0, 0.0, 10.0);

    [Display(GroupName = "ボーン・モーション (リグ)", Name = "VMDオフセット", Description = "VMDの開始フレームをずらします（30fps基準）。")]
    [AnimationSlider("F0", "F", -3000, 3000)]
    public Animation VmdOffsetFrame { get; } = new Animation(0.0, -100000, 100000);

    [Display(GroupName = "ボーン・モーション (リグ)", Name = "ポーズ適用率", Description = "ボーンポーズ／VMDモーション全体のブレンド強さです（0%=元ポーズ、100%=完全適用）。")]
    [AnimationSlider("F0", "%", 0, 100)]
    public Animation RigPoseWeight { get; } = new Animation(100.0, 0.0, 100.0);

    [System.ComponentModel.Browsable(false)]
    public string BonePoseTimelineData
    {
        get => bonePoseTimelineData;
        set
        {
            string next = value ?? string.Empty;
            if (Set(ref bonePoseTimelineData, next))
            {
                _cachedPose = null;
            }
        }
    }
    private string bonePoseTimelineData = string.Empty;

    [Display(GroupName = "ボーン・モーション (リグ)", Description = "追加したボーンの回転・移動をYMM4のアニメーションスライダーで制御します。")]
    [Rigging.BonePoseStackEditor]
    public ImmutableList<Rigging.BoneTrackEntry> BoneTracks
    {
        get => boneTracks;
        set => Set(ref boneTracks, value ?? ImmutableList<Rigging.BoneTrackEntry>.Empty);
    }
    private ImmutableList<Rigging.BoneTrackEntry> boneTracks = ImmutableList<Rigging.BoneTrackEntry>.Empty;

    [Display(GroupName = "揺れもの物理 (SpringBone)", Name = "揺れもの有効", Description = "髪・スカート・リボン・尻尾・羽などのボーンを物理演算（Verlet）で揺らします。PMX剛体・VRM SpringBoneは自動読込、GLB/FBXも名前から自動検出します。")]
    [ToggleSlider]
    public bool EnableSpringBone
    {
        get => enableSpringBone;
        set => Set(ref enableSpringBone, value);
    }
    private bool enableSpringBone = false;

    [Display(GroupName = "揺れもの物理 (SpringBone)", Name = "硬さ", Description = "元ポーズへ戻ろうとする力の倍率です。")]
    [AnimationSlider("F2", "倍", 0.1, 3.0)]
    [ShowPropertyEditorWhen(nameof(EnableSpringBone), true)]
    public Animation SpringStiffness { get; } = new Animation(1.0, 0.05, 10.0);

    [Display(GroupName = "揺れもの物理 (SpringBone)", Name = "減衰", Description = "揺れを抑える空気抵抗の倍率です。")]
    [AnimationSlider("F2", "倍", 0.1, 3.0)]
    [ShowPropertyEditorWhen(nameof(EnableSpringBone), true)]
    public Animation SpringDrag { get; } = new Animation(1.0, 0.05, 5.0);

    [Display(GroupName = "揺れもの物理 (SpringBone)", Name = "重力", Description = "重力の影響倍率です。")]
    [AnimationSlider("F2", "倍", 0.0, 3.0)]
    [ShowPropertyEditorWhen(nameof(EnableSpringBone), true)]
    public Animation SpringGravity { get; } = new Animation(1.0, 0.0, 5.0);

    [Display(GroupName = "揺れもの物理 (SpringBone)", Name = "風の強さ", Description = "決定論的な風（うねり付き）の強さです。書き出し時も再現されます。")]
    [AnimationSlider("F2", "", 0.0, 3.0)]
    [ShowPropertyEditorWhen(nameof(EnableSpringBone), true)]
    public Animation SpringWindStrength { get; } = new Animation(0.0, 0.0, 10.0);

    [Display(GroupName = "揺れもの物理 (SpringBone)", Name = "風の向き", Description = "水平面の風向き角度（0°=+Z正面方向、90°=+X左方向）です。")]
    [AnimationSlider("F0", "°", -180, 180)]
    [ShowPropertyEditorWhen(nameof(EnableSpringBone), true)]
    public Animation SpringWindDirection { get; } = new Animation(0.0, -3600, 3600);

    [Display(GroupName = "揺れもの物理 (SpringBone)", Name = "当たり判定", Description = "ONにすると頭・胴体・脚などのコライダーで髪やスカートの貫通を抑えます。")]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(EnableSpringBone), true)]
    public bool SpringEnableColliders
    {
        get => springEnableColliders;
        set => Set(ref springEnableColliders, value);
    }
    private bool springEnableColliders = true;

    [Display(GroupName = "自動リップシンク・まばたき", Name = "自動リップシンク", Description = "YMM4のボイスアイテム音素（LipSyncFrames）またはタイムライン音声波形から口パクを自動生成します。手動シェイプキーが優先されます。")]
    [EnumComboBox]
    public Rigging.AutoLipSyncMode LipSyncMode
    {
        get => lipSyncMode;
        set => Set(ref lipSyncMode, value, nameof(LipSyncMode), nameof(IsVoiceLipSyncMode));
    }
    private Rigging.AutoLipSyncMode lipSyncMode = Rigging.AutoLipSyncMode.Off;

    [System.ComponentModel.Browsable(false)]
    public bool IsVoiceLipSyncMode => lipSyncMode is Rigging.AutoLipSyncMode.AutoVoiceAndAudio or Rigging.AutoLipSyncMode.VoiceItemOnly;

    [Display(GroupName = "自動リップシンク・まばたき", Name = "対象キャラ名", Description = "空欄なら全ボイスアイテムに反応。指定するとそのキャラ名を含むボイスのみ口パクします。")]
    [TextEditor(AcceptsReturn = false)]
    [ShowPropertyEditorWhen(nameof(IsVoiceLipSyncMode), true)]
    public string LipSyncCharacterName
    {
        get => lipSyncCharacterName;
        set => Set(ref lipSyncCharacterName, value ?? string.Empty);
    }
    private string lipSyncCharacterName = string.Empty;

    [Display(GroupName = "自動リップシンク・まばたき", Name = "口パク感度")]
    [AnimationSlider("F2", "倍", 0.1, 3.0)]
    public Animation LipSyncGain { get; } = new Animation(1.0, 0.0, 5.0);

    [Display(GroupName = "自動リップシンク・まばたき", Name = "自動まばたき", Description = "決定論的な間隔で自然にまばたき（たまにダブルまばたき）します。手動シェイプキーが優先されます。")]
    [ToggleSlider]
    public bool EnableAutoBlink
    {
        get => enableAutoBlink;
        set => Set(ref enableAutoBlink, value);
    }
    private bool enableAutoBlink = false;

    [Display(GroupName = "自動リップシンク・まばたき", Name = "まばたき間隔")]
    [AnimationSlider("F1", "秒", 1.0, 10.0)]
    [ShowPropertyEditorWhen(nameof(EnableAutoBlink), true)]
    public Animation AutoBlinkInterval { get; } = new Animation(3.5, 1.0, 12.0);

    public Rigging.SpringBone.SpringBoneSettings EvaluateSpringSettings(long frame, long length, int fps)
    {
        if (!enableSpringBone) return Rigging.SpringBone.SpringBoneSettings.Disabled;
        return new Rigging.SpringBone.SpringBoneSettings
        {
            Enabled = true,
            StiffnessScale = (float)SpringStiffness.GetValue(frame, length, fps),
            DragScale = (float)SpringDrag.GetValue(frame, length, fps),
            GravityScale = (float)SpringGravity.GetValue(frame, length, fps),
            WindStrength = (float)SpringWindStrength.GetValue(frame, length, fps),
            WindDirectionDeg = (float)SpringWindDirection.GetValue(frame, length, fps),
            EnableColliders = springEnableColliders,
        };
    }

    public float EvaluateAutoBlinkWeight(long sceneFrame, long itemFrame, long length, int fps)
    {
        if (!enableAutoBlink) return 0f;
        float interval = (float)AutoBlinkInterval.GetValue(itemFrame, length, fps);
        return Rigging.AutoLipSyncAndBlinkEvaluator.EvaluateAutoBlink(sceneFrame, fps, interval);
    }

    private sealed record CachedBonePose(string Raw, Rigging.BonePoseTimeline Timeline);
    private volatile CachedBonePose? _cachedPose;

    public Rigging.BonePoseTimeline GetParsedBonePoseTimeline()
    {
        string raw = bonePoseTimelineData ?? string.Empty;
        var cached = _cachedPose;
        if (cached == null || !string.Equals(cached.Raw, raw, StringComparison.Ordinal))
        {
            cached = new CachedBonePose(raw, Rigging.BonePoseTimeline.Deserialize(raw));
            _cachedPose = cached;
        }
        return cached.Timeline;
    }

    public Rigging.BonePoseTimeline CloneBonePoseTimeline()
        => Rigging.BonePoseTimeline.Deserialize(bonePoseTimelineData);

    public void EvaluateRigState(
        long frame,
        long length,
        int fps,
        Rigging.SkeletonData? skeleton,
        ShapeKeys.ShapeKeyData[]? availableKeys,
        out System.Collections.Generic.Dictionary<string, Rigging.BoneLocalTransform>? bonePose,
        out float rigWeight,
        out System.Collections.Generic.List<(string Name, float Weight)>? mergedShapeWeights)
        => EvaluateRigStateWithLiveOverrides(
            frame, length, fps, skeleton, availableKeys,
            liveOverrides: null, out bonePose, out rigWeight, out mergedShapeWeights);

    public void EvaluateRigStateWithLiveOverrides(
        long frame,
        long length,
        int fps,
        Rigging.SkeletonData? skeleton,
        ShapeKeys.ShapeKeyData[]? availableKeys,
        IReadOnlyDictionary<string, Rigging.BoneLocalTransform>? liveOverrides,
        out System.Collections.Generic.Dictionary<string, Rigging.BoneLocalTransform>? bonePose,
        out float rigWeight,
        out System.Collections.Generic.List<(string Name, float Weight)>? mergedShapeWeights)
    {
        bonePose = null;
        rigWeight = Math.Clamp((float)(RigPoseWeight.GetValue(frame, length, fps) / 100.0), 0f, 1f);

        var manualWeights = EvaluateShapeKeyWeights(frame, length, fps);
        mergedShapeWeights = manualWeights.Count > 0 ? new List<(string Name, float Weight)>(manualWeights) : null;

        // 1. VMD motion (bone + optional morphs)
        float vmdFrame = 0f;
        if (!string.IsNullOrWhiteSpace(vmdFilePath))
        {
            var clip = Rigging.VmdMotionCache.GetOrLoad(vmdFilePath);
            if (clip != null)
            {
                double speed = VmdSpeed.GetValue(frame, length, fps);
                double offset = VmdOffsetFrame.GetValue(frame, length, fps);
                double sec = fps > 0 ? (double)frame / fps : 0.0;
                double f30 = sec * 30.0 * speed + offset;
                if (vmdLoop && clip.MaxFrame > 0)
                {
                    double mod = f30 % clip.MaxFrame;
                    if (mod < 0) mod += clip.MaxFrame;
                    f30 = mod;
                }
                else
                {
                    f30 = Math.Clamp(f30, 0.0, clip.MaxFrame);
                }
                vmdFrame = (float)f30;

                if (skeleton != null && rigWeight > 1e-4f)
                {
                    bonePose ??= new Dictionary<string, Rigging.BoneLocalTransform>(StringComparer.Ordinal);
                    clip.EvaluateBones(vmdFrame, skeleton, bonePose);
                }

                if (vmdApplyMorphs && availableKeys is { Length: > 0 })
                {
                    var vmdMorphs = new List<(string Name, float Weight)>();
                    clip.EvaluateMorphs(vmdFrame, availableKeys, vmdMorphs);
                    if (vmdMorphs.Count > 0)
                    {
                        mergedShapeWeights ??= new List<(string Name, float Weight)>(vmdMorphs.Count);
                        var manualNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        for (int i = 0; i < manualWeights.Count; i++)
                            manualNames.Add(manualWeights[i].Name);
                        for (int i = 0; i < vmdMorphs.Count; i++)
                        {
                            // Manual shape key slider overrides VMD morph of the same key
                            if (!manualNames.Contains(vmdMorphs[i].Name))
                                mergedShapeWeights.Add(vmdMorphs[i]);
                        }
                    }
                }
            }
        }

        // 2. Custom BonePoseTimeline overlays VMD bone pose
        if (skeleton != null && !string.IsNullOrEmpty(bonePoseTimelineData))
        {
            var tl = GetParsedBonePoseTimeline();
            if (tl.HasAnyPose)
            {
                bonePose ??= new Dictionary<string, Rigging.BoneLocalTransform>(StringComparer.Ordinal);
                tl.Evaluate(frame, bonePose);
            }
        }

        // Apply live overrides for bones NOT in BoneTracks (matching BonePoseTimeline overlay behavior)
        HashSet<string>? uiBoneNames = null;
        if (skeleton != null && boneTracks.Count > 0)
        {
            uiBoneNames = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < boneTracks.Count; i++)
            {
                var tr = boneTracks[i];
                if (tr != null && !string.IsNullOrEmpty(tr.BoneName))
                    uiBoneNames.Add(tr.BoneName);
            }
        }
        if (skeleton != null && liveOverrides is { Count: > 0 })
        {
            foreach (var kv in liveOverrides)
            {
                if (uiBoneNames != null && uiBoneNames.Contains(kv.Key))
                    continue;
                bonePose ??= new Dictionary<string, Rigging.BoneLocalTransform>(StringComparer.Ordinal);
                if (kv.Value.IsIdentity)
                    bonePose.Remove(kv.Key);
                else
                    bonePose[kv.Key] = kv.Value;
            }
        }

        // 3. YMM4 Shape UI BoneTracks (animation sliders) — compose additively over VMD if present
        if (skeleton != null && boneTracks.Count > 0)
        {
            for (int i = 0; i < boneTracks.Count; i++)
            {
                var tr = boneTracks[i];
                if (tr == null || !tr.IsEnabled || string.IsNullOrEmpty(tr.BoneName)) continue;
                Rigging.BoneLocalTransform lt;
                if (liveOverrides != null && liveOverrides.TryGetValue(tr.BoneName, out var ov))
                    lt = ov;
                else
                    lt = tr.EvaluateLocalTransform(frame, length, fps);
                if (lt.IsIdentity) continue;
                bonePose ??= new Dictionary<string, Rigging.BoneLocalTransform>(StringComparer.Ordinal);
                if (bonePose.TryGetValue(tr.BoneName, out var existing))
                {
                    var p = (existing.HasPosition ? existing.PositionDelta : System.Numerics.Vector3.Zero)
                          + (lt.HasPosition ? lt.PositionDelta : System.Numerics.Vector3.Zero);
                    var r = System.Numerics.Quaternion.Normalize(
                        (existing.HasRotation ? existing.RotationDelta : System.Numerics.Quaternion.Identity)
                        * (lt.HasRotation ? lt.RotationDelta : System.Numerics.Quaternion.Identity));
                    bonePose[tr.BoneName] = Rigging.BoneLocalTransform.FromPose(p, r);
                }
                else
                {
                    bonePose[tr.BoneName] = lt;
                }
            }
        }
    }

    public IReadOnlyList<(string Name, float Weight)> EvaluateShapeKeyWeights(long frame, long length, int fps)
    {
        var list = shapeKeys;
        if (list.Count == 0) return Array.Empty<(string, float)>();
        List<(string Name, float Weight)>? active = null;
        for (int i = 0; i < list.Count; i++)
        {
            var entry = list[i];
            if (entry == null || !entry.IsEnabled || string.IsNullOrEmpty(entry.KeyName)) continue;
            float w = entry.EvaluateWeight(frame, length, fps);
            if (MathF.Abs(w) <= 1e-4f) continue;
            active ??= new List<(string, float)>(Math.Min(list.Count, 8));
            active.Add((entry.KeyName, w));
        }
        return active ?? (IReadOnlyList<(string, float)>)Array.Empty<(string, float)>();
    }

    [System.ComponentModel.Browsable(false)]
    public string EmbeddedMeshData
    {
        get => embeddedMeshData;
        set => Set(ref embeddedMeshData, value);
    }
    private string embeddedMeshData = string.Empty;

    [System.ComponentModel.Browsable(false)]
    public string ModifierStackData
    {
        get => modifierStackData;
        set => Set(ref modifierStackData, value ?? string.Empty);
    }
    private string modifierStackData = string.Empty;

    [System.ComponentModel.Browsable(false)]
    public string PartVisibilityData
    {
        get => partVisibilityData;
        set => Set(ref partVisibilityData, value ?? string.Empty);
    }
    private string partVisibilityData = string.Empty;

    public Viewport3D.Modeling.EditableMesh CreateDefaultEditableMesh()
        => Viewport3D.Modeling.EditableMesh.CreateCube(1f);

    public D3DModelShapeParameter(SharedDataStore? sharedData) : base(sharedData) { }
    public D3DModelShapeParameter() : this(null) { }

    public override IEnumerable<string> CreateMaskExoFilter(
        int keyFrameIndex, ExoOutputDescription desc, ShapeMaskExoOutputDescription shapeMaskDesc)
        => Array.Empty<string>();

    public override IEnumerable<string> CreateShapeItemExoFilter(
        int keyFrameIndex, ExoOutputDescription desc)
        => Array.Empty<string>();

    public override IShapeSource CreateShapeSource(IGraphicsDevicesAndContext devices)
        => new D3DModelShapeSource(devices, this);

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return UnitScale;
        yield return ModelScale;
        yield return ScaleX;
        yield return ScaleY;
        yield return ScaleZ;
        yield return LocalRotX;
        yield return LocalRotY;
        yield return LocalRotZ;
        yield return Metallic;
        yield return Roughness;
        yield return EmissiveIntensity;
        yield return VmdSpeed;
        yield return VmdOffsetFrame;
        yield return RigPoseWeight;
        yield return SpringStiffness;
        yield return SpringDrag;
        yield return SpringGravity;
        yield return SpringWindStrength;
        yield return SpringWindDirection;
        yield return LipSyncGain;
        yield return AutoBlinkInterval;
        foreach (var sk in ShapeKeys)
            yield return sk;
        foreach (var bt in BoneTracks)
            yield return bt;
    }

    protected override void LoadSharedData(SharedDataStore store)
    {
        var data = store.Load<SharedData>();
        if (data is null) return;
        data.CopyTo(this);
    }

    protected override void SaveSharedData(SharedDataStore store)
        => store.Save(new SharedData(this));

    private class SharedData
    {
        public string FilePath { get; set; } = string.Empty;
        public bool NormalizeSize { get; set; } = true;
        public Animation UnitScale { get; } = new Animation(100.0, 0.1, 10000);
        public bool GroundToOrigin { get; set; } = false;
        public Animation ModelScale { get; } = new Animation(100.0, 0, 100000);
        public Animation ScaleX { get; } = new Animation(100.0, 0, 100000);
        public Animation ScaleY { get; } = new Animation(100.0, 0, 100000);
        public Animation ScaleZ { get; } = new Animation(100.0, 0, 100000);
        public Animation LocalRotX { get; } = new Animation(0.0, -100000, 100000);
        public Animation LocalRotY { get; } = new Animation(0.0, -100000, 100000);
        public Animation LocalRotZ { get; } = new Animation(0.0, -100000, 100000);
        public Color TintColor { get; set; } = Colors.White;
        public bool OverrideMaterial { get; set; } = false;
        public Animation Metallic { get; } = new Animation(0.0, 0, 1);
        public Animation Roughness { get; } = new Animation(0.5, 0.04, 1);
        public Animation EmissiveIntensity { get; } = new Animation(1.0, 0, 20);
        public bool CullBackface { get; set; } = false;
        public string EmbeddedMeshData { get; set; } = string.Empty;
        public string ModifierStackData { get; set; } = string.Empty;
        public string PartVisibilityData { get; set; } = string.Empty;
        public string CustomShapeKeysData { get; set; } = string.Empty;
        public string CustomRigData { get; set; } = string.Empty;
        public List<ShapeKeyTrackEntry> ShapeKeys { get; set; } = new();
        public string VmdFilePath { get; set; } = string.Empty;
        public bool VmdApplyMorphs { get; set; } = true;
        public bool VmdLoop { get; set; } = false;
        public Animation VmdSpeed { get; } = new Animation(1.0, 0.0, 10.0);
        public Animation VmdOffsetFrame { get; } = new Animation(0.0, -100000, 100000);
        public Animation RigPoseWeight { get; } = new Animation(100.0, 0.0, 100.0);
        public string BonePoseTimelineData { get; set; } = string.Empty;
        public List<Rigging.BoneTrackEntry> BoneTracks { get; set; } = new();
        public bool EnableSpringBone { get; set; } = false;
        public Animation SpringStiffness { get; } = new Animation(1.0, 0.05, 10.0);
        public Animation SpringDrag { get; } = new Animation(1.0, 0.05, 5.0);
        public Animation SpringGravity { get; } = new Animation(1.0, 0.0, 5.0);
        public Animation SpringWindStrength { get; } = new Animation(0.0, 0.0, 10.0);
        public Animation SpringWindDirection { get; } = new Animation(0.0, -3600, 3600);
        public bool SpringEnableColliders { get; set; } = true;
        public Rigging.AutoLipSyncMode LipSyncMode { get; set; } = Rigging.AutoLipSyncMode.Off;
        public string LipSyncCharacterName { get; set; } = string.Empty;
        public Animation LipSyncGain { get; } = new Animation(1.0, 0.0, 5.0);
        public bool EnableAutoBlink { get; set; } = false;
        public Animation AutoBlinkInterval { get; } = new Animation(3.5, 1.0, 12.0);

        public SharedData() { }

        public SharedData(D3DModelShapeParameter p)
        {
            FilePath = p.FilePath;
            NormalizeSize = p.NormalizeSize;
            UnitScale.CopyFrom(p.UnitScale);
            GroundToOrigin = p.GroundToOrigin;
            ModelScale.CopyFrom(p.ModelScale);
            ScaleX.CopyFrom(p.ScaleX);
            ScaleY.CopyFrom(p.ScaleY);
            ScaleZ.CopyFrom(p.ScaleZ);
            LocalRotX.CopyFrom(p.LocalRotX);
            LocalRotY.CopyFrom(p.LocalRotY);
            LocalRotZ.CopyFrom(p.LocalRotZ);
            TintColor = p.TintColor;
            OverrideMaterial = p.OverrideMaterial;
            Metallic.CopyFrom(p.Metallic);
            Roughness.CopyFrom(p.Roughness);
            EmissiveIntensity.CopyFrom(p.EmissiveIntensity);
            CullBackface = p.CullBackface;
            EmbeddedMeshData = p.EmbeddedMeshData;
            ModifierStackData = p.ModifierStackData;
            PartVisibilityData = p.PartVisibilityData;
            CustomShapeKeysData = p.CustomShapeKeysData;
            CustomRigData = p.CustomRigData;
            ShapeKeys = new List<ShapeKeyTrackEntry>(p.ShapeKeys.Count);
            foreach (var sk in p.ShapeKeys)
                ShapeKeys.Add(sk.Clone());
            VmdFilePath = p.VmdFilePath;
            VmdApplyMorphs = p.VmdApplyMorphs;
            VmdLoop = p.VmdLoop;
            VmdSpeed.CopyFrom(p.VmdSpeed);
            VmdOffsetFrame.CopyFrom(p.VmdOffsetFrame);
            RigPoseWeight.CopyFrom(p.RigPoseWeight);
            BonePoseTimelineData = p.BonePoseTimelineData;
            BoneTracks = new List<Rigging.BoneTrackEntry>(p.BoneTracks.Count);
            foreach (var bt in p.BoneTracks)
                BoneTracks.Add(bt.Clone());
            EnableSpringBone = p.EnableSpringBone;
            SpringStiffness.CopyFrom(p.SpringStiffness);
            SpringDrag.CopyFrom(p.SpringDrag);
            SpringGravity.CopyFrom(p.SpringGravity);
            SpringWindStrength.CopyFrom(p.SpringWindStrength);
            SpringWindDirection.CopyFrom(p.SpringWindDirection);
            SpringEnableColliders = p.SpringEnableColliders;
            LipSyncMode = p.LipSyncMode;
            LipSyncCharacterName = p.LipSyncCharacterName;
            LipSyncGain.CopyFrom(p.LipSyncGain);
            EnableAutoBlink = p.EnableAutoBlink;
            AutoBlinkInterval.CopyFrom(p.AutoBlinkInterval);
        }

        public void CopyTo(D3DModelShapeParameter p)
        {
            p.FilePath = FilePath;
            p.NormalizeSize = NormalizeSize;
            p.UnitScale.CopyFrom(UnitScale);
            p.GroundToOrigin = GroundToOrigin;
            p.ModelScale.CopyFrom(ModelScale);
            p.ScaleX.CopyFrom(ScaleX);
            p.ScaleY.CopyFrom(ScaleY);
            p.ScaleZ.CopyFrom(ScaleZ);
            p.LocalRotX.CopyFrom(LocalRotX);
            p.LocalRotY.CopyFrom(LocalRotY);
            p.LocalRotZ.CopyFrom(LocalRotZ);
            p.TintColor = TintColor;
            p.OverrideMaterial = OverrideMaterial;
            p.Metallic.CopyFrom(Metallic);
            p.Roughness.CopyFrom(Roughness);
            p.EmissiveIntensity.CopyFrom(EmissiveIntensity);
            p.CullBackface = CullBackface;
            p.EmbeddedMeshData = EmbeddedMeshData;
            p.ModifierStackData = ModifierStackData;
            p.PartVisibilityData = PartVisibilityData ?? string.Empty;
            p.CustomShapeKeysData = CustomShapeKeysData ?? string.Empty;
            p.CustomRigData = CustomRigData ?? string.Empty;
            var builder = ImmutableList.CreateBuilder<ShapeKeyTrackEntry>();
            if (ShapeKeys != null)
            {
                foreach (var sk in ShapeKeys)
                    builder.Add(sk.Clone());
            }
            p.ShapeKeys = builder.ToImmutable();
            p.VmdFilePath = VmdFilePath ?? string.Empty;
            p.VmdApplyMorphs = VmdApplyMorphs;
            p.VmdLoop = VmdLoop;
            p.VmdSpeed.CopyFrom(VmdSpeed);
            p.VmdOffsetFrame.CopyFrom(VmdOffsetFrame);
            p.RigPoseWeight.CopyFrom(RigPoseWeight);
            p.BonePoseTimelineData = BonePoseTimelineData ?? string.Empty;
            var btBuilder = ImmutableList.CreateBuilder<Rigging.BoneTrackEntry>();
            if (BoneTracks != null)
            {
                foreach (var bt in BoneTracks)
                    btBuilder.Add(bt.Clone());
            }
            p.BoneTracks = btBuilder.ToImmutable();
            p.EnableSpringBone = EnableSpringBone;
            p.SpringStiffness.CopyFrom(SpringStiffness);
            p.SpringDrag.CopyFrom(SpringDrag);
            p.SpringGravity.CopyFrom(SpringGravity);
            p.SpringWindStrength.CopyFrom(SpringWindStrength);
            p.SpringWindDirection.CopyFrom(SpringWindDirection);
            p.SpringEnableColliders = SpringEnableColliders;
            p.LipSyncMode = LipSyncMode;
            p.LipSyncCharacterName = LipSyncCharacterName ?? string.Empty;
            p.LipSyncGain.CopyFrom(LipSyncGain);
            p.EnableAutoBlink = EnableAutoBlink;
            p.AutoBlinkInterval.CopyFrom(AutoBlinkInterval);
        }
    }
}
