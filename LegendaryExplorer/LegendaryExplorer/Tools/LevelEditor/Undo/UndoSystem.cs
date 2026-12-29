using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.ExceptionServices;
using LegendaryExplorer.Misc;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorer.Tools.LevelEditor;

public readonly record struct TransformSnapshot(
    Vector3 Location,
    Rotator Rotation,
    float DrawScale,
    Vector3 DrawScale3D)
{
    public bool Equals(TransformSnapshot other) =>
        Location == other.Location &&
        Rotation == other.Rotation &&
        DrawScale == other.DrawScale &&
        DrawScale3D == other.DrawScale3D;
}

/// <summary>
/// A step of the history. One that also implements <see cref="IDisposable"/> holds something only it can release, such as a view it took out of
/// the scene and can put back; the history disposes it once it drops the step (redo steps a new one replaced, pruned or trimmed steps, or Clear)
/// </summary>
public interface IUndoAction
{
    string Description { get; }
    void Undo();
    void Redo();

    /// <summary>
    /// What it edits was replaced (such as an actor rebuilt after another tool edited it), so undoing or redoing it would change nothing
    /// </summary>
    bool IsOrphaned { get; }

    /// <summary>
    /// The actors whose state it restores, which steps on the far side of it in the history may depend on (see <see cref="UndoHistory.RemoveOrphaned"/>).
    /// Null if it doesn't say, so it's assumed to share state with every other step
    /// </summary>
    IReadOnlyCollection<ActorId> Subjects => null;

    /// <summary>
    /// The assets it restores references to, which undoing or redoing it brings back: a chosen asset's package (<see cref="AssetPackage"/>) is kept while
    /// it's in the history. Every step says, so that none can leave one out: none, for one that restores no asset (an actor it keeps for redo says what
    /// it uses itself: <see cref="AssetPackage.ReferencesIn"/>)
    /// </summary>
    IEnumerable<AssetReference> Assets { get; }
}

/// <summary>
/// An action that can absorb the next one, so that a continuous edit (such as dragging a value) is undone in one step
/// </summary>
public interface IMergeableUndoAction : IUndoAction
{
    /// <summary>
    /// Extends this action to include <paramref name="next"/>, which follows it directly. Returns false if they're separate edits
    /// </summary>
    /// <param name="continuous">Whether they're part of one continuous edit (<see cref="UndoHistory.ContinuousEdit"/>), however far apart they are</param>
    bool TryMerge(IUndoAction next, bool continuous = false);
}

public class TransformAction : IUndoAction
{
    private readonly ActorRef _actor;
    private readonly TransformSnapshot _before;
    private readonly TransformSnapshot _after;

    public string Description { get; }
    public IEnumerable<AssetReference> Assets => [];

    public TransformAction(ActorProxy actor, TransformSnapshot before, TransformSnapshot after, string description)
    {
        _actor = new ActorRef(actor);
        _before = before;
        _after = after;
        Description = description;
    }

    public void Undo() => _actor.View.RestoreTransform(_before);
    public void Redo() => _actor.View.RestoreTransform(_after);
    public bool IsOrphaned => _actor.IsOrphaned;
    public IReadOnlyCollection<ActorId> Subjects => [_actor.Id];
}

/// <summary>An edit of an actor's bHidden (<see cref="ActorProxy.HiddenInGame"/>)</summary>
public sealed class ActorHiddenAction(ActorProxy actor, bool before, bool after) : IUndoAction
{
    private readonly ActorRef subject = new(actor);

    public string Description { get; } = $"{(after ? "Check" : "Uncheck")} “Hidden in game” on {actor.HistoryName}";
    public bool IsOrphaned => subject.IsOrphaned;
    public IReadOnlyCollection<ActorId> Subjects => [subject.Id];
    public IEnumerable<AssetReference> Assets => [];
    public void Undo() => subject.View.SetHiddenInGame(before);
    public void Redo() => subject.View.SetHiddenInGame(after);
}

/// <summary>An edit of an actor's Tag (<see cref="ActorProxy.TagText"/>)</summary>
public sealed class ActorTagAction(ActorProxy actor, NameReference before, NameReference after) : IUndoAction
{
    private readonly ActorRef subject = new(actor);

    public string Description { get; } = after == NameReference.None ? $"Clear Tag of {actor.HistoryName}" : $"Set Tag of {actor.HistoryName} to “{after.Instanced}”";
    public bool IsOrphaned => subject.IsOrphaned;
    public IReadOnlyCollection<ActorId> Subjects => [subject.Id];
    public IEnumerable<AssetReference> Assets => [];
    public void Undo() => subject.View.SetTag(before);
    public void Redo() => subject.View.SetTag(after);
}

/// <summary>An atomic transform step affecting multiple actors (e.g. a multi-select widget drag)</summary>
public class MultiTransformAction : IUndoAction
{
    private readonly (ActorRef Actor, TransformSnapshot Before, TransformSnapshot After)[] _entries;

    public string Description { get; }
    public IEnumerable<AssetReference> Assets => [];

    public MultiTransformAction(IReadOnlyList<(ActorProxy Actor, TransformSnapshot Before, TransformSnapshot After)> entries, string description)
    {
        _entries = [.. entries.Select(e => (new ActorRef(e.Actor), e.Before, e.After))];
        Description = description;
    }

    public void Undo()
    {
        // Resolve all views before mutating any, so a missing view leaves none changed
        var resolved = _entries.Select(e => (View: e.Actor.View, e.Before)).ToArray();
        foreach (var (view, before) in resolved) view.RestoreTransform(before);
    }

    public void Redo()
    {
        var resolved = _entries.Select(e => (View: e.Actor.View, e.After)).ToArray();
        foreach (var (view, after) in resolved) view.RestoreTransform(after);
    }

    public bool IsOrphaned => _entries.Any(e => e.Actor.IsOrphaned);
    public IReadOnlyCollection<ActorId> Subjects => _entries.Select(e => e.Actor.Id).ToArray();
}

/// <summary>
/// Steps made together, undone and redone as one (undone newest first). If one of them fails, the ones it had already undone or redone are put back and
/// the failure is thrown, with whatever couldn't be put back (<see cref="Rollback"/>)
/// </summary>
/// <param name="onUndone">Run once it's undone, or once a failed redo is put back (such as to select what was selected before it)</param>
/// <param name="onRedone">Run once it's redone, or once a failed undo is put back</param>
public sealed class GroupedUndoAction(IReadOnlyList<IUndoAction> steps, string description, Action onUndone = null, Action onRedone = null)
    : IUndoAction, IDisposable
{
    public string Description => description;
    public bool IsOrphaned => steps.Any(s => s.IsOrphaned);
    //(a step that doesn't say makes the group not say either: see IUndoAction.Subjects)
    public IReadOnlyCollection<ActorId> Subjects => steps.Any(s => s.Subjects is null) ? null : steps.SelectMany(s => s.Subjects).ToArray();
    public IEnumerable<AssetReference> Assets => steps.SelectMany(s => s.Assets);

    public void Undo() => Run(Enumerable.Reverse(steps), static s => s.Undo(), static s => s.Redo(), onUndone, onRedone);

    public void Redo() => Run(steps, static s => s.Redo(), static s => s.Undo(), onRedone, onUndone);

    private static void Run(IEnumerable<IUndoAction> order, Action<IUndoAction> apply, Action<IUndoAction> revert, Action onDone, Action onReverted)
    {
        var applied = new List<IUndoAction>();
        try
        {
            foreach (var step in order)
            {
                apply(step);
                applied.Add(step);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var failures = Rollback.TryEach(Enumerable.Reverse(applied), revert);
            if (onReverted is not null) failures.AddRange(Rollback.TryEach([onReverted], static reverted => reverted()));
            Rollback.ThrowIfAny(error, failures);
            throw;
        }
        onDone?.Invoke();
    }

    public void Dispose()
    {
        foreach (var step in steps) (step as IDisposable)?.Dispose();
    }
}

/// <summary>Putting back what an operation that failed part way had done</summary>
public static class Rollback
{
    /// <summary>Runs <paramref name="putBack"/> on each of <paramref name="items"/> in turn, whether or not one fails, and returns what failed</summary>
    public static List<Exception> TryEach<T>(IEnumerable<T> items, Action<T> putBack)
    {
        List<Exception> failures = [];
        foreach (T item in items)
        {
            try { putBack(item); }
            catch (Exception failure) when (failure is not OutOfMemoryException) { failures.Add(failure); }
        }
        return failures;
    }

    /// <summary>
    /// If anything couldn't be put back, throws <paramref name="error"/>, which the operation failed with, together with <paramref name="failures"/>.
    /// Otherwise returns, for the caller to rethrow <paramref name="error"/> as it is
    /// </summary>
    public static void ThrowIfAny(Exception error, List<Exception> failures)
    {
        if (failures.Count != 0) throw new AggregateException($"{error.Message} What it had changed couldn't all be put back.", [error, .. failures]);
    }

    /// <summary>Throws what couldn't be put back after an operation that didn't fail but undid itself, if anything couldn't</summary>
    public static void ThrowIfAny(List<Exception> failures)
    {
        if (failures.Count == 1) ExceptionDispatchInfo.Throw(failures[0]);
        if (failures.Count > 1) throw new AggregateException("What it had changed couldn't all be put back.", failures);
    }
}

public class UndoHistory : NotifyPropertyChangedBase
{
    private readonly Stack<IUndoAction> _undoStack = new();
    private readonly Stack<IUndoAction> _redoStack = new();

    public const int MaxHistorySize = 1000;

    /// <summary>Raised once steps are dropped (by a new step, trimming, <see cref="Clear"/> or <see cref="RemoveOrphaned"/>) and what they held is released</summary>
    public event Action Dropped;

    public bool CanUndo => _undoStack.Count > 0;
    public IEnumerable<string> UndoDescriptions => _undoStack.Select(step => step.Description);
    public IEnumerable<string> RedoDescriptions => _redoStack.Select(step => step.Description);

    /// <summary>The steps it can undo, then those it can redo</summary>
    public IEnumerable<IUndoAction> Steps => _undoStack.Concat(_redoStack);
    public bool CanRedo => _redoStack.Count > 0;

    private void NotifyCanUndoRedoChanged()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(UndoDescriptions));
        OnPropertyChanged(nameof(RedoDescriptions));
    }

    //a step being undone or redone; the stacks must not change under it
    private bool _executing;

    /// <summary>Whether a step is being undone or redone</summary>
    public bool IsExecuting => _executing;

    /// <summary>
    /// The edit under way that's one step however long it takes, such as a color picker's while it's open; null while there's none. Its first step is
    /// a new one, which the steps pushed after it while it's under way are merged into, if they can be (<see cref="IMergeableUndoAction"/>)
    /// </summary>
    public Func<object> ContinuousEdit { get; set; }

    //the continuous edit that made the last step, if one did
    private object _continuousEdit;
    private IUndoAction _continuousStep;

    public void Push(IUndoAction action)
    {
        if (_executing) throw new InvalidOperationException("A step can't be recorded while another is being undone or redone.");
        // (dropped once the history is as it will be: see Drop)
        List<IUndoAction> dropped;
        // (a continuous edit's step is a new one: its first isn't merged into the one before it, nor are its later ones once it's undone)
        object edit = ContinuousEdit?.Invoke();
        bool continuing = edit != null && edit == _continuousEdit && _undoStack.TryPeek(out IUndoAction top) && top == _continuousStep;
        if ((edit == null || continuing) && _undoStack.TryPeek(out IUndoAction previous) && previous is IMergeableUndoAction mergeable &&
            mergeable.TryMerge(action, continuing))
        {
            dropped = [.. _redoStack];
            _redoStack.Clear();
            NotifyCanUndoRedoChanged();
            Drop(dropped);
            return;
        }
        dropped = [.. _redoStack];
        _redoStack.Clear();
        if (_undoStack.Count >= MaxHistorySize)
        {
            // Convert to array, keep most recent entries
            var items = _undoStack.ToArray();
            _undoStack.Clear();
            // Items are in LIFO order (newest first), so keep first MaxHistorySize/2
            for (int i = MaxHistorySize / 2 - 1; i >= 0; i--)
            {
                _undoStack.Push(items[i]);
            }
            dropped.AddRange(items[(MaxHistorySize / 2)..]);
        }
        _undoStack.Push(action);
        (_continuousEdit, _continuousStep) = edit == null ? (null, null) : (edit, action);
        NotifyCanUndoRedoChanged();
        Drop(dropped);
    }

    public void Undo() => UndoMultiple(1);

    public void Redo() => RedoMultiple(1);

    /// <summary>
    /// Undoes up to <paramref name="count"/> actions, one at a time. An action moves to the redo stack only once it has succeeded, so if one throws
    /// it stays where it was (and the exception propagates); the ones before it remain undone
    /// </summary>
    public void UndoMultiple(int count) => Move(_undoStack, _redoStack, count, static action => action.Undo());

    /// <inheritdoc cref="UndoMultiple"/>
    public void RedoMultiple(int count) => Move(_redoStack, _undoStack, count, static action => action.Redo());

    private void Move(Stack<IUndoAction> from, Stack<IUndoAction> to, int count, Action<IUndoAction> execute)
    {
        if (_executing) throw new InvalidOperationException("Another step is being undone or redone.");
        _executing = true;
        try
        {
            for (int i = 0; i < count && from.TryPeek(out var action); i++)
            {
                execute(action);
                from.Pop();
                to.Push(action);
            }
        }
        finally
        {
            _executing = false;
            NotifyCanUndoRedoChanged();
        }
    }

    public void Clear()
    {
        List<IUndoAction> dropped = [.. _undoStack, .. _redoStack];
        _undoStack.Clear();
        _redoStack.Clear();
        NotifyCanUndoRedoChanged();
        Drop(dropped);
    }

    /// <summary>
    /// Releases what dropped actions hold (see <see cref="IUndoAction"/>); they're never undone or redone again. Called once they're off the stacks, so
    /// that neither a failure here nor <see cref="Dropped"/>'s handlers find them there
    /// </summary>
    private void Drop(IReadOnlyCollection<IUndoAction> actions)
    {
        if (actions.Count == 0) return;
        foreach (IUndoAction action in actions) (action as IDisposable)?.Dispose();
        Dropped?.Invoke();
    }

    /// <summary>
    /// Forgets the actions whose subjects were replaced, and the ones that depended on them. Removing an action makes its effect permanent, which the
    /// steps beyond it (older ones to undo, later ones to redo) were never applied against: undoing an older spline topology step would restore a
    /// point's connections from before the removed one's edit while its neighbours keep theirs. So every step beyond a removed one that shares an
    /// actor with it (or with any step removed for that reason) goes too, as does every step beyond one whose actors aren't known.
    /// Steps nearer than a removed one were applied on top of its effect, and stay
    /// </summary>
    public void RemoveOrphaned()
    {
        var dropped = new List<IUndoAction>();
        bool Prune(Stack<IUndoAction> stack)
        {
            //nearest first: an undo stack enumerates newest first, a redo stack next to redo first
            var kept = new List<IUndoAction>();
            var removedSubjects = new HashSet<ActorId>();
            bool removedUnknown = false;
            var removed = new List<IUndoAction>();
            foreach (IUndoAction action in stack)
            {
                IReadOnlyCollection<ActorId> subjects = action.Subjects;
                bool dependent = removedUnknown || removedSubjects.Count > 0 && (subjects is null || subjects.Any(removedSubjects.Contains));
                if (!action.IsOrphaned && !dependent)
                {
                    kept.Add(action);
                    continue;
                }
                removed.Add(action);
                if (subjects is null) removedUnknown = true;
                else removedSubjects.UnionWith(subjects);
            }
            if (removed.Count == 0) return false;
            dropped.AddRange(removed);
            stack.Clear();
            for (int i = kept.Count - 1; i >= 0; i--) stack.Push(kept[i]);
            return true;
        }
        if (Prune(_undoStack) | Prune(_redoStack)) NotifyCanUndoRedoChanged();
        Drop(dropped);
    }
}
