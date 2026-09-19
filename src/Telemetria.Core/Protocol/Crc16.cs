namespace Telemetria.Core.Protocol;

/// <summary>
/// CRC-16/CCITT-FALSE: poly 0x1021, init 0xFFFF, sem reflexão, xorout 0x0000.
/// Vetor de verificação: Compute("123456789") == 0x29B1.
/// </summary>
/// <remarks>
/// Implementação por tabela (256 entradas, gerada uma vez). Produz exatamente o
/// mesmo resultado de <c>tlm_crc16</c> em native/telemetry.c.
/// </remarks>
public static class Crc16
{
    private static readonly ushort[] Table = BuildTable();

    public static ushort Compute(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (byte b in data)
        {
            crc = (ushort)((crc << 8) ^ Table[(byte)((crc >> 8) ^ b)]);
        }
        return crc;
    }

    private static ushort[] BuildTable()
    {
        var table = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            ushort crc = (ushort)(i << 8);
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
            }
            table[i] = crc;
        }
        return table;
    }
}
