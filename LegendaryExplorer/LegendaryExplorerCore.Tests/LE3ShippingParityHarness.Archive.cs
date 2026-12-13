using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Shaders;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LegendaryExplorerCore.Tests;

public partial class LE3ShippingParityHarness
{
    private static string InstalledGameRoot()
    {
        string gameRoot = Environment.GetEnvironmentVariable("LE3_PARITY_GAME");
        if (!string.IsNullOrWhiteSpace(gameRoot)) return Path.GetFullPath(gameRoot);

        // Detection leaves the previous path when it finds nothing, which in a test run is the test mini-game.
        LE3Directory.DefaultGamePath = null;
        LE3Directory.ReloadDefaultGamePath();
        gameRoot = LE3Directory.DefaultGamePath;
        Assert.IsFalse(string.IsNullOrWhiteSpace(gameRoot), "LEX could not find an installed LE3 game; set LE3_PARITY_GAME.");
        return gameRoot;
    }

    private static void WithInstalledGame(Action<string> run)
    {
        if (Environment.GetEnvironmentVariable("LE3_PARITY") != "1")
            Assert.Inconclusive("Set LE3_PARITY=1 to run the shipping parity harness.");
        string savedGameRoot = LE3Directory.DefaultGamePath;
        SynchronizationContext savedContext = SynchronizationContext.Current;
        try
        {
            string gameRoot = InstalledGameRoot();
            LE3Directory.DefaultGamePath = gameRoot;
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            LegendaryExplorerCoreLib.InitLib(TaskScheduler.FromCurrentSynchronizationContext(), _ => { });
            run(gameRoot);
        }
        finally
        {
            LE3Directory.DefaultGamePath = savedGameRoot;
            SynchronizationContext.SetSynchronizationContext(savedContext);
        }
    }

    [TestMethod]
    [TestCategory("ShippingParity")]
    public void PackMaterialGraphArchive()
    {
        string source = Environment.GetEnvironmentVariable("LE3_PARITY_GRAPH_SOURCE");
        string output = Environment.GetEnvironmentVariable("LE3_PARITY_GRAPH_ARCHIVE");
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(output))
            Assert.Inconclusive("Set LE3_PARITY_GRAPH_SOURCE to the T3D export directory and LE3_PARITY_GRAPH_ARCHIVE to the output archive.");

        WithInstalledGame(gameRoot =>
        {
            output = Path.GetFullPath(output);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            int blocks = 0;
            var result = MaterialGraphArchive.CreateFromT3DDirectory(source, output, gameRoot, block =>
                File.WriteAllText(output + ".progress", $"{++blocks} blocks imported; latest {block.SourcePackage} [{block.Number}]"));
            File.WriteAllLines(output + ".import-errors.txt", result.ImportErrors);
            Console.WriteLine($"Packed {result.MaterialCount} graphs with {result.ImportErrors.Count} import failures: {output}");
            Assert.IsGreaterThan(0, result.MaterialCount, "No graphs were imported. See " + output + ".import-errors.txt");
        });
    }

    [TestMethod]
    [TestCategory("ShippingParity")]
    public void RepackMaterialGraphArchive()
    {
        WithInstalledGame(_ =>
        {
            using var original = new MaterialGraphArchive(MEGame.LE3);
            using MemoryStream repackStream = original.Repack();
            using var repacked = new MaterialGraphArchive(MEGame.LE3, repackStream);
            Assert.AreEqual(original.MaterialCount, repacked.MaterialCount);
            CollectionAssert.AreEqual(original.Blocks.ToArray(), repacked.Blocks.ToArray());
            foreach (var block in original.Blocks)
            {
                using IMEPackage before = original.OpenGraphPackage(block);
                using IMEPackage after = repacked.OpenGraphPackage(block);
                CollectionAssert.AreEqual(before.Names.ToArray(), after.Names.ToArray(), block.ToString());
                Assert.AreEqual(before.ImportCount, after.ImportCount, block.ToString());
                Assert.AreEqual(before.ExportCount, after.ExportCount, block.ToString());
                foreach (var (left, right) in before.Imports.Zip(after.Imports))
                    Assert.IsTrue(left.GenerateHeader().AsSpan().SequenceEqual(right.GenerateHeader()), left.InstancedFullPath);
                foreach (var (left, right) in before.Exports.Zip(after.Exports))
                {
                    byte[] leftHeader = left.GenerateHeader();
                    leftHeader.AsSpan(ExportEntry.OFFSET_DataOffset, sizeof(int)).Clear();
                    byte[] rightHeader = right.GenerateHeader();
                    rightHeader.AsSpan(ExportEntry.OFFSET_DataOffset, sizeof(int)).Clear();
                    Assert.IsTrue(leftHeader.AsSpan().SequenceEqual(rightHeader), left.InstancedFullPath);
                    Assert.IsTrue(left.DataReadOnly.SequenceEqual(right.DataReadOnly), left.InstancedFullPath);
                }
            }

            Console.WriteLine($"Verified {repacked.MaterialCount} graphs in {repacked.Blocks.Count} blocks.");
        });
    }
}
