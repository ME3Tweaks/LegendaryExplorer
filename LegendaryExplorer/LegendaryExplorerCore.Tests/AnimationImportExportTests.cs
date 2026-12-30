using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.Animation;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace LegendaryExplorerCore.Tests
{
    /// <summary>
    /// Unit tests for the shared animation import/export pipeline: grouping, the set-level translation
    /// configuration (the bAnimRotationOnly / UseTranslationBoneNames invariants), the PSA sidecar
    /// reader, and the rest-pose fill ordering contract. Synthetic sequences only — no game files or
    /// packages needed.
    /// </summary>
    [TestClass]
    public class AnimationImportExportTests
    {
        private static AnimSequence MakeSequence(string name, params (string Bone, bool HasPosition, bool HasRotation)[] tracks)
        {
            var seq = AnimSequence.Create();
            seq.Name = NameReference.FromInstancedString(name);
            seq.Bones = [.. tracks.Select(t => t.Bone)];
            seq.RawAnimationData = [.. tracks.Select(t => new AnimTrack
            {
                Positions = t.HasPosition ? [Vector3.UnitZ] : [],
                Rotations = t.HasRotation ? [Quaternion.Identity] : []
            })];
            return seq;
        }

        [TestMethod]
        public void CleanupBones_TrimSpacesBecomeDashes()
        {
            var seq = AnimSequence.Create();
            seq.Bones = [" Root Bone ", "Prop01"];
            AnimationImportExport.CleanupBones(seq);
            Assert.AreEqual("Root-Bone", seq.Bones[0]);
            Assert.AreEqual("Prop01", seq.Bones[1]);
        }

        [TestMethod]
        public void BoneListsMatch_CountOrderCase()
        {
            Assert.IsTrue(AnimationImportExport.BoneListsMatch(["Root", "Prop01"], ["root", "prop01"]));
            Assert.IsFalse(AnimationImportExport.BoneListsMatch(["Root"], ["Root", "Prop01"]));
            Assert.IsFalse(AnimationImportExport.BoneListsMatch(["Root", "Prop01"], ["Prop01", "Root"]));
        }

        [TestMethod]
        public void FindMatchingSequence_NamelessTakesSingleOnly()
        {
            var walk = MakeSequence("Walk");
            var run = MakeSequence("Run");
            Assert.AreSame(walk, AnimationImportExport.FindMatchingSequence([walk], null));
            Assert.IsNull(AnimationImportExport.FindMatchingSequence([walk, run], null));
            Assert.AreSame(run, AnimationImportExport.FindMatchingSequence([walk, run], "rUn"));
        }

        [TestMethod]
        public void MakeTranslationInfo_FullWhitelistFlipsFlag()
        {
            var (rotationOnly, bones) = AnimationImportExport.MakeTranslationInfo(["Root"], 3);
            Assert.IsTrue(rotationOnly);
            Assert.IsTrue(bones.SequenceEqual(["Root"]));

            var (allRotationOnly, emptyBones) = AnimationImportExport.MakeTranslationInfo(["A", "B", "C"], 3);
            Assert.IsFalse(allRotationOnly);
            Assert.AreEqual(0, emptyBones.Count);
        }

        [TestMethod]
        public void GroupBySkeleton_GroupsByMeshNameAndBoneList()
        {
            var gltfA = new LoadedAnimation(MakeSequence("Walk", ("Root", true, true)), "Mesh_A", "file.glb", null);
            var gltfA2 = new LoadedAnimation(MakeSequence("Run", ("Root", true, true)), "mesh_a", "file.glb", null);
            var psaA = new LoadedAnimation(MakeSequence("Idle", ("Root", false, true)), null, "file.psa", null);
            var groups = AnimationImportExport.GroupBySkeleton([gltfA, gltfA2, psaA]);
            Assert.AreEqual(2, groups.Count);
            Assert.AreEqual("Mesh_A", groups[0].MeshName);
            Assert.AreEqual("file.glb", groups[0].FilePath);
            Assert.AreEqual(2, groups[0].Sequences.Count); // case-insensitive mesh match merges
            Assert.IsNull(groups[1].MeshName);
            Assert.AreEqual("file.psa", groups[1].FilePath);
            Assert.AreEqual(1, groups[1].Sequences.Count);
        }

        [TestMethod]
        public void TryResolveGroupTranslationInfo_GltfWhitelistFromPositionTracks()
        {
            var group = new SkeletonGroup
            {
                FilePath = "file.glb",
                MeshName = "Mesh",
                Bones = ["Root", "Prop01", "Bone1"],
                Sequences =
                [
                    MakeSequence("Walk", ("Root", true, true), ("Prop01", true, true), ("Bone1", false, true)),
                    MakeSequence("Run", ("Root", true, true), ("Prop01", true, true), ("Bone1", false, true))
                ]
            };
            Assert.IsTrue(AnimationImportExport.TryResolveGroupTranslationInfo(group, out var rotationOnly, out var useTranslationBones, out var warning, out var error));
            Assert.IsNull(error);
            Assert.IsNull(warning); // glTF states the info exactly; no fallback warning
            Assert.IsTrue(rotationOnly);
            Assert.IsTrue(useTranslationBones.SequenceEqual(["Root", "Prop01"]));
        }

        [TestMethod]
        public void TryResolveGroupTranslationInfo_DisagreementRefused()
        {
            var group = new SkeletonGroup
            {
                FilePath = "file.glb",
                Bones = ["Root", "Prop01"],
                Sequences =
                [
                    MakeSequence("Walk", ("Root", true, true), ("Prop01", false, true)),
                    MakeSequence("Run", ("Root", true, true), ("Prop01", true, true))
                ]
            };
            Assert.IsFalse(AnimationImportExport.TryResolveGroupTranslationInfo(group, out _, out _, out _, out var error));
            StringAssert.Contains(error, "disagree");
        }

        [TestMethod]
        public void TryResolveGroupTranslationInfo_PsaSidecarAndFallback()
        {
            string psaPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".psa");
            string configPath = Path.ChangeExtension(psaPath, ".config");
            var group = new SkeletonGroup
            {
                FilePath = psaPath,
                Bones = ["Root", "Prop01", "Bone1", "Bone2"],
                Sequences = [MakeSequence("Walk", ("Root", false, true), ("Prop01", false, true), ("Bone1", false, true), ("Bone2", false, true))]
            };
            try
            {
                // no sidecar: the Root/Prop01/Prop02 fallback guess plus a warning for hosts to surface
                Assert.IsTrue(AnimationImportExport.TryResolveGroupTranslationInfo(group, out var rotationOnly, out var bones, out var warning, out _));
                StringAssert.Contains(warning, "sidecar");
                Assert.IsTrue(rotationOnly);
                Assert.IsTrue(bones.SequenceEqual(["Root", "Prop01", "Prop02"]));

                // with a sidecar removing bone index 2: the whitelist comes from the file, no warning
                File.WriteAllText(configPath, "[RemoveTracks]\nWalk.2=trans\n");
                Assert.IsTrue(AnimationImportExport.TryResolveGroupTranslationInfo(group, out rotationOnly, out bones, out warning, out _));
                Assert.IsNull(warning);
                Assert.IsTrue(rotationOnly);
                Assert.IsTrue(bones.SequenceEqual(["Root", "Prop01", "Bone2"]));
            }
            finally
            {
                File.Delete(configPath);
            }
        }

        [TestMethod]
        public void ReadRemovedTranslationIndices_ParsesSidecar()
        {
            string configPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".config");
            try
            {
                // out-of-range index, wrong value, non-matching name, and a malformed "=trans" line (no
                // anim name) must all be skipped rather than throwing
                File.WriteAllText(configPath, "[RemoveTracks]\nWalk.0=trans\nWalk.2=trans\nWalk.9=trans\nRun.1=trans\nnot-a-line\nWalk.1=other\n=trans\n");
                Assert.IsTrue(PSA.ReadRemovedTranslationIndices(configPath, "Walk", 3).SetEquals([0, 2]));
                Assert.IsTrue(PSA.ReadRemovedTranslationIndices(configPath, "run", 3).SetEquals([1])); // case-insensitive name
                Assert.AreEqual(0, PSA.ReadRemovedTranslationIndices(configPath, "Missing", 3).Count);
                Assert.AreEqual(0, PSA.ReadRemovedTranslationIndices(configPath + ".nope", "Walk", 3).Count);
            }
            finally
            {
                File.Delete(configPath);
            }
        }

        [TestMethod]
        public void TryComputeSourceTranslationInfo_GltfScan()
        {
            var source = new LoadedAnimation(MakeSequence("Walk", ("Root", true, true), ("Bone1", false, true)), "Mesh", "file.glb", null);
            Assert.IsTrue(AnimationImportExport.TryComputeSourceTranslationInfo(source, out var bones));
            Assert.IsTrue(bones.SequenceEqual(["Root"]));
        }

        [TestMethod]
        public void TryComputeSourceTranslationInfo_PsaWithoutSidecarFalse()
        {
            string psaPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".psa");
            var source = new LoadedAnimation(MakeSequence("Walk", ("Root", true, true)), null, psaPath, null);
            Assert.IsFalse(AnimationImportExport.TryComputeSourceTranslationInfo(source, out _));
        }

        [TestMethod]
        public void TryComputeSourceTranslationInfo_PsaWithSidecar()
        {
            string psaPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".psa");
            string configPath = Path.ChangeExtension(psaPath, ".config");
            try
            {
                File.WriteAllText(configPath, "[RemoveTracks]\nWalk.1=trans\n");
                var source = new LoadedAnimation(MakeSequence("Walk", ("Root", false, true), ("Prop01", false, true), ("Bone1", false, true)), null, psaPath, null);
                Assert.IsTrue(AnimationImportExport.TryComputeSourceTranslationInfo(source, out var bones));
                Assert.IsTrue(bones.SequenceEqual(["Root", "Bone1"]));
            }
            finally
            {
                File.Delete(configPath);
            }
        }

        [TestMethod]
        public void LoadAnimations_MissingFileErrorsWithoutThrowing()
        {
            string missingGltf = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".glb");
            Assert.IsNull(AnimationImportExport.LoadAnimations(missingGltf, out var rejectedGltf, out var errorGltf));
            Assert.AreEqual(0, rejectedGltf.Count);
            Assert.IsFalse(string.IsNullOrEmpty(errorGltf));

            string missingPsa = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".psa");
            Assert.IsNull(AnimationImportExport.LoadAnimations(missingPsa, out var rejectedPsa, out var errorPsa));
            Assert.AreEqual(0, rejectedPsa.Count);
            Assert.IsFalse(string.IsNullOrEmpty(errorPsa));
        }
    }
}