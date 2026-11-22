using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LegendaryExplorer.Tools.MaterialEditor.Expressions;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorer.Tools.MaterialEditor;

public partial class MaterialGraphEditor
{
    private readonly PackageCache instanceParents = new();
    private IMEPackage instancePreview;
    private readonly List<IMEPackage> retiredInstancePreviews = [];
    private readonly List<InstanceParameterRow> instanceRows = [];
    private DispatcherOperation pendingInstancePreview;

    private void RefreshInstanceParameters()
    {
        InstanceParameters.ItemsSource = null;
        foreach (var row in instanceRows) row.Dispose();
        instanceRows.Clear();
        if (document is not { IsInstance: true }) return;
        var parent = material.GetProperty<ObjectProperty>("Parent")?.ResolveToEntry(destination);
        InstanceParent.Text = $"Parent: {parent?.InstancedFullPath ?? "None"}";
        instanceRows.AddRange(MaterialInstanceParameters.Read(material, document.Draft.Root.Properties, instanceParents, document.Draft.InstanceStatics)
            .Select(CreateInstanceParameterRow));
        InstanceParameters.ItemsSource = instanceRows;
    }

    private InstanceParameterRow CreateInstanceParameterRow(MaterialInstanceParameters.Parameter parameter)
    {
        var openedDocument = document;
        InstanceParameterRow row = null;
        var context = new MaterialGraphNodeContext((_, reference) =>
            openedDocument.Draft.Assets.TryGetValue(reference, out var asset) ? asset.Find(instanceParents) :
                (row.IsOverride ? destination : parameter.Package).GetEntry(reference), texturePreviews.GetAsync, Dispatcher)
        {
            PickAsset = PickTexture,
            RegisterAsset = asset => asset.Entry?.FileRef == destination ? asset.Entry.UIndex : openedDocument.RegisterAsset(asset, destination),
            Edit = (_, mutation) =>
            {
                if (disposed || opening || document != openedDocument) return;
                var before = document.Snapshot();
                mutation();
                Property value = parameter.Kind == "Static mask"
                    ? new StructProperty("StaticComponentMaskParameter", [..row.Node.Properties.OfType<BoolProperty>().Select(p => p.DeepClone())], "ParameterValue")
                    : row.Node.Properties.GetProp<Property>("ParameterValue");
                MaterialInstanceParameters.Set(parameter.IsStatic ? document.Draft.InstanceStatics : document.Draft.Root.Properties, parameter, value);
                if (parameter.IsStatic) document.Draft.InstanceStaticsChanged = true;
                row.IsOverride = true;
                row.RefreshAppearance();
                RecordEdit(before, refresh: false, affectsShaders: document.Draft.InstanceStaticsChanged);
            }
        };
        row = new InstanceParameterRow(parameter, context);
        row.Initialize();
        return row;
    }

    // A property owner for the existing node editors, never added to the graph canvas.
    private sealed class InstanceParameterRow(MaterialInstanceParameters.Parameter parameter, MaterialGraphNodeContext context)
        : MaterialGraphNode(new(0, 0, "MaterialInstanceParameter", parameter.Kind == "Static mask"
            ? parameter.Template.GetProp<StructProperty>("ParameterValue").Properties.DeepClone() : parameter.Template.Properties.DeepClone()), context)
    {
        private readonly MaterialTexturePreview texturePreview = parameter.Kind == "Texture" ? new(context) : null;
        public bool IsOverride { get; set; } = parameter.IsOverride;
        public MaterialInstanceParameters.Parameter Parameter => parameter;
        public string Name => parameter.Name.Instanced;
        public string Kind => parameter.Kind;
        public string Source => IsOverride ? "Override" : "Inherited";
        public MaterialGraphPropertyEditor ValueEditor { get; private set; }

        internal override string PropertyLabel(string name) => parameter.Kind == "Static mask" ? name : Name;

        internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors()
        {
            if (parameter.Kind == "Static mask")
            {
                foreach (var channel in Node.Properties.OfType<BoolProperty>()) yield return new MaterialBoolEditor(this, channel);
                yield break;
            }
            var value = Node.Properties.GetProp<Property>("ParameterValue");
            ValueEditor = value switch
            {
                FloatProperty => new MaterialFloatEditor(this, value),
                BoolProperty => new MaterialBoolEditor(this, value),
                StructProperty { StructType: "LinearColor" } => new MaterialColorEditor(this, value),
                ObjectProperty => new MaterialTextureEditor(this, value, parameter.TextureClass),
                _ => null
            };
            if (ValueEditor != null) yield return ValueEditor;
        }

        internal override void RefreshAppearance()
        {
            if (texturePreview != null)
            {
                var reference = Node.Properties.GetProp<ObjectProperty>("ParameterValue")?.Value ?? 0;
                texturePreview.Refresh(reference == 0 ? null : Context.ResolveReference(Node, reference));
                Preview = reference == 0 ? null : texturePreview;
            }
            base.RefreshAppearance();
        }

        public override void Dispose()
        {
            texturePreview?.Dispose();
            base.Dispose();
        }
    }

    private void ResetInstanceParameter_Click(object sender, RoutedEventArgs e)
    {
        if (InstanceParameters.SelectedItem is not InstanceParameterRow row) return;
        var array = (row.Parameter.IsStatic ? document.Draft.InstanceStatics : document.Draft.Root.Properties)
            .GetProp<ArrayProperty<StructProperty>>(row.Parameter.ArrayName);
        if (array == null || !array.Any(p => p.GetProp<NameProperty>("ParameterName")?.Value == row.Parameter.Name)) return;
        var before = document.Snapshot();
        foreach (var parameter in array.Where(p => p.GetProp<NameProperty>("ParameterName")?.Value == row.Parameter.Name).ToArray())
            array.Remove(parameter);
        if (row.Parameter.IsStatic) document.Draft.InstanceStaticsChanged = true;
        RecordEdit(before, affectsShaders: document.Draft.InstanceStaticsChanged);
    }

    private void UpdateInstancePreview()
    {
        IMEPackage stage = null;
        try
        {
            using var stream = destination.SaveToStream(false);
            stream.Position = 0;
            stage = MEPackageHandler.OpenMEPackageFromStream(stream, destination.FilePath);
            var updated = MaterialInstanceParameters.Apply(stage.GetUExport(material.UIndex), document.Draft.Root.Properties,
                assets: document.Draft.Assets);
            if (instancePreview != null) retiredInstancePreviews.Add(instancePreview);
            instancePreview = stage;
            stage = null;
            if (displayedBuild != null) retiredBuilds.Add(displayedBuild);
            displayedBuild = null;
            previewMaterial = updated;
            previewCachesStale = true;
            previewError = null;
            ShowPreview(preserveCamera: true);
        }
        catch (Exception error) { previewError = error.Message; }
        finally { stage?.Dispose(); }
    }

    private void QueueInstancePreview()
    {
        pendingInstancePreview?.Abort();
        if (document.Draft.InstanceStaticsChanged) return;
        var editedDocument = document;
        // Spinning a value or dragging in the color picker can commit several edits in one dispatcher turn.
        pendingInstancePreview = Dispatcher.InvokeAsync(() =>
        {
            pendingInstancePreview = null;
            if (disposed || opening || document != editedDocument || document.Draft.InstanceStaticsChanged) return;
            UpdateInstancePreview();
            previewRevision = shaderRevision;
            previewAttempt = shaderRevision;
            RefreshPreviewStatus();
        }, DispatcherPriority.Background);
    }

    private void SaveInstance(bool copy)
    {
        if (!PackageWritesEnabled || opening || disposed) return;
        try
        {
            material = MaterialInstanceParameters.Apply(material, document.Draft.Root.Properties, copy ? MaterialName.Text : null,
                document.Draft.Assets);
            document.Dispose();
            document = new MaterialGraphDocument(material);
            undo.Clear();
            redo.Clear();
            dirty = false;
            ShowSaveTarget();
            RefreshNodes();
            ResetPackagePreview(keepSelection: true);
            UpdateInstancePreview();
            Status.Text = $"Applied {material.InstancedFullPath}. Save the package to keep it.";
            RefreshActions();
            RefreshPreviewStatus();
            MaterialChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception error) { Status.Text = error.Message; }
    }
}
