using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace LegendaryExplorerCore.Sound;

/// <summary>Encodes and decodes interleaved PCM16 using the Windows x64 Xiph libraries shipped with LEX.</summary>
internal static unsafe class VorbisCodec
{
    private static void EnsureSupported()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Vorbis audio requires the bundled Windows x64 Vorbis libraries.");
    }

    // A container can take raw Vorbis packets instead of the default Ogg pages.
    internal interface IPacketWriter
    {
        void WriteSetup(ReadOnlySpan<byte> identification, ReadOnlySpan<byte> setup);
        void WritePacket(ReadOnlySpan<byte> audio);
        byte[] Finish();
    }

    internal static byte[] Encode(Action<Span<byte>> readPcm, int length, int channels, int rate, float quality,
        CancellationToken cancellationToken, IPacketWriter writer = null, double? lowpassKHz = null)
    {
        EnsureSupported();
        if (channels is not (1 or 2 or 6) || length <= 0 || length % (channels * sizeof(short)) != 0 || rate <= 0)
            throw new InvalidDataException("Expected complete PCM16 frames with a supported channel count.");
        if (!float.IsFinite(quality) || quality is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(quality));

        // Native state is private to this call. Keep the structs on the stack at stable addresses
        // until all packets have been consumed. No shared encoder or process-wide DLL path changes.
        Info info = default;
        Comment comments = default;
        Dsp dsp = default;
        Block block = default;
        OggStream stream = default;
        Packet header, comment, setup, packet;
        using var result = writer == null ? new MemoryStream() : null;
        vorbis_info_init(&info);
        try
        {
            if (lowpassKHz.HasValue || channels == 6)
            {
                const int SetLowpass = 0x21; // OV_ECTL_LOWPASS_SET
                Check(vorbis_encode_setup_vbr(&info, channels, rate, quality));
                if (lowpassKHz is double cutoff)
                    Check(vorbis_encode_ctl(&info, SetLowpass, &cutoff));
                if (channels == 6)
                {
                    // Keep Wwise's six independent channels, including full-band LFE content.
                    const int SetCoupling = 0x41; // OV_ECTL_COUPLING_SET
                    int coupling = 0;
                    Check(vorbis_encode_ctl(&info, SetCoupling, &coupling));
                }
                Check(vorbis_encode_setup_init(&info));
            }
            else
            {
                Check(vorbis_encode_init_vbr(&info, channels, rate, quality));
            }
            vorbis_comment_init(&comments);
            Check(vorbis_analysis_init(&dsp, &info));
            Check(vorbis_block_init(&dsp, &block));
            Check(vorbis_analysis_headerout(&dsp, &comments, &header, &comment, &setup));
            if (writer == null)
            {
                Check(ogg_stream_init(&stream, 1));
                Check(ogg_stream_packetin(&stream, &header));
                Check(ogg_stream_packetin(&stream, &comment));
                Check(ogg_stream_packetin(&stream, &setup));
                WritePages(&stream, result, flush: true);
            }
            else
            {
                writer.WriteSetup(header.Bytes, setup.Bytes);
            }

            const int framesPerBlock = 4096;
            // WAV/Wwise: L R C LFE Ls Rs. Standard Vorbis: L C R Ls Rs LFE.
            ReadOnlySpan<int> vorbis51 = [0, 2, 1, 4, 5, 3];
            bool surroundOgg = channels == 6 && writer == null;
            Span<short> samples = stackalloc short[framesPerBlock * channels];
            int remaining = length / (channels * sizeof(short));
            bool finished = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int frames = Math.Min(framesPerBlock, remaining);
                if (frames > 0)
                {
                    readPcm(MemoryMarshal.AsBytes(samples[..(frames * channels)]));
                    float** buffers = vorbis_analysis_buffer(&dsp, frames);
                    if (buffers == null) throw new InvalidDataException("Could not allocate Vorbis input buffers.");
                    for (int channel = 0; channel < channels; channel++)
                    {
                        float* buffer = buffers[channel];
                        int sourceChannel = surroundOgg ? vorbis51[channel] : channel;
                        for (int i = 0; i < frames; i++)
                            buffer[i] = samples[i * channels + sourceChannel] / 32768f;
                    }
                    remaining -= frames;
                }

                // A zero frame block signals end of input, even for exact multiples of the block size.
                Check(vorbis_analysis_wrote(&dsp, frames));
                while (Check(vorbis_analysis_blockout(&dsp, &block)) != 0)
                {
                    Check(vorbis_analysis(&block, null));
                    Check(vorbis_bitrate_addblock(&block));
                    while (Check(vorbis_bitrate_flushpacket(&dsp, &packet)) != 0)
                    {
                        if (writer == null)
                        {
                            Check(ogg_stream_packetin(&stream, &packet));
                            // Give very short surround exports a start granule before the final page.
                            finished |= WritePages(&stream, result, flush: surroundOgg && packet.Number == 3);
                        }
                        else
                        {
                            writer.WritePacket(packet.Bytes);
                            finished |= packet.EndOfStream != 0;
                        }
                    }
                }
                if (frames == 0) break;
            }
            if (!finished) throw new InvalidDataException("Incomplete Vorbis stream.");
            return writer == null ? result.ToArray() : writer.Finish();
        }
        finally
        {
            ogg_stream_clear(&stream);
            vorbis_block_clear(&block);
            vorbis_dsp_clear(&dsp);
            vorbis_comment_clear(&comments);
            vorbis_info_clear(&info);
        }
    }

    private static bool WritePages(OggStream* stream, Stream output, bool flush)
    {
        Page page;
        bool finished = false;
        while (Check(flush ? ogg_stream_flush(stream, &page) : ogg_stream_pageout(stream, &page)) != 0)
        {
            output.Write(new ReadOnlySpan<byte>(page.Header, page.HeaderLength));
            output.Write(new ReadOnlySpan<byte>(page.Body, page.BodyLength));
            finished |= ogg_page_eos(&page) != 0;
        }
        return finished;
    }

    private static int Check(int status) => status < 0
        ? throw new InvalidDataException($"Ogg Vorbis operation failed (status {status}).")
        : status;

    // Opaque, 8-byte aligned storage for the bundled win64 ABI (vorbis/codec.h and ogg/ogg.h).
    // Only ogg_page, ogg_packet and the vorbis_info prefix are read here. C long is 32 bits on Windows.
    private struct Info { public int Version, Channels, Rate; private fixed long storage[6]; }
    private struct Comment { private fixed long storage[4]; }
    private struct Dsp { private fixed long storage[20]; }
    private struct Block { private fixed long storage[24]; }
    private struct OggStream { private fixed long storage[64]; }
    private struct Packet
    {
        public byte* Data;
        public int Length, BeginningOfStream, EndOfStream;
        public long GranulePosition, Number;
        public readonly ReadOnlySpan<byte> Bytes => new(Data, Length);
    }
    private struct Page
    {
        public byte* Header;
        public int HeaderLength;
        public byte* Body;
        public int BodyLength;
    }

    [DllImport("vorbis")] private static extern void vorbis_info_init(Info* info);
    [DllImport("vorbis")] private static extern void vorbis_info_clear(Info* info);
    [DllImport("vorbisenc")] private static extern int vorbis_encode_setup_vbr(Info* info, int channels, int rate, float quality);
    [DllImport("vorbisenc")] private static extern int vorbis_encode_ctl(Info* info, int request, void* value);
    [DllImport("vorbisenc")] private static extern int vorbis_encode_setup_init(Info* info);
    [DllImport("vorbisenc")] private static extern int vorbis_encode_init_vbr(Info* info, int channels, int rate, float quality);
    [DllImport("vorbis")] private static extern void vorbis_comment_init(Comment* comments);
    [DllImport("vorbis")] private static extern void vorbis_comment_clear(Comment* comments);
    [DllImport("vorbis")] private static extern int vorbis_analysis_init(Dsp* dsp, Info* info);
    [DllImport("vorbis")] private static extern void vorbis_dsp_clear(Dsp* dsp);
    [DllImport("vorbis")] private static extern int vorbis_block_init(Dsp* dsp, Block* block);
    [DllImport("vorbis")] private static extern int vorbis_block_clear(Block* block);
    [DllImport("vorbis")] private static extern int vorbis_analysis_headerout(Dsp* dsp, Comment* comments, Packet* header, Packet* comment, Packet* setup);
    [DllImport("vorbis")] private static extern float** vorbis_analysis_buffer(Dsp* dsp, int frames);
    [DllImport("vorbis")] private static extern int vorbis_analysis_wrote(Dsp* dsp, int frames);
    [DllImport("vorbis")] private static extern int vorbis_analysis_blockout(Dsp* dsp, Block* block);
    [DllImport("vorbis")] private static extern int vorbis_analysis(Block* block, Packet* packet);
    [DllImport("vorbis")] private static extern int vorbis_bitrate_addblock(Block* block);
    [DllImport("vorbis")] private static extern int vorbis_bitrate_flushpacket(Dsp* dsp, Packet* packet);
    [DllImport("ogg")] private static extern int ogg_stream_init(OggStream* stream, int serial);
    [DllImport("ogg")] private static extern int ogg_stream_clear(OggStream* stream);
    [DllImport("ogg")] private static extern int ogg_stream_packetin(OggStream* stream, Packet* packet);
    [DllImport("ogg")] private static extern int ogg_stream_flush(OggStream* stream, Page* page);
    [DllImport("ogg")] private static extern int ogg_stream_pageout(OggStream* stream, Page* page);
    [DllImport("ogg")] private static extern int ogg_page_eos(Page* page);

    private static void LoadOgg(Sync* sync, ReadOnlySpan<byte> data)
    {
        Check(ogg_sync_init(sync));
        byte* buffer = ogg_sync_buffer(sync, data.Length);
        if (buffer == null) throw new InvalidDataException("Could not allocate Ogg input buffer.");
        data.CopyTo(new Span<byte>(buffer, data.Length));
        Check(ogg_sync_wrote(sync, data.Length));
    }

    // ww2ogg reconstructs the Vorbis packets, but WEMs without per-packet timestamps
    // produce zero granules. Remux the packets without decoding or recompressing them.
    internal static void RestoreOggTiming(MemoryStream ogg, uint sampleCount)
    {
        EnsureSupported();
        Info info = default;
        Comment comments = default;
        Sync sync = default;
        OggStream input = default, output = default;
        Page page;
        Packet packet;
        vorbis_info_init(&info);
        try
        {
            vorbis_comment_init(&comments);
            LoadOgg(&sync, ogg.GetBuffer().AsSpan(0, checked((int)ogg.Length)));
            ogg.SetLength(0);
            int headers = 0, previousBlock = 0;
            long frames = 0;
            bool first = true;
            while (Check(ogg_sync_pageout(&sync, &page)) != 0)
            {
                if (first)
                {
                    int serial = ogg_page_serialno(&page);
                    Check(ogg_stream_init(&input, serial));
                    Check(ogg_stream_init(&output, serial));
                    first = false;
                }
                Check(ogg_stream_pagein(&input, &page));
                while (Check(ogg_stream_packetout(&input, &packet)) != 0)
                {
                    bool flush;
                    if (headers < 3)
                    {
                        Check(vorbis_synthesis_headerin(&info, &comments, &packet));
                        packet.GranulePosition = 0;
                        flush = ++headers == 3;
                    }
                    else
                    {
                        int block = Check(vorbis_packet_blocksize(&info, &packet));
                        // The first packet only primes the overlap window. Give it its own
                        // page so short recordings also have a known start before the EOS trim.
                        flush = previousBlock == 0;
                        if (previousBlock != 0) frames += (previousBlock + block) / 4;
                        previousBlock = block;
                        if (sampleCount > 0 && frames >= sampleCount)
                        {
                            frames = sampleCount;
                            packet.EndOfStream = 1;
                        }
                        packet.GranulePosition = frames;
                    }
                    Check(ogg_stream_packetin(&output, &packet));
                    if (WritePages(&output, ogg, flush))
                    {
                        if (frames == 0 || (sampleCount > 0 && frames != sampleCount))
                            throw new InvalidDataException("Incomplete Wwise Vorbis recording.");
                        ogg.Position = 0;
                        return;
                    }
                }
            }
            throw new InvalidDataException("Incomplete Ogg stream from ww2ogg.");
        }
        finally
        {
            ogg_stream_clear(&output);
            ogg_stream_clear(&input);
            ogg_sync_clear(&sync);
            vorbis_comment_clear(&comments);
            vorbis_info_clear(&info);
        }
    }

    internal static void DecodeOgg(byte[] data, int channels, int rate, int pcmLength, Stream pcm)
    {
        EnsureSupported();
        Info info = default;
        Comment comments = default;
        Dsp dsp = default;
        Block block = default;
        OggStream stream = default;
        Sync sync = default;
        Page page;
        Packet packet;
        int headers = 0;
        long decoded = 0;
        bool finished = false;
        Span<short> output = stackalloc short[8192];
        vorbis_info_init(&info);
        try
        {
            vorbis_comment_init(&comments);
            LoadOgg(&sync, data);
            bool first = true;
            while (Check(ogg_sync_pageout(&sync, &page)) != 0)
            {
                if (finished) throw new InvalidDataException("Chained Ogg streams are not supported.");
                if (first)
                {
                    Check(ogg_stream_init(&stream, ogg_page_serialno(&page)));
                    first = false;
                }
                Check(ogg_stream_pagein(&stream, &page));
                while (Check(ogg_stream_packetout(&stream, &packet)) != 0)
                {
                    if (headers < 3)
                    {
                        Check(vorbis_synthesis_headerin(&info, &comments, &packet));
                        if (++headers == 3)
                        {
                            if (info.Channels != channels || info.Rate != rate)
                                throw new InvalidDataException("Unexpected Vorbis audio format.");
                            Check(vorbis_synthesis_init(&dsp, &info));
                            Check(vorbis_block_init(&dsp, &block));
                        }
                        continue;
                    }
                    Check(vorbis_synthesis(&block, &packet));
                    Check(vorbis_synthesis_blockin(&dsp, &block));
                    float** samples;
                    int count;
                    while ((count = Check(vorbis_synthesis_pcmout(&dsp, &samples))) > 0)
                    {
                        count = Math.Min(count, output.Length / channels);
                        decoded += count * channels * sizeof(short);
                        if (pcm != Stream.Null)
                        {
                            for (int ch = 0; ch < channels; ch++)
                                for (int j = 0; j < count; j++)
                                    output[j * channels + ch] = (short)Math.Clamp(
                                        MathF.Round(samples[ch][j] * 32768), short.MinValue, short.MaxValue);
                            pcm.Write(MemoryMarshal.AsBytes(output[..(count * channels)]));
                        }
                        Check(vorbis_synthesis_read(&dsp, count));
                    }
                }
                finished = ogg_page_eos(&page) != 0;
                if (finished && ogg_page_granulepos(&page) != pcmLength / (channels * sizeof(short)))
                    throw new InvalidDataException("Unexpected Vorbis frame count.");
            }
            if (!finished || headers != 3 || decoded != pcmLength)
                throw new InvalidDataException($"Vorbis decoded {decoded} PCM bytes, expected {pcmLength}.");
        }
        finally
        {
            ogg_sync_clear(&sync);
            ogg_stream_clear(&stream);
            vorbis_block_clear(&block);
            vorbis_dsp_clear(&dsp);
            vorbis_comment_clear(&comments);
            vorbis_info_clear(&info);
        }
    }

    private struct Sync { private fixed long storage[4]; }
    [DllImport("ogg")] private static extern int ogg_sync_init(Sync* sync);
    [DllImport("ogg")] private static extern int ogg_sync_clear(Sync* sync);
    [DllImport("ogg")] private static extern byte* ogg_sync_buffer(Sync* sync, int size);
    [DllImport("ogg")] private static extern int ogg_sync_wrote(Sync* sync, int size);
    [DllImport("ogg")] private static extern int ogg_sync_pageout(Sync* sync, Page* page);
    [DllImport("ogg")] private static extern int ogg_page_serialno(Page* page);
    [DllImport("ogg")] private static extern long ogg_page_granulepos(Page* page);
    [DllImport("ogg")] private static extern int ogg_stream_pagein(OggStream* stream, Page* page);
    [DllImport("ogg")] private static extern int ogg_stream_packetout(OggStream* stream, Packet* packet);
    [DllImport("vorbis")] private static extern int vorbis_synthesis_headerin(Info* info, Comment* comments, Packet* packet);
    [DllImport("vorbis")] private static extern int vorbis_packet_blocksize(Info* info, Packet* packet);
    [DllImport("vorbis")] private static extern int vorbis_synthesis_init(Dsp* dsp, Info* info);
    [DllImport("vorbis")] private static extern int vorbis_synthesis(Block* block, Packet* packet);
    [DllImport("vorbis")] private static extern int vorbis_synthesis_blockin(Dsp* dsp, Block* block);
    [DllImport("vorbis")] private static extern int vorbis_synthesis_pcmout(Dsp* dsp, float*** pcm);
    [DllImport("vorbis")] private static extern int vorbis_synthesis_read(Dsp* dsp, int count);
}
