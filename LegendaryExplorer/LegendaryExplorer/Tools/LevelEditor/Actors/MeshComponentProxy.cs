using LegendaryExplorer.Tools.AssetDatabase;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using System;
using System.Collections.Generic;
using System.Linq;

//LEVertex meshes can be rendered with either the game's shaders or LEX's, see MeshRenderContext.UseGameShaders
using VertexType = LegendaryExplorer.Tools.LevelEditor.Scene3D.LEVertex;

namespace LegendaryExplorer.Tools.LevelEditor;

public abstract class MeshComponentProxy : PrimitiveComponentProxy
{
    public bool IsVolumetric;
    public abstract bool RefreshPreview(IMEPackage package, IReadOnlySet<int> updatedExports, bool force = false);
    public string MeshIFP { get; protected set; }
    protected ModelPreview<VertexType> Mesh;
    public bool HasPreviewMesh => Mesh is not null;
    internal ModelPreviewLOD<VertexType> DecalReceiverLOD => Mesh?.LODs[LOD];
    public int LOD;
    public List<IEntry> MaterialOverrides = [];

    // Created only when the component is selected for editing.
    private EditableActorLighting lighting;
    public EditableActorLighting Lighting => lighting ??= new EditableActorLighting(this, RenderContext);
    internal EditableActorLighting ExistingLighting => lighting;

    /// <summary>Transfers the connection's editable lighting model before loading the replacement mesh's rendering resources.</summary>
    protected void RestoreLighting(EditableActorLighting value)
    {
        ActorPropertyName ??= value.ActorPropertyName;
        lighting = value;
        lighting.Rebind(this);
        //(its pending edits are now in the properties it's drawn with)
        ReadHiddenGame();
    }

    /// <summary>
    /// How the mesh is part of the light environment that lights it, if it's lit by one
    /// </summary>
    private LightEnvironmentPrimitive LightEnvironmentPrimitive;
    private DynamicLightEnvironment LightEnvironment;

    /// <summary>
    /// How the level's lights light the rendered LOD directly. Null if they don't (or it couldn't be read)
    /// </summary>
    protected MeshStaticLighting StaticLighting;

    /// <summary>
    /// For diagnostics: whether a light reaches the mesh under the viewport's current rules, directly or through its light environment.
    /// Null if the level's lights don't light the mesh in this viewport (its lighting couldn't be read, or the game isn't supported)
    /// </summary>
    /// <param name="ignorePrecomputed">Preview the current scene without sampling baked lighting; the selected assignment policy still applies</param>
    public LightEligibility? GetLightEligibility(SceneLight light, bool ignorePrecomputed)
    {
        if (LightEnvironment is not null) return LightEnvironment.GetEligibility(light, LightEnvironmentPrimitive, GetBounds());
        if (StaticLighting is { UsesLightEnvironment: false }) return StaticLighting.GetEligibility(light, GetBounds(), ignorePrecomputed);
        return null;
    }

    /// <summary>
    /// For the level scan: whether the game draws the light on the mesh as a dynamic light, given what's baked on it as the view has it (pending lighting
    /// edits included), with the mesh bounded by <paramref name="bounds"/>. Null if a light environment lights it, or its lighting couldn't be read
    /// </summary>
    internal LightEligibility? GetBakedEligibility(SceneLight light, BoxSphereBounds bounds) =>
        LightEnvironment is null && StaticLighting is { UsesLightEnvironment: false } ? StaticLighting.GetEligibility(light, bounds, ignorePrecomputed: false) : null;

    public IEnumerable<string> ShadowNotes => StaticLighting?.ShadowNotes() ?? [];

    public bool HasCompatibleBakeMapping => StaticLighting?.HasCompatibleBakeMapping == true;

    /// <summary>The light-map the preview uses for the rendered LOD (LMT_None if it has none or it can't be used)</summary>
    public ELightMapType LightMapType => StaticLighting?.LightMapType ?? ELightMapType.LMT_None;

    /// <summary>Whether a bake builds static lighting for the mesh (see <see cref="MeshStaticLighting.ReceivesStaticLighting"/>)</summary>
    public bool ReceivesStaticLighting => StaticLighting?.ReceivesStaticLighting == true;

    public bool IsLitByLightEnvironment => LightEnvironment is not null;

    /// <summary>The settings of the light environment that lights the mesh, if any</summary>
    public LightEnvironmentSettings LightEnvironmentSettings => LightEnvironment?.Settings;

    /// <summary>The mesh's light environment uses lighting the viewport doesn't implement</summary>
    public bool UsesUnsupportedLightEnvironment { get; protected set; }

    /// <summary>Why, if <see cref="UsesUnsupportedLightEnvironment"/></summary>
    public string UnsupportedLightEnvironmentReason { get; protected set; }

    /// <summary>
    /// Whether the level's lights light the mesh in the viewport, directly or through its light environment
    /// </summary>
    public bool IsLitByLevelLights => LightEnvironment is not null || StaticLighting is { UsesLightEnvironment: false };

    /// <summary>
    /// The mesh's materials that can be rendered with the game's shaders
    /// </summary>
    public IEnumerable<MaterialRenderProxy> GameShaderMaterials => Mesh?.GetRenderProxies() ?? [];

    /// <summary>
    /// Whether the mesh is in the game's scene: neither it nor its actor is hidden in game
    /// </summary>
    protected bool IsInScene() => !HiddenGame && Actor is not { IsHidden: true };

    /// <summary>
    /// Whether the mesh is shown in the editor, so that it casts its dynamic shadows: neither it nor its actor's category is hidden
    /// </summary>
    protected bool IsShown() => RenderContext.IsComponentVisible(this);

    /// <summary>
    /// Whether what <paramref name="uIndex"/> is in the mesh's package has been deleted, or is pending deletion. Its ShadowParent, for one, which a deletion's
    /// commit takes it out of the group of, so that it casts its own shadow (as the preview then shows it)
    /// </summary>
    protected bool IsDeleted(int uIndex) => Export.FileRef.GetEntry(uIndex) is ExportEntry entry
        && (entry.IsTrash() || Actor?.OwningFile?.PendingDeletions.Any(d => d.Entries.Contains(entry)) == true);

    /// <summary>
    /// Adds the mesh to the light environment that lights it, so that the light environment's bounds include it, and it casts the light environment's shadow
    /// </summary>
    /// <param name="castsShadow">CastShadow and bCastDynamicShadow, including inherited values</param>
    /// <param name="staticLighting">For static meshes: its <see cref="MeshStaticLighting.LightEnvironment"/> is set to the light environment joined</param>
    /// <param name="hasBone">For skeletal meshes: whether the mesh has a named bone</param>
    protected void JoinLightEnvironment(MeshRenderContext context, DynamicLightEnvironment lightEnvironment, LightingChannels lightingChannels, bool castsShadow,
        MeshStaticLighting staticLighting = null, Func<string, bool> hasBone = null)
    {
        if (lightEnvironment is null || Mesh is null || Mesh.LODs.Count <= LOD)
        {
            return;
        }
        ModelPreviewLOD<VertexType> lod = Mesh.LODs[LOD];
        int lodIndex = LOD;
        LightEnvironmentPrimitive = new LightEnvironmentPrimitive
        {
            GetBounds = () => lod.Mesh.TransformedBounds,
            GetLocalToWorld = () => lod.Mesh.LocalToWorld,
            DrawShadowCaster = castsShadow ? (ctx, pass) => Mesh?.DrawShadowCaster(ctx, pass, lodIndex) : null,
            DrawModShadowReceiver = (ctx, pass) => Mesh?.DrawModShadowReceiver(ctx, pass, lodIndex),
            ModShadowCulling = ModulatedShadowCullingFlags.Read(Properties, skeletal: GlobalUnrealObjectInfo.IsA(Export.ClassName, "SkeletalMeshComponent", Export.Game)),
            CastShadowAsTwoSided = ShadowParticipation.Read(Properties).TwoSided,
            IsInScene = IsInScene,
            IsShown = IsShown,
            LightingChannels = lightingChannels,
            AcceptsLights = LightAssignment.AcceptsLights(Properties),
            AcceptsDynamicLights = Properties.GetProp<BoolProperty>("bAcceptsDynamicLights") is not { Value: false },
            HasStaticShadowing = staticLighting?.HasStaticShadowing ?? Properties.GetProp<BoolProperty>("bUsePrecomputedShadows") is { Value: true },
            HasShadowParent = Properties.GetProp<ObjectProperty>("ShadowParent") is { Value: not 0 } shadowParent ? () => !IsDeleted(shadowParent.Value) : () => false,
            SelfShadowOnly = Properties.GetProp<BoolProperty>("bSelfShadowOnly") is { Value: true },
            Component = Export,
            HasBone = hasBone,
        };
        //another of the light environment's primitives may have joined it first
        LightEnvironment = context.AddLightEnvironmentPrimitive(lightEnvironment, LightEnvironmentPrimitive);
        lod.LightEnvironment = LightEnvironment;
        lod.LightEnvironmentPrimitive = LightEnvironmentPrimitive;
        if (staticLighting is not null)
        {
            staticLighting.LightEnvironment = LightEnvironment;
        }
    }

    /// <summary>
    /// A preview's mesh and material overrides, in place of its pending properties' (which can't refer to another file's): see <see cref="PreviewAssets"/>.
    /// Its mesh is the one its commit wrote, once it's written (<see cref="StaticMeshComponentProxy.AcceptChosenMesh"/>)
    /// </summary>
    protected PreviewAssets PreviewAssets { get; private protected set; }

    /// <summary>The name of the mesh <paramref name="component"/>'s <paramref name="meshProperty"/> refers to, as the bake reads it (inherited too)</summary>
    internal static string SavedMeshName(ExportEntry component, string meshProperty, PackageCache cache)
    {
        var (property, package) = EffectiveLightingProperties.Reference(component, meshProperty, cache);
        return property is { Value: not 0 } ? property.ResolveToEntry(package)?.ObjectName.Instanced ?? "Unresolved mesh" : "None";
    }

    /// <summary>A preview's mesh (<see cref="PreviewAssets"/>): a draft's, or a copy's stand-in's. Null for a saved component's</summary>
    internal AssetReference PreviewMesh => PreviewAssets?.Mesh;

    protected MeshComponentProxy(MeshRenderContext context, ExportEntry componentExport, ActorProxy parent, PropertyCollection previewProperties = null,
        PreviewAssets previewAssets = null) : base(context, componentExport, parent, previewProperties)
    {
        PreviewAssets = previewAssets;
        ReadMaterialOverrides();
    }

    /// <summary>
    /// The mesh it draws: its <paramref name="meshProperty"/>, as the bake reads it. A preview's is its <see cref="PreviewAssets"/>' mesh, which may be another
    /// file's (its export, if the package doesn't have it, has none of its own); that mesh and its materials are tracked in <paramref name="dependencies"/>.
    /// Null if it has none, or it can't be found
    /// </summary>
    /// <param name="chosen">A mesh chosen in its place, drawn instead (and tracked)</param>
    private protected ExportEntry ResolveMesh(string meshProperty, PreviewMeshDependencies dependencies, AssetReference chosen = null)
    {
        var cache = RenderContext.PackageCache;
        if (chosen is not null)
        {
            var found = chosen.Find(cache);
            dependencies.Track(found);
            foreach (var material in MaterialOverrides) dependencies.Track(material);
            return EffectiveLightingProperties.Resolve(found, cache);
        }
        if (PreviewProperties is null) return EffectiveLightingProperties.ResolveReference(Export, meshProperty, cache);
        var meshReference = PreviewAssets?.Mesh?.Find(cache);
        dependencies.Track(meshReference);
        foreach (var material in MaterialOverrides) dependencies.Track(material);
        return EffectiveLightingProperties.Resolve(meshReference, cache);
    }

    protected void ReadMaterialOverrides()
    {
        MaterialOverrides.Clear();
        if (ChosenMaterials is { } chosen)
        {
            //(one another file no longer has is drawn as none is, as a preview's)
            MaterialOverrides.AddRange(chosen.Select(m => m?.Find(RenderContext.PackageCache)));
            return;
        }
        if (PreviewProperties is not null)
        {
            //a material another file no longer has is drawn as none is: with the mesh's own
            MaterialOverrides.AddRange((PreviewAssets?.Materials ?? []).Select(m => m?.Find(RenderContext.PackageCache)));
            return;
        }
        //as the bake reads them: from the nearest object in the archetype chain that sets them (an empty array overrides its archetypes' too),
        //including archetypes in other packages (prefabs in the persistent level, class defaults' subobjects), which condensed properties leave out
        var (mats, package) = EffectiveLightingProperties.Inherited<ArrayProperty<ObjectProperty>>(Export, "Materials", RenderContext.PackageCache);
        if (mats is not null)
        {
            MaterialOverrides.AddRange(mats.Select(x => x.Value != 0 ? x.ResolveToEntry(package) : null));
        }
    }

    /// <summary>The property its mesh is: StaticMesh, SkeletalMesh</summary>
    public abstract string MeshPropertyName { get; }

    /// <summary>The name of the mesh it's shown with until a commit (as the bake reads it, for a saved component)</summary>
    public virtual string MeshName => PreviewProperties is not null ? PreviewAssets?.Mesh?.Name ?? "None" : SavedMeshName(Export, MeshPropertyName, RenderContext.PackageCache);

    /// <summary>What the Mesh section calls it: the actor property it's loaded from, or for a collection member's copy, which has none, its class</summary>
    public string MeshLabel => ActorPropertyName ?? $"{MeshPropertyName}Component";

    /// <summary>Include the component when one actor has several editable meshes.</summary>
    internal string HistoryName => Actor is null ? MeshLabel
        : Actor.Components.OfType<MeshComponentProxy>().Skip(1).Any() ? $"{Actor.HistoryName} · {MeshLabel}" : Actor.HistoryName;

    /// <summary>
    /// Material overrides chosen in place of its own (by MaterialIndex; null for a slot drawn with the mesh's own), each an entry of its package or
    /// another file's material, which a commit writes as its Materials (<see cref="MeshMaterialChange.WriteMaterials"/>). Null while it has its own. A
    /// static mesh's baked lighting is kept: materials don't change the mesh's light-map coordinates
    /// </summary>
    public IReadOnlyList<AssetReference> ChosenMaterials { get; private protected set; }

    /// <summary>Whether materials are chosen, which a commit writes</summary>
    public bool HasChosenMaterials => ChosenMaterials is not null;

    /// <summary>
    /// The overrides it has until a commit writes others: its saved component's, as the bake reads them (inherited too, from archetypes in other packages
    /// as well), as its package refers to them; a draft's or a copy's stand-in's (its <see cref="PreviewAssets"/>)
    /// </summary>
    internal IReadOnlyList<AssetReference> OwnMaterials
    {
        get
        {
            if (PreviewProperties is not null) return PreviewAssets?.Materials ?? [];
            var cache = RenderContext.PackageCache;
            var (materials, package) = EffectiveLightingProperties.Inherited<ArrayProperty<ObjectProperty>>(Export, "Materials", cache);
            return materials?.Select(m => m.Value != 0 ? AssetReference.Of(m.ResolveToEntry(package), Export.FileRef, cache) : null).ToList() ?? [];
        }
    }

    /// <summary>The overrides it's drawn with until a commit: the chosen ones, or its own</summary>
    internal IReadOnlyList<AssetReference> ShownMaterialList => ChosenMaterials ?? OwnMaterials;

    //what choosing materials makes chosen: nothing, for its own (trailing slots with none are as good as none)
    private protected IReadOnlyList<AssetReference> ShownMaterials(IReadOnlyList<AssetReference> materials)
    {
        if (materials is null) return null;
        var trimmed = Trimmed(materials);
        return trimmed.SequenceEqual(Trimmed(OwnMaterials)) ? null : trimmed;
    }

    private static List<AssetReference> Trimmed(IEnumerable<AssetReference> materials)
    {
        var list = materials.ToList();
        while (list.Count > 0 && list[^1] is null) list.RemoveAt(list.Count - 1);
        return list;
    }

    /// <summary>Whether two lists of overrides are the same (null for none chosen)</summary>
    internal static bool SameMaterials(IReadOnlyList<AssetReference> a, IReadOnlyList<AssetReference> b) =>
        a is null || b is null ? a is null && b is null : a.SequenceEqual(b);

    /// <summary>
    /// The mesh's own material for each of its slots (by MaterialIndex), as drawn: null where it has none. Null if its mesh can't be read. Set by loading
    /// its mesh
    /// </summary>
    private protected IEntry[] MeshSlotMaterials;

    /// <summary>
    /// Its material slots, as its drawn mesh has them, each with its override or the mesh's own material; then any override past them up to the last that
    /// isn't none, which the game never reads (UStaticMeshComponent::GetMaterial, USkeletalMeshComponent::GetMaterial). Every override if the mesh can't
    /// be read
    /// </summary>
    public IReadOnlyList<MeshMaterialSlot> MaterialSlots => materialSlots ??= ReadMaterialSlots();

    //(made again when what they show changes: NotifyMaterialSlots)
    private IReadOnlyList<MeshMaterialSlot> materialSlots;

    private protected void NotifyMaterialSlots()
    {
        materialSlots = null;
        OnPropertyChanged(nameof(MaterialSlots));
    }

    private List<MeshMaterialSlot> ReadMaterialSlots()
    {
        var overrides = ShownMaterialList;
        var cache = RenderContext.PackageCache;
        Func<IEntry, PackageCache, string> problemOf = null;
        bool canChange = CanChangeMaterials;
        int slots = MeshSlotMaterials?.Length ?? overrides.Count;
        // Past its slots, up to the last override: trailing ones with none are as good as none (deleting one would be no change)
        int listed = overrides.Count;
        while (listed > slots && overrides[listed - 1] is null) listed--;
        var rows = new List<MeshMaterialSlot>();
        for (int i = 0; i < Math.Max(slots, listed); i++)
        {
            var material = i < overrides.Count ? overrides[i] : null;
            bool extra = i >= slots;
            if (material is not null)
            {
                string problem = extra ? null : material.Find(cache) is { } found ? (problemOf ??= MaterialProblem)(found, cache) : $"{material.Description} can't be found.";
                rows.Add(new MeshMaterialSlot(this, i, material.Name, material.Description, material, IsOverride: true, extra, canChange, problem));
            }
            else if (!extra)
            {
                var own = MeshSlotMaterials?[i];
                rows.Add(new MeshMaterialSlot(this, i, own?.ObjectName.Instanced ?? "None", own?.InstancedFullPath, OwnSlotMaterial(own), IsOverride: false,
                    IsExtra: false, canChange, null));
            }
            else rows.Add(new MeshMaterialSlot(this, i, "None", null, null, IsOverride: true, IsExtra: true, canChange, null));
        }
        return rows;
    }

    //the mesh's own material in a slot, as the component's package refers to it, or null if it can't be (it's in a package with no file)
    private AssetReference OwnSlotMaterial(IEntry own) => AssetReference.TryOf(own, Export.FileRef, RenderContext.PackageCache);

    /// <summary>
    /// For one whose materials can be chosen (<see cref="CanChooseMaterials"/>), which overrides it: why the game won't draw a material, as it is, as one of
    /// its overrides, or null, and the usage flag that's all it lacks (<see cref="MaterialUsage"/>). Decided now, for the materials checked with it
    /// </summary>
    private protected virtual Func<IEntry, PackageCache, MaterialUsage.UsageCheck> MaterialCheck => throw new NotSupportedException($"{MeshLabel}'s materials can't be chosen.");

    /// <summary>
    /// <see cref="MaterialCheck"/> of a material as its level has it once committed: one of the level's that its uncommitted materials replace is checked
    /// as what replaces it (<see cref="MaterialWorkspace.CommittedOf"/>)
    /// </summary>
    internal Func<IEntry, PackageCache, MaterialUsage.UsageCheck> CommittedMaterialCheck
    {
        get
        {
            var check = MaterialCheck;
            var file = Actor.OwningFile;
            return (material, cache) => check(file?.Materials?.CommittedOf(material, cache) ?? material, cache);
        }
    }

    /// <summary>Why the game won't draw a material as one of its overrides once committed, or null (<see cref="CommittedMaterialCheck"/>)</summary>
    internal Func<IEntry, PackageCache, string> MaterialProblem
    {
        get
        {
            var check = CommittedMaterialCheck;
            return (material, cache) => check(material, cache).Problem;
        }
    }

    /// <summary>
    /// For one whose materials can be chosen, which overrides it: what a new material for one of its slots is marked as used with, so the game draws it
    /// there (<see cref="MaterialTarget.Usage"/>)
    /// </summary>
    internal virtual string[] NewMaterialUsage => throw new NotSupportedException($"{MeshLabel}'s materials can't be chosen.");

    /// <summary>
    /// Why a commit can't write its chosen materials, or null: one chosen for a slot that the game wouldn't draw there, as what decides that can change
    /// after it's chosen (another mesh chosen or reverted, its lighting edited). An override it had already isn't its commit's to refuse
    /// </summary>
    internal string ChosenMaterialProblem
    {
        get
        {
            if (ChosenMaterials is not { } chosen) return null;
            var own = OwnMaterials;
            var cache = RenderContext.PackageCache;
            var problemOf = MaterialProblem;
            // (one that can't be found is AssetPorting's to refuse, as it copies them in)
            for (int i = 0; i < Math.Min(chosen.Count, MeshSlotMaterials?.Length ?? chosen.Count); i++)
            {
                if (chosen[i] is not { } material || i < own.Count && Equals(own[i], material)) continue;
                if (material.Find(cache) is { } found && problemOf(found, cache) is { } problem) return $"Slot {i}: {problem}";
            }
            return null;
        }
    }

    /// <summary>Whether its material overrides can be chosen (it's the mesh component of an actor whose materials the Mesh section edits)</summary>
    public virtual bool CanChooseMaterials => false;

    /// <summary>Why its materials can't be chosen, if <see cref="CanChooseMaterials"/> is false</summary>
    private protected virtual string MaterialChoiceRefusal => "Its materials can't be chosen.";

    /// <summary>Why its materials can't be chosen now, or null</summary>
    public string MaterialChangeRefusal =>
        !CanChooseMaterials ? MaterialChoiceRefusal
        : Actor.IsDisposed ? "It isn't in the scene."
        : Actor.IsReadOnly ? OpenLevelFile.ReadOnlyRefusalOf(Actor.OwningFile)
        : Actor.PendingDeletion is not null ? "It's being deleted." : null;

    /// <summary>Whether its materials can be chosen now (<see cref="MaterialChangeRefusal"/>)</summary>
    public bool CanChangeMaterials => MaterialChangeRefusal is null;

    /// <summary>
    /// What decides whether its materials (and a static mesh's mesh) can be chosen now changed: its actor's deletion (<see cref="ActorProxy.PendingDeletion"/>),
    /// or whether its file is read-only (<see cref="OpenLevelFile.IsReadOnly"/>)
    /// </summary>
    internal virtual void NotifyCanChange()
    {
        OnPropertyChanged(nameof(MaterialChangeRefusal));
        OnPropertyChanged(nameof(CanChangeMaterials));
        NotifyMaterialSlots();
    }

    /// <summary>
    /// Draws <paramref name="material"/>, an entry of its package or another file's material, in slot <paramref name="slot"/> (a MaterialIndex its mesh has)
    /// until a commit writes it. Throws why it can't, including why the game wouldn't draw it there (<see cref="MaterialProblem"/>)
    /// </summary>
    /// <returns>The undo step, or null if nothing changed</returns>
    public IUndoAction ChooseMaterial(int slot, AssetReference material)
    {
        ArgumentNullException.ThrowIfNull(material);
        RefuseSlotEdit(slot);
        var cache = RenderContext.PackageCache;
        if (material.Entry is { } entry && entry.FileRef != Export.FileRef)
            throw new InvalidOperationException($"{material.Description} is another package's entry: choose a material of its package, or another file's.");
        if (material.Find(cache) is not { } found || !found.IsA(AssetPicking.ClassOf(AssetKind.Material)))
            throw new InvalidOperationException($"{material.Description} isn't a material that can be found.");
        if (MaterialProblem(found, cache) is { } problem) throw new InvalidOperationException(problem);
        return ChangeMaterials(With(slot, material), $"Set slot {slot} of {HistoryName} to {material.Name}");
    }

    /// <summary>Draws the mesh's own material in slot <paramref name="slot"/> again, with no override</summary>
    /// <returns>The undo step, or null if it had none</returns>
    public IUndoAction ClearMaterial(int slot)
    {
        RefuseSlotEdit(slot);
        return ChangeMaterials(With(slot, null), $"Clear material override in slot {slot} of {HistoryName}");
    }

    /// <summary>Removes the override at <paramref name="slot"/>, one past the mesh's slots, which the game never reads (those after it stay past them)</summary>
    /// <returns>The undo step, or null if there's none there</returns>
    public IUndoAction DeleteExtraMaterial(int slot)
    {
        if (MaterialChangeRefusal is { } refusal) throw new InvalidOperationException(refusal);
        if (MeshSlotMaterials is null) throw new InvalidOperationException($"{MeshName} can't be read, so which overrides are past its slots isn't known.");
        if (slot < MeshSlotMaterials.Length) throw new InvalidOperationException($"Slot {slot} is one of {MeshName}'s, so it can't be deleted.");
        var list = ShownMaterialList.ToList();
        if (slot >= list.Count) return null;
        list.RemoveAt(slot);
        return ChangeMaterials(list, $"Delete material override {slot} of {HistoryName}");
    }

    /// <summary>Draws its own overrides again, discarding the chosen ones</summary>
    /// <returns>The undo step, or null if none were chosen</returns>
    public IUndoAction RevertMaterials()
    {
        if (ChosenMaterials is null) return null;
        if (MaterialChangeRefusal is { } refusal) throw new InvalidOperationException(refusal);
        return ChangeMaterials(null, $"Revert materials on {HistoryName}");
    }

    //an override can be chosen or cleared only in one of the mesh's slots
    private void RefuseSlotEdit(int slot)
    {
        if (MaterialChangeRefusal is { } refusal) throw new InvalidOperationException(refusal);
        int slots = MeshSlotMaterials?.Length ?? ShownMaterialList.Count;
        if (slot < 0 || slot >= slots) throw new InvalidOperationException($"{MeshName} has no material slot {slot}.");
    }

    //the overrides with slot's set to material (none, for the mesh's own)
    private List<AssetReference> With(int slot, AssetReference material)
    {
        var list = ShownMaterialList.ToList();
        while (list.Count <= slot) list.Add(null);
        list[slot] = material;
        return list;
    }

    private IUndoAction ChangeMaterials(IReadOnlyList<AssetReference> materials, string description)
    {
        var before = ChosenMaterials;
        if (SameMaterials(ShownMaterials(materials), before)) return null;
        ShowMaterials(materials);
        return new MeshMaterialChange.ChooseMaterialsAction(this, before, ChosenMaterials, description);
    }

    /// <summary>
    /// Draws <paramref name="materials"/> in place of its own overrides (null, or its own, draws its own), and its actor is dirty for them, or clean once it
    /// has its own. If they can't be drawn, it's drawn as it was, and why is thrown
    /// </summary>
    internal void ShowMaterials(IReadOnlyList<AssetReference> materials)
    {
        var shown = ChosenMaterials;
        ShowChoices(() => ChosenMaterials = ShownMaterials(materials), () => ChosenMaterials = shown);
    }

    /// <summary>
    /// Makes what it's drawn with until a commit what <paramref name="choose"/> chooses, and redraws it. If that can't be drawn, <paramref name="restore"/>
    /// puts back what it was drawn with, which is drawn again, and why is thrown
    /// </summary>
    private protected void ShowChoices(Action choose, Action restore)
    {
        string had = DrawnWith("its");
        choose();
        try { Redraw(); }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            // (an undo step's failure is shown and the step stays where it was, as an edit's is: both are told of it as an InvalidOperationException)
            string couldnt = $"{DrawnWith("Its")} couldn't be drawn: {failure.Message}";
            restore();
            try { Redraw(); }
            catch (Exception restoring) when (restoring is not OutOfMemoryException)
            {
                throw new InvalidOperationException($"{couldnt} Nor could {had}, which it had: {restoring.Message}", new AggregateException(failure, restoring));
            }
            throw new InvalidOperationException(couldnt, failure);
        }
        finally { NotifyChoices(); }
    }

    /// <summary>What it's drawn with, for a message (<paramref name="its"/> capitalized as the message needs)</summary>
    private protected virtual string DrawnWith(string its) => ChosenMaterials is null ? $"{its} own materials" : $"{its} chosen materials";

    /// <summary>What's chosen changed: says so to its details</summary>
    private protected virtual void NotifyChoices() => NotifyChosenMaterials();

    private void NotifyChosenMaterials()
    {
        OnPropertyChanged(nameof(ChosenMaterials));
        OnPropertyChanged(nameof(HasChosenMaterials));
        NotifyMaterialSlots();
    }

    //reloads its preview, and its actor takes on what it draws
    private void Redraw()
    {
        using var load = RenderContext.BeginLoad();
        long mark = RenderContext.MarkShaderLoads();
        try { RefreshPreviewJoiningScene(Export.FileRef, new HashSet<int>(), force: true); }
        finally
        {
            UpdateLocalToWorld();
            Actor?.OnMeshChosen();
            Actor?.Editor?.OnMeshChosen(this);
        }
        // Its materials' game shaders and its light shaders now, before another frame is drawn, rather than in the window's next preparation batch, until
        // which it would be drawn with LEX's shader (they're mostly in the caches: the materials it was drawn with are its level's). Only for how it's drawn:
        // what fails is drawn with LEX's shader, as a batch's failures are
        try { RenderContext.LoadGameShadersNow(mark); }
        catch (Exception error) when (error is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine($"Could not load {MeshLabel}'s game shaders: {error}"); }
    }

    /// <summary>For a commit: puts <paramref name="materials"/> (the chosen ones' copies, <see cref="AssetPorting"/>) in their place, without redrawing</summary>
    internal void UseCopiedMaterials(IReadOnlyList<AssetReference> materials)
    {
        ChosenMaterials = materials;
        materialSlots = null;
    }

    /// <summary>
    /// Once a commit has written the chosen materials: they're its own. A preview's own are the ones written until its view is made again from its export
    /// </summary>
    internal void AcceptChosenMaterials()
    {
        if (ChosenMaterials is null) return;
        if (PreviewProperties is not null) PreviewAssets = (PreviewAssets ?? new PreviewAssets(null, [])) with { Materials = ChosenMaterials };
        ChosenMaterials = null;
        NotifyChosenMaterials();
    }

    public override BoxSphereBounds GetBounds()
    {
        if (Mesh is null or { LODs.Count: 0 })
        {
            return base.GetBounds();
        }
        return Mesh.LODs[LOD].Mesh.TransformedBounds;
    }

    protected void ReleaseMesh()
    {
        if (LightEnvironmentPrimitive is not null)
        {
            RenderContext.RemoveLightEnvironmentPrimitive(LightEnvironment, LightEnvironmentPrimitive);
            LightEnvironmentPrimitive = null;
        }
        LightEnvironment = null;
        UsesUnsupportedLightEnvironment = false;
        UnsupportedLightEnvironmentReason = null;
        StaticLighting = null;
        Mesh?.Dispose();
        Mesh = null;
    }

    // Retained undo views keep their GPU resources, but detached meshes must leave lighting and visibility-trace registries just as they leave the
    // draw list. Undo registers the same resources. Loading a mesh registers it, as a mesh in the scene must be, so a mesh loaded while its actor is
    // out of the scene leaves them again (ActorProxy.LeaveSceneIfOutOfIt)
    private bool sceneResourcesAttached = true;

    /// <summary>
    /// <see cref="RefreshPreview"/>, noting that reloading joins the scene's lighting (even part way, if it fails), whether or not the mesh is in the
    /// scene: a view kept for undo is refreshed too, so that undo doesn't bring back released resources
    /// </summary>
    internal bool RefreshPreviewJoiningScene(IMEPackage package, IReadOnlySet<int> updatedExports, bool force)
    {
        try
        {
            if (!RefreshPreview(package, updatedExports, force)) return false;
        }
        catch
        {
            //(leaving what it didn't join is harmless)
            sceneResourcesAttached = true;
            throw;
        }
        sceneResourcesAttached = true;
        return true;
    }
    internal void SetSceneMembership(bool attached)
    {
        if (sceneResourcesAttached == attached) return;
        if (StaticLighting is not null)
        {
            if (attached) RenderContext.RegisterStaticLighting(StaticLighting);
            else RenderContext.UnregisterStaticLighting(StaticLighting);
        }
        if (LightEnvironmentPrimitive is not null)
        {
            if (attached)
            {
                LightEnvironment = RenderContext.AddLightEnvironmentPrimitive(LightEnvironment, LightEnvironmentPrimitive);
                if (StaticLighting is not null) StaticLighting.LightEnvironment = LightEnvironment;
                if (Mesh is not null && Mesh.LODs.Count > LOD) Mesh.LODs[LOD].LightEnvironment = LightEnvironment;
            }
            else RenderContext.RemoveLightEnvironmentPrimitive(LightEnvironment, LightEnvironmentPrimitive);
        }
        RenderContext.InvalidateLevelGeometry();
        sceneResourcesAttached = attached;
    }

    protected override void Dispose(bool disposing)
    {
        ReleaseMesh();
        base.Dispose(disposing);
    }
}
