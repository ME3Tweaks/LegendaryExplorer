using System;
using System.Collections.Generic;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using WwiserBank = ME3Tweaks.Wwiser.WwiseBank;

namespace LegendaryExplorer.Tools.WwiseEditor;

/// <summary>
/// Manages an editable in-memory WwiseBank draft with full snapshot-based Undo/Redo,
/// dirty state tracking, validation, and atomic Apply/Revert back to the Unreal ExportEntry.
/// </summary>
public sealed class WwiseBankEditorState
{
    public sealed record EditStep(string Description, WwiserBank Before, WwiserBank After);

    public sealed record PreparedBankLoad(
        ExportEntry Export,
        WwiseBank UnrealBank,
        WwiserBank Draft,
        bool IsReadOnly,
        string ReadOnlyReason);

    private readonly Stack<EditStep> undoStack = new();
    private readonly Stack<EditStep> redoStack = new();

    public ExportEntry BankExport { get; private set; }
    public WwiseBank UnrealBank { get; private set; }
    public WwiserBank Draft { get; private set; }
    public bool IsLoaded => BankExport != null && Draft != null;
    public bool IsReadOnly { get; private set; }
    public string ReadOnlyReason { get; private set; }

    private int savedUndoDepth;
    private int revision;
    private int savedRevision;

    public bool IsDirty => IsLoaded && !IsReadOnly && revision != savedRevision;
    public bool CanUndo => !IsReadOnly && undoStack.Count > 0;
    public bool CanRedo => !IsReadOnly && redoStack.Count > 0;
    public IEnumerable<string> UndoDescriptions => undoStack.Select(s => s.Description);
    public IEnumerable<string> RedoDescriptions => redoStack.Select(s => s.Description);

    public event EventHandler StateChanged;

    public void Unload()
    {
        BankExport = null;
        UnrealBank = null;
        Draft = null;
        IsReadOnly = false;
        ReadOnlyReason = null;
        undoStack.Clear();
        redoStack.Clear();
        revision = 0;
        savedRevision = 0;
        savedUndoDepth = 0;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Deserializes and clones a WwiseBank export off the UI thread so the caller can install it via <see cref="ApplyPrepared"/>.
    /// </summary>
    public static PreparedBankLoad PrepareBank(ExportEntry export)
    {
        if (export == null)
            return new PreparedBankLoad(null, null, null, false, null);

        var unrealBank = export.GetBinaryData<WwiseBank>();
        byte[] raw = unrealBank?.BnkFile;
        if (raw == null || raw.Length < 12)
            return new PreparedBankLoad(export, unrealBank, null, true, "This WwiseBank export has no binary SoundBank payload.");

        // Skip dead OT ME2 v38 banks in LE2 without attempting full deserialization
        if (export.Game == MEGame.LE2 && raw[0] == (byte)'B' && raw[1] == (byte)'K' && raw[2] == (byte)'H' && raw[3] == (byte)'D')
        {
            uint headerVersion = BitConverter.ToUInt32(raw, 8);
            if (headerVersion == 38)
                return new PreparedBankLoad(export, unrealBank, null, true, "Legacy LE2 soundbank (Wwise v38) — unused OT ME2 asset, skipped.");
        }

        if (unrealBank.Bank == null)
            return new PreparedBankLoad(export, unrealBank, null, true, "This WwiseBank export has no binary SoundBank payload.");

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

        // Work on a deep clone so edits remain completely isolated until Applied.
        var draft = isReadOnly ? unrealBank.Bank : WwiseBankFactory.DeepCloneBank(unrealBank.Bank);
        return new PreparedBankLoad(export, unrealBank, draft, isReadOnly, reason);
    }

    public void ApplyPrepared(PreparedBankLoad prepared, bool raiseStateChanged = true)
    {
        BankExport = prepared?.Export;
        UnrealBank = prepared?.UnrealBank;
        Draft = prepared?.Draft;
        IsReadOnly = prepared?.IsReadOnly ?? false;
        ReadOnlyReason = prepared?.ReadOnlyReason;
        undoStack.Clear();
        redoStack.Clear();
        revision = 0;
        savedRevision = 0;
        savedUndoDepth = 0;
        if (raiseStateChanged)
            StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Load(ExportEntry export)
    {
        ApplyPrepared(PrepareBank(export), raiseStateChanged: true);
    }

    /// <summary>
    /// Runs a mutating action against the Draft bank inside a single Undo/Redo transaction.
    /// If the action returns false, no undo step is recorded and Draft is restored.
    /// </summary>
    public bool PerformEdit(string description, Func<WwiserBank, bool> editAction)
    {
        if (!IsLoaded || IsReadOnly) return false;

        var before = WwiseBankFactory.DeepCloneBank(Draft);
        bool changed;
        try
        {
            changed = editAction(Draft);
        }
        catch
        {
            Draft = before;
            throw;
        }

        if (!changed)
        {
            Draft = before;
            return false;
        }

        var after = WwiseBankFactory.DeepCloneBank(Draft);
        undoStack.Push(new EditStep(description, before, after));
        redoStack.Clear();
        revision++;
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void PerformEdit(string description, Action<WwiserBank> editAction)
    {
        PerformEdit(description, b =>
        {
            editAction(b);
            return true;
        });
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

        Draft = WwiseBankFactory.DeepCloneBank(last.Before);
        revision = undoStack.Count == savedUndoDepth ? savedRevision : revision + 1;
        StateChanged?.Invoke(this, EventArgs.Empty);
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

        Draft = WwiseBankFactory.DeepCloneBank(last.After);
        revision = undoStack.Count == savedUndoDepth ? savedRevision : revision + 1;
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void Revert()
    {
        if (BankExport == null) return;
        Load(BankExport);
    }

    /// <summary>
    /// Validates and writes the current Draft bank back to the ExportEntry binary in the package.
    /// Does NOT save the .pcc file to disk (Ctrl+S saves the package).
    /// </summary>
    public List<WwiseValidationIssue> ApplyToPackage()
    {
        if (!IsLoaded || IsReadOnly) return [];

        var issues = WwiseBankOperations.Validate(Draft);
        if (issues.Any(i => i.Severity == WwiseValidationSeverity.Error))
            return issues;

        UnrealBank.Bank = WwiseBankFactory.DeepCloneBank(Draft);
        BankExport.WriteBinary(UnrealBank);

        // Keep bank Id property in sync if present
        if (BankExport.GetProperty<LegendaryExplorerCore.Unreal.IntProperty>("Id") != null)
        {
            BankExport.WriteProperty(new LegendaryExplorerCore.Unreal.IntProperty(unchecked((int)Draft.BKHD.SoundBankId), "Id"));
        }

        savedRevision = revision;
        savedUndoDepth = undoStack.Count;
        StateChanged?.Invoke(this, EventArgs.Empty);
        return issues;
    }
}
