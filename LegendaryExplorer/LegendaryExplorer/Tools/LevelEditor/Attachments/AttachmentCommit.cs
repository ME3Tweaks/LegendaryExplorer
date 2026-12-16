using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// Writes what a file's actors are attached to (<see cref="ActorAttachment"/>), as AActor::SetBase leaves it: the actor's Base, BaseSkelComponent and
/// BaseBoneName, its base's Attached, and where it is relative to its base. That's RelativeLocation and RelativeRotation, which the game places it by once its
/// base moves, so they're also written again for an attached actor that was moved, or whose base was, as UE3's editor does when it saves
/// (AActor::EditorUpdateBase). Checked against LE1-LE3's shipping levels
/// </summary>
internal static class AttachmentCommit
{
    /// <summary>
    /// Writes them, once everything else of the file's actors is written (so every base has an export), but before its deleted ones are deleted, which blanks
    /// the attachment of what's left. Only the package is changed
    /// </summary>
    /// <param name="skipped">Actors the commit doesn't write</param>
    /// <returns>What gives the views what was written, for once the commit is accepted</returns>
    public static Action Write(OpenLevelFile file, IReadOnlySet<ActorProxy> skipped)
    {
        var written = new List<(ActorProxy View, List<Property> Properties)>();
        var deleted = file.PendingDeletions.SelectMany(d => d.Entries).ToHashSet<IEntry>();
        var views = new Dictionary<ExportEntry, ActorProxy>();
        var listsWritten = new HashSet<ExportEntry>();
        foreach (var actor in file.Actors)
        {
            if (actor.Export is null || skipped?.Contains(actor) == true) continue;
            views.TryAdd(actor.Export, actor);
            bool moved = actor.Base is { } over && over.CanCarryActors && (IsMoved(actor) || IsMoved(over));
            if (!actor.IsAttachmentDirty && !moved) continue;

            var properties = actor.Export.GetProperties();
            var values = new List<Property>();
            if (actor.IsAttachmentDirty)
            {
                var previous = properties.GetProp<ObjectProperty>("Base")?.ResolveToEntry(file.Package) as ExportEntry;
                values.AddRange(LinkProperties(actor));
                if (previous != actor.Base?.Export)
                {
                    // One being deleted is left as it was when its deletion was checked (PendingActorDeletion.Revalidate)
                    if (previous is not null && !deleted.Contains(previous) && WriteAttached(previous, list => list.RemoveAll(o => o.Value == actor.Export.UIndex)))
                        listsWritten.Add(previous);
                    if (previous is not null) LeaveShadowGroup(actor.Export, previous);
                    if (actor.Base is { } baseActor && WriteAttached(baseActor.Export, list => AddTo(list, actor.Export.UIndex)))
                        listsWritten.Add(baseActor.Export);
                }
            }
            if (actor.Base is not null && RelativeTo(actor, actor.Base) is var (location, rotation))
            {
                values.Add(CommonStructs.Vector3Prop(location, "RelativeLocation"));
                values.Add(CommonStructs.RotatorProp(rotation, "RelativeRotation"));
            }
            foreach (var value in values) properties.AddOrReplaceProp(value);
            actor.Export.WriteProperties(properties);
            written.Add((actor, values));
        }
        return () =>
        {
            foreach (var (view, values) in written) view.AcceptAttachment(values);
            foreach (var list in listsWritten)
                if (views.TryGetValue(list, out var view)) view.AcceptAttached(list.GetProperty<ArrayProperty<ObjectProperty>>("Attached"));
        };
    }

    private static bool IsMoved(ActorProxy actor) => !actor.IsDraft && actor.EditedTransform != actor.CommittedTransform;

    /// <summary>
    /// An actor's own properties for its uncommitted attachment. One whose base has left the scene (its deletion is pending, or it was an uncommitted actor
    /// that was deleted) is detached. What it isn't attached to is written as blank, since a missing value could be inherited from an archetype
    /// </summary>
    private static IEnumerable<Property> LinkProperties(ActorProxy actor)
    {
        var attachment = actor.Base is null ? actor.Attachment.Detached() : actor.Attachment;
        yield return new ObjectProperty(actor.Base?.Export, "Base");
        yield return new ObjectProperty(attachment.Component, "BaseSkelComponent");
        yield return new NameProperty(attachment.Bone, "BaseBoneName");
        if ((actor.InheritedValue<BoolProperty>("bHardAttach")?.Value ?? false) != attachment.HardAttach)
            yield return new BoolProperty(attachment.HardAttach, "bHardAttach");
        if ((actor.InheritedValue<BoolProperty>("bIgnoreBaseRotation")?.Value ?? false) != attachment.IgnoreBaseRotation)
            yield return new BoolProperty(attachment.IgnoreBaseRotation, "bIgnoreBaseRotation");
    }

    /// <summary>
    /// Where an actor is relative to its base: to the bone, for one attached to a bone. A soft attached one's location is its offset from its base in the
    /// world's axes, though its rotation is relative to its base's all the same. Null if its base is scaled to nothing, so there's no telling
    /// </summary>
    internal static (Vector3 Location, Rotator Rotation)? RelativeTo(ActorProxy actor, ActorProxy baseActor)
    {
        var attachment = actor.Attachment;
        var (own, carrier) = (actor.EditedTransform, baseActor.EditedTransform);
        Matrix4x4 frame = Rigid(carrier.Location, carrier.Rotation);
        bool toBone = attachment.Component is not null && attachment.Bone != NameReference.None;
        if (toBone)
        {
            if (BoneToActor(actor, baseActor) is not { } bone) return null;
            frame = (bone * baseActor.LocalToWorldAt(carrier)).WithoutScaling();
        }
        if (!Matrix4x4.Invert(frame, out var toFrame)) return null;
        var relative = Rigid(own.Location, own.Rotation) * toFrame;
        return (toBone || attachment.HardAttach ? relative.Translation : own.Location - carrier.Location, relative.GetRotator());
    }

    /// <summary>
    /// Where the bone an actor's attached to is in its base. For a bone it was already attached to, where its saved relative transform has it, since the
    /// pose it was attached in may not be the mesh's reference pose
    /// </summary>
    private static Matrix4x4? BoneToActor(ActorProxy actor, ActorProxy baseActor)
    {
        if (actor.SavedRelativeTransform is var (location, rotation)
            && Matrix4x4.Invert(Rigid(location, rotation), out var boneToChild)
            && Matrix4x4.Invert(baseActor.LocalToWorldAt(baseActor.CommittedTransform), out var worldToBase))
            return boneToChild * Rigid(actor.CommittedTransform.Location, actor.CommittedTransform.Rotation) * worldToBase;
        return baseActor.Components.OfType<SkeletalMeshComponentProxy>().FirstOrDefault(c => c.Export == actor.Attachment.Component)?.BoneToActor(actor.Attachment.Bone);
    }

    private static Matrix4x4 Rigid(Vector3 location, Rotator rotation) => ActorUtils.ComposeLocalToWorld(location, rotation, Vector3.One);

    private static bool AddTo(ArrayProperty<ObjectProperty> list, int actor)
    {
        if (list.Any(o => o.Value == actor)) return false;
        list.Add(new ObjectProperty(actor));
        return true;
    }

    //changes an actor's own Attached, if change says it did
    private static bool WriteAttached(ExportEntry actor, Func<ArrayProperty<ObjectProperty>, bool> change)
    {
        var list = actor.GetProperty<ArrayProperty<ObjectProperty>>("Attached") ?? new ArrayProperty<ObjectProperty>("Attached");
        if (!change(list)) return false;
        actor.WriteProperty(list);
        return true;
    }

    /// <summary>
    /// Takes an actor's components out of the shadow group of the base it leaves (<see cref="ActorDeletionPlan.WithoutShadowParent"/>): a bShadowParented
    /// one's are put in its new base's as the game attaches them
    /// </summary>
    private static void LeaveShadowGroup(ExportEntry actor, ExportEntry previous)
    {
        var left = previous.GetChildren().Select(e => e.UIndex).ToHashSet();
        foreach (var component in actor.GetChildren<ExportEntry>())
        {
            var properties = component.GetProperties();
            if (ActorDeletionPlan.WithoutShadowParent(properties, left)) component.WriteProperties(properties);
        }
    }
}
