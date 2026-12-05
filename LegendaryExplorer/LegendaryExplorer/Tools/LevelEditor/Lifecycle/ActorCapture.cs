using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using LegendaryExplorer.Lightmaps.Game;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// Copied actors (Copy, Ctrl+C), which Paste makes copies of: the actors as they were shown when they were copied, their uncommitted edits and all,
/// committed into a level of their own, which the editor doesn't show and nothing else uses, so that what they were copied from can then be edited,
/// deleted or closed. Each is made as a copy in another level is (<see cref="ActorCloning"/>): without its baked lighting or its references to its old
/// level's other objects, a collection's member made an actor of its own, with copies of what it uses. A paste is a copy of them in another level, made at
/// its commit from their level, which never changes. Their level is one of <see cref="TemporaryPackages"/>, made from their source's, whose imports are
/// found as their source's are. It's shared by every Level Editor window (<see cref="ActorClipboard"/>), which only read its level. What a window makes of
/// it (views to paste from, its previews' copy of its package, the actors' identities in its registry) is the window's, which it lets go of itself
/// (<see cref="CopiedActors"/>)
/// </summary>
public sealed class ActorCapture
{
    /// <summary>The level's package</summary>
    public IMEPackage Package { get; }
    /// <summary>The level, as the commit that made the copy wrote it</summary>
    public OpenLevelFile File { get; }
    /// <summary>The copied actors, the level's actors, in the order they were selected</summary>
    public IReadOnlyList<ExportEntry> Actors { get; private set; } = [];
    /// <summary>Where they were copied from (the active actor's location): what a paste at the cursor puts there</summary>
    public Vector3 Anchor { get; private set; }
    /// <summary>What their sources had that they don't, as the copy's status says: their baked lighting, their references to their old level's other objects</summary>
    public IReadOnlyList<string> NotCopied { get; private set; } = [];

    private ActorCapture(IReadOnlyList<ActorProxy> copied)
    {
        var first = copied[0];
        var source = first.Package;
        string label = copied.Count == 1
            ? $"the copy of {first.ActorName} from {Path.GetFileName(source.FilePath)}"
            : $"the copy of {copied.Count} actors from {Path.GetFileName(source.FilePath)}";
        Package = TemporaryPackages.Create(source, label);
        try
        {
            var world = Add("Package", "TheWorld", null);
            var level = Add("Level", "PersistentLevel", world);
            level.WriteBinary(LegendaryExplorerCore.Unreal.BinaryConverters.Level.Create(source.Game));
            File = new OpenLevelFile(null, Package, level) { IsCapture = true };
        }
        catch
        {
            TemporaryPackages.Release(Package);
            throw;
        }
    }

    private ExportEntry Add(string className, string name, IEntry parent)
    {
        var export = new ExportEntry(Package, parent, name) { Class = Package.GetEntryOrAddImport($"{(className == "Package" ? "Core" : "Engine")}.{className}", "Class") };
        Package.AddExport(export);
        export.WriteProperties([]);
        return export;
    }

    /// <summary>
    /// Why <paramref name="sources"/> can't be copied together, or null: they're from different levels. Their level finds its imports as their source's
    /// level does (TemporaryPackages.Create), which another level's actors' imports may not be found as
    /// </summary>
    internal static string TogetherRefusal(IReadOnlyList<ActorProxy> sources) =>
        sources.Select(s => s.Package).Distinct().Skip(1).Any() ? "Actors from different levels can't be copied together: copy each level's on its own." : null;

    /// <summary>
    /// Copies <paramref name="sources"/> as they're shown, anchored at <paramref name="anchor"/>. Their source's package is read as it is in memory, and
    /// nothing is written to it. If any can't be copied, the error says why, and nothing is left of the copy
    /// </summary>
    internal static ActorCapture Make(IActorEditorContext editor, IReadOnlyList<ActorProxy> sources, Vector3 anchor)
    {
        if (sources is null || sources.Count == 0) throw new InvalidOperationException("Select an actor first.");
        foreach (var source in sources)
        {
            if (ActorCloning.Refusal(source, null) is { } refusal)
                throw new InvalidOperationException($"{source?.ActorName} can't be copied. {refusal}");
        }
        if (TogetherRefusal(sources) is { } apart) throw new InvalidOperationException(apart);

        var capture = new ActorCapture(sources) { Anchor = anchor };
        var drafts = new List<ActorProxy>(sources.Count);
        var notCopied = new List<string>();
        var seenNotCopied = new HashSet<string>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nameProposer = editor.RenderContext.Registry.BeginNameBatch(capture.Package);
        var classCache = new Dictionary<(IMEPackage, string), IEntry>();
        using var load = editor.RenderContext.BeginLoad();
        try
        {
            foreach (var source in sources)
            {
                // As a copy into its level is judged (a placed draft's class, a member's actor class), said as Copy's, before MakeCopy runs
                if (source.MemberCollection is not null)
                {
                    string originClass = CollectionMemberUpgrade.Origin(source.Export ?? source.CloneSource)?.ClassName;
                    if (originClass is null || !classCache.ContainsKey((capture.Package, originClass)))
                    {
                        if (CollectionMemberUpgrade.ActorRefusal(source, capture.File, out var actorClass) is { } intoCapture)
                            throw new InvalidOperationException($"{source.ActorName} can't be copied. {intoCapture}");
                        if (originClass is not null && actorClass is not null)
                            classCache[(capture.Package, originClass)] = actorClass;
                    }
                }
                else if (source is { IsDraft: true, CloneSource: null })
                {
                    if (!classCache.ContainsKey((capture.Package, source.ClassName)))
                    {
                        if (ActorCreation.Refusal(capture.File, source.ClassName, editor.RenderContext.PackageCache, out var actorClass) is { } intoCapture)
                            throw new InvalidOperationException($"{source.ActorName} can't be copied. {intoCapture}");
                        if (actorClass is not null)
                            classCache[(capture.Package, source.ClassName)] = actorClass;
                    }
                }
                // An actor keeps its name, unless another copied actor has it already; a member is named as an actor of its class
                string name = source.MemberCollection is null && usedNames.Add(source.ActorName) ? source.ActorName : null;
                var draft = ActorCloning.MakeCopy(source, capture.File, name: name, nameProposer: nameProposer, skipRefusal: true, classCache: classCache);
                usedNames.Add(draft.ActorName);
                // (from here, disposed with the level if anything fails)
                capture.File.Actors.Add(draft);
                drafts.Add(draft);
                // Not drawn: it joined the scene's lighting as its meshes were made, and again as its source's lighting edits were carried
                draft.IsOutOfScene = true;
                draft.LeaveSceneIfOutOfIt();
                foreach (var note in NotCopiedFrom(source, draft, sources.Count == 1 ? "its" : $"{source.ActorName}'s"))
                {
                    if (seenNotCopied.Add(note)) notCopied.Add(note);
                }
            }
            capture.NotCopied = notCopied;
            // Their source's package as it is in memory: what a placed draft uses of its own package may not be in its file
            ActorCommit.Commit([capture.File], alsoSnapshot: sources.Select(s => s.Package).Distinct().ToArray());
            var exports = new List<ExportEntry>(drafts.Count);
            for (int i = 0; i < drafts.Count; i++)
            {
                exports.Add(drafts[i].Export ?? throw new InvalidOperationException($"{sources[i].ActorName}'s copy wasn't made."));
            }
            capture.Actors = exports;
            // (a paste is made as changed since its level's bake by its own commit)
            StaticLightingChanges.ClearAll(capture.Package);
            // Only their exports are kept: a paste is drawn from a window's views of them (CopiedActors.ViewsOf)
            capture.File.Actors.Clear();
            foreach (var draft in drafts) draft.Dispose();
        }
        catch (Exception error)
        {
            // (their records go with the level's). The copy's error is the one to say, whatever letting go of the level does
            try
            {
                try { capture.ForgetIn(editor); }
                finally { capture.Release(); }
            }
            catch (Exception disposal) when (disposal is not OutOfMemoryException) { throw new AggregateException(error.Message, error, disposal); }
            throw;
        }
        return capture;
    }

    //what source has that its copy, draft, won't: its baked lighting, its meshes' light environments that aren't its own, its references to its level.
    //Said of whose ("its", or the actor's name's possessive among several)
    private static List<string> NotCopiedFrom(ActorProxy source, ActorProxy draft, string whose)
    {
        var notCopied = new List<string>();
        var (hasBakedLighting, dropped) = ActorCloning.InspectForAnotherLevel(source);
        if (hasBakedLighting) notCopied.Add($"{whose} meshes' baked lighting");
        if (draft.Components.OfType<MeshComponentProxy>().Any(m => m.ExistingLighting?.DroppedEnvironment == true))
            notCopied.Add($"{whose} meshes' uncommitted light environment, which isn't {whose} own");
        if (dropped.Count > 0) notCopied.Add($"{whose} references to its level's {string.Join(", ", dropped.Select(e => e.ObjectName.Instanced))}");
        return notCopied;
    }

    /// <summary>
    /// Lets go of what <paramref name="editor"/>'s previews and registry know of the level (<see cref="CopiedActors"/>, Make): its previews' copy of its
    /// package, the meshes and materials made from it, the actors' identities. Only <paramref name="editor"/>'s own state, which only it changes
    /// </summary>
    internal void ForgetIn(IActorEditorContext editor)
    {
        var context = editor.RenderContext;
        context.PackageCache.ReleasePackage(Package.FilePath);
        context.ForgetPackage(Package);
        context.Registry.Forget(Package);
    }

    /// <summary>Whether any of <paramref name="actors"/> is a copy of it (a paste), which its commit makes from its level</summary>
    public bool IsUsedBy(IEnumerable<ActorProxy> actors) => actors.Any(a => a is { IsDisposed: false } && a.CloneSource?.FileRef == Package);

    /// <summary>Lets go of the level, once no window has anything of it (<see cref="ActorClipboard"/>, which is all that calls it)</summary>
    internal void Release()
    {
        try { File.Dispose(); }
        finally { TemporaryPackages.Release(Package); }
    }
}
