using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>Extracts and edits Wwise media. Package edits are in memory, AFC appends are immediate.</summary>
public static class WwiseAudio
{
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

    /// <summary>Repackages Wwise Vorbis as a standard Ogg stream using the game's codebooks.</summary>
    public static MemoryStream DecodeOgg(byte[] media, MEGame game)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Bundled ww2ogg requires Windows.");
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
            output.Position = 0;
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
        stream.Filename = name;
        stream.EmbeddedData = null;
        stream.DataOffset = offset;
        stream.DataSize = size;
        export.WritePropertyAndBinary(new NameProperty(name, "Filename"), stream);
    }

    /// <summary>Replaces one embedded WEM by ID while retaining the order and original bytes of other entries.</summary>
    public static WwiseBankParsed ReplaceEmbedded(ExportEntry export, uint mediaId, byte[] encoded)
    {
        if (export.ClassName != "WwiseBank" || export.IsDefaultObject)
            throw new ArgumentException("Expected a WwiseBank export.", nameof(export));
        byte[] media = WwiseMedia.PrepareReplacement(export.Game, encoded, out _);
        var bank = export.GetBinaryData<WwiseBankParsed>();
        if (bank.EmbeddedFiles.Count(pair => pair.Key == mediaId) != 1)
            throw new InvalidDataException($"Expected exactly one embedded WEM with ID 0x{mediaId:X8}.");
        bank.EmbeddedFiles = new(bank.EmbeddedFiles.Select(pair => pair.Key == mediaId
            ? new KeyValuePair<uint, byte[]>(mediaId, media) : pair));
        return WriteBank(export, bank);
    }

    /// <summary>Commits an ordered set of HIRC objects without replacing the current embedded media.</summary>
    public static WwiseBankParsed ReplaceHierarchy(ExportEntry export, IEnumerable<WwiseBankParsed.HIRCObject> objects)
    {
        if (export.ClassName != "WwiseBank" || export.IsDefaultObject)
            throw new ArgumentException("Expected a WwiseBank export.", nameof(export));
        var bank = export.GetBinaryData<WwiseBankParsed>();
        bank.HIRCObjects = new(objects.Select(obj => KeyValuePair.Create(obj.ID, obj)));
        return WriteBank(export, bank);
    }

    private static WwiseBankParsed WriteBank(ExportEntry export, WwiseBankParsed bank)
    {
        export.WriteBinary(bank);
        bank.BnkFile = export.GetBinaryData<WwiseBank>().BnkFile;
        return bank;
    }
}
