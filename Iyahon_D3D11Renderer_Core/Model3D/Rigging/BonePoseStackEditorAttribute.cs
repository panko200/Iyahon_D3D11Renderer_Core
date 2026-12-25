using System;
using System.Windows;
using System.Windows.Data;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Views.Converters;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging;

[AttributeUsage(AttributeTargets.Property)]
internal sealed class BonePoseStackEditorAttribute : PropertyEditorAttribute2
{
    public BonePoseStackEditorAttribute() => PropertyEditorSize = PropertyEditorSize.FullWidth;

    public override FrameworkElement Create() => new BonePoseStackEditor();

    public override void SetBindings(FrameworkElement control, ItemProperty[] itemProperties)
    {
        if (control is not BonePoseStackEditor editor)
            throw new ArgumentException("control is not BonePoseStackEditor");

        control.SetBinding(
            BonePoseStackEditor.BoneTracksProperty,
            ItemPropertiesBinding.Create2(itemProperties));

        editor.Properties = itemProperties;
        editor.SelectIndex(0);
    }

    public override void ClearBindings(FrameworkElement control)
    {
        if (control is not BonePoseStackEditor editor)
            throw new ArgumentException("control is not BonePoseStackEditor");

        BindingOperations.ClearBinding(control, BonePoseStackEditor.BoneTracksProperty);
        editor.Properties = null;
    }
}
