using System;
using System.Collections.Generic;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DrawingColor = System.Drawing.Color;

namespace LegendaryExplorer.MainWindow;

/// <summary>
/// Resolves the artwork registered on each tool. The launcher creates tiles on the UI thread,
/// so every category and search can reuse the same frozen image and one starfield per accent.
/// </summary>
internal static class LauncherToolArtwork
{
    internal static readonly Color Packages = Color.FromRgb(0x61, 0xBD, 0xFF);
    internal static readonly Color Plot = Color.FromRgb(0xFA, 0x87, 0xAD);
    internal static readonly Color Text = Color.FromRgb(0xFF, 0x9E, 0x69);
    internal static readonly Color Audio = Color.FromRgb(0x52, 0xDB, 0xEE);
    internal static readonly Color Animation = Color.FromRgb(0xBE, 0x97, 0xFF);
    internal static readonly Color World = Color.FromRgb(0x68, 0xE5, 0xA7);

    private static readonly Dictionary<string, BitmapImage> Images = new(StringComparer.Ordinal);
    private static readonly Dictionary<Color, BitmapSource> Starfields = new();
    private static BitmapSource originalStarfield;

    public static ImageSource GetImage(Tool tool)
    {
        if (tool?.LauncherIcon is not string filename)
            return tool?.icon;

        if (!Images.TryGetValue(filename, out var image))
        {
            image = LoadBitmap($"LauncherIcons/{filename}");
            Images.Add(filename, image);
        }
        return image;
    }

    public static ImageSource GetStarfield(Tool tool)
    {
        if (!Starfields.TryGetValue(tool.LauncherAccent, out var image))
        {
            image = TintStarfield(tool.LauncherAccent);
            Starfields.Add(tool.LauncherAccent, image);
        }
        return image;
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
        if (originalStarfield == null)
        {
            originalStarfield = new FormatConvertedBitmap(LoadBitmap("LauncherStarfield.png"), PixelFormats.Bgra32, null, 0);
            originalStarfield.Freeze();
        }
        var source = originalStarfield;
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

    /// <summary>
    /// Rotate the nebula in HSV space so highlights and shadows survive the tint.
    /// The highest and lowest RGB components stay fixed in value. The hue's 60-degree
    /// sector determines their order and where the third component falls between them.
    /// </summary>
    private static int RotateHue(int original, float rotation)
    {
        var color = DrawingColor.FromArgb(original);
        int high = Math.Max(color.R, Math.Max(color.G, color.B));
        int low = Math.Min(color.R, Math.Min(color.G, color.B));
        if (high == low)
        {
            return original;
        }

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
