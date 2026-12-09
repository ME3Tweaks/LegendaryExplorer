using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using LegendaryExplorer.Tools.LevelEditor;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Compiler = LegendaryExplorerCore.Shaders.MaterialShaderCompiler;

namespace LegendaryExplorer.Lightmaps.Game;

/// <summary>
/// What a terrain's weighted materials' weights are made from, as ATerrain::CacheWeightMaps makes them (LE1 RVA 0x5EF110, LE2 0x7F6170, LE3 0x7EF680),
/// which the game does at every load: its Layers, last to first, each taking its alpha map's share of the weight still unclaimed (layer 0 all of it), its
/// setup's filtered materials claiming what their filters pass (FTerrainFilteredMaterial::BuildWeightMap: LE1 RVA 0x5ED7D0, LE2 0x7F4830, LE3 0x7EDD40), and
/// the rest returning to the layers below. A vertex's weights depend only on its own alpha values, the heights around it and the terrain's transform
/// </summary>
public sealed class TerrainWeightMaps
{
    /// <summary>FFilterLimit: a test against a noisy threshold, when it's enabled</summary>
    public readonly record struct FilterLimit(bool Enabled, float Base, float NoiseScale, float NoiseAmount)
    {
        public bool TestGreater(int x, int y, float value) => Enabled && TerrainNoise.TestGreater(Base, NoiseScale, NoiseAmount, x, y, value);
        public bool TestLess(int x, int y, float value) => Enabled && !TerrainNoise.TestGreater(Base, NoiseScale, NoiseAmount, x, y, value);
    }

    /// <summary>
    /// An FTerrainFilteredMaterial: the weighted material it adds to (an index into the terrain's weighted materials, <see cref="TerrainLayerMaterials"/>'
    /// numbering), its noise, height and slope filters and its alpha
    /// </summary>
    public sealed record FilteredMaterial(int Weighted, bool UseNoise, float NoiseScale, float NoisePercent, FilterLimit MinHeight, FilterLimit MaxHeight,
        FilterLimit MinSlope, FilterLimit MaxSlope, float Alpha)
    {
        public bool IsFiltered => UseNoise || MinHeight.Enabled || MaxHeight.Enabled || MinSlope.Enabled || MaxSlope.Enabled;
    }

    /// <summary>A terrain layer: its alpha map (-1 for none: weight 0), and its setup's filtered materials (none if it's hidden or has no setup)</summary>
    public sealed record Layer(int AlphaMapIndex, IReadOnlyList<FilteredMaterial> Materials);

    public IReadOnlyList<Layer> Layers { get; }
    public int WeightedCount { get; }
    /// <summary>Whether any material's weight depends on the heights or noise, not only the alpha maps</summary>
    public bool UsesFilters => Layers.Any(l => l.Materials.Any(m => m.IsFiltered));
    /// <summary>Whether any material's weight depends on the heights (and so on the terrain's transform)</summary>
    public bool UsesHeights => Layers.Any(l => l.Materials.Any(m => m.MinHeight.Enabled || m.MaxHeight.Enabled || m.MinSlope.Enabled || m.MaxSlope.Enabled));

    public TerrainWeightMaps(IReadOnlyList<Layer> layers, int weightedCount)
    {
        Layers = layers;
        WeightedCount = weightedCount;
    }

    /// <summary>
    /// Reads a terrain's layers from <paramref name="terrain"/> (its properties, as they're drawn), numbering their materials as <paramref name="weighted"/>
    /// does (<see cref="Compiler.EnumerateTerrainWeightedLayers"/>' TerrainMaterial and Highlighted, read from the same properties): one entry per
    /// TerrainMaterial and highlight
    /// </summary>
    /// <param name="setupMaterials">A layer setup's Materials as an unsaved edit has them, or null for its export's; null to read every setup's own</param>
    /// <param name="setupEntry">The entry a layer's Setup reference is of (<see cref="Compiler.EnumerateTerrainWeightedLayers"/>' layerSetupEntry), or null for <paramref name="package"/>'s</param>
    public static TerrainWeightMaps Read(IMEPackage package, PropertyCollection terrain, IReadOnlyList<(ExportEntry TerrainMaterial, bool Highlighted)> weighted,
        Func<IEntry, ExportEntry> resolve, Func<ExportEntry, IReadOnlyList<TerrainFilteredMaterialSettings>> setupMaterials = null, Func<int, IEntry> setupEntry = null)
    {
        setupEntry ??= package.GetEntry;
        var layers = new List<Layer>();
        foreach (var layer in (IEnumerable<StructProperty>)terrain.GetProp<ArrayProperty<StructProperty>>("Layers") ?? [])
        {
            int alphaMap = layer.GetProp<IntProperty>("AlphaMapIndex")?.Value ?? -1;
            bool highlighted = layer.GetProp<BoolProperty>("Highlighted")?.Value ?? false;
            var materials = new List<FilteredMaterial>();
            if (layer.GetProp<BoolProperty>("Hidden")?.Value != true && layer.GetProp<ObjectProperty>("Setup") is { Value: not 0 } setupReference
                && setupEntry(setupReference.Value) is { } layerSetup && resolve(layerSetup) is { } setup)
            {
                foreach (var filtered in setupMaterials?.Invoke(setup) ?? TerrainLayerSetupMaterials(setup))
                {
                    // (one without a TerrainMaterial weights nothing: BuildWeightMap returns at once)
                    if (filtered.TerrainMaterial is not { } tm) continue;
                    int index = -1;
                    for (int i = 0; i < weighted.Count; i++)
                        if (weighted[i].Highlighted == highlighted && string.Equals(weighted[i].TerrainMaterial.InstancedFullPath, tm.InstancedFullPath, StringComparison.OrdinalIgnoreCase))
                        {
                            index = i;
                            break;
                        }
                    if (index < 0) continue;
                    materials.Add(new FilteredMaterial(index, filtered.UseNoise, filtered.NoiseScale, filtered.NoisePercent, filtered.MinHeight,
                        filtered.MaxHeight, filtered.MinSlope, filtered.MaxSlope, filtered.Alpha));
                }
            }
            layers.Add(new Layer(alphaMap, materials));
        }
        return new TerrainWeightMaps(layers, weighted.Count);
    }

    /// <summary>A layer setup's Materials, as its export has them</summary>
    public static IReadOnlyList<TerrainFilteredMaterialSettings> TerrainLayerSetupMaterials(ExportEntry setup) =>
        ((IEnumerable<StructProperty>)setup.GetProperty<ArrayProperty<StructProperty>>("Materials") ?? [])
        .Select(m => TerrainFilteredMaterialSettings.Read(m, setup.FileRef)).ToList();

    /// <summary>Why the weights can't be made from <paramref name="alphaMaps"/>, or null: a layer's alpha map index is out of range, or an alpha map isn't one per vertex</summary>
    public string Problem(AlphaMap[] alphaMaps, int vertexCount)
    {
        for (int i = 1; i < Layers.Count; i++)
            if (Layers[i].AlphaMapIndex != -1 && (uint)Layers[i].AlphaMapIndex >= (uint)alphaMaps.Length)
                return $"layer {i}'s alpha map ({Layers[i].AlphaMapIndex}) isn't one of the terrain's {alphaMaps.Length}";
        for (int i = 0; i < alphaMaps.Length; i++)
            if (alphaMaps[i].Data?.Length != vertexCount) return $"alpha map {i} has {alphaMaps[i].Data?.Length ?? 0} values for {vertexCount} vertices";
        return null;
    }

    /// <summary>
    /// Makes the weights of the vertices in <paramref name="region"/> into <paramref name="weights"/> (one array per weighted material, a byte per vertex,
    /// rows of the height field's width), from <paramref name="alphaMaps"/>, the height field's heights, and <paramref name="localToWorld"/> (the terrain's
    /// transform, which places the vertices the height and slope filters test). The alpha maps must have no <see cref="Problem"/>
    /// </summary>
    public void Compute(TerrainHeightField field, AlphaMap[] alphaMaps, Matrix4x4 localToWorld, TerrainRegion region, byte[][] weights)
    {
        int width = field.NumVerticesX;
        // (the game's 1/255, which it multiplies by)
        const float inverse255 = 1f / 255;
        for (int y = region.MinY; y <= region.MaxY; y++)
        for (int x = region.MinX; x <= region.MaxX; x++)
        {
            int index = y * width + x;
            foreach (var weight in weights) weight[index] = 0;
            byte unclaimed = 255;
            bool placed = false;
            Vector3 vertex = default;
            float slope = 0;
            bool sloped = false;
            for (int l = Layers.Count - 1; l >= 0; l--)
            {
                var layer = Layers[l];
                float layerAlpha = l == 0 ? 1 : layer.AlphaMapIndex < 0 ? 0 : alphaMaps[layer.AlphaMapIndex].Data[index] * inverse255;
                byte layerWeight = Clamp((int)(unclaimed * layerAlpha));
                unclaimed -= layerWeight;
                foreach (var material in layer.Materials)
                {
                    if (layerWeight == 0) break;
                    if (material.MinSlope.Enabled || material.MaxSlope.Enabled || material.MinHeight.Enabled || material.MaxHeight.Enabled)
                    {
                        if (!placed)
                        {
                            vertex = WorldVertex(field, x, y, localToWorld);
                            placed = true;
                        }
                        if (material.MaxSlope.Enabled || material.MinSlope.Enabled)
                        {
                            if (!sloped)
                            {
                                slope = Slope(field, x, y, vertex, localToWorld);
                                sloped = true;
                            }
                            if (material.MaxSlope.TestGreater(x, y, slope) || material.MinSlope.TestLess(x, y, slope)) continue;
                        }
                        if ((material.MaxHeight.Enabled || material.MinHeight.Enabled)
                            && (material.MaxHeight.TestGreater(x, y, vertex.Z) || material.MinHeight.TestLess(x, y, vertex.Z))) continue;
                    }
                    if (material.UseNoise && !TerrainNoise.TestGreater(0.5f, material.NoiseScale, 1, x, y, material.NoisePercent)) continue;
                    // (byte arithmetic, as BuildWeightMap's: an Alpha above 1 claims more than the layer has, which wraps in the game too. The editor
                    // keeps Alpha within 0 to 1)
                    byte claimed = Clamp((int)(material.Alpha * layerWeight));
                    weights[material.Weighted][index] += claimed;
                    layerWeight -= claimed;
                }
                unclaimed += layerWeight;
            }
        }
    }

    /// <summary>The weights of every vertex (<see cref="Compute"/> over the whole height field)</summary>
    public byte[][] ComputeAll(TerrainHeightField field, AlphaMap[] alphaMaps, Matrix4x4 localToWorld)
    {
        var weights = new byte[WeightedCount][];
        for (int i = 0; i < weights.Length; i++) weights[i] = new byte[field.NumVerticesX * field.NumVerticesY];
        // (rows are independent: a large filtered terrain's takes a while)
        const int band = 32;
        System.Threading.Tasks.Parallel.For(0, (field.NumVerticesY + band - 1) / band, b =>
            Compute(field, alphaMaps, localToWorld, new TerrainRegion(0, b * band, field.NumVerticesX - 1, Math.Min(field.NumVerticesY, (b + 1) * band) - 1), weights));
        return weights;
    }

    //(the game's float to int conversion, clamped as BuildWeightMap and CacheWeightMaps clamp it)
    private static byte Clamp(int value) => (byte)Math.Clamp(value, 0, 255);

    /// <summary>ATerrain::GetWorldVertex: the vertex's height clamped to the grid, but its X and Y not</summary>
    private static Vector3 WorldVertex(TerrainHeightField field, int x, int y, Matrix4x4 localToWorld) =>
        TerrainCollisionData.TransformPosition(new Vector3(x, y, field.Height(x, y) * TerrainHeightField.ZScale - 256), localToWorld);

    //the steepest of the slopes to the eight neighbours: |dZ| over the distance in X and Y (an exact divide, as LE does, not UE3's appInvSqrt)
    private static float Slope(TerrainHeightField field, int x, int y, Vector3 vertex, Matrix4x4 localToWorld)
    {
        float steepest = float.MinValue;
        for (int dy = -1; dy <= 1; dy++)
        for (int dx = -1; dx <= 1; dx++)
        {
            if (dx == 0 && dy == 0) continue;
            var n = WorldVertex(field, x + dx, y + dy, localToWorld);
            float s = MathF.Abs(vertex.Z - n.Z) / MathF.Sqrt((vertex.Y - n.Y) * (vertex.Y - n.Y) + (vertex.X - n.X) * (vertex.X - n.X));
            if (s > steepest) steepest = s;
        }
        return steepest;
    }

    /// <summary>
    /// The weight map textures' texels for the weights (UTerrainWeightMapTexture::UpdateData): texture i holds materials 4i to 4i + 3 in byte order, a texel
    /// per vertex (four bytes), rows of the height field's width; unused bytes 0
    /// </summary>
    public static byte[][] Pack(byte[][] weights, int numVerticesX, int numVerticesY)
    {
        var textures = new byte[(weights.Length + 3) / 4][];
        for (int t = 0; t < textures.Length; t++) textures[t] = new byte[numVerticesX * numVerticesY * 4];
        Pack(weights, textures, numVerticesX, new TerrainRegion(0, 0, numVerticesX - 1, numVerticesY - 1));
        return textures;
    }

    /// <summary>Writes <paramref name="region"/>'s weights into <paramref name="textures"/> (<see cref="Pack(byte[][], int, int)"/>'s)</summary>
    public static void Pack(byte[][] weights, byte[][] textures, int numVerticesX, TerrainRegion region)
    {
        for (int m = 0; m < weights.Length; m++)
        {
            byte[] weight = weights[m], texture = textures[m / 4];
            int channel = m % 4;
            for (int y = region.MinY; y <= region.MaxY; y++)
            for (int x = region.MinX; x <= region.MaxX; x++)
                texture[(y * numVerticesX + x) * 4 + channel] = weight[y * numVerticesX + x];
        }
    }
}

/// <summary>UE3's terrain filter noise (UnTerrain.cpp's PerlinNoise2D and FNoiseParameter), evaluated in the order LE's code evaluates it (LE1 RVA 0x5F72F0, 0x5FB470)</summary>
public static class TerrainNoise
{
    private static readonly int[] Permutations =
    [
        151,160,137,91,90,15,131,13,201,95,96,53,194,233,7,225,140,36,103,30,69,142,8,99,37,240,21,10,23,190,6,148,247,120,234,75,0,26,197,62,94,252,219,
        203,117,35,11,32,57,177,33,88,237,149,56,87,174,20,125,136,171,168,68,175,74,165,71,134,139,48,27,166,77,146,158,231,83,111,229,122,60,211,133,230,
        220,105,92,41,55,46,245,40,244,102,143,54,65,25,63,161,1,216,80,73,209,76,132,187,208,89,18,169,200,196,135,130,116,188,159,86,164,100,109,198,173,
        186,3,64,52,217,226,250,124,123,5,202,38,147,118,126,255,82,85,212,207,206,59,227,47,16,58,17,182,189,28,42,223,183,170,213,119,248,152,2,44,154,
        163,70,221,153,101,155,167,43,172,9,129,22,39,253,19,98,108,110,79,113,224,232,178,185,112,104,218,246,97,228,251,34,242,193,238,210,144,12,191,179,
        162,241,81,51,145,235,249,14,239,107,49,192,214,31,181,199,106,157,184,84,204,176,115,121,50,45,127,4,150,254,138,236,205,93,222,114,67,29,24,72,243,
        141,128,195,78,66,215,61,156,180
    ];

    //UE3's DELTA
    private const float Delta = 0.00001f;

    /// <summary>FNoiseParameter::TestGreater: whether <paramref name="value"/> is at least the noisy threshold at (x, y), skipping octaves that can't change that</summary>
    public static bool TestGreater(float baseValue, float noiseScale, float noiseAmount, int x, int y, float value)
    {
        float parameter = baseValue;
        if (noiseScale > Delta)
        {
            for (int octave = 0; octave < 4; octave++)
            {
                float shift = 1 << octave;
                float amplitude = noiseAmount / shift;
                if (value > parameter + amplitude) return true;
                if (value < parameter - amplitude) return false;
                float scale = shift / noiseScale;
                parameter += Perlin(x * scale, y * scale) * amplitude;
            }
        }
        return value >= parameter;
    }

    /// <summary>PerlinNoise2D</summary>
    public static float Perlin(float x, float y)
    {
        int truncX = (int)x, truncY = (int)y;
        int intX = truncX & 255;
        float fx = x - truncX, fy = y - truncY;
        float u = ((fx * 6 - 15) * fx + 10) * (fx * fx * fx);
        float v = ((fy * 6 - 15) * fy + 10) * (fy * fy * fy);
        int a = Permutations[intX] + truncY, aa = Permutations[a & 255], ab = Permutations[(a + 1) & 255];
        int b = Permutations[(intX + 1) & 255] + truncY, ba = Permutations[b & 255], bb = Permutations[(b + 1) & 255];
        float bottom = Lerp(Grad(Permutations[aa], fx, fy), Grad(Permutations[ba], fx - 1, fy), u);
        float top = Lerp(Grad(Permutations[ab], fx, fy - 1), Grad(Permutations[bb], fx - 1, fy - 1), u);
        return Lerp(bottom, top, v);

        static float Lerp(float a, float b, float t) => (b - a) * t + a;
    }

    private static float Grad(int hash, float x, float y)
    {
        int h = hash & 15;
        float u = h < 8 || h == 12 || h == 13 ? x : y, v = h < 4 || h == 12 || h == 13 ? y : 0;
        return ((h & 2) == 0 ? v : -v) + ((h & 1) == 0 ? u : -u);
    }
}

/// <summary>
/// An FTerrainFilteredMaterial of a TerrainLayerSetup: its TerrainMaterial (an entry of the setup's package; null for none, which weights nothing), its
/// noise, height and slope filters and its alpha, which the game's weights are made with (<see cref="TerrainWeightMaps"/>)
/// </summary>
public sealed record TerrainFilteredMaterialSettings(IEntry TerrainMaterial, bool UseNoise, float NoiseScale, float NoisePercent,
    TerrainWeightMaps.FilterLimit MinHeight, TerrainWeightMaps.FilterLimit MaxHeight, TerrainWeightMaps.FilterLimit MinSlope,
    TerrainWeightMaps.FilterLimit MaxSlope, float Alpha)
{
    /// <summary>One as UE3's editor adds one: unfiltered, its full alpha</summary>
    public static TerrainFilteredMaterialSettings New(IEntry terrainMaterial) => new(terrainMaterial, false, 0, 0, default, default, default, default, 1);

    /// <summary>One as a setup of <paramref name="package"/> stores it: what's left out of it is what the game's weights are made with</summary>
    public static TerrainFilteredMaterialSettings Read(StructProperty filtered, IMEPackage package)
    {
        static float F(StructProperty s, string name, float fallback) => s.GetProp<FloatProperty>(name)?.Value ?? fallback;
        static TerrainWeightMaps.FilterLimit Limit(StructProperty s, string name) => s.GetProp<StructProperty>(name) is { } limit
            ? new(limit.GetProp<BoolProperty>("Enabled")?.Value ?? false, F(limit, "Base", 0), F(limit, "NoiseScale", 0), F(limit, "NoiseAmount", 0))
            : default;
        return new(filtered.GetProp<ObjectProperty>("Material") is { Value: not 0 } material ? package.GetEntry(material.Value) : null,
            filtered.GetProp<BoolProperty>("UseNoise")?.Value ?? false, F(filtered, "NoiseScale", 0), F(filtered, "NoisePercent", 0),
            Limit(filtered, "MinHeight"), Limit(filtered, "MaxHeight"), Limit(filtered, "MinSlope"), Limit(filtered, "MaxSlope"), F(filtered, "Alpha", 1));
    }

    /// <summary>
    /// It as a whole struct of <paramref name="package"/>'s, its members in their order, as shipping setups store them. A terrain material of another
    /// package (a new one) must be in it by now, at its path
    /// </summary>
    public StructProperty ToStruct(IMEPackage package)
    {
        var game = package.Game;
        int terrainMaterial = TerrainMaterial is null ? 0 : TerrainMaterial.FileRef == package ? TerrainMaterial.UIndex
            : package.FindEntry(TerrainMaterial.InstancedFullPath, TerrainMaterial.ClassName)?.UIndex
              ?? throw new InvalidOperationException($"{TerrainMaterial.InstancedFullPath} isn't in {System.IO.Path.GetFileName(package.FilePath)}.");
        bool limitImmutable = GlobalUnrealObjectInfo.IsImmutable("FilterLimit", game);
        StructProperty Limit(TerrainWeightMaps.FilterLimit limit, string name) => new("FilterLimit",
            [new BoolProperty(limit.Enabled, "Enabled"), new FloatProperty(limit.Base, "Base"), new FloatProperty(limit.NoiseScale, "NoiseScale"),
                new FloatProperty(limit.NoiseAmount, "NoiseAmount")], name, limitImmutable);
        return new StructProperty("TerrainFilteredMaterial",
            [new BoolProperty(UseNoise, "UseNoise"), new FloatProperty(NoiseScale, "NoiseScale"), new FloatProperty(NoisePercent, "NoisePercent"),
                Limit(MinHeight, "MinHeight"), Limit(MaxHeight, "MaxHeight"), Limit(MinSlope, "MinSlope"), Limit(MaxSlope, "MaxSlope"),
                new FloatProperty(Alpha, "Alpha"), new ObjectProperty(terrainMaterial, "Material")],
            null, GlobalUnrealObjectInfo.IsImmutable("TerrainFilteredMaterial", game));
    }
}
