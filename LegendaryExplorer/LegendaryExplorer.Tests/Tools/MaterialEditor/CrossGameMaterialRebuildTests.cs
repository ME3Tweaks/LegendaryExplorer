using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LegendaryExplorer.Tools.MaterialEditor;
using LegendaryExplorerCore;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LegendaryExplorer.Tests.Tools.MaterialEditor;

/// <summary>What a port brings from another LE game, rebuilt for the package's (<see cref="CrossGameMaterialRebuild"/>)</summary>
[TestClass]
[DoNotParallelize]
public class CrossGameMaterialRebuildTests
{
    [TestInitialize]
    public void Setup()
    {
        SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        LegendaryExplorerCoreLib.InitLib(TaskScheduler.FromCurrentSynchronizationContext(), _ => { });
    }

    [TestMethod]
    public async Task APortsMaterialsAndTheirStaticInstancesAreRebuiltAndACookedOneIsReported()
    {
        if (MaterialShaderBuilds.FindShaderDirectory(MEGame.LE3) == null) Assert.Inconclusive("Set LEX's LE3 installation path.");
        using var source = MEPackageHandler.CreateMemoryEmptyPackage("PortSource.pcc", MEGame.LE2);
        var assets = source.CreatePackageExport("Assets");

        // A live graph: an LE2 static-lit material (unset, as LE2's default is), with an append LE2 compiles to nothing past 4 components
        var glow = source.CreateExport("Glow", "Material", assets, indexed: false);
        glow.WriteBinary(Material.Create());
        var color = Expression(source, glow, "MaterialExpressionConstant3Vector");
        color.WriteProperty(new FloatProperty(0.5f, "G"));
        var wide = Expression(source, glow, "MaterialExpressionAppendVector");
        wide.WriteProperties([Input("A", color), Input("B", color), new IntProperty(10, "MaterialExpressionEditorX"), new IntProperty(20, "MaterialExpressionEditorY")]);
        glow.WriteProperties([
            new ArrayProperty<ObjectProperty>([new(color.UIndex), new(wide.UIndex)], "Expressions"),
            Input("EmissiveColor", color), Input("DiffuseColor", wide)
        ]);

        var instance = source.CreateExport("GlowInst", "MaterialInstanceConstant", assets, indexed: false);
        instance.WriteProperties([new ObjectProperty(glow.UIndex, "Parent"), new BoolProperty(true, "bHasStaticPermutationResource")]);
        instance.WriteBinary(MaterialInstance.Create());

        // A cooked one: expressions stripped, nothing to build from
        source.CreateExport("Cooked", "Material", assets, indexed: false).WriteBinary(Material.Create());

        using var destination = MEPackageHandler.CreateMemoryEmptyPackage("PortTarget.pcc", MEGame.LE3);
        using var cache = new PackageCache();
        var rop = new RelinkerOptionsPackage { IsCrossGame = true, Cache = cache, ForceAllowMaterialPorting = true };
        EntryImporter.ImportAndRelinkEntries(EntryImporter.PortingOption.CloneAllDependencies, assets, destination, null, true, rop, out _);

        using var rebuild = CrossGameMaterialRebuild.Find(destination, rop, destination.Exports);
        Assert.IsNotNull(rebuild);
        Assert.AreEqual(3, rebuild.Count);
        await rebuild.RunAsync(null, CancellationToken.None);

        var outcomes = rebuild.Outcomes.ToDictionary(o => o.Ported.InstancedFullPath, o => o.Problem);
        Assert.IsNull(outcomes["Assets.Glow"], outcomes["Assets.Glow"]);
        Assert.IsNull(outcomes["Assets.GlowInst"], outcomes["Assets.GlowInst"]);
        StringAssert.Contains(outcomes["Assets.Cooked"], "graph isn't available");

        var ported = destination.FindExport("Assets.Glow");
        Assert.IsTrue(ported.GetProperty<BoolProperty>("bUsedWithStaticLighting").Value, "LE2's default, which LE3's isn't, is written");
        var expressions = ported.GetProperty<ArrayProperty<ObjectProperty>>("Expressions").Select(e => destination.GetUExport(e.Value)).ToList();
        Assert.HasCount(2, expressions);
        Assert.IsTrue(expressions.All(e => e.Parent == ported));

        var resource = ported.GetBinaryData<Material>().SM3MaterialResource;
        var (_, shaderCache) = MaterialShaderBuilds.ShaderCacheOf(destination);
        Assert.IsTrue(shaderCache.MaterialShaderMaps.Any(pair => pair.Key.BaseMaterialId == resource.ID), "Its shaders are in the package's cache.");
        var permutation = destination.FindExport("Assets.GlowInst").GetBinaryData<MaterialInstance>();
        Assert.AreEqual(resource.ID, permutation.SM3StaticParameterSet.BaseMaterialId, "The instance was rebuilt with it.");
    }

    private static ExportEntry Expression(IMEPackage package, ExportEntry material, string className)
    {
        var expression = package.CreateExport($"{className}_0", className, material, indexed: false);
        expression.WriteProperties([new IntProperty(10, "MaterialExpressionEditorX"), new IntProperty(20, "MaterialExpressionEditorY")]);
        return expression;
    }

    private static StructProperty Input(string name, ExportEntry expression) =>
        new("ExpressionInput", new PropertyCollection { new ObjectProperty(expression.UIndex, "Expression"), new IntProperty(0, "OutputIndex") }, name);
}
