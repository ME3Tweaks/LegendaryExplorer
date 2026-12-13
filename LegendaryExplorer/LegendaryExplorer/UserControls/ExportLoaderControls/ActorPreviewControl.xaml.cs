using LegendaryExplorer.Tools.LevelEditor;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using System;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace LegendaryExplorer.UserControls.ExportLoaderControls;

public partial class ActorPreviewControl : ExportLoaderControl, IActorEditorContext
{
    public LevelEditorRenderContext RenderContext { get; } = new();
    public bool IsApplyingUndoRedo => false;

    private ActorProxy _actor;
    private bool _controlIsLoaded;
    private bool _loadingShaders;
    private bool _pendingEmptyCaches;
    private bool _disposed;

    private bool _showWireframe;
    public bool ShowWireframe
    {
        get => _showWireframe;
        set
        {
            SetProperty(ref _showWireframe, value);
            RenderContext.Wireframe = value;
        }
    }

    private bool _showCollision;
    public bool ShowCollision
    {
        get => _showCollision;
        set => SetProperty(ref _showCollision, value);
    }

    // Load game shaders on a background thread so the UI doesn't stall on first load.
    // OT/UDK materials don't queue shader loads and automatically fall back to LEX's shader.
    private async void LoadGameShaders()
    {
        if (_disposed || _loadingShaders || !RenderContext.HasPendingGameShaderLoads)
        {
            return;
        }
        _loadingShaders = true;
        IsBusy = true;
        BusyText = "Loading game shaders...";
        try
        {
            await Task.Run(() => RenderContext.LoadPendingGameShaders()).ConfigureAwait(true);
        }
        catch (Exception e)
        {
            //materials that failed to load will be retried, and fall back to LEX's shader, when rendered
            Debug.WriteLine($"Failed to load game shaders: {e}");
        }
        finally
        {
            _loadingShaders = false;
            IsBusy = false;
        }
        if (_disposed)
        {
            return;
        }
        if (_pendingEmptyCaches)
        {
            _pendingEmptyCaches = false;
            if (_actor is null)
            {
                RenderContext.EmptyCaches();
                return;
            }
        }
        if (RenderContext.HasPendingGameShaderLoads)
        {
            LoadGameShaders();
        }
    }

    private readonly Action<RenderPass> renderActor;

    public ActorPreviewControl() : base("Actor Preview")
    {
        renderActor = pass => _actor?.Render(RenderContext, pass);
        DataContext = this;
        InitializeComponent();
        SceneViewer.Context = RenderContext;
        RenderContext.UseGameShaders = true;
        RenderContext.Camera.FirstPerson = false;
        //this previews a single actor, so show it even if it's hidden in game
        RenderContext.ShowHidden = true;
        SceneViewer.Loaded += SceneViewer_Loaded;
        SceneViewer.Unloaded += SceneViewer_Unloaded;
    }

    private void SceneViewer_Loaded(object sender, RoutedEventArgs e)
    {
        if (_controlIsLoaded)
        {
            if (CurrentLoadedExport is not null && _actor is null)
            {
                LoadActor();
            }
            return;
        }

        _controlIsLoaded = true;
        RenderContext.RenderScene += OnRenderScene;
        if (Parent is TabItem { Parent: TabControl tc })
            tc.SelectionChanged += HostingTabSelectionChanged;
    }

    private void SceneViewer_Unloaded(object sender, RoutedEventArgs e)
    {
        if (Parent is TabItem { Parent: TabControl tc })
            tc.SelectionChanged -= HostingTabSelectionChanged;
    }

    private void HostingTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Parent is TabItem ti)
        {
            bool shouldRender = e.AddedItems.Contains(ti);
            SceneViewer?.SetShouldRender(shouldRender);
        }
    }

    private void OnRenderScene(object sender, EventArgs e)
    {
        if (_loadingShaders)
        {
            return;
        }
        Span<RenderPass> passes = ShowCollision
            ? [RenderPass.Base, RenderPass.Hair, RenderPass.Lighting, RenderPass.Decals, RenderPass.Translucent, RenderPass.Collision]
            : [RenderPass.Base, RenderPass.Hair, RenderPass.Lighting, RenderPass.Decals, RenderPass.Translucent];
        RenderContext.RenderPasses(passes, renderActor);
        RenderContext.DrawUI();
    }

    /// <summary>
    /// Actor classes the level editor shows, but that have no useful standalone preview (lights are icons; spline lofts need their connected points)
    /// </summary>
    private static readonly FrozenSet<string> ExcludedClasses = new[] { "Light", "SplineLoftActor" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public override bool CanParse(ExportEntry exportEntry) =>
        !exportEntry.IsDefaultObject && ActorProxy.CanCreate(exportEntry) && !exportEntry.IsA(ExcludedClasses);

    public override void LoadExport(ExportEntry exportEntry)
    {
        UnloadExport();
        CurrentLoadedExport = exportEntry;
        if (IsLoaded)
        {
            LoadActor();
        }
    }

    private void LoadActor()
    {
        IsBusy = true;
        try
        {
            _actor = ActorProxy.Create(this, CurrentLoadedExport);
            if (_actor is null)
            {
                RenderContext.ErrorText = $"Could not create preview object of type: '{CurrentLoadedExport.ClassName}'";
            }
            else
            {
                RenderContext.ErrorText = null;
                RenderContext.LoadActors([_actor]);
                RenderContext.Camera.Position = _actor.GetBounds().Origin;
            }
        }
        catch (Exception ex)
        {
            RenderContext.ErrorText = ex.FlattenException();
        }
        IsBusy = false;

        LoadGameShaders();
    }

    public override void UnloadExport()
    {
        if (_actor is not null)
        {
            RenderContext.RemoveActors([_actor]);
            _actor.Dispose();
            _actor = null;
        }
        if (_loadingShaders)
        {
            _pendingEmptyCaches = true;
        }
        else
        {
            RenderContext.EmptyCaches();
        }
        CurrentLoadedExport = null;
    }

    public override void PopOut() =>
        new ExportLoaderHostedWindow(new ActorPreviewControl(), CurrentLoadedExport).Show();

    public override void Dispose()
    {
        _disposed = true;
        RenderContext.RenderScene -= OnRenderScene;
        _actor?.Dispose();
        _actor = null;
        SceneViewer?.Dispose();
    }


    #region Busy variables
    private bool _isBusy;

    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    private string _busyText;

    public string BusyText
    {
        get => _busyText;
        set => SetProperty(ref _busyText, value);
    }

    #endregion
}
