using LegendaryExplorer.Tools.AssetDatabase;
using LegendaryExplorer.Lightmaps.Lightmass;
using LegendaryExplorer.Misc;
using LegendaryExplorer.Misc.AppSettings;
using LegendaryExplorer.SharedUI;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Misc;
using LegendaryExplorerCore.Packages;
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
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace LegendaryExplorer.Tools.LevelEditor;

public partial class LevelEditor : TrackingNotifyPropertyChangedWindowBase, IActorEditorContext
{
    public LevelEditorRenderContext RenderContext { get; }

    public ObservableCollectionExtended<OpenLevelFile> OpenFiles { get; } = [];
    public ObservableCollectionExtended<ActorProxy> Actors { get; } = [];
    public ICollectionView ActorsView { get; }
    public ListCollectionView PendingChangesView { get; }
    // Pending deletions, which have left Actors (and so PendingChangesView)
    private readonly ObservableCollectionExtended<ActorProxy> pendingDeletionActors = [];
    /// <summary>The change list: changed actors in the scene, then those pending deletion</summary>
    public CompositeCollection PendingChanges { get; }
    public int PendingChangeCount => PendingChangesView.Count + pendingDeletionActors.Count;
    public bool HasPendingChanges => PendingChangeCount != 0;

    private bool _hasAnyFileOpen;
    public bool HasAnyFileOpen
    {
        get => _hasAnyFileOpen;
        private set => SetProperty(ref _hasAnyFileOpen, value);
    }

    private MEGame _game = MEGame.Unknown;
    public MEGame Game
    {
        get => _game;
        private set => SetProperty(ref _game, value);
    }

    private bool isDirty;
    public bool IsDirty
    {
        get => isDirty;
        set => SetProperty(ref isDirty, value);
    }

    private bool _showCollision;
    public bool ShowCollision
    {
        get => _showCollision;
        set => SetProperty(ref _showCollision, value);
    }

    private bool _showHidden = true;
    public bool ShowHidden
    {
        get => _showHidden;
        set => SetProperty(ref _showHidden, value);
    }

    private readonly ViewFrustum viewFrustum = new();
    private bool _useFrustumCulling = true;
    public bool UseFrustumCulling
    {
        get => _useFrustumCulling;
        set => SetProperty(ref _useFrustumCulling, value);
    }

    public bool UseLocalCoordsForWidget
    {
        get => RenderContext.TransformWidget.UseLocalCoords;
        set => SetProperty(ref RenderContext.TransformWidget.UseLocalCoords, value);
    }

    public bool TranslateSnapEnabled
    {
        get => RenderContext.TransformWidget.TranslateSnapEnabled;
        set => SetProperty(ref RenderContext.TransformWidget.TranslateSnapEnabled, value);
    }
    public float TranslateSnapValue
    {
        get => RenderContext.TransformWidget.TranslateSnapValue;
        set => SetProperty(ref RenderContext.TransformWidget.TranslateSnapValue, value);
    }
    public bool RotateSnapEnabled
    {
        get => RenderContext.TransformWidget.RotateSnapEnabled;
        set => SetProperty(ref RenderContext.TransformWidget.RotateSnapEnabled, value);
    }
    public float RotateSnapValue
    {
        get => RenderContext.TransformWidget.RotateSnapValue;
        set => SetProperty(ref RenderContext.TransformWidget.RotateSnapValue, value);
    }
    public bool ScaleSnapEnabled
    {
        get => RenderContext.TransformWidget.ScaleSnapEnabled;
        set => SetProperty(ref RenderContext.TransformWidget.ScaleSnapEnabled, value);
    }
    public float ScaleSnapValue
    {
        get => RenderContext.TransformWidget.ScaleSnapValue;
        set => SetProperty(ref RenderContext.TransformWidget.ScaleSnapValue, value);
    }

    public bool IsBakePreview { get; }
    public bool CanEditScene => !IsBakePreview;

    /// <summary>
    /// Nothing else is changing the scene or reading it in the background: no preview refresh, file load or save (which read packages and the scene
    /// on other threads while the window stays responsive), history step or scene edit is in progress, and the material editor isn't open (its session is
    /// one undo step, once it closes), nor is what it saved still to be given to what it was opened for. Undo, redo and commit wait for this
    /// </summary>
    private bool CanMutateScene => SceneIsIdle && !IsMaterialEditing;

    //nothing is changing the scene or reading it in the background: what giving what the material editor saved waits for (GiveChosenMaterial), and copying
    //an actor, which only reads the level
    private bool SceneIsIdle => CanEditScene && !IsBusy && !PreviewRefreshInProgress && !loadingBakePreview && !_isApplyingUndoRedo
        && !UndoHistory.IsExecuting && !RenderContext.IsEditingScene;

    /// <summary>Why the scene can't be changed now (<see cref="CanMutateScene"/>), for an edit that's refused; null if it can</summary>
    private string SceneMutationRefusal => CanMutateScene ? null
        : IsMaterialEditing ? MaterialEditingRefusal
        : "Wait for the current operation (such as saving or refreshing the preview) to finish, then try again.";
    private bool loadingBakePreview;

    public LevelEditor() : this(false) { }

    // Level Editor has its own dark styling (LevelEditorStyles.xaml), which the app theme would override.
    public LevelEditor(bool readOnlyPreview) : base("Level Editor", true, followAppTheme: false)
    {
        IsBakePreview = readOnlyPreview;
        RenderContext = new LevelEditorRenderContext(readOnlyPreview)
        {
            UseGameShaders = true,
            TextureStreamingEnabled = true,
            CameraSpeed = Math.Max(1, Settings.LevelEditor_CameraSpeed)
        };
        // Not Background: continuous rendering of a slow scene (such as preview lighting) never leaves the dispatcher idle,
        // so a Background timer could starve and leave lighting-mode switches and package refreshes pending indefinitely.
        PreviewUpdateTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(75)
        };
        PreviewUpdateTimer.Tick += ProcessPreviewUpdates;
        RenderContext.PackageCache.PackageUpdated += QueuePreviewUpdate;
        RenderContext.TransformWidget.OnDragComplete = OnWidgetDragComplete;
        RenderContext.TransformWidget.OnDuplicateDragStart = BeginDuplicateDrag;
        RenderContext.TransformWidget.OnDuplicateDragComplete = OnDuplicateDragComplete;
        //once the drag has ended, so the message doesn't arrive in the middle of its mouse input
        RenderContext.TransformWidget.OnDuplicateDragFailed = error => Dispatcher.InvokeAsync(() => MessageBox.Show(this, error.Message, "Duplicate"));
        RenderContext.LightGizmo.OnDragComplete = OnLightGizmoDragComplete;
        RenderContext.SplineGizmo.OnDragComplete = OnSplineGizmoDragComplete;
        InitVolumeShapeEditing();
        InitTerrainSculpting();
        ActorsView =CollectionViewSource.GetDefaultView(Actors);
        ActorsView.Filter = ActorFilter;
        // A preview refresh can change a mesh's category (whether it's volumetric)
        if (ActorsView is ICollectionViewLiveShaping { CanChangeLiveGrouping: true } liveView)
        {
            liveView.LiveGroupingProperties.Add(nameof(ActorProxy.Category));
            liveView.IsLiveGrouping = true;
        }
        UpdateOutlinerGrouping();

        // A separate view keeps the change list independent of outliner searching/grouping.
        // Live filtering also updates it for viewport drags, undo, redo and commits.
        PendingChangesView = new ListCollectionView(Actors)
        {
            Filter = actor => actor is ActorProxy { IsPendingChange: true }
        };
        PendingChangesView.LiveFilteringProperties.Add(nameof(ActorProxy.IsPendingChange));
        PendingChangesView.IsLiveFiltering = true;
        PendingChanges = [new CollectionContainer { Collection = PendingChangesView }, new CollectionContainer { Collection = pendingDeletionActors }];
        ((INotifyCollectionChanged)PendingChangesView).CollectionChanged += (_, _) => OnPendingChangeCountChanged();
        pendingDeletionActors.CollectionChanged += (_, _) => OnPendingChangeCountChanged();
        Actors.CollectionChanged += (_, _) => OnPropertyChanged(nameof(OutlinerActorCountText));
        OpenFiles.CollectionChanged += (_, _) =>
        {
            UpdatePlacementOptions();
            //(with no level open, the Terrain tab is disabled, so its tool couldn't be clicked off)
            if (OpenFiles.Count == 0) EndSculpting();
            UpdateActorPicking();
            RefreshCommandStates();
        };
        RenderContext.SceneEditingChanged += () =>
        {
            RefreshCommandStates();
            if (!RenderContext.IsEditingScene && !_isApplyingUndoRedo) RefreshSelectionHistory();
        };

        LoadCommands();
        InitializeComponent();
        EditorTitleBar.Apply(this);
        if (IsBakePreview)
        {
            // Reclaim the space reserved for the editor's details and changes panes.
            DetailsColumn.MinWidth = 0;
            DetailsColumn.Width = new GridLength(0);
            DetailsSplitterColumn.Width = new GridLength(0);
            ChangesRow.MinHeight = 0;
            ChangesRow.Height = new GridLength(0);
            ChangesSplitterRow.Height = new GridLength(0);
        }
        AllowDrop = !IsBakePreview;
        if (!IsBakePreview) LoadRecentSets();

        SceneViewer.Context = RenderContext;
        var gamepad = new CameraGamepad();
        RenderContext.ReadGamepad = () => IsActive && SceneViewer.IsKeyboardFocusWithin && !IsBusy && !loadingBakePreview
            ? gamepad.Poll() : null;
        RenderContext.CanTransformWithGamepad = () => CanMutateScene;
        RenderContext.RunGamepadCommand = RunGamepadCommand;
        RenderContext.Bindings = new GamepadBindings(Settings.LevelEditor_GamepadBindings);
        Settings.StaticPropertyChanged += ControllerSettingsChanged;
        Closed += (_, _) => Settings.StaticPropertyChanged -= ControllerSettingsChanged;
        UndoHistory.PropertyChanged += UndoHistory_PropertyChanged;
        //(an undone paste a dropped step held may have been the last user of its copied actor)
        UndoHistory.Dropped += ReleaseUnused;
        // What's edited with a color picker while it's open is one step
        var pickers = new ColorPickerEdits(this);
        UndoHistory.ContinuousEdit = () => pickers.Current;
        assetPackages = new AssetPackages(RenderContext);
        // What this window has of the copied actors is its own. It shares the clipboard with the other windows from when it's shown until it has closed
        // (a window that's never shown never closes)
        copiedActors = new CopiedActors(this);
        IDisposable clipboard = null;
        SourceInitialized += (_, _) => clipboard ??= ActorClipboard.Join(ClipboardChanged);
        Closed += (_, _) => clipboard?.Dispose();
        OpenFiles.CollectionChanged += (_, _) =>
        {
            foreach (var key in _outlinerGroupStates.Keys
                         .Where(key => key.Name is OpenLevelFile file && !OpenFiles.Contains(file)).ToArray())
            {
                _outlinerGroupStates.Remove(key);
            }
            OnScannedFilesChanged();
        };
    }

    private IMEPackage PackageQueuedForLoad;
    private IReadOnlyList<string> FilesQueuedForLoad;
    private int ExportQueuedForFocusing;

    public LevelEditor(ExportEntry exportToLoad) : this(exportToLoad.FileRef)
    {
        ExportQueuedForFocusing = exportToLoad.UIndex;
    }

    /// <summary>Opens <paramref name="package"/>, which another tool has open</summary>
    public LevelEditor(IMEPackage package) : this()
    {
        PackageQueuedForLoad = package;
        package?.RegisterUse();
    }

    /// <summary>Opens the level files <paramref name="files"/> together</summary>
    public LevelEditor(IReadOnlyList<string> files) : this()
    {
        FilesQueuedForLoad = files;
    }

    private void UpdateScene(object sender, float e)
    {
        string hint = RenderContext.GamepadHint ?? "";
        if (hint == GamepadHelp.Text && (hint.Length == 0 || GamepadMode.Text == RenderContext.GamepadHeading)) return;
        GamepadOverlay.Visibility = hint.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        GamepadMode.Text = RenderContext.GamepadHeading;
        GamepadHelp.Text = hint;
    }

    private void RenderScene(object sender, EventArgs e)
    {
        CheckVolumeShapeEditing();
        UpdateActorPicking();
        ApplyActorLightingEdits();
        ApplyLightEdits();
        UpdateLightHighlights();
        // Meshes created outside a load or refresh (Matinee's actors, a reset) queue their materials too.
        // They use LEX's shader until the next preparation batch, which suspends rendering and shows the busy overlay while loading shaders.
        if (_busyCount == 0 && !PreviewRefreshInProgress && !PreviewShaderPreparationRequested && RenderContext.HasPendingGameShaderLoads)
        {
            PrepareGameShaders();
        }
        if (LightDiagnosticsStale && !RenderContext.LightGizmo.IsDragging && !RenderContext.TransformWidget.IsDragging
            && LightDiagnosticsThrottle.ElapsedMilliseconds > 250)
        {
            RefreshLightingDiagnostics();
        }
        // Match MeshRenderContext.CreateRasterizerState, which disables near/far depth clipping.
        if (UseFrustumCulling) viewFrustum.Update(RenderContext.Camera.ViewProjectionMatrix, depthClipEnabled: false);
        RenderContext.CullingFrustum = UseFrustumCulling ? viewFrustum : null;
        RenderContext.ShowHidden = ShowHidden;
        RenderContext.SolidVolumes = SolidVolumes;
        outlinedHitIds.Clear();
        //(while picking, the outline is of what a click picks)
        if (picking is not null)
        {
            if (RenderContext.HoveredPick is (var hovered, null)) outlinedHitIds.Add(hovered.HitID);
        }
        else if (ShowSelectionOutline)
        {
            foreach (ActorProxy selected in RenderContext.SelectedActors) outlinedHitIds.Add(selected.HitID);
        }
        RenderContext.SetOutlinedHitIDs(outlinedHitIds);
        visibleActors.Clear();
        RenderContext.PickedActors.Clear();
        foreach (ActorProxy actor in RenderContext.DrawList_3D)
        {
            if (!RenderContext.IsActorVisible(actor)) continue;
            visibleActors.Add(actor);
            if (picking?.IsPicked(actor) == true) RenderContext.PickedActors.Add(actor);
        }
        Span<RenderPass> passes = ShowCollision
            ? [RenderPass.Base, RenderPass.Hair, RenderPass.Lighting, RenderPass.Decals, RenderPass.Translucent, RenderPass.Collision]
            : [RenderPass.Base, RenderPass.Hair, RenderPass.Lighting, RenderPass.Decals, RenderPass.Translucent];

        //(after the Lighting pass, the queued light passes are drawn, then light environments' shadows, which darken the lit scene but not translucency)
        RenderContext.RenderPasses(passes, doRenderPass ??= DoRenderPass);

        RenderContext.DrawUI();
    }

    //the frame's actors, which every render pass goes through
    private readonly List<ActorProxy> visibleActors = [];
    //reused per frame to avoid allocating a hit-ID list when updating selection outlines
    private readonly List<int> outlinedHitIds = [];
    //(DoRenderPass, made once rather than each frame)
    private Action<RenderPass> doRenderPass;

    void DoRenderPass(RenderPass pass)
    {
        var actors = pass == RenderPass.Decals
            ? visibleActors.OrderBy(a => (a as DecalActorProxy)?.SortOrder ?? 0)
            : (IEnumerable<ActorProxy>)visibleActors;
        foreach (ActorProxy actor in actors)
        {
            RenderContext.SetHitTestId(actor.HitID);
            //(not while the material editor is open: the selection is often what its edits are seen on)
            if (RenderContext.IsActorSelected(actor) && !IsMaterialEditing)
            {
                if (ShowSelectionTint) RenderContext.RenderFlags |= LevelEditorRenderContext.ShaderFlags.Selected;
                else RenderContext.OnlyWireframeSelected = true;
            }
            actor.Render(RenderContext, pass);
            RenderContext.RenderFlags &= ~LevelEditorRenderContext.ShaderFlags.Selected;
            RenderContext.OnlyWireframeSelected = false;
        }
    }

    /// <summary>Opens the outliner's actor menu over the viewport, for an actor right-clicked there</summary>
    private void ViewportActorMenu(ActorProxy actor)
    {
        //(after the release has finished routing, so the menu taking the mouse doesn't interrupt the viewport's handling of it)
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!RenderContext.IsActorSelected(actor)) return;
            //where its Paste puts a copy
            viewportMenuPoint = Mouse.GetPosition(SceneViewer);
            var menu = (ContextMenu)FindResource("ActorContextMenu");
            menu.DataContext = actor;
            menu.PlacementTarget = SceneViewer;
            menu.Placement = PlacementMode.MousePoint;
            menu.IsOpen = true;
        });
    }

    //UE3's editor viewports are top, front, side and perspective. Shipping levels with views mostly have a camera only in the perspective one
    private const int PerspectiveEditorView = 3;

    /// <summary>
    /// Where the camera starts when <paramref name="levelExport"/> is the first file opened: where it was when the recent set being opened was last closed,
    /// else the level's own perspective editor view, else looking over the whole scene
    /// </summary>
    private void PlaceStartingCamera(ExportEntry levelExport)
    {
        if (pendingRecentSet?.Camera is { } recent)
        {
            PlaceCamera(new Vector3(recent.X, recent.Y, recent.Z), recent.Pitch, recent.Yaw);
        }
        else if (levelExport.Parent is ExportEntry { ClassName: "World" } worldExport
                 && worldExport.GetBinaryData<World>().EditorViews[PerspectiveEditorView] is { } view
                 && (view.CamPosition != Vector3.Zero || view.CamRotation != new Rotator(0, 0, 0)))
        {
            //(stored rotators aren't normalized: a pitch of 60000 is -5536)
            float pitch = ((int)unchecked((short)view.CamRotation.Pitch)).UnrealRotationUnitsToRadians();
            PlaceCamera(view.CamPosition, pitch, view.CamRotation.Yaw.UnrealRotationUnitsToRadians());
        }
        else
        {
            CenterView();
        }
    }

    /// <summary>
    /// Puts the perspective camera at <paramref name="position"/>, looking along <paramref name="pitch"/> and <paramref name="yaw"/> (radians).
    /// The top view is placed over it, clipped at its height, and switching back to perspective returns to it
    /// </summary>
    private void PlaceCamera(Vector3 position, float pitch, float yaw)
    {
        SceneCamera camera = RenderContext.Camera;
        camera.Position = position;
        camera.Pitch = pitch.Clamp(-MathF.PI / 2 + 0.01f, MathF.PI / 2 - 0.01f);
        camera.Yaw = yaw;
        if (camera.IsOrthographic)
        {
            camera.SavePerspectiveState();
            PlaceOrthographicCamera(position.X, position.Y, position.Z);
        }
    }

    private void CenterView()
    {
        if (GetSceneBounds() is BoxSphereBounds fullBounds)
        {
            FocusOnBounds(fullBounds);
        }
        else if (RenderContext.Camera.IsOrthographic)
        {
            PlaceOrthographicCamera(0, 0, RenderContext.Camera.Position.Z);
        }
        else
        {
            RenderContext.Camera.Position = Vector3.Zero;
            RenderContext.Camera.Pitch = -MathF.PI / 5.0f;
            RenderContext.Camera.Yaw = MathF.PI / 4.0f;
        }
    }

    private BoxSphereBounds? GetSceneBounds()
    {
        BoxSphereBounds? fullBounds = null;
        foreach (ActorProxy actor in Actors.Where(a => a is not EditorActorProxy && a.HasSpatialRepresentation))
        {
            BoxSphereBounds bounds = actor.GetBounds();
            fullBounds = fullBounds?.Union(bounds) ?? bounds;
        }
        return fullBounds;
    }

    private const float OrthoDepthMargin = 1000;
    //the scene's lowest point when the top view was last placed, which its depth range reaches below
    private float _orthoSceneBottom;

    /// <summary>
    /// Puts the orthographic camera over (x, y) at <paramref name="clipHeight"/>, the top view's near plane, with a depth range that reaches below everything in the scene
    /// </summary>
    private void PlaceOrthographicCamera(float x, float y, float clipHeight)
    {
        _orthoSceneBottom = GetSceneBounds() is BoxSphereBounds bounds ? bounds.Origin.Z - bounds.BoxExtent.Z : -60_000;
        RenderContext.Camera.Position = new Vector3(x, y, clipHeight);
        UpdateOrthoDepthRange();
        OnPropertyChanged(nameof(TopDownClipHeight));
    }

    private void UpdateOrthoDepthRange() =>
        RenderContext.Camera.OrthoDepthRange = MathF.Max(RenderContext.Camera.Position.Z - _orthoSceneBottom + OrthoDepthMargin, 100_000);

    /// <summary>
    /// The height the top view is clipped at: what's above it isn't drawn, so a level can be seen under its ceilings. It's the top view's camera height,
    /// which starts at the perspective camera's
    /// </summary>
    public float TopDownClipHeight
    {
        get => RenderContext.Camera.IsOrthographic ? RenderContext.Camera.Position.Z : 0;
        set
        {
            if (!RenderContext.Camera.IsOrthographic || RenderContext.Camera.Position.Z == value) return;
            RenderContext.Camera.Position = RenderContext.Camera.Position with { Z = value };
            UpdateOrthoDepthRange();
            OnPropertyChanged();
        }
    }

    private void FocusOnBounds(BoxSphereBounds fullBounds)
    {
        Vector3 origin = fullBounds.Origin;
        if (RenderContext.Camera.IsOrthographic)
        {
            //(focusing keeps the clip height chosen)
            PlaceOrthographicCamera(origin.X, origin.Y, RenderContext.Camera.Position.Z);
            RenderContext.Camera.OrthoWidth = fullBounds.SphereRadius.Clamp(10, float.MaxValue) * 3f;
        }
        else
        {
            float hyp = fullBounds.SphereRadius.Clamp(10, float.MaxValue) * 2;
            (float sin, float cos) = MathF.SinCos(MathF.PI / 2.5f);
            RenderContext.Camera.Position = new Vector3(origin.X, origin.Y + sin * hyp, origin.Z + cos * hyp);
            RenderContext.Camera.OrientTowards(origin);
        }
    }

    #region Actor Loading

    private readonly record struct LoadActorsResult(List<ActorProxy> actors, HashSet<string> ignoredActorClasses);

    private LoadActorsResult LoadActors(Level level, OpenLevelFile owningFile)
    {
        var actors = level.Actors.Where(level.Export.FileRef.IsUExport)
            .SelectMany(index => CreateActorViews(level.Export.FileRef.GetUExport(index), owningFile)).ToList();
        HashSet<string> ignoredActorClasses = actors.Where(a => a.Coverage.Representation == ActorRepresentation.Unsupported)
            .Select(a => a.Export.ClassName).ToHashSet();
        var bases = new AttachmentLookup(actors);
        foreach (var actor in actors)
        {
            actor.ResolveAttachment(bases);
        }
        if (CreateLevelModelView(level, owningFile) is { } bsp) actors.Add(bsp);

        //The level's lights, for rendering static meshes the way the game lights them. (Light actors aren't otherwise shown)
        owningFile.ReloadLights(level, RenderContext);
        //The level's BSP blocks light environments' visibility traces
        RenderContext.SetLevelModel(level.Export.FileRef, level.Model);
        return new(actors, ignoredActorClasses);
    }

    /// <summary>
    /// The views of one of a level's actors: a collection actor's are its components', but not those whose deletion is pending (their views are out of
    /// the scene, which undo can bring back)
    /// </summary>
    private List<ActorProxy> CreateActorViews(ExportEntry actorExport, OpenLevelFile owningFile, IReadOnlySet<ExportEntry> pendingDeletions = null)
    {
        bool isCollection = actorExport.ClassName is "StaticMeshCollectionActor" or "StaticLightCollectionActor";
        List<ActorProxy> views = isCollection
            ? ActorProxy.CreateCollection(this, actorExport)
            : ActorProxy.Create(this, actorExport) is { } actor ? [actor] : [];
        if (isCollection && (pendingDeletions is not null ? pendingDeletions.Count > 0 : owningFile.PendingDeletions.Count > 0))
        {
            var pending = pendingDeletions ?? owningFile.PendingDeletions.Select(d => d.Actor.Export).ToHashSet();
            views.RemoveAll(v =>
            {
                if (v.CollectionOwner is null || !pending.Contains(v.Export)) return false;
                v.Dispose();
                return true;
            });
        }
        foreach (var view in views) view.OwningFile = owningFile;
        return views;
    }

    /// <summary>
    /// Replaces the views of collections and their members with views of them as the package has them, for those it still has, in one remove and one
    /// add. Members' uncommitted edits and undo steps go with their views
    /// </summary>
    /// <returns>The new views</returns>
    private List<ActorProxy> RebuildCollections(IReadOnlySet<ExportEntry> collections, OpenLevelFile file)
    {
        if (collections.Count == 0) return [];
        var removed = new List<ActorProxy>();
        for (int i = file.Actors.Count - 1; i >= 0; i--)
        {
            var actor = file.Actors[i];
            if (actor.Export is not null && collections.Contains(actor.Export)
                || actor.CollectionOwner is { } owner && collections.Contains(owner))
            {
                //(a caller that reselects it does so by its export)
                removed.Add(actor);
            }
        }
        foreach (var actor in removed)
        {
            RenderContext.Registry.Invalidate(actor.Export);
        }
        RemoveActors(removed);

        var pending = file.PendingDeletions.Count > 0 ? file.PendingDeletions.Select(d => d.Actor.Export).ToHashSet() : null;
        var views = new List<ActorProxy>();
        foreach (var collection in collections)
        {
            if (file.Package.GetEntry(collection.UIndex) is ExportEntry newCollection)
            {
                views.AddRange(CreateActorViews(newCollection, file, pending));
            }
        }
        AddActors(views, sort: false);
        return views;
    }

    /// <summary>
    /// The level's BSP surfaces, as one world-geometry entry, or null if it has none (which the file notes, so that a change to the Level that
    /// leaves its model as it was doesn't read it again: <see cref="OpenLevelFile.UndrawnModel"/>)
    /// </summary>
    private LevelModelProxy CreateLevelModelView(Level level, OpenLevelFile owningFile)
    {
        owningFile.UndrawnModel = null;
        if (!level.Export.FileRef.TryGetUExport(level.Model, out ExportEntry modelExport)) return null;
        var bsp = new LevelModelProxy(this, modelExport, level.Export) { OwningFile = owningFile };
        if (bsp.Components.Count > 0) return bsp;
        bsp.Dispose();
        owningFile.UndrawnModel = (level.Model, level.ModelComponents.ToArray());
        return null;
    }

    public void RemoveActor(ActorProxy actor)
    {
        if (actor is not null) RemoveActors([actor]);
    }

    public void RemoveActors(IReadOnlyList<ActorProxy> actors)
    {
        if (actors is not { Count: > 0 }) return;
        List<ActorProxy> removing;
        List<ActorProxy> remaining = null;
        HashSet<ActorProxy> removingSet = null;
        if (actors.Count == 1)
        {
            var single = actors[0];
            if (single is null || !Actors.Contains(single)) return;
            removing = [single];
        }
        else
        {
            var candidates = actors.Where(a => a is not null).ToHashSet();
            if (candidates.Count == 0) return;
            if (candidates.Count == 1)
            {
                var single = candidates.First();
                if (!Actors.Contains(single)) return;
                removing = [single];
            }
            else
            {
                removing = new List<ActorProxy>(Math.Min(candidates.Count, Actors.Count));
                foreach (var existing in Actors)
                {
                    if (candidates.Contains(existing)) removing.Add(existing);
                }
                if (removing.Count == 0) return;
                if (removing.Count > 1)
                {
                    removingSet = removing.ToHashSet();
                    remaining = new List<ActorProxy>(Actors.Count - removing.Count);
                    foreach (var existing in Actors)
                    {
                        if (!removingSet.Contains(existing)) remaining.Add(existing);
                    }
                }
            }
        }

        RemoveFromSelection(removingSet is not null ? removingSet : removing);
        MutateActors(() =>
        {
            if (removing.Count == 1) Actors.Remove(removing[0]);
            else Actors.ReplaceAll(remaining);
        });
        foreach (var actor in removing) actor.Detach();
        if (removing.Count == 1)
        {
            removing[0].OwningFile?.Actors.Remove(removing[0]);
        }
        else
        {
            foreach (var group in removing.Where(a => a.OwningFile is not null).GroupBy(a => a.OwningFile))
            {
                group.Key.Actors.ReplaceAll([.. group.Key.Actors.Where(a => !removingSet.Contains(a))]);
            }
        }
        RenderContext.RemoveActors(removing);
        foreach (var actor in removing) actor.Dispose();
    }

    public void AddActor(ActorProxy actor, bool sort = true)
    {
        if (actor is not null) AddActors([actor], sort);
    }

    public void AddActors(IReadOnlyList<ActorProxy> actors, bool sort = true)
    {
        if (actors is not { Count: > 0 }) return;
        List<ActorProxy> adding;
        if (actors.Count == 1)
        {
            var single = actors[0];
            if (single is null || Actors.Contains(single)) return;
            adding = [single];
        }
        else
        {
            var existing = Actors.ToHashSet();
            adding = new List<ActorProxy>(actors.Count);
            foreach (var actor in actors)
            {
                if (actor is not null && existing.Add(actor)) adding.Add(actor);
            }
            if (adding.Count == 0) return;
        }

        MutateActors(() =>
        {
            if (sort)
            {
                var sorted = new List<ActorProxy>(Actors.Count + adding.Count);
                sorted.AddRange(Actors);
                sorted.AddRange(adding);
                sorted.Sort((a, b) => a.SortIndex.CompareTo(b.SortIndex));
                Actors.ReplaceAll(sorted);
            }
            else if (adding.Count == 1)
            {
                Actors.Add(adding[0]);
            }
            else
            {
                Actors.AddRange(adding);
            }

            ResolveBases(adding);

            if (adding.Count == 1)
            {
                adding[0].OwningFile?.Actors.Add(adding[0]);
            }
            else
            {
                foreach (var group in adding.Where(a => a.OwningFile is not null).GroupBy(a => a.OwningFile))
                {
                    group.Key.Actors.AddRange(group);
                }
            }

            RenderContext.AddActors(adding);
        });
    }

    private void ResolveBases(IReadOnlyList<ActorProxy> added)
    {
        AttachmentLookup bases = null;
        foreach (var actor in added)
        {
            if (actor.HasBase) actor.ResolveAttachment(bases ??= new AttachmentLookup(Actors));
        }
    }

    //a scene edit has already drawn the views and made them their files' actors
    void IActorEditorContext.OnViewsAttached(IReadOnlyList<ActorProxy> views)
    {
        var added = views.Except(Actors).ToList();
        if (added.Count == 0) return;
        MutateActors(() =>
        {
            var sorted = new List<ActorProxy>(Actors.Count + added.Count);
            sorted.AddRange(Actors);
            sorted.AddRange(added);
            sorted.Sort((a, b) => a.SortIndex.CompareTo(b.SortIndex));
            Actors.ReplaceAll(sorted);

            ResolveBases(added);
            foreach (var group in added.Where(v => v.OwningFile is not null).GroupBy(v => v.OwningFile))
            {
                group.Key.ReattachTo(group.ToArray());
            }
        });
        foreach (var light in added.OfType<ILightProxy>()) OnLightEdited(light);
        UpdateGlobalDirtyState();
        RefreshActorLists();
    }

    //the views aren't disposed: the scene edit's caller (an undo step) can attach them again. The scene edit deselected them first (Deselect)
    void IActorEditorContext.OnViewsDetached(IReadOnlyList<ActorProxy> views)
    {
        var going = views.ToHashSet();
        var removed = Actors.Where(going.Contains).ToList();
        if (removed.Count == 0) return;
        //(one goes as a removal, which the Outliner applies as it is; more, in one pass over the list, which the Outliner regroups once)
        MutateActors(() =>
        {
            if (removed.Count == 1) Actors.Remove(removed[0]);
            else Actors.ReplaceAll([.. Actors.Where(a => !going.Contains(a))]);
        });
        foreach (var view in removed)
        {
            view.Detach();
            if (view is ILightProxy light) OnLightEdited(light);
        }
        UpdateGlobalDirtyState();
        RefreshActorLists();
    }

    //without focusing the camera, which would also throw off a drag that's moving the selection
    void IActorEditorContext.Select(IReadOnlyList<ActorProxy> actors) => ShowSelectionInOutliner(actors);

    //(leaving the Outliner's scroll and filter as they are)
    void IActorEditorContext.Deselect(IReadOnlyCollection<ActorProxy> actors) => RemoveFromSelection(actors);

    #endregion

    #region Commands

    public ICommand OpenFileCommand { get; set; }
    public ICommand AddFilesCommand { get; set; }
    public ICommand SaveAllCommand { get; set; }
    public ICommand SaveAsCommand { get; set; }
    public ICommand SaveSingleFileCommand { get; set; }
    public ICommand CloseFileCommand { get; set; }
    public ICommand ToggleTranslateCommand { get; set; }
    public ICommand ToggleRotateCommand { get; set; }
    public ICommand ToggleScaleCommand { get; set; }
    public ICommand ToggleUniformScaleCommand { get; set; }
    public ICommand CommitChangesCommand { get; set; }
    public ICommand LoadRelatedLevelsCommand { get; set; }
    public ICommand FocusSelectedCommand { get; set; }
    public ICommand ToggleLocalCoordsCommand { get; set; }
    public ICommand OpenInPackageEditorCommand { get; set; }
    public ICommand OpenRecentSetCommand { get; set; }
    public ICommand UndoCommand { get; set; }
    public ICommand RedoCommand { get; set; }
    public ICommand DeleteActorCommand { get; set; }
    public ICommand UpgradeActorCommand { get; set; }
    public ICommand BakeSelectedActorsCommand { get; set; }
    public ICommand DuplicateActorCommand { get; set; }
    public ICommand CopyActorCommand { get; set; }
    /// <summary>Pastes the copied actor (<see cref="PasteActor"/>). Its parameter is the menu it's chosen from, if any</summary>
    public ICommand PasteActorCommand { get; set; }
    public ICommand ToggleOrthoViewCommand { get; set; }
    public ICommand FocusFileCommand { get; set; }
    public ICommand SelectChangedActorCommand { get; set; }
    public ICommand SelectLightCommand { get; set; }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        // Handle unmodified shortcuts after controls have had a chance to process the key.
        // Window InputBindings consume these keys even when a text editor has focus.
        if (e.Handled) return;
        // Copy and paste, but not a text editor's
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.C or Key.V)
        {
            //(the window's only text editors)
            if (Keyboard.FocusedElement is TextBoxBase or PasswordBox or ComboBox { IsEditable: true }) return;
            // One copy per press, however long it's held. Ctrl+C with nothing selected is left to whatever else uses it
            if (e.IsRepeat || (e.Key is Key.C ? CopyActor(null) : PasteActor(null))) e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        //wherever focus is, if no control used the key
        if (e.Key is Key.Escape)
        {
            if (RenderContext.IsDragging)
            {
                CancelViewportDrag();
                e.Handled = true;
                return;
            }
            if (placing is not null || sculpting is not null || picking is not null)
            {
                EndPlacement();
                EndSculpting();
                EndActorPicking();
                e.Handled = true;
                return;
            }
            //reshaping: lets go of the points, then stops
            if (IsEditingVolumeShape && Keyboard.FocusedElement is not (TextBoxBase or PasswordBox or ComboBox { IsEditable: true }))
            {
                if (HasVolumePointSelection) VolumeGizmo.ClearSelection();
                else IsEditingVolumeShape = false;
                e.Handled = true;
                return;
            }
            if (Keyboard.FocusedElement is not (TextBoxBase or PasswordBox or ComboBox { IsEditable: true }) && HasSelection)
            {
                ClearSelection();
                e.Handled = true;
                return;
            }
        }
        if (Keyboard.FocusedElement is TextBoxBase or PasswordBox or ComboBox { IsEditable: true }) return;
        //while reshaping, Delete deletes points, never the volume
        if (e.Key is Key.Delete && IsEditingVolumeShape)
        {
            if (HasVolumePointSelection) DeleteVolumePoints();
            e.Handled = true;
            return;
        }

        ICommand command = e.Key switch
        {
            Key.F => FocusSelectedCommand,
            Key.L => ToggleLocalCoordsCommand,
            Key.NumPad5 => ToggleOrthoViewCommand,
            //(with nothing selected, the key is left for whatever else wants it)
            Key.Delete when HasSelection => DeleteActorCommand,
            _ => null
        };
        if (command?.CanExecute(null) == true)
        {
            command.Execute(null);
            e.Handled = true;
        }
    }

    //a drag works in the mode it started in
    private void SetWidgetMode(EWidgetMode mode, string name)
    {
        CancelViewportDrag();
        RenderContext.TransformWidget.Mode = mode;
        CurrentModeName = name;
    }

    /// <summary>
    /// Tells the commands to ask again whether they can run: call when the scene's state they depend on changes (whether it can be changed, the open
    /// files, the history, the selection). WPF asks again by itself only after input or a change of focus, which a background refresh ends without
    /// </summary>
    private void RefreshCommandStates()
    {
        //CommandManager is the UI thread's
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(RefreshCommandStates);
            return;
        }
        CommandManager.InvalidateRequerySuggested();
    }

    private void LoadCommands()
    {
        SetAssignmentPolicyCommand = new RelayCommand(policy => AssignmentPolicy = (LightAssignmentPolicy)policy);
        SetLightingModeCommand = new RelayCommand(mode => LightingMode = (ViewportLightingMode)mode);
        OpenFileCommand = new GenericCommand(OpenFile, () => CanEditScene);
        AddFilesCommand = new GenericCommand(AddFiles, () => CanEditScene);
        SaveAllCommand = new GenericCommand(SaveAllFiles, () => CanEditScene && PackageIsLoaded());
        SaveAsCommand = new GenericCommand(SaveFileAs, () => CanEditScene && PackageIsLoaded());
        SaveSingleFileCommand = new RelayCommand(SaveSingleFileExecute, _ => CanEditScene && PackageIsLoaded());
        CloseFileCommand = new RelayCommand(CloseFileExecute, _ => CanEditScene);
        ToggleTranslateCommand = new GenericCommand(() => SetWidgetMode(EWidgetMode.Translate, "Translate"), PackageIsLoaded);
        ToggleRotateCommand = new GenericCommand(() => SetWidgetMode(EWidgetMode.Rotate, "Rotate"), PackageIsLoaded);
        ToggleScaleCommand = new GenericCommand(() => SetWidgetMode(EWidgetMode.Scale, "Scale"), PackageIsLoaded);
        ToggleUniformScaleCommand = new GenericCommand(() => SetWidgetMode(EWidgetMode.UniformScale, "Uniform Scale"), PackageIsLoaded);
        // Commit, undo and redo are enabled by notifying properties (IsDirty, CanUndo, CanRedo), which a command's CanExecute would override: WPF asks it
        // only when it chooses to, and leaves the buttons as it last found them. What they run checks that the scene can change
        CommitChangesCommand = new GenericCommand(() => CommitChanges());
        LoadRelatedLevelsCommand = new GenericCommand(LoadRelatedLevels, () => CanEditScene && PackageIsLoaded());
        FocusSelectedCommand = new GenericCommand(() =>
        {
            if (PrimarySelectedActor is { } primary)
            {
                if (!ActorFilter(primary)) ActorFilter_TextBox.Clear();
                RevealActorInOutliner(primary);
                FocusOnSelectionBounds();
            }
        }, () => PackageIsLoaded() && RenderContext.SelectedActors.Any(a => a.HasSpatialRepresentation));
        ToggleLocalCoordsCommand = new GenericCommand(() => { CancelViewportDrag(); UseLocalCoordsForWidget = !UseLocalCoordsForWidget; }, PackageIsLoaded);
        OpenInPackageEditorCommand = new GenericCommand(() =>
        {
            if (SelectedActor?.Export is { } export) OpenInPackageEditor(export);
        }, () => CanEditScene && PackageIsLoaded() && SelectedActor is { PackageEditorRefusal: null });
        OpenRecentSetCommand = new RelayCommand(obj => { if (obj is RecentFileSet set) OpenRecentFileSet(set); });
        UndoCommand = new RelayCommand(count => Undo(count as int? ?? 1));
        RedoCommand = new RelayCommand(count => Redo(count as int? ?? 1));
        SelectionBackCommand = new RelayCommand(count => NavigateSelection(goForward: false, count as int? ?? 1));
        SelectionForwardCommand = new RelayCommand(count => NavigateSelection(goForward: true, count as int? ?? 1));
        // The actor menu's items are enabled by what it found when it opened (UpdateContextMenuState), and Copy and Paste by CanPaste, which its refusal
        // notifies: checking every selected actor's refusals whenever WPF asks would be slow, and WPF doesn't ask when they change. What they run checks again
        DeleteActorCommand = new RelayCommand(DeleteActor);
        DuplicateActorCommand = new RelayCommand(DuplicateActor);
        CopyActorCommand = new RelayCommand(parameter => CopyActor(parameter));
        PasteActorCommand = new RelayCommand(parameter => PasteActor(parameter as ContextMenu));
        UpgradeActorCommand = new RelayCommand(UpgradeActor);
        BakeSelectedActorsCommand = new RelayCommand(parameter => OpenLightmassBakerForActors(ResolveActionTargets(parameter)));
        ToggleOrthoViewCommand = new GenericCommand(() => IsOrthographicView = !IsOrthographicView);
        FocusFileCommand = new RelayCommand(parameter =>
        {
            if (parameter is OpenLevelFile file && file.Actors.FirstOrDefault(a => a is not EditorActorProxy && a.HasSpatialRepresentation) is { } actor)
            {
                SelectAndRevealActor(actor);
            }
        });
        SelectChangedActorCommand = new RelayCommand(parameter =>
        {
            if (parameter is ActorProxy actor)
            {
                //a pending deletion isn't in the scene to select
                if (Actors.Contains(actor)) SelectAndRevealActor(actor);
            }
        });
        SelectLightCommand = new RelayCommand(parameter =>
        {
            if (parameter is ActorProxy light)
            {
                SelectAndRevealActor(light);
            }
        });
    }

    #endregion

    #region Undo/Redo
    public UndoHistory UndoHistory { get; } = new();
    private TransformSnapshot? _preEditSnapshot;
    private bool _isApplyingUndoRedo;
    public bool IsApplyingUndoRedo => _isApplyingUndoRedo;

    public bool CanUndo => UndoHistory.CanUndo;
    public bool CanRedo => UndoHistory.CanRedo;

    private void UndoHistory_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        // Both stacks are updated together. Refresh the editor once per change.
        if (e.PropertyName != nameof(UndoHistory.CanUndo)) return;
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        RefreshCommandStates();
        MarkScanStale();
    }

    /// <summary>
    /// Abandons a viewport drag, restoring what it started from, before something that can't happen mid-drag (undo, a mode change, closing a file)
    /// </summary>
    private void CancelViewportDrag()
    {
        if (!RenderContext.IsDragging) return;
        RenderContext.EndDrag(DragEndReason.Cancelled);
        SceneViewer.SyncMouseCapture();
    }

    protected override void OnDeactivated(EventArgs e)
    {
        CancelViewportDrag();
        base.OnDeactivated(e);
    }

    public void Undo_Clicked(object sender, RoutedEventArgs e) => Undo();
    public void Undo() => Undo(1);
    private void Undo(int count)
    {
        if (!CanMutateScene) return;
        CancelViewportDrag();
        if (UndoHistory.CanUndo) ApplyHistory(() => UndoHistory.UndoMultiple(count), "Undo");
    }

    public void Redo_Clicked(object sender, RoutedEventArgs e) => Redo();
    private void Redo(int count = 1)
    {
        if (!CanMutateScene) return;
        CancelViewportDrag();
        if (UndoHistory.CanRedo) ApplyHistory(() => UndoHistory.RedoMultiple(count), "Redo");
    }

    /// <summary>
    /// A step that fails stays in the history where it was and stops the batch.
    /// </summary>
    private void ApplyHistory(Action apply, string name)
    {
        _isApplyingUndoRedo = true;
        try
        {
            apply();
        }
        catch (InvalidOperationException e)
        {
            MessageBox.Show(this, e.Message, $"{name} failed");
        }
        finally
        {
            _isApplyingUndoRedo = false;
            ReconcileSelectionHistory();
            RefreshCommandStates();
            if (SelectedActor is not null)
            {
                _preEditSnapshot = SelectedActor.SnapshotTransform();
            }
            _preEditLightSettings = SelectedLight?.Settings;
        }
    }
    #endregion

    #region Lightmass Baker

    private const string BakeSelectedDefaultToolTip =
        "Opens the Lightmass Baker pre-filtered to bake only the selected actors in editable files (all other actors and files only cast shadows and bounce light).";

    private void BuildMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        string refusal = IsMaterialEditing ? MaterialEditingRefusal : PlanSelectedActorBake(OpenFiles, RenderContext.SelectedActors, RenderContext.PackageCache).Refusal;
        BuildMenuCanBakeSelected = CanEditScene && refusal is null;
        BuildMenuBakeSelectedToolTip = refusal ?? BakeSelectedDefaultToolTip;
        OnPropertyChanged(nameof(BuildMenuCanBakeSelected));
        OnPropertyChanged(nameof(BuildMenuBakeSelectedToolTip));
    }

    private bool CanStartLightmassBaker()
    {
        if (OpenFiles.Count is 0) return false;
        //(it's told which files it may write, which none are meanwhile)
        if (IsMaterialEditing)
        {
            MessageBox.Show(this, MaterialEditingRefusal, "Bake Lighting");
            return false;
        }
        return true;
    }

    private bool ConfirmDirtyFilesForLightmassBaker()
    {
        if (!IsDirty && !OpenFiles.Any(f => !f.IsReadOnly && f.Package.IsModified)) return true;
        return MessageBox.Show(this,
            "The Lightmass Baker bakes files from disk: you must save changes you wish to be part of the bake, and this editor won't show the new lighting until the files are reopened. Open the baker anyway?",
            "Bake Lighting", MessageBoxButton.OKCancel) == MessageBoxResult.OK;
    }

    private void OpenInLightmassBaker_Click(object sender, RoutedEventArgs e)
    {
        if (!CanStartLightmassBaker() || !ConfirmDirtyFilesForLightmassBaker()) return;
        new LightmassBaker.LightmassBakerWindow(OpenFiles.Select(f => (f.FilePath, !f.IsReadOnly))) { AssignmentPolicy = AssignmentPolicy }.Show();
    }

    private void BakeSelectedActorsInLightmassBaker_Click(object sender, RoutedEventArgs e) =>
        OpenLightmassBakerForActors(RenderContext.SelectedActors);

    private void OpenLightmassBakerForActors(IReadOnlyList<ActorProxy> targets)
    {
        if (!CanStartLightmassBaker()) return;
        var (files, _, refusal) = PlanSelectedActorBake(OpenFiles, targets, RenderContext.PackageCache);
        if (refusal is not null)
        {
            MessageBox.Show(this, refusal, "Bake Lighting");
            return;
        }
        if (!ConfirmDirtyFilesForLightmassBaker()) return;
        new LightmassBaker.LightmassBakerWindow(files) { AssignmentPolicy = AssignmentPolicy }.Show();
    }

    /// <summary>
    /// The Lightmass Baker's files for baking the selected actors: every open file, for its shadows and bounced light, of which only the files of
    /// selected actors it can bake (<see cref="BakeInputs.ReceivesBakedLighting"/>) are baked, each with those actors (by InstancedFullPath) as its
    /// actor filter. The baker reads the files on disk, so a selection with a draft, or a bakeable actor in a file with unsaved changes, is refused;
    /// so is one with a bakeable actor in a read-only file, which it can't bake
    /// </summary>
    internal static (List<(string Path, bool Editable, IReadOnlyList<string> Actors)> Files, int BakeableCount, string Refusal)
        PlanSelectedActorBake(IReadOnlyList<OpenLevelFile> openFiles, IReadOnlyList<ActorProxy> targets, PackageCache cache)
    {
        if (targets is not { Count: > 0 }) return ([], 0, "Select one or more actors first.");
        if (targets.Any(actor => actor.IsDraft))
            return ([], 0, "Commit and save the selected actors first: the Lightmass Baker bakes them as they're saved on disk.");
        var unsaved = new HashSet<OpenLevelFile>();
        var readOnly = new HashSet<OpenLevelFile>();
        var byFile = new Dictionary<OpenLevelFile, List<string>>();
        foreach (var actor in targets.Distinct())
        {
            if (actor.OwningFile is not { } file || !BakeInputs.ReceivesBakedLighting(actor, cache)) continue;
            if (file.IsReadOnly) readOnly.Add(file);
            else if (file.Package.IsModified) unsaved.Add(file);
            else
            {
                if (!byFile.TryGetValue(file, out var paths)) byFile[file] = paths = [];
                paths.Add(actor.Export.InstancedFullPath);
            }
        }
        static string Names(IEnumerable<OpenLevelFile> files) => string.Join(", ", files.Select(f => Path.GetFileName(f.FilePath)));
        if (unsaved.Count > 0)
            return ([], 0, $"Save {Names(unsaved)} first: the Lightmass Baker bakes the selected actors as they're saved on disk.");
        if (readOnly.Count > 0)
            return ([], 0, $"Some of the selected actors are in read-only files ({Names(readOnly)}), which can't be baked: deselect them first.");
        int count = byFile.Values.Sum(p => p.Count);
        if (count == 0)
            return ([], 0, "None of the selected actors receive baked static lighting (select static meshes, spline meshes, terrain, or BSP).");
        return (openFiles.Select(f => (f.FilePath, byFile.ContainsKey(f), (IReadOnlyList<string>)byFile.GetValueOrDefault(f))).ToList(), count, null);
    }

    #endregion

    private void RunGamepadCommand(GamepadAction action)
    {
        ICommand command = action switch
        {
            GamepadAction.Focus => FocusSelectedCommand,
            GamepadAction.SelectionForward => SelectionForwardCommand,
            GamepadAction.SelectionBack => SelectionBackCommand,
            GamepadAction.Redo => RedoCommand,
            GamepadAction.Undo => UndoCommand,
            _ => null
        };
        if (command?.CanExecute(null) == true) command.Execute(null);
    }

    private void ControllerSettingsChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Settings.LevelEditor_GamepadBindings))
            RenderContext.Bindings = new GamepadBindings(Settings.LevelEditor_GamepadBindings);
    }

    private void ControllerBindings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ControllerBindingsWindow(RenderContext.Bindings) { Owner = this };
        if (dialog.ShowDialog() == true)
            Settings.LevelEditor_GamepadBindings = dialog.Bindings.Save();
        SceneViewer.Focus();
    }

    private LevelEditorHelpWindow helpWindow;

    private void Help_Click(object sender, RoutedEventArgs e)
    {
        if (helpWindow is null)
        {
            //owned, so it stays over this window while it's read, and closes with it
            helpWindow = new LevelEditorHelpWindow { Owner = this };
            helpWindow.Closed += (_, _) => helpWindow = null;
            helpWindow.Show();
        }
        else
        {
            if (helpWindow.WindowState == WindowState.Minimized) helpWindow.WindowState = WindowState.Normal;
            helpWindow.Activate();
        }
    }

    public void UpdateGlobalDirtyState()
    {
        IsDirty = OpenFiles.Any(f => f.IsDirty);
        RefreshCommandStates();
    }

    private void ActorContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        UpdateContextMenuState((sender as FrameworkElement)?.DataContext as ActorProxy);
        NotifyPasteRefusal();
    }

    /// <summary>Lists or unlists an actor pending deletion in the change list</summary>
    internal void ShowPendingDeletion(ActorProxy actor, bool pending)
    {
        if (pending) pendingDeletionActors.Add(actor);
        else pendingDeletionActors.Remove(actor);
    }

    private void OnPendingChangeCountChanged()
    {
        OnPropertyChanged(nameof(PendingChangeCount));
        OnPropertyChanged(nameof(HasPendingChanges));
    }

    private bool PackageIsLoaded() => OpenFiles.Count > 0;

    private void OnActorPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ActorProxy.Shape))
        {
            NotifyVolumeShape();
            return;
        }
        if (e.PropertyName is not (nameof(ActorProxy.Location) or nameof(ActorProxy.Rotation) or nameof(ActorProxy.DrawScale) or nameof(ActorProxy.DrawScale3D))) return;
        // Which lights reach the selection depends on its bounds. Refreshed once a drag ends
        LightDiagnosticsStale = true;
        if (PreviewRefreshInProgress)
        {
            _preEditSnapshot = selectedActor?.SnapshotTransform();
            return;
        }
        if (_isApplyingUndoRedo || RenderContext.TransformWidget.IsDragging) return;

        if (sender is ActorProxy actor && _preEditSnapshot is { } before)
        {
            var after = actor.SnapshotTransform();
            if (!before.Equals(after))
            {
                UndoHistory.Push(new TransformAction(actor, before, after, DescribeTransformEdit(actor, before, after)));
                _preEditSnapshot = after;
            }
        }
    }

    // The details panel edits one component at a time. A whole vector can also be assigned at once.
    private static string DescribeTransformEdit(ActorProxy actor, TransformSnapshot before, TransformSnapshot after)
    {
        string name = actor.HistoryName;
        string VectorEdit(string field, Vector3 from, Vector3 to) =>
            (from.X != to.X, from.Y != to.Y, from.Z != to.Z) switch
            {
                (true, false, false) => $"Set X {field} of {name} to {to.X:0.###}",
                (false, true, false) => $"Set Y {field} of {name} to {to.Y:0.###}",
                (false, false, true) => $"Set Z {field} of {name} to {to.Z:0.###}",
                _ => $"Set {field} of {name}"
            };

        if (before.Location != after.Location) return VectorEdit("position", before.Location, after.Location);
        if (before.DrawScale3D != after.DrawScale3D) return VectorEdit("scale", before.DrawScale3D, after.DrawScale3D);
        if (before.DrawScale != after.DrawScale) return $"Set uniform scale of {name} to {after.DrawScale:0.###}";
        var from = before.Rotation;
        var to = after.Rotation;
        return (from.Roll != to.Roll, from.Pitch != to.Pitch, from.Yaw != to.Yaw) switch
        {
            (true, false, false) => $"Set roll of {name} to {actor.RollDegrees:0.##}°",
            (false, true, false) => $"Set pitch of {name} to {actor.PitchDegrees:0.##}°",
            (false, false, true) => $"Set yaw of {name} to {actor.YawDegrees:0.##}°",
            _ => $"Set rotation of {name}"
        };
    }

    private void OnWidgetDragComplete(IReadOnlyList<(ActorProxy Actor, TransformSnapshot Before, TransformSnapshot After)> changes)
    {
        if (changes is null || changes.Count == 0) return;
        var widget = RenderContext.TransformWidget;
        string target = changes.Count == 1 ? changes[0].Actor.HistoryName
            : $"{changes.Count} actors [{ActorProxy.HistoryLevels(changes.Select(change => change.Actor))}]";
        var axis = widget.CurrentAxis;
        string description = widget.IsGamepadDrag ? $"Transform {target}" : widget.Mode switch
        {
            EWidgetMode.Translate when axis is EWidgetAxis.XY or EWidgetAxis.YZ or EWidgetAxis.XZ => $"Move {target} in the {axis} plane",
            EWidgetMode.Translate => axis == EWidgetAxis.None ? $"Move {target}" : $"Move {target} along {axis}",
            EWidgetMode.Rotate => axis == EWidgetAxis.None ? $"Rotate {target}" : $"Rotate {target} around {axis}",
            EWidgetMode.Scale => axis == EWidgetAxis.None ? $"Scale {target}" : $"Scale {target} along {axis}",
            EWidgetMode.UniformScale => $"Scale {target} uniformly",
            _ => throw new ArgumentOutOfRangeException(nameof(widget.Mode))
        };
        if (changes.Count == 1)
        {
            var (actor, before, after) = changes[0];
            UndoHistory.Push(new TransformAction(actor, before, after, description));
            if (actor == selectedActor) _preEditSnapshot = after;
        }
        else
        {
            UndoHistory.Push(new MultiTransformAction(changes, description));
        }
    }

    #region Window Lifecycle

    private void LevelEditor_Closing(object sender, CancelEventArgs e)
    {
        if (e.Cancel) return;
        if (IsBusy || PreviewRefreshInProgress || loadingBakePreview)
        {
            // Background loads and saves are still using the scene and its packages
            e.Cancel = true;
            MessageBox.Show(this, "The Level Editor can't close until it has finished" + (string.IsNullOrEmpty(BusyText) ? "." : $": {BusyText}"),
                "Level Editor is busy");
            return;
        }

        if (!ConfirmCloseFiles("Close anyway?"))
        {
            e.Cancel = true;
            return;
        }

        CloseAllFiles();
        PackageQueuedForLoad?.Dispose();
        PackageQueuedForLoad = null;
        ReleaseAll();
        terrainWindow?.CloseForGood();
        //a search of the game's files for missing assets
        scanCancellation?.Cancel();
        scanCancellation?.Dispose();
        scanCancellation = null;

        PreviewClosed = true;
        PreviewUpdateTimer.Stop();
        PendingPreviewUpdates.Clear();
        RenderContext.PackageCache.PackageUpdated -= QueuePreviewUpdate;
        RenderContext.UpdateScene -= UpdateScene;
        RenderContext.RenderScene -= RenderScene;
        RenderContext.ActorPicked -= ViewportActorPicked;
        RenderContext.ActorMenuRequested -= ViewportActorMenu;

        UndoHistory.PropertyChanged -= UndoHistory_PropertyChanged;
        UndoHistory.Dropped -= ReleaseUnused;
        UndoHistory.Clear();

        SceneViewer.Dispose();
        // (what terrains were drawn from)
        ReleaseTerrainBuilds();

        Settings.LevelEditor_CameraSpeed = (int)MathF.Round(CameraSpeed);
    }

    private void LevelEditor_Loaded(object sender, RoutedEventArgs e)
    {
        RenderContext.UpdateScene += UpdateScene;
        RenderContext.RenderScene += RenderScene;
        RenderContext.ActorPicked += ViewportActorPicked;
        RenderContext.ActorMenuRequested += ViewportActorMenu;

        if (PackageQueuedForLoad is not null || FilesQueuedForLoad is not null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (PackageQueuedForLoad is { } package)
                {
                    PackageQueuedForLoad = null;
                    _ = LoadQueuedPackageAsync(package);
                }
                else if (FilesQueuedForLoad is { } files)
                {
                    FilesQueuedForLoad = null;
                    _ = LoadFilesAsync(files);
                }

                Activate();
            }));
        }
    }

    private async Task LoadQueuedPackageAsync(IMEPackage package)
    {
        try
        {
            await LoadPackageAsync(package);
        }
        finally
        {
            package.Dispose();
        }
    }

    #endregion

    #region UI Properties

    private float _posIncrement = 10f;
    public float PosIncrement
    {
        get => _posIncrement;
        set => SetProperty(ref _posIncrement, value);
    }

    private float _rotIncrement = 5f;
    public float RotIncrement
    {
        get => _rotIncrement;
        set => SetProperty(ref _rotIncrement, value);
    }

    private float _scaleIncrement = 0.1f;
    public float ScaleIncrement
    {
        get => _scaleIncrement;
        set => SetProperty(ref _scaleIncrement, value);
    }

    private string textBelowActors;
    public string TextBelowActors { get => textBelowActors; set => SetProperty(ref textBelowActors, value); }

    private string _currentModeName = "Translate";
    public string CurrentModeName { get => _currentModeName; set => SetProperty(ref _currentModeName, value); }

    /// <summary>Tint the selected actors' surfaces blue in the viewport, kept between sessions</summary>
    public bool ShowSelectionTint
    {
        get => Settings.LevelEditor_ShowSelectionTint;
        set
        {
            if (Settings.LevelEditor_ShowSelectionTint == value) return;
            Settings.LevelEditor_ShowSelectionTint = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Outline the selected actor in the viewport, kept between sessions</summary>
    public bool ShowSelectionOutline
    {
        get => Settings.LevelEditor_ShowSelectionOutline;
        set
        {
            if (Settings.LevelEditor_ShowSelectionOutline == value) return;
            Settings.LevelEditor_ShowSelectionOutline = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Draw volumes' faces see-through in their color, kept between sessions</summary>
    public bool SolidVolumes
    {
        get => Settings.LevelEditor_SolidVolumes;
        set
        {
            if (Settings.LevelEditor_SolidVolumes == value) return;
            Settings.LevelEditor_SolidVolumes = value;
            OnPropertyChanged();
        }
    }

    private void VolumeColors_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new VolumeColorsWindow(OpenFiles.SelectMany(f => f.Actors).Where(a => a.IsVolume)) { Owner = this };
        dialog.ShowDialog();
        SceneViewer.Focus();
    }

    private void CategoryVisibility_Click(object sender, RoutedEventArgs e)
    {
        new CategoryVisibilityWindow { Owner = this }.ShowDialog();
        SceneViewer.Focus();
    }

    /// <summary>Units per second the camera flies at, kept between sessions</summary>
    public float CameraSpeed
    {
        get => RenderContext.CameraSpeed;
        set
        {
            if (RenderContext.CameraSpeed == value) return;
            RenderContext.CameraSpeed = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Whether time-based material effects move in the viewport (<see cref="Scene3D.MeshRenderContext.MaterialTimeTicks"/>)</summary>
    public bool MaterialTimeTicks
    {
        get => RenderContext.MaterialTimeTicks;
        set
        {
            if (RenderContext.MaterialTimeTicks == value) return;
            RenderContext.MaterialTimeTicks = value;
            OnPropertyChanged();
        }
    }

    private bool _isOrthographicView;
    public bool IsOrthographicView
    {
        get => _isOrthographicView;
        set
        {
            if (SetProperty(ref _isOrthographicView, value))
            {
                if (value)
                {
                    //clipped where the camera is, so the view from inside a room is of that room, not its ceiling
                    float eyeHeight = RenderContext.Camera.EyePosition.Z;
                    RenderContext.Camera.SavePerspectiveState();
                    RenderContext.Camera.IsOrthographic = true;
                    var pos = RenderContext.Camera.Position;
                    PlaceOrthographicCamera(pos.X, pos.Y, eyeHeight);
                    float focusDepth = RenderContext.Camera.FocusDepth;
                    RenderContext.Camera.OrthoWidth = MathF.Max(focusDepth * 4f, 500f);
                }
                else
                {
                    RenderContext.Camera.IsOrthographic = false;
                    RenderContext.Camera.RestorePerspectiveState();
                    OnPropertyChanged(nameof(TopDownClipHeight));
                }
            }
        }
    }

    private void ResetUncommittedChanges_Click(object sender, RoutedEventArgs e)
    {
        if (IsMaterialEditing)
        {
            MessageBox.Show(this, MaterialEditingRefusal, "Reset confirmation");
            return;
        }
        if (IsDirty && MessageBox.Show("Are you sure you want to reset uncommitted changes?", "Reset confirmation", MessageBoxButton.YesNo) is MessageBoxResult.Yes)
        {
            var selectionReplacements = new Dictionary<ActorId, ActorId>();
            foreach (var file in OpenFiles)
            {
                //(first, so what's reloaded is drawn without them; its material sessions' undo steps are orphaned with them)
                DiscardMaterialsOf(file);
                ReloadFile(file, selectionReplacements);
            }
            UndoHistory.RemoveOrphaned();
            PruneSelectionHistory(selectionReplacements);
            ReleaseUnused();
        }
    }

    #endregion



    #region Busy variables

    private bool _isBusy;
    // Loading, Save As and preview refreshes can overlap, so the editor is busy until each has ended. (Package saves are tracked by SavingFiles)
    private int _busyCount;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value)) RefreshCommandStates();
        }
    }

    private bool _isBusyTaskbar;

    public bool IsBusyTaskbar
    {
        get => _isBusyTaskbar;
        set => SetProperty(ref _isBusyTaskbar, value);
    }

    private string _busyText;

    public string BusyText
    {
        get => _busyText;
        set => SetProperty(ref _busyText, value);
    }

    /// <summary>
    /// Marks the start of an operation the editor must wait for. Pair each call with <see cref="EndBusy"/>
    /// </summary>
    public virtual void SetBusy(string text = null)
    {
        //a nested operation without its own text keeps its outer operation's
        if (!IsBusy || text is not null) BusyText = text;
        _busyCount++;
        UpdateIsBusy();
    }
    public virtual void EndBusy()
    {
        if (_busyCount > 0) _busyCount--;
        UpdateIsBusy();
        //(once what ended it has finished)
        if (pendingMaterialChoice is not null) Dispatcher.InvokeAsync(GiveChosenMaterial);
    }

    // Files whose packages are being saved. Tracked by file rather than counted, so that a save whose end is never reported
    // (because its file was closed, and so stopped being a user of the package) can't leave the editor busy for good
    private readonly HashSet<OpenLevelFile> SavingFiles = [];

    public void HandleSaveStateChange(OpenLevelFile file, bool isSaving)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => HandleSaveStateChange(file, isSaving));
            return;
        }
        if (isSaving ? SavingFiles.Add(file) : SavingFiles.Remove(file))
        {
            if (isSaving) BusyText = "Saving";
            UpdateIsBusy();
        }
    }

    private void StopTrackingSave(OpenLevelFile file)
    {
        if (SavingFiles.Remove(file)) UpdateIsBusy();
    }

    private void UpdateIsBusy() => IsBusy = _busyCount > 0 || SavingFiles.Count > 0;

    #endregion
}
