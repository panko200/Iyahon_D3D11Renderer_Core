using System;
using System.Numerics;
using Iyahon_D3D11Renderer_Core.Lighting;
using Vortice.Direct3D11;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect;

/// <summary>
/// D3D描画時に各エフェクトに渡される共通コンテキスト。
/// エフェクト固有パラメータは各 ID3DEffect 実装のプロパティで設定する。
/// </summary>
public class D3DRenderContext
{
    /// <summary>ワールド変換行列</summary>
    public Matrix4x4 WorldMatrix { get; set; }

    /// <summary>非一様スケール・反転対応の法線変換行列（WorldMatrix上位3x3の逆転置）</summary>
    public Matrix4x4 NormalMatrix { get; set; } = Matrix4x4.Identity;

    /// <summary>
    /// 3Dプレビュー用の ViewProjection 行列。
    /// HalfScreenWidth == 0 のとき、エフェクトはこの行列でクリップ座標変換を行う。
    /// HalfScreenWidth > 0 のときは従来のスクリーン空間変換を使用する。
    /// </summary>
    public Matrix4x4 ViewProjectionMatrix { get; set; } = Matrix4x4.Identity;

    /// <summary>
    /// 描画カメラのワールド座標位置。
    /// 3Dプレビュー時は Preview のカメラ位置を設定する。
    /// レイマーチング系エフェクト（押し出し等）で使用。
    /// </summary>
    public Vector3 CameraWorldPosition { get; set; } = new Vector3(0, 0, 1000);

    /// <summary>テクスチャ幅（ピクセル）</summary>
    public int TextureWidth { get; set; }

    /// <summary>テクスチャ高さ（ピクセル）</summary>
    public int TextureHeight { get; set; }

    /// <summary>画面幅の半分 (0 の場合は ViewProjectionMatrix を使用)</summary>
    public float HalfScreenWidth { get; set; }

    /// <summary>画面高さの半分</summary>
    public float HalfScreenHeight { get; set; }

    /// <summary>不透明度 (0.0〜1.0)</summary>
    public float Opacity { get; set; } = 1f;

    /// <summary>αクリップ閾値</summary>
    public float AlphaThreshold { get; set; } = 0.004f;

    /// <summary>YMM4のCamera行列（ビュー行列相当）。カメラ位置計算に使用。</summary>
    public Matrix4x4 CameraMatrix { get; set; } = Matrix4x4.Identity;

    public bool IsShadowPass { get; set; } = false;
    public Vector3 ShadowLightPos { get; set; } = Vector3.Zero;
    public float ShadowLightRange { get; set; } = 0f;

    public bool IsOitPass { get; set; } = false;
    public bool IsSemiTransPass { get; set; } = false;
    public bool IsDepthOnlyPass { get; set; } = false;
    public bool DisableLighting { get; set; } = false;
    public SceneWindField SceneWind { get; set; }

    public MaterialOverrideParameters Material { get; set; }
    public ID3D11ShaderResourceView? NormalMapSrv { get; set; }
    public ID3D11ShaderResourceView? RoughnessMapSrv { get; set; }
    public Vector2 BoundsCenter { get; set; }
    public Effects.CenterPoint3DParameters CenterPoint3D { get; set; }
    public long FrameSequenceId { get; set; }
}

/// <summary>
/// D3Dエフェクトの情報（レジストリ用）。
/// </summary>
public sealed class D3DEffectInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Category { get; init; }
    public required Type EffectType { get; init; }
}

/// <summary>
/// 外部プラグインが実装するD3Dエフェクトのインターフェース。
/// 各エフェクトは入力テクスチャを受け取り、D3D11でジオメトリを描画する。
/// エフェクト固有パラメータは実装クラスのプロパティとして公開し、
/// 対応する ID3DVideoEffect.ConfigureEffect() で設定する。
/// </summary>
public interface ID3DEffect : IDisposable
{
    /// <summary>エフェクト名（表示用）</summary>
    string Name { get; }

    /// <summary>カテゴリ（UI分類用）</summary>
    string Category { get; }

    /// <summary>
    /// D3D11リソースを初期化する。
    /// デバイスが変更された場合に再呼び出しされる。
    /// </summary>
    void Initialize(ID3D11Device device, ID3D11DeviceContext ctx);

    /// <summary>
    /// エフェクトのジオメトリを描画する。
    /// 呼び出し側で RenderTarget, DepthStencil, Viewport, BlendState 等は設定済み。
    /// エフェクトは VS/PS を設定し、入力テクスチャを使って描画する。
    /// エフェクト固有パラメータは事前にプロパティ経由で設定済みであること。
    /// </summary>
    void Render(ID3D11DeviceContext ctx, ID3D11Device device,
                ID3D11ShaderResourceView inputSrv,
                D3DRenderContext renderContext);
}

/// <summary>
/// OIT / 半透明パス・深度専用パスに対応したD3Dエフェクト用マーカーインターフェース。
/// これを実装したエフェクトは OIT パスおよび Standard 半透明パスでも適切にシェーダーを切り替えて描画される。
/// </summary>
public interface IOitCapableD3DEffect : ID3DEffect
{
}

/// <summary>
/// 外部の「D3Dメッシュ変形」(3Dラティス) を受け取ってジオメトリを変形できるD3Dエフェクト用インターフェース。
/// </summary>
public interface ILatticeDeformableD3DEffect : ID3DEffect
{
    MeshDeform.Lattice3DData? Lattice { get; set; }
}

/// <summary>
/// 外部の「D3Dモディファイア」スタックを受け取ってジオメトリを変形できるD3Dエフェクト用インターフェース。
/// </summary>
public interface IModifierDeformableD3DEffect : ID3DEffect
{
    string? ModifierStackJson { get; set; }
}

/// <summary>
/// メイン描画の半透明・OIT解決後に、深度テスト有効・深度書き込み無効で
/// 追加描画（加算発光パーティクルやStandardモードの多層ソフトパーティクル等）を行うD3Dエフェクト用インターフェース。
/// </summary>
public interface IPostPassD3DEffect : ID3DEffect
{
    bool UsesPostTransparentPass { get; }
    bool IsPostPassAdditive { get; }
    void RenderPostPass(
        ID3D11DeviceContext ctx,
        ID3D11Device device,
        ID3D11ShaderResourceView inputSrv,
        D3DRenderContext renderContext);
}
