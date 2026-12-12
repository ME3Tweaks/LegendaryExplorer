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

/// <summary>Encodes WAV files with an explicitly supplied game-compatible WwiseCLI installation.</summary>
public static class WwiseConversion
{
    /// <summary>Returns WwiseCLI's encoded file bytes without creating output beside the source WAV.</summary>
    public static Task<byte[]> EncodeAsync(MEGame game, string cliPath, string wavePath, int sampleRate,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(wavePath)) throw new FileNotFoundException("WAV not found.", wavePath);
        return ConvertAsync(game, cliPath, [Path.GetFullPath(wavePath)], sampleRate,
            outputs => File.ReadAllBytes(outputs[0]), cancellationToken);
    }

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
        if (!WwiseVersions.IsCorrectWwiseVersion(game, cliPath))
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
            string template = AudioTools.PathTo("Wwise", $"WwiseTemplateProjectV{WwiseVersions.WwiseVersion(game)}.zip");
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

            string extension = game == MEGame.ME3 ? ".ogg" : ".wem";
            var outputs = inputs.Select(file => Path.Combine(project, "OutputFiles",
                Path.ChangeExtension(Path.GetFileName(file), extension))).ToArray();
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
