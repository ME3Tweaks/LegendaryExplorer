using LegendaryExplorer.Dialogs;
using LegendaryExplorer.Misc;
using LegendaryExplorer.Misc.ExperimentsTools;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Gammtek.Extensions.Collections.Generic;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Misc;
using LegendaryExplorerCore.Misc.ME3Tweaks;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Save;
using LegendaryExplorerCore.Textures;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using LegendaryExplorerCore.UnrealScript;
using LegendaryExplorerCore.UnrealScript.Compiling.Errors;
using Microsoft.Win32;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Tga;
using SixLabors.ImageSharp.PixelFormats;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Windows;
using static LegendaryExplorerCore.Packages.CloningImportingAndRelinking.EntryImporter;
using static LegendaryExplorerCore.Unreal.PSA;
using Image = LegendaryExplorerCore.Textures.Image;
using Texture2D = LegendaryExplorerCore.Unreal.Classes.Texture2D;

namespace LegendaryExplorer.Tools.PackageEditor.Experiments
{
    static internal class PackageEditorExperimentsSquid
    {

        public static void BulkImportTextures(PackageEditorWindow pew)
        {
            if (pew.Pcc == null)
            {
                return;
            }

         
            var d = new OpenFileDialog
            {
                Filter = "All supported types|*.png;*.dds;*.tga;*.jpg;*.txt|text config file|*.txt|PNG files (*.png)|*.png|DDS files (*.dds)|*.dds|TGA files (*.tga)|*.tga|JPEG files (*.jpg)|*.jpg",
                Title = "Select a texture or text config file. all textures in the directory will be imported if you select a texture"
            };
            if (d.ShowDialog() == true)
            {
                string configPath = null;
                if (Path.GetExtension(d.FileName).Equals(".txt", StringComparison.CurrentCultureIgnoreCase))
                {
                    configPath = d.FileName;
                }
                var directoryPath = Path.GetDirectoryName(d.FileName);

                string[] textureExtensions = [".dds", ".png", ".bmp", ".tga", ".jpg"];
                var files = Directory.GetFiles(directoryPath, "*", SearchOption.AllDirectories);

                var excludeNonConfigImages = false;
                CaseInsensitiveDictionary<List<string>> renames = [];
                if (configPath != null)
                {
                    var lines = File.ReadAllLines(configPath);
                    foreach (var line in lines)
                    {
                        var trimmedLine = line.Trim();
                        if (trimmedLine == "*=")
                        {
                            excludeNonConfigImages = true;
                            continue;
                        }
                        if (trimmedLine.StartsWith(';'))
                        {
                            continue;
                        }
                        var split = trimmedLine.Split('=');
                        if (split.Length != 2)
                        {
                            continue;
                        }
                        var fileName = split[0].Trim();
                        var exportName = split[1].Trim();
                        if (renames.TryGetValue(fileName, out List<string> values))
                        {
                            if (exportName != "")
                            {
                                values.Add(exportName);
                            }
                        }
                        else
                        {
                            if (exportName == "")
                            {
                                renames.Add(fileName, []);
                            }
                            else
                            {
                                renames.Add(fileName, [split[1]]);
                            }
                        }
                    }
                }

                foreach (var file in files)
                {
                    var extension = Path.GetExtension(file);
                    if (textureExtensions.Contains(extension.ToLower()))
                    {
                        var rawName = Path.GetFileNameWithoutExtension(file);
                        // these will be combined with the diffs
                        if (rawName.EndsWith("_spec"))
                        {
                            continue;
                        }
                        IEnumerable<string> names = [];
                        // if it appears to be a normal map, import it as bc5 and non srgb
                        // if it appears to be a diff, import it as dxt5 and srgb
                        // it will be treated as a diff by default
                        // if it is replacing a texture, the pixelFormat will be whatever it was before
                        var isNorm = rawName.Contains("norm", StringComparison.InvariantCultureIgnoreCase) || rawName.Contains("nrm", StringComparison.InvariantCultureIgnoreCase);

                        if (renames.TryGetValue(rawName, out List<string> values))
                        {
                            if (values.IsEmpty())
                            {
                                continue;
                            }
                            names = values;
                        }
                        else if (!excludeNonConfigImages)
                        {
                            rawName = rawName.Replace(" ", "_");
                            names = [rawName];
                        }
                        else
                        {
                            continue;
                        }

                        var pixelFormat = isNorm ? PixelFormat.BC5 : PixelFormat.DXT5;
                        var img = Image.LoadFromFile(file, isNorm? PixelFormat.BC5 : PixelFormat.ARGB);

                        if (!isNorm)
                        {
                            var specFile = file.Replace("_Diff", "_Spec");
                            // assume this file exists
                            var specImg = Image.LoadFromFile(specFile, PixelFormat.G8);
                            var diffData = img.mipMaps.First().data;
                            var specData = specImg.mipMaps.First().data;
                            // assume the dimensions match
                            for (var i = 0; i < img.mipMaps.First().width * img.mipMaps.First().height; i++)
                            {
                                // convert the RGB channels from linear color to SRGB
                                diffData[4 * i + 0] = LinearToSrgb(diffData[4 * i + 0]);
                                diffData[4 * i + 1] = LinearToSrgb(diffData[4 * i + 1]);
                                diffData[4 * i + 2] = LinearToSrgb(diffData[4 * i + 2]);
                                // write the single channel from the spec to the alpha of the diff
                                diffData[4 * i + 3] = specData[i];
                            }
                        }

                        foreach (var name in names)
                        {
                            var textureExport = pew.Pcc.Exports.FirstOrDefault(x => x.ClassName == "Texture2D" && x.ObjectNameString.Equals(name, StringComparison.InvariantCultureIgnoreCase));
                            if (textureExport == null)
                            {
                                textureExport = Texture2D.CreateTexture(pew.Pcc, name, img.mipMaps.First().width, img.mipMaps.First().height, pixelFormat, true);
                            }
                            var props = textureExport.GetProperties();
                            props.RemoveNamedProperty("TFCFileGuidHiRes");
                            props.RemoveNamedProperty("TextureFileCacheName");
                            if (isNorm)
                            {
                                props.AddOrReplaceProp(new BoolProperty(false, "SRGB"));
                                props.AddOrReplaceProp(new EnumProperty("TC_NormalmapBC5", "TextureCompressionSettings", pew.Pcc.Game, "CompressionSettings"));
                                props.AddOrReplaceProp(new EnumProperty("TEXTUREGROUP_Character_Norm", "TextureGroup", pew.Pcc.Game, "LODGroup"));
                            }
                            else
                            {
                                props.AddOrReplaceProp(new BoolProperty(true, "SRGB"));
                                props.AddOrReplaceProp(new EnumProperty("TEXTUREGROUP_Character_Diff", "TextureGroup", pew.Pcc.Game, "LODGroup"));
                            }
                            new Texture2D(textureExport).Replace(img, props, isPackageStored: true, forcedNewFormat: isNorm? PixelFormat.BC5 : PixelFormat.DXT5);
                        }
                    }
                }
            }
        }

        private static byte LinearToSrgb(byte input)
        {
            // normalize it a float 0-1
            float linear = input / 255.0f;
            float srgb;

            // do the sRGB transformation
            if (linear <= 0.0031308f)
            {
                srgb = linear * 12.92f;
            }
            else
            {
                srgb = 1.055f * MathF.Pow(linear, 1.0f / 2.4f) - 0.055f;
            }

            // put it back to byte format
            return (byte)Math.Clamp(srgb * 255.0f, 0, 255);
        }

        //private static byte SrgbToLinear(byte input)
        //{

        //}

        public static void GreenToAlpha(PackageEditorWindow pew)
        {
            if (GetSelectedItem(pew, "Texture2D", out var textureExport))
            {
                var existingTexture = new Texture2D(textureExport);
                var existingTopMip = existingTexture.GetTopMip();
                var w = existingTopMip.width;
                var h = existingTopMip.height;
                if (GetTextureFromFile(pew, out var image, out var _))
                {
                    if (image.mipMaps[0].width != w || image.mipMaps[0].height != h)
                    {
                        MessageBox.Show("Cannot replace texture: dimensions must exactly match.");
                        return;
                    }

                    var oldBytes = Image.convertRawToARGB(Texture2D.GetTextureData(existingTopMip, pew.Pcc.Game), ref w, ref h, Image.getPixelFormatType(existingTexture.TextureFormat));

                    // transfer the green channel of the new image to the alpha of the existing image
                    for (int i = 0; i < w * h; i++)
                    {
                        // A
                        image.mipMaps[0].data[4 * i + 3] = image.mipMaps[0].data[4 * i + 1];
                        image.mipMaps[0].data[4 * i] = oldBytes[4 * i]; // R
                        image.mipMaps[0].data[4 * i + 1] = oldBytes[4 * i + 1]; // G
                        image.mipMaps[0].data[4 * i + 2] = oldBytes[4 * i + 2]; // B
                    }

                    var props = textureExport.GetProperties();
                    existingTexture.Replace(image, props, isPackageStored: true);
                }
            }
        }

        public static void FixMorphTargets(PackageEditorWindow pew)
        {
            if (GetSelectedItem(pew, "MorphTargetSet", out var entry))
            {
                int[] neckSeamVertexIndices;
                if (entry.ObjectNameString.Contains("hmf", StringComparison.InvariantCultureIgnoreCase))
                {
                    neckSeamVertexIndices = pew.Pcc.Game switch
                    {
                        MEGame.LE1 or MEGame.LE2 => [97, 96, 150, 99, 98, 101, 100, 113, 114, 139, 213, 212, 186, 187, 172, 173, 170, 171, 223, 169, 140],
                        _ => throw new NotImplementedException()
                    };
                }
                else if (entry.ObjectNameString.Contains("hmm", StringComparison.InvariantCultureIgnoreCase))
                {
                    neckSeamVertexIndices = pew.Pcc.Game switch
                    {
                        MEGame.LE1 or MEGame.LE2 => [1739, 1738, 1718, 1717, 1705, 1704, 1703, 1702, 1748, 1701, 1641, 1640, 1688, 1643, 1642, 1645, 1644, 1657, 1658, 1678, 1679],
                        _ => throw new NotImplementedException()
                    };
                }
                else
                {
                    throw new NotImplementedException();
                }
                var morphTargets = entry.GetProperty<ArrayProperty<ObjectProperty>>("Targets").Select(x => x.ResolveToEntry(pew.Pcc));
                foreach (var target in morphTargets)
                {
                    if (target is ExportEntry targetExport)
                    {
                        var targetBin = ObjectBinary.From<MorphTarget>(targetExport);
                        var lod = targetBin.MorphLODModels[0];
                        //foreach (var lod in targetBin.MorphLODModels)
                        //{
                            // filter out the ones where it moves a neck seam vertex
                            lod.Vertices = [.. lod.Vertices.Where(x => !neckSeamVertexIndices.Contains(x.SourceIdx))];
                        //}
                        targetExport.WriteBinary(targetBin);
                    }
                }
            }

        }

        public static void GenerateM3to(PackageEditorWindow pew)
        {
            if (pew.Pcc == null)
            {
                return;
            }
            var sb = new StringBuilder(
$@"{{
    ""Game"": ""{pew.Pcc.Game}"",
    ""Textures"": [
");
            var first = true;
            foreach (var textureExport in pew.Pcc.Exports.Where(x => x.ClassName == "Texture2D"))
            {
                if (!first)
                {
                    sb.Append(',');
                }
                first = false;
                sb.Append(
$@"        {{
            ""sourcepackage"": ""{pew.Pcc.FileNameNoExtension}.pcc"",
            ""textureifp"": ""{textureExport.InstancedFullPath}""
         }}");
            }

            sb.Append(@"
    ]
}
");
            Clipboard.SetText(sb.ToString());
        }

        public static void LazyDiffImport(PackageEditorWindow pew)
        {
            if (GetSelectedItem(pew, "Texture2D", out var textureExport))
            {
                var existingTexture = new Texture2D(textureExport);
                var existingTopMip = existingTexture.GetTopMip();
                var w = existingTopMip.width;
                var h = existingTopMip.height;
                if (GetTextureFromFile(pew, out var image, out var _))
                {
                    if (image.mipMaps[0].width != w || image.mipMaps[0].height != h)
                    {
                        MessageBox.Show("Cannot replace texture: dimensions must exactly match.");
                        return;
                    }

                    var oldBytes = Image.convertRawToARGB(Texture2D.GetTextureData(existingTopMip, pew.Pcc.Game), ref w, ref h, Image.getPixelFormatType(existingTexture.TextureFormat));

                    // transfer the alpha from the existing image to the new one
                    for (int i = 0; i < w * h; i++)
                    {
                        image.mipMaps[0].data[4 * i + 3] = oldBytes[4 * i + 3];
                    }

                    var props = textureExport.GetProperties();
                    existingTexture.Replace(image, props, isPackageStored: true);
                }
            }
        }

        public static void LazyNormImport(PackageEditorWindow pew)
        {
            if (GetSelectedItem(pew, "Texture2D", out var textureExport))
            {
                var existingTexture = new Texture2D(textureExport);
                var existingTopMip = existingTexture.GetTopMip();
                var w = existingTopMip.width;
                var h = existingTopMip.height;
                if (GetTextureFromFile(pew, out var image, out var _))
                {
                    if (image.mipMaps[0].origWidth / image.mipMaps[0].origHeight != w / h)
                    {
                        MessageBox.Show("Cannot replace texture: Aspect ratios must be the same.");
                        return;
                    }

                    // invert the green channel
                    for (int i = 0; i < w * h; i++)
                    {
                        image.mipMaps[0].data[4 * i + 1] = (byte)(255 - image.mipMaps[0].data[4 * i + 1]);
                    }

                    var props = textureExport.GetProperties();
                    existingTexture.Replace(image, props, isPackageStored: true);
                }
            }
        }

        public static void FixLE2LockerBug(PackageEditorWindow pew)
        {
            //TODO
            //if (GetSelectedMeshBinary(pew, out var meshExport, out var meshBin))
            //{
            //    meshBin.ClothingAssets = new int[meshBin.Materials.Length];
            //    meshExport.WriteBinary(meshBin);
            //}
        }

        public static void TexturesToPackageStored(PackageEditorWindow pew)
        {
            if (pew.Pcc == null)
            {
                return;
            }
            foreach (var textureExport in pew.Pcc.Exports.Where(x => x.ClassName == "Texture2D"))
            {
                var texture = new Texture2D(textureExport);
                if (!texture.GetTopMip().IsPackageStored)
                {
                    var img = texture.ToImage(LegendaryExplorerCore.Textures.Image.getPixelFormatType(texture.TextureFormat));
                    var props = textureExport.GetProperties();
                    texture.Replace(img, props, isPackageStored: true);
                }
            }
        }

        public static void SelectedTextureToTfc(PackageEditorWindow pew)
        {
            if (GetSelectedItem(pew, "Texture2D", out var textureExport))
            {
                var texture = new Texture2D(textureExport);
                if (texture.GetTopMip().IsPackageStored)
                {
                    string tfcName = GetTfcName(pew);
                    if (tfcName == null)
                    {
                        // we were not able to determine the tfc name
                        ShowError("unable to determine tfc name");
                        return;
                    }
                    var img = texture.ToImage(LegendaryExplorerCore.Textures.Image.getPixelFormatType(texture.TextureFormat));
                    var props = textureExport.GetProperties();
                    texture.Replace(img, props, forcedTFCName: tfcName);
                }
            }
        }

        public static void TexturesToTfc(PackageEditorWindow pew)
        {
            if (pew.Pcc == null)
            {
                return;
            }
            string tfcName = GetTfcName(pew);
            if (tfcName == null)
            {
                // we were not able to determine the tfc name
                ShowError("unable to determine tfc name");
                return;
            }
            foreach (var textureExport in pew.Pcc.Exports.Where(x => x.ClassName == "Texture2D"))
            {
                var texture = new Texture2D(textureExport);
                if (texture.GetTopMip().IsPackageStored)
                {
                    var img = texture.ToImage(LegendaryExplorerCore.Textures.Image.getPixelFormatType(texture.TextureFormat));
                    var props = textureExport.GetProperties();
                    texture.Replace(img, props, forcedTFCName: tfcName);
                }
            }
        }

        private static string GetTfcName(PackageEditorWindow pew)
        {
            string tfcName = null;
            var containingFolderInfo = Directory.GetParent(pew.Pcc.FilePath);
            if (Path.GetFileName(containingFolderInfo.FullName).StartsWith("CookedPC"))
            {
                //Check next level up.
                containingFolderInfo = containingFolderInfo.Parent;
                if (containingFolderInfo != null &&
                    Path.GetFileName(containingFolderInfo.FullName).StartsWith("DLC_"))
                {
                    var possibleDLCName = Path.GetFileName(containingFolderInfo.FullName);
                    if (!MEDirectories.OfficialDLC(pew.Pcc.Game).Contains(possibleDLCName))
                    {
                        tfcName = $"Textures_{possibleDLCName}";
                    }
                }
            }
            return tfcName;
        }

        public static void MakeLODs(PackageEditorWindow pew)
        {
            if (GetSelectedMeshBinary(pew, out var meshExport, out var meshBin))
            {
                meshBin = MeshHelper.UnMapMaterials(meshExport);
                // find the lowest LOD, duplicate it until
                var worstLod = meshBin.LODModels.Last();
                List<StaticLODModel> LODs = [.. meshBin.LODModels];
                while (LODs.Count < 3)
                {
                    LODs.Add(worstLod);
                }
                meshBin.LODModels = [.. LODs];
                meshExport.WriteBinary(meshBin);
                var lodInfo = MeshHelper.GetLodInfoForSkeletalMesh(meshBin, meshExport.Game);
                meshExport.WriteProperty(lodInfo);
            }
        }

        public static void RemoveLODs(PackageEditorWindow pew)
        {
            if (GetSelectedMeshBinary(pew, out var meshExport, out var meshBin))
            {
                var LOD0 = meshBin.LODModels[0];
                meshBin.LODModels = [LOD0];
                meshExport.WriteBinary(meshBin);
                var lodInfo = MeshHelper.GetLodInfoForSkeletalMesh(meshBin, meshExport.Game);
                meshExport.WriteProperty(lodInfo);
            }
        }

        public static void ExportSelectedToPsx(PackageEditorWindow pew)
        {
            var selectedEntryClass = pew.SelectedItem?.Entry?.ClassName;

            switch (selectedEntryClass)
            {
                case "SkeletalMesh":
                case "StaticMesh":
                    ExportToPsk(pew, pew.SelectedItem?.Entry);
                    return;
                case "AnimSet":
                case "BioDynamicAnimSet":
                case "AnimSequence":
                    AnimationImportExportHelper.ExportAnimationToFile(pew, null, pew.Pcc, pew.SelectedItem?.Entry as ExportEntry);
                    return;
                case "BioMorphFace":
                    BioMorphFaceToPskxAndPsa(pew);
                    return;
                case "MorphTargetSet":
                    ExportMorphTargetSetToPskxAndPsa(pew);
                    return;
                // TODO support BrushComponent, FracturedStaticMesh, etc. There are a few other mesh like objects it might be nice to be able to edit, but very low priority?
                default:
                    ShowError("You must open a pcc file and select a SkeletalMesh, StaticMesh, BioMorphFace, MorphTargetSet, AnimSet, or AnimSequence for this experiment");
                    return;
            }
        }

        /// <summary>
        /// Exports the selected skeletal or static mesh to PSK files: LOD0 plus every additional LOD as
        /// sibling files, and all material textures into a "_Textures" folder next to them. Skeletal meshes
        /// can choose plain PSK (official format) or PSKX (default); static meshes are PSKX-only.
        /// </summary>
        public static void ExportToPsk(WPFBase window, IEntry selectedEntry)
        {
            if (window.Pcc == null)
            {
                return;
            }
            // Same support matrix as the glTF exporter: every game except UDK, originals and remasters alike
            if (window.Pcc.Game == MEGame.UDK)
            {
                ShowError("The PSK exporter does not support UDK files;");
                return;
            }
            if (!FilterSelectedItem(selectedEntry, PskPsaHelper.PskExportTypes, out var export))
            {
                ShowError("You must select a SkeletalMesh or StaticMesh");
                return;
            }
            bool isSkeletal = export.IsA("SkeletalMesh");
            var d = new SaveFileDialog
            {
                // PSK is the official (outdated) format, usable by old tools like UDK; PSKX adds nonstandard
                // extensions only some tools read. Skeletal meshes can export either way; static meshes are
                // PSKX-only. PSKX first so it is the default choice.
                Filter = isSkeletal ? "PSKX|*.pskx|PSK|*.psk" : "PSKX|*.pskx",
                FileName = export.ObjectNameString
            };
            if (d.ShowDialog(window) != true)
            {
                return;
            }
            PskPsaHelper.ExportMeshToPskFiles(window, window.Pcc, export, d.FileName, true);
        }

        private static bool FilterSelectedItem(IEntry selectedItem, string[] expectedTypes, out ExportEntry entry)
        {
            entry = null;
            if (selectedItem == null)
            {
                return false;
            }

            foreach (var expectedType in expectedTypes)
            {
                if (selectedItem.IsA(expectedType))
                {
                    entry = (ExportEntry)selectedItem;
                    return entry != null;
                }
            }
            return false;
        }

        private static void BioMorphFaceToPskxAndPsa(PackageEditorWindow pew)
        {
            // get the selected bmf and ensure it has a base head mesh
            if (!GetSelectedItem(pew, "BioMorphFace", out var bmf) || bmf.GetProperty<ObjectProperty>("m_oBaseHead") == null)
            {
                ShowError("You must select a BioMorphFace with a base head mesh for this command to work");
                return;
            }

            var d = new SaveFileDialog { Filter = "PSKX|*.pskx", FileName = bmf.ObjectNameString };
            if (d.ShowDialog() == true)
            {
                var baseHeadMesh = SharedMethods.ResolveEntryToExport(pew.Pcc.GetEntry(bmf.GetProperty<ObjectProperty>("m_oBaseHead").Value), new PackageCache());
                var baseMeshBin = baseHeadMesh.GetBinaryData<SkeletalMesh>();
                var bmfBin = bmf.GetBinaryData<BioMorphFace>();

                void ExportLOD(int lod)
                {
                    var psk = PSK.CreateFromSkeletalMesh(baseMeshBin, lod, true);

                    for (var i = 0; i < psk.Points.Count && i < bmfBin.LODs[lod].Length; i++)
                    {
                        // modify each point in the psk with the points from the bmf
                        var bmfPoint = bmfBin.LODs[lod][i];
                        psk.Points[i] = bmfPoint with { Y = -bmfPoint.Y };
                    }

                    if (lod == 0)
                    {
                        psk.ToFile(d.FileName);
                    }
                    else
                    {
                        psk.ToFile($"{d.FileName[..^5]}_LOD{lod}.pskx");
                    }
                }

                // make most of the psk from the base head mesh
                for (int i = 0; i < baseMeshBin.LODModels.Length && i < bmfBin.LODs.Length; i++)
                {
                    ExportLOD(i);
                }

                // now, output the psa file and config file
                var config = new StringBuilder();
                config.AppendLine("[RemoveTracks]");
                var psa = new PSA
                {
                    Bones = [],
                    Infos = [],
                    Keys = []
                };

                var bmfSkeleton = bmf.GetProperty<ArrayProperty<StructProperty>>("m_aFinalSkeleton");

                // add the ref skeleton into the thing
                foreach (var bone in baseMeshBin.RefSkeleton)
                {
                    psa.Bones.Add(new PSABone
                    {
                        Name = bone.Name,
                        ParentIndex = bone.ParentIndex,
                    });
                }

                psa.Infos.Add(new PSAAnimInfo
                {
                    Name = "BioMorphFaceFinalSkeleton",
                    Group = "None",
                    TotalBones = baseMeshBin.RefSkeleton.Length,
                    KeyQuotum = baseMeshBin.RefSkeleton.Length, // this would be multiplied by the number of frames, but there is just one frame
                    TrackTime = 1,
                    AnimRate = 1,
                    FirstRawFrame = 0,
                    NumRawFrames = 1
                });

                for (int i = 0; i < baseMeshBin.RefSkeleton.Length; i++)
                {
                    var refBone = baseMeshBin.RefSkeleton[i];

                    // is this bone offset by this BMF?
                    var offset = bmfSkeleton.FirstOrDefault(x => x.GetProp<NameProperty>("nName").Value == refBone.Name);
                    var rotQuat = new Quaternion(0, 0, 0, 1);
                    var posVec = new Vector3(0, 0, 0);
                    if (offset != null)
                    {
                        var pos = offset.GetProp<StructProperty>("vPos");
                        posVec = new Vector3(pos.GetProp<FloatProperty>("X"), -pos.GetProp<FloatProperty>("Y"), pos.GetProp<FloatProperty>("Z"));
                        // do not output rotation when you import this one
                        config.AppendLine($"BioMorphFaceFinalSkeleton.{i}=rot");
                    }
                    else
                    {
                        // do not output anything when you import this one
                        config.AppendLine($"BioMorphFaceFinalSkeleton.{i}=all");
                    }

                    psa.Keys.Add(new PSAAnimKeys
                    {
                        Position = posVec,
                        Rotation = rotQuat,
                        Time = 30
                    });
                }

                psa.ToFile(Path.ChangeExtension(d.FileName, "psa"), false);

                // also output a config file next to this to tell it to skip rotations for every sequence and every bone, and skip everythig for bones that aren't part of the pose
                File.WriteAllText(Path.ChangeExtension(d.FileName, "config"), config.ToString());
            }
        }

        private static bool GetHeadmorphBaseHead(HeadMorph headmorph, MEGame game, out SkeletalMesh baseHeadMesh, out bool isFemaleMorph, out bool gameMismatch)
        {
            baseHeadMesh = null;
            isFemaleMorph = false;
            gameMismatch = false;
            // not supported, makes no sense
            if (game == MEGame.UDK || game == MEGame.LELauncher)
            {
                gameMismatch = true;
                return false;
            }

            // determine which game (1/2 [identical] or 3) and gender it is
            bool isGame3Morph;
            switch (headmorph.Lod0Vertices.Count)
            {
                case 2232:
                    // this is the ME1/2 HMF
                    isGame3Morph = false;
                    isFemaleMorph = true;
                    break;
                case 2294:
                    // this is the ME1/2 HMH
                    isGame3Morph = false;
                    isFemaleMorph = false;
                    break;
                case 2390:
                    // this is the ME3 HMF
                    isGame3Morph = true;
                    isFemaleMorph = true;
                    break;
                case 2392:
                    // this is the ME3 HMM
                    isGame3Morph = true;
                    isFemaleMorph = false;
                    break;
                default:
                    // unknown game and gender based on vert count
                    return false;
            }

            // if we don't have a specific game we are going for, find a suitable one
            if (game == MEGame.Unknown)
            {
                if (isGame3Morph)
                {
                    if (ME3TweaksBackups.GetGameBackupPath(MEGame.LE3) != null || LE3Directory.DefaultGamePath != null)
                    {
                        game = MEGame.LE3;
                    }
                    else if (ME3TweaksBackups.GetGameBackupPath(MEGame.ME3) != null || ME3Directory.DefaultGamePath != null)
                    {
                        game = MEGame.ME3;
                    }
                    else
                    {
                        // this is an ME3 morph, but neither OT3 or LE3 are intalled or have a backup
                        return false;
                    }
                }
                else
                {
                    // this is a ME1/2 morph; look for a source for the mesh going LE1, LE2, ME2, ME1 in that order
                    if (ME3TweaksBackups.GetGameBackupPath(MEGame.LE1) != null || LE1Directory.DefaultGamePath != null)
                    {
                        game = MEGame.LE1;
                    }
                    else if (ME3TweaksBackups.GetGameBackupPath(MEGame.LE2) != null || LE2Directory.DefaultGamePath != null)
                    {
                        game = MEGame.LE2;
                    }
                    else if (ME3TweaksBackups.GetGameBackupPath(MEGame.ME2) != null || ME2Directory.DefaultGamePath != null)
                    {
                        game = MEGame.ME2;
                    }
                    else if (ME3TweaksBackups.GetGameBackupPath(MEGame.ME1) != null || ME1Directory.DefaultGamePath != null)
                    {
                        game = MEGame.ME1;
                    }
                    else
                    {
                        // this is an ME1/2 morph, but neither OT1/2 or LE1/2 are intalled or have a backup
                        return false;
                    }
                }
            }

            // this will identify an ME3 morph going into ME1/2 or vice versa
            // this is almost certainly a mistake, and if it not, you can do the extra step of putting it in the right game then porting it over
            if (isGame3Morph ^ game.IsGame3())
            {
                gameMismatch = true;
                return false;
            }

            // the path to the file containing the mesh
            string packageFilePath = null;
            // the path to the mesh within the file (consistent in all games)
            string exportPath = isFemaleMorph ? "BIOG_HMF_HED_PROMorph_R.Custom.HMF_HED_PROCustom_MDL" : "BIOG_HMM_HED_PROMorph.Custom.HMM_HED_PROCustom_MDL";
            var basePath = ME3TweaksBackups.GetGameBackupPath(game) ?? MEDirectories.GetDefaultGamePath(game);
            switch (game)
            {
                case MEGame.ME1:
                    packageFilePath = Path.Combine(basePath, $"BioGame\\CookedPC\\Maps\\EntryMenu.SFM");
                    break;
                case MEGame.ME2:
                case MEGame.LE1:
                case MEGame.LE2:
                    // identical for LE1/2
                    packageFilePath = Path.Combine(basePath, $"BioGame\\{MEDirectories.CookedName(game)}\\BIOG_MORPH_FACE.pcc");
                    break;
                case MEGame.ME3:
                case MEGame.LE3:
                    // identical for ME3 and LE3
                    packageFilePath = Path.Combine(basePath, $"BioGame\\CookedPCConsole\\BioP_Char.pcc");
                    break;
            }

            // TODO unsafe partial load for performance?
            var proMorphFile = MEPackageHandler.OpenMEPackage(packageFilePath);
            baseHeadMesh = proMorphFile.FindExport(exportPath).GetBinaryData<SkeletalMesh>();
            return true;
        }

        public static void RonFileToPskx(PackageEditorWindow _)
        {
            // first, get the ron file imported
            if (GetHeadmorphFromFile(out var headmorph, out var _))
            {
                if (!GetHeadmorphBaseHead(headmorph, MEGame.Unknown, out var baseHeadMesh, out var _, out var _))
                {
                    // TODO check if there is a head in the accessory meshes from AMM LE3?
                    ShowError("unable to find base head; please convert to BioMorphFace and apply the base head then export that instead");
                    return;
                }

                var psk = PSK.CreateFromSkeletalMesh(baseHeadMesh, IncludeUnofficialExtensions: true);

                // update the vertex positions:
                for (int i = 0; i < headmorph.Lod0Vertices.Count; i++)
                {
                    psk.Points[i] = headmorph.Lod0Vertices[i] with { Y = -headmorph.Lod0Vertices[i].Y };
                }

                // get an output for this file
                var d = new SaveFileDialog { Filter = "PSKX|*.pskx" };
                if (d.ShowDialog() != true)
                {
                    return;
                }

                psk.ToFile(d.FileName);

                // now, output the bone offsets as a psa file
                var config = new StringBuilder();
                config.AppendLine("[RemoveTracks]");
                var psa = new PSA
                {
                    Bones = [],
                    Infos = [],
                    Keys = []
                };

                // add the ref skeleton into the thing
                foreach (var bone in baseHeadMesh.RefSkeleton)
                {
                    psa.Bones.Add(new PSABone
                    {
                        Name = bone.Name,
                        ParentIndex = bone.ParentIndex,
                    });
                }

                psa.Infos.Add(new PSAAnimInfo
                {
                    Name = "BoneOffsets",
                    Group = "None",
                    TotalBones = baseHeadMesh.RefSkeleton.Length,
                    KeyQuotum = baseHeadMesh.RefSkeleton.Length, // this would be multiplied by the number of frames, but there is just one frame
                    TrackTime = 1,
                    AnimRate = 1,
                    FirstRawFrame = 0,
                    NumRawFrames = 1
                });

                for (int i = 0; i < baseHeadMesh.RefSkeleton.Length; i++)
                {
                    var refBone = baseHeadMesh.RefSkeleton[i];

                    // is this bone offset by this headmorph
                    var rotQuat = new Quaternion(0, 0, 0, 1);
                    var posVec = new Vector3(0, 0, 0);
                    if (headmorph.OffsetBones.TryGetValue(refBone.Name, out var offset))
                    {
                        // do not output rotation when you import this one
                        config.AppendLine($"BoneOffsets.{i}=rot");
                        posVec = offset with { Y = -offset.Y };
                    }
                    else
                    {
                        // do not output anything when you import this one
                        config.AppendLine($"BoneOffsets.{i}=all");
                    }

                    psa.Keys.Add(new PSAAnimKeys
                    {
                        Position = posVec,
                        Rotation = rotQuat,
                        Time = 30
                    });
                }

                psa.ToFile(Path.ChangeExtension(d.FileName, "psa"), false);

                // also output a config file next to this to tell it to skip rotations for every sequence and every bone, and skip everythig for bones that aren't part of the pose
                File.WriteAllText(Path.ChangeExtension(d.FileName, "config"), config.ToString());
            }
        }

        public static void MakeCustomMorphTargetSet(PackageEditorWindow pew)
        {
            if (pew.SelectedItem == null || pew.SelectedItem.Entry == null || pew.Pcc == null) { return; }

            if (!(pew.SelectedItem.Entry.ClassName == "MorphTargetSet" || pew.SelectedItem.Entry.ClassName == "SkeletalMesh"))
            {
                ShowError("Selected item is not a MorphTargetSet or SkeletalMesh");
                return;
            }

            var SelectedExport = (ExportEntry)pew.SelectedItem.Entry;
            ExportEntry morphTargetSet = null;
            ExportEntry headMesh;

            if (SelectedExport.ClassName == "MorphTargetSet")
            {
                morphTargetSet = SelectedExport;
                headMesh = (ExportEntry)morphTargetSet.GetProperty<ObjectProperty>("BaseSkelMesh").ResolveToEntry(pew.Pcc);
            }
            else
            {
                headMesh = SelectedExport;
            }

            EnsureParentClassExists(pew);
            var newClass = CreateCustomMorphTargetSet(pew, morphTargetSet, headMesh);
            pew.GoToNumber(newClass.UIndex);
        }

        private static ExportEntry CreateCustomMorphTargetSet(PackageEditorWindow pew, ExportEntry morphTargetSet, ExportEntry headMesh)
        {
            var sb = new StringBuilder();

            var className = morphTargetSet == null ? headMesh.ObjectName : morphTargetSet.ObjectName;

            sb.AppendLine($"Class {className} extends CustomMorphTargetSet config(game);");
            sb.AppendLine("defaultproperties {");
            sb.AppendLine(HandleSkeletalMesh(pew, headMesh));
            if (morphTargetSet != null)
            {
                sb.AppendLine(HandleVanillaMorphTargetSet(pew, morphTargetSet));
            }
            sb.AppendLine("}");

            return MakeNewClass(pew, null, sb.ToString(), className);
        }

        private static string HandleVanillaMorphTargetSet(PackageEditorWindow pew, ExportEntry morphTargetSet)
        {
            var sb = new StringBuilder();

            var targets = morphTargetSet.GetProperty<ArrayProperty<ObjectProperty>>("Targets");

            sb.AppendLine("\tBaseMorphTargets = (");
            for (int k = 0; k < targets.Count; k++)
            {
                var target = targets[k];
                var expEntryTarget = (ExportEntry)target.ResolveToEntry(pew.Pcc);
                // get the binary data from the export
                var targetBinary = expEntryTarget.GetBinaryData<MorphTarget>();

                // add the bone offsets from this target
                sb.AppendLine($"\t\t{{TargetName = '{expEntryTarget.ObjectNameString}',");

                sb.Append("\t\t\tBoneOffsets=(");
                for (int i = 0; i < targetBinary.BoneOffsets.Length; i++)
                {
                    var boneOffset = targetBinary.BoneOffsets[i];
                    sb.Append($"{{Bone = '{boneOffset.Bone}',Offset = {{X = {boneOffset.Offset.X:F8}, Y = {boneOffset.Offset.Y:F8}, Z = {boneOffset.Offset.Z:F8}}}}}{(i < targetBinary.BoneOffsets.Length - 1 ? "," : "")}");
                }
                sb.AppendLine("),");

                sb.Append("\t\t\tLodModels = (");
                for (int i = 0; i < targetBinary.MorphLODModels.Length; i++)
                {
                    var lodModel = targetBinary.MorphLODModels[i];
                    sb.Append($"{{NumBaseMeshVertices={lodModel.NumBaseMeshVerts},vertices = (");

                    for (int j = 0; j < lodModel.Vertices.Length; j++)
                    {
                        var vert = lodModel.Vertices[j];
                        sb.Append($"{{sourceIndex = {vert.SourceIdx},PositionDelta = {{X = {vert.PositionDelta.X:F8}, Y = {vert.PositionDelta.Y:F8}, Z = {vert.PositionDelta.Z:F8}}}}}{(j < lodModel.Vertices.Length - 1 ? "," : "")}");
                    }
                    sb.Append($")}}{(i < targetBinary.MorphLODModels.Length - 1 ? "," : "")}");
                }
                sb.Append(")");

                sb.AppendLine().AppendLine($"\t\t}}{(k < targets.Count - 1 ? "," : "")}");
            }

            // close targets
            sb.AppendLine("\t)");

            return sb.ToString();
        }

        private static ExportEntry GetOrCreatePackageFolder(PackageEditorWindow pew, string packageName)
        {
            var folder = pew.Pcc.FindExport(packageName);

            if (folder == null)
            {
                IEntry packageClass = pew.Pcc.GetEntryOrAddImport("Core.Package", "Class", "Core");
                folder = new ExportEntry(pew.Pcc, 0, packageName)
                {
                    Class = packageClass
                };
                pew.Pcc.AddExport(folder);
                folder = pew.Pcc.FindExport(packageName);
            }

            return folder;
        }

        private static ExportEntry CreateBioMorphFace(PackageEditorWindow pew, string objectName)
        {
            IEntry BioMorphFaceClass = pew.Pcc.GetEntryOrAddImport("SFXGame.BioMorphFace", "Class", "Core");
            var morphFace = new ExportEntry(pew.Pcc, 0, objectName)
            {
                Class = BioMorphFaceClass
            };
            pew.Pcc.AddExport(morphFace);
            morphFace = pew.Pcc.FindExport(objectName);

            return morphFace;
        }

        private static ExportEntry EnsureParentClassExists(PackageEditorWindow pew)
        {
            const string ParentClassText = @"Class CustomMorphTargetSet
    config(game);

// Types
struct BoneOffset 
{
    var Name Bone;
    var Vector Offset;
};
struct CustomMorphTarget 
{
    struct VertexOffset 
    {
        var int sourceIndex;
        var Vector PositionDelta;
    };
    struct LodModel 
    {
        var int NumBaseMeshVertices;
        var array<VertexOffset> vertices;
        
        structdefaultproperties
        {
            vertices = ()
        }
    };
    var array<BoneOffset> BoneOffsets;
    var array<LodModel> LodModels;
    var Name TargetName;
    
    structdefaultproperties
    {
        BoneOffsets = ()
        LodModels = ()
    }
};
struct MeshVertices 
{
    var array<Vector> vertices;
    
    structdefaultproperties
    {
        vertices = ()
    }
};

// Variables
var array<CustomMorphTarget> BaseMorphTargets;
var config array<CustomMorphTarget> CustomMorphTargets;
var array<BoneOffset> OriginalMeshBoneOffsets;
var array<MeshVertices> OriginalMeshLodModels;

//class default properties can be edited in the Properties tab for the class's Default__ object.
defaultproperties
{
}";
            const string ParentClassPackage = "MeshTools";
            const string ParentClassName = "CustomMorphTargetSet";

            var parentClass = pew.Pcc.FindExport($"{ParentClassPackage}.{ParentClassName}");

            if (parentClass != null)
            {
                return parentClass;
            }

            var parentFolder = GetOrCreatePackageFolder(pew, ParentClassPackage);

            return MakeNewClass(pew, parentFolder, ParentClassText, ParentClassName);
        }

        private static ExportEntry MakeNewClass(PackageEditorWindow pew, IEntry parent, string classText, string className)
        {
            var usop = new UnrealScriptOptionsPackage();
            var fileLib = new FileLib(pew.Pcc);
            if (!fileLib.Initialize(usop))
            {
                var dlg = new ListDialog(fileLib.InitializationLog.AllErrors.Select(msg => msg.ToString()), "Script Error", "Could not build script database for this file!", pew);
                dlg.Show();
                throw new Exception("fileLib failed to initialize");
            }
            (_, MessageLog log) = UnrealScriptCompiler.CompileClass(pew.Pcc, classText, fileLib, usop, parent: parent);
            if (log.HasErrors)
            {
                var dlg = new ListDialog(log.AllErrors.Select(msg => msg.ToString()), "Script Error", "Could not create class!", pew);
                dlg.Show();
                throw new Exception("class failed to compile");
            }

            string fullPath = parent is null ? className : $"{parent.InstancedFullPath}.{className}";
            return (ExportEntry)pew.Pcc.FindEntry(fullPath);
        }

        private static string HandleSkeletalMesh(PackageEditorWindow pew, ExportEntry headMesh)
        {
            var meshBinary = headMesh.GetBinaryData<SkeletalMesh>();
            var morphHeadBinary = new LegendaryExplorerCore.Unreal.BinaryConverters.BioMorphFace();
            var morphHeadProps = new PropertyCollection();
            var morphHeadSkeleton = new ArrayProperty<StructProperty>("m_aFinalSkeleton");

            morphHeadProps.Add(new ObjectProperty(headMesh, "m_oBaseHead"));

            var MorphHeadExcludeBones = new List<string> { "God", "Root", "LowerBack", "Chest", "Chest1", "Chest2", "Neck", "Neck1", "Head", };
            // m_aFinalSkeleton, m_oBaseHead

            var sb = new StringBuilder();

            // add the original mesh bone offsets (ref skeleton)
            sb.AppendLine("\tOriginalMeshBoneOffsets = (");
            for (int i = 0; i < meshBinary.RefSkeleton.Length; i++)
            {
                var refBone = meshBinary.RefSkeleton[i];
                sb.AppendLine($"\t\t{{Bone = '{refBone.Name}',Offset = {{X = {refBone.Position.X:F8}, Y = {refBone.Position.Y:F8}, Z = {refBone.Position.Z:F8}}}}}{(i < meshBinary.RefSkeleton.Length - 1 ? "," : "")}");

                if (!MorphHeadExcludeBones.Contains(refBone.Name))
                {
                    morphHeadSkeleton.Add(new StructProperty("OffsetBonePos",
                        false,
                        new NameProperty(refBone.Name, "nName"),
                        new StructProperty("Vector", true,
                            new FloatProperty(refBone.Position.X, "X"),
                            new FloatProperty(refBone.Position.Y, "Y"),
                            new FloatProperty(refBone.Position.Z, "Z")
                            )
                        { Name = "vPos" }));
                }
            }
            sb.AppendLine("\t)");

            morphHeadProps.Add(morphHeadSkeleton);

            // add the original mesh vertices
            sb.AppendLine("\tOriginalMeshLodModels = (");
            morphHeadBinary.LODs = new System.Numerics.Vector3[meshBinary.LODModels.Length][];
            for (int i = 0; i < meshBinary.LODModels.Length; i++)
            {
                var lodModel = meshBinary.LODModels[i];
                morphHeadBinary.LODs[i] = new System.Numerics.Vector3[lodModel.VertexBufferGPUSkin.VertexData.Length];
                var morphLod = morphHeadBinary.LODs[i];

                sb.Append("\t\t{vertices = (");
                for (int j = 0; j < lodModel.VertexBufferGPUSkin.VertexData.Length; j++)
                {
                    var vert = lodModel.VertexBufferGPUSkin.VertexData[j];
                    sb.Append($"{{X = {vert.Position.X:F8},Y = {vert.Position.Y:F8}, Z = {vert.Position.Z:F8}}}{(j < lodModel.VertexBufferGPUSkin.VertexData.Length - 1 ? "," : "")}");
                    morphLod[j] = new System.Numerics.Vector3(vert.Position.X, vert.Position.Y, vert.Position.Z);
                }
                sb.AppendLine($")}}{(i < meshBinary.LODModels.Length - 1 ? "," : "")}");
            }
            sb.AppendLine("\t)");

            var morphHead = CreateBioMorphFace(pew, headMesh.ObjectName + "_MorphHead");

            morphHead.WritePropertiesAndBinary(morphHeadProps, morphHeadBinary);

            return sb.ToString();
        }

        private static bool GetSelectedMeshBinary(PackageEditorWindow pew, out ExportEntry meshExport, out SkeletalMesh binary)
        {
            meshExport = null;
            binary = null;

            if (pew.SelectedItem == null || pew.SelectedItem.Entry == null || pew.Pcc == null) { return false; }

            if (pew.SelectedItem.Entry.ClassName != "SkeletalMesh")
            {
                ShowError("Selected item is not a SkeletalMesh");
                return false;
            }

            meshExport = (ExportEntry)pew.SelectedItem.Entry;
            binary = meshExport.GetBinaryData<SkeletalMesh>();

            return true;
        }

        public static void GetMeshMaterials(PackageEditorWindow pew)
        {
            List<string> mats = [];
            // get the export and binary of the Skeletal Mesh that is currently selected, if any
            if (GetSelectedMeshBinary(pew, out _, out var meshBinary))
            {

                foreach (var uIndex in meshBinary.Materials)
                {
                    var entry = pew.Pcc.GetEntry(uIndex);
                    mats.Add($"\"{entry.MemoryFullPath}\"");
                }

                var result = string.Join(",", mats);
                Clipboard.SetText(result);
            }
        }

        public static void MakeHeterochromiaMesh(PackageEditorWindow pew)
        {
            // get the export and binary of the Skeletal Mesh that is currently selected, if any
            if (GetSelectedMeshBinary(pew, out var headMesh, out var meshBinary))
            {
                // ask the user to pick which material is the eye material
                var chosenMaterialIndex = ChooseMaterial(pew, meshBinary, "Which material is the eye material?");
                if (chosenMaterialIndex == -1)
                {
                    return;
                }
                // add a new material slot to split the right eye into
                SetNumMaterialSlots(meshBinary, meshBinary.Materials.Length + 1);
                var newMaterialIndex = meshBinary.Materials.Length + 1;

                // from there, find the section we need to modify
                foreach (var lod in meshBinary.LODModels)
                {
                    SplitMaterial(lod, chosenMaterialIndex, newMaterialIndex, IsRightEyeTriangle);
                }

                headMesh.WriteBinary(meshBinary);
            }
        }

        private static void SplitMaterial(StaticLODModel lod, int originalMaterialIndex, int newMaterialIndex, Func<StaticLODModel, int, bool> isTriangleNewMaterial)
        {
            SkelMeshSection targetSection = null;
            int targetSectionIndex = -1;
            for (int i = 0; i < lod.Sections.Length; i++)
            {
                var section = lod.Sections[i];
                if (section.MaterialIndex == originalMaterialIndex)
                {
                    targetSectionIndex = i;
                    targetSection = section;
                    break;
                }
            }

            if (targetSection == null)
            {
                return;
            }

            var newSections = new List<SkelMeshSection>();

            for (int i = 0; i < targetSectionIndex; i++)
            {
                newSections.Add(lod.Sections[i]);
            }

            bool isNewMaterial = isTriangleNewMaterial(lod, (int)targetSection.BaseIndex);
            int currentTriangleCount = 0;
            int currentBaseIndex = (int)targetSection.BaseIndex;
            for (int i = (int)targetSection.BaseIndex; i < (int)targetSection.BaseIndex + targetSection.NumTriangles * 3; i += 3)
            {
                if (isTriangleNewMaterial(lod, i) == isNewMaterial)
                {
                    currentTriangleCount++;
                    continue;
                }

                newSections.Add(new SkelMeshSection()
                {
                    BaseIndex = (uint)currentBaseIndex,
                    ChunkIndex = targetSection.ChunkIndex,
                    MaterialIndex = (ushort)(isNewMaterial ? newMaterialIndex : originalMaterialIndex),
                    NumTriangles = currentTriangleCount,
                    TriangleSorting = targetSection.TriangleSorting
                });

                isNewMaterial = !isNewMaterial;
                currentBaseIndex = i;
                currentTriangleCount = 1;
            }

            newSections.Add(new SkelMeshSection()
            {
                BaseIndex = (uint)currentBaseIndex,
                ChunkIndex = targetSection.ChunkIndex,
                MaterialIndex = (ushort)(isNewMaterial ? newMaterialIndex : originalMaterialIndex),
                NumTriangles = currentTriangleCount,
                TriangleSorting = targetSection.TriangleSorting
            });

            for (int i = targetSectionIndex + 1; i < lod.Sections.Length; i++)
            {
                newSections.Add(lod.Sections[i]);
            }

            lod.Sections = [.. newSections];
        }

        private static (int, int, int) GetTriangle(StaticLODModel lod, int triangleIndex)
        {
            return (lod.IndexBuffer[triangleIndex], lod.IndexBuffer[triangleIndex + 1], lod.IndexBuffer[triangleIndex + 2]);
        }

        private static GPUSkinVertex GetVertex(StaticLODModel lod, int vertIndex)
        {
            return lod.VertexBufferGPUSkin.VertexData[vertIndex];
        }

        private static bool IsRightEyeTriangle(StaticLODModel lod, int triangleIndex)
        {
            var (v1, v2, v3) = GetTriangle(lod, triangleIndex);

            var numRightVerts = 0;
            if (IsRightEyeVertex(lod, v1))
            {
                numRightVerts++;
            }
            if (IsRightEyeVertex(lod, v2))
            {
                numRightVerts++;
            }
            if (IsRightEyeVertex(lod, v3))
            {
                numRightVerts++;
            }
            // if any of the three vertices is on the right side of the mesh, count this triangle as being on the right side
            return numRightVerts >= 1;
        }

        private static bool IsRightEyeVertex(StaticLODModel lod, int vertIndex)
        {
            // consider values very close to 0 as being 0 to avoid triangles that just barely cross onto the right side as being on the right side
            return GetVertex(lod, vertIndex).Position.Y > 0.0001;
        }

        private static int ChooseMaterial(PackageEditorWindow pew, SkeletalMesh meshBinary, string prompt)
        {
            var materialChoices = meshBinary.Materials.Select<int, IEntry>(x => x switch
            {
                < 0 => pew.Pcc.GetImport(x),
                0 => null,
                > 0 => pew.Pcc.GetUExport(x)
            }).ToList();

            var mat = EntrySelector.GetEntry<IEntry>(pew, pew.Pcc, prompt,
                    exp => materialChoices.Contains(exp));

            if (mat == null)
            {
                return -1;
            }
            return materialChoices.IndexOf(mat);
        }

        private static ExportEntry ChooseSkeletalMesh(PackageEditorWindow pew, string prompt)
        {
            if (EntrySelector.GetEntry<ExportEntry>(pew, pew.Pcc, prompt, exp => exp.ClassName == "SkeletalMesh") is ExportEntry meshExport)
            {
                return meshExport;
            }
            return null;
        }

        private static ExportEntry ChooseTexture(PackageEditorWindow pew, string prompt)
        {
            if (EntrySelector.GetEntry<ExportEntry>(pew, pew.Pcc, prompt, exp => exp.ClassName == "Texture2D") is ExportEntry textureExport)
            {
                return textureExport;
            }
            return null;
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

        private static void ShowError(string errMsg)
        {
            MessageBox.Show(errMsg, "Warning", MessageBoxButton.OK);
        }

        public static void BioMorphFaceToUniqueSkeletalMesh(PackageEditorWindow pew)
        {
            // make sure something is selected, a package is open ,and the right thing is selected
            if (!GetSelectedItem(pew, "BioMorphFace", out var bmf) || bmf.GetProperty<ObjectProperty>("m_oBaseHead") == null)
            {
                ShowError("You must select a BioMorphFace with a base head mesh for this command to work");
                return;
            }

            var baseHeadMesh = pew.Pcc.GetEntry(bmf.GetProperty<ObjectProperty>("m_oBaseHead").Value) as ExportEntry;

            // clone the base head tree
            var newHeadEntry = EntryCloner.CloneTree(baseHeadMesh, false);
            newHeadEntry.Parent = bmf.Parent;
            newHeadEntry.ObjectNameString = $"{bmf.ObjectNameString}_MDL";

            var newHeadBinary = newHeadEntry.GetBinaryData<SkeletalMesh>();

            // create new materials
            for (int i = 0; i < newHeadBinary.Materials.Length; i++)
            {
                var oldMatIndex = newHeadBinary.Materials[i];
                var newMat = ExportCreator.CreateExport(pew.Pcc, $"{bmf.ObjectNameString}_MAT_1{NumToLetter(i)}", "MaterialInstanceConstant", bmf.Parent, null, false);
                newMat.WriteProperty(new ObjectProperty(pew.Pcc.GetEntry(oldMatIndex), "Parent"));
                newHeadBinary.Materials[i] = newMat.UIndex;
                // copy the relevant material configs from the thing
                if (pew.Pcc.GetEntry(bmf.GetProperty<ObjectProperty>("m_oMaterialOverrides").Value) is ExportEntry bmo)
                {
                    BmoToMic(bmo, newMat);
                }
            }

            // next, copy the vertices from the bioMorphFace binary to the mesh binary
            var bmfBinary = bmf.GetBinaryData<BioMorphFace>();

            for (int lodIndex = 0; lodIndex < bmfBinary.LODs.Length && lodIndex < newHeadBinary.LODModels.Length; lodIndex++)
            {
                var lod = bmfBinary.LODs[lodIndex];
                var meshData = newHeadBinary.LODModels[lodIndex];

                if (pew.Pcc.Game == MEGame.ME1)
                {
                    for (int i = 0; i < lod.Length && i < meshData.ME1VertexBufferGPUSkin.Length; i++)
                    {
                        var bmfVert = lod[i];

                        meshData.ME1VertexBufferGPUSkin[i].Position.X = bmfVert.X;
                        meshData.ME1VertexBufferGPUSkin[i].Position.Y = bmfVert.Y;
                        meshData.ME1VertexBufferGPUSkin[i].Position.Z = bmfVert.Z;
                    }
                }
                else
                {
                    for (int i = 0; i < lod.Length && i < meshData.VertexBufferGPUSkin.VertexData.Length; i++)
                    {
                        var bmfVert = lod[i];

                        meshData.VertexBufferGPUSkin.VertexData[i].Position.X = bmfVert.X;
                        meshData.VertexBufferGPUSkin.VertexData[i].Position.Y = bmfVert.Y;
                        meshData.VertexBufferGPUSkin.VertexData[i].Position.Z = bmfVert.Z;
                    }
                }
            }

            newHeadEntry.WriteBinary(newHeadBinary);

            // make a new BioMorphFace with the same material overrides and skeleton adjstments, but remove the binary data with the vertex positions
            // so you can use this with an edited mesh and it won't deform it
            var newBmf = EntryCloner.CloneTree(bmf);
            var newBmfBinary = newBmf.GetBinaryData<BioMorphFace>();
            newBmfBinary.LODs = [];
            newBmf.WriteBinary(newBmfBinary);
            newBmf.RemoveProperty("m_aMorphFeatures");
            newBmf.WriteProperty(new ObjectProperty(newHeadEntry, "m_oBaseHead"));
        }

        private static char NumToLetter(int input)
        {
            return (char)('a' + (char)input);
        }

        private static void BmoToMic(ExportEntry source, ExportEntry targetExport)
        {
            var parentMat = SharedMethods.ResolveEntryToExport(targetExport.FileRef.GetEntry(targetExport.GetProperty<ObjectProperty>("Parent").Value), new PackageCache());

            ArrayProperty<StructProperty>? parentTextures = parentMat?.GetProperty<ArrayProperty<StructProperty>>("TextureParameterValues");

            ArrayProperty<StructProperty> sourceTextures = source.GetProperty<ArrayProperty<StructProperty>>("m_aTextureOverrides");
            ArrayProperty<StructProperty> sourceVectors = source.GetProperty<ArrayProperty<StructProperty>>("m_aColorOverrides");
            ArrayProperty<StructProperty> sourceScalars = source.GetProperty<ArrayProperty<StructProperty>>("m_aScalarOverrides");

            ArrayProperty<StructProperty> targetTextures = new("TextureParameterValues");
            ArrayProperty<StructProperty> targetVectors = new("VectorParameterValues");
            ArrayProperty<StructProperty> targetScalars = new("ScalarParameterValues");

            if (sourceTextures != null)
            {
                foreach (StructProperty sourceTex in sourceTextures)
                {
                    var sourceParamName = sourceTex.GetProp<NameProperty>("nName").Value;
                    // make sure the texture exists on the base material so LEX is happier displaying it
                    if (parentTextures == null || parentTextures.Any(x => x.GetProp<NameProperty>("ParameterName").Value == sourceParamName))
                    {
                        PropertyCollection props =
                        [
                            new NameProperty(sourceParamName, "ParameterName"),
                            new ObjectProperty(sourceTex.GetProp<ObjectProperty>("m_pTexture").Value, "ParameterValue"),
                        ];
                        targetTextures.Add(new StructProperty("TextureParameterValue", props));
                    }
                }
            }

            if (sourceVectors != null)
            {
                foreach (StructProperty sourceVect in sourceVectors)
                {

                    PropertyCollection color =
                    [
                        sourceVect.GetProp<StructProperty>("cValue").GetProp<FloatProperty>("R"),
                        sourceVect.GetProp<StructProperty>("cValue").GetProp<FloatProperty>("G"),
                        sourceVect.GetProp<StructProperty>("cValue").GetProp<FloatProperty>("B"),
                        sourceVect.GetProp<StructProperty>("cValue").GetProp<FloatProperty>("A"),
                    ];
                    StructProperty ParameterValue = new("LinearColor", color, "ParameterValue", true);
                    PropertyCollection props =
                    [
                        ParameterValue,
                        new NameProperty(sourceVect.GetProp<NameProperty>("nName").Value, "ParameterName"),
                    ];
                    targetVectors.Add(new StructProperty("VectorParameterValue", props));
                }
            }

            if (sourceScalars != null)
            {
                foreach (StructProperty sourceScal in sourceScalars)
                {
                    PropertyCollection props =
                    [
                        new NameProperty(sourceScal.GetProp<NameProperty>("nName").Value, "ParameterName"),
                        new FloatProperty(sourceScal.GetProp<FloatProperty>("sValue").Value, "ParameterValue"),
                    ];
                    targetScalars.Add(new StructProperty("ScalarParameterValue", props));
                }
            }

            if (sourceTextures != null) { targetExport.WriteProperty(targetTextures); }
            if (sourceVectors != null) { targetExport.WriteProperty(targetVectors); }
            if (sourceScalars != null) { targetExport.WriteProperty(targetScalars); }
        }

        public static void CalculateNormalMapBlueChannel(PackageEditorWindow pew)
        {
            if (!GetSelectedItem(pew, "Texture2D", out var texExport))
            {
                ShowError("you must select a Texture2D export for this experiment");
                return;
            }

            var tex = new Texture2D(texExport);
            Image<Rgba32> normalMapImage = ToIsImage(tex);

            for (var i = 0; i < normalMapImage.Width; i++)
            {
                for (var j = 0; j < normalMapImage.Height; j++)
                {
                    var pix = normalMapImage[i, j];

                    var x = pix.R / 127.5f - 1;
                    var y = pix.G / 127.5f - 1;
                    var z = Math.Sqrt(1 - (x * x + y * y));

                    normalMapImage[i, j] = new Rgba32(pix.R, pix.G, (byte)((z + 1) * 127.5), pix.A);
                }
            }

            ReplaceTexture(texExport, normalMapImage);
        }

        public static void InvertGreenChannel(PackageEditorWindow pew)
        {
            if (!GetSelectedItem(pew, "Texture2D", out var texExport))
            {
                ShowError("you must select a Texture2D export for this experiment");
                return;
            }

            var tex = new Texture2D(texExport);
            Image<Rgba32> normalMapImage = ToIsImage(tex);

            for (var i = 0; i < normalMapImage.Width; i++)
            {
                for (var j = 0; j < normalMapImage.Height; j++)
                {
                    var pix = normalMapImage[i, j];

                    normalMapImage[i, j] = new Rgba32(pix.R, (byte)(255 - pix.G), pix.B, pix.A);
                }
            }

            ReplaceTexture(texExport, normalMapImage);
        }

        public static void RemoveTransparency(PackageEditorWindow pew)
        {
            if (!GetSelectedItem(pew, "Texture2D", out var texExport))
            {
                ShowError("you must select a Texture2D export for this experiment");
                return;
            }

            var tex = new Texture2D(texExport);
            Image<Rgba32> normalMapImage = ToIsImage(tex);

            for (var i = 0; i < normalMapImage.Width; i++)
            {
                for (var j = 0; j < normalMapImage.Height; j++)
                {
                    var pix = normalMapImage[i, j];

                    normalMapImage[i, j] = new Rgba32(pix.R, pix.G, pix.B, (byte)255);
                }
            }

            ReplaceTexture(texExport, normalMapImage);
        }

        public static void MakeTransparent(PackageEditorWindow pew)
        {
            if (!GetSelectedItem(pew, "Texture2D", out var texExport))
            {
                ShowError("you must select a Texture2D export for this experiment");
                return;
            }

            var tex = new Texture2D(texExport);
            Image<Rgba32> normalMapImage = ToIsImage(tex);

            for (var i = 0; i < normalMapImage.Width; i++)
            {
                for (var j = 0; j < normalMapImage.Height; j++)
                {
                    var pix = normalMapImage[i, j];

                    normalMapImage[i, j] = new Rgba32(pix.R, pix.G, pix.B, (byte)0);
                }
            }

            ReplaceTexture(texExport, normalMapImage);
        }

        public static void FixMisallignedSkeleton(PackageEditorWindow pew)
        {
            // pick two meshes
            var sourceMesh = ChooseSkeletalMesh(pew, "Choose source mesh to copy bone position from");
            if (sourceMesh != null)
            {
                var targetMesh = ChooseSkeletalMesh(pew, "Choose Target mesh to copy skeleton positions to.");

                if (targetMesh != null && sourceMesh != targetMesh)
                {
                    var sourceBin = sourceMesh.GetBinaryData<SkeletalMesh>();
                    var targetBin = targetMesh.GetBinaryData<SkeletalMesh>();

                    var bonesToTouch = new string[] { "God", "Root", "LowerBack", "Chest", "Chest1", "Chest2" };
                    foreach (var bone in sourceBin.RefSkeleton)
                    {
                        if (!bonesToTouch.Contains(bone.Name.ToString()))
                        {
                            continue;
                        }

                        var targetIndex = targetBin.RefSkeleton.FindIndex(X => X.Name == bone.Name);
                        if (targetIndex == -1)
                        {
                            continue;
                        }

                        targetBin.RefSkeleton[targetIndex].Position = bone.Position;
                        targetBin.RefSkeleton[targetIndex].Orientation = bone.Orientation;
                    }

                    targetMesh.WriteBinary(targetBin);
                }
            }
        }

        // seems promising, but needs more work
        public static void SmoothMeshSeams(PackageEditorWindow pew)
        {
            // pick two meshes
            var sourceMesh = ChooseSkeletalMesh(pew, "Choose source mesh (usually a head mesh) which will not be modified in this operation, just used as the source for vertex normals");
            if (sourceMesh != null)
            {
                var targetMesh = ChooseSkeletalMesh(pew, "Choose Target mesh (usually a body with a neck seam or a hair mesh that needs to be seamless with the scalp) which will have its vertex normals updated to match those on the source mesh as part of the operation.");

                if (targetMesh != null && sourceMesh != targetMesh)
                {
                    var sourceBin = sourceMesh.GetBinaryData<SkeletalMesh>();
                    var targetBin = targetMesh.GetBinaryData<SkeletalMesh>();

                    var sourceNormalMapExport = ChooseTexture(pew, "choose the normal map of the source mesh");
                    SixLabors.ImageSharp.Image<Rgba32> sourceNormalMapImage = null;
                    if (sourceNormalMapExport != null)
                    {
                        sourceNormalMapImage = ToIsImage(new Texture2D(sourceNormalMapExport));
                    }
                    var targetNormalMapExport = ChooseTexture(pew, "choose the normal map of the target mesh");
                    SixLabors.ImageSharp.Image<Rgba32> targetNormalMapImage = null;
                    if (targetNormalMapExport != null)
                    {
                        targetNormalMapImage = ToIsImage(new Texture2D(targetNormalMapExport));
                    }

                    var sourceVerts = new List<(int vertIndex, GPUSkinVertex vert)>();
                    var targetVerts = new List<(int vertIndex, GPUSkinVertex vert)>();

                    for (var i = 0; i < sourceBin.LODModels[0].VertexBufferGPUSkin.VertexData.Length; i++)
                    {
                        sourceVerts.Add((i, sourceBin.LODModels[0].VertexBufferGPUSkin.VertexData[i]));
                    }

                    for (var i = 0; i < targetBin.LODModels[0].VertexBufferGPUSkin.VertexData.Length; i++)
                    {
                        targetVerts.Add((i, targetBin.LODModels[0].VertexBufferGPUSkin.VertexData[i]));
                    }

                    var overlap = targetVerts.Join(sourceVerts, first => first.vert, second => second.vert, (first, second) => (first.vertIndex, second.vert), new VertComparer()).ToList();

                    foreach (var (targetIndex, sourceVert) in overlap)
                    {
                        // copy the position and tanZ from the source to the target to make the seam match up better.
                        targetBin.LODModels[0].VertexBufferGPUSkin.VertexData[targetIndex].Position = sourceVert.Position;
                        // save the bitangent sign (which is stored in TangentZ W component) and use it in the new tangent
                        var originalBitangentSign = targetBin.LODModels[0].VertexBufferGPUSkin.VertexData[targetIndex].TangentZ.W;

                        // now, calculate the "actual" tangent at the source point taking into account the normal map at that point
                        Vector3 vectorToMatch;
                        if (sourceNormalMapImage != null)
                        {
                            // get the tangent space normal at the UV coordinate
                            var pixelNorm = ToNormalVector(GetPixel(sourceNormalMapImage, sourceVert.UV.X, sourceVert.UV.Y));

                            // get the tangent space vectors for the source
                            var sourceTangent = (Vector3)sourceVert.TangentX;
                            var sourceNormal = (Vector3)sourceVert.TangentZ;
                            var sourceBitangentSign = sourceVert.TangentZ.W > 0 ? 1 : -1;

                            // get the "actual" normal at this point from the source, taking into account the normal map
                            vectorToMatch = ToWorldSpace(pixelNorm, sourceTangent, sourceNormal, sourceBitangentSign);
                        }
                        else
                        {
                            vectorToMatch = (Vector3)sourceVert.TangentZ;
                        }

                        if (targetNormalMapImage != null)
                        {
                            var targetVert = targetBin.LODModels[0].VertexBufferGPUSkin.VertexData[targetIndex];
                            // get the tangent space normal at the UV coordinate
                            var pixelNorm = ToNormalVector(GetPixel(targetNormalMapImage, targetVert.UV.X, targetVert.UV.Y));

                            // get the tangent sapce vectors for the source
                            var targetBitangentSign = targetVert.TangentZ.W > 0 ? 1 : -1;
                            var sourceTangent = (Vector3)targetVert.TangentX * targetBitangentSign;

                            vectorToMatch = GetWorldSpaceVertexNormalAccountingForTargetNormalMap(pixelNorm, sourceTangent, vectorToMatch);

                            // sanity checking. If this is correct, then we should be able to translate back from world space into tangent space for each
                        }
                        var targetVector = (PackedNormal)vectorToMatch;
                        targetBin.LODModels[0].VertexBufferGPUSkin.VertexData[targetIndex].TangentZ = new PackedNormal(targetVector.X, targetVector.Y, targetVector.Z, originalBitangentSign);
                    }

                    targetMesh.WriteBinary(targetBin);

                    if (false)
                    {
                        // experiment to try to fix the skeleton discrepancy up through Chest1 without messing up the other stuff???
                        var bonesToTouch = new string[] { "God", "Root", "LowerBack", "Chest", "Chest1", "Chest2" };
                        foreach (var bone in sourceBin.RefSkeleton)
                        {
                            if (!bonesToTouch.Contains(bone.Name.ToString()))
                            {
                                continue;
                            }

                            var targetIndex = targetBin.RefSkeleton.FindIndex(X => X.Name == bone.Name);
                            if (targetIndex == -1)
                            {
                                continue;
                            }

                            targetBin.RefSkeleton[targetIndex].Position = bone.Position;
                            targetBin.RefSkeleton[targetIndex].Orientation = bone.Orientation;
                        }

                        targetMesh.WriteBinary(targetBin);
                    }
                }
            }
        }

        private static Rgba32 GetPixel(Image<Rgba32> img, float x, float y)
        {
            // clamp values between 0 and 1 by taking the modulo and adding 1 if needed to account for negative inputs
            x = ((x % 1) + 1) % 1;
            y = ((y % 1) + 1) % 1;
            return img[(int)(img.Width * x), (int)(img.Height * y)];
        }

        private static Image<Rgba32> ToIsImage(Texture2D tex)
        {
            var rawPng = tex.GetPNG(tex.GetTopMip());
            return SixLabors.ImageSharp.Image.Load<Rgba32>(rawPng);
        }

        private static Vector3 ToNormalVector(Rgba32 pixelValue)
        {
            return Vector3.Normalize(new Vector3(pixelValue.R / 127.5f - 1, pixelValue.G / 127.5f - 1, pixelValue.B / 127.5f - 1));
        }

        private static Vector3 ToWorldSpace(Vector3 v, Vector3 tangent, Vector3 normal, int bitangentSign)
        {
            var bitangent = Vector3.Cross(normal, tangent) * bitangentSign;
            return Vector3.Normalize(new Vector3(
                v.X * tangent.X + v.Y * bitangent.X + v.Z * normal.X,
                v.X * tangent.Y + v.Y * bitangent.Y + v.Z * normal.Y,
                v.X * tangent.Z + v.Y * bitangent.Z + v.Z * normal.Z
            ));
        }

        private static Vector3 GetWorldSpaceVertexNormalAccountingForTargetNormalMap(Vector3 v, Vector3 t, Vector3 w)
        {
            // I derived this from a bunch of math solving multiple equations simultaneously. I could almost certainly simplify it more
            // I'm sorry

            var A = (w.X - (v.X * t.X)) / v.Z;
            var B = -1 * v.Y * t.Z / v.Z;
            var C = v.Y * t.Y / v.Z;
            var D = (w.Y - (v.X * t.Y)) / v.Z;
            var E = -1 * v.Y * t.X / v.Z;
            var F = v.Y * t.Z / v.Z;
            var G = (w.Z - (v.X * t.Z)) / v.Z;
            var H = -1 * v.Y * t.Y / v.Z;
            var I = v.Y * t.X / v.Z;
            var J = (H * B + I) / (1 - (F * B));
            var K = (E + (F * C)) / (1 - (H * C));

            var Y = (D + (F * A) + (K * G) + (K * H * A)) / (1 - (F * B) - (K * H * B) - (K * I));
            var Z = (G + (H * A) + (J * D) + (J * F * A)) / (1 - (H * C) - (J * E) - (J * F * C));
            var X = A + (B * Y) + C * Z;
            return Vector3.Normalize(new Vector3(X, Y, Z));
        }

        private static Vector3 ToTangentSpace(Vector3 v, Vector3 tangent, Vector3 bitangent, Vector3 normal)
        {
            return Vector3.Normalize(new Vector3(
                v.X * tangent.X + v.Y * tangent.X + v.Z * tangent.Z,
                v.X * bitangent.X + v.Y * bitangent.Y + v.Z * bitangent.Z,
                v.X * normal.X + v.Y * normal.Y + v.Z * normal.Z
            ));
        }

        private class VertComparer : IEqualityComparer<GPUSkinVertex>
        {
            public bool Equals(GPUSkinVertex x, GPUSkinVertex y)
            {
                var positionClose = (x.Position - y.Position).Length() < 0.1;
                var normalsClose = Math.Acos(Vector3.Dot((Vector3)x.TangentZ, (Vector3)y.TangentZ) / (((Vector3)x.TangentZ).Length() * ((Vector3)y.TangentZ).Length())) < Math.PI / 6;
                return positionClose && normalsClose;
            }

            public int GetHashCode(GPUSkinVertex obj)
            {
                return 0;
            }
        }

        private static bool GetTextureFromFile(PackageEditorWindow pew, out Image image, out string filePath)
        {
            OpenFileDialog selectImage = new()
            {
                Title = "Select texture file",
#if WINDOWS
                Filter = "All supported types|*.png;*.dds;*.tga;*.jpg|PNG files (*.png)|*.png|DDS files (*.dds)|*.dds|TGA files (*.tga)|*.tga|JPEG files (*.jpg)|*.jpg",
#else
                Filter = "Texture (DDS PNG BMP TGA)|*.dds;*.png;*.bmp;*.tga",
#endif
                CustomPlaces = AppDirectories.GameCustomPlaces
            };
            var result = selectImage.ShowDialog();
            if (result.HasValue && result.Value)
            {
                filePath = selectImage.FileName;
                try
                {
#if WINDOWS
                    image = Image.LoadFromFile(filePath, PixelFormat.ARGB);
#else
                    image = new Image(filePath);
#endif
                    return true;
                }
                catch (TextureSizeNotPowerOf2Exception)
                {
                    MessageBox.Show("The width and height of a texture must both be a power of 2\n" +
                                    "(1, 2, 4, 8, 16, 32, 64, 128, 256, 512, 1024, 2048, 4096, 8192 (LE only))", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    image = null;
                    return false;
                }
                catch (Exception e)
                {
                    MessageBox.Show($"Error: {e.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    image = null;
                    return false;
                }
            }

            image = null;
            filePath = null;
            return false;
        }

        private static bool GetPsaFromFile(PackageEditorWindow pew, out PSA psa, out string filePath)
        {
            var d = new OpenFileDialog
            {
                Filter = "PSA|*.psa",
                Title = "Select a psa file"
            };
            if (d.ShowDialog() == true)
            {
                psa = PSA.FromFile(d.FileName);
                filePath = d.FileName;
                return psa != null;
            }

            psa = null;
            filePath = null;
            return false;
        }

        private static bool GetHeadmorphFromFile(out HeadMorph headmorph, out string filePath)
        {
            var d = new OpenFileDialog
            {
                Filter = "RON|*.ron",
                Title = "Select a ron file"
            };
            if (d.ShowDialog() == true)
            {
                headmorph = HeadMorph.FromRonFile(d.FileName);
                filePath = d.FileName;
                return headmorph != null;
            }

            headmorph = null;
            filePath = null;
            return false;
        }

        private static void ReplaceTexture(ExportEntry texExport, Image<Rgba32> newImage, string? tfcName = null)
        {
            using var s = new MemoryStream();
            var tex = new Texture2D(texExport);
            //newImage.SaveAsTga(s);
            newImage.Save(s, new TgaEncoder { BitsPerPixel = TgaBitsPerPixel.Pixel32 });
            s.Position = 0;
            tex.Replace(new LegendaryExplorerCore.Textures.Image(s, ".tga"), texExport.GetProperties(), forcedTFCName: tfcName);
        }

        public static void ReplaceBMFDataFromPskAndPsa(PackageEditorWindow pew)
        {
            if (GetSelectedItem(pew, "BioMorphFace", out var bmfExport))
            {
                if (PskPsaHelper.GetPskFilesFromUser(out var psks, out _))
                {
                    var bmfBin = bmfExport.GetBinaryData<BioMorphFace>();

                    Vector3[] vertexPos = new Vector3[psks[0].Points.Count];

                    for (int i = 0; i < psks[0].Points.Count; i++)
                    {
                        vertexPos[i] = psks[0].Points[i] with { Y = -psks[0].Points[i].Y };
                    }

                    bmfBin.LODs = [[.. vertexPos]];

                    bmfExport.WriteBinary(bmfBin);
                }
                if (GetPsaFromFile(pew, out var psa, out _))
                {
                    // make sure there is at least one keyframe in this psa
                    if (psa.Keys.Count >= psa.Bones.Count)
                    {
                        var finalSkel = new ArrayProperty<StructProperty>("m_aFinalSkeleton");
                        for (int i = 0; i < psa.Bones.Count; i++)
                        {
                            var bone = psa.Bones[i];
                            var boneKeyframe = psa.Keys[i];
                            if (Vector3.Distance(bone.Position, boneKeyframe.Position) > 0.001)
                            {
                                var offsetBonePos = new StructProperty("OffsetBonePos", false, Vector3ToStructProperty(boneKeyframe.Position with { Y = -boneKeyframe.Position.Y }, "vPos"), new NameProperty(bone.Name, "nName"));
                                finalSkel.Add(offsetBonePos);
                            }
                        }
                        bmfExport.WriteProperty(finalSkel);
                    }
                }
            }
            else
            {
                ShowError("you must select a BioMorphFace to use this experiment");
                return;
            }
        }

        public static void ImportRonToBmf(PackageEditorWindow pew)
        {
            // make sure a file is open to put the new BMF into
            if (pew.Pcc == null)
            {
                return;
            }
            if (GetHeadmorphFromFile(out var headMorph, out var filePath))
            {
                IEntry baseHeadEntry = null;
                // find the base head mesh that goes with this
                if (GetHeadmorphBaseHead(headMorph, pew.Pcc.Game, out var baseHead, out var isFemaleMorph, out var gameMismatch))
                {
                    // esnure the base head is in this file
                    if (baseHead.Export.FileRef == pew.Pcc)
                    {
                        baseHeadEntry = baseHead.Export;
                    }
                    else
                    {
                        // create the package structure
                        var rootPackage = ExportCreator.CreatePackageExport(pew.Pcc, isFemaleMorph ? "BIOG_HMF_HED_PROMorph_R" : "BIOG_HMM_HED_PROMorph");
                        var containingPackage = ExportCreator.CreatePackageExport(pew.Pcc, "Custom", rootPackage);

                        ImportAndRelinkEntries(PortingOption.CloneAllDependencies, baseHead.Export, pew.Pcc, containingPackage, true, new RelinkerOptionsPackage(), out baseHeadEntry);
                    }
                }
                else if (gameMismatch)
                {
                    ShowError("you are attemtping to import a headmorph from ME1/2 into ME3 or vice versa; this is almost cetainly not what you want; if it is, import it into the correct game and then port it to the target game");
                    return;
                }

                // create a new BioMorphFace
                var bmf = ExportCreator.CreateExport(pew.Pcc, Path.GetFileNameWithoutExtension(filePath), "BioMorphFace");

                // add a reference to the hair mesh, if it is in this file
                if (headMorph.HairMesh != null && headMorph.HairMesh != "None")
                {
                    var hairMeshEntry = pew.Pcc.FindEntry(headMorph.HairMesh);
                    if (hairMeshEntry != null)
                    {
                        bmf.WriteProperty(new ObjectProperty(hairMeshEntry, "m_oHairMesh"));
                    }
                }

                // create the BioMaterialOverride object and property
                var matOverrideEntry = ExportCreator.CreateExport(pew.Pcc, "BioMaterialOverride", "BioMaterialOverride", bmf);
                bmf.WriteProperty(new ObjectProperty(matOverrideEntry, "m_oMaterialOverrides"));

                // write the scalars into the material overrides
                var scalarParams = headMorph.ScalarParameters.Select(x => new StructProperty("ScalarParameter", false, new NameProperty(x.Key, "nName"), new FloatProperty(x.Value, "sValue")));
                matOverrideEntry.WriteProperty(new ArrayProperty<StructProperty>(scalarParams, "m_aScalarOverrides"));

                // write the scalars into the material overrides
                var vectorParams = headMorph.VectorParameters.Select(x => new StructProperty("ColorParameter", false, new NameProperty(x.Key, "nName"), LinearColorToStructProperty(x.Value, "cValue")));
                matOverrideEntry.WriteProperty(new ArrayProperty<StructProperty>(vectorParams, "m_aColorOverrides"));

                // write the textures into the material overrides
                List<StructProperty> textureParams = [];
                foreach (var tex in headMorph.TextureParameters)
                {
                    // if the referenced texture is in this file, add it to the material overrides
                    var textureEntry = pew.Pcc.FindEntry(tex.Value, "Texture2D");
                    if (textureEntry != null)
                    {
                        textureParams.Add(new StructProperty("TextureParameter", [new NameProperty(tex.Key, "nName"), new ObjectProperty(textureEntry, "m_pTexture")]));
                    }
                }
                matOverrideEntry.WriteProperty(new ArrayProperty<StructProperty>(textureParams, "m_aTextureOverrides"));

                // add the accessories if they are in this file
                List<ObjectProperty> otherMeshes = [];
                foreach (var accessory in headMorph.AccessoryMeshes)
                {
                    var meshEntry = pew.Pcc.FindEntry(accessory, "SkeletalMesh");
                    if (meshEntry != null)
                    {
                        otherMeshes.Add(new ObjectProperty(meshEntry));
                    }
                }
                if (otherMeshes.Any())
                {
                    bmf.WriteProperty(new ArrayProperty<ObjectProperty>(otherMeshes, "m_oOtherMeshes"));
                }

                // morph features
                var morphFeatures = headMorph.MorphFeatures.Select(x => new StructProperty("MorphFeature", false, new NameProperty(x.Key, "sFeatureName"), new FloatProperty(x.Value, "Offset")));
                bmf.WriteProperty(new ArrayProperty<StructProperty>(morphFeatures, "m_aMorphFeatures"));

                // bone offsets
                var boneOffsets = headMorph.OffsetBones.Select(x => new StructProperty("OffsetBonePos", false, new NameProperty(x.Key, "nName"), Vector3ToStructProperty(x.Value, "vPos")));
                bmf.WriteProperty(new ArrayProperty<StructProperty>(boneOffsets, "m_aFinalSkeleton"));

                // vertices
                var bmfBin = new BioMorphFace();
                List<Vector3[]> LODs = [];
                if (headMorph.Lod0Vertices != null && headMorph.Lod0Vertices.Any())
                {
                    LODs.Add([.. headMorph.Lod0Vertices]);
                }
                if (headMorph.Lod1Vertices != null && headMorph.Lod1Vertices.Any())
                {
                    LODs.Add([.. headMorph.Lod1Vertices]);
                }
                if (headMorph.Lod2Vertices != null && headMorph.Lod2Vertices.Any())
                {
                    LODs.Add([.. headMorph.Lod2Vertices]);
                }
                bmfBin.LODs = [.. LODs];

                bmf.WriteBinary(bmfBin);

                if (baseHead != null)
                {
                    bmf.WriteProperty(new ObjectProperty(baseHeadEntry, "m_oBaseHead"));
                }
                else
                {
                    ShowError("BioMorphFace was created, but the experiment was unable to link a base head");
                }
            }
        }

        private static StructProperty LinearColorToStructProperty(LinearColor color, NameReference? name = null)
        {
            return new StructProperty("LinearColor",
                [
                    new FloatProperty(color.R, "R"),
                    new FloatProperty(color.G, "G"),
                    new FloatProperty(color.B, "B"),
                    new FloatProperty(color.A, "A")
                ], name, true);
        }

        private static StructProperty Vector3ToStructProperty(Vector3 vect, NameReference? name = null)
        {
            return new StructProperty("Vector",
                [
                    new FloatProperty(vect.X, "X"),
                    new FloatProperty(vect.Y, "Y"),
                    new FloatProperty(vect.Z, "Z"),
                ], name, true);
        }

        private static Vector3 StructPropertyToVector3(StructProperty prop)
        {
            return new Vector3(
                prop.GetProp<FloatProperty>("X").Value,
                prop.GetProp<FloatProperty>("Y").Value,
                prop.GetProp<FloatProperty>("Z").Value);
        }

        private static LinearColor StructPropertyToLinearColor(StructProperty prop)
        {
            return new LinearColor(
                prop.GetProp<FloatProperty>("R").Value,
                prop.GetProp<FloatProperty>("G").Value,
                prop.GetProp<FloatProperty>("B").Value,
                prop.GetProp<FloatProperty>("A").Value);
        }

        public static void UpdateRonFromPskAndPsa(PackageEditorWindow pew)
        {
            if (GetHeadmorphFromFile(out var headMorph, out var ronFilePath))
            {
                if (PskPsaHelper.GetPskFilesFromUser(out var psks, out _))
                {
                    headMorph.Lod0Vertices = new List<Vector3>(psks[0].Points.Count);
                    for (int i = 0; i < psks[0].Points.Count; i++)
                    {
                        headMorph.Lod0Vertices.Add(psks[0].Points[i] with { Y = -psks[0].Points[i].Y });
                    }
                }
                if (GetPsaFromFile(pew, out var psa, out _))
                {
                    // make sure there is at least one keyframe in this psa
                    if (psa.Keys.Count >= psa.Bones.Count)
                    {
                        headMorph.OffsetBones.Clear();
                        for (int i = 0; i < psa.Bones.Count; i++)
                        {
                            var bone = psa.Bones[i];
                            var boneKeyframe = psa.Keys[i];
                            if (Vector3.Distance(bone.Position, boneKeyframe.Position) > 0.001)
                            {
                                headMorph.OffsetBones.Add(bone.Name, boneKeyframe.Position with { Y = -boneKeyframe.Position.Y });
                            }
                        }
                    }
                }
                headMorph.ToRonFile(ronFilePath);
            }
        }

        public static void ExportBmfToRon(PackageEditorWindow pew)
        {
            if (!GetSelectedItem(pew, "BioMorphFace", out var bmf))
            {
                ShowError("you must select a BioMorphFace export for this experiment");
                return;
            }

            var headMorph = new HeadMorph()
            {
                AccessoryMeshes = [],
                Lod0Vertices = [],
                Lod1Vertices = [],
                Lod2Vertices = [],
                Lod3Vertices = [],
                MorphFeatures = [],
                OffsetBones = [],
                ScalarParameters = [],
                TextureParameters = [],
                VectorParameters = []
            };

            var props = bmf.GetProperties();

            // morph features
            var morphs = props.GetProp<ArrayProperty<StructProperty>>("m_aMorphFeatures");
            foreach (var morph in morphs)
            {
                headMorph.MorphFeatures.Add(morph.GetProp<NameProperty>("sFeatureName").Value, morph.GetProp<FloatProperty>("Offset").Value);
            }

            // final skeleton
            var finalSkeleton = props.GetProp<ArrayProperty<StructProperty>>("m_aFinalSkeleton");
            foreach (var offsetBone in finalSkeleton)
            {
                headMorph.OffsetBones.Add(offsetBone.GetProp<NameProperty>("nName").Value, StructPropertyToVector3(offsetBone.GetProp<StructProperty>("vPos")));
            }

            // other meshes
            var otherMeshes = props.GetProp<ArrayProperty<ObjectProperty>>("m_oOtherMeshes");
            if (otherMeshes != null)
            {
                foreach (var otherMesh in otherMeshes)
                {
                    var entry = pew.Pcc.GetEntry(otherMesh.Value);
                    if (entry != null)
                    {
                        headMorph.AccessoryMeshes.Add(entry.MemoryFullPath);
                    }
                }
            }

            // LODs
            var bmfBin = bmf.GetBinaryData<BioMorphFace>();
            if (bmfBin.LODs.Length > 0)
            {
                headMorph.Lod0Vertices = [.. bmfBin.LODs[0]];
            }
            if (bmfBin.LODs.Length > 1)
            {
                headMorph.Lod1Vertices = [.. bmfBin.LODs[1]];
            }
            if (bmfBin.LODs.Length > 2)
            {
                headMorph.Lod2Vertices = [.. bmfBin.LODs[2]];
            }
            if (bmfBin.LODs.Length > 3)
            {
                headMorph.Lod3Vertices = [.. bmfBin.LODs[3]];
            }

            var materialsProp = props.GetProp<ObjectProperty>("m_oMaterialOverrides");
            if (materialsProp != null)
            {
                var matOverrides = (ExportEntry)pew.Pcc.GetEntry(materialsProp.Value);

                if (matOverrides != null)
                {
                    var matProps = matOverrides.GetProperties();

                    // textures
                    var textureProps = matProps.GetProp<ArrayProperty<StructProperty>>("m_aTextureOverrides");
                    foreach (var tex in textureProps)
                    {
                        headMorph.TextureParameters.Add(
                            tex.GetProp<NameProperty>("nName").Value,
                            pew.Pcc.GetEntry(tex.GetProp<ObjectProperty>("m_pTexture").Value).MemoryFullPath);
                    }

                    // vectors
                    var vectorProps = matProps.GetProp<ArrayProperty<StructProperty>>("m_aColorOverrides");
                    foreach (var vector in vectorProps)
                    {
                        headMorph.VectorParameters.Add(
                            vector.GetProp<NameProperty>("nName").Value,
                            StructPropertyToLinearColor(vector.GetProp<StructProperty>("cValue")));
                    }

                    // scalars
                    var scalarProps = matProps.GetProp<ArrayProperty<StructProperty>>("m_aScalarOverrides");
                    foreach (var scalar in scalarProps)
                    {
                        headMorph.ScalarParameters.Add(
                            scalar.GetProp<NameProperty>("nName").Value,
                            scalar.GetProp<FloatProperty>("sValue").Value);
                    }
                }
            }

            var d = new SaveFileDialog { Filter = "RON|*.ron" };
            if (d.ShowDialog() == true)
            {
                headMorph.ToRonFile(d.FileName);
            }
        }

        public static void ImportPskAndPsaAsMorphTarget(PackageEditorWindow pew)
        {
            if (!GetSelectedItem(pew, "MorphTargetSet", out var morphTargetSet))
            {
                ShowError("you must select a morphTargetSet export for this experiment");
                return;
            }

            var baseMesh = SharedMethods.ResolveEntryToExport(pew.Pcc.GetEntry(morphTargetSet.GetProperty<ObjectProperty>("BaseSkelMesh").Value), new PackageCache());

            if (baseMesh == null || baseMesh.ClassName != "SkeletalMesh")
            {
                ShowError("selected MorphTargetSet must have a base mesh");
                return;
            }

            var baseMeshBinary = baseMesh.GetBinaryData<SkeletalMesh>();

            // using bitwise | so it evaluates the second even if the first evaluates to true
            if (PskPsaHelper.GetPskFilesFromUser(out var psks, out var pskName) | GetPsaFromFile(pew, out var psa, out var psaName))
            {
                var morphTargetName = Path.GetFileNameWithoutExtension(pskName ?? psaName);

                var targets = morphTargetSet.GetProperty<ArrayProperty<ObjectProperty>>("Targets");
                // get or create a morph target with the name of the psa/psk, along with the binary data
                var morphTarget = targets.Select(x => pew.Pcc.GetEntry(x.Value)).FirstOrDefault(x => x.ObjectName == morphTargetName && x.ClassName == "MorphTarget") as ExportEntry;
                MorphTarget morphTargetBin = morphTarget?.GetBinaryData<MorphTarget>();
                if (morphTarget == null)
                {
                    // create the new export
                    morphTarget = ExportCreator.CreateExport(pew.Pcc, morphTargetName, "MorphTarget", morphTargetSet, indexed: false);
                    // set up the skeleton of the binary data
                    morphTargetBin = new MorphTarget
                    {
                        MorphLODModels = [new MorphTarget.MorphLODModel()]
                    };
                    morphTargetBin.MorphLODModels[0].NumBaseMeshVerts = psks[0].Points.Count;

                    // add it to the morph target set
                    targets.Add(new ObjectProperty(morphTarget.UIndex));
                    morphTargetSet.WriteProperty(targets);
                }

                if (psks != null)
                {
                    if (psks[0].Points.Count != baseMeshBinary.LODModels[0].NumVertices)
                    {
                        ShowError("the number of vertices in the base mesh (LOD 0) and the psk must match.");
                        return;
                    }

                    if (psks[0].Points.Count != psks[0].Wedges.Count)
                    {
                        ShowError("Can't use this psk; number of points and wedges differ.");
                        return;
                    }

                    List<MorphTarget.MorphVertex> vertDeltas = [];

                    for (int i = 0; i < psks[0].Points.Count; i++)
                    {
                        // gotta flip the y part of the position
                        psks[0].Points[i] = new Vector3(psks[0].Points[i].X, psks[0].Points[i].Y * -1, psks[0].Points[i].Z);

                        // TODO I could more simply represent this with a distance call and comparison
                        if (!ApproximatelyEqual(baseMeshBinary.LODModels[0].VertexBufferGPUSkin.VertexData[i].Position, psks[0].Points[i]))
                        {
                            vertDeltas.Add(new MorphTarget.MorphVertex()
                            {
                                SourceIdx = (ushort)i,
                                PositionDelta = psks[0].Points[i] - baseMeshBinary.LODModels[0].VertexBufferGPUSkin.VertexData[i].Position
                            });
                        }

                        // TODO anything with vertex normal deltas once we can export those, and they aren't actually used in game? probably not
                    }

                    morphTargetBin.MorphLODModels[0].Vertices = [.. vertDeltas];
                }

                if (psa != null && psa.Keys.Count >= psa.Bones.Count)
                {
                    List<MorphTarget.BoneOffset> boneOffsets = [];
                    for (int i = 0; i < psa.Bones.Count; i++)
                    {
                        var bone = psa.Bones[i];
                        var boneKeyframe = psa.Keys[i];
                        if (Vector3.Distance(bone.Position, boneKeyframe.Position) > 0.001)
                        {
                            var offset = boneKeyframe.Position - bone.Position;
                            boneOffsets.Add(new MorphTarget.BoneOffset
                            {
                                Bone = bone.Name,
                                Offset = offset with { Y = -offset.Y }
                            });
                        }
                    }
                    morphTargetBin.BoneOffsets = [.. boneOffsets];
                }

                morphTarget.WriteBinary(morphTargetBin);
            }
        }
        
        private static bool ApproximatelyEqual(Vector3 first, Vector3 second)
        {
            var acceptabledelta = 0.01;
            if (Math.Abs(first.X - second.X) < acceptabledelta
                && Math.Abs(first.Y - second.Y) < acceptabledelta
                && Math.Abs(first.Z - second.Z) < acceptabledelta)
            {
                return true;
            }
            return false;
        }

        private static void ExportMorphTargetSetToPskxAndPsa(PackageEditorWindow pew)
        {
            if (!GetSelectedItem(pew, "MorphTargetSet", out var morphTargetSet))
            {
                ShowError("you must select a morphTargetSet export for this experiment");
                return;
            }

            var baseMesh = SharedMethods.ResolveEntryToExport(pew.Pcc.GetEntry(morphTargetSet.GetProperty<ObjectProperty>("BaseSkelMesh").Value), new PackageCache());

            if (baseMesh == null || baseMesh.ClassName != "SkeletalMesh")
            {
                ShowError("selected MorphTargetSet must have a base mesh");
                return;
            }

            var baseMeshBin = baseMesh.GetBinaryData<SkeletalMesh>();
            var targets = morphTargetSet.GetProperty<ArrayProperty<ObjectProperty>>("Targets");

            var d = new SaveFileDialog { Filter = "PSKX|*.pskx", FileName = morphTargetSet.ObjectNameString };
            if (d.ShowDialog() == true)
            {
                void OutputLOD(int lod)
                {
                    // output the special psk into a file with the name of the base head
                    // make most of the psk from the base skeletal mesh
                    var psk = PSK.CreateFromSkeletalMesh(baseMeshBin, lod, true);

                    foreach (var target in targets)
                    {
                        var targetExport = SharedMethods.ResolveEntryToExport(pew.Pcc.GetEntry(target.Value), new PackageCache());
                        var targetBin = targetExport.GetBinaryData<MorphTarget>();
                        if (targetBin.MorphLODModels.Length > lod)
                        {
                            psk.Morphs.Add(new PSK.MorphInfo
                            {
                                Name = targetExport.ObjectNameString,
                                VertexCount = targetBin.MorphLODModels[lod].Vertices.Length
                            });

                            foreach (var vertex in targetBin.MorphLODModels[lod].Vertices)
                            {
                                psk.MorphData.Add(new PSK.MorphDelta
                                {
                                    PointIndex = vertex.SourceIdx,
                                    PositionDelta = vertex.PositionDelta,
                                    // this gets ignored on import to Blender anyway
                                    //TangentZDelta = vertex.TangentZDelta
                                });
                            }
                        }
                    }

                    if (lod == 0)
                    {
                        psk.ToFile(d.FileName);
                    }
                    else
                    {
                        psk.ToFile($"{d.FileName[..^5]}_LOD{lod}.pskx");
                    }
                }

                // make most of the psk from the base head mesh
                for (int i = 0; i < baseMeshBin.LODModels.Length; i++)
                {
                    OutputLOD(i);
                }

                // now, output the psa file and config file
                var config = new StringBuilder();
                config.AppendLine("[RemoveTracks]");
                var psa = new PSA
                {
                    Bones = [],
                    Infos = [],
                    Keys = []
                };

                foreach (var bone in baseMeshBin.RefSkeleton)
                {
                    psa.Bones.Add(new PSABone
                    {
                        Name = bone.Name,
                        ParentIndex = bone.ParentIndex,
                    });
                }

                var frameNum = 0;
                foreach (var target in targets)
                {
                    var targetExport = SharedMethods.ResolveEntryToExport(pew.Pcc.GetEntry(target.Value), new PackageCache());
                    var targetBin = targetExport.GetBinaryData<MorphTarget>();

                    if (targetBin.BoneOffsets.Length == 0)
                    {
                        continue;
                    }

                    psa.Infos.Add(new PSAAnimInfo
                    {
                        Name = targetExport.ObjectNameString,
                        Group = "None",
                        TotalBones = baseMeshBin.RefSkeleton.Length,
                        KeyQuotum = baseMeshBin.RefSkeleton.Length, // this would be multiplied by the number of frames, but there is just one frame
                        TrackTime = 1,
                        AnimRate = 1,
                        FirstRawFrame = frameNum,
                        NumRawFrames = 1
                    });
                    frameNum += 1;

                    for (int i = 0; i < baseMeshBin.RefSkeleton.Length; i++)
                    {
                        var refBone = baseMeshBin.RefSkeleton[i];
                        // does this bone get influenced by this morph target?
                        var influence = targetBin.BoneOffsets.FirstOrDefault(x => x.Bone == refBone.Name);
                        //var rotQuat = new Quaternion(refBone.Orientation.X, refBone.Orientation.Y, refBone.Orientation.Z, refBone.Orientation.W);
                        var rotQuat = new Quaternion(0, 0, 0, 1);
                        //var posVec = refBone.Position with { Y = refBone.Position.Y * -1 };
                        var posVec = new Vector3(0, 0, 0);
                        if (influence != null)
                        {
                            posVec = new Vector3(refBone.Position.X + influence.Offset.X, -refBone.Position.Y - influence.Offset.Y, refBone.Position.Z + influence.Offset.Z);
                            // do not output rotation when you import this one
                            config.AppendLine($"{targetExport.ObjectName}.{i}=rot");
                        }
                        else
                        {
                            // do not output anything when you import this one
                            config.AppendLine($"{targetExport.ObjectName}.{i}=all");
                        }

                        psa.Keys.Add(new PSAAnimKeys
                        {
                            Position = posVec,
                            Rotation = rotQuat,
                            Time = 30
                        });
                    }
                }

                psa.ToFile(Path.ChangeExtension(d.FileName, "psa"), false);

                // also output a config file next to this to tell it to skip rotations for every sequence and every bone
                File.WriteAllText(Path.ChangeExtension(d.FileName, "config"), config.ToString());
            }
        }

        private static bool GetSelectedItem(PackageEditorWindow pew, string expectedType, out ExportEntry entry)
        {
            return GetSelectedItem(pew, [expectedType], out entry);
        }

        private static bool GetSelectedItem(PackageEditorWindow pew, string[] expectedTypes, out ExportEntry entry)
        {
            entry = null;
            if (pew.SelectedItem == null || pew.SelectedItem.Entry == null || pew.Pcc == null) { return false; }

            foreach (var expectedType in expectedTypes)
            {
                if (pew.SelectedItem.Entry.IsA(expectedType))
                {
                    entry = (ExportEntry)pew.SelectedItem.Entry;
                    return entry != null;
                }
            }
            return false;
        }
    }
}
