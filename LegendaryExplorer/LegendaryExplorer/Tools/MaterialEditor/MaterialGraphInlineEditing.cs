using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>Keep node controls' mouse and keyboard gestures out of graph dragging and shortcuts.</summary>
public static class MaterialGraphInlineEditing
{
    public static readonly DependencyProperty IsEditorProperty = DependencyProperty.RegisterAttached(
        "IsEditor", typeof(bool), typeof(MaterialGraphInlineEditing), new PropertyMetadata(false, Changed));
    public static bool GetIsEditor(DependencyObject element) => (bool)element.GetValue(IsEditorProperty);
    public static void SetIsEditor(DependencyObject element, bool value) => element.SetValue(IsEditorProperty, value);

    private static void Changed(DependencyObject obj, DependencyPropertyChangedEventArgs args)
    {
        if (obj is not UIElement element) return;
        if ((bool)args.NewValue)
        {
            element.MouseDown += StopMouse;
            element.MouseUp += StopMouse;
            element.MouseWheel += StopMouse;
        }
        else
        {
            element.MouseDown -= StopMouse;
            element.MouseUp -= StopMouse;
            element.MouseWheel -= StopMouse;
        }
    }

    private static void StopMouse(object sender, MouseEventArgs e) => e.Handled = true;

    internal static bool IsEditing(DependencyObject source)
    {
        for (var current = source; current != null; current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
            if (GetIsEditor(current)) return true;
        return false;
    }
}
