using System.Collections.Generic;
using System.Linq;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// An LE3 RvrEffectsMaterialUser: a MaterialInterface that instances have as their Parent in place of a material, so that effects (wet, on fire, hologram…)
/// can be drawn on what uses them. Its multiplexor (m_pMultiplexor, also its m_pParentMaterial) draws it as one of its entries (m_lstParents: each a
/// CombinedEffect material made from the base material and an effect, or an instance of one, with the effect's tag) or, with no effect on, as its default
/// material, which is the user's base material (m_pBaseMaterial). An instance below one is the same instance whichever is swapped in: it has the base
/// material's parameters, and no static permutation
/// </summary>
internal static class EffectsMaterialUser
{
    internal const string ClassName = "RvrEffectsMaterialUser";

    /// <summary>One of the materials a user is drawn as: its base material, or a multiplexor entry's (<see cref="IsEffect"/>)</summary>
    internal sealed record Variant(string Label, ExportEntry Material, bool IsEffect);

    internal static bool Is(IEntry entry) => entry?.IsA(ClassName) == true;

    /// <summary>
    /// The user in <paramref name="instance"/>'s chain of parents, the instance of the chain whose Parent it is (<paramref name="instance"/> or one it
    /// inherits from, maybe in another file), and the chain's instances up to it, read as the game reads Parent; null if the chain reaches none, or is
    /// broken or loops
    /// </summary>
    internal static (ExportEntry Link, ExportEntry User, IReadOnlyCollection<ExportEntry> Chain)? Find(ExportEntry instance, PackageCache cache)
    {
        var visited = new HashSet<ExportEntry>();
        for (var current = instance; current != null && current.IsA("MaterialInstance") && visited.Add(current);)
        {
            var parent = EffectiveLightingProperties.ResolveReference(current, "Parent", cache);
            if (Is(parent)) return (current, parent, visited);
            current = parent;
        }
        return null;
    }

    /// <summary>The user's base material (an instance or a material), or null if it has none</summary>
    internal static ExportEntry Base(ExportEntry user, PackageCache cache) => EffectiveLightingProperties.ResolveReference(user, "m_pBaseMaterial", cache);

    /// <summary>The user's multiplexor, which draws it as its base material or an effect's, or null if it has none</summary>
    internal static ExportEntry Multiplexor(ExportEntry user, PackageCache cache) => EffectiveLightingProperties.ResolveReference(user, "m_pMultiplexor", cache);

    /// <summary>
    /// What <paramref name="user"/> can be drawn as: its base material first, if it has one, then its multiplexor's entries in their order. Entries whose
    /// material is missing are left out
    /// </summary>
    internal static IReadOnlyList<Variant> Variants(ExportEntry user, PackageCache cache)
    {
        var result = new List<Variant>();
        if (Base(user, cache) is { } baseMaterial) result.Add(new("None (base material)", baseMaterial, false));
        if (Multiplexor(user, cache) is not { } multiplexor) return result;
        foreach (var entry in multiplexor.GetProperty<ArrayProperty<StructProperty>>("m_lstParents")?.ToArray() ?? [])
            if (entry.GetProp<ObjectProperty>("m_pMaterial") is { Value: not 0 } reference &&
                EffectiveLightingProperties.Resolve(reference.ResolveToEntry(multiplexor.FileRef), cache) is { } material)
                result.Add(new((entry.GetProp<NameProperty>("m_nmTag")?.Value ?? material.ObjectName).Instanced, material, true));
        return result;
    }
}
