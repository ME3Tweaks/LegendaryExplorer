using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorer.Tools.MaterialEditor;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// Terrains drawn with their layers' materials as the level draws them: a terrain's sections draw with its own cached materials (FTerrainMaterialResource),
/// compiled from its layers' base materials, so when what the level draws in a base material's place changes (its uncommitted materials, or the material
/// editor's preview: <see cref="MeshRenderContext.MaterialSubstitutes"/>), the resources of the masks using it are compiled for that, in the background,
/// and drawn instead (<see cref="MeshRenderContext.TerrainSubstitutes"/>). A commit of uncommitted materials compiles the terrains' resources whole, first,
/// and installs them with it (<see cref="TerrainMaterialBuild"/>)
/// </summary>
public partial class LevelEditor
{
    //each terrain's preview: what it was compiled from (TerrainMaterialBuildInputs.Skip's key) and the build it's drawn from
    private readonly Dictionary<ExportEntry, (IReadOnlyList<object> Key, TerrainSubstitute Substitute, TerrainMaterialBuild Build)> terrainPreviews = [];
    private CancellationTokenSource terrainPreviewCancellation;
    private int terrainPreviewRequest;
    //where the files levels import from are opened for terrain builds, which are staged here, one at a time
    private PackageCache terrainBuildFiles;

    //what the level draws in a material reference's place (null for itself): as SubstituteMaterial reads it, for TerrainMaterialBuildInputs.Substitute
    private Func<IEntry, ExportEntry, ExportEntry> TerrainLayerSubstitute(IMEPackage level) => (reference, child) =>
    {
        var material = reference as ExportEntry ?? EntryImporter.ResolveImport((ImportEntry)reference, RenderContext.PackageCache);
        if (material is null) return null;
        var drawn = RenderContext.SubstituteMaterial(material, level, child);
        return drawn == material ? null : drawn;
    };

    //the terrains of file that are drawn, and kept by a commit
    private static List<TerrainProxy> TerrainsOf(OpenLevelFile file) =>
        file.Actors.OfType<TerrainProxy>().Where(t => t.Export is not null && t.PendingDeletion is null && t.Layers is not null).ToList();

    /// <summary>
    /// Compiles, in the background, the previews of the terrains whose layers' base materials are drawn as something else now (or no longer are), and once
    /// they're compiled, draws them. A terrain whose layers are drawn as they were keeps its preview. Each call replaces the last's compile
    /// </summary>
    private async void RefreshTerrainSubstitutes()
    {
        if (PreviewClosed) return;
        terrainPreviewCancellation?.Cancel();
        int request = ++terrainPreviewRequest;
        //each terrain's new preview, or null for none; those not here keep theirs
        var changed = new Dictionary<ExportEntry, (IReadOnlyList<object> Key, TerrainMaterialBuild Build)>();
        var cancellation = terrainPreviewCancellation = new CancellationTokenSource();
        try
        {
            foreach (var file in OpenFiles.Where(f => f.Package.Game.IsLEGame()))
            {
                var level = file.Package;
                foreach (var terrain in TerrainsOf(file))
                {
                    IReadOnlyList<object> key = null;
                    var lightMapTypes = terrain.Components.OfType<TerrainComponentProxy>().Where(c => c.GameMaterial is not null).Select(c => c.LightMapType).Distinct().ToList();
                    var build = TerrainMaterialBuild.Stage(level, [terrain.Export], TerrainMaterialBuildScope.LevelPreview, new()
                    {
                        Substitute = TerrainLayerSubstitute(level),
                        LightMapTypes = lightMapTypes.Count == 0 ? null : lightMapTypes,
                        // (one whose layers are drawn as they were for its preview keeps it)
                        Skip = (_, inputs) => (key = inputs) is not null && terrainPreviews.TryGetValue(terrain.Export, out var kept) && kept.Key.SequenceEqual(inputs)
                    }, terrainBuildFiles ??= new PackageCache());
                    if (!build.IsEmpty) changed[terrain.Export] = (key, build);
                    else
                    {
                        build.Dispose();
                        // (not skipped: none of its layers is drawn as something else)
                        if (!(key is not null && terrainPreviews.TryGetValue(terrain.Export, out var kept) && kept.Key.SequenceEqual(key)) && terrainPreviews.ContainsKey(terrain.Export))
                            changed[terrain.Export] = (null, null);
                    }
                }
            }
            // (and those of terrains no longer drawn)
            foreach (var terrain in terrainPreviews.Keys.Where(t => !OpenFiles.Any(f => TerrainsOf(f).Any(p => p.Export == t)))) changed.TryAdd(terrain, (null, null));
            if (changed.Count == 0) return;
            var builds = changed.Values.Select(c => c.Build).OfType<TerrainMaterialBuild>().ToList();
            if (builds.Count > 0)
                await Task.Run(async () =>
                {
                    foreach (var build in builds) await build.CompileAsync(null, cancellation.Token);
                }, cancellation.Token);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            foreach (var (_, build) in changed.Values) build?.Dispose();
            if (error is OperationCanceledException || request != terrainPreviewRequest || PreviewClosed) return;
            // (they're drawn as they were)
            StatusBar_LeftMostText.Text = $"A terrain can't be drawn with its layers' changed materials: {error.Message}";
            Debug.WriteLine(error);
            return;
        }
        finally
        {
            if (terrainPreviewCancellation == cancellation) terrainPreviewCancellation = null;
            cancellation.Dispose();
        }
        if (request != terrainPreviewRequest || PreviewClosed)
        {
            foreach (var (_, build) in changed.Values) build?.Dispose();
            return;
        }
        foreach (var (terrain, (key, build)) in changed)
        {
            // (let go of at the next preview refresh, which the update below starts. Not Retire: that refreshes the substitutes, and so this, again)
            if (terrainPreviews.Remove(terrain, out var old)) retiredMaterialPackages.Add((old.Build.Package, terrain.FileRef, old.Build));
            if (build is not null) terrainPreviews[terrain] = (key, new TerrainSubstitute(build.Package, build.Preview[terrain]), build);
        }
        RenderContext.TerrainSubstitutes = terrainPreviews.ToDictionary(p => p.Key, p => p.Value.Substitute);
        // Its sections are made again (as a change to them would make them), reading it
        foreach (var terrain in changed.Keys.Where(t => OpenFiles.Any(f => f.Package == t.FileRef)))
            QueuePreviewUpdate(terrain.FileRef, [.. terrain.GetChildren<ExportEntry>().Where(c => c.ClassName == "TerrainComponent")
                .Select(c => new PackageUpdate(PackageChange.ExportData, c.UIndex))]);
    }

    /// <summary>
    /// Before a commit of <paramref name="files"/>: the resources of their terrains whose layers' materials the commit changes (their uncommitted
    /// materials' replacements and swaps), compiled whole, showing progress, for the commit to install (<see cref="ActorCommit.Commit"/>). Null if it was
    /// cancelled or failed, which the user is told
    /// </summary>
    private List<TerrainMaterialBuild> CompileTerrainsForCommit(IEnumerable<OpenLevelFile> files)
    {
        var builds = new List<TerrainMaterialBuild>();
        bool done = false;
        try
        {
            foreach (var file in files.Where(f => f.Materials is { HasChanges: true } && !f.IsCapture && f.Package.Game.IsLEGame()))
            {
                var terrains = TerrainsOf(file).Select(t => t.Export).ToList();
                if (terrains.Count == 0) continue;
                var build = TerrainMaterialBuild.Stage(file.Package, terrains, TerrainMaterialBuildScope.Full,
                    new() { Substitute = TerrainLayerSubstitute(file.Package) }, terrainBuildFiles ??= new PackageCache());
                if (build.IsEmpty) build.Dispose();
                else builds.Add(build);
            }
            if (builds.Count > 0)
            {
                SetBusy("Compiling terrain shaders...");
                try
                {
                    if (!ShaderBuildDialog.Run(this, "Commit Changes: terrain shaders", (progress, token) => Task.Run(async () =>
                        {
                            foreach (var build in builds) await build.CompileAsync(progress, token);
                        }, token)))
                    {
                        MessageBox.Show(this, "Nothing was committed: compiling the terrain shaders the changed materials need was cancelled.", "Commit Changes");
                        return null;
                    }
                }
                finally
                {
                    EndBusy();
                }
            }
            done = true;
            return builds;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            MessageBox.Show(this, $"Nothing was committed: the terrain shaders the changed materials need couldn't be compiled: {error.Message}", "Commit Changes");
            return null;
        }
        finally
        {
            if (!done) foreach (var build in builds) build.Dispose();
        }
    }

    //once every file has closed: what they were drawn from is let go of as replaced materials are
    private void DropTerrainPreviews()
    {
        terrainPreviewCancellation?.Cancel();
        terrainPreviewRequest++;
        foreach (var (terrain, preview) in terrainPreviews) retiredMaterialPackages.Add((preview.Build.Package, terrain.FileRef, preview.Build));
        terrainPreviews.Clear();
        RenderContext.TerrainSubstitutes = new Dictionary<ExportEntry, TerrainSubstitute>();
    }

    //once the window has closed
    private void ReleaseTerrainBuilds()
    {
        terrainPreviewCancellation?.Cancel();
        foreach (var (_, _, build) in terrainPreviews.Values) build.Dispose();
        terrainPreviews.Clear();
        terrainBuildFiles?.Dispose();
        terrainBuildFiles = null;
    }
}
