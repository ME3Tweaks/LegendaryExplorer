using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using LegendaryExplorer.Tools.PackageEditor;
using LegendaryExplorer.UserControls.ExportLoaderControls;
using LegendaryExplorerCore.Packages;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// Package Editor's Material Editor tab: a <see cref="MaterialGraphEditor"/> on the selected material, opened once the tab is shown (IsVisible). Package Editor asks
/// it before selecting another entry, closing or loading another file (<see cref="ConfirmLeave"/>)
/// </summary>
public sealed class MaterialGraphExportLoader : ExportLoaderControl
{
    //made the first time a material is opened: it has a preview scene, and warms the expression archive
    private MaterialGraphEditor editor;
    private bool disposed;

    public MaterialGraphExportLoader() : base("MaterialGraphEditor")
    {
        // (not Loaded: an unselected tab's content is loaded too)
        IsVisibleChanged += (_, e) =>
        {
            if ((bool)e.NewValue) OpenSelected();
        };
    }

    public override bool CanParse(ExportEntry exportEntry) => MaterialGraphDocument.Supports(exportEntry);

    public override void LoadExport(ExportEntry exportEntry)
    {
        CurrentLoadedExport = exportEntry;
        if (IsVisible) OpenSelected();
    }

    public override void UnloadExport()
    {
        CurrentLoadedExport = null;
        if (editor != null && (editor.Material != null || editor.IsOpening)) _ = editor.CloseAsync();
    }

    /// <summary>Takes in changes made to the package (<see cref="MaterialGraphEditor.PackageChanged"/>)</summary>
    public void PackageChanged(IEnumerable<PackageUpdate> updates)
    {
        //(one that's been removed is unloaded, as the selection's previewed again)
        if (EditedMaterial is { } material && IsInPackage(material)) editor.PackageChanged(updates);
    }

    /// <summary>The material being edited, if one is</summary>
    internal ExportEntry EditedMaterial => editor?.Material;

    /// <summary>
    /// Whether the material being edited can be left for <paramref name="next"/>, which is selected next (null for nothing: the window closes, or loads
    /// another file). Leaving it drops its edits that haven't been applied, so the user is asked first, and once they agree it's closed; a save that's
    /// running is waited for. Staying on it, or leaving one that's been removed from its package, drops nothing
    /// </summary>
    internal bool ConfirmLeave(IEntry next)
    {
        if (EditedMaterial is not { } material || material == discarded || next == material || !IsInPackage(material)) return true;
        var owner = Window.GetWindow(this);
        if (editor.IsSaving)
        {
            MessageBox.Show(owner, $"Wait for {material.ObjectName.Instanced} to finish saving.", "Material Editor", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        if (!editor.IsDirty) return true;
        if (MessageBox.Show(owner, $"Discard the edits to {material.ObjectName.Instanced} that haven't been applied?", "Material Editor",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return false;
        // (what it's left for may not unload it, as loading another file doesn't)
        _ = CloseDiscardedAsync(material);
        return true;
    }

    //the material whose edits the user agreed to discard, while it closes: a close waits for a build to stop
    private ExportEntry discarded;

    private async Task CloseDiscardedAsync(ExportEntry material)
    {
        discarded = material;
        try
        {
            await editor.CloseAsync();
        }
        finally
        {
            if (discarded == material) discarded = null;
        }
        // (selected again meanwhile, it wasn't opened again: it was still open)
        if (IsVisible) OpenSelected();
    }

    private static bool IsInPackage(ExportEntry material) => material.FileRef.TryGetUExport(material.UIndex, out var current) && current == material;

    //opens the selected material, unless it's the one open or opening: a refresh of it, as when it's saved, keeps its edits
    private async void OpenSelected()
    {
        var export = CurrentLoadedExport;
        if (disposed || export == null || export == editor?.OpeningMaterial || export == editor?.Material && !editor.IsOpening) return;
        if (editor == null)
        {
            editor = new MaterialGraphEditor();
            editor.NavigateToMaterial = target =>
            {
                if (Window.GetWindow(this) is PackageEditorWindow owner) owner.GoToExport(target, PackageEditorWindow.EditorTab.MaterialEditor);
            };
            editor.Applied += Editor_Applied;
            Content = editor;
        }
        try
        {
            await editor.OpenAsync(export.FileRef, export);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (CurrentLoadedExport == export) await editor.CloseAsync($"{export.ObjectName.Instanced} couldn't be opened: {e.Message}");
        }
    }

    //a new material or instance it saved is selected, which it's now editing
    private void Editor_Applied(object sender, MaterialApplied e)
    {
        if (e.Written != e.Source && Window.GetWindow(this) is PackageEditorWindow packageEditor) packageEditor.GoToNumber(e.Written.UIndex);
    }

    public override void PopOut()
    {
        if (CurrentLoadedExport != null) MaterialEditorWindow.Open(CurrentLoadedExport);
    }

    public override void Dispose()
    {
        disposed = true;
        editor?.Dispose();
    }
}
