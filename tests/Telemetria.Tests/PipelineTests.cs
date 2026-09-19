using Telemetria.Core.Acquisition;
using Telemetria.Core.Buffers;
using Telemetria.Core.Persistence;
using Telemetria.Core.Protocol;

namespace Telemetria.Tests;

public class RingBufferTests
{
    [Fact]
    public void CopyLatest_RetornaOrdemCronologica_AposDarVolta()
    {
        var rb = new RingBuffer<int>(5);
        for (int i = 1; i <= 8; i++) rb.Add(i);
        var dest = new int[5];
        Assert.Equal(5, rb.CopyLatest(5, dest));
        Assert.Equal([4, 5, 6, 7, 8], dest);
        Assert.Equal(8, rb.Last);
    }

    [Fact]
    public void AddRange_MaiorQueCapacidade_MantemSoOsUltimos()
    {
        var rb = new RingBuffer<int>(4);
        rb.Add(99);
        rb.AddRange(Enumerable.Range(1, 10).ToArray());
        var dest = new int[4];
        rb.CopyLatest(4, dest);
        Assert.Equal([7, 8, 9, 10], dest);
    }

    [Fact]
    public void AddRange_Parcial_EquivaleAAddUmAUm()
    {
        var a = new RingBuffer<int>(7);
        var b = new RingBuffer<int>(7);
        var rng = new Random(2);
        int v = 0;
        for (int round = 0; round < 50; round++)
        {
            var chunk = Enumerable.Range(v, rng.Next(0, 5)).ToArray();
            v += chunk.Length;
            a.AddRange(chunk);
            foreach (int x in chunk) b.Add(x);
            var da = new int[7]; var db = new int[7];
            Assert.Equal(b.CopyLatest(7, db), a.CopyLatest(7, da));
            Assert.Equal(db, da);
        }
    }
}

/// <summary>Fonte em memória: entrega um fluxo pré-gerado o mais rápido possível.</summary>
internal sealed class MemorySource(byte[] data, int chunk) : ITelemetrySource
{
    private int _pos;
    public string Description => "memória";
    public string? PortName => "MEM";
    public int? BaudRate => 921_600;
    public bool Drained => _pos >= data.Length;
    public void Open() { }
    public int Read(Span<byte> buffer)
    {
        if (Drained) { Thread.Sleep(1); return 0; }
        int n = Math.Min(Math.Min(chunk, buffer.Length), data.Length - _pos);
        data.AsSpan(_pos, n).CopyTo(buffer);
        _pos += n;
        return n;
    }
    public void Dispose() { }
}

public class PipelineTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"telemetria-test-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
            try { File.Delete(f); } catch { /* arquivo ainda preso pelo SQLite */ }
    }

    [Fact]
    public void SessionWriter_GravaEmLotes_EFechaSessao()
    {
        var db = new TelemetryDatabase(_dbPath);
        using (var w = db.StartSession("teste", 115200, "COM9"))
        {
            for (uint i = 0; i < 1234; i++)
                w.Add(new TelemetrySample(1, 0, i, i * 4, i, -i, (ushort)i, 1_700_000_000_000 + i));
            w.AddEvent(new LinkEvent(LinkEventKind.PerdaSeq, 1, "teste"));
            Assert.Equal(1000, w.SamplesWritten); // 2 lotes de 500 já commitados
            Assert.Equal(234, w.PendingSamples);
        }

        var s = Assert.Single(db.ListSessions());
        Assert.Equal(1234, s.Amostras);
        Assert.NotNull(s.FimUtc);
        Assert.Equal("teste", s.Descricao);

        var range = Assert.Single(db.GetNodeRanges(s.Id));
        Assert.Equal(0u, range.FirstTMs);
        Assert.Equal(1233u * 4, range.LastTMs);

        var win = db.LoadWindow(s.Id, 1, 400, 799);
        Assert.Equal(100, win.Count);
        Assert.Equal(100f, win.Ch0[0]);

        Assert.Equal("PERDA_SEQ", Assert.Single(db.ListEvents(s.Id)).Tipo);

        string csv = _dbPath + ".csv";
        try
        {
            Assert.Equal(1234, db.ExportCsv(s.Id, csv));
            Assert.Equal(1235, File.ReadAllLines(csv).Length);
        }
        finally { File.Delete(csv); }
    }

    [Fact]
    public void Aquisicao_PontaAPonta_GravaCemPorCentoEEntregaNoCanal()
    {
        var gen = new FrameGenerator(new SimulationOptions
        {
            RateHz = 1000, NoiseProbability = 0.01, CorruptionProbability = 0.005,
            LossProbability = 0.005, Seed = 4,
        });
        var ms = new MemoryStream();
        var buf = new byte[256];
        for (int i = 0; i < 5000; i++) ms.Write(buf, 0, gen.NextTick(buf));

        var source = new MemorySource(ms.ToArray(), 4096);
        var db = new TelemetryDatabase(_dbPath);
        var acq = new AcquisitionService(source, db, "e2e");
        acq.Start();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!source.Drained && DateTime.UtcNow < deadline) Thread.Sleep(10);
        acq.Stop();

        Assert.Null(acq.Fault);
        long frames = acq.Parser.FramesOk;
        Assert.True(frames > 9_800, $"frames = {frames}");

        int inChannel = 0;
        while (acq.Samples.TryRead(out _)) inChannel++;
        Assert.Equal(frames, inChannel);

        var session = Assert.Single(db.ListSessions());
        Assert.Equal(frames, session.Amostras);                 // 100% gravado
        Assert.NotEmpty(db.ListEvents(session.Id));              // CRC/perda registrados
    }

    [Fact]
    public void Backpressure_CanalCheio_DescartaSoDaTela_BancoRecebeTudo()
    {
        var gen = new FrameGenerator(new SimulationOptions { RateHz = 1000, Seed = 8 });
        var ms = new MemoryStream();
        var buf = new byte[256];
        for (int i = 0; i < 3000; i++) ms.Write(buf, 0, gen.NextTick(buf));

        var source = new MemorySource(ms.ToArray(), 4096);
        var db = new TelemetryDatabase(_dbPath);
        // Canal minúsculo e ninguém drenando: simula a UI travada.
        var acq = new AcquisitionService(source, db, "backpressure", channelCapacity: 100);
        acq.Start();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!source.Drained && DateTime.UtcNow < deadline) Thread.Sleep(10);
        acq.Stop();

        Assert.Equal(6000, acq.Parser.FramesOk);
        Assert.Equal(6000 - 100, acq.UiDropped);
        Assert.Equal(6000, Assert.Single(db.ListSessions()).Amostras);
    }
}
