using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorerCore.Sound.ISACT;

/// <summary>
/// Stages related audio files beside their destinations so each rename stays on one volume.
/// If a later rename fails, restore the files already published in reverse order.
/// </summary>
public sealed class ISACTBankOutput : IDisposable
{
    private sealed record Output(string Destination, string Staged, string Backup, bool IsPackage);
    private readonly List<Output> files = new();
    private static readonly Lock PublishLock = new();
    private readonly Dictionary<string, (long Length, DateTime LastWrite)> inputs = new(StringComparer.OrdinalIgnoreCase);

    // Staging can take minutes. Reject stale snapshots if another operation finished in the meantime.
    public void TrackInput(string path)
    {
        var file = new FileInfo(path);
        inputs.TryAdd(file.FullName, (file.Length, file.LastWriteTimeUtc));
    }

    internal string Stage(string destination, bool isPackage = false)
    {
        destination = Path.GetFullPath(destination);
        if (files.Exists(file => StringComparer.OrdinalIgnoreCase.Equals(file.Destination, destination)))
            throw new IOException($"Duplicate output destination: {destination}");

        string directory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(directory);
        string staged = Path.Combine(directory, $".LEX_ISACT_{Guid.NewGuid():N}.tmp");
        files.Add(new Output(destination, staged, staged + ".bak", isPackage));
        return staged;
    }

    internal string AddBank(ISACTBank bank, string destination)
    {
        string path = Stage(destination);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        bank.Write(stream);
        return path;
    }

    public void AddFile(string source, string destination) => File.Copy(source, Stage(destination));

    public static void EnsurePackageClosed(string path)
    {
        if (MEPackageHandler.IsPackageInUse(path))
            throw new IOException($"Save and close the package in other tools before updating its audio: {path}");
    }

    /// <summary>Stage every selected copy of a shared bank's offsets in the same transaction.</summary>
    public void AddStreamingPackages(string isbPath, IEnumerable<string> packagePaths)
    {
        TrackInput(isbPath);
        var metadata = ISACTHelper.ReadSampleBankMetadata(isbPath);
        string title = ISACTHelper.SampleBankTitle(metadata);
        foreach (string path in packagePaths)
        {
            EnsurePackageClosed(path);
            TrackInput(path);
            using var package = MEPackageHandler.OpenMEPackage(path, forceLoadFromDisk: true);
            if (package.Game != MEGame.LE1)
                throw new InvalidDataException($"Expected an LE1 package: {path}");

            bool matched = false;
            foreach (var export in package.Exports)
            {
                if (export.IsDefaultObject || export.ClassName != "BioSoundNodeWaveStreamingData")
                    continue;
                var data = export.GetBinaryData<BioSoundNodeWaveStreamingData>();
                string embeddedTitle = ISACTHelper.SampleBankTitle(data.BankPair.ISBBank);
                if (!title.Equals(embeddedTitle, StringComparison.OrdinalIgnoreCase))
                    continue;
                ISACTHelper.RefreshStreamingDataSampleBank(export, data, metadata);
                matched = true;
            }
            if (!matched)
                throw new InvalidDataException($"Could not find a streaming-data export for '{title}' in {path}.");
            AddPackage(package);
        }
    }

    public void AddPackage(IMEPackage package)
    {
        EnsurePackageClosed(package.FilePath);
        // Save() reports some failures through a UI callback. Serialization and file I/O here must throw.
        using var bytes = package.SaveToStream(compress: true);
        using var stream = new FileStream(Stage(package.FilePath, true), FileMode.CreateNew, FileAccess.Write);
        bytes.WriteTo(stream);
    }

    public void Publish(CancellationToken cancellationToken = default)
    {
        lock (PublishLock)
        {
            foreach (var (path, version) in inputs)
            {
                var file = new FileInfo(path);
                if (!file.Exists || version != (file.Length, file.LastWriteTimeUtc))
                    throw new IOException($"The file changed during the operation. Reload it and try again: {path}");
            }

            foreach (var file in files)
            {
                if (file.IsPackage)
                    EnsurePackageClosed(file.Destination);
            }

            var published = new Stack<Output>(files.Count);
            try
            {
                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (File.Exists(file.Destination))
                        File.Replace(file.Staged, file.Destination, file.Backup);
                    else
                        File.Move(file.Staged, file.Destination);
                    published.Push(file);
                }
            }
            catch (Exception failure)
            {
                var errors = new List<Exception> { failure };
                foreach (var file in published)
                {
                    try
                    {
                        if (File.Exists(file.Backup))
                            File.Move(file.Backup, file.Destination, overwrite: true);
                        else
                            File.Delete(file.Destination);
                    }
                    catch (Exception rollbackError)
                    {
                        errors.Add(new IOException($"Could not restore {file.Destination}. Check backup {file.Backup}.", rollbackError));
                    }
                }
                if (errors.Count > 1)
                    throw new AggregateException("Could not restore all ISACT outputs.", errors);
                throw;
            }

            foreach (var file in published)
                TryDelete(file.Backup);
            files.Clear();
            inputs.Clear();
        }
    }

    public void Dispose()
    {
        // Keep backups if rollback itself failed.
        foreach (var file in files)
            TryDelete(file.Staged);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
