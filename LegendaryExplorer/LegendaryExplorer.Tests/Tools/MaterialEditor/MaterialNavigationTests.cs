using System.IO;
using LegendaryExplorer.Tools.MaterialEditor;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using F = LegendaryExplorer.Tests.Tools.MaterialShaderCompilation.LE3InstanceFixtures;

namespace LegendaryExplorer.Tests.Tools.MaterialEditor;

[TestClass]
public class MaterialNavigationTests
{
    [TestInitialize]
    public void Setup() => F.InitLib();

    [TestMethod]
    [DataRow("Material")]
    [DataRow("DecalMaterial")]
    public void DirectMaterialHasOnlyOneDestination(string className)
    {
        using var package = F.NewPackage();
        using var cache = new PackageCache();
        var root = F.BaseMaterial(package, className: className);
        var child = F.Instance(package, "Child", root);

        var targets = MaterialInstanceParameters.NavigationTargets(child, cache);
        Assert.AreSame(root, targets.Parent);
        Assert.IsNull(targets.Base);
    }

    [TestMethod]
    public void NestedInstanceSkipsIntermediateInstancesToReachBase()
    {
        using var package = F.NewPackage();
        using var cache = new PackageCache();
        var root = F.BaseMaterial(package);
        var intermediate = F.Instance(package, "Intermediate", root);
        var parent = F.Instance(package, "ParentInstance", intermediate, className: "MaterialInstanceTimeVarying", writeBinary: false);
        var child = F.Instance(package, "Child", parent);

        var targets = MaterialInstanceParameters.NavigationTargets(child, cache);
        Assert.AreSame(parent, targets.Parent);
        Assert.AreSame(root, targets.Base);
    }

    [TestMethod]
    public void CyclicParentChainHasNoBaseDestination()
    {
        using var package = F.NewPackage();
        using var cache = new PackageCache();
        var intermediate = F.Instance(package, "Intermediate", null, rawParentIndex: 0);
        var parent = F.Instance(package, "ParentInstance", intermediate, className: "MaterialInstanceTimeVarying", writeBinary: false);
        var child = F.Instance(package, "Child", parent);
        F.SetParent(intermediate, child);

        var targets = MaterialInstanceParameters.NavigationTargets(child, cache);
        Assert.AreSame(parent, targets.Parent);
        Assert.IsNull(targets.Base);
    }

    [TestMethod]
    public void ImportedParentResolvesBaseInItsOwnPackage()
    {
        var directory = Directory.CreateTempSubdirectory();
        var file = Path.Combine(directory.FullName, "NavigationParent.pcc");
        try
        {
            using var other = F.NewPackage(file);
            F.Instance(other, "ExternalInstance", F.BaseMaterial(other));
            other.Save(file, compress: false);
            using var package = F.NewPackage(Path.Combine(directory.FullName, "Child.pcc"));
            // Let the importer look for a sibling file by package name.
            package.setFlags(package.Flags & ~UnrealFlags.EPackageFlags.RequireImportsAlreadyLoaded);
            using var cache = new PackageCache();
            var import = package.CreateImport("MaterialInstanceConstant", "ExternalInstance", package.CreatePackageImport("NavigationParent"));
            var child = F.Instance(package, "Child", import);

            var targets = MaterialInstanceParameters.NavigationTargets(child, cache);
            Assert.AreSame(import, targets.Reference);
            Assert.AreEqual("ExternalInstance", targets.Parent?.ObjectName.Instanced);
            Assert.AreEqual("BaseMat", targets.Base?.ObjectName.Instanced);
            Assert.AreEqual(file, targets.Base.FileRef.FilePath);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void EffectsUserLeadsToItsBaseWithoutOpeningAnUnsupportedExport()
    {
        using var package = F.NewPackage();
        using var cache = new PackageCache();
        var root = F.BaseMaterial(package);
        var user = package.CreateExport("EffectsUser", EffectsMaterialUser.ClassName, indexed: false);
        user.WriteProperty(new ObjectProperty(root, "m_pBaseMaterial"));
        var child = F.Instance(package, "Child", user);

        var targets = MaterialInstanceParameters.NavigationTargets(child, cache);
        Assert.AreSame(user, targets.Reference);
        Assert.IsNull(targets.Parent);
        Assert.AreSame(root, targets.Base);
    }

    [TestMethod]
    public void MissingOrSelfReferencingParentHasNoDestination()
    {
        using var package = F.NewPackage();
        using var cache = new PackageCache();
        var child = F.Instance(package, "Child", null, rawParentIndex: 0);
        var targets = MaterialInstanceParameters.NavigationTargets(child, cache);
        Assert.IsNull(targets.Parent);
        Assert.IsNull(targets.Base);

        F.SetParent(child, child);
        targets = MaterialInstanceParameters.NavigationTargets(child, cache);
        Assert.IsNull(targets.Parent);
        Assert.IsNull(targets.Base);
    }
}
