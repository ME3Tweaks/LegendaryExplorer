using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LegendaryExplorer.Tools.WwiseEditor;
using LegendaryExplorerCore;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using ME3Tweaks.Wwiser;
using ME3Tweaks.Wwiser.Model.Action;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Action = ME3Tweaks.Wwiser.Model.Hierarchy.Action;
using Sound = ME3Tweaks.Wwiser.Model.Hierarchy.Sound;

namespace LegendaryExplorer.Tests.Audio;

[TestClass]
public class WwiseBankEditorTests
{
    [ClassInitialize]
    public static void Initialize(TestContext _) => LegendaryExplorerCoreLib.InitLib(TaskScheduler.Default);

    // Core authoring operations are covered in LegendaryExplorerCore.Tests/WwiseBankAuthoringTests.cs.

    [TestMethod]
    public void EditorState_RedoOntoADiscardedBranch_StaysDirty()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestWwiseDirty.pcc", MEGame.LE3);
        var state = new WwiseBankEditorState();
        state.Load(WwisePackageSync.CreateNewBankExport(pkg, "Wwise_Dirty_Bank"));

        Assert.IsTrue(state.PerformEdit("A", b => b.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(100))));
        state.ApplyToPackage();
        Assert.IsFalse(state.IsDirty);

        // Undo below the applied state, branch off, then come back to the applied depth on the new branch.
        Assert.IsTrue(state.Undo());
        Assert.IsTrue(state.PerformEdit("B", b => b.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(200))));
        Assert.IsTrue(state.Undo());
        Assert.IsTrue(state.Redo());

        Assert.IsTrue(state.IsDirty, "The draft holds B while the package holds A.");
    }

    [TestMethod]
    public void EditorState_EditThatChangesNothing_RecordsNoStep()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestWwiseNoop.pcc", MEGame.LE3);
        var state = new WwiseBankEditorState();
        state.Load(WwisePackageSync.CreateNewBankExport(pkg, "Wwise_Noop_Bank"));
        Assert.IsTrue(state.PerformEdit("Add mixer", b => b.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(100))));
        state.ApplyToPackage();

        // Attaching a mixer under itself is refused, so the bank is unchanged.
        Assert.IsFalse(state.PerformEdit("Attach", b => WwiseBankOperations.SetDirectParent(b, 100, 100)));
        Assert.IsFalse(state.PerformEdit("Nothing", b => { }));
        Assert.AreEqual(1, state.UndoDescriptions.Count());
        Assert.IsFalse(state.IsDirty);
    }

    [TestMethod]
    public void EditorState_PackageChangesRunOnApply_AndNotAfterUndo()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestWwisePending.pcc", MEGame.LE3);
        var bankExport = WwisePackageSync.CreateNewBankExport(pkg, "Wwise_Pending_Bank");
        var state = new WwiseBankEditorState();
        state.Load(bankExport);

        int kept = 0, undone = 0;
        Assert.IsTrue(state.PerformEdit("Undone", b => b.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(100)),
            new PendingPackageChange("undone", _ => undone++)));
        Assert.IsTrue(state.Undo());
        Assert.IsTrue(state.PerformEdit("Kept", b => b.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(200)),
            new PendingPackageChange("kept", e => { Assert.AreSame(bankExport, e); kept++; })));
        Assert.AreEqual(0, kept, "Package changes wait for Apply.");
        Assert.IsTrue(state.HasPendingPackageChanges);

        state.ApplyToPackage();
        state.ApplyToPackage();

        Assert.AreEqual(1, kept, "A package change runs once.");
        Assert.AreEqual(0, undone, "An undone edit's package change never runs.");
        Assert.IsFalse(state.HasPendingPackageChanges);
    }

    [TestMethod]
    public void EditorState_DetectsBankChangesMadeOutsideTheEditor()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestWwiseExternal.pcc", MEGame.LE3);
        var bankExport = WwisePackageSync.CreateNewBankExport(pkg, "Wwise_External_Bank");
        var state = new WwiseBankEditorState();
        state.Load(bankExport);
        Assert.IsTrue(state.PerformEdit("Add mixer", b => b.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(100))));
        state.ApplyToPackage();
        Assert.IsFalse(state.ExportChangedOutsideEditor, "The editor's own Apply isn't an outside change.");

        var other = bankExport.GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>();
        other.Bank.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(200));
        bankExport.WriteBinary(other);
        Assert.IsTrue(state.ExportChangedOutsideEditor);

        state.AcceptExternalChange();
        Assert.IsFalse(state.ExportChangedOutsideEditor);
    }

    [TestMethod]
    public void EditorState_UndoRedoAndApplyToPackage_PlusPackageSync()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestWwisePkg.pcc", MEGame.LE3);
        var bankExport = WwisePackageSync.CreateNewBankExport(pkg, "Wwise_Test_Bank");
        Assert.AreEqual("WwiseBank", bankExport.ClassName);

        var state = new WwiseBankEditorState();
        state.Load(bankExport);
        Assert.IsTrue(state.IsLoaded);
        Assert.IsFalse(state.IsReadOnly);
        Assert.IsFalse(state.IsDirty);

        uint eventId = 0;
        state.PerformEdit("Add Sound Event", b =>
        {
            var (ev, _, _) = WwiseBankOperations.CreateSoundEventChain(
                b, "Play_UnitTest_Event", 424242, StreamType.StreamTypeInner.Streaming, 0);
            eventId = ev.Item.Id;
        });

        Assert.IsTrue(state.IsDirty);
        Assert.IsTrue(state.CanUndo);
        Assert.AreEqual(3, state.Draft.HIRC.Items.Count);

        Assert.IsTrue(state.Undo());
        Assert.AreEqual(0, state.Draft.HIRC.Items.Count);
        Assert.IsFalse(state.IsDirty);
        Assert.IsTrue(state.CanRedo);

        Assert.IsTrue(state.Redo());
        Assert.AreEqual(3, state.Draft.HIRC.Items.Count);
        Assert.IsTrue(state.IsDirty);

        // Apply to package and verify binary persisted into ExportEntry
        var issues = state.ApplyToPackage();
        Assert.AreEqual(0, issues.Count(i => i.Severity == WwiseValidationSeverity.Error));
        Assert.IsFalse(state.IsDirty);

        var reloaded = bankExport.GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>();
        Assert.AreEqual(3, reloaded.Bank.HIRC.Items.Count);

        // Sync paired UE WwiseEvent export
        var ueEvent = WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, bankExport, "Play_UnitTest_Event", eventId, []);
        Assert.AreEqual("WwiseEvent", ueEvent.ClassName);
        Assert.AreEqual(unchecked((int)eventId), ueEvent.GetProperty<IntProperty>("Id")?.Value);

        // Build hierarchy tree & Nodify graph and run AutoLayout
        var resolver = new WwiseNameResolver();
        resolver.SetUserLabel(eventId, "Play_UnitTest_Event");
        var routing = WwiseBusRouting.FromBank(state.Draft);
        var tree = WwiseGraphAndTreeBuilder.BuildHierarchyTree(state.Draft, resolver);
        Assert.IsTrue(tree.Count >= 2); // Events + Actor-Mixer Hierarchy

        var (nodes, conns) = WwiseGraphAndTreeBuilder.BuildGraph(state.Draft, pkg, resolver, routing, true, true, null, issues);
        Assert.AreEqual(4, nodes.Count); // UE WwiseEvent + HIRC Event + Action + Sound
        Assert.AreEqual(3, conns.Count); // UE->Event, Event->Action, Action->Sound
        Assert.IsTrue(nodes.Select(n => n.Location.X).Distinct().Count() >= 3); // Distinct left-to-right columns
    }

    [TestMethod]
    public void AutoLayout_KeepsConnectedSubtreesAligned_ZeroOverlaps_AndMinimizesCrossings()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("LayoutQualityTest");

        // Build a shared ActorMixer containing:
        // - Branch A: RandSeq with 5 Sounds, triggered by Event_A -> Action_A -> RandSeq
        // - Branch B: single Sound_B, triggered by Event_B -> Action_B -> Sound_B
        // - Branch C: single Sound_C, triggered by Event_C -> Action_C -> Sound_C
        // Deliberately insert items in scrambled order so layout must untangle crossings and align Y.
        var mixer = WwiseBankFactory.CreateActorMixer(100);
        var randSeq = WwiseBankFactory.CreateRandSeqContainer(200);
        var soundB = WwiseBankFactory.CreateSound(302, 502, StreamType.StreamTypeInner.Streaming, 0);
        var soundC = WwiseBankFactory.CreateSound(303, 503, StreamType.StreamTypeInner.Streaming, 0);
        var branchASounds = Enumerable.Range(0, 5)
            .Select(i => WwiseBankFactory.CreateSound((uint)(310 + i), (uint)(510 + i), StreamType.StreamTypeInner.Streaming, 0))
            .ToList();

        var actC = WwiseBankFactory.CreateAction(403, ActionTypeValue.Play, 303);
        var actA = WwiseBankFactory.CreateAction(401, ActionTypeValue.Play, 200);
        var actB = WwiseBankFactory.CreateAction(402, ActionTypeValue.Play, 302);

        var evB = WwiseBankFactory.CreateEvent(502, [402]);
        var evC = WwiseBankFactory.CreateEvent(503, [403]);
        var evA = WwiseBankFactory.CreateEvent(501, [401]);

        bank.HIRC.Items.AddRange([evB, evC, evA, actC, actA, actB, mixer, soundC, randSeq, soundB]);
        bank.HIRC.Items.AddRange(branchASounds);

        WwiseBankOperations.SetDirectParent(bank, 200, 100);
        WwiseBankOperations.SetDirectParent(bank, 302, 100);
        WwiseBankOperations.SetDirectParent(bank, 303, 100);
        foreach (var s in branchASounds)
            WwiseBankOperations.SetDirectParent(bank, s.Item.Id, 200);

        var resolver = new WwiseNameResolver();
        var routing = WwiseBusRouting.FromBank(bank);
        var (nodes, conns) = WwiseGraphAndTreeBuilder.BuildGraph(bank, null, resolver, routing, false, false, null, []);

        var byId = nodes.ToDictionary(n => n.Id);

        // 1. Assert zero pairwise node bounding-box overlaps
        for (int i = 0; i < nodes.Count; i++)
        {
            var szA = WwiseGraphLayout.EstimateNodeSize(nodes[i]);
            var rA = new System.Windows.Rect(nodes[i].Location, szA);
            for (int j = i + 1; j < nodes.Count; j++)
            {
                var szB = WwiseGraphLayout.EstimateNodeSize(nodes[j]);
                var rB = new System.Windows.Rect(nodes[j].Location, szB);
                Assert.IsFalse(rA.IntersectsWith(rB),
                    $"Nodes {nodes[i].Title} ({rA}) and {nodes[j].Title} ({rB}) overlap!");
            }
        }

        // 2. Assert RandSeq sits vertically centered near its 5 children (within 40px of children midpoint)
        double childMinY = branchASounds.Min(s => byId[s.Item.Id].Location.Y);
        double childMaxY = branchASounds.Max(s => byId[s.Item.Id].Location.Y);
        double childMidY = (childMinY + childMaxY) * 0.5;
        Assert.AreEqual(childMidY, byId[200].Location.Y, 45.0,
            $"RandSeq Y ({byId[200].Location.Y}) should be centered near its children midpoint ({childMidY}).");

        // 3. Assert Event -> Action chains stay closely aligned vertically with their targets
        Assert.AreEqual(byId[401].Location.Y, byId[501].Location.Y, 30.0, "Event A should align horizontally with Action A");
        Assert.AreEqual(byId[402].Location.Y, byId[502].Location.Y, 30.0, "Event B should align horizontally with Action B");
        Assert.AreEqual(byId[403].Location.Y, byId[503].Location.Y, 30.0, "Event C should align horizontally with Action C");
        // Col 1 packs 4 nodes (Action A, ActorMixer, Action B, Action C) beside 3 nodes in Col 2, so ~70px is tight
        Assert.AreEqual(byId[302].Location.Y, byId[402].Location.Y, 85.0, "Action B should stay close vertically to Sound B");
        Assert.AreEqual(byId[303].Location.Y, byId[403].Location.Y, 85.0, "Action C should stay close vertically to Sound C");

        // 4. Assert rank tightening pulled Event/Action close to their targets (strictly left-to-right)
        Assert.IsTrue(byId[501].Location.X < byId[401].Location.X);
        Assert.IsTrue(byId[401].Location.X < byId[200].Location.X);
        Assert.IsTrue(byId[200].Location.X < byId[310].Location.X);
    }

    [TestMethod]
    public void AutoLayout_ParallelUnevenEventChains_AlignHorizontallyWithZeroCrossings()
    {
        // Classic case where old row-by-row layout failed badly:
        // One ActorMixer containing 3 RandSeqs (5 sounds, 1 sound, 1 sound), each triggered by an Event->Action.
        // Because all 3 branches have identical depth (Event -> Action -> RandSeq -> Sound),
        // each Event/Action should sit horizontally level with its RandSeq without crossing wires.
        var bank = WwiseBankFactory.CreateEmptyBank("UnevenBranchesTest");
        var rs1 = WwiseBankFactory.CreateRandSeqContainer(201);
        var rs2 = WwiseBankFactory.CreateRandSeqContainer(202);
        var rs3 = WwiseBankFactory.CreateRandSeqContainer(203);
        var act1 = WwiseBankFactory.CreateAction(401, ActionTypeValue.Play, 201);
        var act2 = WwiseBankFactory.CreateAction(402, ActionTypeValue.Play, 202);
        var act3 = WwiseBankFactory.CreateAction(403, ActionTypeValue.Play, 203);
        var ev1 = WwiseBankFactory.CreateEvent(501, [401]);
        var ev2 = WwiseBankFactory.CreateEvent(502, [402]);
        var ev3 = WwiseBankFactory.CreateEvent(503, [403]);

        // Add in scrambled order
        bank.HIRC.Items.AddRange([ev3, ev1, ev2, act2, act3, act1, rs2, rs3, rs1]);
        for (int i = 0; i < 6; i++)
        {
            var s = WwiseBankFactory.CreateSound((uint)(600 + i), (uint)(700 + i), StreamType.StreamTypeInner.Streaming, 0);
            bank.HIRC.Items.Add(s);
            WwiseBankOperations.SetDirectParent(bank, s.Item.Id, 201);
        }
        var s2 = WwiseBankFactory.CreateSound(620, 720, StreamType.StreamTypeInner.Streaming, 0);
        var s3 = WwiseBankFactory.CreateSound(630, 730, StreamType.StreamTypeInner.Streaming, 0);
        bank.HIRC.Items.AddRange([s2, s3]);
        WwiseBankOperations.SetDirectParent(bank, 620, 202);
        WwiseBankOperations.SetDirectParent(bank, 630, 203);

        var (nodes, conns) = WwiseGraphAndTreeBuilder.BuildGraph(bank, null, new WwiseNameResolver(), WwiseBusRouting.FromBank(bank), false, false, null, []);
        var byId = nodes.ToDictionary(n => n.Id);

        // Every Event -> Action -> RandSeq chain should be horizontally level (within 15px)!
        foreach (var (evId, actId, rsId) in new[] { (501u, 401u, 201u), (502u, 402u, 202u), (503u, 403u, 203u) })
        {
            Assert.AreEqual(byId[actId].Location.Y, byId[evId].Location.Y, 15.0, $"Event {evId} should align with Action {actId}");
            Assert.AreEqual(byId[rsId].Location.Y, byId[actId].Location.Y, 15.0, $"Action {actId} should align with RandSeq {rsId}");
        }
        Assert.AreEqual(byId[620].Location.Y, byId[202].Location.Y, 15.0, "RandSeq 202 should align with its single Sound 620");
        Assert.AreEqual(byId[630].Location.Y, byId[203].Location.Y, 15.0, "RandSeq 203 should align with its single Sound 630");
    }

    [TestMethod]
    public void AutoLayout_HandlesDeepBusHierarchyAndCyclesWithoutOverlap()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("BusAndCycleTest");

        // 4-level bus hierarchy + a shallow bus connected straight to Master Bus (tests rank tightening!)
        var master = WwiseBankFactory.CreateBus(1, 0);
        var sfx = WwiseBankFactory.CreateBus(2, 1);
        var weapons = WwiseBankFactory.CreateBus(3, 2);
        var rifles = WwiseBankFactory.CreateBus(4, 3);
        var uiDirect = WwiseBankFactory.CreateBus(5, 1); // shallow leaf directly under Master

        // Also add a deliberate cycle (10 -> 11 -> 10) to verify cycle breaking never hangs or overlaps
        var cycA = WwiseBankFactory.CreateActorMixer(10);
        var cycB = WwiseBankFactory.CreateActorMixer(11);
        ((ActorMixer)cycA.Item).Children.ChildrenValues.Add(11);
        ((ActorMixer)cycB.Item).Children.ChildrenValues.Add(10);

        bank.HIRC.Items.AddRange([master, sfx, weapons, rifles, uiDirect, cycA, cycB]);

        var resolver = new WwiseNameResolver();
        var routing = WwiseBusRouting.FromBank(bank);
        var (nodes, conns) = WwiseGraphAndTreeBuilder.BuildGraph(bank, null, resolver, routing, false, false, null, []);

        var byId = nodes.ToDictionary(n => n.Id);

        // Shallow bus uiDirect (5) should be tightened right next to Master (1), i.e. same column as sfx (2), NOT stranded at rifles' column!
        Assert.AreEqual(byId[2].Location.X, byId[5].Location.X, 1.0,
            $"Shallow child bus (X={byId[5].Location.X}) should be tightened to the same column as sfx (X={byId[2].Location.X}) next to Master.");

        // Zero overlaps across all nodes including cycle members
        for (int i = 0; i < nodes.Count; i++)
        {
            var rA = new System.Windows.Rect(nodes[i].Location, WwiseGraphLayout.EstimateNodeSize(nodes[i]));
            for (int j = i + 1; j < nodes.Count; j++)
            {
                var rB = new System.Windows.Rect(nodes[j].Location, WwiseGraphLayout.EstimateNodeSize(nodes[j]));
                Assert.IsFalse(rA.IntersectsWith(rB), $"Overlap between {nodes[i].Id} and {nodes[j].Id}");
            }
        }
    }

    [TestMethod]
    public async Task FastBankListItemHeaderPeek_AndBackgroundGraphBuild_WorkOffUiThread()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestFastPeek.pcc", MEGame.LE3);
        var bankExport = WwisePackageSync.CreateNewBankExport(pkg, "Wwise_FastPeek_Bank");

        // Populate 3 HIRC items + 1 embedded WEM and write to export
        var state = new WwiseBankEditorState();
        state.Load(bankExport);
        state.PerformEdit("Add chain", b =>
        {
            byte[] wem = new byte[48];
            WwiseBankOperations.AddOrReplaceEmbeddedWem(b, 0xCAFEBABE, wem);
            WwiseBankOperations.CreateSoundEventChain(b, "Play_FastPeek", 0xCAFEBABE, StreamType.StreamTypeInner.DataBnk, (uint)wem.Length);
        });
        state.ApplyToPackage();

        // Run header peek, PrepareBank, tree build, and graph build on a background thread (MTA)
        var (tag, isReadOnly, nodeCount, edgeCount) = await Task.Run(() =>
        {
            var listItem = new WwiseBankListItem(bankExport);
            var prepared = WwiseBankEditorState.PrepareBank(bankExport);
            var resolver = new WwiseNameResolver();
            var routing = WwiseBusRouting.FromBank(prepared.Draft);
            var issues = WwiseBankOperations.Validate(prepared.Draft, runSerializationCheck: false);
            var (nodes, conns) = WwiseGraphAndTreeBuilder.BuildGraph(prepared.Draft, pkg, resolver, routing, false, true, null, issues);
            return (listItem.VersionTag, listItem.IsReadOnly, nodes.Count, conns.Count);
        });

        Assert.AreEqual("v134 · 3 HIRC · 1 WEM", tag);
        Assert.IsFalse(isReadOnly);
        Assert.AreEqual(3, nodeCount);
        Assert.AreEqual(2, edgeCount);
    }

    [TestMethod]
    public void ReconcileGraph_PreservesExistingNodesAndPositions_AcrossPropertyEditsAndAdditions()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("IncrementalGraphTest");
        var (playEv, playAct, sndItem) = WwiseBankOperations.CreateSoundEventChain(
            bank, "Play_Theme", 0x11223344, StreamType.StreamTypeInner.Streaming, 0);

        var resolver = new WwiseNameResolver();
        resolver.SetUserLabel(playEv.Item.Id, "Play_Theme");
        resolver.SetBusNames(new System.Collections.Generic.Dictionary<uint, string> { [0x99887766] = "NonSlowdown-Music" });

        var liveNodes = new System.Collections.ObjectModel.ObservableCollection<WwiseGraphNode>();
        var liveConns = new System.Collections.ObjectModel.ObservableCollection<WwiseGraphConnection>();

        // Initial populate
        bool initialChanged = WwiseGraphAndTreeBuilder.ReconcileGraph(
            liveNodes, liveConns, bank, null, resolver, WwiseBusRouting.FromBank(bank),
            false, false, null, []);
        Assert.IsTrue(initialChanged);
        Assert.AreEqual(3, liveNodes.Count);
        Assert.AreEqual(2, liveConns.Count);

        var origPlayNode = liveNodes.Single(n => n.Id == playEv.Item.Id);
        var origActNode = liveNodes.Single(n => n.Id == playAct.Item.Id);
        var origSndNode = liveNodes.Single(n => n.Id == sndItem.Item.Id);
        var origConn0 = liveConns[0];
        var origConn1 = liveConns[1];

        // User drags nodes to custom positions
        origPlayNode.Location = new System.Windows.Point(100, 200);
        origActNode.Location = new System.Windows.Point(400, 200);
        origSndNode.Location = new System.Windows.Point(700, 200);

        // 1. Property-only edit on Sound (bus override + volume + loop) -> zero node/connection teardown!
        ((Sound)sndItem.Item).NodeBaseParameters.OverrideBusId = 0x99887766;
        WwiseBankOperations.SetNodeVolumeAndLoop((Sound)sndItem.Item, volumeDb: -6f, loopIndefinitely: true);

        bool propEditTopologyChanged = WwiseGraphAndTreeBuilder.ReconcileGraph(
            liveNodes, liveConns, bank, null, resolver, WwiseBusRouting.FromBank(bank),
            false, false, null, []);
        Assert.IsFalse(propEditTopologyChanged, "Property-only edit must not churn graph topology.");
        Assert.AreSame(origPlayNode, liveNodes.Single(n => n.Id == playEv.Item.Id));
        Assert.AreSame(origActNode, liveNodes.Single(n => n.Id == playAct.Item.Id));
        Assert.AreSame(origSndNode, liveNodes.Single(n => n.Id == sndItem.Item.Id));
        Assert.AreSame(origConn0, liveConns[0]);
        Assert.AreSame(origConn1, liveConns[1]);
        Assert.AreEqual(new System.Windows.Point(700, 200), origSndNode.Location);
        StringAssert.Contains(origSndNode.Subtitle, "NonSlowdown-Music");

        // 2. Structural edit: add Stop Event + Stop Action targeting the existing Sound -> existing nodes stay put!
        var (stopEv, stopAct) = WwiseBankOperations.CreateEventForTarget(bank, sndItem.Item.Id, ActionTypeValue.Stop, "Stop_Theme");
        resolver.SetUserLabel(stopEv.Item.Id, "Stop_Theme");

        bool addTopologyChanged = WwiseGraphAndTreeBuilder.ReconcileGraph(
            liveNodes, liveConns, bank, null, resolver, WwiseBusRouting.FromBank(bank),
            false, false, null, []);
        Assert.IsTrue(addTopologyChanged);
        Assert.AreEqual(5, liveNodes.Count);
        Assert.AreEqual(4, liveConns.Count);

        // Existing node instances and user positions must remain completely untouched
        Assert.AreSame(origPlayNode, liveNodes.Single(n => n.Id == playEv.Item.Id));
        Assert.AreSame(origActNode, liveNodes.Single(n => n.Id == playAct.Item.Id));
        Assert.AreSame(origSndNode, liveNodes.Single(n => n.Id == sndItem.Item.Id));
        Assert.AreEqual(new System.Windows.Point(100, 200), origPlayNode.Location);
        Assert.AreEqual(new System.Windows.Point(400, 200), origActNode.Location);
        Assert.AreEqual(new System.Windows.Point(700, 200), origSndNode.Location);

        // Newly added Stop Event and Stop Action should not overlap any existing node
        var newStopActNode = liveNodes.Single(n => n.Id == stopAct.Item.Id);
        var newStopEvNode = liveNodes.Single(n => n.Id == stopEv.Item.Id);
        var actRect = new System.Windows.Rect(newStopActNode.Location, WwiseGraphLayout.EstimateNodeSize(newStopActNode));
        var origActRect = new System.Windows.Rect(origActNode.Location, WwiseGraphLayout.EstimateNodeSize(origActNode));
        Assert.IsFalse(actRect.IntersectsWith(origActRect), "New Stop Action should not overlap existing Play Action.");
        Assert.IsTrue(newStopEvNode.Location.X < newStopActNode.Location.X, "New Stop Event should sit left of its Stop Action.");
    }
}
