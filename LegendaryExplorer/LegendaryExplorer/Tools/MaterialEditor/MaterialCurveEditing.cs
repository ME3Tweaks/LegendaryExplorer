using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LegendaryExplorer.SharedUI;
using LegendaryExplorer.UserControls.ExportLoaderControls;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// A time-varying instance parameter's curve (its ParameterValueCurve, an InterpCurveFloat or, for a color, an InterpCurveVector of R, G and B), edited
/// in the curve editor it expands below it. While it has keys the game plays it, once the parameter is activated, in place of the parameter's value
/// </summary>
internal sealed class MaterialCurveEditor : MaterialGraphPropertyEditor
{
    private readonly MaterialCurveHost host;

    public ICommand ClearCommand { get; }

    /// <param name="key">Which parameter's curve it is, among the instance's: what's expanded again once its row is made again</param>
    internal MaterialCurveEditor(MaterialGraphNode owner, StructProperty template, string parameterName, string key, MaterialCurveHost host) : base(owner, template)
    {
        ParameterName = parameterName;
        Key = key;
        this.host = host;
        // (enabled by CanClear)
        ClearCommand = new GenericCommand(() =>
        {
            if (!CanClear) return;
            var cleared = (StructProperty)Curve.DeepClone();
            cleared.Properties.AddOrReplaceProp(new ArrayProperty<StructProperty>("Points"));
            Commit(cleared);
            host.Reload(this);
        });
    }

    internal string ParameterName { get; }
    internal string Key { get; }

    /// <summary>Whether its curve editor is expanded below it: only one is, the host's</summary>
    public bool IsExpanded
    {
        get => host.IsShowing(this);
        set
        {
            if (value == IsExpanded || Owner.IsDisposed) return;
            if (value) host.Show(this);
            else host.Hide(this);
        }
    }

    /// <summary>The curve editor, while it's expanded (shown below its row, with how the curve plays); otherwise null</summary>
    public object CurveControl => IsExpanded ? host.Editor : null;

    private StructProperty Curve => (StructProperty)Current;
    internal bool IsColor => Curve.StructType == "InterpCurveVector";
    private StructProperty[] Keys => Curve.GetProp<ArrayProperty<StructProperty>>("Points")?.ToArray() ?? [];

    /// <summary>Whether it has keys, which Clear removes, so the parameter's value is used</summary>
    public bool CanClear => !Owner.IsDisposed && Keys.Length > 0;

    public string Value => Keys switch
    {
        [] => "No keys",
        [var only] => $"1 key, at {Time(only)} s{Playing}",
        var keys => $"{keys.Length} keys, {Time(keys[0])}–{Time(keys[^1])} s{Playing}"
    };

    // (the entry's timing, which is shown with the curve editor)
    private string Playing => (Flag("bAutoActivate") ? " · auto-activates" : " · plays once activated") + (Flag("bLoop") ? ", loops" : "");

    private bool Flag(string name) => Owner.Node.Properties.GetProp<BoolProperty>(name)?.Value ?? false;

    public string Description => Keys.Length == 0
        ? "Without keys, the game uses the value. Expand to add keys and animate it."
        : "Once the parameter is activated, the game plays the curve in place of the value.";

    private static string Time(StructProperty key) => (key.GetProp<FloatProperty>("InVal")?.Value ?? 0).ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>What the curve editor edits: its curve, or for none, one with a key at 0 holding the value, which is written only once it's edited</summary>
    internal StructProperty ToEdit => Keys.Length > 0 ? Curve : Starting();

    /// <summary>Has the parameter's curve be <paramref name="edited"/>, as one edit</summary>
    internal void Apply(StructProperty edited)
    {
        if (!Owner.IsDisposed) Commit(edited);
    }

    internal void ExpansionChanged() => Refresh();

    //a curve with a key at 0 holding the parameter's value, as it is now; with the curve's interpolation method, so its segments evaluate as its others do
    private StructProperty Starting()
    {
        var game = Owner.Context.Package?.Game ?? MEGame.LE3;
        var value = Owner.Node.Properties.GetProp<Property>("ParameterValue");
        StructProperty start;
        if (IsColor)
        {
            var color = value as StructProperty;
            float Channel(string name) => color?.GetProp<FloatProperty>(name)?.Value ?? 0;
            var vector = new InterpCurve<Vector3>();
            vector.Points.Add(new InterpCurvePoint<Vector3>(0, new Vector3(Channel("R"), Channel("G"), Channel("B")), Vector3.Zero, Vector3.Zero,
                EInterpCurveMode.CIM_Linear));
            start = vector.ToStructProperty(game, Curve.Name);
        }
        else
        {
            var scalar = new InterpCurve<float>();
            scalar.Points.Add(new InterpCurvePoint<float>(0, (value as FloatProperty)?.Value ?? 0, 0, 0, EInterpCurveMode.CIM_Linear));
            start = scalar.ToStructProperty(game, Curve.Name);
        }
        if (Curve.GetProp<EnumProperty>("InterpMethod") is { } method) start.Properties.AddOrReplaceProp(method.DeepClone());
        return start;
    }
}

/// <summary>
/// The one curve editor an instance's parameters share, which is moved below whichever of their curves is expanded, so only one is. What's edited is given
/// to that parameter as one edit per action: the curve editor saves once per point it changes (three for a color's key, one per key it offsets), so what
/// it saves in one dispatcher turn is one edit; a drag's is given when its button's released, and typing in a key's box when the box is left or Enter
/// is pressed
/// </summary>
internal sealed class MaterialCurveHost : IDisposable
{
    private CurveEditor editor;
    private MaterialCurveEditor shown;
    // which parameter's is shown, of what: kept while its row is made again (Detach, then Restore)
    private string shownKey;
    private object scope;
    private StructProperty pending;
    private DispatcherOperation scheduled;
    // (Enter ends typing in a key's box, whose focus it keeps)
    private bool typingEnded;

    internal CurveEditor Editor
    {
        get
        {
            if (editor != null) return editor;
            editor = new CurveEditor { Height = 300 };
            editor.PreviewMouseUp += (_, _) => Schedule();
            editor.MouseLeave += (_, _) => Schedule();
            editor.PreviewLostKeyboardFocus += (_, _) => Schedule();
            editor.PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter || pending == null) return;
                typingEnded = true;
                Schedule();
            };
            return editor;
        }
    }

    internal bool IsShowing(MaterialCurveEditor curve) => shown == curve;

    /// <summary>Moves the editor below <paramref name="curve"/>, from the one it was below, which collapses</summary>
    internal void Show(MaterialCurveEditor curve)
    {
        if (shown == curve) return;
        Flush();
        var previous = shown;
        shown = null;
        // (its control lets go of the editor first: it can't be in two)
        previous?.ExpansionChanged();
        shown = curve;
        shownKey = curve.Key;
        Load(curve);
        curve.ExpansionChanged();
    }

    internal void Hide(MaterialCurveEditor curve)
    {
        if (shown != curve) return;
        Flush();
        shown = null;
        shownKey = null;
        curve.ExpansionChanged();
    }

    /// <summary>Shows <paramref name="curve"/>'s curve again, if it's what's shown: one it changed other than through the editor</summary>
    internal void Reload(MaterialCurveEditor curve)
    {
        if (shown == curve) Load(curve);
    }

    /// <summary>
    /// Lets go of what's shown, whose row is about to be made again (from the draft, which an edit mid-drag is dropped from), remembering which it was
    /// </summary>
    internal void Detach()
    {
        pending = null;
        scheduled?.Abort();
        scheduled = null;
        var was = shown;
        shown = null;
        was?.ExpansionChanged();
    }

    /// <summary>Shows again what was shown before <see cref="Detach"/>, among the curves of <paramref name="of"/>'s rows; nothing, for another's</summary>
    internal void Restore(IEnumerable<MaterialCurveEditor> curves, object of)
    {
        if (!ReferenceEquals(of, scope))
        {
            scope = of;
            shownKey = null;
        }
        if (shownKey != null && curves.FirstOrDefault(curve => curve.Key == shownKey) is { } again) Show(again);
        else shownKey = null;
    }

    private void Load(MaterialCurveEditor curve)
    {
        pending = null;
        // (the vector curve's a color's red, green and blue: its alpha isn't a key's, and is 0 while the curve plays)
        Editor.LoadCurve(curve.Owner.Context.Package?.Game ?? MEGame.LE3, $"{curve.ParameterName} curve", curve.ToEdit, edited =>
        {
            pending = edited;
            Schedule();
        }, curve.IsColor ? ["R", "G", "B"] : [curve.ParameterName]);
    }

    //gives what's pending once this dispatcher turn's saves are done, unless a drag or typing is still going on: its end schedules it again
    private void Schedule()
    {
        if (pending == null || scheduled != null || editor == null) return;
        scheduled = editor.Dispatcher.InvokeAsync(() =>
        {
            scheduled = null;
            if (ButtonPressed || Typing && !typingEnded) return;
            typingEnded = false;
            Flush();
        }, DispatcherPriority.Background);
    }

    private static bool ButtonPressed => Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed;

    // (in a key's time or value box, which moves the key at each keystroke)
    private bool Typing => Keyboard.FocusedElement is TextBox box && editor.IsAncestorOf(box);

    private void Flush()
    {
        if (pending is not { } edited || shown is not { } curve) return;
        pending = null;
        curve.Apply(edited);
    }

    public void Dispose()
    {
        Detach();
        editor?.Dispose();
        editor = null;
    }
}
