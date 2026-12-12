using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LegendaryExplorer.Tools.MaterialEditor;
using LegendaryExplorer.Tools.MaterialShaderCompilation;
using LegendaryExplorerCore;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Shaders;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Compiler = LegendaryExplorerCore.Shaders.MaterialShaderCompiler;

namespace LegendaryExplorer.Tests.Tools.MaterialEditor;

/// <summary>
/// Opt-in (LEX_CROSSGAME_MATERIALS=1, with LE1, LE2 and LE3 installed): every archived material of each LE game, translated for each other
/// (<see cref="MaterialGraphTranslation"/>), written over a port (<see cref="MaterialGraphDocument.WriteGraphOver"/>) and translated to HLSL there, with
/// what was refused and what didn't compile reported. Optionally (LEX_CROSSGAME_FULL_COMPILES=1) a few of each kind are compiled to a complete shader set.
/// LEX_CROSSGAME_LIMIT limits the materials of each game; the report is written to LEX_CROSSGAME_REPORT_DIR, or the temp directory
/// </summary>
[TestClass]
[DoNotParallelize]
public class CrossGameMaterialHarness
{
    private const string Category = "CrossGameMaterials";
    private static readonly MEGame[] Games = [MEGame.LE1, MEGame.LE2, MEGame.LE3];

    private static void Gate()
    {
        if (Environment.GetEnvironmentVariable("LEX_CROSSGAME_MATERIALS") != "1")
            Assert.Inconclusive("Set LEX_CROSSGAME_MATERIALS=1 to run the cross-game material harness.");
        SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        LegendaryExplorerCoreLib.InitLib(TaskScheduler.FromCurrentSynchronizationContext(), _ => { });
    }

    private static string ReportPath(string name) =>
        Path.Combine(Environment.GetEnvironmentVariable("LEX_CROSSGAME_REPORT_DIR") is { Length: > 0 } dir ? dir : Path.GetTempPath(), name);

    #region Class defaults

    /// <summary>
    /// The effective class defaults (each class's default object over its superclass's) of the material and expression classes, compared between the
    /// games: an expression that doesn't set a property has its class's, which a port's target game may have another of
    /// </summary>
    [TestMethod]
    [TestCategory(Category)]
    public void CompareMaterialClassDefaultsAcrossGames()
    {
        Gate();
        var defaults = Games.ToDictionary(game => game, ReadMaterialClassDefaults);
        var report = new StringBuilder("MATERIAL CLASS DEFAULTS THAT DIFFER BETWEEN LE GAMES\n");
        foreach (var game in Games)
            report.AppendLine($"{game}: {defaults[game].Count} classes, {defaults[game].Values.Sum(d => d.Count)} effective defaults");
        report.AppendLine();
        int differing = 0;
        foreach (string className in defaults.Values.SelectMany(d => d.Keys).Distinct().Order(StringComparer.Ordinal))
        {
            var having = Games.Where(game => defaults[game].ContainsKey(className)).ToArray();
            if (having.Length < 2) continue;
            var names = having.SelectMany(game => defaults[game][className].Keys).Distinct().Order(StringComparer.Ordinal);
            var lines = new List<string>();
            foreach (string name in names)
            {
                var values = having.Select(game => defaults[game][className].GetValueOrDefault(name, "(class default)")).ToArray();
                // (a property one game hasn't got isn't a difference: porting drops it)
                var present = having.Where(game => GlobalUnrealObjectInfo.GetAllProperties(game, className)
                    .ContainsKey(NameReference.FromInstancedString(name.Split('[')[0]))).ToArray();
                if (present.Length < 2 || present.Select(game => defaults[game][className].GetValueOrDefault(name, "(class default)")).Distinct().Count() == 1) continue;
                lines.Add($"  {name}: " + string.Join(" | ", present.Select(game => $"{game}={defaults[game][className].GetValueOrDefault(name, "(none)")}")));
            }
            if (lines.Count == 0) continue;
            differing++;
            report.AppendLine(className);
            foreach (string line in lines) report.AppendLine(line);
        }
        report.AppendLine().AppendLine($"{differing} classes differ.");
        File.WriteAllText(ReportPath("crossgame_material_class_defaults.txt"), report.ToString());
        Console.WriteLine(report);
    }

    private static Dictionary<string, Dictionary<string, string>> ReadMaterialClassDefaults(MEGame game)
    {
        var files = MELoadedFiles.GetFilesLoadedInGame(game);
        var objects = new Dictionary<string, ExportEntry>(StringComparer.Ordinal);
        var packages = new List<IMEPackage>();
        try
        {
            foreach (string file in new[] { "Core.pcc", "Engine.pcc", "SFXGame.pcc" })
            {
                if (!files.TryGetValue(file, out string path)) continue;
                var package = MEPackageHandler.OpenMEPackage(path);
                packages.Add(package);
                foreach (var export in package.Exports.Where(e => e.IsDefaultObject))
                    objects.TryAdd(export.ClassName, export);
            }
            var effective = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            foreach (string className in objects.Keys.Where(c => c is "Material" or "DecalMaterial" || GlobalUnrealObjectInfo.IsA(c, "MaterialExpression", game)))
                Effective(className);
            return effective.Where(pair => pair.Key is "Material" or "DecalMaterial" || GlobalUnrealObjectInfo.IsA(pair.Key, "MaterialExpression", game))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

            Dictionary<string, string> Effective(string className)
            {
                if (effective.TryGetValue(className, out var known)) return known;
                string super = GlobalUnrealObjectInfo.GetClassOrStructInfo(game, className)?.baseClass;
                var values = super is null or "Object" ? new Dictionary<string, string>(StringComparer.Ordinal) : new(Effective(super), StringComparer.Ordinal);
                if (objects.TryGetValue(className, out var defaults))
                    foreach (var property in defaults.GetProperties().Where(p => p is not NoneProperty))
                        values[property.StaticArrayIndex > 0 ? $"{property.Name.Instanced}[{property.StaticArrayIndex}]" : property.Name.Instanced] =
                            Describe(property, defaults.FileRef);
                return effective[className] = values;
            }
        }
        finally
        {
            foreach (var package in packages) package.Dispose();
        }
    }

    private static string Describe(Property property, IMEPackage package) => property switch
    {
        ObjectProperty o => o.Value == 0 ? "None" : package.GetEntry(o.Value)?.InstancedFullPath ?? $"#{o.Value}",
        StructProperty s => "{" + string.Join(",", s.Properties.Where(p => p is not NoneProperty).Select(p => $"{p.Name.Instanced}={Describe(p, package)}")) + "}",
        IEnumerable<Property> items => "[" + string.Join(",", items.Select(p => Describe(p, package))) + "]",
        EnumProperty e => e.Value.Instanced,
        NameProperty n => n.Value.Instanced,
        BoolProperty b => b.Value ? "true" : "false",
        IntProperty i => i.Value.ToString(),
        FloatProperty f => f.Value.ToString("R"),
        ByteProperty b => b.Value.ToString(),
        StrProperty s => $"\"{s.Value}\"",
        _ => property.GetType().Name
    };

    #endregion

    #region Corpus

    private sealed class Pair
    {
        public int Translated, Compiled, BaselineFailed;
        public readonly Dictionary<MaterialGraphTranslation.RefusalKind, List<string>> Refused = new();
        public readonly Dictionary<string, List<string>> WriteFailures = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<string>> CompileFailures = new(StringComparer.Ordinal);
    }

    private sealed record Sample(MEGame Source, string File, string Path, string Kind);

    [TestMethod]
    [TestCategory(Category)]
    public void TranslateArchivedMaterialsAcrossGames()
    {
        Gate();
        int limit = int.TryParse(Environment.GetEnvironmentVariable("LEX_CROSSGAME_LIMIT"), out int l) ? l : int.MaxValue;
        bool fullCompiles = Environment.GetEnvironmentVariable("LEX_CROSSGAME_FULL_COMPILES") == "1";
        var snapshots = Games.ToDictionary(game => game, game => LE3ShaderSourceSnapshot.FromDirectory(
            MaterialShaderBuilds.FindShaderDirectory(game) ?? throw new AssertInconclusiveException($"{game} isn't installed."), 1252));
        var pairs = Games.SelectMany(s => Games.Select(t => (s, t))).ToDictionary(p => p, _ => new Pair());
        var stats = new Dictionary<MEGame, (int Archived, int Cooked, int Opened, int Unavailable, int OpenFailed)>();
        var samples = new List<Sample>();
        var unreadable = new List<string>();
        var deepest = new List<(int Depth, string Material)>();
        // (what's being compiled, should the compiler take the process down)
        using var progress = new StreamWriter(ReportPath("crossgame_material_progress.txt")) { AutoFlush = true };
        var timer = Stopwatch.StartNew();

        foreach (var source in Games)
        {
            var archive = MaterialGraphDocument.ArchiveFor(source);
            var cooked = IndexCookedMaterials(source, archive);
            int archived = archive.Blocks.Count;
            int opened = 0, unavailable = 0, openFailed = 0;
            using var resolver = new TextureResolver();
            foreach (var file in cooked.GroupBy(pair => pair.Value, pair => pair.Key, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (opened + unavailable + openFailed >= limit) break;
                var paths = file.ToHashSet(StringComparer.OrdinalIgnoreCase);
                using var package = MEPackageHandler.UnsafePartialLoad(file.Key, e => e.ClassName is "Material" or "DecalMaterial" && paths.Contains(e.MemoryFullPath));
                foreach (var material in package.Exports.Where(e => e.IsDataLoaded() && e.ClassName is "Material" or "DecalMaterial" && paths.Remove(e.MemoryFullPath)))
                {
                    if (opened + unavailable + openFailed >= limit) break;
                    MaterialGraphDocument document;
                    try
                    {
                        document = new MaterialGraphDocument(material);
                    }
                    catch (Exception e) when (e is not OutOfMemoryException)
                    {
                        openFailed++;
                        continue;
                    }
                    using (document)
                    {
                        if (!document.IsStock || !document.GraphAvailable)
                        {
                            unavailable++;
                            continue;
                        }
                        opened++;
                        var state = document.Snapshot();
                        bool baseline = false;
                        foreach (var target in Games.OrderBy(t => t != source))
                        {
                            var pair = pairs[(source, target)];
                            string label = material.MemoryFullPath;
                            if (target != source && !baseline)
                            {
                                pair.BaselineFailed++;
                                continue;
                            }
                            var translated = state;
                            if (target != source)
                            {
                                var result = MaterialGraphTranslation.Translate(document, state, target, resolver.Metadata);
                                if (!result.Success)
                                {
                                    foreach (var refusal in result.Refusals.DistinctBy(r => r.Kind))
                                        Add(pair.Refused, refusal.Kind, $"{label}: {refusal.Message}");
                                    continue;
                                }
                                translated = result.State;
                                pair.Translated++;
                                if (result.State.Nodes.Count != state.Nodes.Count || result.State.Nodes.Any(n => n.ClassName == "MaterialExpressionConstant4Vector" && n.SourceIndex == 0))
                                    samples.Add(new(source, file.Key, label, "Rewritten"));
                            }
                            progress.WriteLine($"{source} -> {target} {file.Key} {label}");
                            string writeError = null;
                            var compile = OnLargeStack(() => CompileOverPort(document, translated, material, target, source, resolver, snapshots[target], out writeError));
                            if (writeError != null)
                            {
                                Add(pair.WriteFailures, Normalize(writeError), label);
                                continue;
                            }
                            if (compile.Success)
                            {
                                pair.Compiled++;
                                if (target == source) baseline = true;
                            }
                            else Add(pair.CompileFailures, Normalize(compile.Errors.FirstOrDefault() ?? "(no error)"), $"{label}: {compile.Errors.FirstOrDefault()}");
                        }
                        deepest.Add((Depth(state), $"{source} {material.MemoryFullPath}"));
                        if (baseline) samples.AddRange(Kinds(state, material).Select(kind => new Sample(source, file.Key, material.MemoryFullPath, kind)));
                    }
                }
            }
            stats[source] = (archived, cooked.Count, opened, unavailable, openFailed);
            foreach (var (texture, reason) in resolver.Failures) unreadable.Add($"{texture}: {reason}");
        }

        var report = new StringBuilder($"CROSS-GAME MATERIAL TRANSLATION ({timer.Elapsed.TotalMinutes:F1} min)\n\n");
        foreach (var source in Games)
        {
            var (archived, cookedCount, opened, unavailable, openFailed) = stats[source];
            report.AppendLine($"== {source}: {archived} archive blocks, {cookedCount} archived materials found cooked, {opened} opened with their graph, " +
                              $"{unavailable} without, {openFailed} failed to open");
            foreach (var target in Games)
            {
                var pair = pairs[(source, target)];
                report.AppendLine(target == source
                    ? $"  {source} itself: {pair.Compiled} compile"
                    : $"  -> {target}: {pair.Translated} translated, {pair.Compiled} compile; {pair.BaselineFailed} skipped (don't compile in {source})");
                foreach (var (kind, list) in pair.Refused)
                {
                    Section($"refused, {kind}", list);
                    if (kind == MaterialGraphTranslation.RefusalKind.MissingClass)
                        foreach (var reason in list.GroupBy(item => item[(item.IndexOf(": ", StringComparison.Ordinal) + 2)..]))
                            report.AppendLine($"      ({reason.Count()}x) {reason.Key}");
                }
                foreach (var (error, list) in pair.WriteFailures.OrderByDescending(p => p.Value.Count)) Section($"write failed: {error}", list);
                foreach (var (error, list) in pair.CompileFailures.OrderByDescending(p => p.Value.Count)) Section($"compile failed: {error}", list);
            }
            report.AppendLine();
        }

        report.AppendLine("== DEEPEST GRAPHS (expressions on the longest path from a material input)");
        foreach (var (depth, name) in deepest.OrderByDescending(d => d.Depth).Take(15)) report.AppendLine($"  {depth} {name}");
        report.AppendLine();
        report.AppendLine($"== {unreadable.Count} UNREADABLE TEXTURES");
        foreach (string line in unreadable) report.AppendLine($"  {line}");
        report.AppendLine();

        if (fullCompiles) report.Append(CompileSamples(samples, snapshots, progress));

        File.WriteAllText(ReportPath("crossgame_material_translation.txt"), report.ToString());
        Console.WriteLine(report);

        void Section(string title, List<string> list)
        {
            report.AppendLine($"    {list.Count} {title}");
            foreach (string item in list.Take(5)) report.AppendLine($"      {item}");
        }
    }

    /// <summary>
    /// <paramref name="compile"/> run on a thread with a stack large enough for the deepest shipping graphs, whose recursive compile overflows the
    /// test host's: an overflow can't be caught, and would end the run
    /// </summary>
    private static T OnLargeStack<T>(Func<T> compile)
    {
        T result = default;
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try { result = compile(); }
            catch (Exception e) { failure = e; }
        }, 256 * 1024 * 1024);
        thread.Start();
        thread.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return result;
    }

    //the most expressions on a path from a material input
    private static int Depth(MaterialGraphDocument.State state)
    {
        var byId = state.Nodes.ToDictionary(node => node.Id);
        var depths = new Dictionary<int, int>();
        int Of(int id, int guard)
        {
            if (depths.TryGetValue(id, out int known)) return known;
            if (guard > 10_000 || !byId.TryGetValue(id, out var node)) return 0;
            depths[id] = 0; // (a cycle counts once)
            int deepestInput = MaterialGraphDocument.ExistingInputs(node, node.Properties, "").Select(input => Of(input.Source, guard + 1)).DefaultIfEmpty(0).Max();
            return depths[id] = deepestInput + 1;
        }
        return MaterialGraphDocument.ExistingInputs(state.Root, state.Root.Properties, "").Select(input => Of(input.Source, 0)).DefaultIfEmpty(0).Max();
    }

    private static void Add<TKey>(Dictionary<TKey, List<string>> groups, TKey key, string item)
    {
        if (!groups.TryGetValue(key, out var list)) groups[key] = list = [];
        list.Add(item);
    }

    private static string Normalize(string error) => Regex.Replace(Regex.Replace(error, @"\d+", "#"), @"'[^']*'", "'…'");

    //what a material is a case of, for the full compiles
    private static IEnumerable<string> Kinds(MaterialGraphDocument.State state, ExportEntry material)
    {
        var root = state.Root.Properties;
        if (material.ClassName == "DecalMaterial") yield return "Decal";
        if (root.GetProp<BoolProperty>("bUsedWithSkeletalMesh")?.Value == true) yield return "SkeletalMesh";
        // (LE1's and LE2's Material is used with it by default, LE3's isn't)
        if (root.GetProp<BoolProperty>("bUsedWithStaticLighting")?.Value ?? !material.Game.IsLEGame3()) yield return "StaticLighting";
        if (state.Nodes.Any(n => n.ClassName == "MaterialExpressionStaticSwitchParameter")) yield return "StaticSwitch";
        if (state.Nodes.Any(n => n.ClassName == "BioMaterialExpressionWound")) yield return "Wound";
    }

    /// <summary>The cooked materials of the game's official files that its archive has a graph of, by memory path, each with the first file it's in</summary>
    private static Dictionary<string, string> IndexCookedMaterials(MEGame game, MaterialGraphArchive archive)
    {
        string bioGame = MEDirectories.GetBioGamePath(game);
        var files = Directory.EnumerateFiles(Path.Combine(bioGame, "CookedPCConsole"), "*.pcc", SearchOption.AllDirectories)
            .Concat(Directory.Exists(Path.Combine(bioGame, "DLC"))
                ? Directory.EnumerateDirectories(Path.Combine(bioGame, "DLC"), "DLC_*")
                    .Where(d => !Path.GetFileName(d).StartsWith("DLC_MOD_", StringComparison.OrdinalIgnoreCase))
                    .SelectMany(d => Directory.EnumerateFiles(d, "*.pcc", SearchOption.AllDirectories))
                : [])
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var found = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var order = files.Select((file, i) => (file, i)).ToDictionary(p => p.file, p => p.i);
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, file =>
        {
            try
            {
                using var package = MEPackageHandler.UnsafePartialLoad(file, _ => false);
                foreach (var export in package.Exports)
                    if (export.ClassName is "Material" or "DecalMaterial" && !export.IsDefaultObject && archive.ContainsMaterialPath(export.MemoryFullPath))
                        found.AddOrUpdate(export.MemoryFullPath, file, (_, existing) => order[existing] <= order[file] ? existing : file);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { }
        });
        return new(found, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// <paramref name="state"/> written over a port of <paramref name="material"/> in an empty package of <paramref name="target"/>, each entry it
    /// references placed there as an import at its path, whose texture metadata and font pages are the source game's; then translated to HLSL
    /// </summary>
    private static Compiler.TranslationResult CompileOverPort(MaterialGraphDocument document, MaterialGraphDocument.State state, ExportEntry material,
        MEGame target, MEGame source, TextureResolver resolver, LE3ShaderSourceSnapshot snapshot, out string writeError)
    {
        using var port = Port(document, state, material, target, resolver, out writeError);
        if (port == null) return null;
        return new Compiler(port.Material, getTextureMetadata: port.Metadata, getFontTexturePages: port.FontPages, resolveDefaultObject: port.DefaultObject)
        {
            IndexNoneGame = target == source ? null : source
        }.TranslateMaterialResourceHlsl(snapshot);
    }

    private static PortedMaterial Port(MaterialGraphDocument document, MaterialGraphDocument.State state, ExportEntry material, MEGame target,
        TextureResolver resolver, out string writeError)
    {
        writeError = null;
        var port = new PortedMaterial(material, target, resolver);
        try
        {
            document.WriteGraphOver(port.Material, state, port.Place);
            return port;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            port.Dispose();
            writeError = $"{e.GetType().Name}: {e.Message}";
            return null;
        }
    }

    /// <summary>A material's port into an empty package of another game, whose references are imports at their paths, read in the source game</summary>
    private sealed class PortedMaterial : IDisposable
    {
        private readonly TextureResolver resolver;
        private readonly Dictionary<int, IEntry> sourceOf = new();
        public IMEPackage Package { get; }
        public ExportEntry Material { get; }

        public PortedMaterial(ExportEntry material, MEGame target, TextureResolver resolver)
        {
            this.resolver = resolver;
            // (not named for the material's file: one named for a native package, like Engine, is taken for it)
            Package = MEPackageHandler.CreateMemoryEmptyPackage("CrossGamePort.pcc", target);
            IEntry parent = null;
            string[] segments = material.MemoryFullPath.Split('.');
            for (int i = 0; i < segments.Length - 1; i++)
                parent = Package.FindEntry(string.Join('.', segments[..(i + 1)])) ??
                         Package.CreatePackageExport(NameReference.FromInstancedString(segments[i]), parent);
            Material = Package.CreateExport(material.ObjectName, material.ClassName, parent, indexed: false);
            Material.WriteBinary(LegendaryExplorerCore.Unreal.BinaryConverters.Material.Create());
        }

        public IEntry Place(IEntry entry)
        {
            string path = MaterialGraphDocument.MemoryPathOf(entry);
            var placed = Package.FindEntry(path, entry.ClassName) ?? Package.GetEntryOrAddImport(path, entry.ClassName);
            sourceOf.TryAdd(placed.UIndex, entry);
            return placed;
        }

        public Compiler.TextureCompilationMetadata Metadata(IEntry entry) =>
            resolver.Metadata(sourceOf.TryGetValue(entry.UIndex, out var original) ? original : entry);

        public IReadOnlyList<IEntry> FontPages(IEntry font) =>
            resolver.FontPages(sourceOf.TryGetValue(font.UIndex, out var original) ? original : font)?.Select(page => page == null ? null : Place(page)).ToArray();

        public IEntry DefaultObject(string path, string className) => Package.FindEntry(path, className) ?? Package.GetEntryOrAddImport(path, className, "Engine");

        public void Dispose() => Package.Dispose();
    }

    /// <summary>Reads texture metadata and font pages of any game's entries: the export's own file's, or the file an import resolves to</summary>
    private sealed class TextureResolver : IDisposable
    {
        private readonly PackageCache headers = new();
        private readonly Dictionary<string, TextureMetadataReader> readers = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(MEGame, string, string), (string File, int UIndex)?> resolved = new();
        private readonly Dictionary<MEGame, IMEPackage> scratch = new();

        /// <summary>Why each entry that couldn't be read couldn't, by its game and path</summary>
        public Dictionary<string, string> Failures { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Compiler.TextureCompilationMetadata Metadata(IEntry entry)
        {
            if (Resolve(entry) is not var (file, uIndex))
            {
                Failures.TryAdd($"{entry.Game} {MaterialGraphDocument.MemoryPathOf(entry)} ({entry.ClassName})", "not found in the game's files");
                return null;
            }
            try
            {
                var reader = Reader(file);
                var texture = reader.Package.GetUExport(uIndex);
                return CompilationAssets.WithFlipBook(reader.Read(texture), Properties(reader, texture), texture);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Failures.TryAdd($"{entry.Game} {MaterialGraphDocument.MemoryPathOf(entry)} ({entry.ClassName})", $"{e.GetType().Name}: {e.Message}");
                return null;
            }
        }

        public IReadOnlyList<IEntry> FontPages(IEntry font)
        {
            if (Resolve(font) is not var (file, uIndex)) return null;
            var reader = Reader(file);
            return Properties(reader, reader.Package.GetUExport(uIndex)).GetProp<ArrayProperty<ObjectProperty>>("Textures")?.Select(p => p.Value == 0 ? null : reader.Package.GetEntry(p.Value)).ToArray();
        }

        private static PropertyCollection Properties(TextureMetadataReader reader, ExportEntry export)
        {
            using var data = reader.Package.OpenExportDataStream(export);
            data.Position = export.GetPropertyStart();
            return PropertyCollection.ReadProps(export, data, export.ClassName, entry: export);
        }

        //an export of a file, or what's at an import's or an archive's export's path in its game's files
        private (string File, int UIndex)? Resolve(IEntry entry)
        {
            if (entry is ExportEntry export && export.FileRef.FilePath is { } path && File.Exists(path)) return (path, export.UIndex);
            string memoryPath = MaterialGraphDocument.MemoryPathOf(entry);
            var key = (entry.Game, memoryPath, entry.ClassName);
            if (!resolved.TryGetValue(key, out var found))
            {
                try
                {
                    if (!scratch.TryGetValue(entry.Game, out var package))
                        scratch[entry.Game] = package = MEPackageHandler.CreateMemoryEmptyPackage($"Resolve{entry.Game}.pcc", entry.Game);
                    var import = entry as ImportEntry ?? package.GetEntryOrAddImport(memoryPath, entry.ClassName) as ImportEntry;
                    found = import != null && EntryImporter.ResolveImport(import, headers, "INT", unsafeLoad: true) is { FileRef.FilePath: { } file } target
                        ? (file, target.UIndex) : null;
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    found = null;
                }
                resolved[key] = found;
            }
            return found;
        }

        private TextureMetadataReader Reader(string file)
        {
            if (!readers.TryGetValue(file, out var reader)) readers[file] = reader = TextureMetadataReader.Open(file);
            return reader;
        }

        public void Dispose()
        {
            foreach (var reader in readers.Values) reader.Dispose();
            foreach (var package in scratch.Values) package.Dispose();
            headers.Dispose();
        }
    }

    #endregion

    #region Full compiles

    /// <summary>A few materials of each kind, translated for each other game and compiled there to a complete shader set</summary>
    private static string CompileSamples(List<Sample> samples, Dictionary<MEGame, LE3ShaderSourceSnapshot> snapshots, StreamWriter progress)
    {
        var report = new StringBuilder("== FULL COMPILES\n");
        var chosen = samples.GroupBy(s => (s.Source, s.Kind)).SelectMany(g => g.DistinctBy(s => s.Path).Take(2)).ToList();
        var service = new MaterialShaderCompilationService(new() { Enabled = true });
        using var resolver = new TextureResolver();
        foreach (var sample in chosen)
        {
            using var package = MEPackageHandler.UnsafePartialLoad(sample.File, e => e.ClassName is "Material" or "DecalMaterial" && e.MemoryFullPath == sample.Path);
            var material = package.Exports.First(e => e.MemoryFullPath == sample.Path && e.IsDataLoaded());
            using var document = new MaterialGraphDocument(material);
            foreach (var target in Games.Where(t => t != sample.Source))
            {
                var result = MaterialGraphTranslation.Translate(document, document.Snapshot(), target, resolver.Metadata);
                string line = $"  {sample.Kind} {sample.Source}->{target} {sample.Path}: ";
                if (!result.Success)
                {
                    report.AppendLine(line + "refused: " + result.Refusals[0].Message);
                    continue;
                }
                using var port = Port(document, result.State, material, target, resolver, out string writeError);
                if (port == null)
                {
                    report.AppendLine(line + "write failed: " + writeError);
                    continue;
                }
                progress.WriteLine($"full {line}");
                var timer = Stopwatch.StartNew();
                var compile = OnLargeStack(() => service.CompileMaterialAsync(new()
                {
                    Material = port.Material,
                    Resource = MaterialResource.Create(),
                    ResourceId = Guid.NewGuid(),
                    FriendlyName = port.Material.MemoryFullPath,
                    SourceProvider = () => snapshots[target],
                    GetTextureMetadata = port.Metadata,
                    GetFontTexturePages = port.FontPages,
                    ResolveDefaultObject = port.DefaultObject,
                    IndexNoneGame = sample.Source
                }, null, CancellationToken.None).GetAwaiter().GetResult());
                report.AppendLine(line + (compile.Outcome == MaterialShaderCompileOutcome.SucceededFragment && compile.IsCompleteShaderSet && !compile.IsZeroJobPlan
                    ? $"{compile.CompiledShaders.Count} shaders in {timer.Elapsed.TotalSeconds:F0}s"
                    : $"{compile.Outcome} in {compile.Phase}{(compile.FailedTarget is { } t ? $" ({t})" : "")}: {compile.Errors.FirstOrDefault() ?? compile.Exception?.Message}"));
            }
        }
        return report.ToString();
    }

    #endregion
}
