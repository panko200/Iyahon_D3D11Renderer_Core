using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Iyahon_D3D11Renderer_Core.Model3D;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modifiers;
using Newtonsoft.Json;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.ItemEditor.CustomVisibilityAttributes;
using YukkuriMovieMaker.Settings;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.Modifiers;

/// <summary>
/// 「D3Dモディファイア」映像エフェクト内で使用するアニメーション対応モディファイア基底クラス。
/// </summary>
public abstract class D3DModifierEntry : Animatable
{
    private bool isEnabled = true;

    public bool IsEnabled
    {
        get => isEnabled;
        set => Set(ref isEnabled, value);
    }

    [JsonIgnore]
    public abstract MeshModifierType ModifierType { get; }

    [JsonIgnore]
    public abstract string TypeDisplayName { get; }

    public abstract MeshModifierItem Evaluate(long frame, long length, int fps, bool useBlenderAxis);

    public abstract D3DModifierEntry Clone();

    protected static float EvalFloat(Animation anim, long frame, long length, int fps)
        => (float)anim.GetValue(frame, length, fps);

    protected static int EvalInt(Animation anim, long frame, long length, int fps, int min, int max)
        => Math.Clamp((int)Math.Round(anim.GetValue(frame, length, fps)), min, max);

    protected static void MapVecForBlender(bool bl, float x, float y, float z, out float outX, out float outY, out float outZ)
    {
        if (bl)
        {
            outX = x;
            outY = z;
            outZ = -y;
        }
        else
        {
            outX = x;
            outY = y;
            outZ = z;
        }
    }

    public static D3DModifierEntry Create(MeshModifierType type) => type switch
    {
        MeshModifierType.SimpleDeform => new D3DSimpleDeformModifier(),
        MeshModifierType.Mirror => new D3DMirrorModifier(),
        MeshModifierType.Solidify => new D3DSolidifyModifier(),
        MeshModifierType.Array => new D3DArrayModifier(),
        MeshModifierType.Bevel => new D3DBevelModifier(),
        MeshModifierType.Displace => new D3DDisplaceModifier(),
        MeshModifierType.SubdivisionSimple => new D3DSubdivisionModifier { CatmullClark = false },
        MeshModifierType.SubdivisionCatmullClark => new D3DSubdivisionModifier { CatmullClark = true },
        MeshModifierType.Boolean => new D3DBooleanModifier(),
        MeshModifierType.Shrinkwrap => new D3DShrinkwrapModifier(),
        MeshModifierType.Triangulate => new D3DTriangulateModifier(),
        _ => new D3DSimpleDeformModifier(),
    };
}

// ── 1. シンプル変形 (Twist / Bend / Taper / Stretch) ──

public sealed class D3DSimpleDeformModifier : D3DModifierEntry
{
    private SimpleDeformModeKind mode = SimpleDeformModeKind.Twist;
    private SimpleDeformAxisKind axis = SimpleDeformAxisKind.Y;
    private bool lockX;
    private bool lockY;
    private bool lockZ;

    [JsonIgnore]
    public override MeshModifierType ModifierType => MeshModifierType.SimpleDeform;
    [JsonIgnore]
    public override string TypeDisplayName => "シンプル変形";

    [JsonIgnore]
    public bool IsAngleMode => mode is SimpleDeformModeKind.Twist or SimpleDeformModeKind.Bend;
    [JsonIgnore]
    public bool IsFactorMode => !IsAngleMode;
    [JsonIgnore]
    public bool ShowAxisLocks => mode != SimpleDeformModeKind.Bend;

    [Display(GroupName = "シンプル変形", Name = "変形モード", Order = 10)]
    [EnumComboBox]
    public SimpleDeformModeKind Mode
    {
        get => mode;
        set
        {
            if (Set(ref mode, value))
            {
                OnPropertyChanged(nameof(IsAngleMode));
                OnPropertyChanged(nameof(IsFactorMode));
                OnPropertyChanged(nameof(ShowAxisLocks));
            }
        }
    }

    [Display(GroupName = "シンプル変形", Name = "基準軸", Order = 20)]
    [EnumComboBox]
    public SimpleDeformAxisKind Axis
    {
        get => axis;
        set => Set(ref axis, value);
    }

    [Display(GroupName = "シンプル変形", Name = "角度", Order = 30)]
    [AnimationSlider("F1", "°", -360, 360)]
    [ShowPropertyEditorWhen(nameof(IsAngleMode), true)]
    public Animation Angle { get; } = new Animation(45.0, -36000.0, 36000.0);

    [Display(GroupName = "シンプル変形", Name = "係数", Order = 40)]
    [AnimationSlider("F3", "", -2.0, 2.0)]
    [ShowPropertyEditorWhen(nameof(IsFactorMode), true)]
    public Animation Factor { get; } = new Animation(0.5, -100.0, 100.0);

    [Display(GroupName = "範囲制限", Name = "範囲 最小", Order = 50)]
    [AnimationSlider("F2", "", 0.0, 1.0)]
    public Animation LimitMin { get; } = new Animation(0.0, 0.0, 1.0);

    [Display(GroupName = "範囲制限", Name = "範囲 最大", Order = 60)]
    [AnimationSlider("F2", "", 0.0, 1.0)]
    public Animation LimitMax { get; } = new Animation(1.0, 0.0, 1.0);

    [Display(GroupName = "軸ロック", Name = "X を固定", Order = 70)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(ShowAxisLocks), true)]
    public bool LockX
    {
        get => lockX;
        set => Set(ref lockX, value);
    }

    [Display(GroupName = "軸ロック", Name = "Y を固定", Order = 80)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(ShowAxisLocks), true)]
    public bool LockY
    {
        get => lockY;
        set => Set(ref lockY, value);
    }

    [Display(GroupName = "軸ロック", Name = "Z を固定", Order = 90)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(ShowAxisLocks), true)]
    public bool LockZ
    {
        get => lockZ;
        set => Set(ref lockZ, value);
    }

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return Angle;
        yield return Factor;
        yield return LimitMin;
        yield return LimitMax;
    }

    public override MeshModifierItem Evaluate(long frame, long length, int fps, bool useBlenderAxis)
    {
        var effAxis = useBlenderAxis
            ? axis switch
            {
                SimpleDeformAxisKind.Y => SimpleDeformAxisKind.Z,
                SimpleDeformAxisKind.Z => SimpleDeformAxisKind.Y,
                _ => SimpleDeformAxisKind.X,
            }
            : axis;

        float lMin = Math.Clamp(EvalFloat(LimitMin, frame, length, fps), 0f, 1f);
        float lMax = Math.Clamp(EvalFloat(LimitMax, frame, length, fps), lMin, 1f);

        return new MeshModifierItem
        {
            Type = MeshModifierType.SimpleDeform,
            Name = TypeDisplayName,
            Enabled = IsEnabled,
            SimpleDeformMode = Mode,
            SimpleDeformAxis = effAxis,
            SimpleDeformAngleDeg = EvalFloat(Angle, frame, length, fps),
            SimpleDeformFactor = EvalFloat(Factor, frame, length, fps),
            SimpleDeformLimitMin = lMin,
            SimpleDeformLimitMax = lMax,
            SimpleDeformLockX = LockX,
            SimpleDeformLockY = useBlenderAxis ? LockZ : LockY,
            SimpleDeformLockZ = useBlenderAxis ? LockY : LockZ,
        };
    }

    public override D3DModifierEntry Clone()
    {
        var c = new D3DSimpleDeformModifier
        {
            IsEnabled = IsEnabled,
            Mode = Mode,
            Axis = Axis,
            LockX = LockX,
            LockY = LockY,
            LockZ = LockZ,
        };
        c.Angle.CopyFrom(Angle);
        c.Factor.CopyFrom(Factor);
        c.LimitMin.CopyFrom(LimitMin);
        c.LimitMax.CopyFrom(LimitMax);
        return c;
    }
}

// ── 2. ミラー (Mirror) ──

public sealed class D3DMirrorModifier : D3DModifierEntry
{
    private bool mirrorX = true;
    private bool mirrorY;
    private bool mirrorZ;
    private bool bisectX;
    private bool bisectY;
    private bool bisectZ;
    private bool flipX;
    private bool flipY;
    private bool flipZ;
    private bool merge = true;
    private bool clip;

    [JsonIgnore]
    public override MeshModifierType ModifierType => MeshModifierType.Mirror;
    [JsonIgnore]
    public override string TypeDisplayName => "ミラー";

    [Display(GroupName = "ミラー軸", Name = "X 軸", Order = 10)]
    [ToggleSlider]
    public bool MirrorX { get => mirrorX; set => Set(ref mirrorX, value); }

    [Display(GroupName = "ミラー軸", Name = "Y 軸", Order = 20)]
    [ToggleSlider]
    public bool MirrorY { get => mirrorY; set => Set(ref mirrorY, value); }

    [Display(GroupName = "ミラー軸", Name = "Z 軸", Order = 30)]
    [ToggleSlider]
    public bool MirrorZ { get => mirrorZ; set => Set(ref mirrorZ, value); }

    [Display(GroupName = "二等分 (Bisect)", Name = "二等分 X", Order = 40)]
    [ToggleSlider]
    public bool BisectX { get => bisectX; set => Set(ref bisectX, value); }

    [Display(GroupName = "二等分 (Bisect)", Name = "二等分 Y", Order = 50)]
    [ToggleSlider]
    public bool BisectY { get => bisectY; set => Set(ref bisectY, value); }

    [Display(GroupName = "二等分 (Bisect)", Name = "二等分 Z", Order = 60)]
    [ToggleSlider]
    public bool BisectZ { get => bisectZ; set => Set(ref bisectZ, value); }

    [Display(GroupName = "反転側", Name = "反転 X", Order = 70)]
    [ToggleSlider]
    public bool FlipX { get => flipX; set => Set(ref flipX, value); }

    [Display(GroupName = "反転側", Name = "反転 Y", Order = 80)]
    [ToggleSlider]
    public bool FlipY { get => flipY; set => Set(ref flipY, value); }

    [Display(GroupName = "反転側", Name = "反転 Z", Order = 90)]
    [ToggleSlider]
    public bool FlipZ { get => flipZ; set => Set(ref flipZ, value); }

    [Display(GroupName = "結合・クリッピング", Name = "頂点を結合", Order = 100)]
    [ToggleSlider]
    public bool Merge { get => merge; set => Set(ref merge, value); }

    [Display(GroupName = "結合・クリッピング", Name = "クリッピング", Order = 110)]
    [ToggleSlider]
    public bool Clip { get => clip; set => Set(ref clip, value); }

    [Display(GroupName = "結合・クリッピング", Name = "結合距離", Order = 120)]
    [AnimationSlider("F4", "", 0.0001, 0.05)]
    public Animation MergeThreshold { get; } = new Animation(0.002, 0.0, 10.0);

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return MergeThreshold;
    }

    public override MeshModifierItem Evaluate(long frame, long length, int fps, bool useBlenderAxis) => new()
    {
        Type = MeshModifierType.Mirror,
        Name = TypeDisplayName,
        Enabled = IsEnabled,
        MirrorX = MirrorX,
        MirrorY = useBlenderAxis ? MirrorZ : MirrorY,
        MirrorZ = useBlenderAxis ? MirrorY : MirrorZ,
        MirrorBisectX = BisectX,
        MirrorBisectY = useBlenderAxis ? BisectZ : BisectY,
        MirrorBisectZ = useBlenderAxis ? BisectY : BisectZ,
        MirrorFlipX = FlipX,
        MirrorFlipY = useBlenderAxis ? FlipZ : FlipY,
        MirrorFlipZ = useBlenderAxis ? !FlipY : FlipZ,
        MirrorMerge = Merge,
        MirrorClip = Clip,
        MirrorMergeThreshold = MathF.Max(0f, EvalFloat(MergeThreshold, frame, length, fps)),
    };

    public override D3DModifierEntry Clone()
    {
        var c = new D3DMirrorModifier
        {
            IsEnabled = IsEnabled,
            MirrorX = MirrorX, MirrorY = MirrorY, MirrorZ = MirrorZ,
            BisectX = BisectX, BisectY = BisectY, BisectZ = BisectZ,
            FlipX = FlipX, FlipY = FlipY, FlipZ = FlipZ,
            Merge = Merge, Clip = Clip,
        };
        c.MergeThreshold.CopyFrom(MergeThreshold);
        return c;
    }
}

// ── 3. ソリッド化 (Solidify) ──

public sealed class D3DSolidifyModifier : D3DModifierEntry
{
    private bool fillRim = true;
    private bool onlyRim;
    private bool evenThickness = true;
    private bool flipNormals;

    [JsonIgnore]
    public override MeshModifierType ModifierType => MeshModifierType.Solidify;
    [JsonIgnore]
    public override string TypeDisplayName => "ソリッド化";

    [Display(GroupName = "ソリッド化", Name = "幅 (厚み)", Order = 10)]
    [AnimationSlider("F3", "", -1.0, 1.0)]
    public Animation Thickness { get; } = new Animation(0.08, -1000.0, 1000.0);

    [Display(GroupName = "ソリッド化", Name = "オフセット", Order = 20)]
    [AnimationSlider("F2", "", -1.0, 1.0)]
    public Animation Offset { get; } = new Animation(-1.0, -1000.0, 1000.0);

    [Display(GroupName = "ソリッド化", Name = "側面を充填", Order = 30)]
    [ToggleSlider]
    public bool FillRim { get => fillRim; set => Set(ref fillRim, value); }

    [Display(GroupName = "ソリッド化", Name = "リムのみ生成", Order = 40)]
    [ToggleSlider]
    public bool OnlyRim { get => onlyRim; set => Set(ref onlyRim, value); }

    [Display(GroupName = "ソリッド化", Name = "均等な厚み", Order = 50)]
    [ToggleSlider]
    public bool EvenThickness { get => evenThickness; set => Set(ref evenThickness, value); }

    [Display(GroupName = "ソリッド化", Name = "法線を反転", Order = 60)]
    [ToggleSlider]
    public bool FlipNormals { get => flipNormals; set => Set(ref flipNormals, value); }

    [Display(GroupName = "マテリアル", Name = "材質オフセット", Order = 70)]
    [AnimationSlider("F0", "", -8, 8)]
    public Animation MaterialOffset { get; } = new Animation(0, -1000, 1000);

    [Display(GroupName = "マテリアル", Name = "リム材質差", Order = 80)]
    [AnimationSlider("F0", "", -8, 8)]
    public Animation RimMaterialOffset { get; } = new Animation(0, -1000, 1000);

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return Thickness;
        yield return Offset;
        yield return MaterialOffset;
        yield return RimMaterialOffset;
    }

    public override MeshModifierItem Evaluate(long frame, long length, int fps, bool useBlenderAxis) => new()
    {
        Type = MeshModifierType.Solidify,
        Name = TypeDisplayName,
        Enabled = IsEnabled,
        SolidifyThickness = EvalFloat(Thickness, frame, length, fps),
        SolidifyOffset = EvalFloat(Offset, frame, length, fps),
        SolidifyFillRim = FillRim,
        SolidifyOnlyRim = OnlyRim,
        SolidifyEvenThickness = EvenThickness,
        SolidifyFlipNormals = FlipNormals,
        SolidifyMaterialOffset = EvalInt(MaterialOffset, frame, length, fps, -1000, 1000),
        SolidifyRimMaterialOffset = EvalInt(RimMaterialOffset, frame, length, fps, -1000, 1000),
    };

    public override D3DModifierEntry Clone()
    {
        var c = new D3DSolidifyModifier
        {
            IsEnabled = IsEnabled,
            FillRim = FillRim,
            OnlyRim = OnlyRim,
            EvenThickness = EvenThickness,
            FlipNormals = FlipNormals,
        };
        c.Thickness.CopyFrom(Thickness);
        c.Offset.CopyFrom(Offset);
        c.MaterialOffset.CopyFrom(MaterialOffset);
        c.RimMaterialOffset.CopyFrom(RimMaterialOffset);
        return c;
    }
}

// ── 4. 配列 (Array) ──

public sealed class D3DArrayModifier : D3DModifierEntry
{
    private bool useRelativeOffset = true;
    private bool useConstantOffset;
    private bool merge;

    [JsonIgnore]
    public override MeshModifierType ModifierType => MeshModifierType.Array;
    [JsonIgnore]
    public override string TypeDisplayName => "配列";

    [Display(GroupName = "配列", Name = "配列数", Order = 10)]
    [AnimationSlider("F0", "個", 1, 32)]
    public Animation Count { get; } = new Animation(3, 1, 200);

    [Display(GroupName = "相対オフセット", Name = "相対オフセット", Order = 20)]
    [ToggleSlider]
    public bool UseRelativeOffset { get => useRelativeOffset; set => Set(ref useRelativeOffset, value); }

    [Display(GroupName = "相対オフセット", Name = "相対 X", Order = 21)]
    [AnimationSlider("F2", "", -3.0, 3.0)]
    [ShowPropertyEditorWhen(nameof(UseRelativeOffset), true)]
    public Animation RelX { get; } = new Animation(1.1, -1000.0, 1000.0);

    [Display(GroupName = "相対オフセット", Name = "相対 Y", Order = 22)]
    [AnimationSlider("F2", "", -3.0, 3.0)]
    [ShowPropertyEditorWhen(nameof(UseRelativeOffset), true)]
    public Animation RelY { get; } = new Animation(0.0, -1000.0, 1000.0);

    [Display(GroupName = "相対オフセット", Name = "相対 Z", Order = 23)]
    [AnimationSlider("F2", "", -3.0, 3.0)]
    [ShowPropertyEditorWhen(nameof(UseRelativeOffset), true)]
    public Animation RelZ { get; } = new Animation(0.0, -1000.0, 1000.0);

    [Display(GroupName = "固定オフセット", Name = "固定オフセット", Order = 30)]
    [ToggleSlider]
    public bool UseConstantOffset { get => useConstantOffset; set => Set(ref useConstantOffset, value); }

    [Display(GroupName = "固定オフセット", Name = "固定 X", Order = 31)]
    [AnimationSlider("F2", "", -2.0, 2.0)]
    [ShowPropertyEditorWhen(nameof(UseConstantOffset), true)]
    public Animation ConstX { get; } = new Animation(0.0, -100000.0, 100000.0);

    [Display(GroupName = "固定オフセット", Name = "固定 Y", Order = 32)]
    [AnimationSlider("F2", "", -2.0, 2.0)]
    [ShowPropertyEditorWhen(nameof(UseConstantOffset), true)]
    public Animation ConstY { get; } = new Animation(0.0, -100000.0, 100000.0);

    [Display(GroupName = "固定オフセット", Name = "固定 Z", Order = 33)]
    [AnimationSlider("F2", "", -2.0, 2.0)]
    [ShowPropertyEditorWhen(nameof(UseConstantOffset), true)]
    public Animation ConstZ { get; } = new Animation(0.0, -100000.0, 100000.0);

    [Display(GroupName = "ステップ回転・スケール", Name = "回転 X", Order = 40)]
    [AnimationSlider("F1", "°", -180.0, 180.0)]
    public Animation RotX { get; } = new Animation(0.0, -100000.0, 100000.0);

    [Display(GroupName = "ステップ回転・スケール", Name = "回転 Y", Order = 41)]
    [AnimationSlider("F1", "°", -180.0, 180.0)]
    public Animation RotY { get; } = new Animation(0.0, -100000.0, 100000.0);

    [Display(GroupName = "ステップ回転・スケール", Name = "回転 Z", Order = 42)]
    [AnimationSlider("F1", "°", -180.0, 180.0)]
    public Animation RotZ { get; } = new Animation(0.0, -100000.0, 100000.0);

    [Display(GroupName = "ステップ回転・スケール", Name = "段スケール", Order = 43)]
    [AnimationSlider("F2", "", 0.25, 2.0)]
    public Animation Scale { get; } = new Animation(1.0, 0.0001, 10000.0);

    [Display(GroupName = "結合", Name = "近接頂点を結合", Order = 50)]
    [ToggleSlider]
    public bool Merge { get => merge; set => Set(ref merge, value); }

    [Display(GroupName = "結合", Name = "結合距離", Order = 51)]
    [AnimationSlider("F4", "", 0.0001, 0.05)]
    [ShowPropertyEditorWhen(nameof(Merge), true)]
    public Animation MergeThreshold { get; } = new Animation(0.002, 0.0, 10.0);

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return Count;
        yield return RelX;
        yield return RelY;
        yield return RelZ;
        yield return ConstX;
        yield return ConstY;
        yield return ConstZ;
        yield return RotX;
        yield return RotY;
        yield return RotZ;
        yield return Scale;
        yield return MergeThreshold;
    }

    public override MeshModifierItem Evaluate(long frame, long length, int fps, bool useBlenderAxis)
    {
        MapVecForBlender(useBlenderAxis,
            EvalFloat(RelX, frame, length, fps), EvalFloat(RelY, frame, length, fps), EvalFloat(RelZ, frame, length, fps),
            out float rx, out float ry, out float rz);
        MapVecForBlender(useBlenderAxis,
            EvalFloat(ConstX, frame, length, fps), EvalFloat(ConstY, frame, length, fps), EvalFloat(ConstZ, frame, length, fps),
            out float cx, out float cy, out float cz);
        MapVecForBlender(useBlenderAxis,
            EvalFloat(RotX, frame, length, fps), EvalFloat(RotY, frame, length, fps), EvalFloat(RotZ, frame, length, fps),
            out float rotx, out float roty, out float rotz);

        return new MeshModifierItem
        {
            Type = MeshModifierType.Array,
            Name = TypeDisplayName,
            Enabled = IsEnabled,
            ArrayCount = EvalInt(Count, frame, length, fps, 1, 200),
            ArrayUseRelativeOffset = UseRelativeOffset,
            ArrayRelX = rx,
            ArrayRelY = ry,
            ArrayRelZ = rz,
            ArrayUseConstantOffset = UseConstantOffset,
            ArrayConstX = cx,
            ArrayConstY = cy,
            ArrayConstZ = cz,
            ArrayRotX = rotx,
            ArrayRotY = roty,
            ArrayRotZ = rotz,
            ArrayScale = EvalFloat(Scale, frame, length, fps),
            ArrayMerge = Merge,
            ArrayMergeThreshold = MathF.Max(0f, EvalFloat(MergeThreshold, frame, length, fps)),
        };
    }

    public override D3DModifierEntry Clone()
    {
        var c = new D3DArrayModifier
        {
            IsEnabled = IsEnabled,
            UseRelativeOffset = UseRelativeOffset,
            UseConstantOffset = UseConstantOffset,
            Merge = Merge,
        };
        c.Count.CopyFrom(Count);
        c.RelX.CopyFrom(RelX); c.RelY.CopyFrom(RelY); c.RelZ.CopyFrom(RelZ);
        c.ConstX.CopyFrom(ConstX); c.ConstY.CopyFrom(ConstY); c.ConstZ.CopyFrom(ConstZ);
        c.RotX.CopyFrom(RotX); c.RotY.CopyFrom(RotY); c.RotZ.CopyFrom(RotZ);
        c.Scale.CopyFrom(Scale);
        c.MergeThreshold.CopyFrom(MergeThreshold);
        return c;
    }
}

// ── 5. ベベル (Bevel) ──

public sealed class D3DBevelModifier : D3DModifierEntry
{
    private bool clampOverlap = true;
    private bool smooth = true;

    [JsonIgnore]
    public override MeshModifierType ModifierType => MeshModifierType.Bevel;
    [JsonIgnore]
    public override string TypeDisplayName => "ベベル";

    [Display(GroupName = "ベベル", Name = "量 (幅)", Order = 10)]
    [AnimationSlider("F3", "", 0.001, 0.5)]
    public Animation Amount { get; } = new Animation(0.08, 0.0, 1000.0);

    [Display(GroupName = "ベベル", Name = "セグメント", Order = 20)]
    [AnimationSlider("F0", "", 1, 8)]
    public Animation Segments { get; } = new Animation(2, 1, 16);

    [Display(GroupName = "ベベル", Name = "角度制限", Order = 30)]
    [AnimationSlider("F0", "°", 0, 180)]
    public Animation AngleLimitDeg { get; } = new Animation(30.0, 0.0, 180.0);

    [Display(GroupName = "ベベル", Name = "形状丸み", Order = 40)]
    [AnimationSlider("F2", "", 0.05, 1.0)]
    public Animation Profile { get; } = new Animation(0.5, 0.05, 1.0);

    [Display(GroupName = "ベベル", Name = "重なりクランプ", Order = 50)]
    [ToggleSlider]
    public bool ClampOverlap { get => clampOverlap; set => Set(ref clampOverlap, value); }

    [Display(GroupName = "ベベル", Name = "ベベル面スムーズ", Order = 60)]
    [ToggleSlider]
    public bool Smooth { get => smooth; set => Set(ref smooth, value); }

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return Amount;
        yield return Segments;
        yield return AngleLimitDeg;
        yield return Profile;
    }

    public override MeshModifierItem Evaluate(long frame, long length, int fps, bool useBlenderAxis) => new()
    {
        Type = MeshModifierType.Bevel,
        Name = TypeDisplayName,
        Enabled = IsEnabled,
        BevelAmount = MathF.Max(0f, EvalFloat(Amount, frame, length, fps)),
        BevelSegments = EvalInt(Segments, frame, length, fps, 1, 16),
        BevelAngleLimitDeg = Math.Clamp(EvalFloat(AngleLimitDeg, frame, length, fps), 0f, 180f),
        BevelProfile = Math.Clamp(EvalFloat(Profile, frame, length, fps), 0.05f, 1f),
        BevelClampOverlap = ClampOverlap,
        BevelSmooth = Smooth,
    };

    public override D3DModifierEntry Clone()
    {
        var c = new D3DBevelModifier
        {
            IsEnabled = IsEnabled,
            ClampOverlap = ClampOverlap,
            Smooth = Smooth,
        };
        c.Amount.CopyFrom(Amount);
        c.Segments.CopyFrom(Segments);
        c.AngleLimitDeg.CopyFrom(AngleLimitDeg);
        c.Profile.CopyFrom(Profile);
        return c;
    }
}

// ── 6. ディスプレイス (Displace) ──

public sealed class D3DDisplaceModifier : D3DModifierEntry
{
    private DisplaceTextureKind texture = DisplaceTextureKind.Noise;
    private DisplaceDirectionKind direction = DisplaceDirectionKind.Normal;
    private DisplaceCoordKind coord = DisplaceCoordKind.Object;
    private string imagePath = string.Empty;

    [JsonIgnore]
    public override MeshModifierType ModifierType => MeshModifierType.Displace;
    [JsonIgnore]
    public override string TypeDisplayName => "ディスプレイス";

    [Display(GroupName = "ディスプレイス", Name = "模様/画像", Order = 10)]
    [EnumComboBox]
    public DisplaceTextureKind Texture
    {
        get => texture;
        set => Set(ref texture, value);
    }

    [Display(GroupName = "ディスプレイス", Name = "画像ファイル", Order = 15)]
    [FileSelector(FileGroupType.None, CustomFilterName = "画像ファイル", CustomFilterValue = "*.png;*.jpg;*.jpeg;*.bmp;*.tga;*.tif;*.tiff")]
    [ShowPropertyEditorWhen(nameof(Texture), DisplaceTextureKind.Image)]
    public string ImagePath
    {
        get => imagePath;
        set => Set(ref imagePath, value ?? string.Empty);
    }

    [Display(GroupName = "ディスプレイス", Name = "方向", Order = 20)]
    [EnumComboBox]
    public DisplaceDirectionKind Direction { get => direction; set => Set(ref direction, value); }

    [Display(GroupName = "ディスプレイス", Name = "座標", Order = 30)]
    [EnumComboBox]
    public DisplaceCoordKind Coord { get => coord; set => Set(ref coord, value); }

    [Display(GroupName = "ディスプレイス", Name = "強さ", Order = 40)]
    [AnimationSlider("F3", "", -1.0, 1.0)]
    public Animation Strength { get; } = new Animation(0.15, -1000.0, 1000.0);

    [Display(GroupName = "ディスプレイス", Name = "中間レベル", Order = 50)]
    [AnimationSlider("F2", "", 0.0, 1.0)]
    public Animation Midlevel { get; } = new Animation(0.5, -100.0, 100.0);

    [Display(GroupName = "ディスプレイス", Name = "スケール", Order = 60)]
    [AnimationSlider("F2", "", 0.1, 20.0)]
    public Animation Scale { get; } = new Animation(4.0, 0.01, 10000.0);

    [Display(GroupName = "ディスプレイス", Name = "細かさ", Order = 70)]
    [AnimationSlider("F1", "", 0.0, 6.0)]
    public Animation Detail { get; } = new Animation(2.0, 0.0, 8.0);

    [Display(GroupName = "オフセット", Name = "位置 X", Order = 80)]
    [AnimationSlider("F2", "", -5.0, 5.0)]
    public Animation OffsetX { get; } = new Animation(0.0, -100000.0, 100000.0);

    [Display(GroupName = "オフセット", Name = "位置 Y", Order = 90)]
    [AnimationSlider("F2", "", -5.0, 5.0)]
    public Animation OffsetY { get; } = new Animation(0.0, -100000.0, 100000.0);

    [Display(GroupName = "オフセット", Name = "位置 Z", Order = 100)]
    [AnimationSlider("F2", "", -5.0, 5.0)]
    public Animation OffsetZ { get; } = new Animation(0.0, -100000.0, 100000.0);

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return Strength;
        yield return Midlevel;
        yield return Scale;
        yield return Detail;
        yield return OffsetX;
        yield return OffsetY;
        yield return OffsetZ;
    }

    public override MeshModifierItem Evaluate(long frame, long length, int fps, bool useBlenderAxis)
    {
        var effDir = useBlenderAxis
            ? Direction switch
            {
                DisplaceDirectionKind.Y => DisplaceDirectionKind.Z,
                DisplaceDirectionKind.Z => DisplaceDirectionKind.Y,
                _ => Direction,
            }
            : Direction;

        MapVecForBlender(useBlenderAxis,
            EvalFloat(OffsetX, frame, length, fps), EvalFloat(OffsetY, frame, length, fps), EvalFloat(OffsetZ, frame, length, fps),
            out float ox, out float oy, out float oz);

        return new MeshModifierItem
        {
            Type = MeshModifierType.Displace,
            Name = TypeDisplayName,
            Enabled = IsEnabled,
            DisplaceTexture = Texture,
            DisplaceImagePath = ImagePath ?? string.Empty,
            DisplaceDirection = effDir,
            DisplaceCoord = Coord,
            DisplaceStrength = EvalFloat(Strength, frame, length, fps),
            DisplaceMidlevel = EvalFloat(Midlevel, frame, length, fps),
            DisplaceScale = MathF.Max(0.01f, EvalFloat(Scale, frame, length, fps)),
            DisplaceDetail = Math.Clamp(EvalFloat(Detail, frame, length, fps), 0f, 8f),
            DisplaceOffsetX = ox,
            DisplaceOffsetY = oy,
            DisplaceOffsetZ = oz,
        };
    }

    public override D3DModifierEntry Clone()
    {
        var c = new D3DDisplaceModifier
        {
            IsEnabled = IsEnabled,
            Texture = Texture,
            ImagePath = ImagePath,
            Direction = Direction,
            Coord = Coord,
        };
        c.Strength.CopyFrom(Strength);
        c.Midlevel.CopyFrom(Midlevel);
        c.Scale.CopyFrom(Scale);
        c.Detail.CopyFrom(Detail);
        c.OffsetX.CopyFrom(OffsetX);
        c.OffsetY.CopyFrom(OffsetY);
        c.OffsetZ.CopyFrom(OffsetZ);
        return c;
    }
}

// ── 7. 細分化 (Subdivision) ──

public sealed class D3DSubdivisionModifier : D3DModifierEntry
{
    private bool catmullClark = true;
    private bool smoothShading = true;
    private bool keepCorners;

    [JsonIgnore]
    public override MeshModifierType ModifierType
        => CatmullClark ? MeshModifierType.SubdivisionCatmullClark : MeshModifierType.SubdivisionSimple;

    [JsonIgnore]
    public override string TypeDisplayName
        => CatmullClark ? "細分化 (曲面)" : "細分化 (シンプル)";

    [Display(GroupName = "細分化", Name = "曲面細分化", Order = 10)]
    [ToggleSlider]
    public bool CatmullClark { get => catmullClark; set => Set(ref catmullClark, value); }

    [Display(GroupName = "細分化", Name = "細分化レベル", Order = 20)]
    [AnimationSlider("F0", "", 0, 4)]
    public Animation Levels { get; } = new Animation(1, 0, 4);

    [Display(GroupName = "細分化", Name = "スムーズシェード", Order = 30)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(CatmullClark), true)]
    public bool SmoothShading { get => smoothShading; set => Set(ref smoothShading, value); }

    [Display(GroupName = "細分化", Name = "境界の角を維持", Order = 40)]
    [ToggleSlider]
    [ShowPropertyEditorWhen(nameof(CatmullClark), true)]
    public bool KeepCorners { get => keepCorners; set => Set(ref keepCorners, value); }

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return Levels;
    }

    public override MeshModifierItem Evaluate(long frame, long length, int fps, bool useBlenderAxis) => new()
    {
        Type = ModifierType,
        Name = TypeDisplayName,
        Enabled = IsEnabled,
        SubdivLevels = EvalInt(Levels, frame, length, fps, 0, 4),
        SubdivSmoothShading = SmoothShading,
        SubdivKeepCorners = KeepCorners,
    };

    public override D3DModifierEntry Clone()
    {
        var c = new D3DSubdivisionModifier
        {
            IsEnabled = IsEnabled,
            CatmullClark = CatmullClark,
            SmoothShading = SmoothShading,
            KeepCorners = KeepCorners,
        };
        c.Levels.CopyFrom(Levels);
        return c;
    }
}

// ── 8. ブーリアン / シュリンクラップ共通ターゲット基底 ──

public abstract class D3DTargetModifierEntry : D3DModifierEntry
{
    private ModifierTargetSourceKind targetSource = ModifierTargetSourceKind.BuiltInPrimitive;
    private int targetLayer;
    private D3DPrimitiveShapeKind targetPrimitive = D3DPrimitiveShapeKind.UvSphere;

    [Display(GroupName = "ターゲット", Name = "対象タイプ", Order = 100)]
    [EnumComboBox]
    public ModifierTargetSourceKind TargetSource { get => targetSource; set => Set(ref targetSource, value); }

    [Display(GroupName = "ターゲット", Name = "対象レイヤー", Order = 110)]
    [TextBoxSlider("F0", "", 0, 100)]
    [ShowPropertyEditorWhen(nameof(TargetSource), ModifierTargetSourceKind.SceneLayer)]
    public int TargetLayer { get => targetLayer; set => Set(ref targetLayer, value); }

    [Display(GroupName = "ターゲット", Name = "プリミティブ", Order = 120)]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(TargetSource), ModifierTargetSourceKind.BuiltInPrimitive)]
    public D3DPrimitiveShapeKind TargetPrimitive { get => targetPrimitive; set => Set(ref targetPrimitive, value); }

    [Display(GroupName = "ターゲット変形", Name = "位置 X", Order = 130)]
    [AnimationSlider("F2", "", -2.0, 2.0)]
    [ShowPropertyEditorWhen(nameof(TargetSource), ModifierTargetSourceKind.BuiltInPrimitive)]
    public Animation TargetPosX { get; } = new Animation(0.25, -100000.0, 100000.0);

    [Display(GroupName = "ターゲット変形", Name = "位置 Y", Order = 131)]
    [AnimationSlider("F2", "", -2.0, 2.0)]
    [ShowPropertyEditorWhen(nameof(TargetSource), ModifierTargetSourceKind.BuiltInPrimitive)]
    public Animation TargetPosY { get; } = new Animation(0.25, -100000.0, 100000.0);

    [Display(GroupName = "ターゲット変形", Name = "位置 Z", Order = 132)]
    [AnimationSlider("F2", "", -2.0, 2.0)]
    [ShowPropertyEditorWhen(nameof(TargetSource), ModifierTargetSourceKind.BuiltInPrimitive)]
    public Animation TargetPosZ { get; } = new Animation(0.25, -100000.0, 100000.0);

    [Display(GroupName = "ターゲット変形", Name = "回転 X", Order = 140)]
    [AnimationSlider("F0", "°", -180.0, 180.0)]
    [ShowPropertyEditorWhen(nameof(TargetSource), ModifierTargetSourceKind.BuiltInPrimitive)]
    public Animation TargetRotX { get; } = new Animation(0.0, -100000.0, 100000.0);

    [Display(GroupName = "ターゲット変形", Name = "回転 Y", Order = 141)]
    [AnimationSlider("F0", "°", -180.0, 180.0)]
    [ShowPropertyEditorWhen(nameof(TargetSource), ModifierTargetSourceKind.BuiltInPrimitive)]
    public Animation TargetRotY { get; } = new Animation(0.0, -100000.0, 100000.0);

    [Display(GroupName = "ターゲット変形", Name = "回転 Z", Order = 142)]
    [AnimationSlider("F0", "°", -180.0, 180.0)]
    [ShowPropertyEditorWhen(nameof(TargetSource), ModifierTargetSourceKind.BuiltInPrimitive)]
    public Animation TargetRotZ { get; } = new Animation(0.0, -100000.0, 100000.0);

    [Display(GroupName = "ターゲット変形", Name = "サイズ X", Order = 150)]
    [AnimationSlider("F2", "", 0.05, 3.0)]
    [ShowPropertyEditorWhen(nameof(TargetSource), ModifierTargetSourceKind.BuiltInPrimitive)]
    public Animation TargetScaleX { get; } = new Animation(0.7, 0.0001, 100000.0);

    [Display(GroupName = "ターゲット変形", Name = "サイズ Y", Order = 151)]
    [AnimationSlider("F2", "", 0.05, 3.0)]
    [ShowPropertyEditorWhen(nameof(TargetSource), ModifierTargetSourceKind.BuiltInPrimitive)]
    public Animation TargetScaleY { get; } = new Animation(0.7, 0.0001, 100000.0);

    [Display(GroupName = "ターゲット変形", Name = "サイズ Z", Order = 152)]
    [AnimationSlider("F2", "", 0.05, 3.0)]
    [ShowPropertyEditorWhen(nameof(TargetSource), ModifierTargetSourceKind.BuiltInPrimitive)]
    public Animation TargetScaleZ { get; } = new Animation(0.7, 0.0001, 100000.0);

    protected IEnumerable<IAnimatable> GetTargetAnimatables()
    {
        yield return TargetPosX;
        yield return TargetPosY;
        yield return TargetPosZ;
        yield return TargetRotX;
        yield return TargetRotY;
        yield return TargetRotZ;
        yield return TargetScaleX;
        yield return TargetScaleY;
        yield return TargetScaleZ;
    }

    protected void ApplyTargetFields(MeshModifierItem dst, long frame, long length, int fps, bool useBlenderAxis)
    {
        dst.TargetSource = TargetSource;
        dst.TargetLayer = TargetLayer;
        dst.TargetPrimitive = TargetPrimitive;

        MapVecForBlender(useBlenderAxis,
            EvalFloat(TargetPosX, frame, length, fps), EvalFloat(TargetPosY, frame, length, fps), EvalFloat(TargetPosZ, frame, length, fps),
            out float px, out float py, out float pz);
        MapVecForBlender(useBlenderAxis,
            EvalFloat(TargetRotX, frame, length, fps), EvalFloat(TargetRotY, frame, length, fps), EvalFloat(TargetRotZ, frame, length, fps),
            out float rx, out float ry, out float rz);
        float sx = EvalFloat(TargetScaleX, frame, length, fps);
        float sy = EvalFloat(TargetScaleY, frame, length, fps);
        float sz = EvalFloat(TargetScaleZ, frame, length, fps);

        dst.TargetPosX = px; dst.TargetPosY = py; dst.TargetPosZ = pz;
        dst.TargetRotX = rx; dst.TargetRotY = ry; dst.TargetRotZ = rz;
        dst.TargetScaleX = sx;
        dst.TargetScaleY = useBlenderAxis ? sz : sy;
        dst.TargetScaleZ = useBlenderAxis ? sy : sz;
    }

    protected void CopyTargetTo(D3DTargetModifierEntry dst)
    {
        dst.TargetSource = TargetSource;
        dst.TargetLayer = TargetLayer;
        dst.TargetPrimitive = TargetPrimitive;
        dst.TargetPosX.CopyFrom(TargetPosX);
        dst.TargetPosY.CopyFrom(TargetPosY);
        dst.TargetPosZ.CopyFrom(TargetPosZ);
        dst.TargetRotX.CopyFrom(TargetRotX);
        dst.TargetRotY.CopyFrom(TargetRotY);
        dst.TargetRotZ.CopyFrom(TargetRotZ);
        dst.TargetScaleX.CopyFrom(TargetScaleX);
        dst.TargetScaleY.CopyFrom(TargetScaleY);
        dst.TargetScaleZ.CopyFrom(TargetScaleZ);
    }
}

public sealed class D3DBooleanModifier : D3DTargetModifierEntry
{
    private BooleanOperationKind operation = BooleanOperationKind.Difference;

    [JsonIgnore]
    public override MeshModifierType ModifierType => MeshModifierType.Boolean;
    [JsonIgnore]
    public override string TypeDisplayName => "ブーリアン";

    [Display(GroupName = "ブーリアン", Name = "演算", Order = 10)]
    [EnumComboBox]
    public BooleanOperationKind Operation { get => operation; set => Set(ref operation, value); }

    protected override IEnumerable<IAnimatable> GetAnimatables() => GetTargetAnimatables();

    public override MeshModifierItem Evaluate(long frame, long length, int fps, bool useBlenderAxis)
    {
        var item = new MeshModifierItem
        {
            Type = MeshModifierType.Boolean,
            Name = TypeDisplayName,
            Enabled = IsEnabled,
            BooleanOperation = Operation,
        };
        ApplyTargetFields(item, frame, length, fps, useBlenderAxis);
        return item;
    }

    public override D3DModifierEntry Clone()
    {
        var c = new D3DBooleanModifier
        {
            IsEnabled = IsEnabled,
            Operation = Operation,
        };
        CopyTargetTo(c);
        return c;
    }
}

// ── 9. シュリンクラップ (Shrinkwrap) ──

public sealed class D3DShrinkwrapModifier : D3DTargetModifierEntry
{
    private ShrinkwrapModeKind mode = ShrinkwrapModeKind.NearestSurfacePoint;
    private ShrinkwrapSnapKind snap = ShrinkwrapSnapKind.OnSurface;
    private ModifierAxisKind axis = ModifierAxisKind.NegY;

    public D3DShrinkwrapModifier()
    {
        TargetPosX.Values[0].Value = 0.0;
        TargetPosY.Values[0].Value = 0.0;
        TargetPosZ.Values[0].Value = 0.0;
        TargetScaleX.Values[0].Value = 0.9;
        TargetScaleY.Values[0].Value = 0.9;
        TargetScaleZ.Values[0].Value = 0.9;
    }

    [JsonIgnore]
    public override MeshModifierType ModifierType => MeshModifierType.Shrinkwrap;
    [JsonIgnore]
    public override string TypeDisplayName => "シュリンクラップ";

    [Display(GroupName = "シュリンクラップ", Name = "ラップ方式", Order = 10)]
    [EnumComboBox]
    public ShrinkwrapModeKind Mode { get => mode; set => Set(ref mode, value); }

    [Display(GroupName = "シュリンクラップ", Name = "スナップ", Order = 20)]
    [EnumComboBox]
    public ShrinkwrapSnapKind Snap { get => snap; set => Set(ref snap, value); }

    [Display(GroupName = "シュリンクラップ", Name = "投影軸", Order = 30)]
    [EnumComboBox]
    [ShowPropertyEditorWhen(nameof(Mode), ShrinkwrapModeKind.ProjectAxis)]
    public ModifierAxisKind Axis { get => axis; set => Set(ref axis, value); }

    [Display(GroupName = "シュリンクラップ", Name = "オフセット", Order = 40)]
    [AnimationSlider("F3", "", -0.5, 0.5)]
    public Animation Offset { get; } = new Animation(0.01, -100000.0, 100000.0);

    [Display(GroupName = "シュリンクラップ", Name = "影響度", Order = 50)]
    [AnimationSlider("F2", "", 0.0, 1.0)]
    public Animation Mix { get; } = new Animation(1.0, 0.0, 1.0);

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return Offset;
        yield return Mix;
        foreach (var a in GetTargetAnimatables())
            yield return a;
    }

    public override MeshModifierItem Evaluate(long frame, long length, int fps, bool useBlenderAxis)
    {
        var effAxis = useBlenderAxis
            ? Axis switch
            {
                ModifierAxisKind.Y => ModifierAxisKind.NegZ,
                ModifierAxisKind.Z => ModifierAxisKind.Y,
                ModifierAxisKind.NegY => ModifierAxisKind.Z,
                ModifierAxisKind.NegZ => ModifierAxisKind.NegY,
                _ => Axis,
            }
            : Axis;

        var item = new MeshModifierItem
        {
            Type = MeshModifierType.Shrinkwrap,
            Name = TypeDisplayName,
            Enabled = IsEnabled,
            ShrinkwrapMode = Mode,
            ShrinkwrapSnap = Snap,
            ShrinkwrapAxis = effAxis,
            ShrinkwrapOffset = EvalFloat(Offset, frame, length, fps),
            ShrinkwrapMix = Math.Clamp(EvalFloat(Mix, frame, length, fps), 0f, 1f),
        };
        ApplyTargetFields(item, frame, length, fps, useBlenderAxis);
        return item;
    }

    public override D3DModifierEntry Clone()
    {
        var c = new D3DShrinkwrapModifier
        {
            IsEnabled = IsEnabled,
            Mode = Mode,
            Snap = Snap,
            Axis = Axis,
        };
        c.Offset.CopyFrom(Offset);
        c.Mix.CopyFrom(Mix);
        CopyTargetTo(c);
        return c;
    }
}

// ── 10. 三角形化 (Triangulate) ──

public sealed class D3DTriangulateModifier : D3DModifierEntry
{
    private TriangulateQuadMethod quadMethod = TriangulateQuadMethod.Beauty;
    private TriangulateNgonMethod ngonMethod = TriangulateNgonMethod.Beauty;
    private bool keepNormals;

    [JsonIgnore]
    public override MeshModifierType ModifierType => MeshModifierType.Triangulate;
    [JsonIgnore]
    public override string TypeDisplayName => "三角形化";

    [Display(GroupName = "三角形化", Name = "四角形分割", Order = 10)]
    [EnumComboBox]
    public TriangulateQuadMethod QuadMethod { get => quadMethod; set => Set(ref quadMethod, value); }

    [Display(GroupName = "三角形化", Name = "多角形(Nゴン)", Order = 20)]
    [EnumComboBox]
    public TriangulateNgonMethod NgonMethod { get => ngonMethod; set => Set(ref ngonMethod, value); }

    [Display(GroupName = "三角形化", Name = "最小頂点数", Order = 30)]
    [AnimationSlider("F0", "", 3, 16)]
    public Animation MinVertices { get; } = new Animation(4, 3, 32);

    [Display(GroupName = "三角形化", Name = "法線を保持", Order = 40)]
    [ToggleSlider]
    public bool KeepNormals { get => keepNormals; set => Set(ref keepNormals, value); }

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return MinVertices;
    }

    public override MeshModifierItem Evaluate(long frame, long length, int fps, bool useBlenderAxis) => new()
    {
        Type = MeshModifierType.Triangulate,
        Name = TypeDisplayName,
        Enabled = IsEnabled,
        TriangulateQuadMethod = QuadMethod,
        TriangulateNgonMethod = NgonMethod,
        TriangulateMinVertices = EvalInt(MinVertices, frame, length, fps, 3, 32),
        TriangulateKeepNormals = KeepNormals,
    };

    public override D3DModifierEntry Clone()
    {
        var c = new D3DTriangulateModifier
        {
            IsEnabled = IsEnabled,
            QuadMethod = QuadMethod,
            NgonMethod = NgonMethod,
            KeepNormals = KeepNormals,
        };
        c.MinVertices.CopyFrom(MinVertices);
        return c;
    }
}
