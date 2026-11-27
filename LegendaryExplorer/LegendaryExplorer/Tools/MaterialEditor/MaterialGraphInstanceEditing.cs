using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LegendaryExplorer.Tools.LevelEditor;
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
    //whether an instance preview update is running (UpdateInstancePreviewAsync), and whether edits made meanwhile wait for another
    private bool updatingInstancePreview;
    private bool instancePreviewQueued;
    private MirrorPackage instancePreviewMirror;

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
            Edit = (_, mutation, _) =>
            {
                if (disposed || opening || document != openedDocument) return;
                var before = document.Snapshot();
                mutation();
                Property value = parameter.Kind == MaterialInstanceParameters.ParameterKind.StaticMask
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
        : MaterialGraphNode(new(0, 0, "MaterialInstanceParameter", parameter.Kind == MaterialInstanceParameters.ParameterKind.StaticMask
            ? parameter.Template.GetProp<StructProperty>("ParameterValue").Properties.DeepClone() : parameter.Template.Properties.DeepClone()), context)
    {
        private readonly MaterialTexturePreview texturePreview = parameter.Kind == MaterialInstanceParameters.ParameterKind.Texture ? new(context) : null;
        public bool IsOverride { get; set; } = parameter.IsOverride;
        public MaterialInstanceParameters.Parameter Parameter => parameter;
        public string Name => parameter.Name.Instanced;
        public string Kind => MaterialInstanceParameters.DisplayName(parameter.Kind);
        public string Source => IsOverride ? "Override" : "Inherited";
        public MaterialGraphPropertyEditor ValueEditor { get; private set; }

        internal override string PropertyLabel(string name) => parameter.Kind == MaterialInstanceParameters.ParameterKind.StaticMask ? name : Name;

        internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors()
        {
            if (parameter.Kind == MaterialInstanceParameters.ParameterKind.StaticMask)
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
                ObjectProperty => new MaterialTextureEditor(this, value, parameter.Requirement),
                _ => null
            };
            if (ValueEditor != null) yield return ValueEditor;
        }

        internal override void ReloadTexturePreview() => texturePreview?.Reload();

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

    /// <summary>
    /// Shows the instance with its draft's values. What it uses is brought into a mirror of the package (<see cref="MirrorPackage"/>), kept until what it
    /// copied changes (<see cref="PackageChanged"/>); each update previews a copy of that mirror, made here, and given the draft's values on another
    /// thread. One runs at a time: edits made meanwhile, and an apply's, are shown by another once it's shown. One that a static parameter's edit
    /// overtakes, or that's of a document since replaced, is dropped: that edit's compile, or that document's preview, shows it
    /// </summary>
    private async Task UpdateInstancePreviewAsync()
    {
        if (updatingInstancePreview)
        {
            instancePreviewQueued = true;
            return;
        }
        var edited = document;
        int revisionShown = shaderRevision;
        IMEPackage stage = null;
        string error = null;
        ExportEntry updated = null;
        updatingInstancePreview = true;
        instancePreviewQueued = false;
        RefreshPreviewState();
        try
        {
            // (drawing it uses its shader maps, and its parent's)
            instancePreviewMirror ??= new MirrorPackage(destination, shaderMaps: true, tracksChanges: true);
            var copy = (ExportEntry)instancePreviewMirror.Bring(material);
            // The draft's textures are brought in here, where the packages they're from are read.
            var properties = MaterialGraphBuild.InMirror(instancePreviewMirror, edited.Draft.Root.Properties, edited.Draft.Assets);
            int index = copy.UIndex;
            string filePath = instancePreviewMirror.Package.FilePath;
            using var stream = instancePreviewMirror.Package.SaveToStream(false);
            stream.Position = 0;
            stage = await Task.Run(() =>
            {
                var package = MEPackageHandler.OpenMEPackageFromStream(stream, filePath);
                try
                {
                    updated = MaterialInstanceParameters.Apply(package.GetUExport(index), properties);
                    return package;
                }
                catch
                {
                    package.Dispose();
                    throw;
                }
            });
        }
        catch (Exception e) { error = e.Message; }
        updatingInstancePreview = false;
        // Edits made meanwhile (or an apply's, which replaces the document) are shown by the next, once this one's is: it's newer than what's shown, so
        // a drag shows its values as it goes
        bool queued = instancePreviewQueued;
        try
        {
            if (disposed || document != edited) return;
            if (edited.Draft.InstanceStaticsChanged || shaderRevision != revisionShown) return;
            previewRevision = previewAttempt = revisionShown;
            previewError = error;
            if (stage == null) return;
            if (instancePreview != null) retiredInstancePreviews.Add(instancePreview);
            instancePreview = stage;
            stage = null;
            if (displayedBuild != null) retiredBuilds.Add(displayedBuild);
            displayedBuild = null;
            previewMaterial = updated;
            previewCachesStale = true;
            ShowPreview(preserveCamera: true);
        }
        catch (Exception e) { previewError = e.Message; }
        finally
        {
            stage?.Dispose();
            if (!disposed)
            {
                RefreshPreviewStatus();
                if (queued && document is { IsInstance: true, Draft.InstanceStaticsChanged: false }) _ = UpdateInstancePreviewAsync();
            }
        }
    }

    //the mirror instance previews are made from (UpdateInstancePreviewAsync), which is the opened instance's. A running update has finished with it
    private void ReleaseInstancePreviewMirror()
    {
        instancePreviewMirror?.Dispose();
        instancePreviewMirror = null;
        instancePreviewQueued = false;
    }

    //when another tool, or an apply, changes or removes what the instance preview's mirror copied, it's made again, and previews again
    //exportChanges: the package's changes to its exports
    private void RefreshStaleInstancePreview(IEnumerable<PackageUpdate> exportChanges)
    {
        if (instancePreviewMirror == null || !exportChanges.Any(update => instancePreviewMirror.IsBehind(update.Index)))
            return;
        ReleaseInstancePreviewMirror();
        if (document is { IsInstance: true }) QueueInstancePreview();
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
            _ = UpdateInstancePreviewAsync();
        }, DispatcherPriority.Background);
    }

    /// <param name="newName">Where to make a new instance (<see cref="NewExportPath.Parse"/>); null to save this one</param>
    private void SaveInstance(string newName)
    {
        if (opening || disposed) return;
        try
        {
            if (newName == null) document.ThrowIfSourceChanged(material);
            var saved = MaterialInstanceParameters.Apply(material, document.Draft.Root.Properties, newName,
                document.Draft.Assets);
            ReleaseInstancePreviewMirror();
            if (ReopenApplied(saved) is not { } reopened) return;
            document.Dispose();
            document = reopened;
            // The same instance's users are the same: only a new one needs the package searched again.
            if (saved != material) ResetPackagePreview(keepSelection: true);
            var source = material;
            material = saved;
            //(a new one is the package's own)
            if (saved != source) CopyOnly = false;
            ClearHistory();
            ShowSaveTarget();
            RefreshNodes();
            _ = UpdateInstancePreviewAsync();
            Status.Text = $"Applied {material.InstancedFullPath}. {AppliedHint}";
            RefreshActions();
            RefreshPreviewStatus();
            MaterialChanged?.Invoke(this, EventArgs.Empty);
            Applied?.Invoke(this, new(source, saved));
        }
        catch (Exception error)
        {
            Status.Text = error.Message;
            RefreshActions();
        }
    }
}
