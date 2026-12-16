using System.Collections.Generic;
using System.Windows;
using LegendaryExplorer.Misc;
using LegendaryExplorerCore.Misc;

namespace LegendaryExplorer.Dialogs
{
    public partial class DropdownPromptDialog : NotifyPropertyChangedWindowBase
    {
        public ObservableCollectionExtended<string> Items { get; } = new();
        public string Response => (string)Selection_Combobox.SelectedItem;

        public DropdownPromptDialog(string question, string title, string watermark, IEnumerable<string> items, Window owner, int defaultIndex = -1)
        {
            Owner = owner;
            InitializeComponent();
            txtInfo.Text = question;
            Title = title;
            Selection_Combobox.Watermark = watermark;
            Items.AddRange(items);
            if (defaultIndex >= 0 && defaultIndex < Items.Count)
            {
                Selection_Combobox.SelectedIndex = defaultIndex;
            }
        }

        private void btnOk_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
            Close();
        }

        private void btnCancel_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}