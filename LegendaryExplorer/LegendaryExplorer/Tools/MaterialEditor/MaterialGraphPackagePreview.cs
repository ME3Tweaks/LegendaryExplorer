using System;
using System.Linq;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using LegendaryExplorer.Lightmaps.Game;
using LegendaryExplorer.Tools.AssetDatabase;
using LegendaryExplorer.Tools.LevelEditor;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

public partial class MaterialGraphEditor
{
    private bool packagePreviewLoaded;
    private bool updatingPackagePreview;
    private string packagePreviewStatus;
    private MaterialPreviewTarget previousPackagePreview;
    private MaterialPreviewTarget chosenPackagePreview;

    private void ResetPackagePreview(bool keepSelection = false)
    {
        previousPackagePreview = keepSelection ? PackagePreviewTargets.SelectedItem as MaterialPreviewTarget : null;
        if (!keepSelection) chosenPackagePreview = null;
        packagePreviewLoaded = false;
        updatingPackagePreview = true;
        PackagePreviewTargets.ItemsSource = null;
        updatingPackagePreview = false;
        PackageShape.Visibility = document?.IsDecal == true ? Visibility.Collapsed : Visibility.Visible;
        PackagePreviewControls.Visibility = Visibility.Collapsed;
        packagePreviewStatus = "No meshes or actors in this package use this material.";
    }

    private void FindPackagePreviewTargets()
    {
        if (packagePreviewLoaded) return;
        packagePreviewLoaded = true;
        updatingPackagePreview = true;
        try
        {
            // Discovery owns its cache: preview shader loads may still be reading the scene's cache on another thread.
            using var cache = new PackageCache();
            var targets = MaterialPreviewTarget.Find(material, cache, out int unreadable).ToList();
            if (chosenPackagePreview != null) targets.Add(chosenPackagePreview);
            PackagePreviewTargets.ItemsSource = targets;
            PackagePreviewTargets.SelectedItem = targets.FirstOrDefault(t => t == previousPackagePreview) ?? targets.FirstOrDefault();
            previousPackagePreview = null;
            packagePreviewStatus = material == null ? "Save this material before looking for package meshes and actors."
                : unreadable > 0 ? $"No matching geometry found; {unreadable} exports could not be inspected."
                : "No meshes or actors in this package use this material.";
        }
        finally { updatingPackagePreview = false; }
    }

    private void PackagePreviewTarget_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingPackagePreview && PackageShape.IsChecked == true && !initialPreviewPending && !opening) ShowPreview();
    }

    private void ChoosePreviewMesh_Click(object sender, RoutedEventArgs e)
    {
        if (destination == null || document == null || document.IsDecal) return;
        int request = openRequest;
        // Keep a file/path reference. The preview resolves it in its own cache after the picker closes.
        var kind = document.SupportsSkeletalMeshes ? AssetKind.Mesh : AssetKind.StaticMesh;
        var mesh = AssetPickerWindow.Pick(Window.GetWindow(this), declinedAssetDatabasePrompts,
            new AssetPickRequest("Choose material preview mesh", destination, kind) { OnlyRead = true }, reference => reference);
        if (mesh != null && request == openRequest && !disposed) SelectPreviewMesh(mesh);
    }

    internal void SelectPreviewMesh(AssetReference mesh)
    {
        if (mesh == null || document?.IsDecal == true) return;
        FindPackagePreviewTargets();
        var targets = PackagePreviewTargets.Items.Cast<MaterialPreviewTarget>().Where(t => t.ChosenMesh == null).ToList();
        chosenPackagePreview = new MaterialPreviewTarget(null, mesh);
        targets.Add(chosenPackagePreview);
        updatingPackagePreview = true;
        PackagePreviewTargets.ItemsSource = targets;
        PackagePreviewTargets.SelectedItem = chosenPackagePreview;
        updatingPackagePreview = false;
        PackageShape.IsChecked = true;
        if (!initialPreviewPending && !opening) ShowPreview();
    }

    private void ShowPackagePreview(Action release, bool preserveCamera)
    {
        FindPackagePreviewTargets();
        PackagePreviewControls.Visibility = Visibility.Visible;
        if (PackagePreviewTargets.SelectedItem is not MaterialPreviewTarget target)
        {
            preview.ShowNothing(release);
            return;
        }
        // Capture these: a subsequent open/build can replace the editor's fields before the next frame.
        var original = material;
        var compiled = previewMaterial;
        preview.ShowMesh(context =>
        {
            var geometry = target.Read(context.PackageCache) ?? throw new InvalidOperationException("The selected mesh could not be resolved.");
            var matches = MaterialPreviewTarget.Matcher(original, context.PackageCache);
            IEntry Remap(IEntry entry) => target.ChosenMesh != null || matches(entry) ? compiled : entry;
            return geometry.Binary switch
            {
                StaticMesh { LODModels.Length: > 0 } mesh => new ModelPreview<LEVertex>(context, mesh, 0, materialOverrides: geometry.Overrides,
                    deformation: target.Source?.IsA("SplineMeshComponent") == true
                        ? SplineMeshDeformation.Read(EffectiveLightingProperties.Read(target.Source, context.PackageCache), mesh.Bounds) : null,
                    remapMaterial: Remap),
                SkeletalMesh { LODModels.Length: > 0 } mesh => new ModelPreview<LEVertex>(context, mesh, materialOverrides: geometry.Overrides, remapMaterial: Remap),
                _ => throw new InvalidOperationException("The selected mesh has no renderable LOD.")
            };
        }, () => target.IsComponent ? WorldTransforms.Component(target.Source) : Matrix4x4.Identity, release, preserveCamera);
    }
}
