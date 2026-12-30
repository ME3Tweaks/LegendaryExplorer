using LegendaryExplorer.Misc;
using LegendaryExplorer.Resources;
using LegendaryExplorerCore.Gammtek;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using SharpDX.D3DCompiler;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Input;
using Color = System.Windows.Media.Color;
using DW = SharpDX.DirectWrite;
using LECTexture2D = LegendaryExplorerCore.Unreal.Classes.Texture2D;

namespace LegendaryExplorer.Tools.LevelEditor.Scene3D;

public enum ViewportLightingMode
{
    Level,
    Neutral,
    Unlit,
    Preview
}

/// <summary>
/// A text label to be drawn at a screen-space position as a D2D overlay.
/// </summary>
public struct ScreenLabel(float x, float y, string text)
{
    public float X = x;
    public float Y = y;
    public string Text = text;
}

/// <summary>
/// A material drawn in another's place in a level (<see cref="MeshRenderContext.MaterialSubstitutes"/>), except as the parent of the instances that
/// keep the other (<paramref name="KeptBy"/>, as they are in their package; null for none): those a swap leaves on it. Two are the same if they keep the
/// same instances, whichever sets hold them (what changed is drawn again: LevelEditor.RefreshMaterialSubstitutes)
/// </summary>
internal readonly record struct MaterialSubstitute(ExportEntry Replacement, IReadOnlySet<ExportEntry> KeptBy = null)
{
    public bool Equals(MaterialSubstitute other) => Replacement == other.Replacement &&
        (KeptBy is not { Count: > 0 } ? other.KeptBy is not { Count: > 0 } : other.KeptBy is { Count: > 0 } && KeptBy.SetEquals(other.KeptBy));

    public override int GetHashCode() => Replacement?.GetHashCode() ?? 0;
}

/// <summary>
/// A terrain's cached materials drawn in place of its own in a level (<see cref="MeshRenderContext.TerrainSubstitutes"/>): resources compiled for what
/// its layers are drawn with there (TerrainMaterialBuild), by layer mask, whose textures' indices are into <paramref name="Package"/>, which has their
/// shaders
/// </summary>
internal sealed record TerrainSubstitute(IMEPackage Package, IReadOnlyDictionary<ulong, TerrainMaterialResource> Resources);

/// <summary>
/// Handles rendering of mesh data
/// </summary>
public partial class MeshRenderContext : RenderContext
{
    // Set by views that opt into culling; null keeps the existing preview behavior.
    public ViewFrustum CullingFrustum { get; set; }

    /// <summary>
    /// The current flags for rendering textures. This renderer does not support 'SetAlphaAsBlack' or 'ReconstructZ'
    /// </summary>
    public ShaderFlags RenderFlags = ShaderFlags.EnableRedChannel | ShaderFlags.EnableGreenChannel | ShaderFlags.EnableBlueChannel | ShaderFlags.EnableAlphaChannel;

    /// <summary>The flags that tint what's drawn, which <see cref="SelectionColor"/> follows</summary>
    public const ShaderFlags SelectionTintFlags = ShaderFlags.Selected | ShaderFlags.Highlighted;
    /// <summary>What's being drawn is selected but its surfaces aren't tinted: only its wireframes (volumes, collision) are drawn as <see cref="ShaderFlags.Selected"/></summary>
    public bool OnlyWireframeSelected;
    //UE3's DefaultSelectedMaterialColor (BaseEngine.ini)
    private static readonly Vector4 SelectedMaterialColor = new(0.04f, 0.02f, 0.24f, 1);
    //LevelEditorRenderContext.HighlightColor, linear, at 35%
    private static readonly Vector4 HighlightedMaterialColor = new(0.35f, 0.122f, 0.0033f, 1);

    /// <summary>
    /// UE3's SelectionColor material parameter for what's being drawn: every game material adds it to its emissive and takes it off its diffuse
    /// (FMaterialResource::CompileProperty), so it shows on dark surfaces and in every light pass. LevelEditorShader.hlsl's SelectionColor matches it.
    /// The modulated shadows leave it alone (PSMainApplyModulation), as the light passes do, so a shadow doesn't hide it
    /// </summary>
    public Vector4 SelectionColor => (RenderFlags & ShaderFlags.Selected) != 0 ? SelectedMaterialColor
        : (RenderFlags & ShaderFlags.Highlighted) != 0 ? HighlightedMaterialColor
        : Vector4.Zero;

    private uint[] outlinedHitBits = [];
    private uint[] outlinedHitBitsScratch = [];
    private int outlinedWordCount;
    private bool outlinedHitBitsDirty;

    /// <summary>Sets the hit proxy IDs whose pixels the resolve outlines. Pass null or empty for none.</summary>
    public void SetOutlinedHitIDs(IReadOnlyList<int> hitIds)
    {
        int maxId = -1;
        if (hitIds is not null)
        {
            for (int i = 0; i < hitIds.Count; i++)
            {
                int id = hitIds[i];
                if (id >= 0 && id > maxId) maxId = id;
            }
        }
        int neededWords = maxId < 0 ? 0 : (maxId >> 5) + 1;
        if (neededWords == 0)
        {
            if (outlinedWordCount != 0)
            {
                Array.Clear(outlinedHitBits, 0, outlinedWordCount);
                outlinedWordCount = 0;
                outlinedHitBitsDirty = true;
            }
            return;
        }
        if (outlinedHitBitsScratch.Length < neededWords)
        {
            outlinedHitBitsScratch = new uint[Math.Max(neededWords, 256)];
        }
        Array.Clear(outlinedHitBitsScratch, 0, neededWords);
        for (int i = 0; i < hitIds.Count; i++)
        {
            int id = hitIds[i];
            if (id >= 0) outlinedHitBitsScratch[id >> 5] |= 1u << (id & 31);
        }
        bool changed = neededWords != outlinedWordCount
            || !outlinedHitBitsScratch.AsSpan(0, neededWords).SequenceEqual(outlinedHitBits.AsSpan(0, outlinedWordCount));
        if (!changed) return;
        if (outlinedHitBits.Length < neededWords)
        {
            int newCap = Math.Max(256, outlinedHitBits.Length);
            while (newCap < neededWords) newCap *= 2;
            outlinedHitBits = new uint[newCap];
        }
        Array.Clear(outlinedHitBits, 0, outlinedHitBits.Length);
        Array.Copy(outlinedHitBitsScratch, outlinedHitBits, neededWords);
        outlinedWordCount = neededWords;
        outlinedHitBitsDirty = true;
    }

    private ShaderResourceView GetOutlinedHitBitsView()
    {
        if (outlinedWordCount <= 0 || Device is null) return null;
        if (OutlinedHitBitsBuffer is null || OutlinedHitBitsCapacity < outlinedHitBits.Length)
        {
            OutlinedHitBitsView?.Dispose();
            OutlinedHitBitsBuffer?.Dispose();
            OutlinedHitBitsBuffer = new SharpDX.Direct3D11.Buffer(Device, new BufferDescription
            {
                SizeInBytes = outlinedHitBits.Length * sizeof(uint),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource,
                CpuAccessFlags = CpuAccessFlags.None,
                OptionFlags = ResourceOptionFlags.BufferStructured,
                StructureByteStride = sizeof(uint)
            });
            OutlinedHitBitsView = new ShaderResourceView(Device, OutlinedHitBitsBuffer);
            OutlinedHitBitsCapacity = outlinedHitBits.Length;
            outlinedHitBitsDirty = true;
        }
        if (outlinedHitBitsDirty)
        {
            ImmediateContext.UpdateSubresource(outlinedHitBits, OutlinedHitBitsBuffer);
            outlinedHitBitsDirty = false;
        }
        return OutlinedHitBitsView;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct WorldConstants
    {
        public Matrix4x4 Projection;
        public Matrix4x4 View;
        public Matrix4x4 Model;
        public Vector3 HitTestID;
        public ShaderFlags Flags;

        public WorldConstants(Matrix4x4 Projection, Matrix4x4 View, Matrix4x4 Model, ShaderFlags flags, Vector3 hitTestId)
        {
            this.Projection = Projection;
            this.View = View;
            this.Model = Model;
            this.Flags = flags;
            this.HitTestID = hitTestId;
        }
    }

    public Color BackgroundColor = Color.FromArgb(255,255,255,255); //Default

    public readonly SceneCamera Camera = new();
    private bool wireframe;
    public bool Wireframe
    {
        get => wireframe;
        set
        {
            wireframe = value;
            if (Device != null)
            {
                if (wireframe)
                {
                    ImmediateContext.Rasterizer.State = WireframeRasterizerState;
                    RenderFlags |= ShaderFlags.Wireframe;
                }
                else
                {
                    ImmediateContext.Rasterizer.State = FillRasterizerState;
                    RenderFlags &= ~ShaderFlags.Wireframe;
                }
            }
        }
    }

    /// <summary>Seconds since the first frame</summary>
    public float Time { get; private set; }
    /// <summary>
    /// The time materials see: Time expressions' (and panners' and rotators'), flipbook textures', and time-varying instances' curves', which play as
    /// if activated at 0, as the game plays auto-activated ones from the level's start (see <see cref="PlaysUnactivatedCurves"/> for the others).
    /// It ticks with <see cref="Time"/> while <see cref="MaterialTimeTicks"/>; the material editor's timeline sets it
    /// </summary>
    public float MaterialTime { get; set; }
    /// <summary>Whether <see cref="MaterialTime"/> ticks. Off, time-based material effects hold still where they are</summary>
    public bool MaterialTimeTicks { get; set; } = true;
    /// <summary>
    /// Whether time-varying instances' curves that don't auto-activate play too, as if script had activated them: for previewing a material by itself.
    /// Off, they're as the game loads them, with the value of the instance's parent
    /// </summary>
    public bool PlaysUnactivatedCurves { get; init; } = true;
    public uint NumFrames { get; private set; }

    private float FPS;
    private float lastFPSTime;
    private float lastFPSFrame;
    public string ErrorText;
    public bool RequireGameShaders { get; set; }

    /// <summary>
    /// Screen-space labels to be rendered as a D2D text overlay after 3D rendering.
    /// Populated by scene renderers, cleared each frame after drawing.
    /// </summary>
    public List<ScreenLabel> ScreenLabels { get; } = [];

    public Vector3 CurrentHitTestId;

    public event EventHandler<float> UpdateScene;
    public event EventHandler RenderScene;

    private readonly Dictionary<RenderTargetBlendDescription, BlendState> BlendStateCache = new(new BlendDescComparer());

    public readonly PreviewTextureCache TextureCache;
    public readonly PreviewPackageCache PackageCache;
    internal readonly StaticMeshPreviewCache StaticMeshes = new();

    /// <summary>
    /// A read-only parsed snapshot. A load shares one until it ends or this mesh export is invalidated.
    /// Outside a load, every call parses it, so a caller that repeats should keep the result.
    /// </summary>
    public StaticMesh GetStaticMesh(ExportEntry export) => StaticMeshes.GetMesh(export);

    /// <summary>
    /// The mesh's collision geometry, sharing its buffers with other users of the mesh. Null if it has none. The caller disposes it.
    /// </summary>
    internal Mesh<WorldVertex> GetStaticMeshCollision(StaticMesh mesh) =>
        StaticMeshes.GetCollision(mesh, () => this.GetMeshFromAggGeom(mesh.GetCollisionMeshProperty(mesh.Export.FileRef)));

    /// <summary>
    /// Materials drawn in others' places in a level, wherever one of its meshes' materials, or a material instance's parent, is one of them: its uncommitted
    /// material edits and the material editor's preview of one (<see cref="MaterialWorkspace"/>). Each level's are its own: another file's material (one it
    /// imports, say) is drawn in its place only in that level. Replaced whole, never changed; read as materials are read, on any thread. Meshes already made
    /// keep what they read until they're refreshed
    /// </summary>
    internal IReadOnlyDictionary<(IMEPackage Level, ExportEntry Material), MaterialSubstitute> MaterialSubstitutes { get; set; } =
        new Dictionary<(IMEPackage Level, ExportEntry Material), MaterialSubstitute>();

    /// <summary>
    /// Terrains' cached materials drawn in place of their own, compiled for the substitutes of their layers' materials (<see cref="MaterialSubstitutes"/>),
    /// keyed by each terrain's export. Replaced whole, never changed; a terrain reads it when its sections' materials are made
    /// </summary>
    internal IReadOnlyDictionary<ExportEntry, TerrainSubstitute> TerrainSubstitutes { get; set; } = new Dictionary<ExportEntry, TerrainSubstitute>();

    /// <summary>
    /// What a material is drawn as in <paramref name="level"/>, read as the parent of <paramref name="child"/> (null for a mesh's): its replacement there in
    /// <see cref="MaterialSubstitutes"/> (and that one's, in turn), unless the child keeps it; or itself
    /// </summary>
    //(a few steps: an edit's preview of a copy that replaces another, of a swap's copy; never a cycle, but guarded against one)
    private const int MaxSubstituteSteps = 8;

    internal ExportEntry SubstituteMaterial(ExportEntry material, IMEPackage level, ExportEntry child)
    {
        var substitutes = MaterialSubstitutes;
        for (int i = 0; i < MaxSubstituteSteps && Find(material, out var substitute) && !(child is not null && substitute.KeptBy?.Contains(child) == true); i++)
            material = substitute.Replacement;
        return material;

        // Its own, or a copy's of the level's at its path (a pasted actor's captured material, which its commit finds there), whose replacement it's drawn as
        bool Find(ExportEntry drawn, out MaterialSubstitute substitute) => substitutes.TryGetValue((level, drawn), out substitute) ||
            drawn.FileRef != level && level.FindEntry(drawn.InstancedFullPath, drawn.ClassName) is ExportEntry own && substitutes.TryGetValue((level, own), out substitute);
    }

    /// <summary>
    /// Lighting for meshes rendered with the game's shaders
    /// </summary>
    public PreviewLighting Lighting { get; } = new();

    /// <summary>
    /// Whether the actor is shown in this view, so that its meshes cast their dynamic shadows
    /// </summary>
    public virtual bool IsActorVisible(ActorProxy actor) => true;

    /// <summary>Whether a component is shown, including its owning actor's visibility.</summary>
    public virtual bool IsComponentVisible(PrimitiveComponentProxy component)
        => component.IsVisible && (component.Actor is null || IsActorVisible(component.Actor));

    /// <summary>
    /// Forgets what's cached for a level that's been closed: its WorldInfo's light environment settings, and its own meshes' collision triangles, in case it's
    /// edited and reopened. (Other packages' meshes stay cached while other levels use them)
    /// </summary>
    public void ForgetLevel(IMEPackage level)
    {
        ForgetPackage(level);
        //(what's read through its imports is forgotten too, in case it's reopened changed)
        EffectiveLightingProperties.InvalidateDefaults(PackageCache);
        lock (LightsLock)
        {
            LightsVersion++;
        }
        //its lights' light function materials and failures, and the meshes that cast shadows from them, which would keep the level loaded
        LightAttenuations.ClearMaterials();
        ModulatedShadowsFailed = false;
        lock (LevelGeometryLock)
        {
            //it may hold the level's meshes and BSP. Rebuilt the next time it's needed
            LevelGeometry = null;
        }
    }

    /// <summary>
    /// Lets go of what's kept of <paramref name="package"/>, one only materials are drawn from (a copy of a level's uncommitted materials, which has its
    /// path): its shader cache, and the textures first read from it, which are read from <paramref name="homes"/> instead (<see cref="PreviewTextureCache.Forget"/>).
    /// Not what's kept by its path (<see cref="ForgetPackage"/>), which is the level's. Call between frames, before it's disposed
    /// </summary>
    internal void ForgetMaterialPackage(IMEPackage package, IReadOnlyList<IMEPackage> homes)
    {
        lock (SeekFreeShaderCaches)
        {
            SeekFreeShaderCaches.Remove(package);
        }
        TextureCache.Forget(package, homes);
    }

    /// <summary>
    /// Forgets what's cached of a package, but not what the scene's lights and geometry hold of it, which <see cref="ForgetLevel"/> resets too: enough
    /// for one that was never in the scene, a copied actor's level (<see cref="ActorCapture"/>), whose views stayed out of it
    /// </summary>
    internal void ForgetPackage(IMEPackage level)
    {
        StaticMeshes.Forget(level);
        //the level's classes and imports key class defaults, and its materials' shaders its shader cache (or none), which would keep it loaded
        EffectiveLightingProperties.ForgetDefaults(PackageCache, level);
        lock (SeekFreeShaderCaches)
        {
            SeekFreeShaderCaches.Remove(level);
        }
        lock (LightsLock)
        {
            Volatile.Write(ref assignmentHistory, assignmentHistory.Without(level));
            var state = LevelCaptures.GetValue(level, static _ => new LevelCaptureState());
            state.Forgotten = true;
            state.Generation++;
        }
        lock (LightEnvironments)
        {
            CachedWorldLightEnvironmentSettings.Remove(level);
        }
        string keyPrefix = $"{level.FilePath}|";
        lock (LevelGeometryLock)
        {
            LevelModels.Remove(level);
            MeshesWithoutLevelGeometry.RemoveWhere(key => key.StartsWith(keyPrefix, StringComparison.OrdinalIgnoreCase));
            foreach (string key in LevelGeometryMeshes.Keys.Where(key => key.StartsWith(keyPrefix, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                LevelGeometryMeshes.Remove(key);
            }
            PruneLevelGeometryMeshes();
        }
    }

    public MeshRenderContext(bool sharePackages = true)
    {
        this.Camera.FocusDepth = 100.0f;
        TextureCache = new PreviewTextureCache(this);
        PackageCache = new PreviewPackageCache(sharePackages);
        LightAttenuations = new LightAttenuationRenderer(this);
    }

    public override void Update(float timestep)
    {
        Time += timestep;
        if (MaterialTimeTicks) MaterialTime += timestep;
        float fpsDelta = Time - lastFPSTime;
        if (fpsDelta >= 1f)
        {
            float frameDelta = NumFrames - lastFPSFrame;
            lastFPSTime = Time;
            lastFPSFrame = NumFrames;

            FPS = MathF.Round(frameDelta / fpsDelta);
        }

        GamepadInput? sample = GetCameraGamepadInput(timestep);
        // Losing focus or unplugging the controller stops flight immediately. A centered stick still coasts.
        if (!Camera.FirstPerson || Camera.IsOrthographic || (gamepadConnected && !sample.HasValue))
        {
            CameraVelocity = Vector3.Zero;
        }
        gamepadConnected = sample.HasValue;
        GamepadInput pad = sample.GetValueOrDefault();
        float forward = Axis(KeyStates.W, KeyStates.S, pad.Move.Y);
        float strafe = Axis(KeyStates.D, KeyStates.A, pad.Move.X);
        float lift = Axis(KeyStates.E, KeyStates.Q, pad.Lift);
        if (Camera.IsOrthographic)
        {
            float panSpeed = Camera.OrthoWidth * 0.5f;
            var (right, up) = Camera.OrthoScreenAxes;
            if (forward != 0 || strafe != 0)
                Camera.Position += (up * forward + right * strafe) * (timestep * panSpeed);
            if (lift != 0)
                Camera.OrthoWidth = MathF.Max(1f, Camera.OrthoWidth * (1 - lift * timestep));
        }
        else if (Camera.FirstPerson)
        {
            if (pad.Look != Vector2.Zero)
            {
                Vector2 turn = pad.Look * (GamepadLookRadiansPerSecond * timestep);
                RotateCamera(turn.X, turn.Y);
            }
            Vector3 direction = Vector3.UnitZ * lift;
            if (forward != 0) direction += Camera.CameraForward * forward;
            if (strafe != 0) direction += Camera.CameraRight * strafe;
            bool fast = PressedKeys.HasFlag(KeyStates.Shift) || pad.Fast;
            Vector3 target = direction * (CameraSpeed * (fast ? FastCameraMultiplier : 1));

            //UE3 steps dv/dt = Damping * (target - v) once a frame; this is its exact solution, so the easing doesn't depend on the frame rate
            float decay = MathF.Exp(-CameraVelocityDamping * timestep);
            Vector3 lag = CameraVelocity - target;
            Camera.Position += target * timestep + lag * ((1 - decay) / CameraVelocityDamping);
            CameraVelocity = target + lag * decay;
            if (CameraVelocity.LengthSquared() < 1e-4f)
            {
                CameraVelocity = Vector3.Zero;
            }
        }

        UpdateScene?.Invoke(null, timestep);
    }

    public override void Render()
    {
        TextureCache.BeginStreamingFrame();
        NumFrames++;
        // Clear the color and depth buffers
        if (BackbufferView != null)
        {
            ImmediateContext.OutputMerger.SetRenderTargets(DepthBufferView, SceneColorView, HitBufferView);
            ImmediateContext.OutputMerger.SetDepthStencilState(DefaultDepthState);
            ClearDepthBuffer();
            ImmediateContext.ClearRenderTargetView(SceneColorView, new RawColor4(
                MathF.Pow(BackgroundColor.R / 255.0f, DisplayGamma), MathF.Pow(BackgroundColor.G / 255.0f, DisplayGamma), MathF.Pow(BackgroundColor.B / 255.0f, DisplayGamma),
                0)); //alpha marks pixels rendered with game shaders, see PSMainResolve
            if (HitBufferView is not null) ImmediateContext.ClearRenderTargetView(HitBufferView, new RawColor4(1f, 1f, 1f, 1f));
            screenPreview = false;
            screenSplitX = 0;
            sceneColorWanted = sceneColorRequested;
            sceneColorRequested = false;
            sceneColorCopied = false;

            if (ErrorText is null)
            {
                try
                {
                    if (UseGameShaders)
                    {
                        //other users of the device may have changed them since the last frame
                        LEEffect.PixelShaderResources.Reset();
                        LEEffect.BeginFrame(this);
                    }
                    RenderScene?.Invoke(null, EventArgs.Empty);
                }
                catch (Exception e)
                {
                    ErrorText = e.FlattenException();
                }
                //left over if the lighting pass failed, or the scene renderer doesn't call EndLightingPass. They'd draw out of order, so they're dropped
                System.Diagnostics.Debug.Assert(PendingLightPasses.Count + PendingPostModulatedShadowPasses.Count == 0 || ErrorText is not null,
                    "Light passes were queued, but EndLightingPass wasn't called");
                PendingLightPasses.Clear();
                PendingPostModulatedShadowPasses.Clear();
            }

            ResolveSceneColor();

            if (ErrorText is not null)
            {
                RenderTarget2D.BeginDraw();
                {
                    var size = RenderTarget2D.Size;
                    RenderTarget2D.DrawText($"{ErrorText}", errorTextFormat, new RawRectangleF(0, 0, size.Width, size.Height), errorTextBrush);
                }
                RenderTarget2D.EndDraw();
            }

            //render D2D overlay
            RenderTarget2D.BeginDraw();
            {
                if (App.IsDebug)
                {
                    var size = RenderTarget2D.Size;
                    string stats = $"{FPS} fps\n{Camera.Position}";
                    // White text with a dark shadow stays readable over both the scene and background.
                    RenderTarget2D.DrawText(stats, statsTextFormat, new RawRectangleF(5, 5, size.Width - 3, size.Height - 3), statsShadowBrush);
                    RenderTarget2D.DrawText(stats, statsTextFormat, new RawRectangleF(4, 4, size.Width - 4, size.Height - 4), statsTextBrush);
                }

                foreach (ref readonly var label in CollectionsMarshal.AsSpan(ScreenLabels))
                {
                    const float labelW = 20;
                    const float labelH = 12;
                    var rect = new RawRectangleF(label.X - labelW * 0.5f, label.Y - labelH * 0.5f,
                                                 label.X + labelW * 0.5f, label.Y + labelH * 0.5f);
                    RenderTarget2D.FillRectangle(rect, labelBackgroundBrush);
                    RenderTarget2D.DrawText(label.Text, labelTextFormat, rect, labelTextBrush);
                }
                ScreenLabels.Clear();
            }
            RenderTarget2D.EndDraw();
        }

        TextureCache.EndStreamingFrame();
        base.Render();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BackdropConstants
    {
        public Vector2 UvPerPixel;
        public Vector2 UvOffset;
    }

    //the pass RenderPasses is drawing, if any
    private RenderPass? currentPass;

    /// <summary>
    /// Draws <paramref name="passes"/> in order with <paramref name="render"/>, finishing the queued lighting after the Lighting pass
    /// (<see cref="EndLightingPass"/>) and copying <see cref="SceneColor"/> for <c>SceneColorTexture</c> before the translucent one, as UE3 resolves
    /// scene color once, after decals
    /// </summary>
    internal void RenderPasses(ReadOnlySpan<RenderPass> passes, Action<RenderPass> render)
    {
        try
        {
            foreach (RenderPass pass in passes)
            {
                currentPass = pass;
                if (pass is RenderPass.Translucent && sceneColorWanted && !screenPreview) CopySceneColor();
                render(pass);
                if (pass is RenderPass.Lighting) EndLightingPass();
            }
        }
        finally
        {
            currentPass = null;
        }
    }

    //SceneColorTexture: SceneColorCopy holds this frame's copy once sceneColorCopied. It's only copied in a frame after one whose translucent materials
    //asked for it (sceneColorWanted), so a viewport whose materials don't sample scene color never pays for the copy
    private bool sceneColorCopied, sceneColorRequested, sceneColorWanted;

    /// <summary>
    /// The copy of <see cref="SceneColor"/> a material's <c>SceneColorTexture</c> samples, or null (sampled as 0) while there's none this frame: it's
    /// made before translucency (<see cref="RenderPasses"/>), or for a Screen preview, of its backdrop. Asking for it while translucency is drawn makes the
    /// next frame copy it; earlier passes would never receive it.
    /// </summary>
    internal ShaderResourceView GetSceneColorTexture()
    {
        if (currentPass is RenderPass.Translucent) sceneColorRequested = true;
        return sceneColorCopied ? SceneColorCopyView : null;
    }

    //single-sampled, with alpha 0: SceneColor's alpha is LEX's game-shader marker (PSMainResolve), not what the game stores there
    private void CopySceneColor()
    {
        if (SceneColor is null) return;
        if (SceneColorCopy is null)
        {
            Texture2DDescription description = SceneColor.Description;
            description.BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource;
            description.SampleDescription = new SampleDescription(1, 0);
            SceneColorCopy = new Texture2D(Device, description);
            SceneColorCopyView = new ShaderResourceView(Device, SceneColorCopy);
            SceneColorCopyTarget = new RenderTargetView(Device, SceneColorCopy);
        }
        if (SceneColorCopyPixelShader is null)
        {
            using ShaderBytecode bytecode = ShaderBytecode.Compile($"#define MSAA_SAMPLES {SampleCount}\n" + EmbeddedResources.LevelEditorShader,
                "PSMainSceneColorCopy", "ps_5_0").Bytecode;
            SceneColorCopyPixelShader = new PixelShader(Device, bytecode);
        }
        DrawFullscreen(SceneColorCopyTarget, SceneColorCopyPixelShader, SceneColorResourceView);
        sceneColorCopied = true;
    }

    private bool screenPreview;
    private int screenSplitX;

    /// <summary>
    /// Starts this frame as a Screen preview (the asset preview's Screen shape): draws the bundled backdrop image into <see cref="SceneColor"/>,
    /// center-cropped to fill the viewport (depth and hit buffers untouched), and keeps it as the frame's <c>SceneColorTexture</c>. The frame resolves
    /// without tonemapping or gamma correction, as a post-tonemap (<c>bMergePostUber</c>) effect: a material doesn't say where it's applied, so
    /// that's assumed. Pixels left of <paramref name="splitFraction"/> of the width show the backdrop as it was drawn. Lasts until the next frame.
    /// </summary>
    internal void BeginScreenPreview(float splitFraction)
    {
        DrawMaterialPreviewBackdrop();
        CopySceneColor();
        screenPreview = true;
        screenSplitX = Width > 0 && splitFraction > 0f ? (int)MathF.Round(Math.Clamp(splitFraction, 0f, 1f) * Width) : 0;
    }

    private void DrawMaterialPreviewBackdrop()
    {
        if (SceneColorView is null || Width <= 0 || Height <= 0) return;
        ShaderResourceView backdrop = GetMaterialPreviewBackdrop();
        if (backdrop is null || MaterialPreviewBackdropWidth <= 0 || MaterialPreviewBackdropHeight <= 0) return;

        float viewportAspect = (float)Width / Height;
        float imageAspect = (float)MaterialPreviewBackdropWidth / MaterialPreviewBackdropHeight;
        Vector2 uvScale = viewportAspect > imageAspect
            ? new Vector2(1f, imageAspect / viewportAspect)
            : new Vector2(viewportAspect / imageAspect, 1f);
        var constants = new BackdropConstants
        {
            UvPerPixel = uvScale / new Vector2(Width, Height),
            UvOffset = (Vector2.One - uvScale) * 0.5f
        };
        ImmediateContext.UpdateSubresource(ref constants, BackdropConstantBuffer);
        ImmediateContext.PixelShader.SetConstantBuffer(BACKDROP_CONSTANT_BUFFER_SLOT, BackdropConstantBuffer);
        LEEffect.PixelShaderResources.SetSampler(0, GetSamplerState(TextureAddressMode.Clamp, TextureAddressMode.Clamp));
        LEEffect.PixelShaderResources.Apply(ImmediateContext.PixelShader);
        DrawFullscreen(SceneColorView, BackdropPixelShader, backdrop);
        RestoreDefaultSamplers();
    }

    /// <summary>
    /// Draws VSMainResolve's fullscreen triangle into <paramref name="target"/> alone, with <paramref name="source"/> as the pixel shader's t0, then
    /// restores the scene's targets and states
    /// </summary>
    private void DrawFullscreen(RenderTargetView target, PixelShader pixelShader, ShaderResourceView source)
    {
        ImmediateContext.Rasterizer.State = FillRasterizerState;
        ImmediateContext.OutputMerger.SetRenderTargets((DepthStencilView)null, target);
        ImmediateContext.OutputMerger.SetBlendState(null);
        ImmediateContext.InputAssembler.InputLayout = null;
        ImmediateContext.InputAssembler.PrimitiveTopology = SharpDX.Direct3D.PrimitiveTopology.TriangleList;
        ImmediateContext.VertexShader.Set(ResolveVertexShader);
        ImmediateContext.PixelShader.Set(pixelShader);
        //(the target may still be bound as an input, from the last frame's materials)
        ImmediateContext.PixelShader.SetShaderResources(0, NoShaderResources);
        ImmediateContext.PixelShader.SetShaderResource(0, source);

        ImmediateContext.Draw(3, 0);

        //(the source may be bound as a render target next)
        ImmediateContext.PixelShader.SetShaderResource(0, null);
        ImmediateContext.OutputMerger.SetRenderTargets(DepthBufferView, SceneColorView, HitBufferView);
        ImmediateContext.OutputMerger.SetDepthStencilState(DefaultDepthState);
        RestoreRasterizerState();
        LEEffect.PixelShaderResources.Reset();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ResolveConstants
    {
        public int OutlinedWordCount;
        public int ScreenPreview;
        public int ScreenSplitX;
        private readonly int Padding;
    }

    /// <summary>
    /// Resolves the multisampled linear scene color into the gamma-encoded backbuffer, outlining selected hit proxy IDs, and copies the hit proxy
    /// IDs into <see cref="HitBuffer"/>
    /// </summary>
    private void ResolveSceneColor()
    {
        ImmediateContext.Rasterizer.State = FillRasterizerState;
        ImmediateContext.OutputMerger.SetRenderTargets((DepthStencilView)null, BackbufferView, HitBufferResolvedView);
        ImmediateContext.OutputMerger.SetBlendState(null);
        ImmediateContext.InputAssembler.InputLayout = null;
        ImmediateContext.InputAssembler.PrimitiveTopology = SharpDX.Direct3D.PrimitiveTopology.TriangleList;
        ImmediateContext.VertexShader.Set(ResolveVertexShader);
        ImmediateContext.PixelShader.Set(ResolvePixelShader);
        ImmediateContext.PixelShader.SetShaderResource(0, SceneColorResourceView);
        ImmediateContext.PixelShader.SetShaderResource(1, HitBufferMSResourceView);
        int splitX = screenSplitX > 0 && sceneColorCopied ? screenSplitX : 0;
        ImmediateContext.PixelShader.SetShaderResource(2, splitX > 0 ? SceneColorCopyView : null);
        ShaderResourceView outlineView = GetOutlinedHitBitsView();
        ImmediateContext.PixelShader.SetShaderResource(3, outlineView);
        var constants = new ResolveConstants
        {
            OutlinedWordCount = outlineView is not null ? outlinedWordCount : 0,
            ScreenPreview = screenPreview ? 1 : 0,
            ScreenSplitX = splitX
        };
        ImmediateContext.UpdateSubresource(ref constants, ResolveConstantBuffer);
        ImmediateContext.PixelShader.SetConstantBuffer(RESOLVE_CONSTANT_BUFFER_SLOT, ResolveConstantBuffer);

        ImmediateContext.Draw(3, 0);

        //these will be bound as render targets next frame, so they can't stay bound as shader resources
        ImmediateContext.PixelShader.SetShaderResource(0, null);
        ImmediateContext.PixelShader.SetShaderResource(1, null);
        ImmediateContext.PixelShader.SetShaderResource(2, null);
        ImmediateContext.PixelShader.SetShaderResource(3, null);
        RestoreRasterizerState();
    }

    public void ClearDepthBuffer()
    {
        if (DepthBufferView != null)
        {
            //reversed depth: 0 is the far plane
            ImmediateContext.ClearDepthStencilView(DepthBufferView, DepthStencilClearFlags.Depth, 0f, 0);
        }
    }

    public void RenderMeshAsWireframe(Mesh<WorldVertex> mesh)
    {
        bool wireframeBackup = Wireframe;
        Wireframe = true;
        DefaultEffect.PrepDraw(ImmediateContext, AlphaBlendState, GetWorldConstants(mesh.LocalToWorld));
        DefaultEffect.RenderObject(ImmediateContext, mesh, null);
        Wireframe = wireframeBackup;
    }

    /// <summary>
    /// Draws the first <paramref name="indexCount"/> indices of <paramref name="mesh"/> as lines, two indices each, as its wireframe is drawn: for an outline
    /// without the edges across its faces
    /// </summary>
    internal void RenderMeshAsLines(Mesh<WorldVertex> mesh, int indexCount)
    {
        if (mesh.Vertices.Count is 0 || indexCount < 2) return;
        bool wireframeBackup = Wireframe;
        Wireframe = true;
        DefaultEffect.PrepDraw(ImmediateContext, AlphaBlendState, GetWorldConstants(mesh.LocalToWorld));
        ImmediateContext.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(mesh.VertexBuffer, WorldVertex.Stride, 0));
        ImmediateContext.InputAssembler.SetIndexBuffer(mesh.IndexBuffer, Format.R32_UInt, 0);
        ImmediateContext.InputAssembler.PrimitiveTopology = SharpDX.Direct3D.PrimitiveTopology.LineList;
        ImmediateContext.DrawIndexed(indexCount, 0, 0);
        Wireframe = wireframeBackup;
    }

    public void RenderMeshAsWireframe(Mesh<LEVertex> mesh)
    {
        bool wireframeBackup = Wireframe;
        Wireframe = true;
        DefaultEffect.PrepDraw(ImmediateContext, AlphaBlendState, GetWorldConstants(mesh.LocalToWorld));
        ImmediateContext.InputAssembler.InputLayout = LEVertexDefaultInputLayout;
        ImmediateContext.VertexShader.Set(LEVertexDefaultVertexShader);
        DefaultEffect.RenderObject(ImmediateContext, mesh, 0, mesh.Triangles.Count * 3, null);
        Wireframe = wireframeBackup;
    }

    public void RenderMeshAsWireframe(Mesh<WorldVertex> mesh, ModelPreviewSection section)
    {
        bool wireframeBackup = Wireframe;
        Wireframe = true;
        DefaultEffect.PrepDraw(ImmediateContext, AlphaBlendState, GetWorldConstants(mesh.LocalToWorld));
        DefaultEffect.RenderObject(ImmediateContext, mesh, (int)section.StartIndex, (int)section.TriangleCount * 3, null);
        Wireframe = wireframeBackup;
    }

    /// <summary>
    /// Draws a volume's faces see-through (<see cref="ShaderFlags.VertexColored"/>): blended by their alpha, without hiding what's behind them, and not
    /// clickable, so that what's inside a volume can still be picked (only its outline is)
    /// </summary>
    internal void RenderVolumeFaces(Mesh<WorldVertex> mesh)
    {
        //(only the color target: the hit test target is left as it is)
        BlendState blend = GetCachedBlendState(new RenderTargetBlendDescription
        {
            IsBlendEnabled = true,
            SourceBlend = BlendOption.SourceAlpha,
            DestinationBlend = BlendOption.InverseSourceAlpha,
            BlendOperation = BlendOperation.Add,
            SourceAlphaBlend = BlendOption.Zero,
            DestinationAlphaBlend = BlendOption.One,
            AlphaBlendOperation = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteMaskFlags.All
        });
        RestoreRasterizerState();
        DefaultEffect.PrepDraw(ImmediateContext, blend, GetWorldConstants(mesh.LocalToWorld));
        ImmediateContext.OutputMerger.SetDepthStencilState(TranslucentDepthState);
        DefaultEffect.RenderObject(ImmediateContext, mesh, null);
        ImmediateContext.OutputMerger.SetDepthStencilState(DefaultDepthState);
    }

    public WorldConstants GetWorldConstants(Matrix4x4 localToWorld)
    {
        ShaderFlags flags = IsUnlit ? RenderFlags | ShaderFlags.Unlit : RenderFlags;
        if (OnlyWireframeSelected && Wireframe) flags |= ShaderFlags.Selected;
        return new WorldConstants(Matrix4x4.Transpose(Camera.ProjectionMatrix), Matrix4x4.Transpose(Camera.ViewMatrix), Matrix4x4.Transpose(localToWorld), flags, CurrentHitTestId);
    }

    /// <summary>Draws a terrain section with LEX's terrain shaders: neutral material, hit proxy and selection flags as for other meshes</summary>
    internal void RenderTerrainSection(SharpDX.Direct3D11.Buffer vertexBuffer, SharpDX.Direct3D11.Buffer indexBuffer, Format indexFormat, int indexCount, Matrix4x4 localToWorld)
    {
        DefaultEffect.PrepDraw(ImmediateContext, AlphaBlendState, GetWorldConstants(localToWorld));
        ImmediateContext.InputAssembler.InputLayout = TerrainInputLayout;
        ImmediateContext.VertexShader.Set(TerrainVertexShader);
        ImmediateContext.PixelShader.Set(TerrainPixelShader);
        ImmediateContext.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(vertexBuffer, TerrainVertex.Stride, 0));
        ImmediateContext.InputAssembler.SetIndexBuffer(indexBuffer, indexFormat, 0);
        ImmediateContext.InputAssembler.PrimitiveTopology = SharpDX.Direct3D.PrimitiveTopology.TriangleList;
        ImmediateContext.DrawIndexed(indexCount, 0, 0);
    }

    public void RenderMeshWithDefaultEffect(Mesh<LEVertex> mesh, ModelPreviewSection section, ShaderResourceView diffuseTexture)
    {
        DefaultEffect.PrepDraw(ImmediateContext, AlphaBlendState, GetWorldConstants(mesh.LocalToWorld));
        ImmediateContext.InputAssembler.InputLayout = LEVertexDefaultInputLayout;
        ImmediateContext.VertexShader.Set(LEVertexDefaultVertexShader);
        DefaultEffect.RenderObject(ImmediateContext, mesh, (int)section.StartIndex, (int)section.TriangleCount * 3,
            Wireframe ? null : diffuseTexture ?? DefaultTextureView);
    }

    /// <summary>
    /// Invalidates package-backed resources between frames. Returns true if any shared resource (textures, shader bytecode,
    /// or light-environment settings) changed.
    /// </summary>
    public bool InvalidatePreviewResources(IMEPackage package, IReadOnlySet<int> exports) => InvalidatePreviewResources(package, exports, out _);

    /// <param name="rebuild">The mesh previews that must be rebuilt to reacquire them. (Textures are reloaded in place, so they need none)</param>
    public bool InvalidatePreviewResources(IMEPackage package, IReadOnlySet<int> exports, out PreviewRebuild rebuild)
    {
        //before the affected meshes are refreshed, so that they follow their materials' new dependencies
        PackageCache.MaterialDependencies.Invalidate(package, exports);
        StaticMeshes.Invalidate(package, exports);
        InvalidateLevelGeometryMeshes(package, exports);
        bool textures = TextureCache.Invalidate(package, exports);
        bool shaders = exports.Any(index => package.GetEntry(index)?.ClassName == "ShaderCache");
        lock (SeekFreeShaderCaches)
            shaders |= SeekFreeShaderCaches.TryGetValue(package, out var previousCache)
                       && previousCache?.Export is { } shaderExport && exports.Contains(shaderExport.UIndex);
        int? modelToRefresh = null;
        lock (LevelGeometryLock)
            if (LevelModels.TryGetValue(package, out var model) && exports.Contains(model.Export.UIndex))
                modelToRefresh = model.Export.UIndex;
        if (modelToRefresh is { } modelIndex) SetLevelModel(package, modelIndex);
        bool environments = exports.Any(index => package.GetEntry(index) is ExportEntry entry
            && (entry.ClassName.Contains("LightEnvironment", StringComparison.Ordinal)
                || entry.ClassName == "WorldInfo"
                || (entry.Game is MEGame.LE1 && entry.IsDefaultObject && entry.IsA("LightComponent"))));
        if (shaders)
        {
            DepthPixelShaderByteCodes.Clear();
            LightAttenuations.ClearDepthPixelShaders();
            lock (SeekFreeShaderCaches) SeekFreeShaderCaches.Remove(package);
            lock (VertexShaderCache)
            {
                foreach (var cached in VertexShaderCache.Values)
                {
                    cached.Shader.Dispose();
                    cached.InputLayout.Dispose();
                }
                VertexShaderCache.Clear();
            }
            lock (PixelShaderCache) PixelShaderCache.DisposeValuesAndClear();
        }
        if (environments)
        {
            lock (LightEnvironments)
            {
                LightEnvironments.Clear();
                CachedWorldLightEnvironmentSettings.Clear();
                InstalledEnvironmentDefaults.Clear();
            }
        }
        if (textures || shaders || environments)
        {
            LightAttenuations.ClearMaterials();
            ModulatedShadowsFailed = false;
        }
        rebuild = shaders ? PreviewRebuild.AllMeshes : environments ? PreviewRebuild.LightEnvironmentMeshes : PreviewRebuild.None;
        return textures || shaders || environments;
    }

    public override void EmptyCaches()
    {
        StaticMeshes.Clear();
        PackageCache?.ReleasePackages();
        //they're keyed by the levels' imports, and hold the released packages' class default objects
        EffectiveLightingProperties.InvalidateDefaults(PackageCache);
        LightAttenuations?.ClearMaterials();
        LightAttenuations?.ClearDepthPixelShaders();
        ModulatedShadowsFailed = false;
        lock (SeekFreeShaderCaches)
        {
            SeekFreeShaderCaches.Clear();
        }
        lock (PendingGameShaderLoads)
        {
            foreach (MaterialRenderProxy material in PendingGameShaderLoads) material.Dequeued();
            PendingGameShaderLoads.Clear();
        }
        DepthPixelShaderByteCodes.Clear();
        //light environments themselves belong to their meshes' components, which remove them when disposed
        lock (LightEnvironments)
        {
            CachedWorldLightEnvironmentSettings.Clear();
            InstalledEnvironmentDefaults.Clear();
        }
        lock (LevelGeometryLock)
        {
            LevelGeometryMeshes.Clear();
            MeshesWithoutLevelGeometry.Clear();
            LevelModels.Clear();
            LevelGeometry = null;
        }
        InvalidateLevelGeometry();
        TextureCache?.ExpungeStaleCacheItems();
        BlendStateCache.DisposeValuesAndClear();
        lock (VertexShaderCache)
        {
            foreach (var cached in VertexShaderCache.Values)
            {
                cached.Shader.Dispose();
                cached.InputLayout.Dispose();
            }
            VertexShaderCache.Clear();
        }
        lock (PixelShaderCache)
        {
            PixelShaderCache.DisposeValuesAndClear();
        }
    }

    public Vector4 WorldToScreen(Vector3 point)
    {
        return Vector4.Transform(point, Camera.ViewProjectionMatrix);
    }

    public bool ScreenToPixel(Vector4 point, out Vector2 pixel)
    {
        if (point.W <= 0f)
        {
            pixel = Vector2.Zero;
            return false;
        }

        float invW = 1f / point.W;
        pixel = new Vector2((0.5f + point.X * 0.5f * invW) * Width, (0.5f - point.Y * 0.5f * invW) * Height);
        return true;
    }

    public bool WorldToPixel(Vector3 point, out Vector2 pixel) => ScreenToPixel(WorldToScreen(point), out pixel);
}

file class BlendDescComparer : IEqualityComparer<RenderTargetBlendDescription>
{
    public bool Equals(RenderTargetBlendDescription x, RenderTargetBlendDescription y)
    {
        return x.IsBlendEnabled.Equals(y.IsBlendEnabled)
               && x.SourceBlend == y.SourceBlend 
               && x.DestinationBlend == y.DestinationBlend 
               && x.BlendOperation == y.BlendOperation
               && x.SourceAlphaBlend == y.SourceAlphaBlend
               && x.DestinationAlphaBlend == y.DestinationAlphaBlend
               && x.AlphaBlendOperation == y.AlphaBlendOperation
               && x.RenderTargetWriteMask == y.RenderTargetWriteMask;
    }

    public int GetHashCode(RenderTargetBlendDescription obj)
    {
        return HashCode.Combine(obj.IsBlendEnabled, (int)obj.SourceBlend,
            (int)obj.DestinationBlend, (int)obj.BlendOperation, 
            (int)obj.SourceAlphaBlend, (int)obj.DestinationAlphaBlend,
            (int)obj.AlphaBlendOperation, (int)obj.RenderTargetWriteMask);
    }
}
