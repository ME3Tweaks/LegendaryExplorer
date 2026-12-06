using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using LegendaryExplorer.Tools.LevelEditor;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// Copied material expressions (Copy, Ctrl+C), which Paste makes copies of, in any material editor: their properties and the wires between them, and
/// what else they refer to (textures, fonts), copied as the Level Editor copies an actor (<see cref="ActorCapture"/>) into a package of their own, one of
/// <see cref="TemporaryPackages"/>, made from their material's, whose imports are found as its are. What they were copied from can then be edited,
/// deleted or closed: a paste comes from the copy, or from what's still there to use at the path it's copied from: the package's own entry, another
/// file's that the package can import (as their material did), or a chosen asset's copy its editor still keeps (<see cref="CopiedReference"/>)
/// </summary>
internal static class MaterialGraphClipboard
{
    /// <summary>
    /// What a copied expression refers to: at <paramref name="Path"/>, the path the game has it at, which a package that has an entry of its class there
    /// uses, as a commit does (<see cref="AssetPorting"/>). Otherwise <paramref name="Imported"/>, another file's export, which its material imported, for a
    /// package that can import it too, or <paramref name="Copy"/>, its copy in the clipboard's package. Neither, if it couldn't be copied
    /// </summary>
    /// <param name="Picked">For a chosen asset's copy in a package of its own (<see cref="AssetPackage"/>), that copy, which an editor that still keeps it
    /// refers to as it is, rather than copying it again</param>
    internal sealed record CopiedReference(string Path, string ClassName, AssetReference Imported, AssetReference Copy, AssetReference Picked = null);

    /// <summary>
    /// What's copied: the expressions as they were, with their ids in their material and wires only to each other, and what they refer to, by the
    /// values their properties have for it (<see cref="ReferenceMarkerBase"/>)
    /// </summary>
    internal sealed record Snippet(IReadOnlyList<MaterialGraphDocument.Node> Nodes, IReadOnlyDictionary<int, CopiedReference> References, Point Origin,
        IMEPackage Package, MEGame Game)
    {
        internal void Release()
        {
            if (Package != null) TemporaryPackages.Release(Package);
        }
    }

    // A copied expression's reference to anything but another expression holds one of these, counting down from it: its key in Snippet.References,
    // which a paste replaces with what the reference is in the material it's pasted into before the copies are added to it, so no document has one.
    // (Below package references, around -NewNodeStart, and above chosen assets' ids, from int.MinValue: MaterialGraphDocument)
    private const int ReferenceMarkerBase = -1_500_000_000;

    internal static Snippet Current { get; private set; }
    internal static bool HasContent => Current is { Nodes.Count: > 0 };
    internal static bool CanPasteInto(MEGame game) => HasContent && SameGameFamily(Current.Game, game);
    internal static string CrossGamePasteMessage(MEGame source, MEGame destination) =>
        $"Expressions copied from {source} can't be pasted into a {destination} material.";

    private static bool SameGameFamily(MEGame a, MEGame b) => a == b || (a.IsLEGame3() && b.IsLEGame3());

    internal static void Clear()
    {
        var previous = Current;
        Current = null;
        previous?.Release();
    }

    /// <summary>
    /// Copies <paramref name="nodes"/> of <paramref name="document"/>, whose package is <paramref name="home"/>, as they are, with the wires between them.
    /// What they refer to is copied into the clipboard's package. <paramref name="issues"/> says what couldn't be, which a paste leaves unset. If they can't
    /// be copied, the error says why, and the clipboard is as it was
    /// </summary>
    /// <param name="whole">Whether they're copied only with all they refer to: otherwise (<paramref name="issues"/>) the clipboard is as it was, and false</param>
    internal static bool Copy(MaterialGraphDocument document, IEnumerable<MaterialGraphDocument.Node> nodes, IMEPackage home, bool whole,
        out IReadOnlyList<string> issues)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(home);
        issues = [];
        var selected = nodes.Where(n => n != null && n.Id != 0).DistinctBy(n => n.Id).ToArray();
        if (selected.Length == 0) return false;

        using var capture = new Capture(document, home);
        var copiedIds = selected.Select(n => n.Id).ToHashSet();
        var references = new Dictionary<int, CopiedReference>();
        var copiedNodes = new List<MaterialGraphDocument.Node>(selected.Length);
        foreach (var node in selected)
        {
            var copy = new MaterialGraphDocument.Node(node.Id, 0, node.ClassName, node.Properties.DeepClone());
            copy.Properties.RemoveNamedProperty("Material");
            MaterialGraphDocument.RelinkWires(copy, source => copiedIds.Contains(source) ? source : 0);
            foreach (var reference in OtherReferences(copy))
            {
                int marker = ReferenceMarkerBase - references.Count;
                references[marker] = capture.Of(node, reference.Value);
                reference.Value = marker;
            }
            copiedNodes.Add(copy);
        }

        issues = capture.Issues;
        if (whole && capture.Issues.Count > 0) return false;
        var origin = new Point(selected.Min(n => n.Position.X), selected.Min(n => n.Position.Y));
        var previous = Current;
        Current = new Snippet(copiedNodes, references, origin, capture.Keep(), home.Game);
        previous?.Release();
        return true;
    }

    //copies what copied expressions refer to into the clipboard's package, made the first time it's needed, which is let go of unless it's kept
    private sealed class Capture(MaterialGraphDocument document, IMEPackage home) : IDisposable
    {
        // Its own cache, as a commit's, of the files the material imports from: never another tool's copy of a file, which may have unsaved edits, and
        // porting can change its source (EntryExporter.PrepareGlobalFileForPorting)
        private readonly PackageCache sources = new();
        // (each entry's copy, for this copy only; and each object's, however it was reached: a chosen asset and an import can be the same object)
        private readonly Dictionary<object, CopiedReference> copied = [];
        private readonly Dictionary<(string Path, string ClassName), AssetReference> ported = [];
        private IMEPackage package;
        // home as it is in memory, outside the shared cache, made the first time one of its exports is ported out of a file porting restructures
        private IMEPackage homeCopy;

        internal List<string> Issues { get; } = [];

        private string HomeName => TemporaryPackages.FileName(home.FilePath);

        internal CopiedReference Of(MaterialGraphDocument.Node node, int value)
        {
            if (document.Draft.Assets.TryGetValue(value, out var asset))
                return Memo(asset, () => OfAsset(asset));
            var entry = document.HomeEntry(node, value, home);
            if (entry == null)
            {
                Issues.Add($"{MaterialGraphNode.ShortName(node.ClassName)} refers to an object {HomeName} hasn't got, so it isn't copied.");
                return null;
            }
            return Memo(entry, () => entry switch
            {
                ImportEntry import => OfImport(import),
                ExportEntry export when export.FileRef == home => OfExport(Portable(export), null),
                // (a stock graph's export that the package hasn't got, which writing refuses too)
                _ => Missing(MaterialGraphDocument.MemoryPathOf(entry), entry.ClassName, $"isn't in {HomeName}")
            });
        }

        //export, one of home's, as it is in memory, to port: from a copy of home if home is a file porting out of restructures (a global one, BIOG_ or GUI_:
        //EntryExporter.PrepareGlobalFileForPorting), which the user has open
        private ExportEntry Portable(ExportEntry export) => home.FileNameNoExtension is { } name && EntryExporter.IsGlobalNonStartupFile(name)
            ? (homeCopy ??= DecalPackageMigration.Clone(home)).GetUExport(export.UIndex) : export;

        private CopiedReference Memo(object key, Func<CopiedReference> make)
        {
            if (!copied.TryGetValue(key, out var reference)) copied[key] = reference = make();
            return reference;
        }

        //a chosen asset: a copy in a package of its own, read as it is, as a commit reads it; or another file's, which the material imports
        private CopiedReference OfAsset(AssetReference asset)
        {
            if (TemporaryPackages.Find(asset.SourceFile) is { } temporary)
                return temporary.FindExport(asset.SourcePath) is { } export ? OfExport(export, null) with { Picked = asset }
                    : Missing(asset.SourcePath, null, $"isn't in {TemporaryPackages.FileName(asset.SourceFile)} any more");
            return sources.GetCachedPackage(asset.SourceFile)?.FindExport(asset.SourcePath) is { } source ? OfExport(source, asset)
                : Missing(asset.SourcePath, null, $"isn't in {TemporaryPackages.FileName(asset.SourceFile)} any more");
        }

        //what home imports, found as it finds it. An import a stock graph has that home hasn't got (which writing adds) is found as the clipboard's
        //package's, whose imports are found as home's are
        private CopiedReference OfImport(ImportEntry import)
        {
            if (import.FileRef != home)
                import = Package().GetEntryOrAddImport(import.InstancedFullPath, import.ClassName, import.PackageFile) as ImportEntry ?? import;
            if (EntryImporter.ResolveImport(import, sources) is not { } resolved)
                return Missing(import.InstancedFullPath, import.ClassName, $"couldn't be found in the files {HomeName} imports from");
            return OfExport(resolved, AssetReference.InFile(resolved.FileRef.FilePath, resolved.InstancedFullPath), import.InstancedFullPath);
        }

        private CopiedReference OfExport(ExportEntry export, AssetReference imported, string path = null)
        {
            path ??= export.MemoryFullPath;
            // (its path in memory, before porting can move it)
            string memoryPath = export.MemoryFullPath;
            var key = (memoryPath.ToLowerInvariant(), export.ClassName);
            if (ported.TryGetValue(key, out var made)) return new CopiedReference(path, export.ClassName, imported, made);
            try
            {
                var copy = AssetPorting.Port(export, Package(), sources);
                if (!string.Equals(copy.MemoryFullPath, memoryPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"{export.InstancedFullPath} was copied to {copy.MemoryFullPath}, not the path the game has it at, {memoryPath}.");
                ported[key] = made = AssetReference.InFile(Package().FilePath, copy.InstancedFullPath);
                return new CopiedReference(path, export.ClassName, imported, made);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Issues.Add($"{export.InstancedFullPath} couldn't be copied: {error.Message}");
                return new CopiedReference(path, export.ClassName, imported, null);
            }
        }

        private CopiedReference Missing(string path, string className, string why)
        {
            Issues.Add($"{path} {why}, so it isn't copied.");
            return new CopiedReference(path, className, null, null);
        }

        private IMEPackage Package() => package ??= TemporaryPackages.Create(home, $"the copied expressions from {HomeName}");

        /// <summary>The clipboard's package, now the clipboard's to let go of</summary>
        internal IMEPackage Keep()
        {
            var kept = package;
            package = null;
            return kept;
        }

        public void Dispose()
        {
            try
            {
                sources.Dispose();
                homeCopy?.Dispose();
            }
            finally
            {
                if (package != null) TemporaryPackages.Release(package);
            }
        }
    }

    /// <summary>
    /// Pastes the clipboard's expressions into <paramref name="document"/>, with the wires between them, their top left at <paramref name="origin"/>,
    /// referring to what they referred to as <paramref name="destination"/> can (<see cref="CopiedReference"/>). <paramref name="issues"/> says what
    /// they can't refer to, which is left unset
    /// </summary>
    internal static IReadOnlyList<MaterialGraphDocument.Node> Paste(MaterialGraphDocument document, IMEPackage destination,
        AssetPackages assetPackages, Point origin, out IReadOnlyList<string> issues)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(destination);
        var problems = new List<string>();
        issues = problems;
        var snippet = Current;
        if (snippet is not { Nodes.Count: > 0 }) return [];
        if (!SameGameFamily(snippet.Game, destination.Game))
            throw new InvalidOperationException(CrossGamePasteMessage(snippet.Game, destination.Game));

        // (what they refer to is resolved on copies of them, which are then added: the document gets them only once they refer to what it has)
        var nodes = snippet.Nodes.Select(n => new MaterialGraphDocument.Node(n.Id, 0, n.ClassName, n.Properties.DeepClone())).ToList();
        var resolved = new Dictionary<CopiedReference, int>(ReferenceEqualityComparer.Instance);
        foreach (var (node, reference) in nodes.SelectMany(node => OtherReferences(node).Select(reference => (node, reference))))
        {
            if (snippet.References.GetValueOrDefault(reference.Value) is not { } copied)
            {
                // (one to what its material hadn't got, which the copy said)
                problems.Add($"{MaterialGraphNode.ShortName(node.ClassName)} referred to an object its material hadn't got, so the reference isn't pasted.");
                reference.Value = 0;
                continue;
            }
            if (!resolved.TryGetValue(copied, out int value))
                resolved[copied] = value = Resolve(copied, document, destination, assetPackages, problems);
            reference.Value = value;
        }
        return document.AddCopies(nodes, origin - snippet.Origin);
    }

    //node's references to anything but another expression (its wires), which are set
    private static IEnumerable<ObjectProperty> OtherReferences(MaterialGraphDocument.Node node)
    {
        var wires = MaterialGraphDocument.ExistingInputs(node, node.Properties, "")
            .Select(input => input.Value?.GetProp<ObjectProperty>("Expression")).OfType<ObjectProperty>()
            .ToHashSet(ReferenceEqualityComparer.Instance);
        return MaterialGraphDocument.ObjectReferences(node.Properties).Where(reference => reference.Value != 0 && !wires.Contains(reference)).ToList();
    }

    //a copied reference as destination refers to it: its own entry at the path, an import of another file's, or the clipboard's copy, kept as a chosen asset is
    private static int Resolve(CopiedReference copied, MaterialGraphDocument document, IMEPackage destination, AssetPackages assetPackages, List<string> issues)
    {
        string file = TemporaryPackages.FileName(destination.FilePath);
        // (one whose class isn't known wasn't found to be copied: Capture.Missing)
        if (copied.ClassName == null)
        {
            issues.Add($"{copied.Path} wasn't copied, so it isn't pasted.");
            return 0;
        }
        if (MaterialGraphDocument.EntryAtPath(destination, copied.Path, copied.ClassName) is { } own)
            return MaterialGraphDocument.PackageReference(own.UIndex);
        if (destination.FindEntry(copied.Path) is { } other)
        {
            issues.Add($"{file} already has a {other.ClassName} at {copied.Path}, where the copied {copied.ClassName} would go. The game loads one object per path.");
            return 0;
        }
        // (an editor that keeps a chosen asset's copy refers to it as it is)
        if (copied.Picked is { } picked && assetPackages.IsKept(picked))
            return document.RegisterAsset(picked, destination);
        var asset = copied.Imported is { } imported && !AssetPackage.IsNeeded(imported, destination) ? imported : copied.Copy;
        if (asset == null)
        {
            issues.Add($"{copied.Path} wasn't copied, so it isn't pasted.");
            return 0;
        }
        try
        {
            return document.RegisterAsset(assetPackages.Keep(asset, destination), destination);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            issues.Add($"{copied.Path} couldn't be pasted into {file}: {error.Message}");
            return 0;
        }
    }
}
