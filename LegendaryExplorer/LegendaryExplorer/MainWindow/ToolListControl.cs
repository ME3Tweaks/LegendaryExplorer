using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace LegendaryExplorer.MainWindow
{
    public abstract class ToolListControl : UserControl
    {
        protected List<Tool> tools = [];

        protected void SetToolList(IEnumerable<Tool> enumerable)
        {
            tools = enumerable.ToList();
            tools.Sort((x, y) => x.name.CompareTo(y.name));
        }

        protected void Button_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.DataContext is Tool t)
            {
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                {
                    t.IsFavorited = !t.IsFavorited;
                }
                else
                {
                    t.open();
                }
            }
        }
    }
}
