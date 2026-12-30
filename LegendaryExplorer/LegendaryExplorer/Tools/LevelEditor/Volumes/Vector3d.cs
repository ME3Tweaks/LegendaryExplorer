using System;
using System.Numerics;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>A point or direction in doubles, for volume geometry, whose float positions lose too much when intersected and clipped</summary>
internal readonly record struct Vector3d(double X, double Y, double Z)
{
    public Vector3d(Vector3 v) : this(v.X, v.Y, v.Z) { }
    public Vector3 ToVector3() => new((float)X, (float)Y, (float)Z);
    public static readonly Vector3d Zero = new(0, 0, 0);
    public static Vector3d operator +(Vector3d a, Vector3d b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vector3d operator -(Vector3d a, Vector3d b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vector3d operator -(Vector3d a) => new(-a.X, -a.Y, -a.Z);
    public static Vector3d operator *(Vector3d a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public static Vector3d operator /(Vector3d a, double s) => new(a.X / s, a.Y / s, a.Z / s);
    public static double Dot(Vector3d a, Vector3d b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    public static Vector3d Cross(Vector3d a, Vector3d b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    public static Vector3d Min(Vector3d a, Vector3d b) => new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));
    public static Vector3d Max(Vector3d a, Vector3d b) => new(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));
    public double Length() => Math.Sqrt(Dot(this, this));
    public double LengthSquared() => Dot(this, this);
    public static double Distance(Vector3d a, Vector3d b) => (a - b).Length();
    public double MaxComponent => Math.Max(X, Math.Max(Y, Z));
}

/// <summary>A plane: the points whose distance <c>Dot(Normal, p) - Offset</c> is zero, with <see cref="Normal"/> of unit length</summary>
internal readonly record struct Plane3d(Vector3d Normal, double Offset)
{
    public double Distance(Vector3d p) => Vector3d.Dot(Normal, p) - Offset;
    public Plane3d Flipped => new(-Normal, -Offset);

    /// <summary>The plane of a triangle, facing the way it's wound counterclockwise; null if it has no area</summary>
    public static Plane3d? Of(Vector3d a, Vector3d b, Vector3d c)
    {
        Vector3d normal = Vector3d.Cross(b - a, c - a);
        double length = normal.Length();
        if (!(length > 0)) return null;
        normal /= length;
        return new Plane3d(normal, Vector3d.Dot(normal, a));
    }
}

/// <summary>How close two of a volume's points or planes must be to count as the same: a hundred-thousandth of its size, and at least a thousandth of a unit</summary>
internal static class VolumeTolerance
{
    public static double For(Vector3d min, Vector3d max) => Math.Max((max - min).MaxComponent * 1e-5, 1e-3);
}
