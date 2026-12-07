using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.BinaryConverters.Shaders;
using LegendaryExplorerCore.Unreal.Collections;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using static LegendaryExplorerCore.Unreal.UnrealFlags;

namespace LegendaryExplorerCore.Shaders
{
    public static class ShaderCacheManipulator
    {
        /// <param name="localOnly">Keep the local shader maps the global (Ref) shader cache also has, for packages that must not depend on it</param>
        public static void CompactSeekFreeShaderCaches(IMEPackage pcc, string gamePathOverride = null, bool localOnly = false)
        {
            var staticParamSetsInFile = new HashSet<StaticParameterSet>();
            //figure out which MaterialShaderMaps to keep
            foreach (ExportEntry export in pcc.Exports)
            {
                if (export.IsA("Material"))
                {
                    staticParamSetsInFile.Add((StaticParameterSet)ObjectBinary.From<Material>(export).SM3MaterialResource.ID);
                }
                else if (export.IsA("MaterialInstance") && export.GetProperty<BoolProperty>("bHasStaticPermutationResource"))
                {
                    staticParamSetsInFile.Add(ObjectBinary.From<MaterialInstance>(export).SM3StaticParameterSet);
                }
                else if (export.IsA("Terrain"))
                {
                    // Mirrors GetLocalShadersForMaterials/GetBrokenMaterials: a terrain's own combined-layer
                    // shader maps (CachedTerrainMaterials[i].ID) and its individual layer materials
                    // (MaterialIds) both need to survive compaction; neither is reachable through the
                    // Material/MaterialInstance branches above since Terrain isn't a material export.
                    var terrain = ObjectBinary.From<Terrain>(export);
                    foreach (var ctm in terrain.CachedTerrainMaterials)
                    {
                        staticParamSetsInFile.Add((StaticParameterSet)ctm.ID);
                        foreach (var matid in ctm.MaterialIds)
                        {
                            staticParamSetsInFile.Add((StaticParameterSet)matid);
                        }
                    }
                }
            }
            if (!localOnly)
            {
                RefShaderCacheReader.RemoveStaticParameterSetsThatAreInTheGlobalCache(staticParamSetsInFile, pcc.Game, gamePathOverride);
            }

            var localCache = pcc.FindExport("SeekFreeShaderCache");

            localCache?.WriteBinary(GetLocalShaders(staticParamSetsInFile, localCache));
        }

        /// <summary>
        /// Gets ALL shaders for a material, including from the ref shader cache.
        /// </summary>
        /// <param name="materials"></param>
        /// <param name="gamePathOverride"></param>
        /// <returns>A shader cache object that contains the material shader maps and the shaders.</returns>
        public static ShaderCache GetAllShadersForMaterials(List<ExportEntry> materials, string gamePathOverride = null)
        {
            if (materials.Count is 0)
            {
                return null;
            }

            var allShaderCache = GetLocalShadersForMaterials(materials, gamePathOverride);
            // We also get them for the ref shader cache, This is a bit inefficient; as we are computing the material list twice,
            // so this could be optimized in the future.

            allShaderCache ??= ShaderCache.Create();

            var staticParamSets = new HashSet<StaticParameterSet>();

            foreach (ExportEntry export in materials)
            {
                if (export.IsA("Material"))
                {
                    staticParamSets.Add((StaticParameterSet)ObjectBinary.From<Material>(export).SM3MaterialResource.ID);
                }
                else if (export.IsA("MaterialInstance") && export.GetProperty<BoolProperty>("bHasStaticPermutationResource"))
                {
                    staticParamSets.Add(ObjectBinary.From<MaterialInstance>(export).SM3StaticParameterSet);
                }
                else if (export.IsA("Terrain"))
                {
                    var terrain = ObjectBinary.From<Terrain>(export);
                    foreach (var ctm in terrain.CachedTerrainMaterials)
                    {
                        staticParamSets.Add((StaticParameterSet)ctm.ID);
                        foreach (var matid in ctm.MaterialIds)
                        {
                            staticParamSets.Add((StaticParameterSet)matid);
                        }
                    }
                }
            }

            //can happen if list of exports passed in does not contain any materials
            if (staticParamSets.Count is 0)
            {
                return allShaderCache;
            }

            var refShaders = GetRefShaders(materials[0].Game, staticParamSets, gamePathOverride);
            refShaders.MergeInto(allShaderCache);
            return allShaderCache;
        }

        /// <summary>
        /// Returns shaders in the local shader cache for the given materials
        /// </summary>
        /// <param name="materials"></param>
        /// <param name="gamePathOverride"></param>
        /// <returns></returns>
        public static ShaderCache GetLocalShadersForMaterials(List<ExportEntry> materials, string gamePathOverride = null)
        {
            if (materials.Count is 0)
            {
                return null;
            }
            IMEPackage pcc = materials[0].FileRef;

            var localCache = pcc.FindExport("SeekFreeShaderCache");
            if (localCache is null)
            {
                return null;
            }

            var staticParamSets = new HashSet<StaticParameterSet>();

            foreach (ExportEntry export in materials)
            {
                if (export.IsA("Material"))
                {
                    staticParamSets.Add((StaticParameterSet)ObjectBinary.From<Material>(export).SM3MaterialResource.ID);
                }
                else if (export.IsA("MaterialInstance") && export.GetProperty<BoolProperty>("bHasStaticPermutationResource"))
                {
                    staticParamSets.Add(ObjectBinary.From<MaterialInstance>(export).SM3StaticParameterSet);
                }
                else if (export.IsA("Terrain"))
                {
                    var terrain = ObjectBinary.From<Terrain>(export);
                    var ids = terrain.CachedTerrainMaterials.Select(x => (StaticParameterSet)x.ID);
                    foreach (var ctm in terrain.CachedTerrainMaterials)
                    {
                        staticParamSets.Add((StaticParameterSet)ctm.ID);
                        foreach (var matid in ctm.MaterialIds)
                        {
                            staticParamSets.Add((StaticParameterSet)matid);
                        }
                    }
                }
            }

            //can happen if list of exports passed in does not contain any materials
            if (staticParamSets.Count is 0)
            {
                return null;
            }
            RefShaderCacheReader.RemoveStaticParameterSetsThatAreInTheGlobalCache(staticParamSets, pcc.Game, gamePathOverride);
            if (staticParamSets.Count is 0)
            {
                return null;
            }

            return GetLocalShaders(staticParamSets, localCache);
        }

        /// <summary>
        /// Fetches a shader cache containing only the parameter sets, from the ref shader cache.
        /// </summary>
        /// <param name="staticParamSets"></param>
        /// <returns></returns>
        public static ShaderCache GetRefShaders(MEGame game, HashSet<StaticParameterSet> staticParamSets, string gamePathOverride = null)
        {
            var tempCache = new ShaderCache
            {
                Shaders = new(),
                MaterialShaderMaps = new(),
                ShaderTypeCRCMap = new(),
                VertexFactoryTypeCRCMap = new()
            };


            foreach (var sps in staticParamSets)
            {
                var msm = RefShaderCacheReader.GetMaterialShaderMap(game, sps, out int FileOffset, gamePathOverride);
                if (msm != null)
                {
                    tempCache.MaterialShaderMaps[msm.StaticParameters] = msm;
                }
            }

            //get the guids for every shader referenced by the MaterialShaderMaps
            var shaderGuids = new HashSet<Guid>();
            foreach (MaterialShaderMap materialShaderMap in tempCache.MaterialShaderMaps.Values)
            {
                foreach ((_, ShaderReference shaderRef) in materialShaderMap.Shaders)
                {
                    shaderGuids.Add(shaderRef.Id);
                }

                foreach (MeshShaderMap meshShaderMap in materialShaderMap.MeshShaderMaps)
                {
                    foreach ((_, ShaderReference shaderRef) in meshShaderMap.Shaders)
                    {
                        shaderGuids.Add(shaderRef.Id);
                    }
                }
            }

            var shaders = RefShaderCacheReader.GetShaders(game, shaderGuids, out var stcrc, out var vfcrc);
            foreach (var sh in shaders)
            {
                tempCache.Shaders.TryAdd(sh.Guid, sh);
            }
            tempCache.ShaderTypeCRCMap = stcrc;
            tempCache.VertexFactoryTypeCRCMap = vfcrc;

            return tempCache;
        }

        public static ShaderCache GetLocalShaders(HashSet<StaticParameterSet> staticParamSets, ExportEntry seekFreeShaderCacheExport)
        {
            var localCache = seekFreeShaderCacheExport.GetBinaryData<ShaderCache>();

            var tempCache = new ShaderCache
            {
                Shaders = new(),
                MaterialShaderMaps = new(),
                ShaderTypeCRCMap = localCache.ShaderTypeCRCMap,
                VertexFactoryTypeCRCMap = localCache.VertexFactoryTypeCRCMap
            };

            //get corresponding MaterialShaderMap for each StaticParameterSet
            foreach ((StaticParameterSet key, MaterialShaderMap msm) in localCache.MaterialShaderMaps)
            {
                if (staticParamSets.Contains(key))
                {
                    tempCache.MaterialShaderMaps.TryAdd(key, msm);
                }
            }

            //get the guids for every shader referenced by the MaterialShaderMaps
            var shaderGuids = new HashSet<Guid>();
            foreach (MaterialShaderMap materialShaderMap in tempCache.MaterialShaderMaps.Values)
            {
                foreach ((_, ShaderReference shaderRef) in materialShaderMap.Shaders)
                {
                    shaderGuids.Add(shaderRef.Id);
                }

                foreach (MeshShaderMap meshShaderMap in materialShaderMap.MeshShaderMaps)
                {
                    foreach ((_, ShaderReference shaderRef) in meshShaderMap.Shaders)
                    {
                        shaderGuids.Add(shaderRef.Id);
                    }
                }
            }
            foreach ((Guid key, Shader shader) in localCache.Shaders)
            {
                if (shaderGuids.Contains(key))
                {
                    tempCache.Shaders.TryAdd(key, shader);
                }
            }

            return tempCache;
        }

        /// <summary>
        /// Adds shaders from the given cache into the target package, creating cache if necessary.
        /// </summary>
        /// <param name="destFile"></param>
        /// <param name="shadersToAdd"></param>
        /// <param name="overwrite">If true, entries already present in the destination cache are replaced with the incoming
        /// version instead of being left alone. Needed to force-refresh a material whose shader map already exists locally
        /// (e.g. from a prior install) but is stale.</param>
        public static void AddShadersToFile(IMEPackage destFile, ShaderCache shadersToAdd, bool overwrite = false)
        {
            const string seekfreeshadercache = "SeekFreeShaderCache";
            var destCacheExport = destFile.FindExport(seekfreeshadercache);

            // We should make sure CRC maps are populated.
            // We could potentially just store these precomputed for performance.
            RefShaderCacheReader.PopulateCRCMaps(destFile.Game, shadersToAdd);

            if (destCacheExport is null)
            {
                destFile.AddExport(new ExportEntry(destFile, 0, seekfreeshadercache, BitConverter.GetBytes(-1), binary: shadersToAdd)
                {
                    Class = destFile.GetEntryOrAddImport("Engine.ShaderCache", "Class"),
                    ObjectFlags = EObjectFlags.LoadForClient | EObjectFlags.LoadForEdit | EObjectFlags.LoadForServer | EObjectFlags.Standalone
                });
                return;
            }

            var destCache = destCacheExport.GetBinaryData<ShaderCache>();

            foreach ((StaticParameterSet key, MaterialShaderMap materialShaderMap) in shadersToAdd.MaterialShaderMaps)
            {
                if (overwrite)
                {
                    destCache.MaterialShaderMaps[key] = materialShaderMap;
                }
                else
                {
                    destCache.MaterialShaderMaps.TryAdd(key, materialShaderMap);
                }
            }

            foreach ((Guid key, Shader shader) in shadersToAdd.Shaders)
            {
                if (overwrite)
                {
                    destCache.Shaders[key] = shader;
                }
                else
                {
                    destCache.Shaders.TryAdd(key, shader);
                }
            }

            destCacheExport.WriteBinary(destCache);
        }

        /// <summary>
        /// For locking shader cache file
        /// </summary>
        private static Lock shaderCacheReaderObj = new();

        /// <param name="localOnly">Treat a material as broken unless the local shader cache has its shader map, ignoring the global (Ref) shader cache</param>
        public static List<ExportEntry> GetBrokenMaterials(IMEPackage pcc, string gamePathOverride = null, bool localOnly = false)
        {
            var brokenMaterials = new List<ExportEntry>();
            if (!pcc.Game.IsMEGame())
            {
                return brokenMaterials;
            }
            var staticParamSetsToMaterialsDict = new Dictionary<StaticParameterSet, List<ExportEntry>>();

            foreach (ExportEntry export in pcc.Exports)
            {
                if (export.IsA("Material"))
                {
                    staticParamSetsToMaterialsDict.AddToListAt((StaticParameterSet)ObjectBinary.From<Material>(export).SM3MaterialResource.ID, export);
                }
                else if (export.IsA("MaterialInstance") && export.GetProperty<BoolProperty>("bHasStaticPermutationResource"))
                {
                    staticParamSetsToMaterialsDict.AddToListAt(ObjectBinary.From<MaterialInstance>(export).SM3StaticParameterSet, export);
                }
                else if (export.IsA("Terrain"))
                {
                    var terrain = ObjectBinary.From<Terrain>(export);
                    foreach(var ctm in terrain.CachedTerrainMaterials)
                    {
                        staticParamSetsToMaterialsDict.AddToListAt((StaticParameterSet)ctm.ID, export);
                        foreach(var matid in ctm.MaterialIds)
                        {
                            staticParamSetsToMaterialsDict.AddToListAt((StaticParameterSet)matid, export);
                        }
                    }
                }
            }
            if (staticParamSetsToMaterialsDict.Count is 0)
            {
                return brokenMaterials;
            }
            HashSet<StaticParameterSet> staticParamSets = staticParamSetsToMaterialsDict.Keys.ToHashSet();

            if (pcc.FindExport("SeekFreeShaderCache") is ExportEntry localCacheExport)
            {
                var localCache = localCacheExport.GetBinaryData<ShaderCache>();
                foreach ((StaticParameterSet key, _) in localCache.MaterialShaderMaps)
                {
                    staticParamSets.Remove(key);
                }
            }

            if (staticParamSets.Count is 0)
            {
                return brokenMaterials;
            }

            if (!localOnly)
            {
                lock (shaderCacheReaderObj)
                {
                    RefShaderCacheReader.RemoveStaticParameterSetsThatAreInTheGlobalCache(staticParamSets, pcc.Game, gamePathOverride);
                }
            }

            foreach (StaticParameterSet staticParamSet in staticParamSets)
            {
                brokenMaterials.AddRange(staticParamSetsToMaterialsDict[staticParamSet]);
            }
            return brokenMaterials;
        }

        public static bool IsMaterialBroken(ExportEntry export, string gamePathOverride = null)
        {
            if (!export.Game.IsMEGame())
                return false; // We can't detect

            var staticParamSetsToMaterialsDict = new Dictionary<StaticParameterSet, List<ExportEntry>>();

            if (export.IsA("Material"))
            {
                staticParamSetsToMaterialsDict.AddToListAt((StaticParameterSet)ObjectBinary.From<Material>(export).SM3MaterialResource.ID, export);
            }
            else if (export.IsA("MaterialInstance") && export.GetProperty<BoolProperty>("bHasStaticPermutationResource"))
            {
                staticParamSetsToMaterialsDict.AddToListAt(ObjectBinary.From<MaterialInstance>(export).SM3StaticParameterSet, export);
            }
            else if (export.IsA("Terrain"))
            {
                var terrain = ObjectBinary.From<Terrain>(export);
                foreach (var ctm in terrain.CachedTerrainMaterials)
                {
                    staticParamSetsToMaterialsDict.AddToListAt((StaticParameterSet)ctm.ID, export);
                    foreach (var matid in ctm.MaterialIds)
                    {
                        staticParamSetsToMaterialsDict.AddToListAt((StaticParameterSet)matid, export);
                    }
                }
            }
            if (staticParamSetsToMaterialsDict.Count is 0)
            {
                return false;
            }
            HashSet<StaticParameterSet> staticParamSets = staticParamSetsToMaterialsDict.Keys.ToHashSet();
            lock (shaderCacheReaderObj)
            {
                RefShaderCacheReader.RemoveStaticParameterSetsThatAreInTheGlobalCache(staticParamSets, export.Game, gamePathOverride);
            }

            if (staticParamSets.Count is 0)
            {
                // All shaders found
                return false;
            }

            if (export.FileRef.FindExport("SeekFreeShaderCache") is ExportEntry localCacheExport)
            {
                var localCache = localCacheExport.GetBinaryData<ShaderCache>();
                foreach ((StaticParameterSet key, _) in localCache.MaterialShaderMaps)
                {
                    staticParamSets.Remove(key);
                }
            }

            return staticParamSets.Any();
        }

        /// <summary>
        /// Creates an empty SeekFreeShaderCache export in the package if it does not exist.
        /// </summary>
        /// <param name="package"></param>
        /// <returns></returns>
        public static ExportEntry CreateShaderCache(this IMEPackage package)
        {
            if (package.FindExport("SeekFreeShaderCache") is { } seekFreeShaderCacheExport)
            {
                // Already exists
                return seekFreeShaderCacheExport;
            }

            var newCache = ShaderCache.Create();
            RefShaderCacheReader.PopulateCRCMaps(package.Game, newCache);
            seekFreeShaderCacheExport = new ExportEntry(package, 0, "SeekFreeShaderCache", BitConverter.GetBytes(-1), binary: newCache)
            {
                Class = package.GetEntryOrAddImport("Engine.ShaderCache", "Class"),
                ObjectFlags = UnrealFlags.EObjectFlags.LoadForClient | UnrealFlags.EObjectFlags.LoadForEdit |
                  UnrealFlags.EObjectFlags.LoadForServer | UnrealFlags.EObjectFlags.Standalone
            };
            package.AddExport(seekFreeShaderCacheExport);
            return seekFreeShaderCacheExport;
        }

        /// <summary>
        /// Copies the shader map used by this material, and its referenced shader files, to local cache and updates the material to use them with a new guid. The material should be renamed to ensure memory collisions do not occur.
        /// </summary>
        /// <param name="material">Material to move shaders to</param>
        /// <param name="cloneIfLocal">Clones the material even if it's already in the local cache</param>
        /// <returns>Guid of the existing shader map if found locally and not cloned; New guid if cloned.</returns>
        /// <exception cref="Exception"></exception>
        public static Guid? CopyRefShadersToLocal(ExportEntry material, bool cloneIfLocal = false)
        {
            StaticParameterSet sps = material.ClassName switch
            {
                "Material" => (StaticParameterSet)ObjectBinary.From<Material>(material).SM3MaterialResource.ID,
                _ => ObjectBinary.From<MaterialInstance>(material).SM3StaticParameterSet
            };
            ShaderCache seekFreeShaderCache;
            Guid newMatGuid;
            //if (material.FileRef.Exports.FirstOrDefault(exp => exp.ClassName == "ShaderCache") is { } seekFreeShaderCacheExport) // Old code. Not sure if there are other shader caches, since this is not ref?

            // Check the local shader cache
            if (material.FileRef.FindExport("SeekFreeShaderCache", "ShaderCache") is { } seekFreeShaderCacheExport)
            {
                seekFreeShaderCache = ObjectBinary.From<ShaderCache>(seekFreeShaderCacheExport);
                if (seekFreeShaderCache.MaterialShaderMaps.TryGetValue(sps, out MaterialShaderMap msm))
                {
                    if (!cloneIfLocal)
                        return sps.BaseMaterialId; // This is the ID of shader

                    Dictionary<Guid, Guid> shaderGuidMap = msm.DeepCopyWithNewGuidsInto(seekFreeShaderCache, out newMatGuid);
                    foreach ((Guid oldGuid, Guid newGuid) in shaderGuidMap)
                    {
                        if (!seekFreeShaderCache.Shaders.TryGetValue(oldGuid, out Shader oldShader))
                        {
                            throw new Exception($"Shader {oldGuid} not found!");
                        }

                        Shader newShader = oldShader.Clone();
                        newShader.Guid = newGuid;
                        seekFreeShaderCache.Shaders.Add(newGuid, newShader);
                    }

                    seekFreeShaderCacheExport.WriteBinary(seekFreeShaderCache);

                    if (material.ClassName == "Material")
                    {
                        var matBin = ObjectBinary.From<Material>(material);
                        matBin.SM3MaterialResource.ID = newMatGuid;
                        material.WriteBinary(matBin);
                    }
                    else
                    {

                        var matBin = ObjectBinary.From<MaterialInstance>(material);
                        matBin.SM3StaticPermutationResource.ID = newMatGuid;
                        material.WriteBinary(matBin);
                    }

                    return newMatGuid;
                }
            }
            else
            {
                // Create SeekFreeShaderCache
                seekFreeShaderCacheExport = new ExportEntry(material.FileRef, 0, "SeekFreeShaderCache", BitConverter.GetBytes(-1), binary: ShaderCache.Create())
                {
                    Class = material.FileRef.GetEntryOrAddImport("Engine.ShaderCache", "Class"),
                    ObjectFlags = UnrealFlags.EObjectFlags.LoadForClient | UnrealFlags.EObjectFlags.LoadForEdit |
                                  UnrealFlags.EObjectFlags.LoadForServer | UnrealFlags.EObjectFlags.Standalone
                };
                material.FileRef.AddExport(seekFreeShaderCacheExport);
                seekFreeShaderCache = ObjectBinary.From<ShaderCache>(seekFreeShaderCacheExport);
            }

            if (!RefShaderCacheReader.IsShaderOffsetsDictInitialized(material.Game))
            {
                // Todo: Callbacks?
                // BusyText = "Calculating Shader offsets\n(May take ~15s)";
            }

            MaterialShaderMap msmFromGlobalCache = RefShaderCacheReader.GetMaterialShaderMap(material.Game, sps, out _);
            if (msmFromGlobalCache != null && material is not null)
            {
                Dictionary<Guid, Guid> shaderGuidMap =
                    msmFromGlobalCache.DeepCopyWithNewGuidsInto(seekFreeShaderCache, out newMatGuid);
                Shader[] shaders = RefShaderCacheReader.GetShaders(material.Game, shaderGuidMap.Keys,
                    out UMultiMap<NameReference, uint> shaderTypeCRCMap,
                    out UMultiMap<NameReference, uint> vertexFactoryTypeCRCMap);
                if (shaders is null)
                {
                    throw new Exception("Unable to retrieve shaders from RefShaderCache");
                }

                foreach (Shader oldShader in shaders)
                {
                    Shader newShader = oldShader.Clone();
                    newShader.Guid = shaderGuidMap[oldShader.Guid];
                    seekFreeShaderCache.Shaders.Add(newShader.Guid, newShader);
                }

                foreach ((NameReference key, uint value) in shaderTypeCRCMap)
                {
                    seekFreeShaderCache.ShaderTypeCRCMap.TryAddUnique(key, value);
                }

                foreach ((NameReference key, uint value) in vertexFactoryTypeCRCMap)
                {
                    seekFreeShaderCache.VertexFactoryTypeCRCMap.TryAddUnique(key, value);
                }

                seekFreeShaderCacheExport.WriteBinary(seekFreeShaderCache);

                if (material.ClassName == "Material")
                {
                    var matBin = ObjectBinary.From<Material>(material);
                    matBin.SM3MaterialResource.ID = newMatGuid;
                    material.WriteBinary(matBin);
                }
                else
                {

                    var matBin = ObjectBinary.From<MaterialInstance>(material);
                    matBin.SM3StaticPermutationResource.ID = newMatGuid;
                    material.WriteBinary(matBin);
                }

                return newMatGuid;
            }

            return null; // Not found
        }

        //if MaterialInstanceConstant, bHasStaticPermutationResource _must_ be true!
        public static (MaterialShaderMap, Shader[]) GetMaterialShaderMapAndShaders(ExportEntry material, params string[] shaderTypes)
            => GetMaterialShaderMapAndShaders(material, (Func<IMEPackage, ShaderCache>)null, shaderTypes);

        /// <param name="material">A Material, or a MaterialInstance with a StaticPermutationResource</param>
        /// <param name="getSeekFreeShaderCache">Gets the parsed SeekFreeShaderCache of a package, or null if it doesn't have one.
        /// For callers that want to avoid re-parsing the same ShaderCache for each material in a package. If null, the package's ShaderCache is parsed.</param>
        /// <param name="shaderTypes">The FLocalVertexFactory shader types to retrieve</param>
        public static (MaterialShaderMap, Shader[]) GetMaterialShaderMapAndShaders(ExportEntry material, Func<IMEPackage, ShaderCache> getSeekFreeShaderCache, params string[] shaderTypes)
            => GetMaterialShaderMapAndShaders(material, getSeekFreeShaderCache, vertexFactoryShaders: true, shaderTypes);

        public static (MaterialShaderMap, Shader[]) GetMaterialShaderMapAndFactoryShaders(ExportEntry material, Func<IMEPackage, ShaderCache> getSeekFreeShaderCache,
            string vertexFactoryType, params string[] shaderTypes)
            => GetMaterialShaderMapAndShaders(material, getSeekFreeShaderCache, true, shaderTypes, vertexFactoryType);

        /// <summary>
        /// Gets shaders that aren't specific to a vertex factory, such as FLightFunctionPixelShader. They're in the material shader map itself, rather than one of its mesh shader maps.
        /// </summary>
        /// <inheritdoc cref="GetMaterialShaderMapAndShaders(ExportEntry, Func{IMEPackage, ShaderCache}, string[])"/>
        public static (MaterialShaderMap, Shader[]) GetMaterialShaderMapAndMaterialShaders(ExportEntry material, Func<IMEPackage, ShaderCache> getSeekFreeShaderCache, params string[] shaderTypes)
            => GetMaterialShaderMapAndShaders(material, getSeekFreeShaderCache, vertexFactoryShaders: false, shaderTypes);

        /// <summary>The key a material's shaders are cached under: a Material's resource ID, or a MaterialInstance's static parameter set</summary>
        public static StaticParameterSet GetShaderMapId(ExportEntry material) => material.ClassName switch
        {
            "Material" or "DecalMaterial" => (StaticParameterSet)ObjectBinary.From<Material>(material).SM3MaterialResource.ID,
            _ => ObjectBinary.From<MaterialInstance>(material).SM3StaticParameterSet
        };

        private static (MaterialShaderMap, Shader[]) GetMaterialShaderMapAndShaders(ExportEntry material, Func<IMEPackage, ShaderCache> getSeekFreeShaderCache, bool vertexFactoryShaders,
            string[] shaderTypes, string vertexFactoryType = "FLocalVertexFactory")
            => GetMaterialShaderMapAndShaders(material.FileRef, GetShaderMapId(material), getSeekFreeShaderCache, vertexFactoryShaders, shaderTypes, vertexFactoryType);

        /// <summary>
        /// Looks up the shader map cached under <paramref name="sps"/>: in <paramref name="package"/>'s SeekFreeShaderCache, then the game's reference shader cache.
        /// For material resources that aren't a material export, such as a terrain's FTerrainMaterialResources (keyed by their ID)
        /// </summary>
        /// <param name="vertexFactoryShaders">Whether <paramref name="shaderTypes"/> are in the <paramref name="vertexFactoryType"/> mesh shader map, rather than the material shader map itself</param>
        public static (MaterialShaderMap, Shader[]) GetMaterialShaderMapAndShaders(IMEPackage package, StaticParameterSet sps, Func<IMEPackage, ShaderCache> getSeekFreeShaderCache,
            bool vertexFactoryShaders, string[] shaderTypes, string vertexFactoryType = "FLocalVertexFactory")
        {
            var shaders = new Shader[shaderTypes.Length];
            ShaderCache seekFreeShaderCache = getSeekFreeShaderCache is not null
                ? getSeekFreeShaderCache(package)
                : package.FindExport("SeekFreeShaderCache", "ShaderCache") is { } seekFreeShaderCacheExport
                    ? ObjectBinary.From<ShaderCache>(seekFreeShaderCacheExport)
                    : null;
            if (seekFreeShaderCache is not null)
            {
                if (seekFreeShaderCache.MaterialShaderMaps.TryGetValue(sps, out MaterialShaderMap msm))
                {
                    if (GetShaderRefs(msm) is { } shaderRefs)
                    {
                        for (int i = 0; i < shaderTypes.Length; i++)
                        {
                            if (shaderRefs.TryGetValue(shaderTypes[i], out ShaderReference shaderRef))
                            {
                                shaders[i] = seekFreeShaderCache.Shaders[shaderRef.Id];
                            }
                        }
                    }
                    return (msm, shaders);
                }
            }

            var shaderGuids = new Guid[shaderTypes.Length];
            MaterialShaderMap materialShaderMap = RefShaderCacheReader.GetMaterialShaderMap(package.Game, sps, out _);
            if (GetShaderRefs(materialShaderMap) is { } refs)
            {
                for (int i = 0; i < shaderTypes.Length; i++)
                {
                    if (refs.TryGetValue(shaderTypes[i], out ShaderReference shaderRef))
                    {
                        shaderGuids[i] = shaderRef.Id;
                    }
                }
                RefShaderCacheReader.GetShaders(package.Game, shaderGuids, out _, out _)?.CopyTo(shaders, 0);
            }
            return (materialShaderMap, shaders);

            UMultiMap<NameReference, ShaderReference> GetShaderRefs(MaterialShaderMap shaderMap)
            {
                //the reference shader cache has no shader map for these static parameters: the material has no shaders
                if (shaderMap is null)
                {
                    return null;
                }
                if (!vertexFactoryShaders)
                {
                    return shaderMap.Shaders;
                }
                foreach (MeshShaderMap meshShaderMap in shaderMap.MeshShaderMaps)
                {
                    if (meshShaderMap.VertexFactoryType.Name == vertexFactoryType)
                    {
                        return meshShaderMap.Shaders;
                    }
                }
                return null;
            }
        }
    }
}
