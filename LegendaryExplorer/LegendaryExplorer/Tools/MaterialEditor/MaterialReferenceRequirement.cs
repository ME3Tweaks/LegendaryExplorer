using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>What a material's or expression's object property can reference, by class: exactly one of some classes, or one derived from others</summary>
internal sealed class MaterialReferenceRequirement
{
    private readonly string[] exactly;
    private readonly string[] derivedFrom;

    private MaterialReferenceRequirement(string[] exactly, string[] derivedFrom)
    {
        this.exactly = exactly;
        this.derivedFrom = derivedFrom;
        Description = string.Join(" or ", exactly.Concat(derivedFrom));
    }

    /// <summary>The classes it takes, to tell the user</summary>
    public string Description { get; }

    /// <summary>Whether it takes <paramref name="entry"/>, whose class may be one its file defines</summary>
    public bool Accepts(IEntry entry) => exactly.Contains(entry.ClassName) || derivedFrom.Any(baseClass => entry.IsA(baseClass));

    /// <summary>Whether it takes an object of <paramref name="className"/>, a class of the game's</summary>
    public bool Accepts(string className) => exactly.Contains(className) ||
        derivedFrom.Any(baseClass => GlobalUnrealObjectInfo.IsA(className, baseClass, MEGame.LE3));

    public static MaterialReferenceRequirement OfClass(string className) => new([], [className]);

    /// <summary>
    /// What <paramref name="property"/> of a <paramref name="ownerClass"/> takes: objects of <paramref name="declaredClass"/>, or for a texture parameter's
    /// texture, UE3's TextureIsValid, which wants exact classes (a TextureFlipBook is a Texture2D, but not one a 2D parameter takes); a flip book sample's,
    /// a TextureFlipBook, which it compiles with
    /// </summary>
    public static MaterialReferenceRequirement For(string ownerClass, string property, string declaredClass)
    {
        if (property == "Texture")
        {
            bool Is(string expressionClass) => GlobalUnrealObjectInfo.IsA(ownerClass, expressionClass, MEGame.LE3);
            if (Is("MaterialExpressionTextureSampleParameterNormal")) return new(["Texture2D"], []);
            if (Is("MaterialExpressionTextureSampleParameter2D")) return new(["Texture2D"], ["TextureRenderTarget2D"]);
            if (Is("MaterialExpressionTextureSampleParameterCube")) return new(["TextureCube"], ["TextureRenderTargetCube"]);
            if (Is("MaterialExpressionTextureSampleParameterMovie")) return new(["TextureMovie"], []);
            if (Is("MaterialExpressionFlipBookSample")) return OfClass("TextureFlipBook");
        }
        return OfClass(declaredClass);
    }
}
