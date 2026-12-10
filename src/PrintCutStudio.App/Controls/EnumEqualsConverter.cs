using System.Globalization;
using System.Windows.Data;

namespace PrintCutStudio.App.Controls;

/// <summary>
/// Two-way enum equality converter for binding a group of RadioButtons directly to an enum property.
/// </summary>
public sealed class EnumEqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value != null && parameter != null && Equals(value, parameter);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true && parameter != null ? parameter : Binding.DoNothing;
}
