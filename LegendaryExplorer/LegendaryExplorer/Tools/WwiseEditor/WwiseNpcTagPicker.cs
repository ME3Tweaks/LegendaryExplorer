using System;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace LegendaryExplorer.Tools.WwiseEditor;

internal static class WwiseNpcTagPicker
{
    public static void EnableSearch(ComboBox box)
    {
        bool updating = false;
        box.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, e) =>
        {
            if (updating || e.OriginalSource is not TextBox editor || !editor.IsFocused ||
                editor.Text == box.SelectedItem as string) return;

            // WPF clears the edit text when the selected item disappears and selects all on open.
            string text = editor.Text;
            int start = editor.SelectionStart, length = editor.SelectionLength;
            updating = true;
            try
            {
                box.SelectedIndex = -1;
                box.Text = text;
                string query = text.Trim();
                box.Items.Filter = query.Length == 0 ? null :
                    item => ((string)item).Contains(query, StringComparison.OrdinalIgnoreCase);
                if (query.Length > 0) box.IsDropDownOpen = box.HasItems;
                if (!box.HasItems) box.Items.Filter = null;
                editor.Select(start, length);
            }
            finally
            {
                updating = false;
            }
        }));
        box.DropDownClosed += (_, _) => box.Items.Filter = null;
    }
}
