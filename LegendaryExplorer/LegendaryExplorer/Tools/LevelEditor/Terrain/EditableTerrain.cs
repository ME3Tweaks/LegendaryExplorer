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

    /// <summary>A new one's: UTerrainMaterial's defaults, and no material</summary>
    internal static TerrainMaterialSettings Defaults { get; } = new(ETerrainMappingType.TMT_Auto, DefaultScale, 0, 0, 0, null);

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
    /// Writes what differs from <paramref name="clean"/> (what it was read as; null for a new one: all of it) to <paramref name="terrainMaterial"/>: a
    /// changed mapping's values, each left out where it's the default as a cooked one has it, and its LocalToMapping (UTerrainMaterial::UpdateMappingTransform's),
    /// and a changed material, which must be the package's own entry by now (<see cref="AssetReference.EntryIn"/>)
    /// </summary>
    internal void Write(ExportEntry terrainMaterial, TerrainMaterialSettings clean)
    {
        var properties = terrainMaterial.GetProperties();
        if (clean is null || !SameMapping(clean))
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
        if (Material != clean?.Material)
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

/// <summary>A TerrainLayerSetup's Materials, its filtered materials in order</summary>
public sealed record TerrainLayerSetupSettings(IReadOnlyList<TerrainFilteredMaterialSettings> Materials)
{
    /// <summary>A new setup's: no filtered materials</summary>
    internal static TerrainLayerSetupSettings Empty { get; } = new([]);

    internal static TerrainLayerSetupSettings Read(ExportEntry setup) => new(TerrainWeightMaps.TerrainLayerSetupMaterials(setup));

    /// <summary>
    /// Writes its Materials to <paramref name="setup"/> (left out when it has none, as a cooked setup does). A terrain material of another package (a new
    /// one) must be in the setup's by now, at its path
    /// </summary>
    internal void Write(ExportEntry setup)
    {
        var properties = setup.GetProperties();
        if (Materials.Count == 0) properties.RemoveNamedProperty("Materials");
        else properties.AddOrReplaceProp(new ArrayProperty<StructProperty>(Materials.Select(m => m.ToStruct(setup.FileRef)), "Materials"));
        setup.WriteProperties(properties);
    }

    public bool Equals(TerrainLayerSetupSettings other) => other is not null && Materials.SequenceEqual(other.Materials);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var material in Materials) hash.Add(material);
        return hash.ToHashCode();
    }

    internal TerrainLayerSetupSettings With(int index, TerrainFilteredMaterialSettings material) =>
        new(Materials.Select((m, i) => i == index ? material : m).ToList());
}

/// <summary>
/// What a terrain's sections are compiled from that the Terrain editor edits: its bEnableSpecular and NormalMapLayer (an index into its Layers, or -1 for
/// none), and its package's own terrain materials and layer setups (keyed by export: all of them, as an edit of a setup can weight any of its package's
/// terrain materials). An edit of a setup changes which materials are weighted, and how: the terrains that use it have their weights made again
/// </summary>
public sealed record TerrainShadingSettings(bool EnableSpecular, int NormalMapLayer, IReadOnlyDictionary<ExportEntry, TerrainMaterialSettings> TerrainMaterials,
    IReadOnlyDictionary<ExportEntry, TerrainLayerSetupSettings> LayerSetups = null)
{
    public IReadOnlyDictionary<ExportEntry, TerrainLayerSetupSettings> LayerSetups { get; init; } = LayerSetups ?? new Dictionary<ExportEntry, TerrainLayerSetupSettings>();

    internal static TerrainShadingSettings Read(PropertyCollection terrain, IEnumerable<ExportEntry> terrainMaterials, IEnumerable<ExportEntry> layerSetups,
        PackageCache cache) =>
        new(terrain.GetProp<BoolProperty>("bEnableSpecular")?.Value ?? false, terrain.GetProp<IntProperty>("NormalMapLayer")?.Value ?? -1,
            terrainMaterials.Distinct().ToDictionary(tm => tm, tm => TerrainMaterialSettings.Read(tm, cache)),
            layerSetups.Distinct().ToDictionary(s => s, TerrainLayerSetupSettings.Read));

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
        && TerrainMaterials.All(p => other.TerrainMaterials.TryGetValue(p.Key, out var settings) && settings == p.Value)
        && LayerSetups.Count == other.LayerSetups.Count
        && LayerSetups.All(p => other.LayerSetups.TryGetValue(p.Key, out var settings) && settings == p.Value);

    public override int GetHashCode() => HashCode.Combine(EnableSpecular, NormalMapLayer, TerrainMaterials.Count, LayerSetups.Count);

    internal TerrainShadingSettings With(ExportEntry terrainMaterial, TerrainMaterialSettings settings) =>
        this with { TerrainMaterials = new Dictionary<ExportEntry, TerrainMaterialSettings>(TerrainMaterials) { [terrainMaterial] = settings } };

    internal TerrainShadingSettings With(ExportEntry layerSetup, TerrainLayerSetupSettings settings) =>
        this with { LayerSetups = new Dictionary<ExportEntry, TerrainLayerSetupSettings>(LayerSetups) { [layerSetup] = settings } };

    /// <summary>The terrain materials whose settings differ between it and <paramref name="other"/></summary>
    internal IEnumerable<ExportEntry> TerrainMaterialsChangedFrom(TerrainShadingSettings other) =>
        TerrainMaterials.Where(p => other.TerrainMaterials.GetValueOrDefault(p.Key) != p.Value).Select(p => p.Key)
            .Concat(other.TerrainMaterials.Keys.Where(k => !TerrainMaterials.ContainsKey(k)));

    /// <summary>The layer setups whose settings differ between it and <paramref name="other"/></summary>
    internal IEnumerable<ExportEntry> LayerSetupsChangedFrom(TerrainShadingSettings other) =>
        LayerSetups.Where(p => other.LayerSetups.GetValueOrDefault(p.Key) != p.Value).Select(p => p.Key)
            .Concat(other.LayerSetups.Keys.Where(k => !LayerSetups.ContainsKey(k)));
}

/// <summary>A choice of one of the terrain's Layers, by index (-1 for none, of NormalMapLayer)</summary>
public sealed record TerrainLayerChoice(int Index, string Label);

/// <summary>A TerrainLayerSetup of the terrain's file: its own, one it imports, or a new one its Layers have; or, with none, the choice to make a new one</summary>
public sealed record TerrainLayerSetupChoice(IEntry Setup)
{
    /// <summary>The choice that makes a new setup</summary>
    public static TerrainLayerSetupChoice New { get; } = new((IEntry)null);

    public bool IsNew => Setup is null;
    public string Label => Setup?.InstancedFullPath ?? "New TerrainLayerSetup…";
}

/// <summary>A terrain material a filtered material can draw: one of the setup's file's, its own or one it imports; or none</summary>
public sealed record TerrainMaterialChoice(IEntry TerrainMaterial)
{
    public string Label => TerrainMaterial?.InstancedFullPath ?? "None";
}

/// <summary>One of a terrain's Layers in the Terrain editor's list: its name and setup, whether it's hidden, and what else it is</summary>
public sealed class TerrainLayerItem(EditableTerrain terrain, int index, string name, IEntry setup, bool isHidden) : NotifyPropertyChangedBase
{
    public int Index { get; } = index;
    public string Name { get; } = name;
    /// <summary>Its Setup, an entry of the terrain's file, or null</summary>
    public IEntry Setup { get; } = setup;
    public string SetupName => Setup?.ObjectName.Instanced ?? "No setup";
    public bool IsHidden { get; } = isHidden;
    /// <summary>Layer 0, which takes what the layers above it leave</summary>
    public bool IsBase => Index == 0;
    /// <summary>Whether the whole terrain is drawn with its normal map (NormalMapLayer)</summary>
    public bool IsNormalMapLayer => terrain.NormalMapLayer == Index;
    internal void Notify() => OnPropertyChanged(nameof(IsNormalMapLayer));
}

/// <summary>
/// A terrain's shading settings in the Terrain editor (<see cref="TerrainShadingSettings"/>), as edited until a commit writes them: its sections are drawn
/// with them meanwhile (<see cref="TerrainProxy"/>, and the Level Editor's preview compiles of what they change). Its Layers, top first, the selected one
/// being the one the Paint tool paints, with its setup's filtered materials and the terrain material of the selected one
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
        owner.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ActorProxy.IsDirty)) OnPropertyChanged(nameof(ChangedSinceBake));
        };
    }

    /// <summary>The terrain</summary>
    public TerrainProxy Actor => owner;

    public bool HasChanges => !Settings.Equals(clean);

    /// <summary>Its terrain materials whose settings differ from their committed ones, as they are now: every new one (<see cref="NewTerrainMaterials"/>)</summary>
    internal IEnumerable<(ExportEntry TerrainMaterial, TerrainMaterialSettings Settings, TerrainMaterialSettings Clean)> ChangedTerrainMaterials =>
        Settings.TerrainMaterials.Where(p => p.Key.FileRef != Package || p.Value != CleanOrNew(p.Key)).Select(p => (p.Key, p.Value, CleanOrNew(p.Key)));

    /// <summary>The terrain materials made for it (<see cref="TerrainProxy.CreateTerrainMaterial"/>) that its settings have: a commit puts them in its file</summary>
    internal IEnumerable<ExportEntry> NewTerrainMaterials => Settings.TerrainMaterials.Keys.Where(k => k.FileRef != Package);

    //a terrain material's committed settings, or a new one's
    private TerrainMaterialSettings CleanOrNew(ExportEntry terrainMaterial) => clean.TerrainMaterials.GetValueOrDefault(terrainMaterial) ?? TerrainMaterialSettings.Defaults;

    /// <summary>Whether its specular or normal-map layer differ from what's committed</summary>
    internal bool TerrainChanged => Settings.EnableSpecular != clean.EnableSpecular || Settings.NormalMapLayer != clean.NormalMapLayer;

    /// <summary>The unsaved edit of <paramref name="terrainMaterial"/>, or null if it isn't one of its changed ones</summary>
    internal TerrainMaterialDraft DraftOf(ExportEntry terrainMaterial) =>
        Settings.TerrainMaterials.TryGetValue(terrainMaterial, out var settings) && (terrainMaterial.FileRef != Package || settings != CleanOrNew(terrainMaterial))
            ? settings.Draft(CleanOrNew(terrainMaterial), owner.Editor.PackageCache) : null;

    /// <summary>The committed settings of <paramref name="terrainMaterial"/>, one of its own, or null</summary>
    internal TerrainMaterialSettings CleanOf(ExportEntry terrainMaterial) => clean.TerrainMaterials.GetValueOrDefault(terrainMaterial);

    /// <summary>Its layer setups whose settings differ from their committed ones, as they are now</summary>
    internal IEnumerable<(ExportEntry LayerSetup, TerrainLayerSetupSettings Settings)> ChangedLayerSetups =>
        Settings.LayerSetups.Where(p => p.Value != clean.LayerSetups.GetValueOrDefault(p.Key)).Select(p => (p.Key, p.Value));

    /// <summary>The Materials of <paramref name="layerSetup"/> as its unsaved edit has them, or null if it isn't one of its changed ones</summary>
    internal IReadOnlyList<TerrainFilteredMaterialSettings> LayerSetupDraftOf(ExportEntry layerSetup) =>
        Settings.LayerSetups.TryGetValue(layerSetup, out var settings) && settings != clean.LayerSetups.GetValueOrDefault(layerSetup) ? settings.Materials : null;

    /// <summary>Why it can't be edited now, or null</summary>
    public string EditRefusal => owner.ShadingRefusal;
    public bool IsEditable => EditRefusal is null;

    #region Manage

    /// <summary>Whether it's been changed since its level was last baked (committed, or not yet), so its baked lighting is as it was before</summary>
    public bool ChangedSinceBake => StaticLightingChanges.IsMarked(owner.Export) || owner.IsDirty;

    private int Int(string property, int fallback) => owner.HeightField?.Properties.GetProp<IntProperty>(property)?.Value ?? fallback;
    public string PatchesText => $"{Int("NumPatchesX", 0):N0} × {Int("NumPatchesY", 0):N0}";
    public string SizeText => $"{Int("NumPatchesX", 0) * owner.DrawScale3D.X * owner.DrawScale:N0} × {Int("NumPatchesY", 0) * owner.DrawScale3D.Y * owner.DrawScale:N0} units";
    public string TessellationText => $"{Int("MinTessellationLevel", 1)} to {Int("MaxTesselationLevel", 4)}";
    public int LayerCount => layerItems.Count;
    /// <summary>How many terrain materials it weights (<see cref="TerrainLayerMaterials"/>)</summary>
    public int WeightedCount => owner.Layers?.Materials.Count ?? 0;

    #endregion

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

    private IReadOnlyList<TerrainLayerSetupChoice> layerSetupChoices = [];
    /// <summary>The setups a layer can have: those of its file</summary>
    public IReadOnlyList<TerrainLayerSetupChoice> LayerSetupChoices => layerSetupChoices;

    private IReadOnlyList<TerrainMaterialChoice> terrainMaterialChoices = [new(null)];
    /// <summary>The terrain materials its file's setups' filtered materials can draw: none, or one of its file's</summary>
    public IReadOnlyList<TerrainMaterialChoice> TerrainMaterialChoices => terrainMaterialChoices;

    private IReadOnlyList<TerrainLayerItem> layerItems = [];
    /// <summary>Its Layers, top first (a layer takes its share of the weight before those below it)</summary>
    public IReadOnlyList<TerrainLayerItem> LayerItems => layerItems;

    //(-1 until its layers are first listed)
    private int paintLayer = -1;
    /// <summary>The selected layer, which the Paint tool paints and the layer buttons edit: an index into its Layers</summary>
    public int PaintLayer
    {
        get => paintLayer;
        set
        {
            if (!SetProperty(ref paintLayer, value)) return;
            OnPropertyChanged(nameof(SelectedLayerItem));
            RefreshSelectedLayer();
        }
    }

    public TerrainLayerItem SelectedLayerItem
    {
        get => layerItems.FirstOrDefault(l => l.Index == paintLayer);
        set
        {
            if (value is not null) PaintLayer = value.Index;
        }
    }

    /// <summary>The selected layer's setup, as a choice</summary>
    public TerrainLayerSetupChoice SelectedLayerSetupChoice => SelectedLayerItem?.Setup is { } setup ? layerSetupChoices.FirstOrDefault(c => c.Setup == setup) : null;

    //the selected layer's setup, if it's its file's own (and so edited here), and the setup its filtered material rows are of
    private ExportEntry selectedSetup;
    private IEntry rowsSetup;

    //SetupRefusal as of the selected layer's last refresh, which every filtered material row shows: working it out reads the weights of each terrain using the setup
    private string setupRefusal;

    /// <summary>Why the selected layer's setup's filtered materials can't be edited, or null, as it's shown</summary>
    public string SetupRefusal => setupRefusal;
    public bool IsSetupEditable => SetupRefusal is null;

    //why the selected layer's setup's filtered materials can't be edited now, or null
    private string CurrentSetupRefusal() => SelectedLayerItem is not { } layer ? null
        : layer.Setup is null ? "The layer has no setup, so it draws nothing. Choose one."
        : selectedSetup is null ? $"{layer.Setup.InstancedFullPath} isn't {TemporaryPackages.FileName(Package.FilePath)}'s own: edit it in the file it's in."
        : LayerSetupRefusal(selectedSetup);

    /// <summary>What else uses the selected layer's setup, whose edits change them too, or null</summary>
    public string SetupUsage
    {
        get
        {
            if (selectedSetup is null) return null;
            var users = layerItems.Where(l => l.Index != paintLayer && l.Setup == selectedSetup).Select(l => $"layer {l.Index}")
                .Concat(owner.LayerSetupUsers(selectedSetup).Where(t => t != owner).Select(t => t.DisplayText)).ToList();
            return users.Count == 0 ? null : $"{selectedSetup.ObjectName.Instanced} is also used by {Join(users)}: edits here change them too.";
        }
    }

    internal static string Join(IReadOnlyList<string> items) => items.Count switch
    {
        1 => items[0],
        2 => $"{items[0]} and {items[1]}",
        _ => $"{string.Join(", ", items.Take(items.Count - 1))} and {items[^1]}"
    };

    private IReadOnlyList<TerrainFilteredMaterialRow> filteredMaterials = [];
    /// <summary>The selected layer's setup's filtered materials, in order</summary>
    public IReadOnlyList<TerrainFilteredMaterialRow> FilteredMaterials => filteredMaterials;

    private TerrainFilteredMaterialRow selectedFilteredMaterial;
    public TerrainFilteredMaterialRow SelectedFilteredMaterial
    {
        get => selectedFilteredMaterial;
        set
        {
            if (SetProperty(ref selectedFilteredMaterial, value)) RefreshSelectedTerrainMaterial();
        }
    }

    private TerrainMaterialRow selectedTerrainMaterial;
    /// <summary>The selected filtered material's terrain material, or null</summary>
    public TerrainMaterialRow SelectedTerrainMaterial
    {
        get => selectedTerrainMaterial;
        private set => SetProperty(ref selectedTerrainMaterial, value);
    }

    /// <summary>Lists its layers again, from what the terrain's view read (after it was drawn again), keeping the selected one</summary>
    internal void RefreshLayers()
    {
        var terrainLayers = ((IEnumerable<StructProperty>)owner.Layers?.HeightField.Properties.GetProp<ArrayProperty<StructProperty>>("Layers") ?? []).ToList();
        // (each list is kept while it's the same, so its controls keep their selection and focus: the terrain is read again after every edit)
        List<TerrainLayerItem> items = [.. terrainLayers.Select((layer, i) => new TerrainLayerItem(this, i, NameOf(layer), SetupOf(layer),
            layer.GetProp<BoolProperty>("Hidden")?.Value == true)).Reverse()];
        if (!items.Select(Key).SequenceEqual(layerItems.Select(Key)))
        {
            layerItems = items;
            OnPropertyChanged(nameof(LayerItems));
        }
        List<TerrainLayerChoice> normalMaps = [new(-1, "None"), .. terrainLayers.Select((layer, i) => new TerrainLayerChoice(i, $"{i}: {NameOf(layer)}"))];
        if (!normalMaps.SequenceEqual(normalMapChoices))
        {
            normalMapChoices = normalMaps;
            OnPropertyChanged(nameof(NormalMapChoices));
        }
        List<TerrainLayerSetupChoice> setups = [.. owner.LayerSetups.Select(s => new TerrainLayerSetupChoice(s)), TerrainLayerSetupChoice.New];
        if (!setups.SequenceEqual(layerSetupChoices))
        {
            layerSetupChoices = setups;
            OnPropertyChanged(nameof(LayerSetupChoices));
        }
        RefreshTerrainMaterialChoices();
        foreach (string name in new[] { nameof(NormalMapLayer), nameof(LayerCount), nameof(WeightedCount), nameof(PatchesText), nameof(SizeText),
                     nameof(TessellationText), nameof(ChangedSinceBake) })
            OnPropertyChanged(name);
        // (the one it painted, if it still has it, base layer included: by default the top one, which painting shows most of)
        int layer = paintLayer >= 0 && paintLayer < terrainLayers.Count ? paintLayer : Math.Max(0, terrainLayers.Count - 1);
        paintLayer = -1;
        PaintLayer = layer;

        //FTerrainLayer's Name, or its setup's if it has none
        string NameOf(StructProperty layer) => layer.GetProp<StrProperty>("Name")?.Value is { Length: > 0 } name ? name
            : SetupOf(layer)?.ObjectName.Instanced ?? "(no setup)";
        IEntry SetupOf(StructProperty layer) => layer.GetProp<ObjectProperty>("Setup") is { Value: not 0 } setup ? owner.LayerSetupEntry(setup.Value) : null;
        static (int, string, IEntry, bool) Key(TerrainLayerItem item) => (item.Index, item.Name, item.Setup, item.IsHidden);
    }

    //lists the terrain materials a filtered material can draw again, if they've changed: its file's, and those made for it
    private void RefreshTerrainMaterialChoices()
    {
        var entries = owner.TerrainMaterialEntries.Concat(NewTerrainMaterials).ToList();
        if (entries.SequenceEqual(terrainMaterialChoices.Skip(1).Select(c => c.TerrainMaterial))) return;
        terrainMaterialChoices = [new(null), .. entries.Select(tm => new TerrainMaterialChoice(tm))];
        OnPropertyChanged(nameof(TerrainMaterialChoices));
    }

    //lists the selected layer's setup's filtered materials again, if they're of another setup, or there are more or fewer of them; otherwise they show what
    //they are now (so a box being typed in keeps its focus)
    private void RefreshSelectedLayer()
    {
        var setup = SelectedLayerItem?.Setup;
        selectedSetup = setup is ExportEntry export && IsOwnSetup(export) ? export : null;
        IReadOnlyList<TerrainFilteredMaterialSettings> materials = selectedSetup is not null ? ShownMaterials(selectedSetup)
            : setup is not null && owner.ResolveLayerEntry(setup) is { } resolved ? TerrainLayerSetupSettings.Read(resolved).Materials
            : [];
        setupRefusal = CurrentSetupRefusal();
        if (setup != rowsSetup || materials.Count != filteredMaterials.Count)
        {
            int selected = setup == rowsSetup ? selectedFilteredMaterial?.Index ?? 0 : 0;
            rowsSetup = setup;
            filteredMaterials = [.. materials.Select((m, i) => new TerrainFilteredMaterialRow(this, selectedSetup, i, m))];
            OnPropertyChanged(nameof(FilteredMaterials));
            SelectedFilteredMaterial = filteredMaterials.ElementAtOrDefault(Math.Min(selected, filteredMaterials.Count - 1));
        }
        else foreach (var row in filteredMaterials) row.Notify();
        foreach (string name in new[] { nameof(SelectedLayerSetupChoice), nameof(SetupRefusal), nameof(IsSetupEditable), nameof(SetupUsage) }) OnPropertyChanged(name);
        RefreshSelectedTerrainMaterial();
    }

    //the selected filtered material's terrain material, as a row of its own: kept while it's the same one
    private void RefreshSelectedTerrainMaterial()
    {
        var entry = selectedFilteredMaterial?.Current.TerrainMaterial;
        var terrainMaterial = entry is null ? null : owner.ResolveLayerEntry(entry);
        if (terrainMaterial is null) SelectedTerrainMaterial = null;
        else if (selectedTerrainMaterial?.TerrainMaterial == terrainMaterial) selectedTerrainMaterial.Notify();
        else SelectedTerrainMaterial = new TerrainMaterialRow(this, terrainMaterial,
            owner.Layers?.Materials.FirstOrDefault(m => m.TerrainMaterial == terrainMaterial)?.Material);
    }

    /// <summary>The Materials of <paramref name="layerSetup"/>, one of its own, as the terrains using it are weighted with them: an uncommitted edit's, this terrain's or another's</summary>
    internal IReadOnlyList<TerrainFilteredMaterialSettings> ShownMaterials(ExportEntry layerSetup) =>
        owner.LayerSetupDraftOf(layerSetup) ?? SetupSettings(layerSetup).Materials;

    //whether a layer setup is its file's own, or a new one made for it: one it edits
    private bool IsOwnSetup(ExportEntry layerSetup) => Settings.LayerSetups.ContainsKey(layerSetup) || owner.IsNewLayerSetup(layerSetup);

    /// <summary>The settings of <paramref name="layerSetup"/>, one of its own, as they are now: a new one's are empty until it's edited</summary>
    internal TerrainLayerSetupSettings SetupSettings(ExportEntry layerSetup) => Settings.LayerSetups.GetValueOrDefault(layerSetup) ?? TerrainLayerSetupSettings.Empty;

    internal PackageCache Cache => owner.Editor.PackageCache;
    internal IMEPackage Package => owner.Export.FileRef;

    /// <summary>Why <paramref name="terrainMaterial"/> can't be edited here, or null</summary>
    internal string TerrainMaterialRefusal(ExportEntry terrainMaterial) =>
        EditRefusal ?? (Settings.TerrainMaterials.ContainsKey(terrainMaterial) ? owner.SharedTerrainMaterialRefusal(terrainMaterial)
            : $"{terrainMaterial.InstancedFullPath} isn't {TemporaryPackages.FileName(Package.FilePath)}'s own: edit it in the file it's in.");

    /// <summary>The setups of its file, other than <paramref name="except"/>, whose filtered materials draw <paramref name="terrainMaterial"/>, as they are now</summary>
    internal IEnumerable<ExportEntry> SetupsDrawing(ExportEntry terrainMaterial, IEntry except) =>
        Settings.LayerSetups.Where(p => p.Key != except && p.Value.Materials.Any(m => m.TerrainMaterial == terrainMaterial)).Select(p => p.Key);

    /// <summary>Why <paramref name="layerSetup"/> can't be edited here, or null</summary>
    internal string LayerSetupRefusal(ExportEntry layerSetup) =>
        EditRefusal ?? (IsOwnSetup(layerSetup) ? owner.SharedLayerSetupRefusal(layerSetup)
            : $"{layerSetup.InstancedFullPath} isn't {TemporaryPackages.FileName(Package.FilePath)}'s own: edit it in the file it's in.");

    /// <summary>
    /// Gives <paramref name="layerSetup"/>, one of its own, other settings: an undo step. Every terrain of its file that uses it has its weights made
    /// again. Returns why it can't, or null
    /// </summary>
    internal string SetLayerSetup(ExportEntry layerSetup, TerrainLayerSetupSettings settings, string property)
    {
        if (LayerSetupRefusal(layerSetup) is { } refusal) return refusal;
        Set(Settings.With(layerSetup, settings), $"{layerSetup.ObjectName.Instanced} {property}");
        return null;
    }

    /// <summary>Adds a filtered material after the selected one (last if there's none) to the selected layer's setup, and selects it. Returns why it can't, or null</summary>
    internal string AddFilteredMaterial()
    {
        if (CurrentSetupRefusal() is { } refusal) return refusal;
        var materials = SetupSettings(selectedSetup).Materials.ToList();
        int index = selectedFilteredMaterial is { } selected ? selected.Index + 1 : materials.Count;
        // (drawing what the selected one draws, as a start)
        materials.Insert(index, TerrainFilteredMaterialSettings.New(selectedFilteredMaterial?.Current.TerrainMaterial));
        return EditFilteredMaterials(materials, index);
    }

    /// <summary>Removes the selected filtered material from the selected layer's setup. Returns why it can't, or null</summary>
    internal string RemoveFilteredMaterial()
    {
        if (CurrentSetupRefusal() is { } refusal) return refusal;
        if (selectedFilteredMaterial is not { } selected) return "Select a filtered material to remove.";
        var materials = SetupSettings(selectedSetup).Materials.ToList();
        materials.RemoveAt(selected.Index);
        return EditFilteredMaterials(materials, Math.Min(selected.Index, materials.Count - 1));
    }

    /// <summary>Moves the selected filtered material <paramref name="by"/> places in the selected layer's setup. Returns why it can't, or null</summary>
    internal string MoveFilteredMaterial(int by)
    {
        if (CurrentSetupRefusal() is { } refusal) return refusal;
        if (selectedFilteredMaterial is not { } selected) return "Select a filtered material to move.";
        var materials = SetupSettings(selectedSetup).Materials.ToList();
        int to = selected.Index + by;
        if (to < 0 || to >= materials.Count) return by < 0 ? "It's the first already." : "It's the last already.";
        var moved = materials[selected.Index];
        materials.RemoveAt(selected.Index);
        materials.Insert(to, moved);
        return EditFilteredMaterials(materials, to);
    }

    private string EditFilteredMaterials(List<TerrainFilteredMaterialSettings> materials, int select)
    {
        if (SetLayerSetup(selectedSetup, new TerrainLayerSetupSettings(materials), "Filtered materials") is { } refusal) return refusal;
        SelectedFilteredMaterial = filteredMaterials.ElementAtOrDefault(select);
        return null;
    }

    /// <summary>
    /// Has the selected filtered material draw a new terrain material made at <paramref name="path"/> (<see cref="TerrainProxy.CreateTerrainMaterial"/>),
    /// which its settings have from then on: an undo step. Returns why it can't, or null
    /// </summary>
    internal string NewTerrainMaterial(string path)
    {
        if (CurrentSetupRefusal() is { } refusal) return refusal;
        if (selectedFilteredMaterial is not { } selected) return "Select a filtered material to make a terrain material for.";
        var created = owner.CreateTerrainMaterial(path);
        var setup = SetupSettings(selectedSetup);
        Set(Settings.With(created, TerrainMaterialSettings.Defaults).With(selectedSetup, setup.With(selected.Index, selected.Current with { TerrainMaterial = created })),
            "New terrain material");
        return null;
    }

    /// <summary>Where a new layer setup goes by default: with the selected layer's, or the file's first setup or terrain material</summary>
    internal string NewLayerSetupPackage =>
        (SelectedLayerItem?.Setup ?? Settings.LayerSetups.Keys.FirstOrDefault() ?? (IEntry)Settings.TerrainMaterials.Keys.FirstOrDefault(k => k.FileRef == Package))
        ?.Parent?.InstancedFullPath ?? Tools.MaterialEditor.NewExportPath.DefaultPackage;

    /// <summary>Where a new terrain material goes by default: with the selected filtered material's, or the file's first terrain material or setup</summary>
    internal string NewTerrainMaterialPackage =>
        (selectedFilteredMaterial?.Current.TerrainMaterial ?? Settings.TerrainMaterials.Keys.FirstOrDefault(k => k.FileRef == Package) ?? (IEntry)selectedSetup)?.Parent?.InstancedFullPath
        ?? Tools.MaterialEditor.NewExportPath.DefaultPackage;

    /// <summary>Gives <paramref name="terrainMaterial"/>, one of its own, other settings: an undo step. Returns why it can't, or null</summary>
    internal string SetTerrainMaterial(ExportEntry terrainMaterial, TerrainMaterialSettings settings, string property)
    {
        if (TerrainMaterialRefusal(terrainMaterial) is { } refusal) return refusal;
        Set(Settings.With(terrainMaterial, settings), $"{terrainMaterial.ObjectName.Instanced} {property}");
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
        var before = Settings;
        Settings = settings;
        Notify();
        owner.OnShadingRestored(before, settings);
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
        RefreshSelectedLayer();
    }

    private void Notify()
    {
        OnPropertyChanged(nameof(EnableSpecular));
        OnPropertyChanged(nameof(NormalMapLayer));
        OnPropertyChanged(nameof(HasChanges));
        foreach (var layer in layerItems) layer.Notify();
        RefreshTerrainMaterialChoices();
        RefreshSelectedLayer();
    }
}

/// <summary>
/// A filtered material of the selected layer's setup in the Terrain editor (<see cref="TerrainFilteredMaterialSettings"/>): edited when the setup is the
/// terrain's file's own, each edit an undo step that has every terrain using the setup weighted again
/// </summary>
public sealed class TerrainFilteredMaterialRow : NotifyPropertyChangedBase
{
    private readonly EditableTerrain terrain;
    //the setup, if it's edited here
    private readonly ExportEntry setup;
    //what it was last shown as: what it's shown as if its setup isn't edited here
    private TerrainFilteredMaterialSettings shown;

    internal TerrainFilteredMaterialRow(EditableTerrain terrain, ExportEntry setup, int index, TerrainFilteredMaterialSettings shown)
    {
        this.terrain = terrain;
        this.setup = setup;
        this.shown = shown;
        Index = index;
        Limits =
        [
            new(this, "Min height", "MinHeight", s => s.MinHeight, (s, l) => s with { MinHeight = l }),
            new(this, "Max height", "MaxHeight", s => s.MaxHeight, (s, l) => s with { MaxHeight = l }),
            new(this, "Min slope", "MinSlope", s => s.MinSlope, (s, l) => s with { MinSlope = l }),
            new(this, "Max slope", "MaxSlope", s => s.MaxSlope, (s, l) => s with { MaxSlope = l })
        ];
    }

    public int Index { get; }
    // (one its setup no longer has, read before the rows are listed again after an edit removed it, is what it was)
    internal TerrainFilteredMaterialSettings Current => setup is null ? shown : shown = terrain.ShownMaterials(setup).ElementAtOrDefault(Index) ?? shown;

    public string Label => Current.TerrainMaterial?.ObjectName.Instanced ?? "No terrain material";

    /// <summary>Where it's drawn, in short</summary>
    public string Summary
    {
        get
        {
            var s = Current;
            var parts = new List<string>();
            if (s.Alpha != 1) parts.Add($"alpha {s.Alpha:0.##}");
            if (s.MinHeight.Enabled || s.MaxHeight.Enabled) parts.Add($"height {Range(s.MinHeight, s.MaxHeight, "N0")}");
            if (s.MinSlope.Enabled || s.MaxSlope.Enabled) parts.Add($"slope {Range(s.MinSlope, s.MaxSlope, "0.##")}");
            if (s.UseNoise) parts.Add($"noise {s.NoisePercent:0.##}");
            return parts.Count == 0 ? "" : string.Join(" · ", parts);

            static string Range(TerrainWeightMaps.FilterLimit min, TerrainWeightMaps.FilterLimit max, string format) =>
                $"{(min.Enabled ? min.Base.ToString(format) : "…")} to {(max.Enabled ? max.Base.ToString(format) : "…")}";
        }
    }

    /// <summary>Why it can't be edited, or null</summary>
    public string EditRefusal => terrain.SetupRefusal;
    public bool IsEditable => EditRefusal is null;

    public TerrainMaterialChoice TerrainMaterial
    {
        get => terrain.TerrainMaterialChoices.FirstOrDefault(c => c.TerrainMaterial == Current.TerrainMaterial) ?? new TerrainMaterialChoice(Current.TerrainMaterial);
        set
        {
            if (value is not null) Set(s => s with { TerrainMaterial = value.TerrainMaterial }, nameof(TerrainMaterial));
        }
    }

    public float Alpha
    {
        get => Current.Alpha;
        set
        {
            // (a share of the layer's weight: more than all of it wraps in the game's byte arithmetic, which BuildWeightMap does)
            if (value is >= 0 and <= 1) Set(s => s with { Alpha = value }, nameof(Alpha));
        }
    }

    public bool UseNoise
    {
        get => Current.UseNoise;
        set => Set(s => s with { UseNoise = value }, nameof(UseNoise));
    }

    public float NoiseScale
    {
        get => Current.NoiseScale;
        set
        {
            if (float.IsFinite(value)) Set(s => s with { NoiseScale = value }, nameof(NoiseScale));
        }
    }

    public float NoisePercent
    {
        get => Current.NoisePercent;
        set
        {
            if (float.IsFinite(value)) Set(s => s with { NoisePercent = value }, nameof(NoisePercent));
        }
    }

    /// <summary>Its height and slope limits</summary>
    public IReadOnlyList<TerrainFilterLimitRow> Limits { get; }

    internal void Set(Func<TerrainFilteredMaterialSettings, TerrainFilteredMaterialSettings> change, string property)
    {
        // (refused, as what's shown hadn't caught up yet: shown again, with why)
        if (setup is null || terrain.SetLayerSetup(setup, terrain.SetupSettings(setup).With(Index, change(Current)), $"filtered material {Index} {property}") is not null)
            terrain.NotifyEditable();
    }

    internal void Notify()
    {
        foreach (string name in new[] { nameof(Label), nameof(Summary), nameof(EditRefusal), nameof(IsEditable), nameof(TerrainMaterial), nameof(Alpha),
                     nameof(UseNoise), nameof(NoiseScale), nameof(NoisePercent) })
            OnPropertyChanged(name);
        foreach (var limit in Limits) limit.Notify();
    }
}

/// <summary>One of a filtered material's FFilterLimits: a height or slope it's drawn only above or below, when it's enabled</summary>
public sealed class TerrainFilterLimitRow : NotifyPropertyChangedBase
{
    private readonly TerrainFilteredMaterialRow row;
    private readonly string property;
    private readonly Func<TerrainFilteredMaterialSettings, TerrainWeightMaps.FilterLimit> get;
    private readonly Func<TerrainFilteredMaterialSettings, TerrainWeightMaps.FilterLimit, TerrainFilteredMaterialSettings> with;

    internal TerrainFilterLimitRow(TerrainFilteredMaterialRow row, string label, string property,
        Func<TerrainFilteredMaterialSettings, TerrainWeightMaps.FilterLimit> get,
        Func<TerrainFilteredMaterialSettings, TerrainWeightMaps.FilterLimit, TerrainFilteredMaterialSettings> with)
    {
        this.row = row;
        this.property = property;
        this.get = get;
        this.with = with;
        Label = label;
    }

    public string Label { get; }
    private TerrainWeightMaps.FilterLimit Limit => get(row.Current);

    public bool Enabled
    {
        get => Limit.Enabled;
        set => Set(Limit with { Enabled = value }, nameof(Enabled));
    }

    public float Base
    {
        get => Limit.Base;
        set
        {
            if (float.IsFinite(value)) Set(Limit with { Base = value }, nameof(Base));
        }
    }

    public float NoiseScale
    {
        get => Limit.NoiseScale;
        set
        {
            if (float.IsFinite(value)) Set(Limit with { NoiseScale = value }, nameof(NoiseScale));
        }
    }

    public float NoiseAmount
    {
        get => Limit.NoiseAmount;
        set
        {
            if (float.IsFinite(value)) Set(Limit with { NoiseAmount = value }, nameof(NoiseAmount));
        }
    }

    private void Set(TerrainWeightMaps.FilterLimit limit, string member) => row.Set(s => with(s, limit), $"{property}.{member}");

    internal void Notify()
    {
        foreach (string name in new[] { nameof(Enabled), nameof(Base), nameof(NoiseScale), nameof(NoiseAmount) }) OnPropertyChanged(name);
    }
}

/// <summary>A terrain material in the Terrain editor: its mapping and material, edited when it's the terrain's package's own</summary>
public sealed class TerrainMaterialRow : NotifyPropertyChangedBase
{
    private readonly EditableTerrain terrain;
    /// <summary>The material it's drawn with now (an import's export), for its warning; null if it isn't weighted</summary>
    private readonly ExportEntry drawn;

    internal TerrainMaterialRow(EditableTerrain terrain, ExportEntry terrainMaterial, ExportEntry drawn)
    {
        this.terrain = terrain;
        this.drawn = drawn;
        TerrainMaterial = terrainMaterial;
    }

    public ExportEntry TerrainMaterial { get; }
    public string Label => TerrainMaterial.ObjectName.Instanced;

    private TerrainMaterialSettings Settings => terrain.Settings.TerrainMaterials.GetValueOrDefault(TerrainMaterial);
    private TerrainMaterialSettings foreign;
    //what's shown: its settings, or for another package's terrain material, which isn't edited here, its export's (read once: the row is made again
    //when another terrain material is selected)
    private TerrainMaterialSettings Shown => Settings ?? (foreign ??= TerrainMaterialSettings.Read(TerrainMaterial, terrain.Cache));

    /// <summary>Why it can't be edited, or null</summary>
    public string EditRefusal => terrain.TerrainMaterialRefusal(TerrainMaterial);
    public bool IsEditable => EditRefusal is null;

    /// <summary>The other setups that draw it, whose filtered materials its edits change too, or null</summary>
    public string Usage => terrain.SetupsDrawing(TerrainMaterial, terrain.SelectedLayerItem?.Setup).Select(s => s.ObjectName.Instanced).ToList() is { Count: > 0 } setups
        ? $"Also drawn by {EditableTerrain.Join(setups)}: edits here change it there too."
        : null;

    public string MaterialName => Settings is { } settings ? settings.Material?.Description ?? "None" : drawn?.InstancedFullPath ?? Shown.Material?.Description ?? "None";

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
                    return $"{TerrainMaterial.ObjectName.Instanced} is drawn with a stored mapping that these values don't give. Editing any of them applies them, which changes how it looks.";
            return null;
        }
    }

    /// <summary>Its material as its package refers to it, for the material editor</summary>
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
            // (UE3 maps a scale of 0 as 1's, which a 0 typed here would only look like it changes)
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
        // (refused, as what's shown hadn't caught up yet: shown again, with why)
        if (Settings is not { } settings || terrain.SetTerrainMaterial(TerrainMaterial, change(settings), property) is not null) terrain.NotifyEditable();
    }

    internal void Notify()
    {
        foreach (string name in new[] { nameof(EditRefusal), nameof(IsEditable), nameof(Usage), nameof(MaterialName), nameof(MappingType), nameof(MappingScale),
            nameof(MappingRotation), nameof(MappingPanU), nameof(MappingPanV), nameof(MappingWarning) }) OnPropertyChanged(name);
    }
}

/// <summary>
/// An edit of a terrain's shading settings; edits of one value made in quick succession (dragging a number) are one step. <paramref name="property"/>
/// names the value: which terrain material's, setup's and filtered material's it is, too
/// </summary>
public sealed class TerrainShadingAction(TerrainProxy terrain, TerrainShadingSettings before, TerrainShadingSettings after, string property) : IMergeableUndoAction
{
    private readonly ActorRef subject = new(terrain);
    private TerrainShadingSettings latest = after;
    private DateTime time = DateTime.UtcNow;
    public string Property { get; } = property;
    public string Description { get; } = $"Edit {property} on {terrain.HistoryName}";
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
