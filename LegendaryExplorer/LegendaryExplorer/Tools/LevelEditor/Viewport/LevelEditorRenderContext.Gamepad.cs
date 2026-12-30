using System;
using System.Numerics;
using System.Windows.Input;
using static LegendaryExplorer.Tools.LevelEditor.GamepadAction;

namespace LegendaryExplorer.Tools.LevelEditor;

public partial class LevelEditorRenderContext
{
    internal Func<GamepadInput?> ReadGamepad { get; set; }
    internal Func<bool> CanTransformWithGamepad { get; set; }
    internal Action<GamepadAction> RunGamepadCommand { get; set; }
    internal GamepadBindings Bindings { get; set; } = new();
    internal string GamepadHeading => TransformWidget.IsGamepadDrag ? "Edit mode"
        : Camera.IsOrthographic ? "Camera mode · Top Down" : "Camera mode";
    internal string GamepadHint { get; private set; }
    private const string EditRefused = "Select an editable actor to transform";
    private float editRefusalUntil;
    private bool usingGamepad;
    private GamepadControl? previousButtons;
    private bool waitForNeutral;

    private void ResetGamepad()
    {
        if (TransformWidget.IsGamepadDrag) EndDrag(DragEndReason.Cancelled);
        ShowMouseCursor();
        previousButtons = null;
        waitForNeutral = false;
    }

    private void ShowMouseCursor()
    {
        usingGamepad = false;
        editRefusalUntil = 0;
        if (!TransformWidget.IsGamepadDrag) GamepadHint = null;
    }

    public override bool MouseScroll(int delta, ModifierKeys modifiers)
    {
        ShowMouseCursor();
        if (TransformWidget.IsGamepadDrag) return true;
        return base.MouseScroll(delta, modifiers);
    }

    internal override GamepadInput? GetCameraGamepadInput(float timestep)
    {
        if (HoldsMouseCapture || ReadGamepad?.Invoke() is not { } pad)
        {
            ResetGamepad();
            return null;
        }

        // Buttons already down when focus returns or a controller connects aren't new presses.
        GamepadControl pressed = pad.Buttons & ~(previousButtons ?? pad.Buttons);
        bool Pressed(GamepadAction action) => pressed.HasFlag(Bindings[action]);
        previousButtons = pad.Buttons;
        bool editHeld = pad.Buttons.HasFlag(Bindings[Transform]);
        bool moving = pad.Move != Vector2.Zero || pad.Look != Vector2.Zero || pad.Lift != 0;
        if (moving || pressed != GamepadControl.None) usingGamepad = true;
        if (pressed != GamepadControl.None) editRefusalUntil = 0;
        if (PlaceAt is not null || TerrainSculpt is not null || Picker is not null || IsEditingScene)
        {
            if (TransformWidget.IsGamepadDrag) EndDrag(DragEndReason.Cancelled);
            editRefusalUntil = 0;
            GamepadHint = null;
            return Bindings.MapMovement(pad, editing: false);
        }

        // The widget owns the edit state, including cancellation by Escape, focus loss or a selection change.
        if (TransformWidget.IsGamepadDrag)
        {
            bool cancel = Pressed(Cancel) || !CanEditSelection;
            bool finish = Bindings.HoldToEdit ? !editHeld : Pressed(Transform);
            if (cancel || finish)
            {
                EndDrag(cancel ? DragEndReason.Cancelled : DragEndReason.Completed);
                // Don't also clear selection or navigate history on the frame that ends an edit.
                pressed = GamepadControl.None;
            }
        }
        else if (Pressed(Transform))
        {
            waitForNeutral = true;
            if (!CanEditSelection)
            {
                editRefusalUntil = Time + 2f;
                GamepadHint = EditRefused;
                return null;
            }
            if (!Pressed(Cancel)) TransformWidget.BeginGamepadDrag();
            else pressed = GamepadControl.None;
        }

        if (TransformWidget.IsGamepadDrag)
        {
            DragWithGamepad(Bindings.MapMovement(pad, editing: true), pressed, timestep);
            GamepadHint = Bindings.EditHint;
            return null;
        }
        if (Bindings.HoldToEdit && editHeld)
        {
            GamepadHint = CanEditSelection ? Bindings.ReleaseHint : EditRefused;
            return null;
        }

        // Don't turn the final stick deflection of an edit into a camera lurch.
        if (waitForNeutral && moving)
        {
            if (Time >= editRefusalUntil) GamepadHint = "Center the sticks and release the triggers to resume camera control";
            return null;
        }
        waitForNeutral = false;
        pad = Bindings.MapMovement(pad, editing: false);
        if (Time < editRefusalUntil) return pad;
        if (GamepadHint is null && !moving && pressed == GamepadControl.None) return pad;

        if (Pressed(Clear))
        {
            ActorPicked?.Invoke(null, SelectionAction.Replace);
        }
        else if ((Pressed(Select) || Pressed(Toggle)) && HitBufferView is not null && Width > 0 && Height > 0)
        {
            // Only a press reads the GPU hit buffer. The reticle itself is a WPF overlay.
            var actor = HitActor(GetHitProxy(Width / 2, Height / 2, actorsOnly: true));
            if (actor is not null) ActorPicked?.Invoke(actor, Pressed(Toggle) ? SelectionAction.Toggle : SelectionAction.Replace);
        }
        else if (Pressed(Focus)) RunGamepadCommand?.Invoke(Focus);
        else if (!IsReadOnly)
        {
            if (Pressed(SelectionForward)) RunGamepadCommand?.Invoke(SelectionForward);
            else if (Pressed(SelectionBack)) RunGamepadCommand?.Invoke(SelectionBack);
            else if (Pressed(Redo)) RunGamepadCommand?.Invoke(Redo);
            else if (Pressed(Undo)) RunGamepadCommand?.Invoke(Undo);
        }

        GamepadHint = Camera.IsOrthographic
            ? IsReadOnly ? Bindings.TopDownPreviewHint : Bindings.TopDownHint
            : IsReadOnly ? Bindings.PreviewHint : Bindings.CameraHint;
        return pad;
    }

    private bool CanEditSelection => !IsReadOnly && TransformWidget.HasEditableTargets() && CanTransformWithGamepad?.Invoke() != false;

    private void DragWithGamepad(GamepadInput pad, GamepadControl pressed, float timestep)
    {
        // Move along the ground in the direction the camera faces. Top Down uses its fixed screen axes.
        var (right, forward) = Camera.IsOrthographic ? Camera.OrthoScreenAxes
            : (Camera.CameraRight, new Vector3(MathF.Cos(Camera.Yaw), MathF.Sin(Camera.Yaw), 0));
        Vector3 move = right * pad.Move.X + forward * pad.Move.Y + Vector3.UnitZ * pad.Lift;
        float seconds = MathF.Min(timestep, 0.1f);
        int Step(GamepadAction positive, GamepadAction negative) =>
            (pressed.HasFlag(Bindings[positive]) ? 1 : 0) - (pressed.HasFlag(Bindings[negative]) ? 1 : 0);
        TransformWidget.DragWithGamepad(move * (CameraSpeed * seconds), pad.Look * (90f * seconds),
            Step(RollRight, RollLeft), Step(ScaleUp, ScaleDown));
    }
}
