using System.Globalization;
#if VPET_AVALONIA
using Avalonia.Data.Converters;
#else
using System.Windows.Data;
#endif

namespace VPetLLM.Utils.UI
{
#if !VPET_AVALONIA
    [ValueConversion(typeof(bool), typeof(bool))]
#endif
    public class BoolInverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is bool boolValue)
            {
                return !boolValue;
            }
            return value;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is bool boolValue)
            {
                return !boolValue;
            }
            return value;
        }
    }
}