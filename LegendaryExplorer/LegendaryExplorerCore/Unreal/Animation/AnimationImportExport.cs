using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LegendaryExplorerCore.Unreal.Animation;

/// <summary>
/// One animation loaded from a file, plus the skinned mesh it's bound to (null for PSA, where
/// animations group by bone list instead) and the source file path (PSA sidecars derive from it). Fill
/// adds rest-pose keys to empty track components and must run only after translation-track info is
/// resolved from the raw tracks (null for PSA, which carries no fill).
/// </summary>
public sealed record LoadedAnimation(AnimSequence Sequence, string MeshName, string FilePath, GLTF.GltfRestPoseFill Fill);

/// <summary>A skeleton group: the animations sharing one bone list. Imports as one BioAnimSetData,
/// plus an AnimSet wrapper named after the skeleton when the group holds more than one animation.</summary>
public sealed class SkeletonGroup
{
    public string MeshName;
    /// <summary>The file the group's animations were loaded from; PSA sidecar paths derive from it.</summary>
    public string FilePath;
    public List<string> Bones = [];
    public List<AnimSequence> Sequences = [];
    /// <summary>Rest-pose completion for glTF groups (null for PSA): applied to the group's
    /// sequences once their set-level translation info is resolved from the raw tracks.</summary>
    public GLTF.GltfRestPoseFill Fill;
}

/// <summary>Outcome of a one-shot file import: what was written plus everything a host needs to report —
/// load rejections, refused groups, informational warnings, and the fatal load error (null when the load
/// succeeded).</summary>
public sealed record AnimationImportResult(List<ExportEntry> ImportedAnimSets, List<string> RejectedAnimations, List<string> RefusedGroups, List<string> Warnings, string Error);

/// <summary>
/// The animation import/export pipeline shared by every host application: loading PSA and glTF/glb
/// files, grouping animations by skeleton, resolving the set-level translation configuration
/// (bAnimRotationOnly / UseTranslationBoneNames), completing empty track components with rest-pose
/// keys, and writing AnimSequence/AnimSet/BioAnimSetData exports into a package. Hosts own the user
/// interface — dialogs, busy indicators, error presentation — and call these methods in order;
/// programmatic callers (other applications built on LegendaryExplorerCore) can drive the whole flow
/// without duplicating any of it, starting at <see cref="ImportAnimationsFromFile"/>.
/// </summary>
/// <remarks>
/// Ordering invariant: translation-track info must always be resolved from the RAW tracks before any
/// rest-pose fill runs. The fill gives every joint a position key, which would otherwise read as
/// "every bone uses translation" and distort animations retargeted between differently-proportioned
/// armatures. <see cref="ImportGroupAsNewAnimSetData"/>, <see cref="TryReplaceSequence"/> and
/// <see cref="TryReplaceSequencesInSet"/> apply the fill internally after their own validation, so
/// callers that resolve info first cannot get the order wrong.
/// </remarks>
public static class AnimationImportExport
{
    /// <summary>
    /// Loads a PSA or glTF/glb file into its animations, routing by extension (anything that isn't a
    /// .psa is attempted as glTF). glTF animations come bound to their skinned mesh; animations whose
    /// channels don't target exactly one skinned mesh's joints are listed in <paramref name="rejected"/>
    /// (non-fatal — hosts surface them as warnings). Null with <paramref name="error"/> set when the
    /// file can't be read or holds nothing usable; hosts surface the error rather than throwing.
    /// </summary>
    public static List<LoadedAnimation> LoadAnimations(string filePath, out List<string> rejected, out string error)
    {
        rejected = [];
        error = null;
        try
        {
            if (Path.GetExtension(filePath).Equals(".psa", StringComparison.OrdinalIgnoreCase))
            {
                var psa = PSA.FromFile(filePath);
                if (psa == null)
                {
                    error = "Could not read the PSA file";
                    return null;
                }
                var psaSequences = psa.GetAnimSequences();
                if (psaSequences.Count == 0)
                {
                    error = "This PSA contains no sequences.";
                    return null;
                }
                return [.. psaSequences.Select(s => new LoadedAnimation(s, null, filePath, null))];
            }
            var imported = GLTF.ImportAnimSequencesFromGltfFileWithSkins(filePath, out rejected);
            if (imported.Count == 0)
            {
                error = "The glTF file contains no animations bound to a skinned mesh with usable bone tracks.";
                return null;
            }
            return [.. imported.Select(i => new LoadedAnimation(i.Sequence, i.MeshName, filePath, i.Fill))];
        }
        catch (Exception ex)
        {
            error = ex.FlattenException();
            return null;
        }
    }

    /// <summary>Groups the loaded animations by skeleton: glTF animations by their skinned mesh, PSA ones
    /// by exact bone list. Bone names are cleaned (trimmed, spaces become dashes) as part of this.</summary>
    public static List<SkeletonGroup> GroupBySkeleton(List<LoadedAnimation> loaded)
    {
        var groups = new List<SkeletonGroup>();
        foreach (var (seq, meshName, filePath, fill) in loaded)
        {
            CleanupBones(seq);
            SkeletonGroup group = meshName is not null
                ? groups.FirstOrDefault(g => string.Equals(g.MeshName, meshName, StringComparison.OrdinalIgnoreCase))
                : groups.FirstOrDefault(g => g.MeshName is null && BoneListsMatch(g.Bones, seq.Bones));
            if (group is null)
            {
                group = new SkeletonGroup { MeshName = meshName, FilePath = filePath, Bones = [.. seq.Bones], Fill = fill };
                groups.Add(group);
            }
            else
            {
                group.Fill ??= fill;
            }
            group.Sequences.Add(seq);
        }
        return groups;
    }

    /// <summary>Bone-name cleanup so TrackBoneNames and the sequence tracks agree; spaces become dashes.</summary>
    public static void CleanupBones(AnimSequence seq) => seq.Bones = [.. seq.Bones.Select(b => b.Trim().Replace(' ', '-'))];

    public static bool BoneListsMatch(List<string> a, List<string> b)
        => a.Count == b.Count && a.Zip(b).All(p => string.Equals(p.First, p.Second, StringComparison.OrdinalIgnoreCase));

    /// <summary>Finds the file animation matching a target's SequenceName: a nameless target takes the
    /// file's animation only when there is exactly one to choose from.</summary>
    public static AnimSequence FindMatchingSequence(List<AnimSequence> animSequences, string sequenceName)
    {
        if (string.IsNullOrEmpty(sequenceName))
        {
            return animSequences.Count == 1 ? animSequences[0] : null;
        }
        return animSequences.FirstOrDefault(x => x.Name.Instanced.Equals(sequenceName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Resolves the group-level translation-track properties. glTF is exact: the exporter only writes
    /// translation channels for bones that pass GetPositionTrackFilter, so bones carrying a non-empty
    /// position track are precisely the whitelist — required to agree across the group, since one
    /// BioAnimSetData describes every animation in it. PSA cannot carry the info in the binary at all:
    /// the .config sidecar's [RemoveTracks] lines are the only carrier, resolved against each
    /// animation's own bone list; when it is absent <paramref name="warning"/> carries the fallback note
    /// (Root/Prop01/Prop02 assumed) for hosts to surface, recommending glTF instead. False with
    /// <paramref name="error"/> set when the group's animations disagree and can't share one
    /// set-level configuration.
    /// </summary>
    public static bool TryResolveGroupTranslationInfo(SkeletonGroup group, out bool rotationOnly, out List<string> useTranslationBones, out string warning, out string error)
    {
        rotationOnly = false;
        useTranslationBones = [];
        warning = null;
        error = null;
        var perSequence = new List<(bool RotationOnly, List<string> TranslationBones)>();
        if (Path.GetExtension(group.FilePath).Equals(".psa", StringComparison.OrdinalIgnoreCase))
        {
            string configPath = Path.ChangeExtension(group.FilePath, ".config");
            if (!File.Exists(configPath))
            {
                warning = "The PSA file has no matching .config sidecar, so per-bone translation tracks cannot be reconstructed.\nImported animations will assume only Root, Prop01 and Prop02 use translation tracks.\nExporting the source animation as glTF preserves this information exactly.";
                perSequence.Add(MakeTranslationInfo(["Root", "Prop01", "Prop02"], group.Bones.Count));
            }
            else
            {
                // entries look like "AnimName.boneIndex=trans"; only this animation's lines apply, and
                // the group has to agree on the result to share one set-level configuration
                foreach (var seq in group.Sequences)
                {
                    var removed = PSA.ReadRemovedTranslationIndices(configPath, seq.Name.Instanced, seq.Bones.Count);
                    perSequence.Add(MakeTranslationInfo([.. seq.Bones.Where((b, i) => !removed.Contains(i))], seq.Bones.Count));
                }
            }
        }
        else
        {
            // glTF: bones with position data are exactly the bones that should use animated translation
            foreach (var seq in group.Sequences)
            {
                var translatingBones = new List<string>();
                for (int i = 0; i < seq.Bones.Count && i < seq.RawAnimationData.Count; i++)
                {
                    if (seq.RawAnimationData[i].Positions is { Count: > 0 })
                    {
                        translatingBones.Add(seq.Bones[i]);
                    }
                }
                perSequence.Add(MakeTranslationInfo(translatingBones, seq.Bones.Count));
            }
        }
        if (perSequence.Count == 1)
        {
            (rotationOnly, useTranslationBones) = perSequence[0];
            return true;
        }
        var first = perSequence[0];
        foreach (var (seqRotationOnly, seqTranslationBones) in perSequence.Skip(1))
        {
            if (seqRotationOnly != first.RotationOnly
                || !seqTranslationBones.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(first.Item2.ToHashSet(StringComparer.OrdinalIgnoreCase)))
            {
                error = "The animations in this skeleton group disagree on which bones use translation tracks, so a single set-level configuration can't represent them. Import them separately instead.";
                return false;
            }
        }
        (rotationOnly, useTranslationBones) = first;
        return true;
    }

    /// <summary>The translation whitelist for one animation as far as the file can state it: glTF from
    /// the position tracks present, PSA from the sidecar's [RemoveTracks] lines for that animation
    /// name. False when the file carries no verifiable info (PSA without a sidecar), so callers skip
    /// the check rather than refuse on a guess.</summary>
    public static bool TryComputeSourceTranslationInfo(LoadedAnimation source, out List<string> translationBones)
    {
        translationBones = [];
        if (Path.GetExtension(source.FilePath).Equals(".psa", StringComparison.OrdinalIgnoreCase))
        {
            string configPath = Path.ChangeExtension(source.FilePath, ".config");
            if (!File.Exists(configPath))
            {
                return false;
            }
            var removed = PSA.ReadRemovedTranslationIndices(configPath, source.Sequence.Name.Instanced, source.Sequence.Bones.Count);
            translationBones = [.. source.Sequence.Bones.Where((b, i) => !removed.Contains(i))];
            return true;
        }
        for (int i = 0; i < source.Sequence.Bones.Count && i < source.Sequence.RawAnimationData.Count; i++)
        {
            if (source.Sequence.RawAnimationData[i].Positions is { Count: > 0 })
            {
                translationBones.Add(source.Sequence.Bones[i]);
            }
        }
        return true;
    }

    // A fully-translating set reads truer as rotationOnly=false with an empty whitelist; otherwise the
    // whitelist form. Both reproduce the source filter exactly (see GetPositionTrackFilter).
    public static (bool RotationOnly, List<string> UseTranslationBones) MakeTranslationInfo(List<string> useTranslationBones, int boneCount)
        => useTranslationBones.Count == boneCount ? (false, []) : (true, useTranslationBones);

    /// <summary>The set's shared BioAnimSetData and bone list as far as its sequence exports resolve —
    /// the invariant a replace has to preserve. When nothing resolves both stay null: there is no shared
    /// data to protect, and callers proceed unchecked.</summary>
    public static void ResolveSetBoneList(IMEPackage package, List<ExportEntry> existingSeqs, out ExportEntry bioData, out List<string> existingBones)
    {
        bioData = null;
        existingBones = null;
        foreach (var seqExport in existingSeqs)
        {
            if (seqExport.GetProperty<ObjectProperty>("m_pBioAnimSetData") is { Value: > 0 } dataProp
                && package.TryGetUExport(dataProp.Value, out ExportEntry data)
                && data.GetProperty<ArrayProperty<NameProperty>>("TrackBoneNames") is { } trackNames)
            {
                bioData = data;
                existingBones = [.. trackNames.Select(n => n.Value.Instanced)];
                return;
            }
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
    /// Creates one skeleton group as new animation data directly in the current package — under
    /// parentEntry when provided (same organizational-entry semantics as the mesh import), otherwise at
    /// the package root; no new package file is created. A BioAnimSetData named "baseName_BioAnimSetData"
    /// plus one AnimSequence export per animation; when the group holds more than one animation, an
    /// AnimSet wrapper named after the skeleton (the game usually references animations through the set)
    /// linking them all and the data. GetNextIndexedName keeps names collision-free so repeated imports
    /// don't clobber existing exports. Writes the set-level translation properties passed by the caller —
    /// resolve them from the RAW tracks first (see TryResolveGroupTranslationInfo), then
    /// this method completes the group's empty track components with rest-pose keys, so the fill can
    /// never erase the distinction between animating and static bones. Then copies the
    /// footstep/sound/event notifies from the donor set onto the new sequences, matching by sequence
    /// name when the donor is provided. Returns the BioAnimSetData.
    /// </summary>
    public static ExportEntry ImportGroupAsNewAnimSetData(IMEPackage package, SkeletonGroup group, string baseName, AnimationCompressionFormat rotationCompressionFormat, ExportEntry notifiesDonor, IEntry parentEntry, bool rotationOnly, List<string> useTranslationBones)
    {
        // The caller resolved rotationOnly/useTranslationBones from the raw tracks; only now may the
        // empty components be filled (see the class remarks).
        if (group.Fill is not null)
        {
            foreach (var seq in group.Sequences)
            {
                group.Fill.Complete(seq);
            }
        }

        var bioAnimSetData = ExportCreator.CreateExport(package, package.GetNextIndexedName(baseName + "_BioAnimSetData"), "BioAnimSetData", parentEntry, indexed: false);

        bioAnimSetData.WriteProperty(new ArrayProperty<NameProperty>(group.Bones.Select(b => new NameProperty(b)), "TrackBoneNames"));

        // set-level translation semantics: rotation-only animations whitelist the bones that DO use
        // animated positions; a fully-translating animation flips the flag instead (behaviorally equal,
        // but reads truer in editors). ForceMeshTranslationBoneNames stays absent — an empty blacklist
        // is the default, and the whitelist form reproduces any source triple exactly.
        bioAnimSetData.WriteProperty(new BoolProperty(rotationOnly, "bAnimRotationOnly"));
        bioAnimSetData.WriteProperty(new ArrayProperty<NameProperty>(useTranslationBones.Select(b => new NameProperty(b)), "UseTranslationBoneNames"));

        var sequenceExports = new List<ExportEntry>();
        foreach (AnimSequence seq in group.Sequences)
        {
            var seqExp = ExportCreator.CreateExport(package, package.GetNextIndexedName(NameReference.FromInstancedString(seq.Name)), "AnimSequence", parentEntry, indexed: false);
            var props = seqExp.GetProperties();
            seq.UpdateProps(props, package.Game, rotationCompressionFormat, forceUpdate: true);
            props.AddOrReplaceProp(new ObjectProperty(bioAnimSetData, "m_pBioAnimSetData"));
            seqExp.WriteProperties(props);
            seqExp.WriteBinary(seq);
            sequenceExports.Add(seqExp);
        }

        // an AnimSet wrapper when the group holds more than one animation: this is how the game usually
        // references animations; it can be removed if not needed. The wrapper points at the same
        // BioAnimSetData its sequences do.
        if (sequenceExports.Count > 1)
        {
            var animSet = ExportCreator.CreateExport(package, package.GetNextIndexedName(group.MeshName ?? "AnimSet"), "AnimSet", parentEntry, indexed: false);
            var sequencesProp = new ArrayProperty<ObjectProperty>("Sequences");
            foreach (var seqExp in sequenceExports)
            {
                sequencesProp.Add(new ObjectProperty(seqExp.UIndex));
            }
            animSet.WriteProperty(sequencesProp);
            animSet.WriteProperty(new ObjectProperty(bioAnimSetData, "m_pBioAnimSetData"));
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

    /// <summary>
    /// Replaces one AnimSequence export with a single animation from a file. Refuses without editing
    /// anything when the animation can't be made to match the target's existing BioAnimSetData exactly
    /// (bone names, and the translation configuration when the file can state it), since that data may
    /// be shared by other sequences; a fresh import plus repointing is the answer. The target's
    /// SequenceName is kept. Returns false with the refusal reason; true on success.
    /// </summary>
    public static bool TryReplaceSequence(IMEPackage package, ExportEntry targetExport, LoadedAnimation animation, AnimationCompressionFormat rotationCompressionFormat, out string refusal)
    {
        refusal = null;
        var props = targetExport.GetProperties();
        AnimSequence source = animation.Sequence;
        CleanupBones(source);

        // refuse rather than edit shared set data: the animation has to be representable by the target's
        // existing BioAnimSetData exactly. Without resolvable set data there is nothing shared to
        // protect, so the replace proceeds unchecked as before.
        if (props.GetProp<ObjectProperty>("m_pBioAnimSetData") is { Value: > 0 } bioAnimSetProp
            && package.TryGetUExport(bioAnimSetProp.Value, out ExportEntry bioAnimSetData)
            && bioAnimSetData.GetProperty<ArrayProperty<NameProperty>>("TrackBoneNames") is { } trackNames)
        {
            var existingBones = trackNames.Select(nameProp => nameProp.Value.Instanced).ToList();
            if (existingBones.Except(source.Bones, StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } missingBones)
            {
                refusal = $"This file is missing these bones:\n{string.Join(", ", missingBones)}\n\nReplace refuses to edit a BioAnimSetData that other animations may share. Import the animation fresh and repoint references to the new data instead.";
                return false;
            }

            // Resolve the file's translation configuration BEFORE reordering: PSA sidecar bone indices
            // name bones in the file's own order, so the info has to be read against the file's bone
            // list (the glTF track scan is order-independent, but resolving first keeps both sources
            // agreeing on which bone list the info describes).
            if (TryComputeSourceTranslationInfo(animation, out var srcTranslationBones))
            {
                // The replace writes the animation onto the target's bone list; tracks for bones the
                // target doesn't have are dropped by the reorder below, so the whitelist describes
                // only what gets written.
                var writtenTranslationBones = srcTranslationBones.Where(b => existingBones.Any(e => string.Equals(e, b, StringComparison.OrdinalIgnoreCase))).ToList();
                var (expectedRotationOnly, expectedTranslationBones) = MakeTranslationInfo(writtenTranslationBones, existingBones.Count);
                var existingRotationOnly = bioAnimSetData.GetProperty<BoolProperty>("bAnimRotationOnly")?.Value ?? false;
                var existingTranslationBones = bioAnimSetData.GetProperty<ArrayProperty<NameProperty>>("UseTranslationBoneNames") is { } existingNames
                    ? existingNames.Select(n => n.Value.Instanced).ToList()
                    : [];
                if (expectedRotationOnly != existingRotationOnly
                    || !expectedTranslationBones.ToHashSet(StringComparer.OrdinalIgnoreCase)
                        .SetEquals(existingTranslationBones.ToHashSet(StringComparer.OrdinalIgnoreCase)))
                {
                    refusal = "This animation's translation-track configuration doesn't match the target's BioAnimSetData, and replace refuses to edit data other animations may share. Import the animation fresh and repoint references to the new data instead.";
                    return false;
                }
            }

            var nameToTrack = new Dictionary<string, AnimTrack>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < source.Bones.Count; i++)
            {
                nameToTrack[source.Bones[i]] = source.RawAnimationData[i];
            }
            source.RawAnimationData = [.. existingBones.Select(b => nameToTrack[b])];
            source.Bones = [.. existingBones];
        }

        // Translation config was read from the raw tracks; the rest-pose fill (which gives every joint
        // position keys) is safe now.
        animation.Fill?.Complete(source);

        var originalSeqName = props.GetProp<NameProperty>("SequenceName");
        source.UpdateProps(props, package.Game, rotationCompressionFormat, forceUpdate: true);
        if (originalSeqName != null)
        {
            props.AddOrReplaceProp(originalSeqName);
        }
        targetExport.WriteProperties(props);
        targetExport.WriteBinary(source);
        return true;
    }

    /// <summary>
    /// Whole-set replacement of an AnimSet/BioDynamicAnimSet from the file's skeleton group: refuses
    /// without editing anything unless the group can be represented by the set's existing BioAnimSetData
    /// exactly. Updates every name-matched sequence in place (reordered onto the set's existing bone
    /// list), unlinks existing sequences with no counterpart (their exports are left in the package for
    /// now), and adds the file's animations that had none — all sharing the set's existing data. Each
    /// updated sequence keeps its own SequenceName. <paramref name="translationWarning"/> carries the
    /// PSA-no-sidecar fallback note when it applies, for hosts to surface; the counts describe what
    /// changed. Returns false with the refusal reason.
    /// </summary>
    public static bool TryReplaceSequencesInSet(IMEPackage package, ExportEntry targetExport, SkeletonGroup group, AnimationCompressionFormat rotationCompressionFormat, out string refusal, out int replaced, out int added, out int unlinked, out string translationWarning)
    {
        refusal = null;
        translationWarning = null;
        replaced = 0;
        added = 0;
        unlinked = 0;
        var seqProp = targetExport.GetProperty<ArrayProperty<ObjectProperty>>("Sequences");
        if (seqProp is null)
        {
            refusal = "The selected anim set has no Sequences list.";
            return false;
        }
        var existingSeqs = seqProp.ResolveToExports(package, new PackageCache()).Where(e => e.IsA("AnimSequence")).ToList();

        // the set's shared BioAnimSetData and bone list — the invariant to preserve. When nothing
        // resolves there is no shared data to protect, so the replace proceeds unchecked.
        ResolveSetBoneList(package, existingSeqs, out ExportEntry bioData, out List<string> existingBones);

        if (existingBones is not null)
        {
            if (existingBones.Except(group.Bones, StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } missingBones)
            {
                refusal = $"This file is missing these bones:\n{string.Join(", ", missingBones)}\n\nReplace refuses to edit a BioAnimSetData that other animations may share. Import the animation fresh and repoint references to the new data instead.";
                return false;
            }
            if (!TryResolveGroupTranslationInfo(group, out _, out var groupTranslationBones, out translationWarning, out var translationError))
            {
                refusal = translationError;
                return false;
            }
            var (expectedRotationOnly, expectedTranslationBones) = MakeTranslationInfo(groupTranslationBones, group.Bones.Count);
            var dataProps = bioData.GetProperties();
            var existingRotationOnly = dataProps.GetProp<BoolProperty>("bAnimRotationOnly")?.Value ?? false;
            var existingTranslationBones = dataProps.GetProp<ArrayProperty<NameProperty>>("UseTranslationBoneNames") is { } existingNames
                ? existingNames.Select(n => n.Value.Instanced).ToList()
                : [];
            if (expectedRotationOnly != existingRotationOnly
                || !expectedTranslationBones.ToHashSet(StringComparer.OrdinalIgnoreCase)
                    .SetEquals(existingTranslationBones.ToHashSet(StringComparer.OrdinalIgnoreCase)))
            {
                refusal = "The file's animations can't be represented by this set's BioAnimSetData translation configuration, and replace refuses to edit data other animations may share. Import the animation fresh and repoint references to the new data instead.";
                return false;
            }
        }

        // Translation info was resolved from the raw tracks; fill the empty components before writing.
        if (group.Fill is not null)
        {
            foreach (var seq in group.Sequences)
            {
                group.Fill.Complete(seq);
            }
        }

        // apply: name-matched sequences update in place (reordered onto the set's existing bone list),
        // unmatched ones are unlinked, and file animations without a counterpart become new exports
        var sourceByName = new Dictionary<string, AnimSequence>(StringComparer.OrdinalIgnoreCase);
        foreach (var seq in group.Sequences)
        {
            sourceByName[seq.Name.Instanced] = seq;
        }
        var consumed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var finalSeqs = new List<ExportEntry>();
        foreach (var seqExport in existingSeqs)
        {
            var name = seqExport.GetProperty<NameProperty>("SequenceName")?.Value.Instanced;
            if (name is not null && sourceByName.TryGetValue(name, out var source))
            {
                consumed.Add(name);
                if (existingBones is not null)
                {
                    var perSeqTracks = new Dictionary<string, AnimTrack>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < source.Bones.Count && i < source.RawAnimationData.Count; i++)
                    {
                        perSeqTracks[source.Bones[i]] = source.RawAnimationData[i];
                    }
                    if (existingBones.All(perSeqTracks.ContainsKey))
                    {
                        source.RawAnimationData = [.. existingBones.Select(b => perSeqTracks[b])];
                        source.Bones = [.. existingBones];
                    }
                }
                var props = seqExport.GetProperties();
                var originalSeqName = props.GetProp<NameProperty>("SequenceName");
                source.UpdateProps(props, package.Game, rotationCompressionFormat, forceUpdate: true);
                if (originalSeqName != null)
                {
                    props.AddOrReplaceProp(originalSeqName);
                }
                seqExport.WriteProperties(props);
                seqExport.WriteBinary(source);
                finalSeqs.Add(seqExport);
                replaced++;
            }
            else
            {
                unlinked++;
            }
        }
        foreach (var source in group.Sequences)
        {
            if (consumed.Contains(source.Name.Instanced))
            {
                continue;
            }
            var seqExp = ExportCreator.CreateExport(package, package.GetNextIndexedName(NameReference.FromInstancedString(source.Name)), "AnimSequence", null, indexed: false);
            var props = seqExp.GetProperties();
            source.UpdateProps(props, package.Game, rotationCompressionFormat, forceUpdate: true);
            if (bioData is not null)
            {
                props.AddOrReplaceProp(new ObjectProperty(bioData, "m_pBioAnimSetData"));
            }
            seqExp.WriteProperties(props);
            seqExp.WriteBinary(source);
            finalSeqs.Add(seqExp);
        }
        var newSeqProp = new ArrayProperty<ObjectProperty>("Sequences");
        foreach (var seqEntry in finalSeqs)
        {
            newSeqProp.Add(new ObjectProperty(seqEntry.UIndex));
        }
        targetExport.WriteProperty(newSeqProp);
        added = finalSeqs.Count - replaced;
        return true;
    }

    /// <summary>
    /// One-shot import for programmatic callers: loads the file, groups animations by skeleton, resolves
    /// each group's translation configuration from the raw tracks, completes the empty track components
    /// with rest-pose keys, and writes every group into the package as a new BioAnimSetData (plus one
    /// AnimSequence export per animation and an AnimSet wrapper for multi-animation groups). Groups whose
    /// animations disagree on the set-level translation configuration are skipped and listed in
    /// RefusedGroups. parentEntry places the new exports under an organizational entry when provided.
    /// ImportedAnimSets holds one BioAnimSetData per imported group; Error is set (and nothing imported)
    /// when the file can't be loaded.
    /// </summary>
    public static AnimationImportResult ImportAnimationsFromFile(IMEPackage package, string filePath, AnimationCompressionFormat rotationCompressionFormat, IEntry parentEntry = null, ExportEntry notifiesDonor = null)
    {
        var rejected = new List<string>();
        var refusedGroups = new List<string>();
        var warnings = new List<string>();
        var imported = new List<ExportEntry>();
        var loaded = LoadAnimations(filePath, out rejected, out var error);
        if (loaded is not null)
        {
            string importName = Path.GetFileNameWithoutExtension(filePath).Replace(" ", "_");
            foreach (var group in GroupBySkeleton(loaded))
            {
                if (!TryResolveGroupTranslationInfo(group, out var rotationOnly, out var useTranslationBones, out var warning, out var translationError))
                {
                    refusedGroups.Add(translationError);
                    continue;
                }
                if (warning is not null)
                {
                    warnings.Add(warning);
                }
                imported.Add(ImportGroupAsNewAnimSetData(package, group, group.MeshName ?? importName, rotationCompressionFormat, notifiesDonor, parentEntry, rotationOnly, useTranslationBones));
            }
        }
        return new AnimationImportResult(imported, rejected, refusedGroups, warnings, error);
    }
}