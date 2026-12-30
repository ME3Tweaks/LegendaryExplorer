using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FontAwesome5;
using LegendaryExplorer.MainWindow;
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
using NAudio.Wave;
using NSubstitute;
using Action = ME3Tweaks.Wwiser.Model.Hierarchy.Action;
using MenuItem = System.Windows.Controls.MenuItem;
using MessageBoxResult = System.Windows.MessageBoxResult;
using Sound = ME3Tweaks.Wwiser.Model.Hierarchy.Sound;

namespace LegendaryExplorer.Tests.Audio;

[TestClass]
public class WwiseBankEditorTests
{
    [ClassInitialize]
    public static void Initialize(TestContext _) => LegendaryExplorerCoreLib.InitLib(TaskScheduler.Default);

    // Core authoring operations are covered in LegendaryExplorerCore.Tests/WwiseBankAuthoringTests.cs.

    [TestMethod]
    public void Paste_AfterUnloadingSource_IsOneUndoableEditAndCanBeRepeated()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestWwisePaste.pcc", MEGame.LE3);
        var source = new WwiseBankEditorState();
        source.Load(WwisePackageSync.CreateNewBankExport(pkg, "Wwise_Source"));
        source.PerformEdit("Create chain", bank =>
            WwiseBankOperations.CreateSoundEventChain(bank, "Play_Test", 123, StreamType.StreamTypeInner.Streaming, 0));
        var selection = new WwiseHircSelection(source.Draft, source.Draft.HIRC.Items.Select(WwiseBankOperations.GetHircKey));
        source.Unload();

        var destination = new WwiseBankEditorState();
        destination.Load(WwisePackageSync.CreateNewBankExport(pkg, "Wwise_Destination"));
        Assert.IsTrue(destination.PerformEdit("Paste", bank => selection.Paste(bank)));
        Assert.AreEqual(3, destination.Draft.HIRC.Items.Count);
        Assert.IsTrue(destination.Undo());
        Assert.AreEqual(0, destination.Draft.HIRC?.Items.Count ?? 0);
        Assert.IsFalse(destination.IsDirty);
        Assert.IsTrue(destination.Redo());

        var first = destination.Draft.HIRC.Items;
        var action = (Action)first[1].Item;
        Assert.AreEqual(destination.Draft.BKHD.SoundBankId, action.BankData.BankId);
        Assert.AreEqual(first[0].Item.Id, action.TargetId);
        Assert.AreEqual(action.Id, ((Event)first[2].Item).ActionIds.Single());
        destination.PerformEdit("Disconnect", _ => action.TargetId = 0);
        Assert.IsTrue(destination.PerformEdit("Paste", bank => selection.Paste(bank)));
        Assert.AreEqual(6, first.Select(i => i.Item.Id).Distinct().Count());
        Assert.AreEqual(first[3].Item.Id, ((Action)first[4].Item).TargetId);
        Assert.AreEqual(first[4].Item.Id, ((Event)first[5].Item).ActionIds.Single());
        Assert.AreEqual(0u, action.TargetId);
    }

    [TestMethod]
    public void EditorState_SuccessfulApplyClearsBothHistoryStacks()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestWwiseDirty.pcc", MEGame.LE3);
        var state = new WwiseBankEditorState();
        state.Load(WwisePackageSync.CreateNewBankExport(pkg, "Wwise_Dirty_Bank"));

        Assert.IsTrue(state.PerformEdit("A", b => b.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(100))));
        Assert.IsTrue(state.PerformEdit("B", b => b.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(200))));
        Assert.IsTrue(state.Undo());
        Assert.IsTrue(state.CanUndo);
        Assert.IsTrue(state.CanRedo);
        state.ApplyToPackage();
        Assert.IsFalse(state.IsDirty);
        Assert.IsFalse(state.CanUndo);
        Assert.IsFalse(state.CanRedo);
        Assert.IsEmpty(state.UndoDescriptions);
        Assert.IsEmpty(state.RedoDescriptions);
        Assert.IsTrue(state.PerformEdit("C", b => b.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(300))));
        Assert.IsTrue(state.Undo());
        Assert.IsFalse(state.IsDirty);
        Assert.AreEqual(100u, state.Draft.HIRC.Items.Single().Item.Id);
        Assert.IsTrue(state.Redo());
        Assert.IsTrue(state.IsDirty);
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
        Assert.IsEmpty(state.UndoDescriptions);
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
    public void EditorState_RetryRecreatesRolledBackEventAndResolvesPendingLink()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("RetryPair.pcc", MEGame.LE3);
        var bank = WwisePackageSync.CreateNewBankExport(pkg, "RetryBank");
        var state = new WwiseBankEditorState();
        state.Load(bank);
        var pending = new PendingWwiseEvent(100, "Play_First");
        state.PerformEdit("Create first", b => b.HIRC.Items.AddRange([
            WwiseBankFactory.CreateEvent(100), WwiseBankFactory.CreateEvent(101)
        ]), new PendingPackageChange("Create first") { Events = [pending] });
        bool fail = true;
        state.PerformEdit("Later change", _ => { }, new PendingPackageChange("Later change", _ =>
        {
            if (fail) throw new IOException("Simulated failure");
        }));
        var source = WwiseExportIndex.Build(pkg).WithChanges(bank, state.PendingChanges).Events[100].Single();
        state.PerformEdit("Relink", _ => { }, new PendingPackageChange("Relink") { EventLinks = [new(source, 101)] });

        Assert.ThrowsExactly<IOException>(() => state.ApplyToPackage());
        Assert.IsTrue(state.IsDirty);
        Assert.HasCount(3, state.UndoDescriptions);
        Assert.IsEmpty(WwisePackageSync.FindWwiseEventExports(pkg, 100));
        Assert.IsNull(pending.WrittenExport);
        Assert.AreSame(pending, WwiseExportIndex.Build(pkg).WithChanges(bank, state.PendingChanges).Events[101].Single().PendingEvent);
        fail = false;
        state.ApplyToPackage();
        Assert.AreSame(pending.WrittenExport, WwisePackageSync.FindWwiseEventExports(pkg, 101).Single());
        Assert.IsEmpty(WwisePackageSync.FindWwiseEventExports(pkg, 100));
        Assert.IsFalse(state.IsDirty);
        Assert.IsFalse(state.CanUndo);
    }

    [TestMethod]
    [DataRow(MEGame.LE2)]
    [DataRow(MEGame.LE3)]
    public async Task Apply_RejectsForeignEventBeforeWritingAudioAndRollsBackLaterFailures(MEGame game)
    {
        var folder = Directory.CreateTempSubdirectory("LEX_Apply_");
        try
        {
            string path = Path.Combine(folder.FullName, "Test.pcc");
            string afc = Path.Combine(folder.FullName, folder.Name + ".afc");
            var wem = await TestWemAsync(game);
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage(path, game);
            var a = WwisePackageSync.CreateNewBankExport(pkg, "BankA");
            var b = WwisePackageSync.CreateNewBankExport(pkg, "BankB");
            uint id = WwiseHelper.GetId("Play_Shared");
            var foreign = WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, a, "Play_Shared", id);
            var original = foreign.Data;
            var state = new WwiseBankEditorState();
            state.Load(b);
            void Import(string name) => state.PerformEdit("Import", bank =>
                WwiseBankOperations.CreateSoundEventChain(bank, name, 444, StreamType.StreamTypeInner.Streaming, 0),
                new PendingPackageChange("Import")
                {
                    Streams = [new(444, "MyStream", wem, folder.Name)],
                    Events = [new(WwiseHelper.GetId(name), name)]
                });
            var counts = (pkg.NameCount, pkg.ImportCount, pkg.ExportCount);
            foreach (string name in new[] { "Play_Shared", "BankB" })
            {
                Import(name);
                Assert.ThrowsExactly<InvalidOperationException>(() => state.ApplyToPackage());
                Assert.IsTrue(state.IsDirty);
                Assert.IsFalse(File.Exists(afc));
                Assert.AreEqual(0, WwisePackageSync.SyncExistingEventExportsForBank(pkg, b, state.Draft));
                state.Revert();
                Assert.AreEqual(counts, (pkg.NameCount, pkg.ImportCount, pkg.ExportCount));
                CollectionAssert.AreEqual(original, foreign.Data);
            }

            File.WriteAllBytes(afc, wem);
            Import("Play_Own");
            state.PerformEdit("Late failure", _ => { }, new PendingPackageChange("Fail", bank =>
            {
                Assert.AreEqual(2 * wem.Length, File.ReadAllBytes(afc).Length);
                Assert.IsNotNull(WwisePackageSync.FindWwiseStreamExport(pkg, 444));
                bank.ObjectName = "Changed";
                throw new IOException();
            }));
            Assert.ThrowsExactly<IOException>(() => state.ApplyToPackage());
            Assert.IsFalse(pkg.IsInEditScope);
            Assert.AreEqual(counts, (pkg.NameCount, pkg.ImportCount, pkg.ExportCount));
            Assert.AreEqual("BankB", b.ObjectName.Instanced);
            Assert.IsNull(WwisePackageSync.FindWwiseStreamExport(pkg, 444));
            CollectionAssert.AreEqual(wem, File.ReadAllBytes(afc));
            Assert.IsTrue(state.Undo());
            AssertApplies(state);
            Assert.AreEqual(2 * wem.Length, File.ReadAllBytes(afc).Length);
            Assert.AreEqual(1, pkg.Exports.Count(e => e.ClassName == "WwiseStream"));
            CollectionAssert.AreEqual(original, foreign.Data);
        }
        finally { folder.Delete(true); }
    }

    [TestMethod]
    [DataRow(MEGame.LE2)]
    [DataRow(MEGame.LE3)]
    public async Task Apply_ReconcilesExistingEventAudioAndPreservesExtraLinksAfterReopen(MEGame game)
    {
        var folder = Directory.CreateTempSubdirectory("LEX_Events_");
        try
        {
            string path = Path.Combine(folder.FullName, "Event.pcc");
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage(path, game);
            var bank = WwisePackageSync.CreateNewBankExport(pkg, "EventBank");
            var wem = await TestWemAsync(game);
            var old = WwisePackageSync.CreateWwiseStreamExport(pkg, bank, "Old", 200, wem);
            var extra = WwisePackageSync.CreateWwiseStreamExport(pkg, bank, "Extra", 400, wem);
            var state = new WwiseBankEditorState();
            state.Load(bank);
            state.PerformEdit("Initial audio", b =>
            {
                WwiseBankOperations.CreateSoundEventChain(b, "Play_Test", 200, StreamType.StreamTypeInner.Streaming, 0);
                WwiseBankOperations.CreateSoundEventChain(b, "Play_Other", 400, StreamType.StreamTypeInner.Streaming, 0);
            });
            AssertApplies(state);
            uint id = WwiseHelper.GetId("Play_Test");
            var ev = WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, bank, "Play_Test", id, [old, extra], 123);
            var other = WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, bank, "Play_Other",
                WwiseHelper.GetId("Play_Other"), [extra], 321);
            var untouched = other.Data;
            void Assign(uint sid, PendingPackageChange change = null) => state.PerformEdit("Assign audio", b =>
                b.HIRC.Items.Select(i => i.Item).OfType<Sound>().First().BankSourceData.MediaInformation.SourceId = sid, change);
            int[] Links(ExportEntry e) => game == MEGame.LE3
                ? e.GetBinaryData<WwiseEvent>().Links.Single().WwiseStreams.ToArray()
                : e.GetProperty<ArrayProperty<StructProperty>>("References").Single().GetProp<StructProperty>("Relationships")
                    .GetProp<ArrayProperty<ObjectProperty>>("Streams").Select(p => p.Value).ToArray();

            Assign(300, new PendingPackageChange("New audio") { Streams = [new(300, "New", wem)] });
            AssertApplies(state);
            var added = WwisePackageSync.FindWwiseStreamExport(pkg, 300);
            pkg.Save(path, compress: false);
            using var copy = MEPackageHandler.OpenMEPackage(path, forceLoadFromDisk: true);
            var saved = copy.GetUExport(ev.UIndex);
            CollectionAssert.AreEquivalent(new[] { extra.UIndex, added.UIndex }, Links(saved));
            Assert.AreEqual(300u, WwisePackageSync.CollectReachableStreamIds(
                WwiseBankEditorState.PrepareBank(copy.GetUExport(bank.UIndex)).Draft, id).Single());
            if (game == MEGame.LE3)
                Assert.AreEqual(WwiseMedia.GetAudioInfo(wem).GetLength().TotalSeconds, saved.GetProperty<FloatProperty>("DurationSeconds").Value, 0.01);
            CollectionAssert.AreEqual(untouched, other.Data);

            // A graph-only reroute has no pending export creation.
            Assign(200);
            AssertApplies(state);
            CollectionAssert.AreEquivalent(new[] { old.UIndex, extra.UIndex }, Links(ev));
            if (game == MEGame.LE3) ev.WriteProperty(new FloatProperty(123, "DurationSeconds"));
            Assert.IsTrue(state.ReplaceStream(200, wem, null));
            Assert.IsTrue(state.Undo());
            Assert.IsTrue(state.Redo());
            AssertApplies(state);
            if (game == MEGame.LE3) Assert.IsTrue(ev.GetProperty<FloatProperty>("DurationSeconds").Value < 2);
            Assign(0);
            AssertApplies(state);
            CollectionAssert.AreEqual(new[] { extra.UIndex }, Links(ev));
            Assert.IsNull(ev.GetProperty<FloatProperty>("DurationSeconds"));
            CollectionAssert.AreEqual(untouched, other.Data);
        }
        finally { folder.Delete(true); }
    }

    [TestMethod]
    [DataRow(MEGame.LE2)]
    [DataRow(MEGame.LE3)]
    public void EventProjection_DoesNotPairWithAnotherBankAndTracksOwnershipChanges(MEGame game)
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("Owners.pcc", game);
            var a = WwisePackageSync.CreateNewBankExport(pkg, "First");
            var b = WwisePackageSync.CreateNewBankExport(pkg, "Second");
            uint id = WwiseHelper.GetId("Play_Test");
            var ev = WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, a, "Play_Test", id);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                state.Load(b);
                state.PerformEdit("Add event", bank => WwiseBankOperations.CreateSoundEventChain(bank,
                    "Play_Test", 200, StreamType.StreamTypeInner.Streaming, 0));
                window.SelectHircById(id);
                Assert.IsTrue(window.ValidationIssues.Any(i => i.Message.Contains("no matching WwiseEvent")));
                Assert.IsFalse(window.GraphNodes.Any(n => n.Export == ev));
                AssertApplies(state);
                Assert.AreSame(a, WwisePackageSync.GetLinkedBankExport(ev));
                WwisePackageSync.WriteWwiseEventExport(ev, b, id, [], null);
                window.HandleUpdate([new PackageUpdate(PackageChange.ExportData, ev.UIndex)]);
                Assert.IsTrue(window.GraphNodes.Any(n => n.Export == ev));
                Assert.IsFalse(window.ValidationIssues.Any(i => i.Message.Contains("no matching WwiseEvent")));
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void EditorState_PairingDoesNotOverwriteAnEventMovedToAnotherBank()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("ChangedOwner.pcc", MEGame.LE3);
        var bank = WwisePackageSync.CreateNewBankExport(pkg, "FirstBank");
        var other = WwisePackageSync.CreateNewBankExport(pkg, "OtherBank");
        var ev = WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, bank, "Play_First", 100);
        var state = new WwiseBankEditorState();
        state.Load(bank);
        state.PerformEdit("Unlink", _ => { }, new PendingPackageChange("Unlink") { EventLinks = [new(ev, 0)] });
        WwisePackageSync.WriteWwiseEventExport(ev, other, 200, [], null);
        Assert.ThrowsExactly<InvalidOperationException>(() => state.ApplyToPackage());
        Assert.AreSame(other, WwisePackageSync.GetLinkedBankExport(ev));
        Assert.AreEqual(200u, WwisePackageSync.GetEventId(ev));
        Assert.IsTrue(state.Undo());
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

        var (nodes, conns) = WwiseGraphAndTreeBuilder.BuildGraph(state.Draft, pkg, resolver, routing, true, null, issues);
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
        var (nodes, conns) = WwiseGraphAndTreeBuilder.BuildGraph(bank, null, resolver, routing, false, null, []);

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

        var (nodes, conns) = WwiseGraphAndTreeBuilder.BuildGraph(bank, null, new WwiseNameResolver(), WwiseBusRouting.FromBank(bank), false, null, []);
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
        var (nodes, conns) = WwiseGraphAndTreeBuilder.BuildGraph(bank, null, resolver, routing, false, null, []);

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
            var (nodes, conns) = WwiseGraphAndTreeBuilder.BuildGraph(prepared.Draft, pkg, resolver, routing, true, null, issues);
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
            false, null, []);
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
            false, null, []);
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
            false, null, []);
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
    public void ScopedFlowGraph_IsolatesSingleEventAndExpandsEntireContainer()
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

        // 1. Focusing on Play_Impact_0 should pull in Event + Action + RandSeq + its 20 sounds + attached FxShareSet 9999 (24 nodes), NOT all 347!
        var evScope = WwiseGraphAndTreeBuilder.CollectScopedHircIds(index, resolver, firstEventId, null);
        Assert.AreEqual(24, evScope.HircIds.Count);
        Assert.IsTrue(evScope.HircIds.Contains(sampleSoundId));
        Assert.IsTrue(evScope.HircIds.Contains(9999u));

        var (scopedNodes, scopedConns) = WwiseGraphAndTreeBuilder.BuildGraph(
            bank, null, resolver, WwiseBusRouting.FromBank(bank), false, null, [], allowedHircIds: evScope.HircIds);
        Assert.AreEqual(24, scopedNodes.Count);
        Assert.AreEqual(23, scopedConns.Count);
        Assert.IsTrue(scopedConns.Any(c => c.Kind == WwiseConnectionKind.EffectFx && c.From.Owner.Id == sampleSoundId && c.To.Owner.Id == 9999));

        // The mixer includes all 315 descendants and the attached effect, beyond either former node cap.
        var rootScope = WwiseGraphAndTreeBuilder.CollectScopedHircIds(index, resolver, 100, null);
        Assert.HasCount(317, rootScope.HircKeys);
        Assert.Contains(9999u, rootScope.HircIds);
    }

    [TestMethod]
    public void ScopedFlowGraph_IncludesDeepChildrenAndAllTriggers()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("DeepFlow");
        for (uint id = 1; id <= 10; id++)
            bank.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(id, id - 1));
        for (int i = 0; i < 30; i++)
            WwiseBankOperations.CreateEventForTarget(bank, 1, ActionTypeValue.Play, $"Play_{i}");

        var scope = WwiseGraphAndTreeBuilder.CollectScopedHircIds(
            WwiseBankGraphIndex.Build(bank), new WwiseNameResolver(), 1, null);
        Assert.HasCount(70, scope.HircKeys);
        Assert.Contains(10u, scope.HircIds);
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
            bank, null, names, routing, showPackageExports: false,
            savedLocations: null, issues: null, allowedHircIds: scope.HircIds);
        Assert.IsTrue(conns.Any(c =>
            c.Kind == WwiseConnectionKind.SourcePlugin &&
            c.From.Owner.Id == silenceSnd.Id &&
            c.To.Owner.Id == silenceFxId));
    }

    [TestMethod]
    public void GraphMediaLinks_AreVariableForStreamsAndSourcePlugins()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("MediaLinks.pcc", MEGame.LE3);
        var bank = WwiseBankFactory.CreateEmptyBank("MediaLinks");
        var stream = ExportCreator.CreateExport(pkg, "TestStream", "WwiseStream");
        stream.WriteProperty(new IntProperty(501, "Id"));
        var streamed = WwiseBankFactory.CreateSound(300, 501, StreamType.StreamTypeInner.Streaming, 0);
        var silence = WwiseBankFactory.CreateSound(301, 600, StreamType.StreamTypeInner.DataBnk, 0);
        ((Sound)silence.Item).BankSourceData.Plugin.PluginId = 0x00650002; // Wwise Silence
        var silenceFx = WwiseBankFactory.CreateItem(HircType.FxCustom, 600);
        ((FxCustom)silenceFx.Item).Plugin.PluginId = 0x00650002;
        var track = WwiseBankFactory.CreateMusicTrack(302, 501);
        bank.HIRC.Items.AddRange([streamed, silence, silenceFx, track]);

        (System.Collections.Generic.List<WwiseGraphNode> Nodes, System.Collections.Generic.List<WwiseGraphConnection> Conns) Build(bool showVariableLinks) =>
            WwiseGraphAndTreeBuilder.BuildGraph(bank, pkg, new WwiseNameResolver(), WwiseBusRouting.FromBank(bank),
                showPackageExports: true, savedLocations: null, issues: [], showVariableLinks: showVariableLinks);

        var (nodes, conns) = Build(true);
        Assert.AreEqual(3, conns.Count);
        foreach (var c in conns)
        {
            Assert.AreEqual(WwiseLinkCategory.Variable, c.Category);
            CollectionAssert.Contains(c.From.Owner.BottomOutputs, c.From);
            CollectionAssert.Contains(c.To.Owner.TopInputs, c.To);
            Assert.IsTrue(c.To.Owner.IsVariableNode);
            Assert.IsTrue(c.To.Owner.Location.Y > c.From.Owner.Location.Y + WwiseGraphLayout.EstimateNodeSize(c.From.Owner).Height);
        }
        Assert.AreEqual(WwiseConnectionKind.SourcePlugin, conns.Single(c => c.From.Owner.Id == 301).Kind);
        Assert.AreEqual(WwiseConnectionKind.MediaStream, conns.Single(c => c.From.Owner.Id == 300).Kind);
        Assert.AreSame(stream, conns.Single(c => c.From.Owner.Id == 300).To.Owner.Export);
        Assert.AreEqual(WwiseConnectionKind.MediaStream, conns.Single(c => c.From.Owner.Id == 302).Kind);

        var (hiddenNodes, hiddenConns) = Build(false);
        Assert.IsEmpty(hiddenConns);
        Assert.IsFalse(hiddenNodes.Any(n => n.IsExportNode));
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
            bankA, pkg, names, routing, showPackageExports: false,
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
            bank, null, names, routing, showPackageExports: false,
            savedLocations: null, issues: null, allowedHircKeys: fxScope.HircKeys);
        Assert.AreEqual(2, fxNodes.Count(n => n.Id == sharedId), "AuxiliaryBus and FxShareSet must appear as two distinct graph nodes.");
        Assert.IsTrue(fxConns.Any(c =>
            c.Kind == WwiseConnectionKind.EffectFx &&
            c.From.Owner.HircKey == auxKey &&
            c.To.Owner.HircKey == fxKey));

        var stateScope = WwiseGraphAndTreeBuilder.CollectScopedHircKeys(index, names, stateBusKey, null);
        Assert.IsTrue(stateScope.HircKeys.Contains(stateKey));
        var (_, stateConns) = WwiseGraphAndTreeBuilder.BuildGraph(
            bank, null, names, routing, showPackageExports: false,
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

    [TestMethod]
    public void GraphLinkCategories_SeparatesFlowHierarchyAndVariableSlotsOnSoundAndActorMixer()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("LinkCategoriesTest");

        var rootMixer = WwiseBankFactory.CreateActorMixer(100);
        var subMixer = WwiseBankFactory.CreateActorMixer(101);
        var randSeq = WwiseBankFactory.CreateRandSeqContainer(200);
        var soundUnderRand = WwiseBankFactory.CreateSound(301, 501, StreamType.StreamTypeInner.Streaming, 0);
        var soundUnderMixer = WwiseBankFactory.CreateSound(302, 502, StreamType.StreamTypeInner.Streaming, 0);
        var masterBus = WwiseBankFactory.CreateBus(400, 0);
        var sfxBus = WwiseBankFactory.CreateBus(401, 400);
        var fxShareSet = WwiseBankFactory.CreateItem(HircType.FxShareSet, 600);
        ((FxShareSet)fxShareSet.Item).Plugin.PluginId = 0x006A0003; // Wwise Delay
        var attenuation = WwiseBankFactory.CreateAttenuation(601);
        var stateObj = WwiseBankFactory.CreateState(602);

        bank.HIRC.Items.AddRange([rootMixer, subMixer, randSeq, soundUnderRand, soundUnderMixer, masterBus, sfxBus, fxShareSet, attenuation, stateObj]);

        // Hierarchy: rootMixer -> subMixer -> randSeq, and subMixer -> soundUnderMixer
        WwiseBankOperations.SetDirectParent(bank, 101, 100);
        WwiseBankOperations.SetDirectParent(bank, 200, 101);
        WwiseBankOperations.SetDirectParent(bank, 302, 101);

        // Flow: randSeq -> soundUnderRand
        WwiseBankOperations.SetDirectParent(bank, 301, 200);

        // Flow triggers: Event1 -> Action1 -> randSeq, Event2 -> Action2 -> soundUnderMixer
        var (evRand, actRand) = WwiseBankOperations.CreateEventForTarget(bank, 200, ActionTypeValue.Play, "Play_Rand");
        var (evSnd, actSnd) = WwiseBankOperations.CreateEventForTarget(bank, 302, ActionTypeValue.Play, "Play_DirectSound");

        // Variable links on subMixer: Effect FX, Attenuation, State
        var subNbp = ((ActorMixer)subMixer.Item).NodeBaseParameters;
        subNbp.FxParams.FxChunks.Add(new ME3Tweaks.Wwiser.Model.ParameterNode.FxChunk { FxIndex = 0, Id = 600, IsShareSet = true });
        subNbp.InitialParams62.AddParameter(ME3Tweaks.Wwiser.Model.ParameterNode.PropId.AttenuationID,
            ME3Tweaks.Wwiser.Model.ParameterNode.InitialParamsV62.ParameterValue.FromRawUInt(601));
        subNbp.StateChunk.GroupChunks.Add(new ME3Tweaks.Wwiser.Model.State.StateGroupChunk
        {
            Id = 1234,
            StateGroup = new ME3Tweaks.Wwiser.Model.State.StateGroup
            {
                States = [new ME3Tweaks.Wwiser.Model.State.State { Id = 5678, StateInstanceId = 602 }]
            }
        });

        // Output Bus override on soundUnderMixer: buses live in the Init bank, so this must not produce a wire even when the bus is local
        ((Sound)soundUnderMixer.Item).NodeBaseParameters.OverrideBusId = 401;

        var resolver = new WwiseNameResolver();
        var routing = WwiseBusRouting.FromBank(bank);
        var (nodes, conns) = WwiseGraphAndTreeBuilder.BuildGraph(bank, null, resolver, routing,
            showPackageExports: false, savedLocations: null, issues: []);

        // 1. On soundUnderMixer (302), Flow trigger (Action -> Sound) and Hierarchy parent (Actor-Mixer -> Sound)
        // MUST arrive on completely separate input pins and categories!
        var triggerToSound = conns.Single(c => c.From.Owner.Id == actSnd.Item.Id && c.To.Owner.Id == 302);
        var mixerToSound = conns.Single(c => c.From.Owner.Id == 101 && c.To.Owner.Id == 302);
        Assert.AreEqual(WwiseLinkCategory.Flow, triggerToSound.Category);
        Assert.AreEqual(WwisePinKind.FlowIn, triggerToSound.To.Kind);
        Assert.AreEqual(WwiseLinkCategory.Hierarchy, mixerToSound.Category);
        Assert.AreEqual(WwisePinKind.HierarchyIn, mixerToSound.To.Kind);
        Assert.AreNotSame(triggerToSound.To, mixerToSound.To, "Flow trigger and Actor-Mixer hierarchy must occupy distinct input slots on Sound.");
        Assert.IsNull(triggerToSound.DashArray, "HIRC Flow wires must be solid.");
        Assert.AreSame(WwisePalette.HierarchyDashArray, mixerToSound.DashArray, "Hierarchy wires must use the Hierarchy dash pattern.");

        // 2. Flow chain: Event -> Action -> RandSeq -> Sound
        var evToAct = conns.Single(c => c.From.Owner.Id == evRand.Item.Id && c.To.Owner.Id == actRand.Item.Id);
        var actToRand = conns.Single(c => c.From.Owner.Id == actRand.Item.Id && c.To.Owner.Id == 200);
        var randToSnd = conns.Single(c => c.From.Owner.Id == 200 && c.To.Owner.Id == 301);
        Assert.AreEqual(WwiseLinkCategory.Flow, evToAct.Category);
        Assert.AreEqual(WwiseLinkCategory.Flow, actToRand.Category);
        Assert.AreEqual(WwiseLinkCategory.Flow, randToSnd.Category);
        Assert.AreEqual(WwiseConnectionKind.PlaybackChild, randToSnd.Kind);
        Assert.AreEqual(WwisePinKind.FlowChildrenOut, randToSnd.From.Kind);
        Assert.AreEqual(WwisePinKind.FlowIn, randToSnd.To.Kind);

        // 3. Hierarchy chains: ActorMixer -> child ActorMixer -> RandSeq, and Child Bus -> Parent Bus
        var mixerToSub = conns.Single(c => c.From.Owner.Id == 100 && c.To.Owner.Id == 101);
        var subToRand = conns.Single(c => c.From.Owner.Id == 101 && c.To.Owner.Id == 200);
        var busToMaster = conns.Single(c => c.From.Owner.Id == 401 && c.To.Owner.Id == 400);
        Assert.AreEqual(WwiseLinkCategory.Hierarchy, mixerToSub.Category);
        Assert.AreEqual(WwiseConnectionKind.HierarchyParent, mixerToSub.Kind);
        Assert.AreEqual(WwisePinKind.HierarchyChildrenOut, mixerToSub.From.Kind);
        Assert.AreEqual(WwisePinKind.HierarchyIn, mixerToSub.To.Kind);
        Assert.AreEqual(WwiseLinkCategory.Hierarchy, subToRand.Category);
        Assert.AreNotSame(actToRand.To, subToRand.To, "RandSeq must separate Flow trigger input from Actor-Mixer hierarchy input.");
        Assert.AreEqual(WwiseLinkCategory.Hierarchy, busToMaster.Category);
        Assert.AreEqual(WwiseConnectionKind.BusHierarchy, busToMaster.Kind);

        // 4. Variable links: Actor-Mixer -> Effect FX, Attenuation, State
        var mixerToFx = conns.Single(c => c.From.Owner.Id == 101 && c.To.Owner.Id == 600);
        var mixerToAtt = conns.Single(c => c.From.Owner.Id == 101 && c.To.Owner.Id == 601);
        var mixerToState = conns.Single(c => c.From.Owner.Id == 101 && c.To.Owner.Id == 602);
        foreach (var vc in new[] { mixerToFx, mixerToAtt, mixerToState })
        {
            Assert.AreEqual(WwiseLinkCategory.Variable, vc.Category);
            Assert.AreSame(WwisePalette.VariableDashArray, vc.DashArray);
            CollectionAssert.Contains(vc.From.Owner.BottomOutputs, vc.From, "Variable outputs must be on the bottom edge.");
            CollectionAssert.Contains(vc.To.Owner.TopInputs, vc.To, "Variable inputs must attach to the top edge.");
        }
        Assert.AreEqual(WwiseConnectionKind.EffectFx, mixerToFx.Kind);
        Assert.AreEqual(WwiseConnectionKind.AttenuationLink, mixerToAtt.Kind);
        Assert.AreEqual(WwiseConnectionKind.StateLink, mixerToState.Kind);
        Assert.IsFalse(conns.Any(c => c.From.Owner.Id == 302 && c.To.Owner.Id == 401), "Output Bus overrides must not be drawn as wires.");

        // 4b. Dedicated Variable nodes use the Variable pill shape and sit vertically BELOW their owner!
        var byId = nodes.ToDictionary(n => n.Id);
        Assert.IsFalse(byId[101].IsVariableNode);
        Assert.IsFalse(byId[401].IsVariableNode);
        Assert.IsTrue(byId[401].HasTopInputs, "Bus must expose a top Variable input for Routed In.");
        Assert.IsTrue(byId[600].IsVariableNode);
        Assert.IsTrue(byId[601].IsVariableNode);
        Assert.IsTrue(byId[602].IsVariableNode);

        double subMixerBottom = byId[101].Location.Y + WwiseGraphLayout.EstimateNodeSize(byId[101]).Height;
        Assert.IsTrue(byId[600].Location.Y > subMixerBottom, "Effect FX must sit vertically below Actor-Mixer.");
        Assert.IsTrue(byId[601].Location.Y > subMixerBottom, "Attenuation must sit vertically below Actor-Mixer.");
        Assert.IsTrue(byId[602].Location.Y > subMixerBottom, "State must sit vertically below Actor-Mixer.");
        Assert.IsTrue(byId[600].Location.X < byId[601].Location.X && byId[601].Location.X < byId[602].Location.X,
            "Docked Variable pills should order left-to-right matching the parent's bottom pins (FX, Atten, States).");
        double soundBottom = byId[302].Location.Y + WwiseGraphLayout.EstimateNodeSize(byId[302]).Height;
        Assert.IsTrue(byId[401].Location.Y > soundBottom, "Bus hierarchy should sit below Audio Flow.");

        // 5. Filter toggles cleanly suppress Hierarchy or Variable edges independently
        var (_, noHierConns) = WwiseGraphAndTreeBuilder.BuildGraph(bank, null, resolver, routing,
            showPackageExports: false, savedLocations: null, issues: [],
            showHierarchyLinks: false, showVariableLinks: true);
        Assert.IsFalse(noHierConns.Any(c => c.Category == WwiseLinkCategory.Hierarchy));
        Assert.IsTrue(noHierConns.Any(c => c.Category == WwiseLinkCategory.Flow));
        Assert.IsTrue(noHierConns.Any(c => c.Category == WwiseLinkCategory.Variable));

        var (_, noVarConns) = WwiseGraphAndTreeBuilder.BuildGraph(bank, null, resolver, routing,
            showPackageExports: false, savedLocations: null, issues: [],
            showHierarchyLinks: true, showVariableLinks: false);
        Assert.IsFalse(noVarConns.Any(c => c.Category == WwiseLinkCategory.Variable));
        Assert.IsTrue(noVarConns.Any(c => c.Category == WwiseLinkCategory.Flow));
        Assert.IsTrue(noVarConns.Any(c => c.Category == WwiseLinkCategory.Hierarchy));

        // 6. Auto-layout across all 3 link categories produces zero node overlaps
        for (int i = 0; i < nodes.Count; i++)
        {
            var rA = new System.Windows.Rect(nodes[i].Location, WwiseGraphLayout.EstimateNodeSize(nodes[i]));
            for (int j = i + 1; j < nodes.Count; j++)
            {
                var rB = new System.Windows.Rect(nodes[j].Location, WwiseGraphLayout.EstimateNodeSize(nodes[j]));
                Assert.IsFalse(rA.IntersectsWith(rB), $"Overlap between {nodes[i].Title} and {nodes[j].Title}");
            }
        }
    }

    [TestMethod]
    public void ScopedFlowGraph_IncludesAncestorActorMixerVariablesWithoutLeakingUnrelatedUsers()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("ScopedVarLeafTest");
        var mixer = WwiseBankFactory.CreateActorMixer(100);
        var sndA = WwiseBankFactory.CreateSound(201, 501, StreamType.StreamTypeInner.Streaming, 0);
        var sndB = WwiseBankFactory.CreateSound(202, 502, StreamType.StreamTypeInner.Streaming, 0);
        var sharedAtt = WwiseBankFactory.CreateAttenuation(600);
        var mixerFx = WwiseBankFactory.CreateItem(HircType.FxShareSet, 601);
        ((FxShareSet)mixerFx.Item).Plugin.PluginId = 0x006A0003;
        bank.HIRC.Items.AddRange([mixer, sndA, sndB, sharedAtt, mixerFx]);

        WwiseBankOperations.SetDirectParent(bank, 201, 100);
        WwiseBankOperations.SetDirectParent(bank, 202, 100);

        // Attach FX & Attenuation to Actor-Mixer, AND attach shared Attenuation directly to sndB as well
        ((ActorMixer)mixer.Item).NodeBaseParameters.FxParams.FxChunks.Add(new ME3Tweaks.Wwiser.Model.ParameterNode.FxChunk { FxIndex = 0, Id = 601, IsShareSet = true });
        ((ActorMixer)mixer.Item).NodeBaseParameters.InitialParams62.AddParameter(ME3Tweaks.Wwiser.Model.ParameterNode.PropId.AttenuationID, ME3Tweaks.Wwiser.Model.ParameterNode.InitialParamsV62.ParameterValue.FromRawUInt(600));
        ((Sound)sndB.Item).NodeBaseParameters.InitialParams62.AddParameter(ME3Tweaks.Wwiser.Model.ParameterNode.PropId.AttenuationID, ME3Tweaks.Wwiser.Model.ParameterNode.InitialParamsV62.ParameterValue.FromRawUInt(600));

        var (evA, actA) = WwiseBankOperations.CreateEventForTarget(bank, 201, ActionTypeValue.Play, "Play_A");
        var (evB, _) = WwiseBankOperations.CreateEventForTarget(bank, 202, ActionTypeValue.Play, "Play_B");

        var index = WwiseBankGraphIndex.Build(bank);
        var scopeA = WwiseGraphAndTreeBuilder.CollectScopedHircKeys(index, new WwiseNameResolver(),
            new WwiseHircKey(201, WwiseHircNamespace.AudioNode), null);

        // Must include sndA, its trigger Event/Action, its parent Actor-Mixer, and the Actor-Mixer's FX & Attenuation
        Assert.IsTrue(scopeA.HircIds.Contains(201u));
        Assert.IsTrue(scopeA.HircIds.Contains(evA.Item.Id));
        Assert.IsTrue(scopeA.HircIds.Contains(actA.Item.Id));
        Assert.IsTrue(scopeA.HircIds.Contains(100u));
        Assert.IsTrue(scopeA.HircIds.Contains(600u), "Ancestor Actor-Mixer Attenuation must be included in scope.");
        Assert.IsTrue(scopeA.HircIds.Contains(601u), "Ancestor Actor-Mixer Effect FX must be included in scope.");

        // Must NOT back-expand through shared Attenuation 600 into unrelated sndB or evB
        Assert.IsFalse(scopeA.HircIds.Contains(202u), "Unrelated sound sharing Attenuation must not leak into scope.");
        Assert.IsFalse(scopeA.HircIds.Contains(evB.Item.Id));
    }

    [TestMethod]
    public void ReconcileGraph_DynamicVariablePinsAppearAndDisappearInPlaceWithoutReplacingNode()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("DynamicPinsTest");
        var snd = WwiseBankFactory.CreateSound(300, 500, StreamType.StreamTypeInner.Streaming, 0);
        var stateObj = WwiseBankFactory.CreateState(700);
        bank.HIRC.Items.AddRange([snd, stateObj]);

        var liveNodes = new System.Collections.Generic.List<WwiseGraphNode>();
        var liveConns = new System.Collections.Generic.List<WwiseGraphConnection>();
        var resolver = new WwiseNameResolver();
        var routing = WwiseBusRouting.FromBank(bank);

        WwiseGraphAndTreeBuilder.ReconcileGraph(liveNodes, liveConns, bank, null, resolver, routing, false, null, []);
        var sndNode = liveNodes.Single(n => n.Id == 300);
        Assert.IsNull(sndNode.FindPin(WwisePinKind.StateOut), "Sound without states should not clutter outputs with StateOut.");
        Assert.AreEqual(0, liveConns.Count);

        // Add a State reference to Sound and reconcile in-place
        ((Sound)snd.Item).NodeBaseParameters.StateChunk.GroupChunks.Add(new ME3Tweaks.Wwiser.Model.State.StateGroupChunk
        {
            Id = 10,
            StateGroup = new ME3Tweaks.Wwiser.Model.State.StateGroup
            {
                States = [new ME3Tweaks.Wwiser.Model.State.State { Id = 20, StateInstanceId = 700 }]
            }
        });
        var changedPins = new System.Collections.Generic.List<WwiseGraphNode>();
        WwiseGraphAndTreeBuilder.ReconcileGraph(liveNodes, liveConns, bank, null, resolver, routing, false, null, [],
            nodesWithChangedPins: changedPins);
        Assert.AreSame(sndNode, liveNodes.Single(n => n.Id == 300), "Node instance must be updated in-place.");
        Assert.IsNotNull(sndNode.FindPin(WwisePinKind.StateOut), "Dynamic StateOut pin must appear once Sound references a State.");
        CollectionAssert.Contains(changedPins, sndNode, "ReconcileGraph must report nodes whose dynamic pins changed so Nodify anchors refresh.");
        Assert.IsTrue(liveConns.Any(c => c.Kind == WwiseConnectionKind.StateLink && c.From.Owner == sndNode && c.To.Owner.Id == 700));

        // Remove State reference and reconcile again
        ((Sound)snd.Item).NodeBaseParameters.StateChunk.GroupChunks.Clear();
        changedPins.Clear();
        WwiseGraphAndTreeBuilder.ReconcileGraph(liveNodes, liveConns, bank, null, resolver, routing, false, null, [],
            nodesWithChangedPins: changedPins);
        Assert.AreSame(sndNode, liveNodes.Single(n => n.Id == 300));
        Assert.IsNull(sndNode.FindPin(WwisePinKind.StateOut), "Dynamic StateOut pin should be removed once unused.");
        CollectionAssert.Contains(changedPins, sndNode);
        Assert.AreEqual(0, liveConns.Count);
    }

    private static readonly Lazy<System.Windows.Threading.Dispatcher> SharedStaDispatcher = new(() =>
    {
        var ready = new System.Threading.ManualResetEventSlim(false);
        System.Windows.Threading.Dispatcher disp = null;
        var t = new System.Threading.Thread(() =>
        {
            disp = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            if (System.Windows.Application.Current == null)
                _ = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            ready.Set();
            System.Windows.Threading.Dispatcher.Run();
        });
        t.SetApartmentState(System.Threading.ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        ready.Wait();
        return disp;
    });

    private static void RunOnSharedStaThread(System.Action action)
    {
        Exception caught = null;
        SharedStaDispatcher.Value.Invoke(() =>
        {
            try { action(); }
            catch (Exception ex) { caught = ex; }
        });
        if (caught != null)
            Assert.Fail($"STA test threw: {caught}");
    }

    private static MemoryStream SilentWave() => SilentWave(1);

    private static MemoryStream SilentWave(int channels)
    {
        using var buffer = new MemoryStream();
        using (var writer = new WaveFileWriter(buffer, new WaveFormat(8000, 16, channels)))
            writer.Write(new byte[16000 * channels], 0, 16000 * channels);
        return new MemoryStream(buffer.ToArray());
    }

    private static void Click(System.Windows.Controls.Button button) =>
        button.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));

    [TestMethod]
    public async Task ImportPreview_OnlyShowsPlayableFilesAndReleasesSupersededSelections()
    {
        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("LEX_Preview_");
            var dialog = WwiseQuickImportDialog.ForEmbeddedReplacement("0x1234");
            var preview = dialog.Preview;
            try
            {
                string wav = Path.Combine(folder.FullName, "test.wav");
                using (var wave = SilentWave()) File.WriteAllBytes(wav, wave.ToArray());
                string bad = Path.Combine(folder.FullName, "bad.wav");
                File.WriteAllText(bad, "bad data");
                Assert.AreEqual(System.Windows.Visibility.Collapsed, dialog.EncodingPanel.Visibility);
                Assert.AreEqual(System.Windows.Visibility.Collapsed, preview.Visibility);
                var earlier = preview.LoadAsync(wav);
                await preview.LoadAsync(bad);
                await earlier;
                Assert.AreEqual(System.Windows.Visibility.Collapsed, preview.Player.Visibility);
                Assert.IsTrue(File.Exists(wav));

                string wem = Path.Combine(folder.FullName, "test.wem");
                File.WriteAllBytes(wem, await UnrealExtensions.AudioImport.LoadWemAsync(MEGame.LE3, wav, 24000));
                await preview.LoadAsync(wem);
                Assert.AreEqual(System.Windows.Visibility.Visible, preview.Visibility);
                Assert.AreEqual(System.Windows.Visibility.Visible, preview.Player.Visibility, preview.Status.Text);
                Assert.AreEqual(1, preview.Seek.Maximum, 0.1);
                var output = Substitute.For<IWavePlayer>();
                preview.CreateAudioOutput = () => output;
                Click(preview.PlayButton);
                output.Received().Play();
                await preview.LoadAsync(wav);
                output.Received().Dispose();
                Assert.AreEqual(1, preview.Seek.Maximum);
                Assert.AreEqual(0, preview.Seek.Value);

                var next = Substitute.For<IWavePlayer>();
                preview.CreateAudioOutput = () => next;
                Click(preview.PlayButton);
                preview.Seek.Value = 0.75;
                next.PlaybackStopped += Raise.EventWith(next, new StoppedEventArgs());
                await System.Windows.Threading.Dispatcher.Yield();
                Assert.AreEqual(0, preview.Seek.Value);
                Assert.AreEqual(EFontAwesomeIcon.Solid_Play, preview.PlayIcon.Icon);
                next.Received().Dispose();
            }
            finally
            {
                dialog.Close();
                folder.Delete(true);
            }
        }).Task.Unwrap();
    }

    [TestMethod]
    public async Task Previews_SendSurroundAudioToTheOutputAsStereo()
    {
        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("LEX_Surround_");
            var importOutput = Substitute.For<IWavePlayer>();
            var editorOutput = Substitute.For<IWavePlayer>();
            var dialog = WwiseQuickImportDialog.ForEmbeddedReplacement("0x1234");
            var window = new WwiseEditorWindow { CreateAudioOutput = () => editorOutput };
            try
            {
                string wav = Path.Combine(folder.FullName, "surround.wav");
                using (var wave = SilentWave(6)) File.WriteAllBytes(wav, wave.ToArray());
                dialog.Preview.CreateAudioOutput = () => importOutput;
                await dialog.Preview.LoadAsync(wav);
                Click(dialog.Preview.PlayButton);
                importOutput.Received().Init(Arg.Is<IWaveProvider>(source => source.WaveFormat.Channels == 2));
                importOutput.Received().Play();

                await window.PlayAudioAsync(1, "Surround", () => SilentWave(6));
                editorOutput.Received().Init(Arg.Is<IWaveProvider>(source => source.WaveFormat.Channels == 2));
                editorOutput.Received().Play();
                Assert.AreEqual(1, window.AudioDuration, 0.001);
            }
            finally
            {
                dialog.Close();
                window.Close();
                folder.Delete(true);
            }
        }).Task.Unwrap();
    }

    [TestMethod]
    public void SoundPlay_RunsThroughTheInsertEffectsItInherits()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("fx");
        var mixer = WwiseBankFactory.CreateActorMixer(100);
        var fx = ((ActorMixer)mixer.Item).NodeBaseParameters.FxParams;
        fx.IsOverrideParentFx = true;
        foreach (var (id, plugin) in new[] { (400u, 0x00690003u), (401u, 0x006E1003u) })
        {
            var shareSet = WwiseBankFactory.CreateItem(HircType.FxShareSet, id);
            ((FxBase)shareSet.Item).Plugin.PluginId = plugin;
            ((FxBase)shareSet.Item).PluginParameters.PluginParams = PluginParamRegistry.CreateDefault(plugin);
            bank.HIRC.Items.Add(shareSet);
            fx.FxChunks.Add(new ME3Tweaks.Wwiser.Model.ParameterNode.FxChunk { Id = id, FxIndex = (byte)fx.FxChunks.Count, IsShareSet = true });
        }
        fx.NumFx = 2;
        bank.HIRC.Items.Add(mixer);
        var sound = WwiseBankFactory.CreateSound(200, 300, StreamType.StreamTypeInner.DataBnk, 0, parentId: 100);
        bank.HIRC.Items.Add(sound);
        foreach (var (game, expected) in new[] { (MEGame.LE2, new[] { typeof(ParametricEqPluginParams) }),
                     (MEGame.LE3, new[] { typeof(ParametricEqPluginParams), typeof(McDspFutzBoxPluginParams) }) })
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage($"TestSoundFx{game}.pcc", game);
            var export = WwisePackageSync.CreateNewBankExport(pkg, "fx");
            FakeVisualContentsHost host = null;
            RunOnSharedStaThread(() =>
            {
                host = new FakeVisualContentsHost(bank) { BankExport = export };
                var play = FindDescendants<System.Windows.Controls.Button>(WwiseInspectorBuilder.BuildInspector(host, sound))
                    .First(b => FindDescendants<System.Windows.Controls.TextBlock>(b).Any(t => t.Text == "Play"));
                Click(play);
            });
            // LE2 has no FutzBox, so its slot is left out
            Assert.AreEqual(300u, host.Played.Single().Source);
            CollectionAssert.AreEqual(expected, host.Played.Single().Effect.Select(e => e.GetType()).ToArray(), game.ToString());
        }
    }

    [TestMethod]
    public async Task UnsupportedStereoEffect_StillPlaysDryAndReportsStatus()
    {
        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            var output = Substitute.For<IWavePlayer>();
            var window = new WwiseEditorWindow { CreateAudioOutput = () => output };
            try
            {
                var unsupported = new IPluginParams[]
                {
                    new TremoloPluginParams { ModPhaseMode = AkLfoPhaseMode.Random }
                };
                await window.PlayAudioAsync(1, "Stereo", () => SilentWave(2), unsupported);
                output.Received().Play();
                StringAssert.Contains(window.StatusText, "Effect not previewed:");
            }
            finally
            {
                window.Close();
            }
        }).Task.Unwrap();
    }

    [TestMethod]
    public void PrefetchSoundWithUnpreviewedEffect_KeepsNotPreviewedNote()
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("PrefetchNotes.pcc", MEGame.LE3);
            var export = WwisePackageSync.CreateNewBankExport(pkg, "fx");
            var state = new WwiseBankEditorState();
            var output = Substitute.For<IWavePlayer>();
            var window = new WwiseEditorWindow(state) { CreateAudioOutput = () => output };
            try
            {
                state.Load(export);
                state.PerformEdit("Add prefetch sound with unpreviewed effect", bank =>
                {
                    var shareSet = WwiseBankFactory.CreateItem(HircType.FxShareSet, 400);
                    ((FxBase)shareSet.Item).Plugin.PluginId = 0x007F0003u; // Convolution Reverb (unported)
                    ((FxBase)shareSet.Item).PluginParameters.PluginParams = PluginParamRegistry.CreateDefault(0x007F0003u);
                    bank.HIRC.Items.Add(shareSet);
                    var sound = WwiseBankFactory.CreateSound(200, 300, StreamType.StreamTypeInner.PrefetchStreaming, 4);
                    var fx = ((Sound)sound.Item).NodeBaseParameters.FxParams;
                    fx.IsOverrideParentFx = true;
                    fx.NumFx = 1;
                    fx.FxChunks.Add(new ME3Tweaks.Wwiser.Model.ParameterNode.FxChunk { Id = 400, FxIndex = 0, IsShareSet = true });
                    bank.HIRC.Items.Add(sound);
                    bank.EmbeddedFiles.Add(new ME3Tweaks.Wwiser.EmbeddedFile { Id = 300, Data = SilentWave(1).ToArray() });
                });
                window.PlayNode(200, 300, "Sound 200");
                StringAssert.Contains(window.NowPlayingText, "Not previewed: Slot 0: Wwise Convolution Reverb has no preview");
                StringAssert.Contains(window.NowPlayingText, "(Prefetch only)");
            }
            finally
            {
                state.Revert(); // closing with unapplied edits prompts
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task ExportNodeAudio_WritesThePreviewedAudioAndReportsMissingEffects()
    {
        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("ExportNodeAudio.pcc", MEGame.LE3);
            var export = WwisePackageSync.CreateNewBankExport(pkg, "fx");
            var folder = Directory.CreateTempSubdirectory("LEX_FxExport_");
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                using var source = new MemoryStream();
                using (var writer = new WaveFileWriter(source, new WaveFormat(48000, 16, 1)))
                    for (int i = 0; i < 5000; i++) writer.WriteSample(0.5f * MathF.Sin(i * 0.05f));
                byte[] media = source.ToArray();
                var delay = (DelayPluginParams)PluginParamRegistry.CreateDefault(0x006A0003u);
                state.Load(export);
                state.PerformEdit("Add sounds", bank =>
                {
                    foreach (var (id, plugin) in new[] { (400u, 0x006A0003u), (401u, 0x007F0003u) }) // Delay, Convolution Reverb (unported)
                    {
                        var shareSet = WwiseBankFactory.CreateItem(HircType.FxShareSet, id);
                        ((FxBase)shareSet.Item).Plugin.PluginId = plugin;
                        ((FxBase)shareSet.Item).PluginParameters.PluginParams =
                            plugin == 0x006A0003u ? delay : PluginParamRegistry.CreateDefault(plugin);
                        bank.HIRC.Items.Add(shareSet);
                    }
                    var sound = WwiseBankFactory.CreateSound(200, 300, StreamType.StreamTypeInner.DataBnk, 0);
                    var fx = ((Sound)sound.Item).NodeBaseParameters.FxParams;
                    fx.IsOverrideParentFx = true;
                    fx.NumFx = 2;
                    fx.FxChunks.Add(new ME3Tweaks.Wwiser.Model.ParameterNode.FxChunk { Id = 400, FxIndex = 0, IsShareSet = true });
                    fx.FxChunks.Add(new ME3Tweaks.Wwiser.Model.ParameterNode.FxChunk { Id = 401, FxIndex = 1, IsShareSet = true });
                    bank.HIRC.Items.Add(sound);
                    bank.HIRC.Items.Add(WwiseBankFactory.CreateSound(201, 300, StreamType.StreamTypeInner.DataBnk, 0));
                    bank.EmbeddedFiles.Add(new ME3Tweaks.Wwiser.EmbeddedFile { Id = 300, Data = media });
                });

                string wet = Path.Combine(folder.FullName, "wet.wav"), dry = Path.Combine(folder.FullName, "dry.wav");
                await window.ExportNodeAudioAsync(200, 300, wet);
                StringAssert.Contains(window.StatusText, "Effects not included: Slot 1: Wwise Convolution Reverb");
                await window.ExportNodeAudioAsync(201, 300, dry);
                StringAssert.Contains(window.StatusText, "No effects apply");

                var chain = LegendaryExplorerCore.Sound.Wwise.WwiseFxChain.Resolve(state.Draft, 200, MEGame.LE3);
                Assert.HasCount(1, chain.Effects);
                using var input = new WaveFileReader(new MemoryStream(media));
                var preview = ReadAll(input.ToSampleProvider().WithVoiceEffect(chain.Effects).ToWaveProvider());
                var expected = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(preview).ToArray()
                    .Select(s => (short)Math.Clamp(MathF.Round(s * 32768f), short.MinValue, short.MaxValue)).ToArray();
                var actual = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(
                    ReadAll(new WaveFileReader(new MemoryStream(File.ReadAllBytes(wet))))).ToArray();
                CollectionAssert.AreEqual(expected, actual);
                CollectionAssert.AreEqual(ReadAll(new WaveFileReader(new MemoryStream(media))),
                    ReadAll(new WaveFileReader(new MemoryStream(File.ReadAllBytes(dry)))));
                Assert.IsGreaterThan(new FileInfo(dry).Length, new FileInfo(wet).Length, "The effect's tail is exported");
            }
            finally
            {
                state.Revert(); // closing with unapplied edits prompts
                window.Close();
                folder.Delete(true);
            }
        }).Task.Unwrap();

        static byte[] ReadAll(IWaveProvider wave)
        {
            using var bytes = new MemoryStream();
            var buffer = new byte[4096];
            for (int n; (n = wave.Read(buffer, 0, buffer.Length)) > 0;) bytes.Write(buffer, 0, n);
            return bytes.ToArray();
        }
    }

    [TestMethod]
    public async Task VoiceEffectPreviews_PlayShippedChainsWithTheirTails()
    {
        if (!Directory.Exists(LegendaryExplorerCore.GameFilesystem.MEDirectories.GetBioGamePath(MEGame.LE3)) ||
            !Directory.Exists(LegendaryExplorerCore.GameFilesystem.MEDirectories.GetBioGamePath(MEGame.LE2)))
            Assert.Inconclusive("Requires LE2 and LE3 dialogue donors.");
        var presets = WwiseDialogueEffect.ForGame(MEGame.LE3).Concat(WwiseDialogueEffect.ForGame(MEGame.LE2)).Distinct().ToList();
        foreach (var preset in presets)
        {
            var chain = preset.LoadPreviewSettings();
            Assert.IsTrue(chain.Count > 0);

            // Played through in uneven reads, then rung out in the game's 1024-frame buffers
            var input = new float[20000];
            for (int i = 0; i < input.Length; i++) input[i] = MathF.Sin(i * 0.05f) * (i % 997 < 500 ? 0.8f : 0.1f);
            var bytes = new byte[input.Length * 4];
            Buffer.BlockCopy(input, 0, bytes, 0, bytes.Length);
            var source = new RawSourceWaveStream(new MemoryStream(bytes), WaveFormat.CreateIeeeFloatWaveFormat(48000, 1));
            var played = new List<float>();
            // Read as a float output device does: SampleToWaveProvider hands the effect a byte[] typed as float[]
            var effected = source.ToSampleProvider().WithVoiceEffect(chain).ToWaveProvider();
            var buffer = new byte[777 * 4];
            for (int n; (n = effected.Read(buffer, 0, buffer.Length)) > 0;)
                played.AddRange(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, n)).ToArray());

            var effects = chain.Select(p => LegendaryExplorerCore.Sound.Wwise.Effects.IWwiseEffect.Create(p, 48000, 1)).ToList();
            int buffers = (input.Length + 1023) / 1024;
            for (int left = effects.Sum(e => e.TailFrames) - (buffers * 1024 - input.Length); left > 0; left -= 1024) buffers++;
            var expected = new float[buffers * 1024];
            input.CopyTo(expected, 0);
            for (int b = 0; b < buffers; b++)
                foreach (var effect in effects) effect.Process(expected.AsSpan(b * 1024, 1024));
            CollectionAssert.AreEqual(expected, played, preset.Name);
        }

        // Other rates play at the game's pipeline rate
        var low = new RawSourceWaveStream(new MemoryStream(new byte[4000]), WaveFormat.CreateIeeeFloatWaveFormat(24000, 1));
        Assert.AreEqual(48000, low.ToSampleProvider().WithVoiceEffect(presets[0].LoadPreviewSettings()).WaveFormat.SampleRate);

        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            foreach (var game in new[] { MEGame.LE3, MEGame.LE2 })
            {
                var dialog = new WwiseAddDialogueLineDialog("Test", [], [], game);
                try
                {
                    var items = dialog.EffectBox.Items.Cast<System.Windows.Controls.ComboBoxItem>().ToList();
                    dialog.EffectBox.SelectedItem = items.First(i => i.Tag is WwiseDialogueEffect);
                    for (int i = 0; i < 500 && dialog.MalePreview.Effect == null; i++) await Task.Delay(10);
                    Assert.IsNotNull(dialog.MalePreview.Effect, dialog.EffectPreview.Text);
                    Assert.AreSame(dialog.MalePreview.Effect, dialog.FemalePreview.Effect);
                }
                finally
                {
                    dialog.Close();
                }
            }
        }).Task.Unwrap();
    }

    [TestMethod]
    public async Task VoiceEffectCard_PreviewsAMixersFirstSoundThroughThePreset()
    {
        if (!Directory.Exists(LegendaryExplorerCore.GameFilesystem.MEDirectories.GetBioGamePath(MEGame.LE3)))
            Assert.Inconclusive("Requires LE3 dialogue donors.");
        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            var bank = WwiseBankFactory.CreateEmptyBank("voice", languageHash: WwiseDialogueRoute.English);
            var mixer = WwiseBankFactory.CreateActorMixer(100);
            bank.HIRC.Items.Add(mixer);
            bank.HIRC.Items.Add(WwiseBankFactory.CreateSound(200, 300, StreamType.StreamTypeInner.DataBnk, 0, parentId: 100));
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("Test_LOC_INT.pcc", MEGame.LE3);
            var host = new FakeVisualContentsHost(bank) { BankExport = WwisePackageSync.CreateNewBankExport(pkg, "voice", dialogue: true) };
            var window = new System.Windows.Window
            {
                Content = WwiseInspectorBuilder.BuildInspector(host, mixer), ShowActivated = false, ShowInTaskbar = false,
                Left = -10000, Width = 400, Height = 400
            };
            window.Show();
            try
            {
                static System.Collections.Generic.IEnumerable<object> All(object root) =>
                    root is System.Windows.DependencyObject d
                        ? new[] { root }.Concat(System.Windows.LogicalTreeHelper.GetChildren(d).Cast<object>().SelectMany(All))
                        : [root];
                var preview = All(window).OfType<System.Windows.Controls.Button>().Single(b => "Preview".Equals(b.Content));
                var picker = ((System.Windows.Controls.Panel)preview.Parent).Children.OfType<System.Windows.Controls.ComboBox>().Single();
                Assert.IsFalse(preview.IsEnabled);
                // A two-slot chain: FutzBox into Matrix Reverb
                var preset = WwiseDialogueEffect.ForGame(MEGame.LE3).Single(p => p.Name == "Public address · Reverb");
                picker.SelectedItem = picker.Items.OfType<System.Windows.Controls.ComboBoxItem>().Single(i => i.Tag == preset);
                Assert.IsTrue(preview.IsEnabled);
                Click(preview);
                for (int i = 0; i < 500 && host.Played.Count == 0; i++) await Task.Delay(10);
                Assert.AreEqual(300u, host.Played.Single().Source);
                CollectionAssert.AreEqual(new[] { typeof(McDspFutzBoxPluginParams), typeof(MatrixReverbPluginParams) },
                    host.Played.Single().Effect.Select(e => e.GetType()).ToArray());
                Assert.IsTrue(preview.IsEnabled);
            }
            finally
            {
                window.Close();
            }
        }).Task.Unwrap();
    }

    [TestMethod]
    [DataRow(MEGame.LE2, 539942571u)]
    [DataRow(MEGame.LE3, 765808416u)]
    public void NewDialogueBank_AmbientShepardOnlyPreparesBothVoices(MEGame game, uint root)
    {
        var setup = new WwiseDialogueBankSetup(game, "ambient", conversation: false, ambient: true,
            npcs: false, shepard: true, npcTags: ["ignored_npc"]);
        Assert.AreEqual(root, setup.Roots.Single());
        CollectionAssert.AreEquivalent(new[] { "player_m", "player_f" }, setup.Speakers.Select(s => s.Tag).ToArray());
        Assert.IsTrue(setup.Speakers.All(s => !s.IsCustom && s.RootId == root));
    }

    [TestMethod]
    [DataRow(MEGame.LE2)]
    [DataRow(MEGame.LE3)]
    public async Task DisplayLabels_AreUndoableBankLocalAndPreserveBinary(MEGame game)
    {
        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("Labels.pcc", game);
            var bank = WwisePackageSync.CreateNewBankExport(pkg, "One");
            var other = WwisePackageSync.CreateNewBankExport(pkg, "Two");
            const uint id = 0xF1234567;
            var key = new WwiseHircKey(id, WwiseHircNamespace.AudioNode);
            foreach (var export in new[] { bank, other })
            {
                var binary = export.GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>();
                binary.Bank.HIRC.Items.AddRange([WwiseBankFactory.CreateActorMixer(id, 0), WwiseBankFactory.CreateBus(id, 0)]);
                export.WriteBinary(binary);
            }
            byte[] original = bank.GetBinaryData();
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                await window.LoadSelectedBankAsync(bank, initialScope: WwiseGraphScopeMode.FullBank);
                const string label = "Ambient · Shepard root";
                window.SetUserLabel(key, label);
                Assert.AreEqual(label, window.GraphNodes.Single(n => n.HircKey == key).Title);
                Assert.AreNotEqual(label, window.GraphNodes.Single(n => n.HircKey.Namespace == WwiseHircNamespace.Bus).Title);
                Assert.IsTrue(state.Undo());
                Assert.IsFalse(state.Labels.ContainsKey(key));
                Assert.IsTrue(state.Redo());
                Assert.AreEqual(0, WwiseNodeLabels.Read(bank).Count);
                Assert.AreEqual(0, state.ApplyToPackage().Count);
                CollectionAssert.AreEqual(original, bank.GetBinaryData());
                using var saved = pkg.SaveToStream(false);
                saved.Position = 0;
                using var reopened = MEPackageHandler.OpenMEPackageFromStream(saved, "Labels.pcc");
                Assert.AreEqual(label, WwiseNodeLabels.Read(reopened.FindExport("One.One"))[key]);

                await window.LoadSelectedBankAsync(other, initialScope: WwiseGraphScopeMode.FullBank);
                Assert.AreNotEqual(label, window.GraphNodes.Single(n => n.HircKey == key).Title);
                await window.LoadSelectedBankAsync(bank, initialScope: WwiseGraphScopeMode.FullBank);
                Assert.AreEqual(label, window.GraphNodes.Single(n => n.HircKey == key).Title);
                window.SetUserLabel(key, "");
                state.ApplyToPackage();
                Assert.IsNull(bank.GetProperty<ArrayProperty<StructProperty>>(WwiseNodeLabels.PropertyName));
                CollectionAssert.AreEqual(original, bank.GetBinaryData());
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        }).Task.Unwrap();
    }

    [TestMethod]
    public async Task NewBanks_ShowFullGraphAndToolbarTracksLanguageHash()
    {
        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("Test_LOC_INT.pcc", MEGame.LE3);
            var dialogue = WwisePackageSync.CreateNewBankExport(pkg, "voice", dialogue: true);
            var binary = dialogue.GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>();
            binary.Bank.HIRC.Items.AddRange([WwiseBankFactory.CreateActorMixer(100, 0), WwiseBankFactory.CreateActorMixer(200, 0)]);
            dialogue.WriteBinary(binary);
            var music = WwisePackageSync.CreateNewBankExport(pkg, "music");
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                void CheckToolbar(bool english)
                {
                    Assert.AreEqual(english ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed,
                        window.AddDialogueButton.Visibility);
                    Assert.AreEqual(english ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible,
                        window.ImportAudioEventButton.Visibility);
                }

                await window.LoadSelectedBankAsync(dialogue, initialScope: WwiseGraphScopeMode.FullBank);
                Assert.IsTrue(window.ScopeFullBankBtn.IsChecked == true);
                Assert.IsFalse(window.IsScopedGraphMode);
                CollectionAssert.AreEquivalent(new uint[] { 100, 200 }, window.GraphNodes.Select(n => n.Id).ToArray());
                CheckToolbar(true);

                state.PerformEdit("Change language", b => b.BKHD.LanguageIdStringHash = WwiseBankFactory.DefaultLanguageHash);
                CheckToolbar(false);
                Assert.IsTrue(state.Undo());
                CheckToolbar(true);

                await window.LoadSelectedBankAsync(music, initialScope: WwiseGraphScopeMode.FullBank);
                Assert.IsTrue(window.ScopeFullBankBtn.IsChecked == true);
                Assert.IsFalse(window.IsScopedGraphMode);
                CheckToolbar(false);

                await window.LoadSelectedBankAsync(dialogue);
                Assert.IsTrue(window.ScopeSelectedBtn.IsChecked == true);
                Assert.IsTrue(window.IsScopedGraphMode);
                CheckToolbar(true);
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        }).Task.Unwrap();
    }

    [TestMethod]
    public async Task NewDialogueBankDialog_PreviewsAndValidatesRoutes()
    {
        await SharedStaDispatcher.Value.InvokeAsync(() =>
        {
            var dialog = new WwiseNewDialogueBankDialog(MEGame.LE3, path => path == "taken_D.Audio.taken");
            try
            {
                Assert.AreEqual(2, dialog.Setup.Roots.Count);
                Assert.AreEqual(2, dialog.Setup.Speakers.Count);
                dialog.ConversationBox.IsChecked = false;
                Assert.IsFalse(dialog.CreateButton.IsEnabled);
                dialog.AmbientBox.IsChecked = true;
                dialog.ShepardBox.IsChecked = false;
                Assert.AreEqual(30405860u, dialog.Setup.Roots.Single());
                Assert.AreEqual(0, dialog.Setup.Speakers.Count);
                dialog.NpcBox.IsChecked = false;
                Assert.IsFalse(dialog.CreateButton.IsEnabled);
                dialog.NpcBox.IsChecked = true;
                dialog.ConversationBox.IsChecked = true;
                dialog.TagsBox.Text = "player_f";
                Assert.IsFalse(dialog.CreateButton.IsEnabled);
                dialog.TagsBox.Text = "hench_tali, HENCH_TALI, custom_npc";
                Assert.AreEqual(4, dialog.Setup.Speakers.Count);
                dialog.NameBox.Text = "taken";
                Assert.IsFalse(dialog.CreateButton.IsEnabled);
                dialog.NameBox.Text = "new_d";
                Assert.IsTrue(dialog.CreateButton.IsEnabled);
                Assert.AreEqual("new_d_D.Audio.new_d", dialog.PathPreview.Text);
            }
            finally { dialog.Close(); }
        });
    }

    [TestMethod]
    [DataRow(MEGame.LE2, 2)]
    [DataRow(MEGame.LE3, 4)]
    public void NewDialogueBank_BothDeliveriesReopenWithLinkedMixers(MEGame game, int rootCount)
    {
        if (!Directory.Exists(LegendaryExplorerCore.GameFilesystem.MEDirectories.GetBioGamePath(game)))
            Assert.Inconclusive($"Requires {game} dialogue donors.");
        var setup = new WwiseDialogueBankSetup(game, "test_d", true, true, true, true, ["hench_tali", "HENCH_TALI"]);
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("Test_LOC_INT.pcc", game);
        WwisePackageSync.CreateDialogueBankExport(pkg, setup, setup.Build());
        using var saved = pkg.SaveToStream(false);
        saved.Position = 0;
        using var reopened = MEPackageHandler.OpenMEPackageFromStream(saved, "Test_LOC_INT.pcc");
        var export = reopened.FindExport(setup.ExportPath);
        Assert.IsTrue(export.GetProperty<BoolProperty>("IsLocalised").Value);
        var bank = export.GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>().Bank;
        Assert.AreEqual(7572u, bank.BKHD.ProjectId);
        Assert.AreEqual(684519430u, bank.BKHD.LanguageIdStringHash);
        var items = bank.HIRC.Items.Select(i => i.Item).ToList();
        Assert.IsTrue(items.Any(i => i is Attenuation));
        Assert.IsTrue(items.Any(i => i is FxShareSet));
        Assert.IsFalse(items.Any(i => i is Sound or Action or Event));
        var mixers = items.OfType<ActorMixer>().ToDictionary(m => m.Id);
        Assert.AreEqual(rootCount + 12, mixers.Count);
        var labels = WwiseNodeLabels.Read(export);
        Assert.AreEqual(mixers.Count, labels.Count);
        foreach (var rootId in setup.Roots)
            Assert.AreEqual(WwiseDialogueRoute.RootLabel(rootId), labels[new(rootId, WwiseHircNamespace.AudioNode)]);
        Assert.AreEqual(rootCount, mixers.Values.Count(m => m.NodeBaseParameters.DirectParentId == 0));
        Assert.AreEqual(6, setup.Speakers.Count);
        foreach (var route in setup.Speakers)
        {
            var root = mixers[route.RootId];
            var speaker = mixers[route.SpeakerId];
            Assert.AreEqual(root.Id, speaker.NodeBaseParameters.DirectParentId);
            CollectionAssert.Contains(root.Children.ChildrenValues, speaker.Id);
            var leaf = mixers[speaker.Children.ChildrenValues.Single()];
            Assert.AreEqual(speaker.Id, leaf.NodeBaseParameters.DirectParentId);
            Assert.AreEqual(0, leaf.Children.ChildrenValues.Count);
        }

        var ambient = new WwiseDialogueBankSetup(game, "ambient", false, true, true, false, []);
        var onlyRoot = ambient.Build().HIRC.Items.Select(i => i.Item).OfType<ActorMixer>().Single();
        Assert.AreEqual(WwiseDialogueRoute.Root(game, true, false), onlyRoot.Id);
        Assert.AreEqual(0, onlyRoot.Children.ChildrenValues.Count);
    }

    [TestMethod]
    public void DialogueEffects_FilterWholeChainsByDestinationPluginSupport()
    {
        var le2 = WwiseDialogueEffect.ForGame(MEGame.LE2).ToList();
        var le3 = WwiseDialogueEffect.ForGame(MEGame.LE3).ToList();
        Assert.AreEqual(30, le2.Count);
        Assert.AreEqual(41, le3.Count);
        Assert.AreEqual(29, le3.Count(p => p.Game == MEGame.LE2));
        Assert.AreEqual("[LE3] Radio · Krogan", le2.Single(p => p.Game == MEGame.LE3).DisplayName(MEGame.LE2));
        Assert.IsFalse(le2.Any(p => p.Chain.Contains("FutzBox") || p.Chain.Contains("Flanger")));
        CollectionAssert.AreEquivalent(le3, WwiseDialogueEffect.ForGame(MEGame.LMP).ToList());
        Assert.IsFalse(WwiseDialogueEffect.ForGame(MEGame.ME3).Any());
        Assert.AreEqual(7, le3.Select(p => p.Purpose).Distinct().Count());
        Assert.AreEqual("[LE2] Toggleable Helmet Effect · Parametric EQ", WwiseDialogueEffect.ShareSetNames(MEGame.LE3)[3062306406]);
        Assert.IsFalse(WwiseDialogueEffect.ShareSetNames(MEGame.LE2).ContainsKey(125287176));
    }

    [TestMethod]
    [DataRow(MEGame.LE2)]
    [DataRow(MEGame.LE3)]
    public void DialogueEffects_ReuseLiveShareSetsAndPreserveRouting(MEGame game)
    {
        var effects = WwiseDialogueEffect.ForGame(game).ToList();
        foreach (var source in effects.Select(p => p.Game).Distinct())
            if (!Directory.Exists(LegendaryExplorerCore.GameFilesystem.MEDirectories.GetBioGamePath(source)))
                Assert.Inconclusive($"Requires {source} dialogue donors.");
        var names = new WwiseNameResolver();
        names.SetDialogueFxNames(WwiseDialogueEffect.ShareSetNames(game));
        Assert.IsTrue(effects.Any(p => p.Name.StartsWith("QEC")));
        foreach (var preset in effects)
        {
            var install = preset.Prepare();
            var bank = WwiseBankFactory.CreateEmptyBank("voice");
            var mixer = WwiseBankFactory.CreateActorMixer(100, 101, 102);
            bank.HIRC.Items.Add(mixer);
            var node = ((ActorMixer)mixer.Item).NodeBaseParameters;
            install(bank, node);
            install(bank, node);
            var copy = WwiseBankFactory.DeepCloneBank(bank);
            var restored = copy.HIRC.Items.Select(c => c.Item).OfType<ActorMixer>().Single().NodeBaseParameters;
            Assert.IsTrue(preset.Matches(restored.FxParams));
            Assert.AreEqual(101u, restored.DirectParentId);
            Assert.AreEqual(102u, restored.OverrideBusId);
            var shares = copy.HIRC.Items.Select(c => c.Item).OfType<FxShareSet>().ToDictionary(f => f.Id);
            Assert.AreEqual(restored.FxParams.FxChunks.Select(s => s.Id).Distinct().Count(), shares.Count);
            foreach (var slot in restored.FxParams.FxChunks)
            {
                Assert.IsTrue(shares.ContainsKey(slot.Id));
                Assert.IsTrue(names.TryResolve(new WwiseHircKey(slot.Id, WwiseHircNamespace.FxShareSet), out var name));
                Assert.IsTrue(WwiseGamePlugins.IsRegistered(game, shares[slot.Id].Plugin.PluginId));
                StringAssert.EndsWith(name, $" · {preset.Chain.Split(" → ")[slot.FxIndex]}");
                var nativeName = WwiseDialogueEffect.ShareSetNames(preset.Game)[slot.Id];
                Assert.AreEqual(preset.Game == game ? nativeName : $"[{preset.Game}] {nativeName}", name);
            }
        }
    }

    [TestMethod]
    public async Task NewDialogueBankDialog_AddsTypedAndSelectedTagsOnce()
    {
        await SharedStaDispatcher.Value.InvokeAsync(() =>
        {
            var dialog = new WwiseNewDialogueBankDialog(MEGame.LE3, _ => false);
            try
            {
                dialog.ShepardBox.IsChecked = false;
                dialog.PresetBox.SelectedItem = "hench_tali";
                Click(dialog.AddTagButton);
                dialog.PresetBox.Text = "  mod_voice  ";
                Click(dialog.AddTagButton);
                dialog.PresetBox.Text = "MOD_VOICE";
                Click(dialog.AddTagButton);
                Assert.AreEqual("hench_tali, mod_voice", dialog.TagsBox.Text);
                Assert.AreEqual("mod_voice", dialog.Setup.Speakers.Single(s => s.IsCustom).Tag);
                dialog.PresetBox.Text = "player_m";
                Click(dialog.AddTagButton);
                Assert.IsFalse(dialog.CreateButton.IsEnabled);
            }
            finally { dialog.Close(); }
        });
    }

    [TestMethod]
    public async Task DialogueDialog_SearchesInsideTagsWithoutCompletingTypedText()
    {
        await SharedStaDispatcher.Value.InvokeAsync(() =>
        {
            var dialog = new WwiseAddDialogueLineDialog("Test", [], [], conversationTags: ["hench_tali"]);
            try
            {
                var box = dialog.SpeakerTagBox;
                int total = box.Items.Count;
                box.ApplyTemplate();
                var editor = (System.Windows.Controls.TextBox)box.Template.FindName("PART_EditableTextBox", box);
                System.Windows.Input.FocusManager.SetFocusedElement(dialog, editor);
                editor.SelectAll();
                editor.SelectedText = "GaRr";
                Assert.AreEqual("GaRr", dialog.SpeakerTag);
                Assert.IsTrue(box.Items.Contains("hench_garrus"));
                Assert.IsFalse(box.Items.Contains("hench_tali"));
                editor.Clear();
                Assert.AreEqual(total, box.Items.Count);
                editor.Text = "hench_tali_mod";
                Assert.AreEqual("hench_tali_mod", dialog.SpeakerTag);
                Assert.IsFalse(box.IsDropDownOpen);
                Assert.AreEqual(total, box.Items.Count);
            }
            finally { dialog.Close(); }
        });
    }

    [TestMethod]
    [DataRow(MEGame.LE2)]
    [DataRow(MEGame.LE3)]
    public async Task DialogueDialog_PrioritizesBankSpeakersAndKeepsCustomInput(MEGame game)
    {
        var custom = new WwiseDialogueRoute(game, false, "custom_voice");
        var labels = new Dictionary<WwiseHircKey, string>();
        custom.LabelMixers(labels, 123);
        labels[new(456, WwiseHircNamespace.AudioNode)] = "Conversation · unrelated";
        var mixers = new HashSet<uint>
        {
            custom.RootId, custom.SpeakerId, 123, 456,
            new WwiseDialogueRoute(game, false, "player_m").SpeakerId,
            new WwiseDialogueRoute(game, false, "hench_tali").SpeakerId,
            new WwiseDialogueRoute(game, true, "hench_garrus").SpeakerId
        };
        var conversation = WwiseDialogueRoute.BankNpcTags(game, false, mixers, labels);
        var ambient = WwiseDialogueRoute.BankNpcTags(game, true, mixers, labels);
        CollectionAssert.AreEqual(new[] { "custom_voice", "hench_tali" }, conversation);
        CollectionAssert.AreEqual(new[] { "hench_garrus" }, ambient);
        await SharedStaDispatcher.Value.InvokeAsync(() =>
        {
            var dialog = new WwiseAddDialogueLineDialog("Test", [], [], game,
                conversationTags: conversation, ambientTags: ambient);
            try
            {
                var box = dialog.SpeakerTagBox;
                var items = box.Items.Cast<string>().ToList();
                CollectionAssert.AreEqual(new[] { "custom_voice", "hench_tali", "hench_garrus" }, items.Take(3).ToArray());
                Assert.AreEqual(items.Count, items.Distinct(StringComparer.OrdinalIgnoreCase).Count());
                Assert.AreEqual(0, box.SelectedIndex);
                Assert.AreEqual("custom_voice", dialog.SpeakerTag);
                dialog.DeliveryBox.SelectedIndex = 1;
                Assert.AreEqual("hench_garrus", dialog.SpeakerTag);
                Assert.AreEqual(0, box.SelectedIndex);
                box.Text = "new_mod_npc";
                dialog.ShepardRadio.IsChecked = true;
                dialog.DeliveryBox.SelectedIndex = 0;
                dialog.NpcRadio.IsChecked = true;
                Assert.AreEqual("new_mod_npc", dialog.SpeakerTag);
            }
            finally { dialog.Close(); }
        });
    }

    [TestMethod]
    public async Task DialogueDialog_UsesGameDefaultsAndSwitchesPaths()
    {
        await SharedStaDispatcher.Value.InvokeAsync(() =>
        {
            var dialog = new WwiseAddDialogueLineDialog("Test", [], [], MEGame.LE2, ambient: true, defaultTag: "hench_tali");
            try
            {
                Assert.AreEqual(-6f, dialog.VolumeDb);
                Assert.IsNull(dialog.DialogueEffect);
                var options = dialog.EffectBox.Items.Cast<System.Windows.Controls.ComboBoxItem>().Skip(1).ToList();
                Assert.AreEqual(7, options.Count(i => !i.IsEnabled && i.Tag == null));
                Assert.AreEqual(30, options.Count(i => i.Tag is WwiseDialogueEffect));
                dialog.EffectBox.SelectedItem = options.Single(i => i.Tag is WwiseDialogueEffect { Game: MEGame.LE3 });
                Assert.AreEqual("[LE3] Radio · Krogan", ((System.Windows.Controls.ComboBoxItem)dialog.EffectBox.SelectedItem).Content);
                StringAssert.Contains(dialog.DialogueEffect.Name, "Radio");
                StringAssert.Contains(dialog.EffectPreview.Text, "Parametric EQ");
                Assert.AreEqual(44100, dialog.SampleRate);
                Assert.IsTrue(dialog.Ambient);
                Assert.AreEqual("hench_tali", dialog.SpeakerTag);
                Assert.AreEqual(DialogueTakes.Shared, dialog.Takes);
                dialog.TlkIdBox.Text = "123";
                dialog.ShepardRadio.IsChecked = true;
                Assert.AreEqual(DialogueTakes.Both, dialog.Takes);
                Assert.IsNull(dialog.SpeakerTag);
                dialog.TakesBox.SelectedValue = DialogueTakes.Female;
                StringAssert.Contains(dialog.EventPreviewText.Text, "VO_123_f_Play");
                Assert.IsFalse(dialog.EventPreviewText.Text.Contains("VO_123_m_Play"));
                Assert.AreEqual(System.Windows.Visibility.Collapsed, dialog.MaleFilePanel.Visibility);
                dialog.NpcRadio.IsChecked = true;
                dialog.DeliveryBox.SelectedIndex = 0;
                Assert.AreEqual("hench_tali", dialog.SpeakerTag);
                dialog.VolumeDbBox.Text = "0";
                Assert.AreEqual(0f, dialog.VolumeDb);
                dialog.VolumeDbBox.Clear();
                Assert.IsNull(dialog.VolumeDb);
            }
            finally { dialog.Close(); }
        });
    }

    [TestMethod]
    public async Task DialoguePreviews_PauseSeekAndStopOnSwitchOrClose()
    {
        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("LEX_Dialogue_");
            var dialog = new WwiseAddDialogueLineDialog("Test", [], []);
            var male = Substitute.For<IWavePlayer>();
            var female = Substitute.For<IWavePlayer>();
            var shared = Substitute.For<IWavePlayer>();
            try
            {
                string wav = Path.Combine(folder.FullName, "test.wav");
                using (var wave = SilentWave()) File.WriteAllBytes(wav, wave.ToArray());
                Assert.AreEqual(-12f, dialog.VolumeDb);
                dialog.ShepardRadio.IsChecked = true;
                var first = dialog.MalePreview;
                var second = dialog.FemalePreview;
                first.CreateAudioOutput = () => male;
                second.CreateAudioOutput = () => female;
                await first.LoadAsync(wav);
                await second.LoadAsync(wav);
                male.DidNotReceive().Play();
                Click(first.PlayButton);
                Click(first.PlayButton);
                male.Received().Pause();
                first.Seek.Value = 0.5;
                Click(first.PlayButton);
                male.Received(2).Play();
                Click(second.PlayButton);
                male.Received().Stop();
                Assert.AreEqual(0, first.Seek.Value);
                female.Received().Play();
                dialog.NpcRadio.IsChecked = true;
                female.Received().Stop();
                first.CreateAudioOutput = () => shared;
                Click(first.PlayButton);
                shared.Received().Play();
            }
            finally
            {
                dialog.Close();
                folder.Delete(true);
            }
            shared.Received().Dispose();
        }).Task.Unwrap();
    }

    [TestMethod]
    public async Task WwiseEditorWindow_LateStopCannotResetOrLoopAnotherPreview()
    {
        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            var first = Substitute.For<IWavePlayer>();
            var second = Substitute.For<IWavePlayer>();
            var loop = Substitute.For<IWavePlayer>();
            var outputs = new System.Collections.Generic.Queue<IWavePlayer>([first, second, loop]);
            var window = new WwiseEditorWindow { CreateAudioOutput = outputs.Dequeue, LoopAudio = true };
            try
            {
                var firstStream = SilentWave();
                var secondStream = SilentWave();
                await window.PlayAudioAsync(1, "First", () => firstStream);
                await window.PlayAudioAsync(2, "Second", () => secondStream);
                first.Received().Stop();
                window.AudioPosition = 0.5;
                first.PlaybackStopped += Raise.EventWith(first, new StoppedEventArgs());

                Assert.IsFalse(firstStream.CanRead);
                Assert.IsTrue(secondStream.CanRead);
                Assert.AreEqual(1, outputs.Count);
                Assert.AreEqual("Second", window.NowPlayingText);
                Assert.AreEqual(0.5, window.AudioPosition);
                Assert.AreEqual(EFontAwesomeIcon.Solid_Pause, window.PlayPauseIcon);
                window.AudioPlayPauseButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                second.Received().Pause();
                Assert.AreEqual(EFontAwesomeIcon.Solid_Play, window.PlayPauseIcon);
                window.AudioPlayPauseButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                second.Received(2).Play();

                second.PlaybackStopped += Raise.EventWith(second, new StoppedEventArgs());
                loop.Received().Play();
                Assert.AreEqual(0, window.AudioPosition);
                window.AudioStopButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                loop.Received().Stop();
                loop.PlaybackStopped += Raise.EventWith(loop, new StoppedEventArgs());
                Assert.IsFalse(secondStream.CanRead);
                Assert.AreEqual(EFontAwesomeIcon.Solid_Play, window.PlayPauseIcon);
                Assert.AreEqual("Second", window.NowPlayingText);
            }
            finally
            {
                window.Close();
            }
        }).Task.Unwrap();
    }

    [TestMethod]
    public async Task WwiseEditorWindow_OnlyLatestDecodeCanStartPlayback()
    {
        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            var output = Substitute.For<IWavePlayer>();
            var window = new WwiseEditorWindow { CreateAudioOutput = () => output };
            try
            {
                using var releaseFirst = new System.Threading.ManualResetEventSlim();
                var obsolete = SilentWave();
                var first = window.PlayAudioAsync(1, "First", () =>
                {
                    releaseFirst.Wait(TimeSpan.FromSeconds(5));
                    return obsolete;
                });
                bool decodedSecond = false;
                var skipped = window.PlayAudioAsync(2, "Second", () =>
                {
                    decodedSecond = true;
                    return SilentWave();
                });
                var latest = window.PlayAudioAsync(3, "Third", SilentWave);
                releaseFirst.Set();
                await Task.WhenAll(first, skipped, latest);

                Assert.IsFalse(obsolete.CanRead);
                Assert.IsFalse(decodedSecond);
                Assert.AreEqual("Third", window.NowPlayingText);
                output.Received(1).Play();
                output.PlaybackStopped += Raise.EventWith(output, new StoppedEventArgs());
                Assert.AreEqual(EFontAwesomeIcon.Solid_Play, window.PlayPauseIcon);

                using var releasePending = new System.Threading.ManualResetEventSlim();
                var pending = SilentWave();
                var play = window.PlayAudioAsync(4, "Fourth", () =>
                {
                    releasePending.Wait(TimeSpan.FromSeconds(5));
                    return pending;
                });
                window.AudioStopButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                releasePending.Set();
                await play;
                Assert.IsFalse(pending.CanRead);
                output.Received(1).Play();
            }
            finally
            {
                window.Close();
            }
        }).Task.Unwrap();
    }

    [TestMethod]
    public async Task WwiseEditorWindow_OutputErrorDoesNotLoopAndNextSoundCanPlay()
    {
        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            var failed = Substitute.For<IWavePlayer>();
            var next = Substitute.For<IWavePlayer>();
            var outputs = new System.Collections.Generic.Queue<IWavePlayer>([failed, next]);
            var window = new WwiseEditorWindow { CreateAudioOutput = outputs.Dequeue, LoopAudio = true };
            try
            {
                await window.PlayAudioAsync(1, "First", SilentWave);
                failed.PlaybackStopped += Raise.EventWith(failed, new StoppedEventArgs(new IOException("Device lost")));
                Assert.AreEqual(EFontAwesomeIcon.Solid_Play, window.PlayPauseIcon);
                StringAssert.Contains(window.StatusText, "Device lost");
                next.DidNotReceive().Play();

                await window.PlayAudioAsync(2, "Second", SilentWave);
                next.Received().Play();
                Assert.AreEqual(EFontAwesomeIcon.Solid_Pause, window.PlayPauseIcon);
            }
            finally
            {
                window.Close();
                next.PlaybackStopped += Raise.EventWith(next, new StoppedEventArgs());
            }
        }).Task.Unwrap();
    }

    [TestMethod]
    public async Task PackageSwitch_SeparatesDraftAndPackageDecisionsAndWaitsForSave()
    {
        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("LEX_Switch_");
            string path = Path.Combine(folder.FullName, "Original.pcc");
            using (var initial = MEPackageHandler.CreateMemoryEmptyPackage(path, MEGame.LE3))
            {
                WwisePackageSync.CreateNewBankExport(initial, "Original");
                initial.Save(path, compress: false);
            }
            using var pkg = MEPackageHandler.OpenMEPackage(path, forceLoadFromDisk: true);
            var state = new WwiseBankEditorState();
            var draftAnswer = MessageBoxResult.Cancel;
            var saveAnswer = MessageBoxResult.Cancel;
            int prompts = 0;
            var window = new WwiseEditorWindow(state, () => draftAnswer)
            {
                PromptForPackageSave = p =>
                {
                    Assert.AreSame(pkg, p);
                    prompts++;
                    return saveAnswer;
                }
            };
            try
            {
                var bank = pkg.Exports.Single(e => e.ClassName == "WwiseBank");
                state.Load(bank);
                Assert.IsTrue(await window.ConfirmPackageSwitchAsync(pkg));
                state.PerformEdit("Mixer", b => b.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(100)));
                Assert.IsFalse(await window.ConfirmPackageSwitchAsync(pkg));
                Assert.IsTrue(state.IsDirty);
                Assert.AreEqual(0, prompts);
                draftAnswer = MessageBoxResult.No; // Apply, then cancel the package switch.
                Assert.IsFalse(await window.ConfirmPackageSwitchAsync(pkg));
                Assert.IsFalse(state.IsDirty);
                Assert.IsTrue(pkg.IsModified);
                Assert.AreEqual(1, prompts);
                saveAnswer = MessageBoxResult.No;
                Assert.IsTrue(await window.ConfirmPackageSwitchAsync(pkg));
                Assert.IsTrue(pkg.IsModified);
                saveAnswer = MessageBoxResult.Yes;
                Assert.IsTrue(await window.ConfirmPackageSwitchAsync(pkg));
                Assert.IsFalse(pkg.IsModified);
                Assert.AreEqual(3, prompts);
                using var copy = MEPackageHandler.OpenMEPackage(path, forceLoadFromDisk: true);
                Assert.AreEqual(100u, WwiseBankEditorState.PrepareBank(copy.GetUExport(bank.UIndex)).Draft.HIRC.Items.Single().Item.Id);
            }
            finally
            {
                state.Unload();
                window.Close();
                folder.Delete(true);
            }
        }).Task.Unwrap();
    }

    [TestMethod]
    [DataRow(MessageBoxResult.Yes, false)]
    [DataRow(MessageBoxResult.No, true)]
    public void WwiseEditorWindow_CancelClose_PreservesDraftAndBindingsUntilRetry(MessageBoxResult retry, bool shouldApply)
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestWwiseClose.pcc", MEGame.LE3);
            var state = new WwiseBankEditorState();
            var answer = MessageBoxResult.Cancel;
            var window = new WwiseEditorWindow(state, () => answer);
            bool closed = false;
            window.Closed += (_, _) => closed = true;
            bool wasAllowedToClose = LEXMainWindow.IsAllowedToClose;
            try
            {
                var export = WwisePackageSync.CreateNewBankExport(pkg, "Wwise_Close");
                state.Load(export);
                state.PerformEdit("Add mixer", bank => bank.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(100)));
                LEXMainWindow.IsAllowedToClose = true;
                window.Close();

                Assert.IsFalse(closed);
                Assert.IsFalse(LEXMainWindow.IsAllowedToClose);
                Assert.AreSame(window, window.DataContext);
                Assert.IsTrue(state.IsDirty);
                Assert.AreEqual(100u, state.Draft.HIRC.Items.Single().Item.Id);

                answer = retry;
                window.Close();
                Assert.IsTrue(closed);
                Assert.AreEqual(!shouldApply, state.IsDirty);
                var packagedBank = WwiseBankEditorState.PrepareBank(export).Draft;
                Assert.IsNotNull(packagedBank);
                Assert.AreEqual(shouldApply, packagedBank.HIRC?.Items.Any(item => item.Item.Id == 100) == true);
            }
            finally
            {
                LEXMainWindow.IsAllowedToClose = wasAllowedToClose;
                if (!closed)
                {
                    state.Unload();
                    window.Close();
                }
            }
        });
    }

    [TestMethod]
    public void GraphVariablePins_CreateFirstMusicAndBusLinksAndStayAfterCut()
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("BusLinks.pcc", MEGame.LE3);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                state.Load(WwisePackageSync.CreateNewBankExport(pkg, "BusBank"));
                state.PerformEdit("Add nodes", b => b.HIRC.Items.AddRange([
                    WwiseBankFactory.CreateBus(100, 0), WwiseBankFactory.CreateBus(101, 100, isAux: true),
                    WwiseBankFactory.CreateAttenuation(102),
                    new HircItemContainer { Type = new HircSmartType { Value = HircType.AudioDevice }, Item = new EmptyHircItem { Id = 103 } },
                    WwiseBankFactory.CreateMusicTrack(200), WwiseBankFactory.CreateMusicSegment(201),
                    WwiseBankFactory.CreateMusicRandomSequence(202), WwiseBankFactory.CreateMusicSwitch(203)
                ]));
                window.ScopeFullBankBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                WwiseGraphPin Pin(uint id, WwisePinKind kind) => window.GraphNodes.Single(n => n.Id == id).FindPin(kind);
                void Connect(uint from, WwisePinKind output, uint to, WwisePinKind input)
                {
                    var pin = Pin(from, output);
                    Assert.IsFalse(pin.IsConnected);
                    window.GraphConnectCommand.Execute((pin, Pin(to, input)));
                    Assert.IsTrue(pin.IsConnected, output.ToString());
                }
                Assert.IsNull(Pin(101, WwisePinKind.DeviceOut));
                foreach (uint id in new uint[] { 100, 200, 201, 202, 203 })
                    Connect(id, WwisePinKind.AttenuationOut, 102, WwisePinKind.AttenuationIn);
                Connect(100, WwisePinKind.AuxBusOut, 101, WwisePinKind.BusRouteIn);
                Connect(100, WwisePinKind.DuckOut, 101, WwisePinKind.BusRouteIn);
                Connect(100, WwisePinKind.DeviceOut, 103, WwisePinKind.DeviceIn);
                window.GraphCuttingStartedCommand.Execute(null);
                foreach (var edge in window.GraphConnections.Where(c => c.Category == WwiseLinkCategory.Variable))
                    window.GraphRemoveConnectionCommand.Execute(edge);
                window.GraphCuttingCompletedCommand.Execute(null);
                Assert.IsFalse(Pin(100, WwisePinKind.DeviceOut).IsConnected);
                Assert.IsFalse(Pin(200, WwisePinKind.AttenuationOut).IsConnected);
                Assert.IsTrue(state.Undo());
                Assert.AreEqual(8, window.GraphConnections.Count(c => c.Category == WwiseLinkCategory.Variable));
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void GraphMedia_SourceShareSetWinsOverSameIdCustomEffect()
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("SourceCollision.pcc", MEGame.LE3);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                state.Load(WwisePackageSync.CreateNewBankExport(pkg, "SourceCollision"));
                state.PerformEdit("Add nodes", b =>
                {
                    var custom = WwiseBankFactory.CreateItem(HircType.FxCustom, 600);
                    var shared = WwiseBankFactory.CreateItem(HircType.FxShareSet, 600);
                    ((FxCustom)custom.Item).Plugin.PluginId = 0x006A0003;
                    ((FxShareSet)shared.Item).Plugin.PluginId = 0x00650002;
                    b.HIRC.Items.AddRange([custom, shared, WwiseBankFactory.CreateItem(HircType.Sound, 100)]);
                });
                window.ScopeFullBankBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                var sound = window.GraphNodes.Single(n => n.Id == 100);
                var shared = window.GraphNodes.Single(n => n.HircType == HircType.FxShareSet);
                window.GraphConnectCommand.Execute((sound.FindPin(WwisePinKind.MediaOut), shared.FindPin(WwisePinKind.MediaIn)));
                var link = window.GraphConnections.Single(c => c.Kind == WwiseConnectionKind.SourcePlugin);
                Assert.AreSame(shared, link.To.Owner);
                Assert.AreEqual(WwisePinKind.MediaIn, link.To.Kind);
                var index = WwiseBankGraphIndex.Build(state.Draft);
                Assert.AreEqual(sound.HircKey, index.ShareSetUsersByKey[shared.HircKey].Single());
                Assert.IsFalse(index.ShareSetUsersByKey.ContainsKey(new WwiseHircKey(600, WwiseHircNamespace.FxCustom)));
                window.FocusScopeNodeCommand.Execute(sound);
                Assert.AreEqual(HircType.FxShareSet, window.GraphNodes.Single(n => n.Id == 600).HircType);
                Assert.AreEqual(shared.HircKey, window.GraphConnections.Single().To.Owner.HircKey);
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void GraphMedia_SoundAndTrackCanConnectAndDisconnectStreamsAndPlugins()
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("MediaDrag.pcc", MEGame.LE3);
            var bank = WwisePackageSync.CreateNewBankExport(pkg, "MediaBank");
            var stream = ExportCreator.CreateExport(pkg, "Stream_501", "WwiseStream");
            stream.WriteProperty(new IntProperty(501, "Id"));
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                state.Load(bank);
                state.PerformEdit("Add sources", b =>
                {
                    var fx = WwiseBankFactory.CreateItem(HircType.FxCustom, 600);
                    var silence = (FxCustom)fx.Item;
                    silence.Plugin.PluginId = 0x00650002;
                    silence.PluginParameters.PluginParams = new SilencePluginParams { Duration = 2.5f };
                    b.HIRC.Items.AddRange([WwiseBankFactory.CreateSound(100, 200, StreamType.StreamTypeInner.PrefetchStreaming, 40),
                        WwiseBankFactory.CreateMusicTrack(101, 501), fx]);
                });
                window.ScopeFullBankBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                WwiseGraphNode Node(uint id) => window.GraphNodes.Single(n => n.Id == id);
                Sound SoundItem() => (Sound)Node(100).HircContainer.Item;
                MusicTrack Track() => (MusicTrack)Node(101).HircContainer.Item;
                void Link(uint from, uint to) => window.GraphConnectCommand.Execute((
                    Node(from).FindPin(WwisePinKind.MediaOut), Node(to).FindPin(WwisePinKind.MediaIn)));

                Link(100, 501);
                Assert.AreEqual(501u, SoundItem().BankSourceData.MediaInformation.SourceId);
                Assert.AreEqual(0u, SoundItem().BankSourceData.MediaInformation.InMemoryMediaSize);
                Assert.AreEqual(StreamType.StreamTypeInner.Streaming, SoundItem().BankSourceData.StreamType.Value);
                Assert.AreEqual(2, window.GraphConnections.Count(c => c.Kind == WwiseConnectionKind.MediaStream));
                window.GraphDisconnectConnectorCommand.Execute(Node(501).FindPin(WwisePinKind.MediaIn));
                Assert.IsEmpty(window.GraphConnections);
                Assert.AreSame(stream, Node(501).Export);
                Assert.AreEqual(0u, SoundItem().BankSourceData.MediaInformation.SourceId);
                Assert.IsEmpty(Track().Sources);
                Assert.AreEqual(0u, Track().Playlist.Single().SourceId);
                Assert.IsTrue(state.Undo());
                Assert.AreEqual(501u, Track().Playlist.Single().SourceId);

                Link(100, 600);
                Link(101, 600);
                Link(101, 600);
                Assert.HasCount(2, Track().Sources);
                Assert.AreEqual(2, window.GraphConnections.Count(c => c.Kind == WwiseConnectionKind.SourcePlugin));
                Assert.AreEqual(2.5f, ((SilencePluginParams)SoundItem().BankSourceData.PluginParameters.PluginParams).Duration);
                Assert.AreNotSame(SoundItem().BankSourceData.PluginParameters.PluginParams, Track().Sources[1].PluginParameters.PluginParams);
                window.GraphDisconnectConnectorCommand.Execute(Node(600).FindPin(WwisePinKind.MediaIn));
                Assert.IsFalse(WwiseBankOperations.IsSourcePlugin(SoundItem().BankSourceData));
                Assert.AreEqual(501u, Track().Sources.Single().MediaInformation.SourceId);
                Assert.IsTrue(state.Undo());
                Assert.IsTrue(WwiseBankOperations.IsSourcePlugin(Track().Sources[1]));
                Link(100, 501);
                Assert.AreEqual(WwiseBankFactory.VorbisPluginId, SoundItem().BankSourceData.Plugin.PluginId);
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        });
    }

    [TestMethod]
    [DataRow(MEGame.LE2)]
    [DataRow(MEGame.LE3)]
    public void GraphEvent_RetargetAndUnpairOnlyTheDraggedExport(MEGame game)
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("GraphEvent.pcc", game);
            var bank = WwisePackageSync.CreateNewBankExport(pkg, "EventBank");
            uint old = WwiseHelper.GetId("Play_Old");
            var ev = WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, bank, "Play_Old", old);
            var other = ExportCreator.CreateExport(pkg, "Other", "WwiseEvent");
            WwisePackageSync.WriteWwiseEventExport(other, bank, old, [], null);
            var stream = ExportCreator.CreateExport(pkg, "Stream_501", "WwiseStream");
            stream.WriteProperty(new IntProperty(501, "Id"));
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                state.Load(bank);
                state.PerformEdit("Add events", b =>
                {
                    WwiseBankOperations.CreateSoundEventChain(b, "Play_Old", 501, StreamType.StreamTypeInner.Streaming, 0);
                    WwiseBankOperations.CreateSoundEventChain(b, "Play_New", 501, StreamType.StreamTypeInner.Streaming, 0);
                });
                window.ScopeFullBankBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                uint next = WwiseHelper.GetId("Play_New");
                WwiseGraphConnection Link(ExportEntry exp) => window.GraphConnections.Single(c => c.From.Owner.Export == exp);
                void Connect(uint id) => window.GraphConnectCommand.Execute((
                    window.GraphNodes.Single(n => n.Export == ev).FindPin(WwisePinKind.EventExportOut),
                    window.GraphNodes.Single(n => n.HircType == HircType.Event && n.Id == id).FindPin(WwisePinKind.EventIn)));
                var original = Link(ev).From.Owner;
                Connect(next);
                Assert.AreSame(original, Link(ev).From.Owner);
                Assert.AreEqual(next, Link(ev).To.Owner.Id);
                Assert.AreEqual(old, Link(other).To.Owner.Id);
                Assert.AreEqual(old, WwisePackageSync.GetEventId(ev));
                Assert.IsTrue(state.Undo());
                Assert.AreEqual(old, Link(ev).To.Owner.Id);
                Assert.IsTrue(state.Redo());
                Assert.IsTrue(window.TryApplyBank());
                Assert.AreEqual(next, WwisePackageSync.GetEventId(ev));
                Assert.AreSame(other, WwisePackageSync.FindWwiseEventExports(pkg, old).Single());
                Assert.AreSame(bank, WwisePackageSync.GetLinkedBankExport(ev));
                if (game == MEGame.LE3)
                    Assert.AreEqual(stream.UIndex, ev.GetBinaryData<WwiseEvent>().Links.Single().WwiseStreams.Single());

                window.GraphRemoveConnectionCommand.Execute(Link(ev));
                Assert.IsFalse(window.GraphConnections.Any(c => c.From.Owner.Export == ev));
                Assert.AreEqual(next, WwisePackageSync.GetEventId(ev));
                Assert.IsTrue(window.TryApplyBank());
                Assert.AreEqual(0u, WwisePackageSync.GetEventId(ev));
                Assert.IsNull(WwisePackageSync.GetLinkedBankExport(ev));
                Assert.AreSame(other, WwisePackageSync.FindWwiseEventExports(pkg, old).Single());
                Assert.IsEmpty(WwisePackageSync.FindWwiseEventExports(pkg, next));
                Assert.AreEqual("Play_Old", ev.ObjectName.Instanced);
                ev.WriteProperty(new BoolProperty(true, "IsLocalised"));
                Assert.IsFalse(state.Undo());
                Assert.IsFalse(state.Redo());
                Assert.IsTrue(window.TryApplyBank());
                Assert.IsTrue(ev.GetProperty<BoolProperty>("IsLocalised").Value);
                Assert.AreEqual(0u, WwisePackageSync.GetEventId(ev));
                window.ScopeSelectedBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                window.SelectHircById(old);
                window.ShowExportInGraph(ev, new System.Windows.Point(300, 200));
                Connect(old);
                Assert.AreEqual(old, Link(ev).To.Owner.Id);
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void GraphEvent_PendingExportRemainsAvailableForReconnection(bool applyWhileDisconnected)
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("PendingPair.pcc", MEGame.LE3);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                state.Load(WwisePackageSync.CreateNewBankExport(pkg, "PendingBank"));
                uint first = WwiseHelper.GetId("Play_First");
                uint second = WwiseHelper.GetId("Play_Second");
                state.PerformEdit("Add events", b =>
                {
                    WwiseBankOperations.CreateSoundEventChain(b, "Play_First", 501, StreamType.StreamTypeInner.Streaming, 0);
                    WwiseBankOperations.CreateSoundEventChain(b, "Play_Second", 502, StreamType.StreamTypeInner.Streaming, 0);
                }, new PendingPackageChange("Create event") { Events = [new(first, "Play_First")] });
                window.ScopeFullBankBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                var node = window.GraphNodes.Single(n => n.IsExportNode);
                var output = node.FindPin(WwisePinKind.EventExportOut);
                window.GraphDisconnectConnectorCommand.Execute(output);
                Assert.IsFalse(output.IsConnected);
                if (applyWhileDisconnected)
                {
                    Assert.IsTrue(window.TryApplyBank());
                    Assert.AreSame(node, window.GraphNodes.Single(n => n.IsExportNode));
                    Assert.IsNotNull(node.Export);
                    Assert.AreEqual(0u, WwisePackageSync.GetEventId(node.Export));
                    Assert.IsFalse(output.IsConnected);
                }
                window.GraphConnectCommand.Execute((window.GraphNodes.Single(n => n.Id == second).FindPin(WwisePinKind.EventIn), output));
                Assert.IsTrue(output.IsConnected);
                Assert.AreEqual(applyWhileDisconnected, node.Export != null);
                Assert.IsTrue(window.TryApplyBank());
                Assert.AreSame(node.Export, WwisePackageSync.FindWwiseEventExports(pkg, second).Single());
                Assert.IsEmpty(WwisePackageSync.FindWwiseEventExports(pkg, first));
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void MusicTrack_MediaDragAddsOneUndoableStreamSource()
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TrackLink.pcc", MEGame.LE3);
            var bank = WwisePackageSync.CreateNewBankExport(pkg, "TrackBank");
            ExportCreator.CreateExport(pkg, "Stream_502", "WwiseStream").WriteProperty(new IntProperty(502, "Id"));
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                state.Load(bank);
                state.PerformEdit("Add tracks", b =>
                {
                    b.HIRC.Items.Add(WwiseBankFactory.CreateMusicSegment(100));
                    b.HIRC.Items.Add(WwiseBankFactory.CreateMusicTrack(101, 501));
                    b.HIRC.Items.Add(WwiseBankFactory.CreateMusicTrack(102, 502));
                    WwiseBankOperations.SetDirectParent(b, 101, 100);
                    WwiseBankOperations.SetDirectParent(b, 102, 100);
                });
                window.SelectHircById(100);
                var media = window.GraphNodes.Single(n => n.Id == 101).FindPin(WwisePinKind.MediaOut);
                var stream = window.GraphNodes.Single(n => n.IsExportNode).FindPin(WwisePinKind.MediaIn);
                MusicTrack Track() => (MusicTrack)WwiseBankOperations.FindItem(state.Draft, media.Owner.HircKey).Item;

                window.GraphConnectCommand.Execute((media, stream));
                Assert.AreEqual(2, Track().Sources.Count);
                Assert.AreEqual(501u, Track().Sources[0].MediaInformation.SourceId);
                var added = Track().Sources[1];
                Assert.AreEqual(502u, added.MediaInformation.SourceId);
                Assert.AreEqual(StreamType.StreamTypeInner.Streaming, added.StreamType.Value);
                Assert.AreEqual(WwiseBankFactory.VorbisPluginId, added.Plugin.PluginId);
                Assert.AreEqual(501u, Track().Playlist.Single().SourceId);
                Assert.IsTrue(window.GraphConnections.Any(c => c.From == media && c.To == stream));

                window.GraphConnectCommand.Execute((stream, media));
                Assert.AreEqual(2, Track().Sources.Count);
                Assert.IsTrue(state.Undo());
                Assert.AreEqual(501u, Track().Sources.Single().MediaInformation.SourceId);
                Assert.IsTrue(state.Redo());
                Assert.AreEqual(502u, Track().Sources[1].MediaInformation.SourceId);
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        });
    }

    [TestMethod]
    [DataRow(WwiseImportStorageMode.PccStream, false)]
    [DataRow(WwiseImportStorageMode.AfcStream, false)]
    [DataRow(WwiseImportStorageMode.PccStream, true)]
    [DataRow(WwiseImportStorageMode.AfcStream, true)]
    public async Task MusicTrack_ImportedStreamIsVisibleAndPlayableBeforeApply(WwiseImportStorageMode storage, bool prefetch)
    {
        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("LEX_Track_");
            string wav = Path.Combine(folder.FullName, "TestTrack.wav");
            string afc = Path.Combine(folder.FullName, $"{folder.Name}.afc");
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage(Path.Combine(folder.FullName, "Track.pcc"), MEGame.LE3);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            var dialog = new WwiseQuickImportDialog(folder.Name, [], createEventMode: false, initialStorage: storage);
            try
            {
                state.Load(WwisePackageSync.CreateNewBankExport(pkg, "Wwise_Track"));
                state.PerformEdit("Add track", b => b.HIRC.Items.Add(WwiseBankFactory.CreateMusicTrack(100, 123)));
                window.SelectHircById(100);
                using (var wave = SilentWave()) File.WriteAllBytes(wav, wave.ToArray());
                dialog.FilePathBox.Text = wav;
                dialog.PrefetchBox.IsChecked = prefetch;
                dialog.PrefetchBytesBox.Text = "1";
                await window.ExecuteAudioImportAsync(dialog, 100, 0);

                var pending = state.PendingStreams.Single();
                var track = state.Draft.HIRC.Items.Select(i => i.Item).OfType<MusicTrack>().Single();
                Assert.AreEqual(pending.Id, track.Playlist.Single().SourceId);
                Assert.AreEqual(prefetch ? StreamType.StreamTypeInner.PrefetchStreaming : StreamType.StreamTypeInner.Streaming,
                    track.Sources.Single().StreamType.Value);
                Assert.AreEqual(prefetch ? 1 : 0, state.Draft.EmbeddedFiles.Count);
                Assert.IsNull(WwisePackageSync.FindWwiseStreamExport(pkg, pending.Id));
                Assert.IsFalse(File.Exists(afc));
                Assert.AreSame(pending.Wem, window.ResolvePlayableMedia(pending.Id, out _));
                Assert.AreEqual("TestTrack", window.PackageStreams.Single().Name);
                Assert.IsTrue(FindDescendants<System.Windows.Controls.TextBlock>(window.InspectorHost)
                    .Any(t => t.Text.Contains("WwiseStream") && t.Text.Contains("TestTrack")));
                Assert.IsFalse(window.ValidationIssues.Any(i => i.Message.Contains("not found as a WwiseStream")));
                var link = window.GraphConnections.Single(c => c.Kind == WwiseConnectionKind.MediaStream);
                Assert.AreEqual(HircType.MusicTrack, link.From.Owner.HircType);
                Assert.IsTrue(link.From.Owner.CanPlayAudio);
                Assert.AreEqual(pending.Id, link.To.Owner.PlayableSourceId);
                Assert.IsNull(link.To.Owner.Export);

                Assert.IsTrue(state.Undo());
                Assert.IsFalse(window.GraphNodes.Any(n => n.IsExportNode));
                Assert.IsEmpty(window.PackageStreams);
                Assert.IsNull(window.ResolvePlayableMedia(pending.Id, out _));
                Assert.IsTrue(state.Redo());
                var node = window.GraphNodes.Single(n => n.IsExportNode);
                node.Location = new System.Windows.Point(500, 250);
                window.SelectedGraphNodes.Clear();
                window.SelectedGraphNodes.Add(node);
                Assert.IsTrue(window.TryApplyBank());
                Assert.AreSame(node, window.GraphNodes.Single(n => n.IsExportNode));
                Assert.AreEqual(new System.Windows.Point(500, 250), node.Location);
                Assert.IsNotNull(node.Export);
                Assert.AreSame(WwisePackageSync.FindWwiseStreamExport(pkg, pending.Id), node.Export);
                Assert.AreSame(node.Export, window.PackageStreams.Single().Export);
                Assert.AreEqual(storage == WwiseImportStorageMode.AfcStream, File.Exists(afc));
                Assert.IsEmpty(state.PendingStreams);
            }
            finally
            {
                dialog.Close();
                state.Unload();
                window.Close();
                folder.Delete(true);
            }
        }).Task.Unwrap();
    }

    [TestMethod]
    [DataRow(WwiseImportStorageMode.PccStream)]
    [DataRow(WwiseImportStorageMode.Embedded)]
    public async Task ImportWithEvents_PreviewsPlayAndStopAndPromotesTheSelectedNode(WwiseImportStorageMode storage)
    {
        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("ImportEvents.pcc", MEGame.LE3);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            var dialog = new WwiseQuickImportDialog("Test", [], initialStorage: storage);
            string wav = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.wav");
            try
            {
                state.Load(WwisePackageSync.CreateNewBankExport(pkg, "TestBank"));
                using (var wave = SilentWave()) File.WriteAllBytes(wav, wave.ToArray());
                dialog.FilePathBox.Text = wav;
                dialog.EventNameBox.Text = "Play_Test";
                dialog.CreateStopEventCheckBox.IsChecked = true;
                dialog.StopEventNameBox.Text = "Stop_Test";
                await window.ExecuteAudioImportAsync(dialog, null, -1);

                uint play = WwiseHelper.GetId("Play_Test");
                uint stop = WwiseHelper.GetId("Stop_Test");
                Assert.IsEmpty(pkg.Exports.Where(e => e.ClassName == "WwiseEvent"));
                Assert.IsFalse(window.ValidationIssues.Any(i => i.Message.Contains("no matching WwiseEvent")));
                Assert.IsTrue(FindDescendants<System.Windows.Controls.TextBlock>(window.InspectorHost)
                    .Any(t => t.Text.Contains("Play_Test") && t.Text.Contains("pending")));
                var row = FindDescendants<System.Windows.Controls.ListBox>(window.ContentsHost)
                    .SelectMany(list => list.Items.OfType<WwiseContentsRow>()).Single(r => r.Name == "Play_Test" && r.Export != null);
                WwiseContentsViewBuilder.NavigateToRow(window, row);
                Assert.AreSame(row.Export, window.SelectedGraphNodes.Single().ExportReference);
                window.SelectHircById(stop);
                Assert.IsTrue(window.GraphConnections.Any(c => c.From.Owner.ExportReference?.IsEvent == true
                    && c.From.Owner.Id == stop && c.To.Owner.HircType == HircType.Event));

                Assert.IsTrue(state.Undo());
                Assert.IsEmpty(window.GraphNodes);
                Assert.IsTrue(state.Redo());
                window.SelectHircById(play);
                var node = window.GraphNodes.Single(n => n.IsExportNode && n.Id == play);
                Assert.IsTrue(node.ExportReference.IsPending);
                Assert.IsFalse(node.CanPlayAudio);
                node.Location = new System.Windows.Point(-400, 75);
                window.SelectedGraphNodes.Clear();
                window.SelectedGraphNodes.Add(node);
                Assert.IsTrue(window.TryApplyBank());
                Assert.AreSame(node, window.SelectedGraphNodes.Single());
                Assert.AreEqual(new System.Windows.Point(-400, 75), node.Location);
                Assert.IsFalse(node.ExportReference.IsPending);
                Assert.AreSame(node.Export, WwisePackageSync.FindWwiseEventExports(pkg, play).Single());
                var links = node.Export.GetBinaryData<WwiseEvent>().Links.Single().WwiseStreams;
                if (storage == WwiseImportStorageMode.PccStream)
                    Assert.AreEqual(window.PackageStreams.Single().Export.UIndex, links.Single());
                else Assert.IsEmpty(links);
                var stopExport = WwisePackageSync.FindWwiseEventExports(pkg, stop).Single();
                Assert.IsEmpty(stopExport.GetBinaryData<WwiseEvent>().Links.Single().WwiseStreams);
            }
            finally
            {
                dialog.Close();
                state.Unload();
                window.Close();
                File.Delete(wav);
            }
        }).Task.Unwrap();
    }

    [TestMethod]
    public void MediaTab_OnlyListsStreamsReferencedByTheDraft()
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("MediaTab.pcc", MEGame.LE3);
            var bank = WwisePackageSync.CreateNewBankExport(pkg, "MediaBank");
            foreach (int id in new[] { 501, 502, 503 })
                ExportCreator.CreateExport(pkg, $"Stream_{id}", "WwiseStream").WriteProperty(new IntProperty(id, "Id"));

            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                state.Load(bank);
                Assert.IsEmpty(window.PackageStreams);
                state.PerformEdit("Add sources", b => b.HIRC.Items.AddRange([
                    WwiseBankFactory.CreateSound(100, 501, StreamType.StreamTypeInner.PrefetchStreaming, 0),
                    WwiseBankFactory.CreateMusicTrack(101, 501),
                    WwiseBankFactory.CreateSound(102, 502, StreamType.StreamTypeInner.DataBnk, 0)
                ]));
                var row = window.PackageStreams.Single();
                Assert.AreEqual(501u, row.Id);
                Assert.AreEqual(2, row.ReferenceCount);
                Assert.IsTrue(state.Undo());
                Assert.IsEmpty(window.PackageStreams);
                Assert.IsTrue(state.Redo());
                Assert.AreEqual(501u, window.PackageStreams.Single().Id);
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void ManualEventPairing_WaitsForPendingStreamAndCanBeUndoneSeparately()
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("Pairing.pcc", MEGame.LE3);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                state.Load(WwisePackageSync.CreateNewBankExport(pkg, "TestBank"));
                state.PerformEdit("Add audio", b => WwiseBankOperations.CreateSoundEventChain(b, "Play_Test", 987,
                    StreamType.StreamTypeInner.Streaming, 0), new PendingPackageChange("Stream")
                    {
                        Streams = [new(987, "Test", [1, 2, 3])]
                    });
                uint id = WwiseHelper.GetId("Play_Test");
                window.SelectHircById(id);
                Assert.IsTrue(window.ValidationIssues.Any(i => i.Message.Contains("no matching WwiseEvent")));
                window.CreateOrSyncUeEvent(id, "Play_Test");
                Assert.IsEmpty(WwisePackageSync.FindWwiseEventExports(pkg, id));
                Assert.IsTrue(window.GraphNodes.Any(n => n.ExportReference?.IsEvent == true));
                Assert.IsTrue(((IWwiseInspectorHost)window).NameResolver.TryResolve(id, out string label));
                Assert.AreEqual("Play_Test", label);
                Assert.IsTrue(state.Undo());
                Assert.IsFalse(window.GraphNodes.Any(n => n.ExportReference?.IsEvent == true));
                Assert.AreEqual(987u, window.PackageStreams.Single().Id);
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        });
    }

    [TestMethod]
    [DataRow(MEGame.LE2, false, 269564642u, 269564642u, 999367376u)]
    [DataRow(MEGame.LE2, true, 539942571u, 539942571u, 558955544u)]
    [DataRow(MEGame.LE3, false, 1024529440u, 841563079u, 301674290u)]
    [DataRow(MEGame.LE3, true, 30405860u, 765808416u, 1778000592u)]
    public async Task DialogueRoutes_ImportAndReopen(MEGame game, bool ambient, uint npcRoot, uint playerRoot, uint npcBus)
    {
        if (!Directory.Exists(LegendaryExplorerCore.GameFilesystem.MEDirectories.GetBioGamePath(game)))
            Assert.Inconclusive($"Requires {game} dialogue donors.");
        var folder = Directory.CreateTempSubdirectory("LEX_Dialogue_");
        try
        {
            string wav = Path.Combine(folder.FullName, "test.wav");
            using (var wave = SilentWave()) File.WriteAllBytes(wav, wave.ToArray());
            var wem = await WwiseConversion.EncodeAsync(game, wav, 44100);
            uint prefix = WwiseMedia.DialogueMediaSize(wem);
            Assert.IsTrue(prefix > 94 && prefix < wem.Length);
            string file = Path.Combine(folder.FullName, "Test_LOC_INT.pcc");
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage(file, game);
            var setup = new WwiseDialogueBankSetup(game, "test_d", !ambient, ambient, true, true, ["hench_tali"]);
            var bank = ambient
                ? WwisePackageSync.CreateDialogueBankExport(pkg, setup, setup.Build())
                : WwisePackageSync.CreateNewBankExport(pkg, "test_d", dialogue: true);
            var state = new WwiseBankEditorState();
            state.Load(bank);
            string afc = Path.Combine(folder.FullName, "TestDialogue_Int.afc");
            var radio = WwiseDialogueEffect.ForGame(game).First(p => p.Name.StartsWith("Radio"));
            WwiseDialogueEdit Add(int tlk, string tag, DialogueTakes takes)
            {
                var exports = WwiseExportIndex.Build(pkg).WithChanges(bank, state.PendingChanges);
                var edit = new WwiseDialogueEdit(state.Draft, exports, game, "test_d", tlk, tag, ambient, takes,
                    wem, wem, afc, effect: tlk == 123 ? radio : null);
                Assert.IsTrue(state.PerformEdit(edit.Change.Description, edit.Apply, edit.Change));
                return edit;
            }

            var npc = Add(123, "hench_tali", DialogueTakes.Shared);
            Assert.IsTrue(state.Undo());
            Assert.IsFalse(File.Exists(afc));
            Assert.IsFalse(pkg.Exports.Any(e => e.ClassName is "WwiseEvent" or "WwiseStream"));
            Assert.IsTrue(state.Redo());
            Assert.Throws<InvalidOperationException>(() => Add(123, "hench_tali", DialogueTakes.Shared));
            var first = state.ApplyToPackage();
            Assert.IsFalse(first.Any(i => i.Severity == WwiseValidationSeverity.Error), string.Join(", ", first));
            var player = Add(124, null, DialogueTakes.Both);
            Add(125, "hench_tali", DialogueTakes.Shared);
            Add(126, null, DialogueTakes.Female);
            var issues = state.ApplyToPackage();
            Assert.IsFalse(issues.Any(i => i.Severity == WwiseValidationSeverity.Error), string.Join(", ", issues));
            using var saved = pkg.SaveToStream(false);
            saved.Position = 0;
            using var reopened = MEPackageHandler.OpenMEPackageFromStream(saved, file);
            bool le2 = game == MEGame.LE2;
            string parent = le2 ? "test_d_S" : "test_d_D.Audio";
            var export = reopened.FindExport(parent + ".test_d");
            Assert.IsTrue(export.GetProperty<BoolProperty>("IsLocalised").Value);
            var parsed = export.GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>().Bank;
            Assert.AreEqual(684519430u, parsed.BKHD.LanguageIdStringHash);
            Assert.AreEqual(7572u, parsed.BKHD.ProjectId);
            Assert.AreEqual(4, parsed.BKHD.Padding.Padding.Length);
            var mixers = parsed.HIRC.Items.Select(i => i.Item).OfType<ActorMixer>().ToDictionary(a => a.Id);
            Assert.AreEqual(le2 ? 7 : 8, mixers.Count);
            var loaded = new HashSet<uint>();
            foreach (var entry in parsed.HIRC.Items)
            {
                if (entry.Item is ActorMixer mixer)
                    Assert.IsTrue(mixer.Children.ChildrenValues.All(loaded.Contains), $"Forward child reference in mixer {mixer.Id}");
                if (entry.Item is Sound or ActorMixer) loaded.Add(entry.Item.Id);
            }
            Assert.AreEqual(npcBus, mixers[npcRoot].NodeBaseParameters.OverrideBusId);
            Assert.IsTrue(mixers[npcRoot].NodeBaseParameters.Rtpc.Rtpcs.Count > 0);
            Assert.IsTrue(parsed.HIRC.Items.Any(i => i.Item is Attenuation));
            Assert.IsTrue(parsed.HIRC.Items.Any(i => i.Item is FxShareSet));
            var sounds = parsed.HIRC.Items.Select(i => i.Item).OfType<Sound>().ToList();
            Assert.AreEqual(7, sounds.Count);
            var labels = WwiseNodeLabels.Read(export);
            Assert.IsTrue(sounds.All(s => labels.ContainsKey(new(s.Id, WwiseHircNamespace.AudioNode))));
            Assert.AreEqual(7, labels.Keys.Count(k => k.Namespace == WwiseHircNamespace.Action));
            Assert.AreEqual(2, sounds.Count(s => s.BankSourceData.MediaInformation.SourceId == npc.Change.Streams.Single().Id));
            foreach (var sound in sounds)
            {
                var media = sound.BankSourceData.MediaInformation;
                Assert.AreEqual(media.SourceId == npc.Change.Streams.Single().Id, radio.Matches(sound.NodeBaseParameters.FxParams));
                Assert.AreEqual(prefix, media.InMemoryMediaSize);
                Assert.AreEqual(MediaInformation.MediaInformationFlags.IsLanguageSpecific, media.Flags);
                Assert.AreEqual(le2 ? -6f : -12f, sound.NodeBaseParameters.InitialParams62.ParameterValues.Single().Float);
                var leaf = mixers[sound.NodeBaseParameters.DirectParentId];
                var middle = mixers[leaf.NodeBaseParameters.DirectParentId];
                var root = mixers[middle.NodeBaseParameters.DirectParentId];
                CollectionAssert.Contains(root.Children.ChildrenValues, middle.Id);
                CollectionAssert.Contains(middle.Children.ChildrenValues, leaf.Id);
                CollectionAssert.Contains(leaf.Children.ChildrenValues, sound.Id);
                bool isPlayer = player.Change.Streams.Any(s => s.Id == media.SourceId);
                if (isPlayer) Assert.AreEqual(playerRoot, root.Id);
                if (media.SourceId == npc.Change.Streams.Single().Id)
                {
                    Assert.AreEqual(npcRoot, root.Id);
                    Assert.AreEqual(new WwiseDialogueRoute(game, ambient, "hench_tali").SpeakerId, middle.Id);
                    Assert.AreEqual(4, leaf.Children.ChildrenValues.Count);
                }
            }
            var streams = reopened.Exports.Where(e => e.ClassName == "WwiseStream").ToList();
            Assert.AreEqual(5, streams.Count);
            Assert.IsTrue(streams.All(s => s.Parent.InstancedFullPath == (le2 ? parent : parent + ".Int")));
            Assert.IsTrue(streams.Any(s => s.ObjectNameString == (le2
                ? "en_us_player_f_test_d_00000124_f_wav" : "en-us,player_f,test_d,00000124_f_wav")));
            var events = reopened.Exports.Where(e => e.ClassName == "WwiseEvent").ToList();
            Assert.AreEqual(7, events.Count);
            const UnrealFlags.EObjectFlags voice = UnrealFlags.EObjectFlags.Public | UnrealFlags.EObjectFlags.LocalizedResource;
            const UnrealFlags.EObjectFlags standalone = UnrealFlags.EObjectFlags.Standalone;
            const UnrealFlags.EObjectFlags mask = voice | standalone;
            Assert.AreEqual(le2 ? voice : mask, export.ObjectFlags & mask);
            Assert.IsTrue(streams.All(s => (s.ObjectFlags & mask) == voice));
            Assert.IsTrue(events.All(e => (e.ObjectFlags & mask) == mask));
            Assert.IsTrue(streams.Concat(events).Append(export).All(e => e.IsForcedExport));
            foreach (var ev in events)
            {
                Assert.AreEqual(export.UIndex, WwisePackageSync.GetEventBankIndex(ev));
                Assert.IsTrue(ev.GetProperty<BoolProperty>("IsLocalised").Value);
                var links = le2 ? ev.GetProperty<ArrayProperty<StructProperty>>("References").Single()
                    .GetProp<StructProperty>("Relationships").GetProp<ArrayProperty<ObjectProperty>>("Streams").Select(s => s.Value)
                    : ev.GetBinaryData<WwiseEvent>().Links.Single().WwiseStreams;
                CollectionAssert.AreEqual(streams.Select(s => s.UIndex).ToArray(), links.ToArray());
                if (!le2) Assert.IsTrue(ev.GetProperty<FloatProperty>("DurationSeconds").Value > 0);
            }
        }
        finally { folder.Delete(true); }
    }

    [TestMethod]
    public async Task DialogueEvents_LinkToSharedStreamQueuedAfterEvents()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("Dialogue.pcc", MEGame.LE3);
        var state = new WwiseBankEditorState();
        var bank = WwisePackageSync.CreateNewBankExport(pkg, "DialogueBank");
        state.Load(bank);
        const string male = "VO_123_m_Play";
        const string female = "VO_123_f_Play";
        state.PerformEdit("Dialogue", b => WwiseBankOperations.AddDialogueLinePair(b, 123, 456),
            new PendingPackageChange("Dialogue events")
            {
                Events = [new(WwiseHelper.GetId(male), male, Localised: true),
                          new(WwiseHelper.GetId(female), female, Localised: true)]
            });
        string wav = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.wav");
        try
        {
            using (var wave = SilentWave()) File.WriteAllBytes(wav, wave.ToArray());
            var wem = await WwiseConversion.EncodeAsync(MEGame.LE3, wav, 24000);
            state.PerformEdit("Audio", _ => { }, new PendingPackageChange("Shared audio")
            {
                Streams = [new(456, "Shared", wem, Dialogue: true)]
            });
            var preview = WwiseExportIndex.Build(pkg).WithChanges(bank, state.PendingChanges);
            var (nodes, edges) = WwiseGraphAndTreeBuilder.BuildGraph(state.Draft, pkg, new WwiseNameResolver(),
                WwiseBusRouting.FromBank(state.Draft), true, null, [], preview);
            Assert.AreEqual(2, nodes.Count(n => n.ExportReference?.IsEvent == true));
            Assert.AreEqual(2, edges.Count(c => c.From.Kind == WwisePinKind.EventExportOut));
            Assert.IsEmpty(pkg.Exports.Where(e => e.ClassName is "WwiseStream" or "WwiseEvent"));
            state.ApplyToPackage();
            state.ApplyToPackage();
            var shared = pkg.Exports.Single(e => e.ClassName == "WwiseStream");
            Assert.IsTrue(bank.ObjectFlags.HasFlag(UnrealFlags.EObjectFlags.LocalizedResource));
            Assert.IsTrue(shared.ObjectFlags.HasFlag(UnrealFlags.EObjectFlags.LocalizedResource));
            int streamIndex = shared.UIndex;
            var events = pkg.Exports.Where(e => e.ClassName == "WwiseEvent").ToList();
            Assert.AreEqual(2, events.Count);
            foreach (var ev in events)
            {
                Assert.IsTrue(ev.GetProperty<BoolProperty>("IsLocalised").Value);
                Assert.AreEqual(streamIndex, ev.GetBinaryData<WwiseEvent>().Links.Single().WwiseStreams.Single());
            }
        }
        finally
        {
            File.Delete(wav);
        }
    }

    [TestMethod]
    public void DraftExports_ReIdAndUndoPreservePairingsAndDoNotDuplicateExistingEvents()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("Rename.pcc", MEGame.LE3);
        var state = new WwiseBankEditorState();
        var bank = WwisePackageSync.CreateNewBankExport(pkg, "OldBank");
        state.Load(bank);
        uint oldId = WwiseHelper.GetId("Play_Old");
        var existing = WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, bank, "Play_Old", oldId);
        var package = WwiseExportIndex.Build(pkg);
        WwiseExportIndex Preview() => package.WithChanges(bank, state.PendingChanges);

        state.PerformEdit("Add audio", b => WwiseBankOperations.CreateSoundEventChain(b, "Play_Old", 987,
            StreamType.StreamTypeInner.Streaming, 0), new PendingPackageChange("Update pairing")
            {
                Events = [new(oldId, "Play_Old")],
                Streams = [new(987, "OldStream", [1, 2, 3])]
            });
        Assert.AreSame(existing, Preview().Events[oldId].Single().Export);

        var change = new PendingPackageChange("Rename");
        state.PerformEdit("Re-ID", b =>
        {
            var result = WwiseBankOperations.ReIdBank(b, new WwiseBankReIdOptions { NewBankName = "NewBank" });
            change.ReId = new PendingBankReId("NewBank", result,
                new System.Collections.Generic.Dictionary<uint, string> { [oldId] = "Play_New" },
                new System.Collections.Generic.Dictionary<uint, string> { [987] = "NewStream" });
        }, change);

        var preview = Preview();
        var ev = preview.Events[change.ReId.Result.HircIdMap[oldId]].Single();
        Assert.AreSame(existing, ev.Export);
        Assert.AreEqual("Play_New", ev.Name);
        Assert.AreEqual("NewStream", preview.Streams[change.ReId.Result.StreamSourceIdMap[987]].Name);
        Assert.IsFalse(preview.EventIds.Contains(oldId));
        Assert.AreEqual("Play_Old", existing.ObjectName.Instanced);
        Assert.AreEqual("OldBank", bank.ObjectName.Instanced);
        Assert.IsTrue(state.Undo());
        Assert.AreEqual("Play_Old", Preview().Events[oldId].Single().Name);
        Assert.AreEqual("OldStream", Preview().Streams[987].Name);
        state.Revert();
        Assert.AreSame(package, Preview());
    }

    [TestMethod]
    [DataRow(MEGame.LE2, WwiseImportStorageMode.AfcStream)]
    [DataRow(MEGame.LE2, WwiseImportStorageMode.PccStream)]
    [DataRow(MEGame.LE3, WwiseImportStorageMode.AfcStream)]
    [DataRow(MEGame.LE3, WwiseImportStorageMode.PccStream)]
    public async Task Prefetch_ImportReplaceRollbackAndReopen(MEGame game, WwiseImportStorageMode storage)
    {
        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("LEX_Prefetch_");
            string path = Path.Combine(folder.FullName, "Pair.pcc");
            string afc = Path.Combine(folder.FullName, folder.Name + ".afc");
            bool external = storage == WwiseImportStorageMode.AfcStream;
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage(path, game);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            var dialog = new WwiseQuickImportDialog(folder.Name, [], initialStorage: storage);
            try
            {
                var bank = WwisePackageSync.CreateNewBankExport(pkg, "PairBank");
                state.Load(bank);
                string wav = Path.Combine(folder.FullName, "Pair.wav");
                using (var wave = SilentWave()) File.WriteAllBytes(wav, wave.ToArray());
                dialog.FilePathBox.Text = wav;
                dialog.EventNameBox.Text = "Play_Pair";
                dialog.CreateStopEventCheckBox.IsChecked = true;
                dialog.PrefetchBox.IsChecked = true;
                dialog.PrefetchBytesBox.Text = "1";
                await window.ExecuteAudioImportAsync(dialog, null, -1);
                var pending = state.PendingStreams.Single();
                uint id = pending.Id;
                var prefix = state.Draft.EmbeddedFiles.Single().Data;
                Assert.IsTrue(WwiseMedia.IsPreload(prefix));
                Assert.IsTrue(pending.Wem.AsSpan().StartsWith(prefix));
                Assert.AreSame(pending.Wem, window.ResolvePlayableMedia(id, out _));
                Assert.IsTrue(state.Undo());
                Assert.IsEmpty(state.Draft.EmbeddedFiles);
                Assert.IsNull(window.ResolvePlayableMedia(id, out _));
                Assert.IsTrue(state.Redo());
                Assert.IsFalse(File.Exists(afc));
                Assert.IsTrue(state.PerformEdit("Share with music", b => b.HIRC.Items.Add(
                    WwiseBankFactory.CreateMusicTrack(200, id, StreamType.StreamTypeInner.PrefetchStreaming, (uint)prefix.Length))));
                state.PerformEdit("Fail after writing", _ => { }, new PendingPackageChange("Fail", _ => throw new IOException()));
                Assert.ThrowsExactly<IOException>(() => state.ApplyToPackage());
                Assert.IsFalse(File.Exists(afc));
                Assert.IsNull(WwisePackageSync.FindWwiseStreamExport(pkg, id));
                Assert.IsTrue(state.Undo());
                Assert.IsTrue(window.TryApplyBank());
                var stream = WwisePackageSync.FindWwiseStreamExport(pkg, id);
                Assert.AreEqual(external, File.Exists(afc));
                CollectionAssert.AreEqual(pending.Wem, window.ResolvePlayableMedia(id, out _));
                pkg.Save(path, compress: false);
                using (var copy = MEPackageHandler.OpenMEPackage(path, forceLoadFromDisk: true))
                {
                    var savedPrefix = copy.GetUExport(bank.UIndex).GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>()
                        .Bank.EmbeddedFiles.Single().Data;
                    CollectionAssert.AreEqual(prefix, savedPrefix);
                    CollectionAssert.AreEqual(pending.Wem, copy.GetUExport(stream.UIndex).GetBinaryData<WwiseStream>().ReadRaw());
                }
                byte[] originalStream = stream.Data;
                byte[] originalBank = bank.Data;
                byte[] replacement = await TestWemAsync(game);
                Assert.IsTrue(state.ReplacePrefetch(id, replacement, int.MaxValue, folder.Name));
                Assert.AreSame(replacement, window.ResolvePlayableMedia(id, out _));
                Assert.IsTrue(window.EmbeddedMedia.Single().IsPrefetch);
                Assert.IsTrue(state.Undo());
                CollectionAssert.AreEqual(pending.Wem, window.ResolvePlayableMedia(id, out _));
                Assert.IsTrue(state.Redo());
                state.Revert();
                CollectionAssert.AreEqual(pending.Wem, window.ResolvePlayableMedia(id, out _));
                Assert.IsTrue(state.ReplacePrefetch(id, replacement, int.MaxValue, folder.Name));
                if (external)
                {
                    using (File.Open(afc, FileMode.Open, FileAccess.Read, FileShare.None))
                        Assert.ThrowsExactly<IOException>(() => state.ApplyToPackage());
                    CollectionAssert.AreEqual(originalStream, stream.Data);
                    CollectionAssert.AreEqual(pending.Wem, File.ReadAllBytes(afc));
                    Assert.IsTrue(state.HasPendingPackageChanges);
                }
                state.PerformEdit("Fail", _ => { }, new PendingPackageChange("Fail", _ => throw new IOException()));
                Assert.ThrowsExactly<IOException>(() => state.ApplyToPackage());
                CollectionAssert.AreEqual(originalBank, bank.Data);
                CollectionAssert.AreEqual(originalStream, stream.Data);
                if (external) CollectionAssert.AreEqual(pending.Wem, File.ReadAllBytes(afc));
                else Assert.IsFalse(File.Exists(afc));
                Assert.IsTrue(state.Undo());
                Assert.AreSame(replacement, window.ResolvePlayableMedia(id, out _));
                Assert.IsTrue(window.TryApplyBank());
                pkg.Save(path, compress: false);
                using var reopened = MEPackageHandler.OpenMEPackage(path, forceLoadFromDisk: true);
                var saved = reopened.GetUExport(bank.UIndex).GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>().Bank;
                var full = reopened.GetUExport(stream.UIndex).GetBinaryData<WwiseStream>();
                CollectionAssert.AreEqual(replacement, full.ReadRaw());
                CollectionAssert.AreEqual(replacement, saved.EmbeddedFiles.Single().Data);
                var sources = saved.HIRC.Items.SelectMany(i => WwiseBankOperations.GetMediaSources(i.Item)).ToList();
                Assert.HasCount(2, sources);
                Assert.IsTrue(sources.All(s => s.StreamType.Value == StreamType.StreamTypeInner.PrefetchStreaming &&
                    s.MediaInformation.SourceId == id && s.MediaInformation.Flags == 0 &&
                    s.MediaInformation.InMemoryMediaSize == replacement.Length));
                var clip = saved.HIRC.Items.Select(i => i.Item).OfType<MusicTrack>().Single().Playlist.Single();
                Assert.AreEqual(id, clip.SourceId);
                Assert.AreEqual(WwiseMedia.GetAudioInfo(replacement).GetLength().TotalMilliseconds, clip.SrcDuration, 0.01);
                var ev = WwisePackageSync.FindWwiseEventExports(reopened, WwiseHelper.GetId("Play_Pair")).Single();
                Assert.AreEqual(stream.UIndex, game == MEGame.LE3 ? ev.GetBinaryData<WwiseEvent>().Links.Single().WwiseStreams.Single()
                    : ev.GetProperty<ArrayProperty<StructProperty>>("References").Single().GetProp<StructProperty>("Relationships")
                        .GetProp<ArrayProperty<ObjectProperty>>("Streams").Single().Value);

                var stop = WwisePackageSync.FindWwiseEventExports(reopened, WwiseHelper.GetId("Stop_Pair")).Single();
                if (game == MEGame.LE3) Assert.IsEmpty(stop.GetBinaryData<WwiseEvent>().Links.Single().WwiseStreams);
                else Assert.IsEmpty(stop.GetProperty<ArrayProperty<StructProperty>>("References").Single()
                    .GetProp<StructProperty>("Relationships").GetProp<ArrayProperty<ObjectProperty>>("Streams"));

                byte[] altered = (byte[])replacement.Clone();
                altered[^1] ^= 1;
                state.PerformEdit("Stale prefix", b => b.EmbeddedFiles.Single().Data = altered);
                Assert.IsTrue(state.ApplyToPackage().Any(i => i.Severity == WwiseValidationSeverity.Error));
                Assert.IsTrue(state.IsDirty);
            }
            finally
            {
                dialog.Close();
                state.Unload();
                window.Close();
                folder.Delete(true);
            }
        }).Task.Unwrap();
    }

    [TestMethod]
    [DataRow(MEGame.LE3, "SFXPower_BioticCharge", "Wwise_Power_Tech_Overload", 615702073u)]
    [DataRow(MEGame.LE2, "BioP_BchLmL", "Wwise_Jacob_Loy_Cinedesign", 337593597u)]
    public async Task Prefetch_VanillaReplacementAndExternalGuard(MEGame game, string file, string name, uint id)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !Directory.Exists(Path.Combine(root.FullName, "Testing", "testdata"))) root = root.Parent;
        Assert.IsNotNull(root);
        var folder = Directory.CreateTempSubdirectory("LEX_Vanilla_");
        try
        {
            string path = Path.Combine(folder.FullName, file + ".pcc");
            File.Copy(Path.Combine(root.FullName, "Testing", "testdata", "packages", "PC", game.ToString(),
                "BioGame", "CookedPCConsole", file + ".pcc"), path);
            using var pkg = MEPackageHandler.OpenMEPackage(path, forceLoadFromDisk: true);
            var bank = pkg.Exports.Single(e => e.ClassName == "WwiseBank" && e.ObjectName == name);
            var state = new WwiseBankEditorState();
            state.Load(bank);
            var wem = await TestWemAsync(game);
            if (game == MEGame.LE2)
            {
                Assert.ThrowsExactly<InvalidOperationException>(() => state.ReplacePrefetch(id, wem, 1000, null));
                Assert.IsFalse(state.IsDirty);
                state.PerformEdit("Bank half only", b => WwiseBankOperations.SetPrefetch(b, id, wem, 1000));
                Assert.IsTrue(state.ApplyToPackage().Any(i => i.Severity == WwiseValidationSeverity.Error));
                state.Revert();
                Assert.IsFalse(state.ApplyToPackage().Any(i => i.Severity == WwiseValidationSeverity.Error));
                return;
            }

            Assert.IsTrue(state.ReplacePrefetch(id, wem, 1733, null));
            var errors = state.ApplyToPackage().Where(i => i.Severity == WwiseValidationSeverity.Error).ToList();
            Assert.IsEmpty(errors, string.Join("\n", errors));
            pkg.Save(path, compress: false);
            using var reopened = MEPackageHandler.OpenMEPackage(path, forceLoadFromDisk: true);
            state.Load(reopened.GetUExport(bank.UIndex));
            var full = WwisePackageSync.FindWwiseStreamExport(reopened, id).GetBinaryData<WwiseStream>();
            CollectionAssert.AreEqual(wem, full.ReadRaw());
            var prefix = state.Draft.EmbeddedFiles.Single(f => f.Id == id).Data;
            CollectionAssert.AreEqual(WwiseMedia.CreatePrefetch(wem, 1733), prefix);
            var sources = state.Draft.HIRC.Items.SelectMany(i => WwiseBankOperations.GetMediaSources(i.Item))
                .Where(s => s.MediaInformation.SourceId == id).ToList();
            Assert.HasCount(3, sources);
            Assert.IsTrue(sources.All(s => s.MediaInformation.InMemoryMediaSize == prefix.Length && s.MediaInformation.Flags == 0));
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [TestMethod]
    [DataRow(MEGame.LE2)]
    [DataRow(MEGame.LE3)]
    public async Task ImportAndAssign_UsesEachSourceLanguageInMixedBank(MEGame game)
    {
        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("LEX_AssignLanguage_");
            var file = Path.Combine(folder.FullName, "Mixed_LOC_INT.pcc");
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage(file, game);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            var dialog = new WwiseQuickImportDialog(folder.Name, [], createEventMode: false, initialStorage: WwiseImportStorageMode.PccStream);
            try
            {
                var bank = WwisePackageSync.CreateNewBankExport(pkg, "Mixed", dialogue: true);
                state.Load(bank);
                state.PerformEdit("Add sources", b =>
                {
                    var voice = WwiseBankFactory.CreateItem(HircType.Sound, 100);
                    var music = WwiseBankFactory.CreateMusicTrack(101, 501);
                    var effect = WwiseBankFactory.CreateItem(HircType.Sound, 102);
                    ((Sound)voice.Item).BankSourceData.MediaInformation.Flags = MediaInformation.MediaInformationFlags.IsLanguageSpecific;
                    ((MusicTrack)music.Item).Sources[0].MediaInformation.Flags = MediaInformation.MediaInformationFlags.IsLanguageSpecific;
                    b.HIRC.Items.AddRange([voice, music, effect]);
                });
                string wav = Path.Combine(folder.FullName, "Take.wav");
                using (var wave = SilentWave()) File.WriteAllBytes(wav, wave.ToArray());
                dialog.FilePathBox.Text = wav;
                await window.ExecuteAudioImportAsync(dialog, 100, -1);
                await window.ExecuteAudioImportAsync(dialog, 101, 0);
                await window.ExecuteAudioImportAsync(dialog, 102, -1);
                Assert.AreEqual(3, state.PendingStreams.Count());
                Assert.IsFalse(state.PendingStreams.Any(s => s.Dialogue));
                Assert.IsTrue(window.TryApplyBank());
                using var saved = pkg.SaveToStream(false);
                saved.Position = 0;
                using var reopened = MEPackageHandler.OpenMEPackageFromStream(saved, file);
                var output = reopened.GetUExport(bank.UIndex).GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>();
                foreach (var item in output.Bank.HIRC.Items)
                {
                    var media = WwiseBankOperations.GetMediaSources(item.Item).Single().MediaInformation;
                    var stream = WwisePackageSync.FindWwiseStreamExport(reopened, media.SourceId);
                    Assert.AreEqual(item.Item.Id != 102, stream.ObjectFlags.HasFlag(UnrealFlags.EObjectFlags.LocalizedResource));
                    Assert.AreEqual(bank.idxLink, stream.idxLink);
                }
            }
            finally
            {
                dialog.Close();
                state.Unload();
                window.Close();
                folder.Delete(true);
            }
        }).Task.Unwrap();
    }

    [TestMethod]
    public async Task Prefetch_ImportingOverOrDeletingAPendingPrefetchStillApplies()
    {
        await SharedStaDispatcher.Value.InvokeAsync(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("LEX_Reimport_");
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage(Path.Combine(folder.FullName, "Reimport.pcc"), MEGame.LE3);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            var dialog = new WwiseQuickImportDialog(folder.Name, [], createEventMode: false, initialStorage: WwiseImportStorageMode.PccStream);
            void Apply()
            {
                var errors = state.ApplyToPackage().Where(i => i.Severity == WwiseValidationSeverity.Error).ToList();
                Assert.IsEmpty(errors, string.Join("\n", errors));
                Assert.IsFalse(state.IsDirty);
            }
            try
            {
                var bank = WwisePackageSync.CreateNewBankExport(pkg, "Wwise_Reimport");
                state.Load(bank);
                state.PerformEdit("Add sound", b => b.HIRC.Items.Add(
                    WwiseBankFactory.CreateSound(100, 0, StreamType.StreamTypeInner.DataBnk, 0)));
                string wav = Path.Combine(folder.FullName, "Take.wav");
                using (var wave = SilentWave()) File.WriteAllBytes(wav, wave.ToArray());
                dialog.FilePathBox.Text = wav;
                dialog.PrefetchBox.IsChecked = true;
                dialog.PrefetchBytesBox.Text = "1";
                await window.ExecuteAudioImportAsync(dialog, 100, -1);
                await window.ExecuteAudioImportAsync(dialog, 100, -1);
                uint second = state.PendingStreams.Last().Id;
                Assert.AreNotEqual(second, state.PendingStreams.First().Id);
                Apply();
                Assert.IsTrue(WwiseBankOperations.IsPrefetch(state.Draft, second));
                var stream = WwisePackageSync.FindWwiseStreamExport(pkg, second);
                Assert.IsNotNull(stream);

                // Also when the edit replaced a stream the package already had.
                byte[] replacement = await TestWemAsync(MEGame.LE3);
                Assert.IsTrue(state.ReplacePrefetch(second, replacement, 1, null));
                state.PerformEdit("Delete", b => WwiseBankOperations.DeleteItems(b, [100u]));
                state.PerformEdit("Remove prefix", b => WwiseBankOperations.RemoveEmbeddedWem(b, second));
                Apply();
                CollectionAssert.AreEqual(replacement, stream.GetBinaryData<WwiseStream>().ReadRaw());
            }
            finally
            {
                dialog.Close();
                state.Unload();
                window.Close();
                folder.Delete(true);
            }
        }).Task.Unwrap();
    }

    [TestMethod]
    public async Task Prefetch_ReplacementIsRefusedBeforeEditingWhenItCouldNotBeApplied()
    {
        const uint id = 987;
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("PrefetchRefusal.pcc", MEGame.LE3);
        byte[] wem = await TestWemAsync(MEGame.LE3);
        ExportEntry AddBank(string name)
        {
            var export = WwisePackageSync.CreateNewBankExport(pkg, name);
            var binary = export.GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>();
            binary.Bank.HIRC.Items.Add(WwiseBankFactory.CreateSound(100, id, StreamType.StreamTypeInner.PrefetchStreaming, 0));
            WwiseBankOperations.SetPrefetch(binary.Bank, id, wem, 1);
            export.WriteBinary(binary);
            return export;
        }
        var state = new WwiseBankEditorState();
        var bank = AddBank("First");
        WwisePackageSync.CreateWwiseStreamExport(pkg, bank, "Test", id, wem);
        state.Load(bank);
        Assert.IsTrue(state.ReplacePrefetch(id, wem, int.MaxValue, null));
        QueueReId(state, "Renamed", hirc: false);
        uint renamed = state.Draft.EmbeddedFiles.Single().Id;
        Assert.AreNotEqual(id, renamed);
        Assert.ThrowsExactly<InvalidOperationException>(() => state.ReplacePrefetch(renamed, wem, 1, null));
        var errors = state.ApplyToPackage().Where(i => i.Severity == WwiseValidationSeverity.Error).ToList();
        Assert.IsEmpty(errors, string.Join("\n", errors));
        Assert.IsTrue(state.ReplacePrefetch(renamed, wem, 1, null));
        Assert.IsTrue(state.Undo());

        // Another bank that uses the recording would be left with the old beginning.
        var other = AddBank("Second");
        WwisePackageSync.CreateWwiseStreamExport(pkg, other, "Shared", id, wem);
        state.Load(other);
        Assert.IsTrue(state.ReplacePrefetch(id, wem, int.MaxValue, null));
        AddBank("Third");
        state.Load(other);
        var refusal = Assert.ThrowsExactly<InvalidOperationException>(() => state.ReplacePrefetch(id, wem, int.MaxValue, null));
        StringAssert.Contains(refusal.Message, "Third");
        Assert.IsFalse(state.IsDirty);
    }

    [TestMethod]
    public async Task Prefetch_DuplicateStreamsNeedOneMatch()
    {
        const uint id = 987;
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("PrefetchDuplicates.pcc", MEGame.LE3);
        byte[] wem = await TestWemAsync(MEGame.LE3);
        byte[] different = (byte[])wem.Clone();
        different[^1] ^= 1;
        var bank = WwisePackageSync.CreateNewBankExport(pkg, "Duplicates");
        var binary = bank.GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>();
        binary.Bank.HIRC.Items.Add(WwiseBankFactory.CreateSound(100, id, StreamType.StreamTypeInner.PrefetchStreaming, 0));
        WwiseBankOperations.SetPrefetch(binary.Bank, id, wem, int.MaxValue);
        bank.WriteBinary(binary);
        WwisePackageSync.CreateWwiseStreamExport(pkg, bank, "Copy", id, different);
        var state = new WwiseBankEditorState();
        state.Load(bank);
        bool Applies()
        {
            state.PerformEdit("Edit", b => WwiseBankOperations.SetNodeVolumeAndLoop(
                (Sound)b.HIRC.Items.Single().Item, volumeDb: state.IsDirty ? -2 : -1));
            return !state.ApplyToPackage().Any(i => i.Severity == WwiseValidationSeverity.Error);
        }
        Assert.IsFalse(Applies());
        WwisePackageSync.CreateWwiseStreamExport(pkg, bank, "Copy", id, wem);
        Assert.IsTrue(Applies());
    }

    [TestMethod]
    public async Task Prefetch_FailedReIdRestoresTheBankAndItsStream()
    {
        const uint id = 987;
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("FailedReId.pcc", MEGame.LE3);
        var bank = AddPrefetchBank(pkg, "Original", id, await TestWemAsync(MEGame.LE3), 1);
        var stream = WwisePackageSync.FindWwiseStreamExport(pkg, id);
        var state = new WwiseBankEditorState();
        state.Load(bank);
        QueueReId(state, "Renamed", hirc: true);
        uint renamed = state.Draft.EmbeddedFiles.Single().Id;
        bool fail = true;
        state.PerformEdit("Later change", _ => { }, new PendingPackageChange("Later change", _ =>
        {
            if (fail) throw new IOException("Simulated failure");
        }));
        byte[] bankBefore = bank.Data, streamBefore = stream.Data;

        Assert.ThrowsExactly<IOException>(() => state.ApplyToPackage());
        Assert.AreEqual("Original", bank.ObjectName.Instanced);
        CollectionAssert.AreEqual(bankBefore, bank.Data);
        CollectionAssert.AreEqual(streamBefore, stream.Data);

        fail = false;
        AssertApplies(state);
        Assert.AreEqual("Renamed", bank.ObjectName.Instanced);
        Assert.AreSame(stream, WwisePackageSync.FindWwiseStreamExport(pkg, renamed));
    }

    [TestMethod]
    public async Task Prefetch_StreamCanBeRelinkedAfterItsSoundIsDeleted()
    {
        const uint id = 987;
        byte[] wem = await TestWemAsync(MEGame.LE3);
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("Relink.pcc", MEGame.LE3);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                state.Load(AddPrefetchBank(pkg, "Relink", id, wem, 1));
                int prefix = state.Draft.EmbeddedFiles.Single().Data.Length;
                Assert.IsLessThan(wem.Length, prefix);
                // A second track keeps the stream on the graph.
                state.PerformEdit("Replace sound", b =>
                {
                    WwiseBankOperations.DeleteItems(b, [100u]);
                    b.HIRC.Items.Add(WwiseBankFactory.CreateSound(200, 0, StreamType.StreamTypeInner.DataBnk, 0));
                    b.HIRC.Items.Add(WwiseBankFactory.CreateMusicTrack(201, id));
                });
                window.ScopeFullBankBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                WwiseGraphNode Node(uint node) => window.GraphNodes.Single(n => n.Id == node);
                window.GraphConnectCommand.Execute((Node(200).FindPin(WwisePinKind.MediaOut), Node(id).FindPin(WwisePinKind.MediaIn)));
                state.PerformEdit("Delete track", b => WwiseBankOperations.DeleteItems(b, [201u]));

                var source = ((Sound)state.Draft.HIRC.Items.Single().Item).BankSourceData;
                Assert.AreEqual(StreamType.StreamTypeInner.PrefetchStreaming, source.StreamType.Value);
                Assert.AreEqual((uint)prefix, source.MediaInformation.InMemoryMediaSize);
                AssertApplies(state);
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task Prefetch_CompleteClipCanBeReusedAsEmbeddedAudio()
    {
        const uint id = 987;
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("Reuse.pcc", MEGame.LE3);
        byte[] wem = await TestWemAsync(MEGame.LE3);
        byte[] other = (byte[])wem.Clone();
        other[^1] ^= 1;
        var state = new WwiseBankEditorState();
        state.Load(AddPrefetchBank(pkg, "Reuse", id, wem, int.MaxValue));
        state.PerformEdit("Reuse as embedded", b =>
        {
            WwiseBankOperations.DeleteItems(b, [100u]);
            b.HIRC.Items.Add(WwiseBankFactory.CreateSound(200, id, StreamType.StreamTypeInner.DataBnk, (uint)wem.Length));
        });
        state.PerformEdit("Replace embedded", b => WwiseBankOperations.AddOrReplaceEmbeddedWem(b, id, other));
        AssertApplies(state);
        CollectionAssert.AreEqual(other, state.Draft.EmbeddedFiles.Single().Data);
    }

    private static ExportEntry AddPrefetchBank(IMEPackage pkg, string name, uint id, byte[] wem, int targetBytes)
    {
        var export = WwisePackageSync.CreateNewBankExport(pkg, name);
        var binary = export.GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>();
        binary.Bank.HIRC.Items.Add(WwiseBankFactory.CreateSound(100, id, StreamType.StreamTypeInner.PrefetchStreaming, 0));
        WwiseBankOperations.SetPrefetch(binary.Bank, id, wem, targetBytes);
        export.WriteBinary(binary);
        WwisePackageSync.CreateWwiseStreamExport(pkg, export, "Test", id, wem);
        return export;
    }

    private static void AssertApplies(WwiseBankEditorState state)
    {
        var errors = state.ApplyToPackage().Where(i => i.Severity == WwiseValidationSeverity.Error).ToList();
        Assert.IsEmpty(errors, string.Join("\n", errors));
        Assert.IsFalse(state.IsDirty);
    }

    private static async Task<byte[]> TestWemAsync(MEGame game)
    {
        string wav = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.wav");
        try
        {
            using (var wave = SilentWave()) File.WriteAllBytes(wav, wave.ToArray());
            return await WwiseConversion.EncodeAsync(game, wav, 24000);
        }
        finally
        {
            File.Delete(wav);
        }
    }

    private static void QueueReId(WwiseBankEditorState state, string bankName, bool hirc)
    {
        var change = new PendingPackageChange("Re-ID");
        state.PerformEdit("Re-ID", b =>
        {
            var result = WwiseBankOperations.ReIdBank(b, new WwiseBankReIdOptions { NewBankName = bankName, ReIdHircObjects = hirc });
            change.ReId = new PendingBankReId(bankName, result,
                new System.Collections.Generic.Dictionary<uint, string>(), new System.Collections.Generic.Dictionary<uint, string>());
        }, change);
    }

    [TestMethod]
    [DataRow(new[] { false })]
    [DataRow(new[] { true })]
    [DataRow(new[] { true, false })]
    [DataRow(new[] { false, true })]
    [DataRow(new[] { true, true })]
    public async Task ImportThenReIds_AppliedTogether_KeepEventsLinkedToTheirStreams(bool[] reIdHirc)
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("ImportReId.pcc", MEGame.LE3);
        var state = new WwiseBankEditorState();
        var bank = WwisePackageSync.CreateNewBankExport(pkg, "Bank");
        state.Load(bank);
        byte[] wem = await TestWemAsync(MEGame.LE3);

        // One event and stream are already in the package; the others are still pending when the bank is re-ID'd.
        void Import(string name, uint sourceId) => state.PerformEdit(name, b => WwiseBankOperations.CreateSoundEventChain(
            b, name, sourceId, StreamType.StreamTypeInner.Streaming, 0), new PendingPackageChange(name)
            {
                Streams = [new(sourceId, $"{name}_Audio", wem)],
                Events = [new(WwiseHelper.GetId(name), name)]
            });
        Import("Play_Applied", 1001);
        state.ApplyToPackage();
        Import("Play_Pending", 1002);
        for (int i = 0; i < reIdHirc.Length; i++)
            QueueReId(state, $"Bank{i}", reIdHirc[i]);
        Import("Play_Late", 1003);
        state.ApplyToPackage();

        var streams = WwiseExportIndex.StreamExports(pkg);
        Assert.AreEqual(3, streams.Count);
        foreach (string name in new[] { "Play_Applied", "Play_Pending", "Play_Late" })
        {
            var ev = pkg.Exports.Single(e => e.ClassName == "WwiseEvent" && e.ObjectName.Name == name);
            var stream = pkg.Exports.Single(e => e.ClassName == "WwiseStream" && e.ObjectName.Name == $"{name}_Audio");
            CollectionAssert.AreEqual(new[] { stream.UIndex }, ev.GetBinaryData<WwiseEvent>().Links.Single().WwiseStreams, name);
            Assert.IsGreaterThan(0f, ev.GetProperty<FloatProperty>("DurationSeconds").Value);
            uint eventId = unchecked((uint)ev.GetProperty<IntProperty>("Id").Value);
            CollectionAssert.AreEqual(new[] { unchecked((uint)stream.GetProperty<IntProperty>("Id").Value) },
                WwisePackageSync.CollectReachableStreamIds(state.Draft, eventId).ToArray(), name);
        }
    }

    [TestMethod]
    public async Task StreamImportedAfterRename_LE2_NamesTheRenamedBank()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("RenameLE2.pcc", MEGame.LE2);
        var state = new WwiseBankEditorState();
        state.Load(WwisePackageSync.CreateNewBankExport(pkg, "OldBank"));
        QueueReId(state, "NewBank", hirc: true);
        byte[] wem = await TestWemAsync(MEGame.LE2);
        state.PerformEdit("Import", b => WwiseBankOperations.CreateSoundEventChain(b, "Play_Test", 987,
            StreamType.StreamTypeInner.Streaming, 0), new PendingPackageChange("Import") { Streams = [new(987, "Test", wem)] });
        state.ApplyToPackage();

        var stream = pkg.Exports.Single(e => e.ClassName == "WwiseStream");
        Assert.AreEqual("NewBank", stream.GetProperty<NameProperty>("BankName").Value.Instanced);
    }

    [TestMethod]
    public async Task PendingStream_PreviewsTheNameItsExportGets()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("StreamName.pcc", MEGame.LE3);
        var bank = WwisePackageSync.CreateNewBankExport(pkg, "TestBank");
        var pending = new PendingWwiseStream(987, "My Song v1.2", await TestWemAsync(MEGame.LE3));
        Assert.AreEqual("My_Song_v1_2", pending.Name);
        Assert.AreEqual(pending.Name, pending.CreateExport(bank).ObjectName.Name);
    }

    [TestMethod]
    public void PendingEventsRenamedToTheSameName_StayDistinctInTheGraph()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("SameName.pcc", MEGame.LE3);
        var state = new WwiseBankEditorState();
        var bank = WwisePackageSync.CreateNewBankExport(pkg, "TestBank");
        state.Load(bank);
        uint first = WwiseHelper.GetId("Play_AB"), second = WwiseHelper.GetId("Play_ABB"), shared = WwiseHelper.GetId("Play_A");
        foreach (string name in new[] { "Play_AB", "Play_ABB" })
            state.PerformEdit(name, b => WwiseBankOperations.CreateSoundEventChain(b, name, 987, StreamType.StreamTypeInner.Streaming, 0),
                new PendingPackageChange(name) { Events = [new(WwiseHelper.GetId(name), name)] });
        var change = new PendingPackageChange("Rename");
        state.PerformEdit("Rename", b => change.ReId = new PendingBankReId("TestBank",
            WwiseBankOperations.ReIdBank(b, new WwiseBankReIdOptions
            {
                EventIdOverrides = new System.Collections.Generic.Dictionary<uint, uint> { [first] = shared, [second] = shared }
            }),
            new System.Collections.Generic.Dictionary<uint, string> { [first] = "Play_A", [second] = "Play_A" },
            new System.Collections.Generic.Dictionary<uint, string>()), change);

        var exports = WwiseExportIndex.Build(pkg).WithChanges(bank, state.PendingChanges);
        Assert.AreEqual(2, exports.Events[shared].Select(e => e.NodeKey).Distinct().Count());
        var (nodes, _) = WwiseGraphAndTreeBuilder.BuildGraph(state.Draft, pkg, new WwiseNameResolver(),
            WwiseBusRouting.FromBank(state.Draft), true, null, [], exports);
        Assert.AreEqual(2, nodes.Count(n => n.ExportReference?.IsEvent == true));
    }

    [TestMethod]
    public void WwiseEditorWindow_PicksUpExportsChangedInAnotherTool()
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("OtherTool.pcc", MEGame.LE3);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                var bank = WwisePackageSync.CreateNewBankExport(pkg, "TestBank");
                state.Load(bank);
                state.PerformEdit("Add audio", b => WwiseBankOperations.CreateSoundEventChain(b, "Play_Test", 987,
                    StreamType.StreamTypeInner.Streaming, 0));
                uint id = WwiseHelper.GetId("Play_Test");
                window.SelectHircById(id);

                var ev = WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, bank, "Play_Test", id);
                window.HandleUpdate([new PackageUpdate(PackageChange.ExportAdd, ev.UIndex)]);
                Assert.IsTrue(window.GraphNodes.Any(n => n.Export == ev));
                Assert.IsTrue(FindDescendants<System.Windows.Controls.TextBlock>(window.InspectorHost)
                    .Any(t => t.Text.Contains($"#{ev.UIndex}")));
                Assert.IsTrue(state.IsDirty, "Edits in progress are kept.");

                EntryPruner.TrashEntries(pkg, [ev]);
                window.HandleUpdate([new PackageUpdate(PackageChange.ExportHeader, ev.UIndex)]);
                Assert.IsFalse(window.GraphNodes.Any(n => n.IsExportNode));
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void WwiseEditorWindow_CopySelection_PastesIntoAnotherWindowAfterSourceCloses()
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestWwiseWindows.pcc", MEGame.LE3);
            var source = new WwiseBankEditorState();
            var from = new WwiseEditorWindow(source);
            try
            {
                source.Load(WwisePackageSync.CreateNewBankExport(pkg, "Wwise_From"));
                source.PerformEdit("Add chain", bank =>
                    WwiseBankOperations.CreateSoundEventChain(bank, "Play_Test", 123, StreamType.StreamTypeInner.Streaming, 0));
                var ev = from.GraphNodes.Single(n => n.HircType == HircType.Event);
                var action = from.GraphNodes.Single(n => n.HircType == HircType.Action);
                ev.Location = new System.Windows.Point(40, 10);
                action.Location = new System.Windows.Point(340, 60);
                from.SelectedGraphNodes.Clear();
                from.SelectedGraphNodes.Add(ev);
                from.SelectedGraphNodes.Add(action);
                Assert.IsTrue(from.CopyNodesCommand.CanExecute(null));
                from.CopyNodesCommand.Execute(null);
            }
            finally
            {
                source.Unload();
                from.Close();
            }

            var destination = new WwiseBankEditorState();
            var to = new WwiseEditorWindow(destination);
            try
            {
                destination.Load(WwisePackageSync.CreateNewBankExport(pkg, "Wwise_To"));
                destination.PerformEdit("Add mixer", bank => bank.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(100)));
                Assert.IsTrue(to.PasteNodesCommand.CanExecute(null));
                to.PasteNodesCommand.Execute(new System.Windows.Point(200, 400));
                Assert.AreEqual(2, to.SelectedGraphNodes.Count);
                var ev = to.SelectedGraphNodes.Single(n => n.HircType == HircType.Event);
                var action = to.SelectedGraphNodes.Single(n => n.HircType == HircType.Action);
                Assert.AreEqual(new System.Windows.Point(200, 400), ev.Location);
                Assert.AreEqual(new System.Windows.Point(500, 450), action.Location);
                Assert.AreEqual(action.Id, ((Event)ev.HircContainer.Item).ActionIds.Single());
                Assert.AreEqual(0u, ((Action)action.HircContainer.Item).TargetId);
                Assert.AreEqual(3, to.GraphNodes.Count);
                to.UndoCommand.Execute(null);
                Assert.AreEqual(1, to.GraphNodes.Count);
                to.PasteNodesCommand.Execute(new System.Windows.Point(300, 500));
                Assert.AreEqual(2, to.SelectedGraphNodes.Count);
                Assert.AreEqual(3, to.GraphNodes.Count);
            }
            finally
            {
                destination.Unload();
                to.Close();
            }
        });
    }

    [TestMethod]
    public void SelectedFlow_ExpandsInspectorLinksFromNewNodesWithoutMovingTheOriginalFlow()
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("NewEvent.pcc", MEGame.LE3);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                state.Load(WwisePackageSync.CreateNewBankExport(pkg, "FlowBank"));
                state.PerformEdit("Create separate flows", b =>
                {
                    b.HIRC.Items.Add(WwiseBankFactory.CreateEvent(100));
                    WwiseBankOperations.CreateSoundEventChain(b, "Play_Other", 501, StreamType.StreamTypeInner.Streaming, 0);
                });
                window.FocusInFlowGraph(100);
                var original = window.GraphNodes.Single();
                original.Location = new System.Windows.Point(40, 50);
                var position = new System.Windows.Point(400, 300);
                window.BuildGraphContextMenu(position).Items.OfType<MenuItem>()
                    .Single(item => item.Tag is HircType.Event)
                    .RaiseEvent(new System.Windows.RoutedEventArgs(MenuItem.ClickEvent));
                var added = window.SelectedGraphNodes.Single();
                uint actionId = state.Draft.HIRC.Items.Single(c => c.Item is Action).Item.Id;
                Assert.IsTrue(window.CommitEdit("Link existing action", b =>
                    WwiseBankOperations.LinkEventToAction(b, added.Id, actionId)));

                Assert.HasCount(4, window.GraphNodes);
                Assert.IsTrue(window.GraphConnections.Any(c => c.From.Owner == added && c.To.Owner.Id == actionId));
                Assert.IsTrue(window.GraphConnections.Any(c => c.From.Owner.Id == actionId && c.To.Owner.HircType == HircType.Sound));
                Assert.Contains(original, window.GraphNodes);
                Assert.AreEqual(new System.Windows.Point(40, 50), original.Location);
                Assert.AreEqual(position, added.Location);
                Assert.IsTrue(state.Undo());
                Assert.HasCount(2, window.GraphNodes);
                Assert.IsTrue(state.Redo());
                Assert.HasCount(4, window.GraphNodes);
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void SelectedFlow_StreamFocusSupportsParentAndBackAcrossSharedOwners()
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("StreamNavigation.pcc", MEGame.LE3);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                state.Load(WwisePackageSync.CreateNewBankExport(pkg, "StreamBank"));
                state.PerformEdit("Add shared stream", b =>
                {
                    b.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(100));
                    WwiseBankOperations.CreateSoundEventChain(b, "Play_A", 501, StreamType.StreamTypeInner.Streaming, 0, parentId: 100);
                    WwiseBankOperations.CreateSoundEventChain(b, "Play_B", 501, StreamType.StreamTypeInner.Streaming, 0, parentId: 100);
                }, new PendingPackageChange("Stream") { Streams = [new(501, "SharedStream", [1, 2, 3])] });

                window.FocusInFlowGraph(WwiseHelper.GetId("Play_A"));
                var stream = window.GraphNodes.Single(n => n.IsExportNode);
                window.FocusScopeNodeCommand.Execute(stream);
                Assert.IsTrue(window.CanScopeParent);
                var buttons = FindDescendants<System.Windows.Controls.Button>(window.FlowGraphTabItem).ToList();
                Click(buttons.Single(b => b.ToolTip as string == "Focus parent container"));
                Assert.AreEqual(100u, window.SelectedGraphNodes.Single().Id);

                var back = buttons.Single(b => b.ToolTip as string == "Back to previous focused object");
                Click(back);
                Assert.AreEqual(stream.NodeKey, window.SelectedGraphNodes.Single().NodeKey);
                Assert.IsTrue(window.CanScopeParent);
                Assert.AreEqual(2, window.GraphNodes.Count(n => n.HircType == HircType.Sound));
                Click(back);
                Assert.AreEqual(WwiseHelper.GetId("Play_A"), window.SelectedGraphNodes.Single().Id);
                Assert.AreEqual(1, window.GraphNodes.Count(n => n.HircType == HircType.Sound));

                window.FocusScopeNodeCommand.Execute(window.GraphNodes.Single(n => n.IsExportNode));
                Assert.IsTrue(window.CommitEdit("Reassign stream", b =>
                {
                    foreach (var sound in b.HIRC.Items.Select(c => c.Item).OfType<Sound>())
                        sound.BankSourceData.MediaInformation.SourceId = 502;
                }));
                Assert.AreEqual(HircType.Sound, window.SelectedGraphNodes.Single().HircType);
                Assert.IsTrue(window.CanScopeParent);
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void CuttingLinks_RemovesThemAllInOneUndoableEdit()
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("CutLinks.pcc", MEGame.LE3);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                state.Load(WwisePackageSync.CreateNewBankExport(pkg, "CutBank"));
                state.PerformEdit("Add sounds", b =>
                {
                    var mixer = WwiseBankFactory.CreateActorMixer(100);
                    b.HIRC.Items.Add(mixer);
                    foreach (uint id in new uint[] { 201, 202, 203 })
                    {
                        b.HIRC.Items.Add(WwiseBankFactory.CreateSound(id, 0, StreamType.StreamTypeInner.DataBnk, 0, parentId: 100));
                        WwiseBankOperations.AddChildToContainer(mixer.Item, id);
                    }
                    WwiseBankOperations.CreateEventForTarget(b, 100, ActionTypeValue.Play, "Play_Mixer");
                });
                window.FocusInFlowGraph(100);
                int total = window.GraphConnections.Count;
                var children = window.GraphConnections.Where(c => c.Kind == WwiseConnectionKind.HierarchyParent).ToList();
                var target = window.GraphConnections.Single(c => c.Kind == WwiseConnectionKind.ActionToTarget);
                Assert.HasCount(3, children);

                // Nodify's order: started, one removal per crossed link, completed.
                int edits = 0;
                state.StateChanged += (_, _) => edits++;
                window.GraphCuttingStartedCommand.Execute(null);
                foreach (var conn in children.Take(2).Append(target))
                    window.GraphRemoveConnectionCommand.Execute(conn);
                Assert.AreEqual(0, edits);
                Assert.HasCount(total, window.GraphConnections);
                window.GraphCuttingCompletedCommand.Execute(null);

                Assert.AreEqual(1, edits);
                Assert.AreEqual("Cut 3 links", state.UndoDescriptions.First());
                var mixerItem = (ActorMixer)state.Draft.HIRC.Items.Single(c => c.Item.Id == 100).Item;
                CollectionAssert.AreEqual(new uint[] { children[2].To.Owner.Id }, mixerItem.Children.ChildrenValues);
                Assert.AreEqual(0u, state.Draft.HIRC.Items.Select(c => c.Item).OfType<Action>().Single().TargetId);
                Assert.IsTrue(state.Undo());
                Assert.HasCount(total, window.GraphConnections);

                // A cut that crosses nothing leaves single removals working.
                window.GraphCuttingStartedCommand.Execute(null);
                window.GraphCuttingCompletedCommand.Execute(null);
                Assert.AreEqual(2, edits);
                window.GraphRemoveConnectionCommand.Execute(
                    window.GraphConnections.First(c => c.Kind == WwiseConnectionKind.HierarchyParent));
                Assert.AreEqual(3, edits);
                Assert.HasCount(2, ((ActorMixer)state.Draft.HIRC.Items.Single(c => c.Item.Id == 100).Item).Children.ChildrenValues);
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void FullBank_TreeSelectionRevealsOffscreenNodesWithoutMovingVisibleOnes()
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TreeNavigation.pcc", MEGame.LE3);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                state.Load(WwisePackageSync.CreateNewBankExport(pkg, "NavigationBank"));
                state.PerformEdit("Add mixers", b => b.HIRC.Items.AddRange([
                    WwiseBankFactory.CreateActorMixer(100), WwiseBankFactory.CreateActorMixer(200)]));
                window.ScopeFullBankBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.RadioButton.ClickEvent));
                var canvas = window.GraphCanvas;
                canvas.Measure(new System.Windows.Size(800, 600));
                canvas.Arrange(new System.Windows.Rect(0, 0, 800, 600));
                canvas.ViewportZoom = 0.5;
                canvas.ViewportLocation = new System.Windows.Point(300, 400);
                var visible = window.GraphNodes.Single(n => n.Id == 100);
                var distant = window.GraphNodes.Single(n => n.Id == 200);
                visible.Location = new System.Windows.Point(1300, 500);
                distant.Location = new System.Windows.Point(-4000, 3000);

                void SelectRow(WwiseGraphNode node) => window.HierarchyTreeView.RaiseEvent(
                    new System.Windows.RoutedPropertyChangedEventArgs<object>(null,
                        new WwiseTreeItem { HircId = node.Id, HircType = node.HircType },
                        System.Windows.Controls.TreeView.SelectedItemChangedEvent));

                var before = canvas.ViewportLocation;
                SelectRow(visible);
                Assert.AreEqual(before, canvas.ViewportLocation);
                SelectRow(distant);
                Assert.AreSame(distant, window.SelectedGraphNodes.Single());
                Assert.IsTrue(new System.Windows.Rect(canvas.ViewportLocation, canvas.ViewportSize).Contains(distant.Location));
                Assert.AreEqual(0.5, canvas.ViewportZoom);
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void ContextMenus_OfferOnlyWhatTheClickedObjectSupports()
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("ContextMenus.pcc", MEGame.LE3);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            var clipboard = typeof(WwiseEditorWindow).GetField("clipboard", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var copied = clipboard.GetValue(null);
            try
            {
                clipboard.SetValue(null, null);
                state.Load(WwisePackageSync.CreateNewBankExport(pkg, "ContextBank"));
                Assert.IsFalse(window.HasGraphNodes);
                state.PerformEdit("Add objects", b =>
                {
                    b.HIRC.Items.AddRange([
                        WwiseBankFactory.CreateActorMixer(100), WwiseBankFactory.CreateActorMixer(101),
                        WwiseBankFactory.CreateSound(200, 300, StreamType.StreamTypeInner.DataBnk, 0),
                        WwiseBankFactory.CreateSound(201, 301, StreamType.StreamTypeInner.DataBnk, 0), // missing media
                        WwiseBankFactory.CreateEvent(400),
                        WwiseBankFactory.CreateAction(500, ActionTypeValue.PlayEvent, 200), // PlayEvent targets Event ns, not AudioNode 200
                        WwiseBankFactory.CreateAction(501, ActionTypeValue.PlayEvent, 400)]);
                    WwiseBankOperations.SetDirectParent(b, 200, 100);
                    b.EmbeddedFiles.Add(new ME3Tweaks.Wwiser.EmbeddedFile { Id = 300, Data = SilentWave(1).ToArray() });
                });
                Assert.IsTrue(window.HasGraphNodes);
                window.ScopeFullBankBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.RadioButton.ClickEvent));

                static string Items(System.Windows.Controls.ContextMenu menu) =>
                    string.Join("|", menu.Items.Cast<object>().Select(i => i is MenuItem m ? (string)m.Header : "-"));
                string Node(uint id) => Items(window.BuildNodeContextMenu(window.GraphNodes.Single(n => n.Id == id)));
                string Row(uint id, HircType type) =>
                    Items(window.BuildTreeContextMenu(new WwiseTreeItem { HircId = id, HircType = type }));

                const string focus = "Focus Flow Graph Here", audio = "|Play Audio|Export Audio with Effects…",
                    events = "|Create Play Event…|Create Stop Event…";
                Assert.AreEqual(focus + audio + events + "|-|Copy|Clone|-|Delete", Node(200));
                Assert.AreEqual(focus + events + "|-|Copy|Clone|-|Delete", Node(201));
                Assert.AreEqual(focus + events + "|-|Copy|Clone|Clone Subtree|-|Delete", Node(100));
                Assert.AreEqual(focus + events + "|-|Copy|Clone|-|Delete", Node(101));
                Assert.AreEqual(focus + "|-|Copy|Clone|-|Delete", Node(400));
                Assert.AreEqual(focus + "|-|Copy|Clone|-|Delete", Node(500));
                Assert.AreEqual(focus + "|-|Copy|Clone|Clone Subtree|-|Delete", Node(501));

                // Tree row context menus act on the clicked row even when selection is empty or on another object.
                window.SelectedGraphNodes.Clear();
                Assert.AreEqual("Focus in Graph" + audio + "|-|Copy|-|Clone|Delete", Row(200, HircType.Sound));
                Assert.AreEqual("Focus in Graph|-|Copy|-|Clone|Delete", Row(201, HircType.Sound));
                Assert.AreEqual("Focus in Graph|-|Copy|-|Clone|Clone Subtree|Delete", Row(100, HircType.ActorMixer));
                Assert.AreEqual("", Items(window.BuildTreeContextMenu(new WwiseTreeItem { Header = "Group" })));

                var position = new System.Windows.Point();
                Assert.DoesNotContain("Paste", Items(window.BuildGraphContextMenu(position)));
                Assert.DoesNotContain("Show WwiseStream", Items(window.BuildGraphContextMenu(position)));
                var treeMenu = window.BuildTreeContextMenu(new WwiseTreeItem { HircId = 200, HircType = HircType.Sound });
                treeMenu.Items.OfType<MenuItem>().Single(m => (string)m.Header == "Copy")
                    .RaiseEvent(new System.Windows.RoutedEventArgs(MenuItem.ClickEvent));
                Assert.StartsWith("Paste|-|", Items(window.BuildGraphContextMenu(position)));
                Assert.AreEqual("Paste", Items(window.BuildTreeContextMenu(null)));
                Assert.AreEqual("Disconnect", Items(window.BuildConnectionContextMenu(window.GraphConnections.First())));
            }
            finally
            {
                clipboard.SetValue(null, copied);
                state.Unload();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void HircMenus_OfferAllSupportedTypesAndKeepNewEffectsInTheCurrentFlow()
    {
        RunOnSharedStaThread(() =>
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("HircMenus.pcc", MEGame.LE3);
            var state = new WwiseBankEditorState();
            var window = new WwiseEditorWindow(state);
            try
            {
                state.Load(WwisePackageSync.CreateNewBankExport(pkg, "MenuBank"));
                state.PerformEdit("Add mixer", b => b.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(100)));
                var mixer = window.GraphNodes.Single();
                var position = new System.Windows.Point(400, 300);
                Assert.IsTrue(window.GraphCanvas.HasCustomContextMenu);
                var contextMenu = window.BuildGraphContextMenu(position);
                var factory = new HircItemSubtypeFactory();
                var supported = Enum.GetValues<HircType>().Where(type => factory.TryGetType(type, out _)).ToArray();
                var edit = window.AddHircMenu.Items.OfType<MenuItem>().ToArray();
                var toolbar = window.AddHircButton.ContextMenu.Items.OfType<MenuItem>().ToArray();
                CollectionAssert.AreEqual(edit.Select(item => item.Tag).ToArray(), toolbar.Select(item => item.Tag).ToArray());
                Assert.AreNotSame(edit[0], toolbar[0]);
                var graph = contextMenu.Items.OfType<MenuItem>().Where(item => item.Tag is HircType).ToArray();
                CollectionAssert.AreEquivalent(supported, edit.Select(item => (HircType)item.Tag).ToArray());
                CollectionAssert.AreEquivalent(supported, graph.Select(item => (HircType)item.Tag).ToArray());

                graph.Single(item => (HircType)item.Tag == HircType.FxCustom)
                    .RaiseEvent(new System.Windows.RoutedEventArgs(MenuItem.ClickEvent));
                Assert.AreEqual(position, window.GraphNodes.Single(n => n.HircType == HircType.FxCustom).Location);
                toolbar.Single(item => (HircType)item.Tag == HircType.FxShareSet)
                    .RaiseEvent(new System.Windows.RoutedEventArgs(MenuItem.ClickEvent));
                Assert.AreEqual(HircType.FxShareSet, window.SelectedGraphNodes.Single().HircType);
                Assert.HasCount(3, window.GraphNodes);
                Assert.Contains(mixer, window.GraphNodes);
            }
            finally
            {
                state.Unload();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void WwiseEditorWindow_XamlResourcesAndTemplates_InstantiateCleanly()
    {
        RunOnSharedStaThread(() =>
        {
            var win = new WwiseEditorWindow();

            Assert.IsInstanceOfType(win.Resources["WwiseFlowPinThumb"], typeof(System.Windows.Controls.ControlTemplate));
            Assert.IsInstanceOfType(win.Resources["WwiseHierarchyPinThumb"], typeof(System.Windows.Controls.ControlTemplate));
            Assert.IsInstanceOfType(win.Resources["WwiseVariablePinThumb"], typeof(System.Windows.Controls.ControlTemplate));

            // All 4 pin styles must override Nodify's default #2D2D30 background to Transparent
            foreach (string styleKey in new[] { "WwiseNodeInputStyle", "WwiseNodeOutputStyle", "WwiseTopVariableInputStyle", "WwiseBottomVariableOutputStyle" })
            {
                var st = win.Resources[styleKey] as System.Windows.Style;
                Assert.IsNotNull(st, $"Missing style {styleKey}");
                var bgSetter = st.Setters.OfType<System.Windows.Setter>().FirstOrDefault(s => s.Property == System.Windows.Controls.Control.BackgroundProperty);
                Assert.IsNotNull(bgSetter, $"{styleKey} must explicitly set Background.");
                Assert.AreEqual(System.Windows.Media.Brushes.Transparent, bgSetter.Value, $"{styleKey} must have Transparent background.");
            }

            // Force-load both Standard and Variable node card templates + connection & pending-connection templates
            var stdTemplate = win.Resources["WwiseStandardNodeTemplate"] as System.Windows.DataTemplate;
            var varTemplate = win.Resources["WwiseVariableNodeTemplate"] as System.Windows.DataTemplate;
            var nodeTemplate = win.Resources[new System.Windows.DataTemplateKey(typeof(WwiseGraphNode))] as System.Windows.DataTemplate;
            Assert.IsNotNull(stdTemplate);
            Assert.IsNotNull(varTemplate);
            Assert.IsNotNull(nodeTemplate);
            Assert.IsNotNull(stdTemplate.LoadContent());
            Assert.IsNotNull(varTemplate.LoadContent());
            Assert.IsNotNull(nodeTemplate.LoadContent());

            var editor = win.FindName("GraphCanvas") as Nodify.NodifyEditor;
            Assert.IsNotNull(editor);
            Assert.IsNotNull(editor.PendingConnectionTemplate?.LoadContent());
            // Instantiate live Nodify.Connection instances for Flow and Variable edges to verify Fill == Stroke and vertical offsets
            var bank = WwiseBankFactory.CreateEmptyBank("LiveConnTest");
            var mixer = WwiseBankFactory.CreateActorMixer(100);
            var fx = WwiseBankFactory.CreateItem(HircType.FxShareSet, 600);
            ((FxShareSet)fx.Item).Plugin.PluginId = 0x006A0003;
            ((ActorMixer)mixer.Item).NodeBaseParameters.FxParams.FxChunks.Add(new ME3Tweaks.Wwiser.Model.ParameterNode.FxChunk { FxIndex = 0, Id = 600, IsShareSet = true });
            var (ev, _) = WwiseBankOperations.CreateEventForTarget(bank, 100, ActionTypeValue.Stop, "Stop_Mixer");
            bank.HIRC.Items.AddRange([mixer, fx]);
            var (_, conns) = WwiseGraphAndTreeBuilder.BuildGraph(bank, null, new WwiseNameResolver(), WwiseBusRouting.FromBank(bank), false, null, []);

            Nodify.Connection InstantiateConnection(WwiseGraphConnection model)
            {
                var cp = new System.Windows.Controls.ContentPresenter
                {
                    Content = model,
                    ContentTemplate = editor.ConnectionTemplate
                };
                cp.ApplyTemplate();
                cp.Measure(new System.Windows.Size(400, 400));
                cp.Arrange(new System.Windows.Rect(0, 0, 400, 400));
                var connEl = System.Windows.Media.VisualTreeHelper.GetChild(cp, 0) as Nodify.Connection;
                Assert.IsNotNull(connEl);
                return connEl;
            }

            var flowConnModel = conns.First(c => c.Category == WwiseLinkCategory.Flow);
            var flowConnEl = InstantiateConnection(flowConnModel);
            Assert.AreSame(flowConnModel.Stroke, flowConnEl.Stroke, $"Expected Stroke={flowConnModel.Stroke}, got {flowConnEl.Stroke}");
            Assert.AreSame(flowConnModel.Stroke, flowConnEl.Fill, $"Flow arrowhead Fill must match Stroke={flowConnModel.Stroke}, got {flowConnEl.Fill}");

            var varConnModel = conns.First(c => c.Category == WwiseLinkCategory.Variable);
            var varConnEl = InstantiateConnection(varConnModel);
            Assert.AreSame(varConnModel.Stroke, varConnEl.Fill, $"Variable end-cap Fill must match Stroke={varConnModel.Stroke}, got {varConnEl.Fill}");
            Assert.AreEqual(System.Windows.Controls.Orientation.Vertical, varConnEl.SourceOrientation);
            Assert.AreEqual(System.Windows.Controls.Orientation.Vertical, varConnEl.TargetOrientation);
            Assert.AreEqual(new System.Windows.Size(6, 0), varConnEl.SourceOffset);
            Assert.AreEqual(new System.Windows.Size(6, 0), varConnEl.TargetOffset);
            Assert.AreEqual(6.0, varConnEl.Spacing, 0.01);
        });
    }

    [TestMethod]
    public void GraphReviewRegressions_SharedVarChildDocking_MultiRowSatellites_AndDiamondVarOnly()
    {
        // 1. Shared FX (used by 2 ActorMixers) with its own private child State -> State must dock directly below Shared FX (not X=0 on same row!)
        var bank = WwiseBankFactory.CreateEmptyBank("SharedChildDockTest");
        var root = WwiseBankFactory.CreateActorMixer(100);
        var mA = WwiseBankFactory.CreateActorMixer(101);
        var mB = WwiseBankFactory.CreateActorMixer(102);
        var sharedFx = WwiseBankFactory.CreateItem(HircType.FxShareSet, 600);
        ((FxShareSet)sharedFx.Item).Plugin.PluginId = 0x006A0003;
        var privateState = WwiseBankFactory.CreateState(601);
        bank.HIRC.Items.AddRange([root, mA, mB, sharedFx, privateState]);
        WwiseBankOperations.SetDirectParent(bank, 101, 100);
        WwiseBankOperations.SetDirectParent(bank, 102, 100);

        ((ActorMixer)mA.Item).NodeBaseParameters.FxParams.FxChunks.Add(new ME3Tweaks.Wwiser.Model.ParameterNode.FxChunk { FxIndex = 0, Id = 600, IsShareSet = true });
        ((ActorMixer)mB.Item).NodeBaseParameters.FxParams.FxChunks.Add(new ME3Tweaks.Wwiser.Model.ParameterNode.FxChunk { FxIndex = 0, Id = 600, IsShareSet = true });
        ((FxShareSet)sharedFx.Item).StateChunk.GroupChunks.Add(new ME3Tweaks.Wwiser.Model.State.StateGroupChunk
        {
            Id = 1,
            StateGroup = new ME3Tweaks.Wwiser.Model.State.StateGroup
            {
                States = [new ME3Tweaks.Wwiser.Model.State.State { Id = 2, StateInstanceId = 601 }]
            }
        });

        // Also add 5 private variables onto mA (tests multi-row > MaxVarsPerRow=3 wrapping without overlap)
        var extraStates = new System.Collections.Generic.List<ME3Tweaks.Wwiser.Model.State.State>();
        for (uint sId = 701; sId <= 705; sId++)
        {
            bank.HIRC.Items.Add(WwiseBankFactory.CreateState(sId));
            extraStates.Add(new ME3Tweaks.Wwiser.Model.State.State { Id = sId, StateInstanceId = sId });
        }
        ((ActorMixer)mA.Item).NodeBaseParameters.StateChunk.GroupChunks.Add(new ME3Tweaks.Wwiser.Model.State.StateGroupChunk
        {
            Id = 99,
            StateGroup = new ME3Tweaks.Wwiser.Model.State.StateGroup { States = extraStates }
        });

        var (nodes, _) = WwiseGraphAndTreeBuilder.BuildGraph(bank, null, new WwiseNameResolver(), WwiseBusRouting.FromBank(bank), false, null, []);
        var byId = nodes.ToDictionary(n => n.Id);

        double sharedFxBottom = byId[600].Location.Y + WwiseGraphLayout.EstimateNodeSize(byId[600]).Height;
        Assert.IsTrue(byId[601].Location.Y > sharedFxBottom, "Private State under a Shared FX must dock vertically below Shared FX.");
        double fxCenterX = byId[600].Location.X + WwiseGraphLayout.EstimateNodeSize(byId[600]).Width * 0.5;
        double stCenterX = byId[601].Location.X + WwiseGraphLayout.EstimateNodeSize(byId[601]).Width * 0.5;
        Assert.AreEqual(fxCenterX, stCenterX, 2.0, "Private State must be centered directly underneath its Shared FX parent.");

        // Zero pairwise overlaps across all nodes including 5-item multi-row satellite cluster
        for (int i = 0; i < nodes.Count; i++)
        {
            var rA = new System.Windows.Rect(nodes[i].Location, WwiseGraphLayout.EstimateNodeSize(nodes[i]));
            for (int j = i + 1; j < nodes.Count; j++)
            {
                var rB = new System.Windows.Rect(nodes[j].Location, WwiseGraphLayout.EstimateNodeSize(nodes[j]));
                Assert.IsFalse(rA.IntersectsWith(rB), $"Overlap between {nodes[i].Title} ({rA}) and {nodes[j].Title} ({rB})");
            }
        }
    }

    [TestMethod]
    public void GraphReviewRegressions_TwoHopScope_AudioNodeAuxSendsStayOffGraph_DynamicPinsAndBusPlacement()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("ScopeParityTest");
        var snd = WwiseBankFactory.CreateSound(300, 500, StreamType.StreamTypeInner.Streaming, 0);
        var fx = WwiseBankFactory.CreateItem(HircType.FxShareSet, 600);
        ((FxShareSet)fx.Item).Plugin.PluginId = 0x006A0003;
        var fxState = WwiseBankFactory.CreateState(601);
        var auxBus = WwiseBankFactory.CreateItem(HircType.AuxiliaryBus, 800);
        var busWithZeroAtt = WwiseBankFactory.CreateBus(801, 0);
        ((Bus)busWithZeroAtt.Item).PropBundle.AddParameter(
            ME3Tweaks.Wwiser.Model.ParameterNode.PropId.AttenuationID,
            ME3Tweaks.Wwiser.Model.ParameterNode.InitialParamsV62.ParameterValue.FromRawUInt(0));
        bank.HIRC.Items.AddRange([snd, fx, fxState, auxBus, busWithZeroAtt]);

        // Sound -> FX -> State (2-hop variable chain). Sound and Bus 801 both send to AuxBus 800; only the Bus send belongs in the graph
        var nbp = ((Sound)snd.Item).NodeBaseParameters;
        nbp.FxParams.FxChunks.Add(new ME3Tweaks.Wwiser.Model.ParameterNode.FxChunk { FxIndex = 0, Id = 600, IsShareSet = true });
        nbp.AuxParams.HasAux = true;
        nbp.AuxParams.AuxId = [800, 0, 0, 0];
        var busAux = ((Bus)busWithZeroAtt.Item).AuxParams;
        busAux.HasAux = true;
        busAux.AuxId = [800, 0, 0, 0];
        ((FxShareSet)fx.Item).StateChunk.GroupChunks.Add(new ME3Tweaks.Wwiser.Model.State.StateGroupChunk
        {
            Id = 5,
            StateGroup = new ME3Tweaks.Wwiser.Model.State.StateGroup
            {
                States = [new ME3Tweaks.Wwiser.Model.State.State { Id = 6, StateInstanceId = 601 }]
            }
        });

        var index = WwiseBankGraphIndex.Build(bank);
        var names = new WwiseNameResolver();
        var routing = WwiseBusRouting.FromBank(bank);

        // 1. 2-hop Variable scoping must include fxState (601) when focusing Sound (300), but never its Aux Bus send
        var sndScope = WwiseGraphAndTreeBuilder.CollectScopedHircKeys(index, names,
            new WwiseHircKey(300, WwiseHircNamespace.AudioNode), null);
        Assert.IsTrue(sndScope.HircIds.Contains(600u), "1st-hop Effect FX must be in scope.");
        Assert.IsTrue(sndScope.HircIds.Contains(601u), "2nd-hop FX State must be in scope.");
        Assert.IsFalse(sndScope.HircIds.Contains(800u), "An audio node's Aux Bus send must stay out of scope.");

        // 2. Audio nodes get no Aux pin or wire; Buses get both
        var (nodes, conns) = WwiseGraphAndTreeBuilder.BuildGraph(
            bank, null, names, routing, showPackageExports: false, savedLocations: null, issues: []);
        Assert.IsNull(nodes.Single(n => n.Id == 300).FindPin(WwisePinKind.AuxBusOut));
        Assert.IsNotNull(nodes.Single(n => n.Id == 801).FindPin(WwisePinKind.AuxBusOut));
        Assert.AreEqual(801u, conns.Single(c => c.Kind == WwiseConnectionKind.AuxBusRoute).From.Owner.Id);
        // A zero ID leaves the pin available to create the first link.
        Assert.IsFalse(nodes.Single(n => n.Id == 801).FindPin(WwisePinKind.AttenuationOut).IsConnected);

        // 3. Focusing the Bus brings its AuxBus into scope, and ReconcileGraph places the newly revealed AuxBus vertically BELOW it
        var busKey = new WwiseHircKey(801, WwiseHircNamespace.Bus);
        var busScope = WwiseGraphAndTreeBuilder.CollectScopedHircKeys(index, names, busKey, null);
        Assert.IsTrue(busScope.HircIds.Contains(800u));
        var liveNodes = new System.Collections.Generic.List<WwiseGraphNode>();
        var liveConns = new System.Collections.Generic.List<WwiseGraphConnection>();
        WwiseGraphAndTreeBuilder.ReconcileGraph(liveNodes, liveConns, bank, null, names, routing,
            showPackageExports: false, savedLocations: null, issues: [], allowedHircKeys: [busKey]);
        var busLive = liveNodes.Single(n => n.Id == 801);
        double busBottom = busLive.Location.Y + WwiseGraphLayout.EstimateNodeSize(busLive).Height;
        WwiseGraphAndTreeBuilder.ReconcileGraph(liveNodes, liveConns, bank, null, names, routing,
            showPackageExports: false, savedLocations: null, issues: [], allowedHircKeys: busScope.HircKeys);
        Assert.IsTrue(liveNodes.Single(n => n.Id == 800).Location.Y > busBottom, "Newly revealed AuxBus must be placed vertically below its Bus.");
        Assert.IsTrue(liveConns.Any(c => c.Kind == WwiseConnectionKind.AuxBusRoute && c.From.Owner.Id == 801 && c.To.Owner.Id == 800));
    }

    [TestMethod]
    public void GraphReviewRegressions_ConnectAndDisconnectHelpers_EnforceSlotsShareSetAndBusInvariants()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("WiringInvariantsTest");
        var snd = WwiseBankFactory.CreateSound(300, 500, StreamType.StreamTypeInner.Streaming, 0);
        var masterBus = WwiseBankFactory.CreateBus(400, 0);
        ((Bus)masterBus.Item).IdDeviceShareset = 900;
        var childBus = WwiseBankFactory.CreateBus(401, 400);
        var fxShare = WwiseBankFactory.CreateItem(HircType.FxShareSet, 600);
        var fxCustomSameId = WwiseBankFactory.CreateItem(HircType.FxCustom, 600);
        var att = WwiseBankFactory.CreateAttenuation(601);
        bank.HIRC.Items.AddRange([snd, masterBus, childBus, fxShare, fxCustomSameId, att]);

        var sndKey = new WwiseHircKey(300, WwiseHircNamespace.AudioNode);
        var busKey = new WwiseHircKey(400, WwiseHircNamespace.Bus);

        // 1. Bus cycle detection rejects parenting Master (400) under its child (401)
        Assert.IsTrue(WwiseEditorWindow.WouldCreateBusCycle(bank, 400, 401));
        Assert.IsFalse(WwiseEditorWindow.WouldCreateBusCycle(bank, 401, 400));

        // 2. EffectFx attach respects 4-slot limit and preserves IsShareSet distinction on remove
        WwiseEditorWindow.ApplyEffectFxConnection(bank, sndKey, 600, isShareSet: true);
        WwiseEditorWindow.ApplyEffectFxConnection(bank, sndKey, 600, isShareSet: false);
        WwiseEditorWindow.ApplyEffectFxConnection(bank, sndKey, 602, isShareSet: true);
        WwiseEditorWindow.ApplyEffectFxConnection(bank, sndKey, 603, isShareSet: true);
        WwiseEditorWindow.ApplyEffectFxConnection(bank, sndKey, 604, isShareSet: true); // 5th slot must be ignored
        Assert.AreEqual(4, ((Sound)snd.Item).NodeBaseParameters.FxParams.FxChunks.Count);

        var (nodes, conns) = WwiseGraphAndTreeBuilder.BuildGraph(bank, null, new WwiseNameResolver(), WwiseBusRouting.FromBank(bank), false, null, []);
        var shareConn = conns.Single(c => c.Kind == WwiseConnectionKind.EffectFx && c.To.Owner.HircType == HircType.FxShareSet);
        WwiseEditorWindow.RemoveConnectionFromBank(bank, shareConn);
        var remaining = ((Sound)snd.Item).NodeBaseParameters.FxParams.FxChunks;
        Assert.IsFalse(remaining.Any(f => f.Id == 600 && f.IsShareSet), "FxShareSet 600 must be removed.");
        Assert.IsTrue(remaining.Any(f => f.Id == 600 && !f.IsShareSet), "Same-ID FxCustom 600 must remain intact.");

        // 3. Attenuation attach works on both IHasNode and Bus.PropBundle
        WwiseEditorWindow.ApplyAttenuationConnection(bank, sndKey, 601);
        WwiseEditorWindow.ApplyAttenuationConnection(bank, busKey, 601);
        Assert.IsTrue(((Sound)snd.Item).NodeBaseParameters.InitialParams62.ParameterValues.Any(v => v.RawUInt == 601));
        Assert.IsTrue(((Bus)masterBus.Item).PropBundle.ParameterValues.Any(v => v.RawUInt == 601));

        // 4. AuxBus attach clears stale unserialized slots on fresh enable and enforces 4-slot cap
        var aux = ((Bus)masterBus.Item).AuxParams;
        aux.HasAux = false;
        aux.AuxId = [999, 998, 997, 996];
        WwiseEditorWindow.ApplyAuxBusConnection(bank, busKey, 401);
        Assert.IsTrue(aux.HasAux);
        CollectionAssert.AreEqual(new uint[] { 401, 0, 0, 0 }, aux.AuxId);
        WwiseEditorWindow.ApplyAuxBusConnection(bank, busKey, 402);
        WwiseEditorWindow.ApplyAuxBusConnection(bank, busKey, 403);
        WwiseEditorWindow.ApplyAuxBusConnection(bank, busKey, 404);
        WwiseEditorWindow.ApplyAuxBusConnection(bank, busKey, 405); // 5th slot ignored
        CollectionAssert.AreEqual(new uint[] { 401, 402, 403, 404 }, aux.AuxId);
    }

    [TestMethod]
    public void MusicSegmentAndTrackInspectors_ExposeEntryAndExitCuesAndPreserveOrder()
    {
        Exception caught = null;
        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                var bank = WwiseBankFactory.CreateEmptyBank("MusicCueInspectorTest");
                var segContainer = WwiseBankFactory.CreateMusicSegment(100, 30000.0);
                var trackContainer = WwiseBankFactory.CreateMusicTrack(101, 500, StreamType.StreamTypeInner.Streaming, 0, 30000.0, parentId: 100);
                bank.HIRC.Items.AddRange([trackContainer, segContainer]);
                WwiseBankOperations.AddChildToContainer(segContainer.Item, 101);
                var seg = (MusicSegment)segContainer.Item;

                var host = new FakeVisualContentsHost(bank, executeAndRoundTripEdits: true);

                System.Windows.Controls.TextBox FindField(System.Windows.DependencyObject root, string label)
                {
                    foreach (var grid in FindDescendants<System.Windows.Controls.Grid>(root))
                    {
                        var tbLabel = grid.Children.OfType<System.Windows.Controls.TextBlock>().FirstOrDefault(t => t.Text == label);
                        if (tbLabel != null)
                        {
                            var box = grid.Children.OfType<System.Windows.Controls.TextBox>().FirstOrDefault();
                            if (box != null) return box;
                        }
                    }
                    Assert.Fail($"Field '{label}' not found.");
                    return null;
                }

                void CommitTextBox(System.Windows.Controls.TextBox box, string newText)
                {
                    box.Text = newText;
                    box.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.UIElement.LostFocusEvent));
                }

                // 1. MusicSegment inspector exposes Entry Cue (ms) and Exit Cue (ms) directly and edits canonical markers.
                var segUi = WwiseInspectorBuilder.BuildInspector(host, segContainer);
                CommitTextBox(FindField(segUi, "Entry Cue (ms)"), "1250");
                CommitTextBox(FindField(WwiseInspectorBuilder.BuildInspector(host, segContainer), "Exit Cue (ms)"), "27500");

                Assert.HasCount(2, seg.Markers);
                Assert.AreEqual(WwiseBankFactory.EntryCueMarkerId, seg.Markers[0].Id);
                Assert.AreEqual(1250.0, seg.Markers[0].Position, 1e-6);
                Assert.AreEqual(WwiseBankFactory.ExitCueMarkerId, seg.Markers[1].Id);
                Assert.AreEqual(27500.0, seg.Markers[1].Position, 1e-6);

                // 2. Adding a custom cue marker inserts it BEFORE Exit Cue; renaming auto-hashes non-reserved names
                //    and does not assign a reserved Entry/Exit cue ID.
                var segUi2 = WwiseInspectorBuilder.BuildInspector(host, segContainer);
                var addCueBtn = FindDescendants<System.Windows.Controls.Button>(segUi2)
                    .First(b => FindDescendants<System.Windows.Controls.TextBlock>(b).Any(t => t.Text == "+ Add Cue Marker"));
                addCueBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

                Assert.HasCount(3, seg.Markers);
                Assert.AreEqual(WwiseBankFactory.EntryCueMarkerId, seg.Markers[0].Id);
                Assert.AreEqual("CustomCue", seg.Markers[1].Name);
                Assert.AreEqual(WwiseHelper.GetId("CustomCue"), seg.Markers[1].Id);
                Assert.AreEqual(WwiseBankFactory.ExitCueMarkerId, seg.Markers[2].Id);
                Assert.AreEqual(27500.0, seg.Markers[2].Position, 1e-6);

                var segUi3 = WwiseInspectorBuilder.BuildInspector(host, segContainer);
                CommitTextBox(FindField(segUi3, "Cue Name"), "Bridge");
                Assert.AreEqual("Bridge", seg.Markers[1].Name);
                Assert.AreEqual(WwiseHelper.GetId("Bridge"), seg.Markers[1].Id);

                // Reserved cue names and reserved Marker IDs are rejected without corrupting the custom cue.
                var segUi4 = WwiseInspectorBuilder.BuildInspector(host, segContainer);
                var cueNameBox = FindField(segUi4, "Cue Name");
                CommitTextBox(cueNameBox, "Exit Cue");
                Assert.AreEqual("Bridge", seg.Markers[1].Name);
                Assert.AreEqual("Bridge", cueNameBox.Text);
                Assert.AreEqual(WwiseHelper.GetId("Bridge"), seg.Markers[1].Id);

                var markerIdBox = FindField(segUi4, "Marker ID");
                CommitTextBox(markerIdBox, WwiseBankFactory.ExitCueMarkerId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Assert.AreEqual(WwiseHelper.GetId("Bridge"), seg.Markers[1].Id);
                Assert.AreEqual(WwiseHelper.GetId("Bridge").ToString(System.Globalization.CultureInfo.InvariantCulture), markerIdBox.Text);

                // Moving a custom cue past another custom cue keeps interior markers sorted chronologically.
                WwiseBankOperations.AddMusicSegmentCustomCue(seg, 15000.0, "Outro");
                var segUi5 = WwiseInspectorBuilder.BuildInspector(host, segContainer);
                CommitTextBox(FindField(segUi5, "Position (ms)"), "20000");
                CollectionAssert.AreEqual(new[] { "", "Outro", "Bridge", "" }, seg.Markers.Select(m => m.Name).ToArray());

                // 3. MusicTrack inspector surfaces the parent Music Segment's Entry/Exit Cues and jumps to it.
                var trackUi = WwiseInspectorBuilder.BuildInspector(host, trackContainer);
                var texts = FindDescendants<System.Windows.Controls.TextBlock>(trackUi).Select(t => t.Text).ToList();
                Assert.IsTrue(texts.Any(t => t.Contains("Entry Cue: 1250 ms") && t.Contains("Exit Cue: 27500 ms")),
                    string.Join(" | ", texts));
                var editSegBtn = FindDescendants<System.Windows.Controls.Button>(trackUi)
                    .First(b => b.Content?.ToString() == "Edit Segment");
                editSegBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                CollectionAssert.AreEqual(new uint[] { 100 }, host.SelectedHircIds);

                // 4. Missing cues render blank so committing fallback values (0 and seg.Duration) works,
                //    NaN Entry Cue can be overwritten, and + Add Cue Marker safely falls back to 0 when Entry Cue is NaN.
                seg.Markers.Clear();
                var emptyUi = WwiseInspectorBuilder.BuildInspector(host, segContainer);
                var emptyEntry = FindField(emptyUi, "Entry Cue (ms)");
                var emptyExit = FindField(emptyUi, "Exit Cue (ms)");
                Assert.AreEqual("", emptyEntry.Text);
                Assert.AreEqual("", emptyExit.Text);
                CommitTextBox(emptyEntry, "0");
                CommitTextBox(FindField(WwiseInspectorBuilder.BuildInspector(host, segContainer), "Exit Cue (ms)"), "30000");
                Assert.IsTrue(WwiseBankOperations.HasStandardEntryAndExitCues(seg));
                Assert.AreEqual(0.0, seg.Markers[0].Position, 1e-6);
                Assert.AreEqual(30000.0, seg.Markers[1].Position, 1e-6);

                seg.Markers[0].Position = double.NaN;
                var nanAddUi = WwiseInspectorBuilder.BuildInspector(host, segContainer);
                FindDescendants<System.Windows.Controls.Button>(nanAddUi)
                    .First(b => FindDescendants<System.Windows.Controls.TextBlock>(b).Any(t => t.Text == "+ Add Cue Marker"))
                    .RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.HasCount(3, seg.Markers);
                Assert.AreEqual(0.0, seg.Markers[0].Position, 1e-6);
                Assert.AreEqual(0.0, seg.Markers[1].Position, 1e-6);

                seg.Markers[0].Position = double.NaN;
                CommitTextBox(FindField(WwiseInspectorBuilder.BuildInspector(host, segContainer), "Entry Cue (ms)"), "500");
                Assert.AreEqual(500.0, seg.Markers[0].Position, 1e-6);

                // 5. Legacy/malformed cues offer a Fix Entry/Exit Cues button that restores canonical IDs and order.
                seg.Markers = [new MusicMarker { Id = WwiseHelper.GetId("EntryCue"), Position = 250, Name = "" }];
                var brokenUi = WwiseInspectorBuilder.BuildInspector(host, segContainer);
                var fixBtn = FindDescendants<System.Windows.Controls.Button>(brokenUi)
                    .First(b => b.Content?.ToString() == "Fix Entry/Exit Cues");
                fixBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.IsTrue(WwiseBankOperations.HasStandardEntryAndExitCues(seg));
                Assert.AreEqual(250.0, seg.Markers[0].Position, 1e-6);
                Assert.AreEqual(30000.0, seg.Markers[^1].Position, 1e-6);

                // 6. Read-only mode disables cue editors, hides Fix/Add buttons, and labels track link "View Segment".
                var roHost = new FakeVisualContentsHost(bank) { IsReadOnly = true };
                var roSegUi = WwiseInspectorBuilder.BuildInspector(roHost, segContainer);
                Assert.IsFalse(FindField(roSegUi, "Entry Cue (ms)").IsEnabled);
                Assert.IsFalse(FindField(roSegUi, "Exit Cue (ms)").IsEnabled);
                Assert.IsFalse(FindDescendants<System.Windows.Controls.Button>(roSegUi)
                    .Any(b => FindDescendants<System.Windows.Controls.TextBlock>(b).Any(t => t.Text == "+ Add Cue Marker")));
                var roTrackUi = WwiseInspectorBuilder.BuildInspector(roHost, trackContainer);
                Assert.IsTrue(FindDescendants<System.Windows.Controls.Button>(roTrackUi)
                    .Any(b => b.Content?.ToString() == "View Segment"));

                // 7. Pre-v126 (OT) MusicSegment renders raw-binary notice without bogus cue warnings.
                var otBank = WwiseBankFactory.CreateEmptyBank("OTInspectorBank", version: 56);
                var otSeg = WwiseBankFactory.Wrap(new MusicSegment { Id = 200, RawFallbackData = [1, 2, 3, 4] });
                otBank.HIRC.Items.Add(otSeg);
                var otUi = WwiseInspectorBuilder.BuildInspector(new FakeVisualContentsHost(otBank) { IsReadOnly = true }, otSeg);
                var otTexts = FindDescendants<System.Windows.Controls.TextBlock>(otUi).Select(t => t.Text).ToList();
                Assert.IsTrue(otTexts.Any(t => t.Contains("raw binary")), string.Join(" | ", otTexts));
                Assert.IsFalse(otTexts.Any(t => t.Contains("Entry/Exit cue markers are missing")));
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (caught != null) Assert.Fail($"Music cue inspector STA test threw: {caught}");
    }

    [TestMethod]
    public async Task ReplaceStream_NonPrefetchMusicTrack_UpdatesClipSrcDurationAndUndoesCleanly()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("MusicStreamReplace.pcc", MEGame.LE3);
        var bankExport = WwisePackageSync.CreateNewBankExport(pkg, "MusicBank");
        var initialWem = await TestWemAsync(MEGame.LE3);
        WwisePackageSync.CreateWwiseStreamExport(pkg, bankExport, "TrackAudio", 777, initialWem);

        var state = new WwiseBankEditorState();
        state.Load(bankExport);
        state.PerformEdit("Add track", b =>
            b.HIRC.Items.Add(WwiseBankFactory.CreateMusicTrack(100, 777, StreamType.StreamTypeInner.Streaming, 0, durationMs: 9999.0)));
        AssertApplies(state);

        byte[] replacement = await TestWemAsync(MEGame.LE3);
        double expectedMs = WwiseMedia.GetAudioInfo(replacement).GetLength().TotalMilliseconds;
        Assert.IsTrue(state.ReplaceStream(777, replacement, null));

        var track = state.Draft.HIRC.Items.Select(i => i.Item).OfType<MusicTrack>().Single();
        Assert.AreEqual(expectedMs, track.Playlist.Single().SrcDuration, 0.01);

        Assert.IsTrue(state.Undo());
        track = state.Draft.HIRC.Items.Select(i => i.Item).OfType<MusicTrack>().Single();
        Assert.AreEqual(9999.0, track.Playlist.Single().SrcDuration, 0.01);

        Assert.IsTrue(state.Redo());
        AssertApplies(state);
        var persisted = bankExport.GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>().Bank
            .HIRC.Items.Select(i => i.Item).OfType<MusicTrack>().Single();
        Assert.AreEqual(expectedMs, persisted.Playlist.Single().SrcDuration, 0.01);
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
        public ExportEntry BankExport { get; init; }
        public WwiseNameResolver NameResolver { get; } = new();
        public List<(uint Source, IReadOnlyList<IPluginParams> Effect)> Played { get; } = [];
        public WwiseBusRouting BusRouting { get; }
        public WwisePackageCrossBankIndex CrossBankIndex { get; } = WwisePackageCrossBankIndex.Empty;
        public bool IsReadOnly { get; init; }
        public WwiseBankGraphIndex GraphIndex { get; }
        public WwiseExportIndex Exports => WwiseExportIndex.Empty;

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
        public List<uint> SelectedHircIds { get; } = [];
        public void SelectHircById(uint id) => SelectedHircIds.Add(id);
        public void OpenExternalHirc(ExportEntry bankExport, uint hircId) { }
        public void PlayMediaSource(uint sourceId, string label, IReadOnlyList<IPluginParams> effect = null) =>
            Played.Add((sourceId, effect));
        public void ImportWavForHirc(uint hircId, int musicTrackSourceIndex = -1) { }
        public void CreateOrSyncUeEvent(uint eventId, string suggestedName) { }
        public void CreateActionForEvent(uint eventId) { }
        public void CreateEventForNode(uint targetId, ActionTypeValue actionType) { }
        public void CloneHirc(uint hircId, bool deepSubtree) { }
        public void DeleteHirc(uint hircId) { }
        public void SetUserLabel(WwiseHircKey key, string label, bool hashName = false) { }
        public void SelectExport(WwiseExportReference export) { }
        public void OpenExportInPackageEditor(ExportEntry export) { }
        public void FocusInFlowGraph(uint hircId) { }
        public void AddChildHirc(uint parentId, HircType childType) { }
    }
}
