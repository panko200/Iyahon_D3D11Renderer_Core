using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Numerics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.Effects;

public enum D3DCenterAlignX
{
    [Display(Name = "原点 (0)")]
    Origin = 0,

    [Display(Name = "左端 (-X)")]
    Left = 1,

    [Display(Name = "中央")]
    Center = 2,

    [Display(Name = "右端 (+X)")]
    Right = 3,

    [Display(Name = "カスタム")]
    Custom = 4,
}

public enum D3DCenterAlignY
{
    [Display(Name = "原点 (0)")]
    Origin = 0,

    [Display(Name = "上端")]
    Top = 1,

    [Display(Name = "中央")]
    Center = 2,

    [Display(Name = "下端")]
    Bottom = 3,

    [Display(Name = "カスタム")]
    Custom = 4,
}

public enum D3DCenterAlignZ
{
    [Display(Name = "原点 (0)")]
    Origin = 0,

    [Display(Name = "手前")]
    Front = 1,

    [Display(Name = "中央")]
    Center = 2,

    [Display(Name = "奥")]
    Back = 3,

    [Display(Name = "カスタム")]
    Custom = 4,
}

public struct CenterPoint3DParameters
{
    public bool Enabled;
    public D3DCenterAlignX AlignX;
    public D3DCenterAlignY AlignY;
    public D3DCenterAlignZ AlignZ;
    public Vector3 CustomOffset;
    public bool IsKeepPosition;
}

/// <summary>
/// Z軸に対応した3D中心位置（ピボット）エフェクト。
/// 3Dモデル・3D図形・D3Dエフェクト・2Dレイヤーの回転・拡大縮小の基準点を X/Y/Z の3軸で設定します。
/// </summary>
[VideoEffect("D3D中心位置", new[] { "D3D" }, new[] { "3D", "D3D", "中心位置", "Center", "Pivot", "ピボット", "Z軸" })]
public class D3DCenterPointVideoEffect : VideoEffectBase
{
    public override string Label => "D3D中心位置";

    [Display(GroupName = "基準位置", Name = "横 (X)", Description = "X軸の基準位置を選択します（「カスタム」または各基準＋下のX値で調整）。", Order = 10)]
    [EnumComboBox]
    public D3DCenterAlignX Horizontal
    {
        get => horizontal;
        set => Set(ref horizontal, value);
    }
    private D3DCenterAlignX horizontal = D3DCenterAlignX.Custom;

    [Display(GroupName = "基準位置", Name = "縦 (上下)", Description = "上下方向の基準位置を選択します。", Order = 20)]
    [EnumComboBox]
    public D3DCenterAlignY Vertical
    {
        get => vertical;
        set => Set(ref vertical, value);
    }
    private D3DCenterAlignY vertical = D3DCenterAlignY.Custom;

    [Display(GroupName = "基準位置", Name = "奥行 (前後)", Description = "奥行方向の基準位置を選択します。", Order = 30)]
    [EnumComboBox]
    public D3DCenterAlignZ Depth
    {
        get => depth;
        set => Set(ref depth, value);
    }
    private D3DCenterAlignZ depth = D3DCenterAlignZ.Custom;

    [Display(GroupName = "座標オフセット", Name = "X", Description = "X方向の中心位置（または基準位置からの微調整量）です。", Order = 40)]
    [AnimationSlider("F1", "px", -500, 500)]
    public Animation X { get; } = new Animation(0.0, -100000.0, 100000.0);

    [Display(GroupName = "座標オフセット", Name = "Y", Description = "Y方向の中心位置（Blender軸ON時は奥行き方向）です。", Order = 50)]
    [AnimationSlider("F1", "px", -500, 500)]
    public Animation Y { get; } = new Animation(0.0, -100000.0, 100000.0);

    [Display(GroupName = "座標オフセット", Name = "Z", Description = "Z方向の中心位置（Blender軸ON時は上下方向）です。", Order = 60)]
    [AnimationSlider("F1", "px", -500, 500)]
    public Animation Z { get; } = new Animation(0.0, -100000.0, 100000.0);

    [Display(GroupName = "オプション", Name = "位置を保持", Description = "ONにすると中心位置を動かしてもオブジェクトの見かけの位置がズレず、その場で回転・拡大縮小の支点だけ移動します。", Order = 70)]
    [ToggleSlider]
    public bool IsKeepPosition
    {
        get => isKeepPosition;
        set => Set(ref isKeepPosition, value);
    }
    private bool isKeepPosition = false;

    public CenterPoint3DParameters Evaluate(long frame, long length, int fps, bool useBlenderAxis)
    {
        var raw = new Vector3(
            (float)X.GetValue(frame, length, fps),
            (float)Y.GetValue(frame, length, fps),
            (float)Z.GetValue(frame, length, fps));

        return new CenterPoint3DParameters
        {
            Enabled = true,
            AlignX = Horizontal,
            AlignY = Vertical,
            AlignZ = Depth,
            CustomOffset = useBlenderAxis ? BlenderAxisMath.BlenderToWorld(raw) : raw,
            IsKeepPosition = IsKeepPosition,
        };
    }

    public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices)
        => new D3DPassthroughProcessor();

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return X;
        yield return Y;
        yield return Z;
    }

    public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription)
        => Array.Empty<string>();
}
