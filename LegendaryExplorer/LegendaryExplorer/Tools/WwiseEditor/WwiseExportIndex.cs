using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorer.Tools.WwiseEditor;

/// <summary>The identity and display values of an export in the current draft.</summary>
public sealed partial record WwiseExportReference
{
    public ExportEntry Export { get; }
    public PendingWwiseStream PendingStream { get; }
    public PendingWwiseEvent PendingEvent { get; init; }
    internal ExportEntry EventExport => PendingEvent?.WrittenExport ?? Export;
    internal object EventIdentity => (object)EventExport ?? PendingEvent;
    public string Name { get; init; }
    public uint Id { get; init; }
    public bool IsEvent => PendingEvent != null || Export?.ClassName == "WwiseEvent";
    // Match the voice line, ignoring digits in speaker/bank names and any Unreal instance suffix.
    [GeneratedRegex(@"^VO_([0-9]+)_[mf](?:_Play)?(?:_[0-9]+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DialogueEventName();

    [GeneratedRegex(@"(?:^|[_,])([0-9]+)_[mf](?:_wav)?(?:_[0-9]+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DialogueStreamName();

    internal int? GetDialogueStringRef()
    {
        var match = (IsEvent ? DialogueEventName() : DialogueStreamName()).Match(Name);
        return match.Success && int.TryParse(match.Groups[1].ValueSpan, out int id) && id > 0 ? id : null;
    }

    internal int? BankIndex { get; }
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
        : EventOrdinal == 0 && Id != 0 ? $"EVENT:{Id}"
        : Export != null ? $"EXP:{Export.UIndex}" : $"EVENT:{Id}:{EventOrdinal}";

    /// <summary>How many events with the same ID come before this one.</summary>
    internal int EventOrdinal { get; init; }

    private WwiseExportReference(ExportEntry entry)
    {
        Export = entry;
        Name = entry.ObjectName.Instanced;
        Id = IsEvent ? WwisePackageSync.GetEventId(entry) : unchecked((uint)(entry.GetProperty<IntProperty>("Id")?.Value ?? 0));
        if (IsEvent)
            BankIndex = WwisePackageSync.GetEventBankIndex(entry);
        else
        {
            string fn = entry.GetProperty<NameProperty>("Filename")?.Value.Instanced;
            Storage = string.IsNullOrEmpty(fn) ? "PCC" : $"{fn}.afc";
        }
    }

    public WwiseExportReference(PendingWwiseStream stream)
    {
        PendingStream = stream;
        Export = stream.Replacement;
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
    public IReadOnlyList<WwiseExportReference> EventRows => eventRows;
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

    public WwiseValidationIssue CheckPrefetch(uint id, byte[] prefix, long size)
    {
        // LE3's ending files hold two copies of some streams, one for each bank that uses them. One match is enough.
        WwiseValidationIssue result = null;
        foreach (var stream in StreamRows.Where(s => s.Id == id))
        {
            var issue = WwisePackageSync.CheckPrefetchStream(id, prefix, size, stream.Export, stream.PendingStream?.Wem);
            if (issue == null) return null;
            // A copy that can't be read may still be the match, so it outranks one that differs.
            if (result == null || issue.Severity != WwiseValidationSeverity.Error) result = issue;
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

    /// <summary>Whether both indexes list the same exports with the same names, IDs, owners and storage.</summary>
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
        ev = ev with { EventOrdinal = ev.Id == 0 ? eventRows.Count : Events.GetValueOrDefault(ev.Id)?.Count ?? 0 };
        eventRows.Add(ev);
        if (ev.Id == 0) return;
        if (EventIds.Add(ev.Id)) Events.Add(ev.Id, []);
        Events[ev.Id].Add(ev);
    }

    private static bool SameEvent(WwiseExportReference a, WwiseExportReference b) =>
        ReferenceEquals(a.EventIdentity, b.EventIdentity);

    public WwiseExportReference Resolve(WwiseExportReference previous)
    {
        if (previous == null) return null;
        if (!previous.IsEvent) return Streams.GetValueOrDefault(previous.Id);
        return eventRows.FirstOrDefault(e => SameEvent(previous, e))
            ?? eventRows.FirstOrDefault(e => e.Name == previous.Name && e.NodeKey == previous.NodeKey);
    }

    private WwiseExportIndex source;
    private ExportEntry projectedBank;
    private List<PendingPackageChange> projectedChanges;

    public WwiseExportIndex WithChanges(ExportEntry bank, IEnumerable<PendingPackageChange> changes,
        WwiseExportIndex previous = null)
    {
        var pending = changes.ToList();
        // Most inspector edits only change HIRC data. Reuse the projection until its inputs change.
        if (previous?.source == this && previous.projectedBank == bank && pending.SequenceEqual(previous.projectedChanges)) return previous;

        // Foreign events must not appear as paired in the graph, inspector, or validation.
        var events = eventRows.Where(e => e.BankIndex == 0 || e.BankIndex == bank.UIndex).ToList();
        if (pending.Count == 0 && events.Count == eventRows.Count) return this;
        var streams = new List<WwiseExportReference>(StreamRows);
        var result = new WwiseExportIndex { source = this, projectedBank = bank, projectedChanges = pending };
        foreach (var change in pending)
        {
            foreach (var stream in change.Streams)
            {
                if (stream.Replacement != null)
                {
                    int index = streams.FindIndex(s => s.Export == stream.Replacement && s.Id == stream.Id);
                    if (index >= 0) streams[index] = new WwiseExportReference(stream);
                }
                else if (!StreamIds.Contains(stream.Id)) streams.Add(new WwiseExportReference(stream));
            }

            foreach (var ev in change.Events)
            {
                // CreateOrUpdateWwiseEventExport prefers a same-name sibling, then an ID match.
                int i = events.FindIndex(e => (e.Export == null || e.Export.Parent == bank.Parent)
                    && e.Name.Equals(ev.Name, StringComparison.OrdinalIgnoreCase));
                if (i < 0) i = events.FindIndex(e => e.Id == ev.Id && (e.IsPending || e.BankIndex == bank.UIndex));
                if (i < 0) i = events.FindIndex(e => e.Id == ev.Id);
                if (i < 0) events.Add(new WwiseExportReference(ev));
                else events[i] = events[i] with { Id = ev.Id, PendingEvent = ev, IsPending = true };
            }

            foreach (var link in change.EventLinks)
            {
                int i = events.FindIndex(e => SameEvent(link.Source, e));
                if (i >= 0) events[i] = events[i] with { Id = link.TargetId, IsPending = true };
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
                uint oldId = ev.Id;
                if (!map.TryGetValue(oldId, out uint id)) continue;
                events[i] = ev with { Id = id, Name = rename.EventNames.GetValueOrDefault(oldId, ev.Name), IsPending = true };
            }
        }
        foreach (var stream in streams) result.AddStream(stream);
        foreach (var ev in events) result.AddEvent(ev);
        return result;
    }
}
