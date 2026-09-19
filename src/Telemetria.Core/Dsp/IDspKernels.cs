namespace Telemetria.Core.Dsp;

/// <summary>
/// Kernels numéricos da camada L3 (§6). Implementados em C (<see cref="NativeDsp"/>,
/// telemetry.dll) e em C# (<see cref="ManagedDsp"/>, referência e fallback).
/// As duas implementações devem produzir resultados idênticos.
/// </summary>
public interface IDspKernels
{
    /// <summary>Nome exibido na interface (ex.: "C · telemetry.dll 1.0.0").</summary>
    string Name { get; }

    bool IsNative { get; }

    ushort Crc16(ReadOnlySpan<byte> data);

    /// <summary>Projeta um Butterworth passa-baixa (RBJ, Q = 1/√2).</summary>
    BiquadCoef DesignLowpass(double fs, double fc);

    /// <summary>Estado de regime para entrada constante <paramref name="x0"/> — evita o transitório de partida.</summary>
    void PrimeFilter(in BiquadCoef coef, ref BiquadState state, float x0);

    /// <summary>Filtra um bloco. <paramref name="input"/> e <paramref name="output"/> podem ser o mesmo buffer.</summary>
    void Filter(in BiquadCoef coef, ref BiquadState state, ReadOnlySpan<float> input, Span<float> output);

    /// <summary>Decimação min/max: escreve até 2×<paramref name="buckets"/> pontos. Retorna quantos.</summary>
    int DecimateMinMax(ReadOnlySpan<float> input, Span<float> output, int buckets);

    void WelfordUpdate(ref WelfordState state, ReadOnlySpan<float> x);

    double WelfordVariance(in WelfordState state, int ddof);

    /// <summary>Amplitude de pico da componente em <paramref name="freq"/> Hz.</summary>
    double GoertzelAmplitude(ReadOnlySpan<float> x, double fs, double freq);
}
