using System;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// Picks actors by clicking them in the viewport, for something other than the selection, which stays as it is. What wants actors says which can be picked
/// and what picking one does, and the window runs it (<see cref="LevelEditor.BeginActorPicking"/>) until Esc, or until it's ended: one that's after a
/// single actor ends it from its <see cref="Pick"/>
/// </summary>
public sealed record ActorPicker
{
    /// <summary>What to click, shown over the viewport. Asked each frame, so it can follow what's being edited</summary>
    public required Func<string> Prompt { get; init; }
    /// <summary>Why an actor can't be picked, or null if it can. Decals that can't be are clicked through, to the surface they're on, and helper icons aren't drawn</summary>
    public required Func<ActorProxy, string> Refusal { get; init; }
    /// <summary>Whether an actor has been picked already, so it's drawn tinted. Asked of every visible actor each frame</summary>
    public required Func<ActorProxy, bool> IsPicked { get; init; }
    /// <summary>An actor that isn't refused was clicked</summary>
    public required Action<ActorProxy> Pick { get; init; }
    /// <summary>Whether what the actors are for is still there to be edited. Picking ends once it isn't</summary>
    public required Func<bool> IsCurrent { get; init; }
}
