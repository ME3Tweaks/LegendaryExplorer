using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using System;
using System.Collections.Generic;
using System.Linq;

namespace LegendaryExplorerCore.Helpers
{
    public static class MeshHelper
    {
        private static readonly float[] DisplayFactors = [1.0f, 0.25f, 0.1f];

        public static ArrayProperty<StructProperty> GetLodInfoForSkeletalMesh(SkeletalMesh mesh, MEGame game)
        {
            ArrayProperty<StructProperty> lodInfoProp = new("LODInfo");
            // The TriangleSorting field does not exist in the SkeletalMeshLODInfo struct of ME1/ME2;
            // the enum it refers to isn't even defined in those games
            bool hasTriangleSorting = GlobalUnrealObjectInfo.IsValidEnum(game, "TriangleSortOption");

            for (int i = 0; i < mesh.LODModels.Length; i++)
            {
                var currentLod = mesh.LODModels[i];
                var displayFactorProp = new FloatProperty(DisplayFactors[Math.Min(i, DisplayFactors.Length - 1)], "DisplayFactor");
                var bEnableShadowCastingProp = new ArrayProperty<BoolProperty>(Enumerable.Repeat(new BoolProperty(true), mesh.Materials.Length), "bEnableShadowCasting");

                var LODMaterialMapProp = new ArrayProperty<IntProperty>(Enumerable.Range(0, mesh.Materials.Length).Select(x => new IntProperty(x)), "LODMaterialMap");

                var lodInfoProps = new List<Property>
                {
                    displayFactorProp,
                    new FloatProperty(0.2f, "LODHysteresis"),
                    LODMaterialMapProp,
                    bEnableShadowCastingProp
                };
                if (hasTriangleSorting)
                {
                    lodInfoProps.Add(new ArrayProperty<EnumProperty>(Enumerable.Repeat(new EnumProperty("TRISORT_None", "TriangleSortOption", game), mesh.Materials.Length), "TriangleSorting"));
                }
                var lodInfo = new StructProperty("SkeletalMeshLODInfo", false, [.. lodInfoProps]);
                lodInfoProp.Add(lodInfo);
            }
            return lodInfoProp;
        }

        // vanilla meshes where a lower LOD drops a material remap them to start at 0. this is annoying and hard to work with. I am going to un map them so they all use the normal indices. It works fine in game
        public static SkeletalMesh UnMapMaterials(ExportEntry meshEntry)
        {
            var lodInfoProp = meshEntry.GetProperty<ArrayProperty<StructProperty>>("LODInfo");
            
            var meshBin = meshEntry.GetBinaryData<SkeletalMesh>();
            if (lodInfoProp == null)
            {
                return meshBin;
            }
            List<(int, int[])> LODsToFix = [];
            for (int i = 1; i < lodInfoProp.Count; i++)
            {
                var lodInfo = lodInfoProp[i];
                var materialMap = lodInfo.GetProp<ArrayProperty<IntProperty>>("LODMaterialMap");
                for (int j = 0; j < materialMap.Count; j++)
                {
                    if (materialMap[j] != j)
                    {
                        LODsToFix.Add((i, materialMap.Select(x => x.Value).ToArray()));
                        break;
                    }
                }
            }
            if (LODsToFix.Count > 0)
            {
                
                foreach (var (lodIndex, mapping) in LODsToFix)
                {
                    var lod = meshBin.LODModels[lodIndex];
                    foreach (var section in lod.Sections)
                    {
                        section.MaterialIndex = (ushort)mapping[section.MaterialIndex];
                    }
                }
                meshEntry.WriteBinary(meshBin);
            }
            return meshBin;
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
    }
}
