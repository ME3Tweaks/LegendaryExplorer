using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using LegendaryExplorer.Tools.MaterialEditor;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Shaders;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// A level's pending material changes, which nothing writes to the level until a commit: a mirror of the level (<see cref="MirrorPackage"/>, in memory, at
/// the level's path, so its copies are at their objects' paths and its imports are the level's) that the material editor edits as its package. The level's
/// materials are brought in to be edited; materials, copies and instances are made there. What was saved there (<see cref="Saved"/>) the level gets at its
/// commit, at the same paths: a new one is copied in, one the level has is replaced; and each <see cref="Swap"/> changes the level's references from one
/// material to another. Until then the Level Editor draws them in the level's place, from a copy of it (<see cref="Published"/>), which the material
/// editor's saves don't touch while the scene is read on other threads. Its state is undone and redone whole (<see cref="Snapshot"/>,
/// <see cref="Restore"/>). Its objects are referred to as another file's, by <see cref="Key"/> and their paths (<see cref="ReferenceTo"/>), which are the
/// published copy's
/// </summary>
public sealed class MaterialWorkspace : IDisposable
{
    private MirrorPackage mirror;
    //what's drawn of it, and what Key refers to: a copy of the package as it was last published
    private IMEPackage published;
    //the material editor's saves the level gets, by path, in the order they were saved
    private List<string> saved = [];
    private List<Swap> swaps = [];
    //the level's materials brought in, by path, each with its data's hash when it was: a commit refuses to replace one that's changed since (edited elsewhere)
    private Dictionary<string, byte[]> brought = new(StringComparer.OrdinalIgnoreCase);
    //what other files' materials are copied in from, to be copied by the material editor
    private readonly PackageCache sources = new();
    private bool disposed;

    /// <summary>The level</summary>
    public IMEPackage Level { get; }
    /// <summary>The package the material editor edits</summary>
    public IMEPackage Package => mirror.Package;
    /// <summary>The copy of <see cref="Package"/> the levels draw and <see cref="Key"/> refers to, as it was last published (<see cref="Publish"/>)</summary>
    public IMEPackage Published => published;
    /// <summary>What a reference to one of its objects names as its file (<see cref="TemporaryPackages.Reserve"/>): it stays the same when it's restored</summary>
    public string Key { get; }

    /// <summary>A change of every reference the level has to the material at <paramref name="OldPath"/> (an export or an import, of <paramref name="OldClass"/>) to the one at <paramref name="NewPath"/>, saved here</summary>
    /// <param name="Kept">The paths of the level's instances it leaves on the old one (<see cref="SwapOf"/>), as they were when it was made</param>
    public sealed record Swap(string OldPath, string OldClass, string NewPath, IReadOnlyList<string> Kept);

    /// <summary>All of it, to go back to (<see cref="Restore"/>): the package's data (compressed), what was saved, the swaps, and what was brought in from the level</summary>
    public sealed record State(byte[] Data, IReadOnlyList<string> Saved, IReadOnlyList<Swap> Swaps, IReadOnlyDictionary<string, byte[]> Brought);

    /// <summary>The paths of what the level gets at its commit</summary>
    public IReadOnlyList<string> Saved => saved;
    public IReadOnlyList<Swap> Swaps => swaps;
    public bool HasChanges => saved.Count > 0 || swaps.Count > 0;
    /// <summary>
    /// Its state as it was last published or gone back to: what it is between material editor sessions (only they change it), so what one starts from
    /// </summary>
    public State Current { get; private set; }

    public MaterialWorkspace(IMEPackage level)
    {
        Level = level;
        mirror = new MirrorPackage(level, shaderMaps: true);
        try
        {
            Key = TemporaryPackages.Reserve(level, $"{Path.GetFileName(level.FilePath)}'s uncommitted materials");
            PublishSnapshot(out _);
        }
        catch
        {
            if (Key is not null) TemporaryPackages.Unreserve(Key);
            mirror.Dispose();
            sources.Dispose();
            throw;
        }
    }

    /// <summary>A reference to <paramref name="export"/>, one of <see cref="Package"/>'s, as another file's asset</summary>
    public AssetReference ReferenceTo(ExportEntry export) => AssetReference.InFile(Key, export.InstancedFullPath);

    /// <summary>Whether <paramref name="asset"/> is one of its objects</summary>
    public bool Holds(AssetReference asset) => asset is { IsExternal: true } && string.Equals(asset.SourceFile, Key, StringComparison.OrdinalIgnoreCase);

    /// <summary>The level's entry at the path of <paramref name="export"/>, one of its own, of its class: what it's a copy of, or will replace; or null</summary>
    public IEntry Counterpart(ExportEntry export) => mirror.Counterpart(export);

    /// <summary>
    /// The export here that the material editor opens to edit <paramref name="material"/>, as the level has or refers to it (<see cref="AssetReference"/>):
    /// one of its own, the level's brought in (with the level's static-permutation instances of it, which an edit in place recompiles), or a copy of one the level
    /// imports, or of another file's. One made here already is used again, with its edits. A copy of an import's or another file's isn't the level's to
    /// change, so it's saved only as a new material (<see cref="IsCopyOnly"/>). Called on the level's thread
    /// </summary>
    /// <param name="original">What it's of in the level: the level's export or import, or null for one that isn't the level's</param>
    public ExportEntry ToEdit(AssetReference material, PackageCache cache, out IEntry original)
    {
        original = null;
        if (Holds(material))
        {
            var own = Package.FindExport(material.SourcePath) ?? throw new InvalidOperationException($"{material.SourcePath} isn't among the uncommitted materials any more.");
            original = Counterpart(own);
            return own;
        }
        if (material.Entry is { } entry)
        {
            original = entry;
            if (entry is ExportEntry export)
            {
                var copy = (ExportEntry)mirror.Bring(export);
                foreach (var instance in StaticPermutationInstancesOf(export)) mirror.Bring(instance);
                RecordBrought();
                return copy;
            }
            return CopyOf(EntryImporter.ResolveImport((ImportEntry)entry, mirror.Loaded) ??
                throw new InvalidOperationException($"{entry.InstancedFullPath}, which {Path.GetFileName(Level.FilePath)} imports, can't be found."));
        }
        // Another file's: as committing it would copy it in, unless a file the level imports from has it
        return mirror.Bring(material) switch
        {
            ExportEntry copy => copy,
            ImportEntry import => CopyOf(EntryImporter.ResolveImport(import, mirror.Loaded) ?? throw new InvalidOperationException($"{material.Description} can't be found.")),
            _ => throw new InvalidOperationException($"{material.Description} can't be found.")
        };
    }

    /// <summary>
    /// The entry here that a new instance of <paramref name="material"/> (as the level has or refers to it) has as its parent: one of its own, the level's
    /// export brought in, an import of what the level imports, or another file's as committing it would copy it in. Called on the level's thread
    /// </summary>
    public IEntry ParentEntry(AssetReference material)
    {
        if (Holds(material))
            return Package.FindExport(material.SourcePath) ?? throw new InvalidOperationException($"{material.SourcePath} isn't among the uncommitted materials any more.");
        var parent = material.Entry is { } entry ? mirror.Bring(entry) : mirror.Bring(material);
        RecordBrought();
        return parent;
    }

    /// <summary>
    /// Records each of its materials the level has an export of, not recorded yet, as what it was brought in from, as that is now: what a commit checks
    /// is unchanged before replacing it. Called once something's brought in (with what it uses), and once the material editor has closed, which may have
    /// brought some in itself
    /// </summary>
    public void RecordBrought()
    {
        foreach (var own in Package.Exports.Where(e => e.IsA("MaterialInterface") && !brought.ContainsKey(e.InstancedFullPath)))
            if (Counterpart(own) is ExportEntry original) brought[own.InstancedFullPath] = SHA256.HashData(original.DataReadOnly);
    }

    //a copy of another file's material, here at the path the game has it in memory, made once (what's copied from it isn't the level's: IsCopyOnly)
    private ExportEntry CopyOf(ExportEntry export)
    {
        if (Package.Exports.FirstOrDefault(e => e.ClassName == export.ClassName &&
                e.MemoryFullPath.Equals(export.MemoryFullPath, StringComparison.OrdinalIgnoreCase)) is { } made) return made;
        using var edit = PackageEditScope.Begin(Package);
        var copy = AssetPorting.Port(export, Package, sources);
        edit.Complete();
        return copy;
    }

    //the level's instances with static permutations whose parents reach material through the level's exports
    private IEnumerable<ExportEntry> StaticPermutationInstancesOf(ExportEntry material) => Level.Exports.Where(e => e != material && HasOwnShaders(e) && Reaches(e, material)).ToList();

    /// <summary>
    /// Whether <paramref name="export"/> is a material instance with shaders of its own, compiled for its static parameters and its parent's graph: a swap
    /// leaves its parent as it is (<see cref="SwapOf"/>), as nothing recompiles it for the copy
    /// </summary>
    public static bool HasOwnShaders(ExportEntry export) => export.IsA("MaterialInstance") &&
        export.GetProperty<BoolProperty>("bHasStaticPermutationResource")?.Value == true;

    private static bool Reaches(ExportEntry instance, ExportEntry ancestor)
    {
        var visited = new HashSet<int>();
        for (var current = instance; current is not null && visited.Add(current.UIndex) && current.IsA("MaterialInstance");)
        {
            if (current.GetProperty<ObjectProperty>("Parent")?.ResolveToEntry(current.FileRef) is not ExportEntry next) return false;
            if (next == ancestor) return true;
            current = next;
        }
        return false;
    }

    /// <summary>
    /// Whether <paramref name="export"/>, one of its own, is saved only as a new material: it's a copy of a material the level imports or of another file's,
    /// neither saved here nor at the path of one of the level's exports (a copy of an import is at the import's path)
    /// </summary>
    public bool IsCopyOnly(ExportEntry export) => !saved.Contains(export.InstancedFullPath, StringComparer.OrdinalIgnoreCase) && Counterpart(export) is not ExportEntry;

    /// <summary>
    /// Whether <paramref name="path"/> is of an object directly in one of the level's actors, or in a component of one (a collection member's export is
    /// its component): a local one
    /// </summary>
    public bool IsInActor(string path) => ActorOuterOf(path) is not null;

    /// <summary>The level's actor, or component of one, that an object at <paramref name="path"/> is directly in (<see cref="IsInActor"/>); or null</summary>
    public ExportEntry ActorOuterOf(string path) => path.LastIndexOf('.') is > 0 and var dot && Level.FindEntry(path[..dot]) is ExportEntry outer &&
        (outer.IsA("Actor") || outer.IsA("ActorComponent") && outer.Parent is ExportEntry owner && owner.IsA("Actor")) ? outer : null;

    /// <summary>Throws why a new export can't be at <paramref name="path"/>: the level, or this, already has something there, or the level has its path in memory</summary>
    public void CheckNewPath(string path, bool local)
    {
        if (Level.FindEntry(path) is not null || Package.FindEntry(path) is not null) throw new ArgumentException($"'{path}' already exists.");
        // (a local one is in an actor, whose path is its path in memory)
        if (!local) NewExportPath.ForCopy(Level, path, null, out _, out _);
    }

    /// <summary>
    /// Makes a MaterialInstanceConstant of <paramref name="parent"/> (one of its entries) at <paramref name="path"/>: in the level's actor
    /// <paramref name="localTo"/> once it's committed, or in one of the level's packages if that's null. All or nothing
    /// </summary>
    public ExportEntry CreateInstance(IEntry parent, string path, ExportEntry localTo)
    {
        if (!parent.IsA("MaterialInterface")) throw new ArgumentException($"{parent.InstancedFullPath} is a {parent.ClassName}, not a material, so it can't have an instance.");
        Tools.MaterialEditor.MaterialInstanceParameters.ThrowIfCannotCreateInstance(parent, sources);
        CheckNewPath(path, localTo is not null);
        string[] segments = path.Split('.');
        using var edit = PackageEditScope.Begin(Package);
        IEntry outer;
        if (localTo is null) outer = mirror.ParentFor(path);
        else
        {
            // The actor isn't brought in: its path is made of packages, and the commit puts the instance in the level's actor at that path
            outer = null;
            foreach (string segment in segments[..^1])
                outer = Package.FindEntry(outer is null ? segment : $"{outer.InstancedFullPath}.{segment}") ??
                        Package.CreatePackageExport(NameReference.FromInstancedString(segment), outer, forcedExport: false);
        }
        var instance = new ExportEntry(Package, outer, NameReference.FromInstancedString(segments[^1]))
        {
            Class = Package.GetEntryOrAddImport("Engine.MaterialInstanceConstant", "Class")
        };
        if (localTo is null) instance.ObjectFlags |= UnrealFlags.EObjectFlags.Public | UnrealFlags.EObjectFlags.Standalone;
        Package.AddExport(instance);
        instance.WriteProperty(new ObjectProperty(parent.UIndex, "Parent"));
        edit.Complete();
        return instance;
    }

    /// <summary>The hashes of its materials' data, by path: what <see cref="ChangedSince"/> compares with</summary>
    public Dictionary<string, byte[]> MaterialHashes()
    {
        var hashes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        //(one per path: a second at one, of another class, the commit refuses)
        foreach (var material in Package.Exports.Where(e => e.IsA("MaterialInterface"))) hashes.TryAdd(material.InstancedFullPath, SHA256.HashData(material.DataReadOnly));
        return hashes;
    }

    /// <summary>Its materials made, or changed, since <paramref name="before"/> (<see cref="MaterialHashes"/>): what the material editor saved meanwhile</summary>
    public IEnumerable<string> ChangedSince(Dictionary<string, byte[]> before) => MaterialHashes()
        .Where(now => !before.TryGetValue(now.Key, out var was) || !was.AsSpan().SequenceEqual(now.Value)).Select(now => now.Key);

    /// <summary>Has the level not get what's at <paramref name="path"/> at its commit after all (it's left here, unused)</summary>
    public void Unsave(string path) => saved.RemoveAll(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));

    /// <summary>Has the level get what's at <paramref name="paths"/> at its commit</summary>
    public void Save(IEnumerable<string> paths)
    {
        foreach (string path in paths)
            if (!saved.Contains(path, StringComparer.OrdinalIgnoreCase)) saved.Add(path);
    }

    /// <summary>Has the level's references to <paramref name="old"/>, its entry, be to <paramref name="replacement"/>, one saved here, once it's committed</summary>
    /// <param name="kept">What it leaves on <paramref name="old"/> (<see cref="SwapOf"/>), if its caller has found it; found if null</param>
    public void AddSwap(IEntry old, ExportEntry replacement, IEnumerable<ExportEntry> kept = null)
    {
        kept ??= SwapOf(old, replacement).Kept;
        swaps.RemoveAll(s => IsOf(s, old));
        swaps.Add(new(old.InstancedFullPath, old.ClassName, replacement.InstancedFullPath, kept.Select(k => k.InstancedFullPath).ToList()));
    }

    private static bool IsOf(Swap swap, IEntry old) => swap.OldClass == old.ClassName && swap.OldPath.Equals(old.InstancedFullPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>The level's instances a swap of <paramref name="old"/>, its entry, leaves on it (<see cref="SwapOf"/>); null if it isn't swapped, or leaves none</summary>
    public IReadOnlySet<ExportEntry> KeptBySwapOf(IEntry old) => swaps.LastOrDefault(s => IsOf(s, old)) is { Kept.Count: > 0 } swap
        ? swap.Kept.Select(path => Level.FindExport(path)).OfType<ExportEntry>().ToHashSet()
        : null;

    public State Snapshot() => StateOf(DataOf(Package));

    private State StateOf(byte[] package) =>
        new(Compress(package), saved.ToList(), swaps.ToList(), new Dictionary<string, byte[]>(brought, StringComparer.OrdinalIgnoreCase));

    private static byte[] DataOf(IMEPackage package)
    {
        using var data = package.SaveToStream(false);
        return data.ToArray();
    }

    // (kept by the history, a state each session: compressed, as its shaders are most of it)
    private static byte[] Compress(byte[] package)
    {
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(package);
        return compressed.ToArray();
    }

    private static byte[] Decompress(State state)
    {
        using var compressed = new MemoryStream(state.Data);
        using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
        using var package = new MemoryStream();
        zlib.CopyTo(package);
        return package.ToArray();
    }

    //a package of the level's path read from package, a saved one's data
    private IMEPackage Open(byte[] package)
    {
        using var stream = new MemoryStream(package);
        return MEPackageHandler.OpenMEPackageFromStream(stream, Level.FilePath);
    }

    //a mirror of the level read from package, a saved one's data
    private MirrorPackage OpenMirror(byte[] package)
    {
        var opened = Open(package);
        try
        {
            return MirrorPackage.Of(Level, opened, shaderMaps: true);
        }
        catch
        {
            opened.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Has the levels draw <paramref name="state"/>, a <see cref="Snapshot"/>, from a new copy: returns the copy they drew until now, for its caller to let
    /// go of once nothing draws from it
    /// </summary>
    public IMEPackage Publish(State state) => Draw(Open(Decompress(state)), state);

    /// <summary>
    /// Has the levels draw what it is now (once the material editor has closed), from a new copy, whose state (<see cref="Snapshot"/>) is
    /// <paramref name="state"/>: returns the copy they drew until now (<see cref="Publish"/>)
    /// </summary>
    public IMEPackage PublishSnapshot(out State state)
    {
        byte[] package = DataOf(Package);
        state = StateOf(package);
        return Draw(Open(package), state);
    }

    //has the levels draw drawn, a copy of state, from now on: returns the copy drawn until now
    private IMEPackage Draw(IMEPackage drawn, State state)
    {
        var replaced = published;
        published = drawn;
        TemporaryPackages.Assign(Key, published);
        Current = state;
        return replaced;
    }

    /// <summary>
    /// Goes back to <paramref name="state"/>, which is published (<see cref="Publish"/>): returns the copy that was drawn until now. If it can't be, it's
    /// as it was
    /// </summary>
    public IMEPackage Restore(State state)
    {
        byte[] package = Decompress(state);
        var restored = OpenMirror(package);
        IMEPackage drawn;
        try
        {
            drawn = Open(package);
        }
        catch
        {
            restored.Dispose();
            throw;
        }
        Use(restored, state);
        return Draw(drawn, state);
    }

    /// <summary>
    /// Goes back to <paramref name="state"/>, the one that's drawn (<see cref="Current"/>), in what the material editor edits only: once a session that
    /// changed nothing, or couldn't start, has brought things in. Nothing that's drawn changes. If it can't be, it's as it was
    /// </summary>
    public void RestoreEdited(State state)
    {
        Use(OpenMirror(Decompress(state)), state);
        Current = state;
    }

    //(only the material editor, which is closed, used the mirror it replaces)
    private void Use(MirrorPackage restored, State state)
    {
        mirror.Dispose();
        mirror = restored;
        saved = [.. state.Saved];
        swaps = [.. state.Swaps];
        brought = new(state.Brought, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Once a commit has written it: it starts again empty, which is published. Returns the copy that was drawn until now (<see cref="Publish"/>). If it
    /// can't be, it's as it was
    /// </summary>
    public IMEPackage Clear()
    {
        var empty = new MirrorPackage(Level, shaderMaps: true);
        State state;
        IMEPackage drawn;
        try
        {
            byte[] package = DataOf(empty.Package);
            state = new(Compress(package), [], [], new Dictionary<string, byte[]>());
            drawn = Open(package);
        }
        catch
        {
            empty.Dispose();
            throw;
        }
        Use(empty, state);
        return Draw(drawn, state);
    }

    /// <summary>
    /// What the level's references to <paramref name="entry"/>, one of its entries, are to once it's committed, as one of these objects
    /// (<see cref="ReferenceTo"/>): the copy a swap changes them to (but for <paramref name="child"/>, an instance of it the swap leaves on it), or what was
    /// saved at its path to replace it. Null if it's neither swapped nor replaced
    /// </summary>
    public AssetReference ReplacementOf(IEntry entry, ExportEntry child = null)
    {
        string path = swaps.LastOrDefault(s => IsOf(s, entry) && !(child is not null && s.Kept.Contains(child.InstancedFullPath, StringComparer.OrdinalIgnoreCase)))?.NewPath
            ?? (entry is ExportEntry && saved.Contains(entry.InstancedFullPath, StringComparer.OrdinalIgnoreCase) ? entry.InstancedFullPath : null);
        return path is not null && published.FindExport(path) is not null ? AssetReference.InFile(Key, path) : null;
    }

    /// <summary>
    /// What the level has for <paramref name="entry"/> once committed, for deciding whether the game can draw it somewhere: what replaces it here
    /// (<see cref="ReplacementOf"/>), as published, if it's one of the level's entries that's replaced or swapped; otherwise <paramref name="entry"/> itself
    /// </summary>
    public IEntry CommittedOf(IEntry entry, PackageCache cache) =>
        entry?.FileRef == Level && ReplacementOf(entry)?.Find(cache) is { } replacement ? replacement : entry;

    /// <summary>The published copy (<see cref="Published"/>) of <paramref name="own"/>, one of its own, or null if it hasn't been published</summary>
    public ExportEntry PublishedCopyOf(ExportEntry own) => published.FindEntry(own.InstancedFullPath, own.ClassName) as ExportEntry;

    /// <summary>
    /// What the level's meshes draw in place of what: each of the level's materials something saved here replaces, as what replaces it; each one a swap changes
    /// references from, as what they change to, but as the parent of the instances it leaves (<see cref="Swap.Kept"/>). What replaces them is the published
    /// copy's (<see cref="Published"/>). Called on the level's thread
    /// </summary>
    public IEnumerable<(ExportEntry Original, ExportEntry Replacement, IReadOnlySet<ExportEntry> KeptBy)> Substitutions(PackageCache cache)
    {
        foreach (string path in saved)
            if (published.FindExport(path) is { } own && Counterpart(own) is ExportEntry original)
                yield return (original, own, null);
        foreach (var swap in swaps)
        {
            var old = Level.FindEntry(swap.OldPath, swap.OldClass);
            var drawn = old as ExportEntry ?? (old is ImportEntry import ? EntryImporter.ResolveImport(import, cache) : null);
            if (drawn is not null && published.FindExport(swap.NewPath) is { } replacement) yield return (drawn, replacement, KeptBySwapOf(old));
        }
    }

    /// <summary>
    /// The first part of a commit of it, inside the commit's scope, before the actors' assets are copied in or anything refers to them: copies what was
    /// saved into the level, at its paths. One that replaces the level's is copied in beside it, which is renamed out of the way: <see cref="Commit.Finish"/>,
    /// once the actors are written, has everything refer to its replacement and trashes it
    /// </summary>
    public Commit BeginCommit(PackageCache commitSources)
    {
        var replaced = new List<(ExportEntry Old, ExportEntry New)>();
        // Materials before the instances of them, and parents before children: each copy finds what it uses in the level by path
        foreach (var own in OrderedSaves())
        {
            string path = own.InstancedFullPath;
            var old = Level.FindExport(path);
            if (old is not null && old.ClassName != own.ClassName)
                throw new InvalidOperationException($"{Path.GetFileName(Level.FilePath)} already has a {old.ClassName} at {path}, so the {own.ClassName} saved there can't replace it.");
            // Only what was brought in, as it was: committing over a change made elsewhere since would undo it
            if (old is not null)
            {
                if (!brought.TryGetValue(path, out var hash))
                    throw new InvalidOperationException($"{Path.GetFileName(Level.FilePath)} has had a {old.ClassName} made at {path} since the {own.ClassName} saved there was made, so it can't be committed. Undo making it, and make it at another path.");
                if (!hash.AsSpan().SequenceEqual(SHA256.HashData(old.DataReadOnly)))
                    throw new InvalidOperationException($"{path} has changed in {Path.GetFileName(Level.FilePath)} since its edits were begun (it was edited elsewhere), so committing them would undo that. Undo them, and make them again.");
            }
            if (old is not null) old.ObjectName = FreeName(old);
            var parent = own.Parent is null ? null : Level.FindEntry(own.Parent.InstancedFullPath) ?? MissingParent(own);
            var copy = AssetPorting.Port(own, Level, commitSources, parent, keepImports: true);
            if (!copy.InstancedFullPath.Equals(path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{path} couldn't be copied to its path: it was copied to {copy.InstancedFullPath}.");
            if (old is not null) replaced.Add((old, copy));
        }
        return new Commit(this, replaced);
    }

    // A new package is made for one in a package the level hasn't got (the copy makes it at its path, with a null parent). But one local to an actor the
    // level no longer has there (deleted, or a decal moved to the level it's projected onto) would be in a package made at the actor's path, in the level
    // object or another actor, so it can't be committed
    private IEntry MissingParent(ExportEntry own)
    {
        for (var outer = own.Parent; outer is not null; outer = outer.Parent)
        {
            if (Level.FindEntry(outer.InstancedFullPath) is not { } existing) continue;
            if (existing.ClassName == "Package") return null;
            throw new InvalidOperationException($"{own.InstancedFullPath} can't be committed: it's local to {own.Parent.InstancedFullPath}, which isn't in " +
                $"{Path.GetFileName(Level.FilePath)} any more (it was deleted, or it's a decal moving to the level it's projected onto). Undo making it, or keep the actor in this level.");
        }
        return null;
    }

    private IEnumerable<ExportEntry> OrderedSaves()
    {
        var exports = saved.Select(path => Package.FindExport(path) ?? throw new InvalidOperationException($"{path} isn't among the uncommitted materials.")).ToList();
        var byPath = exports.ToDictionary(e => e.InstancedFullPath, StringComparer.OrdinalIgnoreCase);
        int Depth(ExportEntry export)
        {
            int depth = 0;
            var visited = new HashSet<ExportEntry>();
            for (var current = export; current is not null && visited.Add(current); depth++)
                current = current.GetProperty<ObjectProperty>("Parent")?.ResolveToEntry(Package) is { } parent && byPath.TryGetValue(parent.InstancedFullPath, out var next) ? next : null;
            return depth;
        }
        return exports.OrderBy(Depth);
    }

    //a name for an export being replaced, which nothing else in its outer has
    private static NameReference FreeName(ExportEntry export)
    {
        for (int number = 1; ; number++)
        {
            var name = new NameReference($"{export.ObjectName.Name}_LEXReplaced", number);
            string path = export.Parent is null ? name.Instanced : $"{export.Parent.InstancedFullPath}.{name.Instanced}";
            if (export.FileRef.FindEntry(path) is null) return name;
        }
    }

    /// <summary>A commit of a workspace under way (<see cref="BeginCommit"/>)</summary>
    public sealed class Commit(MaterialWorkspace workspace, List<(ExportEntry Old, ExportEntry New)> replaced)
    {
        /// <summary>Once it's finished: the level's materials it made or replaced, at the paths they were saved at</summary>
        public IReadOnlyList<ExportEntry> Changed { get; private set; } = [];

        /// <summary>
        /// The rest of it, inside the commit's scope, once the actors are written: what referred to a replaced material refers to its replacement, which
        /// trashes it; each swap's references are changed (<see cref="SwapOf"/>); and the level's shader cache keeps only what it uses
        /// </summary>
        public void Finish()
        {
            var level = workspace.Level;
            // (each batch's references found in one scan of the level)
            var users = ReferencesTo(replaced.Select(r => ((IEntry)r.Old, r.New)).ToList());
            foreach (var (old, replacement) in replaced)
            {
                ReplaceReferences(users[old], old, replacement);
                EntryPruner.TrashEntriesAndDescendants([old]);
            }
            var swapped = workspace.swaps.Select(swap =>
            {
                var old = level.FindEntry(swap.OldPath, swap.OldClass);
                var replacement = level.FindExport(swap.NewPath);
                if (old is null || replacement is null) throw new InvalidOperationException($"{swap.OldPath}'s references couldn't be changed to {swap.NewPath}: one of them isn't in {Path.GetFileName(level.FilePath)}.");
                return (Old: old, New: replacement);
            }).ToList();
            users = ReferencesTo(swapped);
            foreach (var (old, replacement) in swapped) ReplaceReferences(SwapOf(old, users[old]).Swapped, old, replacement);
            if (workspace.saved.Count > 0) ShaderCacheManipulator.CompactSeekFreeShaderCaches(level, localOnly: true);
            Changed = workspace.saved.Select(path => level.FindExport(path)).OfType<ExportEntry>().ToList();
        }
    }

    /// <summary>
    /// What a swap of <paramref name="source"/> for <paramref name="replacement"/> changes (<see cref="ReferencesTo"/>), and what it leaves: an instance with
    /// shaders of its own (<see cref="HasOwnShaders"/>), or one that others with shaders of their own inherit from, keeps it, as their shaders are compiled
    /// for it
    /// </summary>
    public static (List<ExportEntry> Swapped, List<ExportEntry> Kept) SwapOf(IEntry source, ExportEntry replacement) => SwapOf(source, ReferencesTo(source, replacement));

    //(users: its references, ReferencesTo)
    private static (List<ExportEntry> Swapped, List<ExportEntry> Kept) SwapOf(IEntry source, List<ExportEntry> users)
    {
        var ownShaders = source.FileRef.Exports.Where(HasOwnShaders).ToList();
        var kept = users.Where(user => HasOwnShaders(user) || user.IsA("MaterialInstance") && ownShaders.Any(instance => Reaches(instance, user))).ToList();
        return (users.Except(kept).ToList(), kept);
    }

    /// <summary>
    /// The exports of their level drawn with any of <paramref name="materials"/>, the level's own, or with an instance of the level's inheriting from one:
    /// each in an actor that refers to one (a component's override, a decal's material, a spline point's), or to a terrain layer setup that does through
    /// its terrain material (a terrain); and each that draws a mesh of the level's that has one in a slot it doesn't override. What a bake reads them through
    /// </summary>
    public static HashSet<ExportEntry> DrawnWith(IEnumerable<ExportEntry> materials)
    {
        var drawn = new HashSet<ExportEntry>();
        var seen = new HashSet<ExportEntry>();
        var meshSlots = new Dictionary<ExportEntry, HashSet<int>>();
        var parsed = new Dictionary<ExportEntry, ObjectBinary>();
        // A wave of materials at a time, each a single scan of the package (each instance found inheriting from one is in the next)
        for (var wave = materials.Where(seen.Add).ToList(); wave.Count > 0;)
        {
            var next = new List<ExportEntry>();
            foreach (var (entry, users) in wave.Cast<IEntry>().ToList().GetEntriesThatReferenceThese())
            {
                //(a material, or another of the level's objects outside its actors that uses one)
                var material = (ExportEntry)entry;
                foreach (var user in users.Keys.OfType<ExportEntry>())
                {
                    //(its own expressions)
                    if (user.IsDescendantOf(material)) continue;
                    if (user.IsA("MaterialInterface"))
                    {
                        if (user.GetProperty<ObjectProperty>("Parent")?.Value == material.UIndex && seen.Add(user)) next.Add(user);
                    }
                    else if (user.ClassName is "StaticMesh" or "SkeletalMesh")
                    {
                        if (!meshSlots.TryGetValue(user, out var slots)) meshSlots[user] = slots = [];
                        slots.UnionWith(SlotsOf(user, material, parsed));
                    }
                    else if (InAnActor(user)) drawn.Add(user);
                    // A terrain draws with its layer setups' terrain materials' materials: what uses those is found as an instance's users are. (Nothing
                    // else outside an actor, such as Kismet setting a material, draws with one)
                    else if (DrawsThrough(user) && seen.Add(user)) next.Add(user);
                }
            }
            wave = next;
        }
        // What draws each mesh, in one scan: one that overrides none of the slots it has a changed material in
        if (meshSlots.Count > 0)
            foreach (var (mesh, users) in meshSlots.Keys.Cast<IEntry>().ToList().GetEntriesThatReferenceThese())
                foreach (var user in users.Keys.OfType<ExportEntry>())
                {
                    var overrides = user.GetProperty<ArrayProperty<ObjectProperty>>("Materials");
                    if (meshSlots[(ExportEntry)mesh].Any(slot => overrides is null || slot >= overrides.Count || overrides[slot].Value == 0)) drawn.Add(user);
                }
        return drawn;
    }

    private static bool DrawsThrough(ExportEntry export) => export.IsA("TerrainMaterial") || export.IsA("TerrainLayerSetup");

    private static bool InAnActor(ExportEntry export)
    {
        for (var outer = export; outer is not null; outer = outer.Parent as ExportEntry)
            if (outer.IsA("Actor")) return true;
        return false;
    }

    //the slots of mesh, a level's, that have material (parsed: the meshes read so far)
    private static IEnumerable<int> SlotsOf(ExportEntry mesh, ExportEntry material, Dictionary<ExportEntry, ObjectBinary> parsed)
    {
        if (!parsed.TryGetValue(mesh, out var binary)) parsed[mesh] = binary = mesh.ClassName == "StaticMesh" ? ObjectBinary.From<StaticMesh>(mesh) : ObjectBinary.From<SkeletalMesh>(mesh);
        return binary is StaticMesh staticMesh
            ? staticMesh.LODModels.SelectMany(lod => lod.Elements).Where(e => e.Material == material.UIndex).Select(e => e.MaterialIndex)
            : ((SkeletalMesh)binary).Materials.Select((m, slot) => (Material: (int)m, Slot: slot)).Where(m => m.Material == material.UIndex).Select(m => m.Slot);
    }

    /// <summary>
    /// The exports of <paramref name="source"/>'s package that refer to it, other than its own objects and <paramref name="replacement"/>'s: what using
    /// <paramref name="replacement"/> in its place everywhere changes
    /// </summary>
    public static List<ExportEntry> ReferencesTo(IEntry source, ExportEntry replacement) => ReferencesTo([(source, replacement)])[source];

    //ReferencesTo of each source, all of one package's, found in a single scan of it
    private static Dictionary<IEntry, List<ExportEntry>> ReferencesTo(IReadOnlyList<(IEntry Source, ExportEntry Replacement)> pairs)
    {
        if (pairs.Count == 0) return [];
        var found = pairs.Select(p => p.Source).ToList().GetEntriesThatReferenceThese();
        return pairs.ToDictionary(p => p.Source, p => found[p.Source].Keys.OfType<ExportEntry>()
            .Where(e => e != p.Replacement && !e.IsDescendantOf(p.Source) && !e.IsDescendantOf(p.Replacement)).ToList());
    }

    /// <summary>Changes every reference to <paramref name="source"/> in <paramref name="references"/> (<see cref="ReferencesTo"/>), properties and binary, to <paramref name="replacement"/></summary>
    public static void ReplaceReferences(IEnumerable<ExportEntry> references, IEntry source, ExportEntry replacement)
    {
        foreach (var export in references)
        {
            bool changed = false;
            int Swap(int uIndex)
            {
                if (uIndex != source.UIndex) return uIndex;
                changed = true;
                return replacement.UIndex;
            }
            var properties = export.GetProperties();
            AssetPorting.ForEachReference(properties, Swap);
            if (changed) export.WriteProperties(properties);
            changed = false;
            // (one with no binary has none to read)
            if (export.DataSize > export.propsEnd() && ObjectBinary.From(export) is { } binary)
            {
                binary.ForEachUIndex(export.Game, new AssetPorting.Renumber(Swap));
                if (changed) export.WriteBinary(binary);
            }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        TemporaryPackages.Unreserve(Key);
        mirror.Dispose();
        published.Dispose();
        sources.Dispose();
    }
}
