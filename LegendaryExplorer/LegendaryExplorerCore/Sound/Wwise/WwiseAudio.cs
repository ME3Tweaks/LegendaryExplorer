using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using ME3Tweaks.Wwiser.Model.Hierarchy;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>Extracts and edits Wwise media. Package edits are in memory, AFC appends are immediate.</summary>
public static class WwiseAudio
{
    public static bool SupportsReplacement(MEGame game) => game is MEGame.ME3 or MEGame.LE2 or MEGame.LE3;

    /// <summary>Reads a complete stream from the package or its AFC. An explicit path bypasses game file discovery.</summary>
    public static byte[] ReadRaw(this WwiseStream stream, string afcPath = null)
    {
        if (stream.IsPCCStored)
            return stream.EmbeddedData is { Length: > 0 } bytes ? bytes : throw new InvalidDataException("Empty embedded WwiseStream.");

        afcPath ??= stream.GetPathToAFC();
        if (string.IsNullOrEmpty(afcPath)) throw new FileNotFoundException($"Cannot locate {stream.Filename}.afc.");
        return ReadAfc(afcPath, stream.DataOffset, stream.DataSize);
    }

    public static byte[] ReadAfc(string path, int offset, int size)
    {
        using var file = File.OpenRead(path);
        if (offset < 0 || size <= 0 || (long)offset + size > file.Length)
            throw new InvalidDataException($"Invalid audio range in {path} at {offset} (size {size}).");
        file.Position = offset;
        var bytes = new byte[size];
        file.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>Decodes a stream, bank entry or AFC recording to PCM WAV positioned at the beginning.</summary>
    public static MemoryStream DecodeWave(byte[] media) => AudioTools.Decode(".wem", WwiseMedia.ForPlayback(media));

    public static void ExportWave(byte[] media, string destination) =>
        AudioTools.Decode(".wem", file => file.Write(WwiseMedia.ForPlayback(media)), path => File.Copy(path, destination, true));

    /// <summary>Exports Wwise Vorbis as Ogg. 5.1 requires re-encoding to change speaker order.</summary>
    public static MemoryStream DecodeOgg(byte[] media, MEGame game)
    {
        if (game is not (MEGame.ME2 or MEGame.ME3 or MEGame.LE2 or MEGame.LE3))
            throw new ArgumentException("Select the source game for Vorbis codebooks.", nameof(game));
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Bundled ww2ogg requires Windows.");
        var info = WwiseMedia.GetAudioInfo(media);
        if (info?.CodecID != 0xFFFF)
            throw new InvalidDataException("Expected Wwise Vorbis audio.");
        if (info.Channels == 6)
        {
            // A packet remux cannot change the speaker order. Read the decoded WAV in
            // blocks so long music tracks do not require a second full PCM copy in memory.
            byte[] encoded = null;
            AudioTools.Decode(".wem", file => file.Write(WwiseMedia.ForPlayback(media)), path =>
            {
                var wave = WaveSource.Open(path, normalize: false, allowSurround: true);
                if (wave.Channels != 6 || wave.Rate != info.SampleRate)
                    throw new InvalidDataException("Unexpected decoded Wwise surround format.");
                using var pcm = File.OpenRead(path);
                pcm.Position = wave.Offset;
                encoded = VorbisCodec.Encode(pcm.ReadExactly, wave.Length, wave.Channels, wave.Rate, 0.8f, default);
            });
            return new MemoryStream(encoded, writable: false);
        }
        var temp = Directory.CreateTempSubdirectory("LEX_Ogg_");
        try
        {
            string input = Path.Combine(temp.FullName, "sample.wem");
            File.WriteAllBytes(input, WwiseMedia.ForPlayback(media));
            var start = new ProcessStartInfo(AudioTools.PathTo("Wwise", "ww2ogg.exe"))
            {
                WorkingDirectory = temp.FullName
            };
            if (game == MEGame.ME2)
                start.ArgumentList.Add("--full-setup");
            else
            {
                start.ArgumentList.Add("--pcb");
                start.ArgumentList.Add(AudioTools.PathTo("Wwise", game == MEGame.ME3
                    ? "packed_codebooks.bin" : "packed_codebooks_aoTuV_603.bin"));
            }
            start.ArgumentList.Add("--stdout");
            start.ArgumentList.Add(input);
            var output = new MemoryStream();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            AudioTools.RunAsync(start, output, timeout.Token).GetAwaiter().GetResult();
            if (!output.GetBuffer().AsSpan(0, (int)output.Length).StartsWith("OggS"u8))
                throw new InvalidDataException("ww2ogg did not produce an Ogg stream.");
            // A bank prefetch declares the duration of the full recording, not the available packets.
            uint frames = WwiseMedia.IsPreload(media) ? 0 : info.SampleCount;
            VorbisCodec.RestoreOggTiming(output, frames);
            return output;
        }
        finally
        {
            temp.Delete(true);
        }
    }

    /// <summary>
    /// Replaces encoded audio, preserving embedded vs external storage. For external streams, omit destinationAfc
    /// to append to the resolved source, pass a new name for a local AFC, or supply an explicit .afc path.
    /// </summary>
    public static void ReplaceStream(ExportEntry export, byte[] encoded, string destinationAfc = null,
        bool updateReferencedEvents = false)
    {
        if (export.ClassName != "WwiseStream" || export.IsDefaultObject)
            throw new ArgumentException("Expected a WwiseStream export.", nameof(export));
        WwisePackageSync.GuardStandaloneStreamEdit(export);
        ReplaceUnpairedStream(export, encoded, destinationAfc, updateReferencedEvents);
    }

    private static void ReplaceUnpairedStream(ExportEntry export, byte[] encoded, string destinationAfc, bool updateReferencedEvents)
    {
        byte[] media = WwiseMedia.PrepareReplacement(export.Game, encoded, out var info);
        var stream = export.GetBinaryData<WwiseStream>();
        float duration = (float)info.GetLength().TotalMilliseconds;
        if (updateReferencedEvents && export.Game.IsGame3() && duration <= 0)
            throw new InvalidDataException("Cannot determine the replacement duration.");

        byte[] before = export.Data;
        try
        {
            if (stream.IsPCCStored)
            {
                stream.EmbeddedData = media;
                export.WriteBinary(stream);
                if (updateReferencedEvents) WwiseHelper.UpdateReferencedWwiseEventLengths(export, duration);
                return;
            }

            string path = ResolveDestination(stream, destinationAfc);
            // An empty local namesake would shadow the entire shared AFC, including
            // recordings whose exports still point at their original byte ranges.
            if (!File.Exists(path) && string.Equals(Path.GetFileNameWithoutExtension(path), stream.Filename,
                    StringComparison.OrdinalIgnoreCase))
            {
                string source = stream.GetPathToAFC();
                if (!string.IsNullOrEmpty(source))
                    CopySharedAfc(source, path, media.Length);
            }
            using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            if (file.Length + media.Length > int.MaxValue)
                throw new IOException("WwiseStream AFC offsets are limited to 2 GB.");
            int offset = (int)file.Length;
            file.Position = offset;
            try
            {
                file.Write(media);
                file.Flush();
                SetAfcReference(export, stream, Path.GetFileNameWithoutExtension(path), offset, media.Length);
                if (updateReferencedEvents) WwiseHelper.UpdateReferencedWwiseEventLengths(export, duration);
            }
            catch
            {
                file.SetLength(offset);
                throw;
            }
        }
        catch
        {
            export.Data = before;
            throw;
        }
    }

    internal static void CopySharedAfc(string source, string destination, int appendSize)
    {
        using var input = File.OpenRead(source);
        if (input.Length + appendSize > int.MaxValue)
            throw new IOException("WwiseStream AFC offsets are limited to 2 GB.");

        // Publish only a complete copy so a failed copy cannot hide the source.
        string temp = destination + "." + Guid.NewGuid() + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                input.CopyTo(output);
            File.Move(temp, destination);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>
    /// Matches instanced stream names to WEMs and keeps external writes beside the package. Returns the names of
    /// matching streams that were skipped because a bank holds a prefetch of them.
    /// </summary>
    public static List<string> ReplaceStreamsFromFolder(IMEPackage package, string folder)
    {
        if (!SupportsReplacement(package.Game))
            throw new NotSupportedException($"Wwise replacement is not supported for {package.Game}.");
        var files = Directory.EnumerateFiles(folder, "*.wem")
            .ToDictionary(path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase);
        var prefetched = WwisePackageSync.PrefetchedStreamIds(package);
        var skipped = new List<string>();
        foreach (var export in package.Exports)
        {
            if (export.ClassName != "WwiseStream" || export.IsDefaultObject ||
                !files.TryGetValue(export.ObjectName.Instanced, out string file)) continue;
            if (prefetched.Contains(unchecked((uint)(export.GetProperty<IntProperty>("Id")?.Value ?? 0))))
            {
                skipped.Add(export.ObjectName.Instanced);
                continue;
            }

            string name = export.GetProperty<NameProperty>("Filename")?.Value.Instanced;
            string destination = null;
            if (name != null)
            {
                if (string.IsNullOrWhiteSpace(name) || Path.GetFileName(name) != name)
                    throw new InvalidDataException($"Invalid AFC name for {export.InstancedFullPath}.");
                destination = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(package.FilePath)), name + ".afc");
            }
            ReplaceUnpairedStream(export, File.ReadAllBytes(file), destination, updateReferencedEvents: false);
        }
        return skipped;
    }

    private static string ResolveDestination(WwiseStream stream, string destination)
    {
        if (string.IsNullOrEmpty(destination))
        {
            string source = stream.GetPathToAFC();
            if (string.IsNullOrEmpty(source))
                throw new FileNotFoundException($"Cannot locate {stream.Filename}.afc. Supply a destination AFC.");
            return source;
        }
        if (!destination.EndsWith(".afc", StringComparison.OrdinalIgnoreCase)) destination += ".afc";
        string name = Path.GetFileNameWithoutExtension(destination);
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Invalid AFC name.", nameof(destination));
        if (!string.IsNullOrEmpty(Path.GetDirectoryName(destination))) return Path.GetFullPath(destination);
        string local = stream.GetPathToAFC(name);
        return string.IsNullOrEmpty(local)
            ? Path.Combine(Path.GetDirectoryName(stream.Export.FileRef.FilePath), destination)
            : local;
    }

    internal static void SetAfcReference(ExportEntry export, WwiseStream stream, string name, int offset, int size)
    {
        bool sameFile = stream.Filename == name;
        stream.Filename = name;
        stream.EmbeddedData = null;
        stream.DataOffset = offset;
        stream.DataSize = size;
        if (sameFile)
            export.WriteBinary(stream); // Preserve the original numbered FName.
        else
            export.WritePropertyAndBinary(new NameProperty(name, "Filename"), stream);
    }

    /// <summary>Replaces one embedded WEM by ID while retaining the order and original bytes of other entries.</summary>
    public static WwiseBank ReplaceEmbedded(ExportEntry export, uint mediaId, byte[] encoded)
    {
        var bank = GetEditableBank(export);
        byte[] media = WwiseMedia.PrepareReplacement(export.Game, encoded, out _);
        var files = bank.Bank.EmbeddedFiles;
        if (files.Count(file => file.Id == mediaId) != 1)
            throw new InvalidDataException($"Expected exactly one embedded WEM with ID 0x{mediaId:X8}.");
        // Only LE2/LE3 can write the stream and its prefetch together, so ME3 keeps replacing the bank's bytes directly.
        if (WwisePackageSync.IsSupportedGame(export.Game))
            WwiseBankOperations.AddOrReplaceEmbeddedWem(bank.Bank, mediaId, media);
        else
            WwiseBankOperations.StoreMedia(bank.Bank, mediaId, media);
        export.WriteBinary(bank);
        return bank;
    }

    /// <summary>Commits an ordered set of HIRC objects without replacing the current embedded media.</summary>
    public static WwiseBank ReplaceHierarchy(ExportEntry export, IEnumerable<HircItemContainer> objects)
    {
        var bank = GetEditableBank(export);
        if (bank.Bank.HIRC == null)
            throw new InvalidDataException("The soundbank has no hierarchy.");
        bank.Bank.HIRC.Items = objects.ToList();
        export.WriteBinary(bank);
        return bank;
    }

    private static WwiseBank GetEditableBank(ExportEntry export)
    {
        if (export.ClassName != "WwiseBank" || export.IsDefaultObject)
            throw new ArgumentException("Expected a WwiseBank export.", nameof(export));
        var bank = export.GetBinaryData<WwiseBank>();
        if (bank.Bank == null)
            throw new InvalidDataException("The soundbank is empty.");
        if (bank.IsLegacyLE2(export.Game))
            throw new NotSupportedException("Legacy LE2 soundbanks (version 38) are read-only.");
        return bank;
    }
}
