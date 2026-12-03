namespace Telemetria.Core.Persistence;

/// <summary>Sessão de voo carregada do banco para o replay, já em unidades de engenharia.</summary>
public sealed class FlightHistory
{
    /// <summary>Base de tempo da derivada da altitude (σ do barômetro ≈ 0,3 m).</summary>
    public const double SpeedSpanS = 1.0;

    private int _speedStart;

    public List<double> TimeS { get; } = new();
    public List<double> AltitudeM { get; } = new();
    public List<double> VerticalSpeedMs { get; } = new();
    public List<double> AccNormG { get; } = new();
    public List<double> PressureHPa { get; } = new();
    public List<double> TemperatureC { get; } = new();

    public int Count => TimeS.Count;
    public double DurationS => Count == 0 ? 0 : TimeS[^1];

    /// <summary>Maior altitude entre os quadros com barômetro válido; NaN se não houver nenhum.</summary>
    public double MaxAltitudeM { get; private set; } = double.NaN;

    public void Add(double t, double altM, double accG, double pressHPa, double tempC, bool baroOk)
    {
        TimeS.Add(t);
        AltitudeM.Add(altM);
        AccNormG.Add(accG);
        PressureHPa.Add(pressHPa);
        TemperatureC.Add(tempC);
        if (baroOk && !(altM <= MaxAltitudeM)) MaxAltitudeM = altM;

        // Amostra mais recente que já está a pelo menos SpeedSpanS da atual.
        while (_speedStart + 1 < Count && t - TimeS[_speedStart + 1] >= SpeedSpanS - 1e-6) _speedStart++;
        double dt = t - TimeS[_speedStart];
        VerticalSpeedMs.Add(dt >= SpeedSpanS - 1e-6 ? (altM - AltitudeM[_speedStart]) / dt : 0);
    }

    /// <summary>Índices [início, fim) dos quadros com tempo em [from, to].</summary>
    public (int Start, int End) Window(double from, double to)
    {
        int a = TimeS.BinarySearch(from), b = TimeS.BinarySearch(to);
        if (a < 0) a = ~a;
        b = b < 0 ? ~b : b + 1;
        return (a, Math.Max(a, b));
    }
}
