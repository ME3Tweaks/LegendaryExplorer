using System;
using System.Globalization;
using System.Windows.Data;

namespace Xceed.Wpf.Toolkit.Core.Converters
{
  /// <summary>
  /// Whether an enum value is the parameter (an {x:Static} value of the same enum), for a RadioButton's IsChecked or a
  /// TabItem's IsSelected. Checking or selecting sets the value to the parameter.
  /// </summary>
  public class EnumEqualityConverter : IValueConverter
  {
    public object Convert( object value, Type targetType, object parameter, CultureInfo culture )
    {
      return Equals( value, parameter );
    }

    public object ConvertBack( object value, Type targetType, object parameter, CultureInfo culture )
    {
      return value is true ? parameter : Binding.DoNothing;
    }
  }
}
