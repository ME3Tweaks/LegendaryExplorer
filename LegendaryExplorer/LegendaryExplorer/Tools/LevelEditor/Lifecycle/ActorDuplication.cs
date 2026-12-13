using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// Duplicate, Paste and an Alt+drag: copies of actors, made together, selected together, and completed as one undo step. A spline point is duplicated
/// with a connection to its copy (<see cref="SplineActorProxy.BeginDuplicate"/>); everything else is cloned, all at once (<see cref="ActorCloning"/>)
/// </summary>
public sealed class ActorDuplication : IActorDuplication
{
    private readonly IActorEditorContext editor;
    private readonly IReadOnlyList<IActorDuplication> parts;
    private readonly ActorProxy[] previousSelection;
    private bool finished;

    public IReadOnlyList<ActorProxy> Copies { get; }

    private ActorDuplication(IActorEditorContext editor, IReadOnlyList<IActorDuplication> parts, ActorProxy[] copies, ActorProxy[] previousSelection)
    {
        this.editor = editor;
        this.parts = parts;
        Copies = copies;
        this.previousSelection = previousSelection;
    }

    /// <summary>
    /// Starts copying <paramref name="sources"/>: their draft copies are drawn and selected. Nothing is written to a package until a commit makes them.
    /// If one can't be started, those already started are cancelled and the selection is put back
    /// </summary>
    /// <param name="offset">Where each copy starts from its source, before it's selected (so it isn't an edit of the copy)</param>
    /// <param name="destination">The level they're made in: each source's own by default, or another open level (a paste)</param>
    public static IActorDuplication Begin(IActorEditorContext editor, IReadOnlyList<ActorProxy> sources, Vector3 offset = default, OpenLevelFile destination = null)
    {
        if (sources is null || sources.Count == 0) throw new ArgumentException("At least one actor is required.", nameof(sources));
        // A spline point is only duplicated in its own level (another level's copy would be a clone, which ActorCloning refuses)
        bool IsPoint(ActorProxy source) => source is SplineActorProxy && (destination is null || destination == source.OwningFile);
        var cloned = sources.Where(s => !IsPoint(s)).ToArray();
        var previousSelection = editor.RenderContext.SelectedActors.ToArray();
        var parts = new List<IActorDuplication>();
        using var load = editor.RenderContext.BeginLoad();
        try
        {
            if (cloned.Length > 0) parts.Add(ActorCloning.BeginClone(editor, cloned, offset, destination));
            foreach (var point in sources.OfType<SplineActorProxy>().Where(IsPoint)) parts.Add(point.BeginDuplicate(offset));
            if (parts.Count == 1) return parts[0];
            // Their copies, in their sources' order
            var copyOf = parts.SelectMany(p => p.Copies).Zip(cloned.Concat(sources.Where(IsPoint)), (copy, source) => (copy, source)).ToDictionary(p => p.source, p => p.copy);
            var duplication = new ActorDuplication(editor, parts, [.. sources.Select(s => copyOf[s])], previousSelection);
            editor.Select(duplication.Copies);
            return duplication;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var failures = Rollback.TryEach(Enumerable.Reverse(parts), static part => part.Cancel());
            failures.AddRange(Rollback.TryEach([previousSelection], editor.Reselect));
            Rollback.ThrowIfAny(error, failures);
            throw;
        }
    }

    public void Follow()
    {
        ObjectDisposedException.ThrowIf(finished, this);
        foreach (var part in parts) part.Follow();
    }

    public IUndoAction Complete()
    {
        ObjectDisposedException.ThrowIf(finished, this);
        finished = true;
        var steps = new List<IUndoAction>(parts.Count);
        int i = 0;
        try
        {
            for (; i < parts.Count; i++)
            {
                // A part left unmoved cancels itself (IActorDuplication.Complete), and so does the rest
                if (parts[i].Complete() is not { } step)
                {
                    Rollback.ThrowIfAny(RollBackComplete(steps, i + 1));
                    return null;
                }
                steps.Add(step);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            //(the one that failed cancelled itself)
            Rollback.ThrowIfAny(error, RollBackComplete(steps, i + 1));
            throw;
        }
        return new GroupedUndoAction(steps, $"Duplicate {Copies.Count} actors [{ActorProxy.HistoryLevels(Copies)}]",
            () => editor.Reselect(previousSelection), () => editor.Reselect(Copies));
    }

    //cancels the parts from remainingStart on, and undoes and discards the steps of those completed before them, newest first
    private List<Exception> RollBackComplete(List<IUndoAction> completed, int remainingStart)
    {
        var failures = Rollback.TryEach(parts.Skip(remainingStart).Reverse(), static part => part.Cancel());
        failures.AddRange(Rollback.TryEach(Enumerable.Reverse(completed), static step =>
        {
            step.Undo();
            (step as IDisposable)?.Dispose();
        }));
        failures.AddRange(Rollback.TryEach([previousSelection], editor.Reselect));
        return failures;
    }

    public void Cancel()
    {
        ObjectDisposedException.ThrowIf(finished, this);
        finished = true;
        var failures = Rollback.TryEach(Enumerable.Reverse(parts), static part => part.Cancel());
        failures.AddRange(Rollback.TryEach([previousSelection], editor.Reselect));
        Rollback.ThrowIfAny(failures);
    }
}
