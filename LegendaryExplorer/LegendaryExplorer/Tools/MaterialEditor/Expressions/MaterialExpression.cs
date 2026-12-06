using System.Collections.Generic;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorer.Tools.MaterialEditor.Expressions;

internal abstract class MaterialExpression(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialGraphNode(node, context)
{
    protected string ParameterCaption => Node.Properties.GetProp<NameProperty>("ParameterName") is { Value.Name: not null } name &&
        name.Value.Name != "None" ? name.Value.Instanced : null;

    // A scalar/vector value is the standard output. Channel-producing expressions override this.
    protected override void CreateOutputs() => Outputs.Add(new(this, "Value"));

    protected void AddChannelOutputs(string primary = "RGB", int primaryMask = 7, bool alpha = true)
    {
        Outputs.Add(new(this, primary, mask: primaryMask));
        Outputs.Add(new(this, "R", index: 1, mask: 1));
        Outputs.Add(new(this, "G", index: 2, mask: 2));
        Outputs.Add(new(this, "B", index: 3, mask: 4));
        if (alpha) Outputs.Add(new(this, "A", index: 4, mask: 8));
    }

    protected void AddInput(string name)
    {
        var value = Node.Properties.GetProp<StructProperty>(name);
        Inputs.Add(new(this, name, new(Node, name, name, "ExpressionInput", value)));
    }

    protected void AddDirectInput(string name)
    {
        var value = Node.Properties.GetProp<Property>(name) as ObjectProperty;
        Inputs.Add(new(this, name, new(Node, name, name, MaterialGraphDocument.DirectExpressionType, null, DirectValue: value)));
    }

    protected MaterialFloatEditor FloatField(string property, string serialized = null) =>
        new(this, MaterialGraphPropertyEditor.Template(this, serialized ?? property)) { PropertyName = property };
    protected MaterialIntegerEditor IntegerField(string property) =>
        new(this, MaterialGraphPropertyEditor.Template(this, property)) { PropertyName = property };
    protected MaterialBoolEditor BoolField(string property) =>
        new(this, MaterialGraphPropertyEditor.Template(this, property)) { PropertyName = property };
    protected MaterialTextEditor TextField(string property, string serialized = null) =>
        new(this, MaterialGraphPropertyEditor.Template(this, serialized ?? property)) { PropertyName = property };
    protected MaterialEnumEditor EnumField(string property) =>
        new(this, MaterialGraphPropertyEditor.Template(this, property)) { PropertyName = property };
    protected MaterialColorEditor ColorField(string property) =>
        new(this, MaterialGraphPropertyEditor.Template(this, property)) { PropertyName = property };
    protected MaterialColorEditor FlatColorField(bool alpha) =>
        new(this, new StructProperty("LinearColor", [], "Value", true), flat: true, hasAlpha: alpha) { PropertyName = "Value" };
    protected MaterialTextureEditor TextureField(string property, string declaredClass) =>
        new(this, MaterialGraphPropertyEditor.Template(this, property), MaterialReferenceRequirement.For(Node.ClassName, property, declaredClass, Context.Package?.Game ?? MEGame.LE3))
        { PropertyName = property };
}

// Unknown/custom classes keep their serialized inputs; unknown outputs are reported by the graph.
internal sealed class UnknownMaterialExpression(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins() => MaterialGraphPinDiscovery.AddInputs(this);
    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() => MaterialGraphPropertyEditor.Create(this);
}
