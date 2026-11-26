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

/// <summary>Fase de voo → cor do indicador de estado (aba Voo).</summary>
public sealed class FlightStateBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value switch
        {
            Telemetria.Core.Protocol.FlightState.Subida => Brushes2.Get("StateAlarm"),
            Telemetria.Core.Protocol.FlightState.Descida => Brushes2.Get("StateWarn"),
            Telemetria.Core.Protocol.FlightState.Pousado => Brushes2.Get("StateNormal"),
            _ => Brushes2.Get("Muted"),
        };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Flag de sensor → cor do LED. Com ConverterParameter="falha", true é uma condição
/// anormal (reset por watchdog, rádio reiniciado) e acende em vermelho.
/// </summary>
public sealed class FlagBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool on = value is true;
        if (parameter as string == "falha") return on ? Brushes2.Get("StateAlarm") : Brushes2.Get("StateOff");
        return on ? Brushes2.Get("StateNormal") : Brushes2.Get("StateOff");
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Origem de dados → nome exibido na Configuração.</summary>
public sealed class SourceKindNameConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value switch
        {
            Telemetria.App.Services.SourceKind.Simulador => "Nós DevKit — simulador (24 B)",
            Telemetria.App.Services.SourceKind.Serial => "Nós DevKit — serial (24 B)",
            Telemetria.App.Services.SourceKind.FogueteSerial => "Foguete — USB/serial (57 B)",
            Telemetria.App.Services.SourceKind.FogueteSimulador => "Foguete — simulador de voo (57 B)",
            _ => value?.ToString() ?? "",
        };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
