/*************************************************************************************

   Toolkit for WPF

   Copyright (C) 2007-2018 Xceed Software Inc.

   This program is provided to you under the terms of the Microsoft Public
   License (Ms-PL) as published at http://wpftoolkit.codeplex.com/license

   For more features, controls, and fast professional support,
   pick up the Plus Edition at https://xceed.com/xceed-toolkit-plus-for-wpf/

   Stay informed: follow @datagrid on Twitter or Like http://facebook.com/datagrids

  ***********************************************************************************/

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using Xceed.Wpf.Toolkit.Primitives;

namespace Xceed.Wpf.Toolkit
{
  /// <summary>
  /// What a ColorPicker or ColorCanvas edits. Each usage sets it for the value it's bound to; nothing infers it from the color.
  /// </summary>
  public enum ColorPickerKind
  {
    /// <summary>8-bit sRGB channels (Color structs, UI colors). Edited colors are made with Color.FromArgb.</summary>
    Byte,
    /// <summary>Unbounded linear float channels (LinearColor). Edited colors are made with Color.FromScRgb, with exposure and a tonemapped preview.</summary>
    HdrFloat
  }
}

namespace Xceed.Wpf.Toolkit.Core.Utilities
{
  public static class ColorUtilities
  {
    public static readonly Dictionary<string, Color> KnownColors = GetKnownColors();

    /// <summary>
    /// Maps a linear color to how the application's viewport shows it as a lit scene color. HdrFloat pickers show this
    /// beside the color itself; without one they don't.
    /// </summary>
    public static Func<Color, Color> HdrTonemapper { get; set; }

    /// <summary>The name of the WPF color that this is, or null</summary>
    public static string GetColorName( this Color color )
    {
      return KnownColors.FirstOrDefault( kvp => kvp.Value.Equals( color ) ).Key;
    }

    /// <summary>Whether any RGB channel is outside [0, 1].</summary>
    public static bool IsHdrColor( Color color )
    {
      return color.ScR > 1f || color.ScG > 1f || color.ScB > 1f
          || color.ScR < 0f || color.ScG < 0f || color.ScB < 0f;
    }

    /// <summary>The color as a picker of the given kind edits it: quantized to bytes, or as linear floats, alpha included.</summary>
    public static Color ToKind( Color color, ColorPickerKind kind, bool usingAlphaChannel )
    {
      if( kind == ColorPickerKind.HdrFloat )
        return Color.FromScRgb( usingAlphaChannel ? color.ScA : 1f, color.ScR, color.ScG, color.ScB );

      return Color.FromArgb( usingAlphaChannel ? color.A : ( byte )255, color.R, color.G, color.B );
    }

    /// <summary>
    /// The color a swatch shows, as the saturation/value canvas and channels show it: in sRGB with channels clamped to
    /// [0, 1], or for HdrFloat with <paramref name="useSrgbPreview"/> off, its raw linear values unconverted.
    /// </summary>
    public static Color ToPreviewColor( Color color, ColorPickerKind kind, bool useSrgbPreview )
    {
      return kind == ColorPickerKind.HdrFloat && !useSrgbPreview ? ToRawLinearDisplay( color ) : color;
    }

    private static Color ToRawLinearDisplay( Color color )
    {
      static byte ToByte( float channel ) => ( byte )Math.Round( Math.Clamp( channel, 0f, 1f ) * 255f );
      return Color.FromArgb( ToByte( color.ScA ), ToByte( color.ScR ), ToByte( color.ScG ), ToByte( color.ScB ) );
    }

    public static double SrgbToLinear( double s )
    {
      if( s <= 0.0 )
        return 0.0;
      if( s <= 0.04045 )
        return s / 12.92;
      return Math.Pow( ( s + 0.055 ) / 1.055, 2.4 );
    }

    public static double LinearToSrgb( double l )
    {
      if( l <= 0.0 )
        return 0.0;
      if( l <= 0.0031308 )
        return l * 12.92;
      return 1.055 * Math.Pow( l, 1.0 / 2.4 ) - 0.055;
    }

    /// <summary>
    /// The color as text that <see cref="TryParseColor"/> reads back to the same color: #AARRGGBB (#RRGGBB without alpha)
    /// for Byte, sc#a, r, g, b (sc#r, g, b) with each float's shortest round-tripping digits for HdrFloat.
    /// </summary>
    public static string FormatColorCode( Color color, ColorPickerKind kind, bool isUsingAlphaChannel )
    {
      if( kind == ColorPickerKind.HdrFloat )
      {
        static string F( float f ) => f.ToString( CultureInfo.InvariantCulture );
        return isUsingAlphaChannel
          ? $"sc#{F( color.ScA )}, {F( color.ScR )}, {F( color.ScG )}, {F( color.ScB )}"
          : $"sc#{F( color.ScR )}, {F( color.ScG )}, {F( color.ScB )}";
      }

      return isUsingAlphaChannel
        ? $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}"
        : $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    /// <summary>
    /// Reads a color as a picker of the given kind takes it. Plain numbers mean what the kind's channels are: integer bytes
    /// for Byte, linear floats for HdrFloat. Accepted:
    /// <list type="bullet">
    /// <item>#RGB, #ARGB, #RRGGBB, #AARRGGBB</item>
    /// <item>sc#a, r, g, b or sc#r, g, b (linear floats)</item>
    /// <item>rgb(r, g, b) or rgba(r, g, b, a), with byte r, g, b and a in [0, 1]</item>
    /// <item>(R=…, G=…, B=…[, A=…]), as Unreal writes Color and LinearColor structs</item>
    /// <item>r, g, b[, a], optionally in parentheses or brackets</item>
    /// <item>a named WPF color</item>
    /// </list>
    /// Values that aren't finite, or bytes outside 0-255, aren't read. The result is converted to the kind (see <see cref="ToKind"/>).
    /// </summary>
    public static bool TryParseColor( string input, ColorPickerKind kind, bool usingAlphaChannel, out Color color )
    {
      color = default;
      if( string.IsNullOrWhiteSpace( input ) )
        return false;

      string text = input.Trim();
      Color parsed;
      bool ok;
      if( text.StartsWith( "sc#", StringComparison.OrdinalIgnoreCase ) )
        ok = TryParseScRgb( text.Substring( 3 ), out parsed );
      else if( text.StartsWith( "#", StringComparison.Ordinal ) )
        ok = TryParseHex( text.Substring( 1 ), out parsed );
      else if( text.StartsWith( "rgb", StringComparison.OrdinalIgnoreCase ) )
        ok = TryParseCss( text, out parsed );
      else if( TryFindKnownColor( text, out parsed ) )
        ok = true;
      else
        ok = TryParseChannels( text, kind, out parsed );

      if( !ok )
        return false;

      color = ToKind( parsed, kind, usingAlphaChannel );
      return true;
    }

    private static bool TryParseScRgb( string body, out Color color )
    {
      color = default;
      string[] parts = SplitList( body );
      if( parts.Length is not ( 3 or 4 ) )
        return false;

      var values = new float[ parts.Length ];
      for( int i = 0; i < parts.Length; i++ )
      {
        if( !TryParseFloat( parts[ i ], out values[ i ] ) )
          return false;
      }

      color = parts.Length == 4
        ? Color.FromScRgb( values[ 0 ], values[ 1 ], values[ 2 ], values[ 3 ] )
        : Color.FromScRgb( 1f, values[ 0 ], values[ 1 ], values[ 2 ] );
      return true;
    }

    private static bool TryParseHex( string digits, out Color color )
    {
      color = default;
      if( digits.Length is not ( 3 or 4 or 6 or 8 ) || !digits.All( Uri.IsHexDigit ) )
        return false;

      bool shortForm = digits.Length <= 4;
      int channels = shortForm ? digits.Length : digits.Length / 2;
      var bytes = new byte[ channels ];
      for( int i = 0; i < channels; i++ )
      {
        bytes[ i ] = shortForm
          ? ( byte )( Convert.ToByte( digits.Substring( i, 1 ), 16 ) * 17 )
          : Convert.ToByte( digits.Substring( i * 2, 2 ), 16 );
      }

      color = channels == 4
        ? Color.FromArgb( bytes[ 0 ], bytes[ 1 ], bytes[ 2 ], bytes[ 3 ] )
        : Color.FromRgb( bytes[ 0 ], bytes[ 1 ], bytes[ 2 ] );
      return true;
    }

    private static bool TryParseCss( string text, out Color color )
    {
      color = default;
      bool hasAlpha = text.StartsWith( "rgba(", StringComparison.OrdinalIgnoreCase );
      int open = hasAlpha ? 4 : 3;
      if( !hasAlpha && !text.StartsWith( "rgb(", StringComparison.OrdinalIgnoreCase ) || !text.EndsWith( ")", StringComparison.Ordinal ) )
        return false;

      string[] parts = SplitList( text.Substring( open + 1, text.Length - open - 2 ) );
      if( parts.Length != ( hasAlpha ? 4 : 3 )
       || !TryParseByte( parts[ 0 ], out byte r ) || !TryParseByte( parts[ 1 ], out byte g ) || !TryParseByte( parts[ 2 ], out byte b ) )
        return false;

      byte a = 255;
      if( hasAlpha )
      {
        if( !TryParseFloat( parts[ 3 ], out float alpha ) || alpha < 0f || alpha > 1f )
          return false;
        a = ( byte )Math.Round( alpha * 255f );
      }

      color = Color.FromArgb( a, r, g, b );
      return true;
    }

    private static bool TryFindKnownColor( string name, out Color color )
    {
      return KnownColors.TryGetValue( name, out color );
    }

    /// <summary>(R=…, G=…, B=…[, A=…]) in any order, or r, g, b[, a]; bytes for Byte, floats for HdrFloat.</summary>
    private static bool TryParseChannels( string text, ColorPickerKind kind, out Color color )
    {
      color = default;
      if( text.Length >= 2 && ( text[ 0 ] == '(' && text[ ^1 ] == ')' || text[ 0 ] == '[' && text[ ^1 ] == ']' ) )
        text = text.Substring( 1, text.Length - 2 );

      string[] parts = SplitList( text );
      if( parts.Length is not ( 3 or 4 ) )
        return false;

      // Index 0-3 is R, G, B, A
      var values = new string[ 4 ];
      bool keyed = parts[ 0 ].Contains( '=' );
      for( int i = 0; i < parts.Length; i++ )
      {
        int slot = i;
        string value = parts[ i ];
        if( keyed )
        {
          int eq = value.IndexOf( '=' );
          if( eq < 0 )
            return false;
          slot = value.Substring( 0, eq ).Trim().ToUpperInvariant() switch
          {
            "R" => 0,
            "G" => 1,
            "B" => 2,
            "A" => 3,
            _ => -1
          };
          value = value.Substring( eq + 1 );
        }
        else if( value.Contains( '=' ) )
        {
          return false;
        }

        if( slot < 0 || values[ slot ] != null )
          return false;
        values[ slot ] = value.Trim();
      }

      if( values[ 0 ] == null || values[ 1 ] == null || values[ 2 ] == null )
        return false;

      if( kind == ColorPickerKind.HdrFloat )
      {
        float a = 1f;
        if( !TryParseFloat( values[ 0 ], out float r ) || !TryParseFloat( values[ 1 ], out float g ) || !TryParseFloat( values[ 2 ], out float b )
         || values[ 3 ] != null && !TryParseFloat( values[ 3 ], out a ) )
          return false;
        color = Color.FromScRgb( a, r, g, b );
        return true;
      }

      byte byteA = 255;
      if( !TryParseByte( values[ 0 ], out byte byteR ) || !TryParseByte( values[ 1 ], out byte byteG ) || !TryParseByte( values[ 2 ], out byte byteB )
       || values[ 3 ] != null && !TryParseByte( values[ 3 ], out byteA ) )
        return false;
      color = Color.FromArgb( byteA, byteR, byteG, byteB );
      return true;
    }

    private static string[] SplitList( string text ) => text.Split( ',' ).Select( part => part.Trim() ).ToArray();

    private static bool TryParseFloat( string text, out float value )
    {
      return float.TryParse( text, NumberStyles.Float, CultureInfo.InvariantCulture, out value ) && float.IsFinite( value );
    }

    private static bool TryParseByte( string text, out byte value )
    {
      return byte.TryParse( text, NumberStyles.None, CultureInfo.InvariantCulture, out value );
    }

    private static Dictionary<string, Color> GetKnownColors()
    {
      var colorProperties = typeof( Colors ).GetProperties( BindingFlags.Static | BindingFlags.Public );
      return colorProperties.ToDictionary( p => p.Name, p => ( Color )p.GetValue( null, null ), StringComparer.OrdinalIgnoreCase );
    }

    /// <summary>
    /// Converts an 8-bit RGB color to an HSV color.
    /// </summary>
    internal static HsvColor ConvertRgbToHsv( int r, int g, int b )
    {
      return ConvertRgbFloatToHsv( r / 255.0, g / 255.0, b / 255.0 );
    }

    /// <summary>
    /// Converts a normalized [0, 1] RGB color to HSV without 8-bit quantization.
    /// </summary>
    internal static HsvColor ConvertRgbFloatToHsv( double r, double g, double b )
    {
      r = Math.Clamp( r, 0.0, 1.0 );
      g = Math.Clamp( g, 0.0, 1.0 );
      b = Math.Clamp( b, 0.0, 1.0 );

      double min = Math.Min( Math.Min( r, g ), b );
      double v = Math.Max( Math.Max( r, g ), b );
      double delta = v - min;

      double s = v <= 1e-12 ? 0.0 : delta / v;
      double h = 0.0;

      if( delta > 1e-12 )
      {
        if( Math.Abs( r - v ) < 1e-12 )
          h = ( g - b ) / delta;
        else if( Math.Abs( g - v ) < 1e-12 )
          h = 2.0 + ( b - r ) / delta;
        else
          h = 4.0 + ( r - g ) / delta;

        h *= 60.0;
        if( h < 0.0 )
          h += 360.0;
      }

      return new HsvColor( h, s, v );
    }

    /// <summary>
    /// Converts HSV to normalized [0, 1] RGB floats.
    /// </summary>
    public static (double R, double G, double B) ConvertHsvToRgbFloat( double h, double s, double v )
    {
      s = Math.Clamp( s, 0.0, 1.0 );
      v = Math.Clamp( v, 0.0, 1.0 );

      if( s <= 0.0 )
        return (v, v, v);

      h %= 360.0;
      if( h < 0.0 )
        h += 360.0;

      double sector = h / 60.0;
      int i = ( int )Math.Truncate( sector );
      double f = sector - i;

      double p = v * ( 1.0 - s );
      double q = v * ( 1.0 - ( s * f ) );
      double t = v * ( 1.0 - ( s * ( 1.0 - f ) ) );

      return i switch
      {
        0 => (v, t, p),
        1 => (q, v, p),
        2 => (p, v, t),
        3 => (p, q, v),
        4 => (t, p, v),
        _ => (v, p, q)
      };
    }

    /// <summary>
    /// Converts an HSV color to an 8-bit sRGB Color.
    /// </summary>
    public static Color ConvertHsvToRgb( double h, double s, double v )
    {
      var (r, g, b) = ConvertHsvToRgbFloat( h, s, v );
      return Color.FromRgb( ( byte )Math.Round( r * 255.0 ), ( byte )Math.Round( g * 255.0 ), ( byte )Math.Round( b * 255.0 ) );
    }

    /// <summary>
    /// Splits a color into the HSV the saturation/value canvas and hue slider show, and for HdrFloat an exposure (EV): the
    /// base-2 log of its brightest channel when that's over 1. HdrFloat colors are read in sRGB, or with
    /// <paramref name="useSrgbPreview"/> off, as their raw linear values. HSV has no negative channels, so they read as 0:
    /// an edit made in HSV makes a color without them (exposure changes scale the color instead, keeping them). Channels
    /// that aren't finite read as 0 too, so an HSV edit doesn't spread a NaN in the data to the other channels.
    /// </summary>
    internal static (double H, double S, double V, double Exposure, bool HasHue, bool HasSaturation) DecomposeColor(
      Color color,
      ColorPickerKind kind,
      bool useSrgbPreview )
    {
      if( kind == ColorPickerKind.Byte )
      {
        var sdrHsv = ConvertRgbToHsv( color.R, color.G, color.B );
        bool hasSat = sdrHsv.V > 1e-4;
        return (sdrHsv.H, sdrHsv.S, sdrHsv.V, 0.0, hasSat && sdrHsv.S > 1e-4, hasSat);
      }

      // Not Math.Max( 0, c ), which keeps NaN
      static double Readable( float c ) => float.IsFinite( c ) && c > 0f ? c : 0.0;
      double lr = Readable( color.ScR );
      double lg = Readable( color.ScG );
      double lb = Readable( color.ScB );
      double maxLin = Math.Max( lr, Math.Max( lg, lb ) );

      double exposure = 0.0;
      if( maxLin > 1.0 )
      {
        exposure = Math.Log2( maxLin );
        lr /= maxLin;
        lg /= maxLin;
        lb /= maxLin;
      }

      var hsv = useSrgbPreview
        ? ConvertRgbFloatToHsv( LinearToSrgb( lr ), LinearToSrgb( lg ), LinearToSrgb( lb ) )
        : ConvertRgbFloatToHsv( lr, lg, lb );
      bool hasSaturation = hsv.V > 1e-4;
      return (hsv.H, hsv.S, hsv.V, exposure, hasSaturation && hsv.S > 1e-4, hasSaturation);
    }

    /// <summary>
    /// The inverse of <see cref="DecomposeColor"/>: a Color.FromArgb color for Byte, a Color.FromScRgb color scaled by
    /// 2^exposure for HdrFloat.
    /// </summary>
    internal static Color ComposeColor( double h, double s, double v, double exposure, float alpha, ColorPickerKind kind, bool useSrgbPreview )
    {
      var (dr, dg, db) = ConvertHsvToRgbFloat( h, s, v );

      if( kind == ColorPickerKind.Byte )
      {
        return Color.FromArgb(
          ( byte )Math.Round( Math.Clamp( alpha, 0f, 1f ) * 255f ),
          ( byte )Math.Round( dr * 255.0 ),
          ( byte )Math.Round( dg * 255.0 ),
          ( byte )Math.Round( db * 255.0 ) );
      }

      double mult = Math.Pow( 2.0, exposure );
      double lr = useSrgbPreview ? SrgbToLinear( dr ) : dr;
      double lg = useSrgbPreview ? SrgbToLinear( dg ) : dg;
      double lb = useSrgbPreview ? SrgbToLinear( db ) : db;
      return Color.FromScRgb( alpha, ( float )( lr * mult ), ( float )( lg * mult ), ( float )( lb * mult ) );
    }

    /// <summary>
    /// Generates a list of colors with hues ranging from 0 to 360 and a saturation and value of 1.
    /// </summary>
    public static List<Color> GenerateHsvSpectrum()
    {
      var colorsList = new List<Color>();
      int hStep = 60;

      for( int h = 0; h < 360; h += hStep )
      {
        colorsList.Add( ConvertHsvToRgb( h, 1, 1 ) );
      }

      colorsList.Add( ConvertHsvToRgb( 0, 1, 1 ) );

      return colorsList;
    }

    /// <summary>
    /// Creates a horizontal or vertical rainbow HSV spectrum gradient brush.
    /// </summary>
    public static LinearGradientBrush CreateHsvSpectrumBrush( bool vertical )
    {
      var brush = new LinearGradientBrush
      {
        StartPoint = vertical ? new Point( 0.5, 0 ) : new Point( 0, 0.5 ),
        EndPoint = vertical ? new Point( 0.5, 1 ) : new Point( 1, 0.5 ),
        ColorInterpolationMode = ColorInterpolationMode.SRgbLinearInterpolation
      };

      var colors = GenerateHsvSpectrum();
      double step = 1.0 / ( colors.Count - 1 );
      for( int i = 0; i < colors.Count; i++ )
      {
        brush.GradientStops.Add( new GradientStop( colors[ i ], i == colors.Count - 1 ? 1.0 : i * step ) );
      }
      brush.Freeze();
      return brush;
    }

    /// <summary>
    /// A frozen checkerboard tile of two <paramref name="cell"/>-sized squares of each brush, for showing alpha. Unfrozen
    /// brushes are copied, as freezing the tile would freeze them too (theme resources, say).
    /// </summary>
    internal static DrawingBrush CreateCheckerBrush( Brush light, Brush dark, double cell )
    {
      static Brush Frozen( Brush brush ) => brush == null || brush.IsFrozen ? brush : brush.CloneCurrentValue();
      light = Frozen( light );
      dark = Frozen( dark );

      var group = new DrawingGroup();
      group.Children.Add( new GeometryDrawing( light ?? Brushes.White, null, new RectangleGeometry( new Rect( 0, 0, cell * 2, cell * 2 ) ) ) );

      var darkGeo = new GeometryGroup();
      darkGeo.Children.Add( new RectangleGeometry( new Rect( 0, 0, cell, cell ) ) );
      darkGeo.Children.Add( new RectangleGeometry( new Rect( cell, cell, cell, cell ) ) );
      group.Children.Add( new GeometryDrawing( dark ?? Brushes.LightGray, null, darkGeo ) );

      var brush = new DrawingBrush( group )
      {
        Viewport = new Rect( 0, 0, cell * 2, cell * 2 ),
        ViewportUnits = BrushMappingMode.Absolute,
        TileMode = TileMode.Tile
      };
      if( brush.CanFreeze )
        brush.Freeze();
      return brush;
    }
  }
}
