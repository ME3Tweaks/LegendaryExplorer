using System;
using Color = System.Windows.Media.Color;

namespace LegendaryExplorer.Tools.LevelEditor.Scene3D;

/// <summary>
/// The tonemapping LevelEditorShader.hlsl's PSMainResolve gives game-shaded pixels, for showing linear colors in WPF as the
/// viewport shows them. Keep the two the same.
/// </summary>
public static class FilmicTonemap
{
    //LE3 looks up sceneColor * 0.0616082214 in a LUT generated from the filmic curve, so the LUT spans [0, 16.23]
    private const double WhitePoint = 1 / 0.0616082214;
    //The shader's GAMMA
    private const double Gamma = 2.2;
    private static readonly double WhiteScale = FilmicCurve(WhitePoint);

    //John Hable's filmic curve, with LE3's parameters (BioEngine.ini [FilmicTonemappingLUT])
    private static double FilmicCurve(double x)
    {
        const double a = 0.6;   //ShoulderStrength
        const double b = 0.1;   //LinearStrength
        const double c = 0.3;   //LinearAngle
        const double d = 0.2;   //ToeStrength
        const double e = 0.025; //ToeNumerator
        const double f = 0.16;  //ToeDenominator
        return (x * (a * x + c * b) + d * e) / (x * (a * x + b) + d * f) - e / f;
    }

    /// <summary>The display color of a linear color, with its alpha kept</summary>
    public static Color ToDisplayColor(Color linear)
    {
        static byte Channel(float channel)
        {
            double tonemapped = Math.Clamp(FilmicCurve(Math.Clamp(channel, 0, WhitePoint)) / WhiteScale, 0, 1);
            return (byte)Math.Round(Math.Pow(tonemapped, 1 / Gamma) * 255);
        }

        return Color.FromArgb(linear.A, Channel(linear.ScR), Channel(linear.ScG), Channel(linear.ScB));
    }
}
