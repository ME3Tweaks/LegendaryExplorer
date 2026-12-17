using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LegendaryExplorerCore.Packages;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>Publish the package edits and AFC appends from one Apply together.</summary>
public sealed class WwiseBankWriteBatch : IDisposable
{
    private readonly ExportEntry bank;
    private readonly PackageEditScope scope;
    private readonly Dictionary<string, (long? Original, long End)> appends = new(StringComparer.OrdinalIgnoreCase);
    private bool committed;

    public WwiseBankWriteBatch(ExportEntry bank)
    {
        this.bank = bank;
        scope = PackageEditScope.Begin(bank.FileRef);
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
    public void ReplaceStream(ExportEntry stream, ME3Tweaks.Wwiser.WwiseBank draft, uint draftId,
        byte[] wem, string afcName)
    {
        if (stream.FileRef != bank.FileRef || bank.FileRef.GetEntry(stream.UIndex) != stream || stream.ClassName != "WwiseStream")
            throw new InvalidOperationException("Missing paired WwiseStream.");
        // Embedded media can share the stream's ID without being its prefetch.
        if (WwiseBankOperations.IsPrefetch(draft, draftId))
        {
            byte[] prefix = draft.EmbeddedFiles.SingleOrDefault(f => f.Id == draftId)?.Data;
            if (prefix == null)
                throw new InvalidDataException("The draft has no prefetch for this stream.");
            if (WwiseMedia.PrefetchRecordingSize(prefix) != wem.Length || !wem.AsSpan().StartsWith(prefix))
                throw new InvalidDataException("Replacement does not match the draft prefetch.");
        }
        WwisePackageSync.GuardStandaloneStreamEdit(stream, bank);
        WwisePackageSync.WriteStreamAudio(stream, wem, afcName, this);
    }

    public void Commit()
    {
        scope.Complete();
        committed = true;
    }

    public void Dispose()
    {
        if (committed) return;
        try
        {
            scope.Dispose();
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
