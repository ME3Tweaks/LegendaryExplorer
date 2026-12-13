using LegendaryExplorer.Lightmaps.Game;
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
    }, $"Add layer {setup.ObjectName.Instanced}");

    /// <summary>Removes layer <paramref name="layer"/> (an index into its Layers). Its alpha map stays, unused, and if it was the normal map's layer, none is</summary>
    public TerrainLayersAction RemoveLayer(int layer) => EditLayers(layers => layers.RemoveAt(layer), $"Remove layer {layer}",
        index => index == layer ? -1 : index > layer ? index - 1 : index);

    /// <summary>
    /// Moves layer <paramref name="layer"/> to <paramref name="to"/>: a layer above another takes its weight first. The normal map's layer stays the
    /// same layer
    /// </summary>
    public TerrainLayersAction MoveLayer(int layer, int to) => EditLayers(layers =>
    {
        var moved = layers[layer];
        layers.RemoveAt(layer);
        layers.Insert(to, moved);
    }, $"Move layer {layer} to {to}", index => index == layer ? to
        : layer < to && index > layer && index <= to ? index - 1
        : to < layer && index >= to && index < layer ? index + 1
        : index);

    /// <summary>
    /// Gives layer <paramref name="layer"/> (an index into its Layers) <paramref name="setup"/> (one of <see cref="LayerSetups"/>, or a new one:
    /// <see cref="CreateLayerSetup"/>), which it then weights with
    /// </summary>
    public TerrainLayersAction ChangeLayerSetup(int layer, IEntry setup) =>
        EditLayers(layers => layers[layer].Properties.AddOrReplaceProp(new ObjectProperty(LayerSetupReference(setup), "Setup")), $"Change setup for layer {layer}");

    /// <summary>Hides layer <paramref name="layer"/>, which then weights nothing (and takes nothing from those below it), or shows it again</summary>
    public TerrainLayersAction SetLayerHidden(int layer, bool hidden) =>
        EditLayers(layers => layers[layer].Properties.AddOrReplaceProp(new BoolProperty(hidden, "Hidden")), $"{(hidden ? "Hide" : "Show")} layer {layer}");

    //moved gives where each layer is after the edit (-1 for one it removes), for NormalMapLayer, an index into Layers, to keep its layer; null if none moves
    private TerrainLayersAction EditLayers(Action<ArrayProperty<StructProperty>> edit, string description, Func<int, int> moved = null)
    {
        if (LayerEditRefusal is { } refusal) throw new InvalidOperationException(refusal);
        var before = Properties.GetProp<ArrayProperty<StructProperty>>("Layers");
        var after = (ArrayProperty<StructProperty>)before?.DeepClone() ?? new ArrayProperty<StructProperty>("Layers");
        edit(after);
        ApplyLayers(after);
        TerrainShadingSettings shadingBefore = null, shadingAfter = null;
        if (moved is not null && Shading is { NormalMapLayer: >= 0 } shading && moved(shading.NormalMapLayer) is var normalMapLayer
            && normalMapLayer != shading.NormalMapLayer)
        {
            shadingBefore = shading.Settings;
            shadingAfter = shadingBefore with { NormalMapLayer = normalMapLayer };
            shading.Restore(shadingAfter);
        }
        return new TerrainLayersAction(this, before, after, $"{description} on {HistoryName}", shadingBefore, shadingAfter);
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

    /// <summary>
    /// After an edit of a setup it uses that keeps the materials it weights (of a filtered material's alpha, noise or limits: every value typed or spun),
    /// makes only its weights again, with its setups as they are now, and draws them, without reading it again as <see cref="ReweighLayers"/> does. False
    /// if the edit changed the materials, or its weights can't be made
    /// </summary>
    internal bool RemakeWeightsOnly()
    {
        if (Layers is not { ReadError: null } layers || !new TerrainLayerMaterials(HeightField, resolveLayerEntry, TerrainMaterialDraftOf, LayerSetupDraftOf,
                LayerSetupEntry).Materials.SequenceEqual(layers.Materials)) return false;
        var model = WeightModel();
        if (model.Problem(HeightField.Binary.AlphaMaps, HeightField.NumVerticesX * HeightField.NumVerticesY) is not null) return false;
        if (weights is null) EnsureWeights();
        else
        {
            weights.Model = model;
            RecomputeWeights(new TerrainRegion(0, 0, HeightField.NumVerticesX - 1, HeightField.NumVerticesY - 1));
        }
        Shading?.RefreshLayers();
        NotifyCoverageChanged();
        OnWeightsChanged();
        return true;
    }
}

/// <summary>An edit of a terrain's Layers, undone and redone on its view, with its shading settings if it moved the normal map's layer</summary>
public sealed class TerrainLayersAction(TerrainProxy terrain, ArrayProperty<StructProperty> before, ArrayProperty<StructProperty> after, string description,
    TerrainShadingSettings shadingBefore = null, TerrainShadingSettings shadingAfter = null) : IUndoAction
{
    private readonly ActorRef actor = new(terrain);

    public string Description { get; } = description;
    public IEnumerable<AssetReference> Assets => [];

    public void Undo() => Apply(before, shadingBefore);
    public void Redo() => Apply(after, shadingAfter);

    private void Apply(ArrayProperty<StructProperty> layers, TerrainShadingSettings shading)
    {
        var view = (TerrainProxy)actor.View;
        view.ApplyLayers(layers);
        if (shading is not null)
            (view.Shading ?? throw new InvalidOperationException("The terrain can't be shaded with its layers' materials any more.")).Restore(shading);
    }
    public bool IsOrphaned => actor.IsOrphaned;
    public IReadOnlyCollection<ActorId> Subjects => [actor.Id];
}
