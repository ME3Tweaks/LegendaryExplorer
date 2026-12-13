using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LegendaryExplorer.Tools.MaterialEditor;
using LegendaryExplorerCore;
using LegendaryExplorerCore.Misc;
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
        CreateMaterialAndInstance(source, assets);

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

    [TestMethod]
    public async Task StaticInstanceRebuildUsesSourceRulesWhenParentWasPortedSeparately()
    {
        if (MaterialShaderBuilds.FindShaderDirectory(MEGame.LE3) == null) Assert.Inconclusive("Set LEX's LE3 installation path.");
        using var source = MEPackageHandler.CreateMemoryEmptyPackage("PortSource.pcc", MEGame.LE2);
        var (material, instance) = CreateMaterialAndInstance(source, source.CreatePackageExport("Assets"));
        using var destination = MEPackageHandler.CreateMemoryEmptyPackage("PortTarget.pcc", MEGame.LE3);
        var targetAssets = destination.CreatePackageExport("Assets");

        var portedMaterial = await PortAndRebuild(material);
        var materialId = portedMaterial.GetBinaryData<Material>().SM3MaterialResource.ID;

        var portedInstance = await PortAndRebuild(instance);
        Assert.AreEqual(portedMaterial.UIndex, portedInstance.GetProperty<ObjectProperty>("Parent").Value);
        Assert.AreEqual(materialId, portedMaterial.GetBinaryData<Material>().SM3MaterialResource.ID);

        var permutation = portedInstance.GetBinaryData<MaterialInstance>();
        var (_, shaderCache) = MaterialShaderBuilds.ShaderCacheOf(destination);
        Assert.IsTrue(shaderCache.MaterialShaderMaps.ContainsKey((StaticParameterSet)materialId));
        Assert.IsTrue(shaderCache.MaterialShaderMaps.TryGetValue(permutation.SM3StaticParameterSet, out var instanceMap));
        Assert.AreEqual(permutation.SM3StaticPermutationResource.ID, instanceMap.ID);

        async Task<ExportEntry> PortAndRebuild(ExportEntry export)
        {
            int exportCount = destination.ExportCount;
            using var cache = new PackageCache();
            using var options = new RelinkerOptionsPackage
            {
                Cache = cache, ForceAllowMaterialPorting = true, ImportExportDependencies = true
            };
            EntryImporter.ImportAndRelinkEntries(EntryImporter.PortingOption.CloneAllDependencies, export, destination,
                targetAssets, true, options, out var copy);

            using var rebuild = CrossGameMaterialRebuild.Find(destination, options, destination.Exports.Skip(exportCount));
            Assert.IsNotNull(rebuild);
            Assert.AreEqual(1, rebuild.Count);
            await rebuild.RunAsync(null, CancellationToken.None);
            var outcome = rebuild.Outcomes.Single();
            Assert.AreSame(copy, outcome.Ported);
            Assert.IsNull(outcome.Problem, outcome.Problem);
            return outcome.Ported;
        }
    }

    [TestMethod]
    public async Task ReplacingStockExpressionsClearsTheirIncompatiblePropertyWarnings()
    {
        using var source = MEPackageHandler.CreateMemoryEmptyPackage("BioD_N7NorCrash.pcc", MEGame.LE2);
        var material = source.CreateExport("cinedes_material_white", "Material", indexed: false);
        var parameter = source.CreateExport("CookedParameter", "MaterialExpressionVectorParameter", material, indexed: false);
        parameter.WriteProperties([new BoolProperty(true, "bIsParameterExpression")]);
        material.WriteProperties([
            new ArrayProperty<ObjectProperty>([new(parameter.UIndex)], "Expressions"),
            new BoolProperty(true, "TestProperty")
        ]);
        material.WriteBinary(Material.Create());

        using var destination = MEPackageHandler.CreateMemoryEmptyPackage("PortTarget.pcc", MEGame.LE3);
        using var options = new RelinkerOptionsPackage { ForceAllowMaterialPorting = true };
        var report = EntryImporter.ImportAndRelinkEntries(EntryImporter.PortingOption.CloneAllDependencies, material, destination,
            null, true, options, out var copy);
        var ported = (ExportEntry)copy;
        var portedParameter = destination.FindExport("cinedes_material_white.CookedParameter");
        Assert.IsNotNull(portedParameter);
        var replacedWarning = report.Single(issue => issue.Entry == portedParameter && issue.Message.Contains("Some properties were removed"));
        var materialWarning = report.Single(issue => issue.Entry == ported && issue.Message.Contains("Some properties were removed"));
        var otherIssue = new EntryStringPair(portedParameter, "Another relink diagnostic");
        report.Add(otherIssue);

        // Keep the discarded expression slot available for reuse by the archived graph.
        destination.CreatePackageExport("After");
        using var rebuild = CrossGameMaterialRebuild.Find(destination, options, destination.Exports);
        Assert.IsNotNull(rebuild);
        await rebuild.RunAsync(null, CancellationToken.None);

        var archivedExpression = ported.GetProperty<ArrayProperty<ObjectProperty>>("Expressions").Single();
        Assert.AreSame(portedParameter, destination.GetUExport(archivedExpression.Value));
        Assert.AreEqual("MaterialExpressionVectorParameter", portedParameter.ObjectName.Name);
        CollectionAssert.DoesNotContain(report, replacedWarning);
        CollectionAssert.Contains(report, materialWarning);
        CollectionAssert.Contains(report, otherIssue);
    }

    private static (ExportEntry Material, ExportEntry Instance) CreateMaterialAndInstance(IMEPackage package, ExportEntry assets)
    {
        // LE2 uses static lighting by default and compiles an append of more than four components to INDEX_NONE.
        var material = package.CreateExport("Glow", "Material", assets, indexed: false);
        material.WriteBinary(Material.Create());
        var color = Expression(package, material, "MaterialExpressionConstant3Vector");
        color.WriteProperty(new FloatProperty(0.5f, "G"));
        var wide = Expression(package, material, "MaterialExpressionAppendVector");
        wide.WriteProperties([Input("A", color), Input("B", color), new IntProperty(10, "MaterialExpressionEditorX"), new IntProperty(20, "MaterialExpressionEditorY")]);
        material.WriteProperties([
            new ArrayProperty<ObjectProperty>([new(color.UIndex), new(wide.UIndex)], "Expressions"),
            Input("EmissiveColor", color), Input("DiffuseColor", wide)
        ]);

        var instance = package.CreateExport("GlowInst", "MaterialInstanceConstant", assets, indexed: false);
        instance.WriteProperties([new ObjectProperty(material.UIndex, "Parent"), new BoolProperty(true, "bHasStaticPermutationResource")]);
        instance.WriteBinary(MaterialInstance.Create());
        return (material, instance);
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
