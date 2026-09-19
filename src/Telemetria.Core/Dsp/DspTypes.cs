using System.Runtime.InteropServices;

namespace Telemetria.Core.Dsp;

// Estruturas espelhadas de native/telemetry.h. O layout DEVE ser idêntico:
// qualquer mudança lá exige mudança aqui (e vice-versa).

/// <summary>Coeficientes do biquad, normalizados por a0 (<c>tlm_biquad_coef_t</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct BiquadCoef
{
    public float B0, B1, B2, A1, A2;
}

/// <summary>
/// Estado do biquad (<c>tlm_biquad_state_t</c>). Pertence ao chamador (ADR-08)
/// e persiste entre blocos — zerar a cada chamada gera descontinuidade.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct BiquadState
{
    public float Z1, Z2;
}

/// <summary>Acumulador de Welford (<c>tlm_welford_t</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct WelfordState
{
    public ulong N;
    public double Mean;
    public double M2;
    public double Min;
    public double Max;

    public static WelfordState Empty => new()
    {
        N = 0, Mean = 0, M2 = 0,
        Min = double.PositiveInfinity, Max = double.NegativeInfinity,
    };
}
