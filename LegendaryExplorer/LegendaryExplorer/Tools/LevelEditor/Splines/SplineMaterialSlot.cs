using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace LegendaryExplorer.Tools.LevelEditor;

public sealed record SplineMaterialSlot(SplineActorProxy Point, int Index, string Name)
{
    /// <summary>Its override, or null for none (the mesh's own)</summary>
    public AssetReference Material => Index < Point.DeformMeshMaterials.Count ? Point.DeformMeshMaterials[Index] : null;
    /// <summary>Whether the material editor can be opened from it (<see cref="MaterialTarget.IsSupported"/>)</summary>
    public bool CanUseMaterialEditor => MaterialTarget.IsSupported(Point.Package);
    /// <summary>Whether its override can be edited, or an instance made of it</summary>
    public bool HasMaterial => Material is not null;
}
