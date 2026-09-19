using Telemetria.Core.Dsp;

namespace Telemetria.Tests;

/// <summary>
/// Validação numérica dos kernels (§6, §10.2). Cada teste roda contra as duas
/// implementações: C# (referência) e C (telemetry.dll). Se a DLL não estiver
/// compilada, os casos "native" são pulados — nunca aprovados em silêncio.
/// </summary>
public class DspTests
{
    private static readonly NativeDsp? Native = NativeDsp.TryLoad(out _);

    public static TheoryData<string> Impls => new() { "managed", "native" };

    private static IDspKernels Get(string impl)
    {
        if (impl == "managed") return new ManagedDsp();
        Skip.If(Native is null, "telemetry.dll não compilada — rode native\\build.bat");
        return Native!;
    }

    private static float[] Sine(int n, double fs, double f, double amp = 1.0) =>
        Enumerable.Range(0, n).Select(i => (float)(amp * Math.Sin(2 * Math.PI * f * i / fs))).ToArray();

    private static double PeakAfter(ReadOnlySpan<float> x, int skip)
    {
        double peak = 0;
        foreach (float v in x[skip..]) peak = Math.Max(peak, Math.Abs(v));
        return peak;
    }

    [SkippableTheory, MemberData(nameof(Impls))]
    public void Crc16_VetorPadrao(string impl)
    {
        Assert.Equal(0x29B1, Get(impl).Crc16("123456789"u8));
    }

    [SkippableTheory, MemberData(nameof(Impls))]
    public void Filtro_fc30_fs1000_Preserva5Hz_Atenua300Hz(string impl)
    {
        var dsp = Get(impl);
        const double fs = 1000;
        var coef = dsp.DesignLowpass(fs, 30);

        var pass = Sine(20_000, fs, 5);
        var st = new BiquadState();
        dsp.Filter(coef, ref st, pass, pass);
        double gain = PeakAfter(pass, 2_000);

        var stop = Sine(20_000, fs, 300);
        st = new BiquadState();
        dsp.Filter(coef, ref st, stop, stop);
        double attDb = 20 * Math.Log10(PeakAfter(stop, 2_000));

        Assert.True(gain >= 0.95, $"ganho na banda = {gain:P2}");   // critério: ≥ 95%
        Assert.True(attDb <= -30, $"atenuação = {attDb:F1} dB");    // critério: ≤ −30 dB
    }

    [SkippableTheory, MemberData(nameof(Impls))]
    public void Filtro_EstadoPersisteEntreBlocos_IgualAoProcessamentoUnico(string impl)
    {
        var dsp = Get(impl);
        var coef = dsp.DesignLowpass(1000, 30);
        var rng = new Random(3);
        var x = Enumerable.Range(0, 10_000).Select(_ => (float)rng.NextDouble() - 0.5f).ToArray();

        var once = new float[x.Length];
        var s1 = new BiquadState();
        dsp.Filter(coef, ref s1, x, once);

        var blocks = new float[x.Length];
        var s2 = new BiquadState();
        for (int pos = 0; pos < x.Length;)
        {
            int n = Math.Min(rng.Next(1, 300), x.Length - pos);
            dsp.Filter(coef, ref s2, x.AsSpan(pos, n), blocks.AsSpan(pos, n));
            pos += n;
        }

        Assert.Equal(once, blocks);
    }

    [SkippableTheory, MemberData(nameof(Impls))]
    public void Filtro_Prime_EntradaConstante_SemTransitorioDePartida(string impl)
    {
        var dsp = Get(impl);
        var coef = dsp.DesignLowpass(240, 30);
        var x = Enumerable.Repeat(25f, 500).ToArray(); // ex.: temperatura estável de 25 °C
        var y = new float[x.Length];

        var cold = new BiquadState();
        dsp.Filter(coef, ref cold, x, y);
        Assert.True(y[0] < 5f, "sem prime, a saída parte de ~0 (transitório)");

        var st = new BiquadState();
        dsp.PrimeFilter(coef, ref st, x[0]);
        dsp.Filter(coef, ref st, x, y);
        Assert.All(y, v => Assert.InRange(v, 24.999f, 25.001f));
    }

    [SkippableTheory, MemberData(nameof(Impls))]
    public void Filtro_500kAmostras_SemNaNouInf(string impl)
    {
        var dsp = Get(impl);
        var coef = dsp.DesignLowpass(1000, 30);
        var rng = new Random(9);
        var st = new BiquadState();
        var block = new float[1000];
        for (int b = 0; b < 500; b++)
        {
            for (int i = 0; i < block.Length; i++) block[i] = (float)(rng.NextDouble() * 20 - 10);
            dsp.Filter(coef, ref st, block, block);
        }
        Assert.True(float.IsFinite(st.Z1) && float.IsFinite(st.Z2));
        Assert.All(block, v => Assert.True(float.IsFinite(v)));
    }

    [SkippableTheory, MemberData(nameof(Impls))]
    public void Decimacao_MinMax_1Milhao_PreservaPicoUnico(string impl)
    {
        var dsp = Get(impl);
        var x = new float[1_000_000];
        var rng = new Random(1);
        for (int i = 0; i < x.Length; i++) x[i] = (float)(rng.NextDouble() * 0.02);
        x[654_321] = 9.9f; // evento único

        var outp = new float[1600];
        int n = dsp.DecimateMinMax(x, outp, 800);

        Assert.Equal(1600, n);                  // redução de 625x
        Assert.Equal(9.9f, outp.Max());         // o evento aparece na tela

        // Contraprova: média por bucket faria o evento desaparecer.
        double meanPeak = Enumerable.Range(0, 800)
            .Select(b => x.AsSpan(b * 1250, 1250).ToArray().Average()).Max();
        Assert.True(meanPeak < 0.05, $"média por bucket = {meanPeak}");
    }

    [SkippableTheory, MemberData(nameof(Impls))]
    public void Decimacao_EntradaPequena_CopiaSemAlterar(string impl)
    {
        var dsp = Get(impl);
        float[] x = [1, 5, 2, 8, 3];
        var outp = new float[20];
        Assert.Equal(5, dsp.DecimateMinMax(x, outp, 10));
        Assert.Equal(x, outp[..5]);
    }

    [SkippableTheory, MemberData(nameof(Impls))]
    public void Welford_200k_IgualReferenciaDuasPassadas_Erro1e9(string impl)
    {
        var dsp = Get(impl);
        var rng = new Random(5);
        var x = new float[200_000];
        for (int i = 0; i < x.Length; i++)
        {
            // Normal(3, 7) via Box-Muller
            double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
            x[i] = (float)(3 + 7 * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2));
        }

        var w = WelfordState.Empty;
        // Em blocos, como na aplicação.
        for (int pos = 0; pos < x.Length; pos += 777)
            dsp.WelfordUpdate(ref w, x.AsSpan(pos, Math.Min(777, x.Length - pos)));

        double mean = x.Average(v => (double)v);
        double var0 = x.Sum(v => ((double)v - mean) * ((double)v - mean)) / x.Length; // np.std, ddof=0

        Assert.Equal(200_000ul, w.N);
        Assert.True(Math.Abs(w.Mean - mean) < 1e-9, $"média {w.Mean} vs {mean}");
        Assert.True(Math.Abs(Math.Sqrt(dsp.WelfordVariance(w, 0)) - Math.Sqrt(var0)) < 1e-9);
        Assert.Equal(x.Min(), (float)w.Min);
        Assert.Equal(x.Max(), (float)w.Max);
    }

    [SkippableTheory, MemberData(nameof(Impls))]
    public void Goertzel_Tom60Hz_Amplitude2v5_DetectadoSobRuido(string impl)
    {
        var dsp = Get(impl);
        const double fs = 1000;
        var rng = new Random(11);
        var x = Sine(10_000, fs, 60, 2.5);
        for (int i = 0; i < x.Length; i++) x[i] += (float)(rng.NextDouble() - 0.5);

        double a60 = dsp.GoertzelAmplitude(x, fs, 60);
        double a150 = dsp.GoertzelAmplitude(x, fs, 150);

        Assert.InRange(a60, 2.45, 2.55);
        Assert.True(a150 < 0.05, $"150 Hz = {a150}");
    }

    // ---- Determinismo C × C#: mesmo código, mesmo resultado, bit a bit ----

    [SkippableFact]
    public void Nativo_e_Gerenciado_ProduzemResultadosIdenticos()
    {
        Skip.If(Native is null, "telemetry.dll não compilada — rode native\\build.bat");
        var m = new ManagedDsp();
        var n = Native!;

        var cm = m.DesignLowpass(240, 30);
        var cn = n.DesignLowpass(240, 30);
        Assert.Equal(cm, cn);

        var rng = new Random(21);
        var x = Enumerable.Range(0, 50_000).Select(_ => (float)(rng.NextDouble() * 10 - 5)).ToArray();

        var ym = new float[x.Length]; var sm = new BiquadState();
        var yn = new float[x.Length]; var sn = new BiquadState();
        m.PrimeFilter(cm, ref sm, x[0]);
        n.PrimeFilter(cn, ref sn, x[0]);
        Assert.Equal(sm, sn);
        m.Filter(cm, ref sm, x, ym);
        n.Filter(cn, ref sn, x, yn);
        Assert.Equal(ym, yn);
        Assert.Equal(sm, sn);

        var dm = new float[400]; var dn = new float[400];
        Assert.Equal(m.DecimateMinMax(x, dm, 200), n.DecimateMinMax(x, dn, 200));
        Assert.Equal(dm, dn);

        var wm = WelfordState.Empty; var wn = WelfordState.Empty;
        m.WelfordUpdate(ref wm, x); n.WelfordUpdate(ref wn, x);
        Assert.Equal(wm, wn);
        Assert.Equal(m.WelfordVariance(wm, 1), n.WelfordVariance(wn, 1));

        Assert.Equal(m.GoertzelAmplitude(x, 240, 60), n.GoertzelAmplitude(x, 240, 60));
        Assert.Equal(m.Crc16(new byte[] { 1, 2, 3, 250 }), n.Crc16(new byte[] { 1, 2, 3, 250 }));
    }
}
