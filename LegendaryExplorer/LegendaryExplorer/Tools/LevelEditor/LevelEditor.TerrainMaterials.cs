using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LegendaryExplorer.Lightmaps.Game;
using LegendaryExplorer.Tools.AssetDatabase;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorer.Tools.MaterialEditor;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// Terrains drawn with their layers' materials as the level draws them: a terrain's sections draw with its own cached materials (FTerrainMaterialResource),
/// compiled from its layers' base materials, so when what the level draws in a base material's place changes (its uncommitted materials, or the material
/// editor's preview: <see cref="MeshRenderContext.MaterialSubstitutes"/>), the resources of the masks using it are compiled for that, in the background,
/// and drawn instead (<see cref="MeshRenderContext.TerrainSubstitutes"/>). So are those that a terrain's uncommitted shading settings change (the Terrain
/// tab's: <see cref="TerrainProxy.Shading"/>). A commit of either compiles the terrains' resources whole, first, and installs them with it
/// (<see cref="TerrainMaterialBuild"/>)
/// </summary>
public partial class LevelEditor
{
    //each terrain's preview: what it was compiled from (TerrainMaterialBuildInputs.Skip's key) and the build it's drawn from. Its terrains are those of the
    //open files: a refresh drops the others
    private readonly Dictionary<ExportEntry, (IReadOnlyList<object> Key, TerrainSubstitute Substitute, TerrainMaterialBuild Build)> terrainPreviews = [];
    //the terrains whose previews are compiling, with what each is compiled from: each is drawn again once it's done. One compiles at a time
    private readonly Dictionary<ExportEntry, TerrainPreviewCompile> terrainCompiles = [];
    private readonly SemaphoreSlim terrainCompileTurn = new(1);
    //what the status bar was last told of a terrain whose preview can't be compiled
    private string terrainProblemShown;
    //where the files levels import from are opened for terrain builds, which are staged here, one at a time
    private PackageCache terrainBuildFiles;
    //the metadata of the textures terrain builds import from other files, kept between them
    private readonly ImportedTextureCache terrainImportedTextures = new();

    /// <summary>The selected terrain's shading settings, or null</summary>
    public EditableTerrain SelectedTerrain => (selectedActor as TerrainProxy)?.Shading;
    public bool IsTerrainSelected => SelectedTerrain is not null;

    //a compile of the previews after terrains' shading settings changed, waiting for them to stop changing (a number being dragged)
    private DispatcherTimer terrainPreviewDelay;
    //the terrains whose shading settings changed since the last refresh, which it draws again, once their previews are compiled if they need them
    private readonly HashSet<ExportEntry> terrainsToRedraw = [];

    private sealed class TerrainPreviewCompile(IReadOnlyList<object> key)
    {
        public IReadOnlyList<object> Key { get; } = key;
        public CancellationTokenSource Cancellation { get; } = new();
    }

    bool IActorEditorContext.IsTerrainPreviewCompiling(ExportEntry terrain) => terrainCompiles.ContainsKey(terrain);

    void IActorEditorContext.OnTerrainShadingEdited(TerrainProxy terrain, TerrainShadingSettings before, TerrainShadingSettings after, string property)
    {
        if (property is not null && !_isApplyingUndoRedo) UndoHistory.Push(new TerrainShadingAction(terrain, before, after, property));
        // It, and its file's terrains that use the terrain materials that changed, are drawn again with what their layers' materials are drawn as now, by
        // the refresh below: once it has compiled what they need (drawn now, they'd look as they did). (Those that use a layer setup that changed were
        // weighted again, which draws them again too)
        if (terrain.OwningFile is { } file)
        {
            var changed = after.TerrainMaterialsChangedFrom(before).ToHashSet();
            terrainsToRedraw.UnionWith(TerrainsOf(file).Where(t => t == terrain || t.Layers.Materials.Any(m => changed.Contains(m.TerrainMaterial))).Select(t => t.Export));
        }
        QueueTerrainRefresh();
    }

    void IActorEditorContext.OnTerrainWeightsEdited(TerrainProxy terrain)
    {
        // (drawn again by the refresh, with its sections' masks: once the resources of those it has none for are compiled)
        if (terrain.Export is not null) terrainsToRedraw.Add(terrain.Export);
        QueueTerrainRefresh();
    }

    //refreshes the terrains' previews once their edits stop for a moment
    private void QueueTerrainRefresh()
    {
        terrainPreviewDelay ??= new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) =>
        {
            // (not while the editor is busy, as a commit is while its terrain shaders compile: the timer runs on, and refreshes once it's done)
            if (_busyCount > 0) return;
            terrainPreviewDelay.Stop();
            RefreshTerrainSubstitutes();
        }, Dispatcher);
        terrainPreviewDelay.Stop();
        terrainPreviewDelay.Start();
    }

    //draws terrains' sections again (as a change to them would), reading what they're drawn with now
    private void RedrawTerrains(IEnumerable<ExportEntry> terrains)
    {
        foreach (var terrain in terrains.Where(t => OpenFiles.Any(f => f.Package == t.FileRef)).ToList())
            QueuePreviewUpdate(terrain.FileRef, [.. terrain.GetChildren<ExportEntry>().Where(c => c.ClassName == "TerrainComponent")
                .Select(c => new PackageUpdate(PackageChange.ExportData, c.UIndex))]);
    }

    //the uncommitted edits file's terrains are built with: their shading settings' terrain values, terrain materials and layer setups, and their painted
    //(or weighted again) weights' masks
    private TerrainMaterialBuild.TerrainMaterialBuildInputs WithShadingDrafts(OpenLevelFile file, TerrainMaterialBuild.TerrainMaterialBuildInputs inputs)
    {
        var terrains = TerrainsOf(file).ToDictionary(t => t.Export);
        return inputs with
        {
            ImportedTextures = terrainImportedTextures,
            TerrainProperties = terrain => terrains.GetValueOrDefault(terrain)?.DraftProperties(),
            // (as its terrains are drawn with them)
            TerrainMaterials = terrainMaterial => TerrainProxy.TerrainMaterialDraftIn(file.Actors.OfType<TerrainProxy>(), terrainMaterial),
            LayerSetups = layerSetup => TerrainProxy.LayerSetupDraftIn(file.Actors.OfType<TerrainProxy>(), layerSetup),
            LayerSetupEntry = (terrain, reference) => terrains.GetValueOrDefault(terrain)?.LayerSetupEntry(reference),
            SectionMasks = terrain => terrains.GetValueOrDefault(terrain)?.DraftedSectionMasks(),
            // (as its sections are drawn from them: not its whole binary read again at each refresh)
            CachedMaterials = terrain => terrains.GetValueOrDefault(terrain)?.HeightField?.Binary.CachedTerrainMaterials
        };
    }

    internal void TerrainLayerMaterial_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TerrainMaterialRow layer } element || SelectedTerrain is not { } terrain) return;
        if (layer.EditRefusal is { } refusal)
        {
            MessageBox.Show(Window.GetWindow(element) ?? this, refusal, "Terrain material");
            return;
        }
        UsePick(new AssetPickRequest($"{layer.TerrainMaterial.ObjectName.Instanced}'s Material", terrain.Package, AssetKind.Material)
        {
            Problem = (entry, cache) => EffectiveLightingProperties.Resolve(entry, cache) is { } material && material.IsA("DecalMaterial")
                ? $"{material.ObjectName.Instanced} is a decal material, which terrain can't be drawn with." : null
        }, material =>
        {
            if (layer.SetMaterial(material) is { } problem) MessageBox.Show(Window.GetWindow(element) ?? this, problem, "Terrain material");
        });
    }

    //a terrain material's Edit, New material and New instance buttons (by Tag)
    internal void TerrainLayerMaterialTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TerrainMaterialRow layer, Tag: string tool } button || selectedActor is not TerrainProxy terrain) return;
        if (layer.EditRefusal is { } refusal)
        {
            MessageBox.Show(Window.GetWindow(button) ?? this, refusal, "Terrain material");
            return;
        }
        UseMaterialTool(new MaterialTarget(terrain, layer.Material, $"{layer.TerrainMaterial.ObjectName.Instanced}'s Material", "Material", [], material =>
        {
            if (layer.SetMaterial(material) is { } problem) MessageBox.Show(Window.GetWindow(button) ?? this, problem, "Terrain material");
        }), tool);
    }

    /// <summary>
    /// The Paint tab's layer buttons (by Tag): they edit the selected layer, or a row's (its hide button), or add one with the setup a menu item is of
    /// (or a new one)
    /// </summary>
    internal void TerrainLayerEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string edit } element || selectedActor is not TerrainProxy { Shading: { } shading } terrain) return;
        int selected = shading.PaintLayer, layer = element.DataContext is TerrainLayerItem item ? item.Index : selected, count = shading.LayerCount;
        var choice = element.DataContext as TerrainLayerSetupChoice;
        IEntry setup = choice?.Setup;
        var owner = Window.GetWindow(element) ?? this;
        string refusal = TerrainLayerEditRefusal(terrain)
                         ?? edit switch
                         {
                             "Add" => choice is null ? "Choose a layer setup to add a layer with." : null,
                             "Up" => layer >= count - 1 ? "It's the top layer already." : null,
                             "Down" => layer <= 0 ? "It's the bottom layer already." : null,
                             _ => count == 0 ? $"{terrain.DisplayText} has no layers." : null
                         };
        if (refusal is not null)
        {
            MessageBox.Show(owner, refusal, "Terrain layers");
            return;
        }
        try
        {
            if (edit == "Add" && choice.IsNew && (setup = AskNewLayerSetup(owner, terrain, shading)) is null) return;
            UndoHistory.Push(edit switch
            {
                "Add" => terrain.AddLayer(setup),
                "Up" => terrain.MoveLayer(layer, layer + 1),
                "Down" => terrain.MoveLayer(layer, layer - 1),
                "Hide" => terrain.SetLayerHidden(layer, !terrain.IsLayerHidden(layer)),
                "Remove" => terrain.RemoveLayer(layer),
                _ => throw new ArgumentException($"{edit} isn't a layer edit.", nameof(sender))
            });
            // (still the layer it edited, where it is now; hiding another keeps the selected one)
            shading.PaintLayer = edit switch { "Add" => count, "Up" => layer + 1, "Down" => layer - 1, "Remove" => Math.Clamp(layer, 0, Math.Max(0, count - 2)), _ => selected };
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            MessageBox.Show(owner, $"{terrain.DisplayText}'s layers couldn't be edited: {error.Message}", "Terrain layers");
        }
    }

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
    /// Compiles, in the background, the previews of the terrains whose layers are drawn as something else now (or no longer are), and once each is
    /// compiled, draws it. A terrain whose preview, or the one compiling for it, is of what its layers are drawn as now keeps it; one whose layers are
    /// drawn as they're committed is drawn with its own resources. One that can't be compiled is drawn as it was, and the status bar says why
    /// </summary>
    private void RefreshTerrainSubstitutes()
    {
        if (PreviewClosed) return;
        var drawn = new HashSet<ExportEntry>();
        var redraw = new List<ExportEntry>();
        bool previewsChanged = false;
        string problem = null;
        foreach (var file in OpenFiles.Where(f => f.Package.Game.IsLEGame()))
        {
            var level = file.Package;
            var drafts = WithShadingDrafts(file, new() { Substitute = TerrainLayerSubstitute(level) });
            foreach (var terrain in TerrainsOf(file))
            {
                var export = terrain.Export;
                drawn.Add(export);
                // (what it's compiled from: the same as the compile's, or else the preview's, keeps that)
                bool compiling = false, previewed = false;
                IReadOnlyList<object> key = null;
                TerrainMaterialBuild build;
                try
                {
                    // (those of its sections drawn with game shaders, or that will be once there's a resource for their masks)
                    var lightMapTypes = terrain.Components.OfType<TerrainComponentProxy>().Where(c => c.CanHaveGameShading).Select(c => c.LightMapType).Distinct().ToList();
                    build = TerrainMaterialBuild.Stage(level, [export], TerrainMaterialBuildScope.LevelPreview, drafts with
                    {
                        LightMapTypes = lightMapTypes.Count == 0 ? null : lightMapTypes,
                        // (called once, as it's one terrain with something to rebuild: what it's built from is kept for its preview)
                        Skip = (_, inputs) =>
                        {
                            key = inputs;
                            compiling = terrainCompiles.TryGetValue(export, out var compile) && compile.Key.SequenceEqual(inputs);
                            previewed = !compiling && terrainPreviews.TryGetValue(export, out var preview) && preview.Key.SequenceEqual(inputs);
                            return compiling || previewed;
                        }
                    }, terrainBuildFiles ??= new PackageCache());
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    // (drawn as it was, with the preview it has)
                    problem ??= $"{terrain.DisplayText} can't be drawn with its layers' changed materials: {error.Message}";
                    Debug.WriteLine(error);
                    if (StopTerrainCompile(export)) redraw.Add(export);
                    continue;
                }
                if (compiling)
                {
                    build.Dispose();
                    continue;
                }
                // (a compile stopped here is drawn again by what replaces it, or now)
                bool stopped = StopTerrainCompile(export);
                if (!build.IsEmpty)
                {
                    CompileTerrainPreview(export, key, build);
                    continue;
                }
                build.Dispose();
                // Nothing of its layers is drawn as something else: it's drawn with its own resources
                if (!previewed && terrainPreviews.Remove(export, out var old))
                {
                    retiredMaterialPackages.Add((old.Build.Package, export.FileRef, old.Build));
                    previewsChanged = true;
                    redraw.Add(export);
                }
                else if (stopped) redraw.Add(export);
            }
        }
        // (and those of terrains no longer drawn)
        foreach (var terrain in terrainCompiles.Keys.Where(t => !drawn.Contains(t)).ToList()) StopTerrainCompile(terrain);
        foreach (var terrain in terrainPreviews.Keys.Where(t => !drawn.Contains(t)).ToList())
        {
            // (let go of at the next preview refresh, which the redraw starts. Not Retire: that refreshes the substitutes, and so this, again)
            terrainPreviews.Remove(terrain, out var old);
            retiredMaterialPackages.Add((old.Build.Package, terrain.FileRef, old.Build));
            previewsChanged = true;
        }
        if (previewsChanged) RenderContext.TerrainSubstitutes = terrainPreviews.ToDictionary(p => p.Key, p => p.Value.Substitute);
        // Those edited since are drawn again now, unless a compile draws them once it's done
        redraw.AddRange(terrainsToRedraw.Where(t => drawn.Contains(t) && !terrainCompiles.ContainsKey(t)));
        terrainsToRedraw.Clear();
        RedrawTerrains(redraw.Distinct());
        // (once none fails, what it said of the last that did is cleared)
        if (problem is not null) StatusBar_LeftMostText.Text = terrainProblemShown = problem;
        else if (terrainProblemShown is not null && StatusBar_LeftMostText.Text == terrainProblemShown) StatusBar_LeftMostText.Text = terrainProblemShown = null;
    }

    //compiles terrain's preview from build, in the background, after those before it; once it's done, it's drawn with it, unless it was stopped
    private async void CompileTerrainPreview(ExportEntry terrain, IReadOnlyList<object> key, TerrainMaterialBuild build)
    {
        var compile = terrainCompiles[terrain] = new TerrainPreviewCompile(key);
        var token = compile.Cancellation.Token;
        bool hasTurn = false;
        try
        {
            await terrainCompileTurn.WaitAsync(token);
            hasTurn = true;
            await Task.Run(() => build.CompileAsync(null, token), token);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            build.Dispose();
            // (one stopped is drawn again by what stopped it)
            if (terrainCompiles.GetValueOrDefault(terrain) != compile) return;
            terrainCompiles.Remove(terrain);
            if (PreviewClosed) return;
            StatusBar_LeftMostText.Text = terrainProblemShown = $"{terrain.ObjectName.Instanced} can't be drawn with its layers' changed materials: {error.Message}";
            Debug.WriteLine(error);
            RedrawTerrains([terrain]);
            return;
        }
        finally
        {
            if (hasTurn) terrainCompileTurn.Release();
            compile.Cancellation.Dispose();
        }
        // (closing the window or its files stops every compile first)
        if (terrainCompiles.GetValueOrDefault(terrain) != compile)
        {
            build.Dispose();
            return;
        }
        terrainCompiles.Remove(terrain);
        // (an async void's exception would end LEX: one drawing it is said as a compile's is)
        try
        {
            var substitute = new TerrainSubstitute(build.Package, build.Preview[terrain]);
            // (let go of at the next preview refresh, which the redraw starts. Not Retire: that refreshes the substitutes, and so this, again)
            if (terrainPreviews.Remove(terrain, out var old)) retiredMaterialPackages.Add((old.Build.Package, terrain.FileRef, old.Build));
            terrainPreviews[terrain] = (key, substitute, build);
            RenderContext.TerrainSubstitutes = terrainPreviews.ToDictionary(p => p.Key, p => p.Value.Substitute);
            RedrawTerrains([terrain]);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (terrainPreviews.GetValueOrDefault(terrain).Build != build) build.Dispose();
            StatusBar_LeftMostText.Text = terrainProblemShown = $"{terrain.ObjectName.Instanced} can't be drawn with its layers' changed materials: {error.Message}";
            Debug.WriteLine(error);
        }
    }

    //stops the compile of terrain's preview, if it has one, which the caller draws again (it was waiting for it): returns whether it had
    private bool StopTerrainCompile(ExportEntry terrain)
    {
        if (!terrainCompiles.Remove(terrain, out var compile)) return false;
        compile.Cancellation.Cancel();
        return true;
    }

    /// <summary>
    /// Before a commit of <paramref name="files"/>: the resources of their terrains that the commit changes what they're compiled from (their uncommitted
    /// materials' replacements and swaps, and their terrains' shading settings), and those their painting needs, compiled whole, showing progress, for the commit to install
    /// (<see cref="ActorCommit.Commit"/>). Null if it was cancelled or failed, which the user is told
    /// </summary>
    private List<TerrainMaterialBuild> CompileTerrainsForCommit(IEnumerable<OpenLevelFile> files)
    {
        var builds = new List<TerrainMaterialBuild>();
        bool done = false;
        try
        {
            foreach (var file in files.Where(f => !f.IsCapture && f.Package.Game.IsLEGame()))
            {
                // (a terrain whose filters read heights has other weights where it's moved to)
                foreach (var terrain in TerrainsOf(file))
                {
                    try { terrain.RefreshWeightsForTransform(); }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        MessageBox.Show(this, $"Nothing was committed: {terrain.DisplayText}'s weights couldn't be made where it's moved to: {error.Message}", "Commit Changes");
                        return null;
                    }
                }
                if (file.Materials is not { HasChanges: true } && !TerrainsOf(file).Any(t => t.HasShadingChanges || t.HasWeightChanges)) continue;
                var terrains = TerrainsOf(file).Select(t => t.Export).ToList();
                if (terrains.Count == 0) continue;
                var build = TerrainMaterialBuild.Stage(file.Package, terrains, TerrainMaterialBuildScope.Full,
                    WithShadingDrafts(file, new() { Substitute = TerrainLayerSubstitute(file.Package) }), terrainBuildFiles ??= new PackageCache());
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
        terrainPreviewDelay?.Stop();
        foreach (var terrain in terrainCompiles.Keys.ToList()) StopTerrainCompile(terrain);
        terrainsToRedraw.Clear();
        foreach (var (terrain, preview) in terrainPreviews) retiredMaterialPackages.Add((preview.Build.Package, terrain.FileRef, preview.Build));
        terrainPreviews.Clear();
        RenderContext.TerrainSubstitutes = new Dictionary<ExportEntry, TerrainSubstitute>();
    }

    //once the window has closed
    private void ReleaseTerrainBuilds()
    {
        terrainPreviewDelay?.Stop();
        foreach (var terrain in terrainCompiles.Keys.ToList()) StopTerrainCompile(terrain);
        foreach (var (_, _, build) in terrainPreviews.Values) build.Dispose();
        terrainPreviews.Clear();
        terrainBuildFiles?.Dispose();
        terrainBuildFiles = null;
    }
}
