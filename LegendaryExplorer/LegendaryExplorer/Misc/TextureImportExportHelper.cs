using LegendaryExplorer.Misc.ExperimentsTools;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.SharedUI.Controls;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using ExportTexture2D = LegendaryExplorerCore.Unreal.Classes.Texture2D;

namespace LegendaryExplorer.Misc
{
    /// <summary>
    /// Unified texture import/export: the material and mesh texture folder exports moved out of
    /// GltfHelper so more access points (context menus, the mesh preview toolbar, future texture
    /// replace/import) can share one home. The per-material export code also serves the PSK sidecar
    /// texture export. window may be null for hosts that are not WPFBase; dialogs then run without
    /// an owner.
    /// </summary>
    public static class TextureImportExportHelper
    {
        public static readonly string[] MaterialTextureExportTypes = ["MaterialInstanceConstant", "BioMaterialInstanceConstant", "Material", "RvrEffectsMaterialUser"];
        public static readonly string[] MeshMaterialTextureExportTypes = ["SkeletalMesh", "StaticMesh"];

        public static bool CanExportMaterialTextures(IEntry entry) => entry != null && SupportsAny(entry, MaterialTextureExportTypes);

        public static bool CanExportMeshMaterialTextures(IEntry entry) => entry != null && SupportsAny(entry, MeshMaterialTextureExportTypes);

        /// <summary>
        /// Exports every texture the selected material uses - its instance chain's parameter textures plus the
        /// base material's uniform expression textures - into a folder the user picks, in an image format the
        /// user picks (png, dds, or tga). The mesh variant below reuses it per material, one subfolder each.
        /// </summary>
        public static void ExportMaterialTexturesToFolder(WPFBase window, IEntry selectedEntry)
        {
            if (window.Pcc == null)
            {
                return;
            }
            if (!FilterSelectedItem(selectedEntry, MaterialTextureExportTypes, out var materialExport))
            {
                ShowError("You must select a MaterialInstanceConstant, BioMaterialInstanceConstant, Material, or RvrEffectsMaterialUser");
                return;
            }
            if (PickExportFolder(out var exportDirectory))
            {
                ExportMaterialTextures(materialExport, exportDirectory, PickTextureFormat());
            }
        }

        /// <summary>
        /// Exports the textures of every material on the selected skeletal or static mesh - deduplicated, in
        /// declaration order - into a folder the user picks, each material's textures in a subfolder named
        /// after that material, using the same per-material code as <see cref="ExportMaterialTexturesToFolder"/>.
        /// </summary>
        public static void ExportMeshMaterialTexturesToFolder(IEntry selectedEntry)
        {
            if (!FilterSelectedItem(selectedEntry, MeshMaterialTextureExportTypes, out var meshExport))
            {
                ShowError("You must select a SkeletalMesh or StaticMesh");
                return;
            }
            IEnumerable<int> materialIndices = meshExport.IsA("SkeletalMesh")
                ? meshExport.GetBinaryData<SkeletalMesh>().Materials
                : meshExport.GetBinaryData<StaticMesh>().LODModels.SelectMany(x => x.Elements.Select(y => y.Material)).Distinct();
            var materials = new List<ExportEntry>();
            foreach (var matIdx in materialIndices.Distinct())
            {
                if (selectedEntry.FileRef.GetEntry(matIdx) is { } entry
                    && SharedMethods.ResolveEntryToExport(entry, new PackageCache()) is ExportEntry matExport
                    && !materials.Contains(matExport))
                {
                    materials.Add(matExport);
                }
            }
            if (materials.Count == 0)
            {
                ShowError("This mesh does not reference any resolvable materials.");
                return;
            }
            if (PickExportFolder(out var exportDirectory))
            {
                var format = PickTextureFormat();
                foreach (var matExport in materials)
                {
                    // Each material gets its own subfolder so its textures stay grouped
                    var safeName = string.Join("_", matExport.ObjectNameString.Split(Path.GetInvalidFileNameChars()));
                    ExportMaterialTextures(matExport, exportDirectory, format, safeName);
                }
            }
        }

        /// <summary>
        /// Writes every texture a material uses - its parameter textures via the instance chain, plus the base
        /// material's uniform expression textures - into exportDirectory (or exportDirectory/subDirectory when
        /// given), in the given image format, skipping files that already exist. DDS and TGA go through the
        /// Windows-only native converter (as TextureViewerExportLoader does); PNG works everywhere.
        /// </summary>
        public static void ExportMaterialTextures(ExportEntry materialExport, string exportDirectory, string format = "png", string subDirectory = null)
        {
            var textureExports = materialExport.GetMaterialTextures(out var baseTextures);
            var targetDirectory = subDirectory == null ? exportDirectory : Path.Combine(exportDirectory, subDirectory);
            Directory.CreateDirectory(targetDirectory);

            foreach (var tex in baseTextures.Concat(textureExports.Values))
            {
                if (!tex.IsA("Texture2D"))
                {
                    continue;
                }
                var texture = new ExportTexture2D(tex);
                var exportPath = Path.Combine(targetDirectory, $"{tex.ObjectNameString}.{format}");
                if (!File.Exists(exportPath))
                {
#if WINDOWS
                    texture.ExportToFile(exportPath);
#else
                    texture.ExportToPNG(exportPath);
#endif
                }
            }
        }

        /// <summary>
        /// Asks which image format to export textures in. DDS and TGA need the Windows-only native converter,
        /// so other platforms only get PNG, matching TextureViewerExportLoader's per-texture export.
        /// </summary>
        private static string PickTextureFormat()
        {
#if WINDOWS
            return InputComboBoxWPF.GetValue(null, "Select the image format to export textures in.", "Texture format", new[] { "png", "dds", "tga" }, "png");
#else
            return "png";
#endif
        }

        private static bool PickExportFolder(out string exportDirectory)
        {
            var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "Select destination folder",
                UseDescriptionForTitle = true
            };
            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                exportDirectory = dialog.SelectedPath;
                return true;
            }
            exportDirectory = null;
            return false;
        }

        private static bool SupportsAny(IEntry entry, string[] types) => types.Any(t => entry.ClassName == t || entry.IsA(t));

        private static bool FilterSelectedItem(IEntry selectedItem, string[] expectedTypes, out ExportEntry entry)
        {
            entry = null;
            if (selectedItem == null)
            {
                return false;
            }

            foreach (var expectedType in expectedTypes)
            {
                if (selectedItem.IsA(expectedType))
                {
                    entry = (ExportEntry)selectedItem;
                    return entry != null;
                }
            }
            return false;
        }

        private static void ShowError(string errMsg)
        {
            MessageBox.Show(errMsg, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}