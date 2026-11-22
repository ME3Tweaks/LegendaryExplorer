using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
    private ExportEntry WriteInstance(IMEPackage package) => MaterialInstanceParameters.Write(
        package.GetUExport(document.SourceIndex), graph.Root.Properties, newName, graph.Assets);

    private async Task CompileInstanceAsync(MaterialGraphBuildScope scope, string shaderDirectory,
        ImportedTextureCache importedTextures, IProgress<string> progress, CancellationToken token)
    {
        bool preview = scope == MaterialGraphBuildScope.Preview;
        Material = WriteInstance(Package);
        using var parents = new PackageCache();
        var chain = InstanceChain(Material, parents);
        var baseMaterial = chain[^1];

        // Restore the base graph in another private package. Saving an instance must never rewrite
        // its parent or copy temporary expression exports into the destination.
        using var stream = baseMaterial.FileRef.SaveToStream(false);
        stream.Position = 0;
        var graphPackage = MEPackageHandler.OpenMEPackageFromStream(stream, baseMaterial.FileRef.FilePath);
        compilationPackages.Add(graphPackage);
        using var baseDocument = new MaterialGraphDocument(graphPackage.GetUExport(baseMaterial.UIndex));
        if (!baseDocument.GraphAvailable) throw new InvalidOperationException("The parent material's graph is unavailable; static parameters cannot be compiled.");
        var compileMaterial = baseDocument.WriteGraph(graphPackage, baseDocument.Snapshot(),
            baseDocument.IsStock ? "LEXInstanceGraph_" + Guid.NewGuid().ToString("N") : null);

        var snapshot = LE3ShaderSourceSnapshot.FromDirectory(shaderDirectory, 1252);
        using var assets = new CompilationAssets(graphPackage, importedTextures);
        var compiler = new MaterialShaderCompilationService(new() { Enabled = true });
        await Compile(Material, chain, graph.InstanceStatics);

        if (scope == MaterialGraphBuildScope.MaterialAndInstances && newName == null)
        {
            // Descendants that share this instance's resource pick it up automatically. Those with
            // their own static permutation need recompilation with the updated inherited values.
            foreach (var child in Package.Exports.Where(e => e != Material && e.IsA("MaterialInstance") &&
                         e.GetProperty<BoolProperty>("bHasStaticPermutationResource")?.Value == true).ToArray())
            {
                var descendants = TryDescendantChain(child, Material, parents);
                if (descendants != null) await Compile(child, descendants, null);
            }
        }
        token.ThrowIfCancellationRequested();
        Install(Package);

        async Task Compile(ExportEntry instance, List<ExportEntry> instanceChain, PropertyCollection overrides)
        {
            token.ThrowIfCancellationRequested();
            var binary = instance.GetBinaryData<MaterialInstance>();
            var context = instanceChain.FirstOrDefault(e => e.IsA("MaterialInstance") &&
                e.GetProperty<BoolProperty>("bHasStaticPermutationResource")?.Value == true)
                ?.GetBinaryData<MaterialInstance>()?.SM3StaticPermutationResource ?? baseMaterial.GetBinaryData<Material>()?.SM3MaterialResource;
            var effective = MaterialInstanceParameters.Read(instance, instance.GetProperties(), parents, overrides);
            // A new key avoids overwriting a shader map still used by another instance.
            var key = MaterialInstanceParameters.StaticKey(effective, Guid.NewGuid(), binary.SM3StaticParameterSet);
            key.NormalParameters = instanceChain.Where(e => e.IsA("MaterialInstance"))
                .SelectMany(e => e.GetBinaryData<MaterialInstance>()?.SM3StaticParameterSet.NormalParameters ?? [])
                .DistinctBy(p => p.ParameterName).ToArray();
            Guid id = Guid.NewGuid();
            string label = $"Compiling {instance.ObjectName.Instanced}";
            progress?.Report(label + "…");
            var result = await compiler.CompileMaterialAsync(new()
            {
                Material = compileMaterial,
                Resource = context ?? MaterialResource.Create(),
                ResourceId = id, ResolvedStaticParameters = key, FriendlyName = instance.InstancedFullPath,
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

            int[] textures = result.Fragment.UniformExpressionTextures.Select(index =>
                ReferenceInDestination(graphPackage.GetEntry(index))).ToArray();
            var textureOverrides = new Dictionary<NameReference, IEntry>();
            foreach (var parent in instanceChain.Where(e => e.IsA("MaterialInstance")))
                foreach (var value in parent.GetProperty<ArrayProperty<StructProperty>>("TextureParameterValues")?.ToArray() ?? [])
                    if (value.GetProp<NameProperty>("ParameterName") is { } name &&
                        value.GetProp<ObjectProperty>("ParameterValue") is { Value: not 0 } reference)
                        textureOverrides.TryAdd(name.Value, reference.ResolveToEntry(parent.FileRef)
                            ?? throw new InvalidDataException($"{parent.InstancedFullPath} has an invalid texture override for {name.Value}."));
            int[] instanceTextures = LE3MaterialResourceBuilder.GetInstanceTextureParameterOrder(result.Translation)
                .Select(name => textureOverrides.TryGetValue(NameReference.FromInstancedString(name), out var entry) && entry != null
                    ? ReferenceInDestination(entry) : 0).Where(index => index != 0).ToArray();
            resources.Add(new(instance.UIndex, id, key, result, instanceTextures, textures));

            // Only the private stage changes here; child compilation reads the new inherited values.
            binary.SM3StaticParameterSet = key;
            instance.WriteBinary(binary);
        }
    }

    private int ReferenceInDestination(IEntry entry)
    {
        if (entry == null) throw new InvalidDataException("A compiled texture reference is missing.");
        if (entry.FileRef == Package) return entry.UIndex;
        string path = entry is ExportEntry export ? export.MemoryFullPath : entry.InstancedFullPath;
        return (Package.FindEntry(path, entry.ClassName) ?? Package.Exports.FirstOrDefault(e => e.ClassName == entry.ClassName &&
                    e.MemoryFullPath.Equals(path, StringComparison.OrdinalIgnoreCase)) ??
                Package.GetEntryOrAddImport(path, entry.ClassName, (entry as ImportEntry)?.PackageFile ?? "Engine")).UIndex;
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

    private static List<ExportEntry> TryDescendantChain(ExportEntry instance, ExportEntry ancestor, PackageCache cache)
    {
        // Unrelated broken instances must not prevent saving this one.
        var visited = new HashSet<ExportEntry>();
        for (var current = instance; current != null && current.IsA("MaterialInstance") && visited.Add(current) && visited.Count <= 64;
             current = EffectiveLightingProperties.ResolveReference(current, "Parent", cache))
            if (current == ancestor) return InstanceChain(instance, cache);
        return null;
    }
}
