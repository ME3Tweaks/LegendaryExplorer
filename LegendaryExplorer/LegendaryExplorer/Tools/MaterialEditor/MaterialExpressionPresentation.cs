using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using Xceed.Wpf.Toolkit;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>Expressions select a reusable body template, or supply their own resource key.</summary>
public sealed class MaterialExpressionBodySelector : DataTemplateSelector
{
    public override DataTemplate SelectTemplate(object item, DependencyObject container) =>
        item is MaterialGraphNode node && container is FrameworkElement element
            ? (DataTemplate)element.FindResource(node.BodyTemplateKey) : null;
}

/// <summary>Reusable field templates bind directly to the concrete expression's CLR property.</summary>
public static class MaterialExpressionBinding
{
    public static readonly DependencyProperty FieldProperty = DependencyProperty.RegisterAttached(
        "Field", typeof(object), typeof(MaterialExpressionBinding), new PropertyMetadata(null, BindField));
    public static object GetField(DependencyObject element) => element.GetValue(FieldProperty);
    public static void SetField(DependencyObject element, object value) => element.SetValue(FieldProperty, value);

    private static void BindField(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        var target = element switch
        {
            SingleUpDown => SingleUpDown.ValueProperty,
            IntegerUpDown => IntegerUpDown.ValueProperty,
            ColorPicker => ColorPicker.SelectedColorProperty,
            CheckBox => ToggleButton.IsCheckedProperty,
            TextBox => TextBox.TextProperty,
            ComboBox => Selector.SelectedItemProperty,
            _ => null
        };
        if (target == null) return;
        if (args.NewValue is not MaterialGraphPropertyEditor field)
        {
            BindingOperations.ClearBinding(element, target);
            if (element is ComboBox) BindingOperations.ClearBinding(element, ItemsControl.ItemsSourceProperty);
            return;
        }
        // The choices first: a selection the list doesn't have yet is dropped
        if (element is ComboBox && field is MaterialEnumEditor)
            BindingOperations.SetBinding(element, ItemsControl.ItemsSourceProperty, new Binding(nameof(MaterialEnumEditor.Values)) { Source = field });
        BindingOperations.SetBinding(element, target, new Binding(field.PropertyName ?? "Value")
        {
            Source = field.PropertyName == null ? field : field.Owner,
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = element is TextBox ? UpdateSourceTrigger.LostFocus : UpdateSourceTrigger.PropertyChanged,
            ValidatesOnExceptions = true
        });
    }
}
