using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace LegendaryExplorerCore.Sound.ISACT;

/// <summary>Reads mono/stereo WAV input and writes standard signed PCM16 WAVs without a desktop audio stack.</summary>
public static class ISACTWave
{
    /// <summary>Converts PCM (8/16/24/32 bit) or IEEE float (32/64 bit) to PCM16 without resampling.</summary>
    public static void Normalize(string inputPath, string outputPath, CancellationToken cancellationToken = default)
    {
        if (Path.GetFullPath(inputPath).Equals(Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a different output WAV to preserve the source.", nameof(outputPath));
        var source = ReadSource(inputPath, true);
        using var output = new ISACTBankOutput();
        using (var file = new FileStream(output.Stage(outputPath), FileMode.CreateNew, FileAccess.Write))
        {
            WriteHeader(file, source.Rate, source.Channels, source.Length);
            source.CopyPcm(file, cancellationToken);
        }
        output.Publish(cancellationToken);
    }

    /// <summary>Writes a self-contained WAV. The destination remains open.</summary>
    public static void Write(ISACTListBankChunk sample, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentNullException.ThrowIfNull(destination);
        if (sample.SampleData == null || sample.SampleInfo is not { BitsPerSample: 16 } info ||
            sample.GetChunk("cmpi") is not CompressionInfoBankChunk compression)
            throw new InvalidDataException("Provide a resolved ISACT sample with 16-bit audio metadata.");
        if (compression.CurrentFormat == CompressionInfoBankChunk.ISACTCompressionFormat.XMA)
        {
            WriteXma(sample, destination);
            return;
        }
        switch (compression.CurrentFormat)
        {
            case CompressionInfoBankChunk.ISACTCompressionFormat.PCM:
                if (sample.SampleData.Length != info.ByteLength)
                    throw new InvalidDataException("Incorrect PCM byte length.");
                WriteHeader(destination, info.SamplesPerSecond, sample.ChannelCount, info.ByteLength);
                destination.Write(sample.SampleData);
                break;
            case CompressionInfoBankChunk.ISACTCompressionFormat.OGGVORBIS:
                WriteHeader(destination, info.SamplesPerSecond, sample.ChannelCount, info.ByteLength);
                ISACTVorbis.Decode(sample, destination);
                break;
            default:
                throw new NotSupportedException($"Unsupported ISACT codec {compression.CurrentFormat}.");
        }
    }

    // Some LE1 packages still contain Xbox Media Audio. vgmstream expects a top-level
    // sample, so isolate it from any enclosing sound folders and sibling recordings.
    private static void WriteXma(ISACTListBankChunk sample, Stream destination)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("XMA decoding requires Windows.");
        string library = Path.GetDirectoryName(typeof(ISACTWave).Assembly.Location);
        string decoder = Path.Combine(string.IsNullOrEmpty(library) ? AppContext.BaseDirectory : library,
            "exec", "vgmstream", "vgmstream.exe");
        if (!File.Exists(decoder)) throw new FileNotFoundException("Missing bundled XMA decoder.", decoder);
        var directory = Directory.CreateTempSubdirectory("LEX_XMA_");
        string bankPath = Path.Combine(directory.FullName, "sample.isb");
        string wavePath = Path.Combine(directory.FullName, "sample.wav");
        try
        {
            var bank = new ISACTBank(ISACTBankType.ISB) { BankChunks = { sample } };
            using (var file = new FileStream(bankPath, FileMode.CreateNew, FileAccess.Write))
                bank.Write(file);
            using var process = Process.Start(new ProcessStartInfo(decoder)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = directory.FullName,
                ArgumentList = { "-i", "-o", "sample.wav", "sample.isb" }
            }) ?? throw new IOException("Could not start the XMA decoder.");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            if (!process.WaitForExit(60000))
            {
                process.Kill();
                process.WaitForExit();
                throw new TimeoutException("XMA decoding timed out.");
            }
            if (process.ExitCode != 0 || !File.Exists(wavePath))
                throw new InvalidDataException($"Could not decode XMA sample '{sample.TitleInfo.Value}'.");

            // XMA has encoder padding. Use the actual decoded length for the WAV header.
            var decoded = ReadSource(wavePath, false);
            if (decoded.Channels != sample.ChannelCount || decoded.Rate != sample.SampleInfo.SamplesPerSecond)
                throw new InvalidDataException("Decoded XMA format differs from the ISACT metadata.");
            WriteHeader(destination, decoded.Rate, decoded.Channels, decoded.Length);
            decoded.CopyPcm(destination, default);
        }
        finally
        {
            File.Delete(bankPath);
            File.Delete(wavePath);
            directory.Delete();
        }
    }

    /// <summary>Publishes a WAV only after decoding completes.</summary>
    public static void Export(ISACTListBankChunk sample, string path)
    {
        using var output = new ISACTBankOutput();
        using (var file = new FileStream(output.Stage(path), FileMode.CreateNew, FileAccess.Write))
            Write(sample, file);
        output.Publish();
    }

    private static void WriteHeader(Stream output, int rate, int channels, int length)
    {
        if (channels is not (1 or 2) || rate <= 0 || length <= 0 || length % (channels * 2) != 0)
            throw new InvalidDataException("Invalid PCM16 format or frame count.");
        using var writer = new BinaryWriter(output, Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write((uint)length + 36);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((ushort)1);
        writer.Write((ushort)channels);
        writer.Write(rate);
        writer.Write(checked(rate * channels * 2));
        writer.Write((ushort)(channels * 2));
        writer.Write((ushort)16);
        writer.Write("data"u8);
        writer.Write(length);
    }

    internal static Source ReadSource(string path, bool normalize)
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

        if (channels is not (1 or 2) || rate <= 0)
            throw new InvalidDataException($"Expected mono or stereo audio with a valid sample rate: {path}");
        if (!(format == 1 && bits is 8 or 16 or 24 or 32 || format == 3 && bits is 32 or 64))
            throw new InvalidDataException($"Expected PCM or IEEE float WAV audio: {path}");
        if (!normalize && (format != 1 || bits != 16))
            throw new InvalidDataException($"Enable automatic conversion or supply signed 16-bit PCM: {path}");
        if (align != channels * bits / 8 || size == 0 || size % align != 0)
            throw new InvalidDataException($"WAV data must contain complete sample frames: {path}");
        int pcmLength = checked((int)((long)size / align * channels * 2));
        return new Source(path, rate, channels, offset, pcmLength, bits, format == 3);
    }

    // Read only one block at a time, even when a directory contains many long music tracks.
    internal sealed record Source(string Path, int Rate, ushort Channels, long Offset, int Length, int Bits, bool Float)
    {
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

    internal sealed class SourceChunk : BankChunk
    {
        private readonly Source source;

        public SourceChunk(Source source)
        {
            this.source = source;
            ChunkName = "data";
        }

        public override void Write(Stream output)
        {
            using var writer = new BinaryWriter(output, Encoding.ASCII, leaveOpen: true);
            writer.Write("data"u8);
            writer.Write(source.Length);
            source.CopyPcm(output, default);
        }
    }
}
