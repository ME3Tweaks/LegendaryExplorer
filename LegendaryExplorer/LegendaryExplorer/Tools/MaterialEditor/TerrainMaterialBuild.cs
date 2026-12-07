using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
/// A resource is rebuilt if its MaterialIds aren't what the game expects of the layers now: for each of its mask's layers that has a material, its base
/// material's resource ID (FTerrainMaterialResource::PostLoad drops the shader map of one that differs, and the section draws with DefaultMaterial).
/// So a layer whose base material changed is rebuilt, and one whose instance only changed parameter values isn't: those apply at render time.
/// Only the masks the terrain has resources for are built, and resources of a mask with more layers than the terrain has are left as they are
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
        /// <summary>Every resource of the terrains with as many layers as they have, not only those whose MaterialIds differ</summary>
        public bool AllMasks { get; init; }
        /// <summary>For <see cref="TerrainMaterialBuildScope.LevelPreview"/>: the light-map types the sections are drawn with; null for any</summary>
        public IReadOnlyCollection<ELightMapType> LightMapTypes { get; init; }
        /// <summary>
        /// Whether a terrain is left out, given what it would be built from: each mask to rebuild, then its layers' base materials as they're built (empty if
        /// none is rebuilt). Two builds from equal keys build the same. Null to leave none out
        /// </summary>
        public Func<ExportEntry, IReadOnlyList<object>, bool> Skip { get; init; }
    }

    private const string StagingPackage = "LEXTerrainMaterialBuild";

    //one resource to build, in a terrain's CachedTerrainMaterials
    private sealed class Mask(ulong bitMask, int numBits, Guid[] materialIds, ResolvedLayer[] layers)
    {
        public ulong BitMask { get; } = bitMask;
        public int NumBits { get; } = numBits;
        public Guid[] MaterialIds { get; } = materialIds;
        public ResolvedLayer[] Layers { get; } = layers;
        public Guid Id { get; } = Guid.NewGuid();
        public MaterialShaderCompileResult Result { get; set; }
    }

    //a weighted layer, with its base material as it's built (null if it has no material) and where that is
    private sealed record ResolvedLayer(int Index, Compiler.TerrainWeightedLayerEntry Entry, ExportEntry Base, bool HasMaterial, Guid BaseId);

    private sealed class Planned(ExportEntry terrain, string layerKey, ResolvedLayer[] layers, ResolvedLayer normalMapLayer, List<Mask> masks)
    {
        public ExportEntry Terrain { get; } = terrain;
        public string LayerKey { get; } = layerKey;
        public ResolvedLayer[] Layers { get; } = layers;
        public ResolvedLayer NormalMapLayer { get; } = normalMapLayer;
        public List<Mask> Masks { get; } = masks;
    }

    private readonly MirrorPackage mirror;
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
    public IMEPackage Level => mirror.Level;
    /// <summary>The terrains it rebuilds resources of</summary>
    public IReadOnlyList<ExportEntry> Terrains => planned.Select(p => p.Terrain).ToList();
    /// <summary>How many resources it rebuilds</summary>
    public int ResourceCount => planned.Sum(p => p.Masks.Count);
    public bool IsEmpty => planned.Count == 0;
    /// <summary>The mirror it's compiled in, which a preview draws from</summary>
    public IMEPackage Package => mirror.Package;
    /// <summary>
    /// Once a <see cref="TerrainMaterialBuildScope.LevelPreview"/> build has compiled: each terrain's rebuilt resources by mask, their textures' indices
    /// into <see cref="Package"/>, whose shader cache has their shaders
    /// </summary>
    public IReadOnlyDictionary<ExportEntry, IReadOnlyDictionary<ulong, TerrainMaterialResource>> Preview { get; private set; }

    private TerrainMaterialBuild(MirrorPackage mirror, TerrainMaterialBuildScope scope, TerrainMaterialBuildInputs inputs)
    {
        this.mirror = mirror;
        this.scope = scope;
        this.inputs = inputs;
    }

    /// <summary>
    /// Plans and stages a build of <paramref name="terrains"/>' resources, terrains of <paramref name="level"/>, whose layers' materials changed (or all of
    /// them: <see cref="TerrainMaterialBuildInputs.AllMasks"/>): each base material it uses is written into the mirror. Called on the thread that owns
    /// <paramref name="level"/> (and the substitutes' packages). An empty build has nothing to compile
    /// </summary>
    /// <param name="loaded">Where the files <paramref name="level"/> imports from are kept open between builds, or null to open them for this one</param>
    public static TerrainMaterialBuild Stage(IMEPackage level, IEnumerable<ExportEntry> terrains, TerrainMaterialBuildScope scope,
        TerrainMaterialBuildInputs inputs, PackageCache loaded = null)
    {
        var build = new TerrainMaterialBuild(new MirrorPackage(level, shaderMaps: false, loaded), scope, inputs ?? new());
        try
        {
            foreach (var terrain in terrains)
            {
                var plan = build.Plan(terrain);
                if (build.inputs.Skip?.Invoke(terrain, [.. plan.Masks.SelectMany(m => m.Layers.Select(l => (object)l.Base).Prepend(m.BitMask))]) == true) continue;
                if (plan.Masks.Count > 0) build.planned.Add(plan);
            }
            foreach (var plan in build.planned) build.StageLayers(plan);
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
        var entries = Compiler.EnumerateTerrainWeightedLayers(terrain, ResolveEntry, out var errors);
        if (errors.Count > 0)
            throw new InvalidDataException($"{terrain.InstancedFullPath}'s layers can't be read: {string.Join(" ", errors)}");
        var layers = entries.Select((entry, i) => ResolveLayer(i, entry)).ToArray();
        var binary = terrain.GetBinaryData<Terrain>();
        int normalMapLayer = terrain.GetProperty<IntProperty>("NormalMapLayer")?.Value ?? -1;
        var masks = new List<Mask>();
        foreach (var resource in binary.CachedTerrainMaterials)
        {
            // (one of more layers than the terrain has is never drawn: ATerrain::GetCachedMaterial matches NumBits too)
            if (resource.Mask.NumBits != layers.Length || masks.Any(m => m.BitMask == resource.Mask.BitMask)) continue;
            var active = layers.Where(l => (resource.Mask.BitMask & (1UL << l.Index)) != 0).ToArray();
            var ids = MaterialIdsOf(active);
            if (inputs.AllMasks || !ids.SequenceEqual(resource.MaterialIds ?? [])) masks.Add(new(resource.Mask.BitMask, resource.Mask.NumBits, ids, active));
        }
        return new(terrain, LayerKeyOf(terrain, entries), layers, normalMapLayer >= 0 && normalMapLayer < layers.Length ? layers[normalMapLayer] : null, masks);
    }

    //what of the terrain its resources are compiled from, besides its layers' materials: its weighted layers, and the properties the compile reads
    private static string LayerKeyOf(ExportEntry terrain, IEnumerable<Compiler.TerrainWeightedLayerEntry> entries)
    {
        var properties = terrain.GetProperties();
        return string.Join("|", entries.Select(e => $"{e.TerrainMaterial.InstancedFullPath}:{e.Highlighted}").Append(string.Join(",",
            properties.GetProp<IntProperty>("NormalMapLayer")?.Value ?? -1, properties.GetProp<BoolProperty>("bEnableSpecular")?.Value ?? false,
            properties.GetProp<BoolProperty>("bMorphingEnabled")?.Value ?? false, properties.GetProp<BoolProperty>("bMorphingGradientsEnabled")?.Value ?? false)));
    }

    // FTerrainMaterialResource::PreSave: each layer with a material, in order, gives its base material's resource ID (zero if it has none)
    private static Guid[] MaterialIdsOf(IEnumerable<ResolvedLayer> layers) => layers.Where(l => l.HasMaterial).Select(l => l.BaseId).ToArray();

    //an entry of the level or a file it imports from, as an export (null if it can't be found)
    private ExportEntry ResolveEntry(IEntry entry) => entry as ExportEntry ?? EntryImporter.ResolveImport((ImportEntry)entry, mirror.Loaded);

    private ResolvedLayer ResolveLayer(int index, Compiler.TerrainWeightedLayerEntry entry)
    {
        var tm = entry.TerrainMaterial;
        if (tm.GetProperty<ObjectProperty>("Material") is not { Value: not 0 } reference) return new(index, entry, null, false, Guid.Empty);
        var baseMaterial = BaseOf(tm.FileRef.GetEntry(reference.Value), tm.InstancedFullPath);
        Guid id = baseMaterial is null ? Guid.Empty
            : inputs.Drafts?.TryGetValue(baseMaterial, out var draft) == true ? draft.ResourceId
            : baseMaterial.GetBinaryData<Material>()?.SM3MaterialResource?.ID ?? Guid.Empty;
        return new(index, entry, baseMaterial, true, id);
    }

    // UMaterialInstance::GetMaterial: the parent chain's base Material. An instance's static parameters are ignored: terrain compiles the base's
    // resource. Null if the chain ends without one (the game draws it with DefaultMaterial)
    private ExportEntry BaseOf(IEntry reference, string user)
    {
        var visited = new HashSet<ExportEntry>();
        ExportEntry child = null;
        while (reference is not null)
        {
            var material = Resolve(reference, child)
                ?? throw new InvalidDataException($"{reference.InstancedFullPath}, a material {user} uses, can't be found.");
            if (!visited.Add(material)) throw new InvalidDataException($"{material.InstancedFullPath}'s parents loop.");
            if (material.IsA("Material")) return material;
            if (!material.IsA("MaterialInstance")) throw new InvalidDataException($"{material.InstancedFullPath}, a material {user} uses, is a {material.ClassName}.");
            child = material;
            reference = material.GetProperty<ObjectProperty>("Parent") is { Value: not 0 } parent ? material.FileRef.GetEntry(parent.Value) : null;
        }
        return null;
    }

    //what a material reference is in the build: its substitute, or the level's object (or its import's). One of a substitute's package (an instance's
    //parent) is to what the level has at its path, as committing it makes it, if the level has one
    private ExportEntry Resolve(IEntry reference, ExportEntry child)
    {
        if (reference.FileRef != mirror.Level && !IsLoaded(reference.FileRef) &&
            mirror.Level.FindEntry(reference.InstancedFullPath, reference.ClassName) is { } own) reference = own;
        return inputs.Substitute?.Invoke(reference, child) ?? ResolveEntry(reference);
    }

    private bool IsLoaded(IMEPackage file) => mirror.Loaded.Cache.TryGetValue(file.FilePath, out var opened) && opened == file;

    private void StageLayers(Planned plan)
    {
        foreach (var layer in plan.Masks.SelectMany(m => m.Layers).Append(plan.NormalMapLayer).Where(l => l?.Base is not null).Distinct())
            StageBase(layer.Base);
        if (plan.Masks.Any(m => m.Layers.Length > 1))
            placeholder ??= mirror.Package.GetEntryOrAddImport("EngineMaterials.WeightMapPlaceholderTexture", "Texture2D", "Engine");
        if (plan.Masks.Any(m => m.Layers.Length == 0 || m.Layers.Any(l => l.Base is null)) && fallback is null)
        {
            var import = mirror.Package.GetEntryOrAddImport("EngineMaterials.DefaultMaterial", "Material", "Engine") as ImportEntry;
            var defaultMaterial = import is null ? null : EntryImporter.ResolveImport(import, mirror.Loaded)
                ?? throw new InvalidDataException("EngineMaterials.DefaultMaterial, which a layer without a material is drawn with, can't be found.");
            fallback = new(StageBase(defaultMaterial));
        }
    }

    //base material's graph, written into the mirror (a draft's, or its own or the game's archived one): what the terrain's resource compiles
    private ExportEntry StageBase(ExportEntry baseMaterial)
    {
        if (staged.TryGetValue(baseMaterial, out var written)) return written;
        stagingPackage ??= mirror.Package.CreatePackageExport(StagingPackage);
        var name = new NameReference(baseMaterial.ObjectName.Name, staged.Count + 1);
        if (inputs.Drafts?.TryGetValue(baseMaterial, out var draft) == true)
            written = draft.Document.WriteGraphInto(mirror, draft.Graph, stagingPackage, name, false, out _);
        else if (baseMaterial.FileRef == mirror.Level || IsLoaded(baseMaterial.FileRef))
        {
            using var document = new MaterialGraphDocument(baseMaterial);
            if (!document.GraphAvailable)
                throw new InvalidDataException($"{baseMaterial.InstancedFullPath}'s expressions were stripped when it was cooked, and it isn't one of the game's archived materials, so terrain using it can't be compiled.");
            written = document.WriteGraphInto(mirror, document.Snapshot(), stagingPackage, name, false, out _);
        }
        else
        {
            // A substitute (an uncommitted material, or a preview of one) has its graph, in a package at the level's path whose imports are the level's
            using var edit = PackageEditScope.Begin(mirror.Package);
            written = AssetPorting.Port(baseMaterial, mirror.Package, mirror.Loaded, stagingPackage, keepImports: true);
            written.ObjectName = name;
            edit.Complete();
        }
        staged.Add(baseMaterial, written);
        return written;
    }

    /// <summary>Compiles what was staged. Run on another thread: it reads only the mirror</summary>
    public async Task CompileAsync(IProgress<string> progress, CancellationToken token)
    {
        if (compiled) throw new InvalidOperationException("This build was already compiled.");
        token.ThrowIfCancellationRequested();
        if (IsEmpty)
        {
            compiled = true;
            return;
        }
        var game = mirror.Level.Game;
        var shaderDirectory = MaterialShaderBuilds.FindShaderDirectory(game)
            ?? throw new DirectoryNotFoundException($"Set LEX's {game} installation path to compile terrain materials.");
        var snapshot = LE3ShaderSourceSnapshot.FromDirectory(shaderDirectory, 1252);
        using var assets = new CompilationAssets(Package, mirror.Level.FilePath, null);
        var compiler = new MaterialShaderCompilationService(new() { Enabled = true });
        bool preview = scope == TerrainMaterialBuildScope.LevelPreview;
        var lightMapTypes = inputs.LightMapTypes;
        int count = ResourceCount, done = 0;
        foreach (var plan in planned)
        {
            var properties = plan.Terrain.GetProperties();
            bool specular = properties.GetProp<BoolProperty>("bEnableSpecular")?.Value ?? false;
            bool morphing = properties.GetProp<BoolProperty>("bMorphingEnabled")?.Value ?? false;
            bool gradients = properties.GetProp<BoolProperty>("bMorphingGradientsEnabled")?.Value ?? false;
            foreach (var mask in plan.Masks)
            {
                token.ThrowIfCancellationRequested();
                string label = $"Compiling {plan.Terrain.ObjectName.Instanced}'s layers ({++done}/{count})";
                progress?.Report($"{label}…");
                var input = new Compiler.ResolvedTerrainCompilationInput(game, new TerrainMaterialMask { NumBits = mask.NumBits, BitMask = mask.BitMask },
                    mask.Layers.Select(ToInput).ToArray(), specular, morphing, gradients, mask.Layers.Length > 1 ? placeholder : null, fallback,
                    ToInput(plan.NormalMapLayer));
                var result = await compiler.CompileMaterialAsync(new()
                {
                    TerrainInput = input,
                    ResourceId = mask.Id,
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
                    throw new InvalidDataException($"{plan.Terrain.InstancedFullPath}'s layers {input.FriendlyName["TerrainMaterialResource:".Length..]} didn't compile: {errors}");
                }
                mask.Result = result;
            }
        }
        compiled = true;
        if (preview) Preview = InstallPreview();

        Compiler.ResolvedTerrainLayer ToInput(ResolvedLayer layer) => layer is null ? null : new(layer.Index, layer.Entry.TerrainMaterial.ObjectName.Instanced,
            Compiler.TerrainMaterialMapping.FromExport(layer.Entry.TerrainMaterial), layer.Base is null ? null : new(staged[layer.Base]),
            layer.Entry.Highlighted, layer.Entry.HighlightColor, layer.HasMaterial ? layer.BaseId : null);
    }

    //the resources, with the mirror's indices, and their shaders in its cache
    private Dictionary<ExportEntry, IReadOnlyDictionary<ulong, TerrainMaterialResource>> InstallPreview()
    {
        var (cacheExport, cache) = MaterialShaderBuilds.ShaderCacheOf(Package);
        var preview = new Dictionary<ExportEntry, IReadOnlyDictionary<ulong, TerrainMaterialResource>>();
        foreach (var plan in planned)
            preview[plan.Terrain] = plan.Masks.ToDictionary(m => m.BitMask, m => Resource(m, cache, Package, plan.Terrain.UIndex, entry => entry.UIndex));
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
        if (level != mirror.Level) throw new ArgumentException("A build is installed in the package it was compiled for.", nameof(level));
        if (IsEmpty) return;
        // (sculpting or moving it changes nothing its resources are made from)
        foreach (var plan in planned)
            if (plan.Terrain.FileRef != level || LayerKeyOf(plan.Terrain, Compiler.EnumerateTerrainWeightedLayers(plan.Terrain, ResolveEntry, out _)) != plan.LayerKey)
                throw new InvalidOperationException($"{plan.Terrain.InstancedFullPath}'s layers changed while they compiled. Rebuild its terrain shaders.");
        var (cacheExport, cache) = MaterialShaderBuilds.ShaderCacheOf(level);
        foreach (var plan in planned)
        {
            var binary = plan.Terrain.GetBinaryData<Terrain>();
            foreach (var mask in plan.Masks)
            {
                var resource = Resource(mask, cache, level, plan.Terrain.UIndex, entry => (mirror.CounterpartOrImport(entry)
                    ?? throw new InvalidDataException($"{entry.InstancedFullPath}, which {plan.Terrain.ObjectName.Instanced}'s layers use, isn't in {Path.GetFileName(level.FilePath)}.")).UIndex);
                for (int i = 0; i < binary.CachedTerrainMaterials.Length; i++)
                    if (binary.CachedTerrainMaterials[i].Mask.BitMask == mask.BitMask && binary.CachedTerrainMaterials[i].Mask.NumBits == mask.NumBits)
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
        return MaterialResourceBuilder.BuildTerrain(mask.Result.Translation, mask.Id, terrain, textures, Guid.NewGuid(), mask.MaterialIds);
    }

    public void Dispose()
    {
        foreach (var plan in planned) foreach (var mask in plan.Masks) mask.Result = null;
        mirror.Dispose();
    }
}
