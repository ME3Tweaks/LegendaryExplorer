using System.Windows;
using System.Windows.Controls;

namespace LegendaryExplorer.Tools.LevelEditor;

public partial class TerrainPanel : UserControl
{
    public TerrainPanel() => InitializeComponent();

    //the editor window does the work: it owns the selection, the asset picker and the undo history
    private LevelEditor Editor => (LevelEditor)Window.GetWindow(this);

    private void TerrainLayerMaterial_Click(object sender, RoutedEventArgs e) => Editor.TerrainLayerMaterial_Click(sender, e);
    private void TerrainLayerMaterialTool_Click(object sender, RoutedEventArgs e) => Editor.TerrainLayerMaterialTool_Click(sender, e);
    private void TerrainLayerEdit_Click(object sender, RoutedEventArgs e) => Editor.TerrainLayerEdit_Click(sender, e);
}
