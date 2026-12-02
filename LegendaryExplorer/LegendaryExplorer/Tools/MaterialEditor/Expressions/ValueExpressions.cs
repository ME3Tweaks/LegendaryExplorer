using System.Collections.Generic;
using System.Windows.Media;

namespace LegendaryExplorer.Tools.MaterialEditor.Expressions;

internal abstract class ConstantExpression(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public override Brush Accent => MaterialGraphBrushes.Value;
}

internal sealed class MaterialExpressionConstant(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : ConstantExpression(node, context)
{
    internal override string PropertyLabel(string name) => name == "R" ? "Value" : base.PropertyLabel(name);
    public float Value
    {
        get => Editor<MaterialFloatEditor>(nameof(Value)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(Value)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FloatField(nameof(Value), "R")];

    public override string BodyTemplateKey => "CompactExpressionBody";
}

internal sealed class MaterialExpressionConstant2Vector(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : ConstantExpression(node, context)
{
    public float R
    {
        get => Editor<MaterialFloatEditor>(nameof(R)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(R)).Value = value;
    }

    public float G
    {
        get => Editor<MaterialFloatEditor>(nameof(G)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(G)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FloatField(nameof(R)), FloatField(nameof(G))];

    public override string BodyTemplateKey => "CompactExpressionBody";
}

internal abstract class ColorConstantExpression(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : ConstantExpression(node, context)
{
    public override string BodyTemplateKey => "CompactExpressionBody";
}

internal sealed class MaterialExpressionConstant3Vector(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : ColorConstantExpression(node, context)
{
    public Color Value
    {
        get => Editor<MaterialColorEditor>(nameof(Value)).Value ?? default;
        set => Editor<MaterialColorEditor>(nameof(Value)).Value = value;
    }

    public float R
    {
        get => Editor<MaterialColorEditor>(nameof(Value)).R ?? 0;
        set => Editor<MaterialColorEditor>(nameof(Value)).R = value;
    }

    public float G
    {
        get => Editor<MaterialColorEditor>(nameof(Value)).G ?? 0;
        set => Editor<MaterialColorEditor>(nameof(Value)).G = value;
    }

    public float B
    {
        get => Editor<MaterialColorEditor>(nameof(Value)).B ?? 0;
        set => Editor<MaterialColorEditor>(nameof(Value)).B = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FlatColorField(alpha: false)];
}
internal sealed class MaterialExpressionConstant4Vector(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : ColorConstantExpression(node, context)
{
    public Color Value
    {
        get => Editor<MaterialColorEditor>(nameof(Value)).Value ?? default;
        set => Editor<MaterialColorEditor>(nameof(Value)).Value = value;
    }

    public float R
    {
        get => Editor<MaterialColorEditor>(nameof(Value)).R ?? 0;
        set => Editor<MaterialColorEditor>(nameof(Value)).R = value;
    }

    public float G
    {
        get => Editor<MaterialColorEditor>(nameof(Value)).G ?? 0;
        set => Editor<MaterialColorEditor>(nameof(Value)).G = value;
    }

    public float B
    {
        get => Editor<MaterialColorEditor>(nameof(Value)).B ?? 0;
        set => Editor<MaterialColorEditor>(nameof(Value)).B = value;
    }

    public float A
    {
        get => Editor<MaterialColorEditor>(nameof(Value)).A ?? 0;
        set => Editor<MaterialColorEditor>(nameof(Value)).A = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FlatColorField(alpha: true)];
}
internal sealed class MaterialExpressionConstantBiasScale(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : ConstantExpression(node, context)
{
    public float Bias
    {
        get => Editor<MaterialFloatEditor>(nameof(Bias)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(Bias)).Value = value;
    }

    public float Scale
    {
        get => Editor<MaterialFloatEditor>(nameof(Scale)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(Scale)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FloatField(nameof(Bias)), FloatField(nameof(Scale))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
    }
}
internal sealed class MaterialExpressionConstantClamp(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : ConstantExpression(node, context)
{
    public float Min
    {
        get => Editor<MaterialFloatEditor>(nameof(Min)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(Min)).Value = value;
    }

    public float Max
    {
        get => Editor<MaterialFloatEditor>(nameof(Max)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(Max)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FloatField(nameof(Min)), FloatField(nameof(Max))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
    }
}

internal class MaterialExpressionParameter(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public override string BodyTemplateKey => "CompactExpressionBody";
    public override Brush Accent => MaterialGraphBrushes.Parameter;
    protected override string GetCaption() => ParameterCaption;
    public string ParameterName
    {
        get => Editor<MaterialTextEditor>(nameof(ParameterName)).Value;
        set => Editor<MaterialTextEditor>(nameof(ParameterName)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), TextField(nameof(ParameterName))];
}

internal class MaterialExpressionScalarParameter(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionParameter(node, context)
{
    public float DefaultValue
    {
        get => Editor<MaterialFloatEditor>(nameof(DefaultValue)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(DefaultValue)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FloatField(nameof(DefaultValue))];
}
internal sealed class MaterialExpressionStaticComponentMaskParameter(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionParameter(node, context)
{
    public bool DefaultR
    {
        get => Editor<MaterialBoolEditor>(nameof(DefaultR)).Value;
        set => Editor<MaterialBoolEditor>(nameof(DefaultR)).Value = value;
    }

    public bool DefaultG
    {
        get => Editor<MaterialBoolEditor>(nameof(DefaultG)).Value;
        set => Editor<MaterialBoolEditor>(nameof(DefaultG)).Value = value;
    }

    public bool DefaultB
    {
        get => Editor<MaterialBoolEditor>(nameof(DefaultB)).Value;
        set => Editor<MaterialBoolEditor>(nameof(DefaultB)).Value = value;
    }

    public bool DefaultA
    {
        get => Editor<MaterialBoolEditor>(nameof(DefaultA)).Value;
        set => Editor<MaterialBoolEditor>(nameof(DefaultA)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), BoolField(nameof(DefaultR)), BoolField(nameof(DefaultG)), BoolField(nameof(DefaultB)), BoolField(nameof(DefaultA))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
    }
}
internal sealed class MaterialExpressionStaticSwitchParameter(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionParameter(node, context)
{
    public bool DefaultValue
    {
        get => Editor<MaterialBoolEditor>(nameof(DefaultValue)).Value;
        set => Editor<MaterialBoolEditor>(nameof(DefaultValue)).Value = value;
    }

    public bool ExtendedCaptionDisplay
    {
        get => Editor<MaterialBoolEditor>(nameof(ExtendedCaptionDisplay)).Value;
        set => Editor<MaterialBoolEditor>(nameof(ExtendedCaptionDisplay)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), BoolField(nameof(DefaultValue)), BoolField(nameof(ExtendedCaptionDisplay))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("A");
        AddInput("B");
    }
}

internal sealed class MaterialExpressionVectorParameter(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionParameter(node, context)
{
    internal override bool HasChannelOutputs => true;
    public Color DefaultValue
    {
        get => Editor<MaterialColorEditor>(nameof(DefaultValue)).Value ?? default;
        set => Editor<MaterialColorEditor>(nameof(DefaultValue)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), ColorField(nameof(DefaultValue))];

    protected override void CreateOutputs() => AddChannelOutputs();
}

internal sealed class MaterialExpressionVertexColor(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    internal override bool HasChannelOutputs => true;
    protected override void CreateOutputs() => AddChannelOutputs();
}
