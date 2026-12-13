using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using LegendaryExplorerCore.Audio;
using LegendaryExplorerCore.Packages;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>Encodes WAV files using the bundled LE encoder or WwiseCLI for original ME3.</summary>
public static class WwiseConversion
{
    /// <summary>Encodes a mono or stereo WAV for LE2 or LE3 without an installed Wwise authoring tool.</summary>
    public static Task<byte[]> EncodeAsync(MEGame game, string wavePath, int sampleRate,
        CancellationToken cancellationToken = default) =>
        EncodeAsync(game, null, wavePath, sampleRate, cancellationToken);

    /// <summary>Encodes a WAV in memory. Only original ME3 uses cliPath.</summary>
    public static Task<byte[]> EncodeAsync(MEGame game, string cliPath, string wavePath, int sampleRate,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(wavePath)) throw new FileNotFoundException("WAV not found.", wavePath);
        if (game is MEGame.LE2 or MEGame.LE3)
            return Task.Run(() => WwiseVorbisEncoder.Encode(wavePath, sampleRate, cancellationToken), cancellationToken);
        return ConvertAsync(game, cliPath, [Path.GetFullPath(wavePath)], sampleRate,
            outputs => File.ReadAllBytes(outputs[0]), cancellationToken);
    }

    /// <summary>Converts a WAV or folder of WAVs to LE2/LE3 WEM files.</summary>
    public static Task<string> ConvertAsync(MEGame game, string fileOrFolder, int sampleRate,
        string outputDirectory = null, CancellationToken cancellationToken = default) =>
        ConvertAsync(game, null, fileOrFolder, sampleRate, outputDirectory, cancellationToken);

    /// <summary>Converts a WAV file or a folder of WAVs. Returns the output file or folder, respectively.</summary>
    public static Task<string> ConvertAsync(MEGame game, string cliPath, string fileOrFolder, int sampleRate,
        string outputDirectory = null, CancellationToken cancellationToken = default)
    {
        string path = Path.GetFullPath(fileOrFolder);
        bool folder = Directory.Exists(path);
        string[] inputs = folder ? Directory.GetFiles(path, "*.wav") : [path];
        if (inputs.Length == 0) throw new InvalidDataException("No WAV files to convert.");
        outputDirectory ??= Path.Combine(folder ? path : Path.GetDirectoryName(path), "Converted");
        return ConvertAsync(game, cliPath, inputs, sampleRate, outputs =>
        {
            Directory.CreateDirectory(outputDirectory);
            foreach (string output in outputs)
                File.Copy(output, Path.Combine(outputDirectory, Path.GetFileName(output)), true);
            return folder ? outputDirectory : Path.Combine(outputDirectory, Path.GetFileName(outputs[0]));
        }, cancellationToken);
    }

    private static async Task<T> ConvertAsync<T>(MEGame game, string cliPath, string[] inputs, int sampleRate,
        Func<string[], T> collect, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (game is not (MEGame.LE2 or MEGame.LE3 or MEGame.ME3))
            throw new NotSupportedException($"Wwise encoding is not supported for {game}.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        if (game == MEGame.ME3 && !WwiseVersions.IsCorrectWwiseVersion(game, cliPath))
            throw new ArgumentException($"Select WwiseCLI.exe version {WwiseVersions.WwiseFullVersion(game)}.", nameof(cliPath));
        foreach (string input in inputs)
        {
            if (!File.Exists(input)) throw new FileNotFoundException("WAV not found.", input);
            if (!Path.GetExtension(input).Equals(".wav", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Expected a WAV file: {input}");
        }

        var temp = Directory.CreateTempSubdirectory("LEX_Wwise_");
        try
        {
            if (game is MEGame.LE2 or MEGame.LE3)
            {
                // Stage the batch before publishing any output, including when a later WAV is invalid.
                return await Task.Run(() =>
                {
                    var files = new string[inputs.Length];
                    for (int i = 0; i < inputs.Length; i++)
                    {
                        files[i] = Path.Combine(temp.FullName, Path.ChangeExtension(Path.GetFileName(inputs[i]), ".wem"));
                        File.WriteAllBytes(files[i], WwiseVorbisEncoder.Encode(inputs[i], sampleRate, cancellationToken));
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    return collect(files);
                }, cancellationToken).ConfigureAwait(false);
            }

            string template = AudioTools.PathTo("Wwise", "WwiseTemplateProjectV3773.zip");
            ZipFile.ExtractToDirectory(template, temp.FullName);
            string project = Path.Combine(temp.FullName, "TemplateProject");
            var sources = new XElement("ExternalSourcesList", new XAttribute("SchemaVersion", 1),
                new XAttribute("Root", Path.GetDirectoryName(inputs[0])),
                inputs.Select(file => new XElement("Source", new XAttribute("Path", Path.GetFileName(file)),
                    new XAttribute("Conversion", "Vorbis"))));
            sources.Save(Path.Combine(project, "ExternalSources.wsources"));

            string settings = Path.Combine(project, "Conversion Settings", "Default Work Unit.wwu");
            var document = XDocument.Load(settings);
            var rate = document.Descendants("Property").Where(x => (string)x.Attribute("Name") == "SampleRate")
                .Descendants("Value").First(x => (string)x.Attribute("Platform") == "Windows");
            rate.Value = sampleRate.ToString(CultureInfo.InvariantCulture);
            document.Save(settings);
            await AudioTools.RunAsync(new ProcessStartInfo(Path.GetFullPath(cliPath))
            {
                WorkingDirectory = project,
                ArgumentList = { Path.Combine(project, "TemplateProject.wproj"), "-ConvertExternalSources", "Windows" }
            }, cancellationToken: cancellationToken).ConfigureAwait(false);

            var outputs = inputs.Select(file => Path.Combine(project, "OutputFiles",
                Path.ChangeExtension(Path.GetFileName(file), ".ogg"))).ToArray();
            foreach (string output in outputs)
                if (!File.Exists(output) || new FileInfo(output).Length == 0)
                    throw new InvalidDataException($"WwiseCLI did not produce {Path.GetFileName(output)}.");
            cancellationToken.ThrowIfCancellationRequested();
            return collect(outputs);
        }
        finally
        {
            temp.Delete(true);
        }
    }
}
