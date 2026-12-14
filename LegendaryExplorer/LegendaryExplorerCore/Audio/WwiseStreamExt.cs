using System.IO;
using LegendaryExplorerCore.Audio;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Sound.Wwise;

// Do not change namespace, its partial class
namespace LegendaryExplorerCore.Unreal.BinaryConverters
{
    public partial class WwiseStream
    {
        // Non binary addition to class
        // Is this correct?
        public bool IsPCCStored => Filename == null;

        public string GetPathToAFC(string forcedFilename = null)
        {
            //Check if pcc-stored
            if (IsPCCStored)
            {
                return null; //it's pcc stored. we will return null for this case since we already coded for "".
            }
            return FindAfc(Export.FileRef, forcedFilename ?? Filename, searchGame: forcedFilename == null);
        }

        /// <summary>
        /// Finds <paramref name="afcName"/>.afc beside the package, then in its top-level cooked folder, then
        /// (with <paramref name="searchGame"/>) among the game's loaded files. Returns "" when it isn't found.
        /// </summary>
        public static string FindAfc(Packages.IMEPackage package, string afcName, bool searchGame = true)
        {
            var afcFilename = afcName + ".afc";

            //Look in current directory first
            string path = Path.Combine(Path.GetDirectoryName(package.FilePath), afcFilename);
            if (File.Exists(path))
            {
                return path; //in current directory of this pcc file
            }

            var cooked = package.Game is Packages.MEGame.ME2 ? "CookedPC" : "CookedPCConsole";
            //Look in top level CookedPCConsole folder next
            if(path.Contains(cooked))
            {
                path = path.Split(cooked)[0];
                path = Path.Combine(path, cooked, afcFilename);
                if (File.Exists(path)) return path;
            }

            if (!searchGame) return "";
            var gameFiles = MELoadedFiles.GetFilesLoadedInGame(package.Game, includeAFCs: true);
            gameFiles.TryGetValue(afcFilename, out string afcPath);
            return afcPath ?? "";
        }

        public AudioInfo GetAudioInfo()
        {
            if (IsPCCStored)
                return EmbeddedData is { Length: > 0 } ? WwiseMedia.GetAudioInfo(EmbeddedData) : null;

            if (DataOffset < 0 || DataSize <= 0) return null;
            using var stream = ExternalFileHelper.ReadExternalData(GetPathToAFC(), DataOffset, DataSize);
            return stream == null ? null : GetAudioInfo(stream);
        }

        /// <summary>
        /// Parses audio info from an already-open stream of this WwiseStream's raw WEM/RIFF data,
        /// bypassing the normal AFC auto-discovery in <see cref="GetPathToAFC"/> - useful when the
        /// caller already resolved/read the data itself (e.g. via an explicit AFC path override).
        /// </summary>
        public AudioInfo GetAudioInfo(Stream dataStream) => WwiseMedia.GetAudioInfo(dataStream);
    }
}
