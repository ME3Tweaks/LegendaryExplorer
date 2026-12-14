using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.PhysX;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// One of a volume's convex hulls (a ConvexElem of its BrushComponent's BrushAggGeom), in its component's space: the points it's the hull of, and its
/// faces. A hull read from a level keeps its stored triangles; an edited one is the hull of its points, as a commit stores it. Points an edit leaves
/// inside it, or along an edge or face, are kept while it's edited (a vertex added on an edge, to be dragged out), and dropped by the commit
/// </summary>
public sealed class VolumeHull
{
    public IReadOnlyList<Vector3> Points { get; }

    /// <summary>Triangles as indices into <see cref="Points"/>, in UE3's winding (FaceTriData's)</summary>
    public IReadOnlyList<int> Triangles { get; }

    private int[][] faces;

    /// <summary>Its faces, each a polygon of indices into <see cref="Points"/>, counterclockwise seen from outside, without points along its edges</summary>
    public IReadOnlyList<int[]> Faces => faces ??= ConvexHull3D.Faces(Points.ToArray()) ?? [];

    private VolumeHull(Vector3[] points, int[] triangles, int[][] faces)
    {
        Points = points;
        Triangles = triangles;
        this.faces = faces;
    }

    /// <summary>A hull as stored: its vertices and FaceTriData</summary>
    internal static VolumeHull Stored(Vector3[] points, int[] triangles) => new(points, triangles, null);

    /// <summary>The hull of <paramref name="points"/>; null if they span no volume (fewer than four, or all on a plane)</summary>
    public static VolumeHull Of(IEnumerable<Vector3> points)
    {
        Vector3[] array = [.. points];
        if (ConvexHull3D.Faces(array) is not { } faces) return null;
        return new VolumeHull(array, ConvexHull3D.Triangulate(faces), faces);
    }

    /// <summary>Whether the point at <paramref name="index"/> is a corner of the hull, rather than inside it or along an edge or face</summary>
    public bool IsCorner(int index) => Faces.Any(face => Array.IndexOf(face, index) >= 0);

    /// <summary>Its edges between faces (not across them), each once, as pairs of indices into <see cref="Points"/></summary>
    public IEnumerable<(int A, int B)> Edges()
    {
        var seen = new HashSet<(int, int)>();
        foreach (int[] face in Faces)
        {
            for (int i = 0; i < face.Length; i++)
            {
                int a = face[i], b = face[(i + 1) % face.Length];
                if (seen.Add((Math.Min(a, b), Math.Max(a, b)))) yield return (a, b);
            }
        }
    }

    /// <summary>The middle of a face: the average of its corners</summary>
    public Vector3 FaceCenter(int[] face)
    {
        Vector3 sum = Vector3.Zero;
        foreach (int i in face) sum += Points[i];
        return sum / face.Length;
    }

    public Vector3 Center
    {
        get
        {
            Vector3 sum = Vector3.Zero;
            foreach (Vector3 point in Points) sum += point;
            return Points.Count > 0 ? sum / Points.Count : Vector3.Zero;
        }
    }

    /// <summary>Its stored form, as PhysX makes it, which the game and LEX's collision cooking use (<see cref="KConvexElem.CreateFromHull"/>)</summary>
    internal StructProperty ToConvexElem() => KConvexElem.CreateFromHull(Points.ToArray()).GetStructProperty();
}

/// <summary>
/// A volume's shape: its BrushComponent's hulls (BrushAggGeom's ConvexElems), which the game collides and touches with. Cooked volumes' brush models are
/// empty, so these are all the shape they have. Immutable: an edit makes a new one
/// </summary>
public sealed class VolumeShape
{
    public IReadOnlyList<VolumeHull> Hulls { get; }

    public VolumeShape(IReadOnlyList<VolumeHull> hulls) => Hulls = hulls;

    /// <summary>The shape of a BrushAggGeom; empty if it has no hulls</summary>
    public static VolumeShape Read(StructProperty aggGeom)
    {
        var hulls = new List<VolumeHull>();
        foreach (var convexElem in aggGeom?.GetProp<ArrayProperty<StructProperty>>("ConvexElems") ?? Enumerable.Empty<StructProperty>())
        {
            Vector3[] points = [.. (convexElem.GetProp<ArrayProperty<StructProperty>>("VertexData") ?? Enumerable.Empty<StructProperty>()).Select(CommonStructs.GetVector3)];
            int[] triangles = [.. (convexElem.GetProp<ArrayProperty<IntProperty>>("FaceTriData") ?? Enumerable.Empty<IntProperty>()).Select(i => i.Value)];
            //(a hull whose triangles refer past its vertices is drawn with none)
            if (triangles.Any(i => i < 0 || i >= points.Length)) triangles = [];
            hulls.Add(VolumeHull.Stored(points, triangles));
        }
        return new VolumeShape(hulls);
    }

    /// <summary>The shape with <paramref name="hull"/> in place of the one at <paramref name="index"/>, or added if <paramref name="index"/> is the count</summary>
    public VolumeShape With(int index, VolumeHull hull)
    {
        var hulls = Hulls.ToList();
        if (index == hulls.Count) hulls.Add(hull);
        else hulls[index] = hull;
        return new VolumeShape(hulls);
    }

    public VolumeShape Without(int index)
    {
        var hulls = Hulls.ToList();
        hulls.RemoveAt(index);
        return new VolumeShape(hulls);
    }

    /// <summary>
    /// <paramref name="aggGeom"/> (a BrushAggGeom, which isn't changed) with this shape's hulls as its ConvexElems, made by PhysX from their points as
    /// UE3's editor makes them. Its other elements (spheres, boxes and capsules, which volumes don't have) are kept
    /// </summary>
    internal StructProperty Write(StructProperty aggGeom)
    {
        var written = (StructProperty)aggGeom.DeepClone();
        written.Properties.AddOrReplaceProp(new ArrayProperty<StructProperty>(Hulls.Select(h => h.ToConvexElem()), "ConvexElems"));
        return written;
    }
}
