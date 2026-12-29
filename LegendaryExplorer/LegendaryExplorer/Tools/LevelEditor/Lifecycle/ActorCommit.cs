using System;
using System.Collections.Generic;
using System.Linq;
using LegendaryExplorer.Lightmaps.Game;
using LegendaryExplorer.Tools.MaterialEditor;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Shaders;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// Writes level files' pending actor edits (transforms, attachments, spline points, lights, decals, sculpted terrain, mesh lighting and chosen meshes) inside one <see cref="PackageEditScope"/>,
/// then accepts them. Either every write lands and the actors become clean, or the packages are restored exactly and every actor keeps its pending edits.
/// Writers change only the packages (and what <see cref="ActorProxy.AbandonCommit"/> puts back); views take on what was written in <see cref="ActorProxy.MarkClean"/>.
/// Their uncommitted materials (<see cref="MaterialWorkspace"/>) are copied in with them.
/// What it adds, changes or deletes that a bake reads (<see cref="BakeInputs"/>) is marked as changed since the last bake (<see cref="StaticLightingChanges"/>)
/// </summary>
public static class ActorCommit
{
    /// <param name="files">The files whose dirty actors are written, in the order their packages join the scope</param>
    /// <param name="beforeActors">Package writes made in the same scope before the actors' (a decal migration), rolled back with them on failure</param>
    /// <param name="skipped">Actors neither written nor accepted (decals the migration moved to another package)</param>
    /// <param name="sources">The cache other files' assets are copied from (<see cref="AssetPorting.CopyIn"/>), shared with the migration; by default the commit's own</param>
    /// <param name="alsoSnapshot">Packages other than the copies' sources whose assets are copied from them as they are in memory (<see cref="ActorCloning.SourceSnapshots"/>)</param>
    /// <param name="terrainBuilds">
    /// The resources of the files' terrains that their uncommitted materials or their terrains' shading settings change, compiled for them before the commit
    /// began, which it installs (the game drops a terrain resource whose MaterialIds aren't its layers' base materials')
    /// </param>
    internal static void Commit(IReadOnlyList<OpenLevelFile> files, Action beforeActors = null, IReadOnlySet<ActorProxy> skipped = null, PackageCache sources = null,
        IEnumerable<IMEPackage> alsoSnapshot = null, IReadOnlyList<TerrainMaterialBuild> terrainBuilds = null)
    {
        using var ownSources = sources is null ? new PackageCache() : null;
        sources ??= ownSources;
        //(released once the commit is done)
        using var snapshots = new ActorCloning.SourceSnapshots(files.SelectMany(f => f.PendingCreations).Where(a => skipped?.Contains(a) != true), sources, alsoSnapshot);
        var deletions = files.SelectMany(f => f.PendingDeletions).ToArray();
        var deleted = deletions.SelectMany(d => d.Entries).ToHashSet<IEntry>();
        // Each file's own: a UIndex means nothing in another package. Taken now, since trashing can change them
        var deletedIndexes = deleted.GroupBy(e => e.FileRef).ToDictionary(g => g.Key, g => g.Select(e => e.UIndex).ToHashSet());
        var written = new List<(OpenLevelFile File, ActorProxy Actor)>();
        var created = new HashSet<ActorProxy>();
        Action useChosenAssets = null;
        var acceptAttachments = new List<Action>();
        using (var scope = PackageEditScope.Begin(files.Select(f => f.Package)))
        {
            try
            {
                // First, since it checks that nothing has changed the packages since it was prepared. A moved decal's material from another file is
                // copied into its new package there
                beforeActors?.Invoke();
                // The files' uncommitted materials, before any actor's reference to one is copied in (it then finds it in the level at its path)
                var materials = files.Where(f => f.Materials is { HasChanges: true }).Select(f => (File: f, Commit: f.Materials.BeginCommit(sources))).ToList();
                var committing = files.SelectMany(f => f.PendingCreations.Concat(f.Actors.Where(a => a.IsDirty))).Where(a => skipped?.Contains(a) != true).Distinct().ToList();
                // Chosen materials the game wouldn't draw aren't written: what decides that can change after they're chosen
                foreach (var actor in committing)
                {
                    if (actor.Components.OfType<MeshComponentProxy>().Select(m => m.ChosenMaterialProblem).FirstOrDefault(p => p is not null) is { } problem)
                        throw new InvalidOperationException($"{actor.ActorName}'s chosen materials: {problem}");
                }
                // Other files' assets are copied in before anything refers to them: those of a pasted copy's source's file from its snapshot, as the copy is
                useChosenAssets = AssetPorting.CopyIn(committing, sources, snapshots.OfFile);
                // What a bake reads that this commit adds, changes or deletes, judged before anything is written (an edit can make one stop contributing).
                // Temporary clipboard capture packages are never baked, saved, or loaded in-game, so skip bake/collision/streaming work for them.
                var unbaked = files.Where(f => !f.IsCapture).SelectMany(f => f.PendingCreations.Concat(f.Actors.Where(a => a.HasChangesBesidesUpgrade)))
                    .Where(a => skipped?.Contains(a) != true).Distinct().Where(a => BakeInputs.MayRead(a, a.Editor?.PackageCache)).ToList();
                var unbakedLevels = files.Where(f => !f.IsCapture && f.PendingDeletions.Any(d => BakeInputs.MayRead(d.Actor, d.Actor.Editor?.PackageCache)))
                    .Select(f => f.LevelExport).ToList();
                // Where the meshes this commit changes or deletes are drawn now, for the levels' texture streaming, before anything is written
                var streaming = files.Where(f => f.LevelExport is not null && !f.IsCapture).ToDictionary(f => f, f => TextureStreamingUpdate.Begin(f.LevelExport,
                    committing.Where(a => a.Export?.FileRef == f.Package).SelectMany(a => OwnComponents(a.Export))
                        .Concat(f.PendingDeletions.SelectMany(d => d.Entries)), CacheOf(f, sources)));
                // Allocate every draft across the batch before writing any references, regardless of proxy family.
                foreach (var file in files)
                {
                    var drafts = file.PendingCreations.Where(a => skipped?.Contains(a) != true).ToArray();
                    if (drafts.Length == 0) continue;
                    var level = file.LevelExport.GetBinaryData<Level>();
                    // Every draft's name first: copies of other files' actors are made after the rest, so none of the rest may take a name one of them has
                    var reservedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var nextIndexByClass = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    var named = new List<(ActorProxy Draft, NameReference Name)>(drafts.Length);
                    foreach (var draft in drafts)
                    {
                        draft.BeginCommit();
                        written.Add((file, draft));
                        created.Add(draft);
                        named.Add((draft, draft.ResolveMaterializeName(file.LevelExport, reservedPaths, nextIndexByClass)));
                    }
                    foreach (var (draft, name) in named.Where(n => !n.Draft.IsCrossFileClone)) draft.Materialize(file.LevelExport, level, name);
                    if (named.Where(n => n.Draft.IsCrossFileClone).ToList() is { Count: > 0 } crossFile)
                        ActorCloning.MaterializeBatchInAnotherFile(crossFile, file.LevelExport, level, snapshots);
                    file.LevelExport.WriteBinary(level);
                }
                foreach (var file in files) Write(file, skipped, written, created);
                foreach (var file in files) CollectionMemberUpgrade.Apply(file);
                // Every actor one could be attached to has an export by now
                foreach (var file in files) acceptAttachments.Add(AttachmentCommit.Write(file, skipped));
                // Cooked collision for the meshes and scales the written actors now have, and where they're drawn for texture streaming, as a save in UE3's
                // editor builds them
                foreach (var file in files.Where(f => f.LevelExport is not null && !f.IsCapture))
                {
                    var components = written.Where(w => w.File == file).Select(w => w.Actor.Export).Where(e => e is not null).Distinct().SelectMany(OwnComponents).ToList();
                    if (components.Count > 0)
                        StaticMeshCollisionCache.AddMissing(file.LevelExport, components.Where(c => c.IsA("StaticMeshComponent")), CacheOf(file, sources));
                    streaming[file].Complete(components);
                }
                // Include references written by other participants in this commit before approving any deletion.
                var deletionPlans = PendingActorDeletion.Revalidate(deletions);
                ActorDeletionPlan.Apply(deletionPlans);
                // Once every reference is written, the materials replaced and swapped are referred to no more
                foreach (var (_, commit) in materials) commit.Finish();
                // Then the terrains drawn with them have resources for what they are now, and the maps those replace are dropped
                if (terrainBuilds is { Count: > 0 })
                {
                    foreach (var build in terrainBuilds) build.Install(build.Level);
                    foreach (var level in terrainBuilds.Select(b => b.Level).Distinct()) ShaderCacheManipulator.CompactSeekFreeShaderCaches(level, localOnly: true);
                }
                // An actor drawn with a material that changed (its own reference to it, or its mesh's, in a slot it doesn't override) bakes differently
                foreach (var (file, commit) in materials) unbaked.AddRange(DrawnWithChanged(file, commit));
                // Until a bake: a deleted actor's light or shadows are still baked into its level, which is marked for it
                foreach (var actor in unbaked) if (actor.Export is { } export) StaticLightingChanges.Mark(export);
                foreach (var level in unbakedLevels) StaticLightingChanges.Mark(level);
                scope.Complete();
            }
            catch
            {
                for (int i = written.Count - 1; i >= 0; i--) written[i].Actor.AbandonCommit();
                useChosenAssets?.Invoke();
                throw;
            }
        }
        foreach (var accept in acceptAttachments) accept();
        foreach (var (_, actor) in written)
        {
            foreach (var mesh in actor.LightingMeshes) mesh.ExistingLighting?.MarkClean();
            if (actor is not DecalActorProxy) actor.MarkClean();
        }
        foreach (var file in files)
        {
            //a receiving file's decals take on the receivers written for them, whether or not they were edited themselves
            foreach (var decal in file.Actors.OfType<DecalActorProxy>().Where(d => skipped?.Contains(d) != true))
            {
                decal.MarkClean();
                decal.ForgetDeleted(deleted);
            }
            if (deletedIndexes.TryGetValue(file.Package, out var indexes))
            {
                foreach (var actor in file.Actors.Where(a => skipped?.Contains(a) != true)) actor.ForgetDeletedAttachments(indexes);
            }
            file.ClearPendingDeletions();
            file.IsDirty = false;
        }
        //after the files have let go of them, so nothing is told about a disposed view
        foreach (var deletion in deletions) deletion.Accept();
    }

    //the actors of file a bake reads that are drawn with what its uncommitted materials changed (MaterialWorkspace.DrawnWith): each whose export, or one
    //of its components, is drawn with one
    private static IEnumerable<ActorProxy> DrawnWithChanged(OpenLevelFile file, MaterialWorkspace.Commit commit)
    {
        var drawn = MaterialWorkspace.DrawnWith(commit.Changed);
        if (drawn.Count == 0) yield break;
        var actors = new Dictionary<IEntry, ActorProxy>();
        foreach (var actor in file.Actors.Where(a => a.Export is not null && a.PendingDeletion is null))
        {
            actors.TryAdd(actor.Export, actor);
            foreach (var component in actor.Components) if (component.Export is { } export) actors.TryAdd(export, actor);
        }
        var found = new HashSet<ActorProxy>();
        foreach (var user in drawn)
            for (IEntry entry = user; entry is not null; entry = entry.Parent)
                if (actors.TryGetValue(entry, out var actor))
                {
                    if (found.Add(actor) && BakeInputs.MayRead(actor, actor.Editor?.PackageCache)) yield return actor;
                    break;
                }
    }

    /// <summary>An actor's export and the components under it (a collection member's export is its component)</summary>
    private static IEnumerable<ExportEntry> OwnComponents(ExportEntry actor) => actor.GetChildren<ExportEntry>().Prepend(actor);

    /// <summary>The cache a file's actors resolve imports and inherited values with: its editor's, or the commit's if none of its actors has one</summary>
    private static PackageCache CacheOf(OpenLevelFile file, PackageCache sources) =>
        file.Actors.Concat(file.PendingCreations).Select(a => a.Editor?.PackageCache).FirstOrDefault(c => c is not null) ?? sources;

    private static void Write(OpenLevelFile file, IReadOnlySet<ActorProxy> skipped, List<(OpenLevelFile, ActorProxy)> written, HashSet<ActorProxy> created)
    {
        Dictionary<int, StaticCollectionActor> collectionActorMap = [];
        // Decals last: one can land on a mesh actor made in this commit, whose component is made by that actor's commit
        foreach (ActorProxy actor in file.Actors.OrderBy(a => a is DecalActorProxy))
        {
            if (!created.Contains(actor))
            {
                if (!actor.IsDirty || skipped?.Contains(actor) == true) continue;
                actor.BeginCommit();
                written.Add((file, actor));
            }
            // A copy's values are its source's, which its export has (ActorCloning.Materialize made it): only its transform is the view's
            if (actor.CloneSource is not null)
            {
                actor.CommitClone();
                actor.WriteStandaloneProperties();
                continue;
            }
            if (actor is CollectionActorComponentProxy cacp)
            {
                bool moved = cacp.IsTransformDirty;
                // A light whose settings alone changed must not rewrite (and so rebuild) its whole collection.
                if (moved)
                {
                    if (!collectionActorMap.TryGetValue(cacp.CollectionActorExport.UIndex, out var collectionActor))
                    {
                        collectionActor = (StaticCollectionActor)ObjectBinary.From(cacp.CollectionActorExport);
                        collectionActorMap.Add(cacp.CollectionActorExport.UIndex, collectionActor);
                    }
                    cacp.CommitChanges(collectionActor);
                }
                if (cacp is ILightProxy collectionLight)
                {
                    collectionLight.Light.Commit(moved ? cacp.LocalToWorld : null);
                }
            }
            else
            {
                // A loft point can be dirty without moving: its spline values, or a connection rebuilt because the next point moved. A terrain, by being sculpted
                // or painted, or by its shading settings. A volume, by being reshaped
                if (created.Contains(actor) || actor.IsTransformDirty || actor is ILightProxy or DecalActorProxy or SplineActorProxy or BrushProxy { IsShapeDirty: true }
                        or TerrainProxy { IsHeightFieldDirty: true } or TerrainProxy { HasShadingChanges: true } or TerrainProxy { HasWeightChanges: true })
                    actor.CommitChanges();
            }
            // After its values, which may be written whole
            actor.WriteStandaloneProperties();
            foreach (var mesh in actor.LightingMeshes) mesh.ExistingLighting?.Write();
            // A chosen mesh is written to its saved component (a draft's new component is made with it, and its materials: MeshActorProxy.CommitChanges)
            // So are chosen materials, after it (the mesh's commit rewrites its properties)
            foreach (var mesh in actor.Components.OfType<MeshComponentProxy>().Where(m => !m.IsStandIn))
            {
                if (mesh is StaticMeshComponentProxy { ChosenMesh: { } chosen }) StaticMeshChange.Write(mesh.Export, chosen);
                if (mesh.ChosenMaterials is not null) MeshMaterialChange.WriteMaterials(mesh.Export, mesh.ChosenMaterials);
            }
        }
        foreach (var collectionActor in collectionActorMap.Values)
        {
            collectionActor.Export.WriteBinary(collectionActor);
        }
    }
}
