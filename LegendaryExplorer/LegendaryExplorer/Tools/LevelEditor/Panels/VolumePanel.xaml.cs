using System.Windows;
using System.Windows.Controls;

namespace LegendaryExplorer.Tools.LevelEditor;

public partial class VolumePanel : UserControl
{
    public VolumePanel() => InitializeComponent();

    //the editor window does the work: it owns the selection and the undo history
    private LevelEditor Editor => (LevelEditor)Window.GetWindow(this);

    private void SelectVolumePiece_Click(object sender, RoutedEventArgs e) => Editor.SelectVolumePiece_Click(sender, e);
    private void DuplicateVolumePiece_Click(object sender, RoutedEventArgs e) => Editor.DuplicateVolumePiece_Click(sender, e);
    private void SplitVolumeFace_Click(object sender, RoutedEventArgs e) => Editor.SplitVolumeFace_Click(sender, e);
    private void DeleteVolumePiece_Click(object sender, RoutedEventArgs e) => Editor.DeleteVolumePiece_Click(sender, e);
    private void DeleteVolumePoints_Click(object sender, RoutedEventArgs e) => Editor.DeleteVolumePoints_Click(sender, e);
}
