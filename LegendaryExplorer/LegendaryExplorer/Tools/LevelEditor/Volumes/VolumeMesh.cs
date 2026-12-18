using System;
using System.Collections.Generic;
using System.Linq;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>Triangles of a closed mesh that lie on one plane and are joined by their edges: one of a volume piece's faces as it's drawn and extruded</summary>
internal sealed class MeshFace
{
    public readonly List<int> Triangles = [];
    public Plane3d Plane;
}

/// <summary>
/// How a closed triangle mesh's triangles join: its faces (<see cref="MeshFace"/>), the edges between them that are drawn, and which points are corners.
/// Triangles are wound counterclockwise seen from outside
/// </summary>
internal sealed class MeshTopology
{
    public readonly Vector3d[] Points;
    public readonly int[] Triangles;
    public readonly double Eps;
    /// <summary>Each triangle's plane; null for one with no area</summary>
    public readonly Plane3d?[] TrianglePlanes;
    public readonly int[] TriangleFace;
    public readonly List<MeshFace> Faces = [];
    /// <summary>The triangle each edge, from its first point to its second, is an edge of</summary>
    public readonly Dictionary<(int, int), int> EdgeTriangle = [];
    public readonly List<int>[] VertexTriangles;
    /// <summary>Edges that divide a face into two, though the triangles either side are on one plane (lowest point first)</summary>
    public readonly IReadOnlySet<(int, int)> Splits;

    public MeshTopology(Vector3d[] points, int[] triangles, double eps, IReadOnlySet<(int, int)> splits = null)
    {
        Points = points;
        Triangles = triangles;
        Eps = eps;
        Splits = splits ?? new HashSet<(int, int)>();
        int count = triangles.Length / 3;
        TrianglePlanes = new Plane3d?[count];
        TriangleFace = new int[count];
        VertexTriangles = new List<int>[points.Length];
        for (int i = 0; i < points.Length; i++) VertexTriangles[i] = [];
        for (int t = 0; t < count; t++)
        {
            int a = triangles[t * 3], b = triangles[t * 3 + 1], c = triangles[t * 3 + 2];
            TrianglePlanes[t] = Plane3d.Of(points[a], points[b], points[c]);
            EdgeTriangle[(a, b)] = t;
            EdgeTriangle[(b, c)] = t;
            EdgeTriangle[(c, a)] = t;
            VertexTriangles[a].Add(t);
            VertexTriangles[b].Add(t);
            VertexTriangles[c].Add(t);
            TriangleFace[t] = -1;
        }
        //a face grows from a triangle across edges (not splits), to triangles on its plane and facing its way
        var queue = new Queue<int>();
        for (int seed = 0; seed < count; seed++)
        {
            if (TriangleFace[seed] >= 0) continue;
            var face = new MeshFace { Plane = TrianglePlanes[seed] ?? default };
            int index = Faces.Count;
            Faces.Add(face);
            TriangleFace[seed] = index;
            face.Triangles.Add(seed);
            if (TrianglePlanes[seed] is not { } plane) continue;
            queue.Enqueue(seed);
            while (queue.Count > 0)
            {
                int t = queue.Dequeue();
                for (int e = 0; e < 3; e++)
                {
                    int a = triangles[t * 3 + e], b = triangles[t * 3 + (e + 1) % 3];
                    if (Splits.Contains(Edge(a, b)) || !EdgeTriangle.TryGetValue((b, a), out int next) || TriangleFace[next] >= 0 || !OnPlane(next, plane)) continue;
                    TriangleFace[next] = index;
                    face.Triangles.Add(next);
                    queue.Enqueue(next);
                }
            }
        }
    }

    private bool OnPlane(int t, Plane3d plane)
    {
        if (TrianglePlanes[t] is not { } own || Vector3d.Dot(own.Normal, plane.Normal) <= 0) return false;
        for (int i = 0; i < 3; i++)
        {
            if (Math.Abs(plane.Distance(Points[Triangles[t * 3 + i]])) > Eps) return false;
        }
        return true;
    }

    public int Corner(int t, int i) => Triangles[t * 3 + i];

    /// <summary>An edge as <see cref="Splits"/> holds it: its lower point first</summary>
    public static (int, int) Edge(int a, int b) => a < b ? (a, b) : (b, a);

    /// <summary>Whether the edge between <paramref name="a"/> and <paramref name="b"/> is between two faces, rather than across one</summary>
    public bool IsVisibleEdge(int a, int b) => Splits.Contains(Edge(a, b)) ||
        !EdgeTriangle.TryGetValue((a, b), out int t1) || !EdgeTriangle.TryGetValue((b, a), out int t2) || TriangleFace[t1] != TriangleFace[t2];

    /// <summary>The edges between faces, each once</summary>
    public IEnumerable<(int A, int B)> VisibleEdges()
    {
        foreach (var (a, b) in EdgeTriangle.Keys)
        {
            if ((a < b || !EdgeTriangle.ContainsKey((b, a))) && IsVisibleEdge(a, b)) yield return (a, b);
        }
    }

    public IEnumerable<int> Neighbors(int v)
    {
        var seen = new HashSet<int>();
        foreach (int t in VertexTriangles[v])
        {
            for (int i = 0; i < 3; i++)
            {
                int u = Corner(t, i);
                if (u != v && seen.Add(u)) yield return u;
            }
        }
    }

    /// <summary>
    /// The points <paramref name="v"/> can be merged into without changing the shape: if it's inside a face, any it's joined to; if it's on a straight
    /// edge between two faces, the points before and after it along it. None if it's a corner
    /// </summary>
    public List<int> CollapseTargets(int v)
    {
        var faces = VertexTriangles[v].Select(t => TriangleFace[t]).Distinct().Count();
        if (faces == 1) return [.. Neighbors(v)];
        if (faces != 2) return [];
        var along = Neighbors(v).Where(u => IsVisibleEdge(v, u)).ToList();
        if (along.Count != 2) return [];
        Vector3d p = Points[v], a = Points[along[0]], b = Points[along[1]];
        Vector3d ab = b - a;
        double length = ab.Length();
        if (!(length > 0)) return [];
        double t = Vector3d.Dot(p - a, ab) / length;
        if (t <= Eps || t >= length - Eps || Vector3d.Cross(p - a, ab).Length() / length > Eps) return [];
        return along;
    }

    /// <summary>Whether <paramref name="v"/> is a corner of the shape: not inside a face, nor on a straight edge</summary>
    public bool IsCorner(int v) => VertexTriangles[v].Count == 0 || CollapseTargets(v).Count == 0;

    /// <summary>A point inside <paramref name="face"/>, near its middle: its centroid, or if that's outside it (it isn't convex), its largest triangle's</summary>
    public Vector3d FaceCenter(MeshFace face)
    {
        Vector3d sum = Vector3d.Zero;
        double area = 0, largest = -1;
        Vector3d largestCenter = Vector3d.Zero;
        foreach (int t in face.Triangles)
        {
            Vector3d a = Points[Corner(t, 0)], b = Points[Corner(t, 1)], c = Points[Corner(t, 2)];
            double triangleArea = Vector3d.Cross(b - a, c - a).Length() / 2;
            Vector3d center = (a + b + c) / 3;
            sum += center * triangleArea;
            area += triangleArea;
            if (triangleArea > largest)
            {
                largest = triangleArea;
                largestCenter = center;
            }
        }
        if (!(area > 0)) return largestCenter;
        Vector3d centroid = sum / area;
        foreach (int t in face.Triangles)
        {
            if (MeshGeometry.InTriangle(centroid, Points[Corner(t, 0)], Points[Corner(t, 1)], Points[Corner(t, 2)], face.Plane.Normal, Eps)) return centroid;
        }
        return largestCenter;
    }
}

/// <summary>Closed triangle meshes, wound counterclockwise seen from outside: checks, clean-up and triangulation, in doubles</summary>
internal static class MeshGeometry
{
    public static double Tolerance(IEnumerable<Vector3d> points)
    {
        Vector3d min = new(double.MaxValue, double.MaxValue, double.MaxValue), max = new(double.MinValue, double.MinValue, double.MinValue);
        bool any = false;
        foreach (Vector3d p in points)
        {
            min = Vector3d.Min(min, p);
            max = Vector3d.Max(max, p);
            any = true;
        }
        return any ? VolumeTolerance.For(min, max) : 1e-3;
    }

    /// <summary>
    /// How far off true shipping hulls are: ten times the shape tolerance. Hulls that were made to meet are often a few hundredths of a unit apart or
    /// into each other, and faces a little warped, as their floats left them, which the shape tolerance takes as gaps, overlaps and bends
    /// </summary>
    public static double ShippingTolerance(IEnumerable<Vector3d> points) => Tolerance(points) * 10;

    /// <summary>Whether every edge is an edge of exactly two triangles, once each way (so the mesh is closed, and its triangles all face out or all in)</summary>
    public static bool IsClosed(int[] triangles)
    {
        var edges = new HashSet<(int, int)>();
        for (int i = 0; i < triangles.Length; i += 3)
        {
            for (int e = 0; e < 3; e++)
            {
                int a = triangles[i + e], b = triangles[i + (e + 1) % 3];
                if (a == b || !edges.Add((a, b))) return false;
            }
        }
        foreach (var (a, b) in edges)
        {
            if (!edges.Contains((b, a))) return false;
        }
        return true;
    }

    /// <summary>Whether no point's triangles are two fans meeting only at it (two pieces touching at a corner)</summary>
    public static bool HasSimpleCorners(int pointCount, int[] triangles)
    {
        var topology = new MeshTopology(new Vector3d[pointCount], triangles, 0);
        for (int v = 0; v < pointCount; v++)
        {
            var around = topology.VertexTriangles[v];
            if (around.Count == 0) continue;
            //walking from triangle to triangle around the point must reach all of them
            int start = around[0], t = start, steps = 0;
            do
            {
                int i = Array.IndexOf(triangles, v, t * 3, 3) - t * 3;
                int previous = triangles[t * 3 + (i + 2) % 3];
                if (!topology.EdgeTriangle.TryGetValue((v, previous), out t)) return false;
                steps++;
            } while (t != start && steps <= around.Count);
            if (steps != around.Count) return false;
        }
        return true;
    }

    public static double SignedVolume(Vector3d[] points, int[] triangles)
    {
        double volume = 0;
        for (int i = 0; i < triangles.Length; i += 3)
            volume += Vector3d.Dot(points[triangles[i]], Vector3d.Cross(points[triangles[i + 1]], points[triangles[i + 2]]));
        return volume / 6;
    }

    /// <summary>
    /// The mesh without points that are inside a face or along a straight edge (as a union's clipping leaves): each is merged into a neighbor where that
    /// changes no triangle's facing. Points nothing uses are dropped
    /// </summary>
    public static (Vector3d[] Points, int[] Triangles) Simplify(Vector3d[] points, int[] triangles, double eps)
    {
        var current = triangles;
        while (true)
        {
            var topology = new MeshTopology(points, current, eps);
            var mutable = current.ToArray();
            var removed = new bool[current.Length / 3];
            //(merges in one round touch separate points, so each is checked against triangles no other has changed)
            var locked = new HashSet<int>();
            bool changed = false;
            for (int v = 0; v < points.Length; v++)
            {
                if (topology.VertexTriangles[v].Count == 0 || locked.Contains(v)) continue;
                foreach (int u in topology.CollapseTargets(v))
                {
                    if (locked.Contains(u) || !TryCollapse(topology, mutable, removed, v, u)) continue;
                    locked.Add(v);
                    locked.Add(u);
                    locked.UnionWith(topology.Neighbors(v));
                    changed = true;
                    break;
                }
            }
            if (!changed) break;
            var kept = new List<int>(mutable.Length);
            for (int t = 0; t < removed.Length; t++)
            {
                if (!removed[t]) kept.AddRange(mutable.AsSpan(t * 3, 3));
            }
            current = [.. kept];
        }
        return Compact(points, current);
    }

    /// <summary>Merges <paramref name="v"/> into <paramref name="u"/> in <paramref name="triangles"/>, if no triangle would flip or flatten, and the mesh stays one surface</summary>
    public static bool TryCollapse(MeshTopology topology, int[] triangles, bool[] removed, int v, int u)
    {
        if (!topology.EdgeTriangle.TryGetValue((v, u), out int t1) || !topology.EdgeTriangle.TryGetValue((u, v), out int t2)) return false;
        //the two triangles on the edge are the only ones the points share
        var shared = topology.Neighbors(v).Intersect(topology.Neighbors(u)).ToList();
        if (shared.Count != 2) return false;
        var points = topology.Points;
        double minHeight = topology.Eps * 0.1;
        var around = topology.VertexTriangles[v];
        foreach (int t in around)
        {
            if (t == t1 || t == t2) continue;
            int a = triangles[t * 3], b = triangles[t * 3 + 1], c = triangles[t * 3 + 2];
            if (a == v) a = u; else if (b == v) b = u; else c = u;
            if (topology.TrianglePlanes[t] is not { } before || Plane3d.Of(points[a], points[b], points[c]) is not { } after
                || Vector3d.Dot(before.Normal, after.Normal) < 0.999 || MinHeight(points[a], points[b], points[c]) < minHeight)
                return false;
        }
        foreach (int t in around)
        {
            if (t == t1 || t == t2)
            {
                removed[t] = true;
                continue;
            }
            for (int i = 0; i < 3; i++)
            {
                if (triangles[t * 3 + i] == v) triangles[t * 3 + i] = u;
            }
        }
        return true;
    }

    /// <summary>The triangle's least height: twice its area over its longest side</summary>
    public static double MinHeight(Vector3d a, Vector3d b, Vector3d c)
    {
        double longest = Math.Max((b - a).Length(), Math.Max((c - b).Length(), (a - c).Length()));
        return longest > 0 ? Vector3d.Cross(b - a, c - a).Length() / longest : 0;
    }

    /// <summary>The points the triangles use, renumbered keeping their order</summary>
    public static (Vector3d[] Points, int[] Triangles) Compact(Vector3d[] points, int[] triangles) => Compact(points, triangles, out _);

    /// <inheritdoc cref="Compact(Vector3d[], int[])"/>
    /// <param name="map">Each point's new number, or -1 if it's dropped</param>
    public static (Vector3d[] Points, int[] Triangles) Compact(Vector3d[] points, int[] triangles, out int[] map)
    {
        map = new int[points.Length];
        Array.Fill(map, -1);
        foreach (int p in triangles) map[p] = 0;
        var kept = new List<Vector3d>();
        for (int p = 0; p < points.Length; p++)
        {
            if (map[p] < 0) continue;
            map[p] = kept.Count;
            kept.Add(points[p]);
        }
        var renumbered = new int[triangles.Length];
        for (int i = 0; i < triangles.Length; i++) renumbered[i] = map[triangles[i]];
        return ([.. kept], renumbered);
    }

    /// <summary>The meshes of its separate parts (triangles joined through shared points), each renumbered</summary>
    public static List<(Vector3d[] Points, int[] Triangles, int[] Source)> Components(Vector3d[] points, int[] triangles)
    {
        int count = triangles.Length / 3;
        var parent = Enumerable.Range(0, points.Length).ToArray();
        int Find(int x)
        {
            while (parent[x] != x) x = parent[x] = parent[parent[x]];
            return x;
        }
        for (int t = 0; t < count; t++)
        {
            int a = Find(triangles[t * 3]);
            parent[Find(triangles[t * 3 + 1])] = a;
            parent[Find(triangles[t * 3 + 2])] = a;
        }
        var groups = new Dictionary<int, List<int>>();
        var order = new List<int>();
        for (int t = 0; t < count; t++)
        {
            int root = Find(triangles[t * 3]);
            if (!groups.TryGetValue(root, out var list))
            {
                groups[root] = list = [];
                order.Add(root);
            }
            list.Add(t);
        }
        var result = new List<(Vector3d[], int[], int[])>();
        foreach (int root in order)
        {
            var group = groups[root];
            var subset = new int[group.Count * 3];
            for (int i = 0; i < group.Count; i++) Array.Copy(triangles, group[i] * 3, subset, i * 3, 3);
            var (p, t) = Compact(points, subset);
            result.Add((p, t, [.. group]));
        }
        return result;
    }

    /// <summary>Whether <paramref name="p"/> is inside the closed mesh: its winding number, the solid angle its triangles fill seen from it</summary>
    public static bool Contains(Vector3d[] points, int[] triangles, Vector3d p)
    {
        double total = 0;
        for (int i = 0; i < triangles.Length; i += 3)
        {
            Vector3d a = points[triangles[i]] - p, b = points[triangles[i + 1]] - p, c = points[triangles[i + 2]] - p;
            double la = a.Length(), lb = b.Length(), lc = c.Length();
            double numerator = Vector3d.Dot(a, Vector3d.Cross(b, c));
            double denominator = la * lb * lc + Vector3d.Dot(a, b) * lc + Vector3d.Dot(b, c) * la + Vector3d.Dot(c, a) * lb;
            total += 2 * Math.Atan2(numerator, denominator);
        }
        return total > 2 * Math.PI;
    }

    /// <summary>Whether <paramref name="p"/>, on the triangle's plane, is inside it or within <paramref name="tolerance"/> of it</summary>
    public static bool InTriangle(Vector3d p, Vector3d a, Vector3d b, Vector3d c, Vector3d normal, double tolerance) =>
        Side(a, b, p, normal) >= -tolerance && Side(b, c, p, normal) >= -tolerance && Side(c, a, p, normal) >= -tolerance;

    /// <summary>How far <paramref name="p"/> is to the left of the line from <paramref name="a"/> to <paramref name="b"/>, seen down <paramref name="normal"/></summary>
    public static double Side(Vector3d a, Vector3d b, Vector3d p, Vector3d normal)
    {
        Vector3d ab = b - a;
        double length = ab.Length();
        return length > 0 ? Vector3d.Dot(Vector3d.Cross(ab, p - a), normal) / length : 0;
    }

    /// <summary>
    /// Triangulates a polygon (indices into <paramref name="points"/>, counterclockwise around <paramref name="normal"/>) by cutting off ears, into
    /// <paramref name="output"/>. Points along its sides are kept. False if it can't be (it crosses itself, seen down the normal)
    /// </summary>
    public static bool Triangulate(List<int> polygon, Vector3d normal, IReadOnlyList<Vector3d> points, double eps, List<int> output)
    {
        var loop = new List<int>(polygon);
        double minHeight = eps * 0.01;
        while (loop.Count > 3)
        {
            bool cut = false;
            for (int i = 0; i < loop.Count && !cut; i++)
            {
                int a = loop[(i + loop.Count - 1) % loop.Count], b = loop[i], c = loop[(i + 1) % loop.Count];
                Vector3d pa = points[a], pb = points[b], pc = points[c];
                //a corner turning left (not straight on), with no other point in or on the triangle it would cut off
                if (Side(pa, pc, pb, -normal) <= minHeight) continue;
                bool empty = true;
                foreach (int other in loop)
                {
                    if (other == a || other == b || other == c) continue;
                    Vector3d po = points[other];
                    if (InTriangle(po, pa, pb, pc, normal, minHeight) && Vector3d.Distance(po, pa) > minHeight && Vector3d.Distance(po, pc) > minHeight)
                    {
                        empty = false;
                        break;
                    }
                }
                if (!empty) continue;
                output.Add(a);
                output.Add(b);
                output.Add(c);
                loop.RemoveAt(i);
                cut = true;
            }
            if (!cut) return false;
        }
        if (loop.Count == 3)
        {
            if (Side(points[loop[0]], points[loop[2]], points[loop[1]], -normal) <= minHeight) return false;
            output.AddRange(loop);
        }
        return true;
    }

    /// <summary>A polygon's normal (Newell's), facing the way it's wound counterclockwise; its length is twice its area</summary>
    public static Vector3d PolygonNormal(IReadOnlyList<int> polygon, IReadOnlyList<Vector3d> points)
    {
        Vector3d normal = Vector3d.Zero;
        for (int i = 0; i < polygon.Count; i++) normal += Vector3d.Cross(points[polygon[i]], points[polygon[(i + 1) % polygon.Count]]);
        return normal;
    }

    #region Self-intersection

    /// <summary>
    /// Whether the closed mesh is a solid an edit may leave: no triangle without area, none crossing or touching another (other than at the points and
    /// edges they share), and enclosing a volume, which is thicker than the tolerance somewhere (else it has no hull for a commit to write). With
    /// <paramref name="moved"/>, only triangles using those points are checked against the rest
    /// </summary>
    public static bool IsSound(Vector3d[] points, int[] triangles, double eps, IReadOnlyCollection<int> moved = null)
    {
        int count = triangles.Length / 3;
        if (count < 4) return false;
        double tolerance = eps * 0.01, minHeight = eps * 0.1;
        var planes = new Plane3d[count];
        var min = new Vector3d[count];
        var max = new Vector3d[count];
        var check = new List<int>();
        var movedSet = moved is null ? null : new HashSet<int>(moved);
        for (int t = 0; t < count; t++)
        {
            Vector3d a = points[triangles[t * 3]], b = points[triangles[t * 3 + 1]], c = points[triangles[t * 3 + 2]];
            min[t] = Vector3d.Min(a, Vector3d.Min(b, c));
            max[t] = Vector3d.Max(a, Vector3d.Max(b, c));
            bool changed = movedSet is null || movedSet.Contains(triangles[t * 3]) || movedSet.Contains(triangles[t * 3 + 1]) || movedSet.Contains(triangles[t * 3 + 2]);
            if (Plane3d.Of(a, b, c) is not { } plane) return false;
            planes[t] = plane;
            if (!changed) continue;
            if (MinHeight(a, b, c) < minHeight) return false;
            check.Add(t);
        }
        double area = 0;
        for (int t = 0; t < count; t++)
        {
            Vector3d a = points[triangles[t * 3]];
            area += Vector3d.Cross(points[triangles[t * 3 + 1]] - a, points[triangles[t * 3 + 2]] - a).Length() / 2;
        }
        var checkedSet = new HashSet<int>(check);
        foreach (int s in check)
        {
            for (int t = 0; t < count; t++)
            {
                if (t == s || checkedSet.Contains(t) && t < s) continue;
                if (min[s].X > max[t].X + tolerance || min[t].X > max[s].X + tolerance || min[s].Y > max[t].Y + tolerance || min[t].Y > max[s].Y + tolerance
                    || min[s].Z > max[t].Z + tolerance || min[t].Z > max[s].Z + tolerance)
                    continue;
                if (Intersect(points, triangles, planes, s, t, tolerance)) return false;
            }
        }
        double volume = SignedVolume(points, triangles);
        if (volume <= 0) return false;
        //(points all within the hull's tolerance of a plane enclose at most that tolerance times the area, so only a mesh that thin needs its hull built)
        Vector3d[] used = [.. triangles.Distinct().Select(i => points[i])];
        return volume > Tolerance(used) * area || ConvexHull3D.Triangles(used) is not null;
    }

    private static bool Intersect(Vector3d[] points, int[] triangles, Plane3d[] planes, int s, int t, double tolerance)
    {
        Span<int> sv = [triangles[s * 3], triangles[s * 3 + 1], triangles[s * 3 + 2]];
        Span<int> tv = [triangles[t * 3], triangles[t * 3 + 1], triangles[t * 3 + 2]];
        int shared = 0, si = -1, ti = -1;
        for (int i = 0; i < 3; i++)
        {
            int j = tv.IndexOf(sv[i]);
            if (j < 0) continue;
            shared++;
            si = i;
            ti = j;
        }
        Plane3d ps = planes[s], pt = planes[t];
        bool coplanar = Math.Abs(ps.Distance(points[tv[0]])) <= tolerance && Math.Abs(ps.Distance(points[tv[1]])) <= tolerance
                        && Math.Abs(ps.Distance(points[tv[2]])) <= tolerance;
        switch (shared)
        {
            case 3:
                return true;
            case 2:
            {
                //folded onto each other: on one plane, with their third points on the same side of the edge
                if (!coplanar) return false;
                int k = 0, d = -1;
                for (int i = 0; i < 3; i++)
                {
                    if (tv.IndexOf(sv[i]) < 0) k = i;
                    if (sv.IndexOf(tv[i]) < 0) d = tv[i];
                }
                Vector3d a = points[sv[(k + 1) % 3]], b = points[sv[(k + 2) % 3]];
                return Side(a, b, points[sv[k]], ps.Normal) * Side(a, b, points[d], ps.Normal) > 0;
            }
            case 1:
            {
                //(rotated so the shared point comes first)
                Vector3d v = points[sv[si]];
                Vector3d a = points[sv[(si + 1) % 3]], b = points[sv[(si + 2) % 3]], c = points[tv[(ti + 1) % 3]], d = points[tv[(ti + 2) % 3]];
                if (coplanar)
                {
                    //their corners at the shared point overlap
                    if (Vector3d.Dot(ps.Normal, pt.Normal) < 0) (c, d) = (d, c);
                    Vector3d n = ps.Normal;
                    return InCorner(v, a, b, c, n, tolerance) || InCorner(v, a, b, d, n, tolerance) || InCorner(v, c, d, a, n, tolerance)
                           || InCorner(v, c, d, b, n, tolerance)
                           || Vector3d.Distance(Direction(v, a), Direction(v, c)) < 1e-9 && Vector3d.Distance(Direction(v, b), Direction(v, d)) < 1e-9;
                }
                return SegmentHits(a, b, points[tv[0]], points[tv[1]], points[tv[2]], pt, tolerance)
                       || SegmentHits(c, d, points[sv[0]], points[sv[1]], points[sv[2]], ps, tolerance);
            }
            default:
            {
                Vector3d s0 = points[sv[0]], s1 = points[sv[1]], s2 = points[sv[2]], t0 = points[tv[0]], t1 = points[tv[1]], t2 = points[tv[2]];
                return SegmentHits(s0, s1, t0, t1, t2, pt, tolerance) || SegmentHits(s1, s2, t0, t1, t2, pt, tolerance) || SegmentHits(s2, s0, t0, t1, t2, pt, tolerance)
                       || SegmentHits(t0, t1, s0, s1, s2, ps, tolerance) || SegmentHits(t1, t2, s0, s1, s2, ps, tolerance) || SegmentHits(t2, t0, s0, s1, s2, ps, tolerance);
            }
        }
    }

    private static Vector3d Direction(Vector3d from, Vector3d to)
    {
        Vector3d d = to - from;
        double length = d.Length();
        return length > 0 ? d / length : d;
    }

    /// <summary>Whether <paramref name="p"/>'s direction from <paramref name="v"/> is strictly inside the corner from <paramref name="a"/> round to <paramref name="b"/></summary>
    private static bool InCorner(Vector3d v, Vector3d a, Vector3d b, Vector3d p, Vector3d normal, double tolerance)
    {
        Vector3d da = Direction(v, a), db = Direction(v, b), dp = Direction(v, p);
        const double angle = 1e-7;
        return Vector3d.Dot(Vector3d.Cross(da, dp), normal) > angle && Vector3d.Dot(Vector3d.Cross(dp, db), normal) > angle;
    }

    /// <summary>Whether the segment from <paramref name="p"/> to <paramref name="q"/> meets or touches the triangle</summary>
    private static bool SegmentHits(Vector3d p, Vector3d q, Vector3d a, Vector3d b, Vector3d c, Plane3d plane, double tolerance)
    {
        double dp = plane.Distance(p), dq = plane.Distance(q);
        if (dp > tolerance && dq > tolerance || dp < -tolerance && dq < -tolerance) return false;
        Vector3d n = plane.Normal;
        if (Math.Abs(dp) <= tolerance && Math.Abs(dq) <= tolerance)
        {
            //along its plane: an end in it, or crossing a side
            return InTriangle(p, a, b, c, n, tolerance) || InTriangle(q, a, b, c, n, tolerance)
                   || SegmentsCross(p, q, a, b, n, tolerance) || SegmentsCross(p, q, b, c, n, tolerance) || SegmentsCross(p, q, c, a, n, tolerance);
        }
        double f = Math.Clamp(dp / (dp - dq), 0, 1);
        return InTriangle(p + (q - p) * f, a, b, c, n, tolerance);
    }

    /// <summary>Whether two segments on a plane meet, seen down its normal</summary>
    private static bool SegmentsCross(Vector3d p, Vector3d q, Vector3d a, Vector3d b, Vector3d normal, double tolerance)
    {
        double s1 = Side(a, b, p, normal), s2 = Side(a, b, q, normal), s3 = Side(p, q, a, normal), s4 = Side(p, q, b, normal);
        return (s1 <= tolerance && s2 >= -tolerance || s1 >= -tolerance && s2 <= tolerance)
               && (s3 <= tolerance && s4 >= -tolerance || s3 >= -tolerance && s4 <= tolerance)
               //(collinear segments: they overlap)
               && (Math.Abs(s1) > tolerance || Math.Abs(s2) > tolerance || Overlap(p, q, a, b, tolerance));
    }

    private static bool Overlap(Vector3d p, Vector3d q, Vector3d a, Vector3d b, double tolerance)
    {
        Vector3d axis = q - p;
        double length = axis.Length();
        if (!(length > 0)) return Vector3d.Distance(p, a) <= tolerance;
        axis /= length;
        double ta = Vector3d.Dot(a - p, axis), tb = Vector3d.Dot(b - p, axis);
        return Math.Max(ta, tb) >= -tolerance && Math.Min(ta, tb) <= length + tolerance;
    }

    #endregion
}
