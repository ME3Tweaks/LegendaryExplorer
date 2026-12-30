using LegendaryExplorer.Tools.AssetDatabase;
using LegendaryExplorer.Misc;
using LegendaryExplorer.Misc.AppSettings;
using LegendaryExplorer.SharedUI;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Misc;
using LegendaryExplorerCore.SharpDX;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Microsoft.Win32;
using LegendaryExplorer.Tools.PackageEditor;
using LegendaryExplorer.UserControls.ExportLoaderControls;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace LegendaryExplorer.Tools.LevelEditor;

public partial class LevelEditor
{
    void IActorEditorContext.OnActorTagEdited(IUndoAction action)
    {
        if (!_isApplyingUndoRedo) UndoHistory.Push(action);
    }

    /// <summary>Pushes any focused text edit into its binding before commit, save or close checks for changes</summary>
    private void FlushInspectorEdits() =>
        (Keyboard.FocusedElement as TextBox ?? FocusManager.GetFocusedElement(this) as TextBox)
            ?.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();

    private void ActorTag_KeyDown(object sender, KeyEventArgs e)
    {
        var binding = ActorTag_TextBox.GetBindingExpression(TextBox.TextProperty);
        if (e.Key is Key.Enter) binding?.UpdateSource();
        else if (e.Key is Key.Escape) binding?.UpdateTarget();
        else return;
        e.Handled = true;
    }

    public EditableDecal SelectedDecal => (selectedActor as DecalActorProxy)?.Decal;
    public bool IsDecalSelected => SelectedDecal is not null;
    public void OnDecalEdited(DecalActorProxy actor, DecalSettings before, DecalSettings after, string property)
    {
        if (!_isApplyingUndoRedo) UndoHistory.Push(new DecalSettingsAction(actor, before, after, property));
    }

    public SplineActorProxy SelectedSpline => selectedActor as SplineActorProxy;
    public bool IsSplineSelected => SelectedSpline is not null;
    public void OnSplineConnectionsEdited(IUndoAction action)
    {
        if (!_isApplyingUndoRedo) UndoHistory.Push(action);
        LightDiagnosticsStale = true;
    }
    internal void SplineConnection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SplineConnectionItem item, Tag: string operation }) return;
        switch (operation)
        {
            case "Break": item.Break(); break;
            case "Reverse": item.Reverse(); break;
            case "Straight": item.Straighten(); break;
        }
    }
    internal void SplineBreakAll_Click(object sender, RoutedEventArgs e) => SelectedSpline?.BreakAllConnections();
    internal void SplineReverseAll_Click(object sender, RoutedEventArgs e) => SelectedSpline?.ReverseWholeSpline();
    internal void SplineMesh_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSpline is not { IsLoft: true } point) return;
        UsePick(new AssetPickRequest($"DeformMesh of {point.ActorName}", point.Package, AssetKind.StaticMesh), mesh =>
        {
            if (point.SetDeformMesh(mesh, point.DeformMeshMaterials) is null) return;
            //allowed, since its sections can be given overrides next
            var problems = point.SplineMeshMaterialProblems(mesh, [.. point.DeformMeshMaterials]).ToList();
            if (problems.Count > 0)
            {
                MessageBox.Show(this, $"In game, some of {mesh.Name}'s sections won't be drawn with their materials on a spline. " +
                    $"Give them DeformMeshMaterials overrides that can be:\n\n{string.Join("\n", problems)}", "DeformMesh");
            }
        });
    }

    //an override must be a material the game draws on a spline mesh (SetDeformMesh), or one that lacks only the usage flag for it (UseMaterialPick)
    private static AssetPickRequest SplineMaterialRequest(string title, SplineActorProxy point) => MaterialRequest(title, point, point.SplineMeshMaterialCheck);

    //the game draws a material it can't draw on a spline mesh with its default material instead
    private bool RefuseSplineMaterial(SplineActorProxy point, AssetReference material)
    {
        if (point.SplineMeshMaterialProblem(material) is not { } problem) return false;
        MessageBox.Show(this, problem, "DeformMeshMaterials");
        return true;
    }
    internal void SplineClearMesh_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSpline is { } point) point.SetDeformMesh(null, point.DeformMeshMaterials);
    }
    internal void SplineMaterials_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSpline is not { IsLoft: true } point) return;
        UseMaterialPick(SplineMaterialRequest($"Add a DeformMeshMaterials override to {point.ActorName}", point), point, material =>
        {
            if (!RefuseSplineMaterial(point, material)) point.SetDeformMesh(point.DeformMesh, point.DeformMeshMaterials.Append(material));
        });
    }
    internal void SplineClearMaterials_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSpline is { } point) point.SetDeformMesh(point.DeformMesh, []);
    }
    internal void SplineMaterialSlot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SplineMaterialSlot slot, Tag: string operation }) return;
        var values = slot.Point.DeformMeshMaterials.ToList();
        switch (operation)
        {
            //the material editor's: edit its material, a new material, a new instance of its material
            case "Edit" or "New" or "Instance":
                //(why it can't be, if it can't, is the tool's to say)
                UseMaterialTool(TargetOf(slot), operation);
                return;
            case "Choose":
                UseMaterialPick(SplineMaterialRequest($"Material override for slot {slot.Index} of {slot.Point.ActorName}", slot.Point), slot.Point, material =>
                {
                    if (RefuseSplineMaterial(slot.Point, material)) return;
                    values[slot.Index] = material;
                    slot.Point.SetDeformMesh(slot.Point.DeformMesh, values);
                });
                return;
            case "Clear": values[slot.Index] = null; break;
            case "Remove": values.RemoveAt(slot.Index); break;
        }
        slot.Point.SetDeformMesh(slot.Point.DeformMesh, values);
    }
    public void OnSplineEdited(SplineActorProxy actor, SplineLoftSettings before, SplineLoftSettings after, string property)
    {
        //a handle drag is recorded once, when it ends
        if (!_isApplyingUndoRedo && !RenderContext.SplineGizmo.IsDragging) UndoHistory.Push(new SplineSettingsAction(actor, before, after, property));
    }
    private void OnSplineGizmoDragComplete(SplineActorProxy actor, SplineLoftSettings before, SplineLoftSettings after) =>
        UndoHistory.Push(new SplineSettingsAction(actor, before, after, "tangent"));

    /// <summary>
    /// The selected actor's mesh components whose materials can be chosen (<see cref="MeshComponentProxy.CanChooseMaterials"/>), as can every static
    /// mesh's whose mesh can be (<see cref="StaticMeshComponentProxy.CanChooseMesh"/>)
    /// </summary>
    public ObservableCollectionExtended<MeshComponentProxy> SelectedMeshChoices { get; } = [];

    private bool isMeshChoiceSelected;
    public bool IsMeshChoiceSelected
    {
        get => isMeshChoiceSelected;
        private set => SetProperty(ref isMeshChoiceSelected, value);
    }

    private void RefreshMeshChoices()
    {
        List<MeshComponentProxy> meshes = selectedActor?.Components.OfType<MeshComponentProxy>().Where(m => m.CanChooseMaterials).ToList() ?? [];
        SelectedMeshChoices.ReplaceAll(meshes);
        IsMeshChoiceSelected = meshes.Count > 0;
    }

    //Choose mesh: another static mesh for the component to draw until a commit writes it, as one undo step
    internal void ChooseMesh_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: StaticMeshComponentProxy mesh } || MeshChangeRefused(mesh)) return;
        // Asked again once it's picked: the picker is modal, so a preview refresh may have begun meanwhile
        UsePick(new AssetPickRequest($"StaticMesh of {mesh.Actor.ActorName}", mesh.Actor.Package, AssetKind.StaticMesh), chosen =>
        {
            if (!MeshChangeRefused(mesh)) ChangeMesh(() => mesh.ChooseMesh(chosen));
        });
    }

    //Revert: the component draws its own mesh again
    internal void RevertMesh_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: StaticMeshComponentProxy mesh } && !MeshChangeRefused(mesh)) ChangeMesh(mesh.RevertMesh);
    }

    private bool MeshChangeRefused(StaticMeshComponentProxy mesh) => MeshEditRefused(mesh.MeshChangeRefusal, "StaticMesh");

    //says why a mesh component's edit can't be made now, if it can't (refusal: the component's own reason), titled caption
    private bool MeshEditRefused(string refusal, string caption)
    {
        refusal = SceneMutationRefusal ?? refusal;
        if (refusal is not null) MessageBox.Show(this, refusal, caption);
        return refusal is not null;
    }

    private void ChangeMesh(Func<IUndoAction> change) => ApplyMeshEdit(change, "StaticMesh");

    //an edit of a mesh component, as one undo step; why it can't be made is shown, titled caption
    private void ApplyMeshEdit(Func<IUndoAction> change, string caption)
    {
        IUndoAction step;
        try { step = change(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            MessageBox.Show(this, error.Message, caption);
            return;
        }
        if (step is not null) UndoHistory.Push(step);
    }

    //Choose: another material for a slot of the component's mesh, drawn until a commit writes it, as one undo step. Only one the game draws there, or one that
    //lacks only the usage flag for it, which is added first (UseMaterialPick)
    internal void ChooseMaterial_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: MeshMaterialSlot slot } || MaterialChangeRefused(slot.Mesh)) return;
        var mesh = slot.Mesh;
        var request = MaterialRequest($"Material for slot {slot.Index} of {mesh.Actor.ActorName}", mesh.Actor, mesh.CommittedMaterialCheck);
        // Asked again once it's picked: the picker is modal, so a preview refresh may have begun meanwhile
        UseMaterialPick(request, mesh.Actor, chosen =>
        {
            if (!MaterialChangeRefused(mesh)) ChangeMaterials(() => mesh.ChooseMaterial(slot.Index, chosen));
        });
    }

    //Revert to default: the slot is drawn with the mesh's own material again
    internal void ClearMaterial_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: MeshMaterialSlot slot } && !MaterialChangeRefused(slot.Mesh)) ChangeMaterials(() => slot.Mesh.ClearMaterial(slot.Index));
    }

    //Delete: an override past the mesh's slots, which the game never reads
    internal void DeleteExtraMaterial_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: MeshMaterialSlot slot } && !MaterialChangeRefused(slot.Mesh)) ChangeMaterials(() => slot.Mesh.DeleteExtraMaterial(slot.Index));
    }

    //Revert materials: the component's own overrides again
    internal void RevertMaterials_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: MeshComponentProxy mesh } && !MaterialChangeRefused(mesh)) ChangeMaterials(mesh.RevertMaterials);
    }

    private bool MaterialChangeRefused(MeshComponentProxy mesh) => MeshEditRefused(mesh.MaterialChangeRefusal, "Materials");

    private void ChangeMaterials(Func<IUndoAction> change) => ApplyMeshEdit(change, "Materials");

    //(by an edit or an undo step) the selected actor may draw another mesh, which other lights reach
    void IActorEditorContext.OnMeshChosen(MeshComponentProxy mesh) => LightDiagnosticsStale = true;

    internal void RefreshDecalFilter_Click(object sender, RoutedEventArgs e) => SelectedDecal?.RefreshFilterCandidates();
    internal void ClearDecalFilter_Click(object sender, RoutedEventArgs e) => SelectedDecal?.ClearFilter();

    private ActorPicker decalFilterPicker;
    /// <summary>Whether clicks in the viewport put actors in the selected decal's Filter, and take them out</summary>
    public bool IsPickingDecalFilter
    {
        get => picking is not null && picking == decalFilterPicker;
        set
        {
            if (value == IsPickingDecalFilter) return;
            if (!value) EndActorPicking();
            else if (selectedActor is DecalActorProxy { Decal.IsEditable: true, Id: var id })
            {
                //(by its id: a commit replaces the decal's view, and picking goes on with the new one)
                decalFilterPicker = new ActorPicker
                {
                    Prompt = () => SelectedDecal.FilterMode switch
                    {
                        "FM_Affect" => "Click the meshes this decal may land on. Click one again to uncheck it.",
                        "FM_Ignore" => "Click the meshes this decal shouldn't land on. Click one again to uncheck it.",
                        _ => "Click meshes to check or uncheck them. Checked meshes have no effect while Receiving meshes is All meshes."
                    },
                    Refusal = actor => SelectedDecal.FilterPickRefusal(actor),
                    IsPicked = actor => SelectedDecal.IsInFilter(actor),
                    Pick = actor => SelectedDecal.ToggleInFilter(actor),
                    IsCurrent = () => selectedActor is DecalActorProxy { Decal.IsEditable: true } decal && decal.Id == id
                };
                BeginActorPicking(decalFilterPicker);
            }
            //(a toggle that was refused pops back out)
            NotifyActorPicking();
        }
    }

    internal void DecalMaterial_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedDecal is not { IsEditable: true } decal) return;
        UsePick(new AssetPickRequest("DecalMaterial", decal.Package, AssetKind.DecalMaterial), material =>
        {
            if (decal.SetMaterial(material) is { } problem) MessageBox.Show(this, problem, "DecalMaterial");
        });
    }
}
