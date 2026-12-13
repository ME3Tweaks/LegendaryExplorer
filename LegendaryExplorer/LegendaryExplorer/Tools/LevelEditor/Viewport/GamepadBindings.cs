using System;
using System.Collections.Generic;
using System.Linq;
using static LegendaryExplorer.Tools.LevelEditor.GamepadAction;
using static LegendaryExplorer.Tools.LevelEditor.GamepadControl;

namespace LegendaryExplorer.Tools.LevelEditor;

internal enum GamepadAction
{
    Transform, Move, Look, Descend, Ascend, Boost, Select, Toggle, Clear, Focus,
    SelectionForward, SelectionBack, Redo, Undo,
    Translate, Rotate, Lower, Raise, RollLeft, RollRight, ScaleUp, ScaleDown, Cancel
}

internal sealed class GamepadBindings
{
    internal record Binding(GamepadAction Action, string Label, GamepadControl Default, bool Edit = false);

    internal static readonly Binding[] Actions =
    [
        new(Transform, "Edit mode", LB),
        new(Move, "Move / pan", LS),
        new(Look, "Look", RS),
        new(Descend, "Descend / zoom out", LT),
        new(Ascend, "Ascend / zoom in", RT),
        new(Boost, "Hold for 10× speed", RB),
        new(Select, "Select actor", A),
        new(Toggle, "Toggle selection", X),
        new(Clear, "Clear selection", B),
        new(Focus, "Focus selected", Y),
        new(SelectionForward, "Selection forward", DPadRight),
        new(SelectionBack, "Selection back", DPadLeft),
        new(Redo, "Redo", DPadUp),
        new(Undo, "Undo", DPadDown),
        new(Translate, "Move actor", LS, true),
        new(Rotate, "Rotate", RS, true),
        new(Lower, "Lower", LT, true),
        new(Raise, "Raise", RT, true),
        new(RollLeft, "Roll left", DPadLeft, true),
        new(RollRight, "Roll right", DPadRight, true),
        new(ScaleUp, "Scale up", DPadUp, true),
        new(ScaleDown, "Scale down", DPadDown, true),
        new(Cancel, "Cancel edit", B, true)
    ];

    private readonly Dictionary<GamepadAction, GamepadControl> controls = Actions.ToDictionary(a => a.Action, a => a.Default);
    public GamepadControl this[GamepadAction action] => controls[action];
    public bool HoldToEdit
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            UpdateHints();
        }
    }

    public GamepadBindings(IReadOnlyDictionary<string, string> saved = null)
    {
        if (saved != null)
        {
            HoldToEdit = saved.TryGetValue(nameof(HoldToEdit), out string mode) && bool.TryParse(mode, out bool hold) && hold;
            // Load the shared edit modifier first. Unknown or incompatible saved controls keep their defaults.
            foreach (var binding in Actions)
                if (saved.TryGetValue(binding.Action.ToString(), out string name)
                    && Enum.TryParse(name, out GamepadControl control) && Options(binding).Contains(control))
                    Assign(binding, control);
        }
        UpdateHints();
    }

    public Dictionary<string, string> Save()
    {
        var saved = controls.ToDictionary(p => p.Key.ToString(), p => p.Value.ToString());
        saved[nameof(HoldToEdit)] = HoldToEdit.ToString();
        return saved;
    }

    public static IEnumerable<GamepadControl> Options(Binding binding) => binding.Default switch
    {
        LS or RS => [LS, RS],
        LT or RT => [LT, RT],
        _ => Enum.GetValues<GamepadControl>().Where(c => c != None && (int)c <= ushort.MaxValue)
    };

    public void Assign(Binding binding, GamepadControl control)
    {
        var old = controls[binding.Action];
        if (old == control) return;
        if (!Options(binding).Contains(control)) throw new ArgumentException("Incompatible controller input.", nameof(control));
        // The edit modifier must stay available in both modes, including when another action takes its button.
        bool both = binding.Action == Transform || control == controls[Transform];
        foreach (var row in Actions)
        {
            if (!both && row.Edit != binding.Edit) continue;
            var current = controls[row.Action];
            if (current == control) controls[row.Action] = old;
            else if (current == old) controls[row.Action] = control;
        }
        UpdateHints();
    }

    public GamepadInput MapMovement(GamepadInput input, bool editing)
    {
        bool swap = controls[editing ? Translate : Move] == RS;
        return input with
        {
            Move = swap ? input.Look : input.Move,
            Look = swap ? input.Move : input.Look,
            Lift = controls[editing ? Raise : Ascend] == RT ? input.Lift : -input.Lift,
            Fast = !editing && input.Buttons.HasFlag(controls[Boost])
        };
    }

    public static string Name(GamepadControl control) => control switch
    {
        DPadLeft => "D-pad ←",
        DPadRight => "D-pad →",
        DPadUp => "D-pad ↑",
        DPadDown => "D-pad ↓",
        _ => control.ToString()
    };

    public string CameraHint { get; private set; }
    public string TopDownHint { get; private set; }
    public string PreviewHint { get; private set; }
    public string TopDownPreviewHint { get; private set; }
    public string EditHint { get; private set; }
    public string ReleaseHint { get; private set; }

    // Build these only when bindings change, not on every rendered frame.
    private void UpdateHints()
    {
        string Key(GamepadAction action) => Name(controls[action]);
        string flight = $"{Key(Move)} Move   {Key(Look)} Look   {Key(Descend)} Down   {Key(Ascend)} Up   {Key(Boost)} 10× speed";
        string top = $"{Key(Move)} Pan   {Key(Descend)} Zoom out   {Key(Ascend)} Zoom in";
        string selection = $"\n{Key(Select)} Select   {Key(Toggle)} Toggle   {Key(Clear)} Clear   {Key(Focus)} Focus selected";
        string enter = HoldToEdit ? "Hold" : "Press";
        string finish = HoldToEdit ? "Release" : "Press";
        string actions = $"   {enter} {Key(Transform)} to edit\n{Key(SelectionForward)} Selection forward   {Key(SelectionBack)} Selection back   {Key(Redo)} Redo   {Key(Undo)} Undo";
        PreviewHint = flight + selection;
        TopDownPreviewHint = top + selection;
        CameraHint = PreviewHint + actions;
        TopDownHint = TopDownPreviewHint + actions;
        EditHint = $"{Key(Translate)} Move   {Key(Rotate)} Rotate   {Key(Lower)} Lower   {Key(Raise)} Raise\n" +
            $"{Key(RollLeft)} Roll left   {Key(RollRight)} Roll right   {Key(ScaleUp)} Scale up   {Key(ScaleDown)} Scale down\n" +
            $"{Key(Cancel)} Cancel   {finish} {Key(Transform)} to keep";
        ReleaseHint = $"Release {Key(Transform)} to return to the camera";
    }
}
