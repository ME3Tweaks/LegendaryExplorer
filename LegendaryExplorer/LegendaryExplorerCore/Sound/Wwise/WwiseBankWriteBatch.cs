using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>Rollback for a bank Apply that must publish both parts of each prefetched stream together.</summary>
public sealed class WwiseBankWriteBatch : IDisposable
{
    private readonly ExportEntry bank;
    private readonly int exportCount;
    private readonly int importCount;
    private readonly Dictionary<ExportEntry, (NameReference Name, byte[] Data)> originals;
    private readonly Dictionary<string, (long? Original, long End)> appends = new(StringComparer.OrdinalIgnoreCase);
    private bool committed;

    public WwiseBankWriteBatch(ExportEntry bank, IEnumerable<ExportEntry> affectedStreams)
    {
        this.bank = bank;
        var package = bank.FileRef;
        exportCount = package.ExportCount;
        importCount = package.ImportCount;
        originals = package.Exports.Where(e => e.ClassName == "WwiseEvent")
            .Append(bank).Concat(affectedStreams).Distinct().ToDictionary(e => e, e => (e.ObjectName, e.Data));
    }

    internal void RecordAppend(string path, bool existed, int offset, int count)
    {
        long? start = appends.TryGetValue(path, out var earlier) ? earlier.Original : existed ? offset : null;
        appends[path] = (start, offset + count);
    }

    /// <summary>
    /// Replaces a stream and checks it against the draft's prefetch. The prefetch can be gone when the source that
    /// used it was deleted or reassigned after the replacement.
    /// </summary>
    public void ReplacePrefetchedStream(ExportEntry stream, ME3Tweaks.Wwiser.WwiseBank draft, uint draftId,
        byte[] wem, string afcName)
    {
        if (stream.FileRef != bank.FileRef || !originals.ContainsKey(stream))
            throw new InvalidOperationException("Missing paired WwiseStream.");
        byte[] prefix = draft.EmbeddedFiles.SingleOrDefault(f => f.Id == draftId)?.Data;
        if (prefix == null && WwiseBankOperations.IsPrefetch(draft, draftId))
            throw new InvalidDataException("The draft has no prefetch for this stream.");
        if (prefix != null && (WwiseMedia.PrefetchRecordingSize(prefix) != wem.Length || !wem.AsSpan().StartsWith(prefix)))
            throw new InvalidDataException("Replacement does not match the draft prefetch.");
        WwisePackageSync.GuardStandaloneStreamEdit(stream, bank);
        WwisePackageSync.WriteStreamAudio(stream, wem, afcName, this);
    }

    public void Commit() => committed = true;

    public void Dispose()
    {
        if (committed) return;
        try
        {
            foreach (var (entry, original) in originals)
            {
                if (entry.ObjectName != original.Name) entry.ObjectName = original.Name;
                if (!entry.DataReadOnly.SequenceEqual(original.Data)) entry.Data = original.Data;
            }
            var package = bank.FileRef;
            var added = package.Exports.Skip(exportCount).Cast<IEntry>().Concat(package.Imports.Skip(importCount)).ToList();
            if (added.Count != 0) EntryPruner.TrashEntries(package, added);
        }
        finally
        {
            foreach (var (path, range) in appends)
            {
                // Never truncate another writer's subsequent append.
                if (!File.Exists(path) || new FileInfo(path).Length != range.End) continue;
                if (range.Original is long length)
                {
                    using var file = File.OpenWrite(path);
                    file.SetLength(length);
                }
                else File.Delete(path);
            }
        }
    }
}
