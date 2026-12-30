using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.Dialogs;
using LegendaryExplorer.UserControls.ExportLoaderControls;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using LegendaryExplorer.Misc.ExperimentsTools;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;

namespace LegendaryExplorer.Misc
{
    /// <summary>
    /// UI-side support for PSK/PSKX and PSA export: dialogs, package lookups, and texture export around the PSK
    /// class in LEC. Moved out of the experiments menu; the file-writing logic lives in PSK itself.
    /// </summary>
    public static class PskPsaHelper
    {
        public static readonly string[] PskExportTypes = ["SkeletalMesh", "StaticMesh"];

        public static bool CanExportToPsk(IEntry entry) => entry != null && SupportsAny(entry, PskExportTypes);

        /// <summary>
        /// Writes the mesh to PSK/PSKX files at filePath: LOD0 plus every additional LOD as sibling files.
        /// The psk/pskx choice comes from the file extension; when includeTextures is set, all material
        /// textures go into a "_Textures" folder next to them, exported in imageFormat (png, dds, or tga).
        /// window may be null for hosts that are not WPFBase; busyFallback (the mesh renderer hosting the
        /// button) then carries the busy text instead. package drives texture resolution.
        /// </summary>
        public static void ExportMeshToPskFiles(WPFBase window, IMEPackage package, ExportEntry export, string filePath, bool includeTextures, string imageFormat = "png", MeshRenderer busyFallback = null)
        {
            bool pskx = Path.GetExtension(filePath).Equals(".pskx", StringComparison.OrdinalIgnoreCase);
            GltfHelper.SetBusy(window, busyFallback, pskx ? "Exporting to PSKX…" : "Exporting to PSK…");
            try
            {
                if (export.IsA("SkeletalMesh"))
                {
                    var meshBin = export.GetBinaryData<SkeletalMesh>();
                    // Plain PSK must not carry any nonstandard extensions
                    PSK.ExportSkeletalMeshToFiles(meshBin, filePath, pskx);
                    if (includeTextures)
                    {
                        ExportMaterialTextures(package, meshBin.Materials, filePath, imageFormat);
                    }
                }
                else
                {
                    var meshBin = export.GetBinaryData<StaticMesh>();
                    PSK.ExportStaticMeshToFiles(meshBin, filePath);
                    if (includeTextures)
                    {
                        // Material indices can differ between LODs; export the union of all of them
                        ExportMaterialTextures(package, meshBin.LODModels.SelectMany(lod => lod.Elements.Select(element => element.Material)).Distinct(), filePath, imageFormat);
                    }
                }
            }
            catch (Exception ex)
            {
                ShowError(ex.FlattenException());
            }
            finally
            {
                GltfHelper.ClearBusy(window, busyFallback);
            }
        }

        /// <summary>
        /// Exports every material's textures into a "_Textures" folder next to the .pskx file, using the same
        /// per-material export as the glTF texture menu items.
        /// </summary>
        private static void ExportMaterialTextures(IMEPackage package, IEnumerable<int> materialIndices, string pskFilePath, string imageFormat = "png")
        {
            var textureDirectory = Path.Combine(Path.GetDirectoryName(pskFilePath), $"{Path.GetFileNameWithoutExtension(pskFilePath)}_Textures");
            Directory.CreateDirectory(textureDirectory);
            foreach (var matIdx in materialIndices)
            {
                var entry = package.GetEntry(matIdx);
                if (entry != null)
                {
                    var matExport = SharedMethods.ResolveEntryToExport(entry, new PackageCache());
                    TextureImportExportHelper.ExportMaterialTextures(matExport, textureDirectory, imageFormat);
                }
            }
        }

        /// <summary>
        /// Prompts for a PSK/PSKX file and loads it plus any sibling LOD files next to it. Used by the
        /// morph experiments that still live in the Squid experiments.
        /// </summary>
        public static bool GetPskFilesFromUser(out PSK[] psks, out string filePath)
        {
            var d = new OpenFileDialog
            {
                Filter = "PSK|*.psk;*.pskx",
                Title = "Select a psk file"
            };
            if (d.ShowDialog() == true)
            {
                filePath = d.FileName;
                psks = PSK.LoadPskFiles(filePath);
                return psks != null;
            }

            psks = [];
            filePath = null;
            return false;
        }

        /// <summary>
        /// Imports the PSK/PSKX file at filePath (plus any sibling LOD files next to it) as a new
        /// SkeletalMesh in the package, asking for a socket donor first: any skeletal mesh in the
        /// package that has sockets, defaulted to a same-named mesh when one exists, or none. window
        /// may be null for hosts that are not WPFBase; busyFallback then carries the busy text.
        /// parentEntry optionally places the mesh under an organizational export; null puts it at the package root.
        /// Returns the created mesh export, or null if nothing was imported.
        /// </summary>
        public static ExportEntry ImportPskAsNewFile(WPFBase window, IMEPackage package, string filePath, MeshRenderer busyFallback = null, IEntry parentEntry = null)
        {
            if (!CanImportPsk(package))
            {
                return null;
            }
            var psks = PSK.LoadPskFiles(filePath);
            if (psks == null)
            {
                ShowError("Could not read the PSK file");
                return null;
            }
            if (!PromptSocketDonor(window, package, Path.GetFileNameWithoutExtension(filePath), out var socketSource))
            {
                return null;
            }
            return ImportPskFilesAsNewMesh(window, package, Path.GetFileNameWithoutExtension(filePath), psks, socketSource, busyFallback, parentEntry);
        }

        /// <summary>
        /// Replaces an existing SkeletalMesh export with the PSK/PSKX file at filePath (plus any sibling
        /// LOD files next to it), preserving its sockets. window may be null for hosts that are not WPFBase;
        /// busyFallback then carries the busy text.
        /// </summary>
        public static void ImportPskOverFile(WPFBase window, IMEPackage package, ExportEntry targetMesh, string filePath, MeshRenderer busyFallback = null)
        {
            if (!CanImportPsk(package))
            {
                return;
            }
            var psks = PSK.LoadPskFiles(filePath);
            if (psks == null)
            {
                ShowError("Could not read the PSK file");
                return;
            }
            ImportPskFilesOverMesh(window, targetMesh, psks, busyFallback);
        }

        private static bool CanImportPsk(IMEPackage package)
        {
            if (package == null)
            {
                return false;
            }
            // the OT1 skeletal format differs slightly; use glTF instead.
            if (package.Game == MEGame.ME1)
            {
                ShowError("PSK import does not yet support OT1; use glTF/glb instead.");
                return false;
            }
            if (package.Game == MEGame.UDK)
            {
                ShowError("The PSK importer does not support UDK files;");
                return false;
            }
            return true;
        }

        /// <summary>
        /// Asks which skeletal mesh in the package to copy sockets from for a new mesh, enumerating every
        /// skeletal mesh that has any sockets plus a none option. Defaults to a same-named mesh when one
        /// exists, otherwise none; skips the prompt entirely when no skeletal mesh has sockets. Returns
        /// false only when the user cancels; socketSource is null when they pick none.
        /// </summary>
        private static bool PromptSocketDonor(WPFBase window, IMEPackage package, string importName, out ExportEntry socketSource)
        {
            socketSource = null;
            var donors = package.Exports
                .Where(e => e.ClassName == "SkeletalMesh" && e.GetProperty<ArrayProperty<ObjectProperty>>("Sockets") is { Count: > 0 })
                .ToList();
            if (donors.Count == 0)
            {
                return true;
            }
            var items = new List<string> { "(None)" };
            items.AddRange(donors.Select(d => d.ObjectNameString));
            int defaultIndex = 0;
            for (int i = 0; i < donors.Count; i++)
            {
                if (donors[i].ObjectNameString.Equals(importName, StringComparison.OrdinalIgnoreCase))
                {
                    defaultIndex = i + 1;
                    break;
                }
            }
            var prompt = new DropdownPromptDialog("Select a mesh to copy sockets from for the new mesh.", "Select socket donor", "Socket donor", items, window, defaultIndex);
            prompt.ShowDialog();
            if (prompt.DialogResult != true)
            {
                return false;
            }
            int pickedIndex = items.IndexOf(prompt.Response);
            if (pickedIndex > 0)
            {
                socketSource = donors[pickedIndex - 1];
            }
            return true;
        }

        private static ExportEntry ImportPskFilesAsNewMesh(WPFBase window, IMEPackage package, string meshName, PSK[] psks, ExportEntry socketSource, MeshRenderer busyFallback, IEntry parentEntry)
        {
            if (psks.Length == 0 || !psks[0].Bones.Any())
            {
                ShowError("StaticMesh import from PSKX is not supported. Convert to glTF to do this.");
                return null;
            }
            if (package.Game == MEGame.ME1)
            {
                ShowError("PSK/PSKXX import is not supported for ME1. Convert to glTF to do this.");
                return null;
            }
            try
            {
                GltfHelper.SetBusy(window, busyFallback, "Importing PSK…");
                return PSK.ImportPskAsNewMesh(package, meshName, psks, socketSource, parentEntry);
            }
            catch (Exception ex)
            {
                ShowError(ex.FlattenException());
                return null;
            }
            finally
            {
                GltfHelper.ClearBusy(window, busyFallback);
            }
        }

        private static void ImportPskFilesOverMesh(WPFBase window, ExportEntry targetMesh, PSK[] psks, MeshRenderer busyFallback)
        {
            if (psks.Length == 0 || !psks[0].Bones.Any())
            {
                ShowError("StaticMesh import from PSKX is not supported. Convert to glTF to do this.");
                return;
            }
            if (targetMesh.FileRef.Game == MEGame.ME1)
            {
                ShowError("PSK/PSKXX import is not supported for ME1. Convert to glTF to do this.");
                return;
            }
            try
            {
                GltfHelper.SetBusy(window, busyFallback, "Importing PSK…");
                PSK.ReplaceMeshFromPsk(targetMesh, psks);
            }
            catch (Exception ex)
            {
                ShowError(ex.FlattenException());
            }
            finally
            {
                GltfHelper.ClearBusy(window, busyFallback);
            }
        }

        private static bool SupportsAny(IEntry entry, string[] types) => types.Any(t => entry.ClassName == t || entry.IsA(t));


        private static void ShowError(string errMsg)
        {
            MessageBox.Show(errMsg, "Warning", MessageBoxButton.OK);
        }
    }
}
