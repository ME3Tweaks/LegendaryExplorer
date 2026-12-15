using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Windows.Input;

namespace LegendaryExplorer.Tools.LevelEditor;

public enum VolumeHandleKind
{
    /// <summary>A piece's point</summary>
    Vertex,
    /// <summary>The middle of an edge between faces, which adds a point there</summary>
    Edge,
    /// <summary>The middle of a face, which adds a point there, or extrudes the face</summary>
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
    public int Piece { get; internal set; }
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
/// Edits the shape of the volume being reshaped (<see cref="Attach"/>): its pieces' points are drawn over the scene, to be selected and dragged, and the
/// middles of the active piece's edges and faces, which add a point there when dragged, or with Alt extrude the face. A drag moves the selected points
/// across the view, or along the arrow it grabbed. An edit that would make a piece cross or touch itself, or go flat, is left where it last was
/// </summary>
public class VolumeShapeGizmo : UIElement
{
    /// <summary>The volume being reshaped (a committed one, a placed one, or a copy); null when none is</summary>
    public ActorProxy Attach { get; private set; }

    private readonly HashSet<(int Piece, int Point)> selected = [];
    public IReadOnlyCollection<(int Piece, int Point)> Selected => selected;

    /// <summary>The piece whose edges and faces can be added to, and that the piece commands act on: the one last clicked</summary>
    public int ActivePiece { get; private set; }

    public VolumeHandleHitProxy Hovered;

    /// <summary>Called when the selection, the active piece or the volume being reshaped changes</summary>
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
        ActivePiece = 0;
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

    /// <summary>Selects every point of the active piece</summary>
    public void SelectActivePiece()
    {
        if (Shape is not { } shape || ActivePiece >= shape.Pieces.Count) return;
        selected.Clear();
        for (int i = 0; i < shape.Pieces[ActivePiece].Points.Count; i++) selected.Add((ActivePiece, i));
        Changed?.Invoke();
    }

    private VolumeShape Shape => Attach?.Shape;

    /// <summary>Forgets points and pieces the shape no longer has (after an undo, or a delete)</summary>
    private void Prune()
    {
        if (Shape is not { } shape) return;
        int removed = selected.RemoveWhere(p => p.Piece >= shape.Pieces.Count || p.Point >= shape.Pieces[p.Piece].Points.Count);
        bool activeGone = ActivePiece >= shape.Pieces.Count;
        if (activeGone) ActivePiece = 0;
        if (removed > 0 || activeGone) Changed?.Invoke();
    }

    #endregion

    #region Drawing

    internal void ForgetHitProxies()
    {
        handles.Clear();
        handlesUsed = 0;
    }

    private int Handle(LevelEditorRenderContext context, VolumeHandleKind kind, int piece, int a, int b = 0)
    {
        if (handlesUsed == handles.Count)
        {
            var proxy = new VolumeHandleHitProxy();
            proxy.HitID = context.AddHitProxy(proxy);
            handles.Add(proxy);
        }
        var handle = handles[handlesUsed++];
        handle.Kind = kind;
        handle.Piece = piece;
        handle.A = a;
        handle.B = b;
        return handle.HitID;
    }

    private bool IsHovered(VolumeHandleKind kind, int piece, int a, int b = 0) =>
        !IsDragging && Hovered is { } h && h.Kind == kind && h.Piece == piece && h.A == a && (kind is not VolumeHandleKind.Edge || h.B == b);

    public override void Draw(LevelEditorRenderContext context)
    {
        handlesUsed = 0;
        if (Attach is null || Attach.IsDisposed || Shape is not { } shape || !context.IsActorVisible(Attach)) return;
        Prune();
        Matrix4x4 localToWorld = Attach.ShapeComponent.LocalToWorld;
        Vector3 World(Vector3 point) => Vector3.Transform(point, localToWorld);
        var primitives = context.UIPrimitives;
        for (int p = 0; p < shape.Pieces.Count; p++)
        {
            var piece = shape.Pieces[p];
            bool active = p == ActivePiece;
            foreach (var (a, b) in piece.Edges()) primitives.AddLine(World(piece.Points[a]), World(piece.Points[b]), active ? ActiveEdgeColor : EdgeColor, BatchedPrimitives.NoHitId);
            if (active && !IsDragging)
            {
                foreach (var (a, b) in piece.Edges())
                {
                    Vector3 middle = World((piece.Points[a] + piece.Points[b]) / 2);
                    DrawBox(context, middle, IsHovered(VolumeHandleKind.Edge, p, a, b) ? PointSize : AddSize, AddColor, Handle(context, VolumeHandleKind.Edge, p, a, b));
                }
                for (int f = 0; f < piece.FaceCount; f++)
                {
                    Vector3 center = World(piece.FaceCenter(f));
                    DrawBox(context, center, IsHovered(VolumeHandleKind.Face, p, f) ? PointSize : AddSize, AddColor, Handle(context, VolumeHandleKind.Face, p, f));
                }
            }
        }
        //(points over the middles, so a point is what's grabbed where they meet)
        for (int p = 0; p < shape.Pieces.Count; p++)
        {
            var piece = shape.Pieces[p];
            for (int i = 0; i < piece.Points.Count; i++)
            {
                bool isSelected = selected.Contains((p, i));
                Vector4 color = isSelected ? SelectedColor : piece.IsCorner(i) ? CornerColor : InnerPointColor;
                float size = isSelected || IsHovered(VolumeHandleKind.Vertex, p, i) ? SelectedPointSize : PointSize;
                DrawBox(context, World(piece.Points[i]), size, color, Handle(context, VolumeHandleKind.Vertex, p, i));
            }
        }
        if (dragFace < 0 && SelectionCenter(shape) is { } centerLocal)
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
        foreach (var (p, i) in selected) sum += shape.Pieces[p].Points[i];
        return sum / selected.Count;
    }

    /// <summary>The directions points are moved along: the volume's own axes in local coordinates (as the transform widget's are), else the world's</summary>
    private Vector3[] Axes(LevelEditorRenderContext context)
    {
        if (!context.TransformWidget.UseLocalCoords || Attach is null) return [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
        Matrix4x4 m = Attach.ShapeComponent.LocalToWorld;
        return [Direction(Vector3.TransformNormal(Vector3.UnitX, m), Vector3.UnitX), Direction(Vector3.TransformNormal(Vector3.UnitY, m), Vector3.UnitY),
            Direction(Vector3.TransformNormal(Vector3.UnitZ, m), Vector3.UnitZ)];
    }

    private static Vector3 Direction(Vector3 v, Vector3 fallback) => v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : fallback;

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
    //what the drag started from: the shape before it (before any point it added), the shape it changes (with that point), the dragged points'
    //positions, and the volume's world-to-local transform
    private VolumeShape dragStartShape, dragBaseShape;
    private Dictionary<(int Piece, int Point), Vector3> dragStartPoints;
    private Matrix4x4 dragWorldToLocal;
    private string dragDescription;
    //across the view: the plane through the grabbed point facing the viewer, and where on it it was grabbed
    private Vector3 dragGrab, dragPlaneNormal;
    //along an arrow, or a face's normal: which arrow (or -1), where along the line the mouse ray first passed
    private int dragAxis = -1;
    private Vector3 dragAxisOrigin, dragAxisDirection;
    private float dragStartAlong;
    private Vector3[] dragAxes;
    //extruding: the face (or -1) and piece, and how far it moves in the volume's space for a unit in the world's
    private int dragFace = -1, dragPiece;
    private float dragLocalPerWorld;

    /// <summary>
    /// A press on one of its handles: selects what was pressed, and starts dragging the selection (Ctrl toggles a point's selection without dragging,
    /// Shift adds it), or with Alt on a face's handle, extruding the face. Returns whether the press was its own
    /// </summary>
    public bool Press(LevelEditorRenderContext context, VolumeHandleHitProxy handle, int x, int y, ModifierKeys modifiers)
    {
        if (Attach is null || Attach.IsReadOnly || Shape is not { } shape) return false;
        if (handle.Kind is not VolumeHandleKind.Axis && handle.Piece >= shape.Pieces.Count) return true;
        (Vector3 rayOrigin, Vector3 rayDirection) = context.GetPixelRay(x, y);
        Matrix4x4 localToWorld = Attach.ShapeComponent.LocalToWorld;
        if (!Matrix4x4.Invert(localToWorld, out dragWorldToLocal)) return true;
        dragStartShape = shape;
        dragAxis = -1;
        dragFace = -1;
        switch (handle.Kind)
        {
            case VolumeHandleKind.Vertex:
            {
                if (handle.A >= shape.Pieces[handle.Piece].Points.Count) return true;
                var point = (handle.Piece, handle.A);
                ActivePiece = handle.Piece;
                if (modifiers.HasFlag(ModifierKeys.Control))
                {
                    if (!selected.Remove(point)) selected.Add(point);
                    Changed?.Invoke();
                    return true;
                }
                //(a selected point drags the selection as it is)
                if (!selected.Contains(point))
                {
                    if (!modifiers.HasFlag(ModifierKeys.Shift)) selected.Clear();
                    selected.Add(point);
                }
                dragGrab = Vector3.Transform(shape.Pieces[handle.Piece].Points[handle.A], localToWorld);
                dragDescription = "Move volume points";
                break;
            }
            case VolumeHandleKind.Face when modifiers.HasFlag(ModifierKeys.Alt):
            {
                var piece = shape.Pieces[handle.Piece];
                if (handle.A >= piece.FaceCount) return true;
                ActivePiece = dragPiece = handle.Piece;
                dragFace = handle.A;
                Vector3 normal = Vector3.TransformNormal(piece.FaceNormal(handle.A), localToWorld);
                if (!(normal.LengthSquared() > 1e-12f)) return true;
                dragLocalPerWorld = 1 / normal.Length();
                dragAxisDirection = Vector3.Normalize(normal);
                dragAxisOrigin = Vector3.Transform(piece.FaceCenter(handle.A), localToWorld);
                if (SplineTangentDrag.AxisDistance(dragAxisOrigin, dragAxisDirection, rayOrigin, rayDirection) is not { } along)
                {
                    dragFace = -1;
                    return true;
                }
                dragStartAlong = along;
                dragDescription = "Extrude volume face";
                break;
            }
            case VolumeHandleKind.Edge or VolumeHandleKind.Face:
            {
                var piece = shape.Pieces[handle.Piece];
                VolumePiece withPoint;
                int added;
                if (handle.Kind is VolumeHandleKind.Edge)
                {
                    if (handle.A >= piece.Points.Count || handle.B >= piece.Points.Count) return true;
                    withPoint = piece.WithPointOnEdge(handle.A, handle.B, out added);
                }
                else
                {
                    if (handle.A >= piece.FaceCount) return true;
                    withPoint = piece.WithPointOnFace(handle.A, out added);
                }
                if (withPoint is null) return true;
                //(on the piece, so it changes nothing until it's dragged out)
                Attach.RestoreShape(shape.With(handle.Piece, withPoint));
                ActivePiece = handle.Piece;
                //(the new point is added after the piece's others, so the selected points keep their numbers; Shift or Ctrl adds it to them)
                if (!modifiers.HasFlag(ModifierKeys.Shift) && !modifiers.HasFlag(ModifierKeys.Control)) selected.Clear();
                selected.Add((handle.Piece, added));
                dragGrab = Vector3.Transform(withPoint.Points[added], localToWorld);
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
        if (dragAxis < 0 && dragFace < 0)
        {
            dragAxes = Axes(context);
            dragPlaneNormal = context.Camera.CameraForward;
            //where the press's ray meets the plane, so the point doesn't jump to the mouse
            if (RayPlane(rayOrigin, rayDirection, dragGrab, dragPlaneNormal) is { } grabbed) dragGrab = grabbed;
        }
        dragBaseShape = Attach.Shape;
        dragStartPoints = selected.ToDictionary(p => p, p => dragBaseShape.Pieces[p.Piece].Points[p.Point]);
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
        var widget = context.TransformWidget;
        bool snap = widget.TranslateSnapEnabled && widget.TranslateSnapValue > 0;
        if (dragFace >= 0)
        {
            if (SplineTangentDrag.AxisDistance(dragAxisOrigin, dragAxisDirection, rayOrigin, rayDirection) is not { } along) return;
            float distance = along - dragStartAlong;
            if (snap) distance = MathF.Round(distance / widget.TranslateSnapValue) * widget.TranslateSnapValue;
            //(not extruded at all, it's as it was; a move that would make it cross itself is left where it last was)
            if (MathF.Abs(distance) < 1e-3f)
            {
                Attach.RestoreShape(dragBaseShape);
                selected.Clear();
                return;
            }
            if (dragBaseShape.Pieces[dragPiece].Extruded(dragFace, distance * dragLocalPerWorld, out int[] moved) is not { } extruded) return;
            Attach.RestoreShape(dragBaseShape.With(dragPiece, extruded));
            selected.Clear();
            foreach (int point in moved) selected.Add((dragPiece, point));
            return;
        }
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
        if (snap)
        {
            Vector3 snapped = Vector3.Zero;
            foreach (Vector3 axis in dragAxes) snapped += axis * MathF.Round(Vector3.Dot(move, axis) / widget.TranslateSnapValue) * widget.TranslateSnapValue;
            move = snapped;
        }
        Vector3 localMove = Vector3.TransformNormal(move, dragWorldToLocal);
        var pieces = dragBaseShape.Pieces.ToList();
        foreach (var group in dragStartPoints.GroupBy(p => p.Key.Piece))
        {
            //(a move that would make a piece cross or touch itself, or go flat, is left where it last was)
            if (pieces[group.Key].Moved(group.ToDictionary(p => p.Key.Point, p => p.Value + localMove)) is not { } moved) return;
            pieces[group.Key] = moved;
        }
        Attach.RestoreShape(new VolumeShape(pieces));
    }

    public void EndDrag(DragEndReason reason = DragEndReason.Completed)
    {
        if (!IsDragging) return;
        IsDragging = false;
        dragAxis = -1;
        dragFace = -1;
        if (Attach is not null && !Attach.IsDisposed && Attach.Shape != dragStartShape)
        {
            //restored while still dragging, so the editor doesn't record it as an edit
            if (reason is DragEndReason.Cancelled) Attach.RestoreShape(dragStartShape);
            else OnEditComplete?.Invoke(Attach, dragStartShape, Attach.Shape, dragDescription);
        }
        dragStartShape = dragBaseShape = null;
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
        foreach (var group in selected.GroupBy(p => p.Piece))
        {
            if (shape.Pieces[group.Key].Without(group.Select(p => p.Point)) is not { } remaining)
                return (null, shape.Pieces.Count > 1
                    ? $"Deleting those points would leave piece {group.Key + 1} crossing itself, or flat. Delete the piece instead."
                    : "Deleting those points would leave the volume crossing itself, or flat.");
            result = result.With(group.Key, remaining);
        }
        return (result, null);
    }

    /// <summary>The shape with a copy of the active piece added, which is then the active piece, with all its points selected (to be dragged away)</summary>
    public VolumeShape WithActivePieceCopied()
    {
        if (Shape is not { } shape || ActivePiece >= shape.Pieces.Count) return null;
        return shape.With(shape.Pieces.Count, shape.Pieces[ActivePiece].Copy());
    }

    /// <summary>After <see cref="WithActivePieceCopied"/> is applied: makes the copy active and selects it</summary>
    public void SelectLastPiece()
    {
        if (Shape is not { } shape || shape.Pieces.Count == 0) return;
        ActivePiece = shape.Pieces.Count - 1;
        SelectActivePiece();
    }

    /// <summary>The shape with the face the two selected points are on split between them (<see cref="VolumePiece.WithFaceSplit"/>), or why it can't be</summary>
    public (VolumeShape Shape, string Refusal, int Piece, int[] Map) WithFaceSplit()
    {
        if (Shape is not { } shape || selected.Count != 2 || selected.Select(p => p.Piece).Distinct().Count() != 1)
            return (null, "Select two points of one piece, on the edge of the face to split.", 0, null);
        var (first, second) = (selected.First(), selected.Last());
        var split = shape.Pieces[first.Piece].WithFaceSplit(first.Point, second.Point, out string refusal, out int[] map);
        return split is null ? (null, refusal, 0, null) : (shape.With(first.Piece, split), null, first.Piece, map);
    }

    /// <summary>After an edit renumbered <paramref name="piece"/>'s points (<paramref name="map"/>, -1 for one that's gone): keeps the same points selected</summary>
    public void RenumberSelection(int piece, int[] map)
    {
        var renumbered = selected.Select(p => p.Piece != piece ? p : p.Point < map.Length && map[p.Point] >= 0 ? (piece, map[p.Point]) : (-1, -1)).Where(p => p.Item1 >= 0).ToList();
        selected.Clear();
        selected.UnionWith(renumbered);
        Changed?.Invoke();
    }

    /// <summary>The shape without the active piece, or why it can't be removed</summary>
    public (VolumeShape Shape, string Refusal) WithoutActivePiece()
    {
        if (Shape is not { } shape || ActivePiece >= shape.Pieces.Count) return (null, "There's no piece to delete.");
        if (shape.Pieces.Count == 1) return (null, "A volume needs at least one piece.");
        return (shape.Without(ActivePiece), null);
    }

    #endregion
}
