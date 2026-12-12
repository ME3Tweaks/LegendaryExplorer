using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using LegendaryExplorerCore.Unreal.Collections;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>What a cancelled deletion leaves to be shown as the package has it</summary>
/// <param name="File">The actor's file</param>
/// <param name="Export">The actor's export</param>
/// <param name="Collection">The collection it's one of, if it is</param>
/// <param name="AlsoChanged">The other actors its undo step changed</param>
public sealed record CancelledDeletion(OpenLevelFile File, ExportEntry Export, ExportEntry Collection, IReadOnlyList<ActorProxy> AlsoChanged);

/// <summary>Reversible deletion intent, retained independently of history until committed or reset.</summary>
public sealed class PendingActorDeletion
{
    public ActorProxy Actor { get; }
    public string Status { get; private set; }
    private readonly ActorDeletionPlan prepared;
    private IDisposable retained;
    /// <summary>The other actors the deletion's undo step changes: a spline point's neighbours, without their connections to it</summary>
    internal IReadOnlyList<ActorProxy> AlsoChanged { get; private set; }
    /// <summary>
    /// The committed deletions made in the same undo step as this one, itself included (<see cref="DeleteTogether"/>), or null: shared by them all, so that
    /// one cancelled orphans the step and cancels the rest (<see cref="CancelAll"/>)
    /// </summary>
    private HashSet<PendingActorDeletion> together;

    private PendingActorDeletion(ActorProxy actor, ActorDeletionPlan plan, IReadOnlyList<ActorProxy> alsoChanged)
    {
        Actor = actor;
        prepared = plan;
        Status = plan.Repairs;
        AlsoChanged = alsoChanged;
    }
    /// <summary>Whether the actor and what it owns are still as they were when its deletion was prepared</summary>
    internal bool MatchesSnapshot() => prepared.MatchesSnapshot();

    /// <summary>
    /// Cancels <paramref name="overtaken"/> (<see cref="Cancel"/>), and any deletion of <paramref name="files"/> whose undo step's other actors
    /// (<see cref="AlsoChanged"/>, and the actors deleted with it) are gone, which orphans that step, including those that <paramref name="show"/> leaves
    /// gone. Cancelling one cancels those deleted with it
    /// </summary>
    /// <param name="show">Shows what each cancelled deletion leaves as the package has it</param>
    /// <returns>Whether any was cancelled</returns>
    public static bool CancelAll(IEnumerable<PendingActorDeletion> overtaken, IEnumerable<OpenLevelFile> files, Action<CancelledDeletion> show)
    {
        var queue = new Queue<PendingActorDeletion>(overtaken);
        bool cancelled = false;
        while (queue.TryDequeue(out var deletion) || (deletion = FirstOrphaned(files)) is not null)
        {
            var file = deletion.Actor.OwningFile;
            if (deletion.Actor.IsDisposed || !file.PendingDeletions.Contains(deletion)) continue;
            cancelled = true;
            var left = new CancelledDeletion(file, deletion.Actor.Export, deletion.Actor.CollectionOwner, deletion.AlsoChanged);
            deletion.Cancel();
            show(left);
            foreach (var other in deletion.together ?? []) queue.Enqueue(other);
        }
        return cancelled;
    }

    //(each step's deletions are checked once, however many there are)
    private static PendingActorDeletion FirstOrphaned(IEnumerable<OpenLevelFile> files)
    {
        var broken = new Dictionary<HashSet<PendingActorDeletion>, bool>(ReferenceEqualityComparer.Instance);
        return files.SelectMany(f => f.PendingDeletions).FirstOrDefault(d => d.AlsoChanged.Any(a => a.IsDisposed)
            || d.together is { } together && (broken.TryGetValue(together, out bool known) ? known : broken[together] = together.Any(o => o.Actor.IsDisposed)));
    }

    /// <summary>
    /// For when another tool changed the actor or what it owns since its deletion was prepared (<see cref="MatchesSnapshot"/>). Its change wins, as
    /// it does over an actor's uncommitted edits: the deletion is dropped, and its view disposed, which orphans the undo steps that would bring back
    /// what the actor was. The caller shows the actor as the package now has it, and the actors its undo step also changed (<see cref="AlsoChanged"/>),
    /// whose changes that step alone could take back
    /// </summary>
    internal void Cancel()
    {
        Actor.OwningFile.RemoveDeletion(this);
        Actor.Dispose();
    }

    internal void Retain() => retained = Actor.RetainForHistory();
    internal void Release() { retained?.Dispose(); retained = null; }
    /// <summary>The actor's export and the subobjects it owns, which the commit trashes</summary>
    internal IReadOnlyList<ExportEntry> Entries => prepared.Entries;

    /// <summary>The intent to delete <paramref name="actor"/>, which a caller's undo step adds to and removes from its file</summary>
    /// <param name="alsoChanged">The other actors that undo step changes (<see cref="AlsoChanged"/>)</param>
    internal static PendingActorDeletion Create(ActorProxy actor, ActorDeletionPlan plan, IReadOnlyList<ActorProxy> alsoChanged = null)
    {
        plan.RequireAllowed();
        if (plan.Actor != actor.Export || plan.Level != actor.OwningFile.LevelExport
            || !plan.MatchesSnapshot())
            throw new InvalidOperationException("The actor or its owned subobjects changed during deletion preparation. Retry deletion.");
        return new PendingActorDeletion(actor, plan, alsoChanged ?? []);
    }

    /// <summary>
    /// Deletes several actors as one undo step, each with its plan (null for drafts). If one can't be, none is. Those with no topology of their own go
    /// together, in one scene edit for each scene; a spline point's deletion is its own, which changes its neighbours (<see cref="SplineActorProxy.Delete"/>)
    /// </summary>
    public static IUndoAction DeleteTogether(IReadOnlyList<(ActorProxy Actor, ActorDeletionPlan Plan)> deletions)
    {
        var editor = deletions[0].Actor.Editor;
        var previousSelection = editor.RenderContext.SelectedActors.ToArray();
        var steps = new List<IUndoAction>();
        try
        {
            foreach (var scene in deletions.Where(d => d.Actor is not SplineActorProxy).GroupBy(d => d.Actor.Editor)) steps.Add(Delete([.. scene]));
            foreach (var (point, plan) in deletions.Where(d => d.Actor is SplineActorProxy)) steps.Add(point.Delete(plan));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var failures = Rollback.TryEach(Enumerable.Reverse(steps), static step =>
            {
                step.Undo();
                (step as IDisposable)?.Dispose();
            });
            failures.AddRange(Rollback.TryEach([previousSelection], editor.Reselect));
            Rollback.ThrowIfAny(error, failures);
            throw;
        }
        //one undo step: if another tool's change cancels one committed deletion, that step is orphaned, so the others have to be cancelled with it
        var together = deletions.Select(d => d.Actor.PendingDeletion).OfType<PendingActorDeletion>().ToHashSet();
        if (together.Count > 1)
        {
            foreach (var deletion in together) deletion.together = together;
        }
        return steps.Count == 1 ? steps[0]
            : new GroupedUndoAction(steps, Describe(deletions.Select(d => d.Actor).ToArray()), onUndone: () => editor.Reselect(previousSelection));
    }

    /// <summary>"Delete X", or "Delete X and N other actors"</summary>
    private static string Describe(ActorProxy[] actors) => actors.Length == 1 ? $"Delete {actors[0].HistoryName}"
        : $"Delete {actors[0].HistoryIdentity} and {(actors.Length == 2 ? "1 other actor" : $"{actors.Length - 1} other actors")} [{ActorProxy.HistoryLevels(actors)}]";

    /// <summary>
    /// <see cref="ActorProxy.Delete"/> for actors with no topology of their own, all in one editor's scene, as one undo step: drafts (with no plan, and
    /// nothing in their packages to check) taken out of the scene, and committed actors marked for deletion. Their packages are untouched either way
    /// </summary>
    internal static IUndoAction Delete(IReadOnlyList<(ActorProxy Actor, ActorDeletionPlan Plan)> deletions)
    {
        var entries = new (ActorProxy Actor, PendingActorDeletion Deletion)[deletions.Count];
        for (int i = 0; i < deletions.Count; i++)
        {
            var (actor, plan) = deletions[i];
            if ((actor.IsDraft ? ActorDeletionPlan.RemovalRefusal(actor) : ActorDeletionPlan.Refusal(actor)) is { } refusal) throw new InvalidOperationException(refusal);
            entries[i] = (actor, actor.IsDraft ? null : Create(actor, plan ?? throw new ArgumentNullException(nameof(plan))));
        }
        var action = new DeletionAction(entries);
        try { action.Redo(); return action; }
        catch { action.Dispose(); throw; }
    }

    /// <summary>
    /// A commit's own check of its <paramref name="deletions"/>, after its other writes: each actor is still as it was prepared, and nothing refers to
    /// it but what the commit trashes. One scan of each package for them all
    /// </summary>
    internal static ActorDeletionPlan[] Revalidate(IReadOnlyList<PendingActorDeletion> deletions)
    {
        // Every deletion is checked, so each shows its own status, before the first failure is thrown
        Exception failure = null;
        foreach (var deletion in deletions)
        {
            var error = deletion.Check(() =>
            {
                if (deletion.Actor.IsDisposed || deletion.Actor.OwningFile is not { IsReadOnly: false })
                    throw new InvalidOperationException("The actor's file is closed or read-only.");
                //(the editor cancels it once it applies the change: see Cancel)
                if (!deletion.MatchesSnapshot())
                    throw new InvalidOperationException("The actor or its owned subobjects changed outside the editor, which cancels its deletion.");
            });
            failure ??= error;
        }
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
        var plans = new ActorDeletionPlan[deletions.Count];
        for (int i = 0; i < deletions.Count; i++)
        {
            var deletion = deletions[i];
            int index = i;
            var error = deletion.Check(() => plans[index] = ActorDeletionPlan.Inspect(deletion.Actor.Export, deletion.Actor.OwningFile.LevelExport));
            failure ??= error;
        }
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
        try
        {
            ActorDeletionPlan.CheckReferences(plans, DeletionRepairs.None with { Trashed = deletions.SelectMany(d => d.Entries).ToHashSet<IEntry>() });
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            //the scan of the whole package for them all, which isn't any one's
            foreach (var deletion in deletions)
            {
                deletion.Status = $"The package couldn't be checked for references: {error.Message}";
                deletion.Actor.NotifyPendingChange();
            }
            throw;
        }
        for (int i = 0; i < deletions.Count; i++)
        {
            var (deletion, plan) = (deletions[i], plans[i]);
            var error = deletion.Check(() =>
            {
                plan.RequireAllowed();
                deletion.Status = plan.Repairs;
            });
            failure ??= error;
        }
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
        return plans;
    }

    /// <summary>Runs one of the deletion's checks, showing its failure as the deletion's status</summary>
    /// <returns>The failure, or null</returns>
    private Exception Check(Action check)
    {
        try
        {
            check();
            return null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Status = error.Message;
            return error;
        }
        finally { Actor.NotifyPendingChange(); }
    }

    // A successful commit invalidates retained history for the now-trashed actor, even for non-window callers.
    internal void Accept()
    {
        //it's no longer an undo step that could orphan one deleted with it, in a file this commit left out
        foreach (var other in AlsoChanged.Select(a => a.PendingDeletion).OfType<PendingActorDeletion>()) other.AlsoChanged = other.AlsoChanged.Where(a => a != Actor).ToArray();
        together?.Remove(this);
        Actor.Dispose();
    }

    /// <summary>Actors taken out of the scene together: drafts, and committed actors whose deletions are listed while they're out of it</summary>
    private sealed class DeletionAction : IUndoAction, IDisposable
    {
        private readonly (ActorProxy Actor, PendingActorDeletion Deletion)[] entries;
        private readonly IDisposable[] retained;
        private readonly ActorProxy[] selection;
        private readonly IActorEditorContext editor;
        // Where each was when it was last taken out, which undoing puts it back
        private IReadOnlyList<(ActorProxy View, int SceneIndex, int FileIndex)> placed = [];

        public DeletionAction((ActorProxy Actor, PendingActorDeletion Deletion)[] entries)
        {
            this.entries = entries;
            editor = entries[0].Actor.Editor;
            retained = [.. entries.Select(e => e.Actor.RetainForHistory())];
            selection = [.. editor.RenderContext.SelectedActors];
            Description = Describe(entries.Select(e => e.Actor).ToArray());
        }

        public string Description { get; }
        public IEnumerable<AssetReference> Assets => [];
        public bool IsOrphaned => entries.Any(e => e.Actor.IsDisposed);
        public IReadOnlyCollection<ActorId> Subjects => [.. entries.Select(e => e.Actor.Id)];

        // The deletions are listed only while their actors are out of the scene, so the change list never shows one twice. (This step holds the
        // actors, so neither order lets them go)
        public void Undo()
        {
            using var edit = new SceneEdit(editor);
            edit.Do(() => ListDeletions(false), () => ListDeletions(true));
            edit.AttachAt(placed);
            edit.Reselect(selection);
            edit.Complete();
        }

        public void Redo()
        {
            if (IsOrphaned) throw new InvalidOperationException("An actor's view was replaced.");
            using var edit = new SceneEdit(editor);
            placed = edit.Detach([.. entries.Select(e => e.Actor)]);
            edit.Do(() => ListDeletions(true), () => ListDeletions(false));
            edit.Complete();
        }

        private void ListDeletions(bool listed)
        {
            foreach (var (actor, deletion) in entries.Where(e => e.Deletion is not null))
            {
                if (listed) actor.OwningFile.AddDeletion(deletion);
                else actor.OwningFile.RemoveDeletion(deletion);
            }
        }

        public void Dispose()
        {
            foreach (var lease in retained) lease.Dispose();
        }
    }
}
