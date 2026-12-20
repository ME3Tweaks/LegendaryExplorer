using System.Collections.Generic;
using System.IO;
using ME3Tweaks.Wwiser;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.ParameterNode;
using ME3Tweaks.Wwiser.Model.State;
using static LegendaryExplorerCore.Sound.Wwise.WwiseBankOperations;
using Ns = LegendaryExplorerCore.Sound.Wwise.WwiseHircNamespace;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>Writes a playable bank. Editor snapshots and clones retain their original draft order.</summary>
public static class WwiseBankSerializer
{
    public static void Serialize(WwiseBank bank, Stream output)
    {
        if (bank.BKHD.BankGeneratorVersion == WwiseBankFactory.LEWwiseVersion && bank.HIRC?.Items is { Count: > 0 } items)
        {
            // Give Wwiser a view of the ordered hierarchy without reordering the live draft or copying media.
            bank = new WwiseBank
            {
                BKHD = bank.BKHD, INIT = bank.INIT, STMG = bank.STMG, EmbeddedFiles = bank.EmbeddedFiles,
                HIRC = new() { Items = OrderHierarchy(items) },
                FXPR = bank.FXPR, STID = bank.STID, ENVS = bank.ENVS, PLAT = bank.PLAT
            };
        }
        WwiseBankParser.Serialize(bank, output);
    }

    private static List<HircItemContainer> OrderHierarchy(List<HircItemContainer> items)
    {
        var indices = new Dictionary<WwiseHircKey, int>(items.Count);
        for (int i = 0; i < items.Count; i++)
            indices.TryAdd(GetHircKey(items[i]), i);

        uint? PluginId(WwiseHircKey key) =>
            indices.TryGetValue(key, out int index) && items[index].Item is FxBase fx ? fx.Plugin.PluginId : null;

        // Walk dependencies before each consumer, retaining the original order of already valid banks.
        // Use an explicit stack so even a malformed, deeply nested hierarchy is safe to validate.
        var ordered = new List<HircItemContainer>(items.Count);
        var visiting = new bool[items.Count];
        var written = new bool[items.Count];
        var pending = new Stack<int>();
        var prerequisites = new List<int>();
        for (int i = 0; i < items.Count; i++)
        {
            if (written[i]) continue;
            pending.Push(i);
            while (pending.TryPop(out int index))
            {
                if (written[index]) continue;
                if (visiting[index])
                {
                    ordered.Add(items[index]);
                    written[index] = true;
                    continue;
                }

                visiting[index] = true;
                pending.Push(index);
                prerequisites.Clear();
                foreach (var key in Dependencies(items[index].Item, PluginId))
                {
                    // Imports are supplied by other banks, e.g. the master bus in Init.
                    if (key.Id == 0 || !indices.TryGetValue(key, out int dep) || written[dep]) continue;
                    if (visiting[dep])
                        throw new InvalidDataException($"Cyclic HIRC dependency from {GetHircKey(items[index])} to {key}.");
                    prerequisites.Add(dep);
                }

                // Prefer the original HIRC positions when several prerequisites have yet to be
                // emitted. The order of a playlist or an Event's actions is independent of these.
                prerequisites.Sort();
                for (int j = prerequisites.Count - 1; j >= 0; --j)
                    pending.Push(prerequisites[j]);
            }
        }
        return ordered;
    }

    private static IEnumerable<WwiseHircKey> Dependencies(HircItem item, System.Func<WwiseHircKey, uint?> pluginId)
    {
        // v134 resolves container children and Event actions as it reads their IDs. DirectParentId
        // points back up the audio tree. Buses use the opposite order and require their parent first.
        if (GetChildrenList(item) is { } children)
            foreach (uint child in children)
                yield return new(child, Ns.AudioNode);

        if (item is Event ev)
            foreach (uint id in ev.ActionIds)
                yield return new(id, Ns.Action);

        // PlayEvent targets are resolved at playback and may form loops.
        if (item is Action action)
        {
            var target = ActionTargetNamespace(action);
            if (target != Ns.Event) yield return new(action.TargetId, target);
        }

        if (item is Bus bus)
            yield return new(bus.IdDeviceShareset, Ns.AudioDevice);
        uint busId = GetOverrideBusId(item);
        if (busId != 0)
            yield return new(busId, Ns.Bus);

        // Source plugins precede their sources. Insert FX can appear on either side of the node.
        foreach (var source in GetMediaSources(item))
            if (ResolveSourcePluginKey(source, pluginId) is { } plugin)
                yield return plugin;

        var (ids, values) = item switch
        {
            IHasNode node when node.NodeBaseParameters.InitialParams62 is { } props => (props.ParameterIds, props.ParameterValues),
            Bus b when b.PropBundle is { } bundle => (bundle.ParameterIds, bundle.ParameterValues),
            _ => (null, null)
        };
        if (ids != null && values != null)
            for (int i = 0; i < ids.Count && i < values.Count; i++)
                if (ids[i].PropValue == PropId.AttenuationID)
                    yield return new(values[i].RawUInt, Ns.Attenuation);

        StateChunk states = item switch
        {
            IHasNode audio => audio.NodeBaseParameters.StateChunk,
            Bus b => b.StateChunk,
            FxBase fx => fx.StateChunk,
            _ => null
        };
        foreach (var group in states?.GroupChunks ?? [])
            foreach (var state in group.StateGroup?.States ?? [])
                yield return new(state.StateInstanceId, Ns.State);
    }
}
