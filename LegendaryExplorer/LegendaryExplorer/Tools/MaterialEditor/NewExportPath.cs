using System;
using System.Linq;
using LegendaryExplorerCore.Gammtek;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// Where a new material or instance goes, from its name and the package path it goes in, together as Package.Name (<see cref="Combine"/>): the
/// path's missing packages <see cref="CreateParent"/> makes, and a bare name is the file's top level. A path to the package of the export it's a copy of puts it beside that
/// export. A level file keeps its assets in packages, so a bare name is refused there
/// </summary>
internal sealed class NewExportPath
{
    public string Name { get; }
    /// <summary><see cref="Name"/>, as the object name it's typed as: Foo_2 is Foo with number 3, as Unreal parses it</summary>
    public NameReference ObjectName => NameReference.FromInstancedString(Name);
    //the packages typed, or null for one beside its source
    private readonly string[] packages;
    //the existing package it goes in, which for a typed path CreateParent makes the rest of the path from
    private readonly IEntry parent;

    /// <summary>The new export's path in its package</summary>
    public string Path { get; }

    /// <summary>Whether it goes somewhere other than beside the export it's a copy of</summary>
    public bool HasPackagePath => packages != null;

    /// <summary>Whether its runtime path is its package path (its parent, or the deepest of the typed packages that exists, is a forced export); a package
    /// this makes isn't, but is in one that is</summary>
    public bool ParentIsForcedExport { get; }

    private NewExportPath(string name, string[] packages, IEntry parent, string path)
    {
        Name = name;
        this.packages = packages;
        this.parent = parent;
        ParentIsForcedExport = (parent as ExportEntry)?.IsForcedExport == true;
        Path = path;
    }

    private const string InvalidName = "Enter a name that starts with a letter and uses only letters, numbers and underscores.";

    /// <summary>
    /// What <see cref="Parse"/> reads for <paramref name="name"/> in the package at <paramref name="packagePath"/> (empty for the top level), which
    /// checks both. Throws if the name has a dot, which would make part of it the path
    /// </summary>
    public static string Combine(string name, string packagePath)
    {
        name = name?.Trim() ?? "";
        packagePath = packagePath?.Trim() ?? "";
        if (name.Contains('.')) throw new ArgumentException(InvalidName);
        return packagePath.Length == 0 ? name : $"{packagePath}.{name}";
    }

    /// <param name="typed">The package path and name, as <see cref="Combine"/> gives them</param>
    /// <param name="besides">What the export is a copy of, beside which a path to its package puts it; null for a new one</param>
    public static NewExportPath Parse(IMEPackage destination, string typed, IEntry besides)
    {
        string[] segments = typed?.Trim().Split('.') ?? [""];
        string name = segments[^1];
        string[] packages = segments[..^1];
        if (!IsValidName(name)) throw new ArgumentException(InvalidName);
        if (!packages.All(IsValidName))
            throw new ArgumentException("Enter a path of package names separated by dots (Package.Subpackage), each starting with a letter and using only letters, numbers and underscores.");

        // A missing package is made, so each existing part of the path must be a package export to make it in.
        IEntry existing = null;
        int found = 0;
        for (; found < packages.Length; found++)
        {
            string prefix = string.Join('.', packages[..(found + 1)]);
            if (destination.FindEntry(prefix) is not { } entry) break;
            //(whatever the source is in, it can be beside)
            bool sourceParent = entry == besides?.Parent && found == packages.Length - 1;
            if (entry is not ExportEntry { ClassName: "Package" } && !sourceParent)
                throw new ArgumentException($"'{prefix}' isn't a package in this file.");
            existing = entry;
        }
        if (packages.Length == 0 && IsLevel(destination))
            throw new ArgumentException($"Assets in level files must be in packages: enter a package path, such as {DefaultPackage}.");
        if (besides != null && found == packages.Length && existing == besides.Parent)
            return new(name, null, existing, existing == null ? name : $"{existing.InstancedFullPath}.{name}");
        return new(name, packages, existing, string.Join('.', segments));
    }

    /// <summary>
    /// Where a copy of <paramref name="source"/> (null for a new export) named <paramref name="typed"/> goes (<see cref="Parse"/>), its path in memory, and
    /// whether it's a forced export itself: one beside its source keeps its source's own, so it's at its source's package path, as a stock material's copy
    /// is where the game finds the stock one. Throws if it would be its source's name there, or something has its path
    /// </summary>
    public static NewExportPath ForCopy(IMEPackage destination, string typed, ExportEntry source, out bool ownForcedExport, out string memoryPath)
    {
        var place = Parse(destination, typed, source);
        if (source != null && !place.HasPackagePath && place.Name.Equals(source.ObjectName.Instanced, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The copy must have a different object name.");
        ownForcedExport = source != null && !place.HasPackagePath && source.ExportFlags.HasFlag(UnrealFlags.EExportFlags.ForcedExport);
        memoryPath = place.MemoryPath(destination, ownForcedExport);
        return place;
    }

    /// <summary>The package a level's new material goes in unless the user names another</summary>
    public const string DefaultPackage = "Materials";

    /// <summary>Whether <paramref name="package"/> is a level, whose assets are all in packages</summary>
    public static bool IsLevel(IMEPackage package) => package.FindExport("TheWorld.PersistentLevel", "Level") != null;

    /// <summary>
    /// The path the export will have in memory, keeping its source's own forced export if <paramref name="ownForcedExport"/> (so it's at its path in the
    /// package, not under the file's name). Throws if something in <paramref name="destination"/> already has it
    /// </summary>
    public string MemoryPath(IMEPackage destination, bool ownForcedExport)
    {
        string memoryPath = ownForcedExport || ParentIsForcedExport ? Path : $"{destination.FileNameNoExtension.StripUnrealLocalization()}.{Path}";
        if (destination.FindEntry(Path) != null || destination.FindImport(memoryPath) != null ||
            destination.Exports.Any(e => e.MemoryFullPath.Equals(memoryPath, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"'{memoryPath}' already exists.");
        return memoryPath;
    }

    private static bool IsValidName(string part) => part.Length != 0 && char.IsAsciiLetter(part[0]) &&
        part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    /// <summary>The package to make the export in, making those of the typed path that are missing (none a forced export); null for the package's top level</summary>
    public IEntry CreateParent(IMEPackage destination)
    {
        if (packages == null) return parent;
        IEntry current = null;
        foreach (string segment in packages)
            current = destination.CreatePackageExport(NameReference.FromInstancedString(segment), current, forcedExport: false);
        return current;
    }
}
