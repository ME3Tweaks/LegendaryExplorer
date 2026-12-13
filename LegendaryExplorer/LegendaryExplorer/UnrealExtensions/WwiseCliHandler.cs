using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using LegendaryExplorer.Dialogs;
using LegendaryExplorer.GameInterop;
using LegendaryExplorerCore.Packages;
using LegendaryExplorer.Misc.AppSettings;
using LegendaryExplorerCore.Audio;

namespace LegendaryExplorer.UnrealExtensions
{
    public static class WwiseCliHandler
    {
        public static string GetWwiseCliPath(MEGame game) => game switch
        {
            MEGame.ME3 => Settings.Wwise_3773Path,
            MEGame.LE2 => Settings.Wwise_7110Path,
            MEGame.LE3 => Settings.Wwise_7110Path,
            _ => throw new NotImplementedException($"Wwise CLI path unavailable for {game}")
        };

        public static string GetWwiseGUIPath(MEGame game) => game switch
        {
            MEGame.ME3 => Path.Combine(Directory.GetParent(Settings.Wwise_3773Path).FullName, "Wwise.exe"),
            MEGame.LE2 => Path.Combine(Directory.GetParent(Settings.Wwise_7110Path).FullName, "Wwise.exe"),
            MEGame.LE3 => Path.Combine(Directory.GetParent(Settings.Wwise_7110Path).FullName, "Wwise.exe"),
            _ => throw new NotImplementedException($"Wwise GUI path unavailable for {game}")
        };

        /// <summary>Only original ME3 needs a Wwise installation to convert WAV input.</summary>
        public static bool TryGetEncoderPath(MEGame game, out string cliPath)
        {
            cliPath = null;
            if (game is MEGame.LE2 or MEGame.LE3) return true;
            if (game != MEGame.ME3 || !CheckWwisePathForGame(game)) return false;
            cliPath = GetWwiseCliPath(game);
            return true;
        }

        /// <summary>
        /// Checks the Wwise path from settings for the selected game, and shows the WwisePathDialog if it is incorrect
        /// </summary>
        /// <param name="game">Game to check path for</param>
        /// <returns>True if the Wwise path is correctly set</returns>
        public static bool CheckWwisePathForGame(MEGame game)
        {
            var path = WwiseCliHandler.GetWwiseCliPath(game);
            if (string.IsNullOrEmpty(path) || !WwiseVersions.IsCorrectWwiseVersion(game, path))
            {
                SetWwisePathDialog swpd = new();
                swpd.ShowDialog();
                return swpd.PathCorrect;
            }
            return true;
        }

        /// <summary>
        /// Returns true if the specified WwiseCLI paths are of the correct version,
        /// Shows a dialog box if they are not
        /// </summary>
        /// <param name="Wwise7110">Optional: path to WwiseCLI v7110</param>
        /// <param name="Wwise3773">Optional: path to WwiseCLI v3773</param>
        /// <returns>True if all installed versions are correct</returns>
        public static bool EnsureWwiseVersions(string Wwise7110 = "", string Wwise3773 = "")
        {
            var result3773 = CheckWwiseCLIVersion(Wwise3773, MEGame.ME3);
            if (result3773 is false) return false;

            var result7110 = CheckWwiseCLIVersion(Wwise7110, MEGame.LE3);
            if (result7110 is false) return false;

            return true;

            bool CheckWwiseCLIVersion(string path, MEGame game)
            {
                // Return true if file does not exist - we want to continue if user does not have Wwise installed
                if (File.Exists(path))
                {
                    var wwiseVersion = WwiseVersions.WwiseVersion(game);
                    var wwiseFullVersion = WwiseVersions.WwiseFullVersion(game);

                    var fileInfo = new FileInfo(path);
                    var versionInfo = FileVersionInfo.GetVersionInfo(path);
                    string version = versionInfo.ProductVersion;
                    if (!fileInfo.Name.Equals("WwiseCLI.exe", StringComparison.CurrentCultureIgnoreCase))
                    {
                        MessageBox.Show($"The selected executable is not WwiseCLI.exe. \nPlease select WwiseCLI.exe build {wwiseVersion} to use this feature.");
                        return false;
                    }

                    if (version != wwiseFullVersion)
                    {
                        //wrong version
                        MessageBox.Show($"WwiseCLI.exe found, but it's the wrong version: {version}" +
                                        $".\nInstall Wwise Build {wwiseVersion} 64bit to use this feature.");
                        return false;
                    }
                }
                return true;
            }
        }

        /// <summary>
        /// LE ONLY - Generates a new WwiseProject with 7110 Wwise at the specified path
        /// </summary>
        /// <param name="projectDir"></param>
        public static string CreateNewProject(string projectDir)
        {
            InteropModInstaller.DeleteFilesAndFoldersRecursively(projectDir);

            var wwiseCLIPath = GetWwiseCliPath(MEGame.LE3);
            var projFile = Path.GetFileNameWithoutExtension(projectDir) + ".wproj";
            var projPath = Path.Combine(projectDir, projFile);
            Process process = new Process
            {
                StartInfo =
                {
                    FileName = wwiseCLIPath,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    Arguments = $"\"{projPath}\" -CreateNewProject -Platform Windows",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true
                }
            };
            process.Start();
            process.WaitForExit();

            // Read output.

            return projPath;
        }

        public static void RunWwiseInAutomatedMode(MEGame game, string projectPath)
        {
            var wwiseGui = GetWwiseGUIPath(game);
            Process.Start(wwiseGui, $"\"{projectPath}\" -AutomationMode -SetTitleBarText \"Automated by Legendary Explorer\"");
        }
    }
}
