namespace Telemetria.Core.Dsp;

/// <summary>
/// Implementação C# dos kernels — espelho 1:1 de native/telemetry.c.
/// </summary>
/// <remarks>
/// Serve de referência nos testes (a DLL deve dar o MESMO resultado, bit a bit)
/// e de fallback quando telemetry.dll não está presente, para que o sistema
/// nunca deixe de funcionar no dia da apresentação.
/// A ordem das operações em ponto flutuante é a mesma do código C.
/// </remarks>
public sealed class ManagedDsp : IDspKernels
{
    public string Name => "C# (implementação de referência)";
    public bool IsNative => false;

    public ushort Crc16(ReadOnlySpan<byte> data) => Protocol.Crc16.Compute(data);

    public BiquadCoef DesignLowpass(double fs, double fc)
    {
        if (!(fs > 0) || !(fc > 0) || !(fc < fs / 2))
            throw new ArgumentOutOfRangeException(nameof(fc), $"Requer 0 < fc < fs/2 (fs={fs}, fc={fc}).");

        const double q = 0.70710678118654752440;
        double w0 = 2.0 * Math.PI * fc / fs;
        double cw = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * q);
        double a0 = 1.0 + alpha;

        float b0 = (float)(((1.0 - cw) / 2.0) / a0);
        return new BiquadCoef
        {
            B0 = b0,
            B1 = (float)((1.0 - cw) / a0),
            B2 = b0,
            A1 = (float)((-2.0 * cw) / a0),
            A2 = (float)((1.0 - alpha) / a0),
        };
    }

    public void PrimeFilter(in BiquadCoef coef, ref BiquadState state, float x0)
    {
        state.Z1 = x0 - coef.B0 * x0;
        state.Z2 = coef.B2 * x0 - coef.A2 * x0;
    }

    public void Filter(in BiquadCoef coef, ref BiquadState state, ReadOnlySpan<float> input, Span<float> output)
    {
        float b0 = coef.B0, b1 = coef.B1, b2 = coef.B2, a1 = coef.A1, a2 = coef.A2;
        float z1 = state.Z1, z2 = state.Z2;

        for (int i = 0; i < input.Length; i++)
        {
            float x = input[i];
            float y = b0 * x + z1;
            z1 = b1 * x - a1 * y + z2;
            z2 = b2 * x - a2 * y;
            output[i] = y;
        }

        state.Z1 = z1;
        state.Z2 = z2;
    }

    public int DecimateMinMax(ReadOnlySpan<float> input, Span<float> output, int buckets)
    {
        int n = input.Length;
        if (buckets <= 0 || n == 0) return 0;
        if (n <= 2 * buckets)
        {
            input.CopyTo(output);
            return n;
        }

        int w = 0;
        for (int b = 0; b < buckets; b++)
        {
            int start = (int)((long)b * n / buckets);
            int end = (int)((long)(b + 1) * n / buckets);

            int imin = start, imax = start;
            for (int i = start + 1; i < end; i++)
            {
                if (input[i] < input[imin]) imin = i;
                if (input[i] > input[imax]) imax = i;
            }
            if (imin <= imax)
            {
                output[w++] = input[imin];
                output[w++] = input[imax];
            }
            else
            {
                output[w++] = input[imax];
                output[w++] = input[imin];
            }
        }
        return w;
    }

    public void WelfordUpdate(ref WelfordState state, ReadOnlySpan<float> x)
    {
        ulong count = state.N;
        double mean = state.Mean, m2 = state.M2, mn = state.Min, mx = state.Max;

        foreach (float f in x)
        {
            double v = f;
            count++;
            double delta = v - mean;
            mean += delta / count;
            m2 += delta * (v - mean);
            if (v < mn) mn = v;
            if (v > mx) mx = v;
        }

        state.N = count;
        state.Mean = mean;
        state.M2 = m2;
        state.Min = mn;
        state.Max = mx;
    }

    public double WelfordVariance(in WelfordState state, int ddof)
    {
        if (ddof < 0 || state.N <= (ulong)ddof) return 0.0;
        return state.M2 / (state.N - (ulong)ddof);
    }

    public double GoertzelAmplitude(ReadOnlySpan<float> x, double fs, double freq)
    {
        if (x.Length == 0 || !(fs > 0)) return 0.0;
        double coeff = 2.0 * Math.Cos(2.0 * Math.PI * freq / fs);
        double s1 = 0, s2 = 0;

        foreach (float f in x)
        {
            double s = f + coeff * s1 - s2;
            s2 = s1;
            s1 = s;
        }

        double power = s1 * s1 + s2 * s2 - coeff * s1 * s2;
        if (power < 0) power = 0;
        return 2.0 * Math.Sqrt(power) / x.Length;
    }
}
