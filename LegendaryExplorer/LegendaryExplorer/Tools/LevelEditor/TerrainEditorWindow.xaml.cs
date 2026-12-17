using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.SharedUI.Interfaces;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// The Terrain editor: the selected terrain's Manage, Sculpt and Paint tabs. Its data is the Level Editor, which does the work: it owns the selection, the
/// asset picker and the undo history (<see cref="LevelEditor.OpenTerrainEditorCommand"/>)
/// </summary>
public partial class TerrainEditorWindow : TrackingNotifyPropertyChangedWindowBase, ICloseWithOwner
{
    private readonly LevelEditor editor;
    //whether it closes, not hides: the editor is closing
    private bool closing;

    internal TerrainEditorWindow(LevelEditor editor) : base("Level Editor Terrain Editor", false, followAppTheme: false)
    {
        this.editor = editor;
        Owner = editor;
        DataContext = editor;
        InitializeComponent();
        EditorTitleBar.Apply(this);
        Activated += (_, _) => editor.RefreshTerrainChoices();
        IsVisibleChanged += (_, _) => OnTabChanged();
    }

    /// <summary>Closes it, as the editor closes</summary>
    internal void CloseForGood()
    {
        closing = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (closing || e.Cancel) return;
        // (kept, to open where it was; the tool in use, whose controls it has, stops)
        e.Cancel = true;
        editor.StopTerrainTool();
        Hide();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None) e.Handled = editor.StopTerrainTool();
    }

    //(the lists and boxes in the tabs raise it too)
    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source == Tabs) OnTabChanged();
    }

    //(hidden, no tab is open)
    private void OnTabChanged() => editor.OnTerrainEditorTabChanged(paintTab: IsVisible && Tabs.SelectedItem == PaintTab, sculptTab: IsVisible && Tabs.SelectedItem == SculptTab);

    private void TerrainChoices_DropDownOpened(object sender, EventArgs e) => editor.RefreshTerrainChoices();

    private void AddLayer_Click(object sender, RoutedEventArgs e)
    {
        if (AddLayerButton.ContextMenu is not { } menu) return;
        menu.DataContext = AddLayerButton.DataContext;
        menu.PlacementTarget = AddLayerButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void TerrainLayerEdit_Click(object sender, RoutedEventArgs e) => editor.TerrainLayerEdit_Click(sender, e);
    private void TerrainLayerSetup_Changed(object sender, SelectionChangedEventArgs e) => editor.TerrainLayerSetup_Changed(sender, e);
    private void TerrainFilteredMaterialEdit_Click(object sender, RoutedEventArgs e) => editor.TerrainFilteredMaterialEdit_Click(sender, e);
    private void TerrainLayerMaterial_Click(object sender, RoutedEventArgs e) => editor.TerrainLayerMaterial_Click(sender, e);
    private void TerrainLayerMaterialTool_Click(object sender, RoutedEventArgs e) => editor.TerrainLayerMaterialTool_Click(sender, e);
    private void NewTerrainMaterial_Click(object sender, RoutedEventArgs e) => editor.NewTerrainMaterial_Click(sender, e);
}
