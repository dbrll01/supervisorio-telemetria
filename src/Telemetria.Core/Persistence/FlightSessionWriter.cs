using Microsoft.Data.Sqlite;
using Telemetria.Core.Protocol;

namespace Telemetria.Core.Persistence;

/// <summary>
/// Gravador de uma sessão de VOO (quadros de 57 bytes do foguete) — mesmo contrato do
/// <see cref="SessionWriter"/>: vive na thread produtora, lotes de 500 por transação,
/// INSERT preparado. Os campos são gravados brutos, como no quadro; as conversões
/// ficam na leitura, para que nada se perca por arredondamento.
/// </summary>
public sealed class FlightSessionWriter : IDisposable
{
    public const int BatchSize = 500;

    private static readonly string[] Columns =
    [
        "seq", "t_ms", "t_pc_utc", "acc_x", "acc_y", "acc_z", "gyr_x", "gyr_y", "gyr_z",
        "mag_x", "mag_y", "mag_z", "press_cpa", "temp_c100", "alt_baro_cm", "lat_e7", "lon_e7",
        "alt_gnss_cm", "gnss", "dist_h_cm", "flags",
    ];

    private readonly SqliteConnection _conn;
    private readonly SqliteCommand _ins, _insEvent;
    private readonly SqliteParameter[] _p;
    private readonly SqliteParameter _pEvT, _pEvTipo, _pEvDet;
    private readonly FlightSample[] _batch = new FlightSample[BatchSize];
    private int _count;
    private readonly List<LinkEvent> _events = new();
    private bool _disposed;

    internal FlightSessionWriter(TelemetryDatabase db, string? descricao, int? baud, string? porta)
    {
        _conn = db.Open();
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO sessao (inicio_utc, descricao, baud, porta) VALUES ($i, $d, $b, $p);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$i", TelemetryDatabase.FormatUtc(DateTime.UtcNow));
            cmd.Parameters.AddWithValue("$d", (object?)descricao ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$b", (object?)baud ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$p", (object?)porta ?? DBNull.Value);
            SessionId = (long)cmd.ExecuteScalar()!;
        }

        _ins = _conn.CreateCommand();
        _ins.CommandText = $"INSERT INTO voo_quadro (sessao_id, {string.Join(", ", Columns)}) " +
                           $"VALUES ($s, {string.Join(", ", Columns.Select(c => "$" + c))})";
        _ins.Parameters.AddWithValue("$s", SessionId);
        _p = Columns.Select(c => _ins.Parameters.Add("$" + c, SqliteType.Integer)).ToArray();
        _ins.Prepare();

        _insEvent = _conn.CreateCommand();
        _insEvent.CommandText = "INSERT INTO evento (sessao_id, t_pc_utc, tipo, detalhe) VALUES ($s, $t, $k, $d)";
        _insEvent.Parameters.AddWithValue("$s", SessionId);
        _pEvT = _insEvent.Parameters.Add("$t", SqliteType.Integer);
        _pEvTipo = _insEvent.Parameters.Add("$k", SqliteType.Text);
        _pEvDet = _insEvent.Parameters.Add("$d", SqliteType.Text);
        _insEvent.Prepare();
    }

    public long SessionId { get; }
    public long FramesWritten { get; private set; }
    public long Batches { get; private set; }

    public void Add(in FlightSample s)
    {
        _batch[_count++] = s;
        if (_count == BatchSize) Flush();
    }

    public void AddEvent(in LinkEvent e) => _events.Add(e);

    public void Flush()
    {
        if (_count == 0 && _events.Count == 0) return;
        using var tx = _conn.BeginTransaction();
        _ins.Transaction = tx;
        _insEvent.Transaction = tx;

        for (int i = 0; i < _count; i++)
        {
            ref readonly var s = ref _batch[i];
            long[] v =
            [
                s.Seq, s.TMs, s.TPcUnixMs, s.AccX, s.AccY, s.AccZ, s.GyrX, s.GyrY, s.GyrZ,
                s.MagX, s.MagY, s.MagZ, s.PressCPa, s.TempC100, s.AltBaroCm, s.LatE7, s.LonE7,
                s.AltGnssCm, s.Gnss, s.DistHCm, s.Flags,
            ];
            for (int k = 0; k < v.Length; k++) _p[k].Value = v[k];
            _ins.ExecuteNonQuery();
        }
        foreach (var e in _events)
        {
            _pEvT.Value = e.TPcUnixMs;
            _pEvTipo.Value = e.DbName;
            _pEvDet.Value = e.Detail;
            _insEvent.ExecuteNonQuery();
        }
        tx.Commit();
        FramesWritten += _count;
        Batches++;
        _count = 0;
        _events.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            Flush();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE sessao SET fim_utc = $f WHERE id = $id";
            cmd.Parameters.AddWithValue("$f", TelemetryDatabase.FormatUtc(DateTime.UtcNow));
            cmd.Parameters.AddWithValue("$id", SessionId);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ins.Dispose();
            _insEvent.Dispose();
            _conn.Dispose();
        }
    }
}
