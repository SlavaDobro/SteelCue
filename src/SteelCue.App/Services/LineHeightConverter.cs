using System.Globalization;
using System.Windows.Data;

namespace SteelCue.App.Services;

/// <summary>Межстрочный интервал 1,45 от размера шрифта: текст читается легче, «воздушнее».</summary>
public sealed class LineHeightConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double size ? Math.Round(size * 1.45) : double.NaN;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
