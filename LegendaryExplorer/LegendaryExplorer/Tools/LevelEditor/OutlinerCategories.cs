using LegendaryExplorer.Misc.AppSettings;
using System.Collections.Generic;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// The outliner's categories (<see cref="ActorProxy.Category"/>), and whether each is visible when a level set is opened: as chosen in the editor's
/// settings (<see cref="Settings.LevelEditor_CategoryVisibility"/>, by category name), else as it is out of the box
/// </summary>
internal static class OutlinerCategories
{
    /// <summary>Every category an actor can have, in the outliner's order</summary>
    public static readonly IReadOnlyList<string> All =
    [
        "Audio", "BSP", "Cameras", "Data", "Decals", "Dynamics", "Effects helpers", "Environment", "Foliage", "Gameplay", "Lights", "Navigation", "Other",
        "Pawns", "Pickups", "Prefabs", "Skeletal meshes", "Spline meshes", "Splines", "Static meshes", "Terrain", "Unsupported", "Volumes", "Volumetric meshes"
    ];

    /// <summary>Whether <paramref name="category"/> is visible on opening a level set if the settings don't say</summary>
    public static bool IsVisibleOutOfTheBox(string category) => category is not
        ("Volumes" or "Prefabs" or "Gameplay" or "Navigation" or "Audio" or "Cameras" or "Effects helpers" or "Data" or "Unsupported");

    public static bool IsVisibleByDefault(string category) =>
        Settings.LevelEditor_CategoryVisibility is { } chosen && chosen.TryGetValue(category, out string text) && bool.TryParse(text, out bool visible)
            ? visible : IsVisibleOutOfTheBox(category);

    /// <summary>Stores which categories are visible on opening a level set. Only those that differ from out of the box are stored</summary>
    public static void SetVisibleByDefault(IEnumerable<(string Category, bool IsVisible)> choices)
    {
        var stored = new Dictionary<string, string>();
        foreach (var (category, isVisible) in choices)
        {
            if (isVisible != IsVisibleOutOfTheBox(category)) stored[category] = isVisible.ToString();
        }
        Settings.LevelEditor_CategoryVisibility = stored;
    }
}
