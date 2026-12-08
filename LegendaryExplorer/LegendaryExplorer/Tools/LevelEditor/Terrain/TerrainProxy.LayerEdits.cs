using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using System;
using System.Collections.Generic;
using System.Linq;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// Adding, removing, reordering and hiding a terrain's Layers. Each changes which materials it weights, and how (ATerrain::CacheWeightMaps), so its weights
/// are made here from then on, and its sections' masks with them: the editor compiles the resources of those it has none for, as a commit does, which
/// writes its weight maps (more of them, or fewer, for four materials each) and drops the resources no section uses
/// </summary>
public sealed partial class TerrainProxy
{
    /// <summary>The TerrainLayerSetups a layer can be added with: those of its file, its own and those it imports, and the new ones its Layers have</summary>
    internal IReadOnlyList<IEntry> LayerSetups =>
    [
        .. Pcc.Exports.Where(e => e.ClassName == "TerrainLayerSetup" && !e.IsDefaultObject && !e.IsArchetype),
        .. Pcc.Imports.Where(i => i.ClassName == "TerrainLayerSetup"),
        .. NewLayerSetups
    ];

    /// <summary>Whether layer <paramref name="layer"/> (an index into its Layers) is hidden</summary>
    internal bool IsLayerHidden(int layer) => Properties.GetProp<ArrayProperty<StructProperty>>("Layers")?.ElementAtOrDefault(layer)?.GetProp<BoolProperty>("Hidden")?.Value == true;

    /// <summary>Why its layers can't be edited, or null</summary>
    public string LayerEditRefusal => WeightEditRefusal("edited");

    /// <summary>
    /// Adds a layer with <paramref name="setup"/> (one of <see cref="LayerSetups"/>, or a new one: <see cref="CreateLayerSetup"/>) on top of the others,
    /// without an alpha map: nothing of it shows until it's painted
    /// </summary>
    public TerrainLayersAction AddLayer(IEntry setup) => EditLayers(layers =>
    {
        // (a TerrainLayer as UE3 makes one, named after its setup)
        var layer = new StructProperty("TerrainLayer", GlobalUnrealObjectInfo.getDefaultStructValue(Export.Game, "TerrainLayer", true, Pcc), isImmutable: false);
        layer.Properties.AddOrReplaceProp(new StrProperty(setup.ObjectName.Instanced, "Name"));
        layer.Properties.AddOrReplaceProp(new ObjectProperty(LayerSetupReference(setup), "Setup"));
        layer.Properties.AddOrReplaceProp(new IntProperty(-1, "AlphaMapIndex"));
        layers.Add(layer);
    }, "Add terrain layer");

    /// <summary>Removes layer <paramref name="layer"/> (an index into its Layers). Its alpha map stays, unused</summary>
    public TerrainLayersAction RemoveLayer(int layer) => EditLayers(layers => layers.RemoveAt(layer), "Remove terrain layer");

    /// <summary>Moves layer <paramref name="layer"/> to <paramref name="to"/>: a layer above another takes its weight first</summary>
    public TerrainLayersAction MoveLayer(int layer, int to) => EditLayers(layers =>
    {
        var moved = layers[layer];
        layers.RemoveAt(layer);
        layers.Insert(to, moved);
    }, "Reorder terrain layers");

    /// <summary>
    /// Gives layer <paramref name="layer"/> (an index into its Layers) <paramref name="setup"/> (one of <see cref="LayerSetups"/>, or a new one:
    /// <see cref="CreateLayerSetup"/>), which it then weights with
    /// </summary>
    public TerrainLayersAction ChangeLayerSetup(int layer, IEntry setup) =>
        EditLayers(layers => layers[layer].Properties.AddOrReplaceProp(new ObjectProperty(LayerSetupReference(setup), "Setup")), "Change terrain layer setup");

    /// <summary>Hides layer <paramref name="layer"/>, which then weights nothing (and takes nothing from those below it), or shows it again</summary>
    public TerrainLayersAction SetLayerHidden(int layer, bool hidden) =>
        EditLayers(layers => layers[layer].Properties.AddOrReplaceProp(new BoolProperty(hidden, "Hidden")), hidden ? "Hide terrain layer" : "Show terrain layer");

    private TerrainLayersAction EditLayers(Action<ArrayProperty<StructProperty>> edit, string description)
    {
        if (LayerEditRefusal is { } refusal) throw new InvalidOperationException(refusal);
        var before = Properties.GetProp<ArrayProperty<StructProperty>>("Layers");
        var after = (ArrayProperty<StructProperty>)before?.DeepClone() ?? new ArrayProperty<StructProperty>("Layers");
        edit(after);
        ApplyLayers(after);
        return new TerrainLayersAction(this, before, after, description);
    }

    /// <summary>Gives it other Layers (an edit's, or an undo step's), and draws it with them, its weights made here</summary>
    internal void ApplyLayers(ArrayProperty<StructProperty> layers)
    {
        if (HeightField is null) throw new InvalidOperationException($"{Export.InstancedFullPath} couldn't be read ({LoadError}), so its layers can't be edited.");
        TakeCommittedAlpha();
        if (layers is null) Properties.RemoveNamedProperty("Layers");
        else Properties.AddOrReplaceProp(layers);
        ReweighLayers();
    }

    /// <summary>
    /// Reads it again with its Layers and their setups as they are now, keeping what's been sculpted and painted, and draws it with its weights made here
    /// (after its Layers or a setup they use were edited)
    /// </summary>
    internal void ReweighLayers()
    {
        if (HeightField is null) throw new InvalidOperationException($"{Export.InstancedFullPath} couldn't be read ({LoadError}), so its weights can't be made again.");
        Components.DisposeAndClear();
        ClearMaterials();
        Load(Editor.RenderContext, HeightField, makeWeights: true);
        if (Shading is { HasChanges: false } && Layers is not null) Shading.MarkClean(ReadShading(Editor.PackageCache));
        Shading?.RefreshLayers();
        NotifyCoverageChanged();
        UpdateWeightsDirty();
        UpdateDirty();
        Editor?.OnTerrainWeightsEdited(this);
    }
}

/// <summary>An edit of a terrain's Layers, undone and redone on its view</summary>
public sealed class TerrainLayersAction(TerrainProxy terrain, ArrayProperty<StructProperty> before, ArrayProperty<StructProperty> after, string description) : IUndoAction
{
    private readonly ActorRef actor = new(terrain);

    public string Description { get; } = description;
    public IEnumerable<AssetReference> Assets => [];

    public void Undo() => ((TerrainProxy)actor.View).ApplyLayers(before);
    public void Redo() => ((TerrainProxy)actor.View).ApplyLayers(after);
    public bool IsOrphaned => actor.IsOrphaned;
    public IReadOnlyCollection<ActorId> Subjects => [actor.Id];
}
