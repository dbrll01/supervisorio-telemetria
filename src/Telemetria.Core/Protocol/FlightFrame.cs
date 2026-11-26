using System.Buffers.Binary;

namespace Telemetria.Core.Protocol;

/// <summary>Fase de voo informada pelo foguete (bits 1–0 do byte de flags).</summary>
public enum FlightState : byte
{
    Solo = 0,
    Subida = 1,
    Descida = 2,
    Pousado = 3,
}

/// <summary>
/// Um quadro de telemetria do foguete Prometeu (TCC, Quadro 3), decodificado.
/// Os campos guardam os valores BRUTOS do quadro; as propriedades convertem para
/// unidades de engenharia.
/// </summary>
/// <remarks>
/// O mesmo quadro de 57 bytes sai pelo rádio LoRa e, sob o comando "bin", pela USB
/// do protótipo. Layout (little-endian) em firmware_telemetria/src/frame.h.
/// </remarks>
public readonly record struct FlightSample(
    byte Id,
    uint Seq,
    uint TMs,
    short AccX, short AccY, short AccZ,
    short GyrX, short GyrY, short GyrZ,
    short MagX, short MagY, short MagZ,
    uint PressCPa,
    short TempC100,
    int AltBaroCm,
    int LatE7,
    int LonE7,
    int AltGnssCm,
    byte Gnss,
    uint DistHCm,
    byte Flags,
    long TPcUnixMs)
{
    // Escalas do firmware (icm20948.h, frame.h)
    public const double AccLsbPerG = 2048.0;   // ±16 g
    public const double GyrLsbPerDps = 16.4;   // ±2000 °/s
    public const double MagUtPerLsb = 0.15;    // AK09916

    // Flags (byte 54)
    public const byte FlagStateMask = 0x03;
    public const byte FlagBaroOk = 0x04;
    public const byte FlagImuOk = 0x08;
    public const byte FlagMagOk = 0x10;
    public const byte FlagGnssOk = 0x20;
    public const byte FlagWdtReset = 0x40;
    public const byte FlagRadioReset = 0x80;

    public FlightState State => (FlightState)(Flags & FlagStateMask);
    public bool BaroOk => (Flags & FlagBaroOk) != 0;
    public bool ImuOk => (Flags & FlagImuOk) != 0;
    public bool MagOk => (Flags & FlagMagOk) != 0;
    public bool GnssOk => (Flags & FlagGnssOk) != 0;
    public bool WdtReset => (Flags & FlagWdtReset) != 0;
    public bool RadioReset => (Flags & FlagRadioReset) != 0;

    public double TimeSeconds => TMs / 1000.0;
    public double AltitudeM => AltBaroCm / 100.0;
    public double PressureHPa => PressCPa / 10_000.0;
    public double TemperatureC => TempC100 / 100.0;

    public double AccXG => AccX / AccLsbPerG;
    public double AccYG => AccY / AccLsbPerG;
    public double AccZG => AccZ / AccLsbPerG;
    public double AccNormG => Math.Sqrt(AccXG * AccXG + AccYG * AccYG + AccZG * AccZG);

    public double GyrXDps => GyrX / GyrLsbPerDps;
    public double GyrYDps => GyrY / GyrLsbPerDps;
    public double GyrZDps => GyrZ / GyrLsbPerDps;

    public double MagXUt => MagX * MagUtPerLsb;
    public double MagYUt => MagY * MagUtPerLsb;
    public double MagZUt => MagZ * MagUtPerLsb;

    public double LatitudeDeg => LatE7 / 1e7;
    public double LongitudeDeg => LonE7 / 1e7;
    public double AltGnssM => AltGnssCm / 100.0;
    public int GnssFixQuality => Gnss >> 6;
    public int Satellites => Gnss & 0x3F;
    public double DistanceM => DistHCm / 100.0;
}

/// <summary>Codificação/decodificação do quadro de voo de 57 bytes.</summary>
public static class FlightFrameCodec
{
    public const int FrameSize = 57;
    /// <summary>1º byte do quadro (SYSTEM_ID em config.h): funciona como sincronismo.</summary>
    public const byte SystemId = 0xA5;
    /// <summary>O CRC-16/CCITT-FALSE cobre os bytes [0..54] e fica em [55..56].</summary>
    public const int CrcLength = 55;

    public static bool IsValid(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < FrameSize || frame[0] != SystemId) return false;
        ushort expected = BinaryPrimitives.ReadUInt16LittleEndian(frame[CrcLength..]);
        return Crc16.Compute(frame[..CrcLength]) == expected;
    }

    /// <summary>Decodifica um quadro JÁ validado (não confere o CRC).</summary>
    public static FlightSample Decode(ReadOnlySpan<byte> f, long tPcUnixMs) => new(
        Id: f[0],
        Seq: BinaryPrimitives.ReadUInt32LittleEndian(f[1..]),
        TMs: BinaryPrimitives.ReadUInt32LittleEndian(f[5..]),
        AccX: BinaryPrimitives.ReadInt16LittleEndian(f[9..]),
        AccY: BinaryPrimitives.ReadInt16LittleEndian(f[11..]),
        AccZ: BinaryPrimitives.ReadInt16LittleEndian(f[13..]),
        GyrX: BinaryPrimitives.ReadInt16LittleEndian(f[15..]),
        GyrY: BinaryPrimitives.ReadInt16LittleEndian(f[17..]),
        GyrZ: BinaryPrimitives.ReadInt16LittleEndian(f[19..]),
        MagX: BinaryPrimitives.ReadInt16LittleEndian(f[21..]),
        MagY: BinaryPrimitives.ReadInt16LittleEndian(f[23..]),
        MagZ: BinaryPrimitives.ReadInt16LittleEndian(f[25..]),
        PressCPa: BinaryPrimitives.ReadUInt32LittleEndian(f[27..]),
        TempC100: BinaryPrimitives.ReadInt16LittleEndian(f[31..]),
        AltBaroCm: BinaryPrimitives.ReadInt32LittleEndian(f[33..]),
        LatE7: BinaryPrimitives.ReadInt32LittleEndian(f[37..]),
        LonE7: BinaryPrimitives.ReadInt32LittleEndian(f[41..]),
        AltGnssCm: BinaryPrimitives.ReadInt32LittleEndian(f[45..]),
        Gnss: f[49],
        DistHCm: BinaryPrimitives.ReadUInt32LittleEndian(f[50..]),
        Flags: f[54],
        TPcUnixMs: tPcUnixMs);

    /// <summary>Monta um quadro completo (com CRC). Usado pelo simulador e pelos testes.</summary>
    public static void Encode(in FlightSample s, Span<byte> f)
    {
        if (f.Length < FrameSize) throw new ArgumentException($"Destino precisa de {FrameSize} bytes.", nameof(f));
        f[0] = s.Id;
        BinaryPrimitives.WriteUInt32LittleEndian(f[1..], s.Seq);
        BinaryPrimitives.WriteUInt32LittleEndian(f[5..], s.TMs);
        BinaryPrimitives.WriteInt16LittleEndian(f[9..], s.AccX);
        BinaryPrimitives.WriteInt16LittleEndian(f[11..], s.AccY);
        BinaryPrimitives.WriteInt16LittleEndian(f[13..], s.AccZ);
        BinaryPrimitives.WriteInt16LittleEndian(f[15..], s.GyrX);
        BinaryPrimitives.WriteInt16LittleEndian(f[17..], s.GyrY);
        BinaryPrimitives.WriteInt16LittleEndian(f[19..], s.GyrZ);
        BinaryPrimitives.WriteInt16LittleEndian(f[21..], s.MagX);
        BinaryPrimitives.WriteInt16LittleEndian(f[23..], s.MagY);
        BinaryPrimitives.WriteInt16LittleEndian(f[25..], s.MagZ);
        BinaryPrimitives.WriteUInt32LittleEndian(f[27..], s.PressCPa);
        BinaryPrimitives.WriteInt16LittleEndian(f[31..], s.TempC100);
        BinaryPrimitives.WriteInt32LittleEndian(f[33..], s.AltBaroCm);
        BinaryPrimitives.WriteInt32LittleEndian(f[37..], s.LatE7);
        BinaryPrimitives.WriteInt32LittleEndian(f[41..], s.LonE7);
        BinaryPrimitives.WriteInt32LittleEndian(f[45..], s.AltGnssCm);
        f[49] = s.Gnss;
        BinaryPrimitives.WriteUInt32LittleEndian(f[50..], s.DistHCm);
        f[54] = s.Flags;
        BinaryPrimitives.WriteUInt16LittleEndian(f[55..], Crc16.Compute(f[..CrcLength]));
    }

    public static byte[] Encode(in FlightSample s)
    {
        var b = new byte[FrameSize];
        Encode(s, b);
        return b;
    }
}
