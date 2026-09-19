using Microsoft.Data.Sqlite;
using Telemetria.Core.Protocol;

namespace Telemetria.Core.Persistence;

/// <summary>
/// Gravador de uma sessão — vive no caminho do PRODUTOR (thread serial), para
/// que 100% das amostras sejam gravadas mesmo se a UI travar (§4).
/// </summary>
/// <remarks>
/// Estratégia (§7.2): lote de 500 amostras por transação e INSERT preparado,
/// reutilizado — só os parâmetros são religados. Não é thread-safe.
/// </remarks>
public sealed class SessionWriter : IDisposable
{
    public const int BatchSize = 500;

    private readonly SqliteConnection _conn;
    private readonly SqliteCommand _insSample;
    private readonly SqliteCommand _insEvent;
    private readonly SqliteParameter _pNode, _pSeq, _pTMs, _pTPc, _pCh0, _pCh1, _pCh2, _pFlags;
    private readonly SqliteParameter _pEvT, _pEvTipo, _pEvDet;

    private readonly TelemetrySample[] _samples = new TelemetrySample[BatchSize];
    private int _sampleCount;
    private readonly List<LinkEvent> _events = new();
    private bool _disposed;

    internal SessionWriter(TelemetryDatabase db, string? descricao, int? baud, string? porta)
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

        _insSample = _conn.CreateCommand();
        _insSample.CommandText = """
            INSERT INTO amostra (sessao_id, node_id, seq, t_ms, t_pc_utc, ch0, ch1, ch2, flags)
            VALUES ($s, $n, $q, $t, $pc, $c0, $c1, $c2, $f)
            """;
        _insSample.Parameters.AddWithValue("$s", SessionId);
        _pNode = _insSample.Parameters.Add("$n", SqliteType.Integer);
        _pSeq = _insSample.Parameters.Add("$q", SqliteType.Integer);
        _pTMs = _insSample.Parameters.Add("$t", SqliteType.Integer);
        _pTPc = _insSample.Parameters.Add("$pc", SqliteType.Integer);
        _pCh0 = _insSample.Parameters.Add("$c0", SqliteType.Real);
        _pCh1 = _insSample.Parameters.Add("$c1", SqliteType.Real);
        _pCh2 = _insSample.Parameters.Add("$c2", SqliteType.Integer);
        _pFlags = _insSample.Parameters.Add("$f", SqliteType.Integer);
        _insSample.Prepare();

        _insEvent = _conn.CreateCommand();
        _insEvent.CommandText = "INSERT INTO evento (sessao_id, t_pc_utc, tipo, detalhe) VALUES ($s, $t, $k, $d)";
        _insEvent.Parameters.AddWithValue("$s", SessionId);
        _pEvT = _insEvent.Parameters.Add("$t", SqliteType.Integer);
        _pEvTipo = _insEvent.Parameters.Add("$k", SqliteType.Text);
        _pEvDet = _insEvent.Parameters.Add("$d", SqliteType.Text);
        _insEvent.Prepare();
    }

    public long SessionId { get; }

    /// <summary>Amostras efetivamente gravadas (commitadas).</summary>
    public long SamplesWritten { get; private set; }

    public long EventsWritten { get; private set; }

    /// <summary>Número de commits realizados.</summary>
    public long Batches { get; private set; }

    public int PendingSamples => _sampleCount;

    public void Add(in TelemetrySample s)
    {
        _samples[_sampleCount++] = s;
        if (_sampleCount == BatchSize) Flush();
    }

    public void AddEvent(in LinkEvent e) => _events.Add(e);

    /// <summary>Grava o lote pendente em UMA transação.</summary>
    public void Flush()
    {
        if (_sampleCount == 0 && _events.Count == 0) return;

        using var tx = _conn.BeginTransaction();
        _insSample.Transaction = tx;
        _insEvent.Transaction = tx;

        for (int i = 0; i < _sampleCount; i++)
        {
            ref readonly var s = ref _samples[i];
            _pNode.Value = (long)s.NodeId;
            _pSeq.Value = (long)s.Seq;
            _pTMs.Value = (long)s.TMs;
            _pTPc.Value = s.TPcUnixMs;
            _pCh0.Value = (double)s.Ch0;
            _pCh1.Value = (double)s.Ch1;
            _pCh2.Value = (long)s.Ch2;
            _pFlags.Value = (long)s.Flags;
            _insSample.ExecuteNonQuery();
        }

        foreach (var e in _events)
        {
            _pEvT.Value = e.TPcUnixMs;
            _pEvTipo.Value = e.DbName;
            _pEvDet.Value = e.Detail;
            _insEvent.ExecuteNonQuery();
        }

        tx.Commit();
        SamplesWritten += _sampleCount;
        EventsWritten += _events.Count;
        Batches++;
        _sampleCount = 0;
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
            _insSample.Dispose();
            _insEvent.Dispose();
            _conn.Dispose();
        }
    }
}
