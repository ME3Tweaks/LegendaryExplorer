using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>What a material's or expression's object property can reference, by class: exactly one of some classes, or one derived from others</summary>
internal sealed class MaterialReferenceRequirement
{
    private readonly string[] exactly;
    private readonly string[] derivedFrom;
    private readonly MEGame game;

    private MaterialReferenceRequirement(string[] exactly, string[] derivedFrom, MEGame game)
    {
        this.exactly = exactly;
        this.derivedFrom = derivedFrom;
        this.game = game;
        Description = string.Join(" or ", exactly.Concat(derivedFrom));
    }

    /// <summary>The classes it takes, to tell the user</summary>
    public string Description { get; }

    /// <summary>Whether it takes <paramref name="entry"/>, whose class may be one its file defines</summary>
    public bool Accepts(IEntry entry) => exactly.Contains(entry.ClassName) || derivedFrom.Any(baseClass => entry.IsA(baseClass));

    /// <summary>Whether it takes an object of <paramref name="className"/>, a class of the game's</summary>
    public bool Accepts(string className) => exactly.Contains(className) ||
        derivedFrom.Any(baseClass => GlobalUnrealObjectInfo.IsA(className, baseClass, game));

    public static MaterialReferenceRequirement OfClass(string className, MEGame game = MEGame.LE3) => new([], [className], game);

    /// <summary>
    /// What <paramref name="property"/> of a <paramref name="ownerClass"/> takes: objects of <paramref name="declaredClass"/>, or for a texture parameter's
    /// texture, UE3's TextureIsValid, which wants exact classes (a TextureFlipBook is a Texture2D, but not one a 2D parameter takes); a flip book sample's,
    /// a TextureFlipBook, which it compiles with
    /// </summary>
    public static MaterialReferenceRequirement For(string ownerClass, string property, string declaredClass, MEGame game = MEGame.LE3)
    {
        if (property == "Texture")
        {
            bool Is(string expressionClass) => GlobalUnrealObjectInfo.IsA(ownerClass, expressionClass, game);
            if (Is("MaterialExpressionTextureSampleParameterNormal")) return new(["Texture2D"], [], game);
            if (Is("MaterialExpressionTextureSampleParameter2D")) return new(["Texture2D"], ["TextureRenderTarget2D"], game);
            if (Is("MaterialExpressionTextureSampleParameterCube")) return new(["TextureCube"], ["TextureRenderTargetCube"], game);
            if (Is("MaterialExpressionTextureSampleParameterMovie")) return new(["TextureMovie"], [], game);
            if (Is("MaterialExpressionFlipBookSample")) return OfClass("TextureFlipBook", game);
        }
        return OfClass(declaredClass, game);
    }
}
