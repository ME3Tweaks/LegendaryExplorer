using System;
using System.Collections.Generic;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorerCore.Unreal.Classes
{
    public class MaterialInstanceConstantLevelEditor
    {
        public MEGame Game;
        public string InstancedFullPath;
        public readonly HashSet<IEntry> Textures = [];
        //what's read in place of each material of the chain (an editor's preview of an edit of it), given the instance it's the parent of (null for the
        //first), or null to read them as they are
        private readonly Func<ExportEntry, ExportEntry, ExportEntry> substitute;

        /// <param name="substitute">
        /// What to read in place of each material of the chain, the export's own included, given the instance it's the parent of (null for the export):
        /// the material, or another drawn in its place. Null to read them as they are. <see cref="InstancedFullPath"/> is the export's own either way
        /// </param>
        public MaterialInstanceConstantLevelEditor(ExportEntry export, PackageCache assetCache = null, bool resolveImports = true,
            Func<ExportEntry, ExportEntry, ExportEntry> substitute = null)
        {
            this.substitute = substitute;
            Game = export.Game;
            InstancedFullPath = export.InstancedFullPath;
            ReadMaterial(export, assetCache, resolveImports);
        }

        /// <summary>For a material that isn't read from a single material export. It reads its parts with <see cref="ReadMaterial"/></summary>
        protected MaterialInstanceConstantLevelEditor(MEGame game, string instancedFullPath, Func<ExportEntry, ExportEntry, ExportEntry> substitute = null)
        {
            this.substitute = substitute;
            Game = game;
            InstancedFullPath = instancedFullPath;
        }

        /// <summary>Reads a material and the chain of materials it inherits from, most derived first</summary>
        /// <param name="child">The instance it's read as the parent of, as it is in its package (not what's read in its place); null for the first</param>
        protected void ReadMaterial(ExportEntry export, PackageCache assetCache, bool resolveImports, ExportEntry child = null)
        {
            var own = export;
            if (substitute is not null) export = substitute(export, child);
            if (export.ClassName is "Material" or "DecalMaterial")
            {
                var parsedMaterial = ObjectBinary.From<Material>(export);
                ReadBaseMaterial(export, assetCache, parsedMaterial);
            }
            else if (export.ClassName == "RvrEffectsMaterialUser")
            {
                var props = export.GetProperties();
                if (props.GetProp<ObjectProperty>("m_pBaseMaterial") is ObjectProperty baseProp)
                {
                    // This is an instance... maybe?
                    if (baseProp.Value > 0)
                    {
                        // Local export
                        ReadMaterial(export.FileRef.GetUExport(baseProp.Value), assetCache, resolveImports, own);
                    }
                    else
                    {
                        ImportEntry ie = export.FileRef.GetImport(baseProp.Value);
                        if (resolveImports)
                        {
                            var externalEntry = EntryImporter.ResolveImport(ie, assetCache);
                            if (externalEntry != null)
                            {
                                ReadMaterial(externalEntry, assetCache, resolveImports, own);
                            }
                        }
                        else
                        {
                            Textures.Add(ie);
                        }
                    }
                }
            }
            // Constant and time-varying instances are siblings. Both supply parameters and
            // optional static permutation resources before the parent material is read.
            else if (export.IsA("MaterialInstance"))
            {
                var props = export.GetProperties(packageCache: assetCache);

                //Read Local
                ReadMaterialInstanceConstant(export, props);

                //Read parent
                if (props.GetProp<ObjectProperty>("Parent") is ObjectProperty parentObjProp)
                {
                    // This is an instance... maybe?
                    if (parentObjProp.Value > 0)
                    {
                        // Local export
                        ReadMaterial(export.FileRef.GetUExport(parentObjProp.Value), assetCache, resolveImports, own);
                    }
                    else
                    {
                        ImportEntry ie = export.FileRef.GetImport(parentObjProp.Value);
                        if (resolveImports)
                        {
                            var externalEntry = EntryImporter.ResolveImport(ie, assetCache);
                            if (externalEntry != null)
                            {
                                ReadMaterial(externalEntry, assetCache, resolveImports, own);
                            }
                        }
                        else
                        {
                            Textures.Add(ie);
                        }
                    }
                }
            }
        }

        protected virtual void ReadBaseMaterial(ExportEntry mat, PackageCache assetCache, Material parsedMaterial)
        {
            foreach (int uIndex in parsedMaterial.SM3MaterialResource.UniformExpressionTextures)
            {
                IEntry tex = mat.FileRef.GetEntry(uIndex);
                if (tex != null)
                {
                    Textures.Add(tex);
                }
            }
        }

        protected virtual void ReadMaterialInstanceConstant(ExportEntry matInst, PropertyCollection props)
        {
            if (props.GetProp<ArrayProperty<StructProperty>>("TextureParameterValues") is ArrayProperty<StructProperty> textureparams)
            {
                foreach (var param in textureparams)
                {
                    var paramValue = param.GetProp<ObjectProperty>("ParameterValue");
                    var texntry = matInst.FileRef.GetEntry(paramValue.Value);
                    if (texntry is not null)
                    {
                        Textures.Add(texntry);
                    }
                }
            }

            if (props.GetProp<ArrayProperty<ObjectProperty>>("ReferencedTextures") is ArrayProperty<ObjectProperty> textures)
            {
                foreach (var obj in textures)
                {
                    var texntry = matInst.FileRef.GetEntry(obj.Value);
                    if (texntry is not null)
                    {
                        Textures.Add(texntry);
                    }
                }
            }
        }
    }
}
