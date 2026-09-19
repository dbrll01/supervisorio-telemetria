using System.Buffers.Binary;

namespace Telemetria.Core.Protocol;

/// <summary>
/// Codificação/decodificação do frame binário de 24 bytes, little-endian (§5.1).
/// </summary>
public static class FrameCodec
{
    public const int FrameSize = 24;
    public const byte Sync0 = 0xAA;
    public const byte Sync1 = 0x55;

    /// <summary>O CRC cobre os bytes [2..21] (20 bytes).</summary>
    public const int CrcStart = 2;
    public const int CrcLength = 20;

    /// <summary>Monta um frame completo (sync + CRC) em <paramref name="dest"/>.</summary>
    public static void Encode(byte nodeId, byte flags, uint seq, uint tMs,
                              float ch0, float ch1, ushort ch2, Span<byte> dest)
    {
        if (dest.Length < FrameSize)
            throw new ArgumentException($"Destino precisa de {FrameSize} bytes.", nameof(dest));

        dest[0] = Sync0;
        dest[1] = Sync1;
        dest[2] = nodeId;
        dest[3] = flags;
        BinaryPrimitives.WriteUInt32LittleEndian(dest[4..], seq);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[8..], tMs);
        BinaryPrimitives.WriteSingleLittleEndian(dest[12..], ch0);
        BinaryPrimitives.WriteSingleLittleEndian(dest[16..], ch1);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[20..], ch2);
        ushort crc = Crc16.Compute(dest.Slice(CrcStart, CrcLength));
        BinaryPrimitives.WriteUInt16LittleEndian(dest[22..], crc);
    }

    public static byte[] Encode(in TelemetrySample s)
    {
        var buf = new byte[FrameSize];
        Encode(s.NodeId, s.Flags, s.Seq, s.TMs, s.Ch0, s.Ch1, s.Ch2, buf);
        return buf;
    }

    /// <summary>True se <paramref name="frame"/> começa com AA 55 e o CRC confere.</summary>
    public static bool IsValid(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < FrameSize || frame[0] != Sync0 || frame[1] != Sync1)
            return false;
        ushort expected = BinaryPrimitives.ReadUInt16LittleEndian(frame[22..]);
        return Crc16.Compute(frame.Slice(CrcStart, CrcLength)) == expected;
    }

    /// <summary>Decodifica um frame JÁ validado (não confere CRC).</summary>
    public static TelemetrySample Decode(ReadOnlySpan<byte> frame, long tPcUnixMs) => new(
        NodeId: frame[2],
        Flags: frame[3],
        Seq: BinaryPrimitives.ReadUInt32LittleEndian(frame[4..]),
        TMs: BinaryPrimitives.ReadUInt32LittleEndian(frame[8..]),
        Ch0: BinaryPrimitives.ReadSingleLittleEndian(frame[12..]),
        Ch1: BinaryPrimitives.ReadSingleLittleEndian(frame[16..]),
        Ch2: BinaryPrimitives.ReadUInt16LittleEndian(frame[20..]),
        TPcUnixMs: tPcUnixMs);
}
