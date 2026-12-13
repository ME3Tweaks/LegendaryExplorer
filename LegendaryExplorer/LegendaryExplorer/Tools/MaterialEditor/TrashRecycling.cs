using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.UnrealScript.Compiling;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// The exports the Material Editor adds to a package, made from its trash where it has some, as the UnrealScript compiler makes them
/// (<see cref="CompilerUtils.TryGetTrash{T}"/>): rewriting a graph trashes the expressions it replaces, which would otherwise pile up
/// </summary>
internal static class TrashRecycling
{
    /// <summary>A new export of class <paramref name="className"/> named <paramref name="name"/> in <paramref name="parent"/>, as <see cref="ExportCreator.CreateExport"/> makes one</summary>
    public static ExportEntry Create(IMEPackage package, NameReference name, string className, IEntry parent) =>
        Create(package, name, EntryImporter.EnsureClassIsInFile(package, className, new RelinkerOptionsPackage { ImportExportDependencies = true }), parent);

    /// <summary>A new export of <paramref name="classEntry"/>, one of <paramref name="package"/>'s entries, named <paramref name="name"/> in <paramref name="parent"/></summary>
    public static ExportEntry Create(IMEPackage package, NameReference name, IEntry classEntry, IEntry parent)
    {
        var export = new ExportEntry(package, parent, name) { Class = classEntry };
        // (as CreateExport: under an import, or a forced export, it's in another package)
        if (parent is ImportEntry or ExportEntry { IsForcedExport: true })
            export.ExportFlags |= UnrealFlags.EExportFlags.ForcedExport;
        return Add(export);
    }

    /// <summary>
    /// Adds <paramref name="export"/>, made for its package but not yet in it (a new export, or a <see cref="ExportEntry.Clone"/>), to the package:
    /// as a trashed export given its header and data, if the package has one, which is returned in its place
    /// </summary>
    public static ExportEntry Add(ExportEntry export)
    {
        var package = export.FileRef;
        if (!package.TryGetTrash(out ExportEntry trash))
        {
            package.AddExport(export);
            return export;
        }
        trash.Header = export.Header;
        trash.Data = export.Data;
        return trash;
    }
}
