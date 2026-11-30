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
    //an instance's parameter value properties, which its draft holds
    private static readonly string[] DynamicArrays = [ArrayName(ParameterKind.Scalar), ArrayName(ParameterKind.Vector), ArrayName(ParameterKind.Texture)];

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

    internal enum ParameterKind { Scalar, Vector, Texture, StaticSwitch, StaticMask }

    /// <summary>The property array a kind of parameter's values are in: an instance's for the dynamic kinds, a draft's static overrides
    /// (<see cref="ReadStaticOverrides"/>) for the static ones, whose values are the static permutation's, not properties</summary>
    internal static string ArrayName(ParameterKind kind) => kind switch
    {
        ParameterKind.Scalar => "ScalarParameterValues",
        ParameterKind.Vector => "VectorParameterValues",
        ParameterKind.Texture => "TextureParameterValues",
        ParameterKind.StaticSwitch => "StaticSwitchParameterValues",
        ParameterKind.StaticMask => "StaticComponentMaskParameterValues",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    //the struct each of ArrayName(kind)'s entries is: a time-varying instance's dynamic kinds' are ...OverTime, with a curve and when it plays
    private static string StructName(ParameterKind kind, bool timeVarying = false) => kind switch
    {
        ParameterKind.Scalar => timeVarying ? "ScalarParameterValueOverTime" : "ScalarParameterValue",
        ParameterKind.Vector => timeVarying ? "VectorParameterValueOverTime" : "VectorParameterValue",
        ParameterKind.Texture => timeVarying ? "TextureParameterValueOverTime" : "TextureParameterValue",
        ParameterKind.StaticSwitch => "StaticSwitchParameterValue",
        ParameterKind.StaticMask => "StaticComponentMaskParameterValue",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>
    /// Whether <paramref name="instance"/> is a MaterialInstanceTimeVarying, whose parameter values can follow a curve: it doesn't subclass
    /// MaterialInstanceConstant, and its arrays hold ...ParameterValueOverTime structs
    /// </summary>
    internal static bool IsTimeVarying(IEntry instance) => instance.IsA("MaterialInstanceTimeVarying");

    /// <summary>
    /// <paramref name="entry"/> (a dynamic parameter's value, from wherever it was found) as <paramref name="instance"/>'s array holds one: its name, value
    /// and expression GUID, with the rest of the instance's struct, which for a time-varying one is the entry's own curve and timing if it has them
    /// </summary>
    internal static StructProperty Shape(StructProperty entry, ParameterKind kind, IEntry instance)
    {
        string structName = StructName(kind, IsTimeVarying(instance));
        var shaped = GlobalUnrealObjectInfo.getDefaultStructValue(MEGame.LE3, structName, true, null) ??
            throw new InvalidOperationException($"LE3 has no {structName} struct.");
        shaped.RemoveAll(p => p is NoneProperty);
        foreach (var field in shaped.ToArray())
            if (entry.GetProp<Property>(field.Name) is { } own && own.GetType() == field.GetType() &&
                (field is not StructProperty fieldStruct || own is StructProperty ownStruct && ownStruct.StructType == fieldStruct.StructType))
                shaped.AddOrReplaceProp(own.DeepClone());
        return new StructProperty(structName, shaped);
    }

    internal static string DisplayName(ParameterKind kind) => kind switch
    {
        ParameterKind.StaticSwitch => "Static switch",
        ParameterKind.StaticMask => "Static mask",
        _ => kind.ToString()
    };

    internal sealed record Parameter(NameReference Name, ParameterKind Kind, StructProperty Template, IMEPackage Package,
        bool IsOverride)
    {
        public string ArrayName => MaterialInstanceParameters.ArrayName(Kind);
        public bool IsStatic => Kind is ParameterKind.StaticSwitch or ParameterKind.StaticMask;
        //what a texture parameter's value can be
        public MaterialReferenceRequirement Requirement { get; init; } = MaterialReferenceRequirement.OfClass("Texture");
        public string Value => Format(Template.GetProp<Property>("ParameterValue"), Package);
    }

    internal static IReadOnlyList<Parameter> Read(ExportEntry source, PropertyCollection draft, PackageCache cache,
        PropertyCollection staticOverrides = null)
    {
        var result = new Dictionary<(ParameterKind, NameReference), Parameter>();
        var visited = new HashSet<ExportEntry>();
        for (var current = source; current != null && visited.Add(current);)
        {
            bool local = current == source;
            var props = local ? draft : current.GetProperties();
            foreach (var kind in new[] { ParameterKind.Scalar, ParameterKind.Vector, ParameterKind.Texture })
            {
                foreach (var parameter in props.GetProp<ArrayProperty<StructProperty>>(ArrayName(kind))?.ToArray() ?? [])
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
                    ParameterKind kind;
                    Property value;
                    if (node.ClassName == "MaterialExpressionStaticSwitchParameter")
                    {
                        kind = ParameterKind.StaticSwitch;
                        value = new BoolProperty(DefaultFlag("DefaultValue"), "ParameterValue");
                    }
                    else if (node.ClassName == "MaterialExpressionStaticComponentMaskParameter")
                    {
                        kind = ParameterKind.StaticMask;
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
                    ParameterKind? found = expression.ClassName switch
                    {
                        "MaterialExpressionScalarParameter" => ParameterKind.Scalar,
                        "MaterialExpressionVectorParameter" => ParameterKind.Vector,
                        _ when expression.IsA("MaterialExpressionTextureSampleParameter") => ParameterKind.Texture,
                        _ => null
                    };
                    if (found is not { } kind) continue;
                    var value = values.GetProp<Property>(kind == ParameterKind.Texture ? "Texture" : "DefaultValue")?.DeepClone();
                    value ??= kind == ParameterKind.Scalar ? new FloatProperty(0) : kind == ParameterKind.Texture ? new ObjectProperty(0) :
                        new StructProperty("LinearColor", [new FloatProperty(0, "R"), new FloatProperty(0, "G"),
                            new FloatProperty(0, "B"), new FloatProperty(0, "A")], isImmutable: true);
                    value.Name = "ParameterValue";
                    var template = new StructProperty(StructName(kind), [new NameProperty(name.Value, "ParameterName"), value]);
                    if (values.GetProp<StructProperty>("ExpressionGUID") is { } guid) template.Properties.Add(guid.DeepClone());
                    result.TryAdd((kind, name.Value), new(name.Value, kind, template, current.FileRef, false));
                    if (kind == ParameterKind.Texture)
                        result[(kind, name.Value)] = result[(kind, name.Value)] with
                        {
                            Requirement = MaterialReferenceRequirement.For(expression.ClassName, "Texture", "Texture")
                        };
                }
                break;
            }
            var statics = local && staticOverrides != null ? staticOverrides : ReadStaticOverrides(current);
            foreach (var kind in new[] { ParameterKind.StaticSwitch, ParameterKind.StaticMask })
                foreach (var p in statics.GetProp<ArrayProperty<StructProperty>>(ArrayName(kind))?.ToArray() ?? [])
                {
                    var name = p.GetProp<NameProperty>("ParameterName").Value;
                    result.TryAdd((kind, name), new(name, kind, p, current.FileRef, local));
                }
            current = EffectiveLightingProperties.ResolveReference(current, "Parent", cache);
        }
        // (an inherited one is what overriding it writes: as the instance's array holds one, which a parent of the other class's doesn't)
        return result.Values.Select(p => p.IsStatic ? p : p with { Template = Shape(p.Template, p.Kind, source) })
            .OrderBy(p => p.Kind).ThenBy(p => p.Name.Instanced, StringComparer.OrdinalIgnoreCase).ToArray();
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
                    if (entry == null || !parameter.Requirement.Accepts(entry))
                        throw new FormatException($"Enter the path of a {parameter.Requirement.Description} import or export in this package, or None.");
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
        SetEntry(draft, parameter, updated);
    }

    /// <summary>
    /// Has the draft override the parameter with <paramref name="updated"/>, its whole entry: a time-varying one's curve and timing too. A new override of
    /// a time-varying scalar or vector (an entry with a curve, keys or not) auto-activates, unless the edit set whether it does: the game doesn't play a
    /// curve until it's activated, and one added later should play. Returns the entry written
    /// </summary>
    internal static StructProperty SetEntry(PropertyCollection draft, Parameter parameter, StructProperty updated)
    {
        var array = draft.GetProp<ArrayProperty<StructProperty>>(parameter.ArrayName);
        if (array == null) draft.Add(array = new(parameter.ArrayName));
        int index = Array.FindIndex(array.ToArray(), p => p.GetProp<NameProperty>("ParameterName")?.Value == parameter.Name);
        if (index < 0 && updated.GetProp<StructProperty>("ParameterValueCurve") != null &&
            updated.GetProp<BoolProperty>("bAutoActivate") is { } activates && activates.Value == parameter.Template.GetProp<BoolProperty>("bAutoActivate")?.Value)
            activates.Value = true;
        if (index < 0) array.Add(updated);
        else array[index] = updated;
        return updated;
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

    private static Parameter StaticParameter(NameReference name, ParameterKind kind, Property value, StructProperty guid,
        IMEPackage package, bool local)
    {
        var template = new StructProperty("StaticParameter", [new NameProperty(name, "ParameterName"), value]);
        template.Properties.Add(guid?.DeepClone() ?? CommonStructs.GuidProp(Guid.Empty, "ExpressionGUID"));
        return new(name, kind, template, package, local);
    }

    /// <summary>The binary of <paramref name="instance"/>'s static permutation, or null if it hasn't one: the game reads none unless bHasStaticPermutationResource says so</summary>
    internal static MaterialInstance StaticPermutation(ExportEntry instance) =>
        instance.GetProperty<BoolProperty>("bHasStaticPermutationResource")?.Value == true ? instance.GetBinaryData<MaterialInstance>() : null;

    internal static PropertyCollection ReadStaticOverrides(ExportEntry instance)
    {
        PropertyCollection result = [];
        if (StaticPermutation(instance)?.SM3StaticParameterSet is not { } key) return result;
        foreach (var p in key.StaticSwitchParameters.Where(p => p.bOverride))
        {
            var parameter = StaticParameter(p.ParameterName, ParameterKind.StaticSwitch, new BoolProperty(p.Value, "ParameterValue"),
                CommonStructs.GuidProp(p.ExpressionGUID, "ExpressionGUID"), instance.FileRef, true);
            Set(result, parameter, parameter.Template.GetProp<Property>("ParameterValue"));
        }
        foreach (var p in key.StaticComponentMaskParameters.Where(p => p.bOverride))
        {
            var value = new StructProperty("StaticComponentMaskParameter", [new BoolProperty(p.R, "R"), new BoolProperty(p.G, "G"),
                new BoolProperty(p.B, "B"), new BoolProperty(p.A, "A")], "ParameterValue");
            var parameter = StaticParameter(p.ParameterName, ParameterKind.StaticMask, value,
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
            StaticSwitchParameters = values.Where(p => p.Kind == ParameterKind.StaticSwitch).Select(p => new StaticParameterSet.StaticSwitchParameter
            {
                ParameterName = p.Name, bOverride = p.IsOverride, ExpressionGUID = CommonStructs.GetGuid(p.Template.GetProp<StructProperty>("ExpressionGUID")),
                Value = p.Template.GetProp<BoolProperty>("ParameterValue").Value
            }).ToArray(),
            StaticComponentMaskParameters = values.Where(p => p.Kind == ParameterKind.StaticMask).Select(p =>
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

    /// <summary>
    /// Where a copy of <paramref name="source"/> named <paramref name="newName"/> would be (<see cref="NewExportPath"/>): its path, and whether it's a
    /// forced export itself. Throws if it can't be made
    /// </summary>
    internal static (string Path, bool OwnForcedExport) CopyPath(ExportEntry source, string newName)
    {
        var place = CopyTarget(source, newName, out bool ownForcedExport);
        return (place.Path, ownForcedExport);
    }

    private static NewExportPath CopyTarget(ExportEntry source, string newName, out bool ownForcedExport) =>
        NewExportPath.ForCopy(source.FileRef, newName, source, out ownForcedExport, out _);

    // The compiled installer owns the transaction covering both these properties and the shader cache.
    internal static ExportEntry Write(ExportEntry source, PropertyCollection draft, string newName,
        IReadOnlyDictionary<int, AssetReference> assets)
    {
        using var assetSources = new PackageCache();
        ExportEntry target = source;
        if (newName != null)
        {
            var place = CopyTarget(source, newName, out bool ownForcedExport);
            var parent = place.CreateParent(source.FileRef);
            target = source.Clone(newParentUIndex: parent?.UIndex ?? 0);
            target.ObjectName = place.ObjectName;
            target.SetForcedExportFlag(ownForcedExport);
        }
        // Keep unrelated properties and the binary, including the compiled static permutation.
        var properties = target.GetProperties();
        foreach (string name in DynamicArrays)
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
