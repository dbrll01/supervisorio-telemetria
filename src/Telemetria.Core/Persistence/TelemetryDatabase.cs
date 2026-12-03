using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Telemetria.Core.Protocol;

namespace Telemetria.Core.Persistence;

public sealed record SessionInfo(
    long Id, DateTime InicioUtc, DateTime? FimUtc, string? Descricao, int? Baud, string? Porta, long Amostras)
{
    public TimeSpan? Duracao => FimUtc is { } fim ? fim - InicioUtc : null;
    public override string ToString() =>
        $"#{Id} · {InicioUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss} · {Descricao ?? "(sem descrição)"} · {Amostras:N0} amostras";
}

public sealed record NodeRange(int NodeId, long Count, uint FirstTMs, uint LastTMs);

public sealed record EventRow(long TPcUnixMs, string Tipo, string? Detalhe);

/// <summary>Série de um nó carregada do banco (replay).</summary>
public sealed class SampleSeries
{
    public required uint[] TMs { get; init; }
    public required float[] Ch0 { get; init; }
    public required float[] Ch1 { get; init; }
    public required float[] Ch2 { get; init; }
    public required byte[] Flags { get; init; }
    public int Count => TMs.Length;
}

/// <summary>
/// Acesso ao arquivo telemetria.db (SQLite em modo WAL, §7).
/// Leituras (replay, listagem, CSV) abrem conexões próprias e podem rodar em
/// paralelo com a gravação graças ao WAL.
/// </summary>
public sealed class TelemetryDatabase
{
    public TelemetryDatabase(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
        }.ToString();

        using var conn = Open();
        Exec(conn, Schema);
    }

    public string Path { get; }
    internal string ConnectionString { get; }

    public const string Schema = """
        CREATE TABLE IF NOT EXISTS sessao (
            id          INTEGER PRIMARY KEY,
            inicio_utc  TEXT    NOT NULL,
            fim_utc     TEXT,
            descricao   TEXT,
            baud        INTEGER,
            porta       TEXT
        );

        CREATE TABLE IF NOT EXISTS amostra (
            sessao_id INTEGER NOT NULL REFERENCES sessao(id),
            node_id   INTEGER NOT NULL,
            seq       INTEGER NOT NULL,
            t_ms      INTEGER NOT NULL,
            t_pc_utc  INTEGER NOT NULL,
            ch0       REAL    NOT NULL,
            ch1       REAL    NOT NULL,
            ch2       INTEGER NOT NULL,
            flags     INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_amostra ON amostra(sessao_id, node_id, t_ms);

        CREATE TABLE IF NOT EXISTS voo_quadro (
            sessao_id   INTEGER NOT NULL REFERENCES sessao(id),
            seq         INTEGER NOT NULL,
            t_ms        INTEGER NOT NULL,
            t_pc_utc    INTEGER NOT NULL,
            acc_x       INTEGER NOT NULL, acc_y INTEGER NOT NULL, acc_z INTEGER NOT NULL,
            gyr_x       INTEGER NOT NULL, gyr_y INTEGER NOT NULL, gyr_z INTEGER NOT NULL,
            mag_x       INTEGER NOT NULL, mag_y INTEGER NOT NULL, mag_z INTEGER NOT NULL,
            press_cpa   INTEGER NOT NULL,
            temp_c100   INTEGER NOT NULL,
            alt_baro_cm INTEGER NOT NULL,
            lat_e7      INTEGER NOT NULL,
            lon_e7      INTEGER NOT NULL,
            alt_gnss_cm INTEGER NOT NULL,
            gnss        INTEGER NOT NULL,
            dist_h_cm   INTEGER NOT NULL,
            flags       INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_voo_quadro ON voo_quadro(sessao_id, t_ms);

        CREATE TABLE IF NOT EXISTS evento (
            sessao_id INTEGER NOT NULL REFERENCES sessao(id),
            t_pc_utc  INTEGER NOT NULL,
            tipo      TEXT    NOT NULL,
            detalhe   TEXT
        );
        """;

    internal SqliteConnection Open()
    {
        var conn = new SqliteConnection(ConnectionString);
        conn.Open();
        // WAL: leitura concorrente durante gravação. NORMAL: equilíbrio durabilidade/throughput.
        Exec(conn, "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON;");
        return conn;
    }

    internal static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Abre uma sessão de gravação e devolve o gravador (uso exclusivo da thread produtora).</summary>
    public SessionWriter StartSession(string? descricao, int? baud, string? porta) =>
        new(this, descricao, baud, porta);

    /// <summary>Abre uma sessão de VOO (quadros de 57 bytes do foguete, tabela voo_quadro).</summary>
    public FlightSessionWriter StartFlightSession(string? descricao, int? baud, string? porta) =>
        new(this, descricao, baud, porta);

    public IReadOnlyList<SessionInfo> ListSessions()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT s.id, s.inicio_utc, s.fim_utc, s.descricao, s.baud, s.porta,
                   (SELECT COUNT(*) FROM amostra a WHERE a.sessao_id = s.id)
                 + (SELECT COUNT(*) FROM voo_quadro v WHERE v.sessao_id = s.id)
            FROM sessao s ORDER BY s.id DESC
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<SessionInfo>();
        while (r.Read())
        {
            list.Add(new SessionInfo(
                r.GetInt64(0),
                ParseUtc(r.GetString(1)),
                r.IsDBNull(2) ? null : ParseUtc(r.GetString(2)),
                r.IsDBNull(3) ? null : r.GetString(3),
                r.IsDBNull(4) ? null : r.GetInt32(4),
                r.IsDBNull(5) ? null : r.GetString(5),
                r.GetInt64(6)));
        }
        return list;
    }

    public IReadOnlyList<NodeRange> GetNodeRanges(long sessionId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT node_id, COUNT(*), MIN(t_ms), MAX(t_ms)
            FROM amostra WHERE sessao_id = $s GROUP BY node_id ORDER BY node_id
            """;
        cmd.Parameters.AddWithValue("$s", sessionId);
        using var r = cmd.ExecuteReader();
        var list = new List<NodeRange>();
        while (r.Read())
            list.Add(new NodeRange(r.GetInt32(0), r.GetInt64(1), (uint)r.GetInt64(2), (uint)r.GetInt64(3)));
        return list;
    }

    /// <summary>Carrega as amostras de um nó com t_ms em [fromMs, toMs] — usa o índice ix_amostra.</summary>
    public SampleSeries LoadWindow(long sessionId, int nodeId, uint fromMs, uint toMs)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT t_ms, ch0, ch1, ch2, flags FROM amostra
            WHERE sessao_id = $s AND node_id = $n AND t_ms BETWEEN $a AND $b
            ORDER BY t_ms
            """;
        cmd.Parameters.AddWithValue("$s", sessionId);
        cmd.Parameters.AddWithValue("$n", nodeId);
        cmd.Parameters.AddWithValue("$a", (long)fromMs);
        cmd.Parameters.AddWithValue("$b", (long)toMs);

        var t = new List<uint>(); var c0 = new List<float>(); var c1 = new List<float>();
        var c2 = new List<float>(); var f = new List<byte>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            t.Add((uint)r.GetInt64(0));
            c0.Add((float)r.GetDouble(1));
            c1.Add((float)r.GetDouble(2));
            c2.Add(r.GetInt32(3));
            f.Add((byte)r.GetInt32(4));
        }
        return new SampleSeries { TMs = [.. t], Ch0 = [.. c0], Ch1 = [.. c1], Ch2 = [.. c2], Flags = [.. f] };
    }

    public IReadOnlyList<EventRow> ListEvents(long sessionId, int limit = 500)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT t_pc_utc, tipo, detalhe FROM evento
            WHERE sessao_id = $s ORDER BY rowid DESC LIMIT $l
            """;
        cmd.Parameters.AddWithValue("$s", sessionId);
        cmd.Parameters.AddWithValue("$l", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<EventRow>();
        while (r.Read())
            list.Add(new EventRow(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)));
        return list;
    }

    /// <summary>Exporta todas as amostras da sessão para CSV (separador ';', decimal com ponto).</summary>
    public long ExportCsv(long sessionId, string csvPath)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT node_id, seq, t_ms, t_pc_utc, ch0, ch1, ch2, flags FROM amostra
            WHERE sessao_id = $s ORDER BY node_id, t_ms
            """;
        cmd.Parameters.AddWithValue("$s", sessionId);

        using var w = new StreamWriter(csvPath, false, new UTF8Encoding(true));
        w.WriteLine("node_id;seq;t_ms;t_pc_utc;ch0;ch1;ch2;flags");
        var inv = CultureInfo.InvariantCulture;
        long rows = 0;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            w.Write(r.GetInt32(0)); w.Write(';');
            w.Write(r.GetInt64(1)); w.Write(';');
            w.Write(r.GetInt64(2)); w.Write(';');
            w.Write(r.GetInt64(3)); w.Write(';');
            w.Write(r.GetDouble(4).ToString("R", inv)); w.Write(';');
            w.Write(r.GetDouble(5).ToString("R", inv)); w.Write(';');
            w.Write(r.GetInt32(6)); w.Write(';');
            w.WriteLine(r.GetInt32(7));
            rows++;
        }
        return rows;
    }

    /// <summary>
    /// Carrega uma sessão de voo inteira para o replay (25 Hz: ~90 mil quadros por hora), na ordem
    /// de chegada. O tempo começa em 0 e continua crescendo mesmo se o foguete reiniciar (t_ms volta a 0).
    /// </summary>
    public FlightHistory LoadFlight(long sessionId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT t_ms, t_pc_utc, acc_x, acc_y, acc_z, press_cpa, temp_c100, alt_baro_cm, flags
            FROM voo_quadro WHERE sessao_id = $s ORDER BY rowid
            """;
        cmd.Parameters.AddWithValue("$s", sessionId);

        var h = new FlightHistory();
        double t = 0;
        long lastMs = 0, lastPc = 0;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            long ms = r.GetInt64(0), pc = r.GetInt64(1);
            if (h.TimeS.Count > 0)
                t += (ms >= lastMs ? ms - lastMs : Math.Max(40, pc - lastPc)) / 1000.0;
            lastMs = ms;
            lastPc = pc;
            double ax = r.GetInt64(2), ay = r.GetInt64(3), az = r.GetInt64(4);
            h.Add(t, r.GetInt64(7) / 100.0, Math.Sqrt(ax * ax + ay * ay + az * az) / FlightSample.AccLsbPerG,
                  r.GetInt64(5) / 10_000.0, r.GetInt64(6) / 100.0, (r.GetInt64(8) & FlightSample.FlagBaroOk) != 0);
        }
        return h;
    }

    /// <summary>
    /// Exporta os quadros de voo da sessão para CSV, já em unidades de engenharia
    /// (separador ';', decimal com ponto). Retorna o número de linhas.
    /// </summary>
    public long ExportFlightCsv(long sessionId, string csvPath)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT seq, t_ms, t_pc_utc, acc_x, acc_y, acc_z, gyr_x, gyr_y, gyr_z, mag_x, mag_y, mag_z,
                   press_cpa, temp_c100, alt_baro_cm, lat_e7, lon_e7, alt_gnss_cm, gnss, dist_h_cm, flags
            FROM voo_quadro WHERE sessao_id = $s ORDER BY rowid
            """;
        cmd.Parameters.AddWithValue("$s", sessionId);

        using var w = new StreamWriter(csvPath, false, new UTF8Encoding(true));
        w.WriteLine("seq;t_s;t_pc_utc;ax_g;ay_g;az_g;gx_dps;gy_dps;gz_dps;mx_uT;my_uT;mz_uT;" +
                    "pressao_hPa;temp_C;alt_baro_m;lat_deg;lon_deg;alt_gnss_m;fix;sats;dist_m;estado;flags");
        var inv = CultureInfo.InvariantCulture;
        long rows = 0;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string F(int i, double k, string fmt) => (r.GetInt64(i) * k).ToString(fmt, inv);
            long gnss = r.GetInt64(18), flags = r.GetInt64(20);
            w.WriteLine(string.Join(';',
                r.GetInt64(0), F(1, 1e-3, "0.000"), r.GetInt64(2),
                F(3, 1 / FlightSample.AccLsbPerG, "0.0000"), F(4, 1 / FlightSample.AccLsbPerG, "0.0000"), F(5, 1 / FlightSample.AccLsbPerG, "0.0000"),
                F(6, 1 / FlightSample.GyrLsbPerDps, "0.00"), F(7, 1 / FlightSample.GyrLsbPerDps, "0.00"), F(8, 1 / FlightSample.GyrLsbPerDps, "0.00"),
                F(9, FlightSample.MagUtPerLsb, "0.00"), F(10, FlightSample.MagUtPerLsb, "0.00"), F(11, FlightSample.MagUtPerLsb, "0.00"),
                F(12, 1e-4, "0.0000"), F(13, 1e-2, "0.00"), F(14, 1e-2, "0.00"),
                F(15, 1e-7, "0.0000000"), F(16, 1e-7, "0.0000000"), F(17, 1e-2, "0.00"),
                gnss >> 6, gnss & 0x3F, F(19, 1e-2, "0.00"), (FlightState)(flags & 3), flags));
            rows++;
        }
        return rows;
    }

    /// <summary>Número de quadros de voo da sessão (0 = sessão dos nós DevKit).</summary>
    public long CountFlightFrames(long sessionId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM voo_quadro WHERE sessao_id = $s";
        cmd.Parameters.AddWithValue("$s", sessionId);
        return (long)cmd.ExecuteScalar()!;
    }

    internal static string FormatUtc(DateTime utc) => utc.ToString("O", CultureInfo.InvariantCulture);

    private static DateTime ParseUtc(string s) =>
        DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
}
