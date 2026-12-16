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
    /// Unified animation import/export: one export dialog offering glTF/glb/PSA and a PSA-only import
    /// (glTF animation import is not implemented yet). Routed from the package editor context menu, the
    /// animation tool window, and the experiments menu; the file-format logic lives in GLTF/PSA itself.
    /// </summary>
    public class AnimationImportExportHelper
    {
        public static readonly string[] AnimExportTypes = ["AnimSequence", "AnimSet", "BioDynamicAnimSet"];

        public static bool CanExportAnimation(IEntry entry) => entry != null && SupportsAny(entry, AnimExportTypes);

        /// <summary>
        /// Exports the animation to a file the user picks: skeleton-only glTF/glb (reference skeleton
        /// picked from the asset database) or PSA with all of its sequences. window may be null for
        /// hosts that are not WPFBase windows, so the caller's cast yields null; busyFallback (the mesh
        /// renderer hosting the button) then carries the busy text, and dialogs simply run without an
        /// owner. Same support matrix as both exporters: every game except UDK, originals and remasters alike.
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
        /// Imports a PSA as a new AnimSet (plus its BioAnimSetData and one AnimSequence per animation)
        /// into the package, optionally copying footstep/sound/event notifies from a donor anim set.
        /// glTF animation import is not implemented yet, so PSA is the only format. window may be null
        /// for hosts that are not WPFBase windows; busyFallback then carries the busy text.
        /// </summary>
        public static void ImportAnimationFromFile(WPFBase window, MeshRenderer busyFallback, IMEPackage package, IEntry selectedEntry)
        {
            if (package == null)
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
                Filter = "PSA|*.psa",
                Title = "Select a PSA file"
            };
            if (d.ShowDialog(window) != true)
            {
                return;
            }
            var psa = PSA.FromFile(d.FileName);
            if (psa == null)
            {
                ShowError("Could not read the PSA file");
                return;
            }
            var importName = Path.GetFileNameWithoutExtension(d.FileName).Replace(" ", "_");
            if (!PromptNotifiesDonor(window, package, selectedEntry, importName, out var notifiesDonor))
            {
                return;
            }
            GltfHelper.SetBusy(window, busyFallback, "Importing PSA…");
            try
            {
                ImportPsaAsNewAnimSet(package, importName, psa, notifiesDonor);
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
        /// Creates the AnimSet, its BioAnimSetData, and one AnimSequence export per PSA animation,
        /// then copies the footstep/sound/event notifies from the donor set onto the new sequences,
        /// matching by sequence name when the donor is provided.
        /// </summary>
        private static void ImportPsaAsNewAnimSet(IMEPackage package, string name, PSA psa, ExportEntry notifiesDonor)
        {
            var animSequences = psa.GetAnimSequences();
            if (animSequences.IsEmpty())
            {
                ShowError("This PSA contains no sequences.");
                return;
            }
            // first, create a new package export
            var pkg = ExportCreator.CreatePackageExport(package, package.GetNextIndexedName(name + "_ex_a"));

            // create an animSet, animSetData, and a list of sequences, one per animation in the psa
            var animSet = ExportCreator.CreateExport(package, name, "AnimSet", pkg, indexed: false);
            var animSetData = ExportCreator.CreateExport(package, name + "_BioAnimSetData", "BioAnimSetData", pkg, indexed: false);

            animSet.WriteProperty(new ObjectProperty(animSetData, "m_pBioAnimSetData"));

            animSetData.WriteProperty(new ArrayProperty<NameProperty>(psa.Bones.Select(x => new NameProperty(x.Name)), "TrackBoneNames"));

            // not sure how important this is
            animSetData.WriteProperty(new ArrayProperty<NameProperty>([new NameProperty("Root"), new NameProperty("Prop01"), new NameProperty("Prop02")], "UseTranslationBoneNames"));

            List<ExportEntry> sequenceExports = [];
            foreach (AnimSequence seq in animSequences)
            {
                var seqExp = ExportCreator.CreateExport(package, NameReference.FromInstancedString(seq.Name), "AnimSequence", pkg, indexed: false);
                var props = seqExp.GetProperties();
                // the compression format does not matter much, so we will use the one most commonly used by vanilla meshes which is the smallest one
                seq.UpdateProps(props, package.Game, AnimationCompressionFormat.ACF_BioFixed48, forceUpdate: true);
                props.AddOrReplaceProp(new ObjectProperty(animSetData, "m_pBioAnimSetData"));
                seqExp.WriteProperties(props);
                seqExp.WriteBinary(seq);
                sequenceExports.Add(seqExp);
            }

            animSet.WriteProperty(new ArrayProperty<ObjectProperty>(sequenceExports.Select(x => (ObjectProperty)x), "Sequences"));

            // copy the footstep/sound/event notifies from the donor set onto this one
            if (notifiesDonor is null)
            {
                return;
            }
            var seqProp = notifiesDonor.GetProperty<ArrayProperty<ObjectProperty>>("Sequences");
            if (seqProp is null)
            {
                return;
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
        }

        private static bool SupportsAny(IEntry entry, string[] types) => types.Any(t => entry.ClassName == t || entry.IsA(t));

        private static void ShowError(string errMsg)
        {
            MessageBox.Show(errMsg, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}