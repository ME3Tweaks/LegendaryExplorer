using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using LegendaryExplorer.Misc;
using LegendaryExplorer.SharedUI;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.SharedUI.Interfaces;
using LegendaryExplorer.UserControls.SharedToolControls;
using LegendaryExplorerCore.Misc;
using LegendaryExplorerCore.Packages;
using Microsoft.Win32;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// Lists the materials in an LE3 package, and edits the one selected, or a new one, in a <see cref="MaterialGraphEditor"/>
/// </summary>
public partial class MaterialEditorWindow : WPFBase, IRecents
{
    public ObservableCollectionExtended<ExportEntry> Materials { get; } = [];
    public ICommand OpenFileCommand { get; }
    public ICommand SaveFileCommand { get; }
    public ICommand SaveAsCommand { get; }
    public ICommand NewMaterialCommand { get; }
    public ICommand NewDecalMaterialCommand { get; }
    public ICommand OpenInPackageEditorCommand { get; }
    public string Toolname => "MaterialEditor";

    private ExportEntry materialQueuedForOpening;
    //selecting the edited material in the list, which doesn't open it
    private bool syncingSelection;
    //the user agreed to drop the graph's edits, for this close
    private bool closeConfirmed;
    private bool waitingToClose;

    // Has the Level Editor's dark styling (LevelEditorStyles.xaml), which the app theme would override.
    public MaterialEditorWindow() : base("Material Editor", true, followAppTheme: false)
    {
        OpenFileCommand = new GenericCommand(OpenFile);
        SaveFileCommand = new GenericCommand(SaveFile, () => Pcc != null);
        SaveAsCommand = new GenericCommand(SaveFileAs, () => Pcc != null);
        NewMaterialCommand = new GenericCommand(() => _ = OpenMaterialAsync(null, "Material"));
        NewDecalMaterialCommand = new GenericCommand(() => _ = OpenMaterialAsync(null, "DecalMaterial"));
        OpenInPackageEditorCommand = new GenericCommand(OpenInPackageEditor);
        InitializeComponent();
        LegendaryExplorer.Tools.LevelEditor.EditorTitleBar.Apply(this);
        CollectionViewSource.GetDefaultView(Materials).Filter = item => item is ExportEntry export &&
            export.ObjectName.Instanced.Contains(Search.Text.Trim(), StringComparison.OrdinalIgnoreCase);
        Editor.MaterialChanged += (_, _) => RefreshMaterials();
        RecentsController.InitRecentControl(Toolname, Recents_MenuItem, LoadFile);
    }

    /// <summary>Opens <paramref name="material"/>, in its package</summary>
    public MaterialEditorWindow(ExportEntry material) : this()
    {
        materialQueuedForOpening = material;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (materialQueuedForOpening is not { } material) return;
        materialQueuedForOpening = null;
        _ = LoadAsync(() => RegisterPackage(material.FileRef), material);
    }

    /// <summary>Opens <paramref name="material"/>, one of this window's package's</summary>
    public void OpenMaterial(ExportEntry material)
    {
        if (material.FileRef == Pcc) _ = OpenMaterialAsync(material, material.ClassName);
    }

    public void LoadFile(string filePath) => _ = LoadAsync(() => LoadMEPackage(filePath));

    private async Task LoadAsync(Action load, ExportEntry open = null)
    {
        if (!ConfirmDiscard()) return;
        await Editor.CloseAsync();
        try
        {
            load();
        }
        catch (Exception e)
        {
            MessageBox.Show(this, $"Unable to open the package:\n{e.Message}", "Material Editor", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        finally
        {
            Materials.Clear();
            Title = "Material Editor";
        }

        if (Pcc is not { Game: MEGame.LE3, Platform: MEPackage.GamePlatform.PC })
        {
            UnLoadMEPackage();
            MessageBox.Show(this, "Material Editor edits LE3 PC packages.", "Material Editor", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Title = $"Material Editor - {Pcc.FilePath}";
        if (Pcc.FilePath != null)
        {
            RecentsController.AddRecent(Pcc.FilePath, false, Pcc.Game);
            RecentsController.SaveRecentList(true);
        }
        RefreshMaterials();
        if (open != null) await OpenMaterialAsync(open, open.ClassName);
    }

    private bool ConfirmDiscard() => !Editor.IsDirty || MessageBox.Show(this, "Discard material edits that have not been applied?", "Material Editor",
        MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    /// <param name="source">null for a new material, of <paramref name="className"/></param>
    private async Task OpenMaterialAsync(ExportEntry source, string className)
    {
        if (Pcc != null && ConfirmDiscard())
        {
            try
            {
                if (!await Editor.OpenAsync(Pcc, source, className)) return;
            }
            catch (Exception e)
            {
                MessageBox.Show(this, e.Message, "Material Editor", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        SelectEditedMaterial();
    }

    private async void MaterialList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncingSelection || MaterialList.SelectedItem is not ExportEntry selected || (selected == Editor.Material && !Editor.IsOpening)) return;
        await OpenMaterialAsync(selected, selected.ClassName);
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        syncingSelection = true;
        CollectionViewSource.GetDefaultView(Materials).Refresh();
        syncingSelection = false;
        SelectEditedMaterial();
    }

    private void RefreshMaterials()
    {
        var materials = Pcc?.Exports.Where(MaterialGraphDocument.Supports).ToList() ?? [];
        if (!materials.SequenceEqual(Materials))
        {
            syncingSelection = true;
            Materials.ReplaceAll(materials);
            syncingSelection = false;
        }
        SelectEditedMaterial();
    }

    private void SelectEditedMaterial()
    {
        syncingSelection = true;
        MaterialList.SelectedItem = Editor.Material;
        syncingSelection = false;
        if (MaterialList.SelectedItem != null) MaterialList.ScrollIntoView(MaterialList.SelectedItem);
    }

    public override void HandleUpdate(List<PackageUpdate> updates)
    {
        bool exports = updates.Any(update => update.Change.HasFlag(PackageChange.Export));
        // (imports too: a reference can be to one)
        if (!exports && !updates.Any(update => update.Change.HasFlag(PackageChange.Import))) return;
        if (exports) RefreshMaterials();
        //removed from the package, or no longer a material, by another tool
        if (Editor.Material is { } edited && !Materials.Contains(edited)) _ = Editor.CloseAsync();
        else Editor.PackageChanged(updates);
    }

    private void OpenFile()
    {
        var dialog = AppDirectories.GetOpenPackageDialog();
        if (dialog.ShowDialog(this) == true) LoadFile(dialog.FileName);
    }

    private async void SaveFile()
    {
        if (Pcc != null) await Pcc.SaveAsync();
    }

    private async void SaveFileAs()
    {
        if (Pcc == null) return;
        string extension = Path.GetExtension(Pcc.FilePath);
        var dialog = new SaveFileDialog { Filter = $"*{extension}|*{extension}" };
        if (dialog.ShowDialog(this) == true) await Pcc.SaveAsync(dialog.FileName);
    }

    private void OpenInPackageEditor()
    {
        if (Editor.Material is not { } material) return;
        var packageEditor = new PackageEditor.PackageEditorWindow();
        packageEditor.Show();
        packageEditor.LoadFile(material.FileRef.FilePath, material.UIndex);
        packageEditor.Activate();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (DroppedPackage(e) == null)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (DroppedPackage(e) is { } file) LoadFile(file);
    }

    private static string DroppedPackage(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files &&
        Path.GetExtension(files[0]).ToLowerInvariant() is ".pcc" or ".upk" ? files[0] : null;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (waitingToClose)
        {
            e.Cancel = true;
            return;
        }
        if (!closeConfirmed && !ConfirmDiscard())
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

        //asks about the package's unsaved changes
        base.OnClosing(e);
        if (e.Cancel)
        {
            closeConfirmed = false;
            return;
        }
        Editor.Dispose();
        RecentsController.Dispose();
        UnLoadMEPackage();
        Materials.Clear();

        async Task CloseWhenStopped()
        {
            await Editor.StopAsync();
            waitingToClose = false;
            Close();
        }
    }

    public void PropogateRecentsChange(string propogationSource, IEnumerable<RecentsControl.RecentItem> newRecents)
    {
        RecentsController.PropogateRecentsChange(false, newRecents);
    }
}
