using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LegendaryExplorerCore.Gammtek.IO;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Shaders;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.BinaryConverters.Shaders;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static LegendaryExplorerCore.Shaders.MaterialShaderCompiler;

namespace LegendaryExplorerCore.Tests;

public partial class LE2ShippingParityHarness
{
    private sealed record UniqueCookedMaterial(string SourcePackage, string ObjectPath, string MemoryFullPath, string ClassName);

    /// <summary>
    /// Determines from official cooked LE2 files the subset of Material/DecalMaterial exports whose
    /// (SourcePackage, MaterialName) pair is unique, returning a lookup from (SourcePackage, MaterialName)
    /// to their exact cooked SourcePackage and package-relative ObjectPath.
    /// </summary>
    private static Dictionary<(string Package, string Name), UniqueCookedMaterial> FindUniqueNamedCookedMaterials(string gameRoot)
    {
        var files = OfficialCookedPackages(gameRoot).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        var cooked = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, file =>
        {
            using IMEPackage pkg = MEPackageHandler.UnsafePartialLoad(file, _ => false);
            foreach (var exp in pkg.Exports)
            {
                if (!exp.IsDefaultObject && exp.ClassName is "Material" or "DecalMaterial")
                    cooked.TryAdd(exp.MemoryFullPath, exp.ClassName);
            }
        });

        var parsed = new List<UniqueCookedMaterial>(cooked.Count);
        foreach (var (memPath, className) in cooked)
        {
            int firstDot = memPath.IndexOf('.');
            if (firstDot <= 0 || firstDot == memPath.Length - 1) continue;
            string sourcePkg = memPath[..firstDot];
            string objectPath = memPath[(firstDot + 1)..];
            parsed.Add(new UniqueCookedMaterial(sourcePkg, objectPath, memPath, className));
        }

        var result = new Dictionary<(string Package, string Name), UniqueCookedMaterial>();
        foreach (var group in parsed.GroupBy(m =>
        {
            int lastDot = m.ObjectPath.LastIndexOf('.');
            string matName = lastDot >= 0 ? m.ObjectPath[(lastDot + 1)..] : m.ObjectPath;
            return (m.SourcePackage.ToLowerInvariant(), matName.ToLowerInvariant());
        }))
        {
            if (group.Count() == 1)
                result.Add(group.Key, group.First());
        }
        return result;
    }

    [TestMethod]
    [TestCategory("ShippingParity")]
    public void PackMaterialGraphArchive()
    {
        string source = Env("PARITY_GRAPH_SOURCE");
        string output = Env("PARITY_GRAPH_ARCHIVE");
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(output))
            Assert.Inconclusive($"Set {EnvPrefix}_PARITY_GRAPH_SOURCE to the T3D export directory and {EnvPrefix}_PARITY_GRAPH_ARCHIVE to the output archive.");

        WithInstalledGame(gameRoot =>
        {
            var uniqueCooked = FindUniqueNamedCookedMaterials(gameRoot);
            bool includeColliding = Env("PARITY_INCLUDE_COLLIDING") != "0";
            var matchedColliding = includeColliding ? ResolveCollidingCookedMaterialsByGuid(gameRoot, source) : [];
            var allResolved = new Dictionary<(string Package, string Name), UniqueCookedMaterial>(uniqueCooked);
            foreach (var (k, v) in matchedColliding)
                allResolved[k] = v;
            Console.WriteLine($"Found {uniqueCooked.Count} uniquely named cooked {TargetGame} materials + {matchedColliding.Count} m_Guid-matched colliding materials = {allResolved.Count} total.");

            output = Path.GetFullPath(output);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            int blocks = 0;
            var result = MaterialGraphArchive.CreateFromT3DDirectory(
                source,
                output,
                gameRoot,
                block => File.WriteAllText(output + ".progress", $"{++blocks} blocks imported; latest {block.SourcePackage} [{block.Number}]"),
                game: TargetGame,
                resolveSourceGraph: (pkgDir, stem) =>
                    allResolved.TryGetValue((pkgDir.ToLowerInvariant(), stem.ToLowerInvariant()), out var match)
                        ? (match.SourcePackage, match.ObjectPath)
                        : null);
            File.WriteAllLines(output + ".import-errors.txt", result.ImportErrors);
            Console.WriteLine($"Packed {result.MaterialCount} {TargetGame} graphs with {result.ImportErrors.Count} import failures: {output}");
            Assert.IsGreaterThan(0, result.MaterialCount, $"No {TargetGame} graphs were imported. See " + output + ".import-errors.txt");
        });
    }

    [TestMethod]
    [TestCategory("ShippingParity")]
    public void RepackMaterialGraphArchive()
    {
        string archivePath = Env("PARITY_GRAPH_ARCHIVE");
        WithInstalledGame(_ =>
        {
            using var original = string.IsNullOrWhiteSpace(archivePath)
                ? new MaterialGraphArchive(TargetGame)
                : new MaterialGraphArchive(TargetGame, new MemoryStream(File.ReadAllBytes(archivePath)));
            using MemoryStream repackStream = original.Repack();
            using var repacked = new MaterialGraphArchive(TargetGame, repackStream);
            Assert.AreEqual(original.MaterialCount, repacked.MaterialCount);
            CollectionAssert.AreEqual(original.Blocks.ToArray(), repacked.Blocks.ToArray());
            foreach (var block in original.Blocks)
            {
                using IMEPackage before = original.OpenGraphPackage(block);
                using IMEPackage after = repacked.OpenGraphPackage(block);
                CollectionAssert.AreEqual(before.Names.ToArray(), after.Names.ToArray(), block.ToString());
                Assert.AreEqual(before.ImportCount, after.ImportCount, block.ToString());
                Assert.AreEqual(before.ExportCount, after.ExportCount, block.ToString());
                foreach (var (left, right) in before.Imports.Zip(after.Imports))
                    Assert.IsTrue(left.GenerateHeader().AsSpan().SequenceEqual(right.GenerateHeader()), left.InstancedFullPath);
                foreach (var (left, right) in before.Exports.Zip(after.Exports))
                {
                    byte[] leftHeader = left.GenerateHeader();
                    leftHeader.AsSpan(ExportEntry.OFFSET_DataOffset, sizeof(int)).Clear();
                    byte[] rightHeader = right.GenerateHeader();
                    rightHeader.AsSpan(ExportEntry.OFFSET_DataOffset, sizeof(int)).Clear();
                    Assert.IsTrue(leftHeader.AsSpan().SequenceEqual(rightHeader), left.InstancedFullPath);
                    Assert.IsTrue(left.DataReadOnly.SequenceEqual(right.DataReadOnly), left.InstancedFullPath);
                }
            }
            Console.WriteLine($"Verified {repacked.MaterialCount} LE2 graphs in {repacked.Blocks.Count} blocks.");
        });
    }

    [TestMethod]
    [TestCategory("ShippingParity")]
    public void InspectLE2EngineMetadata() => InspectEngineMetadataCore();

    protected void InspectEngineMetadataCore()
    {
        string reportPath = Env("PARITY_META_REPORT")
            ?? Path.Combine(Path.GetTempPath(), $"{LowerPrefix}_engine_meta.txt");

        WithInstalledGame(gameRoot =>
        {
            var sb = new StringBuilder();
            // 1. Inspect RefShaderCache CRC maps
            var readerType = typeof(RefShaderCacheReader);
            const BindingFlags priv = BindingFlags.NonPublic | BindingFlags.Static;
            RefShaderCacheReader.PopulateOffsets(TargetGame);
            string cachePath = RefShaderCacheReader.ShaderFilePath(TargetGame);
            int[] shaderCrcOffsets = (int[])readerType.GetField("OffsetOfShaderTypeCRCMap", priv)!.GetValue(null)!;
            int[] vfCrcOffsets = (int[])readerType.GetField("OffsetOfVertexFactoryTypeCRCMap", priv)!.GetValue(null)!;

            using (var fs = File.OpenRead(cachePath))
            using (var pkg = MEPackageHandler.OpenMEPackageFromStream(fs, quickLoad: true))
            {
                readerType.GetMethod("ReadNames", priv)!.Invoke(null, [fs, pkg]);
                var sc = new SerializingContainer(fs, pkg, true);

                sc.ms.JumpTo(shaderCrcOffsets[(int)TargetGame]);
                int stCount = sc.ms.ReadInt32();
                var shaderTypes = new List<(string Name, uint Crc)>();
                for (int i = 0; i < stCount; i++)
                {
                    NameReference nr = default;
                    uint crc = 0;
                    sc.Serialize(ref nr);
                    sc.Serialize(ref crc);
                    shaderTypes.Add((nr.Instanced, crc));
                }

                sc.ms.JumpTo(vfCrcOffsets[(int)TargetGame]);
                int vfCount = sc.ms.ReadInt32();
                var vfTypes = new List<(string Name, uint Crc)>();
                for (int i = 0; i < vfCount; i++)
                {
                    NameReference nr = default;
                    uint crc = 0;
                    sc.Serialize(ref nr);
                    sc.Serialize(ref crc);
                    vfTypes.Add((nr.Instanced, crc));
                }

                sb.AppendLine($"== LE2 RefShaderCache VertexFactoryTypeCRCMap ({vfTypes.Count}) ==");
                foreach (var (name, crc) in vfTypes.OrderBy(x => x.Name, StringComparer.Ordinal))
                    sb.AppendLine($"  {name} : 0x{crc:X8}");
                sb.AppendLine();
                sb.AppendLine($"== LE2 RefShaderCache ShaderTypeCRCMap ({shaderTypes.Count}) ==");
                var le3Known = shaderTypes.Where(x => MaterialShaderCompiler.TryGetKnownShaderTypeRegistration(x.Name, out _)).ToList();
                var notInLe3Known = shaderTypes.Where(x => !MaterialShaderCompiler.TryGetKnownShaderTypeRegistration(x.Name, out _)).ToList();
                sb.AppendLine($"  In LE3 KnownShaderTypes: {le3Known.Count}");
                sb.AppendLine($"  Not in LE3 KnownShaderTypes (includes global shaders): {notInLe3Known.Count}");
                foreach (var (name, crc) in le3Known.OrderBy(x => x.Name, StringComparer.Ordinal))
                    sb.AppendLine($"  [KNOWN] {name} : 0x{crc:X8}");
                foreach (var (name, crc) in notInLe3Known.OrderBy(x => x.Name, StringComparer.Ordinal))
                    sb.AppendLine($"  [OTHER] {name} : 0x{crc:X8}");

                // Check which LE3 KnownShaderTypes are NOT in LE2's ShaderTypeCRCMap
                var le2Set = shaderTypes.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
                sb.AppendLine();
                sb.AppendLine("== LE3 KnownShaderTypes ABSENT from LE2 ShaderTypeCRCMap ==");
                var knownField = typeof(MaterialShaderCompiler).GetField("KnownShaderTypes", priv)!;
                var le3Dict = (IReadOnlyDictionary<string, MaterialShaderCompiler.ShaderTypeRegistration>)knownField.GetValue(null)!;
                foreach (string name in le3Dict.Keys.Where(k => !le2Set.Contains(k)).OrderBy(x => x, StringComparer.Ordinal))
                    sb.AppendLine($"  [LE3-ONLY] {name}");
            }

            // 2. Check LE2 Engine.pcc class defaults
            sb.AppendLine();
            sb.AppendLine("== LE2 Engine.pcc Class Defaults ==");
            string enginePath = Path.Combine(gameRoot, "BioGame", "CookedPCConsole", "Engine.pcc");
            using (var engine = MEPackageHandler.OpenMEPackage(enginePath))
            {
                foreach (var cdo in engine.Exports.Where(e => e.IsDefaultObject && (e.ObjectName.Name.StartsWith("Default__MaterialExpression") || e.ObjectName.Name.StartsWith("Default__BioMaterialExpression") || e.ObjectName.Name is "Default__Material" or "Default__DecalMaterial")).OrderBy(e => e.ObjectName.Name))
                {
                    var props = cdo.GetProperties();
                    var interesting = new List<string>();
                    foreach (var p in props)
                    {
                        if (p is ObjectProperty op && op.Name.Name == "Texture" && op.Value != 0)
                            interesting.Add($"Texture={engine.GetEntry(op.Value)?.InstancedFullPath} ({engine.GetEntry(op.Value)?.ClassName})");
                        else if (p.Name.Name is "DefaultValue" or "DiffuseColor" or "SpecularColor")
                            interesting.Add($"{p.Name.Name}={p.PropType}");
                    }
                    if (interesting.Count > 0)
                        sb.AppendLine($"  {cdo.ObjectName.Name}: {string.Join(", ", interesting)}");
                }
                var vp = engine.Exports.FirstOrDefault(e => e.ObjectName.Name == "Default__MaterialExpressionVectorParameter");
                if (vp != null)
                {
                    var dv = vp.GetPropertiesIncludingInherited().GetProp<StructProperty>("DefaultValue");
                    if (dv != null)
                        sb.AppendLine($"  VectorParameter.DefaultValue = ({dv.GetProp<FloatProperty>("R")?.Value}, {dv.GetProp<FloatProperty>("G")?.Value}, {dv.GetProp<FloatProperty>("B")?.Value}, {dv.GetProp<FloatProperty>("A")?.Value})");
                }
                foreach (var name in new[] { "Default__Material", "Default__DecalMaterial" })
                {
                    var m = engine.Exports.FirstOrDefault(e => e.ObjectName.Name == name);
                    if (m == null) continue;
                    foreach (var colName in new[] { "DiffuseColor", "SpecularColor" })
                    {
                        var inp = m.GetPropertiesIncludingInherited().GetProp<StructProperty>(colName);
                        var c = inp?.GetProp<StructProperty>("Constant");
                        sb.AppendLine($"  {name}.{colName}: UseConstant={inp?.GetProp<BoolProperty>("UseConstant")?.Value}, R={c?.GetProp<ByteProperty>("R")?.Value}, G={c?.GetProp<ByteProperty>("G")?.Value}, B={c?.GetProp<ByteProperty>("B")?.Value}, A={c?.GetProp<ByteProperty>("A")?.Value}");
                    }
                }
            }

            sb.AppendLine($"(ShaderTypeCRCMap & Engine.pcc inspection complete)");

            File.WriteAllText(reportPath, sb.ToString());
            Console.WriteLine(sb.ToString());
            Console.WriteLine("Report: " + reportPath);
        });
    }

    private sealed record GraphReach(List<ExportEntry> Unreachable, List<ExportEntry> Removable);

    private static bool IsGraph(ExportEntry export) => !export.IsDefaultObject && export.ClassName is "Material" or "DecalMaterial";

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

    private sealed class PathAndClassComparer : IEqualityComparer<(string Path, string Class)>
    {
        public bool Equals((string Path, string Class) x, (string Path, string Class) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Path, y.Path) && StringComparer.OrdinalIgnoreCase.Equals(x.Class, y.Class);
        public int GetHashCode((string Path, string Class) value) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(value.Path), StringComparer.OrdinalIgnoreCase.GetHashCode(value.Class));
    }

    private sealed record ShippedContent(HashSet<(string Path, string Class)> Materials, Dictionary<string, string> Textures,
        HashSet<(string Package, string Name)> TextureNames,
        Dictionary<(string Package, string Name), List<(string Path, string Class)>> TexturePathsByLocalName);

    private static ShippedContent Shipped(string gameRoot)
    {
        var materials = new ConcurrentDictionary<(string Path, string Class), byte>(new PathAndClassComparer());
        var textures = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var textureNames = new ConcurrentDictionary<(string Package, string Name), byte>(new PathAndClassComparer());
        Parallel.ForEach(OfficialCookedPackages(gameRoot), new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, file =>
        {
            using IMEPackage package = MEPackageHandler.UnsafePartialLoad(file, _ => false);
            foreach (var export in package.Exports.Where(export => !export.IsDefaultObject))
            {
                if (export.ClassName is "Material" or "DecalMaterial")
                    materials.TryAdd((export.MemoryFullPath, export.ClassName), 0);
                else if (export.IsA("Texture"))
                {
                    string path = export.MemoryFullPath;
                    textures.TryAdd(path, export.ClassName);
                    int dot = path.IndexOf('.');
                    if (dot > 0) textureNames.TryAdd((path[..dot], export.ObjectName.Instanced), 0);
                }
            }
        });
        var byLocalName = new Dictionary<(string Package, string Name), List<(string Path, string Class)>>(new PathAndClassComparer());
        foreach (var (path, cls) in textures)
        {
            int firstDot = path.IndexOf('.');
            int lastDot = path.LastIndexOf('.');
            if (firstDot <= 0 || lastDot < firstDot) continue;
            var key = (path[..firstDot], path[(lastDot + 1)..]);
            if (!byLocalName.TryGetValue(key, out var list)) byLocalName[key] = list = [];
            list.Add((path, cls));
        }
        return new ShippedContent(
            new HashSet<(string Path, string Class)>(materials.Keys, new PathAndClassComparer()),
            new Dictionary<string, string>(textures, StringComparer.OrdinalIgnoreCase),
            new HashSet<(string Package, string Name)>(textureNames.Keys, new PathAndClassComparer()),
            byLocalName);
    }

    /// <summary>
    /// Cleans the LE2 unique-named graph archive: strips removable unreachable expressions, drops foreign Expressions entries
    /// (stripped comment imports), clears unshipped textures to None, and fixes misclassed texture imports to match shipped LE2.
    /// </summary>
    [TestMethod]
    [TestCategory("ShippingParity")]
    public void CleanMaterialGraphArchive()
    {
        string output = Env("CLEAN_GRAPH_ARCHIVE");
        if (string.IsNullOrWhiteSpace(output)) Assert.Inconclusive($"Set {EnvPrefix}_CLEAN_GRAPH_ARCHIVE to the output archive.");

        WithInstalledGame(gameRoot =>
        {
            var shipped = Shipped(gameRoot);
            string inputOverride = Env("PARITY_GRAPH_ARCHIVE");
            using var original = string.IsNullOrWhiteSpace(inputOverride)
                ? new MaterialGraphArchive(TargetGame)
                : new MaterialGraphArchive(TargetGame, new MemoryStream(File.ReadAllBytes(inputOverride)));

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
                        Interlocked.Increment(ref removedGraphs);
                        continue;
                    }
                    var removable = Reach(material).Removable;
                    removed.UnionWith(removable.Select(expression => expression.UIndex));
                    Interlocked.Add(ref removedExpressions, removable.Count);
                }
                foreach (var (graph, correction) in CorrectReferences(block, package, removed, shipped))
                    corrected.AddOrUpdate($"{block.SourcePackage}.{graph}", correction, (_, earlier) => earlier + "; " + correction);
                return Without(package, removed);
            }))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
                using var file = File.Create(output);
                cleaned.CopyTo(file);
            }

            string logPath = output + ".cleanup.txt";
            var log = new StringBuilder();
            log.AppendLine($"Removed {removedGraphs} graphs and {removedExpressions} expressions, corrected {corrected.Count} graphs: {output}");
            foreach (var kv in corrected.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                log.AppendLine($"  {kv.Key}: {kv.Value}");
            File.WriteAllText(logPath, log.ToString());
            Console.WriteLine($"Removed {removedGraphs} graphs and {removedExpressions} expressions, corrected {corrected.Count} graphs: {output}");

            using var result = new MaterialGraphArchive(TargetGame, new MemoryStream(File.ReadAllBytes(output)));
            Assert.AreEqual(original.MaterialCount - removedGraphs, result.MaterialCount);
        });
    }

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
                    bool local = texture.idxLink == 0;
                    string shippedClass = local ? null : shipped.Textures.GetValueOrDefault(texture.InstancedFullPath);
                    if (local ? !shipped.TextureNames.Contains((block.SourcePackage, texture.ObjectName.Instanced)) : shippedClass == null)
                    {
                        corrections.Add((graph.InstancedFullPath, $"{owner.ObjectName.Instanced}.{reference.Name.Instanced}: {texture.InstancedFullPath} isn't shipped"));
                        reference.Value = 0;
                        changed = true;
                    }
                    else if (local && shipped.TexturePathsByLocalName.TryGetValue((block.SourcePackage, texture.ObjectName.Instanced), out var localMatches) &&
                             localMatches.Count == 1)
                    {
                        var (resolvedPath, resolvedClass) = localMatches[0];
                        int firstDot = resolvedPath.IndexOf('.');
                        int lastDot = resolvedPath.LastIndexOf('.');
                        if (lastDot > firstDot)
                        {
                            corrections.Add((graph.InstancedFullPath, $"{owner.ObjectName.Instanced}.{reference.Name.Instanced}: resolved local {texture.ObjectName.Instanced} -> {resolvedPath}"));
                            reference.Value = package.GetEntryOrAddImport(resolvedPath, resolvedClass, texture.PackageFile).UIndex;
                            changed = true;
                        }
                        else if (resolvedClass != texture.ClassName)
                        {
                            corrections.Add((graph.InstancedFullPath, $"{resolvedPath} is a {resolvedClass}, not a {texture.ClassName}"));
                            texture.ClassName = resolvedClass;
                        }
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

        IMEPackage package = MEPackageHandler.CreateMemoryEmptyPackage(source.FileNameNoExtension + ".pcc", source.Game);
        try
        {
            int Name(byte[] header, int offset) => package.FindNameOrAdd(source.GetNameEntry(BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(offset))));
            void Set(byte[] header, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(offset), value);
            foreach (var import in keptImports)
            {
                byte[] header = import.GenerateHeader();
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
}
