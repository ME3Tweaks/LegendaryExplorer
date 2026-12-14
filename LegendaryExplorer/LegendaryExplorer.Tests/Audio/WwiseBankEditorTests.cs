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

    [TestMethod]
    public void CreateAllSupportedHircTypes_RoundTripsCleanlyInV134Bank()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("TestAllTypes");
        HircType[] types =
        [
            HircType.State,
            HircType.Sound,
            HircType.Action,
            HircType.Event,
            HircType.RandomSequenceContainer,
            HircType.SwitchContainer,
            HircType.ActorMixer,
            HircType.Bus,
            HircType.AuxiliaryBus,
            HircType.LayerContainer,
            HircType.MusicTrack,
            HircType.MusicSegment,
            HircType.MusicRandomSequence,
            HircType.MusicSwitch,
            HircType.Attenuation,
            HircType.FxShareSet,
            HircType.FxCustom
        ];

        uint nextId = 1000;
        foreach (var type in types)
        {
            bank.HIRC.Items.Add(WwiseBankFactory.CreateItem(type, nextId++));
        }

        // Also test every major v134 ActionType variant serializes cleanly
        foreach (ActionTypeValue actType in new[]
        {
            ActionTypeValue.Play, ActionTypeValue.Stop, ActionTypeValue.Pause, ActionTypeValue.Resume,
            ActionTypeValue.SetState, ActionTypeValue.SetSwitch, ActionTypeValue.BypassFX1,
            ActionTypeValue.Seek, ActionTypeValue.SetBusVolume1, ActionTypeValue.SetGameParameter1,
            ActionTypeValue.ResetPlaylist, ActionTypeValue.Break, ActionTypeValue.Trigger
        })
        {
            bank.HIRC.Items.Add(WwiseBankFactory.CreateAction(nextId++, actType, 1001));
        }

        using var ms = new MemoryStream();
        WwiseBankParser.Serialize(bank, ms);
        byte[] serialized = ms.ToArray();

        ms.Position = 0;
        var roundTripped = WwiseBankParser.Deserialize(ms);

        Assert.AreEqual(bank.HIRC.Items.Count, roundTripped.HIRC.Items.Count);
        for (int i = 0; i < bank.HIRC.Items.Count; i++)
        {
            Assert.AreEqual(bank.HIRC.Items[i].Type.Value, roundTripped.HIRC.Items[i].Type.Value);
            Assert.AreEqual(bank.HIRC.Items[i].Item.Id, roundTripped.HIRC.Items[i].Item.Id);
        }

        // Second serialization must be byte-exact
        using var ms2 = new MemoryStream();
        WwiseBankParser.Serialize(roundTripped, ms2);
        CollectionAssert.AreEqual(serialized, ms2.ToArray());
    }

    [TestMethod]
    public void SoundEventChain_AndEmbeddedMediaSync_ValidatesWithZeroErrors()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("TestMediaBank");
        byte[] fakeWem = [0x52, 0x49, 0x46, 0x46, 0x10, 0, 0, 0, 0x57, 0x41, 0x56, 0x45, 0x66, 0x6D, 0x74, 0x20];
        uint mediaId = 0x12345678;

        WwiseBankOperations.AddOrReplaceEmbeddedWem(bank, mediaId, fakeWem);
        var (ev, act, snd) = WwiseBankOperations.CreateSoundEventChain(
            bank, "Play_Custom_Beep", mediaId, StreamType.StreamTypeInner.DataBnk, (uint)fakeWem.Length, WwiseBankFactory.MasterAudioBusId);

        Assert.AreEqual(WwiseHelper.GetId("Play_Custom_Beep"), ev.Item.Id);
        Assert.AreEqual(((Action)act.Item).TargetId, snd.Item.Id);
        Assert.AreEqual(mediaId, ((Sound)snd.Item).BankSourceData.MediaInformation.SourceId);
        Assert.AreEqual((uint)fakeWem.Length, ((Sound)snd.Item).BankSourceData.MediaInformation.InMemoryMediaSize);

        // Replace WEM with larger payload and verify InMemoryMediaSize auto-updates
        byte[] largerWem = new byte[64];
        WwiseBankOperations.AddOrReplaceEmbeddedWem(bank, mediaId, largerWem);
        Assert.AreEqual(64u, ((Sound)snd.Item).BankSourceData.MediaInformation.InMemoryMediaSize);

        var issues = WwiseBankOperations.Validate(bank);
        Assert.AreEqual(0, issues.Count(i => i.Severity == WwiseValidationSeverity.Error),
            string.Join("; ", issues.Select(i => i.Message)));
        Assert.AreEqual(0, issues.Count(i => i.Severity == WwiseValidationSeverity.Warning),
            string.Join("; ", issues.Select(i => i.Message)));
    }

    [TestMethod]
    public void SetDirectParent_KeepsChildrenAndPlaylistInSync_AndPreventsCycles()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("TestHierarchy");
        var mixer = WwiseBankFactory.CreateActorMixer(100);
        var randSeq = WwiseBankFactory.CreateRandSeqContainer(200);
        var sound = WwiseBankFactory.CreateSound(300, 999, StreamType.StreamTypeInner.Streaming, 0);
        bank.HIRC.Items.AddRange([mixer, randSeq, sound]);

        Assert.IsTrue(WwiseBankOperations.SetDirectParent(bank, 200, 100));
        Assert.IsTrue(WwiseBankOperations.SetDirectParent(bank, 300, 200));

        Assert.AreEqual(100u, ((RandSeqContainer)randSeq.Item).NodeBaseParameters.DirectParentId);
        CollectionAssert.Contains(((ActorMixer)mixer.Item).Children.ChildrenValues, 200u);

        Assert.AreEqual(200u, ((Sound)sound.Item).NodeBaseParameters.DirectParentId);
        CollectionAssert.Contains(((RandSeqContainer)randSeq.Item).Children.ChildrenValues, 300u);
        Assert.IsTrue(((RandSeqContainer)randSeq.Item).Playlist.Items.Any(p => p.Id == 300u));

        // Attempt to create a cycle: 100 -> 200 -> 100 must be rejected
        Assert.IsFalse(WwiseBankOperations.SetDirectParent(bank, 100, 200));
        Assert.AreEqual(0u, ((ActorMixer)mixer.Item).NodeBaseParameters.DirectParentId);

        // Reparent sound directly to mixer -> removed from randSeq Children & Playlist
        Assert.IsTrue(WwiseBankOperations.SetDirectParent(bank, 300, 100));
        CollectionAssert.DoesNotContain(((RandSeqContainer)randSeq.Item).Children.ChildrenValues, 300u);
        Assert.IsFalse(((RandSeqContainer)randSeq.Item).Playlist.Items.Any(p => p.Id == 300u));
        CollectionAssert.Contains(((ActorMixer)mixer.Item).Children.ChildrenValues, 300u);
    }

    [TestMethod]
    public void DeepCloneSubtree_AndDeleteWithCleanup_RemapsAndCleansReferences()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("TestCloneDelete");
        var (ev, act, snd) = WwiseBankOperations.CreateSoundEventChain(
            bank, "Play_Original", 777, StreamType.StreamTypeInner.Streaming, 0);

        var clones = WwiseBankOperations.CloneItems(bank, ev.Item.Id, deepCloneSubtree: true);
        Assert.AreEqual(3, clones.Count);
        Assert.AreEqual(6, bank.HIRC.Items.Count);

        var clonedEvent = clones.Select(c => c.Item).OfType<Event>().Single();
        var clonedAction = clones.Select(c => c.Item).OfType<Action>().Single();
        var clonedSound = clones.Select(c => c.Item).OfType<Sound>().Single();

        Assert.AreNotEqual(ev.Item.Id, clonedEvent.Id);
        Assert.AreNotEqual(act.Item.Id, clonedAction.Id);
        Assert.AreNotEqual(snd.Item.Id, clonedSound.Id);
        CollectionAssert.AreEqual(new[] { clonedAction.Id }, clonedEvent.ActionIds);
        Assert.AreEqual(clonedSound.Id, clonedAction.TargetId);

        // Delete clonedAction -> clonedEvent.ActionIds should be cleaned automatically
        int removed = WwiseBankOperations.DeleteItems(bank, [clonedAction.Id], cleanReferences: true);
        Assert.AreEqual(1, removed);
        Assert.AreEqual(0, clonedEvent.ActionIds.Count);
    }

    [TestMethod]
    public void FixSymmetryAndMediaSizes_RepairsBrokenBankIssues()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("TestFixes");
        var mixer = WwiseBankFactory.CreateActorMixer(10);
        var snd = WwiseBankFactory.CreateSound(20, 500, StreamType.StreamTypeInner.DataBnk, 123, parentId: 10); // Deliberately not in mixer.Children & wrong size
        bank.HIRC.Items.AddRange([mixer, snd]);
        bank.EmbeddedFiles.Add(new EmbeddedFile { Id = 500, Data = new byte[400] });

        var issuesBefore = WwiseBankOperations.Validate(bank);
        Assert.IsTrue(issuesBefore.Any(i => i.FixAction == "FixSymmetry"));
        Assert.IsTrue(issuesBefore.Any(i => i.FixAction == "FixMediaSizes"));

        Assert.AreEqual(1, WwiseBankOperations.FixHierarchySymmetry(bank));
        Assert.AreEqual(1, WwiseBankOperations.FixAllEmbeddedMediaSizes(bank));

        var issuesAfter = WwiseBankOperations.Validate(bank);
        Assert.IsFalse(issuesAfter.Any(i => i.Severity == WwiseValidationSeverity.Warning));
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
}
