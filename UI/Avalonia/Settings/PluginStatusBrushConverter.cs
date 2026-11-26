using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using VPetLLM.Core.Services;

namespace VPetLLM.UI.Windows;

internal sealed class PluginStatusBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not UnifiedPluginItem item)
            return Brushes.Transparent;

        return SolidColorBrush.Parse(!item.IsLocal ? "#718096"
            : item.IsFailed ? "#E53E3E"
            : !item.IsEnabled ? "#A0AEC0"
            : "#38B2AC");
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
