using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;
using ME3Tweaks.Wwiser.Model.ParameterNode;
using ME3Tweaks.Wwiser.Model.Plugins;
using ME3Tweaks.Wwiser.Model.RTPC;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LegendaryExplorerCore.Tests;

[TestClass]
public class WwiseFxChainTests
{
    private const uint Eq = 0x00690003, Compressor = 0x006C0003, Convolution = 0x007F0003, FutzBox = 0x006E1003, Delay = 0x006A0003;
    private const uint Mixer = 10, Sound = 20;

    // A mixer with the given slots (ShareSets 100 + slot) and a Sound under it that inherits them
    private static ME3Tweaks.Wwiser.WwiseBank Bank(params uint[] plugins)
    {
        var bank = WwiseBankFactory.CreateEmptyBank("fx");
        var mixer = WwiseBankFactory.CreateItem(HircType.ActorMixer, Mixer);
        var fx = ((IHasNode)mixer.Item).NodeBaseParameters.FxParams;
        fx.IsOverrideParentFx = true;
        bank.HIRC.Items.Add(mixer);
        for (int i = 0; i < plugins.Length; i++)
        {
            var shareSet = WwiseBankFactory.CreateItem(HircType.FxShareSet, 100 + (uint)i);
            var item = (FxBase)shareSet.Item;
            item.Plugin.PluginId = plugins[i];
            item.PluginParameters.PluginParams = PluginParamRegistry.CreateDefault(plugins[i]);
            bank.HIRC.Items.Add(shareSet);
            fx.FxChunks.Add(new FxChunk { Id = 100 + (uint)i, FxIndex = (byte)i, IsShareSet = true });
        }
        fx.NumFx = (byte)plugins.Length;
        bank.HIRC.Items.Add(WwiseBankFactory.CreateItem(HircType.Sound, Sound, Mixer));
        return bank;
    }

    private static NodeBaseParameters Node(ME3Tweaks.Wwiser.WwiseBank bank, uint id) =>
        ((IHasNode)WwiseBankOperations.FindItem(bank, id, HircType.ActorMixer).Item).NodeBaseParameters;

    [TestMethod]
    public void Sound_InheritsItsMixersSlotsInOrder()
    {
        var bank = Bank(Eq, Compressor);
        var chain = WwiseFxChain.Resolve(bank, Sound, MEGame.LE2);
        Assert.IsInstanceOfType<ParametricEqPluginParams>(chain.Effects[0]);
        Assert.IsInstanceOfType<CompressorPluginParams>(chain.Effects[1]);
        CollectionAssert.AreEqual(new[] { "Wwise Parametric EQ", "Wwise Compressor" }, chain.Names.ToArray());
        Assert.AreEqual(0, chain.Notes.Count);

        // A copy: editing the bank afterwards leaves it alone
        ((ParametricEqPluginParams)((FxBase)WwiseBankOperations.FindItem(bank, 100, HircType.FxShareSet).Item).PluginParameters.PluginParams).OutputLevel = 9;
        Assert.AreEqual(0, ((ParametricEqPluginParams)chain.Effects[0]).OutputLevel);

        // Overriding with no slots plays dry; a parentless node's own slots play without overriding
        var sound = ((IHasNode)WwiseBankOperations.FindItem(bank, Sound, HircType.Sound).Item).NodeBaseParameters;
        sound.FxParams.IsOverrideParentFx = true;
        Assert.AreEqual(0, WwiseFxChain.Resolve(bank, Sound, MEGame.LE2).Effects.Count);
        Node(bank, Mixer).FxParams.IsOverrideParentFx = false;
        Assert.AreEqual(2, WwiseFxChain.Resolve(bank, Mixer, MEGame.LE2).Effects.Count);
    }

    [TestMethod]
    public void BypassedSlots_AreLeftOut()
    {
        var bank = Bank(Eq, Compressor);
        var mixer = Node(bank, Mixer);
        mixer.FxParams.BitsFxBypass = 0b10;
        CollectionAssert.AreEqual(new[] { "Wwise Parametric EQ" }, WwiseFxChain.Resolve(bank, Sound, MEGame.LE2).Names.ToArray());
        mixer.FxParams.BitsFxBypass = 0x10;
        var all = WwiseFxChain.Resolve(bank, Sound, MEGame.LE2);
        Assert.AreEqual(0, all.Effects.Count + all.Notes.Count);

        // Bypass the game drives, as on the dialogue roots' helmet effects, is left out and said
        mixer.FxParams.BitsFxBypass = 0;
        mixer.Rtpc.Rtpcs.Add(new Rtpc { ParamId = new ParameterId { ParamId = ParameterId.RtpcParameterId.BypassFX0 } });
        var driven = WwiseFxChain.Resolve(bank, Sound, MEGame.LE2);
        CollectionAssert.AreEqual(new[] { "Wwise Compressor" }, driven.Names.ToArray());
        CollectionAssert.AreEqual(new[] { "Slot 0 is bypassed by a game parameter" }, driven.Notes.ToArray());

        mixer.FxParams.FxChunks[1].IsRendered = true;
        CollectionAssert.Contains(WwiseFxChain.Resolve(bank, Sound, MEGame.LE2).Notes.ToArray(), "Slot 1 is rendered into the media");
    }

    [TestMethod]
    public void PluginsTheGameLacksOrWithoutPorts_AreNamed()
    {
        var bank = Bank(FutzBox, Convolution);
        var le2 = WwiseFxChain.Resolve(bank, Sound, MEGame.LE2);
        Assert.AreEqual(0, le2.Effects.Count);
        CollectionAssert.AreEqual(new[] { "Slot 0: McDSP FutzBox is not in LE2", "Slot 1: Wwise Convolution Reverb is not in LE2" }, le2.Notes.ToArray());
        var le3 = WwiseFxChain.Resolve(bank, Sound, MEGame.LE3);
        CollectionAssert.AreEqual(new[] { "McDSP FutzBox" }, le3.Names.ToArray());
        CollectionAssert.AreEqual(new[] { "Slot 1: Wwise Convolution Reverb has no preview" }, le3.Notes.ToArray());
    }

    [TestMethod]
    public void EffectsOutsideTheBank_AreNamed()
    {
        var bank = Bank(Eq);
        Node(bank, Mixer).FxParams.FxChunks[0].Id = 555;
        CollectionAssert.AreEqual(new[] { "Slot 0 uses 555 from another bank" }, WwiseFxChain.Resolve(bank, Sound, MEGame.LE2).Notes.ToArray());

        bank.HIRC.Items.RemoveAll(i => i.Item.Id == Mixer);
        var orphan = WwiseFxChain.Resolve(bank, Sound, MEGame.LE2);
        Assert.AreEqual(0, orphan.Effects.Count);
        CollectionAssert.AreEqual(new[] { $"Inherited effects from parent {Mixer} in another bank" }, orphan.Notes.ToArray());
    }

    [TestMethod]
    public void ParentCycle_TerminatesAndReportsNote()
    {
        var bank = Bank(Eq);
        var mixer = Node(bank, Mixer);
        mixer.FxParams.IsOverrideParentFx = false;
        mixer.DirectParentId = Sound;
        var cycle = WwiseFxChain.Resolve(bank, Sound, MEGame.LE2);
        Assert.AreEqual(0, cycle.Effects.Count);
        CollectionAssert.AreEqual(new[] { $"Parent cycle at {Sound}" }, cycle.Notes.ToArray());
    }

    [TestMethod]
    public void UnsupportedPluginSettings_AreSkippedWithReason()
    {
        var bank = Bank(Eq, FutzBox);
        var futz = (McDspFutzBoxPluginParams)((FxBase)WwiseBankOperations.FindItem(bank, 101, HircType.FxShareSet).Item).PluginParameters.PluginParams;
        futz.NoiseEnable = true;

        var chain = WwiseFxChain.Resolve(bank, Sound, MEGame.LE3);
        CollectionAssert.AreEqual(new[] { "Wwise Parametric EQ" }, chain.Names.ToArray());
        Assert.AreEqual(1, chain.Notes.Count);
        StringAssert.Contains(chain.Notes[0], "Slot 1: McDSP FutzBox");
        StringAssert.Contains(chain.Notes[0], "noise generator and gate");
    }

    [TestMethod]
    public void DegenerateDelayTime_IsSkippedWithReason()
    {
        var bank = Bank(Eq, Delay);
        var delay = (DelayPluginParams)((FxBase)WwiseBankOperations.FindItem(bank, 101, HircType.FxShareSet).Item).PluginParameters.PluginParams;
        delay.DelayTime = 1e9f;

        var chain = WwiseFxChain.Resolve(bank, Sound, MEGame.LE2);
        CollectionAssert.AreEqual(new[] { "Wwise Parametric EQ" }, chain.Names.ToArray());
        Assert.AreEqual(1, chain.Notes.Count);
        StringAssert.Contains(chain.Notes[0], "Slot 1:");
        StringAssert.Contains(chain.Notes[0], "up to 10 seconds");
    }

    [TestMethod]
    public void OutOfRangeFxIndex_DoesNotAliasBypassFlags()
    {
        var bank = Bank(Eq);
        var mixer = Node(bank, Mixer);
        mixer.FxParams.FxChunks[0].FxIndex = 5;
        mixer.FxParams.BitsFxBypass = 1 << 5;
        mixer.Rtpc.Rtpcs.Add(new Rtpc { ParamId = new ParameterId { ParamId = ParameterId.RtpcParameterId.HDRBusThreshold } });
        // FxIndex 5 must not alias BypassFX0 + 5 (HDRBusThreshold) or BitsFxBypass bit 5
        var chain = WwiseFxChain.Resolve(bank, Sound, MEGame.LE2);
        CollectionAssert.AreEqual(new[] { "Wwise Parametric EQ" }, chain.Names.ToArray());
        Assert.AreEqual(0, chain.Notes.Count);
    }
}
