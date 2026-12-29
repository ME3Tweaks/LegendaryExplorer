using System.Collections.Generic;
using System.Linq;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Packages;

namespace LegendaryExplorer.Tools.LevelEditor;

public interface IActorEditorContext
{
    LevelEditorRenderContext RenderContext { get; }
    bool IsApplyingUndoRedo { get; }
    PackageCache PackageCache => RenderContext.PackageCache;

    /// <summary>
    /// A light's uncommitted settings or transform changed, so the preview should rebuild it
    /// </summary>
    void OnLightEdited(ILightProxy light) { }

    /// <summary>An actor's bHidden was edited (<see cref="ActorProxy.HiddenInGame"/>), already applied as one undo step</summary>
    void OnActorHiddenEdited(IUndoAction action) { }

    /// <summary>An actor's uncommitted bHidden changed, by an edit or an undo step</summary>
    void OnActorHiddenChanged(ActorProxy actor) { }

    /// <summary>An actor's Tag was edited (<see cref="ActorProxy.TagText"/>), already applied as one undo step</summary>
    void OnActorTagEdited(IUndoAction action) { }

    /// <summary>A mesh component's pending lighting settings changed.</summary>
    void OnActorLightingEdited(MeshComponentProxy mesh, ActorLightingSettings before, ActorLightingSettings after) { }

    /// <summary>What an actor's attached to was edited (<see cref="ActorProxy.EditAttachment"/>), already applied as one undo step</summary>
    void OnAttachmentEdited(IUndoAction action) { }

    /// <summary>What an actor's attached to changed, by an edit or an undo step</summary>
    void OnAttachmentChanged() { }

    void OnDecalEdited(DecalActorProxy actor, DecalSettings before, DecalSettings after, string property) { }

    /// <summary>
    /// A terrain's uncommitted shading settings changed (<see cref="TerrainProxy.Shading"/>): by an edit of <paramref name="property"/>, from
    /// <paramref name="before"/> to <paramref name="after"/>, or by an undo step (<paramref name="property"/> null), so it and the terrains sharing what
    /// changed are drawn again
    /// </summary>
    void OnTerrainShadingEdited(TerrainProxy terrain, TerrainShadingSettings before, TerrainShadingSettings after, string property) { }

    /// <summary>
    /// A terrain's painting (or sculpting, when its filters read heights) changed the layers its sections weight: it's drawn again with their masks, once
    /// what it needs for those is compiled
    /// </summary>
    void OnTerrainWeightsEdited(TerrainProxy terrain) { }

    /// <summary>
    /// Whether <paramref name="terrain"/>'s preview resources are being compiled for what its layers are drawn as now: it's drawn again once they're done,
    /// so a change to what they're compiled from doesn't draw it again meanwhile, with the resources it has
    /// </summary>
    bool IsTerrainPreviewCompiling(ExportEntry terrain) => false;

    /// <summary>
    /// A mesh component was given another mesh or other materials to draw, or its own again (<see cref="StaticMeshComponentProxy.ShowMesh"/>,
    /// <see cref="MeshComponentProxy.ShowMaterials"/>), by an edit or an undo step
    /// </summary>
    void OnMeshChosen(MeshComponentProxy mesh) { }

    /// <summary>A loft point's uncommitted spline values changed</summary>
    void OnSplineEdited(SplineActorProxy actor, SplineLoftSettings before, SplineLoftSettings after, string property) { }

    /// <summary>A spline topology or mesh edit, already applied as one undo step.</summary>
    void OnSplineConnectionsEdited(IUndoAction action) { }

    /// <summary>The loaded, writable level that can receive a migrated decal.</summary>
    ExportEntry GetDecalDestinationLevel(IMEPackage package) => null;

    /// <summary>A <see cref="SceneEdit"/> drew views, which are now among the editor's actors</summary>
    void OnViewsAttached(IReadOnlyList<ActorProxy> views) { }

    /// <summary>A <see cref="SceneEdit"/> stopped drawing views (without disposing them), which are no longer among the editor's actors</summary>
    void OnViewsDetached(IReadOnlyList<ActorProxy> views) { }

    /// <summary>Replaces the editor's selection with <paramref name="actors"/>, or none (the last is the active one, the widget's pivot), and shows it</summary>
    void Select(IReadOnlyList<ActorProxy> actors) => RenderContext.SetSelection(actors);

    /// <summary>Takes <paramref name="actors"/> out of the editor's selection, leaving the rest as they are, without showing the selection anew</summary>
    void Deselect(IReadOnlyCollection<ActorProxy> actors)
    {
        var going = actors.ToHashSet();
        if (RenderContext.SelectedActors.Any(going.Contains)) RenderContext.SetSelection([.. RenderContext.SelectedActors.Where(a => !going.Contains(a))]);
    }

    /// <summary>Selects those of <paramref name="actors"/> still in the scene, such as what was selected before a step that's undone</summary>
    void Reselect(IEnumerable<ActorProxy> actors) => Select([.. actors.Where(a => a is { IsDisposed: false, IsInScene: true })]);
}
