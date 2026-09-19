using Telemetria.Core.Protocol;

namespace Telemetria.Core.Acquisition;

/// <summary>Parâmetros do simulador de frames (§10.3).</summary>
public sealed record SimulationOptions
{
    /// <summary>Taxa de amostragem de CADA nó (Hz).</summary>
    public double RateHz { get; init; } = 240;

    /// <summary>Probabilidade de um frame ser "perdido" (seq salta).</summary>
    public double LossProbability { get; init; } = 0.0;

    /// <summary>Probabilidade de um bit do frame ser invertido (CRC deve rejeitar).</summary>
    public double CorruptionProbability { get; init; } = 0.0;

    /// <summary>Probabilidade de injetar ruído (incluindo AA 55 falso) antes de um frame.</summary>
    public double NoiseProbability { get; init; } = 0.0;

    /// <summary>A cada quantos segundos um pico isolado (9,9) aparece no ch0 do nó 1.</summary>
    public double SpikeEverySeconds { get; init; } = 15;

    public int? Seed { get; init; }
}

/// <summary>
/// Gera frames senoidais realistas para os dois nós — permite desenvolver sem
/// hardware e serve de "modo demonstração" na apresentação.
/// </summary>
/// <remarks>
/// Nó 1: ch0 = sinal de 1,5 Hz + 60 Hz da rede (alvo do Goertzel) + ruído; ch1 = temperatura;
/// ch2 = RPM. Nó 2: sinais em outras frequências. Cada nó tem o próprio relógio (t_ms),
/// com offset diferente, como no hardware real.
/// </remarks>
public sealed class FrameGenerator
{
    private readonly SimulationOptions _o;
    private readonly Random _rng;
    private readonly uint[] _seq = { 0, 0, 0 };
    private readonly uint[] _clockOffsetMs = { 0, 1_200, 5_750 };
    private long _tick; // índice da amostra (igual para os dois nós)
    private int _nextSpike;

    public FrameGenerator(SimulationOptions options)
    {
        _o = options;
        _rng = options.Seed is { } s ? new Random(s) : new Random();
        _nextSpike = (int)(options.SpikeEverySeconds * options.RateHz);
    }

    public SimulationOptions Options => _o;

    /// <summary>Tempo simulado decorrido, em segundos.</summary>
    public double ElapsedSeconds => _tick / _o.RateHz;

    /// <summary>
    /// Escreve em <paramref name="dest"/> os bytes do próximo instante de amostragem
    /// (um frame de cada nó, mais ruído/corrupção conforme as opções).
    /// Retorna quantos bytes foram escritos. <paramref name="dest"/> precisa de ≥ 128 bytes.
    /// </summary>
    public int NextTick(Span<byte> dest)
    {
        double t = _tick / _o.RateHz;
        int w = 0;
        bool spike = _tick == _nextSpike;
        if (spike) _nextSpike += (int)(_o.SpikeEverySeconds * _o.RateHz);

        for (byte node = 1; node <= 2; node++)
        {
            uint seq = _seq[node]++;
            if (_o.LossProbability > 0 && _rng.NextDouble() < _o.LossProbability)
                continue; // frame "perdido" no rádio: a seq pula

            if (_o.NoiseProbability > 0 && _rng.NextDouble() < _o.NoiseProbability)
                w += WriteNoise(dest[w..]);

            var (ch0, ch1, ch2) = Signals(node, t);
            byte flags = 0;
            if (node == 1 && spike)
                ch0 = 9.9f; // pico isolado de 1 amostra: a decimação min/max deve preservá-lo
            if (MathF.Abs(ch0) > 5f) flags |= TelemetrySample.FlagAlarm;
            if (MathF.Abs(ch0) >= 9.9f) flags |= TelemetrySample.FlagSaturated;

            uint tMs = _clockOffsetMs[node] + (uint)Math.Round(t * 1000.0);
            var frame = dest.Slice(w, FrameCodec.FrameSize);
            FrameCodec.Encode(node, flags, seq, tMs, ch0, ch1, ch2, frame);

            if (_o.CorruptionProbability > 0 && _rng.NextDouble() < _o.CorruptionProbability)
            {
                int bit = _rng.Next(2 * 8, FrameCodec.FrameSize * 8); // não mexe no sync
                frame[bit / 8] ^= (byte)(1 << (bit % 8));
            }
            w += FrameCodec.FrameSize;
        }

        _tick++;
        return w;
    }

    private (float ch0, float ch1, ushort ch2) Signals(int node, double t)
    {
        double noise = (_rng.NextDouble() - 0.5) * 0.3;
        if (node == 1)
        {
            double ch0 = 2.0 * Math.Sin(2 * Math.PI * 1.5 * t)
                       + 0.4 * Math.Sin(2 * Math.PI * 60 * t)
                       + noise;
            double ch1 = 25.0 + 3.0 * Math.Sin(2 * Math.PI * 0.05 * t) + noise * 0.2;
            double rpm = 1500 + 300 * Math.Sin(2 * Math.PI * 0.2 * t) + noise * 20;
            return ((float)ch0, (float)ch1, (ushort)Math.Clamp(rpm, 0, ushort.MaxValue));
        }
        else
        {
            double ch0 = 1.2 * Math.Sin(2 * Math.PI * 0.8 * t)
                       + 0.8 * Math.Sign(Math.Sin(2 * Math.PI * 0.25 * t))
                       + noise;
            double ch1 = 31.0 + 1.5 * Math.Cos(2 * Math.PI * 0.03 * t) + noise * 0.2;
            double rpm = 900 + 150 * Math.Sin(2 * Math.PI * 0.1 * t + 1) + noise * 20;
            return ((float)ch0, (float)ch1, (ushort)Math.Clamp(rpm, 0, ushort.MaxValue));
        }
    }

    private int WriteNoise(Span<byte> dest)
    {
        int len = _rng.Next(1, 12);
        for (int i = 0; i < len; i++) dest[i] = (byte)_rng.Next(256);
        if (len >= 4 && _rng.NextDouble() < 0.5)
        {
            dest[1] = FrameCodec.Sync0; // AA 55 falso no meio do ruído
            dest[2] = FrameCodec.Sync1;
        }
        return len;
    }
}
