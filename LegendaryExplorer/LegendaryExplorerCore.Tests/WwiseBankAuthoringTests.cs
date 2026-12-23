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
using ME3Tweaks.Wwiser.Model.ParameterNode;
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
    [DataRow(MEGame.LE2)]
    [DataRow(MEGame.LE3)]
    public void NewSoundMusicBank_UsesGameProjectAndSfxLanguage(MEGame game)
    {
        using var package = MEPackageHandler.CreateMemoryEmptyPackage("Test.pcc", game);
        var export = WwisePackageSync.CreateNewBankExport(package, "TestMusic");
        var bank = export.GetBinaryData<UnrealWwiseBank>().Bank;
        Assert.AreEqual(7572u, bank.BKHD.ProjectId);
        Assert.AreEqual(393239870u, bank.BKHD.LanguageIdStringHash);
        Assert.IsNull(export.GetProperty<BoolProperty>("IsLocalised"));
        Assert.AreEqual(0, bank.HIRC.Items.Count);
    }

    [TestMethod]
    [DataRow(MEGame.LE2)]
    [DataRow(MEGame.LE3)]
    [DataRow(MEGame.LMP)]
    public void NewSoundExports_InLocalizedPackageKeepSfxFlags(MEGame game)
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("Test_LOC_INT.pcc", game);
        var bank = WwisePackageSync.CreateNewBankExport(pkg, "Sound");
        var stream = WwisePackageSync.CreateWwiseStreamExport(pkg, bank, "Effect", 100, EncodeTestWem());
        var ev = WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, bank, "Play_Effect", 200, [stream]);
        const UnrealFlags.EObjectFlags visible = UnrealFlags.EObjectFlags.Public;
        const UnrealFlags.EObjectFlags standalone = visible | UnrealFlags.EObjectFlags.Standalone;
        const UnrealFlags.EObjectFlags mask = standalone | UnrealFlags.EObjectFlags.LocalizedResource;
        Assert.AreEqual(game == MEGame.LE2 ? visible : standalone, bank.ObjectFlags & mask);
        Assert.AreEqual(visible, stream.ObjectFlags & mask);
        Assert.AreEqual(standalone, ev.ObjectFlags & mask);
    }

    [TestMethod]
    [DataRow(MEGame.LE2)]
    [DataRow(MEGame.LE3)]
    public void AddDialogueToExistingMixer_WritesChildrenBeforeParentsWithoutChangingDraft(MEGame game)
    {
        using var package = MEPackageHandler.CreateMemoryEmptyPackage("Voice_LOC_INT.pcc", game);
        var export = WwisePackageSync.CreateNewBankExport(package, "Voice", dialogue: true);
        var binary = export.GetBinaryData<UnrealWwiseBank>();
        var bank = binary.Bank;
        var root = WwiseBankFactory.CreateActorMixer(10);
        var leaf = WwiseBankFactory.CreateActorMixer(20);
        bank.HIRC.Items.AddRange([root, leaf]);
        Assert.IsTrue(WwiseBankOperations.SetDirectParent(bank, 20, 10));
        WwiseBankOperations.AddDialogueLinePair(bank, 123, 400, parentId: 20);
        export.WriteBinary(binary);

        binary = export.GetBinaryData<UnrealWwiseBank>();
        bank = binary.Bank;
        WwiseBankOperations.AddDialogueLinePair(bank, 124, 401, parentId: 20);
        var original = bank.HIRC.Items.ToArray();
        var children = ((ActorMixer)WwiseBankOperations.FindItem(bank, 20, HircType.ActorMixer).Item).Children.ChildrenValues.ToArray();
        var raw = Serialize(bank);
        export.WriteBinary(binary);
        CollectionAssert.AreEqual(original, bank.HIRC.Items);
        var saved = export.GetBinaryData<UnrealWwiseBank>();
        CollectionAssert.AreEqual(raw, saved.BnkFile);
        CollectionAssert.AreEqual(raw, Serialize(saved.Bank));
        var items = saved.Bank.HIRC.Items;
        int mixer = items.FindIndex(c => c.Item is ActorMixer { Id: 20 });
        Assert.AreEqual(4, children.Length);
        CollectionAssert.AreEqual(children, ((ActorMixer)items[mixer].Item).Children.ChildrenValues);
        Assert.IsTrue(mixer < items.FindIndex(c => c.Item is ActorMixer { Id: 10 }));
        foreach (uint id in children)
            Assert.IsTrue(items.Take(mixer).Any(c => c.Item is WwiserSound && c.Item.Id == id));
    }

    [TestMethod]
    public void Serialize_OrdersMusicBusesAndEventsByRegistryAndPreservesLists()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("Music");
        var segment = WwiseBankFactory.CreateMusicSegment(10, 2500);
        ((MusicSegment)segment.Item).NodeBaseParameters.OverrideBusId = 11;
        bank.HIRC.Items.AddRange([
            WwiseBankFactory.CreateEvent(10, 10, 12),
            WwiseBankFactory.CreateAction(12, ActionTypeValue.Play, 999), // external
            WwiseBankFactory.CreateAction(10, ActionTypeValue.Play, 10),
            segment, WwiseBankFactory.CreateMusicTrack(11, 500),
            WwiseBankFactory.CreateBus(11, 10, isAux: true), WwiseBankFactory.CreateBus(10, 0)
        ]);
        Assert.IsTrue(WwiseBankOperations.SetDirectParent(bank, 11, 10));
        var saved = Deserialize(Serialize(bank)).HIRC.Items;
        int Index(HircType type) => saved.FindIndex(c => c.Item.HircType == type);
        Assert.AreEqual(7, saved.Count);
        Assert.IsTrue(Index(HircType.Bus) < Index(HircType.AuxiliaryBus));
        Assert.IsTrue(Index(HircType.AuxiliaryBus) < Index(HircType.MusicSegment));
        Assert.IsTrue(Index(HircType.MusicTrack) < Index(HircType.MusicSegment));
        Assert.IsTrue(Index(HircType.MusicSegment) < saved.FindIndex(c => c.Item is Action { Id: 10 }));
        Assert.IsTrue(saved.FindLastIndex(c => c.Item is Action) < Index(HircType.Event));
        CollectionAssert.AreEqual(new uint[] { 10, 12 }, ((Event)saved[Index(HircType.Event)].Item).ActionIds);
    }

    [TestMethod]
    public void Serialize_PreservesSiblingOrderAndOnlyMovesLocalDependencies()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("Siblings");
        var mixer = WwiseBankFactory.CreateActorMixer(100);
        var first = WwiseBankFactory.CreateSound(1, 500, StreamType.StreamTypeInner.Streaming, 0, 100);
        var second = WwiseBankFactory.CreateSound(2, 501, StreamType.StreamTypeInner.Streaming, 0, 100);
        ((ActorMixer)mixer.Item).Children.ChildrenValues.AddRange([1, 2]);
        var node = ((WwiserSound)second.Item).NodeBaseParameters;
        node.InitialParams62.AddParameter(PropId.AttenuationID, InitialParamsV62.ParameterValue.FromRawUInt(20));
        node.FxParams.FxChunks.Add(new() { Id = 500, IsShareSet = true });
        bank.HIRC.Items.AddRange([mixer, first, second, WwiseBankFactory.CreateAttenuation(20),
            WwiseBankFactory.CreateItem(HircType.FxShareSet, 500)]);
        var result = Deserialize(Serialize(bank));
        CollectionAssert.AreEqual(new uint[] { 1, 20, 2, 100, 500 }, result.HIRC.Items.Select(c => c.Item.Id).ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Serialize_OrdersAttenuationBeforeBus(bool auxiliary)
    {
        var bank = WwiseBankFactory.CreateEmptyBank("BusAttenuation");
        var bus = WwiseBankFactory.CreateBus(10, 0, isAux: auxiliary);
        ((Bus)bus.Item).PropBundle.AddParameter(PropId.AttenuationID, InitialParamsV62.ParameterValue.FromRawUInt(20));
        bank.HIRC.Items.AddRange([bus, WwiseBankFactory.CreateAttenuation(20)]);
        var saved = Deserialize(Serialize(bank)).HIRC.Items;
        Assert.IsInstanceOfType<Attenuation>(saved[0].Item);
        Assert.AreEqual(20u, ((Bus)saved[1].Item).PropBundle.ParameterValues.Single().RawUInt);
        Assert.AreSame(bus, bank.HIRC.Items[0]);
    }

    [TestMethod]
    [DataRow(MEGame.LE2)]
    [DataRow(MEGame.LE3)]
    public void ImportBank_MixedStreamsUseFileLanguageAndFallBackToBank(MEGame game)
    {
        var folder = Directory.CreateTempSubdirectory("LEX_MixedBank_");
        try
        {
            var file = Path.Combine(folder.FullName, "Mixed_LOC_INT.pcc");
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage(file, game);
            var bankPath = Path.Combine(folder.FullName, "Mixed.bnk");
            File.WriteAllBytes(bankPath, Serialize(WwiseBankFactory.CreateEmptyBank("Mixed")));
            var wem = EncodeTestWem();
            foreach (var id in new[] { 1, 2, 3 })
                File.WriteAllBytes(Path.Combine(folder.FullName, $"{id}.wem"), wem);
            var info = System.Xml.Linq.XDocument.Parse("""
                <SoundBanksInfo>
                  <StreamedFiles>
                    <File Id="1" Language="SFX"><ShortName>Effect</ShortName><Path>1.wem</Path></File>
                    <File Id="2" Language="English(US)"><ShortName>Voice</ShortName><Path>2.wem</Path></File>
                    <File Id="3"><ShortName>Default</ShortName><Path>3.wem</Path></File>
                  </StreamedFiles>
                  <SoundBanks>
                    <SoundBank Id="100" Language="English(US)">
                      <ShortName>Mixed</ShortName>
                      <IncludedEvents/>
                      <ReferencedStreamedFiles><File Id="1"/><File Id="2"/><File Id="3"/></ReferencedStreamedFiles>
                    </SoundBank>
                  </SoundBanks>
                </SoundBanksInfo>
                """);
            Assert.IsNull(LegendaryExplorerCore.Audio.WwiseBankImport.ImportBank(bankPath, false, pkg, preloadedInfoDoc: info));
            using var saved = pkg.SaveToStream(false);
            saved.Position = 0;
            using var reopened = MEPackageHandler.OpenMEPackageFromStream(saved, file);
            bool Localised(uint id) => WwisePackageSync.FindWwiseStreamExport(reopened, id)
                .ObjectFlags.HasFlag(UnrealFlags.EObjectFlags.LocalizedResource);
            Assert.IsFalse(Localised(1));
            Assert.IsTrue(Localised(2));
            Assert.IsTrue(Localised(3));
        }
        finally { folder.Delete(true); }
    }

    [TestMethod]
    public void Serialize_CyclicHierarchyFailsValidationBeforeWriting()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("Cycle");
        bank.HIRC.Items.AddRange([WwiseBankFactory.CreateBus(1, 2), WwiseBankFactory.CreateBus(2, 1)]);
        using var stream = new MemoryStream();
        Assert.Throws<InvalidDataException>(() => WwiseBankSerializer.Serialize(bank, stream));
        Assert.AreEqual(0L, stream.Length);
        Assert.IsTrue(WwiseBankOperations.Validate(bank).Any(i =>
            i.Severity == WwiseValidationSeverity.Error && i.Message.Contains("Cyclic HIRC")));
    }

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
    public void Paste_PartialHierarchy_DetachesParentAndPrunesPlaylistWithoutChangingOriginals()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("PasteHierarchy");
        var mixer = WwiseBankFactory.CreateActorMixer(100);
        var sequence = WwiseBankFactory.CreateRandSeqContainer(200);
        var sound = WwiseBankFactory.CreateSound(300, 200, StreamType.StreamTypeInner.Streaming, 0, overrideBusId: 999);
        bank.HIRC.Items.AddRange([mixer, sequence, sound, WwiseBankFactory.CreateItem(HircType.Sound, 400)]);
        Assert.IsTrue(WwiseBankOperations.SetDirectParent(bank, 200, 100));
        Assert.IsTrue(WwiseBankOperations.SetDirectParent(bank, 300, 200));
        Assert.IsTrue(WwiseBankOperations.SetDirectParent(bank, 400, 200));

        var selection = new WwiseHircSelection(bank, [WwiseBankOperations.GetHircKey(sound), WwiseBankOperations.GetHircKey(sequence)]);
        selection.Paste(bank);

        var parent = (RandSeqContainer)bank.HIRC.Items[4].Item;
        var child = (WwiserSound)bank.HIRC.Items[5].Item;
        Assert.AreEqual(0u, parent.NodeBaseParameters.DirectParentId);
        Assert.AreEqual(parent.Id, child.NodeBaseParameters.DirectParentId);
        Assert.AreEqual(child.Id, parent.Children.ChildrenValues.Single());
        Assert.AreEqual(child.Id, parent.Playlist.Items.Single().Id);
        Assert.AreEqual(999u, child.NodeBaseParameters.OverrideBusId);
        Assert.AreEqual(200u, child.BankSourceData.MediaInformation.SourceId, "A media ID is not a node reference.");
        Assert.AreEqual(200u, ((ActorMixer)mixer.Item).Children.ChildrenValues.Single());
        CollectionAssert.AreEqual(new uint[] { 300, 400 }, ((RandSeqContainer)sequence.Item).Children.ChildrenValues);
        Assert.AreEqual(0, WwiseBankOperations.FixHierarchySymmetry(bank));
    }

    [TestMethod]
    public void Paste_UsesOriginalBankMembershipForActionsAndIgnoresDestinationMatches()
    {
        var source = WwiseBankFactory.CreateEmptyBank("Source");
        var ev = WwiseBankFactory.CreateEvent(10, 20, 21, 22, 23);
        var local = WwiseBankFactory.CreateAction(20, ActionTypeValue.Play, 30, bankId: source.BKHD.SoundBankId);
        var external = WwiseBankFactory.CreateAction(21, ActionTypeValue.Play, 31, bankId: 1234);
        source.HIRC.Items.AddRange([ev, local, external, WwiseBankFactory.CreateAction(22, ActionTypeValue.Play, 30),
            WwiseBankFactory.CreateActorMixer(30)]);
        var selection = new WwiseHircSelection(source, source.HIRC.Items.Take(3).Select(WwiseBankOperations.GetHircKey));
        ((Event)ev.Item).ActionIds.Clear();
        source.HIRC.Items.Clear();

        var destination = WwiseBankFactory.CreateEmptyBank("Destination");
        destination.HIRC.Items.AddRange([WwiseBankFactory.CreateActorMixer(30), WwiseBankFactory.CreateActorMixer(31)]);
        selection.Paste(destination);
        var pastedEvent = (Event)destination.HIRC.Items[2].Item;
        var pastedLocal = (Action)destination.HIRC.Items[3].Item;
        var pastedExternal = (Action)destination.HIRC.Items[4].Item;
        CollectionAssert.AreEqual(new[] { pastedLocal.Id, pastedExternal.Id, 23u }, pastedEvent.ActionIds);
        Assert.AreEqual(0u, pastedLocal.TargetId);
        Assert.AreEqual(31u, pastedExternal.TargetId);
        Assert.AreEqual(1234u, pastedExternal.BankData.BankId);
    }

    [TestMethod]
    public void Paste_BusAndEffectSharingId_AreResolvedIndependently()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("PasteSharedId");
        var bus = WwiseBankFactory.CreateItem(HircType.AuxiliaryBus, 100);
        var effect = WwiseBankFactory.CreateItem(HircType.FxShareSet, 100);
        var sound = WwiseBankFactory.CreateSound(200, 77, StreamType.StreamTypeInner.Streaming, 0, overrideBusId: 100);
        var node = ((WwiserSound)sound.Item).NodeBaseParameters;
        node.FxParams.FxChunks.Add(new() { Id = 100, IsShareSet = true });
        bank.HIRC.Items.AddRange([bus, effect, sound]);
        var all = new WwiseHircSelection(bank, bank.HIRC.Items.Select(WwiseBankOperations.GetHircKey));
        var partial = new WwiseHircSelection(bank, [WwiseBankOperations.GetHircKey(effect), WwiseBankOperations.GetHircKey(sound)]);

        all.Paste(bank);
        var copy = ((WwiserSound)bank.HIRC.Items[5].Item).NodeBaseParameters;
        Assert.AreEqual(bank.HIRC.Items[3].Item.Id, copy.OverrideBusId);
        Assert.AreEqual(bank.HIRC.Items[4].Item.Id, copy.FxParams.FxChunks.Single().Id);
        Assert.AreNotEqual(copy.OverrideBusId, copy.FxParams.FxChunks.Single().Id);
        partial.Paste(bank);
        copy = ((WwiserSound)bank.HIRC.Items[7].Item).NodeBaseParameters;
        Assert.AreEqual(0u, copy.OverrideBusId);
        Assert.AreEqual(bank.HIRC.Items[6].Item.Id, copy.FxParams.FxChunks.Single().Id);
    }

    [TestMethod]
    public void EventTraversal_DistinguishesSharedIdsAcrossRegistries()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("EventTraversal");
        // The first entry for ID 10 is a bus. The event, its action and the segment use the same ID.
        var action = WwiseBankFactory.CreateAction(10, ActionTypeValue.Play, 10);
        bank.HIRC.Items.AddRange([
            WwiseBankFactory.CreateBus(10, 0),
            WwiseBankFactory.CreateEvent(10, 10),
            action,
            WwiseBankFactory.CreateMusicSegment(10, 2500),
            WwiseBankFactory.CreateBus(11, 10),
            WwiseBankFactory.CreateMusicTrack(11, 500)
        ]);
        Assert.IsTrue(WwiseBankOperations.SetDirectParent(bank, 11, 10));
        Assert.AreEqual(500u, WwisePackageSync.CollectReachableStreamIds(bank, 10).Single());
        Assert.AreEqual(2.5f, WwisePackageSync.EstimateEventDurationSeconds(bank, 10));

        ((Action)action.Item).IsBus = true;
        Assert.IsEmpty(WwisePackageSync.CollectReachableStreamIds(bank, 10));
        Assert.IsNull(WwisePackageSync.EstimateEventDurationSeconds(bank, 10));
    }

    [TestMethod]
    public void Paste_SourcePluginResolvesShareSetDespiteSameIdCustomEffect()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("SourceCollision");
        var custom = WwiseBankFactory.CreateItem(HircType.FxCustom, 10);
        var shared = WwiseBankFactory.CreateItem(HircType.FxShareSet, 10);
        var sound = WwiseBankFactory.CreateSound(20, 10, StreamType.StreamTypeInner.DataBnk, 0);
        ((FxCustom)custom.Item).Plugin.PluginId = 0x006A0003;
        ((FxShareSet)shared.Item).Plugin.PluginId = 0x00650002;
        ((WwiserSound)sound.Item).BankSourceData.Plugin.PluginId = 0x00650002;
        bank.HIRC.Items.AddRange([custom, shared, sound]);
        var selection = new WwiseHircSelection(bank, [WwiseBankOperations.GetHircKey(shared), WwiseBankOperations.GetHircKey(sound)]);
        var destination = WwiseBankFactory.CreateEmptyBank("Destination");
        var pasted = selection.Paste(destination);
        var copy = (WwiserSound)destination.HIRC.Items.Single(i => i.Item is WwiserSound).Item;
        Assert.AreEqual(pasted[WwiseBankOperations.GetHircKey(shared)].Id, copy.BankSourceData.MediaInformation.SourceId);
    }

    [TestMethod]
    public void Paste_RewritesSourcePluginAndExceptionsAndClearsOmittedAuxBus()
    {
        var source = WwiseBankFactory.CreateEmptyBank("PasteEffects");
        var fx = WwiseBankFactory.CreateItem(HircType.FxCustom, 10);
        var sound = WwiseBankFactory.CreateSound(20, 10, StreamType.StreamTypeInner.DataBnk, 0);
        var snd = (WwiserSound)sound.Item;
        snd.BankSourceData.Plugin.PluginId = 0x00650002;
        snd.NodeBaseParameters.AuxParams.HasAux = true;
        snd.NodeBaseParameters.AuxParams.AuxId = [40, 50, 0, 0];
        var action = WwiseBankFactory.CreateAction(30, ActionTypeValue.SetFX1, 20);
        var set = (SetFX)((Action)action.Item).ActionParams;
        set.FXId = 10;
        set.ExceptParams.Exceptions.AddRange([new() { Id = 20 }, new() { IsBus = true, Id = 40 }, new() { IsBus = true, Id = 50 }]);
        source.HIRC.Items.AddRange([fx, sound, action, WwiseBankFactory.CreateItem(HircType.AuxiliaryBus, 40)]);

        var selection = new WwiseHircSelection(source, source.HIRC.Items.Take(3).Select(WwiseBankOperations.GetHircKey));
        var destination = WwiseBankFactory.CreateEmptyBank("PasteEffectsDestination");
        selection.Paste(destination);
        var items = destination.HIRC.Items;
        var pastedSound = (WwiserSound)items[1].Item;
        Assert.AreEqual(items[0].Item.Id, pastedSound.BankSourceData.MediaInformation.SourceId);
        CollectionAssert.AreEqual(new uint[] { 0, 50, 0, 0 }, pastedSound.NodeBaseParameters.AuxParams.AuxId);
        var pastedSet = (SetFX)((Action)items[2].Item).ActionParams;
        Assert.AreEqual(items[0].Item.Id, pastedSet.FXId);
        CollectionAssert.AreEqual(new[] { pastedSound.Id, 50u }, pastedSet.ExceptParams.Exceptions.Select(ex => ex.Id).ToArray());
        Assert.AreEqual(3, set.ExceptParams.Exceptions.Count);
    }

    [TestMethod]
    public void Paste_UsesGraphFallbacksForEffectSlotsAndActionTargets()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("PasteFallbacks");
        var fx = WwiseBankFactory.CreateItem(HircType.FxCustom, 10);
        var bus = WwiseBankFactory.CreateItem(HircType.Bus, 20);
        var sound = WwiseBankFactory.CreateItem(HircType.Sound, 30);
        var action = WwiseBankFactory.CreateAction(40, ActionTypeValue.SetFX1, 20);
        // The inspector's ID pickers do not automatically change the ShareSet and IsBus flags.
        ((WwiserSound)sound.Item).NodeBaseParameters.FxParams.FxChunks.Add(new() { Id = 10, IsShareSet = true });
        var set = (SetFX)((Action)action.Item).ActionParams;
        set.FXId = 10;
        set.IsShared = true;
        bank.HIRC.Items.AddRange([fx, bus, sound, action]);

        var owners = new WwiseHircSelection(bank, [WwiseBankOperations.GetHircKey(sound), WwiseBankOperations.GetHircKey(action)]);
        var all = new WwiseHircSelection(bank, bank.HIRC.Items.Select(WwiseBankOperations.GetHircKey));
        owners.Paste(bank);
        var items = bank.HIRC.Items;
        Assert.AreEqual(0, ((WwiserSound)items[4].Item).NodeBaseParameters.FxParams.FxChunks.Count);
        var detached = (Action)items[5].Item;
        Assert.AreEqual(0u, detached.TargetId);
        Assert.AreEqual(0u, ((SetFX)detached.ActionParams).FXId);

        all.Paste(bank);
        Assert.AreEqual(items[6].Item.Id, ((WwiserSound)items[8].Item).NodeBaseParameters.FxParams.FxChunks.Single().Id);
        var linked = (Action)items[9].Item;
        Assert.AreEqual(items[7].Item.Id, linked.TargetId);
        Assert.AreEqual(items[6].Item.Id, ((SetFX)linked.ActionParams).FXId);
    }

    [TestMethod]
    public void Paste_ActionProperties_RemapsLocalLinksAndPreservesOrdinaryValues()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("ActionProperties");
        var action = WwiseBankFactory.CreateAction(10, ActionTypeValue.Stop, 99);
        var props = ((Action)action.Item).PropBundle;
        props.AddParameter(PropId.AttenuationID, InitialParamsV62.ParameterValue.FromRawUInt(20));
        props.AddParameter(PropId.DelayTime, InitialParamsV62.ParameterValue.FromRawUInt(20));
        props.AddParameter(PropId.AttachedPluginFXID, InitialParamsV62.ParameterValue.FromRawUInt(30));
        bank.HIRC.Items.AddRange([action, WwiseBankFactory.CreateItem(HircType.Attenuation, 20),
            WwiseBankFactory.CreateItem(HircType.FxCustom, 30)]);

        var all = new WwiseHircSelection(bank, bank.HIRC.Items.Select(WwiseBankOperations.GetHircKey));
        new WwiseHircSelection(bank, [WwiseBankOperations.GetHircKey(action)]).Paste(bank);
        var detached = ((Action)bank.HIRC.Items[3].Item).PropBundle;
        Assert.AreEqual(PropId.DelayTime, detached.ParameterIds.Single().PropValue);
        Assert.AreEqual(20u, detached.ParameterValues.Single().RawUInt);

        all.Paste(bank);
        var linked = ((Action)bank.HIRC.Items[4].Item).PropBundle;
        Assert.AreEqual(bank.HIRC.Items[5].Item.Id, linked.ParameterValues[0].RawUInt);
        Assert.AreEqual(20u, linked.ParameterValues[1].RawUInt);
        Assert.AreEqual(bank.HIRC.Items[6].Item.Id, linked.ParameterValues[2].RawUInt);
    }

    [TestMethod]
    public void CloneAndReId_DoNotRedirectBusExceptionsToSameIdAudioNodes()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("Collision");
        var bus = WwiseBankFactory.CreateItem(HircType.Bus, 100);
        var sound = WwiseBankFactory.CreateItem(HircType.Sound, 100);
        var action = WwiseBankFactory.CreateAction(200, ActionTypeValue.SetFX1, 100);
        var set = (SetFX)((Action)action.Item).ActionParams;
        set.ExceptParams.Exceptions.Add(new() { Id = 100, IsBus = true });
        bank.HIRC.Items.AddRange([bus, sound, action]);

        var clones = WwiseBankOperations.CloneItems(bank, 200, deepCloneSubtree: true);
        var clonedAction = (Action)clones.Single(i => i.Item is Action).Item;
        Assert.AreEqual(clones.Single(i => i.Item is WwiserSound).Item.Id, clonedAction.TargetId);
        Assert.AreEqual(100u, ((SetFX)clonedAction.ActionParams).ExceptParams.Exceptions.Single().Id);

        // The bus is now external. Only the audio node with ID 100 belongs to the bank being renumbered.
        bank.HIRC.Items.Remove(bus);
        WwiseBankOperations.ReIdBank(bank, new WwiseBankReIdOptions());
        Assert.AreNotEqual(100u, sound.Item.Id);
        Assert.AreEqual(sound.Item.Id, ((Action)action.Item).TargetId);
        Assert.AreEqual(100u, set.ExceptParams.Exceptions.Single().Id);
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
    [DataRow(MEGame.LE2)]
    [DataRow(MEGame.LE3)]
    public void EventPairing_RespectsBankOwnershipByPathAndId(MEGame game)
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("Owners.pcc", game);
        var a = WwisePackageSync.CreateNewBankExport(pkg, "BankA");
        var b = WwisePackageSync.CreateNewBankExport(pkg, "BankB");
        var draft = WwiseBankFactory.CreateEmptyBank("BankB");
        var (ev, _, _) = WwiseBankOperations.CreateSoundEventChain(draft, "Play_Test", 123, StreamType.StreamTypeInner.Streaming, 0);
        uint id = ev.Item.Id;
        var foreign = WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, a, "Play_Test", id);
        byte[] before = foreign.Data;
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, b, "AnotherName", id));

        var sibling = ExportCreator.CreateExport(pkg, "AtPath", "WwiseEvent", b.Parent, indexed: false);
        WwisePackageSync.WriteWwiseEventExport(sibling, a, 456, [], null);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, b, "AtPath", id));
        Assert.AreSame(a, WwisePackageSync.GetLinkedBankExport(sibling));

        var local = ExportCreator.CreateExport(pkg, "Local", "WwiseEvent", b.Parent, indexed: false);
        WwisePackageSync.WriteWwiseEventExport(local, b, id, [], null);
        Assert.AreSame(local, WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, b, "AnotherName", id));
        Assert.AreEqual(1, WwisePackageSync.SyncExistingEventExportsForBank(pkg, b, draft));
        CollectionAssert.AreEqual(before, foreign.Data);

        // A reference to a bank in another package is an owner too.
        var imported = a.GetProperty<ObjectProperty>("Parent").Value;
        Assert.IsTrue(imported < 0);
        if (game == MEGame.LE3)
        {
            var rel = local.GetProperty<StructProperty>("Relationships");
            rel.GetProp<ObjectProperty>("Bank").Value = imported;
            local.WriteProperty(rel);
        }
        else
        {
            var refs = local.GetProperty<ArrayProperty<StructProperty>>("References");
            refs.Single().GetProp<StructProperty>("Relationships").GetProp<ObjectProperty>("Bank").Value = imported;
            local.WriteProperty(refs);
        }
        Assert.AreEqual(0, WwisePackageSync.SyncExistingEventExportsForBank(pkg, b, draft));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, b, "Local", id));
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

    [TestMethod]
    public void CreateEventForTarget_AndVolumeLoopHelpers_RoundTripAndValidate()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("Wwise_MOD_TitleMusic");
        const uint sourceId = 0x11223344;
        var (playEv, _, sndContainer) = WwiseBankOperations.CreateSoundEventChain(
            bank, "Play_MOD_TitleMusic", sourceId, StreamType.StreamTypeInner.Streaming, 0, WwiseBankFactory.MasterAudioBusId);
        var snd = (WwiserSound)sndContainer.Item;

        WwiseBankOperations.SetNodeVolumeAndLoop(snd, volumeDb: -8.5f, loopIndefinitely: true);
        Assert.IsTrue(WwiseBankOperations.IsLoopingIndefinitely(snd));

        var (stopEv, stopAct) = WwiseBankOperations.CreateEventForTarget(
            bank, snd.Id, ActionTypeValue.Stop, "Stop_MOD_TitleMusic");
        Assert.AreEqual(WwiseHelper.GetId("Stop_MOD_TitleMusic"), stopEv.Item.Id);
        Assert.AreEqual(snd.Id, ((Action)stopAct.Item).TargetId);

        byte[] serialized = Serialize(bank);
        var roundTripped = Deserialize(serialized);
        CollectionAssert.AreEqual(serialized, Serialize(roundTripped));

        var rtSnd = roundTripped.HIRC.Items.Select(i => i.Item).OfType<WwiserSound>().Single();
        Assert.IsTrue(WwiseBankOperations.IsLoopingIndefinitely(rtSnd));

        // Disabling loop removes the Loop property cleanly
        WwiseBankOperations.SetNodeVolumeAndLoop(rtSnd, loopIndefinitely: false);
        Assert.IsFalse(WwiseBankOperations.IsLoopingIndefinitely(rtSnd));

        var issues = WwiseBankOperations.Validate(roundTripped);
        Assert.AreEqual(0, issues.Count(i => i.Severity == WwiseValidationSeverity.Error),
            string.Join("; ", issues.Select(i => i.Message)));
        Assert.AreNotEqual(playEv.Item.Id, stopEv.Item.Id);
    }

    [TestMethod]
    [DataRow(MEGame.LE2, 269564642u, 854066963u)]
    [DataRow(MEGame.LE3, 1024529440u, 684592653u)]
    public void DialogueRoutes_ReuseLocalBranchesWithoutGameFiles(MEGame game, uint root, uint tali)
    {
        var bank = WwiseBankFactory.CreateEmptyBank("test");
        bank.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(root));
        var used = WwiseBankOperations.ReservedDialogueIds(bank);
        var route = new WwiseDialogueRoute(game, false, "custom_voice");
        Assert.IsNull(route.LoadDonor(used));
        uint leaf = route.EnsureLeaf(bank, null, used);
        var again = new WwiseDialogueRoute(game, false, "CUSTOM_VOICE");
        Assert.AreEqual(leaf, again.EnsureLeaf(bank, null, used));
        Assert.AreEqual(3, bank.HIRC.Items.Count);
        var squad = new WwiseDialogueRoute(game, false, "Hench_Tali");
        Assert.AreEqual(tali, squad.SpeakerId);
        Assert.AreEqual(root, squad.RootId);
        Assert.AreEqual("hench_tali", WwiseDialogueRoute.SingleNpcTag(game, false, new HashSet<uint> { tali }));
        bank.HIRC.Items.Add(WwiseBankFactory.CreateActorMixer(tali, 1234));
        Assert.Throws<InvalidOperationException>(() => squad.EnsureLeaf(bank, null, used));

        var pair = WwiseBankOperations.AddDialogueLinePair(bank, 123, 456, parentId: leaf, volumeDb: -6);
        int count = bank.HIRC.Items.Count;
        Assert.Throws<InvalidOperationException>(() => WwiseBankOperations.AddDialogueLinePair(bank, 123, 457));
        Assert.AreEqual(count, bank.HIRC.Items.Count);
        var zero = WwiseBankOperations.AddDialogueLinePair(bank, 124, 458, templateSoundId: pair.MaleSound.Item.Id, volumeDb: 0);
        Assert.IsEmpty(((WwiserSound)zero.MaleSound.Item).NodeBaseParameters.InitialParams62.ParameterIds);
        Assert.AreEqual(-6f, ((WwiserSound)pair.MaleSound.Item).NodeBaseParameters.InitialParams62.ParameterValues.Single().Float);
    }

    [TestMethod]
    public void AddDialogueLinePair_NpcAndShepard_InheritsTemplateHierarchyAndFx()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("conv_test_bank");
        var mixer = WwiseBankFactory.CreateActorMixer(100);
        const uint helmetFxId = 7777;
        var fx = WwiseBankFactory.CreateItem(HircType.FxShareSet, helmetFxId);
        const uint externalDialogBus = 0x55AA1234;
        var templateSndItem = WwiseBankFactory.CreateSound(200, 9001, StreamType.StreamTypeInner.Streaming, 0, parentId: 100, overrideBusId: externalDialogBus);
        var templateSnd = (WwiserSound)templateSndItem.Item;
        templateSnd.NodeBaseParameters.FxParams.FxChunks.Add(new ME3Tweaks.Wwiser.Model.ParameterNode.FxChunk
        {
            FxIndex = 0,
            Id = helmetFxId,
            IsShareSet = true,
            IsRendered = false
        });
        ((ActorMixer)mixer.Item).Children.ChildrenValues.Add(200);
        bank.HIRC.Items.AddRange([mixer, fx, templateSndItem]);

        // 1. Non-Shepard (NPC) line: 1 shared source and 2 independent M/F paths
        var npc = WwiseBankOperations.AddDialogueLinePair(
            bank, tlkStringRef: 12345678, maleSourceId: 0xAA000001, femaleSourceId: 0, templateSoundId: 200);
        Assert.AreEqual(WwiseHelper.GetId("VO_12345678_m_Play"), npc.MaleEvent.Item.Id);
        Assert.AreEqual(WwiseHelper.GetId("VO_12345678_f_Play"), npc.FemaleEvent.Item.Id);
        Assert.AreNotEqual(npc.MaleSound.Item.Id, npc.FemaleSound.Item.Id);
        Assert.AreEqual(npc.FemaleSound.Item.Id, ((Action)npc.FemaleAction.Item).TargetId);
        Assert.AreEqual(0xAA000001u, ((WwiserSound)npc.FemaleSound.Item).BankSourceData.MediaInformation.SourceId);
        CollectionAssert.Contains(((ActorMixer)mixer.Item).Children.ChildrenValues, npc.FemaleSound.Item.Id);
        var npcSnd = (WwiserSound)npc.MaleSound.Item;
        Assert.AreEqual(0xAA000001u, npcSnd.BankSourceData.MediaInformation.SourceId);
        Assert.AreEqual(100u, npcSnd.NodeBaseParameters.DirectParentId, "Should inherit template ActorMixer.");
        Assert.AreEqual(externalDialogBus, npcSnd.NodeBaseParameters.OverrideBusId, "Should inherit template bus.");
        Assert.AreEqual(1, npcSnd.NodeBaseParameters.FxParams.FxChunks.Count, "Should inherit template FX chunks.");
        Assert.AreEqual(helmetFxId, npcSnd.NodeBaseParameters.FxParams.FxChunks[0].Id);
        CollectionAssert.Contains(((ActorMixer)mixer.Item).Children.ChildrenValues, npcSnd.Id);

        // 2. Shepard line: 2 distinct Sounds (M + F) + 2 M/F Events
        var shep = WwiseBankOperations.AddDialogueLinePair(
            bank, tlkStringRef: 87654321, maleSourceId: 0xBB000001, femaleSourceId: 0xBB000002, templateSoundId: 200);
        Assert.IsNotNull(shep.FemaleSound);
        Assert.AreNotSame(shep.MaleSound, shep.FemaleSound, "Shepard lines must create separate Male and Female Sound nodes.");
        var shepM = (WwiserSound)shep.MaleSound.Item;
        var shepF = (WwiserSound)shep.FemaleSound.Item;
        Assert.AreEqual(0xBB000001u, shepM.BankSourceData.MediaInformation.SourceId);
        Assert.AreEqual(0xBB000002u, shepF.BankSourceData.MediaInformation.SourceId);
        Assert.AreEqual(100u, shepM.NodeBaseParameters.DirectParentId);
        Assert.AreEqual(100u, shepF.NodeBaseParameters.DirectParentId);
        Assert.AreEqual(helmetFxId, shepF.NodeBaseParameters.FxParams.FxChunks[0].Id);

        // Round-trip & validate
        byte[] bytes = Serialize(bank);
        var rt = Deserialize(bytes);
        CollectionAssert.AreEqual(bytes, Serialize(rt));
        var issues = WwiseBankOperations.Validate(rt);
        Assert.AreEqual(0, issues.Count(i => i.Severity == WwiseValidationSeverity.Error),
            string.Join("; ", issues.Select(i => i.Message)));
    }

    [TestMethod]
    public void ReIdBank_AndApplyToPackage_LE3_RemapsAllInternalIdsAndPreservesExternalBuses()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestReIdLE3.pcc", MEGame.LE3);
        var bankExport = WwisePackageSync.CreateNewBankExport(pkg, "Wwise_Donor_Bank");
        var bank = WwiseBankFactory.CreateEmptyBank("Wwise_Donor_Bank");
        bank.STID = new ME3Tweaks.Wwiser.Model.StringMappingChunk
        {
            StringType = ME3Tweaks.Wwiser.Model.AKBKStringType.Bank,
            StringCount = 1,
            BankIdToFilename =
            [
                new ME3Tweaks.Wwiser.Model.BankHashHeader(bank.BKHD.SoundBankId, "Wwise_Donor_Bank")
            ]
        };

        const uint externalBusId = 0x0B05B055; // External Init.bnk bus (must be preserved)
        const uint internalFxId = 4444;        // Internal FxShareSet (must be remapped)
        const uint embeddedId = 0xE0000001;
        const uint streamId = 0x57000001;
        byte[] testWem = EncodeTestWem();

        var mixer = WwiseBankFactory.CreateActorMixer(100);
        ((ActorMixer)mixer.Item).NodeBaseParameters.OverrideBusId = externalBusId;
        var fx = WwiseBankFactory.CreateItem(HircType.FxShareSet, internalFxId);
        bank.HIRC.Items.AddRange([mixer, fx]);

        WwiseBankOperations.AddOrReplaceEmbeddedWem(bank, embeddedId, testWem);
        var (embEv, _, embSndItem) = WwiseBankOperations.CreateSoundEventChain(
            bank, "Play_Donor_Embedded", embeddedId, StreamType.StreamTypeInner.DataBnk, (uint)testWem.Length);
        WwiseBankOperations.SetDirectParent(bank, embSndItem.Item.Id, 100);

        var (strEv, _, strSndItem) = WwiseBankOperations.CreateSoundEventChain(
            bank, "Play_Donor_Stream", streamId, StreamType.StreamTypeInner.Streaming, 0);
        WwiseBankOperations.SetDirectParent(bank, strSndItem.Item.Id, 100);
        ((WwiserSound)strSndItem.Item).NodeBaseParameters.FxParams.FxChunks.Add(new ME3Tweaks.Wwiser.Model.ParameterNode.FxChunk
        {
            FxIndex = 0,
            Id = internalFxId,
            IsShareSet = true
        });

        var oldHircIds = bank.HIRC.Items.Select(i => i.Item.Id).ToHashSet();
        uint oldEmbEvId = embEv.Item.Id;
        uint oldStrEvId = strEv.Item.Id;
        uint oldStrSndId = strSndItem.Item.Id;

        // Write paired UE exports before Re-ID
        var streamExp = WwisePackageSync.CreateWwiseStreamExport(pkg, bankExport, "Donor_Stream_Wav", streamId, testWem);
        var embEvExp = WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, bankExport, "Play_Donor_Embedded", oldEmbEvId, []);
        var strEvExp = WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, bankExport, "Play_Donor_Stream", oldStrEvId, [streamExp], 0.25f);

        // Execute Re-ID with renamed events & stream
        var eventOverrides = new Dictionary<uint, uint>
        {
            [oldEmbEvId] = WwiseHelper.GetId("Play_MOD_Embedded"),
            [oldStrEvId] = WwiseHelper.GetId("Play_MOD_Stream")
        };
        var result = WwiseBankOperations.ReIdBank(bank, new WwiseBankReIdOptions
        {
            NewBankName = "Wwise_MOD_Reused",
            EventIdOverrides = eventOverrides
        });

        // Write bank & apply Re-ID to package exports
        var bin = bankExport.GetBinaryData<UnrealWwiseBank>();
        bin.Bank = bank;
        bankExport.WriteBinary(bin);

        var (evUpdated, stUpdated) = WwisePackageSync.ApplyBankReIdToPackage(
            pkg, bankExport, bank, result, "Wwise_MOD_Reused",
            new Dictionary<uint, string>
            {
                [oldEmbEvId] = "Play_MOD_Embedded",
                [oldStrEvId] = "Play_MOD_Stream"
            },
            new Dictionary<uint, string> { [streamId] = "MOD_Stream_Wav" });

        Assert.AreEqual(2, evUpdated);
        Assert.AreEqual(1, stUpdated);

        // Verify Bank renamed & ID updated
        uint expectedBankId = WwiseHelper.GetId("Wwise_MOD_Reused");
        Assert.AreEqual("Wwise_MOD_Reused", bankExport.ObjectName.Instanced);
        Assert.AreEqual(unchecked((int)expectedBankId), bankExport.GetProperty<IntProperty>("Id")?.Value);
        Assert.AreEqual(expectedBankId, bank.BKHD.SoundBankId);
        Assert.AreEqual(expectedBankId, bank.STID.BankIdToFilename[0].BankId);
        Assert.AreEqual("Wwise_MOD_Reused", bank.STID.BankIdToFilename[0].FileName);

        // Verify every internal HIRC ID changed, external bus preserved, internal FX remapped
        var newHircIds = bank.HIRC.Items.Select(i => i.Item.Id).ToHashSet();
        Assert.AreEqual(oldHircIds.Count, newHircIds.Count);
        Assert.IsFalse(oldHircIds.Overlaps(newHircIds), "All internal HIRC IDs should be fresh.");

        var newMixer = bank.HIRC.Items.Select(i => i.Item).OfType<ActorMixer>().Single();
        Assert.AreEqual(externalBusId, newMixer.NodeBaseParameters.OverrideBusId, "External Init.bnk bus ID must be preserved.");

        uint newFxId = result.HircIdMap[internalFxId];
        var newStrSnd = (WwiserSound)WwiseBankOperations.FindItem(bank, result.HircIdMap[oldStrSndId]).Item;
        Assert.AreEqual(newFxId, newStrSnd.NodeBaseParameters.FxParams.FxChunks[0].Id, "Internal FX ID must be remapped.");

        // Verify embedded WEM ID & streaming SourceId remapped
        uint newEmbeddedId = result.EmbeddedMediaIdMap[embeddedId];
        uint newStreamId = result.StreamSourceIdMap[streamId];
        Assert.AreNotEqual(embeddedId, newEmbeddedId);
        Assert.AreNotEqual(streamId, newStreamId);
        Assert.AreEqual(newEmbeddedId, bank.EmbeddedFiles.Single().Id);
        Assert.AreEqual("MOD_Stream_Wav", streamExp.ObjectName.Instanced);
        Assert.AreEqual(unchecked((int)newStreamId), streamExp.GetProperty<IntProperty>("Id")?.Value);

        // Verify paired WwiseEvent exports renamed, hashed, and still linked to stream
        Assert.AreEqual("Play_MOD_Embedded", embEvExp.ObjectName.Instanced);
        Assert.AreEqual("Play_MOD_Stream", strEvExp.ObjectName.Instanced);
        uint expectedStrEvId = WwiseHelper.GetId("Play_MOD_Stream");
        Assert.AreEqual(unchecked((int)expectedStrEvId), strEvExp.GetProperty<IntProperty>("Id")?.Value);
        var strEvBin = strEvExp.GetBinaryData<WwiseEvent>();
        CollectionAssert.AreEqual(new[] { streamExp.UIndex }, strEvBin.Links[0].WwiseStreams);

        // Verify round-trip & validation
        byte[] bytes = Serialize(bank);
        CollectionAssert.AreEqual(bytes, Serialize(Deserialize(bytes)));
        var issues = WwiseBankOperations.Validate(bank);
        Assert.AreEqual(0, issues.Count(i => i.Severity == WwiseValidationSeverity.Error),
            string.Join("; ", issues.Select(i => i.Message)));
    }

    [TestMethod]
    public void ReIdBank_AndApplyToPackage_LE2_UpdatesStreamBankNameAndEventReferences()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestReIdLE2.pcc", MEGame.LE2);
        var bankExport = WwisePackageSync.CreateNewBankExport(pkg, "le2_donor_conv");
        var bank = WwiseBankFactory.CreateEmptyBank("le2_donor_conv");

        const uint streamId = 0x22000001;
        byte[] testWem = EncodeTestWem();
        var (ev, _, _) = WwiseBankOperations.CreateSoundEventChain(
            bank, "VO_100001_m_Play", streamId, StreamType.StreamTypeInner.Streaming, 0);
        uint oldEvId = ev.Item.Id;

        var streamExp = WwisePackageSync.CreateWwiseStreamExport(pkg, bankExport, "en_us_npc_le2_donor_conv_00100001_m_wav", streamId, testWem);
        Assert.AreEqual("le2_donor_conv", streamExp.GetProperty<NameProperty>("BankName")?.Value.Instanced);
        var evExp = WwisePackageSync.CreateOrUpdateWwiseEventExport(
            pkg, bankExport, "VO_100001_m_Play", oldEvId, [streamExp], isLocalised: true);
        Assert.IsTrue(evExp.GetProperty<BoolProperty>("IsLocalised")?.Value);

        var result = WwiseBankOperations.ReIdBank(bank, new WwiseBankReIdOptions
        {
            NewBankName = "le2_mod_conv"
        });
        var (evCount, stCount) = WwisePackageSync.ApplyBankReIdToPackage(pkg, bankExport, bank, result, "le2_mod_conv");

        Assert.AreEqual(1, evCount);
        Assert.AreEqual(1, stCount);
        Assert.AreEqual("le2_mod_conv", bankExport.ObjectName.Instanced);
        Assert.AreEqual("le2_mod_conv", streamExp.GetProperty<NameProperty>("BankName")?.Value.Instanced);
        Assert.AreEqual(unchecked((int)result.StreamSourceIdMap[streamId]), streamExp.GetProperty<IntProperty>("Id")?.Value);
        Assert.AreEqual(result.HircIdMap[oldEvId], evExp.GetBinaryData<WwiseEvent>().WwiseEventID);
        Assert.IsTrue(evExp.GetProperty<BoolProperty>("IsLocalised")?.Value);
    }

    [TestMethod]
    public void ApplyBankReIdToPackage_BankReIdedAgainSince_KeepsEventLinkedToStream()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestReIdTwice.pcc", MEGame.LE3);
        var bankExport = WwisePackageSync.CreateNewBankExport(pkg, "First");
        var bank = WwiseBankFactory.CreateEmptyBank("First");
        const uint streamId = 0x23000001;
        var (ev, _, _) = WwiseBankOperations.CreateSoundEventChain(bank, "Play_Test", streamId, StreamType.StreamTypeInner.Streaming, 0);
        var streamExp = WwisePackageSync.CreateWwiseStreamExport(pkg, bankExport, "Test", streamId, EncodeTestWem());
        var evExp = WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, bankExport, "Play_Test", ev.Item.Id, [streamExp]);

        var first = WwiseBankOperations.ReIdBank(bank, new WwiseBankReIdOptions { NewBankName = "Second" });
        var second = WwiseBankOperations.ReIdBank(bank, new WwiseBankReIdOptions { NewBankName = "Third", ReIdHircObjects = false });

        WwisePackageSync.ApplyBankReIdToPackage(pkg, bankExport, bank, first, "Second", laterReIds: [second]);
        CollectionAssert.AreEqual(new[] { streamExp.UIndex }, evExp.GetBinaryData<WwiseEvent>().Links[0].WwiseStreams);
        WwisePackageSync.ApplyBankReIdToPackage(pkg, bankExport, bank, second, "Third");

        CollectionAssert.AreEqual(new[] { streamExp.UIndex }, evExp.GetBinaryData<WwiseEvent>().Links[0].WwiseStreams);
        uint finalStreamId = WwiseBankReIdResult.MapStreamSourceId(streamId, [first, second]);
        Assert.AreEqual(unchecked((int)finalStreamId), streamExp.GetProperty<IntProperty>("Id")?.Value);
        Assert.AreEqual(finalStreamId, WwisePackageSync.CollectReachableStreamIds(bank, first.HircIdMap[WwiseHelper.GetId("Play_Test")]).Single());
    }

    [TestMethod]
    public void ReplaceWwiseStreamAudio_PreservesId_ForBothPccAndAfcStreams()
    {
        byte[] wemA = EncodeTestWem();
        byte[] wemB = EncodeTestWem(freqHz: 660);

        // 1. PCC-stored stream replacement
        using (var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestReplacePcc.pcc", MEGame.LE3))
        {
            var bankExport = WwisePackageSync.CreateNewBankExport(pkg, "Wwise_RepPcc");
            const uint sid = 0x51525354;
            var streamExp = WwisePackageSync.CreateWwiseStreamExport(pkg, bankExport, "Stream_Pcc", sid, wemA);
            WwisePackageSync.ReplaceWwiseStreamAudio(streamExp, wemB, afcName: null);

            Assert.AreEqual(unchecked((int)sid), streamExp.GetProperty<IntProperty>("Id")?.Value);
            var bin = streamExp.GetBinaryData<WwiseStream>();
            Assert.IsTrue(bin.IsPCCStored);
            CollectionAssert.AreEqual(wemB, bin.EmbeddedData);
        }

        // 2. External AFC stream replacement
        string dir = Path.Combine(Path.GetTempPath(), "LEXWwiseReplaceTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var pkg = MEPackageHandler.CreateAndOpenPackage(Path.Combine(dir, "ReplaceAfc.pcc"), MEGame.LE3, forceLoadFromDisk: true);
            var bankExport = WwisePackageSync.CreateNewBankExport(pkg, "Wwise_RepAfc");
            const uint sid = 0x61626364;
            var streamExp = WwisePackageSync.CreateWwiseStreamExport(pkg, bankExport, "Stream_Afc", sid, wemA, "ModCustomAfc");
            WwisePackageSync.ReplaceWwiseStreamAudio(streamExp, wemB, afcName: "ModCustomAfc");

            Assert.AreEqual(unchecked((int)sid), streamExp.GetProperty<IntProperty>("Id")?.Value);
            Assert.AreEqual("ModCustomAfc", streamExp.GetProperty<NameProperty>("Filename")?.Value.Instanced);
            var bin = streamExp.GetBinaryData<WwiseStream>();
            Assert.IsFalse(bin.IsPCCStored);
            Assert.AreEqual(wemA.Length, bin.DataOffset);
            Assert.AreEqual(wemB.Length, bin.DataSize);
            byte[] afcBytes = File.ReadAllBytes(Path.Combine(dir, "ModCustomAfc.afc"));
            CollectionAssert.AreEqual(wemB, afcBytes.Skip(bin.DataOffset).Take(bin.DataSize).ToArray());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void FindDialogueStreamParent_FindsExistingIntPackageInLE3Conversation()
    {
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("TestConvParent.pcc", MEGame.LE3);
        var convPkg = ExportCreator.CreatePackageExport(pkg, "nor_conv_d");
        var audioPkg = ExportCreator.CreatePackageExport(pkg, "Audio", convPkg);
        var intPkg = ExportCreator.CreatePackageExport(pkg, "Int", audioPkg);
        var bankExport = WwisePackageSync.CreateNewBankExport(pkg, "nor_conv", audioPkg.InstancedFullPath);

        var detected = WwisePackageSync.FindDialogueStreamParent(pkg, bankExport);
        Assert.AreSame(intPkg, detected);
    }

    [TestMethod]
    public void SourcePluginFx_ValidateDoesNotWarnAndReIdRemapsSourceId()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("Wwise_SilenceTest");
        const uint fxId = 85731884;
        var fxItem = WwiseBankFactory.CreateItem(HircType.FxCustom, fxId);
        ((FxCustom)fxItem.Item).Plugin.PluginId = 0x00650002; // Wwise Silence (Source Plugin)
        bank.HIRC.Items.Add(fxItem);

        var (evItem, _, sndItem) = WwiseBankOperations.CreateSoundEventChain(
            bank, "Play_Silence", fxId, StreamType.StreamTypeInner.DataBnk, 0);
        var snd = (WwiserSound)sndItem.Item;
        snd.BankSourceData.Plugin.PluginId = 0x00650002;
        uint oldSndId = snd.Id;

        Assert.IsTrue(WwiseBankOperations.IsSourcePlugin(snd.BankSourceData));
        Assert.AreEqual("Wwise Silence", WwiseBankOperations.GetKnownPluginName(snd.BankSourceData.Plugin));

        var issues = WwiseBankOperations.Validate(bank, runSerializationCheck: false);
        Assert.AreEqual(0, issues.Count(i => i.Severity >= WwiseValidationSeverity.Warning),
            string.Join("; ", issues.Select(i => i.Message)));

        var reid = WwiseBankOperations.ReIdBank(bank, new WwiseBankReIdOptions
        {
            NewBankName = "Wwise_SilenceTest_Renamed"
        });

        Assert.IsTrue(reid.HircIdMap.TryGetValue(fxId, out uint newFxId));
        Assert.AreNotEqual(fxId, newFxId);
        Assert.AreEqual(0, reid.StreamSourceIdMap.Count, "Source Plugin SourceId must not be treated as a streaming WEM.");
        var remappedSnd = (WwiserSound)WwiseBankOperations.FindItem(bank, reid.HircIdMap[oldSndId]).Item;
        Assert.AreEqual(newFxId, remappedSnd.BankSourceData.MediaInformation.SourceId,
            "Sound Source Plugin SourceId must be remapped to the new FxCustom HIRC ID.");
    }

    [TestMethod]
    public void CrossNamespaceSharedId_AuxiliaryBusAndFxShareSet_ValidatesCleanlyAndDisambiguatesOperations()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("Init");
        const uint masterBusId = 100;
        const uint sharedId = 120926382;

        var masterBus = WwiseBankFactory.CreateItem(HircType.Bus, masterBusId);
        var auxBus = WwiseBankFactory.CreateItem(HircType.AuxiliaryBus, sharedId);
        ((Bus)auxBus.Item).OverrideBusId = masterBusId;
        ((Bus)auxBus.Item).FxParams.FxChunks.Add(new ME3Tweaks.Wwiser.Model.ParameterNode.FxChunk
        {
            FxIndex = 0,
            Id = sharedId,
            IsShareSet = true
        });
        var fxShareSet = WwiseBankFactory.CreateItem(HircType.FxShareSet, sharedId);
        bank.HIRC.Items.AddRange([masterBus, auxBus, fxShareSet]);

        var busKey = new WwiseHircKey(sharedId, WwiseHircNamespace.Bus);
        var fxKey = new WwiseHircKey(sharedId, WwiseHircNamespace.FxShareSet);

        // Distinct Wwise namespaces sharing a 32-bit FNV-1 ID (as in LE3 Init.bnk) must validate with zero errors.
        var issues = WwiseBankOperations.Validate(bank, runSerializationCheck: false);
        Assert.AreEqual(0, issues.Count(i => i.Severity == WwiseValidationSeverity.Error),
            string.Join("; ", issues.Select(i => i.Message)));

        Assert.AreSame(auxBus, WwiseBankOperations.FindItem(bank, busKey));
        Assert.AreSame(fxShareSet, WwiseBankOperations.FindItem(bank, fxKey));

        // Duplicate ID within the SAME namespace (Bus + AuxiliaryBus) must still report an error.
        var dupBus = WwiseBankFactory.CreateItem(HircType.Bus, sharedId);
        bank.HIRC.Items.Add(dupBus);
        var dupIssues = WwiseBankOperations.Validate(bank, runSerializationCheck: false);
        Assert.IsTrue(dupIssues.Any(i => i.Severity == WwiseValidationSeverity.Error && i.ObjectKey == busKey),
            "Same-namespace duplicate ID must still be flagged as a validation error.");
        bank.HIRC.Items.Remove(dupBus);

        // Deleting only the FxShareSet key must leave the AuxiliaryBus intact and clean up its FX slot.
        int removed = WwiseBankOperations.DeleteItems(bank, [fxKey]);
        Assert.AreEqual(1, removed);
        Assert.IsNotNull(WwiseBankOperations.FindItem(bank, busKey), "AuxiliaryBus should survive deletion of same-ID FxShareSet.");
        Assert.IsNull(WwiseBankOperations.FindItem(bank, fxKey));
        Assert.AreEqual(0, ((Bus)auxBus.Item).FxParams.FxChunks.Count, "Dangling FX slot referencing deleted FxShareSet should be cleaned up.");
    }

    [TestMethod]
    public void PluginParamRegistry_ThroughBankSerialization_RoundTripsTypedAndThirdPartyPlugins()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("Wwise_PluginTest");
        var eqItem = WwiseBankFactory.CreateItem(HircType.FxShareSet, 7001);
        var eqFx = (FxShareSet)eqItem.Item;
        eqFx.Plugin.PluginId = 0x00690003; // Wwise Parametric EQ
        eqFx.PluginParameters.PluginParams = new ME3Tweaks.Wwiser.Model.Plugins.ParametricEqPluginParams
        {
            OutputLevel = 4.5f,
            ProcessLfe = false
        };

        var futzItem = WwiseBankFactory.CreateItem(HircType.FxShareSet, 7002);
        var futzFx = (FxShareSet)futzItem.Item;
        futzFx.Plugin.PluginId = 0x006E1003; // McDSP FutzBox (now strongly typed!)
        futzFx.PluginParameters.PluginParams = new ME3Tweaks.Wwiser.Model.Plugins.McDspFutzBoxPluginParams
        {
            SimEnable = true,
            SimType = 18,
            OutputGain = 5f
        };

        var unkItem = WwiseBankFactory.CreateItem(HircType.FxShareSet, 7003);
        var unkFx = (FxShareSet)unkItem.Item;
        unkFx.Plugin.PluginId = 0x00820003; // Wwise Time Stretch (no typed parser -> EmptyPluginParams fallback)
        byte[] rawUnk = [0x42, 0x01, 0x02, 0x99];
        unkFx.PluginParameters.PluginParams = new ME3Tweaks.Wwiser.Model.Plugins.EmptyPluginParams { Data = rawUnk };

        bank.HIRC.Items.AddRange([eqItem, futzItem, unkItem]);

        byte[] bytes = Serialize(bank);
        var rt = Deserialize(bytes);
        CollectionAssert.AreEqual(bytes, Serialize(rt));

        var rtEq = (FxShareSet)WwiseBankOperations.FindItem(rt, 7001, WwiseHircNamespace.FxShareSet).Item;
        Assert.IsInstanceOfType(rtEq.PluginParameters.PluginParams, typeof(ME3Tweaks.Wwiser.Model.Plugins.ParametricEqPluginParams));
        var typedEq = (ME3Tweaks.Wwiser.Model.Plugins.ParametricEqPluginParams)rtEq.PluginParameters.PluginParams;
        Assert.AreEqual(4.5f, typedEq.OutputLevel, 1e-5f);
        Assert.IsFalse(typedEq.ProcessLfe);
        Assert.AreEqual("Wwise Parametric EQ", WwiseBankOperations.GetKnownPluginName(rtEq.Plugin));

        var rtFutz = (FxShareSet)WwiseBankOperations.FindItem(rt, 7002, WwiseHircNamespace.FxShareSet).Item;
        Assert.IsInstanceOfType(rtFutz.PluginParameters.PluginParams, typeof(ME3Tweaks.Wwiser.Model.Plugins.McDspFutzBoxPluginParams));
        var typedFutz = (ME3Tweaks.Wwiser.Model.Plugins.McDspFutzBoxPluginParams)rtFutz.PluginParameters.PluginParams;
        Assert.IsTrue(typedFutz.SimEnable);
        Assert.AreEqual(18, typedFutz.SimType);
        Assert.AreEqual(5f, typedFutz.OutputGain, 1e-5f);
        Assert.AreEqual("McDSP FutzBox", WwiseBankOperations.GetKnownPluginName(rtFutz.Plugin));

        var rtUnk = (FxShareSet)WwiseBankOperations.FindItem(rt, 7003, WwiseHircNamespace.FxShareSet).Item;
        Assert.IsInstanceOfType(rtUnk.PluginParameters.PluginParams, typeof(ME3Tweaks.Wwiser.Model.Plugins.EmptyPluginParams));
        CollectionAssert.AreEqual(rawUnk, ((ME3Tweaks.Wwiser.Model.Plugins.EmptyPluginParams)rtUnk.PluginParameters.PluginParams).Data);
    }

    [TestMethod]
    public void DeleteItems_CleansAuxParamsSetFxExceptParamsAndAttenuationRefs()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("Wwise_DeleteCleanupTest");
        var auxBus = WwiseBankFactory.CreateItem(HircType.AuxiliaryBus, 8001);
        var att = WwiseBankFactory.CreateItem(HircType.Attenuation, 8002);
        var fx = WwiseBankFactory.CreateItem(HircType.FxShareSet, 8003);

        var snd = WwiseBankFactory.CreateSound(8010, 8003, StreamType.StreamTypeInner.DataBnk, 0);
        var sndItem = (ME3Tweaks.Wwiser.Model.Hierarchy.Sound)snd.Item;
        sndItem.BankSourceData.Plugin.PluginId = 0x00650002; // Source plugin
        sndItem.NodeBaseParameters.AuxParams.HasAux = true;
        sndItem.NodeBaseParameters.AuxParams.AuxId[0] = 8001;
        sndItem.NodeBaseParameters.PositioningChunk.AttenuationId = 8002;
        sndItem.NodeBaseParameters.InitialParams62.AddParameter(
            ME3Tweaks.Wwiser.Model.ParameterNode.PropId.AttenuationID,
            ME3Tweaks.Wwiser.Model.ParameterNode.InitialParamsV62.ParameterValue.FromRawUInt(8002));
        sndItem.NodeBaseParameters.InitialParams62.AddParameter(
            ME3Tweaks.Wwiser.Model.ParameterNode.PropId.AttachedPluginFXID,
            ME3Tweaks.Wwiser.Model.ParameterNode.InitialParamsV62.ParameterValue.FromRawUInt(8003));

        var act = WwiseBankFactory.CreateAction(8020, ActionTypeValue.SetFX1, 8010);
        var setFx = (ME3Tweaks.Wwiser.Model.Action.SetFX)((ME3Tweaks.Wwiser.Model.Hierarchy.Action)act.Item).ActionParams;
        setFx.FXId = 8003;
        setFx.IsShared = true;
        setFx.ExceptParams.Exceptions.Add(new ME3Tweaks.Wwiser.Model.Action.ElementException { Id = 8001, IsBus = true });

        bank.HIRC.Items.AddRange([auxBus, att, fx, snd, act]);

        int removed = WwiseBankOperations.DeleteItems(bank, [
            new WwiseHircKey(8001, WwiseHircNamespace.Bus),
            new WwiseHircKey(8002, WwiseHircNamespace.Attenuation),
            new WwiseHircKey(8003, WwiseHircNamespace.FxShareSet)
        ]);
        Assert.AreEqual(3, removed);
        Assert.AreEqual(0u, sndItem.NodeBaseParameters.AuxParams.AuxId[0]);
        Assert.AreEqual(0u, sndItem.NodeBaseParameters.PositioningChunk.AttenuationId);
        Assert.AreEqual(0, sndItem.NodeBaseParameters.InitialParams62.ParameterIds.Count);
        Assert.AreEqual(0u, sndItem.BankSourceData.MediaInformation.SourceId);
        Assert.AreEqual(0u, setFx.FXId);
        Assert.AreEqual(0, setFx.ExceptParams.Exceptions.Count);
    }

    private static byte[] Serialize(WwiserBank bank)
    {
        using var ms = new MemoryStream();
        WwiseBankSerializer.Serialize(bank, ms);
        return ms.ToArray();
    }

    private static WwiserBank Deserialize(byte[] data)
    {
        using var ms = new MemoryStream(data, false);
        return WwiseBankParser.Deserialize(ms);
    }

    [TestMethod]
    public void Prefetch_PreservesHeaderAndRoundsUpToCompleteAudioPackets()
    {
        byte[] wem = EncodeTestWem();
        int pos = 94 + BitConverter.ToInt32(wem, 64);
        for (int i = 0; i < 2; i++) pos += 2 + BitConverter.ToUInt16(wem, pos);
        var minimum = WwiseMedia.CreatePrefetch(wem, 1);
        CollectionAssert.AreEqual(wem[..pos], minimum);
        Assert.IsTrue(WwiseMedia.IsPreload(minimum));
        Assert.AreEqual(pos, WwiseMedia.CreatePrefetch(wem, pos).Length);
        Assert.AreEqual(pos + 2 + BitConverter.ToUInt16(wem, pos), WwiseMedia.CreatePrefetch(wem, pos + 1).Length);
        CollectionAssert.AreEqual(wem, WwiseMedia.CreatePrefetch(wem, int.MaxValue));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => WwiseMedia.CreatePrefetch(wem, 0));
        Assert.ThrowsExactly<InvalidDataException>(() => WwiseMedia.CreatePrefetch(minimum, 1));
        Assert.ThrowsExactly<InvalidDataException>(() => WwiseMedia.CreatePrefetch(wem[..^1], 1));
        wem[64] ^= 1;
        Assert.ThrowsExactly<InvalidDataException>(() => WwiseMedia.CreatePrefetch(wem, 1));
    }

    [TestMethod]
    [DataRow(MEGame.LE3, "SFXPower_BioticCharge", "Wwise_Power_Tech_Overload", 615702073u)]
    [DataRow(MEGame.LE2, "BioP_BchLmL", "Wwise_Jacob_Loy_Cinedesign", 337593597u)]
    public void Prefetch_VanillaReferencesAndStandaloneEditGuards(MEGame game, string file, string name, uint id)
    {
        string path = Path.Combine(GlobalTest.GetTestMiniGamePath(game), "BioGame", "CookedPCConsole", file + ".pcc");
        using var pkg = MEPackageHandler.OpenMEPackage(path, forceLoadFromDisk: true);
        var export = pkg.Exports.Single(e => e.ClassName == "WwiseBank" && e.ObjectName == name);
        var bank = export.GetBinaryData<UnrealWwiseBank>().Bank;
        var prefix = bank.EmbeddedFiles.Single(f => f.Id == id).Data;
        var sources = bank.HIRC.Items.SelectMany(i => WwiseBankOperations.GetMediaSources(i.Item))
            .Where(s => s.MediaInformation.SourceId == id).ToList();
        Assert.AreEqual(game == MEGame.LE3 ? 3 : 1, sources.Count);
        Assert.IsTrue(sources.All(s => s.StreamType.Value == StreamType.StreamTypeInner.PrefetchStreaming &&
            s.MediaInformation.Flags == 0 && s.MediaInformation.InMemoryMediaSize == prefix.Length));
        var stream = WwisePackageSync.FindWwiseStreamExport(pkg, id);
        Assert.AreEqual(game == MEGame.LE2, stream == null);
        var issues = WwiseBankOperations.Validate(bank, checkPrefetchStream: (sid, bytes, size) =>
            WwisePackageSync.CheckPrefetchStream(sid, bytes, size, WwisePackageSync.FindWwiseStreamExport(pkg, sid)));
        Assert.IsEmpty(issues.Where(i => i.Severity == WwiseValidationSeverity.Error), string.Join("\n", issues));
        var wem = EncodeTestWem();
        Assert.IsFalse(WwiseBankOperations.RemoveEmbeddedWem(bank, id));
        Assert.ThrowsExactly<InvalidOperationException>(() => WwiseBankOperations.AddOrReplaceEmbeddedWem(bank, id, wem));
        Assert.ThrowsExactly<InvalidOperationException>(() => WwiseAudio.ReplaceEmbedded(export, id, wem));
        if (stream == null) return;
        Assert.AreEqual(1733, prefix.Length);
        Assert.AreEqual(7308, stream.GetBinaryData<WwiseStream>().DataSize);
        Assert.ThrowsExactly<InvalidOperationException>(() => WwisePackageSync.ReplaceWwiseStreamAudio(stream, wem));
        Assert.ThrowsExactly<InvalidOperationException>(() => WwiseAudio.ReplaceStream(stream, wem));
        WwiseBankOperations.SetPrefetch(bank, id, wem, prefix.Length);
        Assert.IsTrue(sources.All(s => s.MediaInformation.InMemoryMediaSize == wem.Length));
        CollectionAssert.AreEqual(wem, bank.EmbeddedFiles.Single(f => f.Id == id).Data);
        Assert.AreEqual(WwiseValidationSeverity.Error, WwisePackageSync.CheckPrefetchStream(id, wem, wem.Length, stream).Severity);
    }

    [TestMethod]
    public void Prefetch_ValidationAndReIdRespectSharedAndExternalSources()
    {
        const uint id = 123;
        var bank = WwiseBankFactory.CreateEmptyBank("Prefetch");
        var (_, _, sound) = WwiseBankOperations.CreateSoundEventChain(bank, "Play_Test", id, StreamType.StreamTypeInner.PrefetchStreaming, 0);
        var media = ((WwiserSound)sound.Item).BankSourceData.MediaInformation;
        media.Flags = MediaInformation.MediaInformationFlags.IsLanguageSpecific;
        bank.HIRC.Items.Add(WwiseBankFactory.CreateMusicTrack(456, id, StreamType.StreamTypeInner.PrefetchStreaming));
        bool Invalid() => WwiseBankOperations.Validate(bank).Any(i => i.Severity == WwiseValidationSeverity.Error);
        Assert.IsTrue(Invalid(), "Missing bank prefix");
        var wem = EncodeTestWem();
        WwiseBankOperations.SetPrefetch(bank, id, wem, 1);
        Assert.AreEqual(MediaInformation.MediaInformationFlags.IsLanguageSpecific, media.Flags);
        Assert.IsFalse(Invalid());
        media.InMemoryMediaSize++;
        Assert.IsTrue(Invalid(), "Inconsistent shared size");
        WwiseBankOperations.FixAllEmbeddedMediaSizes(bank);
        var prefix = bank.EmbeddedFiles.Single().Data;
        bank.EmbeddedFiles.Single().Data = prefix[..^1];
        WwiseBankOperations.FixAllEmbeddedMediaSizes(bank);
        Assert.IsTrue(Invalid(), "Cut in the middle of a packet");
        WwiseBankOperations.SetPrefetch(bank, id, wem, 1);
        foreach (var options in new[]
        {
            new WwiseBankReIdOptions { LocalStreamIds = new HashSet<uint>() },
            new WwiseBankReIdOptions { ReIdEmbeddedMedia = false },
            new WwiseBankReIdOptions { ReIdStreamingSources = false }
        })
        {
            WwiseBankOperations.ReIdBank(bank, options);
            Assert.AreEqual(id, bank.EmbeddedFiles.Single().Id);
            Assert.IsTrue(WwiseBankOperations.IsPrefetch(bank, id));
        }
        var result = WwiseBankOperations.ReIdBank(bank, new WwiseBankReIdOptions());
        uint mapped = result.StreamSourceIdMap[id];
        Assert.AreEqual(mapped, bank.EmbeddedFiles.Single().Id);
        Assert.AreEqual(mapped, bank.HIRC.Items.Select(i => i.Item).OfType<MusicTrack>().Single().Playlist.Single().SourceId);
        Assert.IsFalse(Invalid());
    }

    [TestMethod]
    public void StopEvents_LinkTheirStreamsButHaveNoDuration()
    {
        const uint id = 123;
        var bank = WwiseBankFactory.CreateEmptyBank("Stop");
        var wem = EncodeTestWem();
        var (play, _, sound) = WwiseBankOperations.CreateSoundEventChain(bank, "Play_Test", id, StreamType.StreamTypeInner.DataBnk, 0);
        WwiseBankOperations.AddOrReplaceEmbeddedWem(bank, id, wem);
        uint stop = WwiseBankOperations.CreateEventForTarget(bank, sound.Item.Id, ActionTypeValue.Stop, "Stop_Test").Item1.Item.Id;
        Assert.IsNotNull(WwisePackageSync.EstimateEventDurationSeconds(bank, play.Item.Id));
        Assert.IsNull(WwisePackageSync.EstimateEventDurationSeconds(bank, stop));

        ((WwiserSound)sound.Item).BankSourceData.StreamType.Value = StreamType.StreamTypeInner.Streaming;
        Assert.AreEqual(id, WwisePackageSync.CollectReachableStreamIds(bank, play.Item.Id, playedOnly: true).Single());
        Assert.AreEqual(id, WwisePackageSync.CollectReachableStreamIds(bank, stop).Single());
        Assert.IsEmpty(WwisePackageSync.CollectReachableStreamIds(bank, stop, playedOnly: true));
    }

    [TestMethod]
    [DataRow(MEGame.LE2)]
    [DataRow(MEGame.LE3)]
    public void SyncAffectedStreams_KeepsExistingLinksAndGivesLoopsNoDuration(MEGame game)
    {
        const uint id = 123;
        using var pkg = MEPackageHandler.CreateMemoryEmptyPackage("AffectedSync.pcc", game);
        var bankExport = WwisePackageSync.CreateNewBankExport(pkg, "Affected");
        var bank = WwiseBankFactory.CreateEmptyBank("Affected");
        var (ev, _, sound) = WwiseBankOperations.CreateSoundEventChain(bank, "Play_Test", id, StreamType.StreamTypeInner.Streaming, 0);
        // Encoding targets LE3, and the bytes don't matter here.
        var wem = EncodeTestWem();
        var played = WwisePackageSync.CreateWwiseStreamExport(pkg, bankExport, "Played", id, wem);
        var extra = WwisePackageSync.CreateWwiseStreamExport(pkg, bankExport, "Extra", 456, wem);
        var export = WwisePackageSync.CreateOrUpdateWwiseEventExport(pkg, bankExport, "Play_Test", ev.Item.Id, [extra]);

        int[] Links() => WwisePackageSync.GetLinkedStreams(export).Select(s => s.UIndex).ToArray();
        WwisePackageSync.SyncExistingEventExportsForBank(pkg, bankExport, bank, new HashSet<uint> { id });
        CollectionAssert.AreEqual(new[] { extra.UIndex, played.UIndex }, Links());
        Assert.AreEqual(game == MEGame.LE3, export.GetProperty<FloatProperty>("DurationSeconds") != null);

        WwiseBankOperations.SetNodeVolumeAndLoop((WwiserSound)sound.Item, loopIndefinitely: true);
        WwisePackageSync.SyncExistingEventExportsForBank(pkg, bankExport, bank, new HashSet<uint> { id });
        CollectionAssert.AreEqual(new[] { extra.UIndex, played.UIndex }, Links());
        Assert.IsNull(export.GetProperty<FloatProperty>("DurationSeconds"));
    }

    [TestMethod]
    public void Prefetch_PasteIntoAnotherBankStaysValid()
    {
        const uint id = 123;
        var source = WwiseBankFactory.CreateEmptyBank("Source");
        var wem = EncodeTestWem();
        source.HIRC.Items.Add(WwiseBankFactory.CreateSound(1, id, StreamType.StreamTypeInner.PrefetchStreaming, 0));
        source.HIRC.Items.Add(WwiseBankFactory.CreateMusicTrack(2, id, StreamType.StreamTypeInner.PrefetchStreaming));

        void Paste(WwiserBank destination, byte[] expected, StreamType.StreamTypeInner type)
        {
            new WwiseHircSelection(source, source.HIRC.Items.Select(WwiseBankOperations.GetHircKey)).Paste(destination);
            var errors = WwiseBankOperations.Validate(destination).Where(i => i.Severity == WwiseValidationSeverity.Error).ToList();
            Assert.IsEmpty(errors, string.Join("\n", errors));
            CollectionAssert.AreEqual(expected, destination.EmbeddedFiles.Single().Data);
            Assert.IsTrue(destination.HIRC.Items.SelectMany(i => WwiseBankOperations.GetMediaSources(i.Item)).All(s =>
                s.StreamType.Value == type && s.MediaInformation.InMemoryMediaSize == expected.Length));
        }

        // A short clip can fit in its prefetch completely, which must not make it ordinary embedded audio.
        foreach (int target in new[] { 1, int.MaxValue })
        {
            WwiseBankOperations.SetPrefetch(source, id, wem, target);
            var prefix = source.EmbeddedFiles.Single().Data;
            var destination = WwiseBankFactory.CreateEmptyBank("Destination");
            Paste(destination, prefix, StreamType.StreamTypeInner.PrefetchStreaming);
            Paste(destination, prefix, StreamType.StreamTypeInner.PrefetchStreaming);

            var embedded = WwiseBankFactory.CreateEmptyBank("Embedded");
            embedded.HIRC.Items.Add(WwiseBankFactory.CreateSound(1, id, StreamType.StreamTypeInner.DataBnk, 0));
            WwiseBankOperations.AddOrReplaceEmbeddedWem(embedded, id, wem);
            Paste(embedded, wem, StreamType.StreamTypeInner.DataBnk);
        }
    }

    [TestMethod]
    public void ReplaceStreamsFromFolder_SkipsPrefetchedStreamsAndReplacesTheRest()
    {
        var folder = Directory.CreateTempSubdirectory("LEX_BulkReplace_");
        try
        {
            using var pkg = MEPackageHandler.CreateMemoryEmptyPackage(Path.Combine(folder.FullName, "Bulk.pcc"), MEGame.LE3);
            byte[] original = EncodeTestWem(), replacement = EncodeTestWem(880);
            var export = WwisePackageSync.CreateNewBankExport(pkg, "Bulk");
            var binary = export.GetBinaryData<UnrealWwiseBank>();
            binary.Bank.HIRC.Items.Add(WwiseBankFactory.CreateSound(1, 101, StreamType.StreamTypeInner.PrefetchStreaming, 0));
            WwiseBankOperations.SetPrefetch(binary.Bank, 101, original, 1);
            export.WriteBinary(binary);
            var paired = WwisePackageSync.CreateWwiseStreamExport(pkg, export, "Paired", 101, original);
            var plain = WwisePackageSync.CreateWwiseStreamExport(pkg, export, "Plain", 102, original);
            foreach (var stream in new[] { paired, plain })
                File.WriteAllBytes(Path.Combine(folder.FullName, stream.ObjectName.Instanced + ".wem"), replacement);

            CollectionAssert.AreEqual(new[] { paired.ObjectName.Instanced }, WwiseAudio.ReplaceStreamsFromFolder(pkg, folder.FullName));
            CollectionAssert.AreEqual(original, paired.GetBinaryData<WwiseStream>().ReadRaw());
            CollectionAssert.AreEqual(replacement, plain.GetBinaryData<WwiseStream>().ReadRaw());
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [TestMethod]
    public void ReplaceEmbedded_ME3PrefetchIsStillReplaceable()
    {
        string folder = Path.Combine(GlobalTest.GetTestMiniGamePath(MEGame.ME3), "BioGame", "CookedPCConsole");
        foreach (string path in Directory.EnumerateFiles(folder, "*.pcc"))
        {
            using var pkg = MEPackageHandler.OpenMEPackage(path, forceLoadFromDisk: true);
            foreach (var export in pkg.Exports.Where(e => e.ClassName == "WwiseBank" && !e.IsDefaultObject))
            {
                var binary = export.GetBinaryData<UnrealWwiseBank>();
                var source = (binary.Bank?.HIRC?.Items ?? []).SelectMany(i => WwiseBankOperations.GetMediaSources(i.Item))
                    .FirstOrDefault(s => !WwiseBankOperations.IsSourcePlugin(s) && binary.Bank.EmbeddedFiles.Any(f =>
                        f.Id == s.MediaInformation.SourceId && !WwiseMedia.IsPreload(f.Data)));
                if (source == null) continue;

                uint id = source.MediaInformation.SourceId;
                source.StreamType.Value = StreamType.StreamTypeInner.PrefetchStreaming;
                export.WriteBinary(binary);
                byte[] replacement = (byte[])binary.Bank.EmbeddedFiles.Single(f => f.Id == id).Data.Clone();
                replacement[^1] ^= 1;
                WwiseAudio.ReplaceEmbedded(export, id, replacement);
                var saved = export.GetBinaryData<UnrealWwiseBank>().Bank;
                Assert.IsTrue(WwiseBankOperations.IsPrefetch(saved, id));
                CollectionAssert.AreEqual(replacement, saved.EmbeddedFiles.Single(f => f.Id == id).Data);
                return;
            }
        }
        Assert.Inconclusive("No ME3 test package has an embedded recording.");
    }

    [TestMethod]
    public void CreateMusicSegment_UsesCanonicalWwiseEntryAndExitCueIds()
    {
        Assert.AreEqual(WwiseHelper.GetId("Entry Cue"), WwiseBankFactory.EntryCueMarkerId);
        Assert.AreEqual(WwiseHelper.GetId("Exit Cue"), WwiseBankFactory.ExitCueMarkerId);
        Assert.AreEqual(43573010u, WwiseBankFactory.EntryCueMarkerId);
        Assert.AreEqual(1539036744u, WwiseBankFactory.ExitCueMarkerId);

        var bank = WwiseBankFactory.CreateEmptyBank("MusicCueTest");
        var segContainer = WwiseBankFactory.CreateMusicSegment(100, 12500.0);
        bank.HIRC.Items.Add(segContainer);

        var roundTripped = Deserialize(Serialize(bank));
        var seg = (MusicSegment)roundTripped.HIRC.Items.Single().Item;
        Assert.AreEqual(2, seg.Markers.Count);
        Assert.AreEqual(WwiseBankFactory.EntryCueMarkerId, seg.Markers[0].Id);
        Assert.AreEqual(0.0, seg.Markers[0].Position, 1e-6);
        Assert.AreEqual("", seg.Markers[0].Name);
        Assert.AreEqual(WwiseBankFactory.ExitCueMarkerId, seg.Markers[1].Id);
        Assert.AreEqual(12500.0, seg.Markers[1].Position, 1e-6);
        Assert.AreEqual("", seg.Markers[1].Name);
        Assert.IsTrue(WwiseBankOperations.HasStandardEntryAndExitCues(seg));
        Assert.IsFalse(WwiseBankOperations.Validate(roundTripped).Any(i => i.Severity >= WwiseValidationSeverity.Warning));
    }

    [TestMethod]
    public void MusicSegmentCueOperations_KeepEntryFirstAndExitLast_AndValidateRanges()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("MusicCueOps");
        var segContainer = WwiseBankFactory.CreateMusicSegment(200, 20000.0);
        var seg = (MusicSegment)segContainer.Item;
        bank.HIRC.Items.Add(segContainer);

        // Adding custom cues out of order keeps them sorted chronologically between Entry [0] and Exit [^1],
        // and round-tripping preserves non-empty custom cue names and hashes.
        WwiseBankOperations.SetMusicSegmentEntryCue(seg, 1500.0);
        WwiseBankOperations.SetMusicSegmentExitCue(seg, 18500.0);
        var bridge = WwiseBankOperations.AddMusicSegmentCustomCue(seg, 9000.0, "Bridge");
        var verse = WwiseBankOperations.AddMusicSegmentCustomCue(seg, 4000.0, "Verse");
        Assert.AreEqual(4, seg.Markers.Count);
        Assert.AreEqual(WwiseBankFactory.EntryCueMarkerId, seg.Markers[0].Id);
        Assert.AreEqual(1500.0, seg.Markers[0].Position, 1e-6);
        Assert.AreSame(verse, seg.Markers[1]);
        Assert.AreEqual(WwiseHelper.GetId("Verse"), seg.Markers[1].Id);
        Assert.AreSame(bridge, seg.Markers[2]);
        Assert.AreEqual(WwiseHelper.GetId("Bridge"), seg.Markers[2].Id);
        Assert.AreEqual(WwiseBankFactory.ExitCueMarkerId, seg.Markers[3].Id);
        Assert.AreEqual(18500.0, seg.Markers[3].Position, 1e-6);
        Assert.IsFalse(WwiseBankOperations.Validate(bank).Any(i => i.Severity >= WwiseValidationSeverity.Warning));

        var roundTripped = (MusicSegment)Deserialize(Serialize(bank)).HIRC.Items.Single().Item;
        CollectionAssert.AreEqual(new[] { "", "Verse", "Bridge", "" }, roundTripped.Markers.Select(m => m.Name).ToArray());
        CollectionAssert.AreEqual(new[] { 1500.0, 4000.0, 9000.0, 18500.0 }, roundTripped.Markers.Select(m => m.Position).ToArray());

        // ReIdBank must not rewrite MusicSegment cue marker IDs (they are cue name hashes, not HIRC object IDs).
        WwiseBankOperations.ReIdBank(bank, new WwiseBankReIdOptions { ReIdHircObjects = true });
        Assert.AreEqual(WwiseBankFactory.EntryCueMarkerId, seg.Markers[0].Id);
        Assert.AreEqual(WwiseHelper.GetId("Verse"), seg.Markers[1].Id);
        Assert.AreEqual(WwiseHelper.GetId("Bridge"), seg.Markers[2].Id);
        Assert.AreEqual(WwiseBankFactory.ExitCueMarkerId, seg.Markers[3].Id);

        // Non-finite positions and reserved Entry/Exit cue names or IDs are rejected by cue setters.
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => WwiseBankOperations.SetMusicSegmentEntryCue(seg, double.NaN));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => WwiseBankOperations.SetMusicSegmentExitCue(seg, double.PositiveInfinity));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => WwiseBankOperations.AddMusicSegmentCustomCue(seg, double.NegativeInfinity, "Bad"));
        Assert.ThrowsExactly<ArgumentException>(() => WwiseBankOperations.AddMusicSegmentCustomCue(seg, 5000.0, "Entry Cue"));
        Assert.ThrowsExactly<ArgumentException>(() => WwiseBankOperations.AddMusicSegmentCustomCue(seg, 5000.0, "Exit Cue"));
        Assert.ThrowsExactly<ArgumentException>(() => WwiseBankOperations.AddMusicSegmentCustomCue(seg, 5000.0, "Custom", WwiseBankFactory.ExitCueMarkerId));

        // Invalid/negative Duration, out-of-order custom cues, and trailing non-finite custom cues are all reported by Validate.
        seg.Duration = -10.0;
        Assert.IsTrue(WwiseBankOperations.Validate(bank).Any(i =>
            i.Severity == WwiseValidationSeverity.Warning && i.Message.Contains("invalid Duration")));
        seg.Duration = 20000.0;

        seg.Markers =
        [
            new MusicMarker { Id = WwiseBankFactory.EntryCueMarkerId, Position = 0.0, Name = "" },
            new MusicMarker { Id = WwiseHelper.GetId("Late"), Position = 9000.0, Name = "Late" },
            new MusicMarker { Id = WwiseHelper.GetId("Early"), Position = 3000.0, Name = "Early" },
            new MusicMarker { Id = WwiseHelper.GetId("BadPos"), Position = double.NaN, Name = "BadPos" },
            new MusicMarker { Id = WwiseBankFactory.ExitCueMarkerId, Position = 18000.0, Name = "" }
        ];
        var orderAndNanIssues = WwiseBankOperations.Validate(bank);
        Assert.IsTrue(orderAndNanIssues.Any(i => i.Severity == WwiseValidationSeverity.Warning && i.Message.Contains("chronological order")));
        Assert.IsTrue(orderAndNanIssues.Any(i => i.Severity == WwiseValidationSeverity.Warning && i.Message.Contains("non-finite position")));
        Assert.IsFalse(WwiseBankOperations.AreCustomCuesChronological(seg));
        Assert.IsTrue(WwiseBankOperations.NormalizeMusicSegmentCues(seg));
        CollectionAssert.AreEqual(new[] { "", "Early", "Late", "BadPos", "" }, seg.Markers.Select(m => m.Name).ToArray());

        // Non-finite custom cue before a finite custom cue is also detected and sorted last by NormalizeMusicSegmentCues.
        seg.Markers =
        [
            new MusicMarker { Id = WwiseBankFactory.EntryCueMarkerId, Position = 0.0, Name = "" },
            new MusicMarker { Id = WwiseHelper.GetId("BadPos"), Position = double.NaN, Name = "BadPos" },
            new MusicMarker { Id = WwiseHelper.GetId("Ok"), Position = 5000.0, Name = "Ok" },
            new MusicMarker { Id = WwiseBankFactory.ExitCueMarkerId, Position = 18000.0, Name = "" }
        ];
        Assert.IsTrue(WwiseBankOperations.NormalizeMusicSegmentCues(seg));
        CollectionAssert.AreEqual(new[] { "", "Ok", "BadPos", "" }, seg.Markers.Select(m => m.Name).ToArray());

        // Non-finite Entry Cue is sanitized by NormalizeMusicSegmentCues even when Entry/Exit IDs are standard.
        seg.Markers =
        [
            new MusicMarker { Id = WwiseBankFactory.EntryCueMarkerId, Position = double.NaN, Name = "" },
            new MusicMarker { Id = WwiseBankFactory.ExitCueMarkerId, Position = 18000.0, Name = "" }
        ];
        Assert.IsTrue(WwiseBankOperations.NormalizeMusicSegmentCues(seg));
        Assert.AreEqual(0.0, seg.Markers[0].Position, 1e-6);

        // Negative Entry Cue, Exit < Entry, Exit > Duration, and NaN positions trigger warnings.
        WwiseBankOperations.SetMusicSegmentEntryCue(seg, -50.0);
        Assert.IsTrue(WwiseBankOperations.Validate(bank).Any(i =>
            i.Severity == WwiseValidationSeverity.Warning && i.Message.Contains("is negative")));
        WwiseBankOperations.SetMusicSegmentEntryCue(seg, 1500.0);
        WwiseBankOperations.SetMusicSegmentExitCue(seg, 25000.0);
        Assert.IsTrue(WwiseBankOperations.Validate(bank).Any(i =>
            i.Severity == WwiseValidationSeverity.Warning && i.Message.Contains("exceeds Segment Duration")));
        WwiseBankOperations.SetMusicSegmentExitCue(seg, 1000.0);
        Assert.IsTrue(WwiseBankOperations.Validate(bank).Any(i =>
            i.Severity == WwiseValidationSeverity.Warning && i.Message.Contains("before Entry Cue")));
        seg.Markers[0].Position = double.NaN;
        Assert.IsTrue(WwiseBankOperations.Validate(bank).Any(i =>
            i.Severity == WwiseValidationSeverity.Warning && i.Message.Contains("not a finite number")));

        // Duplicate reserved Entry/Exit markers inside [1..^1] are detected and stripped on normalize.
        seg.Markers =
        [
            new MusicMarker { Id = WwiseBankFactory.EntryCueMarkerId, Position = 0.0, Name = "" },
            new MusicMarker { Id = WwiseBankFactory.ExitCueMarkerId, Position = 5000.0, Name = "" },
            new MusicMarker { Id = WwiseBankFactory.ExitCueMarkerId, Position = 19000.0, Name = "" }
        ];
        Assert.IsFalse(WwiseBankOperations.HasStandardEntryAndExitCues(seg));
        Assert.IsTrue(WwiseBankOperations.Validate(bank).Any(i =>
            i.Severity == WwiseValidationSeverity.Warning && i.Message.Contains("duplicate reserved cue IDs")));
        Assert.IsTrue(WwiseBankOperations.NormalizeMusicSegmentCues(seg));
        Assert.AreEqual(2, seg.Markers.Count);
        Assert.AreEqual(19000.0, seg.Markers[1].Position, 1e-6);

        // Empty and single-marker lists normalize cleanly.
        seg.Markers.Clear();
        Assert.IsNull(WwiseBankOperations.GetMusicSegmentEntryCue(seg));
        Assert.IsNull(WwiseBankOperations.GetMusicSegmentExitCue(seg));
        Assert.IsTrue(WwiseBankOperations.NormalizeMusicSegmentCues(seg));
        Assert.AreEqual(2, seg.Markers.Count);
        Assert.AreEqual(0.0, seg.Markers[0].Position, 1e-6);
        Assert.AreEqual(20000.0, seg.Markers[1].Position, 1e-6);

        // Legacy LEX-created markers ("EntryCue"/"ExitCue" without spaces) and misordered markers normalize cleanly.
        seg.Markers =
        [
            new MusicMarker { Id = WwiseHelper.GetId("EntryCue"), Position = 500.0, Name = "" },
            new MusicMarker { Id = WwiseHelper.GetId("ExitCue"), Position = 19000.0, Name = "" },
            new MusicMarker { Id = WwiseHelper.GetId("Chorus"), Position = 8000.0, Name = "Chorus" }
        ];
        Assert.IsFalse(WwiseBankOperations.HasStandardEntryAndExitCues(seg));
        Assert.AreEqual(500.0, WwiseBankOperations.GetMusicSegmentEntryCue(seg));
        Assert.AreEqual(19000.0, WwiseBankOperations.GetMusicSegmentExitCue(seg));
        Assert.IsTrue(WwiseBankOperations.Validate(bank).Any(i =>
            i.Severity == WwiseValidationSeverity.Warning && i.Message.Contains("Entry Cue")));

        Assert.IsTrue(WwiseBankOperations.NormalizeMusicSegmentCues(seg));
        Assert.IsTrue(WwiseBankOperations.HasStandardEntryAndExitCues(seg));
        Assert.AreEqual(3, seg.Markers.Count);
        Assert.AreEqual(500.0, seg.Markers[0].Position, 1e-6);
        Assert.AreEqual("Chorus", seg.Markers[1].Name);
        Assert.AreEqual(19000.0, seg.Markers[2].Position, 1e-6);
        Assert.IsFalse(WwiseBankOperations.NormalizeMusicSegmentCues(seg));
        Assert.IsFalse(WwiseBankOperations.Validate(bank).Any(i => i.Severity >= WwiseValidationSeverity.Warning));

        // Pre-v126 (OT ME2/ME3) MusicSegments with RawFallbackData must not emit false-positive cue warnings.
        var otBank = WwiseBankFactory.CreateEmptyBank("OTMusic", version: 56);
        otBank.HIRC.Items.Add(WwiseBankFactory.Wrap(new MusicSegment { Id = 201, RawFallbackData = [1, 2, 3, 4] }));
        Assert.IsFalse(WwiseBankOperations.Validate(otBank, runSerializationCheck: false)
            .Any(i => i.Severity >= WwiseValidationSeverity.Warning));
    }

    [TestMethod]
    public void AddOrReplaceEmbeddedWem_UpdatesOnlyMatchingEmbeddedMusicTrackClips()
    {
        var bank = WwiseBankFactory.CreateEmptyBank("EmbeddedMusicDuration");
        var embeddedTrack = WwiseBankFactory.CreateMusicTrack(300, 999, StreamType.StreamTypeInner.DataBnk, 0, durationMs: 5000.0);
        var streamTrack = WwiseBankFactory.CreateMusicTrack(301, 999, StreamType.StreamTypeInner.Streaming, 0, durationMs: 7000.0);
        var pluginTrack = WwiseBankFactory.CreateMusicTrack(302, 999, StreamType.StreamTypeInner.DataBnk, 0, durationMs: 8000.0);
        ((MusicTrack)pluginTrack.Item).Sources[0].Plugin.PluginId = 0x00650002; // Wwise Silence (Source Plugin)
        bank.HIRC.Items.AddRange([embeddedTrack, streamTrack, pluginTrack]);

        // Unparseable WEM bytes safely return 0 updates without throwing.
        Assert.AreEqual(0, WwiseBankOperations.SyncMusicTrackClipDurations(bank, 999, [1, 2, 3, 4]));

        byte[] wem = EncodeTestWem();
        double expectedMs = WwiseMedia.GetAudioInfo(wem).GetLength().TotalMilliseconds;
        WwiseBankOperations.AddOrReplaceEmbeddedWem(bank, 999, wem);

        Assert.AreEqual(expectedMs, ((MusicTrack)embeddedTrack.Item).Playlist.Single().SrcDuration, 0.01);
        Assert.AreEqual((uint)wem.Length, ((MusicTrack)embeddedTrack.Item).Sources.Single().MediaInformation.InMemoryMediaSize);
        Assert.AreEqual(7000.0, ((MusicTrack)streamTrack.Item).Playlist.Single().SrcDuration, 0.01);
        Assert.AreEqual(8000.0, ((MusicTrack)pluginTrack.Item).Playlist.Single().SrcDuration, 0.01);
    }

    /// <summary>Encodes a short sine tone as an LE3 WEM.</summary>
    private static byte[] EncodeTestWem(double freqHz = 440)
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
                    w.Write((short)(Math.Sin(i * 2 * Math.PI * freqHz / rate) * 8000));
            }
            return WwiseConversion.EncodeAsync(MEGame.LE3, wav, rate).GetAwaiter().GetResult();
        }
        finally
        {
            File.Delete(wav);
        }
    }
}
