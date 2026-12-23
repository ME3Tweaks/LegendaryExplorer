using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ME3Tweaks.Wwiser;
using ME3Tweaks.Wwiser.Model;
using ME3Tweaks.Wwiser.Model.Action;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;
using ME3Tweaks.Wwiser.Model.ParameterNode;
using ME3Tweaks.Wwiser.Model.RTPC;
using Action = ME3Tweaks.Wwiser.Model.Hierarchy.Action;
using WwiserSound = ME3Tweaks.Wwiser.Model.Hierarchy.Sound;

namespace LegendaryExplorerCore.Sound.Wwise;

public enum WwiseValidationSeverity
{
    Info,
    Warning,
    Error
}

public enum WwiseHircNamespace
{
    AudioNode,
    Bus,
    Event,
    Action,
    FxShareSet,
    FxCustom,
    Attenuation,
    State,
    AudioDevice,
    Modulator,
    DialogueEvent,
    Feedback,
    Other
}

/// <summary>
/// Uniquely identifies a HIRC object within a SoundBank. In Wwise's SoundEngine (CAkAudioLibIndex),
/// object IDs are scoped per object registry (namespace) — for example, Init.bnk commonly has an
/// AuxiliaryBus and an FxShareSet sharing the exact same FNV-1 name hash ID.
/// </summary>
public readonly record struct WwiseHircKey(uint Id, WwiseHircNamespace Namespace)
{
    public override string ToString() => $"{Namespace}:{Id}";
}

public sealed record WwiseValidationIssue(
    WwiseValidationSeverity Severity,
    string Message,
    uint? ObjectId = null,
    string FixAction = null,
    WwiseHircKey? ObjectKey = null);

public sealed class WwiseBankReIdOptions
{
    /// <summary>New bank name (hashed via FNV-1 to become BKHD.SoundBankId). If null/empty, keeps existing bank ID.</summary>
    public string NewBankName { get; init; }

    /// <summary>Assign fresh unique IDs to all HIRC objects defined in this bank and remap all internal references.</summary>
    public bool ReIdHircObjects { get; init; } = true;

    /// <summary>Assign fresh unique IDs to embedded WEMs (DIDX/DATA) and remap referencing Sound/MusicTrack SourceIds.</summary>
    public bool ReIdEmbeddedMedia { get; init; } = true;

    /// <summary>Assign fresh unique IDs to external/prefetch streaming SourceIds referenced by this bank.</summary>
    public bool ReIdStreamingSources { get; init; } = true;

    /// <summary>When known, leave unresolved prefetch pairs at their external IDs.</summary>
    public ISet<uint> LocalStreamIds { get; init; }

    /// <summary>Optional explicit new Event IDs keyed by old Event ID (e.g. FNV-1 hashes of renamed WwiseEvent exports).</summary>
    public IReadOnlyDictionary<uint, uint> EventIdOverrides { get; init; }

    /// <summary>Additional IDs already in use elsewhere in the package so newly generated IDs never collide.</summary>
    public IEnumerable<uint> ExistingExternalIds { get; init; }
}

public sealed class WwiseBankReIdResult
{
    public uint OldBankId { get; init; }
    public uint NewBankId { get; init; }
    public Dictionary<uint, uint> HircIdMap { get; init; } = [];
    public Dictionary<uint, uint> EmbeddedMediaIdMap { get; init; } = [];
    public Dictionary<uint, uint> StreamSourceIdMap { get; init; } = [];

    /// <summary>The ID a HIRC object has after a series of re-IDs.</summary>
    public static uint MapHircId(uint id, IEnumerable<WwiseBankReIdResult> reIds) =>
        reIds.Aggregate(id, (current, reId) => reId.HircIdMap.GetValueOrDefault(current, current));

    /// <summary>The ID a streaming source has after a series of re-IDs.</summary>
    public static uint MapStreamSourceId(uint id, IEnumerable<WwiseBankReIdResult> reIds) =>
        reIds.Aggregate(id, (current, reId) => reId.StreamSourceIdMap.GetValueOrDefault(current, current));
}

public sealed record WwiseDialogueLineResult(
    HircItemContainer MaleEvent,
    HircItemContainer FemaleEvent,
    HircItemContainer MaleAction,
    HircItemContainer FemaleAction,
    HircItemContainer MaleSound,
    HircItemContainer FemaleSound);

/// <summary>
/// Structural editing, cloning, media sync, and validation operations on a Wwiser WwiseBank.
/// </summary>
public static class WwiseBankOperations
{
    /// <summary>
    /// Maps a HIRC object type to its Wwise SoundEngine ID namespace (CAkAudioLibIndex).
    /// Objects in different namespaces (such as AuxiliaryBus and FxShareSet) may legitimately share an ID.
    /// </summary>
    public static WwiseHircNamespace GetHircNamespace(HircType type) => type switch
    {
        HircType.Sound or HircType.RandomSequenceContainer or HircType.SwitchContainer
            or HircType.ActorMixer or HircType.LayerContainer
            or HircType.MusicSegment or HircType.MusicTrack
            or HircType.MusicSwitch or HircType.MusicRandomSequence => WwiseHircNamespace.AudioNode,
        HircType.Bus or HircType.AuxiliaryBus => WwiseHircNamespace.Bus,
        HircType.Event => WwiseHircNamespace.Event,
        HircType.Action => WwiseHircNamespace.Action,
        HircType.FxShareSet => WwiseHircNamespace.FxShareSet,
        HircType.FxCustom => WwiseHircNamespace.FxCustom,
        HircType.Attenuation => WwiseHircNamespace.Attenuation,
        HircType.State => WwiseHircNamespace.State,
        HircType.AudioDevice => WwiseHircNamespace.AudioDevice,
        HircType.LFO or HircType.Envelope or HircType.TimeMod => WwiseHircNamespace.Modulator,
        HircType.DialogueEvent => WwiseHircNamespace.DialogueEvent,
        HircType.FeedbackBus or HircType.FeedbackNode => WwiseHircNamespace.Feedback,
        _ => WwiseHircNamespace.Other
    };

    public static WwiseHircKey GetHircKey(HircItemContainer container) =>
        new(container.Item.Id, GetHircNamespace(container.Type.Value));

    public static HircItemContainer FindItem(ME3Tweaks.Wwiser.WwiseBank bank, uint id) =>
        bank?.HIRC?.Items?.FirstOrDefault(i => i.Item.Id == id);

    public static HircItemContainer FindItem(ME3Tweaks.Wwiser.WwiseBank bank, WwiseHircKey key) =>
        bank?.HIRC?.Items?.FirstOrDefault(i => i.Item.Id == key.Id && GetHircNamespace(i.Type.Value) == key.Namespace);

    public static HircItemContainer FindItem(ME3Tweaks.Wwiser.WwiseBank bank, uint id, HircType type) =>
        FindItem(bank, new WwiseHircKey(id, GetHircNamespace(type)));

    public static HircItemContainer FindItem(ME3Tweaks.Wwiser.WwiseBank bank, uint id, WwiseHircNamespace ns) =>
        FindItem(bank, new WwiseHircKey(id, ns));

    public static List<uint> GetChildrenList(HircItem item) => item switch
    {
        ActorMixer am => am.Children.ChildrenValues,
        RandSeqContainer rs => rs.Children.ChildrenValues,
        SwitchContainer sc => sc.Children.ChildrenValues,
        LayerContainer lc => lc.Children.ChildrenValues,
        MusicSegment seg => seg.MusicNodeParams.Children.ChildrenValues,
        MusicRandomSequence mrs => mrs.MusicTransNodeParams.MusicNodeParams.Children.ChildrenValues,
        MusicSwitch ms => ms.MusicTransNodeParams.MusicNodeParams.Children.ChildrenValues,
        _ => null
    };

    public static bool CanHaveChildren(HircItem item) => GetChildrenList(item) != null;

    /// <summary>
    /// Whether Wwise allows <paramref name="child"/> directly under <paramref name="parent"/>: music and sound
    /// hierarchies don't mix, segments hold only tracks, and actor-mixers sit only under actor-mixers.
    /// </summary>
    public static bool CanParent(HircItem parent, HircItem child) => parent switch
    {
        MusicSegment => child is MusicTrack,
        MusicRandomSequence or MusicSwitch => child is MusicSegment or MusicRandomSequence or MusicSwitch,
        ActorMixer => child is WwiserSound or RandSeqContainer or SwitchContainer or LayerContainer or ActorMixer,
        RandSeqContainer or SwitchContainer or LayerContainer => child is WwiserSound or RandSeqContainer or SwitchContainer or LayerContainer,
        _ => false
    };

    public static uint GetDirectParentId(HircItem item) => item switch
    {
        IHasNode n => n.NodeBaseParameters.DirectParentId,
        Bus b => b.OverrideBusId,
        _ => 0
    };

    public static uint GetOverrideBusId(HircItem item) => item switch
    {
        IHasNode n => n.NodeBaseParameters.OverrideBusId,
        Bus b => b.OverrideBusId,
        _ => 0
    };

    public static IEnumerable<BankSourceData> GetMediaSources(HircItem item) => item switch
    {
        WwiserSound s => [s.BankSourceData],
        MusicTrack mt => mt.Sources,
        _ => []
    };

    /// <summary>
    /// Returns true when <paramref name="src"/> uses a Wwise Source Plugin (PluginType == 2, e.g. Wwise Silence,
    /// Wwise Sine, Wwise Tone Generator, Wwise Synth One) rather than a WEM audio file. For Source Plugins,
    /// <c>MediaInformation.SourceId</c> references a HIRC <c>FxCustom</c>/<c>FxShareSet</c> object ID.
    /// </summary>
    public static bool IsSourcePlugin(BankSourceData src) =>
        src?.Plugin != null && src.Plugin.PluginType == 2;

    /// <summary>Sources store a plugin ID and object ID, without an IsShareSet bit.
    /// Prefer Custom only when both registries contain the same source plugin.</summary>
    public static WwiseHircKey? ResolveSourcePluginKey(BankSourceData source, Func<WwiseHircKey, uint?> pluginId)
    {
        if (!IsSourcePlugin(source) || source.MediaInformation.SourceId == 0) return null;
        var custom = new WwiseHircKey(source.MediaInformation.SourceId, WwiseHircNamespace.FxCustom);
        if (pluginId(custom) == source.Plugin.PluginId) return custom;
        var shared = custom with { Namespace = WwiseHircNamespace.FxShareSet };
        return pluginId(shared) == source.Plugin.PluginId ? shared : null;
    }

    /// <summary>
    /// Returns a human-readable name for common Audiokinetic built-in and certified third-party Wwise plugins, or null if unknown.
    /// </summary>
    public static string GetKnownPluginName(ME3Tweaks.Wwiser.Model.Plugins.Plugin plugin) => plugin?.KnownName;

    /// <summary>
    /// Reparents a node HIRC object, keeping both DirectParentId and the old/new parents' Children lists in sync.
    /// Prevents self-parenting, cycles, and parents that Wwise doesn't allow for the child (see <see cref="CanParent"/>).
    /// A parent outside this bank is accepted as-is.
    /// </summary>
    public static bool SetDirectParent(ME3Tweaks.Wwiser.WwiseBank bank, uint childId, uint newParentId)
    {
        if (bank?.HIRC == null || childId == 0 || childId == newParentId) return false;
        var childContainer = FindItem(bank, childId, WwiseHircNamespace.AudioNode);
        if (childContainer?.Item is not IHasNode childNode) return false;

        if (newParentId != 0)
        {
            if (FindItem(bank, newParentId, WwiseHircNamespace.AudioNode)?.Item is { } parentItem && !CanParent(parentItem, childContainer.Item)) return false;
            if (WouldCreateCycle(bank, childId, newParentId)) return false;
        }

        uint oldParentId = childNode.NodeBaseParameters.DirectParentId;
        if (oldParentId != 0 && oldParentId != newParentId)
        {
            var oldParent = FindItem(bank, oldParentId, WwiseHircNamespace.AudioNode)?.Item;
            RemoveChildFromContainer(oldParent, childId);
        }

        childNode.NodeBaseParameters.DirectParentId = newParentId;

        if (newParentId != 0)
        {
            var newParent = FindItem(bank, newParentId, WwiseHircNamespace.AudioNode)?.Item;
            AddChildToContainer(newParent, childId);
        }
        return true;
    }

    public static void AddChildToContainer(HircItem parent, uint childId)
    {
        var children = GetChildrenList(parent);
        if (children == null) return;
        if (!children.Contains(childId))
            children.Add(childId);

        if (parent is RandSeqContainer rs && rs.Playlist.Items.All(p => p.Id != childId))
        {
            rs.Playlist.Items.Add(new PlaylistItem { Id = childId, Weight = 50000 });
        }
    }

    public static void RemoveChildFromContainer(HircItem parent, uint childId)
    {
        if (GetChildrenList(parent) == null) return;
        RemoveChildReferences(parent, id => id == childId);
    }

    /// <summary>
    /// Removes every structural reference a container holds to the matching children: its Children list and the
    /// playlists, switch assignments, layers and decision-tree leaves that point at them.
    /// </summary>
    private static void RemoveChildReferences(HircItem parent, Predicate<uint> removed)
    {
        GetChildrenList(parent)?.RemoveAll(removed);
        switch (parent)
        {
            case RandSeqContainer rs:
                rs.Playlist.Items.RemoveAll(p => removed(p.Id));
                break;
            case SwitchContainer sc:
                foreach (var grp in sc.SwitchGroups) grp.ItemIds.RemoveAll(removed);
                sc.SwitchParams.RemoveAll(p => removed(p.Id));
                break;
            case LayerContainer lc:
                foreach (var layer in lc.Layers) layer.AssociatedChildren.RemoveAll(ac => removed(ac.Id));
                break;
            case MusicRandomSequence mrs:
                RemoveMusicPlaylistSegments(mrs.Playlist, removed);
                break;
            case MusicSwitch ms:
                foreach (var leaf in DecisionTreeLeaves(ms))
                    if (removed(leaf.AudioNodeIdOrChildren)) leaf.AudioNodeIdOrChildren = 0;
                break;
        }
    }

    /// <summary>
    /// Removes stingers and transition-rule references to deleted music objects. These can name any segment,
    /// not only children, so they're cleaned on delete rather than on reparent.
    /// </summary>
    private static void RemoveMusicLinks(HircItem item, Predicate<uint> removed)
    {
        switch (item)
        {
            case MusicSegment seg:
                seg.MusicNodeParams.Stingers.RemoveAll(s => removed(s.SegmentId));
                break;
            case MusicRandomSequence mrs:
                RemoveMusicTransitionReferences(mrs.MusicTransNodeParams, removed);
                break;
            case MusicSwitch ms:
                RemoveMusicTransitionReferences(ms.MusicTransNodeParams, removed);
                break;
        }
    }

    private static void RemoveMusicTransitionReferences(MusicTransNodeParams trans, Predicate<uint> removed)
    {
        trans.MusicNodeParams.Stingers.RemoveAll(s => removed(s.SegmentId));
        trans.Rules.RemoveAll(rule =>
        {
            int removedSources = rule.SrcIds.RemoveAll(removed);
            int removedDestinations = rule.DstIds.RemoveAll(removed);
            if (removed(rule.TransObject.SegmentId)) rule.TransObject.SegmentId = 0;
            // Only drop rules that lost their last source or destination.
            return (removedSources > 0 && rule.SrcIds.Count == 0) || (removedDestinations > 0 && rule.DstIds.Count == 0);
        });
    }

    /// <summary>
    /// Removes matching segment leaves from a music playlist, which is a pre-order tree flattened with child counts,
    /// keeping each group's count in step.
    /// </summary>
    private static void RemoveMusicPlaylistSegments(List<MusicRanSeqPlaylistItem> playlist, Predicate<uint> removed)
    {
        if (!playlist.Any(p => p.NumChildren == 0 && removed(p.SegmentId))) return;
        var kept = new List<MusicRanSeqPlaylistItem>(playlist.Count);
        int index = 0;
        while (index < playlist.Count) Copy(ref index);
        playlist.Clear();
        playlist.AddRange(kept);

        bool Copy(ref int i)
        {
            var node = playlist[i++];
            if (node.NumChildren == 0)
            {
                if (removed(node.SegmentId)) return false;
                kept.Add(node);
                return true;
            }
            kept.Add(node);
            uint keptChildren = 0;
            for (uint c = 0; c < node.NumChildren && i < playlist.Count; c++)
                if (Copy(ref i)) keptChildren++;
            node.NumChildren = keptChildren;
            return true;
        }
    }

    /// <summary>
    /// The decision tree's leaves, whose value is an audio node ID. Branch values pack child index and count instead.
    /// </summary>
    private static List<MusicDecisionTreeNode> DecisionTreeLeaves(MusicSwitch ms)
    {
        var tree = ms.DecisionTree;
        var leaves = new List<MusicDecisionTreeNode>();
        if (tree.Count == 0) return leaves;
        int depth = ms.Arguments.Count;
        var pending = new Queue<(int Index, int Depth)>();
        pending.Enqueue((0, 0));
        while (pending.Count > 0)
        {
            var (i, d) = pending.Dequeue();
            var node = tree[i];
            if (d >= depth)
            {
                leaves.Add(node);
                continue;
            }
            int end = Math.Min(node.ChildrenIdx + node.ChildrenCount, tree.Count);
            for (int c = node.ChildrenIdx; c < end; c++)
                if (c > i) pending.Enqueue((c, d + 1));
        }
        return leaves;
    }

    /// <summary>
    /// Drops every child reference a container holds. A shallow clone uses it so it doesn't claim its source's children.
    /// </summary>
    private static void ClearChildReferences(HircItem item)
    {
        if (GetChildrenList(item) is not { } children) return;
        var all = new HashSet<uint>(children);
        if (item is MusicRandomSequence mrs)
            all.UnionWith(mrs.Playlist.Where(p => p.NumChildren == 0).Select(p => p.SegmentId));
        if (item is MusicSwitch ms)
            all.UnionWith(DecisionTreeLeaves(ms).Select(l => l.AudioNodeIdOrChildren));
        all.Remove(0);
        RemoveChildReferences(item, all.Contains);
    }

    public static bool WouldCreateCycle(ME3Tweaks.Wwiser.WwiseBank bank, uint nodeId, uint candidateParentId)
    {
        var visited = new HashSet<uint> { nodeId };
        uint cur = candidateParentId;
        while (cur != 0)
        {
            if (!visited.Add(cur)) return true;
            var item = FindItem(bank, cur, WwiseHircNamespace.AudioNode)?.Item;
            cur = item is IHasNode hasNode ? hasNode.NodeBaseParameters.DirectParentId : 0;
        }
        return false;
    }

    /// <summary>
    /// Adds an Action to an Event's ActionIds list if not already present.
    /// </summary>
    public static bool LinkEventToAction(ME3Tweaks.Wwiser.WwiseBank bank, uint eventId, uint actionId)
    {
        if (FindItem(bank, eventId, WwiseHircNamespace.Event)?.Item is not Event ev) return false;
        if (!ev.ActionIds.Contains(actionId))
            ev.ActionIds.Add(actionId);
        return true;
    }

    public static bool UnlinkEventFromAction(ME3Tweaks.Wwiser.WwiseBank bank, uint eventId, uint actionId)
    {
        if (FindItem(bank, eventId, WwiseHircNamespace.Event)?.Item is not Event ev) return false;
        return ev.ActionIds.RemoveAll(id => id == actionId) > 0;
    }

    /// <summary>
    /// Clones a single HIRC item or an entire reachable subtree with freshly generated unique IDs
    /// and all internal references remapped.
    /// </summary>
    public static List<HircItemContainer> CloneItems(ME3Tweaks.Wwiser.WwiseBank bank, uint rootId, bool deepCloneSubtree)
    {
        var root = FindItem(bank, rootId);
        return root == null ? [] : CloneItems(bank, GetHircKey(root), deepCloneSubtree);
    }

    public static List<HircItemContainer> CloneItems(ME3Tweaks.Wwiser.WwiseBank bank, WwiseHircKey rootKey, bool deepCloneSubtree)
    {
        if (bank?.HIRC == null) return [];
        var root = FindItem(bank, rootKey);
        if (root == null) return [];

        var toClone = new List<HircItemContainer>();
        var visited = new HashSet<WwiseHircKey>();
        var namespaces = new HircRegistry(bank.HIRC.Items);

        void Collect(HircItemContainer container)
        {
            if (container == null || !visited.Add(GetHircKey(container))) return;
            toClone.Add(container);
            if (!deepCloneSubtree) return;

            switch (container.Item)
            {
                case Event ev:
                    foreach (uint aid in ev.ActionIds) Collect(FindItem(bank, aid, WwiseHircNamespace.Action));
                    break;
                case Action act:
                    if (act.TargetId != 0)
                        Collect(FindItem(bank, act.TargetId, TargetNamespace(act, namespaces)));
                    break;
                default:
                    var children = GetChildrenList(container.Item);
                    if (children != null)
                    {
                        foreach (uint cid in children) Collect(FindItem(bank, cid, WwiseHircNamespace.AudioNode));
                    }
                    break;
            }
        }

        Collect(root);

        var usedIds = new HashSet<uint>(bank.HIRC.Items.Select(i => i.Item.Id));
        foreach (var file in bank.EmbeddedFiles) usedIds.Add(file.Id);

        var idMap = visited.ToDictionary(key => key, _ => WwiseBankFactory.GenerateUniqueId(usedIds));

        uint version = bank.BKHD.BankGeneratorVersion;
        bool useFeedback = bank.BKHD.FeedbackInBank;
        var clones = new List<HircItemContainer>(toClone.Count);

        foreach (var orig in toClone)
        {
            var clone = WwiseBankFactory.DeepCloneHircItem(orig, version, useFeedback);
            clone.Item.Id = idMap[GetHircKey(orig)];
            RewriteReferences(clone.Item, namespaces, key => idMap.GetValueOrDefault(key, key.Id));
            // A shallow clone of a container would otherwise list its source's children, which point back at the source.
            if (!deepCloneSubtree) ClearChildReferences(clone.Item);
            clones.Add(clone);
        }

        var cloneIds = new HashSet<uint>(idMap.Values);
        foreach (var clone in clones)
        {
            bank.HIRC.Items.Add(clone);
            // If a non-deep clone (or the root of a deep clone) has a parent outside the cloned set, register it with that parent.
            if (clone.Item is IHasNode hasNode && hasNode.NodeBaseParameters.DirectParentId != 0 &&
                !cloneIds.Contains(hasNode.NodeBaseParameters.DirectParentId))
            {
                AddChildToContainer(FindItem(bank, hasNode.NodeBaseParameters.DirectParentId, WwiseHircNamespace.AudioNode)?.Item, clone.Item.Id);
            }
        }

        return clones;
    }

    // Snapshot the original registries in bank order before copying, removing or renumbering objects.
    internal sealed class HircRegistry
    {
        private readonly ILookup<uint, WwiseHircNamespace> namespaces;
        private readonly Dictionary<WwiseHircKey, uint> plugins = [];

        public HircRegistry(List<HircItemContainer> items)
        {
            namespaces = items.ToLookup(i => i.Item.Id, i => GetHircNamespace(i.Type.Value));
            foreach (var entry in items)
                if (entry.Item is FxBase fx)
                    plugins.TryAdd(GetHircKey(entry), fx.Plugin.PluginId);
        }

        public IEnumerable<uint> Ids => namespaces.Select(g => g.Key);
        public IEnumerable<WwiseHircNamespace> this[uint id] => namespaces[id];
        public uint? PluginId(WwiseHircKey key) => plugins.TryGetValue(key, out uint id) ? id : null;
    }

    public static WwiseHircNamespace ActionTargetNamespace(Action act)
    {
        if (act.Type.Value is ActionTypeValue.PlayEvent or ActionTypeValue.PlayEventUnknown
            or ActionTypeValue.Event1 or ActionTypeValue.Event2 or ActionTypeValue.Event3)
            return WwiseHircNamespace.Event;
        if (act.ActionParams is SetFX { IsAudioDeviceElement: true })
            return WwiseHircNamespace.AudioDevice;
        return act.IsBus ? WwiseHircNamespace.Bus : WwiseHircNamespace.AudioNode;
    }

    private static WwiseHircNamespace TargetNamespace(Action act, HircRegistry namespaces)
    {
        // The inspector can change TargetId independently of IsBus. Like the graph, prefer
        // the indicated registry, then the first matching object in the original bank.
        var preferred = ActionTargetNamespace(act);
        if (preferred is not (WwiseHircNamespace.Bus or WwiseHircNamespace.AudioNode)) return preferred;
        var matches = namespaces[act.TargetId];
        return matches.Contains(preferred) ? preferred : matches.FirstOrDefault(preferred);
    }

    /// <summary>
    /// Rewrites local HIRC references in one object. A null result disconnects a link, removing its list entry
    /// where appropriate. Numeric IDs for media, game parameters, switches, etc. are independent of HIRC.
    /// </summary>
    internal static void RewriteReferences(HircItem item, HircRegistry namespaces,
        Func<WwiseHircKey, uint?> resolve)
    {
        uint? Map(uint id, WwiseHircNamespace ns) =>
            id != 0 && namespaces[id].Contains(ns) ? resolve(new(id, ns)) : id;
        uint Audio(uint id) => Map(id, WwiseHircNamespace.AudioNode) ?? 0;
        uint BusId(uint id) => Map(id, WwiseHircNamespace.Bus) ?? 0;
        uint AttenuationId(uint id) => Map(id, WwiseHircNamespace.Attenuation) ?? 0;
        // Resolve against the source bank, even if only the other FX registry was selected.
        uint? Fx(uint id, bool preferShared)
        {
            var preferred = preferShared ? WwiseHircNamespace.FxShareSet : WwiseHircNamespace.FxCustom;
            var fallback = preferShared ? WwiseHircNamespace.FxCustom : WwiseHircNamespace.FxShareSet;
            return Map(id, namespaces[id].Contains(preferred) ? preferred : fallback);
        }

        void MapList(List<uint> ids, WwiseHircNamespace ns = WwiseHircNamespace.AudioNode)
        {
            for (int i = ids.Count - 1; i >= 0; --i)
            {
                if (Map(ids[i], ns) is uint mapped) ids[i] = mapped;
                else ids.RemoveAt(i);
            }
        }

        void MapProperties(List<SmartPropId> ids, List<InitialParamsV62.ParameterValue> values)
        {
            if (ids == null || values == null) return;
            for (int i = Math.Min(ids.Count, values.Count) - 1; i >= 0; i--)
            {
                uint id = values[i].RawUInt;
                uint? mapped;
                switch (ids[i].PropValue)
                {
                    case PropId.AttenuationID: mapped = Map(id, WwiseHircNamespace.Attenuation); break;
                    case PropId.AttachedPluginFXID: mapped = Fx(id, preferShared: true); break;
                    default: continue;
                }
                if (mapped == id) continue;
                if (mapped.HasValue)
                    values[i] = InitialParamsV62.ParameterValue.FromRawUInt(mapped.Value);
                else
                {
                    ids.RemoveAt(i);
                    values.RemoveAt(i);
                }
            }
        }

        void MapAux(AuxParams aux)
        {
            if (aux == null) return;
            if (aux.AuxId != null)
                for (int i = 0; i < aux.AuxId.Length; i++)
                    aux.AuxId[i] = BusId(aux.AuxId[i]);
            aux.ReflectionsAuxBus = BusId(aux.ReflectionsAuxBus);
        }

        void MapEffects(List<FxChunk> effects)
        {
            effects?.RemoveAll(fx =>
            {
                if (Fx(fx.Id, fx.IsShareSet) is not uint id) return true;
                fx.Id = id;
                return false;
            });
        }

        void MapStates(ME3Tweaks.Wwiser.Model.State.StateChunk chunk)
        {
            if (chunk?.GroupChunks == null) return;
            foreach (var group in chunk.GroupChunks)
                group.StateGroup?.States?.RemoveAll(state =>
                {
                    if (Map(state.StateInstanceId, WwiseHircNamespace.State) is not uint id) return true;
                    state.StateInstanceId = id;
                    return false;
                });
        }

        void MapModulators(RtpcParameterNodeBase rtpc)
        {
            rtpc?.Rtpcs?.RemoveAll(curve =>
            {
                if (curve.RtpcType.Value != RtpcType.RtpcTypeInner.Modulator) return false;
                if (Map(curve.RtpcId, WwiseHircNamespace.Modulator) is not uint id) return true;
                curve.RtpcId = id;
                return false;
            });
        }

        if (item is IHasNode hasNode)
        {
            var node = hasNode.NodeBaseParameters;
            node.DirectParentId = Audio(node.DirectParentId);
            node.OverrideBusId = BusId(node.OverrideBusId);
            MapAux(node.AuxParams);
            MapProperties(node.InitialParams62?.ParameterIds, node.InitialParams62?.ParameterValues);
            MapEffects(node.FxParams?.FxChunks);
            MapStates(node.StateChunk);
            MapModulators(node.Rtpc);
            if (node.PositioningChunk != null)
                node.PositioningChunk.AttenuationId = AttenuationId(node.PositioningChunk.AttenuationId);
        }

        foreach (var src in GetMediaSources(item))
        {
            if (!IsSourcePlugin(src)) continue;
            uint oldId = src.MediaInformation.SourceId;
            // Retain the ID-only fallback for old banks with an unspecified plugin.
            var key = ResolveSourcePluginKey(src, namespaces.PluginId);
            uint newId = (key.HasValue ? resolve(key.Value) : Fx(oldId, preferShared: false)) ?? 0;
            if (item is MusicTrack track && newId != oldId)
                foreach (var clip in track.Playlist.Where(c => c.SourceId == oldId)) clip.SourceId = newId;
            src.MediaInformation.SourceId = newId;
        }

        // Remove structural links before remapping. This also repairs playlist group counts and
        // drops transition rules that lost their last source or destination.
        if (GetChildrenList(item) is { } children)
        {
            bool Removed(uint id) => Map(id, WwiseHircNamespace.AudioNode) == null;
            RemoveChildReferences(item, Removed);
            RemoveMusicLinks(item, Removed);
            MapList(children);
        }

        switch (item)
        {
            case Event ev:
                MapList(ev.ActionIds, WwiseHircNamespace.Action);
                break;
            case Action act:
                act.TargetId = Map(act.TargetId, TargetNamespace(act, namespaces)) ?? 0;
                MapProperties(act.PropBundle?.ParameterIds, act.PropBundle?.ParameterValues);
                if (act.ActionParams is SetFX setFx)
                    setFx.FXId = Fx(setFx.FXId, setFx.IsShared) ?? 0;
                var except = act.ActionParams switch
                {
                    Active active => active.ExceptParams,
                    Seek seek => seek.ExceptParams,
                    BypassFX bypass => bypass.ExceptParams,
                    SetFX fx => fx.ExceptParams,
                    UseState use => use.ExceptParams,
                    _ => null
                };
                except?.Exceptions?.RemoveAll(ex =>
                {
                    if (Map(ex.Id, ex.IsBus ? WwiseHircNamespace.Bus : WwiseHircNamespace.AudioNode) is not uint id) return true;
                    ex.Id = id;
                    return false;
                });
                break;
            case RandSeqContainer rs:
                foreach (var p in rs.Playlist.Items) p.Id = Audio(p.Id);
                break;
            case SwitchContainer sc:
                foreach (var g in sc.SwitchGroups) MapList(g.ItemIds);
                foreach (var sp in sc.SwitchParams) sp.Id = Audio(sp.Id);
                break;
            case LayerContainer lc:
                foreach (var layer in lc.Layers)
                {
                    foreach (var ac in layer.AssociatedChildren) ac.Id = Audio(ac.Id);
                    MapModulators(layer.Rtpc);
                    if (layer.RtpcType.Value == RtpcType.RtpcTypeInner.Modulator)
                        layer.RtpcId = Map(layer.RtpcId, WwiseHircNamespace.Modulator) ?? 0;
                }
                break;
            case MusicTrack track:
                foreach (var clip in track.Playlist)
                    clip.EventId = Map(clip.EventId, WwiseHircNamespace.Event) ?? 0;
                break;
            case MusicSegment seg:
                foreach (var s in seg.MusicNodeParams.Stingers) s.SegmentId = Audio(s.SegmentId);
                break;
            case MusicRandomSequence mrs:
                foreach (var p in mrs.Playlist.Where(p => p.NumChildren == 0)) p.SegmentId = Audio(p.SegmentId);
                RemapTransitions(mrs.MusicTransNodeParams);
                break;
            case MusicSwitch ms:
                foreach (var leaf in DecisionTreeLeaves(ms)) leaf.AudioNodeIdOrChildren = Audio(leaf.AudioNodeIdOrChildren);
                RemapTransitions(ms.MusicTransNodeParams);
                break;
            case Bus b:
                b.OverrideBusId = BusId(b.OverrideBusId);
                b.IdDeviceShareset = Map(b.IdDeviceShareset, WwiseHircNamespace.AudioDevice) ?? 0;
                MapAux(b.AuxParams);
                MapProperties(b.PropBundle?.ParameterIds, b.PropBundle?.ParameterValues);
                MapEffects(b.FxParams?.FxChunks);
                if (b.FxParams != null)
                    b.FxParams.FxId0 = Fx(b.FxParams.FxId0, b.FxParams.IsShareSet0) ?? 0;
                if (b.PositioningChunk != null)
                    b.PositioningChunk.AttenuationId = AttenuationId(b.PositioningChunk.AttenuationId);
                b.Ducks?.RemoveAll(duck =>
                {
                    if (Map(duck.BusId, WwiseHircNamespace.Bus) is not uint id) return true;
                    duck.BusId = id;
                    return false;
                });
                MapStates(b.StateChunk);
                MapModulators(b.Rtpc);
                break;
            case FxBase fxBase:
                MapStates(fxBase.StateChunk);
                MapModulators(fxBase.RtpcParameterNodeBase);
                break;
            case Attenuation attenuation:
                MapModulators(attenuation.Rtcp);
                break;
        }

        void RemapTransitions(MusicTransNodeParams trans)
        {
            foreach (var s in trans.MusicNodeParams.Stingers) s.SegmentId = Audio(s.SegmentId);
            foreach (var rule in trans.Rules)
            {
                MapList(rule.SrcIds);
                MapList(rule.DstIds);
                rule.TransObject.SegmentId = Audio(rule.TransObject.SegmentId);
            }
        }
    }

    /// <summary>
    /// Deletes the specified HIRC items and optionally cleans up all references pointing to them.
    /// </summary>
    public static int DeleteItems(ME3Tweaks.Wwiser.WwiseBank bank, IEnumerable<uint> ids, bool cleanReferences = true)
    {
        if (bank?.HIRC == null) return 0;
        var idSet = new HashSet<uint>(ids);
        var keys = bank.HIRC.Items.Where(i => idSet.Contains(i.Item.Id)).Select(GetHircKey).ToList();
        return DeleteItems(bank, keys, cleanReferences);
    }

    public static int DeleteItems(ME3Tweaks.Wwiser.WwiseBank bank, IEnumerable<WwiseHircKey> keys, bool cleanReferences = true)
    {
        if (bank?.HIRC == null) return 0;
        var toDelete = new HashSet<WwiseHircKey>(keys);
        var namespaces = cleanReferences ? new HircRegistry(bank.HIRC.Items) : null;
        int removed = bank.HIRC.Items.RemoveAll(i => toDelete.Contains(GetHircKey(i)));
        if (removed == 0 || !cleanReferences) return removed;

        foreach (var container in bank.HIRC.Items)
            RewriteReferences(container.Item, namespaces, key => toDelete.Contains(key) ? null : key.Id);
        return removed;
    }

    private static readonly uint LegacyEntryCueMarkerId = WwiseHelper.GetId("EntryCue");
    private static readonly uint LegacyExitCueMarkerId = WwiseHelper.GetId("ExitCue");

    /// <summary>True when <paramref name="id"/> is a Wwise Entry/Exit Cue ID (or legacy LEX no-space variant).</summary>
    public static bool IsReservedMusicCueId(uint id) =>
        id == WwiseBankFactory.EntryCueMarkerId ||
        id == WwiseBankFactory.ExitCueMarkerId ||
        id == LegacyEntryCueMarkerId ||
        id == LegacyExitCueMarkerId;

    /// <summary>Finds the Entry Cue marker index on a MusicSegment (standard ID 43573010, or legacy 'EntryCue').</summary>
    public static int FindEntryCueIndex(MusicSegment seg)
    {
        if (seg?.Markers is not { Count: > 0 } markers) return -1;
        for (int i = 0; i < markers.Count; i++)
            if (markers[i].Id == WwiseBankFactory.EntryCueMarkerId) return i;
        for (int i = 0; i < markers.Count; i++)
            if (markers[i].Id == LegacyEntryCueMarkerId) return i;
        return -1;
    }

    /// <summary>Finds the Exit Cue marker index on a MusicSegment (standard ID 1539036744, or legacy 'ExitCue').</summary>
    public static int FindExitCueIndex(MusicSegment seg)
    {
        if (seg?.Markers is not { Count: > 0 } markers) return -1;
        for (int i = markers.Count - 1; i >= 0; i--)
            if (markers[i].Id == WwiseBankFactory.ExitCueMarkerId) return i;
        for (int i = markers.Count - 1; i >= 0; i--)
            if (markers[i].Id == LegacyExitCueMarkerId) return i;
        return -1;
    }

    public static double? GetMusicSegmentEntryCue(MusicSegment seg)
    {
        int idx = FindEntryCueIndex(seg);
        return idx >= 0 ? seg.Markers[idx].Position : null;
    }

    public static double? GetMusicSegmentExitCue(MusicSegment seg)
    {
        int idx = FindExitCueIndex(seg);
        return idx >= 0 ? seg.Markers[idx].Position : null;
    }

    /// <summary>
    /// True when Entry Cue (43573010) is first, Exit Cue (1539036744) is last, and no interior marker uses a
    /// reserved Entry/Exit cue ID, as Wwise expects.
    /// </summary>
    public static bool HasStandardEntryAndExitCues(MusicSegment seg)
    {
        if (seg?.Markers is not { Count: >= 2 } markers) return false;
        if (markers[0].Id != WwiseBankFactory.EntryCueMarkerId ||
            markers[^1].Id != WwiseBankFactory.ExitCueMarkerId)
            return false;
        for (int i = 1; i < markers.Count - 1; i++)
            if (IsReservedMusicCueId(markers[i].Id)) return false;
        return true;
    }

    /// <summary>True when interior custom cues (indices 1..Count-2) are in non-decreasing finite chronological order.</summary>
    public static bool AreCustomCuesChronological(MusicSegment seg)
    {
        if (seg?.Markers is not { Count: > 2 } markers) return true;
        double prevFinite = double.NegativeInfinity;
        bool seenNonFinite = false;
        for (int i = 1; i < markers.Count - 1; i++)
        {
            double pos = markers[i].Position;
            if (!double.IsFinite(pos))
            {
                seenNonFinite = true;
            }
            else
            {
                if (seenNonFinite || pos < prevFinite - 0.01) return false;
                prevFinite = pos;
            }
        }
        return true;
    }

    /// <summary>
    /// Ensures a MusicSegment has canonical Entry Cue (index 0, ID 43573010) and Exit Cue (last index, ID 1539036744)
    /// markers while preserving any custom cue markers between them sorted by position.
    /// </summary>
    public static bool NormalizeMusicSegmentCues(MusicSegment seg)
    {
        if (seg == null) return false;
        seg.Markers ??= [];
        int entryIdx = FindEntryCueIndex(seg);
        int exitIdx = FindExitCueIndex(seg);

        bool customAlreadyOrdered = true;
        if (seg.Markers.Count > 3)
        {
            double prevFinite = double.NegativeInfinity;
            bool seenNonFinite = false;
            for (int i = 1; i < seg.Markers.Count - 1; i++)
            {
                double pos = seg.Markers[i].Position;
                if (!double.IsFinite(pos))
                {
                    seenNonFinite = true;
                }
                else
                {
                    if (seenNonFinite || pos < prevFinite)
                    {
                        customAlreadyOrdered = false;
                        break;
                    }
                    prevFinite = pos;
                }
            }
        }

        if (HasStandardEntryAndExitCues(seg) &&
            customAlreadyOrdered &&
            double.IsFinite(seg.Markers[0].Position) &&
            double.IsFinite(seg.Markers[^1].Position) &&
            string.IsNullOrEmpty(seg.Markers[0].Name) &&
            string.IsNullOrEmpty(seg.Markers[^1].Name))
            return false;

        double safeDuration = double.IsFinite(seg.Duration) && seg.Duration >= 0 ? seg.Duration : 0.0;
        double entryPos = entryIdx >= 0 && double.IsFinite(seg.Markers[entryIdx].Position)
            ? seg.Markers[entryIdx].Position
            : 0.0;
        double exitPos = exitIdx >= 0 && double.IsFinite(seg.Markers[exitIdx].Position)
            ? seg.Markers[exitIdx].Position
            : Math.Max(safeDuration, entryPos);

        var custom = new List<MusicMarker>(seg.Markers.Count);
        for (int i = 0; i < seg.Markers.Count; i++)
        {
            if (i == entryIdx || i == exitIdx || IsReservedMusicCueId(seg.Markers[i].Id)) continue;
            custom.Add(seg.Markers[i]);
        }

        // Preserve stable chronological order for interior custom cues (non-finite positions sort last).
        var orderedCustom = custom
            .OrderBy(m => double.IsFinite(m.Position) ? 0 : 1)
            .ThenBy(m => double.IsFinite(m.Position) ? m.Position : 0.0)
            .ToList();

        seg.Markers.Clear();
        seg.Markers.Add(new MusicMarker { Id = WwiseBankFactory.EntryCueMarkerId, Position = entryPos, Name = "" });
        seg.Markers.AddRange(orderedCustom);
        seg.Markers.Add(new MusicMarker { Id = WwiseBankFactory.ExitCueMarkerId, Position = exitPos, Name = "" });
        return true;
    }

    /// <summary>Sets a MusicSegment's Entry Cue position (ms), creating or normalizing the Entry/Exit markers if needed.</summary>
    public static void SetMusicSegmentEntryCue(MusicSegment seg, double positionMs)
    {
        if (!double.IsFinite(positionMs))
            throw new ArgumentOutOfRangeException(nameof(positionMs), "Entry Cue position must be a finite number.");
        if (seg == null) return;
        NormalizeMusicSegmentCues(seg);
        seg.Markers[0].Position = positionMs;
    }

    /// <summary>Sets a MusicSegment's Exit Cue position (ms), creating or normalizing the Entry/Exit markers if needed.</summary>
    public static void SetMusicSegmentExitCue(MusicSegment seg, double positionMs)
    {
        if (!double.IsFinite(positionMs))
            throw new ArgumentOutOfRangeException(nameof(positionMs), "Exit Cue position must be a finite number.");
        if (seg == null) return;
        NormalizeMusicSegmentCues(seg);
        seg.Markers[^1].Position = positionMs;
    }

    /// <summary>
    /// Inserts a custom cue marker in chronological order between the segment's Entry Cue and Exit Cue so Entry Cue
    /// remains first and Exit Cue remains last.
    /// </summary>
    public static MusicMarker AddMusicSegmentCustomCue(MusicSegment seg, double positionMs, string name = "CustomCue", uint? id = null)
    {
        ArgumentNullException.ThrowIfNull(seg);
        if (!double.IsFinite(positionMs))
            throw new ArgumentOutOfRangeException(nameof(positionMs), "Cue position must be a finite number.");
        string cleanName = name ?? "";
        uint markerId = id ?? (string.IsNullOrWhiteSpace(cleanName) ? 0u : WwiseHelper.GetId(cleanName.Trim()));
        if (IsReservedMusicCueId(markerId))
            throw new ArgumentException("Custom cues cannot use a reserved Entry Cue or Exit Cue name or ID.", nameof(name));
        NormalizeMusicSegmentCues(seg);
        var marker = new MusicMarker { Id = markerId, Position = positionMs, Name = cleanName };

        int insertIdx = 1;
        while (insertIdx < seg.Markers.Count - 1 &&
               double.IsFinite(seg.Markers[insertIdx].Position) &&
               seg.Markers[insertIdx].Position <= positionMs)
            insertIdx++;

        seg.Markers.Insert(insertIdx, marker);
        return marker;
    }

    /// <summary>
    /// Updates MusicTrack playlist SrcDuration values when a WEM's audio length can be parsed, skipping Source Plugins
    /// and sources whose StreamType does not match <paramref name="expectedStreamType"/> when specified.
    /// </summary>
    public static int SyncMusicTrackClipDurations(
        WwiseBank bank,
        uint sourceId,
        byte[] wemBytes,
        StreamType.StreamTypeInner? expectedStreamType = null)
    {
        if (bank?.HIRC == null || sourceId == 0 || wemBytes is not { Length: > 0 }) return 0;
        var info = WwiseMedia.GetAudioInfo(wemBytes);
        if (info == null) return 0;
        double duration = info.GetLength().TotalMilliseconds;
        if (!(duration > 0)) return 0;

        int updated = 0;
        foreach (var container in bank.HIRC.Items)
        {
            if (container.Item is not MusicTrack track) continue;
            bool matchesSource = track.Sources.Any(s =>
                !IsSourcePlugin(s) &&
                s.MediaInformation.SourceId == sourceId &&
                (!expectedStreamType.HasValue || s.StreamType.Value == expectedStreamType.Value));
            if (!matchesSource) continue;

            foreach (var clip in track.Playlist)
            {
                if (clip.SourceId != sourceId) continue;
                clip.SrcDuration = duration;
                updated++;
            }
        }
        return updated;
    }

    /// <summary>
    /// Adds or replaces an embedded WEM in the bank and syncs InMemoryMediaSize on referencing Sound/MusicTrack sources.
    /// </summary>
    public static EmbeddedFile AddOrReplaceEmbeddedWem(ME3Tweaks.Wwiser.WwiseBank bank, uint mediaId, byte[] wemBytes)
    {
        if (IsPrefetch(bank, mediaId))
            throw new InvalidOperationException("Replace the paired WwiseStream to update its prefetch.");
        var file = StoreMedia(bank, mediaId, wemBytes);
        SyncMusicTrackClipDurations(bank, mediaId, wemBytes, StreamType.StreamTypeInner.DataBnk);
        return file;
    }

    public static bool IsPrefetch(WwiseBank bank, uint id) =>
        bank?.HIRC?.Items.Any(item => GetMediaSources(item.Item).Any(source => !IsSourcePlugin(source) &&
            source.MediaInformation.SourceId == id && source.StreamType.Value == StreamType.StreamTypeInner.PrefetchStreaming)) == true;

    /// <summary>
    /// Sets a source up to use the bank's prefetch of its stream, including a partial one left behind when the last
    /// source using it was deleted. Returns false when the bank has none.
    /// </summary>
    public static bool UseExistingPrefetch(WwiseBank bank, BankSourceData source)
    {
        uint id = source.MediaInformation.SourceId;
        byte[] media = bank.EmbeddedFiles.FirstOrDefault(f => f.Id == id)?.Data;
        if (!IsPrefetch(bank, id) && (media == null || !WwiseMedia.IsPreload(media))) return false;
        source.StreamType.Value = StreamType.StreamTypeInner.PrefetchStreaming;
        source.Plugin.PluginId = WwiseBankFactory.VorbisPluginId;
        source.MediaInformation.InMemoryMediaSize = (uint)(media?.Length ?? 0);
        return true;
    }

    /// <summary>Rebuilds the bank half of a paired edit. The caller must stage the same complete WEM for Apply.</summary>
    public static void SetPrefetch(WwiseBank bank, uint id, byte[] wem, int targetBytes)
    {
        if (id == 0 || !IsPrefetch(bank, id)) throw new InvalidOperationException("Expected a prefetched source.");
        byte[] prefix = WwiseMedia.CreatePrefetch(wem, targetBytes);
        StoreMedia(bank, id, prefix);
        double duration = WwiseMedia.GetAudioInfo(wem).GetLength().TotalMilliseconds;
        foreach (var container in bank.HIRC.Items)
        {
            foreach (var source in GetMediaSources(container.Item))
            {
                if (IsSourcePlugin(source) || source.MediaInformation.SourceId != id ||
                    source.StreamType.Value != StreamType.StreamTypeInner.PrefetchStreaming) continue;
                source.Plugin.PluginId = WwiseBankFactory.VorbisPluginId;
                if (container.Item is MusicTrack track)
                    foreach (var clip in track.Playlist.Where(c => c.SourceId == id)) clip.SrcDuration = duration;
            }
        }
    }

    internal static EmbeddedFile StoreMedia(WwiseBank bank, uint mediaId, byte[] wemBytes)
    {
        var existing = bank.EmbeddedFiles.FirstOrDefault(f => f.Id == mediaId);
        if (existing != null)
        {
            existing.Data = wemBytes;
        }
        else
        {
            existing = new EmbeddedFile { Id = mediaId, Data = wemBytes };
            bank.EmbeddedFiles.Add(existing);
        }

        SyncEmbeddedMediaSize(bank, mediaId, (uint)wemBytes.Length);
        return existing;
    }

    public static bool RemoveEmbeddedWem(ME3Tweaks.Wwiser.WwiseBank bank, uint mediaId) =>
        !IsPrefetch(bank, mediaId) && bank.EmbeddedFiles.RemoveAll(f => f.Id == mediaId) > 0;

    public static int SyncEmbeddedMediaSize(ME3Tweaks.Wwiser.WwiseBank bank, uint mediaId, uint newSize)
    {
        if (bank?.HIRC == null) return 0;
        int updated = 0;
        foreach (var item in bank.HIRC.Items)
        {
            foreach (var src in GetMediaSources(item.Item))
            {
                if (IsSourcePlugin(src)) continue;
                if (src.MediaInformation.SourceId == mediaId &&
                    src.StreamType.Value != StreamType.StreamTypeInner.Streaming)
                {
                    src.MediaInformation.InMemoryMediaSize = newSize;
                    updated++;
                }
            }
        }
        return updated;
    }

    /// <summary>
    /// One-click creation of a Sound + Play Action + Event chain in the bank.
    /// Returns (eventItem, actionItem, soundItem).
    /// </summary>
    public static (HircItemContainer EventItem, HircItemContainer ActionItem, HircItemContainer SoundItem)
        CreateSoundEventChain(ME3Tweaks.Wwiser.WwiseBank bank, string eventName, uint sourceId,
            StreamType.StreamTypeInner streamType, uint inMemoryMediaSize, uint overrideBusId = 0, uint parentId = 0)
    {
        bank.HIRC ??= new HierarchyChunk { Items = [] };

        uint eventId = string.IsNullOrWhiteSpace(eventName)
            ? WwiseBankFactory.GenerateUniqueId(bank)
            : WwiseHelper.GetId(eventName);

        uint soundId = WwiseBankFactory.GenerateUniqueId(bank);
        var soundItem = WwiseBankFactory.CreateSound(soundId, sourceId, streamType, inMemoryMediaSize, parentId, overrideBusId);
        bank.HIRC.Items.Add(soundItem);
        if (parentId != 0)
            AddChildToContainer(FindItem(bank, parentId, WwiseHircNamespace.AudioNode)?.Item, soundId);

        uint actionId = WwiseBankFactory.GenerateUniqueId(bank);
        var actionItem = WwiseBankFactory.CreateAction(actionId, ActionTypeValue.Play, soundId,
            WwiseActionScope.GameObject, bank.BKHD.SoundBankId);
        bank.HIRC.Items.Add(actionItem);

        // If an event with this hashed name already exists, append the action to it instead of duplicating its ID.
        var existingEvent = FindItem(bank, eventId, WwiseHircNamespace.Event);
        if (existingEvent?.Item is Event ev)
        {
            ev.ActionIds.Add(actionId);
            return (existingEvent, actionItem, soundItem);
        }

        var eventItem = WwiseBankFactory.CreateEvent(eventId, actionId);
        bank.HIRC.Items.Add(eventItem);
        return (eventItem, actionItem, soundItem);
    }

    /// <summary>
    /// Creates an Action + Event targeting an existing Sound, Container, or Music node (e.g. a Play or Stop event).
    /// If an Event with the hashed name already exists, appends the new Action to it.
    /// </summary>
    public static (HircItemContainer EventItem, HircItemContainer ActionItem) CreateEventForTarget(
        ME3Tweaks.Wwiser.WwiseBank bank,
        uint targetId,
        ActionTypeValue actionType,
        string eventName,
        WwiseActionScope scope = WwiseActionScope.GameObject)
    {
        bank.HIRC ??= new HierarchyChunk { Items = [] };

        uint eventId = string.IsNullOrWhiteSpace(eventName)
            ? WwiseBankFactory.GenerateUniqueId(bank)
            : WwiseHelper.GetId(eventName);

        uint actionId = WwiseBankFactory.GenerateUniqueId(bank);
        uint bankId = actionType is ActionTypeValue.Play or ActionTypeValue.PlayAndContinue ? bank.BKHD.SoundBankId : 0u;
        var actionItem = WwiseBankFactory.CreateAction(actionId, actionType, targetId, scope, bankId);
        bank.HIRC.Items.Add(actionItem);

        var existingEvent = FindItem(bank, eventId, WwiseHircNamespace.Event);
        if (existingEvent?.Item is Event ev)
        {
            ev.ActionIds.Add(actionId);
            return (existingEvent, actionItem);
        }

        var eventItem = WwiseBankFactory.CreateEvent(eventId, actionId);
        bank.HIRC.Items.Add(eventItem);
        return (eventItem, actionItem);
    }

    /// <summary>
    /// Sets or removes Volume (dB) and infinite Loop (PropId.Loop = 0) on a node's InitialParamsV62.
    /// </summary>
    public static void SetNodeVolumeAndLoop(IHasNode node, float? volumeDb = null, bool? loopIndefinitely = null)
    {
        if (node?.NodeBaseParameters?.InitialParams62 == null) return;
        var ip = node.NodeBaseParameters.InitialParams62;

        if (volumeDb.HasValue)
        {
            SetOrRemoveParam(ip, PropId.Volume,
                Math.Abs(volumeDb.Value) > 0.001f ? InitialParamsV62.ParameterValue.FromRawFloat(volumeDb.Value) : null);
        }

        if (loopIndefinitely.HasValue)
        {
            SetOrRemoveParam(ip, PropId.Loop,
                loopIndefinitely.Value ? InitialParamsV62.ParameterValue.FromRawUInt(0u) : null);
        }
    }

    public static bool IsLoopingIndefinitely(IHasNode node)
    {
        var ip = node?.NodeBaseParameters?.InitialParams62;
        if (ip == null) return false;
        int count = Math.Min(ip.ParameterIds.Count, ip.ParameterValues.Count);
        for (int i = 0; i < count; i++)
        {
            if (ip.ParameterIds[i].PropValue == PropId.Loop)
                return ip.ParameterValues[i].RawUInt == 0;
        }
        return false;
    }

    private static void SetOrRemoveParam(InitialParamsV62 ip, PropId propId, InitialParamsV62.ParameterValue value)
    {
        int count = Math.Min(ip.ParameterIds.Count, ip.ParameterValues.Count);
        for (int i = 0; i < count; i++)
        {
            if (ip.ParameterIds[i].PropValue == propId)
            {
                if (value == null)
                {
                    ip.ParameterIds.RemoveAt(i);
                    ip.ParameterValues.RemoveAt(i);
                }
                else
                {
                    ip.ParameterValues[i] = value;
                }
                return;
            }
        }

        if (value != null)
            ip.AddParameter(propId, value);
    }

    /// <summary>
    /// Adds a complete LE2/LE3 conversation dialogue line pair (VO_&lt;tlk&gt;_m_Play and VO_&lt;tlk&gt;_f_Play)
    /// directly into the bank. When <paramref name="templateSoundId"/> points to an existing Sound in the bank,
    /// the new Sound(s) are cloned from it so Actor-Mixer parenting, output bus, volume, RTPCs, and FX
    /// (such as helmet or holocomm filters) are inherited automatically.
    /// </summary>
    public static WwiseDialogueLineResult AddDialogueLinePair(
        ME3Tweaks.Wwiser.WwiseBank bank,
        int tlkStringRef,
        uint maleSourceId,
        uint femaleSourceId = 0,
        uint templateSoundId = 0,
        uint overrideBusId = 0,
        uint parentId = 0,
        float? volumeDb = null)
    {
        if (tlkStringRef <= 0) throw new ArgumentOutOfRangeException(nameof(tlkStringRef));
        if (maleSourceId == 0) throw new ArgumentOutOfRangeException(nameof(maleSourceId));
        var used = ReservedDialogueIds(bank);
        used.Add(RequireFreeDialogueEvent(bank, tlkStringRef, 'm'));
        used.Add(RequireFreeDialogueEvent(bank, tlkStringRef, 'f'));
        used.Add(maleSourceId);
        used.Add(femaleSourceId);
        var m = AddDialoguePath(bank, used, tlkStringRef, 'm', maleSourceId, 0, parentId, templateSoundId, overrideBusId, volumeDb);
        var f = AddDialoguePath(bank, used, tlkStringRef, 'f', femaleSourceId == 0 ? maleSourceId : femaleSourceId,
            0, parentId, templateSoundId, overrideBusId, volumeDb);
        return new(m.Event, f.Event, m.Action, f.Action, m.Sound, f.Sound);
    }

    public static HashSet<uint> ReservedDialogueIds(ME3Tweaks.Wwiser.WwiseBank bank)
    {
        var used = new HashSet<uint> { bank.BKHD.SoundBankId };
        foreach (var item in bank.HIRC?.Items ?? [])
        {
            used.Add(item.Item.Id);
            foreach (var source in GetMediaSources(item.Item)) used.Add(source.MediaInformation.SourceId);
        }
        foreach (var file in bank.EmbeddedFiles) used.Add(file.Id);
        return used;
    }

    private static uint RequireFreeDialogueEvent(ME3Tweaks.Wwiser.WwiseBank bank, int tlk, char sex)
    {
        string name = $"VO_{tlk}_{sex}_Play";
        uint id = WwiseHelper.GetId(name);
        if (FindItem(bank, id, HircType.Event) != null)
            throw new InvalidOperationException($"{name} already exists in this bank.");
        return id;
    }

    /// <summary>Even when the recording is shared each sex has its own playable Sound and Play.</summary>
    public static (HircItemContainer Event, HircItemContainer Action, HircItemContainer Sound) AddDialoguePath(
        ME3Tweaks.Wwiser.WwiseBank bank, ISet<uint> used, int tlk, char sex, uint sourceId, uint mediaSize,
        uint parentId, uint templateSoundId, uint overrideBusId, float? volumeDb)
    {
        if (tlk <= 0 || sex is not ('m' or 'f') || sourceId == 0)
            throw new ArgumentException("A dialogue path requires a TLK ID, sex and media ID.");
        uint eventId = RequireFreeDialogueEvent(bank, tlk, sex);
        used.Add(eventId);
        used.Add(sourceId);
        bank.HIRC ??= new HierarchyChunk { Items = [] };
        var soundItem = WwiseBankFactory.CreateSound(WwiseBankFactory.GenerateUniqueId(used), sourceId,
            StreamType.StreamTypeInner.Streaming, mediaSize);
        var sound = (WwiserSound)soundItem.Item;
        sound.BankSourceData.MediaInformation.Flags = MediaInformation.MediaInformationFlags.IsLanguageSpecific;
        if (templateSoundId != 0)
        {
            var template = FindItem(bank, templateSoundId, HircType.Sound);
            if (template?.Item is not WwiserSound) throw new InvalidOperationException("Missing template Sound.");
            var clone = WwiseBankFactory.DeepCloneHircItem(template, bank.BKHD.BankGeneratorVersion, bank.BKHD.FeedbackInBank);
            sound.NodeBaseParameters = ((WwiserSound)clone.Item).NodeBaseParameters;
        }
        var node = sound.NodeBaseParameters;
        if (parentId != 0) node.DirectParentId = parentId;
        if (overrideBusId != 0) node.OverrideBusId = overrideBusId;
        SetNodeVolumeAndLoop(sound, volumeDb, loopIndefinitely: false);
        AddChildToContainer(FindItem(bank, node.DirectParentId, WwiseHircNamespace.AudioNode)?.Item, sound.Id);
        var action = WwiseBankFactory.CreateAction(WwiseBankFactory.GenerateUniqueId(used), ActionTypeValue.Play,
            sound.Id, bankId: bank.BKHD.SoundBankId);
        var ev = WwiseBankFactory.CreateEvent(eventId, action.Item.Id);
        bank.HIRC.Items.AddRange([soundItem, action, ev]);
        return (ev, action, soundItem);
    }

    /// <summary>
    /// Fully renames and re-IDs a WwiseBank so a cloned vanilla bank can be safely reused without colliding
    /// with any vanilla Bank ID, HIRC IDs, embedded WEM IDs, or streaming Source IDs, while preserving all
    /// external references (such as Init.bnk Audio Buses, RTPC GameParameters, and Switch/State groups).
    /// </summary>
    public static WwiseBankReIdResult ReIdBank(ME3Tweaks.Wwiser.WwiseBank bank, WwiseBankReIdOptions options)
    {
        ArgumentNullException.ThrowIfNull(bank);
        options ??= new WwiseBankReIdOptions();

        uint oldBankId = bank.BKHD.SoundBankId;
        uint newBankId = !string.IsNullOrWhiteSpace(options.NewBankName)
            ? WwiseHelper.GetId(options.NewBankName.Trim())
            : oldBankId;

        var usedIds = new HashSet<uint>();
        if (options.ExistingExternalIds != null)
            foreach (uint id in options.ExistingExternalIds) usedIds.Add(id);
        usedIds.Add(oldBankId);
        usedIds.Add(newBankId);
        if (bank.HIRC?.Items != null)
            foreach (var item in bank.HIRC.Items) usedIds.Add(item.Item.Id);
        foreach (var emb in bank.EmbeddedFiles) usedIds.Add(emb.Id);
        if (bank.HIRC?.Items != null)
            foreach (var item in bank.HIRC.Items)
                foreach (var src in GetMediaSources(item.Item))
                    if (src.MediaInformation.SourceId != 0) usedIds.Add(src.MediaInformation.SourceId);

        if (options.EventIdOverrides != null)
            foreach (uint ov in options.EventIdOverrides.Values) usedIds.Add(ov);

        var hircIdMap = new Dictionary<uint, uint>();
        if (options.ReIdHircObjects && bank.HIRC?.Items != null)
        {
            // Assign explicit Event overrides first so an earlier non-Event sharing the same ID cannot shadow them.
            if (options.EventIdOverrides != null)
            {
                foreach (var container in bank.HIRC.Items)
                {
                    if (container.Item is not Event) continue;
                    uint oldId = container.Item.Id;
                    if (options.EventIdOverrides.TryGetValue(oldId, out uint explicitNewId) && explicitNewId != 0)
                        hircIdMap[oldId] = explicitNewId;
                }
            }

            foreach (var container in bank.HIRC.Items)
            {
                uint oldId = container.Item.Id;
                if (hircIdMap.ContainsKey(oldId)) continue;
                hircIdMap[oldId] = WwiseBankFactory.GenerateUniqueId(usedIds);
            }
        }

        var embeddedMap = new Dictionary<uint, uint>();
        var embeddedIdSet = new HashSet<uint>(bank.EmbeddedFiles.Select(f => f.Id));
        var prefetchIds = PrefetchIds(bank);
        if (options.ReIdEmbeddedMedia)
        {
            foreach (var file in bank.EmbeddedFiles)
            {
                // Keep the two halves together when only one re-ID option is enabled.
                if (prefetchIds.Contains(file.Id) &&
                    (!options.ReIdStreamingSources || options.LocalStreamIds?.Contains(file.Id) == false)) continue;
                if (embeddedMap.ContainsKey(file.Id)) continue;
                embeddedMap[file.Id] = WwiseBankFactory.GenerateUniqueId(usedIds);
            }
        }

        var streamMap = new Dictionary<uint, uint>();
        if (options.ReIdStreamingSources && bank.HIRC?.Items != null)
        {
            foreach (var container in bank.HIRC.Items)
            {
                foreach (var src in GetMediaSources(container.Item))
                {
                    if (IsSourcePlugin(src)) continue;
                    uint sid = src.MediaInformation.SourceId;
                    if (sid == 0 || streamMap.ContainsKey(sid) || (hircIdMap.ContainsKey(sid) && !prefetchIds.Contains(sid))) continue;
                    if (src.StreamType.Value == StreamType.StreamTypeInner.DataBnk) continue;
                    // Prefetch streaming shares its SourceId with an embedded prefetch WEM: reuse the same new ID!
                    if (embeddedMap.TryGetValue(sid, out uint mappedPrefetch))
                    {
                        streamMap[sid] = mappedPrefetch;
                    }
                    else if (!embeddedIdSet.Contains(sid))
                    {
                        streamMap[sid] = WwiseBankFactory.GenerateUniqueId(usedIds);
                    }
                }
            }
        }

        // Apply bank header & STID rename
        bank.BKHD.SoundBankId = newBankId;
        if (!string.IsNullOrWhiteSpace(options.NewBankName) && bank.STID?.BankIdToFilename != null)
        {
            string cleanName = options.NewBankName.Trim();
            foreach (var entry in bank.STID.BankIdToFilename)
            {
                if (entry.BankId == oldBankId)
                {
                    entry.BankId = newBankId;
                    entry.FileName = cleanName;
                    entry.StringLength = (byte)Math.Min(byte.MaxValue, cleanName.Length);
                }
            }
        }

        // Apply embedded media ID remapping
        foreach (var file in bank.EmbeddedFiles)
        {
            if (embeddedMap.TryGetValue(file.Id, out uint newMid))
                file.Id = newMid;
        }

        // Apply HIRC item IDs, internal references, and media source IDs
        if (bank.HIRC?.Items != null)
        {
            var namespaces = new HircRegistry(bank.HIRC.Items);
            foreach (var container in bank.HIRC.Items)
            {
                if (hircIdMap.TryGetValue(container.Item.Id, out uint newHircId))
                    container.Item.Id = newHircId;

                RewriteReferences(container.Item, namespaces, key => hircIdMap.GetValueOrDefault(key.Id, key.Id));
                if (container.Item is Action { BankData: { } data } && data.BankId == oldBankId)
                    data.BankId = newBankId;

                foreach (var src in GetMediaSources(container.Item))
                {
                    // Source Plugin SourceIds were already remapped via hircIdMap inside RewriteReferences above.
                    if (IsSourcePlugin(src)) continue;
                    uint sid = src.MediaInformation.SourceId;
                    if (sid == 0) continue;
                    if (src.StreamType.Value == StreamType.StreamTypeInner.DataBnk)
                    {
                        if (embeddedMap.TryGetValue(sid, out uint newMid))
                            src.MediaInformation.SourceId = newMid;
                    }
                    else
                    {
                        if (streamMap.TryGetValue(sid, out uint newSid))
                            src.MediaInformation.SourceId = newSid;
                        else if (embeddedMap.TryGetValue(sid, out uint newMid))
                            src.MediaInformation.SourceId = newMid;
                    }
                }

                if (container.Item is FxBase fxItem && fxItem.Media != null)
                {
                    foreach (var m in fxItem.Media)
                    {
                        if (embeddedMap.TryGetValue(m.SourceId, out uint newMid))
                            m.SourceId = newMid;
                    }
                }

                if (container.Item is MusicTrack mt)
                {
                    foreach (var clip in mt.Playlist)
                    {
                        if (streamMap.TryGetValue(clip.SourceId, out uint newSid))
                            clip.SourceId = newSid;
                        else if (embeddedMap.TryGetValue(clip.SourceId, out uint newMid))
                            clip.SourceId = newMid;
                    }
                }
            }
        }

        return new WwiseBankReIdResult
        {
            OldBankId = oldBankId,
            NewBankId = newBankId,
            HircIdMap = hircIdMap,
            EmbeddedMediaIdMap = embeddedMap,
            StreamSourceIdMap = streamMap
        };
    }

    /// <summary>
    /// Ensures parent->child Children lists and child->parent DirectParentId fields agree across the bank.
    /// A child's DirectParentId wins when it names a container in this bank: that container lists the child and no
    /// other does. Otherwise a container that lists the child becomes its parent.
    /// </summary>
    public static int FixHierarchySymmetry(ME3Tweaks.Wwiser.WwiseBank bank)
    {
        if (bank?.HIRC == null) return 0;
        int fixes = 0;
        var byId = bank.HIRC.Items
            .Where(i => GetHircNamespace(i.Type.Value) == WwiseHircNamespace.AudioNode)
            .GroupBy(i => i.Item.Id)
            .ToDictionary(g => g.Key, g => g.First().Item);

        var listedBy = new Dictionary<uint, List<HircItem>>();
        foreach (var item in byId.Values)
        {
            if (GetChildrenList(item) is not { } children) continue;
            foreach (uint cid in children.Distinct())
            {
                if (!listedBy.TryGetValue(cid, out var listers))
                    listedBy[cid] = listers = [];
                listers.Add(item);
            }
        }

        foreach (var item in byId.Values)
        {
            if (item is not IHasNode node) continue;
            var listers = listedBy.GetValueOrDefault(item.Id) ?? [];
            uint parentId = node.NodeBaseParameters.DirectParentId;
            HircItem parent = parentId != 0 && byId.TryGetValue(parentId, out var p) && CanHaveChildren(p) ? p : null;

            if (parent == null)
            {
                if (listers.Count == 0) continue;
                parent = listers[0];
                node.NodeBaseParameters.DirectParentId = parent.Id;
                fixes++;
            }
            else if (!listers.Contains(parent))
            {
                AddChildToContainer(parent, item.Id);
                fixes++;
            }

            foreach (var other in listers)
            {
                if (other == parent) continue;
                RemoveChildFromContainer(other, item.Id);
                fixes++;
            }
        }
        return fixes;
    }

    /// <summary>
    /// Synchronizes InMemoryMediaSize on all embedded/prefetch Sound and MusicTrack sources from EmbeddedFiles.
    /// </summary>
    public static int FixAllEmbeddedMediaSizes(ME3Tweaks.Wwiser.WwiseBank bank)
    {
        if (bank?.HIRC == null) return 0;
        var sizes = bank.EmbeddedFiles.GroupBy(f => f.Id).ToDictionary(g => g.Key, g => (uint)g.First().Data.Length);
        int fixes = 0;
        foreach (var item in bank.HIRC.Items)
        {
            foreach (var src in GetMediaSources(item.Item))
            {
                if (IsSourcePlugin(src)) continue;
                if (src.StreamType.Value != StreamType.StreamTypeInner.Streaming &&
                    sizes.TryGetValue(src.MediaInformation.SourceId, out uint expected) &&
                    src.MediaInformation.InMemoryMediaSize != expected)
                {
                    src.MediaInformation.InMemoryMediaSize = expected;
                    fixes++;
                }
            }
        }
        return fixes;
    }

    public static HashSet<uint> PrefetchIds(WwiseBank bank) =>
        (bank.HIRC?.Items ?? []).SelectMany(i => GetMediaSources(i.Item))
            .Where(s => !IsSourcePlugin(s) && s.StreamType.Value == StreamType.StreamTypeInner.PrefetchStreaming)
            .Select(s => s.MediaInformation.SourceId).ToHashSet();

    /// <summary>
    /// Validates a WwiseBank for structural, reference, media, and optionally serialization integrity.
    /// Set <paramref name="runSerializationCheck"/> to false for fast live UI validation while editing,
    /// and true before applying/saving to the package.
    /// </summary>
    public static List<WwiseValidationIssue> Validate(
        ME3Tweaks.Wwiser.WwiseBank bank,
        ISet<uint> knownPackageStreamIds = null,
        ISet<uint> knownPackageEventIds = null,
        bool runSerializationCheck = true,
        Func<uint, string> resolveExternalHirc = null,
        Func<uint, byte[], long, WwiseValidationIssue> checkPrefetchStream = null)
    {
        var issues = new List<WwiseValidationIssue>();
        if (bank == null)
        {
            issues.Add(new(WwiseValidationSeverity.Error, "Bank is null."));
            return issues;
        }

        // Duplicate embedded media IDs
        foreach (var grp in bank.EmbeddedFiles.GroupBy(f => f.Id).Where(g => g.Count() > 1))
        {
            issues.Add(new(WwiseValidationSeverity.Error,
                $"Duplicate embedded WEM ID 0x{grp.Key:X8} ({grp.Count()} entries). Embedded IDs must be unique.", grp.Key));
        }

        var mediaById = bank.EmbeddedFiles.GroupBy(f => f.Id).ToDictionary(g => g.Key, g => g.First());
        var prefetchIds = PrefetchIds(bank);
        foreach (uint id in prefetchIds)
        {
            if (id == 0 || !mediaById.TryGetValue(id, out var file) || file.Data is not { Length: > 0 })
            {
                issues.Add(new(WwiseValidationSeverity.Error, $"Missing embedded prefetch for source 0x{id:X8}.", id));
                continue;
            }
            try
            {
                long size = WwiseMedia.PrefetchRecordingSize(file.Data);
                if (checkPrefetchStream?.Invoke(id, file.Data, size) is { } issue) issues.Add(issue);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                issues.Add(new(WwiseValidationSeverity.Error, $"Invalid prefetch 0x{id:X8}: {ex.Message}", id));
            }
        }

        if (bank.HIRC?.Items != null)
        {
            // Duplicate HIRC IDs within the same Wwise object namespace (CAkAudioLibIndex).
            // Objects in distinct namespaces (e.g., AuxiliaryBus and FxShareSet sharing an FNV-1 name hash
            // in Init.bnk) are completely valid in Wwise and must not be flagged as duplicates.
            foreach (var grp in bank.HIRC.Items.GroupBy(GetHircKey).Where(g => g.Count() > 1))
            {
                issues.Add(new(WwiseValidationSeverity.Error,
                    $"Duplicate HIRC ID {grp.Key.Id} in {grp.Key.Namespace} namespace ({grp.Count()} items of types {string.Join(", ", grp.Select(x => x.Type.Value))}).",
                    grp.Key.Id, ObjectKey: grp.Key));
            }

            var itemsByKey = new Dictionary<WwiseHircKey, HircItemContainer>(bank.HIRC.Items.Count);
            var anyIds = new HashSet<uint>(bank.HIRC.Items.Count);
            foreach (var c in bank.HIRC.Items)
            {
                itemsByKey.TryAdd(GetHircKey(c), c);
                anyIds.Add(c.Item.Id);
            }

            foreach (var container in bank.HIRC.Items)
            {
                var item = container.Item;
                var key = GetHircKey(container);
                switch (item)
                {
                    case Event ev:
                        if (ev.ActionIds.Count == 0)
                            issues.Add(new(WwiseValidationSeverity.Warning, $"Event {ev.Id} has no actions.", ev.Id, ObjectKey: key));
                        foreach (uint aid in ev.ActionIds)
                        {
                            if (!itemsByKey.ContainsKey(new WwiseHircKey(aid, WwiseHircNamespace.Action)))
                                issues.Add(new(WwiseValidationSeverity.Warning, $"Event {ev.Id} references missing Action {aid}.", ev.Id, ObjectKey: key));
                        }
                        if (knownPackageEventIds != null && !knownPackageEventIds.Contains(ev.Id))
                            issues.Add(new(WwiseValidationSeverity.Info,
                                $"HIRC Event {ev.Id} has no matching WwiseEvent export in this package.", ev.Id, ObjectKey: key));
                        break;

                    case Action act:
                        if (act.Type.Value is ActionTypeValue.Play or ActionTypeValue.PlayAndContinue or ActionTypeValue.Stop or ActionTypeValue.Pause or ActionTypeValue.Resume)
                        {
                            if (act.TargetId == 0)
                                issues.Add(new(WwiseValidationSeverity.Warning, $"Action {act.Id} ({act.Type.Value}) has TargetId = 0.", act.Id, ObjectKey: key));
                            else if (!itemsByKey.ContainsKey(new WwiseHircKey(act.TargetId, act.IsBus ? WwiseHircNamespace.Bus : WwiseHircNamespace.AudioNode))
                                     && !anyIds.Contains(act.TargetId))
                            {
                                string resolved = resolveExternalHirc?.Invoke(act.TargetId);
                                issues.Add(new(WwiseValidationSeverity.Info,
                                    !string.IsNullOrEmpty(resolved)
                                        ? $"Action {act.Id} ({act.Type.Value}) targets {resolved}."
                                        : $"Action {act.Id} ({act.Type.Value}) targets external/missing object {act.TargetId}.", act.Id, ObjectKey: key));
                            }
                        }
                        break;

                    case MusicSegment seg:
                        if ((bank.BKHD == null || bank.BKHD.BankGeneratorVersion >= 126) &&
                            seg.RawFallbackData is not { Length: > 0 })
                        {
                            bool validDur = double.IsFinite(seg.Duration) && seg.Duration >= 0;
                            if (!validDur)
                            {
                                issues.Add(new(WwiseValidationSeverity.Warning,
                                    FormattableString.Invariant($"MusicSegment {seg.Id} has an invalid Duration ({seg.Duration})."),
                                    seg.Id, ObjectKey: key));
                            }

                            if (!HasStandardEntryAndExitCues(seg))
                            {
                                issues.Add(new(WwiseValidationSeverity.Warning,
                                    $"MusicSegment {seg.Id} is missing standard Entry Cue ({WwiseBankFactory.EntryCueMarkerId}) or Exit Cue ({WwiseBankFactory.ExitCueMarkerId}) markers at the start/end of its marker list, or has duplicate reserved cue IDs.",
                                    seg.Id, ObjectKey: key));
                            }
                            else
                            {
                                double entryPos = seg.Markers[0].Position;
                                double exitPos = seg.Markers[^1].Position;
                                if (!double.IsFinite(entryPos))
                                    issues.Add(new(WwiseValidationSeverity.Warning,
                                        $"MusicSegment {seg.Id} Entry Cue position is not a finite number.", seg.Id, ObjectKey: key));
                                else if (entryPos < -0.01)
                                    issues.Add(new(WwiseValidationSeverity.Warning,
                                        FormattableString.Invariant($"MusicSegment {seg.Id} Entry Cue ({entryPos:0.##} ms) is negative."), seg.Id, ObjectKey: key));

                                if (!double.IsFinite(exitPos))
                                    issues.Add(new(WwiseValidationSeverity.Warning,
                                        $"MusicSegment {seg.Id} Exit Cue position is not a finite number.", seg.Id, ObjectKey: key));
                                else
                                {
                                    if (double.IsFinite(entryPos) && exitPos < entryPos - 0.01)
                                        issues.Add(new(WwiseValidationSeverity.Warning,
                                            FormattableString.Invariant($"MusicSegment {seg.Id} Exit Cue ({exitPos:0.##} ms) is before Entry Cue ({entryPos:0.##} ms)."), seg.Id, ObjectKey: key));
                                    if (validDur && exitPos > seg.Duration + 0.01)
                                        issues.Add(new(WwiseValidationSeverity.Warning,
                                            FormattableString.Invariant($"MusicSegment {seg.Id} Exit Cue ({exitPos:0.##} ms) exceeds Segment Duration ({seg.Duration:0.##} ms)."), seg.Id, ObjectKey: key));
                                }

                                double prevCustomPos = double.NegativeInfinity;
                                bool reportedOrder = false;
                                for (int i = 1; i < seg.Markers.Count - 1; i++)
                                {
                                    double pos = seg.Markers[i].Position;
                                    if (!double.IsFinite(pos))
                                    {
                                        issues.Add(new(WwiseValidationSeverity.Warning,
                                            $"MusicSegment {seg.Id} custom cue #{i} has a non-finite position.", seg.Id, ObjectKey: key));
                                    }
                                    else
                                    {
                                        if (!reportedOrder && pos < prevCustomPos - 0.01)
                                        {
                                            issues.Add(new(WwiseValidationSeverity.Warning,
                                                $"MusicSegment {seg.Id} custom cues are not in chronological order.", seg.Id, ObjectKey: key));
                                            reportedOrder = true;
                                        }
                                        if (pos > prevCustomPos)
                                            prevCustomPos = pos;
                                    }
                                }
                            }
                        }
                        break;
                }

                // Parent/child symmetry (AudioNode hierarchy)
                if (item is IHasNode hasNode && hasNode.NodeBaseParameters.DirectParentId != 0 &&
                    itemsByKey.TryGetValue(new WwiseHircKey(hasNode.NodeBaseParameters.DirectParentId, WwiseHircNamespace.AudioNode), out var parentContainer))
                {
                    var parentChildren = GetChildrenList(parentContainer.Item);
                    if (parentChildren != null && !parentChildren.Contains(item.Id))
                    {
                        issues.Add(new(WwiseValidationSeverity.Warning,
                            $"{container.Type.Value} {item.Id} sets DirectParentId={parentContainer.Item.Id}, but parent does not list it in Children.",
                            item.Id, "FixSymmetry", key));
                    }
                }

                if (GetChildrenList(item) is { } listedChildren)
                {
                    foreach (uint cid in listedChildren)
                    {
                        if (itemsByKey.TryGetValue(new WwiseHircKey(cid, WwiseHircNamespace.AudioNode), out var childContainer) &&
                            childContainer.Item is IHasNode childNode &&
                            childNode.NodeBaseParameters.DirectParentId != item.Id)
                        {
                            issues.Add(new(WwiseValidationSeverity.Warning,
                                $"{container.Type.Value} {item.Id} lists child {cid} in Children, but that child sets DirectParentId={childNode.NodeBaseParameters.DirectParentId}.",
                                item.Id, "FixSymmetry", key));
                        }
                    }
                }

                // Media source checks
                foreach (var src in GetMediaSources(item))
                {
                    uint sid = src.MediaInformation.SourceId;
                    if (IsSourcePlugin(src))
                    {
                        // Source plugins (e.g. Wwise Silence) reference a HIRC FxCustom/FxShareSet ID via SourceId, not a WEM file.
                        if (sid != 0 &&
                            !itemsByKey.ContainsKey(new WwiseHircKey(sid, WwiseHircNamespace.FxCustom)) &&
                            !itemsByKey.ContainsKey(new WwiseHircKey(sid, WwiseHircNamespace.FxShareSet)))
                        {
                            string resolved = resolveExternalHirc?.Invoke(sid);
                            issues.Add(new(WwiseValidationSeverity.Info,
                                !string.IsNullOrEmpty(resolved)
                                    ? $"{container.Type.Value} {item.Id} references Source Plugin FX {resolved}."
                                    : $"{container.Type.Value} {item.Id} references external/missing Source Plugin FX {sid}.", item.Id, ObjectKey: key));
                        }
                        continue;
                    }

                    if (sid == 0)
                    {
                        issues.Add(new(WwiseValidationSeverity.Warning, $"{container.Type.Value} {item.Id} has SourceId = 0.", item.Id, ObjectKey: key));
                        continue;
                    }

                    bool prefetch = src.StreamType.Value == StreamType.StreamTypeInner.PrefetchStreaming;
                    if (!prefetch && (prefetchIds.Contains(sid) || src.MediaInformation.Flags.HasFlag(MediaInformation.MediaInformationFlags.Prefetch)
                        || mediaById.TryGetValue(sid, out var media) && WwiseMedia.IsPreload(media.Data)))
                        issues.Add(new(WwiseValidationSeverity.Error, $"Source 0x{sid:X8} has conflicting prefetch and stream types.", item.Id, ObjectKey: key));
                    if (prefetch && src.Plugin.PluginId != WwiseBankFactory.VorbisPluginId)
                        issues.Add(new(WwiseValidationSeverity.Error, $"Prefetch 0x{sid:X8} requires the Vorbis codec.", item.Id, ObjectKey: key));

                    if (src.StreamType.Value == StreamType.StreamTypeInner.DataBnk)
                    {
                        if (!mediaById.TryGetValue(sid, out var emb))
                        {
                            issues.Add(new(WwiseValidationSeverity.Warning,
                                $"{container.Type.Value} {item.Id} references embedded WEM 0x{sid:X8} which is not in this bank.", item.Id, ObjectKey: key));
                        }
                        else if (src.MediaInformation.InMemoryMediaSize != emb.Data.Length)
                        {
                            issues.Add(new(WwiseValidationSeverity.Warning,
                                $"{container.Type.Value} {item.Id} InMemoryMediaSize ({src.MediaInformation.InMemoryMediaSize}) does not match embedded WEM size ({emb.Data.Length}).",
                                item.Id, "FixMediaSizes", key));
                        }
                    }
                    else if (src.StreamType.Value == StreamType.StreamTypeInner.PrefetchStreaming)
                    {
                        if (mediaById.TryGetValue(sid, out var emb) && src.MediaInformation.InMemoryMediaSize != emb.Data?.Length)
                        {
                            issues.Add(new(WwiseValidationSeverity.Error,
                                $"{container.Type.Value} {item.Id} prefetch InMemoryMediaSize ({src.MediaInformation.InMemoryMediaSize}) does not match embedded prefetch WEM size ({emb.Data?.Length}).",
                                item.Id, "FixMediaSizes", key));
                        }
                        if (knownPackageStreamIds != null && !knownPackageStreamIds.Contains(sid))
                        {
                            issues.Add(new(WwiseValidationSeverity.Info,
                                $"{container.Type.Value} {item.Id} references streaming WEM 0x{sid:X8} not found as a WwiseStream export in this package.", item.Id, ObjectKey: key));
                        }
                    }
                    else if (knownPackageStreamIds != null && !knownPackageStreamIds.Contains(sid))
                    {
                        issues.Add(new(WwiseValidationSeverity.Info,
                            $"{container.Type.Value} {item.Id} references streaming WEM 0x{sid:X8} not found as a WwiseStream export in this package.", item.Id, ObjectKey: key));
                    }
                }
            }
        }

        // Dry-run serialization check (skipped during live UI refreshes for responsiveness)
        if (runSerializationCheck)
        {
            try
            {
                using var ms = new MemoryStream();
                WwiseBankSerializer.Serialize(bank, ms);
            }
            catch (Exception ex)
            {
                issues.Add(new(WwiseValidationSeverity.Error, $"Serialization failed: {ex.Message}"));
            }
        }

        return issues;
    }
}
