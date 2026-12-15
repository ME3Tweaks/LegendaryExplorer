using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.PhysX;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// One solid of a volume's shape, in its component's space: a closed mesh of triangles, which needn't be convex. Its faces are its triangles that lie on
/// one plane and are joined, other than across the edges a face was split along; its drawn edges are those between faces. Immutable: an edit makes a new
/// one, or null if the edit would leave it crossing or touching itself, or flat
/// </summary>
public sealed class VolumePiece
{
    public IReadOnlyList<Vector3> Points { get; }

    /// <summary>Triangles as indices into <see cref="Points"/>, wound counterclockwise seen from outside</summary>
    public IReadOnlyList<int> Triangles { get; }

    /// <summary>The hulls (ConvexElems) it was read from, which a commit writes back as they were while it's unedited; null once it's edited</summary>
    internal IReadOnlyList<StructProperty> Stored { get; }

    /// <summary>Edits along which faces were split (<see cref="WithFaceSplit"/>), as pairs of indices into <see cref="Points"/>, lowest first</summary>
    internal IReadOnlySet<(int, int)> Splits { get; }

    private Vector3d[] exact;
    internal Vector3d[] Exact => exact ??= Points.Select(p => new Vector3d(p)).ToArray();

    private MeshTopology topology;
    internal MeshTopology Topology => topology ??= new MeshTopology(Exact, [.. Triangles], MeshGeometry.Tolerance(Exact), Splits);

    internal VolumePiece(IReadOnlyList<Vector3> points, IReadOnlyList<int> triangles, IReadOnlyList<StructProperty> stored = null, IReadOnlySet<(int, int)> splits = null)
    {
        Points = points;
        Triangles = triangles;
        Stored = stored;
        Splits = splits ?? new HashSet<(int, int)>();
    }

    private VolumePiece(Vector3d[] points, int[] triangles, IReadOnlySet<(int, int)> splits) : this(points.Select(p => p.ToVector3()).ToArray(), triangles, null, splits) { }

    private bool IsSound(IReadOnlyCollection<int> moved = null) => MeshGeometry.IsSound(Exact, [.. Triangles], Topology.Eps, moved);

    #region Drawing

    /// <summary>Its edges between faces, each once, as pairs of indices into <see cref="Points"/></summary>
    public IEnumerable<(int A, int B)> Edges() => Topology.VisibleEdges();

    public int FaceCount => Topology.Faces.Count;

    /// <summary>A point inside the face, near its middle</summary>
    public Vector3 FaceCenter(int face) => Topology.FaceCenter(Topology.Faces[face]).ToVector3();

    /// <summary>Which way the face faces</summary>
    public Vector3 FaceNormal(int face) => Topology.Faces[face].Plane.Normal.ToVector3();

    /// <summary>Whether the point is a corner of the shape, rather than inside a face or along a straight edge, where it changes nothing</summary>
    public bool IsCorner(int index) => Topology.IsCorner(index);

    #endregion

    #region Edits

    /// <summary>
    /// The piece with points moved to <paramref name="positions"/>, the faces they're in bending as wholes (<see cref="Bent"/>); null if that would make it
    /// cross or touch itself
    /// </summary>
    public VolumePiece Moved(IReadOnlyDictionary<int, Vector3> positions)
    {
        var points = Points.ToArray();
        foreach (var (index, position) in positions) points[index] = position;
        Vector3d[] exactPoints = [.. points.Select(p => new Vector3d(p))];
        var topology = Topology;
        int[] triangles = [.. Triangles];
        var changed = positions.Keys.ToHashSet();
        foreach (int f in positions.Keys.SelectMany(v => topology.VertexTriangles[v]).Select(t => topology.TriangleFace[t]).Distinct())
        {
            var face = topology.Faces[f];
            int[] bent = Bent(topology, face, exactPoints, positions);
            for (int k = 0; k < face.Triangles.Count; k++)
            {
                var triangle = triangles.AsSpan(face.Triangles[k] * 3, 3);
                var now = bent.AsSpan(k * 3, 3);
                if (triangle.SequenceEqual(now)) continue;
                now.CopyTo(triangle);
                changed.UnionWith(now.ToArray());
            }
        }
        var moved = new VolumePiece(points, triangles, null, Splits);
        return moved.IsSound(changed) ? moved : null;
    }

    /// <summary>
    /// The triangles of a face some of whose points have moved (<paramref name="positions"/>, making them <paramref name="points"/>), as many as it had.
    /// Which triangles it had is no choice of the user's, who sees only its edges, so the shape mustn't depend on them. If it's still flat, they're kept
    /// unless they've folded over. If not, it bends outward only, if it can: a point pulled out of it is joined to all of it, and a corner pushed in cuts
    /// the corner off. If it can't, as with a point pushed in from the middle of an edge, the points moved are joined to as much of it as they can be
    /// </summary>
    private static int[] Bent(MeshTopology topology, MeshFace face, Vector3d[] points, IReadOnlyDictionary<int, Vector3> positions)
    {
        double eps = topology.Eps;
        int[] triangles = [.. face.Triangles.SelectMany(t => new[] { topology.Corner(t, 0), topology.Corner(t, 1), topology.Corner(t, 2) })];
        if (triangles.Length == 3) return triangles;
        Vector3d normal = Vector3d.Zero;
        for (int i = 0; i < triangles.Length; i += 3)
            normal += Vector3d.Cross(points[triangles[i + 1]] - points[triangles[i]], points[triangles[i + 2]] - points[triangles[i]]);
        double area = normal.Length();
        if (!(area > 0)) return triangles;
        normal /= area;
        var heights = triangles.Select(v => Vector3d.Dot(normal, points[v])).ToArray();
        if (heights.Max() - heights.Min() <= eps * 2)
        {
            if (!Folded(triangles)) return triangles;
            int[] joined = [.. triangles];
            Flip(joined, topology.Points, face.Plane.Normal, eps, TowardMoved);
            if (!Folded(joined)) return joined;
            //(filling the outline drops any points inside it, so there'd be fewer triangles)
            var filled = new List<int>();
            return BoundaryLoop(topology, face) is { } loop && MeshGeometry.Triangulate(loop, normal, points, eps, filled) && filled.Count == triangles.Length
                ? [.. filled] : triangles;
        }
        if (Flip(triangles, topology.Points, face.Plane.Normal, eps, (u, v, w, x) => TurnsIn(points, u, v, w, x, eps)))
            Flip(triangles, topology.Points, face.Plane.Normal, eps, TowardMoved);
        return triangles;

        bool Folded(int[] of)
        {
            for (int i = 0; i < of.Length; i += 3)
            {
                Vector3d a = points[of[i]], b = points[of[i + 1]], c = points[of[i + 2]];
                if (Vector3d.Dot(Vector3d.Cross(b - a, c - a), normal) <= 0 || MeshGeometry.MinHeight(a, b, c) < eps) return true;
            }
            return false;
        }

        bool TowardMoved(int u, int v, int w, int x)
        {
            int Moved(int i) => positions.ContainsKey(i) ? 1 : 0;
            return Moved(w) + Moved(x) > Moved(u) + Moved(v);
        }
    }

    /// <summary>Whether the triangles (u, v, w) and (v, u, x) turn in along the edge between them</summary>
    private static bool TurnsIn(Vector3d[] points, int u, int v, int w, int x, double eps) =>
        Plane3d.Of(points[u], points[v], points[w]) is { } one && Plane3d.Of(points[v], points[u], points[x]) is { } other
        && one.Distance(points[x]) > eps && other.Distance(points[w]) > eps;

    /// <summary>
    /// Swaps each edge inside a patch of triangles that <paramref name="should"/> be (given the triangles either side of it, (u, v, w) and (v, u, x), as
    /// u, v, w and x) for the one between w and x, until none can be: only where the two triangles make a convex quad, with the points at
    /// <paramref name="at"/>, seen down <paramref name="normal"/>. Each swap must bring the patch nearer to something (bigger, or with more edges at some
    /// points), so that it ends. Returns whether any edge is left that should be swapped but can't
    /// </summary>
    private static bool Flip(int[] triangles, Vector3d[] at, Vector3d normal, double eps, Func<int, int, int, int, bool> should)
    {
        while (true)
        {
            bool flipped = false, left = false;
            var edges = new Dictionary<(int, int), int>();
            for (int i = 0; i < triangles.Length; i++) edges[(triangles[i], triangles[i / 3 * 3 + (i + 1) % 3])] = i;
            foreach (var ((u, v), i) in edges)
            {
                if (u > v || !edges.TryGetValue((v, u), out int j)) continue;
                int w = triangles[i / 3 * 3 + (i + 2) % 3], x = triangles[j / 3 * 3 + (j + 2) % 3];
                if (!should(u, v, w, x)) continue;
                left = true;
                if (!Faces(x, v, w) || !Faces(x, w, u)) continue;
                ((int[])[x, v, w]).CopyTo(triangles, i / 3 * 3);
                ((int[])[x, w, u]).CopyTo(triangles, j / 3 * 3);
                flipped = true;
                break;
            }
            if (!flipped) return left;
        }

        bool Faces(int a, int b, int c) =>
            Vector3d.Dot(Vector3d.Cross(at[b] - at[a], at[c] - at[a]), normal) > 0 && MeshGeometry.MinHeight(at[a], at[b], at[c]) > eps;
    }

    /// <summary>The piece with a point added at the middle of the edge from <paramref name="a"/> to <paramref name="b"/>, which changes its shape not at all</summary>
    public VolumePiece WithPointOnEdge(int a, int b, out int added) => WithPointOnEdge(a, b, (Points[a] + Points[b]) / 2, out added);

    private VolumePiece WithPointOnEdge(int a, int b, Vector3 at, out int added)
    {
        added = Points.Count;
        var edges = Topology.EdgeTriangle;
        if (!edges.TryGetValue((a, b), out int t1) || !edges.TryGetValue((b, a), out int t2)) return null;
        var triangles = Triangles.ToList();
        SplitEdgeOf(triangles, t1, a, b, added);
        SplitEdgeOf(triangles, t2, b, a, added);
        //(a split edge is split along its length)
        var splits = new HashSet<(int, int)>(Splits);
        if (splits.Remove(MeshTopology.Edge(a, b)))
        {
            splits.Add(MeshTopology.Edge(a, added));
            splits.Add(MeshTopology.Edge(added, b));
        }
        return new VolumePiece([.. Points, at], triangles, null, splits);
    }

    /// <summary>Splits triangle <paramref name="t"/>'s edge from <paramref name="a"/> to <paramref name="b"/> at point <paramref name="m"/>, into two triangles</summary>
    private static void SplitEdgeOf(List<int> triangles, int t, int a, int b, int m)
    {
        int c = triangles[t * 3] != a && triangles[t * 3] != b ? triangles[t * 3] : triangles[t * 3 + 1] != a && triangles[t * 3 + 1] != b ? triangles[t * 3 + 1] : triangles[t * 3 + 2];
        triangles[t * 3] = a;
        triangles[t * 3 + 1] = m;
        triangles[t * 3 + 2] = c;
        triangles.AddRange([m, b, c]);
    }

    /// <summary>The piece with a point added in the middle of the face (<see cref="FaceCenter"/>), which changes its shape not at all</summary>
    public VolumePiece WithPointOnFace(int face, out int added)
    {
        added = Points.Count;
        var topology = Topology;
        var meshFace = topology.Faces[face];
        Vector3d at = topology.FaceCenter(meshFace);
        Vector3d normal = meshFace.Plane.Normal;
        foreach (int t in meshFace.Triangles)
        {
            int a = topology.Corner(t, 0), b = topology.Corner(t, 1), c = topology.Corner(t, 2);
            var p = topology.Points;
            if (!MeshGeometry.InTriangle(at, p[a], p[b], p[c], normal, topology.Eps)) continue;
            //(on one of its sides, as a box face's middle is on its diagonal: that side is split)
            foreach (var (from, to) in (ReadOnlySpan<(int, int)>)[(a, b), (b, c), (c, a)])
            {
                if (Math.Abs(MeshGeometry.Side(p[from], p[to], at, normal)) <= topology.Eps) return WithPointOnEdge(from, to, at.ToVector3(), out added);
            }
            var triangles = Triangles.ToList();
            triangles[t * 3 + 2] = added;
            triangles.AddRange([b, c, added, c, a, added]);
            return new VolumePiece([.. Points, at.ToVector3()], triangles, null, Splits);
        }
        return null;
    }

    /// <summary>
    /// The piece with the face pushed out along its normal by <paramref name="distance"/> (in by a negative one), joined to where it was by new faces
    /// around it, or moved if the faces around it lie along the push; null if that would make it cross or touch itself. <paramref name="moved"/> are the
    /// extruded face's points
    /// </summary>
    public VolumePiece Extruded(int face, float distance, out int[] moved)
    {
        var topology = Topology;
        var meshFace = topology.Faces[face];
        var inFace = meshFace.Triangles.ToHashSet();
        var boundary = new List<(int A, int B)>();
        var corners = new SortedSet<int>();
        foreach (int t in meshFace.Triangles)
        {
            for (int e = 0; e < 3; e++)
            {
                int a = topology.Corner(t, e), b = topology.Corner(t, (e + 1) % 3);
                corners.Add(a);
                if (!topology.EdgeTriangle.TryGetValue((b, a), out int other) || !inFace.Contains(other)) boundary.Add((a, b));
            }
        }
        Vector3 offset = meshFace.Plane.Normal.ToVector3() * distance;
        var points = Points.ToList();
        //where every other face at its points lies along the push (as a box's sides do), the face just moves, and they stretch or shrink with it: new faces
        //joining it to where it was would lie on them (facing the other way, when it's pushed in)
        double along = MeshGeometry.ShippingTolerance(Exact) / Math.Abs(distance);
        bool slides = corners.SelectMany(v => topology.VertexTriangles[v]).Where(t => !inFace.Contains(t))
            .All(t => Math.Abs(Vector3d.Dot(topology.Faces[topology.TriangleFace[t]].Plane.Normal, meshFace.Plane.Normal)) <= along);
        if (slides)
        {
            moved = [.. corners];
            return Moved(corners.ToDictionary(v => v, v => Points[v] + offset));
        }
        //the face's points along its edges are copied, to be joined to by its sides; those inside it move with it
        var copies = new Dictionary<int, int>();
        foreach (var (a, _) in boundary)
        {
            if (copies.ContainsKey(a)) continue;
            copies[a] = points.Count;
            points.Add(Points[a] + offset);
        }
        foreach (int v in corners)
        {
            if (!copies.ContainsKey(v)) points[v] += offset;
        }
        var triangles = Triangles.ToList();
        foreach (int t in meshFace.Triangles)
        {
            for (int i = 0; i < 3; i++)
            {
                if (copies.TryGetValue(triangles[t * 3 + i], out int copy)) triangles[t * 3 + i] = copy;
            }
        }
        foreach (var (a, b) in boundary) triangles.AddRange([a, b, copies[b], a, copies[b], copies[a]]);
        moved = [.. corners.Select(v => copies.TryGetValue(v, out int copy) ? copy : v)];
        var extruded = new VolumePiece(points, triangles, null, Splits);
        return extruded.IsSound() ? extruded : null;
    }

    /// <summary>
    /// The piece without <paramref name="removed"/> points: each one's triangles are replaced by triangles across the hole they leave, or if that would make
    /// it cross itself, it's merged into one of its neighbors. Null if a point can be removed neither way
    /// </summary>
    public VolumePiece Without(IEnumerable<int> removed)
    {
        Vector3d[] points = Exact;
        int[] triangles = [.. Triangles];
        double eps = Topology.Eps;
        foreach (int v in removed.Distinct())
        {
            if (RemovePoint(points, triangles, v, eps) is not { } remaining) return null;
            triangles = remaining;
        }
        var (compactPoints, compactTriangles) = MeshGeometry.Compact(points, triangles, out int[] map);
        var piece = new VolumePiece(compactPoints, compactTriangles, RenumberedSplits(compactTriangles, map));
        return piece.IsSound() ? piece : null;
    }

    /// <summary>The splits renumbered by <paramref name="map"/>, without those whose points are gone or that are no longer edges</summary>
    private HashSet<(int, int)> RenumberedSplits(int[] triangles, int[] map)
    {
        var edges = new HashSet<(int, int)>();
        for (int i = 0; i < triangles.Length; i += 3)
        {
            for (int e = 0; e < 3; e++) edges.Add(MeshTopology.Edge(triangles[i + e], triangles[i + (e + 1) % 3]));
        }
        var splits = new HashSet<(int, int)>();
        foreach (var (a, b) in Splits)
        {
            if (map[a] < 0 || map[b] < 0) continue;
            var edge = MeshTopology.Edge(map[a], map[b]);
            if (edges.Contains(edge)) splits.Add(edge);
        }
        return splits;
    }

    /// <summary>
    /// The piece with the face both points are on split in two along the line between them, so each part can be extruded alone; null, with why, if they
    /// aren't both on the edge of one face, or the line between them isn't across it. Points inside the face (which change nothing) are dropped;
    /// <paramref name="map"/> gives each point's new number (-1 if it's dropped)
    /// </summary>
    public VolumePiece WithFaceSplit(int p, int q, out string refusal, out int[] map)
    {
        map = null;
        var topology = Topology;
        var edge = MeshTopology.Edge(p, q);
        if (Splits.Contains(edge))
        {
            refusal = "The face is already split between those points.";
            return null;
        }
        //already an edge: across a face, it only needs marking
        if (topology.EdgeTriangle.TryGetValue((p, q), out int t1) && topology.EdgeTriangle.TryGetValue((q, p), out int t2))
        {
            if (topology.TriangleFace[t1] != topology.TriangleFace[t2])
            {
                refusal = "Those points are already joined by an edge.";
                return null;
            }
            map = [.. Enumerable.Range(0, Points.Count)];
            refusal = null;
            return new VolumePiece(Points, Triangles, null, new HashSet<(int, int)>(Splits) { edge });
        }
        refusal = "Select two points on the edge of one face, which the line between them crosses.";
        foreach (var face in topology.Faces)
        {
            var loop = BoundaryLoop(topology, face);
            if (loop is null) continue;
            int ip = loop.IndexOf(p), iq = loop.IndexOf(q);
            if (ip < 0 || iq < 0) continue;
            Vector3d normal = face.Plane.Normal;
            var exactPoints = Exact;
            // the line must run inside the face: its middle in it, crossing none of its sides
            Vector3d a = exactPoints[p], b = exactPoints[q];
            if (!InPolygon(loop, exactPoints, (a + b) / 2, normal)) continue;
            bool crosses = false;
            for (int k = 0; k < loop.Count && !crosses; k++)
            {
                int c = loop[k], d = loop[(k + 1) % loop.Count];
                //(through another point of its edge, or across a side)
                if (c != p && c != q && DistanceToSegment(exactPoints[c], a, b) <= topology.Eps) crosses = true;
                else if (c != p && c != q && d != p && d != q) crosses = ProperlyCross(a, b, exactPoints[c], exactPoints[d], normal, topology.Eps);
            }
            if (crosses) continue;
            var first = new List<int>();
            for (int k = ip; ; k = (k + 1) % loop.Count)
            {
                first.Add(loop[k]);
                if (k == iq) break;
            }
            var second = new List<int>();
            for (int k = iq; ; k = (k + 1) % loop.Count)
            {
                second.Add(loop[k]);
                if (k == ip) break;
            }
            var fill = new List<int>();
            if (!MeshGeometry.Triangulate(first, normal, exactPoints, topology.Eps, fill) || !MeshGeometry.Triangulate(second, normal, exactPoints, topology.Eps, fill)) continue;
            var inFace = face.Triangles.ToHashSet();
            var triangles = new List<int>();
            for (int t = 0; t < Triangles.Count / 3; t++)
            {
                if (!inFace.Contains(t)) triangles.AddRange([Triangles[t * 3], Triangles[t * 3 + 1], Triangles[t * 3 + 2]]);
            }
            triangles.AddRange(fill);
            var (compactPoints, compactTriangles) = MeshGeometry.Compact(exactPoints, [.. triangles], out map);
            var splits = RenumberedSplits(compactTriangles, map);
            splits.Add(MeshTopology.Edge(map[p], map[q]));
            var split = new VolumePiece(compactPoints, compactTriangles, splits);
            if (!split.IsSound()) continue;
            refusal = null;
            return split;
        }
        map = null;
        return null;
    }

    /// <summary>The points around the face's edge, in order; null if it has holes, or its edge touches itself</summary>
    private static List<int> BoundaryLoop(MeshTopology topology, MeshFace face)
    {
        var inFace = face.Triangles.ToHashSet();
        var next = new Dictionary<int, int>();
        foreach (int t in face.Triangles)
        {
            for (int e = 0; e < 3; e++)
            {
                int a = topology.Corner(t, e), b = topology.Corner(t, (e + 1) % 3);
                if (topology.EdgeTriangle.TryGetValue((b, a), out int other) && inFace.Contains(other)) continue;
                if (!next.TryAdd(a, b)) return null;
            }
        }
        if (next.Count < 3) return null;
        var loop = new List<int>();
        int start = next.Keys.First(), v = start;
        do
        {
            loop.Add(v);
            if (!next.TryGetValue(v, out v) || loop.Count > next.Count) return null;
        } while (v != start);
        return loop.Count == next.Count ? loop : null;
    }

    private static bool InPolygon(List<int> loop, Vector3d[] points, Vector3d p, Vector3d normal)
    {
        //(the winding of the loop around the point, seen down the normal)
        double angle = 0;
        for (int k = 0; k < loop.Count; k++)
        {
            Vector3d a = points[loop[k]] - p, b = points[loop[(k + 1) % loop.Count]] - p;
            angle += Math.Atan2(Vector3d.Dot(Vector3d.Cross(a, b), normal), Vector3d.Dot(a, b));
        }
        return Math.Abs(angle) > Math.PI;
    }

    private static bool ProperlyCross(Vector3d a, Vector3d b, Vector3d c, Vector3d d, Vector3d normal, double eps)
    {
        double s1 = MeshGeometry.Side(c, d, a, normal), s2 = MeshGeometry.Side(c, d, b, normal), s3 = MeshGeometry.Side(a, b, c, normal), s4 = MeshGeometry.Side(a, b, d, normal);
        return (s1 > eps && s2 < -eps || s1 < -eps && s2 > eps) && (s3 > eps && s4 < -eps || s3 < -eps && s4 > eps);
    }

    private static double DistanceToSegment(Vector3d p, Vector3d a, Vector3d b)
    {
        Vector3d ab = b - a;
        double t = Math.Clamp(Vector3d.Dot(p - a, ab) / ab.LengthSquared(), 0, 1);
        return Vector3d.Distance(p, a + ab * t);
    }

    private static int[] RemovePoint(Vector3d[] points, int[] triangles, int v, double eps)
    {
        var topology = new MeshTopology(points, triangles, eps);
        var around = topology.VertexTriangles[v];
        if (around.Count == 0) return triangles;
        //the ring of points around it, in the order its triangles' outer edges run
        var ring = new List<int>();
        int t = around[0];
        for (int step = 0; step < around.Count; step++)
        {
            int i = Array.IndexOf(triangles, v, t * 3, 3) - t * 3;
            int next = triangles[t * 3 + (i + 1) % 3], previous = triangles[t * 3 + (i + 2) % 3];
            ring.Add(next);
            if (!topology.EdgeTriangle.TryGetValue((v, previous), out t)) return null;
        }
        if (ring.Distinct().Count() != ring.Count) return null;
        var rest = new List<int>();
        var aroundSet = around.ToHashSet();
        for (int k = 0; k < triangles.Length / 3; k++)
        {
            if (!aroundSet.Contains(k)) rest.AddRange(triangles.AsSpan(k * 3, 3));
        }
        var fill = new List<int>();
        Vector3d normal = MeshGeometry.PolygonNormal(ring, points);
        if (normal.Length() > 0 && MeshGeometry.Triangulate(ring, normal / normal.Length(), points, eps, fill))
        {
            //(bent outward where it can be, so a point pulled out of a box's edge leaves the box. Two points with an edge between them elsewhere on the
            //piece mustn't get another one here: the surface would meet itself along it)
            int[] across = [.. fill];
            Flip(across, points, normal, eps, (u, v, w, x) => !topology.EdgeTriangle.ContainsKey((w, x))
                && (topology.EdgeTriangle.ContainsKey((u, v)) || TurnsIn(points, u, v, w, x, eps)));
            int[] filled = [.. rest, .. across];
            if (MeshGeometry.IsClosed(filled) && MeshGeometry.IsSound(points, filled, eps, ring)) return filled;
        }
        foreach (int u in ring)
        {
            var collapsed = triangles.ToArray();
            var gone = new bool[triangles.Length / 3];
            if (!MeshGeometry.TryCollapse(topology, collapsed, gone, v, u)) continue;
            var kept = new List<int>();
            for (int k = 0; k < gone.Length; k++)
            {
                if (!gone[k]) kept.AddRange(collapsed.AsSpan(k * 3, 3));
            }
            int[] result = [.. kept];
            if (MeshGeometry.IsSound(points, result, eps, [u])) return result;
        }
        return null;
    }

    /// <summary>A copy of the piece, which a commit stores as new hulls</summary>
    public VolumePiece Copy() => new(Points, Triangles, null, Splits);

    #endregion

    /// <summary>Its hulls as a commit stores them: those it was read from if it's unedited, else convex pieces of it, as PhysX makes them from their corners</summary>
    internal IEnumerable<StructProperty> ToConvexElems() => Stored?.Select(s => (StructProperty)s.DeepClone())
        ?? ConvexDecomposition.Hulls(Exact, [.. Triangles]).Select(h => KConvexElem.CreateFromHull([.. h.Select(p => p.ToVector3())]).GetStructProperty());

}

/// <summary>
/// A volume's shape: its BrushComponent's hulls (BrushAggGeom's ConvexElems), which the game collides and touches with, as the solids they make
/// together (<see cref="HullUnion"/>), one piece for each group of hulls that touch or overlap. Cooked volumes' brush models are empty, so these are all
/// the shape they have. A commit stores each edited piece as convex hulls again (<see cref="ConvexDecomposition"/>). Immutable: an edit makes a new one
/// </summary>
public sealed class VolumeShape
{
    public IReadOnlyList<VolumePiece> Pieces { get; }

    public VolumeShape(IReadOnlyList<VolumePiece> pieces) => Pieces = pieces;

    /// <summary>The shape of a BrushAggGeom; empty if it has no hulls with volume</summary>
    public static VolumeShape Read(StructProperty aggGeom)
    {
        var elems = aggGeom?.GetProp<ArrayProperty<StructProperty>>("ConvexElems")?.ToList() ?? [];
        var hulls = elems.Select(e => (e.GetProp<ArrayProperty<StructProperty>>("VertexData") ?? Enumerable.Empty<StructProperty>()).Select(CommonStructs.GetVector3).ToArray()).ToList();
        var pieces = HullUnion.Union(hulls).Select(part => new VolumePiece(part.Points.Select(p => p.ToVector3()).ToArray(), part.Triangles, part.Hulls.Select(h => elems[h]).ToArray()));
        return new VolumeShape([.. pieces]);
    }

    /// <summary>The shape with <paramref name="piece"/> in place of the one at <paramref name="index"/>, or added if <paramref name="index"/> is the count</summary>
    public VolumeShape With(int index, VolumePiece piece)
    {
        var pieces = Pieces.ToList();
        if (index == pieces.Count) pieces.Add(piece);
        else pieces[index] = piece;
        return new VolumeShape(pieces);
    }

    public VolumeShape Without(int index)
    {
        var pieces = Pieces.ToList();
        pieces.RemoveAt(index);
        return new VolumeShape(pieces);
    }

    /// <summary>
    /// <paramref name="aggGeom"/> (a BrushAggGeom, which isn't changed) with this shape's hulls as its ConvexElems: an unedited piece's as they were, an
    /// edited one's made by PhysX from the corners of its convex pieces, as UE3's editor makes them from its brush. Its other elements (spheres, boxes and
    /// capsules, which volumes don't have) are kept
    /// </summary>
    internal StructProperty Write(StructProperty aggGeom)
    {
        var written = (StructProperty)aggGeom.DeepClone();
        written.Properties.AddOrReplaceProp(new ArrayProperty<StructProperty>(Pieces.SelectMany(p => p.ToConvexElems()), "ConvexElems"));
        return written;
    }
}
