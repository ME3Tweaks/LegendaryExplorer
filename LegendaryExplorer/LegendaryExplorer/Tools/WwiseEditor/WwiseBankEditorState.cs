using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using EmbeddedFile = ME3Tweaks.Wwiser.EmbeddedFile;
using WwiseBankParser = ME3Tweaks.Wwiser.WwiseBankParser;
using WwiserBank = ME3Tweaks.Wwiser.WwiseBank;

namespace LegendaryExplorer.Tools.WwiseEditor;

/// <summary>
/// A package change an edit depends on, such as the WwiseStream export holding audio the edit imported.
/// It runs when the edit is applied, so undoing or discarding the edit before then leaves the package untouched.
/// </summary>
public sealed class PendingPackageChange(string description, Action<ExportEntry> apply)
{
    public string Description { get; } = description;
    internal Action<ExportEntry> Apply { get; } = apply;
    public bool IsApplied { get; internal set; }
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
        PendingPackageChange PackageChange);

    public sealed record PreparedBankLoad(
        ExportEntry Export,
        WwiseBank UnrealBank,
        WwiserBank Draft,
        bool IsReadOnly,
        string ReadOnlyReason,
        byte[] ExportData = null);

    private readonly Stack<EditStep> undoStack = new();
    private readonly Stack<EditStep> redoStack = new();

    public ExportEntry BankExport { get; private set; }
    public WwiseBank UnrealBank { get; private set; }
    public WwiserBank Draft { get; private set; }
    public bool IsLoaded => BankExport != null && Draft != null;
    public bool IsReadOnly { get; private set; }
    public string ReadOnlyReason { get; private set; }

    /// <summary>
    /// Undo depth matching the package's bank, or -1 once the edits leading to that state were discarded.
    /// </summary>
    private int savedUndoDepth;

    /// <summary>Cached serialized structure bytes of the current Draft so consecutive edits only serialize once.</summary>
    private byte[] currentStructureBytes;

    /// <summary>The export's data as loaded or last applied, to spot changes made outside the editor.</summary>
    private byte[] knownExportData;

    public bool IsDirty => IsLoaded && !IsReadOnly && undoStack.Count != savedUndoDepth;
    public bool CanUndo => !IsReadOnly && undoStack.Count > 0;
    public bool CanRedo => !IsReadOnly && redoStack.Count > 0;
    public IEnumerable<string> UndoDescriptions => undoStack.Select(s => s.Description);
    public IEnumerable<string> RedoDescriptions => redoStack.Select(s => s.Description);

    /// <summary>Whether applying will create or change package exports beside the bank.</summary>
    public bool HasPendingPackageChanges => undoStack.Any(s => s.PackageChange is { IsApplied: false });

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
        IsReadOnly = false;
        ReadOnlyReason = null;
        currentStructureBytes = null;
        knownExportData = null;
        undoStack.Clear();
        redoStack.Clear();
        savedUndoDepth = 0;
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
        return new PreparedBankLoad(export, unrealBank, unrealBank.Bank, isReadOnly, reason, exportData);
    }

    public void ApplyPrepared(PreparedBankLoad prepared, bool raiseStateChanged = true)
    {
        BankExport = prepared?.Export;
        UnrealBank = prepared?.UnrealBank;
        Draft = prepared?.Draft;
        IsReadOnly = prepared?.IsReadOnly ?? false;
        ReadOnlyReason = prepared?.ReadOnlyReason;
        currentStructureBytes = null;
        knownExportData = prepared?.ExportData;
        undoStack.Clear();
        redoStack.Clear();
        savedUndoDepth = 0;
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

        // Starting a new branch below the applied state discards the edits that led to it.
        if (savedUndoDepth > undoStack.Count) savedUndoDepth = -1;
        currentStructureBytes = afterStructure;
        undoStack.Push(new EditStep(
            description,
            beforeStructure,
            beforeMedia,
            afterStructure,
            CopyMediaList(Draft.EmbeddedFiles),
            packageChange));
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
        StateChanged?.Invoke(this, new WwiseBankStateChangedEventArgs(WwiseBankStateChangeKind.UndoRedo));
        return true;
    }

    public void Revert()
    {
        if (BankExport == null) return;
        Load(BankExport);
    }

    /// <summary>
    /// Validates the Draft, runs the package changes its edits depend on, and writes it back to the ExportEntry binary.
    /// Does NOT save the .pcc file to disk (Ctrl+S saves the package).
    /// </summary>
    public List<WwiseValidationIssue> ApplyToPackage()
    {
        if (!IsLoaded || IsReadOnly) return [];

        var issues = WwiseBankOperations.Validate(Draft);
        if (issues.Any(i => i.Severity == WwiseValidationSeverity.Error))
            return issues;

        foreach (var step in undoStack.Reverse())
        {
            if (step.PackageChange is { IsApplied: false } change)
            {
                change.Apply(BankExport);
                change.IsApplied = true;
            }
        }

        byte[] structureBytes = currentStructureBytes ?? SerializeStructure(Draft);
        currentStructureBytes = structureBytes;
        UnrealBank.Bank = Restore(structureBytes, Draft.EmbeddedFiles);
        BankExport.WriteBinary(UnrealBank);

        // Keep bank Id property in sync if present
        if (BankExport.GetProperty<LegendaryExplorerCore.Unreal.IntProperty>("Id") != null)
        {
            BankExport.WriteProperty(new LegendaryExplorerCore.Unreal.IntProperty(unchecked((int)Draft.BKHD.SoundBankId), "Id"));
        }

        knownExportData = BankExport.Data;
        savedUndoDepth = undoStack.Count;
        StateChanged?.Invoke(this, new WwiseBankStateChangedEventArgs(WwiseBankStateChangeKind.Applied));
        return issues;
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
