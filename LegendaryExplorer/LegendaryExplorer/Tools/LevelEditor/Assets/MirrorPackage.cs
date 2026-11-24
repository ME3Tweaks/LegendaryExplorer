using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// A package in memory only, holding copies of the level's objects that something is made from, brought in as they're needed (<see cref="Bring"/>):
/// what a preview or a compile is made in, so that it reads only those, and never changes or holds the level. It has the level's file path (it's never
/// saved to it, nor opened as the level; one saved to memory and opened again is one too, <see cref="Of"/>), so its imports are found as the level's are,
/// and its copies are at their objects' paths: an object and its copy are found from each other by path. What the level imports, it imports too. A commit doesn't copy from it: it writes the level, and finds there what it
/// made here (<see cref="Counterpart"/>)
/// </summary>
public sealed class MirrorPackage : IDisposable
{
    //what other files' assets chosen for the level are read from: never another tool's copy of a file, which may have unsaved edits
    private readonly PackageCache sources = new();
    private readonly bool shaderMaps;
    private readonly bool ownsLoaded;
    //the level's exports copied here, by UIndex, each with its path, class and data's hash when it was; null if it isn't kept (IsBehind)
    private readonly Dictionary<int, (string Path, string Class, byte[] Hash)> copied;
    private bool disposed;

    /// <summary>The level it mirrors</summary>
    public IMEPackage Level { get; }
    /// <summary>The package</summary>
    public IMEPackage Package { get; }

    /// <summary>
    /// Where the files the level's imports are found in (EntryImporter.ResolveImport) are opened, from disk: the game has them loaded whenever it has the level, so what's of one of them is brought in as an import of it
    /// </summary>
    public PackageCache Loaded { get; }

    /// <param name="shaderMaps">Whether a material brought in comes with its shader maps, which drawing it uses, but recompiling it doesn't</param>
    /// <param name="loaded">
    /// <see cref="Loaded"/>, kept by the caller to share between mirrors of the level: used on one thread at a time. The mirror's own if null
    /// </param>
    /// <param name="tracksChanges">Whether it's kept while the level changes, which <see cref="IsBehind"/> tells it's behind: it keeps each copy's hash</param>
    public MirrorPackage(IMEPackage level, bool shaderMaps, PackageCache loaded = null, bool tracksChanges = false)
        : this(level, MEPackageHandler.CreateMemoryEmptyPackage(level.FilePath, level.Game), shaderMaps, loaded, tracksChanges)
    {
        try
        {
            TemporaryPackages.ImportAs(Package, level);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private MirrorPackage(IMEPackage level, IMEPackage package, bool shaderMaps, PackageCache loaded, bool tracksChanges)
    {
        Level = level;
        this.shaderMaps = shaderMaps;
        copied = tracksChanges ? [] : null;
        ownsLoaded = loaded == null;
        Loaded = loaded ?? new PackageCache();
        Package = package;
    }

    /// <summary>
    /// A mirror of <paramref name="level"/> that's <paramref name="package"/>, a mirror's package saved and opened again (whose imports are found as the
    /// level's, as it was made to), which it then owns
    /// </summary>
    public static MirrorPackage Of(IMEPackage level, IMEPackage package, bool shaderMaps)
    {
        if (!string.Equals(package.FilePath, level.FilePath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A level's mirror has the level's path.", nameof(package));
        return new MirrorPackage(level, package, shaderMaps, null, false);
    }

    /// <summary>
    /// The entry here that is <paramref name="entry"/>, an entry of the level or of a file it imports from (<see cref="Loaded"/>): the one already at its
    /// path, or a new import, as the level imports it, of an import or of another file's object, or a copy of the level's export with the level's objects it
    /// uses, whose imports stay imports. A copy is made whole or not at all. Called on the thread that owns <paramref name="entry"/>'s package. Null for
    /// null
    /// </summary>
    public IEntry Bring(IEntry entry)
    {
        if (entry == null || entry.FileRef == Package) return entry;
        bool level = entry.FileRef == Level;
        if (!level && !Loads(entry.FileRef))
            throw new ArgumentException($"{entry.InstancedFullPath} is in {Path.GetFileName(entry.FileRef.FilePath)}, which " +
                $"{Path.GetFileName(Level.FilePath)} doesn't import from.", nameof(entry));
        if (!level || entry is not ExportEntry export) return AssetPorting.ImportOf(entry, Package);
        if (Package.FindEntry(export.InstancedFullPath, export.ClassName) is { } existing) return existing;
        int before = Package.ExportCount;
        using var edit = PackageEditScope.Begin(Package);
        var copy = AssetPorting.Port(export, Package, sources, OuterOf(export), keepImports: true, shaderMaps: shaderMaps);
        if (!string.Equals(copy.InstancedFullPath, export.InstancedFullPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{export.InstancedFullPath} couldn't be copied at its path: it was copied to {copy.InstancedFullPath}.");
        edit.Complete();
        // (with what it uses. Not the shader cache its shader maps were copied to, which has only those of the level's: a copied material's own change is
        // what makes its maps the mirror's stale)
        if (copied != null)
            foreach (var made in Package.Exports.Skip(before).Where(e => e.ClassName != "ShaderCache"))
                if (Level.FindExport(made.InstancedFullPath, made.ClassName) is { } original)
                    copied[original.UIndex] = (original.InstancedFullPath, original.ClassName, Hash(original));
        return copy;
    }

    /// <summary>
    /// Where a copy of the level's <paramref name="export"/> goes: null for one that isn't in the level object, whose copy makes its outers as it's copied; for
    /// one in it (an instance local to an actor), what's here at its outer's path, made of packages as needed, as a new one's is
    /// (<see cref="MaterialWorkspace.CreateInstance"/>). Copying the actor would bring the level object, and the level's actors, with it
    /// </summary>
    private IEntry OuterOf(ExportEntry export)
    {
        var outers = new List<IEntry>();
        for (var outer = export.Parent; outer is not null; outer = outer.Parent) outers.Insert(0, outer);
        if (!outers.Any(o => o.ClassName == "Level")) return null;
        IEntry parent = null;
        foreach (var outer in outers)
            parent = Package.FindEntry(outer.InstancedFullPath) ??
                     Package.CreatePackageExport(outer.ObjectName, parent, forcedExport: outer is ExportEntry { ClassName: "Package", IsForcedExport: true });
        return parent;
    }

    /// <summary>
    /// Whether the level's export <paramref name="uIndex"/> was copied here (<see cref="Bring(IEntry)"/>) and has changed since: its data, or its path (a
    /// rename or a move, after which its copy isn't at its path), or it's gone. Only a mirror that tracks changes knows. Called on the level's thread
    /// </summary>
    public bool IsBehind(int uIndex) => copied != null && copied.TryGetValue(uIndex, out var copy) &&
        (Level.GetEntry(uIndex) is not ExportEntry levelExport || copy.Class != levelExport.ClassName ||
         !copy.Path.Equals(levelExport.InstancedFullPath, StringComparison.OrdinalIgnoreCase) || !copy.Hash.AsSpan().SequenceEqual(Hash(levelExport)));

    private static byte[] Hash(ExportEntry export) => SHA256.HashData(export.DataReadOnly);

    /// <summary>
    /// The entry here that is <paramref name="asset"/>, another file's chosen for the level, as committing a reference to it makes it in the level
    /// (<see cref="AssetPorting.Copy"/>): what the level has at its path is used, so it's that that's brought in (or the commit's refusal, for one of
    /// another class); otherwise the asset, copied. A copy is made whole or not at all. Called on the level's thread
    /// </summary>
    public IEntry Bring(AssetReference asset)
    {
        // One of a file the level imports from is only imported, so it's read where the level's imports are (another file's is in a package of its own:
        // AssetPackage). Finding what the level has changes nothing there
        var files = EntryImporter.IsSafeToImportFrom(asset.SourceFile, Level) ? Loaded : sources;
        // (where it's found is the same for the mirror as for the level, whose path it has)
        var located = AssetPorting.Locate(asset, Level, files);
        if (Level.FindEntry(located.Path) is not null) return Bring(AssetPorting.Copy(asset, located, Level, files));
        using var edit = PackageEditScope.Begin(Package);
        var entry = AssetPorting.Copy(asset, located, Package, files);
        edit.Complete();
        return entry;
    }

    //(a file a safe-to-import one's found in, such as Startup, may be opened by another cache)
    private bool Loads(IMEPackage file) => Loaded.Cache.TryGetValue(file.FilePath, out var opened) && opened == file ||
        EntryImporter.IsSafeToImportFrom(file.FilePath, Package);

    /// <summary>
    /// The entry here that a new export at <paramref name="path"/> (a path in the level, matched as the level matches it, ignoring case) goes in, with
    /// those of its path it lacks: the level's object at each, as a package of its name, or brought in if it's another object; otherwise a package as
    /// typed. Null for the top level. Called on the level's thread
    /// </summary>
    public IEntry ParentFor(string path)
    {
        string[] segments = path.Split('.');
        IEntry parent = null;
        for (int i = 0; i < segments.Length - 1; i++)
        {
            string prefix = string.Join('.', segments[..(i + 1)]);
            // (a package is made, not brought in: porting one brings all it holds)
            parent = Package.FindEntry(prefix) ?? Level.FindEntry(prefix) switch
            {
                ExportEntry { ClassName: "Package" } package => Package.CreatePackageExport(package.ObjectName, parent, forcedExport: package.IsForcedExport),
                { } other => Bring(other),
                null => Package.CreatePackageExport(NameReference.FromInstancedString(segments[i]), parent, forcedExport: false)
            };
        }
        return parent;
    }

    /// <summary>The level's entry that <paramref name="entry"/>, one of this package's, is a copy of, or will be once a commit has made it: one of its class at its path, or null</summary>
    public IEntry Counterpart(IEntry entry) => entry.FileRef == Level ? entry : Level.FindEntry(entry.InstancedFullPath, entry.ClassName);

    /// <summary>
    /// <see cref="Counterpart"/>, or for an import the level hasn't got (an object of a file it imports from, or one a compile added), a new import of
    /// it in the level. Called while the level is being committed to
    /// </summary>
    public IEntry CounterpartOrImport(IEntry entry) => Counterpart(entry) ??
        (entry is ImportEntry import ? Level.GetEntryOrAddImport(import.InstancedFullPath, import.ClassName, import.PackageFile) : null);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        sources.Dispose();
        if (ownsLoaded) Loaded.Dispose();
        Package?.Dispose();
    }
}
