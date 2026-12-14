using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace LegendaryExplorer.Tools.LevelEditor;

public class BrushComponentProxy : PrimitiveComponentProxy
{
    /// <summary>How opaque a volume's faces are when volumes are drawn solid</summary>
    public const float FaceOpacity = 0.25f;

    /// <summary>The hulls it's drawn with: its BrushAggGeom's, or a pending shape edit's</summary>
    public VolumeShape Shape { get; private set; }

    //the shape it was loaded or last committed with
    private VolumeShape cleanShape;

    /// <summary>Whether its shape has been edited since it was loaded or committed</summary>
    public bool IsShapeDirty => Shape != cleanShape;

    /// <summary>After a commit: its shape is the committed one</summary>
    internal void MarkShapeClean() => cleanShape = Shape;

    //its hulls' triangles: drawn in wireframe, and see-through when volumes are solid (one vertex per corner of each triangle, for its face's normal)
    private Mesh<WorldVertex> wire, faces;
    // The bounds of its hulls' vertices, in its own space, as the drawn mesh's are; null if it has none
    private BoxSphereBounds? hullBounds;
    //the color its meshes were made in, and the settings' colors it was found from (VolumeColors.Generation)
    private System.Windows.Media.Color color;
    private int colorGeneration = -1;

    /// <param name="previewProperties">For a draft's component: its values, which <paramref name="componentExport"/> (a stand-in) doesn't have</param>
    public BrushComponentProxy(MeshRenderContext context, ExportEntry componentExport, ActorProxy parent, PropertyCollection previewProperties = null)
        : base(context, componentExport, parent, previewProperties)
    {
        SetShape(VolumeShape.Read(Properties.GetProp<StructProperty>("BrushAggGeom")));
        cleanShape = Shape;
    }

    /// <summary>Draws it with <paramref name="shape"/>'s hulls</summary>
    public void SetShape(VolumeShape shape)
    {
        Shape = shape;
        var box = new Box();
        foreach (var hull in shape.Hulls)
        {
            foreach (Vector3 vertex in hull.Points) box.Add(vertex);
        }
        hullBounds = box.IsValid > 0 ? new BoxSphereBounds(box) : null;
        RebuildMeshes();
    }

    private void RebuildMeshes()
    {
        wire?.Dispose();
        faces?.Dispose();
        wire = faces = null;
        //(there's nothing to draw it with without a device)
        if (RenderContext.Device is null || Actor is null) return;
        color = VolumeColors.For(Actor);
        colorGeneration = VolumeColors.Generation;
        Vector4 wireColor = VolumeColors.ToVector(color), faceColor = VolumeColors.ToVector(color, FaceOpacity);
        var wireVertices = new List<WorldVertex>();
        var wireTriangles = new List<Triangle>();
        var faceVertices = new List<WorldVertex>();
        var faceTriangles = new List<Triangle>();
        foreach (var hull in Shape.Hulls)
        {
            uint first = (uint)wireVertices.Count;
            foreach (Vector3 point in hull.Points) wireVertices.Add(new WorldVertex(point, Vector4.Zero, Vector2.Zero) { Color = wireColor });
            Vector3 center = hull.Center;
            var triangles = hull.Triangles;
            for (int i = 0; i + 2 < triangles.Count; i += 3)
            {
                wireTriangles.Add(new Triangle(first + (uint)triangles[i], first + (uint)triangles[i + 1], first + (uint)triangles[i + 2]));
                Vector3 a = hull.Points[triangles[i]], b = hull.Points[triangles[i + 1]], c = hull.Points[triangles[i + 2]];
                Vector3 normal = Vector3.Cross(c - a, b - a);
                if (normal.LengthSquared() == 0) continue;
                normal = Vector3.Normalize(normal);
                //(outward, whatever a stored hull's winding)
                if (Vector3.Dot(normal, a - center) < 0) normal = -normal;
                uint start = (uint)faceVertices.Count;
                foreach (Vector3 corner in (ReadOnlySpan<Vector3>)[a, b, c])
                    faceVertices.Add(new WorldVertex(corner, new Vector4(normal, 0), Vector2.Zero) { Color = faceColor });
                faceTriangles.Add(new Triangle(start, start + 1, start + 2));
            }
        }
        if (wireTriangles.Count == 0) return;
        wire = new Mesh<WorldVertex>(RenderContext.Device, wireTriangles, wireVertices) { LocalToWorld = LocalToWorld };
        if (faceTriangles.Count > 0) faces = new Mesh<WorldVertex>(RenderContext.Device, faceTriangles, faceVertices) { LocalToWorld = LocalToWorld };
    }

    /// <summary>
    /// Drawn with translucency, once a frame and over the lit scene: its outline, and its faces if volumes are drawn solid
    /// (<see cref="LevelEditorRenderContext.SolidVolumes"/>)
    /// </summary>
    public override void Render(MeshRenderContext context, RenderPass pass)
    {
        if (pass is not RenderPass.Translucent || !context.IsComponentVisible(this)) return;
        if (colorGeneration != VolumeColors.Generation && Actor is not null && VolumeColors.For(Actor) != color) RebuildMeshes();
        colorGeneration = VolumeColors.Generation;
        if (wire is null) return;
        context.RenderFlags |= MeshRenderContext.ShaderFlags.VertexColored;
        context.RenderMeshAsWireframe(wire);
        if (faces is not null && context is LevelEditorRenderContext { SolidVolumes: true }) context.RenderVolumeFaces(faces);
        context.RenderFlags &= ~MeshRenderContext.ShaderFlags.VertexColored;
    }

    public override void UpdateLocalToWorld()
    {
        base.UpdateLocalToWorld();
        UpdateSelfLocalToWorld();
    }

    /// <summary>The bounds of the brush's convex elements (BrushAggGeom). Cooked brush models have no polygons</summary>
    public override BoxSphereBounds GetBounds() => hullBounds is { } bounds ? bounds.TransformBy(LocalToWorld) : base.GetBounds();

    private void UpdateSelfLocalToWorld()
    {
        if (wire is not null) wire.LocalToWorld = LocalToWorld;
        if (faces is not null) faces.LocalToWorld = LocalToWorld;
    }

    protected override void Dispose(bool disposing)
    {
        wire?.Dispose();
        faces?.Dispose();
        base.Dispose(disposing);
    }
}
