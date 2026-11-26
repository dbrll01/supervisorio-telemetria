using System.Diagnostics;
using Telemetria.Core.Protocol;

namespace Telemetria.Core.Acquisition;

/// <summary>
/// Gera quadros de voo de 57 bytes a 25 Hz com um perfil simples de foguete
/// experimental: 5 s na rampa, 1,5 s de queima a ~8 g, subida balística até o
/// apogeu, descida de paraquedas a 8 m/s e pouso. Modo demonstração da aba Voo.
/// </summary>
/// <remarks>
/// A física é deliberadamente simples (sem arrasto na subida); o que importa é
/// exercitar o caminho inteiro — quadro binário, CRC, parser, banco e tela — com
/// valores coerentes entre si (pressão ↔ altitude, fases de voo, GNSS).
/// </remarks>
public sealed class FlightSimulator
{
    public const double RateHz = 25;
    private const double G = 9.80665;
    private const double P0 = 93_275;            // Pa (altitude de Telêmaco Borba, ~770 m)
    private const double PadSeconds = 5, BurnSeconds = 1.5, BurnAccel = 7 * G, DescentRate = 8;
    private const int LatE7Pad = -243_250_000, LonE7Pad = -506_150_000;

    private readonly Random _rng = new(1234);
    private uint _seq;
    private double _t, _alt, _vel, _maxAlt;
    private FlightState _state = FlightState.Solo;

    public double ElapsedSeconds => _t;

    /// <summary>Gera o próximo quadro em <paramref name="dest"/> (57 bytes) e avança 40 ms.</summary>
    public int NextFrame(Span<byte> dest)
    {
        double dt = 1 / RateHz, accZ = G; // parado: o acelerômetro mede +1 g
        double tf = _t - PadSeconds;
        if (tf >= 0 && tf < BurnSeconds) { _vel += (BurnAccel - G) * dt; accZ = BurnAccel; }
        else if (tf >= BurnSeconds && _vel > -DescentRate && _state != FlightState.Pousado)
        {
            _vel -= G * dt; accZ = 0;                         // queda livre até abrir o paraquedas
            if (_vel < -DescentRate) _vel = -DescentRate;
        }
        else if (_state == FlightState.Descida) accZ = G;      // descida estável no paraquedas

        _alt = Math.Max(0, _alt + _vel * dt);
        if (_alt == 0 && tf > BurnSeconds) { _vel = 0; accZ = G; }
        _maxAlt = Math.Max(_maxAlt, _alt);

        _state = _state switch
        {
            FlightState.Solo when _alt > 20 || accZ > 3 * G => FlightState.Subida,
            FlightState.Subida when _alt < _maxAlt - 5 => FlightState.Descida,
            FlightState.Descida when _alt <= 0.5 => FlightState.Pousado,
            var unchanged => unchanged,
        };

        double altMeas = _alt + Noise(0.25);
        double p = P0 * Math.Pow(1 - altMeas / 44_330.0, 5.255);
        double drift = Math.Min(_t, 120) * 0.08;               // deriva lateral com o vento (m)
        int lat = LatE7Pad + (int)(drift / 111_320.0 * 1e7);
        bool gnss = _t > 2;

        var s = new FlightSample(
            Id: FlightFrameCodec.SystemId, Seq: _seq++, TMs: (uint)(_t * 1000),
            AccX: Lsb(Noise(0.03) * G), AccY: Lsb(Noise(0.03) * G), AccZ: Lsb(accZ + Noise(0.05) * G),
            GyrX: (short)(Noise(1.5) * 16.4), GyrY: (short)(Noise(1.5) * 16.4), GyrZ: (short)((_state == FlightState.Subida ? 90 : 0) * 16.4 + Noise(2) * 16.4),
            MagX: (short)(150 + Noise(3)), MagY: (short)(-40 + Noise(3)), MagZ: (short)(-260 + Noise(3)),
            PressCPa: (uint)(p * 100), TempC100: (short)((25.0 - altMeas * 0.0065 + Noise(0.05)) * 100),
            AltBaroCm: (int)(altMeas * 100),
            LatE7: gnss ? lat : 0, LonE7: gnss ? LonE7Pad : 0, AltGnssCm: gnss ? (int)((770 + _alt + Noise(2)) * 100) : 0,
            Gnss: (byte)(gnss ? (1 << 6) | 9 : 0), DistHCm: gnss ? (uint)(drift * 100) : 0,
            Flags: (byte)((byte)_state | FlightSample.FlagBaroOk | FlightSample.FlagImuOk | FlightSample.FlagMagOk
                          | (gnss ? FlightSample.FlagGnssOk : 0)),
            TPcUnixMs: 0);
        FlightFrameCodec.Encode(s, dest);
        _t += dt;
        return FlightFrameCodec.FrameSize;
    }

    private static short Lsb(double accMs2) => (short)Math.Clamp(accMs2 / G * FlightSample.AccLsbPerG, short.MinValue, short.MaxValue);

    private double Noise(double sigma)
    {
        double u1 = 1 - _rng.NextDouble(), u2 = _rng.NextDouble();
        return sigma * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }
}

/// <summary>Fonte simulada de quadros de voo em tempo real (modo demonstração).</summary>
public sealed class SimulatedFlightSource : ITelemetrySource
{
    private readonly FlightSimulator _sim = new();
    private readonly Stopwatch _clock = new();
    private readonly byte[] _pending = new byte[1 << 14];
    private int _pendingStart, _pendingEnd;

    public string Description => "Simulador de voo · 25 Hz";
    public string? PortName => "SIMULADOR-VOO";
    public int? BaudRate => null;

    public void Open() => _clock.Start();

    public int Read(Span<byte> buffer)
    {
        if (_pendingStart == _pendingEnd)
        {
            Thread.Sleep(10);
            _pendingStart = _pendingEnd = 0;
            while (_sim.ElapsedSeconds < _clock.Elapsed.TotalSeconds && _pendingEnd < _pending.Length - FlightFrameCodec.FrameSize)
                _pendingEnd += _sim.NextFrame(_pending.AsSpan(_pendingEnd));
        }
        int n = Math.Min(buffer.Length, _pendingEnd - _pendingStart);
        _pending.AsSpan(_pendingStart, n).CopyTo(buffer);
        _pendingStart += n;
        return n;
    }

    public void Dispose() => _clock.Stop();
}
