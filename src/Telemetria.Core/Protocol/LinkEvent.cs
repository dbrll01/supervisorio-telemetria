namespace Telemetria.Core.Protocol;

/// <summary>Tipos de evento de qualidade de enlace (tabela <c>evento</c>, §7.1).</summary>
public enum LinkEventKind
{
    /// <summary>Candidato a frame com sync correto mas CRC inválido.</summary>
    CrcErro,
    /// <summary>Salto no nº de sequência: pacotes perdidos.</summary>
    PerdaSeq,
    /// <summary>Bytes descartados até reencontrar um frame válido.</summary>
    Resync,
    /// <summary>Sequência voltou para trás: o nó reiniciou.</summary>
    ReinicioNo,
}

public readonly record struct LinkEvent(LinkEventKind Kind, long TPcUnixMs, string Detail)
{
    /// <summary>Nome gravado na coluna <c>evento.tipo</c>.</summary>
    public string DbName => Kind switch
    {
        LinkEventKind.CrcErro => "CRC_ERRO",
        LinkEventKind.PerdaSeq => "PERDA_SEQ",
        LinkEventKind.Resync => "RESYNC",
        LinkEventKind.ReinicioNo => "REINICIO_NO",
        _ => Kind.ToString(),
    };
}

/// <summary>Destino das saídas do <see cref="FrameParser"/>.</summary>
public interface IFrameSink
{
    void OnSample(in TelemetrySample sample);
    void OnLinkEvent(in LinkEvent linkEvent);
}
