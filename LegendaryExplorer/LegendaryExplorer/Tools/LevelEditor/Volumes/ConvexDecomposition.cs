using System;
using System.Collections.Generic;
using System.Linq;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// A closed mesh as convex hulls. Space is split by planes until the mesh's surface in each cell bounds a convex solid (within the shipping tolerance: a
/// shipping face's bend is no concave edge to split at). The cuts go through its concave edges, each by the plane through it that crosses the fewest of
/// the mesh's edges (each it crosses is a new corner): the planes of the faces beside it, or through it and another corner; then, if pieces apart from
/// each other share a cell, by their faces' planes. A cell the surface doesn't reach is inside or outside the mesh as a point of it is. Cells whose union
/// is convex are then joined, so a convex mesh is one hull
/// </summary>
internal static class ConvexDecomposition
{
    private sealed class Polygon(List<Vector3d> points, Plane3d plane)
    {
        public readonly List<Vector3d> Points = points;
        public readonly Plane3d Plane = plane;
    }

    /// <summary>A concave edge: the mesh turns in along it, from the plane of the face on one side to the plane of the face on the other</summary>
    private readonly record struct Crease(Vector3d A, Vector3d B, Plane3d Left, Plane3d Right);

    private sealed class Mesh(Vector3d[] points, int[] triangles, List<Crease> creases, List<(Vector3d A, Vector3d B)> edges, Vector3d[] corners)
    {
        public readonly Vector3d[] Points = points;
        public readonly int[] Triangles = triangles;
        public readonly List<Crease> Creases = creases;
        /// <summary>The edges between faces (not those between a face's own triangles): a cut across one makes a corner</summary>
        public readonly List<(Vector3d A, Vector3d B)> Edges = edges;
        /// <summary>The mesh's points, each once: what a cut through a crease can pass through</summary>
        public readonly Vector3d[] Corners = corners;
    }

    /// <summary>A convex hull's corners and volume (kept from when it's built: the hull of its corners alone can come out differently, or not at all)</summary>
    private readonly record struct Cell(Vector3d[] Corners, double Volume);

    /// <summary>How many cuts deep a cell may be: far past what any volume needs, so it only stops a tolerance-made loop</summary>
    private const int MaxDepth = 64;

    /// <summary>
    /// The corners of each hull of the closed mesh. Each face's triangles are taken as on its plane, so a face is never split from itself, and slivers
    /// lying in a face (as hulls that barely overlap leave) go with it; but where faces lie nearly flush with another's plane, the tolerance can put some
    /// on the wrong side of a cut. The hulls are then not the mesh's volume, and each triangle's own plane is used instead, with a far smaller
    /// tolerance. Of the two, the hulls whose volume is nearer the mesh's
    /// </summary>
    public static List<Vector3d[]> Hulls(Vector3d[] points, int[] triangles)
    {
        double eps = MeshGeometry.Tolerance(points);
        double volume = MeshGeometry.SignedVolume(points, triangles);
        //a convex mesh is its own hull
        if (ConvexHull3D.Triangles(points) is { } hull && Math.Abs(MeshGeometry.SignedVolume(points, hull) - volume) <= eps * eps * eps + 1e-9 * volume)
            return [ConvexHull3D.Corners(points, hull)];
        double flat = MeshGeometry.ShippingTolerance(points);
        var topology = new MeshTopology(points, triangles, eps);
        var creases = new List<Crease>();
        var edges = new List<(Vector3d, Vector3d)>();
        foreach (var ((a, b), left) in topology.EdgeTriangle)
        {
            if (a > b || !topology.EdgeTriangle.TryGetValue((b, a), out int right) || topology.TriangleFace[left] == topology.TriangleFace[right]) continue;
            edges.Add((points[a], points[b]));
            Plane3d leftPlane = topology.Faces[topology.TriangleFace[left]].Plane, rightPlane = topology.Faces[topology.TriangleFace[right]].Plane;
            int across = triangles[right * 3] + triangles[right * 3 + 1] + triangles[right * 3 + 2] - a - b;
            if (leftPlane.Distance(points[across]) > flat) creases.Add(new Crease(points[a], points[b], leftPlane, rightPlane));
        }
        var corners = new List<Vector3d>();
        foreach (Vector3d p in points)
        {
            if (!corners.Any(c => Vector3d.Distance(c, p) <= eps)) corners.Add(p);
        }
        var mesh = new Mesh(points, triangles, creases, edges, [.. corners]);

        var byFace = new List<Polygon>();
        var byTriangle = new List<Polygon>();
        for (int t = 0; t < triangles.Length / 3; t++)
        {
            Vector3d a = points[triangles[t * 3]], b = points[triangles[t * 3 + 1]], c = points[triangles[t * 3 + 2]];
            byFace.Add(new Polygon([a, b, c], topology.Faces[topology.TriangleFace[t]].Plane));
            if (Plane3d.Of(a, b, c) is { } own) byTriangle.Add(new Polygon([a, b, c], own));
        }
        Vector3d min = points.Aggregate(Vector3d.Min), max = points.Aggregate(Vector3d.Max);
        double margin = (max - min).MaxComponent * 0.01 + eps;
        Vector3d low = min - new Vector3d(margin, margin, margin), high = max + new Vector3d(margin, margin, margin);
        List<Plane3d> bounds =
        [
            new(new Vector3d(1, 0, 0), high.X), new(new Vector3d(-1, 0, 0), -low.X), new(new Vector3d(0, 1, 0), high.Y),
            new(new Vector3d(0, -1, 0), -low.Y), new(new Vector3d(0, 0, 1), high.Z), new(new Vector3d(0, 0, -1), -low.Z)
        ];
        List<Cell> best = null;
        double bestError = double.MaxValue;
        foreach (var (polygons, tolerance) in new[] { (byFace, eps), (byTriangle, eps * 1e-3) })
        {
            var cells = new List<Cell>();
            Build(mesh, polygons, bounds, cells, tolerance, flat, 0);
            var hulls = Join(cells, eps);
            double error = Math.Abs(hulls.Sum(h => h.Volume) - volume);
            if (error < bestError) (best, bestError) = (hulls, error);
            if (bestError <= volume * 1e-4) break;
        }
        return best.Select(h => h.Corners).ToList();
    }

    /// <summary>Splits the cell (the space behind each of <paramref name="cell"/>'s planes) until the surface in each part bounds a convex solid, adding those</summary>
    private static void Build(Mesh mesh, List<Polygon> polygons, List<Plane3d> cell, List<Cell> cells, double eps, double flat, int depth)
    {
        if (Corners(cell, eps) is not { } whole) return;
        Vector3d[] cellCorners = whole.Corners;
        if (polygons.Count == 0)
        {
            if (MeshGeometry.Contains(mesh.Points, mesh.Triangles, Middle(cellCorners))) cells.Add(whole);
            return;
        }
        Plane3d? splitter = IsConvex(polygons, flat) || depth >= MaxDepth ? null : Choose(mesh, polygons, cell, eps);
        if (splitter is not { } plane)
        {
            //the solid here is convex: the surface's points in the cell, and the cell's corners inside the mesh (those on its surface are among the first)
            Vector3d middle = Middle(cellCorners);
            var solid = polygons.SelectMany(p => p.Points)
                .Concat(cellCorners.Where(c => MeshGeometry.Contains(mesh.Points, mesh.Triangles, c + (middle - c) * 1e-6))).ToArray();
            if (ConvexHull3D.Triangles(solid) is { } triangles) cells.Add(new Cell(ConvexHull3D.Corners(solid, triangles), MeshGeometry.SignedVolume(solid, triangles)));
            return;
        }
        var front = new List<Polygon>();
        var back = new List<Polygon>();
        foreach (var polygon in polygons)
        {
            var (f, b) = Split(polygon, plane, eps);
            if (f is not null) front.Add(f);
            if (b is not null) back.Add(b);
        }
        Build(mesh, front, [.. cell, plane.Flipped], cells, eps, flat, depth + 1);
        Build(mesh, back, [.. cell, plane], cells, eps, flat, depth + 1);
    }

    private static Vector3d Middle(Vector3d[] points) => points.Aggregate(Vector3d.Zero, (sum, p) => sum + p) / points.Length;

    /// <summary>Whether every point of the surface is behind every one of its faces: it bounds one convex solid</summary>
    private static bool IsConvex(List<Polygon> polygons, double eps)
    {
        foreach (var plane in polygons.Select(p => p.Plane).Distinct())
        {
            foreach (var polygon in polygons)
            {
                foreach (Vector3d p in polygon.Points)
                {
                    if (plane.Distance(p) > eps) return false;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// The cut that makes the fewest new corners (crosses the fewest of the mesh's edges in the cell), and of those, goes through the most concave
    /// edges, splits the fewest polygons and divides them most evenly: through a concave edge in the cell, by the planes of its faces or through it and
    /// a corner in the cell; if none of those divides the polygons (as when what makes an edge concave lies outside the cell), by a face's plane. Null
    /// if none divides the polygons at all
    /// </summary>
    private static Plane3d? Choose(Mesh mesh, List<Polygon> polygons, List<Plane3d> cell, double eps)
    {
        var edges = new List<(Vector3d A, Vector3d B)>();
        foreach (var (a, b) in mesh.Edges)
        {
            if (Clip(a, b, cell, eps) is { } part) edges.Add(part);
        }
        //(a crease on the cell's sides has had a cut through it)
        var creases = mesh.Creases.Where(c => Clip(c.A, c.B, cell, -eps) is { } part && Vector3d.Distance(part.A, part.B) > eps).ToList();
        var corners = mesh.Corners.Where(c => cell.All(plane => plane.Distance(c) <= eps)).ToList();
        var candidates = new HashSet<Plane3d>();
        foreach (var crease in creases)
        {
            candidates.Add(crease.Left);
            candidates.Add(crease.Right);
            Vector3d along = crease.B - crease.A;
            foreach (Vector3d corner in corners)
            {
                Vector3d normal = Vector3d.Cross(along, corner - crease.A);
                double length = normal.Length();
                //(a corner on the edge's line, or nearly, makes no plane)
                if (length <= eps * along.Length()) continue;
                normal /= length;
                candidates.Add(new Plane3d(normal, Vector3d.Dot(normal, crease.A)));
            }
        }
        return Best(candidates, polygons, edges, creases, eps) ?? Best(polygons.Select(p => p.Plane).Distinct(), polygons, edges, creases, eps);
    }

    private static Plane3d? Best(IEnumerable<Plane3d> candidates, List<Polygon> polygons, List<(Vector3d A, Vector3d B)> edges, List<Crease> creases, double eps)
    {
        Plane3d? best = null;
        (int, int, int, int) bestScore = (int.MaxValue, 0, 0, 0);
        foreach (var candidate in candidates)
        {
            //(the edges first: a cut that crosses more than the best so far can't be better)
            int crossed = 0;
            foreach (var (a, b) in edges)
            {
                double da = candidate.Distance(a), db = candidate.Distance(b);
                if (da > eps && db < -eps || da < -eps && db > eps) crossed++;
            }
            if (crossed > bestScore.Item1) continue;
            int front = 0, back = 0, split = 0;
            foreach (var polygon in polygons)
            {
                bool before = false, after = false;
                foreach (Vector3d p in polygon.Points)
                {
                    double d = candidate.Distance(p);
                    if (d > eps) before = true;
                    else if (d < -eps) after = true;
                }
                if (before && after) split++;
                else if (before) front++;
                else if (after) back++;
                //(one on the plane goes as Split sends it)
                else if (Vector3d.Dot(polygon.Plane.Normal, candidate.Normal) > 0) back++;
                else front++;
            }
            //(one that leaves the surface all on one side divides nothing)
            if (split == 0 && (front == 0 || back == 0)) continue;
            int through = creases.Count(c => Math.Abs(candidate.Distance(c.A)) <= eps && Math.Abs(candidate.Distance(c.B)) <= eps);
            var score = (crossed, -through, split, Math.Abs(front - back));
            if (score.CompareTo(bestScore) < 0) (best, bestScore) = (candidate, score);
        }
        return best;
    }

    /// <summary>The part of the segment behind each of the cell's planes moved out by <paramref name="margin"/>; null if none</summary>
    private static (Vector3d A, Vector3d B)? Clip(Vector3d a, Vector3d b, List<Plane3d> cell, double margin)
    {
        double from = 0, to = 1;
        foreach (var plane in cell)
        {
            double da = plane.Distance(a) - margin, db = plane.Distance(b) - margin;
            if (da > 0 && db > 0) return null;
            if (da > 0) from = Math.Max(from, da / (da - db));
            else if (db > 0) to = Math.Min(to, da / (da - db));
        }
        return from <= to ? (a + (b - a) * from, a + (b - a) * to) : null;
    }

    /// <summary>
    /// The polygon's parts in front of and behind the plane. One on it (within the tolerance) is the surface of the solid behind it, so it goes to the
    /// side it faces away from
    /// </summary>
    private static (Polygon Front, Polygon Back) Split(Polygon polygon, Plane3d plane, double eps)
    {
        var front = new List<Vector3d>();
        var back = new List<Vector3d>();
        bool before = false, after = false;
        var points = polygon.Points;
        for (int k = 0; k < points.Count; k++)
        {
            double d = plane.Distance(points[k]);
            if (d > eps) before = true;
            else if (d < -eps) after = true;
        }
        if (!before && !after) return Vector3d.Dot(polygon.Plane.Normal, plane.Normal) > 0 ? (null, polygon) : (polygon, null);
        if (!after) return (polygon, null);
        if (!before) return (null, polygon);
        for (int k = 0; k < points.Count; k++)
        {
            Vector3d a = points[k], b = points[(k + 1) % points.Count];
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
        return (front.Count >= 3 ? new Polygon(front, polygon.Plane) : null, back.Count >= 3 ? new Polygon(back, polygon.Plane) : null);
    }

    /// <summary>The space behind every plane: its corners are where three of them meet, behind the rest. Null if it has no volume</summary>
    private static Cell? Corners(List<Plane3d> planes, double eps)
    {
        var corners = new List<Vector3d>();
        for (int i = 0; i < planes.Count - 2; i++)
        for (int j = i + 1; j < planes.Count - 1; j++)
        for (int k = j + 1; k < planes.Count; k++)
        {
            Vector3d ni = planes[i].Normal, nj = planes[j].Normal, nk = planes[k].Normal;
            Vector3d jk = Vector3d.Cross(nj, nk);
            double det = Vector3d.Dot(ni, jk);
            if (Math.Abs(det) < 1e-9) continue;
            Vector3d p = (jk * planes[i].Offset + Vector3d.Cross(nk, ni) * planes[j].Offset + Vector3d.Cross(ni, nj) * planes[k].Offset) / det;
            bool inside = true;
            foreach (var plane in planes)
            {
                if (plane.Distance(p) > eps)
                {
                    inside = false;
                    break;
                }
            }
            if (inside && !corners.Any(c => Vector3d.Distance(c, p) <= eps)) corners.Add(p);
        }
        var array = corners.ToArray();
        return ConvexHull3D.Triangles(array) is { } triangles ? new Cell(ConvexHull3D.Corners(array, triangles), MeshGeometry.SignedVolume(array, triangles)) : null;
    }

    /// <summary>Joins cells two at a time while the hull of a pair is no bigger than the pair (their union is convex)</summary>
    private static List<Cell> Join(List<Cell> cells, double eps)
    {
        var hulls = cells.ToList();
        bool joined = true;
        while (joined)
        {
            joined = false;
            for (int i = 0; i < hulls.Count && !joined; i++)
            for (int j = i + 1; j < hulls.Count && !joined; j++)
            {
                var (a, b) = (hulls[i], hulls[j]);
                if (!Touch(a.Corners, b.Corners, eps)) continue;
                Vector3d[] both = [.. a.Corners, .. b.Corners];
                if (ConvexHull3D.Triangles(both) is not { } triangles) continue;
                double volume = MeshGeometry.SignedVolume(both, triangles);
                if (volume > (a.Volume + b.Volume) * (1 + 1e-6) + eps * eps * eps) continue;
                hulls[i] = new Cell(ConvexHull3D.Corners(both, triangles), volume);
                hulls.RemoveAt(j);
                joined = true;
            }
        }
        return hulls;
    }

    private static bool Touch(Vector3d[] a, Vector3d[] b, double eps)
    {
        Vector3d minA = a.Aggregate(Vector3d.Min), maxA = a.Aggregate(Vector3d.Max), minB = b.Aggregate(Vector3d.Min), maxB = b.Aggregate(Vector3d.Max);
        return minA.X <= maxB.X + eps && minB.X <= maxA.X + eps && minA.Y <= maxB.Y + eps && minB.Y <= maxA.Y + eps && minA.Z <= maxB.Z + eps && minB.Z <= maxA.Z + eps;
    }
}
