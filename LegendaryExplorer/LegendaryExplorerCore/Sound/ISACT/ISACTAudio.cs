using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorerCore.Sound.ISACT;

/// <summary>Resolves embedded and external Game 1 audio without modifying any packages on disk.</summary>
public static class ISACTAudio
{
    /// <summary>Returns the audio referenced by a SoundNodeWave, in playback order.
    /// An explicit ISB path overrides automatic lookup. The game root is the ME1 folder containing BioGame.</summary>
    public static IReadOnlyList<ISACTListBankChunk> GetSamples(ExportEntry wave, string isbPath = null,
        string gameRoot = null, PackageCache cache = null)
    {
        var binary = ReadWave(wave);
        if (binary.RawData.Length > 0)
        {
            var bank = ISACTHelper.GetPairedBanks(binary.RawData).ISBBank
                ?? throw new InvalidDataException("The SoundNodeWave has no embedded sample bank.");
            return bank.GetAllBankChunks().OfType<ISACTListBankChunk>()
                .Where(item => item.ObjectType == "samp" && item.SampleData != null).ToArray();
        }

        var reference = wave.GetProperty<ObjectProperty>("BioStreamingData")?.ResolveToEntry(wave.FileRef);
        using var localCache = reference is ImportEntry && cache == null ? new PackageCache() : null;
        var streaming = reference switch
        {
            ExportEntry export => export,
            ImportEntry import => EntryImporter.ResolveImport(import, cache ?? localCache,
                gameRootOverride: gameRoot),
            _ => null
        };
        if (streaming?.ClassName != "BioSoundNodeWaveStreamingData")
            throw new InvalidDataException("The SoundNodeWave has no resolvable BioStreamingData reference.");
        var pair = streaming.GetBinaryData<BioSoundNodeWaveStreamingData>().BankPair;
        string name = wave.ObjectName.Instanced;
        string eventName = name[(name.IndexOf(':') + 1)..];
        var metadata = GetEventSamples(pair, eventName);
        string title = ISACTHelper.SampleBankTitle(pair.ISBBank);
        isbPath ??= FindSampleBank(title, wave.Game, wave.FileRef.FilePath, gameRoot);
        return ReadExternalSamples(metadata, title, isbPath);
    }

    /// <summary>Resolves event/queue links to sample metadata. Streaming banks contain offsets instead of payloads.</summary>
    public static IReadOnlyList<ISACTListBankChunk> GetEventSamples(ISACTBankPair pair, string name)
    {
        var index = pair.ICBBank.BankChunks.OfType<ContentIndexBankChunk>().SingleOrDefault()
            ?? throw new InvalidDataException("Missing ISACT content index.");
        var matches = index.IndexPages.SelectMany(p => p.IndexEntries)
            .Where(e => e.Title.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                e.ObjectType is "snde" or "sdqu" or "sdtl").ToList();
        if (matches.Count != 1)
            throw new InvalidDataException($"Expected one event or queue named '{name}', found {matches.Count}.");

        var samples = ISACTBankBuilder.IndexObjects(pair.ISBBank, "samp");
        var events = ISACTBankBuilder.IndexObjects(pair.ICBBank, "snde");
        var queues = ISACTBankBuilder.IndexObjects(pair.ICBBank, "sdqu");
        var timelines = ISACTBankBuilder.IndexObjects(pair.ICBBank, "sdtl");
        var result = new List<ISACTListBankChunk>();
        var active = new HashSet<(string, int)>();
        Visit(matches[0].ObjectType, checked((int)matches[0].ObjectIndex));
        return result;

        void Visit(string type, int id)
        {
            if (active.Count >= 64 || !active.Add((type, id)))
                throw new InvalidDataException("Circular or excessively nested ISACT references.");
            switch (type)
            {
                case "samp" when samples.TryGetValue(id, out var sample):
                    result.Add(sample);
                    break;
                case "snde" when events.TryGetValue(id, out var soundEvent):
                    foreach (var track in ISACTBankBuilder.GetTracks(soundEvent))
                        Visit("samp", (int)(track.BufferIndex & 0xffff));
                    break;
                case "sdqu" when queues.TryGetValue(id, out var queue):
                    foreach (var entry in ISACTBankBuilder.QueueEntries(queue))
                        Visit(entry.Type, entry.Index);
                    break;
                case "sdtl" when timelines.TryGetValue(id, out var timeline):
                    if (timeline.GetChunk("trck")?.RawData is not { } tracks || tracks.Length % 20 != 0)
                        throw new InvalidDataException("Invalid Sound Timeline track list.");
                    for (int pos = 0; pos < tracks.Length; pos += 20)
                    {
                        string kind = Encoding.ASCII.GetString(tracks, pos, 4);
                        int target = BinaryPrimitives.ReadInt32LittleEndian(tracks.AsSpan(pos + 4));
                        Visit(kind, kind == "samp" ? target & 0xffff : target);
                    }
                    break;
                default:
                    throw new InvalidDataException($"Missing or unsupported ISACT reference {type} {id}.");
            }
            active.Remove((type, id));
        }
    }

    /// <summary>Resolves the bank by its embedded title, including language suffixes and optional .isb extension.</summary>
    public static string FindSampleBank(string title, MEGame game = MEGame.LE1, string packagePath = null,
        string gameRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        if (title.IndexOfAny(['/', '\\', ':', '*', '?']) >= 0 || title.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("Invalid ISACT bank filename.");
        string name = title.EndsWith(".isb", StringComparison.OrdinalIgnoreCase) ? title : title + ".isb";
        string local = Path.GetDirectoryName(packagePath);
        if (!string.IsNullOrEmpty(local))
        {
            string nearby = Path.Combine(local, name);
            if (File.Exists(nearby)) return nearby;
            // Support unpacked DLC projects outside the installed game.
            for (var dir = new DirectoryInfo(local); dir != null; dir = dir.Parent)
            {
                if (!dir.Name.StartsWith("DLC_", StringComparison.OrdinalIgnoreCase)) continue;
                string content = Path.Combine(dir.FullName, "Content", name);
                if (File.Exists(content)) return content;
                break;
            }
        }

        gameRoot ??= MEDirectories.GetDefaultGamePath(game);
        if (Directory.Exists(gameRoot))
        {
            foreach (string dlc in MELoadedDLC.GetEnabledDLCFolders(game, gameRoot)
                         .OrderByDescending(path => MELoadedDLC.GetMountPriority(path, game)))
            {
                string candidate = Path.Combine(dlc, "Content", name);
                if (File.Exists(candidate)) return candidate;
            }
            if (game == MEGame.LE1)
            {
                string path = Path.Combine(LE1Directory.GetISACTPath(gameRoot), name);
                if (File.Exists(path)) return path;
            }
            // Original ME1 and localized installations can use other folder layouts.
            var files = Directory.EnumerateFiles(gameRoot, name, SearchOption.AllDirectories).Take(2).ToArray();
            if (files.Length == 1) return files[0];
            if (files.Length > 1) throw new IOException($"Multiple copies of {name} found. Specify the ISB path.");
        }
        throw new FileNotFoundException($"Could not locate {name}. Specify the ISB path.", name);
    }

    /// <summary>Verifies external sample identity, offsets and lengths before reading the requested payloads.</summary>
    public static IReadOnlyList<ISACTListBankChunk> ReadExternalSamples(
        IEnumerable<ISACTListBankChunk> metadata, string expectedTitle, string path)
    {
        using var stream = File.OpenRead(path);
        var bank = new ISACTBank(stream, deferSampleData: true);
        if (bank.BankType != ISACTBankType.ISB ||
            !Path.GetFileNameWithoutExtension(ISACTHelper.SampleBankTitle(bank)).Equals(
                Path.GetFileNameWithoutExtension(expectedTitle), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The selected ISB does not match '{expectedTitle}'.");
        var samples = ISACTBankBuilder.IndexObjects(bank, "samp");
        var result = new List<ISACTListBankChunk>();
        foreach (var item in metadata)
        {
            if (item.GetChunk("indx") is not IntBankChunk index || !samples.TryGetValue(index.Value, out var sample) ||
                !string.Equals(item.TitleInfo.Value, sample.TitleInfo.Value, StringComparison.OrdinalIgnoreCase) ||
                item.SampleOffset is not uint offset || sample.GetChunk("data") is not { } data ||
                data.ChunkDataStartOffset != offset || item.CompressionInfo.TotalSize != sample.CompressionInfo.TotalSize ||
                item.CompressionInfo.CurrentFormat != sample.CompressionInfo.CurrentFormat ||
                item.SampleInfo.ByteLength != sample.SampleInfo.ByteLength ||
                item.SampleInfo.SamplesPerSecond != sample.SampleInfo.SamplesPerSecond || item.ChannelCount != sample.ChannelCount)
                throw new InvalidDataException($"Stale streaming metadata for '{item.TitleInfo.Value}'. Refresh the package from the matching ISB.");

            if (data is DeferredSampleData deferred)
            {
                if (sample.CompressionInfo.CurrentFormat == CompressionInfoBankChunk.ISACTCompressionFormat.OGGVORBIS &&
                    (deferred.Length != sample.CompressionInfo.TotalSize || !deferred.HasOggHeader))
                    throw new InvalidDataException("Invalid external Vorbis data.");
                stream.Position = offset;
                var bytes = new byte[deferred.Length];
                stream.ReadExactly(bytes);
                sample.SubChunks[sample.SubChunks.IndexOf(data)] = new DataBankChunk
                {
                    ChunkName = "data", RawData = bytes, ChunkDataStartOffset = offset
                };
                sample.MapChildren();
            }
            result.Add(sample);
        }
        return result;
    }

    /// <summary>Updates the in-memory SoundNodeWave export. The caller controls package saving.</summary>
    public static void ReplaceEmbeddedSample(ExportEntry wave, int sampleIndex, string wavPath,
        float quality = 0.8f, string expectedSampleName = null, CancellationToken cancellationToken = default)
    {
        var binary = ReadWave(wave);
        if (binary.RawData.Length == 0)
            throw new InvalidDataException("This SoundNodeWave streams external audio. Replace the sample in its ISB.");
        var pair = ISACTHelper.GetPairedBanks(binary.RawData);
        if (!ISACTBankBuilder.IndexObjects(pair.ISBBank, "samp").TryGetValue(sampleIndex, out var sample) ||
            (expectedSampleName != null && !expectedSampleName.Equals(sample.TitleInfo.Value, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The selected sample changed. Reload the SoundNodeWave.");
        ISACTBankBuilder.ReplaceSampleFromWave(sample, wavPath, quality, cancellationToken);
        binary.RawData = ISACTHelper.SerializePairedBanks(pair);
        cancellationToken.ThrowIfCancellationRequested();
        wave.WriteBinary(binary);
    }

    private static SoundNodeWave ReadWave(ExportEntry wave)
    {
        ArgumentNullException.ThrowIfNull(wave);
        if (!wave.Game.IsGame1() || wave.ClassName != "SoundNodeWave" || wave.IsDefaultObject)
            throw new ArgumentException("Expected a Game 1 SoundNodeWave export.", nameof(wave));
        return wave.GetBinaryData<SoundNodeWave>();
    }
}
