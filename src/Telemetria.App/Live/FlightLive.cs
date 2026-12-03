using System.Threading.Channels;
using Telemetria.Core.Buffers;
using Telemetria.Core.Protocol;

namespace Telemetria.App.Live;

/// <summary>Séries exibidas na aba Voo.</summary>
public enum FlightSeries
{
    Altitude, VerticalSpeed, Pressure, Temperature,
    AccX, AccY, AccZ, AccNorm, GyrX, GyrY, GyrZ,
}

/// <summary>
/// CONSUMIDOR do pipeline de voo (thread da UI): drena o canal a cada tick e mantém
/// as janelas deslizantes de cada grandeza, a última amostra e os valores derivados
/// (velocidade vertical, altitude máxima, taxa medida).
/// </summary>
/// <remarks>
/// O quadro chega a 25 Hz (período de aquisição de 40 ms no firmware), então a janela
/// de 60 s tem 1.500 pontos: cabe inteira no gráfico, sem decimação. O eixo de tempo
/// vem do <c>t_ms</c> do foguete, não da chegada no PC.
/// </remarks>
public sealed class FlightLive
{
    public const double WindowSeconds = 60;
    public const int Capacity = 4096;            // folga para taxas acima de 25 Hz
    private const double SpeedSpanS = 1.0;       // base da derivada da altitude (σ do barômetro ≈ 0,3 m)

    private readonly RingBuffer<float>[] _series =
        Enumerable.Range(0, Enum.GetValues<FlightSeries>().Length).Select(_ => new RingBuffer<float>(Capacity)).ToArray();
    private readonly RingBuffer<double> _time = new(Capacity);
    private float[] _work = new float[Capacity];
    private double[] _workT = new double[Capacity];

    private long _rateCountAtMark;
    private DateTime _rateMarkUtc = DateTime.UtcNow;

    public FlightSample? Last { get; private set; }
    public DateTime LastArrivalUtc { get; private set; }
    public long Received { get; private set; }
    public double MaxAltitudeM { get; private set; } = double.NegativeInfinity;
    public double VerticalSpeedMs { get; private set; }
    public double MeasuredRateHz { get; private set; }

    public bool IsLive => Last != null && (DateTime.UtcNow - LastArrivalUtc).TotalSeconds < 1.0;

    public void Clear()
    {
        foreach (var r in _series) r.Clear();
        _time.Clear();
        Last = null;
        Received = 0;
        MaxAltitudeM = double.NegativeInfinity;
        VerticalSpeedMs = 0;
        MeasuredRateHz = 0;
        _rateCountAtMark = 0;
        _rateMarkUtc = DateTime.UtcNow;
    }

    public void ResetMaxAltitude() => MaxAltitudeM = Last?.AltitudeM ?? double.NegativeInfinity;

    public int Drain(ChannelReader<FlightSample> reader)
    {
        int n = 0;
        while (reader.TryRead(out var s))
        {
            // O foguete reiniciou (t_ms voltou): recomeça a janela para não cruzar os eixos.
            if (Last is { } prev && s.TMs < prev.TMs) { foreach (var r in _series) r.Clear(); _time.Clear(); }

            double t = s.TimeSeconds;
            _time.Add(t);
            Add(FlightSeries.Altitude, s.AltitudeM);
            Add(FlightSeries.Pressure, s.PressureHPa);
            Add(FlightSeries.Temperature, s.TemperatureC);
            Add(FlightSeries.AccX, s.AccXG);
            Add(FlightSeries.AccY, s.AccYG);
            Add(FlightSeries.AccZ, s.AccZG);
            Add(FlightSeries.AccNorm, s.AccNormG);
            Add(FlightSeries.GyrX, s.GyrXDps);
            Add(FlightSeries.GyrY, s.GyrYDps);
            Add(FlightSeries.GyrZ, s.GyrZDps);

            VerticalSpeedMs = ComputeVerticalSpeed();
            Add(FlightSeries.VerticalSpeed, VerticalSpeedMs);
            if (s.BaroOk) MaxAltitudeM = Math.Max(MaxAltitudeM, s.AltitudeM);

            Last = s;
            Received++;
            n++;
        }

        var now = DateTime.UtcNow;
        if (n > 0) LastArrivalUtc = now;
        double dt = (now - _rateMarkUtc).TotalSeconds;
        if (dt >= 1.0)
        {
            MeasuredRateHz = (Received - _rateCountAtMark) / dt;
            _rateCountAtMark = Received;
            _rateMarkUtc = now;
        }
        return n;
    }

    /// <summary>
    /// Copia a janela de uma série para o gráfico: <paramref name="xs"/> em segundos relativos
    /// ao quadro mais recente (−60 … 0) e <paramref name="ys"/>. Retorna o número de pontos.
    /// </summary>
    public int Render(FlightSeries series, double[] xs, double[] ys)
    {
        var ring = _series[(int)series];
        int n = Math.Min(ring.Count, _time.Count);
        if (n < 2) return 0;
        n = ring.CopyLatest(n, _work);
        _time.CopyLatest(n, _workT);
        double tEnd = _workT[n - 1];
        int start = 0;
        while (start < n - 2 && tEnd - _workT[start] > WindowSeconds) start++;
        int m = 0;
        for (int i = start; i < n && m < xs.Length; i++, m++)
        {
            xs[m] = _workT[i] - tEnd;
            ys[m] = _work[i];
        }
        return m;
    }

    private void Add(FlightSeries s, double v) => _series[(int)s].Add((float)v);

    /// <summary>
    /// Derivada da altitude em cerca de 1 s, medida pelo relógio do foguete: vale para os 25 Hz
    /// da USB e para os ~4 Hz do rádio.
    /// </summary>
    private double ComputeVerticalSpeed()
    {
        var alt = _series[(int)FlightSeries.Altitude];
        int n = Math.Min(Math.Min(alt.Count, _time.Count), 256);
        if (n < 2) return 0;
        alt.CopyLatest(n, _work);
        _time.CopyLatest(n, _workT);
        for (int i = n - 2; i >= 0; i--)
        {
            double dt = _workT[n - 1] - _workT[i];
            if (dt >= SpeedSpanS - 1e-6) return (_work[n - 1] - _work[i]) / dt;
        }
        return 0;
    }
}
