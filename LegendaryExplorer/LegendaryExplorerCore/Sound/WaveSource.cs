using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;

namespace LegendaryExplorerCore.Sound;

/// <summary>WAV input with block-wise PCM16 normalization shared by the audio encoders.</summary>
internal sealed record WaveSource(string Path, int Rate, ushort Channels, long Offset, int Length, int Bits, bool Float)
{
    internal static WaveSource Open(string path, bool normalize, bool allowSurround = false)
    {
        using var input = File.OpenRead(path);
        using var reader = new BinaryReader(input);
        if (reader.ReadUInt32() != BinaryPrimitives.ReadUInt32LittleEndian("RIFF"u8))
            throw new InvalidDataException($"Expected a RIFF file: {path}");
        long end = 8L + reader.ReadUInt32();
        if (end > input.Length || reader.ReadUInt32() != BinaryPrimitives.ReadUInt32LittleEndian("WAVE"u8))
            throw new InvalidDataException($"Invalid WAV header: {path}");

        int rate = 0;
        ushort channels = 0, bits = 0, format = 0, align = 0;
        long offset = 0;
        uint size = 0;
        while (input.Position < end)
        {
            if (end - input.Position < 8) throw new InvalidDataException($"Truncated WAV chunk header: {path}");
            string tag = Encoding.ASCII.GetString(reader.ReadBytes(4));
            uint length = reader.ReadUInt32();
            long next = input.Position + length;
            // Some WAV writers omit the alignment byte on the last odd-sized data chunk.
            if (next < end) next += length & 1;
            if (next > end) throw new InvalidDataException($"Truncated WAV {tag} chunk: {path}");
            if (tag == "fmt ")
            {
                if (length < 16 || format != 0) throw new InvalidDataException($"Invalid WAV format chunk: {path}");
                format = reader.ReadUInt16();
                channels = reader.ReadUInt16();
                rate = reader.ReadInt32();
                _ = reader.ReadUInt32();
                align = reader.ReadUInt16();
                bits = reader.ReadUInt16();
                if (format == 0xFFFE) // WAVE_FORMAT_EXTENSIBLE, valid bits are left-aligned
                {
                    if (length < 40 || reader.ReadUInt16() < 22 || reader.ReadUInt16() > bits)
                        throw new InvalidDataException($"Invalid extensible WAV format: {path}");
                    _ = reader.ReadUInt32(); // speaker mask
                    var subtype = new Guid(reader.ReadBytes(16));
                    format = subtype == new Guid("00000001-0000-0010-8000-00aa00389b71") ? (ushort)1 :
                        subtype == new Guid("00000003-0000-0010-8000-00aa00389b71") ? (ushort)3 :
                        throw new InvalidDataException($"Unsupported WAV subformat: {subtype}");
                }
            }
            else if (tag == "data")
            {
                if (offset != 0) throw new InvalidDataException($"Multiple WAV data chunks: {path}");
                offset = input.Position;
                size = length;
            }
            input.Position = next;
        }

        if ((channels is not (1 or 2) && !(allowSurround && channels == 6)) || rate <= 0)
            throw new InvalidDataException($"Unsupported channel count or sample rate: {path}");
        if (!(format == 1 && bits is 8 or 16 or 24 or 32 || format == 3 && bits is 32 or 64))
            throw new InvalidDataException($"Expected PCM or IEEE float WAV audio: {path}");
        if (!normalize && (format != 1 || bits != 16))
            throw new InvalidDataException($"Enable automatic conversion or supply signed 16-bit PCM: {path}");
        if (align != channels * bits / 8 || size == 0 || size % align != 0)
            throw new InvalidDataException($"WAV data must contain complete sample frames: {path}");
        int pcmLength = checked((int)((long)size / align * channels * 2));
        return new WaveSource(path, rate, channels, offset, pcmLength, bits, format == 3);
    }

    // Read only one block at a time, even when a directory contains many long music tracks.
    public void ReadPcm(Stream input, Span<byte> destination)
    {
        if ((destination.Length & 1) != 0) throw new ArgumentException("Expected complete PCM16 samples.");
        if (Bits == 16)
        {
            input.ReadExactly(destination);
            return;
        }
        int width = Bits / 8;
        Span<byte> buffer = stackalloc byte[8192];
        while (!destination.IsEmpty)
        {
            int count = Math.Min(buffer.Length / width, destination.Length / 2);
            var bytes = buffer[..(count * width)];
            input.ReadExactly(bytes);
            for (int j = 0; j < count; j++)
            {
                var value = bytes.Slice(j * width, width);
                short pcm;
                if (Float)
                {
                    double v = Bits == 32 ? BinaryPrimitives.ReadSingleLittleEndian(value)
                        : BinaryPrimitives.ReadDoubleLittleEndian(value);
                    pcm = double.IsNaN(v) ? (short)0 :
                        (short)Math.Clamp(Math.Round(v * 32768), short.MinValue, short.MaxValue);
                }
                else
                {
                    // 8-bit PCM is unsigned. Wider PCM uses the most significant 16 bits.
                    pcm = Bits == 8 ? (short)((value[0] - 128) << 8)
                        : BinaryPrimitives.ReadInt16LittleEndian(value[^2..]);
                }
                BinaryPrimitives.WriteInt16LittleEndian(destination[(j * 2)..], pcm);
            }
            destination = destination[(count * 2)..];
        }
    }

    public void CopyPcm(Stream output, CancellationToken token)
    {
        using var input = File.OpenRead(Path);
        input.Position = Offset;
        Span<byte> buffer = stackalloc byte[8192];
        for (int remaining = Length; remaining > 0;)
        {
            token.ThrowIfCancellationRequested();
            var block = buffer[..Math.Min(buffer.Length, remaining)];
            ReadPcm(input, block);
            output.Write(block);
            remaining -= block.Length;
        }
    }
}
