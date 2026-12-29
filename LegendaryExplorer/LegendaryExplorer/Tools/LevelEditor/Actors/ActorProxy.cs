using LegendaryExplorer.Misc;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.Classes;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using static LegendaryExplorerCore.Unreal.UnrealFlags;

namespace LegendaryExplorer.Tools.LevelEditor;

public class ActorProxy : NotifyPropertyChangedBase, IDisposable, IHitProxy
{
    public IActorEditorContext Editor;
    private OpenLevelFile owningFile;
    public OpenLevelFile OwningFile
    {
        get => owningFile;
        //an actor that's already dirty (a draft) makes its new file dirty
        set
        {
            owningFile = value;
            if (isDirty && value is not null) value.IsDirty = true;
        }
    }

    public Matrix4x4 LocalToWorld;

    public List<PrimitiveComponentProxy> Components = [];

    /// <summary>The view of the actor it's attached to (<see cref="Attachment"/>), while that's in the scene; null otherwise</summary>
    public ActorProxy Base { get; private set; }
    /// <summary>The views in the scene of what's attached to it</summary>
    public List<ActorProxy> Attached { get; } = [];

    protected PropertyCollection Properties;

    /// <summary>The actor this proxy draws. A proxy rebuilt for the same actor (or export) has the same id</summary>
    public ActorId Id { get; }

    /// <summary>The committed export. Null for a draft, which has none until a commit writes it</summary>
    public ExportEntry Export { get; private set; }
    public bool IsDraft => Export is null;
    private readonly IMEPackage pcc;
    protected internal IMEPackage Pcc => pcc;
    /// <summary>The package the actor belongs to, whether or not it has an export there yet</summary>
    public IMEPackage Package => pcc;
    private readonly IEntry actorClass;
    protected internal IEntry ActorClass => actorClass;

    /// <summary>A value of the actor's: its own, else its archetypes' or its class default's (a draft's, its class default's). Null if none sets it</summary>
    internal T InheritedValue<T>(string name) where T : Property
    {
        if (Properties.GetProp<T>(name) is { } own) return own;
        var cache = Editor?.RenderContext.PackageCache;
        return Export is not null ? EffectiveLightingProperties.Inherited<T>(Export, name, cache).Property
            : EffectiveLightingProperties.ClassDefaultProperty<T>(actorClass, null, name, cache);
    }

    /// <summary>
    /// Gives a draft the export a commit created for it, as its actor's export too; null takes it back when the commit is abandoned
    /// </summary>
    private protected void BindExport(ExportEntry export)
    {
        Export = export;
        Editor.RenderContext.Registry.Bind(Id, export);
    }

    /// <summary>The label for an actor named <paramref name="name"/>: with its Tag, unless that's the class name (the default), or it has none (a member's copy)</summary>
    private string Label(string name) => Tag == NameReference.None || Tag.Instanced.CaseInsensitiveEquals(ClassName) ? name : $"{name} ({Tag.Instanced})";

    private void RefreshLabel()
    {
        DisplayText = Label(ActorName);
        OnPropertyChanged(nameof(DisplayText));
        OnPropertyChanged(nameof(CoverageToolTip));
    }

    /// <summary>A committed draft is labelled by the name its export was given</summary>
    private protected void OnCommittedAsNew()
    {
        DisplayText = Label(Export.ObjectName.Instanced);
        OnPropertyChanged(nameof(DisplayText));
        OnPropertyChanged(nameof(ActorName));
        OnPropertyChanged(nameof(IndexLabel));
        OnPropertyChanged(nameof(ExportLabel));
        OnPropertyChanged(nameof(SortIndex));
    }
    /// <summary>What an actor's Location property is called: Game 3 serializes it as "location"</summary>
    internal static string LocationPropertyName(MEGame game) => game.IsGame3() ? "location" : "Location";
    /// <summary>The actor's class name, as <see cref="ExportEntry.ClassName"/> is for its export</summary>
    public string ClassName => Export?.ClassName ?? actorClass?.ObjectName.Name ?? "Class";
    /// <summary>The actor's object name: its export's, or the one proposed for a draft. Use this rather than <see cref="Export"/> for labels</summary>
    public string ActorName => Export?.ObjectName.Instanced ?? Editor?.RenderContext.Registry.NameOf(Id) ?? DisplayText;
    /// <summary>Export indices and proposed draft names are local to a level.</summary>
    internal string HistoryLevel => OwningFile?.HistoryName ?? Path.GetFileName(Package.FilePath);
    internal string HistoryName => $"{HistoryIdentity} [{HistoryLevel}]";
    internal string HistoryIdentity => Export is null ? $"{ActorName} (new)" : $"{ActorName} (#{Export.UIndex})";
    internal static string HistoryLevels(IEnumerable<ActorProxy> actors) =>
        string.Join(", ", actors.Select(actor => actor.HistoryLevel).Distinct(StringComparer.OrdinalIgnoreCase));
    /// <summary>
    /// The outliner's order: committed actors by UIndex, then drafts (which have none). Only for sorting, never a UIndex
    /// </summary>
    public int SortIndex => Export?.UIndex ?? int.MaxValue;
    /// <summary>For the outliner and pending changes: the export's UIndex, or "new" for a draft</summary>
    public string IndexLabel => Export?.UIndex.ToString() ?? "new";
    private PendingActorDeletion pendingDeletion;
    internal PendingActorDeletion PendingDeletion
    {
        get => pendingDeletion;
        set
        {
            pendingDeletion = value;
            OnPendingDeletionChanged();
            NotifyPendingChange();
            //(a mesh or materials can't be chosen for an actor being deleted)
            foreach (var mesh in Components.OfType<MeshComponentProxy>()) mesh.NotifyCanChange();
        }
    }
    private protected virtual void OnPendingDeletionChanged() { }
    public bool IsPendingChange => IsDraft || IsDirty || PendingDeletion is not null;
    public string ChangeKind => PendingDeletion is not null ? "Delete" : IsDraft ? "Create" : EditKind;
    /// <summary>What <see cref="ChangeKind"/> calls an uncommitted change to a committed actor</summary>
    private protected virtual string EditKind => "Edit";
    public string PendingChangeStatus => PendingDeletion?.Status ?? $"{ChangeKind} {ActorName}";
    /// <summary>Why Delete can't remove this actor now, or null</summary>
    public virtual string DeleteRefusal => (IsDraft ? ActorDeletionPlan.RemovalRefusal(this) : ActorDeletionPlan.Refusal(this))
        ?? (upgradeRequested ? "Its upgrade to an actor is pending: undo that first."
        // A projection that only lands on it moves off it, as it does a mesh with an actor of its own. A Filter is the user's, and would be left listing nothing
        : neededBy?.Any(d => d.Decal?.Settings.Filter.Actors.Contains(Export) == true) == true ? "A decal's uncommitted Filter lists it: uncheck it there first." : null);

    /// <summary>
    /// The collection whose member it is (<see cref="CollectionActorComponentProxy"/>), or for a copy of a member, the collection its commit adds it to
    /// (<see cref="CloneCollection"/>). Null for anything else
    /// </summary>
    internal virtual ExportEntry MemberCollection => CloneCollection;
    /// <summary>Whether it's one of a collection's members, or a copy of one, which can be upgraded to an actor</summary>
    public bool IsCollectionMember => MemberCollection is not null;
    /// <summary>Why it can't be upgraded to an actor now, or null</summary>
    public string UpgradeRefusal => CollectionMemberUpgrade.Refusal(this);

    private bool upgradeRequested;
    //(made when a decal first needs it: most actors are never a member a decal lands on)
    private HashSet<DecalActorProxy> neededBy;

    /// <summary>For a collection's member: whether Upgrade to Actor was used on it, and not undone</summary>
    internal bool UpgradeRequested
    {
        get => upgradeRequested;
        set
        {
            upgradeRequested = value;
            OnUpgradeChanged();
        }
    }

    /// <summary>
    /// For a collection's member: whether the commit makes it an actor of its own (<see cref="CollectionMemberUpgrade"/>), because it was asked to, or
    /// because a decal needs one. It looks the same until then, and can be edited as ever. A copy of a member is made one, then upgraded, by the same commit
    /// </summary>
    internal bool UpgradePending => upgradeRequested || neededBy?.Count > 0;

    /// <summary>
    /// For a collection's member: says whether <paramref name="decal"/>'s uncommitted changes need it to be an actor: its Filter lists it, which only an actor
    /// can be, or its projection lands on it (in LE1-LE3's shipping levels, every static mesh a decal lands on has an actor of its own). This follows the
    /// decal, so it's no undo step of its own: the decal moving off, its Filter dropping it or its edit being undone ends it
    /// </summary>
    internal void SetNeededBy(DecalActorProxy decal, bool needed)
    {
        if (needed ? (neededBy ??= []).Add(decal) : neededBy?.Remove(decal) == true) OnUpgradeChanged();
    }

    private void OnUpgradeChanged()
    {
        UpdateDirty();
        NotifyPendingChange();
        NotifyRefusals();
    }
    /// <summary>Why it can't be duplicated now (by Duplicate, or an Alt+drag), or null</summary>
    public virtual string DuplicateRefusal => ActorCloning.Refusal(this);
    /// <summary>Why it can't be copied (for Paste, into its own level or another), or null</summary>
    public string CopyRefusal => ActorCloning.Refusal(this, null);
    /// <summary>Why it can't be opened in Package Editor, or null</summary>
    public string PackageEditorRefusal => IsDraft ? "It's new: it has no export to open until it's committed." : null;

    /// <summary>
    /// For a copy (<see cref="ActorCloning"/>): the saved actor it's a copy of, which its commit clones. A copy of a copy is another copy of the same actor.
    /// Null for anything else
    /// </summary>
    internal ExportEntry CloneSource { get; init; }

    /// <summary>
    /// For a copy of a collection's member: the collection its commit adds it to, as one of its members (<see cref="ActorCloning.MaterializeMember"/>).
    /// Its source's collection when it was made, whatever has happened to its source since. Null for anything else
    /// </summary>
    internal ExportEntry CloneCollection { get; init; }

    /// <summary>For a placed draft whose recipe has an asset (<see cref="ActorCreation.AssetKindOf"/>): the one it uses, which a copy of it uses too. Null otherwise</summary>
    internal virtual AssetReference DraftAsset => null;

    /// <summary>For a copy of a placed draft: its own values, its transform among them, which the copy is made with (<see cref="ActorCreation.CopyDraft"/>)</summary>
    internal PropertyCollection CopyOwnValues() => Properties.DeepClone();

    /// <summary>Whether its scale differs from the committed one, so that its commit cooks its brush's collision again (if it has cooked data)</summary>
    internal bool IsScaleDirty => DrawScale * DrawScale3D != _cleanSnapshot.DrawScale * _cleanSnapshot.DrawScale3D;

    /// <summary>The mesh drawn for <paramref name="component"/>, one of its components (a copy's: one of its source's), or null</summary>
    internal virtual MeshComponentProxy MeshDrawing(ExportEntry component) => Components.OfType<MeshComponentProxy>().FirstOrDefault(m => m.Export == component);

    /// <summary>
    /// Asks for <see cref="DeleteRefusal"/>, <see cref="UpgradeRefusal"/>, <see cref="DuplicateRefusal"/>, <see cref="CopyRefusal"/> and <see cref="PackageEditorRefusal"/> again: they
    /// depend on more than the actor (its file, the scene, its commit), which don't notify them
    /// </summary>
    internal void NotifyRefusals()
    {
        OnPropertyChanged(nameof(DeleteRefusal));
        OnPropertyChanged(nameof(UpgradeRefusal));
        OnPropertyChanged(nameof(DuplicateRefusal));
        OnPropertyChanged(nameof(CopyRefusal));
        OnPropertyChanged(nameof(PackageEditorRefusal));
    }

    /// <summary>
    /// For a committed actor's reference check (<see cref="ActorDeletionPlan.Prepare(ExportEntry, ExportEntry, DeletionRepairs)"/>): what the commit
    /// that deletes it also changes. It trashes what's already pending deletion in its file. Found now, so the check can run off the dispatcher
    /// </summary>
    public virtual DeletionRepairs GetDeletionRepairs() =>
        DeletionRepairs.None with { Trashed = OwningFile.PendingDeletions.SelectMany(d => d.Entries).ToHashSet<IEntry>() };

    /// <summary>
    /// Takes the actor out of the scene as one undo step for the caller to record: a draft outright, a committed actor as a pending deletion, with its
    /// reference check (<paramref name="plan"/>, made with <see cref="GetDeletionRepairs"/>). Its package is untouched until Commit Changes
    /// </summary>
    public virtual IUndoAction Delete(ActorDeletionPlan plan) => PendingActorDeletion.Delete([(this, plan)]);

    /// <summary>Takes a draft out of the scene (<see cref="Delete"/>), which needs no reference check</summary>
    public IUndoAction DeleteDraft() => IsDraft ? Delete(null) : throw new InvalidOperationException("Only an uncommitted actor can be deleted without a reference check.");
    internal void NotifyPendingChange()
    {
        OnPropertyChanged(nameof(IsPendingChange));
        OnPropertyChanged(nameof(ChangeKind));
        OnPropertyChanged(nameof(PendingChangeStatus));
    }
    /// <summary>For the details panel</summary>
    public string ExportLabel => Export is null ? "New: no export until committed" : $"Export {Export.UIndex}";

    public string OwningFileName => System.IO.Path.GetFileName(Pcc.FilePath);

    public string DisplayText { get; private set; }

    // Use the resolved proxy type so subclasses and collection components are
    // categorized consistently, regardless of their export names or tags.
    public virtual string Category => this switch
    {
        ILightProxy => "Lights",
        { IsVolume: true } => "Volumes",
        { IsVolumetricMesh: true } => "Volumetric meshes",
        PawnProxy => "Pawns",
        SkeletalMeshActorProxy or SFXStuntActorProxy => "Skeletal meshes",
        DynamicSMActorProxy => PlacementCategory.Dynamics.Name,
        BioArtPlaceableProxy => "Environment",
        StaticMeshActorProxy or StaticMeshComponentActorProxy => "Static meshes",
        PrefabInstanceProxy => "Prefabs",
        SFXDroppedPickupProxy or SFXDroppedAmmoProxy or SFXDroppedGrenadeProxy => "Pickups",
        _ => "Other"
    };

    private bool isDirty;
    public bool IsDirty
    {
        get => isDirty;
        protected set
        {
            if (SetProperty(ref isDirty, value))
            {
                NotifyPendingChange();
                if (OwningFile is not null)
                {
                    if (isDirty)
                        OwningFile.IsDirty = true;
                    else
                        OwningFile.RecalculateDirty();
                }
            }
        }
    }

    protected TransformSnapshot _cleanSnapshot;

    public virtual void MarkClean()
    {
        foreach (var mesh in Components.OfType<MeshComponentProxy>())
        {
            if (mesh is StaticMeshComponentProxy staticMesh) staticMesh.AcceptChosenMesh();
            mesh.AcceptChosenMaterials();
        }
        ShapeComponent?.MarkShapeClean();
        upgradeRequested = false;
        neededBy = null;
        propertiesBeforeCommit = null;
        _cleanSnapshot = SnapshotTransform();
        committedHiddenInGame = hiddenInGame;
        committedTag = Tag;
        IsDirty = false;
        if (Materialized)
        {
            Materialized = false;
            OnCommittedAsNew();
        }
    }

    //a commit writes its values into Properties too (replacing top-level properties, never editing one in place), so a shallow copy restores them
    private List<Property> propertiesBeforeCommit;

    /// <summary>
    /// Called before <see cref="CommitChanges"/> when the commit may be abandoned (its package writes rolled back): <see cref="AbandonCommit"/>
    /// then puts back what the commit changed in this view, and <see cref="MarkClean"/> accepts it
    /// </summary>
    internal virtual void BeginCommit() => propertiesBeforeCommit = [.. Properties];

    // A new actor's export is made as every placed Note and TargetPoint in LE1-LE3's shipping levels, and every spline point in LE3's (the only game
    // whose levels have them), is: these flags, its class as an import, no archetype, the Level as its outer, a Class_N name, a state frame for its
    // class, no binary after its properties, no owned objects, and one entry in Level.Actors. Theirs have assigned NetIndexes; see Materialize
    private const EObjectFlags NewActorFlags = EObjectFlags.Transactional | EObjectFlags.LoadForClient | EObjectFlags.LoadForServer
        | EObjectFlags.LoadForEdit | EObjectFlags.HasStack;

    /// <summary>
    /// Whether committing it as a draft writes all its values (its properties, not only its transform), so that its export can be made from them:
    /// the views of the classes with a recipe (<see cref="ActorCreation.RecipeClasses"/>)
    /// </summary>
    private protected virtual bool WritesAllValuesWhenCreated => false;

    /// <summary>A commit created this draft's export (<see cref="Materialize"/>), which it gives back if the commit is abandoned</summary>
    private protected bool Materialized { get; private set; }

    /// <summary>Whether its commit makes it from a snapshot of another file (<see cref="ActorCloning.MaterializeBatchInAnotherFile"/>) rather than <see cref="Materialize"/></summary>
    internal bool IsCrossFileClone => CloneCollection is null && CloneSource is not null && CloneSource.FileRef != Pcc;

    /// <summary>
    /// For a commit of a draft, before any of its file's drafts' exports are made: the name its export is made with. Its proposed name, unless the package
    /// has gained it since, under what it's made under, or another of the commit's drafts has it (<paramref name="reservedPaths"/>, which it's added to)
    /// </summary>
    /// <param name="nextIndexByClass">Where the search for a free name of a class goes on from, shared by the commit's drafts</param>
    internal NameReference ResolveMaterializeName(ExportEntry level, HashSet<string> reservedPaths, Dictionary<string, int> nextIndexByClass)
    {
        if (!IsDraft) throw new InvalidOperationException($"{DisplayText} already has an export.");
        string parentPath = (CloneCollection ?? level).InstancedFullPath;
        bool Free(NameReference candidate) => Pcc.FindExport($"{parentPath}.{candidate.Instanced}") is null && reservedPaths.Add($"{parentPath}.{candidate.Instanced}");
        var name = NameReference.FromInstancedString(Editor.RenderContext.Registry.NameOf(Id));
        if (Free(name)) return name;
        if (!nextIndexByClass.TryGetValue(ClassName, out int next)) next = Pcc.GetNextIndexedName(ClassName).Number;
        do name = new NameReference(ClassName, next++);
        while (!Free(name));
        nextIndexByClass[ClassName] = next;
        return name;
    }

    /// <summary>Binds a draft to the export its commit made, with its objects by its source's objects they're copies of (for a copy)</summary>
    internal void FinishMaterialize(ExportEntry export, Dictionary<ExportEntry, ExportEntry> copies)
    {
        BindExport(export);
        CloneCopies = copies;
        Materialized = true;
    }

    /// <summary>
    /// For a commit of a draft that isn't a copy of another file's actor, inside its package edit: creates the export, named <paramref name="name"/>
    /// (<see cref="ResolveMaterializeName"/>), in <paramref name="level"/> and its actors, so that every reference to the actor can be written, importing
    /// its class if the package has none. Its values are written by <see cref="CommitChanges"/>
    /// </summary>
    /// <param name="levelBinary"><paramref name="level"/>'s, which the new export is added to the Actors of. The caller writes it</param>
    internal void Materialize(ExportEntry level, Level levelBinary, NameReference name)
    {
        if (!IsDraft) throw new InvalidOperationException($"{DisplayText} already has an export.");
        if (IsCrossFileClone) throw new InvalidOperationException($"{DisplayText} is made from another file's snapshot.");
        // Not a universal factory: only the classes whose placed actors are known to be made this way, drawn by a view that writes all their values,
        // and copies of actors, which are their sources' values
        if (CloneSource is null && (!ActorCreation.RecipeClasses.Contains(ClassName) || !WritesAllValuesWhenCreated))
            throw new InvalidOperationException($"{ClassName} has no validated construction recipe.");
        if (CloneCollection is not null)
            FinishMaterialize(ActorCloning.MaterializeMember(CloneSource, CloneCollection, level, name, LocalToWorld, out var copies), copies);
        else if (CloneSource is not null)
            FinishMaterialize(ActorCloning.Materialize(CloneSource, level, levelBinary, name, out var copies), copies);
        else
        {
            BindExport(NewActorExport(Pcc, level, name, ActorCreation.ImportOf(ActorClass, Pcc), levelBinary));
            Materialized = true;
        }
    }

    /// <summary>A new actor's export, with no properties yet, as one of <paramref name="level"/>'s actors</summary>
    /// <param name="actorClass">An entry of <paramref name="package"/>'s</param>
    /// <param name="levelBinary"><paramref name="level"/>'s, which the new export is added to the Actors of, or null if not tracking level actors</param>
    internal static ExportEntry NewActorExport(IMEPackage package, ExportEntry level, NameReference name, IEntry actorClass, Level levelBinary)
    {
        // UE3 registers an object with a NetIndex as one of its package's net objects, and reports one that's another's or out of range
        // (UObject::SetNetIndex, UPackage::AddNetObject). INDEX_NONE registers nothing, so it can't collide
        byte[] stack = [.. StateFrame.Create(actorClass.UIndex).ToBytes(package), .. BitConverter.GetBytes(-1)];
        var export = new ExportEntry(package, level, name, stack) { Class = actorClass, ObjectFlags = NewActorFlags };
        package.AddExport(export);
        levelBinary?.Actors.Add(export.UIndex);
        return export;
    }

    // A placed actor's own component, in LE1-LE3's shipping levels (static mesh actors' and standalone lights'): the actor's subobject Class_N, an
    // instance of its class default's (its archetype), with these flags, and no template owner class or template name
    private const EObjectFlags NewComponentFlags = EObjectFlags.Transactional | EObjectFlags.LoadForClient | EObjectFlags.LoadForServer | EObjectFlags.LoadForEdit;

    /// <summary>
    /// For a commit of a draft, after <see cref="Materialize"/>: makes the new export's component from <paramref name="template"/>, its class default's,
    /// with <paramref name="properties"/> (its own values) and <paramref name="binary"/>, importing its class and template
    /// </summary>
    private protected ExportEntry NewComponent(ExportEntry template, PropertyCollection properties, ObjectBinary binary)
    {
        if (!Materialized) throw new InvalidOperationException($"{DisplayText}'s export wasn't just made.");
        //no template owner class, and INDEX_NONE as its NetIndex, as a new actor has (see Materialize)
        byte[] prePropertyData = [0, 0, 0, 0, .. BitConverter.GetBytes(-1)];
        var component = new ExportEntry(Pcc, Export, Pcc.GetNextIndexedName(template.ClassName), prePropertyData, properties, binary)
        {
            Class = ActorCreation.ImportOf(template.Class, Pcc),
            Archetype = ActorCreation.ImportOf(template, Pcc),
            ObjectFlags = NewComponentFlags
        };
        Pcc.AddExport(component);
        return component;
    }

    /// <summary>
    /// Takes on the Components array a commit wrote to <paramref name="owner"/> (registering a new component), if it's this actor's export. Replaced
    /// rather than edited, so abandoning the commit restores the old one
    /// </summary>
    internal void OnComponentsWritten(ExportEntry owner)
    {
        if (Export is null || Export != owner || Properties is null || owner.GetProperty<ArrayProperty<ObjectProperty>>("Components") is not { } components) return;
        Properties.AddOrReplaceProp(components);
    }

    /// <summary>The meshes whose pending lighting edits a commit writes to their own components, alongside this actor's</summary>
    internal virtual IEnumerable<MeshComponentProxy> LightingMeshes => Components.OfType<MeshComponentProxy>();

    /// <summary>
    /// The assets a commit of its pending values would write references to, which <see cref="AssetPorting"/> copies in first if they're other files': by
    /// default, its meshes' chosen ones (<see cref="StaticMeshComponentProxy.ChosenMesh"/>) and chosen materials (<see cref="MeshComponentProxy.ChosenMaterials"/>)
    /// </summary>
    internal virtual IEnumerable<AssetReference> AssetsToCopy => ChosenMeshes.Select(m => m.ChosenMesh).Concat(ChosenMaterialAssets);

    //the materials its meshes' chosen overrides are, which a commit writes
    private protected IEnumerable<AssetReference> ChosenMaterialAssets =>
        Components.OfType<MeshComponentProxy>().SelectMany(m => m.ChosenMaterials ?? []).Where(m => m is not null);

    /// <summary>
    /// The assets it refers to, whose packages (<see cref="AssetPackage"/>) are kept while it's in a level: those a commit copies in (<see cref="AssetsToCopy"/>),
    /// and its meshes' previews' own, which Revert draws again (a draft's placed mesh, while another is chosen)
    /// </summary>
    internal IEnumerable<AssetReference> AssetsInUse => AssetsToCopy.Concat(Components.OfType<MeshComponentProxy>().Select(m => m.PreviewMesh));

    //its meshes with a chosen mesh, which a commit writes
    private protected IEnumerable<StaticMeshComponentProxy> ChosenMeshes => Components.OfType<StaticMeshComponentProxy>().Where(m => m.ChosenMesh is not null);

    /// <summary>
    /// For a commit, once <see cref="AssetsToCopy"/> are copied in: uses what <paramref name="copyOf"/> gives for each (its copy, or the asset itself) in
    /// its place, as if it had been chosen. Returns what puts them back, for when the commit is abandoned. By default, its meshes' chosen ones, whose
    /// previews, already drawing them, are left as they are
    /// </summary>
    internal virtual Action UseCopiedAssets(Func<AssetReference, AssetReference> copyOf)
    {
        var chosen = ChosenMeshes.Select(m => (Mesh: m, m.ChosenMesh)).ToList();
        var materials = Components.OfType<MeshComponentProxy>().Where(m => m.ChosenMaterials is not null).Select(m => (Mesh: m, m.ChosenMaterials)).ToList();
        foreach (var (mesh, asset) in chosen) mesh.UseCopiedMesh(copyOf(asset));
        foreach (var (mesh, list) in materials) mesh.UseCopiedMaterials([.. list.Select(m => m is null ? null : copyOf(m))]);
        return () =>
        {
            foreach (var (mesh, asset) in chosen) mesh.UseCopiedMesh(asset);
            foreach (var (mesh, list) in materials) mesh.UseCopiedMaterials(list);
        };
    }

    /// <summary>
    /// One of its meshes was given another mesh or other materials to draw, or its own again (<see cref="StaticMeshComponentProxy.ShowMesh"/>,
    /// <see cref="MeshComponentProxy.ShowMaterials"/>)
    /// </summary>
    internal void OnMeshChosen()
    {
        if (!IsDisposed) LeaveSceneIfOutOfIt();
        RefreshVolumetricMesh();
        NotifyCoverageChanged();
        UpdateDirty();
    }

    //a mesh actor's (or a copy's) meshes, once reloaded, may be volumetric or no longer be, which moves it to another outliner category
    private void RefreshVolumetricMesh()
    {
        if (this is MeshActorProxy or StaticMeshComponentActorProxy or ActorCloneProxy)
            IsVolumetricMesh = Components.OfType<StaticMeshComponentProxy>().Any(component => component.IsVolumetric);
    }

    /// <summary>Undoes what a commit begun with <see cref="BeginCommit"/> changed in this view, leaving its pending edits as they were</summary>
    internal virtual void AbandonCommit()
    {
        if (Materialized)
        {
            Materialized = false;
            BindExport(null);
            CloneCopies = null;
        }
        if (propertiesBeforeCommit is null) return;
        Properties.Clear();
        Properties.AddRange(propertiesBeforeCommit);
        propertiesBeforeCommit = null;
    }

    /// <summary>
    /// The transform differs from the committed one
    /// </summary>
    public bool IsTransformDirty => !SnapshotTransform().Equals(_cleanSnapshot);

    /// <summary>
    /// Whether it has uncommitted changes that affect a bake (excluding attachment and standalone metadata like Tag)
    /// </summary>
    protected virtual bool HasUncommittedChanges() => IsHiddenDirty || HasUncommittedValueChanges;

    /// <summary>Whether it has uncommitted changes written by <see cref="CommitChanges"/> rather than attachment or standalone property writes</summary>
    private protected bool HasUncommittedValueChanges => IsDraft || IsTransformDirty || IsShapeDirty
        || Components.OfType<MeshComponentProxy>().Any(mesh => mesh.ExistingLighting?.HasChanges == true) || ChosenMeshes.Any()
        || Components.OfType<MeshComponentProxy>().Any(m => m.HasChosenMaterials);

    /// <summary>Whether its bake-relevant uncommitted changes are more than a pending collection-member upgrade</summary>
    internal virtual bool HasChangesBesidesUpgrade => HasUncommittedChanges();

    internal void RefreshLightingDirty() => UpdateDirty();

    internal void OnActorLightingEdited(MeshComponentProxy mesh, ActorLightingSettings before, ActorLightingSettings after)
    {
        UpdateDirty();
        Editor?.OnActorLightingEdited(mesh, before, after);
    }

    protected void UpdateDirty() => IsDirty = HasUncommittedChanges() || IsAttachmentDirty || IsTagDirty;

    private bool _isBeingAnimated;
    public bool IsBeingAnimated
    {
        get => _isBeingAnimated;
        private set => SetProperty(ref _isBeingAnimated, value);
    }

    private TransformSnapshot? _prematineeSnapshot;

    public void BeginMatineeControl()
    {
        if (!_isBeingAnimated)
            _prematineeSnapshot = SnapshotTransform();
        IsBeingAnimated = true;
    }

    public void EndMatineeControl()
    {
        IsBeingAnimated = false;
        if (_prematineeSnapshot is TransformSnapshot snap)
            RestoreTransform(snap);
        _prematineeSnapshot = null;
    }

    protected Rotator rotation;
    protected Vector3 location;
    protected Vector3 drawScale3D;
    protected float drawScale;
    protected Vector3 prePivot;
    public Rotator Rotation
    {
        get => rotation;
        set
        {
            if (IsReadOnly) return;
            var oldValue = rotation;
            if (rotation != value)
            {
                rotation = value;
                OnPropertyChanged(nameof(Rotation));
                if (value.Pitch != oldValue.Pitch) OnPropertyChanged(nameof(PitchDegrees));
                if (value.Yaw != oldValue.Yaw) OnPropertyChanged(nameof(YawDegrees));
                if (value.Roll != oldValue.Roll) OnPropertyChanged(nameof(RollDegrees));
                UpdateLocalToWorld();
                if (!IsBeingAnimated)
                    UpdateDirty();
            }
        }
    }
    public float PitchDegrees { get => rotation.Pitch.UnrealRotationUnitsToDegrees(); set => Rotation = new Rotator(value.DegreesToUnrealRotationUnits(), rotation.Yaw, rotation.Roll); }
    public float YawDegrees { get => rotation.Yaw.UnrealRotationUnitsToDegrees(); set => Rotation = new Rotator(rotation.Pitch, value.DegreesToUnrealRotationUnits(), rotation.Roll); }
    public float RollDegrees { get => rotation.Roll.UnrealRotationUnitsToDegrees(); set => Rotation = new Rotator(rotation.Pitch, rotation.Yaw, value.DegreesToUnrealRotationUnits()); }
    public Vector3 Location
    {
        get => location;
        set
        {
            if (IsReadOnly) return;
            var oldValue = location;
            if (location != value)
            {
                location = value;
                OnPropertyChanged(nameof(Location));
                if (value.X != oldValue.X) OnPropertyChanged(nameof(XPos));
                if (value.Y != oldValue.Y) OnPropertyChanged(nameof(YPos));
                if (value.Z != oldValue.Z) OnPropertyChanged(nameof(ZPos));
                UpdateLocalToWorld();
                if (!IsBeingAnimated)
                    UpdateDirty();
            }
        }
    }
    public float XPos { get => location.X; set => Location = location with { X = value }; }
    public float YPos { get => location.Y; set => Location = location with { Y = value }; }
    public float ZPos { get => location.Z; set => Location = location with { Z = value }; }

    //the class default object's, used when the actor doesn't set one
    private protected readonly Vector3 defaultDrawScale3D = Vector3.One;

    public Vector3 DrawScale3D
    {
        get => drawScale3D;
        set
        {
            if (IsReadOnly) return;
            var oldValue = drawScale3D;
            if (drawScale3D != value)
            {
                drawScale3D = value;
                OnPropertyChanged(nameof(DrawScale3D));
                if (value.X != oldValue.X) OnPropertyChanged(nameof(XScale));
                if (value.Y != oldValue.Y) OnPropertyChanged(nameof(YScale));
                if (value.Z != oldValue.Z) OnPropertyChanged(nameof(ZScale));
                UpdateLocalToWorld();
                if (!IsBeingAnimated)
                    UpdateDirty();
            }
        }
    }
    public float XScale { get => drawScale3D.X; set => DrawScale3D = drawScale3D with { X = value }; }
    public float YScale { get => drawScale3D.Y; set => DrawScale3D = drawScale3D with { Y = value }; }
    public float ZScale { get => drawScale3D.Z; set => DrawScale3D = drawScale3D with { Z = value }; }
    public float DrawScale
    {
        get => drawScale;
        set
        {
            if (IsReadOnly) return;
            if (SetProperty(ref drawScale, value))
            {
                UpdateLocalToWorld();
                if (!IsBeingAnimated)
                    UpdateDirty();
            }
        }
    }
    public Vector3 PrePivot
    {
        get => prePivot;
        set
        {
            if (IsReadOnly) return;
            if (SetProperty(ref prePivot, value))
            {
                UpdateLocalToWorld();
                if (!IsBeingAnimated)
                    UpdateDirty();
            }
        }
    }

    public virtual bool CanEditTransform => true;
    public virtual bool HasSpatialRepresentation => true;
    /// <summary>
    /// The collection whose member it draws, or null. A copy of a member is its collection's once its commit has made it (a draft isn't one yet, so a change
    /// to the collection, which shows the collection again, leaves it)
    /// </summary>
    public virtual ExportEntry CollectionOwner => Export is null ? null : CloneCollection;
    public bool IsReadOnly => !CanEditTransform || ((OwningFile is null || OwningFile.IsReadOnly)
                           && !(Editor?.IsApplyingUndoRedo ?? false));

    /// <summary>Whether its file is read-only (<see cref="OpenLevelFile.IsReadOnly"/>) changed: says so to its details, which can't be edited while it is</summary>
    internal virtual void NotifyReadOnlyChanged()
    {
        OnPropertyChanged(nameof(IsReadOnly));
        foreach (var mesh in Components.OfType<MeshComponentProxy>())
        {
            mesh.ExistingLighting?.NotifyReadOnlyChanged();
            //(a read-only file's meshes and materials can't be chosen)
            mesh.NotifyCanChange();
        }
    }

    public virtual ActorCoverage Coverage
    {
        get
        {
            if (this is ILightProxy) return new(ActorRepresentation.PartialScene,
                "Light contribution and editor icon; preview limitations are listed under lighting details.");
            if (this is BrushProxy && !Components.OfType<BrushComponentProxy>().Any())
                return new(ActorRepresentation.Unsupported, "No brush component was loaded for this actor.");
            if (this is BrushProxy) return new(ActorRepresentation.EditorMarker,
                "Brush/volume wireframe only; gameplay and postprocess effects are not simulated.");
            int meshes = Components.OfType<MeshComponentProxy>().Count(c => c.HasPreviewMesh);
            if (meshes == 0) return new(ActorRepresentation.Unsupported, "No renderable mesh was loaded for this actor.");
            bool partial = Components.Any(c => c is not MeshComponentProxy { HasPreviewMesh: true });
            return new(partial ? ActorRepresentation.PartialScene : ActorRepresentation.SceneRendered,
                partial ? "Some components have no renderable mesh." : "Loaded mesh geometry; visibility and material/lighting preview settings still apply.");
        }
    }
    public string CoverageLabel => Coverage.Label;
    public string CoverageReason => Coverage.Reason;
    public string CoverageToolTip => $"{DisplayText}\n{CoverageLabel}: {CoverageReason}";

    internal void NotifyCoverageChanged()
    {
        OnPropertyChanged(nameof(Coverage));
        OnPropertyChanged(nameof(CoverageLabel));
        OnPropertyChanged(nameof(CoverageReason));
        OnPropertyChanged(nameof(CoverageToolTip));
    }

    public virtual bool IsVolume => false;

    #region Volume shape

    /// <summary>A volume's brush component, whose hulls are its shape: its own, or a copy's stand-in of its source's. Null for other actors</summary>
    public BrushComponentProxy ShapeComponent => IsVolume ? Components.OfType<BrushComponentProxy>().FirstOrDefault() : null;

    /// <summary>A volume's hulls as it's drawn with them, with any pending shape edit; null if it isn't a volume, or has no BrushComponent</summary>
    public VolumeShape Shape => ShapeComponent?.Shape;

    /// <summary>Whether a volume's shape has been edited since it was loaded, placed, copied or committed</summary>
    public bool IsShapeDirty => ShapeComponent?.IsShapeDirty == true;

    /// <summary>Changes a volume's shape without recording an undo step (a drag, undo itself, and restoring)</summary>
    internal void RestoreShape(VolumeShape shape)
    {
        if (ShapeComponent is not { } component || shape == component.Shape) return;
        component.SetShape(shape);
        UpdateDirty();
        OnPropertyChanged(nameof(Shape));
    }

    /// <summary>Why a volume's shape can't be edited; null if it can</summary>
    public virtual string ShapeEditRefusal
    {
        get
        {
            if (!IsVolume) return "It isn't a volume.";
            if (ShapeComponent is not { } component) return "It has no BrushComponent of its own, so it has no shape to edit.";
            if (component.Shape.Pieces.Count == 0) return "None of its hulls has any volume, so it has no shape to edit.";
            if (IsReadOnly) return "Its file is read-only.";
            if (PendingDeletion is not null) return "It's being deleted.";
            if (!Matrix4x4.Invert(component.LocalToWorld, out _)) return "It's scaled to nothing along an axis: give it a size first.";
            return null;
        }
    }

    #endregion
    private bool isVolumetricMesh;
    public bool IsVolumetricMesh
    {
        get => isVolumetricMesh;
        //a preview refresh can change it, which moves the actor to another outliner category
        protected set
        {
            if (SetProperty(ref isVolumetricMesh, value)) OnPropertyChanged(nameof(Category));
        }
    }
    /// <summary>
    /// Its components aren't rendered in game: its bHidden is set (<see cref="HiddenInGame"/>). (Individual components can also be hidden, see <see cref="PrimitiveComponentProxy.HiddenGame"/>)
    /// </summary>
    public virtual bool IsHidden => hiddenInGame;

    private bool hiddenInGame, committedHiddenInGame;

    /// <summary>Its bHidden (its class default's if it has none), with any uncommitted edit, written by <see cref="WriteStandaloneProperties()"/></summary>
    public bool HiddenInGame
    {
        get => hiddenInGame;
        set
        {
            if (IsReadOnly || !HasHiddenInGame || value == hiddenInGame) return;
            bool before = hiddenInGame;
            SetHiddenInGame(value);
            Editor?.OnActorHiddenEdited(new ActorHiddenAction(this, before, value));
        }
    }

    /// <summary>Whether it has a bHidden to edit: a collection's member is a component, with no actor's values</summary>
    public virtual bool HasHiddenInGame => MemberCollection is null;

    /// <summary>Whether its bHidden differs from the committed one</summary>
    internal bool IsHiddenDirty => hiddenInGame != committedHiddenInGame;

    /// <summary>
    /// Takes its committed bHidden from <paramref name="props"/>, its saved values, or its class's default if they have none (classes such as Trigger are
    /// hidden by default). A pending edit is kept
    /// </summary>
    private protected void ReadCommittedHiddenInGame(PropertyCollection props, PackageCache cache)
    {
        bool edited = IsHiddenDirty;
        committedHiddenInGame = (props.GetProp<BoolProperty>("bHidden")
            ?? EffectiveLightingProperties.ClassDefaultProperty<BoolProperty>(actorClass ?? Export?.Class, Export, "bHidden", cache))?.Value ?? false;
        if (edited || hiddenInGame == committedHiddenInGame) return;
        hiddenInGame = committedHiddenInGame;
        OnPropertyChanged(nameof(HiddenInGame));
        OnPropertyChanged(nameof(IsHidden));
    }

    /// <summary>Sets its bHidden without recording an undo step (which undo itself uses)</summary>
    internal void SetHiddenInGame(bool value)
    {
        if (value == hiddenInGame) return;
        hiddenInGame = value;
        OnPropertyChanged(nameof(HiddenInGame));
        OnPropertyChanged(nameof(IsHidden));
        UpdateDirty();
        Editor?.OnActorHiddenChanged(this);
    }

    /// <summary>For a copy, whose saved values are its source's (<see cref="ActorCloning"/>): takes on its source's bHidden, as it's shown</summary>
    internal void SeedHiddenInGame(ActorProxy source)
    {
        if (HasHiddenInGame && source.HasHiddenInGame) hiddenInGame = source.hiddenInGame;
    }

    private NameReference committedTag = NameReference.None;

    /// <summary>Its Tag (what it inherits if it has none of its own), with any uncommitted edit, written by <see cref="WriteStandaloneProperties()"/></summary>
    public NameReference Tag { get; private set; } = NameReference.None;

    /// <summary>Its Tag as text to edit: empty for None</summary>
    public string TagText
    {
        get => Tag == NameReference.None ? "" : Tag.Instanced;
        set
        {
            //(not IsReadOnly: an actor whose transform can't be edited still has a Tag that can)
            if (!HasTag || OwningFile is not { IsReadOnly: false }) return;
            string text = value?.Trim();
            var tag = string.IsNullOrEmpty(text) ? NameReference.None : NameReference.FromInstancedString(text);
            var before = Tag;
            if (tag == before) return;
            SetTag(tag);
            Editor?.OnActorTagEdited(new ActorTagAction(this, before, tag));
        }
    }

    /// <summary>Whether it has a Tag to edit: a collection's member is a component, with no actor's values</summary>
    public virtual bool HasTag => MemberCollection is null;

    internal bool IsTagDirty => Tag != committedTag;

    private protected void ReadCommittedTag()
    {
        bool edited = IsTagDirty;
        committedTag = InheritedValue<NameProperty>("Tag")?.Value ?? NameReference.None;
        if (!edited && Tag != committedTag) ShowTag(committedTag);
    }

    private void ShowTag(NameReference value)
    {
        Tag = value;
        OnPropertyChanged(nameof(Tag));
        OnPropertyChanged(nameof(TagText));
        RefreshLabel();
    }

    internal void SetTag(NameReference value)
    {
        if (value == Tag) return;
        ShowTag(value);
        UpdateDirty();
    }

    internal void SeedTag(ActorProxy source)
    {
        if (HasTag && source.HasTag) ShowTag(source.Tag);
    }

    /// <summary>Writes standalone actor properties edited outside <see cref="CommitChanges"/> (bHidden, Tag)</summary>
    internal void WriteStandaloneProperties()
    {
        if (!IsHiddenDirty && !IsTagDirty) return;
        var props = Export.GetProperties();
        WriteStandaloneProperties(props);
        Export.WriteProperties(props);
        //(its values are written whole by later commits: CommitChanges. Replaced, not edited, so AbandonCommit restores them)
        WriteStandaloneProperties(Properties);
    }

    internal void WriteStandaloneProperties(PropertyCollection props)
    {
        if (IsHiddenDirty) props.AddOrReplaceProp(new BoolProperty(hiddenInGame, "bHidden"));
        if (IsTagDirty) props.AddOrReplaceProp(new NameProperty(Tag, "Tag"));
    }

    public TransformSnapshot SnapshotTransform() => new(location, rotation, drawScale, drawScale3D);

    public void RestoreTransform(TransformSnapshot snapshot)
    {
        Location = snapshot.Location;
        Rotation = snapshot.Rotation;
        DrawScale = snapshot.DrawScale;
        DrawScale3D = snapshot.DrawScale3D;
    }

    protected ActorProxy(IActorEditorContext context, ExportEntry actorExport)
        : this(context, actorExport, actorExport.FileRef, actorExport.Class, context.RenderContext.Registry.IdFor(actorExport),
            actorExport.ObjectName.Instanced, actorExport.GetCondensedProperties()) { }

    /// <summary>
    /// A draft actor: drawn from <paramref name="properties"/> (its own, without class defaults), with no export. Nothing is added to its package
    /// </summary>
    protected ActorProxy(IActorEditorContext context, ActorRecord draft, PropertyCollection properties)
        : this(context, null, draft.Package, draft.Class, draft.Id, draft.Name, properties) { }

    private ActorProxy(IActorEditorContext context, ExportEntry actorExport, IMEPackage package, IEntry actorClass, ActorId id, string name, PropertyCollection props)
    {
        Editor = context;
        Export = actorExport;
        pcc = package;
        this.actorClass = actorClass;
        Id = id;
        Properties = props;
        var cache = context.RenderContext.PackageCache;

        committedTag = InheritedValue<NameProperty>("Tag")?.Value ?? NameReference.None;
        Tag = committedTag;
        DisplayText = Label(name);
        ReadCommittedHiddenInGame(props, cache);

        var rotationProp = props.GetProp<StructProperty>("Rotation");
        var locationsProp = props.GetProp<StructProperty>("location");
        var drawScale3DProp = props.GetProp<StructProperty>("DrawScale3D");
        var prePivotProp = props.GetProp<StructProperty>("PrePivot");

        drawScale = props.GetProp<FloatProperty>("DrawScale")?.Value ?? 1;
        location = locationsProp != null ? CommonStructs.GetVector3(locationsProp) : Vector3.Zero;
        //some classes scale by default: Default__Terrain's DrawScale3D is 256
        if (drawScale3DProp is null && EffectiveLightingProperties.ClassDefaultProperty<StructProperty>(actorClass, actorExport, "DrawScale3D", cache) is { } defaultScale)
        {
            defaultDrawScale3D = CommonStructs.GetVector3(defaultScale);
        }
        drawScale3D = drawScale3DProp != null ? CommonStructs.GetVector3(drawScale3DProp) : defaultDrawScale3D;
        prePivot = prePivotProp != null ? CommonStructs.GetVector3(prePivotProp) : Vector3.Zero;
        rotation = rotationProp != null ? CommonStructs.GetRotator(rotationProp) : new Rotator(0, 0, 0);
        UpdateLocalToWorld();
        _cleanSnapshot = SnapshotTransform();
    }

    // Minimal identity for collection components, helper records and failed previews.
    protected ActorProxy(ExportEntry actorExport, IActorEditorContext context = null)
    {
        Editor = context;
        Export = actorExport;
        pcc = actorExport.FileRef;
        Id = context?.RenderContext.Registry.IdFor(actorExport) ?? ActorId.New();
        DisplayText = Export.ObjectName.Instanced;
        drawScale = 1;
        location =  Vector3.Zero;
        drawScale3D =  Vector3.One;
        prePivot =  Vector3.Zero;
        rotation = new Rotator(0, 0, 0);
        Properties = [];
        _cleanSnapshot = SnapshotTransform();
    }

    #region Attachment

    private ActorAttachment committedAttachment;
    private ActorAttachment pendingAttachment;

    //what its package has it attached to
    private ActorAttachment CommittedAttachment => committedAttachment ??= new ActorAttachment(
        Properties.GetProp<ObjectProperty>("Base") is { Value: not 0 } stored && Editor is not null ? Editor.RenderContext.Registry.IdForStored(Pcc, stored.Value) : default,
        Properties.TryResolveObjectProp(Pcc, "BaseSkelComponent", out ExportEntry component) ? component : null,
        Properties.GetProp<NameProperty>("BaseBoneName")?.Value ?? NameReference.None,
        InheritedValue<BoolProperty>("bHardAttach")?.Value ?? false,
        InheritedValue<BoolProperty>("bIgnoreBaseRotation")?.Value ?? false);

    /// <summary>What it's attached to, and how, with any uncommitted edit. Its base can be out of the scene, or not be loaded (<see cref="Base"/>)</summary>
    public ActorAttachment Attachment => pendingAttachment ?? CommittedAttachment;

    /// <summary>Whether what it's attached to, or how, was edited since it was loaded or committed</summary>
    public bool IsAttachmentDirty => pendingAttachment is not null;

    /// <summary>Whether it's one of its level's actors, rather than a member of one or something drawn as if it were one: only those are attached to each other</summary>
    public virtual bool IsAttachable => HasSpatialRepresentation && !IsCollectionMember && CollectionOwner is null
        && (IsDraft || Export.Parent is ExportEntry { ClassName: "Level" });

    //its class decides these, and nothing in the editor changes them. Asked of every actor each frame while picking one
    private (bool CanMove, bool CanCarry)? movement;
    private (bool CanMove, bool CanCarry) Movement
    {
        get
        {
            if (movement is { } known) return known;
            bool canMove = InheritedValue<BoolProperty>("bStatic") is not { Value: true } && InheritedValue<BoolProperty>("bMovable") is not { Value: false };
            movement = (canMove, canMove && InheritedValue<BoolProperty>("bWorldGeometry") is not { Value: true });
            return movement.Value;
        }
    }

    /// <summary>Whether the game can move it: it's bMovable, and not bStatic</summary>
    internal bool CanMoveInGame => Movement.CanMove;

    /// <summary>Whether it takes what's attached to it along: it can move, and isn't bWorldGeometry, whose attached actors AActor::SetBase doesn't keep</summary>
    internal bool CanCarryActors => Movement.CanCarry;

    /// <summary>Attaches it as <paramref name="attachment"/> says, until a commit writes it, as one undo step</summary>
    public void EditAttachment(ActorAttachment attachment)
    {
        var before = Attachment;
        if (attachment == before) return;
        SetAttachment(attachment);
        Editor.OnAttachmentEdited(new AttachmentAction(this, before, attachment));
    }

    /// <summary>Attaches it as <paramref name="attachment"/> says, without recording an undo step (which undo itself uses)</summary>
    internal void SetAttachment(ActorAttachment attachment)
    {
        var before = Attachment.Base;
        pendingAttachment = attachment == CommittedAttachment ? null : attachment;
        if (attachment.Base != before)
        {
            Base?.Attached.Remove(this);
            Base = null;
            if (attachment.IsAttached && Editor.RenderContext.FindActor(attachment.Base) is { } baseActor) AttachTo(baseActor);
        }
        UpdateDirty();
        Editor.OnAttachmentChanged();
    }

    /// <summary>Takes on what a commit wrote of its attachment (<see cref="AttachmentCommit"/>), once the commit is accepted</summary>
    internal void AcceptAttachment(IEnumerable<Property> written)
    {
        foreach (var property in written) Properties.AddOrReplaceProp(property);
        pendingAttachment = committedAttachment = null;
    }

    /// <summary>Takes on the list of what's attached to it a commit wrote, once the commit is accepted</summary>
    internal void AcceptAttached(ArrayProperty<ObjectProperty> written) => Properties.AddOrReplaceProp(written);

    /// <summary>The transform it was loaded or committed with</summary>
    internal TransformSnapshot CommittedTransform => _cleanSnapshot;

    /// <summary>Its transform with any uncommitted edit, wherever a matinee preview has it now</summary>
    internal TransformSnapshot EditedTransform => _prematineeSnapshot ?? SnapshotTransform();

    /// <summary>Its transform to the world if it were at <paramref name="transform"/></summary>
    internal Matrix4x4 LocalToWorldAt(TransformSnapshot transform) =>
        ActorUtils.ComposeLocalToWorld(transform.Location, transform.Rotation, transform.DrawScale * transform.DrawScale3D, prePivot);

    /// <summary>Where the package has it relative to the bone it's attached to, if that hasn't been edited; null otherwise</summary>
    internal (Vector3 Location, Rotator Rotation)? SavedRelativeTransform =>
        Attachment.Component is not null && (Attachment.Base, Attachment.Component, Attachment.Bone) == (CommittedAttachment.Base, CommittedAttachment.Component, CommittedAttachment.Bone)
        && Properties.GetProp<StructProperty>("RelativeLocation") is { } relativeLocation && Properties.GetProp<StructProperty>("RelativeRotation") is { } relativeRotation
            ? (CommonStructs.GetVector3(relativeLocation), CommonStructs.GetRotator(relativeRotation)) : null;

    /// <summary>Where it's attached to its base, as that's drawn: at the bone, or at the base itself. Null if its base isn't in the scene</summary>
    internal Vector3? AttachmentPoint => Base is null ? null
        : Base.Components.OfType<SkeletalMeshComponentProxy>().FirstOrDefault(c => c.Export == Attachment.Component)?.BoneLocation(Attachment.Bone)
            ?? Base.LocalToWorld.Translation;

    public void ResolveAttachment(IEnumerable<ActorProxy> actorProxies)
    {
        if (HasBase) ResolveAttachment(new AttachmentLookup(actorProxies as IReadOnlyCollection<ActorProxy> ?? [.. actorProxies]));
    }

    internal void ResolveAttachment(AttachmentLookup actors)
    {
        var baseActor = pendingAttachment is not null ? actors.Find(pendingAttachment.Base)
            : Properties.TryResolveObjectProp(Pcc, "Base", out ExportEntry baseExport) ? actors.Find(baseExport) : null;
        if (baseActor is not null) AttachTo(baseActor);
    }

    internal bool HasBase => pendingAttachment?.IsAttached ?? Properties.GetProp<ObjectProperty>("Base") is { Value: not 0 };

    private void AttachTo(ActorProxy baseActor)
    {
        Base = baseActor;
        baseActor.Attached.Add(this);
    }

    /// <summary>Lets go of the views of what it's attached to and what's attached to it, as it leaves the scene. What it's attached to is unchanged</summary>
    public void Detach()
    {
        Base?.Attached.Remove(this);
        Base = null;
        foreach (var attached in Attached)
        {
            attached.Base = null;
        }
        Attached.Clear();
    }

    /// <summary>
    /// Lets go of what a commit deleted, which took it out of this actor's attachment (<see cref="ActorDeletionPlan"/>). A commit writes <see cref="Properties"/>
    /// whole, so they'd bring it back otherwise
    /// </summary>
    /// <param name="indexes">The UIndexes of what was deleted in this actor's file, when it was</param>
    internal void ForgetDeletedAttachments(IReadOnlySet<int> indexes)
    {
        ActorDeletionPlan.WithoutAttachment(Properties, indexes);
        committedAttachment = null;
    }

    #endregion

    internal static Dictionary<ExportEntry, ActorProxy> BuildExportLookup(IEnumerable<ActorProxy> actors)
    {
        var lookup = actors.TryGetNonEnumeratedCount(out int count)
            ? new Dictionary<ExportEntry, ActorProxy>(count)
            : new Dictionary<ExportEntry, ActorProxy>();
        foreach (var actor in actors)
        {
            if (actor?.Export is { } export) lookup.TryAdd(export, actor);
        }
        return lookup;
    }

    protected virtual void UpdateLocalToWorld()
    {
        LocalToWorld = ActorUtils.ComposeLocalToWorld(location, rotation, drawScale * drawScale3D, prePivot);
        foreach (var cmp in Components)
        {
            cmp.UpdateLocalToWorld();
        }
    }

    public static bool CanCreate(ExportEntry actorExport, bool includeHelpers = false)
    {
        var kind = ActorClassification.Get(actorExport).Kind;
        switch (kind)
        {
            case ActorKind.Collection:
                // Collection exports are expanded by the level loader, not previewed individually.
                return false;
            case ActorKind.Helper:
            case ActorKind.Spline:
            case ActorKind.Decal:
                // Decal surfaces need their receiving actors loaded; an isolated export only has its helper.
                return includeHelpers && actorExport.IsA("Actor");
            case ActorKind.Light:
                return includeHelpers || LightActorProxy.HasSupportedLight(actorExport);
            default:
                return true;
        }
    }

    public static ActorProxy Create(IActorEditorContext context, ExportEntry actorExport)
    {
        var info = ActorClassification.Get(actorExport);
        try
        {
            return info.Kind switch
            {
                ActorKind.StaticMesh => new StaticMeshActorProxy(context, actorExport),
                ActorKind.SFXSkeletalMesh => new SFXSkeletalMeshActorProxy(context, actorExport),
                ActorKind.SkeletalMesh => new SkeletalMeshActorProxy(context, actorExport),
                ActorKind.KAsset => new KAssetProxy(context, actorExport),
                ActorKind.Decal => new DecalActorProxy(context, actorExport),
                ActorKind.Terrain => new TerrainProxy(context, actorExport),
                ActorKind.SplineLoft or ActorKind.Spline => new SplineActorProxy(context, actorExport),
                ActorKind.Foliage => new FoliageFactoryProxy(context, actorExport),
                ActorKind.DynamicMesh => new DynamicSMActorProxy(context, actorExport),
                ActorKind.Brush => new BrushProxy(context, actorExport),
                ActorKind.Stunt => new SFXStuntActorProxy(context, actorExport),
                ActorKind.Placeable => new BioArtPlaceableProxy(context, actorExport),
                ActorKind.BioPawn => new BioPawnProxy(context, actorExport),
                ActorKind.Pawn => new PawnProxy(context, actorExport),
                ActorKind.Prefab => new PrefabInstanceProxy(context, actorExport),
                ActorKind.Grenade => new SFXDroppedGrenadeProxy(context, actorExport),
                ActorKind.Ammo => new SFXDroppedAmmoProxy(context, actorExport),
                ActorKind.Pickup => new SFXDroppedPickupProxy(context, actorExport),
                ActorKind.Light when LightActorProxy.HasSupportedLight(actorExport) => new LightActorProxy(context, actorExport),
                ActorKind.Light => new EditorActorProxy(context, actorExport,
                    new(ActorKind.Helper, "Effects helpers", "Missing or unsupported light component.")),
                ActorKind.Collection => new EditorActorProxy(context, actorExport,
                    new(ActorKind.Helper, "Data", "Collection container; its components have separate outliner entries.", true)),
                _ => new EditorActorProxy(context, actorExport, info)
            };
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return EditorActorProxy.Failed(context, actorExport, e.Message);
        }
    }

    /// <summary>Retain the container and each local component, including unsupported or malformed components.</summary>
    public static List<ActorProxy> CreateCollection(IActorEditorContext context, ExportEntry export)
    {
        List<ActorProxy> actors = [];
        try
        {
            StaticCollectionActor collection = export.ClassName == "StaticMeshCollectionActor"
                ? export.GetBinaryData<StaticMeshCollectionActor>() : export.GetBinaryData<StaticLightCollectionActor>();
            int unresolved = 0;
            for (int i = 0; i < (collection.Components?.Count ?? 0); i++)
            {
                if (!export.FileRef.TryGetUExport(collection.Components[i], out var component)) { unresolved++; continue; }
                ActorProxy proxy;
                try
                {
                    if (i >= collection.LocalToWorldTransforms.Count) throw new InvalidOperationException("No serialized collection transform for this component.");
                    proxy = collection switch
                    {
                        StaticMeshCollectionActor mesh => new StaticMeshComponentActorProxy(context, component, mesh, i),
                        StaticLightCollectionActor light when SceneLight.GetLightType(component) is { } type
                            => new StaticLightCollectionComponentProxy(context, component, light, i, type),
                        _ => throw new InvalidOperationException("Unsupported collection light component.")
                    };
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    proxy = EditorActorProxy.Failed(context, component, e.Message, export);
                }
                actors.Add(proxy);
            }
            actors.Insert(0, new EditorActorProxy(context, export, new(ActorKind.Helper, "Data",
                $"Collection container; {actors.Count} local component entries. {unresolved} null, imported or unresolved component references.", true)));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            actors.Insert(0, EditorActorProxy.Failed(context, export, e.Message));
        }
        return actors;
    }

    protected void AddComponentArray<T>(MeshRenderContext context, ref List<T> components, [CallerArgumentExpression(nameof(components))] string propName = null) where T : PrimitiveComponentProxy
    {
        if (Properties.GetProp<ArrayProperty<ObjectProperty>>(propName) is { } componentArray)
        {
            for (int i = 0; i < componentArray.Count; i++)
            {
                IEntry entry = componentArray[i].ResolveToEntry(Pcc);
                if (entry is ExportEntry cmpExport && PrimitiveComponentProxy.Create(context, cmpExport, this) is T cmpProxy)
                {
                    cmpProxy.ActorPropertyName = $"{propName}[{i}]";
                    components.Add(cmpProxy);
                    Components.Add(cmpProxy);
                }
            }
        }
    }

    protected void AddComponent<T>(MeshRenderContext context, ref T component, [CallerArgumentExpression(nameof(component))] string propName = null) where T : PrimitiveComponentProxy
    {
        if (Properties.GetProp<ObjectProperty>(propName)?.ResolveToEntry(Pcc) is ExportEntry componentExport)
        {
            if (PrimitiveComponentProxy.Create(context, componentExport, this) is T cmpProxy)
            {
                cmpProxy.ActorPropertyName = propName;
                component = cmpProxy;
                Components.Add(cmpProxy);
            }
        }
    }

    public virtual void UpdateScene(LevelEditorRenderContext context, float deltaTime)
    {
        foreach (var component in Components)
        {
            component.UpdateScene(context, deltaTime);
        }
    }

    public virtual void Render(LevelEditorRenderContext context, RenderPass pass)
    {
        foreach (var component in Components)
        {
            if (!context.IsComponentVisible(component)) continue;
            // Meshes eligible for the selected light are tinted, and outlined after lighting so the outline survives additive light passes.
            // Actors picked already (ActorPicker) are only tinted.
            bool highlighted = context.HighlightedComponents.Contains(component);
            if (highlighted || context.PickedActors.Contains(this)) context.RenderFlags |= LevelEditorRenderContext.ShaderFlags.Highlighted;
            if (highlighted && pass is RenderPass.Base) context.DrawHighlightBounds(component.GetBounds());
            component.Render(context, pass);
            context.RenderFlags &= ~LevelEditorRenderContext.ShaderFlags.Highlighted;
        }
    }

    /// <summary>
    /// Where a ray in world space (from <paramref name="origin"/> along a unit <paramref name="direction"/>) first meets this actor's surface, within
    /// <paramref name="maxDistance"/>, for an actor whose surface the level's geometry (<see cref="LevelGeometry"/>) doesn't include; null if it
    /// doesn't, or if the actor can't tell
    /// </summary>
    public virtual float? RayHit(Vector3 origin, Vector3 direction, float maxDistance) => null;

    /// <summary>The normal (unnormalized, and either way up) of its surface at <paramref name="point"/>, where <see cref="RayHit"/> met it; null if it can't tell</summary>
    public virtual Vector3? SurfaceNormalAt(Vector3 point) => null;

    public virtual BoxSphereBounds GetBounds()
    {
        if (Components.Count is 0)
        {
            return new BoxSphereBounds
            {
                Origin = LocalToWorld.Translation
            };
        }
        var bounds = Components[0].GetBounds();
        for (int i = 1; i < Components.Count; i++)
        {
            bounds = bounds.Union(Components[i].GetBounds());
        }
        return bounds;
    }

    public int HitID { get; set; }

    public virtual int HitPriority => IHitProxy.StandardPriority;

    public virtual void CommitChanges(PackageCache packageCache = null)
    {
        if (IsDraft) throw new InvalidOperationException($"{DisplayText} is a draft: it has no export to commit to.");
        ThrowIfCopy();
        WriteTransform(Properties);
        Export.WriteProperties(Properties);
    }

    /// <summary>
    /// A copy's view is drawn with its source's values, which refer to its source's objects, so it's written only by <see cref="CommitClone"/>: a view's
    /// own commit would point the copy at its source's objects
    /// </summary>
    private protected void ThrowIfCopy()
    {
        if (CloneSource is not null) throw new InvalidOperationException($"{DisplayText} is a copy, which only its own commit writes (CommitClone).");
    }

    /// <summary>
    /// For a commit of a copy's view (<see cref="CloneSource"/>), once <see cref="Materialize"/> has made its export: writes its transform onto the export's
    /// own properties, which are its source's, with its references to its own objects, and its other pending edits onto the objects they're of
    /// (<see cref="CommitCloneEdits"/>). Its view is drawn from stand-ins, so nothing else of the view's is written. A member's transform is its
    /// collection's, which <see cref="ActorCloning.MaterializeMember"/> wrote (a light's commit also writes it onto its component's cached copy of its
    /// owner's transform, as a moved collection light's does)
    /// </summary>
    internal void CommitClone()
    {
        if (Export is null || CloneSource is null) throw new InvalidOperationException($"{DisplayText} isn't a copy with an export.");
        if (CloneCollection is null)
        {
            var props = Export.GetProperties();
            WriteTransform(props);
            Export.WriteProperties(props);
        }
        CommitCloneEdits(CloneCopies ?? throw new InvalidOperationException($"{DisplayText}'s export wasn't made by a commit."));
    }

    /// <summary>
    /// For a copy whose export a commit made (<see cref="Materialize"/>): its objects, by its saved actor's objects they're copies of, as
    /// EntryCloner.CloneTree copied them. Null otherwise
    /// </summary>
    internal IReadOnlyDictionary<ExportEntry, ExportEntry> CloneCopies { get; private set; }

    /// <summary>
    /// For <see cref="CommitClone"/>: writes the copy's pending edits other than its transform (its meshes' lighting, its light's settings) onto its
    /// exports, each the copy of the source's object its stand-in was drawn from, found in <paramref name="copies"/>
    /// </summary>
    private protected virtual void CommitCloneEdits(IReadOnlyDictionary<ExportEntry, ExportEntry> copies) { }

    /// <summary>Puts the actor's transform in <paramref name="props"/>: each value it has there, or that isn't its default</summary>
    private void WriteTransform(PropertyCollection props)
    {
        string locationPropName = LocationPropertyName(Export.Game);
        if (props.ContainsNamedProp(locationPropName) || Location != Vector3.Zero)
        {
            props.AddOrReplaceProp(CommonStructs.Vector3Prop(Location, locationPropName));
        }
        if (props.ContainsNamedProp("DrawScale") || DrawScale != 1f)
        {
            props.AddOrReplaceProp(new FloatProperty(DrawScale, "DrawScale"));
        }
        if (props.ContainsNamedProp("DrawScale3D") || DrawScale3D != defaultDrawScale3D)
        {
            props.AddOrReplaceProp(CommonStructs.Vector3Prop(DrawScale3D, "DrawScale3D"));
        }
        if (props.ContainsNamedProp("Rotation") || !Rotation.IsZero)
        {
            props.AddOrReplaceProp(CommonStructs.RotatorProp(Rotation, "Rotation"));
        }
        if (props.ContainsNamedProp("PrePivot") || PrePivot != Vector3.Zero)
        {
            props.AddOrReplaceProp(CommonStructs.Vector3Prop(PrePivot, "PrePivot"));
        }
    }

    /// <summary>
    /// Whether it's drawn in its editor's scene (<see cref="LevelEditorRenderContext.DrawList_3D"/>): kept by the scene's own adds and removes, so it's
    /// known without looking through the scene
    /// </summary>
    internal bool IsInScene { get; set; }

    /// <summary>Whether it was taken out of the scene and not put back (<see cref="LevelEditorRenderContext.RemoveActors"/>): a view kept for undo</summary>
    internal bool IsOutOfScene
    {
        get => isOutOfScene;
        set
        {
            if (isOutOfScene == value) return;
            isOutOfScene = value;
            OnOutOfSceneChanged();
        }
    }
    private bool isOutOfScene;

    /// <summary>Called when it leaves the scene (undone, or a draft deleted) or comes back</summary>
    private protected virtual void OnOutOfSceneChanged() { }

    /// <summary>
    /// Takes its meshes out of the scene's lighting and visibility-trace registries if it's out of the scene: a mesh made or reloaded meanwhile
    /// joined them, as loading does
    /// </summary>
    internal void LeaveSceneIfOutOfIt()
    {
        if (!IsOutOfScene) return;
        foreach (var mesh in Components.OfType<MeshComponentProxy>()) mesh.SetSceneMembership(false);
    }

    /// <summary>
    /// Applies mesh dependency edits without replacing the actor that selection and undo actions refer to.
    /// Structural actor/collection edits and non-mesh components still use the existing rebuild path.
    /// </summary>
    public virtual bool TryRefreshPreview(IMEPackage package, HashSet<int> updatedExports, bool force = false)
    {
        if (Export is not null && Export.FileRef == package && updatedExports.Contains(Export.UIndex) && this is not StaticMeshComponentActorProxy
            || this is CollectionActorComponentProxy collection && collection.CollectionActorExport.FileRef == package
                && updatedExports.Contains(collection.CollectionActorExport.UIndex)
            || Components.Any(component => component is not MeshComponentProxy && component.Export.FileRef == package
                && component.TestUIndexes(updatedExports)))
            return false;

        bool refreshed = false;
        try
        {
            foreach (var component in Components.OfType<MeshComponentProxy>())
                refreshed |= component.RefreshPreviewJoiningScene(package, updatedExports, force);
        }
        catch (Exception refreshing) when (IsOutOfScene)
        {
            //(leaving can't hide why the refresh failed)
            try { LeaveSceneIfOutOfIt(); }
            catch (Exception leaving) { throw new AggregateException(refreshing, leaving); }
            throw;
        }
        LeaveSceneIfOutOfIt();
        // ParentAnimComponent transforms must propagate even to children whose own settings did not change.
        if (refreshed)
            foreach (var component in Components) component.UpdateLocalToWorld();
        if (refreshed) NotifyCoverageChanged();
        if (refreshed) RefreshVolumetricMesh();
        return refreshed;
    }

    public virtual bool TestUIndexes(HashSet<int> uIndexes)
    {
        if (Export is not null && uIndexes.Contains(Export.UIndex))
        {
            return true;
        }
        foreach (var cmp in Components)
        {
            if (cmp.TestUIndexes(uIndexes))
            {
                return true;
            }
        }
        return false;
    }

    public virtual void SetAnimation(AnimSequence animSequence, float pos)
    {
        if (App.IsDebug && Debugger.IsAttached)
        {
            //If reached, need to add animation support for whatever kind of actor this is
            Debugger.Break();
        }
    }

    // The component ApplyMorphFace morphed, which is morphed again when a preview refresh reloads it
    private SkeletalMeshComponentProxy MorphedComponent;

    protected void ApplyMorphFace(SkeletalMeshComponentProxy skeletalMeshComponent)
    {
        if (skeletalMeshComponent is null) return;
        MorphedComponent = skeletalMeshComponent;
        if (Properties.GetProp<ObjectProperty>("MorphHead")?.ResolveToExport(Pcc, Editor?.PackageCache) is ExportEntry morphHead)
        {
            (BonePosition[] bonePositions, Vector3[][] vertexOffsets) = LegendaryExplorerCore.Unreal.Classes.BioMorphFace.GetBoneAndVertexPositions(morphHead);
            skeletalMeshComponent.ApplyMorph(bonePositions, vertexOffsets);
        }
    }

    /// <summary>
    /// Called when a preview refresh reloads one of the actor's skeletal mesh components, to reapply what the actor sets up on it
    /// (rather than the component's own properties). The morph is reread, so it matches the actor's current MorphHead
    /// </summary>
    internal virtual void OnComponentReloaded(SkeletalMeshComponentProxy component)
    {
        if (component == MorphedComponent) ApplyMorphFace(component);
    }

    #region IDisposable
    protected bool isDisposed;

    /// <summary>
    /// Replaced or closed. Undo actions that refer to it are orphaned
    /// </summary>
    public bool IsDisposed => isDisposed;

    private int historyOwners;

    /// <summary>Several lifecycle steps can retain the same view; only the last one releases an absent view.</summary>
    internal IDisposable RetainForHistory()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        historyOwners++;
        OwningFile?.RetainedActors.Add(this);
        return new HistoryLease(this);
    }

    private sealed class HistoryLease(ActorProxy actor) : IDisposable
    {
        private ActorProxy retained = actor;

        public void Dispose()
        {
            if (retained is not { } view) return;
            retained = null;
            if (--view.historyOwners != 0) return;
            view.OwningFile?.RetainedActors.Remove(view);
            if (!view.IsInScene)
            {
                view.Dispose();
                //an undone placement or copy that history has let go of: its proposed name is free again
                if (view.IsDraft) view.Editor?.RenderContext.Registry.Discard(view.Id);
            }
        }
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!isDisposed)
        {
            if (disposing)
            {
                foreach (var cmp in Components)
                {
                    cmp.Dispose();
                }
                Components.Clear();
            }
            isDisposed = true;
        }
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
    #endregion
}
