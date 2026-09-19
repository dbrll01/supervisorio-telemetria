using System.Text;
using Telemetria.Core.Acquisition;
using Telemetria.Core.Protocol;

namespace Telemetria.Tests;

/// <summary>Coletor de saídas do parser para os testes.</summary>
internal sealed class ListSink : IFrameSink
{
    public List<TelemetrySample> Samples { get; } = new();
    public List<LinkEvent> Events { get; } = new();
    public void OnSample(in TelemetrySample sample) => Samples.Add(sample);
    public void OnLinkEvent(in LinkEvent linkEvent) => Events.Add(linkEvent);
}

/// <summary>Matriz de testes do protocolo — ARQUITETURA.md §10.2 / §5.4.</summary>
public class ProtocolTests
{
    private static TelemetrySample MakeSample(uint seq, byte node = 1) => new(
        NodeId: node, Flags: (byte)(seq % 4), Seq: seq, TMs: 1000 + seq * 4,
        Ch0: MathF.Sin(seq * 0.1f), Ch1: seq * 0.25f - 7.5f, Ch2: (ushort)(seq * 13), TPcUnixMs: 0);

    [Fact]
    public void Crc16_VetorPadrao_123456789_e_0x29B1()
    {
        Assert.Equal(0x29B1, Crc16.Compute(Encoding.ASCII.GetBytes("123456789")));
    }

    [Fact]
    public void Frame_TemExatamente24Bytes_ComSyncAA55()
    {
        var bytes = FrameCodec.Encode(MakeSample(1));
        Assert.Equal(24, bytes.Length);
        Assert.Equal(0xAA, bytes[0]);
        Assert.Equal(0x55, bytes[1]);
        Assert.True(FrameCodec.IsValid(bytes));
    }

    [Fact]
    public void Roundtrip_EncodeDecode_Exato()
    {
        for (uint i = 0; i < 1000; i++)
        {
            var s = MakeSample(i, (byte)(1 + i % 2));
            var back = FrameCodec.Decode(FrameCodec.Encode(s), 0);
            Assert.Equal(s, back);
        }
    }

    [Fact]
    public void Fuzz_Fragmentacao1a7Bytes_2000Frames_ZeroPerdas()
    {
        var rng = new Random(42);
        var stream = new MemoryStream();
        var sent = new List<TelemetrySample>();
        for (uint i = 0; i < 2000; i++)
        {
            var s = MakeSample(i, (byte)(1 + i % 2));
            sent.Add(s);
            stream.Write(FrameCodec.Encode(s));
        }
        byte[] all = stream.ToArray();

        var parser = new FrameParser();
        var sink = new ListSink();
        for (int pos = 0; pos < all.Length;)
        {
            int n = Math.Min(rng.Next(1, 8), all.Length - pos);
            parser.Append(all.AsSpan(pos, n), 0, sink);
            pos += n;
        }

        Assert.Equal(sent, sink.Samples);
        Assert.Equal(0, parser.CrcErrors);
        Assert.Equal(0, parser.Resyncs);
        Assert.Equal(0, parser.PendingBytes);
    }

    [Fact]
    public void Robustez_RuidoComSyncFalso_500de500Recuperados()
    {
        var rng = new Random(7);
        var stream = new MemoryStream();
        var sent = new List<TelemetrySample>();
        for (uint i = 0; i < 500; i++)
        {
            // Ruído com um AA 55 falso antes de cada frame legítimo.
            int noiseLen = rng.Next(0, 10);
            for (int k = 0; k < noiseLen; k++) stream.WriteByte((byte)rng.Next(256));
            stream.WriteByte(0xAA);
            stream.WriteByte(0x55);
            for (int k = 0; k < rng.Next(0, 6); k++) stream.WriteByte((byte)rng.Next(256));

            var s = MakeSample(i);
            sent.Add(s);
            stream.Write(FrameCodec.Encode(s));
        }
        byte[] all = stream.ToArray();

        var parser = new FrameParser();
        var sink = new ListSink();
        for (int pos = 0; pos < all.Length;)
        {
            int n = Math.Min(rng.Next(1, 64), all.Length - pos);
            parser.Append(all.AsSpan(pos, n), 0, sink);
            pos += n;
        }

        Assert.Equal(sent, sink.Samples);             // 100% recuperados
        Assert.True(parser.CrcErrors >= 500);          // cada AA 55 falso foi rejeitado pelo CRC
        Assert.True(parser.Resyncs > 0);
        Assert.Equal(0, parser.LostPackets);
    }

    [Fact]
    public void SyncFalsoNaoConsomeFrameLegitimoLogoAtras()
    {
        // AA 55 falso seguido IMEDIATAMENTE de um frame válido: avançar 24 bytes
        // após o CRC ruim engoliria o frame. O parser avança só 1.
        var s = MakeSample(5);
        byte[] data = [0xAA, 0x55, 0x01, 0x02, .. FrameCodec.Encode(s)];
        var sink = new ListSink();
        new FrameParser().Append(data, 0, sink);
        Assert.Equal([s], sink.Samples);
    }

    [Fact]
    public void Integridade_CorrupcaoDe1Bit_100PorcentoDetectada()
    {
        var rng = new Random(123);
        int detected = 0;
        const int attempts = 1000;
        for (int i = 0; i < attempts; i++)
        {
            byte[] frame = FrameCodec.Encode(MakeSample((uint)rng.Next()));
            int bit = rng.Next(0, 24 * 8);
            frame[bit / 8] ^= (byte)(1 << (bit % 8));
            if (!FrameCodec.IsValid(frame)) detected++;
        }
        Assert.Equal(attempts, detected);
    }

    [Fact]
    public void Integridade_TodosOs192BitsDoFrame_Detectados()
    {
        byte[] original = FrameCodec.Encode(MakeSample(99));
        for (int bit = 0; bit < 24 * 8; bit++)
        {
            byte[] f = (byte[])original.Clone();
            f[bit / 8] ^= (byte)(1 << (bit % 8));
            Assert.False(FrameCodec.IsValid(f), $"bit {bit} não detectado");
        }
    }

    [Fact]
    public void GapDeSequencia_10para13_Reporta2Perdidos()
    {
        var parser = new FrameParser();
        var sink = new ListSink();
        parser.Append(FrameCodec.Encode(MakeSample(10)), 0, sink);
        parser.Append(FrameCodec.Encode(MakeSample(13)), 0, sink);

        Assert.Equal(2, parser.LostPackets);
        Assert.Equal(2, parser.LostOfNode(1));
        Assert.Contains(sink.Events, e => e.Kind == LinkEventKind.PerdaSeq);
    }

    [Fact]
    public void Sequencia_EhRastreadaPorNo()
    {
        var parser = new FrameParser();
        var sink = new ListSink();
        // Intercalados: nó 1 seq 0,1,2 e nó 2 seq 0,1,2 — nenhuma perda.
        for (uint i = 0; i < 3; i++)
        {
            parser.Append(FrameCodec.Encode(MakeSample(i, 1)), 0, sink);
            parser.Append(FrameCodec.Encode(MakeSample(i, 2)), 0, sink);
        }
        Assert.Equal(0, parser.LostPackets);
        Assert.Equal(3, parser.FramesOfNode(1));
        Assert.Equal(3, parser.FramesOfNode(2));
    }

    [Fact]
    public void Simulador_ComPerdaCorrupcaoERuido_ParserContabilizaTudo()
    {
        var gen = new FrameGenerator(new SimulationOptions
        {
            RateHz = 1000, LossProbability = 0.01, CorruptionProbability = 0.01,
            NoiseProbability = 0.02, Seed = 1,
        });
        var parser = new FrameParser();
        var sink = new ListSink();
        var buf = new byte[256];
        for (int i = 0; i < 20_000; i++)
        {
            int n = gen.NextTick(buf);
            parser.Append(buf.AsSpan(0, n), 0, sink);
        }

        // Todo frame que chegou íntegro foi emitido, e nenhum frame corrompido passou.
        Assert.True(parser.FramesOk > 38_000);
        Assert.True(parser.CrcErrors > 0);
        Assert.True(parser.LostPackets > 0);
        Assert.All(sink.Samples, s => Assert.InRange(s.NodeId, (byte)1, (byte)2));
    }
}
