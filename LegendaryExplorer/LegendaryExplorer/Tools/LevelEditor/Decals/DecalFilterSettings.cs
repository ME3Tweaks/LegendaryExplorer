using System;
using System.Collections.Generic;
using System.Linq;
using LegendaryExplorer.Misc;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>Immutable actor references: indices are translated only when committing to a package.</summary>
public sealed class DecalFilterSettings : IEquatable<DecalFilterSettings>
{
    public string Mode { get; }
    /// <summary>
    /// The actors, with a collection's member as its component: it has no actor until the commit that upgrades it (<see cref="IsMember"/>). A new actor is
    /// the stand-in its mesh is drawn from: it has no export until the commit that makes it (<see cref="IsNew"/>)
    /// </summary>
    public IReadOnlyList<IEntry> Actors { get; }
    public DecalFilterSettings(string mode, IEnumerable<IEntry> actors)
    {
        Mode = mode;
        Actors = Array.AsReadOnly(actors.Where(e => e is not null).Distinct().ToArray());
    }
    private HashSet<IEntry> listed;
    internal bool Contains(IEntry entry) => (listed ??= [.. Actors]).Contains(entry);
    public bool Equals(DecalFilterSettings other) => other is not null && Mode == other.Mode && SameActors(other);
    internal bool SameActors(DecalFilterSettings other) => other is not null && Actors.Count == other.Actors.Count && Actors.All(other.Actors.Contains);
    public override bool Equals(object obj) => obj is DecalFilterSettings other && Equals(other);
    public override int GetHashCode() => Actors.Aggregate(Mode.GetHashCode(), (hash, actor) => hash ^ actor.GetHashCode());
    internal static DecalFilterSettings Read(ExportEntry component, PackageCache cache, PropertyCollection properties)
    {
        var (filter, package) = EffectiveLightingProperties.Inherited<ArrayProperty<ObjectProperty>>(component, "Filter", cache);
        return new(properties.GetProp<EnumProperty>("FilterMode")?.Value.Name ?? "FM_None",
            filter?.Select(p => package.GetEntry(p.Value)).Select(e => EffectiveLightingProperties.Resolve(e, cache) ?? e) ?? []);
    }
    /// <summary>Whether <paramref name="entry"/> in <see cref="Actors"/> is a mesh component: a collection's member, which a commit makes an actor</summary>
    internal static bool IsMember(IEntry entry) => entry.ClassName == "StaticMeshComponent";
    /// <summary>
    /// Whether <paramref name="entry"/> in <see cref="Actors"/> is a new actor's stand-in, which isn't in its package. Its actor may be out of the scene
    /// (deleted, say), and then a commit doesn't list it
    /// </summary>
    internal static bool IsNew(IEntry entry) => entry.FileRef.GetEntry(entry.UIndex) != entry;
    /// <summary>
    /// What a Filter lists <paramref name="actor"/> as, or null if it can't: a StaticMeshActor, or a collection's mesh by its component. Never the whole
    /// collection, which a shipping Filter never lists
    /// </summary>
    internal static IEntry EntryOf(ActorProxy actor)
    {
        if (actor.Editor is null || actor.Components.OfType<StaticMeshComponentProxy>().FirstOrDefault(c => c.IsStandIn == actor.IsDraft) is not { } mesh) return null;
        var component = mesh.Export;
        if (actor.IsDraft) return DecalComponentProxy.CanReceive(mesh) ? component : null;
        return actor is CollectionActorComponentProxy ? component : component.Parent is ExportEntry parent && parent.IsA("StaticMeshActor") ? parent : null;
    }
    /// <summary>
    /// This filter once a commit has made the new actors' exports: with those in place of their stand-ins (a copy of a collection's member's is its
    /// component: <see cref="IsMember"/>), and without those that are out of the scene
    /// </summary>
    /// <param name="newActorOf">The actor a stand-in is of, or null if it's out of the scene</param>
    internal DecalFilterSettings WithExports(Func<IEntry, ActorProxy> newActorOf) => new(Mode, Actors.Select(e => !IsNew(e) ? e
        : newActorOf(e) is not { } actor ? null : actor.Export ?? throw new InvalidOperationException($"{actor.ActorName} hasn't been made.")));
    /// <summary>This filter once its members are the actors a commit made them</summary>
    internal DecalFilterSettings WithActors() => new(Mode, Actors.Select(e => IsMember(e) ? e.Parent : e));
    private bool Lists(ExportEntry component) => Contains(component) || Contains(component.Parent);
    /// <summary>Whether the decal can land on the mesh <paramref name="component"/></summary>
    internal bool Allows(ExportEntry component) => Mode switch
    {
        "FM_None" => true,
        "FM_Affect" => Lists(component),
        "FM_Ignore" => !Lists(component),
        _ => throw new InvalidOperationException("Unknown decal receiver filter mode.")
    };
    internal void Validate(IMEPackage package)
    {
        if (Mode is not ("FM_None" or "FM_Affect" or "FM_Ignore")) throw new InvalidOperationException("Unknown decal receiver filter mode.");
        if (Actors.Any(e => e.Game != package.Game)) throw new InvalidOperationException("Decal filter actors must belong to the same game.");
    }
    internal void Write(PropertyCollection properties, IMEPackage logicalPackage, IMEPackage destination)
    {
        Validate(logicalPackage);
        // A member is written as its component, which keeps its UIndex: CollectionMemberUpgrade.Apply replaces it with the actor it makes.
        // It's in this package, which the commit has checked (DecalComponentProxy.ValidateCommit)
        properties.AddOrReplaceProp(new EnumProperty(Mode, "EFilterMode", destination.Game, "FilterMode"));
        properties.AddOrReplaceProp(new ArrayProperty<ObjectProperty>(Actors.Select(e => new ObjectProperty(
            // Another level's actors are referred to, never cloned into this level
            e.FileRef == logicalPackage ? e.UIndex : AssetPorting.ImportOf(e, destination).UIndex)), "Filter"));
    }
}

public sealed record DecalFilterModeOption(string Value, string Label);

public sealed class DecalFilterCandidate(EditableDecal decal, IEntry actor) : NotifyPropertyChangedBase
{
    public IEntry Actor { get; } = actor;
    private string description;
    private ActorProxy NewActor => decal.NewActorOf(Actor);
    public string Label => $"{NewActor?.ActorName ?? Actor.ObjectName.Instanced} — {System.IO.Path.GetFileName(Actor.FileRef.FilePath)}";
    private string Description => description ??= NewActor is { } added
        ? $"{added.Components.OfType<StaticMeshComponentProxy>().First().MeshName} — new" + (added.IsCollectionMember ? " collection mesh, becomes an actor if checked when committed" : "")
        : DecalFilterSettings.IsMember(Actor) ? $"{MeshName} — collection mesh, becomes an actor if checked when committed"
        : Actor.ClassName == "StaticMeshCollectionActor" ? "Mesh collection — applies to every mesh in this collection"
        : Actor is ImportEntry ? "Unresolved actor reference" : Actor.ClassName;
    private string MeshName => (Actor as ExportEntry)?.GetProperty<ObjectProperty>("StaticMesh")?.ResolveToEntry(Actor.FileRef)?.ObjectName.Instanced ?? "No mesh";
    private string Refusal => decal.FilterRefusal(Actor);
    public string Detail => Refusal is { } refusal ? $"{Description}. Can't be checked: {refusal}" : Description;
    public string Path => NewActor?.ActorName ?? Actor.InstancedFullPath;
    public bool IsChecked { get => decal.Settings.Filter.Contains(Actor); set => decal.SetFilterActor(Actor, value); }
    /// <summary>A checked member that can't be an actor can still be unchecked</summary>
    public bool CanChange => IsChecked || Refusal is null;
    internal bool Matches(string text) => Label.Contains(text, StringComparison.OrdinalIgnoreCase) || Path.Contains(text, StringComparison.OrdinalIgnoreCase)
        || Description.Contains(text, StringComparison.OrdinalIgnoreCase);
    internal void Refresh()
    {
        OnPropertyChanged(nameof(IsChecked));
        OnPropertyChanged(nameof(CanChange));
        OnPropertyChanged(nameof(Detail));
    }
}
