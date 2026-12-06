using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LegendaryExplorer.Tools.MaterialEditor.Expressions;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

internal sealed record MaterialGraphNodeContext(
    Func<MaterialGraphDocument.Node, int, IEntry> ResolveReference,
    Func<IEntry, Task<BitmapSource>> LoadTexturePreview,
    Dispatcher Dispatcher)
{
    /// <summary>Makes an edit to a node: the node, the edit, and whether it changes something the material's shaders are compiled from</summary>
    internal Action<MaterialGraphNode, Action, bool> Edit { get; init; }
    /// <summary>Makes a structural edit to a node (such as adding, removing or renaming custom inputs), refreshing the graph's pins and wires</summary>
    internal Action<MaterialGraphNode, Action, bool> EditStructure { get; init; }
    /// <summary>Opens the expanded HLSL editor dialog for a <see cref="MaterialExpressionCustom"/>, returning the edited code or null if cancelled</summary>
    internal Func<MaterialExpressionCustom, string> EditCustomCode { get; init; }
    /// <summary>Infers the HLSL parameter type for a wired input in the current draft graph</summary>
    internal Func<MaterialGraphDocument.Input, MaterialGraphInputTypes.HlslType> ResolveInputHlslType { get; init; }
    internal Func<string, MaterialReferenceRequirement, LegendaryExplorer.Tools.LevelEditor.AssetReference> PickAsset { get; init; }
    internal Func<LegendaryExplorer.Tools.LevelEditor.AssetReference, int> RegisterAsset { get; init; }
    /// <summary>The package the material is in, whose imports and exports its references can be to</summary>
    internal IMEPackage Package { get; init; }
}

internal static class MaterialGraphNodeFactory
{
    // Concrete expression types use the Unreal class name. Adding a type requires no changes to
    // the window or a second dispatch table; inherited behavior remains overridable per expression.
    private static readonly IReadOnlyDictionary<string, ConstructorInfo> Constructors = typeof(MaterialExpression).Assembly.GetTypes()
        .Where(type => !type.IsAbstract && typeof(MaterialExpression).IsAssignableFrom(type) && type != typeof(UnknownMaterialExpression))
        .ToDictionary(type => type.Name, type => type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [typeof(MaterialGraphDocument.Node), typeof(MaterialGraphNodeContext)], null)
            ?? throw new InvalidOperationException($"{type.Name} needs a node/context constructor."), StringComparer.Ordinal);

    internal static bool HasExpressionType(string className) => Constructors.ContainsKey(className);

    internal static MaterialGraphNode Create(MaterialGraphDocument.Node node, MaterialGraphNodeContext context)
    {
        MaterialGraphNode view = node.Id == 0
            ? node.ClassName == "DecalMaterial" ? new DecalMaterialOutputNode(node, context) : new MaterialOutputNode(node, context)
            : Constructors.TryGetValue(node.ClassName, out var constructor)
                ? (MaterialGraphNode)constructor.Invoke([node, context])
                : new UnknownMaterialExpression(node, context);
        view.Initialize();
        return view;
    }
}

internal class MaterialOutputNode(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialGraphNode(node, context)
{
    public override string Title => "Material Output";
    public override System.Windows.Media.Brush Accent => MaterialGraphBrushes.Output;
    protected override void CreatePins() => MaterialGraphPinDiscovery.AddInputs(this);
    protected override void CreateOutputs() { }
}

internal sealed class DecalMaterialOutputNode(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialOutputNode(node, context)
{
    protected override string GetCaption() => "Decal material";
}

// The output node and custom/unknown schemas can contain serialized nested inputs.
// Standard expressions do not use discovery: their types declare their pins explicitly.
internal static class MaterialGraphPinDiscovery
{
    internal static void AddInputs(MaterialGraphNode owner)
    {
        var game = owner.Context.Package?.Game ?? MEGame.LE3;
        var order = GlobalUnrealObjectInfo.GetAllProperties(game, owner.Node.ClassName)
            .Select(p => p.Key).Distinct().Select((name, index) => (name, index))
            .ToDictionary(item => item.name, item => item.index);
        foreach (var input in MaterialGraphDocument.Inputs(owner.Node, game).OrderBy(input => order.GetValueOrDefault(input.Name, int.MaxValue)))
            owner.Inputs.Add(new(owner, input.Label, input));
    }
}
