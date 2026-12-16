using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LegendaryExplorerCore.Sound;

/// <summary>Shared process and file handling for the bundled audio tools.</summary>
public static class AudioTools
{
    internal static string PathTo(string folder, string file)
    {
        string library = Path.GetDirectoryName(typeof(AudioTools).Assembly.Location);
        return Path.Combine(string.IsNullOrEmpty(library) ? AppContext.BaseDirectory : library, "exec", folder, file);
    }

    internal static async Task RunAsync(ProcessStartInfo start, Stream output = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(start.FileName)) throw new FileNotFoundException("Missing audio tool.", start.FileName);
        start.CreateNoWindow = true;
        start.UseShellExecute = false;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var process = Process.Start(start) ?? throw new IOException($"Could not start {start.FileName}.");
        var errors = process.StandardError.ReadToEndAsync();
        var log = output == null ? process.StandardOutput.ReadToEndAsync() : null;
        var copy = output == null ? Task.CompletedTask : process.StandardOutput.BaseStream.CopyToAsync(output);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            await Task.WhenAll(copy, errors, log ?? Task.CompletedTask).ConfigureAwait(false);
        }
        if (process.ExitCode != 0)
            throw new InvalidDataException($"{Path.GetFileName(start.FileName)} exited with {process.ExitCode}. {errors.Result} {log?.Result}");
    }

    /// <summary>Decodes a standard Ogg stream to a new PCM WAV in speaker order using bundled vgmstream.</summary>
    public static void DecodeOggToWave(Stream source, string destination) =>
        Decode(".ogg", file => source.CopyTo(file), path => File.Copy(path, destination));

    internal static MemoryStream Decode(string extension, byte[] input)
    {
        var wave = new MemoryStream();
        Decode(extension, file => file.Write(input), path =>
        {
            using var decoded = File.OpenRead(path);
            decoded.CopyTo(wave);
        });
        wave.Position = 0;
        return wave;
    }

    internal static void Decode(string extension, Action<Stream> writeInput, Action<string> readWave)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The bundled vgmstream decoder requires Windows.");
        var directory = Directory.CreateTempSubdirectory("LEX_Decode_");
        try
        {
            string input = "sample" + extension;
            using (var file = File.Create(Path.Combine(directory.FullName, input)))
                writeInput(file);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            RunAsync(new ProcessStartInfo(PathTo("vgmstream", "vgmstream.exe"))
            {
                WorkingDirectory = directory.FullName,
                ArgumentList = { "-i", "-o", "sample.wav", input }
            }, cancellationToken: timeout.Token).GetAwaiter().GetResult();
            string path = Path.Combine(directory.FullName, "sample.wav");
            if (!File.Exists(path) || new FileInfo(path).Length <= 44)
                throw new InvalidDataException("vgmstream did not produce a playable WAV.");
            readWave(path);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("vgmstream decoding timed out.");
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
