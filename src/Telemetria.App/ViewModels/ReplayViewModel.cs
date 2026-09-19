using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Telemetria.App.Live;
using Telemetria.Core.Dsp;
using Telemetria.Core.Persistence;

namespace Telemetria.App.ViewModels;

/// <summary>Uma série pronta para desenhar (já decimada).</summary>
public sealed record ReplaySeries(int NodeId, double[] Ys, int Count, double XOffset, double Period);

public sealed record ReplayFrame(TelemetryChannel Channel, double PositionSeconds, IReadOnlyList<ReplaySeries> Series);

/// <summary>
/// Tela de Replay (§8.1): reproduz uma sessão gravada no SQLite com controle de tempo.
/// Cada posição carrega do banco só a janela de 60 s (consulta pelo índice
/// ix_amostra) e a decima com o mesmo kernel da tela ao vivo.
/// </summary>
public sealed partial class ReplayViewModel : ObservableObject, IDisposable
{
    public const double WindowSeconds = 60;
    public const int Buckets = 800;

    private readonly Func<TelemetryDatabase> _db;
    private readonly IDspKernels _dsp;
    private readonly DispatcherTimer _playTimer;
    private IReadOnlyList<NodeRange> _ranges = [];
    private bool _loading;
    private bool _reloadPending;

    public ReplayViewModel(Func<TelemetryDatabase> db, IDspKernels dsp)
    {
        _db = db;
        _dsp = dsp;
        _playTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _playTimer.Tick += (_, _) => Advance();
    }

    public ObservableCollection<SessionInfo> Sessions { get; } = new();
    public ObservableCollection<EventRow> SessionEvents { get; } = new();
    public IReadOnlyList<double> Speeds { get; } = [0.5, 1, 2, 5, 10, 30];
    public IReadOnlyList<TelemetryChannel> Channels { get; } = Enum.GetValues<TelemetryChannel>();

    /// <summary>A View desenha o quadro quando este evento dispara.</summary>
    public event Action<ReplayFrame>? FrameReady;

    [ObservableProperty] private SessionInfo? _selectedSession;
    [ObservableProperty] private double _durationSeconds;
    [ObservableProperty] private double _positionSeconds;
    [ObservableProperty] private double _speed = 1;
    [ObservableProperty] private TelemetryChannel _selectedChannel = TelemetryChannel.Ch0;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private string _info = "Selecione uma sessão gravada.";

    partial void OnSelectedSessionChanged(SessionInfo? value)
    {
        IsPlaying = false;
        SessionEvents.Clear();
        if (value is null)
        {
            _ranges = [];
            DurationSeconds = 0;
            return;
        }

        try
        {
            var db = _db();
            _ranges = db.GetNodeRanges(value.Id);
            foreach (var e in db.ListEvents(value.Id, 300)) SessionEvents.Add(e);
            DurationSeconds = _ranges.Count == 0 ? 0 : _ranges.Max(r => (r.LastTMs - r.FirstTMs) / 1000.0);
            Info = string.Join("   ·   ", _ranges.Select(r =>
                $"Nó {r.NodeId}: {r.Count:N0} amostras, {(r.LastTMs - r.FirstTMs) / 1000.0:N1} s"));
            if (_ranges.Count == 0) Info = "Sessão sem amostras.";
        }
        catch (Exception ex)
        {
            Info = "Erro ao abrir a sessão: " + ex.Message;
        }

        PositionSeconds = Math.Min(WindowSeconds, DurationSeconds);
        RequestLoad();
    }

    partial void OnPositionSecondsChanged(double value) => RequestLoad();
    partial void OnSelectedChannelChanged(TelemetryChannel value) => RequestLoad();

    partial void OnIsPlayingChanged(bool value)
    {
        if (value) _playTimer.Start();
        else _playTimer.Stop();
    }

    [RelayCommand]
    private void RefreshSessions()
    {
        long? keep = SelectedSession?.Id;
        try
        {
            var list = _db().ListSessions();
            Sessions.Clear();
            foreach (var s in list) Sessions.Add(s);
            if (keep is { } id) SelectedSession = Sessions.FirstOrDefault(s => s.Id == id);
        }
        catch (Exception ex)
        {
            Info = "Erro ao ler o banco: " + ex.Message;
        }
    }

    [RelayCommand]
    private void PlayPause()
    {
        if (SelectedSession is null) return;
        if (!IsPlaying && PositionSeconds >= DurationSeconds) PositionSeconds = 0;
        IsPlaying = !IsPlaying;
    }

    [RelayCommand]
    private void Rewind()
    {
        IsPlaying = false;
        PositionSeconds = Math.Min(WindowSeconds, DurationSeconds);
    }

    [RelayCommand]
    private void ExportCsv()
    {
        if (SelectedSession is not { } s) return;
        var dlg = new SaveFileDialog
        {
            Filter = "CSV (*.csv)|*.csv",
            FileName = $"sessao_{s.Id}_{s.InicioUtc.ToLocalTime():yyyyMMdd_HHmmss}.csv",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            long rows = _db().ExportCsv(s.Id, dlg.FileName);
            Info = $"Exportadas {rows:N0} amostras para {dlg.FileName}";
        }
        catch (Exception ex)
        {
            Info = "Falha ao exportar: " + ex.Message;
        }
    }

    private void Advance()
    {
        double next = PositionSeconds + 0.1 * Speed;
        if (next >= DurationSeconds)
        {
            next = DurationSeconds;
            IsPlaying = false;
        }
        PositionSeconds = next;
    }

    /// <summary>Carrega a janela em segundo plano; pedidos que chegam durante a carga são fundidos.</summary>
    private async void RequestLoad()
    {
        if (SelectedSession is not { } session || _ranges.Count == 0) return;
        if (_loading)
        {
            _reloadPending = true;
            return;
        }

        _loading = true;
        try
        {
            do
            {
                _reloadPending = false;
                double pos = PositionSeconds;
                var ch = SelectedChannel;
                var ranges = _ranges;
                var db = _db();
                var frame = await Task.Run(() => Load(db, session.Id, ranges, ch, pos));
                if (SelectedSession?.Id == session.Id) FrameReady?.Invoke(frame);
            } while (_reloadPending);
        }
        catch (Exception ex)
        {
            Info = "Erro no replay: " + ex.Message;
        }
        finally
        {
            _loading = false;
        }
    }

    private ReplayFrame Load(TelemetryDatabase db, long sessionId, IReadOnlyList<NodeRange> ranges,
                             TelemetryChannel ch, double pos)
    {
        var series = new List<ReplaySeries>();
        var decimated = new float[2 * Buckets];
        foreach (var r in ranges.Where(r => r.NodeId is >= 1 and <= LivePipeline.MaxNodeId))
        {
            double from = Math.Max(0, pos - WindowSeconds);
            var win = db.LoadWindow(sessionId, r.NodeId,
                r.FirstTMs + (uint)(from * 1000), r.FirstTMs + (uint)(pos * 1000));
            if (win.Count < 2) continue;

            float[] src = ch switch
            {
                TelemetryChannel.Ch0 => win.Ch0,
                TelemetryChannel.Ch1 => win.Ch1,
                _ => win.Ch2,
            };
            int m = _dsp.DecimateMinMax(src, decimated, Buckets);
            var ys = new double[m];
            for (int i = 0; i < m; i++) ys[i] = decimated[i];

            double x0 = (win.TMs[0] - r.FirstTMs) / 1000.0;
            double span = (win.TMs[^1] - win.TMs[0]) / 1000.0;
            series.Add(new ReplaySeries(r.NodeId, ys, m, x0, span / Math.Max(1, m - 1)));
        }
        return new ReplayFrame(ch, pos, series);
    }

    public void Dispose() => _playTimer.Stop();
}
