using System;
using System.Collections.Generic;
using System.Linq;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>Ordered selection snapshots, using actor IDs so a snapshot can outlive its views.</summary>
internal sealed class SelectionHistory
{
    private readonly List<ActorId[]> back = [];
    private readonly List<ActorId[]> forward = [];
    private ActorId[] current;

    public bool Record(ActorId[] selection)
    {
        if (current is not null && current.SequenceEqual(selection)) return false;
        if (current is not null) back.Add(current);
        current = selection;
        forward.Clear();
        return true;
    }

    public IEnumerable<ActorId[]> GetSelections(bool goForward, Func<ActorId, bool> isAvailable) =>
        Destinations(goForward ? forward : back, isAvailable).Select(entry => entry.Available);

    public ActorId[] Move(bool goForward, int count, Func<ActorId, bool> isAvailable)
    {
        if (count < 1) return null;
        var source = goForward ? forward : back;
        var destination = goForward ? back : forward;
        foreach (var (index, available) in Destinations(source, isAvailable))
        {
            if (--count != 0) continue;
            MoveTo(source, destination, index);
            return available;
        }
        return null;
    }

    /// <summary>Aligns the cursor with a selection restored by edit undo or redo without discarding either direction.</summary>
    public void Reconcile(ActorId[] selection, Func<ActorId, bool> isAvailable)
    {
        if ((current ?? []).Where(isAvailable).SequenceEqual(selection)) return;

        var previous = Destinations(back, isAvailable).FirstOrDefault(entry => entry.Available.SequenceEqual(selection));
        var next = Destinations(forward, isAvailable).FirstOrDefault(entry => entry.Available.SequenceEqual(selection));
        if (previous.Available is not null && (next.Available is null || back.Count - previous.Index <= forward.Count - next.Index))
            MoveTo(back, forward, previous.Index);
        else if (next.Available is not null)
            MoveTo(forward, back, next.Index);
        else
        {
            if (current is not null) back.Add(current);
            current = selection;
        }
    }

    private void MoveTo(List<ActorId[]> source, List<ActorId[]> destination, int index)
    {
        // Carry skipped states across the cursor too. They can become reachable again after undo.
        if (current is not null) destination.Add(current);
        for (int i = source.Count - 1; i > index; i--) destination.Add(source[i]);
        current = source[index];
        source.RemoveRange(index, source.Count - index);
    }

    private IEnumerable<(int Index, ActorId[] Available)> Destinations(List<ActorId[]> source, Func<ActorId, bool> isAvailable)
    {
        var previous = current;
        for (int i = source.Count - 1; i >= 0; i--)
        {
            var selection = source[i];
            // Permanent deletions can make formerly different snapshots identical.
            if (previous is not null && previous.SequenceEqual(selection)) continue;
            var available = selection.Where(isAvailable).ToArray();
            // A deliberate deselection is navigable. A selection whose actors are all absent is skipped.
            if (available.Length == 0 && selection.Length != 0) continue;
            previous = selection;
            yield return (i, available);
        }
    }

    /// <summary>Replaces or removes actor IDs after permanent scene changes.</summary>
    public void UpdateActors(Func<ActorId, ActorId?> update)
    {
        ActorId[] Update(ActorId[] selection)
        {
            if (selection is not { Length: > 0 }) return selection;
            var remaining = selection.Select(update).Where(id => id.HasValue).Select(id => id.Value).Distinct().ToArray();
            return remaining.Length > 0 ? remaining : null;
        }

        foreach (var stack in new[] { back, forward })
        {
            for (int i = 0; i < stack.Count; i++) stack[i] = Update(stack[i]);
            stack.RemoveAll(selection => selection is null);
        }
        current = Update(current);
    }

    public void Clear()
    {
        back.Clear();
        forward.Clear();
        current = null;
    }
}
