using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using Iyahon_D3D11Renderer_Core.D3DEffect.Modifiers;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modifiers;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.Effects;

/// <summary>
/// 3Dモデル・3D図形・2Dレイヤーに対してタイムライン上でアニメーション可能なモディファイアを適用する映像エフェクト。
/// </summary>
[VideoEffect("D3Dモディファイア", new[] { "D3D" }, new[] { "3D", "D3D", "モディファイア", "Modifier", "シンプル変形", "Twist", "Bend", "Taper", "Stretch", "ミラー", "配列", "ベベル", "ブーリアン", "細分化", "ディスプレイス" })]
public class D3DModifierVideoEffect : VideoEffectBase, ID3DVideoEffect
{
    public override string Label => Modifiers.Count == 0 ? "D3Dモディファイア" : $"D3Dモディファイア ({Modifiers.Count})";

    public string D3DEffectId => typeof(ModifierMeshD3DEffect).FullName ?? "";

    [Display(GroupName = "モディファイア", Description = "アニメーション対応の3Dモディファイアスタックです。3Dモデル・3D図形・2Dレイヤーに上から順に適用されます。")]
    [D3DModifierStackEditor]
    public ImmutableList<D3DModifierEntry> Modifiers
    {
        get => modifiers;
        set => Set(ref modifiers, value ?? ImmutableList<D3DModifierEntry>.Empty);
    }
    private ImmutableList<D3DModifierEntry> modifiers = ImmutableList<D3DModifierEntry>.Empty;

    public void AppendEvaluatedModifiers(List<MeshModifierItem> dst, long frame, long length, int fps, bool useBlenderAxis)
    {
        for (int i = 0; i < modifiers.Count; i++)
        {
            var entry = modifiers[i];
            if (entry == null || !entry.IsEnabled) continue;
            dst.Add(entry.Evaluate(frame, length, fps, useBlenderAxis));
        }
    }

    public bool HasEnabledModifiers()
    {
        for (int i = 0; i < modifiers.Count; i++)
        {
            if (modifiers[i] is { IsEnabled: true })
                return true;
        }
        return false;
    }

    public void ConfigureEffect(ID3DEffect effect, long frame, long length, int fps)
    {
    }

    public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices)
        => new D3DPassthroughProcessor();

    protected override IEnumerable<IAnimatable> GetAnimatables() => Modifiers;

    public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription)
        => Array.Empty<string>();
}
