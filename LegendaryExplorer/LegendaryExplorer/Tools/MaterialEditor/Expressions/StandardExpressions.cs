using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorer.Tools.MaterialEditor.Expressions;

// Each expression declares its editable CLR properties and input pins. Output and layout
// conventions are inherited unless the expression needs a different presentation.

internal sealed class BioMaterialExpressionAnisoSpec(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Direction");
        AddInput("SpecColor");
        AddInput("SpecPower");
    }
}

internal sealed class BioMaterialExpressionBlinnSpec(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Normal");
        AddInput("SpecColor");
        AddInput("SpecPower");
    }
}

internal sealed class BioMaterialExpressionDirt(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public string GrimeScaleParamName
    {
        get => Editor<MaterialTextEditor>(nameof(GrimeScaleParamName)).Value;
        set => Editor<MaterialTextEditor>(nameof(GrimeScaleParamName)).Value = value;
    }

    public string GrimeTexParamName
    {
        get => Editor<MaterialTextEditor>(nameof(GrimeTexParamName)).Value;
        set => Editor<MaterialTextEditor>(nameof(GrimeTexParamName)).Value = value;
    }

    public int GrimeTex
    {
        get => Editor<MaterialTextureEditor>(nameof(GrimeTex)).Reference;
        set => Editor<MaterialTextureEditor>(nameof(GrimeTex)).Reference = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), TextField(nameof(GrimeScaleParamName)), TextField(nameof(GrimeTexParamName)), TextureField(nameof(GrimeTex), "Texture2D")];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
    }
}

internal sealed class BioMaterialExpressionEffectMatBaseProperty(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public string BaseProperty
    {
        get => Editor<MaterialEnumEditor>(nameof(BaseProperty)).Value;
        set => Editor<MaterialEnumEditor>(nameof(BaseProperty)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), EnumField(nameof(BaseProperty))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddDirectInput("Input");
    }
}

internal sealed class BioMaterialExpressionEffectMatFractionEnabled(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionScalarParameter(node, context)
{
    public override Brush Accent => MaterialGraphBrushes.Default;
}

internal sealed class BioMaterialExpressionFresnel(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public float Power
    {
        get => Editor<MaterialFloatEditor>(nameof(Power)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(Power)).Value = value;
    }

    public bool Inverted
    {
        get => Editor<MaterialBoolEditor>(nameof(Inverted)).Value;
        set => Editor<MaterialBoolEditor>(nameof(Inverted)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FloatField(nameof(Power)), BoolField(nameof(Inverted))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Normal");
    }

    public override string BodyTemplateKey => "CompactExpressionBody";
}

internal sealed class BioMaterialExpressionHalfAngle(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context);

internal sealed class BioMaterialExpressionKeyedFlipbook(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    internal override bool HasChannelOutputs => true;
    protected override void CreateOutputs() => AddChannelOutputs();

    public int FlipTex
    {
        get => Editor<MaterialTextureEditor>(nameof(FlipTex)).Reference;
        set => Editor<MaterialTextureEditor>(nameof(FlipTex)).Reference = value;
    }

    public int FlipTexRows
    {
        get => Editor<MaterialIntegerEditor>(nameof(FlipTexRows)).Value ?? 0;
        set => Editor<MaterialIntegerEditor>(nameof(FlipTexRows)).Value = value;
    }

    public int FlipTexCols
    {
        get => Editor<MaterialIntegerEditor>(nameof(FlipTexCols)).Value ?? 0;
        set => Editor<MaterialIntegerEditor>(nameof(FlipTexCols)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), TextureField(nameof(FlipTex), "Texture2D"), IntegerField(nameof(FlipTexRows)), IntegerField(nameof(FlipTexCols))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Coord");
        AddInput("Time");
    }
}

internal sealed class BioMaterialExpressionPhongSpec(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Normal");
        AddInput("SpecColor");
        AddInput("SpecPower");
    }
}

internal sealed class BioMaterialExpressionSineSubtend(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("A");
        AddInput("B");
    }
}

internal sealed class BioMaterialExpressionSpecPower(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
    }
}

internal sealed class BioMaterialExpressionWound(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    internal override bool HasChannelOutputs => true;
    protected override void CreateOutputs() => AddChannelOutputs("RG", 3);

    public int m_nWoundNumber
    {
        get => Editor<MaterialIntegerEditor>(nameof(m_nWoundNumber)).Value ?? 0;
        set => Editor<MaterialIntegerEditor>(nameof(m_nWoundNumber)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), IntegerField(nameof(m_nWoundNumber))];
}

internal sealed class MaterialExpressionAbs(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
    }
}

internal sealed class MaterialExpressionAdd(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("A");
        AddInput("B");
    }
}

internal sealed class MaterialExpressionAppendVector(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("A");
        AddInput("B");
    }
}

internal sealed class MaterialExpressionBumpOffset(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public float HeightRatio
    {
        get => Editor<MaterialFloatEditor>(nameof(HeightRatio)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(HeightRatio)).Value = value;
    }

    public float ReferencePlane
    {
        get => Editor<MaterialFloatEditor>(nameof(ReferencePlane)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(ReferencePlane)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FloatField(nameof(HeightRatio)), FloatField(nameof(ReferencePlane))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Coordinate");
        AddInput("Height");
    }
}

internal sealed class MaterialExpressionCameraVector(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context);

internal sealed class MaterialExpressionCameraWorldPosition(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context);

internal sealed class MaterialExpressionCeil(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
    }
}

internal sealed class MaterialExpressionClamp(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
        AddInput("Min");
        AddInput("Max");
    }
}

internal sealed class MaterialExpressionComment(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreateOutputs() { }

    public string Text
    {
        get => Editor<MaterialTextEditor>(nameof(Text)).Value;
        set => Editor<MaterialTextEditor>(nameof(Text)).Value = value;
    }

    public bool HasText => !string.IsNullOrEmpty(Text);

    /// <summary>
    /// The frame's size (<see cref="MaterialGraphDocument.Node.Size"/>, which keeps it at least the minimum). The frame's binding writes it as it's resized, which
    /// the editor records as one edit when resizing completes; its only other writers are edits (layout, wrapping) that record themselves.
    /// </summary>
    public Size CommentSize
    {
        get => Node.Size;
        set
        {
            var before = Node.Size;
            Node.Size = value;
            if (Node.Size == before) return;
            Notify(nameof(CommentSize));
            Notify(nameof(ZIndex));
        }
    }

    // (the frame's minimum size, which the size keeps to)
    public double MinFrameWidth => MaterialGraphDocument.MinCommentWidth;
    public double MinFrameHeight => MaterialGraphDocument.MinCommentHeight;

    // Comment frames stay behind regular expressions; smaller frames render above larger enclosing ones.
    public override int ZIndex => -1 - (int)Math.Min(100_000, (CommentSize.Width * CommentSize.Height) / 1000);

    internal override string InlineCommentText => Text;

    internal override void CommitInlineComment(string value) => Text = value ?? "";

    // (only Text's: the frame shows no body editors, and the base's would make Text's a second time)
    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() => [TextField(nameof(Text))];
}

internal sealed class MaterialExpressionComponentMask(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public bool R
    {
        get => Editor<MaterialBoolEditor>(nameof(R)).Value;
        set => Editor<MaterialBoolEditor>(nameof(R)).Value = value;
    }

    public bool G
    {
        get => Editor<MaterialBoolEditor>(nameof(G)).Value;
        set => Editor<MaterialBoolEditor>(nameof(G)).Value = value;
    }

    public bool B
    {
        get => Editor<MaterialBoolEditor>(nameof(B)).Value;
        set => Editor<MaterialBoolEditor>(nameof(B)).Value = value;
    }

    public bool A
    {
        get => Editor<MaterialBoolEditor>(nameof(A)).Value;
        set => Editor<MaterialBoolEditor>(nameof(A)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), BoolField(nameof(R)), BoolField(nameof(G)), BoolField(nameof(B)), BoolField(nameof(A))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
    }
}

internal sealed class MaterialExpressionCompound(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public string TextCaption
    {
        get => Editor<MaterialTextEditor>(nameof(TextCaption)).Value;
        set => Editor<MaterialTextEditor>(nameof(TextCaption)).Value = value;
    }

    public bool bExpanded
    {
        get => Editor<MaterialBoolEditor>(nameof(bExpanded)).Value;
        set => Editor<MaterialBoolEditor>(nameof(bExpanded)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), TextField(nameof(TextCaption), "Caption"), BoolField(nameof(bExpanded))];
}

internal sealed class MaterialExpressionCosine(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public float Period
    {
        get => Editor<MaterialFloatEditor>(nameof(Period)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(Period)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FloatField(nameof(Period))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
    }
}

internal sealed class MaterialExpressionCrossProduct(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("A");
        AddInput("B");
    }
}

internal sealed class MaterialExpressionCustom : MaterialExpression
{
    public MaterialExpressionCustom(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : base(node, context)
    {
        EditCodeCommand = new LegendaryExplorer.SharedUI.GenericCommand(OpenCodeDialog);
    }

    public override string Title => !string.IsNullOrWhiteSpace(Description) ? Description : "Custom";
    public override string BodyTemplateKey => "CustomExpressionBody";

    public string Code
    {
        get => Node.Properties.GetProp<StrProperty>("Code")?.Value ?? "";
        set
        {
            string normalized = value ?? "";
            if (normalized == Code) return;
            Edit(() => Node.Properties.AddOrReplaceProp(new StrProperty(normalized, "Code")), field: "Code");
        }
    }

    //(edited in the Details pane, by the generic editor)
    public string Description => Node.Properties.GetProp<StrProperty>("Description")?.Value ?? "Custom";

    public string OutputType
    {
        get => Editor<MaterialEnumEditor>(nameof(OutputType)).Value;
        set => Editor<MaterialEnumEditor>(nameof(OutputType)).Value = value;
    }

    //(read from the property, not the enum editor: a byte-valued OutputType mustn't throw while the node is built)
    public string OutputHlslType => MaterialGraphInputTypes.CustomOutputHlslType(Node.Properties);

    internal IReadOnlyList<MaterialCustomShaderContext.InputInfo> InputSignatures
    {
        get
        {
            var inputs = Node.Properties.GetProp<ArrayProperty<StructProperty>>("Inputs");
            if (inputs == null || inputs.Count == 0) return [];
            var list = new List<MaterialCustomShaderContext.InputInfo>(inputs.Count);
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < inputs.Count; i++)
            {
                string name = inputs[i].GetProp<StrProperty>("InputName")?.Value;
                if (string.IsNullOrEmpty(name)) continue;
                var pin = i < Inputs.Count ? Inputs[i] : null;
                var type = (pin?.Input != null ? Context.ResolveInputHlslType?.Invoke(pin.Input) : null) ?? new("?");
                //(each named input is a parameter of the generated function)
                string nameError = MaterialCustomShaderContext.InputNameError(name)
                    ?? (!names.Add(name) ? $"Another input is also named \"{name}\": each needs its own name." : null);
                list.Add(new MaterialCustomShaderContext.InputInfo(name, type.Name, pin?.IsConnected ?? false, type.Error ?? nameError));
            }
            return list;
        }
    }

    internal string FunctionSignature(IReadOnlyList<MaterialCustomShaderContext.InputInfo> inputs) =>
        $"{OutputHlslType} CustomExpression({string.Join(", ", inputs.Select(p => $"{p.Type} {p.Name}"))})";

    /// <summary>The code's lines, without its leading and trailing blank space: none when it's empty</summary>
    internal string[] CodeLines
    {
        get
        {
            string code = Code.Trim();
            return code.Length == 0 ? [] : code.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        }
    }

    public string CodePreview
    {
        get
        {
            string[] lines = CodeLines;
            if (lines.Length == 0) return null;
            const int maxLines = 6;
            return lines.Length <= maxLines
                ? string.Join("\n", lines)
                : string.Join("\n", lines.Take(maxLines)) + $"\n… (+{lines.Length - maxLines} more lines)";
        }
    }

    public bool HasCodePreview => CodePreview != null;
    public System.Windows.Input.ICommand EditCodeCommand { get; }

    internal void OpenCodeDialog()
    {
        if (Context.EditCustomCode == null) return;
        if (Context.EditCustomCode(this) is { } updated) Code = updated;
    }

    protected override string GetCaption() => OutputHlslType;

    // Keep only OutputType inline; Description, Inputs, and multiline HLSL Code are edited in the Details pane and HLSL dialog.
    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), EnumField(nameof(OutputType))];

    internal override IEnumerable<MaterialGraphPropertyEditor> CreatePaneEditors(MaterialGraphEditableProperties.Editable editable) =>
        editable.Name.Name switch
        {
            "Code" => [new MaterialCodeEditor(this, MaterialGraphPropertyEditor.Template(this, "Code"))],
            "Inputs" => [new MaterialCustomInputsEditor(this, MaterialGraphPropertyEditor.Template(this, "Inputs"))],
            _ => base.CreatePaneEditors(editable)
        };

    protected override void CreatePins() => MaterialGraphPinDiscovery.AddInputs(this);
}

internal sealed class MaterialExpressionDepthBiasedAlpha(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public float BiasScale
    {
        get => Editor<MaterialFloatEditor>(nameof(BiasScale)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(BiasScale)).Value = value;
    }

    public bool bNormalize
    {
        get => Editor<MaterialBoolEditor>(nameof(bNormalize)).Value;
        set => Editor<MaterialBoolEditor>(nameof(bNormalize)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FloatField(nameof(BiasScale)), BoolField(nameof(bNormalize))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Alpha");
        AddInput("Bias");
    }
}

internal sealed class MaterialExpressionDepthBiasedBlend(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    internal override bool HasChannelOutputs => true;
    protected override void CreateOutputs() => AddChannelOutputs();

    public float BiasScale
    {
        get => Editor<MaterialFloatEditor>(nameof(BiasScale)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(BiasScale)).Value = value;
    }

    public bool bNormalize
    {
        get => Editor<MaterialBoolEditor>(nameof(bNormalize)).Value;
        set => Editor<MaterialBoolEditor>(nameof(bNormalize)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FloatField(nameof(BiasScale)), BoolField(nameof(bNormalize))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("RGB");
        AddInput("Alpha");
        AddInput("Bias");
    }
}

internal sealed class MaterialExpressionDeriveNormalZ(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("InXY");
    }
}

internal sealed class MaterialExpressionDesaturation(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public Color LuminanceFactors
    {
        get => Editor<MaterialColorEditor>(nameof(LuminanceFactors)).Value ?? default;
        set => Editor<MaterialColorEditor>(nameof(LuminanceFactors)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), ColorField(nameof(LuminanceFactors))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
        AddInput("Percent");
    }
}

internal sealed class MaterialExpressionDestColor(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    internal override bool HasChannelOutputs => true;
    protected override void CreateOutputs() => AddChannelOutputs();
}

internal sealed class MaterialExpressionDestDepth(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreateOutputs() => Outputs.Add(new(this, "Value", mask: 1));

    public bool bNormalize
    {
        get => Editor<MaterialBoolEditor>(nameof(bNormalize)).Value;
        set => Editor<MaterialBoolEditor>(nameof(bNormalize)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), BoolField(nameof(bNormalize))];
}

internal sealed class MaterialExpressionDistance(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("A");
        AddInput("B");
    }
}

internal sealed class MaterialExpressionDivide(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("A");
        AddInput("B");
    }
}

internal sealed class MaterialExpressionDotProduct(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("A");
        AddInput("B");
    }
}

internal class MaterialExpressionDynamicParameter(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    internal override bool HasChannelOutputs => true;
    protected override void CreateOutputs()
    {
        var names = Node.Properties.GetProp<ArrayProperty<StrProperty>>("ParamNames");
        for (int i = 0; i < 4; i++)
        {
            string name = names != null && i < names.Count ? names[i].Value : null;
            Outputs.Add(new(this, string.IsNullOrEmpty(name) ? $"Param{i + 1}" : name, index: i, mask: 1 << i));
        }
    }

    public override Brush Accent => MaterialGraphBrushes.Parameter;
}

internal sealed class MaterialExpressionFloor(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
    }
}

internal sealed class MaterialExpressionFluidNormal(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context);

internal sealed class MaterialExpressionFmod(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("A");
        AddInput("B");
    }
}

internal sealed class MaterialExpressionFoliageImpulseDirection(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context);

internal sealed class MaterialExpressionFoliageNormalizedRotationAxisAndAngle(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context);

internal class MaterialExpressionFontSample(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    internal override bool HasChannelOutputs => true;
    protected override void CreateOutputs() => AddChannelOutputs();

    public int FontTexturePage
    {
        get => Editor<MaterialIntegerEditor>(nameof(FontTexturePage)).Value ?? 0;
        set => Editor<MaterialIntegerEditor>(nameof(FontTexturePage)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), IntegerField(nameof(FontTexturePage))];
}

internal sealed class MaterialExpressionFontSampleParameter(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionFontSample(node, context)
{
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

internal sealed class MaterialExpressionFrac(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
    }
}

internal sealed class MaterialExpressionFresnel(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public float Exponent
    {
        get => Editor<MaterialFloatEditor>(nameof(Exponent)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(Exponent)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FloatField(nameof(Exponent))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Normal");
    }

    public override string BodyTemplateKey => "CompactExpressionBody";
}

internal sealed class MaterialExpressionIf(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("A");
        AddInput("B");
        AddInput("AGreaterThanB");
        AddInput("AEqualsB");
        AddInput("ALessThanB");
    }
}

internal sealed class MaterialExpressionLensFlareIntensity(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreateOutputs() => Outputs.Add(new(this, "Value", mask: 1));
}

internal sealed class MaterialExpressionLensFlareOcclusion(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreateOutputs() => Outputs.Add(new(this, "Value", mask: 1));
}

internal sealed class MaterialExpressionLensFlareRadialDistance(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreateOutputs() => Outputs.Add(new(this, "Value", mask: 1));
}

internal sealed class MaterialExpressionLensFlareRayDistance(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreateOutputs() => Outputs.Add(new(this, "Value", mask: 1));
}

internal sealed class MaterialExpressionLensFlareSourceDistance(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreateOutputs() => Outputs.Add(new(this, "Value", mask: 1));
}

internal sealed class MaterialExpressionLightVector(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context);

internal sealed class MaterialExpressionLightmapUVs(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreateOutputs() => Outputs.Add(new(this, "UV", mask: 3));
}

internal sealed class MaterialExpressionLightmassReplace(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Realtime");
        AddInput("Lightmass");
    }
}

internal sealed class MaterialExpressionLinearInterpolate(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("A");
        AddInput("B");
        AddInput("Alpha");
    }
}

internal sealed class MaterialExpressionMeshEmitterDynamicParameter(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionDynamicParameter(node, context);

internal sealed class MaterialExpressionMeshEmitterVertexColor(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    internal override bool HasChannelOutputs => true;
    protected override void CreateOutputs() => AddChannelOutputs();
}

internal sealed class MaterialExpressionMultiply(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("A");
        AddInput("B");
    }
}

internal sealed class MaterialExpressionNormalize(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("VectorInput");
    }
}

internal sealed class MaterialExpressionObjectOrientation(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context);

internal sealed class MaterialExpressionObjectRadius(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context);

internal sealed class MaterialExpressionObjectWorldPosition(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context);

internal sealed class MaterialExpressionOcclusionPercentage(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreateOutputs() => Outputs.Add(new(this, "Value", mask: 1));
}

internal sealed class MaterialExpressionOneMinus(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
    }
}

internal sealed class MaterialExpressionPanner(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public float SpeedX
    {
        get => Editor<MaterialFloatEditor>(nameof(SpeedX)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(SpeedX)).Value = value;
    }

    public float SpeedY
    {
        get => Editor<MaterialFloatEditor>(nameof(SpeedY)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(SpeedY)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FloatField(nameof(SpeedX)), FloatField(nameof(SpeedY))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Coordinate");
        AddInput("Time");
    }
}

internal sealed class MaterialExpressionParticleMacroUV(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public bool bUseViewSpace
    {
        get => Editor<MaterialBoolEditor>(nameof(bUseViewSpace)).Value;
        set => Editor<MaterialBoolEditor>(nameof(bUseViewSpace)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), BoolField(nameof(bUseViewSpace))];
}

internal sealed class MaterialExpressionPerInstanceRandom(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context);

internal sealed class MaterialExpressionPixelDepth(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreateOutputs() => Outputs.Add(new(this, "Value", mask: 1));

    public bool bNormalize
    {
        get => Editor<MaterialBoolEditor>(nameof(bNormalize)).Value;
        set => Editor<MaterialBoolEditor>(nameof(bNormalize)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), BoolField(nameof(bNormalize))];
}

internal sealed class MaterialExpressionPower(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Base");
        AddInput("Exponent");
    }
}

internal sealed class MaterialExpressionReflectionVector(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context);

internal sealed class MaterialExpressionRotateAboutAxis(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("NormalizedRotationAxisAndAngle");
        AddInput("PositionOnAxis");
        AddInput("Position");
    }
}

internal sealed class MaterialExpressionRotator(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public float CenterX
    {
        get => Editor<MaterialFloatEditor>(nameof(CenterX)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(CenterX)).Value = value;
    }

    public float CenterY
    {
        get => Editor<MaterialFloatEditor>(nameof(CenterY)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(CenterY)).Value = value;
    }

    public float Speed
    {
        get => Editor<MaterialFloatEditor>(nameof(Speed)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(Speed)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FloatField(nameof(CenterX)), FloatField(nameof(CenterY)), FloatField(nameof(Speed))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Coordinate");
        AddInput("Time");
    }
}

internal sealed class MaterialExpressionSceneDepth(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreateOutputs() => Outputs.Add(new(this, "Value", mask: 1));

    public bool bNormalize
    {
        get => Editor<MaterialBoolEditor>(nameof(bNormalize)).Value;
        set => Editor<MaterialBoolEditor>(nameof(bNormalize)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), BoolField(nameof(bNormalize))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Coordinates");
    }
}

internal sealed class MaterialExpressionSceneTexture(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    internal override bool HasChannelOutputs => true;
    protected override void CreateOutputs() => AddChannelOutputs();

    public override Brush Accent => MaterialGraphBrushes.Texture;
    public bool ScreenAlign
    {
        get => Editor<MaterialBoolEditor>(nameof(ScreenAlign)).Value;
        set => Editor<MaterialBoolEditor>(nameof(ScreenAlign)).Value = value;
    }

    public string SceneTextureType
    {
        get => Editor<MaterialEnumEditor>(nameof(SceneTextureType)).Value;
        set => Editor<MaterialEnumEditor>(nameof(SceneTextureType)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), BoolField(nameof(ScreenAlign)), EnumField(nameof(SceneTextureType))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Coordinates");
    }
}

internal sealed class MaterialExpressionScreenPosition(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public bool ScreenAlign
    {
        get => Editor<MaterialBoolEditor>(nameof(ScreenAlign)).Value;
        set => Editor<MaterialBoolEditor>(nameof(ScreenAlign)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), BoolField(nameof(ScreenAlign))];
}

internal sealed class MaterialExpressionSine(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public float Period
    {
        get => Editor<MaterialFloatEditor>(nameof(Period)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(Period)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FloatField(nameof(Period))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
    }
}

internal sealed class MaterialExpressionSphereMask(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public float AttenuationRadius
    {
        get => Editor<MaterialFloatEditor>(nameof(AttenuationRadius)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(AttenuationRadius)).Value = value;
    }

    public float HardnessPercent
    {
        get => Editor<MaterialFloatEditor>(nameof(HardnessPercent)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(HardnessPercent)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FloatField(nameof(AttenuationRadius)), FloatField(nameof(HardnessPercent))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("A");
        AddInput("B");
    }
}

internal sealed class MaterialExpressionSquareRoot(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
    }
}

internal sealed class MaterialExpressionSubtract(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("A");
        AddInput("B");
    }
}

internal sealed class MaterialExpressionTextureCoordinate(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public override Brush Accent => MaterialGraphBrushes.Texture;
    public int CoordinateIndex
    {
        get => Editor<MaterialIntegerEditor>(nameof(CoordinateIndex)).Value ?? 0;
        set => Editor<MaterialIntegerEditor>(nameof(CoordinateIndex)).Value = value;
    }

    public float UTiling
    {
        get => Editor<MaterialFloatEditor>(nameof(UTiling)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(UTiling)).Value = value;
    }

    public float VTiling
    {
        get => Editor<MaterialFloatEditor>(nameof(VTiling)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(VTiling)).Value = value;
    }

    public bool UnMirrorU
    {
        get => Editor<MaterialBoolEditor>(nameof(UnMirrorU)).Value;
        set => Editor<MaterialBoolEditor>(nameof(UnMirrorU)).Value = value;
    }

    public bool UnMirrorV
    {
        get => Editor<MaterialBoolEditor>(nameof(UnMirrorV)).Value;
        set => Editor<MaterialBoolEditor>(nameof(UnMirrorV)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), IntegerField(nameof(CoordinateIndex)), FloatField(nameof(UTiling)), FloatField(nameof(VTiling)), BoolField(nameof(UnMirrorU)), BoolField(nameof(UnMirrorV))];
}

internal sealed class MaterialExpressionTime(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public bool bIgnorePause
    {
        get => Editor<MaterialBoolEditor>(nameof(bIgnorePause)).Value;
        set => Editor<MaterialBoolEditor>(nameof(bIgnorePause)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), BoolField(nameof(bIgnorePause))];
}

internal sealed class MaterialExpressionTransform(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public string TransformSourceType
    {
        get => Editor<MaterialEnumEditor>(nameof(TransformSourceType)).Value;
        set => Editor<MaterialEnumEditor>(nameof(TransformSourceType)).Value = value;
    }

    public string TransformType
    {
        get => Editor<MaterialEnumEditor>(nameof(TransformType)).Value;
        set => Editor<MaterialEnumEditor>(nameof(TransformType)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), EnumField(nameof(TransformSourceType)), EnumField(nameof(TransformType))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
    }
}

internal sealed class MaterialExpressionTransformPosition(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    public string TransformType
    {
        get => Editor<MaterialEnumEditor>(nameof(TransformType)).Value;
        set => Editor<MaterialEnumEditor>(nameof(TransformType)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), EnumField(nameof(TransformType))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Input");
    }
}

internal sealed class MaterialExpressionTwoSidedSign(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context);

internal sealed class MaterialExpressionWindDirectionAndSpeed(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context);

internal sealed class MaterialExpressionWorldNormal(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context);

internal sealed class MaterialExpressionWorldPosition(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context);
