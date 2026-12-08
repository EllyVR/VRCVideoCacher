using System.Globalization;
using Avalonia.Data.Converters;

namespace VRCVideoCacher.Converters;

public class IsOfTypeConverter : IValueConverter
{
    public static readonly IsOfTypeConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is not null && parameter is Type type && type.IsInstanceOfType(value);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}
