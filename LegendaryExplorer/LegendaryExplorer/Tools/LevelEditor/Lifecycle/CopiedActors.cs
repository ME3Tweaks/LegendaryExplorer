using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// A window's own state for the copied actors (<see cref="ActorClipboard"/>) it made or pasted: its views of each copy's actors, which Paste makes copies
/// of, and what its previews and registry know of each one's level. Only it changes them, from its own events, so nothing another window does reaches them
/// </summary>
public sealed class CopiedActors(IActorEditorContext editor)
{
    //the copies it has something of, with its views of each's actors if it has made them
    private readonly Dictionary<ActorCapture, ActorProxy[]> held = [];

    /// <summary>
    /// Copies <paramref name="sources"/>, some of its actors, as they're shown, anchored at <paramref name="anchor"/> (<see cref="ActorCapture.Make"/>), and
    /// has the copy until it lets go of it
    /// </summary>
    public ActorCapture Make(IReadOnlyList<ActorProxy> sources, Vector3 anchor)
    {
        var capture = ActorCapture.Make(editor, sources, anchor);
        held.Add(capture, null);
        ActorClipboard.Hold(capture);
        return capture;
    }

    /// <summary>Makes <paramref name="capture"/>, one it made (<see cref="Make"/>), the clipboard's, for every window to paste</summary>
    public void Copy(ActorCapture capture)
    {
        if (!held.ContainsKey(capture)) throw new ArgumentException("Only a copy this window made is put on the clipboard.", nameof(capture));
        ActorClipboard.Copy(capture);
    }

    /// <summary>
    /// For a paste: its views of <paramref name="capture"/>'s actors, which Paste makes copies of (<see cref="ActorDuplication.Begin"/>), drawn from the
    /// copy's level, which its previews then find by its path. Not drawn themselves. Made by the first paste and kept for the next, until the previews'
    /// caches they were made with are emptied (<see cref="ForgetViews"/>) or it lets go of the copy
    /// </summary>
    public ActorProxy[] ViewsOf(ActorCapture capture)
    {
        if (held.TryAdd(capture, null)) ActorClipboard.Hold(capture);
        // (once is enough until the previews' packages are let go of, when its last open level closes, so it's done for each paste)
        editor.RenderContext.PackageCache.UsePackage(capture.Package);
        if (held[capture] is { } existing)
        {
            if (existing.All(v => !v.IsDisposed)) return existing;
            // (made again together, so those still held go)
            foreach (var view in existing) view.Dispose();
            held[capture] = null;
        }
        var made = new List<ActorProxy>(capture.Actors.Count);
        try
        {
            foreach (var export in capture.Actors)
            {
                var view = ActorProxy.Create(editor, export);
                made.Add(view);
                view.OwningFile = capture.File;
                view.IsOutOfScene = true;
                view.LeaveSceneIfOutOfIt();
            }
        }
        catch
        {
            foreach (var view in made) view.Dispose();
            throw;
        }
        return held[capture] = [.. made];
    }

    /// <summary>Lets go of its views, before the previews' caches that their meshes were made with are emptied. The next paste makes others</summary>
    public void ForgetViews()
    {
        foreach (var capture in held.Keys.ToList())
        {
            if (held[capture] is { } views)
            {
                foreach (var view in views) view.Dispose();
            }
            held[capture] = null;
        }
    }

    /// <summary>
    /// Lets go of the copies that aren't the clipboard's and that none of <paramref name="files"/>' actors is a paste of (an uncommitted one, or an undone
    /// one, which redo would bring back)
    /// </summary>
    public void ReleaseUnused(IEnumerable<OpenLevelFile> files)
    {
        if (held.Keys.All(capture => capture == ActorClipboard.Copied)) return;
        var actors = files.SelectMany(f => f.Actors.Concat(f.RetainedActors)).ToList();
        Release(held.Keys.Where(c => c != ActorClipboard.Copied && !c.IsUsedBy(actors)).ToList());
    }

    /// <summary>Lets go of every copy, as its window closes, once its levels have</summary>
    public void ReleaseAll() => Release(held.Keys.ToList());

    //for each: its views, then what its previews and registry know of the copy's level, then its hold on the level, each whatever the one before does
    private void Release(List<ActorCapture> captures)
    {
        List<Exception> errors = [];
        void Try(Action action)
        {
            try { action(); }
            catch (Exception error) when (error is not OutOfMemoryException) { errors.Add(error); }
        }
        foreach (var capture in captures)
        {
            var views = held[capture];
            held.Remove(capture);
            if (views is not null)
            {
                foreach (var view in views) Try(view.Dispose);
            }
            Try(() => capture.ForgetIn(editor));
            Try(() => ActorClipboard.LetGo(capture));
        }
        if (errors.Count > 0) throw new AggregateException("The copied actors couldn't all be let go of.", errors);
    }
}
