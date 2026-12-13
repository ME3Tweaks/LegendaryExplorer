using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LegendaryExplorer.SharedUI;
using LegendaryExplorer.Tools.MaterialEditor.Expressions;
using Nodify;
using Nodify.Events;
using Nodify.Interactivity;

namespace LegendaryExplorer.Tools.MaterialEditor;

public partial class MaterialGraphEditor
{
    private const string PaletteDragFormat = "LegendaryExplorer.MaterialGraphExpression";
    private const double DefaultPaletteWidth = 230;
    private const double MinExpandedPaletteWidth = 170;
    private const double WireDragThreshold = 5;

    // Marks the context menu items made for the node it opens on (comment and conversion items), removed each time it opens
    private static readonly object PerNodeMenuItemTag = new();

    private static readonly IReadOnlyDictionary<string, string[]> SearchAliases =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["MaterialExpressionLinearInterpolate"] = ["lerp", "mix", "blend"],
            ["MaterialExpressionMultiply"] = ["mul", "*"],
            ["MaterialExpressionAdd"] = ["+"],
            ["MaterialExpressionSubtract"] = ["sub", "-"],
            ["MaterialExpressionDivide"] = ["div", "/"],
            ["MaterialExpressionOneMinus"] = ["1-x", "invert", "inv"],
            ["MaterialExpressionConstant"] = ["float", "scalar", "1"],
            ["MaterialExpressionConstant2Vector"] = ["vec2", "float2", "2"],
            ["MaterialExpressionConstant3Vector"] = ["vec3", "float3", "rgb", "color", "3"],
            ["MaterialExpressionConstant4Vector"] = ["vec4", "float4", "rgba", "color", "4"],
            ["MaterialExpressionScalarParameter"] = ["param", "floatparam"],
            ["MaterialExpressionVectorParameter"] = ["color", "vecparam", "param"],
            ["MaterialExpressionTextureSample"] = ["tex", "sampler"],
            ["MaterialExpressionTextureSampleParameter2D"] = ["texparam", "tex2d", "param"],
            ["MaterialExpressionTextureSampleParameterCube"] = ["cubemap", "cube"],
            ["MaterialExpressionTextureCoordinate"] = ["uv", "texcoord"],
            ["MaterialExpressionComponentMask"] = ["mask", "swizzle"],
            ["MaterialExpressionAppendVector"] = ["append", "combine"],
            ["MaterialExpressionDotProduct"] = ["dot"],
            ["MaterialExpressionCrossProduct"] = ["cross"],
            ["MaterialExpressionNormalize"] = ["norm"],
            ["MaterialExpressionPower"] = ["pow"],
            ["MaterialExpressionSquareRoot"] = ["sqrt"],
            ["MaterialExpressionSine"] = ["sin"],
            ["MaterialExpressionCosine"] = ["cos"],
            ["MaterialExpressionClamp"] = ["saturate", "sat"],
            ["MaterialExpressionStaticSwitchParameter"] = ["switch", "branch", "bool"],
            ["MaterialExpressionVertexColor"] = ["vcol"],
            ["MaterialExpressionComment"] = ["comment", "group", "box", "frame", "note"]
        };

    private enum QuickAddMode { EmptyCanvas, FromPin, InsertOnWire }

    private sealed record QuickAddSession(QuickAddMode Mode, Point GraphLocation, MaterialGraphPin SourcePin = null, MaterialGraphWire TargetWire = null);
    internal sealed record NodeConversionRequest(MaterialGraphNode Node, string TargetClassName);
    private sealed record WireDragPending(Connection Visual, MaterialGraphWire Wire, Point PressScreen, Point PressGraph);
    private sealed record WireReconnectSession(Connection Visual, MaterialGraphWire Wire, Connector AnchorConnector, bool MovingTarget);

    private double paletteExpandedWidth = DefaultPaletteWidth;
    private Point? paletteDragStart;
    private PaletteItem paletteDragItem;
    private QuickAddSession quickAddSession;
    //the session the quick-add popup was last opened for, which its closing ends (not one opened since)
    private QuickAddSession openedQuickAddSession;
    private Dictionary<string, (int Inputs, int Outputs, bool FirstInputIsDirect, bool PrimaryOutputSupportsDirect)> expressionPinCounts;
    private List<MaterialGraphWire> cuttingBatch;
    private WireDragPending wireDragPending;
    private WireReconnectSession wireReconnectActive;
    private bool completingWireReconnect;
    //where the last paste without a place of its own (Ctrl+V) went before its step: at the mouse, or near the top left of the view; and how many times
    //running a paste has gone there, each a step down and right of the one before
    private Point? lastPaste;
    private int pasteRepeatCount;

    private void ConfigureCanvasGestures()
    {
        NodifyEditor.EnableCuttingLinePreview = true;
        var gestures = new EditorGestures();
        // (Alt+drag on the background cuts wires, as Alt+click breaks one, beside Nodify's own Alt+Shift+drag; Shift and Ctrl drags still select)
        gestures.Editor.Selection.Remove.Unbind();
        gestures.Editor.Cutting.Value = new AnyGesture(
            new Nodify.Interactivity.MouseGesture(MouseAction.LeftClick, ModifierKeys.Alt, ignoreModifierKeysOnRelease: true),
            new Nodify.Interactivity.MouseGesture(MouseAction.LeftClick, ModifierKeys.Alt | ModifierKeys.Shift, ignoreModifierKeysOnRelease: true));
        Canvas.InputGestures = gestures;
    }

    private void PaletteExpander_Changed(object sender, RoutedEventArgs e)
    {
        if (PaletteExpander == null) return;
        if (!PaletteExpander.IsExpanded && PaletteColumn.ActualWidth >= MinExpandedPaletteWidth)
            paletteExpandedWidth = PaletteColumn.ActualWidth;
        UpdatePaletteColumn();
    }

    private void UpdatePaletteColumn()
    {
        if (PaletteExpander == null || PaletteColumn == null) return;
        bool instance = document?.IsInstance == true;
        PaletteExpander.Visibility = PalettePanel.Visibility = instance ? Visibility.Collapsed : Visibility.Visible;
        if (instance)
        {
            PaletteSplitter.Visibility = Visibility.Collapsed;
            PaletteColumn.MinWidth = 0;
            PaletteColumn.Width = new GridLength(0);
            PaletteSplitterColumn.Width = new GridLength(0);
        }
        else if (PaletteExpander.IsExpanded)
        {
            PaletteColumn.MinWidth = MinExpandedPaletteWidth;
            PaletteColumn.Width = new GridLength(paletteExpandedWidth);
            PaletteSplitter.Visibility = Visibility.Visible;
            PaletteSplitterColumn.Width = new GridLength(5);
        }
        else
        {
            PaletteColumn.MinWidth = 0;
            PaletteColumn.Width = GridLength.Auto;
            PaletteSplitter.Visibility = Visibility.Collapsed;
            PaletteSplitterColumn.Width = new GridLength(4);
        }
    }

    private void Palette_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        paletteDragStart = null;
        paletteDragItem = null;
        if (!CanEditGraph || e.ClickCount != 1) return;
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject) is { DataContext: PaletteItem item })
        {
            paletteDragStart = e.GetPosition(Palette);
            paletteDragItem = item;
        }
    }

    private void Palette_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || paletteDragStart is not { } start || paletteDragItem is not { } item)
        {
            paletteDragStart = null;
            paletteDragItem = null;
            return;
        }
        var current = e.GetPosition(Palette);
        if (Math.Abs(current.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        paletteDragStart = null;
        paletteDragItem = null;
        DragDrop.DoDragDrop(Palette, new DataObject(PaletteDragFormat, item.ClassName), DragDropEffects.Copy);
    }

    private void Palette_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        paletteDragStart = null;
        paletteDragItem = null;
    }

    private void Canvas_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(PaletteDragFormat)) return;
        e.Effects = CanEditGraph ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Canvas_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(PaletteDragFormat)) return;
        e.Handled = true;
        if (!CanEditGraph || e.Data.GetData(PaletteDragFormat) is not string className) return;

        Point graphLocation = Canvas.GetLocationInsideEditor(e);
        MaterialGraphWire targetWire = FindWireAtDrop(e);
        DropExpression(className, graphLocation, targetWire);
        Canvas.Focus();
    }

    internal void DropExpression(string className, Point graphLocation, MaterialGraphWire ontoWire = null)
    {
        if (!CanEditGraph || string.IsNullOrEmpty(className) || !MaterialGraphNodeFactory.HasExpressionType(className)) return;
        if (ontoWire != null && Connections.Contains(ontoWire) && CanInsertOnWire(className))
        {
            InsertExpressionOnWire(ontoWire, className, graphLocation);
            return;
        }
        AddExpressionAt(className, graphLocation);
    }

    private MaterialGraphWire FindWireAtDrop(DragEventArgs e)
    {
        if (FindAncestor<Connection>(e.OriginalSource as DependencyObject) is { DataContext: MaterialGraphWire direct } &&
            Connections.Contains(direct))
            return direct;
        var hit = VisualTreeHelper.HitTest(Canvas, e.GetPosition(Canvas));
        if (hit?.VisualHit != null && FindAncestor<Connection>(hit.VisualHit) is { DataContext: MaterialGraphWire wire } &&
            Connections.Contains(wire))
            return wire;
        return null;
    }

    private void AddExpressionAt(string className, Point graphLocation)
    {
        if (!CanEditGraph) return;
        var before = document.Snapshot();
        var node = document.Add(className, graphLocation);
        RecordEdit(before, $"Add {MaterialGraphNode.ShortName(className)}", node.Id, affectsShaders: !node.IsComment);
        if (node.IsComment) BeginRenaming(node);
    }

    internal bool IsQuickAddOpen => QuickAddPopup?.IsOpen == true || quickAddSession != null;

    internal IReadOnlyList<string> QuickAddClassNames =>
        QuickAddList?.ItemsSource is IEnumerable<PaletteItem> items ? items.Select(i => i.ClassName).ToArray() : [];

    internal void OpenQuickAddAt(Point graphLocation) =>
        OpenQuickAdd(new QuickAddSession(QuickAddMode.EmptyCanvas, graphLocation));

    internal bool SelectQuickAddExpression(string className)
    {
        if (quickAddSession == null || QuickAddList?.ItemsSource is not IEnumerable<PaletteItem> items) return false;
        var match = items.FirstOrDefault(i => i.ClassName == className);
        if (match == null) return false;
        CommitQuickAdd(match);
        return true;
    }

    private bool suppressNextRightClickMenu;

    private void Canvas_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (wireReconnectActive != null || wireDragPending != null)
        {
            CancelWireDrag();
            suppressNextRightClickMenu = true;
            e.Handled = true;
        }
        else
        {
            suppressNextRightClickMenu = false;
        }
    }

    private void Canvas_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (suppressNextRightClickMenu)
        {
            suppressNextRightClickMenu = false;
            e.Handled = true;
            return;
        }
        if (e.Handled || !CanEditGraph) return;
        var source = e.OriginalSource as DependencyObject;
        if (FindAncestor<ItemContainer>(source) != null || FindAncestor<BaseConnection>(source) != null ||
            FindAncestor<Connector>(source) != null)
            return;

        e.Handled = true;
        OpenQuickAdd(new QuickAddSession(QuickAddMode.EmptyCanvas, Canvas.GetLocationInsideEditor(e)), e.GetPosition(Canvas));
    }

    private void HandleEmptyCanvasConnection(MaterialGraphPin sourcePin)
    {
        if (!CanEditGraph) return;
        Point graphPos;
        Point? screenPos;
        if (Canvas.IsMouseOver)
        {
            graphPos = Canvas.MouseLocation;
            screenPos = Mouse.GetPosition(Canvas);
            // (a wire dropped on a node, not on a pin of it, makes nothing: only one dropped on the background picks what to make)
            if (VisualTreeHelper.HitTest(Canvas, screenPos.Value)?.VisualHit is { } hit && FindAncestor<ItemContainer>(hit) != null)
                return;
        }
        else
        {
            graphPos = sourcePin.Anchor + (sourcePin.IsInput ? new Vector(-200, 0) : new Vector(180, 0));
            screenPos = null;
        }
        OpenQuickAdd(new QuickAddSession(QuickAddMode.FromPin, graphPos, SourcePin: sourcePin), screenPos);
    }

    private void OpenQuickAdd(QuickAddSession session, Point? popupOffset = null)
    {
        if (!CanEditGraph || QuickAddPopup == null) return;
        CloseQuickAdd();
        quickAddSession = session;

        QuickAddHeader.Text = session.Mode switch
        {
            QuickAddMode.FromPin => session.SourcePin.IsInput
                ? $"Connect to {session.SourcePin.Owner.Title}.{session.SourcePin.Title}"
                : $"Connect from {session.SourcePin.Owner.Title}.{session.SourcePin.Title}",
            QuickAddMode.InsertOnWire => $"Insert between {session.TargetWire.From.Owner.Title} and {session.TargetWire.To.Owner.Title}",
            _ => "Add Expression"
        };

        bool showPaste = session.Mode == QuickAddMode.EmptyCanvas && MaterialGraphClipboard.HasContent;
        QuickAddPasteButton.Visibility = showPaste ? Visibility.Visible : Visibility.Collapsed;
        if (showPaste)
        {
            int count = MaterialGraphClipboard.Current.Nodes.Count;
            QuickAddPasteLabel.Text = count == 1 ? "Paste 1 expression (Ctrl+V)" : $"Paste {count} expressions (Ctrl+V)";
        }

        QuickAddSearch.Text = "";
        RefreshQuickAddList();

        Point offset = popupOffset ?? new Point(
            (session.GraphLocation.X - Canvas.ViewportLocation.X) * Canvas.ViewportZoom,
            (session.GraphLocation.Y - Canvas.ViewportLocation.Y) * Canvas.ViewportZoom);
        // (kept within the canvas, with a margin, at the size its content has with this list)
        const double margin = 4;
        QuickAddPopup.Child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = QuickAddPopup.Child.DesiredSize;
        if (Canvas.ActualWidth > 0) offset.X = Math.Clamp(offset.X, margin, Math.Max(margin, Canvas.ActualWidth - size.Width - margin));
        if (Canvas.ActualHeight > 0) offset.Y = Math.Clamp(offset.Y, margin, Math.Max(margin, Canvas.ActualHeight - size.Height - margin));
        QuickAddPopup.HorizontalOffset = offset.X;
        QuickAddPopup.VerticalOffset = offset.Y;

        // (a popup that closes on an outside click captures the mouse only if nothing has it; a pin dragged from has it until its drop is handled, so
        // the popup opens once it lets go)
        if (Mouse.Captured != null)
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (disposed || !ReferenceEquals(quickAddSession, session) || !CanEditGraph) return;
                if (Mouse.Captured != null) Mouse.Capture(null);
                openedQuickAddSession = session;
                QuickAddPopup.IsOpen = true;
            }, System.Windows.Threading.DispatcherPriority.Input);
        }
        else
        {
            openedQuickAddSession = session;
            QuickAddPopup.IsOpen = true;
        }
    }

    private void CloseQuickAdd()
    {
        quickAddSession = null;
        if (QuickAddPopup != null && QuickAddPopup.IsOpen)
            QuickAddPopup.IsOpen = false;
    }

    private void Editor_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox tb && MaterialGraphInlineEditing.IsInlineCommentBox(tb) &&
            (e.OriginalSource is not DependencyObject focusSource || !AncestorsOf(focusSource).Contains(tb)))
            Canvas.Focus();
        if (!IsQuickAddOpen) return;
        // (by its logical parent where it isn't a Visual: a Run of text)
        if (e.OriginalSource is DependencyObject source && QuickAddPopup.Child is { } child && AncestorsOf(source).Contains(child))
            return;
        CloseQuickAdd();
    }

    private void QuickAddPopup_Opened(object sender, EventArgs e)
    {
        FocusQuickAddSearch();
        Dispatcher.InvokeAsync(FocusQuickAddSearch, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void FocusQuickAddSearch()
    {
        if (disposed || !QuickAddPopup.IsOpen) return;
        QuickAddSearch.Focus();
        Keyboard.Focus(QuickAddSearch);
        QuickAddSearch.SelectAll();
    }

    private void QuickAddPopup_Closed(object sender, EventArgs e)
    {
        if (ReferenceEquals(quickAddSession, openedQuickAddSession)) quickAddSession = null;
    }

    private void QuickAddSearch_TextChanged(object sender, TextChangedEventArgs e) => RefreshQuickAddList();

    private void RefreshQuickAddList()
    {
        if (QuickAddList == null || quickAddSession == null) return;
        var filtered = FilterExpressionItems(QuickAddSearch.Text, quickAddSession).ToArray();
        QuickAddList.ItemsSource = filtered;
        QuickAddEmpty.Visibility = filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (filtered.Length > 0)
        {
            QuickAddList.SelectedIndex = 0;
            QuickAddList.ScrollIntoView(filtered[0]);
        }
    }

    private void QuickAddSearch_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // (Enter on the Paste button presses it)
        if (e.Key == Key.Enter && e.OriginalSource is not System.Windows.Controls.Primitives.ButtonBase)
        {
            var chosen = QuickAddList.SelectedItem as PaletteItem ??
                         (QuickAddList.Items.Count > 0 ? QuickAddList.Items[0] as PaletteItem : null);
            if (chosen != null) CommitQuickAdd(chosen);
            e.Handled = true;
            return;
        }
        if (e.Key is Key.Down or Key.Up or Key.PageDown or Key.PageUp)
        {
            int count = QuickAddList.Items.Count;
            if (count == 0) return;
            int step = e.Key switch
            {
                Key.Down => 1,
                Key.Up => -1,
                Key.PageDown => 8,
                Key.PageUp => -8,
                _ => 0
            };
            int next = Math.Clamp((QuickAddList.SelectedIndex < 0 ? 0 : QuickAddList.SelectedIndex) + step, 0, count - 1);
            QuickAddList.SelectedIndex = next;
            QuickAddList.ScrollIntoView(QuickAddList.Items[next]);
            e.Handled = true;
        }
    }

    private void QuickAddList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject) is { DataContext: PaletteItem item })
        {
            e.Handled = true;
            CommitQuickAdd(item);
        }
    }

    private void QuickAddPaste_Click(object sender, RoutedEventArgs e)
    {
        var location = quickAddSession?.GraphLocation;
        CloseQuickAdd();
        PasteNodes(location);
        Canvas.Focus();
    }

    private void CommitQuickAdd(PaletteItem item)
    {
        var session = quickAddSession;
        CloseQuickAdd();
        if (session == null || item == null) return;
        if (!CanEditGraph)
        {
            Status.Text = "The material can't be edited now, so nothing was added.";
            return;
        }

        switch (session.Mode)
        {
            case QuickAddMode.EmptyCanvas:
                AddExpressionAt(item.ClassName, session.GraphLocation);
                break;

            case QuickAddMode.FromPin:
                SpawnAndWireFromPin(session.SourcePin, item.ClassName, session.GraphLocation);
                break;

            case QuickAddMode.InsertOnWire:
                InsertExpressionOnWire(session.TargetWire, item.ClassName, session.GraphLocation);
                break;
        }
        Canvas.Focus();
    }

    private void SpawnAndWireFromPin(MaterialGraphPin sourcePin, string className, Point graphLocation)
    {
        if (!CanEditGraph) return;
        if (!IsCurrentPin(sourcePin))
        {
            Status.Text = "The pin changed while the list was open, so nothing was added.";
            return;
        }
        // Validate before mutating the document so a rejected connection never detaches live views from Draft
        using var validationProbe = CreateProbeNode(new MaterialGraphDocument.Node(1, 0, className, []));
        if (sourcePin.IsInput)
        {
            if (validationProbe.Outputs.Count > 0 && RejectUnsupportedDirectOutput(sourcePin.Input, validationProbe.Outputs[0]))
                return;
        }
        else if (validationProbe.Inputs.Count > 0 && RejectUnsupportedDirectOutput(validationProbe.Inputs[0].Input, sourcePin))
        {
            return;
        }

        var before = document.Snapshot();
        Point placement = sourcePin.IsInput
            ? graphLocation - new Vector(180, 35)
            : graphLocation - new Vector(0, 35);
        var created = document.Add(className, placement);

        using var probe = CreateProbeNode(created);
        if (sourcePin.IsInput)
        {
            if (probe.Outputs.Count > 0)
            {
                var output = probe.Outputs[0];
                MaterialGraphDocument.Connect(sourcePin.Input, created.Id, output.Index, output.Mask, document.Game);
            }
        }
        else if (probe.Inputs.Count > 0)
        {
            MaterialGraphDocument.Connect(probe.Inputs[0].Input, sourcePin.Owner.Node.Id, sourcePin.Index, sourcePin.Mask, document.Game);
        }
        RecordEdit(before, $"Add {MaterialGraphNode.ShortName(className)}", created.Id);
    }

    private IEnumerable<PaletteItem> FilterExpressionItems(string rawQuery, QuickAddSession session)
    {
        IEnumerable<PaletteItem> candidates = paletteItems;
        if (session != null)
        {
            candidates = session.Mode switch
            {
                QuickAddMode.FromPin when !session.SourcePin.IsInput => candidates.Where(item =>
                    GetPinCounts(item.ClassName) is { Inputs: > 0 } pins && (!pins.FirstInputIsDirect || IsSupportedDirectOutput(session.SourcePin))),
                QuickAddMode.FromPin when session.SourcePin.IsInput => candidates.Where(item =>
                    GetPinCounts(item.ClassName) is { Outputs: > 0 } pins && (!session.SourcePin.Input.IsDirectReference || pins.PrimaryOutputSupportsDirect)),
                QuickAddMode.InsertOnWire => candidates.Where(item => CanInsertOnWire(item.ClassName, session.TargetWire.From, session.TargetWire.To.Input.IsDirectReference)),
                _ => candidates
            };
        }

        string query = rawQuery?.Trim() ?? "";
        if (query.Length == 0) return candidates;

        return candidates
            .Select(item => (Item: item, Rank: MatchRank(item, query)))
            .Where(match => match.Rank < int.MaxValue)
            .OrderBy(match => match.Rank)
            .ThenBy(match => match.Item.Title, StringComparer.OrdinalIgnoreCase)
            .Select(match => match.Item);
    }

    private static int MatchRank(PaletteItem item, string query)
    {
        if (item.Title.Equals(query, StringComparison.OrdinalIgnoreCase)) return 0;
        if (item.Title.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 1;
        if (SearchAliases.TryGetValue(item.ClassName, out var aliases))
        {
            if (aliases.Any(alias => alias.Equals(query, StringComparison.OrdinalIgnoreCase))) return 1;
            if (aliases.Any(alias => alias.StartsWith(query, StringComparison.OrdinalIgnoreCase))) return 2;
        }
        if (item.Title.Contains(query, StringComparison.OrdinalIgnoreCase)) return 3;
        if (MatchesInitials(item.Title, query)) return 4;
        return int.MaxValue;
    }

    private static bool MatchesInitials(string title, string query)
    {
        if (query.Length < 2) return false;
        int qi = 0;
        for (int i = 0; i < title.Length && qi < query.Length; i++)
        {
            bool boundary = i == 0 || char.IsUpper(title[i]) || char.IsDigit(title[i]) || title[i - 1] == '_';
            if (boundary && char.ToUpperInvariant(title[i]) == char.ToUpperInvariant(query[qi]))
                qi++;
        }
        return qi == query.Length;
    }

    private (int Inputs, int Outputs, bool FirstInputIsDirect, bool PrimaryOutputSupportsDirect) GetPinCounts(string className)
    {
        expressionPinCounts ??= new Dictionary<string, (int, int, bool, bool)>(StringComparer.Ordinal);
        if (expressionPinCounts.TryGetValue(className, out var counts)) return counts;
        using var probe = CreateProbeNode(new MaterialGraphDocument.Node(1, 0, className, []));
        bool firstInputIsDirect = probe.Inputs.Count > 0 && probe.Inputs[0].Input.IsDirectReference;
        bool primaryOutputSupportsDirect = probe.Outputs.Count > 0 && IsSupportedDirectOutput(probe.Outputs[0]);
        return expressionPinCounts[className] = (probe.Inputs.Count, probe.Outputs.Count, firstInputIsDirect, primaryOutputSupportsDirect);
    }

    private bool CanInsertOnWire(string className, MaterialGraphPin upstream = null, bool targetIsDirect = false)
    {
        var (inputs, outputs, firstInputIsDirect, primaryOutputSupportsDirect) = GetPinCounts(className);
        return inputs > 0 && outputs > 0 &&
            (upstream == null || !firstInputIsDirect || IsSupportedDirectOutput(upstream)) &&
            (!targetIsDirect || primaryOutputSupportsDirect);
    }

    private MaterialGraphNode CreateProbeNode(MaterialGraphDocument.Node node) =>
        MaterialGraphNodeFactory.Create(node, new MaterialGraphNodeContext(
            (_, _) => null, _ => Task.FromResult<BitmapSource>(null), Dispatcher) { Package = destination });

    private void BeginCutting()
    {
        if (CanEditGraph) cuttingBatch = [];
    }

    private void RemoveConnection(object value)
    {
        if (value is not MaterialGraphWire connection || !Connections.Contains(connection)) return;
        if (cuttingBatch != null)
        {
            if (!cuttingBatch.Contains(connection))
                cuttingBatch.Add(connection);
            return;
        }
        Disconnect(connection.To);
    }

    private void CompleteCutting()
    {
        var cut = cuttingBatch;
        cuttingBatch = null;
        if (!CanEditGraph || cut is not { Count: > 0 }) return;
        var targets = cut.Where(w => Connections.Contains(w) && IsCurrentPin(w.To))
            .Select(w => w.To.Input).Distinct().ToArray();
        if (targets.Length == 0) return;

        var before = document.Snapshot();
        foreach (var input in targets)
            MaterialGraphDocument.Connect(input, 0, 0, 0);
        RecordEdit(before, targets.Length == 1 ? "Cut connection" : $"Cut {targets.Length} connections");
    }

    private void Canvas_ConnectionSplit(object sender, ConnectionEventArgs e)
    {
        if (!CanEditGraph || e.Connection is not MaterialGraphWire wire || !Connections.Contains(wire)) return;
        e.Handled = true;
        Point? screenPos = Canvas.IsMouseOver ? Mouse.GetPosition(Canvas) : null;
        OpenQuickAdd(new QuickAddSession(QuickAddMode.InsertOnWire, e.SplitLocation, TargetWire: wire), screenPos);
    }

    private void OpenInsertOnWireFromMenu(object value)
    {
        if (!CanEditGraph || value is not MaterialGraphWire wire || !Connections.Contains(wire)) return;
        Point graphPos = Canvas.IsMouseOver
            ? Canvas.MouseLocation
            : new Point((wire.From.Anchor.X + wire.To.Anchor.X) / 2, (wire.From.Anchor.Y + wire.To.Anchor.Y) / 2);
        Point? screenPos = Canvas.IsMouseOver ? Mouse.GetPosition(Canvas) : null;
        OpenQuickAdd(new QuickAddSession(QuickAddMode.InsertOnWire, graphPos, TargetWire: wire), screenPos);
    }

    internal void InsertExpressionOnWire(MaterialGraphWire wire, string className, Point graphLocation)
    {
        if (!CanEditGraph || wire == null) return;
        if (!Connections.Contains(wire) || !IsCurrentPin(wire.From) || !IsCurrentPin(wire.To))
        {
            Status.Text = "The wire changed while the list was open, so nothing was inserted.";
            return;
        }
        if (!CanInsertOnWire(className))
        {
            Status.Text = $"{MaterialGraphNode.ShortName(className)} needs both an input and an output to insert on a wire.";
            return;
        }

        // Validate before mutating the document so a rejected insert never detaches live views from Draft
        using var validationProbe = CreateProbeNode(new MaterialGraphDocument.Node(1, 0, className, []));
        if (RejectUnsupportedDirectOutput(validationProbe.Inputs[0].Input, wire.From) ||
            RejectUnsupportedDirectOutput(wire.To.Input, validationProbe.Outputs[0]))
            return;

        var before = document.Snapshot();
        var created = document.Add(className, graphLocation - new Vector(80, 35));
        // (CanInsertOnWire: it has both)
        using var probe = CreateProbeNode(created);
        MaterialGraphDocument.Connect(probe.Inputs[0].Input, wire.From.Owner.Node.Id, wire.From.Index, wire.From.Mask, document.Game);
        MaterialGraphDocument.Connect(wire.To.Input, created.Id, probe.Outputs[0].Index, probe.Outputs[0].Mask, document.Game);
        RecordEdit(before, $"Insert {MaterialGraphNode.ShortName(className)} on wire", created.Id);
    }

    private void MoveInputConnection(MaterialGraphPin fromInput, MaterialGraphPin toInput)
    {
        var existing = Connections.FirstOrDefault(w => w.To == fromInput);
        if (existing == null)
        {
            Status.Text = "That input's wire isn't shown, so it can't be moved.";
            return;
        }
        if (existing.From.Owner == toInput.Owner || WouldCycle(toInput.Owner, existing.From.Owner))
        {
            Status.Text = "Connect an output to an input without creating a cycle.";
            return;
        }
        if (RejectUnsupportedDirectOutput(toInput.Input, existing.From))
            return;
        var before = document.Snapshot();
        MaterialGraphDocument.Connect(fromInput.Input, 0, 0, 0, document.Game);
        MaterialGraphDocument.Connect(toInput.Input, existing.From.Owner.Node.Id, existing.From.Index, existing.From.Mask, document.Game);
        RecordEdit(before, $"Move connection to {PinName(toInput)}", toInput.Owner.Node.Id);
    }

    private void Canvas_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        wireDragPending = null;
        if (!CanEditGraph || QuickAddPopup.IsOpen || Keyboard.Modifiers != ModifierKeys.None || e.ClickCount != 1)
            return;

        if (FindAncestor<Connection>(e.OriginalSource as DependencyObject) is { DataContext: MaterialGraphWire wire } visual &&
            Connections.Contains(wire))
        {
            wireDragPending = new WireDragPending(visual, wire, e.GetPosition(Canvas), Canvas.GetLocationInsideEditor(e));
            // (the click is the canvas's, which keeps the keyboard, as a click on its background does)
            Canvas.Focus();
            // (not the start of a selection drag; a double click still reaches the wire, which splits it)
            e.Handled = true;
        }
    }

    private void Canvas_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (wireReconnectActive is { } active)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                CancelWireDrag();
                return;
            }
            active.AnchorConnector.UpdatePendingConnection(Canvas.GetLocationInsideEditor(e));
            e.Handled = true;
            return;
        }

        if (wireDragPending is not { } pending) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            wireDragPending = null;
            return;
        }
        // (a press's moves under the threshold are the canvas's: its hover and mouse location follow them)
        if ((e.GetPosition(Canvas) - pending.PressScreen).Length < WireDragThreshold) return;

        wireDragPending = null;
        if (!Connections.Contains(pending.Wire)) return;

        var fromConnector = FindVisualConnector(pending.Wire.From);
        var toConnector = FindVisualConnector(pending.Wire.To);
        fromConnector?.UpdateAnchor();
        toConnector?.UpdateAnchor();
        Point fromAnchor = fromConnector?.Anchor ?? pending.Wire.From.Anchor;
        Point toAnchor = toConnector?.Anchor ?? pending.Wire.To.Anchor;

        double distToTarget = (pending.PressGraph - toAnchor).LengthSquared;
        double distToSource = (pending.PressGraph - fromAnchor).LengthSquared;
        bool movingTarget = distToTarget <= distToSource;
        var anchorConnector = movingTarget ? fromConnector : toConnector;
        if (anchorConnector == null) return;

        pending.Visual.Opacity = 0.25;
        pending.Visual.IsHitTestVisible = false;
        wireReconnectActive = new WireReconnectSession(pending.Visual, pending.Wire, anchorConnector, movingTarget);
        Canvas.Cursor = Cursors.Hand;
        Canvas.Focus();
        anchorConnector.UpdateAnchor();
        anchorConnector.BeginConnecting();
        anchorConnector.UpdatePendingConnection(Canvas.GetLocationInsideEditor(e));
        Canvas.CaptureMouse();
        e.Handled = true;
    }

    private void Canvas_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (wireDragPending != null)
        {
            wireDragPending = null;
            e.Handled = true;
            return;
        }
        if (wireReconnectActive is not { } active) return;

        e.Handled = true;
        completingWireReconnect = true;
        try
        {
            active.AnchorConnector.UpdatePendingConnection(Canvas.GetLocationInsideEditor(e));
            active.AnchorConnector.EndConnecting();
        }
        finally
        {
            active.Visual.Opacity = 1.0;
            active.Visual.IsHitTestVisible = true;
            Canvas.Cursor = null;
            wireReconnectActive = null;
            if (Mouse.Captured == Canvas) Canvas.ReleaseMouseCapture();
            completingWireReconnect = false;
        }
    }

    private void Canvas_LostMouseCapture(object sender, MouseEventArgs e)
    {
        // (only the canvas's own: a descendant's lost capture bubbles here too)
        if (ReferenceEquals(e.OriginalSource, Canvas) && !completingWireReconnect && (wireReconnectActive != null || wireDragPending != null))
            CancelWireDrag();
    }

    private void CancelWireDrag()
    {
        wireDragPending = null;
        if (wireReconnectActive is not { } active) return;
        wireReconnectActive = null;
        active.Visual.Opacity = 1.0;
        active.Visual.IsHitTestVisible = true;
        Canvas.Cursor = null;
        if (Mouse.Captured == Canvas) Canvas.ReleaseMouseCapture();
        active.AnchorConnector.CancelConnecting();
    }

    private void CompleteWireReconnect(WireReconnectSession active, MaterialGraphPin target)
    {
        var wire = active.Wire;
        if (!CanEditGraph || !Connections.Contains(wire) || !IsCurrentPin(wire.From) || !IsCurrentPin(wire.To)) return;

        // The grabbed end goes to a pin of its own kind: the wire's input end to another input, its output end to another output. Dropped anywhere
        // else, the wire stays as it was
        if (target == null || !IsCurrentPin(target) || target.IsInput != active.MovingTarget) return;

        if (target.IsInput)
        {
            if (target == wire.To) return;
            if (wire.From.Owner == target.Owner || WouldCycle(target.Owner, wire.From.Owner))
            {
                Status.Text = "Connect an output to an input without creating a cycle.";
                return;
            }
            if (RejectUnsupportedDirectOutput(target.Input, wire.From))
                return;
            var before = document.Snapshot();
            MaterialGraphDocument.Connect(wire.To.Input, 0, 0, 0, document.Game);
            MaterialGraphDocument.Connect(target.Input, wire.From.Owner.Node.Id, wire.From.Index, wire.From.Mask, document.Game);
            RecordEdit(before, $"Reconnect to {PinName(target)}", target.Owner.Node.Id);
        }
        else
        {
            if (target == wire.From) return;
            if (target.Owner == wire.To.Owner || WouldCycle(wire.To.Owner, target.Owner))
            {
                Status.Text = "Connect an output to an input without creating a cycle.";
                return;
            }
            if (RejectUnsupportedDirectOutput(wire.To.Input, target))
                return;
            var before = document.Snapshot();
            MaterialGraphDocument.Connect(wire.To.Input, target.Owner.Node.Id, target.Index, target.Mask, document.Game);
            RecordEdit(before, $"Reconnect {PinName(wire.To)} to {PinName(target)}", wire.To.Owner.Node.Id);
        }
    }

    private Connector FindVisualConnector(MaterialGraphPin pin)
    {
        if (Canvas.ItemContainerGenerator.ContainerFromItem(pin.Owner) is not DependencyObject container)
            return null;
        return FindDescendant<Connector>(container, c => ReferenceEquals(c.DataContext, pin));
    }

    private IEnumerable<MaterialGraphNode> TargetNodesFor(object value)
    {
        if (value is not MaterialGraphNode node || !CanEditNode(node)) return [];
        if (SelectedNodes.Contains(node) && SelectedNodes.Count > 1) return SelectedNodes;
        return [node];
    }

    /// <summary>Copies <paramref name="nodes"/>; the status says what couldn't be copied. Whether they were</summary>
    internal bool CopyNodes(IEnumerable<MaterialGraphNode> nodes) => Copy(nodes, cut: false);

    //copies nodes, or for a cut only with all they refer to (otherwise the clipboard is as it was): whether they were. The status says what wasn't
    private bool Copy(IEnumerable<MaterialGraphNode> nodes, bool cut)
    {
        var selected = nodes.Where(n => CanEditNode(n)).ToArray();
        if (selected.Length == 0) return false;
        string what = Describe(selected.Select(n => n.Node));
        bool copied;
        IReadOnlyList<string> issues;
        try
        {
            copied = MaterialGraphClipboard.Copy(document, selected.Select(n => n.Node), destination, whole: cut, out issues);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Status.Text = $"The {what} couldn't be {(cut ? "cut" : "copied")}. {error.Message}";
            return false;
        }
        if (!copied)
        {
            if (issues.Count > 0)
                Status.Text = $"The {what} {(selected.Length == 1 ? "wasn't" : "weren't")} cut, as not all {(selected.Length == 1 ? "it refers" : "they refer")} to could be copied:\n{string.Join("\n", issues)}";
            return false;
        }
        Status.Text = issues.Count == 0 ? $"{(cut ? "Cut" : "Copied")} {what}."
            : $"Copied {what}, without what couldn't be copied of what they refer to:\n{string.Join("\n", issues)}";
        return true;
    }

    /// <summary>Cuts <paramref name="nodes"/>: removes them once they've been copied with all they refer to (otherwise they're left, and the status says why)</summary>
    internal void CutNodes(IEnumerable<MaterialGraphNode> nodes)
    {
        var selected = nodes.Where(n => CanEditNode(n)).ToArray();
        if (selected.Length == 0 || !Copy(selected, cut: true)) return;
        var before = document.Snapshot();
        document.Remove(selected.Select(n => n.Node));
        RecordEdit(before, $"Cut {DescribeSelection(selected)}", affectsShaders: selected.Any(n => !n.IsComment));
    }

    /// <summary>
    /// Pastes the clipboard's expressions, their top left at <paramref name="graphOrigin"/>, or for Ctrl+V at the mouse, or near the top left of the view
    /// while it's off the canvas: the same paste again there goes a step down and right of the last
    /// </summary>
    internal void PasteNodes(Point? graphOrigin = null)
    {
        if (!CanEditGraph || !MaterialGraphClipboard.HasContent) return;
        Point origin;
        if (graphOrigin is { } given)
        {
            origin = given;
            lastPaste = null;
        }
        else
        {
            var at = Canvas.IsMouseOver ? Canvas.MouseLocation : Canvas.ViewportLocation + new Vector(65, 55) / Math.Max(Canvas.ViewportZoom, 0.01);
            pasteRepeatCount = lastPaste == at ? pasteRepeatCount + 1 : 0;
            lastPaste = at;
            origin = at + new Vector(30, 30) * pasteRepeatCount;
        }

        var before = document.Snapshot();
        IReadOnlyList<MaterialGraphDocument.Node> pasted;
        IReadOnlyList<string> issues;
        // (finding and porting what they refer to for another game may take a while)
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            pasted = MaterialGraphClipboard.Paste(document, destination, assetPackages, origin, out issues);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // (with any chosen asset it registered before it failed)
            document.Restore(before);
            ReleaseUnusedAssets();
            Status.Text = $"The copied expressions couldn't be pasted. {error.Message}";
            return;
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
        if (pasted.Count == 0) return;
        string what = Describe(pasted);
        RecordEdit(before, $"Paste {what}", pasted.Select(n => n.Id), affectsShaders: pasted.Any(n => !n.IsComment));
        Status.Text = issues.Count == 0 ? $"Pasted {what}." : $"Pasted {what}, but:\n{string.Join("\n", issues)}";
    }

    /// <summary>"2 expressions and 1 comment": what a status says was copied or pasted</summary>
    private static string Describe(IEnumerable<MaterialGraphDocument.Node> nodes)
    {
        var counts = nodes.GroupBy(node => node.IsComment).ToDictionary(group => group.Key, group => group.Count());
        return string.Join(" and ", new[] { (Count: counts.GetValueOrDefault(false), Word: "expression"), (Count: counts.GetValueOrDefault(true), Word: "comment") }
            .Where(part => part.Count > 0).Select(part => $"{part.Count} {part.Word}{(part.Count == 1 ? "" : "s")}"));
    }

    private void Canvas_CommentResizeStarted(object sender, ResizeEventArgs e)
    {
        if (CanEditGraph) resizeStart = document.Snapshot();
    }

    private void Canvas_CommentResizeCompleted(object sender, ResizeEventArgs e)
    {
        var before = resizeStart;
        resizeStart = null;
        // (the frame's binding has written the size as it was dragged: this records it as one edit)
        if (!CanEditGraph || before == null) return;
        if (!before.Nodes.Where(n => n.IsComment).Select(n => n.Size)
                .SequenceEqual(document.Draft.Nodes.Where(n => n.IsComment).Select(n => n.Size)))
            RecordEdit(before, "Resize comment", refresh: false, affectsShaders: false, persisted: true);
    }

    internal void AddCommentFromSelectionArea()
    {
        if (!CanEditGraph || !Canvas.IsSelecting) return;
        Rect area = Canvas.SelectedArea;
        // (cancelled first: releasing the capture could end the selection, selecting what's in the area)
        Canvas.CancelSelecting();
        if (Mouse.Captured is DependencyObject captured && AncestorsOf(captured).Contains(Canvas))
            Mouse.Capture(null);

        CreateComment(area);
    }

    internal void AddCommentAround(IEnumerable<MaterialGraphNode> nodes)
    {
        if (!CanEditGraph) return;
        var targets = nodes.Where(n => n != null && !n.IsDisposed && Nodes.Contains(n)).Distinct().ToArray();
        Rect bounds;
        if (targets.Length > 0)
        {
            var measured = MeasureNodes();
            bounds = CommentBoundsFor(targets.Select(node => Extent(node, measured)));
        }
        else
        {
            Point origin = Canvas.IsMouseOver
                ? Canvas.MouseLocation
                : Canvas.ViewportLocation + new Vector(65, 55) / Math.Max(Canvas.ViewportZoom, 0.01);
            bounds = new Rect(origin, new Size(MaterialGraphDocument.DefaultCommentWidth, MaterialGraphDocument.DefaultCommentHeight));
        }
        CreateComment(bounds);
    }

    private void CreateComment(Rect bounds)
    {
        var before = document.Snapshot();
        var created = document.AddComment(bounds);
        RecordEdit(before, "Add comment", created.Id, affectsShaders: false);
        BeginRenaming(created);
    }

    // (a new comment, however it was added, opens for its text)
    private void BeginRenaming(MaterialGraphDocument.Node comment)
    {
        if (Nodes.FirstOrDefault(n => n.Node.Id == comment.Id) is { } view)
            view.IsEditingInline = true;
    }

    /// <summary>A comment frame around what nodes draw (<see cref="Extent"/>), with room for a one-line header above them</summary>
    private static Rect CommentBoundsFor(IEnumerable<Rect> extents)
    {
        const double padding = 24;
        const double headerHeight = 30;
        var framed = Rect.Empty;
        foreach (var extent in extents) framed.Union(extent);
        // (a comment's size keeps to its minimum)
        return new Rect(framed.X - padding, framed.Y - padding - headerHeight, framed.Width + padding * 2, framed.Height + headerHeight + padding * 2);
    }

    private void NodeContainer_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not ItemContainer { ContextMenu: { } menu } container) return;
        for (int i = menu.Items.Count - 1; i >= 0; i--)
        {
            if (menu.Items[i] is FrameworkElement element && ReferenceEquals(element.Tag, PerNodeMenuItemTag))
                menu.Items.RemoveAt(i);
        }

        if (container.DataContext is not MaterialGraphNode node || !CanEditNode(node)) return;

        menu.Items.Add(new Separator { Tag = PerNodeMenuItemTag });
        menu.Items.Add(new MenuItem
        {
            Header = node.IsComment ? "Rename comment" : node.HasDesc ? "Edit description" : "Add description",
            InputGestureText = "F2",
            Command = new GenericCommand(() => node.IsEditingInline = true),
            Tag = PerNodeMenuItemTag
        });
        if (!node.IsComment)
        {
            var wrapTargets = TargetNodesFor(node).ToArray();
            menu.Items.Add(new MenuItem
            {
                Header = "Wrap in comment box",
                InputGestureText = "C",
                Command = new GenericCommand(() => AddCommentAround(wrapTargets)),
                Tag = PerNodeMenuItemTag
            });
        }

        var options = MaterialGraphNodeConversion.GetOptions(document, node.Node, destination);
        if (options.Count == 0) return;

        menu.Items.Add(new Separator { Tag = PerNodeMenuItemTag });
        foreach (var option in options)
        {
            menu.Items.Add(new MenuItem
            {
                Header = option.Label,
                Command = ConvertNodeCommand,
                CommandParameter = new NodeConversionRequest(node, option.TargetClassName),
                IsEnabled = option.IsEnabled,
                ToolTip = option.ToolTip,
                Tag = PerNodeMenuItemTag
            });
        }
    }

    private void ConvertNode(object value)
    {
        if (value is not NodeConversionRequest request || !CanEditNode(request.Node)) return;
        ConvertNodeTo(request.Node, request.TargetClassName);
    }

    internal bool ConvertNodeTo(MaterialGraphNode node, string targetClassName)
    {
        if (!CanEditNode(node) || string.IsNullOrEmpty(targetClassName)) return false;
        var before = document.Snapshot();
        var converted = MaterialGraphNodeConversion.Convert(document, node.Node, targetClassName, destination);
        if (converted == null)
        {
            Status.Text = $"{MaterialGraphNode.ShortName(node.Node.ClassName)} can't be converted to {MaterialGraphNode.ShortName(targetClassName)}.";
            return false;
        }
        RecordEdit(before, $"Convert {node.Title} to {MaterialGraphNode.ShortName(targetClassName)}", converted.Id);
        return true;
    }

    private static T FindAncestor<T>(DependencyObject current) where T : DependencyObject => AncestorsOf(current).OfType<T>().FirstOrDefault();

    //current, then what it's in: its visual parent, or its logical one where it isn't a Visual
    private static IEnumerable<DependencyObject> AncestorsOf(DependencyObject current)
    {
        for (; current != null; current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
            yield return current;
    }

    private static T FindDescendant<T>(DependencyObject parent, Func<T, bool> predicate) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match && predicate(match)) return match;
            if (FindDescendant(child, predicate) is { } found) return found;
        }
        return null;
    }
}
