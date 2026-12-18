using LegendaryExplorer.Tools.AssetDatabase;
using LegendaryExplorer.Lightmaps.Lightmass;
using LegendaryExplorer.Misc;
using LegendaryExplorer.Misc.AppSettings;
using LegendaryExplorer.SharedUI;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Misc;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.SharpDX;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Microsoft.Win32;
using LegendaryExplorer.Tools.PackageEditor;
using LegendaryExplorer.UserControls.ExportLoaderControls;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace LegendaryExplorer.Tools.LevelEditor;

public partial class LevelEditor
{
    private string _actorFilterText = "";
    private bool _isSyncingOutlinerSelection;

    // Store expansion by group identity, not its recycled visual container.
    // A level subgroup has independent state within each category.
    private readonly Dictionary<(string Category, object Name), OutlinerGroupState> _outlinerGroupStates = [];

    internal OutlinerGroupState GetOutlinerGroupState(CollectionViewGroup group)
    {
        string category = null;
        if (GroupActorsByCategory && group.IsBottomLevel)
        {
            category = ActorsView.Groups.Cast<CollectionViewGroup>()
                .FirstOrDefault(parent => parent.Items.Contains(group))?.Name as string;
        }
        var key = (category, group.Name);
        if (!_outlinerGroupStates.TryGetValue(key, out var state))
        {
            // Categories start collapsed; levels, including those inside a category, start expanded.
            _outlinerGroupStates[key] = state = new OutlinerGroupState
            {
                Category = group.Name is string name ? RenderContext.GetCategoryState(name) : null,
                IsExpanded = group.Name is not string
            };
        }
        return state;
    }

    /// <summary>The categories of the open levels' actors, whatever the outliner's search and grouping. Updated as the View menu opens</summary>
    public IReadOnlyList<OutlinerCategoryState> ViewMenuCategories { get; private set; } = [];

    private void ViewMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        // The event bubbles up from the categories' own submenu, whose items must stay as they are while it opens.
        if (e.OriginalSource != sender) return;
        ViewMenuCategories = [.. Actors.Select(actor => actor.Category).Distinct().Order(StringComparer.CurrentCulture).Select(RenderContext.GetCategoryState)];
        OnPropertyChanged(nameof(ViewMenuCategories));
    }

    private void CollapseOutlinerGroups_Clicked(object sender, RoutedEventArgs e)
    {
        // Include cached groups hidden by the current search as well as unrealized groups.
        foreach (var state in _outlinerGroupStates.Values) state.IsExpanded = false;
        foreach (CollectionViewGroup group in ActorsView.Groups) CollapseGroup(group);

        void CollapseGroup(CollectionViewGroup group)
        {
            GetOutlinerGroupState(group).IsExpanded = false;
            if (!group.IsBottomLevel)
            {
                foreach (CollectionViewGroup child in group.Items) CollapseGroup(child);
            }
        }
    }

    private void RevealActorInOutliner(ActorProxy actor)
    {
        foreach (CollectionViewGroup group in ActorsView.Groups)
        {
            if (group.IsBottomLevel)
            {
                if (group.Name == actor.OwningFile) GetOutlinerGroupState(group).IsExpanded = true;
            }
            else if (Equals(group.Name, actor.Category))
            {
                GetOutlinerGroupState(group).IsExpanded = true;
                foreach (CollectionViewGroup level in group.Items)
                {
                    if (level.Name == actor.OwningFile) GetOutlinerGroupState(level).IsExpanded = true;
                }
            }
        }
        // A hidden outliner (another tab is in front) has no rows to scroll to: scroll when it's shown, if the actor is still selected then.
        if (!MeshExportsList.IsVisible)
        {
            _revealWhenOutlinerShown = actor;
            return;
        }
        _revealWhenOutlinerShown = null;
        MeshExportsList.UpdateLayout();
        // A group that just expanded has its rows placed by estimated heights, so the first scroll can land
        // up to a group's worth off. Its rows are measured by then, so scrolling again lands on the actor.
        for (int attempt = 0; attempt < 3 && !IsOutlinerRowInView(actor); attempt++)
        {
            MeshExportsList.ScrollIntoView(actor);
            MeshExportsList.UpdateLayout();
        }
    }

    //the actor revealed while the outliner was hidden
    private ActorProxy _revealWhenOutlinerShown;

    private void MeshExportsList_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!MeshExportsList.IsVisible || _revealWhenOutlinerShown is null) return;
        // Once the tab's content is laid out, so the rows can be measured.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var actor = _revealWhenOutlinerShown;
            _revealWhenOutlinerShown = null;
            if (actor is not null && RenderContext.IsActorSelected(actor) && MeshExportsList.IsVisible) RevealActorInOutliner(actor);
        });
    }

    private bool IsOutlinerRowInView(ActorProxy actor)
    {
        if (MeshExportsList.ItemContainerGenerator.ContainerFromItem(actor) is not ListBoxItem { IsVisible: true } row) return false;
        // The list's scroll viewer fills it: no border, padding or horizontal scroll bar.
        Rect bounds = row.TransformToAncestor(MeshExportsList).TransformBounds(new Rect(row.RenderSize));
        return bounds.Top >= -0.5 && bounds.Bottom <= MeshExportsList.ActualHeight + 0.5;
    }

    private bool _groupActorsByCategory = true;
    public bool GroupActorsByCategory
    {
        get => _groupActorsByCategory;
        set
        {
            if (SetProperty(ref _groupActorsByCategory, value))
            {
                OnPropertyChanged(nameof(GroupActorsByLevel));
                UpdateOutlinerGrouping();
            }
        }
    }

    public bool GroupActorsByLevel
    {
        get => !GroupActorsByCategory;
        set { if (value) GroupActorsByCategory = false; }
    }

    private void UpdateOutlinerGrouping()
    {
        var selection = RenderContext.SelectedActors.ToArray();
        _isSyncingOutlinerSelection = true;
        try
        {
            using (ActorsView.DeferRefresh())
            {
                ActorsView.GroupDescriptions.Clear();
                ActorsView.SortDescriptions.Clear();
                if (GroupActorsByCategory)
                {
                    ActorsView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ActorProxy.Category)));
                    ActorsView.SortDescriptions.Add(new SortDescription(nameof(ActorProxy.Category), ListSortDirection.Ascending));
                }
                // Keep package identity and package actions available in both modes.
                ActorsView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ActorProxy.OwningFile)));
                ActorsView.SortDescriptions.Add(new SortDescription(nameof(ActorProxy.OwningFileName), ListSortDirection.Ascending));
                ActorsView.SortDescriptions.Add(new SortDescription(nameof(ActorProxy.DisplayText), ListSortDirection.Ascending));
                ActorsView.SortDescriptions.Add(new SortDescription("Export.UIndex", ListSortDirection.Ascending));
            }
        }
        finally
        {
            _isSyncingOutlinerSelection = false;
        }
        // Refresh can temporarily clear ListBox selection. Restore without moving the camera.
        SetSelection(selection, focus: false);
        if (RenderContext.PrimarySelectedActor is { } primary) MeshExportsList?.ScrollIntoView(primary);
    }

    private bool ActorFilter(object obj)
    {
        if (string.IsNullOrEmpty(_actorFilterText)) return true;
        return obj is ActorProxy actor &&
               (actor.DisplayText.Contains(_actorFilterText, StringComparison.OrdinalIgnoreCase)
                || actor.ClassName.Contains(_actorFilterText, StringComparison.OrdinalIgnoreCase)
                || actor.CoverageLabel.Contains(_actorFilterText, StringComparison.OrdinalIgnoreCase)
                || actor.Category.Contains(_actorFilterText, StringComparison.OrdinalIgnoreCase)
                || (int.TryParse(_actorFilterText.TrimStart('#'), out int index) && actor.Export?.UIndex == index));
    }

    private void ActorFilter_TextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _actorFilterText = ((TextBox)sender).Text.Trim();
        _isSyncingOutlinerSelection = true;
        try
        {
            ActorsView.Refresh();
        }
        finally
        {
            _isSyncingOutlinerSelection = false;
        }
        SyncOutlinerSelection();
    }

    private void SyncOutlinerSelection()
    {
        if (MeshExportsList is null || _isSyncingOutlinerSelection) return;
        _isSyncingOutlinerSelection = true;
        try
        {
            var desired = RenderContext.SelectedActors.Where(ActorFilter).ToHashSet();
            if (desired.Count == 0)
            {
                if (MeshExportsList.SelectedItems.Count > 0) MeshExportsList.UnselectAll();
                return;
            }
            var current = MeshExportsList.SelectedItems.OfType<ActorProxy>().ToHashSet();
            // Only what differs: clearing and adding back a large selection costs WPF's Selector a search of its selection per item
            if (current.Count > 0 && !current.Overlaps(desired))
            {
                MeshExportsList.UnselectAll();
                current.Clear();
            }
            else
            {
                foreach (var actor in current.Where(a => !desired.Contains(a)).ToList()) MeshExportsList.SelectedItems.Remove(actor);
            }
            foreach (var actor in RenderContext.SelectedActors)
            {
                if (desired.Contains(actor) && !current.Contains(actor)) MeshExportsList.SelectedItems.Add(actor);
            }
        }
        finally
        {
            _isSyncingOutlinerSelection = false;
        }
    }

    private void MeshExportsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingOutlinerSelection) return;
        // WPF deselects a row itself when the row leaves the list, as live grouping does with a selected actor whose category changes (it comes back
        // unselected): that isn't the user's doing, so the selection stays, and its row is selected again once WPF is done
        if (e.AddedItems.Count == 0 && !e.RemovedItems.Cast<object>().Any(MeshExportsList.Items.Contains))
        {
            Dispatcher.InvokeAsync(SyncOutlinerSelection, DispatcherPriority.Background);
            return;
        }
        // Selection order is kept, so the row chosen last becomes the active pivot: for a Shift range, which WPF adds in the list's order, the row clicked or
        // moved to, which ListBoxItem focuses before it's selected. Without Ctrl, Extended mode replaces selection rather than toggling, so drop any actors
        // hidden by an active filter.
        var ordered = RenderContext.SelectedActors.ToList();
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            var visibleSelected = MeshExportsList.SelectedItems.OfType<ActorProxy>().ToHashSet();
            ordered.RemoveAll(a => !visibleSelected.Contains(a));
        }
        foreach (var removed in e.RemovedItems.OfType<ActorProxy>())
        {
            ordered.Remove(removed);
        }
        var chosen = (Keyboard.FocusedElement as ListBoxItem)?.DataContext as ActorProxy;
        foreach (var added in e.AddedItems.OfType<ActorProxy>().OrderBy(a => a == chosen))
        {
            ordered.Remove(added);
            ordered.Add(added);
        }
        // Only focus camera on an unmodified single-actor click in the Outliner (not while building a multi-selection).
        bool focus = ordered.Count == 1 && e.AddedItems.Count == 1 && Keyboard.Modifiers == ModifierKeys.None;
        SetSelection(ordered, focus: focus, syncOutliner: false);
    }

    /// <summary>
    /// Runs a programmatic mutation on <see cref="Actors"/> while suppressing WPF Outliner
    /// <see cref="MeshExportsList_SelectionChanged"/> events, then reconciles Outliner highlights.
    /// </summary>
    private void MutateActors(Action mutation)
    {
        bool wasSyncing = _isSyncingOutlinerSelection;
        _isSyncingOutlinerSelection = true;
        try
        {
            mutation();
        }
        finally
        {
            _isSyncingOutlinerSelection = wasSyncing;
        }
        if (!wasSyncing) SyncOutlinerSelection();
    }

    private void ActorRow_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { IsSelected: true, DataContext: ActorProxy actor }
            && Keyboard.Modifiers == ModifierKeys.None
            && SelectionCount > MeshExportsList.SelectedItems.Count)
        {
            // Clicking the sole visible selected row won't fire SelectionChanged in WPF;
            // replace the selection explicitly so actors hidden by an active filter are dropped.
            SetSelection([actor], focus: false, syncOutliner: false);
        }
    }

    private void ActorRow_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { IsSelected: true } item && SelectionCount > 1)
        {
            // Keep the multi-selection intact when opening the context menu on an already-selected outliner row.
            item.Focus();
            e.Handled = true;
        }
    }

    private void SelectAndRevealActor(ActorProxy actor, bool focus = true)
    {
        if (!ActorFilter(actor)) ActorFilter_TextBox.Clear();
        SelectActor(actor, focus);
        RevealActorInOutliner(actor);
    }

    private void Goto_TextBox_KeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Return && !e.IsRepeat)
        {
            GotoButton_Clicked(null, null);
        }
    }

    private void GotoButton_Clicked(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(Goto_TextBox.Text, out int uIdx)
            && Actors.FirstOrDefault(a => a.Export?.UIndex == uIdx) is ActorProxy actor)
        {
            SelectAndRevealActor(actor);
        }
    }
}
