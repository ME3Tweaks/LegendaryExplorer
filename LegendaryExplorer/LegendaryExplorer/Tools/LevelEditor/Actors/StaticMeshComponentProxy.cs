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
using System.Numerics;

//LEVertex meshes can be rendered with either the game's shaders or LEX's, see MeshRenderContext.UseGameShaders
using VertexType = LegendaryExplorer.Tools.LevelEditor.Scene3D.LEVertex;

namespace LegendaryExplorer.Tools.LevelEditor;

public class StaticMeshComponentProxy : MeshComponentProxy
{
    private Mesh<WorldVertex> CollisionMesh;
    private PreviewMeshDependencies Dependencies;
    private readonly ExportEntry bakedLighting;

    /// <param name="previewProperties">For a preview (a draft's, or a pending edit's): its values, which its export doesn't have. Its mesh and materials
    /// are <paramref name="previewAssets"/></param>
    /// <param name="bakedLighting">For a preview: the saved component whose baked lighting it's drawn with (its own export, or for a copy in its source's
    /// level, its source's component). Without one, a preview has none</param>
    public StaticMeshComponentProxy(MeshRenderContext context, ExportEntry componentExport, ActorProxy parent, PropertyCollection previewProperties = null,
        ExportEntry bakedLighting = null, EditableActorLighting lighting = null, PreviewAssets previewAssets = null, bool loadPreview = true)
        : base(context, componentExport, parent, previewProperties, previewAssets)
    {
        this.bakedLighting = bakedLighting;
        if (lighting is not null) RestoreLighting(lighting);
        if (loadPreview) LoadMesh();
    }

    /// <summary>The mesh it draws, as it's shown (a preview's <see cref="PreviewAssets"/> mesh). Null if it has none, or it can't be found</summary>
    internal ExportEntry StaticMeshExport { get; private set; }

    /// <summary>
    /// The mesh chosen in place of its own (Choose mesh: <see cref="ChooseMesh"/>), an entry of its package or another file's, which a commit writes
    /// (<see cref="StaticMeshChange"/>). Null while it has its own. It's drawn without baked lighting, which the commit drops. Its material overrides are
    /// kept, as UE3's SetStaticMesh keeps them
    /// </summary>
    public AssetReference ChosenMesh { get; private set; }

    /// <summary>
    /// The mesh it has until a commit writes another: its saved component's, as its package refers to it; a draft's (its <see cref="PreviewAssets"/>), or
    /// for a copy's stand-in, its source's component's
    /// </summary>
    internal AssetReference OwnMesh
    {
        get
        {
            if (PreviewProperties is not null) return PreviewAssets?.Mesh;
            var (mesh, package) = EffectiveLightingProperties.Reference(Export, "StaticMesh", RenderContext.PackageCache);
            return AssetReference.Of(mesh?.ResolveToEntry(package), Export.FileRef, RenderContext.PackageCache);
        }
    }

    /// <summary>Whether a mesh is chosen, which a commit writes</summary>
    public bool HasChosenMesh => ChosenMesh is not null;

    /// <summary>
    /// What its commit does with a chosen mesh, or null if none is: it drops the baked lighting the mesh is drawn with in the level (its own, or for a copy in
    /// its source's level, its source's, which its commit copies), and its painted vertex colors. A new mesh, or a copy in another level, has neither.
    /// Worked out when a mesh is chosen
    /// </summary>
    public string ChosenMeshNote { get; private set; }

    private string NoteFor(AssetReference chosen) => chosen is null ? null
        : BakedLightingOf() is { } baked && StaticMeshChange.HasBakedLighting(baked)
            ? "Uncommitted. Committing drops this mesh's baked lighting and painted vertex colors: rebake its level."
            : "Uncommitted.";

    //the component whose baked lighting it's drawn with in its level, if any
    private ExportEntry BakedLightingOf() => CopiedFrom is { } source ? (source.FileRef == Export.FileRef ? source : null) : IsStandIn ? null : Export;

    /// <summary>Whether its mesh can be chosen now (<see cref="MeshChangeRefusal"/>), which Choose mesh is enabled by</summary>
    public bool CanChangeMesh => MeshChangeRefusal is null;

    private void NotifyChosenMesh()
    {
        NotifyMeshChoice();
        //its slots are the mesh's, and whether it keeps baked lighting decides what can be drawn in them
        NotifyMaterialSlots();
    }

    //(its slots are made again once, by whoever calls this)
    private void NotifyMeshChoice()
    {
        ChosenMeshNote = NoteFor(ChosenMesh);
        OnPropertyChanged(nameof(ChosenMesh));
        OnPropertyChanged(nameof(HasChosenMesh));
        OnPropertyChanged(nameof(ChosenMeshNote));
        OnPropertyChanged(nameof(MeshName));
        ExistingLighting?.NotifyMeshName();
    }

    private protected override void NotifyChoices()
    {
        NotifyMeshChoice();
        base.NotifyChoices();
    }

    internal override void NotifyCanChange()
    {
        OnPropertyChanged(nameof(MeshChangeRefusal));
        OnPropertyChanged(nameof(CanChangeMesh));
        base.NotifyCanChange();
    }

    public override string MeshPropertyName => "StaticMesh";

    /// <summary>The name of the mesh it's shown with until a commit: the chosen one, or its own (as the bake reads it, for a saved component)</summary>
    public override string MeshName => ChosenMesh?.Name ?? base.MeshName;

    /// <summary>
    /// Whether its mesh can be chosen: it's the StaticMeshComponent of a static mesh actor or an InterpActor, a static mesh collection's member, or a copy's
    /// stand-in drawn from one of those. Other DynamicSMActors (KActors and other physics actors) aren't offered, as their mesh is also their rigid body
    /// </summary>
    public bool CanChooseMesh => canChooseMesh ??= this is not SplineMeshComponentProxy && Actor switch
    {
        MeshActorProxy mesh => mesh.StaticMeshComponent == this && IsMeshChangeClass(mesh.ClassName),
        StaticMeshComponentActorProxy => true,
        // A member's copy is drawn from the member itself; an actor's, from the component its StaticMeshComponent is
        ActorCloneProxy clone => clone.DrawnFrom(this) is { } component && clone.CloneSource is { } saved && (component == saved
            || IsMeshChangeClass(saved.ClassName)
            && saved.GetProperty<ObjectProperty>(nameof(MeshActorProxy.StaticMeshComponent))?.ResolveToEntry(saved.FileRef) == component),
        _ => false
    };

    private bool? canChooseMesh;

    private bool IsMeshChangeClass(string className) => GlobalUnrealObjectInfo.IsA(className, "StaticMeshActor", Export.Game)
        || GlobalUnrealObjectInfo.IsA(className, "InterpActor", Export.Game);

    /// <summary>Why its mesh can't be chosen now, or null</summary>
    public string MeshChangeRefusal =>
        !CanChooseMesh ? "Only a static mesh actor's, an InterpActor's or a static mesh collection member's mesh can be chosen."
        : Actor.IsDisposed ? "It isn't in the scene."
        : Actor.IsReadOnly ? OpenLevelFile.ReadOnlyRefusalOf(Actor.OwningFile)
        : Actor.PendingDeletion is not null ? "It's being deleted." : null;

    /// <summary>
    /// Draws <paramref name="mesh"/>, an entry of its package or another file's static mesh, in place of its own, until a commit writes it; or with its own
    /// again. Throws why it can't
    /// </summary>
    /// <returns>The undo step, or null if nothing changed</returns>
    public IUndoAction ChooseMesh(AssetReference mesh)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        if (MeshChangeRefusal is { } refusal) throw new InvalidOperationException(refusal);
        if (mesh.Entry is { } entry && entry.FileRef != Export.FileRef)
            throw new InvalidOperationException($"{mesh.Description} is another package's entry: choose a static mesh of its package, or another file's.");
        if (mesh.Find(RenderContext.PackageCache) is not { } found || !found.IsA(AssetPicking.ClassOf(AssetKind.StaticMesh)))
            throw new InvalidOperationException($"{mesh.Description} isn't a static mesh that can be found.");
        var before = ChosenMesh;
        if (Shown(mesh) == before) return null;
        ShowMesh(mesh);
        return new StaticMeshChange.ChooseAction(this, before, ChosenMesh);
    }

    /// <summary>Draws its own mesh again, discarding the chosen one</summary>
    /// <returns>The undo step, or null if none was chosen</returns>
    public IUndoAction RevertMesh()
    {
        if (ChosenMesh is null) return null;
        if (MeshChangeRefusal is { } refusal) throw new InvalidOperationException(refusal);
        var before = ChosenMesh;
        ShowMesh(null);
        return new StaticMeshChange.ChooseAction(this, before, null);
    }

    /// <summary>
    /// Draws <paramref name="mesh"/> in place of its own (none, or its own, draws its own), and its actor is dirty for it, or clean once it has its own. If it
    /// can't be drawn, it's drawn as it was, with what was chosen before, and why is thrown
    /// </summary>
    internal void ShowMesh(AssetReference mesh)
    {
        var shown = ChosenMesh;
        ShowChoices(() => ChosenMesh = Shown(mesh), () => ChosenMesh = shown);
    }

    /// <summary>For a copy carrying its source's pending changes: draws both, once (see <see cref="ShowMesh"/>, <see cref="MeshComponentProxy.ShowMaterials"/>)</summary>
    internal void ShowChosen(AssetReference mesh, IReadOnlyList<AssetReference> materials)
    {
        var (shownMesh, shownMaterials) = (ChosenMesh, ChosenMaterials);
        ShowChoices(() => (ChosenMesh, ChosenMaterials) = (Shown(mesh), ShownMaterials(materials)), () => (ChosenMesh, ChosenMaterials) = (shownMesh, shownMaterials));
    }

    //what it's drawn with, for a message: its mesh (chosen, or its own) and its overrides if they're chosen
    private protected override string DrawnWith(string its) =>
        (ChosenMesh?.Description ?? $"{its} own mesh") + (ChosenMaterials is null ? "" : " with the chosen materials");

    //what choosing mesh makes chosen: nothing, for its own
    private AssetReference Shown(AssetReference mesh) => mesh is null || mesh == OwnMesh ? null : mesh;

    /// <summary>
    /// For a commit: puts <paramref name="mesh"/> (the chosen one's copy, <see cref="AssetPorting"/>) in the chosen one's place, without redrawing it, as
    /// it's already drawn
    /// </summary>
    internal void UseCopiedMesh(AssetReference mesh) => ChosenMesh = mesh;

    /// <summary>
    /// Once a commit has written the chosen mesh: it's its own. A saved component is redrawn from what was written (and a new actor's or a copy's view is
    /// made again from its export); until then a preview's own mesh is the one written
    /// </summary>
    internal void AcceptChosenMesh()
    {
        if (ChosenMesh is null) return;
        AcceptWrittenMesh(ChosenMesh);
    }

    /// <summary>
    /// For a preview whose commit wrote <paramref name="mesh"/> (its package's entry: the chosen one, or a new actor's, as copied in): its own mesh is that one,
    /// until its view is made again from its export, so it no longer refers to another file's (or its package: <see cref="ActorProxy.AssetsInUse"/>)
    /// </summary>
    internal void AcceptWrittenMesh(AssetReference mesh)
    {
        if (PreviewProperties is not null) PreviewAssets = (PreviewAssets ?? new PreviewAssets(null, [])) with { Mesh = mesh };
        ChosenMesh = null;
        NotifyChosenMesh();
    }

    /// <summary>
    /// Whether it's drawn with static lighting once committed and its level baked, so the game draws a slot whose material isn't for static lighting with
    /// its default material (<see cref="MaterialUsage.StaticMeshProblem"/>): it takes part in a bake, as the bake decides
    /// (<see cref="LightAssignment.TakesPartInStaticLighting"/>), or it keeps baked lighting it has. A chosen mesh's commit drops its baked lighting
    /// </summary>
    public bool HasStaticLighting
    {
        get
        {
            var component = BakeInputs.BakedComponent(this);
            var binary = ChosenMesh is null && component is not null ? component.GetBinaryData<StaticMeshComponent>() : StaticMeshComponent.Create();
            return LightAssignment.TakesPartInStaticLighting(component ?? Export, Properties, binary, component is null ? Actor?.ClassName : null)
                || ChosenMesh is null && BakedLightingOf() is { } baked && StaticMeshChange.HasBakedLighting(baked);
        }
    }

    /// <summary>Its base material must be marked bUsedWithStaticLighting if it's drawn with static lighting (<see cref="MaterialUsage.StaticMeshProblem"/>)</summary>
    private protected override Func<IEntry, PackageCache, MaterialUsage.UsageCheck> MaterialCheck
    {
        get
        {
            bool staticLighting = HasStaticLighting;
            return (material, cache) => MaterialUsage.StaticMeshCheck(material, cache, staticLighting);
        }
    }

    internal override string[] NewMaterialUsage => HasStaticLighting ? ["bUsedWithStaticLighting"] : [];

    /// <summary>
    /// Whether its material overrides can be chosen: it's the StaticMeshComponent of a static mesh actor or any DynamicSMActor (a KActor's too: materials
    /// aren't its rigid body), a static mesh collection's member, or a copy's stand-in drawn from one of those
    /// </summary>
    public override bool CanChooseMaterials => canChooseMaterials ??= this is not SplineMeshComponentProxy && Actor switch
    {
        MeshActorProxy mesh => mesh.StaticMeshComponent == this,
        StaticMeshComponentActorProxy => true,
        ActorCloneProxy clone => clone.DrawnFrom(this) is { } component && clone.CloneSource is { } saved && (component == saved
            || ActorClassification.Get(saved).Kind is ActorKind.StaticMesh or ActorKind.DynamicMesh
            && saved.GetProperty<ObjectProperty>(nameof(MeshActorProxy.StaticMeshComponent))?.ResolveToEntry(saved.FileRef) == component),
        _ => false
    };

    private bool? canChooseMaterials;

    private protected override string MaterialChoiceRefusal =>
        "Only a static mesh actor's, a DynamicSMActor's or a static mesh collection member's materials can be chosen.";

    //the mesh's own material for each of its slots, by MaterialIndex: LOD 0's section with it, or another LOD's
    private static IEntry[] SlotMaterials(StaticMesh stm, IMEPackage meshPackage)
    {
        var elements = stm.LODModels.SelectMany(lod => lod.Elements).Where(e => e.MaterialIndex >= 0).ToList();
        if (elements.Count == 0) return [];
        var slots = new IEntry[elements.Max(e => e.MaterialIndex) + 1];
        foreach (var element in elements) slots[element.MaterialIndex] ??= meshPackage.GetEntry(element.Material);
        return slots;
    }

    private void LoadMesh()
    {
        var context = RenderContext;
        MeshSlotMaterials = null;
        Dependencies = new PreviewMeshDependencies(Export, context.PackageCache);
        StaticMeshExport = ResolveMesh("StaticMesh", Dependencies, ChosenMesh);
        if (StaticMeshExport is { } meshExport)
        {
            StaticMesh stm = context.GetStaticMesh(meshExport);
            MeshSlotMaterials = SlotMaterials(stm, meshExport.FileRef);
            Dependencies.TrackData(meshExport.FileRef.GetEntry(stm.BodySetup) as ExportEntry);
            SplineMeshDeformation deformation = ReadDeformation(stm);
            if (stm.LODModels.Length > LOD)
            {
                foreach (var element in stm.LODModels[LOD].Elements)
                    Dependencies.Track(meshExport.FileRef.GetEntry(element.Material));
                // Only a spline mesh has a deformation. The game draws its sections whose materials can't be drawn on one with its default material
                if (deformation is not null)
                {
                    SplineActorProxy.UseGameSplineMeshMaterials(stm.LODModels[LOD].Elements, meshExport.FileRef, MaterialOverrides, context.PackageCache,
                        MaterialUsage.EngineMaterial(Export.Game, "DefaultMaterial", context.PackageCache));
                }
                // A chosen mesh is drawn without baked lighting, which was another mesh's, nor its IrrelevantLights, as its commit leaves it
                // (StaticMeshChange.Write)
                var lightingProperties = Properties;
                if (ChosenMesh is not null)
                {
                    lightingProperties = Properties.DeepClone();
                    lightingProperties.RemoveNamedProperty("IrrelevantLights");
                }
                MeshStaticLighting staticLighting = MeshStaticLighting.Create(context, Export, stm, LOD, lightingProperties,
                    ChosenMesh is not null || PreviewProperties is not null && bakedLighting is null, bakedLighting,
                    Actor?.MemberCollection?.ClassName ?? Actor?.ClassName ?? Export.Parent?.ClassName);
                Mesh = new ModelPreview<VertexType>(context, stm, LOD, staticLighting, MaterialOverrides, deformation, level: Actor?.Package ?? Export.FileRef);
                MaterialOverrides.Clear();
                MeshIFP = meshExport.InstancedFullPath;
                if (staticLighting is not null)
                {
                    StaticLighting = staticLighting;
                    UsesUnsupportedLightEnvironment = staticLighting.UsesLightEnvironment && staticLighting.LightEnvironment is null;
                    UnsupportedLightEnvironmentReason = staticLighting.UnsupportedLightEnvironmentReason;
                    staticLighting.IsInScene = IsInScene;
                    staticLighting.IsShown = IsShown;
                    staticLighting.IsDeleted = IsDeleted;
                    //only light environments trace against the level's geometry. (UpdateSelfLocalToWorld adds it to the geometry)
                    //USplineMeshComponent::LineCheck never hits, so spline meshes don't block those traces
                    if (MeshRenderContext.SupportsLightEnvironments(Export.Game) && deformation is null)
                    {
                        staticLighting.GeometryMesh = context.GetLevelGeometryMesh($"{meshExport.FileRef.FilePath}|{meshExport.UIndex}",
                            () => ReadLineCheckTriangles(stm), stm.kDOPTreeME3UDKLE);
                    }
                    JoinLightEnvironment(context, staticLighting.LightEnvironment, staticLighting.Channels, staticLighting.CastsDynamicShadow, staticLighting);
                }
                if (MeshIFP.Contains("Volumetric", StringComparison.OrdinalIgnoreCase)
                    || Mesh.Materials.Keys.Any(matIFP => matIFP.Contains("VolumeLight", StringComparison.OrdinalIgnoreCase)))
                {
                    IsVolumetric = true;
                }
            }
            //a spline mesh's collision isn't deformed (and UE3 doesn't collide with it)
            if (deformation is null)
                CollisionMesh = context.GetStaticMeshCollision(stm);
            UpdateSelfLocalToWorld();
        }
    }

    /// <summary>For spline meshes, the deformation the vertices are drawn with</summary>
    protected virtual SplineMeshDeformation ReadDeformation(StaticMesh mesh) => null;

    /// <summary>
    /// Refreshes only this component's rendering resources. Its actor, transform, selection, and undo history stay intact.
    /// Called on the UI/render thread between frames.
    /// </summary>
    public override bool RefreshPreview(IMEPackage package, IReadOnlySet<int> updatedExports, bool force = false)
    {
        if (!force && !Dependencies.IsAffectedBy(package, updatedExports)) return false;
        RenderContext.InvalidateLevelGeometry();
        ReleaseMesh();
        CollisionMesh?.Dispose();
        CollisionMesh = null;
        MeshIFP = null;
        IsVolumetric = false;
        ReadProperties();
        ReadMaterialOverrides();
        LoadMesh();
        NotifyMaterialSlots();
        return true;
    }

    /// <summary>
    /// The triangles the mesh blocks light environments' visibility traces with, in its local space: its collision (kDOP) triangles, all of them.
    /// The traces are TRACE_ShadowCast, for which UStaticMeshComponent::LineCheck never uses simple collision.
    /// Indices may be out of range; <see cref="LevelGeometry.TriangleMesh.Create"/> skips those triangles
    /// </summary>
    private static (Vector3[] Positions, int[] Indices) ReadLineCheckTriangles(StaticMesh stm)
    {
        //the collision triangles index LOD 0's positions
        var kDOPTriangles = stm.kDOPTreeME3UDKLE?.Triangles ?? [];
        if (stm.LODModels.Length == 0 || kDOPTriangles.Length == 0)
        {
            return ([], []);
        }
        var vertexData = stm.LODModels[0].PositionVertexBuffer.VertexData;
        var lodPositions = new Vector3[vertexData.Length];
        for (int i = 0; i < vertexData.Length; i++)
        {
            lodPositions[i] = new Vector3(vertexData[i].X, vertexData[i].Y, vertexData[i].Z);
        }
        var triangleIndices = new int[kDOPTriangles.Length * 3];
        for (int i = 0; i < kDOPTriangles.Length; i++)
        {
            triangleIndices[i * 3] = kDOPTriangles[i].Vertex1;
            triangleIndices[i * 3 + 1] = kDOPTriangles[i].Vertex2;
            triangleIndices[i * 3 + 2] = kDOPTriangles[i].Vertex3;
        }
        return (lodPositions, triangleIndices);
    }

    public override void Render(MeshRenderContext context, RenderPass pass)
    {
        if (!context.IsComponentVisible(this)) return;
        if (pass is RenderPass.Collision)
        {
            if (CollisionMesh is not null)
            {
                context.RenderMeshAsWireframe(CollisionMesh);
            }
            return;
        }
        Mesh?.Render(pass, context, LOD);
    }

    public override void UpdateLocalToWorld()
    {
        base.UpdateLocalToWorld();
        UpdateSelfLocalToWorld();
    }

    private void UpdateSelfLocalToWorld()
    {
        if (CollisionMesh is not null)
        {
            CollisionMesh.LocalToWorld = LocalToWorld;
        }
        if (Mesh is not null)
        {
            Mesh.UpdateLocalToWorld(LocalToWorld);
            if (StaticLighting is { GeometryMesh: not null, CanBlockVisibilityTraces: true })
            {
                //it blocks light environments' visibility traces in its new place
                RenderContext.InvalidateLevelGeometry();
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        CollisionMesh?.Dispose();
        base.Dispose(disposing);
    }
}
