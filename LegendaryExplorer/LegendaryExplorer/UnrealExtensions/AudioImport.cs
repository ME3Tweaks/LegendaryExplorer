using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound;
using LegendaryExplorerCore.Sound.Wwise;
using NAudio.Vorbis;
using NAudio.Wave;

namespace LegendaryExplorer.UnrealExtensions;

/// <summary>Stages one file or folder for the WAV-based encoders. Dispose after encoding finishes.</summary>
internal sealed class AudioImport : IDisposable
{
    private static readonly string[] Extensions = [".wav", ".mp3", ".flac", ".m4a", ".aac", ".wma", ".ogg", ".aif", ".aiff"];
    private static readonly string Patterns = string.Join(";", Extensions.Select(ext => "*" + ext));
    internal static readonly string SourceFilter = $"Audio files ({Patterns})|{Patterns}";
    internal static readonly string WwiseFilter = $"Audio files ({Patterns};*.wem)|{Patterns};*.wem|Wwise WEM files (*.wem)|*.wem";

    private DirectoryInfo temp;
    private WaveStream preview;
    private string StagingFolder => (temp ??= Directory.CreateTempSubdirectory("LEX_Audio_")).FullName;
    public void Dispose()
    {
        preview?.Dispose();
        temp?.Delete(true);
    }

    internal static bool IsWem(string path) => Path.GetExtension(path).Equals(".wem", StringComparison.OrdinalIgnoreCase);

    private enum OggKind { Other, Wwise, Opus }

    internal static bool IsWwiseOgg(string path) => IdentifyOgg(path) == OggKind.Wwise;

    // Original ME3 uses the .ogg extension for RIFF media. Standard Ogg can also contain Opus.
    private static OggKind IdentifyOgg(string path)
    {
        if (!Path.GetExtension(path).Equals(".ogg", StringComparison.OrdinalIgnoreCase)) return OggKind.Other;
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[27];
        int count = file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        if (WwiseMedia.IsRiff(header[..count])) return OggKind.Wwise;
        if (count == header.Length && header.StartsWith("OggS"u8))
        {
            file.Position += header[26]; // Skip the page's segment table to reach the first packet.
            if (file.ReadAtLeast(header[..8], 8, throwOnEndOfStream: false) == 8 && header.StartsWith("OpusHead"u8))
                return OggKind.Opus;
        }
        return OggKind.Other;
    }

    internal static async Task<byte[]> LoadWemAsync(MEGame game, string path, int rate)
    {
        byte[] media = IsWem(path)
            ? await File.ReadAllBytesAsync(path).ConfigureAwait(false)
            : await EncodeWwiseAsync(WwisePackageSync.MediaGame(game), path, rate).ConfigureAwait(false);
        return WwisePackageSync.PrepareMedia(game, media);
    }

    internal static async Task<byte[]> EncodeWwiseAsync(MEGame game, string path, int rate, string cliPath = null)
    {
        using var import = new AudioImport();
        string wave = await import.PrepareFileAsync(path).ConfigureAwait(false);
        return await WwiseConversion.EncodeAsync(game, cliPath, wave, rate).ConfigureAwait(false);
    }

    internal static async Task<string> ConvertFolderAsync(MEGame game, string folder, int rate, string cliPath = null)
    {
        using var import = new AudioImport();
        string waves = await Task.Run(() => import.PrepareFolder(folder)).ConfigureAwait(false);
        return await WwiseConversion.ConvertAsync(game, cliPath, waves, rate, Path.Combine(folder, "Converted"))
            .ConfigureAwait(false);
    }

    internal Task<string> PrepareFileAsync(string path) =>
        IsWave(path) ? Task.FromResult(path) : Task.Run(() => Decode(path, default));

    // Keep long tracks on disk. This import owns the reader and any decoded WAV until disposed.
    internal WaveStream OpenPreview(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string wave = path;
        if (IsWem(path))
        {
            wave = Path.Combine(StagingFolder, "preview.wav");
            WwiseAudio.ExportWave(File.ReadAllBytes(path), wave);
        }
        else if (!IsWave(path))
        {
            wave = Decode(path, token);
        }
        token.ThrowIfCancellationRequested();
        preview = new WaveFileReader(wave);
        // Validate the WAV data chunk before any conversion. Media Foundation estimates length from duration.
        if (preview.Length == 0 || preview.TotalTime <= TimeSpan.Zero || preview.Length % preview.BlockAlign != 0)
            throw new InvalidDataException("Expected complete audio frames.");
        if (preview.WaveFormat.Encoding == WaveFormatEncoding.Extensible)
        {
            // WaveFileReader exposes the extended header as opaque data that ToSampleProvider can't use.
            preview.Dispose();
            preview = new MediaFoundationReader(wave);
        }
        return preview;
    }

    private static bool IsWave(string path) => Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase);

    internal string PrepareFolder(string folder, CancellationToken token = default)
    {
        // Both WwiseCLI and the ISACT builder require a single directory of WAVs.
        var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Directory.EnumerateFiles(folder))
        {
            token.ThrowIfCancellationRequested();
            if (!Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) || IdentifyOgg(path) != OggKind.Other) continue;
            string name = Path.GetFileNameWithoutExtension(path);
            if (!sources.TryAdd(name, path))
                throw new InvalidDataException($"Rename one of '{Path.GetFileName(sources[name])}' and '{Path.GetFileName(path)}'. Both produce the same output name.");
        }
        if (sources.Count == 0) throw new InvalidDataException($"No supported source audio files found in {folder}.");
        if (sources.Values.All(IsWave)) return folder;

        foreach (string path in sources.Values)
        {
            token.ThrowIfCancellationRequested();
            if (IsWave(path)) File.Copy(path, Path.Combine(StagingFolder, Path.GetFileName(path)));
            else Decode(path, token);
        }
        return StagingFolder;
    }

    private string Decode(string path, CancellationToken token)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (!Extensions.Contains(extension))
            throw new NotSupportedException($"Unsupported audio file '{Path.GetFileName(path)}'.");
        switch (IdentifyOgg(path))
        {
            case OggKind.Wwise:
                throw new InvalidDataException($"'{Path.GetFileName(path)}' is Wwise media. Use the Wwise encoded audio import for original ME3.");
            case OggKind.Opus:
                throw new NotSupportedException($"'{Path.GetFileName(path)}' contains Opus audio. Select Ogg Vorbis or PCM WAV.");
        }

        string wave = Path.Combine(StagingFolder, Path.ChangeExtension(Path.GetFileName(path), ".wav"));
        try
        {
            using var input = extension is ".ogg" or ".aif" or ".aiff" ? File.OpenRead(path) : null;
            using WaveStream reader = extension switch
            {
                ".ogg" => new VorbisWaveReader(input),
                ".aif" or ".aiff" => new AiffReader(input),
                _ => new MediaFoundationReader(path)
            };
            if (reader is VorbisWaveReader && reader.WaveFormat.Channels == 6)
            {
                // The bundled NVorbis version distorts coupled 5.1 streams. vgmstream also restores WAV speaker order.
                input.Position = 0;
                AudioTools.DecodeOggToWave(input, wave);
                return wave;
            }
            IWaveProvider pcm = reader.WaveFormat is { Encoding: WaveFormatEncoding.Pcm, BitsPerSample: 16 }
                ? reader : reader.ToSampleProvider().ToWaveProvider16();
            using var writer = new WaveFileWriter(wave, pcm.WaveFormat);
            byte[] buffer = new byte[4096 * pcm.WaveFormat.BlockAlign];
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int count = pcm.Read(buffer, 0, buffer.Length);
                if (count == 0) break;
                if (count % pcm.WaveFormat.BlockAlign != 0) throw new InvalidDataException("Incomplete audio frame.");
                writer.Write(buffer, 0, count);
            }
            if (writer.Length == 0) throw new InvalidDataException("No audio samples found.");
            return wave;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string reason = ex is COMException or DllNotFoundException or TypeInitializationException
                ? "Windows could not decode the audio. Check the codec and Media Feature Pack, or use a PCM WAV."
                : ex.Message;
            throw new InvalidDataException($"Cannot convert '{Path.GetFileName(path)}'. {reason}", ex);
        }
    }

    /// <summary>Corrects two NAudio errors: it reads the chunk's pad byte as audio and leaves 8-bit samples signed.</summary>
    private sealed class AiffReader(Stream input) : AiffFileReader(input)
    {
        public override int Read(byte[] array, int offset, int count)
        {
            long wholeFrames = (Length - Position) / BlockAlign * BlockAlign;
            count = base.Read(array, offset, (int)Math.Min(count, wholeFrames));
            if (WaveFormat.BitsPerSample == 8)
                foreach (ref byte sample in array.AsSpan(offset, count)) sample ^= 0x80;
            return count;
        }
    }
}
