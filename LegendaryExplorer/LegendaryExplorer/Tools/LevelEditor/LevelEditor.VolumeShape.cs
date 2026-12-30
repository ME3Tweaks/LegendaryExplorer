using System.Windows;
using System.Windows.Input;
using LegendaryExplorer.SharedUI;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>Reshaping the selected volume: its pieces' points are edited in the viewport (<see cref="VolumeShapeGizmo"/>), each edit an undo step</summary>
public partial class LevelEditor
{
    private VolumeShapeGizmo VolumeGizmo => RenderContext.VolumeGizmo;

    public bool IsVolumeSelected => selectedActor is { IsVolume: true };

    /// <summary>Why the selected volume can't be reshaped; null if it can (or none is selected)</summary>
    public string VolumeShapeRefusal => ShapeRefusal(selectedActor);

    private static string ShapeRefusal(ActorProxy actor) => actor is { IsVolume: true } ? actor.ShapeEditRefusal : null;

    //the actor menu's Edit Shape, for the volume it was opened on (UpdateVolumeMenuState)
    public bool MenuShowEditShape { get; private set; }
    public bool MenuCanEditShape { get; private set; }
    public string MenuEditShapeHeader { get; private set; } = "Edit Shape";
    public string MenuEditShapeRefusal { get; private set; }

    private void UpdateVolumeMenuState(ActorProxy clicked)
    {
        MenuShowEditShape = CanEditScene && clicked is { IsVolume: true, IsDisposed: false };
        bool editing = clicked is not null && VolumeGizmo.Attach == clicked;
        MenuEditShapeHeader = editing ? "Stop Editing Shape" : "Edit Shape";
        MenuEditShapeRefusal = editing ? null : ShapeRefusal(clicked);
        MenuCanEditShape = editing || CanMutateScene && MenuEditShapeRefusal is null;
        OnPropertyChanged(nameof(MenuShowEditShape));
        OnPropertyChanged(nameof(MenuCanEditShape));
        OnPropertyChanged(nameof(MenuEditShapeHeader));
        OnPropertyChanged(nameof(MenuEditShapeRefusal));
    }

    private ICommand editVolumeShapeCommand;
    /// <summary>The actor menu's Edit Shape: selects the volume it's of (if it isn't the selected one), and starts or stops reshaping it</summary>
    public ICommand EditVolumeShapeCommand => editVolumeShapeCommand ??= new RelayCommand(parameter =>
    {
        if (parameter is not ActorProxy { IsVolume: true } volume) return;
        if (VolumeGizmo.Attach == volume)
        {
            IsEditingVolumeShape = false;
            return;
        }
        if (selectedActor != volume || RenderContext.SelectedActors.Count != 1) SelectActor(volume, focus: false);
        IsEditingVolumeShape = true;
    });

    public bool CanEditVolumeShape => selectedActor is { IsVolume: true } && VolumeShapeRefusal is null && CanEditScene;

    /// <summary>Whether the selected volume's points are being edited, in place of moving it with the transform widget</summary>
    public bool IsEditingVolumeShape
    {
        get => VolumeGizmo.Attach is not null;
        set
        {
            if (value == IsEditingVolumeShape) return;
            if (!value) VolumeGizmo.End();
            else if (CanEditVolumeShape && CanMutateScene)
            {
                CancelViewportDrag();
                EndActorPicking();
                VolumeGizmo.Begin(selectedActor);
            }
            NotifyVolumeShape();
        }
    }

    public bool HasVolumePointSelection => VolumeGizmo.Selected.Count > 0;

    /// <summary>Whether two points are selected, which Split face joins</summary>
    public bool HasTwoVolumePointsSelected => VolumeGizmo.Selected.Count == 2;

    public string VolumeShapeStatus
    {
        get
        {
            if (VolumeGizmo.Attach is not { Shape: { } shape } volume)
                return VolumeShapeRefusal is { } refusal ? $"Can't reshape: {refusal}"
                    : "Edit Shape to move, add and delete its points, and extrude its faces.";
            int pieces = shape.Pieces.Count;
            string piece = pieces > 1 ? $"Piece {VolumeGizmo.ActivePiece + 1} of {pieces}. " : "";
            string points = VolumeGizmo.Selected.Count switch { 0 => "No points selected", 1 => "1 point selected", int n => $"{n} points selected" };
            string pending = volume.IsShapeDirty ? " Committing splits it into convex hulls, which the game collides and touches with, and rebuilds its collision." : "";
            return $"{piece}{points}.{pending}";
        }
    }

    private void InitVolumeShapeEditing()
    {
        VolumeGizmo.OnEditComplete = (volume, before, after, description) => UndoHistory.Push(new VolumeShapeAction(volume, before, after, description));
        VolumeGizmo.Changed += NotifyVolumeShape;
    }

    private void NotifyVolumeShape()
    {
        OnPropertyChanged(nameof(IsEditingVolumeShape));
        OnPropertyChanged(nameof(HasVolumePointSelection));
        OnPropertyChanged(nameof(HasTwoVolumePointsSelected));
        OnPropertyChanged(nameof(VolumeShapeStatus));
    }

    /// <summary>After the selection changes: reshaping follows the volume (a commit or refresh replaces its view), and ends when another is selected</summary>
    private void OnVolumeSelectionChanged()
    {
        if (VolumeGizmo.Attach is { } editing && selectedActor != editing)
        {
            if (selectedActor is { IsVolume: true } same && same.Id == editing.Id && same.ShapeEditRefusal is null) VolumeGizmo.Begin(same);
            else VolumeGizmo.End();
        }
        OnPropertyChanged(nameof(IsVolumeSelected));
        OnPropertyChanged(nameof(VolumeShapeRefusal));
        OnPropertyChanged(nameof(CanEditVolumeShape));
        NotifyVolumeShape();
    }

    /// <summary>Each frame: stops reshaping a volume that can no longer be (taken out of the scene, made read-only, or deleted)</summary>
    private void CheckVolumeShapeEditing()
    {
        if (VolumeGizmo.Attach is { } volume && !VolumeGizmo.IsDragging && (volume.IsDisposed || volume.ShapeEditRefusal is not null))
        {
            VolumeGizmo.End();
            OnPropertyChanged(nameof(VolumeShapeRefusal));
            OnPropertyChanged(nameof(CanEditVolumeShape));
        }
    }

    /// <summary>Gives the volume being reshaped <paramref name="shape"/>, as an undo step</summary>
    private bool ApplyVolumeShape(VolumeShape shape, string description)
    {
        if (VolumeGizmo.Attach is not { } volume || shape is null || !CanMutateScene || VolumeGizmo.IsDragging) return false;
        var before = volume.Shape;
        volume.RestoreShape(shape);
        UndoHistory.Push(new VolumeShapeAction(volume, before, shape, description));
        NotifyVolumeShape();
        return true;
    }

    private void RefuseVolumeShape(string refusal) => MessageBox.Show(this, refusal, "Edit shape", MessageBoxButton.OK, MessageBoxImage.Information);

    /// <summary>Deletes the selected points (Delete, while reshaping)</summary>
    internal void DeleteVolumePoints()
    {
        var (shape, refusal) = VolumeGizmo.WithoutSelected();
        if (refusal is not null)
        {
            RefuseVolumeShape(refusal);
            return;
        }
        if (ApplyVolumeShape(shape, "Delete volume points")) VolumeGizmo.ClearSelection();
    }

    internal void DeleteVolumePoints_Click(object sender, RoutedEventArgs e) => DeleteVolumePoints();

    internal void SelectVolumePiece_Click(object sender, RoutedEventArgs e) => VolumeGizmo.SelectActivePiece();

    internal void DuplicateVolumePiece_Click(object sender, RoutedEventArgs e)
    {
        if (VolumeGizmo.WithActivePieceCopied() is not { } shape) RefuseVolumeShape("There's no piece to copy.");
        else if (ApplyVolumeShape(shape, "Copy volume piece")) VolumeGizmo.SelectLastPiece();
    }

    internal void SplitVolumeFace_Click(object sender, RoutedEventArgs e)
    {
        var (shape, refusal, piece, map) = VolumeGizmo.WithFaceSplit();
        if (refusal is not null) RefuseVolumeShape(refusal);
        else if (ApplyVolumeShape(shape, "Split volume face")) VolumeGizmo.RenumberSelection(piece, map);
    }

    internal void DeleteVolumePiece_Click(object sender, RoutedEventArgs e)
    {
        var (shape, refusal) = VolumeGizmo.WithoutActivePiece();
        if (refusal is not null) RefuseVolumeShape(refusal);
        else if (ApplyVolumeShape(shape, "Delete volume piece")) VolumeGizmo.ClearSelection();
    }
}
