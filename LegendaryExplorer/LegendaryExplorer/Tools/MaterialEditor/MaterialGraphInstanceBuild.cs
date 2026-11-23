using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LegendaryExplorer.Tools.LevelEditor;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorer.Tools.MaterialShaderCompilation;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Shaders;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

internal sealed partial class MaterialGraphBuild
{
    //the draft committed to the package: in place of its source, or as its copy
    private ExportEntry WriteInstance(IMEPackage package)
    {
        var source = package.GetUExport(document.SourceIndex);
        if (newName == null) document.ThrowIfSourceChanged(source);
        return MaterialInstanceParameters.Write(source, graph.Root.Properties, newName, graph.Assets);
    }

    //the instance in the mirror, with its parents, its textures and their shaders, given the draft's values: at the copy's path for a copy. With the
    //package's instances that inherit its static parameters, which an edit in place recompiles
    private void StageInstance(IMEPackage destination)
    {
        var source = destination.GetUExport(document.SourceIndex);
        var copy = (ExportEntry)mirror.Bring(source);
        if (newName != null)
        {
            var (path, ownForcedExport) = MaterialInstanceParameters.CopyPath(source, newName);
            var renamed = copy.Clone(newParentUIndex: mirror.ParentFor(path)?.UIndex ?? 0);
            renamed.ObjectName = NameReference.FromInstancedString(path.Split('.')[^1]);
            renamed.SetForcedExportFlag(ownForcedExport);
            Package.AddExport(renamed);
            copy = renamed;
        }
        Material = MaterialInstanceParameters.Write(copy, InMirror(mirror, graph.Root.Properties, graph.Assets), null, null);
        // A base material of the package's own is written from the package, where what its graph references is (a stock graph's references are found
        // by path, and the mirror has only what the cooked material uses). One in a file the package imports from is written when compiling.
        if (LocalBase(source, new LocalExports(destination)) is { } localBase) instanceGraph = WriteInstanceGraph(document.BaseDocument(localBase));

        if (scope != MaterialGraphBuildScope.MaterialAndInstances || newName != null) return;
        BringLocalInstancesOf(destination, source);
    }

    //the material at the root of instance's parents, if they're all its package's (local's)
    private static ExportEntry LocalBase(ExportEntry instance, LocalExports local)
    {
        var visited = new HashSet<int>();
        for (var current = instance; current != null && visited.Add(current.UIndex); current = local.Of(current.GetProperty<ObjectProperty>("Parent")?.Value ?? 0))
            if (!current.IsA("MaterialInstance")) return current.IsA("Material") ? current : null;
        return null;
    }

    /// <summary>
    /// The base graph (<paramref name="baseDocument"/>'s), compiled as a material of its own in the mirror (the instance's parents are never rewritten), at
    /// the top level, which needs nothing of the package. Called on the thread that owns the base's package
    /// </summary>
    private ExportEntry WriteInstanceGraph(MaterialGraphDocument baseDocument)
    {
        if (!baseDocument.GraphAvailable) throw new InvalidOperationException("The parent material's graph is unavailable; static parameters cannot be compiled.");
        return baseDocument.WriteGraphInto(mirror, baseDocument.Snapshot(), null, new NameReference("LEXInstanceGraph_" + Guid.NewGuid().ToString("N")),
            false, out _);
    }

    /// <summary>
    /// A copy of <paramref name="draft"/>, an instance draft's properties, whose textures (the package's, or other files' assets: <paramref name="assets"/>)
    /// are <paramref name="mirror"/>'s, brought in. Called on the package's thread
    /// </summary>
    internal static PropertyCollection InMirror(MirrorPackage mirror, PropertyCollection draft, IReadOnlyDictionary<int, AssetReference> assets)
    {
        var copy = draft.DeepClone();
        foreach (var value in copy.GetProp<ArrayProperty<StructProperty>>("TextureParameterValues")?.ToArray() ?? [])
            AssetPorting.ForEachReference(value.Properties, index => index == 0 ? 0
                : assets.TryGetValue(index, out var asset) ? mirror.Bring(asset).UIndex
                : mirror.Bring(mirror.Level.GetEntry(index) ?? throw new InvalidDataException($"Texture parameter reference {index} is invalid.")).UIndex);
        return copy;
    }

    private async Task CompileInstanceAsync(string shaderDirectory, string destinationFile, ImportedTextureCache importedTextures,
        IProgress<string> progress, CancellationToken token)
    {
        bool preview = scope == MaterialGraphBuildScope.Preview;
        // (the files the package imports from: its parents there are imported, as the package imports them)
        var parents = mirror.Loaded;
        var chain = InstanceChain(Material, parents);
        var baseMaterial = chain[^1];
        // (one in a file the package imports from, which only this build's thread reads: StageInstance)
        ExportEntry compileMaterial = instanceGraph;
        if (compileMaterial == null)
        {
            using var baseDocument = new MaterialGraphDocument(baseMaterial);
            compileMaterial = WriteInstanceGraph(baseDocument);
        }

        var snapshot = LE3ShaderSourceSnapshot.FromDirectory(shaderDirectory, 1252);
        using var assets = new CompilationAssets(Package, destinationFile, importedTextures);
        var compiler = new MaterialShaderCompilationService(new() { Enabled = true });
        await Compile(Material, chain, graph.InstanceStatics);

        // Descendants that share this instance's resource pick it up automatically. Those with
        // their own static permutation need recompilation with the updated inherited values.
        var inMirror = new LocalExports(Package);
        foreach (var child in instanceCopies)
        {
            if (GetLocalParentChain(child, Material, inMirror) == null)
                throw new InvalidDataException($"{child.InstancedFullPath} isn't a descendant of the instance in its copy.");
            await Compile(child, InstanceChain(child, parents), null);
        }
        token.ThrowIfCancellationRequested();
        Install(Package);

        async Task Compile(ExportEntry instance, List<ExportEntry> instanceChain, PropertyCollection overrides)
        {
            token.ThrowIfCancellationRequested();
            var binary = MaterialInstanceParameters.StaticPermutation(instance) ?? MaterialInstance.Create();
            var context = instanceChain.FirstOrDefault(e => e.IsA("MaterialInstance") &&
                e.GetProperty<BoolProperty>("bHasStaticPermutationResource")?.Value == true)
                ?.GetBinaryData<MaterialInstance>()?.SM3StaticPermutationResource ?? baseMaterial.GetBinaryData<Material>()?.SM3MaterialResource;
            var effective = MaterialInstanceParameters.Read(instance, instance.GetProperties(), parents, overrides);
            // A new key avoids overwriting a shader map still used by another instance.
            var key = MaterialInstanceParameters.StaticKey(effective, Guid.NewGuid(), binary.SM3StaticParameterSet);
            key.NormalParameters = instanceChain.Where(e => e.IsA("MaterialInstance"))
                .SelectMany(e => MaterialInstanceParameters.StaticPermutation(e)?.SM3StaticParameterSet.NormalParameters ?? [])
                .DistinctBy(p => p.ParameterName).ToArray();
            Guid id = Guid.NewGuid();
            string label = $"Compiling {instance.ObjectName.Instanced}";
            progress?.Report(label + "…");
            var result = await compiler.CompileMaterialAsync(new()
            {
                Material = compileMaterial,
                Resource = context ?? MaterialResource.Create(),
                ResourceId = id, ResolvedStaticParameters = key, FriendlyName = instance.MemoryFullPath,
                SourceProvider = () => snapshot,
                GetTextureMetadata = assets.GetTextureMetadata, GetFontTexturePages = assets.GetFontPages,
                SelectJobs = preview ? target => MaterialRenderProxy.IsAssetPreviewShader(target.ShaderTypeName, target.VertexFactoryTypeName) : null
            }, new CompileProgress(p => progress?.Report($"{label} · {p.CompletedJobs}/{p.SelectedJobs} shaders")), token);
            token.ThrowIfCancellationRequested();
            if (result.Outcome != MaterialShaderCompileOutcome.SucceededFragment ||
                !preview && (!result.IsCompleteShaderSet || result.IsZeroJobPlan))
                throw new MaterialGraphBuildException(result.Errors.Count == 0
                    ? [new("The compiler did not produce a complete, nonempty shader set.", null)]
                    : result.Errors.Select(error => new MaterialGraphBuildError(instance.InstancedFullPath + ": " + error, null)).ToArray());

            int[] textures = result.Fragment.UniformExpressionTextures.ToArray();
            var textureOverrides = new Dictionary<NameReference, IEntry>();
            foreach (var parent in instanceChain.Where(e => e.IsA("MaterialInstance")))
                foreach (var value in parent.GetProperty<ArrayProperty<StructProperty>>("TextureParameterValues")?.ToArray() ?? [])
                    if (value.GetProp<NameProperty>("ParameterName") is { } name &&
                        value.GetProp<ObjectProperty>("ParameterValue") is { Value: not 0 } reference)
                        textureOverrides.TryAdd(name.Value, reference.ResolveToEntry(parent.FileRef)
                            ?? throw new InvalidDataException($"{parent.InstancedFullPath} has an invalid texture override for {name.Value}."));
            int[] instanceTextures = LE3MaterialResourceBuilder.GetInstanceTextureParameterOrder(result.Translation)
                .Select(name => textureOverrides.TryGetValue(NameReference.FromInstancedString(name), out var entry) && entry != null
                    ? mirror.Bring(entry).UIndex : 0).Where(index => index != 0).ToArray();
            resources.Add(new(instance.UIndex, id, key, result, instanceTextures, textures));

            // Only the mirror changes here; child compilation reads the new inherited values.
            binary.SM3StaticParameterSet = key;
            instance.WriteProperty(new BoolProperty(true, "bHasStaticPermutationResource"));
            instance.WriteBinary(binary);
        }
    }

    internal static List<ExportEntry> InstanceChain(ExportEntry instance, PackageCache cache)
    {
        var result = new List<ExportEntry>();
        var visited = new HashSet<ExportEntry>();
        for (var current = instance; current != null && visited.Add(current) && result.Count < 64;
             current = EffectiveLightingProperties.ResolveReference(current, "Parent", cache))
        {
            result.Add(current);
            if (current.IsA("Material")) return result;
            if (!current.IsA("MaterialInstance")) break;
        }
        throw new InvalidDataException($"{instance.InstancedFullPath} has a missing, invalid or cyclic material parent chain.");
    }
}
