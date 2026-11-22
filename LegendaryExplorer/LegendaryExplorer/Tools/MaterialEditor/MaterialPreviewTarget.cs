using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using LegendaryExplorer.Tools.LevelEditor;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>A local material usage, or a mesh selected for preview. External meshes are kept as file/path references across preview cache resets.</summary>
internal sealed record MaterialPreviewTarget(ExportEntry Source, AssetReference ChosenMesh = null)
{
    public bool IsComponent => Source?.IsA("MeshComponent") == true;
    public string Label => ChosenMesh != null ? $"Selected mesh: {ChosenMesh.Description}" : $"#{Source.UIndex} {Source.InstancedFullPath} ({Source.ClassName})";

    internal sealed record Geometry(ExportEntry Mesh, ObjectBinary Binary, IEntry[] Overrides)
    {
        // Match the renderer's LOD 0 sections, including sparse MaterialIndex values and null overrides.
        public IEnumerable<IEntry> DrawnMaterials => Binary switch
        {
            StaticMesh { LODModels.Length: > 0 } mesh => mesh.LODModels[0].Elements.Where(e => e.NumTriangles > 0)
                .Select(e => At(e.MaterialIndex) ?? Mesh.FileRef.GetEntry(e.Material)),
            SkeletalMesh { LODModels.Length: > 0 } mesh => mesh.LODModels[0].Sections.Where(s => s.NumTriangles > 0)
                .Where(s => s.MaterialIndex < mesh.Materials.Length)
                .Select(s => At(s.MaterialIndex) ?? Mesh.FileRef.GetEntry(mesh.Materials[s.MaterialIndex])),
            _ => []
        };

        private IEntry At(int slot) => slot >= 0 && slot < Overrides.Length ? Overrides[slot] : null;
    }

    internal Geometry Read(PackageCache cache, Dictionary<ExportEntry, ObjectBinary> binaries = null)
    {
        ExportEntry mesh = ChosenMesh != null ? EffectiveLightingProperties.Resolve(ChosenMesh.Find(cache), cache) : Source;
        IEntry[] overrides = [];
        if (IsComponent)
        {
            mesh = EffectiveLightingProperties.ResolveReference(Source, Source.IsA("SkeletalMeshComponent") ? "SkeletalMesh" : "StaticMesh", cache);
            var (materials, package) = EffectiveLightingProperties.Inherited<ArrayProperty<ObjectProperty>>(Source, "Materials", cache);
            if (materials != null) overrides = materials.Select(m => m.ResolveToEntry(package)).ToArray();
        }
        if (mesh?.ClassName is not ("StaticMesh" or "SkeletalMesh")) return null;
        if (binaries == null || !binaries.TryGetValue(mesh, out var binary))
        {
            binary = mesh.ClassName == "StaticMesh" ? mesh.GetBinaryData<StaticMesh>() : mesh.GetBinaryData<SkeletalMesh>();
            if (binaries != null) binaries[mesh] = binary;
        }
        return new(mesh, binary, overrides);
    }

    public static IReadOnlyList<MaterialPreviewTarget> Find(ExportEntry material, PackageCache cache, out int unreadable)
    {
        unreadable = 0;
        if (material == null || MaterialInstanceParameters.IsDecalMaterial(material, cache)) return [];
        var result = new List<MaterialPreviewTarget>();
        var binaries = new Dictionary<ExportEntry, ObjectBinary>();
        var matches = Matcher(material, cache);
        foreach (var export in material.FileRef.Exports)
        {
            if (export.IsDefaultObject || export.ClassName == "Class" ||
                !(export.ClassName is "StaticMesh" or "SkeletalMesh" || export.IsA("StaticMeshComponent") || export.IsA("SkeletalMeshComponent"))) continue;
            try
            {
                var target = new MaterialPreviewTarget(export);
                if (target.Read(cache, binaries)?.DrawnMaterials.Any(matches) == true) result.Add(target);
            }
            catch (Exception error)
            {
                unreadable++;
                Debug.WriteLine($"Couldn't inspect material preview target {export.InstancedFullPath}: {error}");
            }
        }
        return result.OrderBy(t => t.Source.InstancedFullPath, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Matches the saved material, including instance parent chains, never the transient compiled material's index or name.</summary>
    internal static Func<IEntry, bool> Matcher(ExportEntry material, PackageCache cache)
    {
        var known = new Dictionary<IEntry, bool>();
        return Matches;

        bool Matches(IEntry candidate)
        {
            if (candidate == null) return false;
            if (known.TryGetValue(candidate, out bool match)) return match;
            var visited = new HashSet<IEntry>();
            for (var entry = candidate; entry != null && visited.Add(entry);)
            {
                var resolved = EffectiveLightingProperties.Resolve(entry, cache);
                if (resolved == null) break;
                if (resolved == material ||
                    string.Equals(resolved.FileRef.FilePath, material.FileRef.FilePath, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(resolved.InstancedFullPath, material.InstancedFullPath, StringComparison.OrdinalIgnoreCase))
                    return known[candidate] = true;
                if (!resolved.IsA("MaterialInstance")) break;
                entry = resolved.GetProperty<ObjectProperty>("Parent")?.ResolveToEntry(resolved.FileRef);
            }
            return known[candidate] = false;
        }
    }
}
