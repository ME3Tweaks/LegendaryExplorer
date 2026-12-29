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
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Microsoft.Win32;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// Lists the materials in an LE1, LE2, LE3 or LMP package, and edits the one selected, or a new one, in a <see cref="MaterialGraphEditor"/>
/// </summary>
public partial class MaterialEditorWindow : WPFBase, IRecents
{
    public ObservableCollectionExtended<ExportEntry> Materials { get; } = [];
    public ICommand OpenFileCommand { get; }
    public ICommand SaveFileCommand { get; }
    public ICommand SaveAsCommand { get; }
    public ICommand NewMaterialCommand { get; }
    public ICommand NewDecalMaterialCommand { get; }
    // Each acts on its parameter, one of Materials (the list's context menu's), or on the edited material if that's null (the Material menu's)
    public ICommand OpenInPackageEditorCommand { get; }
    public ICommand CloneCommand { get; }
    public ICommand MakeConstantInstanceCommand { get; }
    public ICommand MakeTimeVaryingInstanceCommand { get; }
    /// <summary>Makes a constant instance time-varying, or a time-varying one constant</summary>
    public ICommand ConvertInstanceCommand { get; }
    /// <summary>The Tag of the list's context menu's item that runs <see cref="CloneCommand"/></summary>
    public static readonly object CloneMenuItemMarker = new();
    /// <summary>The Tag of the list's context menu's item that runs <see cref="ConvertInstanceCommand"/>, which its class says the text of</summary>
    public static readonly object ConvertMenuItemMarker = new();
    public string Toolname => "MaterialEditor";

    private ExportEntry materialQueuedForOpening;
    private readonly Stack<(ExportEntry Instance, string Filter)> instanceHistory = [];
    //selecting the edited material in the list, which doesn't open it
    private bool syncingSelection;
    //the user agreed to drop the graph's edits, for this close
    private bool closeConfirmed;
    private bool waitingToClose;
    //bumped whenever the package notifies of changes (HandleUpdate)
    private int packageVersion;

    // Has the Level Editor's dark styling (LevelEditorStyles.xaml), which the app theme would override.
    public MaterialEditorWindow() : base("Material Editor", true, followAppTheme: false)
    {
        OpenFileCommand = new GenericCommand(OpenFile);
        SaveFileCommand = new GenericCommand(SaveFile, () => Pcc != null);
        SaveAsCommand = new GenericCommand(SaveFileAs, () => Pcc != null);
        NewMaterialCommand = new GenericCommand(() => _ = OpenMaterialAsync(null, "Material"));
        NewDecalMaterialCommand = new GenericCommand(() => _ = OpenMaterialAsync(null, "DecalMaterial"));
        OpenInPackageEditorCommand = new RelayCommand(entry => OpenInPackageEditor(entry as ExportEntry ?? Editor.Material));
        CloneCommand = new RelayCommand(entry => _ = CloneAsync(entry as ExportEntry ?? Editor.Material));
        MakeConstantInstanceCommand = new RelayCommand(entry =>
            _ = MakeInstanceAsync(entry as ExportEntry ?? Editor.Material, "MaterialInstanceConstant", "Create Constant Instance"));
        MakeTimeVaryingInstanceCommand = new RelayCommand(entry =>
            _ = MakeInstanceAsync(entry as ExportEntry ?? Editor.Material, "MaterialInstanceTimeVarying", "Create Time Varying Instance"));
        ConvertInstanceCommand = new RelayCommand(entry => _ = ConvertInstanceAsync(entry as ExportEntry ?? Editor.Material));
        InitializeComponent();
        LegendaryExplorer.Tools.LevelEditor.EditorTitleBar.Apply(this);
        CollectionViewSource.GetDefaultView(Materials).Filter = item => item is ExportEntry export &&
            export.ObjectName.Instanced.Contains(Search.Text.Trim(), StringComparison.OrdinalIgnoreCase);
        Editor.MaterialChanged += (_, _) => RefreshMaterials();
        Editor.NavigateToMaterial = target =>
        {
            if (target.FileRef == Pcc) _ = OpenMaterialAsync(target, target.ClassName, Navigation.Ancestor);
            else Open(target);
        };
        RecentsController.InitRecentControl(Toolname, Recents_MenuItem, LoadFile);
    }

    /// <summary>Opens <paramref name="material"/>, in its package</summary>
    public MaterialEditorWindow(ExportEntry material) : this(material.FileRef)
    {
        materialQueuedForOpening = material;
    }

    /// <summary>Opens <paramref name="package"/>, which another tool has open</summary>
    public MaterialEditorWindow(IMEPackage package) : this()
    {
        QueuePackageForLoad(package);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (!HasQueuedPackage) return;
        ExportEntry material = materialQueuedForOpening;
        materialQueuedForOpening = null;
        _ = LoadQueuedPackageAsync(package => LoadAsync(() => RegisterPackage(package), material));
    }

    /// <summary>Opens <paramref name="material"/> in the window that has its package open, or in a new one</summary>
    /// <returns>The window it's opened in</returns>
    public static MaterialEditorWindow Open(ExportEntry material)
    {
        if (material.FileRef.Users.OfType<MaterialEditorWindow>().FirstOrDefault() is { } window)
        {
            window.RestoreAndBringToFront();
            window.OpenMaterial(material);
            return window;
        }
        window = new MaterialEditorWindow(material);
        window.Show();
        return window;
    }

    /// <summary>Brings forward the window that has <paramref name="package"/> open, or opens it in a new one</summary>
    /// <returns>The window it's open in</returns>
    public static MaterialEditorWindow Open(IMEPackage package)
    {
        if (package.Users.OfType<MaterialEditorWindow>().FirstOrDefault() is { } window)
        {
            window.RestoreAndBringToFront();
            return window;
        }
        window = new MaterialEditorWindow(package);
        window.Show();
        return window;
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
        instanceHistory.Clear();
        RefreshInstanceHistory();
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

        if (Pcc is not { Platform: MEPackage.GamePlatform.PC } || !MaterialGraphDocument.IsSupportedGame(Pcc.Game))
        {
            UnLoadMEPackage();
            MessageBox.Show(this, "Material Editor edits LE1, LE2, LE3 and LMP PC packages.", "Material Editor", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Title = $"Material Editor - {Pcc.FilePath}";
        if (File.Exists(Pcc.FilePath))
        {
            RecentsController.AddRecent(Pcc.FilePath, false, Pcc.Game);
            RecentsController.SaveRecentList(true);
        }
        RefreshMaterials();
        if (open != null) await OpenMaterialAsync(open, open.ClassName);
    }

    private bool ConfirmDiscard() => !Editor.IsDirty || MessageBox.Show(this, "Discard material edits that have not been applied?", "Material Editor",
        MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    private enum Navigation { Select, Ancestor, Back }

    private void BackToInstance_Click(object sender, RoutedEventArgs e)
    {
        if (instanceHistory.TryPeek(out var previous))
            _ = OpenMaterialAsync(previous.Instance, previous.Instance.ClassName, Navigation.Back);
    }

    private void RefreshInstanceHistory()
    {
        while (instanceHistory.TryPeek(out var top) && !Materials.Contains(top.Instance)) instanceHistory.Pop();
        BackToInstance.Visibility = instanceHistory.TryPeek(out var previous) ? Visibility.Visible : Visibility.Collapsed;
        BackToInstance.ToolTip = previous.Instance?.InstancedFullPath;
    }

    /// <param name="source">null for a new material, of <paramref name="className"/></param>
    /// <returns>Whether it opened</returns>
    private async Task<bool> OpenMaterialAsync(ExportEntry source, string className, Navigation navigation = Navigation.Select)
    {
        bool opened = false;
        if (Pcc != null && ConfirmDiscard())
        {
            try
            {
                var previous = Editor.Material;
                if (!await Editor.OpenAsync(Pcc, source, className)) return false;
                if (navigation == Navigation.Ancestor && previous != null) instanceHistory.Push((previous, Search.Text));
                else if (navigation == Navigation.Back && instanceHistory.TryPop(out var back)) Search.Text = back.Filter;
                else instanceHistory.Clear();
                if (source != null && !MaterialList.Items.Contains(source)) Search.Clear();
                RefreshInstanceHistory();
                opened = true;
            }
            catch (Exception e)
            {
                MessageBox.Show(this, e.Message, "Material Editor", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        SelectEditedMaterial();
        return opened;
    }

    /// <summary>
    /// Saves <paramref name="source"/>, as it is in the package, as a new material or instance where the user says, by opening it and saving it as a new
    /// one: a stock material's graph is only in the archive, so a copy of its export wouldn't have one
    /// </summary>
    private async Task CloneAsync(ExportEntry source)
    {
        if (source == null || source.FileRef != Pcc) return;
        // (its edits that haven't been applied aren't the package's, so they aren't cloned)
        if ((source != Editor.Material || Editor.IsDirty || Editor.IsOpening) && !await OpenMaterialAsync(source, source.ClassName)) return;
        await Editor.SaveAsNewAsync("Clone", "_Copy");
    }

    /// <summary>Makes an instance of <paramref name="parent"/>, of <paramref name="className"/>, where the user says, beside it by default, and opens it</summary>
    private async Task MakeInstanceAsync(ExportEntry parent, string className, string caption)
    {
        if (parent == null || parent.FileRef != Pcc) return;
        if (!MaterialInstanceParameters.CanCreateInstance(parent, out string reason))
        {
            MessageBox.Show(this, reason, caption, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var package = Pcc;
        string path = parent.Parent is ExportEntry { ClassName: "Package" } outer ? outer.InstancedFullPath :
            NewExportPath.IsLevel(package) ? NewExportPath.DefaultPackage : "";
        Action<string> check = typed => MaterialInstanceParameters.CheckNewPath(package, typed);
        string name = MaterialSaveAsDialog.FreeName($"{parent.ObjectName.Instanced}_Inst", path, check);
        if (MaterialSaveAsDialog.Ask(this, caption, name, path, check) is not { } typedPath || Pcc != package) return;
        ExportEntry instance;
        try
        {
            instance = MaterialInstanceParameters.Create(parent, className, typedPath);
        }
        catch (Exception e)
        {
            MessageBox.Show(this, $"The instance couldn't be made: {e.Message}", caption, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        await OpenMaterialAsync(instance, className);
    }

    /// <summary>
    /// Makes <paramref name="instance"/> time-varying if it's constant, or constant if it's time-varying, once the user agrees to what that loses: always
    /// for a time-varying one, whose curves and timing a constant one hasn't got. If it's being edited, its edits that haven't been applied are dropped (the
    /// user is asked), and it's opened again as converted
    /// </summary>
    private async Task ConvertInstanceAsync(ExportEntry instance)
    {
        if (instance == null || instance.FileRef != Pcc) return;
        var package = Pcc;
        int version = packageVersion;
        string newClass = MaterialInstanceParameters.ConvertedClass(instance);
        string caption = newClass == "MaterialInstanceTimeVarying" ? "Convert to Time Varying Instance" : "Convert to Constant Instance";
        MaterialInstanceParameters.PreparedConversion prepared;
        try
        {
            prepared = MaterialInstanceParameters.PrepareConversion(instance);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            MessageBox.Show(this, e.Message, caption, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        catch (Exception e)
        {
            MessageBox.Show(this, $"It couldn't be converted: {e.Message}", caption, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (MaterialInstanceParameters.IsTimeVarying(instance) || prepared.Losses.Count != 0)
        {
            string lost = prepared.Losses.Count == 0 ? "" : $"\n\nThis loses:\n{string.Join("\n", prepared.Losses.Select(loss => "• " + loss))}";
            string timing = MaterialInstanceParameters.IsTimeVarying(instance)
                ? "\n\nInitial values of parameters are kept, but not their curves." : "";
            if (MessageBox.Show(this, $"Convert {instance.ObjectName.Instanced} to a {newClass}?{timing}{lost}", caption,
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            if (Pcc != package || instance.FileRef != Pcc) return;
        }

        bool edited = instance == Editor.Material || instance == Editor.OpeningMaterial;
        if (edited)
        {
            if (!ConfirmDiscard() || Pcc != package || instance.FileRef != Pcc) return;
            //(its document is of its class)
            if (!await Editor.CloseAsync() || Pcc != package || instance.FileRef != Pcc) return;
        }
        try
        {
            // Re-prepare if the package changed while a dialog or close was open (skip if it was already converted externally)
            if (packageVersion != version)
            {
                if (MaterialInstanceParameters.ConvertedClass(instance) == newClass) MaterialInstanceParameters.Convert(instance);
            }
            else MaterialInstanceParameters.Convert(prepared);
        }
        catch (Exception e)
        {
            MessageBox.Show(this, $"It couldn't be converted: {e.Message}", caption, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        if (Pcc != package) return;
        //(the same export, so the list shows its new class once it's drawn again)
        RefreshList();
        if (edited && MaterialGraphDocument.Supports(instance)) await OpenMaterialAsync(instance, instance.ClassName);
    }

    private async void MaterialList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncingSelection || MaterialList.SelectedItem is not ExportEntry selected || (selected == Editor.Material && !Editor.IsOpening)) return;
        await OpenMaterialAsync(selected, selected.ClassName);
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e) => RefreshList();

    //filters and draws the list's materials again
    private void RefreshList()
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
        packageVersion++;
        bool exports = updates.Any(update => update.Change.HasFlag(PackageChange.Export));
        // (imports too: a reference can be to one)
        if (!exports && !updates.Any(update => update.Change.HasFlag(PackageChange.Import))) return;
        if (exports)
        {
            RefreshMaterials();
            RefreshInstanceHistory();
        }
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

    // Right-clicking a material opens its context menu without selecting it, which would open it in the editor
    private void MaterialItem_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    // A material's class says which conversion its menu has, if any: set as it opens, as a converted instance is the same export, whose class change nothing
    // is told of
    private void MaterialItem_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: ExportEntry material, ContextMenu: { } menu }) return;
        // (by its marker: its bindings, to the item it opens on, are resolved only once it's open)
        menu.Items.OfType<MenuItem>().Single(item => item.Tag == CloneMenuItemMarker).IsEnabled =
            material != Editor.Material || Editor.CanSaveCopy;
        ShowConversion(menu.Items.OfType<MenuItem>().Single(item => item.Tag == ConvertMenuItemMarker), material);
    }

    // What's for the edited material is enabled while one's open (a new one isn't until it's saved): the editor doesn't say when it changes, so it's set as
    // the menu opens, as its conversion is
    private void MaterialMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        //(not a submenu's)
        if (e.OriginalSource != sender) return;
        var edited = Editor.Material;
        OpenInPackageEditorMenuItem.IsEnabled = edited != null;
        CloneMenuItem.IsEnabled = edited != null && Editor.CanSaveCopy;
        CreateConstantInstanceMenuItem.IsEnabled = edited != null;
        CreateTimeVaryingInstanceMenuItem.IsEnabled = edited != null;
        ShowConversion(ConvertInstanceMenuItem, edited);
    }

    //shows convert, a menu's item that runs ConvertInstanceCommand, for material's class: only an instance has one (null for none)
    private static void ShowConversion(MenuItem convert, ExportEntry material)
    {
        bool instance = material?.IsA("MaterialInstance") == true;
        convert.Visibility = instance ? Visibility.Visible : Visibility.Collapsed;
        convert.Header = !instance ? null : MaterialInstanceParameters.IsTimeVarying(material) ? "Convert to Constant Instance…" : "Convert to Time Varying Instance";
        convert.ToolTip = !instance ? null : MaterialInstanceParameters.IsTimeVarying(material)
            ? "Makes it a MaterialInstanceConstant, which keeps its parameters' values but not their curves or timing"
            : "Makes it a MaterialInstanceTimeVarying, with its parameters' values";
    }

    private static void OpenInPackageEditor(ExportEntry material)
    {
        if (material == null) return;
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
