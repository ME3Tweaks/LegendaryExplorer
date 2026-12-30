using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// The convex hull of a few points, as the triangles of its surface: a volume's stored hulls (which <see cref="HullUnion"/> joins), and the convex pieces a
/// commit splits a shape into (<see cref="ConvexDecomposition"/>). The hull a commit stores is PhysX's
/// (<see cref="LegendaryExplorerCore.Unreal.PhysX.KConvexElem.CreateFromHull"/>), from the same points. Built a point at a time, each replacing the
/// triangles it's in front of with a cone from their rim: always the point furthest outside (of those as far within the tolerance, the one furthest from
/// their middle, which is one of their corners), so a point on an edge or face of the hull comes after the corners it's between, and is then on the hull
/// already. A point no further than the tolerance outside is taken as on it (so stays within the tolerance
/// of it, as the hull only grows). Which triangles a point is in front of is decided exactly, so each step is the hull of the points so far:
/// the surface is always closed and convex, the triangles in front are one patch, and no cone triangle is without area. With a tolerance instead, a point
/// barely in front of a triangle by the rim makes a long thin cone triangle whose least tilt leaves corners far along it outside. Shipping hulls have
/// faces that are a little warped (their corners off one plane by more than the tolerance): those are two triangles
/// </summary>
internal static class ConvexHull3D
{
    private sealed class Face(int a, int b, int c, Plane3d? plane)
    {
        public readonly int A = a, B = b, C = c;
        /// <summary>How far points are in front of it, to choose which to add next; null if it's too thin for rounding to leave it a direction</summary>
        public readonly Plane3d? Plane = plane;
        public bool Removed;
    }

    /// <summary>
    /// The hull's triangles, as indices into <paramref name="points"/> wound counterclockwise seen from outside; null if the points span no volume. Points
    /// inside the hull, or on it without being corners, are in no triangle
    /// </summary>
    public static int[] Triangles(ReadOnlySpan<Vector3> points)
    {
        var p = new Vector3d[points.Length];
        for (int i = 0; i < p.Length; i++) p[i] = new Vector3d(points[i]);
        return Triangles(p);
    }

    /// <inheritdoc cref="Triangles(ReadOnlySpan{Vector3})"/>
    public static int[] Triangles(Vector3d[] p)
    {
        int n = p.Length;
        if (n < 4) return null;
        double eps = MeshGeometry.Tolerance(p);

        //a first tetrahedron, of corners far apart (a point in it stays a corner): the furthest from the points' middle, the furthest from it, the
        //furthest from their line, the furthest from their plane. A point furthest from another is a corner; of points as far from a line or plane
        //(along an edge or face of the hull), the one furthest from the first is
        Vector3d centre = p.Aggregate(Vector3d.Zero, (sum, q) => sum + q) / n;
        int a = Furthest(p, eps, i => Vector3d.Distance(p[i], centre), centre, out _);
        int b = Furthest(p, eps, i => Vector3d.Distance(p[i], p[a]), p[a], out double ab);
        if (ab <= eps) return null;
        Vector3d axis = (p[b] - p[a]) / ab;
        int c = Furthest(p, eps, i => (p[i] - p[a] - axis * Vector3d.Dot(p[i] - p[a], axis)).Length(), p[a], out double fromLine);
        if (fromLine <= eps) return null;
        Vector3d normal = Vector3d.Cross(p[b] - p[a], p[c] - p[a]);
        normal /= normal.Length();
        int d = Furthest(p, eps, i => Math.Abs(Vector3d.Dot(normal, p[i] - p[a])), p[a], out double fromPlane);
        if (fromPlane <= eps) return null;
        //(a, b, c) facing away from d
        if (Orientation(p[a], p[b], p[c], p[d]) > 0) (b, c) = (c, b);

        var faces = new List<Face>();
        var edges = new Dictionary<(int, int), int>();
        void Add(int x, int y, int z)
        {
            edges[(x, y)] = edges[(y, z)] = edges[(z, x)] = faces.Count;
            Vector3d u = p[y] - p[x], v = p[z] - p[x], facing = Vector3d.Cross(u, v);
            double area = facing.Length();
            faces.Add(new Face(x, y, z, area > 1e-9 * u.Length() * v.Length() ? new Plane3d(facing / area, Vector3d.Dot(facing, p[x]) / area) : null));
        }
        Add(a, b, c);
        Add(a, d, b);
        Add(b, d, c);
        Add(c, d, a);

        var added = new bool[n];
        added[a] = added[b] = added[c] = added[d] = true;
        var outside = new double[n];
        var facing = new int[n];
        var visible = new HashSet<int>();
        var pending = new Stack<int>();
        var rim = new List<(int, int)>();
        while (true)
        {
            //the point furthest in front of a triangle, and the triangles it's in front of, as one patch around that one
            double most = eps;
            for (int k = 0; k < n; k++)
            {
                outside[k] = double.MinValue;
                if (added[k]) continue;
                for (int f = 0; f < faces.Count; f++)
                {
                    if (faces[f].Removed || faces[f].Plane is not { } plane) continue;
                    double distance = plane.Distance(p[k]);
                    if (distance > outside[k]) (outside[k], facing[k]) = (distance, f);
                }
                most = Math.Max(most, outside[k]);
            }
            if (most <= eps) break;
            Vector3d tied = Vector3d.Zero;
            int ties = 0;
            for (int k = 0; k < n; k++)
            {
                if (outside[k] < most - eps || outside[k] <= eps) continue;
                tied += p[k];
                ties++;
            }
            tied /= ties;
            int i = -1;
            double furthest = -1;
            for (int k = 0; k < n; k++)
            {
                if (outside[k] < most - eps || outside[k] <= eps) continue;
                double distance = Vector3d.Distance(p[k], tied);
                if (distance > furthest) (i, furthest) = (k, distance);
            }
            int first = facing[i];
            added[i] = true;
            visible.Clear();
            visible.Add(first);
            pending.Push(first);
            while (pending.TryPop(out int f))
            {
                var face = faces[f];
                foreach (var (x, y) in (ReadOnlySpan<(int, int)>)[(face.A, face.B), (face.B, face.C), (face.C, face.A)])
                {
                    int across = edges[(y, x)];
                    var other = faces[across];
                    if (!visible.Contains(across) && Orientation(p[other.A], p[other.B], p[other.C], p[i]) > 0)
                    {
                        visible.Add(across);
                        pending.Push(across);
                    }
                }
            }
            //its rim: the patch's edges whose other side isn't in it
            rim.Clear();
            foreach (int f in visible)
            {
                var face = faces[f];
                face.Removed = true;
                foreach (var (x, y) in (ReadOnlySpan<(int, int)>)[(face.A, face.B), (face.B, face.C), (face.C, face.A)])
                {
                    if (!visible.Contains(edges[(y, x)])) rim.Add((x, y));
                }
            }
            foreach (int f in visible)
            {
                var face = faces[f];
                foreach (var edge in (ReadOnlySpan<(int, int)>)[(face.A, face.B), (face.B, face.C), (face.C, face.A)])
                {
                    if (edges.TryGetValue(edge, out int owner) && owner == f) edges.Remove(edge);
                }
            }
            foreach (var (x, y) in rim) Add(x, y, i);
        }

        var triangles = new List<int>();
        foreach (var face in faces)
        {
            if (!face.Removed) triangles.AddRange([face.A, face.B, face.C]);
        }
        return [.. triangles];
    }

    /// <summary>
    /// Which side of the plane of the triangle (<paramref name="a"/>, <paramref name="b"/>, <paramref name="c"/>), wound counterclockwise seen from in front,
    /// <paramref name="p"/> is: 1 in front, -1 behind, 0 on it, exactly. In doubles when rounding can't change the sign, otherwise in integers
    /// </summary>
    private static int Orientation(Vector3d a, Vector3d b, Vector3d c, Vector3d p)
    {
        Vector3d u = b - a, v = c - a, w = p - a;
        double det = Vector3d.Dot(Vector3d.Cross(u, v), w);
        //(the differences and products each round by a part in 2^53; this is far more than all of them together)
        double bound = 1e-12 * (Math.Abs(u.X) + Math.Abs(u.Y) + Math.Abs(u.Z)) * (Math.Abs(v.X) + Math.Abs(v.Y) + Math.Abs(v.Z)) * (Math.Abs(w.X) + Math.Abs(w.Y) + Math.Abs(w.Z));
        if (det > bound) return 1;
        if (det < -bound) return -1;
        return ExactOrientation(a, b, c, p);
    }

    /// <summary>
    /// <see cref="Orientation"/> exactly: each coordinate as an integer times a power of two shared by all of them, so the differences and the determinant
    /// are exact
    /// </summary>
    private static int ExactOrientation(Vector3d a, Vector3d b, Vector3d c, Vector3d p)
    {
        ReadOnlySpan<double> values = [a.X, a.Y, a.Z, b.X, b.Y, b.Z, c.X, c.Y, c.Z, p.X, p.Y, p.Z];
        Span<long> mantissas = stackalloc long[12];
        Span<int> exponents = stackalloc int[12];
        int least = int.MaxValue;
        for (int k = 0; k < 12; k++)
        {
            long bits = BitConverter.DoubleToInt64Bits(values[k]);
            int exponent = (int)((bits >> 52) & 0x7FF);
            long mantissa = bits & 0xFFFFFFFFFFFFFL;
            if (exponent == 0) exponent = 1;
            else mantissa |= 1L << 52;
            if (bits < 0) mantissa = -mantissa;
            mantissas[k] = mantissa;
            exponents[k] = exponent;
            if (mantissa != 0) least = Math.Min(least, exponent);
        }
        if (least == int.MaxValue) return 0;
        var exact = new BigInteger[12];
        for (int k = 0; k < 12; k++) exact[k] = mantissas[k] == 0 ? BigInteger.Zero : new BigInteger(mantissas[k]) << (exponents[k] - least);
        BigInteger ux = exact[3] - exact[0], uy = exact[4] - exact[1], uz = exact[5] - exact[2];
        BigInteger vx = exact[6] - exact[0], vy = exact[7] - exact[1], vz = exact[8] - exact[2];
        BigInteger wx = exact[9] - exact[0], wy = exact[10] - exact[1], wz = exact[11] - exact[2];
        BigInteger det = (uy * vz - uz * vy) * wx + (uz * vx - ux * vz) * wy + (ux * vy - uy * vx) * wz;
        return det.Sign;
    }

    /// <summary>
    /// The point for which <paramref name="measure"/> is greatest, and that measure; of those within the tolerance of it, the one furthest from
    /// <paramref name="from"/>
    /// </summary>
    private static int Furthest(Vector3d[] p, double eps, Func<int, double> measure, Vector3d from, out double greatest)
    {
        greatest = double.MinValue;
        for (int i = 0; i < p.Length; i++) greatest = Math.Max(greatest, measure(i));
        int best = 0;
        double furthest = -1;
        for (int i = 0; i < p.Length; i++)
        {
            if (measure(i) < greatest - eps) continue;
            double distance = Vector3d.Distance(p[i], from);
            if (distance > furthest) (best, furthest) = (i, distance);
        }
        return best;
    }

    /// <summary>The points that are corners of the hull's triangles (as <see cref="Triangles(Vector3d[])"/> gives them)</summary>
    public static Vector3d[] Corners(Vector3d[] points, int[] triangles) => triangles.Distinct().Order().Select(i => points[i]).ToArray();
}
