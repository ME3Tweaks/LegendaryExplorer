using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Shaders;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.BinaryConverters.Shaders;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static LegendaryExplorerCore.Shaders.MaterialShaderCompiler;

namespace LegendaryExplorerCore.Tests;

[TestClass]
public class LE2MaterialShaderCompilerTests
{
    private const string MinimalTemplate =
        "%u\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n#line %u\n";

    private static StructProperty Input(string name, ExportEntry expression, params string[] masks)
    {
        var props = new PropertyCollection { new ObjectProperty(expression.UIndex, "Expression") };
        if (masks.Length > 0)
        {
            props.Add(new IntProperty(1, "Mask"));
            foreach (string m in masks) props.Add(new IntProperty(1, m));
        }
        return new StructProperty("ExpressionInput", props, name);
    }

    [TestMethod]
    public void UnpackedScalarUniformsInHlslAndParameterBinder()
    {
        GlobalTest.Init();
        using var package = MEPackageHandler.CreateMemoryEmptyPackage("LE2UnpackedScalars.pcc", MEGame.LE2);
        var material = package.CreateExport("Mat", "Material", indexed: false);
        var s0 = package.CreateExport("S0", "MaterialExpressionScalarParameter", material, indexed: false);
        s0.WriteProperty(new NameProperty("Alpha0", "ParameterName"));
        s0.WriteProperty(new FloatProperty(0.25f, "DefaultValue"));
        var s1 = package.CreateExport("S1", "MaterialExpressionScalarParameter", material, indexed: false);
        s1.WriteProperty(new NameProperty("Alpha1", "ParameterName"));
        s1.WriteProperty(new FloatProperty(0.75f, "DefaultValue"));
        var wpo = package.CreateExport("WpoScalar", "MaterialExpressionScalarParameter", material, indexed: false);
        wpo.WriteProperty(new NameProperty("VertexOffset", "ParameterName"));
        var v0 = package.CreateExport("V0", "MaterialExpressionVectorParameter", material, indexed: false);
        v0.WriteProperty(new NameProperty("Tint", "ParameterName"));

        material.WriteProperty(Input("EmissiveColor", v0, "MaskR", "MaskG", "MaskB"));
        material.WriteProperty(Input("Opacity", s0));
        material.WriteProperty(Input("SpecularPower", s1));
        material.WriteProperty(Input("WorldPositionOffset", wpo));
        material.WriteProperty(new ArrayProperty<ObjectProperty>([new(s0.UIndex), new(s1.UIndex), new(wpo.UIndex), new(v0.UIndex)], "Expressions"));

        var result = new MaterialShaderCompiler(material).TranslateMaterialHlsl(MinimalTemplate);
        Assert.IsTrue(result.Success, string.Join("; ", result.Errors));

        // LE2 declares individual unpacked float UniformPixelScalar_i / UniformVertexScalar_i (no float4 UniformPixelScalars_i).
        StringAssert.Contains(result.MaterialHlsl, "float UniformPixelScalar_0;");
        StringAssert.Contains(result.MaterialHlsl, "float UniformPixelScalar_1;");
        StringAssert.Contains(result.MaterialHlsl, "float UniformVertexScalar_0;");
        Assert.DoesNotContain("UniformPixelScalars_", result.MaterialHlsl);
        Assert.DoesNotContain("UniformVertexScalars_", result.MaterialHlsl);
        StringAssert.Contains(result.PropertyCode["SpecularPower"], "UniformPixelScalar_0");
        StringAssert.Contains(result.PropertyCode["Opacity"], "UniformPixelScalar_1");
        StringAssert.Contains(result.PropertyCode["WorldPositionOffset"], "UniformVertexScalar_0");

        // Bind pixel parameters: 4-byte scalar stride, 16-byte vector stride, vector start index = scalar count.
        var pixelBinder = new ShaderParameterBinder([
            new ShaderParameterBinding("UniformPixelScalar_0", ShaderParameterBindingKind.Constant, 0, 0, 4, ushort.MaxValue),
            new ShaderParameterBinding("UniformPixelScalar_1", ShaderParameterBindingKind.Constant, 0, 4, 4, ushort.MaxValue),
            new ShaderParameterBinding("UniformPixelVector_0", ShaderParameterBindingKind.Constant, 0, 16, 16, ushort.MaxValue),
        ]);
        var pixelParams = pixelBinder.BindMaterialPixelParameters(result);
        Assert.HasCount(2, pixelParams.UniformPixelScalarShaderParameters);
        Assert.HasCount(1, pixelParams.UniformPixelVectorShaderParameters);
        Assert.IsTrue(pixelParams.HasContiguousPixelScalarParameters);
        Assert.IsTrue(pixelParams.HasContiguousPixelVectorParameters);
        Assert.AreEqual(2, pixelParams.LE1LE2UniformPixelVectorStartIndex);

        // Verify LE2 serialization round-trips the trailing validity flags and vector start index.
        using var ms = new MemoryStream();
        var writer = new SerializingContainer(ms, package, isLoading: false);
        pixelParams.Serialize(writer);
        ms.Position = 0;
        var reader = new SerializingContainer(ms, package, isLoading: true);
        var roundTripped = new FMaterialPixelShaderParameters();
        roundTripped.Serialize(reader);
        Assert.IsTrue(roundTripped.HasContiguousPixelScalarParameters);
        Assert.IsTrue(roundTripped.HasContiguousPixelVectorParameters);
        Assert.AreEqual(2, roundTripped.LE1LE2UniformPixelVectorStartIndex);

        // Non-contiguous 16-byte scalar spacing must mark LE2 scalars invalid (4-byte stride expected),
        // while no vectors sets LE1LE2UniformPixelVectorStartIndex = -1.
        var gapped = new FMaterialPixelShaderParameters
        {
            UniformPixelScalarShaderParameters =
            [
                new TUniformParameter<FShaderParameter> { Index = 0, Param = new FShaderParameter { BufferIndex = 0, BaseIndex = 0, NumBytes = 4 } },
                new TUniformParameter<FShaderParameter> { Index = 1, Param = new FShaderParameter { BufferIndex = 0, BaseIndex = 16, NumBytes = 4 } }
            ],
            UniformPixelVectorShaderParameters = []
        };
        gapped.RecomputeUniformParameterValidity(MEGame.LE2);
        Assert.IsFalse(gapped.HasContiguousPixelScalarParameters);
        Assert.AreEqual(-1, gapped.LE1LE2UniformPixelVectorStartIndex);

        // Vertex unpacked scalar binding.
        var vertexBinder = new ShaderParameterBinder([
            new ShaderParameterBinding("UniformVertexScalar_0", ShaderParameterBindingKind.Constant, 0, 0, 4, ushort.MaxValue)
        ]);
        var vertexParams = vertexBinder.BindMaterialVertexParameters(result);
        Assert.HasCount(1, vertexParams.UniformVertexScalarShaderParameters);
        Assert.AreEqual((ushort)4, vertexParams.UniformVertexScalarShaderParameters[0].Param.NumBytes);
    }

    [TestMethod]
    public void AntialiasedTextureMaskEmitsFourArgumentsOnLE2()
    {
        GlobalTest.Init();
        using var package = MEPackageHandler.CreateMemoryEmptyPackage("LE2AATM.pcc", MEGame.LE2);
        var material = package.CreateExport("Mat", "Material", indexed: false);
        var texture = package.CreateExport("MaskTex", "Texture2D", indexed: false);
        var node = package.CreateExport("AATM", "MaterialExpressionAntialiasedTextureMask", material, indexed: false);
        node.WriteProperty(new ObjectProperty(texture.UIndex, "Texture"));
        node.WriteProperty(new FloatProperty(0.5f, "Threshold"));
        node.WriteProperty(new EnumProperty("TCC_Alpha", "ETextureColorChannel", MEGame.LE2, "Channel"));
        material.WriteProperty(Input("Opacity", node));
        material.WriteProperty(new ArrayProperty<ObjectProperty>([new(node.UIndex)], "Expressions"));

        var result = new MaterialShaderCompiler(material, getTextureMetadata: _ => new(TextureDimension.Texture2D))
            .TranslateMaterialHlsl(MinimalTemplate);
        Assert.IsTrue(result.Success, string.Join("; ", result.Errors));
        Assert.AreEqual(
            "\tfloat2 Local0 = Parameters.TexCoords[0].xy;\r\n\tfloat Local1 = AntialiasedTextureMask(Texture2D_0,Local0,float(0.50000000),float(3.00000000));\r\n\treturn Local1",
            result.PropertyCode["Opacity"]);
    }

    [TestMethod]
    [DataRow(MEGame.LE2, "TC_Grayscale", "PF_G8", true)]
    [DataRow(MEGame.LE2, "TC_Grayscale", "PF_A8R8G8B8", false)]
    [DataRow(MEGame.LE2, "TC_Default", "PF_DXT1", false)]
    [DataRow(MEGame.LE3, "TC_Grayscale", "PF_G8", false)]
    public void SingleChannelGrayscaleSwizzleAppliesOnlyToLE2PFG8(MEGame game, string compression, string format, bool expectRrrr)
    {
        GlobalTest.Init();
        using var package = MEPackageHandler.CreateMemoryEmptyPackage("GrayscaleSwizzle.pcc", game);
        var material = package.CreateExport("Mat", "Material", indexed: false);
        var texture = package.CreateExport("Tex", "Texture2D", indexed: false);
        var sample = package.CreateExport("Sample", "MaterialExpressionTextureSample", material, indexed: false);
        sample.WriteProperty(new ObjectProperty(texture.UIndex, "Texture"));
        material.WriteProperty(Input("EmissiveColor", sample, "MaskR", "MaskG", "MaskB"));
        material.WriteProperty(new ArrayProperty<ObjectProperty>([new(sample.UIndex)], "Expressions"));

        var metadata = new TextureCompilationMetadata(TextureDimension.Texture2D, compression, format: format);
        var result = new MaterialShaderCompiler(material, getTextureMetadata: _ => metadata)
            .TranslateMaterialHlsl(MinimalTemplate);
        Assert.IsTrue(result.Success, string.Join("; ", result.Errors));
        Assert.AreEqual(expectRrrr, result.PropertyCode["EmissiveColor"].Contains(".rrrr", StringComparison.Ordinal));
    }

    [TestMethod]
    public void AppendVectorOverFourComponentsFallsBackSilentlyOnLE2AndFailsOnLE3()
    {
        GlobalTest.Init();
        foreach (var game in new[] { MEGame.LE2, MEGame.LE3 })
        {
            using var package = MEPackageHandler.CreateMemoryEmptyPackage("AppendOver4.pcc", game);
            var material = package.CreateExport("Mat", "Material", indexed: false);
            var c3 = package.CreateExport("C3", "MaterialExpressionConstant3Vector", material, indexed: false);
            var c2 = package.CreateExport("C2", "MaterialExpressionConstant2Vector", material, indexed: false);
            var append = package.CreateExport("App", "MaterialExpressionAppendVector", material, indexed: false);
            append.WriteProperty(Input("A", c3));
            append.WriteProperty(Input("B", c2));
            material.WriteProperty(Input("EmissiveColor", append));
            material.WriteProperty(new ArrayProperty<ObjectProperty>([new(c3.UIndex), new(c2.UIndex), new(append.UIndex)], "Expressions"));

            var result = new MaterialShaderCompiler(material).TranslateMaterialHlsl(MinimalTemplate);
            if (game == MEGame.LE2)
                Assert.IsTrue(result.Success, string.Join("; ", result.Errors));
            else
                Assert.IsFalse(result.Success);
        }
    }

    [TestMethod]
    public void IndexNoneGameCompilesAsTheGameItNames()
    {
        GlobalTest.Init();
        foreach (var (game, indexNoneGame, compilesToNothing) in new (MEGame, MEGame?, bool)[]
                 {
                     (MEGame.LE3, null, false), (MEGame.LE3, MEGame.LE2, true), (MEGame.LE3, MEGame.LE1, true), (MEGame.LE2, MEGame.LE3, false)
                 })
        {
            // An AppendVector of 5 components
            using var package = MEPackageHandler.CreateMemoryEmptyPackage("IndexNoneGameAppend.pcc", game);
            var material = package.CreateExport("Mat", "Material", indexed: false);
            var c3 = package.CreateExport("C3", "MaterialExpressionConstant3Vector", material, indexed: false);
            var c2 = package.CreateExport("C2", "MaterialExpressionConstant2Vector", material, indexed: false);
            var append = package.CreateExport("App", "MaterialExpressionAppendVector", material, indexed: false);
            append.WriteProperty(Input("A", c3));
            append.WriteProperty(Input("B", c2));
            material.WriteProperty(Input("EmissiveColor", append));
            material.WriteProperty(new ArrayProperty<ObjectProperty>([new(c3.UIndex), new(c2.UIndex), new(append.UIndex)], "Expressions"));

            var result = new MaterialShaderCompiler(material) { IndexNoneGame = indexNoneGame }.TranslateMaterialHlsl(MinimalTemplate);
            Assert.AreEqual(compilesToNothing, result.Success, $"{game} by {indexNoneGame}: {string.Join("; ", result.Errors)}");
            if (compilesToNothing) Assert.IsFalse(result.PropertyCode.ContainsKey("EmissiveColor"));
        }

        foreach (var (indexNoneGame, compilesToNothing) in new (MEGame?, bool)[] { (null, false), (MEGame.LE1, true), (MEGame.LE2, false) })
        {
            // A DepthBiasedBlend with no Bias
            using var package = MEPackageHandler.CreateMemoryEmptyPackage("IndexNoneGameBlend.pcc", MEGame.LE3);
            var material = package.CreateExport("Mat", "Material", indexed: false);
            material.WriteProperty(new EnumProperty("BLEND_Translucent", "EBlendMode", MEGame.LE3, "BlendMode"));
            var constant = package.CreateExport("C3", "MaterialExpressionConstant3Vector", material, indexed: false);
            var blend = package.CreateExport("Blend", "MaterialExpressionDepthBiasedBlend", material, indexed: false);
            blend.WriteProperty(Input("RGB", constant));
            material.WriteProperty(Input("EmissiveColor", blend));
            material.WriteProperty(new ArrayProperty<ObjectProperty>([new(constant.UIndex), new(blend.UIndex)], "Expressions"));

            var result = new MaterialShaderCompiler(material) { IndexNoneGame = indexNoneGame }.TranslateMaterialHlsl(MinimalTemplate);
            Assert.AreEqual(compilesToNothing, result.Success, $"by {indexNoneGame}: {string.Join("; ", result.Errors)}");
            if (compilesToNothing) Assert.IsFalse(result.PropertyCode.ContainsKey("EmissiveColor"));
        }
    }

    [TestMethod]
    public void KnownShaderTypeSubsetMatchesLE2117Types()
    {
        var le2Names = GetKnownShaderTypeRegistrations(MEGame.LE2).Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        var le3Names = GetKnownShaderTypeRegistrations(MEGame.LE3).Select(r => r.Name).ToHashSet(StringComparer.Ordinal);

        Assert.HasCount(117, le2Names);
        Assert.IsGreaterThan(le2Names.Count, le3Names.Count);
        foreach (string name in le2Names)
            Assert.Contains(name, le3Names, $"LE2 shader type {name} missing from LE3 table.");

        // Representative LE3-only shader types must be absent from LE2.
        Assert.DoesNotContain("FSFXWorldNormalVertexShader", le2Names);
        Assert.DoesNotContain("FSFXWorldNormalPixelShader", le2Names);
        Assert.DoesNotContain("TFogIntegralPixelShader<FConeDensityPolicy>", le2Names);
        // Representative shared LE2 shader types must be present.
        Assert.Contains("TBasePassPixelShaderFNoLightMapPolicyNoSkyLight", le2Names);
        Assert.Contains("FHitProxyPixelShader", le2Names);
    }

    [TestMethod]
    public void BioDirtDoesNotChainTextureDependencyLength()
    {
        GlobalTest.Init();
        using var package = MEPackageHandler.CreateMemoryEmptyPackage("LE2BioDirtDep.pcc", MEGame.LE2);
        var material = package.CreateExport("Mat", "Material", indexed: false);
        var t0 = package.CreateExport("T0", "Texture2D", indexed: false);
        var t1 = package.CreateExport("T1", "Texture2D", indexed: false);
        var tGrime = package.CreateExport("TGrime", "Texture2D", indexed: false);
        var s0 = package.CreateExport("S0", "MaterialExpressionTextureSample", material, indexed: false);
        s0.WriteProperty(new ObjectProperty(t0.UIndex, "Texture"));
        var s1 = package.CreateExport("S1", "MaterialExpressionTextureSample", material, indexed: false);
        s1.WriteProperty(new ObjectProperty(t1.UIndex, "Texture"));
        s1.WriteProperty(Input("Coordinates", s0, "MaskR", "MaskG"));
        var dirt = package.CreateExport("Dirt", "BioMaterialExpressionDirt", material, indexed: false);
        dirt.WriteProperty(Input("Input", s1, "MaskR", "MaskG", "MaskB"));
        dirt.WriteProperty(new ObjectProperty(tGrime.UIndex, "GrimeTex"));
        material.WriteProperty(Input("DiffuseColor", dirt));
        material.WriteProperty(new ArrayProperty<ObjectProperty>([new(s0.UIndex), new(s1.UIndex), new(dirt.UIndex)], "Expressions"));

        var result = new MaterialShaderCompiler(material, getTextureMetadata: _ => new(TextureDimension.Texture2D))
            .TranslateMaterialHlsl(MinimalTemplate);
        Assert.IsTrue(result.Success, string.Join("; ", result.Errors));
        var resource = MaterialResourceBuilder.Build(result, Guid.NewGuid());
        // s1 -> s0 has dependency length 2; BioDirt samples UV0 independently so MaxTextureDependencyLength stays 2 (not 3).
        Assert.AreEqual(2, resource.MaxTextureDependencyLength);
    }

    [TestMethod]
    public void LE2ResourceBuilderPopulatesTextureLookupMaterialPropertyMask()
    {
        GlobalTest.Init();
        using var package = MEPackageHandler.CreateMemoryEmptyPackage("LE2LookupMasks.pcc", MEGame.LE2);
        var material = package.CreateExport("Mat", "Material", indexed: false);
        var texDiff = package.CreateExport("TexDiff", "Texture2D", indexed: false);
        var texShared = package.CreateExport("TexShared", "Texture2D", indexed: false);
        var texNorm = package.CreateExport("TexNorm", "Texture2D", indexed: false);

        var sDiff = package.CreateExport("SDiff", "MaterialExpressionTextureSample", material, indexed: false);
        sDiff.WriteProperty(new ObjectProperty(texDiff.UIndex, "Texture"));
        var sShared = package.CreateExport("SShared", "MaterialExpressionTextureSample", material, indexed: false);
        sShared.WriteProperty(new ObjectProperty(texShared.UIndex, "Texture"));
        var sNorm = package.CreateExport("SNorm", "MaterialExpressionTextureSample", material, indexed: false);
        sNorm.WriteProperty(new ObjectProperty(texNorm.UIndex, "Texture"));

        // StaticSwitchParameter in DiffuseColor: A=sDiff, B=sShared (default False -> B compiles, but mask walks BOTH branches).
        var sw = package.CreateExport("Sw", "MaterialExpressionStaticSwitchParameter", material, indexed: false);
        sw.WriteProperty(new NameProperty("UseAlt", "ParameterName"));
        sw.WriteProperty(new BoolProperty(false, "DefaultValue"));
        sw.WriteProperty(Input("A", sDiff, "MaskR", "MaskG", "MaskB"));
        sw.WriteProperty(Input("B", sShared, "MaskR", "MaskG", "MaskB"));

        material.WriteProperty(Input("DiffuseColor", sw));
        material.WriteProperty(Input("SpecularColor", sShared, "MaskR", "MaskG", "MaskB"));
        material.WriteProperty(Input("Normal", sNorm, "MaskR", "MaskG", "MaskB"));
        material.WriteProperty(new ArrayProperty<ObjectProperty>([new(sDiff.UIndex), new(sShared.UIndex), new(sNorm.UIndex), new(sw.UIndex)], "Expressions"));

        var result = new MaterialShaderCompiler(material, getTextureMetadata: _ => new(TextureDimension.Texture2D))
            .TranslateMaterialHlsl(MinimalTemplate);
        Assert.IsTrue(result.Success, string.Join("; ", result.Errors));

        var resource = MaterialResourceBuilder.Build(result, Guid.NewGuid());
        var byTexIdx = resource.TextureLookups.ToDictionary(l => l.TextureIndex, l => l.MaterialPropertyMask);
        int sharedIdx = result.UniformExpressionTextures.ToList().IndexOf(texShared.UIndex);
        int normIdx = result.UniformExpressionTextures.ToList().IndexOf(texNorm.UIndex);
        // DiffuseColor (1<<5 = 32) | SpecularColor (1<<7 = 128) = 160; Normal (1<<9 = 512).
        Assert.AreEqual(160u, byTexIdx[sharedIdx]);
        Assert.AreEqual(512u, byTexIdx[normIdx]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void TextureMetadataReaderReadsFormatAndCompressionFromLE2Packages(bool compress)
    {
        GlobalTest.Init();
        using var fixture = MEPackageHandler.CreateMemoryEmptyPackage("LE2Metadata.pcc", MEGame.LE2);
        var tex = fixture.CreateExport("Gray", "Texture2D", indexed: false);
        tex.WriteProperty(new EnumProperty("TC_Grayscale", "TextureCompressionSettings", MEGame.LE2, "CompressionSettings"));
        tex.WriteProperty(new EnumProperty("PF_G8", "EPixelFormat", MEGame.LE2, "Format"));
        tex.WriteProperty(new FloatProperty(-1f, "UnpackMin") { StaticArrayIndex = 0 });
        using var bytes = fixture.SaveToStream(compress);
        bytes.Position = 0;

        using var reader = new TextureMetadataReader(bytes, "LE2Metadata.pcc");
        var meta = reader.Read(tex.UIndex);
        Assert.AreEqual(TextureDimension.Texture2D, meta.Dimension);
        Assert.AreEqual("TC_Grayscale", meta.CompressionSettings);
        Assert.AreEqual("PF_G8", meta.Format);
        Assert.AreEqual(new Vector4(-1f, 0f, 0f, 0f), meta.UnpackMin);
        Assert.IsFalse(reader.Package.GetUExport(tex.UIndex).IsDataLoaded());
    }

    [TestMethod]
    public void EmbeddedLE2MaterialGraphArchiveOpensAndTranslatesArchivedGraph()
    {
        GlobalTest.Init();
        using var archive = new MaterialGraphArchive(MEGame.LE2);
        Assert.AreEqual(MEGame.LE2, archive.Game);
        Assert.AreEqual(3152, archive.MaterialCount);

        var block = archive.Blocks.First(b => string.Equals(b.SourcePackage, "BioVFX_Env_Hologram", StringComparison.OrdinalIgnoreCase));
        using var pkg = archive.OpenGraphPackage(block);
        Assert.AreEqual(MEGame.LE2, pkg.Game);
        var mat = pkg.FindExport("Material.Door_Mat_Broken", "Material");
        Assert.IsNotNull(mat);

        var compiler = new MaterialShaderCompiler(mat, getTextureMetadata: entry =>
            new TextureCompilationMetadata(GetMaterialTextureDimension(entry) ?? TextureDimension.Texture2D));
        var result = compiler.TranslateMaterialHlsl(MinimalTemplate);
        Assert.IsTrue(result.Success, string.Join("; ", result.Errors));
        Assert.HasCount(4, result.Uniform2DTextureExpressions);

        // Verify a matched colliding graph is archived under its exact cooked path.
        var effectsBlock = archive.Blocks.First(b =>
            string.Equals(b.SourcePackage, "EffectsMaterials", StringComparison.OrdinalIgnoreCase));
        using var effectsPkg = archive.OpenGraphPackage(effectsBlock);
        var cryoMat = effectsPkg.FindExport("Users.ZMB_ARM_NKDa_MASTER_MAT_USER.CombinedEffect_Cryo", "Material");
        Assert.IsNotNull(cryoMat);
    }
}
