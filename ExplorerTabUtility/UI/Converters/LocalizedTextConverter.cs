using System;
using System.Windows;
using System.Windows.Data;
using System.Globalization;
using ExplorerTabUtility.Helpers;

namespace ExplorerTabUtility.UI.Converters;

/// <summary>
/// Name of an enum value in the current language (text "Type.Value"), with the parameter "Description" its
/// description ("Type.Value.Description"). Other values are converted with ToString().
/// The second value must be bound to <see cref="Localizer.Version"/>, it only refreshes the text.
/// </summary>
public class LocalizedTextConverter : IMultiValueConverter
{
    public object? Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        var value = values[0];
        if (value == null || value == DependencyProperty.UnsetValue) return null;
        if (value is not Enum) return value.ToString();

        var key = $"{value.GetType().Name}.{value}";
        return parameter is "Description" ? Localizer.Find($"{key}.Description") : Localizer.Get(key);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
