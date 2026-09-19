using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Telemetria.App.ViewModels;

namespace Telemetria.App.Converters;

internal static class Brushes2
{
    public static Brush Get(string key) => (Brush)Application.Current.Resources[key];
}

/// <summary>LedState → cor do LED.</summary>
public sealed class LedBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value switch
        {
            LedState.Normal => Brushes2.Get("StateNormal"),
            LedState.Alarme => Brushes2.Get("StateAlarm"),
            LedState.Saturado => Brushes2.Get("StateWarn"),
            _ => Brushes2.Get("StateOff"),
        };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>true (valor fora do limite) → fundo de alarme; false → transparente.</summary>
public sealed class AlarmBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Brushes2.Get("StateAlarmBg") : Brushes.Transparent;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>true (mensagem de erro) → vermelho; false → cor de cabeçalho.</summary>
public sealed class ErrorBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Brushes2.Get("StateAlarm") : Brushes2.Get("HeaderBg");

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Formata números com o formato passado em ConverterParameter (ex.: "N3").</summary>
public sealed class DoubleFormatConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        string fmt = parameter as string ?? "N2";
        return value switch
        {
            double d when double.IsInfinity(d) || double.IsNaN(d) => "—",
            double d => d.ToString(fmt, culture),
            float f => f.ToString(fmt, culture),
            IFormattable f => f.ToString(fmt, culture),
            _ => value?.ToString() ?? "",
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
