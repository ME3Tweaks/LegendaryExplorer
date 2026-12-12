using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorerCore.Shaders
{
    public sealed partial class MaterialShaderCompiler
    {
        /// <summary>
        /// UV mapping for one <c>UTerrainMaterial</c> layer, mirroring UE3's <c>FTerrainMaterialCompiler::TextureCoordinate</c>:
        /// selects <c>TexCoords[2]</c> (XY), <c>TexCoords[3]</c> (XZ), or <c>TexCoords[4]</c> (YZ) and transforms by
        /// <see cref="UvTransform"/>.
        /// </summary>
        public sealed class TerrainMaterialMapping
        {
            public ETerrainMappingType MappingType { get; }
            public Matrix4x4 LocalToMapping { get; }

            public static TerrainMaterialMapping Default { get; } = FromParameters(ETerrainMappingType.TMT_Auto, 4f, 0f, 0f, 0f);

            public TerrainMaterialMapping(ETerrainMappingType mappingType, Matrix4x4 localToMapping)
            {
                MappingType = mappingType;
                LocalToMapping = localToMapping;
            }

            /// <summary>
            /// <c>LocalToMapping</c> without <c>UpdateMappingTransform</c>'s base direction: the scale, rotation and pans the compiler applies to the
            /// mapping type's texture coordinates (LE1 RVA 0x60EBD0 reads them from the terrain material's values, as UE3 does)
            /// </summary>
            public Matrix4x4 UvTransform => Matrix4x4.Transpose(BaseDirection(MappingType)) * LocalToMapping;

            //UTerrainMaterial::UpdateMappingTransform's: XZ and YZ swap rows of the scaled and rotated transform
            private static Matrix4x4 BaseDirection(ETerrainMappingType mappingType) => mappingType switch
            {
                ETerrainMappingType.TMT_XZ => new Matrix4x4(1, 0, 0, 0, 0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 1),
                ETerrainMappingType.TMT_YZ => new Matrix4x4(0, 0, 1, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1),
                _ => Matrix4x4.Identity
            };

            /// <summary>Computes <c>LocalToMapping</c> as <c>UTerrainMaterial::UpdateMappingTransform</c> does.</summary>
            public static TerrainMaterialMapping FromParameters(ETerrainMappingType mappingType = ETerrainMappingType.TMT_Auto,
                float mappingScale = 4f, float mappingRotation = 0f, float mappingPanU = 0f, float mappingPanV = 0f)
            {
                // (UTerrainMaterial::UpdateMappingTransform: a scale of 0 is 1's)
                float invScale = mappingScale != 0f ? 1f / mappingScale : 1f;
                float radians = mappingRotation * (MathF.PI / 180f);
                float cos = MathF.Cos(radians);
                float sin = MathF.Sin(radians);
                // Scale(1/scale) * RotationZ(-rot) * Translation(panU, panV, 0) matching cooked UE3 LocalToMapping:
                // XPlane = (cos/scale, -sin/scale, 0, 0), YPlane = (sin/scale, cos/scale, 0, 0), ZPlane = (0, 0, 1/scale, 0), WPlane = (panU, panV, 0, 1)
                var matrix = new Matrix4x4(
                    cos * invScale, -sin * invScale, 0f, 0f,
                    sin * invScale, cos * invScale, 0f, 0f,
                    0f, 0f, invScale, 0f,
                    mappingPanU, mappingPanV, 0f, 1f);
                return new TerrainMaterialMapping(mappingType, BaseDirection(mappingType) * matrix);
            }

            /// <summary>Reads mapping settings from a <c>TerrainMaterial</c> property collection, preferring stored <c>LocalToMapping</c>.</summary>
            public static TerrainMaterialMapping FromProperties(PropertyCollection properties)
            {
                ArgumentNullException.ThrowIfNull(properties);
                var mappingType = ETerrainMappingType.TMT_Auto;
                if (properties.GetProp<EnumProperty>("MappingType")?.Value.Name is { } typeName &&
                    Enum.TryParse<ETerrainMappingType>(typeName, out var parsed))
                {
                    mappingType = parsed;
                }

                if (properties.GetProp<StructProperty>("LocalToMapping") is { } matrixProp && TryReadMatrix(matrixProp, out var matrix))
                {
                    return new TerrainMaterialMapping(mappingType, matrix);
                }

                float scale = properties.GetProp<FloatProperty>("MappingScale")?.Value ?? 4f;
                float rotation = properties.GetProp<FloatProperty>("MappingRotation")?.Value ?? 0f;
                float panU = properties.GetProp<FloatProperty>("MappingPanU")?.Value ?? 0f;
                float panV = properties.GetProp<FloatProperty>("MappingPanV")?.Value ?? 0f;
                return FromParameters(mappingType, scale, rotation, panU, panV);
            }

            public static TerrainMaterialMapping FromExport(ExportEntry terrainMaterial)
            {
                ArgumentNullException.ThrowIfNull(terrainMaterial);
                if (!terrainMaterial.IsA("TerrainMaterial"))
                    throw new ArgumentException($"Expected a TerrainMaterial export, got {terrainMaterial.ClassName}.", nameof(terrainMaterial));
                return FromProperties(terrainMaterial.GetProperties());
            }

            private static bool TryReadMatrix(StructProperty matrixProp, out Matrix4x4 matrix)
            {
                matrix = Matrix4x4.Identity;
                if (matrixProp.GetProp<StructProperty>("XPlane") is not { } x ||
                    matrixProp.GetProp<StructProperty>("YPlane") is not { } y ||
                    matrixProp.GetProp<StructProperty>("ZPlane") is not { } z ||
                    matrixProp.GetProp<StructProperty>("WPlane") is not { } w)
                    return false;

                matrix = new Matrix4x4(
                    Read(x, "X"), Read(x, "Y"), Read(x, "Z"), Read(x, "W"),
                    Read(y, "X"), Read(y, "Y"), Read(y, "Z"), Read(y, "W"),
                    Read(z, "X"), Read(z, "Y"), Read(z, "Z"), Read(z, "W"),
                    Read(w, "X"), Read(w, "Y"), Read(w, "Z"), Read(w, "W"));
                return true;

                static float Read(StructProperty plane, string name) => plane.GetProp<FloatProperty>(name)?.Value ?? 0f;
            }
        }

        /// <summary>
        /// One resolved weighted layer in a <see cref="ResolvedTerrainCompilationInput"/>, corresponding to an
        /// <c>FTerrainWeightedMaterial</c> entry in <c>ATerrain::WeightedMaterials</c>.
        /// </summary>
        public sealed class ResolvedTerrainLayer
        {
            /// <summary>Zero-based index in <c>ATerrain::WeightedMaterials</c>; selects weight map <c>LayerIndex / 4</c> and BGRA channel <c>LayerIndex % 4</c>.</summary>
            public int LayerIndex { get; }
            /// <summary>Object name of the <c>UTerrainMaterial</c> (used in <c>MaterialShaderMap.FriendlyName</c>).</summary>
            public string TerrainMaterialName { get; }
            public TerrainMaterialMapping Mapping { get; }
            /// <summary>Resolved base <c>Material</c> (and optional static parameter set if the layer points to a <c>MaterialInstance</c>); may be null if unassigned.</summary>
            public ResolvedMaterialCompilationInput MaterialInput { get; }
            public bool Highlighted { get; }
            public LinearColor HighlightColor { get; }
            /// <summary>
            /// Base material resource ID recorded in <see cref="TerrainMaterialResource.MaterialIds"/>: null if the layer has no material, <see cref="Guid.Empty"/>
            /// if its material has no base material.
            /// </summary>
            public Guid? BaseMaterialId { get; }

            public ResolvedTerrainLayer(int layerIndex, string terrainMaterialName, TerrainMaterialMapping mapping,
                ResolvedMaterialCompilationInput materialInput, bool highlighted = false, LinearColor? highlightColor = null,
                Guid? baseMaterialId = null)
            {
                if (layerIndex < 0 || layerIndex >= 64)
                    throw new ArgumentOutOfRangeException(nameof(layerIndex), "Terrain layer index must be in [0, 63].");
                ArgumentException.ThrowIfNullOrWhiteSpace(terrainMaterialName);
                LayerIndex = layerIndex;
                TerrainMaterialName = terrainMaterialName;
                Mapping = mapping ?? TerrainMaterialMapping.Default;
                MaterialInput = materialInput;
                Highlighted = highlighted;
                HighlightColor = highlightColor ?? LinearColor.Black;
                BaseMaterialId = baseMaterialId;
            }
        }

        /// <summary>
        /// Resolved compilation boundary for one <c>FTerrainMaterialResource</c> (one active layer-combination mask on a
        /// <c>Terrain</c> actor). Mirrors <see cref="ResolvedMaterialCompilationInput"/>: the caller resolves layer
        /// packages, material instances, and placeholder/default material exports before constructing the compiler.
        /// </summary>
        public sealed class ResolvedTerrainCompilationInput
        {
            public MEGame Game { get; }
            public TerrainMaterialMask Mask { get; }
            /// <summary>Active layers selected by <see cref="Mask"/>, in ascending <see cref="ResolvedTerrainLayer.LayerIndex"/> order.</summary>
            public IReadOnlyList<ResolvedTerrainLayer> ActiveLayers { get; }
            /// <summary>Optional layer overriding <c>MP_Normal</c> when <c>Terrain.NormalMapLayer</c> is in range.</summary>
            public ResolvedTerrainLayer NormalMapOverrideLayer { get; }
            public bool EnableSpecular { get; }
            public bool MorphingEnabled { get; }
            public bool MorphingGradientsEnabled { get; }
            /// <summary>Placeholder texture for <c>TWeightMap*</c> parameters (<c>EngineMaterials.WeightMapPlaceholderTexture</c>); required when <see cref="ActiveLayers"/> has more than one layer.</summary>
            public IEntry WeightMapPlaceholderTexture { get; }
            /// <summary>Fallback material compiled when <see cref="ActiveLayers"/> is empty (e.g. <c>Mask.BitMask == 0</c>) or a layer has no material (<c>EngineMaterials.DefaultMaterial</c>).</summary>
            public ResolvedMaterialCompilationInput FallbackMaterialInput { get; }
            /// <summary>Native <c>FTerrainMaterialResource::GetFriendlyName</c> format: <c>TerrainMaterialResource:LayerA+LayerB</c>.</summary>
            public string FriendlyName { get; }

            public ResolvedTerrainCompilationInput(MEGame game, TerrainMaterialMask mask, IReadOnlyList<ResolvedTerrainLayer> activeLayers,
                bool enableSpecular = false, bool morphingEnabled = false, bool morphingGradientsEnabled = false,
                IEntry weightMapPlaceholderTexture = null, ResolvedMaterialCompilationInput fallbackMaterialInput = null,
                ResolvedTerrainLayer normalMapOverrideLayer = null)
            {
                if (!IsSupportedGame(game))
                    throw new ArgumentException($"Only LE1, LE2, LE3 and LMP terrain materials are supported, not {game}.", nameof(game));
                ArgumentNullException.ThrowIfNull(mask);
                ArgumentNullException.ThrowIfNull(activeLayers);
                if (mask.NumBits < 0 || mask.NumBits > 64)
                    throw new ArgumentOutOfRangeException(nameof(mask), "Terrain mask NumBits must be in [0, 64].");

                var ordered = new ResolvedTerrainLayer[activeLayers.Count];
                for (int i = 0; i < activeLayers.Count; i++)
                {
                    ordered[i] = activeLayers[i] ?? throw new ArgumentException("Terrain layers cannot be null.", nameof(activeLayers));
                }
                Array.Sort(ordered, static (a, b) => a.LayerIndex.CompareTo(b.LayerIndex));

                var seenIndices = new HashSet<int>();
                ulong computedMask = 0;
                foreach (var layer in ordered)
                {
                    if (layer.LayerIndex >= mask.NumBits)
                        throw new ArgumentException($"Terrain layer index {layer.LayerIndex} must be less than TerrainMaterialMask.NumBits ({mask.NumBits}).", nameof(activeLayers));
                    if (!seenIndices.Add(layer.LayerIndex))
                        throw new ArgumentException($"Duplicate terrain layer index {layer.LayerIndex}.", nameof(activeLayers));
                    if (layer.MaterialInput != null && !IsSameGameFamily(layer.MaterialInput.BaseMaterial.Game, game))
                        throw new ArgumentException($"Layer {layer.TerrainMaterialName} material game {layer.MaterialInput.BaseMaterial.Game} does not match {game}.", nameof(activeLayers));
                    computedMask |= 1UL << layer.LayerIndex;
                }
                if (computedMask != mask.BitMask)
                    throw new ArgumentException($"Active layer indices (mask 0x{computedMask:X}) do not match TerrainMaterialMask.BitMask (0x{mask.BitMask:X}).", nameof(activeLayers));
                if (ordered.Length > 1 && weightMapPlaceholderTexture == null)
                    throw new ArgumentException("Multi-layer terrain compilation requires a WeightMapPlaceholderTexture reference (EngineMaterials.WeightMapPlaceholderTexture).", nameof(weightMapPlaceholderTexture));
                if (weightMapPlaceholderTexture != null && !weightMapPlaceholderTexture.IsA("Texture2D") && !weightMapPlaceholderTexture.IsA("TextureRenderTarget2D"))
                    throw new ArgumentException("WeightMapPlaceholderTexture must be a 2D texture reference.", nameof(weightMapPlaceholderTexture));
                if (weightMapPlaceholderTexture != null && !IsSameGameFamily(weightMapPlaceholderTexture.Game, game))
                    throw new ArgumentException($"WeightMapPlaceholderTexture game {weightMapPlaceholderTexture.Game} does not match {game}.", nameof(weightMapPlaceholderTexture));
                if (fallbackMaterialInput != null && !IsSameGameFamily(fallbackMaterialInput.BaseMaterial.Game, game))
                    throw new ArgumentException($"Fallback material game {fallbackMaterialInput.BaseMaterial.Game} does not match {game}.", nameof(fallbackMaterialInput));
                if (normalMapOverrideLayer?.MaterialInput != null && !IsSameGameFamily(normalMapOverrideLayer.MaterialInput.BaseMaterial.Game, game))
                    throw new ArgumentException($"Normal-map override layer game {normalMapOverrideLayer.MaterialInput.BaseMaterial.Game} does not match {game}.", nameof(normalMapOverrideLayer));

                Game = game;
                Mask = new TerrainMaterialMask { NumBits = mask.NumBits, BitMask = mask.BitMask };
                ActiveLayers = Array.AsReadOnly(ordered);
                NormalMapOverrideLayer = normalMapOverrideLayer;
                EnableSpecular = enableSpecular;
                MorphingEnabled = morphingEnabled;
                MorphingGradientsEnabled = morphingGradientsEnabled;
                WeightMapPlaceholderTexture = weightMapPlaceholderTexture;
                FallbackMaterialInput = fallbackMaterialInput;
                FriendlyName = "TerrainMaterialResource:" + string.Join("+", ordered.Select(l => l.TerrainMaterialName));
            }
        }

        /// <summary>
        /// One layer material entry discovered from <c>ATerrain::Layers</c> in <c>ATerrain::CacheWeightMaps</c> order
        /// (layers last-to-first, skipping hidden layers, each setup's filtered materials in order, deduplicated per
        /// <c>TerrainMaterial</c> + <c>Highlighted</c>).
        /// </summary>
        public sealed record TerrainWeightedLayerEntry(int LayerIndex, ExportEntry TerrainMaterial, ExportEntry Material,
            bool Highlighted, LinearColor HighlightColor);

        /// <summary>
        /// Enumerates a <c>Terrain</c> actor's weighted layer materials in UE3's <c>ATerrain::CacheWeightMaps</c> order.
        /// Mirrors <c>FTerrainFilteredMaterial::BuildWeightMap</c> without depending on UI or heightfield types.
        /// </summary>
        /// <param name="terrainProperties">The terrain's properties to read its <c>Layers</c> from instead of its export's (an unsaved edit of them), or null</param>
        /// <param name="setupTerrainMaterials">
        /// The terrain materials of a layer setup's <c>Materials</c>, in order, to read instead of its export's (an unsaved edit of them: entries of any
        /// package, null for a filtered material without one), or null for its export's; null to read every setup's own
        /// </param>
        /// <param name="layerSetupEntry">
        /// The entry a layer's <c>Setup</c> reference is of, in place of the terrain's package's entry at that index (an editor's new setup, not in the
        /// package yet: an entry of any package), or null for the package's
        /// </param>
        public static IReadOnlyList<TerrainWeightedLayerEntry> EnumerateTerrainWeightedLayers(ExportEntry terrainExport,
            Func<IEntry, ExportEntry> resolveEntry, out IReadOnlyList<string> errors, PropertyCollection terrainProperties = null,
            Func<ExportEntry, IReadOnlyList<IEntry>> setupTerrainMaterials = null, Func<int, IEntry> layerSetupEntry = null)
        {
            ArgumentNullException.ThrowIfNull(terrainExport);
            ArgumentNullException.ThrowIfNull(resolveEntry);
            if (!terrainExport.IsA("Terrain"))
                throw new ArgumentException($"Expected a Terrain export, got {terrainExport.ClassName}.", nameof(terrainExport));

            var result = new List<TerrainWeightedLayerEntry>();
            var errorList = new List<string>();
            var layers = terrainProperties is null ? terrainExport.GetProperty<ArrayProperty<StructProperty>>("Layers")
                : terrainProperties.GetProp<ArrayProperty<StructProperty>>("Layers");
            if (layers != null)
            {
                for (int layerIndex = layers.Count - 1; layerIndex >= 0; layerIndex--)
                {
                    var layer = layers[layerIndex];
                    if (layer.GetProp<BoolProperty>("Hidden")?.Value is true) continue;
                    if (layer.GetProp<ObjectProperty>("Setup") is not { Value: not 0 } setupProp) continue;
                    var setup = Resolve(layerSetupEntry is null ? terrainExport.FileRef.GetEntry(setupProp.Value) : layerSetupEntry(setupProp.Value), setupProp.Value,
                        $"layer {layerIndex}'s setup", "TerrainLayerSetup");
                    if (setup == null) continue;
                    bool highlighted = layer.GetProp<BoolProperty>("Highlighted")?.Value ?? false;
                    LinearColor highlightColor = ReadHighlightColor(layer.GetProp<StructProperty>("HighlightColor"));
                    // (each filtered material's TerrainMaterial: one without weights nothing)
                    var terrainMaterials = setupTerrainMaterials?.Invoke(setup)?.Where(e => e != null).Select(e => (Entry: e, e.UIndex))
                        ?? ((IEnumerable<StructProperty>)setup.GetProperty<ArrayProperty<StructProperty>>("Materials") ?? [])
                            .Select(f => f.GetProp<ObjectProperty>("Material")?.Value ?? 0).Where(u => u != 0).Select(u => (Entry: setup.FileRef.GetEntry(u), UIndex: u));
                    foreach (var (tmEntry, tmIndex) in terrainMaterials)
                    {
                        var tm = Resolve(tmEntry, tmIndex, $"a material of {setup.InstancedFullPath}", "TerrainMaterial");
                        if (tm == null) continue;
                        // FTerrainFilteredMaterial::BuildWeightMap merges by Material and Highlighted, keeping the first entry's HighlightColor
                        if (result.Any(m => string.Equals(m.TerrainMaterial.InstancedFullPath, tm.InstancedFullPath, StringComparison.OrdinalIgnoreCase) &&
                            m.Highlighted == highlighted)) continue;
                        ExportEntry mat = tm.GetProperty<ObjectProperty>("Material") is { Value: not 0 } matProp
                            ? Resolve(tm.FileRef.GetEntry(matProp.Value), matProp.Value, $"the material of {tm.InstancedFullPath}", "MaterialInterface")
                            : null;
                        result.Add(new TerrainWeightedLayerEntry(result.Count, tm, mat, highlighted, highlightColor));
                    }
                }
            }
            errors = errorList.AsReadOnly();
            return result.AsReadOnly();

            ExportEntry Resolve(IEntry entry, int uIndex, string what, string expectedClass)
            {
                ExportEntry export = entry == null ? null : resolveEntry(entry);
                if (export == null)
                {
                    errorList.Add($"{what} ({entry?.InstancedFullPath ?? uIndex.ToString()}) could not be resolved.");
                    return null;
                }
                if (!export.IsA(expectedClass))
                {
                    errorList.Add($"{what} ({export.InstancedFullPath}) is a {export.ClassName}, expected {expectedClass}.");
                    return null;
                }
                return export;
            }

            static LinearColor ReadHighlightColor(StructProperty colorProp)
            {
                if (colorProp == null) return LinearColor.Black;
                return new LinearColor(
                    NativeColorByteToLinear(colorProp.GetProp<ByteProperty>("R")?.Value ?? 0),
                    NativeColorByteToLinear(colorProp.GetProp<ByteProperty>("G")?.Value ?? 0),
                    NativeColorByteToLinear(colorProp.GetProp<ByteProperty>("B")?.Value ?? 0),
                    (colorProp.GetProp<ByteProperty>("A")?.Value ?? 0) / 255f);
            }
        }

        public ResolvedTerrainCompilationInput TerrainCompilationInput { get; }
        public bool IsTerrainCompiler => TerrainCompilationInput != null;
        internal MEGame TargetGame => TerrainCompilationInput?.Game ?? material.Game;

        public MaterialShaderCompiler(ResolvedTerrainCompilationInput terrainInput,
            Func<ImportEntry, ExportEntry> resolveTextureImport = null,
            Func<IEntry, TextureCompilationMetadata> getTextureMetadata = null,
            Func<IEntry, IReadOnlyList<IEntry>> getFontTexturePages = null,
            Func<string, string, IEntry> resolveDefaultObject = null)
        {
            TerrainCompilationInput = terrainInput ?? throw new ArgumentNullException(nameof(terrainInput));
            this.resolveTextureImport = resolveTextureImport;
            this.getTextureMetadata = getTextureMetadata;
            this.getFontTexturePages = getFontTexturePages;
            this.resolveDefaultObject = resolveDefaultObject;
        }

        /// <summary>
        /// Native <c>FTerrainMaterialResource::ShouldCache</c>: selects the single terrain vertex factory matching
        /// <c>ATerrain::bMorphingEnabled</c> and <c>ATerrain::bMorphingGradientsEnabled</c>.
        /// </summary>
        private bool TerrainResourceShouldCache(ShaderCompileTarget target)
        {
            if (target.VertexFactoryTypeName == null) return false;
            if (TerrainCompilationInput.MorphingEnabled)
            {
                return TerrainCompilationInput.MorphingGradientsEnabled
                    ? target.VertexFactoryTypeName == "FTerrainFullMorphVertexFactory"
                    : target.VertexFactoryTypeName == "FTerrainMorphVertexFactory";
            }
            return target.VertexFactoryTypeName == "FTerrainVertexFactory";
        }

        private static ShouldCacheMaterialContext BuildTerrainShouldCacheMaterialContext() => new(
            IsUnlit: false,
            IsMasked: false,
            IsSpecialEngineMaterial: false,
            UsesLitTranslucencyDepthPass: false,
            UsesSurfaceTranslucencyDepthPass: false,
            CastLitTranslucencyShadowAsMasked: false,
            HasWorldPositionOffset: false,
            UsedWithStaticLighting: true,
            BlendMode: EBlendMode.BLEND_Opaque,
            IsTerrainMaterial: true,
            DecalFactoryFallback: false);

        private static IReadOnlyDictionary<string, string> BuildTerrainMaterialMacros(MaterialResource resource,
            bool usesVertexColor, uint usingTransforms, bool usesLightmapUVs)
        {
            var macros = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["MATERIALBLENDING_SOLID"] = "1",
                ["MATERIAL_LIGHTINGMODEL_PHONG"] = "1"
            };
            if (usesVertexColor) macros.Add("MATERIAL_USES_VERTEX_COLOR", "1");
            if (((resource.UsingTransforms | usingTransforms) & 0x7) != 0) macros.Add("WORLD_COORDS", "1");
            if (((resource.UsingTransforms | usingTransforms) & 0x8) != 0) macros.Add("WORLD_POS", "1");
            if (usesLightmapUVs) macros.Add("LIGHTMAP_UV_ACCESS", "1");
            return macros;
        }

        /// <summary>
        /// UE3 <c>UTerrainWeightMapTexture</c> is <c>PF_A8R8G8B8</c> (BGRA in memory), so HLSL <c>tex2D</c>
        /// returns layer <c>i % 4</c> in channel order: 0 = B (.z), 1 = G (.y), 2 = R (.x), 3 = A (.w).
        /// </summary>
        private static (bool R, bool G, bool B, bool A) TerrainWeightMapChannelMask(int layerIndex) => (layerIndex % 4) switch
        {
            0 => (false, false, true, false),
            1 => (false, true, false, false),
            2 => (true, false, false, false),
            _ => (false, false, false, true)
        };
    }
}
