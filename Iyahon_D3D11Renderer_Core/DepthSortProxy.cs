using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Windows;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Project.Items;

#nullable enable
namespace Iyahon_D3D11Renderer_Core;

/// <summary>
/// Per-Item D3D11 デプスソートのトグル用プロキシ。
/// PropertiesEditorPatch が選択中の IVideoItem を渡して生成する。
/// </summary>
internal sealed class DepthSortProxy : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private readonly IVideoItem[] _items;

    public DepthSortProxy(IVideoItem[] items)
    {
        _items = items;
    }

    [Display(
        GroupName = "描画",
        Name = "D3D11描画",
        Description = "ONにすると D3D11 のデプスバッファを使って前後関係を正確に描画します。\nアイテムごとに個別に設定できます。",
        Order = 502)]
    [ToggleSlider]
    public bool UseD3D11DepthSort
    {
        get
        {
            // 全アイテムが有効なら true、それ以外は false
            foreach (var item in _items)
            {
                if (!DepthSortRendererPatch.IsEnabledForItem(item))
                    return false;
            }
            return _items.Length > 0;
        }
        set
        {
            bool changed = false;
            foreach (var item in _items)
            {
                if (DepthSortRendererPatch.IsEnabledForItem(item) != value)
                {
                    DepthSortRendererPatch.SetEnabledForItem(item, value);
                    changed = true;
                }
            }
            if (changed)
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UseD3D11DepthSort)));
                Application.Current.Dispatcher.BeginInvoke(
                    DepthSortVideoPlayerPatch.SetTimelineChanged);
            }
        }
    }

    [Display(
        GroupName = "描画",
        Name = "ライティング無効",
        Description = "ONにすると D3D11 描画時に光源や影の影響を受けず、元の色（アンリット／アニメ調）のまま描画します。\n2D・3Dアイテム両方に対応します。",
        Order = 503)]
    [ToggleSlider]
    public bool DisableD3D11Lighting
    {
        get
        {
            foreach (var item in _items)
            {
                if (!DepthSortRendererPatch.IsLightingDisabledForItem(item))
                    return false;
            }
            return _items.Length > 0;
        }
        set
        {
            bool changed = false;
            foreach (var item in _items)
            {
                if (DepthSortRendererPatch.IsLightingDisabledForItem(item) != value)
                {
                    DepthSortRendererPatch.SetLightingDisabledForItem(item, value);
                    changed = true;
                }
            }
            if (changed)
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisableD3D11Lighting)));
                Application.Current.Dispatcher.BeginInvoke(
                    DepthSortVideoPlayerPatch.SetTimelineChanged);
            }
        }
    }
}
