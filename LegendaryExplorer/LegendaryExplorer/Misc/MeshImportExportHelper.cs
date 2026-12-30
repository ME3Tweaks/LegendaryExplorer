using LegendaryExplorer.Dialogs;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.UserControls.ExportLoaderControls;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Microsoft.Win32;
using System;
using System.IO;
using System.Windows;

namespace LegendaryExplorer.Misc
{
    /// <summary>
    /// Unified mesh export flow shared by the mesh renderer and the package editor context menu: first lets
    /// the user pick the file type in a save dialog - GLB (default), glTF, PSKX, plus PSK for skeletal meshes -
    /// then asks about textures based on the chosen format. glTF stays a yes/no question since images embedded
    /// in glTF files can only be certain formats; PSK textures are sidecar files, so they offer an image format
    /// choice (png default, dds, tga, or none). Dispatches to the glTF or PSK exporter accordingly.
    /// </summary>
    public static class MeshImportExportHelper
    {
        public static bool CanExportMesh(IEntry entry) => entry != null && GltfHelper.CanExportMeshToGltf(entry);

        public static void ExportMeshToFile(WPFBase window, MeshRenderer busyFallback, IMEPackage package, ExportEntry export)
        {
            if (package == null || export == null)
            {
                return;
            }
            // window may be null: some hosts (e.g. the asset database) are not WPFBase windows, so the
            // caller's cast yields null. busyFallback (the mesh renderer hosting the button) then carries
            // the busy text, and dialogs simply run without an owner.
            // Same support matrix as both exporters: every game except UDK, originals and remasters alike
            if (package.Game == MEGame.UDK)
            {
                ShowError("The exporters do not support UDK files;");
                return;
            }
            bool isSkeletal = export.IsA("SkeletalMesh");
            var d = new SaveFileDialog
            {
                // GLB first so it is the default. PSK is the official (outdated) format, usable by old tools
                // like UDK; static meshes are PSKX-only since they always carry nonstandard extensions.
                Filter = isSkeletal ? "glTF binary|*.glb|glTF|*.gltf|PSKX|*.pskx|PSK|*.psk" : "glTF binary|*.glb|glTF|*.gltf|PSKX|*.pskx",
                FileName = export.ObjectNameString
            };
            if (d.ShowDialog(window) != true)
            {
                return;
            }
            string extension = Path.GetExtension(d.FileName);
            if (extension.Equals(".psk", StringComparison.OrdinalIgnoreCase) || extension.Equals(".pskx", StringComparison.OrdinalIgnoreCase))
            {
                // The broader mesh export types (components, actors, morph sets) have no PSK representation
                if (!PskPsaHelper.CanExportToPsk(export))
                {
                    ShowError("PSK export requires a SkeletalMesh or StaticMesh");
                    return;
                }
                // PSK textures are sidecar files, so the image format is the user's choice; png is the default
                var prompt = new DropdownPromptDialog("What image format should the material textures be exported in?",
                        "Textures", "Image format", ["png", "dds", "tga", "None"], window);
                prompt.Selection_Combobox.SelectedIndex = 0;
                prompt.ShowDialog();
                string imageFormat = prompt.DialogResult == true ? prompt.Response : "None";
                PskPsaHelper.ExportMeshToPskFiles(window, package, export, d.FileName, imageFormat != "None", imageFormat, busyFallback);
            }
            else
            {
                // Images embedded in glTF files can only be certain formats, so this stays a yes/no question
                var prompt = new DropdownPromptDialog("Include the mesh's material textures with the export?",
                        "Textures", "Include textures", ["Yes", "No"], window);
                // Including textures is the common case, so preselect the first option
                prompt.Selection_Combobox.SelectedIndex = 0;
                prompt.ShowDialog();
                bool includeTextures = prompt.DialogResult == true && prompt.Response == "Yes";
                GltfHelper.ExportMeshToGltfFile(window, export, d.FileName,
                    includeTextures ? GLTF.MaterialExportLevel.Basic : GLTF.MaterialExportLevel.NameOnly, busyFallback);
            }
        }

        /// <summary>
        /// Unified replace-from-file flow, shared by the mesh renderer and the mesh explorer: pick glTF/glb
        /// for any mesh, or PSK/PSKX for skeletal meshes, and replace the export with the file's contents.
        /// The import-as-new counterpart is ImportNewMeshToFile.
        /// </summary>
        public static void ReplaceMeshFromFile(WPFBase window, MeshRenderer busyFallback, IMEPackage package, ExportEntry export)
        {
            if (package == null || export == null)
            {
                return;
            }
            // Same support matrix as the importers: every game except UDK
            if (package.Game == MEGame.UDK)
            {
                ShowError("The importers do not support UDK files;");
                return;
            }
            bool skeletal = export.IsA("SkeletalMesh");
            var d = new OpenFileDialog
            {
                // One entry covering every supported type so nothing has to be switched from the default;
                // static meshes can't be built from PSK yet, so they only take glTF
                Filter = skeletal ? "All supported types|*.glb;*.gltf;*.pskx;*.psk" : "All supported types|*.glb;*.gltf",
                Title = "Select a file to replace the mesh with"
            };
            if (d.ShowDialog(window) != true)
            {
                return;
            }
            string extension = Path.GetExtension(d.FileName);
            if (extension.Equals(".psk", StringComparison.OrdinalIgnoreCase) || extension.Equals(".pskx", StringComparison.OrdinalIgnoreCase))
            {
                PskPsaHelper.ImportPskOverFile(window, package, export, d.FileName, busyFallback);
            }
            else
            {
                GltfHelper.ReplaceFromGltfFile(window, package, export, d.FileName, busyFallback);
            }
        }

        /// <summary>
        /// Unified import-as-new: pick glTF/glb (which may hold several meshes) or PSK/PSKX (skeletal only),
        /// and create new export(s) in the package. parentEntry optionally places the glTF meshes under an
        /// organizational Package export (glTF and PSK alike); null puts them at the package root.
        /// Returns the first created mesh export, or null if nothing was imported.
        /// </summary>
        public static ExportEntry ImportNewMeshToFile(WPFBase window, MeshRenderer busyFallback, IMEPackage package, IEntry parentEntry = null)
        {
            if (package == null)
            {
                return null;
            }
            // Same support matrix as the importers: every game except UDK
            if (package.Game == MEGame.UDK)
            {
                ShowError("The importers do not support UDK files;");
                return null;
            }
            var d = new OpenFileDialog
            {
                // One entry covering every supported type so nothing has to be switched from the default
                Filter = "All supported types|*.glb;*.gltf;*.pskx;*.psk",
                Title = "Select a file to import new mesh(es) from"
            };
            if (d.ShowDialog(window) != true)
            {
                return null;
            }
            string extension = Path.GetExtension(d.FileName);
            if (extension.Equals(".psk", StringComparison.OrdinalIgnoreCase) || extension.Equals(".pskx", StringComparison.OrdinalIgnoreCase))
            {
                return PskPsaHelper.ImportPskAsNewFile(window, package, d.FileName, busyFallback, parentEntry);
            }
            else
            {
                return GltfHelper.ImportNewFromGltfFile(window, package, d.FileName, busyFallback, parentEntry);
            }
        }


        private static void ShowError(string errMsg)
        {
            MessageBox.Show(errMsg, "Warning", MessageBoxButton.OK);
        }
    }
}
