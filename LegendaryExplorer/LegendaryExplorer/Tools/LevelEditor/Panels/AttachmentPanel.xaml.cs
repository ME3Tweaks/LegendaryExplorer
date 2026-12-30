using System.Windows;
using System.Windows.Controls;

namespace LegendaryExplorer.Tools.LevelEditor;

public partial class AttachmentPanel : UserControl
{
    public AttachmentPanel() => InitializeComponent();

    //the editor window does the work: it owns the selection and the undo history
    private LevelEditor Editor => (LevelEditor)Window.GetWindow(this);

    private void SelectBase_Click(object sender, RoutedEventArgs e) => Editor.SelectAttachedActor(Editor.SelectedAttachment.Base);
    private void DetachFromBase_Click(object sender, RoutedEventArgs e) => Editor.DetachActor(Editor.SelectedAttachment.Actor);
    private void SelectAllAttached_Click(object sender, RoutedEventArgs e) => Editor.SelectAllAttached();
    private void SelectAttached_Click(object sender, RoutedEventArgs e) => Editor.SelectAttachedActor((ActorProxy)((Button)sender).DataContext);
    private void DetachAttached_Click(object sender, RoutedEventArgs e) => Editor.DetachActor((ActorProxy)((Button)sender).DataContext);
}
