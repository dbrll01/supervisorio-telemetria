using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Telemetria.App.Live;
using Telemetria.Core.Dsp;
using Telemetria.Core.Persistence;

namespace Telemetria.App.ViewModels;

/// <summary>
/// Uma série pronta para desenhar. Nós: já decimada, com período uniforme. Voo (NodeId 0): cada
/// quadro com o próprio tempo em <paramref name="Xs"/>, porque pelo rádio o intervalo varia.
/// </summary>
public sealed record ReplaySeries(int NodeId, double[] Ys, int Count, double XOffset, double Period, double[]? Xs = null);

/// <summary>Grandeza oferecida no replay: um canal dos nós ou uma série do voo.</summary>
public sealed record ReplayChannel(string Label, TelemetryChannel? Node, Func<FlightHistory, List<double>>? Flight)
{
    public override string ToString() => Label;
}

public sealed record ReplayFrame(string Label, double PositionSeconds, IReadOnlyList<ReplaySeries> Series);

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
    private static readonly IReadOnlyList<ReplayChannel> NodeChannels =
        Enum.GetValues<TelemetryChannel>().Select(c => new ReplayChannel(c.ToString().ToLowerInvariant(), c, null)).ToArray();

    private static readonly IReadOnlyList<ReplayChannel> FlightChannels =
    [
        new("Altitude (m)", null, h => h.AltitudeM),
        new("V. vertical (m/s)", null, h => h.VerticalSpeedMs),
        new("Aceleração |a| (g)", null, h => h.AccNormG),
        new("Pressão (hPa)", null, h => h.PressureHPa),
        new("Temperatura (°C)", null, h => h.TemperatureC),
    ];

    private IReadOnlyList<NodeRange> _ranges = [];
    private FlightHistory? _flight;             // != null: a sessão selecionada é de voo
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

    /// <summary>A View desenha o quadro quando este evento dispara.</summary>
    public event Action<ReplayFrame>? FrameReady;

    [ObservableProperty] private SessionInfo? _selectedSession;
    [ObservableProperty] private double _durationSeconds;
    [ObservableProperty] private double _positionSeconds;
    [ObservableProperty] private double _speed = 1;
    [ObservableProperty] private IReadOnlyList<ReplayChannel> _channels = NodeChannels;
    [ObservableProperty] private ReplayChannel? _selectedChannel = NodeChannels[0];
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private string _info = "Selecione uma sessão gravada.";

    partial void OnSelectedSessionChanged(SessionInfo? value)
    {
        IsPlaying = false;
        SessionEvents.Clear();
        _flight = null;
        _ranges = [];
        if (value is null)
        {
            DurationSeconds = 0;
            return;
        }

        try
        {
            var db = _db();
            _ranges = db.GetNodeRanges(value.Id);
            foreach (var e in db.ListEvents(value.Id, 300)) SessionEvents.Add(e);
            if (_ranges.Count == 0 && db.CountFlightFrames(value.Id) > 0) _flight = db.LoadFlight(value.Id);

            var channels = _flight != null ? FlightChannels : NodeChannels;
            if (!ReferenceEquals(channels, Channels))
            {
                Channels = channels;
                SelectedChannel = channels[0];
            }

            DurationSeconds = _flight?.DurationS
                ?? (_ranges.Count == 0 ? 0 : _ranges.Max(r => (r.LastTMs - r.FirstTMs) / 1000.0));
            Info = string.Join("   ·   ", _ranges.Select(r =>
                $"Nó {r.NodeId}: {r.Count:N0} amostras, {(r.LastTMs - r.FirstTMs) / 1000.0:N1} s"));
            if (_flight is { } h)
                Info = $"Voo: {h.Count:N0} quadros, {h.DurationS:N1} s" +
                       (double.IsNaN(h.MaxAltitudeM) ? "" : $"   ·   altitude máxima {h.MaxAltitudeM:N2} m");
            else if (_ranges.Count == 0) Info = "Sessão sem amostras.";
        }
        catch (Exception ex)
        {
            Info = "Erro ao abrir a sessão: " + ex.Message;
        }

        PositionSeconds = Math.Min(WindowSeconds, DurationSeconds);
        RequestLoad();
    }

    partial void OnPositionSecondsChanged(double value) => RequestLoad();
    partial void OnSelectedChannelChanged(ReplayChannel? value) => RequestLoad();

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
            FileName = $"{(_flight != null ? "voo_" : "")}sessao_{s.Id}_{s.InicioUtc.ToLocalTime():yyyyMMdd_HHmmss}.csv",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            long rows = _flight != null ? _db().ExportFlightCsv(s.Id, dlg.FileName) : _db().ExportCsv(s.Id, dlg.FileName);
            Info = $"{(_flight != null ? "Exportados" : "Exportadas")} {rows:N0} {(_flight != null ? "quadros de voo" : "amostras")} para {dlg.FileName}";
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
        if (SelectedSession is null || SelectedChannel is null || (_ranges.Count == 0 && _flight is null)) return;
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
                // Relidos a cada volta: a sessão e o canal podem ter mudado durante a carga.
                if (SelectedSession is not { } current || SelectedChannel is not { } ch) break;
                var ranges = _ranges;
                var flight = _flight;
                if ((flight != null) != (ch.Flight != null)) continue;
                var db = _db();
                var frame = await Task.Run(() => flight != null
                    ? LoadFlightWindow(flight, ch, pos)
                    : Load(db, current.Id, ranges, ch, pos));
                if (SelectedSession?.Id == current.Id) FrameReady?.Invoke(frame);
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
                             ReplayChannel ch, double pos)
    {
        var series = new List<ReplaySeries>();
        var decimated = new float[2 * Buckets];
        foreach (var r in ranges.Where(r => r.NodeId is >= 1 and <= LivePipeline.MaxNodeId))
        {
            double from = Math.Max(0, pos - WindowSeconds);
            var win = db.LoadWindow(sessionId, r.NodeId,
                r.FirstTMs + (uint)(from * 1000), r.FirstTMs + (uint)(pos * 1000));
            if (win.Count < 2) continue;

            float[] src = ch.Node switch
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
        return new ReplayFrame(ch.Label, pos, series);
    }

    /// <summary>Janela de 60 s de uma sessão de voo (até 25 Hz: 1.500 pontos, sem decimação).</summary>
    private static ReplayFrame LoadFlightWindow(FlightHistory h, ReplayChannel ch, double pos)
    {
        var (a, b) = h.Window(Math.Max(0, pos - WindowSeconds), pos);
        int n = b - a;
        if (n < 2) return new ReplayFrame(ch.Label, pos, []);
        var xs = h.TimeS.GetRange(a, n).ToArray();
        var ys = ch.Flight!(h).GetRange(a, n).ToArray();
        return new ReplayFrame(ch.Label, pos, [new ReplaySeries(0, ys, n, xs[0], 0, xs)]);
    }

    public void Dispose() => _playTimer.Stop();
}
