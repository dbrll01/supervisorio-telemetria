using Telemetria.Core.Acquisition;
using Telemetria.Core.Protocol;

namespace Telemetria.Tests;

internal sealed class FlightListSink : IFlightSink
{
    public List<FlightSample> Samples { get; } = new();
    public List<LinkEvent> Events { get; } = new();
    public void OnFlight(in FlightSample sample) => Samples.Add(sample);
    public void OnLinkEvent(in LinkEvent linkEvent) => Events.Add(linkEvent);
}

/// <summary>Quadro de voo de 57 bytes do foguete Prometeu (firmware_telemetria/src/frame.h).</summary>
public class FlightProtocolTests
{
    /// <summary>
    /// Quadro REAL capturado da USB do protótipo (STM32F411, comando "bin") em 26/11/2026:
    /// seq 113, t = 4,975 s, 932,6671 hPa, 25,51 °C, 0,64 m, só o barômetro ativo.
    /// </summary>
    private const string RealFrameHex =
        "a5710000006f1300000000000000000000000000000000000000004f508e00f70940000000000000000000000000000000000000000004f33d";

    private static FlightSample Make(uint seq) => new(
        Id: FlightFrameCodec.SystemId, Seq: seq, TMs: 1000 + seq * 40,
        AccX: -12, AccY: 34, AccZ: 2048, GyrX: 164, GyrY: -328, GyrZ: 0,
        MagX: 100, MagY: -20, MagZ: -300, PressCPa: 9_326_671, TempC100: 2551, AltBaroCm: (int)seq * 10,
        LatE7: -243_250_000, LonE7: -506_150_000, AltGnssCm: 77_000, Gnss: (1 << 6) | 9, DistHCm: 1234,
        Flags: (byte)(FlightSample.FlagBaroOk | FlightSample.FlagImuOk | (byte)FlightState.Subida), TPcUnixMs: 0);

    [Fact]
    public void QuadroReal_DoPrototipo_TemCrcValido_EDecodificaCorreto()
    {
        var f = Convert.FromHexString(RealFrameHex);
        Assert.Equal(FlightFrameCodec.FrameSize, f.Length);
        Assert.True(FlightFrameCodec.IsValid(f));

        var s = FlightFrameCodec.Decode(f, 0);
        Assert.Equal(113u, s.Seq);
        Assert.Equal(4975u, s.TMs);
        Assert.Equal(932.6671, s.PressureHPa, 4);
        Assert.Equal(25.51, s.TemperatureC, 2);
        Assert.Equal(0.64, s.AltitudeM, 2);
        Assert.Equal(FlightState.Solo, s.State);
        Assert.True(s.BaroOk);
        Assert.False(s.ImuOk);
        Assert.False(s.GnssOk);
    }

    [Fact]
    public void Roundtrip_EncodeDecode_Exato()
    {
        var a = Make(42);
        var b = FlightFrameCodec.Decode(FlightFrameCodec.Encode(a), 0);
        Assert.Equal(a, b);
        Assert.Equal(1.0, b.AccZG, 6);
        Assert.Equal(10.0, b.GyrXDps, 6);
        Assert.Equal(9, b.Satellites);
        Assert.Equal(1, b.GnssFixQuality);
        Assert.Equal(-24.325, b.LatitudeDeg, 7);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(56)]
    [InlineData(57)]
    [InlineData(500)]
    public void Fragmentacao_QualquerTamanhoDeBloco_SemPerdas(int chunk)
    {
        var stream = Enumerable.Range(0, 300).SelectMany(i => FlightFrameCodec.Encode(Make((uint)i))).ToArray();
        var parser = new FlightFrameParser();
        var sink = new FlightListSink();
        for (int i = 0; i < stream.Length; i += chunk)
            parser.Append(stream.AsSpan(i, Math.Min(chunk, stream.Length - i)), 0, sink);

        Assert.Equal(300, sink.Samples.Count);
        Assert.Equal(0, parser.CrcErrors);
        Assert.Equal(0, parser.SeqGaps);
    }

    [Fact]
    public void TextoAntesDoBinario_EhDescartado_ESincroniza()
    {
        // O protótipo manda o cabeçalho em texto ao abrir a porta, antes de "bin".
        var texto = System.Text.Encoding.ASCII.GetBytes("=== Telemetria Prometeu ===\r\nt=3.1s seq=67 SOLO\r\n");
        var stream = texto.Concat(FlightFrameCodec.Encode(Make(1))).Concat(FlightFrameCodec.Encode(Make(2))).ToArray();
        var parser = new FlightFrameParser();
        var sink = new FlightListSink();
        parser.Append(stream, 0, sink);

        Assert.Equal(2, sink.Samples.Count);
        Assert.Equal(texto.Length, parser.Resyncs);
    }

    [Fact]
    public void BitCorrompido_EhRejeitado_EOQuadroSeguinteSobrevive()
    {
        var f1 = FlightFrameCodec.Encode(Make(1));
        var f2 = FlightFrameCodec.Encode(Make(2));
        var f3 = FlightFrameCodec.Encode(Make(3));
        f2[30] ^= 0x10;
        var parser = new FlightFrameParser();
        var sink = new FlightListSink();
        parser.Append([.. f1, .. f2, .. f3], 0, sink);

        Assert.Equal([1u, 3u], sink.Samples.Select(s => s.Seq));
        Assert.Equal(1, parser.CrcErrors);
        Assert.Equal(1, parser.SeqGaps);   // o seq 2 foi rejeitado: conta como não visto
    }

    [Fact]
    public void ReinicioDoFoguete_EhDetectado()
    {
        var parser = new FlightFrameParser();
        var sink = new FlightListSink();
        parser.Append([.. FlightFrameCodec.Encode(Make(500)), .. FlightFrameCodec.Encode(Make(0))], 0, sink);
        Assert.Equal(1, parser.Restarts);
        Assert.Contains(sink.Events, e => e.Kind == LinkEventKind.ReinicioNo);
    }

    [Fact]
    public void Simulador_GeraQuadrosValidos_EPercorreTodasAsFases()
    {
        var sim = new FlightSimulator();
        var parser = new FlightFrameParser();
        var sink = new FlightListSink();
        var buf = new byte[FlightFrameCodec.FrameSize];
        for (int i = 0; i < 25 * 120; i++)
        {
            sim.NextFrame(buf);
            parser.Append(buf, 0, sink);
        }

        Assert.Equal(3000, sink.Samples.Count);
        Assert.Equal(0, parser.CrcErrors);
        var fases = sink.Samples.Select(s => s.State).Distinct().ToList();
        Assert.Equal([FlightState.Solo, FlightState.Subida, FlightState.Descida, FlightState.Pousado], fases);
        double apogeu = sink.Samples.Max(s => s.AltitudeM);
        Assert.InRange(apogeu, 300, 600);
    }
}
