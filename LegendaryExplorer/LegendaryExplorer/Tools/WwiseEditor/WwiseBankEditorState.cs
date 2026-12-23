using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using MediaInformation = ME3Tweaks.Wwiser.Model.Hierarchy.MediaInformation;
using StreamType = ME3Tweaks.Wwiser.Model.Hierarchy.Enums.StreamType;
using EmbeddedFile = ME3Tweaks.Wwiser.EmbeddedFile;
using WwiseBankParser = ME3Tweaks.Wwiser.WwiseBankParser;
using WwiserBank = ME3Tweaks.Wwiser.WwiseBank;

namespace LegendaryExplorer.Tools.WwiseEditor;

/// <summary>The same encoded audio backs playback in the draft and export creation on Apply.</summary>
public sealed record PendingWwiseStream(uint Id, string Name, byte[] Wem, string AfcName = null, bool Dialogue = false)
{
    public string Name { get; } = WwisePackageSync.GetStreamExportName(Name, Id);
    public string Storage => string.IsNullOrWhiteSpace(AfcName) ? "PCC"
        : AfcName.EndsWith(".afc", StringComparison.OrdinalIgnoreCase) ? AfcName : $"{AfcName}.afc";

    public bool Prefetch { get; init; }
    public ExportEntry Replacement { get; init; }

    internal ExportEntry CreateExport(ExportEntry bank, WwiseBankWriteBatch batch = null, bool? isLocalised = null) =>
        WwisePackageSync.CreateWwiseStreamExport(bank.FileRef, bank, Name, Id, Wem, isLocalised ?? Dialogue, AfcName,
            Dialogue ? WwisePackageSync.GetOrCreateDialogueStreamParent(bank) : null, batch);
}

public sealed record PendingWwiseEvent(uint Id, string Name, float? DurationSeconds = null,
    bool Localised = false, bool LinkStreams = true, bool EstimateDuration = true)
{
    // Keep the exact export for subsequent links and graph reconciliation after Apply.
    internal ExportEntry WrittenExport { get; set; }

    /// <summary>
    /// Writes the export under this event's own ID. <paramref name="draftId"/> is the event's ID in the draft, which
    /// differs when the bank was re-ID'd after this change; <paramref name="streams"/> is keyed by the draft's IDs.
    /// </summary>
    internal void Write(ExportEntry bank, WwiserBank draft, uint draftId, IReadOnlyDictionary<uint, ExportEntry> streams)
    {
        var ids = LinkStreams ? WwisePackageSync.CollectReachableStreamIds(draft, draftId) : [];
        float? duration = EstimateDuration
            ? WwisePackageSync.EstimateEventDurationSeconds(draft, draftId, streams) ?? DurationSeconds
            : DurationSeconds;
        WrittenExport = WwisePackageSync.CreateOrUpdateWwiseEventExport(bank.FileRef, bank, Name, Id,
            ids.Where(streams.ContainsKey).Select(id => streams[id]), duration, Localised ? true : null);
    }
}

internal sealed record PendingEventLink(WwiseExportReference Source, uint TargetId);

public sealed record PendingBankReId(string BankName, WwiseBankReIdResult Result,
    IReadOnlyDictionary<uint, string> EventNames, IReadOnlyDictionary<uint, string> StreamNames);

/// <summary>
/// A package change an edit depends on, such as the WwiseStream export holding audio the edit imported.
/// It runs when the edit is applied, so undoing or discarding the edit before then leaves the package untouched.
/// </summary>
public sealed class PendingPackageChange(string description, Action<ExportEntry> apply = null)
{
    public string Description { get; } = description;
    internal Action<ExportEntry> Apply { get; } = apply;
    public IReadOnlyList<PendingWwiseStream> Streams { get; init; } = [];
    public IReadOnlyList<PendingWwiseEvent> Events { get; init; } = [];
    internal IReadOnlyList<PendingEventLink> EventLinks { get; init; } = [];
    public PendingBankReId ReId { get; internal set; }
    internal bool SyncAllEvents { get; init; }
    internal Dictionary<WwiseHircKey, string> NewNodeLabels { get; } = [];
    internal bool LabelsOnly { get; init; }
}

/// <summary>Describes what caused <see cref="WwiseBankEditorState.StateChanged"/> to fire.</summary>
public enum WwiseBankStateChangeKind
{
    Loaded,
    Edited,
    UndoRedo,
    Applied,
    Unloaded
}

public sealed class WwiseBankStateChangedEventArgs(WwiseBankStateChangeKind kind) : EventArgs
{
    public WwiseBankStateChangeKind Kind { get; } = kind;
}

/// <summary>
/// Manages an editable in-memory WwiseBank draft with full snapshot-based Undo/Redo,
/// dirty state tracking, validation, and atomic Apply/Revert back to the Unreal ExportEntry.
/// </summary>
public sealed class WwiseBankEditorState
{
    public sealed record EditStep(
        string Description,
        byte[] BeforeStructure,
        List<EmbeddedFile> BeforeMedia,
        byte[] AfterStructure,
        List<EmbeddedFile> AfterMedia,
        PendingPackageChange PackageChange,
        ImmutableDictionary<WwiseHircKey, string> BeforeLabels,
        ImmutableDictionary<WwiseHircKey, string> AfterLabels);

    public sealed record PreparedBankLoad(
        ExportEntry Export,
        WwiseBank UnrealBank,
        WwiserBank Draft,
        bool IsReadOnly,
        string ReadOnlyReason,
        byte[] ExportData = null)
    {
        public ImmutableDictionary<WwiseHircKey, string> Labels { get; init; } = ImmutableDictionary<WwiseHircKey, string>.Empty;
    }

    private readonly Stack<EditStep> undoStack = new();
    private readonly Stack<EditStep> redoStack = new();

    private void ClearHistory()
    {
        undoStack.Clear();
        redoStack.Clear();
    }

    public ExportEntry BankExport { get; private set; }
    public WwiseBank UnrealBank { get; private set; }
    public WwiserBank Draft { get; private set; }
    public ImmutableDictionary<WwiseHircKey, string> Labels { get; private set; } = ImmutableDictionary<WwiseHircKey, string>.Empty;
    public bool IsLoaded => BankExport != null && Draft != null;
    public bool IsReadOnly { get; private set; }
    public string ReadOnlyReason { get; private set; }

    /// <summary>Cached serialized structure bytes of the current Draft so consecutive edits only serialize once.</summary>
    private byte[] currentStructureBytes;

    /// <summary>The export's data as loaded or last applied, to spot changes made outside the editor.</summary>
    private byte[] knownExportData;

    // Unavailable external streams are legal, but never authorize changing their bank bytes alone.
    private Dictionary<uint, byte[]> loadedPrefetches = [];

    private void RememberPrefetches()
    {
        loadedPrefetches.Clear();
        if (Draft == null) return;
        var ids = WwiseBankOperations.PrefetchIds(Draft);
        foreach (var file in Draft.EmbeddedFiles)
            if (ids.Contains(file.Id)) loadedPrefetches[file.Id] = file.Data;
    }

    public bool IsDirty => IsLoaded && CanUndo;
    public bool CanUndo => !IsReadOnly && undoStack.Count > 0;
    public bool CanRedo => !IsReadOnly && redoStack.Count > 0;
    public IEnumerable<string> UndoDescriptions => undoStack.Select(s => s.Description);
    public IEnumerable<string> RedoDescriptions => redoStack.Select(s => s.Description);

    /// <summary>Whether applying will create or change package exports beside the bank.</summary>
    public bool HasPendingPackageChanges => undoStack.Any(s => s.PackageChange is { LabelsOnly: false });

    // Replay the same edits in order for the preview and for Apply, including successive bank re-IDs.
    public IEnumerable<PendingPackageChange> PendingChanges => undoStack.Reverse()
        .Select(step => step.PackageChange).Where(change => change != null);
    public IEnumerable<PendingWwiseStream> PendingStreams => PendingChanges.SelectMany(change => change.Streams);

    /// <summary>Whether something other than this editor changed the bank export since it was loaded or applied.</summary>
    public bool ExportChangedOutsideEditor =>
        BankExport != null && knownExportData != null && !BankExport.DataReadOnly.SequenceEqual(knownExportData);

    /// <summary>Keeps the current edits over a change made outside the editor; applying will overwrite that change.</summary>
    public void AcceptExternalChange()
    {
        if (BankExport != null) knownExportData = BankExport.Data;
    }

    public event EventHandler<WwiseBankStateChangedEventArgs> StateChanged;

    public void Unload()
    {
        BankExport = null;
        UnrealBank = null;
        Draft = null;
        Labels = Labels.Clear();
        IsReadOnly = false;
        ReadOnlyReason = null;
        currentStructureBytes = null;
        knownExportData = null;
        loadedPrefetches.Clear();
        ClearHistory();
        StateChanged?.Invoke(this, new WwiseBankStateChangedEventArgs(WwiseBankStateChangeKind.Unloaded));
    }

    /// <summary>
    /// Deserializes and clones a WwiseBank export off the UI thread so the caller can install it via <see cref="ApplyPrepared"/>.
    /// </summary>
    public static PreparedBankLoad PrepareBank(ExportEntry export)
    {
        if (export == null)
            return new PreparedBankLoad(null, null, null, false, null);

        byte[] exportData = export.Data;
        var unrealBank = export.GetBinaryData<WwiseBank>();
        byte[] raw = unrealBank?.BnkFile;
        if (raw == null || raw.Length < 12)
            return new PreparedBankLoad(export, unrealBank, null, true, "This WwiseBank export has no binary SoundBank payload.", exportData);

        // Skip dead OT ME2 v38 banks in LE2 without attempting full deserialization
        if (export.Game == MEGame.LE2 && raw[0] == (byte)'B' && raw[1] == (byte)'K' && raw[2] == (byte)'H' && raw[3] == (byte)'D')
        {
            uint headerVersion = BitConverter.ToUInt32(raw, 8);
            if (headerVersion == 38)
                return new PreparedBankLoad(export, unrealBank, null, true, "Legacy LE2 soundbank (Wwise v38) — unused OT ME2 asset, skipped.", exportData);
        }

        if (unrealBank.Bank == null)
            return new PreparedBankLoad(export, unrealBank, null, true, "This WwiseBank export has no binary SoundBank payload.", exportData);

        bool isReadOnly;
        string reason;
        if (unrealBank.IsLegacyLE2(export.Game))
        {
            isReadOnly = true;
            reason = "Legacy LE2 soundbank (Wwise v38) is read-only.";
        }
        else if (!WwisePackageSync.IsSupportedGame(export.Game))
        {
            isReadOnly = true;
            reason = $"Editing is enabled for LE2/LE3/LMP (v134) banks. Opened {export.Game} bank (v{unrealBank.Version}) in read-only mode.";
        }
        else
        {
            isReadOnly = false;
            reason = null;
        }

        // GetBinaryData<WwiseBank>() already deserialized a fresh isolated WwiserBank from export.DataReadOnly,
        // so Draft can use it directly without a redundant serialize + deserialize DeepCloneBank pass.
        return new PreparedBankLoad(export, unrealBank, unrealBank.Bank, isReadOnly, reason, exportData)
        {
            Labels = WwiseNodeLabels.Read(export)
        };
    }

    public void ApplyPrepared(PreparedBankLoad prepared, bool raiseStateChanged = true)
    {
        BankExport = prepared?.Export;
        UnrealBank = prepared?.UnrealBank;
        Draft = prepared?.Draft;
        Labels = prepared?.Labels ?? Labels.Clear();
        IsReadOnly = prepared?.IsReadOnly ?? false;
        ReadOnlyReason = prepared?.ReadOnlyReason;
        currentStructureBytes = null;
        knownExportData = prepared?.ExportData;
        RememberPrefetches();
        ClearHistory();
        if (raiseStateChanged)
            StateChanged?.Invoke(this, new WwiseBankStateChangedEventArgs(WwiseBankStateChangeKind.Loaded));
    }

    public void Load(ExportEntry export)
    {
        ApplyPrepared(PrepareBank(export), raiseStateChanged: true);
    }

    /// <summary>
    /// Runs a mutating action against the Draft bank inside a single Undo/Redo transaction.
    /// If the action returns false, Draft is restored and no undo step is recorded. An action that leaves the bank
    /// unchanged records no step either, unless it brings a <paramref name="packageChange"/> to run on Apply.
    /// </summary>
    public bool PerformEdit(string description, Func<WwiserBank, bool> editAction, PendingPackageChange packageChange = null)
    {
        if (!IsLoaded || IsReadOnly) return false;

        // Reuse the cached structure bytes from the previous edit so consecutive edits only serialize once
        // (and never deserialize eagerly just to push an undo entry).
        byte[] beforeStructure = currentStructureBytes ?? SerializeStructure(Draft);
        var beforeMedia = CopyMediaList(Draft.EmbeddedFiles);
        // Follow the actual objects through ID edits, including a whole-bank re-ID. Deleted objects lose their labels.
        var labeled = Labels.Count == 0 ? null : Draft.HIRC?.Items
            .Where(item => Labels.ContainsKey(WwiseBankOperations.GetHircKey(item)))
            .Select(item => (Item: item, Key: WwiseBankOperations.GetHircKey(item))).ToList();
        var nextLabels = Labels;
        byte[] afterStructure;
        try
        {
            if (!editAction(Draft))
            {
                Draft = Restore(beforeStructure, beforeMedia);
                currentStructureBytes = beforeStructure;
                return false;
            }
            afterStructure = SerializeStructure(Draft);
            if (labeled != null)
            {
                var remaining = (Draft.HIRC?.Items ?? []).ToHashSet(ReferenceEqualityComparer.Instance);
                foreach (var (item, key) in labeled)
                    if (!remaining.Contains(item) || WwiseBankOperations.GetHircKey(item) != key)
                        nextLabels = nextLabels.Remove(key);
                foreach (var (item, key) in labeled)
                    if (remaining.Contains(item) && WwiseBankOperations.GetHircKey(item) != key)
                        nextLabels = nextLabels.SetItem(WwiseBankOperations.GetHircKey(item), Labels[key]);
            }
            if (packageChange != null)
                foreach (var (key, label) in packageChange.NewNodeLabels)
                    nextLabels = string.IsNullOrWhiteSpace(label) ? nextLabels.Remove(key) : nextLabels.SetItem(key, label);
        }
        catch
        {
            Draft = Restore(beforeStructure, beforeMedia);
            currentStructureBytes = beforeStructure;
            throw;
        }

        bool changed = !afterStructure.AsSpan().SequenceEqual(beforeStructure) || !SameMedia(beforeMedia, Draft.EmbeddedFiles);
        if (!changed && packageChange == null)
        {
            // Restore Draft so mutations to fields excluded by SerializeWhen cannot leave unrecorded in-memory drift.
            Draft = Restore(beforeStructure, beforeMedia);
            currentStructureBytes = beforeStructure;
            return false;
        }

        currentStructureBytes = afterStructure;
        undoStack.Push(new EditStep(
            description,
            beforeStructure,
            beforeMedia,
            afterStructure,
            CopyMediaList(Draft.EmbeddedFiles),
            packageChange, Labels, nextLabels));
        Labels = nextLabels;
        redoStack.Clear();
        StateChanged?.Invoke(this, new WwiseBankStateChangedEventArgs(WwiseBankStateChangeKind.Edited));
        return true;
    }

    public bool PerformEdit(string description, Action<WwiserBank> editAction, PendingPackageChange packageChange = null)
    {
        return PerformEdit(description, b =>
        {
            editAction(b);
            return true;
        }, packageChange);
    }

    public bool Undo(int count = 1)
    {
        if (!CanUndo || count <= 0) return false;
        EditStep last = null;
        for (int i = 0; i < count && undoStack.Count > 0; i++)
        {
            last = undoStack.Pop();
            redoStack.Push(last);
        }
        if (last == null) return false;

        Draft = Restore(last.BeforeStructure, last.BeforeMedia);
        currentStructureBytes = last.BeforeStructure;
        Labels = last.BeforeLabels;
        StateChanged?.Invoke(this, new WwiseBankStateChangedEventArgs(WwiseBankStateChangeKind.UndoRedo));
        return true;
    }

    public bool Redo(int count = 1)
    {
        if (!CanRedo || count <= 0) return false;
        EditStep last = null;
        for (int i = 0; i < count && redoStack.Count > 0; i++)
        {
            last = redoStack.Pop();
            undoStack.Push(last);
        }
        if (last == null) return false;

        Draft = Restore(last.AfterStructure, last.AfterMedia);
        currentStructureBytes = last.AfterStructure;
        Labels = last.AfterLabels;
        StateChanged?.Invoke(this, new WwiseBankStateChangedEventArgs(WwiseBankStateChangeKind.UndoRedo));
        return true;
    }

    public void Revert()
    {
        if (BankExport == null) return;
        Load(BankExport);
    }

    public bool ReplacePrefetch(uint id, byte[] wem, int targetBytes, string afcName)
        => ReplaceStream(id, wem, afcName, targetBytes);

    public bool ReplaceStream(uint id, byte[] wem, string afcName, int? targetBytes = null)
    {
        var live = WwiseExportIndex.Build(BankExport.FileRef);
        var exports = live.WithChanges(BankExport, PendingChanges);
        // Apply finds the export by the ID it has now, so a pending re-ID has to be written first.
        if (!exports.Streams.TryGetValue(id, out var stream) || stream.Export == null ||
            exports.StreamRows.Count(s => s.Id == id) != 1 || live.Streams.GetValueOrDefault(id)?.Export != stream.Export)
            throw new InvalidOperationException("Replacement requires a unique local WwiseStream. Apply any pending re-ID first.");
        if (!targetBytes.HasValue && WwiseBankOperations.IsPrefetch(Draft, id))
            throw new InvalidOperationException("Replace the full stream and its prefetch together.");
        WwisePackageSync.GuardStandaloneStreamEdit(stream.Export, targetBytes.HasValue ? BankExport : null);
        var replacement = new PendingWwiseStream(id, stream.Name, wem, afcName) { Prefetch = targetBytes.HasValue, Replacement = stream.Export };
        return PerformEdit($"Replace stream 0x{id:X8}", b =>
        {
            if (targetBytes is int bytes) WwiseBankOperations.SetPrefetch(b, id, wem, bytes);
            else WwiseBankOperations.SyncMusicTrackClipDurations(b, id, wem, StreamType.StreamTypeInner.Streaming);
        }, new PendingPackageChange("Replace audio") { Streams = [replacement] });
    }

    /// <summary>
    /// Validates the Draft, runs the package changes its edits depend on, and writes it back to the ExportEntry binary.
    /// Does NOT save the .pcc file to disk (Ctrl+S saves the package).
    /// </summary>
    public List<WwiseValidationIssue> ApplyToPackage()
    {
        if (!IsLoaded || IsReadOnly) return [];

        var changes = PendingChanges.ToList();
        if (undoStack.Count > 0 && undoStack.All(step => step.PackageChange?.LabelsOnly == true))
        {
            // Preserve the original binary byte-for-byte for metadata-only edits.
            using var scope = PackageEditScope.Begin(BankExport.FileRef);
            var properties = BankExport.GetProperties();
            WwiseNodeLabels.Set(properties, Labels);
            BankExport.WriteProperties(properties);
            scope.Complete();
            knownExportData = BankExport.Data;
            ClearHistory();
            StateChanged?.Invoke(this, new WwiseBankStateChangedEventArgs(WwiseBankStateChangeKind.Applied));
            return [];
        }
        var live = WwiseExportIndex.Build(BankExport.FileRef);
        var projected = live.WithChanges(BankExport, changes);
        var issues = WwiseBankOperations.Validate(Draft, projected.StreamIds, checkPrefetchStream: projected.CheckPrefetch);
        var pendingStreams = changes.SelectMany(c => c.Streams).GroupBy(s => s.Id).Select(g => g.Last()).ToList();
        var reIds = changes.Where(c => c.ReId != null).Select(c => c.ReId.Result).ToList();
        var affected = new HashSet<uint>();
        foreach (var pending in pendingStreams)
        {
            uint id = WwiseBankReIdResult.MapStreamSourceId(pending.Id, reIds);
            // The source may have been deleted or given other audio since. The stream is still written, like any other import.
            if (live.Streams.GetValueOrDefault(pending.Id)?.Export != pending.Replacement ||
                (pending.Replacement != null && live.StreamRows.Count(s => s.Id == pending.Id) != 1) ||
                projected.Streams.GetValueOrDefault(id)?.PendingStream != pending)
                issues.Add(new(WwiseValidationSeverity.Error, $"WwiseStream 0x{id:X8} changed in the package. Undo the conflicting import or replacement.", id));
            if (pending.Prefetch) affected.Add(id);
        }
        var prefetchIds = WwiseBankOperations.PrefetchIds(Draft);
        foreach (var (originalId, bytes) in loadedPrefetches)
        {
            uint id = WwiseBankReIdResult.MapStreamSourceId(originalId, reIds);
            if (affected.Contains(id) || !prefetchIds.Contains(id)) continue;
            var current = Draft.EmbeddedFiles.FirstOrDefault(f => f.Id == id);
            if ((current != null && !current.Data.AsSpan().SequenceEqual(bytes)) ||
                (id != originalId && !projected.StreamIds.Contains(id)))
                issues.Add(new(WwiseValidationSeverity.Error, $"Cannot change prefetch 0x{id:X8} without its paired stream.", id));
        }
        if (issues.Any(i => i.Severity == WwiseValidationSeverity.Error))
            return issues;

        // Reject predictable conflicts before touching an AFC. Recheck pairings during replay in case a
        // preceding rename or link changed the target.
        foreach (var ev in changes.SelectMany(c => c.Events))
        {
            var existing = WwisePackageSync.ResolveEventExport(BankExport.FileRef, BankExport, ev.Name, ev.Id);
            if (ev.Localised && existing != null)
                throw new InvalidOperationException($"Dialogue Event {ev.Name} already exists.");
        }
        foreach (var link in changes.SelectMany(c => c.EventLinks))
            if (link.Source.PendingEvent == null) ResolveLinkSource(link);
        affected.UnionWith(pendingStreams.Select(s => WwiseBankReIdResult.MapStreamSourceId(s.Id, reIds)));

        // Draft initially aliases UnrealBank.Bank, so use the first undo snapshot as the unedited baseline.
        var first = undoStack.LastOrDefault();
        var before = first == null ? null : Restore(first.BeforeStructure, first.BeforeMedia);
        currentStructureBytes ??= SerializeStructure(Draft);
        var output = new WwiseBank
        {
            Unk1 = UnrealBank.Unk1,
            Unk2 = UnrealBank.Unk2,
            Bank = Restore(currentStructureBytes, Draft.EmbeddedFiles)
        };
        using var batch = new WwiseBankWriteBatch(BankExport);
        try
        {
            if (changes.Count > 0) ApplyPackageChanges(changes, pendingStreams, reIds, batch);
            if (changes.Any(c => c.SyncAllEvents))
                WwisePackageSync.SyncExistingEventExportsForBank(BankExport.FileRef, BankExport, Draft);
            else if (before != null)
                WwisePackageSync.SyncChangedEventAudio(BankExport, before, Draft, affected);

            if (pendingStreams.Any(s => s.Dialogue))
            {
                var added = changes.SelectMany(c => c.Events).Where(e => e.Localised).Select(e => e.WrittenExport).ToHashSet();
                WwisePackageSync.SyncDialogueStreams(BankExport, Draft, added);
            }
            if (first != null && first.BeforeLabels != Labels)
            {
                var properties = BankExport.GetProperties();
                WwiseNodeLabels.Set(properties, Labels);
                BankExport.WritePropertiesAndBinary(properties, output);
            }
            else BankExport.WriteBinary(output);
            if (BankExport.GetProperty<LegendaryExplorerCore.Unreal.IntProperty>("Id") != null)
                BankExport.WriteProperty(new LegendaryExplorerCore.Unreal.IntProperty(unchecked((int)Draft.BKHD.SoundBankId), "Id"));

            batch.Commit();
        }
        catch
        {
            foreach (var ev in changes.SelectMany(c => c.Events)) ev.WrittenExport = null;
            throw;
        }

        UnrealBank = output;
        knownExportData = BankExport.Data;
        RememberPrefetches();
        ClearHistory();
        StateChanged?.Invoke(this, new WwiseBankStateChangedEventArgs(WwiseBankStateChangeKind.Applied));
        return issues;
    }

    private ExportEntry ResolveLinkSource(PendingEventLink link)
    {
        // Several exports can trigger the same event. Only update the one the user selected.
        var export = link.Source.EventExport;
        var package = BankExport.FileRef;
        if (export == null || export.FileRef != package || package.GetEntry(export.UIndex) != export ||
            export.IsTrash() || export.ClassName != "WwiseEvent" || export.IsDefaultObject)
            throw new InvalidOperationException($"WwiseEvent '{link.Source.Name}' is no longer available in this package.");
        if (!WwisePackageSync.CanPairEvent(export, BankExport))
            throw new InvalidOperationException($"WwiseEvent '{link.Source.Name}' now belongs to another bank.");
        return export;
    }

    private void ApplyPackageChanges(List<PendingPackageChange> changes, List<PendingWwiseStream> pendingStreams,
        List<WwiseBankReIdResult> reIds, WwiseBankWriteBatch batch)
    {
        // An event can precede its audio in the undo history. Resolve links against the final draft
        // and the live package, including streams created during this Apply.
        var package = BankExport.FileRef;
        var streams = WwiseExportIndex.StreamExports(package);
        // Import & Assign retains the source's language bit even outside Add Dialogue.
        // Resolve it once against the final source IDs, including edits made after the import.
        var localised = new Dictionary<uint, bool>();
        if (pendingStreams.Any(s => s.Replacement == null))
        {
            foreach (var item in Draft.HIRC?.Items ?? [])
            foreach (var source in WwiseBankOperations.GetMediaSources(item.Item))
            {
                if (WwiseBankOperations.IsSourcePlugin(source) || source.StreamType.Value == StreamType.StreamTypeInner.DataBnk)
                    continue;
                var media = source.MediaInformation;
                localised[media.SourceId] = localised.GetValueOrDefault(media.SourceId) ||
                    media.Flags.HasFlag(MediaInformation.MediaInformationFlags.IsLanguageSpecific);
            }
        }
        foreach (var stream in pendingStreams)
        {
            uint id = WwiseBankReIdResult.MapStreamSourceId(stream.Id, reIds);
            if (stream.Replacement != null)
                batch.ReplaceStream(stream.Replacement, Draft, id, stream.Wem, stream.AfcName);
            else
                streams.Add(stream.Id, stream.CreateExport(BankExport, batch, localised.GetValueOrDefault(id, stream.Dialogue)));
        }

        // The draft already has every re-ID, while the package gets them one at a time.
        var streamsByDraftId = new Dictionary<uint, ExportEntry>();
        foreach (var (id, export) in streams)
            streamsByDraftId.TryAdd(WwiseBankReIdResult.MapStreamSourceId(id, reIds), export);

        foreach (var change in changes)
        {
            change.Apply?.Invoke(BankExport);
            foreach (var ev in change.Events)
                ev.Write(BankExport, Draft, WwiseBankReIdResult.MapHircId(ev.Id, reIds), streamsByDraftId);
            foreach (var link in change.EventLinks)
            {
                var export = ResolveLinkSource(link);
                uint id = WwiseBankReIdResult.MapHircId(link.TargetId, reIds);
                var ids = id == 0 ? [] : WwisePackageSync.CollectReachableStreamIds(Draft, id);
                float? duration = id == 0 ? null : WwisePackageSync.EstimateEventDurationSeconds(Draft, id, streamsByDraftId);
                WwisePackageSync.WriteWwiseEventExport(export, id == 0 ? null : BankExport, link.TargetId,
                    ids.Where(streamsByDraftId.ContainsKey).Select(s => streamsByDraftId[s]), duration ?? 0);
            }
            if (change.ReId is { } rename)
            {
                reIds.RemoveAt(0);
                WwisePackageSync.ApplyBankReIdToPackage(package, BankExport, Draft, rename.Result,
                    rename.BankName, rename.EventNames, rename.StreamNames, reIds);
            }
        }

        // LE2 streams name their bank, which a re-ID above may have renamed since they were created.
        if (package.Game == MEGame.LE2)
        {
            foreach (var stream in pendingStreams.Where(s => s.Replacement == null))
                streams[stream.Id].WriteProperty(new LegendaryExplorerCore.Unreal.NameProperty(BankExport.ObjectName.Instanced, "BankName"));
        }
    }

    /// <summary>Serializes the bank without its embedded media, which snapshots share by reference.</summary>
    private static byte[] SerializeStructure(WwiserBank bank)
    {
        var media = bank.EmbeddedFiles;
        try
        {
            bank.EmbeddedFiles = [];
            using var ms = new MemoryStream();
            WwiseBankParser.Serialize(bank, ms);
            return ms.ToArray();
        }
        finally
        {
            bank.EmbeddedFiles = media;
        }
    }

    private static WwiserBank Restore(byte[] structure, List<EmbeddedFile> media)
    {
        using var ms = new MemoryStream(structure, false);
        var bank = WwiseBankParser.Deserialize(ms);
        bank.EmbeddedFiles = CopyMediaList(media);
        return bank;
    }

    private static List<EmbeddedFile> CopyMediaList(List<EmbeddedFile> media) =>
        media.Select(f => new EmbeddedFile { Id = f.Id, Data = f.Data }).ToList();

    private static bool SameMedia(List<EmbeddedFile> a, List<EmbeddedFile> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Id == p.Second.Id && ReferenceEquals(p.First.Data, p.Second.Data));
}
