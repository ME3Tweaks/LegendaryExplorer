using System.Collections.Generic;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// Copies of actors, being moved before they're made (an Alt+drag) or placed at once (Duplicate, Paste): <see cref="ActorDuplication.Begin"/>. Move
/// <see cref="Copies"/>; then complete or cancel them
/// </summary>
public interface IActorDuplication
{
    /// <summary>The draft copies, in their sources' order: drawn, selected and movable until the duplicate completes or is cancelled</summary>
    IReadOnlyList<ActorProxy> Copies { get; }

    /// <summary>Takes on where the copies have been moved (a spline point's connection follows its copy)</summary>
    void Follow();

    /// <summary>
    /// Finishes it as one undo step for the caller to record. A copy left exactly where its source is, in its source's level, isn't a duplicate: it's
    /// cancelled, with any others (a group moves all its copies alike, so neither is any other), and there's no step. If it fails, it's cancelled, and
    /// the error is thrown
    /// </summary>
    IUndoAction Complete();

    /// <summary>Puts everything back as it was, and discards the copies</summary>
    void Cancel();
}
