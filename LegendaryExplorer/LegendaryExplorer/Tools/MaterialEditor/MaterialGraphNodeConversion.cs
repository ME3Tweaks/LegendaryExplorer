using System;
using System.Collections.Generic;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// Converts a Constant to a ScalarParameter, a TextureSample to a texture parameter, and back, keeping its value, the properties both classes have
/// (description, coordinates, group...), and all graph connections: each pair has the same outputs
/// </summary>
internal static class MaterialGraphNodeConversion
{
    internal sealed record Option(string TargetClassName, string Label, bool IsEnabled = true, string ToolTip = null);

    private static readonly HashSet<string> DemotableTextureParameters =
    [
        "MaterialExpressionTextureSampleParameter2D",
        "MaterialExpressionTextureSampleParameterCube",
        "MaterialExpressionTextureSampleParameterNormal",
        "MaterialExpressionTextureSampleParameterMovie"
    ];

    internal static IReadOnlyList<Option> GetOptions(MaterialGraphDocument document, MaterialGraphDocument.Node node, IMEPackage destination)
    {
        if (document == null || node == null || node.Id == 0) return [];
        return node.ClassName switch
        {
            "MaterialExpressionConstant" => [new("MaterialExpressionScalarParameter", "Convert to ScalarParameter")],
            "MaterialExpressionScalarParameter" => [new("MaterialExpressionConstant", "Convert to Constant")],
            "MaterialExpressionTextureSample" => TextureSamplePromoteOptions(document, node, destination),
            var cls when DemotableTextureParameters.Contains(cls) =>
                [new("MaterialExpressionTextureSample", "Convert to TextureSample")],
            _ => []
        };
    }

    /// <summary>The node <paramref name="node"/> is converted to, in its place, or null if it can't be converted to <paramref name="targetClassName"/></summary>
    internal static MaterialGraphDocument.Node Convert(MaterialGraphDocument document, MaterialGraphDocument.Node node, string targetClassName, IMEPackage destination)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(node);
        var option = GetOptions(document, node, destination).FirstOrDefault(o => o.TargetClassName == targetClassName);
        if (option is not { IsEnabled: true }) return null;

        // The node's properties but those of its class that the new class hasn't got (a Constant's R); its texture is placed as the package has it
        // (CopyTexture), and its material, which writing sets, is dropped, as a copy's is (MaterialGraphClipboard.Copy). One the class information
        // doesn't list for either (an editor-only Desc) is a MaterialExpression's, which both have
        var game = destination?.Game ?? document.Game;
        var newProps = new PropertyCollection();
        foreach (var property in node.Properties)
        {
            if (property is NoneProperty || property.Name == "Texture" || property.Name == "Material" ||
                GlobalUnrealObjectInfo.GetPropertyInfo(game, property.Name, node.ClassName) != null &&
                GlobalUnrealObjectInfo.GetPropertyInfo(game, property.Name, targetClassName) == null)
                continue;
            newProps.Add(property.DeepClone());
        }

        int newSourceIndex = 0;
        switch (node.ClassName, targetClassName)
        {
            case ("MaterialExpressionConstant", "MaterialExpressionScalarParameter"):
                if (node.Properties.GetProp<FloatProperty>("R") is { } r)
                    newProps.Add(new FloatProperty(r.Value, "DefaultValue"));
                newProps.Add(new NameProperty(UniqueParameterName(document, "ScalarParam"), "ParameterName"));
                break;

            case ("MaterialExpressionScalarParameter", "MaterialExpressionConstant"):
                if (node.Properties.GetProp<FloatProperty>("DefaultValue") is { } scalarDefault)
                    newProps.Add(new FloatProperty(scalarDefault.Value, "R"));
                break;

            case ("MaterialExpressionTextureSample", _) when DemotableTextureParameters.Contains(targetClassName):
                CopyTexture(document, node, newProps, destination, out newSourceIndex);
                newProps.Add(new NameProperty(UniqueParameterName(document, "TextureParam"), "ParameterName"));
                break;

            case (var src, "MaterialExpressionTextureSample") when DemotableTextureParameters.Contains(src):
                CopyTexture(document, node, newProps, destination, out newSourceIndex);
                break;
        }

        // Each pair has the same outputs, so a wire keeps its output and mask
        return document.Replace(node, targetClassName, newProps, newSourceIndex);
    }

    private static IReadOnlyList<Option> TextureSamplePromoteOptions(MaterialGraphDocument document, MaterialGraphDocument.Node node, IMEPackage destination)
    {
        IEntry texture = null;
        if (destination != null && node.Properties.GetProp<ObjectProperty>("Texture") is { Value: not 0 } reference)
            texture = document.GetReference(node, reference.Value, destination);

        string targetClass = texture switch
        {
            { ClassName: "TextureCube" } => "MaterialExpressionTextureSampleParameterCube",
            not null when texture.IsA("TextureRenderTargetCube") => "MaterialExpressionTextureSampleParameterCube",
            { ClassName: "TextureMovie" } => "MaterialExpressionTextureSampleParameterMovie",
            _ => "MaterialExpressionTextureSampleParameter2D"
        };

        string label = $"Convert to {MaterialGraphNode.ShortName(targetClass)}";
        if (texture != null)
        {
            var requirement = MaterialReferenceRequirement.For(targetClass, "Texture", "Texture", destination?.Game ?? document.Game);
            if (!requirement.Accepts(texture))
                return [new(targetClass, label, IsEnabled: false,
                    ToolTip: $"{texture.ClassName} is not valid for {MaterialGraphNode.ShortName(targetClass)}.")];
        }
        return [new(targetClass, label)];
    }

    private static void CopyTexture(MaterialGraphDocument document, MaterialGraphDocument.Node node,
        PropertyCollection target, IMEPackage destination, out int preservedSourceIndex)
    {
        preservedSourceIndex = 0;
        if (node.Properties.GetProp<ObjectProperty>("Texture") is not { } texProp) return;
        int value = texProp.Value;
        if (value == 0 || document.Draft.Assets.ContainsKey(value) || MaterialGraphDocument.IsPackageReference(value))
            target.Add(new ObjectProperty(value, "Texture"));
        else if (destination != null && document.HomeEntry(node, value, destination) is { } entry && entry.FileRef == destination)
            target.Add(new ObjectProperty(MaterialGraphDocument.PackageReference(entry.UIndex), "Texture"));
        else
        {
            // As the node has it, keeping its source, so writing resolves it as it would the node's (WriteExpressions, which makes a new export for a
            // node whose source is of another class, resolves its references from the source): a stock graph's import the package hasn't got, which
            // writing adds; or one that isn't found, or with no package to look in, which writing reports missing, as it would for the node
            preservedSourceIndex = node.SourceIndex;
            target.Add(new ObjectProperty(value, "Texture"));
        }
    }

    private static NameReference UniqueParameterName(MaterialGraphDocument document, string baseName)
    {
        var existing = document.Draft.Nodes
            .Select(n => n.Properties.GetProp<NameProperty>("ParameterName")?.Value.Instanced)
            .Where(name => !string.IsNullOrEmpty(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!existing.Contains(baseName)) return NameReference.FromInstancedString(baseName);
        for (int i = 1; ; i++)
        {
            string candidate = $"{baseName}_{i}";
            if (!existing.Contains(candidate)) return NameReference.FromInstancedString(candidate);
        }
    }
}
