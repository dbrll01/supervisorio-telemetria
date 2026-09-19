namespace Telemetria.Core.Protocol;

/// <summary>
/// Uma amostra decodificada de um frame válido (ARQUITETURA.md §5.1).
/// </summary>
/// <param name="NodeId">Identificador do nó (1 ou 2).</param>
/// <param name="Flags">bit0 = alarme, bit1 = sensor saturado.</param>
/// <param name="Seq">Nº de sequência gerado pelo nó.</param>
/// <param name="TMs">Timestamp do NÓ, em ms desde o boot.</param>
/// <param name="Ch0">Canal analógico 0.</param>
/// <param name="Ch1">Canal analógico 1.</param>
/// <param name="Ch2">Canal inteiro (ex.: RPM).</param>
/// <param name="TPcUnixMs">Instante de chegada no PC (Unix ms, UTC) — usado para latência/jitter.</param>
public readonly record struct TelemetrySample(
    byte NodeId,
    byte Flags,
    uint Seq,
    uint TMs,
    float Ch0,
    float Ch1,
    ushort Ch2,
    long TPcUnixMs)
{
    public const byte FlagAlarm = 0x01;
    public const byte FlagSaturated = 0x02;

    public bool IsAlarm => (Flags & FlagAlarm) != 0;
    public bool IsSaturated => (Flags & FlagSaturated) != 0;
}
