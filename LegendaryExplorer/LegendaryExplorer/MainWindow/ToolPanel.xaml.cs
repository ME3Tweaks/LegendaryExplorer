using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using LegendaryExplorer.Misc.AppSettings;

namespace LegendaryExplorer.MainWindow;

public partial class ToolPanel : ToolListControl
{
    private const double Gap = 8;
    private const double TileHeight = 79;
    private const double TileWidth = 2 * TileHeight;
    private const double TileScale = 1 / LEXMainWindow.ContentScale;
    private const double RowStride = TileHeight + Gap;
    private const int Columns = 4;
#if DEBUG
    private const int VisibleRows = 3; // The extra category row leaves room for one fewer tool row.
#else
    private const int VisibleRows = 4;
#endif
    private readonly Dictionary<Tool, ContentControl> tiles = [];
    private int firstRow;
    private bool updatingPositionBar;

    public event EventHandler<Tool> ToolMouseOver;
    public Tool SelectedTool { get; private set; }
    // The settings checkbox takes effect when the launcher is next opened.
    public bool AnimateStarfields { get; } = !Settings.MainWindow_DisableTransparencyAndAnimations;
    public bool SupportsTouch { get; } = Tablet.TabletDevices.Cast<TabletDevice>().Any(device => device.Type == TabletDeviceType.Touch);
    private int TotalRows => (tools.Count + Columns - 1) / Columns;
    private int LastFirstRow => Math.Max(0, TotalRows - VisibleRows);

    public ToolPanel()
    {
        InitializeComponent();
        TileGrid.Columns = Columns;
        TileGrid.Width = (TileWidth + Gap) * Columns;
        Shelf.Height = VisibleRows * RowStride;
    }

    public void SetTools(IEnumerable<Tool> source, string heading, Tool preferred = null) =>
        ApplyTools(source, heading, preferred, 0, 0);

    /// <summary>Returns true when the final favorite was removed from a focused tile.</summary>
    public bool RefreshFavorites(IEnumerable<Tool> source)
    {
        bool hadTileFocus = TileGrid.IsKeyboardFocusWithin;
        bool hadStarFocus = Keyboard.FocusedElement is ToggleButton;
        ApplyTools(source, Heading.Text, SelectedTool, tools.IndexOf(SelectedTool), firstRow);
        if (!hadTileFocus) return false;
        if (SelectedTool == null) return true;
        FocusSelectedTile(hadStarFocus);
        return false;
    }

    private void ApplyTools(IEnumerable<Tool> source, string heading, Tool preferred, int fallbackIndex, int previousRow)
    {
        SetToolList(source);
        Heading.Text = heading;
        firstRow = 0;
        tiles.Clear();
        TileGrid.Children.Clear();
        var template = (ControlTemplate)FindResource("ToolTile");
        foreach (Tool tool in tools)
        {
            var starfield = new ImageBrush(LauncherToolArtwork.GetStarfield(tool))
            {
                Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Bottom
            };
            starfield.Freeze();
            var tile = new ContentControl
            {
                DataContext = tool,
                Content = LauncherToolArtwork.GetImage(tool),
                Background = starfield,
                Template = template,
                Focusable = false,
                IsTabStop = false,
                Width = TileWidth,
                Height = TileHeight,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                // The grid cells scale with the launcher. Each tile keeps its original size.
                LayoutTransform = new ScaleTransform(TileScale, TileScale),
            };
            tiles.Add(tool, tile);
            TileGrid.Children.Add(tile);
        }

        EmptyMessage.Visibility = tools.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyMessage.Text = heading switch
        {
            "Favorites" => "Use the star on a tool to add it to your favorites.",
            "Search results" => "No matching tools.",
            _ => "No tools in this category."
        };
        TileGrid.Height = TotalRows * RowStride;
        Tool selected = preferred != null && tiles.ContainsKey(preferred)
            ? preferred
            : tools.Count == 0 ? null : tools[Math.Clamp(fallbackIndex, 0, tools.Count - 1)];
        SetSelectedTool(selected, true);
        int selectedRow = selected == null ? 0 : tools.IndexOf(selected) / Columns;
        ScrollToRow(Math.Clamp(previousRow, selectedRow - VisibleRows + 1, selectedRow));
    }

    /// <summary>Moves through the current tools without taking keyboard focus from search.</summary>
    public bool MoveSelection(Key key)
    {
        bool inTiles = TileGrid.IsKeyboardFocusWithin;
        int delta;
        switch (key)
        {
            case Key.Left: delta = -1; break;
            case Key.Right: delta = 1; break;
            case Key.Up: delta = inTiles ? -Columns : -1; break;
            case Key.Down: delta = inTiles ? Columns : 1; break;
            case Key.PageUp: return MovePage(-1, inTiles);
            case Key.PageDown: return MovePage(1, inTiles);
            case Key.Home: delta = -tools.Count; break;
            case Key.End: delta = tools.Count; break;
            default: return false;
        }
        if (tools.Count == 0) return false;

        int index = Math.Clamp(tools.IndexOf(SelectedTool) + delta, 0, tools.Count - 1);
        int row = index / Columns;
        if (row < firstRow) ScrollToRow(row);
        else if (row >= firstRow + VisibleRows) ScrollToRow(row - VisibleRows + 1);
        SetSelectedTool(tools[index]);
        if (inTiles) FocusSelectedTile();
        return true;
    }

    private void SetSelectedTool(Tool tool, bool notifyEvenIfUnchanged = false)
    {
        if (SelectedTool == tool && !notifyEvenIfUnchanged) return;
        if (SelectedTool != null && tiles.TryGetValue(SelectedTool, out var previous)) Selector.SetIsSelected(previous, false);
        SelectedTool = tool;
        if (tool != null) Selector.SetIsSelected(tiles[tool], true);
        ToolMouseOver?.Invoke(this, tool);
    }

    private void FocusSelectedTile(bool focusStar = false)
    {
        if (SelectedTool == null) return;
        var tile = tiles[SelectedTool];
        tile.ApplyTemplate();
        if (tile.Template.FindName("OpenTool", tile) is Button button) button.Focus();
        // Focusing the tile reveals its star even when the pointer is elsewhere.
        if (focusStar && tile.Template.FindName("StarButton", tile) is ToggleButton star) star.Focus();
    }

    private void Tile_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Tool tool } && tiles.ContainsKey(tool))
            SetSelectedTool(tool);
    }

    private void Tile_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var tile = (Grid)sender;
        // Use the arranged size so the clip and outline follow layout rounding at different DPI scales.
        double width = e.NewSize.Width;
        double height = e.NewSize.Height;
        double cut = Math.Min(10, Math.Min(width, height) / 2);
        var shape = new StreamGeometry();
        using (var context = shape.Open())
        {
            context.BeginFigure(new Point(cut, 0), isFilled: true, isClosed: true);
            context.LineTo(new Point(width, 0), true, false);
            context.LineTo(new Point(width, height - cut), true, false);
            context.LineTo(new Point(width - cut, height), true, false);
            context.LineTo(new Point(0, height), true, false);
            context.LineTo(new Point(0, cut), true, false);
        }
        shape.Freeze();
        tile.Clip = shape;
    }

    private void Tile_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Tool tool } && tiles.ContainsKey(tool))
            SetSelectedTool(tool);
    }

    private void OnPanelKeyDown(object sender, KeyEventArgs e)
    {
        if (TileGrid.IsKeyboardFocusWithin && Keyboard.Modifiers == ModifierKeys.None && MoveSelection(e.Key))
            e.Handled = true;
    }

    private void ScrollToRow(int row)
    {
        firstRow = Math.Clamp(row, 0, LastFirstRow);
        Shelf.ScrollToVerticalOffset(firstRow * RowStride);
        UpdatePager();
    }

    private void UpdatePager()
    {
        bool pages = TotalRows > VisibleRows;
        PageControls.Visibility = pages ? Visibility.Visible : Visibility.Collapsed;
        PreviousPage.IsEnabled = firstRow > 0;
        NextPage.IsEnabled = firstRow < LastFirstRow;
        updatingPositionBar = true;
        try
        {
            PositionBar.Visibility = pages ? Visibility.Visible : Visibility.Hidden;
            PositionBar.Maximum = LastFirstRow;
            PositionBar.ViewportSize = VisibleRows;
            PositionBar.LargeChange = VisibleRows;
            PositionBar.Value = firstRow;
        }
        finally
        {
            updatingPositionBar = false;
        }
    }

    private void Shelf_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        int row = Math.Clamp((int)Math.Round(e.VerticalOffset / RowStride), 0, LastFirstRow);
        if (firstRow == row) return;
        firstRow = row;
        UpdatePager();
    }

    private void Shelf_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0 || LastFirstRow == 0) return;
        int steps = Math.Max(1, Math.Abs(e.Delta) / Mouse.MouseWheelDeltaForOneLine);
        ScrollToRow(firstRow - Math.Sign(e.Delta) * steps);
        e.Handled = true;
    }

    private void PositionBar_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!updatingPositionBar) ScrollToRow((int)Math.Round(e.NewValue));
    }

    private bool MovePage(int direction, bool focus)
    {
        int row = Math.Clamp(firstRow + direction * VisibleRows, 0, LastFirstRow);
        if (row == firstRow) return false;
        ScrollToRow(row);
        SetSelectedTool(tools[row * Columns]);
        if (focus) FocusSelectedTile();
        return true;
    }

    private void PreviousPage_Click(object sender, RoutedEventArgs e) => MovePage(-1, false);
    private void NextPage_Click(object sender, RoutedEventArgs e) => MovePage(1, false);
}
