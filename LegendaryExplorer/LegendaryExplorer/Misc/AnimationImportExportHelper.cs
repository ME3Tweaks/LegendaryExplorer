using LegendaryExplorer.Dialogs;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.Tools.AssetDatabase;
using LegendaryExplorer.UserControls.ExportLoaderControls;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.Animation;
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

namespace LegendaryExplorer.Misc
{
    /// <summary>
    /// User-interface shell around the shared animation import/export pipeline (see
    /// <see cref="AnimationImportExport"/> in LegendaryExplorerCore).
    /// </summary>
    public class AnimationImportExportHelper
    {
        public static readonly string[] AnimExportTypes = ["AnimSequence", "AnimSet", "BioDynamicAnimSet"];

        public static bool CanExportAnimation(IEntry entry) => entry != null && SupportsAny(entry, AnimExportTypes);

        public static bool CanReplaceAnimation(IEntry entry) => entry != null && SupportsAny(entry, AnimExportTypes);

        /// <summary>
        /// Exports the animation to a file the user picks: glTF/glb with the source skeletal mesh (picked from
        /// the asset database, top LOD only, no textures) skinned to the skeleton, or PSA with all of its
        /// sequences plus the [RemoveTracks] .config sidecar. window may be null for hosts that are not
        /// WPFBase windows, so the caller's cast yields null; busyFallback (the mesh renderer hosting the
        /// button) then carries the busy text, and dialogs simply run without an owner. 
        /// </summary>
        public static void ExportAnimationToFile(WPFBase window, MeshRenderer busyFallback, IMEPackage package, ExportEntry export)
        {
            if (package == null || export == null)
            {
                return;
            }
            if (package.Game == MEGame.UDK)
            {
                ShowError("The exporters do not support UDK files;");
                return;
            }
            var d = new SaveFileDialog
            {
                // PSA as the default (for now) while gltf animation support improves
                Filter = "PSA|*.psa|glTF binary|*.glb|glTF|*.gltf",
                FileName = export.ObjectNameString
            };
            if (d.ShowDialog(window) != true)
            {
                return;
            }
            if (AnimationImportExport.ResolveAnimExportSequences(package, export, out var error) is not List<AnimSequence> animSequences)
            {
                ShowError(error);
                return;
            }
            string extension = Path.GetExtension(d.FileName);
            if (extension.Equals(".psa", StringComparison.OrdinalIgnoreCase))
            {
                ExportAnimToPsaFile(window, busyFallback, animSequences, d.FileName);
            }
            else
            {
                GltfHelper.ExportAnimSequencesToGltfFile(window, busyFallback, export, animSequences, d.FileName);
            }
        }

        /// <summary>
        /// Exports resolved anim sequences as a .psa containing all of them. PSA stays useful for tools
        /// that don't read glTF.
        /// </summary>
        private static void ExportAnimToPsaFile(WPFBase window, MeshRenderer busyFallback, List<AnimSequence> animSequences, string filePath)
        {
            GltfHelper.SetBusy(window, busyFallback, "Exporting to PSA…");
            try
            {
                PSA.CreateFrom(animSequences).ToFile(filePath);
                MessageBox.Show("Done!", "PSA Export", MessageBoxButton.OK);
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

            GltfHelper.SetBusy(window, null, "Loading asset database…");
            var db = new AssetDB();
            try
            {
                await AssetDatabaseWindow.LoadDatabase(dbPath, game, db, CancellationToken.None);
            }
            finally
            {
                GltfHelper.ClearBusy(window, null);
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

        /// <summary>
        /// Asks which rotation compression format to write, defaulted to the current value. Cancelled
        /// prompts return false.
        /// </summary>
        public static bool TryGetRotationCompressionFormat(WPFBase window, ref AnimationCompressionFormat rotationCompressionFormat)
        {
            string compressionFormatString = InputComboBoxDialog.GetValue(window, "Select desired rotation compression format", "Rotation Compression Format Selector",
                AnimSequence.ValidRotationCompressionFormats.Select(x => x.ToString()), rotationCompressionFormat.ToString());
            return Enum.TryParse(compressionFormatString, out rotationCompressionFormat);
        }

        /// <summary>
        /// Imports a PSA or glTF/glb file as new animation data directly into the package — under
        /// selectedEntry when it is an organizational entry, otherwise at the package root, like the mesh
        /// import; no new package file is created. Animations are grouped by skeleton: one BioAnimSetData
        /// per group (named after the skinned mesh when the file carries one) plus one AnimSequence per
        /// animation, and an AnimSet wrapper named after the skeleton when a group holds more than one
        /// animation. glTF animations must be bound to a skinned mesh's joints; groups whose animations
        /// disagree on the set-level translation configuration are refused. Optionally copies
        /// footstep/sound/event notifies from a donor anim set, prompted per group. Returns the first
        /// BioAnimSetData created so callers can select it; null when nothing was imported.
        /// </summary>
        public static ExportEntry? ImportAnimationFromFile(WPFBase window, MeshRenderer busyFallback, IMEPackage package, IEntry parentEntry)
        {
            if (package == null)
            {
                return null;
            }
            if (package.Game == MEGame.UDK)
            {
                ShowError("The animation importer does not support UDK files;");
                return null;
            }
            var d = new OpenFileDialog
            {
                Filter = "All supported types|*.glb;*.gltf;*.psa",
                Title = "Select an animation file"
            };
            if (d.ShowDialog(window) != true)
            {
                return null;
            }
            var loaded = LoadFileAnimations(d.FileName);
            if (loaded is null)
            {
                return null;
            }
            var groups = AnimationImportExport.GroupBySkeleton(loaded);

            AnimationCompressionFormat rotationCompressionFormat = AnimationCompressionFormat.ACF_Float96NoW;
            if (!TryGetRotationCompressionFormat(window, ref rotationCompressionFormat))
            {
                return null;
            }

            var importName = Path.GetFileNameWithoutExtension(d.FileName).Replace(" ", "_");
            GltfHelper.SetBusy(window, busyFallback, "Importing animation…");
            try
            {
                ExportEntry firstImported = null;
                var refused = new List<string>();
                bool cancelled = false;
                foreach (var group in groups)
                {
                    if (!AnimationImportExport.TryResolveGroupTranslationInfo(group, out var rotationOnly, out var useTranslationBones, out var translationWarning, out var translationError))
                    {
                        refused.Add(translationError);
                        continue;
                    }
                    if (translationWarning is not null)
                    {
                        MessageBox.Show(translationWarning, "Missing Translation Info", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                    if (!PromptNotifiesDonor(window, package, parentEntry, group.MeshName ?? importName, out var notifiesDonor))
                    {
                        cancelled = true;
                        break;
                    }
                    firstImported ??= AnimationImportExport.ImportGroupAsNewAnimSetData(package, group, group.MeshName ?? importName, rotationCompressionFormat, notifiesDonor, parentEntry, rotationOnly, useTranslationBones);
                }
                if (refused.Count > 0)
                {
                    ShowError(string.Join("\n\n", refused));
                }
                if (!cancelled)
                {
                    MessageBox.Show("Done!", "Animation Import", MessageBoxButton.OK);
                }
                return firstImported;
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

        /// <summary>
        /// Replaces an existing animation export from a PSA or glTF/glb file. An AnimSequence takes one
        /// animation from the file (the only one when it holds exactly one, otherwise a prompted pick
        /// defaulted to the name match); an AnimSet/BioDynamicAnimSet is replaced wholesale from the file's
        /// skeleton group. Both refuse without editing anything when the animation can't be made to match
        /// the target's existing BioAnimSetData exactly — that data may be shared by other sequences — and
        /// point at a fresh import instead. Replaced sequences keep their SequenceName and every
        /// non-animation property.
        /// </summary>
        public static void ReplaceAnimationFromFile(WPFBase window, MeshRenderer busyFallback, IMEPackage package, ExportEntry targetExport)
        {
            if (package == null || targetExport == null)
            {
                return;
            }
            if (package.Game == MEGame.UDK)
            {
                ShowError("The animation importer does not support UDK files;");
                return;
            }
            var d = new OpenFileDialog
            {
                // single entry so the user doesn't have to pick a file type; dispatch is by extension anyway
                Filter = "All supported types|*.glb;*.gltf;*.psa",
                Title = "Select an animation file to replace from"
            };
            if (d.ShowDialog(window) != true)
            {
                return;
            }
            var loaded = LoadFileAnimations(d.FileName);
            if (loaded is null)
            {
                return;
            }
            GltfHelper.SetBusy(window, busyFallback, "Importing animation…");
            try
            {
                if (targetExport.IsA("AnimSequence"))
                {
                    ReplaceSingleSequence(window, package, targetExport, loaded);
                }
                else if (targetExport.ClassName is "AnimSet" or "BioDynamicAnimSet")
                {
                    ReplaceSequencesInSet(window, package, targetExport, loaded);
                }
                else
                {
                    ShowError("You must select an AnimSequence, AnimSet, or BioDynamicAnimSet to replace.");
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
        /// Core load plus its presentation: rejected-animation warnings and the load error go to the user
        /// here; null when nothing usable loaded.
        /// </summary>
        private static List<LoadedAnimation> LoadFileAnimations(string filePath)
        {
            var loaded = AnimationImportExport.LoadAnimations(filePath, out var rejected, out var error);
            if (rejected.Count > 0)
            {
                MessageBox.Show("These animations were rejected because their channels don't target exactly one skinned mesh's joints:\n" + string.Join("\n", rejected), "Rejected Animations", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            if (loaded is null)
            {
                ShowError(error);
            }
            return loaded;
        }

        /// <summary>
        /// Replaces one AnimSequence export with a single animation from the file: the only animation when
        /// the file holds exactly one, otherwise a prompted pick defaulted to the name match. All checking
        /// and writing is <see cref="AnimationImportExport.TryReplaceSequence"/>'s. The target's
        /// SequenceName is kept.
        /// </summary>
        private static void ReplaceSingleSequence(WPFBase window, IMEPackage package, ExportEntry targetExport, List<LoadedAnimation> fileAnimations)
        {
            var sequences = fileAnimations.Select(a => a.Sequence).ToList();
            var sequenceName = targetExport.GetProperty<NameProperty>("SequenceName")?.Value.Instanced;

            LoadedAnimation chosen;
            if (fileAnimations.Count == 1)
            {
                chosen = fileAnimations[0];
            }
            else
            {
                var match = AnimationImportExport.FindMatchingSequence(sequences, sequenceName);
                var picked = InputComboBoxDialog.GetValue(window, "Select animation from file", "Animation Selector",
                    sequences.Select(s => s.Name.Instanced), match?.Name.Instanced ?? sequences[0].Name.Instanced);
                if (picked.IsEmpty())
                {
                    return;
                }
                var source = sequences.First(s => s.Name.Instanced.Equals(picked, StringComparison.OrdinalIgnoreCase));
                chosen = fileAnimations.First(a => ReferenceEquals(a.Sequence, source));
            }

            AnimationCompressionFormat rotationCompressionFormat = AnimationCompressionFormat.ACF_Float96NoW;
            if (targetExport.GetProperties().GetProp<EnumProperty>("RotationCompressionFormat") is not EnumProperty compressionFormatEnum
                || !Enum.TryParse(compressionFormatEnum.Value, out rotationCompressionFormat))
            {
                rotationCompressionFormat = AnimationCompressionFormat.ACF_Float96NoW;
            }
            if (!TryGetRotationCompressionFormat(window, ref rotationCompressionFormat))
            {
                return;
            }

            if (!AnimationImportExport.TryReplaceSequence(package, targetExport, chosen, rotationCompressionFormat, out var refusal))
            {
                ShowError(refusal);
                return;
            }
            MessageBox.Show("Done!", "Animation Replace", MessageBoxButton.OK);
        }

        /// <summary>
        /// Whole-set replacement of an AnimSet/BioDynamicAnimSet from the file's skeleton group (prompted
        /// when the file holds several, defaulted to the one matching the set's bones). All checking and
        /// writing is <see cref="AnimationImportExport.TryReplaceSequencesInSet"/>'s.
        /// </summary>
        private static void ReplaceSequencesInSet(WPFBase window, IMEPackage package, ExportEntry targetExport, List<LoadedAnimation> fileAnimations)
        {
            var seqProp = targetExport.GetProperty<ArrayProperty<ObjectProperty>>("Sequences");
            if (seqProp is null)
            {
                ShowError("The selected anim set has no Sequences list.");
                return;
            }
            var existingSeqs = seqProp.ResolveToExports(package, new PackageCache()).Where(e => e.IsA("AnimSequence")).ToList();

            // the set's shared bone list — used to default the skeleton pick when the file holds several
            AnimationImportExport.ResolveSetBoneList(package, existingSeqs, out _, out var existingBones);

            var groups = AnimationImportExport.GroupBySkeleton(fileAnimations);
            SkeletonGroup group;
            if (groups.Count > 1)
            {
                // default to the group whose bones match the set's existing bone list when one does
                var matching = existingBones is null ? null : groups.FirstOrDefault(g => AnimationImportExport.BoneListsMatch(g.Bones, existingBones));
                var labels = groups.Select((g, i) => g.MeshName ?? $"skeleton {i + 1} ({g.Bones.Count} bones)").ToList();
                var chosen = InputComboBoxDialog.GetValue(window, "The file holds several skeletons; pick the one to replace this set with.", "Skeleton Selector",
                    labels, matching is null ? labels[0] : labels[groups.IndexOf(matching)]);
                if (chosen.IsEmpty())
                {
                    return;
                }
                group = groups[labels.IndexOf(chosen)];
            }
            else
            {
                group = groups[0];
            }

            AnimationCompressionFormat rotationCompressionFormat = AnimationCompressionFormat.ACF_Float96NoW;
            if (existingSeqs.FirstOrDefault()?.GetProperties().GetProp<EnumProperty>("RotationCompressionFormat") is EnumProperty compressionFormatEnum
                && Enum.TryParse(compressionFormatEnum.Value, out AnimationCompressionFormat existingFormat))
            {
                rotationCompressionFormat = existingFormat;
            }
            if (!TryGetRotationCompressionFormat(window, ref rotationCompressionFormat))
            {
                return;
            }

            var ok = AnimationImportExport.TryReplaceSequencesInSet(package, targetExport, group, rotationCompressionFormat, out var refusal, out int replaced, out int added, out int unlinked, out var translationWarning);
            if (translationWarning is not null)
            {
                MessageBox.Show(translationWarning, "Missing Translation Info", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            if (!ok)
            {
                ShowError(refusal);
                return;
            }
            MessageBox.Show($"Replaced {replaced} sequence(s), added {added}, unlinked {unlinked}.", "Animation Replace", MessageBoxButton.OK);
        }

        /// <summary>
        /// Asks which anim set in the package to copy notifies from for the new anim set, enumerating
        /// every AnimSet/BioDynamicAnimSet that has a non-empty Sequences list plus a none option.
        /// Defaults to the selected entry when it is an anim set, otherwise a same-named one when one
        /// exists, otherwise none; skips the prompt entirely when the package has no anim sets. Returns
        /// false only when the user cancels; donor is null when they pick none.
        /// </summary>
        private static bool PromptNotifiesDonor(WPFBase window, IMEPackage package, IEntry selectedEntry, string importName, out ExportEntry donor)
        {
            donor = null;
            var candidates = package.Exports
                .Where(e => (e.ClassName == "AnimSet" || e.ClassName == "BioDynamicAnimSet")
                    && e.GetProperty<ArrayProperty<ObjectProperty>>("Sequences") is { Count: > 0 })
                .ToList();
            if (candidates.Count == 0)
            {
                return true;
            }
            var items = new List<string> { "(None)" };
            items.AddRange(candidates.Select(c => c.ObjectNameString));
            int defaultIndex = 0;
            if (selectedEntry is ExportEntry sel && candidates.Contains(sel))
            {
                defaultIndex = candidates.IndexOf(sel) + 1;
            }
            if (defaultIndex == 0)
            {
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (candidates[i].ObjectNameString.Equals(importName, StringComparison.OrdinalIgnoreCase))
                    {
                        defaultIndex = i + 1;
                        break;
                    }
                }
            }
            var prompt = new DropdownPromptDialog("Select an anim set to copy notifies from for the new anim set.", "Select notifies donor", "Notifies donor", items, window, defaultIndex);
            prompt.ShowDialog();
            if (prompt.DialogResult != true)
            {
                return false;
            }
            int pickedIndex = items.IndexOf(prompt.Response);
            if (pickedIndex > 0)
            {
                donor = candidates[pickedIndex - 1];
            }
            return true;
        }

        private static bool SupportsAny(IEntry entry, string[] types) => types.Any(t => entry.ClassName == t || entry.IsA(t));

        private static void ShowError(string errMsg)
        {
            MessageBox.Show(errMsg, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}