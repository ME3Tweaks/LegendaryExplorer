using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using LegendaryExplorerCore.Packages;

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

    private string Stage(string destination, bool isPackage = false)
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
