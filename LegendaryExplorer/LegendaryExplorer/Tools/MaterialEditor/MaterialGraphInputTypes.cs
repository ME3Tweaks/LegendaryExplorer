using System;
using System.Collections.Generic;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// Infers, from the draft graph without compiling, the HLSL parameter type <c>LE3MaterialShaderCompiler</c> gives a wired
/// <c>MaterialExpressionCustom</c> input: <c>float</c>–<c>float4</c> or <c>sampler2D</c>. A cube texture, which the compiler rejects, comes with
/// its error. It follows the compiler's typing of each expression: native types (an explicit float1 doesn't broadcast to a vector the way a
/// plain float does), and whether a value is uniform or computed per pixel, which some expressions type differently. An expression it
/// doesn't cover, or one the compiler would reject, is "?".
/// </summary>
internal static class MaterialGraphInputTypes
{
    //the compiler's native numeric types (its CodeValue.NativeNumericType): a plain float broadcasts, an explicit float1 doesn't
    private const int Float = 0xF;
    private const int Float1 = 1;
    private const int Float2 = 2;
    private const int Float3 = 4;
    private const int Float4 = 8;
    private const int Sampler2D = -2;
    private const int TextureCube = -3;

    /// <summary>
    /// A value's type: its native type, and whether it's uniform (a constant or parameter, or folded from them: the compiler's
    /// non-<c>PerPixel</c> values) rather than computed per pixel
    /// </summary>
    private readonly record struct Value(int Native, bool Uniform = false)
    {
        public int Width => Native switch { Float2 => 2, Float3 => 3, Float4 => 4, _ => 1 };
        public bool IsNumeric => Native is Float or Float1 or Float2 or Float3 or Float4;
    }

    private static readonly Value UniformFloat = new(Float, true);

    /// <summary>A Custom input's HLSL type, and why the compiler would reject it (null if it wouldn't)</summary>
    internal readonly record struct HlslType(string Name, string Error = null);

    internal static HlslType InferHlslType(MaterialGraphDocument.State draft, MaterialGraphDocument.Input input,
        Func<MaterialGraphDocument.Node, int, IEntry> resolveReference = null)
    {
        if (draft == null || input == null || input.Source == 0) return new("?");
        return new Inference(draft, resolveReference).Input(input.Source, input.OutputIndex, input.IsMasked, input.Mask)?.Native switch
        {
            Sampler2D => new("sampler2D"),
            //(LE3MaterialShaderCompiler's CompileCustom)
            TextureCube => new("textureCube", "A cube texture can't be a Custom input: the compiler rejects it."),
            var native => new(NumericName(native))
        };
    }

    /// <summary>The HLSL type a Custom node returns, from its <c>OutputType</c> (unset is the class default, float3): "?" for one the compiler rejects</summary>
    internal static string CustomOutputHlslType(PropertyCollection properties) => NumericName(CustomOutput(properties)?.Native);

    //(CompileCustom: a byte is the enum's index, anything past float4 being float)
    private static Value? CustomOutput(PropertyCollection properties) => properties.GetProp<Property>("OutputType") switch
    {
        null => new(Float3),
        ByteProperty { Value: 1 } => new(Float2),
        ByteProperty { Value: 2 } => new(Float3),
        ByteProperty { Value: 3 } => new(Float4),
        ByteProperty => new(Float1),
        EnumProperty { Value.Number: 0, Value.Name: "CMOT_Float1" or "CMOT_MAX" } => new(Float1),
        EnumProperty { Value.Number: 0, Value.Name: "CMOT_Float2" } => new(Float2),
        EnumProperty { Value.Number: 0, Value.Name: "CMOT_Float3" } => new(Float3),
        EnumProperty { Value.Number: 0, Value.Name: "CMOT_Float4" } => new(Float4),
        _ => null
    };

    private static string NumericName(int? native) => native switch
    {
        Float or Float1 => "float",
        Float2 => "float2",
        Float3 => "float3",
        Float4 => "float4",
        _ => "?"
    };

    /// <summary>
    /// One inference over the draft: each node's type is worked out once, as the compiler caches each expression it compiles,
    /// so a node feeding many inputs isn't revisited along every path to it
    /// </summary>
    private sealed class Inference(MaterialGraphDocument.State draft, Func<MaterialGraphDocument.Node, int, IEntry> resolveReference)
    {
        private readonly Dictionary<int, MaterialGraphDocument.Node> byId = draft.Nodes.ToDictionary(n => n.Id);
        private readonly Dictionary<int, Value?> nodeTypes = [];
        private readonly HashSet<int> visiting = [];

        /// <summary>The type an input receives from output <paramref name="outputIndex"/> of node <paramref name="sourceId"/>, masked if <paramref name="masked"/></summary>
        internal Value? Input(int sourceId, int outputIndex, bool masked, int mask)
        {
            if (!byId.TryGetValue(sourceId, out var node)) return null;
            Value? value = Node(node);
            if (!masked)
                //(a channel output is selected by its mask: one without is a compile error)
                return outputIndex == 0 ? value : null;
            //(a texture can't be masked)
            return value is { IsNumeric: true } v ? Masked(v, (mask & 1) != 0, (mask & 2) != 0, (mask & 4) != 0, (mask & 8) != 0) : null;
        }

        private Value? Node(MaterialGraphDocument.Node node)
        {
            if (nodeTypes.TryGetValue(node.Id, out var known)) return known;
            if (!visiting.Add(node.Id)) return null;
            Value? type = Infer(node);
            visiting.Remove(node.Id);
            nodeTypes[node.Id] = type;
            return type;
        }

        //what a pin receives, textures included: null when it's unwired or invalid
        private Value? Wire(MaterialGraphDocument.Node node, string pinName)
        {
            var prop = node.Properties.GetProp<StructProperty>(pinName);
            if (prop == null) return null;
            var input = new MaterialGraphDocument.Input(node, pinName, pinName, prop.StructType, prop);
            return input.Source == 0 ? null : Input(input.Source, input.OutputIndex, input.IsMasked, input.Mask);
        }

        //a numeric pin's type: null when it's unwired, a texture, or invalid
        private Value? Pin(MaterialGraphDocument.Node node, string pinName) => Wire(node, pinName) is { IsNumeric: true } value ? value : null;

        private Value? Infer(MaterialGraphDocument.Node node)
        {
            switch (node.ClassName)
            {
                case "MaterialExpressionCustomTexture":
                {
                    int texRef = node.Properties.GetProp<ObjectProperty>("Texture")?.Value ?? 0;
                    IEntry entry = texRef != 0 ? resolveReference?.Invoke(node, texRef) : null;
                    if (entry == null) return null;
                    if (entry.IsA("TextureCube")) return new(TextureCube);
                    return entry.IsA("Texture2D") || entry.IsA("TextureRenderTarget2D") || entry.IsA("TextureMovie") ? new(Sampler2D) : null;
                }

                // Uniform constants and parameters
                case "MaterialExpressionConstant":
                case "MaterialExpressionScalarParameter":
                case "MaterialExpressionTime":
                    return UniformFloat;
                case "MaterialExpressionConstant2Vector":
                    return new(Float2, true);
                case "MaterialExpressionConstant3Vector":
                    return new(Float3, true);
                case "MaterialExpressionConstant4Vector":
                case "MaterialExpressionVectorParameter":
                    return new(Float4, true);

                // Plain float
                case "MaterialExpressionFresnel":
                case "MaterialExpressionAntialiasedTextureMask":
                case "MaterialExpressionObjectRadius":
                case "MaterialExpressionTwoSidedSign":
                    return new(Float);

                // Explicit float1
                case "MaterialExpressionPixelDepth":
                case "MaterialExpressionSceneDepth":
                case "MaterialExpressionDestDepth":
                case "MaterialExpressionDepthBiasedAlpha":
                case "MaterialExpressionPerInstanceRandom":
                case "MaterialExpressionOcclusionPercentage":
                case "MaterialExpressionLensFlareIntensity":
                case "MaterialExpressionLensFlareOcclusion":
                case "MaterialExpressionLensFlareRadialDistance":
                case "MaterialExpressionLensFlareRayDistance":
                case "MaterialExpressionLensFlareSourceDistance":
                    return new(Float1);

                // Fixed float2
                case "MaterialExpressionTextureCoordinate":
                case "MaterialExpressionLightmapUVs":
                case "MaterialExpressionParticleMacroUV":
                    return new(Float2);

                // Fixed float3
                case "MaterialExpressionWorldPosition":
                case "MaterialExpressionWorldNormal":
                case "MaterialExpressionReflectionVector":
                case "MaterialExpressionCameraVector":
                case "MaterialExpressionCameraWorldPosition":
                case "MaterialExpressionObjectOrientation":
                case "MaterialExpressionObjectWorldPosition":
                case "MaterialExpressionFoliageImpulseDirection":
                case "MaterialExpressionLightVector":
                case "MaterialExpressionFluidNormal":
                    return new(Float3);

                // Fixed float4 (channel pins supply Mask for RGB/R/G/B/A)
                case "MaterialExpressionVertexColor":
                case "MaterialExpressionMeshEmitterVertexColor":
                case "MaterialExpressionDynamicParameter":
                case "MaterialExpressionMeshEmitterDynamicParameter":
                case "MaterialExpressionScreenPosition":
                case "MaterialExpressionSceneTexture":
                case "MaterialExpressionDestColor":
                case "MaterialExpressionDepthBiasedBlend":
                case "MaterialExpressionDepthBiasBlend":
                case "MaterialExpressionFoliageNormalizedRotationAxisAndAngle":
                case "MaterialExpressionWindDirectionAndSpeed":
                case "MaterialExpressionTextureSample":
                case "MaterialExpressionTextureSampleParameter":
                case "MaterialExpressionTextureSampleParameter2D":
                case "MaterialExpressionTextureSampleParameterCube":
                case "MaterialExpressionTextureSampleParameterNormal":
                case "MaterialExpressionTextureSampleParameterMovie":
                case "MaterialExpressionTextureSampleParameterSubUV":
                case "MaterialExpressionTextureSampleParameterMeshSubUV":
                case "MaterialExpressionTextureSampleParameterMeshSubUVBlend":
                case "MaterialExpressionFlipBookSample":
                case "MaterialExpressionFontSample":
                case "MaterialExpressionFontSampleParameter":
                case "MaterialExpressionParticleSubUV":
                case "MaterialExpressionMeshSubUV":
                case "MaterialExpressionMeshSubUVBlend":
                    return new(Float4);

                //a vector, which must be a float3, from one space to another
                case "MaterialExpressionTransform":
                    return Pin(node, "Input")?.Width == 3 ? new(Float3) : null;

                //the position, which must be a float4, multiplied by a matrix
                case "MaterialExpressionTransformPosition":
                    return Pin(node, "Input")?.Width == 4 ? new(Float4) : null;

                case "MaterialExpressionCustom":
                    return CustomOutput(node.Properties);

                // Unary functions keep their input's width
                case "MaterialExpressionAbs":
                case "MaterialExpressionFloor":
                case "MaterialExpressionCeil":
                case "MaterialExpressionFrac":
                case "MaterialExpressionSquareRoot":
                    return Unary(Pin(node, "Input"));

                //a uniform sine is a scalar whatever its input; a per-pixel one keeps the input's width
                case "MaterialExpressionSine":
                case "MaterialExpressionCosine":
                    return Trig(Pin(node, "Input"));

                case "MaterialExpressionOneMinus":
                    return Arithmetic(UniformFloat, Pin(node, "Input"));

                case "MaterialExpressionConstantBiasScale":
                    return Arithmetic(Arithmetic(UniformFloat, Pin(node, "Input")), UniformFloat);

                case "MaterialExpressionConstantClamp":
                    return Pin(node, "Input") is { } constantClamped ? Clamp(constantClamped, [UniformFloat, UniformFloat]) : null;

                //the bounds are optional, and each a scalar or the input's width
                case "MaterialExpressionClamp":
                {
                    if (Pin(node, "Input") is not { } clamped) return null;
                    var bounds = new List<Value>(2);
                    foreach (string bound in new[] { "Min", "Max" })
                    {
                        if (!IsWired(node, bound)) continue;
                        if (Pin(node, bound) is not { } value) return null;
                        bounds.Add(value);
                    }
                    return bounds.Count == 0 ? clamped : Clamp(clamped, bounds);
                }

                //x / length(x): the input's type
                case "MaterialExpressionNormalize":
                    return Pin(node, "VectorInput");

                //the base's width, per pixel
                case "MaterialExpressionPower":
                    return Pin(node, "Base") is { } powerBase && Pin(node, "Exponent") is not null ? new(OfWidth(powerBase.Width)) : null;

                //(an unwired input of these is a compile error, so it has no type: Pin gives null)
                case "MaterialExpressionAdd":
                case "MaterialExpressionSubtract":
                case "MaterialExpressionMultiply":
                case "MaterialExpressionDivide":
                    return Arithmetic(Pin(node, "A"), Pin(node, "B"));

                //A's width: B must be a scalar or the same width
                case "MaterialExpressionFmod":
                {
                    if (Pin(node, "A") is not { } a || Pin(node, "B") is not { } b) return null;
                    return a.Width == b.Width || a.Width == 1 || b.Width == 1 ? new(OfWidth(a.Width), a.Uniform && b.Uniform) : null;
                }

                case "MaterialExpressionLinearInterpolate":
                    return Lerp(Pin(node, "A"), Pin(node, "B"), Pin(node, "Alpha"));

                //A and B must be plain floats; the result promotes AEqualsB with ALessThanB, then AGreaterThanB with that
                case "MaterialExpressionIf":
                    if (Pin(node, "A")?.Native != Float || Pin(node, "B")?.Native != Float) return null;
                    return IfType(Pin(node, "AGreaterThanB"), IfType(Pin(node, "AEqualsB"), Pin(node, "ALessThanB")));

                case "MaterialExpressionAppendVector":
                {
                    if (Pin(node, "A") is not { } a || Pin(node, "B") is not { } b) return null;
                    int width = a.Width + b.Width;
                    return width <= 4 ? new(OfWidth(width), a.Uniform && b.Uniform) : null;
                }

                case "MaterialExpressionDotProduct":
                    return Dot(Pin(node, "A"), Pin(node, "B"));

                //A and B each a scalar or a float3
                case "MaterialExpressionCrossProduct":
                    return Pin(node, "A")?.Width is 1 or 3 && Pin(node, "B")?.Width is 1 or 3 ? new(Float3) : null;

                //sqrt(dot(A - B, A - B)), and SphereMask's falloff from it
                case "MaterialExpressionDistance":
                case "MaterialExpressionSphereMask":
                    return Arithmetic(Pin(node, "A"), Pin(node, "B")) is { } delta ? new(Float, delta.Uniform) : null;

                case "MaterialExpressionComponentMask":
                    return Pin(node, "Input") is { } masked ? Masked(masked, Flag(node, "R"), Flag(node, "G"), Flag(node, "B"), Flag(node, "A")) : null;

                case "MaterialExpressionStaticComponentMaskParameter":
                    return Pin(node, "Input") is { } staticMasked
                        ? Masked(staticMasked, Flag(node, "DefaultR"), Flag(node, "DefaultG"), Flag(node, "DefaultB"), Flag(node, "DefaultA"))
                        : null;

                //the selected input as it is, a texture included
                case "MaterialExpressionStaticSwitchParameter":
                    return Wire(node, Flag(node, "DefaultValue") ? "A" : "B");

                //an offset of (time × speed) in each of two channels, plus the coordinate
                case "MaterialExpressionPanner":
                {
                    if (Arithmetic(Time(node), UniformFloat) is not { } product || product.Width * 2 > 4) return null;
                    return Arithmetic(new Value(OfWidth(product.Width * 2), product.Uniform), Coordinate(node));
                }

                //the angle (time × speed) must give a scalar sine, for the float2 rotation rows; a float3 coordinate keeps its third channel,
                //and any other is offset from a float2 centre
                case "MaterialExpressionRotator":
                {
                    if (Trig(Arithmetic(Time(node), UniformFloat))?.Width != 1) return null;
                    Value? coordinate = Coordinate(node);
                    if (coordinate?.Width == 3) return new(Float3);
                    return Arithmetic(coordinate, new Value(Float2, true)) is not null ? new(Float2) : null;
                }

                //the grey dot product with float3 weights (a per-pixel color must be a scalar or float3), or lerp(color, grey, percent) with a percent
                case "MaterialExpressionDesaturation":
                {
                    if (Pin(node, "Input") is not { } color || Dot(color, new Value(Float3, true)) is not { } grey) return null;
                    return IsWired(node, "Percent") ? Lerp(color, grey, Pin(node, "Percent")) : grey;
                }

                //the height, as a scalar, scales the camera vector's xy, offsetting the coordinate
                case "MaterialExpressionBumpOffset":
                {
                    if (Pin(node, "Height") is not { } height) return null;
                    //(cast to an explicit float1 unless it's a scalar already)
                    if ((height.Native & Float1) == 0) height = new(Float1);
                    var offset = Arithmetic(Arithmetic(UniformFloat, height), UniformFloat);
                    return Arithmetic(Arithmetic(new Value(Float2), offset), Coordinate(node));
                }

                //each input is coerced: only a plain float or the exact type can be
                case "MaterialExpressionRotateAboutAxis":
                    return Pin(node, "NormalizedRotationAxisAndAngle") is { } axis && (axis.Native & Float4) != 0 &&
                        Pin(node, "PositionOnAxis") is { } pivot && (pivot.Native & Float3) != 0 &&
                        Pin(node, "Position") is { } position && (position.Native & Float3) != 0
                        ? new(Float3) : null;

                case "MaterialExpressionDeriveNormalZ":
                    return Pin(node, "InXY") is not null ? new(Float3) : null;

                //the realtime input; the Lightmass one must be wired too
                case "MaterialExpressionLightmassReplace":
                    return Pin(node, "Lightmass") is not null ? Pin(node, "Realtime") : null;

                // Direct UMaterialExpression* link cast to the selected base material property's width (MaterialShaderCompiler)
                case "BioMaterialExpressionEffectMatBaseProperty":
                    return BioEffectMatBaseProperty(node);

                default:
                    return null;
            }
        }

        private Value? BioEffectMatBaseProperty(MaterialGraphDocument.Node node)
        {
            int propertyId = node.Properties.GetProp<Property>("BaseProperty") switch
            {
                null => 0,
                ByteProperty raw => raw.Value,
                EnumProperty named when named.Value.Number == 0 => named.Value.Name switch
                {
                    "MP_EmissiveColor" => 0, "MP_Opacity" => 1, "MP_OpacityMask" => 2,
                    "MP_Distortion" => 3, "MP_TwoSidedLightingMask" => 4, "MP_DiffuseColor" => 5,
                    "MP_DiffusePower" => 6, "MP_SpecularColor" => 7, "MP_SpecularPower" => 8,
                    "MP_Normal" => 9, "MP_CustomLighting" => 10, "MP_CustomLightingDiffuse" => 11,
                    "MP_AnisotropicDirection" => 12, "MP_WorldPositionOffset" => 13,
                    "MP_TMissionMask" => 14, "MP_TMissionColor" => 15,
                    "MP_CustomSkylightDiffuse" => 16, "MP_WrapLightingCoefficients" => 17,
                    "MP_MAX" => 18, _ => -1
                },
                _ => -1
            };
            if (propertyId < 0) return null;
            var authoredInput = node.Properties.GetProp<Property>("Input");
            if (authoredInput != null && authoredInput is not ObjectProperty) return null;
            int source = (authoredInput as ObjectProperty)?.Value ?? 0;
            if (source == 0)
            {
                return propertyId switch
                {
                    0 or 4 or 5 or 7 or 9 or 10 or 15 => new(Float3, true),
                    3 => new(Float2, true),
                    _ => UniformFloat
                };
            }
            if (Input(source, 0, masked: false, mask: 0) is not { IsNumeric: true } input) return null;
            int? target = propertyId switch
            {
                0 or 4 or 5 or 7 or 9 or 10 or 15 => Float3,
                1 or 2 or 8 or 14 => Float1,
                3 => Float2,
                _ => null
            };
            if (target is not { } targetNative) return null;
            // Matches MaterialShaderCompiler.ForceCastAccessed / ForceCastDefault: compatible types (including plain Float 0xF) pass through unchanged
            return new((input.Native & targetNative) != 0 ? input.Native : targetNative);
        }

        //a Panner's or Rotator's time: the game time when unwired
        private Value? Time(MaterialGraphDocument.Node node) => IsWired(node, "Time") ? Pin(node, "Time") : UniformFloat;

        //a coordinate: texture coordinate 0 when unwired
        private Value? Coordinate(MaterialGraphDocument.Node node) => IsWired(node, "Coordinate") ? Pin(node, "Coordinate") : new Value(Float2);
    }

    private static int OfWidth(int width) => width == 1 ? Float : 1 << (width - 1);

    //the compiler's ArithmeticResultType: equal widths, or a scalar broadcast to the other's
    private static int? ArithmeticWidth(Value a, Value b) =>
        a.Width == b.Width || b.Width == 1 ? a.Width : a.Width == 1 ? b.Width : null;

    //a + b: an explicit float1 only combines with a type sharing its native bit. A folded uniform result has its width's plain type;
    //a per-pixel one the non-plain operand's
    private static Value? Arithmetic(Value? a, Value? b)
    {
        if (a is not { IsNumeric: true } left || b is not { IsNumeric: true } right) return null;
        if ((left.Native & right.Native) == 0 && (left.Native == Float1 || right.Native == Float1)) return null;
        if (ArithmeticWidth(left, right) is not { } width) return null;
        return left.Uniform && right.Uniform ? new(OfWidth(width), true) : new(left.Native == Float ? right.Native : left.Native);
    }

    //CompileUnary: a per-pixel result keeps the input's type, a folded one is its width's plain type
    private static Value? Unary(Value? x) => x is { } value ? value.Uniform ? new(OfWidth(value.Width), true) : value : null;

    //CompileTrig: a folded sine is a plain scalar whatever the input's width
    private static Value? Trig(Value? x) => x is { } value ? value.Uniform ? UniformFloat : new(OfWidth(value.Width)) : null;

    //CompileClamp: each bound a scalar or the input's width
    private static Value? Clamp(Value x, IReadOnlyList<Value> bounds)
    {
        if (bounds.Any(bound => x.Width != 1 && bound.Width != 1 && bound.Width != x.Width)) return null;
        return x.Uniform && bounds.All(bound => bound.Uniform) ? new(OfWidth(x.Width), true) : new(x.Native);
    }

    //CompileDot: only a per-pixel dot product checks its widths (equal, or a scalar)
    private static Value? Dot(Value? a, Value? b)
    {
        if (a is not { } left || b is not { } right) return null;
        bool uniform = left.Uniform && right.Uniform;
        if (!uniform && left.Width != right.Width && left.Width != 1 && right.Width != 1) return null;
        return new(Float, uniform);
    }

    //lerp(a, b, alpha): a and b combine by width; alpha must be a scalar or the result's width
    private static Value? Lerp(Value? a, Value? b, Value? alpha)
    {
        if (a is not { } left || b is not { } right || alpha is not { } weight || ArithmeticWidth(left, right) is not { } width) return null;
        return weight.Width == 1 || weight.Width == width ? new(OfWidth(width)) : null;
    }

    //the compiler's IfArithmeticType
    private static Value? IfType(Value? left, Value? right) =>
        left is { } l && right is { } r && (l.Native & r.Native) != 0 ? new(l.Native == Float ? r.Native : l.Native) : null;

    //a component mask: a vector needs each masked channel; the result is plain, per pixel
    private static Value? Masked(Value value, bool r, bool g, bool b, bool a)
    {
        int count = (r ? 1 : 0) + (g ? 1 : 0) + (b ? 1 : 0) + (a ? 1 : 0);
        int width = value.Width;
        if (count == 0 || width > 1 && (g && width < 2 || b && width < 3 || a && width < 4)) return null;
        return new(OfWidth(count));
    }

    private static bool IsWired(MaterialGraphDocument.Node node, string pinName) =>
        node.Properties.GetProp<StructProperty>(pinName)?.GetProp<ObjectProperty>("Expression")?.Value is not (null or 0);

    private static bool Flag(MaterialGraphDocument.Node node, string name) =>
        node.Properties.GetProp<Property>(name) is BoolProperty { Value: true } or IntProperty { Value: not 0 };
}
