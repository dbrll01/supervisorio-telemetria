using Telemetria.Core.Persistence;
using Telemetria.Core.Protocol;

namespace Telemetria.Tests;

/// <summary>Replay e exportação de sessões de voo gravadas.</summary>
public class FlightReplayTests
{
    private static FlightSample Make(uint seq, uint tMs, int altCm, long tPc, bool baro = true) => new(
        Id: FlightFrameCodec.SystemId, Seq: seq, TMs: tMs,
        AccX: 0, AccY: 0, AccZ: 2048, GyrX: 0, GyrY: 0, GyrZ: 0, MagX: 0, MagY: 0, MagZ: 0,
        PressCPa: 9_326_671, TempC100: 2551, AltBaroCm: altCm, LatE7: 0, LonE7: 0, AltGnssCm: 0, Gnss: 0,
        DistHCm: 0, Flags: baro ? FlightSample.FlagBaroOk : (byte)0, TPcUnixMs: tPc);

    private static void ComBanco(Action<TelemetryDatabase, string> teste)
    {
        var dir = Directory.CreateTempSubdirectory("replay_voo_").FullName;
        try { teste(new TelemetryDatabase(Path.Combine(dir, "t.db")), dir); }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static long Gravar(TelemetryDatabase db, IEnumerable<FlightSample> quadros)
    {
        using var w = db.StartFlightSession("teste", null, "TESTE");
        foreach (var q in quadros) w.Add(q);
        return w.SessionId;
    }

    [Fact]
    public void SessaoAntiga_CarregaNoReplay_EExportaCsv() => ComBanco((db, dir) =>
    {
        long id = Gravar(db, Enumerable.Range(0, 100).Select(i => Make((uint)i, (uint)(5000 + i * 40), i * 40, i * 40)));
        Gravar(db, [Make(0, 0, 0, 0)]); // sessão mais nova não atrapalha a antiga

        var h = db.LoadFlight(id);
        Assert.Equal(100, h.Count);
        Assert.Equal(0, h.TimeS[0]);
        Assert.Equal(3.96, h.DurationS, 6);
        Assert.Equal(39.6, h.MaxAltitudeM, 6);
        Assert.Equal(1.0, h.AccNormG[^1], 6);
        Assert.Equal(10.0, h.VerticalSpeedMs[^1], 3);   // 0,4 m a cada 40 ms

        var csv = Path.Combine(dir, "v.csv");
        Assert.Equal(100, db.ExportFlightCsv(id, csv));
        Assert.Equal(101, File.ReadAllLines(csv).Length);
    });

    [Fact]
    public void Velocidade_A4Hz_UsaJanelaDeCercaDe1s() => ComBanco((db, _) =>
    {
        // 10 m/s por 5 s e depois parado: 1,25 s após parar, a velocidade já tem de ser zero.
        long id = Gravar(db, Enumerable.Range(0, 40).Select(i => Make((uint)(i * 6), (uint)(i * 250), Math.Min(i, 20) * 250, i * 250)));
        var h = db.LoadFlight(id);
        Assert.Equal(10.0, h.VerticalSpeedMs[20], 3);
        Assert.Equal(0.0, h.VerticalSpeedMs[25], 3);
    });

    [Fact]
    public void ReinicioDoFoguete_MantemOrdemETempoCrescente() => ComBanco((db, dir) =>
    {
        long id = Gravar(db, [Make(50, 9000, 100, 1000), Make(51, 9040, 110, 1040), Make(0, 500, 0, 3040), Make(1, 540, 10, 3080)]);
        var h = db.LoadFlight(id);
        Assert.Equal([0, 0.04, 2.04, 2.08], h.TimeS.Select(t => Math.Round(t, 6)));

        var csv = Path.Combine(dir, "v.csv");
        db.ExportFlightCsv(id, csv);
        Assert.Equal(["50", "51", "0", "1"], File.ReadAllLines(csv).Skip(1).Select(l => l.Split(';')[0]));
    });

    [Fact]
    public void Janela_ESessaoSemBarometro() => ComBanco((db, _) =>
    {
        long id = Gravar(db, Enumerable.Range(0, 10).Select(i => Make((uint)i, (uint)(i * 1000), 0, i * 1000, baro: false)));
        var h = db.LoadFlight(id);
        Assert.True(double.IsNaN(h.MaxAltitudeM));
        Assert.Equal((2, 6), h.Window(2, 5));
        Assert.Equal((3, 6), h.Window(2.5, 5.5));
    });
}
