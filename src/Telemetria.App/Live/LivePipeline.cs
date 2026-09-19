using System.Threading.Channels;
using Telemetria.Core.Dsp;
using Telemetria.Core.Protocol;

namespace Telemetria.App.Live;

/// <summary>
/// CONSUMIDOR do pipeline (§4, §8.2). Chamado a cada tick da UI:
/// drena o canal → filtra o bloco novo (DLL C) → acumula na janela de 60 s.
/// Na hora de desenhar, <see cref="RenderSeries"/> decima a janela (DLL C).
/// </summary>
/// <remarks>
/// <para>Lacunas de sequência (pacotes perdidos) são preenchidas NA TELA por
/// retenção do último valor, para manter a base de tempo uniforme — o que o
/// gráfico por período fixo e o Goertzel pressupõem. Cada pacote perdido que não
/// fosse preenchido deslocaria a fase de todo o resto da janela. As estatísticas
/// (Welford) usam só amostras reais, e o banco nunca recebe amostras sintéticas.</para>
/// O filtro roda só sobre as amostras NOVAS de cada tick, com o estado
/// persistindo entre blocos (§6.1). Filtrar de novo a janela inteira a cada
/// tick, partindo do estado zero, criaria um transitório em todo quadro.
/// </remarks>
public sealed class LivePipeline
{
    public const int MaxNodeId = 2;
    public const int MaxHz = 2_000; // 921.600 bps → 1.920 Hz por nó

    private readonly NodeState[] _nodes = new NodeState[MaxNodeId + 1];
    private readonly Scratch[] _scratch = new Scratch[MaxNodeId + 1];
    private float[] _work = [];
    private float[] _decimated = new float[8192];
    private BiquadCoef _coef;

    public LivePipeline(IDspKernels dsp, double sampleRateHz, double cutoffHz, double windowSeconds = 60)
    {
        Dsp = dsp;
        WindowSeconds = windowSeconds;
        int capacity = (int)(windowSeconds * MaxHz);
        for (int n = 1; n <= MaxNodeId; n++)
        {
            _nodes[n] = new NodeState(n, capacity);
            _scratch[n] = new Scratch();
        }
        Configure(sampleRateHz, cutoffHz);
    }

    public IDspKernels Dsp { get; }
    public double WindowSeconds { get; }
    public double SampleRateHz { get; private set; }
    public double CutoffHz { get; private set; }

    /// <summary>Amostras que cabem na janela de exibição na taxa nominal.</summary>
    public int WindowSamples => (int)Math.Round(WindowSeconds * SampleRateHz);

    /// <summary>Amostras de nó desconhecido (≠ 1, 2) ignoradas pela tela.</summary>
    public long UnknownNodeSamples { get; private set; }

    public NodeState Node(int nodeId) => _nodes[nodeId];
    public IEnumerable<NodeState> Nodes => _nodes.Skip(1);

    /// <summary>Reprojeta o filtro. O estado é zerado (mudou a resposta do filtro).</summary>
    public void Configure(double sampleRateHz, double cutoffHz)
    {
        _coef = Dsp.DesignLowpass(sampleRateHz, cutoffHz);
        SampleRateHz = sampleRateHz;
        CutoffHz = cutoffHz;
        foreach (var n in Nodes)
        {
            Array.Clear(n.FilterState);
            n.FilterPrimed = false;
        }
    }

    /// <summary>Maior lacuna preenchida por retenção (2 s); acima disso a janela apenas encosta os trechos.</summary>
    public int MaxHeldGap => (int)(2 * SampleRateHz);

    public void Clear()
    {
        foreach (var n in Nodes) n.Clear();
        UnknownNodeSamples = 0;
    }

    public void ResetStats()
    {
        foreach (var n in Nodes) n.ResetStats();
    }

    /// <summary>Drena tudo o que houver no canal. Retorna o número de amostras.</summary>
    public int Drain(ChannelReader<TelemetrySample> reader)
    {
        foreach (var s in _scratch.Skip(1)) s.Count = s.RealCount = 0;

        int total = 0;
        while (reader.TryRead(out var sample))
        {
            total++;
            if (sample.NodeId is < 1 or > MaxNodeId)
            {
                UnknownNodeSamples++;
                continue;
            }
            var sc = _scratch[sample.NodeId];
            var node = _nodes[sample.NodeId];

            long gap = node.LastSeq < 0 ? 0 : sample.Seq - node.LastSeq - 1;
            if (gap > 0 && gap <= MaxHeldGap && node.Last is { } prev)
            {
                sc.AddHeld(prev, (int)gap);
                node.HeldSamples += gap;
            }
            node.LastSeq = sample.Seq;

            sc.Add(sample);
            node.Last = sample;
            node.Received++;
            // t_pc − t_nó ≈ 1,7e12 ms: em float isso perderia a resolução (degraus de ~131 s).
            // Subtrai-se a linha de base do nó e acumula-se só a variação, em ms.
            long offset = sample.TPcUnixMs - sample.TMs;
            node.OffsetBaseline ??= offset;
            sc.Offsets[sc.RealCount - 1] = offset - node.OffsetBaseline.Value;
        }

        var now = DateTime.UtcNow;
        for (int id = 1; id <= MaxNodeId; id++)
        {
            var sc = _scratch[id];
            var node = _nodes[id];
            if (sc.Count > 0)
            {
                node.LastArrivalUtc = now;
                if (!node.FilterPrimed)
                {
                    // Estado de regime com a 1ª amostra: sem o degrau 0 → 25 °C no início.
                    for (int ch = 0; ch < 3; ch++)
                        Dsp.PrimeFilter(_coef, ref node.FilterState[ch], sc.Channels[ch][0]);
                    node.FilterPrimed = true;
                }
                for (int ch = 0; ch < 3; ch++)
                {
                    var raw = sc.Channels[ch].AsSpan(0, sc.Count);
                    node.Raw[ch].AddRange(raw);
                    Dsp.WelfordUpdate(ref node.Stats[ch], sc.Real[ch].AsSpan(0, sc.RealCount));

                    var filtered = sc.Filtered.AsSpan(0, sc.Count);
                    Dsp.Filter(_coef, ref node.FilterState[ch], raw, filtered);
                    node.Filtered[ch].AddRange(filtered);
                }
                Dsp.WelfordUpdate(ref node.Offset, sc.Offsets.AsSpan(0, sc.RealCount));
            }

            double dt = (now - node.RateMarkUtc).TotalSeconds;
            if (dt >= 1.0)
            {
                node.MeasuredRateHz = (node.Received - node.RateCountAtMark) / dt;
                node.RateCountAtMark = node.Received;
                node.RateMarkUtc = now;
            }
        }
        return total;
    }

    /// <summary>
    /// Prepara uma série para o gráfico: copia a janela, decima por min/max
    /// para 2×<paramref name="buckets"/> pontos e escreve em <paramref name="dest"/> (double, ScottPlot).
    /// Retorna o nº de pontos; <paramref name="period"/>/<paramref name="xOffset"/> posicionam
    /// a série em segundos relativos ao "agora" (−60 … 0).
    /// </summary>
    public int RenderSeries(int nodeId, TelemetryChannel ch, bool filtered, double[] dest, int buckets,
                            out double period, out double xOffset, out float min, out float max)
    {
        var ring = filtered ? _nodes[nodeId].Filtered[(int)ch] : _nodes[nodeId].Raw[(int)ch];
        int n = Math.Min(ring.Count, WindowSamples);
        period = 1; xOffset = 0; min = 0; max = 0;
        if (n < 2) return 0;

        if (_work.Length < n) _work = new float[Math.Max(n, WindowSamples)];
        ring.CopyLatest(n, _work);

        if (_decimated.Length < 2 * buckets) _decimated = new float[2 * buckets];
        var decimated = _decimated;
        int m = Dsp.DecimateMinMax(_work.AsSpan(0, n), decimated, buckets);

        min = float.PositiveInfinity; max = float.NegativeInfinity;
        for (int i = 0; i < m; i++)
        {
            float v = decimated[i];
            dest[i] = v;
            if (v < min) min = v;
            if (v > max) max = v;
        }

        double spanSeconds = (n - 1) / SampleRateHz;
        xOffset = -spanSeconds;
        period = spanSeconds / (m - 1);
        return m;
    }

    /// <summary>Copia as últimas <paramref name="n"/> amostras brutas de um canal (Goertzel etc.).</summary>
    public ReadOnlySpan<float> Latest(int nodeId, TelemetryChannel ch, int n)
    {
        var ring = _nodes[nodeId].Raw[(int)ch];
        n = Math.Min(n, ring.Count);
        if (_work.Length < n) _work = new float[n];
        ring.CopyLatest(n, _work);
        return _work.AsSpan(0, n);
    }

    /// <summary>Blocos por nó de um tick: série da tela (com retenção) e só as amostras reais.</summary>
    private sealed class Scratch
    {
        public float[][] Channels = [new float[4096], new float[4096], new float[4096]];
        public float[] Filtered = new float[4096];
        public int Count;

        public float[][] Real = [new float[4096], new float[4096], new float[4096]];
        public float[] Offsets = new float[4096];
        public int RealCount;

        public void Add(in TelemetrySample s)
        {
            Append(s, 1);
            if (RealCount == Offsets.Length)
            {
                int size = Offsets.Length * 2;
                for (int i = 0; i < 3; i++) Array.Resize(ref Real[i], size);
                Array.Resize(ref Offsets, size);
            }
            Real[0][RealCount] = s.Ch0;
            Real[1][RealCount] = s.Ch1;
            Real[2][RealCount] = s.Ch2;
            RealCount++;
        }

        /// <summary>Repete a amostra anterior <paramref name="n"/> vezes (sample-and-hold).</summary>
        public void AddHeld(in TelemetrySample previous, int n) => Append(previous, n);

        private void Append(in TelemetrySample s, int n)
        {
            if (Count + n > Filtered.Length)
            {
                int size = Math.Max(Filtered.Length * 2, Count + n);
                for (int i = 0; i < 3; i++) Array.Resize(ref Channels[i], size);
                Array.Resize(ref Filtered, size);
            }
            Channels[0].AsSpan(Count, n).Fill(s.Ch0);
            Channels[1].AsSpan(Count, n).Fill(s.Ch1);
            Channels[2].AsSpan(Count, n).Fill(s.Ch2);
            Count += n;
        }
    }
}
