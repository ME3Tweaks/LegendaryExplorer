using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LegendaryExplorer.UnrealExtensions;
using LegendaryExplorerCore;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.ISACT;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LegendaryExplorer.Tests.Audio;

/// <summary>
/// Verifies deterministic ISACT authoring, event naming, bank mutation, and LE1 package integration.
/// </summary>
[TestClass]
public class ISACTBankBuilderTests
{
    /// <summary>
    /// Initializes package and binary-converter services used by the package integration tests.
    /// </summary>
    [ClassInitialize]
    public static void Initialize(TestContext _) => LegendaryExplorerCoreLib.InitLib(TaskScheduler.Default);

    /// <summary>
    /// Verifies conversation filenames create the expected samples, gendered events, and ISACT indices.
    /// </summary>
    [TestMethod]
    public void CreateSourceBanks_BuildsExpectedSamplesAndEvents()
    {
        string directory = CreateTempDirectory();
        try
        {
            WritePcmWave(Path.Combine(directory, "EN_dialogue_example_00000100_M.wav"), 100);
            WritePcmWave(Path.Combine(directory, "EN_dialogue_example_00000101_F.wav"), 120);
            WritePcmWave(Path.Combine(directory, "EN_dialogue_example_00000101_M.wav"), 140);

            var result = ISACTBankBuilder.CreateSourceBanksFromWavFolder(directory, "test_bank");

            CollectionAssert.AreEqual(
                new[] { "VO_100", "VO_100_M", "VO_101", "VO_101_M" },
                result.EventMappings.Select(mapping => mapping.EventName).ToArray());
            CollectionAssert.AreEqual(
                new[] { 0, 0, 1, 2 },
                result.EventMappings.Select(mapping => mapping.SampleIndex).ToArray());

            // Reparse both banks to verify their serialized representation rather than only the source objects.
            using var icbStream = new MemoryStream();
            result.Banks.ICBBank.Write(icbStream);
            icbStream.Position = 0;
            var icb = new ISACTBank(icbStream);

            using var isbStream = new MemoryStream();
            result.Banks.ISBBank.Write(isbStream);
            isbStream.Position = 0;
            var isb = new ISACTBank(isbStream);

            var events = icb.BankChunks.OfType<ISACTListBankChunk>().Where(list => list.ObjectType == "snde").ToList();
            var samples = isb.BankChunks.OfType<ISACTListBankChunk>().Where(list => list.ObjectType == "samp").ToList();
            Assert.AreEqual(4, events.Count);
            Assert.AreEqual(3, samples.Count);

            var index = icb.BankChunks.OfType<ContentIndexBankChunk>().Single();
            CollectionAssert.AreEqual(
                new[] { "VO_100", "VO_100_M", "VO_101", "VO_101_M" },
                index.IndexPages.SelectMany(page => page.IndexEntries).Select(entry => entry.Title).ToArray());

            CollectionAssert.AreEqual(
                new uint[] { 0x10000, 0x10000, 0x10001, 0x10002 },
                events.Select(GetTrackBufferIndex).ToArray());
            Assert.AreEqual(2500, isb.BankChunks.OfType<IntBankChunk>().Single(chunk => chunk.ChunkName == "stri").Value);
            Assert.IsTrue(samples.All(sample => sample.SampleData?.Length > 0));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// Verifies deterministic serialization and the shared-audio fallback for unpaired dialogue lines.
    /// </summary>
    [TestMethod]
    public void CreateSourceBanks_IsDeterministicAndUsesSingleGenderAsSharedFallback()
    {
        string directory = CreateTempDirectory();
        try
        {
            WritePcmWave(Path.Combine(directory, "VO_200_M.wav"), 100);
            WritePcmWave(Path.Combine(directory, "VO_199_F.wav"), 100);

            var first = ISACTBankBuilder.CreateSourceBanksFromWavFolder(directory, "deterministic");
            var second = ISACTBankBuilder.CreateSourceBanksFromWavFolder(directory, "deterministic");

            CollectionAssert.AreEqual(new[] { 0, 0, 1, 1 }, first.EventMappings.Select(mapping => mapping.SampleIndex).ToArray());
            CollectionAssert.AreEqual(Serialize(first.Banks.ICBBank), Serialize(second.Banks.ICBBank));
            CollectionAssert.AreEqual(Serialize(first.Banks.ISBBank), Serialize(second.Banks.ISBBank));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// Verifies conversation authoring rejects filenames without a trailing string reference.
    /// </summary>
    [TestMethod]
    public void CreateSourceBanks_RejectsMalformedConversationName()
    {
        string directory = CreateTempDirectory();
        try
        {
            WritePcmWave(Path.Combine(directory, "EN_line_without_a_string_ref.wav"), 100);

            Assert.ThrowsExactly<InvalidDataException>(() =>
                ISACTBankBuilder.CreateSourceBanksFromWavFolder(directory, "invalid"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// Verifies content-index entries are divided into the 50-entry pages used by ISACT.
    /// </summary>
    [TestMethod]
    public void CreateSourceBanks_SplitsContentIndexAtLegacyFiftyEntryLimit()
    {
        string directory = CreateTempDirectory();
        try
        {
            for (int line = 0; line < 26; line++)
                WritePcmWave(Path.Combine(directory, $"VO_{1000 + line}_M.wav"), 10);

            var result = ISACTBankBuilder.CreateSourceBanksFromWavFolder(directory, "paged_bank");
            var index = result.Banks.ICBBank.BankChunks.OfType<ContentIndexBankChunk>().Single();

            CollectionAssert.AreEqual(
                new[] { 50, 2 },
                index.IndexPages.Select(page => page.IndexEntries.Length).ToArray());
            Assert.AreEqual(52, result.EventMappings.Count);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// Verifies appending preserves compiled sample data and rebases sample and event indices.
    /// </summary>
    [TestMethod]
    public void AppendCompiledBanks_PreservesExistingSamplesAndRebasesAddedObjects()
    {
        string existingDirectory = CreateTempDirectory();
        string additionDirectory = CreateTempDirectory();
        try
        {
            WritePcmWave(Path.Combine(existingDirectory, "VO_100_M.wav"), 100);
            WritePcmWave(Path.Combine(additionDirectory, "VO_200_F.wav"), 120);
            WritePcmWave(Path.Combine(additionDirectory, "VO_200_M.wav"), 140);

            var existing = ReparsePair(ISACTBankBuilder.CreateSourceBanksFromWavFolder(existingDirectory, "bank").Banks);
            var additions = ReparsePair(ISACTBankBuilder.CreateSourceBanksFromWavFolder(additionDirectory, "bank").Banks);
            byte[] originalSampleData = existing.ISBBank.BankChunks
                .OfType<ISACTListBankChunk>().Single(chunk => chunk.ObjectType == "samp").SampleData.ToArray();

            ISACTBankPair merged = ISACTBankBuilder.AppendCompiledBanks(existing, additions);
            // Serialize and reparse to catch incorrect chunk sizes or index data written by the merge.
            using var icbStream = new MemoryStream(Serialize(merged.ICBBank));
            using var isbStream = new MemoryStream(Serialize(merged.ISBBank));
            var reparsedIcb = new ISACTBank(icbStream);
            var reparsedIsb = new ISACTBank(isbStream);
            var events = reparsedIcb.BankChunks.OfType<ISACTListBankChunk>()
                .Where(chunk => chunk.ObjectType == "snde").ToList();
            var samples = reparsedIsb.BankChunks.OfType<ISACTListBankChunk>()
                .Where(chunk => chunk.ObjectType == "samp").ToList();

            Assert.AreEqual(4, events.Count);
            Assert.AreEqual(3, samples.Count);
            CollectionAssert.AreEqual(originalSampleData, samples[0].SampleData);
            CollectionAssert.AreEqual(
                new uint[] { 0x10000, 0x10000, 0x10001, 0x10002 },
                events.Select(GetTrackBufferIndex).ToArray());
            CollectionAssert.AreEqual(
                new[] { "VO_100", "VO_100_M", "VO_200", "VO_200_M" },
                reparsedIcb.BankChunks.OfType<ContentIndexBankChunk>().Single().IndexPages
                    .SelectMany(page => page.IndexEntries).Select(entry => entry.Title).ToArray());
        }
        finally
        {
            Directory.Delete(existingDirectory, true);
            Directory.Delete(additionDirectory, true);
        }
    }

    /// <summary>
    /// Verifies an append cannot introduce a Sound Event title already present in the content bank.
    /// </summary>
    [TestMethod]
    public void AppendCompiledBanks_RejectsDuplicateEvents()
    {
        string firstDirectory = CreateTempDirectory();
        string secondDirectory = CreateTempDirectory();
        try
        {
            WritePcmWave(Path.Combine(firstDirectory, "VO_100_M.wav"), 100);
            WritePcmWave(Path.Combine(secondDirectory, "other_100_M.wav"), 120);
            var existing = ReparsePair(ISACTBankBuilder.CreateSourceBanksFromWavFolder(firstDirectory, "bank").Banks);
            var additions = ReparsePair(ISACTBankBuilder.CreateSourceBanksFromWavFolder(secondDirectory, "bank").Banks);

            Assert.ThrowsExactly<InvalidDataException>(() =>
                ISACTBankBuilder.AppendCompiledBanks(existing, additions));
        }
        finally
        {
            Directory.Delete(firstDirectory, true);
            Directory.Delete(secondDirectory, true);
        }
    }

    /// <summary>
    /// Verifies sample replacement retains the original resource identity and all unrelated payloads.
    /// </summary>
    [TestMethod]
    public void ReplaceCompiledSample_PreservesIndexTitleAndOtherSamplePayloads()
    {
        string existingDirectory = CreateTempDirectory();
        string replacementDirectory = CreateTempDirectory();
        try
        {
            WritePcmWave(Path.Combine(existingDirectory, "VO_100_F.wav"), 100);
            WritePcmWave(Path.Combine(existingDirectory, "VO_100_M.wav"), 120);
            WritePcmWave(Path.Combine(replacementDirectory, "VO_200_M.wav"), 180);
            ISACTBankPair existing = ReparsePair(
                ISACTBankBuilder.CreateSourceBanksFromWavFolder(existingDirectory, "bank").Banks);
            ISACTBankPair replacement = ReparsePair(
                ISACTBankBuilder.CreateSourceBanksFromWavFolder(replacementDirectory, "replacement").Banks);
            var originalSamples = existing.ISBBank.BankChunks.OfType<ISACTListBankChunk>()
                .Where(chunk => chunk.ObjectType == "samp").ToList();
            byte[] untouchedData = originalSamples[0].SampleData.ToArray();
            string replacedTitle = originalSamples[1].TitleInfo.Value;
            ISACTListBankChunk compiledReplacement = replacement.ISBBank.BankChunks
                .OfType<ISACTListBankChunk>().Single(chunk => chunk.ObjectType == "samp");

            ISACTBankBuilder.ReplaceCompiledSample(existing.ISBBank, 1, compiledReplacement);
            using var stream = new MemoryStream(Serialize(existing.ISBBank));
            var reparsed = new ISACTBank(stream);
            var samples = reparsed.BankChunks.OfType<ISACTListBankChunk>()
                .Where(chunk => chunk.ObjectType == "samp").ToList();

            CollectionAssert.AreEqual(untouchedData, samples[0].SampleData);
            Assert.AreEqual(replacedTitle, samples[1].TitleInfo.Value);
            Assert.AreEqual(1, ((IntBankChunk)samples[1].GetChunk("indx")).Value);
            CollectionAssert.AreEqual(compiledReplacement.SampleData, samples[1].SampleData);
        }
        finally
        {
            Directory.Delete(existingDirectory, true);
            Directory.Delete(replacementDirectory, true);
        }
    }

    /// <summary>
    /// Verifies a new BioSoundNodeWaveStreamingData export has the required hierarchy, flags, and stripped ISB.
    /// </summary>
    [TestMethod]
    public void CreateStreamingDataExport_CreatesExportInEmptyPackage()
    {
        string directory = CreateTempDirectory();
        try
        {
            WritePcmWave(Path.Combine(directory, "VO_100_M.wav"), 100);
            var source = ISACTBankBuilder.WriteSourceBanksFromWavFolder(directory, directory, "native_bank");
            using IMEPackage package = MEPackageHandler.CreateMemoryEmptyPackage("LOC_INT.pcc", MEGame.LE1);

            ExportEntry export = ISACTHelper.CreateSoundNodeWaveStreamingData(
                package, "native_bank", source.ICBPath, source.ISBPath);

            Assert.AreEqual("BioSoundNodeWaveStreamingData", export.ClassName);
            Assert.AreEqual("native_bank", export.ObjectName.Name);
            Assert.AreEqual("DVDStreamingAudioData.PC", export.ParentInstancedFullPath);
            Assert.IsTrue(export.ObjectFlags.HasFlag(UnrealFlags.EObjectFlags.Public));
            Assert.IsTrue(export.ObjectFlags.HasFlag(UnrealFlags.EObjectFlags.Standalone));
            Assert.IsTrue(export.ObjectFlags.HasFlag(UnrealFlags.EObjectFlags.LoadForClient));
            Assert.IsTrue(export.ObjectFlags.HasFlag(UnrealFlags.EObjectFlags.LoadForServer));
            Assert.IsTrue(export.ObjectFlags.HasFlag(UnrealFlags.EObjectFlags.LoadForEdit));
            Assert.IsFalse(export.ObjectFlags.HasFlag(UnrealFlags.EObjectFlags.LocalizedResource));
            Assert.IsTrue(export.ExportFlags.HasFlag(UnrealFlags.EExportFlags.ForcedExport));
            var binary = export.GetBinaryData<BioSoundNodeWaveStreamingData>();
            Assert.AreEqual(2, binary.BankPair.ICBBank.BankChunks.OfType<ISACTListBankChunk>()
                .Count(chunk => chunk.ObjectType == "snde"));
            Assert.AreEqual(1, binary.BankPair.ISBBank.BankChunks.OfType<ISACTListBankChunk>()
                .Count(chunk => chunk.ObjectType == "samp"));
            Assert.IsNull(binary.BankPair.ISBBank.BankChunks.OfType<ISACTListBankChunk>()
                .Single(chunk => chunk.ObjectType == "samp").SampleData);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// Verifies localized sample-bank names do not alter the content-bank filename or title.
    /// </summary>
    [TestMethod]
    public void SourceBanks_CanUseLocalizedSampleBankName()
    {
        string directory = CreateTempDirectory();
        try
        {
            WritePcmWave(Path.Combine(directory, "VO_100_M.wav"), 100);
            var source = ISACTBankBuilder.WriteSourceBanksFromWavFolder(
                directory, directory, "native_bank", sampleBankName: "native_bank_DE");

            Assert.AreEqual("native_bank.icb", Path.GetFileName(source.ICBPath));
            Assert.AreEqual("native_bank_DE.isb", Path.GetFileName(source.ISBPath));
            using var icbStream = File.OpenRead(source.ICBPath);
            using var isbStream = File.OpenRead(source.ISBPath);
            Assert.AreEqual("native_bank.icb", new ISACTBank(icbStream).BankChunks.OfType<TitleBankChunk>().Single().Value);
            Assert.AreEqual("native_bank_DE.isb", new ISACTBank(isbStream).BankChunks.OfType<TitleBankChunk>().Single().Value);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// Verifies LE1 localization naming is applied to the streaming root and data export.
    /// </summary>
    [TestMethod]
    public void CreateStreamingDataExport_AppliesLocalizedObjectNames()
    {
        string directory = CreateTempDirectory();
        try
        {
            WritePcmWave(Path.Combine(directory, "VO_100_M.wav"), 100);
            var source = ISACTBankBuilder.WriteSourceBanksFromWavFolder(
                directory, directory, "native_bank", sampleBankName: "native_bank_DE");
            using IMEPackage package = MEPackageHandler.CreateMemoryEmptyPackage("LOC_DE.pcc", MEGame.LE1);

            ExportEntry export = ISACTHelper.CreateSoundNodeWaveStreamingData(
                package, "native_bank", source.ICBPath, source.ISBPath, MELocalization.DEU);

            Assert.AreEqual("native_bank_DE", export.ObjectName.Name);
            Assert.AreEqual("DVDStreamingAudioData_DE.PC", export.ParentInstancedFullPath);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// Verifies Codex locale prefixes and Soundset suffixes produce their required Sound Event names.
    /// </summary>
    [TestMethod]
    public void NamedAuthoringModes_CreateExpectedEvents()
    {
        string codexDirectory = CreateTempDirectory();
        string soundsetDirectory = CreateTempDirectory();
        try
        {
            WritePcmWave(Path.Combine(codexDirectory, "vo_codex_example_entry.wav"), 100);
            WritePcmWave(Path.Combine(codexDirectory, "EN_vo_codex_localized_entry.wav"), 100);
            WritePcmWave(Path.Combine(soundsetDirectory, "EN_example_atg00.wav"), 100);
            WritePcmWave(Path.Combine(soundsetDirectory, "EN_example_png03.wav"), 100);
            WritePcmWave(Path.Combine(soundsetDirectory, "EN_example_sb100.wav"), 100);
            WritePcmWave(Path.Combine(soundsetDirectory, "EN_example_sb200.wav"), 100);

            var codex = ISACTBankBuilder.CreateSourceBanksFromWavFolder(
                codexDirectory, "codex", authoringMode: ISACTBankBuilder.AuthoringMode.Codex);
            var soundset = ISACTBankBuilder.CreateSourceBanksFromWavFolder(
                soundsetDirectory, "soundset", authoringMode: ISACTBankBuilder.AuthoringMode.Soundset);

            CollectionAssert.AreEqual(
                new[] { "vo_codex_localized_entry", "vo_codex_example_entry" },
                codex.EventMappings.Select(mapping => mapping.EventName).ToArray());
            CollectionAssert.AreEqual(
                new[]
                {
                    "VO_AttackGrunt_00", "VO_PainGrunt_03",
                    "VO_SpecialAbilityRacial1_00", "VO_SpecialAbilityRacial2_00"
                },
                soundset.EventMappings.Select(mapping => mapping.EventName).ToArray());
        }
        finally
        {
            Directory.Delete(codexDirectory, true);
            Directory.Delete(soundsetDirectory, true);
        }
    }

    /// <summary>
    /// Verifies looping music authoring creates one queue containing every generated Sound Event.
    /// </summary>
    [TestMethod]
    public void MusicAuthoring_CreatesLoopingSoundQueue()
    {
        string directory = CreateTempDirectory();
        try
        {
            WritePcmWave(Path.Combine(directory, "music_example.wav"), 100);
            var eventsOnly = ISACTBankBuilder.CreateSourceBanksFromWavFolder(
                directory, "mus_example", 2000,
                authoringMode: ISACTBankBuilder.AuthoringMode.Music);
            var result = ISACTBankBuilder.CreateSourceBanksFromWavFolder(
                directory, "mus_example", 2000,
                authoringMode: ISACTBankBuilder.AuthoringMode.Music,
                createLoopingMusicQueue: true);

            Assert.IsFalse(eventsOnly.Banks.ICBBank.BankChunks.OfType<ISACTListBankChunk>()
                .Any(chunk => chunk.ObjectType == "sdqu"));
            ISACTListBankChunk queue = result.Banks.ICBBank.BankChunks.OfType<ISACTListBankChunk>()
                .Single(chunk => chunk.ObjectType == "sdqu");
            CollectionAssert.AreEqual(
                new[] { "music_example", "mus_example" },
                result.Banks.ICBBank.BankChunks.OfType<ContentIndexBankChunk>().Single().IndexPages
                    .SelectMany(page => page.IndexEntries).Select(entry => entry.Title).ToArray());
            CollectionAssert.AreEqual(
                new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 },
                queue.GetChunk("qinf").RawData);
            CollectionAssert.AreEqual(
                new byte[] { (byte)'s', (byte)'n', (byte)'d', (byte)'e', 0, 0, 0, 0 },
                queue.GetChunk("qcnt").RawData);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [TestMethod]
    public void SoundTracks_RoundTripAllThirtyTwoSends()
    {
        var track = new ISACTSoundTrack
        {
            Orientation = new ISACTOrientation(),
            SendEnable = Enumerable.Range(0, 32).ToArray(),
            MinSend = Enumerable.Repeat(0.1f, 32).ToArray(),
            MaxSend = Enumerable.Repeat(0.2f, 32).ToArray(),
            MinSendHF = Enumerable.Repeat(0.5f, 32).ToArray(),
            MaxSendHF = Enumerable.Repeat(1f, 32).ToArray()
        };
        var tracks = new SoundEventSoundTracks { ChunkName = "sndt", SoundTracks = [track] };
        using var bytes = new MemoryStream();
        tracks.Write(bytes);
        Assert.AreEqual(8L + 728, bytes.Length);
        bytes.Position = 8;
        var read = new SoundEventSoundTracks(728, bytes, null);
        using var rebuilt = new MemoryStream();
        read.Write(rebuilt);
        CollectionAssert.AreEqual(bytes.ToArray(), rebuilt.ToArray());
    }

    [TestMethod]
    public void EmbeddedReplacement_EncodesPcmAndRejectsDamagedAudio()
    {
        string directory = CreateTempDirectory();
        try
        {
            using var input = TestData.GetTestDataStream("isb", "le1_batarian_24.isb");
            var bank = new ISACTBank(input);
            var sample = Samples(bank).First();
            string name = sample.TitleInfo.Value;
            string wav = Path.Combine(directory, "replacement.wav");
            WritePcmWave(wav, 12000);
            ISACTBankBuilder.ReplaceSampleFromWave(sample, wav);
            Assert.AreEqual(name, sample.TitleInfo.Value);
            using var exported = AudioStreamHelper.GetWaveStreamFromISBEntry(sample, forceReturnWaveData: true);
            using var reader = new NAudio.Wave.WaveFileReader(exported);
            Assert.AreEqual(12000L, reader.SampleCount);
            sample.SampleData[^1] ^= 1;
            Assert.ThrowsExactly<InvalidDataException>(() => ISACTVorbis.Decode(sample, Stream.Null));
        }
        finally { Directory.Delete(directory, true); }
    }

    [TestMethod]
    [DataRow(1, 48000, 48)]
    [DataRow(2, 44100, 8192)]
    [DataRow(1, 44100, 44101)]
    public async Task BuildFinal_RoundTripsVorbisAndStreamingOffsets(int channels, int rate, int frames)
    {
        string directory = CreateTempDirectory();
        try
        {
            string wave = Path.Combine(directory, "VO_100.wav");
            WritePcmWave(wave, frames, (ushort)channels, (uint)rate);
            var files = await ISACTBankBuilder.BuildFinalBanksFromWavFolder(directory, directory, "test",
                streamPacketMilliseconds: 1234, compressionQuality: 0.65f, sampleBankName: "test_FR");
            var pair = ReadFinal(files);
            var sample = Samples(pair.ISBBank).Single();
            Assert.AreEqual(2, files.EventMappings.Count);
            Assert.AreEqual(1234, pair.ISBBank.BankChunks.OfType<IntBankChunk>().Single(x => x.ChunkName == "stri").Value);
            Assert.AreEqual(channels, sample.ChannelCount);
            Assert.AreEqual(rate, sample.SampleInfo.SamplesPerSecond);
            Assert.AreEqual(channels * frames * 2, sample.SampleInfo.ByteLength);
            Assert.IsNull(sample.GetChunk("path"));
            Assert.AreEqual(2, pair.ICBBank.GetAllBankChunks().OfType<SoundEventSoundTracksFour>().Count());
            var compression = sample.CompressionInfo;
            Assert.AreEqual(CompressionInfoBankChunk.ISACTCompressionFormat.OGGVORBIS, compression.CurrentFormat);
            Assert.AreEqual(compression.CurrentFormat, compression.TargetFormat);
            Assert.AreEqual(0.65f, compression.CompressionQuality);
            Assert.AreEqual(0, compression.PacketSize);
            Assert.AreEqual(0f, compression.CompressionRatio);
            Assert.AreEqual(sample.SampleData.Length, compression.TotalSize);
            Assert.IsTrue(sample.SampleData.AsSpan().StartsWith("OggS"u8));
            if (frames == 48) Assert.IsTrue(sample.SampleData.Length > new FileInfo(wave).Length);
            using var decoded = new MemoryStream();
            ISACTVorbis.Decode(sample, decoded);
            Assert.AreEqual((long)sample.SampleInfo.ByteLength, decoded.Length);
            Assert.IsTrue(decoded.ToArray().Any(value => value != 0));

            using var package = MEPackageHandler.CreateMemoryEmptyPackage(Path.Combine(directory, "Test.pcc"), MEGame.LE1);
            var export = ISACTHelper.CreateSoundNodeWaveStreamingData(package, "test", files.ICBPath, files.ISBPath, MELocalization.FRA);
            var embedded = export.GetBinaryData<BioSoundNodeWaveStreamingData>().BankPair;
            CollectionAssert.AreEqual(Serialize(pair.ICBBank), Serialize(embedded.ICBBank));
            var metadata = Samples(embedded.ISBBank).Single();
            Assert.IsNull(metadata.SampleData);
            Assert.AreEqual((uint)sample.GetChunk("data").ChunkDataStartOffset, metadata.SampleOffset);
        }
        finally { Directory.Delete(directory, true); }
    }

    [TestMethod]
    public async Task AppendAndReplace_InPlace_PreserveOtherSamplesAndLinks()
    {
        string directory = CreateTempDirectory();
        try
        {
            string firstWave = Path.Combine(directory, "VO_101.wav");
            WritePcmWave(firstWave, 2048);
            var files = await ISACTBankBuilder.BuildFinalBanksFromWavFolder(directory, directory, "test", 1800);
            var original = Samples(ReadFinal(files).ISBBank).Single().SampleData;
            string add = Directory.CreateDirectory(Path.Combine(directory, "append")).FullName;
            WritePcmWave(Path.Combine(add, "VO_102.wav"), 256);
            await ISACTBankBuilder.AppendFinalBanksFromWavFolder(files.ICBPath, files.ISBPath, add, directory);
            var appended = ReadFinal(files);
            var before = Samples(appended.ISBBank);
            Assert.AreEqual(2, before.Length);
            CollectionAssert.AreEqual(original, before[0].SampleData);

            string replacement = Path.Combine(directory, "new take.wav");
            WritePcmWave(replacement, 44100, 2);
            await ISACTBankBuilder.ReplaceFinalBankSampleFromWave(files.ISBPath, 0, replacement, files.ISBPath,
                expectedSampleName: "VO_101.wav");
            var replaced = ReadFinal(files);
            var after = Samples(replaced.ISBBank);
            Assert.AreEqual("VO_101.wav", after[0].TitleInfo.Value);
            Assert.AreEqual(2, after[0].ChannelCount);
            ISACTVorbis.Decode(after[0], Stream.Null);
            CollectionAssert.AreEqual(before[1].SampleData, after[1].SampleData);
            Assert.AreNotEqual(before[1].GetChunk("data").ChunkDataStartOffset, after[1].GetChunk("data").ChunkDataStartOffset);
            CollectionAssert.AreEqual(Serialize(appended.ICBBank), Serialize(replaced.ICBBank));
            Assert.AreEqual(1800, replaced.ISBBank.BankChunks.OfType<IntBankChunk>().Single(x => x.ChunkName == "stri").Value);
        }
        finally { Directory.Delete(directory, true); }
    }

    [TestMethod]
    public async Task BuildFinal_LoopingMusic_CancellationAndInvalidQualityDoNotPublish()
    {
        string directory = CreateTempDirectory();
        try
        {
            WritePcmWave(Path.Combine(directory, "mus_theme.wav"), 8193, 2, 48000);
            Task<ISACTBankBuilder.FinalBankFiles> Build(float quality, CancellationToken token = default) =>
                ISACTBankBuilder.BuildFinalBanksFromWavFolder(directory, directory, "mus_bank", 2000, quality, token,
                    authoringMode: ISACTBankBuilder.AuthoringMode.Music, createLoopingMusicQueue: true);
            var files = await Build(0.8f);
            Assert.AreEqual(1, ReadFinal(files).ICBBank.BankChunks.OfType<ISACTListBankChunk>().Count(x => x.ObjectType == "sdqu"));
            var original = File.ReadAllBytes(files.ISBPath);
            await Assert.ThrowsAsync<OperationCanceledException>(() => Build(0.5f, new CancellationToken(true)));
            await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => Build(float.NaN));
            CollectionAssert.AreEqual(original, File.ReadAllBytes(files.ISBPath));
            Assert.AreEqual(3, Directory.GetFiles(directory).Length);
        }
        finally { Directory.Delete(directory, true); }
    }

    private static ISACTListBankChunk[] Samples(ISACTBank bank) =>
        bank.GetAllBankChunks().OfType<ISACTListBankChunk>().Where(item => item.ObjectType == "samp").ToArray();

    private static ISACTBankPair ReadFinal(ISACTBankBuilder.FinalBankFiles files)
    {
        using var icb = File.OpenRead(files.ICBPath);
        using var isb = File.OpenRead(files.ISBPath);
        return new ISACTBankPair { ICBBank = new ISACTBank(icb), ISBBank = new ISACTBank(isb) };
    }

    [TestMethod]
    public void Publish_RestoresEarlierOutputsOnFailureAndCancellation()
    {
        string directory = CreateTempDirectory();
        try
        {
            string source = Path.Combine(directory, "source");
            string destination = Path.Combine(directory, "original.icb");
            string newFile = Path.Combine(directory, "new.icb");
            string locked = Path.Combine(directory, "locked.isb");
            File.WriteAllText(source, "new");
            File.WriteAllText(destination, "old");
            File.WriteAllText(locked, "original");
            using (var output = new ISACTBankOutput())
            {
                output.AddFile(source, destination);
                output.AddFile(source, newFile);
                output.AddFile(source, locked);
                Assert.ThrowsExactly<OperationCanceledException>(() => output.Publish(new CancellationToken(true)));
                Assert.AreEqual("old", File.ReadAllText(destination));
                using var handle = File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None);
                Assert.Throws<IOException>(() => output.Publish());
            }
            Assert.AreEqual("old", File.ReadAllText(destination));
            Assert.AreEqual("original", File.ReadAllText(locked));
            Assert.IsFalse(File.Exists(newFile));
            Assert.AreEqual(3, Directory.GetFiles(directory).Length);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [TestMethod]
    public void ReplaceCompiledSample_RetainsVanillaSpatialSettingsAndTitle()
    {
        using var input = TestData.GetTestDataStream("isb", "le1_batarian_24.isb");
        var bank = new ISACTBank(input);
        var samples = bank.BankChunks.OfType<ISACTListBankChunk>().Where(item => item.ObjectType == "samp").ToList();
        var target = samples[0];
        string title = target.TitleInfo.Value;
        var replacement = samples[1];
        ((IntBankChunk)replacement.GetChunk("s3di")).Value = int.MinValue;
        ISACTBankBuilder.ReplaceCompiledSample(bank, 0, replacement);
        var updated = bank.BankChunks.OfType<ISACTListBankChunk>().First(item => item.ObjectType == "samp");
        Assert.AreEqual(title, updated.TitleInfo.Value);
        Assert.AreEqual(0, ((IntBankChunk)updated.GetChunk("s3di")).Value);
        CollectionAssert.AreEqual(replacement.SampleData, updated.SampleData);
        using var serialized = new MemoryStream(Serialize(bank));
        var reparsed = new ISACTBank(serialized).BankChunks.OfType<ISACTListBankChunk>().First(item => item.ObjectType == "samp");
        Assert.AreEqual(title, reparsed.TitleInfo.Value);
        Assert.AreEqual(0, ((IntBankChunk)reparsed.GetChunk("s3di")).Value);
    }

    [TestMethod]
    public void AppendCompiledBanks_RejectsQueueMismatchAndBrokenLinksBeforeMutation()
    {
        string directory = CreateTempDirectory();
        try
        {
            WritePcmWave(Path.Combine(directory, "VO_100.wav"), 40);
            var existing = ISACTBankBuilder.CreateSourceBanksFromWavFolder(directory, "original").Banks;
            var other = ISACTBankBuilder.CreateSourceBanksFromWavFolder(directory, "other").Banks;
            var music = ISACTBankBuilder.CreateSourceBanksFromWavFolder(directory, "mus_queue",
                authoringMode: ISACTBankBuilder.AuthoringMode.Music, createLoopingMusicQueue: true).Banks;
            File.Move(Path.Combine(directory, "VO_100.wav"), Path.Combine(directory, "VO_200.wav"));
            var added = ISACTBankBuilder.CreateSourceBanksFromWavFolder(directory, "original").Banks;
            Assert.ThrowsExactly<InvalidDataException>(() => ISACTBankBuilder.AppendCompiledBanks(music, added));
            var mismatch = new ISACTBankPair { ICBBank = existing.ICBBank, ISBBank = other.ISBBank };
            Assert.ThrowsExactly<InvalidDataException>(() => ISACTBankBuilder.AppendCompiledBanks(mismatch, added));
            var packet = added.ISBBank.BankChunks.OfType<IntBankChunk>().Single(chunk => chunk.ChunkName == "stri");
            packet.Value = 500;
            Assert.ThrowsExactly<InvalidDataException>(() => ISACTBankBuilder.AppendCompiledBanks(existing, added));
            packet.Value = 2500;
            var index = added.ICBBank.BankChunks.OfType<ContentIndexBankChunk>().Single().IndexPages[0].IndexEntries[0];
            index.ObjectIndex = 99;
            Assert.ThrowsExactly<InvalidDataException>(() => ISACTBankBuilder.AppendCompiledBanks(existing, added));
            index.ObjectIndex = 0;
            var track = ((SoundEventSoundTracks)added.ICBBank.BankChunks.OfType<ISACTListBankChunk>().First().GetChunk("sndt")).SoundTracks.Single();
            track.BufferIndex = 0x10009;
            Assert.ThrowsExactly<InvalidDataException>(() => ISACTBankBuilder.AppendCompiledBanks(existing, added));
            track.BufferIndex = 0x10000;
            ISACTBankBuilder.AppendCompiledBanks(existing, added);
            Assert.AreEqual(2, existing.ISBBank.BankChunks.OfType<ISACTListBankChunk>().Count());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [TestMethod]
    public void PublishPackage_RejectsOpenPackageAndReopensSavedMetadata()
    {
        string directory = CreateTempDirectory();
        try
        {
            string path = Path.Combine(directory, "Test_LOC_INT.pcc");
            using (var initial = MEPackageHandler.CreateMemoryEmptyPackage(path, MEGame.LE1))
            using (var bytes = initial.SaveToStream(compress: false))
                File.WriteAllBytes(path, bytes.ToArray());

            using (var open = MEPackageHandler.OpenMEPackage(path))
                Assert.ThrowsExactly<IOException>(() => ISACTBankOutput.EnsurePackageClosed(path));

            WritePcmWave(Path.Combine(directory, "VO_123.wav"), 42);
            var source = ISACTBankBuilder.WriteSourceBanksFromWavFolder(directory, directory, "bank");
            using (var destination = MEPackageHandler.OpenMEPackage(path, forceLoadFromDisk: true))
            using (var output = new ISACTBankOutput())
            {
                ISACTHelper.CreateSoundNodeWaveStreamingData(destination, "bank", source.ICBPath, source.ISBPath);
                output.AddPackage(destination);
                using (var open = MEPackageHandler.OpenMEPackage(path))
                    Assert.ThrowsExactly<IOException>(() => output.Publish());
                output.Publish();
            }
            using var saved = MEPackageHandler.OpenMEPackage(path, forceLoadFromDisk: true);
            var export = saved.FindExport("DVDStreamingAudioData.PC.bank");
            Assert.IsNotNull(export);
            var pair = export.GetBinaryData<BioSoundNodeWaveStreamingData>().BankPair;
            Assert.AreEqual(2, pair.ICBBank.BankChunks.OfType<ISACTListBankChunk>().Count());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [TestMethod]
    public void RefreshStreamingData_PreservesContentAndPointsToEveryOggPayload()
    {
        string directory = CreateTempDirectory();
        try
        {
            string fixture = TestData.GetTestDataFilePath("isb", "le1_batarian_24.isb");
            using var input = File.OpenRead(fixture);
            var bank = new ISACTBank(input);
            var samplesByIndex = bank.BankChunks.OfType<ISACTListBankChunk>().Where(item => item.ObjectType == "samp").ToList();
            WritePcmWave(Path.Combine(directory, samplesByIndex[0].TitleInfo.Value), 40);
            var source = ISACTBankBuilder.WriteSourceBanksFromWavFolder(directory, directory, "batarian",
                authoringMode: ISACTBankBuilder.AuthoringMode.Soundset);
            using var package = MEPackageHandler.CreateMemoryEmptyPackage("LOC_INT.pcc", MEGame.LE1);
            var export = ISACTHelper.CreateSoundNodeWaveStreamingData(package, "batarian", source.ICBPath, fixture);
            ISACTBankBuilder.ReplaceCompiledSample(bank, 0, samplesByIndex[1]);
            string isb = Path.Combine(directory, "updated.isb");
            File.WriteAllBytes(isb, Serialize(bank));
            ISACTHelper.RefreshStreamingDataSampleBank(export, isb);
            using var bytes = package.SaveToStream(compress: false);
            bytes.Position = 0;
            using var reopened = MEPackageHandler.OpenMEPackageFromStream(bytes, "LOC_INT.pcc");
            var banks = reopened.GetUExport(export.UIndex).GetBinaryData<BioSoundNodeWaveStreamingData>().BankPair;
            CollectionAssert.AreEqual(File.ReadAllBytes(source.ICBPath), Serialize(banks.ICBBank));
            using var external = File.OpenRead(isb);
            var samples = banks.ISBBank.BankChunks.OfType<ISACTListBankChunk>().Where(item => item.ObjectType == "samp").ToList();
            Assert.AreEqual(24, samples.Count);
            byte[] header = new byte[4];
            foreach (var sample in samples)
            {
                Assert.IsNull(sample.SampleData);
                external.Position = sample.SampleOffset.Value;
                external.ReadExactly(header);
                CollectionAssert.AreEqual("OggS"u8.ToArray(), header);
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [TestMethod]
    public void ExportISACTWave_DecodesVorbisForReimport()
    {
        string directory = CreateTempDirectory();
        try
        {
            using var input = TestData.GetTestDataStream("isb", "le1_batarian_24.isb");
            var bank = new ISACTBank(input);
            var samples = bank.BankChunks.OfType<ISACTListBankChunk>().Where(item => item.ObjectType == "samp").ToList();
            foreach (var sample in samples)
                AudioStreamHelper.ExportISACTWave(sample, Path.Combine(directory, sample.TitleInfo.Value));

            var rebuilt = ISACTBankBuilder.CreateSourceBanksFromWavFolder(directory, "batarian",
                authoringMode: ISACTBankBuilder.AuthoringMode.Soundset);
            Assert.AreEqual(samples.Count, rebuilt.EventMappings.Count);
            foreach (var sample in rebuilt.Banks.ISBBank.BankChunks.OfType<ISACTListBankChunk>())
            {
                Assert.AreEqual(16, (int)sample.SampleInfo.BitsPerSample);
                Assert.AreEqual(48000, sample.SampleInfo.SamplesPerSecond);
                Assert.IsTrue(sample.SampleData.Length > 0);
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [TestMethod]
    public async Task Replacement_RejectsReassignedIndexBeforeInvokingCompiler()
    {
        string directory = CreateTempDirectory();
        try
        {
            string wav = Path.Combine(directory, "VO_100.wav");
            WritePcmWave(wav, 40);
            var files = ISACTBankBuilder.WriteSourceBanksFromWavFolder(directory, directory, "bank");
            byte[] original = File.ReadAllBytes(files.ISBPath);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                ISACTBankBuilder.ReplaceFinalBankSampleFromWave(files.ISBPath, 0, wav, files.ISBPath,
                    expectedSampleName: "VO_200.wav"));
            CollectionAssert.AreEqual(original, File.ReadAllBytes(files.ISBPath));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [TestMethod]
    public void RefreshStreamingData_RejectsSameTitleWithDifferentIndices()
    {
        string directory = CreateTempDirectory();
        try
        {
            WritePcmWave(Path.Combine(directory, "VO_200.wav"), 40);
            var original = ISACTBankBuilder.WriteSourceBanksFromWavFolder(directory, directory, "bank");
            using var package = MEPackageHandler.CreateMemoryEmptyPackage("LOC_INT.pcc", MEGame.LE1);
            var export = ISACTHelper.CreateSoundNodeWaveStreamingData(package, "bank", original.ICBPath, original.ISBPath);
            byte[] before = export.GetBinaryData();

            WritePcmWave(Path.Combine(directory, "VO_100.wav"), 70);
            var changed = ISACTBankBuilder.WriteSourceBanksFromWavFolder(directory, directory, "bank");
            Assert.ThrowsExactly<InvalidDataException>(() => ISACTHelper.ValidateStreamingDataSampleBank(export, changed.ISBPath));
            Assert.ThrowsExactly<InvalidDataException>(() => ISACTHelper.RefreshStreamingDataSampleBank(export, changed.ISBPath));
            CollectionAssert.AreEqual(before, export.GetBinaryData());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [TestMethod]
    public void RefreshSharedBank_UpdatesAllPackagesOrNone()
    {
        string directory = CreateTempDirectory();
        try
        {
            string firstWave = Path.Combine(directory, "VO_100.wav");
            WritePcmWave(firstWave, 40);
            WritePcmWave(Path.Combine(directory, "VO_200.wav"), 60);
            var original = ISACTBankBuilder.WriteSourceBanksFromWavFolder(directory, directory, "bank");
            string[] paths = [Path.Combine(directory, "A.pcc"), Path.Combine(directory, "B.pcc")];
            foreach (string path in paths)
            {
                using var package = MEPackageHandler.CreateMemoryEmptyPackage(path, MEGame.LE1);
                ISACTHelper.CreateSoundNodeWaveStreamingData(package, "bank", original.ICBPath, original.ISBPath);
                using var bytes = package.SaveToStream(compress: false);
                File.WriteAllBytes(path, bytes.ToArray());
            }

            WritePcmWave(firstWave, 700);
            var updated = ISACTBankBuilder.WriteSourceBanksFromWavFolder(directory, Path.Combine(directory, "built"), "bank");
            byte[] originalPackage = File.ReadAllBytes(paths[0]);
            byte[] originalBank = File.ReadAllBytes(original.ISBPath);
            using (var output = new ISACTBankOutput())
            {
                output.AddFile(updated.ISBPath, original.ISBPath);
                output.AddStreamingPackages(updated.ISBPath, paths);
                using var locked = File.Open(paths[1], FileMode.Open, FileAccess.Read, FileShare.None);
                Assert.Throws<IOException>(() => output.Publish());
            }
            CollectionAssert.AreEqual(originalPackage, File.ReadAllBytes(paths[0]));
            CollectionAssert.AreEqual(originalBank, File.ReadAllBytes(original.ISBPath));

            using (var output = new ISACTBankOutput())
            {
                output.AddFile(updated.ISBPath, original.ISBPath);
                output.AddStreamingPackages(updated.ISBPath, paths);
                output.Publish();
            }
            using var stream = File.OpenRead(original.ISBPath);
            var bank = new ISACTBank(stream);
            bank.StripSamples();
            foreach (var path in paths)
            {
                using var saved = MEPackageHandler.OpenMEPackage(path, forceLoadFromDisk: true);
                var export = saved.FindExport("DVDStreamingAudioData.PC.bank");
                var pair = export.GetBinaryData<BioSoundNodeWaveStreamingData>().BankPair;
                CollectionAssert.AreEqual(Serialize(bank), Serialize(pair.ISBBank));
                CollectionAssert.AreEqual(File.ReadAllBytes(original.ICBPath), Serialize(pair.ICBBank));
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [TestMethod]
    public void Publish_RejectsInputChangedDuringStaging()
    {
        string directory = CreateTempDirectory();
        try
        {
            string bank = Path.Combine(directory, "current.isb");
            string changed = Path.Combine(directory, "staged.isb");
            File.WriteAllText(bank, "original");
            File.WriteAllText(changed, "staged");
            using var output = new ISACTBankOutput();
            output.TrackInput(bank);
            output.AddFile(changed, bank);
            File.WriteAllText(bank, "another window");
            Assert.ThrowsExactly<IOException>(() => output.Publish());
            Assert.AreEqual("another window", File.ReadAllText(bank));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// Reads the first sample-buffer reference from a serialized Sound Event.
    /// </summary>
    private static uint GetTrackBufferIndex(ISACTListBankChunk soundEvent) =>
        ((SoundEventSoundTracks)soundEvent.GetChunk(SoundEventSoundTracks.FixedChunkTitle)).SoundTracks.Single().BufferIndex;

    /// <summary>
    /// Serializes an ISACT bank for binary equality checks and reparsing.
    /// </summary>
    private static byte[] Serialize(ISACTBank bank)
    {
        using var stream = new MemoryStream();
        bank.Write(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Round-trips a bank pair through its binary representation.
    /// </summary>
    private static ISACTBankPair ReparsePair(ISACTBankPair pair)
    {
        using var icbStream = new MemoryStream(Serialize(pair.ICBBank));
        using var isbStream = new MemoryStream(Serialize(pair.ISBBank));
        return new ISACTBankPair { ICBBank = new ISACTBank(icbStream), ISBBank = new ISACTBank(isbStream) };
    }

    /// <summary>
    /// Creates an isolated directory for one test's bank and WAV files.
    /// </summary>
    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"LEX_ISACTBankBuilder_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// Writes a deterministic mono PCM16 WAV fixture without relying on external audio files.
    /// </summary>
    private static void WritePcmWave(string path, int frameCount, ushort channels = 1, uint sampleRate = 44100)
    {
        const ushort bitsPerSample = 16;
        ushort blockAlign = (ushort)(channels * (bitsPerSample / 8));
        byte[] pcm = new byte[frameCount * blockAlign];
        for (int i = 0; i < pcm.Length / 2; i++)
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 2), (short)(16000 * Math.Sin(i * 0.2)));

        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + pcm.Length);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((ushort)1);
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * blockAlign);
        writer.Write(blockAlign);
        writer.Write(bitsPerSample);
        writer.Write("data"u8);
        writer.Write(pcm.Length);
        writer.Write(pcm);
    }
}
