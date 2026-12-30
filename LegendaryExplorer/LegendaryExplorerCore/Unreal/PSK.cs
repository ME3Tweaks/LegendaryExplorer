using LegendaryExplorerCore.Gammtek.Extensions.Collections.Generic;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace LegendaryExplorerCore.Unreal
{
    public class PSK
    {
        // standard official PSK stuff, in the official order
        public List<Vector3> Points;
        public List<PSKWedge> Wedges;
        public List<PSKTriangle> Faces;
        public List<PSKMaterial> Materials;
        public List<PSA.PSABone> Bones;
        public List<PSKWeight> Weights;
        // nonstandard, but some things can read/write this data
        public List<Vector3> VertexNormals;
        public List<MorphInfo> Morphs;
        public List<MorphDelta> MorphData;
        public List<Vector2> ExtraUVs;

        private const int version = 1999801;

        protected void Serialize(SerializingContainer sc)
        {
            var mainHeader = new PSA.ChunkHeader
            {
                ChunkID = "ACTRHEAD",
                Version = version,
            };
            sc.Serialize(ref mainHeader);

            var pointsHeader = new PSA.ChunkHeader
            {
                ChunkID = "PNTS0000",
                Version = version,
                DataSize = 0xC,
                DataCount = Points?.Count ?? 0
            };
            sc.Serialize(ref pointsHeader);
            sc.Serialize(ref Points, pointsHeader.DataCount, sc.Serialize);
            var wedgesHeader = new PSA.ChunkHeader
            {
                ChunkID = "VTXW0000",
                Version = version,
                DataSize = 0x10,
                DataCount = Wedges?.Count ?? 0
            };
            sc.Serialize(ref wedgesHeader);
            sc.Serialize(ref Wedges, wedgesHeader.DataCount, sc.Serialize);
            var facesHeader = new PSA.ChunkHeader
            {
                ChunkID = "FACE0000",
                Version = version,
                DataSize = 0xC,
                DataCount = Faces?.Count ?? 0
            };
            sc.Serialize(ref facesHeader);
            sc.Serialize(ref Faces, facesHeader.DataCount, sc.Serialize);
            var matsHeader = new PSA.ChunkHeader
            {
                ChunkID = "MATT0000",
                Version = version,
                DataSize = 0x58,
                DataCount = Materials?.Count ?? 0
            };
            sc.Serialize(ref matsHeader);
            sc.Serialize(ref Materials, matsHeader.DataCount, sc.Serialize);
            var bonesHeader = new PSA.ChunkHeader
            {
                ChunkID = "REFSKELT",
                Version = version,
                DataSize = 0x78,
                DataCount = Bones?.Count ?? 0
            };
            sc.Serialize(ref bonesHeader);
            sc.Serialize(ref Bones, bonesHeader.DataCount, sc.Serialize);
            var weightsHeader = new PSA.ChunkHeader
            {
                ChunkID = "RAWWEIGHTS",
                Version = version,
                DataSize = 0xC,
                DataCount = Weights?.Count ?? 0
            };
            sc.Serialize(ref weightsHeader);
            sc.Serialize(ref Weights, weightsHeader.DataCount, sc.Serialize);

            // if we are reading this from a file, some extra bits may or may not be present in any order
            if (sc.IsLoading)
            {
                if (sc.TryReadString(out var chunkHeader) && chunkHeader == "VTXNORMS")
                {
                    SerializeVertexNormals(sc);
                }
            }
            // if we are writing, just emit how we expect
            else
            {
                // some programs support slightly nonstandard data like vertex norms, which we will emit/read if present
                if (VertexNormals != null && VertexNormals.Count > 0)
                {
                    SerializeVertexNormals(sc);
                }

                // some programs (including Blender 4.2+ PSK plugin) can understand slightly nonstandard data such as the vertex offsets of morph targets, or shape keys in Blender's terminology. 
                // If the code does not put this in explicitly, it will emit a standard psk. 
                if (Morphs != null && Morphs.Count != 0)
                {
                    var morphsHeader = new PSA.ChunkHeader
                    {
                        ChunkID = "MRPHINFO",
                        Version = version,
                        DataSize = 0x44,
                        DataCount = Morphs.Count
                    };
                    sc.Serialize(ref morphsHeader);
                    sc.Serialize(ref Morphs, morphsHeader.DataCount, sc.Serialize);

                    var morphDataHeader = new PSA.ChunkHeader
                    {
                        ChunkID = "MRPHDATA",
                        Version = version,
                        DataSize = 0x1c,
                        DataCount = MorphData.Count
                    };
                    sc.Serialize(ref morphDataHeader);
                    sc.Serialize(ref MorphData, morphDataHeader.DataCount, sc.Serialize);
                }

                if (ExtraUVs != null && ExtraUVs.Count != 0)
                {
                    var extraUVsHeader = new PSA.ChunkHeader
                    {
                        ChunkID = "EXTRAUVS",
                        Version = version,
                        DataSize = 0x8,
                        DataCount = ExtraUVs.Count
                    };
                    sc.Serialize(ref extraUVsHeader);
                    sc.Serialize(ref ExtraUVs, extraUVsHeader.DataCount, sc.Serialize);
                }
            }
        }

        private void SerializeVertexNormals(SerializingContainer sc)
        {
            var VertexNormalsHeader = new PSA.ChunkHeader
            {
                ChunkID = "VTXNORMS",
                Version = version,
                DataSize = 0xc,
                DataCount = VertexNormals?.Count ?? 0
            };
            sc.Serialize(ref VertexNormalsHeader);
            sc.Serialize(ref VertexNormals, VertexNormalsHeader.DataCount, sc.Serialize);
        }

        public void ToFile(string filePath)
        {
            using var fs = new FileStream(filePath, FileMode.Create);
            Serialize(new SerializingContainer(fs, null));
        }

        public static PSK FromFile(string filePath)
        {
            var psk = new PSK();
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read);
            psk.Serialize(new SerializingContainer(fs, null, true));
            return psk;
        }

        /// <summary>
        /// Path for an additional LOD file: inserts "_LOD{lodIndex}" before the extension of outputPath.
        /// </summary>
        public static string GetLodFilePath(string outputPath, int lodIndex)
        {
            var extension = Path.GetExtension(outputPath);
            return outputPath[..^extension.Length] + "_LOD" + lodIndex + extension;
        }

        /// <summary>
        /// Writes every LOD of a skeletal mesh to PSK files: LOD0 to outputPath, each additional LOD to a
        /// sibling file named by GetLodFilePath. IncludeUnofficialExtensions controls the nonstandard chunks
        /// (vertex normals); pass false for a plain official PSK file. If the mesh carries nonstandard data,
        /// the extension is enforced to .pskx (see EnforcePskxExtension).
        /// </summary>
        public static void ExportSkeletalMeshToFiles(SkeletalMesh skeletalMesh, string outputPath, bool IncludeUnofficialExtensions)
        {
            var psk = CreateFromSkeletalMesh(skeletalMesh, 0, IncludeUnofficialExtensions);
            // normalize the base path once so every LOD sibling agrees on the enforced extension
            outputPath = EnforcePskxExtension(outputPath, psk);
            psk.ToFile(outputPath);
            for (int lodIndex = 1; lodIndex < skeletalMesh.LODModels.Length; lodIndex++)
            {
                CreateFromSkeletalMesh(skeletalMesh, lodIndex, IncludeUnofficialExtensions).ToFile(GetLodFilePath(outputPath, lodIndex));
            }
        }

        /// <summary>
        /// Writes every LOD of a static mesh to PSK files: LOD0 to outputPath, each additional LOD to a
        /// sibling file named by GetLodFilePath. Static meshes always carry nonstandard data (vertex normals,
        /// extra UVs), so the extension is enforced to .pskx.
        /// </summary>
        public static void ExportStaticMeshToFiles(StaticMesh staticMesh, string outputPath)
        {
            var psk = CreateFromStaticMesh(staticMesh, 0);
            outputPath = EnforcePskxExtension(outputPath, psk);
            psk.ToFile(outputPath);
            for (int lodIndex = 1; lodIndex < staticMesh.LODModels.Length; lodIndex++)
            {
                CreateFromStaticMesh(staticMesh, lodIndex).ToFile(GetLodFilePath(outputPath, lodIndex));
            }
        }

        /// <summary>
        /// Enforces the psk/pskx contract: a file carrying any nonstandard chunk (vertex normals, morph
        /// targets, extra UVs) must use the .pskx extension. If the PSK has unofficial data and
        /// outputPath doesn't end in .pskx, the extension is switched to .pskx. Official-only PSKs keep
        /// whatever extension they were given.
        /// </summary>
        private static string EnforcePskxExtension(string outputPath, PSK psk)
        {
            bool hasUnofficialData = (psk.VertexNormals?.Count ?? 0) > 0
                || (psk.Morphs?.Count ?? 0) > 0
                || (psk.ExtraUVs?.Count ?? 0) > 0;
            if (hasUnofficialData && !Path.GetExtension(outputPath).Equals(".pskx", StringComparison.OrdinalIgnoreCase))
            {
                string extension = Path.GetExtension(outputPath);
                outputPath = outputPath[..^extension.Length] + ".pskx";
            }
            return outputPath;
        }

        public static PSK CreateFromStaticMesh(StaticMesh staticMesh, int lodIdx = 0)
        {
            var lod = staticMesh.LODModels[lodIdx];

            // NumVertices can be stale/wrong on some meshes (e.g. ME2 static meshes report half the real count);
            // the vertex buffer is the truth, same as the glTF export path
            var numVertices = lod.VertexBuffer.VertexData.Length;

            var psk = new PSK
            {
                Points = [],
                Wedges = [],
                Faces = [],
                Materials = [],
                VertexNormals = [],
                ExtraUVs = []
             };

            int numTriangles = 0;
            var matIndices = new byte[numVertices];
            var useFullPrecisionUVs = lod.VertexBuffer.bUseFullPrecisionUVs;

            // account for any weirdness in the materials and indices, or multiple elements with the same material
            int[] mats = [.. lod.Elements.Select(x => x.Material).Distinct()];
            foreach (var element in lod.Elements)
            {
                element.MaterialIndex = mats.IndexOf(element.Material);
            }

            foreach (var matUIndex in mats)
            {
                psk.Materials.Add(new PSKMaterial
                {
                    Name = staticMesh.Export.FileRef.GetEntry(matUIndex)?.ObjectName.Instanced ?? ""
                });
            }

            // allocate the space we need for all extra UVs
            var numberExtraUvs = lod.VertexBuffer.NumTexCoords - 1;
            Vector2[] tempExtraUVs = [];
            if (numberExtraUvs > 0)
            {
                tempExtraUVs = new Vector2[(int)numVertices * (int)numberExtraUvs];
            }


            foreach (var element in lod.Elements)
            {
                numTriangles += (int)element.NumTriangles;
                for (uint t = 0; t < element.NumTriangles; t++)
                {
                    // FirstIndex is the index within the index buffer. divide by three to get the triangle number
                    uint baseIndex = element.FirstIndex;
                    // TODO sometimes the index buffer might not be there (according to other comments in LEX) in which case we have to look at triangles in KDOPS
                    int i1 = lod.IndexBuffer[baseIndex + t * 3];
                    int i2 = lod.IndexBuffer[baseIndex + t * 3 + 1];
                    int i3 = lod.IndexBuffer[baseIndex + t * 3 + 2];
                    byte materialIndex = (byte)element.MaterialIndex;
                    matIndices[i1] = materialIndex;
                    matIndices[i2] = materialIndex;
                    matIndices[i3] = materialIndex;
                    psk.Faces.Add(new PSKTriangle
                    {
                        // intentionally flipped; corner ordering determines normal direction, and flipped normals will mess everything up
                        WedgeIdx1 = (ushort)i1,
                        WedgeIdx0 = (ushort)i2,
                        WedgeIdx2 = (ushort)i3,
                        MatIndex = materialIndex
                    });
                }
            }

            foreach (var pos in lod.PositionVertexBuffer.VertexData)
            {
                psk.Points.Add(new Vector3(pos.X, pos.Y * -1, pos.Z));
            }

            for (int i = 0; i < lod.VertexBuffer.VertexData.Length; i++)
            {
                var vert = lod.VertexBuffer.VertexData[i];

                // vertex normal
                var vertNorm = (Vector3)vert.TangentZ;
                vertNorm = vertNorm with { Y = -vertNorm.Y };
                vertNorm = Vector3.Normalize(vertNorm);
                psk.VertexNormals.Add(vertNorm);

                // wedges
                psk.Wedges.Add(new PSKWedge
                {
                    MatIndex = matIndices[i],
                    PointIndex = (ushort)i,
                    U = useFullPrecisionUVs ? vert.HalfPrecisionUVs[0].X : vert.HalfPrecisionUVs[0].X,
                    V = useFullPrecisionUVs ? vert.HalfPrecisionUVs[0].Y : vert.HalfPrecisionUVs[0].Y
                });

                // extra UVs in the pskx are laid out with all of UV1, then all of UV2, with the length matching the number of wedges, which in this case is the same as the number of points
                for (int j = 1; j < lod.VertexBuffer.NumTexCoords; j++)
                {
                    var extraUV = new Vector2(useFullPrecisionUVs ? vert.HalfPrecisionUVs[j].X : vert.HalfPrecisionUVs[j].X, useFullPrecisionUVs ? vert.HalfPrecisionUVs[j].Y : vert.HalfPrecisionUVs[j].Y);
                    tempExtraUVs[i + ((j - 1) * (int)numVertices)] = extraUV;
                }
            }

            psk.ExtraUVs = [.. tempExtraUVs];

            return psk;
        }

        // used for static mesh collision, among other things
        public static PSK CreateFromAggGeom(StructProperty aggGeom)
        {
            throw new NotImplementedException();
        }

        public static PSK CreateFromSkeletalMesh(SkeletalMesh skelMesh, int lodIdx = 0, bool IncludeUnofficialExtensions = false)
        {
            var lod = skelMesh.LODModels[lodIdx];

            int numVertices = (int)lod.NumVertices;
            var psk = new PSK
            {
                Points = [],
                Wedges = [],
                Faces = [],
                Materials = [],
                Bones = [],
                Weights = [],
                Morphs = [],
                MorphData = [],
                VertexNormals = []
            };
            int numTriangles = 0;
            var matIndices = new byte[numVertices];
            int[] materialMapping = [.. Enumerable.Range(0, skelMesh.Materials.Length)];
            if (skelMesh.Export != null)
            {
                var LODInfo =  skelMesh.Export.GetProperty<ArrayProperty<StructProperty>>("LODInfo");
                if (LODInfo != null && LODInfo.Count > lodIdx)
                {
                    var matMap = LODInfo[lodIdx].GetProp<ArrayProperty<IntProperty>>("LODMaterialMap");
                    if (matMap != null)
                    {
                        int i = 0;
                        foreach (var idx in matMap.Select(x => x.Value))
                        {
                            materialMapping[i] = idx;
                            i++;
                        }
                    }
                }
            }
            foreach (SkelMeshSection section in lod.Sections)
            {
                numTriangles += section.NumTriangles;
                for (uint t = 0; t < section.NumTriangles; t++)
                {
                    uint baseIndex = section.BaseIndex;
                    int i1 = lod.IndexBuffer[baseIndex + t * 3];
                    int i2 = lod.IndexBuffer[baseIndex + t * 3 + 1];
                    int i3 = lod.IndexBuffer[baseIndex + t * 3 + 2];
                    byte materialIndex = (byte)materialMapping[section.MaterialIndex];
                    matIndices[i1] = materialIndex;
                    matIndices[i2] = materialIndex;
                    matIndices[i3] = materialIndex;
                    psk.Faces.Add(new PSKTriangle
                    {
                        // intentionally flipped; corner ordering determines normal direction, and flipped normals will mess everything up
                        WedgeIdx1 = (ushort)i1,
                        WedgeIdx0 = (ushort)i2,
                        WedgeIdx2 = (ushort)i3,
                        MatIndex = materialIndex
                    });
                }
            }

            foreach (int uIndex in skelMesh.Materials)
            {
                psk.Materials.Add(new PSKMaterial
                {
                    Name = skelMesh.Export.FileRef.GetEntry(uIndex)?.ObjectName.Instanced ?? ""
                });
            }

            const float weightUnpackScale = 1f / 255;
            if (lod.ME1VertexBufferGPUSkin != null)
            {
                for (int i = 0; i < lod.ME1VertexBufferGPUSkin.Length; i++)
                {
                    SoftSkinVertex vertex = lod.ME1VertexBufferGPUSkin[i];
                    psk.Points.Add(new Vector3(vertex.Position.X, vertex.Position.Y * -1, vertex.Position.Z));
                    psk.Wedges.Add(new PSKWedge
                    {
                        MatIndex = matIndices[i],
                        PointIndex = (ushort)i,
                        U = vertex.UV.X,
                        V = vertex.UV.Y
                    });
                    if (IncludeUnofficialExtensions)
                    {
                        var vertNorm = (Vector3)vertex.TangentZ;
                        vertNorm = vertNorm with { Y = -vertNorm.Y };
                        vertNorm = Vector3.Normalize(vertNorm);
                        psk.VertexNormals.Add(vertNorm);
                    }
                    for (int j = 0; j < 4; j++)
                    {
                        if (vertex.InfluenceWeights[j] == 0)
                        {
                            break;
                        }

                        // first, we need to find the chunk containing this vertex:
                        var chunk = lod.Chunks.Last(x => x.BaseVertexIndex <= i);

                        psk.Weights.Add(new PSKWeight
                        {
                            Bone = chunk.BoneMap[vertex.InfluenceBones[j]],
                            Weight = vertex.InfluenceWeights[j] * weightUnpackScale,
                            Point = i
                        });
                    }
                }
            }
            else
            {
                for (int i = 0; i < lod.VertexBufferGPUSkin.VertexData.Length; i++)
                {
                    GPUSkinVertex vertex = lod.VertexBufferGPUSkin.VertexData[i];
                    psk.Points.Add(new Vector3(vertex.Position.X, vertex.Position.Y * -1, vertex.Position.Z));
                    psk.Wedges.Add(new PSKWedge
                    {
                        MatIndex = matIndices[i],
                        PointIndex = (ushort)i,
                        U = vertex.UV.X,
                        V = vertex.UV.Y
                    });
                    // include some slightly nonstandard stuff here
                    if (IncludeUnofficialExtensions)
                    {
                        var vertNorm = (Vector3)vertex.TangentZ;
                        vertNorm = vertNorm with { Y = -vertNorm.Y };
                        vertNorm = Vector3.Normalize(vertNorm);
                        psk.VertexNormals.Add(vertNorm);
                    }
                    for (int j = 0; j < 4; j++)
                    {
                        if (vertex.InfluenceWeights[j] == 0)
                        {
                            break;
                        }

                        // first, we need to find the chunk containing this vertex:
                        var chunk = lod.Chunks.Last(x => x.BaseVertexIndex <= i);

                        psk.Weights.Add(new PSKWeight
                        {
                            Bone = chunk.BoneMap[vertex.InfluenceBones[j]],
                            Weight = vertex.InfluenceWeights[j] * weightUnpackScale,
                            Point = i
                        });
                    }
                }
            }
            foreach (MeshBone meshBone in skelMesh.RefSkeleton)
            {
                psk.Bones.Add(new PSA.PSABone
                {
                    Name = meshBone.Name.Instanced,
                    Flags = meshBone.Flags,
                    ParentIndex = meshBone.ParentIndex,
                    NumChildren = meshBone.NumChildren,
                    Position = new Vector3(meshBone.Position.X, meshBone.Position.Y * -1, meshBone.Position.Z),
                    Rotation = new Quaternion(meshBone.Orientation.X, meshBone.Orientation.Y * -1, meshBone.Orientation.Z, meshBone.Orientation.W)
                });
            }

            return psk;
        }

        public class PSKWedge
        {
            public ushort PointIndex;
            public float U;
            public float V;
            public byte MatIndex;
        }

        public class PSKTriangle
        {
            public ushort WedgeIdx0;
            public ushort WedgeIdx1;
            public ushort WedgeIdx2;
            public byte MatIndex;
        }

        public struct PSKMaterial
        {
            public string Name;
            public int Texture;
            public int polyflags;
            public int auxmaterial;
            public int auxflags;
            public int LODbias;
            public int LODstyle;
        }
        public class PSKWeight
        {
            public float Weight;
            public int Point;
            public int Bone;
        }

        public class MorphInfo
        {
            public string Name;
            public int VertexCount;
        }

        public class MorphDelta
        {
            public Vector3 PositionDelta;
            public Vector3 TangentZDelta;
            public int PointIndex;
        }

        // The Mass Effect binary mesh format enforces a maximum of 4 bone influences per vertex
        private const int MaxBoneInfluences = 4;

        /// <summary>
        /// Loads a PSK/PSKX file plus any sibling LOD files next to it named {name}_LOD{n}{extension}.
        /// Returns null if the file cannot be read.
        /// </summary>
        public static PSK[] LoadPskFiles(string filePath)
        {
            var folder = Path.GetDirectoryName(filePath);
            var extension = Path.GetExtension(filePath);
            var baseName = Path.GetFileNameWithoutExtension(filePath);
            var lod0 = FromFile(filePath);
            List<PSK> lods = [lod0];
            var lod = 1;
            do
            {
                var path = Path.Combine(folder, $"{baseName}_LOD{lod++}{extension}");
                if (!File.Exists(path))
                {
                    break;
                }
                lods.Add(FromFile(path));
            } while (true);
            return lod0 != null ? [.. lods] : null;
        }

        /// <summary>
        /// Creates a new SkeletalMesh export in the package from the given PSK files (LOD0 first) and
        /// writes its binary and LOD info. Sockets are cloned from socketSourceEntry when provided.
        /// parentEntry optionally places the mesh under an organizational export; null puts it at the package root.
        /// Returns the created mesh export.
        /// </summary>
        public static ExportEntry ImportPskAsNewMesh(IMEPackage package, string meshName, PSK[] psks, ExportEntry socketSourceEntry = null, IEntry parentEntry = null)
        {
            var meshBin = CreateSkeletalMeshFromPsks(package, psks, out var lodInfoProp);

            var meshExport = ExportCreator.CreateExport(package, meshName, "SkeletalMesh", parentEntry, indexed: false);

            meshExport.WriteBinary(meshBin);

            // copy the sockets from the source mesh onto the new one
            if (socketSourceEntry != null)
            {
                var oldSocketsProp = socketSourceEntry.GetProperty<ArrayProperty<ObjectProperty>>("Sockets");
                if (oldSocketsProp != null)
                {
                    var newSocketsProp = new ArrayProperty<ObjectProperty>("Sockets");
                    foreach (var socket in oldSocketsProp)
                    {
                        var newEntry = EntryCloner.CloneEntry(socket.ResolveToEntry(package), incrementIndex: false);
                        newEntry.Parent = meshExport;
                        newSocketsProp.Add(new ObjectProperty(newEntry));
                    }
                    meshExport.WriteProperty(newSocketsProp);
                }
            }

            meshExport.WriteProperty(lodInfoProp);
            return meshExport;
        }

        /// <summary>
        /// Replaces the binary and LOD info of an existing SkeletalMesh export with the given PSK files,
        /// preserving the export's sockets.
        /// </summary>
        public static void ReplaceMeshFromPsk(ExportEntry targetMesh, PSK[] psks)
        {
            var meshBin = CreateSkeletalMeshFromPsks(targetMesh.FileRef, psks, out var lodInfoProp);
            targetMesh.WriteBinary(meshBin);

            var newProps = new PropertyCollection();
            // preserve sockets
            var oldSocketsProp = targetMesh.GetProperty<ArrayProperty<ObjectProperty>>("Sockets");
            if (oldSocketsProp != null)
            {
                newProps.Add(oldSocketsProp);
            }

            newProps.Add(lodInfoProp);

            targetMesh.WriteProperties(newProps);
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

        public static SkeletalMesh CreateSkeletalMeshFromPsks(IMEPackage package, PSK[] psks, out ArrayProperty<StructProperty> lodInfoProp)
        {
            var meshBin = SkeletalMesh.Create();

            // TODO make sure the skeleton matches between all LODs
            SetupSkeleton(psks[0], meshBin);
            SetupBounds(psks[0], meshBin);

            // so, I need to make a slot for all materials, deduplicated from across the LODs
            List<string> materials = [];
            foreach (var psk in psks)
            {
                foreach (var mat in psk.Materials)
                {
                    if (!materials.Contains(mat.Name))
                    {
                        materials.Add(mat.Name);
                    }
                }
            }
            SetupMaterials(package, materials, meshBin);

            meshBin.LODModels = [.. psks.Select(x => SetupLOD(x, meshBin))];

            /* things I have not implemented: 
             * net Index (probably not important unless you are doing ME3MP modding, and you can set it manually easily enough)
             * Clothing Assets (all null anyway in vanilla)
             * LOD size (doesn't seem to be important; UDK imports have it set to 0, and I don't know how it is calculated)
             * PerPolyBoneKDOPS (no idea what this is, it's mostly empty in vanilla)
             * importing to OT1 (the format is slightly different in ways I don't care to implement), you can probably use debug build to port into OT1 if you must
             * */

            lodInfoProp = MeshHelper.GetLodInfoForSkeletalMesh(meshBin, package.Game);

            return meshBin;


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

            static void SetupSkeleton(PSK psk, SkeletalMesh meshBin)
            {
                // set up the skeleton
                // initialize the array to the right size
                meshBin.RefSkeleton = new MeshBone[psk.Bones.Count];
                // keep track of the depth of each bone so we can get the overall skeletal depth
                var skeletalDepth = Enumerable.Repeat(-1, psk.Bones.Count).ToArray();

                int GetDepth(int i)
                {
                    // check if we have already calculated this one
                    if (skeletalDepth[i] != -1)
                    {
                        return skeletalDepth[i];
                    }
                    var parentIndex = psk.Bones[i].ParentIndex;
                    // check for the case that this is the root bone of the skeleton, where it points to itself (usually 0) as its own parent
                    if (parentIndex == -1 || parentIndex == i)
                    {
                        skeletalDepth[i] = 1;
                        return 1;
                    }
                    // next, get the depth of the parent + 1
                    skeletalDepth[i] = GetDepth(parentIndex) + 1;
                    return skeletalDepth[i]; ;
                }
                for (var i = 0; i < psk.Bones.Count; i++)
                {
                    var currentBone = psk.Bones[i];
                    meshBin.NameIndexMap.Add(currentBone.Name, i);
                    meshBin.RefSkeleton[i] = new MeshBone()
                    {
                        Name = currentBone.Name,
                        NumChildren = currentBone.NumChildren,
                        BoneColor = new LegendaryExplorerCore.SharpDX.Color(new Vector4(1, 1, 1, 1)),
                        Flags = currentBone.Flags,
                        ParentIndex = currentBone.ParentIndex,
                        Position = new Vector3(currentBone.Position.X, currentBone.Position.Y * -1, currentBone.Position.Z),
                        Orientation = new Quaternion(currentBone.Rotation.X, currentBone.Rotation.Y * -1, currentBone.Rotation.Z, currentBone.Rotation.W)
                    };

                    // make sure we calculate the depth
                    GetDepth(i);
                }

                // now find the maximum depth and set that as the skeletal depth
                meshBin.SkeletalDepth = skeletalDepth.Max();
            }

            static void SetupBounds(PSK psk, SkeletalMesh meshBin)
            {
                // bounds are important at least for the camera display preview in LEX, and possibly important for when to cull meshes based on visibility in game
                // separate out the coordinates for each axis so we can operate on them
                var xCoords = psk.Points.Select(x => x.X);
                var yCoords = psk.Points.Select(x => -x.Y);
                var zCoords = psk.Points.Select(x => x.Z);

                // get the origin by averaging all vertex positions; it'll probably be close enough
                var origin = new Vector3(xCoords.Average(), yCoords.Average(), zCoords.Average());

                var xRange = xCoords.Select(coord => Math.Abs(coord - origin.X)).Max();
                var yRange = yCoords.Select(coord => Math.Abs(coord - origin.Y)).Max();
                var zRange = zCoords.Select(coord => Math.Abs(coord - origin.Z)).Max();
                var boxExtent = new Vector3(xRange, yRange, zRange);

                var sphereRad = boxExtent.Length();
                meshBin.Bounds = new BoxSphereBounds
                {
                    Origin = origin,
                    // best guess at a reasonable margin
                    BoxExtent = boxExtent * 2,
                    SphereRadius = sphereRad * 2
                };
            }

            static void SetupMaterials(IMEPackage package, IList<string> materials, SkeletalMesh meshBin)
            {
                SetNumMaterialSlots(meshBin, materials.Count);
                for (int i = 0; i < materials.Count; i++)
                {
                    // Does not work because it is looking for the full instanced path; can I export using that?
                    var entry = package.FindEntry(materials[i]);
                    // a good enough heuristic for now
                    entry ??= package.Exports.FirstOrDefault(x => x.ObjectName == materials[i] && x.ClassName.Contains("Material"));
                    entry ??= package.Imports.FirstOrDefault(x => x.ObjectName == materials[i] && x.ClassName.Contains("Material"));
                    if (entry != null)
                    {
                        meshBin.Materials[i] = entry.UIndex;
                    }
                }
            }

            static void CalculateNormalsIfNeeded(PSK psk)
            {
                // If the normals are not present already, calculate them here by averaging the normals of the faces containing each vertex, weighted by the angle containing that vertex, so as not to introduce artifacts due to triangulation
                if (psk.VertexNormals == null || psk.VertexNormals.Count == 0)
                {
                    // things we need per triangle:
                    // normal vector
                    // point index/angle pairs
                    float GetAngle(Vector3 p0, Vector3 p1, Vector3 p2)
                    {
                        var dot = Vector3.Dot(p1 - p0, p2 - p0);
                        var m1 = Vector3.Distance(p0, p1);
                        var m2 = Vector3.Distance(p0, p2);
                        var temp = dot / (m1 * m2);
                        return (float)Math.Acos(temp);
                    }

                    // need to calculate the normal per face
                    // need to group faces by point index, but with dupes
                    var summedNormals = new Vector3[psk.Points.Count];
                    foreach (var face in psk.Faces)
                    {
                        // point index of each vertex of the triangle
                        var i0 = psk.Wedges[face.WedgeIdx0].PointIndex;
                        var i1 = psk.Wedges[face.WedgeIdx1].PointIndex;
                        var i2 = psk.Wedges[face.WedgeIdx2].PointIndex;
                        // position of each vertex of the triangle
                        var p0 = psk.Points[i0];
                        var p1 = psk.Points[i1];
                        var p2 = psk.Points[i2];

                        // angle (in rad) of each angle of the triangle by point it contains
                        var a0 = GetAngle(p0, p1, p2);
                        var a1 = GetAngle(p1, p0, p2);
                        var a2 = GetAngle(p2, p1, p0);

                        var faceNormal = Vector3.Normalize(Vector3.Cross(p2 - p0, p1 - p0));

                        // accumulate the face normals for each point, weighted by the angle
                        summedNormals[i0] += faceNormal * a0;
                        summedNormals[i1] += faceNormal * a1;
                        summedNormals[i2] += faceNormal * a2;
                    }
                    psk.VertexNormals = [.. summedNormals.Select(x => Vector3.Normalize(x))];
                }
            }

            static void GetAllVertices(PSK psk, out List<TempVertex> vertsInWedgeOrder, out TempVertex[] finalVerts)
            {
                // I need this psk to be set up such that each point corresponds to a wedge, and all are paired like this.
                // So no loose points not assiciated with any triangles, and no points shared across UV/material seams. those points need to be duplicated for each wedge that shares them
                // check if this condition is already met and if so, maintain the point order

                bool preserveOrder;
                // group wedges by point index
                var groups = psk.Wedges.GroupBy(x => x.PointIndex);
                // get the count of each group
                var groupLengths = groups.Select(x => x.Count());
                // make sure none are greater than 1 (would indicate a shared point across a UV/material seam)
                // and the counts are equal (if points was greater this would indicate loose points not corresponding to any wedge)
                if (groupLengths.Max() == 1 && psk.Points.Count == psk.Wedges.Count)
                {
                    preserveOrder = true;
                }
                else
                {
                    preserveOrder = false;
                }

                // the numbers don't match; we need to rebuild these and update the corresponding stuff accordingly
                // wedges reference point index (will need to be updated)
                // triangles reference wedge indices (will need to be updated if we reorded to make materials contiguous, which I think we should do)
                // nevermind on the above, we don't need to reorder wegdes?
                // but we may want to reorder triangles to get nice even sections
                // we can do that even if we maintain vertex order
                // weights reference point, will need to be udpated
                // vertex normals go by points, I think, and will need to be reordered accordingly
                // if we are handling morphs, those reference points and will need to be updated

                var weightsByPoint = psk.Weights.GroupBy(x => x.Point).ToDictionary(g => g.Key, g => g.ToList());
                vertsInWedgeOrder = [];
                for (int i = 0; i < psk.Wedges.Count; i++)
                {
                    var wedge = psk.Wedges[i];
                    var point = psk.Points[wedge.PointIndex];
                    weightsByPoint.TryGetValue(wedge.PointIndex, out var weights);
                    weights ??= [];

                    var normal = psk.VertexNormals[wedge.PointIndex];

                    vertsInWedgeOrder.Add(new TempVertex()
                    {
                        OriginalWedgeIndex = (ushort)i,
                        OriginalPointIndex = wedge.PointIndex,
                        MaterialIndex = wedge.MatIndex,
                        U = wedge.U,
                        V = wedge.V,
                        Position = point,
                        Weights = weights,
                        Normal = normal,
                    });
                }

                // order by point index, then by wedge index implicitly if there are duplicates; this should maintain order if that is important
                IEnumerable<TempVertex> orderedVerts = vertsInWedgeOrder.OrderBy(x => x.OriginalPointIndex);

                // if we don't need to preserve order, order by material so we get contiguous chunks, and the same number as there are materials, like vanilla does it
                if (!preserveOrder)
                {
                    orderedVerts = orderedVerts.GroupBy(x => x.MaterialIndex).OrderBy(x => x.Key).SelectMany(x => x);
                }

                finalVerts = [.. orderedVerts];
                for (var i = 0; i < finalVerts.Length; i++)
                {
                    finalVerts[i].Index = (ushort)i;
                }
            }

            static void CalcualteTangents(PSK psk, List<TempVertex> vertsInWedgeOrder)
            {
                // generate tangents using the MikkTSpace algorithm which is used by most tools these days

                // callback to get vertex positions
                TempVertex GetVert(int face, int vert)
                {
                    var tri = psk.Faces[face];
                    return vert switch
                    {
                        0 => vertsInWedgeOrder[tri.WedgeIdx0],
                        1 => vertsInWedgeOrder[tri.WedgeIdx1],
                        2 => vertsInWedgeOrder[tri.WedgeIdx2],
                        _ => throw new IndexOutOfRangeException()
                    };
                }
                void vertPositionHandler(int face, int vertex, out float x, out float y, out float z)
                {
                    var vert = GetVert(face, vertex);

                    x = vert.Position.X; y = vert.Position.Y; z = vert.Position.Z;
                }
                // callback to get vertex normals
                void VertNormHandler(int face, int vertex, out float x, out float y, out float z)
                {
                    var vert = GetVert(face, vertex);

                    x = vert.Normal.X; y = vert.Normal.Y; z = vert.Normal.Z;
                }
                void VertUVHandler(int face, int vertex, out float u, out float v)
                {
                    var vert = GetVert(face, vertex);

                    u = vert.U; v = vert.V;
                }
                void BasicTangentHandler(int face, int vertex, float x, float y, float z, float sign)
                {
                    var vert = GetVert(face, vertex);

                    // this is needed to store the bitangent sign in the Vertex Normal W component. It is important
                    // it is basically whether the UV mapping at this part of the mesh is mirrored, and everything will look bad if it's not set correctly.
                    vert.BiTangentSign = sign;

                    // this is the tangent vector for this vertex
                    vert.Tangent = new Vector3(x, y, z);
                }
                Mikktspace.NET.MikkGenerator.GenerateTangentSpace(
                    // number of faces
                    psk.Faces.Count,
                    // number of verts per face; the algorithm supports quads, but it will always be triangles in a psk
                    _ => 3,
                    // callbacks to get the position, normal, and UV coordinates of a vertex
                    vertPositionHandler,
                    VertNormHandler,
                    VertUVHandler,
                    // callback to recieve the results: a tangent and BiNormal sign per vertex
                    BasicTangentHandler);
            }

            static void SetupSectionsAndChunks(PSK psk, SkeletalMesh meshBin, List<TempVertex> vertsInWedgeOrder, TempVertex[] finalVerts, out StaticLODModel LOD, out List<MeshChunk> chunks)
            {
                // next, write out the sections and chunks
                // the triangles, grouped by material
                var matGroups = psk.Faces.GroupBy(x => x.MatIndex).OrderBy(x => x.Key);

                LOD = new StaticLODModel
                {
                    // convert to the new point indices and make sure the order is correct to have the right normals (intentionally flipping 1 and 0)
                    IndexBuffer = [.. matGroups.SelectMany(x => x).SelectMany<PSK.PSKTriangle, ushort>(x => [vertsInWedgeOrder[x.WedgeIdx1].Index, vertsInWedgeOrder[x.WedgeIdx0].Index, vertsInWedgeOrder[x.WedgeIdx2].Index])],
                    // TODO filter this down to bones that actually have any weighting?
                    RequiredBones = [.. Enumerable.Range(0, psk.Bones.Count).Select(x => (byte)x)]
                };
                List<MeshSection> sections = [];
                var startIndex = 0;
                foreach (var matGroup in matGroups)
                {
                    var section = new MeshSection
                    {
                        Triangles = [.. matGroup],
                        BaseTriIndex = startIndex,
                        MatIndex = matGroup.Key,
                    };

                    // calculate the min and max vertex indices within this section
                    var sectionIndices = matGroup.SelectMany<PSK.PSKTriangle, ushort>(x => [vertsInWedgeOrder[x.WedgeIdx0].Index, vertsInWedgeOrder[x.WedgeIdx1].Index, vertsInWedgeOrder[x.WedgeIdx2].Index]);
                    section.MinVertIndex = sectionIndices.Min();
                    section.MaxVertIndex = sectionIndices.Max();

                    sections.Add(section);
                    startIndex += matGroup.Count();
                }

                // given this, I then need to make the fewest number of chunks with non overlapping vertex ranges
                // in the best case this means the same number of chunks as sections
                // in the worst case we fold them into a single chunk
                // hypothetically we could split the sections to avoid merging chunks but I haven't tested that and it won't work in all cases

                // first, sort the sections by min vert index then max vert index, so we can enumerate them in that order
                sections = [.. sections.OrderBy(x => x.MinVertIndex).ThenBy(x => x.MaxVertIndex)];
                chunks = [];
                chunks.Add(new MeshChunk
                {
                    VertIndexStart = 0,
                    VertIndexEnd = sections[0].MaxVertIndex,
                    InfluenceBones = []
                });
                foreach (var section in sections)
                {
                    if (section.MinVertIndex > chunks[^1].VertIndexEnd)
                    {
                        // sections have non overlapping vertices; make a new chunk
                        chunks.Add(new MeshChunk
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
                for (var i = 0; i < sections.Count; i++)
                {
                    sections[i].ChunkIndex = chunks.FindIndex(x => x.VertIndexStart <= sections[i].MinVertIndex && x.VertIndexEnd >= sections[i].MaxVertIndex);
                }

                // next, we need to see which bones influence each chunk
                // as well as count the rigid and soft vertices (not positive if that matters in game or not, but I am trying to emulate vanilla as closely as possible)
                foreach (var chunk in chunks)
                {
                    for (var i = chunk.VertIndexStart; i <= chunk.VertIndexEnd; i++)
                    {
                        var weights = finalVerts[i].Weights;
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
                            chunk.InfluenceBones.Add((ushort)weight.Bone);
                        }
                    }
                    // the indices into the bone mapping array are bytes, so we can't have too many here without splitting the chunk up, which I have not implemented because it is extraorinarily unlikely to come up in real world usage
                    if (chunk.InfluenceBones.Count > 255)
                    {
                        throw new Exception("there are too many influence bones in this chunk; Send the psk to Squid and tell him to implement chunk splitting logic.");
                    }
                }

                ushort GetMeshBoneIndex(ushort pskIndex)
                {
                    var pskBone = psk.Bones[pskIndex];
                    return (ushort)meshBin.RefSkeleton.FindIndex(x => x.Name == pskBone.Name);
                }

                LOD.Sections = [..sections.Select(x => new SkelMeshSection
                {
                    BaseIndex = (uint)(x.BaseTriIndex * 3),
                    ChunkIndex = (ushort)x.ChunkIndex,
                    MaterialIndex = (ushort)x.MatIndex,
                    NumTriangles = x.Triangles.Length
                })];

                LOD.Chunks = [..chunks.Select(x => new SkelMeshChunk
                {
                    BaseVertexIndex = (uint)x.VertIndexStart,
                    MaxBoneInfluences = Math.Min(x.maxBoneInfluences, 4),
                    NumRigidVertices = x.RigidVerts,
                    NumSoftVertices = x.SoftVerts,
                    BoneMap = [.. x.InfluenceBones.Select(GetMeshBoneIndex).Order()]
                })];
            }

            static StaticLODModel SetupLOD(PSK psk, SkeletalMesh meshBin)
            {
                CalculateNormalsIfNeeded(psk);
                GetAllVertices(psk, out List<TempVertex> vertsInWedgeOrder, out TempVertex[] finalVerts);
                CalcualteTangents(psk, vertsInWedgeOrder);

                SetupSectionsAndChunks(psk, meshBin, vertsInWedgeOrder, finalVerts, out StaticLODModel LOD, out List<MeshChunk> chunks);

                LOD.ActiveBoneIndices = [.. Enumerable.Range(0, psk.Bones.Count).Select(x => (ushort)x)];

                // finally, write out the vertex data!
                LOD.NumVertices = (uint)finalVerts.Length;

                LOD.VertexBufferGPUSkin = new SkeletalMeshVertexBuffer
                {
                    VertexData = new GPUSkinVertex[finalVerts.Length],
                    MeshExtension = new Vector3(1, 1, 1)
                };

                for (int chunkIndex = 0; chunkIndex < LOD.Chunks.Length; chunkIndex++)
                {
                    var LODChunk = LOD.Chunks[chunkIndex];
                    var chunk = chunks[chunkIndex];
                    for (var i = chunk.VertIndexStart; i <= chunk.VertIndexEnd; i++)
                    {
                        var tempVert = finalVerts[i];
                        var newVert = new GPUSkinVertex
                        {
                            UV = new Vector2DHalf(tempVert.U, tempVert.V),
                            Position = tempVert.Position with { Y = tempVert.Position.Y * -1 }
                        };

                        var vertNorm = tempVert.Normal with { Y = -tempVert.Normal.Y };
                        var packedNorm = (PackedNormal)Vector3.Normalize(vertNorm);
                        // the w component of the normal is stores the bitangent sign, indicating whether the UV mapping is mirorred here
                        var normalW = tempVert.BiTangentSign > 0 ? (byte)255 : (byte)0;
                        newVert.TangentZ = new PackedNormal(packedNorm.X, packedNorm.Y, packedNorm.Z, normalW);

                        var vertTangent = tempVert.Tangent with { Y = -tempVert.Tangent.Y };
                        var packedTangent = (PackedNormal)Vector3.Normalize(vertTangent);
                        newVert.TangentX = packedTangent;

                        // add in the bone influences
                        byte GetMappedBoneIndex(PSK.PSKWeight influence)
                        {
                            var boneName = psk.Bones[influence.Bone].Name;
                            var meshBoneIndex = meshBin.RefSkeleton.FindIndex(x => x.Name == boneName);
                            return (byte)LODChunk.BoneMap.IndexOf((ushort)meshBoneIndex);
                        }

                        (newVert.InfluenceBones, newVert.InfluenceWeights) = DistributeWeights(tempVert.Weights.Select(x => (GetMappedBoneIndex(x), x.Weight)));

                        LOD.VertexBufferGPUSkin.VertexData[i] = newVert;
                    }
                }

                return LOD;
            }
        }

        private class TempVertex
        {
            public ushort Index { get; set; }
            public ushort OriginalPointIndex { get; set; }
            public ushort OriginalWedgeIndex { get; set; }
            public Vector3 Position { get; set; }
            public Vector3 Normal { get; set; }
            public Vector3 Tangent { get; set; }
            public float U { get; set; }
            public float V { get; set; }
            public byte MaterialIndex { get; set; }
            public List<PSK.PSKWeight> Weights { get; set; }
            public float BiTangentSign { get; set; }
        }

        private class MeshSection
        {
            public PSK.PSKTriangle[] Triangles;
            public int BaseTriIndex;
            public int ChunkIndex;
            public int MatIndex;
            public int MinVertIndex;
            public int MaxVertIndex;
        }

        private class MeshChunk
        {
            public int VertIndexStart;
            public int VertIndexEnd;
            public HashSet<ushort> InfluenceBones;
            public int RigidVerts;
            public int SoftVerts;
            public int maxBoneInfluences;
        }
    }
}

namespace LegendaryExplorerCore.Unreal.BinaryConverters
{
    public partial class SerializingContainer
    {
        public void Serialize(ref PSK.PSKWedge wedge)
        {
            if (IsLoading)
            {
                wedge = new PSK.PSKWedge();
            }
            Serialize(ref wedge.PointIndex);
            SerializeConstShort(0); //Padding
            Serialize(ref wedge.U);
            Serialize(ref wedge.V);
            Serialize(ref wedge.MatIndex);
            SerializeConstByte(0); //Reserved
            SerializeConstShort(0); //Padding
        }
        public void Serialize(ref PSK.PSKTriangle tri)
        {
            if (IsLoading)
            {
                tri = new PSK.PSKTriangle();
            }
            Serialize(ref tri.WedgeIdx0);
            Serialize(ref tri.WedgeIdx1);
            Serialize(ref tri.WedgeIdx2);
            Serialize(ref tri.MatIndex);
            SerializeConstByte(0);
            SerializeConstInt(0);
        }
        public void Serialize(ref PSK.PSKMaterial mat)
        {
            if (IsLoading)
            {
                mat = new PSK.PSKMaterial();
            }
            SerializeFixedSizeString(ref mat.Name, 64);
            Serialize(ref mat.Texture);
            Serialize(ref mat.polyflags);
            Serialize(ref mat.auxmaterial);
            Serialize(ref mat.auxflags);
            Serialize(ref mat.LODbias);
            Serialize(ref mat.LODstyle);
        }
        public void Serialize(ref PSK.PSKWeight w)
        {
            if (IsLoading)
            {
                w = new PSK.PSKWeight();
            }
            Serialize(ref w.Weight);
            Serialize(ref w.Point);
            Serialize(ref w.Bone);
        }

        public void Serialize(ref PSK.MorphInfo m)
        {
            if (IsLoading)
            {
                m = new PSK.MorphInfo();
            }
            SerializeFixedSizeString(ref m.Name, 64);
            Serialize(ref m.VertexCount);
        }

        public void Serialize(ref PSK.MorphDelta m)
        {
            if (IsLoading)
            {
                m = new PSK.MorphDelta();
            }
            Serialize(ref m.PositionDelta);
            Serialize(ref m.TangentZDelta);
            Serialize(ref m.PointIndex);
        }
    }
}
