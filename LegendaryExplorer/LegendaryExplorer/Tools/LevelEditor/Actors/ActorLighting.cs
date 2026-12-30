using System;
using System.Collections.Generic;
using System.Linq;
using LegendaryExplorer.Misc;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>A primitive's editable settings: its lighting, and whether it's hidden in game (HiddenGame), which the same commits and undo steps write</summary>
public readonly record struct ActorLightingSettings(int? LightEnvironment, uint Channels, bool AcceptsLights,
    bool AcceptsDynamicLights, bool CastShadow, bool CastDynamicShadow, bool UsePrecomputedShadows, bool HiddenGame);

public sealed record LightEnvironmentOption(int? UIndex, string Name, bool IsSelectable = true);

public sealed class ActorLightingChannel : NotifyPropertyChangedBase
{
    private readonly EditableActorLighting Owner;
    internal int Bit { get; }
    public string Name { get; }

    internal ActorLightingChannel(EditableActorLighting owner, string name, int bit) => (Owner, Name, Bit) = (owner, name, bit);
    public bool IsChecked
    {
        get => (Owner.Settings.Channels & 1u << Bit) != 0;
        set => Owner.Apply(Owner.Settings with { Channels = value ? Owner.Settings.Channels | 1u << Bit : Owner.Settings.Channels & ~(1u << Bit) });
    }
    internal void Refresh() => OnPropertyChanged(nameof(IsChecked));
}

/// <summary>Pending primitive lighting and HiddenGame edits. The package is only changed by Commit; mesh reloads overlay these edits.</summary>
public sealed class EditableActorLighting : NotifyPropertyChangedBase
{
    internal MeshComponentProxy Mesh { get; private set; }
    private readonly MeshRenderContext Context;
    private ActorLightingSettings settings, cleanSettings;
    private readonly PropertyCollection ChannelFields;
    private PropertyCollection SavedProperties;
    public ExportEntry Component => Mesh.Export;
    /// <summary>
    /// The component whose saved values, baked lighting and actor's light environments its settings are of: its own, or for a copy's stand-in, the saved
    /// one it's drawn from (<see cref="PrimitiveComponentProxy.CopiedFrom"/>)
    /// </summary>
    private ExportEntry SavedComponent => Mesh.CopiedFrom ?? Component;
    //(a copy's stand-in has no name of its own)
    public string ComponentName => SavedComponent == Component ? $"{Component.ObjectName.Instanced} (#{Component.UIndex})"
        : $"copy of {SavedComponent.ObjectName.Instanced} (#{SavedComponent.UIndex})";
    public string ActorPropertyName => Mesh.ActorPropertyName ?? "Mesh component";
    /// <summary>Its mesh's, as it's shown until a commit (<see cref="MeshComponentProxy.MeshName"/>)</summary>
    public string MeshName => Mesh.MeshName;
    internal void NotifyMeshName() => OnPropertyChanged(nameof(MeshName));
    public bool IsReadOnly => Mesh.Actor is null || Mesh.Actor.IsReadOnly;
    internal void NotifyReadOnlyChanged()
    {
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(CanCreateEnvironment));
        OnPropertyChanged(nameof(CanEditEnvironment));
    }
    internal bool IsOrphaned => Mesh.Actor is null || Mesh.Actor.IsDisposed;
    internal ActorId? OwnerId => Mesh.Actor?.Id;
    public ActorLightingSettings Settings => settings;
    public bool HasChanges => settings != cleanSettings;
    public IReadOnlyList<ActorLightingChannel> Channels { get; }
    public IReadOnlyList<LightEnvironmentOption> Environments { get; private set; }

    internal ExportEntry EnvironmentOwner => SavedComponent.Parent is ExportEntry owner && owner.IsA("Actor") ? owner : null;
    //(a copy's stand-in's owner is its source, whose light environments aren't its to make or edit)
    public bool CanCreateEnvironment => !IsReadOnly && !IsOrphaned && !Mesh.IsStandIn && EffectiveLightingProperties.IsPlacedActor(EnvironmentOwner);
    public bool CanEditEnvironment => !IsReadOnly && !IsOrphaned && EditableEnvironment is not null;

    internal ExportEntry EditableEnvironment
    {
        get
        {
            if (Mesh.IsStandIn || !CanAssignEnvironment(settings.LightEnvironment)) return null;
            var effective = SavedProperties.DeepClone();
            foreach (var property in GetChangedProperties()) effective.AddOrReplaceProp(property);
            EffectiveLightingProperties.UsesLightEnvironment(Component, effective, EnvironmentOwner, Context.PackageCache, out var environment);
            // Never edit an inherited template or a dependency package through the actor inspector.
            return EnvironmentOwner is { } owner && environment?.FileRef == Component.FileRef && environment.Parent == owner
                && environment.IsA("LightEnvironmentComponent") ? environment : null;
        }
    }

    internal ExportEntry CreateEnvironment(bool bio)
    {
        if (!CanCreateEnvironment) return null;
        var environment = ActorLightEnvironment.Create(EnvironmentOwner, bio, Context.PackageCache);
        RefreshEnvironments();
        Apply(settings with { LightEnvironment = environment.UIndex });
        return environment;
    }

    internal EditableActorLighting(MeshComponentProxy mesh, MeshRenderContext context)
    {
        Mesh = mesh;
        Context = context;
        SavedProperties = ReadSaved(mesh.Properties);
        settings = cleanSettings = Read(SavedProperties);
        try
        {
            ChannelFields = GlobalUnrealObjectInfo.getDefaultStructValue(Component.Game, "LightingChannelContainer", true, Component.FileRef);
        }
        catch { /* An unavailable struct definition leaves only the known serialized channels editable. */ }
        ChannelFields ??= mesh.Properties.GetProp<StructProperty>("LightingChannels")?.Properties.DeepClone();
        Channels = LightingChannels.Names.Select((name, bit) => (name, bit))
            .Where(channel => ChannelFields?.Any(field => field.Name.Instanced == channel.name) == true)
            .Select(channel => new ActorLightingChannel(this, channel.name, channel.bit)).ToArray();
        RefreshEnvironments();
    }

    /// <summary>Keeps the inspector and undo actions attached when a spline connection replaces its mesh preview.</summary>
    internal void Rebind(MeshComponentProxy mesh)
    {
        Mesh = mesh;
        ReloadAndApply(mesh.Properties);
    }

    //its saved values: those it's drawn with, or a copy's stand-in's saved component's (it's drawn with them, but without its references)
    private PropertyCollection ReadSaved(PropertyCollection drawn) =>
        SavedComponent == Component ? drawn.DeepClone() : EffectiveLightingProperties.ReadPrimitive(SavedComponent, Context.PackageCache);

    private ActorLightingSettings Read(PropertyCollection props)
    {
        bool usesEnvironment = Context.ResolveLightEnvironment(SavedComponent, props, SavedComponent == Component ? Mesh.Actor?.Export : EnvironmentOwner, out _);
        bool precomputed = props.GetProp<BoolProperty>("bUsePrecomputedShadows")?.Value ?? HasBakedLighting();
        return new ActorLightingSettings(props.GetProp<ObjectProperty>("LightEnvironment")?.Value,
            LightingChannels.FromProperty(props.GetProp<StructProperty>("LightingChannels"), default, false,
                Mesh is StaticMeshComponentProxy && !usesEnvironment ? LightingChannels.StaticPrimitiveDefault : LightingChannels.DynamicPrimitiveDefault).Channels,
            LightAssignment.AcceptsLights(props),
            props.GetProp<BoolProperty>("bAcceptsDynamicLights") is not { Value: false },
            props.GetProp<BoolProperty>("CastShadow") is not { Value: false },
            props.GetProp<BoolProperty>("bCastDynamicShadow") is not { Value: false }, precomputed,
            props.GetProp<BoolProperty>("HiddenGame") is { Value: true });
    }

    private bool HasBakedLighting()
    {
        if (Mesh is not StaticMeshComponentProxy) return false;
        if (SavedComponent.Parent?.ClassName == "StaticMeshCollectionActor") return true;
        try
        {
            return SavedComponent.GetBinaryData<StaticMeshComponent>().LODData.Any(lod =>
                lod.LightMap is { LightMapType: not ELightMapType.LMT_None } || lod.ShadowMaps.Length > 0 || lod.ShadowVertexBuffers.Length > 0);
        }
        catch { return false; }
    }

    internal void RefreshEnvironments()
    {
        var options = new List<LightEnvironmentOption>();
        if (cleanSettings.LightEnvironment is null || settings.LightEnvironment is null)
            options.Add(new(null, "Inherited (archetype / class lighting)"));
        options.Add(new(0, "None (direct lighting)"));
        var owners = GetEnvironmentOwners();
        //(its settings' package: CanAssignEnvironment)
        var package = SavedComponent.FileRef;
        foreach (IEntry entry in package.Exports.Cast<IEntry>().Concat(package.Imports))
        {
            if (InAnotherPackage ? IsSourcesOwnEnvironment(entry) : IsOwnedEnvironment(entry, owners))
                options.Add(new(entry.UIndex, $"#{entry.UIndex} {entry.InstancedFullPath}"));
        }
        if (settings.LightEnvironment is { } current && options.All(option => option.UIndex != current))
            options.Add(new(current, $"Invalid ownership or unresolved: #{current} {package.GetEntry(current)?.InstancedFullPath}", false));
        Environments = options;
        OnPropertyChanged(nameof(Environments));
        OnPropertyChanged(nameof(Environment));
        OnPropertyChanged(nameof(CanEditEnvironment));
    }

    public LightEnvironmentOption Environment
    {
        get => Environments.FirstOrDefault(option => option.UIndex == settings.LightEnvironment);
        set
        {
            if (value is { IsSelectable: true } && CanAssignEnvironment(value.UIndex))
                Apply(settings with { LightEnvironment = value.UIndex });
        }
    }

    // Only this actor's subobjects and those of its archetype chain are valid assignments.
    // Resolve imports for identity checks, but keep all selectable indices in the mesh's package.
    private HashSet<ExportEntry> GetEnvironmentOwners()
    {
        var owners = new HashSet<ExportEntry>();
        var owner = EnvironmentOwner;
        while (owner is not null && owners.Add(owner))
        {
            try
            {
                owner = EffectiveLightingProperties.Resolve(owner.Archetype, Context.PackageCache)
                    ?? EffectiveLightingProperties.ClassDefault(owner, Context.PackageCache);
            }
            catch { break; } // An unavailable archetype does not make unrelated components valid.
        }
        return owners;
    }

    private bool IsOwnedEnvironment(IEntry entry, HashSet<ExportEntry> owners)
    {
        if (entry is null || !entry.IsA("LightEnvironmentComponent")) return false;
        try
        {
            var environment = EffectiveLightingProperties.Resolve(entry, Context.PackageCache);
            return environment is { IsDefaultObject: false, Parent: ExportEntry owner } && owners.Contains(owner);
        }
        catch { return false; } // An unresolved import cannot be offered as an assignment.
    }

    //(an index of its saved component's package, which a copy's stand-in in the same package shares)
    private bool CanAssignEnvironment(int? index) => index is null ? cleanSettings.LightEnvironment is null
        : index == 0 || (InAnotherPackage ? IsSourcesOwnEnvironment(SavedComponent.FileRef.GetEntry(index.Value))
            : IsOwnedEnvironment(Component.FileRef.GetEntry(index.Value), GetEnvironmentOwners()));

    /// <summary>
    /// Whether it's a copy's stand-in in another package than its saved component (a paste into another level). Its settings are of its saved component,
    /// whose package's indexes they are, and it can be assigned only its source actor's own environments, which its commit copies with it (its archetype's
    /// are its source's package's). A collection member's copy is made of its component alone, so it has none
    /// </summary>
    private bool InAnotherPackage => SavedComponent.FileRef != Component.FileRef;

    //(what its copy is made of: the source actor, and everything under it, or a member's component alone)
    private bool IsSourcesOwnEnvironment(IEntry entry) => entry is ExportEntry { IsDefaultObject: false } environment && Mesh.Actor?.CloneSource is { } copied
        && copied != SavedComponent && environment.Parent == copied && environment.IsA("LightEnvironmentComponent");

    /// <summary>For a copy's mesh: whether its source's pending light environment assignment couldn't be given to it (<see cref="Seed"/>), and so isn't</summary>
    internal bool DroppedEnvironment { get; private set; }
    public bool AcceptsLights { get => settings.AcceptsLights; set => Apply(settings with { AcceptsLights = value }); }
    public bool AcceptsDynamicLights { get => settings.AcceptsDynamicLights; set => Apply(settings with { AcceptsDynamicLights = value }); }
    public bool CastShadow { get => settings.CastShadow; set => Apply(settings with { CastShadow = value }); }
    public bool CastDynamicShadow { get => settings.CastDynamicShadow; set => Apply(settings with { CastDynamicShadow = value }); }
    public bool UsePrecomputedShadows { get => settings.UsePrecomputedShadows; set => Apply(settings with { UsePrecomputedShadows = value }); }
    public bool HiddenGame { get => settings.HiddenGame; set => Apply(settings with { HiddenGame = value }); }

    public void Apply(ActorLightingSettings value)
    {
        if (IsReadOnly || IsOrphaned || value == settings) return;
        // Undo may restore the original reference, even when the file already contained an invalid assignment.
        if (value.LightEnvironment != settings.LightEnvironment && value.LightEnvironment != cleanSettings.LightEnvironment
            && !CanAssignEnvironment(value.LightEnvironment)) return;
        var before = settings;
        settings = value;
        // Resolve runtime defaults before recording history, so environment changes and undo agree with the preview.
        settings = Read(Effective());
        if (settings == before) return;
        NotifySettings();
        Mesh.Actor.OnActorLightingEdited(Mesh, before, settings);
    }

    private void NotifySettings()
    {
        OnPropertyChanged(string.Empty);
        foreach (var channel in Channels) channel.Refresh();
    }

    public List<Property> GetChangedProperties()
    {
        var result = new List<Property>();
        var s = settings;
        var c = cleanSettings;
        if (s.LightEnvironment != c.LightEnvironment && s.LightEnvironment is { } environment)
            result.Add(new ObjectProperty(environment, "LightEnvironment"));
        if (s.Channels != c.Channels)
        {
            var fields = ChannelFields.DeepClone();
            fields.AddOrReplaceProp(new BoolProperty(true, "bInitialized"));
            foreach (var channel in Channels)
                //a channel such as Unnamed_1 is the name Unnamed with a number, as the struct's field is: from the string itself it'd be another name,
                //added alongside the field rather than replacing it
                fields.AddOrReplaceProp(new BoolProperty((s.Channels & 1u << channel.Bit) != 0, NameReference.FromInstancedString(channel.Name)));
            result.Add(new StructProperty("LightingChannelContainer", fields, "LightingChannels",
                GlobalUnrealObjectInfo.IsImmutable("LightingChannelContainer", Component.Game)));
        }
        if (s.AcceptsLights != c.AcceptsLights) result.Add(new BoolProperty(s.AcceptsLights, "bAcceptsLights"));
        if (s.AcceptsDynamicLights != c.AcceptsDynamicLights) result.Add(new BoolProperty(s.AcceptsDynamicLights, "bAcceptsDynamicLights"));
        if (s.CastShadow != c.CastShadow) result.Add(new BoolProperty(s.CastShadow, "CastShadow"));
        if (s.CastDynamicShadow != c.CastDynamicShadow) result.Add(new BoolProperty(s.CastDynamicShadow, "bCastDynamicShadow"));
        if (s.UsePrecomputedShadows != c.UsePrecomputedShadows) result.Add(new BoolProperty(s.UsePrecomputedShadows, "bUsePrecomputedShadows"));
        if (s.HiddenGame != c.HiddenGame) result.Add(new BoolProperty(s.HiddenGame, "HiddenGame"));
        return result;
    }

    /// <summary>Reread external edits, keeping only fields with pending local edits.</summary>
    internal void ReloadAndApply(PropertyCollection properties)
    {
        var pending = GetChangedProperties();
        SavedProperties = ReadSaved(properties);
        cleanSettings = Read(SavedProperties);
        var effective = SavedProperties.DeepClone();
        foreach (var property in pending)
        {
            effective.AddOrReplaceProp(property);
            // A copy's stand-in isn't drawn in a light environment: one it could be assigned is its source's (or its archetype's), which it would share.
            // Nor, until its commit, do LevelScan and BakeInputs see the assignment, as they read what it's drawn with
            if (SavedComponent == Component || property is not ObjectProperty { Name.Name: "LightEnvironment", Value: not 0 }) properties.AddOrReplaceProp(property);
        }
        settings = Read(effective);
        RefreshEnvironments();
        NotifySettings();
        Mesh.Actor?.RefreshLightingDirty();
    }

    /// <summary>
    /// For a copy's mesh: takes on the settings <paramref name="source"/>, its source's mesh, is shown with, so that it starts as its source is shown. Their
    /// saved values are the same (a saved actor's component's, or a recipe's), so its source's pending edits are pending on it
    /// </summary>
    internal void Seed(EditableActorLighting source)
    {
        if (source.cleanSettings != cleanSettings)
            throw new InvalidOperationException($"{ActorPropertyName}'s lighting can't be copied: its saved values aren't its source's.");
        settings = source.settings;
        // In another package, an assignment it can't be given (its source's archetype's environment) stays as saved
        DroppedEnvironment = settings.LightEnvironment != cleanSettings.LightEnvironment && !CanAssignEnvironment(settings.LightEnvironment);
        if (DroppedEnvironment) settings = settings with { LightEnvironment = cleanSettings.LightEnvironment };
        settings = Read(Effective());
        RefreshEnvironments();
        NotifySettings();
    }

    //its saved values with its pending edits
    private PropertyCollection Effective()
    {
        var effective = SavedProperties.DeepClone();
        foreach (var property in GetChangedProperties()) effective.AddOrReplaceProp(property);
        return effective;
    }

    /// <summary>Writes and accepts the pending edits</summary>
    public void Commit()
    {
        Write();
        MarkClean();
    }

    /// <summary>
    /// Writes the pending edits to <paramref name="component"/> (by default the mesh's own), leaving them pending until <see cref="MarkClean"/>,
    /// so an abandoned commit leaves them as they were. A spline connection's new mesh is written to the export the commit creates for it, and a copy's
    /// stand-in to its copy of its source's component
    /// </summary>
    /// <param name="copies">For a copy's stand-in: the UIndexes of its copy's objects, by those of its source's they're copies of. An assignment of one of its
    /// source's light environments is of its copy of it, which is registered in its actor's Components</param>
    internal void Write(ExportEntry component = null, IReadOnlyDictionary<int, int> copies = null)
    {
        component ??= Component;
        var changed = GetChangedProperties();
        if (changed.Count is 0) return;
        bool reassigned = settings.LightEnvironment != cleanSettings.LightEnvironment;
        if (reassigned && settings.LightEnvironment is { } assigned && copies is not null && copies.TryGetValue(assigned, out int copy))
        {
            ActorLightEnvironment.Register((ExportEntry)component.Parent, component.FileRef.GetUExport(copy));
            changed = [.. changed.Select(p => p is ObjectProperty { Name.Name: "LightEnvironment" } ? new ObjectProperty(copy, "LightEnvironment") : p)];
        }
        // (an index of another package: one its copy didn't take along can't be written)
        else if (reassigned && InAnotherPackage && settings.LightEnvironment is > 0)
            throw new InvalidOperationException($"{ComponentName}'s light environment #{settings.LightEnvironment} isn't one its copy has.");
        else if (reassigned && !CanAssignEnvironment(settings.LightEnvironment))
            throw new InvalidOperationException("The light environment must belong to this actor or its archetype.");
        else if (reassigned && settings.LightEnvironment is > 0
            && EnvironmentOwner is { } owner && component.FileRef.TryGetUExport(settings.LightEnvironment.Value, out var environment)
            && environment.Parent == owner && environment.IsA("LightEnvironmentComponent"))
        {
            ActorLightEnvironment.Register(owner, environment);
            //the actor writes its own properties too (a commit may do it after this), so it must not write its older Components back
            Mesh.Actor?.OnComponentsWritten(owner);
        }
        var props = component.GetProperties();
        foreach (var property in changed) props.AddOrReplaceProp(property);
        component.WriteProperties(props);
    }

    /// <summary>Accepts the written edits as the saved settings</summary>
    internal void MarkClean()
    {
        //a stand-in's are only its values: what was written was them with its edits
        SavedProperties = Mesh.IsStandIn ? Effective() : EffectiveLightingProperties.ReadPrimitive(Component, Context.PackageCache);
        cleanSettings = settings;
        RefreshEnvironments();
        NotifySettings();
    }
}

/// <summary>Creates actor-owned components; registration is deferred until the assignment is committed.</summary>
internal static class ActorLightEnvironment
{
    internal static ExportEntry Create(ExportEntry owner, bool bio, PackageCache cache = null)
    {
        if (!EffectiveLightingProperties.IsPlacedActor(owner) || !owner.IsA("Actor"))
            throw new ArgumentException("A light environment must belong to a placed actor.", nameof(owner));
        string className = bio ? "BioDynamicLightEnvironmentComponent" : "DynamicLightEnvironmentComponent";
        var environment = owner.FileRef.CreateExport(className, className, owner, prePropBinary: new byte[8], cache: cache);
        environment.WriteProperties(new PropertyCollection { new BoolProperty(true, "bEnabled") });
        return environment;
    }

    internal static void Register(ExportEntry owner, ExportEntry environment)
    {
        var properties = owner.GetProperties();
        var components = properties.GetProp<ArrayProperty<ObjectProperty>>("Components") ?? new ArrayProperty<ObjectProperty>("Components");
        if (components.Any(component => component.Value == environment.UIndex)) return;
        components.Add(new ObjectProperty(environment));
        properties.AddOrReplaceProp(components);
        owner.WriteProperties(properties);
    }
}

public sealed class ActorLightingAction(EditableActorLighting lighting, ActorLightingSettings before, ActorLightingSettings after) : IUndoAction
{
    public string Description { get; } = Describe(lighting, before, after);

    private static string Describe(EditableActorLighting lighting, ActorLightingSettings before, ActorLightingSettings after)
    {
        string target = lighting.Mesh.Actor is null ? lighting.ComponentName : lighting.Mesh.HistoryName;

        // Assigning an environment can also change the effective defaults for other fields.
        if (before.LightEnvironment != after.LightEnvironment) return $"Change light environment on {target}";
        if (before.Channels != after.Channels)
        {
            uint changed = before.Channels ^ after.Channels;
            var channel = lighting.Channels.FirstOrDefault(c => changed == 1u << c.Bit);
            return channel is null ? $"Edit lighting channels on {target}"
                : $"{((after.Channels & changed) != 0 ? "Enable" : "Disable")} {channel.Name} lighting channel on {target}";
        }
        if (before.AcceptsLights != after.AcceptsLights) return Toggle("Accept lights", after.AcceptsLights);
        if (before.AcceptsDynamicLights != after.AcceptsDynamicLights) return Toggle("Accept dynamic lights", after.AcceptsDynamicLights);
        if (before.CastShadow != after.CastShadow) return Toggle("Cast shadows", after.CastShadow);
        if (before.CastDynamicShadow != after.CastDynamicShadow) return Toggle("Cast dynamic shadows", after.CastDynamicShadow);
        if (before.UsePrecomputedShadows != after.UsePrecomputedShadows) return Toggle("Use precomputed shadows", after.UsePrecomputedShadows);
        if (before.HiddenGame != after.HiddenGame) return Toggle("Hidden in game", after.HiddenGame);
        return $"Edit lighting on {target}";

        string Toggle(string setting, bool enabled) => $"{(enabled ? "Check" : "Uncheck")} “{setting}” on {target}";
    }

    public IEnumerable<AssetReference> Assets => [];
    public bool IsOrphaned => lighting.IsOrphaned;
    //a model with no actor isn't known to be independent of anything
    public IReadOnlyCollection<ActorId> Subjects => lighting.OwnerId is { } owner ? [owner] : null;
    public void Undo() => lighting.Apply(before);
    public void Redo() => lighting.Apply(after);
}
