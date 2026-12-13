using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows.Input;
using System.Windows.Media;
using LegendaryExplorer.SharedUI;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// Typed controls over draft properties: a node's, or a field of one of its struct properties (<see cref="Struct"/>). Reading defaults never writes them
/// into the graph.
/// </summary>
internal abstract class MaterialGraphPropertyEditor(MaterialGraphNode owner, Property template) : INotifyPropertyChanged
{
    public MaterialGraphNode Owner { get; } = owner;
    /// <summary>The node's CLR property its controls bind to, which edits through it; null to bind to its own Value</summary>
    public string PropertyName { get; init; }
    public string Name => template.Name.Instanced;
    public string Label => Owner.PropertyLabel(Name);

    /// <summary>The node's struct property whose field it edits, or null for one of the node's own properties</summary>
    internal NameReference? Struct { get; private init; }

    protected virtual Property Current => Struct is { } structName
        ? StructValue(structName).Properties.GetProp<Property>(template.Name, template.StaticArrayIndex) ?? template
        : Owner.Node.Properties.GetProp<Property>(template.Name, template.StaticArrayIndex) ?? template;

    protected void Commit(Property property) => Edit(() =>
    {
        if (Struct is { } structName)
        {
            var updated = (StructProperty)StructValue(structName).DeepClone();
            updated.Properties.RemoveAll(p => p is NoneProperty);
            updated.Properties.AddOrReplaceProp(property);
            property = updated;
        }
        Owner.Node.Properties.AddOrReplaceProp(property);
    });

    /// <summary>Edits the node, recompiling the material only if what it edits is something its shaders are compiled from</summary>
    protected void Edit(Action mutation) =>
        Owner.Edit(mutation, MaterialGraphEditableProperties.AffectsShaders(Owner.Node, Struct ?? template.Name), Label);

    //the node's, or its class's default
    private StructProperty StructValue(NameReference structName) =>
        Owner.Node.Properties.GetProp<StructProperty>(structName) ?? (StructProperty)Template(Owner, structName.Instanced);

    public event PropertyChangedEventHandler PropertyChanged;
    internal void Refresh() => PropertyChanged?.Invoke(this, new(null));

    private static MEGame GameOf(MaterialGraphNode owner) => owner.Context.Package?.Game ?? MEGame.LE3;

    internal static Property Template(MaterialGraphNode owner, string name)
    {
        var game = GameOf(owner);
        var info = GlobalUnrealObjectInfo.GetPropertyInfo(game, name, owner.Node.ClassName);
        // (the object a class defaults a reference to is DefaultReference's)
        if (info.Type == PropertyType.ObjectProperty) return new ObjectProperty(0, name);
        var property = MaterialGraphEditableProperties.Defaults(owner.Node, game).GetProp<Property>(name) ??
            GlobalUnrealObjectInfo.GetDefaultProperty(game, name, info, null, null);
        // An enum the defaults don't set is zero, its first value: not None, which it doesn't have
        if (property is EnumProperty { Value.Name: "None" } unset && GlobalUnrealObjectInfo.GetEnumValues(game, unset.EnumType) is [var first, ..])
        {
            //(not the cached defaults')
            unset = (EnumProperty)unset.DeepClone();
            unset.Value = first;
            return unset;
        }
        return property;
    }

    /// <summary>
    /// The node's own editors, which it shows inline, for each of its editable properties that has one the canvas can show: not a reference to an object
    /// other than a texture, or a struct's field, which only the details pane has
    /// </summary>
    internal static IEnumerable<MaterialGraphPropertyEditor> Create(MaterialGraphNode owner)
    {
        var game = GameOf(owner);
        return MaterialGraphEditableProperties.For(owner.Node, game).Where(editable => ShownInline(editable, game)).SelectMany(editable => For(owner, editable));
    }

    // (decided before making them: For makes a struct's, other than a color's, for its fields; Desc has its own bubble above the node)
    private static bool ShownInline(MaterialGraphEditableProperties.Editable editable, MEGame game) => editable.Name != "Desc" && editable.Info.Type switch
    {
        PropertyType.StructProperty => editable.Info.Reference == "LinearColor",
        PropertyType.ObjectProperty => editable.Info.Reference is { } declared && GlobalUnrealObjectInfo.IsA(declared, "Texture", game),
        _ => true
    };

    /// <summary>
    /// The editors for one of a node's editable properties: one for a value, a color or a reference; one for each editable field of another struct that
    /// has one; none for an array
    /// </summary>
    internal static IEnumerable<MaterialGraphPropertyEditor> For(MaterialGraphNode owner, MaterialGraphEditableProperties.Editable editable)
    {
        var game = GameOf(owner);
        var template = Template(owner, editable.Name.Instanced);
        if (template is StructProperty { StructType: not "LinearColor" } structure)
        {
            foreach (var field in MaterialGraphEditableProperties.Fields(structure.StructType, game))
                if (structure.Properties.GetProp<Property>(field.Name) is { } fieldTemplate &&
                    For(owner, fieldTemplate, field.Info, structure.StructType, editable.Name) is { } fieldEditor)
                    yield return fieldEditor;
        }
        else if (For(owner, template, editable.Info, owner.Node.ClassName, null) is { } editor) yield return editor;
    }

    /// <param name="container">The class or struct declaring it</param>
    private static MaterialGraphPropertyEditor For(MaterialGraphNode owner, Property template, PropertyInfo info, string container, NameReference? structName) =>
        template switch
        {
            FloatProperty => new MaterialFloatEditor(owner, template) { Struct = structName },
            BoolProperty => new MaterialBoolEditor(owner, template) { Struct = structName },
            IntProperty or ByteProperty => new MaterialIntegerEditor(owner, template) { Struct = structName },
            EnumProperty => new MaterialEnumEditor(owner, template) { Struct = structName },
            NameProperty or StrProperty => new MaterialTextEditor(owner, template) { Struct = structName },
            StructProperty { StructType: "LinearColor" } => new MaterialColorEditor(owner, template) { Struct = structName },
            // (the texture editor registers what it picks as a node property: not a struct field)
            ObjectProperty when !structName.HasValue && info.Reference is { } declared => GlobalUnrealObjectInfo.IsA(declared, "Texture", GameOf(owner))
                ? new MaterialTextureEditor(owner, template, MaterialReferenceRequirement.For(container, template.Name.Name, declared, GameOf(owner)))
                : new MaterialObjectEditor(owner, template, MaterialReferenceRequirement.For(container, template.Name.Name, declared, GameOf(owner))),
            _ => null
        };

    /// <summary>The node's serialized properties it edits</summary>
    internal virtual IEnumerable<string> PropertyNames => Struct is { } structName ? [structName.Instanced] : [Name];
    /// <summary>The serialized names of what it edits (a struct's field as Struct.Field), to tell the user</summary>
    public string SerializedNames => Struct is { } structName ? $"{structName.Instanced}.{Name}" : string.Join(", ", PropertyNames);

    /// <summary>Whether what it edits has a value other than its class's default (a reference, another object, None included)</summary>
    public virtual bool IsModified => Struct.HasValue ? !SameValue(Current, template) : PropertyNames.Any(name =>
        Owner.Node.Properties.GetProp<Property>(NameReference.FromInstancedString(name)) is { } set &&
        (set is ObjectProperty ? IsMissing || !Same(ReferencePathOf, ClassDefault?.Path) : !SameValue(set, Template(Owner, name))));

    /// <summary>
    /// The path of the object it references, or null for None: the node's own, or while it doesn't set one, its class's default, which the game loads
    /// it with and the material is compiled from
    /// </summary>
    protected string ReferencePathOf => SetsReference ? OwnReferencePath : ClassDefault?.Path;

    private string OwnReferencePath => References ? Owner.Context.ResolveReference(Owner.Node, ((ObjectProperty)Current).Value)?.InstancedFullPath : null;

    /// <summary>The object the node's class defaults the reference to, which it has while it doesn't set its own; null for None</summary>
    protected (string Path, string ClassName)? ClassDefault => MaterialGraphEditableProperties.DefaultReference(Owner.Node, template.Name, GameOf(Owner));

    /// <summary>Whether the node sets the reference itself, to an object or to None</summary>
    protected bool SetsReference => Owner.Node.Properties.GetProp<ObjectProperty>(template.Name) != null;

    /// <summary>Whether the node references an object of its own, which it may no longer find (<see cref="IsMissing"/>)</summary>
    protected bool References => Owner.Node.Properties.GetProp<ObjectProperty>(template.Name) is { Value: not 0 };

    /// <summary>Whether the object the node references is no longer in its package or the files it uses: it can only be cleared or replaced</summary>
    protected bool IsMissing => References && OwnReferencePath == null;

    /// <summary>Whether it has its class's default object, not setting its own</summary>
    protected bool IsClassDefault => !SetsReference && ClassDefault != null;

    protected const string MissingNote = "The object it references is no longer in this package or the files it uses: choose another, or clear it.";

    protected static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gives what it edits its class's default value, as one edit: a node's properties are no longer serialized; a struct's field is set to the struct's
    /// default
    /// </summary>
    internal virtual void Reset()
    {
        if (!IsModified) return;
        if (Struct.HasValue) Commit(template.DeepClone());
        else Edit(() =>
        {
            foreach (string name in PropertyNames)
                Owner.Node.Properties.RemoveAll(p => p.Name == NameReference.FromInstancedString(name));
        });
    }

    private static bool SameValue(Property a, Property b) => (a, b) switch
    {
        (FloatProperty x, FloatProperty y) => x.Value.Equals(y.Value),
        (IntProperty x, IntProperty y) => x.Value == y.Value,
        (BoolProperty x, BoolProperty y) => x.Value == y.Value,
        (ByteProperty x, ByteProperty y) => x.Value == y.Value,
        (EnumProperty x, EnumProperty y) => x.Value == y.Value,
        (NameProperty x, NameProperty y) => x.Value == y.Value,
        (StrProperty x, StrProperty y) => x.Value == y.Value,
        (ObjectProperty x, ObjectProperty y) => x.Value == y.Value,
        (StructProperty x, StructProperty y) => Fields(x).Count() == Fields(y).Count() &&
            Fields(x).All(field => y.Properties.GetProp<Property>(field.Name, field.StaticArrayIndex) is { } other && SameValue(field, other)),
        _ => false
    };

    private static IEnumerable<Property> Fields(StructProperty s) => s.Properties.Where(p => p is not NoneProperty);
}

internal sealed class MaterialFloatEditor(MaterialGraphNode owner, Property template) : MaterialGraphPropertyEditor(owner, template)
{
    public float? Value
    {
        get => ((FloatProperty)Current).Value;
        set
        {
            if (value == null || value == Value) return;
            if (!float.IsFinite(value.Value)) throw new ArgumentException("Enter a finite number.");
            var updated = (FloatProperty)Current.DeepClone();
            updated.Value = value.Value;
            Commit(updated);
        }
    }
}

internal sealed class MaterialIntegerEditor(MaterialGraphNode owner, Property template) : MaterialGraphPropertyEditor(owner, template)
{
    public int? Value
    {
        get => Current is IntProperty i ? i.Value : ((ByteProperty)Current).Value;
        set
        {
            if (value == null || value == Value) return;
            var updated = Current.DeepClone();
            if (updated is IntProperty i) i.Value = value.Value;
            else ((ByteProperty)updated).Value = checked((byte)value.Value);
            Commit(updated);
        }
    }
}

internal sealed class MaterialBoolEditor(MaterialGraphNode owner, Property template) : MaterialGraphPropertyEditor(owner, template)
{
    public bool Value
    {
        get => ((BoolProperty)Current).Value;
        set
        {
            if (value == Value) return;
            var updated = (BoolProperty)Current.DeepClone();
            updated.Value = value;
            Commit(updated);
        }
    }
}

internal sealed class MaterialTextEditor(MaterialGraphNode owner, Property template) : MaterialGraphPropertyEditor(owner, template)
{
    public string Value
    {
        get => Current is NameProperty n ? n.Value.Instanced : ((StrProperty)Current).Value;
        set
        {
            string normalized = value ?? (Current is NameProperty ? "None" : "");
            if (normalized == Value) return;
            if (Name == "Desc" && !Struct.HasValue)
            {
                Owner.SetDesc(normalized);
                return;
            }
            var updated = Current.DeepClone();
            if (updated is NameProperty n) n.Value = NameReference.FromInstancedString(normalized);
            else ((StrProperty)updated).Value = normalized;
            Commit(updated);
        }
    }
}

internal sealed class MaterialEnumEditor(MaterialGraphNode owner, Property template) : MaterialGraphPropertyEditor(owner, template)
{
    // (the same list every time, so the dropdown keeps its items across edits)
    public IReadOnlyList<string> Values => values ??= [..GlobalUnrealObjectInfo.GetEnumValues(Owner.Context.Package?.Game ?? MEGame.LE3, ((EnumProperty)Current).EnumType)?.Select(n => n.Instanced) ?? []];
    private IReadOnlyList<string> values;
    public string Value
    {
        get => ((EnumProperty)Current).Value.Instanced;
        set
        {
            if (value == null || value == Value) return;
            var updated = (EnumProperty)Current.DeepClone();
            updated.Value = GlobalUnrealObjectInfo.GetEnumValues(Owner.Context.Package?.Game ?? MEGame.LE3, updated.EnumType).Single(n => n.Instanced == value);
            Commit(updated);
        }
    }
}

internal sealed class MaterialColorEditor(MaterialGraphNode owner, Property template, bool flat = false, bool hasAlpha = true) : MaterialGraphPropertyEditor(owner, template)
{
    public bool HasAlpha => hasAlpha;
    public string ChannelsLabel => HasAlpha ? "RGBA channels" : "RGB channels";
    internal override IEnumerable<string> PropertyNames => flat ? hasAlpha ? ["R", "G", "B", "A"] : ["R", "G", "B"] : base.PropertyNames;
    protected override Property Current => flat ? new StructProperty("LinearColor",
        [..new[] { "R", "G", "B", "A" }.Select(name =>
            new FloatProperty(Owner.Node.Properties.GetProp<FloatProperty>(name)?.Value ??
                (name == "A" && !hasAlpha ? 1 : ((FloatProperty)Template(Owner, name)).Value), name))], "Value", true) : base.Current;
    private void CommitColor(StructProperty updated)
    {
        if (!flat) { Commit(updated); return; }
        Edit(() =>
        {
            foreach (var channel in updated.Properties.OfType<FloatProperty>())
                if (channel.Name != "A" || hasAlpha) Owner.Node.Properties.AddOrReplaceProp(channel.DeepClone());
        });
    }
    private float Channel(string name) => ((StructProperty)Current).GetProp<FloatProperty>(name)?.Value ?? 0;
    public Color? Value
    {
        get => Color.FromScRgb(Channel("A"), Channel("R"), Channel("G"), Channel("B"));
        set
        {
            if (value == null || value == Value) return;
            var updated = (StructProperty)Current.DeepClone();
            foreach (var (name, channel) in new[] { ("R", value.Value.ScR), ("G", value.Value.ScG), ("B", value.Value.ScB), ("A", value.Value.ScA) })
                updated.Properties.AddOrReplaceProp(new FloatProperty(channel, name));
            CommitColor(updated);
        }
    }
    // The channels as numbers, for typing them in
    public float? R { get => Channel("R"); set => SetChannel("R", value); }
    public float? G { get => Channel("G"); set => SetChannel("G", value); }
    public float? B { get => Channel("B"); set => SetChannel("B", value); }
    public float? A { get => Channel("A"); set => SetChannel("A", value); }
    private void SetChannel(string name, float? value)
    {
        if (value == null || value == Channel(name)) return;
        if (!float.IsFinite(value.Value)) throw new ArgumentException("Enter a finite number.");
        var updated = (StructProperty)Current.DeepClone();
        updated.Properties.AddOrReplaceProp(new FloatProperty(value.Value, name));
        CommitColor(updated);
    }
}

internal sealed class MaterialTextureEditor : MaterialGraphPropertyEditor
{
    public int Reference
    {
        get => ((ObjectProperty)Current).Value;
        set
        {
            if (value == Reference) return;
            var updated = (ObjectProperty)Current.DeepClone();
            updated.Value = value;
            Commit(updated);
        }
    }
    public ICommand BrowseCommand { get; }
    public ICommand ClearCommand { get; }
    public string Value => ReferencePath ?? (IsMissing ? "Missing texture" : "Choose texture…");
    /// <summary>The referenced texture's path (its class default's, while it sets none), or null for None, or one it no longer finds</summary>
    public string ReferencePath => ReferencePathOf;
    public string Description => IsMissing ? MissingNote : IsClassDefault ? $"{ReferencePath}, its class default" : ReferencePath;

    internal MaterialTextureEditor(MaterialGraphNode owner, Property template, MaterialReferenceRequirement requirement) : base(owner, template)
    {
        BrowseCommand = new GenericCommand(() =>
        {
            var asset = Owner.Context.PickAsset?.Invoke(Label, requirement);
            if (asset == null || Owner.IsDisposed) return;
            var current = Owner.Context.ResolveReference(Owner.Node, ((ObjectProperty)Current).Value);
            if (current != null && (asset.Entry == current || asset.IsExternal &&
                string.Equals(asset.SourceFile, current.FileRef.FilePath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(asset.SourcePath, current.InstancedFullPath, StringComparison.OrdinalIgnoreCase))) return;
            // Register inside the edit, so undo also restores the draft's external references.
            Edit(() =>
            {
                int reference = Owner.Context.RegisterAsset(asset);
                var updated = (ObjectProperty)Current.DeepClone();
                updated.Value = reference;
                Owner.Node.Properties.AddOrReplaceProp(updated);
            });
        }, () => !Owner.IsDisposed && Owner.Context.PickAsset != null);
        // (enabled by CanClear)
        ClearCommand = new GenericCommand(() =>
        {
            if (!CanClear) return;
            var updated = (ObjectProperty)Current.DeepClone();
            updated.Value = 0;
            Commit(updated);
        });
    }
    /// <summary>Whether it has a texture (its class default's included), or one it no longer finds, which Clear sets to None</summary>
    public bool CanClear => !Owner.IsDisposed && (ReferencePath != null || IsMissing);
}

/// <summary>One of the objects a reference editor offers, by path (null for None, or for the object it references when it no longer finds it)</summary>
/// <param name="Entry">
/// The package's import or export; null for None, and for the object it references while the package has no entry for it, which can't be chosen again
/// </param>
internal sealed record MaterialObjectChoice(string Path, IEntry Entry)
{
    private readonly string label;
    public string Label { get => label ?? Path ?? "None"; init => label = value; }
}

/// <summary>A reference to an object of a class the asset picker doesn't offer, chosen from the package's imports and exports of a class it takes</summary>
internal sealed class MaterialObjectEditor(MaterialGraphNode owner, Property template, MaterialReferenceRequirement requirement) : MaterialGraphPropertyEditor(owner, template)
{
    private static readonly MaterialObjectChoice None = new(null, null);
    private static readonly MaterialObjectChoice Missing = new(null, null) { Label = "Missing object" };
    private IReadOnlyList<MaterialObjectChoice> offered, choices;

    public string Hint => $"A {requirement.Description} import or export in this package, or None." +
        (IsMissing ? " " + MissingNote : IsClassDefault ? $" {ReferencePathOf} is its class default." : "");

    /// <summary>
    /// None, then the object it references while the package has no entry for it (another file's, or one it no longer finds), then the package's imports
    /// and exports it can reference. The same list until the first of those changes, or the package's entries do (<see cref="ForgetEntries"/>), so the
    /// dropdown keeps its items across edits
    /// </summary>
    public IReadOnlyList<MaterialObjectChoice> Choices
    {
        get
        {
            offered ??= Owner.Context.Package is { } package
                ? [..package.Exports.Concat<IEntry>(package.Imports).Where(Offers)
                    .Select(entry => new MaterialObjectChoice(entry.InstancedFullPath, entry))
                    .OrderBy(choice => choice.Path, StringComparer.OrdinalIgnoreCase)]
                : [];
            var unlisted = Unlisted();
            if (choices == null || unlisted != (choices.Count > 1 && choices[1].Entry == null ? choices[1] : null))
                choices = unlisted == null ? [None, ..offered] : [None, unlisted, ..offered];
            return choices;
        }
    }

    //the choice for what it references (its class default, while it sets none), when that isn't one the package offers; otherwise null
    private MaterialObjectChoice Unlisted()
    {
        if (IsMissing) return Missing;
        string current = ReferencePathOf;
        return current == null || offered.Any(choice => Same(choice.Path, current)) ? null : new MaterialObjectChoice(current, null);
    }

    /// <summary>Lists the package's entries again, after some were added, removed, renamed, moved or given another class</summary>
    internal void ForgetEntries()
    {
        offered = choices = null;
        Refresh();
    }

    // (not a class's defaults, which are of the class too: the engine names each Default__ and its class's name)
    private bool Offers(IEntry entry) => !entry.IsTrash() && requirement.Accepts(entry) &&
        !(entry is ExportEntry { IsDefaultObject: true } || entry is ImportEntry && entry.ObjectName.Name == "Default__" + entry.ClassName);

    public MaterialObjectChoice Value
    {
        get
        {
            var listed = Choices;
            if (IsMissing) return Missing;
            string current = ReferencePathOf;
            return current == null ? None : listed.First(choice => choice.Path != null && Same(choice.Path, current));
        }
        set
        {
            // (the dropdown sets none while its items change; a missing object can't be chosen again)
            if (value == null || value == Value || value == Missing) return;
            int reference = 0;
            if (value.Path != null)
            {
                // An entry the package no longer has, or has moved, until the list is made again
                if (value.Entry is not { } entry || Owner.Context.Package is not { } package || !package.TryGetEntry(entry.UIndex, out var at) || at != entry ||
                    !Same(entry.InstancedFullPath, value.Path)) return;
                reference = MaterialGraphDocument.PackageReference(entry.UIndex);
            }
            var updated = (ObjectProperty)Current.DeepClone();
            updated.Value = reference;
            Commit(updated);
        }
    }
}
