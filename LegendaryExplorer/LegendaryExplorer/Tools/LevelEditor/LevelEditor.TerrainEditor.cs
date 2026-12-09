using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LegendaryExplorer.SharedUI;
using LegendaryExplorer.Tools.MaterialEditor;
using LegendaryExplorerCore.Packages;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// The Terrain editor (<see cref="TerrainEditorWindow"/>): a window of its own, on the editor, that edits the selected terrain. Choosing a terrain there
/// selects it in the level, and selecting one in the level chooses it there. It's kept while the editor is open, hidden when it's closed, so it opens
/// where it was
/// </summary>
public partial class LevelEditor
{
    private TerrainEditorWindow terrainWindow;

    private ICommand openTerrainEditorCommand;
    public ICommand OpenTerrainEditorCommand => openTerrainEditorCommand ??= new GenericCommand(() =>
    {
        terrainWindow ??= new TerrainEditorWindow(this);
        RefreshTerrainChoices();
        terrainWindow.Show();
        terrainWindow.Activate();
    });

    private ICommand openTerrainEditorForCommand;
    /// <summary>The actor menu's Open Terrain Editor: selects the terrain it's of (if it isn't the selected one), and opens the Terrain editor on it</summary>
    public ICommand OpenTerrainEditorForCommand => openTerrainEditorForCommand ??= new RelayCommand(parameter =>
    {
        if (parameter is TerrainProxy terrain) SelectedTerrainActor = terrain;
        OpenTerrainEditorCommand.Execute(null);
    });

    /// <summary>The terrains of the open files that are kept by a commit, for the Terrain editor to choose from</summary>
    public IReadOnlyList<TerrainProxy> TerrainChoices =>
        [.. OpenFiles.SelectMany(f => f.Actors.OfType<TerrainProxy>()).Where(t => !t.IsDisposed && t.PendingDeletion is null)];

    internal void RefreshTerrainChoices() => OnPropertyChanged(nameof(TerrainChoices));

    /// <summary>The selected terrain, which the Terrain editor edits; choosing one there selects it</summary>
    public TerrainProxy SelectedTerrainActor
    {
        get => selectedActor as TerrainProxy;
        set
        {
            if (value is not null && value != selectedActor && !value.IsDisposed) SelectAndRevealActor(value, focus: false);
        }
    }

    /// <summary>Stops the sculpting or painting tool in use, if one is: returns whether one was</summary>
    internal bool StopTerrainTool()
    {
        if (sculpting is null) return false;
        EndSculpting();
        return true;
    }

    /// <summary>The Terrain editor's tab changed, or it was shown or hidden (no tab open): a tool not of the tab open stops</summary>
    internal void OnTerrainEditorTabChanged(bool paintTab, bool sculptTab)
    {
        if (sculpting is not null && !(sculpting == PaintOption ? paintTab : sculptTab)) EndSculpting();
    }


    //the Paint tab's layer setup choice for the selected layer: one of the file's, or a new one
    internal void TerrainLayerSetup_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { SelectedItem: TerrainLayerSetupChoice choice } box || selectedActor is not TerrainProxy { Shading: { } shading } terrain
            || shading.SelectedLayerItem is not { } layer || layer.Setup == choice.Setup) return;
        var owner = Window.GetWindow(box) ?? this;
        string refusal = TerrainLayerEditRefusal(terrain);
        if (refusal is null)
        {
            try
            {
                if ((choice.IsNew ? AskNewLayerSetup(owner, terrain, shading) : choice.Setup) is { } setup)
                {
                    UndoHistory.Push(terrain.ChangeLayerSetup(layer.Index, setup));
                    return;
                }
                // (no new one: back to the setup it has)
                shading.RefreshLayers();
                return;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                refusal = $"{terrain.DisplayText}'s layers couldn't be edited: {error.Message}";
            }
        }
        MessageBox.Show(owner, refusal, "Terrain layer setup");
        // (back to the setup it has)
        shading.RefreshLayers();
    }

    /// <summary>Why <paramref name="terrain"/>'s layers can't be edited now, or null</summary>
    internal string TerrainLayerEditRefusal(TerrainProxy terrain) => SceneMutationRefusal
        ?? (terrain.OwningFile is not { IsReadOnly: false } ? $"{terrain.DisplayText} is in a read-only file, so its layers can't be edited." : null)
        ?? terrain.LayerEditRefusal;

    /// <summary>
    /// For a layer of <paramref name="terrain"/> to have: asks for a new layer setup's name and package (the material editor's dialog), and makes it
    /// (<see cref="TerrainProxy.CreateLayerSetup"/>), which the terrain's file has once it's committed. Null if that's cancelled
    /// </summary>
    private static ExportEntry AskNewLayerSetup(Window owner, TerrainProxy terrain, EditableTerrain shading)
    {
        const string caption = "New layer setup";
        string path = shading.NewLayerSetupPackage;
        Action<string> check = terrain.CheckNewAssetPath;
        return MaterialSaveAsDialog.Ask(owner, caption, MaterialSaveAsDialog.FreeName("Setup_New", path, check), path, check) is { } typed
            ? terrain.CreateLayerSetup(typed)
            : null;
    }

    //the Paint tab's filtered material buttons (by Tag)
    internal void TerrainFilteredMaterialEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string edit } button || SelectedTerrain is not { } shading) return;
        string refusal = SceneMutationRefusal ?? edit switch
        {
            "Add" => shading.AddFilteredMaterial(),
            "Up" => shading.MoveFilteredMaterial(-1),
            "Down" => shading.MoveFilteredMaterial(1),
            "Remove" => shading.RemoveFilteredMaterial(),
            _ => throw new ArgumentException($"{edit} isn't a filtered material edit.", nameof(sender))
        };
        if (refusal is not null) MessageBox.Show(Window.GetWindow(button) ?? this, refusal, "Filtered materials");
    }

    /// <summary>
    /// The Paint tab's New terrain material: asks for its name and package (the material editor's dialog), and has the selected filtered material draw
    /// it. It's made in the terrain's file when that's committed
    /// </summary>
    internal void NewTerrainMaterial_Click(object sender, RoutedEventArgs e)
    {
        const string caption = "New terrain material";
        if (sender is not FrameworkElement element || selectedActor is not TerrainProxy { Shading: { } shading } terrain) return;
        var owner = Window.GetWindow(element) ?? this;
        if ((SceneMutationRefusal ?? shading.SetupRefusal
                ?? (shading.SelectedFilteredMaterial is null ? "Select a filtered material to make a terrain material for." : null)) is { } refusal)
        {
            MessageBox.Show(owner, refusal, caption);
            return;
        }
        string path = shading.NewTerrainMaterialPackage;
        Action<string> check = terrain.CheckNewAssetPath;
        if (MaterialSaveAsDialog.Ask(owner, caption, MaterialSaveAsDialog.FreeName("TM_New", path, check), path, check) is not { } typed) return;
        try
        {
            if (shading.NewTerrainMaterial(typed) is { } problem) MessageBox.Show(owner, problem, caption);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            MessageBox.Show(owner, $"It couldn't be made: {error.Message}", caption);
        }
    }
}
