using System;
using System.Collections.Generic;
using System.Linq;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// Changes to the scene (which actor views are drawn and pickable, and model changes made alongside) that either all take effect or none do.
/// Unless <see cref="Complete"/> is called before it's disposed, each step is undone in reverse order: views it attached are taken out again,
/// views it detached are put back where they were, and the selection is restored. Packages are never touched. Only one can be open on a scene at a time.
/// It never disposes a view: a detached one belongs to whoever detached it (an undo step that can attach the same view again), as does one
/// attached by an edit that was abandoned. Views join and leave their owning file's actors and the editor's (<see cref="IActorEditorContext.OnViewsAttached"/>)
/// </summary>
public sealed class SceneEdit : IDisposable
{
    private readonly IActorEditorContext editor;
    private readonly LevelEditorRenderContext scene;
    private readonly ActorProxy[] selection;
    private readonly List<Action> undo = [];
    private bool finished;

    public SceneEdit(IActorEditorContext editor)
    {
        scene = editor.RenderContext;
        //a nested edit would complete or roll back part of the outer one's steps on its own
        if (scene.IsEditingScene) throw new InvalidOperationException("Another change to the scene is in progress.");
        this.editor = editor;
        selection = [.. scene.SelectedActors];
        scene.IsEditingScene = true;
    }

    /// <summary>Draws views, as their owning files' actors, after those already drawn</summary>
    public void Attach(params IReadOnlyList<ActorProxy> views) => AttachEntries([.. views.Select(v => (v, (int?)null, (int?)null))]);

    /// <summary>Draws views where they were before they were detached (as <see cref="Detach"/> gives them): at an index in the scene, and in their file's actors</summary>
    public void AttachAt(IReadOnlyList<(ActorProxy View, int SceneIndex, int FileIndex)> placed) =>
        AttachEntries([.. placed.Select(p => (p.View, (int?)p.SceneIndex, (int?)p.FileIndex))]);

    //(one decal rebind, one outliner sort and one dirty update for each file, however many there are)
    private void AttachEntries(IReadOnlyList<(ActorProxy View, int? SceneIndex, int? FileIndex)> entries)
    {
        ObjectDisposedException.ThrowIf(finished, this);
        if (entries.Count == 0) return;
        var batch = entries.Select(e => e.View).ToArray();
        var drawn = InScene(batch);
        var seen = new HashSet<ActorProxy>();
        foreach (var view in batch)
        {
            ObjectDisposedException.ThrowIf(view.IsDisposed, view);
            if (!seen.Add(view) || drawn.ContainsKey(view)) throw new InvalidOperationException($"{view.DisplayText} is already in the scene.");
            RequireWritable(view.OwningFile);
        }
        //recorded first, so a failure part way through adding them still removes them
        undo.Add(() =>
        {
            scene.RemoveActors(batch);
            RemoveFromFiles(batch);
            editor.OnViewsDetached(batch);
        });
        int end = scene.DrawList_3D.Count;
        scene.InsertActors([.. entries.Select((e, i) => (e.SceneIndex ?? end + i, e.View))]);
        InsertIntoFiles(entries.Select(e => (e.View, e.View.OwningFile, e.FileIndex)));
        editor.OnViewsAttached(batch);
    }

    // A read-only file's actors aren't added or taken out, whether by an edit or by undoing or redoing one: a commit leaves its new or deleted actors
    // out, but clears the history, which holds a pending deletion's only way back (see OpenLevelFile.IsReadOnly)
    private static void RequireWritable(OpenLevelFile file)
    {
        if (file?.IsReadOnly == true) throw new InvalidOperationException($"{file.FileName} is read-only.");
    }

    /// <summary>Stops drawing views and removes them from their owning files' actors. They're deselected, without the selection being shown anew</summary>
    /// <returns>Where each was, in the scene and in its file's actors, for <see cref="AttachAt"/> to put it back</returns>
    public IReadOnlyList<(ActorProxy View, int SceneIndex, int FileIndex)> Detach(params IReadOnlyList<ActorProxy> views)
    {
        ObjectDisposedException.ThrowIf(finished, this);
        if (views.Count == 0) return [];
        var batch = views.ToArray();
        var sceneIndexes = InScene(batch);
        var placed = new List<(ActorProxy View, int SceneIndex, OpenLevelFile File, int FileIndex)>(batch.Length);
        var seen = new HashSet<ActorProxy>();
        foreach (var group in batch.GroupBy(v => v.OwningFile))
        {
            RequireWritable(group.Key);
            var fileIndexes = group.Key is null ? [] : IndexesIn(group.Key.Actors, group.ToArray());
            foreach (var view in group)
            {
                if (!seen.Add(view)) throw new InvalidOperationException($"{view.DisplayText} was listed more than once.");
                if (!sceneIndexes.TryGetValue(view, out int sceneIndex)) throw new InvalidOperationException($"{view.DisplayText} isn't in the scene.");
                placed.Add((view, sceneIndex, group.Key, fileIndexes.GetValueOrDefault(view, -1)));
            }
        }
        undo.Add(() =>
        {
            //(in order, so each goes back where it was among those put back before it)
            scene.InsertActors([.. placed.OrderBy(p => p.SceneIndex).Select(p => (p.SceneIndex, p.View))]);
            InsertIntoFiles(placed.Where(p => p.FileIndex >= 0).Select(p => (p.View, p.File, (int?)p.FileIndex)));
            editor.OnViewsAttached(batch);
        });
        editor.Deselect(batch);
        scene.RemoveActors(batch);
        RemoveFromFiles(batch);
        editor.OnViewsDetached(batch);
        return [.. placed.Select(p => (p.View, p.SceneIndex, p.FileIndex))];
    }

    //the scene positions of those of views that are drawn, found in one pass over the scene
    private Dictionary<ActorProxy, int> InScene(IReadOnlyCollection<ActorProxy> views) => IndexesIn(scene.DrawList_3D, views);

    private static Dictionary<ActorProxy, int> IndexesIn(IReadOnlyList<ActorProxy> list, IReadOnlyCollection<ActorProxy> items)
    {
        var wanted = items.ToHashSet();
        var found = new Dictionary<ActorProxy, int>(wanted.Count);
        for (int i = 0; i < list.Count && found.Count < wanted.Count; i++)
        {
            if (wanted.Contains(list[i])) found.TryAdd(list[i], i);
        }
        return found;
    }

    private static void InsertIntoFiles(IEnumerable<(ActorProxy View, OpenLevelFile File, int? FileIndex)> entries)
    {
        foreach (var group in entries.Where(e => e.File is not null).GroupBy(e => e.File))
        {
            var file = group.Key;
            var existing = file.Actors.ToHashSet();
            var adding = group
                .Where(e => existing.Add(e.View))
                .OrderBy(e => e.FileIndex ?? int.MaxValue)
                .ToList();
            if (adding.Count == 0) continue;
            if (adding.Count == 1)
            {
                var (view, _, fileIndex) = adding[0];
                file.Actors.Insert(Math.Clamp(fileIndex ?? file.Actors.Count, 0, file.Actors.Count), view);
            }
            else if (adding[0].FileIndex is null)
            {
                file.Actors.AddRange(adding.Select(e => e.View));
            }
            else
            {
                // Merge in one pass: inserting each would shift the rest of file.Actors every time
                var merged = new List<ActorProxy>(file.Actors.Count + adding.Count);
                int next = 0;
                foreach (var (view, _, fileIndex) in adding)
                {
                    int target = fileIndex is { } idx ? Math.Max(0, idx) : int.MaxValue;
                    while (merged.Count < target && next < file.Actors.Count) merged.Add(file.Actors[next++]);
                    merged.Add(view);
                }
                while (next < file.Actors.Count) merged.Add(file.Actors[next++]);
                file.Actors.ReplaceAll(merged);
            }
            file.RecalculateDirty();
        }
    }

    private static void RemoveFromFiles(IReadOnlyList<ActorProxy> views)
    {
        foreach (var group in views.Where(v => v.OwningFile is not null).GroupBy(v => v.OwningFile))
        {
            var file = group.Key;
            var removing = group.ToHashSet();
            if (removing.Count == 1)
            {
                if (!file.Actors.Remove(removing.First())) continue;
            }
            else
            {
                var remaining = new List<ActorProxy>(file.Actors.Count);
                foreach (var actor in file.Actors)
                {
                    if (!removing.Contains(actor)) remaining.Add(actor);
                }
                if (remaining.Count == file.Actors.Count) continue;
                file.Actors.ReplaceAll(remaining);
            }
            file.RecalculateDirty();
        }
    }

    /// <summary>Selects those of <paramref name="views"/> still drawn, through the editor: for an undo step putting back the selection it began with</summary>
    public void Reselect(IReadOnlyList<ActorProxy> views)
    {
        ObjectDisposedException.ThrowIf(finished, this);
        editor.Reselect(views ?? []);
    }

    /// <summary>Selects views (or, with none, nothing) through the editor; abandoning the edit restores the selection it began with</summary>
    public void Select(params IReadOnlyList<ActorProxy> views)
    {
        ObjectDisposedException.ThrowIf(finished, this);
        editor.Select(views);
    }

    /// <summary>Makes a model change that <paramref name="revert"/> undoes if the edit is abandoned</summary>
    public void Do(Action apply, Action revert)
    {
        ObjectDisposedException.ThrowIf(finished, this);
        undo.Add(revert);
        apply();
    }

    public void Complete()
    {
        ObjectDisposedException.ThrowIf(finished, this);
        finished = true;
        scene.IsEditingScene = false;
    }

    public void Dispose()
    {
        if (finished) return;
        finished = true;
        try
        {
            for (int i = undo.Count - 1; i >= 0; i--) undo[i]();
            editor.Select(selection);
        }
        finally
        {
            scene.IsEditingScene = false;
        }
    }
}
