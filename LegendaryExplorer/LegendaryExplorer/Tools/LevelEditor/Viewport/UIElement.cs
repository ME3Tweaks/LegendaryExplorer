using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.Collections;
using System;
using System.Numerics;
using Rotator = LegendaryExplorerCore.Unreal.BinaryConverters.Rotator;

namespace LegendaryExplorer.Tools.LevelEditor;

public class UIElement
{
    //we assume that begindraw has already been called
    public virtual void Draw(LevelEditorRenderContext context)
    {

    }

    /// <summary>A cone over the scene, from the middle of its base towards <paramref name="direction"/></summary>
    protected static void DrawCone(LevelEditorRenderContext context, Vector3 baseCenter, Vector3 direction, float length, float radius, Vector4 color, int hitId)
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
}
