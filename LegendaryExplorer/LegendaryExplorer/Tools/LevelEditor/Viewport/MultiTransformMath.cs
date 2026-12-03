using System;
using System.Numerics;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Unreal;
using Rotator = LegendaryExplorerCore.Unreal.BinaryConverters.Rotator;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// Pure transform math for dragging one or more actors around a shared pivot in <see cref="Widget"/>.
/// </summary>
public static class MultiTransformMath
{
    /// <summary>
    /// Computes the world-space rotation matrix for rotating by <paramref name="angleRadians"/> around <paramref name="axis"/>,
    /// either in world space or around <paramref name="pivotLocalRotation"/>'s local axes.
    /// For the pivot actor itself (<c>startRot == pivotLocalRotation</c>), <c>startRot * worldDelta == deltaRot * startRot</c>.
    /// </summary>
    public static Matrix4x4 ComputeWorldRotationDelta(EWidgetAxis axis, float angleRadians, Matrix4x4 pivotLocalRotation, bool useLocalCoords)
    {
        Matrix4x4 deltaRot = axis switch
        {
            EWidgetAxis.X => Matrix4x4.CreateRotationX(angleRadians),
            EWidgetAxis.Y => Matrix4x4.CreateRotationY(angleRadians),
            EWidgetAxis.Z => Matrix4x4.CreateRotationZ(angleRadians),
            _ => Matrix4x4.Identity
        };
        return useLocalCoords
            ? Matrix4x4.Transpose(pivotLocalRotation) * deltaRot * pivotLocalRotation
            : deltaRot;
    }

    public static TransformSnapshot RotateAroundPivot(TransformSnapshot start, Vector3 pivot, Matrix4x4 worldRotationDelta)
    {
        Matrix4x4 startRot = ActorUtils.ComposeLocalToWorld(Vector3.Zero, start.Rotation, Vector3.One);
        Rotator newRot = (startRot * worldRotationDelta).GetRotator();
        Vector3 newLocation = pivot + Vector3.TransformNormal(start.Location - pivot, worldRotationDelta);
        return start with { Location = newLocation, Rotation = newRot };
    }

    /// <summary>
    /// The smallest factor a scale drag multiplies scales by: a drag can't take the pivot actor's scale through zero, which would collapse the actors or
    /// turn them inside out around the pivot
    /// </summary>
    public const float MinScaleFactor = 0.01f;

    /// <summary>
    /// What a scale drag multiplies every dragged actor's scale (and offset from the pivot) by: the factor that takes the pivot actor's scale from
    /// <paramref name="pivotStart"/> to <paramref name="pivotStart"/> + <paramref name="delta"/>, which is what dragging it alone does, so it scales the
    /// same with or without others selected. A pivot scale of zero can't be multiplied, so it's taken as 1 (and grows as <see cref="Scaled"/> says)
    /// </summary>
    public static float ScaleFactor(float pivotStart, float delta)
    {
        float from = pivotStart != 0 ? pivotStart : 1f;
        return MathF.Max((from + delta) / from, MinScaleFactor);
    }

    /// <inheritdoc cref="ScaleFactor(float, float)"/>
    public static Vector3 ScaleFactors(Vector3 pivotStart, Vector3 delta) =>
        new(ScaleFactor(pivotStart.X, delta.X), ScaleFactor(pivotStart.Y, delta.Y), ScaleFactor(pivotStart.Z, delta.Z));

    /// <summary>
    /// <paramref name="scale"/> multiplied by <paramref name="factor"/>. A scale of zero, which multiplying would leave at zero, grows as a scale of 1 would
    /// (by <paramref name="factor"/> - 1), as dragging an actor of zero scale alone added the drag to it
    /// </summary>
    public static float Scaled(float scale, float factor) => scale != 0 ? scale * factor : factor - 1;

    public static TransformSnapshot ScaleUniformAroundPivot(TransformSnapshot start, Vector3 pivot, float factor) => start with
    {
        Location = pivot + (start.Location - pivot) * factor,
        DrawScale = Scaled(start.DrawScale, factor)
    };

    /// <param name="scaleFactors">What to multiply scales by along each of the widget's axes (<see cref="ScaleFactors"/>)</param>
    /// <param name="boundsCenter">Where the actor's visual bounds were centered at the start of the drag</param>
    public static TransformSnapshot Scale3DAroundPivot(TransformSnapshot start, Vector3 pivot, Vector3 scaleFactors, Matrix4x4 widgetRotation, Vector3 boundsCenter)
    {
        Matrix4x4 widgetInv = Matrix4x4.Transpose(widgetRotation);

        // Project widget-space scale onto the actor's own local axes (diagonal of R_rel * diag(scaleFactors) * R_rel^T).
        // Exact for any 90-degree relative rotation, and the closest shear-free local scale for oblique rotations.
        Matrix4x4 actorRot = ActorUtils.ComposeLocalToWorld(Vector3.Zero, start.Rotation, Vector3.One);
        Matrix4x4 r = actorRot * widgetInv;
        Vector3 localScaleFactors = new(
            r.M11 * r.M11 * scaleFactors.X + r.M12 * r.M12 * scaleFactors.Y + r.M13 * r.M13 * scaleFactors.Z,
            r.M21 * r.M21 * scaleFactors.X + r.M22 * r.M22 * scaleFactors.Y + r.M23 * r.M23 * scaleFactors.Z,
            r.M31 * r.M31 * scaleFactors.X + r.M32 * r.M32 * scaleFactors.Y + r.M33 * r.M33 * scaleFactors.Z);

        // Scale the actor's visual bounds center around the pivot in widget space, then derive Location from
        // where the scaled mesh offset lands. When boundsCenter == start.Location or the actor is axis-aligned
        // with the widget, this reduces identically to scaling (start.Location - pivot). When a mesh sits far
        // from its actor origin at an oblique angle to the widget, this compensates for the dropped off-diagonal
        // shear so the visible mesh moves along the dragged axis instead of drifting sideways or backwards.
        Vector3 centerOffsetWidget = Vector3.TransformNormal(boundsCenter - pivot, widgetInv);
        Vector3 desiredCenter = pivot + Vector3.TransformNormal(centerOffsetWidget * scaleFactors, widgetRotation);
        Vector3 meshOffsetLocal = Vector3.TransformNormal(boundsCenter - start.Location, Matrix4x4.Transpose(actorRot));
        Vector3 newMeshOffsetWorld = Vector3.TransformNormal(meshOffsetLocal * localScaleFactors, actorRot);

        return start with
        {
            Location = desiredCenter - newMeshOffsetWorld,
            DrawScale3D = new Vector3(Scaled(start.DrawScale3D.X, localScaleFactors.X), Scaled(start.DrawScale3D.Y, localScaleFactors.Y),
                Scaled(start.DrawScale3D.Z, localScaleFactors.Z))
        };
    }
}
