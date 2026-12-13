using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using LegendaryExplorerCore.Audio;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>One AFC recording. LE2 and LE3 share codebooks. Unknown means the caller must choose for Ogg export.</summary>
public sealed record WwiseAfcEntry(string Path, int Offset, int Size, MEGame CodebookGame, AudioInfo Info)
{
    public byte[] ReadRaw() => WwiseAudio.ReadAfc(Path, Offset, Size);
}

public static class WwiseAfc
{
    /// <summary>Scans complete recordings, skipping padding and invalid offsets without loading the entire AFC.</summary>
    public static IEnumerable<WwiseAfcEntry> Scan(string path, Action<int> progress = null)
    {
        using var file = File.OpenRead(path);
        var header = new byte[44];
        int lastPercent = -1;
        while (file.Position <= file.Length - header.Length)
        {
            int offset = checked((int)file.Position);
            int percent = (int)(100L * offset / file.Length);
            if (percent != lastPercent) progress?.Invoke(lastPercent = percent);
            if (file.ReadByte() != 'R') continue;
            file.ReadExactly(header, 1, header.Length - 1);
            header[0] = (byte)'R';
            file.Position = offset + 1L;
            if (!WwiseMedia.IsRiff(header) || !header.AsSpan(8).StartsWith("WAVEfmt "u8)) continue;
            bool big = header[3] == 'X';
            uint ReadUInt32(int index) => big ? BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(index))
                : BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(index));
            long size = 8L + ReadUInt32(4);
            if (size < header.Length || size > int.MaxValue || offset + size > file.Length) continue;
            file.Position = offset;
            var info = WwiseMedia.GetAudioInfo(file, requireComplete: true);
            if (info == null)
            {
                file.Position = offset + 1L;
                continue;
            }
            var game = IdentifyCodebooks(ReadUInt32(16), ReadUInt32(40), info);
            yield return new WwiseAfcEntry(path, offset, (int)size, game, info);
            file.Position = offset + size;
        }
    }

    private static MEGame IdentifyCodebooks(uint formatSize, uint layout, AudioInfo info)
    {
        if (info.CodecID != 0xFFFF) return MEGame.Unknown;
        if (formatSize == 0x28) return MEGame.ME2;
        if (formatSize != 0x42) return MEGame.Unknown;

        // ME3 stores a plain speaker mask, even when the field at 0x26 is zero.
        // LE stores AkChannelConfig: channel count, configuration type, then speaker mask.
        if ((layout & 0xFF) == info.Channels && (layout & 0xF00) == 0x100 &&
            BitOperations.PopCount(layout >> 12) == info.Channels)
            return MEGame.LE3;
        return BitOperations.PopCount(layout) == info.Channels ? MEGame.ME3 : MEGame.Unknown;
    }

    /// <summary>Copies the bank's external recordings to a new AFC, sharing identical ranges, and repoints local exports.</summary>
    public static (int Streams, int Events) RelocateBankStreams(ExportEntry bank, string destination)
    {
        if (bank.ClassName != "WwiseBank" || bank.IsDefaultObject)
            throw new ArgumentException("Expected a WwiseBank export.", nameof(bank));
        destination = Path.GetFullPath(destination);
        string name = Path.GetFileNameWithoutExtension(destination);
        if (!destination.EndsWith(".afc", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Expected a destination .afc file.", nameof(destination));

        var package = bank.FileRef;
        var streams = new HashSet<int>();
        int events = 0;
        foreach (var entry in package.Exports.Where(e => e.ClassName == "WwiseEvent" && !e.IsDefaultObject))
        {
            if (entry.Game.IsGame3())
            {
                if (!ReferencesBank(entry.GetProperty<StructProperty>("Relationships"))) continue;
                streams.UnionWith(entry.GetBinaryData<WwiseEvent>().Links[0].WwiseStreams);
            }
            else
            {
                var references = entry.GetProperty<ArrayProperty<StructProperty>>("References");
                if (references == null) continue;
                var matches = references.Select(r => r.GetProp<StructProperty>("Relationships")).Where(ReferencesBank).ToList();
                if (matches.Count == 0) continue;
                foreach (var relationship in matches)
                    if (relationship.GetProp<ArrayProperty<ObjectProperty>>("Streams") is { } links)
                        streams.UnionWith(links.Select(link => link.Value));
            }
            events++;
        }

        var updates = new List<(ExportEntry Export, WwiseStream Stream, int Offset, byte[] Before)>();
        var offsets = new Dictionary<(string Path, int Offset, int Size), int>();
        string temp = destination + "." + Guid.NewGuid() + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                foreach (int index in streams)
                {
                    if (package.GetEntry(index) is not ExportEntry { ClassName: "WwiseStream" } export) continue;
                    var stream = export.GetBinaryData<WwiseStream>();
                    if (stream.IsPCCStored || stream.DataSize <= 0) continue;
                    string path = stream.GetPathToAFC();
                    if (string.IsNullOrEmpty(path)) throw new FileNotFoundException($"Missing {stream.Filename}.afc.");
                    path = Path.GetFullPath(path);
                    if (path.Equals(destination, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("The destination AFC must differ from the source.");
                    var key = (path.ToUpperInvariant(), stream.DataOffset, stream.DataSize);
                    if (!offsets.TryGetValue(key, out int offset))
                    {
                        if (output.Position + stream.DataSize > int.MaxValue) throw new IOException("AFC exceeds 2 GB.");
                        offsets[key] = offset = (int)output.Position;
                        output.Write(stream.ReadRaw(path));
                    }
                    updates.Add((export, stream, offset, export.Data));
                }
            }
            if (updates.Count == 0) throw new InvalidDataException("No external WwiseStreams found for the selected bank.");
            try
            {
                foreach (var update in updates)
                    WwiseAudio.SetAfcReference(update.Export, update.Stream, name, update.Offset, update.Stream.DataSize);
                File.Move(temp, destination, true);
            }
            catch
            {
                foreach (var update in updates) update.Export.Data = update.Before;
                throw;
            }
            return (updates.Count, events);
        }
        finally
        {
            File.Delete(temp);
        }

        bool ReferencesBank(StructProperty relationship) => relationship?.GetProp<ObjectProperty>("Bank")?.Value == bank.UIndex;
    }
}
