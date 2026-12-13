using LegendaryExplorer.Misc;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Misc;
using LegendaryExplorerCore.Packages;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// Represents a single open level file in the multi-file LevelEditor.
/// Each instance is an <see cref="IPackageUser"/> registered on its own package,
/// so it receives per-package update notifications independently.
/// </summary>
public class OpenLevelFile : NotifyPropertyChangedBase, IPackageUser, IDisposable
{
    public IMEPackage Package { get; }
    public ExportEntry LevelExport { get; }
    public string FileName => Path.GetFileName(Package.FilePath);
    public string FilePath => Package.FilePath;

    private bool isVisible = true;
    /// <summary>Viewport only. Hiding a file leaves its actors, edits and category settings intact.</summary>
    public bool IsVisible
    {
        get => isVisible;
        set
        {
            if (!SetProperty(ref isVisible, value)) return;
            if (Lights.Count > 0)
            {
                if (value) lightingContext.AddLights(Lights);
                else lightingContext.RemoveLights(Lights);
                Owner?.InvalidateLightingDiagnostics();
            }
        }
    }

    /// <summary>Stable for the lifetime of the file, including steps recorded before another level opens.</summary>
    internal string HistoryName { get; }

    /// <summary>
    /// Whether it's a copied actor's temporary level (<see cref="ActorCapture"/>), which the editor doesn't show: a decal is committed into it without
    /// being projected, and its actor's view is pasted from without being in the scene
    /// </summary>
    internal bool IsCapture { get; init; }

    public ObservableCollectionExtended<ActorProxy> Actors { get; } = [];
    private readonly List<PendingActorDeletion> pendingDeletions = [];
    /// <summary>The new actors a commit creates: the drafts in the scene (not those that undo took out of it, which history keeps)</summary>
    public IEnumerable<ActorProxy> PendingCreations => Actors.Where(a => a.IsDraft);
    public IReadOnlyList<PendingActorDeletion> PendingDeletions => pendingDeletions.AsReadOnly();

    /// <summary>Its uncommitted materials, made when the material editor is first opened for it; null until then</summary>
    internal MaterialWorkspace Materials { get; private set; }

    /// <summary><see cref="Materials"/>, made if it hasn't been</summary>
    internal MaterialWorkspace GetOrCreateMaterials() => Materials ??= new MaterialWorkspace(Package);

    /// <summary>Drops its uncommitted materials (its pending changes are reset), handing them to the caller to let go of; null if it had none</summary>
    internal MaterialWorkspace DiscardMaterials()
    {
        var discarded = Materials;
        Materials = null;
        RecalculateDirty();
        return discarded;
    }
    public bool HasPendingLifecycleChanges => pendingDeletions.Count != 0 || PendingCreations.Any()
        || Actors.Any(member => member.UpgradePending);

    internal void AddDeletion(PendingActorDeletion deletion)
    {
        if (pendingDeletions.Contains(deletion)) throw new InvalidOperationException("Deletion is already pending.");
        deletion.Retain();
        pendingDeletions.Add(deletion);
        deletion.Actor.PendingDeletion = deletion;
        RecalculateDirty();
        Owner?.ShowPendingDeletion(deletion.Actor, true);
    }

    /// <summary>Attaches what stayed attached to <paramref name="views"/> in the package: a view that left the scene, or was rebuilt, let go of them</summary>
    public void ReattachTo(IReadOnlyCollection<ActorProxy> views)
    {
        if (views.Count == 0) return;
        var byExport = ActorProxy.BuildExportLookup(views);
        if (byExport.Count == 0) return;
        foreach (var attached in Actors)
        {
            if (attached.Base is null) attached.ResolveAttachment(byExport);
        }
    }

    internal void RemoveDeletion(PendingActorDeletion deletion)
    {
        if (!pendingDeletions.Remove(deletion)) return;
        deletion.Actor.PendingDeletion = null;
        //unlisted before it's let go, which disposes the view if nothing else holds it
        Owner?.ShowPendingDeletion(deletion.Actor, false);
        deletion.Release();
        RecalculateDirty();
    }

    /// <summary>
    /// Drops the pending deletions: after a commit, which made them (its drafts have exports then, so they're no longer pending), or before the file's
    /// actors are reloaded or closed (its drafts go with its actors)
    /// </summary>
    internal void ClearPendingDeletions()
    {
        foreach (var deletion in pendingDeletions.ToArray()) RemoveDeletion(deletion);
    }

    /// <summary>The Level's model and ModelComponents when they were last found to have no drawable BSP surfaces, or null</summary>
    internal (int Model, int[] Components)? UndrawnModel { get; set; }

    // Includes views absent from Actors that history can restore. Closing/reloading invalidates them too.
    internal HashSet<ActorProxy> RetainedActors { get; } = [];

    internal void DisposeRetainedActors()
    {
        foreach (var actor in RetainedActors) actor.Dispose();
        RetainedActors.Clear();
    }

    /// <summary>
    /// The level's lights, kept up to date even while the file is hidden from the viewport.
    /// </summary>
    public IReadOnlyList<Scene3D.SceneLight> Lights => Lighting?.Lights ?? Array.Empty<Scene3D.SceneLight>();

    public Scene3D.LevelLightSet Lighting { get; private set; }
    private Scene3D.MeshRenderContext lightingContext;

    /// <summary>
    /// Rereads the level's lights. Uncommitted edits of the file's light proxies are kept, and a light out of the scene (pending deletion) is left out
    /// </summary>
    internal void ReloadLights(LegendaryExplorerCore.Unreal.BinaryConverters.Level level, Scene3D.MeshRenderContext context)
    {
        Dictionary<ExportEntry, Scene3D.LightPreviewOverride> edits = [];
        // A view a refresh replaced is disposed, though history still holds it: its replacement draws its light
        foreach (var actor in Actors)
        {
            if (!actor.IsDisposed && actor is ILightProxy light && PreviewOverride(light, inActors: true) is { } edit)
                edits[light.Light.Component] = edit;
        }
        if (RetainedActors.Count > 0)
        {
            var activeActors = Actors.ToHashSet();
            foreach (var actor in RetainedActors)
            {
                if (!actor.IsDisposed && !activeActors.Contains(actor) && actor is ILightProxy light && PreviewOverride(light, inActors: false) is { } edit)
                    edits[light.Light.Component] = edit;
            }
        }
        var replacement = Scene3D.LevelLightSet.Load(level, context.PackageCache, edits.Count > 0 ? component => edits.GetValueOrDefault(component) : null);
        foreach (LightActorProxy draft in Actors.OfType<LightActorProxy>().Where(a => a.IsDraft))
        {
            if (DraftLight(draft, context.PackageCache, inActors: true) is { } light) replacement.ReplaceLight(draft.Light.Component, light);
        }
        lightingContext = context;
        if (IsVisible) context.ReplaceLights(Lights, replacement.Lights);
        Lighting = replacement;
    }

    /// <summary>
    /// Rebuilds one light from its proxy's current (possibly uncommitted) settings and transform, replacing it in the scene
    /// </summary>
    internal void UpdateLight(ILightProxy light, Scene3D.MeshRenderContext context)
    {
        if (Lighting is null) return;
        bool inActors = light is not ActorProxy actor || Actors.Contains(actor);
        var (previous, rebuilt) = RebuildLight(light, context.PackageCache, inActors);
        if (IsVisible && (previous is not null || rebuilt is not null))
            context.ReplaceLights(previous is null ? [] : [previous], rebuilt is null ? [] : [rebuilt]);
    }

    /// <summary>
    /// Rebuilds a batch of lights from their proxies' current settings and transforms, replacing them in the scene in one pass
    /// </summary>
    internal void UpdateLights(IEnumerable<ILightProxy> lights, Scene3D.MeshRenderContext context, IReadOnlySet<ActorProxy> activeActors = null)
    {
        if (Lighting is null) return;
        activeActors ??= Actors.ToHashSet();
        List<Scene3D.SceneLight> removed = null;
        List<Scene3D.SceneLight> added = null;
        foreach (var light in lights)
        {
            bool inActors = light is not ActorProxy actor || activeActors.Contains(actor);
            var (previous, rebuilt) = RebuildLight(light, context.PackageCache, inActors);
            if (previous is not null) (removed ??= []).Add(previous);
            if (rebuilt is not null) (added ??= []).Add(rebuilt);
        }
        if (IsVisible && (removed is not null || added is not null))
            context.ReplaceLights(removed ?? (IReadOnlyCollection<Scene3D.SceneLight>)[], added ?? (IReadOnlyCollection<Scene3D.SceneLight>)[]);
    }

    private (Scene3D.SceneLight Previous, Scene3D.SceneLight Rebuilt) RebuildLight(ILightProxy light, PackageCache cache, bool inActors)
    {
        ExportEntry component = light.Light.Component;
        Scene3D.SceneLight rebuilt = null;
        try
        {
            rebuilt = light is LightActorProxy { Light.IsDraft: true } draft
                ? DraftLight(draft, cache, inActors)
                : PackageLight(light, cache, PreviewOverride(light, inActors));
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine($"Could not rebuild light {component.InstancedFullPath}: {e.Message}");
        }
        return (Lighting.ReplaceLight(component, rebuilt), rebuilt);
    }

    /// <summary>
    /// Whether a bake reads the light, as it's shown or as the package has it (an edit can make it stop contributing): it's static, casts static
    /// shadows, or only adds bounced light
    /// </summary>
    internal bool ContributesToStaticLighting(ILightProxy light, PackageCache cache)
    {
        static bool Contributes(Scene3D.SceneLight scene) => scene is { HasStaticLighting: true } or { HasStaticShadowing: true } or { BakedGIOnly: true };
        // A new light's is its values', if the preview hasn't drawn it yet
        if (Contributes(Lighting?.Find(light.Light.Component) ?? (light is LightActorProxy { Light.IsDraft: true } draft ? DraftLight(draft, cache) : null))) return true;
        return light is ActorProxy { IsDraft: false } && Contributes(PackageLight(light, cache, edit: null));
    }

    /// <summary>A light of the package, with its proxy's pending edits</summary>
    private Scene3D.SceneLight PackageLight(ILightProxy light, PackageCache cache) => PackageLight(light, cache, PreviewOverride(light));

    private Scene3D.SceneLight PackageLight(ILightProxy light, PackageCache cache, Scene3D.LightPreviewOverride edit)
    {
        ExportEntry component = light.Light.Component;
        //the same owner transform the level's loader uses when the light isn't moved: a collection's is read from the level's collection by index
        Matrix4x4? ownerTransform = edit?.OwnerTransform ?? light switch
        {
            CollectionActorComponentProxy collectionLight => collectionLight.SavedLocalToWorld,
            ActorProxy { Export: var owner } when owner != component => LegendaryExplorerCore.Unreal.ActorUtils.GetLocalToWorld(owner),
            _ => (Matrix4x4?)null
        };
        return Scene3D.SceneLight.Create(component, OwnerClass(light), cache, ownerTransform, edit?.Properties);
    }

    /// <summary>
    /// A new light's, which isn't in the package: made from its values while it's a draft in the scene. Once its commit has made its component,
    /// the package's light is the one drawn (its view is rebuilt from it), so this is null
    /// </summary>
    private Scene3D.SceneLight DraftLight(LightActorProxy draft, PackageCache cache) =>
        DraftLight(draft, cache, Actors.Contains(draft));

    private static Scene3D.SceneLight DraftLight(LightActorProxy draft, PackageCache cache, bool inActors) => draft.IsDraft && inActors
        ? Scene3D.SceneLight.CreateDraft(draft.Light.Component, draft.Light.Type, draft.Light.CopyDraftValues(), draft.ClassName, cache, draft.LocalToWorld,
            draft.Light.GetChangedProperties())
        : null;

    /// <summary>
    /// How the preview draws the light instead of as the package has it: with its pending edits, or, while it's out of the scene (pending deletion),
    /// disabled, which SceneLight leaves out
    /// </summary>
    private static Scene3D.LightPreviewOverride PreviewOverride(ILightProxy light, bool inActors) =>
        light is ActorProxy && !inActors
        ? new(null, [new LegendaryExplorerCore.Unreal.BoolProperty(false, "bEnabled")])
        : light.Light.GetPreviewOverride(light.EditedOwnerTransform);

    private Scene3D.LightPreviewOverride PreviewOverride(ILightProxy light) =>
        PreviewOverride(light, light is not ActorProxy view || Actors.Contains(view));

    private static string OwnerClass(ILightProxy light) => light switch
    {
        CollectionActorComponentProxy collection => collection.CollectionActorExport.ClassName,
        ActorProxy actor => actor.ClassName,
        _ => ""
    };

    //null outside the window (in tests)
    private readonly LevelEditor Owner;

    private bool isDirty;
    public bool IsDirty
    {
        get => isDirty;
        set
        {
            if (SetProperty(ref isDirty, value))
            {
                Owner?.UpdateGlobalDirtyState();
            }
        }
    }

    /// <summary>
    /// A new actor (a draft) is one of the file's actors, and wholly uncommitted, so it makes the file dirty. Called whenever pending changes change
    /// </summary>
    public void RecalculateDirty()
    {
        IsDirty = pendingDeletions.Count != 0 || Materials?.HasChanges == true || Actors.Any(a => a.IsDraft || a.IsDirty);
        OnPropertyChanged(nameof(CanChangeReadOnly));
    }

    /// <summary>
    /// Whether <see cref="IsReadOnly"/> can be changed now: not made read-only while the file has new or deleted actors, nor changed while the window makes
    /// every file read-only
    /// </summary>
    public bool CanChangeReadOnly => !IsReadOnlyForWindow && (IsReadOnly || !HasPendingLifecycleChanges);

    //every file of a bake preview is, and of a window with the material editor open (whose session is one undo step, once it closes)
    private bool IsReadOnlyForWindow => Owner is { IsBakePreview: true } or { IsMaterialEditing: true };

    private bool isReadOnly;
    /// <summary>Whether this file has been permanently disposed</summary>
    public bool IsDisposed { get; private set; }
    /// <summary>Whether it was made read-only itself, whatever the window says (<see cref="IsReadOnly"/>): what a recent set remembers</summary>
    public bool IsMarkedReadOnly => isReadOnly;
    public bool IsReadOnly
    {
        get => IsReadOnlyForWindow || isReadOnly;
        set
        {
            // Not while it has new or deleted actors: a commit leaves a read-only file's out, but clears the history, which holds a pending deletion's
            // only way back
            if (value && HasPendingLifecycleChanges)
            {
                //tells a binding that set it that it's unchanged
                OnPropertyChanged();
                return;
            }
            //(kept while the window makes it read-only anyway, as opening a recent set does)
            if (isReadOnly == value) return;
            if (Owner is { IsBakePreview: false } owner && !owner.UndoHistory.IsExecuting && owner.OpenFiles.Contains(this))
            {
                owner.RecordFileReadOnlyChange(this, value);
            }
            else
            {
                isReadOnly = value;
                NotifyReadOnlyChanged();
                Owner?.UpdatePlacementOptions();
            }
        }
    }

    /// <summary>Applies a read-only change directly without pushing an undo step (for undo/redo execution and recent-set restoration)</summary>
    internal void SetReadOnlyDirect(bool value)
    {
        if (value && HasPendingLifecycleChanges)
            throw new InvalidOperationException($"{FileName} can't be made read-only while it has new, deleted, or upgraded actors to commit.");
        if (isReadOnly == value) return;
        isReadOnly = value;
        NotifyReadOnlyChanged();
        Owner?.UpdatePlacementOptions();
    }

    /// <summary>Why <paramref name="file"/>'s actors can't be edited, when it's read-only (<see cref="IsReadOnly"/>) or there's none</summary>
    internal static string ReadOnlyRefusalOf(OpenLevelFile file) =>
        file?.Owner is { IsMaterialEditing: true } ? LevelEditor.MaterialEditingRefusal : "Its file is read-only.";

    /// <summary>
    /// Whether it's read-only (<see cref="IsReadOnly"/>) changed, for it or for the window: says so to what can be edited only when it isn't. (Where actors
    /// can be placed is its caller's to update, once for all the files that changed)
    /// </summary>
    internal void NotifyReadOnlyChanged()
    {
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(CanChangeReadOnly));
        foreach (var actor in Actors) actor.NotifyReadOnlyChanged();
        Owner?.OnSelectionReadOnlyChanged();
    }

    public OpenLevelFile(LevelEditor owner, IMEPackage package, ExportEntry levelExport)
    {
        Owner = owner;
        Package = package;
        LevelExport = levelExport;
        // Keep earlier labels valid. For another copy of the same filename, include enough of
        // the containing path to distinguish it even when both are in CookedPCConsole folders.
        HistoryName = FileName;
        if (owner is null) return;
        string folder = Path.GetDirectoryName(FilePath);
        while (!string.IsNullOrEmpty(folder) && owner.OpenFiles.Any(f =>
                   f.FilePath.EndsWith(Path.DirectorySeparatorChar + HistoryName, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(f.FilePath, HistoryName, StringComparison.OrdinalIgnoreCase)))
        {
            string parent = Path.GetDirectoryName(folder);
            HistoryName = Path.Combine(parent is null ? folder : Path.GetFileName(folder), HistoryName);
            folder = parent;
        }
    }

    #region IPackageUser

    public void HandleUpdate(List<PackageUpdate> updates)
    {
        Owner.HandleFileUpdate(this, updates);
    }

    private Action _closedHandler;

    public void RegisterClosed(Action handler)
    {
        _closedHandler = handler;
    }

    public void ReleaseUse()
    {
        _closedHandler = null;
    }

    public void HandleSaveStateChange(bool isSaving)
    {
        Owner.HandleSaveStateChange(this, isSaving);
    }

    #endregion

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        ClearPendingDeletions();
        DisposeRetainedActors();
        foreach (var actor in Actors)
        {
            actor.Dispose();
        }
        Actors.Clear();
        Materials?.Dispose();
        Materials = null;
        // The registered close callback releases this tool's package reference exactly once.
        _closedHandler?.Invoke();
        _closedHandler = null;
    }
}
