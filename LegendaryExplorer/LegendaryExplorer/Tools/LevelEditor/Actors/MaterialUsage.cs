using System;
using System.Collections.Generic;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorer.Tools.MaterialEditor;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// Whether the game draws a material on a spline mesh, a skeletal mesh, a decal or a static mesh, as UE3 decides. A cooked game can't compile the shaders
/// a material wasn't cooked with, so where one fails it draws an engine material instead: DefaultMaterial for a spline, skeletal or static mesh's section,
/// DefaultDecalMaterial for a decal
/// </summary>
public static class MaterialUsage
{
    /// <summary>
    /// Why the game won't draw a material for a use, or null; and, when all it lacks is a usage flag and it's a material itself (not an instance, whose
    /// flags are its base material's), that flag, which recompiling it with the flag set would give it
    /// </summary>
    public readonly record struct UsageCheck(string Problem, string MissingUsage)
    {
        public static readonly UsageCheck None = new(null, null);
    }

    /// <summary>
    /// Why the game won't draw a material on a spline mesh, or null (FSplineMeshSceneProxy, UMaterial::SetMaterialUsage): its base material must
    /// not be a decal or fog volume material, and must be marked bUsedWithSplineMeshes or be a special engine material. LE1's and LE2's only such
    /// materials are engine and debug ones
    /// </summary>
    public static string SplineMeshProblem(IEntry material, PackageCache cache) => SplineMeshCheck(material, cache).Problem;

    /// <inheritdoc cref="SplineMeshProblem"/>
    public static UsageCheck SplineMeshCheck(IEntry material, PackageCache cache) => PrimitiveCheck(material, cache, "bUsedWithSplineMeshes", "a spline mesh");

    /// <summary>
    /// Why the game won't draw a material on a skeletal mesh, or null (FSkeletalMeshSceneProxy, UMaterial::SetMaterialUsage, as UE3's source has them):
    /// its base material must not be a decal or fog volume material, and must be marked bUsedWithSkeletalMesh or be a special engine material. (Morph
    /// targets, while they're applied, also need bUsedWithMorphTargets, which isn't asked here: the editor doesn't apply them)
    /// </summary>
    public static string SkeletalMeshProblem(IEntry material, PackageCache cache) => SkeletalMeshCheck(material, cache).Problem;

    /// <inheritdoc cref="SkeletalMeshProblem"/>
    public static UsageCheck SkeletalMeshCheck(IEntry material, PackageCache cache) => PrimitiveCheck(material, cache, "bUsedWithSkeletalMesh", "a skeletal mesh");

    //a primitive type's usage (UMaterial::SetMaterialUsage): a decal or fog volume material is drawn on nothing else; otherwise usage is marked, or it's an engine material
    private static UsageCheck PrimitiveCheck(IEntry material, PackageCache cache, string usage, string primitive)
    {
        if (BaseMaterial(material, cache, out var resolved, out var baseMaterial) is { } problem) return new(problem, null);
        string name = material.ObjectName.Instanced;
        if (IsDecalOrFogVolume(BaseFlag))
            return new($"{name} is a decal or fog volume material, which the game won't draw on {primitive}.", null);
        if (IsMarked(BaseFlag, usage)) return UsageCheck.None;
        return new($"{name}'s base material, {baseMaterial.ObjectName.Instanced}, isn't marked {usage}. The game will render it with UE3's default material instead.",
            resolved == baseMaterial ? usage : null);

        bool BaseFlag(string flag) => Flag(baseMaterial, flag, cache);
    }

    /// <summary>Whether the game draws a base material with these usage flags on a skeletal mesh, as <see cref="SkeletalMeshProblem"/> decides</summary>
    internal static bool SupportsSkeletalMeshes(Func<string, bool> flag) => !IsDecalOrFogVolume(flag) && IsMarked(flag, "bUsedWithSkeletalMesh");

    private static bool IsDecalOrFogVolume(Func<string, bool> flag) => flag("bUsedWithDecals") || flag("bUsedWithFogVolumes");

    private static bool IsMarked(Func<string, bool> flag, string usage) => flag(usage) || flag("bUsedAsSpecialEngineMaterial");

    /// <summary>
    /// Why the game won't draw a material as a static mesh's override, or null: on a mesh with static lighting, its base material must be marked
    /// bUsedWithStaticLighting (or be a special engine material), or FStaticMeshSceneProxy::FLODInfo draws the default material in its place. That's the
    /// only usage a static mesh asks for, and it isn't a primitive usage, so a decal or fog volume material isn't refused (LE3 RVA 0x29E260)
    /// </summary>
    /// <param name="staticLighting">Whether the mesh is drawn with a light-map, shadow maps or shadow vertex buffers once its level is baked</param>
    public static string StaticMeshProblem(IEntry material, PackageCache cache, bool staticLighting) => StaticMeshCheck(material, cache, staticLighting).Problem;

    /// <inheritdoc cref="StaticMeshProblem"/>
    public static UsageCheck StaticMeshCheck(IEntry material, PackageCache cache, bool staticLighting)
    {
        if (BaseMaterial(material, cache, out var resolved, out var baseMaterial) is { } problem) return new(problem, null);
        if (!staticLighting || Flag(baseMaterial, "bUsedWithStaticLighting", cache) || Flag(baseMaterial, "bUsedAsSpecialEngineMaterial", cache)) return UsageCheck.None;
        return new($"{material.ObjectName.Instanced}'s base material, {baseMaterial.ObjectName.Instanced}, isn't marked bUsedWithStaticLighting. If this mesh is lit by static lighting, it will render with the UE3 default material in-game.",
            resolved == baseMaterial ? "bUsedWithStaticLighting" : null);
    }

    /// <summary>
    /// Why the game won't draw a material on a decal, or null (UDecalComponent::CaptureDecalState): it must be a DecalMaterial itself, or have a base
    /// material marked bUsedWithDecals (as DecalMaterials are by default) that isn't a fog volume material; and its base material mustn't be a
    /// special engine material. Every shipping decal whose material can be found passes, in all three games
    /// </summary>
    public static string DecalProblem(IEntry material, PackageCache cache)
    {
        if (material is null) return "It has no material.";
        if (BaseMaterial(material, cache, out var resolved, out var baseMaterial) is { } problem) return problem;
        string name = material.ObjectName.Instanced;
        if (Flag(baseMaterial, "bUsedAsSpecialEngineMaterial", cache))
            return $"{name}'s base material, {baseMaterial.ObjectName.Instanced}, is an engine material, which the game won't draw on a decal.";
        if (resolved.IsA("DecalMaterial")) return null;
        if (Flag(baseMaterial, "bUsedWithFogVolumes", cache)) return $"{name} is a fog volume material, which the game won't draw on a decal.";
        if (Flag(baseMaterial, "bUsedWithDecals", cache)) return null;
        return $"{name}'s base material, {baseMaterial.ObjectName.Instanced}, isn't marked bUsedWithDecals. The game will render it with UE3's default decal material instead.";
    }

    /// <summary>
    /// Whether the game draws a spline mesh section, or a decal, with its default material in place of this one: there's none, or it's found and
    /// fails. One that can't be found (content the game loads that the editor can't) can't be checked, so it isn't replaced
    /// </summary>
    public static bool SplineMeshDrawsDefault(IEntry material, PackageCache cache) =>
        material is null || BaseMaterial(material, cache, out _, out _) is null && SplineMeshProblem(material, cache) is not null;

    /// <inheritdoc cref="SplineMeshDrawsDefault"/>
    public static bool DecalDrawsDefault(IEntry material, PackageCache cache) =>
        material is null || BaseMaterial(material, cache, out _, out _) is null && DecalProblem(material, cache) is not null;

    /// <summary>
    /// The material the game draws a decal with (UDecalComponent::CaptureDecalState): its own, or the engine's DefaultDecalMaterial in place of none or of one
    /// it can't draw on a decal (<see cref="DecalDrawsDefault"/>). Null when it can't be found
    /// </summary>
    public static ExportEntry DecalDrawnMaterial(IEntry material, MEGame game, PackageCache cache) =>
        DecalDrawsDefault(material, cache) && EngineMaterial(game, "DefaultDecalMaterial", cache) is { } fallback ? fallback : EffectiveLightingProperties.Resolve(material, cache);

    /// <summary>
    /// Whether a material is unlit, as FDecalState::bDecalMaterialHasUnlitLightingModel decides for a decal's: its base material's LightingModel is MLM_Unlit.
    /// Null when its base material can't be found
    /// </summary>
    public static bool? IsUnlit(IEntry material, PackageCache cache) => BaseMaterial(material, cache, out _, out var baseMaterial) is null
        ? (baseMaterial.GetProperty<EnumProperty>("LightingModel")
           ?? EffectiveLightingProperties.ClassDefaultProperty<EnumProperty>(baseMaterial, "LightingModel", cache))?.Value.Name == "MLM_Unlit"
        : null;

    /// <summary>
    /// The material, resolved, and the base material it's an instance of (through every parent), or why they can't be found. An LE3 effects user
    /// (<see cref="EffectsMaterialUser"/>) in the chain is read through its base material, which its multiplexor draws with no effect on
    /// </summary>
    private static string BaseMaterial(IEntry material, PackageCache cache, out ExportEntry resolved, out ExportEntry baseMaterial)
    {
        resolved = baseMaterial = null;
        string name = material?.ObjectName.Instanced;
        var visited = new HashSet<IEntry>();
        for (var entry = material; entry is not null && visited.Add(entry);)
        {
            var export = EffectiveLightingProperties.Resolve(entry, cache);
            if (export is null) return $"{name}'s base material couldn't be found ({entry.InstancedFullPath}), so it can't be checked.";
            if (export.IsA("Material"))
            {
                resolved ??= export;
                baseMaterial = export;
                return null;
            }
            bool user = EffectsMaterialUser.Is(export);
            if (!user && !export.IsA("MaterialInstance"))
                return resolved is null ? $"{name} isn't a material." : $"{name}'s parent, {export.ObjectName.Instanced}, isn't a material.";
            resolved ??= export;
            entry = export.GetProperty<ObjectProperty>(user ? "m_pBaseMaterial" : "Parent")?.ResolveToEntry(export.FileRef);
        }
        return name is null ? "It isn't a material." : $"{name} has no base material, or its parents loop.";
    }

    //a usage flag, as the material sets it or its class defaults it (a DecalMaterial is bUsedWithDecals by default)
    private static bool Flag(ExportEntry material, string flag, PackageCache cache) => (material.GetProperty<BoolProperty>(flag)
        ?? EffectiveLightingProperties.ClassDefaultProperty<BoolProperty>(material, flag, cache))?.Value == true;

    /// <summary>
    /// One of the engine's materials, which each LE game's startup package holds: DefaultMaterial (GEngine->DefaultMaterial) or DefaultDecalMaterial
    /// (GEngine->DefaultDecalMaterial), as EngineMaterials.Name. Null where the game isn't installed
    /// </summary>
    public static ExportEntry EngineMaterial(MEGame game, string name, PackageCache cache) =>
        game.IsLEGame() && MELoadedFiles.GetFilesLoadedInGame(game).TryGetValue(game.IsLEGame3() ? "Startup.pcc" : "Startup_INT.pcc", out string path)
            ? cache.GetCachedPackage(path)?.FindExport($"EngineMaterials.{name}") : null;
}
