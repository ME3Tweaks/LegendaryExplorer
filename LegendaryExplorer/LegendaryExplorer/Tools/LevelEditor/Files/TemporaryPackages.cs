using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// The packages the editors make in memory only, which nothing but they use: a copied actor's level (<see cref="ActorCapture"/>) and a chosen asset's
/// package (<see cref="AssetPackage"/>). Each is named LEXLevelEditorTEMP and a number, in the folder of the file it was made from, and its imports are
/// found as that file's are: from the files beside it, and by its tag data (whether it's loaded after a save, and its import hints). A level's mirror
/// (<see cref="MirrorPackage"/>) has the level's own path, not one of these names, but its imports are found as the level's are in the same way
/// (<see cref="ImportAs"/>)
/// </summary>
public static class TemporaryPackages
{
    private static int lastNumber;

    //each one's name in messages and its package, by its path: no file the user has is at it
    private static readonly ConcurrentDictionary<string, (string Name, IMEPackage Package)> byPath = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A new package in <paramref name="importsAs"/>'s file's folder, whose imports are found as its are (<see cref="EntryImporter.GetPossibleImportFiles"/>),
    /// and which imports what it can (<see cref="EntryImporter.IsSafeToImportFrom(string, IMEPackage, bool)"/>): what a file loaded after a save imports
    /// from (the game's files, and those the user named) are its import hints, since its own name isn't a level's. Messages call it <paramref name="name"/>
    /// </summary>
    public static IMEPackage Create(IMEPackage importsAs, string name)
    {
        string folder = Path.GetDirectoryName(importsAs.FilePath) ?? "";
        string path;
        do path = Path.Combine(folder, $"LEXLevelEditorTEMP_{Interlocked.Increment(ref lastNumber)}.pcc");
        while (File.Exists(path));
        var package = MEPackageHandler.CreateMemoryEmptyPackage(path, importsAs.Game);
        byPath[path] = (name, package);
        try
        {
            ImportAs(package, importsAs);
        }
        catch
        {
            Release(package);
            throw;
        }
        return package;
    }

    /// <summary>
    /// A key, like a temporary package's path, that finds a package of the editor's that has another file's path (a level's material workspace, which
    /// has its level's: <see cref="MaterialWorkspace"/>): a reference to one of its objects is to this key and the object's path, as to another file's.
    /// <see cref="Find"/> finds what's <see cref="Assign"/>ed to it. Messages call it <paramref name="name"/>
    /// </summary>
    public static string Reserve(IMEPackage pathOf, string name)
    {
        string folder = Path.GetDirectoryName(pathOf.FilePath) ?? "";
        string key;
        do key = Path.Combine(folder, $"LEXLevelEditorTEMP_{Interlocked.Increment(ref lastNumber)}.pcc");
        while (File.Exists(key) || !byPath.TryAdd(key, (name, null)));
        return key;
    }

    /// <summary>Has <paramref name="key"/> (<see cref="Reserve"/>) find <paramref name="package"/>, in place of what it found</summary>
    public static void Assign(string key, IMEPackage package) => byPath[key] = (byPath[key].Name, package);

    /// <summary>Forgets <paramref name="key"/> (<see cref="Reserve"/>). What it found isn't disposed</summary>
    public static void Unreserve(string key) => byPath.TryRemove(key, out _);

    /// <summary>
    /// Has <paramref name="package"/>, a new package in memory, import what <paramref name="importsAs"/> imports (<see cref="Create"/>), as far as its
    /// tag data and flags say: whether it's loaded after a save, and its import hints
    /// </summary>
    public static void ImportAs(IMEPackage package, IMEPackage importsAs)
    {
        var tags = package.LECLTagData;
        tags.ImportHintFiles.AddRange(importsAs.LECLTagData.ImportHintFiles);
        tags.IsPostLoadFile = importsAs.LECLTagData.IsPostLoadFile ?? EntryImporter.IsPostLoadFile(importsAs.FilePath, importsAs.Game);
        if (tags.IsPostLoadFile == true)
        {
            tags.ImportHintFiles.AddRange(EntryImporter.FilesSafeToImportFromPostLoad(importsAs.Game));
            tags.ImportHintFiles.AddRange(EntryImporter.UserSpecifiedSafeToImportFromFiles(importsAs.Game));
        }
        const UnrealFlags.EPackageFlags requireLoaded = UnrealFlags.EPackageFlags.RequireImportsAlreadyLoaded;
        package.setFlags(package.Flags & ~requireLoaded | importsAs.Flags & requireLoaded);
    }

    /// <summary>What the file at <paramref name="path"/> is called in messages: its name, or for a temporary package, what it was made from</summary>
    public static string FileName(string path) => path is not null && byPath.TryGetValue(path, out var made) ? made.Name : Path.GetFileName(path);

    /// <summary>The temporary package at <paramref name="path"/>, or null</summary>
    public static IMEPackage Find(string path) => path is not null && byPath.TryGetValue(path, out var made) ? made.Package : null;

    /// <summary>Forgets <paramref name="package"/>, one of these, and disposes it</summary>
    public static void Release(IMEPackage package)
    {
        byPath.TryRemove(package.FilePath, out _);
        package.Dispose();
    }
}
