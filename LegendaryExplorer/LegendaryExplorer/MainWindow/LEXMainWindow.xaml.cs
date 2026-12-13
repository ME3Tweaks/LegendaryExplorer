using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using LegendaryExplorer.Misc.AppSettings;
using LegendaryExplorer.SharedUI.Interfaces;
using LegendaryExplorer.Startup;
using LegendaryExplorer.UnrealExtensions;
using LegendaryExplorerCore;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Helpers;

namespace LegendaryExplorer.MainWindow;

public partial class LEXMainWindow : Window
{
    public const double ContentScale = 1.1;

    private const string CoreEditors = "Core Editors";
    private const string Favorites = "Favorites";
    private const string AllTools = "All Tools";
    private readonly List<RadioButton> categoryButtons = [];
    private RadioButton selectedCategory;

    public LEXMainWindow()
    {
        InitializeComponent();

        // Run initial setup if it is incomplete or no game path is configured.
        if (!Settings.MainWindow_CompletedInitialSetup ||
            (ME1Directory.DefaultGamePath == null && ME2Directory.DefaultGamePath == null &&
             ME3Directory.DefaultGamePath == null && LegendaryExplorerCoreLibSettings.Instance.LEDirectory == null))
        {
            new InitialSetup().ShowDialog();
        }

        AddCategory(AllTools);
        var core = AddCategory(CoreEditors);
        AddCategory("Cinematic Tools");
        AddCategory("Audio Tools");
        AddCategory("Meshes & Textures", "Meshes + Textures");
        AddCategory("Extract & Repack", "Extractors + Repackers");
        AddCategory("Utilities");
#if DEBUG
        AddCategory("Toolset Devs");
#endif
        DetailMeasure.ItemsSource = ToolSet.Items;
        MainToolPanel.ToolMouseOver += DisplayTool;
        LauncherHeader.SearchBox.TextChanged += SearchChanged;
        ToolSet.FavoritesChanged += FavoritesChanged;
        ArrangeCategoryTabs();
        var startupCategory = ToolSet.Items.Any(tool => tool.open != null && tool.IsFavorited)
            ? FavoritesButton
            : core;
        startupCategory.IsChecked = true;
        Task.Run(TLKLoader.LoadSavedTlkList);
    }

    public void TransitionFromSplashToMainWindow()
    {
        Show();
        DPIAwareSplashScreen.DestroySplashScreen();
        DependencyCheck.CheckDependencies(this);
    }

    private RadioButton AddCategory(string label, string category = null)
    {
        var text = new TextBlock { Text = label, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var tab = new RadioButton
        {
            Tag = category ?? label,
            Style = (Style)FindResource("CategoryTab")
        };
        text.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Foreground)) { Source = tab });
        if (label == AllTools)
        {
            var group = new DockPanel();
            var glyph = new Path
            {
                Data = Geometry.Parse("M1,1 H5 V5 H1 Z M8,1 H12 V5 H8 Z M1,8 H5 V12 H1 Z M8,8 H12 V12 H8 Z"),
                StrokeThickness = 1, Width = 13, Height = 13, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            };
            glyph.SetBinding(Shape.StrokeProperty, new Binding(nameof(Foreground)) { Source = tab });
            group.Children.Add(glyph);
            group.Children.Add(text);
            tab.Content = group;
        }
        else
        {
            tab.Content = text;
        }
        AutomationProperties.SetName(tab, label);
        tab.Checked += Category_Checked;
        categoryButtons.Add(tab);
        CategoryTabs.Children.Add(tab);
        return tab;
    }

    private void ArrangeCategoryTabs()
    {
        var tabWidths = new double[categoryButtons.Count];
        for (int i = 0; i < categoryButtons.Count; i++)
        {
            var content = (FrameworkElement)categoryButtons[i].Content;
            content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            tabWidths[i] = Math.Ceiling(content.DesiredSize.Width) + 10;
        }

#if DEBUG
        // The developer tab makes two rows of four at the fixed launcher width.
        CategoryTabs.RowDefinitions.Add(new RowDefinition { Height = new GridLength(33) });
        CategoryTabs.RowDefinitions.Add(new RowDefinition { Height = new GridLength(33) });
        for (int i = 0; i < 4; i++)
        {
            CategoryTabs.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(Math.Max(tabWidths[i], tabWidths[i + 4]), GridUnitType.Star)
            });
        }

        for (int i = 0; i < categoryButtons.Count; i++)
        {
            Grid.SetRow(categoryButtons[i], i / 4);
            Grid.SetColumn(categoryButtons[i], i % 4);
        }
#else
        CategoryTabs.RowDefinitions.Add(new RowDefinition { Height = new GridLength(38) });
        for (int i = 0; i < categoryButtons.Count; i++)
        {
            CategoryTabs.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(tabWidths[i], GridUnitType.Star)
            });
            Grid.SetColumn(categoryButtons[i], i);
        }
#endif
    }

    private void Category_Checked(object sender, RoutedEventArgs e)
    {
        selectedCategory = (RadioButton)sender;
        if (LauncherHeader.SearchBox.Text.Length > 0)
            LauncherHeader.SearchBox.Clear();
        else
            ShowCategory();
    }

    private void ShowCategory()
    {
        string category = (string)selectedCategory.Tag;
        IEnumerable<Tool> tools = ToolSet.Items.Where(tool => tool.open != null);
        tools = category switch
        {
            AllTools => tools,
            Favorites => tools.Where(tool => tool.IsFavorited),
            _ => tools.Where(tool => tool.category == category || tool.category2 == category)
        };
        Tool preferred = category == CoreEditors ? ToolSet.Items.FirstOrDefault(tool => tool.name == "Package Editor") : null;
        MainToolPanel.SetTools(tools, AutomationProperties.GetName(selectedCategory), preferred);
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        string query = LauncherHeader.SearchBox.Text.Trim();
        if (query.Length == 0)
        {
            if (selectedCategory.IsChecked == true)
                ShowCategory();
            else
                selectedCategory.IsChecked = true;
            return;
        }
        selectedCategory.IsChecked = false;
        var results = SearchTools(ToolSet.Items, query, out var exactMatch);
        MainToolPanel.SetTools(results, "Search results", exactMatch);
    }

    /// <summary>
    /// Keep the toolset's any-word fuzzy search. Enter launches the selected result, so a
    /// complete tool name takes precedence over alphabetically earlier matches such as "Editor".
    /// </summary>
    internal static List<Tool> SearchTools(IEnumerable<Tool> tools, string query, out Tool exactMatch)
    {
        string[] words = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string fullName = string.Join(' ', words);
        var results = new List<Tool>();
        exactMatch = null;
        foreach (var tool in tools)
        {
            if (tool.open == null)
                continue;

            if (string.Equals(tool.name, fullName, StringComparison.OrdinalIgnoreCase))
            {
                exactMatch = tool;
                results.Add(tool);
                continue;
            }

            var nameWords = tool.name.ToLowerInvariant().Split(' ');
            if (words.Any(word => tool.tags.FuzzyMatch(word) || nameWords.FuzzyMatch(word)))
                results.Add(tool);
        }
        return results;
    }

    private void FavoritesChanged(object sender, EventArgs e)
    {
        if (FavoritesButton.IsChecked == true)
        {
            var favorites = ToolSet.Items.Where(tool => tool.open != null && tool.IsFavorited);
            if (MainToolPanel.RefreshFavorites(favorites))
                FavoritesButton.Focus();
        }
    }

    private void DisplayTool(object sender, Tool tool)
    {
        DetailIcon.Source = tool == null ? null : LauncherToolArtwork.GetImage(tool);
        DetailPlate.Visibility = tool == null ? Visibility.Hidden : Visibility.Visible;
        DetailName.Text = tool?.name;
        DetailText.Text = tool?.description;
        DetailScroll.ScrollToTop();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var search = LauncherHeader.SearchBox;
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            search.Focus();
            search.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && search.Text.Length > 0)
        {
            search.Clear();
            search.Focus();
            e.Handled = true;
        }
        else if (search.IsKeyboardFocused)
        {
            if (e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown)
                e.Handled = MainToolPanel.MoveSelection(e.Key);
            else if (e.Key == Key.Enter && MainToolPanel.SelectedTool?.open is Action open)
            {
                e.Handled = true;
                open();
            }
        }
    }

    private void BackgroundMouseDown(object sender, MouseButtonEventArgs e) => DragFromBackground(e);

    internal void DragFromBackground(MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            return;

        var search = LauncherHeader.SearchBox;
        if (search.IsKeyboardFocused)
            search.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
        DragMove();
    }

    /// <summary>Set to false by an editor that vetoes closing the toolset.</summary>
    public static bool IsAllowedToClose;
    private bool closingSubWindows;

    private void MainWindow_Closing(object sender, CancelEventArgs e)
    {
        if (closingSubWindows)
        {
            e.Cancel = true;
            return;
        }

        closingSubWindows = true;
        try
        {
            IsAllowedToClose = TryCloseToolWindows(() => Application.Current.Windows.OfType<Window>().Where(w => w != this));
            e.Cancel = !IsAllowedToClose;
        }
        finally
        {
            closingSubWindows = false;
        }
    }

    /// <summary>
    /// Ask editors to close before their owners so they can cancel. A persistent tool window
    /// such as Terrain Editor hides on Close and is disposed by its owner after the user confirms.
    /// Recheck the open windows because closing one can close others or open a new dialog.
    /// </summary>
    internal static bool TryCloseToolWindows(Func<IEnumerable<Window>> openWindows)
    {
        IsAllowedToClose = true;
        var windows = openWindows().OrderByDescending(OwnerDepth).ToArray();
        foreach (var window in windows)
        {
            if (!openWindows().Contains(window) || (window is ICloseWithOwner && window.Owner != null))
                continue;

            // An editor opened during shutdown has not had a chance to veto its owner's close.
            if (window.OwnedWindows.OfType<Window>().Any(child => child is not ICloseWithOwner))
                return false;

            window.Close();
            if (!IsAllowedToClose || openWindows().Contains(window))
                return false;
        }

        return !openWindows().Any();
    }

    /// <summary>WPF skips a child's Closing event when its owner closes first.</summary>
    private static int OwnerDepth(Window window)
    {
        int depth = 0;
        for (var owner = window.Owner; owner != null; owner = owner.Owner)
            depth++;
        return depth;
    }

    protected override void OnClosed(EventArgs e)
    {
        ToolSet.FavoritesChanged -= FavoritesChanged;
        base.OnClosed(e);
    }

    private void CloseCommand_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        if (!closingSubWindows)
            Close();
    }

    private void MinimizeCommand_Executed(object sender, ExecutedRoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
}
