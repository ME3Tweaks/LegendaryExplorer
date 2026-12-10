using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LegendaryExplorer.Lightmaps.Game;
using LegendaryExplorer.Tools.LevelEditor;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorer.Tools.MaterialShaderCompilation;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Shaders;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Compiler = LegendaryExplorerCore.Shaders.MaterialShaderCompiler;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>What a <see cref="TerrainMaterialBuild"/> compiles</summary>
internal enum TerrainMaterialBuildScope
{
    /// <summary>
    /// Only the shaders the Level Editor draws terrain sections with (<see cref="MaterialRenderProxy.IsLevelEditorTerrainShader"/>): a preview of
    /// changed layer materials, drawn from the build's mirror. It can't be installed in the level
    /// </summary>
    LevelPreview,
    /// <summary>Each resource's complete shader set, which the game needs</summary>
    Full
}

/// <summary>
/// A compile of terrains' cached materials (FTerrainMaterialResource, one per layer mask in Terrain.CachedTerrainMaterials) from their layers' base
/// materials, as they are or as they'll be (a draft of one, or what a level draws in one's place), made in a mirror of their package
/// (<see cref="MirrorPackage"/>). Installing it writes each rebuilt resource to its terrain and its shaders to the package's shader cache.
/// <para>
/// A resource is rebuilt if what it's compiled from changes from what's committed: one of its layers' base material (a draft of it, or another one in
/// its place: its resource ID changes, and FTerrainMaterialResource::PostLoad drops the shader map of a resource whose MaterialIds differ), or what an
/// unsaved edit changes (<see cref="TerrainMaterialBuildInputs.TerrainProperties"/>, <see cref="TerrainMaterialBuildInputs.TerrainMaterials"/>): one of
/// its layers' mapping or highlight. A change to the terrain's specular, morphing or normal-map layer (its normal map's base material and mapping too)
/// rebuilds all of them. A layer whose instance only changed parameter values isn't rebuilt: those apply at render time. A resource that was already out
/// of date isn't rebuilt unless asked (<see cref="TerrainMaterialBuildInputs.AllMasks"/>). Only the masks the terrain has resources for are built, and
/// resources of a mask with more layers than the terrain has are left as they are, unless its weights are edited
/// (<see cref="TerrainMaterialBuildInputs.SectionMasks"/>): then its resources are its sections' masks', and the missing ones are built too
/// </para>
/// </summary>
internal sealed class TerrainMaterialBuild : IDisposable
{
    /// <summary>A draft that's compiled in place of <see cref="TerrainMaterialBuildInputs.Drafts"/>' key, a base material, with the resource ID it's to have</summary>
    internal sealed record Draft(MaterialGraphDocument Document, MaterialGraphDocument.State Graph, Guid ResourceId);

    /// <summary>
    /// What a terrain's layers' materials are, besides what they refer to: <see cref="Drafts"/> of base materials, and <see cref="Substitute"/>, given a
    /// material reference (an entry of the level, a file it imports from, or a substitute's package) and the instance it's the parent of (or null), what
    /// is in its place (null for itself)
    /// </summary>
    internal sealed record TerrainMaterialBuildInputs
    {
        public IReadOnlyDictionary<ExportEntry, Draft> Drafts { get; init; }
        public Func<IEntry, ExportEntry, ExportEntry> Substitute { get; init; }
        /// <summary>
        /// A terrain's properties as an unsaved edit has them (its Layers' highlights and alpha map indices, bEnableSpecular, NormalMapLayer), or null for
        /// its export's. An edit that changes which materials it weights (its layers' order, hiding one, or a highlight that merges or splits them) changes
        /// its weights, so it needs <see cref="SectionMasks"/>: without them such a build is refused
        /// </summary>
        public Func<ExportEntry, PropertyCollection> TerrainProperties { get; init; }
        /// <summary>A TerrainMaterial's unsaved edit (its mapping and material), or null for what its export has</summary>
        public Func<ExportEntry, TerrainMaterialDraft> TerrainMaterials { get; init; }
        /// <summary>
        /// A TerrainLayerSetup's Materials as an unsaved edit has them, or null for its export's. Like an edit of a terrain's Layers, one that changes which
        /// materials a terrain weights needs <see cref="SectionMasks"/>
        /// </summary>
        public Func<ExportEntry, IReadOnlyList<TerrainFilteredMaterialSettings>> LayerSetups { get; init; }
        /// <summary>
        /// The entry a terrain's layer's Setup reference is of, as an unsaved edit has it (a new setup, not in the level yet), or null for the level's entry
        /// there; null to read every reference from the level
        /// </summary>
        public Func<ExportEntry, int, IEntry> LayerSetupEntry { get; init; }
        /// <summary>Where the metadata of textures imported from other files is kept between builds, or null to read it each time</summary>
        public ImportedTextureCache ImportedTextures { get; init; }
        /// <summary>A terrain's resources (its binary's CachedTerrainMaterials) as they're read already, or null to read its binary for them</summary>
        public Func<ExportEntry, IReadOnlyList<TerrainMaterialResource>> CachedMaterials { get; init; }
        /// <summary>Every resource of the terrains with as many layers as they have, not only those the inputs change</summary>
        public bool AllMasks { get; init; }
        /// <summary>For <see cref="TerrainMaterialBuildScope.LevelPreview"/>: the light-map types the sections are drawn with; null for any</summary>
        public IReadOnlyCollection<ELightMapType> LightMapTypes { get; init; }
        /// <summary>
        /// Whether a terrain with resources to rebuild is left out, given what they'd be built from: each mask to rebuild, what else it's compiled from (a
        /// string), and its layers' base materials as they're built; then the normal map's base material, or null; then the <see cref="LightMapTypes"/>
        /// (a string), or null. Two builds from equal keys build the same. Null to leave none out
        /// </summary>
        public Func<ExportEntry, IReadOnlyList<object>, bool> Skip { get; init; }
        /// <summary>
        /// A terrain's sections' masks with the weights an unsaved edit gives it (painted alpha maps, or its layers changed), or null for its committed
        /// weights'. Its resources are then for these: those it has none for are built (all of them if the edit changes which materials it weights, as
        /// their bits change meaning), and installing the build drops the others, giving those it keeps fresh lighting GUIDs as UE3 does when weights are
        /// made again (ATerrain::UpdateRenderData)
        /// </summary>
        public Func<ExportEntry, IReadOnlySet<ulong>> SectionMasks { get; init; }
        /// <summary>
        /// The game whose layer materials' graphs these are (<see cref="MaterialGraphTranslation"/>): compiled as it compiles what yields nothing
        /// (<see cref="Compiler.IndexNoneGame"/>). Null for the level's own
        /// </summary>
        public MEGame? IndexNoneGame { get; init; }
    }

    private const string StagingPackage = "LEXTerrainMaterialBuild";

    //one resource to build, in a terrain's CachedTerrainMaterials
    private sealed class Mask(ulong bitMask, int numBits, ResolvedLayer[] layers, string key)
    {
        //what it's compiled from besides its layers' base materials
        public string Key { get; } = key;
        public ulong BitMask { get; } = bitMask;
        public int NumBits { get; } = numBits;
        public ResolvedLayer[] Layers { get; } = layers;
        public Guid Id { get; } = Guid.NewGuid();
        public MaterialShaderCompileResult Result { get; set; }
    }

    /// <summary>
    /// A weighted layer as it's built, read when it's staged (the compile reads only this and the mirror): its TerrainMaterial's name and mapping, what
    /// else it's compiled from (<see cref="Key"/>), its material reference (null if it has none), and that reference's base material (null if its chain
    /// ends without one) and resource ID. <see cref="Problem"/> is why its base material can't be found, which matters only if it's rebuilt
    /// </summary>
    private sealed record ResolvedLayer(int Index, Compiler.TerrainWeightedLayerEntry Entry, string Name, Compiler.TerrainMaterialMapping Mapping, string Key,
        IEntry Reference, ExportEntry Base, string Problem)
    {
        public bool HasMaterial => Reference is not null;
        public Guid BaseId { get; init; }
    }

    private sealed class Planned(ExportEntry terrain, string layerKey, bool specular, bool morphing, bool gradients, ResolvedLayer normalMapLayer, List<Mask> masks)
    {
        //its sections' masks with its edited weights, which are what its resources are for once it's installed (and how many weighted layers it has), or null
        public IReadOnlySet<ulong> SectionMasks { get; init; }
        public int NumBits { get; init; }
        public ExportEntry Terrain { get; } = terrain;
        //(read when it's staged, for the compile)
        public string Name { get; } = terrain.ObjectName.Instanced;
        public string Path { get; } = terrain.InstancedFullPath;
        public int UIndex { get; } = terrain.UIndex;
        public string LayerKey { get; } = layerKey;
        public bool Specular { get; } = specular;
        public bool Morphing { get; } = morphing;
        public bool Gradients { get; } = gradients;
        public ResolvedLayer NormalMapLayer { get; } = normalMapLayer;
        public List<Mask> Masks { get; } = masks;
    }

    private readonly IMEPackage level;
    private readonly MEGame game;
    private readonly string levelPath;
    //where the files the level imports from are opened: the caller's, or the build's own
    private readonly PackageCache loaded;
    private readonly bool ownsLoaded;
    //made once there's something to build
    private MirrorPackage mirror;
    private readonly TerrainMaterialBuildScope scope;
    private readonly TerrainMaterialBuildInputs inputs;
    private readonly List<Planned> planned = [];
    //the base materials written into the mirror, by what they're of
    private readonly Dictionary<ExportEntry, ExportEntry> staged = [];
    private Compiler.ResolvedMaterialCompilationInput fallback;
    private IEntry placeholder;
    private IEntry stagingPackage;
    private bool compiled, installed;

    /// <summary>The package it's compiled for, whose terrains it rebuilds</summary>
    public IMEPackage Level => level;
    /// <summary>The terrains it rebuilds resources of</summary>
    public IReadOnlyList<ExportEntry> Terrains => planned.Select(p => p.Terrain).ToList();
    /// <summary>How many resources it rebuilds</summary>
    public int ResourceCount => planned.Sum(p => p.Masks.Count);
    public bool IsEmpty => planned.Count == 0;
    /// <summary>The mirror it's compiled in, which a preview draws from; null for an empty build</summary>
    public IMEPackage Package => mirror?.Package;
    /// <summary>
    /// Once a <see cref="TerrainMaterialBuildScope.LevelPreview"/> build has compiled: each terrain's rebuilt resources by mask, their textures' indices
    /// into <see cref="Package"/>, whose shader cache has their shaders
    /// </summary>
    public IReadOnlyDictionary<ExportEntry, IReadOnlyDictionary<ulong, TerrainMaterialResource>> Preview { get; private set; }

    private TerrainMaterialBuild(IMEPackage level, PackageCache loaded, TerrainMaterialBuildScope scope, TerrainMaterialBuildInputs inputs)
    {
        this.level = level;
        game = level.Game;
        levelPath = level.FilePath;
        ownsLoaded = loaded is null;
        this.loaded = loaded ?? new PackageCache();
        this.scope = scope;
        this.inputs = inputs;
    }

    /// <summary>
    /// Plans and stages a build of <paramref name="terrains"/>' resources, terrains of <paramref name="level"/>, that the inputs change (or all of them:
    /// <see cref="TerrainMaterialBuildInputs.AllMasks"/>): each base material it uses is written into the mirror. Called on the thread that owns
    /// <paramref name="level"/> (and the substitutes' packages). An empty build has nothing to compile. A terrain is refused only if it has something to
    /// rebuild that can't be: its layers can't be read, or a rebuilt layer's base material can't be found or compiled
    /// </summary>
    /// <param name="loaded">Where the files <paramref name="level"/> imports from are kept open between builds, or null to open them for this one</param>
    public static TerrainMaterialBuild Stage(IMEPackage level, IEnumerable<ExportEntry> terrains, TerrainMaterialBuildScope scope,
        TerrainMaterialBuildInputs inputs, PackageCache loaded = null)
    {
        var build = new TerrainMaterialBuild(level, loaded, scope, inputs ?? new());
        try
        {
            foreach (var terrain in terrains)
            {
                var plan = build.Plan(terrain);
                // (one with edited weights has resources to drop, and fresh lighting GUIDs to give, when it's installed)
                if (plan.Masks.Count == 0 && (plan.SectionMasks is null || scope != TerrainMaterialBuildScope.Full)) continue;
                if (plan.Masks.Count > 0 && build.inputs.Skip?.Invoke(terrain, [.. plan.Masks.SelectMany(m => m.Layers.Select(l => (object)l.Base)
                        .Prepend(m.Key).Prepend(m.BitMask)), plan.NormalMapLayer?.Base,
                        build.inputs.LightMapTypes is { } types ? string.Join(",", types.Order()) : null]) == true)
                    continue;
                build.planned.Add(plan);
            }
            if (build.planned.Any(p => p.Masks.Count > 0))
            {
                build.mirror = new MirrorPackage(level, shaderMaps: false, build.loaded);
                foreach (var plan in build.planned) build.StageLayers(plan);
            }
            return build;
        }
        catch
        {
            build.Dispose();
            throw;
        }
    }

    /// <summary>The package's terrains (not their class's defaults or archetypes)</summary>
    public static IEnumerable<ExportEntry> TerrainsOf(IMEPackage package) =>
        package.Exports.Where(e => e.ClassName == "Terrain" && !e.IsDefaultObject && !e.IsArchetype);

    private Planned Plan(ExportEntry terrain)
    {
        if (!terrain.Game.IsLEGame()) throw new NotSupportedException($"{terrain.Game} terrain materials can't be compiled.");
        var committedProperties = terrain.GetProperties();
        var properties = inputs.TerrainProperties?.Invoke(terrain) ?? committedProperties;
        Func<int, IEntry> setupEntry = inputs.LayerSetupEntry is { } layerSetupEntry ? reference => layerSetupEntry(terrain, reference) ?? terrain.FileRef.GetEntry(reference) : null;
        // (whether a setup it weights is drafted: if none is, and its properties aren't, it weights what's committed)
        bool setupDrafted = false;
        var entries = Compiler.EnumerateTerrainWeightedLayers(terrain, ResolveEntry, out var errors, properties,
            inputs.LayerSetups is null ? null : DraftedSetup, setupEntry);
        var sectionMasks = inputs.SectionMasks?.Invoke(terrain);
        // What each layer and the terrain are compiled from, as they're built and as they're committed. Unless its weights are edited, its weighted
        // layers are the same (their weight maps are what's committed)
        var committed = properties == committedProperties && !setupDrafted ? entries
            : Compiler.EnumerateTerrainWeightedLayers(terrain, ResolveEntry, out _, committedProperties);
        bool reweighted = !committed.Select(e => (e.TerrainMaterial, e.Highlighted)).SequenceEqual(entries.Select(e => (e.TerrainMaterial, e.Highlighted)));
        if (reweighted && sectionMasks is null)
            throw new InvalidOperationException($"{terrain.InstancedFullPath}'s edit changes which materials it weights, but its weights weren't made again " +
                "for them, so which materials its sections draw isn't known.");
        var layers = entries.Select(ResolveLayer).ToArray();
        // (a mask's bits mean other layers once they're reweighted: everything is built)
        var changed = layers.Select((layer, i) => reweighted || layer.Key != LayerInputs(committed[i], Compiler.TerrainMaterialMapping.FromExport(committed[i].TerrainMaterial))
            || BaseChanged(layer)).ToArray();
        int normalMapLayer = NormalMapEntry(terrain, properties, entries, inputs.LayerSetups, setupEntry);
        var normal = normalMapLayer < 0 ? null : layers[normalMapLayer];
        int committedNormal = NormalMapEntry(terrain, committedProperties, committed, null, null);
        string terrainKey = TerrainInputs(properties, normalMapLayer, normal?.Key);
        bool terrainChanged = reweighted || terrainKey != TerrainInputs(committedProperties, committedNormal, committedNormal < 0 ? null
                : LayerInputs(committed[committedNormal], Compiler.TerrainMaterialMapping.FromExport(committed[committedNormal].TerrainMaterial)))
            || normal is not null && changed[normalMapLayer];
        bool specular = properties.GetProp<BoolProperty>("bEnableSpecular")?.Value ?? false;
        bool morphing = properties.GetProp<BoolProperty>("bMorphingEnabled")?.Value ?? false;
        bool gradients = properties.GetProp<BoolProperty>("bMorphingGradientsEnabled")?.Value ?? false;
        string layerKey = LayerKeyOf(properties, entries);
        IReadOnlyList<IEntry> DraftedSetup(ExportEntry setup)
        {
            if (inputs.LayerSetups(setup) is not { } draft) return null;
            setupDrafted = true;
            return [.. draft.Select(m => m.TerrainMaterial)];
        }
        Planned Unbuilt() => new(terrain, layerKey, specular, morphing, gradients, null, []) { SectionMasks = sectionMasks, NumBits = layers.Length };
        if (!inputs.AllMasks && !terrainChanged && !changed.Contains(true) && sectionMasks is null) return Unbuilt();
        // (with a layer that can't be read, the others' indices aren't the weight maps')
        if (errors.Count > 0)
            throw new InvalidDataException($"{terrain.InstancedFullPath}'s layers can't be read: {string.Join(" ", errors)}");

        var rebuilt = new List<(ulong BitMask, int NumBits, ResolvedLayer[] Active)>();
        // (one of more layers than the terrain has is never drawn: ATerrain::GetCachedMaterial matches NumBits too)
        var existing = (inputs.CachedMaterials?.Invoke(terrain) ?? terrain.GetBinaryData<Terrain>().CachedTerrainMaterials).Where(r => r.Mask.NumBits == layers.Length).Select(r => r.Mask.BitMask).ToHashSet();
        // (with edited weights, its resources are its sections' masks', those it has none for built too)
        foreach (ulong bitMask in sectionMasks?.Order() ?? (IEnumerable<ulong>)existing)
        {
            var active = layers.Where(l => (bitMask & (1UL << l.Index)) != 0).ToArray();
            if (inputs.AllMasks || terrainChanged || active.Any(l => changed[l.Index]) || !existing.Contains(bitMask)) rebuilt.Add((bitMask, layers.Length, active));
        }
        if (rebuilt.Count == 0) return Unbuilt();
        // What's rebuilt has its base materials' resource IDs (read now: they're the level's), and can't be without them
        var used = rebuilt.SelectMany(m => m.Active).Append(normal).Where(l => l is not null).Select(l => l.Index).ToHashSet();
        foreach (int i in used)
        {
            if (layers[i].Problem is { } problem) throw new InvalidDataException(problem);
            layers[i] = layers[i] with { BaseId = layers[i].Base is { } baseMaterial ? IdOf(baseMaterial) : Guid.Empty };
        }
        var masks = rebuilt.Select(m =>
        {
            var active = m.Active.Select(l => layers[l.Index]).ToArray();
            return new Mask(m.BitMask, m.NumBits, active, string.Join("|", active.Select(l => l.Key).Prepend(terrainKey)));
        }).ToList();
        return new(terrain, layerKey, specular, morphing, gradients, normal is null ? null : layers[normalMapLayer], masks)
        {
            SectionMasks = sectionMasks, NumBits = layers.Length
        };
    }

    //what of the terrain its resources are compiled from, besides its layers' materials: its weighted layers, and the properties the compile reads
    private static string LayerKeyOf(PropertyCollection properties, IEnumerable<Compiler.TerrainWeightedLayerEntry> entries) =>
        string.Join("|", entries.Select(e => $"{e.TerrainMaterial.InstancedFullPath}:{e.Highlighted}").Append(string.Join(",",
            properties.GetProp<IntProperty>("NormalMapLayer")?.Value ?? -1, properties.GetProp<BoolProperty>("bEnableSpecular")?.Value ?? false,
            properties.GetProp<BoolProperty>("bMorphingEnabled")?.Value ?? false, properties.GetProp<BoolProperty>("bMorphingGradientsEnabled")?.Value ?? false)));

    //what a weighted layer's resources are compiled from besides its base material: its highlight and its mapping
    private static string LayerInputs(Compiler.TerrainWeightedLayerEntry entry, Compiler.TerrainMaterialMapping mapping)
    {
        var m = mapping.LocalToMapping;
        return FormattableString.Invariant($"{entry.Highlighted}:{entry.HighlightColor.R:R},{entry.HighlightColor.G:R},{entry.HighlightColor.B:R}:{mapping.MappingType}:")
            + FormattableString.Invariant($"{m.M11:R},{m.M12:R},{m.M13:R},{m.M21:R},{m.M22:R},{m.M23:R},{m.M31:R},{m.M32:R},{m.M33:R},{m.M41:R},{m.M42:R},{m.M43:R}");
    }

    //what all of a terrain's resources are compiled from besides its layers: its specular and morphing, and its normal map's weighted layer and that layer's
    //inputs
    private static string TerrainInputs(PropertyCollection properties, int normalMapLayer, string normalInputs) =>
        string.Join(",", properties.GetProp<BoolProperty>("bEnableSpecular")?.Value ?? false, properties.GetProp<BoolProperty>("bMorphingEnabled")?.Value ?? false,
            properties.GetProp<BoolProperty>("bMorphingGradientsEnabled")?.Value ?? false, normalMapLayer, normalInputs ?? "");

    /// <summary>
    /// The weighted layer whose material's normal every resource compiles in place of its layers' (FTerrainMaterialResource's MP_Normal, UE3's
    /// UnTerrainRender.cpp): NormalMapLayer is an index into the terrain's Layers, whose setup's first material is the first weighted layer of that
    /// TerrainMaterial, whatever its highlight. -1 if there's none (no NormalMapLayer, or one out of range, without a setup or material, or whose material
    /// isn't weighted), which compiles the layers' own normals. A setup's Materials are <paramref name="setupMaterials"/>' draft of them, if it has one
    /// </summary>
    private int NormalMapEntry(ExportEntry terrain, PropertyCollection properties, IReadOnlyList<Compiler.TerrainWeightedLayerEntry> entries,
        Func<ExportEntry, IReadOnlyList<TerrainFilteredMaterialSettings>> setupMaterials, Func<int, IEntry> setupEntry)
    {
        int index = properties.GetProp<IntProperty>("NormalMapLayer")?.Value ?? -1;
        var layers = properties.GetProp<ArrayProperty<StructProperty>>("Layers");
        if (index < 0 || layers is null || index >= layers.Count
            || layers[index].GetProp<ObjectProperty>("Setup") is not { Value: not 0 } setupReference
            || (setupEntry ?? terrain.FileRef.GetEntry)(setupReference.Value) is not { } layerSetup || ResolveEntry(layerSetup) is not { } setup
            || (setupMaterials?.Invoke(setup) ?? TerrainWeightMaps.TerrainLayerSetupMaterials(setup)) is not { Count: > 0 } materials
            || materials[0].TerrainMaterial is not { } materialEntry || ResolveEntry(materialEntry) is not { } terrainMaterial)
            return -1;
        for (int i = 0; i < entries.Count; i++)
            if (entries[i].TerrainMaterial == terrainMaterial) return i;
        return -1;
    }

    //a terrain material's material reference as it's committed; null for none
    private static IEntry CommittedMaterialOf(ExportEntry terrainMaterial) =>
        terrainMaterial.GetProperty<ObjectProperty>("Material") is { Value: not 0 } reference ? terrainMaterial.FileRef.GetEntry(reference.Value) : null;

    // FTerrainMaterialResource::PreSave: each layer with a material, in order, gives its base material's resource ID (zero if it has none)

    //a base material's resource ID as it's built: its draft's, or its own
    private Guid IdOf(ExportEntry baseMaterial) => inputs.Drafts?.TryGetValue(baseMaterial, out var draft) == true ? draft.ResourceId
        : baseMaterial.GetBinaryData<Material>()?.SM3MaterialResource?.ID ?? Guid.Empty;

    //an entry of the level or a file it imports from, as an export (null if it can't be found)
    private ExportEntry ResolveEntry(IEntry entry) => entry as ExportEntry ?? EntryImporter.ResolveImport((ImportEntry)entry, loaded);

    //a weighted layer as it's built: its unsaved edit's mapping and material, or its export's, and that material in the build
    private ResolvedLayer ResolveLayer(Compiler.TerrainWeightedLayerEntry entry, int index)
    {
        var tm = entry.TerrainMaterial;
        var draft = inputs.TerrainMaterials?.Invoke(tm);
        var mapping = draft?.Mapping ?? Compiler.TerrainMaterialMapping.FromExport(tm);
        var reference = draft is not null ? draft.Material : CommittedMaterialOf(tm);
        string problem = null;
        var baseMaterial = reference is null ? null : BaseOf(reference, tm.InstancedFullPath, substituted: true, out problem);
        return new(index, entry, tm.ObjectName.Instanced, mapping, LayerInputs(entry, mapping), reference, baseMaterial, problem);
    }

    //whether a layer's base material, as it's built, isn't what it's committed as (or is a draft of that)
    private bool BaseChanged(ResolvedLayer layer)
    {
        var reference = CommittedMaterialOf(layer.Entry.TerrainMaterial);
        if (reference is null || !layer.HasMaterial) return (reference is null) == layer.HasMaterial;
        var committedBase = BaseOf(reference, layer.Entry.TerrainMaterial.InstancedFullPath, substituted: false, out string problem);
        // (one that can't be found either way is unchanged if it's the same reference)
        if (problem is not null || layer.Problem is not null) return problem is null || layer.Problem is null || reference != layer.Reference;
        return committedBase != layer.Base || layer.Base is not null && inputs.Drafts?.ContainsKey(layer.Base) == true;
    }

    // UMaterialInstance::GetMaterial: the parent chain's base Material, as the build has it (substituted) or as committed. An instance's static
    // parameters are ignored: terrain compiles the base's resource. Null if the chain ends without one (the game draws it with DefaultMaterial), or if a
    // material in it can't be found (problem says why)
    private ExportEntry BaseOf(IEntry reference, string user, bool substituted, out string problem)
    {
        problem = null;
        var visited = new HashSet<ExportEntry>();
        ExportEntry child = null;
        while (reference is not null)
        {
            var material = substituted ? Resolve(reference, child) : ResolveEntry(reference);
            if (material is null) problem = $"{reference.InstancedFullPath}, a material {user} uses, can't be found.";
            else if (!visited.Add(material)) problem = $"{material.InstancedFullPath}'s parents loop.";
            else if (material.IsA("Material")) return material;
            else if (!material.IsA("MaterialInstance")) problem = $"{material.InstancedFullPath}, a material {user} uses, is a {material.ClassName}.";
            if (problem is not null) return null;
            child = material;
            reference = material.GetProperty<ObjectProperty>("Parent") is { Value: not 0 } parent ? material.FileRef.GetEntry(parent.Value) : null;
        }
        return null;
    }

    //what a material reference is in the build: its substitute, or the level's object (or its import's). One of a substitute's package (an instance's
    //parent) is to what the level has at its path, as committing it makes it, if the level has one
    private ExportEntry Resolve(IEntry reference, ExportEntry child)
    {
        if (reference.FileRef != level && !IsLoaded(reference.FileRef) &&
            level.FindEntry(reference.InstancedFullPath, reference.ClassName) is { } own) reference = own;
        return inputs.Substitute?.Invoke(reference, child) ?? ResolveEntry(reference);
    }

    private bool IsLoaded(IMEPackage file) => loaded.Cache.TryGetValue(file.FilePath, out var opened) && opened == file;

    private void StageLayers(Planned plan)
    {
        foreach (var layer in plan.Masks.SelectMany(m => m.Layers).Append(plan.NormalMapLayer).Where(l => l?.Base is not null).Distinct())
            StageBase(layer.Base, $"{plan.Terrain.InstancedFullPath}'s layer {layer.Name}");
        if (plan.Masks.Any(m => m.Layers.Length > 1))
            placeholder ??= mirror.Package.GetEntryOrAddImport("EngineMaterials.WeightMapPlaceholderTexture", "Texture2D", "Engine");
        // (UE3 compiles a terrain material without a base material as DefaultMaterial: the normal map's too)
        if ((plan.Masks.Any(m => m.Layers.Length == 0 || m.Layers.Any(l => l.Base is null)) || plan.NormalMapLayer is { Base: null }) && fallback is null)
        {
            var import = mirror.Package.GetEntryOrAddImport("EngineMaterials.DefaultMaterial", "Material", "Engine") as ImportEntry;
            var defaultMaterial = (import is null ? null : EntryImporter.ResolveImport(import, loaded))
                ?? throw new InvalidDataException("EngineMaterials.DefaultMaterial, which a layer without a material is drawn with, can't be found.");
            fallback = new(StageBase(defaultMaterial, $"{plan.Terrain.InstancedFullPath}'s layers without a material"));
        }
    }

    //base material's graph, written into the mirror (a draft's, or its own or the game's archived one): what the terrain's resource compiles
    //(user: what of a terrain is compiled with it, which an error names)
    private ExportEntry StageBase(ExportEntry baseMaterial, string user)
    {
        if (staged.TryGetValue(baseMaterial, out var written)) return written;
        stagingPackage ??= mirror.Package.CreatePackageExport(StagingPackage);
        var name = new NameReference(baseMaterial.ObjectName.Name, staged.Count + 1);
        if (inputs.Drafts?.TryGetValue(baseMaterial, out var draft) == true)
            written = draft.Document.WriteGraphInto(mirror, draft.Graph, stagingPackage, name, false, out _);
        else if (baseMaterial.FileRef == level || IsLoaded(baseMaterial.FileRef))
        {
            using var document = new MaterialGraphDocument(baseMaterial);
            if (!document.GraphAvailable)
                throw new InvalidDataException($"{baseMaterial.InstancedFullPath}'s expressions were stripped when it was cooked, and it isn't one of the game's archived materials, so {user}, which uses it, can't be compiled.");
            written = document.WriteGraphInto(mirror, document.Snapshot(), stagingPackage, name, false, out _);
        }
        else
        {
            // A substitute (an uncommitted material, or a preview of one) has its graph, in a package at the level's path whose imports are the level's
            using var edit = PackageEditScope.Begin(mirror.Package);
            written = AssetPorting.Port(baseMaterial, mirror.Package, loaded, stagingPackage, keepImports: true);
            written.ObjectName = name;
            edit.Complete();
        }
        staged.Add(baseMaterial, written);
        return written;
    }

    /// <summary>
    /// Compiles what was staged. Run on another thread: it reads only what was read when it was staged, and the mirror (which a preview's shaders are
    /// written to)
    /// </summary>
    public async Task CompileAsync(IProgress<string> progress, CancellationToken token)
    {
        if (compiled) throw new InvalidOperationException("This build was already compiled.");
        token.ThrowIfCancellationRequested();
        if (ResourceCount == 0)
        {
            compiled = true;
            if (scope == TerrainMaterialBuildScope.LevelPreview) Preview = new Dictionary<ExportEntry, IReadOnlyDictionary<ulong, TerrainMaterialResource>>();
            return;
        }
        var shaderDirectory = MaterialShaderBuilds.FindShaderDirectory(game)
            ?? throw new DirectoryNotFoundException($"Set LEX's {game} installation path to compile terrain materials.");
        var snapshot = LE3ShaderSourceSnapshot.FromDirectory(shaderDirectory, 1252);
        using var assets = new CompilationAssets(Package, levelPath, inputs.ImportedTextures);
        var compiler = new MaterialShaderCompilationService(new() { Enabled = true });
        bool preview = scope == TerrainMaterialBuildScope.LevelPreview;
        var lightMapTypes = inputs.LightMapTypes;
        int count = ResourceCount, done = 0;
        foreach (var plan in planned)
        {
            foreach (var mask in plan.Masks)
            {
                token.ThrowIfCancellationRequested();
                string label = $"Compiling {plan.Name}'s layers ({++done}/{count})";
                progress?.Report($"{label}…");
                var input = new Compiler.ResolvedTerrainCompilationInput(game, new TerrainMaterialMask { NumBits = mask.NumBits, BitMask = mask.BitMask },
                    mask.Layers.Select(ToInput).ToArray(), plan.Specular, plan.Morphing, plan.Gradients, mask.Layers.Length > 1 ? placeholder : null, fallback,
                    ToInput(plan.NormalMapLayer));
                var result = await compiler.CompileMaterialAsync(new()
                {
                    TerrainInput = input,
                    ResourceId = mask.Id,
                    IndexNoneGame = inputs.IndexNoneGame,
                    SourceProvider = () => snapshot,
                    GetTextureMetadata = assets.GetTextureMetadata,
                    GetFontTexturePages = assets.GetFontPages,
                    ResolveDefaultObject = assets.GetDefaultObject,
                    SelectPlanJobs = preview ? _ => target => MaterialRenderProxy.IsLevelEditorTerrainShader(target.ShaderTypeName, target.VertexFactoryTypeName, lightMapTypes) : null
                }, new CompileProgress(p => progress?.Report($"{label} · {p.CompletedJobs}/{p.SelectedJobs} shaders")), token);
                token.ThrowIfCancellationRequested();
                if (result.Outcome != MaterialShaderCompileOutcome.SucceededFragment || !preview && (!result.IsCompleteShaderSet || result.IsZeroJobPlan))
                {
                    string errors = result.Errors.Count == 0 ? "the compiler did not produce a complete, nonempty shader set." : string.Join(Environment.NewLine, result.Errors);
                    throw new InvalidDataException($"{plan.Path}'s layers {input.FriendlyName["TerrainMaterialResource:".Length..]} didn't compile: {errors}");
                }
                mask.Result = result;
            }
        }
        compiled = true;
        if (preview)
        {
            Preview = InstallPreview();
            // (a preview is kept while it's drawn, which needs only what's installed)
            foreach (var mask in planned.SelectMany(p => p.Masks)) mask.Result = null;
        }

        Compiler.ResolvedTerrainLayer ToInput(ResolvedLayer layer) => layer is null ? null : new(layer.Index, layer.Name, layer.Mapping,
            layer.Base is null ? null : new(staged[layer.Base]),
            layer.Entry.Highlighted, layer.Entry.HighlightColor, layer.HasMaterial ? layer.BaseId : null);
    }

    //the resources, with the mirror's indices, and their shaders in its cache
    private Dictionary<ExportEntry, IReadOnlyDictionary<ulong, TerrainMaterialResource>> InstallPreview()
    {
        var (cacheExport, cache) = MaterialShaderBuilds.ShaderCacheOf(Package);
        var preview = new Dictionary<ExportEntry, IReadOnlyDictionary<ulong, TerrainMaterialResource>>();
        foreach (var plan in planned)
            preview[plan.Terrain] = plan.Masks.ToDictionary(m => m.BitMask, m => Resource(m, cache, Package, plan.UIndex, entry => entry.UIndex));
        cacheExport.WriteBinary(cache);
        return preview;
    }

    /// <summary>
    /// Writes the rebuilt resources to their terrains in <paramref name="level"/>, the package it was compiled for, and their shaders to its shader cache,
    /// inside the caller's edit of it. What the resources' textures are in the mirror is found in the level by path (<see cref="MirrorPackage.CounterpartOrImport"/>).
    /// The maps they replace stay in the cache until it's compacted (<see cref="ShaderCacheManipulator.CompactSeekFreeShaderCaches"/>). Called on its thread, once
    /// </summary>
    public void Install(IMEPackage level)
    {
        if (scope != TerrainMaterialBuildScope.Full) throw new InvalidOperationException("A preview build has only the preview's shaders, and can't be installed.");
        if (!compiled) throw new InvalidOperationException("The build hasn't been compiled.");
        if (installed) throw new InvalidOperationException("This build was already installed.");
        if (level != Level) throw new ArgumentException("A build is installed in the package it was compiled for.", nameof(level));
        if (IsEmpty) return;
        // (sculpting or moving it changes nothing its resources are made from: what it weights is checked when it's planned. What else they're compiled
        // from, its layers' mappings and highlights and its own values, is what the package has now, which a commit has written its edits of)
        foreach (var plan in planned)
        {
            var properties = plan.Terrain.GetProperties();
            var entries = Compiler.EnumerateTerrainWeightedLayers(plan.Terrain, ResolveEntry, out _);
            bool layersChanged = plan.Terrain.FileRef != level || LayerKeyOf(properties, entries) != plan.LayerKey;
            if (!layersChanged && plan.Masks.Count > 0)
            {
                int normal = NormalMapEntry(plan.Terrain, properties, entries, null, null);
                string terrainKey = TerrainInputs(properties, normal, normal < 0 ? null : LayerKeyNow(normal));
                layersChanged = plan.Masks.Any(m => m.Key != string.Join("|", m.Layers.Select(l => LayerKeyNow(l.Index)).Prepend(terrainKey)));
            }
            if (layersChanged)
                throw new InvalidOperationException($"{plan.Terrain.InstancedFullPath}'s layers changed while they compiled. Rebuild its terrain shaders.");

            string LayerKeyNow(int i) => LayerInputs(entries[i], Compiler.TerrainMaterialMapping.FromExport(entries[i].TerrainMaterial));
        }
        var (cacheExport, cache) = MaterialShaderBuilds.ShaderCacheOf(level);
        foreach (var plan in planned)
        {
            var binary = plan.Terrain.GetBinaryData<Terrain>();
            var resources = plan.Masks.Select(mask => Resource(mask, cache, level, plan.Terrain.UIndex, entry => (mirror.CounterpartOrImport(entry)
                ?? throw new InvalidDataException($"{entry.InstancedFullPath}, which {plan.Terrain.ObjectName.Instanced}'s layers use, isn't in {Path.GetFileName(level.FilePath)}.")).UIndex)).ToList();
            if (plan.SectionMasks is { } sectionMasks)
            {
                // Its resources are its sections' masks': those it keeps, of the masks not rebuilt, and the rebuilt ones. (The others' shaders go with the
                // compaction that follows the install)
                var kept = binary.CachedTerrainMaterials.Where(r => r.Mask.NumBits == plan.NumBits && sectionMasks.Contains(r.Mask.BitMask)
                    && resources.All(n => n.Mask.BitMask != r.Mask.BitMask)).DistinctBy(r => r.Mask.BitMask).ToList();
                foreach (var resource in kept) resource.LightingGuid = Guid.NewGuid();
                binary.CachedTerrainMaterials = [.. kept, .. resources];
            }
            else
            {
                foreach (var resource in resources)
                    for (int i = 0; i < binary.CachedTerrainMaterials.Length; i++)
                        if (binary.CachedTerrainMaterials[i].Mask.BitMask == resource.Mask.BitMask && binary.CachedTerrainMaterials[i].Mask.NumBits == resource.Mask.NumBits)
                            binary.CachedTerrainMaterials[i] = resource;
            }
            plan.Terrain.WriteBinary(binary);
        }
        cacheExport.WriteBinary(cache);
        installed = true;
    }

    /// <summary>
    /// Installs it in <paramref name="level"/> (<see cref="Install"/>), then drops the shader maps nothing in it uses, all or nothing: what the Package
    /// Editor and the material editor apply. Called on its thread, once
    /// </summary>
    public void Apply(IMEPackage level)
    {
        using var edit = PackageEditScope.Begin(level);
        Install(level);
        ShaderCacheManipulator.CompactSeekFreeShaderCaches(level, localOnly: true);
        edit.Complete();
    }

    //mask's resource, its shaders merged into cache (a package's, whose indices place gives its textures', which are the mirror's), for terrain (its index there)
    private TerrainMaterialResource Resource(Mask mask, ShaderCache cache, IMEPackage package, int terrain, Func<IEntry, int> place)
    {
        var fragment = mask.Result.Fragment;
        MaterialShaderBuilds.MergeFragment(cache, fragment.Cache, (StaticParameterSet)mask.Id, mask.Id, package.Game);
        // (terrain is compiled without its export, so the translation's texture slots are unresolved: its entries are the mirror's)
        var textures = fragment.UniformExpressionTextureEntries.Select(entry => entry?.FileRef == Package ? place(entry)
            : throw new InvalidDataException($"A compiled texture reference ({entry?.InstancedFullPath ?? "none"}) isn't the build's.")).ToArray();
        return MaterialResourceBuilder.BuildTerrain(mask.Result.Translation, mask.Id, terrain, textures);
    }

    public void Dispose()
    {
        mirror?.Dispose();
        if (ownsLoaded) loaded.Dispose();
    }
}
