using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using Xceed.Wpf.Toolkit.Core.Utilities;

namespace Xceed.Wpf.Toolkit.Core.Converters
{
  /// <summary>
  /// A swatch's brush, showing its color as the picker showing it would show the color once picked
  /// (see <see cref="ColorUtilities.ToPreviewColor"/>). Values: the color, the picker's Kind and UseSrgbPreview.
  /// </summary>
  public class ColorPreviewBrushConverter : IMultiValueConverter
  {
    public object Convert( object[] values, Type targetType, object parameter, CultureInfo culture )
    {
      if( values.Length != 3 || values[ 0 ] is not Color color || values[ 1 ] is not ColorPickerKind kind || values[ 2 ] is not bool useSrgbPreview )
        return Brushes.Transparent;

      var brush = new SolidColorBrush( ColorUtilities.ToPreviewColor( ColorUtilities.ToKind( color, kind, usingAlphaChannel: true ), kind, useSrgbPreview ) );
      brush.Freeze();
      return brush;
    }

    public object[] ConvertBack( object value, Type[] targetTypes, object parameter, CultureInfo culture )
    {
      throw new NotSupportedException();
    }
  }
}
