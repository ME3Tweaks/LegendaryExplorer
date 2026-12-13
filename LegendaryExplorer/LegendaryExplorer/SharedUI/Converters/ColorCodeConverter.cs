using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorer.SharedUI.Converters
{
    [ValueConversion(typeof(Property), typeof(Color))]
    public class ColorCodeConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value != null)
            {
                return (Color)new ColorConverter().ConvertFromString(null, CultureInfo.InvariantCulture, (string)value);
            }
            return Color.FromRgb(0, 0, 0);
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return ((Color)value).ToString(CultureInfo.InvariantCulture);
        }
    }
}
