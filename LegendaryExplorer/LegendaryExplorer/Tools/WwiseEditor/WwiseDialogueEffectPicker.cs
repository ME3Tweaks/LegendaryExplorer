using System.Linq;
using System.Windows;
using System.Windows.Controls;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using ME3Tweaks.Wwiser.Model.ParameterNode;

namespace LegendaryExplorer.Tools.WwiseEditor;

internal static class WwiseDialogueEffectPicker
{
    // The caller adds its own defaults before the groups. Keep selection tied to the
    // preset itself, independent of the number of headers and compatible imports.
    public static int AddPresets(ComboBox picker, MEGame game, InitialFxParams current = null)
    {
        int match = -1;
        foreach (var group in WwiseDialogueEffect.ForGame(game).GroupBy(p => p.Purpose))
        {
            picker.Items.Add(new ComboBoxItem
            {
                Content = group.Key, FontWeight = FontWeights.SemiBold, IsEnabled = false,
                IsHitTestVisible = false, Focusable = false, Margin = new Thickness(0, 6, 0, 1)
            });
            foreach (var preset in group)
            {
                int index = picker.Items.Add(new ComboBoxItem
                {
                    Content = preset.DisplayName(game), Tag = preset,
                    ToolTip = $"{preset.Chain}\nLoads settings from {preset.Game}."
                });
                if (current != null && preset.Matches(current))
                    match = index;
            }
        }
        return match;
    }

    public static WwiseDialogueEffect Selected(ComboBox picker) =>
        (picker.SelectedItem as ComboBoxItem)?.Tag as WwiseDialogueEffect;
}
