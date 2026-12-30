using LegendaryExplorer.Misc;
using LegendaryExplorer.Misc.AppSettings;
using LegendaryExplorer.SharedUI;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Misc;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.SharpDX;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SkeletalMesh = LegendaryExplorerCore.Unreal.BinaryConverters.SkeletalMesh;

namespace LegendaryExplorer.UserControls.ExportLoaderControls
{
    /// <summary>
    /// Interaction logic for MeshRenderer.xaml
    /// </summary>
    public partial class MeshRenderer : ExportLoaderControl
    {
        private static readonly string[] parsableClasses = ["SkeletalMesh", "StaticMesh", "FracturedStaticMesh", "BioSocketSupermodel", "ModelComponent", "Model"];
        private static readonly RenderPass[] RenderPasses = [RenderPass.Base, RenderPass.Hair, RenderPass.Lighting, RenderPass.Decals, RenderPass.Translucent];

        #region 3D

        public MeshRenderContext MeshContext { get; }

        private bool _rotating = Settings.Meshplorer_ViewRotating;
        private bool _renderWireframe;
        private bool _renderSolid = true;
        private bool _firstperson;

        public bool Rotating
        {
            get => _rotating;
            set
            {
                if (SetProperty(ref _rotating, value))
                {
                    Settings.Meshplorer_ViewRotating = value;
                    Settings.Save();
                }
            }
        }

        public bool RenderWireframe
        {
            get => _renderWireframe;
            set => SetProperty(ref _renderWireframe, value);
        }

        public bool RenderSolid
        {
            get => _renderSolid;
            set => SetProperty(ref _renderSolid, value);
        }

        public bool FirstPerson
        {
            get => _firstperson;
            set
            {
                if (SetProperty(ref _firstperson, value))
                {
                    MeshContext.Camera.FirstPerson = value;
                }
            }
        }

        private int _currentLOD;
        public int CurrentLOD
        {
            get => _currentLOD;
            set => SetProperty(ref _currentLOD, value);
        }
        public ObservableCollectionExtended<string> LODPicker { get; } = new();

        #region DISPLAY OPTIONS
        private System.Windows.Media.Color _backgroundColor = Colors.White;
        public System.Windows.Media.Color BackgroundColor
        {
            get => _backgroundColor;
            set
            {
                if (SetProperty(ref _backgroundColor, value))
                {
                    if (MeshContext != null)
                    {
                        MeshContext.BackgroundColor = value;
                    }
                    if (!startingUp)
                    {
                        Settings.Meshplorer_BackgroundColor = value.ToString();
                        Settings.Save();
                    }
                }
            }
        }
        #endregion

        private ModelPreview<LEVertex> Preview;
        private ModelPreview<WorldVertex> WorldPreview;

        /// <summary>
        /// Value is true after _Loaded is called. False after _Unloaded (which if in tab control, is called when different tab is selected)
        /// </summary>
        private bool ControlIsLoaded;
        private Mesh<WorldVertex> STMCollisionMesh;
        private SharpDX.Direct3D11.Buffer SkeletonVertexBuffer;
        private int SkeletonVertexCount;
        private Vector3[] SkeletonBonePositions; // Unreal-space positions for all bones (for label projection)
        private Action ViewportLoadAction;
        private int _loadGeneration;
        private bool _loadingShaders;
        private bool _pendingEmptyCaches;
        private bool _disposed;

        // Load game shaders on a background thread so the UI doesn't stall on first load.
        // OT/UDK materials don't queue shader loads and automatically fall back to LEX's shader.
        private async void LoadGameShaders()
        {
            if (_disposed || _loadingShaders || !MeshContext.HasPendingGameShaderLoads)
            {
                return;
            }
            _loadingShaders = true;
            BusyText = "Loading game shaders...";
            BusyProgressIndeterminate = true;
            IsBusy = true;
            try
            {
                await Task.Run(() => MeshContext.LoadPendingGameShaders()).ConfigureAwait(true);
            }
            catch (Exception e)
            {
                // Materials that failed to load fall back to LEX's shader when rendered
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
                if (CurrentLoadedExport == null)
                {
                    MeshContext.EmptyCaches();
                    return;
                }
            }
            if (MeshContext.HasPendingGameShaderLoads)
            {
                LoadGameShaders();
            }
        }

        private void SceneContext_RenderScene(object sender, EventArgs e)
        {
            if (CurrentLOD < 0) { CurrentLOD = 0; }

            if (RenderSolid && !_loadingShaders)
            {
                if (Preview is not null && CurrentLOD < Preview.LODs.Count)
                {
                    MeshContext.Wireframe = false;
                    MeshContext.RenderPasses(RenderPasses, pass => Preview.Render(pass, MeshContext, CurrentLOD));
                }
                else if (WorldPreview is not null && CurrentLOD < WorldPreview.LODs.Count)
                {
                    MeshContext.Wireframe = false;
                    var lod = WorldPreview.LODs[CurrentLOD];
                    if (lod.Sections.Count > 0)
                    {
                        MeshContext.RenderPasses(RenderPasses, pass => WorldPreview.Render(pass, MeshContext, CurrentLOD));
                    }
                    else
                    {
                        MeshContext.DefaultEffect.PrepDraw(MeshContext.ImmediateContext, MeshContext.AlphaBlendState, MeshContext.GetWorldConstants(lod.Mesh.LocalToWorld));
                        MeshContext.DefaultEffect.RenderObject(MeshContext.ImmediateContext, lod.Mesh, MeshContext.DefaultTextureView);
                    }
                }
            }

            if (RenderWireframe)
            {
                if (Preview is not null && CurrentLOD < Preview.LODs.Count)
                {
                    MeshContext.RenderMeshAsWireframe(Preview.LODs[CurrentLOD].Mesh);
                }
                else if (WorldPreview is not null && CurrentLOD < WorldPreview.LODs.Count)
                {
                    MeshContext.RenderMeshAsWireframe(WorldPreview.LODs[CurrentLOD].Mesh);
                }
            }

            if (IsStaticMesh && ShowCollisionMesh && STMCollisionMesh != null)
            {
                MeshContext.RenderMeshAsWireframe(STMCollisionMesh);
            }

            if (IsSkeletalMesh && ShowSkeleton && SkeletonVertexBuffer != null && SkeletonVertexCount > 0)
            {
                RenderSkeleton();
            }
        }

        private void RenderSkeleton()
        {
            var ctx = MeshContext.ImmediateContext;

            // Clear depth buffer so skeleton renders on top of the mesh
            MeshContext.ClearDepthBuffer();

            MeshContext.Wireframe = false;
            MeshContext.DefaultEffect.PrepDraw(ctx, MeshContext.AlphaBlendState, MeshContext.GetWorldConstants(Matrix4x4.Identity));

            // Bind skeleton vertex buffer and switch to line topology
            ctx.InputAssembler.SetVertexBuffers(0, new SharpDX.Direct3D11.VertexBufferBinding(SkeletonVertexBuffer, WorldVertex.Stride, 0));
            ctx.InputAssembler.PrimitiveTopology = SharpDX.Direct3D.PrimitiveTopology.LineList;
            ctx.PixelShader.SetShaderResource(0, MeshContext.WhiteTexView);

            // Draw skeleton lines (non-indexed)
            ctx.Draw(SkeletonVertexCount, 0);

            // Restore triangle topology
            ctx.InputAssembler.PrimitiveTopology = SharpDX.Direct3D.PrimitiveTopology.TriangleList;

            // Project bone positions to screen space for index labels
            if (SkeletonBonePositions != null)
            {
                for (int i = 0; i < SkeletonBonePositions.Length; i++)
                {
                    if (MeshContext.WorldToPixel(SkeletonBonePositions[i], out Vector2 pixel))
                    {
                        MeshContext.ScreenLabels.Add(new ScreenLabel(pixel.X, pixel.Y, i.ToString()));
                    }
                }
            }
        }

        private void CenterView()
        {
            if (CurrentLOD >= 0)
            {
                BoxSphereBounds? bounds = null;
                if (Preview != null && CurrentLOD < Preview.LODs.Count)
                {
                    bounds = Preview.LODs[CurrentLOD].Mesh.TransformedBounds;
                }
                else if (WorldPreview != null && CurrentLOD < WorldPreview.LODs.Count)
                {
                    bounds = WorldPreview.LODs[CurrentLOD].Mesh.TransformedBounds;
                }

                if (bounds is { } b)
                {
                    MeshContext.Camera.Position = b.Origin;
                    MeshContext.Camera.Pitch = -MathF.PI / 7.0f;
                    if (MeshContext.Camera.FirstPerson)
                    {
                        MeshContext.Camera.Position -= MeshContext.Camera.CameraForward * MeshContext.Camera.FocusDepth;
                    }
                }
                else
                {
                    MeshContext.Camera.Position = Vector3.Zero;
                    MeshContext.Camera.Pitch = -MathF.PI / 5.0f;
                    MeshContext.Camera.Yaw = MathF.PI / 4.0f;
                }
            }
        }
        #endregion

        #region Busy variables
        private bool _isBusy;

        private readonly Stopwatch sw = new();
        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                if (_isBusy && !value)
                {
                    sw.Stop();
                    Debug.WriteLine($"MeshRenderer busy time: {sw.Elapsed}");
                }
                else if (!_isBusy && value)
                {
                    sw.Reset();
                    sw.Start();
                }

                if (SetProperty(ref _isBusy, value))
                {
                    IsBusyChanged?.Invoke(this, EventArgs.Empty); //caller will just fetch and update this value
                }
            }
        }

        private bool _busyProgressIndeterminate = true;

        public bool BusyProgressIndeterminate
        {
            get => _busyProgressIndeterminate;
            set => SetProperty(ref _busyProgressIndeterminate, value);
        }

        private string _busyText;

        public string BusyText
        {
            get => _busyText;
            set => SetProperty(ref _busyText, value);
        }

        private int _busyProgressBarMax = 100;

        public int BusyProgressBarMax
        {
            get => _busyProgressBarMax;
            set => SetProperty(ref _busyProgressBarMax, value);
        }

        private int _busyProgressBarValue;
        public int BusyProgressBarValue
        {
            get => _busyProgressBarValue;
            set => SetProperty(ref _busyProgressBarValue, value);
        }

        #endregion

        #region Bindings
        private bool _isStaticMesh;
        public bool IsStaticMesh
        {
            get => _isStaticMesh;
            set => SetProperty(ref _isStaticMesh, value);
        }

        private bool _isModel;
        public bool IsModel
        {
            get => _isModel;
            set => SetProperty(ref _isModel, value);
        }

        private bool _isSkeletalMesh;
        public bool IsSkeletalMesh
        {
            get => _isSkeletalMesh;
            set => SetProperty(ref _isSkeletalMesh, value);
        }

        private bool _isBrush;
        public bool IsBrush
        {
            get => _isBrush;
            set => SetProperty(ref _isBrush, value);
        }

        private bool _showCollisionMesh;
        public bool ShowCollisionMesh
        {
            get => _showCollisionMesh;
            set => SetProperty(ref _showCollisionMesh, value);
        }

        private bool _showSkeleton;
        public bool ShowSkeleton
        {
            get => _showSkeleton;
            set => SetProperty(ref _showSkeleton, value);
        }

        private float _cameraPitch, _cameraYaw, _cameraX, _cameraY, _cameraZ, _cameraFOV, _cameraZNear;
        public float CameraPitch
        {
            get => _cameraPitch;
            set => SetProperty(ref _cameraPitch, value);
        }

        public float CameraYaw
        {
            get => _cameraYaw;
            set => SetProperty(ref _cameraYaw, value);
        }

        public float CameraX
        {
            get => _cameraX;
            set => SetProperty(ref _cameraX, value);
        }

        public float CameraY
        {
            get => _cameraY;
            set => SetProperty(ref _cameraY, value);
        }

        public float CameraZ
        {
            get => _cameraZ;
            set => SetProperty(ref _cameraZ, value);
        }

        public float CameraFOV
        {
            get => _cameraFOV;
            set
            {
                if (SetProperty(ref _cameraFOV, value))
                {
                    MeshContext.Camera.FOV = MathUtil.DegreesToRadians(value);
                }
            }
        }

        public float CameraZNear
        {
            get => _cameraZNear;
            set
            {
                if (SetProperty(ref _cameraZNear, value))
                {
                    MeshContext.Camera.ZNear = value;
                }
            }
        }

        private bool _useDegrees = true, _useRadians, _useUnreal;

        public bool UseDegrees
        {
            get => _useDegrees;
            set => SetProperty(ref _useDegrees, value);
        }

        public bool UseRadians
        {
            get => _useRadians;
            set => SetProperty(ref _useRadians, value);
        }

        public bool UseUnreal
        {
            get => _useUnreal;
            set => SetProperty(ref _useUnreal, value);
        }

        #endregion

        private readonly bool startingUp;
        public MeshRenderer() : base("Mesh Renderer")
        {
            startingUp = true;
            DataContext = this;
            LoadCommands();
            InitializeComponent();
            MeshContext = new MeshRenderContext { UseGameShaders = true };
            if (ColorConverter.ConvertFromString(Settings.Meshplorer_BackgroundColor) is System.Windows.Media.Color color)
            {
                BackgroundColor = color;
            }
            SceneViewer.Context = MeshContext;
            SceneViewer.Loaded += (_, _) =>
            {
                if (MeshContext.IsReady)
                {
                    ViewportLoadAction?.Invoke();
                }
                ViewportLoadAction = null;
            };

            startingUp = false;
        }

        public ICommand UModelExportCommand { get; set; }
        public ICommand ExportToFileCommand { get; set; }
        public ICommand ReplaceFromFileCommand { get; set; }
        public ICommand ExportTexturesCommand { get; set; }

        private void LoadCommands()
        {
            UModelExportCommand = new GenericCommand(EnsureUModelAndExport, CanExportMesh);
            ExportToFileCommand = new GenericCommand(ExportToFile, CanExportMesh);
            ReplaceFromFileCommand = new GenericCommand(ReplaceFromFile, CanReplaceFromFile);
            ExportTexturesCommand = new GenericCommand(ExportTextures, CanExportTextures);
        }

        /// <summary>
        /// Set to true to disable editing actions (mesh replacement). Hosts that show game files
        /// read-only, like the asset database, set this; mirrors TextureViewerExportLoader.ViewerModeOnly.
        /// </summary>
        public bool ViewerModeOnly
        {
            get => (bool)GetValue(ViewerModeOnlyProperty);
            set => SetValue(ViewerModeOnlyProperty, value);
        }

        public static readonly DependencyProperty ViewerModeOnlyProperty = DependencyProperty.Register(
            nameof(ViewerModeOnly), typeof(bool), typeof(MeshRenderer), new PropertyMetadata(false, ViewerModeOnlyCallback));

        private static void ViewerModeOnlyCallback(DependencyObject obj, DependencyPropertyChangedEventArgs e)
        {
            MeshRenderer i = (MeshRenderer)obj;
            i.OnPropertyChanged(nameof(ViewerModeOnly));
        }

        public event EventHandler IsBusyChanged;

        private bool CanExportMesh() => CurrentLoadedExport != null && (IsStaticMesh || IsSkeletalMesh);

        public static bool CanParseStatic(ExportEntry exportEntry)
        {
            return !exportEntry.IsDefaultObject &&
                   (parsableClasses.Contains(exportEntry.ClassName, StringComparer.OrdinalIgnoreCase) ||
                    (exportEntry.ClassName.CaseInsensitiveEquals("BrushComponent") && exportEntry.GetProperty<StructProperty>("BrushAggGeom") != null) ||
                    (exportEntry.Game.IsMEGame() && exportEntry.ClassName.CaseInsensitiveEquals("StaticMeshComponent") && exportEntry.GetProperty<ObjectProperty>("StaticMesh")?.Value != 0));
        }

        public override bool CanParse(ExportEntry exportEntry)
        {
            return CanParseStatic(exportEntry);
        }

        public override void LoadExport(ExportEntry exportEntry)
        {
            UnloadExport();
            int loadGeneration = ++_loadGeneration;
            if (exportEntry == null)
                return;

            if (exportEntry.ClassName is "StaticMeshComponent")
            {
                var mesh = exportEntry.GetProperty<ObjectProperty>("StaticMesh")?.ResolveToExport(exportEntry.FileRef, MeshContext.PackageCache);
                if (mesh == null)
                {
                    return;
                }
                var mats = exportEntry.GetProperty<ArrayProperty<ObjectProperty>>("Materials");
                if (mats != null)
                {
                    OverlayMaterials = mats.Select(x => x.Value != 0 ? x.ResolveToExport(exportEntry.FileRef, MeshContext.PackageCache) : null).Cast<IEntry>().ToList();
                }
                exportEntry = mesh;
            }

            CurrentLoadedExport = exportEntry;
            CurrentLOD = 0;

            List<IEntry> overlayMaterials = OverlayMaterials;
            OverlayMaterials = null;

            ExportEntry targetExport = CurrentLoadedExport;
            Func<object> loadMesh;

            if (targetExport.ClassName is "StaticMesh" or "FracturedStaticMesh")
            {
                IsStaticMesh = true;
                BusyText = "Fetching assets";
                BusyProgressIndeterminate = true;
                IsBusy = true;
                loadMesh = () => ObjectBinary.From<StaticMesh>(targetExport);
            }
            else if (targetExport.IsA("SkeletalMesh"))
            {
                IsSkeletalMesh = true;
                BusyText = "Fetching assets";
                BusyProgressIndeterminate = true;
                IsBusy = true;
                loadMesh = () => ObjectBinary.From<SkeletalMesh>(targetExport);
            }
            else if (targetExport.ClassName == "BrushComponent")
            {
                IsBrush = true;
                loadMesh = () => targetExport.GetProperty<StructProperty>("BrushAggGeom");
            }
            else if (targetExport.ClassName == "ModelComponent")
            {
                IsModel = true;
                BusyText = "Fetching assets";
                BusyProgressIndeterminate = true;
                IsBusy = true;
                loadMesh = () => ObjectBinary.From<ModelComponent>(targetExport);
            }
            else if (targetExport.ClassName == "Model")
            {
                IsModel = true;
                BusyText = "Fetching assets";
                BusyProgressIndeterminate = true;
                IsBusy = true;
                loadMesh = () => ObjectBinary.From<Model>(targetExport);
            }
            else
            {
                return;
            }

            Task.Run(loadMesh).ContinueWithOnUIThread(prevTask =>
            {
                IsBusy = false;
                if (_disposed || loadGeneration != _loadGeneration || CurrentLoadedExport != targetExport)
                {
                    // In the time since the previous task was started, the export has been unloaded or changed
                    return;
                }
                if (prevTask.IsFaulted)
                {
                    MeshContext.ErrorText = (prevTask.Exception?.InnerException ?? prevTask.Exception)?.FlattenException();
                    return;
                }
                if (prevTask.Result is { } meshObject)
                {
                    void LoadPreviewAction()
                    {
                        if (_disposed || loadGeneration != _loadGeneration || CurrentLoadedExport != targetExport)
                        {
                            return;
                        }
                        MeshContext.ErrorText = null;
                        DisposePreviewResources();

                        try
                        {
                            switch (meshObject)
                            {
                                case StaticMesh statM:
                                    STMCollisionMesh = MeshContext.GetMeshFromAggGeom(statM.GetCollisionMeshProperty(targetExport.FileRef));
                                    if (statM.LODModels.Length > 0)
                                    {
                                        Preview = new ModelPreview<LEVertex>(MeshContext, statM, 0, materialOverrides: overlayMaterials);
                                        float radius = statM.Bounds.SphereRadius > 0
                                            ? statM.Bounds.SphereRadius
                                            : Preview.LODs[0].Mesh.TransformedBounds.SphereRadius;
                                        MeshContext.Camera.FocusDepth = MathF.Max(radius * 1.2f, 10f);
                                    }
                                    break;
                                case SkeletalMesh skm:
                                    Preview = new ModelPreview<LEVertex>(MeshContext, skm);
                                    float skmRadius = skm.Bounds.SphereRadius > 0
                                        ? skm.Bounds.SphereRadius
                                        : (Preview.LODs.Count > 0 ? Preview.LODs[0].Mesh.TransformedBounds.SphereRadius : 100f);
                                    MeshContext.Camera.FocusDepth = MathF.Max(skmRadius * 1.2f, 10f);
                                    BuildSkeletonLineBuffer(skm);
                                    break;
                                case StructProperty structProp: // BrushComponent
                                    var brushMesh = MeshContext.GetMeshFromAggGeom(structProp);
                                    if (brushMesh != null)
                                    {
                                        WorldPreview = new ModelPreview<WorldVertex>(MeshContext, brushMesh);
                                        MeshContext.Camera.FocusDepth = MathF.Max(brushMesh.TransformedBounds.SphereRadius * 1.2f, 10f);
                                    }
                                    break;
                                case ModelComponent mc:
                                    var mcPmd = new PreloadedModelData
                                    {
                                        meshObject = mc,
                                        sections = [],
                                        Materials = [],
                                    };
                                    var mcMesh = GetMeshFromModelComponent(mc, mcPmd);
                                    WorldPreview = new ModelPreview<WorldVertex>(MeshContext, mcMesh, mcPmd);
                                    MeshContext.Camera.FocusDepth = MathF.Max(mcMesh.TransformedBounds.SphereRadius * 1.2f, 10f);
                                    break;
                                case Model m:
                                    var modelPmd = new PreloadedModelData
                                    {
                                        meshObject = m,
                                        sections = [],
                                        Materials = [],
                                    };
                                    var modelMesh = GetMeshFromModelSubcomponents(m, modelPmd);
                                    WorldPreview = new ModelPreview<WorldVertex>(MeshContext, modelMesh, modelPmd);
                                    MeshContext.Camera.FocusDepth = MathF.Max(modelMesh.TransformedBounds.SphereRadius * 1.2f, 10f);
                                    break;
                            }
                        }
                        catch (Exception ex)
                        {
                            MeshContext.ErrorText = ex.FlattenException();
                        }

                        LODPicker.ClearEx();
                        int lodCount = Preview?.LODs.Count ?? WorldPreview?.LODs.Count ?? 0;
                        for (int i = 0; i < lodCount; i++)
                        {
                            LODPicker.Add($"LOD{i}");
                        }
                        CurrentLOD = 0;
                        CenterView();

                        LoadGameShaders();
                    }

                    LODPicker.ClearEx();
                    // clearing the LODPicker will set CurrentLOD to -1
                    // if it is -1, meshes will not render.
                    CurrentLOD = 0;

                    // We can't call graphics methods until the render control has been loaded by WPF - only then will it have initialized D3D.
                    if (MeshContext.IsReady)
                    {
                        LoadPreviewAction();
                    }
                    else
                    {
                        ViewportLoadAction = LoadPreviewAction;
                    }
                }
            });
        }

        private void DisposePreviewResources()
        {
            Preview?.Dispose();
            Preview = null;
            WorldPreview?.Dispose();
            WorldPreview = null;
            STMCollisionMesh?.Dispose();
            STMCollisionMesh = null;
            SkeletonVertexBuffer?.Dispose();
            SkeletonVertexBuffer = null;
            SkeletonVertexCount = 0;
            SkeletonBonePositions = null;
        }

        /// <summary>
        /// Material overrides for a mesh
        /// </summary>
        public List<IEntry> OverlayMaterials { get; set; }

        /// <summary>
        /// Unified replace import, shared with the mesh explorer: picks glTF/glb for any mesh, or
        /// PSK/PSKX for skeletal meshes, and replaces the loaded mesh with its contents.
        /// </summary>
        private void ReplaceFromFile()
        {
            var export = CurrentLoadedExport;
            if (export == null || export.FileRef == null)
            {
                return;
            }
            MeshImportExportHelper.ReplaceMeshFromFile(Window.GetWindow(this) as WPFBase, this, export.FileRef, export);
        }

        private bool CanReplaceFromFile() => !ViewerModeOnly && GltfHelper.CanReplaceMesh(CurrentLoadedExport);

        /// <summary>
        /// Exports every texture used by the loaded mesh through the shared texture export helper
        /// (one subfolder per material), the same path as the package editor's texture context items.
        /// </summary>
        private void ExportTextures()
        {
            TextureImportExportHelper.ExportMeshMaterialTexturesToFolder(CurrentLoadedExport);
        }

        private bool CanExportTextures() => TextureImportExportHelper.CanExportMeshMaterialTextures(CurrentLoadedExport);

        /// <summary>
        /// Unified export, shared with the package editor's "Export Mesh" context menu item: first lets the
        /// user pick the file type in the save dialog (GLB default, glTF, PSKX, plus PSK for skeletal meshes),
        /// then asks about textures based on the chosen format.
        /// </summary>
        private void ExportToFile()
        {
            MeshImportExportHelper.ExportMeshToFile(Window.GetWindow(this) as WPFBase, this, Pcc, CurrentLoadedExport);
        }

        /// <summary>
        /// Exports via UModel after ensuring
        /// </summary>
        public void EnsureUModelAndExport()
        {
            if (CurrentLoadedExport == null) return;
            var savewarning = CurrentLoadedExport.FileRef.IsModified ? MessageBoxResult.None : MessageBoxResult.OK;

            // show if we have not shown before
            if (savewarning == MessageBoxResult.None)
            {
                savewarning = Xceed.Wpf.Toolkit.MessageBox.Show(null,
                                                                "Exporting a model via UModel requires this package to be saved. Confirm it's OK to save this package before UModel processes exporting from this file.",
                                                                "Package save warning",
                                                                MessageBoxButton.OKCancel,
                                                                MessageBoxImage.Exclamation);
            }
            if (savewarning == MessageBoxResult.OK)
            {
                CurrentLoadedExport.FileRef.Save();

                var bw = new BackgroundWorker();
                bw.DoWork += EnsureUModel_BackgroundThread;
                bw.RunWorkerCompleted += (_, b) =>
                {
                    if (b.Result is string message)
                    {
                        BusyText = "Error downloading umodel";
                        MessageBox.Show($"An error occurred fetching umodel. Please comes to the ME3Tweaks Discord for assistance.\n\n{message}", "Error fetching umodel");
                    }
                    else if (b.Result == null)
                    {
                        UModelHelper.ExportViaUModel(Window.GetWindow(this), CurrentLoadedExport);
                    }

                    IsBusy = false;
                };
                bw.RunWorkerAsync();
            }
        }

        private void CameraPropsMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is TextBlock t)
            {
                var text = t.Text.Substring(t.Text.IndexOf(':') + 1).Trim();
                Clipboard.SetText(text);
            }
        }

        public void EnsureUModel_BackgroundThread(object sender, DoWorkEventArgs args)
        {
            // Pass error message back
            args.Result = UModelHelper.EnsureUModel(
                () => IsBusy = true,
                maxProgress => BusyProgressBarMax = maxProgress,
                currentProgress => BusyProgressBarValue = currentProgress,
                busyText => BusyText = busyText
                );
        }

        private string ResolveAndRecordMaterial(IMEPackage package, int materialUIndex, List<IEntry> materials, HashSet<string> seenMaterials)
        {
            if (materialUIndex == 0)
            {
                return null;
            }
            ExportEntry matExport = null;
            if (package.TryGetUExport(materialUIndex, out var localExp))
            {
                matExport = localExp;
            }
            else if (package.TryGetImport(materialUIndex, out var matImp))
            {
                matExport = EntryImporter.ResolveImport(matImp, MeshContext.PackageCache);
                if (matExport == null)
                {
                    Debug.WriteLine("Could not find import material: " + package.GetEntryString(materialUIndex));
                }
            }
            if (matExport == null)
            {
                return null;
            }
            if (seenMaterials.Add(matExport.InstancedFullPath))
            {
                materials.Add(matExport);
            }
            return matExport.InstancedFullPath;
        }

        private Mesh<WorldVertex> GetMeshFromModelSubcomponents(Model model, PreloadedModelData pmd)
        {
            var vertexList = new List<WorldVertex>(model.VertexBuffer.Length);
            var triangles = new List<Triangle>();
            var seenMaterials = new HashSet<string>();
            IMEPackage package = model.Export.FileRef;

            foreach (var vertex in model.VertexBuffer)
            {
                // We don't know the normal vectors yet
                vertexList.Add(new WorldVertex(new Vector3(vertex.Position.X, vertex.Position.Y, vertex.Position.Z), Vector4.Zero, new Vector2(vertex.TexCoord.X, vertex.TexCoord.Y)));
            }
            Span<WorldVertex> vertsSpan = CollectionsMarshal.AsSpan(vertexList);

            foreach (var mcExp in package.Exports.Where(x => x.ClassName == "ModelComponent" && !x.IsDefaultObject))
            {
                var mc = ObjectBinary.From<ModelComponent>(mcExp);
                if (mc.Model == model.Self)
                {
                    foreach (var modelElement in mc.Elements)
                    {
                        foreach (var node in modelElement.Nodes)
                        {
                            var matchingNode = model.Nodes[node];
                            if (matchingNode.NumVertices < 3) continue;
                            var surface = model.Surfs[matchingNode.iSurf];
                            string materialName = ResolveAndRecordMaterial(package, surface.Material, pmd.Materials, seenMaterials);
                            uint triCount = (uint)(matchingNode.NumVertices - 2);
                            pmd.sections.Add(new ModelPreviewSection(materialName, (uint)triangles.Count * 3, triCount));

                            for (uint i = 2; i < matchingNode.NumVertices; i++)
                            {
                                triangles.Add(new Triangle((uint)matchingNode.iVertexIndex, (uint)matchingNode.iVertexIndex + i - 1, (uint)matchingNode.iVertexIndex + i));
                            }
                            // Overwrite the normal vectors of the included vertices now that we know them
                            Vector3 normal = model.Vectors[surface.vNormal];
                            for (int i = 0; i < matchingNode.NumVertices; i++)
                            {
                                vertsSpan[matchingNode.iVertexIndex + i].Normal = new Vector4(normal, 1);
                            }
                        }
                    }
                }
            }

            return new Mesh<WorldVertex>(MeshContext.Device, triangles, vertexList);
        }

        private Mesh<WorldVertex> GetMeshFromModelComponent(ModelComponent mc, PreloadedModelData pmd)
        {
            IMEPackage package = mc.Export.FileRef;
            var parentModel = ObjectBinary.From<Model>(package.GetUExport(mc.Model));
            var vertices = new List<WorldVertex>(parentModel.Points.Length);
            var seenMaterials = new HashSet<string>();

            foreach (var point in parentModel.Points)
            {
                vertices.Add(new WorldVertex(new Vector3(point.X, point.Y, point.Z), Vector4.Zero, Vector2.Zero));
            }

            var triangles = new List<Triangle>();

            foreach (var modelElement in mc.Elements)
            {
                uint startIndex = (uint)triangles.Count * 3;
                foreach (var node in modelElement.Nodes)
                {
                    var matchingNode = parentModel.Nodes[node];
                    if (matchingNode.NumVertices < 3) continue;

                    var vert0 = parentModel.Verts[matchingNode.iVertPool];

                    for (uint i = 2; i < matchingNode.NumVertices; i++)
                    {
                        var tri = new Triangle((uint)vert0.pVertex, (uint)parentModel.Verts[matchingNode.iVertPool + i - 1].pVertex, (uint)parentModel.Verts[matchingNode.iVertPool + i].pVertex);
                        triangles.Add(tri); // 0 is the base point. The rest of the triangles share this point
                    }
                }
                uint triCount = (uint)triangles.Count - startIndex / 3;
                if (triCount > 0)
                {
                    string materialName = ResolveAndRecordMaterial(package, modelElement.Material, pmd.Materials, seenMaterials);
                    pmd.sections.Add(new ModelPreviewSection(materialName, startIndex, triCount));
                }
            }

            return new Mesh<WorldVertex>(MeshContext.Device, triangles, vertices);
        }

        private void BuildSkeletonLineBuffer(SkeletalMesh skm)
        {
            SkeletonVertexBuffer?.Dispose();
            SkeletonVertexBuffer = null;
            SkeletonVertexCount = 0;
            SkeletonBonePositions = null;

            MeshBone[] bones = skm.RefSkeleton;
            if (bones == null || bones.Length == 0) return;

            // Compute bind-pose world positions by walking the bone hierarchy
            // Same algorithm as AnimPlayer constructor
            var bindPose = new Matrix4x4[bones.Length];
            var worldPositions = new Vector3[bones.Length];

            for (int i = 0; i < bones.Length; i++)
            {
                var bone = bones[i];
                var localTransform = Matrix4x4.CreateFromQuaternion(bone.Orientation)
                                   * Matrix4x4.CreateTranslation(bone.Position);

                if (bone.ParentIndex >= 0 && bone.ParentIndex < i)
                {
                    bindPose[i] = localTransform * bindPose[bone.ParentIndex];
                }
                else
                {
                    bindPose[i] = localTransform;
                }

                worldPositions[i] = bindPose[i].Translation;
            }

            SkeletonBonePositions = worldPositions;

            // Build line vertex pairs: each bone draws a line to its parent
            var lineVertices = new List<WorldVertex>();
            var boneNormal = new Vector4(1, 1, 1, 1); // Max brightness in shader lambert calculation

            for (int i = 1; i < bones.Length; i++)
            {
                int parentIdx = bones[i].ParentIndex;
                if (parentIdx >= 0 && parentIdx < i)
                {
                    lineVertices.Add(new WorldVertex(worldPositions[parentIdx], boneNormal, Vector2.Zero));
                    lineVertices.Add(new WorldVertex(worldPositions[i], boneNormal, Vector2.Zero));
                }
            }

            if (lineVertices.Count == 0) return;

            SkeletonVertexCount = lineVertices.Count;

            // Serialize vertices into a float array for the GPU buffer
            int floatsPerVertex = WorldVertex.Stride / 4;
            float[] vertexData = new float[floatsPerVertex * lineVertices.Count];
            Span<float> dataSpan = vertexData.AsSpan();
            for (int i = 0, fi = 0; i < lineVertices.Count; i++, fi += floatsPerVertex)
            {
                lineVertices[i].ToFloats(dataSpan[fi..]);
            }

            SkeletonVertexBuffer = SharpDX.Direct3D11.Buffer.Create(
                MeshContext.Device,
                SharpDX.Direct3D11.BindFlags.VertexBuffer,
                vertexData);
        }

        private void MeshRenderer_Unloaded(object sender, RoutedEventArgs e)
        {
            Debug.WriteLine("MESHRENDERER UNLOADED");
            if (Parent is TabItem { Parent: TabControl tc })
            {
                tc.SelectionChanged -= MeshRendererWPF_HostingTabSelectionChanged;
            }
            MeshContext.UpdateScene -= SceneContext_UpdateScene;
            MeshContext.RenderScene -= SceneContext_RenderScene;
            ControlIsLoaded = false;
        }

        private void MeshRenderer_Loaded(object sender, RoutedEventArgs e)
        {
            if (!ControlIsLoaded)
            {
                Debug.WriteLine("MESHRENDERER ONLOADED");
                if (Parent is TabItem { Parent: TabControl tc })
                {
                    tc.SelectionChanged += MeshRendererWPF_HostingTabSelectionChanged;
                }
                ControlIsLoaded = true;
                MeshContext.UpdateScene += SceneContext_UpdateScene;
                MeshContext.RenderScene += SceneContext_RenderScene;
                if (Parent is not TabItem ti || ti.IsSelected)
                {
                    SceneViewer?.SetShouldRender(true);
                }
            }
        }

        private void SceneContext_UpdateScene(object sender, float timeStep)
        {
            if (ControlIsLoaded && Rotating)
            {
                MeshContext.Camera.Yaw += 0.3f * timeStep;
            }

            Vector3 eyePosition = MeshContext.Camera.EyePosition;

            if (UseDegrees)
            {
                CameraPitch = MathUtil.RadiansToDegrees(MeshContext.Camera.Pitch);
                CameraYaw = MathUtil.RadiansToDegrees(MeshContext.Camera.Yaw);
            }
            else if (UseRadians)
            {
                CameraPitch = MeshContext.Camera.Pitch;
                CameraYaw = MeshContext.Camera.Yaw;
            }
            else if (UseUnreal)
            {
                CameraPitch = MeshContext.Camera.Pitch.RadiansToUnrealRotationUnits();
                CameraYaw = MeshContext.Camera.Yaw.RadiansToUnrealRotationUnits();
            }

            CameraX = eyePosition.X;
            CameraY = eyePosition.Y;
            CameraZ = eyePosition.Z;

            CameraFOV = MathUtil.RadiansToDegrees(MeshContext.Camera.FOV);
            CameraZNear = MeshContext.Camera.ZNear;
        }

        public override void UnloadExport()
        {
            _loadGeneration++;
            ViewportLoadAction = null;
            IsBrush = false;
            IsSkeletalMesh = false;
            IsStaticMesh = false;
            IsModel = false;
            CurrentLoadedExport = null;
            DisposePreviewResources();
            if (_loadingShaders)
            {
                _pendingEmptyCaches = true;
            }
            else
            {
                SceneViewer?.Context?.EmptyCaches();
            }
        }

        public override void PopOut()
        {
            if (CurrentLoadedExport != null)
            {
                var elhw = new ExportLoaderHostedWindow(new MeshRenderer { ViewerModeOnly = ViewerModeOnly }, CurrentLoadedExport)
                {
                    Title = $"Mesh Renderer - {CurrentLoadedExport.UIndex} {CurrentLoadedExport.InstancedFullPath} - {CurrentLoadedExport.FileRef.FilePath}"
                };
                elhw.Show();
            }
        }

        public override void PoppedOut(ExportLoaderHostedWindow window)
        {
            SceneViewer?.SetShouldRender(true);
        }

        public override void Dispose()
        {
            _disposed = true;
            _loadGeneration++;
            ViewportLoadAction = null;
            if (Parent is TabItem { Parent: TabControl tc })
            {
                tc.SelectionChanged -= MeshRendererWPF_HostingTabSelectionChanged;
            }
            DisposePreviewResources();
            if (SceneViewer is { Context: not null })
            {
                MeshContext.RenderScene -= SceneContext_RenderScene;
                MeshContext.UpdateScene -= SceneContext_UpdateScene;
            }
            CurrentLoadedExport = null;
            SceneViewer?.Dispose();
            SceneViewer = null;
        }

        private void MeshRendererWPF_HostingTabSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (Parent is TabItem ti)
            {
                if (e.AddedItems.Contains(ti))
                {
                    SceneViewer?.SetShouldRender(true);
                }
                else if (e.RemovedItems.Contains(ti))
                {
                    SceneViewer?.SetShouldRender(false);
                }
            }
        }

        private void MeshRendererWPF_OnKeyUp(object sender, KeyEventArgs e)
        {
            SceneViewer?.OnKeyUp(sender, e);
        }

        private void MeshRendererWPF_OnKeyDown(object sender, KeyEventArgs e)
        {
            SceneViewer?.OnKeyDown(sender, e);
        }
    }
}
