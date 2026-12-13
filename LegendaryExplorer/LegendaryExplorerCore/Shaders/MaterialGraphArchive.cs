using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using LegendaryExplorerCore.UnrealScript;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace LegendaryExplorerCore.Shaders;

/// <summary>
/// Indexed material graphs. Each block contains up to 64 graphs from one source package.
/// All blocks share one Brotli stream and are hydrated into in-memory Unreal packages.
/// </summary>
public sealed class MaterialGraphArchive : IDisposable
{
    private static string IndexName(MEGame game) => game switch
    {
        MEGame.LE1 => "LE1Graphs-v4/index.br",
        MEGame.LE2 => "LE2Graphs-v4/index.br",
        _ => "LE3Graphs-v4/index.br"
    };
    private static string GraphsName(MEGame game) => game switch
    {
        MEGame.LE1 => "LE1Graphs-v4/graphs.br",
        MEGame.LE2 => "LE2Graphs-v4/graphs.br",
        _ => "LE3Graphs-v4/graphs.br"
    };
    private const int GraphsPerBlock = 64;
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly Regex RootHeader = new(@"^Begin Object Class=(Material|DecalMaterial) Name=(\S+)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly ZipArchive archive;
    private readonly Dictionary<string, GraphBlock> graphIndex = new(PathComparer);
    private readonly Dictionary<GraphBlock, int> blockOrdinals = [];
    private readonly Lazy<Dictionary<MaterialGraphColumns.Channel, ArraySegment<byte>>[]> graphs;
    private readonly ConditionalWeakTable<IMEPackage, HashSet<int>> relativeTextureImports = new();

    public sealed record GraphBlock(string SourcePackage, int Number);

    public IReadOnlyList<GraphBlock> Blocks { get; }
    public int MaterialCount => graphIndex.Count;

    /// <summary>Checks the archive's runtime paths without allocating a graph package.</summary>
    public bool ContainsMaterialPath(string memoryFullPath) => graphIndex.ContainsKey(memoryFullPath);

    /// <summary>Decompresses the shared graph data ahead of the first material selection.</summary>
    public void Preload() => _ = graphs.Value;

    public MEGame Game;
    public MaterialGraphArchive(MEGame game) : this(game, LegendaryExplorerCoreUtilities.LoadEmbeddedFile(
        game switch
        {
            MEGame.LE1 => "LE1MaterialGraphArchive.zip",
            MEGame.LE2 => "LE2MaterialGraphArchive.zip",
            _ when game.IsLEGame3() => "LE3MaterialGraphArchive.zip",
            _ => throw new ArgumentException("Material graph archives are only supported for LE1, LE2, LE3 and LMP right now.", nameof(game))
        })){}

    internal MaterialGraphArchive(MEGame game, Stream archiveStream)
    {
        Game = game;
        archive = new ZipArchive(archiveStream, ZipArchiveMode.Read);
        try
        {
            graphs = new(() => MaterialGraphColumns.Decode(ReadEntry(GraphsName(game))));
            using var index = new BinaryReader(new MemoryStream(ReadEntry(IndexName(game))));
            var blocks = new List<GraphBlock>();
            byte[] previousPackage = [], previousPath = [];
            int blockCount = index.Read7BitEncodedInt();
            for (int i = 0; i < blockCount; i++)
            {
                // A source package's blocks are consecutive and numbered from zero.
                string sourcePackage = ReadIndexPath(index, ref previousPackage);
                var block = new GraphBlock(sourcePackage,
                    blocks.Count != 0 && blocks[^1].SourcePackage == sourcePackage ? blocks[^1].Number + 1 : 0);
                int graphCount = index.Read7BitEncodedInt();
                for (int j = 0; j < graphCount; j++)
                    graphIndex.Add($"{sourcePackage}.{ReadIndexPath(index, ref previousPath)}", block);
                blockOrdinals.Add(block, i);
                blocks.Add(block);
            }
            Blocks = blocks.AsReadOnly();
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    private byte[] ReadEntry(string name)
    {
        using var data = new BrotliStream(archive.GetEntry(name)!.Open(), CompressionMode.Decompress);
        using var bytes = new MemoryStream();
        data.CopyTo(bytes);
        return bytes.ToArray();
    }

    private static string ReadIndexPath(BinaryReader index, ref byte[] previous)
    {
        int prefixLength = index.Read7BitEncodedInt();
        var path = new byte[prefixLength + index.Read7BitEncodedInt()];
        previous.AsSpan(0, prefixLength).CopyTo(path);
        index.BaseStream.ReadExactly(path.AsSpan(prefixLength));
        previous = path;
        return Encoding.UTF8.GetString(path);
    }

    /// <summary>Opens a private, editable copy of a block's graphs. The caller owns the package.</summary>
    public IMEPackage OpenGraphPackage(GraphBlock block) => OpenGraphPackage(block, Game);

    private IMEPackage OpenGraphPackage(GraphBlock block, MEGame game)
    {
        IMEPackage package = OpenRawGraphPackage(block, game);
        try
        {
            // T3D exports write references to root-level assets in the source package as bare names.
            // Retain those compact references on disk, then restore the package scope for game lookup.
            var localAssets = package.Imports.Where(entry => entry.idxLink == 0 &&
                (entry.IsA("Texture") || entry.IsA("Font"))).ToArray();
            if (localAssets.Length != 0)
            {
                IEntry source = package.GetEntryOrAddImport(block.SourcePackage, "Package");
                foreach (ImportEntry asset in localAssets)
                    asset.Parent = source;
                relativeTextureImports.Add(package, localAssets.Where(asset => asset.IsA("Texture"))
                    .Select(asset => asset.UIndex).ToHashSet());
            }
            return package;
        }
        catch
        {
            package.Dispose();
            throw;
        }
    }

    private IMEPackage OpenRawGraphPackage(GraphBlock block, MEGame game)
    {
        using var data = new MaterialGraphColumns.Reader(graphs.Value[blockOrdinals[block]]);
        return MaterialGraphPayload.Decode(data, block.SourcePackage, game);
    }

    /// <summary>Opens the matching block using the cooked material's package-qualified identity.</summary>
    public IMEPackage OpenGraphPackage(ExportEntry cookedMaterial, out ExportEntry graph)
    {
        ArgumentNullException.ThrowIfNull(cookedMaterial);
        graph = null;
        if (!(cookedMaterial.Game == Game || (cookedMaterial.Game.IsLEGame3() && Game.IsLEGame3())) ||
            cookedMaterial.IsDefaultObject ||
            cookedMaterial.ClassName is not ("Material" or "DecalMaterial")) return null;

        string path = cookedMaterial.MemoryFullPath;
        if (!graphIndex.TryGetValue(path, out GraphBlock block)) return null;

        IMEPackage package = OpenGraphPackage(block, cookedMaterial.Game);
        graph = package.FindExport(path[(block.SourcePackage.Length + 1)..], cookedMaterial.ClassName);
        if (graph != null) return package;
        package?.Dispose();
        return null;
    }

    /// <summary>
    /// Restores omitted group names on source-local texture references using the exact cooked
    /// material's texture table. Ambiguous names retain their source-relative identity.
    /// </summary>
    public void ResolveLocalTextureGroups(ExportEntry graph, ExportEntry cookedMaterial, MaterialResource cookedResource)
    {
        IMEPackage package = graph.FileRef;
        string prefix = package.FileNameNoExtension + ".";
        // Archive paths use the source package name verbatim. MemoryFullPath strips
        // localization-looking suffixes from non-forced exports in the hydrated package.
        if (!PathComparer.Equals(prefix + graph.InstancedFullPath, cookedMaterial.MemoryFullPath) ||
            !PathComparer.Equals(graph.ClassName, cookedMaterial.ClassName))
            throw new ArgumentException("The cooked material and archived graph have different identities.", nameof(cookedMaterial));

        if (!relativeTextureImports.TryGetValue(package, out var relative) || relative.Count == 0 ||
            cookedResource.UniformExpressionTextures is not { Length: > 0 } textureIndices) return;

        var texturePaths = textureIndices.Select(cookedMaterial.FileRef.GetEntry).OfType<IEntry>()
            .Select(entry => (entry.ObjectName, entry.ClassName, Path: entry is ExportEntry export ? export.MemoryFullPath : entry.InstancedFullPath))
            .Where(texture => texture.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Distinct().ToLookup(texture => (texture.ObjectName, texture.ClassName), texture => texture.Path);
        if (texturePaths.Count == 0) return;

        foreach (ExportEntry entry in graph.GetAllDescendants().OfType<ExportEntry>().Prepend(graph))
        {
            PropertyCollection props = entry.GetProperties();
            bool changed = false;
            foreach (ObjectProperty reference in props.SelectMany(ObjectReferences))
            {
                if (!relative.Contains(reference.Value) || package.GetEntry(reference.Value) is not ImportEntry texture) continue;
                string path = null;
                foreach (string candidate in texturePaths[(texture.ObjectName, texture.ClassName)])
                {
                    if (path != null && !PathComparer.Equals(path, candidate))
                    {
                        path = null;
                        break;
                    }
                    path = candidate;
                }
                if (path == null || PathComparer.Equals(path, texture.InstancedFullPath)) continue;
                reference.Value = package.GetEntryOrAddImport(path, texture.ClassName, texture.PackageFile).UIndex;
                changed = true;
            }
            if (changed) entry.WriteProperties(props);
        }

        static IEnumerable<ObjectProperty> ObjectReferences(Property property) => property switch
        {
            ObjectProperty reference => [reference],
            StructProperty structure => structure.Properties.SelectMany(ObjectReferences),
            ArrayProperty<StructProperty> structures => structures.SelectMany(ObjectReferences),
            ArrayProperty<ObjectProperty> references => references,
            _ => []
        };
    }

    public sealed record BuildResult(int MaterialCount, IReadOnlyList<string> ImportErrors);

    private sealed record SourceFile(string FilePath, string ObjectPath);
    private sealed record SourceBlock(GraphBlock Block, SourceFile[] Files);
    private sealed record PackedBlock(GraphBlock Block, MaterialGraphColumns.Block Data, List<string> Paths, List<string> Errors);

    /// <summary>Writes a packed archive from existing graphs without reparsing T3Ds.</summary>
    /// <param name="rewrite">
    /// Null to keep the graphs as they are; otherwise makes a block's package to pack in place of its graphs (given as stored, its local assets' imports
    /// unscoped), which the archive disposes. The index lists the graphs it still has; a block left with none is dropped. Called on several blocks at once
    /// </param>
    public MemoryStream Repack(Func<GraphBlock, IMEPackage, IMEPackage> rewrite = null)
    {
        var paths = graphIndex.ToLookup(pair => pair.Value, pair => pair.Key[(pair.Value.SourcePackage.Length + 1)..]);
        return WriteArchive(Game, PackInBatches(Blocks, block =>
        {
            using IMEPackage package = OpenRawGraphPackage(block, Game);
            if (rewrite == null) return new PackedBlock(block, MaterialGraphPayload.Encode(package), paths[block].ToList(), []);
            using IMEPackage rewritten = rewrite(block, package);
            var kept = paths[block].Where(path => rewritten.FindExport(path) is { ClassName: "Material" or "DecalMaterial" }).ToList();
            return new PackedBlock(block, kept.Count == 0 ? null : MaterialGraphPayload.Encode(rewritten), kept, []);
        }), out _);
    }

    /// <summary>Compiles a MaterialExport tree to binary graphs and reports individual import failures.</summary>
    public static BuildResult CreateFromT3DDirectory(string sourceDirectory, string archivePath,
        string gameRoot = null, Action<GraphBlock> blockCompleted = null,
        MEGame game = MEGame.LE3, Func<string, string, (string SourcePackage, string ObjectPath)?> resolveSourceGraph = null)
    {
        var sources = Directory.EnumerateFiles(sourceDirectory, "*.t3d", SearchOption.AllDirectories)
            .OrderBy(path => path, PathComparer).GroupBy(Path.GetDirectoryName, PathComparer).ToArray();
        if (sources.Length == 0) throw new InvalidDataException($"No material T3Ds found in {sourceDirectory}.");

        var graphPaths = new HashSet<string>(PathComparer);
        var byPackage = new Dictionary<string, List<SourceFile>>(PathComparer);
        foreach (var group in sources)
        {
            string packageName = Path.GetRelativePath(sourceDirectory, group.Key);
            if (packageName == "." || packageName.Contains(Path.DirectorySeparatorChar))
                throw new InvalidDataException($"Expected a source package folder: {group.Key}");
            foreach (string path in group)
            {
                string stem = Path.GetFileNameWithoutExtension(path);
                string resolvedPackage = packageName;
                string objectPath = stem;
                if (resolveSourceGraph != null)
                {
                    var resolved = resolveSourceGraph(packageName, stem);
                    if (resolved == null) continue;
                    (resolvedPackage, objectPath) = resolved.Value;
                }
                string qualifiedPath = $"{resolvedPackage}.{objectPath}";
                if (!graphPaths.Add(qualifiedPath))
                    throw new InvalidDataException($"Duplicate source graph identity: {qualifiedPath}");
                if (!byPackage.TryGetValue(resolvedPackage, out var list))
                    byPackage[resolvedPackage] = list = [];
                list.Add(new SourceFile(path, objectPath));
            }
        }
        var sourceBlocks = new List<SourceBlock>();
        foreach (var (packageName, files) in byPackage.OrderBy(kv => kv.Key, PathComparer))
        {
            var orderedFiles = files.OrderBy(f => f.ObjectPath, PathComparer).ToArray();
            sourceBlocks.AddRange(orderedFiles.Chunk(GraphsPerBlock)
                .Select((chunk, number) => new SourceBlock(new GraphBlock(packageName, number), chunk)));
        }

        using var cache = new PackageCache();
        using IMEPackage classContext = MEPackageHandler.CreateMemoryEmptyPackage("MaterialGraphClasses.pcc", game);
        using var library = new FileLib(classContext);
        var options = new UnrealScriptOptionsPackage { Cache = cache, GamePathOverride = gameRoot };
        if (!library.Initialize(options))
            throw new InvalidOperationException($"Could not load {game} material expression classes: " +
                                                string.Join(Environment.NewLine, library.InitializationLog.AllErrors));

        var errors = new List<string>();
        using var outStream = WriteArchive(game, PackInBatches(sourceBlocks,
            block => PackBlock(block, sourceDirectory, game, options, library)), out int totalPaths, errors, blockCompleted);
        using var archiveFile = File.Create(archivePath);
        outStream.CopyTo(archiveFile);
        return new BuildResult(totalPaths, errors.AsReadOnly());
    }

    private static IEnumerable<PackedBlock> PackInBatches<T>(IEnumerable<T> sources, Func<T, PackedBlock> pack)
    {
        int workers = Math.Clamp(Environment.ProcessorCount, 1, 4);
        foreach (T[] batch in sources.Chunk(workers))
        {
            var packed = new PackedBlock[batch.Length];
            Parallel.For(0, batch.Length, i => packed[i] = pack(batch[i]));
            foreach (var block in packed) yield return block;
        }
    }

    private static MemoryStream WriteArchive(MEGame game, IEnumerable<PackedBlock> blocks, out int totalPaths, List<string> errors = null,
        Action<GraphBlock> blockCompleted = null)
    {
        var packed = new List<PackedBlock>();
        foreach (PackedBlock block in blocks)
        {
            if (block.Data != null) packed.Add(block);
            errors?.AddRange(block.Errors);
            blockCompleted?.Invoke(block.Block);
        }

        using var index = new BinaryWriter(new MemoryStream());
        index.Write7BitEncodedInt(packed.Count);
        byte[] previousPackage = [], previousPath = [];
        foreach (PackedBlock block in packed)
        {
            WriteIndexPath(index, block.Block.SourcePackage, ref previousPackage);
            index.Write7BitEncodedInt(block.Paths.Count);
            foreach (string path in block.Paths) WriteIndexPath(index, path, ref previousPath);
        }

        var stream = new MemoryStream();
        using (var output = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(output, GraphsName(game), MaterialGraphColumns.Encode(packed.Select(block => block.Data).ToArray()));
            WriteEntry(output, IndexName(game), ((MemoryStream)index.BaseStream).ToArray());
        }
        totalPaths = packed.Sum(block => block.Paths.Count);
        stream.Position = 0;
        return stream;
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] data)
    {
        // Maximum quality with Brotli's largest standard window (16 MB). BrotliStream's SmallestSize uses a
        // 4 MB window, which misses name strings that repeat across the whole graph stream.
        var compressed = new byte[BrotliEncoder.GetMaxCompressedLength(data.Length)];
        if (!BrotliEncoder.TryCompress(data, compressed, out int length, quality: 11, window: 24))
            throw new InvalidOperationException($"Could not compress {name}.");
        ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
        entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using Stream output = entry.Open();
        output.Write(compressed, 0, length);
    }

    private static PackedBlock PackBlock(SourceBlock source, string root, MEGame game, UnrealScriptOptionsPackage options, FileLib library)
    {
        using IMEPackage package = MEPackageHandler.CreateMemoryEmptyPackage(source.Block.SourcePackage + ".pcc", game);
        var paths = new List<string>(source.Files.Length);
        var errors = new List<string>();
        foreach (SourceFile file in source.Files)
        {
            string error = ImportGraph(package, file.FilePath, file.ObjectPath, options, library);
            if (error == null) paths.Add(file.ObjectPath);
            else errors.Add($"{Path.GetRelativePath(root, file.FilePath)}: {error}");
        }
        return new PackedBlock(source.Block, paths.Count == 0 ? null : MaterialGraphPayload.Encode(package), paths, errors);
    }

    // Consecutive object paths often share package, group, or material name prefixes.
    // Work in UTF-8 bytes so a prefix can end between any two bytes without changing the spelling.
    private static void WriteIndexPath(BinaryWriter index, string value, ref byte[] previous)
    {
        byte[] path = Encoding.UTF8.GetBytes(value);
        int prefixLength = previous.AsSpan().CommonPrefixLength(path);
        index.Write7BitEncodedInt(prefixLength);
        index.Write7BitEncodedInt(path.Length - prefixLength);
        index.Write(path.AsSpan(prefixLength));
        previous = path;
    }

    private static string ImportGraph(IMEPackage package, string path, string objectPath, UnrealScriptOptionsPackage options, FileLib library)
    {
        string source = File.ReadAllText(path);
        string[] names = objectPath.Split('.');
        Match header = RootHeader.Match(source.Split('\n', 2)[0]);
        if (!header.Success || !PathComparer.Equals(header.Groups[2].Value, names[^1]))
            return "Material object header does not match its source path.";
        if (package.FindExport(objectPath) != null) return "Duplicate material object path.";

        using var edit = PackageEditScope.Begin(package);
        ExportEntry parent = null;
        foreach (string groupName in names[..^1])
            parent = package.CreatePackageExport(NameReference.FromInstancedString(groupName), parent, forcedExport: false);

        int firstExport = package.ExportCount;
        var log = UnrealScriptCompiler.CompileT3D(WithoutEditorData(source), package, parent, options, library);
        if (log.HasErrors || log.HasLexErrors) return string.Join(" | ", log.AllErrors);
        if (package.FindExport(objectPath, header.Groups[1].Value) == null)
            return "The imported material did not preserve its object identity.";

        foreach (ExportEntry export in package.Exports.Skip(firstExport))
            export.WriteBinary([]);
        edit.Complete();
        return null;
    }

    private static string WithoutEditorData(string source)
    {
        using var input = new StringReader(source);
        var graph = new StringBuilder(source.Length);
        bool inString = false;
        bool inComment = false;
        while (input.ReadLine() is { } line)
        {
            ReadOnlySpan<char> content = line.AsSpan().Trim();
            if (!inString)
            {
                if (content.StartsWith("Begin Object Class=MaterialExpressionComment ", StringComparison.Ordinal))
                {
                    inComment = true;
                    continue;
                }
                if (inComment && content.SequenceEqual("End Object"))
                {
                    inComment = false;
                    continue;
                }
                if (content.StartsWith("EditorComments(", StringComparison.Ordinal) ||
                    content.StartsWith("MaterialExpressionEditorX=", StringComparison.Ordinal) ||
                    content.StartsWith("MaterialExpressionEditorY=", StringComparison.Ordinal) ||
                    content.StartsWith("bRealtimePreview=", StringComparison.Ordinal))
                    continue;
            }
            if (!inComment) graph.AppendLine(line);
            for (int i = 0; i < line.Length; i++)
            {
                if (inString && line[i] == '\\') i++;
                else if (line[i] == '"') inString = !inString;
            }
        }
        return graph.ToString();
    }

    public void Dispose() => archive.Dispose();
}
