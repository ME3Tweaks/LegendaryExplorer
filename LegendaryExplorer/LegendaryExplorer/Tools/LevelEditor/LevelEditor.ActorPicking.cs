using System.Windows;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>Picking actors in the viewport for what's being edited (<see cref="ActorPicker"/>), in place of selecting them</summary>
public partial class LevelEditor
{
    private ActorPicker picking;

    public bool IsPickingActors => picking is not null;

    private string pickPrompt;
    /// <summary>What to click, shown over the viewport while picking</summary>
    public string PickPrompt
    {
        get => pickPrompt;
        private set => SetProperty(ref pickPrompt, value);
    }

    private string pickStatus;
    /// <summary>The actor under the cursor while picking, and why it can't be picked if it can't</summary>
    public string PickStatus
    {
        get => pickStatus;
        private set => SetProperty(ref pickStatus, value);
    }

    /// <summary>Starts picking actors with <paramref name="picker"/>, in place of placing an actor or sculpting, if the scene can be changed now</summary>
    internal void BeginActorPicking(ActorPicker picker)
    {
        if (!CanMutateScene) return;
        CancelViewportDrag();
        EndPlacement();
        EndSculpting();
        picking = picker;
        //(the scene may become busy while picking)
        RenderContext.Picker = picker with { Refusal = actor => SceneMutationRefusal ?? picker.Refusal(actor) };
        UpdateActorPicking();
        NotifyActorPicking();
    }

    internal void EndActorPicking()
    {
        if (picking is null) return;
        picking = null;
        RenderContext.Picker = null;
        NotifyActorPicking();
    }

    internal void EndActorPicking_Click(object sender, RoutedEventArgs e) => EndActorPicking();

    /// <summary>Each frame, and when the selection changes: ends picking for something that can no longer be edited, and says what's under the cursor</summary>
    private void UpdateActorPicking()
    {
        if (picking is null) return;
        if (!picking.IsCurrent())
        {
            EndActorPicking();
            return;
        }
        PickPrompt = picking.Prompt();
        PickStatus = RenderContext.HoveredPick is not var (actor, refusal) ? "No actor under the cursor"
            : $"{actor.ActorName} ({actor.OwningFileName})" + (refusal is not null ? $": {refusal}" : picking.IsPicked(actor) ? " - picked" : "");
    }

    private void NotifyActorPicking()
    {
        OnPropertyChanged(nameof(IsPickingActors));
        OnPropertyChanged(nameof(IsPickingDecalFilter));
        OnPropertyChanged(nameof(IsPickingBase));
        OnPropertyChanged(nameof(IsPickingAttached));
    }
}
