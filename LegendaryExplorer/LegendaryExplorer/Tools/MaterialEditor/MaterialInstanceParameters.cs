using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using LegendaryExplorer.Tools.LevelEditor;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>Dynamic properties and detached static overrides for an instance parameter draft.</summary>
internal static class MaterialInstanceParameters
{
    //an instance's parameter value properties, which its draft holds
    private static readonly string[] DynamicArrays = [ArrayName(ParameterKind.Scalar), ArrayName(ParameterKind.Vector), ArrayName(ParameterKind.Texture)];

    internal static bool IsDecalMaterial(ExportEntry source, PackageCache cache) => BaseMaterial(source, cache)?.IsA("DecalMaterial") == true;

    internal static bool IsMaterialEffectMaterial(ExportEntry source, PackageCache cache) =>
        BaseMaterial(source, cache)?.GetProperty<BoolProperty>("bUsedWithMaterialEffect")?.Value == true;

    private static IEnumerable<ExportEntry> ParentChain(ExportEntry source, PackageCache cache)
    {
        var visited = new HashSet<ExportEntry>();
        for (var current = source; current != null && visited.Add(current);)
        {
            yield return current;
            if (EffectsMaterialUser.Is(current)) current = EffectsMaterialUser.Base(current, cache);
            else if (!current.IsA("MaterialInstance")) yield break;
            else current = EffectiveLightingProperties.ResolveReference(current, "Parent", cache);
        }
    }

    //the material an instance's chain of parents ends in (source itself if it's not an instance), through an effects user's base material, or null if
    //the chain is broken or loops
    private static ExportEntry BaseMaterial(ExportEntry source, PackageCache cache) =>
        ParentChain(source, cache).LastOrDefault() is { } last && !EffectsMaterialUser.Is(last) && !last.IsA("MaterialInstance") ? last : null;

    internal static IEntry ParentReference(ExportEntry instance, PackageCache cache)
    {
        var (property, package) = EffectiveLightingProperties.Reference(instance, "Parent", cache);
        return property?.ResolveToEntry(package);
    }

    internal sealed record Navigation(IEntry Reference, ExportEntry Parent, ExportEntry Base, IReadOnlyList<ExportEntry> Chain);

    // Keep the reference for display even when an import can't be resolved. An effects user isn't editable,
    // but its base can still be reached through it.
    internal static Navigation NavigationTargets(ExportEntry instance, PackageCache cache)
    {
        var reference = ParentReference(instance, cache);
        var parent = EffectiveLightingProperties.Resolve(reference, cache);
        List<ExportEntry> chain = [instance, ..ParentChain(parent, cache)];
        var root = chain.Count > 1 && !EffectsMaterialUser.Is(chain[^1]) && !chain[^1].IsA("MaterialInstance") ? chain[^1] : null;
        return new(reference,
            parent != instance && MaterialGraphDocument.Supports(parent) ? parent : null,
            root != parent && MaterialGraphDocument.Supports(root) ? root : null,
            chain);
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
    internal static StructProperty Shape(StructProperty entry, ParameterKind kind, IEntry instance) => Shape(entry, StructName(kind, IsTimeVarying(instance)), instance.Game);

    private static StructProperty Shape(StructProperty entry, string structName, MEGame game)
    {
        var shaped = GlobalUnrealObjectInfo.getDefaultStructValue(game, structName, true, null) ??
            throw new InvalidOperationException($"{game} has no {structName} struct.");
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
        bool IsOverride, bool IsReadOnly = false)
    {
        public string ArrayName => MaterialInstanceParameters.ArrayName(Kind);
        public bool IsStatic => Kind is ParameterKind.StaticSwitch or ParameterKind.StaticMask;
        //what a texture parameter's value can be
        public MaterialReferenceRequirement Requirement { get; init; } = MaterialReferenceRequirement.OfClass("Texture", Package?.Game ?? MEGame.LE3);
        public string Value => Format(Template.GetProp<Property>("ParameterValue"), Package);
    }

    /// <summary>
    /// The parameters <paramref name="source"/> overrides (with <paramref name="draft"/>'s values) and inherits. An instance below an effects user
    /// (<see cref="EffectsMaterialUser"/>) inherits its base material's: it's the same instance whichever material the user's multiplexor swaps in, so
    /// parameters only the effects' combined materials have aren't listed (an override it already has is). No static permutation fits every material
    /// swapped in, so no static parameters are listed for it, nor for the instances between it and the user
    /// </summary>
    internal static IReadOnlyList<Parameter> Read(ExportEntry source, PropertyCollection draft, PackageCache cache,
        PropertyCollection staticOverrides = null)
    {
        var result = new Dictionary<(ParameterKind, NameReference), Parameter>();
        var visited = new HashSet<ExportEntry>();
        bool baseGraphAvailable = false;
        bool hasStatics = EffectsMaterialUser.Find(source, cache) == null;
        var fallbackSets = new List<(StaticParameterSet Key, IMEPackage Package)>();
        for (var current = source; current != null && visited.Add(current);)
        {
            if (EffectsMaterialUser.Is(current))
            {
                current = EffectsMaterialUser.Base(current, cache);
                continue;
            }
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
                using var baseDocument = hasStatics ? new MaterialGraphDocument(current) : null;
                baseGraphAvailable = baseDocument?.GraphAvailable == true;
                foreach (var node in baseDocument?.Draft.Nodes ?? [])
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
                        (GlobalUnrealObjectInfo.getClassDefaults(current.Game, node.ClassName, "MaterialExpression") ??
                         (current.Game.IsLEGame3() ? GlobalUnrealObjectInfo.getClassDefaults(MEGame.LE3, node.ClassName, "MaterialExpression") : null))
                        ?.GetProp<BoolProperty>(property))?.Value ?? false;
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
                            Requirement = MaterialReferenceRequirement.For(expression.ClassName, "Texture", "Texture", current.Game)
                        };
                }
                break;
            }
            var permutationKey = hasStatics ? TryStaticPermutation(current)?.SM3StaticParameterSet : null;
            PropertyCollection statics = !hasStatics ? [] : local && staticOverrides != null ? staticOverrides : ReadStaticOverrides(permutationKey, current.FileRef);
            foreach (var kind in new[] { ParameterKind.StaticSwitch, ParameterKind.StaticMask })
                foreach (var p in statics.GetProp<ArrayProperty<StructProperty>>(ArrayName(kind))?.ToArray() ?? [])
                {
                    var name = p.GetProp<NameProperty>("ParameterName").Value;
                    result.TryAdd((kind, name), new(name, kind, p, current.FileRef, local));
                }
            if (permutationKey != null)
                fallbackSets.Add((permutationKey, current.FileRef));
            current = EffectiveLightingProperties.ResolveReference(current, "Parent", cache);
        }
        if (!baseGraphAvailable)
        {
            foreach (var (key, package) in fallbackSets)
            {
                foreach (var p in key.StaticSwitchParameters.Where(p => !p.bOverride))
                    result.TryAdd((ParameterKind.StaticSwitch, p.ParameterName), StaticParameter(p.ParameterName, ParameterKind.StaticSwitch,
                        new BoolProperty(p.Value, "ParameterValue"), CommonStructs.GuidProp(p.ExpressionGUID, "ExpressionGUID"), package, false));
                foreach (var p in key.StaticComponentMaskParameters.Where(p => !p.bOverride))
                {
                    var value = new StructProperty("StaticComponentMaskParameter", [new BoolProperty(p.R, "R"), new BoolProperty(p.G, "G"),
                        new BoolProperty(p.B, "B"), new BoolProperty(p.A, "A")], "ParameterValue");
                    result.TryAdd((ParameterKind.StaticMask, p.ParameterName), StaticParameter(p.ParameterName, ParameterKind.StaticMask,
                        value, CommonStructs.GuidProp(p.ExpressionGUID, "ExpressionGUID"), package, false));
                }
            }
        }
        // (an inherited one is what overriding it writes: as the instance's array holds one, which a parent of the other class's doesn't)
        return result.Values.Select(p =>
            {
                var shaped = p.IsStatic ? p : p with { Template = Shape(p.Template, p.Kind, source) };
                return p.IsStatic && !baseGraphAvailable ? shaped with { IsReadOnly = true } : shaped;
            })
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

    private static MaterialInstance TryStaticPermutation(ExportEntry instance)
    {
        try
        {
            return StaticPermutation(instance);
        }
        catch (EndOfStreamException)
        {
            return null;
        }
    }

    internal static PropertyCollection ReadStaticOverrides(ExportEntry instance) =>
        ReadStaticOverrides(TryStaticPermutation(instance)?.SM3StaticParameterSet, instance.FileRef);

    private static PropertyCollection ReadStaticOverrides(StaticParameterSet key, IMEPackage package)
    {
        PropertyCollection result = [];
        if (key == null) return result;
        foreach (var p in key.StaticSwitchParameters.Where(p => p.bOverride))
        {
            var parameter = StaticParameter(p.ParameterName, ParameterKind.StaticSwitch, new BoolProperty(p.Value, "ParameterValue"),
                CommonStructs.GuidProp(p.ExpressionGUID, "ExpressionGUID"), package, true);
            Set(result, parameter, parameter.Template.GetProp<Property>("ParameterValue"));
        }
        foreach (var p in key.StaticComponentMaskParameters.Where(p => p.bOverride))
        {
            var value = new StructProperty("StaticComponentMaskParameter", [new BoolProperty(p.R, "R"), new BoolProperty(p.G, "G"),
                new BoolProperty(p.B, "B"), new BoolProperty(p.A, "A")], "ParameterValue");
            var parameter = StaticParameter(p.ParameterName, ParameterKind.StaticMask, value,
                CommonStructs.GuidProp(p.ExpressionGUID, "ExpressionGUID"), package, true);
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

    /// <summary>Throws why a new instance can't be at <paramref name="typed"/> (<see cref="NewExportPath.Combine"/>) in <paramref name="destination"/></summary>
    internal static void CheckNewPath(IMEPackage destination, string typed) => NewExportPath.ForCopy(destination, typed, null, out _, out _);

    /// <summary>
    /// Whether a new material instance can be created with <paramref name="parent"/> as its Parent. Materials whose source graph is unavailable
    /// can still have instances created from them, as long as they do not have static switch or static component mask parameters.
    /// </summary>
    internal static bool CanCreateInstance(IEntry parent, out string reason, PackageCache cache = null)
    {
        reason = null;
        if (parent == null) return true;
        PackageCache ownedCache = null;
        try
        {
            var resolveCache = cache ?? (ownedCache = new PackageCache());
            var resolved = parent as ExportEntry ?? (parent is ImportEntry import ? EntryImporter.ResolveImport(import, resolveCache) : null);
            if (resolved == null) return true;

            bool hasStaticSwitches = false;
            ExportEntry baseMaterial = null;
            var visited = new HashSet<ExportEntry>();
            for (var current = resolved; current != null && visited.Add(current);)
            {
                if (!current.IsA("MaterialInstance"))
                {
                    if (current.IsA("Material")) baseMaterial = current;
                    break;
                }
                if (TryStaticPermutation(current)?.SM3StaticParameterSet is { } key &&
                    (key.StaticSwitchParameters.Length > 0 || key.StaticComponentMaskParameters.Length > 0))
                    hasStaticSwitches = true;
                current = EffectiveLightingProperties.ResolveReference(current, "Parent", resolveCache);
            }

            if (baseMaterial != null && MaterialGraphDocument.Supports(baseMaterial))
            {
                if (MaterialGraphDocument.ArchiveFor(baseMaterial.Game).ContainsMaterialPath(baseMaterial.MemoryFullPath))
                    return true;
                using var baseDocument = new MaterialGraphDocument(baseMaterial);
                if (baseDocument.GraphAvailable) return true;
                if (baseDocument.Draft.Nodes.Any(n => n.ClassName is "MaterialExpressionStaticSwitchParameter" or "MaterialExpressionStaticComponentMaskParameter"))
                    hasStaticSwitches = true;
            }

            if (hasStaticSwitches)
            {
                reason = $"Cannot create an instance of {parent.ObjectName.Instanced} because its base material's graph is unavailable and it has static switches.";
                return false;
            }
            return true;
        }
        finally
        {
            ownedCache?.Dispose();
        }
    }

    internal static void ThrowIfCannotCreateInstance(IEntry parent, PackageCache cache = null)
    {
        if (!CanCreateInstance(parent, out string reason, cache))
            throw new InvalidOperationException(reason);
    }

    /// <summary>
    /// Makes an instance of <paramref name="parent"/>, of <paramref name="className"/> (a MaterialInstanceConstant or MaterialInstanceTimeVarying), at
    /// <paramref name="typed"/> (<see cref="NewExportPath.Combine"/>) in its package, overriding nothing, as the Level Editor makes one
    /// (<see cref="MaterialWorkspace.CreateInstance"/>). All or nothing
    /// </summary>
    internal static ExportEntry Create(ExportEntry parent, string className, string typed)
    {
        ThrowIfCannotCreateInstance(parent);
        var destination = parent.FileRef;
        var place = NewExportPath.ForCopy(destination, typed, null, out _, out _);
        using var edit = PackageEditScope.Begin(destination);
        var instance = new ExportEntry(destination, place.CreateParent(destination), place.ObjectName)
        {
            Class = EngineClass(destination, className)
        };
        instance.ObjectFlags |= UnrealFlags.EObjectFlags.Public | UnrealFlags.EObjectFlags.Standalone;
        instance = TrashRecycling.Add(instance);
        instance.WriteProperty(new ObjectProperty(parent.UIndex, "Parent"));
        edit.Complete();
        return instance;
    }

    // An Engine class in destination: its own export when destination is Engine.pcc, otherwise an import
    // (imported directly, as EnsureClassIsInFile hides a failure, which the scope must see to undo what's made)
    private static IEntry EngineClass(IMEPackage destination, string className) =>
        destination.FindExport(className, "Class") ?? destination.GetEntryOrAddImport($"Engine.{className}", "Class");

    /// <summary>The class <see cref="Convert(ExportEntry)"/> makes <paramref name="instance"/>: a time-varying one becomes constant, and a constant one time-varying</summary>
    internal static string ConvertedClass(ExportEntry instance) => IsTimeVarying(instance) ? "MaterialInstanceConstant" : "MaterialInstanceTimeVarying";

    /// <summary>A prepared in-place conversion of an instance (<see cref="PrepareConversion"/>), applied by <see cref="Convert(PreparedConversion)"/></summary>
    internal sealed class PreparedConversion
    {
        internal ExportEntry Instance { get; }
        internal string NewClass { get; }
        internal PropertyCollection Properties { get; }
        /// <summary>What applying the conversion loses: a time-varying instance's curves and properties the target class hasn't got</summary>
        internal IReadOnlyList<string> Losses { get; }

        internal PreparedConversion(ExportEntry instance, string newClass, PropertyCollection properties, IReadOnlyList<string> losses) =>
            (Instance, NewClass, Properties, Losses) = (instance, newClass, properties, losses);
    }

    /// <summary>
    /// Validates <paramref name="instance"/> and builds its converted properties and losses (<see cref="PreparedConversion.Losses"/>): a time-varying one's
    /// curves (the constant one keeps each parameter's value), and its properties that the other class hasn't got. Throws why it can't be converted
    /// </summary>
    internal static PreparedConversion PrepareConversion(ExportEntry instance)
    {
        var losses = new List<string>();
        var properties = Converted(instance, losses, out string newClass);
        return new PreparedConversion(instance, newClass, properties, losses);
    }

    /// <summary>
    /// Makes <paramref name="instance"/> a <see cref="ConvertedClass"/>, in place: its parameter values are written as that class's entries (a constant one's
    /// keep their value, losing their curve and timing; a time-varying one's have no curve, so the game applies their value as it is), and its properties that
    /// class hasn't got are dropped. Its static permutation, which both classes serialize alike, is kept. All or nothing
    /// </summary>
    internal static void Convert(ExportEntry instance) => Convert(PrepareConversion(instance));

    /// <summary>Applies a <see cref="PreparedConversion"/> in place. All or nothing</summary>
    internal static void Convert(PreparedConversion prepared)
    {
        var instance = prepared.Instance;
        using var edit = PackageEditScope.Begin(instance.FileRef);
        // Write properties while the export still has its old class so propsEnd() parses its existing layout if uncached.
        instance.WriteProperties(prepared.Properties);
        instance.Class = EngineClass(instance.FileRef, prepared.NewClass);
        edit.Complete();
    }

    private static readonly ParameterKind[] DynamicKinds = [ParameterKind.Scalar, ParameterKind.Vector, ParameterKind.Texture];

    //instance's properties as ConvertedClass's, adding what's lost to losses; throws why it can't be converted
    private static PropertyCollection Converted(ExportEntry instance, List<string> losses, out string newClass)
    {
        if (!MaterialGraphDocument.Supports(instance) || !instance.IsA("MaterialInstance"))
            throw new ArgumentException($"{instance.ObjectName.Instanced} isn't an LE1, LE2, LE3 or LMP material instance.");
        // (one made from a template: what it inherits from that is of its class)
        if (instance.Archetype is not null)
            throw new InvalidOperationException($"{instance.ObjectName.Instanced} is made from the template {instance.Archetype.InstancedFullPath}, so it can't change class.");
        newClass = ConvertedClass(instance);
        bool toTimeVarying = newClass == "MaterialInstanceTimeVarying";
        string[] mistyped = ReferencesRequiringItsClass(instance, newClass).Distinct().ToArray();
        if (mistyped.Length != 0)
            throw new InvalidOperationException($"{instance.ObjectName.Instanced} can't be a {newClass}, as these must be of a class it wouldn't be:{Environment.NewLine}" +
                string.Join(Environment.NewLine, mistyped));

        var result = new PropertyCollection();
        foreach (var property in instance.GetProperties())
        {
            if (property is NoneProperty) continue;
            int kindIndex = Array.IndexOf(DynamicArrays, property.Name.Name);
            string targetStruct = kindIndex >= 0 ? StructName(DynamicKinds[kindIndex], toTimeVarying) :
                property.Name.Name == "FontParameterValues" ? (toTimeVarying ? "FontParameterValueOverTime" : "FontParameterValue") : null;
            if (targetStruct != null && property is ArrayProperty<StructProperty> entries)
            {
                var converted = new ArrayProperty<StructProperty>(property.Name);
                foreach (var entry in entries)
                {
                    if (kindIndex >= 0 && !toTimeVarying && entry.GetProp<StructProperty>("ParameterValueCurve")?.GetProp<ArrayProperty<StructProperty>>("Points") is { Count: > 0 })
                        losses.Add($"the curve of {DisplayName(DynamicKinds[kindIndex]).ToLowerInvariant()} parameter {entry.GetProp<NameProperty>("ParameterName")?.Value.Instanced}");
                    var shaped = Shape(entry, targetStruct, instance.Game);
                    // (as a new override in the editor does: SetEntry)
                    if (shaped.GetProp<StructProperty>("ParameterValueCurve") != null && shaped.GetProp<BoolProperty>("bAutoActivate") is { } activates)
                        activates.Value = true;
                    converted.Add(shaped);
                }
                result.Add(converted);
            }
            else if (GlobalUnrealObjectInfo.GetPropertyInfo(instance.Game, property.Name, newClass) == null) losses.Add($"its {property.Name.Instanced} property");
            else result.Add(property);
        }
        return result;
    }

    //where instance's package has it as an archetype or property whose class newClass isn't: "Export's Archetype/Property (Class)"
    private static IEnumerable<string> ReferencesRequiringItsClass(ExportEntry instance, string newClass)
    {
        foreach (var (entry, locations) in instance.GetEntriesThatReferenceThisOne())
        {
            if (entry is not ExportEntry referencer) continue;
            if (referencer.Archetype == instance)
                yield return $"{referencer.InstancedFullPath}'s Archetype ({referencer.ClassName})";
            if (!locations.Any(location => location.StartsWith("Property:", StringComparison.Ordinal))) continue;
            foreach (var (name, declared) in References(referencer.GetProperties(), referencer.ClassName, referencer))
                if (!GlobalUnrealObjectInfo.IsA(newClass, declared, instance.Game))
                    yield return $"{referencer.InstancedFullPath}'s {name} ({declared})";
        }

        //the properties in properties, of containing (a class or struct), that are to instance, and the class each is declared as
        IEnumerable<(string Name, string Declared)> References(IEnumerable<Property> properties, string containing, ExportEntry referencer)
        {
            foreach (var property in properties)
            {
                switch (property)
                {
                    case ObjectProperty reference when reference.Value == instance.UIndex:
                    case ArrayProperty<ObjectProperty> array when array.Any(item => item.Value == instance.UIndex):
                        if (GlobalUnrealObjectInfo.GetPropertyInfo(instance.Game, property.Name, containing, containingExport: referencer)?.Reference is { } declared)
                            yield return (property.Name.Instanced, declared);
                        break;
                    case StructProperty structProperty:
                        foreach (var found in References(structProperty.Properties, structProperty.StructType, referencer)) yield return found;
                        break;
                    case ArrayProperty<StructProperty> structs:
                        foreach (var item in structs)
                            foreach (var found in References(item.Properties, item.StructType, referencer)) yield return found;
                        break;
                }
            }
        }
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
        return newName != null ? TrashRecycling.Add(target) : target;
    }
}
