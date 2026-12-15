using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// A volume's hulls as the solids they make together: their union, as closed triangle meshes, one for each group of hulls that touch or overlap. Each
/// hull's faces are clipped to the parts outside the others; the parts are joined into one mesh, and the points the clipping leaves inside faces and along
/// straight edges are dropped
/// </summary>
internal static class HullUnion
{
    /// <summary>One solid of the union: a closed mesh, and the hulls (indices into those given) it was made from</summary>
    public readonly record struct Part(Vector3d[] Points, int[] Triangles, int[] Hulls);

    private sealed class Solid
    {
        public Vector3d[] Points;
        public int[][] Faces;
        public Plane3d[] Planes;
        public Vector3d Min, Max;
        public int Hull;
    }

    /// <summary>
    /// The union of <paramref name="hulls"/> (each the points it's the hull of). Hulls with no volume are left out. If the union of all can't be made
    /// into closed meshes, as many are joined as can be (<see cref="Grouped"/>)
    /// </summary>
    public static List<Part> Union(IReadOnlyList<Vector3[]> hulls)
    {
        var solids = new List<Solid>();
        for (int h = 0; h < hulls.Count; h++)
        {
            var points = hulls[h].Select(p => new Vector3d(p)).ToArray();
            if (ConvexHull3D.Triangles(points) is not { } triangles) continue;
            int[][] faces = [.. triangles.Chunk(3)];
            var solid = new Solid { Points = points, Faces = faces, Hull = h, Min = points[0], Max = points[0] };
            foreach (Vector3d p in points)
            {
                solid.Min = Vector3d.Min(solid.Min, p);
                solid.Max = Vector3d.Max(solid.Max, p);
            }
            solid.Planes = faces.Select(face =>
            {
                Vector3d normal = MeshGeometry.PolygonNormal(face, points);
                normal /= normal.Length();
                return new Plane3d(normal, face.Average(i => Vector3d.Dot(normal, points[i])));
            }).ToArray();
            solids.Add(solid);
        }
        if (solids.Count == 0) return [];
        double eps = MeshGeometry.ShippingTolerance(solids.SelectMany(s => s.Points));
        if (solids.Count == 1) return [Separate(solids[0])];
        return Merge(solids, eps) ?? Grouped(solids, eps);
    }

    /// <summary>
    /// As many of the hulls joined as can be, when not all can (some meet only at an edge or a corner, or are slivers lying along another's face that
    /// the tolerance can't place consistently): each joins the first group of hulls it overlaps that it can be joined with, and is a part of its own if
    /// there's none
    /// </summary>
    private static List<Part> Grouped(List<Solid> solids, double eps)
    {
        var groups = new List<(List<Solid> Solids, List<Part> Parts)>();
        foreach (var solid in solids)
        {
            bool joined = false;
            for (int g = 0; g < groups.Count && !joined; g++)
            {
                if (!groups[g].Solids.Any(s => Overlaps(s, solid, eps))) continue;
                List<Solid> together = [.. groups[g].Solids, solid];
                if (Merge(together, eps) is not { } parts) continue;
                groups[g] = (together, parts);
                joined = true;
            }
            if (!joined) groups.Add(([solid], [Separate(solid)]));
        }
        return groups.SelectMany(g => g.Parts).ToList();
    }

    /// <summary>A hull as a part of its own</summary>
    private static Part Separate(Solid solid)
    {
        var (points, compact) = MeshGeometry.Compact(solid.Points, [.. solid.Faces.SelectMany(f => f)]);
        return new Part(points, compact, [solid.Hull]);
    }

    private static List<Part> Merge(List<Solid> solids, double eps)
    {
        //each face's parts outside every other hull
        var fragments = new List<(List<Vector3d> Polygon, Vector3d Normal, int Solid)>();
        for (int i = 0; i < solids.Count; i++)
        {
            var solid = solids[i];
            for (int f = 0; f < solid.Faces.Length; f++)
            {
                var pieces = new List<List<Vector3d>> { solid.Faces[f].Select(k => solid.Points[k]).ToList() };
                Vector3d normal = solid.Planes[f].Normal;
                for (int j = 0; j < solids.Count && pieces.Count > 0; j++)
                {
                    if (j == i || !Overlaps(solid, solids[j], eps)) continue;
                    pieces = pieces.SelectMany(piece => Outside(piece, normal, i, j, solids[j], eps)).ToList();
                }
                foreach (var piece in pieces) fragments.Add((piece, normal, i));
            }
        }

        //joined at the points they share, and at points along each other's sides
        var weld = new Welder(eps);
        var polygons = new List<(List<int> Loop, Vector3d Normal, int Solid)>();
        foreach (var (polygon, normal, solid) in fragments)
        {
            var loop = new List<int>();
            foreach (Vector3d p in polygon)
            {
                int index = weld.Add(p);
                if (loop.Count == 0 || loop[^1] != index) loop.Add(index);
            }
            while (loop.Count > 1 && loop[0] == loop[^1]) loop.RemoveAt(loop.Count - 1);
            if (loop.Count >= 3) polygons.Add((loop, normal, solid));
        }
        var points = weld.Points;
        var byX = Enumerable.Range(0, points.Count).OrderBy(k => points[k].X).ToArray();
        var xs = byX.Select(k => points[k].X).ToArray();
        var triangles = new List<int>();
        var triangleSolids = new List<int>();
        foreach (var (loop, normal, solid) in polygons)
        {
            var full = new List<int>();
            for (int e = 0; e < loop.Count; e++)
            {
                int a = loop[e], b = loop[(e + 1) % loop.Count];
                full.Add(a);
                full.AddRange(PointsAlong(points, byX, xs, a, b, eps));
            }
            RemoveFolds(full);
            if (full.Count < 3) continue;
            int before = triangles.Count;
            if (!MeshGeometry.Triangulate(full, normal, points, eps, triangles)) return null;
            for (int t = before; t < triangles.Count; t += 3) triangleSolids.Add(solid);
        }
        int[] all = [.. triangles];
        if (!MeshGeometry.IsClosed(all) || !MeshGeometry.HasSimpleCorners(points.Count, all)) return null;

        var parts = new List<Part>();
        var components = MeshGeometry.Components([.. points], all);
        var hullsOf = new List<SortedSet<int>>();
        var cavities = new List<(Vector3d[] Points, int[] Triangles, SortedSet<int> Hulls)>();
        foreach (var (componentPoints, componentTriangles, source) in components)
        {
            var (simplePoints, simpleTriangles) = MeshGeometry.Simplify(componentPoints, componentTriangles, eps);
            SortedSet<int> hulls = [.. source.Select(t => solids[triangleSolids[t]].Hull)];
            if (MeshGeometry.SignedVolume(simplePoints, simpleTriangles) <= 0)
            {
                cavities.Add((simplePoints, simpleTriangles, hulls));
                continue;
            }
            parts.Add(new Part(simplePoints, simpleTriangles, null));
            hullsOf.Add(hulls);
        }
        //a hollow's surface (facing in, so with no volume of its own) goes with the part around it
        foreach (var (cavityPoints, cavityTriangles, hulls) in cavities)
        {
            int around = parts.FindIndex(p => MeshGeometry.Contains(p.Points, p.Triangles, cavityPoints[cavityTriangles[0]]));
            if (around < 0) return null;
            var part = parts[around];
            parts[around] = part with
            {
                Points = [.. part.Points, .. cavityPoints], Triangles = [.. part.Triangles, .. cavityTriangles.Select(i => i + part.Points.Length)]
            };
            hullsOf[around].UnionWith(hulls);
        }
        //a hull wholly inside others goes with the part it's in
        var placed = hullsOf.SelectMany(h => h).ToHashSet();
        foreach (var solid in solids)
        {
            if (placed.Contains(solid.Hull)) continue;
            Vector3d center = solid.Points.Aggregate(Vector3d.Zero, (sum, p) => sum + p) / solid.Points.Length;
            int part = parts.FindIndex(p => MeshGeometry.Contains(p.Points, p.Triangles, center));
            hullsOf[Math.Max(part, 0)].Add(solid.Hull);
        }
        return parts.Select((p, i) => p with { Hulls = [.. hullsOf[i]] }).ToList();
    }

    private static bool Overlaps(Solid a, Solid b, double eps) =>
        a.Min.X <= b.Max.X + eps && b.Min.X <= a.Max.X + eps && a.Min.Y <= b.Max.Y + eps && b.Min.Y <= a.Max.Y + eps && a.Min.Z <= b.Max.Z + eps && b.Min.Z <= a.Max.Z + eps;

    /// <summary>
    /// The parts of <paramref name="polygon"/> (a face of hull <paramref name="i"/>) outside hull <paramref name="j"/>. Where it lies on one of
    /// <paramref name="j"/>'s faces, facing the other way (the hulls meet there), it's inside; facing the same way (they overlap there), only the first
    /// hull's is kept
    /// </summary>
    private static IEnumerable<List<Vector3d>> Outside(List<Vector3d> polygon, Vector3d normal, int i, int j, Solid other, double eps)
    {
        var current = polygon;
        for (int k = 0; k < other.Planes.Length; k++)
        {
            //wholly in front of one of the planes left, it's outside: cut by none (a cut where the hulls don't meet only leaves slivers)
            for (int m = k; m < other.Planes.Length; m++)
            {
                var (low, high) = Range(current, other.Planes[m]);
                if (low >= -eps && high > eps)
                {
                    yield return current;
                    yield break;
                }
            }
            var plane = other.Planes[k];
            var (least, most) = Range(current, plane);
            if (least >= -eps && most <= eps)
            {
                if (Vector3d.Dot(normal, plane.Normal) > 0 && i < j)
                {
                    yield return current;
                    yield break;
                }
                continue;
            }
            //(wholly in front, it was returned above)
            if (most <= eps) continue;
            var (front, back) = Split(current, plane, eps);
            if (front is not null) yield return front;
            if (back is null) yield break;
            current = back;
        }
    }

    /// <summary>
    /// Drops the folds in a loop: where it goes to a point and straight back (a, b, a), b and one a go. A sliver's long sides can both pass within the
    /// tolerance of one point near its tip, which then goes in both. The loops either side of the sliver go through that point too, so edges still pair
    /// </summary>
    private static void RemoveFolds(List<int> loop)
    {
        bool removed = true;
        while (removed && loop.Count >= 3)
        {
            removed = false;
            for (int i = 0; i < loop.Count && loop.Count >= 3; i++)
            {
                int previous = (i + loop.Count - 1) % loop.Count, next = (i + 1) % loop.Count;
                if (loop[previous] == loop[next])
                {
                    //(the later index first, so the earlier stays where it is)
                    foreach (int k in new[] { i, next }.OrderDescending()) loop.RemoveAt(k);
                    removed = true;
                    break;
                }
                if (loop[i] == loop[next])
                {
                    loop.RemoveAt(next);
                    removed = true;
                    break;
                }
            }
        }
    }

    /// <summary>The least and most distance of the polygon's points from the plane</summary>
    private static (double Least, double Most) Range(List<Vector3d> polygon, Plane3d plane)
    {
        double least = double.MaxValue, most = double.MinValue;
        foreach (Vector3d p in polygon)
        {
            double d = plane.Distance(p);
            least = Math.Min(least, d);
            most = Math.Max(most, d);
        }
        return (least, most);
    }

    /// <summary>The polygon's parts in front of and behind the plane, each null if it's too small to be one</summary>
    private static (List<Vector3d> Front, List<Vector3d> Back) Split(List<Vector3d> polygon, Plane3d plane, double eps)
    {
        var front = new List<Vector3d>();
        var back = new List<Vector3d>();
        for (int k = 0; k < polygon.Count; k++)
        {
            Vector3d a = polygon[k], b = polygon[(k + 1) % polygon.Count];
            double da = plane.Distance(a), db = plane.Distance(b);
            int sa = da > eps ? 1 : da < -eps ? -1 : 0, sb = db > eps ? 1 : db < -eps ? -1 : 0;
            if (sa >= 0) front.Add(a);
            if (sa <= 0) back.Add(a);
            if (sa * sb < 0)
            {
                Vector3d cut = a + (b - a) * (da / (da - db));
                front.Add(cut);
                back.Add(cut);
            }
        }
        return (Usable(front, eps), Usable(back, eps));
    }

    private static List<Vector3d> Usable(List<Vector3d> polygon, double eps)
    {
        if (polygon.Count < 3) return null;
        Vector3d normal = Vector3d.Zero;
        for (int k = 0; k < polygon.Count; k++) normal += Vector3d.Cross(polygon[k], polygon[(k + 1) % polygon.Count]);
        //(an area that's no wider than eps along its longest side is a sliver of rounding)
        double longest = 0;
        for (int k = 0; k < polygon.Count; k++) longest = Math.Max(longest, Vector3d.Distance(polygon[k], polygon[(k + 1) % polygon.Count]));
        return normal.Length() / 2 > eps * longest ? polygon : null;
    }

    /// <summary>The points strictly between <paramref name="a"/> and <paramref name="b"/> on the segment joining them, in order from <paramref name="a"/></summary>
    private static IEnumerable<int> PointsAlong(List<Vector3d> points, int[] byX, double[] xs, int a, int b, double eps)
    {
        Vector3d pa = points[a], pb = points[b];
        Vector3d axis = pb - pa;
        double length = axis.Length();
        if (!(length > 2 * eps)) return [];
        axis /= length;
        double lowX = Math.Min(pa.X, pb.X) - eps, highX = Math.Max(pa.X, pb.X) + eps;
        int start = Array.BinarySearch(xs, lowX);
        if (start < 0) start = ~start;
        var found = new List<(double T, int Index)>();
        for (int s = start; s < xs.Length && xs[s] <= highX; s++)
        {
            int k = byX[s];
            if (k == a || k == b) continue;
            Vector3d offset = points[k] - pa;
            double t = Vector3d.Dot(offset, axis);
            if (t <= eps || t >= length - eps || (offset - axis * t).Length() > eps) continue;
            found.Add((t, k));
        }
        found.Sort();
        return found.Select(f => f.Index);
    }

    /// <summary>Points, with those within eps of one already added taken as it</summary>
    private sealed class Welder(double eps)
    {
        public readonly List<Vector3d> Points = [];
        private readonly Dictionary<(long, long, long), List<int>> cells = [];
        private readonly double cell = eps * 2;

        private (long, long, long) Cell(Vector3d p) => ((long)Math.Floor(p.X / cell), (long)Math.Floor(p.Y / cell), (long)Math.Floor(p.Z / cell));

        public int Add(Vector3d p)
        {
            var (x, y, z) = Cell(p);
            for (long dx = -1; dx <= 1; dx++)
            for (long dy = -1; dy <= 1; dy++)
            for (long dz = -1; dz <= 1; dz++)
            {
                if (!cells.TryGetValue((x + dx, y + dy, z + dz), out var list)) continue;
                foreach (int k in list)
                {
                    if (Vector3d.Distance(Points[k], p) <= eps) return k;
                }
            }
            int index = Points.Count;
            Points.Add(p);
            if (!cells.TryGetValue((x, y, z), out var own)) cells[(x, y, z)] = own = [];
            own.Add(index);
            return index;
        }
    }
}
