using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace LegendaryExplorerCore.Sound.ISACT;

public static partial class ISACTBankBuilder
{
    /// <summary>Returns the names that can be passed to AppendFinalBanksFromWavFolder.</summary>
    public static IReadOnlyList<string> GetLoopingMusicQueues(ISACTBank icb) =>
        GetObjects(icb, "sdqu").Where(IsLoopingQueue).Select(q => q.TitleInfo.Value).ToArray();

    private static bool IsLoopingQueue(ISACTListBankChunk queue)
    {
        var (_, start, end) = QueueRange(queue);
        return start >= 0 && end >= start;
    }

    private static (int Count, int Start, int End) QueueRange(ISACTListBankChunk queue)
    {
        if (queue.GetChunk("qinf")?.RawData is not { Length: 16 } info ||
            queue.GetChunk("qcnt")?.RawData is not { } content)
            throw new InvalidDataException("Missing or malformed Sound Queue metadata.");
        int count = BinaryPrimitives.ReadInt32LittleEndian(info);
        int start = BinaryPrimitives.ReadInt32LittleEndian(info.AsSpan(4));
        int end = BinaryPrimitives.ReadInt32LittleEndian(info.AsSpan(8));
        if (count <= 0 || count * 8L != content.Length ||
            !((start == -1 && end == -1) || (start >= 0 && end >= start && end < count)))
            throw new InvalidDataException($"Invalid Sound Queue range for '{queue.TitleInfo.Value}'.");
        return (count, start, end);
    }

    internal static IEnumerable<(string Type, int Index)> QueueEntries(ISACTListBankChunk queue)
    {
        var (count, _, _) = QueueRange(queue);
        byte[] data = queue.GetChunk("qcnt").RawData;
        for (int i = 0; i < count; i++)
        {
            string type = Encoding.ASCII.GetString(data, i * 8, 4);
            int index = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(i * 8 + 4));
            yield return (type, type == "samp" ? index & 0xffff : index);
        }
    }

    // Plan the update before rebasing any resources, so an invalid queue leaves both banks untouched.
    private static Action PlanQueueAppend(ISACTBankPair existing, ISACTBankPair additions, string queueName,
        int eventBase, int sampleBase)
    {
        var queues = GetObjects(existing.ICBBank, "sdqu");
        if (queues.Count == 0 && string.IsNullOrEmpty(queueName)) return null;
        if (!string.Equals(GetBankTitle(existing.ICBBank), GetBankTitle(additions.ICBBank), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Queued additions must target the same content bank.");

        var looping = queues.Where(IsLoopingQueue).ToArray();
        if (looping.Length == 0 && string.IsNullOrEmpty(queueName)) return null;
        var matches = looping.Where(q => string.IsNullOrEmpty(queueName) ||
            string.Equals(q.TitleInfo.Value, queueName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1)
            throw new InvalidDataException("Select one looping Sound Queue by name. Available queues: " +
                string.Join(", ", looping.Select(q => q.TitleInfo.Value)));

        var queue = matches[0];
        // Shipped music_bank has a dangling reference in an unrelated, non-looping queue.
        // Resolve the selected loop before editing and leave all unrelated content intact.
        ISACTAudio.GetEventSamples(existing, queue.TitleInfo.Value);
        var (count, _, end) = QueueRange(queue);
        byte[] content = queue.GetChunk("qcnt").RawData;
        byte[] info = queue.GetChunk("qinf").RawData.ToArray();
        // Keep any intro and outro in place. Match the last loop item's reference type.
        int insertAt = (end + 1) * 8;
        string type = Encoding.ASCII.GetString(content, insertAt - 8, 4);
        if (type is not ("snde" or "samp"))
            throw new InvalidDataException($"Cannot extend a loop referencing '{type}'.");
        var objects = GetObjects(type == "samp" ? additions.ISBBank : additions.ICBBank, type);
        int prefix = type == "samp" ? BinaryPrimitives.ReadInt32LittleEndian(content.AsSpan(insertAt - 4)) & ~0xffff : 0;
        var updated = new byte[checked(content.Length + objects.Count * 8)];
        content.AsSpan(0, insertAt).CopyTo(updated);
        int pos = insertAt;
        foreach (var item in objects)
        {
            content.AsSpan(insertAt - 8, 4).CopyTo(updated.AsSpan(pos));
            int id = GetRequiredIndex(item).Value + (type == "samp" ? sampleBase : eventBase);
            BinaryPrimitives.WriteInt32LittleEndian(updated.AsSpan(pos + 4), prefix | id);
            pos += 8;
        }
        content.AsSpan(insertAt).CopyTo(updated.AsSpan(pos));
        BinaryPrimitives.WriteInt32LittleEndian(info, count + objects.Count);
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(8), end + objects.Count);
        return () =>
        {
            queue.GetChunk("qinf").RawData = info;
            queue.GetChunk("qcnt").RawData = updated;
        };
    }
}
