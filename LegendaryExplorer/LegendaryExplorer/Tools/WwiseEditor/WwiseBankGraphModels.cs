using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using FontAwesome5;
using LegendaryExplorer.Misc;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using ME3Tweaks.Wwiser;
using ME3Tweaks.Wwiser.Model.Action;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;
using ME3Tweaks.Wwiser.Model.ParameterNode;
using Action = ME3Tweaks.Wwiser.Model.Hierarchy.Action;
using Sound = ME3Tweaks.Wwiser.Model.Hierarchy.Sound;
using WwiserBank = ME3Tweaks.Wwiser.WwiseBank;

namespace LegendaryExplorer.Tools.WwiseEditor;

public enum WwiseGraphScopeMode
{
    SelectedFlow,
    FullBank
}

public sealed record WwiseExternalHircRef(ExportEntry BankExport, uint HircId, HircType Type);

/// <summary>
/// Fast, zero-deserialization index of all HIRC object IDs and types defined across every WwiseBank export
/// in a package, built by scanning raw HIRC chunk headers (~1-2 ms for an entire package).
/// Used to resolve cross-bank references such as global Stop actions or shared Bus/FX targets.
/// </summary>
public sealed class WwisePackageCrossBankIndex
{
    public static readonly WwisePackageCrossBankIndex Empty = new();

    private readonly Dictionary<uint, List<WwiseExternalHircRef>> refsByHircId = [];

    public IEnumerable<uint> AllHircIds => refsByHircId.Keys;

    public static WwisePackageCrossBankIndex Build(IMEPackage package)
    {
        var idx = new WwisePackageCrossBankIndex();
        if (package == null) return idx;

        foreach (var exp in package.Exports)
        {
            if (exp.IsDefaultObject || exp.ClassName != "WwiseBank") continue;
            try
            {
                var bin = exp.GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>();
                byte[] data = bin?.BnkFile;
                if (data == null || data.Length < 16) continue;
                foreach (var (id, hType) in ScanRawBankHircHeaders(data, exp.Game))
                {
                    if (!idx.refsByHircId.TryGetValue(id, out var list))
                        idx.refsByHircId[id] = list = [];
                    if (!list.Any(r => r.BankExport == exp && r.Type == hType))
                        list.Add(new WwiseExternalHircRef(exp, id, hType));
                }
            }
            catch
            {
                // Skip unreadable/corrupt banks without breaking indexing of the rest of the package
            }
        }

        return idx;
    }

    /// <summary>
    /// Scans a raw SoundBank's HIRC chunk item headers (type + length + id) without running BinarySerializer.
    /// Skips dead OT ME2 v38 banks in LE2 packages.
    /// </summary>
    public static IEnumerable<(uint Id, HircType Type)> ScanRawBankHircHeaders(byte[] data, MEGame game = MEGame.Unknown)
    {
        if (data == null || data.Length < 16) yield break;
        if (data[0] != (byte)'B' || data[1] != (byte)'K' || data[2] != (byte)'H' || data[3] != (byte)'D')
            yield break;

        uint version = 0;
        int pos = 0;
        while (pos + 8 <= data.Length)
        {
            uint tag = BitConverter.ToUInt32(data, pos);
            uint chunkSize = BitConverter.ToUInt32(data, pos + 4);
            int payloadStart = pos + 8;
            if (payloadStart > data.Length) yield break;

            if (tag == 0x44484B42 && payloadStart + 4 <= data.Length) // "BKHD"
            {
                version = BitConverter.ToUInt32(data, payloadStart);
                if (game == MEGame.LE2 && version == 38)
                    yield break;
            }
            else if (tag == 0x43524948 && payloadStart + 4 <= data.Length) // "HIRC"
            {
                int cur = payloadStart + 4;
                int end = (int)Math.Min(data.Length, (long)payloadStart + chunkSize);
                bool wideHeader = version > 0 && version <= 48;
                int headerBytes = wideHeader ? 8 : 5;
                while (cur + headerBytes + 4 <= end)
                {
                    uint rawType = wideHeader ? BitConverter.ToUInt32(data, cur) : data[cur];
                    if (version > 126 && rawType > 0x0f) rawType += 2;
                    var hType = (HircType)rawType;
                    uint itemLen = BitConverter.ToUInt32(data, cur + (wideHeader ? 4 : 1));
                    if (itemLen < 4 || (long)cur + headerBytes + itemLen > end) break;
                    uint id = BitConverter.ToUInt32(data, cur + headerBytes);
                    if (id != 0)
                        yield return (id, hType);
                    cur += headerBytes + (int)itemLen;
                }
                yield break;
            }

            long nextPos = (long)payloadStart + chunkSize;
            if (nextPos <= pos || nextPos > data.Length) yield break;
            pos = (int)nextPos;
        }
    }

    public List<WwiseExternalHircRef> FindOtherBanks(uint hircId, ExportEntry excludeBank = null)
    {
        if (hircId == 0 || !refsByHircId.TryGetValue(hircId, out var list) || list.Count == 0)
            return [];
        if (excludeBank == null) return list;
        var filtered = new List<WwiseExternalHircRef>(list.Count);
        foreach (var r in list)
            if (r.BankExport != excludeBank) filtered.Add(r);
        return filtered;
    }

    public IEnumerable<WwiseExternalHircRef> GetAllOtherBankRefs(ExportEntry excludeBank = null)
    {
        foreach (var list in refsByHircId.Values)
        {
            foreach (var r in list)
            {
                if (excludeBank == null || r.BankExport != excludeBank)
                    yield return r;
            }
        }
    }

    public string FormatExternalSummary(uint hircId, ExportEntry excludeBank = null, WwiseNameResolver names = null)
    {
        var matches = FindOtherBanks(hircId, excludeBank);
        if (matches.Count == 0) return null;

        var first = matches[0];
        var (typeLabel, _, _) = WwiseGraphNode.GetPresentation(first.Type);
        string objName = names != null && names.TryResolve(hircId, out string rn)
            ? $"{rn} ({typeLabel} {hircId})"
            : $"{typeLabel} {hircId}";

        if (matches.Count == 1)
            return $"{objName} in '{first.BankExport.ObjectName.Instanced}' (#{first.BankExport.UIndex})";

        string banks = string.Join(", ", matches.Take(3).Select(m => $"'{m.BankExport.ObjectName.Instanced}'"));
        if (matches.Count > 3) banks += $" +{matches.Count - 3} more";
        return $"{objName} in {banks}";
    }
}

public sealed record WwiseScopedGraphSelection(
    HashSet<uint> HircIds,
    uint? FocusHircId,
    int TotalReachableCount,
    bool WasTruncated,
    string ScopeTitle,
    HashSet<WwiseHircKey> HircKeys = null,
    WwiseHircKey? FocusHircKey = null);

/// <summary>
/// Precomputed O(V + E) adjacency and reverse-reference index for a WwiseBank,
/// enabling sub-millisecond scoped graph traversal and Contents &amp; References queries even on 3,000+ node banks.
/// All lookups are namespace-aware (<see cref="WwiseHircKey"/>) so objects in distinct Wwise registries that share
/// an FNV-1 ID (such as AuxiliaryBus and FxShareSet in Init.bnk) never collide or shadow each other.
/// </summary>
public sealed class WwiseBankGraphIndex
{
    public static readonly WwiseBankGraphIndex Empty = new();

    public Dictionary<WwiseHircKey, HircItemContainer> ItemsByKey { get; } = [];
    public Dictionary<uint, HircItemContainer> ItemsById { get; } = [];
    public Dictionary<uint, List<HircItemContainer>> ItemsByIdAll { get; } = [];
    public Dictionary<uint, List<uint>> EventsByActionId { get; } = [];
    public Dictionary<uint, List<uint>> ActionsByTargetId { get; } = [];
    public Dictionary<WwiseHircKey, List<WwiseHircKey>> ActionsByTargetKey { get; } = [];
    public Dictionary<uint, List<uint>> ChildrenByParentId { get; } = [];
    public Dictionary<WwiseHircKey, List<WwiseHircKey>> ChildrenByParentKey { get; } = [];
    public Dictionary<uint, uint> ParentByChildId { get; } = [];
    public Dictionary<WwiseHircKey, WwiseHircKey> ParentByChildKey { get; } = [];
    public Dictionary<uint, List<uint>> BusUsersByBusId { get; } = [];
    public Dictionary<WwiseHircKey, List<WwiseHircKey>> BusUsersByBusKey { get; } = [];
    public Dictionary<uint, List<uint>> ShareSetUsersById { get; } = [];
    public Dictionary<WwiseHircKey, List<WwiseHircKey>> ShareSetUsersByKey { get; } = [];
    public Dictionary<uint, List<uint>> ItemsBySourceId { get; } = [];
    public Dictionary<uint, List<WwiseHircKey>> ItemsBySourceKey { get; } = [];
    public List<uint> EventIds { get; } = [];
    public int TotalHircCount { get; private set; }

    public WwiseHircKey? ResolveKey(uint id, HircType? hintType = null)
    {
        if (id == 0) return null;
        if (hintType.HasValue)
        {
            var hinted = new WwiseHircKey(id, WwiseBankOperations.GetHircNamespace(hintType.Value));
            if (ItemsByKey.ContainsKey(hinted)) return hinted;
        }
        return ItemsById.TryGetValue(id, out var c) ? WwiseBankOperations.GetHircKey(c) : null;
    }

    public WwiseHircKey? ResolveFxKey(uint fxId, bool isShareSet)
    {
        if (fxId == 0) return null;
        var primary = new WwiseHircKey(fxId, isShareSet ? WwiseHircNamespace.FxShareSet : WwiseHircNamespace.FxCustom);
        if (ItemsByKey.ContainsKey(primary)) return primary;
        var fallback = new WwiseHircKey(fxId, isShareSet ? WwiseHircNamespace.FxCustom : WwiseHircNamespace.FxShareSet);
        return ItemsByKey.ContainsKey(fallback) ? fallback : primary;
    }

    public static WwiseBankGraphIndex Build(WwiserBank bank)
    {
        var idx = new WwiseBankGraphIndex();
        if (bank?.HIRC?.Items == null) return idx;
        idx.TotalHircCount = bank.HIRC.Items.Count;

        foreach (var c in bank.HIRC.Items)
        {
            var key = WwiseBankOperations.GetHircKey(c);
            idx.ItemsByKey.TryAdd(key, c);
            idx.ItemsById.TryAdd(c.Item.Id, c);
            if (!idx.ItemsByIdAll.TryGetValue(c.Item.Id, out var allList))
                idx.ItemsByIdAll[c.Item.Id] = allList = [];
            allList.Add(c);
            if (c.Item is Event) idx.EventIds.Add(c.Item.Id);
        }

        static void AddUnique<TKey, TVal>(Dictionary<TKey, List<TVal>> dict, TKey key, TVal val)
        {
            if (!dict.TryGetValue(key, out var list))
                dict[key] = list = [];
            if (!list.Contains(val)) list.Add(val);
        }

        void AddShareSetUser(WwiseHircKey targetKey, WwiseHircKey ownerKey)
        {
            if (targetKey.Id == 0) return;
            AddUnique(idx.ShareSetUsersByKey, targetKey, ownerKey);
            AddUnique(idx.ShareSetUsersById, targetKey.Id, ownerKey.Id);
        }

        void AddBusUser(uint busId, WwiseHircKey ownerKey)
        {
            if (busId == 0) return;
            AddUnique(idx.BusUsersByBusKey, new WwiseHircKey(busId, WwiseHircNamespace.Bus), ownerKey);
            AddUnique(idx.BusUsersByBusId, busId, ownerKey.Id);
        }

        void AddFxRef(uint fxId, bool isShareSet, WwiseHircKey ownerKey)
        {
            if (fxId == 0) return;
            var fxKey = idx.ResolveFxKey(fxId, isShareSet) ?? new WwiseHircKey(fxId, isShareSet ? WwiseHircNamespace.FxShareSet : WwiseHircNamespace.FxCustom);
            AddShareSetUser(fxKey, ownerKey);
        }

        void IndexStateChunk(ME3Tweaks.Wwiser.Model.State.StateChunk stateChunk, WwiseHircKey ownerKey)
        {
            if (stateChunk?.GroupChunks == null) return;
            foreach (var gc in stateChunk.GroupChunks)
            {
                if (gc.StateGroup?.States == null) continue;
                foreach (var st in gc.StateGroup.States)
                    if (st.StateInstanceId != 0)
                        AddShareSetUser(new WwiseHircKey(st.StateInstanceId, WwiseHircNamespace.State), ownerKey);
            }
        }

        foreach (var c in bank.HIRC.Items)
        {
            var item = c.Item;
            uint id = item.Id;
            var ownerKey = WwiseBankOperations.GetHircKey(c);

            switch (item)
            {
                case Event ev:
                    foreach (uint aid in ev.ActionIds)
                        if (aid != 0) AddUnique(idx.EventsByActionId, aid, id);
                    break;
                case Action act:
                    if (act.TargetId != 0)
                    {
                        AddUnique(idx.ActionsByTargetId, act.TargetId, id);
                        var targetNs = act.IsBus ? WwiseHircNamespace.Bus : WwiseHircNamespace.AudioNode;
                        var targetKey = new WwiseHircKey(act.TargetId, targetNs);
                        if (!idx.ItemsByKey.ContainsKey(targetKey) && idx.ItemsById.TryGetValue(act.TargetId, out var fallbackTarget))
                            targetKey = WwiseBankOperations.GetHircKey(fallbackTarget);
                        AddUnique(idx.ActionsByTargetKey, targetKey, ownerKey);
                    }
                    if (act.ActionParams is SetFX setFx && setFx.FXId != 0)
                        AddFxRef(setFx.FXId, isShareSet: setFx.IsShared, ownerKey);
                    break;
                case Bus bus:
                    if (bus.OverrideBusId != 0)
                    {
                        var parentBusKey = new WwiseHircKey(bus.OverrideBusId, WwiseHircNamespace.Bus);
                        if (idx.ItemsByKey.ContainsKey(parentBusKey))
                        {
                            idx.ParentByChildKey[ownerKey] = parentBusKey;
                            AddUnique(idx.ChildrenByParentKey, parentBusKey, ownerKey);
                            idx.ParentByChildId[id] = bus.OverrideBusId;
                            AddUnique(idx.ChildrenByParentId, bus.OverrideBusId, id);
                        }
                    }
                    if (bus.IdDeviceShareset != 0)
                        AddShareSetUser(new WwiseHircKey(bus.IdDeviceShareset, WwiseHircNamespace.AudioDevice), ownerKey);
                    if (bus.FxParams != null)
                    {
                        if (bus.FxParams.FxChunks != null)
                        {
                            foreach (var fx in bus.FxParams.FxChunks)
                                AddFxRef(fx.Id, fx.IsShareSet, ownerKey);
                        }
                        if (bus.FxParams.FxId0 != 0)
                            AddFxRef(bus.FxParams.FxId0, bus.FxParams.IsShareSet0, ownerKey);
                    }
                    if (bus.PropBundle != null)
                    {
                        int bn = Math.Min(bus.PropBundle.ParameterIds.Count, bus.PropBundle.ParameterValues.Count);
                        for (int i = 0; i < bn; i++)
                        {
                            var pid = bus.PropBundle.ParameterIds[i].PropValue;
                            if (pid == PropId.AttenuationID)
                                AddShareSetUser(new WwiseHircKey(bus.PropBundle.ParameterValues[i].RawUInt, WwiseHircNamespace.Attenuation), ownerKey);
                            else if (pid == PropId.AttachedPluginFXID)
                                AddFxRef(bus.PropBundle.ParameterValues[i].RawUInt, isShareSet: true, ownerKey);
                        }
                    }
                    if (bus.PositioningChunk != null && bus.PositioningChunk.AttenuationId != 0)
                        AddShareSetUser(new WwiseHircKey(bus.PositioningChunk.AttenuationId, WwiseHircNamespace.Attenuation), ownerKey);
                    if (bus.AuxParams != null)
                    {
                        if (bus.AuxParams.HasAux && bus.AuxParams.AuxId != null)
                        {
                            foreach (uint auxBusId in bus.AuxParams.AuxId)
                                AddBusUser(auxBusId, ownerKey);
                        }
                        if (bus.AuxParams.ReflectionsAuxBus != 0)
                            AddBusUser(bus.AuxParams.ReflectionsAuxBus, ownerKey);
                    }
                    if (bus.Ducks != null)
                    {
                        foreach (var duck in bus.Ducks)
                            AddBusUser(duck.BusId, ownerKey);
                    }
                    IndexStateChunk(bus.StateChunk, ownerKey);
                    break;
                case FxBase fxBase:
                    IndexStateChunk(fxBase.StateChunk, ownerKey);
                    if (fxBase.Media != null)
                    {
                        foreach (var m in fxBase.Media)
                        {
                            if (m.SourceId != 0)
                            {
                                AddUnique(idx.ItemsBySourceId, m.SourceId, id);
                                AddUnique(idx.ItemsBySourceKey, m.SourceId, ownerKey);
                            }
                        }
                    }
                    break;
            }

            if (item is IHasNode hasNode)
            {
                var nbp = hasNode.NodeBaseParameters;
                if (nbp.DirectParentId != 0)
                {
                    var parentNodeKey = new WwiseHircKey(nbp.DirectParentId, WwiseHircNamespace.AudioNode);
                    if (idx.ItemsByKey.ContainsKey(parentNodeKey))
                    {
                        idx.ParentByChildKey[ownerKey] = parentNodeKey;
                        AddUnique(idx.ChildrenByParentKey, parentNodeKey, ownerKey);
                        idx.ParentByChildId[id] = nbp.DirectParentId;
                        AddUnique(idx.ChildrenByParentId, nbp.DirectParentId, id);
                    }
                }
                if (nbp.OverrideBusId != 0)
                    AddBusUser(nbp.OverrideBusId, ownerKey);

                if (nbp.FxParams?.FxChunks != null)
                {
                    foreach (var fx in nbp.FxParams.FxChunks)
                        AddFxRef(fx.Id, fx.IsShareSet, ownerKey);
                }
                if (nbp.InitialParams62 != null)
                {
                    int n = Math.Min(nbp.InitialParams62.ParameterIds.Count, nbp.InitialParams62.ParameterValues.Count);
                    for (int i = 0; i < n; i++)
                    {
                        var pid = nbp.InitialParams62.ParameterIds[i].PropValue;
                        if (pid == PropId.AttenuationID)
                            AddShareSetUser(new WwiseHircKey(nbp.InitialParams62.ParameterValues[i].RawUInt, WwiseHircNamespace.Attenuation), ownerKey);
                        else if (pid == PropId.AttachedPluginFXID)
                            AddFxRef(nbp.InitialParams62.ParameterValues[i].RawUInt, isShareSet: true, ownerKey);
                    }
                }
                if (nbp.PositioningChunk != null && nbp.PositioningChunk.AttenuationId != 0)
                    AddShareSetUser(new WwiseHircKey(nbp.PositioningChunk.AttenuationId, WwiseHircNamespace.Attenuation), ownerKey);
                if (nbp.AuxParams != null)
                {
                    if (nbp.AuxParams.HasAux && nbp.AuxParams.AuxId != null)
                    {
                        foreach (uint auxBusId in nbp.AuxParams.AuxId)
                            AddBusUser(auxBusId, ownerKey);
                    }
                    if (nbp.AuxParams.ReflectionsAuxBus != 0)
                        AddBusUser(nbp.AuxParams.ReflectionsAuxBus, ownerKey);
                }
                IndexStateChunk(nbp.StateChunk, ownerKey);
            }

            var children = WwiseBankOperations.GetChildrenList(item);
            if (children != null)
            {
                foreach (uint cid in children)
                {
                    var childKey = new WwiseHircKey(cid, WwiseHircNamespace.AudioNode);
                    if (idx.ItemsByKey.ContainsKey(childKey))
                    {
                        AddUnique(idx.ChildrenByParentKey, ownerKey, childKey);
                        idx.ParentByChildKey.TryAdd(childKey, ownerKey);
                        AddUnique(idx.ChildrenByParentId, id, cid);
                        idx.ParentByChildId.TryAdd(cid, id);
                    }
                }
            }

            foreach (var src in WwiseBankOperations.GetMediaSources(item))
            {
                uint sid = src.MediaInformation.SourceId;
                if (sid == 0) continue;
                var fxCustomKey = new WwiseHircKey(sid, WwiseHircNamespace.FxCustom);
                var fxShareKey = new WwiseHircKey(sid, WwiseHircNamespace.FxShareSet);
                if (WwiseBankOperations.IsSourcePlugin(src) ||
                    idx.ItemsByKey.ContainsKey(fxCustomKey) || idx.ItemsByKey.ContainsKey(fxShareKey))
                {
                    var targetFxKey = idx.ItemsByKey.ContainsKey(fxCustomKey) ? fxCustomKey : fxShareKey;
                    AddShareSetUser(targetFxKey, ownerKey);
                }
                else
                {
                    AddUnique(idx.ItemsBySourceId, sid, id);
                    AddUnique(idx.ItemsBySourceKey, sid, ownerKey);
                }
            }
        }

        return idx;
    }

    /// <summary>Returns true if any other HIRC object in this bank references <paramref name="key"/>.</summary>
    public bool IsReferenced(WwiseHircKey key)
    {
        if (key.Id == 0) return false;
        if (ParentByChildKey.ContainsKey(key)) return true;
        if (key.Namespace == WwiseHircNamespace.Action && EventsByActionId.TryGetValue(key.Id, out var evs) && evs.Count > 0) return true;
        if (ActionsByTargetKey.TryGetValue(key, out var acts) && acts.Count > 0) return true;
        if (BusUsersByBusKey.TryGetValue(key, out var busU) && busU.Count > 0) return true;
        if (ShareSetUsersByKey.TryGetValue(key, out var ssU) && ssU.Count > 0) return true;
        return false;
    }

    /// <summary>Returns true if any other HIRC object in this bank references <paramref name="hircId"/>.</summary>
    public bool IsReferenced(uint hircId)
    {
        if (hircId == 0) return false;
        if (ParentByChildId.ContainsKey(hircId)) return true;
        if (EventsByActionId.TryGetValue(hircId, out var evs) && evs.Count > 0) return true;
        if (ActionsByTargetId.TryGetValue(hircId, out var acts) && acts.Count > 0) return true;
        if (BusUsersByBusId.TryGetValue(hircId, out var busU) && busU.Count > 0) return true;
        if (ShareSetUsersById.TryGetValue(hircId, out var ssU) && ssU.Count > 0) return true;
        return false;
    }

    /// <summary>Picks a sensible initial focus object when opening a bank (first Event, else first root node).</summary>
    public WwiseHircKey? PickDefaultFocusKey()
    {
        if (EventIds.Count > 0) return new WwiseHircKey(EventIds[0], WwiseHircNamespace.Event);
        foreach (var kv in ItemsByKey)
        {
            if (!ParentByChildKey.ContainsKey(kv.Key))
                return kv.Key;
        }
        return ItemsByKey.Count > 0 ? ItemsByKey.Keys.First() : null;
    }

    public uint? PickDefaultFocusId() => PickDefaultFocusKey()?.Id;

    /// <summary>Returns the ancestor chain from root down to <paramref name="key"/> (inclusive).</summary>
    public List<HircItemContainer> GetBreadcrumbChain(WwiseHircKey key)
    {
        var chain = new List<HircItemContainer>();
        var visited = new HashSet<WwiseHircKey>();
        WwiseHircKey cur = key;
        while (cur.Id != 0 && visited.Add(cur) && ItemsByKey.TryGetValue(cur, out var container))
        {
            chain.Add(container);
            if (!ParentByChildKey.TryGetValue(cur, out cur)) break;
        }
        chain.Reverse();
        return chain;
    }

    /// <summary>Returns the ancestor chain from root down to <paramref name="hircId"/> (inclusive).</summary>
    public List<HircItemContainer> GetBreadcrumbChain(uint hircId)
    {
        var key = ResolveKey(hircId);
        return key.HasValue ? GetBreadcrumbChain(key.Value) : [];
    }
}

public enum WwisePinKind
{
    EventExportOut,
    EventIn,
    EventActionsOut,
    ActionIn,
    ActionTargetOut,
    NodeIn,
    ChildrenOut,
    BusIn,
    BusOut,
    MediaOut,
    MediaIn,
    FxOut
}

public enum WwiseConnectionKind
{
    EventToAction,
    ActionToTarget,
    ParentToChild,
    BusRoute,
    ExportLink,
    SourcePlugin,
    EffectFx,
    StateLink
}

public sealed class WwiseGraphPin : NotifyPropertyChangedBase
{
    public WwiseGraphNode Owner { get; }
    public WwisePinKind Kind { get; }
    public bool IsInput { get; }
    public string Title { get; }
    public Brush Color { get; }

    private Point _anchor;
    public Point Anchor
    {
        get => _anchor;
        set => SetProperty(ref _anchor, value);
    }

    private bool _isConnected;
    public bool IsConnected
    {
        get => _isConnected;
        set => SetProperty(ref _isConnected, value);
    }

    public WwiseGraphPin(WwiseGraphNode owner, WwisePinKind kind, bool isInput, string title, Brush color)
    {
        Owner = owner;
        Kind = kind;
        IsInput = isInput;
        Title = title;
        Color = color;
    }
}

public sealed class WwiseGraphConnection : NotifyPropertyChangedBase
{
    public WwiseGraphPin From { get; }
    public WwiseGraphPin To { get; }
    public WwiseConnectionKind Kind { get; }
    public Brush Stroke { get; }
    public DoubleCollection DashArray { get; }

    private string _toolTipText;
    public string ToolTipText
    {
        get => _toolTipText;
        set => SetProperty(ref _toolTipText, value);
    }

    private bool _isHighlighted;
    public bool IsHighlighted
    {
        get => _isHighlighted;
        set => SetProperty(ref _isHighlighted, value);
    }

    private double _opacity = 1.0;
    public double Opacity
    {
        get => _opacity;
        set => SetProperty(ref _opacity, value);
    }

    public WwiseGraphConnection(WwiseGraphPin from, WwiseGraphPin to, WwiseConnectionKind kind, Brush stroke, string tooltip, DoubleCollection dashArray = null)
    {
        From = from;
        To = to;
        Kind = kind;
        Stroke = stroke;
        ToolTipText = tooltip;
        DashArray = dashArray;
    }
}

public sealed class WwiseGraphNode : NotifyPropertyChangedBase
{
    public uint Id { get; private set; }
    public bool IsExportNode { get; }
    public ExportEntry Export { get; }
    public HircItemContainer HircContainer { get; private set; }
    public HircType HircType => HircContainer?.Type.Value ?? HircType.None;
    public WwiseHircNamespace HircNamespace => WwiseBankOperations.GetHircNamespace(HircType);
    public WwiseHircKey HircKey => new(Id, HircNamespace);
    public string NodeKey => IsExportNode ? $"EXP:{Export.UIndex}" : $"HIRC:{(int)HircNamespace}:{Id}";

    public string TypeLabel { get; }
    public Brush HeaderBrush { get; }
    public EFontAwesomeIcon Icon { get; }
    public ImageSource IconImage { get; }

    private string _title;
    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    private string _subtitle;
    public string Subtitle
    {
        get => _subtitle;
        private set => SetProperty(ref _subtitle, value);
    }

    private string _badgeText;
    public string BadgeText
    {
        get => _badgeText;
        private set => SetProperty(ref _badgeText, value);
    }

    private Brush _badgeBrush;
    public Brush BadgeBrush
    {
        get => _badgeBrush;
        private set => SetProperty(ref _badgeBrush, value);
    }

    private bool _canPlayAudio;
    public bool CanPlayAudio
    {
        get => _canPlayAudio;
        private set => SetProperty(ref _canPlayAudio, value);
    }

    private uint _playableSourceId;
    public uint PlayableSourceId
    {
        get => _playableSourceId;
        private set => SetProperty(ref _playableSourceId, value);
    }

    public ObservableCollection<WwiseGraphPin> Inputs { get; } = [];
    public ObservableCollection<WwiseGraphPin> Outputs { get; } = [];

    private Point _location;
    public Point Location
    {
        get => _location;
        set => SetProperty(ref _location, value);
    }

    private bool _hasIssue;
    public bool HasIssue
    {
        get => _hasIssue;
        set => SetProperty(ref _hasIssue, value);
    }

    private string _issueTooltip;
    public string IssueTooltip
    {
        get => _issueTooltip;
        set => SetProperty(ref _issueTooltip, value);
    }

    public WwiseGraphPin FindPin(WwisePinKind kind) =>
        Inputs.FirstOrDefault(p => p.Kind == kind) ?? Outputs.FirstOrDefault(p => p.Kind == kind);

    public WwiseGraphNode(
        HircItemContainer container,
        WwiseNameResolver names,
        WwiseBusRouting routing,
        HashSet<uint> playableIds,
        WwisePackageCrossBankIndex crossBankIndex = null,
        ExportEntry currentBankExport = null)
    {
        HircContainer = container;
        Id = container.Item.Id;
        IsExportNode = false;

        (TypeLabel, HeaderBrush, Icon) = GetPresentation(container.Type.Value);
        IconImage = WwisePalette.GetCachedWhiteIcon(Icon);
        UpdateFrom(container, names, routing, playableIds, crossBankIndex, currentBankExport);
        BuildPins(container.Item);
    }

    /// <summary>
    /// Refreshes display text, badges, bus routing summary, and playable source info in-place without
    /// replacing the node or tearing down its Nodify container.
    /// </summary>
    public void UpdateFrom(
        HircItemContainer container,
        WwiseNameResolver names,
        WwiseBusRouting routing,
        HashSet<uint> playableIds,
        WwisePackageCrossBankIndex crossBankIndex = null,
        ExportEntry currentBankExport = null)
    {
        HircContainer = container;
        Id = container.Item.Id;
        Title = names.TryResolve(Id, out string resolved) ? resolved : $"{TypeLabel} {Id}";

        uint playableSid = 0;
        bool canPlay = false;
        var subtitleParts = new List<string> { $"ID {Id}" };
        switch (container.Item)
        {
            case Event ev:
                BadgeText = $"{ev.ActionIds.Count} act";
                BadgeBrush = WwisePalette.EventBrush;
                break;
            case Action act:
                BadgeText = act.Type.Value.ToString();
                BadgeBrush = WwisePalette.ActionBrush;
                var scope = WwiseBankFactory.FlagsToScope(act.Type.Data);
                subtitleParts.Add(scope.ToString());
                if (act.TargetId != 0 && crossBankIndex != null)
                {
                    var extRefs = crossBankIndex.FindOtherBanks(act.TargetId, currentBankExport);
                    if (extRefs.Count > 0)
                        subtitleParts.Add($"→ {extRefs[0].BankExport.ObjectName.Instanced}");
                }
                break;
            case Sound snd:
                if (WwiseBankOperations.IsSourcePlugin(snd.BankSourceData))
                {
                    BadgeText = WwiseBankOperations.GetKnownPluginName(snd.BankSourceData.Plugin) ?? "Source FX";
                    BadgeBrush = WwisePalette.FxBrush;
                    playableSid = 0;
                    canPlay = false;
                    subtitleParts.Add($"FX {snd.BankSourceData.MediaInformation.SourceId}");
                }
                else
                {
                    var st = snd.BankSourceData.StreamType.Value;
                    BadgeText = st switch
                    {
                        StreamType.StreamTypeInner.DataBnk => "Embedded",
                        StreamType.StreamTypeInner.PrefetchStreaming => "Prefetch",
                        _ => "Stream"
                    };
                    BadgeBrush = st == StreamType.StreamTypeInner.DataBnk ? WwisePalette.SoundBrush : WwisePalette.StreamBrush;
                    playableSid = snd.BankSourceData.MediaInformation.SourceId;
                    canPlay = playableSid != 0 && playableIds.Contains(playableSid);
                    subtitleParts.Add($"Src 0x{playableSid:X8}");
                }
                break;
            case RandSeqContainer rs:
                BadgeText = $"{rs.Mode} ({rs.Children.ChildrenValues.Count})";
                BadgeBrush = WwisePalette.ContainerBrush;
                break;
            case SwitchContainer sc:
                BadgeText = $"{sc.GroupType.Value} ({sc.Children.ChildrenValues.Count})";
                BadgeBrush = WwisePalette.SwitchBrush;
                break;
            case ActorMixer am:
                BadgeText = $"{am.Children.ChildrenValues.Count} ch";
                BadgeBrush = WwisePalette.MixerBrush;
                break;
            case LayerContainer lc:
                BadgeText = $"{lc.Layers.Count} layers";
                BadgeBrush = WwisePalette.ContainerBrush;
                break;
            case MusicTrack mt:
                BadgeText = $"{mt.TrackType} ({mt.Sources.Count})";
                BadgeBrush = WwisePalette.MusicBrush;
                playableSid = mt.Sources.FirstOrDefault()?.MediaInformation.SourceId ?? 0;
                canPlay = playableSid != 0 && playableIds.Contains(playableSid);
                break;
            case MusicSegment seg:
                BadgeText = $"{seg.Duration / 1000.0:0.0}s";
                BadgeBrush = WwisePalette.MusicBrush;
                subtitleParts.Add($"{seg.MusicNodeParams.MeterInfo.Tempo:0} BPM");
                break;
            case MusicRandomSequence mrs:
                BadgeText = $"{mrs.MusicTransNodeParams.MusicNodeParams.Children.ChildrenValues.Count} seg";
                BadgeBrush = WwisePalette.MusicBrush;
                break;
            case MusicSwitch ms:
                BadgeText = $"{ms.MusicTransNodeParams.MusicNodeParams.Children.ChildrenValues.Count} ch";
                BadgeBrush = WwisePalette.MusicBrush;
                break;
            case Bus bus:
                BadgeText = bus.OverrideBusId == 0 ? "Master" : (container.Type.Value == HircType.AuxiliaryBus ? "Aux" : "Bus");
                BadgeBrush = WwisePalette.BusBrush;
                break;
            case Attenuation att:
                BadgeText = $"{att.Curves.Count} curves";
                BadgeBrush = WwisePalette.ShareSetBrush;
                break;
            case State stObj:
                BadgeText = $"{stObj.Prop.PropIds.Count} props";
                BadgeBrush = WwisePalette.ShareSetBrush;
                break;
            case FxBase fxObj:
                BadgeText = WwiseBankOperations.GetKnownPluginName(fxObj.Plugin)
                    ?? (fxObj.Plugin.PluginType == 2 ? "Source FX" : "Effect FX");
                BadgeBrush = WwisePalette.FxBrush;
                break;
            default:
                BadgeText = container.Type.Value.ToString();
                BadgeBrush = WwisePalette.OtherBrush;
                break;
        }

        PlayableSourceId = playableSid;
        CanPlayAudio = canPlay;

        if (routing != null && container.Item is IHasNode)
        {
            var (busId, isOwn) = routing.ResolveBus(Id);
            if (busId != 0)
            {
                string busLabel = names.TryResolve(busId, out string bn) ? bn : busId.ToString();
                subtitleParts.Add(isOwn ? $"Bus: {busLabel}" : $"→ {busLabel}");
            }
        }

        Subtitle = string.Join(" · ", subtitleParts);
    }

    public WwiseGraphNode(ExportEntry export)
    {
        Export = export;
        IsExportNode = true;
        bool isEvent = export.ClassName == "WwiseEvent";
        TypeLabel = isEvent ? "UE WwiseEvent" : "UE WwiseStream";
        HeaderBrush = isEvent ? WwisePalette.UeEventBrush : WwisePalette.UeStreamBrush;
        BadgeBrush = HeaderBrush;
        BadgeText = isEvent ? "Export" : "Stream";
        Icon = isEvent ? EFontAwesomeIcon.Solid_Cube : EFontAwesomeIcon.Solid_FileAudio;
        IconImage = WwisePalette.GetCachedWhiteIcon(Icon);
        UpdateFromExport(export);

        if (isEvent)
        {
            Outputs.Add(new WwiseGraphPin(this, WwisePinKind.EventExportOut, false, "Triggers", WwisePalette.UeEventBrush));
        }
        else
        {
            Inputs.Add(new WwiseGraphPin(this, WwisePinKind.MediaIn, true, "Stream", WwisePalette.UeStreamBrush));
        }
    }

    public void UpdateFromExport(ExportEntry export)
    {
        bool isEvent = export.ClassName == "WwiseEvent";
        Id = unchecked((uint)(export.GetProperty<IntProperty>("Id")?.Value ?? 0));
        Title = export.ObjectName.Instanced;
        Subtitle = $"Export #{export.UIndex} · ID {Id}";
        CanPlayAudio = !isEvent;
        PlayableSourceId = isEvent ? 0 : Id;
    }

    private void BuildPins(HircItem item)
    {
        switch (item)
        {
            case Event:
                Inputs.Add(new WwiseGraphPin(this, WwisePinKind.EventIn, true, "UE Event", WwisePalette.UeEventBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.EventActionsOut, false, "Actions", WwisePalette.EventBrush));
                break;
            case Action:
                Inputs.Add(new WwiseGraphPin(this, WwisePinKind.ActionIn, true, "From Event", WwisePalette.EventBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.ActionTargetOut, false, "Target", WwisePalette.ActionBrush));
                break;
            case Sound:
                Inputs.Add(new WwiseGraphPin(this, WwisePinKind.NodeIn, true, "Parent / Trigger", WwisePalette.SoundBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.MediaOut, false, "Media", WwisePalette.StreamBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.BusOut, false, "Bus", WwisePalette.BusBrush));
                break;
            case MusicTrack:
                Inputs.Add(new WwiseGraphPin(this, WwisePinKind.NodeIn, true, "Segment / Trigger", WwisePalette.MusicBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.MediaOut, false, "Media", WwisePalette.StreamBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.BusOut, false, "Bus", WwisePalette.BusBrush));
                break;
            case ActorMixer or RandSeqContainer or SwitchContainer or LayerContainer
                or MusicSegment or MusicRandomSequence or MusicSwitch:
                Inputs.Add(new WwiseGraphPin(this, WwisePinKind.NodeIn, true, "Parent / Trigger", HeaderBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.ChildrenOut, false, "Children", HeaderBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.BusOut, false, "Bus", WwisePalette.BusBrush));
                break;
            case Bus:
                Inputs.Add(new WwiseGraphPin(this, WwisePinKind.BusIn, true, "Routed In", WwisePalette.BusBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.BusOut, false, "Parent Bus", WwisePalette.BusBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.FxOut, false, "FX / States", WwisePalette.FxBrush));
                break;
            default:
                Inputs.Add(new WwiseGraphPin(this, WwisePinKind.NodeIn, true, "Ref", HeaderBrush));
                break;
        }
    }

    public static (string Label, Brush Brush, EFontAwesomeIcon Icon) GetPresentation(HircType type) => type switch
    {
        HircType.Event => ("Event", WwisePalette.EventBrush, EFontAwesomeIcon.Solid_Bolt),
        HircType.Action => ("Action", WwisePalette.ActionBrush, EFontAwesomeIcon.Solid_PlayCircle),
        HircType.Sound => ("Sound", WwisePalette.SoundBrush, EFontAwesomeIcon.Solid_VolumeUp),
        HircType.RandomSequenceContainer => ("Rand/Seq", WwisePalette.ContainerBrush, EFontAwesomeIcon.Solid_Random),
        HircType.SwitchContainer => ("Switch", WwisePalette.SwitchBrush, EFontAwesomeIcon.Solid_CodeBranch),
        HircType.ActorMixer => ("Actor-Mixer", WwisePalette.MixerBrush, EFontAwesomeIcon.Solid_SlidersH),
        HircType.LayerContainer => ("Blend/Layer", WwisePalette.ContainerBrush, EFontAwesomeIcon.Solid_LayerGroup),
        HircType.MusicTrack => ("Music Track", WwisePalette.MusicBrush, EFontAwesomeIcon.Solid_Music),
        HircType.MusicSegment => ("Music Segment", WwisePalette.MusicBrush, EFontAwesomeIcon.Solid_Stream),
        HircType.MusicRandomSequence => ("Music Playlist", WwisePalette.MusicBrush, EFontAwesomeIcon.Solid_ListOl),
        HircType.MusicSwitch => ("Music Switch", WwisePalette.MusicBrush, EFontAwesomeIcon.Solid_Sitemap),
        HircType.Bus => ("Audio Bus", WwisePalette.BusBrush, EFontAwesomeIcon.Solid_BroadcastTower),
        HircType.AuxiliaryBus => ("Aux Bus", WwisePalette.BusBrush, EFontAwesomeIcon.Solid_WaveSquare),
        HircType.Attenuation => ("Attenuation", WwisePalette.ShareSetBrush, EFontAwesomeIcon.Solid_Bullseye),
        HircType.State => ("State", WwisePalette.ShareSetBrush, EFontAwesomeIcon.Solid_ToggleOn),
        HircType.FxShareSet or HircType.FxCustom => ("Effect FX", WwisePalette.FxBrush, EFontAwesomeIcon.Solid_Magic),
        _ => (type.ToString(), WwisePalette.OtherBrush, EFontAwesomeIcon.Solid_Cog)
    };
}

public static class WwisePalette
{
    public static readonly Brush EventBrush = Freeze("#C94A4A");
    public static readonly Brush ActionBrush = Freeze("#D1863C");
    public static readonly Brush SoundBrush = Freeze("#3A8FD6");
    public static readonly Brush StreamBrush = Freeze("#2FA3A8");
    public static readonly Brush ContainerBrush = Freeze("#3D9B6E");
    public static readonly Brush SwitchBrush = Freeze("#2D9988");
    public static readonly Brush MixerBrush = Freeze("#5A9A4E");
    public static readonly Brush MusicBrush = Freeze("#7E63C4");
    public static readonly Brush BusBrush = Freeze("#B89635");
    public static readonly Brush ShareSetBrush = Freeze("#8B6F99");
    public static readonly Brush FxBrush = Freeze("#B85A8F");
    public static readonly Brush OtherBrush = Freeze("#6E7480");
    public static readonly Brush UeEventBrush = Freeze("#8E4242");
    public static readonly Brush UeStreamBrush = Freeze("#2D767A");
    public static readonly DoubleCollection DashedStrokeArray = FreezeDash(5, 3);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<EFontAwesomeIcon, ImageSource> WhiteIconCache = new();

    public static void PrewarmIconCache()
    {
        EFontAwesomeIcon[] icons =
        [
            EFontAwesomeIcon.Solid_Bolt,
            EFontAwesomeIcon.Solid_PlayCircle,
            EFontAwesomeIcon.Solid_VolumeUp,
            EFontAwesomeIcon.Solid_Random,
            EFontAwesomeIcon.Solid_CodeBranch,
            EFontAwesomeIcon.Solid_SlidersH,
            EFontAwesomeIcon.Solid_LayerGroup,
            EFontAwesomeIcon.Solid_Music,
            EFontAwesomeIcon.Solid_Stream,
            EFontAwesomeIcon.Solid_ListOl,
            EFontAwesomeIcon.Solid_Sitemap,
            EFontAwesomeIcon.Solid_BroadcastTower,
            EFontAwesomeIcon.Solid_WaveSquare,
            EFontAwesomeIcon.Solid_Bullseye,
            EFontAwesomeIcon.Solid_ToggleOn,
            EFontAwesomeIcon.Solid_Magic,
            EFontAwesomeIcon.Solid_Cog,
            EFontAwesomeIcon.Solid_Cube,
            EFontAwesomeIcon.Solid_FileAudio,
            EFontAwesomeIcon.Solid_Archive
        ];
        foreach (var icon in icons)
            GetCachedWhiteIcon(icon);
    }

    public static ImageSource GetCachedWhiteIcon(EFontAwesomeIcon icon) =>
        WhiteIconCache.GetOrAdd(icon, static ic =>
        {
            var img = FontAwesome5.Extensions.EFontAwesomeIconsExtensions.CreateImageSource(ic, Brushes.White);
            if (img is Freezable f && f.CanFreeze) f.Freeze();
            return img;
        });

    private static SolidColorBrush Freeze(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex);
        b.Freeze();
        return b;
    }

    private static DoubleCollection FreezeDash(params double[] values)
    {
        var dc = new DoubleCollection(values);
        dc.Freeze();
        return dc;
    }
}

public sealed class WwiseTreeItem : NotifyPropertyChangedBase
{
    public string Header { get; set; }
    public string Detail { get; set; }
    public uint? HircId { get; set; }
    public HircType? HircType { get; set; }
    public WwiseHircKey? HircKey => HircId.HasValue && HircType.HasValue
        ? new WwiseHircKey(HircId.Value, WwiseBankOperations.GetHircNamespace(HircType.Value))
        : null;
    public bool IsCategory { get; set; }
    public EFontAwesomeIcon Icon { get; set; }
    public Brush AccentBrush { get; set; }
    public ObservableCollection<WwiseTreeItem> Children { get; } = [];

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class WwiseHircListRow
{
    public int Index { get; init; }
    public uint Id { get; init; }
    public HircType Type { get; init; }
    public WwiseHircKey HircKey => new(Id, WwiseBankOperations.GetHircNamespace(Type));
    public string DisplayName { get; init; }
    public string Summary { get; init; }
    public Brush AccentBrush { get; init; }
    public EFontAwesomeIcon Icon { get; init; }
    public HircItemContainer Container { get; init; }
}

public sealed class WwiseMediaEntry
{
    public uint Id { get; init; }
    public string IdHex => $"0x{Id:X8}";
    public int SizeBytes { get; init; }
    public string SizeFormatted => SizeBytes >= 1024 ? $"{SizeBytes / 1024.0:0.0} KB" : $"{SizeBytes} B";
    public string FormatSummary { get; init; }
    public int ReferenceCount { get; init; }
    public bool IsPrefetch { get; init; }
    public byte[] Data { get; init; }
}

public sealed class WwiseStreamListEntry
{
    public ExportEntry Export { get; init; }
    public uint Id { get; init; }
    public string IdHex => $"0x{Id:X8}";
    public string Name => Export.ObjectName.Instanced;
    public string Storage { get; init; }
    public int SizeBytes { get; init; }
    public int ReferenceCount { get; init; }
}

public sealed class WwiseBankListItem : NotifyPropertyChangedBase
{
    public ExportEntry Export { get; }
    public int UIndex => Export.UIndex;
    public string Name => Export.ObjectName.Instanced;
    public string ParentPath => Export.ParentFullPath;
    public string VersionTag { get; private set; }
    public bool IsReadOnly { get; private set; }
    public bool IsModified => Export.EntryHasPendingChanges;

    public WwiseBankListItem(ExportEntry export)
    {
        Export = export;
        RefreshHeaderInfo();
    }

    private void RefreshHeaderInfo()
    {
        try
        {
            // Fast header-only peek: reads raw bulk bytes and scans 8-byte chunk headers (BKHD/HIRC/DIDX)
            // without running full BinarySerializer deserialization on every bank in the package.
            var bin = Export.GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>();
            byte[] raw = bin.BnkFile;
            if (raw == null || raw.Length < 16)
            {
                VersionTag = "Empty";
                IsReadOnly = true;
            }
            else if (TryPeekBankHeader(raw, out uint version, out int hircCount, out int wemCount))
            {
                if (Export.Game == MEGame.LE2 && version == 38)
                {
                    VersionTag = "v38 · Read-Only";
                    IsReadOnly = true;
                }
                else
                {
                    VersionTag = $"v{version} · {hircCount} HIRC · {wemCount} WEM";
                    IsReadOnly = !WwisePackageSync.IsSupportedGame(Export.Game);
                }
            }
            else
            {
                VersionTag = "Unreadable";
                IsReadOnly = true;
            }
        }
        catch
        {
            VersionTag = "Unreadable";
            IsReadOnly = true;
        }
    }

    /// <summary>
    /// Scans Wwise SoundBank chunk headers (BKHD, HIRC, DIDX) in O(chunks) with zero allocations.
    /// </summary>
    private static bool TryPeekBankHeader(byte[] data, out uint version, out int hircCount, out int wemCount)
    {
        version = 0;
        hircCount = 0;
        wemCount = 0;
        if (data == null || data.Length < 16) return false;

        // First chunk must be BKHD (0x44484B42 LE)
        if (data[0] != (byte)'B' || data[1] != (byte)'K' || data[2] != (byte)'H' || data[3] != (byte)'D')
            return false;

        int pos = 0;
        while (pos + 8 <= data.Length)
        {
            uint tag = BitConverter.ToUInt32(data, pos);
            uint chunkSize = BitConverter.ToUInt32(data, pos + 4);
            int payloadStart = pos + 8;
            if (payloadStart > data.Length) break;

            switch (tag)
            {
                case 0x44484B42: // "BKHD"
                    if (payloadStart + 4 <= data.Length)
                        version = BitConverter.ToUInt32(data, payloadStart);
                    break;
                case 0x43524948: // "HIRC"
                    if (payloadStart + 4 <= data.Length)
                        hircCount = (int)BitConverter.ToUInt32(data, payloadStart);
                    break;
                case 0x58444944: // "DIDX" (12 bytes per MediaHeader entry)
                    wemCount = (int)(chunkSize / 12);
                    break;
            }

            long nextPos = (long)payloadStart + chunkSize;
            if (nextPos <= pos || nextPos > data.Length) break;
            pos = (int)nextPos;
        }

        return version != 0;
    }

    public void RefreshModified() => OnPropertyChanged(nameof(IsModified));

    public void RefreshDetails()
    {
        RefreshHeaderInfo();
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(ParentPath));
        OnPropertyChanged(nameof(VersionTag));
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(IsModified));
    }
}

/// <summary>
/// Builds both the Wwise-Authoring-style hierarchy tree and the interactive Nodify graph + layered auto-layout.
/// </summary>
public static class WwiseGraphAndTreeBuilder
{
    public static List<WwiseTreeItem> BuildHierarchyTree(
        WwiserBank bank,
        WwiseNameResolver names,
        string searchFilter = null,
        string typeCategoryFilter = null,
        WwiseBankGraphIndex graphIndex = null,
        WwisePackageCrossBankIndex crossBankIndex = null,
        ExportEntry currentBankExport = null)
    {
        if (bank?.HIRC == null) return [];

        graphIndex ??= WwiseBankGraphIndex.Build(bank);
        var itemsByKey = graphIndex.ItemsByKey;
        string query = searchFilter?.Trim();
        bool hasQuery = !string.IsNullOrEmpty(query);

        bool MatchesFilter(HircItemContainer c)
        {
            if (!string.IsNullOrEmpty(typeCategoryFilter) && typeCategoryFilter != "All")
            {
                bool typeOk = typeCategoryFilter switch
                {
                    "Events" => c.Type.Value == HircType.Event,
                    "Actions" => c.Type.Value == HircType.Action,
                    "Sounds" => c.Type.Value == HircType.Sound,
                    "Containers" => c.Type.Value is HircType.ActorMixer or HircType.RandomSequenceContainer or HircType.SwitchContainer or HircType.LayerContainer,
                    "Music" => c.Type.Value is HircType.MusicTrack or HircType.MusicSegment or HircType.MusicRandomSequence or HircType.MusicSwitch,
                    "Buses" => c.Type.Value is HircType.Bus or HircType.AuxiliaryBus,
                    "ShareSets" => c.Type.Value is HircType.Attenuation or HircType.State or HircType.FxShareSet or HircType.FxCustom,
                    _ => true
                };
                if (!typeOk) return false;
            }
            if (!hasQuery) return true;
            if (c.Item.Id.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
            if ($"0x{c.Item.Id:X8}".Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
            if (c.Type.Value.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
            if (names.TryResolve(c.Item.Id, out string n) && n.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
            if (c.Item is Sound s && ($"{s.BankSourceData.MediaInformation.SourceId}".Contains(query, StringComparison.OrdinalIgnoreCase)
                || $"0x{s.BankSourceData.MediaInformation.SourceId:X8}".Contains(query, StringComparison.OrdinalIgnoreCase)))
                return true;
            return false;
        }

        WwiseTreeItem MakeNodeItem(HircItemContainer c, string extraDetail = null)
        {
            var (label, brush, icon) = WwiseGraphNode.GetPresentation(c.Type.Value);
            string name = names.TryResolve(c.Item.Id, out string r) ? r : $"{label} {c.Item.Id}";
            string detail = extraDetail;
            if (detail == null)
            {
                if (c.Item is FxBase fx)
                {
                    string pn = WwiseBankOperations.GetKnownPluginName(fx.Plugin);
                    detail = !string.IsNullOrEmpty(pn)
                        ? $"[{c.Type.Value} · {pn}] {c.Item.Id}"
                        : $"[{c.Type.Value}] {c.Item.Id}";
                }
                else
                {
                    detail = $"[{label}] {c.Item.Id}";
                }
            }
            return new WwiseTreeItem
            {
                Header = name,
                Detail = detail,
                HircId = c.Item.Id,
                HircType = c.Type.Value,
                Icon = icon,
                AccentBrush = brush,
                IsExpanded = hasQuery
            };
        }

        // 1. Events
        var eventsCat = MakeCategory("Events", EFontAwesomeIcon.Solid_Bolt, WwisePalette.EventBrush);
        var referencedActionIds = new HashSet<uint>();
        foreach (var c in bank.HIRC.Items.Where(i => i.Item is Event))
        {
            var ev = (Event)c.Item;
            var evNode = MakeNodeItem(c, $"[Event] {ev.Id} ({ev.ActionIds.Count} actions)");
            foreach (uint aid in ev.ActionIds)
            {
                referencedActionIds.Add(aid);
                if (itemsByKey.TryGetValue(new WwiseHircKey(aid, WwiseHircNamespace.Action), out var actC) && actC.Item is Action act)
                {
                    string targetStr = "";
                    if (act.TargetId != 0)
                    {
                        var targetKey = new WwiseHircKey(act.TargetId, act.IsBus ? WwiseHircNamespace.Bus : WwiseHircNamespace.AudioNode);
                        if (!itemsByKey.ContainsKey(targetKey) && crossBankIndex != null)
                        {
                            var ext = crossBankIndex.FindOtherBanks(act.TargetId, currentBankExport);
                            if (ext.Count > 0)
                            {
                                var (extLbl, _, _) = WwiseGraphNode.GetPresentation(ext[0].Type);
                                string extName = names.TryResolve(act.TargetId, out string rn) ? rn : $"{extLbl} {act.TargetId}";
                                targetStr = $" → {extName} ({ext[0].BankExport.ObjectName.Instanced})";
                            }
                            else
                            {
                                targetStr = $" → {names.FormatId(act.TargetId)}";
                            }
                        }
                        else
                        {
                            targetStr = $" → {names.FormatId(act.TargetId)}";
                        }
                    }
                    evNode.Children.Add(MakeNodeItem(actC, $"[{act.Type.Value}]{targetStr}"));
                }
            }
            if (PruneOrKeep(evNode, itemsByKey, MatchesFilter))
                eventsCat.Children.Add(evNode);
        }

        // 2. Actor-Mixer Hierarchy (Sound, ActorMixer, RandSeq, Switch, Layer)
        var actorCat = MakeCategory("Actor-Mixer Hierarchy", EFontAwesomeIcon.Solid_SlidersH, WwisePalette.MixerBrush);
        var actorItems = bank.HIRC.Items.Where(i => i.Type.Value is HircType.ActorMixer or HircType.RandomSequenceContainer
            or HircType.SwitchContainer or HircType.LayerContainer or HircType.Sound).ToList();
        var actorSet = new HashSet<uint>(actorItems.Select(i => i.Item.Id));
        var actorRoots = actorItems.Where(i =>
        {
            uint pid = WwiseBankOperations.GetDirectParentId(i.Item);
            return pid == 0 || !actorSet.Contains(pid);
        }).ToList();

        var visitedActor = new HashSet<uint>();
        WwiseTreeItem BuildActorSubtree(HircItemContainer c)
        {
            var node = MakeNodeItem(c);
            if (!visitedActor.Add(c.Item.Id)) return node;
            var childIds = WwiseBankOperations.GetChildrenList(c.Item);
            if (childIds != null)
            {
                foreach (uint cid in childIds)
                {
                    if (itemsByKey.TryGetValue(new WwiseHircKey(cid, WwiseHircNamespace.AudioNode), out var childC) && actorSet.Contains(cid))
                        node.Children.Add(BuildActorSubtree(childC));
                }
            }
            return node;
        }
        foreach (var root in actorRoots)
        {
            var sub = BuildActorSubtree(root);
            if (PruneOrKeep(sub, itemsByKey, MatchesFilter))
                actorCat.Children.Add(sub);
        }

        // 3. Interactive Music Hierarchy
        var musicCat = MakeCategory("Interactive Music", EFontAwesomeIcon.Solid_Music, WwisePalette.MusicBrush);
        var musicItems = bank.HIRC.Items.Where(i => i.Type.Value is HircType.MusicSwitch or HircType.MusicRandomSequence
            or HircType.MusicSegment or HircType.MusicTrack).ToList();
        var musicSet = new HashSet<uint>(musicItems.Select(i => i.Item.Id));
        var musicRoots = musicItems.Where(i =>
        {
            uint pid = WwiseBankOperations.GetDirectParentId(i.Item);
            return pid == 0 || !musicSet.Contains(pid);
        }).ToList();

        var visitedMusic = new HashSet<uint>();
        WwiseTreeItem BuildMusicSubtree(HircItemContainer c)
        {
            var node = MakeNodeItem(c);
            if (!visitedMusic.Add(c.Item.Id)) return node;
            var childIds = WwiseBankOperations.GetChildrenList(c.Item);
            if (childIds != null)
            {
                foreach (uint cid in childIds)
                {
                    if (itemsByKey.TryGetValue(new WwiseHircKey(cid, WwiseHircNamespace.AudioNode), out var childC) && musicSet.Contains(cid))
                        node.Children.Add(BuildMusicSubtree(childC));
                }
            }
            return node;
        }
        foreach (var root in musicRoots)
        {
            var sub = BuildMusicSubtree(root);
            if (PruneOrKeep(sub, itemsByKey, MatchesFilter))
                musicCat.Children.Add(sub);
        }

        // 4. Master-Mixer Hierarchy (Buses & AuxBuses)
        var busCat = MakeCategory("Master-Mixer (Buses)", EFontAwesomeIcon.Solid_BroadcastTower, WwisePalette.BusBrush);
        var busItems = bank.HIRC.Items.Where(i => i.Item is Bus).ToList();
        var busSet = new HashSet<uint>(busItems.Select(i => i.Item.Id));
        var busChildren = busItems.ToLookup(b => ((Bus)b.Item).OverrideBusId);
        var busRoots = busItems.Where(b => ((Bus)b.Item).OverrideBusId == 0 || !busSet.Contains(((Bus)b.Item).OverrideBusId)).ToList();
        var visitedBus = new HashSet<uint>();
        WwiseTreeItem BuildBusSubtree(HircItemContainer c)
        {
            var node = MakeNodeItem(c);
            if (!visitedBus.Add(c.Item.Id)) return node;
            foreach (var child in busChildren[c.Item.Id])
                node.Children.Add(BuildBusSubtree(child));
            return node;
        }
        foreach (var root in busRoots)
        {
            var sub = BuildBusSubtree(root);
            if (PruneOrKeep(sub, itemsByKey, MatchesFilter))
                busCat.Children.Add(sub);
        }

        // 5. ShareSets, Orphan Actions, & Other (genuinely unreferenced items grouped under a collapsed Unused subgroup)
        var otherCat = MakeCategory("ShareSets & Other", EFontAwesomeIcon.Solid_Cog, WwisePalette.ShareSetBrush);
        var unusedSubCat = new WwiseTreeItem
        {
            Header = "Unused",
            IsCategory = true,
            Icon = EFontAwesomeIcon.Solid_Archive,
            AccentBrush = WwisePalette.OtherBrush,
            IsExpanded = hasQuery
        };
        int usedOtherCount = 0;
        foreach (var c in bank.HIRC.Items)
        {
            var key = WwiseBankOperations.GetHircKey(c);
            bool handled = c.Item is Event or Bus
                || (key.Namespace == WwiseHircNamespace.AudioNode && (actorSet.Contains(c.Item.Id) || musicSet.Contains(c.Item.Id)))
                || (c.Item is Action && referencedActionIds.Contains(c.Item.Id));
            if (handled) continue;
            if (!MatchesFilter(c)) continue;

            if (graphIndex.IsReferenced(key))
            {
                otherCat.Children.Add(MakeNodeItem(c));
                usedOtherCount++;
            }
            else
            {
                unusedSubCat.Children.Add(MakeNodeItem(c));
            }
        }
        if (unusedSubCat.Children.Count > 0)
        {
            unusedSubCat.Header = $"Unused ({unusedSubCat.Children.Count})";
            otherCat.Children.Add(unusedSubCat);
        }

        var result = new List<WwiseTreeItem>();
        foreach (var cat in new[] { eventsCat, actorCat, musicCat, busCat, otherCat })
        {
            if (cat.Children.Count > 0)
            {
                if (ReferenceEquals(cat, otherCat) && unusedSubCat.Children.Count > 0)
                {
                    cat.Header = usedOtherCount > 0
                        ? $"ShareSets & Other ({usedOtherCount} used, {unusedSubCat.Children.Count} unused)"
                        : $"ShareSets & Other ({unusedSubCat.Children.Count} unused)";
                    cat.IsExpanded = usedOtherCount > 0 || hasQuery;
                }
                else
                {
                    cat.Header = $"{cat.Header} ({cat.Children.Count})";
                    cat.IsExpanded = true;
                }
                result.Add(cat);
            }
        }
        return result;
    }

    private static bool PruneOrKeep(WwiseTreeItem node, Dictionary<WwiseHircKey, HircItemContainer> itemsByKey, Func<HircItemContainer, bool> predicate)
    {
        bool selfMatches = node.HircKey.HasValue && itemsByKey.TryGetValue(node.HircKey.Value, out var c) && predicate(c);
        if (selfMatches) return true;

        for (int i = node.Children.Count - 1; i >= 0; i--)
        {
            if (!PruneOrKeep(node.Children[i], itemsByKey, predicate))
                node.Children.RemoveAt(i);
        }
        return node.Children.Count > 0;
    }

    private static WwiseTreeItem MakeCategory(string title, EFontAwesomeIcon icon, Brush brush) => new()
    {
        Header = title,
        IsCategory = true,
        Icon = icon,
        AccentBrush = brush,
        IsExpanded = true
    };

    public static WwiseScopedGraphSelection CollectScopedHircIds(
        WwiseBankGraphIndex index,
        WwiseNameResolver names,
        uint? focusHircId,
        ExportEntry focusExport,
        int maxDownstreamDepth = 4,
        int maxNodes = 65,
        bool includeBusTargets = false)
    {
        WwiseHircKey? focusKey = focusHircId.HasValue ? index?.ResolveKey(focusHircId.Value) : null;
        return CollectScopedHircKeys(index, names, focusKey, focusExport, maxDownstreamDepth, maxNodes, includeBusTargets);
    }

    public static WwiseScopedGraphSelection CollectScopedHircKeys(
        WwiseBankGraphIndex index,
        WwiseNameResolver names,
        WwiseHircKey? focusHircKey,
        ExportEntry focusExport,
        int maxDownstreamDepth = 4,
        int maxNodes = 65,
        bool includeBusTargets = false)
    {
        var resultKeys = new HashSet<WwiseHircKey>();
        if (index == null || index.TotalHircCount == 0)
            return new WwiseScopedGraphSelection([], null, 0, false, "Empty Bank", resultKeys, null);

        var seeds = new List<WwiseHircKey>();
        WwiseHircKey? primaryFocus = null;
        string title = "No Selection";

        if (focusHircKey.HasValue && index.ItemsByKey.TryGetValue(focusHircKey.Value, out var focusContainer))
        {
            primaryFocus = focusHircKey.Value;
            seeds.Add(focusHircKey.Value);
            var (typeLbl, _, _) = WwiseGraphNode.GetPresentation(focusContainer.Type.Value);
            title = names != null && names.TryResolve(focusHircKey.Value.Id, out string resolved)
                ? resolved
                : $"{typeLbl} {focusHircKey.Value.Id}";
        }
        else if (focusExport != null)
        {
            title = focusExport.ObjectName.Instanced;
            uint expId = unchecked((uint)(focusExport.GetProperty<IntProperty>("Id")?.Value ?? 0));
            if (focusExport.ClassName == "WwiseEvent")
            {
                uint nameHash = WwiseHelper.GetId(focusExport.ObjectName.Instanced);
                var k1 = new WwiseHircKey(expId, WwiseHircNamespace.Event);
                var k2 = new WwiseHircKey(nameHash, WwiseHircNamespace.Event);
                if (expId != 0 && index.ItemsByKey.ContainsKey(k1)) seeds.Add(k1);
                if (nameHash != 0 && nameHash != expId && index.ItemsByKey.ContainsKey(k2)) seeds.Add(k2);
            }
            else if (focusExport.ClassName == "WwiseStream" && expId != 0 && index.ItemsBySourceKey.TryGetValue(expId, out var users))
            {
                seeds.AddRange(users.Take(16));
            }
            if (seeds.Count > 0) primaryFocus = seeds[0];
        }

        if (seeds.Count == 0)
        {
            primaryFocus = index.PickDefaultFocusKey();
            if (primaryFocus.HasValue && index.ItemsByKey.TryGetValue(primaryFocus.Value, out var defContainer))
            {
                seeds.Add(primaryFocus.Value);
                var (typeLbl, _, _) = WwiseGraphNode.GetPresentation(defContainer.Type.Value);
                title = names != null && names.TryResolve(primaryFocus.Value.Id, out string resolved)
                    ? resolved
                    : $"{typeLbl} {primaryFocus.Value.Id}";
            }
        }

        if (seeds.Count == 0)
            return new WwiseScopedGraphSelection([], null, 0, false, "Empty Bank", resultKeys, null);

        int cap = Math.Max(12, maxNodes);
        int totalSeen = 0;
        bool truncated = false;

        bool TryAdd(WwiseHircKey key)
        {
            if (key.Id == 0 || !index.ItemsByKey.ContainsKey(key)) return false;
            if (resultKeys.Contains(key)) return true;
            totalSeen++;
            if (resultKeys.Count >= cap)
            {
                truncated = true;
                return false;
            }
            resultKeys.Add(key);
            return true;
        }

        // 1. Always add seeds + upstream parent chain + triggering Actions/Events + referencing users
        foreach (var seed in seeds)
        {
            TryAdd(seed);

            // Walk parent chain up to root so you see where the object lives
            var chain = new List<WwiseHircKey>();
            var visitedUp = new HashSet<WwiseHircKey> { seed };
            var cur = seed;
            while (index.ParentByChildKey.TryGetValue(cur, out var parentKey) && visitedUp.Add(parentKey))
            {
                chain.Add(parentKey);
                TryAdd(parentKey);
                cur = parentKey;
            }

            // Include triggering Actions & Events for the seed itself (always), and for ancestors
            // only if the ancestor isn't a mega-hub targeted by dozens of unrelated events.
            void IncludeIncomingTriggers(WwiseHircKey nodeKey, int maxActionsForNode)
            {
                if (nodeKey.Namespace == WwiseHircNamespace.Action)
                {
                    if (index.EventsByActionId.TryGetValue(nodeKey.Id, out var evs))
                        foreach (uint eid in evs.Take(maxActionsForNode)) TryAdd(new WwiseHircKey(eid, WwiseHircNamespace.Event));
                    return;
                }
                if (!index.ActionsByTargetKey.TryGetValue(nodeKey, out var acts)) return;
                if (nodeKey != seed && acts.Count > maxActionsForNode) return;
                foreach (var actKey in acts.Take(maxActionsForNode))
                {
                    if (!TryAdd(actKey)) break;
                    if (index.EventsByActionId.TryGetValue(actKey.Id, out var evs))
                        foreach (uint eid in evs.Take(8)) TryAdd(new WwiseHircKey(eid, WwiseHircNamespace.Event));
                }
            }

            IncludeIncomingTriggers(seed, maxActionsForNode: 24);
            foreach (var ancestorKey in chain)
                IncludeIncomingTriggers(ancestorKey, maxActionsForNode: 8);

            // For Buses / ShareSets / Attenuations / States / FX / AudioDevices, show the nodes using them
            if (index.BusUsersByBusKey.TryGetValue(seed, out var busUsers))
            {
                foreach (var uk in busUsers) TryAdd(uk);
            }
            if (index.ShareSetUsersByKey.TryGetValue(seed, out var ssUsers))
            {
                foreach (var uk in ssUsers)
                {
                    TryAdd(uk);
                    // For a Bus using this FX/State, also include its parent bus chain so the hierarchy context is visible
                    var upCur = uk;
                    var upVis = new HashSet<WwiseHircKey> { uk };
                    while (index.ParentByChildKey.TryGetValue(upCur, out var upParent) && upVis.Add(upParent))
                    {
                        if (!TryAdd(upParent)) break;
                        upCur = upParent;
                    }
                }
            }
        }

        // 2. BFS downstream from seeds up to maxDownstreamDepth & cap
        var bfsVisited = new HashSet<WwiseHircKey>(seeds);
        var queue = new Queue<(WwiseHircKey Key, int Depth)>();
        foreach (var seed in seeds) queue.Enqueue((seed, 0));

        while (queue.Count > 0)
        {
            var (curKey, depth) = queue.Dequeue();
            if (!index.ItemsByKey.TryGetValue(curKey, out var container)) continue;

            if (includeBusTargets && container.Item is IHasNode hn && hn.NodeBaseParameters.OverrideBusId != 0)
                TryAdd(new WwiseHircKey(hn.NodeBaseParameters.OverrideBusId, WwiseHircNamespace.Bus));

            if (depth >= maxDownstreamDepth) continue;

            var nextKeys = new List<WwiseHircKey>();
            switch (container.Item)
            {
                case Event ev:
                    foreach (uint aid in ev.ActionIds)
                        nextKeys.Add(new WwiseHircKey(aid, WwiseHircNamespace.Action));
                    break;
                case Action act when act.TargetId != 0:
                    var actTarget = new WwiseHircKey(act.TargetId, act.IsBus ? WwiseHircNamespace.Bus : WwiseHircNamespace.AudioNode);
                    if (!index.ItemsByKey.ContainsKey(actTarget) && index.ResolveKey(act.TargetId) is { } fb)
                        actTarget = fb;
                    nextKeys.Add(actTarget);
                    break;
                case Sound snd when WwiseBankOperations.IsSourcePlugin(snd.BankSourceData) && snd.BankSourceData.MediaInformation.SourceId != 0:
                    if (index.ResolveFxKey(snd.BankSourceData.MediaInformation.SourceId, isShareSet: false) is { } sndFxKey)
                        nextKeys.Add(sndFxKey);
                    break;
                case MusicTrack mt:
                    foreach (var s in mt.Sources)
                    {
                        if (WwiseBankOperations.IsSourcePlugin(s) && s.MediaInformation.SourceId != 0 &&
                            index.ResolveFxKey(s.MediaInformation.SourceId, isShareSet: false) is { } mtFxKey)
                            nextKeys.Add(mtFxKey);
                    }
                    break;
                case Bus bus:
                    if (index.ChildrenByParentKey.TryGetValue(curKey, out var childBuses))
                        nextKeys.AddRange(childBuses);
                    if (bus.FxParams?.FxChunks != null)
                    {
                        foreach (var fx in bus.FxParams.FxChunks)
                            if (fx.Id != 0 && index.ResolveFxKey(fx.Id, fx.IsShareSet) is { } bFx)
                                nextKeys.Add(bFx);
                    }
                    if (bus.FxParams != null && bus.FxParams.FxId0 != 0 && index.ResolveFxKey(bus.FxParams.FxId0, bus.FxParams.IsShareSet0) is { } bFx0)
                        nextKeys.Add(bFx0);
                    if (bus.IdDeviceShareset != 0)
                        nextKeys.Add(new WwiseHircKey(bus.IdDeviceShareset, WwiseHircNamespace.AudioDevice));
                    if (bus.StateChunk?.GroupChunks != null)
                    {
                        foreach (var gc in bus.StateChunk.GroupChunks)
                            foreach (var st in gc.StateGroup?.States ?? [])
                                if (st.StateInstanceId != 0)
                                    nextKeys.Add(new WwiseHircKey(st.StateInstanceId, WwiseHircNamespace.State));
                    }
                    break;
                default:
                    if (index.ChildrenByParentKey.TryGetValue(curKey, out var kids))
                        nextKeys.AddRange(kids);
                    break;
            }

            foreach (var nextKey in nextKeys)
            {
                if (!index.ItemsByKey.ContainsKey(nextKey)) continue;
                if (!bfsVisited.Add(nextKey)) continue;

                // Even if capped, keep counting reachable nodes so the banner reports the true count
                if (resultKeys.Count < cap)
                {
                    if (resultKeys.Add(nextKey)) totalSeen++;
                    queue.Enqueue((nextKey, depth + 1));
                }
                else
                {
                    truncated = true;
                    totalSeen++;
                    // Cap the estimate scan too so we never traverse 3,000+ nodes needlessly
                    if (totalSeen < cap + 500)
                        queue.Enqueue((nextKey, depth + 1));
                }
            }
        }

        var resultIds = new HashSet<uint>(resultKeys.Select(k => k.Id));
        return new WwiseScopedGraphSelection(resultIds, primaryFocus?.Id, Math.Max(resultKeys.Count, totalSeen), truncated, title, resultKeys, primaryFocus);
    }

    public static (List<WwiseGraphNode> Nodes, List<WwiseGraphConnection> Connections) BuildGraph(
        WwiserBank bank,
        IMEPackage package,
        WwiseNameResolver names,
        WwiseBusRouting routing,
        bool showBusEdges,
        bool showPackageExports,
        IReadOnlyDictionary<string, Point> savedLocations,
        IReadOnlyList<WwiseValidationIssue> issues,
        IReadOnlyDictionary<uint, ExportEntry> cachedStreamExports = null,
        IReadOnlyDictionary<uint, List<ExportEntry>> cachedEventExports = null,
        HashSet<uint> allowedHircIds = null,
        WwisePackageCrossBankIndex crossBankIndex = null,
        ExportEntry currentBankExport = null,
        HashSet<WwiseHircKey> allowedHircKeys = null)
    {
        var nodes = new List<WwiseGraphNode>();
        var connections = new List<WwiseGraphConnection>();
        if (bank?.HIRC == null) return (nodes, connections);

        IReadOnlyDictionary<uint, ExportEntry> streamExportsById = cachedStreamExports;
        IReadOnlyDictionary<uint, List<ExportEntry>> eventExportsById = cachedEventExports;
        if (streamExportsById == null || eventExportsById == null)
        {
            var streams = new Dictionary<uint, ExportEntry>();
            var events = new Dictionary<uint, List<ExportEntry>>();
            if (package != null)
            {
                foreach (var exp in package.Exports)
                {
                    if (exp.IsDefaultObject) continue;
                    if (exp.ClassName == "WwiseStream")
                    {
                        uint sid = unchecked((uint)(exp.GetProperty<IntProperty>("Id")?.Value ?? 0));
                        if (sid != 0) streams.TryAdd(sid, exp);
                    }
                    else if (exp.ClassName == "WwiseEvent")
                    {
                        uint eid = unchecked((uint)(exp.GetProperty<IntProperty>("Id")?.Value ?? 0));
                        uint nh = WwiseHelper.GetId(exp.ObjectName.Instanced);
                        if (eid != 0) AddToMulti(events, eid, exp);
                        if (nh != 0 && nh != eid) AddToMulti(events, nh, exp);
                    }
                }
            }
            streamExportsById = streams;
            eventExportsById = events;
        }

        var playableIds = new HashSet<uint>(bank.EmbeddedFiles.Select(f => f.Id));
        foreach (uint sid in streamExportsById.Keys) playableIds.Add(sid);

        var issueByKey = (issues ?? [])
            .Where(i => i.ObjectKey.HasValue && i.Severity != WwiseValidationSeverity.Info)
            .GroupBy(i => i.ObjectKey.Value)
            .ToDictionary(g => g.Key, g => string.Join("\n", g.Select(x => $"[{x.Severity}] {x.Message}")));
        var issueById = (issues ?? [])
            .Where(i => !i.ObjectKey.HasValue && i.ObjectId.HasValue && i.Severity != WwiseValidationSeverity.Info)
            .GroupBy(i => i.ObjectId.Value)
            .ToDictionary(g => g.Key, g => string.Join("\n", g.Select(x => $"[{x.Severity}] {x.Message}")));

        var bankItemIds = new HashSet<uint>(bank.HIRC.Items.Select(i => i.Item.Id));
        var hircNodes = new Dictionary<WwiseHircKey, WwiseGraphNode>();
        var hircNodesById = new Dictionary<uint, WwiseGraphNode>();
        foreach (var item in bank.HIRC.Items)
        {
            var hKey = WwiseBankOperations.GetHircKey(item);
            if (allowedHircKeys != null)
            {
                if (!allowedHircKeys.Contains(hKey)) continue;
            }
            else if (allowedHircIds != null && !allowedHircIds.Contains(item.Item.Id))
            {
                continue;
            }
            if (hircNodes.ContainsKey(hKey)) continue;
            bool needCrossBank = item.Item is Action a && a.TargetId != 0 && !bankItemIds.Contains(a.TargetId);
            var node = new WwiseGraphNode(item, names, routing, playableIds, needCrossBank ? crossBankIndex : null, currentBankExport);
            if (issueByKey.TryGetValue(hKey, out string tip) || issueById.TryGetValue(item.Item.Id, out tip))
            {
                node.HasIssue = true;
                node.IssueTooltip = tip;
            }
            hircNodes[hKey] = node;
            hircNodesById.TryAdd(item.Item.Id, node);
            nodes.Add(node);
        }

        WwiseGraphNode FindFxNode(uint fxId, bool preferShareSet)
        {
            if (fxId == 0) return null;
            var primary = new WwiseHircKey(fxId, preferShareSet ? WwiseHircNamespace.FxShareSet : WwiseHircNamespace.FxCustom);
            if (hircNodes.TryGetValue(primary, out var n)) return n;
            var fallback = new WwiseHircKey(fxId, preferShareSet ? WwiseHircNamespace.FxCustom : WwiseHircNamespace.FxShareSet);
            return hircNodes.TryGetValue(fallback, out n) ? n : null;
        }

        var exportNodes = new Dictionary<int, WwiseGraphNode>();
        WwiseGraphNode GetOrAddExportNode(ExportEntry exp)
        {
            if (!exportNodes.TryGetValue(exp.UIndex, out var n))
            {
                n = new WwiseGraphNode(exp);
                exportNodes[exp.UIndex] = n;
                nodes.Add(n);
            }
            return n;
        }

        void Connect(WwiseGraphPin from, WwiseGraphPin to, WwiseConnectionKind kind, Brush stroke, string tip, bool dashed = false)
        {
            if (from == null || to == null) return;
            from.IsConnected = true;
            to.IsConnected = true;
            connections.Add(new WwiseGraphConnection(from, to, kind, stroke, tip,
                dashed ? WwisePalette.DashedStrokeArray : null));
        }

        foreach (var node in hircNodes.Values.ToList())
        {
            var item = node.HircContainer.Item;
            switch (item)
            {
                case Event ev:
                    if (showPackageExports && eventExportsById.TryGetValue(ev.Id, out var ueEvents))
                    {
                        foreach (var ueEv in ueEvents)
                        {
                            var expNode = GetOrAddExportNode(ueEv);
                            Connect(expNode.FindPin(WwisePinKind.EventExportOut), node.FindPin(WwisePinKind.EventIn),
                                WwiseConnectionKind.ExportLink, WwisePalette.UeEventBrush, "UE WwiseEvent → HIRC Event", dashed: true);
                        }
                    }
                    foreach (uint aid in ev.ActionIds)
                    {
                        if (hircNodes.TryGetValue(new WwiseHircKey(aid, WwiseHircNamespace.Action), out var actNode))
                        {
                            Connect(node.FindPin(WwisePinKind.EventActionsOut), actNode.FindPin(WwisePinKind.ActionIn),
                                WwiseConnectionKind.EventToAction, WwisePalette.EventBrush, "Event → Action");
                        }
                    }
                    break;

                case Action act:
                    if (act.TargetId != 0)
                    {
                        var primaryKey = new WwiseHircKey(act.TargetId, act.IsBus ? WwiseHircNamespace.Bus : WwiseHircNamespace.AudioNode);
                        if (!hircNodes.TryGetValue(primaryKey, out var targetNode))
                            hircNodesById.TryGetValue(act.TargetId, out targetNode);
                        if (targetNode != null)
                        {
                            var targetPin = targetNode.FindPin(WwisePinKind.NodeIn) ?? targetNode.FindPin(WwisePinKind.BusIn);
                            Connect(node.FindPin(WwisePinKind.ActionTargetOut), targetPin,
                                WwiseConnectionKind.ActionToTarget, WwisePalette.ActionBrush, $"Action ({act.Type.Value}) → Target");
                        }
                    }
                    break;

                case Sound snd:
                    if (WwiseBankOperations.IsSourcePlugin(snd.BankSourceData))
                    {
                        var sndFxNode = FindFxNode(snd.BankSourceData.MediaInformation.SourceId, preferShareSet: false);
                        if (sndFxNode != null)
                            Connect(node.FindPin(WwisePinKind.MediaOut), sndFxNode.FindPin(WwisePinKind.NodeIn),
                                WwiseConnectionKind.SourcePlugin, WwisePalette.FxBrush, "Sound → Source Plugin FX", dashed: true);
                    }
                    else if (showPackageExports && snd.BankSourceData.StreamType.Value != StreamType.StreamTypeInner.DataBnk &&
                        streamExportsById.TryGetValue(snd.BankSourceData.MediaInformation.SourceId, out var streamExp))
                    {
                        var expNode = GetOrAddExportNode(streamExp);
                        Connect(node.FindPin(WwisePinKind.MediaOut), expNode.FindPin(WwisePinKind.MediaIn),
                            WwiseConnectionKind.ExportLink, WwisePalette.UeStreamBrush, "Sound → UE WwiseStream", dashed: true);
                    }
                    break;

                case MusicTrack mt:
                    foreach (var src in mt.Sources)
                    {
                        if (WwiseBankOperations.IsSourcePlugin(src))
                        {
                            var mtFxNode = FindFxNode(src.MediaInformation.SourceId, preferShareSet: false);
                            if (mtFxNode != null)
                                Connect(node.FindPin(WwisePinKind.MediaOut), mtFxNode.FindPin(WwisePinKind.NodeIn),
                                    WwiseConnectionKind.SourcePlugin, WwisePalette.FxBrush, "MusicTrack → Source Plugin FX", dashed: true);
                        }
                        else if (showPackageExports && src.StreamType.Value != StreamType.StreamTypeInner.DataBnk &&
                            streamExportsById.TryGetValue(src.MediaInformation.SourceId, out var mStreamExp))
                        {
                            var expNode = GetOrAddExportNode(mStreamExp);
                            Connect(node.FindPin(WwisePinKind.MediaOut), expNode.FindPin(WwisePinKind.MediaIn),
                                WwiseConnectionKind.ExportLink, WwisePalette.UeStreamBrush, "MusicTrack → UE WwiseStream", dashed: true);
                        }
                    }
                    break;
            }

            // Hierarchy parent -> child edges
            var childIds = WwiseBankOperations.GetChildrenList(item);
            if (childIds != null)
            {
                var outPin = node.FindPin(WwisePinKind.ChildrenOut);
                foreach (uint cid in childIds)
                {
                    if (hircNodes.TryGetValue(new WwiseHircKey(cid, WwiseHircNamespace.AudioNode), out var childNode))
                    {
                        Connect(outPin, childNode.FindPin(WwisePinKind.NodeIn),
                            WwiseConnectionKind.ParentToChild, node.HeaderBrush, "Parent → Child");
                    }
                }
            }

            // Bus routing & Bus FX / State / Device edges
            if (item is Bus bus)
            {
                if (bus.OverrideBusId != 0 && hircNodes.TryGetValue(new WwiseHircKey(bus.OverrideBusId, WwiseHircNamespace.Bus), out var parentBus))
                {
                    Connect(node.FindPin(WwisePinKind.BusOut), parentBus.FindPin(WwisePinKind.BusIn),
                        WwiseConnectionKind.BusRoute, WwisePalette.BusBrush, "Child Bus → Parent Bus");
                }
                var fxOutPin = node.FindPin(WwisePinKind.FxOut);
                if (fxOutPin != null)
                {
                    if (bus.FxParams?.FxChunks != null)
                    {
                        foreach (var fx in bus.FxParams.FxChunks)
                        {
                            var fxNode = FindFxNode(fx.Id, fx.IsShareSet);
                            if (fxNode != null)
                                Connect(fxOutPin, fxNode.FindPin(WwisePinKind.NodeIn),
                                    WwiseConnectionKind.EffectFx, WwisePalette.FxBrush, $"Bus → FX Slot {fx.FxIndex}", dashed: true);
                        }
                    }
                    if (bus.FxParams != null && bus.FxParams.FxId0 != 0)
                    {
                        var fx0Node = FindFxNode(bus.FxParams.FxId0, bus.FxParams.IsShareSet0);
                        if (fx0Node != null)
                            Connect(fxOutPin, fx0Node.FindPin(WwisePinKind.NodeIn),
                                WwiseConnectionKind.EffectFx, WwisePalette.FxBrush, "Bus → FX0", dashed: true);
                    }
                    if (bus.IdDeviceShareset != 0 && hircNodes.TryGetValue(new WwiseHircKey(bus.IdDeviceShareset, WwiseHircNamespace.AudioDevice), out var devNode))
                    {
                        Connect(fxOutPin, devNode.FindPin(WwisePinKind.NodeIn),
                            WwiseConnectionKind.EffectFx, WwisePalette.OtherBrush, "Bus → Audio Device", dashed: true);
                    }
                    if (bus.StateChunk?.GroupChunks != null)
                    {
                        foreach (var gc in bus.StateChunk.GroupChunks)
                        {
                            foreach (var st in gc.StateGroup?.States ?? [])
                            {
                                if (st.StateInstanceId != 0 && hircNodes.TryGetValue(new WwiseHircKey(st.StateInstanceId, WwiseHircNamespace.State), out var stNode))
                                    Connect(fxOutPin, stNode.FindPin(WwisePinKind.NodeIn),
                                        WwiseConnectionKind.StateLink, WwisePalette.ShareSetBrush, "Bus → State", dashed: true);
                            }
                        }
                    }
                }
            }
            else if (showBusEdges && item is IHasNode hasNode && hasNode.NodeBaseParameters.OverrideBusId != 0 &&
                     hircNodes.TryGetValue(new WwiseHircKey(hasNode.NodeBaseParameters.OverrideBusId, WwiseHircNamespace.Bus), out var targetBus))
            {
                Connect(node.FindPin(WwisePinKind.BusOut), targetBus.FindPin(WwisePinKind.BusIn),
                    WwiseConnectionKind.BusRoute, WwisePalette.BusBrush, "Routes to Bus", dashed: true);
            }
        }

        // Apply saved positions where available; auto-layout any unpositioned nodes.
        bool allHavePositions = savedLocations != null && nodes.Count > 0 && nodes.All(n => savedLocations.ContainsKey(n.NodeKey));
        if (allHavePositions)
        {
            foreach (var n in nodes)
                n.Location = savedLocations[n.NodeKey];
        }
        else
        {
            AutoLayout(nodes, connections);
            if (savedLocations != null && savedLocations.Count > 0)
            {
                foreach (var n in nodes)
                    if (savedLocations.TryGetValue(n.NodeKey, out var pt))
                        n.Location = pt;
            }
        }

        return (nodes, connections);
    }

    private readonly record struct EdgeKey(string FromKey, WwisePinKind FromPin, string ToKey, WwisePinKind ToPin, WwiseConnectionKind Kind);

    private readonly record struct DesiredEdge(
        WwiseGraphNode FromNode, WwisePinKind FromPin,
        WwiseGraphNode ToNode, WwisePinKind ToPin,
        WwiseConnectionKind Kind, Brush Stroke, string Tip, bool Dashed);

    /// <summary>
    /// Incrementally updates <paramref name="liveNodes"/> and <paramref name="liveConnections"/> in-place so
    /// existing Nodify containers, wires, positions, and zoom/pan state are never torn down on routine edits.
    /// Returns true if any nodes or connections were added or removed.
    /// </summary>
    public static bool ReconcileGraph(
        IList<WwiseGraphNode> liveNodes,
        IList<WwiseGraphConnection> liveConnections,
        WwiserBank bank,
        IMEPackage package,
        WwiseNameResolver names,
        WwiseBusRouting routing,
        bool showBusEdges,
        bool showPackageExports,
        IReadOnlyDictionary<string, Point> savedLocations,
        IReadOnlyList<WwiseValidationIssue> issues,
        IReadOnlyDictionary<uint, ExportEntry> cachedStreamExports = null,
        IReadOnlyDictionary<uint, List<ExportEntry>> cachedEventExports = null,
        HashSet<uint> allowedHircIds = null,
        WwisePackageCrossBankIndex crossBankIndex = null,
        ExportEntry currentBankExport = null,
        HashSet<WwiseHircKey> allowedHircKeys = null)
    {
        if (bank?.HIRC == null)
        {
            bool hadAny = liveNodes.Count > 0 || liveConnections.Count > 0;
            liveConnections.Clear();
            liveNodes.Clear();
            return hadAny;
        }

        IReadOnlyDictionary<uint, ExportEntry> streamExportsById = cachedStreamExports;
        IReadOnlyDictionary<uint, List<ExportEntry>> eventExportsById = cachedEventExports;
        if (streamExportsById == null || eventExportsById == null)
        {
            var streams = new Dictionary<uint, ExportEntry>();
            var events = new Dictionary<uint, List<ExportEntry>>();
            if (package != null)
            {
                foreach (var exp in package.Exports)
                {
                    if (exp.IsDefaultObject) continue;
                    if (exp.ClassName == "WwiseStream")
                    {
                        uint sid = unchecked((uint)(exp.GetProperty<IntProperty>("Id")?.Value ?? 0));
                        if (sid != 0) streams.TryAdd(sid, exp);
                    }
                    else if (exp.ClassName == "WwiseEvent")
                    {
                        uint eid = unchecked((uint)(exp.GetProperty<IntProperty>("Id")?.Value ?? 0));
                        uint nh = WwiseHelper.GetId(exp.ObjectName.Instanced);
                        if (eid != 0) AddToMulti(events, eid, exp);
                        if (nh != 0 && nh != eid) AddToMulti(events, nh, exp);
                    }
                }
            }
            streamExportsById = streams;
            eventExportsById = events;
        }

        var playableIds = new HashSet<uint>(bank.EmbeddedFiles.Select(f => f.Id));
        foreach (uint sid in streamExportsById.Keys) playableIds.Add(sid);

        var issueByKey = (issues ?? [])
            .Where(i => i.ObjectKey.HasValue && i.Severity != WwiseValidationSeverity.Info)
            .GroupBy(i => i.ObjectKey.Value)
            .ToDictionary(g => g.Key, g => string.Join("\n", g.Select(x => $"[{x.Severity}] {x.Message}")));
        var issueById = (issues ?? [])
            .Where(i => !i.ObjectKey.HasValue && i.ObjectId.HasValue && i.Severity != WwiseValidationSeverity.Info)
            .GroupBy(i => i.ObjectId.Value)
            .ToDictionary(g => g.Key, g => string.Join("\n", g.Select(x => $"[{x.Severity}] {x.Message}")));

        var existingByKey = new Dictionary<string, WwiseGraphNode>(liveNodes.Count);
        foreach (var n in liveNodes) existingByKey.TryAdd(n.NodeKey, n);

        bool hadExistingNodes = liveNodes.Count > 0;
        var keptKeys = new HashSet<string>();
        var newlyAdded = new List<WwiseGraphNode>();
        var hircNodes = new Dictionary<WwiseHircKey, WwiseGraphNode>();
        var hircNodesById = new Dictionary<uint, WwiseGraphNode>();

        var bankItemIds = new HashSet<uint>(bank.HIRC.Items.Select(i => i.Item.Id));

        // 1. Update existing HIRC nodes in-place or create new ones
        foreach (var item in bank.HIRC.Items)
        {
            var hKey = WwiseBankOperations.GetHircKey(item);
            if (allowedHircKeys != null)
            {
                if (!allowedHircKeys.Contains(hKey)) continue;
            }
            else if (allowedHircIds != null && !allowedHircIds.Contains(item.Item.Id))
            {
                continue;
            }
            if (hircNodes.ContainsKey(hKey)) continue;
            string key = $"HIRC:{(int)hKey.Namespace}:{item.Item.Id}";
            bool needCrossBank = item.Item is Action a && a.TargetId != 0 && !bankItemIds.Contains(a.TargetId);
            var cbIdx = needCrossBank ? crossBankIndex : null;
            if (existingByKey.TryGetValue(key, out var existing) && !existing.IsExportNode && existing.HircType == item.Type.Value)
            {
                existing.UpdateFrom(item, names, routing, playableIds, cbIdx, currentBankExport);
                bool hasIssue = issueByKey.TryGetValue(hKey, out string tip) || issueById.TryGetValue(item.Item.Id, out tip);
                existing.HasIssue = hasIssue;
                existing.IssueTooltip = hasIssue ? tip : null;
                hircNodes[hKey] = existing;
                hircNodesById.TryAdd(item.Item.Id, existing);
                keptKeys.Add(key);
            }
            else
            {
                var created = new WwiseGraphNode(item, names, routing, playableIds, cbIdx, currentBankExport);
                if (issueByKey.TryGetValue(hKey, out string tip) || issueById.TryGetValue(item.Item.Id, out tip))
                {
                    created.HasIssue = true;
                    created.IssueTooltip = tip;
                }
                hircNodes[hKey] = created;
                hircNodesById.TryAdd(item.Item.Id, created);
                keptKeys.Add(key);
                newlyAdded.Add(created);
            }
        }

        WwiseGraphNode FindFxNode(uint fxId, bool preferShareSet)
        {
            if (fxId == 0) return null;
            var primary = new WwiseHircKey(fxId, preferShareSet ? WwiseHircNamespace.FxShareSet : WwiseHircNamespace.FxCustom);
            if (hircNodes.TryGetValue(primary, out var n)) return n;
            var fallback = new WwiseHircKey(fxId, preferShareSet ? WwiseHircNamespace.FxCustom : WwiseHircNamespace.FxShareSet);
            return hircNodes.TryGetValue(fallback, out n) ? n : null;
        }

        // 2. Collect desired UE export nodes and desired edges
        var exportNodes = new Dictionary<int, WwiseGraphNode>();
        WwiseGraphNode GetOrAddExportNode(ExportEntry exp)
        {
            if (exportNodes.TryGetValue(exp.UIndex, out var cached)) return cached;
            string key = $"EXP:{exp.UIndex}";
            if (existingByKey.TryGetValue(key, out var existing) && existing.IsExportNode && existing.Export == exp)
            {
                existing.UpdateFromExport(exp);
                exportNodes[exp.UIndex] = existing;
                keptKeys.Add(key);
                return existing;
            }
            var created = new WwiseGraphNode(exp);
            exportNodes[exp.UIndex] = created;
            keptKeys.Add(key);
            newlyAdded.Add(created);
            return created;
        }

        var desiredEdges = new List<DesiredEdge>();
        var desiredEdgeByKey = new Dictionary<EdgeKey, DesiredEdge>();
        void AddDesiredEdge(WwiseGraphNode fromNode, WwisePinKind fromPin, WwiseGraphNode toNode, WwisePinKind toPin,
            WwiseConnectionKind kind, Brush stroke, string tip, bool dashed = false)
        {
            if (fromNode == null || toNode == null) return;
            if (fromNode.FindPin(fromPin) == null || toNode.FindPin(toPin) == null) return;
            var ek = new EdgeKey(fromNode.NodeKey, fromPin, toNode.NodeKey, toPin, kind);
            if (desiredEdgeByKey.ContainsKey(ek)) return;
            var de = new DesiredEdge(fromNode, fromPin, toNode, toPin, kind, stroke, tip, dashed);
            desiredEdgeByKey[ek] = de;
            desiredEdges.Add(de);
        }

        foreach (var node in hircNodes.Values)
        {
            var item = node.HircContainer.Item;
            switch (item)
            {
                case Event ev:
                    if (showPackageExports && eventExportsById.TryGetValue(ev.Id, out var ueEvents))
                    {
                        foreach (var ueEv in ueEvents)
                        {
                            var expNode = GetOrAddExportNode(ueEv);
                            AddDesiredEdge(expNode, WwisePinKind.EventExportOut, node, WwisePinKind.EventIn,
                                WwiseConnectionKind.ExportLink, WwisePalette.UeEventBrush, "UE WwiseEvent → HIRC Event", dashed: true);
                        }
                    }
                    foreach (uint aid in ev.ActionIds)
                    {
                        if (hircNodes.TryGetValue(new WwiseHircKey(aid, WwiseHircNamespace.Action), out var actNode))
                            AddDesiredEdge(node, WwisePinKind.EventActionsOut, actNode, WwisePinKind.ActionIn,
                                WwiseConnectionKind.EventToAction, WwisePalette.EventBrush, "Event → Action");
                    }
                    break;

                case Action act:
                    if (act.TargetId != 0)
                    {
                        var primaryKey = new WwiseHircKey(act.TargetId, act.IsBus ? WwiseHircNamespace.Bus : WwiseHircNamespace.AudioNode);
                        if (!hircNodes.TryGetValue(primaryKey, out var targetNode))
                            hircNodesById.TryGetValue(act.TargetId, out targetNode);
                        if (targetNode != null)
                        {
                            var targetPin = targetNode.FindPin(WwisePinKind.NodeIn) ?? targetNode.FindPin(WwisePinKind.BusIn);
                            if (targetPin != null)
                                AddDesiredEdge(node, WwisePinKind.ActionTargetOut, targetNode, targetPin.Kind,
                                    WwiseConnectionKind.ActionToTarget, WwisePalette.ActionBrush, $"Action ({act.Type.Value}) → Target");
                        }
                    }
                    break;

                case Sound snd:
                    if (WwiseBankOperations.IsSourcePlugin(snd.BankSourceData))
                    {
                        var sndFxNode = FindFxNode(snd.BankSourceData.MediaInformation.SourceId, preferShareSet: false);
                        if (sndFxNode != null)
                            AddDesiredEdge(node, WwisePinKind.MediaOut, sndFxNode, WwisePinKind.NodeIn,
                                WwiseConnectionKind.SourcePlugin, WwisePalette.FxBrush, "Sound → Source Plugin FX", dashed: true);
                    }
                    else if (showPackageExports && snd.BankSourceData.StreamType.Value != StreamType.StreamTypeInner.DataBnk &&
                        streamExportsById.TryGetValue(snd.BankSourceData.MediaInformation.SourceId, out var streamExp))
                    {
                        var expNode = GetOrAddExportNode(streamExp);
                        AddDesiredEdge(node, WwisePinKind.MediaOut, expNode, WwisePinKind.MediaIn,
                            WwiseConnectionKind.ExportLink, WwisePalette.UeStreamBrush, "Sound → UE WwiseStream", dashed: true);
                    }
                    break;

                case MusicTrack mt:
                    foreach (var src in mt.Sources)
                    {
                        if (WwiseBankOperations.IsSourcePlugin(src))
                        {
                            var mtFxNode = FindFxNode(src.MediaInformation.SourceId, preferShareSet: false);
                            if (mtFxNode != null)
                                AddDesiredEdge(node, WwisePinKind.MediaOut, mtFxNode, WwisePinKind.NodeIn,
                                    WwiseConnectionKind.SourcePlugin, WwisePalette.FxBrush, "MusicTrack → Source Plugin FX", dashed: true);
                        }
                        else if (showPackageExports && src.StreamType.Value != StreamType.StreamTypeInner.DataBnk &&
                            streamExportsById.TryGetValue(src.MediaInformation.SourceId, out var mStreamExp))
                        {
                            var expNode = GetOrAddExportNode(mStreamExp);
                            AddDesiredEdge(node, WwisePinKind.MediaOut, expNode, WwisePinKind.MediaIn,
                                WwiseConnectionKind.ExportLink, WwisePalette.UeStreamBrush, "MusicTrack → UE WwiseStream", dashed: true);
                        }
                    }
                    break;
            }

            var childIds = WwiseBankOperations.GetChildrenList(item);
            if (childIds != null)
            {
                foreach (uint cid in childIds)
                {
                    if (hircNodes.TryGetValue(new WwiseHircKey(cid, WwiseHircNamespace.AudioNode), out var childNode))
                        AddDesiredEdge(node, WwisePinKind.ChildrenOut, childNode, WwisePinKind.NodeIn,
                            WwiseConnectionKind.ParentToChild, node.HeaderBrush, "Parent → Child");
                }
            }

            if (item is Bus bus)
            {
                if (bus.OverrideBusId != 0 && hircNodes.TryGetValue(new WwiseHircKey(bus.OverrideBusId, WwiseHircNamespace.Bus), out var parentBus))
                {
                    AddDesiredEdge(node, WwisePinKind.BusOut, parentBus, WwisePinKind.BusIn,
                        WwiseConnectionKind.BusRoute, WwisePalette.BusBrush, "Child Bus → Parent Bus");
                }
                if (bus.FxParams?.FxChunks != null)
                {
                    foreach (var fx in bus.FxParams.FxChunks)
                    {
                        var fxNode = FindFxNode(fx.Id, fx.IsShareSet);
                        if (fxNode != null)
                            AddDesiredEdge(node, WwisePinKind.FxOut, fxNode, WwisePinKind.NodeIn,
                                WwiseConnectionKind.EffectFx, WwisePalette.FxBrush, $"Bus → FX Slot {fx.FxIndex}", dashed: true);
                    }
                }
                if (bus.FxParams != null && bus.FxParams.FxId0 != 0)
                {
                    var fx0Node = FindFxNode(bus.FxParams.FxId0, bus.FxParams.IsShareSet0);
                    if (fx0Node != null)
                        AddDesiredEdge(node, WwisePinKind.FxOut, fx0Node, WwisePinKind.NodeIn,
                            WwiseConnectionKind.EffectFx, WwisePalette.FxBrush, "Bus → FX0", dashed: true);
                }
                if (bus.IdDeviceShareset != 0 && hircNodes.TryGetValue(new WwiseHircKey(bus.IdDeviceShareset, WwiseHircNamespace.AudioDevice), out var devNode))
                {
                    AddDesiredEdge(node, WwisePinKind.FxOut, devNode, WwisePinKind.NodeIn,
                        WwiseConnectionKind.EffectFx, WwisePalette.OtherBrush, "Bus → Audio Device", dashed: true);
                }
                if (bus.StateChunk?.GroupChunks != null)
                {
                    foreach (var gc in bus.StateChunk.GroupChunks)
                    {
                        foreach (var st in gc.StateGroup?.States ?? [])
                        {
                            if (st.StateInstanceId != 0 && hircNodes.TryGetValue(new WwiseHircKey(st.StateInstanceId, WwiseHircNamespace.State), out var stNode))
                                AddDesiredEdge(node, WwisePinKind.FxOut, stNode, WwisePinKind.NodeIn,
                                    WwiseConnectionKind.StateLink, WwisePalette.ShareSetBrush, "Bus → State", dashed: true);
                        }
                    }
                }
            }
            else if (showBusEdges && item is IHasNode hasNode && hasNode.NodeBaseParameters.OverrideBusId != 0 &&
                     hircNodes.TryGetValue(new WwiseHircKey(hasNode.NodeBaseParameters.OverrideBusId, WwiseHircNamespace.Bus), out var targetBus))
            {
                AddDesiredEdge(node, WwisePinKind.BusOut, targetBus, WwisePinKind.BusIn,
                    WwiseConnectionKind.BusRoute, WwisePalette.BusBrush, "Routes to Bus", dashed: true);
            }
        }

        // 3. Remove obsolete connections first (before removing obsolete nodes)
        bool topologyChanged = false;
        var existingConnByKey = new Dictionary<EdgeKey, WwiseGraphConnection>(liveConnections.Count);
        for (int i = liveConnections.Count - 1; i >= 0; i--)
        {
            var c = liveConnections[i];
            var ek = new EdgeKey(c.From.Owner.NodeKey, c.From.Kind, c.To.Owner.NodeKey, c.To.Kind, c.Kind);
            if (!desiredEdgeByKey.TryGetValue(ek, out var de) || !ReferenceEquals(c.From.Owner, de.FromNode) || !ReferenceEquals(c.To.Owner, de.ToNode))
            {
                liveConnections.RemoveAt(i);
                topologyChanged = true;
            }
            else
            {
                c.ToolTipText = de.Tip;
                existingConnByKey[ek] = c;
            }
        }

        // 4. Remove obsolete nodes
        for (int i = liveNodes.Count - 1; i >= 0; i--)
        {
            var n = liveNodes[i];
            if (!keptKeys.Contains(n.NodeKey) ||
                (!n.IsExportNode && (!hircNodes.TryGetValue(n.HircKey, out var kept) || !ReferenceEquals(kept, n))) ||
                (n.IsExportNode && (!exportNodes.TryGetValue(n.Export.UIndex, out var keptExp) || !ReferenceEquals(keptExp, n))))
            {
                liveNodes.RemoveAt(i);
                topologyChanged = true;
            }
        }

        // 5. Place & add brand-new nodes
        if (newlyAdded.Count > 0)
        {
            topologyChanged = true;
            if (!hadExistingNodes || liveNodes.Count == 0)
            {
                foreach (var n in newlyAdded) liveNodes.Add(n);
            }
            else
            {
                PlaceNewlyAddedNodes(liveNodes, newlyAdded, desiredEdges, savedLocations);
                foreach (var n in newlyAdded) liveNodes.Add(n);
            }
        }

        // 6. Add brand-new connections
        foreach (var de in desiredEdges)
        {
            var ek = new EdgeKey(de.FromNode.NodeKey, de.FromPin, de.ToNode.NodeKey, de.ToPin, de.Kind);
            if (existingConnByKey.ContainsKey(ek)) continue;
            var fromPin = de.FromNode.FindPin(de.FromPin);
            var toPin = de.ToNode.FindPin(de.ToPin);
            if (fromPin == null || toPin == null) continue;
            liveConnections.Add(new WwiseGraphConnection(fromPin, toPin, de.Kind, de.Stroke, de.Tip,
                de.Dashed ? WwisePalette.DashedStrokeArray : null));
            topologyChanged = true;
        }

        // If the graph was completely empty before (e.g. first items in a brand-new bank or full Re-ID),
        // run full AutoLayout once so the new graph starts neatly arranged.
        if (!hadExistingNodes && liveNodes.Count > 0)
        {
            AutoLayout(liveNodes.ToList(), liveConnections.ToList());
            if (savedLocations != null && savedLocations.Count > 0)
            {
                foreach (var n in liveNodes)
                    if (savedLocations.TryGetValue(n.NodeKey, out var pt))
                        n.Location = pt;
            }
        }

        // 7. Refresh pin IsConnected flags only if topology changed
        if (topologyChanged)
        {
            var connectedPins = new HashSet<WwiseGraphPin>();
            foreach (var c in liveConnections)
            {
                connectedPins.Add(c.From);
                connectedPins.Add(c.To);
            }
            foreach (var n in liveNodes)
            {
                foreach (var p in n.Inputs) p.IsConnected = connectedPins.Contains(p);
                foreach (var p in n.Outputs) p.IsConnected = connectedPins.Contains(p);
            }
        }

        return topologyChanged;
    }

    private static void PlaceNewlyAddedNodes(
        IList<WwiseGraphNode> existingNodes,
        List<WwiseGraphNode> newlyAdded,
        List<DesiredEdge> edges,
        IReadOnlyDictionary<string, Point> savedLocations)
    {
        const double colStep = 310;
        const double rowStep = 135;

        var placed = new HashSet<WwiseGraphNode>(existingNodes);
        var occupied = existingNodes.Select(n => new Rect(n.Location, WwiseGraphLayout.EstimateNodeSize(n))).ToList();

        Point FindFreeSpot(Point preferred, Size size)
        {
            var pt = preferred;
            for (int tries = 0; tries < 40; tries++)
            {
                var r = new Rect(pt.X - 12, pt.Y - 10, size.Width + 24, size.Height + 20);
                if (!occupied.Any(o => o.IntersectsWith(r)))
                {
                    occupied.Add(new Rect(pt, size));
                    return pt;
                }
                pt = new Point(pt.X, pt.Y + rowStep);
            }
            occupied.Add(new Rect(pt, size));
            return pt;
        }

        // 1. Honor explicit saved locations first (e.g. right-click canvas add)
        foreach (var n in newlyAdded)
        {
            if (savedLocations != null && savedLocations.TryGetValue(n.NodeKey, out var pt))
            {
                n.Location = pt;
                placed.Add(n);
                occupied.Add(new Rect(pt, WwiseGraphLayout.EstimateNodeSize(n)));
            }
        }

        // 2. Iteratively place new nodes beside already-placed connected neighbors (handles chains like UEEvent -> Event -> Action -> Sound)
        for (int pass = 0; pass < 5; pass++)
        {
            bool progress = false;
            foreach (var n in newlyAdded)
            {
                if (placed.Contains(n)) continue;
                var size = WwiseGraphLayout.EstimateNodeSize(n);

                // Prefer placing to the LEFT of a placed outgoing target (Event -> Action -> Sound)
                var outNeighbor = edges.FirstOrDefault(e => ReferenceEquals(e.FromNode, n) && placed.Contains(e.ToNode)).ToNode;
                if (outNeighbor != null)
                {
                    n.Location = FindFreeSpot(new Point(outNeighbor.Location.X - colStep, outNeighbor.Location.Y), size);
                    placed.Add(n);
                    progress = true;
                    continue;
                }

                // Or place to the RIGHT of a placed incoming source (Container -> Sound, Sound -> WwiseStream)
                var inNeighbor = edges.FirstOrDefault(e => ReferenceEquals(e.ToNode, n) && placed.Contains(e.FromNode)).FromNode;
                if (inNeighbor != null)
                {
                    n.Location = FindFreeSpot(new Point(inNeighbor.Location.X + colStep, inNeighbor.Location.Y), size);
                    placed.Add(n);
                    progress = true;
                }
            }
            if (!progress) break;
        }

        // 3. Any remaining unattached new nodes (or brand-new standalone Event->Action->Sound chains) get neatly laid out below existing nodes
        var unplaced = newlyAdded.Where(n => !placed.Contains(n)).ToList();
        if (unplaced.Count > 0)
        {
            double minX = existingNodes.Count > 0 ? existingNodes.Min(n => n.Location.X) : 40;
            double bottomY = existingNodes.Count > 0
                ? existingNodes.Max(n => n.Location.Y + WwiseGraphLayout.EstimateNodeSize(n).Height) + 60
                : 40;

            var unplacedSet = new HashSet<WwiseGraphNode>(unplaced);
            var subEdges = new List<WwiseGraphConnection>();
            foreach (var de in edges)
            {
                if (unplacedSet.Contains(de.FromNode) && unplacedSet.Contains(de.ToNode))
                {
                    var fp = de.FromNode.FindPin(de.FromPin);
                    var tp = de.ToNode.FindPin(de.ToPin);
                    if (fp != null && tp != null)
                        subEdges.Add(new WwiseGraphConnection(fp, tp, de.Kind, de.Stroke, de.Tip));
                }
            }

            AutoLayout(unplaced, subEdges);
            double subMinX = unplaced.Min(n => n.Location.X);
            double subMinY = unplaced.Min(n => n.Location.Y);
            double dx = minX - subMinX;
            double dy = bottomY - subMinY;
            foreach (var n in unplaced)
                n.Location = new Point(n.Location.X + dx, n.Location.Y + dy);
        }
    }

    /// <summary>
    /// Sugiyama-style layered DAG auto-layout with edge-span tightening, crossing minimization,
    /// and quadratic vertical alignment (PAV) so connected nodes stay close together.
    /// </summary>
    public static void AutoLayout(
        IReadOnlyList<WwiseGraphNode> nodes,
        IReadOnlyList<WwiseGraphConnection> connections,
        IReadOnlyDictionary<WwiseGraphNode, Size> measuredSizes = null)
    {
        WwiseGraphLayout.Arrange(nodes, connections, measuredSizes);
    }

    private static void AddToMulti<TKey, TVal>(Dictionary<TKey, List<TVal>> dict, TKey key, TVal val)
    {
        if (!dict.TryGetValue(key, out var list))
        {
            list = [];
            dict[key] = list;
        }
        if (!list.Contains(val)) list.Add(val);
    }
}
