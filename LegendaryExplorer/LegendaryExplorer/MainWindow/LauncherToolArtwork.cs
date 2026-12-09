using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DrawingColor = System.Drawing.Color;

namespace LegendaryExplorer.MainWindow;

internal static class LauncherToolArtwork
{
    private static readonly Color Packages = Color.FromRgb(0x61, 0xBD, 0xFF);
    private static readonly Color Plot = Color.FromRgb(0xFA, 0x87, 0xAD);
    private static readonly Color Text = Color.FromRgb(0xFF, 0x9E, 0x69);
    private static readonly Color Audio = Color.FromRgb(0x52, 0xDB, 0xEE);
    private static readonly Color Animation = Color.FromRgb(0xBE, 0x97, 0xFF);
    private static readonly Color World = Color.FromRgb(0x68, 0xE5, 0xA7);
    private static readonly ConcurrentDictionary<string, BitmapImage> Images = new(StringComparer.Ordinal);
    private static readonly Lazy<BitmapSource> OriginalStarfield = new(() =>
    {
        var source = new FormatConvertedBitmap(LoadBitmap("LauncherStarfield.png"), PixelFormats.Bgra32, null, 0);
        source.Freeze();
        return source;
    });
    private static readonly ConcurrentDictionary<Color, Lazy<BitmapSource>> Starfields = new();

    public static ImageSource GetImage(Tool tool)
    {
        if (FindAccent(tool?.name) is null)
        {
            return tool?.icon;
        }

        return Images.GetOrAdd(tool.name, LoadImage);
    }

    public static ImageSource GetStarfield(Tool tool)
    {
        var accent = FindAccent(tool?.name) ?? LegacyStarfieldColor(tool?.name);
        return Starfields.GetOrAdd(accent, static color => new Lazy<BitmapSource>(() => TintStarfield(color))).Value;
    }

    private static Color? FindAccent(string name) => name switch
    {
        "Package Editor" or "Package Dumper" or "DLC Unpacker" or "Coalesced Compiler"
            or "Mount Editor" or "Hex Converter" or "Asset Database" => Packages,
        "Conditionals Editor" or "Plot Editor" or "Plot Database" or "Sequence Editor"
            or "Class Hierarchy Viewer" or "Script Debugger" => Plot,
        "Dialogue Editor" or "Dialogue Dumper" or "TLK Editor" or "TLK Manager" => Text,
        "Sound Explorer" or "Wwise Graph Editor" or "AFC Compactor" or "Audio Localizer" => Audio,
        "Animation Viewer" or "Animation Importer/Exporter" or "Interp Editor" or "FaceFX Editor" => Animation,
        "Level Editor" or "Live Level Editor" or "Lightmass Baker" or "Mesh Explorer"
            or "Material Editor" or "Pathfinding Editor" or "Texture Studio" or "TFC Compactor" => World,
        _ => null
    };

    // Tools without custom launcher artwork use a matching tint for their existing icon.
    private static Color LegacyStarfieldColor(string name) => name switch
    {
        "AutoTOC" => Color.FromRgb(0, 255, 212),
        "File Hex Analyzer" => Colors.Blue,
        "SFAR Explorer" or "Asset Viewer" or "LEX Custom Files Manager" => Colors.Red,
        "Pathfinding Network Editor" => Color.FromRgb(0, 128, 255),
        "Object Instance Database Viewer" => Color.FromRgb(255, 85, 0),
        _ => Colors.Gray
    };

    private static BitmapImage LoadImage(string name)
    {
        string key = name == "Material Editor"
            ? "material-graph-editor"
            : name.ToLowerInvariant().Replace(' ', '-').Replace('/', '-');
        return LoadBitmap($"LauncherIcons/{key}.png");
    }

    private static BitmapImage LoadBitmap(string relativePath)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.UriSource = new Uri($"pack://application:,,,/LegendaryExplorer;component/Resources/Images/{relativePath}");
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static BitmapSource TintStarfield(Color accent)
    {
        // Hue of the source texture's mean RGB, measured before tinting.
        const float nebulaHue = 215.38f;
        float rotation = DrawingColor.FromArgb(accent.R, accent.G, accent.B).GetHue() - nebulaHue;
        bool grayscale = accent.R == accent.G && accent.G == accent.B;
        var source = OriginalStarfield.Value;
        int stride = source.PixelWidth * sizeof(int);
        var pixels = new int[source.PixelWidth * source.PixelHeight];
        source.CopyPixels(pixels, stride, 0);

        // Many pixels share a color, so each distinct color only needs one hue rotation.
        var palette = new Dictionary<int, int>();
        for (int i = 0; i < pixels.Length; i++)
        {
            int original = pixels[i];
            if (!palette.TryGetValue(original, out int shifted))
            {
                shifted = grayscale ? Desaturate(original) : RotateHue(original, rotation);
                palette.Add(original, shifted);
            }
            pixels[i] = shifted;
        }

        var tinted = BitmapSource.Create(source.PixelWidth, source.PixelHeight, source.DpiX, source.DpiY,
            PixelFormats.Bgra32, null, pixels, stride);
        tinted.Freeze();
        return tinted;
    }

    private static int Desaturate(int original)
    {
        var color = DrawingColor.FromArgb(original);
        int luminance = (54 * color.R + 183 * color.G + 19 * color.B + 128) >> 8;
        return DrawingColor.FromArgb(color.A, luminance, luminance, luminance).ToArgb();
    }

    private static int RotateHue(int original, float rotation)
    {
        var color = DrawingColor.FromArgb(original);
        int high = Math.Max(color.R, Math.Max(color.G, color.B));
        int low = Math.Min(color.R, Math.Min(color.G, color.B));
        if (high == low)
        {
            return original;
        }

        // Preserve the input's alpha, brightness and saturation. Only hue moves around the color wheel.
        float hue = ((color.GetHue() + rotation + 360) % 360) / 60;
        int sector = (int)hue;
        int step = (int)MathF.Round((high - low) * (hue - sector));
        int rising = low + step;
        int falling = high - step;
        var (red, green, blue) = sector switch
        {
            0 => (high, rising, low),
            1 => (falling, high, low),
            2 => (low, high, rising),
            3 => (low, falling, high),
            4 => (rising, low, high),
            _ => (high, low, falling)
        };
        return DrawingColor.FromArgb(color.A, red, green, blue).ToArgb();
    }
}
