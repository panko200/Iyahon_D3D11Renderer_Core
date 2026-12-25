using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Numerics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.MeshDeform;

/// <summary>
/// 「D3Dメッシュ変形」の1つの格子制御点（X/Y/Z 変位% のアニメーション対応）。
/// </summary>
public class D3DMeshDeformPoint : Animatable
{
    [Display(GroupName = "制御点オフセット", Name = "X", Description = "制御点の横方向オフセット量（%）です。", Order = 10)]
    [AnimationSlider("F1", "%", -100.0, 100.0)]
    public Animation X { get; } = new Animation(0.0, -5000.0, 5000.0);

    [Display(GroupName = "制御点オフセット", Name = "Y", Description = "制御点の縦方向オフセット量（%）です。", Order = 20)]
    [AnimationSlider("F1", "%", -100.0, 100.0)]
    public Animation Y { get; } = new Animation(0.0, -5000.0, 5000.0);

    [Display(GroupName = "制御点オフセット", Name = "Z", Description = "制御点の奥行（Z）方向オフセット量（%）です。", Order = 30)]
    [AnimationSlider("F1", "%", -100.0, 100.0)]
    public Animation Z { get; } = new Animation(0.0, -5000.0, 5000.0);

    public D3DMeshDeformPoint() { }

    public Vector3 Evaluate(long frame, long length, int fps) => new(
        (float)X.GetValue(frame, length, fps),
        (float)Y.GetValue(frame, length, fps),
        (float)Z.GetValue(frame, length, fps));

    public D3DMeshDeformPoint Clone()
    {
        var copy = new D3DMeshDeformPoint();
        copy.X.CopyFrom(X);
        copy.Y.CopyFrom(Y);
        copy.Z.CopyFrom(Z);
        return copy;
    }

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return X;
        yield return Y;
        yield return Z;
    }
}
