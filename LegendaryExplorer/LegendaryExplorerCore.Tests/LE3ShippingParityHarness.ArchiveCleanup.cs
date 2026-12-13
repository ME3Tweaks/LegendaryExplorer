using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using LegendaryExplorerCore.Gammtek.IO;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Shaders;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static LegendaryExplorerCore.Shaders.MaterialShaderCompiler;

namespace LegendaryExplorerCore.Tests;

/// <summary>
/// Cleans the graph archive of what nothing uses: graphs no shipped material has, and expressions nothing a material compiles from reaches. Then checks
/// that every graph it keeps compiles as before.
/// </summary>
public partial class LE3ShippingParityHarness
{
    private sealed record GraphReach(List<ExportEntry> Unreachable, List<ExportEntry> Removable);

    // The expressions of a material graph that no material input reaches, directly or through other expressions (the Expressions array lists every
    // expression, so it isn't a connection); and of those, the ones nothing else reads. The instance editor lists every parameter, connected or not,
    // and the game's texture lookups take every texture sample whose texture the material also compiles: those are kept, with what they're
    // connected to, so nothing kept loses an input.
    private static GraphReach Reach(ExportEntry material)
    {
        IMEPackage package = material.FileRef;
        var expressions = package.Exports.Where(export => export.idxLink == material.UIndex && export.IsA("MaterialExpression"))
            .ToDictionary(export => export.UIndex);
        var reached = new HashSet<int>();
        var referenced = new HashSet<int>();
        void From(IEnumerable<Property> properties)
        {
            var pending = new Stack<IEnumerable<Property>>([properties]);
            while (pending.TryPop(out var next))
                foreach (int reference in ObjectReferences(next))
                {
                    referenced.Add(reference);
                    if (expressions.TryGetValue(reference, out var expression) && reached.Add(reference)) pending.Push(expression.GetProperties());
                }
        }
        From(material.GetProperties().Where(property => property.Name.Name is not ("Expressions" or "EditorComments")));
        var unreachable = expressions.Values.Where(expression => !reached.Contains(expression.UIndex)).ToList();
        var compiled = referenced.ToHashSet();
        foreach (var expression in unreachable)
        {
            var properties = expression.GetProperties();
            if (properties.GetProp<NameProperty>("ParameterName") != null ||
                expression.IsA("MaterialExpressionTextureSample") && properties.GetProp<ObjectProperty>("Texture") is { Value: not 0 and var texture } &&
                compiled.Contains(texture))
                From([new ObjectProperty(expression.UIndex)]);
        }
        return new(unreachable, [..unreachable.Where(expression => !reached.Contains(expression.UIndex))]);
    }

    private static IEnumerable<int> ObjectReferences(IEnumerable<Property> properties)
    {
        foreach (var property in properties)
        {
            switch (property)
            {
                case ObjectProperty reference: yield return reference.Value; break;
                case DelegateProperty function: yield return function.Value.ContainingObjectUIndex; break;
                case StructProperty structure:
                    foreach (int reference in ObjectReferences(structure.Properties)) yield return reference;
                    break;
                case ArrayProperty<ObjectProperty> references:
                    foreach (var reference in references) yield return reference.Value;
                    break;
                case ArrayProperty<StructProperty> structures:
                    foreach (int reference in ObjectReferences(structures)) yield return reference;
                    break;
            }
        }
    }

    /// <param name="Materials">Every Material and DecalMaterial, by package-qualified path and class</param>
    /// <param name="Textures">Every texture's class, by package-qualified path</param>
    /// <param name="TextureNames">Every texture by its path's package and its name: what a graph's reference to a texture of its own source package
    /// names, without its groups</param>
    private sealed record ShippedContent(HashSet<(string Path, string Class)> Materials, Dictionary<string, string> Textures,
        HashSet<(string Package, string Name)> TextureNames);

    // What the game ships: the base game's and official DLC's packages, not mods'
    private static ShippedContent Shipped(string gameRoot)
    {
        var bioGame = Path.Combine(gameRoot, "BioGame");
        var files = Directory.EnumerateFiles(Path.Combine(bioGame, "CookedPCConsole"), "*.pcc", SearchOption.AllDirectories)
            .Concat(Directory.Exists(Path.Combine(bioGame, "DLC"))
                ? Directory.EnumerateDirectories(Path.Combine(bioGame, "DLC"), "DLC_*")
                    .Where(dlc => !Path.GetFileName(dlc).StartsWith("DLC_MOD_", StringComparison.OrdinalIgnoreCase))
                    .SelectMany(dlc => Directory.EnumerateFiles(dlc, "*.pcc", SearchOption.AllDirectories))
                : []);
        var shipped = new ShippedContent(new(new PathAndClassComparer()), new(StringComparer.OrdinalIgnoreCase), new(new PathAndClassComparer()));
        foreach (string file in files)
        {
            using IMEPackage package = MEPackageHandler.UnsafePartialLoad(file, _ => false);
            foreach (var export in package.Exports.Where(export => !export.IsDefaultObject))
            {
                if (export.ClassName is "Material" or "DecalMaterial") shipped.Materials.Add((export.MemoryFullPath, export.ClassName));
                else if (export.IsA("Texture"))
                {
                    string path = export.MemoryFullPath;
                    shipped.Textures.TryAdd(path, export.ClassName);
                    shipped.TextureNames.Add((path[..path.IndexOf('.')], export.ObjectName.Instanced));
                }
            }
        }
        return shipped;
    }

    private sealed class PathAndClassComparer : IEqualityComparer<(string Path, string Class)>
    {
        public bool Equals((string Path, string Class) x, (string Path, string Class) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Path, y.Path) && StringComparer.OrdinalIgnoreCase.Equals(x.Class, y.Class);
        public int GetHashCode((string Path, string Class) value) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(value.Path), StringComparer.OrdinalIgnoreCase.GetHashCode(value.Class));
    }

    private static bool IsGraph(ExportEntry export) => !export.IsDefaultObject && export.ClassName is "Material" or "DecalMaterial";

    [TestMethod]
    [TestCategory("ShippingParity")]
    public void CensusOfUnusedArchivedGraphData()
    {
        WithInstalledGame(gameRoot =>
        {
            using var archive = new MaterialGraphArchive(MEGame.LE3);
            var shipped = Shipped(gameRoot).Materials;
            int graphs = 0, unshipped = 0, expressions = 0, unreachable = 0, removable = 0, removableShipped = 0, graphsWithRemovable = 0;
            var classes = new Dictionary<string, int>();
            var report = new StringBuilder();
            foreach (var block in archive.Blocks)
            {
                using IMEPackage package = archive.OpenGraphPackage(block);
                foreach (var material in package.Exports.Where(IsGraph))
                {
                    graphs++;
                    string path = $"{block.SourcePackage}.{material.InstancedFullPath}";
                    bool isShipped = shipped.Contains((path, material.ClassName));
                    if (!isShipped)
                    {
                        unshipped++;
                        report.AppendLine($"unshipped: {path} ({material.ClassName})");
                    }
                    expressions += package.Exports.Count(export => export.idxLink == material.UIndex);
                    var reach = Reach(material);
                    unreachable += reach.Unreachable.Count;
                    if (reach.Removable.Count == 0) continue;
                    graphsWithRemovable++;
                    removable += reach.Removable.Count;
                    if (isShipped) removableShipped += reach.Removable.Count;
                    foreach (var expression in reach.Removable) classes[expression.ClassName] = classes.GetValueOrDefault(expression.ClassName) + 1;
                    report.AppendLine($"removable: {path}: {reach.Removable.Count} ({string.Join(", ", reach.Removable.Select(e => e.ObjectName.Instanced))})");
                }
            }
            string summary = $"{graphs} graphs ({archive.MaterialCount} indexed), {unshipped} not shipped; {expressions} expressions, {unreachable} unreachable, " +
                $"{removable} removable in {graphsWithRemovable} graphs ({removableShipped} in shipped graphs)" + Environment.NewLine +
                string.Join(Environment.NewLine, classes.OrderByDescending(pair => pair.Value).Select(pair => $"  {pair.Key}: {pair.Value}"));
            string reportPath = Environment.GetEnvironmentVariable("LE3_ARCHIVE_CENSUS") ?? Path.Combine(Path.GetTempPath(), "le3_archive_census.txt");
            File.WriteAllText(reportPath, summary + Environment.NewLine + report);
            Console.WriteLine(summary);
            Console.WriteLine("Report: " + reportPath);
        });
    }

    /// <summary>
    /// Writes LE3_CLEAN_GRAPH_ARCHIVE: the embedded archive without the graphs no shipped material has, without each kept graph's removable
    /// expressions (<see cref="Reach"/>), and with its references corrected (<see cref="CorrectReferences"/>). Then compares each kept graph's compile
    /// with the embedded archive's: translation, uniform expressions, material resource and the compile jobs, which are all D3D compiles from. Only
    /// graphs whose references were corrected may compile differently; the report says how
    /// </summary>
    [TestMethod]
    [TestCategory("ShippingParity")]
    public void CleanMaterialGraphArchive()
    {
        string output = Environment.GetEnvironmentVariable("LE3_CLEAN_GRAPH_ARCHIVE");
        if (string.IsNullOrWhiteSpace(output)) Assert.Inconclusive("Set LE3_CLEAN_GRAPH_ARCHIVE to the output archive.");

        WithInstalledGame(gameRoot =>
        {
            var shipped = Shipped(gameRoot);
            using var original = new MaterialGraphArchive(MEGame.LE3);
            int removedGraphs = 0, removedExpressions = 0;
            var corrected = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (MemoryStream cleaned = original.Repack((block, package) =>
            {
                var removed = new HashSet<int>();
                foreach (var material in package.Exports.Where(IsGraph))
                {
                    if (!shipped.Materials.Contains(($"{block.SourcePackage}.{material.InstancedFullPath}", material.ClassName)))
                    {
                        removed.Add(material.UIndex);
                        System.Threading.Interlocked.Increment(ref removedGraphs);
                        continue;
                    }
                    var removable = Reach(material).Removable;
                    removed.UnionWith(removable.Select(expression => expression.UIndex));
                    System.Threading.Interlocked.Add(ref removedExpressions, removable.Count);
                }
                foreach (var (graph, correction) in CorrectReferences(block, package, removed, shipped))
                    corrected.AddOrUpdate($"{block.SourcePackage}.{graph}", correction, (_, earlier) => earlier + "; " + correction);
                return Without(package, removed);
            }))
            using (var file = File.Create(output))
                cleaned.CopyTo(file);
            Console.WriteLine($"Removed {removedGraphs} graphs and {removedExpressions} expressions, corrected {corrected.Count} graphs: {output}");

            using var result = new MaterialGraphArchive(MEGame.LE3, new MemoryStream(File.ReadAllBytes(output)));
            Assert.AreEqual(original.MaterialCount - removedGraphs, result.MaterialCount);
            CompareCompiles(gameRoot, original, result, corrected, output + ".compare.txt");
        });
    }

    // Corrects, in place, the references of a block's graphs that it keeps (not in removed), and says which graphs and how:
    // - Expressions lists only the graph's own expressions: the packer stripped the comments it also listed, which are left as imports (Without drops them).
    // - A texture the game doesn't ship is None, as its cooked material has it.
    // - A texture's import has the class the game ships it as.
    private static List<(string Graph, string Correction)> CorrectReferences(MaterialGraphArchive.GraphBlock block, IMEPackage package, ISet<int> removed,
        ShippedContent shipped)
    {
        var corrections = new List<(string, string)>();
        var reclassed = new HashSet<int>();
        foreach (var graph in package.Exports.Where(export => IsGraph(export) && !removed.Contains(export.UIndex)))
        {
            int foreign = graph.GetProperty<ArrayProperty<ObjectProperty>>("Expressions")?
                .Count(reference => package.GetEntry(reference.Value) is not ExportEntry { idxLink: var parent } || parent != graph.UIndex) ?? 0;
            if (foreign > 0) corrections.Add((graph.InstancedFullPath, $"Expressions lists {foreign} entries that aren't its own"));

            foreach (var owner in graph.GetAllDescendants().OfType<ExportEntry>().Prepend(graph))
            {
                var props = owner.GetProperties();
                bool changed = false;
                foreach (var reference in ObjectPropertiesIn(props))
                {
                    if (package.GetEntry(reference.Value) is not ImportEntry texture || !texture.IsA("Texture")) continue;
                    // (a texture of the graph's own source package is a top-level import, named without its groups)
                    bool local = texture.idxLink == 0;
                    string shippedClass = local ? null : shipped.Textures.GetValueOrDefault(texture.InstancedFullPath);
                    if (local ? !shipped.TextureNames.Contains((block.SourcePackage, texture.ObjectName.Instanced)) : shippedClass == null)
                    {
                        corrections.Add((graph.InstancedFullPath, $"{owner.ObjectName.Instanced}.{reference.Name.Instanced}: {texture.InstancedFullPath} isn't shipped"));
                        reference.Value = 0;
                        changed = true;
                    }
                    else if (shippedClass != null && shippedClass != texture.ClassName)
                    {
                        corrections.Add((graph.InstancedFullPath, $"{texture.InstancedFullPath} is a {shippedClass}, not a {texture.ClassName}"));
                        reclassed.Add(texture.UIndex);
                    }
                }
                if (changed) owner.WriteProperties(props);
            }
        }
        foreach (int uIndex in reclassed)
        {
            var texture = (ImportEntry)package.GetEntry(uIndex);
            texture.ClassName = shipped.Textures[texture.InstancedFullPath];
        }
        return corrections;
    }

    private static IEnumerable<ObjectProperty> ObjectPropertiesIn(IEnumerable<Property> properties)
    {
        foreach (var property in properties)
        {
            switch (property)
            {
                case ObjectProperty reference: yield return reference; break;
                case StructProperty structure:
                    foreach (var reference in ObjectPropertiesIn(structure.Properties)) yield return reference;
                    break;
                case ArrayProperty<ObjectProperty> references:
                    foreach (var reference in references) yield return reference;
                    break;
                case ArrayProperty<StructProperty> structures:
                    foreach (var reference in ObjectPropertiesIn(structures)) yield return reference;
                    break;
            }
        }
    }

    // A copy of a graph package without the exports given and their descendants, or any group left with no graph: with only the imports and names
    // what it keeps uses. A material's Expressions keeps only its own expressions that are kept; any other kept export may reference only what's kept
    private static IMEPackage Without(IMEPackage source, ISet<int> removed)
    {
        var children = source.Exports.ToLookup(export => export.idxLink);
        bool Removed(ExportEntry export)
        {
            for (IEntry entry = export; entry != null; entry = entry.Parent)
                if (removed.Contains(entry.UIndex)) return true;
            return false;
        }
        bool HasGraph(ExportEntry export) => IsGraph(export) || children[export.UIndex].Any(child => !Removed(child) && HasGraph(child));
        var kept = source.Exports.Where(export => !Removed(export) && (export.ClassName != "Package" || HasGraph(export))).ToList();
        var keptSet = kept.Select(export => export.UIndex).ToHashSet();

        var properties = new Dictionary<ExportEntry, PropertyCollection>();
        var imports = new HashSet<int>();
        void Use(int reference, ExportEntry from)
        {
            if (reference < 0)
            {
                for (IEntry import = source.GetEntry(reference); import is ImportEntry; import = import.Parent) imports.Add(import.UIndex);
            }
            else if (reference > 0 && !keptSet.Contains(reference))
                throw new InvalidDataException($"{from.InstancedFullPath} references {source.GetEntry(reference)?.InstancedFullPath}, which is removed.");
        }
        foreach (var export in kept)
        {
            var props = export.GetProperties();
            using (var bytes = new MemoryStream())
            {
                using var writer = new EndianWriter(bytes);
                props.WriteTo(writer, source);
                if (export.GetPropertyStart() != sizeof(int) || !bytes.ToArray().AsSpan().SequenceEqual(export.DataReadOnly[sizeof(int)..]))
                    throw new InvalidDataException($"{export.InstancedFullPath} has data other than its properties.");
            }
            if (props.GetProp<ArrayProperty<ObjectProperty>>("Expressions") is { } listed && IsGraph(export))
                listed.RemoveAll(reference => !keptSet.Contains(reference.Value) || source.GetEntry(reference.Value).idxLink != export.UIndex);
            properties.Add(export, props);
            foreach (int reference in new[] { export.idxClass, export.idxSuperClass, export.idxLink, export.idxArchetype }.Concat(ObjectReferences(props)))
                Use(reference, export);
        }

        var map = new Dictionary<int, int> { [0] = 0 };
        var keptImports = source.Imports.Where(import => imports.Contains(import.UIndex)).ToList();
        for (int i = 0; i < keptImports.Count; i++) map[keptImports[i].UIndex] = -(i + 1);
        for (int i = 0; i < kept.Count; i++) map[kept[i].UIndex] = i + 1;

        IMEPackage package = MEPackageHandler.CreateMemoryEmptyPackage(source.FileNameNoExtension + ".pcc", MEGame.LE3);
        try
        {
            int Name(byte[] header, int offset) => package.FindNameOrAdd(source.GetNameEntry(BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(offset))));
            void Set(byte[] header, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(offset), value);
            foreach (var import in keptImports)
            {
                byte[] header = import.GenerateHeader();
                // PackageFile, ClassName, Outer, ObjectName, with their numbers between
                Set(header, 0, Name(header, 0));
                Set(header, 8, Name(header, 8));
                Set(header, 16, map[import.idxLink]);
                Set(header, 20, Name(header, 20));
                package.AddImport(new ImportEntry(package) { Header = header });
            }
            foreach (var export in kept)
            {
                byte[] header = export.GenerateHeader();
                Set(header, ExportEntry.OFFSET_idxClass, map[export.idxClass]);
                Set(header, ExportEntry.OFFSET_idxSuperClass, map[export.idxSuperClass]);
                Set(header, ExportEntry.OFFSET_idxLink, map[export.idxLink]);
                Set(header, ExportEntry.OFFSET_idxObjectName, Name(header, ExportEntry.OFFSET_idxObjectName));
                Set(header, ExportEntry.OFFSET_idxArchetype, map[export.idxArchetype]);
                Set(header, ExportEntry.OFFSET_DataSize, 0);
                Set(header, ExportEntry.OFFSET_DataOffset, 0);
                var props = properties[export];
                Relink(props, map);
                package.AddExport(new ExportEntry(package, header, properties: props));
            }
            return package;
        }
        catch
        {
            package.Dispose();
            throw;
        }
    }

    private static void Relink(IEnumerable<Property> properties, Dictionary<int, int> map)
    {
        foreach (var property in properties)
        {
            switch (property)
            {
                case ObjectProperty reference: reference.Value = map[reference.Value]; break;
                case DelegateProperty function:
                    function.Value = new ScriptDelegate(map[function.Value.ContainingObjectUIndex], function.Value.FunctionName);
                    break;
                case StructProperty structure: Relink(structure.Properties, map); break;
                case ArrayProperty<ObjectProperty> references:
                    foreach (var reference in references) reference.Value = map[reference.Value];
                    break;
                case ArrayProperty<StructProperty> structures: Relink(structures, map); break;
            }
        }
    }

    // Compiles each graph the cleaned archive has, from it and from the original, and reports any difference: a failure, but for the corrected graphs,
    // whose outcomes it reports
    private static void CompareCompiles(string gameRoot, MaterialGraphArchive original, MaterialGraphArchive cleaned,
        IReadOnlyDictionary<string, string> corrected, string reportPath)
    {
        string shaderDir = Path.Combine(gameRoot, "Engine", "Shaders");
        var snapshot = LE3ShaderSourceSnapshot.FromDirectory(shaderDir, 1252);
        RefShaderCacheReader.PopulateOffsets(MEGame.LE3);
        var index = ShippingIndex.Build();
        using var cookedOriginal = new CookedResolver(gameRoot, original);
        using var cookedCleaned = new CookedResolver(gameRoot, cleaned);
        using var resolver = new TextureResolver(gameRoot, cookedOriginal.FindTextureDonorFiles, findPrimaryFile: cookedOriginal.FindInstalledFile);

        var originalBlocks = new Dictionary<string, MaterialGraphArchive.GraphBlock>(StringComparer.OrdinalIgnoreCase);
        foreach (var block in original.Blocks)
        {
            using var package = original.OpenGraphPackage(block);
            foreach (var material in package.Exports.Where(IsGraph)) originalBlocks.Add($"{block.SourcePackage}.{material.InstancedFullPath}", block);
        }

        var differences = new ConcurrentBag<string>();
        var correctedOutcomes = new ConcurrentBag<string>();
        int compared = 0, planned = 0, translatedOk = 0;
        Parallel.ForEach(cleaned.Blocks, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, block =>
        {
            using var after = cleaned.OpenGraphPackage(block);
            var materials = after.Exports.Where(IsGraph).ToList();
            var source = materials.Select(material => originalBlocks[$"{block.SourcePackage}.{material.InstancedFullPath}"]).Distinct().Single();
            using var before = original.OpenGraphPackage(source);
            foreach (var material in materials)
            {
                var earlier = before.FindExport(material.InstancedFullPath, material.ClassName);
                var (a, aPlanned, aOk) = CompileFingerprint(earlier, cookedOriginal, index, snapshot, resolver);
                var (b, bPlanned, bOk) = CompileFingerprint(material, cookedCleaned, index, snapshot, resolver);
                System.Threading.Interlocked.Increment(ref compared);
                if (aPlanned) System.Threading.Interlocked.Increment(ref planned);
                if (aOk) System.Threading.Interlocked.Increment(ref translatedOk);
                string path = $"{block.SourcePackage}.{material.InstancedFullPath}";
                if (corrected.TryGetValue(path, out string correction))
                {
                    correctedOutcomes.Add($"{path}: {correction}\n    before: {Outcome(a, aOk, aPlanned)}\n    after: {Outcome(b, bOk, bPlanned)}" +
                        (a == b ? " (compiles the same)" : ""));
                    continue;
                }
                if (a == b) continue;
                var lines = (a.Split('\n'), b.Split('\n'));
                int line = Enumerable.Range(0, Math.Min(lines.Item1.Length, lines.Item2.Length)).FirstOrDefault(i => lines.Item1[i] != lines.Item2[i], -1);
                differences.Add($"{block.SourcePackage}.{material.InstancedFullPath}: line {line}: " +
                    $"{(line < 0 ? "length" : Trunc(lines.Item1[line], 200) + " | " + Trunc(lines.Item2[line], 200))}");
            }
        });
        string summary = $"{compared} graphs compared ({translatedOk} translated, {planned} with compile jobs): {differences.Count} differ, " +
            $"{correctedOutcomes.Count} corrected";
        File.WriteAllLines(reportPath, differences.Order().Prepend(summary).Append("Corrected:").Concat(correctedOutcomes.Order()));
        Console.WriteLine(summary + "; report: " + reportPath);
        Assert.IsEmpty(differences, string.Join(Environment.NewLine, differences.Take(20)));
    }

    private static string Outcome(string fingerprint, bool translated, bool planned) => translated
        ? planned ? "translates, with compile jobs" : "translates"
        : string.Join(" / ", fingerprint.Split('\n').Where(line => line.Contains("errors") || line.Contains("exception")).DefaultIfEmpty("fails"));

    // Everything a graph's shaders and material resource are compiled from: the translation, the uniform expressions, the resource and the compile jobs
    private static (string Fingerprint, bool Planned, bool Translated) CompileFingerprint(ExportEntry graph, CookedResolver cooked, ShippingIndex index,
        LE3ShaderSourceSnapshot snapshot, TextureResolver resolver)
    {
        var text = new StringBuilder();
        var (outcome, _, resource, _) = cooked.Resolve(graph, index);
        text.Append("cooked ").Append(outcome).Append('\n');
        TranslationResult translation;
        var compiler = new MaterialShaderCompiler(new ResolvedMaterialCompilationInput(graph), null, resolver.Get, null);
        try { translation = compiler.TranslateMaterialResourceHlsl(snapshot); }
        catch (Exception e) { return (text.Append("translate exception ").Append(e.GetType().Name).Append(' ').Append(e.Message).ToString(), false, false); }
        IMEPackage package = graph.FileRef;
        string Path(int reference) => reference == 0 ? "None" : package.GetEntry(reference)?.InstancedFullPath ?? $"missing {reference}";
        if (!translation.Success)
        {
            // Errors quote table indexes, which the cleaned packages number differently: what they're about, by path, instead
            text.Append($"{translation.Errors.Count} errors, from ")
                .AppendJoin(", ", translation.ErrorExpressions.Select(expression => expression?.InstancedFullPath ?? "the material")).Append('\n');
            // (and the entries its Expressions lists that aren't its own: its own the cleanup removed are listed only by the original)
            text.Append("listed ").AppendJoin(", ", (graph.GetProperty<ArrayProperty<ObjectProperty>>("Expressions")?.AsEnumerable() ?? [])
                .Where(reference => package.GetEntry(reference.Value) is not ExportEntry { idxLink: var parent } || parent != graph.UIndex)
                .Select(reference => $"{Path(reference.Value)} ({package.GetEntry(reference.Value)?.ClassName})")).Append('\n');
            return (text.ToString(), false, false);
        }
        text.Append(translation.MaterialHlsl).Append('\n');
        foreach (var (property, code) in translation.PropertyCode ?? new Dictionary<string, string>()) text.Append(property).Append(": ").Append(code).Append('\n');
        void Uniforms(string kind, IEnumerable<MaterialUniformExpression> expressions)
        {
            foreach (var expression in expressions)
            {
                using var bytes = new MemoryStream();
                var container = new PackagelessSerializingContainer(bytes, package);
                var copy = expression;
                copy.Serialize(container);
                text.Append(kind).Append(' ').Append(Convert.ToHexString(bytes.ToArray())).Append('\n');
            }
        }
        Uniforms("pixel vector", translation.UniformPixelVectorExpressions);
        Uniforms("pixel scalar", translation.UniformPixelScalarExpressions);
        Uniforms("2d", translation.Uniform2DTextureExpressions);
        Uniforms("cube", translation.UniformCubeTextureExpressions);
        Uniforms("vertex vector", translation.UniformVertexVectorExpressions);
        Uniforms("vertex scalar", translation.UniformVertexScalarExpressions);
        text.Append("textures ").AppendJoin(", ", translation.UniformExpressionTextures.Select(Path)).Append('\n');
        text.Append($"texcoords {translation.NumUserTexCoords} transforms {translation.UsingTransforms} vertex color {translation.UsesVertexColor} " +
            $"lightmap {translation.UsesLightmapUVs} dynamic {translation.UsesDynamicParameter} time {translation.UsesTime} depth {translation.UsesSceneDepth} " +
            $"color {translation.UsesSceneColor}\n");

        var built = MaterialResourceBuilder.Build(translation, Guid.Empty);
        text.Append($"resource {built.NumUserTexCoords} {built.MaxTextureDependencyLength} {built.UsingTransforms} {built.bUsesSceneColor} " +
            $"{built.bUsesSceneDepth} {built.bUsesDynamicParameter} {built.bUsesLightmapUVs} {built.bUsesMaterialVertexPositionOffset} {built.bUsesVertexColor}\n");
        text.Append("resource textures ").AppendJoin(", ", built.UniformExpressionTextures.Select(texture => Path(texture))).Append('\n');
        foreach (var lookup in built.TextureLookups)
            text.Append($"lookup {lookup.TexCoordIndex} {lookup.TextureIndex} {lookup.UScale:R} {lookup.VScale:R} {lookup.MaterialPropertyMask}\n");
        if (resource == null) return (text.ToString(), false, true);

        var plan = compiler.BuildKnownSubsetCompilePlan(translation, resource);
        foreach (string error in plan.Errors) text.Append("plan error ").Append(error).Append('\n');
        foreach (var excluded in plan.ExcludedTargets ?? Array.Empty<ShaderCompileTarget>()) text.Append("excluded ").Append(excluded).Append('\n');
        foreach (var job in plan.Jobs)
        {
            text.Append("job ").Append(job.Target).Append('\n');
            foreach (var (name, value) in job.Macros) text.Append("  ").Append(name).Append('=').Append(value).Append('\n');
            if (job.MaterialHlsl != translation.MaterialHlsl) text.Append("  hlsl ").Append(job.MaterialHlsl).Append('\n');
        }
        return (text.ToString(), true, true);
    }
}
