using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;

namespace LegendaryExplorer.Tools.LevelEditor;

public partial class LevelEditor
{
    private ActorProxy selectedActor;
    private readonly SelectionHistory selectionHistory = new();

    public ICommand SelectionBackCommand { get; private set; }
    public ICommand SelectionForwardCommand { get; private set; }
    public IEnumerable<string> SelectionBackDescriptions => DescribeSelectionHistory(goForward: false);
    public IEnumerable<string> SelectionForwardDescriptions => DescribeSelectionHistory(goForward: true);

    private bool IsSelectionActorAvailable(ActorId id) => RenderContext.FindActor(id) is not null;

    private IEnumerable<string> DescribeSelectionHistory(bool goForward)
    {
        foreach (var selection in selectionHistory.GetSelections(goForward, IsSelectionActorAvailable))
        {
            if (selection.Length == 0)
            {
                yield return "No selection";
            }
            else if (selection.Length == 1)
            {
                yield return RenderContext.FindActor(selection[0]).HistoryName;
            }
            else
            {
                var names = selection.Take(3).Select(id => RenderContext.FindActor(id).ActorName);
                string more = selection.Length > 3 ? ", …" : "";
                yield return $"{selection.Length} actors ({string.Join(", ", names)}{more})";
            }
        }
    }

    private void RecordSelection()
    {
        if (CanEditScene && selectionHistory.Record([.. SelectedActors.Select(actor => actor.Id)]))
            RefreshSelectionHistory();
    }

    private void NavigateSelection(bool goForward, int count)
    {
        if (!SceneIsIdle || RenderContext.IsDragging) return;
        if (selectionHistory.Move(goForward, count, IsSelectionActorAvailable) is not { } selection) return;
        ShowSelectionInOutliner([.. selection.Select(RenderContext.FindActor)]);
        RefreshSelectionHistory();
    }

    private void RefreshSelectionHistory()
    {
        OnPropertyChanged(nameof(SelectionBackDescriptions));
        OnPropertyChanged(nameof(SelectionForwardDescriptions));
    }

    private void ReconcileSelectionHistory()
    {
        if (!CanEditScene) return;
        selectionHistory.Reconcile([.. SelectedActors.Select(actor => actor.Id)], IsSelectionActorAvailable);
        RefreshSelectionHistory();
    }

    private void PruneSelectionHistory(IReadOnlyDictionary<ActorId, ActorId> replacements = null)
    {
        var retained = OpenFiles.SelectMany(file => file.RetainedActors)
            .Where(actor => !actor.IsDisposed).Select(actor => actor.Id).ToHashSet();
        selectionHistory.UpdateActors(id =>
        {
            id = replacements?.GetValueOrDefault(id, id) ?? id;
            return IsSelectionActorAvailable(id) || retained.Contains(id) ? id : null;
        });
        ReconcileSelectionHistory();
    }

    private void ClearSelectionHistory()
    {
        selectionHistory.Clear();
        RefreshSelectionHistory();
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);
        if (e.Handled || !CanEditScene || e.ChangedButton is not (MouseButton.XButton1 or MouseButton.XButton2)) return;
        NavigateSelection(goForward: e.ChangedButton == MouseButton.XButton2, count: 1);
        e.Handled = true;
    }

    /// <summary>
    /// The single selected actor; null when zero or multiple actors are selected.
    /// Setting this replaces the selection with that actor (or clears it when null).
    /// </summary>
    public ActorProxy SelectedActor
    {
        get => selectedActor;
        set => SelectActor(value, true);
    }

    /// <summary>All currently selected actors, ordered by selection order (last item is the active pivot)</summary>
    public IReadOnlyList<ActorProxy> SelectedActors => RenderContext.SelectedActors;

    /// <summary>The most recently selected (active) actor, used as the transform gizmo pivot</summary>
    public ActorProxy PrimarySelectedActor => RenderContext.PrimarySelectedActor;

    public int SelectionCount => RenderContext.SelectedActors.Count;
    public bool HasSelection => SelectionCount > 0;
    public bool IsMultiSelection => SelectionCount > 1;

    public string StatusBarSelectionText => SelectionCount switch
    {
        0 => "",
        1 => $"{PrimarySelectedActor.ActorName} ({PrimarySelectedActor.OwningFileName})",
        var n => $"{n} actors selected"
    };

    public string StatusBarSelectionToolTip => SelectionCount switch
    {
        0 => null,
        1 => PrimarySelectedActor?.OwningFile?.FilePath,
        _ => $"{SelectionSummaryTypes}\n{SelectionSummaryFiles}"
    };

    public string OutlinerActorCountText => SelectionCount > 1
        ? $"{Actors.Count} actors loaded · {SelectionCount} selected"
        : $"{Actors.Count} actors loaded";

    public string SelectionSummaryTitle => SelectionCount > 1 ? $"{SelectionCount} actors selected" : "";

    public string SelectionSummaryTypes
    {
        get
        {
            if (SelectionCount <= 1) return "";
            var groups = SelectedActors.GroupBy(a => a.Category)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var shown = groups.Take(4).Select(g => $"{g.Count()} {g.Key}");
            string text = string.Join(", ", shown);
            if (groups.Length > 4) text += $", +{groups.Length - 4} more";
            return text;
        }
    }

    public string SelectionSummaryFiles
    {
        get
        {
            if (SelectionCount <= 1) return "";
            var files = SelectedActors.Select(a => a.OwningFile).Where(f => f is not null).Distinct().ToArray();
            return files.Length switch
            {
                0 => "",
                1 => $"in {files[0].FileName}",
                _ => $"across {files.Length} levels"
            };
        }
    }

    public string SelectionPivotLabel => SelectionCount > 1 && PrimarySelectedActor is { } pivot
        ? $"Pivot: {pivot.ActorName}"
        : "";

    public string SelectionReadOnlyNote
    {
        get
        {
            if (SelectionCount <= 1) return null;
            if (IsMaterialEditing) return "Editing is disabled while the Material Editor is open";
            int roCount = SelectedActors.Count(a => a.OwningFile?.IsReadOnly == true);
            if (roCount == 0) return null;
            return roCount == SelectionCount
                ? "All selected actors are in read-only packages"
                : $"{roCount} of {SelectionCount} selected actors are in read-only packages; group edits are blocked";
        }
    }

    public string SelectionNonTransformableNote
    {
        get
        {
            if (SelectionCount <= 1) return null;
            int nonEditable = SelectedActors.Count(a => !a.CanEditTransform || !a.HasSpatialRepresentation);
            if (nonEditable == 0) return null;
            return nonEditable == SelectionCount
                ? "Selected actors can't be transformed"
                : nonEditable == 1
                    ? "1 selected actor can't be transformed; transform editing is blocked"
                    : $"{nonEditable} selected actors can't be transformed; transform editing is blocked";
        }
    }

    #region Context Menu Batch State

    public string MenuDeleteHeader { get; private set; } = "Delete Actor";
    public string MenuDeleteRefusal { get; private set; }
    public bool MenuCanDelete { get; private set; }
    public string MenuDuplicateHeader { get; private set; } = "Duplicate";
    public string MenuDuplicateRefusal { get; private set; }
    public bool MenuCanDuplicate { get; private set; }
    public string MenuCopyHeader { get; private set; } = "Copy";
    public bool MenuCanCopy { get; private set; }
    public string MenuCopyRefusal { get; private set; }
    public bool MenuShowUpgrade { get; private set; }
    public string MenuUpgradeHeader { get; private set; } = "Upgrade to Actor";
    public string MenuUpgradeRefusal { get; private set; }
    public bool MenuCanUpgrade { get; private set; }
    public string MenuBakeSelectedHeader { get; private set; } = "Bake Lighting...";
    public string MenuBakeSelectedRefusal { get; private set; }
    public bool MenuCanBakeSelected { get; private set; }
    public bool BuildMenuCanBakeSelected { get; private set; }
    public string BuildMenuBakeSelectedToolTip { get; private set; } = BakeSelectedDefaultToolTip;
    public string MenuPackageEditorRefusal { get; private set; }
    //whether the menu is of a terrain the Terrain editor can choose
    public bool MenuShowTerrainEditor { get; private set; }

    internal void UpdateContextMenuState(ActorProxy clicked)
    {
        var targets = ResolveActionTargets(clicked);
        int count = targets.Count;

        MenuDeleteHeader = count > 1 ? $"Delete {count} Actors" : "Delete Actor";
        MenuDeleteRefusal = DeleteRefusal(targets);
        MenuCanDelete = CanMutateScene && MenuDeleteRefusal is null;

        MenuDuplicateHeader = count > 1 ? $"Duplicate {count} Actors" : "Duplicate";
        MenuDuplicateRefusal = SummarizeRefusal(targets, a => a.DuplicateRefusal, "duplicated");
        MenuCanDuplicate = CanMutateScene && count > 0 && MenuDuplicateRefusal is null;

        MenuCopyHeader = count > 1 ? $"Copy {count} Actors" : "Copy";
        MenuCopyRefusal = SummarizeRefusal(targets, a => a.CopyRefusal, "copied") ?? ActorCapture.TogetherRefusal(targets);
        MenuCanCopy = MenuCopyRefusal is null;

        var members = targets.Where(a => a.IsCollectionMember).ToArray();
        MenuShowUpgrade = members.Length > 0;
        MenuUpgradeHeader = members.Length > 1 ? $"Upgrade {members.Length} Members to Actors" : "Upgrade to Actor";
        MenuUpgradeRefusal = UpgradeRefusal(targets);
        MenuCanUpgrade = CanMutateScene && MenuUpgradeRefusal is null;

        var (_, bakeableCount, bakeRefusal) = PlanSelectedActorBake(OpenFiles, targets, RenderContext.PackageCache);
        MenuBakeSelectedHeader = bakeableCount > 1 ? $"Bake Lighting for {bakeableCount} Actors..." : "Bake Lighting...";
        MenuBakeSelectedRefusal = IsMaterialEditing ? MaterialEditingRefusal : bakeRefusal;
        MenuCanBakeSelected = CanEditScene && !IsMaterialEditing && bakeRefusal is null;

        MenuPackageEditorRefusal = count > 1
            ? "Select a single actor to open in Package Editor."
            : (count == 1 ? targets[0].PackageEditorRefusal : "Select an actor first.");

        MenuShowTerrainEditor = CanEditScene && clicked is TerrainProxy { IsDisposed: false, PendingDeletion: null };
        UpdateVolumeMenuState(clicked);

        OnPropertyChanged(nameof(MenuDeleteHeader));
        OnPropertyChanged(nameof(MenuDeleteRefusal));
        OnPropertyChanged(nameof(MenuCanDelete));
        OnPropertyChanged(nameof(MenuDuplicateHeader));
        OnPropertyChanged(nameof(MenuDuplicateRefusal));
        OnPropertyChanged(nameof(MenuCanDuplicate));
        OnPropertyChanged(nameof(MenuCopyHeader));
        OnPropertyChanged(nameof(MenuCanCopy));
        OnPropertyChanged(nameof(MenuCopyRefusal));
        OnPropertyChanged(nameof(MenuShowUpgrade));
        OnPropertyChanged(nameof(MenuUpgradeHeader));
        OnPropertyChanged(nameof(MenuUpgradeRefusal));
        OnPropertyChanged(nameof(MenuCanUpgrade));
        OnPropertyChanged(nameof(MenuBakeSelectedHeader));
        OnPropertyChanged(nameof(MenuBakeSelectedRefusal));
        OnPropertyChanged(nameof(MenuCanBakeSelected));
        OnPropertyChanged(nameof(MenuPackageEditorRefusal));
        OnPropertyChanged(nameof(MenuShowTerrainEditor));
    }

    //why targets can't all be deleted, or null (the menu item's tooltip, and Delete's message)
    private static string DeleteRefusal(IReadOnlyList<ActorProxy> targets) => SummarizeRefusal(targets, a => a.DeleteRefusal, "deleted");

    //why targets' collection members can't all be upgraded, or null (the menu item's tooltip, and Upgrade's message). A member's own refusal says if
    //its file is read-only; the material editor stops any scene edit (CanMutateScene)
    private static string UpgradeRefusal(IReadOnlyList<ActorProxy> targets)
    {
        var members = targets.Where(a => a.IsCollectionMember).ToArray();
        return members.Length == 0 ? "Only a collection's member can be upgraded to an actor." : SummarizeRefusal(members, a => a.UpgradeRefusal, "upgraded");
    }

    private static string SummarizeRefusal(IReadOnlyList<ActorProxy> targets, Func<ActorProxy, string> getRefusal, string verb)
    {
        if (targets.Count == 0) return "Select an actor first.";
        if (targets.Count == 1) return getRefusal(targets[0]);
        int refusedCount = 0;
        ActorProxy firstRefused = null;
        string firstReason = null;
        foreach (var actor in targets)
        {
            if (getRefusal(actor) is { } reason)
            {
                refusedCount++;
                if (firstRefused is null)
                {
                    firstRefused = actor;
                    firstReason = reason;
                }
            }
        }
        if (refusedCount == 0) return null;
        return refusedCount == 1
            ? $"{firstRefused.ActorName} can't be {verb}: {firstReason}"
            : $"{refusedCount} of {targets.Count} selected actors can't be {verb} (e.g. {firstRefused.ActorName}: {firstReason})";
    }

    #endregion

    private void SelectActor(ActorProxy actor, bool focus)
        => SetSelection(actor is null ? [] : [actor], focus);

    /// <summary>
    /// Replaces the current selection with <paramref name="actors"/> (deduplicated, preserving order; last item is active pivot).
    /// Updates single-actor inspector/gizmos when count == 1, hides them when count != 1, updates TransformWidget targets,
    /// and syncs the World Outliner ListBox unless <paramref name="syncOutliner"/> is false.
    /// </summary>
    private void SetSelection(IReadOnlyList<ActorProxy> actors, bool focus = false, bool syncOutliner = true, bool recordHistory = true)
    {
        var next = new List<ActorProxy>();
        var seen = new HashSet<ActorProxy>();
        if (actors is not null)
        {
            foreach (var actor in actors)
            {
                if (actor is not null && seen.Add(actor)) next.Add(actor);
            }
        }

        ActorProxy nextSingle = next.Count == 1 ? next[0] : null;
        // A handle drag belongs to the light/spline/volume it started on, so end it before changing selection
        if (nextSingle != selectedActor)
        {
            RenderContext.LightGizmo.EndDrag();
            RenderContext.SplineGizmo.EndDrag();
            RenderContext.VolumeGizmo.EndDrag();
        }
        bool sequenceChanged = !RenderContext.SelectedActors.SequenceEqual(next);
        var prevSingle = selectedActor;

        RenderContext.SetSelection(next);

        if (SetProperty(ref selectedActor, nextSingle, nameof(SelectedActor)))
        {
            if (prevSingle is not null)
            {
                prevSingle.PropertyChanged -= OnActorPropertyChanged;
            }
            if (prevSingle is ILightProxy { Light: { } prevLight })
            {
                prevLight.PropertyChanged -= OnSelectedLightChanged;
            }
            if (selectedActor is not null)
            {
                selectedActor.PropertyChanged += OnActorPropertyChanged;
                _preEditSnapshot = selectedActor.SnapshotTransform();
            }
            else
            {
                _preEditSnapshot = null;
            }
            _preEditLightSettings = null;
            if (selectedActor is ILightProxy { Light: { } light })
            {
                light.PropertyChanged += OnSelectedLightChanged;
                _preEditLightSettings = light.Settings;
            }
            RenderContext.LightGizmo.Attach = selectedActor as ILightProxy;
            OnPropertyChanged(nameof(SelectedLight));
            OnPropertyChanged(nameof(IsLightSelected));
            OnPropertyChanged(nameof(SelectedDecal));
            OnPropertyChanged(nameof(IsDecalSelected));
            OnPropertyChanged(nameof(SelectedTerrain));
            OnPropertyChanged(nameof(IsTerrainSelected));
            OnPropertyChanged(nameof(SelectedTerrainActor));
            SelectedDecal?.RefreshFilterCandidates();
            SelectedAttachment.Actor = selectedActor;
            RenderContext.SplineGizmo.Attach = selectedActor as SplineActorProxy;
            OnPropertyChanged(nameof(SelectedSpline));
            OnPropertyChanged(nameof(IsSplineSelected));
            OnVolumeSelectionChanged();
            //(a preview refresh deselects an actor whose view it replaces, then selects the new one)
            if (!PreviewRefreshInProgress) UpdateActorPicking();
            RefreshMeshChoices();
            RefreshLightingDiagnostics();
        }

        RenderContext.TransformWidget.SetTargets(RenderContext.SelectedActors, RenderContext.PrimarySelectedActor);

        if (sequenceChanged)
        {
            if (recordHistory) RecordSelection();
            NotifySelectionSummaryChanged();
            RefreshCommandStates();
        }

        if (syncOutliner)
        {
            SyncOutlinerSelection();
        }

        if (focus && next.Count > 0)
        {
            FocusOnSelectionBounds();
        }
    }

    private void NotifySelectionSummaryChanged()
    {
        OnPropertyChanged(nameof(SelectedActors));
        OnPropertyChanged(nameof(PrimarySelectedActor));
        OnPropertyChanged(nameof(SelectionCount));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(IsMultiSelection));
        OnPropertyChanged(nameof(StatusBarSelectionText));
        OnPropertyChanged(nameof(StatusBarSelectionToolTip));
        OnPropertyChanged(nameof(OutlinerActorCountText));
        OnPropertyChanged(nameof(SelectionSummaryTitle));
        OnPropertyChanged(nameof(SelectionSummaryTypes));
        OnPropertyChanged(nameof(SelectionSummaryFiles));
        OnPropertyChanged(nameof(SelectionPivotLabel));
        OnPropertyChanged(nameof(SelectionReadOnlyNote));
        OnPropertyChanged(nameof(SelectionNonTransformableNote));
    }

    internal void OnSelectionReadOnlyChanged()
    {
        OnPropertyChanged(nameof(SelectionReadOnlyNote));
        SelectedAttachment.Refresh();
        RefreshCommandStates();
    }

    private void ClearSelection(bool recordHistory = true)
    {
        if (HasSelection) SetSelection([], recordHistory: recordHistory);
    }

    private void RemoveFromSelection(IEnumerable<ActorProxy> removed)
    {
        var set = removed as IReadOnlySet<ActorProxy> ?? removed.ToHashSet();
        if (!RenderContext.SelectedActors.Any(set.Contains)) return;
        SetSelection([.. RenderContext.SelectedActors.Where(a => !set.Contains(a))], recordHistory: false);
    }

    private void ViewportActorPicked(ActorProxy actor, SelectionAction action)
    {
        var next = LevelEditorRenderContext.ComputeNextSelection(RenderContext.SelectedActors, actor, action);
        ShowSelectionInOutliner(next, recordHistory: true);
    }

    private void ShowSelectionInOutliner(IReadOnlyList<ActorProxy> actors, bool recordHistory = false)
    {
        SetSelection(actors, recordHistory: recordHistory);
        if (PrimarySelectedActor is { } primary)
        {
            if (!ActorFilter(primary)) ActorFilter_TextBox.Clear();
            RevealActorInOutliner(primary);
        }
    }

    /// <summary>
    /// Resolves which actors a command operates on: when invoked from an actor's context menu, applies to the full multi-selection
    /// if the clicked actor is part of it, otherwise to the clicked actor alone; when invoked via keyboard/toolbar, applies to the selection.
    /// </summary>
    private IReadOnlyList<ActorProxy> ResolveActionTargets(object parameter)
    {
        if (parameter is ActorProxy clicked)
        {
            return RenderContext.IsActorSelected(clicked) && SelectionCount > 1
                ? [.. RenderContext.SelectedActors]
                : [clicked];
        }
        return [.. RenderContext.SelectedActors];
    }

    private void FocusOnSelectionBounds()
    {
        LegendaryExplorerCore.Unreal.BinaryConverters.BoxSphereBounds? union = null;
        foreach (var actor in RenderContext.SelectedActors)
        {
            if (!actor.HasSpatialRepresentation) continue;
            var bounds = actor.GetBounds();
            union = union?.Union(bounds) ?? bounds;
        }
        if (union is { } targetBounds)
        {
            FocusOnBounds(targetBounds);
        }
    }
}
