using System.Runtime.InteropServices;

namespace Telemetria.Core.Dsp;

/// <summary>
/// Kernels em C puro (telemetry.dll) via P/Invoke — contrato da §6.5:
/// <list type="bullet">
/// <item>[LibraryImport]: marshalling gerado em compilação, sem reflexão.</item>
/// <item>size_t ↔ nuint (int corromperia a pilha em x64).</item>
/// <item>fixed(float* p = span): zero cópia entre C# e C.</item>
/// <item>A DLL nunca aloca; o estado vive em structs do C# (ADR-08).</item>
/// </list>
/// </summary>
public sealed unsafe partial class NativeDsp : IDspKernels
{
    public const string LibraryName = "telemetry";

    private NativeDsp(uint version)
    {
        Version = new Version((int)(version >> 16), (int)((version >> 8) & 0xFF), (int)(version & 0xFF));
    }

    public Version Version { get; }
    public string Name => $"C · telemetry.dll {Version}";
    public bool IsNative => true;

    /// <summary>Tenta carregar a DLL. Retorna null (sem lançar) se não existir ou for incompatível.</summary>
    public static NativeDsp? TryLoad(out string? error)
    {
        try
        {
            var dsp = new NativeDsp(tlm_version());
            error = null;
            return dsp;
        }
        catch (DllNotFoundException ex) { error = ex.Message; }
        catch (BadImageFormatException ex) { error = "Arquitetura incompatível (DLL precisa ser x64): " + ex.Message; }
        catch (EntryPointNotFoundException ex) { error = "DLL desatualizada: " + ex.Message; }
        return null;
    }

    public ushort Crc16(ReadOnlySpan<byte> data)
    {
        fixed (byte* p = data) return tlm_crc16(p, (nuint)data.Length);
    }

    public BiquadCoef DesignLowpass(double fs, double fc)
    {
        BiquadCoef c;
        if (tlm_biquad_lowpass(&c, fs, fc) != 0)
            throw new ArgumentOutOfRangeException(nameof(fc), $"Requer 0 < fc < fs/2 (fs={fs}, fc={fc}).");
        return c;
    }

    public void PrimeFilter(in BiquadCoef coef, ref BiquadState state, float x0)
    {
        fixed (BiquadCoef* pc = &coef)
        fixed (BiquadState* ps = &state)
        {
            tlm_biquad_prime(pc, ps, x0);
        }
    }

    public void Filter(in BiquadCoef coef, ref BiquadState state, ReadOnlySpan<float> input, Span<float> output)
    {
        if (output.Length < input.Length)
            throw new ArgumentException("Saída menor que a entrada.", nameof(output));

        fixed (BiquadCoef* pc = &coef)
        fixed (BiquadState* ps = &state)
        fixed (float* pin = input)
        fixed (float* pout = output)
        {
            tlm_biquad_process(pc, ps, pin, pout, (nuint)input.Length);
        }
    }

    public int DecimateMinMax(ReadOnlySpan<float> input, Span<float> output, int buckets)
    {
        if (buckets <= 0 || input.Length == 0) return 0;
        int needed = Math.Min(input.Length, 2 * buckets);
        if (output.Length < needed)
            throw new ArgumentException($"Saída precisa de {needed} posições.", nameof(output));

        fixed (float* pin = input)
        fixed (float* pout = output)
        {
            return (int)tlm_decimate_minmax(pin, (nuint)input.Length, pout, (nuint)buckets);
        }
    }

    public void WelfordUpdate(ref WelfordState state, ReadOnlySpan<float> x)
    {
        fixed (WelfordState* ps = &state)
        fixed (float* px = x)
        {
            tlm_welford_update(ps, px, (nuint)x.Length);
        }
    }

    public double WelfordVariance(in WelfordState state, int ddof)
    {
        fixed (WelfordState* ps = &state) return tlm_welford_variance(ps, ddof);
    }

    public double GoertzelAmplitude(ReadOnlySpan<float> x, double fs, double freq)
    {
        fixed (float* px = x) return tlm_goertzel_amplitude(px, (nuint)x.Length, fs, freq);
    }

    // ---- Assinaturas exportadas por native/telemetry.h ----

    [LibraryImport(LibraryName)]
    private static partial ushort tlm_crc16(byte* data, nuint len);

    [LibraryImport(LibraryName)]
    private static partial int tlm_biquad_lowpass(BiquadCoef* coef, double fs, double fc);

    [LibraryImport(LibraryName)]
    private static partial void tlm_biquad_prime(BiquadCoef* coef, BiquadState* state, float x0);

    [LibraryImport(LibraryName)]
    private static partial void tlm_biquad_process(BiquadCoef* coef, BiquadState* state,
                                                   float* input, float* output, nuint n);

    [LibraryImport(LibraryName)]
    private static partial nuint tlm_decimate_minmax(float* input, nuint n, float* output, nuint buckets);

    [LibraryImport(LibraryName)]
    private static partial void tlm_welford_update(WelfordState* w, float* x, nuint n);

    [LibraryImport(LibraryName)]
    private static partial double tlm_welford_variance(WelfordState* w, int ddof);

    [LibraryImport(LibraryName)]
    private static partial double tlm_goertzel_amplitude(float* x, nuint n, double fs, double freq);

    [LibraryImport(LibraryName)]
    private static partial uint tlm_version();
}
