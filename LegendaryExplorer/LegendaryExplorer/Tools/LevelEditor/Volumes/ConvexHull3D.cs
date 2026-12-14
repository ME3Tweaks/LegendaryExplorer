using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// The convex hull of a volume hull's points, as its faces: for drawing and editing a reshaped hull while it's edited. The hull a commit stores is PhysX's
/// (<see cref="LegendaryExplorerCore.Unreal.PhysX.KConvexElem.CreateFromHull"/>), from the same points. Volume hulls have tens of points, so every
/// plane through three of them is tried: each that has every point on one side is a face, and the points on it are its polygon. Coplanar and collinear
/// points, which editing makes (a vertex added on an edge, a box's corner dragged along its edge), need no special case
/// </summary>
internal static class ConvexHull3D
{
    /// <summary>
    /// The hull's faces, each a polygon of indices into <paramref name="points"/> wound counterclockwise seen from outside, without points along its
    /// edges; null if the points span no volume. Points on no face are inside the hull, or on it without being corners
    /// </summary>
    public static int[][] Faces(ReadOnlySpan<Vector3> points)
    {
        int n = points.Length;
        if (n < 4) return null;
        var p = new Vector3d[n];
        Vector3d min = new(double.MaxValue, double.MaxValue, double.MaxValue), max = new(double.MinValue, double.MinValue, double.MinValue);
        for (int i = 0; i < n; i++)
        {
            p[i] = new Vector3d(points[i]);
            min = Vector3d.Min(min, p[i]);
            max = Vector3d.Max(max, p[i]);
        }
        Vector3d size = max - min;
        double extent = Math.Max(size.X, Math.Max(size.Y, size.Z));
        if (!(extent > 0)) return null;
        // how far off a plane a point may be and still be on it: float positions of up to a few thousand units are good to about a hundredth
        double eps = Math.Max(extent * 1e-5, 1e-4);

        var planes = new List<(Vector3d Normal, double Offset)>();
        bool spansVolume = false;
        for (int i = 0; i < n - 2; i++)
        for (int j = i + 1; j < n - 1; j++)
        for (int k = j + 1; k < n; k++)
        {
            Vector3d normal = Vector3d.Cross(p[j] - p[i], p[k] - p[i]);
            double length = normal.Length();
            //(three points on a line, or too close to make a plane of: the triangle's least height, its area over its longest side, is under eps. Measured
            //against its own sides, not the hull's size, so a long thin hull's small ends are found)
            double longest = Math.Max((p[j] - p[i]).Length(), Math.Max((p[k] - p[i]).Length(), (p[k] - p[j]).Length()));
            if (length < eps * longest) continue;
            normal /= length;
            double offset = Vector3d.Dot(normal, p[i]);
            if (IsKnown(planes, normal, offset, eps)) continue;
            int side = 0;
            bool supporting = true;
            for (int m = 0; m < n && supporting; m++)
            {
                double distance = Vector3d.Dot(normal, p[m]) - offset;
                if (distance > eps)
                {
                    if (side < 0) supporting = false;
                    side = 1;
                }
                else if (distance < -eps)
                {
                    if (side > 0) supporting = false;
                    side = -1;
                }
            }
            if (!supporting) continue;
            // every point is on the plane: they span no volume
            if (side == 0) return null;
            spansVolume = true;
            //outward: away from the points
            planes.Add(side > 0 ? (-normal, -offset) : (normal, offset));
        }
        if (!spansVolume) return null;

        var faces = new List<int[]>();
        var corners = new HashSet<string>();
        var onPlane = new List<int>();
        foreach (var (normal, offset) in planes)
        {
            onPlane.Clear();
            for (int m = 0; m < n; m++)
            {
                if (Math.Abs(Vector3d.Dot(normal, p[m]) - offset) <= eps) onPlane.Add(m);
            }
            int[] face = Polygon(p, onPlane, normal, eps);
            //(points that are nearly on one plane can give several nearly equal planes, each supporting: they're one face, found once)
            if (corners.Add(string.Join(',', face.Order()))) faces.Add(face);
        }
        return [.. faces];
    }

    /// <summary>The faces' triangles, as indices into the points, in UE3's winding (FaceTriData's, whose Cross(v2 - v0, v1 - v0) points out)</summary>
    public static int[] Triangulate(int[][] faces)
    {
        var triangles = new List<int>();
        foreach (int[] face in faces)
        {
            for (int i = 1; i < face.Length - 1; i++)
            {
                triangles.Add(face[0]);
                triangles.Add(face[i + 1]);
                triangles.Add(face[i]);
            }
        }
        return [.. triangles];
    }

    private static bool IsKnown(List<(Vector3d Normal, double Offset)> planes, Vector3d normal, double offset, double eps)
    {
        foreach (var (known, knownOffset) in planes)
        {
            //either way round
            double dot = Vector3d.Dot(known, normal);
            if (dot > 1 - 1e-9 && Math.Abs(knownOffset - offset) <= eps || dot < -1 + 1e-9 && Math.Abs(knownOffset + offset) <= eps) return true;
        }
        return false;
    }

    /// <summary>
    /// The convex polygon of the points on a face (Andrew's monotone chain in the face's plane), counterclockwise seen from outside, without
    /// points along its edges
    /// </summary>
    private static int[] Polygon(Vector3d[] p, List<int> onPlane, Vector3d normal, double eps)
    {
        //a basis of the plane, with u × v = normal, so counterclockwise in (u, v) is counterclockwise seen from outside
        Vector3d u = Vector3d.Cross(Math.Abs(normal.X) < 0.9 ? new Vector3d(1, 0, 0) : new Vector3d(0, 1, 0), normal);
        u /= u.Length();
        Vector3d v = Vector3d.Cross(normal, u);
        var flat = new (double U, double V, int Index)[onPlane.Count];
        for (int i = 0; i < flat.Length; i++)
        {
            Vector3d point = p[onPlane[i]];
            flat[i] = (Vector3d.Dot(point, u), Vector3d.Dot(point, v), onPlane[i]);
        }
        Array.Sort(flat, static (a, b) => a.U != b.U ? a.U.CompareTo(b.U) : a.V.CompareTo(b.V));
        var hull = new (double U, double V, int Index)[flat.Length * 2];
        int count = 0;
        //lower chain, then upper; a turn that isn't clearly left (straight, or a repeated point) drops the middle point
        for (int pass = 0; pass < 2; pass++)
        {
            int start = count;
            for (int s = 0; s < flat.Length; s++)
            {
                var point = pass == 0 ? flat[s] : flat[flat.Length - 1 - s];
                while (count >= start + 2 && Turn(hull[count - 2], hull[count - 1], point) <= eps * Distance(hull[count - 2], point)) count--;
                hull[count++] = point;
            }
            //the last point of each chain is the first of the other
            count--;
        }
        var polygon = new int[Math.Max(count, 0)];
        for (int i = 0; i < polygon.Length; i++) polygon[i] = hull[i].Index;
        return polygon;
    }

    //twice the signed area of the triangle: positive for a left turn
    private static double Turn((double U, double V, int) a, (double U, double V, int) b, (double U, double V, int) c) =>
        (b.U - a.U) * (c.V - a.V) - (b.V - a.V) * (c.U - a.U);

    private static double Distance((double U, double V, int) a, (double U, double V, int) b) => Math.Sqrt((b.U - a.U) * (b.U - a.U) + (b.V - a.V) * (b.V - a.V));

    private readonly record struct Vector3d(double X, double Y, double Z)
    {
        public Vector3d(Vector3 v) : this(v.X, v.Y, v.Z) { }
        public static Vector3d operator -(Vector3d a, Vector3d b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Vector3d operator -(Vector3d a) => new(-a.X, -a.Y, -a.Z);
        public static Vector3d operator /(Vector3d a, double s) => new(a.X / s, a.Y / s, a.Z / s);
        public static double Dot(Vector3d a, Vector3d b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        public static Vector3d Cross(Vector3d a, Vector3d b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        public static Vector3d Min(Vector3d a, Vector3d b) => new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));
        public static Vector3d Max(Vector3d a, Vector3d b) => new(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));
        public double Length() => Math.Sqrt(Dot(this, this));
    }
}
