using System;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.Tools.LevelEditor;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// The material editor (<see cref="MaterialGraphEditor"/>) on its own, opened by another tool on one material of a package that tool owns (the Level
/// Editor's uncommitted materials: <see cref="MaterialWorkspace"/>), which it configures through <see cref="Editor"/> before <see cref="OpenAsync"/>
/// </summary>
public partial class MaterialEditorDialog : TrackingNotifyPropertyChangedWindowBase
{
    //the user agreed to drop the graph's edits, for this close
    private bool closeConfirmed;
    private bool waitingToClose;

    internal MaterialGraphEditor GraphEditor => Editor;

    public MaterialEditorDialog(string title) : base("Material Editor Dialog", false, followAppTheme: false)
    {
        InitializeComponent();
        Title = title;
        EditorTitleBar.Apply(this);
    }

    /// <summary>
    /// Opens <paramref name="material"/>, an export of <paramref name="package"/>, or a new material of <paramref name="newClass"/> (with
    /// <paramref name="newProperties"/>) when it's null. If it can't be opened, says why and closes
    /// </summary>
    internal async Task OpenAsync(IMEPackage package, ExportEntry material, string newClass = null, PropertyCollection newProperties = null)
    {
        try
        {
            await Editor.OpenAsync(package, material, newClass, newProperties);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            MessageBox.Show(this, $"It couldn't be opened: {e.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
            closeConfirmed = true;
            Close();
        }
    }

    private void Done_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (waitingToClose)
        {
            e.Cancel = true;
            return;
        }
        if (Editor.IsSaving)
        {
            e.Cancel = true;
            MessageBox.Show(this, "Wait for the save to finish, then close it.", Title);
            return;
        }
        if (!closeConfirmed && Editor.IsDirty && MessageBox.Show(this, "Discard material edits that haven't been saved?", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        closeConfirmed = true;
        if (Editor.IsBuilding)
        {
            //closes once it's stopped
            e.Cancel = true;
            waitingToClose = true;
            _ = CloseWhenStopped();
            return;
        }
        base.OnClosing(e);
        if (e.Cancel) closeConfirmed = false;

        async Task CloseWhenStopped()
        {
            try
            {
                await Editor.StopAsync();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                //(stopped either way: what it was building is dropped)
                System.Diagnostics.Debug.WriteLine($"The material editor's build failed as it stopped: {error}");
            }
            finally
            {
                waitingToClose = false;
            }
            Close();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        Editor.Dispose();
        base.OnClosed(e);
    }
}
