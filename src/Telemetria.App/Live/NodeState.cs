using Telemetria.Core.Buffers;
using Telemetria.Core.Dsp;
using Telemetria.Core.Protocol;

namespace Telemetria.App.Live;

public enum TelemetryChannel { Ch0 = 0, Ch1 = 1, Ch2 = 2 }

/// <summary>
/// Estado de UM nó do lado consumidor (thread da UI): janelas deslizantes,
/// estado do filtro, estatísticas online e última amostra.
/// </summary>
public sealed class NodeState
{
    public NodeState(int nodeId, int capacity)
    {
        NodeId = nodeId;
        Raw = [new(capacity), new(capacity), new(capacity)];
        Filtered = [new(capacity), new(capacity), new(capacity)];
        ResetStats();
    }

    public int NodeId { get; }

    /// <summary>Janela bruta por canal (ch0, ch1, ch2).</summary>
    public RingBuffer<float>[] Raw { get; }

    /// <summary>Janela filtrada (IIR) por canal.</summary>
    public RingBuffer<float>[] Filtered { get; }

    /// <summary>Estado do biquad por canal — do chamador (ADR-08), persiste entre ticks.</summary>
    public BiquadState[] FilterState { get; } = new BiquadState[3];

    /// <summary>Estatística de Welford por canal (sinal bruto), desde o último "zerar".</summary>
    public WelfordState[] Stats { get; } = new WelfordState[3];

    /// <summary>Welford de (t_pc − t_nó) em ms: o desvio é o jitter do enlace.</summary>
    public WelfordState Offset;

    /// <summary>Primeiro (t_pc − t_nó) observado; <see cref="Offset"/> acumula a diferença para ele.</summary>
    public long? OffsetBaseline { get; set; }

    /// <summary>Estado do filtro já inicializado em regime com a 1ª amostra (sem transitório de partida).</summary>
    public bool FilterPrimed { get; set; }

    /// <summary>Última seq vista pela TELA (−1 = nenhuma) — para preencher lacunas na janela.</summary>
    public long LastSeq { get; set; } = -1;

    /// <summary>Amostras inseridas por retenção (sample-and-hold) no lugar de pacotes perdidos.</summary>
    public long HeldSamples { get; set; }

    public TelemetrySample? Last { get; set; }
    public long Received { get; set; }
    public DateTime LastArrivalUtc { get; set; }

    /// <summary>Taxa medida (amostras/s), atualizada ~1×/s.</summary>
    public double MeasuredRateHz { get; set; }
    internal long RateCountAtMark;
    internal DateTime RateMarkUtc = DateTime.UtcNow;

    public bool IsLive => Last != null && (DateTime.UtcNow - LastArrivalUtc).TotalSeconds < 1.0;

    public void ResetStats()
    {
        for (int i = 0; i < 3; i++) Stats[i] = WelfordState.Empty;
        Offset = WelfordState.Empty;
        OffsetBaseline = null;
    }

    public void Clear()
    {
        foreach (var r in Raw) r.Clear();
        foreach (var r in Filtered) r.Clear();
        Array.Clear(FilterState);
        FilterPrimed = false;
        LastSeq = -1;
        HeldSamples = 0;
        ResetStats();
        Last = null;
        Received = 0;
        MeasuredRateHz = 0;
        RateCountAtMark = 0;
        RateMarkUtc = DateTime.UtcNow;
    }
}
