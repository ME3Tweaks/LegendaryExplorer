using System.Collections.Generic;
using System.Linq;
using LegendaryExplorer.Misc;
using LegendaryExplorerCore.Misc;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>A place on its base an actor can be attached to: one of its bones, or the actor itself (<see cref="Bone"/> None)</summary>
public sealed record AttachmentPoint(ExportEntry Component, NameReference Bone, string Label);

/// <summary>What the selected actor's attached to and what's attached to it, for the details panel, whose edits each attach or detach one actor</summary>
public sealed class AttachmentDetails : NotifyPropertyChangedBase
{
    private ActorProxy actor;
    //set while the lists are refreshed, which makes a ComboBox set its selection
    private bool refreshing;

    /// <summary>The selected actor, or null if there isn't one</summary>
    public ActorProxy Actor
    {
        get => actor;
        internal set
        {
            actor = value;
            Refresh();
        }
    }

    /// <summary>Whether there's anything to show: it's attached, could be, or has or could have actors attached to it. (World geometry mostly has neither)</summary>
    public bool IsShown => Actor is { IsAttachable: true } && (IsAttached || HasAttached || Actor.CanMoveInGame);

    public bool IsAttached => Actor?.Attachment.IsAttached == true;

    /// <summary>The view of what it's attached to, or null if it isn't attached, or that isn't in the scene</summary>
    public ActorProxy Base => Actor?.Base;

    public string BaseLabel => !IsAttached ? "Nothing" : Base?.ActorName
        ?? $"{Actor.Editor.RenderContext.Registry.NameOf(Actor.Attachment.Base) ?? "An actor that can't be found"} (not in the scene)";

    public string BaseDetail => Base?.DisplayText;

    /// <summary>Why its attachment can't be edited, or it can't be attached to anything, or null</summary>
    public string Refusal => Actor is null ? null : ActorAttachment.AttachRefusal(Actor);
    public bool CanAttach => Actor is not null && Refusal is null;
    public bool CanDetach => IsAttached && ActorAttachment.EditRefusal(Actor) is null;

    /// <summary>Why nothing can be attached to it, or null</summary>
    public string CarryRefusal => Actor is null ? null : ActorAttachment.EditRefusal(Actor) ?? ActorAttachment.BaseRefusal(Actor);
    public bool CanCarry => Actor is not null && CarryRefusal is null;

    /// <summary>Whether how it's attached can be changed: not if its base isn't in the scene, since where it is relative to that isn't known</summary>
    public bool CanEditSettings => CanDetach && Base is not null;

    /// <summary>The places on its base it can be attached to</summary>
    public ObservableCollectionExtended<AttachmentPoint> Points { get; } = [];
    public bool HasPoints => Points.Count > 1;

    public AttachmentPoint Point
    {
        get => IsAttached ? Points.FirstOrDefault(p => p.Component == Actor.Attachment.Component && p.Bone == Actor.Attachment.Bone) : null;
        set
        {
            if (refreshing || value is null || !CanEditSettings) return;
            Actor.EditAttachment(Actor.Attachment with { Component = value.Component, Bone = value.Bone });
        }
    }

    public bool HardAttach
    {
        get => Actor?.Attachment.HardAttach == true;
        set
        {
            if (CanEditSettings) Actor.EditAttachment(Actor.Attachment with { HardAttach = value });
        }
    }

    public bool IgnoreBaseRotation
    {
        get => Actor?.Attachment.IgnoreBaseRotation == true;
        set
        {
            if (CanEditSettings) Actor.EditAttachment(Actor.Attachment with { IgnoreBaseRotation = value });
        }
    }

    /// <summary>Whether <see cref="HardAttach"/> does anything: an actor attached to a bone always turns about it</summary>
    public bool IsHardAttachUsed => CanEditSettings && Actor.Attachment.Component is null;

    /// <summary>What's attached to it</summary>
    public ObservableCollectionExtended<ActorProxy> Attached { get; } = [];
    public bool HasAttached => Attached.Count > 0;
    /// <summary>Whether they can be detached, which they can be from one nothing more can be attached to</summary>
    public bool CanDetachAttached => Actor is not null && ActorAttachment.EditRefusal(Actor) is null;

    /// <summary>Attaches <paramref name="other"/> to it, or detaches it if it already is (a click in the viewport)</summary>
    internal void ToggleAttached(ActorProxy other) =>
        other.EditAttachment(other.Base == Actor ? other.Attachment.Detached() : other.Attachment.To(Actor));

    /// <summary>Why <paramref name="other"/> can't be attached to it, or detached if it already is, or null</summary>
    internal string ToggleRefusal(ActorProxy other) => other.Base == Actor ? ActorAttachment.EditRefusal(other) : ActorAttachment.Refusal(other, Actor);

    /// <summary>Shows it as it is now, after any change to it or to what's in the scene</summary>
    public void Refresh()
    {
        refreshing = true;
        try
        {
            var points = PointsOn(Base);
            if (!Points.SequenceEqual(points)) Points.ReplaceAll(points);
            var attached = Actor?.Attached.OrderBy(a => a.SortIndex).ToList() ?? [];
            if (!Attached.SequenceEqual(attached)) Attached.ReplaceAll(attached);
            OnPropertyChanged("");
        }
        finally { refreshing = false; }
    }

    private List<AttachmentPoint> PointsOn(ActorProxy baseActor)
    {
        if (baseActor is null) return [];
        var points = new List<AttachmentPoint> { new(null, NameReference.None, "The actor itself") };
        var components = ActorAttachment.ComponentsWithBones(baseActor).ToList();
        foreach (var component in components)
            points.AddRange(component.Bones.Select(bone =>
                new AttachmentPoint(component.Export, bone, components.Count > 1 ? $"{bone.Instanced} ({component.Export.ObjectName.Instanced})" : bone.Instanced)));
        // One the preview can't offer (its mesh couldn't be loaded, or no longer has the bone) is still shown
        if (Actor.Attachment is { Component: { } attachedTo, Bone: var name } && !points.Any(p => p.Component == attachedTo && p.Bone == name))
            points.Add(new(attachedTo, name, $"{name.Instanced} ({attachedTo.ObjectName.Instanced})"));
        return points;
    }
}
