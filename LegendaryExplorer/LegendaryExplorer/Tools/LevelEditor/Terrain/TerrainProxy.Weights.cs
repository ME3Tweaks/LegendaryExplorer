using LegendaryExplorer.Lightmaps.Game;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Shaders;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using SharpDX.Direct3D11;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// A terrain's weights as the game makes them at load from its alpha maps, its layers' filters, its heights and its transform (<see cref="TerrainWeightMaps"/>):
/// once it's painted (or sculpted or moved, when its filters read heights) they're made here, drawn (its weight maps on the GPU are updated as they change,
/// and its sections' masks follow them), and a commit writes them to its TerrainWeightMapTextures, with the alpha maps they're made from. Until then its
/// cooked weight maps are drawn, which for every shipping terrain are exactly what the game makes
/// </summary>
public sealed partial class TerrainProxy
{
    /// <summary>The weights it's drawn with, made from its alpha maps: each weighted material's, and packed as its weight maps hold them</summary>
    private sealed class WeightState(TerrainWeightMaps model, byte[][] weights, byte[][] textures, byte[][] committed, Matrix4x4 localToWorld)
    {
        //(read again when a layer's alpha map index changes)
        public TerrainWeightMaps Model { get; set; } = model;
        public byte[][] Weights { get; } = weights;
        public byte[][] Textures { get; } = textures;
        //its weight maps as committed (null for one that doesn't exist or can't be read)
        public byte[][] Committed { get; set; } = committed;
        //where the terrain was when they were made: its height and slope filters test world positions
        public Matrix4x4 LocalToWorld { get; set; } = localToWorld;
    }

    private WeightState weights;
    //its alpha maps and its Layers as committed, taken when it's first painted or its layers are first edited since
    private byte[][] committedAlphaMaps;
    private ArrayProperty<StructProperty> committedLayers;
    //its weight maps on the GPU, by texture index, while its weights are drawn
    private readonly Dictionary<int, PreviewTextureCache.TextureEntry> weightTextures = [];
    //the masks of the materials it's drawn with, which sample its weight maps
    private readonly Dictionary<MaterialRenderProxy, ulong> materialMasks = [];
    //its WeightedTextureMaps as the last commit wrote them, which its view takes on once it succeeds
    private int[] writtenWeightMaps;
    //(how its layers' entries are found, set when it's read)
    private Func<IEntry, ExportEntry> resolveLayerEntry;
    //the materials it weights as committed (its export's Layers and their setups' own), in order: read when they're first compared, until it's read again
    private IReadOnlyList<(ExportEntry TerrainMaterial, bool Highlighted)> committedWeighted;

    /// <summary>
    /// Whether its alpha maps or the weights made from them differ from what's committed, or the materials they weight do: a new terrain material in
    /// another's place has the same weights, but its sections' resources are made for other materials
    /// </summary>
    public bool HasWeightChanges { get; private set; }

    /// <summary>
    /// The masks its sections have with the weights it's drawn with, if they differ from what's committed (<see cref="HasWeightChanges"/>): what its cached
    /// materials have to be for, which a terrain build compiles the missing ones of. Null if its weights are committed
    /// </summary>
    internal IReadOnlySet<ulong> DraftedSectionMasks()
    {
        if (!HasWeightChanges || weights is null || Layers is null) return null;
        var masks = new HashSet<ulong>();
        foreach (var section in DrawnSections)
        {
            if (Layers.SectionMask(section) is not { } mask) throw new InvalidOperationException($"{DisplayText}'s weights can't be read.");
            masks.Add(mask);
        }
        return masks;
    }

    /// <summary>
    /// Why layer <paramref name="layer"/> (an index into its Layers) can't be painted, or null. Only Legendary Edition terrains are, without displacement
    /// (which its layers' weights give it, and LEX doesn't make)
    /// </summary>
    public string PaintRefusal(int layer)
    {
        if (WeightEditRefusal("painted") is { } refusal) return refusal;
        var layers = Properties.GetProp<ArrayProperty<StructProperty>>("Layers");
        if (layers is null || (uint)layer >= (uint)layers.Count) return $"{DisplayText} has no layer {layer}.";
        if (layer == 0 && !layers.Skip(1).Any(l => AlphaMapIndexOf(l) >= 0))
            return "Layer 0 takes what the layers above it leave, and none of them has been painted: paint another layer instead.";
        return null;
    }

    //why its weights can't be made here, and written by a commit (to be painted, say), or null
    private string WeightEditRefusal(string edited)
    {
        if (!Export.Game.IsLEGame()) return $"{DisplayText} can't be {edited}: only Legendary Edition terrains can be.";
        if (HeightField is null || LoadError is not null) return $"{DisplayText} couldn't be read ({LoadError}), so it can't be {edited}.";
        if (HeightField.Binary.MaxCollisionDisplacement != 0) return $"{DisplayText} has displacement, so it can't be {edited}.";
        if (Layers is null || Layers.ReadError is not null) return $"{DisplayText}'s layers can't be read completely: {Layers?.ReadError ?? LoadError}.";
        if (Layers.Materials.Count > 64) return $"{DisplayText} has more than 64 layer materials.";
        if (Layers.WeightMaps.Any(w => w is null || w.FileRef != Pcc))
            return $"{DisplayText}'s weight maps aren't all in its file, so they can't be written.";
        if (Layers.WeightMaps.Count == 0 && Layers.NeededWeightMaps > 0)
            return $"{DisplayText} has no weight map, which the ones its layers need are made like.";
        if (WeightModel().Problem(HeightField.Binary.AlphaMaps, HeightField.NumVerticesX * HeightField.NumVerticesY) is { } problem)
            return $"{DisplayText}'s weights can't be made: {problem}.";
        return null;
    }

    //what its weights are made from, as its layers are drawn now
    private TerrainWeightMaps WeightModel() => TerrainWeightMaps.Read(Pcc, HeightField.Properties,
        [.. Layers.Materials.Select(m => (m.TerrainMaterial, m.Highlighted))], resolveLayerEntry, LayerSetupDraftOf, LayerSetupEntry);

    /// <summary>Makes its weights from its alpha maps, if they aren't yet, and draws them from now on</summary>
    private WeightState EnsureWeights()
    {
        if (weights is not null) return weights;
        TerrainHeightField field = HeightField;
        var model = WeightModel();
        if (model.Problem(field.Binary.AlphaMaps, field.NumVerticesX * field.NumVerticesY) is { } problem)
            throw new InvalidOperationException($"{DisplayText}'s weights can't be made: {problem}.");
        var localToWorld = GameLocalToWorld;
        var computed = model.ComputeAll(field, field.Binary.AlphaMaps, localToWorld);
        var textures = TerrainWeightMaps.Pack(computed, field.NumVerticesX, field.NumVerticesY);
        var committed = textures.Select((_, t) => Layers.GetWeightMapData(t, out int width) is { } data && width == field.NumVerticesX
            && data.Length == textures[t].Length ? (byte[])data.Clone() : null).ToArray();
        weights = new WeightState(model, computed, textures, committed, localToWorld);
        Layers.DraftedWeightMaps = textures;
        // (its materials are drawn with its weight maps as they're made here from now on)
        foreach (var (material, mask) in materialMasks) UseWeightTextures(material, mask);
        return weights;
    }

    /// <summary>Makes the weights of <paramref name="region"/> again, and draws them. All of them if the terrain has moved since they were made and its filters read heights</summary>
    private void RecomputeWeights(TerrainRegion region)
    {
        if (weights is not { } state) return;
        TerrainHeightField field = HeightField;
        var localToWorld = GameLocalToWorld;
        if (state.Model.UsesHeights && localToWorld != state.LocalToWorld)
        {
            state.LocalToWorld = localToWorld;
            region = new TerrainRegion(0, 0, field.NumVerticesX - 1, field.NumVerticesY - 1);
        }
        else region = new TerrainRegion(Math.Max(0, region.MinX), Math.Max(0, region.MinY), Math.Min(field.NumVerticesX - 1, region.MaxX),
            Math.Min(field.NumVerticesY - 1, region.MaxY));
        state.Model.Compute(field, field.Binary.AlphaMaps, localToWorld, region, state.Weights);
        TerrainWeightMaps.Pack(state.Weights, state.Textures, field.NumVerticesX, region);
        UploadWeights(region);
    }

    /// <summary>
    /// Its weights made with where it is now, if its filters read heights and it has moved since they were made (before a commit of the move), and its
    /// sections drawn with them. One whose weights can't be made here keeps its committed weight maps, as a move did before LEX made weights: the game
    /// makes them again where it is when it loads
    /// </summary>
    internal void RefreshWeightsForTransform()
    {
        if (Layers is null || HeightField is null || Layers.ReadError is not null) return;
        if (weights is null)
        {
            if (GameLocalToWorld == collisionLocalToWorld || WeightModel() is not { UsesHeights: true } model
                || model.Problem(HeightField.Binary.AlphaMaps, HeightField.NumVerticesX * HeightField.NumVerticesY) is not null) return;
            EnsureWeights();
        }
        else if (!weights.Model.UsesHeights || GameLocalToWorld == weights.LocalToWorld) return;
        RecomputeWeights(new TerrainRegion(0, 0, HeightField.NumVerticesX - 1, HeightField.NumVerticesY - 1));
        OnWeightsChanged();
    }

    /// <summary>
    /// Starts a stroke of the layer brush on layer <paramref name="layer"/> (an index into its Layers), one with no <see cref="PaintRefusal"/>. A layer
    /// without an alpha map is given one, of zeros (ATerrain::Alpha), which the stroke takes back if it paints nothing
    /// </summary>
    public TerrainPaintStroke BeginPaint(int layer)
    {
        TerrainHeightField field = HeightField ?? throw new InvalidOperationException($"{Export.InstancedFullPath} couldn't be read ({LoadError}), so it can't be painted.");
        EnsureWeights();
        TakeCommittedAlpha();
        var layers = Properties.GetProp<ArrayProperty<StructProperty>>("Layers");
        if (layer == 0)
            return new TerrainPaintStroke(field, 0, [.. layers.Skip(1).Select(AlphaMapIndexOf).Where(i => i >= 0).Distinct()], lowers: true, null);
        int alphaMap = AlphaMapIndexOf(layers[layer]);
        (int, int)? created = null;
        if (alphaMap < 0)
        {
            alphaMap = field.Binary.AlphaMaps.Length;
            AddAlphaMap(layer, alphaMap);
            created = (layer, alphaMap);
        }
        return new TerrainPaintStroke(field, layer, [alphaMap], lowers: false, created);
    }

    private static int AlphaMapIndexOf(StructProperty layer) => layer.GetProp<IntProperty>("AlphaMapIndex")?.Value ?? -1;

    /// <summary>Applies a paint stroke for <paramref name="deltaTime"/> seconds with the brush at a terrain-space position, sizes in world units</summary>
    public void Paint(TerrainPaintStroke stroke, Vector3 localPosition, float radius, float falloff, float strength, float deltaTime, bool inverted)
    {
        var (inner, outer, localStrength) = TerrainStroke.LocalBrush(radius, falloff, strength, deltaTime, DrawScale, DrawScale3D);
        if (stroke.Apply(localPosition, inner, outer, localStrength, inverted) is { } changed) RecomputeWeights(changed);
    }

    /// <summary>Ends a paint stroke: what it changed, as a history step; null if it changed nothing</summary>
    public TerrainPaintAction FinishPaint(TerrainPaintStroke stroke)
    {
        TerrainAlphaEdit edit = stroke.Finish();
        if (edit.IsEmpty && stroke.Created is var (layer, alphaMap)) RemoveAlphaMap(layer, alphaMap);
        OnWeightsChanged();
        return edit.IsEmpty ? null : new TerrainPaintAction(this, edit, stroke.Layer);
    }

    /// <summary>Abandons a paint stroke, putting back what it changed</summary>
    public void CancelPaint(TerrainPaintStroke stroke)
    {
        if (stroke.Revert() is { } changed) RecomputeWeights(changed);
        if (stroke.Created is var (layer, alphaMap)) RemoveAlphaMap(layer, alphaMap);
        OnWeightsChanged();
    }

    /// <summary>Gives the alpha maps the values from after a paint stroke (redo), or from before it (undo)</summary>
    public void ApplyAlphaEdit(TerrainAlphaEdit edit, bool after)
    {
        TerrainHeightField field = HeightField
            ?? throw new InvalidOperationException($"{Export.InstancedFullPath} couldn't be read ({LoadError}), so its painting can't be undone or redone.");
        if (field.NumVerticesX != edit.NumVerticesX) throw new InvalidOperationException($"{Export.InstancedFullPath}'s height field has changed size since it was painted.");
        EnsureWeights();
        TakeCommittedAlpha();
        if (after && edit.Created is var (layer, alphaMap)) AddAlphaMap(layer, alphaMap);
        byte[] values = after ? edit.After : edit.Before;
        for (int i = 0; i < edit.Indices.Length; i++) field.Binary.AlphaMaps[edit.Maps[i]].Data[edit.Indices[i]] = values[i];
        if (!after && edit.Created is var (createdLayer, createdMap)) RemoveAlphaMap(createdLayer, createdMap);
        RecomputeWeights(edit.Region);
        OnWeightsChanged();
    }

    //gives layer its own alpha map, of zeros, at index alphaMap, the next one
    private void AddAlphaMap(int layer, int alphaMap)
    {
        var binary = HeightField.Binary;
        if (binary.AlphaMaps.Length != alphaMap) throw new InvalidOperationException($"{DisplayText}'s alpha maps changed since it was painted.");
        binary.AlphaMaps = [.. binary.AlphaMaps, new AlphaMap { Data = new byte[HeightField.NumVerticesX * HeightField.NumVerticesY] }];
        SetAlphaMapIndex(layer, alphaMap);
    }

    //takes back the alpha map AddAlphaMap gave layer, the last one
    private void RemoveAlphaMap(int layer, int alphaMap)
    {
        var binary = HeightField.Binary;
        if (binary.AlphaMaps.Length != alphaMap + 1) throw new InvalidOperationException($"{DisplayText}'s alpha maps changed since it was painted.");
        binary.AlphaMaps = binary.AlphaMaps[..alphaMap];
        SetAlphaMapIndex(layer, -1);
    }

    //(a property the view's commit writes, replaced, not edited in place, as a commit restores Properties shallowly if it's abandoned)
    private void SetAlphaMapIndex(int layer, int alphaMap)
    {
        var layers = (ArrayProperty<StructProperty>)Properties.GetProp<ArrayProperty<StructProperty>>("Layers").DeepClone();
        layers[layer].Properties.AddOrReplaceProp(new IntProperty(alphaMap, "AlphaMapIndex"));
        Properties.AddOrReplaceProp(layers);
        if (weights is not null) weights.Model = WeightModel();
    }

    private void TakeCommittedAlpha()
    {
        if (committedAlphaMaps is not null) return;
        committedAlphaMaps = [.. HeightField.Binary.AlphaMaps.Select(a => (byte[])a.Data.Clone())];
        committedLayers = (ArrayProperty<StructProperty>)Properties.GetProp<ArrayProperty<StructProperty>>("Layers")?.DeepClone();
    }

    /// <summary>Whether its Layers differ from what's committed: an edit of them, or an alpha map index painting gave one</summary>
    private bool LayersChanged => committedAlphaMaps is not null && Properties.GetProp<ArrayProperty<StructProperty>>("Layers") is var layers
        && (committedLayers is null ? layers is not null : layers is null || !committedLayers.Equivalent(layers));

    //after its weights changed: whether they differ from what's committed, and if its sections' masks changed, the editor draws them again (compiling
    //their cached materials first if they have none)
    private void OnWeightsChanged()
    {
        UpdateWeightsDirty();
        if (Layers is not null && Components.OfType<TerrainComponentProxy>().Any(c => Layers.SectionMask(c.Mesh.Section) != c.Mask))
            Editor?.OnTerrainWeightsEdited(this);
    }

    //whether the materials its weights are drawn for differ from those it weights as committed (an edit of its layers or their setups)
    private bool WeightedMaterialsChanged => Layers is not null && !Layers.Materials.Select(m => (m.TerrainMaterial, m.Highlighted)).SequenceEqual(
        committedWeighted ??= [.. MaterialShaderCompiler.EnumerateTerrainWeightedLayers(Export, resolveLayerEntry, out _).Select(e => (e.TerrainMaterial, e.Highlighted))]);

    private void UpdateWeightsDirty()
    {
        if (HeightField is null) return;
        bool alphaChanged = committedAlphaMaps is not null && (committedAlphaMaps.Length != HeightField.Binary.AlphaMaps.Length
            || committedAlphaMaps.Where((data, i) => !data.AsSpan().SequenceEqual(HeightField.Binary.AlphaMaps[i].Data)).Any() || LayersChanged);
        bool weightsChanged = weights is { } state && (state.Textures.Length != state.Committed.Length
            || state.Textures.Where((data, i) => state.Committed[i] is not { } committed || !committed.AsSpan().SequenceEqual(data)).Any()
            || WeightedMaterialsChanged);
        if (HasWeightChanges == (alphaChanged || weightsChanged)) return;
        HasWeightChanges = alphaChanged || weightsChanged;
        UpdateDirty();
    }

    //its sculpting changed the heights in region: the weights there and next to it (whose slopes they're in) change too, if its filters read heights
    private void OnHeightsChanged(TerrainRegion region)
    {
        if (weights is { Model.UsesHeights: true }) RecomputeWeights(new TerrainRegion(region.MinX - 1, region.MinY - 1, region.MaxX + 1, region.MaxY + 1));
    }

    //before a sculpting stroke or its undo: a terrain whose filters read heights has its weights made here from then on, as they'll change with its heights,
    //if they can be (otherwise it keeps its committed weight maps, which the game makes again when it loads)
    private void PrepareWeightsForSculpting()
    {
        if (weights is null && WeightEditRefusal("reweighted") is null && WeightModel().UsesHeights) EnsureWeights();
    }

    //material (of mask) samples its weight maps as they're made here, if they are: those it doesn't have an export for yet too, which a commit makes
    private void UseWeightTextures(MaterialRenderProxy material, ulong mask)
    {
        if (weights is null || material.TextureMap is null) return;
        foreach (var (name, t) in Layers.WeightMapSlots(mask))
            if (WeightTexture(t) is { } texture) material.SetTextureParameter(name, $"{Export.InstancedFullPath} drafted weight map {t}", texture);
    }

    //weight map t on the GPU, with the weights made here, which painting updates in place (read first from its texture, or for one it doesn't have yet,
    //the first it has: what a commit makes it like). Null without a device, or if it can't be made
    private PreviewTextureCache.TextureEntry WeightTexture(int t)
    {
        if (weightTextures.TryGetValue(t, out var entry)) return entry;
        MeshRenderContext context = Editor?.RenderContext;
        if (weights is null || context?.Device is null || t >= weights.Textures.Length
            || (Layers.WeightMaps.ElementAtOrDefault(t) ?? Layers.WeightMaps.FirstOrDefault(w => w is not null)) is not { } export) return null;
        entry = new PreviewTextureCache.TextureEntry(context, export);
        if (entry.Texture is null)
        {
            entry.Dispose();
            return null;
        }
        int width = HeightField.NumVerticesX, height = HeightField.NumVerticesY;
        // (TerrainWeightMaps.Pack's texels: four bytes, B G R A, as the game makes them, PF_A8R8G8B8)
        const SharpDX.DXGI.Format format = SharpDX.DXGI.Format.B8G8R8A8_UNorm;
        var description = new Texture2DDescription
        {
            Width = width, Height = height, MipLevels = 1, ArraySize = 1, Format = format, SampleDescription = new SharpDX.DXGI.SampleDescription(1, 0),
            Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource
        };
        SharpDX.Direct3D11.Texture2D texture;
        unsafe
        {
            fixed (byte* data = weights.Textures[t]) texture = new SharpDX.Direct3D11.Texture2D(context.Device, description, new SharpDX.DataRectangle((IntPtr)data, width * 4));
        }
        entry.Adopt(TextureResources.Create(context.Device, new MeshRenderContext.LoadedTexture(texture, format, null), false), 0);
        weightTextures[t] = entry;
        return entry;
    }

    //the GPU's weight maps' region, from the weights made here
    private void UploadWeights(TerrainRegion region)
    {
        if (weights is null || Editor?.RenderContext.Device is not { } device) return;
        int width = HeightField.NumVerticesX;
        foreach (var (t, entry) in weightTextures)
        {
            if (entry.Texture is not { } texture || t >= weights.Textures.Length) continue;
            unsafe
            {
                fixed (byte* data = weights.Textures[t])
                    device.ImmediateContext.UpdateSubresource(new SharpDX.DataBox((IntPtr)(data + (region.MinY * width + region.MinX) * 4), width * 4, 0), texture, 0,
                        new ResourceRegion(region.MinX, region.MinY, 0, region.MaxX + 1, region.MaxY + 1, 1));
            }
        }
    }

    private void DisposeWeightTextures()
    {
        foreach (var entry in weightTextures.Values) entry.Dispose();
        weightTextures.Clear();
    }

    /// <summary>
    /// For a commit: writes its weights to its TerrainWeightMapTextures (one mip each, a texel per vertex, as UTerrainWeightMapTexture::Initialize makes
    /// them), each of its file's own, if they differ from what's committed. One its layers need that it doesn't have is made like its first; one they no
    /// longer need is trashed. Returns its WeightedTextureMaps as they are then, which its binary is written with (with its alpha maps)
    /// </summary>
    private int[] WriteWeightMaps()
    {
        var maps = HeightField.Binary.WeightedTextureMaps;
        if (weights is not { } state) return maps;
        int width = HeightField.NumVerticesX, height = HeightField.NumVerticesY;
        var changed = Enumerable.Range(0, state.Textures.Length)
            .Where(t => state.Committed.ElementAtOrDefault(t) is not { } committed || !committed.AsSpan().SequenceEqual(state.Textures[t])).ToList();
        // (all checked before any is written)
        if (Layers.WeightMaps.Any(w => w is null || w.FileRef != Pcc))
            throw new InvalidOperationException($"{DisplayText}'s weight maps aren't all in its file, so its weights can't be written.");
        if (Layers.WeightMaps.Count == 0 && state.Textures.Length > 0)
            throw new InvalidOperationException($"{DisplayText} has no weight map, which the ones its layers need are made like.");
        var exports = Layers.WeightMaps.Take(state.Textures.Length).ToList();
        while (exports.Count < state.Textures.Length) exports.Add(EntryCloner.CloneEntry(Layers.WeightMaps[0]));
        foreach (int t in changed)
        {
            ExportEntry export = exports[t];
            var texture = ObjectBinary.From<UTexture2D>(export);
            texture.Mips = [new UTexture2D.Texture2DMipMap((byte[])state.Textures[t].Clone(), width, height)];
            export.WriteBinary(texture);
            var properties = export.GetProperties();
            properties.AddOrReplaceProp(new IntProperty(width, "SizeX"));
            properties.AddOrReplaceProp(new IntProperty(height, "SizeY"));
            export.WriteProperties(properties);
        }
        if (Layers.WeightMaps.Count > state.Textures.Length) EntryPruner.TrashEntries(Pcc, Layers.WeightMaps.Skip(state.Textures.Length));
        return [.. exports.Select(e => e.UIndex)];
    }

    //once a commit wrote them: its alpha maps and weights are what's committed
    private void MarkWeightsClean()
    {
        committedAlphaMaps = null;
        committedLayers = null;
        committedWeighted = null;
        if (weights is { } state) state.Committed = [.. state.Textures.Select(t => (byte[])t.Clone())];
        HasWeightChanges = false;
        // (weight maps it made or trashed: read again from what it wrote, its weights made again with them)
        if (writtenWeightMaps is { } maps && HeightField is not null && !maps.SequenceEqual(HeightField.Binary.WeightedTextureMaps))
        {
            Components.DisposeAndClear();
            ClearMaterials();
            Load(Editor.RenderContext);
            Shading?.RefreshLayers();
            NotifyCoverageChanged();
        }
        writtenWeightMaps = null;
    }
}
