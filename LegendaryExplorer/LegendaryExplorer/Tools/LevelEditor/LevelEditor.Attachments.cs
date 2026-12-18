using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>Editing what the selected actor's attached to, and what's attached to it</summary>
public partial class LevelEditor
{
    public AttachmentDetails SelectedAttachment { get; } = new();

    void IActorEditorContext.OnAttachmentEdited(IUndoAction action)
    {
        if (!_isApplyingUndoRedo) UndoHistory.Push(action);
    }

    void IActorEditorContext.OnAttachmentChanged() => SelectedAttachment.Refresh();

    /// <summary>The details panel's lists of other actors, once those in the scene have changed</summary>
    private void RefreshActorLists()
    {
        SelectedDecal?.RefreshFilterCandidates();
        SelectedAttachment.Refresh();
    }

    private ActorPicker basePicker;
    /// <summary>Whether a click in the viewport attaches the selected actor to what's clicked, which ends it</summary>
    public bool IsPickingBase
    {
        get => picking is not null && picking == basePicker;
        set => SetAttachmentPicking(value, IsPickingBase, SelectedAttachment.CanAttach, id => basePicker = new ActorPicker
        {
            Prompt = () => $"Click the actor to attach {SelectedAttachment.Actor.ActorName} to.",
            Refusal = actor => ActorAttachment.Refusal(SelectedAttachment.Actor, actor),
            IsPicked = actor => SelectedAttachment.Base == actor,
            Pick = actor =>
            {
                EndActorPicking();
                var attached = SelectedAttachment.Actor;
                if (attached.Base != actor) attached.EditAttachment(attached.Attachment.To(actor));
            },
            IsCurrent = () => SelectedAttachment.CanAttach && SelectedAttachment.Actor.Id == id
        });
    }

    private ActorPicker attachedPicker;
    /// <summary>Whether clicks in the viewport attach actors to the selected one, and detach those that are</summary>
    public bool IsPickingAttached
    {
        get => picking is not null && picking == attachedPicker;
        set => SetAttachmentPicking(value, IsPickingAttached, SelectedAttachment.CanCarry, id => attachedPicker = new ActorPicker
        {
            Prompt = () => $"Click actors to attach them to {SelectedAttachment.Actor.ActorName}. Click one again to detach it.",
            Refusal = SelectedAttachment.ToggleRefusal,
            IsPicked = actor => actor.Base == SelectedAttachment.Actor,
            Pick = SelectedAttachment.ToggleAttached,
            IsCurrent = () => SelectedAttachment.CanCarry && SelectedAttachment.Actor.Id == id
        });
    }

    //(by the actor's id: its view can be replaced while picking goes on)
    private void SetAttachmentPicking(bool value, bool current, bool allowed, Func<ActorId, ActorPicker> picker)
    {
        if (value == current) return;
        if (!value) EndActorPicking();
        else if (allowed) BeginActorPicking(picker(SelectedAttachment.Actor.Id));
        //(a toggle that was refused pops back out)
        NotifyActorPicking();
    }

    internal void SelectAttachedActor(ActorProxy actor)
    {
        if (actor is { IsDisposed: false, IsInScene: true }) ShowSelectionInOutliner([actor], recordHistory: true);
    }

    /// <summary>
    /// Selects the selected actor with what's attached to it, what's attached to that, and so on. It stays the active pivot, which is the last one selected
    /// </summary>
    internal void SelectAllAttached()
    {
        if (SelectedAttachment.Actor is not { } actor) return;
        List<ActorProxy> attached = [.. SelectedAttachment.Attached];
        //(a package can have a cycle in it already)
        var found = new HashSet<ActorProxy>(attached) { actor };
        for (int i = 0; i < attached.Count; i++) attached.AddRange(attached[i].Attached.Where(found.Add));
        attached.Remove(actor);
        ShowSelectionInOutliner([.. attached, actor], recordHistory: true);
    }

    internal void DetachActor(ActorProxy actor)
    {
        if (actor is null) return;
        if ((SceneMutationRefusal ?? ActorAttachment.EditRefusal(actor)) is { } refusal)
        {
            MessageBox.Show(this, refusal, "Detach");
            return;
        }
        actor.EditAttachment(actor.Attachment.Detached());
    }
}
