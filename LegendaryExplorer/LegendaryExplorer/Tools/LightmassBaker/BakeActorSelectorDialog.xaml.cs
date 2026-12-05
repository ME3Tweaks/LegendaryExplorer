using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using LegendaryExplorer.Lightmaps.Lightmass;
using LegendaryExplorer.Misc;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorerCore.Misc;

namespace LegendaryExplorer.Tools.LightmassBaker;

public sealed class BakeActorRow : NotifyPropertyChangedBase
{
    public string FullPath { get; init; }
    public string Name { get; init; }
    public string Kind { get; init; }
    public string Details { get; init; }
    public int UIndex { get; init; }
    public string IdText => UIndex > 0 ? $"#{UIndex}" : "—";
    public bool ChangedSinceBake { get; init; }
    public string ChangedText => ChangedSinceBake ? "Changed" : "";
    /// <summary>An entry of the file's actor filter that isn't one of its bakeable actors</summary>
    public bool IsCustomEntry { get; init; }

    private bool isSelected;
    public bool IsSelected
    {
        get => isSelected;
        set => SetProperty(ref isSelected, value);
    }
}

/// <summary>
/// Lets the user choose a subset of bakeable actors in a level file for the Lightmass Baker.
/// Unchecked actors remain in the scene to cast shadows and bounce light.
/// </summary>
public partial class BakeActorSelectorDialog : TrackingNotifyPropertyChangedWindowBase
{
    private const string AllKindsLabel = "All types";

    private readonly string packagePath;
    private readonly IReadOnlyList<string> initialSelection;
    private readonly ObservableCollectionExtended<BakeActorRow> allActors = [];
    private readonly DispatcherTimer searchTimer;
    private CancellationTokenSource loadCts;
    private bool suppressSelectionUpdates;
    private bool closed;
    private int visibleCount;

    public ICollectionView ActorsView { get; }
    public ObservableCollectionExtended<string> KindFilters { get; } = [AllKindsLabel];

    public string WindowTitle => $"Select Actors to Bake — {Path.GetFileName(packagePath)}";
    public string HeaderText =>
        $"Choose which actors in {Path.GetFileName(packagePath)} will have their lighting baked. " +
        "Unchecked actors remain in the scene to cast shadows and bounce light.";

    private string searchText = "";
    public string SearchText
    {
        get => searchText;
        set
        {
            if (SetProperty(ref searchText, value))
            {
                searchTimer.Stop();
                searchTimer.Start();
            }
        }
    }

    private string selectedKind = AllKindsLabel;
    public string SelectedKind
    {
        get => selectedKind;
        set
        {
            if (SetProperty(ref selectedKind, value))
            {
                searchTimer.Stop();
                RefreshFilter();
            }
        }
    }

    private bool changedOnly;
    public bool ChangedOnly
    {
        get => changedOnly;
        set
        {
            if (SetProperty(ref changedOnly, value))
            {
                searchTimer.Stop();
                RefreshFilter();
            }
        }
    }

    private bool isActorsLoaded;
    public bool IsActorsLoaded
    {
        get => isActorsLoaded;
        private set
        {
            if (SetProperty(ref isActorsLoaded, value))
            {
                OnPropertyChanged(nameof(LoadingOverlayVisibility));
                OnPropertyChanged(nameof(CanConfirm));
                OnPropertyChanged(nameof(CanBakeAll));
                OnPropertyChanged(nameof(ConfirmToolTip));
            }
        }
    }

    private string loadingMessage = "Loading bakeable actors...";
    public string LoadingMessage
    {
        get => loadingMessage;
        private set => SetProperty(ref loadingMessage, value);
    }

    public Visibility LoadingOverlayVisibility => IsActorsLoaded ? Visibility.Collapsed : Visibility.Visible;

    private int changedActorCount;
    public bool HasChangedActors => changedActorCount > 0;
    public string ChangedFilterLabel => changedActorCount > 0 ? $"Changed since bake ({changedActorCount})" : "Changed since bake";

    private int standardActorCount;
    private int selectedCount;
    private bool hasSelectedCustomEntries;
    public bool CanConfirm => IsActorsLoaded && selectedCount > 0;
    public bool CanBakeAll => IsActorsLoaded && (standardActorCount > 0 || initialSelection != null);
    public string ConfirmToolTip => !IsActorsLoaded ? "Loading actors..."
        : selectedCount == 0 ? "Select at least one actor, or untick Bake on the file."
        : "Apply the selected actor subset.";

    public string SelectionSummary
    {
        get
        {
            if (!IsActorsLoaded) return "";
            if (allActors.Count == 0) return "No bakeable actors were found in this file.";
            string shown = visibleCount == allActors.Count ? "" : $" ({visibleCount} shown)";
            if (IsUnfilteredResult(allActors))
                return $"All {standardActorCount} bakeable actors selected{shown}";
            if (hasSelectedCustomEntries)
                return $"{selectedCount} {(selectedCount == 1 ? "actor/entry" : "actors/entries")} selected{shown}";
            return $"{selectedCount} of {standardActorCount} actors selected{shown}";
        }
    }

    /// <summary>
    /// The chosen actor filter after OK/Bake All: null means all actors (no filter), non-empty lists specific InstancedFullPaths.
    /// </summary>
    public List<string> SelectedActors { get; private set; }

    public BakeActorSelectorDialog(string packagePath, IReadOnlyList<string> currentSelection)
        : base("Select Actors to Bake", false)
    {
        this.packagePath = packagePath;
        initialSelection = currentSelection;
        DataContext = this;
        searchTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(150) };
        searchTimer.Tick += (_, _) =>
        {
            searchTimer.Stop();
            RefreshFilter();
        };
        ActorsView = CollectionViewSource.GetDefaultView(allActors);
        ActorsView.Filter = FilterActor;
        Closed += (_, _) =>
        {
            closed = true;
            searchTimer.Stop();
            loadCts?.Cancel();
            loadCts?.Dispose();
            loadCts = null;
        };
        InitializeComponent();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        LoadingMessage = $"Loading bakeable actors from {Path.GetFileName(packagePath)}...";
        loadCts = new CancellationTokenSource();
        var token = loadCts.Token;
        try
        {
            var actors = await Task.Run(() => LightmassBakeJob.EnumerateBakeableActors(packagePath, token), token);
            if (closed || token.IsCancellationRequested) return;
            Populate(BuildRows(actors, initialSelection));
        }
        catch (OperationCanceledException)
        {
            // Dialog closed while loading; ignore cleanly.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (closed) return;
            LoadingMessage = $"Couldn't read actors from {Path.GetFileName(packagePath)}:\n{ex.Message}";
        }
    }

    /// <summary>Builds the dialog's rows: the file's bakeable actors, checked if <paramref name="currentSelection"/> (null: every actor) lists them, then its entries that aren't one</summary>
    internal static List<BakeActorRow> BuildRows(IReadOnlyList<LightmassBakeableActor> actors, IReadOnlyList<string> currentSelection)
    {
        var filter = currentSelection?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = actors.Select(actor => new BakeActorRow
        {
            FullPath = actor.FullPath,
            Name = actor.Name,
            Kind = actor.Kind,
            Details = actor.Details,
            UIndex = actor.UIndex,
            ChangedSinceBake = actor.ChangedSinceBake,
            IsSelected = filter == null || filter.Contains(actor.FullPath),
        }).ToList();
        if (filter == null) return rows;
        var known = actors.Select(a => a.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string entry in currentSelection.Where(e => !known.Contains(e)))
        {
            int dot = entry.LastIndexOf('.');
            rows.Add(new BakeActorRow
            {
                FullPath = entry,
                Name = dot >= 0 && dot + 1 < entry.Length ? entry[(dot + 1)..] : entry,
                Kind = "Unmatched",
                Details = "Not one of this file's bakeable actors",
                IsCustomEntry = true,
                IsSelected = true,
            });
        }
        return rows;
    }

    /// <summary>Whether the rows select every bakeable actor and no unmatched entry: the file needs no actor filter</summary>
    internal static bool IsUnfilteredResult(IReadOnlyList<BakeActorRow> rows) =>
        rows.Any(r => !r.IsCustomEntry) && rows.All(r => r.IsSelected != r.IsCustomEntry);

    /// <summary>The rows as an actor filter: null when <see cref="IsUnfilteredResult"/>, otherwise what's checked</summary>
    internal static List<string> ComputeResult(IReadOnlyList<BakeActorRow> rows) =>
        IsUnfilteredResult(rows) ? null : rows.Where(r => r.IsSelected).Select(r => r.FullPath).ToList();

    private void Populate(List<BakeActorRow> rows)
    {
        suppressSelectionUpdates = true;
        try
        {
            foreach (var row in rows) row.PropertyChanged += Row_PropertyChanged;
            // One reset rather than a change per row, each of which the filtered view would handle
            allActors.ReplaceAll(rows);
            standardActorCount = rows.Count(r => !r.IsCustomEntry);
            var kinds = rows.Select(r => r.Kind).Where(k => !string.IsNullOrEmpty(k))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
            KindFilters.ReplaceAll([AllKindsLabel, .. kinds]);
            SelectedKind = AllKindsLabel;
            changedActorCount = rows.Count(r => r.ChangedSinceBake);
            OnPropertyChanged(nameof(HasChangedActors));
            OnPropertyChanged(nameof(ChangedFilterLabel));
        }
        finally
        {
            suppressSelectionUpdates = false;
        }
        IsActorsLoaded = true;
        visibleCount = allActors.Count;
        UpdateSelectionCounts();
    }

    private void Row_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (!suppressSelectionUpdates && e.PropertyName == nameof(BakeActorRow.IsSelected))
            UpdateSelectionCounts();
    }

    private void UpdateSelectionCounts()
    {
        selectedCount = allActors.Count(r => r.IsSelected);
        hasSelectedCustomEntries = allActors.Any(r => r.IsSelected && r.IsCustomEntry);
        OnPropertyChanged(nameof(CanConfirm));
        OnPropertyChanged(nameof(ConfirmToolTip));
        OnPropertyChanged(nameof(SelectionSummary));
    }

    private void FlushPendingFilter()
    {
        if (searchTimer.IsEnabled)
        {
            searchTimer.Stop();
            RefreshFilter();
        }
    }

    private void RefreshFilter()
    {
        ActorsView.Refresh();
        visibleCount = ActorsView.Cast<object>().Count();
        OnPropertyChanged(nameof(SelectionSummary));
    }

    private bool FilterActor(object obj)
    {
        if (obj is not BakeActorRow row) return false;
        if (ChangedOnly && !row.ChangedSinceBake) return false;
        if (!string.IsNullOrEmpty(SelectedKind) && SelectedKind != AllKindsLabel
            && !string.Equals(row.Kind, SelectedKind, StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrWhiteSpace(SearchText)) return true;
        string q = SearchText.Trim();
        if (q.StartsWith('#') && int.TryParse(q.AsSpan(1), out int id) && id > 0)
            return row.UIndex == id;
        return row.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
               || row.FullPath.Contains(q, StringComparison.OrdinalIgnoreCase)
               || (row.Details?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
               || (row.Kind?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
               || (row.UIndex > 0 && row.IdText.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private void SetVisibleSelection(Func<BakeActorRow, bool> selector)
    {
        FlushPendingFilter();
        suppressSelectionUpdates = true;
        try
        {
            foreach (BakeActorRow row in ActorsView) row.IsSelected = selector(row);
        }
        finally
        {
            suppressSelectionUpdates = false;
        }
        UpdateSelectionCounts();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e) => SetVisibleSelection(_ => true);
    private void SelectNone_Click(object sender, RoutedEventArgs e) => SetVisibleSelection(_ => false);
    private void Invert_Click(object sender, RoutedEventArgs e) => SetVisibleSelection(r => !r.IsSelected);

    private void SelectChanged_Click(object sender, RoutedEventArgs e)
    {
        suppressSelectionUpdates = true;
        try
        {
            foreach (var row in allActors) row.IsSelected = row.ChangedSinceBake;
        }
        finally
        {
            suppressSelectionUpdates = false;
        }
        UpdateSelectionCounts();
    }

    private void ActorsGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || ActorsGrid.SelectedItems.Count == 0) return;
        var highlighted = ActorsGrid.SelectedItems.OfType<BakeActorRow>().ToList();
        if (highlighted.Count == 0) return;
        bool target = highlighted.Any(r => !r.IsSelected);
        suppressSelectionUpdates = true;
        try
        {
            foreach (var row in highlighted) row.IsSelected = target;
        }
        finally
        {
            suppressSelectionUpdates = false;
        }
        UpdateSelectionCounts();
        e.Handled = true;
    }

    private void BakeAll_Click(object sender, RoutedEventArgs e)
    {
        if (!CanBakeAll) return;
        SelectedActors = null;
        DialogResult = true;
    }

    private void OK_Click(object sender, RoutedEventArgs e)
    {
        if (!CanConfirm) return;
        SelectedActors = ComputeResult(allActors);
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
