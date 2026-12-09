using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using LegendaryExplorer.Tools.MaterialShaderCompilation;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Shaders;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using LegendaryExplorerCore.Unreal.Collections;
using Compiler = LegendaryExplorerCore.Shaders.MaterialShaderCompiler;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>What the material builds share: <see cref="MaterialGraphBuild"/>, and <see cref="TerrainMaterialBuild"/></summary>
internal static class MaterialShaderBuilds
{
    /// <summary>The installed game's shader sources (an LE1 or LE2 build may use LE3's), or null if there are none</summary>
    internal static string FindShaderDirectory(MEGame game)
    {
        static string ShadersOf(MEGame candidate) =>
            MEDirectories.GetDefaultGamePath(candidate) is { } root && Directory.Exists(Path.Combine(root, "Engine", "Shaders"))
                ? Path.Combine(root, "Engine", "Shaders") : null;
        return ShadersOf(game) ?? (game.IsLEGame3() ? ShadersOf(MEGame.LE3) : null);
    }

    /// <summary>
    /// Merges <paramref name="fragment"/>, a compile's shader cache, into <paramref name="cache"/>, a package's, checking that it's the one shader map
    /// <paramref name="key"/> (<paramref name="id"/>), with all of its shaders, and that none of them is in the cache already, nor disagrees with its type CRCs
    /// </summary>
    public static void MergeFragment(ShaderCache cache, ShaderCache fragment, StaticParameterSet key, Guid id, MEGame game)
    {
        if (fragment.MaterialShaderMaps.Count != 1 ||
            !fragment.MaterialShaderMaps.TryGetValue(key, out var map) ||
            map.ID != id || map.StaticParameters != key ||
            cache.MaterialShaderMaps.ContainsKey(key))
            throw new InvalidDataException("The compiled shader map key is invalid or already in use.");

        var references = map.Shaders.Values.Concat(map.MeshShaderMaps.SelectMany(m => m.Shaders.Values));
        foreach (var reference in references)
            if (reference == null || !fragment.Shaders.TryGetValue(reference.Id, out var shader) ||
                shader.Guid != reference.Id || shader.ShaderType != reference.ShaderType ||
                shader.ShaderByteCode is not { Length: > 0 } || cache.Shaders.ContainsKey(reference.Id))
                throw new InvalidDataException("A compiled shader reference is invalid or already in use.");

        MergeCrcs(fragment.ShaderTypeCRCMap, cache.ShaderTypeCRCMap, game);
        MergeCrcs(fragment.VertexFactoryTypeCRCMap, cache.VertexFactoryTypeCRCMap, game);
        // A shader map refers to no object (its textures are indices into its material's resource's), so it's the same in either package.
        fragment.MergeInto(cache);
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

    /// <summary>A package's shader cache, made if it hasn't one</summary>
    public static (ExportEntry Export, ShaderCache Cache) ShaderCacheOf(IMEPackage package)
    {
        var export = package.CreateShaderCache();
        if (export.ClassName != "ShaderCache")
            throw new InvalidDataException("SeekFreeShaderCache is occupied by another export.");
        return (export, export.GetBinaryData<ShaderCache>());
    }
}

/// <summary>A package's exports, by reference or by an import of one at the path the game has it in memory</summary>
internal sealed class LocalExports(IMEPackage package)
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

internal sealed class CompileProgress(Action<MaterialShaderCompileProgress> report) : IProgress<MaterialShaderCompileProgress>
{
    public void Report(MaterialShaderCompileProgress value) => report(value);
}

/// <param name="stage">The mirror compiled in</param>
/// <param name="destinationFile">The file it mirrors, whose imports it has: what what's read from other files is kept for</param>
internal sealed class CompilationAssets(IMEPackage stage, string destinationFile, ImportedTextureCache imported) : IDisposable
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

    /// <summary>A texture's metadata, with the scale of a flipbook's images</summary>
    internal static Compiler.TextureCompilationMetadata WithFlipBook(Compiler.TextureCompilationMetadata metadata,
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
            new Vector2(1 / Count("HorizontalImages"), 1 / Count("VerticalImages")), metadata.Format);
    }

    public void Dispose()
    {
        foreach (var reader in readers.Values) reader.Dispose();
        headers.Dispose();
    }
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
