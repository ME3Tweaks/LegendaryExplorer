using System.Collections.Generic;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>The same declaration boundary applies to inline controls and the properties inspector.</summary>
internal static class MaterialGraphEditableProperties
{
    // The output node edits a Material, not an expression; retain its material settings, excluding Object.
    internal static string BaseClass(MaterialGraphDocument.Node node) => node.Id == 0 ? "Object" : "MaterialExpression";

    internal static IReadOnlyDictionary<NameReference, PropertyInfo> For(MaterialGraphDocument.Node node)
    {
        var properties = new Dictionary<NameReference, PropertyInfo>();
        var classes = GlobalUnrealObjectInfo.GetClasses(MEGame.LE3);
        var visited = new HashSet<string>();
        string boundary = BaseClass(node);
        for (string name = node.ClassName; name != boundary && name != "Object" && name != null && visited.Add(name) &&
             classes.TryGetValue(name, out var info); name = info.baseClass)
        {
            foreach (var property in info.properties)
                if (property.Key.Name is not ("ObjectInternalInteger" or "NetIndex" or "Name" or "ExpressionGUID"))
                    properties.TryAdd(property.Key, property.Value);
        }
        return properties;
    }
}
