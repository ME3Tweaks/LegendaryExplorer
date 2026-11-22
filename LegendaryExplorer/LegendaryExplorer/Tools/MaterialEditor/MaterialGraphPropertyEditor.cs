using System;
using System.Collections.Concurrent;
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

/// <summary>Typed controls over draft properties. Reading defaults never writes them into the graph.</summary>
internal abstract class MaterialGraphPropertyEditor(MaterialGraphNode owner, Property template) : INotifyPropertyChanged
{
    private static readonly ConcurrentDictionary<string, PropertyCollection> Defaults = new();
    public MaterialGraphNode Owner { get; } = owner;
    public string PropertyName { get; init; }
    public string Name => template.Name.Instanced;
    public string Label => Owner.PropertyLabel(Name);
    protected virtual Property Current => Owner.Node.Properties.GetProp<Property>(template.Name, template.StaticArrayIndex) ?? template;
    protected void Commit(Property property) => Owner.Edit(() => Owner.Node.Properties.AddOrReplaceProp(property));
    public event PropertyChangedEventHandler PropertyChanged;
    internal void Refresh() => PropertyChanged?.Invoke(this, new(null));

    internal static Property Template(MaterialGraphNode owner, string name)
    {
        var defaults = Defaults.GetOrAdd(owner.Node.ClassName,
            type => GlobalUnrealObjectInfo.getClassDefaults(MEGame.LE3, type, "MaterialExpression") ?? []);
        var info = GlobalUnrealObjectInfo.GetPropertyInfo(MEGame.LE3, name, owner.Node.ClassName);
        // Object defaults reference a different package's table.
        return info.Type == PropertyType.ObjectProperty ? new ObjectProperty(0, name) :
            defaults.GetProp<Property>(name) ?? GlobalUnrealObjectInfo.GetDefaultProperty(MEGame.LE3, name, info, null, null);
    }

    internal static IEnumerable<MaterialGraphPropertyEditor> Create(MaterialGraphNode owner)
    {
        var editable = MaterialGraphEditableProperties.For(owner.Node);
        var defaults = Defaults.GetOrAdd(owner.Node.ClassName,
            name => GlobalUnrealObjectInfo.getClassDefaults(MEGame.LE3, name, MaterialGraphEditableProperties.BaseClass(owner.Node)) ?? []);
        var properties = owner.Node.Properties.Where(p => editable.ContainsKey(p.Name)).DistinctBy(p => p.Name).ToDictionary(p => p.Name, p => p);
        foreach (var (name, info) in editable)
        {
            if (properties.ContainsKey(name)) continue;
            // Class-default object indices belong to the class package, not this graph's package.
            var property = info.Type == PropertyType.ObjectProperty ? new ObjectProperty(0, name) :
                defaults.GetProp<Property>(name) ?? GlobalUnrealObjectInfo.GetDefaultProperty(MEGame.LE3, name, info, null, null);
            if (property != null) properties.Add(name, property);
        }
        foreach (var property in properties.Values)
        {
            if (property.Name.Name is "Material" or "Desc" or "MaterialExpressionEditorX" or "MaterialExpressionEditorY") continue;
            var info = GlobalUnrealObjectInfo.GetPropertyInfo(MEGame.LE3, property.Name, owner.Node.ClassName);
            MaterialGraphPropertyEditor editor = property switch
            {
                FloatProperty => new MaterialFloatEditor(owner, property),
                BoolProperty => new MaterialBoolEditor(owner, property),
                IntProperty or ByteProperty => new MaterialIntegerEditor(owner, property),
                EnumProperty => new MaterialEnumEditor(owner, property),
                NameProperty or StrProperty => new MaterialTextEditor(owner, property),
                StructProperty { StructType: "LinearColor" } => new MaterialColorEditor(owner, property),
                ObjectProperty when info?.Reference != null && GlobalUnrealObjectInfo.IsA(info.Reference, "Texture", MEGame.LE3) =>
                    new MaterialTextureEditor(owner, property, info.Reference),
                _ => null
            };
            if (editor != null) yield return editor;
        }
    }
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
            if (value == Value) return;
            var updated = Current.DeepClone();
            if (updated is NameProperty n) n.Value = NameReference.FromInstancedString(value ?? "None");
            else ((StrProperty)updated).Value = value ?? "";
            Commit(updated);
        }
    }
}

internal sealed class MaterialEnumEditor(MaterialGraphNode owner, Property template) : MaterialGraphPropertyEditor(owner, template)
{
    public IEnumerable<string> Values => GlobalUnrealObjectInfo.GetEnumValues(MEGame.LE3, ((EnumProperty)Current).EnumType)?.Select(n => n.Instanced) ?? [];
    public string Value
    {
        get => ((EnumProperty)Current).Value.Instanced;
        set
        {
            if (value == null || value == Value) return;
            var updated = (EnumProperty)Current.DeepClone();
            updated.Value = GlobalUnrealObjectInfo.GetEnumValues(MEGame.LE3, updated.EnumType).Single(n => n.Instanced == value);
            Commit(updated);
        }
    }
}

internal sealed class MaterialColorEditor(MaterialGraphNode owner, Property template, bool flat = false, bool hasAlpha = true) : MaterialGraphPropertyEditor(owner, template)
{
    public bool HasAlpha => hasAlpha;
    public string ChannelsLabel => HasAlpha ? "RGBA channels" : "RGB channels";
    protected override Property Current => flat ? new StructProperty("LinearColor",
        [..new[] { "R", "G", "B", "A" }.Select(name =>
            new FloatProperty(Owner.Node.Properties.GetProp<FloatProperty>(name)?.Value ??
                (name == "A" && !hasAlpha ? 1 : ((FloatProperty)Template(Owner, name)).Value), name))], "Value", true) : base.Current;
    private void CommitColor(StructProperty updated)
    {
        if (!flat) { Commit(updated); return; }
        Owner.Edit(() =>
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
    // The picker uses display colors; numeric channels also allow HDR values without clipping.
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
    public string Value => Owner.Context.ResolveReference(Owner.Node, ((ObjectProperty)Current).Value)?.InstancedFullPath ?? "Choose texture…";

    internal MaterialTextureEditor(MaterialGraphNode owner, Property template, string requiredClass) : base(owner, template)
    {
        // These expressions inherit a generic Texture property but require a specific texture type.
        if (template.Name.Name == "Texture")
        {
            if (GlobalUnrealObjectInfo.IsA(owner.Node.ClassName, "MaterialExpressionTextureSampleParameterCube", MEGame.LE3))
                requiredClass = "TextureCube";
            else if (GlobalUnrealObjectInfo.IsA(owner.Node.ClassName, "MaterialExpressionTextureSampleParameterMovie", MEGame.LE3))
                requiredClass = "TextureMovie";
        }
        BrowseCommand = new GenericCommand(() =>
        {
            var asset = Owner.Context.PickAsset?.Invoke(Label, requiredClass);
            if (asset == null || Owner.IsDisposed) return;
            var current = Owner.Context.ResolveReference(Owner.Node, ((ObjectProperty)Current).Value);
            if (current != null && (asset.Entry == current || asset.IsExternal &&
                string.Equals(asset.SourceFile, current.FileRef.FilePath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(asset.SourcePath, current.InstancedFullPath, StringComparison.OrdinalIgnoreCase))) return;
            // Register inside the edit, so undo also restores the draft's external references.
            Owner.Edit(() =>
            {
                int reference = Owner.Context.RegisterAsset(asset);
                var updated = (ObjectProperty)Current.DeepClone();
                updated.Value = reference;
                Owner.Node.Properties.AddOrReplaceProp(updated);
            });
        }, () => !Owner.IsDisposed && Owner.Context.PickAsset != null);
        ClearCommand = new GenericCommand(() =>
        {
            var updated = (ObjectProperty)Current.DeepClone();
            updated.Value = 0;
            Commit(updated);
        }, () => !Owner.IsDisposed && ((ObjectProperty)Current).Value != 0);
    }
}
