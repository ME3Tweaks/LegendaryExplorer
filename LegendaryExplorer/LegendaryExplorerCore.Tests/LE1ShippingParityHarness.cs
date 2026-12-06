using LegendaryExplorerCore.Packages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LegendaryExplorerCore.Tests;

[TestClass]
[DoNotParallelize]
public class LE1ShippingParityHarness : LE2ShippingParityHarness
{
    protected override MEGame TargetGame => MEGame.LE1;
    protected override string EnvPrefix => "LE1";

    [TestMethod]
    [TestCategory("ShippingParity")]
    public void CensusLE1CookedMaterialsAndT3Ds() => CensusCookedMaterialsAndT3DsCore();

    [TestMethod]
    [TestCategory("ShippingParity")]
    public void InspectLE1EngineMetadata() => InspectEngineMetadataCore();
}
