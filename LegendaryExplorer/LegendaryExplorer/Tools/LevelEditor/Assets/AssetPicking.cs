using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LegendaryExplorer.Tools.AssetDatabase;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorer.Tools.MaterialEditor;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// What an asset picker asks for: an asset of <paramref name="Kind"/> for <paramref name="Destination"/>. <see cref="Problem"/> is the use's own check
/// (such as whether a spline mesh can use a material), besides the kind's (<see cref="AssetPicking.ProblemOf"/>): why the asset, resolved, can't be
/// used there, or null
/// </summary>
public sealed record AssetPickRequest(string Title, IMEPackage Destination, AssetKind Kind)
{
    /// <summary>Optional filter for listed choices, without opening their packages.</summary>
    public Func<AssetChoice, bool> Filter { get; init; }
    public Func<IEntry, PackageCache, string> Problem { get; init; }
    /// <summary>
    /// For a use that can add a usage flag to a material it picks (by recompiling it, or a copy of it): the flag that's all an asset lacks for
    /// <see cref="Problem"/>'s check, or null. One that lacks only that can be picked, and the requester adds it
    /// </summary>
    public Func<IEntry, PackageCache, string> MissingUsage { get; init; }
    /// <summary>For a pick that's only read, such as a preview's: nothing is added to <see cref="Destination"/>, so a choice isn't said to be copied in</summary>
    public bool OnlyRead { get; init; }
    /// <summary>
    /// A file whose own assets of the kind are listed after <see cref="Destination"/>'s, before the rest of the game's, or null: the non-localized file a
    /// localized file's FaceFX lines go with, which has the FaceFX assets and meshes they're played on
    /// </summary>
    public string RelatedFile { get; init; }
}

/// <summary>
/// An asset a picker offers: an entry of the file being edited, an export of the request's related file (<see cref="AssetPickRequest.RelatedFile"/>), or
/// an asset of the game that the asset database lists
/// </summary>
public sealed class AssetChoice
{
    public string Name { get; private init; }
    public string InstancedFullPath { get; private init; }
    public AssetOrigin Origin { get; private init; }
    /// <summary>"In this file", "In file name" (the related file), "Base game", "DLC: name" or "Mod: folder"</summary>
    public string SourceLabel { get; private init; }
    public bool IsMod => Origin is AssetOrigin.Mod;
    /// <summary>For a pick of any mesh (<see cref="AssetKind.Mesh"/>, which has no related file): whether it's a skeletal one, without opening it</summary>
    public bool IsSkeletalMesh => Entry?.IsA("SkeletalMesh") ?? Indexed?.Is(AssetKind.SkeletalMesh) == true;
    /// <summary>The entry of the file being edited, for one in it (an export or an import). Null for one in other files</summary>
    public IEntry Entry { get; private init; }
    /// <summary>For one in another file: the export a pick opens. The related file's, or the copy the asset database prefers</summary>
    public AssetCopy Copy { get; private init; }
    /// <summary>The asset database's record of it, or null</summary>
    public IndexedAsset Indexed { get; private init; }
    internal string SearchText { get; private init; }

    internal static AssetChoice InFile(IEntry entry, IndexedAsset indexed) => Create(entry.ObjectName.Instanced, entry.InstancedFullPath,
        AssetOrigin.ThisFile, AssetIndex.OriginLabel(AssetOrigin.ThisFile, null), entry, default, indexed, Path.GetFileName(entry.FileRef.FilePath));

    /// <summary>An export of <paramref name="file"/>, the request's related file</summary>
    internal static AssetChoice InRelatedFile(ExportEntry export, IndexedFile file, IndexedAsset indexed) => Create(export.ObjectName.Instanced,
        export.InstancedFullPath, file.Origin, file.Label, null, new AssetCopy(file, export.UIndex), indexed, file.FileName);

    internal static AssetChoice FromIndex(IndexedAsset asset) => Create(asset.Name, asset.InstancedFullPath, asset.Source.File.Origin,
        asset.Source.File.Label, null, asset.Source, asset, asset.Source.File.FileName);

    /// <summary>This choice, with what the asset database records about it</summary>
    internal AssetChoice WithIndexed(IndexedAsset indexed) => Create(Name, InstancedFullPath, Origin, SourceLabel, Entry, Copy, indexed,
        Entry is not null ? Path.GetFileName(Entry.FileRef.FilePath) : Copy.File.FileName);

    private static AssetChoice Create(string name, string path, AssetOrigin origin, string label, IEntry entry, AssetCopy copy, IndexedAsset indexed, string fileName) => new()
    {
        Name = name, InstancedFullPath = path, Origin = origin, SourceLabel = label, Entry = entry, Copy = copy, Indexed = indexed,
        SearchText = $"{path} {label} {fileName}"
    };
}

/// <summary>
/// What a choice is, opened: what a pick refers to (<see cref="AssetReference"/>), the export it is (an import resolved), and why it can't be used, or null.
/// <paramref name="MissingUsage"/> is the usage flag that's all it lacks, which the requester adds if it's picked anyway (<see cref="AssetPickRequest.MissingUsage"/>)
/// </summary>
public sealed record ResolvedAssetChoice(AssetReference Reference, ExportEntry Export, string Problem, string MissingUsage = null);

public static class AssetPicking
{
    /// <summary>What <paramref name="count"/> assets of the kind are called, in a sentence</summary>
    public static string NameOf(AssetKind kind, int count = 1)
    {
        var (one, many) = kind switch
        {
            AssetKind.StaticMesh => ("static mesh", "static meshes"),
            AssetKind.ParticleSystem => ("particle system", "particle systems"),
            AssetKind.DecalMaterial => ("decal material", "decal materials"),
            AssetKind.Texture => ("texture", "textures"),
            AssetKind.SkeletalMesh => ("skeletal mesh", "skeletal meshes"),
            AssetKind.FaceFXAsset => ("FaceFX asset", "FaceFX assets"),
            AssetKind.Mesh => ("mesh", "meshes"),
            _ => ("material", "materials")
        };
        return count == 1 ? one : many;
    }

    /// <summary>
    /// Why the game couldn't use <paramref name="asset"/> as one of the kind, or null: a decal material has to be one it draws on a decal
    /// (<see cref="MaterialUsage.DecalProblem"/>, resolving it through <paramref name="cache"/>). Its class is checked apart (<see cref="IsOfKind"/>)
    /// </summary>
    public static string ProblemOf(AssetKind kind, IEntry asset, PackageCache cache) =>
        kind == AssetKind.DecalMaterial ? MaterialUsage.DecalProblem(asset, cache) : null;

    /// <summary>Whether an entry's class is one an asset of the kind has</summary>
    public static bool IsOfKind(AssetKind kind, IEntry entry) => kind switch
    {
        AssetKind.StaticMesh => entry.IsA("StaticMesh"),
        AssetKind.ParticleSystem => entry.IsA("ParticleSystem"),
        AssetKind.Texture => entry.IsA("Texture"),
        AssetKind.SkeletalMesh => entry.IsA("SkeletalMesh"),
        AssetKind.FaceFXAsset => entry.IsA("FaceFXAsset"),
        AssetKind.Mesh => entry.IsA("StaticMesh") || entry.IsA("SkeletalMesh"),
        _ => entry.IsA("MaterialInterface")
    };

    /// <summary>
    /// Whether a material is one of an LE3 effects user's (<see cref="EffectsMaterialUser"/>): its CombinedEffect materials, their instances and its
    /// multiplexor are inside it, and are drawn only as what the user is swapped to, so they aren't offered as materials of their own
    /// </summary>
    private static bool IsEffectsVariant(AssetKind kind, IEntry entry)
    {
        if (kind is not (AssetKind.Material or AssetKind.DecalMaterial)) return false;
        for (var outer = entry.Parent; outer is not null; outer = outer.Parent)
            if (EffectsMaterialUser.Is(outer)) return true;
        return false;
    }

    private static bool IsHiddenTexture(AssetKind kind, string className) => kind == AssetKind.Texture
        && (string.Equals(className, "LightMapTexture2D", StringComparison.OrdinalIgnoreCase)
            || string.Equals(className, "ShadowMapTexture2D", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The destination's own entries of the kind (exports and imports), by name: of the kind's class, that the game can use as one (<see cref="ProblemOf"/>,
    /// resolving them through <paramref name="cache"/>). Judged as they are in the file, which may be edited, not as the asset database recorded them.
    /// Can be called off the UI thread
    /// </summary>
    public static List<AssetChoice> InFile(IMEPackage destination, AssetKind kind, PackageCache cache) =>
        ByName(destination.Exports.Where(e => !e.IsDefaultObject).Cast<IEntry>().Concat(destination.Imports)
            .Where(e => IsChoice(kind, e, cache)).Select(e => AssetChoice.InFile(e, null)));

    /// <summary>
    /// The related file's own exports of the kind (<see cref="AssetPickRequest.RelatedFile"/>, opened through <paramref name="cache"/>), by name, as
    /// <see cref="InFile"/> judges them. None at a path <paramref name="destination"/> has any entry at (<see cref="WithCatalog"/> says why). Its imports
    /// are left out: they're other files' assets, which the asset database lists where they are. Can be called off the UI thread
    /// </summary>
    public static List<AssetChoice> InRelatedFile(IMEPackage destination, string relatedFile, AssetKind kind, PackageCache cache)
    {
        var package = cache.GetCachedPackage(relatedFile) ?? throw new FileNotFoundException($"{Path.GetFileName(relatedFile)} couldn't be opened.", relatedFile);
        var file = new IndexedFile(relatedFile, AssetOrigin.RelatedFile, Path.GetFileName(relatedFile));
        var paths = EntryPaths(destination);
        return ByName(package.Exports.Where(e => !e.IsDefaultObject && !paths.Contains(e.InstancedFullPath) && IsChoice(kind, e, cache))
            .Select(e => AssetChoice.InRelatedFile(e, file, null)));
    }

    private static bool IsChoice(AssetKind kind, IEntry entry, PackageCache cache) => !IsHiddenTexture(kind, entry.ClassName) && IsOfKind(kind, entry)
        && !IsEffectsVariant(kind, entry) && ProblemOf(kind, entry, cache) is null;

    private static List<AssetChoice> ByName(IEnumerable<AssetChoice> choices) =>
        choices.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.InstancedFullPath, StringComparer.OrdinalIgnoreCase).ToList();

    private static HashSet<string> EntryPaths(IMEPackage package) =>
        new(package.Exports.Cast<IEntry>().Concat(package.Imports).Select(e => e.InstancedFullPath), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The choices for a pick with the game's asset database: <paramref name="listed"/> (<see cref="InFile"/>, of <paramref name="destination"/>, then
    /// any of <see cref="InRelatedFile"/>) with what the catalog records about each, then the catalog's other assets of the kind, by name. None at a path the
    /// destination has any entry at, even one <see cref="InFile"/> left out or of another class: the game loads one object per path, so a commit would use
    /// the destination's, or refuse a different one (<see cref="AssetPorting.Copy"/>). Nor at a related file's choice's path, which is the same asset.
    /// Opens no other package
    /// </summary>
    public static List<AssetChoice> WithCatalog(IMEPackage destination, IReadOnlyList<AssetChoice> listed, AssetKind kind, AssetCatalog catalog)
    {
        var choices = listed.Select(c => c.WithIndexed(catalog.Find(c.InstancedFullPath))).ToList();
        var paths = EntryPaths(destination);
        paths.UnionWith(listed.Select(c => c.InstancedFullPath));
        choices.AddRange(catalog.Assets(kind).Where(a => !IsHiddenTexture(kind, a.ClassName) && !paths.Contains(a.InstancedFullPath)).Select(AssetChoice.FromIndex));
        return choices;
    }

    /// <summary>The choices matching every word of <paramref name="query"/>, in a path, source or file name, in order</summary>
    public static IEnumerable<AssetChoice> Search(IEnumerable<AssetChoice> choices, string query)
    {
        string[] words = (query ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? choices : choices.Where(c => words.All(w => c.SearchText.Contains(w, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Opens the choice: an entry of the destination as it is, resolved through <paramref name="cache"/>; another file's asset from the copy the catalog
    /// prefers, opened through it, which a pick refers to by that file and its path (until the editor keeps it, usually as a copy: <see cref="AssetPackage"/>).
    /// Then runs the kind's check on it and the use's. Can be called off the UI thread
    /// </summary>
    public static ResolvedAssetChoice Resolve(AssetChoice choice, AssetPickRequest request, PackageCache cache)
    {
        IEntry entry = choice.Entry;
        ExportEntry export;
        AssetReference reference;
        if (entry is not null)
        {
            export = EffectiveLightingProperties.Resolve(entry, cache);
            reference = AssetReference.To(entry);
        }
        else
        {
            AssetCopy copy = choice.Copy;
            var package = cache.GetCachedPackage(copy.File.FilePath);
            export = package?.TryGetUExport(copy.UIndex, out var atIndex) == true
                && string.Equals(atIndex.InstancedFullPath, choice.InstancedFullPath, StringComparison.OrdinalIgnoreCase)
                ? atIndex : package?.FindExport(choice.InstancedFullPath);
            if (export is null || !IsOfKind(request.Kind, export))
            {
                return new(null, null, choice.Origin is AssetOrigin.RelatedFile
                    ? $"{choice.InstancedFullPath} isn't in {copy.File.FileName} any more."
                    : $"{choice.InstancedFullPath} isn't in {copy.File.FileName} any more, so the asset database is out of date. Rebuild it to use this asset.");
            }
            entry = export;
            reference = AssetReference.InFile(copy.File.FilePath, export.InstancedFullPath);
        }
        if (ProblemOf(request.Kind, entry, cache) is { } kindProblem) return new(reference, export, kindProblem);
        string problem = request.Problem?.Invoke(entry, cache);
        return new(reference, export, problem, problem is null ? null : request.MissingUsage?.Invoke(entry, cache));
    }
}

/// <summary>
/// A folder of the choices' tree by instanced full path: each object a path passes through (a package or group) is a folder, the choice its leaf
/// </summary>
public sealed class AssetFolder
{
    public string Name { get; }
    /// <summary>How many choices are under it, at any depth</summary>
    public int Count { get; private set; }
    public bool IsExpanded { get; set; }
    private readonly Dictionary<string, AssetFolder> folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AssetChoice> choices = [];
    private List<object> children;

    private AssetFolder(string name) => Name = name;

    /// <summary>Its folders by name, then its choices in their order</summary>
    public IReadOnlyList<object> Children => children ??= ChildrenOf(folders, choices);

    private static List<object> ChildrenOf(Dictionary<string, AssetFolder> folders, List<AssetChoice> choices) =>
        [.. folders.Values.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase), .. choices];

    /// <summary>The top of the tree of <paramref name="choices"/>: its outermost folders, then any choice with no outer object</summary>
    /// <param name="expanded">Whether every folder starts expanded</param>
    public static IReadOnlyList<object> Build(IEnumerable<AssetChoice> choices, bool expanded)
    {
        var roots = new Dictionary<string, AssetFolder>(StringComparer.OrdinalIgnoreCase);
        var rootChoices = new List<AssetChoice>();
        foreach (var choice in choices)
        {
            string[] segments = choice.InstancedFullPath.Split('.');
            var level = roots;
            AssetFolder folder = null;
            for (int i = 0; i < segments.Length - 1; i++)
            {
                if (!level.TryGetValue(segments[i], out var next))
                {
                    level[segments[i]] = next = new AssetFolder(segments[i]) { IsExpanded = expanded };
                }
                next.Count++;
                folder = next;
                level = next.folders;
            }
            (folder?.choices ?? rootChoices).Add(choice);
        }
        return ChildrenOf(roots, rootChoices);
    }
}
