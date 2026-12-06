using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using LegendaryExplorer.Tools.LevelEditor;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorer.Tools.MaterialShaderCompilation;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Shaders;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.Collections;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Compiler = LegendaryExplorerCore.Shaders.MaterialShaderCompiler;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>What a <see cref="MaterialGraphBuild"/> compiles</summary>
internal enum MaterialGraphBuildScope
{
    /// <summary>Only the shaders the editor's preview draws with (<see cref="LegendaryExplorer.Tools.LevelEditor.Scene3D.MaterialRenderProxy.IsAssetPreviewShader"/>),
    /// a small part of the material's: fast enough to recompile on each edit. It can't be applied</summary>
    Preview,
    /// <summary>
    /// Only the shaders a level's meshes, decals and lights are drawn with in the Level Editor (<see cref="LegendaryExplorer.Tools.LevelEditor.Scene3D.MaterialRenderProxy.IsLevelEditorShader"/>):
    /// what a preview of an edit drawn in a level compiles, a part of the material's. It can't be applied
    /// </summary>
    LevelPreview,
    /// <summary>The material's complete shader set</summary>
    Material,
    /// <summary>The material's, and those of the package's static-permutation instances of it, when it's rebuilt in place</summary>
    MaterialAndInstances
}

internal static class MaterialGraphBuildScopes
{
    /// <summary>Whether a build of <paramref name="scope"/> compiles only some of the material's shaders, which can't be applied</summary>
    public static bool IsPreview(this MaterialGraphBuildScope scope) => scope is MaterialGraphBuildScope.Preview or MaterialGraphBuildScope.LevelPreview;

    /// <summary>Which of the material's shaders a build of <paramref name="scope"/> compiles, or null for all of them</summary>
    public static Func<Compiler.ShaderCompilePlan, Func<Compiler.ShaderCompileTarget, bool>> SelectJobs(MaterialGraphBuildScope scope) => scope switch
    {
        MaterialGraphBuildScope.Preview => plan =>
        {
            string meshFactory = MaterialRenderProxy.SelectMeshVertexFactory(plan.Jobs.Select(job => (job.Target.ShaderTypeName, job.Target.VertexFactoryTypeName)));
            return target => MaterialRenderProxy.IsAssetPreviewShader(target.ShaderTypeName, target.VertexFactoryTypeName, meshFactory);
        },
        MaterialGraphBuildScope.LevelPreview => plan =>
        {
            string meshFactory = MaterialRenderProxy.SelectMeshVertexFactory(plan.Jobs.Select(job => (job.Target.ShaderTypeName, job.Target.VertexFactoryTypeName)));
            return target => MaterialRenderProxy.IsLevelEditorShader(target.ShaderTypeName, target.VertexFactoryTypeName, meshFactory);
        },
        _ => null
    };
}

/// <summary>
/// A compile of a draft (a material's graph, or an instance's parameters), made in a mirror of its package (<see cref="MirrorPackage"/>) that holds what
/// the draft uses, which it previews from. Applying it commits the draft to the package, as the Level Editor commits: the draft is written there, and
/// the compiled shaders are installed for what it wrote
/// </summary>
internal sealed partial class MaterialGraphBuild : IDisposable
{
    private readonly MaterialGraphDocument document;
    private readonly MaterialGraphDocument.State graph;
    private readonly string newName;
    private readonly MaterialGraphBuildScope scope;
    private readonly MirrorPackage mirror;
    private readonly List<CompiledResource> resources = [];
    //the mirror's copies of the package's instances this recompiles
    private readonly List<ExportEntry> instanceCopies = [];
    //the base graph an instance's static permutation is compiled from, as a material of its own in the mirror, if it was written when staging
    private ExportEntry instanceGraph;
    private IReadOnlyDictionary<int, int> nodeIds = new Dictionary<int, int>();
    private bool applied;

    private sealed record CompiledResource(int ExportIndex, Guid Id, StaticParameterSet Key,
        MaterialShaderCompileResult Result, int[] InstanceTextures = null, int[] UniformTextures = null);

    /// <summary>The mirror it's compiled in, which its preview draws from</summary>
    public IMEPackage Package => mirror.Package;
    /// <summary>What it compiled, in <see cref="Package"/></summary>
    public ExportEntry Material { get; private set; }

    private MaterialGraphBuild(MaterialGraphDocument document, MaterialGraphDocument.State graph, string newName, MaterialGraphBuildScope scope,
        MirrorPackage mirror)
    {
        this.document = document;
        this.graph = graph;
        this.newName = newName;
        this.scope = scope;
        this.mirror = mirror;
    }

    /// <summary>
    /// Compiles <paramref name="graph"/>, a draft of <paramref name="document"/>, which was opened from <paramref name="destination"/>. Called on the thread
    /// that owns it, which reads it only to bring what the draft uses into the build's mirror; the compiler, on another thread, sees only the mirror
    /// </summary>
    /// <param name="newName">What a copy is named (<see cref="NewExportPath"/>), or null to apply it in place</param>
    /// <param name="importedTextures">Where the metadata of textures imported from other files is kept between builds, or null to read it each time</param>
    /// <param name="loadedFiles">
    /// Where the files <paramref name="destination"/> imports from (an instance's parents') are kept open between builds, which run one at a time, or
    /// null to open them for this one (<see cref="MirrorPackage.Loaded"/>)
    /// </param>
    public static async Task<MaterialGraphBuild> CompileAsync(IMEPackage destination, MaterialGraphDocument document,
        MaterialGraphDocument.State graph, string newName, MaterialGraphBuildScope scope,
        IProgress<string> progress, CancellationToken token, ImportedTextureCache importedTextures = null, PackageCache loadedFiles = null)
    {
        token.ThrowIfCancellationRequested();
        var shaderDirectory = FindShaderDirectory(destination.Game);
        if (shaderDirectory == null)
            throw new DirectoryNotFoundException($"Set LEX's {destination.Game} installation path to compile materials.");

        // What's brought in is recompiled, so it needs none of its shader maps.
        var build = new MaterialGraphBuild(document, graph, newName, scope, new MirrorPackage(destination, shaderMaps: false, loadedFiles));
        try
        {
            if (document.IsInstance) build.StageInstance(destination);
            else build.StageMaterial(destination);
            await Task.Run(() => build.CompileAsync(shaderDirectory, destination.FilePath, importedTextures, progress, token), token);
            return build;
        }
        catch
        {
            build.Dispose();
            throw;
        }
    }

    internal static string FindShaderDirectory(MEGame game)
    {
        static string ShadersOf(MEGame candidate) =>
            MEDirectories.GetDefaultGamePath(candidate) is { } root && Directory.Exists(Path.Combine(root, "Engine", "Shaders"))
                ? Path.Combine(root, "Engine", "Shaders") : null;
        return ShadersOf(game) ?? (game.IsLEGame3() ? ShadersOf(MEGame.LE3) : null);
    }

    //writes the graph into the mirror, with the package's static-permutation instances of it that an edit in place recompiles
    private void StageMaterial(IMEPackage destination)
    {
        var source = document.HasSource ? destination.GetUExport(document.SourceIndex) : null;
        var (path, ownForcedExport) = newName != null ? document.CopyPath(destination, newName)
            : source != null ? (source.InstancedFullPath, source.ExportFlags.HasFlag(UnrealFlags.EExportFlags.ForcedExport)) : ("NewMaterial", false);
        Material = document.WriteGraphInto(mirror, graph, mirror.ParentFor(path), NameReference.FromInstancedString(path.Split('.')[^1]), ownForcedExport,
            out nodeIds);
        if (scope != MaterialGraphBuildScope.MaterialAndInstances || newName != null || source == null) return;
        BringLocalInstancesOf(destination, source);
    }

    //the package's static-permutation instances of material (one of its exports), which an edit of it in place recompiles
    private void BringLocalInstancesOf(IMEPackage package, ExportEntry material)
    {
        var local = new LocalExports(package);
        foreach (var instance in package.Exports.Where(e => e != material && e.IsA("MaterialInstance") &&
                     e.GetProperty<BoolProperty>("bHasStaticPermutationResource")?.Value == true).ToArray())
            if (GetLocalParentChain(instance, material, local) != null)
                BringInstance(instance);
    }

    private void BringInstance(ExportEntry instance)
    {
        // An instance whose static permutation can't be read can't be recompiled, and porting couldn't copy it.
        try
        {
            if (MaterialInstanceParameters.StaticPermutation(instance) is not { SM3StaticPermutationResource: not null, SM3StaticParameterSet: not null })
                throw new InvalidDataException($"{instance.InstancedFullPath} has an unreadable static permutation.");
        }
        catch (EndOfStreamException e)
        {
            throw new InvalidDataException($"{instance.InstancedFullPath} has an unreadable static permutation.", e);
        }
        instanceCopies.Add((ExportEntry)mirror.Bring(instance));
    }

    private async Task CompileAsync(string shaderDirectory, string destinationFile, ImportedTextureCache importedTextures,
        IProgress<string> progress, CancellationToken token)
    {
        bool preview = scope.IsPreview();
        token.ThrowIfCancellationRequested();
        if (document.IsInstance)
        {
            await CompileInstanceAsync(shaderDirectory, destinationFile, importedTextures, progress, token);
            return;
        }

        var context = Material.GetBinaryData<Material>()?.SM3MaterialResource ?? MaterialResource.Create();
        var snapshot = LE3ShaderSourceSnapshot.FromDirectory(shaderDirectory, 1252);
        using var assets = new CompilationAssets(Package, destinationFile, importedTextures);
        var compiler = new MaterialShaderCompilationService(new() { Enabled = true });
        Guid baseId = Guid.NewGuid();
        var baseResult = await Compile(Material, context, null, baseId);
        var baseKey = (StaticParameterSet)baseId;
        resources.Add(new(Material.UIndex, baseId, baseKey, baseResult));

        var compiled = new Dictionary<StaticParameterSet, (Guid Id, MaterialShaderCompileResult Result)>
        {
            [baseKey] = (baseId, baseResult)
        };
        var inMirror = new LocalExports(Package);
        foreach (var instance in instanceCopies)
        {
            var parents = GetLocalParentChain(instance, Material, inMirror);
            if (parents == null) throw new InvalidDataException($"{instance.InstancedFullPath} isn't an instance of the material in its copy.");
            token.ThrowIfCancellationRequested();

            // (its static permutation, which BringInstance checked the package's could be read)
            var instanceBinary = instance.GetBinaryData<MaterialInstance>();
            var key = GetEffectiveKey(parents, graph, baseId);
            if (!compiled.TryGetValue(key, out var shader))
            {
                var id = Guid.NewGuid();
                shader = (id, await Compile(instance, instanceBinary.SM3StaticPermutationResource, key, id));
                compiled.Add(key, shader);
            }

            int[] textures = GetInstanceTextures(parents, shader.Result.Translation);
            resources.Add(new(instance.UIndex, shader.Id, key, shader.Result, textures));
        }

        token.ThrowIfCancellationRequested();
        Install(Package);

        async Task<MaterialShaderCompileResult> Compile(ExportEntry namedExport, MaterialResource resource,
            StaticParameterSet parameters, Guid id)
        {
            token.ThrowIfCancellationRequested();
            string label = namedExport == Material ? "Compiling material" : $"Compiling {namedExport.ObjectName.Instanced}";
            progress?.Report($"{label}…");
            var result = await compiler.CompileMaterialAsync(new()
            {
                Material = Material,
                Resource = resource,
                ResourceId = id,
                ResolvedStaticParameters = parameters,
                FriendlyName = namedExport.MemoryFullPath,
                SourceProvider = () => snapshot,
                GetTextureMetadata = assets.GetTextureMetadata,
                GetFontTexturePages = assets.GetFontPages,
                ResolveDefaultObject = assets.GetDefaultObject,
                SelectPlanJobs = MaterialGraphBuildScopes.SelectJobs(scope)
            }, new CompileProgress(p => progress?.Report(
                $"{label} · {p.CompletedJobs}/{p.SelectedJobs} shaders")), token);
            token.ThrowIfCancellationRequested();
            // A preview's shaders are never a complete set, and a material the preview can't draw (a decal's) has none of them: the preview says so
            if (result.Outcome != MaterialShaderCompileOutcome.SucceededFragment ||
                !preview && (!result.IsCompleteShaderSet || result.IsZeroJobPlan))
            {
                // Each of a failed translation's errors is the graph's, and may be one expression's. (The graph is the material's, whose name
                // is the user's to know, or a preview's, which it isn't.) An instance's errors are its static permutation's, so they name it
                var translation = result.Phase == MaterialShaderCompilePhase.Translation ? result.Translation : null;
                string prefix = namedExport == Material ? "" : namedExport.InstancedFullPath + ": ";
                MaterialGraphBuildError[] errors = result.Errors.Count == 0 ? [new("The compiler did not produce a complete, nonempty shader set.", null)] :
                    result.Errors.Select((message, i) => new MaterialGraphBuildError(prefix + message,
                        translation?.ErrorExpressions.ElementAtOrDefault(i) is { } expression && nodeIds.TryGetValue(expression.UIndex, out int id)
                            ? id : null)).ToArray();
                throw new MaterialGraphBuildException(errors);
            }
            return result;
        }
    }

    /// <summary>
    /// Commits the draft to <paramref name="destination"/>, the package it was opened from, as a Level Editor commit does, all or nothing: writes it
    /// there, installs the shaders compiled for it, then drops the shader maps nothing in the package uses, and their shaders. Called on its thread, once
    /// </summary>
    public ExportEntry Apply(IMEPackage destination)
    {
        if (scope.IsPreview()) throw new InvalidOperationException("A preview build has only the preview's shaders, and can't be applied.");
        if (applied) throw new InvalidOperationException("This build was already applied.");
        if (destination != mirror.Level) throw new ArgumentException("A build is applied to the package it was compiled for.", nameof(destination));

        using var edit = PackageEditScope.Begin(destination);
        var written = document.IsInstance ? WriteInstance(destination) : document.WriteGraph(destination, graph, newName);
        // (a path in a package is matched ignoring case)
        if (written.ClassName != Material.ClassName || !written.MemoryFullPath.Equals(Material.MemoryFullPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The compiled material no longer matches what it's applied as.");
        Install(destination, written);
        // Each build installs its shaders under new ids, so the maps it replaced, and their shaders, are dropped here. Those the game's global shader
        // cache also has are kept: the package is left using its own.
        ShaderCacheManipulator.CompactSeekFreeShaderCaches(destination, localOnly: true);
        edit.Complete();
        applied = true;
        return written;
    }

    /// <summary>Installs the compiled shaders in <paramref name="package"/>: the mirror, or the package it mirrors, for <paramref name="written"/>, what the draft was committed as there</summary>
    private void Install(IMEPackage package, ExportEntry written = null)
    {
        // What the compile wrote references in the mirror is found in the package by path (MirrorPackage.Counterpart). An import the compile
        // added (a font's page, a class's default texture) is added there too.
        bool committing = package != Package;
        int InPackage(int index)
        {
            if (!committing) return index;
            var entry = Package.GetEntry(index) ?? throw new InvalidDataException($"Compiled reference {index} is invalid.");
            if (entry == Material) return written.UIndex;
            return (mirror.CounterpartOrImport(entry) ?? throw new InvalidDataException(
                $"{entry.InstancedFullPath}, which the compiled material uses, isn't in {Path.GetFileName(package.FilePath)}.")).UIndex;
        }

        var cacheExport = package.CreateShaderCache();
        if (cacheExport.ClassName != "ShaderCache")
            throw new InvalidDataException("SeekFreeShaderCache is occupied by another export.");
        var cache = cacheExport.GetBinaryData<ShaderCache>();

        foreach (var group in resources.GroupBy(r => r.Key))
        {
            var compiled = group.First();
            var fragment = compiled.Result.Fragment.Cache;
            if (fragment.MaterialShaderMaps.Count != 1 ||
                !fragment.MaterialShaderMaps.TryGetValue(compiled.Key, out var map) ||
                map.ID != compiled.Id || map.StaticParameters != compiled.Key ||
                cache.MaterialShaderMaps.ContainsKey(compiled.Key))
                throw new InvalidDataException("The compiled shader map key is invalid or already in use.");

            var references = map.Shaders.Values.Concat(map.MeshShaderMaps.SelectMany(m => m.Shaders.Values));
            foreach (var reference in references)
                if (reference == null || !fragment.Shaders.TryGetValue(reference.Id, out var shader) ||
                    shader.Guid != reference.Id || shader.ShaderType != reference.ShaderType ||
                    shader.ShaderByteCode is not { Length: > 0 } || cache.Shaders.ContainsKey(reference.Id))
                    throw new InvalidDataException("A compiled shader reference is invalid or already in use.");

            MergeCrcs(fragment.ShaderTypeCRCMap, cache.ShaderTypeCRCMap, package.Game);
            MergeCrcs(fragment.VertexFactoryTypeCRCMap, cache.VertexFactoryTypeCRCMap, package.Game);
            // A shader map refers to no object (its textures are indices into its material's resource's), so it's the same in either package.
            fragment.MergeInto(cache);
        }

        foreach (var compiled in resources)
        {
            int[] textures = (compiled.UniformTextures ?? compiled.Result.Fragment.UniformExpressionTextures).Select(InPackage).ToArray();
            int[] instanceTextures = compiled.InstanceTextures?.Select(InPackage).ToArray();
            var resource = MaterialResourceBuilder.Build(compiled.Result.Translation, compiled.Id, textures, instanceTextures);
            var entryToWrite = package.GetUExport(InPackage(compiled.ExportIndex));
            if (!entryToWrite.IsA("MaterialInstance"))
            {
                var binary = entryToWrite.GetBinaryData<Material>() ?? LegendaryExplorerCore.Unreal.BinaryConverters.Material.Create();
                binary.SM3MaterialResource = resource;
                entryToWrite.WriteBinary(binary);
            }
            else
            {
                var binary = MaterialInstanceParameters.StaticPermutation(entryToWrite) ?? MaterialInstance.Create();
                binary.SM3StaticParameterSet = compiled.Key;
                binary.SM3StaticPermutationResource = resource;
                entryToWrite.WriteProperty(new BoolProperty(true, "bHasStaticPermutationResource"));
                entryToWrite.WriteBinary(binary);
            }
        }

        cacheExport.WriteBinary(cache);
    }

    private static void MergeCrcs(UMultiMap<NameReference, uint> source, UMultiMap<NameReference, uint> target, MEGame game)
    {
        foreach (var pair in source)
        {
            if (!target.TryGetValue(pair.Key, out var existing)) target.Add(pair.Key, pair.Value);
            else if (existing != pair.Value)
                throw new InvalidDataException($"The installed {game} shader sources disagree with the cache CRC for {pair.Key} ({pair.Value:X8} vs {existing:X8}).");
        }
    }

    /// <summary>
    /// <paramref name="instance"/> and its parents up to <paramref name="ancestor"/>, all in its package (<paramref name="local"/>'s), or null if its
    /// parents leave the package before reaching it: those in another file can't be any of the package's descendants
    /// </summary>
    private static List<ExportEntry> GetLocalParentChain(ExportEntry instance, ExportEntry ancestor, LocalExports local)
    {
        var visited = new HashSet<int>();
        var parents = new List<ExportEntry>();
        for (var current = instance; current != null && visited.Add(current.UIndex) && current.IsA("MaterialInstance");)
        {
            parents.Add(current);
            var next = local.Of(current.GetProperty<ObjectProperty>("Parent")?.Value ?? 0);
            if (next == ancestor) return parents;
            current = next;
        }
        return null;
    }

    /// <summary>A package's exports, by reference or by an import of one at the path the game has it in memory</summary>
    private sealed class LocalExports(IMEPackage package)
    {
        //made the first time an import is looked up
        private ILookup<string, ExportEntry> byMemoryPath;

        public ExportEntry Of(int index) => package.GetEntry(index) switch
        {
            ExportEntry export => export,
            ImportEntry import => (byMemoryPath ??= package.Exports.ToLookup(e => e.MemoryFullPath, StringComparer.OrdinalIgnoreCase))[import.InstancedFullPath]
                .FirstOrDefault(e => e.ClassName == import.ClassName),
            _ => null
        };
    }

    private static StaticParameterSet GetEffectiveKey(List<ExportEntry> parents, MaterialGraphDocument.State graph, Guid id)
    {
        var keys = parents.Where(p => p.GetProperty<BoolProperty>("bHasStaticPermutationResource")?.Value == true)
            .Select(p => p.GetBinaryData<MaterialInstance>()?.SM3StaticParameterSet ??
                throw new InvalidDataException($"{p.InstancedFullPath} has an unreadable static parameter set.")).ToArray();
        var names = graph.Nodes.Select(n => n.Properties.GetProp<NameProperty>("ParameterName")?.Value)
            .OfType<NameReference>().ToHashSet();
        return new StaticParameterSet
        {
            BaseMaterialId = id,
            StaticSwitchParameters = keys.SelectMany(k => k.StaticSwitchParameters)
                .Where(p => p.bOverride && names.Contains(p.ParameterName)).DistinctBy(p => p.ParameterName).ToArray(),
            StaticComponentMaskParameters = keys.SelectMany(k => k.StaticComponentMaskParameters)
                .Where(p => p.bOverride && names.Contains(p.ParameterName)).DistinctBy(p => p.ParameterName).ToArray(),
            NormalParameters = keys.SelectMany(k => k.NormalParameters)
                .Where(p => names.Contains(p.ParameterName)).DistinctBy(p => p.ParameterName).ToArray(),
            TerrainWeightParameters = []
        };
    }

    private static int[] GetInstanceTextures(List<ExportEntry> parents, Compiler.TranslationResult translation)
    {
        var textures = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var instance in parents)
            if (instance.GetProperty<ArrayProperty<StructProperty>>("TextureParameterValues") is { } values)
                foreach (var value in values)
                    if (value.GetProp<NameProperty>("ParameterName") is { } parameter &&
                        value.GetProp<ObjectProperty>("ParameterValue")?.Value is int index && index != 0)
                        textures.TryAdd(parameter.Value.Instanced, index);

        return MaterialResourceBuilder.GetInstanceTextureParameterOrder(translation)
            .Select(name => textures.GetValueOrDefault(name)).Where(index => index != 0).ToArray();
    }

    private sealed class CompileProgress(Action<MaterialShaderCompileProgress> report) : IProgress<MaterialShaderCompileProgress>
    {
        public void Report(MaterialShaderCompileProgress value) => report(value);
    }

    /// <param name="stage">The mirror compiled in</param>
    /// <param name="destinationFile">The file it mirrors, whose imports it has: what what's read from other files is kept for</param>
    private sealed class CompilationAssets(IMEPackage stage, string destinationFile, ImportedTextureCache imported) : IDisposable
    {
        private readonly PackageCache headers = new();
        private readonly LocalExports inStage = new(stage);
        private readonly Dictionary<string, TextureMetadataReader> readers = new(StringComparer.OrdinalIgnoreCase);

        public Compiler.TextureCompilationMetadata GetTextureMetadata(IEntry entry)
        {
            var import = entry as ImportEntry;
            var texture = entry as ExportEntry ?? FindInStage(import);
            //only what's read from another file is kept: the stage's own textures are the graph's, which can change between builds
            if (texture == null && import != null)
            {
                if (imported?.Get(destinationFile, import) is { } cached) return cached;
                texture = EntryImporter.ResolveImport(import, headers, "INT", unsafeLoad: true);
            }
            if (texture == null) return null;
            if (texture.FileRef == stage)
                return WithFlipBook(Compiler.TextureCompilationMetadata.FromExport(texture), texture.GetProperties(), texture);
            string file = texture.FileRef.FilePath;
            var written = File.GetLastWriteTimeUtc(file);
            var reader = GetReader(file);
            var metadata = WithFlipBook(reader.Read(texture.InstancedFullPath), ReadProperties(reader, texture), texture);
            if (import != null) imported?.Add(destinationFile, import, file, written, metadata);
            return metadata;
        }

        public IReadOnlyList<IEntry> GetFontPages(IEntry font)
        {
            var entry = Resolve(font);
            if (entry == null) return null;
            var props = entry.FileRef == stage ? entry.GetProperties() : ReadProperties(GetReader(entry.FileRef.FilePath), entry);
            return props.GetProp<ArrayProperty<ObjectProperty>>("Textures")?.Select(p =>
            {
                if (p.Value == 0) return null;
                var texture = entry.FileRef.GetEntry(p.Value) ?? throw new InvalidDataException($"Invalid font texture in {entry.InstancedFullPath}.");
                if (texture.FileRef == stage) return texture;
                string path = texture is ExportEntry export ? export.MemoryFullPath : texture.InstancedFullPath;
                return stage.FindEntry(path, texture.ClassName) ?? stage.Exports.FirstOrDefault(e =>
                           e.ClassName == texture.ClassName && e.MemoryFullPath.Equals(path, StringComparison.OrdinalIgnoreCase))
                       ?? stage.GetEntryOrAddImport(path, texture.ClassName, (texture as ImportEntry)?.PackageFile ?? "Engine");
            }).ToArray();
        }

        /// <summary>The stage's entry for an object a class defaults a reference to: its export or import at that path, or one added</summary>
        public IEntry GetDefaultObject(string path, string className) => stage.FindEntry(path, className) ??
            stage.Exports.FirstOrDefault(e => e.ClassName == className && e.MemoryFullPath.Equals(path, StringComparison.OrdinalIgnoreCase)) ??
            stage.GetEntryOrAddImport(path, className, "Engine");

        private ExportEntry Resolve(IEntry entry) => entry as ExportEntry ?? FindInStage(entry as ImportEntry) ??
            (entry is ImportEntry import ? EntryImporter.ResolveImport(import, headers, "INT", unsafeLoad: true) : null);

        //(an import of the stage's own export, at its path in memory)
        private ExportEntry FindInStage(ImportEntry import) => import == null ? null : inStage.Of(import.UIndex);

        private TextureMetadataReader GetReader(string path)
        {
            if (!readers.TryGetValue(path, out var reader))
            {
                reader = TextureMetadataReader.Open(path);
                readers.Add(path, reader);
            }
            return reader;
        }

        private static PropertyCollection ReadProperties(TextureMetadataReader reader, ExportEntry identity)
        {
            var entry = reader.Package.GetUExport(identity.UIndex);
            using var data = reader.Package.OpenExportDataStream(entry);
            data.Position = entry.GetPropertyStart();
            return PropertyCollection.ReadProps(entry, data, entry.ClassName, entry: entry);
        }

        private static Compiler.TextureCompilationMetadata WithFlipBook(Compiler.TextureCompilationMetadata metadata,
            PropertyCollection properties, ExportEntry texture)
        {
            if (!texture.IsA("TextureFlipBook")) return metadata;
            float Count(string name) => properties.GetProp<Property>(name) switch
            {
                IntProperty i => i.Value,
                ByteProperty b => b.Value,
                FloatProperty f => f.Value,
                _ => 1
            };
            return new(metadata.Dimension, metadata.CompressionSettings, metadata.UnpackMin, metadata.UnpackMax,
                new Vector2(1 / Count("HorizontalImages"), 1 / Count("VerticalImages")));
        }

        public void Dispose()
        {
            foreach (var reader in readers.Values) reader.Dispose();
            headers.Dispose();
        }
    }

    public void Dispose() => mirror.Dispose();
}

/// <param name="NodeId">The graph node it's with, or null for one that isn't any one node's</param>
internal sealed record MaterialGraphBuildError(string Message, int? NodeId);

/// <summary>Why a <see cref="MaterialGraphBuild"/> didn't compile</summary>
internal sealed class MaterialGraphBuildException(IReadOnlyList<MaterialGraphBuildError> errors)
    : Exception(string.Join(Environment.NewLine, errors.Select(error => error.Message)))
{
    public IReadOnlyList<MaterialGraphBuildError> Errors { get; } = errors;
}

/// <summary>
/// The compilation metadata of the textures a material's builds import from other files, kept between builds: reading it opens those files, most of a
/// build's translation time. Keyed by the destination package's file and the import; an entry is read again once the file it came from has changed.
/// Only results are kept: the files aren't held open, so they can still be saved. Thread-safe
/// </summary>
internal sealed class ImportedTextureCache
{
    private readonly Dictionary<(string Destination, string Import, string Class), (string File, DateTime Written, Compiler.TextureCompilationMetadata Metadata)> entries = new();
    private readonly Lock sync = new();

    public Compiler.TextureCompilationMetadata Get(string destination, ImportEntry import)
    {
        lock (sync)
            return entries.TryGetValue(Key(destination, import), out var entry) && File.GetLastWriteTimeUtc(entry.File) == entry.Written ? entry.Metadata : null;
    }

    /// <param name="written">When <paramref name="file"/> was last written, from before <paramref name="metadata"/> was read from it</param>
    public void Add(string destination, ImportEntry import, string file, DateTime written, Compiler.TextureCompilationMetadata metadata)
    {
        lock (sync) entries[Key(destination, import)] = (file, written, metadata);
    }

    private static (string, string, string) Key(string destination, ImportEntry import) =>
        (destination?.ToLowerInvariant(), import.InstancedFullPath.ToLowerInvariant(), import.ClassName);
}

