using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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
    internal const string CommentClassName = "MaterialExpressionComment";
    private const string CommentPosX = "PosX";
    private const string CommentPosY = "PosY";
    private const string CommentSizeX = "SizeX";
    private const string CommentSizeY = "SizeY";
    internal const double DefaultCommentWidth = 320;
    internal const double DefaultCommentHeight = 200;
    internal const double MinCommentWidth = 150;
    internal const double MinCommentHeight = 60;
    internal const string GraphUnavailableMessage = "Unable to reconstruct material graph, editing disabled";
    private static readonly Lazy<MaterialGraphArchive> LE1Archive = new(() => new(MEGame.LE1));
    private static readonly Lazy<MaterialGraphArchive> LE2Archive = new(() => new(MEGame.LE2));
    private static readonly Lazy<MaterialGraphArchive> LE3Archive = new(() => new(MEGame.LE3));
    private static readonly Lazy<Task> LE1ArchivePreload = new(() => Task.Run(() => LE1Archive.Value.Preload()));
    private static readonly Lazy<Task> LE2ArchivePreload = new(() => Task.Run(() => LE2Archive.Value.Preload()));
    private static readonly Lazy<Task> LE3ArchivePreload = new(() => Task.Run(() => LE3Archive.Value.Preload()));

    internal static MaterialGraphArchive ArchiveFor(MEGame game) => game switch
    {
        MEGame.LE1 => LE1Archive.Value,
        MEGame.LE2 => LE2Archive.Value,
        _ => LE3Archive.Value
    };
    internal static Task PreloadArchiveAsync(MEGame game = MEGame.LE3) => game switch
    {
        MEGame.LE1 => LE1ArchivePreload.Value,
        MEGame.LE2 => LE2ArchivePreload.Value,
        _ => LE3ArchivePreload.Value
    };

    internal sealed record Node(int Id, int SourceIndex, string ClassName, PropertyCollection Properties)
    {
        // (exactly the class, as loading EditorComments requires: a subclass would be an expression)
        public bool IsComment => ClassName == CommentClassName;

        public Node Copy() => this with { Properties = Properties.DeepClone() };

        /// <summary>Whether it has a saved position: a comment's PosX, or, as an expression's, MaterialExpressionEditorX (which Position falls back to)</summary>
        public bool HasPosition => Properties.GetProp<IntProperty>(PositionX) != null || IsComment && Properties.GetProp<IntProperty>(CommentPosX) != null;

        public Point Position
        {
            get => IsComment
                ? new(Properties.GetProp<IntProperty>(CommentPosX)?.Value ?? Properties.GetProp<IntProperty>(PositionX)?.Value ?? 0,
                      Properties.GetProp<IntProperty>(CommentPosY)?.Value ?? Properties.GetProp<IntProperty>(PositionY)?.Value ?? 0)
                : new(Properties.GetProp<IntProperty>(PositionX)?.Value ?? 0,
                      Properties.GetProp<IntProperty>(PositionY)?.Value ?? 0);
            set
            {
                if (IsComment)
                {
                    Properties.AddOrReplaceProp(new IntProperty((int)Math.Round(value.X), CommentPosX));
                    Properties.AddOrReplaceProp(new IntProperty((int)Math.Round(value.Y), CommentPosY));
                    Properties.RemoveNamedProperty(PositionX);
                    Properties.RemoveNamedProperty(PositionY);
                }
                else
                {
                    Properties.AddOrReplaceProp(new IntProperty((int)Math.Round(value.X), PositionX));
                    Properties.AddOrReplaceProp(new IntProperty((int)Math.Round(value.Y), PositionY));
                }
            }
        }

        /// <summary>A comment's frame size (only comments have one)</summary>
        public Size Size
        {
            get => new(
                Properties.GetProp<IntProperty>(CommentSizeX) is { Value: > 0 } sx ? Math.Max(MinCommentWidth, sx.Value) : DefaultCommentWidth,
                Properties.GetProp<IntProperty>(CommentSizeY) is { Value: > 0 } sy ? Math.Max(MinCommentHeight, sy.Value) : DefaultCommentHeight);
            set
            {
                Properties.AddOrReplaceProp(new IntProperty((int)Math.Round(Math.Max(MinCommentWidth, value.Width)), CommentSizeX));
                Properties.AddOrReplaceProp(new IntProperty((int)Math.Round(Math.Max(MinCommentHeight, value.Height)), CommentSizeY));
            }
        }
    }

    internal sealed record Input(Node Node, string Label, NameReference Name, NameReference Type, StructProperty Value,
        PropertyCollection Container = null, ObjectProperty DirectValue = null)
    {
        public bool IsDirectReference => Type == DirectExpressionType;
        public ObjectProperty ExpressionProperty => IsDirectReference ? DirectValue : Value?.GetProp<ObjectProperty>("Expression");
        public int Source => ExpressionProperty?.Value ?? 0;
        public int OutputIndex => IsDirectReference ? 0 : Value?.GetProp<IntProperty>("OutputIndex")?.Value ?? 0;
        /// <summary>Whether the input applies a component mask: <see cref="Mask"/> is then its channels, which may be none</summary>
        public bool IsMasked => !IsDirectReference && ReadFlag("Mask");
        public int Mask => IsMasked ? (ReadFlag("MaskR") ? 1 : 0) |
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
    //the package the source is in, whose entries the draft's references are to
    private readonly IMEPackage homePackage;
    private readonly ExportEntry graphSource;
    private readonly int originalIndex;
    private readonly string originalName;
    private readonly string originalPath;
    //what the source's exports held when it was opened: the draft overwrites them, so it's refused when another tool has changed them since
    private readonly byte[] sourceFingerprint;
    private int nextId = NewNodeStart;
    private int nextAssetId = int.MinValue;
    private readonly PackageCache assetPreviews = new();
    //an instance's base material's, while it's the base's package's and unchanged: what static parameters are compiled from (BaseDocument)
    private MaterialGraphDocument baseDocument;

    public MEGame Game { get; }
    public bool IsStock { get; }
    public bool HasSource => originalIndex != 0;
    internal int SourceIndex => originalIndex;
    public bool GraphAvailable { get; }

    /// <summary>
    /// Whether the graph's nodes have no saved positions, as an archived graph's haven't, nor one written from it (a cross-game port's): the editor
    /// arranges them when it opens it. (Where only some have none, those are placed in a grid)
    /// </summary>
    public bool Unarranged { get; }
    public bool IsInstance => IsInstanceClass(ClassName, Game);
    public bool IsDecal { get; }
    public bool IsMaterialEffect { get; }
    public string ClassName { get; }
    public State Draft { get; private set; }

    /// <summary>
    /// Whether the game draws it on skeletal meshes: by an instance's base material's usage flags, or a material's draft's, saved or not
    /// </summary>
    public bool SupportsSkeletalMeshes => IsInstance
        ? MaterialUsage.SkeletalMeshProblem(graphSource, assetPreviews) is null
        : MaterialUsage.SupportsSkeletalMeshes(flag => (Draft.Root.Properties.GetProp<BoolProperty>(flag)
            ?? MaterialGraphEditableProperties.Defaults(Draft.Root, Game).GetProp<BoolProperty>(flag))?.Value == true);

    public static bool IsSupportedGame(MEGame game) => game.IsLEGame();

    public static bool Supports(ExportEntry entry) => entry is { IsDefaultObject: false } &&
        IsSupportedGame(entry.Game) &&
        entry.FileRef.Platform == MEPackage.GamePlatform.PC &&
        (entry.ClassName is "Material" or "DecalMaterial" || IsInstanceClass(entry.ClassName, entry.Game));

    // An instance it edits: a time-varying one, or a constant one, BioMaterialInstanceConstant included (it only subclasses MaterialInstanceConstant: the
    // game serializes and renders it as one)
    private static bool IsInstanceClass(string className, MEGame game = MEGame.LE3) => className == "MaterialInstanceTimeVarying" ||
        GlobalUnrealObjectInfo.IsA(className, "MaterialInstanceConstant", game);

    /// <param name="newProperties">For a new material: the properties it starts with (what it's used with, say); null for none</param>
    public MaterialGraphDocument(ExportEntry source, string newClass = "Material", PropertyCollection newProperties = null, MEGame game = MEGame.LE3)
    {
        if (source == null)
        {
            Game = game;
            ClassName = newClass;
            IsDecal = newClass == "DecalMaterial";
            IsMaterialEffect = newProperties?.GetProp<BoolProperty>("bUsedWithMaterialEffect")?.Value == true;
            GraphAvailable = true;
            Draft = new(new(0, 0, newClass, newProperties?.DeepClone() ?? []), [], nextId, []);
            return;
        }

        if (!Supports(source)) throw new ArgumentException("Select an LE1, LE2, LE3 or LMP material or material instance.");
        Game = source.Game;
        originalIndex = source.UIndex;
        homePackage = source.FileRef;
        originalName = source.ObjectName.Instanced;
        originalPath = source.MemoryFullPath;
        sourceFingerprint = Fingerprint(source);
        ClassName = source.ClassName;
        IsDecal = MaterialInstanceParameters.IsDecalMaterial(source, assetPreviews);
        IsMaterialEffect = MaterialInstanceParameters.IsMaterialEffectMaterial(source, assetPreviews);

        if (IsInstance)
        {
            graphSource = source;
            Draft = new(new(0, 0, ClassName, source.GetProperties().DeepClone()), [], nextId, [])
            {
                InstanceStatics = MaterialInstanceParameters.ReadStaticOverrides(source)
            };
            return;
        }

        var archive = ArchiveFor(source.Game);
        if (archive.ContainsMaterialPath(originalPath))
            archivedPackage = archive.OpenGraphPackage(source, out graphSource);

        IsStock = graphSource != null;
        if (IsStock && source.GetBinaryData<Material>()?.SM3MaterialResource is { } resource)
            archive.ResolveLocalTextureGroups(graphSource, source, resource);
        graphSource ??= source;

        var props = graphSource.GetProperties().DeepClone();
        if (IsStock)
        {
            var root = new Node(0, 0, ClassName, props);
            var inputs = Inputs(root, source.Game).Select(input => input.Name).ToHashSet();
            foreach (var name in props.Select(p => p.Name).Where(name => !inputs.Contains(name) &&
                         name != "Expressions" && name != "EditorComments").Distinct().ToArray())
                props.RemoveNamedProperty(name);
            var cooked = source.GetProperties().DeepClone();
            foreach (var property in cooked.Where(p => !inputs.Contains(p.Name) && p.Name != "Expressions" && p.Name != "EditorComments"))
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
        bool anyNodeHasPosition = false;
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
                anyNodeHasPosition |= node.HasPosition;
                nodes.Add(node);
            }
        }

        var commentsProperty = props.GetProp<Property>("EditorComments");
        var editorComments = commentsProperty as ArrayProperty<ObjectProperty>;
        if (commentsProperty != null && editorComments == null)
            errors.Add("The material's EditorComments property has an invalid array type.");
        if (editorComments != null)
        {
            var commentIndices = new HashSet<int>();
            foreach (var reference in editorComments)
            {
                if (graphSource.FileRef.GetEntry(reference.Value) is not ExportEntry comment ||
                    comment.idxLink != graphSource.UIndex || comment.ClassName != CommentClassName ||
                    !commentIndices.Add(reference.Value))
                {
                    errors.Add($"EditorComments contains an invalid, duplicate or unowned reference ({reference.Value}).");
                    continue;
                }
                if (!indices.Add(reference.Value))
                    continue;
                var node = new Node(reference.Value, reference.Value, comment.ClassName, comment.GetProperties().DeepClone());
                anyNodeHasPosition |= node.HasPosition;
                nodes.Add(node);
            }
        }

        // Authored positions are kept. A graph with none, the editor arranges after measuring its nodes (Unarranged).
        Unarranged = nodes.Count > 0 && !anyNodeHasPosition;
        if (anyNodeHasPosition && !IsStock)
            for (int i = 0; i < nodes.Count; i++)
                if (!nodes[i].HasPosition)
                    nodes[i].Position = new((i / 9) * 290, (i % 9) * 155);

        var rootNode = new Node(0, 0, ClassName, props);
        if (IsStock)
        {
            GraphAvailable = true;
        }
        else
        {
            bool hasNullExpressions = expressions?.Any(r => r.Value == 0) == true;
            bool hasWiring = ExistingInputs(rootNode, props, "").Any(input => input.Source > 0);
            // Cooking strips non-parameter expressions (nulling inputs that pointed to them) and editor positions,
            // while direct links from inputs to surviving parameter expressions can remain intact.
            bool hasNullInput = nodes.Prepend(rootNode).SelectMany(n => ExistingInputs(n, n.Properties, ""))
                .Any(input => input.ExpressionProperty is { Value: 0 } && !UsesConstant(input.Value));
            bool looksStripped = hasNullExpressions || (nodes.Count > 0 && (!hasWiring || hasNullInput) && !anyNodeHasPosition &&
                nodes.All(n => GlobalUnrealObjectInfo.GetPropertyInfo(source.Game, "ParameterName", n.ClassName) != null));
            GraphAvailable = (expressions != null || editorComments != null || hasWiring) && !looksStripped;
        }
        Draft = new(rootNode, nodes, nextId, errors);
    }

    /// <summary>The source and the expressions it owns: what writing a draft in place replaces</summary>
    private static IEnumerable<ExportEntry> SourceExports(ExportEntry source) =>
        (source.GetProperty<ArrayProperty<ObjectProperty>>("Expressions") ?? Enumerable.Empty<ObjectProperty>())
        .Concat(source.GetProperty<ArrayProperty<ObjectProperty>>("EditorComments") ?? Enumerable.Empty<ObjectProperty>())
        .Select(reference => source.FileRef.GetEntry(reference.Value)).OfType<ExportEntry>()
        .Where(expression => expression.idxLink == source.UIndex).Distinct().Prepend(source);

    //their data: what writing in place replaces (headers are left as they are, but for the expressions it trashes)
    private static byte[] Fingerprint(ExportEntry source)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var export in SourceExports(source))
        {
            hash.AppendData(BitConverter.GetBytes(export.UIndex));
            hash.AppendData(export.DataReadOnly);
        }
        return hash.GetHashAndReset();
    }

    /// <summary>
    /// The document of <paramref name="baseMaterial"/>, this instance's base material in its own package, made once and kept while that's unchanged:
    /// what each build compiles the instance's static parameters from. Called on that package's thread
    /// </summary>
    internal MaterialGraphDocument BaseDocument(ExportEntry baseMaterial)
    {
        if (baseDocument is { } kept && kept.homePackage == baseMaterial.FileRef && kept.originalIndex == baseMaterial.UIndex && kept.IsCurrent(baseMaterial))
            return kept;
        baseDocument?.Dispose();
        baseDocument = null;
        return baseDocument = new MaterialGraphDocument(baseMaterial);
    }

    //whether source, the opened export, is as it was when it was opened: its path, and its and its expressions' data
    private bool IsCurrent(ExportEntry source) => source.ClassName == ClassName && source.MemoryFullPath == originalPath &&
        Fingerprint(source).AsSpan().SequenceEqual(sourceFingerprint);

    /// <summary>Throws if <paramref name="source"/>, the opened export in the package the draft is written to, was changed since it was opened</summary>
    internal void ThrowIfSourceChanged(ExportEntry source)
    {
        if (!Fingerprint(source).AsSpan().SequenceEqual(sourceFingerprint))
            throw new InvalidOperationException($"{originalName} was changed outside the material editor since it was opened. " +
                "Reopen it to edit the current version, or save these edits as a new material.");
    }

    public void Restore(State state)
    {
        Draft = state.Copy();
        nextId = state.NextId;
    }

    public State Snapshot() => Draft.Copy() with { NextId = nextId };

    public Node Add(string className, Point location)
    {
        if (className == CommentClassName)
            return AddComment(new(location, new Size(DefaultCommentWidth, DefaultCommentHeight)));
        var properties = new PropertyCollection();
        var node = new Node(nextId++, 0, className, properties) { Position = location };
        AssignFreshGuid(className, properties);
        Draft.Nodes.Add(node);
        return node;
    }

    public Node AddComment(Rect bounds)
    {
        var properties = new PropertyCollection { new StrProperty("Comment", "Text") };
        var node = new Node(nextId++, 0, CommentClassName, properties) { Position = bounds.TopLeft, Size = bounds.Size };
        Draft.Nodes.Add(node);
        return node;
    }

    /// <summary>
    /// Adds copies of <paramref name="nodes"/>, moved by <paramref name="offset"/>: each a new node, a parameter with a new GUID, written from the export
    /// its original is (its SourceIndex, which only this material's nodes have: another material's, a paste's, have none). Their wires to each other are
    /// to the copies; the rest are cut. The copies, in order
    /// </summary>
    public IReadOnlyList<Node> AddCopies(IEnumerable<Node> nodes, Vector offset)
    {
        var originals = nodes.Where(n => n != null && n.Id != 0).DistinctBy(n => n.Id).ToArray();
        var copies = new List<Node>(originals.Length);
        var copyOf = new Dictionary<int, int>(originals.Length);
        foreach (var original in originals)
        {
            var properties = original.Properties.DeepClone();
            var copy = new Node(nextId++, original.SourceIndex, original.ClassName, properties) { Position = original.Position + offset };
            AssignFreshGuid(original.ClassName, properties);
            copies.Add(copy);
            copyOf[original.Id] = copy.Id;
        }
        foreach (var copy in copies)
            RelinkWires(copy, source => copyOf.GetValueOrDefault(source));
        Draft.Nodes.AddRange(copies);
        return copies;
    }

    /// <summary>
    /// Points each of <paramref name="node"/>'s wires at the node <paramref name="map"/> gives for its source's id, or cuts it where that's 0
    /// </summary>
    internal static void RelinkWires(Node node, Func<int, int> map)
    {
        foreach (var input in ExistingInputs(node, node.Properties, ""))
        {
            if (input.Source == 0) continue;
            int source = map(input.Source);
            if (source == 0) Connect(input, 0, 0, 0);
            else input.ExpressionProperty.Value = source;
        }
    }

    /// <summary>
    /// Puts a new node of class <paramref name="className"/> with <paramref name="properties"/> in <paramref name="node"/>'s place and position, a
    /// parameter with a new GUID, which its wires are moved to: for a class with the same outputs (MaterialGraphNodeConversion)
    /// </summary>
    /// <param name="sourceIndex">The export it's written from in place of a new one's, or 0</param>
    internal Node Replace(Node node, string className, PropertyCollection properties, int sourceIndex)
    {
        int index = Draft.Nodes.IndexOf(node);
        if (index < 0) throw new ArgumentException("The node isn't the draft's.", nameof(node));
        var replacement = new Node(nextId++, sourceIndex, className, properties) { Position = node.Position };
        AssignFreshGuid(className, properties);
        Draft.Nodes[index] = replacement;
        // (only an input that's set has a source)
        foreach (var input in Draft.AllNodes.SelectMany(n => ExistingInputs(n, n.Properties, "")).Where(input => input.Source == node.Id))
            input.ExpressionProperty.Value = replacement.Id;
        return replacement;
    }

    //a new parameter's GUID, which parameters are told apart by: a texture or font parameter has one too, though it isn't a MaterialExpressionParameter
    private void AssignFreshGuid(string className, PropertyCollection properties)
    {
        if (GlobalUnrealObjectInfo.GetPropertyInfo(Game, "ExpressionGUID", className) != null)
            properties.AddOrReplaceProp(CommonStructs.GuidProp(Guid.NewGuid(), "ExpressionGUID"));
    }

    public void Remove(IEnumerable<Node> nodes)
    {
        var removed = nodes.Where(n => n.Id != 0).Select(n => n.Id).ToHashSet();
        Draft.Nodes.RemoveAll(n => removed.Contains(n.Id));
        foreach (var input in Draft.AllNodes.SelectMany(n => ExistingInputs(n, n.Properties, "")))
            if (removed.Contains(input.Source))
                input.ExpressionProperty.Value = 0;
    }

    public static IEnumerable<Input> Inputs(Node node) => Inputs(node, MEGame.LE3);

    public static IEnumerable<Input> Inputs(Node node, MEGame game)
    {
        foreach (var input in ExistingInputs(node, node.Properties, ""))
            yield return input;

        foreach (var (name, info) in GlobalUnrealObjectInfo.GetAllProperties(game, node.ClassName)
                     .DistinctBy(p => p.Key))
        {
            if (info.Type == PropertyType.StructProperty && IsInput(info.Reference) &&
                node.Properties.GetProp<StructProperty>(name) == null)
                yield return new(node, name.Instanced, name, info.Reference, null);
            else if (info.Type == PropertyType.ObjectProperty && IsDirectExpressionInput(node.ClassName, name) &&
                node.Properties.GetProp<Property>(name) is not ObjectProperty)
                yield return new(node, name.Instanced, name, DirectExpressionType, null);
        }
    }

    internal const string DirectExpressionType = "MaterialExpression";

    internal static bool IsDirectExpressionInput(string className, NameReference propertyName) =>
        className == "BioMaterialExpressionEffectMatBaseProperty" && propertyName == "Input";

    /// <summary>A Custom expression input's pin label: its name, or its 1-based slot when unnamed</summary>
    internal static string CustomInputLabel(string inputName, int slot) => !string.IsNullOrEmpty(inputName) ? inputName : $"Input {slot + 1}";

    internal static IEnumerable<Input> ExistingInputs(Node node, PropertyCollection properties, string prefix)
    {
        foreach (var prop in properties)
        {
            if (prop is ObjectProperty direct && prefix.Length == 0 && IsDirectExpressionInput(node.ClassName, direct.Name))
            {
                yield return new(node, direct.Name.Instanced, direct.Name, DirectExpressionType, null, DirectValue: direct);
            }
            else if (prop is StructProperty s && !(prefix.Length == 0 && IsDirectExpressionInput(node.ClassName, s.Name)))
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
                {
                    if (array[i].StructType == "CustomInput")
                    {
                        //(an unwired element may have no Input struct: its Value is null until Connect adds one to the element)
                        string label = CustomInputLabel(array[i].GetProp<StrProperty>("InputName")?.Value, i);
                        yield return new(node, label, "Input", "ExpressionInput", array[i].GetProp<StructProperty>("Input"), array[i].Properties);
                    }
                    else
                    {
                        foreach (var input in ExistingInputs(node, array[i].Properties, $"{prefix}{array.Name.Instanced}[{i}]."))
                            yield return input;
                    }
                }
            }
        }
    }

    private static bool IsInput(string type) => type != null &&
        (type == "ExpressionInput" || type.EndsWith("MaterialInput", StringComparison.Ordinal));

    public static void Connect(Input input, int source, int outputIndex, int mask, MEGame game = MEGame.LE3)
    {
        if (input.IsDirectReference)
        {
            // Direct expression references (BioMaterialExpressionEffectMatBaseProperty.Input) store UMaterialExpression*
            // with no OutputIndex or component mask; always write/clear the ObjectProperty directly.
            var container = input.Container ?? input.Node.Properties;
            if (input.DirectValue != null)
            {
                input.DirectValue.Value = source;
                return;
            }
            if (source == 0)
            {
                container.RemoveNamedProperty(input.Name);
                return;
            }
            container.AddOrReplaceProp(new ObjectProperty(source, input.Name));
            return;
        }

        var s = input.Value;
        if (s == null)
        {
            if (source == 0) return;
            var defaults = GlobalUnrealObjectInfo.getDefaultStructValue(game, input.Type, true, null);
            defaults?.RemoveAll(property => property is NoneProperty);
            s = new StructProperty(input.Type, defaults ?? [], input.Name,
                GlobalUnrealObjectInfo.IsImmutable(input.Type, game));
            (input.Container ?? input.Node.Properties).AddOrReplaceProp(s);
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

    public static IEnumerable<string> Validate(State state) => Validate(state, MEGame.LE3);

    public static IEnumerable<string> Validate(State state, MEGame game)
    {
        foreach (var error in state.LoadErrors) yield return error;
        var ids = state.Nodes.Select(node => node.Id).ToHashSet();
        foreach (var input in state.AllNodes.SelectMany(node => Inputs(node, game)))
            if (input.Source != 0 && !ids.Contains(input.Source))
                yield return $"{input.Node.ClassName}.{input.Label} references missing expression {input.Source}.";
    }

    public static int PackageReference(int uIndex) => uIndex == 0 ? 0 : -NewNodeStart + uIndex;
    internal static bool IsPackageReference(int value) => value < -NewNodeStart / 2;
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

    /// <summary>
    /// What <paramref name="value"/>, one of <paramref name="node"/>'s references (not a chosen asset: <see cref="State.Assets"/>), is to in
    /// <paramref name="home"/>, the package the draft is written to: its entry there, or for a stock graph's reference into the archive, the entry
    /// writing uses in its place (<see cref="EntryAtPath"/>), or the archive's own where home hasn't got one (an import writing adds). Null if it's missing
    /// </summary>
    internal IEntry HomeEntry(Node node, int value, IMEPackage home)
    {
        var entry = GetReference(node, value, home);
        return entry != null && IsStock && entry.FileRef == archivedPackage ? EntryAtPath(home, MemoryPathOf(entry), entry.ClassName) ?? entry : entry;
    }

    /// <summary>
    /// What <paramref name="value"/>, one of <paramref name="node"/>'s references, is to in the draft's own game: its entry in the package it was opened
    /// from, or for a stock graph's reference that package hasn't got, the archive's. Null if it's missing
    /// </summary>
    internal IEntry SourceEntry(Node node, int value) => HomeEntry(node, value, homePackage);

    /// <summary>The path the game has <paramref name="entry"/> at in memory</summary>
    internal static string MemoryPathOf(IEntry entry) => entry is ExportEntry export ? export.MemoryFullPath : entry.InstancedFullPath;

    /// <summary><paramref name="package"/>'s entry of class <paramref name="className"/> at <paramref name="memoryPath"/>, the path the game has it at, or null</summary>
    internal static IEntry EntryAtPath(IMEPackage package, string memoryPath, string className)
    {
        // (one at the path in the package that isn't a forced export is at another in memory)
        if (package.FindEntry(memoryPath, className) is { } entry && MemoryPathOf(entry).Equals(memoryPath, StringComparison.OrdinalIgnoreCase)) return entry;
        // (an export that isn't a forced export is at its path in the package under the package's name, without its localization: ExportEntry.MemoryFullPath)
        string name = package.FileNameNoExtension?.StripUnrealLocalization();
        return name != null && memoryPath.Length > name.Length + 1 && memoryPath[name.Length] == '.' &&
            memoryPath.StartsWith(name, StringComparison.OrdinalIgnoreCase) &&
            package.FindExport(memoryPath[(name.Length + 1)..], className) is { IsForcedExport: false } export ? export : null;
    }

    public ExportEntry WriteGraph(IMEPackage destination, State state, string newName) => WriteGraph(destination, state, newName, out _);

    /// <summary>
    /// Writes the draft to <paramref name="destination"/>, the package it was opened from: in place of its source, or as a new material named
    /// <paramref name="newName"/> (a name, or a package path ending in one: <see cref="NewExportPath"/>)
    /// </summary>
    /// <param name="nodeIds">The id of the node each expression export was written from, by its UIndex</param>
    public ExportEntry WriteGraph(IMEPackage destination, State state, string newName, out IReadOnlyDictionary<int, int> nodeIds)
    {
        ThrowIfUnwritable(state);
        var source = Source(destination);
        bool copy = newName != null || source == null;
        ExportEntry material;
        //the expressions an edit in place replaces, which it trashes once they're no longer the material's
        ExportEntry[] replaced = [];
        if (copy)
        {
            var target = CopyTarget(destination, source, newName, out bool ownForcedExport);
            var parent = target.CreateParent(destination);
            if (source != null)
            {
                var clone = source.Clone(newParentUIndex: parent?.UIndex ?? 0);
                clone.ObjectName = target.ObjectName;
                clone.SetForcedExportFlag(ownForcedExport);
                material = TrashRecycling.Add(clone);
            }
            else material = TrashRecycling.Create(destination, target.ObjectName, ClassName, parent);
            material.ObjectFlags |= UnrealFlags.EObjectFlags.Public | UnrealFlags.EObjectFlags.Standalone;
            if (source == null)
                material.WriteBinary(Material.Create());
        }
        else
        {
            // Enforce this at the writer as well as at the UI entry point.
            if (IsStock)
                throw new InvalidOperationException("Stock materials must be saved as a renamed copy.");
            ThrowIfSourceChanged(source);
            material = source;
            replaced = SourceExports(source).Skip(1).ToArray();
        }

        using var assetSources = new PackageCache();
        var byNode = WriteExpressions(destination, destination, state, material, inPlace: !copy, recycleTrash: true, entry => entry.UIndex,
            (import, path) => destination.GetEntryOrAddImport(path, import.ClassName, import.PackageFile).UIndex,
            asset => AssetPorting.Copy(asset, destination, assetSources).UIndex);
        var kept = byNode.Values.ToHashSet();
        var removed = replaced.Where(expression => !kept.Contains(expression)).ToArray();
        if (removed.Length != 0) EntryPruner.TrashEntriesAndDescendants(removed);
        nodeIds = byNode.ToDictionary(pair => pair.Value.UIndex, pair => pair.Key);
        return material;
    }

    /// <summary>
    /// Where a new material named <paramref name="newName"/> would be in <paramref name="destination"/>, the package the draft was opened from
    /// (<see cref="WriteGraph(IMEPackage, State, string, out IReadOnlyDictionary{int, int})"/>): its path, and whether it's a forced export itself.
    /// Throws if it can't be made there
    /// </summary>
    internal (string Path, bool OwnForcedExport) CopyPath(IMEPackage destination, string newName)
    {
        var target = CopyTarget(destination, Source(destination), newName, out bool ownForcedExport);
        return (target.Path, ownForcedExport);
    }

    /// <summary>
    /// Writes the draft, as it would be written to the package it was opened from, into <paramref name="mirror"/>, a mirror of that package, as a new
    /// material named <paramref name="name"/> in <paramref name="parent"/> (one of its entries, or null for the top level): what it references there is
    /// brought in (<see cref="MirrorPackage.Bring(IEntry)"/>). The package itself isn't changed. Called on the thread that owns the package the draft was
    /// opened from: the mirror's level, or a file it imports from (<see cref="MirrorPackage.Loaded"/>)
    /// </summary>
    /// <param name="ownForcedExport">Whether the material is a forced export itself, as it is or will be in the package</param>
    /// <param name="nodeIds">The id of the node each expression export was written from, by its UIndex</param>
    public ExportEntry WriteGraphInto(MirrorPackage mirror, State state, IEntry parent, NameReference name, bool ownForcedExport,
        out IReadOnlyDictionary<int, int> nodeIds)
    {
        ThrowIfUnwritable(state);
        // A new material's package references are to the package it's made for, which the mirror is of.
        var home = HasSource ? homePackage : mirror.Level;
        var source = Source(home);
        var target = mirror.Package;
        var material = target.CreateExport(name, ClassName, parent, indexed: false);
        material.ObjectFlags |= UnrealFlags.EObjectFlags.Public | UnrealFlags.EObjectFlags.Standalone;
        material.SetForcedExportFlag(ownForcedExport);
        var byNode = WriteExpressions(home, target, state, material, inPlace: false, recycleTrash: false, entry => mirror.Bring(entry).UIndex,
            (import, _) => AssetPorting.ImportOf(import, target).UIndex, asset => mirror.Bring(asset).UIndex);
        // The source's compiled resource is what the compiler starts from, as a copy in its own package would be. Its references to the source's
        // expressions are to those written from them (or none, for one the draft hasn't got); the rest are brought in.
        var bySource = state.Nodes.Where(node => node.SourceIndex != 0 && !IsStock).GroupBy(node => node.SourceIndex)
            .ToDictionary(group => group.Key, group => byNode[(group.FirstOrDefault(node => node.Id == node.SourceIndex) ?? group.First()).Id].UIndex);
        if (source?.GetBinaryData<Material>() is { } binary)
        {
            binary.ForEachUIndex(target.Game, new AssetPorting.Renumber(index =>
                index == 0 ? 0 : index == source.UIndex ? material.UIndex :
                home.GetEntry(index) is { } entry && entry.idxLink == source.UIndex ? bySource.GetValueOrDefault(index) :
                mirror.Bring(home.GetEntry(index))?.UIndex ?? 0));
            material.WriteBinary(binary);
        }
        else material.WriteBinary(Material.Create());
        nodeIds = byNode.ToDictionary(pair => pair.Value.UIndex, pair => pair.Key);
        return material;
    }

    /// <summary>
    /// Writes the draft, of a material of its own game, over <paramref name="ported"/>, that material's copy in a package of another game (a cross-game
    /// port's), in place of what porting gave it: its properties and expressions. Its binary is left as it is, to be recompiled. What the draft references
    /// other than its own expressions, each an entry of its game (in the source's package, the archive a stock graph is from, or a chosen asset's file),
    /// is written as <paramref name="place"/> gives it: its counterpart in ported's package. Properties ported's game hasn't got are dropped, as porting
    /// drops them; an expression class it hasn't got is refused. Throws before changing anything for a draft that can't be written, but a reference
    /// <paramref name="place"/> can't give leaves the write partly done: it's called inside an edit that's undone on failure
    /// </summary>
    public ExportEntry WriteGraphOver(ExportEntry ported, State state, Func<IEntry, IEntry> place) =>
        WriteGraphOver(ported, state, place, out _);

    /// <inheritdoc cref="WriteGraphOver(ExportEntry, State, Func{IEntry, IEntry})"/>
    /// <param name="replacedExpressions">The port's original expression and comment exports, which may have been recycled for the new graph.</param>
    public ExportEntry WriteGraphOver(ExportEntry ported, State state, Func<IEntry, IEntry> place, out ExportEntry[] replacedExpressions)
    {
        if (!HasSource || IsInstance) throw new InvalidOperationException("Only an opened material's graph is written over its port.");
        if (ported.ClassName != ClassName) throw new ArgumentException($"{ported.InstancedFullPath} is a {ported.ClassName}, not a {ClassName}.", nameof(ported));
        ThrowIfUnwritable(state);
        var target = ported.FileRef;
        var missing = state.Nodes.Select(node => node.ClassName).Distinct()
            .Where(className => GlobalUnrealObjectInfo.GetClassOrStructInfo(target.Game, className) == null).ToArray();
        if (missing.Length != 0)
            throw new InvalidDataException($"{originalName} uses {string.Join(", ", missing)}, which {target.Game} hasn't got.");

        int Place(IEntry entry)
        {
            var counterpart = place(entry) ?? throw new InvalidDataException(
                $"{MemoryPathOf(entry)}, which {originalName} uses, has no counterpart in {Path.GetFileName(target.FilePath)}.");
            if (counterpart.FileRef != target) throw new InvalidOperationException($"{MemoryPathOf(entry)} was placed outside {Path.GetFileName(target.FilePath)}.");
            return counterpart.UIndex;
        }

        // (trashed first, so the expressions written are named as their sources are, and are made from them)
        replacedExpressions = SourceExports(ported).Skip(1).ToArray();
        if (replacedExpressions.Length != 0)
        {
            EntryPruner.TrashEntriesAndDescendants(replacedExpressions);
        }
        WriteExpressions(homePackage, target, state, ported, inPlace: false, recycleTrash: true, Place, (import, _) => Place(import),
            asset => Place(asset.Find(assetPreviews) ?? throw new InvalidDataException("A chosen asset of the draft is missing.")));
        return ported;
    }

    /// <summary>
    /// <paramref name="props"/>, of an object of class <paramref name="className"/> written to <paramref name="target"/>, without what that game's class
    /// hasn't got, as porting drops it (<see cref="EntryPruner.RemoveIncompatibleProperties"/>): as they are for the draft's own game. Their references
    /// are already target's, which the pruner reads them in. (It compares a struct's immutability in the two games it's given; a graph's structs are
    /// alike in each LE game)
    /// </summary>
    private PropertyCollection ForGame(PropertyCollection props, string className, IMEPackage target)
    {
        if (target.Game == Game) return props;
        bool removed = false;
        return EntryPruner.RemoveIncompatibleProperties(target, props, className, target.Game, ref removed);
    }

    private void ThrowIfUnwritable(State state)
    {
        if (!GraphAvailable) throw new InvalidOperationException(GraphUnavailableMessage);
        var errors = Validate(state, Game).ToArray();
        if (errors.Length != 0) throw new InvalidDataException(string.Join(Environment.NewLine, errors));
    }

    //the opened material, in home, the package it was opened from; null for a new one
    private ExportEntry Source(IMEPackage home)
    {
        var source = HasSource ? home.GetUExport(originalIndex) : null;
        if (source != null && (source.ClassName != ClassName || source.MemoryFullPath != originalPath))
            throw new InvalidOperationException("The source material changed. Reopen the material editor.");
        return source;
    }

    //where a new material named newName goes in destination (NewExportPath.ForCopy), which must be free there and of the game's stock materials
    private static NewExportPath CopyTarget(IMEPackage destination, ExportEntry source, string newName, out bool ownForcedExport)
    {
        var target = NewExportPath.ForCopy(destination, newName, source, out ownForcedExport, out string memoryPath);
        // Where the game finds a stock material, it loads that one.
        if (ArchiveFor(destination.Game).ContainsMaterialPath(memoryPath)) throw new ArgumentException($"'{memoryPath}' already exists.");
        return target;
    }

    /// <summary>
    /// Writes the draft's expressions and properties to <paramref name="material"/>, in <paramref name="target"/>, as that package's game has them
    /// (<see cref="ForGame"/>). References into
    /// <paramref name="home"/>, the package the draft was opened from, are written as <paramref name="place"/> gives them, and imports of the archived
    /// graph that home hasn't got as <paramref name="addImport"/> adds them
    /// </summary>
    /// <param name="inPlace">Whether the material is its source, whose expressions are written in place</param>
    /// <param name="recycleTrash">Whether the expressions made are made from target's trash, where it has some (<see cref="TrashRecycling"/>)</param>
    private Dictionary<int, ExportEntry> WriteExpressions(IMEPackage home, IMEPackage target, State state, ExportEntry material, bool inPlace,
        bool recycleTrash, Func<IEntry, int> place, Func<ImportEntry, string, int> addImport, Func<AssetReference, int> copyAsset)
    {
        var byNode = new Dictionary<int, ExportEntry>();
        foreach (var node in state.Nodes)
        {
            var original = node.SourceIndex == 0 ? null :
                IsStock ? archivedPackage.GetUExport(node.SourceIndex) : home.GetUExport(node.SourceIndex);

            ExportEntry entry;
            if (original != null && inPlace && node.Id == node.SourceIndex)
                entry = original;
            else if (original != null && !IsStock && target == home && original.ClassName == node.ClassName)
            {
                var clone = original.Clone(newParentUIndex: material.UIndex);
                clone.ObjectName = UniqueChildName(material, original.ObjectName);
                if (recycleTrash) entry = TrashRecycling.Add(clone);
                else target.AddExport(entry = clone);
            }
            else
            {
                var name = UniqueChildName(material, original != null && original.ClassName == node.ClassName ? original.ObjectName : new NameReference(node.ClassName));
                entry = recycleTrash ? TrashRecycling.Create(target, name, node.ClassName, material)
                    : target.CreateExport(name, node.ClassName, material, indexed: false);
            }
            byNode.Add(node.Id, entry);
        }

        foreach (var node in state.Nodes)
        {
            var props = node.Properties.DeepClone();
            Relink(props, node, node.SourceIndex == 0 ? null : graphSource);
            if (GlobalUnrealObjectInfo.GetPropertyInfo(target.Game, "Material", node.ClassName)?.Type == PropertyType.ObjectProperty)
                props.AddOrReplaceProp(new ObjectProperty(material.UIndex, "Material"));
            byNode[node.Id].WriteProperties(ForGame(props, node.ClassName, target));
        }

        var authored = state.Root.Properties.DeepClone();
        authored.RemoveNamedProperty("Expressions");
        authored.RemoveNamedProperty("EditorComments");
        authored.RemoveNamedProperty(PositionX);
        authored.RemoveNamedProperty(PositionY);
        Relink(authored, state.Root, graphSource);
        var commentNodes = state.Nodes.Where(node => node.IsComment).ToList();
        authored.AddOrReplaceProp(new ArrayProperty<ObjectProperty>(
            state.Nodes.Where(node => !node.IsComment).Select(node => new ObjectProperty(byNode[node.Id].UIndex)), "Expressions"));
        if (commentNodes.Count > 0)
            authored.AddOrReplaceProp(new ArrayProperty<ObjectProperty>(
                commentNodes.Select(node => new ObjectProperty(byNode[node.Id].UIndex)), "EditorComments"));
        DeriveFlags(authored);
        material.WriteProperties(ForGame(authored, ClassName, target));
        return byNode;

        NameReference UniqueChildName(ExportEntry owner, NameReference desired)
        {
            while (target.FindEntry($"{owner.InstancedFullPath}.{desired.Instanced}") != null)
                desired = new NameReference(desired.Name, desired.Number + 1);
            return desired;
        }

        void Relink(PropertyCollection props, Node node, ExportEntry origin)
        {
            // Expression inputs use draft node IDs. Other references use the originating package table.
            var expressionReferences = new HashSet<ObjectProperty>(ReferenceEqualityComparer.Instance);
            foreach (var input in ExistingInputs(node with { Properties = props }, props, ""))
            {
                if (input.ExpressionProperty is not { Value: not 0 } expression) continue;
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
                return copyAsset(asset);
            if (IsPackageReference(index))
                return place(home.GetEntry(index + NewNodeStart)
                    ?? throw new InvalidDataException($"Package reference {index + NewNodeStart} is missing."));
            if (origin != null)
            {
                if (index == origin.UIndex) return material.UIndex;
                if (byNode.TryGetValue(index, out var expression)) return expression.UIndex;
            }
            if (!IsStock || origin == null) return place(home.GetEntry(index)
                ?? throw new InvalidDataException($"Package reference {index} is missing."));
            var entry = archivedPackage.GetEntry(index)
                ?? throw new InvalidDataException($"Archived reference {index} is missing.");
            string path = MemoryPathOf(entry);
            if (EntryAtPath(home, path, entry.ClassName) is { } match) return place(match);
            if (entry is ImportEntry import) return addImport(import, path);
            throw new InvalidDataException($"The archive reference {path} is missing from the destination.");
        }
    }

    /// <summary>
    /// Sets the flags UE3's editor derives from a material's other properties whenever it's edited (UMaterial::PostEditChangeProperty), which the game,
    /// and the compiler, read as they're stored: bUsesDistortion, for a translucent blend mode with a connected or nonzero Distortion; bIsMasked, for a
    /// masked or soft masked blend mode with a connected opacity mask, or a constant one below 0.999. Each is written only when set, its class default
    /// being false
    /// </summary>
    internal static void DeriveFlags(PropertyCollection material)
    {
        var blendMode = Enum.TryParse(material.GetProp<EnumProperty>("BlendMode")?.Value.Name, out EBlendMode mode) ? mode : EBlendMode.BLEND_Opaque;
        bool translucent = MaterialShaderCompiler.IsTranslucentBlend(blendMode);
        var distortion = material.GetProp<StructProperty>("Distortion");
        // Not FVector2D::IsNearlyZero, which is each component below KINDA_SMALL_NUMBER
        bool distorts = Connected(distortion) || UsesConstant(distortion) &&
            (Math.Abs(distortion.GetProp<FloatProperty>("ConstantX")?.Value ?? 0) >= 1e-4f || Math.Abs(distortion.GetProp<FloatProperty>("ConstantY")?.Value ?? 0) >= 1e-4f);
        var opacityMask = material.GetProp<StructProperty>("OpacityMask");
        bool masks = Connected(opacityMask) || UsesConstant(opacityMask) && (opacityMask.GetProp<FloatProperty>("Constant")?.Value ?? 0) < 0.999f;
        Set("bUsesDistortion", translucent && distorts);
        Set("bIsMasked", blendMode is EBlendMode.BLEND_Masked or EBlendMode.BLEND_SoftMasked && masks);

        static bool Connected(StructProperty input) => input?.GetProp<ObjectProperty>("Expression") is { Value: not 0 };

        void Set(string flag, bool value)
        {
            if (value) material.AddOrReplaceProp(new BoolProperty(true, flag));
            else material.RemoveNamedProperty(flag);
        }
    }

    // (an integer flag, as the compiler reads it, too)
    private static bool UsesConstant(StructProperty input) =>
        input?.GetProp<Property>("UseConstant") is BoolProperty { Value: true } or IntProperty { Value: not 0 };

    internal static IEnumerable<ObjectProperty> ObjectReferences(IEnumerable<Property> properties)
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
        baseDocument?.Dispose();
        assetPreviews.Dispose();
        archivedPackage?.Dispose();
    }
}

