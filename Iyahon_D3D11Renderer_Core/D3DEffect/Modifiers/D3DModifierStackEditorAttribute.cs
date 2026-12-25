using System;
using System.Windows;
using System.Windows.Data;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Views.Converters;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.Modifiers;

internal class D3DModifierStackEditorAttribute : PropertyEditorAttribute2
{
    public D3DModifierStackEditorAttribute() => PropertyEditorSize = PropertyEditorSize.FullWidth;

    public override FrameworkElement Create() => new D3DModifierStackEditor();

    public override void SetBindings(FrameworkElement control, ItemProperty[] itemProperties)
    {
        if (control is not D3DModifierStackEditor editor)
            throw new ArgumentException("control is not D3DModifierStackEditor");

        control.SetBinding(
            D3DModifierStackEditor.ModifiersProperty,
            ItemPropertiesBinding.Create2(itemProperties));

        editor.Properties = itemProperties;
        editor.SelectIndex(0);
    }

    public override void ClearBindings(FrameworkElement control)
    {
        if (control is not D3DModifierStackEditor editor)
            throw new ArgumentException("control is not D3DModifierStackEditor");

        BindingOperations.ClearBinding(control, D3DModifierStackEditor.ModifiersProperty);
        editor.Properties = null;
    }
}
