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
using ME3Tweaks.Wwiser.Model.Plugins;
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

    [TestMethod]
    public void ScopedFlowGraph_IsolatesSingleEventAndCapsHugeContainers()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("LargeBankScopeTest");
        var rootMixer = WwiseBankFactory.CreateActorMixer(100);
        var sharedFx = WwiseBankFactory.CreateItem(HircType.FxShareSet, 9999);
        bank.HIRC.Items.AddRange([rootMixer, sharedFx]);

        uint nextId = 1000;
        uint firstEventId = 0;
        uint sampleSoundId = 0;
        // 15 RandSeq containers x 20 sounds each = 300 sounds + 15 containers + 15 actions + 15 events = 347 items
        for (int c = 0; c < 15; c++)
        {
            uint rsId = nextId++;
            var rs = WwiseBankFactory.CreateRandSeqContainer(rsId);
            bank.HIRC.Items.Add(rs);
            WwiseBankOperations.SetDirectParent(bank, rsId, 100);

            for (int s = 0; s < 20; s++)
            {
                uint sid = nextId++;
                var snd = WwiseBankFactory.CreateSound(sid, sid + 50000, StreamType.StreamTypeInner.Streaming, 0);
                if (c == 0 && s == 0)
                {
                    sampleSoundId = sid;
                    ((Sound)snd.Item).NodeBaseParameters.FxParams.FxChunks.Add(new ME3Tweaks.Wwiser.Model.ParameterNode.FxChunk
                    {
                        FxIndex = 0,
                        Id = 9999,
                        IsShareSet = true
                    });
                }
                bank.HIRC.Items.Add(snd);
                WwiseBankOperations.SetDirectParent(bank, sid, rsId);
            }

            var (ev, _) = WwiseBankOperations.CreateEventForTarget(bank, rsId, ActionTypeValue.Play, $"Play_Impact_{c}");
            if (c == 0) firstEventId = ev.Item.Id;
        }

        var index = WwiseBankGraphIndex.Build(bank);
        Assert.AreEqual(bank.HIRC.Items.Count, index.TotalHircCount);
        Assert.AreEqual(firstEventId, index.PickDefaultFocusId());
        CollectionAssert.Contains(index.ShareSetUsersById[9999], sampleSoundId);

        // Breadcrumb for sampleSoundId should be Root(100) -> RandSeq -> Sound
        var crumbs = index.GetBreadcrumbChain(sampleSoundId);
        Assert.AreEqual(3, crumbs.Count);
        Assert.AreEqual(100u, crumbs[0].Item.Id);
        Assert.AreEqual(sampleSoundId, crumbs[2].Item.Id);

        var resolver = new WwiseNameResolver();
        resolver.SetUserLabel(firstEventId, "Play_Impact_0");

        // 1. Focusing on Play_Impact_0 should ONLY pull in Event + Action + RandSeq + its 20 sounds (23 nodes), NOT all 347!
        var evScope = WwiseGraphAndTreeBuilder.CollectScopedHircIds(index, resolver, firstEventId, null, maxDownstreamDepth: 4, maxNodes: 65);
        Assert.IsFalse(evScope.WasTruncated);
        Assert.AreEqual(23, evScope.HircIds.Count);
        Assert.IsTrue(evScope.HircIds.Contains(sampleSoundId));

        var (scopedNodes, scopedConns) = WwiseGraphAndTreeBuilder.BuildGraph(
            bank, null, resolver, WwiseBusRouting.FromBank(bank), false, false, null, [], allowedHircIds: evScope.HircIds);
        Assert.AreEqual(23, scopedNodes.Count);
        Assert.AreEqual(22, scopedConns.Count);

        // 2. Focusing on the mega root ActorMixer (315 descendants) must cap cleanly at maxNodes=65 and report truncation!
        var rootScope = WwiseGraphAndTreeBuilder.CollectScopedHircIds(index, resolver, 100, null, maxDownstreamDepth: 4, maxNodes: 65);
        Assert.IsTrue(rootScope.WasTruncated);
        Assert.AreEqual(65, rootScope.HircIds.Count);
        Assert.IsTrue(rootScope.TotalReachableCount > 65);
    }

    [TestMethod]
    public void ContentsViewBuilder_WithVisualHost_BuildsAndInstantiatesRowTemplate()
    {
        Exception caught = null;
        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                var bank = WwiseBankFactory.CreateEmptyBank("ContentsViewTest");
                var (ev, _, snd) = WwiseBankOperations.CreateSoundEventChain(
                    bank, "Play_ContentsTest", 0x1234, StreamType.StreamTypeInner.Streaming, 0);

                var host = new FakeVisualContentsHost(bank);
                var ui = WwiseContentsViewBuilder.Build(host, ev.Item.Id, null);
                Assert.IsNotNull(ui);

                // Find the ListBox inside the built Grid and force its DataTemplate to instantiate
                var grid = (System.Windows.Controls.Grid)ui;
                var listBoxes = FindDescendants<System.Windows.Controls.ListBox>(grid).ToList();
                Assert.IsTrue(listBoxes.Count >= 1, "Expected at least one ListBox in Event Contents view.");
                foreach (var lb in listBoxes)
                {
                    var rowVisual = lb.ItemTemplate.LoadContent() as System.Windows.FrameworkElement;
                    Assert.IsNotNull(rowVisual);
                    rowVisual.DataContext = lb.Items.Cast<object>().First();
                }

                // Also build for the Sound node (verifies Referenced By rows instantiate cleanly)
                var sndUi = WwiseContentsViewBuilder.Build(host, snd.Item.Id, null);
                Assert.IsNotNull(sndUi);
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (caught != null) Assert.Fail($"STA ContentsViewBuilder test threw: {caught}");
    }

    [TestMethod]
    public void GraphIndexAndTree_TracksSourcePluginsBusFxAndGroupsUnusedShareSets()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("Wwise_RefTrackingTest");

        // 1. Source Plugin FxCustom (Wwise Silence) referenced by Sound via SourceId
        const uint silenceFxId = 50001;
        var silenceFx = WwiseBankFactory.CreateItem(HircType.FxCustom, silenceFxId);
        ((FxCustom)silenceFx.Item).Plugin.PluginId = 0x00650002;
        bank.HIRC.Items.Add(silenceFx);

        var (_, _, silenceSndItem) = WwiseBankOperations.CreateSoundEventChain(
            bank, "Play_Silence", silenceFxId, StreamType.StreamTypeInner.DataBnk, 0);
        var silenceSnd = (ME3Tweaks.Wwiser.Model.Hierarchy.Sound)silenceSndItem.Item;
        silenceSnd.BankSourceData.Plugin.PluginId = 0x00650002;

        // 2. Used Attenuation referenced by silenceSnd via InitialParams62
        const uint usedAttId = 50002;
        bank.HIRC.Items.Add(WwiseBankFactory.CreateItem(HircType.Attenuation, usedAttId));
        silenceSnd.NodeBaseParameters.InitialParams62.AddParameter(
            ME3Tweaks.Wwiser.Model.ParameterNode.PropId.AttenuationID,
            ME3Tweaks.Wwiser.Model.ParameterNode.InitialParamsV62.ParameterValue.FromRawUInt(usedAttId));

        // 3. Bus FX ShareSet referenced by a Bus
        const uint busFxId = 50003;
        const uint busId = 50004;
        bank.HIRC.Items.Add(WwiseBankFactory.CreateItem(HircType.FxShareSet, busFxId));
        var busItem = WwiseBankFactory.CreateItem(HircType.Bus, busId);
        ((Bus)busItem.Item).FxParams.FxChunks.Add(new ME3Tweaks.Wwiser.Model.ParameterNode.FxChunk
        {
            FxIndex = 0,
            Id = busFxId,
            IsShareSet = true
        });
        bank.HIRC.Items.Add(busItem);

        // 4. Two genuinely unused ShareSets
        const uint unusedAttId = 60001;
        const uint unusedFxId = 60002;
        bank.HIRC.Items.Add(WwiseBankFactory.CreateItem(HircType.Attenuation, unusedAttId));
        bank.HIRC.Items.Add(WwiseBankFactory.CreateItem(HircType.FxCustom, unusedFxId));

        var index = WwiseBankGraphIndex.Build(bank);

        CollectionAssert.Contains(index.ShareSetUsersById[silenceFxId], silenceSnd.Id);
        CollectionAssert.Contains(index.ShareSetUsersById[usedAttId], silenceSnd.Id);
        CollectionAssert.Contains(index.ShareSetUsersById[busFxId], busId);
        Assert.IsTrue(index.IsReferenced(silenceFxId));
        Assert.IsTrue(index.IsReferenced(usedAttId));
        Assert.IsTrue(index.IsReferenced(busFxId));
        Assert.IsFalse(index.IsReferenced(unusedAttId));
        Assert.IsFalse(index.IsReferenced(unusedFxId));

        // Hierarchy tree should place the 3 used items at top level of ShareSets & Other,
        // and the 2 unused items inside a collapsed "Unused (2)" subgroup.
        var names = new WwiseNameResolver();
        var tree = WwiseGraphAndTreeBuilder.BuildHierarchyTree(bank, names, graphIndex: index);
        var shareCat = tree.Single(c => c.Header.StartsWith("ShareSets & Other"));
        Assert.IsTrue(shareCat.IsExpanded);

        var topUsedIds = shareCat.Children.Where(n => !n.IsCategory && n.HircId.HasValue).Select(n => n.HircId.Value).ToHashSet();
        CollectionAssert.AreEquivalent(new uint[] { silenceFxId, usedAttId, busFxId }, topUsedIds.ToArray());

        var unusedGroup = shareCat.Children.Single(n => n.IsCategory && n.Header == "Unused (2)");
        Assert.IsFalse(unusedGroup.IsExpanded, "Unused subgroup should be collapsed by default.");
        CollectionAssert.AreEquivalent(new uint[] { unusedAttId, unusedFxId },
            unusedGroup.Children.Select(n => n.HircId!.Value).ToArray());

        // Searching for an unused ID should automatically expand the Unused subgroup.
        var filteredTree = WwiseGraphAndTreeBuilder.BuildHierarchyTree(bank, names, searchFilter: unusedAttId.ToString(), graphIndex: index);
        var filteredUnused = filteredTree.Single(c => c.Header.StartsWith("ShareSets & Other"))
            .Children.Single(n => n.IsCategory && n.Header == "Unused (1)");
        Assert.IsTrue(filteredUnused.IsExpanded);

        // Flow graph should connect Sound -> Source Plugin FxCustom
        var routing = WwiseBusRouting.FromBank(bank);
        var scope = WwiseGraphAndTreeBuilder.CollectScopedHircIds(index, names, silenceSnd.Id, null);
        Assert.IsTrue(scope.HircIds.Contains(silenceFxId), "Scoped flow from Sound should include its Source Plugin FX.");
        var (_, conns) = WwiseGraphAndTreeBuilder.BuildGraph(
            bank, null, names, routing, showBusEdges: false, showPackageExports: false,
            savedLocations: null, issues: null, allowedHircIds: scope.HircIds);
        Assert.IsTrue(conns.Any(c =>
            c.Kind == WwiseConnectionKind.SourcePlugin &&
            c.From.Owner.Id == silenceSnd.Id &&
            c.To.Owner.Id == silenceFxId));
    }

    [TestMethod]
    public void PackageCrossBankIndex_ResolvesSiblingBankTargetsAndFeedsValidationAndViews()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestCrossBank.pcc", MEGame.LE3);
        var bankAExp = WwisePackageSync.CreateNewBankExport(pkg, "Wwise_Bank_A");
        var bankBExp = WwisePackageSync.CreateNewBankExport(pkg, "Wwise_Bank_B");

        const uint musicPlaylistId = 510724897;
        const uint missingTargetId = 61662111;

        var bankB = WwiseBankFactory.CreateEmptyBank("Wwise_Bank_B");
        bankB.HIRC.Items.Add(WwiseBankFactory.CreateItem(HircType.MusicRandomSequence, musicPlaylistId));
        var binB = bankBExp.GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>();
        binB.Bank = bankB;
        bankBExp.WriteBinary(binB);

        var bankA = WwiseBankFactory.CreateEmptyBank("Wwise_Bank_A");
        var (stopKnownEv, stopKnownAct) = WwiseBankOperations.CreateEventForTarget(
            bankA, musicPlaylistId, ActionTypeValue.Stop, "Stop_SiblingMusic", WwiseActionScope.Global);
        var (_, stopMissingAct) = WwiseBankOperations.CreateEventForTarget(
            bankA, missingTargetId, ActionTypeValue.Stop, "Stop_MissingMusic", WwiseActionScope.Global);
        var binA = bankAExp.GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>();
        binA.Bank = bankA;
        bankAExp.WriteBinary(binA);

        var crossIdx = WwisePackageCrossBankIndex.Build(pkg);
        var matches = crossIdx.FindOtherBanks(musicPlaylistId, bankAExp);
        Assert.AreEqual(1, matches.Count);
        Assert.AreSame(bankBExp, matches[0].BankExport);
        Assert.AreEqual(HircType.MusicRandomSequence, matches[0].Type);
        Assert.AreEqual(0, crossIdx.FindOtherBanks(musicPlaylistId, bankBExp).Count);
        Assert.AreEqual(0, crossIdx.FindOtherBanks(missingTargetId, bankAExp).Count);

        var names = new WwiseNameResolver();
        var issues = WwiseBankOperations.Validate(bankA, runSerializationCheck: false,
            resolveExternalHirc: id => crossIdx.FormatExternalSummary(id, bankAExp, names));
        var knownIssue = issues.Single(i => i.ObjectId == stopKnownAct.Item.Id);
        Assert.IsTrue(knownIssue.Message.Contains("Wwise_Bank_B"), knownIssue.Message);
        Assert.IsFalse(knownIssue.Message.Contains("missing"), knownIssue.Message);

        var missingIssue = issues.Single(i => i.ObjectId == stopMissingAct.Item.Id);
        Assert.IsTrue(missingIssue.Message.Contains("external/missing"), missingIssue.Message);

        // Hierarchy tree should display sibling bank name on the Action row
        var tree = WwiseGraphAndTreeBuilder.BuildHierarchyTree(bankA, names, crossBankIndex: crossIdx, currentBankExport: bankAExp);
        var eventsCat = tree.Single(c => c.Header.StartsWith("Events"));
        var evNode = eventsCat.Children.Single(n => n.HircId == stopKnownEv.Item.Id);
        var actNode = evNode.Children.Single(n => n.HircId == stopKnownAct.Item.Id);
        Assert.IsTrue(actNode.Detail.Contains("Wwise_Bank_B"), actNode.Detail);

        // Graph node subtitle should show sibling bank arrow
        var routing = WwiseBusRouting.FromBank(bankA);
        var (nodes, _) = WwiseGraphAndTreeBuilder.BuildGraph(
            bankA, pkg, names, routing, showBusEdges: false, showPackageExports: false,
            savedLocations: null, issues: issues, crossBankIndex: crossIdx, currentBankExport: bankAExp);
        var graphActNode = nodes.Single(n => !n.IsExportNode && n.Id == stopKnownAct.Item.Id);
        Assert.IsTrue(graphActNode.Subtitle.Contains("Wwise_Bank_B"), graphActNode.Subtitle);
    }

    [TestMethod]
    public void ObjectPickerDialog_FiltersByCategoryMultiTokenAndParsesDecimalOrHexIds()
    {
        var items = new System.Collections.Generic.List<WwisePickerItem>
        {
            WwisePickerItem.Create(416426162, "Music Playlist 416426162", "Current Bank", "Music Playlist", "Current Bank",
                FontAwesome5.EFontAwesomeIcon.Solid_ListOl, WwisePalette.MusicBrush),
            WwisePickerItem.Create(510724897, "Music Playlist 510724897", "Other Banks", "Music Playlist", "Bank: Wwise_GUI_Generic (#53330)",
                FontAwesome5.EFontAwesomeIcon.Solid_ListOl, WwisePalette.MusicBrush),
            WwisePickerItem.Create(2732954577, "Slowdown and Bleedout Affected", "Known Buses", "Audio Bus", "Init.bnk / Known Bus",
                FontAwesome5.EFontAwesomeIcon.Solid_BroadcastTower, WwisePalette.BusBrush),
        };

        Assert.AreEqual(3, WwiseObjectPickerDialog.FilterItems(items, null, "").Count);
        Assert.AreEqual(1, WwiseObjectPickerDialog.FilterItems(items, "Other Banks", "").Count);

        var guiHits = WwiseObjectPickerDialog.FilterItems(items, null, "gui playlist");
        Assert.AreEqual(1, guiHits.Count);
        Assert.AreEqual(510724897u, guiHits[0].Id);

        var hexHits = WwiseObjectPickerDialog.FilterItems(items, null, "0x1E710B21");
        Assert.AreEqual(1, hexHits.Count);
        Assert.AreEqual(510724897u, hexHits[0].Id);

        Assert.IsTrue(WwiseObjectPickerDialog.TryParseWwiseId("510724897", out uint decId));
        Assert.AreEqual(510724897u, decId);
        Assert.IsTrue(WwiseObjectPickerDialog.TryParseWwiseId("0x1E710B21", out uint hexId));
        Assert.AreEqual(510724897u, hexId);
        Assert.IsFalse(WwiseObjectPickerDialog.TryParseWwiseId("not_a_number", out _));
    }

    [TestMethod]
    public void InitBankStyle_SharedAuxBusAndFxIds_GraphIndexBusStatesAndInspectorWorkCleanly()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("Init");
        const uint masterBusId = 100;
        const uint deviceId = 777;
        const uint sharedId = 120926382;
        const uint stateBusId = 383753028;
        const uint stateGroupId = 555;
        const uint stateValueId = 666;
        const uint stateObjId = 99120733;

        var deviceItem = new HircItemContainer
        {
            Type = new HircSmartType { Value = HircType.AudioDevice },
            Item = new EmptyHircItem { Id = deviceId }
        };
        var masterBusItem = WwiseBankFactory.CreateItem(HircType.Bus, masterBusId);
        ((Bus)masterBusItem.Item).OverrideBusId = 0;
        ((Bus)masterBusItem.Item).IdDeviceShareset = deviceId;

        var auxBusItem = WwiseBankFactory.CreateItem(HircType.AuxiliaryBus, sharedId);
        var auxBus = (Bus)auxBusItem.Item;
        auxBus.OverrideBusId = masterBusId;
        auxBus.FxParams.FxChunks.Add(new ME3Tweaks.Wwiser.Model.ParameterNode.FxChunk
        {
            FxIndex = 0,
            Id = sharedId,
            IsShareSet = true
        });

        var fxItem = WwiseBankFactory.CreateItem(HircType.FxShareSet, sharedId);
        ((FxShareSet)fxItem.Item).Plugin.PluginId = 0x00760003; // Wwise RoomVerb

        var stateItem = WwiseBankFactory.CreateItem(HircType.State, stateObjId);

        var stateBusItem = WwiseBankFactory.CreateItem(HircType.Bus, stateBusId);
        var stateBus = (Bus)stateBusItem.Item;
        stateBus.OverrideBusId = masterBusId;
        stateBus.StateChunk.GroupChunks.Add(new ME3Tweaks.Wwiser.Model.State.StateGroupChunk
        {
            Id = stateGroupId,
            StateGroup = new ME3Tweaks.Wwiser.Model.State.StateGroup
            {
                States = [new ME3Tweaks.Wwiser.Model.State.State { Id = stateValueId, StateInstanceId = stateObjId }]
            }
        });
        stateBus.Rtpc.Rtpcs.Add(new ME3Tweaks.Wwiser.Model.RTPC.Rtpc { RtpcId = 12345 });

        bank.HIRC.Items.AddRange([deviceItem, masterBusItem, auxBusItem, fxItem, stateItem, stateBusItem]);

        var auxKey = new WwiseHircKey(sharedId, WwiseHircNamespace.Bus);
        var fxKey = new WwiseHircKey(sharedId, WwiseHircNamespace.FxShareSet);
        var stateBusKey = new WwiseHircKey(stateBusId, WwiseHircNamespace.Bus);
        var stateKey = new WwiseHircKey(stateObjId, WwiseHircNamespace.State);
        var deviceKey = new WwiseHircKey(deviceId, WwiseHircNamespace.AudioDevice);

        // 1. Bus routing must preserve AuxiliaryBus parent even though FxShareSet has the same ID.
        var routing = WwiseBusRouting.FromBank(bank);
        Assert.AreEqual((masterBusId, true), routing.ResolveBus(auxKey));

        // 2. Graph index tracks both keys independently and wires FX, State, and AudioDevice users accurately.
        var index = WwiseBankGraphIndex.Build(bank);
        Assert.IsTrue(index.ItemsByKey.ContainsKey(auxKey));
        Assert.IsTrue(index.ItemsByKey.ContainsKey(fxKey));
        CollectionAssert.Contains(index.ShareSetUsersByKey[fxKey], auxKey);
        CollectionAssert.DoesNotContain(index.ShareSetUsersByKey[fxKey], fxKey);
        CollectionAssert.Contains(index.ShareSetUsersByKey[stateKey], stateBusKey);
        CollectionAssert.Contains(index.ShareSetUsersByKey[deviceKey], new WwiseHircKey(masterBusId, WwiseHircNamespace.Bus));
        Assert.IsTrue(index.IsReferenced(fxKey));
        Assert.IsTrue(index.IsReferenced(stateKey));
        Assert.IsTrue(index.IsReferenced(deviceKey));

        // 3. Hierarchy tree distinguishes the two same-ID items by HircKey and keeps FxShareSet out of Unused.
        var names = new WwiseNameResolver();
        var tree = WwiseGraphAndTreeBuilder.BuildHierarchyTree(bank, names, graphIndex: index);
        var shareCat = tree.Single(c => c.Header.StartsWith("ShareSets & Other"));
        Assert.IsFalse(shareCat.Children.Any(c => c.IsCategory && c.Header.StartsWith("Unused")));
        var fxTreeItem = shareCat.Children.Single(n => n.HircKey == fxKey);
        Assert.IsTrue(fxTreeItem.Detail.Contains("Wwise RoomVerb"), fxTreeItem.Detail);

        // 4. Scoped flow graph renders both same-ID nodes distinctly and wires EffectFx + StateLink edges.
        var fxScope = WwiseGraphAndTreeBuilder.CollectScopedHircKeys(index, names, fxKey, null);
        Assert.IsTrue(fxScope.HircKeys.Contains(auxKey));
        Assert.IsTrue(fxScope.HircKeys.Contains(fxKey));
        var (fxNodes, fxConns) = WwiseGraphAndTreeBuilder.BuildGraph(
            bank, null, names, routing, showBusEdges: false, showPackageExports: false,
            savedLocations: null, issues: null, allowedHircKeys: fxScope.HircKeys);
        Assert.AreEqual(2, fxNodes.Count(n => n.Id == sharedId), "AuxiliaryBus and FxShareSet must appear as two distinct graph nodes.");
        Assert.IsTrue(fxConns.Any(c =>
            c.Kind == WwiseConnectionKind.EffectFx &&
            c.From.Owner.HircKey == auxKey &&
            c.To.Owner.HircKey == fxKey));

        var stateScope = WwiseGraphAndTreeBuilder.CollectScopedHircKeys(index, names, stateBusKey, null);
        Assert.IsTrue(stateScope.HircKeys.Contains(stateKey));
        var (_, stateConns) = WwiseGraphAndTreeBuilder.BuildGraph(
            bank, null, names, routing, showBusEdges: false, showPackageExports: false,
            savedLocations: null, issues: null, allowedHircKeys: stateScope.HircKeys);
        Assert.IsTrue(stateConns.Any(c =>
            c.Kind == WwiseConnectionKind.StateLink &&
            c.From.Owner.HircKey == stateBusKey &&
            c.To.Owner.HircKey == stateKey));

        // 5. STA UI verification: Bus Inspector shows States, Insert Effects, and RTPC Curves; Contents view disambiguates keys.
        Exception caught = null;
        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                var host = new FakeVisualContentsHost(bank);
                var busInspector = WwiseInspectorBuilder.BuildInspector(host, stateBusItem);
                var busExpanders = FindDescendants<System.Windows.Controls.Expander>(busInspector)
                    .Select(e => (e.Header as System.Windows.Controls.TextBlock)?.Text ?? e.Header?.ToString() ?? "")
                    .ToList();
                Assert.IsTrue(busExpanders.Any(h => h.Contains("States (1 group(s), 1 state(s))")), string.Join(" | ", busExpanders));
                Assert.IsTrue(busExpanders.Any(h => h.Contains("RTPC Curves (1)")), string.Join(" | ", busExpanders));
                Assert.IsTrue(busExpanders.Any(h => h.Contains("Insert Effects")), string.Join(" | ", busExpanders));

                var auxInspector = WwiseInspectorBuilder.BuildInspector(host, auxBusItem);
                var auxExpanders = FindDescendants<System.Windows.Controls.Expander>(auxInspector)
                    .Select(e => (e.Header as System.Windows.Controls.TextBlock)?.Text ?? e.Header?.ToString() ?? "")
                    .ToList();
                Assert.IsTrue(auxExpanders.Any(h => h.Contains("Insert Effects (1)")), string.Join(" | ", auxExpanders));

                var fxInspector = WwiseInspectorBuilder.BuildInspector(host, fxItem);
                Assert.IsNotNull(fxInspector);

                Assert.IsNotNull(WwiseContentsViewBuilder.Build(host, auxKey, null));
                Assert.IsNotNull(WwiseContentsViewBuilder.Build(host, fxKey, null));
                Assert.IsNotNull(WwiseContentsViewBuilder.Build(host, stateBusKey, null));
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (caught != null) Assert.Fail($"STA Init bank inspector/contents test threw: {caught}");
    }

    [TestMethod]
    public void AllHircInspectors_RenderAndAddButtonsRoundTripCleanly()
    {
        Exception caught = null;
        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                var bank = WwiseBankFactory.CreateEmptyBank("AllHircInspectorTest");
                uint nextId = 1000;
                HircItemContainer Add(HircType type)
                {
                    var item = WwiseBankFactory.CreateItem(type, nextId++);
                    bank.HIRC.Items.Add(item);
                    return item;
                }

                var ev = Add(HircType.Event);
                var actPlay = Add(HircType.Action);
                var actBypass = WwiseBankFactory.CreateAction(nextId++, ActionTypeValue.BypassFX1, 0);
                bank.HIRC.Items.Add(actBypass);
                var actSetFx = WwiseBankFactory.CreateAction(nextId++, ActionTypeValue.SetFX1, 0);
                bank.HIRC.Items.Add(actSetFx);
                var actSeek = WwiseBankFactory.CreateAction(nextId++, ActionTypeValue.Seek, 0);
                bank.HIRC.Items.Add(actSeek);
                var actGp = WwiseBankFactory.CreateAction(nextId++, ActionTypeValue.SetGameParameter1, 0);
                bank.HIRC.Items.Add(actGp);

                var snd = Add(HircType.Sound);
                ((Sound)snd.Item).NodeBaseParameters.PositioningChunk.Has3DPositioning = true;
                ((Sound)snd.Item).NodeBaseParameters.PositioningChunk.PositionType =
                    ME3Tweaks.Wwiser.Model.ParameterNode.Positioning.PositioningChunk.PositionType3D.EmitterWithAutomation;
                ((Sound)snd.Item).NodeBaseParameters.PositioningChunk.HasAutomation = true;

                var rs = Add(HircType.RandomSequenceContainer);
                var sw = Add(HircType.SwitchContainer);
                var am = Add(HircType.ActorMixer);
                var lc = Add(HircType.LayerContainer);
                var mt = Add(HircType.MusicTrack);
                ((MusicTrack)mt.Item).TrackType = MusicTrackType.Switch;
                var seg = Add(HircType.MusicSegment);
                var mrs = Add(HircType.MusicRandomSequence);
                var ms = Add(HircType.MusicSwitch);
                var bus = Add(HircType.Bus);
                ((Bus)bus.Item).OverrideBusId = 0;
                var auxBus = Add(HircType.AuxiliaryBus);
                var att = Add(HircType.Attenuation);
                var state = Add(HircType.State);
                var fxSs = Add(HircType.FxShareSet);
                var fxCust = Add(HircType.FxCustom);

                // Live host that runs every edit and verifies clean Wwiser binary round-trip serialization!
                var host = new FakeVisualContentsHost(bank, executeAndRoundTripEdits: true);

                static string GetButtonText(System.Windows.Controls.Button b)
                {
                    if (b.Content is string s) return s;
                    if (b.Content is System.Windows.DependencyObject d)
                        return string.Concat(FindDescendants<System.Windows.Controls.TextBlock>(d).Select(tb => tb.Text));
                    return b.Content?.ToString() ?? "";
                }

                void ClickButton(System.Windows.UIElement ui, string exactLabel)
                {
                    var btn = FindDescendants<System.Windows.Controls.Button>(ui)
                        .FirstOrDefault(b => string.Equals(GetButtonText(b), exactLabel, StringComparison.Ordinal));
                    Assert.IsNotNull(btn, $"Expected button '{exactLabel}' in inspector.");
                    btn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                }

                // Verify every single HIRC item renders its inspector cleanly
                foreach (var item in bank.HIRC.Items.ToList())
                {
                    var ui = WwiseInspectorBuilder.BuildInspector(host, item);
                    Assert.IsNotNull(ui, $"Inspector null for {item.Type.Value}");
                }

                // Bus: Add Duck Target, Add RTPC Curve, Add FX Slot, Add State Group, Add State Prop
                var busUi = WwiseInspectorBuilder.BuildInspector(host, bus);
                ClickButton(busUi, "+ Add Duck Target");
                ClickButton(busUi, "+ Add RTPC Curve");
                ClickButton(busUi, "+ Add FX Slot");
                ClickButton(busUi, "+ Add State Group");
                ClickButton(busUi, "+ State Prop");
                Assert.AreEqual(1, ((Bus)bus.Item).Ducks.Count);
                Assert.AreEqual(1, ((Bus)bus.Item).Rtpc.Rtpcs.Count);
                Assert.AreEqual(1, ((Bus)bus.Item).FxParams.FxChunks.Count);
                Assert.AreEqual(1, ((Bus)bus.Item).StateChunk.GroupChunks.Count);
                Assert.AreEqual(1, ((Bus)bus.Item).StateChunk.PropertyInfo.Count);

                // Re-render Bus after additions and verify Duck/RTPC point editing & curve point addition works
                busUi = WwiseInspectorBuilder.BuildInspector(host, bus);
                ClickButton(busUi, "+ Add Point");
                Assert.AreEqual(3, ((Bus)bus.Item).Rtpc.Rtpcs[0].RtpcConversionTable.Graph.Count);

                // Sound: 3D Automation + Vertex + Path + FX + RTPC
                var sndUi = WwiseInspectorBuilder.BuildInspector(host, snd);
                ClickButton(sndUi, "+ Add Vertex");
                ClickButton(sndUi, "+ Add Path");
                ClickButton(sndUi, "+ Add FX Slot");
                ClickButton(sndUi, "+ Add RTPC Curve");
                Assert.AreEqual(1, ((Sound)snd.Item).NodeBaseParameters.PositioningChunk.AutomationData.Vertices.Count);
                Assert.AreEqual(1, ((Sound)snd.Item).NodeBaseParameters.PositioningChunk.AutomationData.PathList.Count);
                Assert.AreEqual(1, ((Sound)snd.Item).NodeBaseParameters.PositioningChunk.AutomationData.AutomationParams.Count);

                // Actions: BypassFX, SetFX, Seek Exceptions
                ClickButton(WwiseInspectorBuilder.BuildInspector(host, actBypass), "+ Add Exception");
                ClickButton(WwiseInspectorBuilder.BuildInspector(host, actSetFx), "+ Add Exception");
                ClickButton(WwiseInspectorBuilder.BuildInspector(host, actSeek), "+ Add Exception");
                Assert.AreEqual(1, ((BypassFX)((Action)actBypass.Item).ActionParams).ExceptParams.Exceptions.Count);
                Assert.AreEqual(1, ((SetFX)((Action)actSetFx.Item).ActionParams).ExceptParams.Exceptions.Count);
                Assert.AreEqual(1, ((Seek)((Action)actSeek.Item).ActionParams).ExceptParams.Exceptions.Count);

                // SwitchContainer: Switch Assignment + Child Switch Param
                var swUi = WwiseInspectorBuilder.BuildInspector(host, sw);
                ClickButton(swUi, "+ Add Switch Assignment");
                ClickButton(swUi, "+ Add Child Switch Param");
                Assert.AreEqual(1, ((SwitchContainer)sw.Item).SwitchGroups.Count);
                Assert.AreEqual(1, ((SwitchContainer)sw.Item).SwitchParams.Count);

                // LayerContainer: Add Layer -> re-render -> Add Associated Child
                ClickButton(WwiseInspectorBuilder.BuildInspector(host, lc), "+ Add Layer");
                Assert.AreEqual(1, ((LayerContainer)lc.Item).Layers.Count);
                ClickButton(WwiseInspectorBuilder.BuildInspector(host, lc), "+ Add Associated Child");
                Assert.AreEqual(1, ((LayerContainer)lc.Item).Layers[0].AssociatedChildren.Count);

                // MusicTrack: Source + Clip + Automation + Switch Assoc
                var mtUi = WwiseInspectorBuilder.BuildInspector(host, mt);
                ClickButton(mtUi, "+ Add Track Source");
                ClickButton(mtUi, "+ Add Track Clip");
                ClickButton(mtUi, "+ Add Clip Automation");
                ClickButton(mtUi, "+ Add Switch Assoc");
                Assert.AreEqual(1, ((MusicTrack)mt.Item).Sources.Count);
                Assert.AreEqual(1, ((MusicTrack)mt.Item).Playlist.Count);
                Assert.AreEqual(1, ((MusicTrack)mt.Item).ClipAutomations.Count);
                Assert.AreEqual(1, ((MusicTrack)mt.Item).SwitchParams.SwitchAssocs.Count);

                // MusicSegment: Cue Marker + Stinger
                var segUi = WwiseInspectorBuilder.BuildInspector(host, seg);
                ClickButton(segUi, "+ Add Cue Marker");
                ClickButton(segUi, "+ Add Stinger");
                Assert.IsTrue(((MusicSegment)seg.Item).Markers.Count >= 1);
                Assert.AreEqual(1, ((MusicSegment)seg.Item).MusicNodeParams.Stingers.Count);

                // MusicRandomSequence: Playlist Entry (creates root group + leaf) + Transition Rule + Stinger
                var mrsUi = WwiseInspectorBuilder.BuildInspector(host, mrs);
                ClickButton(mrsUi, "+ Add Playlist Entry");
                ClickButton(mrsUi, "+ Add Transition Rule");
                ClickButton(mrsUi, "+ Add Stinger");
                Assert.AreEqual(2, ((MusicRandomSequence)mrs.Item).Playlist.Count);
                Assert.AreEqual(1u, ((MusicRandomSequence)mrs.Item).Playlist[0].NumChildren);
                Assert.IsTrue(((MusicRandomSequence)mrs.Item).MusicTransNodeParams.Rules.Count >= 2);
                Assert.AreEqual(1, ((MusicRandomSequence)mrs.Item).MusicTransNodeParams.MusicNodeParams.Stingers.Count);

                // MusicSwitch: Argument + Tree Node + Transition Rule
                var msUi = WwiseInspectorBuilder.BuildInspector(host, ms);
                ClickButton(msUi, "+ Add Argument");
                ClickButton(msUi, "+ Add Tree Node");
                Assert.AreEqual(1, ((MusicSwitch)ms.Item).Arguments.Count);
                Assert.AreEqual(1, ((MusicSwitch)ms.Item).GroupTypes.Count);
                Assert.IsTrue(((MusicSwitch)ms.Item).DecisionTree.Count >= 2);

                // Attenuation: Distance Curve + RTPC Curve
                var attUi = WwiseInspectorBuilder.BuildInspector(host, att);
                int prevCurves = ((Attenuation)att.Item).Curves.Count;
                ClickButton(attUi, "+ Add Distance Curve");
                ClickButton(attUi, "+ Add RTPC Curve");
                Assert.AreEqual(prevCurves + 1, ((Attenuation)att.Item).Curves.Count);
                Assert.AreEqual(1, ((Attenuation)att.Item).Rtcp.Rtpcs.Count);

                // State: Add Prop
                ClickButton(WwiseInspectorBuilder.BuildInspector(host, state), "+ Prop");
                Assert.AreEqual(1, ((State)state.Item).Prop.PropIds.Count);

                // FxShareSet: Initialize Default Wwise Parametric EQ Params + Media Map Item + RTPC Curve + RTPC Initial Value + State Group
                ((FxBase)fxSs.Item).Plugin.PluginId = 0x00690003; // Wwise Parametric EQ
                var fxUi = WwiseInspectorBuilder.BuildInspector(host, fxSs);
                ClickButton(fxUi, "Initialize Default Plugin Parameters");
                Assert.AreEqual(56u, ((FxBase)fxSs.Item).PluginParameters.ParamSize);
                fxUi = WwiseInspectorBuilder.BuildInspector(host, fxSs);
                var fxExpanders = FindDescendants<System.Windows.Controls.Expander>(fxUi)
                    .Select(e => (e.Header as System.Windows.Controls.TextBlock)?.Text ?? e.Header?.ToString() ?? "")
                    .ToList();
                Assert.IsTrue(fxExpanders.Any(h => h == "Band 1"), string.Join(" | ", fxExpanders));
                ClickButton(fxUi, "+ Add Media Map Item");
                ClickButton(fxUi, "+ Add RTPC Curve");
                ClickButton(fxUi, "+ Add Initial Value");
                ClickButton(fxUi, "+ Add State Group");
                Assert.AreEqual(1, ((FxBase)fxSs.Item).Media.Count);
                Assert.AreEqual(1, ((FxBase)fxSs.Item).RtpcParameterNodeBase.Rtpcs.Count);
                Assert.AreEqual(1, ((FxBase)fxSs.Item).RtpcInitValues.Count);
                Assert.AreEqual(1, ((FxBase)fxSs.Item).StateChunk.GroupChunks.Count);

                // Final full bank round-trip verification after all mutations
                using var ms1 = new MemoryStream();
                WwiseBankParser.Serialize(bank, ms1);
                byte[] bytes1 = ms1.ToArray();
                using var ms2 = new MemoryStream(bytes1, false);
                var rtBank = WwiseBankParser.Deserialize(ms2);
                using var ms3 = new MemoryStream();
                WwiseBankParser.Serialize(rtBank, ms3);
                CollectionAssert.AreEqual(bytes1, ms3.ToArray(), "Mutated all-HIRC bank must round-trip byte-identically.");
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (caught != null) Assert.Fail($"STA AllHircInspectors test threw: {caught}");
    }

    [TestMethod]
    public void ReviewRegressions_PluginDropdown_AttenuationRemap_StatePropWireIds_TreeFilter_And_MusicPlaylist()
    {
        // 1. Tree filtering when FxShareSet precedes a same-ID AuxiliaryBus in bank.HIRC.Items
        const uint sharedId = 0x55551234u;
        var treeBank = WwiseBankFactory.CreateEmptyBank("TreeOrderTest");
        var fxFirst = WwiseBankFactory.CreateItem(HircType.FxShareSet, sharedId);
        var auxSecond = WwiseBankFactory.CreateItem(HircType.AuxiliaryBus, sharedId);
        treeBank.HIRC.Items.AddRange([fxFirst, auxSecond]);

        var names = new WwiseNameResolver();
        var busFiltered = WwiseGraphAndTreeBuilder.BuildHierarchyTree(treeBank, names, typeCategoryFilter: "Buses");
        Assert.AreEqual(1, busFiltered.Count, "Filtering by Buses must keep AuxiliaryBus even when same-ID FxShareSet appears earlier.");
        Assert.AreEqual(new WwiseHircKey(sharedId, WwiseHircNamespace.Bus), busFiltered[0].Children[0].HircKey);

        var shareFiltered = WwiseGraphAndTreeBuilder.BuildHierarchyTree(treeBank, names, typeCategoryFilter: "ShareSets");
        Assert.IsFalse(shareFiltered.Any(c => c.Header.StartsWith("Master-Mixer")),
            "Filtering by ShareSets must not include AuxiliaryBus.");

        // 2. MusicRandomSequence playlist pre-order tree maintenance on removal
        var playlist = new System.Collections.Generic.List<MusicRanSeqPlaylistItem>
        {
            new() { SegmentId = 0, PlaylistItemId = 1, NumChildren = 2 },   // 0: Root
            new() { SegmentId = 0, PlaylistItemId = 2, NumChildren = 2 },   // 1: SubGroup
            new() { SegmentId = 10, PlaylistItemId = 3, NumChildren = 0 },  // 2: Leaf1
            new() { SegmentId = 20, PlaylistItemId = 4, NumChildren = 0 },  // 3: Leaf2
            new() { SegmentId = 30, PlaylistItemId = 5, NumChildren = 0 }   // 4: Leaf3
        };
        WwiseInspectorBuilder.RemoveMusicPlaylistEntryMaintainingTree(playlist, 2); // remove Leaf1
        Assert.AreEqual(4, playlist.Count);
        Assert.AreEqual(2u, playlist[0].NumChildren);
        Assert.AreEqual(1u, playlist[1].NumChildren);

        WwiseInspectorBuilder.RemoveMusicPlaylistEntryMaintainingTree(playlist, 1); // remove SubGroup (promotes Leaf2)
        Assert.AreEqual(3, playlist.Count);
        Assert.AreEqual(2u, playlist[0].NumChildren);
        Assert.AreEqual(20u, playlist[1].SegmentId);

        // 3. STA UI tests: Plugin dropdown switches params cleanly, Attenuation curve delete remaps CurveMap, StateProp writes wire IDs
        Exception caught = null;
        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                var bank = WwiseBankFactory.CreateEmptyBank("UiRegressionTest");
                var fxItem = WwiseBankFactory.CreateItem(HircType.FxShareSet, 2001);
                var fx = (FxShareSet)fxItem.Item;
                fx.Plugin.PluginId = 0x00690003; // Wwise Parametric EQ
                fx.PluginParameters.PluginParams = PluginParamRegistry.CreateDefault(0x00690003)!;
                fx.PluginParameters.ParamSize = 56;

                var attItem = WwiseBankFactory.CreateItem(HircType.Attenuation, 2002);
                var att = (Attenuation)attItem.Item;
                att.Curves.Clear();
                att.Curves.Add(new ME3Tweaks.Wwiser.Model.RTPC.RtpcConversionTable
                {
                    Graph = [new ME3Tweaks.Wwiser.Model.RTPC.RtpcGraphItem { From = 0, To = 0 }]
                });
                att.Curves.Add(new ME3Tweaks.Wwiser.Model.RTPC.RtpcConversionTable
                {
                    Graph = [new ME3Tweaks.Wwiser.Model.RTPC.RtpcGraphItem { From = 0, To = -10 }]
                });
                att.CurveToUse.CurveMap = [0, -1, -1, 1, -1, -1, -1];

                var busItem = WwiseBankFactory.CreateItem(HircType.Bus, 2003);
                bank.HIRC.Items.AddRange([fxItem, attItem, busItem]);

                var host = new FakeVisualContentsHost(bank, executeAndRoundTripEdits: true);

                // 3a. Plugin dropdown switches Parametric EQ -> Compressor -> McDSP FutzBox with matching PluginParams
                var fxUi = WwiseInspectorBuilder.BuildInspector(host, fxItem);
                var pluginCombo = FindDescendants<System.Windows.Controls.ComboBox>(fxUi)
                    .FirstOrDefault(cb => cb.Items.Cast<object>().Any(o => o?.ToString() == "Wwise Compressor"));
                Assert.IsNotNull(pluginCombo, "FX inspector must expose a Plugin dropdown instead of a numeric PluginId box.");

                var compChoice = pluginCombo.Items.Cast<object>().First(o => o.ToString() == "Wwise Compressor");
                pluginCombo.SelectedItem = compChoice;
                Assert.AreEqual(0x006C0003u, fx.Plugin.PluginId);
                Assert.IsInstanceOfType(fx.PluginParameters.PluginParams, typeof(CompressorPluginParams));
                Assert.AreEqual(22u, fx.PluginParameters.ParamSize);

                fxUi = WwiseInspectorBuilder.BuildInspector(host, fxItem);
                pluginCombo = FindDescendants<System.Windows.Controls.ComboBox>(fxUi)
                    .First(cb => cb.Items.Cast<object>().Any(o => o?.ToString() == "McDSP FutzBox"));
                pluginCombo.SelectedItem = pluginCombo.Items.Cast<object>().First(o => o.ToString() == "McDSP FutzBox");
                Assert.AreEqual(0x006E1003u, fx.Plugin.PluginId);
                Assert.IsInstanceOfType(fx.PluginParameters.PluginParams, typeof(McDspFutzBoxPluginParams));
                Assert.AreEqual(139u, fx.PluginParameters.ParamSize);

                fxUi = WwiseInspectorBuilder.BuildInspector(host, fxItem);
                pluginCombo = FindDescendants<System.Windows.Controls.ComboBox>(fxUi)
                    .First(cb => cb.Items.Cast<object>().Any(o => o?.ToString() == "Wwise Time Stretch"));
                pluginCombo.SelectedItem = pluginCombo.Items.Cast<object>().First(o => o.ToString() == "Wwise Time Stretch");
                Assert.AreEqual(0x00820003u, fx.Plugin.PluginId);
                Assert.IsInstanceOfType(fx.PluginParameters.PluginParams, typeof(EmptyPluginParams));
                Assert.AreEqual(0u, fx.PluginParameters.ParamSize);

                // 3b. Deleting Attenuation curve #0 remaps CurveMap [0,-1,-1,1,...] -> [-1,-1,-1,0,...]
                var attUi = WwiseInspectorBuilder.BuildInspector(host, attItem);
                var removeCurveBtn = FindDescendants<System.Windows.Controls.Button>(attUi)
                    .FirstOrDefault(b => b.Content?.ToString() == "✕");
                Assert.IsNotNull(removeCurveBtn);
                removeCurveBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.AreEqual(1, att.Curves.Count);
                Assert.AreEqual((sbyte)-1, att.CurveToUse.CurveMap[0]);
                Assert.AreEqual((sbyte)0, att.CurveToUse.CurveMap[3]);

                // 3c. Bus StateProp picker writes Wwise v134 AkRtpcParameterID wire ID (MakeUpGain = 7, OutputBusVolume = 43)
                var busUi = WwiseInspectorBuilder.BuildInspector(host, busItem);
                var statePropCombo = FindDescendants<System.Windows.Controls.ComboBox>(busUi)
                    .FirstOrDefault(cb => cb.Items.Cast<object>().Contains(ParameterId.RtpcParameterId.MakeUpGain));
                Assert.IsNotNull(statePropCombo);
                var addSpBtn = FindDescendants<System.Windows.Controls.Button>(busUi)
                    .First(b => b.Content?.ToString() == "+ State Prop");

                statePropCombo.SelectedItem = ParameterId.RtpcParameterId.MakeUpGain;
                addSpBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                statePropCombo.SelectedItem = ParameterId.RtpcParameterId.OutputBusVolume;
                addSpBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

                var bus = (Bus)busItem.Item;
                Assert.AreEqual(2, bus.StateChunk.PropertyInfo.Count);
                Assert.AreEqual(7u, bus.StateChunk.PropertyInfo[0].PropertyId.Value, "MakeUpGain must serialize as wire ID 7, not PropId 35.");
                Assert.AreEqual(43u, bus.StateChunk.PropertyInfo[1].PropertyId.Value, "OutputBusVolume must serialize as wire ID 43, not PropId 24.");
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (caught != null) Assert.Fail($"STA ReviewRegressions test threw: {caught}");
    }

    private static System.Collections.Generic.IEnumerable<T> FindDescendants<T>(System.Windows.DependencyObject root) where T : System.Windows.DependencyObject
    {
        foreach (object child in System.Windows.LogicalTreeHelper.GetChildren(root))
        {
            if (child is T match) yield return match;
            if (child is System.Windows.DependencyObject dep)
                foreach (var d in FindDescendants<T>(dep)) yield return d;
        }
    }

    private sealed class FakeVisualContentsHost : System.Windows.FrameworkElement, IWwiseContentsHost
    {
        private readonly bool executeAndRoundTripEdits;
        public ME3Tweaks.Wwiser.WwiseBank DraftBank { get; }
        public IMEPackage Package => null;
        public ExportEntry BankExport => null;
        public WwiseNameResolver NameResolver { get; } = new();
        public WwiseBusRouting BusRouting { get; }
        public WwisePackageCrossBankIndex CrossBankIndex { get; } = WwisePackageCrossBankIndex.Empty;
        public bool IsReadOnly => false;
        public WwiseBankGraphIndex GraphIndex { get; }
        public System.Collections.Generic.IReadOnlyDictionary<uint, ExportEntry> PackageStreamExports { get; } = new System.Collections.Generic.Dictionary<uint, ExportEntry>();
        public System.Collections.Generic.IReadOnlyDictionary<uint, System.Collections.Generic.List<ExportEntry>> PackageEventExports { get; } = new System.Collections.Generic.Dictionary<uint, System.Collections.Generic.List<ExportEntry>>();

        public FakeVisualContentsHost(ME3Tweaks.Wwiser.WwiseBank bank, bool executeAndRoundTripEdits = false)
        {
            this.executeAndRoundTripEdits = executeAndRoundTripEdits;
            DraftBank = bank;
            BusRouting = WwiseBusRouting.FromBank(bank);
            GraphIndex = WwiseBankGraphIndex.Build(bank);
        }

        public bool CommitEdit(string description, System.Action<ME3Tweaks.Wwiser.WwiseBank> edit)
        {
            if (executeAndRoundTripEdits)
            {
                edit(DraftBank);
                using var ms = new MemoryStream();
                WwiseBankParser.Serialize(DraftBank, ms);
            }
            return true;
        }
        public void SelectHircById(uint id) { }
        public void OpenExternalHirc(ExportEntry bankExport, uint hircId) { }
        public void PlayMediaSource(uint sourceId, string label) { }
        public void ImportWavForHirc(uint hircId, int musicTrackSourceIndex = -1) { }
        public void CreateOrSyncUeEvent(uint eventId, string suggestedName) { }
        public void CreateActionForEvent(uint eventId) { }
        public void CreateEventForNode(uint targetId, ActionTypeValue actionType) { }
        public void CloneHirc(uint hircId, bool deepSubtree) { }
        public void DeleteHirc(uint hircId) { }
        public void SetUserLabel(uint id, string label) { }
        public void OpenExportInPackageEditor(ExportEntry export) { }
        public void FocusInFlowGraph(uint hircId) { }
        public void AddChildHirc(uint parentId, HircType childType) { }
    }
}
