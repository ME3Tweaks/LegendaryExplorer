using System;
using System.Collections.Generic;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// What an actor is attached to, and how: its Base, which carries it along when it moves in game. Where it is relative to its base isn't here, since that
/// follows from where the two are, and is worked out by the commit (<see cref="AttachmentCommit"/>)
/// </summary>
/// <param name="Base">The actor it's attached to; empty for none</param>
/// <param name="Component">For one attached to a bone: its base's skeletal mesh component that has the bone (BaseSkelComponent). Otherwise null</param>
/// <param name="Bone">The bone (BaseBoneName), or None</param>
/// <param name="HardAttach">bHardAttach: it turns about its base as its base turns, rather than keeping its offset in the world's axes</param>
/// <param name="IgnoreBaseRotation">bIgnoreBaseRotation: its own rotation stays as it is when its base turns</param>
public sealed record ActorAttachment(ActorId Base, ExportEntry Component, NameReference Bone, bool HardAttach, bool IgnoreBaseRotation)
{
    public bool IsAttached => !Base.IsEmpty;

    /// <summary>Not attached. Its flags are left as they are, as AActor::SetBase leaves them</summary>
    public ActorAttachment Detached() => this with { Base = default, Component = null, Bone = NameReference.None };

    /// <summary>Attached to <paramref name="baseActor"/> itself rather than to a bone, and hard, as UE3's editor attaches actors</summary>
    public ActorAttachment To(ActorProxy baseActor) => Detached() with { Base = baseActor.Id, HardAttach = true };

    /// <summary>Why <paramref name="actor"/>'s attachment can't be changed at all (nor can it be detached), or null</summary>
    public static string EditRefusal(ActorProxy actor)
    {
        if (!actor.IsAttachable) return "Cannot attach to an actor in a different file.";
        if (actor.OwningFile is not { IsReadOnly: false }) return OpenLevelFile.ReadOnlyRefusalOf(actor.OwningFile);
        return actor.PendingDeletion is not null ? "It's being deleted." : null;
    }

    /// <summary>
    /// Why <paramref name="actor"/> can't be attached to any actor, or null. AActor::SetBase doesn't attach one that can't move to one that can, and
    /// attaching it to one that can't either would do nothing
    /// </summary>
    public static string AttachRefusal(ActorProxy actor) => EditRefusal(actor)
        ?? (actor.CanMoveInGame ? null : "It can't move in game (it's bStatic, or not bMovable), so it can't follow another actor.");

    /// <summary>Why nothing can be attached to <paramref name="baseActor"/>, or null</summary>
    public static string BaseRefusal(ActorProxy baseActor) => !baseActor.IsAttachable ? "Cannot attach to an actor in a different file."
        : baseActor.CanCarryActors ? null : "It can't move in game (it's bStatic, or not bMovable), so attaching something to it would do nothing.";

    /// <summary>Why <paramref name="actor"/> can't be attached to <paramref name="baseActor"/>, or null</summary>
    public static string Refusal(ActorProxy actor, ActorProxy baseActor)
    {
        if (actor == baseActor) return "An actor can't be attached to itself.";
        if ((AttachRefusal(actor) ?? BaseRefusal(baseActor)) is { } refusal) return refusal;
        if (actor.OwningFile != baseActor.OwningFile) return "Cannot attach to an actor in a different file.";
        //(a cycle already in the package, which doesn't include the actor, would never end)
        var above = new HashSet<ActorProxy>();
        for (var next = baseActor.Base; next is not null && above.Add(next); next = next.Base)
            if (next == actor) return $"{baseActor.ActorName} is attached to {actor.ActorName}, so it can't be the other way round too.";
        return null;
    }

    /// <summary>
    /// The skeletal mesh components of <paramref name="baseActor"/> whose bones something can be attached to. A component that follows another's animation
    /// (ParentAnimComponent) has no pose of its own, so AActor::SetBase attaches to the one it follows. An uncommitted actor has none to refer to yet
    /// </summary>
    public static IEnumerable<SkeletalMeshComponentProxy> ComponentsWithBones(ActorProxy baseActor) => baseActor.IsDraft ? []
        : baseActor.Components.OfType<SkeletalMeshComponentProxy>().Where(c => !c.IsStandIn && c.Export.Parent == baseActor.Export && !c.FollowsAnotherPose && c.Bones.Count > 0);
}

/// <summary>An edit of what an actor's attached to, as one undo step</summary>
public sealed class AttachmentAction(ActorProxy actor, ActorAttachment before, ActorAttachment after) : IUndoAction
{
    private readonly ActorRef subject = new(actor);

    public string Description { get; } = Describe(actor, before, after);
    public bool IsOrphaned => subject.IsOrphaned;
    public IReadOnlyCollection<ActorId> Subjects => [subject.Id];
    public IEnumerable<AssetReference> Assets => [];
    public void Undo() => subject.View.SetAttachment(before);
    public void Redo() => subject.View.SetAttachment(after);

    private static string Describe(ActorProxy actor, ActorAttachment before, ActorAttachment after)
    {
        if (!after.IsAttached) return $"Detach {actor.HistoryName}";
        return after.Base == before.Base ? $"Edit attachment of {actor.HistoryName}"
            : $"Attach {actor.HistoryName} to {actor.Editor?.RenderContext.Registry.NameOf(after.Base)}";
    }
}

/// <summary>Finds actors' bases among views, for resolving many attachments at once (<see cref="ActorProxy.ResolveAttachment(AttachmentLookup)"/>)</summary>
internal sealed class AttachmentLookup(IReadOnlyCollection<ActorProxy> actors)
{
    private readonly Dictionary<ExportEntry, ActorProxy> byExport = ActorProxy.BuildExportLookup(actors);
    private Dictionary<ActorId, ActorProxy> byId;

    public ActorProxy Find(ExportEntry export) => byExport.GetValueOrDefault(export);

    //only for uncommitted attachments, whose base may have no export
    public ActorProxy Find(ActorId id)
    {
        if (byId is null)
        {
            byId = new Dictionary<ActorId, ActorProxy>(actors.Count);
            foreach (var actor in actors) byId.TryAdd(actor.Id, actor);
        }
        return byId.GetValueOrDefault(id);
    }
}
