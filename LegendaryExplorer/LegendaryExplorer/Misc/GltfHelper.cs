using LegendaryExplorer.Dialogs;
using LegendaryExplorer.Misc.ExperimentsTools;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.Tools.AssetDatabase;
using LegendaryExplorer.UserControls.ExportLoaderControls;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ExportTexture2D = LegendaryExplorerCore.Unreal.Classes.Texture2D;

namespace LegendaryExplorer.Misc
{
    /// <summary>
    /// Wraps the GLTF class in LEC to make the functionality available to various parts of the user interface
    /// </summary>
    public static class GltfHelper
    {
        public static void ExportMeshToGltf(WPFBase owningWindow, MeshRenderer meshRenderer, IMEPackage package, IEntry selectedEntry, GLTF.MaterialExportLevel materialExportLevel = GLTF.MaterialExportLevel.NameOnly)
        {
            if (package == null)
            {
                return;
            }
            if (package.Game == MEGame.UDK)
            {
                ShowError("The glTF exporter does not support UDK files;");
                return;
            }
            if (FilterSelectedItem(selectedEntry, MeshExportTypes, out var export))
            {
                // Actors carry a descriptive Tag (e.g. hench_humanmale); prefer it over the generic
                // export name (BioPawn_10) as the default filename when set
                var tag = export.GetProperty<NameProperty>("Tag")?.Value.Name;
                if (!string.IsNullOrWhiteSpace(tag))
                {
                    foreach (char c in Path.GetInvalidFileNameChars())
                    {
                        tag = tag.Replace(c, '_');
                    }
                }
                var d = new SaveFileDialog { Filter = "glTF binary|*.glb|glTF|*.glTF", FileName = $"{(string.IsNullOrWhiteSpace(tag) ? selectedEntry.ObjectName.Instanced : tag)}.glb" };
                if (d.ShowDialog() == true)
                {
                    Task.Run(() =>
                    {
                        if (owningWindow != null)
                        {
                            owningWindow.BusyText = "Exporting to glTF...";
                            owningWindow.IsBusy = true;
                        }
                        else
                        {
                            meshRenderer?.BusyText = "Exporting to glTF...";
                            meshRenderer?.IsBusy = true;
                        }
                        var version = $"Legendary Explorer {AppVersion.DisplayedVersion}";
                        if (export.ClassName == "MorphTargetSet" || export.IsA("MorphTargetSet"))
                        {
                            GLTF.ExportMorphTargetSetToGltf(export, d.FileName, materialExportLevel, version);
                        }
                        else if (export.ClassName == "BioMorphFace" || export.IsA("BioMorphFace"))
                        {
                            GLTF.ExportBioMorphFaceToGltf(export, d.FileName, materialExportLevel, version);
                        }
                        else
                        {
                            GLTF.ExportMeshToGltf(export, d.FileName, materialExportLevel, version);
                        }
                    }).ContinueWithOnUIThread(x =>
                    {
                        if (owningWindow != null)
                        {
                            owningWindow?.IsBusy = false;
                        }
                        else
                        {
                            meshRenderer?.IsBusy = false;
                        }
                        if (x.Exception != null)
                        {
                            ShowError(x.Exception.FlattenException());
                        }
                    });
                }
            }
            else
            {
                ShowError("You must select a skeletal mesh, static mesh, SkeletalMeshComponent, SFXStuntActor, SkeletalMeshActor, BioPawn, MorphTargetSet, or BioMorphFace");
            }
        }

        public static void ReplaceFromGltf(WPFBase window, IEntry selectedEntry)
        {
            if (window.Pcc == null)
            {
                return;
            }
            if (window.Pcc.Game == MEGame.UDK)
            {
                ShowError("The glTF importer does not support UDK files;");
                return;
            }
            if (GetGltfFromFile(out var gltf, out string _))
            {
                FilterSelectedItem(selectedEntry, ReplaceFromGltfTypes, out ExportEntry selectedMeshToReplace);
                GLTF.QueryMeshes(gltf, out var skeletalMeshes, out var staticMeshes);
                string specificMesh = null;
                if (selectedMeshToReplace.ClassName == "SkeletalMesh")
                {
                    var meshCount = skeletalMeshes.Count();
                    if (meshCount == 0)
                    {
                        ShowError("You are trying to replace a skeletal mesh but the glTF file does not contain any skeletal meshes.");
                        return;
                    }
                    else if (meshCount > 1)
                    {
                        var prompt = new DropdownPromptDialog("Select which mesh to use to replace your mesh.",
                            "Select mesh", "Mesh", skeletalMeshes, window);
                        prompt.ShowDialog();
                        if (prompt.DialogResult == true)
                        {
                            specificMesh = prompt.Response;
                        }
                        else { return; }
                    }
                }
                else if (selectedMeshToReplace.ClassName == "StaticMesh")
                {
                    var meshCount = staticMeshes.Count();
                    if (meshCount == 0)
                    {
                        ShowError("You are trying to replace a static mesh but the glTF file does not contain any static meshes.");
                        return;
                    }
                    else if (meshCount > 1)
                    {
                        var prompt = new DropdownPromptDialog("Select which mesh to use to replace your mesh.",
                        "Select mesh", "Mesh", staticMeshes, window);
                        prompt.ShowDialog();
                        if (prompt.DialogResult == true)
                        {
                            specificMesh = prompt.Response;
                        }
                        else { return; }
                    }
                }
                GLTF.ConvertGltfToMesh(gltf, window.Pcc, selectedMeshToReplace, specificMesh);
            }
        }

        public static void ImportNewFromGltf(WPFBase window, IEntry parentEntry = null)
        {
            if (window.Pcc == null)
            {
                return;
            }
            if (window.Pcc.Game == MEGame.UDK)
            {
                ShowError("The glTF importer does not support UDK files;");
                return;
            }
            if (GetGltfFromFile(out var gltf, out string _))
            {
                GLTF.QueryMeshes(gltf, out var skeletalMeshes, out var staticMeshes);
                if (!skeletalMeshes.Any() && !staticMeshes.Any())
                {
                    ShowError("The gltf you are trying to import does not contain any meshes.");
                    return;
                }
                GLTF.ConvertGltfToMesh(gltf, window.Pcc, parentEntry: parentEntry);
            }
        }

        /// <summary>
        /// Exports every texture the selected material uses - its instance chain's parameter textures plus the
        /// base material's uniform expression textures - as PNGs into a folder the user picks. Moved out of the
        /// experiments menu; the mesh variant below reuses it per material.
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
                ExportMaterialTextures(materialExport, exportDirectory);
            }
        }

        /// <summary>
        /// Exports the textures of every material on the selected skeletal or static mesh - deduplicated, in
        /// declaration order - into one folder the user picks, using the same per-material code as
        /// <see cref="ExportMaterialTexturesToFolder"/>.
        /// </summary>
        public static void ExportMeshMaterialTexturesToFolder(WPFBase window, IEntry selectedEntry)
        {
            if (window.Pcc == null)
            {
                return;
            }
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
                if (window.Pcc.GetEntry(matIdx) is { } entry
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
                foreach (var matExport in materials)
                {
                    ExportMaterialTextures(matExport, exportDirectory);
                }
            }
        }

        /// <summary>
        /// Writes every texture a material uses - its parameter textures via the instance chain, plus the base
        /// material's uniform expression textures - as PNGs into exportDirectory, skipping files that already exist.
        /// </summary>
        public static void ExportMaterialTextures(ExportEntry materialExport, string exportDirectory)
        {
            var textureExports = materialExport.GetMaterialTextures(out var baseTextures);

            foreach (var tex in baseTextures.Concat(textureExports.Values))
            {
                if (!tex.IsA("Texture2D"))
                {
                    continue;
                }
                var texture = new ExportTexture2D(tex);
                var exportPath = Path.Combine(exportDirectory, $"{tex.ObjectNameString}.png");
                if (!File.Exists(exportPath))
                {
                    texture.ExportToPNG(exportPath);
                }
            }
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

        #region glTF support registry

        // The export types that support glTF operations. Extend these lists to add support; matching uses
        // IsA so subclasses are covered too. Animation exports need a reference skeleton, which the UI picks
        // from the asset database (see TryGetRefSkeletonFromDB); programmatic callers pass their own to the
        // GLTF.ExportAnimSequenceToGltf / GLTF.ExportAnimSetToGltf methods directly.
        public static readonly string[] MeshExportTypes = ["SkeletalMesh", "StaticMesh", "SkeletalMeshComponent", "BioPawn", "SFXStuntActor", "SkeletalMeshActor", "MorphTargetSet", "BioMorphFace"];
        public static readonly string[] AnimExportTypes = ["AnimSequence", "BioAnimSetData", "AnimSet", "BioDynamicAnimSet"];
        public static readonly string[] ReplaceFromGltfTypes = ["SkeletalMesh", "StaticMesh"];
        public static readonly string[] MaterialTextureExportTypes = ["MaterialInstanceConstant", "BioMaterialInstanceConstant", "Material", "RvrEffectsMaterialUser"];
        public static readonly string[] MeshMaterialTextureExportTypes = ["SkeletalMesh", "StaticMesh"];

        public static bool CanExportToGltf(IEntry entry) => entry != null && (SupportsAny(entry, MeshExportTypes) || SupportsAny(entry, AnimExportTypes));

        public static bool CanExportMeshToGltf(IEntry entry) => entry != null && SupportsAny(entry, MeshExportTypes);

        public static bool CanExportAnimToGltf(IEntry entry) => entry != null && SupportsAny(entry, AnimExportTypes);

        public static bool CanReplaceFromGltf(IEntry entry) => entry != null && SupportsAny(entry, ReplaceFromGltfTypes);

        public static bool CanExportMaterialTextures(IEntry entry) => entry != null && SupportsAny(entry, MaterialTextureExportTypes);

        public static bool CanExportMeshMaterialTextures(IEntry entry) => entry != null && SupportsAny(entry, MeshMaterialTextureExportTypes);

        /// <summary>
        /// Exports the selected entry to glTF: mesh/morph types go through <see cref="ExportMeshToGltf"/>,
        /// animation types through <see cref="ExportAnimToGltf"/>.
        /// </summary>
        public static void ExportSelectedToGltf(WPFBase owningWindow, IEntry selectedEntry, GLTF.MaterialExportLevel materialExportLevel = GLTF.MaterialExportLevel.NameOnly)
        {
            if (selectedEntry == null)
            {
                return;
            }
            if (SupportsAny(selectedEntry, AnimExportTypes))
            {
                ExportAnimToGltf(owningWindow, selectedEntry);
            }
            else
            {
                ExportMeshToGltf(owningWindow, null, owningWindow.Pcc, selectedEntry, materialExportLevel);
            }
        }

        /// <summary>
        /// Exports an AnimSequence (single animation), an AnimSet/BioDynamicAnimSet (its Sequences list, with the
        /// preview mesh offered as the skeleton picker default), or a BioAnimSetData (sequences resolved via
        /// back-reference) as a skeleton-only glTF/glb. The user picks the reference skeleton from the asset
        /// database; programmatic callers should use the GLTF export methods directly with their own skeleton.
        /// </summary>
        public static async void ExportAnimToGltf(WPFBase owningWindow, IEntry selectedEntry)
        {
            if (owningWindow.Pcc == null)
            {
                return;
            }
            if (owningWindow.Pcc.Game == MEGame.UDK)
            {
                ShowError("The glTF exporter does not support UDK files;");
                return;
            }
            if (!FilterSelectedItem(selectedEntry, AnimExportTypes, out var export))
            {
                ShowError("You must select an AnimSequence, AnimSet, BioDynamicAnimSet, or BioAnimSetData");
                return;
            }

            var animSequences = new List<AnimSequence>();
            string previewMeshName = null;
            bool isAnimSet = export.IsA("AnimSet");
            bool isBioAnimSetData = export.IsA("BioAnimSetData");
            if (isAnimSet)
            {
                // AnimSet lists its sequences directly and names a preview mesh we can offer as the picker default.
                // ResolveToExports handles cross-package references (BioDynamicAnimSets often point at the
                // global anim set's package) and filters out unresolved entries.
                var seqProp = export.GetProperty<ArrayProperty<ObjectProperty>>("Sequences");
                if (seqProp is not null)
                {
                    foreach (var seqExport in seqProp.ResolveToExports(owningWindow.Pcc, new PackageCache()))
                    {
                        if (seqExport.IsA("AnimSequence"))
                        {
                            animSequences.Add(seqExport.GetBinaryData<AnimSequence>());
                        }
                    }
                }
                previewMeshName = export.GetProperty<NameProperty>("PreviewSkelMeshName")?.Value.Instanced;
            }
            else if (isBioAnimSetData)
            {
                animSequences = ResolveAnimSetSequences(owningWindow.Pcc, export);
            }
            else if (ObjectBinary.From(export) is not AnimSequence singleSequence)
            {
                ShowError("Could not load the AnimSequence binary data.");
                return;
            }
            else
            {
                animSequences.Add(singleSequence);
            }

            if (animSequences.Count == 0)
            {
                ShowError(isAnimSet || isBioAnimSetData ? "This animation set has no AnimSequences!" : "Could not load any animations.");
                return;
            }

            var refSkeleton = await TryGetRefSkeletonFromDB(owningWindow, owningWindow.Pcc.Game, previewMeshName);
            if (refSkeleton is null)
            {
                return;
            }

            var d = new SaveFileDialog { Filter = "glTF binary|*.glb|glTF|*.glTF", FileName = $"{export.ObjectName.Instanced}.glb", AddExtension = true };
            if (d.ShowDialog(owningWindow) != true)
            {
                return;
            }

            owningWindow.IsBusy = true;
            owningWindow.BusyText = "Exporting to glTF…";
            try
            {
                string version = $"Legendary Explorer {AppVersion.DisplayedVersion}";
                if (export.IsA("AnimSequence"))
                {
                    GLTF.ExportAnimSequenceToGltf(animSequences[0], refSkeleton, d.FileName, version);
                }
                else
                {
                    GLTF.ExportAnimSetToGltf(animSequences, refSkeleton, d.FileName, version);
                }
                MessageBox.Show("Done!", "glTF Export", MessageBoxButton.OK);
            }
            catch (Exception ex)
            {
                ShowError(ex.FlattenException());
            }
            finally
            {
                owningWindow.IsBusy = false;
            }
        }

        /// <summary>
        /// Resolves every AnimSequence belonging to a BioAnimSetData. ME3-style BioAnimSetData has no Sequences
        /// property; the AnimSequences reference back at it via m_pBioAnimSetData.
        /// </summary>
        public static List<AnimSequence> ResolveAnimSetSequences(IMEPackage package, ExportEntry animSetData)
        {
            var sequences = new List<AnimSequence>();
            foreach (var candidate in package.Exports)
            {
                if (candidate.ClassName == "AnimSequence" && candidate.GetProperty<ObjectProperty>("m_pBioAnimSetData")?.Value == animSetData.UIndex)
                {
                    sequences.Add(candidate.GetBinaryData<AnimSequence>());
                }
            }
            return sequences;
        }

        /// <summary>
        /// Asks the user to pick a skeletal mesh from the asset database and returns its RefSkeleton,
        /// or null if the user cancelled or nothing usable was found. preferredMeshName (e.g. an AnimSet's
        /// PreviewSkelMeshName) pre-selects that mesh in the picker when it is in the list.
        /// </summary>
        public static async Task<MeshBone[]> TryGetRefSkeletonFromDB(WPFBase window, MEGame game, string preferredMeshName = null)
        {
            var (pkg, export) = await TryGetSkeletalMeshExportFromDB(window, game, preferredMeshName);
            using (pkg)
            {
                if (export is not null && ObjectBinary.From(export) is SkeletalMesh skMesh)
                {
                    return skMesh.RefSkeleton;
                }
            }
            return null;
        }

        /// <summary>
        /// Asks the user to pick a SkeletalMesh from the asset database and returns the owning package + export.
        /// preferredMeshName pre-selects that mesh in the picker when it is in the list.
        /// Caller is responsible for disposing the returned IMEPackage.
        /// </summary>
        public static async Task<(IMEPackage pkg, ExportEntry export)> TryGetSkeletalMeshExportFromDB(WPFBase window, MEGame game, string preferredMeshName = null)
        {
            string dbPath = AssetDatabaseWindow.GetDBPath(game);
            if (!File.Exists(dbPath))
            {
                MessageBox.Show(
                    "No asset database found for this game.\n\nSelect a SkeletalMesh from the current package, or generate the asset database using the Asset Database tool.",
                    "No Asset Database", MessageBoxButton.OK, MessageBoxImage.Information);
                return (null, null);
            }

            window.IsBusy = true;
            window.BusyText = "Loading asset database…";
            var db = new AssetDB();
            try
            {
                await AssetDatabaseWindow.LoadDatabase(dbPath, game, db, CancellationToken.None);
            }
            finally
            {
                window.IsBusy = false;
            }

            var skeletalMeshes = db.Meshes.Where(m => m.IsSkeleton).OrderBy(m => m.MeshName).ToList();
            if (skeletalMeshes.Count == 0)
            {
                MessageBox.Show("No SkeletalMeshes found in the asset database.", "Select SkeletalMesh", MessageBoxButton.OK, MessageBoxImage.Warning);
                return (null, null);
            }

            // The picker lists DisplayStrings, so translate a preferred mesh name (e.g. an AnimSet's
            // PreviewSkelMeshName) into the matching record's display string for pre-selection.
            string defaultDisplay = "";
            if (!string.IsNullOrEmpty(preferredMeshName))
            {
                var preferred = skeletalMeshes.FirstOrDefault(m => m.MeshName == preferredMeshName)
                              ?? skeletalMeshes.FirstOrDefault(m => m.InstancedFullPath == preferredMeshName);
                if (preferred is not null)
                {
                    defaultDisplay = preferred.DisplayString;
                }
            }

            string chosen = InputComboBoxDialog.GetValue(window,
                "Select a SkeletalMesh to use as the skeleton.\nThe animation must be compatible with the chosen mesh.",
                "Select SkeletalMesh",
                skeletalMeshes.Select(m => m.DisplayString),
                defaultValue: defaultDisplay);
            if (chosen.IsEmpty())
            {
                return (null, null);
            }

            MeshRecord selectedRecord = skeletalMeshes.First(m => m.DisplayString == chosen);

            string gamePath = MEDirectories.GetDefaultGamePath(game);
            if (gamePath is null || !Directory.Exists(gamePath))
            {
                MessageBox.Show($"Game path for {game} is not configured. Check your settings.", "Select SkeletalMesh", MessageBoxButton.OK, MessageBoxImage.Error);
                return (null, null);
            }

            foreach (var (fileKey, uIndex, _) in selectedRecord.Usages)
            {
                FileNameDirKeyPair filePair = db.FileList[fileKey];
                string contentDir = db.ContentDir[filePair.DirectoryKey];

                string filePath = Directory.EnumerateFiles(gamePath, $"{filePair.FileName}.*", SearchOption.AllDirectories)
                                           .FirstOrDefault(f => f.Contains(contentDir));

                if (filePath is null && game == MEGame.ME3)
                {
                    string sfarPath = Path.Combine(MEDirectories.GetDLCPath(MEGame.ME3), contentDir, "CookedPCConsole", "Default.sfar");
                    if (File.Exists(sfarPath))
                    {
                        var dlp = new DLCPackage(sfarPath);
                        if (dlp.FindFileEntry(filePair.FileName) >= 0)
                        {
                            filePath = sfarPath;
                        }
                    }
                }

                if (filePath is null)
                {
                    continue;
                }

                IMEPackage pkg = MEPackageHandler.OpenMEPackage(filePath);
                if (pkg.IsUExport(uIndex) && pkg.GetUExport(uIndex) is ExportEntry export && export.IsA("SkeletalMesh"))
                {
                    return (pkg, export);
                }
                pkg.Dispose();
            }

            MessageBox.Show($"Could not locate any package file for '{selectedRecord.MeshName}'.", "Select SkeletalMesh", MessageBoxButton.OK, MessageBoxImage.Error);
            return (null, null);
        }

        private static bool SupportsAny(IEntry entry, string[] types) => types.Any(t => entry.ClassName == t || entry.IsA(t));

        #endregion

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

        private static bool GetGltfFromFile(out SharpGLTF.Schema2.ModelRoot gltf, out string filePath)
        {
            var d = new OpenFileDialog
            {
                Filter = "gLTF|*.gltf;*.glb",
                Title = "Select a gLTF or glb file"
            };
            if (d.ShowDialog() == true)
            {
                filePath = d.FileName;
                gltf = SharpGLTF.Schema2.ModelRoot.Load(filePath, SharpGLTF.Validation.ValidationMode.Skip);
                return true;
            }

            gltf = null;
            filePath = null;
            return false;
        }

        private static void ShowError(string errMsg)
        {
            MessageBox.Show(errMsg, "Warning", MessageBoxButton.OK);
        }
    }
}
