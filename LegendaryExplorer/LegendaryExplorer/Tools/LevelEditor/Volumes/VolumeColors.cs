using LegendaryExplorer.Misc.AppSettings;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using System.Collections.Generic;
using System.ComponentModel;
using System.Numerics;
using System.Windows.Media;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// The colors volumes are drawn in. A class colored in the editor's settings (<see cref="Settings.LevelEditor_VolumeColors"/>, by class name) is drawn in
/// that color, as are its subclasses that aren't colored themselves. Otherwise a volume is drawn as UE3's editor draws it (ABrush::GetWireColor): in its
/// BrushColor if it's bColored, which the games' classes set in their defaults (TriggerVolume's is green), else in C_Volume
/// </summary>
internal static class VolumeColors
{
    /// <summary>UE3's GEngine->C_Volume (Engine.uc's default): the color of a volume that isn't bColored</summary>
    public static readonly Color DefaultColor = Color.FromRgb(255, 196, 255);

    /// <summary>Increases each time the settings' colors change, so that what's drawn in them can tell</summary>
    public static int Generation { get; private set; }

    private static Dictionary<string, Color> overrides;

    static VolumeColors() => Settings.StaticPropertyChanged += SettingsChanged;

    private static void SettingsChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Settings.LevelEditor_VolumeColors)) return;
        overrides = null;
        Generation++;
    }

    /// <summary>The colors chosen in the settings, by class name</summary>
    public static IReadOnlyDictionary<string, Color> Overrides
    {
        get
        {
            if (overrides is null)
            {
                overrides = [];
                foreach (var (className, text) in Settings.LevelEditor_VolumeColors ?? [])
                {
                    if (TryParse(text, out Color color)) overrides[className] = color;
                }
            }
            return overrides;
        }
    }

    /// <summary>Sets the colors chosen in the settings (classes left out are drawn in their game color)</summary>
    public static void SetOverrides(IReadOnlyDictionary<string, Color> colors)
    {
        var stored = new Dictionary<string, string>();
        foreach (var (className, color) in colors) stored[className] = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        Settings.LevelEditor_VolumeColors = stored;
    }

    private static bool TryParse(string text, out Color color)
    {
        color = default;
        if (text is not { Length: 7 } || text[0] != '#' || !uint.TryParse(text[1..], System.Globalization.NumberStyles.HexNumber, null, out uint rgb)) return false;
        color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        return true;
    }

    /// <summary>The color <paramref name="volume"/> is drawn in, opaque</summary>
    public static Color For(ActorProxy volume)
    {
        foreach (string className in ClassChain(volume.ActorClass, volume.Pcc.Game))
        {
            if (Overrides.TryGetValue(className, out Color chosen)) return chosen;
        }
        return GameColor(volume);
    }

    /// <summary>The color the game's editor would draw <paramref name="volume"/> in: its BrushColor if it's bColored, else <see cref="DefaultColor"/></summary>
    public static Color GameColor(ActorProxy volume) =>
        GameColor(volume.InheritedValue<BoolProperty>("bColored"), volume.InheritedValue<StructProperty>("BrushColor"));

    /// <summary>The same for a volume of class <paramref name="volumeClass"/>: its class default's</summary>
    public static Color GameColor(IEntry volumeClass, PackageCache cache) =>
        GameColor(EffectiveLightingProperties.ClassDefaultProperty<BoolProperty>(volumeClass, null, "bColored", cache),
            EffectiveLightingProperties.ClassDefaultProperty<StructProperty>(volumeClass, null, "BrushColor", cache));

    private static Color GameColor(BoolProperty colored, StructProperty brushColor)
    {
        if (colored?.Value != true || brushColor is null) return DefaultColor;
        byte Channel(string name) => brushColor.GetProp<ByteProperty>(name)?.Value ?? 0;
        return Color.FromRgb(Channel("R"), Channel("G"), Channel("B"));
    }

    /// <summary>
    /// The names of <paramref name="actorClass"/> and its superclasses below Brush (for a volume, up to Volume): its package's own classes say what they
    /// extend; others are looked up in the game's class database
    /// </summary>
    public static IEnumerable<string> ClassChain(IEntry actorClass, MEGame game)
    {
        var classes = GlobalUnrealObjectInfo.GetClasses(game);
        IEntry entry = actorClass;
        string name = actorClass?.ObjectName.Name;
        // (a cycle in a broken package's classes mustn't hang the editor)
        for (int depth = 0; depth < 64 && name is not null and not "Brush" and not "Actor" and not "Object"; depth++)
        {
            yield return name;
            if (entry is ExportEntry { SuperClass: { } super })
            {
                entry = super;
                name = super.ObjectName.Name;
            }
            else
            {
                entry = null;
                name = classes is not null && classes.TryGetValue(name, out var info) ? info.baseClass : null;
            }
        }
    }

    /// <summary>A color for drawing with: its channels in 0-1, gamma-encoded as the editor's shader expects, with <paramref name="alpha"/></summary>
    public static Vector4 ToVector(Color color, float alpha = 1) => new(color.R / 255f, color.G / 255f, color.B / 255f, alpha);
}
