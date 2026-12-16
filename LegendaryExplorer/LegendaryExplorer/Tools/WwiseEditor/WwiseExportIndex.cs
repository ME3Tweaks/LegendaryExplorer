using System;
using System.Collections.Generic;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorer.Tools.WwiseEditor;

/// <summary>The identity and display values of an export in the current draft.</summary>
public sealed record WwiseExportReference
{
    public ExportEntry Export { get; }
    public PendingWwiseStream PendingStream { get; }
    public PendingWwiseEvent PendingEvent { get; init; }
    public string Name { get; init; }
    public uint Id { get; init; }
    public bool IsEvent => PendingEvent != null || Export?.ClassName == "WwiseEvent";
    public bool IsPending { get; init; }
    public string Label
    {
        get
        {
            string type = IsEvent ? "WwiseEvent" : "WwiseStream";
            if (Export != null) type += $" #{Export.UIndex}";
            return IsPending ? $"{type} (pending)" : type;
        }
    }
    public string Storage { get; }
    public string NodeKey => !IsEvent ? $"STREAM:{Id}"
        : EventOrdinal == 0 ? $"EVENT:{Id}"
        : Export != null ? $"EXP:{Export.UIndex}" : $"EVENT:{Id}:{EventOrdinal}";

    /// <summary>How many events with the same ID come before this one.</summary>
    internal int EventOrdinal { get; init; }

    private WwiseExportReference(ExportEntry entry)
    {
        Export = entry;
        Name = entry.ObjectName.Instanced;
        Id = unchecked((uint)(entry.GetProperty<IntProperty>("Id")?.Value ?? 0));
        if (IsEvent)
        {
            if (entry.Game.IsGame2())
            {
                try
                {
                    uint binaryId = entry.GetBinaryData<WwiseEvent>().WwiseEventID;
                    if (binaryId != 0) Id = binaryId;
                }
                catch { /* Fall back to the property or name on malformed LE2 exports. */ }
            }
            if (Id == 0) Id = WwiseHelper.GetId(Name);
        }
        else
        {
            string fn = entry.GetProperty<NameProperty>("Filename")?.Value.Instanced;
            Storage = string.IsNullOrEmpty(fn) ? "PCC" : $"{fn}.afc";
        }
    }

    public WwiseExportReference(PendingWwiseStream stream)
    {
        PendingStream = stream;
        Id = stream.Id;
        Name = stream.Name;
        Storage = stream.Storage;
        IsPending = true;
    }

    public WwiseExportReference(PendingWwiseEvent ev)
    {
        PendingEvent = ev;
        Id = ev.Id;
        Name = ev.Name;
        IsPending = true;
    }

    public static implicit operator WwiseExportReference(ExportEntry entry) => entry == null ? null : new(entry);
}

/// <summary>Package exports as they will appear after the active draft edits, without creating any package entries.</summary>
public sealed class WwiseExportIndex
{
    public static readonly WwiseExportIndex Empty = new();
    public Dictionary<uint, WwiseExportReference> Streams { get; } = [];
    public Dictionary<uint, List<WwiseExportReference>> Events { get; } = [];
    public HashSet<uint> StreamIds { get; } = [];
    public HashSet<uint> EventIds { get; } = [];
    public List<WwiseExportReference> StreamRows { get; } = [];
    private readonly List<WwiseExportReference> eventRows = [];
    public string BankName { get; private set; }

    public static WwiseExportIndex Build(IMEPackage package)
    {
        var result = new WwiseExportIndex();
        if (package == null) return result;
        foreach (var exp in package.Exports)
        {
            if (exp.IsDefaultObject) continue;
            if (exp.ClassName == "WwiseStream") result.AddStream(exp);
            else if (exp.ClassName == "WwiseEvent") result.AddEvent(exp);
        }
        return result;
    }

    public static Dictionary<uint, ExportEntry> StreamExports(IMEPackage package)
    {
        var streams = new Dictionary<uint, ExportEntry>();
        foreach (var exp in package.Exports)
        {
            if (exp.IsDefaultObject || exp.ClassName != "WwiseStream") continue;
            uint id = unchecked((uint)(exp.GetProperty<IntProperty>("Id")?.Value ?? 0));
            if (id != 0) streams.TryAdd(id, exp);
        }
        return streams;
    }

    /// <summary>Whether both indexes list the same exports with the same names, IDs and storage.</summary>
    public bool HasSameExports(WwiseExportIndex other) =>
        StreamRows.SequenceEqual(other.StreamRows) && eventRows.SequenceEqual(other.eventRows);

    private void AddStream(WwiseExportReference stream)
    {
        StreamRows.Add(stream);
        if (stream.Id != 0 && StreamIds.Add(stream.Id)) Streams.Add(stream.Id, stream);
    }

    private void AddEvent(WwiseExportReference ev)
    {
        // Distinct exports can pair with the same HIRC event. Keep a stable key for the first
        // one as it transitions from pending to applied, and retain the others by package index.
        ev = ev with { EventOrdinal = Events.TryGetValue(ev.Id, out var others) ? others.Count(e => e.Id == ev.Id) : 0 };
        eventRows.Add(ev);
        AddAlias(ev.Id);
        uint nameId = WwiseHelper.GetId(ev.Name);
        if (nameId != ev.Id) AddAlias(nameId);

        void AddAlias(uint id)
        {
            if (id == 0) return;
            if (EventIds.Add(id)) Events.Add(id, []);
            Events[id].Add(ev);
        }
    }

    public WwiseExportReference Resolve(WwiseExportReference previous)
    {
        if (previous == null) return null;
        if (!previous.IsEvent) return Streams.GetValueOrDefault(previous.Id);
        if (!Events.TryGetValue(previous.Id, out var matches)) return null;
        return matches.FirstOrDefault(e => e.Export == previous.Export && e.Name == previous.Name)
            ?? matches.FirstOrDefault(e => e.NodeKey == previous.NodeKey);
    }

    private WwiseExportIndex source;
    private List<PendingPackageChange> projectedChanges;

    public WwiseExportIndex WithChanges(ExportEntry bank, IEnumerable<PendingPackageChange> changes,
        WwiseExportIndex previous = null)
    {
        var pending = changes.ToList();
        if (pending.Count == 0) return this;
        // Most inspector edits only change HIRC data. Reuse the projection until its inputs change.
        if (previous?.source == this && pending.SequenceEqual(previous.projectedChanges)) return previous;

        var streams = new List<WwiseExportReference>(StreamRows);
        var events = new List<WwiseExportReference>(eventRows);
        var result = new WwiseExportIndex { source = this, projectedChanges = pending };
        foreach (var change in pending)
        {
            foreach (var stream in change.Streams)
            {
                // A previous attempt to apply may have written this stream before a later export failed.
                if (!StreamIds.Contains(stream.Id)) streams.Add(new WwiseExportReference(stream));
            }

            foreach (var ev in change.Events)
            {
                // CreateOrUpdateWwiseEventExport prefers a same-name sibling, then an ID match.
                int i = events.FindIndex(e => (e.Export == null || e.Export.Parent == bank.Parent)
                    && e.Name.Equals(ev.Name, StringComparison.OrdinalIgnoreCase));
                if (i < 0) i = events.FindIndex(e => e.Id == ev.Id || WwiseHelper.GetId(e.Name) == ev.Id);
                if (i < 0) events.Add(new WwiseExportReference(ev));
                else events[i] = events[i] with { Id = ev.Id, PendingEvent = ev, IsPending = true };
            }

            if (change.ReId is not { } rename) continue;
            result.BankName = rename.BankName;
            for (int i = 0; i < streams.Count; i++)
            {
                var stream = streams[i];
                if (rename.Result.StreamSourceIdMap.TryGetValue(stream.Id, out uint id))
                    streams[i] = stream with { Id = id, Name = rename.StreamNames.GetValueOrDefault(stream.Id, stream.Name), IsPending = true };
            }
            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                var map = rename.Result.HircIdMap;
                uint oldId = map.ContainsKey(ev.Id) ? ev.Id : WwiseHelper.GetId(ev.Name);
                if (!map.TryGetValue(oldId, out uint id)) continue;
                if (ev.PendingEvent == null && WwisePackageSync.GetLinkedBankExport(ev.Export) is { } owner && owner != bank) continue;
                events[i] = ev with { Id = id, Name = rename.EventNames.GetValueOrDefault(oldId, ev.Name), IsPending = true };
            }
        }
        foreach (var stream in streams) result.AddStream(stream);
        foreach (var ev in events) result.AddEvent(ev);
        return result;
    }
}
