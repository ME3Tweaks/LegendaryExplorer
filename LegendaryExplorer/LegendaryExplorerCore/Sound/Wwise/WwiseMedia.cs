using System;
using System.Buffers.Binary;
using System.IO;
using LegendaryExplorerCore.Audio;
using LegendaryExplorerCore.Gammtek.IO;
using LegendaryExplorerCore.Packages;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>Metadata and playback preparation for RIFF/RIFX Wwise media, including bank prefetches.</summary>
public static class WwiseMedia
{
    public static bool IsRiff(ReadOnlySpan<byte> data) => data.StartsWith("RIFF"u8) || data.StartsWith("RIFX"u8);

    public static AudioInfo GetAudioInfo(byte[] media) => GetAudioInfo(new MemoryStream(media, false));

    /// <summary>Reads a WEM at the current position. Returns null for incomplete or invalid headers.</summary>
    public static AudioInfo GetAudioInfo(Stream input) => GetAudioInfo(input, requireComplete: false);

    internal static AudioInfo GetAudioInfo(Stream input, bool requireComplete)
    {
        try
        {
            long available = input.Length - input.Position;
            var info = ReadHeader(input, out long start, out long size);
            if (requireComplete && (size > available || info.AudioDataSize == 0 || start + info.AudioDataSize > size))
                return null;
            return info;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or OverflowException)
        {
            return null;
        }
    }

    private static AudioInfo ReadHeader(Stream input, out long dataStart, out long declaredSize)
    {
        long start = input.Position;
        var reader = new EndianReader(input);
        reader.Endian = reader.ReadStringASCII(4) switch
        {
            "RIFF" => Endian.Little,
            "RIFX" => Endian.Big,
            _ => throw new InvalidDataException("Expected RIFF/RIFX Wwise audio.")
        };
        declaredSize = 8L + reader.ReadUInt32();
        if (reader.ReadStringASCII(4) != "WAVE") throw new InvalidDataException("Expected WAVE media.");
        var info = new AudioInfo();
        long end = Math.Min(input.Length, start + declaredSize);
        while (reader.Position <= end - 8)
        {
            string chunk = reader.ReadStringASCII(4);
            uint length = reader.ReadUInt32();
            long payload = reader.Position;
            if (chunk == "data")
            {
                dataStart = payload - start;
                info.AudioDataSize = length;
                if (info.Channels == 0 || info.SampleRate == 0)
                    throw new InvalidDataException("Invalid Wwise format.");
                return info;
            }
            if (length > end - payload) break;
            if (chunk == "fmt " && length >= 16)
            {
                info.CodecID = reader.ReadUInt16();
                info.CodecName = info.CodecID switch
                {
                    1 => "PCM",
                    0xFFFF => "Vorbis",
                    0x0166 => "XMA2",
                    _ => $"Unknown codec ID {info.CodecID}"
                };
                info.Channels = reader.ReadUInt16();
                info.SampleRate = reader.ReadUInt32();
                reader.Position += 6;
                info.BitsPerSample = reader.ReadUInt16();
                if (length >= 28 && (reader.ReadUInt16() == 0x30 || info.CodecID == 0x0166))
                {
                    reader.Position = payload + 0x18;
                    info.SampleCount = reader.ReadUInt32();
                }
            }
            else if (chunk == "vorb" && length >= 4)
            {
                info.SampleCount = reader.ReadUInt32();
            }
            reader.Position = payload + length + (length & 1);
        }
        throw new InvalidDataException("Missing or truncated Wwise audio chunks.");
    }

    public static bool IsPreload(ReadOnlySpan<byte> media)
    {
        if (media.Length < 12 || !IsRiff(media)) return false;
        uint size = media[3] == 'X' ? BinaryPrimitives.ReadUInt32BigEndian(media[4..]) : BinaryPrimitives.ReadUInt32LittleEndian(media[4..]);
        return size > media.Length - 8;
    }

    /// <summary>Returns the original media for complete files and a size-corrected copy for a bank's partial clip.</summary>
    public static byte[] ForPlayback(byte[] media)
    {
        if (!IsPreload(media)) return media;
        bool big = media[3] == 'X';
        using var stream = new MemoryStream(media, false);
        ReadHeader(stream, out long start, out _);
        var copy = (byte[])media.Clone();
        WriteSize(4, copy.Length - 8);
        WriteSize((int)start - 4, copy.Length - (int)start);
        return copy;

        void WriteSize(int offset, int value)
        {
            if (big) BinaryPrimitives.WriteInt32BigEndian(copy.AsSpan(offset), value);
            else BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(offset), value);
        }
    }

    internal static byte[] PrepareReplacement(MEGame game, byte[] media, out AudioInfo info)
    {
        if (!WwiseAudio.SupportsReplacement(game))
            throw new NotSupportedException($"Wwise replacement is not supported for {game}.");
        using var stream = new MemoryStream(media, false);
        info = ReadHeader(stream, out long start, out long size);
        if (size != media.Length || info.AudioDataSize == 0 || start + info.AudioDataSize > size)
            throw new InvalidDataException("Expected a complete Wwise recording.");
        if (game != MEGame.ME3 || info.CodecID != 0xFFFF || !media.AsSpan(0x2C).StartsWith("vorb"u8))
            return media;

        // Wwise 3773 outputs a separate vorb chunk. ME3 expects its contents inside fmt.
        var result = new byte[media.Length - 8];
        media.AsSpan(0, 0x2C).CopyTo(result);
        media.AsSpan(0x34).CopyTo(result.AsSpan(0x2C));
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), result.Length - 8);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(0x10), 0x42);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(0x20), 0);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(0x24), 0x00180030);
        return result;
    }
}
