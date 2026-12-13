using System.Windows;
using Xceed.Wpf.Toolkit;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// The edit an editor's color picker has under way: from when it opens (<see cref="ColorPicker.OpenedEvent"/>, which its eyedropper doesn't raise
/// again) until it closes, or until it's taken out of the editor (its row made again by an undo), which doesn't close it. What's edited with it
/// meanwhile is one undo step
/// </summary>
internal sealed class ColorPickerEdits
{
    private ColorPicker open;
    private object edit;

    public ColorPickerEdits(System.Windows.UIElement root)
    {
        root.AddHandler(ColorPicker.OpenedEvent, new RoutedEventHandler((_, e) => (open, edit) = ((ColorPicker)e.OriginalSource, new object())));
        root.AddHandler(ColorPicker.ClosedEvent, new RoutedEventHandler((_, e) =>
        {
            if (e.OriginalSource == open) (open, edit) = (null, null);
        }));
    }

    /// <summary>The edit under way, another each time a picker opens; null while none is</summary>
    public object Current => open is { IsLoaded: true } ? edit : null;
}
