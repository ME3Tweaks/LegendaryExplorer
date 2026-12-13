using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.Collections;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace LegendaryExplorer.Tools.LevelEditor;

[Flags]
public enum EWidgetAxis
{
    None = 0,
    X = 1,
    Y = 2,
    Z = 4,
    XY = X | Y,
    XZ = X | Z,
    YZ = Y | Z,
    XYZ = X | Y | Z,
}

public enum EWidgetMode
{
    Translate,
    Rotate,
    UniformScale,
    Scale
}

/// <summary>
/// How a viewport drag ended: a completed drag is recorded for undo, a cancelled one restores what it started from
/// </summary>
public enum DragEndReason
{
    Completed,
    Cancelled
}

public class Widget : UIElement
{
    private ActorProxy[] allSelected = [];
    private ActorProxy[] allTargets = [];

    /// <summary>The active actor whose origin and local axes define the widget's pivot (UE3-style last-selected pivot)</summary>
    public ActorProxy PivotActor { get; private set; }

    /// <summary>Sets the widget's targets from the current selection; <paramref name="primary"/> is preferred as pivot</summary>
    public void SetTargets(IReadOnlyList<ActorProxy> selected, ActorProxy primary = null)
    {
        if (selected is null || selected.Count == 0)
        {
            ClearTargets();
            return;
        }
        var spatial = selected.Where(a => a is { HasSpatialRepresentation: true }).ToArray();
        if (spatial.Length == 0 || !spatial.Any(a => a.CanEditTransform))
        {
            ClearTargets();
            return;
        }
        allSelected = [.. selected.Where(a => a is not null)];
        allTargets = spatial;
        PivotActor = primary is { HasSpatialRepresentation: true } && spatial.Contains(primary)
            ? primary
            : spatial.LastOrDefault(a => a.CanEditTransform) ?? spatial[^1];
    }

    public void ClearTargets()
    {
        allSelected = [];
        allTargets = [];
        PivotActor = null;
    }

    public bool HasVisibleTarget(LevelEditorRenderContext context)
        => PivotActor is not null && allTargets.Any(context.IsActorVisible);

    // If any actor in the selection is read-only or non-transformable, block group transform edits altogether.
    private bool IsBlockedByReadOnly()
        => allSelected.Length == 0 || allSelected.Any(a => a.IsReadOnly || !a.CanEditTransform || !a.HasSpatialRepresentation);

    private ActorProxy[] GetEditableTargets()
        => IsBlockedByReadOnly() ? [] : allTargets;

    internal bool HasEditableTargets()
        => allTargets.Length > 0 && !IsBlockedByReadOnly();

    public EWidgetMode Mode = EWidgetMode.Translate;
    public bool UseLocalCoords = true;
    Matrix4x4 LocalRotation;

    public EWidgetAxis CurrentAxis;
    public bool IsDragging;
    internal bool IsGamepadDrag { get; private set; }
    private Vector2 DragStart;
    private Vector2 PrevDragPos;
    private (ActorProxy Actor, TransformSnapshot Snapshot, Vector3 BoundsCenter)[] _dragStartSnapshots = [];
    private Vector3 _dragStartPivotOrigin;
    // What a group turns and scales around: the pivot actor's Location, which turning or scaling it alone leaves where it is, as UE3 pivots on it.
    // (Where the widget is drawn, _dragStartPivotOrigin, is off it by the actor's PrePivot)
    private Vector3 _dragStartPivotLocation;
    //the pivot actor's scale where the drag started, which a scale drag changes as dragging it alone would (MultiTransformMath.ScaleFactor)
    private float _dragStartPivotScale;
    //(along the widget's axes: the pivot's own when they're its, or 1 along world axes, which its scale has no component along)
    private Vector3 _dragStartPivotScale3D;
    private Vector3 _currentDragOrigin;
    private Matrix4x4 _dragStartLocalRotation;

    Vector2 Origin, XAxisEnd, YAxisEnd, ZAxisEnd;

    Matrix4x4 XMatrix;
    Matrix4x4 YMatrix;
    Matrix4x4 ZMatrix;

    private readonly int[] AxisHitIds = new int[8];

    static readonly Vector4 XColor = new Vector4(1, 0, 0, 1);
    static readonly Vector4 YColor = new Vector4(0, 1, 0, 1);
    static readonly Vector4 ZColor = new Vector4(0, 0, 1, 1);
    static readonly Vector4 SelectedColor = new Vector4(1, 1, 0, 1);

    private const float AxisLength = 40f;

    // Snapping settings
    public bool TranslateSnapEnabled = true;
    public float TranslateSnapValue = 10f;      // world units
    public bool RotateSnapEnabled = true;
    public float RotateSnapValue = 5f;          // degrees
    public bool ScaleSnapEnabled = true;
    public float ScaleSnapValue = 10f;          // percent (10 = 0.1 step)

    // Per-drag accumulators for snapping (reset on BeginDrag)
    private Vector3 _accumulatedTranslationLocal;
    private float _accumulatedRotation;         // radians
    private float _accumulatedScaleUniform;
    private Vector3 _accumulatedScale3D;
    private Vector3 gamepadTranslation, gamepadRotation;
    private int gamepadScaleSteps;
    //where a dual-axis drag grabbed its plane, found on its first move
    private Vector3? _planeGrab;
    private Vector3 _planeOrigin;

    private enum EAxisType
    {
        ReadOnly,
        Cube,
        Cone
    }

    //(scaling one actor always goes along its own axes, which its DrawScale3D is along)
    private bool WidgetUsesPivotAxes => UseLocalCoords || (Mode is EWidgetMode.Scale && allTargets.Length <= 1);

    private Matrix4x4 GetWidgetRotation()
        => WidgetUsesPivotAxes
            ? ActorUtils.ComposeLocalToWorld(Vector3.Zero, PivotActor.Rotation, Vector3.One)
            : Matrix4x4.Identity;

    public override void Draw(LevelEditorRenderContext context)
    {
        if (PivotActor is null || allTargets.Length == 0 || !allTargets.Any(a => a.CanEditTransform)) return;

        bool readOnly = !HasEditableTargets();
        Vector3 origin = IsDragging ? _currentDragOrigin : PivotActor.LocalToWorld.Translation;
        var ltw = PivotActor.LocalToWorld;

        context.WorldToPixel(origin, out Origin);

        LocalRotation = GetWidgetRotation();

        if (Mode is EWidgetMode.Rotate && !readOnly)
        {
            DrawRotator(context, ltw, origin);
        }
        else
        {
            XMatrix = LocalRotation * Matrix4x4.CreateTranslation(origin);
            YMatrix = Matrix4x4.CreateRotationZ(MathF.PI / 2) * LocalRotation * Matrix4x4.CreateTranslation(origin);
            ZMatrix = Matrix4x4.CreateRotationY(-MathF.PI / 2) * LocalRotation * Matrix4x4.CreateTranslation(origin);

            (Vector4 xColor, Vector4 yColor, Vector4 zColor) = GetAxisColors();
            EAxisType axistype = readOnly ? EAxisType.ReadOnly
                                 : Mode is EWidgetMode.Translate ? EAxisType.Cone
                                 : EAxisType.Cube;
            if (Mode is EWidgetMode.UniformScale)
            {
                yColor = zColor = xColor = CurrentAxis == EWidgetAxis.None ? XColor : SelectedColor;
            }

            float scale = GetScale(context, origin);
            XAxisEnd = DrawAxis(context, scale, XMatrix, xColor, AxisHitIds[(int)EWidgetAxis.X], axistype);
            YAxisEnd = DrawAxis(context, scale, YMatrix, yColor, AxisHitIds[(int)EWidgetAxis.Y], axistype);
            ZAxisEnd = DrawAxis(context, scale, ZMatrix, zColor, AxisHitIds[(int)EWidgetAxis.Z], axistype);

            if (axistype is EAxisType.Cone)
            {
                DrawPlaneHandle(context, scale, origin, EWidgetAxis.XY, Vector3.UnitX, Vector3.UnitY, xColor, yColor);
                DrawPlaneHandle(context, scale, origin, EWidgetAxis.XZ, Vector3.UnitX, Vector3.UnitZ, xColor, zColor);
                DrawPlaneHandle(context, scale, origin, EWidgetAxis.YZ, Vector3.UnitY, Vector3.UnitZ, yColor, zColor);
            }
        }
    }

    //how far along each of its axes a dual-axis handle's corner is, as in UE3
    private const float PlaneHandleSize = 16f;

    //a plane seen closer to edge-on than this (the sine of the angle) can't be dragged in usefully, so its handle isn't drawn
    private const float MinPlaneFacing = 0.1f;

    /// <summary>
    /// Draws the right-angled lines joining two axes near where they meet, which drag in the plane of both (UE3's FWidget::Render_Translate).
    /// Each line is drawn in the color of the axis it starts from
    /// </summary>
    private void DrawPlaneHandle(LevelEditorRenderContext context, float scale, Vector3 origin, EWidgetAxis plane, Vector3 axis1, Vector3 axis2,
        Vector4 color1, Vector4 color2)
    {
        //the one being dragged stays, though the drag may turn it edge-on
        if (!(IsDragging && CurrentAxis == plane) && MathF.Abs(Vector3.Dot(ViewDirection(context, origin), PlaneNormal(plane))) < MinPlaneFacing) return;
        var ltw = Matrix4x4.CreateScale(scale) * XMatrix;
        Vector3 end1 = Vector3.Transform(axis1 * PlaneHandleSize, ltw);
        Vector3 end2 = Vector3.Transform(axis2 * PlaneHandleSize, ltw);
        Vector3 corner = Vector3.Transform((axis1 + axis2) * PlaneHandleSize, ltw);
        int hitId = AxisHitIds[(int)plane];
        context.UIPrimitives.AddLine(end1, corner, color1, hitId);
        context.UIPrimitives.AddLine(corner, end2, color2, hitId);
    }

    private static Vector3 ViewDirection(LevelEditorRenderContext context, Vector3 point)
    {
        Vector3 toPoint = point - context.Camera.EyePosition;
        return context.Camera.IsOrthographic || toPoint.LengthSquared() is 0 ? context.Camera.CameraForward : Vector3.Normalize(toPoint);
    }

    /// <summary>The normal of the plane a dual-axis handle drags in: the axis it leaves out</summary>
    private Vector3 PlaneNormal(EWidgetAxis plane) => plane switch
    {
        EWidgetAxis.XY => LocalRotation.Z.AsVector3(),
        EWidgetAxis.XZ => LocalRotation.Y.AsVector3(),
        EWidgetAxis.YZ => LocalRotation.X.AsVector3(),
        _ => throw new ArgumentOutOfRangeException(nameof(plane))
    };

    /// <summary>Where the ray through a pixel meets the plane a dual-axis drag is in, which goes through where the widget started. Null if it misses</summary>
    private Vector3? PlaneHit(LevelEditorRenderContext context, Vector2 pixel)
    {
        (Vector3 rayOrigin, Vector3 rayDirection) = context.GetPixelRay((int)pixel.X, (int)pixel.Y);
        Vector3 normal = PlaneNormal(CurrentAxis);
        float facing = Vector3.Dot(rayDirection, normal);
        if (MathF.Abs(facing) < 1e-4f) return null;
        float distance = Vector3.Dot(_planeOrigin - rayOrigin, normal) / facing;
        return distance < 0 ? null : rayOrigin + rayDirection * distance;
    }

    /// <summary>
    /// Moves the actors in a dual-axis handle's plane, keeping the point of the plane the mouse grabbed under it. Snapping rounds the move along each axis
    /// </summary>
    private void DragInPlane(LevelEditorRenderContext context, Vector2 mousePos)
    {
        //(the grab is where the drag started, unless the plane was edge-on there)
        if (_planeGrab is null) _planeOrigin = _dragStartPivotOrigin;
        _planeGrab ??= PlaneHit(context, DragStart) ?? PlaneHit(context, mousePos);
        if (_planeGrab is not { } grab || PlaneHit(context, mousePos) is not { } hit) return;
        //into the widget's axes, without the rounding error off the plane
        Vector3 local = Vector3.TransformNormal(hit - grab, Matrix4x4.Transpose(_dragStartLocalRotation));
        local = CurrentAxis switch
        {
            EWidgetAxis.XY => local with { Z = 0 },
            EWidgetAxis.XZ => local with { Y = 0 },
            _ => local with { X = 0 }
        };
        if (TranslateSnapEnabled) local = SnapVec(local, TranslateSnapValue);
        DragBy(context, Vector3.TransformNormal(local, _dragStartLocalRotation));
    }

    private static bool IsPlane(EWidgetAxis axis) => axis is EWidgetAxis.XY or EWidgetAxis.XZ or EWidgetAxis.YZ;

    /// <summary>How big the widget is drawn, in every mode</summary>
    //(to become a user setting)
    public const float WidgetSize = 2.5f;

    private static float GetScale(LevelEditorRenderContext context, Vector3 origin)
    {
        const float scaleFactor = WidgetSize;
        if (context.Camera.IsOrthographic)
        {
            return context.Camera.OrthoWidth * scaleFactor / context.Width;
        }
        return context.WorldToScreen(origin).W * (scaleFactor / context.Width / context.Camera.ProjectionMatrix[0, 0]);
    }

    private (Vector4 xColor, Vector4 yColor, Vector4 zColor) GetAxisColors()
    {
        return (CurrentAxis.HasFlag(EWidgetAxis.X) ? SelectedColor : XColor,
               CurrentAxis.HasFlag(EWidgetAxis.Y) ? SelectedColor : YColor,
               CurrentAxis.HasFlag(EWidgetAxis.Z) ? SelectedColor : ZColor);
    }

    private void DrawRotator(LevelEditorRenderContext context, Matrix4x4 ltw, Vector3 origin)
    {
        float scale = GetScale(context, origin);

        Vector3 camPos = context.Camera.Position;
        Vector3 camDir;
        if (UseLocalCoords)
        {
            Matrix4x4.Invert(ltw, out var wtl);
            camDir = Vector3.Transform(camPos, wtl);
        }
        else
        {
            camDir = camPos - origin;
        }
        bool xSign = camDir.X > 0;
        bool ySign = camDir.Y > 0;
        bool zSign = camDir.Z > 0;
        const float halfpi = MathF.PI / 2;
        const float pi = MathF.PI;
        //there's probably some formula to do this properly...
        (float xAngle, float yAngle, float zAngle) = (xSign, ySign, zSign) switch
        {
            (true, true, true) => (0, halfpi, 0),
            (true, true, false) => (-halfpi, pi, 0),
            (true, false, true) => (halfpi, halfpi, -halfpi),
            (true, false, false) => (pi, pi, -halfpi),
            (false, false, false) => (pi, -halfpi, pi),
            (false, false, true) => (halfpi, 0, pi),
            (false, true, false) => (-halfpi, -halfpi, halfpi),
            (false, true, true) => (0, 0, halfpi),
        };
        XMatrix = Matrix4x4.CreateRotationX(xAngle) * LocalRotation * Matrix4x4.CreateTranslation(origin);
        YMatrix = Matrix4x4.CreateRotationZ(MathF.PI / 2) * Matrix4x4.CreateRotationY(yAngle) * LocalRotation * Matrix4x4.CreateTranslation(origin);
        ZMatrix = Matrix4x4.CreateRotationY(MathF.PI / 2) * Matrix4x4.CreateRotationZ(zAngle) * LocalRotation * Matrix4x4.CreateTranslation(origin);

        (Vector4 xColor, Vector4 yColor, Vector4 zColor) = GetAxisColors();
        XAxisEnd = DrawRingSegment(context, SweptAngle(EWidgetAxis.X), scale, XMatrix, xColor, AxisHitIds[(int)EWidgetAxis.X]);
        YAxisEnd = DrawRingSegment(context, SweptAngle(EWidgetAxis.Y), scale, YMatrix, yColor, AxisHitIds[(int)EWidgetAxis.Y]);
        ZAxisEnd = DrawRingSegment(context, SweptAngle(EWidgetAxis.Z), scale, ZMatrix, zColor, AxisHitIds[(int)EWidgetAxis.Z]);

        float SweptAngle(EWidgetAxis axis)
        {
            return IsDragging && CurrentAxis == axis ? MathF.PI * 2 : MathF.PI / 2;
        }
    }

    private static Vector2 DrawAxis(LevelEditorRenderContext context, float scale, Matrix4x4 matrix, Vector4 color, int hitId, EAxisType axisType)
    {
        float lineStart = axisType is EAxisType.ReadOnly ? (AxisLength / -2) : 2f;
        float lineEnd = axisType is EAxisType.ReadOnly ? (AxisLength / 2) : AxisLength;

        const int numArrowSegments = 6;
        const float arrowRadius = 6f;
        const float arrowHeight = 12f;

        const float cubeWidth = 5;

        var ltw = Matrix4x4.CreateScale(scale) * matrix;

        var p1 = Vector3.Transform(new Vector3(lineStart, 0, 0), ltw);
        var p2 = Vector3.Transform(new Vector3(lineEnd, 0, 0), ltw);

        context.WorldToPixel(p2, out Vector2 axisEnd);

        context.UIPrimitives.AddLine(p1, p2, color, hitId);

        if (axisType is EAxisType.ReadOnly)
        {
            return axisEnd;
        }

        var mesh = context.UIPrimitives.BuildMesh(color, hitId, ltw);

        if (axisType is EAxisType.Cone)
        {
            //base ring
            for (int i = 0; i < numArrowSegments; i++)
            {
                float theta = MathF.PI * 2f * i / numArrowSegments;
                mesh.AddVertex(lineEnd, arrowRadius * MathF.Sin(theta) * 0.5f, arrowRadius * MathF.Cos(theta) * 0.5f);
            }

            //point
            mesh.AddVertex(lineEnd + arrowHeight, 0, 0);

            for (int s = 0; s < numArrowSegments; s++)
            {
                mesh.AddTriangle(numArrowSegments, s, (s + 1) % numArrowSegments);
            }
        }
        else
        {   //cube
            const float halfCubeWidth = cubeWidth / 2;
            mesh.AddVertex(lineEnd, halfCubeWidth, halfCubeWidth);
            mesh.AddVertex(lineEnd, halfCubeWidth, -halfCubeWidth);
            mesh.AddVertex(lineEnd, -halfCubeWidth, -halfCubeWidth);
            mesh.AddVertex(lineEnd, -halfCubeWidth, halfCubeWidth);
            mesh.AddVertex(lineEnd + cubeWidth, halfCubeWidth, halfCubeWidth);
            mesh.AddVertex(lineEnd + cubeWidth, halfCubeWidth, -halfCubeWidth);
            mesh.AddVertex(lineEnd + cubeWidth, -halfCubeWidth, -halfCubeWidth);
            mesh.AddVertex(lineEnd + cubeWidth, -halfCubeWidth, halfCubeWidth);

            mesh.AddTriangle(0, 3, 2);
            mesh.AddTriangle(2, 1, 0);

            mesh.AddTriangle(0, 1, 4);
            mesh.AddTriangle(4, 1, 5);

            mesh.AddTriangle(4, 5, 6);
            mesh.AddTriangle(6, 7, 4);

            mesh.AddTriangle(7, 6, 2);
            mesh.AddTriangle(2, 3, 7);

            mesh.AddTriangle(5, 1, 2);
            mesh.AddTriangle(2, 6, 5);

            mesh.AddTriangle(0, 4, 7);
            mesh.AddTriangle(7, 3, 0);
        }

        return axisEnd;
    }

    private static Vector2 DrawRingSegment(LevelEditorRenderContext context, float sweptAngle, float scale, Matrix4x4 matrix, Vector4 color, int hitId)
    {
        int numRingSegments = (int)(48 / (MathF.PI / sweptAngle));
        Span<float> radii = [70f, 60f];

        var ltw = Matrix4x4.CreateScale(scale) * matrix;

        var mesh = context.UIPrimitives.BuildMesh(color with { W = color.W / 2 }, hitId, ltw);

        Vector3 prevPoint = default;

        for (int i = 0; i < radii.Length; i++)
        {
            for (int j = 0; j < numRingSegments; j++)
            {
                float theta = sweptAngle / (numRingSegments - 1) * j;
                var point = new Vector3(0, radii[i] * MathF.Sin(theta) * 0.5f, radii[i] * MathF.Cos(theta) * 0.5f);
                mesh.AddVertex(point);
                if (j > 0)
                {
                    context.UIPrimitives.AddLine(Vector3.Transform(prevPoint, ltw), Vector3.Transform(point, ltw), color, hitId);
                }
                prevPoint = point;
            }
        }

        for (int i = 1; i < numRingSegments; i++)
        {
            mesh.AddTriangle(i - 1, i - 1 + numRingSegments, i);
            mesh.AddTriangle(i, i - 1 + numRingSegments, i + numRingSegments);
        }

        context.WorldToPixel(Vector3.Transform(new Vector3(radii[1], 0, 0), ltw), out Vector2 axisEnd);
        return axisEnd;
    }

    public void GetAxisHitProxies(ref USparseArray<IHitProxy> hitProxies)
    {
        foreach (EWidgetAxis axis in Enum.GetValues<EWidgetAxis>())
        {
            AxisHitIds[(int)axis] = hitProxies.Add(new AxisHitProxy(axis));
        }
    }

    public void Drag(LevelEditorRenderContext context, int x, int y)
    {
        if (PivotActor is null || _dragStartSnapshots.Length == 0 || CurrentAxis is EWidgetAxis.None) return;

        Vector2 mousePos = new(x, y);
        //an Alt+drag only duplicates once it's clearly a drag, so a click makes no copy. Until then the drag stays where it started
        if (duplicateArmed && duplication is null
            && Vector2.Distance(mousePos, DragStart) < System.Windows.SystemParameters.MinimumHorizontalDragDistance) return;
        Vector2 dragDiff = PrevDragPos - mousePos;

        if (Mode is EWidgetMode.Translate && IsPlane(CurrentAxis))
        {
            DragInPlane(context, mousePos);
        }
        else if (Mode is EWidgetMode.Rotate)
        {
            Vector2 prevOffset = PrevDragPos - Origin;
            Vector2 currOffset = mousePos - Origin;
            if (prevOffset.LengthSquared() < 1e-6f || currOffset.LengthSquared() < 1e-6f)
            {
                PrevDragPos = mousePos;
                return;
            }
            Vector2 startDir = Vector2.Normalize(prevOffset);
            Vector2 mouseDir = Vector2.Normalize(currOffset);
            float theta = MathF.Atan2(startDir.X * mouseDir.Y - startDir.Y * mouseDir.X, Vector2.Dot(startDir, mouseDir));

            Vector3 rotAxis = CurrentAxis switch
            {
                EWidgetAxis.X => _dragStartLocalRotation.X.AsVector3(),
                EWidgetAxis.Y => _dragStartLocalRotation.Y.AsVector3(),
                EWidgetAxis.Z => _dragStartLocalRotation.Z.AsVector3(),
                _ => Vector3.Zero
            };
            if (Vector3.Dot(rotAxis, context.Camera.Position - _dragStartPivotOrigin) < 0)
            {
                theta = -theta;
            }

            _accumulatedRotation += theta;
            float angle = RotateSnapEnabled
                ? SnapF(_accumulatedRotation, RotateSnapValue * MathF.PI / 180f)
                : _accumulatedRotation;
            Matrix4x4 worldRotDelta = MultiTransformMath.ComputeWorldRotationDelta(CurrentAxis, angle, _dragStartLocalRotation, UseLocalCoords);
            //a lone pivot actor turns in place: rounding would move it if its location were written
            bool isMulti = _dragStartSnapshots.Length > 1 || _dragStartSnapshots[0].Actor != PivotActor;
            foreach (var (actor, snap, _) in _dragStartSnapshots)
            {
                var updated = MultiTransformMath.RotateAroundPivot(snap, _dragStartPivotLocation, worldRotDelta);
                if (isMulti) actor.Location = updated.Location;
                actor.Rotation = updated.Rotation;
            }
        }
        else
        {
            Vector2 axisEnd = CurrentAxis switch
            {
                EWidgetAxis.X => XAxisEnd,
                EWidgetAxis.Y => YAxisEnd,
                EWidgetAxis.Z => ZAxisEnd,
                EWidgetAxis.XY => dragDiff.X != 0 ? XAxisEnd : YAxisEnd,
                EWidgetAxis.XZ => dragDiff.X != 0 ? XAxisEnd : ZAxisEnd,
                EWidgetAxis.YZ => dragDiff.X != 0 ? YAxisEnd : ZAxisEnd,
                EWidgetAxis.XYZ => dragDiff.X != 0 ? YAxisEnd : ZAxisEnd,
                _ => XAxisEnd
            };

            Vector2 axisDir = Vector2.Normalize(axisEnd - Origin);

            float screenAxisLength = (axisEnd - Origin).Length();
            float dragAmount = screenAxisLength > 0
                ? Vector2.Dot(dragDiff, axisDir) * (GetScale(context, _currentDragOrigin) * AxisLength / screenAxisLength)
                : 0f;

            //(a lone pivot actor scales in place, as it turns in place)
            bool isMulti = _dragStartSnapshots.Length > 1 || _dragStartSnapshots[0].Actor != PivotActor;
            switch (Mode)
            {
                case EWidgetMode.Translate:
                case EWidgetMode.Scale:
                    Vector3 vecDiff = CurrentAxis switch
                    {
                        EWidgetAxis.X => new Vector3(dragAmount, 0, 0),
                        EWidgetAxis.Y => new Vector3(0, dragAmount, 0),
                        EWidgetAxis.Z => new Vector3(0, 0, dragAmount),
                        EWidgetAxis.XY => throw new NotImplementedException(),
                        EWidgetAxis.XZ => throw new NotImplementedException(),
                        EWidgetAxis.YZ => throw new NotImplementedException(),
                        EWidgetAxis.XYZ => throw new NotImplementedException(),
                        _ => throw new NotImplementedException(),
                    };
                    if (Mode is EWidgetMode.Translate)
                    {
                        _accumulatedTranslationLocal += vecDiff;
                        Vector3 appliedLocal = TranslateSnapEnabled
                            ? SnapVec(_accumulatedTranslationLocal, TranslateSnapValue)
                            : _accumulatedTranslationLocal;
                        DragBy(context, -Vector3.TransformNormal(appliedLocal, _dragStartLocalRotation));
                    }
                    else
                    {
                        _accumulatedScale3D += vecDiff / 100;
                        Vector3 delta3D = ScaleSnapEnabled
                            ? -SnapVec(_accumulatedScale3D, ScaleSnapValue / 100f)
                            : -_accumulatedScale3D;
                        Vector3 factors = MultiTransformMath.ScaleFactors(_dragStartPivotScale3D, delta3D);
                        foreach (var (actor, snap, boundsCenter) in _dragStartSnapshots)
                        {
                            var updated = MultiTransformMath.Scale3DAroundPivot(snap, _dragStartPivotLocation, factors, _dragStartLocalRotation, boundsCenter);
                            if (isMulti) actor.Location = updated.Location;
                            actor.DrawScale3D = updated.DrawScale3D;
                        }
                    }
                    break;
                case EWidgetMode.UniformScale:
                    _accumulatedScaleUniform += dragAmount / 100;
                    float deltaUniform = ScaleSnapEnabled
                        ? -SnapF(_accumulatedScaleUniform, ScaleSnapValue / 100f)
                        : -_accumulatedScaleUniform;
                    float factor = MultiTransformMath.ScaleFactor(_dragStartPivotScale, deltaUniform);
                    foreach (var (actor, snap, _) in _dragStartSnapshots)
                    {
                        var updated = MultiTransformMath.ScaleUniformAroundPivot(snap, _dragStartPivotLocation, factor);
                        if (isMulti) actor.Location = updated.Location;
                        actor.DrawScale = updated.DrawScale;
                    }
                    break;
            }
        }

        PrevDragPos = new Vector2(x, y);
    }

    private static float SnapF(float value, float snapSize) =>
        MathF.Round(value / snapSize) * snapSize;

    private static Vector3 SnapVec(Vector3 v, float snapSize) =>
        new(SnapF(v.X, snapSize), SnapF(v.Y, snapSize), SnapF(v.Z, snapSize));

    /// <summary>
    /// Called when a drag completes with the before and after transform snapshots of every changed actor.
    /// Wired by LevelEditor to push undo actions.
    /// </summary>
    public Action<IReadOnlyList<(ActorProxy Actor, TransformSnapshot Before, TransformSnapshot After)>> OnDragComplete;

    /// <summary>
    /// Starts duplicating the editable actors an Alt+translation drag is on, when the drag first moves them: returns the group duplication,
    /// whose copies the rest of the drag moves instead, or null if duplication is refused, which ends the drag. Wired by LevelEditor
    /// </summary>
    public Func<IReadOnlyList<ActorProxy>, IActorDuplication> OnDuplicateDragStart;

    /// <summary>Called with the undo step of a completed duplicate drag, in place of <see cref="OnDragComplete"/>. Wired by LevelEditor</summary>
    public Action<IUndoAction> OnDuplicateDragComplete;

    /// <summary>Called with why a duplicate drag couldn't be completed, once its copies are discarded and the drag has ended. Wired by LevelEditor</summary>
    public Action<Exception> OnDuplicateDragFailed;

    //latched when the drag starts, so releasing Alt mid-drag changes nothing
    private bool duplicateArmed;
    private IActorDuplication duplication;
    private ActorProxy[] duplicateSources;
    private ActorProxy duplicatePrevPivot;

    /// <summary>Whether a drag begun now with Alt would move copies of the selected actors</summary>
    public bool CanDuplicateDrag => Mode is EWidgetMode.Translate && HasEditableTargets() && OnDuplicateDragStart is not null;

    /// <summary>Whether the drag is an Alt+drag, moving copies of the selected actors once it moves</summary>
    public bool IsDuplicateDrag => IsDragging && duplicateArmed;

    /// <param name="duplicate">Whether a translation drag moves copies of the actors (an Alt+drag)</param>
    public void BeginDrag(int x, int y, bool duplicate = false)
    {
        var editable = GetEditableTargets();
        if (PivotActor is null || editable.Length == 0) return;

        IsDragging = true;
        duplicateArmed = duplicate && CanDuplicateDrag;
        duplication = null;
        duplicateSources = null;
        duplicatePrevPivot = null;
        PrevDragPos = DragStart = new Vector2(x, y);
        _accumulatedTranslationLocal = Vector3.Zero;
        _accumulatedRotation = 0f;
        _accumulatedScaleUniform = 0f;
        _accumulatedScale3D = Vector3.Zero;
        _planeGrab = null;
        _dragStartPivotOrigin = _currentDragOrigin = PivotActor.LocalToWorld.Translation;
        _dragStartPivotLocation = PivotActor.Location;
        _dragStartPivotScale = PivotActor.DrawScale;
        _dragStartPivotScale3D = WidgetUsesPivotAxes ? PivotActor.DrawScale3D : Vector3.One;
        _dragStartLocalRotation = GetWidgetRotation();
        _dragStartSnapshots = editable.Select(a => (a, a.SnapshotTransform(), a.GetBounds().Origin)).ToArray();
    }

    internal void BeginGamepadDrag()
    {
        BeginDrag(0, 0);
        if (!IsDragging) return;
        IsGamepadDrag = true;
        CurrentAxis = EWidgetAxis.None;
        gamepadTranslation = gamepadRotation = Vector3.Zero;
        gamepadScaleSteps = 0;
    }

    /// <summary>Apply the whole gesture from its initial snapshots, so sub-snap movement accumulates and the group keeps its pivot.</summary>
    internal void DragWithGamepad(Vector3 translation, Vector2 lookDegrees, int rollSteps, int scaleSteps)
    {
        if (!IsGamepadDrag) return;
        if (translation == Vector3.Zero && lookDegrees == Vector2.Zero && rollSteps == 0 && scaleSteps == 0) return;

        gamepadTranslation += translation;
        gamepadRotation += new Vector3(rollSteps * (RotateSnapEnabled ? RotateSnapValue : 5f), lookDegrees.Y, lookDegrees.X);
        // Ignore taps past the minimum so the first reverse tap returns to the previous snap point.
        float step = (ScaleSnapEnabled ? ScaleSnapValue : 5f) / 100f;
        float scale = MultiTransformMath.ScaleFactor(_dragStartPivotScale, gamepadScaleSteps * step);
        if (scaleSteps != 0)
        {
            float nextScale = MultiTransformMath.ScaleFactor(_dragStartPivotScale, (gamepadScaleSteps + scaleSteps) * step);
            if (nextScale != scale) gamepadScaleSteps += scaleSteps;
            scale = nextScale;
        }
        Vector3 move = TranslateSnapEnabled ? SnapVec(gamepadTranslation, TranslateSnapValue) : gamepadTranslation;
        Vector3 degrees = RotateSnapEnabled ? SnapVec(gamepadRotation, RotateSnapValue) : gamepadRotation;
        Vector3 radians = degrees * (MathF.PI / 180f);
        // UE pitch and roll have the opposite sign to the corresponding System.Numerics rotations.
        Matrix4x4 rotation = Matrix4x4.CreateRotationX(-radians.X) * Matrix4x4.CreateRotationY(-radians.Y) * Matrix4x4.CreateRotationZ(radians.Z);
        if (UseLocalCoords)
            rotation = Matrix4x4.Transpose(_dragStartLocalRotation) * rotation * _dragStartLocalRotation;
        foreach (var (actor, start, _) in _dragStartSnapshots)
        {
            var next = start;
            if (scale != 1) next = MultiTransformMath.ScaleUniformAroundPivot(next, _dragStartPivotLocation, scale);
            if (degrees != Vector3.Zero) next = MultiTransformMath.RotateAroundPivot(next, _dragStartPivotLocation, rotation);
            actor.RestoreTransform(next with { Location = next.Location + move });
        }
        _currentDragOrigin = PivotActor.LocalToWorld.Translation;
    }

    /// <summary>
    /// Translates all dragged actors by <paramref name="worldDelta"/> from their drag-start locations.
    /// An Alt+drag's first non-zero move duplicates the actors instead and drags the copies.
    /// </summary>
    public void DragBy(LevelEditorRenderContext context, Vector3 worldDelta)
    {
        if (!IsDragging || _dragStartSnapshots.Length == 0) return;
        if (worldDelta == Vector3.Zero && duplication is null && _currentDragOrigin == _dragStartPivotOrigin) return;
        if (duplicateArmed && duplication is null)
        {
            if (worldDelta == Vector3.Zero) return;
            var sources = _dragStartSnapshots.Select(s => s.Actor).ToArray();
            duplicateSources = allTargets;
            duplicatePrevPivot = PivotActor;
            duplication = OnDuplicateDragStart?.Invoke(sources);
            if (duplication is null)
            {
                context.EndDrag(DragEndReason.Cancelled);
                return;
            }
            allSelected = allTargets = [.. duplication.Copies];
            int pivotIdx = Array.IndexOf(sources, duplicatePrevPivot);
            PivotActor = pivotIdx >= 0 && pivotIdx < duplication.Copies.Count
                ? duplication.Copies[pivotIdx]
                : duplication.Copies[^1];
            _dragStartSnapshots = duplication.Copies.Select(c => (c, c.SnapshotTransform(), c.GetBounds().Origin)).ToArray();
        }
        foreach (var (actor, snap, _) in _dragStartSnapshots)
        {
            actor.Location = snap.Location + worldDelta;
        }
        _currentDragOrigin = _dragStartPivotOrigin + worldDelta;
        duplication?.Follow();
    }

    public void EndDrag(DragEndReason reason = DragEndReason.Completed)
    {
        if (IsDragging && duplication is not null)
        {
            //the duplicate's step includes moving the copies. Completing one left where its actors are cancels it, as a failure to complete it does
            IUndoAction step = null;
            Exception failure = null;
            try
            {
                if (reason is DragEndReason.Completed) step = duplication.Complete();
                else duplication.Cancel();
            }
            catch (Exception e) when (e is not OutOfMemoryException) { failure = e; }
            if (step is null)
            {
                allSelected = allTargets = duplicateSources ?? [];
                PivotActor = duplicatePrevPivot;
            }
            duplication = null;
            duplicateSources = null;
            duplicatePrevPivot = null;
            if (step is not null) OnDuplicateDragComplete?.Invoke(step);
            if (failure is not null) OnDuplicateDragFailed?.Invoke(failure);
        }
        else if (IsDragging && _dragStartSnapshots.Length > 0)
        {
            if (reason is DragEndReason.Cancelled)
            {
                //restored while still dragging, so the editor doesn't record it as an edit
                foreach (var (actor, snap, _) in _dragStartSnapshots)
                {
                    actor.RestoreTransform(snap);
                }
            }
            else
            {
                var changed = new List<(ActorProxy Actor, TransformSnapshot Before, TransformSnapshot After)>();
                foreach (var (actor, before, _) in _dragStartSnapshots)
                {
                    var after = actor.SnapshotTransform();
                    if (!before.Equals(after))
                    {
                        changed.Add((actor, before, after));
                    }
                }
                if (changed.Count > 0) OnDragComplete?.Invoke(changed);
            }
        }
        IsDragging = false;
        IsGamepadDrag = false;
        duplicateArmed = false;
        duplicateSources = null;
        duplicatePrevPivot = null;
        _dragStartSnapshots = [];
    }
}
