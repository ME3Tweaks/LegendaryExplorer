using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
using WwiserSound = ME3Tweaks.Wwiser.Model.Hierarchy.Sound;
using UnrealWwiseBank = LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank;
using WwiserBank = ME3Tweaks.Wwiser.WwiseBank;

namespace LegendaryExplorerCore.Tests;

/// <summary>Covers WwiseBankFactory, WwiseBankOperations and WwisePackageSync.</summary>
[TestClass]
public class WwiseBankAuthoringTests
{
    [ClassInitialize]
    public static void Initialize(TestContext _) => GlobalTest.Init();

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

        byte[] serialized = Serialize(bank);
        var roundTripped = Deserialize(serialized);

        Assert.AreEqual(bank.HIRC.Items.Count, roundTripped.HIRC.Items.Count);
        for (int i = 0; i < bank.HIRC.Items.Count; i++)
        {
            Assert.AreEqual(bank.HIRC.Items[i].Type.Value, roundTripped.HIRC.Items[i].Type.Value);
            Assert.AreEqual(bank.HIRC.Items[i].Item.Id, roundTripped.HIRC.Items[i].Item.Id);
        }

        // Second serialization must be byte-exact
        CollectionAssert.AreEqual(serialized, Serialize(roundTripped));
    }

    [TestMethod]
    public void ActionScopes_WriteWwiseScopeBytes_AndReadBack()
    {
        var expected = new Dictionary<WwiseActionScope, byte>
        {
            [WwiseActionScope.Global] = 0x02,
            [WwiseActionScope.GameObject] = 0x03,
            [WwiseActionScope.All] = 0x04,
            [WwiseActionScope.AllOnGameObject] = 0x05,
            [WwiseActionScope.AllExcept] = 0x08,
            [WwiseActionScope.AllExceptOnGameObject] = 0x09
        };

        foreach (var (scope, scopeByte) in expected)
        {
            const uint actionId = 0x7E57AC71;
            var bank = WwiseBankFactory.CreateEmptyBank("ScopeTest");
            bank.HIRC.Items.Add(WwiseBankFactory.CreateAction(actionId, ActionTypeValue.Stop, 1234, scope));
            byte[] data = Serialize(bank);

            // A v134 HIRC item is type, size, id, then the u16 action type whose low byte is the scope.
            int idAt = data.AsSpan().IndexOf(BitConverter.GetBytes(actionId));
            Assert.IsTrue(idAt > 0);
            Assert.AreEqual(scopeByte, data[idAt + 4], $"{scope} wrote the wrong scope byte.");

            var action = (Action)Deserialize(data).HIRC.Items.Single().Item;
            Assert.AreEqual(scope, WwiseBankFactory.FlagsToScope(action.Type.Data));
        }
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
        Assert.AreEqual(mediaId, ((WwiserSound)snd.Item).BankSourceData.MediaInformation.SourceId);
        Assert.AreEqual((uint)fakeWem.Length, ((WwiserSound)snd.Item).BankSourceData.MediaInformation.InMemoryMediaSize);

        // Replace WEM with larger payload and verify InMemoryMediaSize auto-updates
        byte[] largerWem = new byte[64];
        WwiseBankOperations.AddOrReplaceEmbeddedWem(bank, mediaId, largerWem);
        Assert.AreEqual(64u, ((WwiserSound)snd.Item).BankSourceData.MediaInformation.InMemoryMediaSize);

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

        Assert.AreEqual(200u, ((WwiserSound)sound.Item).NodeBaseParameters.DirectParentId);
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
    public void SetDirectParent_RejectsParentsWwiseDisallows()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("TestParenting");
        var mixer = WwiseBankFactory.CreateActorMixer(100);
        var randSeq = WwiseBankFactory.CreateRandSeqContainer(200);
        var sound = WwiseBankFactory.CreateSound(300, 999, StreamType.StreamTypeInner.Streaming, 0);
        var segment = WwiseBankFactory.CreateMusicSegment(400);
        var track = WwiseBankFactory.CreateMusicTrack(500);
        var musicSequence = WwiseBankFactory.CreateMusicRandomSequence(600);
        bank.HIRC.Items.AddRange([mixer, randSeq, sound, segment, track, musicSequence]);

        Assert.IsFalse(WwiseBankOperations.SetDirectParent(bank, 300, 400), "A Sound can't go under a MusicSegment.");
        Assert.IsFalse(WwiseBankOperations.SetDirectParent(bank, 500, 100), "A MusicTrack can't go under an ActorMixer.");
        Assert.IsFalse(WwiseBankOperations.SetDirectParent(bank, 100, 200), "An ActorMixer can't go under a container.");
        Assert.IsFalse(WwiseBankOperations.SetDirectParent(bank, 500, 600), "A MusicTrack belongs under a MusicSegment.");
        Assert.IsFalse(WwiseBankOperations.SetDirectParent(bank, 300, 500), "A MusicTrack has no children.");
        Assert.AreEqual(0, ((MusicSegment)segment.Item).MusicNodeParams.Children.ChildrenValues.Count);

        Assert.IsTrue(WwiseBankOperations.SetDirectParent(bank, 500, 400));
        Assert.IsTrue(WwiseBankOperations.SetDirectParent(bank, 400, 600));
        Assert.IsTrue(WwiseBankOperations.SetDirectParent(bank, 200, 100));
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
        var clonedSound = clones.Select(c => c.Item).OfType<WwiserSound>().Single();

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
    public void ShallowCloneOfContainer_DoesNotClaimTheSourcesChildren()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("TestShallowClone");
        var mixer = WwiseBankFactory.CreateActorMixer(100);
        var randSeq = WwiseBankFactory.CreateRandSeqContainer(200);
        var sound = WwiseBankFactory.CreateSound(300, 999, StreamType.StreamTypeInner.Streaming, 0);
        bank.HIRC.Items.AddRange([mixer, randSeq, sound]);
        Assert.IsTrue(WwiseBankOperations.SetDirectParent(bank, 200, 100));
        Assert.IsTrue(WwiseBankOperations.SetDirectParent(bank, 300, 200));

        var clone = (RandSeqContainer)WwiseBankOperations.CloneItems(bank, 200, deepCloneSubtree: false).Single().Item;

        Assert.AreEqual(0, clone.Children.ChildrenValues.Count);
        Assert.AreEqual(0, clone.Playlist.Items.Count);
        Assert.AreEqual(100u, clone.NodeBaseParameters.DirectParentId);
        CollectionAssert.Contains(((ActorMixer)mixer.Item).Children.ChildrenValues, clone.Id);
        Assert.IsFalse(WwiseBankOperations.Validate(bank).Any(i => i.FixAction == "FixSymmetry"));
        Assert.AreEqual(0, WwiseBankOperations.FixHierarchySymmetry(bank));
        Assert.AreEqual(200u, ((WwiserSound)sound.Item).NodeBaseParameters.DirectParentId);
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
    public void FixSymmetry_KeepsTheChildsParent_AndDropsStaleListings()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("TestStaleListing");
        var owner = WwiseBankFactory.CreateActorMixer(10);
        var stale = WwiseBankFactory.CreateActorMixer(11);
        var snd = WwiseBankFactory.CreateSound(20, 500, StreamType.StreamTypeInner.Streaming, 0);
        bank.HIRC.Items.AddRange([owner, snd, stale]);
        Assert.IsTrue(WwiseBankOperations.SetDirectParent(bank, 20, 10));
        ((ActorMixer)stale.Item).Children.ChildrenValues.Add(20);

        Assert.IsTrue(WwiseBankOperations.Validate(bank).Any(i => i.FixAction == "FixSymmetry" && i.ObjectId == 11));

        Assert.AreEqual(1, WwiseBankOperations.FixHierarchySymmetry(bank));
        Assert.AreEqual(10u, ((WwiserSound)snd.Item).NodeBaseParameters.DirectParentId);
        CollectionAssert.Contains(((ActorMixer)owner.Item).Children.ChildrenValues, 20u);
        CollectionAssert.DoesNotContain(((ActorMixer)stale.Item).Children.ChildrenValues, 20u);
        Assert.IsFalse(WwiseBankOperations.Validate(bank).Any(i => i.FixAction == "FixSymmetry"));
    }

    [TestMethod]
    public void DeleteMusicSegment_CleansPlaylistTreeDecisionTreeAndTransitionRules()
    {
        const uint segA = 5001, segB = 5002, sequenceId = 6000, switchId = 7000;
        var bank = WwiseBankFactory.CreateEmptyBank("TestMusicDelete");
        var sequenceItem = WwiseBankFactory.CreateMusicRandomSequence(sequenceId);
        var switchItem = WwiseBankFactory.CreateMusicSwitch(switchId);
        bank.HIRC.Items.AddRange([
            WwiseBankFactory.CreateMusicSegment(segA), WwiseBankFactory.CreateMusicSegment(segB), sequenceItem, switchItem]);
        Assert.IsTrue(WwiseBankOperations.SetDirectParent(bank, segA, sequenceId));
        Assert.IsTrue(WwiseBankOperations.SetDirectParent(bank, segB, sequenceId));

        var sequence = (MusicRandomSequence)sequenceItem.Item;
        sequence.Playlist.AddRange([
            new MusicRanSeqPlaylistItem { SegmentId = 0, NumChildren = 2 },
            new MusicRanSeqPlaylistItem { SegmentId = segA },
            new MusicRanSeqPlaylistItem { SegmentId = segB }
        ]);
        sequence.MusicTransNodeParams.Rules.Add(new MusicTransitionRule { SrcIds = [segA], DstIds = [segB] });

        var musicSwitch = (MusicSwitch)switchItem.Item;
        musicSwitch.Arguments.Add(WwiseHelper.GetId("MusicState"));
        musicSwitch.GroupTypes.Add(0);
        var root = new MusicDecisionTreeNode { Key = 0 };
        root.ChildrenIdx = 1;
        root.ChildrenCount = 2;
        musicSwitch.DecisionTree = [
            root,
            new MusicDecisionTreeNode { Key = 1, AudioNodeIdOrChildren = segA },
            new MusicDecisionTreeNode { Key = 2, AudioNodeIdOrChildren = segB }
        ];

        Assert.AreEqual(1, WwiseBankOperations.DeleteItems(bank, [segA]));

        Assert.AreEqual(2, sequence.Playlist.Count);
        Assert.AreEqual(1u, sequence.Playlist[0].NumChildren);
        Assert.AreEqual(segB, sequence.Playlist[1].SegmentId);
        Assert.AreEqual(1, sequence.MusicTransNodeParams.Rules.Count, "Only the default any-to-any rule should remain.");
        CollectionAssert.AreEqual(new[] { segB }, sequence.MusicTransNodeParams.MusicNodeParams.Children.ChildrenValues);

        Assert.AreEqual(1, musicSwitch.DecisionTree[0].ChildrenIdx);
        Assert.AreEqual(2, musicSwitch.DecisionTree[0].ChildrenCount);
        Assert.AreEqual(0u, musicSwitch.DecisionTree[1].AudioNodeIdOrChildren);
        Assert.AreEqual(segB, musicSwitch.DecisionTree[2].AudioNodeIdOrChildren);

        Assert.IsFalse(WwiseBankOperations.Validate(bank).Any(i => i.Severity == WwiseValidationSeverity.Error));
    }

    [TestMethod]
    public void CreateOrUpdateWwiseEventExport_RefusesToOverwriteAnotherClass()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestEventClash.pcc", MEGame.LE3);
        var bankExport = WwisePackageSync.CreateNewBankExport(pkg, "Wwise_Clash_Bank");
        var stream = ExportCreator.CreateExport(pkg, "Play_Clash", "WwiseStream", bankExport.Parent, indexed: false);
        byte[] before = stream.Data;

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, bankExport, "Play_Clash", WwiseHelper.GetId("Play_Clash"), []));
        CollectionAssert.AreEqual(before, stream.Data);
    }

    [TestMethod]
    public void SyncExistingEventExports_UpdatesEveryMatchingExport()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestEventSync.pcc", MEGame.LE3);
        var bankExport = WwisePackageSync.CreateNewBankExport(pkg, "Wwise_Sync_Bank");
        const uint sourceId = 0x5EED0001;
        var stream = WwisePackageSync.CreateWwiseStreamExport(pkg, bankExport, "Sync_Stream", sourceId, EncodeTestWem());

        var bank = WwiseBankFactory.CreateEmptyBank("Wwise_Sync_Bank");
        var (ev, _, _) = WwiseBankOperations.CreateSoundEventChain(bank, "Play_Synced", sourceId, StreamType.StreamTypeInner.Streaming, 0);

        // One event beside the bank, one elsewhere in the package, both for the same HIRC event.
        var besideBank = WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, bankExport, "Play_Synced", ev.Item.Id, []);
        var otherFolder = ExportCreator.CreatePackageExport(pkg, "OtherEvents");
        var elsewhere = ExportCreator.CreateExport(pkg, "Play_Synced", "WwiseEvent", otherFolder, indexed: false);
        elsewhere.WritePropertiesAndBinary(new PropertyCollection { new IntProperty(unchecked((int)ev.Item.Id), "Id") }, WwiseEvent.Create());

        Assert.AreEqual(2, WwisePackageSync.SyncExistingEventExportsForBank(pkg, bankExport, bank));

        foreach (var evExport in new[] { besideBank, elsewhere })
        {
            var links = evExport.GetBinaryData<WwiseEvent>().Links[0].WwiseStreams;
            CollectionAssert.AreEqual(new[] { stream.UIndex }, links, $"{evExport.InstancedFullPath} was not synced.");
        }
    }

    [TestMethod]
    public void CreateWwiseStreamExport_WorksForLmpPackages()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestLmpStream.pcc", MEGame.LMP);
        var bankExport = WwisePackageSync.CreateNewBankExport(pkg, "Wwise_Lmp_Bank");
        byte[] wem = EncodeTestWem();

        var stream = WwisePackageSync.CreateWwiseStreamExport(pkg, bankExport, "Lmp_Stream", 0x1A2B3C4D, wem);

        var binary = stream.GetBinaryData<WwiseStream>();
        Assert.IsTrue(binary.IsPCCStored);
        CollectionAssert.AreEqual(wem, binary.EmbeddedData);
    }

    [TestMethod]
    public void CreateWwiseStreamExport_CopiesAnExistingAfcRatherThanHidingIt()
    {
        string root = Path.Combine(Path.GetTempPath(), "LEXWwiseAfcTest_" + Guid.NewGuid().ToString("N"));
        string cooked = Path.Combine(root, "CookedPCConsole");
        string packageDir = Path.Combine(cooked, "Sub");
        Directory.CreateDirectory(packageDir);
        try
        {
            byte[] shared = Enumerable.Range(0, 333).Select(i => (byte)i).ToArray();
            File.WriteAllBytes(Path.Combine(cooked, "SharedAudio.afc"), shared);

            using var pkg = MEPackageHandler.CreateAndOpenPackage(Path.Combine(packageDir, "AfcTest.pcc"), MEGame.LE3, forceLoadFromDisk: true);
            var bankExport = WwisePackageSync.CreateNewBankExport(pkg, "Wwise_Afc_Bank");
            byte[] wem = EncodeTestWem();

            var stream = WwisePackageSync.CreateWwiseStreamExport(pkg, bankExport, "Afc_Stream", 0x0AFC0001, wem, "SharedAudio");

            byte[] local = File.ReadAllBytes(Path.Combine(packageDir, "SharedAudio.afc"));
            var binary = stream.GetBinaryData<WwiseStream>();
            Assert.AreEqual(shared.Length, binary.DataOffset, "The new recording should follow a full copy of the existing AFC.");
            CollectionAssert.AreEqual(shared, local.Take(shared.Length).ToArray());
            CollectionAssert.AreEqual(wem, local.Skip(shared.Length).ToArray());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static byte[] Serialize(WwiserBank bank)
    {
        using var ms = new MemoryStream();
        WwiseBankParser.Serialize(bank, ms);
        return ms.ToArray();
    }

    private static WwiserBank Deserialize(byte[] data)
    {
        using var ms = new MemoryStream(data, false);
        return WwiseBankParser.Deserialize(ms);
    }

    /// <summary>Encodes a short sine tone as an LE3 WEM.</summary>
    private static byte[] EncodeTestWem()
    {
        const int rate = 24000;
        const int frames = rate / 4;
        string wav = Path.Combine(Path.GetTempPath(), "LEXWwiseTest_" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            using (var w = new BinaryWriter(File.Create(wav)))
            {
                w.Write("RIFF"u8);
                w.Write(36 + frames * 2);
                w.Write("WAVEfmt "u8);
                w.Write(16);
                w.Write((short)1); // PCM
                w.Write((short)1); // mono
                w.Write(rate);
                w.Write(rate * 2);
                w.Write((short)2);
                w.Write((short)16);
                w.Write("data"u8);
                w.Write(frames * 2);
                for (int i = 0; i < frames; i++)
                    w.Write((short)(Math.Sin(i * 2 * Math.PI * 440 / rate) * 8000));
            }
            return WwiseConversion.EncodeAsync(MEGame.LE3, wav, rate).GetAwaiter().GetResult();
        }
        finally
        {
            File.Delete(wav);
        }
    }
}
