using System.ComponentModel.DataAnnotations;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.Effects;

/// <summary>
/// 押し出しの側面タイプ。
/// </summary>
public enum ExtrusionSideType
{
    [Display(Name = "画像")] Image = 1,
    [Display(Name = "単色")] Solid = 2,
}

/// <summary>
/// 押し出しの描画方式。
/// </summary>
public enum ExtrusionRenderMode
{
    [Display(Name = "レイマーチング")] Raymarch = 0,
    [Display(Name = "3Dメッシュ作成")] Mesh3D = 1,
}
