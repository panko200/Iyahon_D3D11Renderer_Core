using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.ShapeKeys;

/// <summary>
/// 「D3D11 3Dモデル」の図形UI上でアニメーション可能なシェイプキー（モーフ）1項目。
/// </summary>
public sealed class ShapeKeyTrackEntry : Animatable
{
    public bool IsEnabled { get; set; } = true;

    public string KeyName { get; set; } = string.Empty;

    [Display(Name = "強さ", Description = "シェイプキーの適用率です（0%〜100%、負値や100%超の誇張表現も可能）。")]
    [AnimationSlider("F1", "%", 0, 100)]
    public Animation Weight { get; } = new Animation(0.0, -200.0, 200.0);

    public ShapeKeyTrackEntry() { }

    public ShapeKeyTrackEntry(string keyName, double initialWeightPercent = 0.0)
    {
        KeyName = keyName;
        Weight.Values[0].Value = initialWeightPercent;
    }

    public ShapeKeyTrackEntry Clone()
    {
        var copy = new ShapeKeyTrackEntry
        {
            IsEnabled = IsEnabled,
            KeyName = KeyName,
        };
        copy.Weight.CopyFrom(Weight);
        return copy;
    }

    public float EvaluateWeight(long frame, long length, int fps)
        => IsEnabled ? (float)(Weight.GetValue(frame, length, fps) / 100.0) : 0f;

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return Weight;
    }
}
