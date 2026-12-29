using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using FontAwesome5;
using LegendaryExplorer.Tools.LevelEditor;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorer.Tools.MaterialEditor.Expressions;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

public partial class MaterialGraphEditor
{
    private readonly PackageCache instanceParents = new();
    private readonly HashSet<int> navigationReadFrom = [];
    private IMEPackage instancePreview;
    private readonly List<IMEPackage> retiredInstancePreviews = [];
    private readonly List<InstanceParameterRow> instanceRows = [];
    private DispatcherOperation pendingInstancePreview;
    //whether an instance preview update is running (UpdateInstancePreviewAsync), and whether edits made meanwhile wait for another
    private bool updatingInstancePreview;
    private bool instancePreviewQueued;
    private MirrorPackage instancePreviewMirror;
    // the curve editor the rows' curves share
    private readonly MaterialCurveHost curveHost = new();
    // how long ago a time-varying instance's parameters were activated: its preview's material time
    private readonly MaterialCurveTimeline curveTimeline = new();

    private void RefreshInstanceParameters()
    {
        // (the rows' curve editor lets go of the one it's below, before the grid does, and is below its curve's new row once it's made)
        curveHost.Detach();
        InstanceParameters.ItemsSource = null;
        foreach (var row in instanceRows) row.Dispose();
        instanceRows.Clear();
        // (a time-varying instance's preview time is its timeline's, which plays and pauses it, so it has no material time toggle)
        bool timeVarying = document is { IsInstance: true } && MaterialInstanceParameters.IsTimeVarying(material);
        CurveTimelinePanel.Visibility = timeVarying ? Visibility.Visible : Visibility.Collapsed;
        MaterialTimeTools.Visibility = timeVarying ? Visibility.Collapsed : Visibility.Visible;
        RefreshInstanceNavigation();
        if (document is not { IsInstance: true }) return;
        instanceRows.AddRange(MaterialInstanceParameters.Read(material, document.Draft.Root.Properties, instanceParents, document.Draft.InstanceStatics)
            .Select(CreateInstanceParameterRow));
        InstanceParameters.ItemsSource = instanceRows;
        // (of the same instance: saving it reopens its document)
        curveHost.Restore(instanceRows.SelectMany(row => row.Editors.OfType<MaterialCurveEditor>()), material);
        RefreshCurveTimelineLength();
        RefreshResetInstanceParameterButton();
    }

    private void RefreshInstanceNavigation()
    {
        GoToParentButton.Tag = GoToBaseButton.Tag = null;
        navigationReadFrom.Clear();
        InstanceNavigation.Visibility = Visibility.Collapsed;
        if (document is not { IsInstance: true }) return;

        var targets = NavigateToMaterial == null ? null : MaterialInstanceParameters.NavigationTargets(material, instanceParents);
        var reference = targets != null ? targets.Reference : MaterialInstanceParameters.ParentReference(material, instanceParents);
        InstanceParent.Text = $"Parent: {reference?.InstancedFullPath ?? "None"}";
        if (targets == null) return;

        navigationReadFrom.UnionWith(targets.Chain.Cast<IEntry>().Append(reference)
            .Where(entry => entry?.FileRef == destination).Select(entry => entry.UIndex));
        if (reference == null) return;

        InstanceNavigation.Visibility = Visibility.Visible;
        Configure(GoToParentButton, ParentIcon, targets.Parent);
        GoToBaseButton.Visibility = targets.Base == null ? Visibility.Collapsed : Visibility.Visible;
        if (targets.Base != null) Configure(GoToBaseButton, BaseIcon, targets.Base);

        void Configure(Button button, ImageAwesome icon, ExportEntry target)
        {
            button.Tag = target;
            button.IsEnabled = target != null;
            bool external = target != null && target.FileRef != destination;
            var (glyph, brush) = MaterialClassAppearance.For(target);
            icon.Icon = external ? EFontAwesomeIcon.Solid_ExternalLinkAlt : glyph;
            icon.Foreground = brush;
            button.ToolTip = target != null
                ? $"Open {target.InstancedFullPath} (#{target.UIndex})" + (external ? $" in {Path.GetFileName(target.FileRef.FilePath)}" : "")
                : EffectsMaterialUser.Is(targets.Reference)
                    ? "Parent is an RvrEffectsMaterialUser, which cannot be edited in this tool yet. Go to the Base instead."
                    : "The parent could not be resolved or cannot be edited here.";
        }
    }

    private void GoToAncestor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ExportEntry target }) return;
        if (target.FileRef == destination)
        {
            NavigateToMaterial(target);
            return;
        }
        // The preview cache reads private copies from disk. Navigate in the shared, possibly edited package instead.
        try
        {
            using var package = MEPackageHandler.OpenMEPackage(target.FileRef.FilePath);
            var export = package.FindExport(target.InstancedFullPath);
            if (!MaterialGraphDocument.Supports(export))
                throw new InvalidOperationException($"{target.InstancedFullPath} is no longer available in {package.FilePath}.");
            NavigateToMaterial(export);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, "Material Editor", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // (its parameters' curves, inherited ones too, which play as the instance's: the preview's)
    private void RefreshCurveTimelineLength() => curveTimeline.SetCurvesLength(instanceRows.Select(row => row.CurveEndTime).DefaultIfEmpty().Max());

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
            Package = destination,
            Edit = (_, mutation, _, _) =>
            {
                if (disposed || opening || document != openedDocument || parameter.IsReadOnly) return;
                var before = document.Snapshot();
                mutation();
                if (parameter.IsStatic)
                {
                    Property value = parameter.Kind == MaterialInstanceParameters.ParameterKind.StaticMask
                        ? new StructProperty("StaticComponentMaskParameter", [..row.Node.Properties.OfType<BoolProperty>().Select(p => p.DeepClone())], "ParameterValue")
                        : row.Node.Properties.GetProp<Property>("ParameterValue");
                    MaterialInstanceParameters.Set(document.Draft.InstanceStatics, parameter, value);
                }
                // (the whole entry: a time-varying one's curve and timing are edited here too. Overriding may auto-activate it, which the row then shows)
                else if (MaterialInstanceParameters.SetEntry(document.Draft.Root.Properties, parameter,
                             new StructProperty(parameter.Template.StructType, row.Node.Properties.DeepClone())).GetProp<BoolProperty>("bAutoActivate") is { } activates)
                    row.Node.Properties.AddOrReplaceProp(activates.DeepClone());
                if (parameter.IsStatic) document.Draft.InstanceStaticsChanged = true;
                row.IsOverride = true;
                row.RefreshAppearance();
                if (row.Curve != null) RefreshCurveTimelineLength();
                RecordEdit(before, $"Edit parameter {parameter.Name}", refresh: false, affectsShaders: document.Draft.InstanceStaticsChanged);
            }
        };
        row = new InstanceParameterRow(parameter, context, curveHost);
        row.Initialize();
        return row;
    }

    // A property owner for the existing node editors, never added to the graph canvas.
    private sealed class InstanceParameterRow(MaterialInstanceParameters.Parameter parameter, MaterialGraphNodeContext context, MaterialCurveHost curveHost)
        : MaterialGraphNode(new(0, 0, "MaterialInstanceParameter", parameter.Kind == MaterialInstanceParameters.ParameterKind.StaticMask
            ? parameter.Template.GetProp<StructProperty>("ParameterValue").Properties.DeepClone() : parameter.Template.Properties.DeepClone()), context)
    {
        private readonly MaterialTexturePreview texturePreview = parameter.Kind == MaterialInstanceParameters.ParameterKind.Texture ? new(context) : null;
        public bool IsOverride { get; set; } = parameter.IsOverride;
        public bool IsEditable => !parameter.IsReadOnly;
        public string ReadOnlyReason => parameter.IsReadOnly ? "Unable to reconstruct the base material's graph; static parameters cannot be edited." : null;
        public MaterialInstanceParameters.Parameter Parameter => parameter;
        public string Name => parameter.Name.Instanced;
        public string Kind => MaterialInstanceParameters.DisplayName(parameter.Kind);
        public string Source => IsOverride ? "Override" : "Inherited";
        public MaterialGraphPropertyEditor ValueEditor { get; private set; }
        /// <summary>Its value's editors: the value's, or a static component mask's channels'</summary>
        public IReadOnlyList<MaterialGraphPropertyEditor> ValueEditors { get; private set; } = [];
        /// <summary>A time-varying entry's curve, if it has one; null otherwise</summary>
        public MaterialCurveEditor Curve { get; private set; }
        /// <summary>How the curve plays, shown with its curve editor: its timing's editors, in groups that are kept together</summary>
        public IReadOnlyList<IReadOnlyList<MaterialGraphPropertyEditor>> Playback { get; private set; } = [];

        /// <summary>How long after it's activated its curve has played through, as the preview plays it; 0 if it has no curve, or no keys</summary>
        public float CurveEndTime
        {
            get
            {
                if (Curve == null) return 0;
                var entry = new StructProperty(parameter.Template.StructType, Node.Properties);
                var game = Context.Package?.Game ?? parameter.Package.Game;
                return (parameter.Kind == MaterialInstanceParameters.ParameterKind.Vector
                    ? TimeVaryingParameter<System.Numerics.Vector3>.Read(Name, entry, game)?.EndTime
                    : TimeVaryingParameter<float>.Read(Name, entry, game)?.EndTime) ?? 0;
            }
        }

        internal override string PropertyLabel(string name) => parameter.Kind == MaterialInstanceParameters.ParameterKind.StaticMask ? name :
            TimingLabels.TryGetValue(name, out string label) ? label : "Value";

        // A time-varying instance's scalar or vector entry's timing, in the groups it's shown in (UMaterialInstanceTimeVarying: once it's activated the curve
        // plays from OffsetTime after that, or from OffsetTime before the end of the instance's Duration; CycleTime loops it, and normalizes its time to 0–1)
        private static readonly (string Name, string Label)[][] Timing =
        [
            [("bAutoActivate", "Auto-activate")],
            [("CycleTime", "Cycle time"), ("bLoop", "Loop"), ("bNormalizeTime", "Normalize time")],
            [("OffsetTime", "Offset time"), ("bOffsetFromEnd", "From the end")]
        ];
        private static readonly Dictionary<string, string> TimingLabels =
            Timing.SelectMany(group => group).Append((Name: "ParameterValueCurve", Label: "Curve")).ToDictionary(field => field.Name, field => field.Label);

        internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors()
        {
            if (parameter.Kind == MaterialInstanceParameters.ParameterKind.StaticMask)
            {
                ValueEditors = [..Node.Properties.OfType<BoolProperty>().Select(channel => new MaterialBoolEditor(this, channel))];
                return ValueEditors;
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
            if (ValueEditor != null) ValueEditors = [ValueEditor];
            // (only an entry with a curve plays: a texture's has none, and the game uses its value whatever its timing says)
            if (Node.Properties.GetProp<StructProperty>("ParameterValueCurve") is not { } curve) return ValueEditors;
            Curve = new MaterialCurveEditor(this, curve, Name, $"{parameter.Kind}:{Name}", curveHost);
            Playback = [..Timing.Select(group => (IReadOnlyList<MaterialGraphPropertyEditor>)[..group.Select(field => Node.Properties.GetProp<Property>(field.Name))
                .Select<Property, MaterialGraphPropertyEditor>(timing => timing switch
                {
                    FloatProperty number => new MaterialFloatEditor(this, number),
                    BoolProperty flag => new MaterialBoolEditor(this, flag),
                    _ => null
                }).OfType<MaterialGraphPropertyEditor>()])];
            return [..ValueEditors, Curve, ..Playback.SelectMany(group => group)];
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

    private void CurveTimelineReset_Click(object sender, RoutedEventArgs e) => curveTimeline.Reset();

    private void CurveTimelinePlay_Click(object sender, RoutedEventArgs e) => curveTimeline.IsPlaying = !curveTimeline.IsPlaying;

    private void CurveTimelineScrubber_DragStarted(object sender, DragStartedEventArgs e) => curveTimeline.IsScrubbing = true;

    private void CurveTimelineScrubber_DragCompleted(object sender, DragCompletedEventArgs e) => curveTimeline.IsScrubbing = false;

    private void InstanceRow_PreviewGotKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e) => ((ListBoxItem)sender).IsSelected = true;

    // A click in a value's drop-down (a color picker's popup, which is another window) is the drop-down's: one it leaves unhandled (its tabs') would
    // otherwise reach the row, which takes focus from the drop-down, closing it
    private void InstanceRow_MouseButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && PresentationSource.FromDependencyObject(source) != PresentationSource.FromVisual((System.Windows.Media.Visual)sender))
            e.Handled = true;
    }

    private void InstanceParameters_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshResetInstanceParameterButton();

    private void RefreshResetInstanceParameterButton()
    {
        if (ResetInstanceParameterButton == null) return;
        ResetInstanceParameterButton.IsEnabled = InstanceParameters.SelectedItem is not InstanceParameterRow { IsEditable: false };
    }

    private void ResetInstanceParameter_Click(object sender, RoutedEventArgs e)
    {
        if (InstanceParameters.SelectedItem is not InstanceParameterRow row || !row.IsEditable) return;
        var array = (row.Parameter.IsStatic ? document.Draft.InstanceStatics : document.Draft.Root.Properties)
            .GetProp<ArrayProperty<StructProperty>>(row.Parameter.ArrayName);
        if (array == null || !array.Any(p => p.GetProp<NameProperty>("ParameterName")?.Value == row.Parameter.Name)) return;
        var before = document.Snapshot();
        foreach (var parameter in array.Where(p => p.GetProp<NameProperty>("ParameterName")?.Value == row.Parameter.Name).ToArray())
            array.Remove(parameter);
        if (row.Parameter.IsStatic) document.Draft.InstanceStaticsChanged = true;
        RecordEdit(before, $"Reset parameter {row.Parameter.Name}", affectsShaders: document.Draft.InstanceStaticsChanged);
    }

    // For an instance below an effects user: what the user is previewed as (EffectsVariants' choice), the instance whose Parent is the user (the opened one
    // or one it inherits from, in its package), and the instance they were read for. effectsVariantsStale: read them again, as opening an export does.
    // effectsReadFrom: the package's exports they were read from, whose changes read them again (PackageChanged), by UIndex
    private EffectsMaterialUser.Variant effectsVariant;
    private ExportEntry effectsLink;
    private HashSet<int> effectsReadFrom = [];
    private ExportEntry effectsVariantsOf;
    private bool effectsVariantsStale;
    private bool updatingEffectsVariants;

    // Lists what the opened instance's effects user can be previewed as, read once for each instance opened (reread: again, as when the package changes).
    // The choice is kept while the same instance is open, otherwise it's the base material. One kept by reopening it is previewed again, as opening shows
    // it as it's saved; one kept by reading them again is previewed again if what it copied changed (RefreshStaleInstancePreview). Hidden for anything
    // else, and for an instance whose link to the user is in another file, as its preview's copy can't link it to another material
    private void RefreshEffectsVariants(bool reread = false)
    {
        var instance = document is { IsInstance: true } ? material : null;
        if (instance == effectsVariantsOf && !effectsVariantsStale && !reread) return;
        var kept = instance == effectsVariantsOf ? effectsVariant : null;
        effectsVariantsOf = instance;
        effectsVariantsStale = false;
        var found = instance == null ? null : EffectsMaterialUser.Find(instance, instanceParents);
        effectsLink = found is { Link: var link } && link.FileRef == instance.FileRef ? link : null;
        IReadOnlyList<EffectsMaterialUser.Variant> variants = effectsLink == null ? [] : EffectsMaterialUser.Variants(found.Value.User, instanceParents);
        effectsReadFrom = effectsLink == null ? [] : found.Value.Chain.Append(found.Value.User)
            .Append(EffectsMaterialUser.Multiplexor(found.Value.User, instanceParents)).Concat(variants.Select(v => v.Material))
            .Where(export => export?.FileRef == destination).Select(export => export.UIndex).ToHashSet();
        // (the same material: what's read again of another file is another object)
        effectsVariant = variants.FirstOrDefault(v => kept != null && v.IsEffect == kept.IsEffect &&
                             v.Material.InstancedFullPath.Equals(kept.Material.InstancedFullPath, StringComparison.OrdinalIgnoreCase) &&
                             v.Material.FileRef.FilePath.Equals(kept.Material.FileRef.FilePath, StringComparison.OrdinalIgnoreCase))
                         ?? variants.FirstOrDefault(v => !v.IsEffect) ?? variants.FirstOrDefault();
        updatingEffectsVariants = true;
        try
        {
            EffectsVariants.ItemsSource = variants;
            EffectsVariants.SelectedItem = effectsVariant;
        }
        finally { updatingEffectsVariants = false; }
        EffectsVariantPanel.Visibility = effectsLink != null ? Visibility.Visible : Visibility.Collapsed;
        if (effectsVariant is { IsEffect: true } && !reread) QueueInstancePreview();
    }

    // Previews the instance with its user drawn as the chosen material. Only the preview changes (and a level drawing it): the instance and its parameters
    // are the same whichever material the multiplexor swaps in
    private void EffectsVariant_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (updatingEffectsVariants || EffectsVariants.SelectedItem is not EffectsMaterialUser.Variant chosen || chosen == effectsVariant) return;
        effectsVariant = chosen;
        if (disposed || opening || document is not { IsInstance: true }) return;
        QueueInstancePreview();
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
        int request = openRequest;
        int revisionShown = shaderRevision;
        IMEPackage stage = null;
        string error = null;
        ExportEntry updated = null;
        updatingInstancePreview = true;
        instancePreviewQueued = false;
        RefreshPreviewState();
        try
        {
            // (drawing it uses its shader maps, and its parent's. Other files are read as its parents and effects were: what was read of them is brought in)
            instancePreviewMirror ??= new MirrorPackage(destination, shaderMaps: true, instanceParents, tracksChanges: true);
            var copy = (ExportEntry)instancePreviewMirror.Bring(material);
            // The draft's textures are brought in here, where the packages they're from are read.
            var properties = MaterialGraphBuild.InMirror(instancePreviewMirror, edited.Draft.Root.Properties, edited.Draft.Assets);
            // An effect chosen for its effects user: the instance linking to the user links to the material its multiplexor draws it as while that's on
            // instead. (With none it's drawn as its base material, as the game draws it)
            var (link, variant) = effectsVariant is { IsEffect: true } chosen
                ? (instancePreviewMirror.Bring(effectsLink).UIndex, instancePreviewMirror.Bring(chosen.Material).UIndex) : (0, 0);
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
                    if (variant != 0) (link == index ? updated : package.GetUExport(link)).WriteProperty(new ObjectProperty(variant, "Parent"));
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
            if (disposed || opening || request != openRequest || document != edited) return;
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
                if (queued && !opening && request == openRequest && document is { IsInstance: true, Draft.InstanceStaticsChanged: false })
                    _ = UpdateInstancePreviewAsync();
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
