using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Windows.Input;

namespace LegendaryExplorer.Tools.LevelEditor;

public enum VolumeHandleKind
{
    /// <summary>A hull's point</summary>
    Vertex,
    /// <summary>The middle of a hull's edge, which adds a point there</summary>
    Edge,
    /// <summary>The middle of a hull's face, which adds a point there</summary>
    Face,
    /// <summary>An arrow moving the selected points along an axis</summary>
    Axis,
}

/// <summary>
/// One of the shape gizmo's handles, as it was last drawn: the gizmo hands them out in drawing order each frame, so their number follows the shape's
/// </summary>
public sealed class VolumeHandleHitProxy : IHitProxy
{
    public VolumeHandleKind Kind { get; internal set; }
    public int Hull { get; internal set; }
    /// <summary>A vertex's point, an edge's first point, a face's index or an axis (0-2)</summary>
    public int A { get; internal set; }
    /// <summary>An edge's second point</summary>
    public int B { get; internal set; }
    public int HitID { get; set; }
    public int HitPriority => IHitProxy.UIPriority;
}

/// <summary>Edits of a volume's shape, as one undo step</summary>
public sealed class VolumeShapeAction(ActorProxy volume, VolumeShape before, VolumeShape after, string description) : IUndoAction
{
    private readonly ActorRef actor = new(volume);
    public string Description { get; } = $"{description} on {volume.HistoryName}";
    public IEnumerable<AssetReference> Assets => [];
    public bool IsOrphaned => actor.IsOrphaned;
    public IReadOnlyCollection<ActorId> Subjects => [actor.Id];
    public void Undo() => actor.View.RestoreShape(before);
    public void Redo() => actor.View.RestoreShape(after);
}

/// <summary>
/// Edits the shape of the volume being reshaped (<see cref="Attach"/>): its hulls' points are drawn over the scene, to be selected and dragged, and the
/// middles of the active hull's edges and faces, which add a point there when dragged. A drag moves the selected points across the view, or along the
/// arrow it grabbed. Points at the same place in several hulls are selected together, so hulls that meet stay joined. Each hull stays convex: a point
/// dragged inside it is no longer one of its corners, and the commit drops it
/// </summary>
public class VolumeShapeGizmo : UIElement
{
    /// <summary>The volume being reshaped (a committed one, a placed one, or a copy); null when none is</summary>
    public ActorProxy Attach { get; private set; }

    private readonly HashSet<(int Hull, int Point)> selected = [];
    public IReadOnlyCollection<(int Hull, int Point)> Selected => selected;

    /// <summary>The hull whose edges and faces can be added to, and that the piece commands act on: the one last clicked</summary>
    public int ActiveHull { get; private set; }

    public VolumeHandleHitProxy Hovered;

    /// <summary>Called when the selection, the active hull or the volume being reshaped changes</summary>
    public event Action Changed;

    /// <summary>Called when a drag ends with the shape before and after it and what it did. Wired by LevelEditor to push undo actions</summary>
    public Action<ActorProxy, VolumeShape, VolumeShape, string> OnEditComplete;

    //handles, registered with the view once and handed out in drawing order
    private readonly List<VolumeHandleHitProxy> handles = [];
    private int handlesUsed;

    private static readonly Vector4 CornerColor = new(1, 1, 1, 1);
    private static readonly Vector4 InnerPointColor = new(0.6f, 0.6f, 0.6f, 1);
    private static readonly Vector4 SelectedColor = new(1, 1, 0, 1);
    private static readonly Vector4 AddColor = new(0.35f, 0.85f, 1, 1);
    private static readonly Vector4 ActiveEdgeColor = new(1, 1, 1, 0.9f);
    private static readonly Vector4 EdgeColor = new(1, 1, 1, 0.35f);
    private static readonly Vector4[] AxisColors = [new(1, 0, 0, 1), new(0, 1, 0, 1), new(0, 0, 1, 1)];
    //sizes in pixels
    private const float PointSize = 4, SelectedPointSize = 5, AddSize = 3, AxisLength = 40, ArrowLength = 10, ArrowRadius = 4;

    #region Selection

    public void Begin(ActorProxy volume)
    {
        EndDrag(DragEndReason.Cancelled);
        Attach = volume;
        selected.Clear();
        ActiveHull = 0;
        Hovered = null;
        Changed?.Invoke();
    }

    public void End()
    {
        if (Attach is null) return;
        EndDrag(DragEndReason.Cancelled);
        Attach = null;
        selected.Clear();
        Hovered = null;
        Changed?.Invoke();
    }

    public void ClearSelection()
    {
        if (selected.Count == 0) return;
        selected.Clear();
        Changed?.Invoke();
    }

    /// <summary>Selects every point of the active hull</summary>
    public void SelectActiveHull()
    {
        if (Shape is not { } shape || ActiveHull >= shape.Hulls.Count) return;
        selected.Clear();
        for (int i = 0; i < shape.Hulls[ActiveHull].Points.Count; i++) selected.Add((ActiveHull, i));
        Changed?.Invoke();
    }

    private VolumeShape Shape => Attach?.Shape;

    /// <summary>Forgets points and hulls the shape no longer has (after an undo, or a delete)</summary>
    private void Prune()
    {
        if (Shape is not { } shape) return;
        int removed = selected.RemoveWhere(p => p.Hull >= shape.Hulls.Count || p.Point >= shape.Hulls[p.Hull].Points.Count);
        bool activeGone = ActiveHull >= shape.Hulls.Count;
        if (activeGone) ActiveHull = 0;
        if (removed > 0 || activeGone) Changed?.Invoke();
    }

    /// <summary>The points of every hull at the same place as the point at (<paramref name="hull"/>, <paramref name="point"/>), itself included</summary>
    private static IEnumerable<(int Hull, int Point)> Coincident(VolumeShape shape, int hull, int point)
    {
        Vector3 at = shape.Hulls[hull].Points[point];
        for (int h = 0; h < shape.Hulls.Count; h++)
        {
            var points = shape.Hulls[h].Points;
            for (int i = 0; i < points.Count; i++)
            {
                if (h == hull && i == point || Vector3.DistanceSquared(points[i], at) < 0.01f) yield return (h, i);
            }
        }
    }

    #endregion

    #region Drawing

    internal void ForgetHitProxies()
    {
        handles.Clear();
        handlesUsed = 0;
    }

    private int Handle(LevelEditorRenderContext context, VolumeHandleKind kind, int hull, int a, int b = 0)
    {
        if (handlesUsed == handles.Count)
        {
            var proxy = new VolumeHandleHitProxy();
            proxy.HitID = context.AddHitProxy(proxy);
            handles.Add(proxy);
        }
        var handle = handles[handlesUsed++];
        handle.Kind = kind;
        handle.Hull = hull;
        handle.A = a;
        handle.B = b;
        return handle.HitID;
    }

    private bool IsHovered(VolumeHandleKind kind, int hull, int a, int b = 0) =>
        !IsDragging && Hovered is { } h && h.Kind == kind && h.Hull == hull && h.A == a && (kind is not VolumeHandleKind.Edge || h.B == b);

    public override void Draw(LevelEditorRenderContext context)
    {
        handlesUsed = 0;
        if (Attach is null || Attach.IsDisposed || Shape is not { } shape || !context.IsActorVisible(Attach)) return;
        Prune();
        Matrix4x4 localToWorld = Attach.ShapeComponent.LocalToWorld;
        Vector3 World(Vector3 point) => Vector3.Transform(point, localToWorld);
        var primitives = context.UIPrimitives;
        for (int h = 0; h < shape.Hulls.Count; h++)
        {
            var hull = shape.Hulls[h];
            bool active = h == ActiveHull;
            foreach (var (a, b) in hull.Edges()) primitives.AddLine(World(hull.Points[a]), World(hull.Points[b]), active ? ActiveEdgeColor : EdgeColor, BatchedPrimitives.NoHitId);
            if (active && !IsDragging)
            {
                foreach (var (a, b) in hull.Edges())
                {
                    Vector3 middle = World((hull.Points[a] + hull.Points[b]) / 2);
                    DrawBox(context, middle, IsHovered(VolumeHandleKind.Edge, h, a, b) ? PointSize : AddSize, AddColor, Handle(context, VolumeHandleKind.Edge, h, a, b));
                }
                for (int f = 0; f < hull.Faces.Count; f++)
                {
                    Vector3 center = World(hull.FaceCenter(hull.Faces[f]));
                    DrawBox(context, center, IsHovered(VolumeHandleKind.Face, h, f) ? PointSize : AddSize, AddColor, Handle(context, VolumeHandleKind.Face, h, f));
                }
            }
        }
        //(points over the middles, so a point is what's grabbed where they meet)
        for (int h = 0; h < shape.Hulls.Count; h++)
        {
            var hull = shape.Hulls[h];
            for (int i = 0; i < hull.Points.Count; i++)
            {
                bool isSelected = selected.Contains((h, i));
                Vector4 color = isSelected ? SelectedColor : hull.IsCorner(i) ? CornerColor : InnerPointColor;
                float size = isSelected || IsHovered(VolumeHandleKind.Vertex, h, i) ? SelectedPointSize : PointSize;
                DrawBox(context, World(hull.Points[i]), size, color, Handle(context, VolumeHandleKind.Vertex, h, i));
            }
        }
        if (SelectionCenter(shape) is { } centerLocal)
        {
            Vector3 center = World(centerLocal);
            float pixel = context.WorldUnitsPerPixel(center);
            var axes = Axes(context);
            for (int axis = 0; axis < 3; axis++)
            {
                bool hot = dragAxis == axis || IsHovered(VolumeHandleKind.Axis, -1, axis);
                Vector4 color = hot ? SelectedColor : AxisColors[axis];
                int hitId = Handle(context, VolumeHandleKind.Axis, -1, axis);
                Vector3 end = center + axes[axis] * AxisLength * pixel;
                primitives.AddLine(center, end, color, hitId);
                DrawCone(context, end, axes[axis], ArrowLength * pixel, ArrowRadius * pixel, color, hitId);
            }
        }
    }

    /// <summary>The middle of the selected points, in the volume's space; null if none is selected</summary>
    private Vector3? SelectionCenter(VolumeShape shape)
    {
        if (selected.Count == 0) return null;
        Vector3 sum = Vector3.Zero;
        foreach (var (h, i) in selected) sum += shape.Hulls[h].Points[i];
        return sum / selected.Count;
    }

    /// <summary>The directions points are moved along: the volume's own axes in local coordinates (as the transform widget's are), else the world's</summary>
    private Vector3[] Axes(LevelEditorRenderContext context)
    {
        if (!context.TransformWidget.UseLocalCoords || Attach is null) return [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
        Matrix4x4 m = Attach.ShapeComponent.LocalToWorld;
        return [Direction(Vector3.TransformNormal(Vector3.UnitX, m), Vector3.UnitX), Direction(Vector3.TransformNormal(Vector3.UnitY, m), Vector3.UnitY),
            Direction(Vector3.TransformNormal(Vector3.UnitZ, m), Vector3.UnitZ)];
        static Vector3 Direction(Vector3 v, Vector3 fallback) => v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : fallback;
    }

    /// <summary>A cube <paramref name="pixels"/> pixels across, over the scene</summary>
    private static void DrawBox(LevelEditorRenderContext context, Vector3 center, float pixels, Vector4 color, int hitId)
    {
        float size = pixels * context.WorldUnitsPerPixel(center);
        var mesh = context.UIPrimitives.BuildMesh(color, hitId, Matrix4x4.CreateScale(size) * Matrix4x4.CreateTranslation(center));
        for (int i = 0; i < 8; i++) mesh.AddVertex((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1);
        int[] faces = [0, 2, 3, 3, 1, 0, 4, 5, 7, 7, 6, 4, 0, 1, 5, 5, 4, 0, 2, 6, 7, 7, 3, 2, 0, 4, 6, 6, 2, 0, 1, 3, 7, 7, 5, 1];
        for (int i = 0; i < faces.Length; i += 3) mesh.AddTriangle(faces[i], faces[i + 1], faces[i + 2]);
    }

    private static void DrawCone(LevelEditorRenderContext context, Vector3 baseCenter, Vector3 direction, float length, float radius, Vector4 color, int hitId)
    {
        const int sides = 10;
        (Vector3 u, Vector3 v) = LightProxyVisuals.Perpendiculars(direction);
        Vector3 tip = baseCenter + direction * length;
        var mesh = context.UIPrimitives.BuildMesh(color, hitId, Matrix4x4.Identity);
        mesh.AddVertex(tip);
        mesh.AddVertex(baseCenter);
        for (int i = 0; i < sides; i++)
        {
            (float sin, float cos) = MathF.SinCos(MathF.Tau * i / sides);
            mesh.AddVertex(baseCenter + (u * cos + v * sin) * radius);
        }
        //both windings, so culling never hides a face
        for (int i = 0; i < sides; i++)
        {
            int a = 2 + i, b = 2 + (i + 1) % sides;
            mesh.AddTriangle(0, a, b); mesh.AddTriangle(0, b, a);
            mesh.AddTriangle(1, a, b); mesh.AddTriangle(1, b, a);
        }
    }

    #endregion

    #region Dragging

    public bool IsDragging { get; private set; }
    //what the drag started from: the shape (before any point it added), the dragged points' positions, and the volume's world-to-local transform
    private VolumeShape dragStartShape;
    private Dictionary<(int Hull, int Point), Vector3> dragStartPoints;
    private Matrix4x4 dragWorldToLocal;
    private string dragDescription;
    //across the view: the plane through the grabbed point facing the viewer, and where on it it was grabbed
    private Vector3 dragGrab, dragPlaneNormal;
    //along an arrow: which, and where along it the mouse ray first passed
    private int dragAxis = -1;
    private Vector3 dragAxisOrigin, dragAxisDirection;
    private float dragStartAlong;
    private Vector3[] dragAxes;

    /// <summary>
    /// A press on one of its handles: selects what was pressed, and starts dragging the selection (Ctrl toggles a point's selection without dragging,
    /// Shift adds it). Returns whether the press was its own
    /// </summary>
    public bool Press(LevelEditorRenderContext context, VolumeHandleHitProxy handle, int x, int y, ModifierKeys modifiers)
    {
        if (Attach is null || Attach.IsReadOnly || Shape is not { } shape) return false;
        if (handle.Kind is not VolumeHandleKind.Axis && handle.Hull >= shape.Hulls.Count) return true;
        (Vector3 rayOrigin, Vector3 rayDirection) = context.GetPixelRay(x, y);
        Matrix4x4 localToWorld = Attach.ShapeComponent.LocalToWorld;
        if (!Matrix4x4.Invert(localToWorld, out dragWorldToLocal)) return true;
        dragStartShape = shape;
        dragAxis = -1;
        switch (handle.Kind)
        {
            case VolumeHandleKind.Vertex:
            {
                if (handle.A >= shape.Hulls[handle.Hull].Points.Count) return true;
                var group = Coincident(shape, handle.Hull, handle.A).ToList();
                ActiveHull = handle.Hull;
                if (modifiers.HasFlag(ModifierKeys.Control))
                {
                    if (selected.Contains((handle.Hull, handle.A))) selected.ExceptWith(group);
                    else selected.UnionWith(group);
                    Changed?.Invoke();
                    return true;
                }
                //(a selected point drags the selection as it is: a copied piece's points, on the original's, drag without them)
                if (!selected.Contains((handle.Hull, handle.A)))
                {
                    if (!modifiers.HasFlag(ModifierKeys.Shift)) selected.Clear();
                    selected.UnionWith(group);
                }
                dragGrab = Vector3.Transform(shape.Hulls[handle.Hull].Points[handle.A], localToWorld);
                dragDescription = "Move volume points";
                break;
            }
            case VolumeHandleKind.Edge or VolumeHandleKind.Face:
            {
                var hull = shape.Hulls[handle.Hull];
                Vector3 added;
                if (handle.Kind is VolumeHandleKind.Edge)
                {
                    if (handle.A >= hull.Points.Count || handle.B >= hull.Points.Count) return true;
                    added = (hull.Points[handle.A] + hull.Points[handle.B]) / 2;
                }
                else
                {
                    if (handle.A >= hull.Faces.Count) return true;
                    added = hull.FaceCenter(hull.Faces[handle.A]);
                }
                //(on the hull, so it changes nothing until it's dragged out)
                if (VolumeHull.Of(hull.Points.Append(added)) is not { } withPoint) return true;
                Attach.RestoreShape(shape.With(handle.Hull, withPoint));
                ActiveHull = handle.Hull;
                //(the new point is added after the hull's others, so the selected points keep their numbers; Shift or Ctrl adds it to them)
                if (!modifiers.HasFlag(ModifierKeys.Shift) && !modifiers.HasFlag(ModifierKeys.Control)) selected.Clear();
                selected.Add((handle.Hull, hull.Points.Count));
                dragGrab = Vector3.Transform(added, localToWorld);
                dragDescription = "Add volume point";
                break;
            }
            case VolumeHandleKind.Axis:
            {
                if (SelectionCenter(shape) is not { } center) return true;
                dragAxes = Axes(context);
                dragAxis = handle.A;
                dragAxisOrigin = Vector3.Transform(center, localToWorld);
                dragAxisDirection = dragAxes[dragAxis];
                if (SplineTangentDrag.AxisDistance(dragAxisOrigin, dragAxisDirection, rayOrigin, rayDirection) is not { } along)
                {
                    dragAxis = -1;
                    return true;
                }
                dragStartAlong = along;
                dragDescription = "Move volume points";
                break;
            }
        }
        if (dragAxis < 0)
        {
            dragAxes = Axes(context);
            dragPlaneNormal = context.Camera.CameraForward;
            //where the press's ray meets the plane, so the point doesn't jump to the mouse
            if (RayPlane(rayOrigin, rayDirection, dragGrab, dragPlaneNormal) is { } grabbed) dragGrab = grabbed;
        }
        var current = Attach.Shape;
        dragStartPoints = selected.ToDictionary(p => p, p => current.Hulls[p.Hull].Points[p.Point]);
        IsDragging = true;
        Changed?.Invoke();
        return true;
    }

    private static Vector3? RayPlane(Vector3 origin, Vector3 direction, Vector3 planePoint, Vector3 normal)
    {
        float facing = Vector3.Dot(direction, normal);
        if (MathF.Abs(facing) < 1e-6f) return null;
        float t = Vector3.Dot(planePoint - origin, normal) / facing;
        return origin + direction * t;
    }

    public void Drag(LevelEditorRenderContext context, int x, int y)
    {
        if (!IsDragging || Attach is null) return;
        (Vector3 rayOrigin, Vector3 rayDirection) = context.GetPixelRay(x, y);
        Vector3 move;
        if (dragAxis >= 0)
        {
            if (SplineTangentDrag.AxisDistance(dragAxisOrigin, dragAxisDirection, rayOrigin, rayDirection) is not { } along) return;
            move = dragAxisDirection * (along - dragStartAlong);
        }
        else
        {
            if (RayPlane(rayOrigin, rayDirection, dragGrab, dragPlaneNormal) is not { } hit) return;
            move = hit - dragGrab;
        }
        //snapped along the gizmo's axes, as the transform widget snaps a move
        var widget = context.TransformWidget;
        if (widget.TranslateSnapEnabled && widget.TranslateSnapValue > 0)
        {
            Vector3 snapped = Vector3.Zero;
            foreach (Vector3 axis in dragAxes) snapped += axis * MathF.Round(Vector3.Dot(move, axis) / widget.TranslateSnapValue) * widget.TranslateSnapValue;
            move = snapped;
        }
        Vector3 localMove = Vector3.TransformNormal(move, dragWorldToLocal);
        //(only the dragged points have moved since the press, which may have added one)
        var current = Attach.Shape;
        var hulls = current.Hulls.ToList();
        foreach (var group in dragStartPoints.GroupBy(p => p.Key.Hull))
        {
            var points = current.Hulls[group.Key].Points.ToArray();
            foreach (var (key, start) in group) points[key.Point] = start + localMove;
            //(a move that would flatten a hull is left where it last was)
            if (VolumeHull.Of(points) is not { } moved) return;
            hulls[group.Key] = moved;
        }
        Attach.RestoreShape(new VolumeShape(hulls));
    }

    public void EndDrag(DragEndReason reason = DragEndReason.Completed)
    {
        if (!IsDragging) return;
        IsDragging = false;
        dragAxis = -1;
        if (Attach is not null && !Attach.IsDisposed && Attach.Shape != dragStartShape)
        {
            //restored while still dragging, so the editor doesn't record it as an edit
            if (reason is DragEndReason.Cancelled) Attach.RestoreShape(dragStartShape);
            else OnEditComplete?.Invoke(Attach, dragStartShape, Attach.Shape, dragDescription);
        }
        dragStartShape = null;
        dragStartPoints = null;
        Prune();
        Changed?.Invoke();
    }

    #endregion

    #region Commands

    /// <summary>The shape without the selected points, or why they can't be deleted</summary>
    public (VolumeShape Shape, string Refusal) WithoutSelected()
    {
        if (Shape is not { } shape || selected.Count == 0) return (null, "Select the points to delete.");
        var result = shape;
        foreach (var group in selected.GroupBy(p => p.Hull))
        {
            var hull = shape.Hulls[group.Key];
            var removed = group.Select(p => p.Point).ToHashSet();
            if (VolumeHull.Of(hull.Points.Where((_, i) => !removed.Contains(i))) is not { } remaining)
                return (null, shape.Hulls.Count > 1
                    ? $"Piece {group.Key + 1} would be left flat. Delete the piece instead."
                    : "The volume would be left flat: a piece needs at least four corners that aren't on one plane.");
            result = result.With(group.Key, remaining);
        }
        return (result, null);
    }

    /// <summary>
    /// The shape with a copy of the active hull added, which is then the active hull, with all its points selected (to be dragged away). Null if the
    /// active hull is flat (a stored one can be), which has nothing to copy
    /// </summary>
    public VolumeShape WithActiveHullCopied()
    {
        if (Shape is not { } shape || ActiveHull >= shape.Hulls.Count || VolumeHull.Of(shape.Hulls[ActiveHull].Points) is not { } copy) return null;
        return shape.With(shape.Hulls.Count, copy);
    }

    /// <summary>After <see cref="WithActiveHullCopied"/> is applied: makes the copy active and selects it</summary>
    public void SelectLastHull()
    {
        if (Shape is not { } shape || shape.Hulls.Count == 0) return;
        ActiveHull = shape.Hulls.Count - 1;
        SelectActiveHull();
    }

    /// <summary>The shape without the active hull, or why it can't be removed</summary>
    public (VolumeShape Shape, string Refusal) WithoutActiveHull()
    {
        if (Shape is not { } shape || ActiveHull >= shape.Hulls.Count) return (null, "There's no piece to delete.");
        if (shape.Hulls.Count == 1) return (null, "A volume needs at least one piece.");
        return (shape.Without(ActiveHull), null);
    }

    #endregion
}
