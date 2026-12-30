using System;
using System.Collections.Generic;
using System.Linq;
using LegendaryExplorerCore.Misc;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// A copy of an actor, until it's committed: drawn by stand-ins of its source's static mesh, skeletal mesh and brush components (exports that aren't in the
/// package, as a new actor's are), each with its source's values and placed as it is on its source. Its meshes' lighting is edited on its stand-ins, and
/// written by its commit onto its copies of its source's components; once committed, it's drawn as its class is, from its own export. Its light
/// environment isn't drawn (its stand-ins are lit as other meshes are). In its source's level it's drawn with its source's baked lighting, which its
/// commit copies; in another, with none, as its commit drops it
/// </summary>
internal sealed class ActorCloneProxy : ActorProxy
{
    private readonly string category;
    private readonly bool isVolume;
    private readonly int hitPriority;
    //the source's component each stand-in is drawn from
    private readonly Dictionary<PrimitiveComponentProxy, ExportEntry> drawnFrom = [];
    //the saved components its source's view offers materials of, as they're drawn from (a copy draws more of its saved actor's components than its view may)
    private readonly HashSet<ExportEntry> materialChoices;

    public override string Category => category;
    public override bool IsVolume => isVolume;
    public override int HitPriority => hitPriority;

    /// <param name="source">What it's a copy of: <paramref name="saved"/>'s view, or a copy of it</param>
    /// <param name="saved">The saved actor it's a copy of, or the collection's member</param>
    /// <param name="isMember">Whether <paramref name="saved"/> is a collection's member, which is its component alone</param>
    internal ActorCloneProxy(IActorEditorContext context, ActorRecord draft, PropertyCollection properties, ActorProxy source, ExportEntry saved, bool isMember,
        bool loadPreview = true)
        : base(context, draft, properties)
    {
        category = source.Category;
        isVolume = source.IsVolume;
        hitPriority = source.HitPriority;
        materialChoices = source.Components.OfType<MeshComponentProxy>().Where(m => m.CanChooseMaterials).Select(m => m.CopiedFrom ?? m.Export).ToHashSet();
        var cache = context.PackageCache;
        var drawn = new Dictionary<ExportEntry, PrimitiveComponentProxy>();
        //(the stand-ins drawn so far are disposed with it if it can't be drawn)
        try
        {
            // A member is drawn from its component, as its collection's view draws it
            if (isMember) Draw(saved, null);
            else
            {
                // The components under it that its own properties refer to (not those only its archetype's do), each named by a property that refers to it:
                // one of its own (StaticMeshComponent) before an entry in an array (Components[1]), which is serialized first
                var references = saved.GetProperties().SelectMany(p => p switch
                {
                    ObjectProperty o => [(Name: p.Name.Instanced, o.Value, InArray: false)],
                    ArrayProperty<ObjectProperty> a => a.Select((o, i) => (Name: $"{p.Name.Instanced}[{i}]", o.Value, InArray: true)),
                    _ => []
                }).OrderBy(r => r.InArray);
                foreach (var (name, component, _) in references)
                {
                    if (saved.FileRef.TryGetUExport(component, out var export) && export.Parent == saved) Draw(export, name);
                }
            }
            if (loadPreview)
            {
                IsVolumetricMesh = Components.OfType<StaticMeshComponentProxy>().Any(mesh => mesh.IsVolumetric);
                // A character's head is morphed, as its class's view morphs it (BioPawnProxy, SFXSkeletalMeshActorProxy, SFXStuntActorProxy)
                string head = Pcc.Game.IsGame1() ? "m_oHeadMesh" : "HeadMesh";
                if (saved.GetProperty<ObjectProperty>(head)?.ResolveToEntry(saved.FileRef) is ExportEntry headExport && drawn.GetValueOrDefault(headExport) is SkeletalMeshComponentProxy headMesh)
                    ApplyMorphFace(headMesh);
            }
            //a draft is wholly uncommitted
            UpdateDirty();
        }
        catch
        {
            Dispose();
            throw;
        }

        PrimitiveComponentProxy Draw(ExportEntry component, string propertyName)
        {
            if (drawn.TryGetValue(component, out var done))
            {
                //drawn first as another's animation parent
                if (done is not null && propertyName is not null) done.ActorPropertyName ??= propertyName;
                return done;
            }
            //(and so, a component that's its own animation parent isn't drawn twice)
            drawn[component] = null;
            var game = component.Game;
            bool Is(string baseClass) => GlobalUnrealObjectInfo.IsA(component.ClassName, baseClass, game);
            // Only meshes and brushes are drawn. A spline mesh is a spline point's connection, which isn't cloned this way
            bool isStaticMesh = Is("StaticMeshComponent") && !Is("SplineMeshComponent"), isSkeletalMesh = Is("SkeletalMeshComponent");
            if (!isStaticMesh && !isSkeletalMesh && component.ClassName != "BrushComponent") return null;
            // Its values are its own (references stripped, as they'd refer to its source's objects); its mesh and materials are its source's
            var values = loadPreview ? EffectiveLightingProperties.ReadValues(component, cache) : [];
            PreviewAssets Assets(string meshProperty)
            {
                if (!loadPreview) return null;
                var (mesh, meshPackage) = EffectiveLightingProperties.Reference(component, meshProperty, cache);
                var (materials, materialPackage) = EffectiveLightingProperties.Inherited<ArrayProperty<ObjectProperty>>(component, "Materials", cache);
                return new PreviewAssets(AssetReference.Of(mesh?.ResolveToEntry(meshPackage), Pcc, cache),
                    [.. (materials ?? Enumerable.Empty<ObjectProperty>()).Select(m => AssetReference.Of(m.ResolveToEntry(materialPackage), Pcc, cache))]);
            }
            // None already exists in every package. Pending properties bypass serialization, so even the package's name table stays untouched
            ExportEntry StandIn(ObjectBinary binary = null) => new(Pcc, null, "None", new byte[8], binary: binary);
            PrimitiveComponentProxy proxy;
            if (isStaticMesh)
            {
                // In its source's level it keeps its source's baked lighting, as its commit does; another level's lights didn't make it (ForAnotherLevel)
                proxy = new StaticMeshComponentProxy(context.RenderContext, StandIn(StaticMeshComponent.Create()), this, values,
                    bakedLighting: component.FileRef == Pcc ? component : null, previewAssets: Assets("StaticMesh"), loadPreview: loadPreview);
            }
            else if (isSkeletalMesh)
            {
                // Drawn after the component it's transformed from, which is drawn first if it hasn't been
                var parent = loadPreview ? EffectiveLightingProperties.Reference(component, "ParentAnimComponent", cache) : default;
                var animParent = parent.Property?.ResolveToEntry(parent.Package) is ExportEntry parentExport && parentExport.Parent == saved ? Draw(parentExport, null) : null;
                proxy = new SkeletalMeshComponentProxy(context.RenderContext, StandIn(), this, values, Assets("SkeletalMesh"), animParent, loadPreview: loadPreview);
            }
            else proxy = new BrushComponentProxy(context.RenderContext, StandIn(BrushComponent.Create()), this, values);
            proxy.ActorPropertyName = propertyName;
            drawn[component] = proxy;
            drawnFrom[proxy] = component;
            Components.Add(proxy);
            return proxy;
        }
    }

    /// <summary>The saved actor's component <paramref name="drawn"/>, one of its stand-ins, is drawn from</summary>
    internal ExportEntry DrawnFrom(PrimitiveComponentProxy drawn) => drawnFrom.GetValueOrDefault(drawn);

    /// <summary>Whether its source's view offers the materials of the component <paramref name="drawn"/>, one of its stand-ins, is drawn from</summary>
    internal bool SourceOffersMaterialsOf(PrimitiveComponentProxy drawn) => DrawnFrom(drawn) is { } component && materialChoices.Contains(component);

    /// <summary>
    /// For its commit, once its export is made (<see cref="ActorProxy.Materialize"/>): its copy of the component <paramref name="drawn"/>, one of its
    /// stand-ins, is drawn from. Null before, and once the commit is abandoned
    /// </summary>
    internal ExportEntry CommittedComponent(PrimitiveComponentProxy drawn) =>
        Materialized && DrawnFrom(drawn) is { } component ? CloneCopies.GetValueOrDefault(component) : null;

    /// <summary>Whether one of its stand-ins is drawn from <paramref name="component"/>, one of its saved actor's</summary>
    internal bool Draws(ExportEntry component) => drawnFrom.ContainsValue(component);

    internal override MeshComponentProxy MeshDrawing(ExportEntry component) =>
        drawnFrom.FirstOrDefault(p => p.Value == component).Key as MeshComponentProxy;

    /// <summary>
    /// Writes its meshes' lighting edits, chosen meshes and chosen materials onto its copies of the components they're drawn from. A reshaped volume's
    /// hulls are written, and a volume whose scale isn't the one it was copied (or last committed) with has its collision cooked again, if it has cooked
    /// collision, as a volume's commit does (<see cref="BrushProxy.CommitChanges"/>)
    /// </summary>
    private protected override void CommitCloneEdits(IReadOnlyDictionary<ExportEntry, ExportEntry> copies)
    {
        ExportEntry CopyOf(ExportEntry component) => copies.GetValueOrDefault(component)
            ?? throw new InvalidOperationException($"{ActorName} has no copy of {component.ObjectName.Instanced}.");
        var copiedIndexes = copies.ToDictionary(p => p.Key.UIndex, p => p.Value.UIndex);
        foreach (var (proxy, component) in drawnFrom)
        {
            if (proxy is MeshComponentProxy { ExistingLighting: { HasChanges: true } lighting }) lighting.Write(CopyOf(component), copiedIndexes);
            if (proxy is StaticMeshComponentProxy { ChosenMesh: { } mesh }) StaticMeshChange.Write(CopyOf(component), mesh);
            if (proxy is MeshComponentProxy { ChosenMaterials: { } materials }) MeshMaterialChange.WriteMaterials(CopyOf(component), materials);
        }
        // A reshaped volume's hulls are written as a committed volume's are, and cooked if it collides with rigid bodies or had cooked data; a rescaled
        // one's cooked again if it has cooked data
        var cache = Editor.RenderContext.PackageCache;
        foreach (var (proxy, component) in drawnFrom)
        {
            if (proxy is not BrushComponentProxy brush) continue;
            var copy = CopyOf(component);
            bool cook = brush.IsShapeDirty ? BrushProxy.WriteShape(copy, brush.Shape, cache) : IsScaleDirty && BrushProxy.HasCookedCollision(copy);
            if (cook) BrushProxy.CookCollision(copy, cache);
        }
    }
}
