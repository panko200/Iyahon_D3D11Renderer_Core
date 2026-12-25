using System;
using System.Windows;
using System.Windows.Data;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Views.Converters;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.ShapeKeys;

internal class ShapeKeyStackEditorAttribute : PropertyEditorAttribute2
{
    public ShapeKeyStackEditorAttribute() => PropertyEditorSize = PropertyEditorSize.FullWidth;

    public override FrameworkElement Create() => new ShapeKeyStackEditor();

    public override void SetBindings(FrameworkElement control, ItemProperty[] itemProperties)
    {
        if (control is not ShapeKeyStackEditor editor)
            throw new ArgumentException("control is not ShapeKeyStackEditor");

        control.SetBinding(
            ShapeKeyStackEditor.ShapeKeysProperty,
            ItemPropertiesBinding.Create2(itemProperties));

        editor.Properties = itemProperties;
        editor.SelectIndex(0);
    }

    public override void ClearBindings(FrameworkElement control)
    {
        if (control is not ShapeKeyStackEditor editor)
            throw new ArgumentException("control is not ShapeKeyStackEditor");

        BindingOperations.ClearBinding(control, ShapeKeyStackEditor.ShapeKeysProperty);
        editor.Properties = null;
    }
}
