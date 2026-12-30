using System;
using System.Numerics;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// An arrow over the scene from each selected actor to what it's attached to, and from each actor attached to it. They point at the base, or at the bone an
/// actor's attached to
/// </summary>
public class AttachmentArrows : UIElement
{
    private static readonly Vector4 ArrowColor = new(0.2f, 0.9f, 1, 1);
    //an arrow from or to an actor that isn't shown
    private static readonly Vector4 HiddenColor = ArrowColor with { W = 0.4f };
    //sizes in pixels
    private const float HeadLength = 16, HeadRadius = 5;

    public override void Draw(LevelEditorRenderContext context)
    {
        foreach (var actor in context.SelectedActors)
        {
            DrawArrow(context, actor);
            foreach (var attached in actor.Attached)
            {
                //(a selected one's is drawn as its own)
                if (!context.IsActorSelected(attached)) DrawArrow(context, attached);
            }
        }
    }

    private static void DrawArrow(LevelEditorRenderContext context, ActorProxy attached)
    {
        if (!attached.HasSpatialRepresentation || attached.AttachmentPoint is not { } tip) return;
        Vector3 start = attached.LocalToWorld.Translation;
        Vector3 direction = tip - start;
        float length = direction.Length();
        //(an actor can be right where it's attached)
        if (length < 0.01f) return;
        direction /= length;
        Vector4 color = context.IsActorVisible(attached) && context.IsActorVisible(attached.Base) ? ArrowColor : HiddenColor;
        float head = 0;
        //(the head has no size on screen behind the camera)
        if (context.WorldToPixel(tip, out _))
        {
            float pixel = context.WorldUnitsPerPixel(tip);
            head = MathF.Min(HeadLength * pixel, length / 2);
            DrawCone(context, tip - direction * head, direction, head, HeadRadius * pixel, color, BatchedPrimitives.NoHitId);
        }
        context.UIPrimitives.AddLine(start, tip - direction * head, color, BatchedPrimitives.NoHitId);
    }
}
