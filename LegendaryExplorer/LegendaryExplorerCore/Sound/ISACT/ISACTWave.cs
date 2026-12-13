using System;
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
        var source = WaveSource.Open(inputPath, true);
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

    /// <summary>Decodes a standalone ISB sample using vgmstream for legacy console formats.</summary>
    public static MemoryStream DecodeBankSample(byte[] bank) => AudioTools.Decode(".isb", bank);

    // Some LE1 packages still contain Xbox Media Audio. vgmstream expects a top-level
    // sample, so isolate it from any enclosing sound folders and sibling recordings.
    private static void WriteXma(ISACTListBankChunk sample, Stream destination)
    {
        var bank = new ISACTBank(ISACTBankType.ISB) { BankChunks = { sample } };
        AudioTools.Decode(".isb", file => bank.Write(file), wavePath =>
        {
            // XMA has encoder padding. Use the actual decoded length for the WAV header.
            var decoded = WaveSource.Open(wavePath, false);
            if (decoded.Channels != sample.ChannelCount || decoded.Rate != sample.SampleInfo.SamplesPerSecond)
                throw new InvalidDataException("Decoded XMA format differs from the ISACT metadata.");
            WriteHeader(destination, decoded.Rate, decoded.Channels, decoded.Length);
            decoded.CopyPcm(destination, default);
        });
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

    internal sealed class SourceChunk : BankChunk
    {
        private readonly WaveSource source;

        public SourceChunk(WaveSource source)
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
