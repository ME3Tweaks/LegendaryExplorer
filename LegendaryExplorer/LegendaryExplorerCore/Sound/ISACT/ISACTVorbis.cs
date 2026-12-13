using System;
using System.IO;

namespace LegendaryExplorerCore.Sound.ISACT;

public static class ISACTVorbis
{
    /// <summary>Decode and check a single ISACT Vorbis stream, including its final granule position.</summary>
    public static void Decode(ISACTListBankChunk sample, Stream pcm)
    {
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentNullException.ThrowIfNull(pcm);
        var data = sample.SampleData;
        var format = sample.SampleInfo;
        if (data is not { Length: > 0 } || format == null || data.Length != sample.CompressionInfo.TotalSize ||
            sample.CompressionInfo.CurrentFormat != CompressionInfoBankChunk.ISACTCompressionFormat.OGGVORBIS ||
            format.BitsPerSample != 16 || sample.ChannelCount is not (1 or 2))
            throw new InvalidDataException("Invalid ISACT Vorbis metadata.");

        VorbisCodec.DecodeOgg(data, sample.ChannelCount, format.SamplesPerSecond, format.ByteLength, pcm);
    }
}
