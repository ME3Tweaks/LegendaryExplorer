using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using LegendaryExplorer.SharedUI;
using LegendaryExplorer.Tools.LevelEditor;
using LegendaryExplorer.Tools.AssetDatabase;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Shaders;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// Edits a material's expression graph or an instance's parameters, with a preview, and saves it to its package. <see cref="MaterialEditorWindow"/> hosts it
/// </summary>
public partial class MaterialGraphEditor : UserControl, IDisposable, INotifyPropertyChanged
{
    //null while nothing is open
    private IMEPackage destination;
    private MaterialGraphDocument document;
    private ExportEntry material;
    private readonly AssetPreviewScene preview = new(gameShadersOnly: true);
    private MaterialGraphTexturePreviews texturePreviews;
    private readonly ImportedTextureCache importedTextures = new();
    //the other files' assets picked for the draft, each copied once into a package of its own, which previews, builds and applies read
    private readonly AssetPackages assetPackages;
    //the files the package imports from, kept open for its builds (MaterialGraphBuild.CompileAsync), which run one at a time
    private readonly PackageCache loadedFiles = new();
    private readonly Stack<GraphEdit> undo = [];
    private readonly Stack<GraphEdit> redo = [];
    //what's edited with a color picker while it's open is one step, which each of its edits after the first revises
    private readonly ColorPickerEdits pickers;
    //the picker's edit that made the last step, if one did, and that step
    private object pickerEdit;
    private GraphEdit pickerStep;
    private IReadOnlyList<PaletteItem> paletteItems = [];
    private MEGame paletteGame;
    private readonly HashSet<MEGame> declinedAssetDatabasePrompts = [];
    private MaterialGraphDocument.State moveStart;
    private MaterialGraphDocument.State resizeStart;
    private MaterialGraphBuild displayedBuild;
    private readonly List<MaterialGraphBuild> retiredBuilds = [];
    private CancellationTokenSource cancellation;
    private ExportEntry previewMaterial;
    private PreviewShape previewShape;
    private bool draggingScreenSplit;
    private double screenSplitGrabOffset;
    private int revision;
    private int shaderRevision;
    private int previewRevision;
    //the shader revision the preview last compiled or failed to: a graph that doesn't compile isn't retried until it's edited
    private int previewAttempt = -1;
    //why the last preview compile failed, shown on the preview until one succeeds
    private string previewError;
    //the last failed build's errors with nodes, by node id, shown on them until a build succeeds
    private Dictionary<int, string> nodeErrors = [];
    //a preview compile waits for the dispatcher to go idle, so that one compiles a burst of edits
    private bool previewQueued;
    //a save waits for the preview compile it cancelled to stop
    private bool saveWaiting;
    private Task runningBuild = Task.CompletedTask;
    //waits for a build to stop (StopBuildAsync): meanwhile nothing compiles or saves
    private int holds;
    //the latest OpenAsync or CloseAsync: one that's overtaken while it waits for a build to stop gives way
    private int openRequest;
    //the opened graph is arranged and framed once its nodes have been measured: on load, or once it's laid out
    private bool arrangePending;
    //the preview's context holds what it read from another package's files, let go with the next preview
    private bool previewCachesStale;
    private bool saving;
    private bool updatingGraph;
    private bool disposed;
    private bool opening;
    private ExportEntry openingMaterial;
    private bool initialPreviewPending;

    /// <summary>The material being edited: null while nothing is open, or for a new material until it's saved</summary>
    public ExportEntry Material => material;
    public bool IsDirty => document != null && HasUnsavedEdits;
    public bool CanUndo => undo.Count != 0;
    public bool CanRedo => redo.Count != 0;
    public IEnumerable<string> UndoDescriptions => undo.Select(edit => edit.Description);
    public IEnumerable<string> RedoDescriptions => redo.Select(edit => edit.Description);
    private const string NothingOpenText = "Select a material, or create one from the Material menu.";
    public bool CanAutoLayout => document is { GraphAvailable: true } && Nodes.Count > 1;
    public event PropertyChangedEventHandler PropertyChanged;
    internal bool CanSaveCopy => SaveCopyButton.IsEnabled;
    internal bool IsOpening => opening;
    internal ExportEntry OpeningMaterial => opening ? openingMaterial : null;
    /// <summary>Whether it's compiling: <see cref="StopAsync"/> stops that</summary>
    public bool IsBuilding => cancellation != null;
    /// <summary>Whether it's saving, or waiting for a preview compile to stop to save: closing then would stop the save</summary>
    internal bool IsSaving => saving || saveWaiting;
    /// <summary>Raised when another material is opened, or when a save makes the edited material another export</summary>
    public event EventHandler MaterialChanged;
    /// <summary>Raised once a save has written a material or instance to the package: in place, as a copy, or as a new one</summary>
    internal event EventHandler<MaterialApplied> Applied;
    /// <summary>
    /// Raised when what the opened material is drawn as changes (<see cref="MaterialPreview"/>): a level showing it (<see cref="PreviewsInLevel"/>) draws
    /// it so in place of the material
    /// </summary>
    internal event EventHandler<MaterialPreview> PreviewChanged;

    /// <summary>
    /// Whether a level draws the preview (<see cref="PreviewChanged"/>), so preview compiles make the shaders the Level Editor draws with
    /// (<see cref="MaterialGraphBuildScope.LevelPreview"/>), not only those of the editor's own preview: a level's meshes have light-maps and lights, and decals
    /// their own vertex factory
    /// </summary>
    internal bool PreviewsInLevel { get; set; }

    /// <summary>
    /// Whether the opened material is saved only as a new one, as a stock material is: its host's (a copy of a material that isn't the package's to change).
    /// Set before it's opened. Once it's saved as a new one, which is the package's own, the editor clears it
    /// </summary>
    internal bool CopyOnly { get; set; }

    /// <summary>What a save says keeps what it wrote: saving the package, unless its host keeps it otherwise</summary>
    internal string AppliedHint { get; set; } = "Save the package to keep it.";

    /// <summary>Where a new material, or a copy of one saved only as a new one, goes by default; null for the editor's own default</summary>
    internal string NewExportPackage { get; set; }

    /// <summary>Throws why a new material or instance can't be at a path (Package.Name) besides the editor's own checks, as its host has it: null for none</summary>
    internal Action<string> CheckNewExport { get; set; }

    /// <summary>Opens another material or instance when the user navigates to an ancestor from an instance; null for hosts that don't leave the opened material</summary>
    internal Action<ExportEntry> NavigateToMaterial { get; set; }

    //the last raised PreviewChanged's
    private MaterialPreview raisedPreview = new(null, null);

    public ObservableCollection<MaterialGraphNode> Nodes { get; } = [];
    public ObservableCollection<MaterialGraphNode> SelectedNodes { get; } = [];
    public ObservableCollection<MaterialGraphWire> Connections { get; } = [];
    public ICommand UndoCommand { get; }
    public ICommand RedoCommand { get; }
    public ICommand AutoLayoutCommand { get; }
    public ICommand ConnectCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand RemoveConnectionCommand { get; }
    public ICommand CuttingStartedCommand { get; }
    public ICommand CuttingCompletedCommand { get; }
    public ICommand MoveStartedCommand { get; }
    public ICommand MoveCompletedCommand { get; }
    public ICommand DeleteNodeCommand { get; }
    public ICommand DuplicateNodeCommand { get; }
    public ICommand CopyNodeCommand { get; }
    public ICommand CutNodeCommand { get; }
    public ICommand InsertExpressionOnWireCommand { get; }
    public ICommand ConvertNodeCommand { get; }

    public MaterialGraphEditor()
    {
        UndoCommand = new RelayCommand(count => Undo(count as int? ?? 1));
        RedoCommand = new RelayCommand(count => Redo(count as int? ?? 1));
        // Each checks that it can run when it's run: what's enabled is bound to properties (CanAutoLayout, MaterialGraphNode.IsExpression).
        AutoLayoutCommand = new GenericCommand(AutoLayout);
        ConnectCommand = new RelayCommand(Connect);
        DisconnectCommand = new RelayCommand(Disconnect);
        RemoveConnectionCommand = new RelayCommand(RemoveConnection);
        CuttingStartedCommand = new GenericCommand(BeginCutting);
        CuttingCompletedCommand = new GenericCommand(CompleteCutting);
        MoveStartedCommand = new GenericCommand(() => moveStart = document.Snapshot());
        MoveCompletedCommand = new GenericCommand(CompleteMove);
        DeleteNodeCommand = new RelayCommand(value => DeleteNodes(TargetNodesFor(value)));
        DuplicateNodeCommand = new RelayCommand(value => DuplicateNodes(TargetNodesFor(value)));
        CopyNodeCommand = new RelayCommand(value => CopyNodes(TargetNodesFor(value)));
        CutNodeCommand = new RelayCommand(value => CutNodes(TargetNodesFor(value)));
        InsertExpressionOnWireCommand = new RelayCommand(OpenInsertOnWireFromMenu);
        ConvertNodeCommand = new RelayCommand(ConvertNode);

        LoadPaletteItems(MEGame.LE3);
        assetPackages = new(preview.Context);
        InitializeComponent();
        GraphUnavailableText.Text = MaterialGraphDocument.GraphUnavailableMessage;
        ConfigureCanvasGestures();
        Root.DataContext = this;
        // The canvas pans while the mouse is captured within it and near its edge (a drag's). A node's drop-down (a color picker's) captures it from its
        // popup, which counts as within: that's not a drag, so the canvas doesn't pan while it's open
        Canvas.IsMouseCaptureWithinChanged += (_, _) => Canvas.DisableAutoPanning = Canvas.IsMouseCaptureWithin && Mouse.Captured is DependencyObject captured &&
            PresentationSource.FromDependencyObject(captured) is { } source && source != PresentationSource.FromVisual(Canvas);
        // Nodify raises SelectionChanged before synchronizing the bound SelectedItems list.
        SelectedNodes.CollectionChanged += (_, _) =>
        {
            if (!updatingGraph) RefreshInspector();
        };
        pickers = new ColorPickerEdits(this);
        PreviewViewer.Context = preview.Context;
        preview.Context.UpdateScene += Preview_UpdateScene;
        CurveTimelinePanel.DataContext = curveTimeline;
        RefreshPalette();
        Loaded += (_, _) =>
        {
            PreviewViewer.SetShouldRender(true);
            ArrangeOpenedGraph();
        };
    }

    private void LoadPaletteItems(MEGame game)
    {
        if (paletteGame == game && paletteItems.Count > 0) return;
        paletteGame = game;
        expressionPinCounts?.Clear();
        paletteItems = GlobalUnrealObjectInfo.GetNonAbstractDerivedClassesOf("MaterialExpression", game)
            .Where(c => (MaterialShaderCompiler.HasExpressionTranslator(c.ClassName) || c.ClassName == MaterialGraphDocument.CommentClassName) &&
                        MaterialGraphNodeFactory.HasExpressionType(c.ClassName))
            .Select(c => new PaletteItem(c.ClassName, MaterialGraphNode.ShortName(c.ClassName))).OrderBy(c => c.Title).ToArray();
        if (Palette != null) RefreshPalette();
    }

    /// <param name="Persisted">Whether it changes what's saved</param>
    private sealed record GraphEdit(MaterialGraphDocument.State State, string Description, bool AffectsShaders, bool Persisted);
    private sealed record PaletteItem(string ClassName, string Title);

    /// <summary>
    /// Opens <paramref name="source"/>, a material in <paramref name="package"/>, or a new material of <paramref name="newClass"/> when it's null, in
    /// place of what's open, whose edits are dropped: the host asks first. Waits for a build to stop. False when another open overtook it meanwhile.
    /// Throws if the material can't be opened, which leaves what's open as it was
    /// </summary>
    /// <param name="newProperties">For a new material: the properties it starts with, or null for none</param>
    internal Task<bool> OpenAsync(IMEPackage package, ExportEntry source, string newClass = null, PropertyCollection newProperties = null)
    {
        ArgumentNullException.ThrowIfNull(package);
        return SwitchAsync(package, source, () => new MaterialGraphDocument(source, newClass ?? source?.ClassName, newProperties, package.Game));
    }

    /// <summary>Closes what's open, dropping its edits, as <see cref="OpenAsync"/> replaces it, and shows <paramref name="message"/> in its place if given</summary>
    internal async Task<bool> CloseAsync(string message = null)
    {
        if (!await SwitchAsync(null, null, null)) return false;
        if (message != null) Empty.Text = message;
        return true;
    }

    /// <summary>Stops the running build, if any, and waits for it to stop</summary>
    internal Task StopAsync() => StopBuildAsync();

    private async Task<bool> SwitchAsync(IMEPackage package, ExportEntry source, Func<MaterialGraphDocument> open)
    {
        if (disposed) return false;
        int request = ++openRequest;
        var opened = await LoadDocumentAsync(open, package, source, request);
        if (request != openRequest || disposed)
        {
            opened?.Dispose();
            return false;
        }

        if (displayedBuild != null) retiredBuilds.Add(displayedBuild);
        displayedBuild = null;
        if (instancePreview != null) retiredInstancePreviews.Add(instancePreview);
        instancePreview = null;
        document?.Dispose();
        document = opened;
        material = source;
        // (a time-varying instance's curves play from its opening)
        curveTimeline.Reset();
        if (package != destination)
        {
            //(the nodes using its thumbnails go with RefreshNodes, below)
            texturePreviews?.Dispose();
            texturePreviews = package == null ? null : new(package);
            destination = package;
            previewCachesStale = true;
        }
        if (package != null) LoadPaletteItems(package.Game);
        previewMaterial = source;
        ClearHistory();
        // Inherited values are read again from the parents' files, which may have changed since.
        instanceParents.ReleasePackages();
        // (what its effects user can be drawn as may be from those files)
        effectsVariantsStale = true;
        loadedFiles.ReleasePackages();
        ReleaseInstancePreviewMirror();
        moveStart = null;
        resizeStart = null;
        revision++;
        shaderRevision++;
        //a new material has nothing to show until it's compiled
        previewRevision = shaderRevision;
        previewAttempt = -1;
        previewError = null;
        nodeErrors = [];
        arrangePending = document != null && !document.IsInstance && document.GraphAvailable;

        CloseQuickAdd();
        CancelWireDrag();
        cuttingBatch = null;
        bool isOpen = document != null;
        Empty.Text = NothingOpenText;
        Root.Visibility = isOpen ? Visibility.Visible : Visibility.Collapsed;
        Empty.Visibility = isOpen ? Visibility.Collapsed : Visibility.Visible;
        bool instance = document?.IsInstance == true;
        bool graphUnavailable = isOpen && !instance && !document.GraphAvailable;
        InstancePanel.Visibility = instance ? Visibility.Visible : Visibility.Collapsed;
        GraphPanel.Visibility = GraphTools.Visibility =
            instance ? Visibility.Collapsed : Visibility.Visible;
        GraphHint.Visibility = instance || graphUnavailable ? Visibility.Collapsed : Visibility.Visible;
        GraphUnavailablePanel.Visibility = graphUnavailable ? Visibility.Visible : Visibility.Collapsed;
        GraphGrid.Visibility = Canvas.Visibility = graphUnavailable ? Visibility.Collapsed : Visibility.Visible;
        UpdatePaletteColumn();
        InspectorPanel.Visibility = instance ? Visibility.Collapsed : Visibility.Visible;
        InspectorSplitter.Visibility = instance ? Visibility.Collapsed : Visibility.Visible;
        InspectorRowDefinition.Height = instance ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        InspectorRowDefinition.MinHeight = instance ? 0 : 200;
        if (isOpen)
        {
            ShowSaveTarget();
            PaletteExpander.IsEnabled = PalettePanel.IsEnabled = GraphTools.IsEnabled = Canvas.IsEnabled = DetailsSections.IsEnabled = document.GraphAvailable;
        }
        RefreshNodes();
        RefreshActions();
        ShowGraphStatus();
        initialPreviewPending = isOpen;
        ResetPackagePreview();
        var shape = document?.IsMaterialEffect == true ? ScreenShape
            : document?.IsDecal == true ? PlaneShape
            : SphereShape;
        shape.IsChecked = true;
        if (isOpen)
        {
            // Let WPF measure, arrange and paint the graph before creating a preview or staging a compile.
            QueueInitialPreview(request);
        }
        else ShowPreview();
        RefreshPreviewStatus();
        // Once the canvas has made the nodes' containers.
        if (arrangePending && IsLoaded) Dispatcher.InvokeAsync(ArrangeOpenedGraph, DispatcherPriority.Loaded);
        RaisePreviewChanged();
        MaterialChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void QueueInitialPreview(int request) => Dispatcher.InvokeAsync(() =>
    {
        if (disposed || request != openRequest || opening) return;
        initialPreviewPending = false;
        ShowPreview();
        QueuePreviewCompile();
        RefreshPreviewStatus();
    }, DispatcherPriority.Background);

    private async Task<MaterialGraphDocument> LoadDocumentAsync(Func<MaterialGraphDocument> open, IMEPackage package, ExportEntry source, int request)
    {
        opening = open != null;
        openingMaterial = opening ? source : null;
        Loading.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        LoadingText.Text = source == null ? "Creating material graph…" : $"Loading {source.ObjectName.Instanced}…";
        Root.IsEnabled = !opening;
        pendingInstancePreview?.Abort();
        pendingInstancePreview = null;
        ClearPreview();
        RefreshPreviewState();
        bool loaded = false;
        try
        {
            await StopBuildAsync();
            if (request != openRequest || disposed || open == null) return null;
            // Paint the selection and loading feedback even when the archive is already warm.
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (request != openRequest || disposed) return null;
            if (package != null) await MaterialGraphDocument.PreloadArchiveAsync(package.Game);
            if (request != openRequest || disposed) return null;
            // The source package remains on its owning thread; only immutable archive data is preloaded off-thread.
            var result = open();
            loaded = true;
            return result;
        }
        catch when (request != openRequest || disposed) { return null; }
        finally
        {
            if (request == openRequest)
            {
                opening = false;
                openingMaterial = null;
                Root.IsEnabled = true;
                Loading.Visibility = Visibility.Collapsed;
                if (!loaded && open != null && !disposed)
                {
                    if (initialPreviewPending) QueueInitialPreview(request);
                    else
                    {
                        if (document != null)
                        {
                            ShowPreview();
                            if (document.IsInstance && !document.Draft.InstanceStaticsChanged && IsDirty) QueueInstancePreview();
                        }
                        QueuePreviewCompile();
                    }
                    RefreshPreviewStatus();
                }
            }
        }
    }

    /// <summary>
    /// Stops the running build, if any, and waits for it to stop, which is soon: it's cancelled. Meanwhile the graph can't be edited, and nothing else
    /// compiles or saves
    /// </summary>
    private async Task StopBuildAsync()
    {
        if (cancellation == null) return;
        holds++;
        IsEnabled = false;
        try
        {
            cancellation.Cancel();
            await runningBuild;
        }
        finally
        {
            if (--holds == 0) IsEnabled = true;
        }
        //when it stays open, a preview compile it stopped (a switch compiles the new graph's)
        QueuePreviewCompile();
        RefreshPreviewStatus();
    }

    //whether a save can write it in place: it was opened from the package, isn't stock, and its host doesn't save it only as a copy
    private bool CanApplyInPlace(MaterialGraphDocument opened) => opened.HasSource && !opened.IsStock && !CopyOnly;

    private void ShowSaveTarget()
    {
        SaveCopyButton.Content = document.IsInstance ? "Save as New Instance" : material == null ? "Create Material" : "Save as New Material";
        ApplyButton.Visibility = CanApplyInPlace(document) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ArrangeOpenedGraph()
    {
        if (!arrangePending || document == null) return;
        arrangePending = false;
        if (document.IsStock || document.Unarranged) ArrangeGraph();
        else if (document.HasSource) PositionAuthoredOutput();
        FrameGraph();
    }

    private void RefreshNodes(int? selectedId = null) =>
        RefreshNodes(selectedId.HasValue ? [selectedId.Value] : null);

    private void RefreshNodes(IEnumerable<int> selectedIds)
    {
        var idsToSelect = selectedIds?.ToArray() ?? SelectedNodes.Select(n => n.Node.Id).ToArray();
        updatingGraph = true;
        Connections.Clear();
        foreach (var old in Nodes) old.Dispose();
        Nodes.Clear();
        SelectedNodes.Clear();
        RefreshInstanceParameters();
        RefreshEffectsVariants();
        if (document == null || document.IsInstance || !document.GraphAvailable)
        {
            updatingGraph = false;
            PropertyChanged?.Invoke(this, new(nameof(CanAutoLayout)));
            RefreshInspector();
            return;
        }
        var context = new MaterialGraphNodeContext((node, reference) => document.GetReference(node, reference, destination),
            texturePreviews.GetAsync, Dispatcher)
        {
            Edit = EditNode,
            EditStructure = EditNodeStructure,
            EditCustomCode = OpenCustomCodeDialog,
            ResolveInputHlslType = input => MaterialGraphInputTypes.InferHlslType(document.Draft, input,
                (node, reference) => document.GetReference(node, reference, destination)),
            PickAsset = PickTexture,
            RegisterAsset = asset => document.RegisterAsset(asset, destination),
            Package = destination
        };
        // In the draft's order: the output node is first (ArrangeGraph, PositionAuthoredOutput).
        var ordered = document.Draft.AllNodes.Select(node => MaterialGraphNodeFactory.Create(node, context)).ToArray();
        var views = ordered.ToDictionary(view => view.Node.Id);

        foreach (var view in ordered)
        {
            foreach (var pin in view.Inputs)
            {
                var input = pin.Input;
                if (input.Source == 0 || !views.TryGetValue(input.Source, out var from)) continue;
                var output = from.GetOutput(input.OutputIndex, input.Mask);
                if (output == null)
                {
                    from.OutputError = $"{from.Title} has no declared output for index {input.OutputIndex}, mask {input.Mask} " +
                        $"(connected to {view.Title}.{input.Label}).";
                    continue;
                }
                output.IsConnected = pin.IsConnected = true;
                Connections.Add(new(output, pin));
            }
        }

        foreach (var view in ordered) Nodes.Add(view);
        ShowNodeErrors();
        foreach (int id in idsToSelect)
            if (views.TryGetValue(id, out var selected))
                SelectedNodes.Add(selected);
        updatingGraph = false;
        PropertyChanged?.Invoke(this, new(nameof(CanAutoLayout)));
        RefreshInspector();
    }

    /// <summary>
    /// Takes in changes made to the package, by another tool or an apply: the instance preview is made again if what it copied changed; a thumbnail read
    /// from an export that changed is read again; and when one of those, or a texture, is added, renamed or removed (which can change what's at a path a
    /// thumbnail is found by), the graph's and instance's thumbnails are found again, in place, without remaking the graph
    /// </summary>
    internal void PackageChanged(IEnumerable<PackageUpdate> updates)
    {
        if (disposed || destination == null) return;
        if (updates.Any(update => update.Change.HasFlag(PackageChange.Entry) && navigationReadFrom.Contains(update.Index)))
            RefreshInstanceNavigation();
        // What a reference can be chosen from: the package's imports and exports, by path and class
        if (updates.Any(update => update.Change.HasFlag(PackageChange.Entry) &&
                (update.Change.HasFlag(PackageChange.Add) || update.Change.HasFlag(PackageChange.Remove) || update.Change.HasFlag(PackageChange.Header))))
            foreach (var editor in Nodes.SelectMany(view => view.MadePaneEditors).OfType<MaterialObjectEditor>()) editor.ForgetEntries();
        var changes = updates.Where(update => update.Change.HasFlag(PackageChange.Export)).ToList();
        // (the opened instance's effects user, its multiplexor or an effect's material may have changed, or been removed)
        if (changes.Any(update => effectsReadFrom.Contains(update.Index))) RefreshEffectsVariants(reread: true);
        RefreshStaleInstancePreview(changes);
        if (texturePreviews == null || changes.Count == 0) return;
        bool forgotten = texturePreviews.Forget(changes.Select(update => update.Index));
        if (!forgotten && !changes.Any(update => update.Change.HasFlag(PackageChange.Remove) || (update.Change.HasFlag(PackageChange.Add) ||
                update.Change.HasFlag(PackageChange.Header)) && destination.GetEntry(update.Index) is ExportEntry export &&
                (export.IsTexture() || export.ClassName == "TextureCube"))) return;
        foreach (var view in Nodes) view.ReloadTexturePreview();
        foreach (var row in instanceRows) row.ReloadTexturePreview();
    }

    private void ShowNodeErrors()
    {
        foreach (var view in Nodes) view.Error = nodeErrors.GetValueOrDefault(view.Node.Id) ?? view.OutputError;
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e) => RefreshPalette();

    private void RefreshPalette()
    {
        if (Palette == null) return;
        Palette.ItemsSource = FilterExpressionItems(Search.Text, null).ToArray();
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (Palette.SelectedItem is not PaletteItem item) return;
        var old = document.Snapshot();
        var node = document.Add(item.ClassName, Canvas.ViewportLocation + new Vector(65, 55) / Math.Max(Canvas.ViewportZoom, 0.01));
        RecordEdit(old, $"Add {item.Title}", node.Id, affectsShaders: !node.IsComment);
        if (node.IsComment) BeginRenaming(node);
    }

    private void Connect(object value)
    {
        // Nodify 7.3 sends a ValueTuple, despite its XML documentation describing Tuple.
        if (value is not ITuple { Length: 2 } pair || pair[0] is not MaterialGraphPin a || !IsCurrentPin(a))
            return;

        // (a drag that grabbed a wire's end moves that end, rather than making a new wire)
        if (wireReconnectActive is { } reconnect)
        {
            CompleteWireReconnect(reconnect, pair[1] as MaterialGraphPin);
            return;
        }

        // (a pin dragged to nothing: the list of expressions to make there, wired to it)
        if (pair[1] == null)
        {
            HandleEmptyCanvasConnection(a);
            return;
        }

        if (pair[1] is not MaterialGraphPin b || !IsCurrentPin(b)) return;

        // (an input's wire dragged from it onto another input moves there)
        if (a.IsInput && b.IsInput && a != b && a.Input.Source != 0)
        {
            MoveInputConnection(a, b);
            return;
        }

        var input = a.Input != null ? a : b;
        var output = input == a ? b : a;
        if (input.Input == null || output.Input != null || output.Owner == input.Owner || WouldCycle(input.Owner, output.Owner))
        {
            Status.Text = "Connect an output to an input without creating a cycle.";
            return;
        }

        if (RejectUnsupportedDirectOutput(input.Input, output))
            return;

        if (input.Input.Source == output.Owner.Node.Id &&
            (input.Input.IsDirectReference ||
             (input.Input.OutputIndex == output.Index && input.Input.Mask == output.Mask &&
              input.Input.Value?.GetProp<Property>("UseConstant") is not (BoolProperty { Value: true } or IntProperty { Value: not 0 }))))
            return;

        var before = document.Snapshot();
        MaterialGraphDocument.Connect(input.Input, output.Owner.Node.Id, output.Index, output.Mask, document.Game);
        RecordEdit(before, $"Connect {output.Owner.Title} to {PinName(input)}", input.Owner.Node.Id);
    }

    private static bool IsSupportedDirectOutput(MaterialGraphPin output) =>
        output.Index == 0 && (!output.Owner.HasChannelOutputs || output.Mask is 0 or 7);

    private bool RejectUnsupportedDirectOutput(MaterialGraphDocument.Input input, MaterialGraphPin output)
    {
        if (input is not { IsDirectReference: true } || IsSupportedDirectOutput(output))
            return false;
        Status.Text = $"{MaterialGraphNode.ShortName(input.Node.ClassName)}.{input.Label} only accepts an unmasked primary output; insert a ComponentMask to select a channel.";
        return true;
    }

    private bool WouldCycle(MaterialGraphNode target, MaterialGraphNode source)
    {
        // Connections are directed into a node. Follow its upstream inputs to find the prospective target.
        var upstream = new Stack<int>();
        var visited = new HashSet<int>();
        var nodes = Nodes.ToDictionary(view => view.Node.Id);
        upstream.Push(source.Node.Id);
        while (upstream.TryPop(out int id))
        {
            if (id == target.Node.Id) return true;
            if (visited.Add(id) && nodes.TryGetValue(id, out var node))
                foreach (var pin in node.Inputs)
                    if (pin.Input.Source != 0) upstream.Push(pin.Input.Source);
        }
        return false;
    }

    private bool IsCurrentPin(MaterialGraphPin pin) => document is { GraphAvailable: true } && !disposed && !opening && holds == 0 &&
        !pin.Owner.IsDisposed && Nodes.Contains(pin.Owner) && (pin.Owner.Inputs.Contains(pin) || pin.Owner.Outputs.Contains(pin));

    private bool CanDisconnect(object value) => value is MaterialGraphPin pin && IsCurrentPin(pin) &&
        (pin.Input?.Source is not null and not 0 || Connections.Any(wire => wire.From == pin || wire.To == pin));

    private void Disconnect(object value)
    {
        if (!CanDisconnect(value)) return;
        var pin = (MaterialGraphPin)value;
        var links = Connections.Where(w => w.To == pin || w.From == pin).ToArray();
        var before = document.Snapshot();
        if (pin.Input != null) MaterialGraphDocument.Connect(pin.Input, 0, 0, 0);
        else foreach (var wire in links) MaterialGraphDocument.Connect(wire.To.Input, 0, 0, 0);
        RecordEdit(before, $"Disconnect {PinName(pin)}", pin.Owner.Node.Id);
    }

    private static string PinName(MaterialGraphPin pin) =>
        string.IsNullOrWhiteSpace(pin.Title) ? pin.Owner.Title : $"{pin.Owner.Title}.{pin.Title}";

    private void CompleteMove()
    {
        if (moveStart == null) return;
        // The output node's position isn't saved (WriteGraph), so moving only it changes nothing to discard.
        if (!document.Draft.AllNodes.Select(n => n.Position).SequenceEqual(moveStart.AllNodes.Select(n => n.Position)))
            RecordEdit(moveStart, SelectedNodes.Count == 1 ? $"Move {SelectedNodes[0].Title}" : "Move nodes", refresh: false, affectsShaders: false,
                persisted: !document.Draft.Nodes.Select(n => n.Position).SequenceEqual(moveStart.Nodes.Select(n => n.Position)));
        moveStart = null;
    }

    private void Canvas_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (opening || disposed || e.OriginalSource is TextBoxBase ||
            MaterialGraphInlineEditing.IsEditing(e.OriginalSource as DependencyObject)) return;
        if (e.Key == Key.Escape && (wireReconnectActive != null || wireDragPending != null))
            CancelWireDrag();
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.None)
            FrameGraph();
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.None && CanEditGraph)
            AddCommentAround(SelectedNodes);
        else if (e.Key == Key.F2 && Keyboard.Modifiers == ModifierKeys.None && CanEditGraph &&
                 SelectedNodes.Count == 1 && SelectedNodes[0].CanEditInlineComment)
            SelectedNodes[0].IsEditingInline = true;
        else if (e.Key is Key.Delete or Key.Back && SelectedNodes.Any(n => CanEditNode(n)))
            DeleteNodes(SelectedNodes);
        else if (e.Key == Key.D && Keyboard.Modifiers == ModifierKeys.Control && SelectedNodes.Any(n => CanEditNode(n)))
            DuplicateNodes(SelectedNodes);
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && SelectedNodes.Any(n => CanEditNode(n)))
            CopyNodes(SelectedNodes);
        else if (e.Key == Key.X && Keyboard.Modifiers == ModifierKeys.Control && SelectedNodes.Any(n => CanEditNode(n)))
            CutNodes(SelectedNodes);
        else if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && CanEditGraph && MaterialGraphClipboard.HasContent)
            PasteNodes();
        else return;
        e.Handled = true;
    }

    private void Editor_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && IsQuickAddOpen)
        {
            CloseQuickAdd();
            Canvas.Focus();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.None && Canvas.IsSelecting && CanEditGraph &&
            e.OriginalSource is not TextBoxBase && !MaterialGraphInlineEditing.IsEditing(e.OriginalSource as DependencyObject))
        {
            AddCommentFromSelectionArea();
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.Control || e.Key is not (Key.Z or Key.Y) ||
            e.OriginalSource is TextBoxBase || MaterialGraphInlineEditing.IsEditing(e.OriginalSource as DependencyObject)) return;
        // (one with nothing to undo or redo is left for the window)
        e.Handled = e.Key == Key.Z ? Undo() : Redo();
    }

    private bool CanEditGraph => document is { GraphAvailable: true, IsInstance: false } && !disposed && !opening && holds == 0;

    private bool CanEditNode(object value) => CanEditGraph &&
        value is MaterialGraphNode node && node.Node.Id != 0 && !node.IsDisposed && Nodes.Contains(node);

    private void DeleteNodes(IEnumerable<MaterialGraphNode> nodes)
    {
        var selected = nodes.Where(n => CanEditNode(n)).ToArray();
        if (selected.Length == 0) return;
        var before = document.Snapshot();
        document.Remove(selected.Select(n => n.Node));
        RecordEdit(before, $"Delete {DescribeSelection(selected)}", affectsShaders: selected.Any(n => !n.IsComment));
    }

    private static string DescribeSelection(MaterialGraphNode[] selected) =>
        selected.Length == 1 ? selected[0].Title : Describe(selected.Select(n => n.Node));

    private void DuplicateNodes(IEnumerable<MaterialGraphNode> nodes)
    {
        var selected = nodes.Where(n => CanEditNode(n)).ToArray();
        if (selected.Length == 0) return;
        var before = document.Snapshot();
        var copies = document.AddCopies(selected.Select(n => n.Node), new Vector(30, 30));
        if (copies.Count == 0) return;
        RecordEdit(before, $"Duplicate {DescribeSelection(selected)}", copies.Select(c => c.Id), affectsShaders: selected.Any(n => !n.IsComment));
    }

    private void RecordEdit(MaterialGraphDocument.State before, string description, int? selectedId = null, bool refresh = true,
        bool affectsShaders = true, bool persisted = true) =>
        RecordEdit(before, description, selectedId.HasValue ? [selectedId.Value] : null, refresh, affectsShaders, persisted);

    private void RecordEdit(MaterialGraphDocument.State before, string description, IEnumerable<int> selectedIds, bool refresh = true,
        bool affectsShaders = true, bool persisted = true)
    {
        // (an open picker's later edits revise its step, unless it's been undone: then they make another)
        object edit = pickers.Current;
        if (edit != null && edit == pickerEdit && undo.TryPeek(out var top) && ReferenceEquals(top, pickerStep))
        {
            undo.Pop();
            undo.Push(pickerStep = top with { AffectsShaders = top.AffectsShaders || affectsShaders, Persisted = top.Persisted || persisted });
        }
        else
        {
            undo.Push(new(before, description, affectsShaders, persisted));
            (pickerEdit, pickerStep) = edit == null ? (null, null) : (edit, undo.Peek());
        }
        redo.Clear();
        ReleaseUnusedAssets();
        Changed(affectsShaders);
        if (refresh) RefreshNodes(selectedIds);
    }

    private bool CanChangeGraph => document != null && !disposed && !opening && holds == 0;

    //whether there was an edit to undo
    private bool Undo(int count = 1) => Restore(undo, redo, count);

    //whether there was an edit to redo
    private bool Redo(int count = 1) => Restore(redo, undo, count);

    private bool Restore(Stack<GraphEdit> from, Stack<GraphEdit> to, int count)
    {
        if (!CanChangeGraph || count <= 0 || from.Count == 0) return false;
        // Each intermediate snapshot is already the state to restore on the way back.
        // Only the live draft and the final destination need a deep copy.
        var state = document.Snapshot();
        bool affectsShaders = false;
        for (int i = 0; i < count && from.TryPop(out var edit); i++)
        {
            to.Push(edit with { State = state });
            state = edit.State;
            affectsShaders |= edit.AffectsShaders;
        }
        document.Restore(state);
        Changed(affectsShaders);
        RefreshNodes();
        return true;
    }

    private void ClearHistory()
    {
        undo.Clear();
        redo.Clear();
        ReleaseUnusedAssets();
        RaiseHistoryChanged();
    }

    //the picked assets' packages that neither the draft nor its history refers to any more (a pick that wasn't used, or one undone and edited past)
    private void ReleaseUnusedAssets() => assetPackages.ReleaseUnused((document?.Draft.Assets.Values ?? Enumerable.Empty<AssetReference>())
        .Concat(undo.Concat(redo).SelectMany(edit => edit.State.Assets.Values)));

    private void RaiseHistoryChanged()
    {
        PropertyChanged?.Invoke(this, new(nameof(CanUndo)));
        PropertyChanged?.Invoke(this, new(nameof(CanRedo)));
        PropertyChanged?.Invoke(this, new(nameof(UndoDescriptions)));
        PropertyChanged?.Invoke(this, new(nameof(RedoDescriptions)));
    }

    // Each save or open clears the history, so the saved state is where it starts: undoing back to it leaves nothing to discard, and edits that
    // aren't saved (the output node's position) never count.
    private bool HasUnsavedEdits => undo.Any(edit => edit.Persisted);

    private void Changed(bool affectsShaders)
    {
        revision++;
        if (affectsShaders) shaderRevision++;
        RaiseHistoryChanged();
        //a running preview compile is of a graph that's gone; its build queues the next when it stops
        if (affectsShaders || saving || document.IsInstance) cancellation?.Cancel();
        if (!saving) ShowGraphStatus();
        if (document.IsInstance) QueueInstancePreview();
        QueuePreviewCompile();
        RefreshPreviewStatus();
    }

    private bool PreviewNeedsCompile => !disposed && !opening && !initialPreviewPending && holds == 0 && !saveWaiting &&
        (document is { GraphAvailable: true } || document is { IsInstance: true, Draft.InstanceStaticsChanged: true }) &&
        (previewMaterial == null || previewRevision != shaderRevision) && previewAttempt != shaderRevision &&
        DraftProblems.Length == 0;

    private string[] draftProblems;
    private (MaterialGraphDocument Document, int Revision) draftProblemsOf;

    //what's wrong with the open graph, read again only once it's edited or another is opened
    private string[] DraftProblems
    {
        get
        {
            if (document == null || document.IsInstance || !document.GraphAvailable) return [];
            if (draftProblemsOf != (document, revision))
            {
                draftProblems = MaterialGraphDocument.Validate(document.Draft, document.Game).ToArray();
                draftProblemsOf = (document, revision);
            }
            return draftProblems;
        }
    }

    private void QueuePreviewCompile()
    {
        if (previewQueued || !PreviewNeedsCompile) return;
        previewQueued = true;
        Dispatcher.InvokeAsync(StartPreviewCompile, DispatcherPriority.Background);
    }

    private void StartPreviewCompile()
    {
        previewQueued = false;
        //one that's running queues the next when it stops
        if (cancellation == null && PreviewNeedsCompile) _ = BuildAsync(save: false);
        RefreshPreviewStatus();
    }

    private void EditNode(MaterialGraphNode view, Action mutation, bool affectsShaders, string field)
    {
        var before = document.Snapshot();
        mutation();
        view.RefreshAppearance();
        string description = field == null ? $"Edit {view.Title}" : $"Edit {view.Title}.{field}";
        RecordEdit(before, description, refresh: false, affectsShaders: affectsShaders);
        if (details?.View == view) RefreshInspector();
    }

    private void EditNodeStructure(MaterialGraphNode view, Action mutation, bool affectsShaders)
    {
        var before = document.Snapshot();
        mutation();
        RecordEdit(before, $"Edit {view.Title} inputs", selectedId: view.Node.Id, refresh: true, affectsShaders: affectsShaders);
    }

    private string OpenCustomCodeDialog(Expressions.MaterialExpressionCustom custom)
    {
        var inputs = custom.InputSignatures;
        return MaterialCustomCodeDialog.Edit(Window.GetWindow(this), custom.Title, custom.FunctionSignature(inputs), custom.Code,
            inputs, MaterialShaderBuilds.FindShaderDirectory(destination?.Game ?? MEGame.LE3));
    }

    private AssetReference PickTexture(string label, MaterialReferenceRequirement requirement) =>
        AssetPickerWindow.Pick(Window.GetWindow(this), declinedAssetDatabasePrompts, new($"Choose {label}", destination, AssetKind.Texture)
        {
            Filter = choice => choice.Entry is { } entry ? requirement.Accepts(entry) : choice.Indexed.ClassName is { } className && requirement.Accepts(className),
            Problem = (entry, _) => requirement.Accepts(entry) ? null : $"Choose a {requirement.Description} for this property."
        }, asset => assetPackages.Keep(asset, destination));

    //the details pane's node, the selected one or the output while none is: null while several are, or nothing is open
    private MaterialDetails details;
    //the details pane's sections' expanded state, by title
    private readonly Dictionary<string, bool> expandedSections = new(StringComparer.Ordinal);

    /// <summary>
    /// Shows the selected node's editable properties in the details pane, or the material's while none is selected. An edit of the node it shows reads
    /// the values again, keeping the pane's controls, and their focus: it doesn't filter the rows again, so the one being edited stays, even once it no
    /// longer matches "Modified"
    /// </summary>
    private void RefreshInspector()
    {
        var view = document is { IsInstance: false } && SelectedNodes.Count <= 1
            ? SelectedNodes.FirstOrDefault() ?? Nodes.FirstOrDefault(node => !node.IsExpression) : null;
        if (view != null && details?.View == view)
        {
            DetailsTitle.Text = view.IsExpression ? view.Title : material?.ObjectName.Instanced ?? "New material";
            details.Refresh();
            return;
        }
        details = view == null ? null : new MaterialDetails(view, expandedSections);
        DetailsSections.ItemsSource = details?.Sections;
        DetailsFilter.Visibility = details == null ? Visibility.Collapsed : Visibility.Visible;
        DetailsTitle.Text = view == null
            ? SelectedNodes.Count > 1 ? $"{SelectedNodes.Count} expressions selected"
            : document is { IsInstance: false, GraphAvailable: false } ? material?.ObjectName.Instanced ?? "" : ""
            : view.IsExpression ? view.Title : material?.ObjectName.Instanced ?? "New material";
        DetailsClass.Text = view?.Node.ClassName ?? (document is { IsInstance: false, GraphAvailable: false } ? document.ClassName : "");
        DetailsNote.Text = SelectedNodes.Count > 1 ? "Select one expression to edit its properties." :
            document is { IsInstance: false, GraphAvailable: false } ? MaterialGraphDocument.GraphUnavailableMessage : "";
        DetailsNote.Visibility = DetailsNote.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        FilterDetails();
    }

    private void DetailsFilter_Changed(object sender, RoutedEventArgs e) => FilterDetails();

    private void CustomInputName_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox box)
        {
            box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            e.Handled = true;
        }
    }

    private void FilterDetails()
    {
        //(raised while the XAML loads)
        if (DetailsEmpty == null) return;
        bool shown = details?.Filter(DetailsSearch.Text, DetailsModifiedOnly.IsChecked == true) ?? true;
        DetailsEmpty.Text = shown ? "" : !details.Rows.Any() ? "It has no editable properties." :
            DetailsModifiedOnly.IsChecked == true && DetailsSearch.Text.Trim().Length == 0 ? "All properties have their default values." : "No properties match.";
        DetailsEmpty.Visibility = shown ? Visibility.Collapsed : Visibility.Visible;
    }

    //what's wrong with the graph is on the preview (RefreshPreviewStatus)
    private void ShowGraphStatus()
    {
        Status.Text = document == null ? "" :
            document.IsInstance ? IsDirty ? "Instance parameters edited."
                : instanceRows.Any(r => r.Parameter.IsReadOnly)
                    ? "Edit parameter values. Static switches and masks are disabled because the base material's graph is unavailable."
                    : "Edit parameter values. Static switches and masks recompile the instance shaders." :
            !document.GraphAvailable ? MaterialGraphDocument.GraphUnavailableMessage :
            document.IsStock ? "Stock material. Save graph edits as a new material with a different name." :
            IsDirty ? "Graph edited." : "Ready.";
    }

    private void RefreshActions()
    {
        //a preview compile gives way to a save (BuildAsync), so it doesn't disable saving
        bool canSave = (document is { GraphAvailable: true } or { IsInstance: true }) && !saving && !saveWaiting;
        ApplyButton.IsEnabled = canSave && CanApplyInPlace(document);
        SaveCopyButton.IsEnabled = canSave;
        CancelButton.IsEnabled = saving;
        InstanceNavigation.IsEnabled = !IsSaving;
    }

    /// <summary>
    /// Says whether the preview is up to date, and shows what's wrong with the graph on it: its problems, or why its last preview compile failed.
    /// Until another compiles, an edited graph's last error stays, rather than flickering off and on with each edit. While a save compiles, it shows the save's progress instead
    /// </summary>
    private void RefreshPreviewStatus()
    {
        RefreshPreviewState();
        if (saving) return;
        var problems = DraftProblems;
        string error = problems.Length > 0 ? string.Join(Environment.NewLine, problems) : previewError;
        PreviewCompileStatus.Text = error;
        PreviewCompileStatus.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshPreviewState()
    {
        //when it isn't updating, an out-of-date preview is of a graph that doesn't compile
        PreviewState.Text = opening || initialPreviewPending ? "Loading preview…" :
            previewQueued || cancellation != null || updatingInstancePreview ||
            pendingInstancePreview?.Status == DispatcherOperationStatus.Pending ? "Updating preview…" :
            PreviewViewer.IsLoaded && preview.IsUpdatingPreview ? "Loading preview…" :
            PackageShape.IsChecked == true && PackagePreviewTargets.SelectedItem == null ? packagePreviewStatus :
            previewMaterial == null ? "No preview: the graph doesn't compile" :
            previewRevision != shaderRevision ? document?.IsInstance == true ? "Preview shows the last instance that compiled" : "Preview shows the last graph that compiled" :
            instancePreview != null ? "Instance preview" : displayedBuild != null ? "Compiled preview" : "Cooked preview";
    }

    /// <summary>
    /// What each node draws, relative to its Location: its container, and above it any Desc bubble, which is drawn outside the node's layout
    /// </summary>
    private Dictionary<MaterialGraphNode, Rect> MeasureNodes()
    {
        Canvas.UpdateLayout();
        return Nodes.Select((node, index) => (node, index)).ToDictionary(item => item.node, item =>
        {
            var container = (Nodify.ItemContainer)Canvas.ItemContainerGenerator.ContainerFromIndex(item.index);
            var drawn = new Rect(container.ActualSize);
            drawn.Union(System.Windows.Media.VisualTreeHelper.GetDescendantBounds(container));
            return drawn;
        });
    }

    /// <summary>Where <paramref name="node"/> draws in the graph (<see cref="MeasureNodes"/>)</summary>
    private static Rect Extent(MaterialGraphNode node, IReadOnlyDictionary<MaterialGraphNode, Rect> measured) =>
        Rect.Offset(measured[node], (Vector)node.Location);

    private void ArrangeGraph()
    {
        var measured = MeasureNodes();
        var comments = Nodes.OfType<Expressions.MaterialExpressionComment>().ToArray();
        // (comments have no pins, so no wire is a comment's)
        var laidOut = Nodes.Where(node => !node.IsComment).ToArray();

        // The expressions each comment frames, which it wraps again after layout: those wholly inside it
        var members = comments.ToDictionary(comment => comment, comment =>
        {
            var frame = Extent(comment, measured);
            return laidOut.Where(node => node.IsExpression && frame.Contains(Extent(node, measured))).ToArray();
        });

        var sizes = laidOut.Select(node => measured[node].Size).ToArray();
        var indices = laidOut.Select((node, index) => (node, index)).ToDictionary(item => item.node, item => item.index);
        var links = Connections.Select(wire => new MaterialGraphLayout.Link(indices[wire.From.Owner], indices[wire.To.Owner],
            wire.From.Anchor.Y - Extent(wire.From.Owner, measured).Y, wire.To.Anchor.Y - Extent(wire.To.Owner, measured).Y)).ToArray();
        var positions = MaterialGraphLayout.Arrange(sizes, links);
        for (int i = 0; i < positions.Length; i++)
            laidOut[i].Location = positions[i] - (Vector)measured[laidOut[i]].TopLeft;

        // Then each comment wraps its expressions again; one framing none goes in a row below the graph
        double bottom = laidOut.Max(node => Extent(node, measured).Bottom);
        double emptyX = laidOut.Min(node => Extent(node, measured).Left);
        foreach (var comment in comments)
        {
            if (members[comment].Length > 0)
            {
                var bounds = CommentBoundsFor(members[comment].Select(node => Extent(node, measured)));
                comment.Location = bounds.TopLeft;
                comment.CommentSize = bounds.Size;
                bottom = Math.Max(bottom, bounds.Bottom);
            }
            else
            {
                comment.Location = new Point(emptyX, bottom + MaterialGraphLayout.ColumnGap);
                emptyX += comment.CommentSize.Width + MaterialGraphLayout.ColumnGap;
            }
        }
    }

    private void PositionAuthoredOutput()
    {
        if (Nodes.Count < 2) return;
        var measured = MeasureNodes();
        var output = Nodes[0];
        double x = Nodes.Skip(1).Max(node => Extent(node, measured).Right) + MaterialGraphLayout.ColumnGap;
        double y = Connections.Where(wire => wire.To.Owner == output)
            .Select(wire => wire.From.Anchor.Y - (wire.To.Anchor.Y - output.Location.Y))
            .DefaultIfEmpty(Nodes.Skip(1).Min(node => node.Location.Y)).Average();
        output.Location = new Point(x, y);
    }

    private void AutoLayout()
    {
        if (!CanAutoLayout) return;
        var before = document.Snapshot();
        ArrangeGraph();
        // As a move: the output node's position isn't saved (CompleteMove)
        bool commentSizesChanged = !before.Nodes.Where(n => n.IsComment).Select(n => n.Size)
            .SequenceEqual(document.Draft.Nodes.Where(n => n.IsComment).Select(n => n.Size));
        if (!before.AllNodes.Select(node => node.Position).SequenceEqual(document.Draft.AllNodes.Select(node => node.Position)) || commentSizesChanged)
            RecordEdit(before, "Auto layout", refresh: false, affectsShaders: false,
                persisted: !before.Nodes.Select(node => node.Position).SequenceEqual(document.Draft.Nodes.Select(node => node.Position)) || commentSizesChanged);
        FrameGraph();
    }

    // (around what the nodes draw, with their Desc bubbles, which the canvas's own extent leaves out)
    private void FrameGraph()
    {
        var measured = MeasureNodes();
        var drawn = Rect.Empty;
        foreach (var node in Nodes) drawn.Union(Extent(node, measured));
        Canvas.FitToScreen(drawn.IsEmpty ? null : drawn);
    }

    private void Frame_Click(object sender, RoutedEventArgs e) => FrameGraph();
    private void Cancel_Click(object sender, RoutedEventArgs e) => cancellation?.Cancel();
    private async void Apply_Click(object sender, RoutedEventArgs e) => await BuildAsync(save: true);

    private async void SaveCopy_Click(object sender, RoutedEventArgs e) => await SaveAsNewAsync();

    /// <summary>
    /// Saves what's open as a new material or instance, where the user says (<see cref="AskCopyTarget"/>): the Save as New button's, which its host
    /// runs too (a clone)
    /// </summary>
    /// <param name="title">The dialog's title: the button's text if null</param>
    /// <param name="nameSuffix">What a copy's suggested name adds to its source's</param>
    internal async Task SaveAsNewAsync(string title = null, string nameSuffix = "_Edited")
    {
        // (as the button is)
        if (!SaveCopyButton.IsEnabled)
        {
            Status.Text = document is { GraphAvailable: false, IsInstance: false } ? MaterialGraphDocument.GraphUnavailableMessage :
                EditorBusyNothingSaved;
            return;
        }
        if (AskCopyTarget(title ?? SaveCopyButton.Content as string, nameSuffix) is { } newName) await BuildAsync(save: true, newName);
    }

    /// <summary>
    /// Asks where the new material or instance goes: by default, a copy is named for its source and goes in its package, unless the source is stock,
    /// when it goes in the mod's own package (<see cref="MaterialSaveAsDialog.StockCopyPath"/>). Null if cancelled
    /// </summary>
    private string AskCopyTarget(string title, string nameSuffix)
    {
        if (document == null) return null;
        string name = material != null ? material.ObjectName.Name + nameSuffix : "NewMaterial";
        string path = material == null ? NewExportPackage ?? (NewExportPath.IsLevel(destination) ? NewExportPath.DefaultPackage : "") :
            document.IsStock ? MaterialSaveAsDialog.StockCopyPath(destination.FilePath) :
            CopyOnly ? NewExportPackage ?? NewExportPath.DefaultPackage : material.Parent?.InstancedFullPath ?? "";
        var checkedDocument = document;
        var hostCheck = CheckNewExport;
        Action<string> check = checkedDocument.IsInstance ? typed => MaterialInstanceParameters.CopyPath(material, typed)
            : typed => checkedDocument.CopyPath(destination, typed);
        if (hostCheck != null)
        {
            var own = check;
            check = typed =>
            {
                own(typed);
                hostCheck(typed);
            };
        }
        return MaterialSaveAsDialog.Ask(Window.GetWindow(this), title, MaterialSaveAsDialog.FreeName(name, path, check), path, check);
    }

    private void PreviewShape_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: PreviewShape shape })
        {
            previewShape = shape;
        }
        if (PackagePreviewTargets == null) return;
        PackagePreviewControls.Visibility = PackageShape.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (PackageShape.IsChecked == true) FindPackagePreviewTargets();
        UpdateScreenSplitOverlay();
        if (!initialPreviewPending && !opening) ShowPreview();
    }

    private void PreviewHost_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateScreenSplitOverlay();

    private void UpdateScreenSplitOverlay()
    {
        if (ScreenSplitOverlay == null) return;
        bool show = !opening && !initialPreviewPending && ScreenShape.IsChecked == true && previewMaterial != null;
        ScreenSplitOverlay.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            if (draggingScreenSplit)
            {
                draggingScreenSplit = false;
                ScreenSplitHandle.ReleaseMouseCapture();
            }
            return;
        }
        double width = ScreenSplitOverlay.ActualWidth;
        if (width > 0)
            System.Windows.Controls.Canvas.SetLeft(ScreenSplitHandle, preview.ScreenSplit * width - ScreenSplitHandle.Width * 0.5);
    }

    private void ScreenSplitHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            preview.ScreenSplit = preview.ScreenSplit > 0.01f ? 0f : 0.5f;
            UpdateScreenSplitOverlay();
            e.Handled = true;
            return;
        }
        //(the divider keeps its offset from the pointer, so pressing doesn't move it: the first click of a double-click leaves it where it was)
        screenSplitGrabOffset = e.GetPosition(ScreenSplitOverlay).X - preview.ScreenSplit * ScreenSplitOverlay.ActualWidth;
        draggingScreenSplit = true;
        ScreenSplitHandle.CaptureMouse();
        e.Handled = true;
    }

    private void ScreenSplitHandle_MouseMove(object sender, MouseEventArgs e)
    {
        if (!draggingScreenSplit) return;
        UpdateScreenSplitFromMouse(e);
        e.Handled = true;
    }

    private void ScreenSplitHandle_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!draggingScreenSplit) return;
        draggingScreenSplit = false;
        ScreenSplitHandle.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void ScreenSplitHandle_LostMouseCapture(object sender, MouseEventArgs e) => draggingScreenSplit = false;

    private void UpdateScreenSplitFromMouse(MouseEventArgs e)
    {
        double width = ScreenSplitOverlay.ActualWidth;
        if (width <= 0) return;
        preview.ScreenSplit = (float)((e.GetPosition(ScreenSplitOverlay).X - screenSplitGrabOffset) / width);
        UpdateScreenSplitOverlay();
    }

    private void Preview_UpdateScene(object sender, float deltaTime)
    {
        if (disposed) return;
        // (before the frame's drawn: a time-varying instance's preview is drawn at its timeline's time, its curves and the rest of its material's
        // time-based effects alike)
        if (CurveTimelinePanel.Visibility == Visibility.Visible)
        {
            curveTimeline.Tick(deltaTime);
            preview.Context.MaterialTime = curveTimeline.Position;
        }
        RefreshPreviewState();
    }

    private void MaterialTime_Changed(object sender, RoutedEventArgs e) => preview.Context.MaterialTimeTicks = ((ToggleButton)sender).IsChecked == true;

    private void ClearPreview()
    {
        preview.Clear(int.MaxValue);
        if (ScreenSplitOverlay != null) ScreenSplitOverlay.Visibility = Visibility.Collapsed;
        if (draggingScreenSplit)
        {
            draggingScreenSplit = false;
            ScreenSplitHandle.ReleaseMouseCapture();
        }
    }

    private void ShowPreview(bool preserveCamera = false)
    {
        //once what's shown now is let go
        Action release = retiredBuilds.Count == 0 && retiredInstancePreviews.Count == 0 && !previewCachesStale ? null : () =>
        {
            preview.Context.EmptyCaches();
            previewCachesStale = false;
            foreach (var old in retiredBuilds) old.Dispose();
            retiredBuilds.Clear();
            foreach (var old in retiredInstancePreviews) old.Dispose();
            retiredInstancePreviews.Clear();
        };
        if (previewMaterial != null && PackageShape.IsChecked == true) ShowPackagePreview(release, preserveCamera);
        else if (previewMaterial != null) preview.ShowMaterial(previewMaterial, previewShape, release, preserveCamera: preserveCamera);
        else preview.ShowNothing(release);
        UpdateScreenSplitOverlay();
        RaisePreviewChanged();
    }

    //tells a level drawing the preview what the opened material is drawn as now, if that's changed
    private void RaisePreviewChanged()
    {
        var current = new MaterialPreview(material, previewMaterial == material ? null : previewMaterial);
        if (current == raisedPreview) return;
        raisedPreview = current;
        PreviewChanged?.Invoke(this, current);
    }

    private const string EditorBusyNothingSaved = "The editor was busy, so nothing was saved. Try again.";

    /// <summary>
    /// Compiles the preview (which edits do by themselves, <see cref="QueuePreviewCompile"/>), or saves the material. A save stops a preview compile
    /// that's running, and shows its own build as the preview
    /// </summary>
    /// <param name="newName">Where a save makes a new material or instance (<see cref="NewExportPath.Parse"/>); null to save in place</param>
    private async Task BuildAsync(bool save, string newName = null)
    {
        bool copy = newName != null;
        var built = document;
        if (built is not ({ GraphAvailable: true } or { IsInstance: true })) return;
        if (opening || holds != 0)
        {
            if (save) Status.Text = EditorBusyNothingSaved;
            return;
        }
        if (!save && built.IsInstance && !built.Draft.InstanceStaticsChanged) return;
        if (save && !copy && !CanApplyInPlace(built)) return;
        if (save && cancellation != null && !saving && !saveWaiting)
        {
            saveWaiting = true;
            RefreshActions();
            cancellation.Cancel();
            try
            {
                await runningBuild;
            }
            finally
            {
                saveWaiting = false;
                RefreshActions();
            }
        }
        //another material may have been opened meanwhile
        if (disposed) return;
        if (cancellation != null || holds != 0 || document != built)
        {
            if (save) Status.Text = document != built ? "Another material was opened, so nothing was saved." : EditorBusyNothingSaved;
            return;
        }
        if (built.IsInstance && !built.Draft.InstanceStaticsChanged)
        {
            SaveInstance(newName);
            return;
        }
        var build = RunBuildAsync(save, newName);
        runningBuild = build;
        await build;
    }

    //handles its own failures, so that a save waiting for it (BuildAsync) can't be stopped by them
    private async Task RunBuildAsync(bool save, string name)
    {
        bool copy = name != null;
        var operation = new CancellationTokenSource();
        cancellation = operation;
        saving = save;
        //a preview compile is quick, and reported by PreviewState
        if (save)
        {
            PreviewCompileStatus.Text = "Compiling material…";
            PreviewCompileStatus.Visibility = Visibility.Visible;
        }
        RefreshActions();
        RefreshPreviewStatus();
        int requestedRevision = CurrentRevision();
        var progress = !save ? null : new Progress<string>(message =>
        {
            if (cancellation == operation && !operation.IsCancellationRequested)
            {
                Status.Text = message;
                PreviewCompileStatus.Text = message;
            }
        });
        MaterialGraphBuild result = null;
        try
        {
            // (a level's preview is drawn with the shaders the level's meshes, decals and lights use)
            var scope = !save ? PreviewsInLevel ? MaterialGraphBuildScope.LevelPreview : MaterialGraphBuildScope.Preview
                : copy ? MaterialGraphBuildScope.Material : MaterialGraphBuildScope.MaterialAndInstances;
            result = await MaterialGraphBuild.CompileAsync(destination, document, document.Snapshot(), name, scope, progress, operation.Token,
                importedTextures, loadedFiles);
            if (requestedRevision != CurrentRevision() || operation.IsCancellationRequested)
            {
                if (save) Status.Text = operation.IsCancellationRequested ? "Compilation cancelled." : "Graph changed during compilation. Nothing was applied.";
                return;
            }
            if (save)
            {
                var applied = result.Apply(destination);
                int terrains = result.TerrainCount;
                // What the instance preview copied may be what was applied.
                ReleaseInstancePreviewMirror();
                // Reopen with the real expression UIndexes. Future edits can update those exports.
                if (ReopenApplied(applied) is not { } savedDocument) return;
                if (!document.IsInstance) savedDocument.Draft.Root.Position = document.Draft.Root.Position;
                document.Dispose();
                document = savedDocument;
                // The same material's users are the same: only a new one needs the package searched again.
                if (applied != material) ResetPackagePreview(keepSelection: true);
                var source = material;
                material = applied;
                //(a new one is the package's own)
                if (applied != source) CopyOnly = false;
                ShowSaveTarget();
                SelectedNodes.Clear();
                ClearHistory();
                RefreshNodes();
                string rebuilt = terrains == 0 ? "" : $" Rebuilt the shaders of {terrains} terrain{(terrains == 1 ? "" : "s")} using it.";
                Status.Text = $"Applied {applied.InstancedFullPath}.{rebuilt} {AppliedHint}";
                MaterialChanged?.Invoke(this, EventArgs.Empty);
                Applied?.Invoke(this, new(source, applied));
            }
            else previewAttempt = requestedRevision;
            previewError = null;
            nodeErrors = [];
            ShowNodeErrors();
            if (displayedBuild != null) retiredBuilds.Add(displayedBuild);
            if (instancePreview != null) retiredInstancePreviews.Add(instancePreview);
            instancePreview = null;
            displayedBuild = result;
            result = null;
            previewMaterial = displayedBuild.Material;
            previewRevision = shaderRevision;
            ShowPreview(preserveCamera: true);
        }
        catch (OperationCanceledException)
        {
            //a preview compile is cancelled by an edit, which queues the next, or by a save
            if (save) Status.Text = requestedRevision == CurrentRevision() ? "Compilation cancelled." : "Graph changed during compilation.";
        }
        catch (Exception error)
        {
            //a preview's error is the graph's, shown on the preview; a save's is the save's. Either's with nodes are shown on them
            if (save) Status.Text = error.Message;
            else
            {
                previewAttempt = requestedRevision;
                previewError = error.Message;
            }
            nodeErrors = (error as MaterialGraphBuildException)?.Errors.Where(e => e.NodeId.HasValue).GroupBy(e => e.NodeId.Value)
                .ToDictionary(g => g.Key, g => string.Join(Environment.NewLine, g.Select(e => e.Message))) ?? [];
            ShowNodeErrors();
        }
        finally
        {
            result?.Dispose();
            cancellation = null;
            saving = false;
            operation.Dispose();
            RefreshActions();
            //the graph may have changed while this compiled, or a save that replaced the preview failed
            QueuePreviewCompile();
            RefreshPreviewStatus();
        }

        int CurrentRevision() => save ? revision : shaderRevision;
    }

    /// <summary>
    /// <paramref name="applied"/>, what an apply wrote, opened to edit in place of the document it was written from, which is no longer the package's.
    /// If it can't be opened, the editor closes, saying why, and null is returned
    /// </summary>
    private MaterialGraphDocument ReopenApplied(ExportEntry applied)
    {
        try
        {
            return new MaterialGraphDocument(applied);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // What was applied is the package's now: closing doesn't ask to discard it, and if another document is opened first, this one's history
            // isn't left to undo past it
            ClearHistory();
            //(a running build, which may be the apply's, is waited for)
            _ = CloseAsync($"Applied {applied.InstancedFullPath}, but it couldn't be opened again: {error.Message}");
            return null;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CloseQuickAdd();
        CancelWireDrag();
        cancellation?.Cancel();
        pendingInstancePreview?.Abort();
        foreach (var node in Nodes) node.Dispose();
        foreach (var row in instanceRows) row.Dispose();
        texturePreviews?.Dispose();
        // (a build stopping now reads only its mirror; the picks' packages are the previews')
        assetPackages.ReleaseAll();
        preview.Context.UpdateScene -= Preview_UpdateScene;
        PreviewViewer.Dispose();
        preview.Dispose();
        _ = ReleasePackagesAsync();
    }

    // A running build reads the document's packages on another thread until it stops, which is soon: it's cancelled.
    private async Task ReleasePackagesAsync()
    {
        //(it handles its own failures: RunBuildAsync)
        await runningBuild;
        ReleaseInstancePreviewMirror();
        curveHost.Dispose();
        displayedBuild?.Dispose();
        foreach (var old in retiredBuilds) old.Dispose();
        document?.Dispose();
        instanceParents.Dispose();
        loadedFiles.Dispose();
        instancePreview?.Dispose();
        foreach (var old in retiredInstancePreviews) old.Dispose();
    }
}
