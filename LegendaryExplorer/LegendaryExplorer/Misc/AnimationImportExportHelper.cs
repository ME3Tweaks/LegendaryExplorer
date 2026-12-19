using LegendaryExplorer.Dialogs;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.UserControls.ExportLoaderControls;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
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
using System.Windows;

namespace LegendaryExplorer.Misc
{
    /// <summary>
    /// Unified animation import/export pipeline: one export dialog offering glTF/glb/PSA, plus import-new
    /// and replace-from-file flows that route by file type (PSA or glTF/glb)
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
        /// button) then carries the busy text, and dialogs simply run without an owner. Same support matrix
        /// as both exporters: every game except UDK, originals and remasters alike.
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
                // GLB first so it is the default. PSA is the official (outdated) format, usable by old tools like UDK.
                Filter = "glTF binary|*.glb|glTF|*.gltf|PSA|*.psa",
                FileName = export.ObjectNameString
            };
            if (d.ShowDialog(window) != true)
            {
                return;
            }
            if (ResolveAnimExportSequences(package, export, out var error) is not List<AnimSequence> animSequences)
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
        /// Loads a PSA or glTF/glb file into its animations, routing by extension. Null (with an error
        /// already shown) when the file is unreadable or holds nothing usable.
        /// </summary>
        private static List<AnimSequence> LoadSequencesFromFile(string filePath)
        {
            if (Path.GetExtension(filePath).Equals(".psa", StringComparison.OrdinalIgnoreCase))
            {
                var psa = PSA.FromFile(filePath);
                if (psa == null)
                {
                    ShowError("Could not read the PSA file");
                    return null;
                }
                var psaSequences = psa.GetAnimSequences();
                if (psaSequences.IsEmpty())
                {
                    ShowError("This PSA contains no sequences.");
                    return null;
                }
                return psaSequences;
            }
            try
            {
                var gltfSequences = GLTF.ImportAnimSequencesFromGltfFile(filePath);
                if (gltfSequences.Count == 0)
                {
                    ShowError("The glTF file contains no animations with usable bone tracks.");
                    return null;
                }
                return gltfSequences;
            }
            catch (Exception ex)
            {
                ShowError(ex.FlattenException());
                return null;
            }
        }

        /// <summary>
        /// Asks which rotation compression format to write, defaulted to the current value. Cancelled
        /// prompts parse back as false. Moved here from the animation tool window so every import/replace
        /// path shares one picker.
        /// </summary>
        public static bool TryGetRotationCompressionFormat(WPFBase window, ref AnimationCompressionFormat rotationCompressionFormat)
        {
            string compressionFormatString = InputComboBoxDialog.GetValue(window, "Select desired rotation compression format", "Rotation Compression Format Selector",
                AnimSequence.ValidRotationCompressionFormats.Select(x => x.ToString()), rotationCompressionFormat.ToString());
            return Enum.TryParse(compressionFormatString, out rotationCompressionFormat);
        }

        /// <summary>
        /// Imports a PSA or glTF/glb file as a new BioAnimSetData (plus one AnimSequence per animation)
        /// directly into the package — under selectedEntry when it is an organizational entry, otherwise at
        /// the package root, like the mesh import; no new package file is created. Optionally copies
        /// footstep/sound/event notifies from a donor anim set.
        /// Returns the created BioAnimSetData so callers can select it; null when nothing was imported.
        /// window may be null for hosts that are not WPFBase windows; busyFallback then carries the busy
        /// text.
        /// </summary>
        public static ExportEntry? ImportAnimationFromFile(WPFBase window, MeshRenderer busyFallback, IMEPackage package, IEntry selectedEntry)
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
                // single entry so the user doesn't have to pick a file type; dispatch is by extension anyway
                Filter = "All supported types|*.glb;*.gltf;*.psa",
                Title = "Select an animation file"
            };
            if (d.ShowDialog(window) != true)
            {
                return null;
            }
            var animSequences = LoadSequencesFromFile(d.FileName);
            if (animSequences is null)
            {
                return null;
            }

            // Bone-name cleanup so TrackBoneNames and the sequence tracks agree; spaces become dashes.
            foreach (var seq in animSequences)
            {
                seq.Bones = [.. seq.Bones.Select(b => b.Trim().Replace(' ', '-'))];
            }

            List<AnimSequence> seqsToImport = animSequences;
            if (animSequences.Count > 1)
            {
                const string allOption = "(Import all)";
                var chosen = InputComboBoxDialog.GetValue(window, "Select which animation(s) to import", "Animation Selector",
                    animSequences.Select(s => s.Name.Instanced).Prepend(allOption), allOption);
                if (chosen.IsEmpty())
                {
                    return null;
                }
                seqsToImport = chosen == allOption ? animSequences : [animSequences.First(s => s.Name.Instanced == chosen)];
            }

            AnimationCompressionFormat rotationCompressionFormat = AnimationCompressionFormat.ACF_Float96NoW;
            if (!TryGetRotationCompressionFormat(window, ref rotationCompressionFormat))
            {
                return null;
            }

            var importName = Path.GetFileNameWithoutExtension(d.FileName).Replace(" ", "_");
            if (!PromptNotifiesDonor(window, package, selectedEntry, importName, out var notifiesDonor))
            {
                return null;
            }

            GltfHelper.SetBusy(window, busyFallback, "Importing animation…");
            try
            {
                // Resolve the set-level translation properties from the source file last, so any missing-sidecar
                // warning is the final dialog before the write
                var (rotationOnly, useTranslationBones) = ResolveTranslationTrackInfo(d.FileName, animSequences);
                var bioAnimSetData = ImportSequencesAsNewAnimSetData(package, importName, seqsToImport, rotationCompressionFormat, notifiesDonor, selectedEntry, rotationOnly, useTranslationBones);
                MessageBox.Show("Done!", "Animation Import", MessageBoxButton.OK);
                return bioAnimSetData;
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
        /// Replaces an existing animation export from a PSA or glTF/glb file: an AnimSequence takes one
        /// animation from the file (name-matched first, prompted when the file holds several and nothing
        /// matches), validated and reordered against its existing TrackBoneNames; an
        /// AnimSet/BioDynamicAnimSet replaces every sequence whose name matches one in the file. Replaced
        /// sequences keep their SequenceName and every non-animation property. window may be null for
        /// hosts that are not WPFBase windows; busyFallback then carries the busy text.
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
            var animSequences = LoadSequencesFromFile(d.FileName);
            if (animSequences is null)
            {
                return;
            }
            GltfHelper.SetBusy(window, busyFallback, "Importing animation…");
            try
            {
                if (targetExport.IsA("AnimSequence"))
                {
                    ReplaceSingleSequence(window, package, targetExport, animSequences);
                }
                else if (targetExport.ClassName is "AnimSet" or "BioDynamicAnimSet")
                {
                    ReplaceSequencesInSet(window, package, targetExport, animSequences);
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
        /// Replaces one AnimSequence export with a single animation from the file. The source is the
        /// name match when there is one, the only animation when the file holds exactly one, and a prompted
        /// pick otherwise. Tracks are validated and reordered against the existing TrackBoneNames through
        /// the sequence's m_pBioAnimSetData when that resolves, and the target's SequenceName is kept.
        /// </summary>
        private static void ReplaceSingleSequence(WPFBase window, IMEPackage package, ExportEntry targetExport, List<AnimSequence> fileSequences)
        {
            var props = targetExport.GetProperties();

            var sequenceName = targetExport.GetProperty<NameProperty>("SequenceName")?.Value.Instanced;
            var source = FindMatchingSequence(fileSequences, sequenceName);
            if (source is null && fileSequences.Count > 1)
            {
                var chosen = InputComboBoxDialog.GetValue(window, "Select animation from file", "Animation Selector",
                    fileSequences.Select(s => s.Name.Instanced), fileSequences[0].Name.Instanced);
                if (chosen.IsEmpty())
                {
                    return;
                }
                source = fileSequences.First(s => s.Name.Instanced == chosen);
            }
            if (source is null)
            {
                ShowError($"The file has no animation matching \"{targetExport.ObjectNameString}\". Available animations: {string.Join(", ", fileSequences.Select(x => x.Name.Instanced))}");
                return;
            }

            // Validate and reorder against the existing TrackBoneNames when the anim set data resolves;
            // without it there is nothing to check against, so the replace proceeds unchecked.
            if (props.GetProp<ObjectProperty>("m_pBioAnimSetData") is { Value: > 0 } bioAnimSetProp
                && package.TryGetUExport(bioAnimSetProp.Value, out ExportEntry bioAnimSetData)
                && bioAnimSetData.GetProperty<ArrayProperty<NameProperty>>("TrackBoneNames") is { } trackNames)
            {
                var existingBones = trackNames.Select(nameProp => nameProp.Value.Instanced).ToList();
                if (!existingBones.SequenceEqual(source.Bones))
                {
                    if (existingBones.Except(source.Bones).ToList() is { Count: > 0 } missingBones)
                    {
                        ShowError($"This file is missing these bones:\n{string.Join(", ", missingBones)}");
                        return;
                    }
                    var nameToTrack = new Dictionary<string, AnimTrack>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < source.Bones.Count; i++)
                    {
                        nameToTrack[source.Bones[i]] = source.RawAnimationData[i];
                    }
                    source.RawAnimationData = [.. existingBones.Select(b => nameToTrack[b])];
                    source.Bones = existingBones.Clone();
                }
            }

            if (props.GetProp<EnumProperty>("RotationCompressionFormat") is not EnumProperty compressionFormatEnum
                || !Enum.TryParse(compressionFormatEnum.Value, out AnimationCompressionFormat rotationCompressionFormat))
            {
                rotationCompressionFormat = AnimationCompressionFormat.ACF_Float96NoW;
            }
            if (!TryGetRotationCompressionFormat(window, ref rotationCompressionFormat))
            {
                return;
            }

            var originalSeqName = props.GetProp<NameProperty>("SequenceName");
            source.UpdateProps(props, package.Game, rotationCompressionFormat, forceUpdate: true);
            if (originalSeqName != null)
            {
                props.AddOrReplaceProp(originalSeqName);
            }
            targetExport.WriteProperties(props);
            targetExport.WriteBinary(source);
            MessageBox.Show("Done!", "Animation Replace", MessageBoxButton.OK);
        }

        /// <summary>
        /// Replaces every sequence of an AnimSet/BioDynamicAnimSet whose name matches one in the file,
        /// each keeping its own SequenceName. One compression format is asked for the whole set, defaulted
        /// from the first matched sequence's existing value. ResolveToExports handles cross-package
        /// references (BioDynamicAnimSets often point at the global anim set's package) and filters out
        /// unresolved entries.
        /// </summary>
        private static void ReplaceSequencesInSet(WPFBase window, IMEPackage package, ExportEntry targetExport, List<AnimSequence> fileSequences)
        {
            var seqProp = targetExport.GetProperty<ArrayProperty<ObjectProperty>>("Sequences");
            if (seqProp is null)
            {
                ShowError("The selected anim set has no Sequences list.");
                return;
            }
            var matches = new List<(ExportEntry SeqExport, AnimSequence Source)>();
            foreach (var seqExport in seqProp.ResolveToExports(package, new PackageCache()))
            {
                if (!seqExport.IsA("AnimSequence"))
                {
                    continue;
                }
                var match = FindMatchingSequence(fileSequences, seqExport.GetProperty<NameProperty>("SequenceName")?.Value.Instanced);
                if (match is not null)
                {
                    matches.Add((seqExport, match));
                }
            }
            if (matches.Count == 0)
            {
                ShowError($"None of the sequences matched animations in the file. Available animations: {string.Join(", ", fileSequences.Select(x => x.Name.Instanced))}");
                return;
            }

            AnimationCompressionFormat rotationCompressionFormat = AnimationCompressionFormat.ACF_Float96NoW;
            if (matches[0].SeqExport.GetProperties().GetProp<EnumProperty>("RotationCompressionFormat") is EnumProperty compressionFormatEnum
                && Enum.TryParse(compressionFormatEnum.Value, out AnimationCompressionFormat existingFormat))
            {
                rotationCompressionFormat = existingFormat;
            }
            if (!TryGetRotationCompressionFormat(window, ref rotationCompressionFormat))
            {
                return;
            }

            var replacedNames = new List<string>();
            foreach (var (seqExport, source) in matches)
            {
                var props = seqExport.GetProperties();
                var originalSeqName = props.GetProp<NameProperty>("SequenceName");
                source.UpdateProps(props, package.Game, rotationCompressionFormat, forceUpdate: true);
                if (originalSeqName != null)
                {
                    props.AddOrReplaceProp(originalSeqName);
                }
                seqExport.WriteProperties(props);
                seqExport.WriteBinary(source);
                replacedNames.Add(originalSeqName?.Value.Instanced ?? seqExport.ObjectNameString);
            }
            MessageBox.Show($"Replaced {replacedNames.Count} sequence(s): {string.Join(", ", replacedNames)}.", "Animation Replace", MessageBoxButton.OK);
        }

        private static AnimSequence FindMatchingSequence(List<AnimSequence> animSequences, string sequenceName)
        {
            if (string.IsNullOrEmpty(sequenceName))
            {
                // A nameless target takes the file's animation only when there is exactly one to choose from.
                return animSequences.Count == 1 ? animSequences[0] : null;
            }
            return animSequences.FirstOrDefault(x => x.Name.Instanced.Equals(sequenceName, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Every AnimSequence an anim export contributes to one file: the AnimSequence itself or an
        /// AnimSet/BioDynamicAnimSet's Sequences list. Null with a human-readable error when nothing could be resolved.
        /// </summary>
        public static List<AnimSequence> ResolveAnimExportSequences(IMEPackage package, ExportEntry export, out string error)
        {
            error = null;
            var animSequences = new List<AnimSequence>();
            if (export.IsA("AnimSet"))
            {
                // ResolveToExports handles cross-package references (BioDynamicAnimSets often point at the
                // global anim set's package) and filters out unresolved entries.
                var seqProp = export.GetProperty<ArrayProperty<ObjectProperty>>("Sequences");
                if (seqProp is not null)
                {
                    foreach (var seqExport in seqProp.ResolveToExports(package, new PackageCache()))
                    {
                        if (seqExport.IsA("AnimSequence"))
                        {
                            animSequences.Add(seqExport.GetBinaryData<AnimSequence>());
                        }
                    }
                }
            }
            else if (ObjectBinary.From(export) is AnimSequence singleSequence)
            {
                animSequences.Add(singleSequence);
            }
            else
            {
                error = "Could not load the AnimSequence binary data.";
                return null;
            }
            if (animSequences.Count == 0)
            {
                error = "Could not load any animations.";
                return null;
            }
            return animSequences;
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

        /// <summary>
        /// Resolves the set-level translation-track properties for an import. glTF is exact: the exporter
        /// only writes translation channels for bones that pass GetPositionTrackFilter, so bones carrying a
        /// non-empty position track are precisely the whitelist. PSA cannot carry the info in the binary at
        /// all — the .config sidecar's [RemoveTracks] lines are the only carrier; when it is absent we fall
        /// back to the common Root/Prop01/Prop02 guess and warn, recommending glTF instead.
        /// </summary>
        private static (bool RotationOnly, List<string> UseTranslationBones) ResolveTranslationTrackInfo(string filePath, List<AnimSequence> animSequences)
        {
            List<string> allBones = animSequences[0].Bones;
            if (Path.GetExtension(filePath).Equals(".psa", StringComparison.OrdinalIgnoreCase))
            {
                string configPath = Path.ChangeExtension(filePath, ".config");
                if (File.Exists(configPath))
                {
                    // entries look like "AnimName.boneIndex=trans"; the bone is removed in EVERY animation
                    // listed, so aggregate across the file — the properties are set-level anyway
                    var removedBones = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string line in File.ReadLines(configPath))
                    {
                        string trimmed = line.Trim();
                        if (!trimmed.EndsWith("=trans", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith('['))
                        {
                            continue;
                        }
                        int equalsIndex = trimmed.IndexOf('=');
                        int dotIndex = trimmed.LastIndexOf('.', equalsIndex - 1);
                        if (dotIndex < 0 || !int.TryParse(trimmed[(dotIndex + 1)..equalsIndex], out int boneIndex)
                            || boneIndex < 0 || boneIndex >= allBones.Count)
                        {
                            continue;
                        }
                        removedBones.Add(allBones[boneIndex]);
                    }
                    return MakeTranslationInfo([.. allBones.Where(b => !removedBones.Contains(b))], allBones.Count);
                }
                MessageBox.Show("The PSA file has no matching .config sidecar, so per-bone translation tracks cannot be reconstructed.\nImported animations will assume only Root, Prop01 and Prop02 use translation tracks.\nExporting the source animation as glTF preserves this information exactly.", "Missing Translation Info", MessageBoxButton.OK, MessageBoxImage.Warning);
                return (true, ["Root", "Prop01", "Prop02"]);
            }
            // glTF: bones with position data are exactly the bones that should use animated translation
            var translatingBones = new List<string>();
            for (int i = 0; i < allBones.Count && i < animSequences[0].RawAnimationData.Count; i++)
            {
                if (animSequences[0].RawAnimationData[i].Positions.Count > 0)
                {
                    translatingBones.Add(allBones[i]);
                }
            }
            return MakeTranslationInfo(translatingBones, allBones.Count);
        }

        // A fully-translating set reads truer as rotationOnly=false with an empty whitelist; otherwise the
        // whitelist form. Both reproduce the source filter exactly (see GetPositionTrackFilter).
        private static (bool RotationOnly, List<string> UseTranslationBones) MakeTranslationInfo(List<string> useTranslationBones, int boneCount)
            => useTranslationBones.Count == boneCount ? (false, []) : (true, useTranslationBones);

        /// <summary>
        /// Creates the BioAnimSetData and one AnimSequence export per given sequence directly in the current
        /// package — under parentEntry when provided (same organizational-entry semantics as the mesh import),
        /// otherwise at the package root; no new package file is created. Writes the set-level translation
        /// properties (bAnimRotationOnly + UseTranslationBoneNames) resolved by
        /// <see cref="ResolveTranslationTrackInfo"/> from the source file, then copies the footstep/sound/event
        /// notifies from the donor set onto the new sequences, matching by sequence name when the donor is
        /// provided. Returns the BioAnimSetData.
        /// </summary>
        private static ExportEntry ImportSequencesAsNewAnimSetData(IMEPackage package, string name, List<AnimSequence> animSequences, AnimationCompressionFormat rotationCompressionFormat, ExportEntry notifiesDonor, IEntry parentEntry, bool rotationOnly, List<string> useTranslationBones)
        {
            // create the anim set data and one sequence per animation in this package; the game references
            // animations by the BioAnimSetData, so no AnimSet wrapper is created. GetNextIndexedName keeps
            // names collision-free so repeated imports don't clobber existing exports.
            var bioAnimSetData = ExportCreator.CreateExport(package, package.GetNextIndexedName(name), "BioAnimSetData", parentEntry, indexed: false);

            bioAnimSetData.WriteProperty(new ArrayProperty<NameProperty>(animSequences[0].Bones.Select(b => new NameProperty(b)), "TrackBoneNames"));

            // set-level translation semantics: rotation-only animations whitelist the bones that DO use
            // animated positions; a fully-translating animation flips the flag instead (behaviorally equal,
            // but reads truer in editors). ForceMeshTranslationBoneNames stays absent — an empty blacklist
            // is the default, and the whitelist form reproduces any source triple exactly.
            bioAnimSetData.WriteProperty(new BoolProperty(rotationOnly, "bAnimRotationOnly"));
            bioAnimSetData.WriteProperty(new ArrayProperty<NameProperty>(useTranslationBones.Select(b => new NameProperty(b)), "UseTranslationBoneNames"));

            var sequenceExports = new List<ExportEntry>();
            foreach (AnimSequence seq in animSequences)
            {
                var seqExp = ExportCreator.CreateExport(package, package.GetNextIndexedName(NameReference.FromInstancedString(seq.Name)), "AnimSequence", parentEntry, indexed: false);
                var props = seqExp.GetProperties();
                seq.UpdateProps(props, package.Game, rotationCompressionFormat, forceUpdate: true);
                props.AddOrReplaceProp(new ObjectProperty(bioAnimSetData, "m_pBioAnimSetData"));
                seqExp.WriteProperties(props);
                seqExp.WriteBinary(seq);
                sequenceExports.Add(seqExp);
            }

            // copy the footstep/sound/event notifies from the donor set onto this one
            if (notifiesDonor is null)
            {
                return bioAnimSetData;
            }
            var seqProp = notifiesDonor.GetProperty<ArrayProperty<ObjectProperty>>("Sequences");
            if (seqProp is null)
            {
                return bioAnimSetData;
            }
            var originalSequences = seqProp.Select(x => x.ResolveToExport(package, new PackageCache()));
            foreach (var seq in sequenceExports)
            {
                var seqName = seq.GetProperty<NameProperty>("SequenceName").Value;
                var correspondingSequence = originalSequences.FirstOrDefault(x => x?.GetProperty<NameProperty>("SequenceName").Value == seqName);
                if (correspondingSequence == null)
                {
                    continue;
                }
                var originalNotifies = correspondingSequence.GetProperty<ArrayProperty<StructProperty>>("Notifies");
                if (originalNotifies == null)
                {
                    continue;
                }
                var notifies = new ArrayProperty<StructProperty>("Notifies");
                foreach (var notify in originalNotifies)
                {
                    var newEntry = EntryCloner.CloneTree(notify.GetProp<ObjectProperty>("Notify").ResolveToEntry(package), false);
                    newEntry.Parent = seq;
                    var newNotify = notify.DeepClone();
                    newNotify.Properties.AddOrReplaceProp(new ObjectProperty(newEntry, "Notify"));
                    notifies.Add(newNotify);
                }
                seq.WriteProperty(notifies);
            }
            return bioAnimSetData;
        }

        private static bool SupportsAny(IEntry entry, string[] types) => types.Any(t => entry.ClassName == t || entry.IsA(t));

        private static void ShowError(string errMsg)
        {
            MessageBox.Show(errMsg, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}