using LegendaryExplorer.Dialogs;
using LegendaryExplorer.Misc.ExperimentsTools;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.SharedUI.Controls;
using LegendaryExplorer.Tools.AssetDatabase;
using LegendaryExplorer.UserControls.ExportLoaderControls;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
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
        /// <summary>
        /// Exports an already-chosen entry to the glTF file at filePath, with no dialogs. owningWindow may be null
        /// for hosts that are not WPFBase (e.g. the asset database); busyFallback (the mesh renderer hosting
        /// the button) then carries the busy text instead.
        /// </summary>
        public static void ExportMeshToGltfFile(WPFBase owningWindow, ExportEntry export, string filePath, GLTF.MaterialExportLevel materialExportLevel, MeshRenderer busyFallback = null)
        {
            Task.Run(() =>
            {
                SetBusy(owningWindow, busyFallback, "Exporting to glTF...");
                var version = $"Legendary Explorer {AppVersion.DisplayedVersion}";
                if (export.ClassName == "MorphTargetSet" || export.IsA("MorphTargetSet"))
                {
                    GLTF.ExportMorphTargetSetToGltf(export, filePath, materialExportLevel, version);
                }
                else if (export.ClassName == "BioMorphFace" || export.IsA("BioMorphFace"))
                {
                    GLTF.ExportBioMorphFaceToGltf(export, filePath, materialExportLevel, version);
                }
                else
                {
                    GLTF.ExportMeshToGltf(export, filePath, materialExportLevel, version);
                }
            }).ContinueWithOnUIThread(x =>
            {
                ClearBusy(owningWindow, busyFallback);
                if (x.Exception != null)
                {
                    ShowError(x.Exception.FlattenException());
                }
            });
        }

        /// <summary>
        /// Replaces an existing mesh export with the contents of the glTF/glb file at filePath, picking
        /// which mesh in the file to use when it holds several. window may be null for hosts that are not
        /// WPFBase; busyFallback (the mesh renderer hosting the button) then carries the busy text.
        /// Callers validate the package first (MeshImportExportHelper owns the support matrix), so this core
        /// assumes a non-null, supported package.
        /// </summary>
        public static void ReplaceFromGltfFile(WPFBase window, IMEPackage package, ExportEntry targetMesh, string filePath, MeshRenderer busyFallback = null)
        {
            try
            {
                SetBusy(window, busyFallback, "Importing glTF…");
                var gltf = SharpGLTF.Schema2.ModelRoot.Load(filePath, SharpGLTF.Validation.ValidationMode.Skip);
                GLTF.QueryMeshes(gltf, out var skeletalMeshes, out var staticMeshes);
                string specificMesh = null;
                if (targetMesh.ClassName == "SkeletalMesh")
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
                else if (targetMesh.ClassName == "StaticMesh")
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
                GLTF.ConvertGltfToMesh(gltf, package, targetMesh, specificMesh);
            }
            catch (Exception ex)
            {
                ShowError(ex.FlattenException());
            }
            finally
            {
                ClearBusy(window, busyFallback);
            }
        }

        /// <summary>
        /// Creates new mesh export(s) in the package from the glTF/glb file at filePath. window may be null
        /// for hosts that are not WPFBase; busyFallback then carries the busy text. Callers validate the
        /// package first (MeshImportExportHelper owns the support matrix), so this core assumes a non-null,
        /// supported package.
        /// Returns the first created mesh export, or null if nothing was imported.
        /// </summary>
        public static ExportEntry ImportNewFromGltfFile(WPFBase window, IMEPackage package, string filePath, MeshRenderer busyFallback = null, IEntry parentEntry = null)
        {
            try
            {
                SetBusy(window, busyFallback, "Importing glTF…");
                var gltf = SharpGLTF.Schema2.ModelRoot.Load(filePath, SharpGLTF.Validation.ValidationMode.Skip);
                GLTF.QueryMeshes(gltf, out var skeletalMeshes, out var staticMeshes);
                if (!skeletalMeshes.Any() && !staticMeshes.Any())
                {
                    ShowError("The gltf you are trying to import does not contain any meshes.");
                    return null;
                }
                return GLTF.ConvertGltfToMesh(gltf, package, parentEntry: parentEntry).FirstOrDefault();
            }
            catch (Exception ex)
            {
                ShowError(ex.FlattenException());
                return null;
            }
            finally
            {
                ClearBusy(window, busyFallback);
            }
        }

        #region glTF support registry

        // The export types that support glTF operations. Extend these lists to add support; matching uses
        // IsA so subclasses are covered too. Animation exports need a skeletal mesh (geometry + skeleton),
        // which the UI picks from the asset database; programmatic callers pass their own to the
        // GLTF.ExportAnimSequenceToGltf / GLTF.ExportAnimSetToGltf methods directly.
        public static readonly string[] MeshExportTypes = ["SkeletalMesh", "StaticMesh", "SkeletalMeshComponent", "BioPawn", "SFXStuntActor", "SkeletalMeshActor", "MorphTargetSet", "BioMorphFace"];
        
        public static readonly string[] ReplaceMeshTypes = ["SkeletalMesh", "StaticMesh"];

        public static bool CanExportToGltf(IEntry entry) => entry != null && (SupportsAny(entry, MeshExportTypes) || SupportsAny(entry, AnimationImportExportHelper.AnimExportTypes));

        public static bool CanExportMeshToGltf(IEntry entry) => entry != null && SupportsAny(entry, MeshExportTypes);

        public static bool CanReplaceMesh(IEntry entry) => entry != null && SupportsAny(entry, ReplaceMeshTypes);

        /// <summary>
        /// Exports resolved anim sequences as a glTF/glb to filePath, including the SkeletalMesh picked from
        /// the asset database (top LOD only, no textures) skinned to the skeleton, so the file imports into
        /// Blender as a real armature with actions. Programmatic callers should use the GLTF export methods
        /// directly with their own mesh/skeleton. Callers validate support and resolve the sequences.
        /// </summary>
        public static async void ExportAnimSequencesToGltfFile(WPFBase window, MeshRenderer busyFallback, ExportEntry export, List<AnimSequence> animSequences, string filePath)
        {
            // An AnimSet names a preview mesh we can offer as the picker's default
            string previewMeshName = export.IsA("AnimSet") ? export.GetProperty<NameProperty>("PreviewSkelMeshName")?.Value.Instanced : null;

            var (pkg, meshExport) = await TryGetSkeletalMeshExportFromDB(window, export.Game, previewMeshName);
            if (pkg is null || meshExport is null)
            {
                return;
            }
            using (pkg)
            {
                if (ObjectBinary.From(meshExport) is not SkeletalMesh skMesh)
                {
                    ShowError($"Could not load '{meshExport.ObjectNameString}' as a SkeletalMesh.");
                    return;
                }

                SetBusy(window, busyFallback, "Exporting to glTF…");
                try
                {
                    string version = $"Legendary Explorer {AppVersion.DisplayedVersion}";
                    if (export.IsA("AnimSequence"))
                    {
                        GLTF.ExportAnimSequenceToGltf(animSequences[0], skMesh, filePath, version);
                    }
                    else
                    {
                        GLTF.ExportAnimSetToGltf(animSequences, skMesh, filePath, version);
                    }
                    MessageBox.Show("Done!", "glTF Export", MessageBoxButton.OK);
                }
                catch (Exception ex)
                {
                    ShowError(ex.FlattenException());
                }
                finally
                {
                    ClearBusy(window, busyFallback);
                }
            }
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

            SetBusy(window, null, "Loading asset database…");
            var db = new AssetDB();
            try
            {
                await AssetDatabaseWindow.LoadDatabase(dbPath, game, db, CancellationToken.None);
            }
            finally
            {
                ClearBusy(window, null);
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

        public static void SetBusy(WPFBase window, MeshRenderer busyFallback, string text)
        {
            if (window != null)
            {
                window.IsBusy = true;
                window.BusyText = text;
            }
            else if (busyFallback != null)
            {
                busyFallback.IsBusy = true;
                busyFallback.BusyText = text;
            }
        }

        public static void ClearBusy(WPFBase window, MeshRenderer busyFallback)
        {
            if (window != null)
            {
                window.IsBusy = false;
            }
            else if (busyFallback != null)
            {
                busyFallback.IsBusy = false;
            }
        }

        private static void ShowError(string errMsg)
        {
            MessageBox.Show(errMsg, "Warning", MessageBoxButton.OK);
        }
    }
}
