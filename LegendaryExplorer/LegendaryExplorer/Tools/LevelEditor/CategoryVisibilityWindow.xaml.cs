using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>Chooses which of the outliner's categories are visible when a level set is opened (<see cref="OutlinerCategories"/>). Done stores the choices</summary>
public partial class CategoryVisibilityWindow : Window
{
    //states of the dialog's own, not the open level set's
    private readonly List<OutlinerCategoryState> rows = [.. OutlinerCategories.All.Select(name => new OutlinerCategoryState(name))];

    public CategoryVisibilityWindow()
    {
        InitializeComponent();
        EditorTitleBar.Apply(this);
        RowList.ItemsSource = rows;
    }

    private void ResetAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in rows) row.IsVisible = OutlinerCategories.IsVisibleOutOfTheBox(row.Name);
    }

    private void Done_Click(object sender, RoutedEventArgs e)
    {
        OutlinerCategories.SetVisibleByDefault(rows.Select(row => (row.Name, row.IsVisible)));
        DialogResult = true;
    }
}
