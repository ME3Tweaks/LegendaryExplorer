using System;
using System.Collections.Generic;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// The properties a node's controls edit, inline and in the details pane: those the engine's editor shows (declared var()), in their declared categories,
/// as the classes' packages declare them, with the class's defaults. Each class is read once and kept, a read opening each package its class chain is
/// declared in (so each class's opens Engine's again). None while a class's package can't be found: a class that isn't read is read again next time.
/// Only the UI thread reads them
/// </summary>
internal static class MaterialGraphEditableProperties
{
    /// <param name="Category">The category it's declared in</param>
    internal sealed record Editable(NameReference Name, string Category, PropertyInfo Info);

    private sealed record ClassRead(IReadOnlyList<Editable> Properties, PropertyCollection Defaults,
        IReadOnlyDictionary<NameReference, (string Path, string ClassName)?> DefaultReferences);

    private static readonly Dictionary<(MEGame, string), ClassRead> ByClass = [];
    // (read with the classes whose properties they're the types of)
    private static readonly Dictionary<(MEGame, string), IReadOnlyList<Editable>> ByStruct = [];

    private static MEGame KeyGame(MEGame game) => game is MEGame.LE1 or MEGame.LE2 ? game : MEGame.LE3;

    // A material's categories, in the order the details pane lists them; any other comes after them
    private static readonly string[] MaterialCategories = ["Material", "Usage", "MutuallyExclusiveUsage", "Translucency", "Misc", "Lightmass", "PhysicalMaterialMask"];

    /// <summary>Where the details pane lists a category: a material's in their own order, before any other</summary>
    internal static int CategoryOrder(string category) => Array.IndexOf(MaterialCategories, category) is var index and >= 0 ? index : MaterialCategories.Length;

    // A material's settings that Mass Effect doesn't use: the mobile ones, and the Xbox 360's
    private static bool UsedByMassEffect(Editable material) => material.Category != "Mobile" && material.Name.Name != "Xbox360GammaQuality";

    // A material's settings its shaders aren't compiled from: the physical materials collision uses, the editor's preview mesh, and the Lightmass
    // settings lighting builds read (UE3 also doesn't recompile a material for PhysMaterial)
    private static readonly HashSet<string> MaterialNotCompiled =
        ["PhysMaterial", "PhysMaterialMask", "PhysMaterialMaskUVChannel", "BlackPhysicalMaterial", "WhitePhysicalMaterial", "PreviewMesh", "LightmassSettings"];

    /// <summary>
    /// Whether a node's property is one the material's shaders are compiled from, so editing it compiles them again: all but a material's
    /// physical-material, preview and Lightmass settings, and an expression's description, which only the editor shows
    /// </summary>
    internal static bool AffectsShaders(MaterialGraphDocument.Node node, NameReference property) =>
        node.Id == 0 ? !MaterialNotCompiled.Contains(property.Name)
            : !node.IsComment && property.Name != "Desc";

    // The output node edits a Material, not an expression; retain its material settings, excluding Object.
    internal static string BaseClass(MaterialGraphDocument.Node node) => node.Id == 0 ? "Object" : "MaterialExpression";

    internal static IReadOnlyList<Editable> For(MaterialGraphDocument.Node node, MEGame game = MEGame.LE3) =>
        Read(node, game)?.Properties ?? FallbackProperties(node, game);

    /// <summary>The editable fields of the struct type of one of a node's editable properties</summary>
    internal static IReadOnlyList<Editable> Fields(string structType, MEGame game = MEGame.LE3) =>
        ByStruct.GetValueOrDefault((KeyGame(game), structType), []);

    /// <summary>The node's class's defaults, with no references: the objects they reference aren't the node's (<see cref="DefaultReference"/>)</summary>
    internal static PropertyCollection Defaults(MaterialGraphDocument.Node node, MEGame game = MEGame.LE3) => Read(node, game)?.Defaults ?? [];

    /// <summary>
    /// The path and class of the object a node's class defaults the property to, which the game loads the node with while it doesn't set its own, and the
    /// material is compiled from; null for None, or while the class's package can't be found
    /// </summary>
    internal static (string Path, string ClassName)? DefaultReference(MaterialGraphDocument.Node node, NameReference property, MEGame game = MEGame.LE3) =>
        Read(node, game)?.DefaultReferences.GetValueOrDefault(property);

    // (imports of the objects classes default references to, to show them: in packages of their own, so the edited one gains none)
    private static readonly Dictionary<MEGame, IMEPackage> DefaultObjects = [];

    /// <summary>An import of the object a node's class defaults the property to (<see cref="DefaultReference"/>), for its thumbnail; null for None</summary>
    internal static IEntry DefaultObject(MaterialGraphDocument.Node node, NameReference property, MEGame game = MEGame.LE3)
    {
        if (DefaultReference(node, property, game) is not { } reference) return null;
        if (!DefaultObjects.TryGetValue(game, out var package))
            DefaultObjects[game] = package = MEPackageHandler.CreateMemoryEmptyPackage("MaterialClassDefaults.pcc", game);
        return package.GetEntryOrAddImport(reference.Path, reference.ClassName, "Engine");
    }

    // (Only a material's class is an output node's, and only an expression's an expression's: the class name decides the boundary.)
    private static ClassRead Read(MaterialGraphDocument.Node node, MEGame game)
    {
        var keyGame = KeyGame(game);
        if (ByClass.TryGetValue((keyGame, node.ClassName), out var read)) return read;
        var info = keyGame is MEGame.LE1 or MEGame.LE2
            ? GlobalUnrealObjectInfo.GetEditableClassInfo(keyGame, node.ClassName, BaseClass(node))
            : GlobalUnrealObjectInfo.GetEditableClassInfo(MEGame.LE3, node.ClassName, BaseClass(node)) ??
              GlobalUnrealObjectInfo.GetEditableClassInfo(MEGame.LMP, node.ClassName, BaseClass(node));
        if (info == null) return null;
        foreach (var (structType, fields) in info.StructFields) ByStruct.TryAdd((keyGame, structType), Editables(fields, structType, keyGame));
        ClearReferences(info.Defaults);
        var properties = WithEditorOnlyProperties(node, Editables(info.Properties, node.ClassName, keyGame), keyGame);
        return ByClass[(keyGame, node.ClassName)] = new ClassRead(node.Id == 0 ? [..properties.Where(UsedByMassEffect)] : properties, info.Defaults,
            info.DefaultReferences);
    }

    // Adds what this editor edits that GetEditableClassInfo may not list: an expression's Desc, which the shipping game strips
    // (Engine.pcc has none, and the game ignores it at load), and a comment's Text.
    private static Editable[] WithEditorOnlyProperties(MaterialGraphDocument.Node node, Editable[] properties, MEGame game)
    {
        if (node.Id == 0) return properties;
        if (node.IsComment)
        {
            if (properties.Any(p => p.Name == "Text")) return properties;
            return GlobalUnrealObjectInfo.GetPropertyInfo(game, "Text", node.ClassName) is { } textInfo
                ? [..properties, new Editable("Text", "MaterialExpressionComment", textInfo)]
                : properties;
        }
        if (properties.Any(p => p.Name == "Desc")) return properties;
        return GlobalUnrealObjectInfo.GetPropertyInfo(game, "Desc", "MaterialExpression") is { } descInfo
            ? [..properties, new Editable("Desc", "MaterialExpression", descInfo)]
            : properties;
    }

    private static IReadOnlyList<Editable> FallbackProperties(MaterialGraphDocument.Node node, MEGame game) =>
        node.Id == 0 ? [] : WithEditorOnlyProperties(node, [], KeyGame(game));

    private static Editable[] Editables(IEnumerable<(NameReference Name, string Category)> declared, string container, MEGame game) =>
        [..declared.Select(p => GlobalUnrealObjectInfo.GetPropertyInfo(game, p.Name, container) is { } info ? new Editable(p.Name, p.Category, info) : null)
            .Where(p => p != null).DistinctBy(p => p.Name)];

    // A struct's fields included: a node given one of the defaults has none of the class package's references in it
    private static void ClearReferences(IEnumerable<Property> properties)
    {
        foreach (var property in properties)
        {
            if (property is ObjectProperty reference) reference.Value = 0;
            else if (property is StructProperty structure) ClearReferences(structure.Properties);
        }
    }
}
