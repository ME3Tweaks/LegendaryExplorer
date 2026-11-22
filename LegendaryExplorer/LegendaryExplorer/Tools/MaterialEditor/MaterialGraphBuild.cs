using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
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
using Compiler = LegendaryExplorerCore.Shaders.LE3MaterialShaderCompiler;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>What a <see cref="MaterialGraphBuild"/> compiles</summary>
internal enum MaterialGraphBuildScope
{
    /// <summary>Only the shaders the editor's preview draws with (<see cref="LegendaryExplorer.Tools.LevelEditor.Scene3D.MaterialRenderProxy.IsAssetPreviewShader"/>),
    /// a small part of the material's: fast enough to recompile on each edit. It can't be applied</summary>
    Preview,
    /// <summary>The material's complete shader set</summary>
    Material,
    /// <summary>The material's, and those of the package's static-permutation instances of it, when it's rebuilt in place</summary>
    MaterialAndInstances
}

internal sealed partial class MaterialGraphBuild : IDisposable
{
    private readonly MaterialGraphDocument document;
    private readonly MaterialGraphDocument.State graph;
    private readonly string newName;
    //the destination's fingerprint when it was copied, to apply to; null for a preview, which isn't applied
    private readonly byte[] baseline;
    private readonly List<CompiledResource> resources = [];
    private readonly List<IMEPackage> compilationPackages = [];

    private sealed record CompiledResource(int ExportIndex, Guid Id, StaticParameterSet Key,
        MaterialShaderCompileResult Result, int[] InstanceTextures = null, int[] UniformTextures = null);

    public IMEPackage Package { get; }
    public ExportEntry Material { get; private set; }

    private MaterialGraphBuild(MaterialGraphDocument document, MaterialGraphDocument.State graph,
        string newName, byte[] baseline, IMEPackage package)
    {
        this.document = document;
        this.graph = graph;
        this.newName = newName;
        this.baseline = baseline;
        Package = package;
    }

    /// <param name="importedTextures">Where the metadata of textures imported from other files is kept between builds, or null to read it each time</param>
    public static async Task<MaterialGraphBuild> CompileAsync(IMEPackage destination, MaterialGraphDocument document,
        MaterialGraphDocument.State graph, string newName, MaterialGraphBuildScope scope,
        IProgress<string> progress, CancellationToken token, ImportedTextureCache importedTextures = null)
    {
        // Read the editor-owned package on its owning thread. The compiler sees only a private copy.
        using var stream = destination.SaveToStream(false);
        stream.Position = 0;
        byte[] baseline = scope == MaterialGraphBuildScope.Preview ? null : GetFingerprint(stream);
        var stage = MEPackageHandler.OpenMEPackageFromStream(stream, destination.FilePath);
        var build = new MaterialGraphBuild(document, graph, newName, baseline, stage);
        try
        {
            await Task.Run(() => build.CompileAsync(scope, importedTextures, progress, token), token);
            return build;
        }
        catch
        {
            build.Dispose();
            throw;
        }
    }

    private async Task CompileAsync(MaterialGraphBuildScope scope, ImportedTextureCache importedTextures, IProgress<string> progress, CancellationToken token)
    {
        bool preview = scope == MaterialGraphBuildScope.Preview;
        token.ThrowIfCancellationRequested();
        var gameRoot = LE3Directory.DefaultGamePath;
        var shaderDirectory = gameRoot == null ? null : Path.Combine(gameRoot, "Engine", "Shaders");
        if (shaderDirectory == null || !Directory.Exists(shaderDirectory))
            throw new DirectoryNotFoundException("Set LEX's LE3 installation path to compile materials.");

        if (document.IsInstance)
        {
            await CompileInstanceAsync(scope, shaderDirectory, importedTextures, progress, token);
            return;
        }

        Material = document.WriteGraph(Package, graph, newName, out var nodeIds);
        var context = Material.GetBinaryData<Material>()?.SM3MaterialResource ?? MaterialResource.Create();
        var snapshot = LE3ShaderSourceSnapshot.FromDirectory(shaderDirectory, 1252);
        using var assets = new CompilationAssets(Package, importedTextures);
        var compiler = new MaterialShaderCompilationService(new() { Enabled = true });
        Guid baseId = Guid.NewGuid();
        var baseResult = await Compile(Material, context, null, baseId);
        var baseKey = (StaticParameterSet)baseId;
        resources.Add(new(Material.UIndex, baseId, baseKey, baseResult));

        if (scope == MaterialGraphBuildScope.MaterialAndInstances && newName == null)
        {
            var compiled = new Dictionary<StaticParameterSet, (Guid Id, MaterialShaderCompileResult Result)>
            {
                [baseKey] = (baseId, baseResult)
            };
            // Materialize the list before compilation adds any imports.
            foreach (var instance in Package.Exports.Where(e => e.IsA("MaterialInstance") &&
                         e.GetProperty<BoolProperty>("bHasStaticPermutationResource")?.Value == true).ToArray())
            {
                var parents = GetLocalParentChain(instance, Material);
                if (parents == null) continue;
                token.ThrowIfCancellationRequested();

                MaterialInstance instanceBinary;
                try
                {
                    instanceBinary = instance.GetBinaryData<MaterialInstance>();
                }
                catch (EndOfStreamException e)
                {
                    throw new InvalidDataException($"{instance.InstancedFullPath} has an unreadable static permutation.", e);
                }
                if (instanceBinary?.SM3StaticPermutationResource == null || instanceBinary.SM3StaticParameterSet == null)
                    throw new InvalidDataException($"{instance.InstancedFullPath} has an unreadable static permutation.");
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
                FriendlyName = namedExport.InstancedFullPath,
                SourceProvider = () => snapshot,
                GetTextureMetadata = assets.GetTextureMetadata,
                GetFontTexturePages = assets.GetFontPages,
                SelectJobs = preview ? target => MaterialRenderProxy.IsAssetPreviewShader(target.ShaderTypeName, target.VertexFactoryTypeName) : null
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

    public ExportEntry Apply(IMEPackage destination)
    {
        if (baseline == null) throw new InvalidOperationException("A preview build has only the preview's shaders, and can't be applied.");
        using (var snapshot = destination.SaveToStream(false))
            if (!GetFingerprint(snapshot).AsSpan().SequenceEqual(baseline))
                throw new InvalidOperationException("The PCC changed during compilation. Reopen the material editor and retry.");

        using var edit = PackageEditScope.Begin(destination);
        var material = document.IsInstance ? WriteInstance(destination) : document.WriteGraph(destination, graph, newName);
        if (material.UIndex != Material.UIndex)
            throw new InvalidDataException("The compiled material no longer matches its destination export.");
        Install(destination);
        edit.Complete();
        return material;
    }

    private void Install(IMEPackage package)
    {
        // Compilation resolves additional font-page imports on the isolated package. Replay those table
        // entries before writing a resource whose texture indices can point into them.
        if (package != Package)
        {
            foreach (var import in Package.Imports)
            {
                if (package.IsImport(import.UIndex))
                {
                    var existing = package.GetImport(import.UIndex);
                    if (existing.InstancedFullPath != import.InstancedFullPath || existing.ClassName != import.ClassName)
                        throw new InvalidDataException($"The compiled import {import.InstancedFullPath} moved.");
                    continue;
                }
                // Cache creation can append its own class import after all graph and texture imports.
                if (package.GetEntryOrAddImport(import.InstancedFullPath, import.ClassName, import.PackageFile).UIndex != import.UIndex)
                    throw new InvalidDataException($"The compiled import {import.InstancedFullPath} could not be replayed.");
            }
        }

        var cacheExport = package.CreateShaderCache();
        if (cacheExport.ClassName != "ShaderCache")
            throw new InvalidDataException("SeekFreeShaderCache is occupied by another export.");
        // A preview draws only this material, from the private copy, so its cache holds only these shaders: a level's is many MB, to read and rewrite
        // here, and for the preview to read again
        var cache = baseline == null ? ShaderCache.Create() : cacheExport.GetBinaryData<ShaderCache>();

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

            MergeCrcs(fragment.ShaderTypeCRCMap, cache.ShaderTypeCRCMap);
            MergeCrcs(fragment.VertexFactoryTypeCRCMap, cache.VertexFactoryTypeCRCMap);
            fragment.MergeInto(cache);
        }

        foreach (var compiled in resources)
        {
            var textures = compiled.UniformTextures ?? compiled.Result.Fragment.UniformExpressionTextures;
            foreach (int index in textures.Concat(compiled.InstanceTextures ?? []))
            {
                var entry = package.GetEntry(index);
                var compiledEntry = Package.GetEntry(index);
                if (entry == null || compiledEntry == null || entry.ClassName != compiledEntry.ClassName ||
                    entry.InstancedFullPath != compiledEntry.InstancedFullPath)
                    throw new InvalidDataException($"Compiled texture reference {index} is invalid.");
            }

            var resource = LE3MaterialResourceBuilder.Build(compiled.Result.Translation, compiled.Id, textures, compiled.InstanceTextures);
            var entryToWrite = package.GetUExport(compiled.ExportIndex);
            if (!entryToWrite.IsA("MaterialInstance"))
            {
                var binary = entryToWrite.GetBinaryData<Material>() ?? LegendaryExplorerCore.Unreal.BinaryConverters.Material.Create();
                binary.SM3MaterialResource = resource;
                entryToWrite.WriteBinary(binary);
            }
            else
            {
                var binary = entryToWrite.GetBinaryData<MaterialInstance>();
                binary.SM3StaticParameterSet = compiled.Key;
                binary.SM3StaticPermutationResource = resource;
                entryToWrite.WriteProperty(new BoolProperty(true, "bHasStaticPermutationResource"));
                entryToWrite.WriteBinary(binary);
            }
        }

        cacheExport.WriteBinary(cache);
    }

    private static void MergeCrcs(UMultiMap<NameReference, uint> source, UMultiMap<NameReference, uint> target)
    {
        foreach (var pair in source)
        {
            if (!target.TryGetValue(pair.Key, out var existing)) target.Add(pair.Key, pair.Value);
            else if (existing != pair.Value)
                throw new InvalidDataException($"The installed LE3 shader sources disagree with the cache CRC for {pair.Key} ({pair.Value:X8} vs {existing:X8}).");
        }
    }

    private static List<ExportEntry> GetLocalParentChain(ExportEntry instance, ExportEntry material)
    {
        var visited = new HashSet<int>();
        var parents = new List<ExportEntry>();
        var package = instance.FileRef;
        for (var current = instance; current != null && visited.Add(current.UIndex) && current.IsA("MaterialInstance");)
        {
            parents.Add(current);
            int parentIndex = current.GetProperty<ObjectProperty>("Parent")?.Value ?? 0;
            var parent = package.GetEntry(parentIndex);
            var next = parent as ExportEntry;
            if (parent is ImportEntry import)
                next = package.Exports.FirstOrDefault(e => e.ClassName == import.ClassName &&
                    e.MemoryFullPath.Equals(import.InstancedFullPath, StringComparison.OrdinalIgnoreCase));
            if (next == material) return parents;
            current = next;
        }
        return null;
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

        return LE3MaterialResourceBuilder.GetInstanceTextureParameterOrder(translation)
            .Select(name => textures.GetValueOrDefault(name)).Where(index => index != 0).ToArray();
    }

    private static byte[] GetFingerprint(MemoryStream stream)
    {
        stream.Position = 0;
        var hash = SHA256.HashData(stream);
        stream.Position = 0;
        return hash;
    }

    private sealed class CompileProgress(Action<MaterialShaderCompileProgress> report) : IProgress<MaterialShaderCompileProgress>
    {
        public void Report(MaterialShaderCompileProgress value) => report(value);
    }

    private sealed class CompilationAssets(IMEPackage stage, ImportedTextureCache imported) : IDisposable
    {
        private readonly PackageCache headers = new();
        private readonly Dictionary<string, LE3TextureMetadataReader> readers = new(StringComparer.OrdinalIgnoreCase);

        public Compiler.TextureCompilationMetadata GetTextureMetadata(IEntry entry)
        {
            if (entry.IsA("TextureRenderTarget2D") || entry.IsA("TextureMovie"))
                return new(Compiler.TextureDimension.Texture2D);
            var import = entry as ImportEntry;
            var texture = entry as ExportEntry ?? FindInStage(import);
            //only what's read from another file is kept: the stage's own textures are the graph's, which can change between builds
            if (texture == null && import != null)
            {
                if (imported?.Get(stage, import) is { } cached) return cached;
                texture = EntryImporter.ResolveImport(import, headers, "INT", unsafeLoad: true);
            }
            if (texture == null) return null;
            if (texture.FileRef == stage)
                return WithFlipBook(Compiler.TextureCompilationMetadata.FromExport(texture), texture.GetProperties(), texture);
            string file = texture.FileRef.FilePath;
            var written = File.GetLastWriteTimeUtc(file);
            var reader = GetReader(file);
            var metadata = WithFlipBook(reader.Read(texture.InstancedFullPath), ReadProperties(reader, texture), texture);
            if (import != null) imported?.Add(stage, import, file, written, metadata);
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

        private ExportEntry Resolve(IEntry entry) => entry as ExportEntry ?? FindInStage(entry as ImportEntry) ??
            (entry is ImportEntry import ? EntryImporter.ResolveImport(import, headers, "INT", unsafeLoad: true) : null);

        private ExportEntry FindInStage(ImportEntry import) => import == null ? null : stage.Exports.FirstOrDefault(e => e.ClassName == import.ClassName &&
            e.MemoryFullPath.Equals(import.InstancedFullPath, StringComparison.OrdinalIgnoreCase));

        private LE3TextureMetadataReader GetReader(string path)
        {
            if (!readers.TryGetValue(path, out var reader))
            {
                reader = LE3TextureMetadataReader.Open(path);
                readers.Add(path, reader);
            }
            return reader;
        }

        private static PropertyCollection ReadProperties(LE3TextureMetadataReader reader, ExportEntry identity)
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

    public void Dispose()
    {
        foreach (var package in compilationPackages) package.Dispose();
        Package.Dispose();
    }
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

    public Compiler.TextureCompilationMetadata Get(IMEPackage destination, ImportEntry import)
    {
        lock (sync)
            return entries.TryGetValue(Key(destination, import), out var entry) && File.GetLastWriteTimeUtc(entry.File) == entry.Written ? entry.Metadata : null;
    }

    /// <param name="written">When <paramref name="file"/> was last written, from before <paramref name="metadata"/> was read from it</param>
    public void Add(IMEPackage destination, ImportEntry import, string file, DateTime written, Compiler.TextureCompilationMetadata metadata)
    {
        lock (sync) entries[Key(destination, import)] = (file, written, metadata);
    }

    private static (string, string, string) Key(IMEPackage destination, ImportEntry import) =>
        (destination.FilePath?.ToLowerInvariant(), import.InstancedFullPath.ToLowerInvariant(), import.ClassName);
}

