using LegendaryExplorer.Libraries;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Gammtek.Extensions;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.SharpDX;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.Collections;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32.SafeHandles;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>Where a click places a new actor (<see cref="LevelEditorRenderContext.PlacementAt(int, int)"/>)</summary>
/// <param name="Normal">The unit normal of the surface it's on, facing the camera (UE3's ClickPlane), or back along the click's line if the surface's can't
/// be told; null for a click on no surface (the backdrop, or something the line doesn't meet), whose ClickPlane is zero</param>
public readonly record struct PlacementPoint(Vector3 Location, Vector3? Normal);

/// <summary>How a viewport pick updates the current selection</summary>
public enum SelectionAction
{
    Replace,
    Toggle,
    Add
}

public partial class LevelEditorRenderContext : MeshRenderContext
{
    public event Action<ActorProxy, SelectionAction> ActorPicked;
    /// <summary>An actor was right-clicked (not dragged) in the viewport, after it was selected</summary>
    public event Action<ActorProxy> ActorMenuRequested;
    /// <summary>The actors drawn, changed only by <see cref="LoadActors"/>, <see cref="AddActors"/>, <see cref="InsertActors"/>, <see cref="RemoveActors"/> and <see cref="UnloadLevel"/>, which keep <see cref="ActorProxy.IsInScene"/></summary>
    public List<ActorProxy> DrawList_3D = [];

    /// <summary>The editing session's actors, which the proxies in the draw list are views of</summary>
    public ActorRegistry Registry { get; } = new();

    private Dictionary<ActorId, ActorProxy> actorViews;

    internal ActorProxy FindActor(ActorId id)
    {
        if (actorViews is null)
        {
            actorViews = new Dictionary<ActorId, ActorProxy>(DrawList_3D.Count);
            foreach (var view in DrawList_3D) actorViews.TryAdd(view.Id, view);
        }
        return actorViews.GetValueOrDefault(id) is { IsDisposed: false, IsInScene: true, PendingDeletion: null } actor ? actor : null;
    }

    /// <summary>
    /// A <see cref="SceneEdit"/> is open. It's the only change of which views are drawn in progress: another can't start, and the editor holds back
    /// preview refreshes, history steps and commits until it ends
    /// </summary>
    private bool isEditingScene;
    public bool IsEditingScene
    {
        get => isEditingScene;
        internal set
        {
            if (isEditingScene == value) return;
            isEditingScene = value;
            SceneEditingChanged?.Invoke();
        }
    }

    /// <summary>A <see cref="SceneEdit"/> began or ended, so what the window can do may have changed</summary>
    public event Action SceneEditingChanged;
    private Dictionary<LegendaryExplorerCore.Packages.ExportEntry, MeshComponentProxy> decalReceivers;
    internal MeshComponentProxy FindDecalReceiver(LegendaryExplorerCore.Packages.ExportEntry export)
    {
        decalReceivers ??= DrawList_3D.SelectMany(a => a.Components).OfType<MeshComponentProxy>()
            .GroupBy(c => c.Export).ToDictionary(g => g.Key, g => g.First());
        if (export is null || !decalReceivers.TryGetValue(export, out var component) || component is null) return null;
        // In-place mesh refreshes can replace components without replacing the actor.
        if (!component.Actor.Components.Contains(component))
            decalReceivers[export] = component = component.Actor.Components.OfType<MeshComponentProxy>().FirstOrDefault(c => c.Export == export);
        return component;
    }
    public List<UIElement> DrawList_UI = [];

    private USparseArray<IHitProxy> HitProxies = [];

    public readonly Widget TransformWidget;

    public readonly LightGizmo LightGizmo = new();

    public readonly SplineTangentGizmo SplineGizmo = new();

    /// <summary>The points of the volume being reshaped, if one is</summary>
    public readonly VolumeShapeGizmo VolumeGizmo = new();

    /// <summary>What the selected actors are attached to, and what's attached to them</summary>
    public readonly AttachmentArrows AttachmentArrows = new();

    /// <summary>Registers a handle drawn with a hit ID of its own, until the level is unloaded</summary>
    internal int AddHitProxy(IHitProxy proxy) => HitProxies.Add(proxy);

    /// <summary>
    /// Lines and meshes drawn on top of the scene: widgets, gizmos, etc
    /// </summary>
    public readonly BatchedPrimitives UIPrimitives = new();

    /// <summary>
    /// Lines and meshes drawn into the scene, hidden behind its geometry
    /// </summary>
    public readonly BatchedPrimitives WorldPrimitives = new(depthTested: true);

    /// <summary>
    /// Camera-facing sprites drawn into the scene, such as light icons
    /// </summary>
    public readonly SpriteBatch Sprites = new();

    public readonly LightSprites LightSprites = new();
    public readonly HelperSprites HelperSprites = new();
    private readonly List<ActorProxy> selectedActors = [];
    private readonly HashSet<ActorProxy> selectedActorSet = [];
    /// <summary>All currently selected actors, ordered by selection order (last item is the active/primary pivot)</summary>
    public IReadOnlyList<ActorProxy> SelectedActors => selectedActors;
    /// <summary>The most recently selected (active) actor, or null when nothing is selected</summary>
    public ActorProxy PrimarySelectedActor => selectedActors.Count > 0 ? selectedActors[^1] : null;

    /// <summary>
    /// Replaces the selection: what the editor's selection is (<see cref="IActorEditorContext.Select"/>), which is the only one to set it. Taking an actor
    /// out of the scene doesn't deselect it: the editor does that first
    /// </summary>
    public void SetSelection(IEnumerable<ActorProxy> actors)
    {
        if (TransformWidget.IsGamepadDrag) EndDrag(DragEndReason.Cancelled);
        //(read before it's cleared, in case it's a query of the selection itself)
        var next = actors?.Where(a => a is not null).Distinct().ToArray() ?? [];
        selectedActors.Clear();
        selectedActorSet.Clear();
        selectedActors.AddRange(next);
        selectedActorSet.UnionWith(next);
    }

    /// <summary>Computes the next ordered selection list for a click action on <paramref name="actor"/></summary>
    public static List<ActorProxy> ComputeNextSelection(IReadOnlyList<ActorProxy> current, ActorProxy actor, SelectionAction action)
    {
        var result = current is null ? new List<ActorProxy>() : [.. current];
        switch (action)
        {
            case SelectionAction.Replace:
                result.Clear();
                if (actor is not null) result.Add(actor);
                break;
            case SelectionAction.Toggle:
                if (actor is null) break;
                if (!result.Remove(actor)) result.Add(actor);
                break;
            case SelectionAction.Add:
                if (actor is null) break;
                result.Remove(actor);
                result.Add(actor);
                break;
        }
        return result;
    }
    public const int MaxHelperMarkers = 4096;
    public const float HelperDrawDistance = 50000;
    private int helperMarkers;

    // A single shared sprite batch; limit submitted helpers rather than issuing per-actor draw calls.
    // The selected helper remains available even if the budget has been reached.
    internal bool TryDrawHelper(ActorProxy actor)
    {
        if (actor is DecalActorProxy && !IsActorSelected(actor) && !GetCategoryState("Effects helpers").IsVisible) return false;
        //(one that can't be picked would only cover what can be)
        if (Picker?.Refusal(actor) is not null) return false;
        Vector3 position = actor.LocalToWorld.Translation;
        if (!IsActorVisible(actor) || !WorldToPixel(position, out var pixel)
            || pixel.X < -16 || pixel.Y < -16 || pixel.X > Width + 16 || pixel.Y > Height + 16) return false;
        if (!IsActorSelected(actor) && (helperMarkers >= MaxHelperMarkers
            || Vector3.DistanceSquared(position, Camera.Position) > HelperDrawDistance * HelperDrawDistance)) return false;
        helperMarkers++;
        return true;
    }

    /// <summary>
    /// The view's right and up directions in world space, for drawing things that face the camera. Correct in the top-down view too
    /// </summary>
    public (Vector3 Right, Vector3 Up) GetViewAxes()
    {
        Matrix4x4 view = Camera.ViewMatrix;
        var right = new Vector3(view.M11, view.M21, view.M31);
        var up = new Vector3(view.M12, view.M22, view.M32);
        return (right.LengthSquared() > 0 ? Vector3.Normalize(right) : Vector3.UnitX, up.LengthSquared() > 0 ? Vector3.Normalize(up) : Vector3.UnitZ);
    }

    //keep in sync with the tint of highlighted meshes in LevelEditorShader.hlsl
    public static readonly Vector4 HighlightColor = new(1f, 0.62f, 0.12f, 1);

    /// <summary>
    /// Mesh components the selected light is eligible to light. Drawn tinted and outlined
    /// </summary>
    public HashSet<PrimitiveComponentProxy> HighlightedComponents { get; } = [];

    /// <summary>
    /// Light components eligible to light the selected mesh. Their icons are outlined
    /// </summary>
    public HashSet<LegendaryExplorerCore.Packages.ExportEntry> HighlightedLights { get; } = [];

    /// <summary>
    /// Outlines a highlighted component's bounding box
    /// </summary>
    public void DrawHighlightBounds(BoxSphereBounds bounds)
    {
        Vector3 o = bounds.Origin, e = bounds.BoxExtent;
        Span<Vector3> corners = stackalloc Vector3[8];
        for (int i = 0; i < 8; i++)
        {
            corners[i] = o + new Vector3((i & 1) == 0 ? -e.X : e.X, (i & 2) == 0 ? -e.Y : e.Y, (i & 4) == 0 ? -e.Z : e.Z);
        }
        for (int i = 0; i < 8; i++)
        {
            for (int bit = 1; bit < 8; bit <<= 1)
            {
                if ((i & bit) == 0) WorldPrimitives.AddLine(corners[i], corners[i | bit], HighlightColor, BatchedPrimitives.NoHitId);
            }
        }
    }

    /// <summary>
    /// The size of a pixel, in world units, at a point's depth
    /// </summary>
    public float WorldUnitsPerPixel(Vector3 point)
    {
        if (Camera.IsOrthographic || Width <= 0)
        {
            return Camera.OrthoWidth / Math.Max(Width, 1);
        }
        return WorldToScreen(point).W * 2 / (Width * Camera.ProjectionMatrix.M11);
    }

    /// <summary>
    /// The ray through a pixel of the viewport, from the near plane into the scene
    /// </summary>
    public (Vector3 Origin, Vector3 Direction) GetPixelRay(int x, int y)
    {
        //unprojected into view space, then turned into the world: inverting the whole view-projection loses several pixels of precision
        //tens of thousands of units from the world origin, where the near plane is a rounding error away from the eye
        Matrix4x4.Invert(Camera.ProjectionMatrix, out Matrix4x4 clipToView);
        float ndcX = 2f * (x + 0.5f) / Width - 1;
        float ndcY = 1 - 2f * (y + 0.5f) / Height;
        //reversed depth: the near plane is at 1
        Vector4 near = Vector4.Transform(new Vector4(ndcX, ndcY, 1, 1), clipToView);
        Vector4 far = Vector4.Transform(new Vector4(ndcX, ndcY, 0.5f, 1), clipToView);
        Vector3 nearView = new Vector3(near.X, near.Y, near.Z) / near.W;
        Vector3 farView = new Vector3(far.X, far.Y, far.Z) / far.W;
        //the view is a rotation and a translation, so its inverse rotation is its transpose
        Matrix4x4 view = Camera.ViewMatrix;
        Matrix4x4 viewToWorld = Matrix4x4.Transpose(view with { M41 = 0, M42 = 0, M43 = 0 });
        Vector3 origin = Vector3.TransformNormal(nearView - view.Translation, viewToWorld);
        Vector3 direction = Vector3.TransformNormal(farView - nearView, viewToWorld);
        return (origin, direction.LengthSquared() > 0 ? Vector3.Normalize(direction) : Camera.CameraForward);
    }

    /// <summary>Where UE3's editor puts an actor created by a click at a pixel: see <see cref="PlacementAt((Vector3, Vector3), bool, BoxSphereBounds?, float?)"/></summary>
    public PlacementPoint PlacementAt(int x, int y)
    {
        IHitProxy clicked = HitBufferView is not null ? GetHitProxy(x, y) : null;
        var ray = GetPixelRay(x, y);
        //a handle drawn over the scene is clicked as the actor it's for, which it's drawn on or around
        var actor = clicked switch
        {
            ActorProxy view => view,
            AxisHitProxy => TransformWidget.PivotActor,
            LightHandleHitProxy => LightGizmo.Attach as ActorProxy,
            SplineTangentHitProxy => SplineGizmo.Attach,
            SplinePointHitProxy point => point.Point,
            _ => null
        };
        //the clicked actor's own surface if it can tell, else its bounding box
        float? surface = actor?.RayHit(ray.Origin, ray.Direction, HalfWorldMax);
        return PlacementAt(ray, clicked is not null, surface is null ? actor?.GetBounds() : null, surface,
            surface is { } distance ? actor.SurfaceNormalAt(ray.Origin + ray.Direction * distance) : null);
    }

    //UE3's HALF_WORLD_MAX, how far a click's line check reaches
    private const float HalfWorldMax = 262144;

    /// <summary>
    /// Where UE3's editor puts an actor created by a click along <paramref name="ray"/>, as a viewport click that adds one does (UnEdViewport.cpp's
    /// PrivateAddActor, by UEditorEngine::UseActorFactory, with GEditor->ClickLocation as ClickActor, ClickSurface and ClickBackdrop leave it; the
    /// content browser's, AssetSelection.cpp's, also snaps the click before pushing it out). A click on something (a surface or an actor) places it where the
    /// line first meets the level's geometry within HALF_WORLD_MAX; if it meets none, at the depth the click was unprojected to (2 x UE3's 10 unit near
    /// plane). A click on the backdrop places it in front of the camera (MoveActorInFrontOfCamera), as far as its bounding cylinder's radius, 50 for an
    /// actor with none, as every class with a recipe is. In an orthographic view UE3's camera is at the edge of the world, so its backdrop click
    /// (HALF_WORLD_MAX along the line) is on the world's middle plane: Z = 0 in this top view. Here the level's geometry is its BSP and the meshes
    /// with static shadowing (<see cref="LevelGeometry.FirstHit"/>), in place of the actors' collision. An actor clicked that isn't part of it is
    /// met at <paramref name="clickedSurface"/>, the distance to its own surface (a terrain's), if it's nearer; or else, if the line meets what's
    /// behind it (outside its <paramref name="clickedBounds"/>: a moving mesh, say), at its bounding box. Pushed out along the surface's normal (the
    /// geometry's, the actor's own, <paramref name="clickedNormal"/>, or the box face's): FBoxPushOut of no collision extent, 0.1 units. Where a surface's
    /// normal can't be told (as when the line starts inside the BSP's solid space), it's taken to face back along the line
    /// </summary>
    public PlacementPoint PlacementAt((Vector3 Origin, Vector3 Direction) ray, bool clickedSomething, BoxSphereBounds? clickedBounds = null, float? clickedSurface = null,
        Vector3? clickedNormal = null)
    {
        (Vector3 origin, Vector3 direction) = ray;
        if (clickedSomething)
        {
            Vector3 end = origin + direction * HalfWorldMax;
            Vector3? hit = GetLevelGeometry(out _, current: true).FirstHit(origin, end, out Vector3? normal) is { } fraction ? Vector3.Lerp(origin, end, fraction) : null;
            if (clickedSurface is { } surface && !(hit is { } geometry && Vector3.Distance(origin, geometry) < surface))
                return PushedOut(origin + direction * surface, clickedNormal);
            //(not an actor whose box the camera is inside, a sky dome say, which the line enters where it starts)
            if (clickedBounds is { } bounds && !(hit is { } point && IsWithin(bounds, point)) && BoxEntry(origin, direction, bounds, out Vector3 face) is > 0 and var distance)
                return PushedOut(origin + direction * distance, face);
            return hit is { } location ? PushedOut(location, normal) : new(origin + direction * 20, null);
        }
        return new(Camera.IsOrthographic ? origin with { Z = 0 } : origin + direction * 50, null);

        PlacementPoint PushedOut(Vector3 location, Vector3? normal)
        {
            Vector3 n = Facing(normal ?? Vector3.Zero);
            return new(location + n * 0.1f, n);
        }

        //a unit normal facing back along the line: the line's own direction reversed if there's none
        Vector3 Facing(Vector3 normal)
        {
            Vector3 unit = Vector3.Normalize(normal);
            if (!float.IsFinite(unit.X) || !float.IsFinite(unit.Y) || !float.IsFinite(unit.Z)) return -direction;
            return Vector3.Dot(unit, direction) > 0 ? -unit : unit;
        }

        //within a unit of the box, as a surface it bounds is
        static bool IsWithin(BoxSphereBounds box, Vector3 point) =>
            Vector3.Abs(point - box.Origin) is var offset && offset.X <= box.BoxExtent.X + 1 && offset.Y <= box.BoxExtent.Y + 1 && offset.Z <= box.BoxExtent.Z + 1;
    }

    /// <summary>How far along a ray (from <paramref name="origin"/>, a unit <paramref name="direction"/>) it enters a box, within HALF_WORLD_MAX: 0 from inside it</summary>
    /// <param name="face">The outward normal of the face it enters by</param>
    private static float? BoxEntry(Vector3 origin, Vector3 direction, BoxSphereBounds box, out Vector3 face)
    {
        float near = 0, far = HalfWorldMax;
        face = default;
        for (int axis = 0; axis < 3; axis++)
        {
            float start = origin[axis], step = direction[axis], min = box.Origin[axis] - box.BoxExtent[axis], max = box.Origin[axis] + box.BoxExtent[axis];
            if (step == 0)
            {
                if (start < min || start > max) return null;
                continue;
            }
            float t1 = (min - start) / step, t2 = (max - start) / step;
            if (MathF.Min(t1, t2) > near)
            {
                near = MathF.Min(t1, t2);
                face = default;
                face[axis] = step > 0 ? -1 : 1;
            }
            far = MathF.Min(far, MathF.Max(t1, t2));
            if (near > far) return null;
        }
        return near;
    }

    /// <summary>
    /// While set, the window is placing an actor (one-shot): a left click in the viewport calls it with the pixel instead of selecting. The camera's
    /// controls, left drags included, are unchanged. (Escape, unhandled here, reaches the window, which cancels it)
    /// </summary>
    public Action<int, int> PlaceAt { get; set; }

    /// <summary>
    /// While set, a left click picks an actor with it instead of selecting one, and gizmos are put away. The camera's controls, left drags included, are
    /// unchanged. (Escape, unhandled here, reaches the window, which ends it)
    /// </summary>
    public ActorPicker Picker
    {
        get => picker;
        set
        {
            picker = value;
            ForgetHoveredPick();
            TransformWidget.CurrentAxis = EWidgetAxis.None;
        }
    }
    private ActorPicker picker;

    /// <summary>While picking: the actor a click picks, where the cursor last hovered, and why it can't be picked if it can't. Null over no actor</summary>
    internal (ActorProxy Actor, string Refusal)? HoveredPick { get; private set; }

    /// <summary>The visible actors that have been picked already, which are drawn tinted. Filled each frame while picking</summary>
    internal readonly HashSet<ActorProxy> PickedActors = [];

    //where HoveredPick was tested, and the view the hit buffer was drawn in then: it's tested again once a frame is drawn in another
    private (int X, int Y)? pickCursor;
    private Matrix4x4 pickView;
    //the view the hit buffer was last drawn in, which input moves the camera on from before the next frame
    private Matrix4x4 drawnView;

    private void ForgetHoveredPick()
    {
        HoveredPick = null;
        pickCursor = null;
    }

    /// <summary>Whether clicks go through <paramref name="decal"/> to what it's on: a decal that can't be picked would otherwise cover what can be</summary>
    internal bool PicksThrough(DecalActorProxy decal) => Picker?.Refusal(decal) is not null;

    /// <summary>Draws what follows with the hit ID <paramref name="hitId"/></summary>
    internal void SetHitTestId(int hitId) =>
        CurrentHitTestId = new Vector3((hitId & 0xFF) / 255f, ((hitId >> 8) & 0xFF) / 255f, ((hitId >> 16) & 0xFF) / 255f);

    /// <summary>While set, a left drag that starts on a terrain sculpts it instead of selecting or moving the camera (see <see cref="TerrainSculptMode"/>)</summary>
    public TerrainSculptMode TerrainSculpt
    {
        get => terrainSculpt;
        set
        {
            if (terrainSculpt == value) return;
            terrainSculpt?.EndStroke(DragEndReason.Cancelled);
            terrainSculpt?.MoveCursor(null);
            terrainSculpt = value;
        }
    }
    private TerrainSculptMode terrainSculpt;

    private readonly Dictionary<string, OutlinerCategoryState> _categories = [];

    public OutlinerCategoryState GetCategoryState(string category)
    {
        if (!_categories.TryGetValue(category, out var state))
        {
            _categories[category] = state = new OutlinerCategoryState(category);
        }
        return state;
    }

    public bool IsActorSelected(ActorProxy actor) => actor is not null && selectedActorSet.Contains(actor);

    public override bool IsActorVisible(ActorProxy actor)
    {
        if (!actor.HasSpatialRepresentation) return false;
        if (IsActorSelected(actor)) return true;
        if (actor.OwningFile?.IsVisible == false) return false;
        if (actor is DecalActorProxy)
            return GetCategoryState("Effects helpers").IsVisible || GetCategoryState("Decals").IsVisible;
        //helpers are shown by category, whatever bHidden says (plain spline points are editor-only)
        if (actor is EditorActorProxy or SplineActorProxy { IsLoft: false }) return GetCategoryState(actor.Category).IsVisible;
        return GetCategoryState(actor.Category).IsVisible && (!actor.IsHidden || ShowHidden);
    }

    public override bool IsComponentVisible(PrimitiveComponentProxy component)
        => IsActorSelected(component.Actor)
            || base.IsComponentVisible(component) && (!component.HiddenGame || ShowHidden);

    private bool IsHitProxyVisible(IHitProxy hitProxy) => hitProxy switch
    {
        ActorProxy actor => IsActorVisible(actor),
        AxisHitProxy => TransformWidget.HasVisibleTarget(this) && VolumeGizmo.Attach is null,
        LightHandleHitProxy => LightGizmo.Attach is ActorProxy light && IsActorVisible(light),
        SplineTangentHitProxy => SplineGizmo.Attach is { } loft && IsActorVisible(loft),
        VolumeHandleHitProxy => VolumeGizmo.Attach is { } volume && IsActorVisible(volume),
        SplinePointHitProxy point => IsActorVisible(point.Point),
        _ => true
    };

    /// <summary>
    /// Show actors and components that aren't rendered in game (bHidden or HiddenGame)
    /// </summary>
    public bool ShowHidden;

    /// <summary>Draw volumes' faces see-through in their color, as well as their outlines</summary>
    public bool SolidVolumes;

    private bool IsReadOnly;

    public LevelEditorRenderContext(bool readOnly = false) : base(sharePackages: !readOnly)
    {
        BackgroundColor = System.Windows.Media.Color.FromRgb(0x99, 0x99, 0x99);
        Camera.FirstPerson = true;
        TransformWidget = new Widget();
        IsReadOnly = readOnly;
        // A level is drawn as the game loads it
        PlaysUnactivatedCurves = false;
    }

    const int HitTestSize = 3;
    private ModifierKeys? clickModifiers;

    /// <summary>Whether a transform, light handle, spline tangent or terrain stroke is in progress, including controller transforms.</summary>
    public bool IsDragging => TransformWidget.IsDragging || LightGizmo.IsDragging || SplineGizmo.IsDragging || VolumeGizmo.IsDragging
        || TerrainSculpt?.IsStroking == true;

    public override bool HoldsMouseCapture => (IsDragging && !TransformWidget.IsGamepadDrag) || base.HoldsMouseCapture;

    //an Alt+drag's Alt is often released after the mouse, and its release mustn't then open the window's menu
    private bool altReleaseOwed;

    public override bool ClaimsAltKeys => IsDragging || altReleaseOwed;

    /// <summary>
    /// Hide the pointer for controller input. Mouse tools use a copy cursor for Alt+drag and a crosshair for placement, sculpting and picking.
    /// </summary>
    public override Cursor ViewportCursor
    {
        get
        {
            if (usingGamepad) return Cursors.None;
            if (TransformWidget.IsDuplicateDrag) return CopyCursor;
            if (HoveredPick?.Refusal is not null) return Cursors.No;
            if (PlaceAt is not null || TerrainSculpt is not null || Picker is not null) return Cursors.Cross;
            return !IsDragging && TransformWidget.CurrentAxis is not EWidgetAxis.None && TransformWidget.CanDuplicateDrag
                && CurrentModifiers() is ModifierKeys.Alt ? CopyCursor : null;
        }
    }

    /// <summary>The modifier keys held now, for the cursor. Replaceable in tests</summary>
    public Func<ModifierKeys> CurrentModifiers { get; set; } = static () => Keyboard.Modifiers;

    /// <summary>Windows' drag-and-drop copy cursor (the arrow with a "+"), which OLE keeps as cursor 3 in ole32.dll; the arrow if it's missing</summary>
    public static Cursor CopyCursor => copyCursor ??= LoadCopyCursor();
    private static Cursor copyCursor;

    private static Cursor LoadCopyCursor()
    {
        IntPtr cursor = NativeLibrary.TryLoad("ole32.dll", out IntPtr ole32) ? WindowsAPI.LoadCursor(ole32, 3) : IntPtr.Zero;
        //(shared, so it's never destroyed)
        return cursor == IntPtr.Zero ? Cursors.Arrow : CursorInteropHelper.Create(new SafeFileHandle(cursor, ownsHandle: false));
    }

    /// <summary>Whether the left button is down, for noticing a release the viewport never received. Replaceable in tests</summary>
    public Func<bool> IsLeftButtonDown { get; set; } = static () => Mouse.LeftButton is MouseButtonState.Pressed;

    /// <summary>Buttons whose next release belongs to a cancelled drag, so it must not also click the scene</summary>
    private readonly HashSet<MouseButtons> swallowedReleases = [];

    /// <summary>Ends whichever drag is active. Cancelling restores what it started from and records nothing</summary>
    public void EndDrag(DragEndReason reason)
    {
        if (!IsDragging) return;
        if (reason is DragEndReason.Cancelled && !TransformWidget.IsGamepadDrag) swallowedReleases.Add(MouseButtons.Left);
        TransformWidget.EndDrag(reason);
        LightGizmo.EndDrag(reason);
        SplineGizmo.EndDrag(reason);
        VolumeGizmo.EndDrag(reason);
        TerrainSculpt?.EndStroke(reason);
    }

    public override bool MouseUp(MouseButtons button, int x, int y) => MouseUp(button, x, y, Keyboard.Modifiers);

    /// <summary>Completes a viewport click with its mouse-down modifiers, including clicks on a spline actor's mesh.</summary>
    public bool MouseUp(MouseButtons button, int x, int y, ModifierKeys modifiers)
    {
        if (button is MouseButtons.Left)
        {
            modifiers = clickModifiers ?? modifiers;
            clickModifiers = null;
        }
        if (swallowedReleases.Remove(button)) return true;
        if (TransformWidget.IsGamepadDrag) return true;
        if (IsDragging)
        {
            //only the drag's own button completes it
            if (button is MouseButtons.Left) EndDrag(DragEndReason.Completed);
            return true;
        }
        if (button is MouseButtons.Left && PlaceAt is { } place)
        {
            //a camera drag isn't a placement
            if (!base.MouseUp(button, x, y)) place(x, y);
            return true;
        }
        if (base.MouseUp(button, x, y)) return true;
        if (Picker is not null)
        {
            //(a right click's menu would select what it's on)
            if (button is MouseButtons.Left) PickAt(x, y);
            return true;
        }

        if (HitBufferView is not null)
        {
            IHitProxy selected = GetHitProxy(x, y);

            TransformWidget.CurrentAxis = EWidgetAxis.None;
            if (button is MouseButtons.Left && EditSplineConnection(selected, modifiers)) return true;
            ActorProxy picked = HitActor(selected);
            //a click off the reshaped volume's points (on nothing, or on the volume itself) lets go of them
            if (button is MouseButtons.Left && VolumeGizmo.Attach is { } reshaping && selected is not VolumeHandleHitProxy
                && (picked is null || picked == reshaping) && modifiers is ModifierKeys.None)
            {
                VolumeGizmo.ClearSelection();
            }
            if (picked is not null)
            {
                if (button is MouseButtons.Right)
                {
                    if (!IsActorSelected(picked))
                    {
                        ActorPicked?.Invoke(picked, SelectionAction.Replace);
                    }
                    ActorMenuRequested?.Invoke(picked);
                }
                else
                {
                    SelectionAction action = modifiers.HasFlag(ModifierKeys.Control) ? SelectionAction.Toggle
                        : modifiers.HasFlag(ModifierKeys.Shift) ? SelectionAction.Add
                        : SelectionAction.Replace;
                    ActorPicked?.Invoke(picked, action);
                }
            }
            else if (selected is AxisHitProxy axisProxy)
            {
                TransformWidget.CurrentAxis = axisProxy.Axis;
            }
        }

        return false;
    }

    public override bool MouseDown(MouseButtons button, int x, int y) => MouseDown(button, x, y, Keyboard.Modifiers);

    /// <summary>Starts a viewport click, retaining Ctrl/Shift even if released before the mouse button.</summary>
    public bool MouseDown(MouseButtons button, int x, int y, ModifierKeys modifiers)
    {
        ResetGamepad();
        //the press hit-tests for itself, and a hover read later mustn't change what it picked
        pendingHover = null;
        //a new press supersedes a release that never arrived
        swallowedReleases.Remove(button);
        if (IsDragging)
        {
            //the drag's release was missed if the left button is up, or pressed again: it ended there
            if (button is MouseButtons.Left || !IsLeftButtonDown())
            {
                EndDrag(DragEndReason.Completed);
            }
            else
            {
                //another button cancels the drag, and its own release mustn't click the scene either
                EndDrag(DragEndReason.Cancelled);
                swallowedReleases.Add(button);
                return true;
            }
        }
        if (button is MouseButtons.Left) clickModifiers = modifiers;
        //a press on a terrain is the brush's; anywhere else the camera's, as usual
        if (button is MouseButtons.Left && TerrainSculpt is { } sculpt && sculpt.BeginStroke(this, x, y, modifiers))
        {
            //(a refused press mustn't select or move the camera on release either)
            if (!sculpt.IsStroking) swallowedReleases.Add(button);
            return true;
        }
        //a placement or picking click neither selects nor drags a widget; dragging still moves the camera
        if (button is MouseButtons.Left && PlaceAt is not null || Picker is not null)
        {
            //the click is the placement's or the picker's, whether or not it starts a camera drag
            base.MouseDown(button, x, y);
            return true;
        }
        if (HitBufferView is not null)
        {
            IHitProxy selected = GetHitProxy(x, y);

            TransformWidget.CurrentAxis = EWidgetAxis.None;
            switch (selected)
            {
                case AxisHitProxy axisProxy when button is MouseButtons.Left:
                    TransformWidget.CurrentAxis = axisProxy.Axis;
                    //Alt alone duplicates; other combinations drag as they always have
                    TransformWidget.BeginDrag(x, y, duplicate: modifiers is ModifierKeys.Alt);
                    altReleaseOwed = modifiers.HasFlag(ModifierKeys.Alt);
                    return true;
                case LightHandleHitProxy handleProxy when button is MouseButtons.Left:
                    LightGizmo.BeginDrag(handleProxy.Handle);
                    if (LightGizmo.IsDragging) return true;
                    break;
                case SplineTangentHitProxy tangentProxy when button is MouseButtons.Left:
                    SplineGizmo.BeginDrag(this, tangentProxy.Handle, x, y);
                    if (SplineGizmo.IsDragging) return true;
                    break;
                case VolumeHandleHitProxy volumeHandle when button is MouseButtons.Left && VolumeGizmo.Press(this, volumeHandle, x, y, modifiers):
                    //(a Ctrl+click selects without dragging, and its release mustn't click the scene; an Alt+drag extrudes a face, and Alt's release mustn't
                    //open the window's menu)
                    if (!VolumeGizmo.IsDragging) swallowedReleases.Add(button);
                    altReleaseOwed = modifiers.HasFlag(ModifierKeys.Alt);
                    return true;
            }
        }
        return base.MouseDown(button, x, y);
    }

    public override bool KeyDown(Key key)
    {
        ShowMouseCursor();
        if (IsDragging)
        {
            if (key is Key.Escape)
            {
                EndDrag(DragEndReason.Cancelled);
                return true;
            }
            //Alt mustn't reach the window's menu while it's held during a drag
            if (key is Key.LeftAlt or Key.RightAlt) return true;
        }
        return base.KeyDown(key);
    }

    public override bool KeyUp(Key key)
    {
        if (key is Key.LeftAlt or Key.RightAlt && (IsDragging || altReleaseOwed))
        {
            altReleaseOwed = false;
            return true;
        }
        return base.KeyUp(key);
    }

    //losing the mouse or keyboard to anything else (another window, a dialog) abandons the drag
    public override bool LostMouseFocus()
    {
        EndDrag(DragEndReason.Cancelled);
        return base.LostMouseFocus();
    }

    //(the brush isn't outlined where the cursor was once it's gone)
    public override void MouseLeft()
    {
        TerrainSculpt?.MoveCursor(null);
        if (Picker is null) return;
        pendingHover = null;
        ForgetHoveredPick();
    }

    public override bool LostKeyboardFocus()
    {
        ResetGamepad();
        EndDrag(DragEndReason.Cancelled);
        altReleaseOwed = false;
        return base.LostKeyboardFocus();
    }

    /// <summary>Handles Ctrl clicks on spline markers or meshes through the real hit buffer; Shift breaks instead of connecting or flipping.</summary>
    public bool EditSplineConnection(int x, int y, ModifierKeys modifiers) => EditSplineConnection(GetHitProxy(x, y), modifiers);

    private bool EditSplineConnection(IHitProxy hit, ModifierKeys modifiers)
    {
        var target = hit switch { SplinePointHitProxy point => point.Point, SplineActorProxy actor => actor, _ => null };
        if (!modifiers.HasFlag(ModifierKeys.Control) || SplineGizmo.Attach is not { } source
            || target is null) return false;
        if (modifiers.HasFlag(ModifierKeys.Shift)) source.BreakConnection(target);
        else source.ConnectOrFlip(target);
        return true;
    }

    public override bool MouseMove(int x, int y)
    {
        ShowMouseCursor();
        if (TransformWidget.IsGamepadDrag) return true;
        TerrainSculpt?.MoveCursor((x, y));
        if (IsDragging)
        {
            //failsafe if the release was never received: the button was let go, so the drag is complete
            if (!IsLeftButtonDown())
            {
                EndDrag(DragEndReason.Completed);
                return true;
            }
            if (TransformWidget.IsDragging) TransformWidget.Drag(this, x, y);
            else if (LightGizmo.IsDragging) LightGizmo.Drag(this, x, y);
            //(a stroke is applied each frame, where the cursor now is)
            else if (SplineGizmo.IsDragging) SplineGizmo.Drag(this, x, y);
            else if (VolumeGizmo.IsDragging) VolumeGizmo.Drag(this, x, y);
            return true;
        }
        if (base.MouseMove(x, y))
        {
            //(a camera drag: what it leaves under the cursor is tested once it ends)
            if (Picker is not null) (pickCursor, pickView) = ((x, y), default);
            return true;
        }

        pendingHover = (x, y);
        return false;
    }

    /// <summary>
    /// Where the cursor last hovered, hit-tested once a frame in <see cref="Update"/>. Reading the hit buffer waits for the GPU,
    /// so testing every mouse move stalls the UI thread for each one, and a fast-moving mouse stops frames being drawn at all
    /// </summary>
    private (int X, int Y)? pendingHover;

    private void UpdateHover(int x, int y)
    {
        if (Picker is not null)
        {
            HoveredPick = FindPick(x, y);
            pickCursor = (x, y);
            pickView = drawnView;
            return;
        }
        if (HitBufferView is not null)
        {
            IHitProxy selected = GetHitProxy(x, y);

            TransformWidget.CurrentAxis = EWidgetAxis.None;
            LightGizmo.HoveredHandle = LightHandle.None;
            SplineGizmo.HoveredHandle = SplineTangentHandle.None;
            VolumeGizmo.Hovered = null;
            switch (selected)
            {
                case VolumeHandleHitProxy volumeHandle:
                    VolumeGizmo.Hovered = volumeHandle;
                    break;
                case AxisHitProxy axisProxy:
                    TransformWidget.CurrentAxis = axisProxy.Axis;
                    break;
                case LightHandleHitProxy handleProxy:
                    LightGizmo.HoveredHandle = handleProxy.Handle;
                    break;
                case SplineTangentHitProxy tangentProxy:
                    SplineGizmo.HoveredHandle = tangentProxy.Handle;
                    break;
            }
        }
    }

    private static ActorProxy HitActor(IHitProxy hit) => hit switch
    {
        ActorProxy actor => actor,
        SplinePointHitProxy point => point.Point,
        _ => null
    };

    private void PickAt(int x, int y)
    {
        UpdateHover(x, y);
        if (HoveredPick is not (var actor, null)) return;
        Picker.Pick(actor);
        //(picking it may have changed whether it can be picked)
        if (Picker is not null) pendingHover = (x, y);
    }

    /// <summary>
    /// The actor a click at a pixel picks with <see cref="Picker"/>: the one there, or if that can't be picked, one within the pick radius that can be (a
    /// thin outline, say). If none can be, the one that's there or near it, with why it can't be picked
    /// </summary>
    private (ActorProxy Actor, string Refusal)? FindPick(int x, int y)
    {
        //(a click can be released just outside the viewport)
        if (HitBufferView is null || x < 0 || y < 0 || x >= Width || y >= Height) return null;
        int[] ids = ReadHitIds(x, y, out int center);
        (ActorProxy Actor, string Refusal)? best = null;
        int bestScore = 0;
        foreach (int id in ids.Distinct())
        {
            if (!HitProxies.TryGetAt(id, out var hit) || HitActor(hit) is not { } actor || !IsHitProxyVisible(hit)) continue;
            string refusal = Picker.Refusal(actor);
            int score = (refusal is null ? 100 : 0) + (id == ids[center] ? 10 : 0) + hit.HitPriority;
            if (score <= bestScore) continue;
            best = (actor, refusal);
            bestScore = score;
        }
        return best;
    }

    /// <summary>The hit IDs within the pick radius of a pixel, whose own is at <paramref name="center"/></summary>
    private int[] ReadHitIds(int x, int y, out int center)
    {
        int minX = Math.Max(x - HitTestSize, 0);
        int maxX = Math.Min(x + HitTestSize, Width - 1);
        int minY = Math.Max(y - HitTestSize, 0);
        int maxY = Math.Min(y + HitTestSize, Height - 1);

        var hitData = ReadHitTestData(minX, minY, maxX, maxY);

        center = (y - minY) * (maxX - minX + 1) + x - minX;
        return MemoryMarshal.Cast<SharpDX.Color, int>(hitData).ToArray();
    }

    private IHitProxy GetHitProxy(int x, int y, bool actorsOnly = false)
    {
        int[] indexes = ReadHitIds(x, y, out int under);

        // Prefer the actor under the reticle. Fall back to the normal pick radius for thin edges and handles.
        if (actorsOnly && HitProxies.TryGetAt(indexes[under], out var center)
            && HitActor(center) is not null && IsHitProxyVisible(center)) return center;

        IHitProxy selected = null;

        for (int i = 0; i < indexes.Length; i += 1)
        {
            if (HitProxies.TryGetAt(indexes[i], out IHitProxy hitProxy)
                && (!actorsOnly || HitActor(hitProxy) is not null)
                && IsHitProxyVisible(hitProxy)
                && (selected is null || selected.HitPriority < hitProxy.HitPriority))
            {
                selected = hitProxy;
            }
        }

        return selected;
    }

    private unsafe SharpDX.Color[] ReadHitTestData(int minX, int minY, int maxX, int maxY)
    {
        int sizeX = maxX - minX + 1;
        int sizeY = maxY - minY + 1;

        var data = new SharpDX.Color[sizeX * sizeY];


        using var tempTex = new Texture2D(Device, new Texture2DDescription
        {
            ArraySize = 1,
            BindFlags = BindFlags.None,
            CpuAccessFlags = CpuAccessFlags.Read,
            Format = Format.B8G8R8A8_UNorm,
            Height = sizeY,
            Width = sizeX,
            MipLevels = 1,
            OptionFlags = ResourceOptionFlags.None,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging
        });

        ImmediateContext.CopySubresourceRegion(HitBuffer, 0, new ResourceRegion(minX, minY, 0, maxX + 1, maxY + 1, 1), tempTex, 0);
        var lockedData = ImmediateContext.MapSubresource(tempTex, 0, MapMode.Read, SharpDX.Direct3D11.MapFlags.None);

        for (int y = 0; y < sizeY; y++)
        {
            var srcSpan = new Span<SharpDX.Color>((lockedData.DataPointer + y * lockedData.RowPitch).ToPointer(), sizeX);
            var destSpan = data.AsSpan(sizeX * y, sizeX);
            for (int x = 0; x < sizeX; x++)
            {
                var srcColor = srcSpan[x];
                destSpan[x] = new(srcColor.B, srcColor.G, srcColor.R, (byte)0);
            }
        }

        ImmediateContext.UnmapSubresource(tempTex, 0);

        return data;
    }

    public void DrawUI()
    {
        TerrainSculpt?.Draw(this);
        WorldPrimitives.Render(this);
        Sprites.Render(this);
        helperMarkers = 0;
        foreach (UIElement uiElem in DrawList_UI)
        {
            //(a gizmo would cover what's to be picked. The arrows can't be clicked, and show what picking an attachment did)
            if (Picker is not null && uiElem != AttachmentArrows) continue;
            //(a volume being reshaped is edited by its points' gizmo instead)
            if (uiElem == TransformWidget && (!TransformWidget.HasVisibleTarget(this) || VolumeGizmo.Attach is not null)) continue;
            uiElem.Draw(this);
        }
        UIPrimitives.Render(this);
    }

    public override void Render()
    {
        drawnView = Camera.ViewProjectionMatrix;
        base.Render();
    }

    public override void Update(float timestep)
    {
        if (Picker is not null && !HoldsMouseCapture && pickCursor is { } cursor && pickView != drawnView) pendingHover ??= cursor;
        //(a drag owns what's hovered until it ends)
        if (pendingHover is (int hoverX, int hoverY) &&!IsDragging) UpdateHover(hoverX, hoverY);
        pendingHover = null;
        // Pose before skinning; hidden actors still need current bounds for light environments.
        base.Update(timestep);
        TerrainSculpt?.Update(this, timestep);
        foreach (ActorProxy actor in DrawList_3D)
        {
            actor.UpdateScene(this, timestep);
        }
    }

    public void LoadActors(IList<ActorProxy> actors)
    {
        actorViews = null;
        decalReceivers = null;
        DrawList_3D.AddRange(actors);
        foreach (var decal in DrawList_3D.OfType<DecalActorProxy>()) decal.BindReceivers(this);
        foreach (var actor in actors)
        {
            actor.IsInScene = true;
            AddHitProxies(actor);
        }
        if (!DrawList_UI.Contains(LightGizmo))
        {
            //before the transform widget, so that the widget is drawn over the light's radius
            DrawList_UI.Insert(0, LightGizmo);
            LightGizmo.GetHandleHitProxies(ref HitProxies);
        }
        //read-only views use it too, to select loft points; it has no handles for them
        if (!DrawList_UI.Contains(SplineGizmo))
        {
            DrawList_UI.Insert(0, SplineGizmo);
            SplineGizmo.GetHandleHitProxies(ref HitProxies);
        }
        if (!IsReadOnly && !DrawList_UI.Contains(TransformWidget))
        {
            DrawList_UI.Add(TransformWidget);
            TransformWidget.GetAxisHitProxies(ref HitProxies);
        }
        //(registers its handles as it draws them)
        if (!IsReadOnly && !DrawList_UI.Contains(VolumeGizmo)) DrawList_UI.Add(VolumeGizmo);
        if (!DrawList_UI.Contains(AttachmentArrows)) DrawList_UI.Insert(0, AttachmentArrows);
    }

    public void UnloadLevel()
    {
        ResetGamepad();
        actorViews = null;
        decalReceivers = null;
        TextureCache.Clear();
        EmptyCaches();
        ClearLights();
        HitProxies.Reset();
        foreach (var actor in DrawList_3D) actor.IsInScene = false;
        DrawList_3D.DisposeAndClear();
        DrawList_UI.Clear();
        TransformWidget.ClearTargets();
        SetSelection(null);
        LightGizmo.Attach = null;
        SplineGizmo.Attach = null;
        VolumeGizmo.End();
        VolumeGizmo.ForgetHitProxies();
        HighlightedComponents.Clear();
        HighlightedLights.Clear();
        PickedActors.Clear();
        ForgetHoveredPick();
    }

    public override void CreateSizeDependentResources(int width, int height, Texture2D newBackBuffer)
    {
        base.CreateSizeDependentResources(width, height, newBackBuffer);
    }

    public override void DisposeSizeDependentResources()
    {
        base.DisposeSizeDependentResources();
    }

    public override void DisposeResources()
    {
        LightSprites.Dispose();
        HelperSprites.Dispose();
        //its batches are keyed by the sprite textures just disposed
        Sprites.Clear();
        base.DisposeResources();
    }

    /// <summary>Stops drawing those of <paramref name="actors"/> that are drawn, in one pass over the scene however many there are</summary>
    internal void RemoveActors(IReadOnlyList<ActorProxy> actors)
    {
        var removed = actors?.Where(a => a.IsInScene).ToHashSet();
        if (removed is not { Count: > 0 }) return;
        actorViews = null;
        decalReceivers = null;
        DrawList_3D.RemoveAll(removed.Contains);
        if (HoveredPick is var (hovered, _) && removed.Contains(hovered)) ForgetHoveredPick();
        foreach (var actor in removed)
        {
            actor.IsInScene = false;
            actor.IsOutOfScene = true;
            foreach (var mesh in actor.Components.OfType<MeshComponentProxy>()) mesh.SetSceneMembership(false);
            HitProxies.RemoveAt(actor.HitID);
            if (actor is SplineActorProxy spline)
            {
                HitProxies.RemoveAt(spline.PointHitProxy.HitID);
                spline.OnSceneMembershipChanged();
            }
        }
    }

    private void AddHitProxies(ActorProxy actor)
    {
        actor.HitID = HitProxies.Add(actor);
        if (actor is SplineActorProxy spline) spline.PointHitProxy.HitID = HitProxies.Add(spline.PointHitProxy);
    }

    /// <summary>
    /// Draws actors at the end of the draw list in one pass. Ones already drawn stay where they are. Decals are rebound once, at the end
    /// </summary>
    internal void AddActors(IReadOnlyList<ActorProxy> actors)
    {
        var adding = actors?.Where(a => a is not null && !a.IsInScene).Distinct().ToArray();
        if (adding is not { Length: > 0 }) return;
        actorViews = null;
        decalReceivers = null;
        DrawList_3D.AddRange(adding);
        ActivateAddedActors(adding);
    }

    /// <summary>
    /// Draws actors, each at its index in the draw list as it will be (as inserting them in order of index does, past the end going at the end), such as
    /// where they were before a <see cref="SceneEdit"/> took them out. One already drawn stays where it is. Decals are rebound once, at the end
    /// </summary>
    internal void InsertActors(IReadOnlyList<(int Index, ActorProxy Actor)> entries)
    {
        var adding = entries?.Where(e => !e.Actor.IsInScene).DistinctBy(e => e.Actor).OrderBy(e => e.Index).ToArray();
        if (adding is not { Length: > 0 }) return;
        actorViews = null;
        decalReceivers = null;
        //(merged with the list in one pass: inserting each would move the rest of the list each time)
        var merged = new List<ActorProxy>(DrawList_3D.Count + adding.Length);
        int next = 0;
        foreach (var (index, actor) in adding)
        {
            while (merged.Count < index && next < DrawList_3D.Count) merged.Add(DrawList_3D[next++]);
            merged.Add(actor);
        }
        merged.AddRange(DrawList_3D.Skip(next));
        DrawList_3D.Clear();
        DrawList_3D.AddRange(merged);
        ActivateAddedActors(adding.Select(e => e.Actor));
    }

    private void ActivateAddedActors(IEnumerable<ActorProxy> added)
    {
        foreach (var actor in added)
        {
            actor.IsInScene = true;
            actor.IsOutOfScene = false;
            foreach (var mesh in actor.Components.OfType<MeshComponentProxy>()) mesh.SetSceneMembership(true);
            AddHitProxies(actor);
            (actor as SplineActorProxy)?.OnSceneMembershipChanged();
        }
        foreach (var decal in DrawList_3D.OfType<DecalActorProxy>()) decal.BindReceivers(this);
    }

    /// <summary>What a hit ID picks, if it's registered</summary>
    public bool TryGetHitProxy(int hitId, out IHitProxy hitProxy) => HitProxies.TryGetAt(hitId, out hitProxy);
}
