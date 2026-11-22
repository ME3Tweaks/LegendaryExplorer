using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using LegendaryExplorer.Tools.LevelEditor;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>Dynamic properties and detached static overrides for an instance parameter draft.</summary>
internal static class MaterialInstanceParameters
{
    internal static readonly string[] Arrays = ["ScalarParameterValues", "VectorParameterValues", "TextureParameterValues"];

    internal static bool IsDecalMaterial(ExportEntry source, PackageCache cache)
    {
        var visited = new HashSet<ExportEntry>();
        for (var current = source; current != null && visited.Add(current);)
        {
            if (current.IsA("DecalMaterial")) return true;
            if (!current.IsA("MaterialInstance")) return false;
            current = EffectiveLightingProperties.ResolveReference(current, "Parent", cache);
        }
        return false;
    }

    internal sealed record Parameter(NameReference Name, string Kind, StructProperty Template, IMEPackage Package,
        bool IsOverride)
    {
        public string ArrayName => Kind + "ParameterValues";
        public bool IsStatic => Kind is "Static switch" or "Static mask";
        public string TextureClass { get; init; } = "Texture";
        public string Value => Format(Template.GetProp<Property>("ParameterValue"), Package);
    }

    internal static IReadOnlyList<Parameter> Read(ExportEntry source, PropertyCollection draft, PackageCache cache,
        PropertyCollection staticOverrides = null)
    {
        var result = new Dictionary<(string, NameReference), Parameter>();
        var visited = new HashSet<ExportEntry>();
        for (var current = source; current != null && visited.Add(current);)
        {
            bool local = current == source;
            var props = local ? draft : current.GetProperties();
            foreach (string array in Arrays)
            {
                string kind = array.Replace("ParameterValues", "");
                foreach (var parameter in props.GetProp<ArrayProperty<StructProperty>>(array)?.ToArray() ?? [])
                    if (parameter.GetProp<NameProperty>("ParameterName") is { } name &&
                        parameter.GetProp<Property>("ParameterValue") is FloatProperty or StructProperty or ObjectProperty)
                        result.TryAdd((kind, name.Value), new(name.Value, kind, parameter, current.FileRef, local));
            }
            if (!current.IsA("MaterialInstance"))
            {
                // Cooked materials can omit static expressions entirely. The archived graph supplies
                // their names, GUIDs and defaults just as it does when opening the base material.
                using var baseDocument = new MaterialGraphDocument(current);
                foreach (var node in baseDocument.Draft.Nodes)
                {
                    var values = node.Properties;
                    if (values.GetProp<NameProperty>("ParameterName") is not { } name) continue;
                    string kind;
                    Property value;
                    if (node.ClassName == "MaterialExpressionStaticSwitchParameter")
                    {
                        kind = "Static switch";
                        value = new BoolProperty(DefaultFlag("DefaultValue"), "ParameterValue");
                    }
                    else if (node.ClassName == "MaterialExpressionStaticComponentMaskParameter")
                    {
                        kind = "Static mask";
                        value = new StructProperty("StaticComponentMaskParameter", [..new[] { "R", "G", "B", "A" }
                            .Select(c => new BoolProperty(DefaultFlag("Default" + c), c))], "ParameterValue");
                    }
                    else continue;
                    result.TryAdd((kind, name.Value), StaticParameter(name.Value, kind, value,
                        values.GetProp<StructProperty>("ExpressionGUID"), current.FileRef, false));

                    bool DefaultFlag(string property) => (values.GetProp<BoolProperty>(property) ??
                        GlobalUnrealObjectInfo.getClassDefaults(MEGame.LE3, node.ClassName, "MaterialExpression")?.GetProp<BoolProperty>(property))?.Value ?? false;
                }
                foreach (var reference in props.GetProp<ArrayProperty<ObjectProperty>>("Expressions")?.ToArray() ?? [])
                {
                    if (reference.ResolveToEntry(current.FileRef) is not ExportEntry expression) continue;
                    var values = expression.GetProperties();
                    if (values.GetProp<NameProperty>("ParameterName") is not { } name) continue;
                    string kind = expression.ClassName switch
                    {
                        "MaterialExpressionScalarParameter" => "Scalar",
                        "MaterialExpressionVectorParameter" => "Vector",
                        _ when expression.IsA("MaterialExpressionTextureSampleParameter") => "Texture",
                        _ => null
                    };
                    if (kind == null) continue;
                    var value = values.GetProp<Property>(kind == "Texture" ? "Texture" : "DefaultValue")?.DeepClone();
                    value ??= kind == "Scalar" ? new FloatProperty(0) : kind == "Texture" ? new ObjectProperty(0) :
                        new StructProperty("LinearColor", [new FloatProperty(0, "R"), new FloatProperty(0, "G"),
                            new FloatProperty(0, "B"), new FloatProperty(0, "A")], isImmutable: true);
                    value.Name = "ParameterValue";
                    var template = new StructProperty(kind + "ParameterValue", [new NameProperty(name.Value, "ParameterName"), value]);
                    if (values.GetProp<StructProperty>("ExpressionGUID") is { } guid) template.Properties.Add(guid.DeepClone());
                    result.TryAdd((kind, name.Value), new(name.Value, kind, template, current.FileRef, false));
                    if (kind == "Texture")
                        result[(kind, name.Value)] = result[(kind, name.Value)] with
                        {
                            TextureClass = expression.IsA("MaterialExpressionTextureSampleParameterCube") ? "TextureCube" :
                                expression.IsA("MaterialExpressionTextureSampleParameterMovie") ? "TextureMovie" : "Texture"
                        };
                }
                break;
            }
            var statics = local && staticOverrides != null ? staticOverrides : ReadStaticOverrides(current);
            foreach (string kind in new[] { "Static switch", "Static mask" })
                foreach (var p in statics.GetProp<ArrayProperty<StructProperty>>(kind + "ParameterValues")?.ToArray() ?? [])
                {
                    var name = p.GetProp<NameProperty>("ParameterName").Value;
                    result.TryAdd((kind, name), new(name, kind, p, current.FileRef, local));
                }
            current = EffectiveLightingProperties.ResolveReference(current, "Parent", cache);
        }
        return result.Values.OrderBy(p => p.Kind).ThenBy(p => p.Name.Instanced, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static void Set(PropertyCollection draft, Parameter parameter, string text, IMEPackage destination)
    {
        var updated = (StructProperty)parameter.Template.DeepClone();
        switch (updated.GetProp<Property>("ParameterValue"))
        {
            case FloatProperty scalar: scalar.Value = Number(text); break;
            case BoolProperty flag: flag.Value = bool.Parse(text); break;
            case StructProperty { StructType: "LinearColor" } color:
                var channels = text.Split(',');
                if (channels.Length != 4) throw new FormatException("Enter four comma-separated numbers: R, G, B, A.");
                foreach (var (name, channelIndex) in new[] { ("R", 0), ("G", 1), ("B", 2), ("A", 3) })
                    color.Properties.AddOrReplaceProp(new FloatProperty(Number(channels[channelIndex]), name));
                break;
            case ObjectProperty texture:
                if (string.IsNullOrWhiteSpace(text) || text.Trim().Equals("None", StringComparison.OrdinalIgnoreCase)) texture.Value = 0;
                else
                {
                    var entry = destination.FindEntry(text.Trim());
                    if (entry == null || !entry.IsA("Texture")) throw new FormatException("Enter a texture import or export path in this package, or None.");
                    texture.Value = entry.UIndex;
                }
                break;
            default: throw new InvalidOperationException("This parameter value is not supported.");
        }
        Set(draft, parameter, updated.GetProp<Property>("ParameterValue"));
    }

    internal static void Set(PropertyCollection draft, Parameter parameter, Property value)
    {
        var updated = (StructProperty)parameter.Template.DeepClone();
        var copy = value.DeepClone();
        copy.Name = "ParameterValue";
        updated.Properties.AddOrReplaceProp(copy);
        var array = draft.GetProp<ArrayProperty<StructProperty>>(parameter.ArrayName);
        if (array == null) draft.Add(array = new(parameter.ArrayName));
        int index = Array.FindIndex(array.ToArray(), p => p.GetProp<NameProperty>("ParameterName")?.Value == parameter.Name);
        if (index < 0) array.Add(updated);
        else array[index] = updated;
    }

    private static float Number(string text)
    {
        float value = float.Parse(text, CultureInfo.InvariantCulture);
        if (!float.IsFinite(value)) throw new FormatException("Enter a finite number.");
        return value;
    }

    private static string Format(Property value, IMEPackage package) => value switch
    {
        BoolProperty b => b.Value.ToString(),
        FloatProperty f => f.Value.ToString("R", CultureInfo.InvariantCulture),
        StructProperty s => string.Join(", ", new[] { "R", "G", "B", "A" }.Select(c =>
            (s.GetProp<FloatProperty>(c)?.Value ?? 0).ToString("R", CultureInfo.InvariantCulture))),
        ObjectProperty o => package.GetEntry(o.Value)?.InstancedFullPath ?? "None",
        _ => ""
    };

    private static Parameter StaticParameter(NameReference name, string kind, Property value, StructProperty guid,
        IMEPackage package, bool local)
    {
        var template = new StructProperty("StaticParameter", [new NameProperty(name, "ParameterName"), value]);
        template.Properties.Add(guid?.DeepClone() ?? CommonStructs.GuidProp(Guid.Empty, "ExpressionGUID"));
        return new(name, kind, template, package, local);
    }

    internal static PropertyCollection ReadStaticOverrides(ExportEntry instance)
    {
        PropertyCollection result = [];
        if (instance.GetBinaryData<MaterialInstance>()?.SM3StaticParameterSet is not { } key) return result;
        foreach (var p in key.StaticSwitchParameters.Where(p => p.bOverride))
        {
            var parameter = StaticParameter(p.ParameterName, "Static switch", new BoolProperty(p.Value, "ParameterValue"),
                CommonStructs.GuidProp(p.ExpressionGUID, "ExpressionGUID"), instance.FileRef, true);
            Set(result, parameter, parameter.Template.GetProp<Property>("ParameterValue"));
        }
        foreach (var p in key.StaticComponentMaskParameters.Where(p => p.bOverride))
        {
            var value = new StructProperty("StaticComponentMaskParameter", [new BoolProperty(p.R, "R"), new BoolProperty(p.G, "G"),
                new BoolProperty(p.B, "B"), new BoolProperty(p.A, "A")], "ParameterValue");
            var parameter = StaticParameter(p.ParameterName, "Static mask", value,
                CommonStructs.GuidProp(p.ExpressionGUID, "ExpressionGUID"), instance.FileRef, true);
            Set(result, parameter, value);
        }
        return result;
    }

    internal static StaticParameterSet StaticKey(IEnumerable<Parameter> parameters, Guid id, StaticParameterSet original)
    {
        var values = parameters.Where(p => p.IsStatic).ToArray();
        return new()
        {
            BaseMaterialId = id,
            StaticSwitchParameters = values.Where(p => p.Kind == "Static switch").Select(p => new StaticParameterSet.StaticSwitchParameter
            {
                ParameterName = p.Name, bOverride = p.IsOverride, ExpressionGUID = CommonStructs.GetGuid(p.Template.GetProp<StructProperty>("ExpressionGUID")),
                Value = p.Template.GetProp<BoolProperty>("ParameterValue").Value
            }).ToArray(),
            StaticComponentMaskParameters = values.Where(p => p.Kind == "Static mask").Select(p =>
            {
                var mask = p.Template.GetProp<StructProperty>("ParameterValue");
                return new StaticParameterSet.StaticComponentMaskParameter
                {
                    ParameterName = p.Name, bOverride = p.IsOverride, ExpressionGUID = CommonStructs.GetGuid(p.Template.GetProp<StructProperty>("ExpressionGUID")),
                    R = mask.GetProp<BoolProperty>("R").Value, G = mask.GetProp<BoolProperty>("G").Value,
                    B = mask.GetProp<BoolProperty>("B").Value, A = mask.GetProp<BoolProperty>("A").Value
                };
            }).ToArray(),
            NormalParameters = original?.NormalParameters ?? [], TerrainWeightParameters = original?.TerrainWeightParameters ?? []
        };
    }

    internal static ExportEntry Apply(ExportEntry source, PropertyCollection draft, string newName = null,
        IReadOnlyDictionary<int, AssetReference> assets = null)
    {
        using var edit = PackageEditScope.Begin(source.FileRef);
        var target = Write(source, draft, newName, assets);
        edit.Complete();
        return target;
    }

    // The compiled installer owns the transaction covering both these properties and the shader cache.
    internal static ExportEntry Write(ExportEntry source, PropertyCollection draft, string newName,
        IReadOnlyDictionary<int, AssetReference> assets)
    {
        using var assetSources = new PackageCache();
        ExportEntry target = source;
        if (newName != null)
        {
            string name = newName.Trim();
            if (name.Length == 0 || !char.IsAsciiLetter(name[0]) || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                throw new ArgumentException("Enter a name starting with a letter and using only letters, numbers and underscores.");
            string path = source.Parent == null ? name : $"{source.Parent.InstancedFullPath}.{name}";
            if (source.FileRef.FindEntry(path) != null) throw new ArgumentException($"'{path}' already exists.");
            target = source.Clone();
            target.ObjectName = name;
        }
        // Keep unrelated properties and the binary, including the compiled static permutation.
        var properties = target.GetProperties();
        foreach (string name in Arrays)
        {
            properties.RemoveNamedProperty(name);
            if (draft.GetProp<Property>(name) is not { } value) continue;
            var copy = value.DeepClone();
            if (name == "TextureParameterValues" && copy is ArrayProperty<StructProperty> textures && assets != null)
                foreach (var texture in textures)
                    if (texture.GetProp<ObjectProperty>("ParameterValue") is { } reference && assets.TryGetValue(reference.Value, out var asset))
                        reference.Value = AssetPorting.Copy(asset, source.FileRef, assetSources).UIndex;
            properties.Add(copy);
        }
        target.WriteProperties(properties);
        if (newName != null) source.FileRef.AddExport(target);
        return target;
    }
}
