using LegendaryExplorerCore.Gammtek.Extensions.Collections.Generic;
using LegendaryExplorerCore.Gammtek.Paths;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.Classes;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using LegendaryExplorerCore.Unreal.PhysX;
using SharpGLTF.Geometry;
using SharpGLTF.Geometry.VertexTypes;
using SharpGLTF.Materials;
using SharpGLTF.Memory;
using SharpGLTF.Runtime;
using SharpGLTF.Scenes;
using SharpGLTF.Schema2;
using SixLabors.ImageSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LegendaryExplorerCore.Unreal
{
    public partial class GLTF
    {
        private const float ScaleFactor = 100;
        const float weightUnpackScale = 1f / 255;
        // the Mass Effect binary mesh format enforces there be a maximum of 4 bone influences per vertex
        const int MaxBoneInfluences = 4;
        // sqrt(2)/2 comes up repeatedly in 90 degree quaternion rotations
        private static readonly float Root2Over2 = (float)(Math.Sqrt(2) / 2);

        [GeneratedRegex(@"\.\d+$")]
        private static partial Regex BlenderNameSuffixRegex { get; }

        #region export
        public enum MaterialExportLevel
        {
            // export with only the name of the material. It will export faster and have much smaller file sizes. useful if you plan to roll your own materials in Blender or don't care about the materials
            NameOnly,
            // makes a best effort to identify the diff and norm of the material and attach the textures to the export so they can be imported directly into Blender. Exports will be much larger, and this can be very slow if there are a lot of materials. 
            Basic,
            // TODO take a crack at implementing this
            // for supported materials, export using diff, norm and spec, ready to be hooked up in Blender to diff, norm, roughness, metallic, emissive. A good start for renders. May be VERY slow to export. 
            // for unsupported materials, falls back to basic
            //Enhanced
        }

        // export a single mesh to a glTF or glb file
        public static void ExportMeshToGltf(ExportEntry mesh, string filePath, MaterialExportLevel materialSetting = MaterialExportLevel.Basic, string versionInfo = null)
        {
            ExportMeshesToGltf([mesh], filePath, materialSetting, versionInfo);
        }

        // export any number of meshes to a glTF or glb file
        public static void ExportMeshesToGltf(IEnumerable<ExportEntry> exports, string filePath, MaterialExportLevel materialSetting, string versionInfo = null)
        {
            List<IntermediateMesh> intermediateMeshes = [];
            foreach (var export in exports)
            {
                if (export.IsA("SkeletalMesh"))
                {
                    intermediateMeshes.Add(ToIntermediateMesh(export.GetBinaryData<SkeletalMesh>(), materialSetting));
                }
                else if (export.IsA("StaticMesh"))
                {
                    intermediateMeshes.Add(ToIntermediateMesh(export.GetBinaryData<StaticMesh>(), materialSetting));
                }
                else if (export.IsA("SkeletalMeshComponent"))
                {
                    intermediateMeshes.Add(SkeletalMeshComponentToIntermediateMesh(export, materialSetting));
                }
                else if (export.IsA("BioPawn") || export.IsA("SFXStuntActor") || export.IsA("SkeletalMeshActor"))
                {
                    intermediateMeshes.AddRange(BioPawnToIntermediateMeshes(export, materialSetting));
                }
            }

            var gltf = ToGltf(intermediateMeshes, versionInfo);
            gltf?.Save(filePath);
        }

        // export an AnimSequence as a skeleton-only glTF animation (no mesh geometry or textures),
        // compatible with any identically-rigged mesh
        public static void ExportAnimSequenceToGltf(AnimSequence animSeq, MeshBone[] refSkeleton, string filePath, string versionInfo = null)
        {
            ArgumentNullException.ThrowIfNull(animSeq);
            ExportAnimSetToGltf([animSeq], refSkeleton, filePath, versionInfo);
        }

        /// <summary>
        /// Exports an entire AnimSet — every AnimSequence sharing one skeleton — as a single glTF file with
        /// one named animation per sequence (the glTF equivalent of PSA.CreateFrom(List&lt;AnimSequence&gt;)).
        /// Skeleton-only (no mesh geometry or textures), compatible with any identically-rigged mesh. A bone
        /// that a sequence has no track for simply gets no channel in that animation.
        /// </summary>
        public static void ExportAnimSetToGltf(List<AnimSequence> animSeqs, MeshBone[] refSkeleton, string filePath, string versionInfo = null)
        {
            ArgumentNullException.ThrowIfNull(animSeqs);
            ArgumentNullException.ThrowIfNull(refSkeleton);
            if (animSeqs.Count == 0)
            {
                throw new ArgumentException("No AnimSequences!", nameof(animSeqs));
            }

            // Convert MeshBone[] → List<IntermediateBone> (same mapping used by ToIntermediateMesh)
            var bones = new List<IntermediateBone>(refSkeleton.Length);
            for (int i = 0; i < refSkeleton.Length; i++)
            {
                var b = refSkeleton[i];
                bones.Add(new IntermediateBone
                {
                    Index = i,
                    Name = b.Name.Instanced,
                    ParentIndex = b.ParentIndex,
                    NumChildren = b.NumChildren,
                    Position = b.Position,
                    Rotation = b.Orientation,
                });
            }

            // Build the skeleton NodeBuilders (same transforms as the mesh export path)
            var skeletonNodes = new NodeBuilder[bones.Count];
            for (int i = 0; i < bones.Count; i++)
            {
                var bone = bones[i];
                var nb = new NodeBuilder(bone.Name);
                if (bone.ParentIndex == -1 || bone.ParentIndex == i)
                {
                    nb.WithLocalTranslation(TransformRootBonePositionToGltf(bone.Position))
                      .WithLocalRotation(TransformRootBoneRotationToGltf(bone.Rotation));
                }
                else
                {
                    nb.WithLocalTranslation(TransformBonePositionToGltf(bone.Position))
                      .WithLocalRotation(TransformBoneRotationToGltf(bone.Rotation));
                }
                skeletonNodes[i] = nb;
            }
            // Wire the hierarchy
            for (int i = 0; i < bones.Count; i++)
            {
                int parentIdx = bones[i].ParentIndex;
                if (parentIdx >= 0 && parentIdx != i)
                    skeletonNodes[parentIdx].AddNode(skeletonNodes[i]);
            }

            foreach (var animSeq in animSeqs)
            {
                ArgumentNullException.ThrowIfNull(animSeq);
                ApplyAnimationToSkeleton(skeletonNodes, bones, animSeq, animSeq.Name.Instanced);
            }

            var scene = new SceneBuilder();
            // Add only the root bone(s) — children come along via the hierarchy
            for (int i = 0; i < bones.Count; i++)
            {
                if (bones[i].ParentIndex == -1 || bones[i].ParentIndex == i)
                    scene.AddNode(skeletonNodes[i]);
            }

            var gltf = scene.ToGltf2();
            gltf.Asset.Generator = versionInfo ?? "Legendary Explorer Core";
            gltf.Save(filePath);
        }

        // export a single AnimSequence as a glTF animation with the source skeletal mesh included (top LOD
        // only, no textures) skinned to the skeleton, so it imports into Blender as a real armature + action
        // instead of empty nodes; the skeleton-only MeshBone[] overload remains for identically-rigged meshes
        public static void ExportAnimSequenceToGltf(AnimSequence animSeq, SkeletalMesh skMesh, string filePath, string versionInfo = null)
        {
            ArgumentNullException.ThrowIfNull(animSeq);
            ExportAnimSetToGltf([animSeq], skMesh, filePath, versionInfo);
        }

        /// <summary>
        /// Exports an entire AnimSet — every AnimSequence sharing one skeleton — as a single glTF file with one
        /// named animation per sequence, including the source SkeletalMesh (top LOD only, no textures) skinned
        /// to the skeleton. The mesh makes the file import into Blender as a real armature with actions that can
        /// be applied to existing meshes; use the MeshBone[] overload for a skeleton-only export instead.
        /// </summary>
        public static void ExportAnimSetToGltf(List<AnimSequence> animSeqs, SkeletalMesh skMesh, string filePath, string versionInfo = null)
        {
            ArgumentNullException.ThrowIfNull(animSeqs);
            ArgumentNullException.ThrowIfNull(skMesh);
            if (animSeqs.Count == 0)
            {
                throw new ArgumentException("No AnimSequences!", nameof(animSeqs));
            }

            // NameOnly keeps textures out of the file; the animation rig doesn't need them
            var intermediate = ToIntermediateMesh(skMesh, MaterialExportLevel.NameOnly);
            // top LOD only — lower LODs would just bloat the file and confuse Blender's importer
            intermediate.LODs.RemoveAll(lod => lod.Index != 0);

            var gltf = ToGltf([intermediate], versionInfo, (skeletonNodes, mesh) =>
            {
                // attach every sequence as its own named animation on the mesh's skeleton nodes
                foreach (var animSeq in animSeqs)
                {
                    ArgumentNullException.ThrowIfNull(animSeq);
                    ApplyAnimationToSkeleton(skeletonNodes, mesh.Skeleton, animSeq, animSeq.Name.Instanced);
                }
            });
            if (gltf is null)
            {
                throw new InvalidOperationException("glTF export produced no output.");
            }
            gltf.Save(filePath);
        }

        /// <summary>
        /// Exports a MorphTargetSet as a glTF file: the base skeletal mesh with one morph target (shape key) per entry in the Targets array,
        /// plus a named single-key translation animation for each morph target that has bone offsets, matching the semantics of the
        /// PSA file written by the PSK experiments. Vertex deltas are taken from every LOD the MorphTarget has data for (MorphLODModels[i]
        /// belongs to LOD i), and bone offsets are applied on top of the bone's rest position, exactly like the PSA export does.
        /// Morph target names are written to mesh.extras.targetNames (the convention the glTF 2.0 spec's implementation note describes),
        /// which Blender's importer reads as shape key names.
        /// </summary>
        public static void ExportMorphTargetSetToGltf(ExportEntry morphTargetSet, string filePath, MaterialExportLevel materialSetting = MaterialExportLevel.Basic, string versionInfo = null)
        {
            ArgumentNullException.ThrowIfNull(morphTargetSet);
            if (morphTargetSet.ClassName != "MorphTargetSet" && !morphTargetSet.IsA("MorphTargetSet"))
            {
                throw new ArgumentException("The given export is not a MorphTargetSet.", nameof(morphTargetSet));
            }
            var cache = new PackageCache();
            var baseMeshEntry = morphTargetSet.GetProperty<ObjectProperty>("BaseSkelMesh")?.ResolveToExport(morphTargetSet.FileRef, cache);
            if (baseMeshEntry == null || (!baseMeshEntry.IsA("SkeletalMesh") && baseMeshEntry.ClassName != "SkeletalMesh"))
            {
                throw new InvalidOperationException("The selected MorphTargetSet does not have a valid base skeletal mesh (BaseSkelMesh).");
            }

            var intermediateMesh = ToIntermediateMesh(baseMeshEntry.GetBinaryData<SkeletalMesh>(), materialSetting);
            var targets = morphTargetSet.GetProperty<ArrayProperty<ObjectProperty>>("Targets");
            if (targets != null)
            {
                foreach (var targetRef in targets)
                {
                    var targetEntry = targetRef.ResolveToExport(morphTargetSet.FileRef, cache);
                    if (targetEntry == null)
                    {
                        continue;
                    }
                    var targetBin = targetEntry.GetBinaryData<BinaryConverters.MorphTarget>();
                    var intermediateMorphTarget = new IntermediateMorphTarget()
                    {
                        Name = targetEntry.ObjectNameString
                    };
                    // vertex deltas; one set per LOD that the morph target has data for (MorphLODModels[i] belongs to LOD i, and the array
                    // may be shorter than the mesh's LOD count — higher LODs then simply get no morph target, like the PSK experiments do)
                    if (targetBin.MorphLODModels is { Length: > 0 } lodModels)
                    {
                        for (int lodIndex = 0; lodIndex < lodModels.Length; lodIndex++)
                        {
                            var lodModel = lodModels[lodIndex];
                            if (lodModel?.Vertices == null)
                            {
                                continue;
                            }
                            foreach (var morphVertex in lodModel.Vertices)
                            {
                                intermediateMorphTarget.VertexDeltas.Add(new IntermediateMorphVertexDelta()
                                {
                                    Lod = lodIndex,
                                    SourceIndex = morphVertex.SourceIdx,
                                    PositionDelta = morphVertex.PositionDelta,
                                    NormalDelta = (Vector3)morphVertex.TangentZDelta
                                });
                            }
                        }
                    }
                    // bone offsets; resolve each bone name to its index in the base mesh's skeleton so we can key an animation track for it
                    if (targetBin.BoneOffsets != null)
                    {
                        foreach (var boneOffset in targetBin.BoneOffsets)
                        {
                            var boneName = boneOffset.Bone.Instanced;
                            var boneIndex = intermediateMesh.Skeleton.FindIndex(x => x.Name == boneName);
                            if (boneIndex < 0)
                            {
                                // this bone is not part of the base mesh; nothing to animate
                                continue;
                            }
                            intermediateMorphTarget.BoneOffsets.Add((boneIndex, boneOffset.Offset));
                        }
                    }
                    intermediateMesh.MorphTargets.Add(intermediateMorphTarget);
                }
            }

            var gltf = ToGltf([intermediateMesh], versionInfo);
            gltf?.Save(filePath);
        }

        /// <summary>
        /// Exports a BioMorphFace as a glTF file: the base head mesh (and hair mesh, if present) with the morphed vertex positions
        /// and final bone positions from the BioMorphFace baked in, plus material texture overrides applied on top.
        /// Unlike a MorphTargetSet export this contains no morph targets or animation; the deformation is fully baked into the mesh.
        /// </summary>
        public static void ExportBioMorphFaceToGltf(ExportEntry bioMorphFace, string filePath, MaterialExportLevel materialSetting = MaterialExportLevel.Basic, string versionInfo = null)
        {
            ArgumentNullException.ThrowIfNull(bioMorphFace);
            if (bioMorphFace.ClassName != "BioMorphFace" && !bioMorphFace.IsA("BioMorphFace"))
            {
                throw new ArgumentException("The given export is not a BioMorphFace.", nameof(bioMorphFace));
            }
            var cache = new PackageCache();
            var baseHeadEntry = bioMorphFace.GetProperty<ObjectProperty>("m_oBaseHead")?.ResolveToExport(bioMorphFace.FileRef, cache);
            if (baseHeadEntry == null || (!baseHeadEntry.IsA("SkeletalMesh") && baseHeadEntry.ClassName != "SkeletalMesh"))
            {
                throw new InvalidOperationException("The selected BioMorphFace does not have a valid base head mesh (m_oBaseHead).");
            }

            var textureOverrides = GetBioMorphFaceTextureOverrides(bioMorphFace, cache);
            var intermediateMeshes = new List<IntermediateMesh>();
            foreach (var (meshEntry, isBaseHead) in GetBioMorphFaceMeshes(bioMorphFace, cache))
            {
                // GetBinaryData returns a fresh copy of the binary each time, so it is safe to bake into it
                var skelBinary = meshEntry.GetBinaryData<SkeletalMesh>();
                // the baked vertex data was authored against the base head's vertex layout; other meshes
                // (hair, m_oOtherMeshes) only receive the bone offsets
                if (isBaseHead)
                {
                    BakeMorphVerticesIntoMesh(bioMorphFace, skelBinary);
                }
                var boneOffsets = BakeFinalSkeletonIntoMesh(bioMorphFace, skelBinary);
                var intermediateMesh = ToIntermediateMesh(skelBinary, materialSetting, textureOverrides: textureOverrides);
                // The BioMorphFace LOD data only carries the morph feature (vertex) deformation. The bones listed in
                // m_aFinalSkeleton move as well, so deform the vertices according to their skin weights for each bone
                // offset and bake that in too - the same deformation Blender would apply when playing back a bone-offset
                // animation on top of the mesh. Without this step the baked vertices would not follow the baked bones.
                if (boneOffsets.Count > 0)
                {
                    ApplyBoneOffsetsToIntermediateVertices(intermediateMesh, boneOffsets);
                }
                intermediateMeshes.Add(intermediateMesh);
            }

            var gltf = ToGltf(intermediateMeshes, versionInfo);
            gltf?.Save(filePath);
        }

        /// <summary>
        /// Resolves the BioMorphFace an actor owns. Stunt actors carry it directly on MorphHead; full pawns
        /// reach it through m_oBehavior -> m_oActorType -> m_oMorphFace, and the actor type usually lives in
        /// another package. Returns null when the actor has no morph face.
        /// </summary>
        public static ExportEntry ResolveBioMorphFace(ExportEntry actor, PackageCache cache)
        {
            static ExportEntry Validated(ExportEntry entry) =>
                entry != null && (entry.IsA("BioMorphFace") || entry.ClassName == "BioMorphFace") ? entry : null;
            var direct = actor.GetProperty<ObjectProperty>("MorphHead")?.ResolveToExport(actor.FileRef, cache);
            if (Validated(direct) is { } morphFace)
            {
                return morphFace;
            }
            var behavior = actor.GetProperty<ObjectProperty>("m_oBehavior")?.ResolveToExport(actor.FileRef, cache);
            var actorType = behavior?.GetProperty<ObjectProperty>("m_oActorType")?.ResolveToExport(behavior.FileRef, cache);
            return Validated(actorType?.GetProperty<ObjectProperty>("m_oMorphFace")?.ResolveToExport(actorType.FileRef, cache));
        }

        /// <summary>
        /// Resolves the skeletal meshes a BioMorphFace owns: base head, hair mesh, and m_oOtherMeshes.
        /// Only the base head's vertex layout matches the BioMorphFace's baked vertex data; other meshes
        /// receive bone offsets alone.
        /// </summary>
        private static List<(ExportEntry Mesh, bool IsBaseHead)> GetBioMorphFaceMeshes(ExportEntry bioMorphFace, PackageCache cache)
        {
            var meshes = new List<(ExportEntry Mesh, bool IsBaseHead)>();
            ExportEntry ResolveMesh(ObjectProperty prop) =>
                prop?.ResolveToExport(bioMorphFace.FileRef, cache) is { } entry && (entry.IsA("SkeletalMesh") || entry.ClassName == "SkeletalMesh") ? entry : null;
            var baseHead = ResolveMesh(bioMorphFace.GetProperty<ObjectProperty>("m_oBaseHead"));
            if (baseHead != null)
            {
                meshes.Add((baseHead, true));
            }
            var hair = ResolveMesh(bioMorphFace.GetProperty<ObjectProperty>("m_oHairMesh"));
            if (hair != null)
            {
                meshes.Add((hair, false));
            }
            var otherMeshes = bioMorphFace.GetProperty<ArrayProperty<ObjectProperty>>("m_oOtherMeshes");
            if (otherMeshes != null)
            {
                foreach (var other in otherMeshes)
                {
                    var entry = ResolveMesh(other);
                    if (entry != null)
                    {
                        meshes.Add((entry, false));
                    }
                }
            }
            return meshes;
        }

        /// <summary>
        /// Parses the BioMorphFace's BioMaterialOverride (m_oMaterialOverrides) texture overrides into a
        /// material-parameter-name-keyed dictionary, or null when there are none. The game applies these
        /// pawn-wide, so exports that originate from a BioMorphFace pass them to every mesh.
        /// </summary>
        public static Dictionary<string, ExportEntry> GetBioMorphFaceTextureOverrides(ExportEntry bioMorphFace, PackageCache cache)
        {
            var matOverrideEntry = bioMorphFace.GetProperty<ObjectProperty>("m_oMaterialOverrides")?.ResolveToExport(bioMorphFace.FileRef, cache);
            var texOverrides = matOverrideEntry?.GetProperty<ArrayProperty<StructProperty>>("m_aTextureOverrides");
            if (texOverrides == null || texOverrides.Count == 0)
            {
                return null;
            }
            var textureOverrides = new Dictionary<string, ExportEntry>();
            foreach (var texOverride in texOverrides)
            {
                var paramName = texOverride.GetProp<NameProperty>("nName")?.Value.Instanced;
                var texEntry = texOverride.GetProp<ObjectProperty>("m_pTexture")?.ResolveToExport(matOverrideEntry.FileRef, cache);
                if (paramName != null && texEntry != null && (texEntry.IsA("Texture2D") || texEntry.ClassName == "Texture2D"))
                {
                    textureOverrides[paramName] = texEntry;
                }
            }
            return textureOverrides.Count > 0 ? textureOverrides : null;
        }

        /// <summary>
        /// Bakes the BioMorphFace's morphed vertex positions (binary LODs) into the mesh binary. Only valid for
        /// the base head mesh, whose vertex layout the baked data was authored against.
        /// </summary>
        private static void BakeMorphVerticesIntoMesh(ExportEntry bioMorphFace, SkeletalMesh skelBinary)
        {
            var bmfBinary = bioMorphFace.GetBinaryData<BinaryConverters.BioMorphFace>();
            // bake the morphed vertex positions into each LOD
            if (bmfBinary.LODs == null)
            {
                return;
            }
            for (int lodIndex = 0; lodIndex < bmfBinary.LODs.Length && lodIndex < skelBinary.LODModels.Length; lodIndex++)
            {
                var morphedPositions = bmfBinary.LODs[lodIndex];
                if (morphedPositions == null)
                {
                    continue;
                }
                var lodModel = skelBinary.LODModels[lodIndex];
                if (lodModel.ME1VertexBufferGPUSkin != null)
                {
                    // ME1 stores skinning vertices in a different layout: SoftSkinVertex instead of GPUSkinVertex
                    for (int i = 0; i < morphedPositions.Length && i < lodModel.ME1VertexBufferGPUSkin.Length; i++)
                    {
                        lodModel.ME1VertexBufferGPUSkin[i].Position = morphedPositions[i];
                    }
                }
                else if (lodModel.VertexBufferGPUSkin != null)
                {
                    for (int i = 0; i < morphedPositions.Length && i < lodModel.VertexBufferGPUSkin.VertexData.Length; i++)
                    {
                        lodModel.VertexBufferGPUSkin.VertexData[i].Position = morphedPositions[i];
                    }
                }
            }
        }

        /// <summary>
        /// Bakes the BioMorphFace's final bone positions (m_aFinalSkeleton) into the mesh binary and returns the
        /// per-bone offsets from rest pose so skinned vertices can be deformed to match. Bones not listed keep
        /// their rest pose.
        /// </summary>
        private static Dictionary<string, Vector3> BakeFinalSkeletonIntoMesh(ExportEntry bioMorphFace, SkeletalMesh skelBinary)
        {
            var boneOffsets = new Dictionary<string, Vector3>();
            var finalSkeleton = bioMorphFace.GetProperty<ArrayProperty<StructProperty>>("m_aFinalSkeleton");
            if (finalSkeleton == null)
            {
                return boneOffsets;
            }
            foreach (var boneStruct in finalSkeleton)
            {
                var boneName = boneStruct.GetProp<NameProperty>("nName")?.Value.Instanced;
                var posStruct = boneStruct.GetProp<StructProperty>("vPos");
                if (boneName == null || posStruct == null)
                {
                    continue;
                }
                var newPos = new Vector3(
                    posStruct.GetProp<FloatProperty>("X")?.Value ?? 0,
                    posStruct.GetProp<FloatProperty>("Y")?.Value ?? 0,
                    posStruct.GetProp<FloatProperty>("Z")?.Value ?? 0);
                for (int i = 0; i < skelBinary.RefSkeleton.Length; i++)
                {
                    if (skelBinary.RefSkeleton[i].Name.Instanced == boneName)
                    {
                        // remember how far this bone moves from its rest position so the vertices can be deformed to match
                        boneOffsets[boneName] = newPos - skelBinary.RefSkeleton[i].Position;
                        skelBinary.RefSkeleton[i].Position = newPos;
                        break;
                    }
                }
            }
            return boneOffsets;
        }

        /// <summary>
        /// Identity of a resolved mesh export, used to dedupe meshes reachable through multiple references
        /// (e.g. an actor's mesh component and its BioMorphFace's base head).
        /// </summary>
        private static (string, int) MeshIdentityKey(ExportEntry mesh) => (mesh.InstancedFullPath, mesh.UIndex);

        /// <summary>
        /// Deforms the vertices of an intermediate mesh according to their skin weights, for every bone that moved
        /// between the rest pose and the final baked skeleton pose. Used by the BioMorphFace export so the baked
        /// vertex positions agree with the baked bone positions.
        /// </summary>
        /// <remarks>
        /// Skeleton bone positions are local (parent-relative) transforms, so the offsets from m_aFinalSkeleton are
        /// local offsets too - a bone pushed 1 unit along its local Z does not necessarily move 1 unit along the
        /// mesh's Z. Each offset is therefore first rotated into component space by the accumulated transform of the
        /// bone's parent chain, using the same math as <c>AnimSequencePlayer.ComputeSkinningMatrices</c> (local =
        /// R * T, componentSpace = local * parentComponentSpace). The bone's own rotation drops out because
        /// m_aFinalSkeleton only moves positions: the bone's world origin shifts by offset * parentComponentSpace,
        /// and skinned vertices follow that shift weighted by their influence - exactly what the game does.
        /// </remarks>
        private static void ApplyBoneOffsetsToIntermediateVertices(IntermediateMesh mesh, IReadOnlyDictionary<string, Vector3> boneOffsets)
        {
            if (mesh.Skeleton == null || mesh.Skeleton.Count == 0 || mesh.LODs == null)
            {
                return;
            }
            // translate the name-keyed offsets into this mesh's bone index space (a hair mesh may order bones differently)
            var offsetsByBoneIndex = new Dictionary<int, Vector3>();
            for (int i = 0; i < mesh.Skeleton.Count; i++)
            {
                if (boneOffsets.TryGetValue(mesh.Skeleton[i].Name, out var offset))
                {
                    offsetsByBoneIndex[i] = offset;
                }
            }
            if (offsetsByBoneIndex.Count == 0)
            {
                return;
            }
            // component-space transform per bone, built from the rest-pose local transforms exactly like
            // AnimPlayer.ComputeBindPose does. Only the rotation part of the parent chain matters here - translating
            // a bone never changes its (or its ancestors') rotation - so using the baked positions is fine.
            var componentSpace = new Matrix4x4[mesh.Skeleton.Count];
            for (int i = 0; i < mesh.Skeleton.Count; i++)
            {
                var bone = mesh.Skeleton[i];
                var localTransform = Matrix4x4.CreateFromQuaternion(bone.Rotation) * Matrix4x4.CreateTranslation(bone.Position);
                if (bone.ParentIndex >= 0 && bone.ParentIndex < i)
                {
                    componentSpace[i] = localTransform * componentSpace[bone.ParentIndex];
                }
                else
                {
                    componentSpace[i] = localTransform;
                }
            }
            // the offset each moved bone applies to its vertices, in component space
            var worldOffsetsByBoneIndex = new Dictionary<int, Vector3>(offsetsByBoneIndex.Count);
            foreach (var (boneIndex, offset) in offsetsByBoneIndex)
            {
                int parentIndex = mesh.Skeleton[boneIndex].ParentIndex;
                Matrix4x4 parentComponentSpace = parentIndex >= 0 && parentIndex < boneIndex
                    ? componentSpace[parentIndex]
                    : Matrix4x4.Identity;
                worldOffsetsByBoneIndex[boneIndex] = Vector3.TransformNormal(offset, parentComponentSpace);
            }
            // all sections of a LOD share the same vertex list instance; dedupe on the list itself so each vertex
            // is only deformed once. IntermediateVertex is a struct, so mutations must go back through the indexer.
            var processedVertexLists = new HashSet<List<IntermediateVertex>>();
            foreach (var lod in mesh.LODs)
            {
                foreach (var section in lod.Sections)
                {
                    if (!processedVertexLists.Add(section.Vertices))
                    {
                        continue;
                    }
                    for (int v = 0; v < section.Vertices.Count; v++)
                    {
                        var vertex = section.Vertices[v];
                        foreach (var (influenceBone, weight) in vertex.Influences)
                        {
                            if (worldOffsetsByBoneIndex.TryGetValue(influenceBone, out var worldOffset))
                            {
                                vertex.Position += worldOffset * weight;
                            }
                        }
                        section.Vertices[v] = vertex;
                    }
                }
            }
        }

        private static IEnumerable<IntermediateMesh> BioPawnToIntermediateMeshes(ExportEntry export, MaterialExportLevel materialSetting, PackageCache cache = null)
        {
            cache ??= new PackageCache();
            var props = export.GetProperties();
            ExportEntry GetMeshComponent(string name)
            {
                return props.GetProp<ObjectProperty>(name)?.ResolveToExport(export.FileRef, cache);
            }
            ExportEntry[] GetMeshComponentArray(string name)
            {
                return [..props.GetProp<ArrayProperty<ObjectProperty>>(name)?.Select(x => x?.ResolveToExport(export.FileRef, cache)) ?? []];
            }

            // the properties are inconsistent across games and classes, but this should cover BioPawn from any game or SFXStuntActor
            IEnumerable<ExportEntry> meshComponents = [
                GetMeshComponent("SkeletalMeshComponent"),
                GetMeshComponent("Mesh"),
                GetMeshComponent("BodyMesh"),
                GetMeshComponent("m_oHeadMesh"),
                GetMeshComponent("HeadMesh"),
                GetMeshComponent("m_oHeadGearMesh"),
                GetMeshComponent("HelmetMesh"),
                GetMeshComponent("HeadGearMesh"),
                GetMeshComponent("m_oHairMesh"),
                GetMeshComponent("HairMesh"),
                GetMeshComponent("m_oVisorMesh"),
                GetMeshComponent("m_oFacePlateMesh"),
                ..GetMeshComponentArray("m_aoMeshes"),
                ..GetMeshComponentArray("m_aoAccessories")
            ];

            // The actor's BioMorphFace owns the face meshes and their material texture overrides; the game
            // applies those overrides pawn-wide, so every exported mesh receives them.
            var morphFace = ResolveBioMorphFace(export, cache);
            var textureOverrides = morphFace != null ? GetBioMorphFaceTextureOverrides(morphFace, cache) : null;
            var morphMeshes = morphFace != null ? GetBioMorphFaceMeshes(morphFace, cache) : [];

            // Dedupe on the resolved mesh, not the component: a mesh referenced by both an actor component
            // and the BioMorphFace must only be exported once. The component path runs first, so the
            // component's own material overrides win for shared meshes.
            var seenMeshes = new HashSet<(string, int)>();
            foreach (var meshComponent in meshComponents.Where(x => x != null).Distinct())
            {
                var skelMesh = meshComponent.GetProperty<ObjectProperty>("SkeletalMesh")?.ResolveToExport(meshComponent.FileRef, cache);
                if (skelMesh == null || !seenMeshes.Add(MeshIdentityKey(skelMesh)))
                {
                    continue;
                }
                var materials = meshComponent.GetProperty<ArrayProperty<ObjectProperty>>("Materials")?.Select(x => x.ResolveToExport(meshComponent.FileRef, cache)) ?? [];
                var skelBinary = skelMesh.GetBinaryData<SkeletalMesh>();
                // if the BioMorphFace owns this mesh, bake its morph deformation in (vertices for the base head,
                // bone offsets for everything it lists)
                var meshKey = MeshIdentityKey(skelMesh);
                var morphEntry = morphMeshes.FirstOrDefault(m => MeshIdentityKey(m.Mesh) == meshKey);
                Dictionary<string, Vector3> boneOffsets = [];
                if (morphEntry.Mesh != null)
                {
                    if (morphEntry.IsBaseHead)
                    {
                        BakeMorphVerticesIntoMesh(morphFace, skelBinary);
                    }
                    boneOffsets = BakeFinalSkeletonIntoMesh(morphFace, skelBinary);
                }
                var intermediate = ToIntermediateMesh(skelBinary, materialSetting, [.. materials], textureOverrides);
                if (intermediate == null)
                {
                    continue;
                }
                if (boneOffsets.Count > 0)
                {
                    ApplyBoneOffsetsToIntermediateVertices(intermediate, boneOffsets);
                }
                yield return intermediate;
            }

            // BioMorphFace meshes no actor component references (hair/other meshes) - export those too
            foreach (var (morphMesh, isBaseHead) in morphMeshes)
            {
                if (!seenMeshes.Add(MeshIdentityKey(morphMesh)))
                {
                    continue;
                }
                var skelBinary = morphMesh.GetBinaryData<SkeletalMesh>();
                if (isBaseHead)
                {
                    BakeMorphVerticesIntoMesh(morphFace, skelBinary);
                }
                var boneOffsets2 = BakeFinalSkeletonIntoMesh(morphFace, skelBinary);
                var intermediate = ToIntermediateMesh(skelBinary, materialSetting, textureOverrides: textureOverrides);
                if (intermediate == null)
                {
                    continue;
                }
                if (boneOffsets2.Count > 0)
                {
                    ApplyBoneOffsetsToIntermediateVertices(intermediate, boneOffsets2);
                }
                yield return intermediate;
            }
        }

        private static IntermediateMesh SkeletalMeshComponentToIntermediateMesh(ExportEntry export, MaterialExportLevel materialSetting, PackageCache cache = null)
        {
            cache ??= new PackageCache();
            var skelMesh = export.GetProperty<ObjectProperty>("SkeletalMesh")?.ResolveToExport(export.FileRef, cache);
            if (skelMesh == null)
            {
                return null;
            }
            var materials = export.GetProperty<ArrayProperty<ObjectProperty>>("Materials")?.Select(x => x.ResolveToExport(export.FileRef, cache)) ?? [];
            return ToIntermediateMesh(skelMesh.GetBinaryData<SkeletalMesh>(), materialSetting, [.. materials]);
        }

        private static IntermediateMesh ToIntermediateMesh(StaticMesh mesh, MaterialExportLevel materialSetting)
        {
            if (mesh.Export.Game == MEGame.UDK)
            {
                throw new NotImplementedException("Exporting static meshes from UDK is not implemented.");
            }
            var intermediateMesh = new IntermediateMesh()
            {
                Name = mesh.Export.ObjectName.Instanced
            };

            // materials
            List<int> materialMap = [];
            foreach (var lod in mesh.LODModels)
            {
                foreach (var element in lod.Elements)
                {
                    var matUIndex = element.Material;
                    var matMapIndex = materialMap.IndexOf(matUIndex);
                    // The first time we encounter any material (by UIndex) add it to the mapping list
                    if (matMapIndex == -1)
                    {
                        materialMap.Add(matUIndex);
                    }
                }
            }
            foreach (var mat in materialMap)
            {
                var intermediateMat = ToIntermediateMaterial(mesh.Export.FileRef.GetEntry(mat), materialSetting);
                intermediateMesh.Materials.Add(intermediateMat);
            }

            // LODs
            for (int i = 0; i < mesh.LODModels.Length; i++)
            {
                intermediateMesh.LODs.Add(ToIntermediateLod(mesh.LODModels[i], i, materialMap));
            }

            // Collision mesh
            var collisionMeshGeometry = mesh.GetCollisionMeshProperty(mesh.Export.FileRef);

            if (collisionMeshGeometry != null)
            {
                intermediateMesh.CollisionMeshElements = [];
                if (collisionMeshGeometry?.GetProp<ArrayProperty<StructProperty>>("ConvexElems") is ArrayProperty<StructProperty> convexElems)
                {
                    foreach (StructProperty convexElem in convexElems)
                    {
                        intermediateMesh.CollisionMeshElements.Add(ToIntermediateCollision(convexElem));
                    }
                }
            }
            return intermediateMesh;
        }

        private static IntermediateCollisionElement ToIntermediateCollision(StructProperty convexElem)
        {
            var intermediateCollision = new IntermediateCollisionElement();

            var faceTriData = convexElem.GetProp<ArrayProperty<IntProperty>>("FaceTriData");
            for (int i = 0; i < faceTriData.Count; i += 3)
            {
                intermediateCollision.Triangles.Add(new IntermediateTriangle()
                {
                    VertIndex1 = faceTriData[i].Value,
                    VertIndex2 = faceTriData[i + 1].Value,
                    VertIndex3 = faceTriData[i + 2].Value
                });
            }

            var vertexData = convexElem.GetProp<ArrayProperty<StructProperty>>("VertexData");
            foreach (StructProperty vertex in vertexData)
            {
                float x = vertex.GetProp<FloatProperty>("X").Value;
                float y = vertex.GetProp<FloatProperty>("Y").Value;
                float z = vertex.GetProp<FloatProperty>("Z").Value;
                intermediateCollision.Vertices.Add(new Vector3(x, z, y));
            }

            return intermediateCollision;
        }

        private static IntermediateLOD ToIntermediateLod(StaticMeshRenderData lod, int index, IEnumerable<int> materialMapping)
        {
            var intermediateLod = new IntermediateLOD()
            {
                Index = index
            };

            // shared vertices across all sections
            List<IntermediateVertex> vertices = [];
            for (int i = 0; i < lod.VertexBuffer.VertexData.Length; i++)
            {
                var vert = lod.VertexBuffer.VertexData[i];
                List<Vector2> uvs = [];
                if (lod.VertexBuffer.bUseFullPrecisionUVs)
                {
                    uvs.AddRange(vert.FullPrecisionUVs);
                }
                else
                {
                    uvs.AddRange(vert.HalfPrecisionUVs.Select(x => (Vector2)x));
                }

                var intermediateVert = new IntermediateVertex()
                {
                    OriginalIndex = i,
                    Position = lod.PositionVertexBuffer.VertexData[i],
                    Normal = (Vector3)vert.TangentZ,
                    Tangent = (Vector3)vert.TangentX,
                    BiTangentDirection = vert.TangentZ.W / 127.5f - 1,
                    UVs = uvs,
                };
                vertices.Add(intermediateVert);
            }

            foreach (var element in lod.Elements)
            {
                var intermediateSection = new IntermediateMeshSection
                {
                    Vertices = vertices,
                    MaterialIndex = materialMapping.IndexOf(element.Material)
                };

                // other code comments indicate that sometimes the index buffer is not present and we need to look at the kdops data for the triangles,
                // however, no mesh in any of the three games or the remaster actually does this
                for (int i = (int)element.FirstIndex; i < element.FirstIndex + element.NumTriangles * 3; i += 3)
                {
                    intermediateSection.Triangles.Add(new IntermediateTriangle()
                    {
                        VertIndex1 = lod.IndexBuffer[i],
                        VertIndex2 = lod.IndexBuffer[i + 1],
                        VertIndex3 = lod.IndexBuffer[i + 2],
                    });
                }

                intermediateLod.Sections.Add(intermediateSection);
            }

            return intermediateLod;
        }

        private static IntermediateMaterial ToIntermediateMaterial(IEntry material, MaterialExportLevel materialSetting, IReadOnlyDictionary<string, ExportEntry> textureOverrides = null)
        {
            var intermediateMat = new IntermediateMaterial();
            if (material == null)
            {
                intermediateMat.Name = "null";
            }
            else
            {
                // Blender (prior to 5.x) truncates material names to 63 characters, which screws up my re-importing
                // try the shorter just object name in that case
                intermediateMat.Name = material.MemoryFullPath.Length < 63 ? material.MemoryFullPath : material.ObjectNameString;
                if (materialSetting == MaterialExportLevel.Basic)
                {
                    if (material is ImportEntry imp)
                    {
                        material = EntryImporter.ResolveImport(imp, new PackageCache());
                    }
                    // A failed import resolution leaves us with null; the mesh still exports with an unnamed material slot
                    if (material is ExportEntry matExport)
                    {
                        MaterialHelper.FindBestDiffAndNormForMaterial(matExport, textureOverrides, out var diff, out var norm);
                        if (diff != null)
                        {
                            intermediateMat.DiffTexture = new Texture2D(diff);
                        }
                        if (norm != null)
                        {
                            intermediateMat.NormalTexture = new Texture2D(norm);
                        }
                        var baseMat = matExport.GetBaseMaterial();
                        var twoSidedProp = baseMat?.GetProperty<BoolProperty>("TwoSided");
                        if (twoSidedProp != null && twoSidedProp.Value)
                        {
                            intermediateMat.TwoSided = true;
                        }
                    }
                }
            }
            return intermediateMat;
        }

        private static IntermediateMesh ToIntermediateMesh(SkeletalMesh mesh, MaterialExportLevel materialSetting, ExportEntry[] overrideMaterials = null, IReadOnlyDictionary<string, ExportEntry> textureOverrides = null)
        {
            if (mesh.Export.Game == MEGame.UDK)
            {
                throw new NotImplementedException("Exporting skeletal meshes from UDK is not implemented.");
            }
            overrideMaterials ??= [];
            var intermediateMesh = new IntermediateMesh()
            {
                Name = mesh.Export.ObjectName.Instanced
            };

            // materials
            for (int i = 0; i < mesh.Materials.Length; i++)
            {
                var mat = overrideMaterials.Length > i ? overrideMaterials[i] : mesh.Export.FileRef.GetEntry(mesh.Materials[i]);
                intermediateMesh.Materials.Add(ToIntermediateMaterial(mat, materialSetting, textureOverrides));
            }

            // skeleton
            intermediateMesh.Skeleton = [];
            for (int i = 0; i < mesh.RefSkeleton.Length; i++)
            {
                var bone = mesh.RefSkeleton[i];
                intermediateMesh.Skeleton.Add(new IntermediateBone()
                {
                    Index = i,
                    Name = bone.Name.Instanced,
                    ParentIndex = bone.ParentIndex,
                    NumChildren = bone.NumChildren,
                    Position = bone.Position,
                    Rotation = bone.Orientation
                });
            }

            // Sockets
            var socketProp = mesh.Export.GetProperty<ArrayProperty<ObjectProperty>>("Sockets");
            if (socketProp != null)
            {
                foreach (var socket in socketProp)
                {
                    var socketObject = socket.ResolveToExport(mesh.Export.FileRef, new PackageCache());
                    var intermediateSocket = new IntermediateSocket()
                    {
                        Name = socketObject.GetProperty<NameProperty>("SocketName").Value.Instanced,
                        Bone = socketObject.GetProperty<NameProperty>("BoneName").Value.Instanced,
                        RelativeLocation = Vector3.Zero,
                        RelativeRotation = Quaternion.Identity,
                        RelativeScale = Vector3.One
                    };
                    var locationProp = socketObject.GetProperty<StructProperty>("RelativeLocation");
                    if (locationProp != null)
                    {
                        intermediateSocket.RelativeLocation = new Vector3(locationProp.GetProp<FloatProperty>("X"), locationProp.GetProp<FloatProperty>("Y"), locationProp.GetProp<FloatProperty>("Z"));
                    }
                    var rotationProp = socketObject.GetProperty<StructProperty>("RelativeRotation");
                    if (rotationProp != null)
                    {
                        intermediateSocket.RelativeRotation = FromYawPitchRoll(
                            rotationProp.GetProp<IntProperty>("Yaw").Value.UnrealRotationUnitsToRadians(),
                            rotationProp.GetProp<IntProperty>("Pitch").Value.UnrealRotationUnitsToRadians(),
                            rotationProp.GetProp<IntProperty>("Roll").Value.UnrealRotationUnitsToRadians());
                    }
                    var scaleProp = socketObject.GetProperty<StructProperty>("RelativeScale");
                    if (scaleProp != null)
                    {
                        intermediateSocket.RelativeScale = new Vector3(scaleProp.GetProp<FloatProperty>("X"), scaleProp.GetProp<FloatProperty>("Y"), scaleProp.GetProp<FloatProperty>("Z"));
                    }
                    intermediateMesh.Sockets.Add(intermediateSocket);
                }
            }

            // LODs
            for (int i = 0; i < mesh.LODModels.Length; i++)
            {
                // some vanilla meshes switch around the material order in lower LODs. I don't know why, but we need to account for it in the export process
                int[] materialMapping = [.. Enumerable.Range(0, mesh.Materials.Length)];
                if (mesh.Export != null)
                {
                    var LODInfo = mesh.Export.GetProperty<ArrayProperty<StructProperty>>("LODInfo");
                    if (LODInfo != null && LODInfo.Count > i)
                    {
                        var matMap = LODInfo[i].GetProp<ArrayProperty<IntProperty>>("LODMaterialMap");
                        if (matMap != null)
                        {
                            int j = 0;
                            foreach (var idx in matMap.Select(x => x.Value))
                            {
                                materialMapping[j] = idx;
                                j++;
                            }
                        }
                    }
                }
                intermediateMesh.LODs.Add(ToIntermediateLod(mesh.LODModels[i], i, materialMapping));
            }
            return intermediateMesh;
        }

        private static IntermediateLOD ToIntermediateLod(StaticLODModel lod, int index, int[] materialMapping)
        {
            var intermediateLod = new IntermediateLOD()
            {
                Index = index
            };

            List<IntermediateVertex> vertices = [];

            if (lod.ME1VertexBufferGPUSkin is not null)
            {
                // ME1 stores skinning vertices in a different layout: SoftSkinVertex carries an explicit binormal
                // and full-precision UVs, and there is no GPUSkinVertex array at all
                for (int i = 0; i < lod.ME1VertexBufferGPUSkin.Length; i++)
                {
                    var originalVertex = lod.ME1VertexBufferGPUSkin[i];
                    // we need to find the chunk containing this vertex
                    var chunk = lod.Chunks.Last(x => x.BaseVertexIndex <= i);
                    List<(int influenceBone, float weight)> influences = [];
                    for (int j = 0; j < 4; j++)
                    {
                        var bone = chunk.BoneMap[originalVertex.InfluenceBones[j]];
                        var weight = originalVertex.InfluenceWeights[j] * weightUnpackScale;
                        if (weight > 0)
                        {
                            influences.Add((bone, weight));
                        }
                    }
                    vertices.Add(new IntermediateVertex()
                    {
                        Position = originalVertex.Position,
                        Normal = (Vector3)originalVertex.TangentZ,
                        Tangent = (Vector3)originalVertex.TangentX,
                        OriginalIndex = i,
                        UVs = [originalVertex.UV],
                        Influences = influences,
                        BiTangentDirection = originalVertex.TangentZ.W / 127.5f - 1
                    });
                }
            }
            else
            {
                for (int i = 0; i < lod.VertexBufferGPUSkin.VertexData.Length; i++)
                {
                    var originalVertex = lod.VertexBufferGPUSkin.VertexData[i];
                    // we need to find the chunk containing this vertex
                    var chunk = lod.Chunks.Last(x => x.BaseVertexIndex <= i);
                    List<(int influenceBone, float weight)> influences = [];
                    for (int j = 0; j < 4; j++)
                    {
                        var bone = chunk.BoneMap[originalVertex.InfluenceBones[j]];
                        var weight = originalVertex.InfluenceWeights[j] * weightUnpackScale;
                        if (weight > 0)
                        {
                            influences.Add((bone, weight));
                        }
                    }
                    vertices.Add(new IntermediateVertex()
                    {
                        Position = originalVertex.Position,
                        Normal = (Vector3)originalVertex.TangentZ,
                        Tangent = (Vector3)originalVertex.TangentX,
                        OriginalIndex = i,
                        UVs = [originalVertex.UV],
                        Influences = influences,
                        BiTangentDirection = originalVertex.TangentZ.W / 127.5f - 1
                    });
                }
            }

            for (var sectionIndex = 0; sectionIndex < lod.Sections.Length; sectionIndex++)
            {
                var section = lod.Sections[sectionIndex];
                var endIndex = sectionIndex == lod.Sections.Length - 1 ? lod.IndexBuffer.Length : (int)(lod.Sections[sectionIndex + 1].BaseIndex);
                var intermediateSection = new IntermediateMeshSection
                {
                    MaterialIndex = materialMapping[section.MaterialIndex],
                    // use the same vertices for all mesh sections so we don't need to reindex all the triangles
                    Vertices = vertices
                };

                for (int i = (int)section.BaseIndex; i < endIndex; i += 3)
                {
                    intermediateSection.Triangles.Add(new IntermediateTriangle()
                    {
                        VertIndex1 = lod.IndexBuffer[i],
                        VertIndex2 = lod.IndexBuffer[i + 1],
                        VertIndex3 = lod.IndexBuffer[i + 2],
                    });
                }

                intermediateLod.Sections.Add(intermediateSection);
            }

            return intermediateLod;
        }

        private static ModelRoot ToGltf(IEnumerable<IntermediateMesh> meshes, string versionInfo = null, Action<NodeBuilder[], IntermediateMesh> afterSkeleton = null)
        {
            if (!meshes.Any())
            {
                // it will output an empty gltf, which will error upon trying to import into Blender.
                return null;
            }
            var scene = new SceneBuilder();

            Dictionary<IntermediateMesh, NodeBuilder[]> skeletonMap = [];

            foreach (var mesh in meshes)
            {
                // Make a root node that all of the LODs will be under. This matches Blender's export of skeletal meshes and makes it easier to group them back up
                var containerNode = new NodeBuilder(mesh.Name);
                scene.AddNode(containerNode);

                // Materials
                List<MaterialBuilder> mats = [];
                foreach (var intermediateMat in mesh.Materials)
                {
                    var mat = new MaterialBuilder(intermediateMat.Name);
                    mat.WithDoubleSide(intermediateMat.TwoSided);
                    // TODO the whole texture thing is very slow. Should look into making it faster. 
                    if (intermediateMat.DiffTexture != null)
                    {
                        try
                        {
                            var imageBytes = intermediateMat.DiffTexture.GetPNG(intermediateMat.DiffTexture.GetTopMip());
                            var diffImage = ImageBuilder.From(imageBytes, intermediateMat.DiffTexture.Export.ObjectNameString);
                            diffImage.AlternateWriteFileName = $"{intermediateMat.DiffTexture.Export.ObjectNameString}.*";
                            mat.WithBaseColor(diffImage);
                        }
                        catch (FileNotFoundException)
                        {
                            // tfc not found; default to black
                            mat.WithBaseColor(new Vector4(0, 0, 0, 1));
                        }

                    }
                    if (intermediateMat.NormalTexture != null)
                    {
                        try
                        {
                            var topMip = intermediateMat.NormalTexture.GetTopMip();
                            var w = topMip.width;
                            var h = topMip.height;
                            var rawBytes = Textures.Image.convertRawToARGB(
                                Texture2D.GetTextureData(topMip, intermediateMat.NormalTexture.Export.Game),
                                ref w,
                                ref h,
                                Textures.Image.getPixelFormatType(intermediateMat.NormalTexture.TextureFormat));

                            for (int i = 0; i < w * h; i++)
                            {
                                var baseIndex = 4 * i;
                                // invert G
                                rawBytes[baseIndex + 1] = (byte)(256 - rawBytes[baseIndex + 1]);
                                
                                // calculate B and store it
                                // R
                                var x = ((float)rawBytes[baseIndex + 2] / 128f) - 1f;
                                // G
                                var y = ((float)rawBytes[baseIndex + 1] / 128f) - 1f;
                                var z = Math.Sqrt(1 - (x * x + y * y));

                                // store the calculated B value
                                rawBytes[baseIndex] = (byte)((z + 1) * 128 - 1);
                                // clear alpha
                                rawBytes[baseIndex + 3] = 255;
                            }
                            var normalMapBytes = Textures.Image.convertToPng(rawBytes, w, h, Textures.PixelFormat.ARGB).ToArray();

                            var normImage = ImageBuilder.From(normalMapBytes, $"{intermediateMat.NormalTexture.Export.ObjectNameString}_flipped");
                            normImage.AlternateWriteFileName = $"{intermediateMat.NormalTexture.Export.ObjectNameString}_flipped.*";
                            mat.WithNormal(normImage);
                        }
                        catch (FileNotFoundException)
                        {
                            // tfc not found; just don't put a normal on this material in this case
                        }
                    }
                    mats.Add(mat);
                }

                // LODs
                foreach (var lod in mesh.LODs)
                {
                    var name = lod.Index == 0 ? mesh.Name : $"{mesh.Name}_LOD{lod.Index}";
                    // SkeletalMesh version
                    if (mesh.Skeleton != null)
                    {
                        // the 4-generic MeshBuilder (explicit material type) is required for morph target support
                        var mb = new MeshBuilder<MaterialBuilder, VertexPositionNormalTangent, VertexTextureNOriginalIndex, VertexJoints4>(name);
                        foreach (var section in lod.Sections)
                        {
                            var primitive = mb.UsePrimitive(mats[section.MaterialIndex]);
                            var vertexBuilders = new VertexBuilder<VertexPositionNormalTangent, VertexTextureNOriginalIndex, VertexJoints4>?[section.Vertices.Count];
                            foreach (var tri in section.Triangles)
                            {
                                VertexBuilder<VertexPositionNormalTangent, VertexTextureNOriginalIndex, VertexJoints4> GetVert(int i)
                                {
                                    if (!vertexBuilders[i].HasValue)
                                    {
                                        var intermediateVert = section.Vertices[i];
                                        var vb = new VertexBuilder<VertexPositionNormalTangent, VertexTextureNOriginalIndex, VertexJoints4>()
                                            .WithGeometry(
                                                TransformVertexPositionToGltf(intermediateVert.Position),
                                                TransformDirectionToGltf(intermediateVert.Normal.Value),
                                                new Vector4(TransformDirectionToGltf(intermediateVert.Tangent.Value), intermediateVert.BiTangentDirection))
                                            .WithMaterial([.. intermediateVert.UVs])
                                            .WithSkinning(intermediateVert.Influences);
                                        vb.Material.OriginalIndex = intermediateVert.OriginalIndex;
                                        vertexBuilders[i] = vb;
                                    }
                                    return vertexBuilders[i].Value;
                                }
                                primitive.AddTriangle(GetVert(tri.VertIndex1), GetVert(tri.VertIndex2), GetVert(tri.VertIndex3));
                            }
                        }
                        // morph targets (only ever present for MorphTargetSet exports). All sections share one vertex list, so the
                        // morph delta's SourceIndex maps directly onto it, and the vertex geometry is reconstructed exactly as GetVert
                        // added it. UseMorphTarget registers the slot on every primitive, keeping morph indices consistent across them.
                        int highestMorphIndex = -1;
                        if (lod.Sections.Count > 0)
                        {
                            var sharedVertices = lod.Sections[0].Vertices;
                            for (int t = 0; t < mesh.MorphTargets.Count; t++)
                            {
                                var morphTarget = mesh.MorphTargets[t];
                                var lodDeltas = morphTarget.VertexDeltas.Where(x => x.Lod == lod.Index).ToList();
                                if (lodDeltas.Count == 0)
                                {
                                    continue;
                                }
                                var morphTargetBuilder = mb.UseMorphTarget(t);
                                highestMorphIndex = t;
                                foreach (var delta in lodDeltas)
                                {
                                    if ((uint)delta.SourceIndex >= (uint)sharedVertices.Count)
                                    {
                                        continue;
                                    }
                                    var intermediateVert = sharedVertices[delta.SourceIndex];
                                    if (intermediateVert.Normal is null || intermediateVert.Tangent is null)
                                    {
                                        // can't reconstruct the exact vertex geometry this vertex was added with; skip the delta
                                        continue;
                                    }
                                    var geometry = new VertexPositionNormalTangent(
                                        TransformVertexPositionToGltf(intermediateVert.Position),
                                        TransformDirectionToGltf(intermediateVert.Normal.Value),
                                        new Vector4(TransformDirectionToGltf(intermediateVert.Tangent.Value), intermediateVert.BiTangentDirection));
                                    morphTargetBuilder.SetVertexDelta(geometry, (TransformVertexPositionToGltf(delta.PositionDelta), TransformNormalDeltaToGltf(delta.NormalDelta)));
                                }
                            }
                        }
                        var meshNode = new NodeBuilder();
                        // hide lower LODs by default; Blender doesn't import this as of this writing, but they are actively working on it and it is safely ignored for now.
                        if (lod.Index != 0)
                        {
                            meshNode.IsVisible = false;
                        }
                        containerNode.AddNode(meshNode);
                        var rigidMesh = scene.AddRigidMesh(mb, meshNode);
                        rigidMesh.WithName(name);
                        // glTF 2.0 has no name field for morph targets; per the spec's implementation note, most authoring tools (and
                        // Blender's importer) use mesh.extras.targetNames: an array of strings whose length and order match the
                        // primitives' targets arrays. Morph slot indices are global target indices (empty slots keep their position),
                        // so names [0..highestMorphIndex] line up 1:1 with the exported targets.
                        if (highestMorphIndex >= 0)
                        {
                            var targetNames = new JsonArray();
                            for (int t = 0; t <= highestMorphIndex; t++)
                            {
                                targetNames.Add(mesh.MorphTargets[t].Name);
                            }
                            mb.Extras = new JsonObject
                            {
                                ["targetNames"] = targetNames
                            };
                        }
                    }
                    // StaticMesh version
                    else
                    {
                        var mb = new MeshBuilder<VertexPositionNormalTangent, VertexTextureNOriginalIndex, VertexEmpty>(name);

                        foreach (var section in lod.Sections)
                        {
                            var primitive = mb.UsePrimitive(mats[section.MaterialIndex]);
                            var vertexBuilders = new VertexBuilder<VertexPositionNormalTangent, VertexTextureNOriginalIndex, VertexEmpty>?[section.Vertices.Count];
                            foreach (var tri in section.Triangles)
                            {
                                VertexBuilder<VertexPositionNormalTangent, VertexTextureNOriginalIndex, VertexEmpty> GetVert(int i)
                                {
                                    if (!vertexBuilders[i].HasValue)
                                    {
                                        var intermediateVert = section.Vertices[i];
                                        var vb = new VertexBuilder<VertexPositionNormalTangent, VertexTextureNOriginalIndex, VertexEmpty>()
                                            .WithGeometry(
                                                TransformVertexPositionToGltf(intermediateVert.Position),
                                                TransformDirectionToGltf(intermediateVert.Normal.Value),
                                                new Vector4(TransformDirectionToGltf(intermediateVert.Tangent.Value), intermediateVert.BiTangentDirection))
                                            .WithMaterial([.. intermediateVert.UVs]);
                                        vb.Material.OriginalIndex = intermediateVert.OriginalIndex;
                                        vertexBuilders[i] = vb;
                                    }
                                    return vertexBuilders[i].Value;
                                }
                                primitive.AddTriangle(GetVert(tri.VertIndex1), GetVert(tri.VertIndex2), GetVert(tri.VertIndex3));
                            }
                        }
                        var meshNode = new NodeBuilder();
                        // hide lower LODs by default; Blender doesn't import this as of this writing, but they are actively working on it and it is safely ignored for now.
                        if (lod.Index != 0)
                        {
                            meshNode.IsVisible = false;
                        }
                        containerNode.AddNode(meshNode);
                        var rigidMesh = scene.AddRigidMesh(mb, meshNode);
                        rigidMesh.WithName(name);
                    }
                }


                if (mesh.CollisionMeshElements != null)
                {
                    var collisionMat = new MaterialBuilder("CollisionMaterial")
                        // white, semitransparent material
                        .WithBaseColor(new Vector4(1,1,1,0.3f)).WithAlpha(SharpGLTF.Materials.AlphaMode.BLEND); 

                    for (int i = 0; i < mesh.CollisionMeshElements.Count; i++)
                    {
                        var name = $"{mesh.Name}_Collision_{i}";
                        var collisionElement = mesh.CollisionMeshElements[i];

                        var mb = new MeshBuilder<VertexPosition, VertexEmpty, VertexEmpty>(name);
                        var primitive = mb.UsePrimitive(collisionMat);

                        foreach (var tri in collisionElement.Triangles)
                        {
                            VertexBuilder<VertexPosition, VertexEmpty, VertexEmpty> GetVert(int i)
                            {
                                var intermediateVert = collisionElement.Vertices[i];
                                var vb = new VertexBuilder<VertexPosition, VertexEmpty, VertexEmpty>()
                                    .WithGeometry(intermediateVert / ScaleFactor);
                                return vb;
                            }
                            primitive.AddTriangle(GetVert(tri.VertIndex1), GetVert(tri.VertIndex2), GetVert(tri.VertIndex3));
                        }

                        var meshNode = new NodeBuilder();
                        containerNode.AddNode(meshNode);
                        var rigidMesh = scene.AddRigidMesh(mb, meshNode);
                        rigidMesh.WithName(name);
                    }
                }

                // skeleton/sockets
                if (mesh.Skeleton != null)
                {
                    NodeBuilder[] skeletonNodes = new NodeBuilder[mesh.Skeleton.Count];
                    // one pass to create all the nodes without the hierarchy
                    for (int i = 0; i < mesh.Skeleton.Count; i++)
                    {
                        var bone = mesh.Skeleton[i];
                        var nb = new NodeBuilder(bone.Name);
                        if (bone.ParentIndex == -1 || bone.ParentIndex == i)
                        {
                            // this is a root bone; change the local transform to account for the coordiante system differences
                            nb.WithLocalTranslation(TransformRootBonePositionToGltf(bone.Position))
                                .WithLocalRotation(TransformRootBoneRotationToGltf(bone.Rotation));
                            containerNode.AddNode(nb);
                        }
                        else
                        {
                            nb.WithLocalTranslation(TransformBonePositionToGltf(bone.Position))
                                .WithLocalRotation(TransformBoneRotationToGltf(bone.Rotation));
                        }
                        skeletonNodes[i] = nb;
                    }
                    // another pass to connect the hierarchy up
                    for (int i = 0; i < mesh.Skeleton.Count; i++)
                    {
                        var bone = mesh.Skeleton[i];
                        var nb = skeletonNodes[i];
                        if (bone.ParentIndex == -1 || bone.ParentIndex == i)
                        {
                            // this is a root bone; we don't need to do anything here
                            continue;
                        }
                        else
                        {
                            var parent = skeletonNodes[bone.ParentIndex];
                            parent.AddNode(nb);
                        }
                    }
                    // finish sockets by creating nodes under the bones they are attached to
                    for (int i = 0; i < mesh.Skeleton.Count; i++)
                    {
                        var nb = skeletonNodes[i];
                        var sockets = mesh.Sockets.FindAll(x => x.Bone == nb.Name);
                        foreach (var socket in sockets)
                        {
                            var socketBuilder = new NodeBuilder(socket.Name)
                                .WithLocalTranslation(TransformBonePositionToGltf(socket.RelativeLocation))
                                .WithLocalRotation(TransformSocketRotationToGltf(socket.RelativeRotation))
                                .WithLocalScale(TransformScaleToGltf(socket.RelativeScale));
                            nb.AddNode(socketBuilder);
                        }
                    }
                    // Blender auto-activates the first animation it imports from a glTF, which would immediately deform the mesh with
                    // the first morph target's bone offsets. So when any morph target has bone offsets, prepend a "Rest pose" animation
                    // that keys every bone at its rest position (single key at t=0), ensuring the file opens undistorted. It can't be an
                    // empty placeholder because the glTF spec requires animations to have channels and samplers.
                    if (mesh.MorphTargets.Any(t => t.BoneOffsets.Count > 0))
                    {
                        for (int i = 0; i < mesh.Skeleton.Count; i++)
                        {
                            var bone = mesh.Skeleton[i];
                            bool isRootBone = bone.ParentIndex == -1 || bone.ParentIndex == i;
                            var restPosition = isRootBone
                                ? TransformRootBonePositionToGltf(bone.Position)
                                : TransformBonePositionToGltf(bone.Position);
                            skeletonNodes[i].UseTranslation("Rest pose").WithPoint(0f, restPosition);
                        }
                    }
                    // morph target bone offsets become single-key translation animations named after the morph target, matching the
                    // semantics of the PSA file that the PSK experiments export: the offset is added to the bone's rest position and no
                    // rotation is animated (rest rotation is kept). Bones without an offset in a given morph target get no channel.
                    foreach (var morphTarget in mesh.MorphTargets)
                    {
                        foreach (var (boneIndex, offset) in morphTarget.BoneOffsets)
                        {
                            if ((uint)boneIndex >= (uint)skeletonNodes.Length)
                            {
                                continue;
                            }
                            var bone = mesh.Skeleton[boneIndex];
                            bool isRootBone = bone.ParentIndex == -1 || bone.ParentIndex == boneIndex;
                            var gltfPosition = isRootBone
                                ? TransformRootBonePositionToGltf(bone.Position + offset)
                                : TransformBonePositionToGltf(bone.Position + offset);
                            skeletonNodes[boneIndex].UseTranslation(morphTarget.Name).WithPoint(0f, gltfPosition);
                        }
                    }
                    skeletonMap.Add(mesh, skeletonNodes);
                    // animation exports hook in here to attach animation channels to the skeleton nodes
                    // before the scene is built; plain mesh exports pass no hook
                    afterSkeleton?.Invoke(skeletonNodes, mesh);
                }
            }
            
            var gltf = scene.ToGltf2(new SceneBuilderSchema2Settings()
            {
                AllowArmatureDuplicatedNames = true
            });
            gltf.Asset.Generator = $"{versionInfo ?? "Legendary Explorer Core"}";

            foreach (var (mesh, skeletonNodes) in skeletonMap)
            {
                // find the root node of this mesh
                var rootNode = gltf.LogicalNodes.First(node => node.Name == mesh.Name);
                // collect the real nodes for the skeleton, in the exact same order
                var jointNodes = skeletonNodes.Select(x => rootNode.FindNode(y => y.Name == x.Name)).ToArray();
                // manually create the skin and then connect it up to the nodes containing the meshes
                var skin = gltf.CreateSkin(mesh.Name);
                skin.BindJoints(Matrix4x4.Identity, jointNodes);
                foreach (var node in rootNode.VisualChildren)
                {
                    if (node.Mesh != null)
                    {
                        node.WithSkin(skin);
                    }
                }
            }

            return gltf;
        }

        private static Vector3 TransformVertexPositionToGltf(Vector3 input)
        {
            return new Vector3(input.X, input.Z, input.Y) / ScaleFactor;
        }

        private static Vector3 TransformDirectionToGltf(Vector3 input)
        {
            return Vector3.Normalize(new Vector3(input.X, input.Z, input.Y));
        }

        private static Vector3 TransformNormalDeltaToGltf(Vector3 input)
        {
            // same X/Z swap as positions and directions, but magnitude-preserving: this is a delta,
            // not a unit direction, so normalizing it would break shape key blending
            return new Vector3(input.X, input.Z, input.Y);
        }

        private static Vector3 TransformBonePositionToGltf(Vector3 input)
        {
            return new Vector3(input.X, -input.Y, input.Z) / ScaleFactor;
        }


        private static Quaternion TransformRootBoneRotationToGltf(Quaternion input)
        {
            // add a -90 degree rotation around the x axis
            var transform = new Quaternion(Root2Over2, 0, 0, -Root2Over2);
            return Quaternion.Normalize(transform * input);
        }

        private static Vector3 TransformRootBonePositionToGltf(Vector3 input)
        {
            return new Vector3(input.X, input.Z, input.Y) / ScaleFactor;
        }

        private static Vector3 TransformScaleToGltf(Vector3 input)
        {
            return new Vector3(input.X, input.Z, input.Y);
        }

        private static Quaternion TransformSocketRotationToGltf(Quaternion input)
        {
            // fix coordinate system differences
            var temp = new Quaternion(input.X, -input.Z, input.Y, input.W);
            // add a 90 degree rotation
            temp = new Quaternion(Root2Over2, 0, 0, Root2Over2) * temp;
            return Quaternion.Normalize(temp);
        }

        private static Quaternion TransformBoneRotationToGltf(Quaternion input)
        {
            // first, get it into the form glTF expects due to the swapped axes
            var temp = new Quaternion(input.X, input.Z, input.Y, -input.W);
            // next, we undo the rotation introduced by the parent
            temp = new Quaternion(Root2Over2, 0, 0, Root2Over2) * temp;
            // finally, we rotate the child in its local axes
            temp = temp * new Quaternion(Root2Over2, 0, 0, -Root2Over2);
            return Quaternion.Normalize(temp);
        }

        private static void ApplyAnimationToSkeleton(NodeBuilder[] skeletonNodes, List<IntermediateBone> bones, AnimSequence animSeq, string animName)
        {
            animSeq.DecompressAnimationData();

            // same formula BVH export uses, with the same fallback
            float frameTime = animSeq.NumFrames > 1 && animSeq.SequenceLength > 0f
                ? animSeq.SequenceLength / (animSeq.NumFrames * animSeq.RateScale)
                : 1f / 30f;

            var shouldBoneUsePositionTrack = animSeq.GetPositionTrackFilter();

            var boneToTrack = new Dictionary<string, AnimTrack>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < animSeq.Bones.Count && i < animSeq.RawAnimationData.Count; i++)
            {
                boneToTrack[animSeq.Bones[i]] = animSeq.RawAnimationData[i];
            }

            for (int i = 0; i < bones.Count; i++)
            {
                var bone = bones[i];
                if (!boneToTrack.TryGetValue(bone.Name, out AnimTrack track))
                {
                    continue;
                }
                bool isRoot = bone.ParentIndex == -1 || bone.ParentIndex == i;
                var nb = skeletonNodes[i];

                // PSA.CreateFrom pads tracks that are shorter than NumFrames by repeating the last key;
                // do the same so every animation's duration matches the UE sequence exactly
                if (animSeq.NumFrames > 0 && track.Positions is { Count: > 0 } && shouldBoneUsePositionTrack(bone.Name))
                {
                    var ch = nb.UseTranslation(animName);
                    for (int f = 0; f < animSeq.NumFrames; f++)
                    {
                        var pos = track.Positions.Count > f ? track.Positions[f] : track.Positions[^1];
                        var p = isRoot
                            ? TransformRootBonePositionToGltf(pos)
                            : TransformBonePositionToGltf(pos);
                        ch.WithPoint(f * frameTime, p);
                    }
                }

                if (animSeq.NumFrames > 0 && track.Rotations is { Count: > 0 })
                {
                    var ch = nb.UseRotation(animName);
                    for (int f = 0; f < animSeq.NumFrames; f++)
                    {
                        // UE3 stores animation rotations conjugated relative to RefSkeleton bone orientations
                        // (see AnimSequencePlayer.ComputeSkinningMatrices). Undo that before applying the
                        // same transform the bind pose uses so the rest-pose keyframe matches bone.Orientation.
                        var rot = track.Rotations.Count > f ? track.Rotations[f] : track.Rotations[^1];
                        var raw = -Quaternion.Conjugate(rot);
                        var q = isRoot
                            ? TransformRootBoneRotationToGltf(raw)
                            : TransformBoneRotationToGltf(raw);
                        ch.WithPoint(f * frameTime, q);
                    }
                }
            }
        }

        /// <summary>
        /// Loads a glTF/glb file and converts each animation it contains into an AnimSequence,
        /// Linear/step channels sample between keys with hold-at-endpoints; cubic-spline channels evaluate
        /// the glTF curve directly. Tracks are sampled at ImportFrameRate; bone names are the targeted
        /// glTF node names.
        /// </summary>
        public static List<AnimSequence> ImportAnimSequencesFromGltfFile(string filePath)
        {
            var gltf = ModelRoot.Load(filePath, SharpGLTF.Validation.ValidationMode.Skip);
            return ImportAnimSequencesFromGltf(gltf);
        }

        /// <summary>An animation imported from a glTF together with the skinned mesh it was authored
        /// against: <see cref="MeshName"/> is the skin's (mesh's) name, and the sequence's Bones are that
        /// skin's joints — the definitive bone list, in skin order. The tracks are RAW: components the file
        /// left empty stay empty until <see cref="Fill"/> adds rest-pose keys — resolve translation-track
        /// info from the raw tracks before completing, or every bone will look like a translation bone.</summary>
        public sealed record GltfImportedAnimation(AnimSequence Sequence, string MeshName, GltfRestPoseFill Fill);

        /// <summary>Imports every animation bound to a skinned mesh. Animations whose channels target nodes
        /// outside one skin's joints are rejected and listed in <paramref name="rejected"/>; skeleton-only
        /// files yield nothing but rejections.</summary>
        public static List<GltfImportedAnimation> ImportAnimSequencesFromGltfFileWithSkins(string filePath, out List<string> rejected)
        {
            var gltf = ModelRoot.Load(filePath, SharpGLTF.Validation.ValidationMode.Skip);
            return ImportAnimSequencesFromGltfWithSkins(gltf, out rejected);
        }

        public static List<GltfImportedAnimation> ImportAnimSequencesFromGltfWithSkins(ModelRoot gltf, out List<string> rejected)
        {
            ArgumentNullException.ThrowIfNull(gltf);
            rejected = [];
            // joint node name -> the skin's name + its joint names (the definitive bone list)
            var jointInfo = new Dictionary<string, (string MeshName, List<string> Joints)>(StringComparer.OrdinalIgnoreCase);
            foreach (var skin in gltf.LogicalSkins)
            {
                var joints = skin.Joints.Select(j => j.Name).ToList();
                foreach (var joint in joints)
                {
                    jointInfo[joint] = (skin.Name, joints);
                }
            }
            var results = new List<GltfImportedAnimation>();
            foreach (var anim in gltf.LogicalAnimations)
            {
                var targetNames = anim.Channels.Where(c => c.TargetNode != null).Select(c => c.TargetNode.Name).Distinct().ToList();
                string meshName = null;
                List<string> joints = null;
                var offenders = new List<string>();
                foreach (var target in targetNames)
                {
                    if (!jointInfo.TryGetValue(target, out var info))
                    {
                        offenders.Add(target);
                        continue;
                    }
                    if (joints is null)
                    {
                        meshName = info.MeshName;
                        joints = info.Joints;
                    }
                    else if (!ReferenceEquals(joints, info.Joints))
                    {
                        offenders.Add(target);
                    }
                }
                if (offenders.Count > 0 || joints is null)
                {
                    rejected.Add(offenders.Count > 0
                        ? $"{anim.Name}: targets node(s) outside any skinned mesh's joints ({string.Join(", ", offenders)})"
                        : $"{anim.Name}: is not bound to a skinned mesh");
                    continue;
                }
                // The skin's joint hierarchy identifies the root bone — channel presence can't, because
                // exporters drop (Blender) or add (LEX) constant tracks; see ConvertGltfAnimation.
                var seq = ConvertGltfAnimation(anim, gltf, new HashSet<string>(joints, StringComparer.OrdinalIgnoreCase));
                if (seq is null)
                {
                    continue;
                }
                // The skin's joints are the definitive bone list: every joint gets a track. Joints the
                // animation doesn't move keep EMPTY components on purpose — callers resolve the
                // translation-bone whitelist from these raw tracks first, then call Fill to add the
                // rest-pose keys (filling here would erase which bones actually animate translation).
                var trackByBone = new Dictionary<string, AnimTrack>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < seq.Bones.Count && i < seq.RawAnimationData.Count; i++)
                {
                    trackByBone[seq.Bones[i]] = seq.RawAnimationData[i];
                }
                var jointAligned = new AnimSequence
                {
                    Name = seq.Name,
                    NumFrames = seq.NumFrames,
                    SequenceLength = seq.SequenceLength,
                    RateScale = seq.RateScale,
                    Bones = joints,
                    RawAnimationData = [.. joints.Select(j => trackByBone.GetValueOrDefault(j) ?? new AnimTrack { Positions = [], Rotations = [] })]
                };
                results.Add(new GltfImportedAnimation(jointAligned, meshName, new GltfRestPoseFill(gltf, joints)));
            }
            return results;
        }

        /// <summary>
        /// gltf often drops static tracks where a bone never leaves the rest position.
        /// This is not acceptable in ME AnimSequences, so we save the rest pose data 
        /// and write out rest pose keyframes for every empty track
        /// Call <see cref="Complete"/> only AFTER resolving translation-track info from the raw tracks:
        /// the fill gives every joint a position key, which would otherwise read as "every bone uses
        /// translation" and distort animations retargeted between differently-proportioned armatures.
        /// </summary>
        public sealed class GltfRestPoseFill
        {
            /// <summary>Joint name (raw and display-cleaned spellings) -> the rest-pose track values.</summary>
            private readonly Dictionary<string, (Vector3 Position, Quaternion Rotation)> restByBone;

            internal GltfRestPoseFill(ModelRoot gltf, IReadOnlyCollection<string> joints)
            {
                var nodeByName = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
                foreach (var n in gltf.LogicalNodes)
                {
                    nodeByName[n.Name] = n;
                }
                var jointSet = new HashSet<string>(joints, StringComparer.OrdinalIgnoreCase);
                restByBone = new Dictionary<string, (Vector3 Position, Quaternion Rotation)>(StringComparer.OrdinalIgnoreCase);
                foreach (var joint in joints)
                {
                    if (!nodeByName.TryGetValue(joint, out var node))
                    {
                        continue; // joint node missing from the file: nothing to derive a rest pose from
                    }
                    bool isRoot = true;
                    for (Node? ancestor = node.VisualParent; ancestor != null; ancestor = ancestor.VisualParent)
                    {
                        if (jointSet.Contains(ancestor.Name))
                        {
                            isRoot = false;
                            break;
                        }
                    }
                    var restPos = node.LocalTransform.Translation;
                    var restRot = node.LocalTransform.Rotation;
                    var position = isRoot ? TransformRootBonePositionFromGltf(restPos) : TransformBonePositionFromGltf(restPos);
                    // same un-conjugation as animated tracks (see ConvertGltfAnimation)
                    var rotation = -Quaternion.Conjugate(isRoot ? TransformRootBoneRotationFromGltf(restRot) : TransformBoneRotationFromGltf(restRot));
                    restByBone[joint] = (position, rotation);
                    // Bone names are display-cleaned downstream (trimmed, spaces become dashes — see the
                    // import helper's CleanupBones); index the cleaned spelling too so the fill still finds
                    // the joint after that rename.
                    string cleaned = joint.Trim().Replace(' ', '-');
                    if (!string.Equals(cleaned, joint, StringComparison.Ordinal))
                    {
                        restByBone[cleaned] = (position, rotation);
                    }
                }
            }

            /// <summary>
            /// Adds a single rest-pose keyframe to every track component that is still empty. Components
            /// that came from the file are never touched; calling this twice is a no-op.
            /// </summary>
            public void Complete(AnimSequence seq)
            {
                ArgumentNullException.ThrowIfNull(seq);
                for (int i = 0; i < seq.Bones.Count && i < seq.RawAnimationData.Count; i++)
                {
                    if (!restByBone.TryGetValue(seq.Bones[i], out var rest))
                    {
                        continue;
                    }
                    var track = seq.RawAnimationData[i];
                    if (track.Positions is not { Count: > 0 })
                    {
                        track.Positions = [rest.Position];
                    }
                    if (track.Rotations is not { Count: > 0 })
                    {
                        track.Rotations = [rest.Rotation];
                    }
                }
            }
        }

        /// <summary>
        /// Converts every animation in the given glTF into an AnimSequence. Animations without any usable
        /// bone tracks are skipped; the list is empty when the file has none.
        /// </summary>
        public static List<AnimSequence> ImportAnimSequencesFromGltf(ModelRoot gltf)
        {
            ArgumentNullException.ThrowIfNull(gltf);
            var sequences = new List<AnimSequence>();
            foreach (var anim in gltf.LogicalAnimations)
            {
                var seq = ConvertGltfAnimation(anim, gltf);
                if (seq != null)
                {
                    sequences.Add(seq);
                }
            }
            return sequences;
        }

        // glTF animations are sampled at this rate when converting back to UE sequences
        private const float ImportFrameRate = 30f;

        /// <summary>Converts one animation into an AnimSequence. When <paramref name="skinJoints"/> is given
        /// (the bound skin's joint names), the root bone is identified from the joint hierarchy instead of
        /// from which nodes happen to carry channels: exporters may drop constant tracks (Blender omits
        /// channels for nodes that don't move) or add them (LEX writes the root joint's rest orientation on
        /// every animation), and keying the root off channel presence would then hand the wrong-axis root
        /// transforms to the real root bone. Without skin info, falls back to the channel-carrying set.</summary>
        private static AnimSequence ConvertGltfAnimation(SharpGLTF.Schema2.Animation anim, ModelRoot gltf, IReadOnlyCollection<string> skinJoints = null)
        {
            // Per-node-name evaluators; scale, morph-weight and pointer channels have no UE3 track equivalent.
            var positionEvaluators = new Dictionary<string, Func<float, Vector3>>();
            var rotationEvaluators = new Dictionary<string, Func<float, Quaternion>>();
            float duration = 0f;
            foreach (var channel in anim.Channels)
            {
                var node = channel.TargetNode;
                if (node == null)
                {
                    continue;
                }
                var posSampler = channel.GetTranslationSampler();
                var rotSampler = channel.GetRotationSampler();
                if (posSampler != null)
                {
                    var eval = BuildPositionEvaluator(posSampler);
                    if (eval != null)
                    {
                        positionEvaluators[node.Name] = eval;
                    }
                }
                if (rotSampler != null)
                {
                    var eval = BuildRotationEvaluator(rotSampler);
                    if (eval != null)
                    {
                        rotationEvaluators[node.Name] = eval;
                    }
                }
                // Prefer the file's own duration, but guard against files that omit it by scanning keys.
                if (duration <= 0f)
                {
                    if (posSampler != null && posSampler.InterpolationMode != AnimationInterpolationMode.CUBICSPLINE)
                    {
                        foreach (var key in posSampler.GetLinearKeys())
                        {
                            duration = Math.Max(duration, key.Item1);
                        }
                    }
                    if (rotSampler != null && rotSampler.InterpolationMode != AnimationInterpolationMode.CUBICSPLINE)
                    {
                        foreach (var key in rotSampler.GetLinearKeys())
                        {
                            duration = Math.Max(duration, key.Item1);
                        }
                    }
                }
            }

            if (positionEvaluators.Count == 0 && rotationEvaluators.Count == 0)
            {
                return null;
            }

            int numFrames = Math.Max(1, (int)Math.Round(duration * ImportFrameRate));
            float sequenceLength = duration > 0f ? duration : 1f / ImportFrameRate;
            var seq = new AnimSequence
            {
                Name = NameReference.FromInstancedString(anim.Name),
                NumFrames = numFrames,
                SequenceLength = sequenceLength,
                RateScale = 1,
                Bones = [.. positionEvaluators.Keys.Concat(rotationEvaluators.Keys).Distinct()],
                RawAnimationData = []
            };
            foreach (string boneName in seq.Bones)
            {
                var node = gltf.LogicalNodes.First(n => n.Name == boneName);
                // A bone is a root only when no other bone of the skeleton is its ancestor — exported files
                // nest the root bone under the mesh's container node, so VisualParent alone is never null
                // there and every bone would wrongly take the non-root transform. Same ancestor-walk
                // semantics as the mesh import path. With skin info the membership test uses the skin's full
                // joint list rather than just the channel-carrying nodes, so constant tracks appearing or
                // disappearing between exports cannot change which bone is treated as the root.
                IReadOnlyCollection<string> ancestorBones = skinJoints ?? seq.Bones;
                bool isRoot = true;
                for (Node? ancestor = node.VisualParent; ancestor != null; ancestor = ancestor.VisualParent)
                {
                    if (ancestorBones.Contains(ancestor.Name))
                    {
                        isRoot = false;
                        break;
                    }
                }
                var track = new AnimTrack();
                if (positionEvaluators.TryGetValue(boneName, out var posEval))
                {
                    track.Positions = [];
                    for (int f = 0; f < numFrames; f++)
                    {
                        var position = posEval(NumFramesToTime(f, numFrames, duration));
                        track.Positions.Add(isRoot ? TransformRootBonePositionFromGltf(position) : TransformBonePositionFromGltf(position));
                    }
                }
                else
                {
                    track.Positions = [];
                }
                if (rotationEvaluators.TryGetValue(boneName, out var rotEval))
                {
                    track.Rotations = [];
                    for (int f = 0; f < numFrames; f++)
                    {
                        var rotation = rotEval(NumFramesToTime(f, numFrames, duration));
                        var q = isRoot ? TransformRootBoneRotationFromGltf(rotation) : TransformBoneRotationFromGltf(rotation);
                        // undo the export's conjugation (see ApplyAnimationToSkeleton): UE stores track
                        // rotations conjugated relative to the ref pose, so re-apply it to match what the
                        // game and AnimSequencePlayer expect
                        track.Rotations.Add(-Quaternion.Conjugate(q));
                    }
                }
                else
                {
                    track.Rotations = [];
                }
                seq.RawAnimationData.Add(track);
            }
            return seq;
        }

        private static float NumFramesToTime(int frame, int numFrames, float duration)
        {
            return numFrames > 1 ? frame * duration / (numFrames - 1) : 0f;
        }

        // Linear/step channels become key lists sampled between keys with hold-at-endpoints (step channels
        // hold the earlier key's value); cubic-spline channels evaluate the glTF curve directly. Returns
        // null when a channel carries no usable data.
        private static Func<float, Vector3> BuildPositionEvaluator(IAnimationSampler<Vector3> sampler)
        {
            if (sampler.InterpolationMode == AnimationInterpolationMode.CUBICSPLINE)
            {
                var curve = sampler.CreateCurveSampler(false);
                return t => curve.GetPoint(t);
            }
            var keys = sampler.GetLinearKeys().OrderBy(key => key.Item1).ToList();
            if (keys.Count == 0)
            {
                return null;
            }
            if (keys.Count == 1)
            {
                var only = keys[0].Item2;
                return _ => only;
            }
            bool isStep = sampler.InterpolationMode == AnimationInterpolationMode.STEP;
            return t =>
            {
                if (t <= keys[0].Item1)
                {
                    return keys[0].Item2;
                }
                for (int i = 1; i < keys.Count; i++)
                {
                    if (t <= keys[i].Item1)
                    {
                        return isStep ? keys[i - 1].Item2 : Vector3.Lerp(keys[i - 1].Item2, keys[i].Item2, (t - keys[i - 1].Item1) / (keys[i].Item1 - keys[i - 1].Item1));
                    }
                }
                return keys[^1].Item2;
            };
        }

        private static Func<float, Quaternion> BuildRotationEvaluator(IAnimationSampler<Quaternion> sampler)
        {
            if (sampler.InterpolationMode == AnimationInterpolationMode.CUBICSPLINE)
            {
                var curve = sampler.CreateCurveSampler(false);
                return t => curve.GetPoint(t);
            }
            var keys = sampler.GetLinearKeys().OrderBy(key => key.Item1).ToList();
            if (keys.Count == 0)
            {
                return null;
            }
            if (keys.Count == 1)
            {
                var only = keys[0].Item2;
                return _ => only;
            }
            bool isStep = sampler.InterpolationMode == AnimationInterpolationMode.STEP;
            return t =>
            {
                if (t <= keys[0].Item1)
                {
                    return keys[0].Item2;
                }
                for (int i = 1; i < keys.Count; i++)
                {
                    if (t <= keys[i].Item1)
                    {
                        return isStep ? keys[i - 1].Item2 : Quaternion.Slerp(keys[i - 1].Item2, keys[i].Item2, (t - keys[i - 1].Item1) / (keys[i].Item1 - keys[i - 1].Item1));
                    }
                }
                return keys[^1].Item2;
            };
        }

        static Quaternion FromYawPitchRoll(float yaw, float pitch, float roll)
        {
            var rot = Quaternion.Identity;

            // Apply Yaw (Z-axis)
            rot = rot * new Quaternion(0f, 0f, (float)Math.Sin(yaw / 2), (float)Math.Cos(yaw / 2));
            // Apply Pitch (Y-axis)
            rot = rot * new Quaternion(0f, (float)Math.Sin(pitch / 2), 0f, (float)Math.Cos(pitch / 2));
            // Apply Roll (X-axis)
            rot = rot * new Quaternion((float)Math.Sin(roll / 2), 0f, 0f, (float)Math.Cos(roll / 2));

            return Quaternion.Normalize(rot);
        }

        #endregion

        #region import

        /// <summary>
        /// Find out what meshes are inside a glTF, if any.
        /// </summary>
        /// <param name="gltf">the gltf to query</param>
        /// <param name="skeletalMeshes">the names of any contained skeletal meshes</param>
        /// <param name="staticMeshes">the names of any contained static meshes</param>
        public static void QueryMeshes(ModelRoot gltf, out IEnumerable<string> skeletalMeshes, out IEnumerable<string> staticMeshes)
        {
            CollectMeshes(gltf, out var skelMeshTemp, out var staticMeshTemp);
            skeletalMeshes = skelMeshTemp.Select(x => x.Item1);
            staticMeshes = staticMeshTemp.Select(x => x.Item1);
        }

        /// <summary>
        /// Takes a gltf object and imports one or more mesh from it into the given file.
        /// </summary>
        /// <param name="gltf">the glTF object to get the mesh data from</param>
        /// <param name="pcc">the package the meshes should be added to.</param>
        /// <param name="existingMesh">The existing mesh export to be replaced (optional)</param>
        /// <param name="specificMesh">the name of the mesh to use as the replacement in the case that there are more than one. (optional)</param>
        /// <exception cref="ArgumentException">If you try to replace a mesh when there are more than one mesh to replace it with without specifying which one to use, or if you specify an invalid one</exception>
        /// <returns>The mesh exports created in the package, in import order (skeletal first, then static).</returns>
        public static List<ExportEntry> ConvertGltfToMesh(ModelRoot gltf, IMEPackage pcc, ExportEntry existingMesh = null, string specificMesh = null, IEntry parentEntry = null)
        {
            CollectMeshes(gltf, out var skeletalMeshes, out var staticMeshes);
            if (skeletalMeshes.Count == 0 && staticMeshes.Count == 0)
            {
                // TODO show a warning or something?
                return [];
            }
            // if there is an existing mesh to replace, make sure we know which one to replace it with
            if (existingMesh != null)
            {
                if (existingMesh.ClassName == "SkeletalMesh")
                {
                    if (skeletalMeshes.Count == 0)
                    {
                        // this is fine, continue with any static meshes and ignore the selected mesh to replace
                        existingMesh = null;
                    }
                    else if (skeletalMeshes.Count == 1)
                    {
                        // great, use this one, ignore any static meshes
                        staticMeshes = [];
                    }
                    else if (skeletalMeshes.Count > 1)
                    {
                        // there is more than one and they didn't specify which one to use
                        if (specificMesh == null)
                        {
                            throw new ArgumentException("you are trying to replace a skeletal mesh, but there is more than one skeletal mesh in this glTF and you have not specified which one to use as the replacement.");
                        }
                        var specificSkelMesh = skeletalMeshes.FirstOrDefault(x => x.Item1 == specificMesh);
                        if (specificSkelMesh == default)
                        {
                            // they specified one, but it wasn't found
                            throw new ArgumentException("you are trying to replace a skeletal mesh, but there is more than one skeletal mesh in this glTF and you have specified an invalid one to use as the replacement.");
                        }
                        // they specified one and it was found; use that, ignore any static meshes
                        skeletalMeshes = [specificSkelMesh];
                        staticMeshes = [];
                    }
                }
                else if (existingMesh.ClassName == "StaticMesh")
                {
                    if (staticMeshes.Count == 0)
                    {
                        // this is fine, continue with any skeletal meshes and ignore the selected mesh to replace
                        existingMesh = null;
                    }
                    else if (staticMeshes.Count == 1)
                    {
                        // great, use this one, ignore any skeletal meshes
                        skeletalMeshes = [];
                    }
                    else if (staticMeshes.Count > 1)
                    {
                        // there is more than one and they didn't specify which one to use
                        if (specificMesh == null)
                        {
                            throw new ArgumentException("you are trying to replace a static mesh, but there is more than one static mesh in this glTF and you have not specified which one to use as the replacement.");
                        }
                        var specificStatMesh = staticMeshes.FirstOrDefault(x => x.Item1 == specificMesh);
                        if (specificStatMesh == default)
                        {
                            // they specified one, but it wasn't found
                            throw new ArgumentException("you are trying to replace a skeletal mesh, but there is more than one skeletal mesh in this glTF and you have specified an invalid one to use as the replacement.");
                        }
                        // they specified one and it was found; use that, ignore any skeletal meshes
                        staticMeshes = [specificStatMesh];
                        skeletalMeshes = [];
                    }
                }
            }
            var createdMeshes = new List<ExportEntry>();
            foreach (var skelMesh in skeletalMeshes)
            {
                var intermediateMesh = ToIntermediateMesh(skelMesh.Item1, skelMesh.Item2);
                CleanUpIntermediateMesh(intermediateMesh);
                var exportEntry = ToSkeletalMesh(intermediateMesh, pcc, existingMesh, parentEntry);
                CalculateClothData(intermediateMesh, exportEntry);
                createdMeshes.Add(exportEntry);
            }
            foreach (var statMesh in staticMeshes)
            {
                var intermediateMesh = ToIntermediateMesh(statMesh.Item1, statMesh.Item2);
                CleanUpIntermediateMesh(intermediateMesh);
                createdMeshes.Add(ToStaticMesh(intermediateMesh, pcc, existingMesh, parentEntry));
            }
            return createdMeshes;
        }

        private static void CalculateClothData(IntermediateMesh intermediateMesh, ExportEntry skelMeshExport)
        {
            // any vertex with any weight on any bone that begins with "cloth" is a free cloth vertex
            // any triangle that contains a free cloth vertex or is part of a material starting with
            var lod0 = intermediateMesh.LODs[0];

            // direct outputs to the mesh properties
            List<int> clothToGraphicsVertMap = [];
            List<float> clothMovementScale = [];
            List<int> clothWeldingMap = [];
            int clothWeldingDomain = 0;
            List<int> clothWeldedIndices = [];
            int numFreeClothVerts = 0;
            List<int> clothIndexBuffer = [];
            List<NameReference> clothBones = [];

            // temp things
            List<Vector3> uniquePositions = [];
            List<int> clothBoneIndices = [];

            // go through the bones to see which ones start with "cloth" (case insensitive)
            foreach (var bone in intermediateMesh.Skeleton)
            {
                if (bone.Name.StartsWith("cloth", StringComparison.InvariantCultureIgnoreCase))
                {
                    clothBones.Add(bone.Name);
                    clothBoneIndices.Add(bone.Index);
                }
            }

            void ClearClothSimData()
            {
                // clear all this stuff if importing over a mesh that used to have cloth sim but now doesn't; if you have garbage data here, you will likely crash your game
                skelMeshExport.RemoveProperty("ClothToGraphicsVertMap");
                skelMeshExport.RemoveProperty("ClothMovementScale");
                skelMeshExport.RemoveProperty("ClothIndexBuffer");
                skelMeshExport.RemoveProperty("ClothWeldingMap");
                skelMeshExport.RemoveProperty("ClothWeldedIndices");
                skelMeshExport.RemoveProperty("ClothWeldingDomain");
                skelMeshExport.RemoveProperty("NumFreeClothVerts");
                skelMeshExport.RemoveProperty("bForceCPUSkinning");
                skelMeshExport.RemoveProperty("ClothBones");
                skelMeshExport.RemoveProperty("bEnableClothSelfCollision");
            }

            if (clothBones.Count == 0)
            {
                // there are no cloth bones, so there is no cloth sim
                ClearClothSimData();
                return;
            }

            for(int i = 0; i <  lod0.Sections[0].Vertices.Count; i++)
            {
                var vertex = lod0.Sections[0].Vertices[i];
                // we need to find all vertices that have any weight in any cloth bone and add them as cloth sim vertices, with the weight determining how stringly they are in the cloth sim
                var clothStrength = 0f;
                foreach (var (influenceBone, weight) in vertex.Influences)
                {
                    if (clothBoneIndices.Contains(influenceBone))
                    {
                        clothStrength += weight;
                    }
                }
                if (clothStrength > 0f)
                {
                    clothToGraphicsVertMap.Add(i);
                    // add this index or the index (within this list) of of the first vertex this shares a position with
                    var weldIndex = uniquePositions.FindIndex(x => x == vertex.Position);
                    if (weldIndex == -1)
                    {
                        weldIndex = uniquePositions.Count;
                        uniquePositions.Add(vertex.Position);
                    }
                    clothWeldingDomain = Math.Max(clothWeldingDomain, weldIndex + 1);
                    clothWeldingMap.Add(weldIndex);

                    clothMovementScale.Add(clothStrength);
                    
                }
            }

            if (clothToGraphicsVertMap.Count == 0)
            {
                // there are no vertices weighted to any cloth bones, so no cloth sim
                ClearClothSimData();
                return;
            }

            // at this point, we have all of the vertices that will move as part of the simulation
            numFreeClothVerts = clothToGraphicsVertMap.Count;

            bool hasCollisionMaterial = false;

            foreach (var section in lod0.Sections)
            {
                var sectionIsCollision = intermediateMesh.Materials[section.MaterialIndex].Name.Contains("Invis");
                if (sectionIsCollision)
                {
                    hasCollisionMaterial = true;
                }
                foreach (var triangle in section.Triangles)
                {
                    bool isClothVert(int vertIndex, out int clothIndex)
                    {
                        clothIndex = clothToGraphicsVertMap.IndexOf(vertIndex);
                        return clothIndex != -1 && clothIndex < numFreeClothVerts;
                    }
                    void AddTriVert(int meshIndex, int clothIndex)
                    {
                        // if it is not already in the cloth mapping array
                        if (clothIndex == -1)
                        {
                            // add it
                            clothToGraphicsVertMap.Add(meshIndex);
                            clothMovementScale.Add(0);
                            // we don't need to do any welding for fixed vertices
                            clothWeldingMap.Add(clothWeldingDomain++);
                            clothIndex = clothToGraphicsVertMap.Count - 1;
                        }
                        // add it to the triangle vertex buffer
                        clothIndexBuffer.Add(clothIndex);
                    }
                    var v1IsCloth = isClothVert(triangle.VertIndex1, out var clothIndex1);
                    var v2IsCloth = isClothVert(triangle.VertIndex2, out var clothIndex2);
                    var v3IsCloth = isClothVert(triangle.VertIndex3, out var clothIndex3);

                    if (clothIndex2 == 2382)
                    {
                        Console.WriteLine("debug");
                    }

                    // we need to add any triangles that include at least one cloth sim vertex (so they get attached to the adjacent fixed vertices)
                    // or if they are part of a section intended to be part of the cloth collision
                    if (sectionIsCollision || v1IsCloth || v2IsCloth || v3IsCloth)
                    {
                        // change the winding order for PhysX
                        AddTriVert(triangle.VertIndex1, clothIndex1);
                        AddTriVert(triangle.VertIndex3, clothIndex3);
                        AddTriVert(triangle.VertIndex2, clothIndex2);
                    }
                }
            }

            foreach (var index in clothIndexBuffer)
            {
                clothWeldedIndices.Add(clothWeldingMap[index]);
            }

            // TODO cloth special bones?
            // TODO cloth sim params?
            skelMeshExport.WriteProperty(new ArrayProperty<IntProperty>(clothToGraphicsVertMap.Select(x => new IntProperty(x)), "ClothToGraphicsVertMap"));
            skelMeshExport.WriteProperty(new ArrayProperty<FloatProperty>(clothMovementScale.Select(x => new FloatProperty(x)), "ClothMovementScale"));
            skelMeshExport.WriteProperty(new ArrayProperty<IntProperty>(clothIndexBuffer.Select(x => new IntProperty(x)), "ClothIndexBuffer"));
            skelMeshExport.WriteProperty(new ArrayProperty<IntProperty>(clothWeldingMap.Select(x => new IntProperty(x)), "ClothWeldingMap"));
            skelMeshExport.WriteProperty(new ArrayProperty<IntProperty>(clothWeldedIndices.Select(x => new IntProperty(x)), "ClothWeldedIndices"));
            skelMeshExport.WriteProperty(new IntProperty(clothWeldingDomain, "ClothWeldingDomain"));
            skelMeshExport.WriteProperty(new IntProperty(numFreeClothVerts, "NumFreeClothVerts"));
            skelMeshExport.WriteProperty(new BoolProperty(true, "bForceCPUSkinning"));
            skelMeshExport.WriteProperty(new ArrayProperty<NameProperty>(clothBones.Select(x => new NameProperty(x)), "ClothBones"));
            if (hasCollisionMaterial)
            {
                skelMeshExport.WriteProperty(new BoolProperty(true, "bEnableClothSelfCollision"));
            }
        }


        private static IEntry GetMaterialEntry(IMEPackage package, string materialName)
        {
            // first, look for it by full memory path, which is how it exports as gltf
            var entry = package.FindEntryByMemeroryFullPath(materialName, "MaterialInterface");
            // fall back to looking for it by just the last segment for compatibility with stuff exported as psk
            entry ??= package.Exports.FirstOrDefault(x => x.ObjectName == materialName && x.IsA("MaterialInterface"));
            entry ??= package.Imports.FirstOrDefault(x => x.ObjectName == materialName && x.IsA("MaterialInterface"));

            return entry;
        }

        private static IntermediateMesh CleanUpIntermediateMesh(IntermediateMesh mesh)
        {
            // TODO make sure everything is normalized properly?
            foreach (var lod in mesh.LODs)
            {
                // ensure there are tangents present
                EnsureTangents(lod);
                // reorder the vertices to match the original order, if possible
                ReconstructVertexOrder(lod);
                // make the data much easier to process
                MergeVertexLists(lod);
            }
            return mesh;
        }

        private static void EnsureTangents(IntermediateLOD lod)
        {
            if (!lod.Sections[0].Vertices.Any(x => !x.Tangent.HasValue))
            {
                // it already has tangents
                return;
            }
            List<IntermediateVertex> dupes = [];
            List<(int dupeIndex, int sectionIndex, int faceIndex, int cornerIndex)> dupeIndices = [];
            CalculateTangents();
            if(dupes.Any())
            {
                // there are discontinuities in the tangents, and we need to add some new vertices.
                var dupeGroups = dupeIndices.GroupBy(x => x.dupeIndex);
                foreach (var dupeGroup in dupeGroups)
                {
                    var sectionGroups = dupeGroup.GroupBy(x => x.sectionIndex);
                    foreach (var sectionGroup in sectionGroups)
                    {
                        var newVertIndex = lod.Sections[sectionGroup.Key].Vertices.Count;
                        lod.Sections[sectionGroup.Key].Vertices.Add(dupes[dupeGroup.Key]);
                        foreach (var (_, _, triIndex, cornerIndex) in sectionGroup)
                        {
                            var tri = lod.Sections[sectionGroup.Key].Triangles[triIndex];
                            switch (cornerIndex)
                            {
                                case 0:
                                    tri.VertIndex1 = newVertIndex;
                                    break;
                                case 1:
                                    tri.VertIndex3 = newVertIndex;
                                    break;
                                case 2:
                                    tri.VertIndex2 = newVertIndex;
                                    break;
                                default:
                                    throw new IndexOutOfRangeException();
                            }
                            lod.Sections[sectionGroup.Key].Triangles[triIndex] = tri;
                        }
                    }
                }
            }
            void CalculateTangents(int UVMap = 0)
            {
                // generate tangents using the MikkTSpace algorithm which is used by most tools these days
                //var vertices = lod.Sections[0].Vertices;
                //var triangles = lod.Sections.Select(x )
                // callback to get vertex positions
                IntermediateVertex GetVert(int face, int corner, out int sectionIndex, out int triIndex, out int vertIndex)
                {
                    IntermediateTriangle? tri = null;
                    sectionIndex = -1;
                    triIndex = -1;
                    for (int i = 0; i < lod.Sections.Count; i++)
                    {
                        var section = lod.Sections[i];
                        if (section.Triangles.Count > face)
                        {
                            tri = section.Triangles[face];
                            sectionIndex = i;
                            triIndex = face;
                            break;
                        }
                        face -= section.Triangles.Count;
                    }
                    if (tri == null)
                    {
                        throw new IndexOutOfRangeException();
                    }
                    // intentionally swapped; this package expects different winding order than ME
                    vertIndex = corner switch
                    {
                        0 => tri.Value.VertIndex1,
                        1 => tri.Value.VertIndex3,
                        2 => tri.Value.VertIndex2,
                        _ => throw new IndexOutOfRangeException()
                    };
                    return lod.Sections[sectionIndex].Vertices[vertIndex];
                }
                void vertPositionHandler(int face, int vertex, out float x, out float y, out float z)
                {
                    var vert = GetVert(face, vertex, out _, out _, out _);

                    x = vert.Position.X; y = vert.Position.Y; z = vert.Position.Z;
                }
                // callback to get vertex normals
                void VertNormHandler(int face, int vertex, out float x, out float y, out float z)
                {
                    var vert = GetVert(face, vertex, out _, out _, out _);

                    x = vert.Normal.Value.X; y = vert.Normal.Value.Y; z = vert.Normal.Value.Z;
                }
                void VertUVHandler(int face, int vertex, out float u, out float v)
                {
                    var vert = GetVert(face, vertex, out _, out _, out _);

                    u = vert.UVs[UVMap].X; v = vert.UVs[UVMap].Y;
                }
                void BasicTangentHandler(int face, int corner, float x, float y, float z, float sign)
                {
                    var vert = GetVert(face, corner, out var sectionIndex, out var triIndex, out var  vertIndex);

                    var newTangent = new Vector3(x, y, z);
                    var needsDupe = false;

                    if (vert.Tangent.HasValue && (vert.Tangent.Value != newTangent || vert.BiTangentDirection != sign))
                    {
                        // this means there is a discontinuity in the tangents, and we have to split the vertice here or we will get shading artifacts.
                        needsDupe = true;
                    }

                    // this is needed to store the bitangent sign in the Vertex Normal W component. It is important
                    // it is basically whether the UV mapping at this part of the mesh is mirrored, and everything will look bad if it's not set correctly.
                    vert.BiTangentDirection = sign;

                    // this is the tangent vector for this vertex
                    vert.Tangent = newTangent;

                    if (needsDupe)
                    {
                        var dupeIndex = dupes.IndexOf(vert);
                        if (dupeIndex >= 0)
                        {
                            dupeIndices.Add(dupeIndex, sectionIndex, triIndex, corner);
                        }
                        else
                        {
                            dupeIndices.Add(dupes.Count, sectionIndex, triIndex, corner);
                            dupes.Add(vert);
                        }
                    }
                    else
                    {
                        // this is a struct, so we have to store it back in the array
                        lod.Sections[sectionIndex].Vertices[vertIndex] = vert;
                    }
                }
                Mikktspace.NET.MikkGenerator.GenerateTangentSpace(
                    // number of faces
                    lod.Sections.Sum(x => x.Triangles.Count),
                    // number of verts per face; the algorithm supports quads, but it will always be triangles in a glTF
                    _ => 3,
                    // callbacks to get the position, normal, and UV coordinates of a vertex
                    vertPositionHandler,
                    VertNormHandler,
                    VertUVHandler,
                    // callback to recieve the results: a tangent and BiNormal sign per vertex
                    BasicTangentHandler);
            }
        }

        private static void MergeVertexLists(IntermediateLOD lod)
        {
            // make sure we have a single vertex list for all sections and the triangle indices are remapped to account for this
            if (lod.Sections.Count == 1)
            {
                // nothing to do, there is only one vertex list
                return;
            }

            if (lod.Sections.Count > 1)
            {
                var firstSectionVerts = lod.Sections[0].Vertices;
                if (lod.Sections.Skip(1).All(x => x.Vertices == firstSectionVerts))
                {
                    // they already have shared vertices
                    return;
                }
            }

            List<IntermediateVertex> vertList = [];
            foreach (var section in lod.Sections)
            {
                if (vertList.Any())
                {
                    section.Triangles = [..section.Triangles.Select(x => new IntermediateTriangle()
                    {
                        VertIndex1 = x.VertIndex1 + vertList.Count,
                        VertIndex2 = x.VertIndex2 + vertList.Count,
                        VertIndex3 = x.VertIndex3 + vertList.Count
                    })];
                }
                vertList.AddRange(section.Vertices);
                section.Vertices = vertList;
            }
        }

        private static List<IntermediateVertex> GetAllVertices(IntermediateLOD lod)
        {
            var vertices = lod.Sections[0].Vertices;
            if (lod.Sections.Count > 1)
            {
                if (!lod.Sections.Skip(1).All(x => x.Vertices == vertices))
                {
                    // they do not have shared accessors, so we need to concatenate the verts from each section
                    vertices = [.. lod.Sections.SelectMany(x => x.Vertices)];
                }
            }
            return vertices;
        }

        private static bool ReconstructVertexOrder(IntermediateLOD lod)
        {
            var vertices = GetAllVertices(lod);

            // now that we know there is only one vert array, check to see if the indices got messed up during editing
            // group the vertices by original index
            var groupedVerts = vertices.GroupBy(x => x.OriginalIndex);
            // if there are any duplicates, we cannot reconstitute the the original order
            // this will happen primarily due to topology edits, especially merging vertices
            // this will also fail if they did not export the original indices from blender, as they will all be 0, which is fine
            List<IntermediateVertex> dedupedVerts;
            if (groupedVerts.Any(x => x.Count() != 1))
            {
                // trying to dedupe
                // this is all the ones that already weren't duplicated
                dedupedVerts = [.. groupedVerts.Where(x => x.Count() == 1).Select(x => x.Single())];

                var dupes = groupedVerts.Where(x => x.Count() != 1).Select(x => x.ToArray()).ToList();
                foreach (var dupe in dupes)
                {
                    if (DedupeVertices(dupe, out var newVert))
                    {
                        dedupedVerts.Add(newVert);
                    }
                    else
                    {
                        // we cannot dedupe them
                        return false;
                    }
                }
            }
            else
            {
                dedupedVerts = [.. vertices];
            }
            // put them in their original order
            var verticesOriginalOrder = dedupedVerts.OrderBy(x => x.OriginalIndex).ToList();
            // make sure we actually have 0-n, not skipping any
            for (int i = 0; i < verticesOriginalOrder.Count; i++)
            {
                if (verticesOriginalOrder[i].OriginalIndex != i)
                {
                    return false;
                }
            }

            // TODO do I have any way to check how many vertices it originally had? technically I could delete vertices from the end of the list and this would still pass
            // I can look into storing some metadata about the original vertex count

            // assume at this point it is fine. replace the verts on each section, replace the triangles with new ones that point to the original indices
            foreach (var section in lod.Sections)
            {
                var originalSectionVerts = section.Vertices;
                section.Vertices = verticesOriginalOrder;
                section.Triangles = [.. section.Triangles.Select(x => new IntermediateTriangle()
                {
                    VertIndex1 = originalSectionVerts[x.VertIndex1].OriginalIndex,
                    VertIndex2 = originalSectionVerts[x.VertIndex2].OriginalIndex,
                    VertIndex3 = originalSectionVerts[x.VertIndex3].OriginalIndex
                })];
            }

            // at this point, we have restored the vertex order to the original, and the triangle order should also be the same as it is in Blender, which will match exported if you haven't messed with things
            return true;
        }

        private static bool DedupeVertices(IEnumerable<IntermediateVertex> vertices, out IntermediateVertex dedupe)
        {
            var numVerts = vertices.Count();
            if (numVerts == 0)
            {
                dedupe = default;
                return false;
            }
            else if (numVerts == 1)
            {
                dedupe = vertices.Single();
                return true;
            }
            var first = vertices.First();
            dedupe = default;
            foreach (var vert in vertices.Skip(1))
            {
                if (!(ApproximatelyEquals(first.Position, vert.Position)
                    && ApproximatelyEquals(first.Normal, vert.Normal)
                    && ApproximatelyEquals(first.Tangent, vert.Tangent)
                    && (int)first.BiTangentDirection == (int)vert.BiTangentDirection
                    && ApproximatelyEquals(first.UVs, vert.UVs)
                    && ApproximatelyEquals(first.Influences, vert.Influences)))
                {
                    return false;
                }
            }
            // TODO average stuff? it shouldn't matter since they are all very very close by definition
            dedupe = first;
            return true;
        }

        private static bool ApproximatelyEquals(Vector3? first, Vector3? second)
        {
            // both are null
            if (!first.HasValue && !second.HasValue)
            {
                return true;
            }
            // only one is null
            if (!first.HasValue || !second.HasValue)
            {
                return false;
            }
            return Vector3.DistanceSquared(first.Value, second.Value) < 0.00001;
        }

        private static bool ApproximatelyEquals(List<Vector2> first, List<Vector2> second)
        {
            if (first.Count != second.Count)
            {
                return false;
            }
            for (int i = 0; i < first.Count; i++)
            {
                if (!ApproximatelyEquals(first[i], second[i]))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool ApproximatelyEquals(Vector2 first, Vector2 second)
        {
            return Vector2.DistanceSquared(first, second) < 0.00001;
        }

        private static bool ApproximatelyEquals(List<(int influenceBone, float weight)> first, List<(int influenceBone, float weight)> second)
        {
            if (first.Count != second.Count)
            {
                return false;
            }
            for (int i = 0; i < first.Count; i++)
            {
                if (first[i].influenceBone != second[i].influenceBone
                    || !ApproximatelyEquals(first[i].weight, second[i].weight))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool ApproximatelyEquals(float first, float second)
        {
            return first - second < 0.00001;
        }

        private static void CollectMeshes(ModelRoot modelRoot, out List<(string, Node[])> skeletalMeshes, out List<(string, Node[])> staticMeshes)
        {
            // sort all the nodes that have a mesh into groups by visual parent (or none; that's also a group)
            // there will be a parent for each armature exported from Blender, with all meshes under that armature sharing the parent and the same skin
            var meshes = modelRoot.LogicalNodes.Where(node => node.Mesh != null).GroupBy(node => node.VisualParent);
            skeletalMeshes = [];
            staticMeshes = [];
            foreach (var meshGroup in meshes)
            {
                foreach (var node in meshGroup)
                {
                    node.Name = CleanupName(node.Name);
                }
                // do I want descending?
                var sorted = meshGroup.OrderBy(x => x.Name);
                var currentLOD0 = sorted.First();
                List<Node> currentLODs = [];
                foreach (var node in sorted)
                {
                    // collect them in a list as long as they have the same name prefix and skin
                    if (node.Skin == currentLOD0.Skin && node.Name.StartsWith(currentLOD0.Name))
                    {
                        currentLODs.Add(node);
                    }
                    // when they don't add that list to the output list and start a new one
                    else
                    {
                        if (currentLOD0.Skin != null)
                        {
                            skeletalMeshes.Add(currentLOD0.Name, [.. currentLODs]);
                        }
                        else
                        {
                            staticMeshes.Add(currentLOD0.Name, [.. currentLODs]);
                        }
                        currentLOD0 = node;
                        currentLODs = [node];
                    }
                }
                // add the final list
                if (currentLOD0.Skin != null)
                {
                    skeletalMeshes.Add(currentLOD0.Name, [.. currentLODs]);
                }
                else
                {
                    staticMeshes.Add(currentLOD0.Name, [.. currentLODs]);
                }
            }
        }

        private static bool DoesMeshUseSharedVertexAccessors(Mesh mesh)
        {
            if (mesh.Primitives.Count == 1)
            {
                // no way to have separate accessors when there is only one primative
                return true;
            }
            bool IsAttributeShared(string attribute)
            {
                if (mesh.Primitives[0].VertexAccessors.ContainsKey(attribute))
                {
                    var accessor = mesh.Primitives[0].VertexAccessors[attribute];
                    return mesh.Primitives.All(x => x.VertexAccessors[attribute] == accessor);
                }
                else
                {
                    return mesh.Primitives.All(x => !x.VertexAccessors.ContainsKey(attribute));
                }
            }
            // make sure all these accessors are shared, meaning they are reading the same underlying data
            return IsAttributeShared("POSITION")
                 && IsAttributeShared("NORMAL")
                 && IsAttributeShared("TANGENT")
                 && IsAttributeShared("TEXCOORD_0")
                 && IsAttributeShared("TEXCOORD_0")
                 && IsAttributeShared("TEXCOORD_0")
                 && IsAttributeShared("TEXCOORD_0")
                 && IsAttributeShared("JOINTS_0")
                 && IsAttributeShared("JOINTS_0")
                 && IsAttributeShared("WEIGHTS_0")
                 && IsAttributeShared("WEIGHTS_0")
                 && IsAttributeShared(VertexTextureNOriginalIndex.OriginalIndexAttributeName);
        }

        private static void SortNodes(string meshName, Node[] nodes, out Node[] lodNodes, out Node[] collisionNodes)
        {
            if (nodes[0].Skin != null)
            {
                // all nodes with skins are LODs. Skeletal Meshes do not have separate collision components
                // TODO sort these somehow? I think right now it just trusts the order in the gltf, which will be alphabetical coming out of Blender, which will likely work
                // I could also look for _LODX suffix, but I don't want to be too strict about naming
                lodNodes = nodes;
                collisionNodes = [];
            }
            else
            {
                // static meshes are sorted on whether they contain "collision" in the name (case insensitive)
                collisionNodes = [.. nodes.Where(x => x.Name.Contains("collision", StringComparison.InvariantCultureIgnoreCase))];
                // TODO sort these at all?> same problem as above. 
                lodNodes = [.. nodes.Where(x => !x.Name.Contains("collision", StringComparison.InvariantCultureIgnoreCase))];
            }
        }

        private static IntermediateMesh ToIntermediateMesh(string meshName, Node[] nodes)
        {
            if (nodes.Length == 0)
            {
                throw new ArgumentException(nameof(nodes));
            }

            meshName = CleanupName(meshName);
            SortNodes(meshName, nodes, out var lodNodes, out var collisionNodes);

            var skeletalMesh = lodNodes[0].Skin != null;
            int lodIndex = 0;
            int boneIndex = 0;
            // maps from material index within the gltf file to materials within this mesh (in the array order)
            List<int> materialMap = [];

            // maps from bone order within the gltf file to bone order within this mesh
            List<int> boneMap = [];

            var intermediateMesh = new IntermediateMesh()
            {
                Name = meshName ?? "gltfMesh"
            };

            // skeleton
            if (skeletalMesh)
            {
                intermediateMesh.Skeleton = [];
                foreach (var joint in lodNodes[0].Skin.Joints)
                {
                    boneMap.Add(joint.LogicalIndex);
                    intermediateMesh.Skeleton.Add(new IntermediateBone()
                    {
                        Index = boneIndex++,
                        Name = joint.Name,
                    });
                }
                // reconstruct the hierarchy of bones from the node hierarchy. There can be other nodes in between joints, so we have to check all ancestors
                List<int> rootJoints = [];
                foreach (var joint in lodNodes[0].Skin.Joints)
                {
                    Node FindJointParent(Node node)
                    {
                        Node jointParent = null;
                        while (node.VisualParent != null)
                        {
                            node = node.VisualParent;

                            if (nodes[0].Skin.Joints.Contains(node))
                            {
                                return node;
                            }
                        }
                        return jointParent;
                    }
                    var parent = FindJointParent(joint);
                    var intermediateJointIndex = boneMap.IndexOf(joint.LogicalIndex);

                    if (parent == null)
                    {
                        rootJoints.Add(intermediateJointIndex);
                        intermediateMesh.Skeleton[intermediateJointIndex].ParentIndex = -1;
                        intermediateMesh.Skeleton[intermediateJointIndex].Position = TransformRootBonePositionFromGltf(joint.LocalTransform.Translation);
                        intermediateMesh.Skeleton[intermediateJointIndex].Rotation = TransformRootBoneRotationFromGltf(joint.LocalTransform.Rotation);
                    }
                    else
                    {
                        var intermediateParentIndex = boneMap.IndexOf(parent.LogicalIndex);
                        intermediateMesh.Skeleton[intermediateJointIndex].ParentIndex = intermediateParentIndex;
                        intermediateMesh.Skeleton[intermediateParentIndex].NumChildren++;
                        intermediateMesh.Skeleton[intermediateJointIndex].Position = TransformBonePositionFromGltf(joint.LocalTransform.Translation);
                        intermediateMesh.Skeleton[intermediateJointIndex].Rotation = TransformBoneRotationFromGltf(joint.LocalTransform.Rotation);
                    }
                }
                if (rootJoints.Count > 1)
                {
                    throw new NotImplementedException("This skeleton doesn't seem to have a single root bone, and I don't know how to handle that yet.");
                }

                // sockets
                Node[] FindSockets(Node joint)
                {
                    // look for direct children of a bone which are not themselves bones
                    return [.. joint.VisualChildren.Where(x => !x.IsSkinJoint)];
                }
                foreach (var joint in lodNodes[0].Skin.Joints)
                {
                    var sockets = FindSockets(joint);
                    foreach (var socket in sockets)
                    {
                        intermediateMesh.Sockets.Add(new IntermediateSocket()
                        {
                            Bone = joint.Name,
                            Name = CleanupName(socket.Name),
                            RelativeLocation = TransformSocketLocationFromGltf(socket.LocalTransform.Translation),
                            RelativeRotation = TransformSocketRotationFromGltf(socket.LocalTransform.Rotation),
                            RelativeScale = TransformScaleFromGltf(socket.LocalTransform.Scale)
                        });
                    }
                }
            }

            foreach (var node in lodNodes)
            {
                // this API allows us to generate normals if needed
                var decoder = node.Mesh.Decode();

                var LOD = new IntermediateLOD() { Index = lodIndex++ };

                var sharedAccessors = DoesMeshUseSharedVertexAccessors(node.Mesh);

                List<IntermediateVertex> sharedVerts = null;
                if (sharedAccessors)
                {
                    sharedVerts = GetPrimativeVertices(node.Mesh.Primitives[0], decoder.Primitives[0]);
                }

                List<IntermediateVertex> GetPrimativeVertices(MeshPrimitive prim, IMeshPrimitiveDecoder primitiveDecoder)
                {
                    List<IntermediateVertex> verts = [];

                    // this gets us all the attributes of each vertex in order, each in their own array, where all arrays are the same size
                    var vertColumns = prim.GetVertexColumns();

                    int[] originalIndices = null;
                    // this is custom metadata I attach on export. It will not be present on re-export from Blender with the default export settings, but can be enabled
                    if (prim.VertexAccessors.ContainsKey(VertexTextureNOriginalIndex.OriginalIndexAttributeName))
                    {
                        originalIndices = [.. prim.VertexAccessors[VertexTextureNOriginalIndex.OriginalIndexAttributeName].AsScalarArray().Select(x => (int)x)];
                    }
                    for (int i = 0; i < vertColumns.Positions.Count; i++)
                    {
                        var vert = new IntermediateVertex
                        {
                            Position = TransformVertexPositionFromGltf(vertColumns.Positions[i]),
                            // Normals
                            // get the value it was exported with or the generated one if that is not present
                            Normal = TranformDirectionFromGltf(vertColumns.Normals?[i] ?? primitiveDecoder.GetNormal(i))
                        };

                        // Tangents
                        // get the value it was imported with, or null; it will be calculated later
                        var rawTangent = vertColumns.Tangents?[i];
                        if (rawTangent.HasValue)
                        {
                            var tanX = new Vector3(rawTangent.Value.X, rawTangent.Value.Y, rawTangent.Value.Z);
                            vert.Tangent = TranformDirectionFromGltf(tanX);
                            vert.BiTangentDirection = rawTangent.Value.W;
                        }

                        // UVs
                        void AddUV(IList<Vector2>? column)
                        {
                            if (column != null)
                            {
                                vert.UVs.Add(column[i]);
                            }
                        }
                        // usually present
                        AddUV(vertColumns.TexCoords0);
                        // only present for some static meshes
                        AddUV(vertColumns.TexCoords1);
                        AddUV(vertColumns.TexCoords2);
                        AddUV(vertColumns.TexCoords3);

                        // weights
                        void AddWeights(IList<Vector4> jointsList, IList<Vector4> weightsList)
                        {
                            if (jointsList == null || weightsList == null)
                            {
                                return;
                            }
                            var bones = jointsList[i];
                            var weights = weightsList[i];
                            for (int j = 0; j < 4; j++)
                            {
                                vert.Influences.Add((int)bones[j], weights[j]);
                            }
                        }
                        // only present for skeletal meshes
                        AddWeights(vertColumns.Joints0, vertColumns.Weights0);
                        // unlikely to be present, we just need to add them to make sure we cull the right ones later
                        AddWeights(vertColumns.Joints1, vertColumns.Weights1);

                        if (originalIndices != null)
                        {
                            vert.OriginalIndex = originalIndices[i];
                        }

                        verts.Add(vert);
                    }
                    return verts;
                }
                // a primitive, for our uses, will roughly correspond to a material
                // technically it corresponds to a GPU rendering pass, which can be other things, but is most likely to be a material for us.
                for (var i = 0; i < node.Mesh.Primitives.Count; i++)
                {
                    var prim = node.Mesh.Primitives[i];
                    switch (prim.DrawPrimitiveType)
                    {
                        // we do not support points or lines outside the context of a triangle; ignore these if they come up, which is unlikely
                        case PrimitiveType.POINTS:
                        case PrimitiveType.LINES:
                        case PrimitiveType.LINE_STRIP:
                        case PrimitiveType.LINE_LOOP:
                            continue;
                    }
                    // material; the material indices in the glTF are global to the file, shared between meshes. We need to get to a list of materials for just this mesh
                    // each time we encounter a new material index, we will put it in an array
                    // we will count a null material as having an index of -1 and leave this material empty in LEX
                    var gltfMatIndex = prim.Material?.LogicalIndex ?? -1;
                    var meshMatIndex = materialMap.IndexOf(gltfMatIndex);
                    if (meshMatIndex == -1)
                    {
                        meshMatIndex = materialMap.Count;
                        materialMap.Add(gltfMatIndex);
                        intermediateMesh.Materials.Add(new IntermediateMaterial(CleanupName(prim.Material?.Name) ?? "null"));
                    }

                    var meshSection = new IntermediateMeshSection
                    {
                        MaterialIndex = meshMatIndex,
                        // use the shared vertices, if available
                        Vertices = sharedVerts ?? GetPrimativeVertices(prim, decoder.Primitives[i])
                    };

                    // this gets us a list of int triplets; the indices of each triangle
                    var triIndices = prim.GetTriangleIndices();

                    foreach (var (v1, v2, v3) in triIndices)
                    {
                        var tri = new IntermediateTriangle()
                        {
                            VertIndex1 = v1,
                            VertIndex2 = v2,
                            VertIndex3 = v3,
                        };
                        meshSection.Triangles.Add(tri);
                    }
                    LOD.Sections.Add(meshSection);
                }
                intermediateMesh.LODs.Add(LOD);
            }

            if (collisionNodes != null)
            {
                intermediateMesh.CollisionMeshElements = [];
            }
            foreach (var collisionNode in collisionNodes)
            {
                intermediateMesh.CollisionMeshElements.Add(ToIntermediateCollisionElement(collisionNode));
            }

            return intermediateMesh;
        }

        private static IntermediateCollisionElement ToIntermediateCollisionElement(Node node)
        {
            if (DoesMeshUseSharedVertexAccessors(node.Mesh))
            {
                var vertices = node.Mesh.Primitives[0].GetVertexAccessor("POSITION").AsVector3Array();
                var collisionElement = new IntermediateCollisionElement()
                {
                    Vertices = [.. vertices],
                    Triangles = []
                };

                foreach (var primitive in node.Mesh.Primitives)
                {
                    foreach (var (v1, v2, v3) in primitive.GetTriangleIndices())
                    {
                        collisionElement.Triangles.Add(new IntermediateTriangle()
                        {
                            VertIndex1 = v1,
                            VertIndex2 = v2,
                            VertIndex3 = v3
                        });
                    }
                }

                return collisionElement;
            }
            else
            {
                List<Vector3> vertices = [];
                List<IntermediateTriangle> triangles = [];

                foreach (var primitive in node.Mesh.Primitives)
                {
                    foreach (var (v1, v2, v3) in primitive.GetTriangleIndices())
                    {
                        triangles.Add(new IntermediateTriangle()
                        {
                            VertIndex1 = v1 + vertices.Count,
                            VertIndex2 = v2 + vertices.Count,
                            VertIndex3 = v3 + vertices.Count
                        });
                    }
                    vertices.AddRange(primitive.GetVertexAccessor("POSITION").AsVector3Array());
                }

                return new IntermediateCollisionElement()
                {
                    Vertices = vertices,
                    Triangles = triangles
                };
            }
        }

        private static Vector3 TransformSocketLocationFromGltf(Vector3 input)
        {
            return new Vector3(input.X, -input.Y, input.Z) * ScaleFactor;
        }
        private static Quaternion TransformSocketRotationFromGltf(Quaternion input)
        {
            var temp = new Quaternion(-Root2Over2, 0, 0, Root2Over2) * input;
            return new Quaternion(temp.X, temp.Z, -temp.Y, temp.W);
        }
        private static Vector3 TransformScaleFromGltf(Vector3 input)
        {
            return new Vector3(input.X, input.Z, input.Y);
        }
        private static Vector3 TranformDirectionFromGltf(Vector3 input)
        {
            return Vector3.Normalize(new Vector3(input.X, input.Z, input.Y));
        }
        private static Vector3 TransformBonePositionFromGltf(Vector3 input)
        {
            return new Vector3(input.X, -input.Y, input.Z) * ScaleFactor;
        }
        private static Vector3 TransformVertexPositionFromGltf(Vector3 input)
        {
            return new Vector3(input.X, input.Z, input.Y) * ScaleFactor;
        }
        private static Quaternion TransformRootBoneRotationFromGltf(Quaternion input)
        {
            // add a 90 degree rotation around the x axis
            var transform = new Quaternion(Root2Over2, 0, 0, Root2Over2);
            return Quaternion.Normalize(transform * input);
        }
        private static Vector3 TransformRootBonePositionFromGltf(Vector3 input)
        {
            return new Vector3(input.X, input.Z, input.Y) * ScaleFactor;
        }
        private static Quaternion TransformBoneRotationFromGltf(Quaternion input)
        {
            var temp = input * new Quaternion(Root2Over2, 0, 0, Root2Over2);
            temp = new Quaternion(Root2Over2, 0, 0, -Root2Over2) * temp;
            temp = new Quaternion(temp.X, temp.Z, temp.Y, -temp.W);

            return Quaternion.Normalize(temp);
        }

        private static string CleanupName(string name)
        {
            if (name == null)
            {
                return name;
            }
            var match = BlenderNameSuffixRegex.Match(name);
            if (match.Success)
            {
                return name[..match.Index];
            }

            return name;
        }

        private static ExportEntry ToStaticMesh(IntermediateMesh intermediateMesh, IMEPackage package, ExportEntry existingEntry, IEntry parentEntry = null)
        {
            if (package.Game == MEGame.UDK)
            {
                throw new NotImplementedException("Importing static meshes to UDK is not implemented.");
            }
            var staticMesh = new StaticMesh
            {
                Bounds = GetBounds(intermediateMesh),
                LODModels = [.. intermediateMesh.LODs.Select(GetLod)],
                LightingGuid = Guid.NewGuid()
            };
            if (package.Game == MEGame.ME1)
            {
                // vanilla ME1 static meshes carry unk2 = 1; the field's purpose is unknown, so match vanilla
                staticMesh.unk2 = 1;
            }

            var tris = new kDOPCollisionTriangle[staticMesh.LODModels[0].IndexBuffer.Length / 3];
            for (int i = 0, elIdx = 0, triCount = 0; i < staticMesh.LODModels[0].IndexBuffer.Length; i += 3, ++triCount)
            {
                if (triCount >= staticMesh.LODModels[0].Elements[elIdx].NumTriangles)
                {
                    triCount = 0;
                    ++elIdx;
                }
                tris[i / 3] = new kDOPCollisionTriangle(staticMesh.LODModels[0].IndexBuffer[i], staticMesh.LODModels[0].IndexBuffer[i + 1], staticMesh.LODModels[0].IndexBuffer[i + 2],
                                                        (ushort)intermediateMesh.LODs[0].Sections[elIdx].MaterialIndex);
            }

            if (package.Game < MEGame.ME3)
            {
                // ME1 and ME2 use the full-precision kDOPTree format instead of the compact ME3+ one.
                // UDK throws above.
                staticMesh.kDOPTreeME1ME2 = KDOPTreeBuilder.ToFullTree(tris, staticMesh.LODModels[0].PositionVertexBuffer.VertexData);
            }
            else
            {
                staticMesh.kDOPTreeME3UDKLE = KDOPTreeBuilder.ToCompact(tris, staticMesh.LODModels[0].PositionVertexBuffer.VertexData);
            }

            StaticMeshRenderData GetLod(IntermediateLOD intermediateLod)
            {
                var lod = new StaticMeshRenderData()
                {
                    Edges = [],
                    RawTriangles = [],
                    // ME1/ME2 store vertex color per-vertex in the vertex buffer itself; a color vertex buffer
                    // with no data in it would blow up the merge step in the serializer on save
                    ColorVertexBuffer = package.Game < MEGame.ME3 ? null : new ColorVertexBuffer(),
                    ShadowTriangleDoubleSided = [],
                    WireframeIndexBuffer = [],
                    NumVertices = (uint)intermediateLod.Sections[0].Vertices.Count,
                    ShadowExtrusionVertexBuffer = new ExtrusionVertexBuffer
                    {
                        Stride = 4,
                        VertexData = []
                    },
                    // required by ME1, ignored by newer games
                    xmlFile = []
                };

                var intermediateVerts = intermediateLod.Sections[0].Vertices;
                // vertex positions
                lod.PositionVertexBuffer = new PositionVertexBuffer()
                {
                    NumVertices = (uint)intermediateVerts.Count,
                    Stride = 12,
                    unk = 1,
                    VertexData = [.. intermediateVerts.Select(x => x.Position)]
                };
                // vertex tangents, normal, UVs
                var numTexCoords = intermediateVerts[0].UVs.Count;
                lod.VertexBuffer = new StaticMeshVertexBuffer()
                {
                    bUseFullPrecisionUVs = false,
                    NumTexCoords = (uint)numTexCoords,
                    NumVertices = (uint)intermediateVerts.Count,
                    Stride = 16, // TODO does this depends on the number of UVs and also maybe the precision used?
                    VertexData = [..intermediateVerts.Select(x =>
                    {
                        var packedNorm = (PackedNormal)Vector3.Normalize(x.Normal.Value);
                        var normalW = x.BiTangentDirection > 0 ? (byte)255 : (byte)0;
                        return new StaticMeshVertexBuffer.StaticMeshFullVertex()
                        {
                            TangentX = (PackedNormal)x.Tangent.Value,
                            TangentZ = new PackedNormal(packedNorm.X, packedNorm.Y, packedNorm.Z, normalW),
                            // required for ME1/ME2, where the color is serialized per-vertex; ignored by newer games
                            Color = new SharpDX.Color(0, 0, 0, 0),
                            HalfPrecisionUVs = [..x.UVs.Select(uv => (Vector2DHalf)uv)]
                        };
                    })]
                };

                lod.IndexBuffer = [.. intermediateLod.Sections.SelectMany(x => x.Triangles).SelectMany<IntermediateTriangle, ushort>(x => [(ushort)x.VertIndex1, (ushort)x.VertIndex2, (ushort)x.VertIndex3])];
                List<StaticMeshElement> elements = [];
                int triOffset = 0;
                foreach (var section in intermediateLod.Sections)
                {
                    var triIndices = section.Triangles.SelectMany<IntermediateTriangle, ushort>(x => [(ushort)x.VertIndex1, (ushort)x.VertIndex2, (ushort)x.VertIndex3]);
                    var element = new StaticMeshElement()
                    {
                        bEnableShadowCasting = true,
                        EnableCollision = true,
                        OldEnableCollision = true,
                        Material = GetMaterialEntry(package, intermediateMesh.Materials[section.MaterialIndex].Name)?.UIndex ?? 0,
                        MaterialIndex = section.MaterialIndex,
                        FirstIndex = (uint)triOffset,
                        NumTriangles = (uint)section.Triangles.Count,
                        MaxVertexIndex = triIndices.Max(),
                        MinVertexIndex = triIndices.Min(),
                        Fragments = [new FragmentRange(triOffset, section.Triangles.Count)]
                    };
                    elements.Add(element);
                    triOffset += section.Triangles.Count * 3;
                }

                lod.Elements = [.. elements];

                return lod;
            }

            existingEntry ??= ExportCreator.CreateExport(package, intermediateMesh.Name, "StaticMesh", parentEntry, indexed: false);

            // Collision: create or replace the RB_BodySetup export from the glTF collision hulls
            var existingBodySetup = existingEntry.GetProperty<ObjectProperty>("BodySetup");
            ExportEntry bodySetup = null;
            if (existingBodySetup != null && package.IsUExport(existingBodySetup.Value) && package.GetUExport(existingBodySetup.Value).ClassName == "RB_BodySetup")
            {
                bodySetup = package.GetUExport(existingBodySetup.Value);
            }
            else if (intermediateMesh.CollisionMeshElements is { Count: > 0 })
            {
                // vanilla parents the BodySetup under the StaticMesh export
                bodySetup = ExportCreator.CreateExport(package, $"RB_BodySetup", "RB_BodySetup", existingEntry);
            }
            if (bodySetup != null)
            {
                // vanilla carries the hulls in properties and an (empty) PreCachedPhysData object binary
                bodySetup.WriteBinary(RB_BodySetup.Create());
                bodySetup.WriteProperty(new IntProperty(34013709, "PreCachedPhysDataVersion"));
                var convexElems = new List<StructProperty>();
                foreach (var collisionElement in intermediateMesh.CollisionMeshElements)
                {
                    var hullVerts = collisionElement.Vertices.Select(TransformVertexPositionFromGltf).ToArray();
                    convexElems.Add(KConvexElem.CreateFromHull(hullVerts).GetStructProperty());
                }
                var aggGeom = GlobalUnrealObjectInfo.getDefaultStructValue(package.Game, "KAggregateGeom", true, package);
                aggGeom.AddOrReplaceProp(new ArrayProperty<StructProperty>(convexElems, "ConvexElems"));
                bodySetup.WriteProperty(new StructProperty("KAggregateGeom", aggGeom, "AggGeom"));
                staticMesh.BodySetup = bodySetup.UIndex;
                existingEntry.WriteProperty(new ObjectProperty(bodySetup.UIndex, "BodySetup"));
                if (package.Game < MEGame.ME3 && existingEntry.GetProperty<BoolProperty>("UseSimpleBoxCollision") == null)
                {
                    // vanilla carries this alongside a BodySetup reference
                    existingEntry.WriteProperty(new BoolProperty(true, "UseSimpleBoxCollision"));
                }
            }
            else if (existingBodySetup != null)
            {
                staticMesh.BodySetup = existingBodySetup.Value;
            }
            else
            {
                existingEntry.WriteProperty(new BoolProperty(true, "UseSimpleBoxCollision"));
            }

            existingEntry.WriteBinary(staticMesh);


            return existingEntry;
        }

        private static BoxSphereBounds GetBounds(IntermediateMesh intermediateMesh)
        {
            // bounds are important at least for the camera display preview in LEX, and possibly important for when to cull meshes based on visibility in game
            // separate out the coordinates for each axis so we can operate on them
            var vertices = GetAllVertices(intermediateMesh.LODs[0]);
            var xCoords = vertices.Select(x => x.Position.X);
            var yCoords = vertices.Select(x => x.Position.Y);
            var zCoords = vertices.Select(x => x.Position.Z);

            // get the origin by averaging all vertex positions; it'll probably be close enough
            var origin = new Vector3(xCoords.Average(), yCoords.Average(), zCoords.Average());

            var xRange = xCoords.Select(coord => Math.Abs(coord - origin.X)).Max();
            var yRange = yCoords.Select(coord => Math.Abs(coord - origin.Y)).Max();
            var zRange = zCoords.Select(coord => Math.Abs(coord - origin.Z)).Max();
            var boxExtent = new Vector3(xRange, yRange, zRange);

            var sphereRad = boxExtent.Length();
            return new BoxSphereBounds
            {
                Origin = origin,
                // best guess at a reasonable margin
                BoxExtent = boxExtent * 2,
                SphereRadius = sphereRad * 2
            };
        }

        private static ExportEntry ToSkeletalMesh(IntermediateMesh intermediateMesh, IMEPackage package, ExportEntry existingEntry, IEntry parentEntry = null)
        {
            if (package.Game == MEGame.UDK)
            {
                throw new NotImplementedException("Importing skeletal meshes to UDK is not implemented.");
            }
            var meshBin = SkeletalMesh.Create();
            SetupSkeleton(intermediateMesh.Skeleton, meshBin);

            meshBin.Bounds = GetBounds(intermediateMesh);
            SetupMaterials(intermediateMesh.Materials, meshBin, package, existingEntry);
            meshBin.LODModels = [.. intermediateMesh.LODs.Select(lod => SetupLOD(intermediateMesh, lod, meshBin))];

            // we now have the complete binary; get or create the export and write out properties
            var export = existingEntry ?? ExportCreator.CreateExport(package, intermediateMesh.Name, "SkeletalMesh", parentEntry, indexed: false);

            export.WriteBinary(meshBin);

            var lodInfo = MeshHelper.GetLodInfoForSkeletalMesh(meshBin, package.Game);

            export.WriteProperty(lodInfo);
            WriteSockets(intermediateMesh, export);

            return export;

            static void SetupSkeleton(IList<IntermediateBone> skeleton, SkeletalMesh meshBin)
            {
                // initialize the array to the right size
                meshBin.RefSkeleton = new MeshBone[skeleton.Count];
                // keep track of the depth of each bone so we can get the overall skeletal depth
                var skeletalDepth = Enumerable.Repeat(-1, skeleton.Count).ToArray();

                int GetDepth(int i)
                {
                    // check if we have already calculated this one
                    if (skeletalDepth[i] != -1)
                    {
                        return skeletalDepth[i];
                    }
                    var parentIndex = skeleton[i].ParentIndex;
                    // check for the case that this is the root bone of the skeleton, where it points to itself (usually 0) as its own parent
                    if (parentIndex == -1 || parentIndex == i)
                    {
                        skeletalDepth[i] = 1;
                        return 1;
                    }
                    // next, get the depth of the parent + 1
                    skeletalDepth[i] = GetDepth(parentIndex) + 1;
                    return skeletalDepth[i];
                }

                for (var i = 0; i < skeleton.Count; i++)
                {
                    var currentBone = skeleton[i];
                    var boneName = NameReference.FromInstancedString(currentBone.Name);
                    meshBin.NameIndexMap.Add(boneName, i);
                    meshBin.RefSkeleton[i] = new MeshBone()
                    {
                        Name = boneName,
                        NumChildren = currentBone.NumChildren,
                        BoneColor = new LegendaryExplorerCore.SharpDX.Color(new Vector4(1, 1, 1, 1)),
                        Flags = 0,
                        ParentIndex = currentBone.ParentIndex,
                        Position = currentBone.Position,
                        Orientation = currentBone.Rotation
                    };

                    // make sure we calculate the depth
                    GetDepth(i);
                }

                // now find the maximum depth and set that as the skeletal depth
                meshBin.SkeletalDepth = skeletalDepth.Max();
            }

            static void SetupMaterials(IList<IntermediateMaterial> materials, SkeletalMesh meshBin, IMEPackage package, ExportEntry? existingExport)
            {
                SetNumMaterialSlots(meshBin, materials.Count);
                var anyMissingMaterials = false;
                for (int i = 0; i < materials.Count; i++)
                {
                    if (materials[i].Name == "null")
                    {
                        continue;
                    }
                    // first, look for it by full memory path, which is how it exports as gltf
                    var entry = GetMaterialEntry(package, materials[i].Name);
                    if (entry != null)
                    {
                        meshBin.Materials[i] = entry.UIndex;
                    }
                    else
                    {
                        anyMissingMaterials = true;
                    }
                }
                if (anyMissingMaterials && existingExport != null)
                {
                    // material not found by name; fall back to existing mesh materials if possible
                    var existingMeshBin = ObjectBinary.From<SkeletalMesh>(existingExport);
                    for (int i = 0; i < materials.Count && i < existingMeshBin.Materials.Length; i++)
                    {
                        if (meshBin.Materials[i] == 0)
                        {
                            meshBin.Materials[i] = existingMeshBin.Materials[i];
                        }
                    }
                }
            }

            static StaticLODModel SetupLOD(IntermediateMesh intermediateMesh, IntermediateLOD lod, SkeletalMesh meshBin)
            {
                var intermediateVerts = GetAllVertices(lod);

                var LOD = new StaticLODModel
                {
                    // TODO filter this down to bones that actually have any weighting?
                    RequiredBones = [.. Enumerable.Range(0, intermediateMesh.Skeleton.Count).Select(x => (byte)x)],
                    ActiveBoneIndices = [.. Enumerable.Range(0, intermediateMesh.Skeleton.Count).Select(x => (ushort)x)],
                    NumVertices = (uint)intermediateVerts.Count,
                    VertexBufferGPUSkin = new SkeletalMeshVertexBuffer
                    {
                        VertexData = new GPUSkinVertex[intermediateVerts.Count],
                        MeshExtension = new Vector3(1, 1, 1)
                    }
                };

                SetupSectionsAndChunks();

                SetupVerts();

                void SetupSectionsAndChunks()
                {
                    LOD.IndexBuffer = [.. lod.Sections.SelectMany(x => x.Triangles).SelectMany<IntermediateTriangle, ushort>(x => [(ushort)x.VertIndex1, (ushort)x.VertIndex2, (ushort)x.VertIndex3])];

                    // just make the sections 1:1 with the sections in the intermediate mesh
                    var cumulativeTriangleCount = 0;
                    List<TempSkelMeshSection> skelMeshSections = [];
                    foreach (var intermediateSection in lod.Sections)
                    {
                        var vertIndices = intermediateSection.Triangles.SelectMany<IntermediateTriangle, int>(x => [x.VertIndex1, x.VertIndex2, x.VertIndex3]);
                        var section = new TempSkelMeshSection()
                        {
                            TriCount = intermediateSection.Triangles.Count,
                            BaseTriIndex = cumulativeTriangleCount,
                            MatIndex = intermediateSection.MaterialIndex,
                            MaxVertIndex = vertIndices.Max(),
                            MinVertIndex = vertIndices.Min(),
                            ChunkIndex = -1
                        };
                        cumulativeTriangleCount += intermediateSection.Triangles.Count;
                        skelMeshSections.Add(section);
                    }

                    // TODO if there are consecutive sections with the same material, combine them?

                    var orderedSection = skelMeshSections.OrderBy(x => x.MinVertIndex).ThenBy(x => x.MaxVertIndex);
                    List<TempSkelMeshChunk> chunks = [];
                    chunks.Add(new TempSkelMeshChunk
                    {
                        VertIndexStart = 0,
                        VertIndexEnd = orderedSection.First().MaxVertIndex,
                        InfluenceBones = []
                    });
                    foreach (var section in orderedSection)
                    {
                        if (section.MinVertIndex > chunks[^1].VertIndexEnd)
                        {
                            // sections have non overlapping vertices; make a new chunk
                            chunks.Add(new TempSkelMeshChunk
                            {
                                VertIndexStart = section.MinVertIndex,
                                VertIndexEnd = section.MaxVertIndex,
                                InfluenceBones = []
                            });
                        }
                        else
                        {
                            // sections have overlapping vertices and we need to combine the chunks
                            chunks[^1].VertIndexEnd = Math.Max(section.MaxVertIndex, chunks[^1].VertIndexEnd);
                        }
                    }

                    // now, assign a chunk index to each section
                    for (var i = 0; i < skelMeshSections.Count; i++)
                    {
                        skelMeshSections[i].ChunkIndex = chunks.FindIndex(x => x.VertIndexStart <= skelMeshSections[i].MinVertIndex && x.VertIndexEnd >= skelMeshSections[i].MaxVertIndex);
                    }

                    var verts = GetAllVertices(lod);
                    // next, we need to see which bones influence each chunk
                    // as well as count the rigid and soft vertices (not positive if that matters in game or not, but I am trying to emulate vanilla as closely as possible)
                    foreach (var chunk in chunks)
                    {
                        for (var i = chunk.VertIndexStart; i <= chunk.VertIndexEnd; i++)
                        {
                            var weights = verts[i].Influences;
                            switch (weights.Count)
                            {
                                case <= 1:
                                    chunk.RigidVerts++;
                                    break;
                                default:
                                    chunk.SoftVerts++;
                                    break;
                            }
                            if (weights.Count > chunk.maxBoneInfluences)
                            {
                                chunk.maxBoneInfluences = weights.Count;
                            }
                            // TODO limit this to the 4 influences highest influences?
                            foreach (var weight in weights)
                            {
                                chunk.InfluenceBones.Add((ushort)weight.influenceBone);
                            }
                        }
                        // the indices into the bone mapping array are bytes, so we can't have too many here without splitting the chunk up, which I have not implemented because it is extraorinarily unlikely to come up in real world usage
                        if (chunk.InfluenceBones.Count > 255)
                        {
                            throw new Exception("there are too many influence bones in this chunk; Send the file to Squid and tell him to implement chunk splitting logic.");
                        }
                    }

                    LOD.Sections = [..skelMeshSections.Select(x => new SkelMeshSection
                    {
                        BaseIndex = (uint)(x.BaseTriIndex * 3),
                        ChunkIndex = (ushort)x.ChunkIndex,
                        MaterialIndex = (ushort)x.MatIndex,
                        NumTriangles = x.TriCount
                    })];

                    LOD.Chunks = [..chunks.Select(x => new SkelMeshChunk
                    {
                        BaseVertexIndex = (uint)x.VertIndexStart,
                        MaxBoneInfluences = Math.Min(x.maxBoneInfluences, 4),
                        NumRigidVertices = x.RigidVerts,
                        NumSoftVertices = x.SoftVerts,
                        BoneMap = [.. x.InfluenceBones.Order()]
                    })];
                }
                void SetupVerts()
                {
                    for (int chunkIndex = 0; chunkIndex < LOD.Chunks.Length; chunkIndex++)
                    {
                        var chunk = LOD.Chunks[chunkIndex];
                        var nextChunkStart = chunkIndex != LOD.Chunks.Length - 1 ? (int)LOD.Chunks[chunkIndex + 1].BaseVertexIndex : intermediateVerts.Count;
                        for (int i = (int)chunk.BaseVertexIndex; i < nextChunkStart; i++)
                        {
                            var tempVert = intermediateVerts[i];
                            var newVert = new GPUSkinVertex
                            {
                                UV = new Vector2DHalf(tempVert.UVs[0].X, tempVert.UVs[0].Y),
                                Position = tempVert.Position
                            };

                            var packedNorm = (PackedNormal)Vector3.Normalize(tempVert.Normal.Value);
                            // the w component of the normal stores the bitangent sign, indicating whether the UV mapping is mirorred here
                            var normalW = tempVert.BiTangentDirection > 0 ? (byte)255 : (byte)0;
                            newVert.TangentZ = new PackedNormal(packedNorm.X, packedNorm.Y, packedNorm.Z, normalW);

                            newVert.TangentX = (PackedNormal)Vector3.Normalize(tempVert.Tangent.Value);

                            // add in the bone influences
                            byte GetMappedBoneIndex(int index)
                            {
                                return (byte)chunk.BoneMap.IndexOf((ushort)index);
                            }

                            (newVert.InfluenceBones, newVert.InfluenceWeights) = DistributeWeights(tempVert.Influences.Select(x => (GetMappedBoneIndex(x.influenceBone), x.weight)));

                            LOD.VertexBufferGPUSkin.VertexData[i] = newVert;
                        }
                    }
                }
                return LOD;
            }

            static void WriteSockets(IntermediateMesh mesh, ExportEntry export)
            {
                // if there are no sockets to import, do nothing, including leaving the old sockets if they are there
                // this allows people to mix workflows better. 
                if (!mesh.Sockets.Any())
                {
                    return;
                }
                var oldSocketsProp = export.GetProperty<ArrayProperty<ObjectProperty>>("Sockets");
                if (oldSocketsProp != null)
                {
                    EntryPruner.TrashEntries(export.FileRef, oldSocketsProp.Select(x => x.ResolveToEntry(export.FileRef)).Where(x => x != null));
                    export.RemoveProperty("Sockets");
                }
                var meshSocketProp = new ArrayProperty<ObjectProperty>("Sockets");
                foreach (var socket in mesh.Sockets)
                {
                    var (yaw, pitch, roll) = ToYawPitchRoll(socket.RelativeRotation);
                    var socketObj = ExportCreator.CreateExport(export.FileRef, "SkeletalMeshSocket", "SkeletalMeshSocket", export);
                    var socketProperties = new PropertyCollection()
                    {
                        new StructProperty("Vector", true,
                            new FloatProperty(socket.RelativeLocation.X, "X"),
                            new FloatProperty(socket.RelativeLocation.Y, "Y"),
                            new FloatProperty(socket.RelativeLocation.Z, "Z")
                        ) { Name = "RelativeLocation" },
                        new StructProperty("Rotator", true,
                            new IntProperty(pitch.RadiansToUnrealRotationUnits(), "Pitch"),
                            new IntProperty(yaw.RadiansToUnrealRotationUnits(), "Yaw"),
                            new IntProperty(roll.RadiansToUnrealRotationUnits(), "Roll")
                        ) { Name = "RelativeRotation" },
                        new NameProperty(NameReference.FromInstancedString(socket.Name), "SocketName"),
                        new NameProperty(NameReference.FromInstancedString(socket.Bone), "BoneName")
                    };
                    if (Vector3.DistanceSquared(socket.RelativeScale, Vector3.One) > 0.0001)
                    {
                        socketProperties.Add(new StructProperty("Vector", true,
                            new FloatProperty(socket.RelativeScale.X, "X"),
                            new FloatProperty(socket.RelativeScale.Y, "Y"),
                            new FloatProperty(socket.RelativeScale.Z, "Z")
                        )
                        { Name = "RelativeScale" });
                    }
                    socketObj.WriteProperties(socketProperties);
                    meshSocketProp.Add(new ObjectProperty(socketObj));
                }
                export.WriteProperty(meshSocketProp);
            }
        }

        static (float yaw, float pitch, float roll) ToYawPitchRoll(Quaternion q)
        {
            float x = q.X;
            float y = q.Y;
            float z = q.Z;
            float w = q.W;

            // yaw
            float yaw = (float)Math.Atan2(2 * (w * z + x * y), 1 - 2 * (y * y + z * z));

            // pitch
            float pitch = (float)Math.Asin(Math.Clamp(2 * (w * y - z * x), -1f, 1f));

            // roll
            float roll = (float)Math.Atan2(2 * (w * x + y * z), 1 - 2 * (x * x + y * y));

            return (yaw, pitch, roll);
        }
        static (Influences bones, Influences influences) DistributeWeights(IEnumerable<(byte bone, float weight)> weights)
        {
            const byte totalInfluence = 255;
            // we have some number of bone weights as floats
            // we need to convert to 4 or fewer byte weights adding to exactly 255

            // sort by influence descending
            // drop any after the first 4
            var contributingWeights = weights.OrderByDescending(x => x.weight).Take(MaxBoneInfluences).ToArray();
            var sum = contributingWeights.Select(x => x.weight).Sum();
            // normalize remaining to sum to 255 (float)
            var floatWeights = contributingWeights.Select(x => (x.bone, floatWeight: x.weight * totalInfluence / sum)).ToArray();
            // start with an empty array of exactly 4 full of byte zeros
            var byteWeights = new byte[MaxBoneInfluences];
            var boneIndices = new byte[MaxBoneInfluences];
            // fill in the integer portions of each one
            byte remaining = totalInfluence;
            for (int i = 0; i < floatWeights.Length; i++)
            {
                // copy the bone index
                boneIndices[i] = floatWeights[i].bone;
                // copy the integer portion of the float weight
                byteWeights[i] = (byte)floatWeights[i].floatWeight;
                // save the remainder of each weight
                floatWeights[i].floatWeight -= byteWeights[i];
                // change this to the index within the array; we will need it later
                floatWeights[i].bone = (byte)i;
                // keep track of the remaining amount to be distributed
                remaining -= byteWeights[i];
            }

            // apportion any remaining by greatest remaining non integer portion
            if (remaining > 0)
            {
                foreach (var (bone, floatWeight) in floatWeights.OrderByDescending(x => x.floatWeight))
                {
                    if (remaining > 0)
                    {
                        byteWeights[bone] += 1;
                        remaining--;
                    }
                }
            }

            // if any of the influences fell to 0 in this process, clean up the bone index
            for (int i = 0; i < MaxBoneInfluences; i++)
            {
                if (byteWeights[i] == 0)
                {
                    boneIndices[i] = 0;
                }
            }

            return (
                new Influences(boneIndices[0], boneIndices[1], boneIndices[2], boneIndices[3]),
                new Influences(byteWeights[0], byteWeights[1], byteWeights[2], byteWeights[3]));
        }

        private class TempSkelMeshSection
        {
            public int TriCount;
            public int BaseTriIndex;
            public int ChunkIndex;
            public int MatIndex;
            public int MinVertIndex;
            public int MaxVertIndex;
        }

        private class TempSkelMeshChunk
        {
            public int VertIndexStart;
            public int VertIndexEnd;
            public HashSet<ushort> InfluenceBones;
            public int RigidVerts;
            public int SoftVerts;
            public int maxBoneInfluences;
        }

        private static void SetNumMaterialSlots(SkeletalMesh meshBinary, int numMaterials)
        {
            if (meshBinary.Materials.Length == numMaterials)
            {
                return;
            }

            var tempMaterials = meshBinary.Materials;

            meshBinary.Materials = new int[numMaterials];
            for (int i = 0; i < numMaterials && i < tempMaterials.Length; i++)
            {
                meshBinary.Materials[i] = tempMaterials[i];
            }
        }
        #endregion

        #region intermediate
        private class IntermediateMesh
        {
            public string Name;
            public List<IntermediateMaterial> Materials = [];
            // will be null for static meshes
            public List<IntermediateBone> Skeleton;
            public List<IntermediateLOD> LODs = [];
            public List<IntermediateSocket> Sockets = [];
            public List<IntermediateCollisionElement> CollisionMeshElements;
            // morph targets from a MorphTargetSet export; empty for all other export paths
            public List<IntermediateMorphTarget> MorphTargets = [];

            public IntermediateMesh()
            {
            }
        }

        // one entry of a MorphTargetSet's Targets array: vertex deltas become glTF morph targets, bone offsets become animation tracks
        private class IntermediateMorphTarget
        {
            public string Name;
            public List<IntermediateMorphVertexDelta> VertexDeltas = [];
            // (skeleton bone index, offset in the bone's local space)
            public List<(int BoneIndex, Vector3 Offset)> BoneOffsets = [];
        }

        private struct IntermediateMorphVertexDelta
        {
            // which LOD this delta applies to (morph targets are per-LOD in the source data)
            public int Lod;
            // index into the LOD's shared vertex list (== IntermediateVertex.OriginalIndex)
            public int SourceIndex;
            // position delta in UE space
            public Vector3 PositionDelta;
            // normal delta in UE space (from the MorphTarget's packed TangentZDelta)
            public Vector3 NormalDelta;
        }

        // a collision mesh is made up of one or more convex elements
        // they have vertices and triangles, but no LODs, materials, UVs, etc
        private class IntermediateCollisionElement
        {
            public List<Vector3> Vertices = [];
            public List<IntermediateTriangle> Triangles = [];
        }

        private class IntermediateMaterial
        {
            public IntermediateMaterial() { }
            public IntermediateMaterial(string name)
            {
                Name = name;
            }
            public string Name;
            // export only
            public Texture2D DiffTexture;
            public Texture2D NormalTexture;
            public bool TwoSided;
        }

        private class IntermediateMeshSection
        {
            public int MaterialIndex;
            public List<IntermediateTriangle> Triangles = [];
            public List<IntermediateVertex> Vertices = [];

            public IntermediateMeshSection()
            {
            }
        }

        private struct IntermediateTriangle
        {
            //public int Index;
            public int VertIndex1;
            public int VertIndex2;
            public int VertIndex3;
        }

        private class IntermediateLOD
        {
            public int Index;
            public List<IntermediateMeshSection> Sections = [];

            public IntermediateLOD()
            {
            }
        }

        private struct IntermediateVertex
        {
            // always required
            public Vector3 Position;
            // can be imported or calculated if need be
            public Vector3? Normal;
            public Vector3? Tangent;
            public float BiTangentDirection;
            // will usually be present. Expect length 1 for skeletal meshes, but static meshes can have multiple
            public List<Vector2> UVs = [];
            // only present for skeletal meshes. The engine supports a maximum of four influences, so that is the max length
            public List<(int influenceBone, float weight)> Influences = [];
            // used to store the original index when we export it from ME to glTF; can hopefully help us reconsitutue it later
            public int OriginalIndex;
            public IntermediateVertex()
            {
            }
        }

        private class IntermediateBone
        {
            public int Index;
            public string Name;
            public int NumChildren;
            public int ParentIndex;
            public Vector3 Position;
            public Quaternion Rotation;
        }

        private class IntermediateSocket
        {
            public string Name;
            public string Bone;
            public Vector3 RelativeLocation;
            public Quaternion RelativeRotation;
            public Vector3 RelativeScale;
        }

        #endregion
    }

    // A custom Vertex Type for SharpGltf so we can have a variable number of UVs, plus attach custom metadata about the original index of each vertex to reconstruct the order on import
    public struct VertexTextureNOriginalIndex : IVertexCustom
    {
        #region constructors

        public VertexTextureNOriginalIndex(int originalIndex, IEnumerable<Vector2> UVs)
        {
            _originalIndex = originalIndex;
            _texCoords = [.. UVs];
        }

        #endregion

        #region data

        public const string OriginalIndexAttributeName = "_ORIGINAL_INDEX";

        private List<Vector2> _texCoords = [];
        private int _originalIndex = -1;

        public int OriginalIndex
        {
            get => _originalIndex;
            set => _originalIndex = value;
        }

        IEnumerable<KeyValuePair<string, AttributeFormat>> IVertexReflection.GetEncodingAttributes()
        {
            for (int i = 0; i < _texCoords.Count; i++)
            {
                yield return new KeyValuePair<string, AttributeFormat>($"TEXCOORD_{i}", new AttributeFormat(DimensionType.VEC2));
            }
            yield return new KeyValuePair<string, AttributeFormat>(OriginalIndexAttributeName, new AttributeFormat(DimensionType.SCALAR));
        }

        public int MaxColors => 0;

        public int MaxTextCoords => _texCoords.Count;

        private static readonly string[] _CustomNames = { OriginalIndexAttributeName };
        public IEnumerable<string> CustomAttributes => _CustomNames;

        #endregion

        #region API

        /// <inheritdoc/>
        public VertexMaterialDelta Subtract(IVertexMaterial baseValue)
        {
            return this.Subtract((VertexTextureNOriginalIndex)baseValue);
        }

        /// <inheritdoc cref="Subtract(IVertexMaterial)"/>
        public VertexMaterialDelta Subtract(in VertexTextureNOriginalIndex baseValue)
        {
            // only texcoord deltas are meaningful for this vertex type (it carries no colors)
            Vector2 tex0 = _texCoords.Count > 0 && baseValue._texCoords.Count > 0 ? _texCoords[0] - baseValue._texCoords[0] : Vector2.Zero;
            Vector2 tex1 = _texCoords.Count > 1 && baseValue._texCoords.Count > 1 ? _texCoords[1] - baseValue._texCoords[1] : Vector2.Zero;
            Vector2 tex2 = _texCoords.Count > 2 && baseValue._texCoords.Count > 2 ? _texCoords[2] - baseValue._texCoords[2] : Vector2.Zero;
            Vector2 tex3 = _texCoords.Count > 3 && baseValue._texCoords.Count > 3 ? _texCoords[3] - baseValue._texCoords[3] : Vector2.Zero;
            return new VertexMaterialDelta(Vector4.Zero, Vector4.Zero, tex0, tex1, tex2, tex3);
        }

        /// <inheritdoc/>
        public void Add(in VertexMaterialDelta delta)
        {
            // merge a material delta (texcoord deltas) into this vertex's texcoords; a zero delta is a no-op
            _texCoords ??= [];
            int texCoordCount = Math.Min(delta.MaxTextCoords, 4);
            for (int i = 0; i < texCoordCount; i++)
            {
                var texDelta = delta.GetTexCoord(i);
                if (texDelta == Vector2.Zero)
                {
                    continue;
                }
                while (_texCoords.Count <= i)
                {
                    _texCoords.Add(Vector2.Zero);
                }
                _texCoords[i] += texDelta;
            }
        }

        void IVertexMaterial.SetColor(int setIndex, Vector4 color)
        {
            throw new ArgumentOutOfRangeException(nameof(setIndex));
        }

        void IVertexMaterial.SetTexCoord(int setIndex, Vector2 coord)
        {
            _texCoords ??= [];
            if (setIndex < _texCoords.Count - 1)
            {
                _texCoords[setIndex] = coord;
            }
            else if (setIndex == _texCoords.Count)
            {
                _texCoords.Add(coord);
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(setIndex));
            }
        }

        public Vector4 GetColor(int index)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        public Vector2 GetTexCoord(int index)
        {
            _texCoords ??= [];
            if (index <= _texCoords.Count - 1)
            {
                return _texCoords[index];
            }
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        public void Validate()
        {
            // TODO do I need this?
        }

        public bool TryGetCustomAttribute(string attribute, out object value)
        {
            if (attribute != OriginalIndexAttributeName)
            {
                value = null; return false;
            }
            value = (float)_originalIndex;
            return true;
        }

        public void SetCustomAttribute(string attributeName, object value)
        {
            if (attributeName == OriginalIndexAttributeName && value is float floatValue)
            {
                _originalIndex = (int)floatValue;
            }
        }
        #endregion
    }
}
