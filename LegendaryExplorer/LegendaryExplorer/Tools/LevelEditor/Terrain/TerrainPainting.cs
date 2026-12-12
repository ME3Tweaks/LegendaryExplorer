using LegendaryExplorer.Lightmaps.Game;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// One stroke of the layer brush on a height field's alpha maps, as UE3's FModeTool_TerrainPaint paints a layer each tick: it raises the layer's alpha under
/// the brush, or lowers it when inverted, by the tool's strength × 10 × 2.55 a tick at full strength, keeping changes too small to move a value by a whole
/// unit per vertex until they add up to one (FModeTool_Terrain::SetPartialData). Layer 0 has no alpha (it takes what the layers above it leave), so painting
/// it lowers every layer above it that has an alpha map. It edits the alpha maps in place and remembers what each value was before it
/// </summary>
public sealed class TerrainPaintStroke
{
    public TerrainHeightField Field { get; }
    /// <summary>The index into the terrain's Layers it paints</summary>
    public int Layer { get; }
    /// <summary>The alpha map made for <see cref="Layer"/> when the stroke began (it had none), or null</summary>
    public (int Layer, int AlphaMap)? Created { get; }
    private readonly int[] alphaMaps;
    private readonly bool lowers;
    private readonly Dictionary<(int Map, int Index), float> partial = [];
    private readonly Dictionary<(int Map, int Index), byte> before = [];
    private TerrainRegion? changed;

    /// <param name="alphaMaps">The alpha maps it paints, which the height field has</param>
    /// <param name="lowers">Whether it always lowers them (painting layer 0)</param>
    public TerrainPaintStroke(TerrainHeightField field, int layer, int[] alphaMaps, bool lowers, (int Layer, int AlphaMap)? created)
    {
        Field = field;
        Layer = layer;
        this.alphaMaps = alphaMaps;
        this.lowers = lowers;
        Created = created;
    }

    /// <summary>
    /// Applies the brush once at <paramref name="localPosition"/> (terrain-local space), with <see cref="TerrainStroke.LocalBrush"/>'s radii and strength.
    /// Returns the vertices whose alpha it changed; null if it changed none
    /// </summary>
    public TerrainRegion? Apply(Vector3 localPosition, float localInner, float localOuter, float localStrength, bool inverted)
    {
        var (minX, minY, maxX, maxY) = TerrainStroke.BrushVertices(Field, localPosition, localOuter);
        float direction = lowers || inverted ? -1 : 1;
        TerrainRegion? applied = null;
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            float amount = direction * localStrength * 10 * TerrainStroke.RadiusStrength(localPosition, x, y, localInner, localOuter) * (255f / 100f);
            if (amount == 0) continue;
            bool moved = false;
            foreach (int map in alphaMaps) moved |= AddPartial(map, x, y, amount);
            if (!moved) continue;
            var vertex = new TerrainRegion(x, y, x, y);
            applied = applied?.Union(vertex) ?? vertex;
        }
        if (applied is { } region) changed = changed?.Union(region) ?? region;
        return applied;
    }

    private bool AddPartial(int map, int x, int y, float amount)
    {
        int index = y * Field.NumVerticesX + x;
        float value = partial.GetValueOrDefault((map, index)) + amount;
        int whole = (int)value;
        bool moved = false;
        if (whole != 0)
        {
            byte[] data = Field.Binary.AlphaMaps[map].Data;
            byte alpha = (byte)Math.Clamp(data[index] + whole, 0, byte.MaxValue);
            if (alpha != data[index])
            {
                before.TryAdd((map, index), data[index]);
                data[index] = alpha;
                moved = true;
            }
            value -= whole;
        }
        partial[(map, index)] = value;
        return moved;
    }

    /// <summary>What the stroke changed, from before it to now; empty if it changed nothing in the end (its <see cref="Created"/> alpha map included)</summary>
    public TerrainAlphaEdit Finish()
    {
        var changes = before.Where(c => Field.Binary.AlphaMaps[c.Key.Map].Data[c.Key.Index] != c.Value).OrderBy(c => c.Key.Map).ThenBy(c => c.Key.Index).ToArray();
        return new TerrainAlphaEdit(Field.NumVerticesX, changes.Select(c => c.Key.Map).ToArray(), changes.Select(c => c.Key.Index).ToArray(),
            changes.Select(c => c.Value).ToArray(), changes.Select(c => Field.Binary.AlphaMaps[c.Key.Map].Data[c.Key.Index]).ToArray(),
            changes.Length == 0 ? null : Created);
    }

    /// <summary>Puts back every alpha value the stroke changed (not the alpha map it made). Returns the vertices it changed; null if none</summary>
    public TerrainRegion? Revert()
    {
        foreach (var ((map, index), alpha) in before) Field.Binary.AlphaMaps[map].Data[index] = alpha;
        before.Clear();
        partial.Clear();
        TerrainRegion? region = changed;
        changed = null;
        return region;
    }
}

/// <summary>
/// Alpha values a paint stroke changed, by alpha map and index into a height field <paramref name="numVerticesX"/> wide, with their values before and after
/// it, and the alpha map it made for its layer (which comes and goes with it), if it made one
/// </summary>
public sealed class TerrainAlphaEdit(int numVerticesX, int[] maps, int[] indices, byte[] before, byte[] after, (int Layer, int AlphaMap)? created)
{
    public int NumVerticesX { get; } = numVerticesX;
    public int[] Maps { get; } = maps;
    public int[] Indices { get; } = indices;
    public byte[] Before { get; } = before;
    public byte[] After { get; } = after;
    public (int Layer, int AlphaMap)? Created { get; } = created;

    public bool IsEmpty => Indices.Length == 0;

    /// <summary>The vertices it changes</summary>
    public TerrainRegion Region
    {
        get
        {
            TerrainRegion? region = null;
            foreach (int index in Indices)
            {
                int x = index % NumVerticesX, y = index / NumVerticesX;
                var vertex = new TerrainRegion(x, y, x, y);
                region = region?.Union(vertex) ?? vertex;
            }
            return region ?? throw new InvalidOperationException("The edit changes nothing.");
        }
    }
}

/// <summary>A stroke of the layer brush, undone and redone on the terrain's view</summary>
public sealed class TerrainPaintAction(TerrainProxy terrain, TerrainAlphaEdit edit, int layer) : IUndoAction
{
    private readonly ActorRef actor = new(terrain);

    public string Description { get; } = $"Paint layer {layer} on {terrain.HistoryName}";
    public IEnumerable<AssetReference> Assets => [];

    public void Undo() => ((TerrainProxy)actor.View).ApplyAlphaEdit(edit, after: false);
    public void Redo() => ((TerrainProxy)actor.View).ApplyAlphaEdit(edit, after: true);
    public bool IsOrphaned => actor.IsOrphaned;
    public IReadOnlyCollection<ActorId> Subjects => [actor.Id];
}
