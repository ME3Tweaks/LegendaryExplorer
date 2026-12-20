using System;
using System.Collections.Generic;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise.Effects;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;
using ME3Tweaks.Wwiser.Model.Plugins;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>
/// The insert effects a node plays through, picked as the sound engine does: from the nearest node, itself or an
/// ancestor, that overrides its parent's effects or has no parent.
/// </summary>
/// <param name="Effects">Settings of the slots that can be previewed, in slot order, copied from the bank.</param>
/// <param name="Names">The plugin names of <paramref name="Effects"/>.</param>
/// <param name="Notes">Why any effects that would play are left out.</param>
public sealed record WwiseFxChain(IReadOnlyList<IPluginParams> Effects, IReadOnlyList<string> Names, IReadOnlyList<string> Notes)
{
    public static WwiseFxChain Resolve(ME3Tweaks.Wwiser.WwiseBank bank, uint nodeId, MEGame game)
    {
        var effects = new List<IPluginParams>();
        var names = new List<string>();
        var notes = new List<string>();
        var owner = WwiseBankOperations.FindItem(bank, nodeId, WwiseHircNamespace.AudioNode)?.Item as IHasNode;
        var visited = new HashSet<uint> { nodeId };
        while (owner != null && !owner.NodeBaseParameters.FxParams.IsOverrideParentFx && owner.NodeBaseParameters.DirectParentId != 0)
        {
            uint parentId = owner.NodeBaseParameters.DirectParentId;
            if (!visited.Add(parentId))
            {
                notes.Add($"Parent cycle at {parentId}");
                owner = null;
                break;
            }
            owner = WwiseBankOperations.FindItem(bank, parentId, WwiseHircNamespace.AudioNode)?.Item as IHasNode;
            if (owner == null)
                notes.Add($"Inherited effects from parent {parentId} in another bank");
        }
        if (owner == null)
            return new WwiseFxChain(effects, names, notes);

        var node = owner.NodeBaseParameters;
        var bypassedBy = node.Rtpc.Rtpcs.Select(r => r.ParamId.ParamId).ToHashSet();
        if ((node.FxParams.BitsFxBypass & 0x10) != 0)
            return new WwiseFxChain(effects, names, notes); // bypassed, so nothing plays
        uint version = bank.BKHD.BankGeneratorVersion;
        foreach (var chunk in node.FxParams.FxChunks.OrderBy(c => c.FxIndex))
        {
            if (chunk.FxIndex < 4 && (node.FxParams.BitsFxBypass & (1 << chunk.FxIndex)) != 0)
                continue;
            string slot = $"Slot {chunk.FxIndex}";
            if (chunk.IsRendered)
            {
                notes.Add($"{slot} is rendered into the media");
                continue;
            }
            if (bypassedBy.Contains(ParameterId.RtpcParameterId.BypassAllFX) ||
                (chunk.FxIndex < 4 && bypassedBy.Contains(ParameterId.RtpcParameterId.BypassFX0 + chunk.FxIndex)))
            {
                notes.Add($"{slot} is bypassed by a game parameter");
                continue;
            }
            var ns = chunk.IsShareSet ? WwiseHircNamespace.FxShareSet : WwiseHircNamespace.FxCustom;
            if (WwiseBankOperations.FindItem(bank, chunk.Id, ns)?.Item is not FxBase fx)
            {
                notes.Add($"{slot} uses {chunk.Id} from another bank");
                continue;
            }
            string name = PluginParamRegistry.GetKnownPluginName(fx.Plugin.PluginId) ?? $"Plugin 0x{fx.Plugin.PluginId:X8}";
            // A copy, so edits made while it plays leave it alone
            var settings = PluginParamRegistry.Deserialize(fx.Plugin.PluginId, fx.PluginParameters.GetRawBytes(version), version);
            if (!WwiseGamePlugins.IsRegistered(game, fx.Plugin.PluginId))
                notes.Add($"{slot}: {name} is not in {game}");
            else if (settings == null || !IWwiseEffect.IsPorted(settings))
                notes.Add($"{slot}: {name} has no preview");
            else if (!CanPreview(settings, out string reason))
                notes.Add($"{slot}: {name} ({reason})");
            else
            {
                effects.Add(settings);
                names.Add(name);
            }
        }
        return new WwiseFxChain(effects, names, notes);
    }

    private static bool CanPreview(IPluginParams settings, out string reason)
    {
        try
        {
            _ = IWwiseEffect.Create(settings, 48000, 1);
            reason = null;
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentOutOfRangeException)
        {
            reason = ex.Message;
            return false;
        }
    }
}
