using System;
using System.Windows;
using System.Windows.Data;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Views.Converters;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.MeshDeform;

/// <summary>
/// <see cref="Effects.D3DMeshDeformVideoEffect.Points"/> 用の Zスライス＋3D座標アニメ対応カスタムエディタ属性。
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
internal sealed class D3DMeshDeformEditorAttribute : PropertyEditorAttribute2
{
    public D3DMeshDeformEditorAttribute() => PropertyEditorSize = PropertyEditorSize.FullWidth;

    public override FrameworkElement Create() => new D3DMeshDeformEditor();

    public override void SetBindings(FrameworkElement control, ItemProperty[] itemProperties)
    {
        if (control is not D3DMeshDeformEditor editor)
            throw new ArgumentException("control is not D3DMeshDeformEditor");

        editor.SetBinding(
            D3DMeshDeformEditor.PointsProperty,
            ItemPropertiesBinding.Create2(itemProperties));

        editor.Properties = itemProperties;
    }

    public override void ClearBindings(FrameworkElement control)
    {
        if (control is not D3DMeshDeformEditor editor)
            throw new ArgumentException("control is not D3DMeshDeformEditor");

        BindingOperations.ClearBinding(editor, D3DMeshDeformEditor.PointsProperty);
        editor.Properties = null;
    }
}
