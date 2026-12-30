using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LegendaryExplorer.UnrealExtensions;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.ISACT;
using LegendaryExplorerCore.Sound.Wwise;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NAudio.Wave;

namespace LegendaryExplorer.Tests.Audio;

[TestClass]
public class AudioImportTests
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("LEX_ImportTest_");
    private string FilePath(string name) => Path.Combine(folder.FullName, name);

    [TestCleanup]
    public void Cleanup() => folder.Delete(true);

    [TestMethod]
    public void PreviewReadsExtensibleWaveSamplesAndReleasesSource()
    {
        string source = FilePath("extensible.wav");
        byte[] pcm = Samples();
        using (var writer = new WaveFileWriter(source, new WaveFormatExtensible(48000, 16, 2)))
            writer.Write(pcm, 0, pcm.Length);

        using (var import = new AudioImport())
        {
            var reader = import.OpenPreview(source, default);
            var samples = reader.ToSampleProvider();
            Assert.AreEqual(2, samples.WaveFormat.Channels);
            var buffer = new float[1024];
            Assert.AreEqual(buffer.Length, samples.Read(buffer, 0, buffer.Length));
            Assert.IsTrue(buffer.Any(value => value != 0));
        }
        using var exclusive = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.None);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SurroundPlaybackFoldsSpeakersToStereo(bool extensible)
    {
        // FL, FR, C, LFE, SL, SR. One speaker sounds in each frame, then all of them at full scale.
        float[][] frames = [[1, 0, 0, 0, 0, 0], [0, 1, 0, 0, 0, 0], [0, 0, 1, 0, 0, 0], [0, 0, 0, 1, 0, 0],
            [0, 0, 0, 0, 1, 0], [0, 0, 0, 0, 0, 1], [1, 1, 1, 1, 1, 1]];
        const float front = 0.4142f, other = 0.2929f;
        float[] expected = [front, 0, 0, front, other, other, 0, 0, other, 0, 0, other, 1, 1];
        string source = FilePath("surround.wav");
        using (var writer = new WaveFileWriter(source, extensible ? new WaveFormatExtensible(48000, 16, 6) : new WaveFormat(48000, 16, 6)))
            foreach (float sample in frames.SelectMany(frame => frame))
                writer.Write(BitConverter.GetBytes((short)(sample * short.MaxValue)), 0, 2);

        using var import = new AudioImport();
        var samples = import.OpenPreview(source, default).ToPlaybackSamples();
        Assert.AreEqual(2, samples.WaveFormat.Channels);
        var buffer = new float[expected.Length + 2];
        Assert.AreEqual(expected.Length, samples.Read(buffer, 1, buffer.Length - 1));
        for (int i = 0; i < expected.Length; i++)
            Assert.AreEqual(expected[i], buffer[i + 1], 0.001f, $"Sample {i}");
    }

    [TestMethod]
    public async Task AiffPreservesSamplesAndRateUntilEncodingAndCleansUp()
    {
        string source = FilePath("Voice.AIF");
        var samples = Samples();
        using (var writer = new AiffFileWriter(source, new WaveFormat(32000, 16, 1)))
            writer.Write(samples.ToArray(), 0, samples.Length);

        using (var preview = new AudioImport())
        {
            var reader = preview.OpenPreview(source, default);
            byte[] decoded = new byte[reader.Length];
            reader.ReadExactly(decoded);
            CollectionAssert.AreEqual(samples, decoded);
        }

        string wave;
        using (var import = new AudioImport())
        {
            wave = await import.PrepareFileAsync(source);
            using var reader = new WaveFileReader(wave);
            Assert.AreEqual(32000, reader.WaveFormat.SampleRate);
            Assert.AreEqual(1, reader.WaveFormat.Channels);
            byte[] decoded = new byte[reader.Length];
            reader.ReadExactly(decoded);
            CollectionAssert.AreEqual(samples, decoded);
        }
        Assert.IsFalse(File.Exists(wave));
        Assert.IsTrue(File.Exists(source));
        var wem = await AudioImport.LoadWemAsync(MEGame.LE2, source, 48000);
        Assert.AreEqual(48000u, WwiseMedia.GetAudioInfo(wem).SampleRate);
        File.WriteAllBytes(FilePath("ready.WEM"), wem);
        CollectionAssert.AreEqual(wem, await AudioImport.LoadWemAsync(MEGame.LE2, FilePath("ready.WEM"), 24000));
    }

    [TestMethod]
    [DataRow(8)]
    [DataRow(24)]
    public async Task AiffWithOddDataLengthDecodesSignedSamples(int bits)
    {
        // Only the high byte is set, so every sample is exact at both bit depths.
        sbyte[] samples = [0, 64, 127, 0, -64, -127, 32];
        int size = bits / 8;
        var data = new byte[samples.Length * size];
        for (int i = 0; i < samples.Length; i++)
            data[i * size] = (byte)samples[i];
        Assert.AreEqual(1, data.Length % 2);

        string source = FilePath("odd.aiff");
        using (var file = File.Create(source))
        {
            void Number(int value, int bytes)
            {
                while (bytes-- > 0) file.WriteByte((byte)(value >> (8 * bytes)));
            }
            file.Write("FORM"u8);
            Number(4 + 26 + 16 + data.Length + 1, 4);
            file.Write("AIFFCOMM"u8);
            Number(18, 4);
            Number(1, 2);
            Number(samples.Length, 4);
            Number(bits, 2);
            file.Write([0x40, 0x0E, 0xAC, 0x44, 0, 0, 0, 0, 0, 0]); // 44100 as an 80-bit float
            file.Write("SSND"u8);
            Number(8 + data.Length, 4);
            Number(0, 8);
            file.Write(data);
            file.WriteByte(0); // Chunks are padded to an even length.
        }

        using var import = new AudioImport();
        using var reader = new WaveFileReader(await import.PrepareFileAsync(source));
        Assert.AreEqual(44100, reader.WaveFormat.SampleRate);
        var decoded = new byte[reader.Length];
        reader.ReadExactly(decoded);
        // The pad byte can add one silent sample to 8-bit mono, where it is a whole frame.
        Assert.IsTrue(decoded.Length / 2 - samples.Length is 0 or 1);
        for (int i = 0; i < decoded.Length / 2; i++)
            Assert.AreEqual(i < samples.Length ? samples[i] * 256 : 0, BitConverter.ToInt16(decoded, i * 2), 2.0, $"Sample {i}");
    }

    [TestMethod]
    public async Task MixedBatchConvertsStandardVorbisAndWaveButSkipsEncodedMediaAndOpus()
    {
        string wave = FilePath("VO_100.wav");
        var samples = Samples();
        using (var writer = new WaveFileWriter(wave, new WaveFormat(32000, 16, 1)))
            writer.Write(samples, 0, samples.Length);
        using (var import = new AudioImport())
        {
            Assert.AreEqual(wave, await import.PrepareFileAsync(wave));
            Assert.AreEqual(folder.FullName, import.PrepareFolder(folder.FullName));
        }

        // ISACT stores standard Ogg Vorbis. Generate a fixture with the bundled encoder.
        var files = await ISACTBankBuilder.BuildFinalBanksFromWavFolder(folder.FullName, folder.FullName, "test");
        using var isb = File.OpenRead(files.ISBPath);
        var sample = new ISACTBank(isb).GetAllBankChunks().OfType<ISACTListBankChunk>().Single(x => x.ObjectType == "samp");
        string vorbis = FilePath("VO_101.OGG");
        File.WriteAllBytes(vorbis, sample.SampleData);
        File.WriteAllBytes(FilePath("encoded.ogg"), await AudioImport.LoadWemAsync(MEGame.LE3, wave, 32000));
        File.WriteAllText(FilePath("skip.opus"), "OpusHead");
        var opus = new byte[36];
        "OggS"u8.CopyTo(opus);
        opus[26] = 1;
        opus[27] = 8;
        "OpusHead"u8.CopyTo(opus.AsSpan(28));
        File.WriteAllBytes(FilePath("skip.ogg"), opus);
        using (var import = new AudioImport())
            await Assert.ThrowsAsync<NotSupportedException>(() => import.PrepareFileAsync(FilePath("skip.ogg")));
        Assert.IsFalse(AudioImport.IsWwiseOgg(vorbis));
        Assert.IsTrue(AudioImport.IsWwiseOgg(FilePath("encoded.ogg")));
        var output = await AudioImport.ConvertFolderAsync(MEGame.LE3, folder.FullName, 44100);
        Assert.AreEqual(FilePath("Converted"), output);
        CollectionAssert.AreEquivalent(new[] { "VO_100.wem", "VO_101.wem" },
            Directory.GetFiles(output).Select(Path.GetFileName).ToArray());
        foreach (string path in Directory.GetFiles(output))
            Assert.AreEqual(44100u, WwiseMedia.GetAudioInfo(File.ReadAllBytes(path)).SampleRate);
        Assert.IsFalse(File.Exists(FilePath("VO_101.wav")));
    }

    [TestMethod]
    public async Task SurroundVorbisRoundTripPreservesSpeakerOrder()
    {
        // Each speaker has a distinct tone so a channel swap is audible and measurable.
        int[] frequencies = [400, 500, 600, 70, 800, 900];
        const int rate = 48000;
        string source = FilePath("speakers.wav");
        using (var writer = new WaveFileWriter(source, new WaveFormat(rate, 16, frequencies.Length)))
        {
            for (int frame = 0; frame < rate; frame++)
                foreach (int frequency in frequencies)
                    writer.WriteSample((float)(0.2 * Math.Sin(2 * Math.PI * frequency * frame / rate)));
        }
        var wem = await AudioImport.LoadWemAsync(MEGame.LE3, source, rate);
        string vorbis = FilePath("speakers.ogg");
        using (var ogg = WwiseAudio.DecodeOgg(wem, MEGame.LE3))
            File.WriteAllBytes(vorbis, ogg.ToArray());

        using var import = new AudioImport();
        using var wave = new WaveFileReader(await import.PrepareFileAsync(vorbis));
        Assert.AreEqual(frequencies.Length, wave.WaveFormat.Channels);
        Assert.AreEqual(rate, wave.WaveFormat.SampleRate);
        byte[] bytes = new byte[wave.Length];
        wave.ReadExactly(bytes);
        int stride = wave.WaveFormat.BlockAlign;
        Assert.AreEqual(rate * stride, bytes.Length);
        for (int channel = 0; channel < frequencies.Length; channel++)
        {
            // Measure the middle half second to exclude codec priming and end padding.
            int crossings = 0;
            for (int i = bytes.Length / 4 + channel * 2; i < bytes.Length * 3 / 4; i += stride)
                if (BitConverter.ToInt16(bytes, i - stride) <= 0 && BitConverter.ToInt16(bytes, i) > 0) crossings++;
            Assert.IsTrue(Math.Abs(2 * crossings - frequencies[channel]) <= 2, $"Channel {channel} measured {2 * crossings} Hz.");
        }
    }

    [TestMethod]
    public async Task DuplicateNamesAndInvalidAudioDoNotPublishPartialBatches()
    {
        File.WriteAllText(FilePath("track.aiff"), "invalid");
        File.WriteAllText(FilePath("TRACK.flac"), "invalid");
        Task<string> Convert() => AudioImport.ConvertFolderAsync(MEGame.LE3, folder.FullName, 44100);
        var duplicate = await Assert.ThrowsExactlyAsync<InvalidDataException>(Convert);
        StringAssert.Contains(duplicate.Message, "track.aiff");
        StringAssert.Contains(duplicate.Message, "TRACK.flac");
        File.Delete(FilePath("TRACK.flac"));
        var invalid = await Assert.ThrowsExactlyAsync<InvalidDataException>(Convert);
        StringAssert.Contains(invalid.Message, "track.aiff");
        Assert.IsFalse(Directory.Exists(FilePath("Converted")));
        using var import = new AudioImport();
        Assert.Throws<OperationCanceledException>(() => import.PrepareFolder(folder.FullName, new CancellationToken(true)));
        await Assert.ThrowsAsync<NotSupportedException>(() => import.PrepareFileAsync(FilePath("skip.opus")));
    }

    private static byte[] Samples() => Enumerable.Range(0, 16384).Select(i => (byte)(i % 127)).ToArray();
}
