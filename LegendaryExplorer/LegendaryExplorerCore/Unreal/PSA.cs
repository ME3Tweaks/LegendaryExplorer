using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorerCore.Unreal
{
    public class PSA
    {
        public List<PSABone> Bones;
        public List<PSAAnimInfo> Infos;
        public List<PSAAnimKeys> Keys;
        // populated from properties on the BioAnimSetData or the .config file
        public bool RotationOnly;
        public HashSet<string> UseTranslationBones = [];
        public HashSet<string> ForceMeshTranslationBones = [];

        private const int version = 1999801;

        protected void Serialize(SerializingContainer sc)
        {
            var mainHeader = new ChunkHeader
            {
                ChunkID = "ANIMHEAD",
                Version = version
            };
            sc.Serialize(ref mainHeader);

            var boneHeader = new ChunkHeader
            {
                ChunkID = "BONENAMES",
                Version = version,
                DataSize = 0x78,
                DataCount = Bones?.Count ?? 0
            };
            sc.Serialize(ref boneHeader);
            sc.Serialize(ref Bones, boneHeader.DataCount, sc.Serialize);

            var infoHeader = new ChunkHeader
            {
                ChunkID = "ANIMINFO",
                Version = version,
                DataSize = 0xa8,
                DataCount = Infos?.Count ?? 0
            };
            sc.Serialize(ref infoHeader);
            sc.Serialize(ref Infos, infoHeader.DataCount, sc.Serialize);

            var keyHeader = new ChunkHeader
            {
                ChunkID = "ANIMKEYS",
                Version = version,
                DataSize = 0x20,
                DataCount = Keys?.Count ?? 0
            };
            sc.Serialize(ref keyHeader);
            sc.Serialize(ref Keys, keyHeader.DataCount, sc.Serialize);
        }

        public class ChunkHeader
        {
            public string ChunkID; //serialized to 20 bytes long
            public int Version; //1999801 or 2003321
            public int DataSize;
            public int DataCount;
        }

        public class PSABone
        {
            public string Name;
            public uint Flags;
            public int NumChildren;
            public int ParentIndex;
            public Quaternion Rotation;
            public Vector3 Position;
            public float Length;
            public Vector3 Size;
        }

        public class PSAAnimInfo
        {
            public string Name;
            public string Group;
            public int TotalBones;
            public int RootInclude;
            public int KeyCompressionStyle;
            public int KeyQuotum;
            public float KeyReduction;
            public float TrackTime;
            public float AnimRate;
            public int StartBone;
            public int FirstRawFrame;
            public int NumRawFrames;
        }

        public class PSAAnimKeys
        {
            public Vector3 Position;
            public Quaternion Rotation;
            public float Time;
        }

        public static PSA CreateFrom(AnimSequence animSeq) => CreateFrom([animSeq]);

        //All Animsequences MUST have the same BoneLists!
        public static PSA CreateFrom(List<AnimSequence> animSeqs)
        {
            ArgumentNullException.ThrowIfNull(animSeqs);

            if (animSeqs.Count == 0)
            {
                throw new ArgumentException("No AnimSequences!", nameof(animSeqs));
            }
            var psa = new PSA
            {
                Bones = [],
                Infos = [],
                Keys = []
            };

            var data = animSeqs.Select(x => x.Export.GetProperty<ObjectProperty>("m_pBioAnimSetData").Value);
            var first = data.First();

            var package = animSeqs[0].Export.FileRef;
            if (!animSeqs.All(x => x.Export.FileRef == package))
            {
                throw new ArgumentException("AnimSequences are not all in the same package!", nameof(animSeqs));
            }
            if (!data.All(x => x == first))
            {
                throw new ArgumentException("AnimSequences do not all have matching animSet data!", nameof(animSeqs));
            }

            var animDataEntry = package.GetEntry(first);
            ExportEntry animDataExport;
            if (animDataEntry is ExportEntry entry)
            {
                animDataExport = entry;
            }
            else
            {
                animDataExport = EntryImporter.ResolveImport((ImportEntry)animDataEntry, new PackageCache());
            }

            psa.RotationOnly = animDataExport.GetProperty<BoolProperty>("bAnimRotationOnly")?.Value ?? true;
            psa.UseTranslationBones = [.. animDataExport?.GetProperty<ArrayProperty<NameProperty>>("UseTranslationBoneNames")?.Select(np => np.Value.Instanced) ?? []];
            psa.ForceMeshTranslationBones = [.. animDataExport?.GetProperty<ArrayProperty<NameProperty>>("ForceMeshTranslationBoneNames")?.Select(np => np.Value.Instanced) ?? []];

            int numBones = animSeqs[0].Bones.Count;
            for (int i = 0; i < numBones; i++)
            {
                psa.Bones.Add(new PSABone
                {
                    Name = animSeqs[0].Bones[i],
                    ParentIndex = i == 0 ? -1 : 0
                });
            }

            int frameCount = 0;
            foreach (AnimSequence animSeq in animSeqs)
            {
                int numFrames = animSeq.NumFrames;
                psa.Infos.Add(new PSAAnimInfo
                {
                    Name = animSeq.Name.Instanced,
                    Group = "None",
                    TotalBones = numBones,
                    KeyQuotum = numBones * numFrames,
                    TrackTime = numFrames,
                    AnimRate = animSeq.NumFrames / animSeq.SequenceLength * animSeq.RateScale,
                    FirstRawFrame = frameCount,
                    NumRawFrames = numFrames
                });
                frameCount += numFrames;

                /* SirCxyrtyx 8/12/24: Always decompress, do not use pre-existing RawAnimationData if from a upk.
                 * In same cases, the RawAnimationData is wrong for unknown reasons ¯\_(ツ)_/¯
                 * The compressed data should be regarded as the source of truth
                 */
                animSeq.DecompressAnimationData();

                for (int frameIdx = 0; frameIdx < numFrames; frameIdx++)
                {
                    for (int boneIdx = 0; boneIdx < numBones; boneIdx++)
                    {
                        AnimTrack animTrack = animSeq.RawAnimationData[boneIdx];
                        Vector3 posVec = animTrack.Positions.Count > frameIdx ? animTrack.Positions[frameIdx] : animTrack.Positions[^1];
                        Quaternion rotQuat = animTrack.Rotations.Count > frameIdx ? animTrack.Rotations[frameIdx] : animTrack.Rotations[^1];
                        rotQuat = Quaternion.Normalize(new Quaternion(rotQuat.X * -1, rotQuat.Y, rotQuat.Z * -1, rotQuat.W));
                        posVec = posVec with { Y = posVec.Y * -1 };
                        psa.Keys.Add(new PSAAnimKeys
                        {
                            Position = posVec,
                            Rotation = rotQuat,
                            Time = 1
                        });
                    }
                }
            }

            return psa;
        }

        public List<AnimSequence> GetAnimSequences()
        {
            var animSeqs = new List<AnimSequence>();

            List<string> boneNames = Bones.Select(b => b.Name).ToList();

            int boneCount = boneNames.Count;
            foreach (PSAAnimInfo info in Infos)
            {
                var seq = new AnimSequence
                {
                    Bones = boneNames,
                    Name = NameReference.FromInstancedString(info.Name),
                    NumFrames = info.NumRawFrames,
                    SequenceLength = info.TrackTime / info.AnimRate,
                    RateScale = 1,
                    RawAnimationData = []
                };

                for (int boneIdx = 0; boneIdx < boneCount; boneIdx++)
                {
                    var track = new AnimTrack
                    {
                        Positions = [],
                        Rotations = []
                    };

                    for (int frameIdx = 0; frameIdx < seq.NumFrames; frameIdx++)
                    {
                        int srcIdx = ((info.FirstRawFrame + frameIdx) * boneCount) + boneIdx;
                        Vector3 posVec = Keys[srcIdx].Position;
                        // you must normalize both before and after flipping the bits, or you can get nasty bugs
                        // the normalization before is probably overkill, as most systems exporting PSA files should normalize
                        Quaternion rotQuat = Quaternion.Normalize(Keys[srcIdx].Rotation);
                        track.Positions.Add(posVec with { Y = posVec.Y * -1 });
                        track.Rotations.Add(Quaternion.Normalize(new Quaternion(rotQuat.X * -1, rotQuat.Y, rotQuat.Z * -1, rotQuat.W)));
                    }

                    //if all keys are identical, replace with a single key
                    if (track.Positions.Count > 1)
                    {
                        var firstKey = track.Positions[0];
                        if (track.Positions.TrueForAll(key => key == firstKey))
                        {
                            track.Positions.Clear();
                            track.Positions.Add(firstKey);
                        }
                    }
                    if (track.Rotations.Count > 1)
                    {
                        var firstKey = track.Rotations[0];
                        if (track.Rotations.TrueForAll(key => key == firstKey))
                        {
                            track.Rotations.Clear();
                            track.Rotations.Add(firstKey);
                        }
                    }

                    seq.RawAnimationData.Add(track);
                }

                animSeqs.Add(seq);
            }

            return animSeqs;
        }

        public void ToFile(string filePath, bool outputConfig = true)
        {
            using var fs = new FileStream(filePath, FileMode.Create);
            Serialize(new SerializingContainer(fs, null));

            if (outputConfig)
            {
                var sb = new StringBuilder();
                sb.AppendLine("[RemoveTracks]");
                if (RotationOnly)
                {
                    foreach (var (index, boneName) in Bones.Select((x, i) => (i, x.Name)))
                    {
                        if (!UseTranslationBones.Contains(boneName))
                        {
                            foreach (var anim in Infos)
                            {
                                // tell it to not import the translation track for this bone on this animation
                                sb.AppendLine($"{anim.Name}.{index}=trans");
                            }
                        }
                    }
                }
                else
                {
                    foreach (var (index, boneName) in Bones.Select((x, i) => (i, x.Name)))
                    {
                        if (ForceMeshTranslationBones.Contains(boneName))
                        {
                            foreach (var anim in Infos)
                            {
                                // tell it to not import the translation track for this bone on this animation
                                sb.AppendLine($"{anim.Name}.{index}=trans");
                            }
                        }
                    }
                }
                File.WriteAllText(Path.ChangeExtension(filePath, "config"), sb.ToString());
            }
        }

        public static PSA FromFile(string filePath)
        {
            var psa = new PSA();
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read);
            psa.Serialize(new SerializingContainer(fs, null, true));
            return psa;
        }

        /// <summary>
        /// Reads back what <see cref="ToFile"/> wrote: a .config sidecar's [RemoveTracks] section lists
        /// "AnimName.boneIndex=trans" for every bone/animation pair whose translation track must not be
        /// imported. Returns the bone indices marked for that animation name, bounded to
        /// [0, boneCount); empty when the file is missing or names no such entries. Malformed lines are
        /// skipped rather than throwing.
        /// </summary>
        public static HashSet<int> ReadRemovedTranslationIndices(string configPath, string animName, int boneCount)
        {
            var indices = new HashSet<int>();
            if (!File.Exists(configPath))
            {
                return indices;
            }
            foreach (string line in File.ReadLines(configPath))
            {
                string trimmed = line.Trim();
                if (!trimmed.EndsWith("=trans", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith('['))
                {
                    continue;
                }
                int equalsIndex = trimmed.IndexOf('=');
                if (equalsIndex <= 0)
                {
                    continue;
                }
                int dotIndex = trimmed.LastIndexOf('.', equalsIndex - 1);
                if (dotIndex < 0 || !int.TryParse(trimmed[(dotIndex + 1)..equalsIndex], out int boneIndex)
                    || boneIndex < 0 || boneIndex >= boneCount)
                {
                    continue;
                }
                if (!string.Equals(trimmed[..dotIndex], animName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                indices.Add(boneIndex);
            }
            return indices;
        }
    }
}

namespace LegendaryExplorerCore.Unreal.BinaryConverters
{
    public partial class SerializingContainer
    {
        public void Serialize(ref PSA.ChunkHeader h)
        {
            if (IsLoading)
            {
                h = new PSA.ChunkHeader();
            }

            SerializeFixedSizeString(ref h.ChunkID, 20);
            Serialize(ref h.Version);
            Serialize(ref h.DataSize);
            Serialize(ref h.DataCount);
        }

        public void Serialize(ref PSA.PSABone b)
        {
            if (IsLoading)
            {
                b = new PSA.PSABone();
            }

            SerializeFixedSizeString(ref b.Name, 64);
            Serialize(ref b.Flags);
            Serialize(ref b.NumChildren);
            Serialize(ref b.ParentIndex);
            Serialize(ref b.Rotation);
            Serialize(ref b.Position);
            Serialize(ref b.Length);
            Serialize(ref b.Size);
        }

        public void Serialize(ref PSA.PSAAnimInfo a)
        {
            if (IsLoading)
            {
                a = new PSA.PSAAnimInfo();
            }

            SerializeFixedSizeString(ref a.Name, 64);
            SerializeFixedSizeString(ref a.Group, 64);
            Serialize(ref a.TotalBones);
            Serialize(ref a.RootInclude);
            Serialize(ref a.KeyCompressionStyle);
            Serialize(ref a.KeyQuotum);
            Serialize(ref a.KeyReduction);
            Serialize(ref a.TrackTime);
            Serialize(ref a.AnimRate);
            Serialize(ref a.StartBone);
            Serialize(ref a.FirstRawFrame);
            Serialize(ref a.NumRawFrames);
        }

        public void Serialize(ref PSA.PSAAnimKeys k)
        {
            if (IsLoading)
            {
                k = new PSA.PSAAnimKeys();
            }
            Serialize(ref k.Position);
            Serialize(ref k.Rotation);
            Serialize(ref k.Time);
        }

        public void SerializeFixedSizeString(ref string s, int length)
        {
            if (IsLoading)
            {
                var pos = ms.Position;
                s = ms.ReadStringASCIINull();

                ms.JumpTo(pos + length);
            }
            else
            {
                for (int i = 0; i < length; i++)
                {
                    if (i < s.Length)
                        ms.Writer.WriteByte((byte)s[i]);
                    else
                        ms.Writer.WriteByte(0);
                }
            }
        }

        // read the next string without advancing the stream; allows you to essentially look ahead a bit to tell what you should read next
        public bool TryReadString(out string s)
        {
            if (!IsLoading)
            {
                s = string.Empty;
                return false;
            }

            var pos = ms.Position;

            try
            {
                s = ms.ReadStringASCIINull();
                return true;
            }
            
            catch (EndOfStreamException)
            {
                s = string.Empty;
                return false;
            }
            finally
            {
                ms.JumpTo(pos);
            }
        }
    }
}