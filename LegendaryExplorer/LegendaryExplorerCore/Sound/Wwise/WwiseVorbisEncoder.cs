using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>Writes the Windows Wwise 2019 RIFF Vorbis format used in LE2 and LE3.</summary>
internal sealed class WwiseVorbisEncoder(int rate, int channels, int frames) : VorbisCodec.IPacketWriter
{
    private readonly MemoryStream packets = new();
    private readonly List<(ushort Samples, ushort Bytes)> seekTable = new();
    private int shortExponent, longExponent, previousBlock, maxPacket, setupSize;
    private uint setupHash;
    private int samples, lastSeekSample, lastSeekOffset;

    internal static byte[] Encode(string path, int rate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = WaveSource.Open(path, normalize: true, allowSurround: true);
        WwiseVorbisSetup.GetProfile(rate, source.Channels);
        using var input = File.OpenRead(path);
        input.Position = source.Offset;
        var reader = new PcmResampler(source, input, rate);
        var writer = new WwiseVorbisEncoder(rate, source.Channels, reader.FrameCount);
        // Quality 4 with an 18 kHz lowpass matches the Wwise 7110 setup packets.
        return VorbisCodec.Encode(reader.Read, checked(reader.FrameCount * source.Channels * 2),
            source.Channels, rate, 0.4f, cancellationToken, writer, lowpassKHz: 18);
    }

    public void WriteSetup(ReadOnlySpan<byte> identification, ReadOnlySpan<byte> setup)
    {
        shortExponent = identification[28] & 15;
        longExponent = identification[28] >> 4;
        var packed = WwiseVorbisSetup.Pack(setup, rate, channels);
        setupHash = WwiseHelper.Hash(packed);
        using var writer = new BinaryWriter(packets, System.Text.Encoding.ASCII, leaveOpen: true);
        writer.Write(checked((ushort)packed.Length));
        writer.Write(packed);
        setupSize = (int)packets.Length;
    }

    public void WritePacket(ReadOnlySpan<byte> audio)
    {
        // Both profiles have two modes. The first packet primes the overlap window.
        int mode = (audio[0] >> 1) & 1;
        int block = 1 << (mode == 0 ? shortExponent : longExponent);
        if (previousBlock != 0)
            samples += (previousBlock + block) / 4;
        previousBlock = block;

        // A seek point identifies the packet to use for overlap before playback.
        // Deltas are relative to the last point, initially the start of the setup.
        if (samples - lastSeekSample >= 16384 && samples < frames)
        {
            seekTable.Add((checked((ushort)(samples - lastSeekSample)), checked((ushort)(packets.Length - lastSeekOffset))));
            lastSeekSample = samples;
            lastSeekOffset = (int)packets.Length;
        }

        // Remove the packet type and, on long blocks, both window flags. Keep
        // the mode in bit 0. The decoder infers window flags from adjacent modes.
        int shift = mode == 0 ? 1 : 3;
        int offset = checked((int)packets.Length);
        packets.SetLength(checked(offset + 2 + audio.Length));
        var packet = packets.GetBuffer().AsSpan(offset, 2 + audio.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(packet, checked((ushort)audio.Length));
        maxPacket = Math.Max(maxPacket, audio.Length);
        for (int i = 0; i < audio.Length - 1; i++)
            packet[i + 2] = (byte)((audio[i] >> shift) | (audio[i + 1] << (8 - shift)));
        packet[^1] = (byte)(audio[^1] >> shift);
        packet[2] = (byte)((packet[2] & ~1) | mode);
    }

    public byte[] Finish()
    {
        var profile = WwiseVorbisSetup.GetProfile(rate, channels);
        int seekSize = checked(seekTable.Count * 4);
        int dataLength = checked((int)packets.Length + seekSize);
        ushort padding = checked((ushort)(samples - frames));
        var result = new byte[checked(94 + dataLength)];
        using var writer = new BinaryWriter(new MemoryStream(result));
        writer.Write("RIFF"u8);
        writer.Write(result.Length - 8);
        writer.Write("WAVEfmt "u8);
        writer.Write(66);
        writer.Write(ushort.MaxValue); // WAVE_FORMAT_VORBIS
        writer.Write((ushort)channels);
        writer.Write(rate);
        writer.Write(checked((uint)(packets.Length * rate / frames)));
        writer.Write(0); // block alignment and bits per sample
        writer.Write((ushort)48);
        writer.Write((ushort)0);
        writer.Write(channels switch { 1 => 0x4101, 2 => 0x3102, _ => 0x60F106 }); // center, L/R, or 5.1 surround
        writer.Write(frames);
        writer.Write(setupSize); // loop start and end relative to the setup packet
        writer.Write((int)packets.Length);
        writer.Write((ushort)0);
        writer.Write(padding);
        writer.Write(seekSize);
        writer.Write(seekSize + setupSize);
        writer.Write((ushort)maxPacket);
        writer.Write(padding);
        writer.Write(profile.Alloc32);
        writer.Write(profile.Alloc64);
        writer.Write(setupHash);
        writer.Write((byte)shortExponent);
        writer.Write((byte)longExponent);
        writer.Write("data"u8);
        writer.Write(dataLength);
        foreach (var point in seekTable)
        {
            writer.Write(point.Samples);
            writer.Write(point.Bytes);
        }
        packets.WriteTo(writer.BaseStream);
        return result;
    }
}
