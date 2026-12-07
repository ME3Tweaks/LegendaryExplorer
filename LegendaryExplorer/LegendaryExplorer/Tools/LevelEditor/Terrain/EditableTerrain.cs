using System;
using System.Collections.Generic;
using System.Linq;
using LegendaryExplorer.Lightmaps.Game;
using LegendaryExplorer.Misc;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Compiler = LegendaryExplorerCore.Shaders.MaterialShaderCompiler;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// A TerrainMaterial's mapping (UTerrainMaterial's MappingType, MappingScale, MappingRotation in degrees, MappingPanU and MappingPanV) and its Material, as its
/// package refers to it (or another file's material, which a commit copies in); null for none
/// </summary>
public sealed record TerrainMaterialSettings(ETerrainMappingType MappingType, float MappingScale, float MappingRotation, float MappingPanU, float MappingPanV,
    AssetReference Material)
{
    //UTerrainMaterial's defaults, which a cooked TerrainMaterial doesn't store
    private const float DefaultScale = 4;

    internal static TerrainMaterialSettings Read(ExportEntry terrainMaterial, PackageCache cache)
    {
        var properties = terrainMaterial.GetProperties();
        var type = properties.GetProp<EnumProperty>("MappingType")?.Value.Name is { } name && Enum.TryParse<ETerrainMappingType>(name, out var parsed)
            ? parsed : ETerrainMappingType.TMT_Auto;
        float F(string property, float fallback) => properties.GetProp<FloatProperty>(property)?.Value ?? fallback;
        var material = properties.GetProp<ObjectProperty>("Material") is { Value: not 0 } reference ? terrainMaterial.FileRef.GetEntry(reference.Value) : null;
        return new(type, F("MappingScale", DefaultScale), F("MappingRotation", 0), F("MappingPanU", 0), F("MappingPanV", 0),
            AssetReference.Of(material, terrainMaterial.FileRef, cache));
    }

    internal bool SameMapping(TerrainMaterialSettings other) => MappingType == other.MappingType && MappingScale == other.MappingScale
        && MappingRotation == other.MappingRotation && MappingPanU == other.MappingPanU && MappingPanV == other.MappingPanV;

    /// <summary>
    /// What a preview and a terrain build read of it: its mapping, if it isn't <paramref name="clean"/>'s (what it was read as), and its material found
    /// through <paramref name="cache"/>
    /// </summary>
    internal TerrainMaterialDraft Draft(TerrainMaterialSettings clean, PackageCache cache) => new(SameMapping(clean) ? null
        : Compiler.TerrainMaterialMapping.FromParameters(MappingType, MappingScale, MappingRotation, MappingPanU, MappingPanV), Material?.Find(cache));

    /// <summary>
    /// Writes what differs from <paramref name="clean"/> (what it was read as) to <paramref name="terrainMaterial"/>: a changed mapping's values, each left
    /// out where it's the default as a cooked one has it, and its LocalToMapping (UTerrainMaterial::UpdateMappingTransform's), and a changed material, which
    /// must be the package's own entry by now (<see cref="AssetReference.EntryIn"/>)
    /// </summary>
    internal void Write(ExportEntry terrainMaterial, TerrainMaterialSettings clean)
    {
        var properties = terrainMaterial.GetProperties();
        if (!SameMapping(clean))
        {
            void Set(Property property, bool isDefault)
            {
                if (isDefault) properties.RemoveNamedProperty(property.Name.Name);
                else properties.AddOrReplaceProp(property);
            }
            Set(new EnumProperty(MappingType.ToString(), nameof(ETerrainMappingType), terrainMaterial.Game, "MappingType"), MappingType == ETerrainMappingType.TMT_Auto);
            Set(new FloatProperty(MappingScale, "MappingScale"), MappingScale == DefaultScale);
            Set(new FloatProperty(MappingRotation, "MappingRotation"), MappingRotation == 0);
            Set(new FloatProperty(MappingPanU, "MappingPanU"), MappingPanU == 0);
            Set(new FloatProperty(MappingPanV, "MappingPanV"), MappingPanV == 0);
            properties.AddOrReplaceProp(MatrixProperty(Compiler.TerrainMaterialMapping.FromParameters(MappingType, MappingScale, MappingRotation, MappingPanU,
                MappingPanV).LocalToMapping, "LocalToMapping"));
        }
        if (Material != clean.Material)
        {
            if (Material?.EntryIn(terrainMaterial.FileRef) is { } material) properties.AddOrReplaceProp(new ObjectProperty(material, "Material"));
            else properties.RemoveNamedProperty("Material");
        }
        terrainMaterial.WriteProperties(properties);
    }

    // (FMatrix's members are XPlane..WPlane, as shipping TerrainMaterials' LocalToMapping has them)
    private static StructProperty MatrixProperty(System.Numerics.Matrix4x4 m, string name)
    {
        StructProperty Plane(string plane, float x, float y, float z, float w) => new("Plane",
            [new FloatProperty(w, "W"), new FloatProperty(x, "X"), new FloatProperty(y, "Y"), new FloatProperty(z, "Z")], plane, true);
        return new StructProperty("Matrix", [Plane("XPlane", m.M11, m.M12, m.M13, m.M14), Plane("YPlane", m.M21, m.M22, m.M23, m.M24),
            Plane("ZPlane", m.M31, m.M32, m.M33, m.M34), Plane("WPlane", m.M41, m.M42, m.M43, m.M44)], name, true);
    }
}

/// <summary>
/// What a terrain's sections are compiled from that the Terrain tab edits: its bEnableSpecular and NormalMapLayer (an index into its Layers, or -1 for none),
/// and its layers' terrain materials that are its package's own (keyed by export). Only what changes which resources are drawn, not which materials are
/// weighted: that would need its weight maps made again from its alpha maps
/// </summary>
public sealed record TerrainShadingSettings(bool EnableSpecular, int NormalMapLayer, IReadOnlyDictionary<ExportEntry, TerrainMaterialSettings> TerrainMaterials)
{
    internal static TerrainShadingSettings Read(PropertyCollection terrain, IEnumerable<ExportEntry> terrainMaterials, PackageCache cache) =>
        new(terrain.GetProp<BoolProperty>("bEnableSpecular")?.Value ?? false, terrain.GetProp<IntProperty>("NormalMapLayer")?.Value ?? -1,
            terrainMaterials.Distinct().ToDictionary(tm => tm, tm => TerrainMaterialSettings.Read(tm, cache)));

    /// <summary>Writes its terrain values to <paramref name="terrain"/>, a terrain's properties (leaving out defaults, as a cooked terrain does)</summary>
    internal void Write(PropertyCollection terrain)
    {
        if (EnableSpecular) terrain.AddOrReplaceProp(new BoolProperty(true, "bEnableSpecular"));
        else terrain.RemoveNamedProperty("bEnableSpecular");
        if (NormalMapLayer != -1) terrain.AddOrReplaceProp(new IntProperty(NormalMapLayer, "NormalMapLayer"));
        else terrain.RemoveNamedProperty("NormalMapLayer");
    }

    public bool Equals(TerrainShadingSettings other) => other is not null && EnableSpecular == other.EnableSpecular && NormalMapLayer == other.NormalMapLayer
        && TerrainMaterials.Count == other.TerrainMaterials.Count
        && TerrainMaterials.All(p => other.TerrainMaterials.TryGetValue(p.Key, out var settings) && settings == p.Value);

    public override int GetHashCode() => HashCode.Combine(EnableSpecular, NormalMapLayer, TerrainMaterials.Count);

    internal TerrainShadingSettings With(ExportEntry terrainMaterial, TerrainMaterialSettings settings) =>
        this with { TerrainMaterials = new Dictionary<ExportEntry, TerrainMaterialSettings>(TerrainMaterials) { [terrainMaterial] = settings } };
}

/// <summary>A choice of one of the terrain's Layers, by index (-1 for none, of NormalMapLayer)</summary>
public sealed record TerrainLayerChoice(int Index, string Label);

/// <summary>A TerrainLayerSetup a layer can be added with</summary>
public sealed record TerrainLayerSetupChoice(IEntry Setup)
{
    public string Label => Setup.InstancedFullPath;
}

/// <summary>
/// A terrain's shading settings in the Terrain tab (<see cref="TerrainShadingSettings"/>), as edited until a commit writes them: its sections are drawn
/// with them meanwhile (<see cref="TerrainProxy"/>, and the Level Editor's preview compiles of what they change)
/// </summary>
public sealed class EditableTerrain : NotifyPropertyChangedBase
{
    private readonly TerrainProxy owner;
    private TerrainShadingSettings clean;
    public TerrainShadingSettings Settings { get; private set; }

    internal EditableTerrain(TerrainProxy owner, TerrainShadingSettings settings)
    {
        this.owner = owner;
        Settings = clean = settings;
    }

    public bool HasChanges => !Settings.Equals(clean);

    /// <summary>Its terrain materials whose settings differ from their committed ones, as they are now</summary>
    internal IEnumerable<(ExportEntry TerrainMaterial, TerrainMaterialSettings Settings, TerrainMaterialSettings Clean)> ChangedTerrainMaterials =>
        Settings.TerrainMaterials.Where(p => p.Value != clean.TerrainMaterials[p.Key]).Select(p => (p.Key, p.Value, clean.TerrainMaterials[p.Key]));

    /// <summary>Whether its specular or normal-map layer differ from what's committed</summary>
    internal bool TerrainChanged => Settings.EnableSpecular != clean.EnableSpecular || Settings.NormalMapLayer != clean.NormalMapLayer;

    /// <summary>The unsaved edit of <paramref name="terrainMaterial"/>, or null if it isn't one of its changed ones</summary>
    internal TerrainMaterialDraft DraftOf(ExportEntry terrainMaterial) =>
        Settings.TerrainMaterials.TryGetValue(terrainMaterial, out var settings) && settings != clean.TerrainMaterials[terrainMaterial]
            ? settings.Draft(clean.TerrainMaterials[terrainMaterial], owner.Editor.PackageCache) : null;

    /// <summary>The committed settings of <paramref name="terrainMaterial"/>, one of its own, or null</summary>
    internal TerrainMaterialSettings CleanOf(ExportEntry terrainMaterial) => clean.TerrainMaterials.GetValueOrDefault(terrainMaterial);

    /// <summary>Why it can't be edited now, or null</summary>
    public string EditRefusal => owner.ShadingRefusal;
    public bool IsEditable => EditRefusal is null;

    public bool EnableSpecular
    {
        get => Settings.EnableSpecular;
        set => Set(Settings with { EnableSpecular = value }, nameof(EnableSpecular));
    }

    private IReadOnlyList<TerrainLayerChoice> normalMapChoices = [new(-1, "None")];
    /// <summary>
    /// NormalMapLayer's choices: none, then each of the terrain's Layers (not its weighted layers: the engine compiles the normal of the first weighted
    /// layer of the chosen layer's setup's first material, and a layer whose material isn't weighted changes nothing)
    /// </summary>
    public IReadOnlyList<TerrainLayerChoice> NormalMapChoices => normalMapChoices;

    public int NormalMapLayer
    {
        get => Settings.NormalMapLayer;
        set
        {
            if (value >= -1 && value < normalMapChoices.Count - 1) Set(Settings with { NormalMapLayer = value }, nameof(NormalMapLayer));
        }
    }

    private IReadOnlyList<TerrainLayerChoice> paintLayerChoices = [];
    /// <summary>The terrain's Layers, which the Paint layer tool paints one of</summary>
    public IReadOnlyList<TerrainLayerChoice> PaintLayerChoices => paintLayerChoices;

    private IReadOnlyList<TerrainLayerSetupChoice> layerSetupChoices = [];
    /// <summary>The setups a layer can be added with: those of its file</summary>
    public IReadOnlyList<TerrainLayerSetupChoice> LayerSetupChoices => layerSetupChoices;

    private TerrainLayerSetupChoice selectedLayerSetup;
    public TerrainLayerSetupChoice SelectedLayerSetup
    {
        get => selectedLayerSetup;
        set => SetProperty(ref selectedLayerSetup, value);
    }

    private int paintLayer;
    /// <summary>The layer the Paint layer tool paints, an index into its Layers</summary>
    public int PaintLayer
    {
        get => paintLayer;
        set => SetProperty(ref paintLayer, value);
    }

    private IReadOnlyList<TerrainLayerRow> layers = [];
    /// <summary>Its weighted layers (<see cref="TerrainLayerMaterials"/>), in order, as it's drawn now</summary>
    public IReadOnlyList<TerrainLayerRow> Layers => layers;

    private TerrainLayerRow selectedLayer;
    public TerrainLayerRow SelectedLayer
    {
        get => selectedLayer;
        set => SetProperty(ref selectedLayer, value);
    }

    /// <summary>Lists the weighted layers again, from what the terrain's view read (after it was drawn again), keeping the selected one</summary>
    internal void RefreshLayers()
    {
        int selected = selectedLayer?.Index ?? 0;
        layers = owner.Layers?.Materials.Select((m, i) => new TerrainLayerRow(this, i, m.TerrainMaterial, m.Material)).ToList() ?? [];
        var terrainLayers = (IEnumerable<StructProperty>)owner.Layers?.HeightField.Properties.GetProp<ArrayProperty<StructProperty>>("Layers") ?? [];
        paintLayerChoices = [.. terrainLayers.Select((layer, i) => new TerrainLayerChoice(i,
            $"{i}: {NameOf(layer)}{(layer.GetProp<BoolProperty>("Hidden")?.Value == true ? " (hidden)" : "")}"))];
        normalMapChoices = [new(-1, "None"), .. terrainLayers.Select((layer, i) => new TerrainLayerChoice(i, $"{i}: {NameOf(layer)}"))];
        var setup = selectedLayerSetup?.Setup;
        layerSetupChoices = [.. owner.LayerSetups.Select(s => new TerrainLayerSetupChoice(s))];
        OnPropertyChanged(nameof(LayerSetupChoices));
        SelectedLayerSetup = layerSetupChoices.FirstOrDefault(c => c.Setup == setup) ?? layerSetupChoices.FirstOrDefault();
        OnPropertyChanged(nameof(Layers));
        OnPropertyChanged(nameof(NormalMapChoices));
        OnPropertyChanged(nameof(NormalMapLayer));
        OnPropertyChanged(nameof(PaintLayerChoices));
        // (the one it painted, if it still has it: by default the top one, which painting shows most of)
        PaintLayer = paintLayer > 0 && paintLayer < paintLayerChoices.Count ? paintLayer : Math.Max(0, paintLayerChoices.Count - 1);
        OnPropertyChanged(nameof(PaintLayer));
        SelectedLayer = layers.ElementAtOrDefault(selected) ?? layers.FirstOrDefault();

        //FTerrainLayer's Name, or its setup's if it has none
        string NameOf(StructProperty layer) => layer.GetProp<StrProperty>("Name")?.Value is { Length: > 0 } name ? name
            : layer.GetProp<ObjectProperty>("Setup") is { Value: not 0 } setup && Package.GetEntry(setup.Value) is { } entry ? entry.ObjectName.Instanced
            : "(no setup)";
    }

    internal PackageCache Cache => owner.Editor.PackageCache;
    internal IMEPackage Package => owner.Export.FileRef;

    /// <summary>Why <paramref name="terrainMaterial"/> can't be edited here, or null</summary>
    internal string TerrainMaterialRefusal(ExportEntry terrainMaterial) =>
        EditRefusal ?? (Settings.TerrainMaterials.ContainsKey(terrainMaterial) ? owner.SharedTerrainMaterialRefusal(terrainMaterial)
            : $"{terrainMaterial.InstancedFullPath} isn't {TemporaryPackages.FileName(Package.FilePath)}'s own: edit it in the file it's in.");

    /// <summary>Gives <paramref name="terrainMaterial"/>, one of its own, other settings: an undo step. Returns why it can't, or null</summary>
    internal string SetTerrainMaterial(ExportEntry terrainMaterial, TerrainMaterialSettings settings, string property)
    {
        if (TerrainMaterialRefusal(terrainMaterial) is { } refusal) return refusal;
        Set(Settings.With(terrainMaterial, settings), property);
        return null;
    }

    private void Set(TerrainShadingSettings settings, string property)
    {
        if (!IsEditable || settings.Equals(Settings)) return;
        var before = Settings;
        Settings = settings;
        Notify();
        owner.OnShadingEdited(before, settings, property);
    }

    /// <summary>Puts back other settings (an undo step's), whose sections the terrain draws again</summary>
    internal void Restore(TerrainShadingSettings settings)
    {
        Settings = settings;
        Notify();
        owner.OnShadingRestored();
    }

    /// <summary>Takes <paramref name="settings"/> as what's committed</summary>
    internal void MarkClean(TerrainShadingSettings settings)
    {
        clean = settings;
        Settings = settings;
        Notify();
    }

    /// <summary>For a commit, once other files' materials were copied in: uses their copies in its place (<paramref name="copyOf"/>). Returns what puts them back</summary>
    internal Action UseCopiedMaterials(Func<AssetReference, AssetReference> copyOf)
    {
        var settings = Settings;
        var copied = settings.TerrainMaterials.ToDictionary(p => p.Key, p => p.Value.Material is { IsExternal: true } m ? p.Value with { Material = copyOf(m) } : p.Value);
        Settings = settings with { TerrainMaterials = copied };
        return () => Settings = settings;
    }

    internal void NotifyEditable()
    {
        OnPropertyChanged(nameof(EditRefusal));
        OnPropertyChanged(nameof(IsEditable));
        foreach (var layer in layers) layer.Notify();
    }

    private void Notify()
    {
        OnPropertyChanged(nameof(EnableSpecular));
        OnPropertyChanged(nameof(NormalMapLayer));
        OnPropertyChanged(nameof(HasChanges));
        foreach (var layer in layers) layer.Notify();
    }
}

/// <summary>A terrain's weighted layer in the Terrain tab: its TerrainMaterial's mapping and material, edited when it's the terrain's package's own</summary>
public sealed class TerrainLayerRow : NotifyPropertyChangedBase
{
    private readonly EditableTerrain terrain;
    /// <summary>The material it's drawn with now (an import's export), for its warning</summary>
    private readonly ExportEntry drawn;

    internal TerrainLayerRow(EditableTerrain terrain, int index, ExportEntry terrainMaterial, ExportEntry drawn)
    {
        this.terrain = terrain;
        this.drawn = drawn;
        Index = index;
        TerrainMaterial = terrainMaterial;
    }

    public int Index { get; }
    public ExportEntry TerrainMaterial { get; }
    public string Label => $"{Index}: {TerrainMaterial.ObjectName.Instanced}";

    private TerrainMaterialSettings Settings => terrain.Settings.TerrainMaterials.GetValueOrDefault(TerrainMaterial);
    private TerrainMaterialSettings foreign;
    //what's shown: its settings, or for another package's terrain material, which isn't edited here, its export's (read once: the row is made again
    //when the terrain is drawn again)
    private TerrainMaterialSettings Shown => Settings ?? (foreign ??= TerrainMaterialSettings.Read(TerrainMaterial, terrain.Cache));

    /// <summary>Why it can't be edited, or null</summary>
    public string EditRefusal => terrain.TerrainMaterialRefusal(TerrainMaterial);
    public bool IsEditable => EditRefusal is null;

    public string MaterialName => Settings is { } settings ? settings.Material?.Description ?? "None" : drawn?.InstancedFullPath ?? "None";

    /// <summary>
    /// A warning for an instance with a static permutation: terrain compiles its base material, so its static switches, component masks and normal
    /// parameters are ignored (its other parameter values still apply)
    /// </summary>
    public string MaterialWarning => drawn is not null && drawn.IsA("MaterialInstance") && drawn.GetProperty<BoolProperty>("bHasStaticPermutationResource")?.Value == true
        ? $"{drawn.ObjectName.Instanced} has static parameters, which terrain ignores: it's compiled from its base material, with the instance's other parameter values."
        : null;

    /// <summary>
    /// A warning for a terrain material whose stored LocalToMapping isn't what its mapping values give (two of LE1 UNC52's, copies whose scale was changed
    /// without it): it's drawn, and its shipping shaders were compiled, with the stored one, until an edit of its mapping writes its values' again
    /// </summary>
    public string MappingWarning
    {
        get
        {
            if (Settings is not { } settings || terrain.CleanOf(TerrainMaterial) is not { } clean || !settings.SameMapping(clean)) return null;
            var stored = Compiler.TerrainMaterialMapping.FromExport(TerrainMaterial).LocalToMapping;
            var given = Compiler.TerrainMaterialMapping.FromParameters(clean.MappingType, clean.MappingScale, clean.MappingRotation, clean.MappingPanU,
                clean.MappingPanV).LocalToMapping;
            for (int r = 0; r < 4; r++)
            for (int c = 0; c < 4; c++)
                if (MathF.Abs(stored[r, c] - given[r, c]) > 1e-5f * MathF.Max(1, MathF.Abs(given[r, c])))
                    return $"{TerrainMaterial.ObjectName.Instanced} is drawn with a stored mapping that these values don't give. Editing any of them applies them, which changes how the layer looks.";
            return null;
        }
    }

    /// <summary>The layer's material as its package refers to it, for the material editor</summary>
    internal AssetReference Material => Settings?.Material;

    internal string SetMaterial(AssetReference material) =>
        Settings is { } settings ? terrain.SetTerrainMaterial(TerrainMaterial, settings with { Material = material }, "Material") : EditRefusal;

    public static IReadOnlyList<ETerrainMappingType> MappingTypes { get; } = Enum.GetValues<ETerrainMappingType>();

    public ETerrainMappingType MappingType
    {
        get => Shown.MappingType;
        set => Set(s => s with { MappingType = value }, nameof(MappingType));
    }

    public float MappingScale
    {
        get => Shown.MappingScale;
        set
        {
            if (float.IsFinite(value) && value != 0) Set(s => s with { MappingScale = value }, nameof(MappingScale));
        }
    }

    public float MappingRotation
    {
        get => Shown.MappingRotation;
        set
        {
            if (float.IsFinite(value)) Set(s => s with { MappingRotation = value }, nameof(MappingRotation));
        }
    }

    public float MappingPanU
    {
        get => Shown.MappingPanU;
        set
        {
            if (float.IsFinite(value)) Set(s => s with { MappingPanU = value }, nameof(MappingPanU));
        }
    }

    public float MappingPanV
    {
        get => Shown.MappingPanV;
        set
        {
            if (float.IsFinite(value)) Set(s => s with { MappingPanV = value }, nameof(MappingPanV));
        }
    }

    private void Set(Func<TerrainMaterialSettings, TerrainMaterialSettings> change, string property)
    {
        if (Settings is { } settings) terrain.SetTerrainMaterial(TerrainMaterial, change(settings), property);
    }

    internal void Notify()
    {
        foreach (string name in new[] { nameof(EditRefusal), nameof(IsEditable), nameof(MaterialName), nameof(MappingType), nameof(MappingScale),
            nameof(MappingRotation), nameof(MappingPanU), nameof(MappingPanV), nameof(MappingWarning) }) OnPropertyChanged(name);
    }
}

/// <summary>An edit of a terrain's shading settings; edits of one value made in quick succession (dragging a number) are one step</summary>
public sealed class TerrainShadingAction(TerrainProxy terrain, TerrainShadingSettings before, TerrainShadingSettings after, string property) : IMergeableUndoAction
{
    private readonly ActorRef subject = new(terrain);
    private TerrainShadingSettings latest = after;
    private DateTime time = DateTime.UtcNow;
    public string Property { get; } = property;
    public string Description => $"Edit terrain {Property}";
    public bool IsOrphaned => subject.IsOrphaned;
    public IReadOnlyCollection<ActorId> Subjects => [subject.Id];
    public IEnumerable<AssetReference> Assets => before.TerrainMaterials.Values.Concat(latest.TerrainMaterials.Values).Select(s => s.Material).Where(m => m is not null);
    public void Undo() => Shading.Restore(before);
    public void Redo() => Shading.Restore(latest);
    private EditableTerrain Shading => ((TerrainProxy)subject.View).Shading
        ?? throw new InvalidOperationException("The terrain can't be shaded with its layers' materials any more.");

    public bool TryMerge(IUndoAction next, bool continuous = false)
    {
        if (next is not TerrainShadingAction action || !action.subject.RefersTo(subject) || action.Property != Property
            || !continuous && action.time - time > TimeSpan.FromMilliseconds(500)) return false;
        latest = action.latest;
        time = action.time;
        return true;
    }
}
