using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// Curated reference of the HLSL globals, textures, constants, and helper functions in scope when
/// LE3 compiles a <c>MaterialExpressionCustom</c> body (spliced into <c>MaterialTemplate.usf</c>
/// at global scope after <c>Common.usf</c>).
/// </summary>
internal static class MaterialCustomShaderContext
{
    /// <param name="Error">Why the compiler would reject the input's type, or null</param>
    public sealed record InputInfo(string Name, string Type, bool IsConnected, string Error = null);

    public sealed record Entry(
        string Name,
        string Signature,
        string InsertText,
        string Summary,
        string Note = null)
    {
        public bool HasNote => !string.IsNullOrEmpty(Note);
    }

    public sealed record Group(string Title, IReadOnlyList<Entry> Entries);

    /// <summary>Marker line in <c>MaterialTemplate.usf</c> where <c>CustomExpressionN</c> functions are spliced.</summary>
    public const string MaterialTemplateSpliceMarker = "// Uniform material expressions.";

    private static readonly IReadOnlyList<Group> StaticGroups =
    [
        new("Scene Textures (Common.usf)", [
            new("SceneColorTexture", "Texture2D SceneColorTexture", "SceneColorTexture",
                "Scene color buffer (+ SceneColorTextureSampler). Supports .GetDimensions(w, h) and tex2D(SceneColorTexture, uv).",
                "Populated only in post-process (bUsedWithMaterialEffect) and translucent passes. Referencing it only in Custom HLSL does not auto-set bUsesSceneColor (there must be a SceneTexture node elsewhere in the graph for this to work)."),
            new("SceneDepthTexture", "Texture2D SceneDepthTexture", "SceneDepthTexture",
                "Scene depth buffer (+ SceneDepthTextureSampler). Prefer CalcSceneDepth(uv) for linear view-space depth."),
            new("LightAttenuationTexture", "Texture2D LightAttenuationTexture", "LightAttenuationTexture",
                "Screen-space light attenuation mask (+ LightAttenuationTextureSampler).")
        ]),
        new("Camera & Screen (Common.usf / MaterialTemplate.usf)", [
            new("ScreenPositionScaleBias", "float4 ScreenPositionScaleBias", "ScreenPositionScaleBias",
                "Converts clip-space XY to scene-texture UV: (ScreenPos.xy / ScreenPos.w) * xy + wz."),
            new("MinZ_MaxZRatio", "float4 MinZ_MaxZRatio", "MinZ_MaxZRatio",
                "Projection depth parameters used by ConvertFromDeviceZ to convert device Z to linear depth."),
            new("DynamicScale", "float4 DynamicScale", "DynamicScale",
                "Dynamic resolution UV scale factor in .xy."),
            new("CameraWorldPos", "float3 CameraWorldPos", "CameraWorldPos",
                "World-space camera position."),
            new("InvViewProjectionMatrix", "float4x4 InvViewProjectionMatrix", "InvViewProjectionMatrix",
                "Transform from post-projection space to world space."),
            new("ViewProjectionMatrix", "float4x4 ViewProjectionMatrix", "ViewProjectionMatrix",
                "Transform from world space to projection space.")
        ]),
        new("Object & World (MaterialTemplate.usf)", [
            new("ObjectWorldPositionAndRadius", "float4 ObjectWorldPositionAndRadius", "ObjectWorldPositionAndRadius",
                "Object world-space center in .xyz and bounding radius in .w."),
            new("ObjectOrientation", "float3 ObjectOrientation", "ObjectOrientation",
                "Object's local-space up vector in world space."),
            new("ObjectPostProjectionPosition", "float3 ObjectPostProjectionPosition", "ObjectPostProjectionPosition",
                "Object center in post-projection space."),
            new("ObjectNDCPosition", "float3 ObjectNDCPosition", "ObjectNDCPosition",
                "Object center in normalized device coordinates."),
            new("ObjectMacroUVScales", "float4 ObjectMacroUVScales", "ObjectMacroUVScales",
                "Per-object macro UV scale factors."),
            new("WindDirectionAndSpeed", "float4 WindDirectionAndSpeed", "WindDirectionAndSpeed",
                "World-space wind direction * strength in .xyz, speed in .w.")
        ]),
        new("Helpers & Macros (Common.usf)", [
            new("tex2D", "tex2D(tex, uv)", "tex2D(, )",
                "SM5 macro expanding to tex.Sample(tex##Sampler, uv) for global SAMPLER2D textures."),
            new("tex2Dlod", "tex2Dlod(tex, float4(uv, 0, mip))", "tex2Dlod(, float4(, 0, 0))",
                "Samples a global SAMPLER2D texture at an explicit mip level (.rg = UV, .w = mip)."),
            new("tex2Dsamp", "tex2Dsamp(tex, samp, uv)", "tex2Dsamp(, , )",
                "Samples a Texture2D with an explicit SamplerState."),
            new("CalcSceneColor", "float3 CalcSceneColor(float2 ScreenUV)", "CalcSceneColor()",
                "Samples RGB scene color from SceneColorTexture."),
            new("CalcFullSceneColor", "float4 CalcFullSceneColor(float2 ScreenUV)", "CalcFullSceneColor()",
                "Samples RGBA from SceneColorTexture."),
            new("CalcSceneDepth", "float CalcSceneDepth(float2 ScreenUV)", "CalcSceneDepth()",
                "Samples SceneDepthTexture and converts to linear view-space depth."),
            new("CalcSceneColorAndDepth", "float4 CalcSceneColorAndDepth(float2 ScreenUV)", "CalcSceneColorAndDepth()",
                "Returns float4(sceneRGB, linearDepth)."),
            new("ScreenAlignedUV", "float2 ScreenAlignedUV(float2 UV)", "ScreenAlignedUV()",
                "Maps a [0, 1] UV into the active view rectangle of the backbuffer."),
            new("ScreenAlignedPosition", "float4 ScreenAlignedPosition(float4 ScreenPosition)", "ScreenAlignedPosition()",
                "Converts clip-space ScreenPosition into aligned scene-texture UV (.xy) and NDC Z (.z)."),
            new("ConvertFromDeviceZ", "float ConvertFromDeviceZ(float DeviceZ)", "ConvertFromDeviceZ()",
                "Converts a raw depth-buffer Z value into linear view-space depth."),
            new("Square", "float Square(float A)", "Square()",
                "Returns A * A."),
            new("pow / pow_unclamped", "pow(x, y) / pow_unclamped(x, y)", "pow_unclamped(, )",
                "Common.usf remaps pow() to ClampedPow, pow(max(abs(x), 0.0001), y), to avoid NaNs: a negative base is mirrored, not clamped. Use pow_unclamped for raw HLSL pow."),
            new("BiasNormalMap", "float4 BiasNormalMap(float4 Normal)", "BiasNormalMap()",
                "Unpacks a [0, 1] tangent-space normal sample to [-1, 1]."),
            new("NormalCalcZ", "float4 NormalCalcZ(float4 Normal)", "NormalCalcZ()",
                "Reconstructs the Z component of a normal from its XY components."),
            new("SFXConvert_sRGB_Linear_Full", "float3 SFXConvert_sRGB_Linear_Full(float3)", "SFXConvert_sRGB_Linear_Full()",
                "Exact sRGB to linear conversion (also _Default = pow 2.2, _Cheap = x*x; float4 overloads available)."),
            new("SFXConvert_Linear_sRGB_Full", "float3 SFXConvert_Linear_sRGB_Full(float3)", "SFXConvert_Linear_sRGB_Full()",
                "Exact linear to sRGB conversion (also _Default = pow 1/2.2, _Cheap = sqrt; float4 overloads available).")
        ])
    ];

    /// <summary>
    /// Why <paramref name="name"/> can't name a Custom input, which becomes a parameter of the generated HLSL function: null if it can
    /// </summary>
    public static string InputNameError(string name)
    {
        if (name.Length == 0 || !(char.IsAsciiLetter(name[0]) || name[0] == '_') || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            return $"\"{name}\" isn't a valid HLSL name: use letters, digits and underscores, not starting with a digit.";
        return ReservedWords.Contains(name) ? $"\"{name}\" is an HLSL keyword or type: choose another name." : null;
    }

    //HLSL's keywords and reserved words (case-sensitive, as the compiler treats them), and its scalar, vector and matrix type names
    private static readonly FrozenSet<string> ReservedWords = new[]
    {
        "AppendStructuredBuffer", "asm", "asm_fragment", "BlendState", "break", "Buffer", "ByteAddressBuffer", "case", "cbuffer", "centroid",
        "class", "column_major", "compile", "compile_fragment", "CompileShader", "const", "continue", "ComputeShader", "ConsumeStructuredBuffer",
        "default", "DepthStencilState", "DepthStencilView", "discard", "do", "DomainShader", "else", "export", "extern", "false", "for",
        "fxgroup", "GeometryShader", "groupshared", "Hullshader", "if", "in", "inline", "inout", "InputPatch", "interface", "line", "lineadj",
        "linear", "LineStream", "matrix", "namespace", "nointerpolation", "noperspective", "NULL", "out", "OutputPatch", "packoffset", "pass",
        "pixelfragment", "PixelShader", "point", "PointStream", "precise", "RasterizerState", "RenderTargetView", "return", "register",
        "row_major", "RWBuffer", "RWByteAddressBuffer", "RWStructuredBuffer", "RWTexture1D", "RWTexture1DArray", "RWTexture2D",
        "RWTexture2DArray", "RWTexture3D", "sample", "sampler", "sampler1D", "sampler2D", "sampler3D", "samplerCUBE", "sampler_state",
        "SamplerState", "SamplerComparisonState", "shared", "snorm", "stateblock", "stateblock_state", "static", "string", "struct", "switch",
        "StructuredBuffer", "tbuffer", "technique", "technique10", "technique11", "texture", "texture1D", "texture2D", "texture3D",
        "textureCUBE", "Texture1D", "Texture1DArray", "Texture2D", "Texture2DArray", "Texture2DMS", "Texture2DMSArray", "Texture3D",
        "TextureCube", "TextureCubeArray", "true", "typedef", "triangle", "triangleadj", "TriangleStream", "uniform", "unorm", "unsigned",
        "vector", "vertexfragment", "VertexShader", "void", "volatile", "while",
        "auto", "catch", "char", "const_cast", "delete", "dynamic_cast", "enum", "explicit", "friend", "goto", "long", "mutable", "new",
        "operator", "private", "protected", "public", "reinterpret_cast", "short", "signed", "sizeof", "static_cast", "template", "this",
        "throw", "try", "typename", "union", "using", "virtual"
    }.Concat(
        from type in new[] { "bool", "int", "uint", "dword", "half", "float", "double", "min16float", "min10float", "min16int", "min12int", "min16uint" }
        from suffix in new[] { "", "1", "2", "3", "4", "1x1", "1x2", "1x3", "1x4", "2x1", "2x2", "2x3", "2x4", "3x1", "3x2", "3x3", "3x4",
            "4x1", "4x2", "4x3", "4x4" }
        select type + suffix).ToFrozenSet(StringComparer.Ordinal);

    public static IReadOnlyList<Group> BuildGroups(IReadOnlyList<InputInfo> inputs)
    {
        var groups = new List<Group>(StaticGroups.Count + 1);
        if (inputs is { Count: > 0 })
        {
            var inputEntries = new List<Entry>(inputs.Count);
            foreach (var input in inputs)
            {
                string summary = input.Error ?? (input.IsConnected
                    ? "Wired input parameter passed into this CustomExpression."
                    : "Unwired input pin — connect an expression before compiling.");
                inputEntries.Add(new Entry(input.Name, $"{input.Type} {input.Name}", input.Name, summary));
            }
            groups.Add(new Group("This Node's Inputs", inputEntries));
        }
        groups.AddRange(StaticGroups);
        return groups;
    }

    public static IReadOnlyList<Group> FilterGroups(IReadOnlyList<Group> groups, string query)
    {
        if (groups == null || groups.Count == 0) return [];
        string trimmed = query?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return groups;

        var filtered = new List<Group>();
        foreach (var group in groups)
        {
            bool groupMatches = group.Title.Contains(trimmed, StringComparison.OrdinalIgnoreCase);
            var matching = groupMatches
                ? group.Entries
                : group.Entries.Where(entry => Matches(entry, trimmed)).ToList();
            if (matching.Count > 0)
                filtered.Add(new Group(group.Title, matching));
        }
        return filtered;
    }

    private static bool Matches(Entry entry, string query) =>
        entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
        || entry.Signature.Contains(query, StringComparison.OrdinalIgnoreCase)
        || entry.Summary.Contains(query, StringComparison.OrdinalIgnoreCase)
        || (entry.Note?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);

    public static string ReadShaderSource(string shaderDirectory, string fileName)
    {
        if (string.IsNullOrWhiteSpace(shaderDirectory) || string.IsNullOrWhiteSpace(fileName)) return null;
        string path = Path.Combine(shaderDirectory, fileName);
        try { return File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"// {path} couldn't be read: {e.Message}";
        }
    }

    /// <summary>1-based line number of <see cref="MaterialTemplateSpliceMarker"/>, or 1 if not found.</summary>
    public static int FindMaterialTemplateSpliceLine(string materialTemplateText)
    {
        if (string.IsNullOrEmpty(materialTemplateText)) return 1;
        int line = 1;
        using var reader = new StringReader(materialTemplateText);
        while (reader.ReadLine() is { } text)
        {
            if (text.Contains(MaterialTemplateSpliceMarker, StringComparison.Ordinal))
                return line;
            line++;
        }
        return 1;
    }
}
