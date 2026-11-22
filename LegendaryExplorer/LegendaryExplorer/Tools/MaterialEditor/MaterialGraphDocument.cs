using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using LegendaryExplorer.Tools.LevelEditor;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Shaders;
using LegendaryExplorerCore.Gammtek;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Material = LegendaryExplorerCore.Unreal.BinaryConverters.Material;

namespace LegendaryExplorer.Tools.MaterialEditor;

internal sealed class MaterialGraphDocument : IDisposable
{
    private const int NewNodeStart = 1_000_000_000;
    private const string PositionX = "MaterialExpressionEditorX";
    private const string PositionY = "MaterialExpressionEditorY";
    private static readonly Lazy<MaterialGraphArchive> Archive = new(() => new(MEGame.LE3));
    private static readonly Lazy<Task> ArchivePreload = new(() => Task.Run(() => Archive.Value.Preload()));

    internal static Task PreloadArchiveAsync() => ArchivePreload.Value;

    internal sealed record Node(int Id, int SourceIndex, string ClassName, PropertyCollection Properties)
    {
        public Node Copy() => this with { Properties = Properties.DeepClone() };

        public Point Position
        {
            get => new(Properties.GetProp<IntProperty>(PositionX)?.Value ?? 0,
                       Properties.GetProp<IntProperty>(PositionY)?.Value ?? 0);
            set
            {
                Properties.AddOrReplaceProp(new IntProperty((int)Math.Round(value.X), PositionX));
                Properties.AddOrReplaceProp(new IntProperty((int)Math.Round(value.Y), PositionY));
            }
        }
    }

    internal sealed record Input(Node Node, string Label, NameReference Name, NameReference Type, StructProperty Value)
    {
        public int Source => Value?.GetProp<ObjectProperty>("Expression")?.Value ?? 0;
        public int OutputIndex => Value?.GetProp<IntProperty>("OutputIndex")?.Value ?? 0;
        public int Mask => ReadFlag("Mask") ? (ReadFlag("MaskR") ? 1 : 0) |
            (ReadFlag("MaskG") ? 2 : 0) | (ReadFlag("MaskB") ? 4 : 0) | (ReadFlag("MaskA") ? 8 : 0) : 0;

        private bool ReadFlag(string name) => Value?.GetProp<Property>(name) is IntProperty { Value: > 0 } or BoolProperty { Value: true };
    }

    internal sealed record State(Node Root, List<Node> Nodes, int NextId, IReadOnlyList<string> LoadErrors)
    {
        public Dictionary<int, AssetReference> Assets { get; init; } = [];
        public PropertyCollection InstanceStatics { get; init; } = [];
        public bool InstanceStaticsChanged { get; set; }
        public State Copy() => new(Root.Copy(), Nodes.Select(node => node.Copy()).ToList(), NextId, LoadErrors)
        {
            Assets = new(Assets), InstanceStatics = InstanceStatics.DeepClone(), InstanceStaticsChanged = InstanceStaticsChanged
        };
        public IEnumerable<Node> AllNodes => Nodes.Prepend(Root);
    }

    private readonly IMEPackage archivedPackage;
    private readonly ExportEntry graphSource;
    private readonly int originalIndex;
    private readonly string originalName;
    private readonly string originalPath;
    private int nextId = NewNodeStart;
    private int nextAssetId = int.MinValue;
    private readonly PackageCache assetPreviews = new();

    public bool IsStock { get; }
    public bool HasSource => originalIndex != 0;
    internal int SourceIndex => originalIndex;
    public bool GraphAvailable { get; }
    public bool IsInstance => ClassName is "MaterialInstanceConstant" or "MaterialInstanceTimeVarying";
    public bool IsDecal { get; }
    public string ClassName { get; }
    public State Draft { get; private set; }

    public static bool Supports(ExportEntry entry) => entry is { Game: MEGame.LE3, IsDefaultObject: false } &&
        entry.FileRef.Platform == MEPackage.GamePlatform.PC &&
        entry.ClassName is "Material" or "DecalMaterial" or "MaterialInstanceConstant" or "MaterialInstanceTimeVarying";

    public MaterialGraphDocument(ExportEntry source, string newClass = "Material")
    {
        if (source == null)
        {
            ClassName = newClass;
            IsDecal = newClass == "DecalMaterial";
            GraphAvailable = true;
            Draft = new(new(0, 0, newClass, []), [], nextId, []);
            return;
        }

        if (!Supports(source)) throw new ArgumentException("Select an LE3 material or material instance.");
        originalIndex = source.UIndex;
        originalName = source.ObjectName.Instanced;
        originalPath = source.MemoryFullPath;
        ClassName = source.ClassName;
        IsDecal = MaterialInstanceParameters.IsDecalMaterial(source, assetPreviews);

        if (IsInstance)
        {
            graphSource = source;
            Draft = new(new(0, 0, ClassName, source.GetProperties().DeepClone()), [], nextId, [])
            {
                InstanceStatics = MaterialInstanceParameters.ReadStaticOverrides(source)
            };
            return;
        }

        if (Archive.Value.ContainsMaterialPath(originalPath))
            archivedPackage = Archive.Value.OpenGraphPackage(source, out graphSource);

        IsStock = graphSource != null;
        if (IsStock && source.GetBinaryData<Material>()?.SM3MaterialResource is { } resource)
            Archive.Value.ResolveLocalTextureGroups(graphSource, source, resource);
        graphSource ??= source;

        var props = graphSource.GetProperties().DeepClone();
        if (IsStock)
        {
            var root = new Node(0, 0, ClassName, props);
            var inputs = Inputs(root).Select(input => input.Name).ToHashSet();
            foreach (var name in props.Select(p => p.Name).Where(name => !inputs.Contains(name) &&
                         name != "Expressions" && name != "EditorComments").Distinct().ToArray())
                props.RemoveNamedProperty(name);
            var cooked = source.GetProperties().DeepClone();
            foreach (var property in cooked.Where(p => !inputs.Contains(p.Name) && p.Name != "Expressions"))
            {
                foreach (var reference in ObjectReferences([property]))
                    reference.Value = PackageReference(reference.Value);
                props.AddOrReplaceProp(property);
            }
        }
        var errors = new List<string>();
        var expressionProperty = props.GetProp<Property>("Expressions");
        var expressions = expressionProperty as ArrayProperty<ObjectProperty>;
        if (expressionProperty != null && expressions == null)
            errors.Add("The material's Expressions property has an invalid array type.");
        var nodes = new List<Node>();
        var indices = new HashSet<int>();
        if (expressions != null)
        {
            foreach (var reference in expressions)
            {
                if (graphSource.FileRef.GetEntry(reference.Value) is not ExportEntry expression ||
                    expression.idxLink != graphSource.UIndex || !expression.IsA("MaterialExpression") ||
                    !indices.Add(reference.Value))
                {
                    errors.Add($"Expressions contains an invalid, duplicate or unowned reference ({reference.Value}).");
                    continue;
                }
                var node = new Node(reference.Value, reference.Value, expression.ClassName, expression.GetProperties().DeepClone());
                // Preserve authored positions. The editor arranges archived graphs after measuring their nodes.
                if (!IsStock && node.Properties.GetProp<IntProperty>(PositionX) == null)
                    node.Position = new((nodes.Count / 9) * 290, (nodes.Count % 9) * 155);
                nodes.Add(node);
            }
        }

        bool hasWiring = props.OfType<StructProperty>().Any(p => p.GetProp<ObjectProperty>("Expression")?.Value is > 0);
        bool looksStripped = nodes.Count > 0 && !hasWiring &&
            nodes.All(n => n.ClassName.Contains("Parameter", StringComparison.Ordinal) &&
                graphSource.FileRef.GetUExport(n.SourceIndex).GetProperty<IntProperty>(PositionX) == null);
        GraphAvailable = IsStock || ((expressions != null || hasWiring) && !looksStripped);
        Draft = new(new(0, 0, ClassName, props), nodes, nextId, errors);
    }

    public void Restore(State state)
    {
        Draft = state.Copy();
        nextId = state.NextId;
    }

    public State Snapshot() => Draft.Copy() with { NextId = nextId };

    public Node Add(string className, Point location, Node duplicate = null)
    {
        var properties = duplicate?.Properties.DeepClone() ?? new PropertyCollection();
        var node = new Node(nextId++, duplicate?.SourceIndex ?? 0, className, properties) { Position = location };
        if (duplicate != null)
            foreach (var input in Inputs(node))
                Connect(input, 0, 0, 0);
        if (GlobalUnrealObjectInfo.IsA(className, "MaterialExpressionParameter", MEGame.LE3))
            properties.AddOrReplaceProp(CommonStructs.GuidProp(Guid.NewGuid(), "ExpressionGUID"));
        Draft.Nodes.Add(node);
        return node;
    }

    public void Remove(IEnumerable<Node> nodes)
    {
        var removed = nodes.Where(n => n.Id != 0).Select(n => n.Id).ToHashSet();
        Draft.Nodes.RemoveAll(n => removed.Contains(n.Id));
        foreach (var input in Draft.AllNodes.SelectMany(Inputs))
            if (removed.Contains(input.Source))
                input.Value.GetProp<ObjectProperty>("Expression").Value = 0;
    }

    public static IEnumerable<Input> Inputs(Node node)
    {
        foreach (var input in ExistingInputs(node, node.Properties, ""))
            yield return input;

        foreach (var (name, info) in GlobalUnrealObjectInfo.GetAllProperties(MEGame.LE3, node.ClassName)
                     .DistinctBy(p => p.Key))
        {
            if (info.Type == PropertyType.StructProperty && IsInput(info.Reference) &&
                node.Properties.GetProp<StructProperty>(name) == null)
                yield return new(node, name.Instanced, name, info.Reference, null);
        }
    }

    private static IEnumerable<Input> ExistingInputs(Node node, PropertyCollection properties, string prefix)
    {
        foreach (var prop in properties)
        {
            if (prop is StructProperty s)
            {
                if (IsInput(s.StructType) || s.GetProp<ObjectProperty>("Expression") != null)
                    yield return new(node, prefix + s.Name.Instanced, s.Name, s.StructType, s);
                else
                    foreach (var input in ExistingInputs(node, s.Properties, prefix + s.Name.Instanced + "."))
                        yield return input;
            }
            else if (prop is ArrayProperty<StructProperty> array)
            {
                for (int i = 0; i < array.Count; i++)
                    foreach (var input in ExistingInputs(node, array[i].Properties, $"{prefix}{array.Name.Instanced}[{i}]."))
                        yield return input;
            }
        }
    }

    private static bool IsInput(string type) => type != null &&
        (type == "ExpressionInput" || type.EndsWith("MaterialInput", StringComparison.Ordinal));

    public static void Connect(Input input, int source, int outputIndex, int mask)
    {
        var s = input.Value;
        if (s == null)
        {
            if (source == 0) return;
            var defaults = GlobalUnrealObjectInfo.getDefaultStructValue(MEGame.LE3, input.Type, true, null);
            defaults?.RemoveAll(property => property is NoneProperty);
            s = new StructProperty(input.Type, defaults ?? [], input.Name,
                GlobalUnrealObjectInfo.IsImmutable(input.Type, MEGame.LE3));
            input.Node.Properties.AddOrReplaceProp(s);
        }

        s.Properties.AddOrReplaceProp(new ObjectProperty(source, "Expression"));
        if (source == 0) return;
        SetInt("OutputIndex", outputIndex);
        SetInt("Mask", mask != 0 ? 1 : 0);
        SetInt("MaskR", (mask & 1) != 0 ? 1 : 0);
        SetInt("MaskG", (mask & 2) != 0 ? 1 : 0);
        SetInt("MaskB", (mask & 4) != 0 ? 1 : 0);
        switch (s.GetProp<Property>("UseConstant"))
        {
            case BoolProperty constant: constant.Value = false; break;
            case IntProperty constant: constant.Value = 0; break;
        }
        SetInt("MaskA", (mask & 8) != 0 ? 1 : 0);

        void SetInt(string name, int value)
        {
            var property = s.GetProp<Property>(name);
            if (property is BoolProperty flag) flag.Value = value != 0;
            else if (property is IntProperty existing) existing.Value = value;
            else s.Properties.AddOrReplaceProp(new IntProperty(value, name));
        }
    }

    public static IEnumerable<string> Validate(State state)
    {
        foreach (var error in state.LoadErrors) yield return error;
        var ids = state.Nodes.Select(node => node.Id).ToHashSet();
        foreach (var input in state.AllNodes.SelectMany(Inputs))
            if (input.Source != 0 && !ids.Contains(input.Source))
                yield return $"{input.Node.ClassName}.{input.Label} references missing expression {input.Source}.";
    }

    public static int PackageReference(int uIndex) => uIndex == 0 ? 0 : -NewNodeStart + uIndex;
    private static bool IsPackageReference(int value) => value < -NewNodeStart / 2;
    public int RegisterAsset(AssetReference asset, IMEPackage destination)
    {
        if (asset.Entry?.FileRef == destination) return PackageReference(asset.Entry.UIndex);
        if (!asset.IsExternal) throw new ArgumentException("Choose an asset from this package or a source file.");
        foreach (var pair in Draft.Assets)
            if (pair.Value == asset) return pair.Key;
        int id = nextAssetId++;
        Draft.Assets.Add(id, asset);
        return id;
    }

    public IEntry GetReference(Node node, int value, IMEPackage destination) => Draft.Assets.TryGetValue(value, out var asset)
        ? asset.Find(assetPreviews) : IsPackageReference(value)
        ? destination.GetEntry(value + NewNodeStart)
        : (node.Id == 0 || node.SourceIndex != 0 ? graphSource?.FileRef : destination)?.GetEntry(value);

    public ExportEntry WriteGraph(IMEPackage destination, State state, string newName) => WriteGraph(destination, state, newName, out _);

    /// <param name="nodeIds">The id of the node each expression export was written from, by its UIndex</param>
    public ExportEntry WriteGraph(IMEPackage destination, State state, string newName, out IReadOnlyDictionary<int, int> nodeIds)
    {
        using var assetSources = new PackageCache();
        var errors = Validate(state).ToArray();
        if (errors.Length != 0) throw new InvalidDataException(string.Join(Environment.NewLine, errors));
        if (!GraphAvailable) throw new InvalidOperationException("The source graph is unavailable.");

        var source = HasSource ? destination.GetUExport(originalIndex) : null;
        if (source != null && (source.ClassName != ClassName || source.MemoryFullPath != originalPath))
            throw new InvalidOperationException("The source material changed. Reopen the material editor.");
        bool copy = newName != null || source == null;
        ExportEntry material;
        if (copy)
        {
            string name = newName?.Trim();
            if (string.IsNullOrEmpty(name) || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ||
                !char.IsAsciiLetter(name[0]))
                throw new ArgumentException("Enter a material name starting with a letter and using only letters, numbers and underscores.");
            if (name.Equals(originalName, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The copy must have a different object name.");
            var parent = IsStock ? source.Parent : null;
            string path = parent == null ? name : $"{parent.InstancedFullPath}.{name}";
            bool forcedExport = IsStock && source.IsForcedExport;
            string runtimePath = forcedExport ? path : $"{destination.FileNameNoExtension.StripUnrealLocalization()}.{path}";
            if (Archive.Value.ContainsMaterialPath(runtimePath) || destination.FindEntry(path) != null ||
                destination.FindImport(runtimePath) != null ||
                destination.Exports.Any(e => e.MemoryFullPath.Equals(runtimePath, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"'{runtimePath}' already exists.");

            material = source?.Clone(newParentUIndex: parent?.UIndex ?? 0)
                       ?? destination.CreateExport(name, ClassName, indexed: false);
            if (source != null)
            {
                material.ObjectName = name;
                if (!IsStock) material.SetForcedExportFlag(false);
                destination.AddExport(material);
            }
            material.ObjectFlags |= UnrealFlags.EObjectFlags.Public | UnrealFlags.EObjectFlags.Standalone;
            if (source == null)
                material.WriteBinary(Material.Create());
        }
        else
        {
            // Enforce this at the writer as well as at the UI entry point.
            if (IsStock)
                throw new InvalidOperationException("Stock materials must be saved as a renamed copy.");
            material = source;
        }

        var byNode = new Dictionary<int, ExportEntry>();
        foreach (var node in state.Nodes)
        {
            var original = node.SourceIndex == 0 ? null :
                IsStock ? archivedPackage.GetUExport(node.SourceIndex) : destination.GetUExport(node.SourceIndex);

            ExportEntry entry;
            if (original != null && !IsStock && !copy && node.Id == node.SourceIndex)
                entry = original;
            else if (original != null && !IsStock)
            {
                entry = original.Clone(newParentUIndex: material.UIndex);
                entry.ObjectName = UniqueChildName(material, original.ObjectName);
                destination.AddExport(entry);
            }
            else
            {
                var name = UniqueChildName(material, original?.ObjectName ?? new NameReference(node.ClassName));
                entry = destination.CreateExport(name, node.ClassName, material, indexed: false);
            }
            byNode.Add(node.Id, entry);
        }

        foreach (var node in state.Nodes)
        {
            var props = node.Properties.DeepClone();
            Relink(props, node, node.SourceIndex == 0 ? null : graphSource);
            if (GlobalUnrealObjectInfo.GetPropertyInfo(MEGame.LE3, "Material", node.ClassName)?.Type == PropertyType.ObjectProperty)
                props.AddOrReplaceProp(new ObjectProperty(material.UIndex, "Material"));
            byNode[node.Id].WriteProperties(props);
        }

        var authored = state.Root.Properties.DeepClone();
        authored.RemoveNamedProperty("Expressions");
        authored.RemoveNamedProperty(PositionX);
        authored.RemoveNamedProperty(PositionY);
        Relink(authored, state.Root, graphSource);
        authored.AddOrReplaceProp(new ArrayProperty<ObjectProperty>(
            state.Nodes.Select(node => new ObjectProperty(byNode[node.Id].UIndex)), "Expressions"));
        material.WriteProperties(authored);
        nodeIds = byNode.ToDictionary(pair => pair.Value.UIndex, pair => pair.Key);
        return material;

        NameReference UniqueChildName(ExportEntry owner, NameReference desired)
        {
            while (destination.FindEntry($"{owner.InstancedFullPath}.{desired.Instanced}") != null)
                desired = new NameReference(desired.Name, desired.Number + 1);
            return desired;
        }

        void Relink(PropertyCollection props, Node node, ExportEntry origin)
        {
            // Expression inputs use draft node IDs. Other references use the originating package table.
            var expressionReferences = new HashSet<ObjectProperty>(ReferenceEqualityComparer.Instance);
            foreach (var input in ExistingInputs(node with { Properties = props }, props, ""))
            {
                if (input.Value.GetProp<ObjectProperty>("Expression") is not { Value: not 0 } expression) continue;
                expression.Value = byNode[input.Source].UIndex;
                expressionReferences.Add(expression);
            }
            foreach (var reference in ObjectReferences(props))
                if (reference.Value != 0 && !expressionReferences.Contains(reference))
                    reference.Value = ResolveReference(reference.Value, origin);
        }

        int ResolveReference(int index, ExportEntry origin)
        {
            if (state.Assets.TryGetValue(index, out var asset))
                return AssetPorting.Copy(asset, destination, assetSources).UIndex;
            if (IsPackageReference(index))
                return destination.GetEntry(index + NewNodeStart)?.UIndex
                    ?? throw new InvalidDataException($"Package reference {index + NewNodeStart} is missing.");
            if (origin != null)
            {
                if (index == origin.UIndex) return material.UIndex;
                if (byNode.TryGetValue(index, out var expression)) return expression.UIndex;
            }
            if (!IsStock || origin == null) return destination.GetEntry(index)?.UIndex
                ?? throw new InvalidDataException($"Package reference {index} is missing.");
            var entry = archivedPackage.GetEntry(index)
                ?? throw new InvalidDataException($"Archived reference {index} is missing.");
            string path = entry is ExportEntry export ? export.MemoryFullPath : entry.InstancedFullPath;
            var match = destination.FindEntry(path, entry.ClassName) ?? destination.Exports.FirstOrDefault(e =>
                e.ClassName == entry.ClassName && e.MemoryFullPath.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match.UIndex;
            if (entry is ImportEntry import)
                return destination.GetEntryOrAddImport(path, import.ClassName, import.PackageFile).UIndex;
            throw new InvalidDataException($"The archive reference {path} is missing from the destination.");
        }
    }

    private static IEnumerable<ObjectProperty> ObjectReferences(IEnumerable<Property> properties)
    {
        foreach (var property in properties)
        {
            if (property is ObjectProperty reference)
                yield return reference;
            else if (property is ArrayProperty<ObjectProperty> objects)
                foreach (var item in objects) yield return item;
            else if (property is StructProperty structure)
                foreach (var item in ObjectReferences(structure.Properties)) yield return item;
            else if (property is ArrayProperty<StructProperty> structures)
                foreach (var item in ObjectReferences(structures)) yield return item;
        }
    }

    public void Dispose()
    {
        assetPreviews.Dispose();
        archivedPackage?.Dispose();
    }
}

