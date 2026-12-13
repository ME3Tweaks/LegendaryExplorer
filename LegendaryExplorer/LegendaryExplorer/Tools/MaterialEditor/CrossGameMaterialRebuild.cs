using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using LegendaryExplorer.Misc;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Compiler = LegendaryExplorerCore.Shaders.MaterialShaderCompiler;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// Rebuilds the shaders of what a port (<see cref="EntryImporter.ImportAndRelinkEntries"/>) brought into a package from another LE game, which come
/// without them: its materials' graphs are translated for the package's game (<see cref="MaterialGraphTranslation"/>), written over their ports, and
/// built there with the package's static-permutation instances of them; then the static-permutation instances it brought whose base it didn't (one in
/// another file, or a donor), and its terrains. What the destination game's donors replaced is that game's own, and needs none of this. Each material
/// is written and built on its own: one that can't be keeps what it has (a translated graph, if it was written), and the report says why
/// </summary>
internal sealed class CrossGameMaterialRebuild : IDisposable
{
    private readonly IMEPackage destination;
    private readonly RelinkerOptionsPackage port;
    private readonly MEGame sourceGame;
    private readonly List<(ExportEntry Source, ExportEntry Ported)> materials;
    private readonly List<ExportEntry> instances, terrains;
    private readonly int unsupported;
    private readonly SourceFiles sourceFiles;
    private readonly PackageCache loadedFiles = new();
    private readonly List<(ExportEntry Ported, string Problem)> outcomes = [];

    private CrossGameMaterialRebuild(IMEPackage destination, RelinkerOptionsPackage port, MEGame sourceGame,
        List<(ExportEntry, ExportEntry)> materials, List<ExportEntry> instances, List<ExportEntry> terrains, List<(ExportEntry, string)> unsupported)
    {
        this.destination = destination;
        this.port = port;
        this.sourceGame = sourceGame;
        this.materials = materials;
        this.instances = instances;
        this.terrains = terrains;
        this.unsupported = unsupported.Count;
        outcomes.AddRange(unsupported);
        sourceFiles = new(sourceGame, port.Cache);
    }

    /// <summary>The materials, static-permutation instances and terrains it rebuilds, and those with shaders it can't, which it reports</summary>
    public int Count => materials.Count + instances.Count + terrains.Count + unsupported;

    /// <summary>What it rebuilt, each with null, and what it didn't, each with why, so far</summary>
    public IReadOnlyList<(ExportEntry Ported, string Problem)> Outcomes => outcomes;

    /// <summary>What it hasn't reached, after a run that stopped or was cancelled</summary>
    public IEnumerable<ExportEntry> Unreached =>
        materials.Select(m => m.Ported).Concat(instances).Concat(terrains).Except(outcomes.Select(o => o.Ported));

    /// <summary>Whether ports from <paramref name="source"/> into <paramref name="target"/> need it: LE games of different families</summary>
    public static bool Applies(MEGame source, MEGame target) =>
        source.IsLEGame() && target.IsLEGame() && MaterialGraphTranslation.Applies(source, target);

    /// <summary>
    /// What <paramref name="port"/>, a port into <paramref name="destination"/> just made, brought from another LE game that needs rebuilding: of
    /// <paramref name="ported"/>, the exports it made or replaced. Null if there's nothing. It keeps using the port's cache, which it doesn't own
    /// </summary>
    public static CrossGameMaterialRebuild Find(IMEPackage destination, RelinkerOptionsPackage port, IEnumerable<ExportEntry> ported)
    {
        var made = ported.ToHashSet();
        var materials = new List<(ExportEntry, ExportEntry)>();
        var instances = new List<ExportEntry>();
        var terrains = new List<ExportEntry>();
        var unsupported = new List<(ExportEntry, string)>();
        MEGame? sourceGame = null;
        foreach (var (key, value) in port.CrossPackageMap)
        {
            if (key is not ExportEntry source || value is not ExportEntry copy || !made.Contains(copy) || !Applies(source.Game, destination.Game)) continue;
            sourceGame ??= source.Game;
            if (copy.ClassName is "Terrain") terrains.Add(copy);
            // (what has shaders: what the relinker reports as brought without them, which it doesn't for a port that rebuilds them)
            else if (!(copy.IsA("Material") ||
                       copy.IsA("MaterialInstance") && copy.GetProperty<BoolProperty>("bHasStaticPermutationResource")?.Value == true)) continue;
            else if (!MaterialGraphDocument.Supports(copy)) unsupported.Add((copy, $"The material editor can't build a {copy.ClassName}."));
            else if (copy.ClassName is "Material" or "DecalMaterial") materials.Add((source, copy));
            else instances.Add(copy);
        }
        return materials.Count + instances.Count + terrains.Count + unsupported.Count == 0 ? null
            : new(destination, port, sourceGame!.Value, materials, instances, terrains, unsupported);
    }

    /// <summary>
    /// Rebuilds them, one at a time, each applied as it's built. Called on the package's thread, which it awaits the compiles on. A cancellation keeps
    /// what was applied
    /// </summary>
    public async Task RunAsync(IProgress<string> progress, CancellationToken token)
    {
        var target = destination.Game;
        // A graph of a game that compiles more to nothing than the target (LE1 more than LE2, which does more than LE3) is compiled by its rules. The
        // target's own graphs, and the stricter game's, compile alike by either
        MEGame? indexNoneGame = sourceGame == MEGame.LE1 || (sourceGame == MEGame.LE2 && target.IsLEGame3()) ? sourceGame : null;
        var rebuilt = new HashSet<ExportEntry>();
        int done = unsupported;
        string Step(string what) => $"{++done}/{Count}: {what}";

        foreach (var (source, ported) in materials)
        {
            token.ThrowIfCancellationRequested();
            string label = Step(ported.ObjectName.Instanced);
            progress?.Report($"{label} · translating…");
            if (await RebuildMaterialAsync(source, ported, label, indexNoneGame, progress, token) is { } problem)
                outcomes.Add((ported, problem));
            else
            {
                rebuilt.Add(ported);
                outcomes.Add((ported, null));
            }
        }

        // Each instance whose parents reach one of the materials was rebuilt with it, or not. Of the others, only those with none of the others among
        // their parents are built: their builds rebuild the rest
        var local = new LocalExports(destination);
        var bases = materials.Select(m => m.Ported).ToHashSet();
        var standalone = new List<ExportEntry>();
        var covered = new Dictionary<ExportEntry, ExportEntry>();
        foreach (var instance in instances)
        {
            var parents = Parents(instance, local);
            if (parents.FirstOrDefault(bases.Contains) is { } baseMaterial) covered[instance] = baseMaterial;
            else if (parents.FirstOrDefault(instances.Contains) is { } parent) covered[instance] = parent;
            else standalone.Add(instance);
        }
        foreach (var instance in standalone)
        {
            token.ThrowIfCancellationRequested();
            string label = Step(instance.ObjectName.Instanced);
            var problem = await BuildAsync(instance, label, indexNoneGame, progress, token);
            if (problem == null) rebuilt.Add(instance);
            outcomes.Add((instance, problem));
        }
        foreach (var instance in instances.Where(covered.ContainsKey))
        {
            done++;
            // (the nearest of its parents that was built: a chain of them was all built by the first's. Instances that are each other's parents
            // were none of them built)
            var by = covered[instance];
            var chain = new HashSet<ExportEntry> { instance };
            while (chain.Add(by) && covered.TryGetValue(by, out var next)) by = next;
            outcomes.Add((instance, rebuilt.Contains(by) ? null : $"Its parent {by.ObjectName.Instanced} wasn't rebuilt."));
        }

        if (terrains.Count != 0)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report($"Rebuilding {terrains.Count} terrain{(terrains.Count == 1 ? "" : "s")}…");
            string problem = null;
            TerrainMaterialBuild build = null;
            try
            {
                build = TerrainMaterialBuild.Stage(destination, terrains, TerrainMaterialBuildScope.Full,
                    new() { AllMasks = true, IndexNoneGame = indexNoneGame }, loadedFiles);
                if (!build.IsEmpty)
                {
                    var compiling = build;
                    await Task.Run(() => compiling.CompileAsync(progress, token), token);
                    build.Apply(destination);
                }
            }
            catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
            {
                problem = error.Message;
            }
            finally
            {
                build?.Dispose();
            }
            foreach (var terrain in terrains) outcomes.Add((terrain, problem));
        }
    }

    //translates, writes and builds a material: null if it was rebuilt, otherwise why not
    private async Task<string> RebuildMaterialAsync(ExportEntry source, ExportEntry ported, string label, MEGame? indexNoneGame,
        IProgress<string> progress, CancellationToken token)
    {
        var target = destination.Game;
        // Where the game finds a stock material, it loads that one.
        if (MaterialGraphDocument.ArchiveFor(target).ContainsMaterialPath(ported.MemoryFullPath))
            return $"{target} has a material at its path, {ported.MemoryFullPath}, which the game loads in its place.";
        try
        {
            using var document = new MaterialGraphDocument(source);
            if (!document.GraphAvailable)
                return $"Its graph isn't available: it was cooked, and isn't one of {sourceGame}'s own materials.";
            var state = document.Snapshot();
            // (reading textures the source game's files have may take a while)
            var translation = await Task.Run(() => MaterialGraphTranslation.Translate(document, state, target, Metadata), token);
            if (!translation.Success) return string.Join(" ", translation.Refusals.Select(r => r.Message));
            using var edit = PackageEditScope.Begin(destination);
            document.WriteGraphOver(ported, translation.State, Place, out var replacedExpressions);
            edit.Complete();
            // The archive supplies fresh expressions, even when the package reuses an old export slot.
            if (document.IsStock && replacedExpressions.Length != 0)
                port.RelinkReport.RemoveAll(issue => issue is Relinker.IncompatiblePropertiesWarning &&
                    issue.Entry is ExportEntry expression && replacedExpressions.Contains(expression));
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            return error.Message;
        }
        try
        {
            return await BuildAsync(ported, label, indexNoneGame, progress, token);
        }
        catch (OperationCanceledException)
        {
            outcomes.Add((ported, "Its graph was translated, but the rebuild was cancelled before it was built."));
            throw;
        }
    }

    //builds a material or instance of the package's in place, with the package's static-permutation instances of it: null if it was, or why not
    private async Task<string> BuildAsync(ExportEntry export, string label, MEGame? indexNoneGame, IProgress<string> progress, CancellationToken token)
    {
        var stepProgress = progress == null ? null : new Progress<string>(message => progress.Report($"{label} · {message}"));
        try
        {
            using var document = new MaterialGraphDocument(export);
            // Instance builds resolve and validate their parent material's graph.
            if (!document.IsInstance && !document.GraphAvailable) return MaterialGraphDocument.GraphUnavailableMessage;
            using var build = await MaterialGraphBuild.CompileAsync(destination, document, document.Snapshot(), null, MaterialGraphBuildScope.MaterialAndInstances,
                stepProgress, token, loadedFiles: loadedFiles, indexNoneGame: indexNoneGame, withTerrains: false);
            build.Apply(destination);
            return null;
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            return error.Message;
        }
    }

    //instance's parents in its package, nearest first, up to one that isn't an instance or isn't the package's
    private static List<ExportEntry> Parents(ExportEntry instance, LocalExports local)
    {
        var parents = new List<ExportEntry>();
        var visited = new HashSet<ExportEntry> { instance };
        for (var current = instance; current.IsA("MaterialInstance");)
        {
            if (local.Of(current.GetProperty<ObjectProperty>("Parent")?.Value ?? 0) is not { } parent || !visited.Add(parent)) break;
            parents.Add(parent);
            current = parent;
        }
        return parents;
    }

    /// <summary>
    /// The counterpart in the package of an entry a source graph references (<see cref="MaterialGraphDocument.WriteGraphOver"/>): what the port made of
    /// it, or what the package has at its path, or else (a texture only the archived graph uses) the object at its path in the source game's files,
    /// ported in as the port would have
    /// </summary>
    private IEntry Place(IEntry entry)
    {
        if (InPackage(entry) is { } placed) return placed;
        string path = MaterialGraphDocument.MemoryPathOf(entry);
        if (sourceFiles.Find(entry) is not { } export) return null;
        using var options = PortOptions(port.Cache, port.TargetGameDonorDB);
        var issues = EntryExporter.ExportExportToPackage(export, destination, out var copy, port.Cache, options);
        if (issues.Count > 0) throw new InvalidDataException($"{path} couldn't be ported: {string.Join("; ", issues.Take(3).Select(i => i.Message))}");
        return copy;
    }

    /// <summary>
    /// How what a graph from another LE game uses is ported into a package that hasn't got it: with <paramref name="donors"/>, the package's game's
    /// objects to use in place of the other's (null for none), with imports ported memory-safe, since another game's often don't resolve in the
    /// package, and without shader maps, which another game's are no use for
    /// </summary>
    internal static RelinkerOptionsPackage PortOptions(PackageCache cache, ObjectInstanceDB donors) => new(cache)
    {
        IsCrossGame = true, TargetGameDonorDB = donors, PortImportsMemorySafe = true, PortShaderMaps = false
    };

    //what Place gives entry from what the package has: what the port made of it (or a donor), or what's at its path. Null if neither
    private IEntry InPackage(IEntry entry) =>
        port.CrossPackageMap.TryGetValue(entry, out var mapped) && mapped.FileRef == destination ? mapped
            : MaterialGraphDocument.EntryAtPath(destination, MaterialGraphDocument.MemoryPathOf(entry), entry.ClassName);

    /// <summary>
    /// The compilation metadata of the texture the build will sample for <paramref name="entry"/>, a texture of the source game, which may not be
    /// its own (<see cref="Place"/>): one the package has, or a donor, can be of another format. Null if it can't be read
    /// </summary>
    private Compiler.TextureCompilationMetadata Metadata(IEntry entry)
    {
        var placed = InPackage(entry);
        return placed == null ? sourceFiles.Metadata(entry) : MaterialGraphTranslation.ReadMetadata(placed, port.Cache);
    }

    public void Dispose()
    {
        sourceFiles.Dispose();
        loadedFiles.Dispose();
    }

    /// <summary>The source game's objects a graph references, found in its files, and the metadata of its textures</summary>
    private sealed class SourceFiles(MEGame game, PackageCache cache) : IDisposable
    {
        private readonly Dictionary<(string, string), ExportEntry> found = new();
        private IMEPackage scratch;
        private ObjectInstanceDB database;
        private bool databaseRead;

        public Compiler.TextureCompilationMetadata Metadata(IEntry entry)
        {
            try
            {
                return Find(entry) is { } texture ? MaterialGraphTranslation.MetadataOf(texture) : null;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                return null;
            }
        }

        /// <summary>
        /// <paramref name="entry"/>, if it's an export of a file, or else the export at its path in the game's files: one an import resolves to, or one
        /// the game's object database (<see cref="AppDirectories.GetObjectDatabasePath"/>) finds, if it has one (an object cooked only into levels, which
        /// no file is named for). Null if there's none. If resolving the import throws and the database has none, that's rethrown, and not kept
        /// </summary>
        public ExportEntry Find(IEntry entry)
        {
            if (entry is ExportEntry { FileRef.FilePath: { } file } export && File.Exists(file)) return export;
            string path = MaterialGraphDocument.MemoryPathOf(entry);
            if (found.TryGetValue((path, entry.ClassName), out var known)) return known;
            ExportEntry resolved = null;
            ExceptionDispatchInfo failure = null;
            try
            {
                scratch ??= MEPackageHandler.CreateMemoryEmptyPackage("CrossGameSource.pcc", game);
                var import = entry as ImportEntry ?? scratch.GetEntryOrAddImport(path, entry.ClassName) as ImportEntry;
                resolved = import == null ? null : EntryImporter.ResolveImport(import, cache);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // (the database may still find it, in a file the import doesn't name)
                failure = ExceptionDispatchInfo.Capture(error);
            }
            resolved ??= FromDatabase(path, entry.ClassName);
            if (resolved == null) failure?.Throw();
            found[(path, entry.ClassName)] = resolved;
            return resolved;
        }

        private ExportEntry FromDatabase(string path, string className)
        {
            if (!databaseRead)
            {
                databaseRead = true;
                string databasePath = AppDirectories.GetObjectDatabasePath(game);
                if (File.Exists(databasePath))
                {
                    using var stream = File.OpenRead(databasePath);
                    database = ObjectInstanceDB.Deserialize(game, stream);
                }
            }
            string root = MEDirectories.GetDefaultGamePath(game);
            foreach (string file in database?.GetFilesContainingObject(path) ?? [])
            {
                string full = Path.IsPathRooted(file) || root == null ? file : Path.Combine(root, file);
                if (File.Exists(full) && cache.GetCachedPackage(full) is { } package &&
                    MaterialGraphDocument.EntryAtPath(package, path, className) is ExportEntry export)
                    return export;
            }
            return null;
        }

        public void Dispose() => scratch?.Dispose();
    }
}
