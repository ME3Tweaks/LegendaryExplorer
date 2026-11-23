using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Textures;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.Classes;

namespace LegendaryExplorer.Tools.MaterialEditor;

internal sealed class MaterialGraphTexturePreviews(IMEPackage destination, int thumbnailSize = 96) : IDisposable
{
    private readonly PackageCache packages = new("Material graph textures") { CacheMaxSize = 4 };
    //by file (null for an import, which is the same asset whichever file it's in), path and class, so that a thumbnail doesn't keep its package open
    private readonly Dictionary<(string File, string Path, string Class), Task<BitmapSource>> previews = new();
    //the thumbnails read from each of the destination's exports (a texture, or a cube's face): what a change to it makes stale (Forget)
    private readonly Dictionary<int, List<(string, string, string)>> readFrom = new();
    private Task<BitmapSource> pending = Task.FromResult<BitmapSource>(null);
    private volatile bool disposed;

    // Called on the editor thread. The queue limits disk reads and shares completed thumbnails across graph refreshes.
    public Task<BitmapSource> GetAsync(IEntry entry)
    {
        if (entry is ImportEntry import)
        {
            string path = import.InstancedFullPath;
            entry = (IEntry)(destination.FindExport(path, import.ClassName) ?? destination.Exports.FirstOrDefault(export =>
                export.ClassName == import.ClassName && export.MemoryFullPath.Equals(path, StringComparison.OrdinalIgnoreCase)))
                ?? destination.FindImport(path, import.ClassName) ?? entry;
        }
        var key = Key(entry);
        if (!previews.TryGetValue(key, out var task))
        {
            pending = task = pending.ContinueWith(_ => disposed ? null : Load(entry),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            previews.Add(key, task);
            if (entry is ExportEntry export && export.FileRef == destination)
            {
                ReadFrom(export.UIndex, key);
                if (export.ClassName == "TextureCube" && export.GetProperty<ObjectProperty>("FacePosX")?.Value is > 0 and var face) ReadFrom(face, key);
            }
        }
        return task;
    }

    private void ReadFrom(int uIndex, (string, string, string) key)
    {
        if (!readFrom.TryGetValue(uIndex, out var keys)) readFrom.Add(uIndex, keys = []);
        keys.Add(key);
    }

    /// <summary>
    /// Forgets the thumbnails read from the destination's exports <paramref name="uIndexes"/>, which changed, so each is read again when it's next asked
    /// for. Whether there were any
    /// </summary>
    public bool Forget(IEnumerable<int> uIndexes)
    {
        bool any = false;
        foreach (int uIndex in uIndexes)
        {
            if (!readFrom.Remove(uIndex, out var keys)) continue;
            foreach (var key in keys) any |= previews.Remove(key);
        }
        return any;
    }

    //(an export's by its path in its file, which only it has)
    private static (string, string, string) Key(IEntry entry) => entry is ExportEntry export
        ? (export.FileRef.FilePath?.ToLowerInvariant(), export.InstancedFullPath.ToLowerInvariant(), export.ClassName)
        : (null, entry.InstancedFullPath.ToLowerInvariant(), entry.ClassName);

    private BitmapSource Load(IEntry entry)
    {
        try
        {
            var export = Resolve(entry);
            if (export?.ClassName == "TextureCube")
                export = Resolve(export.FileRef.GetEntry(export.GetProperty<ObjectProperty>("FacePosX")?.Value ?? 0));
            if (export == null || !export.IsTexture()) return null;
            var texture = new Texture2D(export);
            var mips = texture.Mips.Where(mip => mip.storageType != StorageTypes.empty).ToArray();
            var mip = mips.FirstOrDefault(mip => mip.width <= thumbnailSize && mip.height <= thumbnailSize)
                      ?? mips.LastOrDefault();
            if (mip == null) return null;

            byte[] data = texture.GetImageBytesForMip(mip, export.Game, useLowerMipsIfTFCMissing: true, out mip);
            int width = mip.width;
            int height = mip.height;
            byte[] pixels = Image.convertRawToARGB(data, ref width, ref height, Image.getPixelFormatType(texture.TextureFormat));
            // Render RGB even when a sampled texture reserves alpha for unrelated material data.
            BitmapSource bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
            int longestSide = Math.Max(width, height);
            if (longestSide > thumbnailSize)
            {
                double scale = (double)thumbnailSize / longestSide;
                bitmap = new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
            }
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Material graph texture preview failed for {entry.InstancedFullPath}: {ex.Message}");
            return null;
        }
    }

    private ExportEntry Resolve(IEntry entry) => entry switch
    {
        ExportEntry export => export,
        ImportEntry import => EntryImporter.ResolveImport(import, packages, unsafeLoad: true,
            unsafeLoadDelegate: export => export.IsTexture() || export.ClassName == "TextureCube"),
        _ => null
    };

    public void Dispose()
    {
        disposed = true;
        previews.Clear();
        readFrom.Clear();
        _ = pending.ContinueWith(_ => packages.Dispose(), TaskScheduler.Default);
    }
}
