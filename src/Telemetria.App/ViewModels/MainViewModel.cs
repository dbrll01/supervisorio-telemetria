using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Telemetria.App.Live;
using Telemetria.App.Services;
using Telemetria.Core.Acquisition;
using Telemetria.Core.Dsp;
using Telemetria.Core.Persistence;

namespace Telemetria.App.ViewModels;

/// <summary>
/// Camada de APLICAÇÃO (L4): orquestra a sessão e o laço de renderização.
/// </summary>
/// <remarks>
/// Laço (§8.2) — um quadro a cada 33 ms (30 fps):
///   1. drena o Channel → RingBuffer, filtrando o bloco novo (DLL C);
///   2. dispara <see cref="RenderRequested"/>: a View decima (DLL C) e faz
///      exatamente UM Refresh() por gráfico;
///   3. a cada 5 ticks atualiza os indicadores numéricos.
/// Esta classe nunca lê a serial; a thread de aquisição nunca toca na UI.
/// <para>O relógio do laço é o CompositionTarget.Rendering (vsync do WPF), limitado
/// a 33 ms. Um DispatcherTimer de 33 ms seria arredondado para múltiplos de 15,6 ms
/// (resolução do timer do Windows) e rodaria a ~21 fps — medido na primeira versão.</para>
/// </remarks>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    public const int FrameIntervalMs = 33;

    private readonly Dispatcher _dispatcher;
    private readonly Stopwatch _frameClock = Stopwatch.StartNew();
    private readonly Stopwatch _fpsClock = Stopwatch.StartNew();
    private int _fpsFrames;
    private long _tick;
    private AcquisitionService? _acq;
    private FlightAcquisitionService? _flightAcq;
    private TelemetryDatabase? _db;

    public MainViewModel()
    {
        Settings = AppSettings.Load();
        Dsp = DspProvider.Create(Settings.UseNativeDsp, out var err);
        DspError = err;
        Pipeline = new LivePipeline(Dsp, SafeRate(Settings.SampleRateHz), SafeCutoff(Settings));

        Nodes = [new NodeViewModel(1), new NodeViewModel(2)];
        foreach (var n in Nodes)
            foreach (var ch in new[] { "ch0", "ch1", "ch2" })
                Stats.Add(new StatRowViewModel(n.NodeId, ch));

        Replay = new ReplayViewModel(() => Database, Dsp);
        Flight = new FlightViewModel(() => Database, (t, e) => SetStatus(t, e));
        RefreshPorts();

        _dispatcher = Dispatcher.CurrentDispatcher;
        CompositionTarget.Rendering += OnRendering;

        StatusText = "Pronto. Escolha a fonte em Configuração e clique em Iniciar.";
    }

    public AppSettings Settings { get; }
    public IDspKernels Dsp { get; private set; }
    public string? DspError { get; private set; }
    public string DspName => Dsp.Name;
    public LivePipeline Pipeline { get; private set; }
    public NodeViewModel[] Nodes { get; }
    public ObservableCollection<StatRowViewModel> Stats { get; } = new();
    public ObservableCollection<EventRowViewModel> Events { get; } = new();
    public ObservableCollection<string> Ports { get; } = new();
    public ReplayViewModel Replay { get; }
    public FlightViewModel Flight { get; }

    /// <summary>Aba selecionada: 0 = Voo, 1 = Monitor (nós DevKit) …</summary>
    [ObservableProperty] private int _selectedTabIndex;

    private static bool IsFlightSource(SourceKind k) => k is SourceKind.FogueteSerial or SourceKind.FogueteSimulador;

    public IReadOnlyList<SourceKind> SourceKinds { get; } = Enum.GetValues<SourceKind>();
    public IReadOnlyList<int> BaudRates { get; } = [9_600, 57_600, 115_200, 230_400, 460_800, 921_600];

    /// <summary>A View redesenha os gráficos quando este evento dispara (1× por tick).</summary>
    public event Action? RenderRequested;

    /// <summary>Limiares ou modo de exibição mudaram: a View reconstrói as linhas de limite.</summary>
    public event Action? PlotSetupChanged;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand))]
    private bool _isRunning;

    public bool IsIdle => !IsRunning;

    /// <summary>A sessão atual (ou a última) é do foguete: a aba Qualidade mostra o cartão dele.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNodeSession))]
    private bool _isFlightSession;

    public bool IsNodeSession => !IsFlightSession;

    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _statusIsError;
    [ObservableProperty] private string _sessionText = "—";
    [ObservableProperty] private double _fps;
    [ObservableProperty] private double _drainedPerSecond;

    // Qualidade do enlace — globais
    [ObservableProperty] private long _bytesIn;
    [ObservableProperty] private long _framesOk;
    [ObservableProperty] private long _crcErrors;
    [ObservableProperty] private long _resyncs;
    [ObservableProperty] private long _lostTotal;
    [ObservableProperty] private double _lossPercentTotal;
    [ObservableProperty] private long _uiDropped;
    [ObservableProperty] private long _samplesWritten;
    [ObservableProperty] private long _batches;
    [ObservableProperty] private double _throughputKBs;
    private long _lastBytes;
    private long _lastDrained;

    public TelemetryDatabase Database => _db ??= new TelemetryDatabase(Settings.DatabasePath);

    // ------------------------------------------------------------------ comandos

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private void Start()
    {
        if (IsFlightSource(Settings.Source))
        {
            StartFlight();
            return;
        }
        try
        {
            ApplySettings();

            ITelemetrySource source = Settings.Source switch
            {
                SourceKind.Serial when string.IsNullOrWhiteSpace(Settings.PortName) =>
                    throw new InvalidOperationException("Selecione a porta COM em Configuração."),
                SourceKind.Serial => new SerialTelemetrySource(Settings.PortName!, Settings.BaudRate),
                _ => new SimulatedTelemetrySource(new SimulationOptions
                {
                    RateHz = Settings.SampleRateHz,
                    LossProbability = Settings.SimLossPercent / 100,
                    CorruptionProbability = Settings.SimCorruptionPercent / 100,
                    NoiseProbability = Settings.SimNoisePercent / 100,
                }),
            };

            Pipeline.Clear();
            Events.Clear();
            string desc = string.IsNullOrWhiteSpace(Settings.SessionDescription)
                ? source.Description
                : Settings.SessionDescription;

            var acq = new AcquisitionService(source, Database, desc);
            acq.Faulted += ex => _dispatcher.BeginInvoke(() => OnAcquisitionFault(ex));
            try
            {
                acq.Start();
            }
            catch
            {
                acq.Dispose();
                throw;
            }

            _acq = acq;
            IsFlightSession = false;
            _lastBytes = 0;
            _lastDrained = 0;
            IsRunning = true;
            IsPaused = false;
            SessionText = $"#{acq.SessionId}";
            SelectedTabIndex = 1;
            SetStatus($"Adquirindo de {source.Description} — gravando sessão #{acq.SessionId} em {Settings.DatabasePath}");
        }
        catch (UnauthorizedAccessException)
        {
            SetStatus($"A porta {Settings.PortName} está em uso por outro programa.", error: true);
        }
        catch (FileNotFoundException)
        {
            SetStatus($"A porta {Settings.PortName} não existe. Confira o cabo, atualize a lista em Configuração (↻) e escolha a porta.", error: true);
        }
        catch (Exception ex)
        {
            SetStatus("Não foi possível iniciar: " + ex.Message, error: true);
        }
    }

    /// <summary>Inicia a aquisição do foguete (quadro de 57 bytes) — aba Voo.</summary>
    private void StartFlight()
    {
        try
        {
            ApplySettings();
            ITelemetrySource source = Settings.Source switch
            {
                SourceKind.FogueteSerial when string.IsNullOrWhiteSpace(Settings.PortName) =>
                    throw new InvalidOperationException("Selecione a porta COM do foguete em Configuração."),
                SourceKind.FogueteSerial => new SerialTelemetrySource(Settings.PortName!, Settings.BaudRate),
                _ => new SimulatedFlightSource(),
            };

            Flight.Clear();
            Events.Clear();
            string desc = string.IsNullOrWhiteSpace(Settings.SessionDescription)
                ? "Foguete · " + source.Description
                : Settings.SessionDescription;

            var acq = new FlightAcquisitionService(source, Database, desc);
            acq.Faulted += ex => _dispatcher.BeginInvoke(() => OnFlightFault(ex));
            try { acq.Start(); }
            catch { acq.Dispose(); throw; }

            _flightAcq = acq;
            Flight.SessionId = acq.SessionId;
            Flight.IsAcquiring = true;
            IsFlightSession = true;
            IsRunning = true;
            IsPaused = false;
            SessionText = $"#{acq.SessionId}";
            SelectedTabIndex = 0;
            SetStatus($"Foguete: adquirindo de {source.Description} (quadro de 57 B) — gravando sessão #{acq.SessionId} em {Settings.DatabasePath}");
        }
        catch (UnauthorizedAccessException)
        {
            SetStatus($"A porta {Settings.PortName} está em uso por outro programa (feche o terminal serial).", error: true);
        }
        catch (FileNotFoundException)
        {
            SetStatus($"A porta {Settings.PortName} não existe. Confira o cabo, atualize a lista em Configuração (↻) e escolha a porta.", error: true);
        }
        catch (Exception ex)
        {
            SetStatus("Não foi possível iniciar: " + ex.Message, error: true);
        }
    }

    private void StopFlight()
    {
        if (_flightAcq is null) return;
        var acq = _flightAcq;
        _flightAcq = null;
        acq.Stop();
        Flight.Live.Drain(acq.Samples);
        Flight.UpdateLink(acq);
        Flight.IsAcquiring = false;
        Flight.Update(null);
        IsRunning = false;
        SetStatus($"Parado. Sessão de voo #{acq.SessionId}: {acq.FramesWritten:N0} quadros gravados. Exporte o CSV na aba Voo ou na aba Replay.");
        acq.Dispose();
        Replay.RefreshSessionsCommand.Execute(null);
    }

    private void OnFlightFault(Exception ex)
    {
        if (_flightAcq is null) return;
        var acq = _flightAcq;
        _flightAcq = null;
        acq.Stop();
        Flight.Live.Drain(acq.Samples);
        Flight.UpdateLink(acq);
        Flight.IsAcquiring = false;
        Flight.Update(null);
        IsRunning = false;
        SetStatus($"Aquisição do foguete interrompida: {ex.Message} — sessão #{acq.SessionId} salva com {acq.FramesWritten:N0} quadros.", error: true);
        acq.Dispose();
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void Stop()
    {
        if (_flightAcq != null) { StopFlight(); return; }
        if (_acq is null) return;
        var acq = _acq;
        _acq = null;
        acq.Stop();
        Pipeline.Drain(acq.Samples); // o que já estava no canal ainda vai para a tela
        UpdateIndicators(acq);
        IsRunning = false;
        SetStatus($"Parado. Sessão #{acq.SessionId}: {acq.SamplesWritten:N0} amostras gravadas em {acq.Batches:N0} lotes.");
        acq.Dispose();
        Replay.RefreshSessionsCommand.Execute(null);
    }

    [RelayCommand]
    private void ResetStats()
    {
        Pipeline.ResetStats();
        UpdateStats();
    }

    [RelayCommand]
    private void RefreshPorts()
    {
        Ports.Clear();
        foreach (var p in SerialTelemetrySource.AvailablePorts()) Ports.Add(p);
        if (Settings.PortName is null && Ports.Count > 0) Settings.PortName = Ports[0];
    }

    [RelayCommand]
    private void SaveSettings()
    {
        try
        {
            ApplySettings();
            SetStatus("Configuração aplicada e salva.");
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void OpenDatabaseFolder()
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(Settings.DatabasePath));
        if (dir != null && Directory.Exists(dir))
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
    }

    // ------------------------------------------------------------------ laço

    private void OnRendering(object? sender, EventArgs e)
    {
        // Monitor de 60 Hz: quadros a cada 16,7 ms → processa 1 a cada 2 (30 fps).
        if (_frameClock.Elapsed.TotalMilliseconds < FrameIntervalMs - 3) return;
        _frameClock.Restart();
        OnTick();
    }

    private void OnTick()
    {
        _tick++;
        var acq = _acq;
        if (acq != null)
        {
            Pipeline.Drain(acq.Samples);
            DrainEvents(acq);
        }
        var flight = _flightAcq;
        if (flight != null)
        {
            Flight.Live.Drain(flight.Samples);
            DrainEvents(flight.TryDequeueEvent);
        }

        if (!IsPaused) RenderRequested?.Invoke();

        _fpsFrames++;
        double elapsed = _fpsClock.Elapsed.TotalSeconds;
        if (elapsed >= 1.0)
        {
            Fps = _fpsFrames / elapsed;
            _fpsFrames = 0;
            if (acq != null)
            {
                ThroughputKBs = (acq.Parser.BytesIn - _lastBytes) / 1024.0 / elapsed;
                _lastBytes = acq.Parser.BytesIn;
                long drained = Pipeline.Nodes.Sum(n => n.Received);
                DrainedPerSecond = (drained - _lastDrained) / elapsed;
                _lastDrained = drained;
                UpdateGoertzel();
            }
            _fpsClock.Restart();
        }

        if (_tick % 5 == 0)
        {
            if (flight != null)
            {
                Flight.UpdateLink(flight);
                Flight.Update(new AcquisitionLinkHint(Waiting: true));
                SamplesWritten = flight.FramesWritten;
            }
            if (acq != null) UpdateIndicators(acq);
            UpdateLeds();
        }
        if (_tick % 15 == 0) UpdateStats();
    }

    private delegate bool EventSource(out Telemetria.Core.Protocol.LinkEvent e);

    private void DrainEvents(AcquisitionService acq) => DrainEvents(acq.TryDequeueEvent);

    private void DrainEvents(EventSource next)
    {
        int n = 0;
        while (n++ < 200 && next(out var e))
        {
            var t = DateTimeOffset.FromUnixTimeMilliseconds(e.TPcUnixMs).ToLocalTime();
            Events.Insert(0, new EventRowViewModel(t.ToString("HH:mm:ss.fff"), e.DbName, e.Detail));
        }
        while (Events.Count > 300) Events.RemoveAt(Events.Count - 1);
    }

    private void UpdateIndicators(AcquisitionService acq)
    {
        var p = acq.Parser;
        BytesIn = p.BytesIn;
        FramesOk = p.FramesOk;
        CrcErrors = p.CrcErrors;
        Resyncs = p.Resyncs;
        LostTotal = p.LostPackets;
        LossPercentTotal = Percent(p.LostPackets, p.FramesOk + p.LostPackets);
        UiDropped = acq.UiDropped;
        SamplesWritten = acq.SamplesWritten;
        Batches = acq.Batches;

        foreach (var vm in Nodes)
        {
            var node = Pipeline.Node(vm.NodeId);
            vm.Frames = p.FramesOfNode(vm.NodeId);
            vm.Lost = p.LostOfNode(vm.NodeId);
            vm.LossPercent = Percent(vm.Lost, vm.Frames + vm.Lost);
            vm.RateHz = node.MeasuredRateHz;
            vm.JitterMs = Math.Sqrt(Dsp.WelfordVariance(node.Offset, 1));
            vm.LatencyExcessMs = node.Offset.N > 0 ? node.Offset.Mean - node.Offset.Min : 0;
        }
    }

    private void UpdateLeds()
    {
        foreach (var vm in Nodes)
        {
            var node = Pipeline.Node(vm.NodeId);
            if (node.Last is not { } s)
            {
                vm.Led = LedState.Offline;
                vm.LedText = "SEM DADOS";
                continue;
            }

            vm.Ch0 = s.Ch0;
            vm.Ch1 = s.Ch1;
            vm.Ch2 = s.Ch2;
            vm.Seq = s.Seq;
            vm.TMs = s.TMs;
            vm.Ch0Alarm = s.Ch0 < Settings.Ch0Min || s.Ch0 > Settings.Ch0Max;
            vm.Ch1Alarm = s.Ch1 < Settings.Ch1Min || s.Ch1 > Settings.Ch1Max;
            vm.Ch2Alarm = s.Ch2 < Settings.Ch2Min || s.Ch2 > Settings.Ch2Max;

            (vm.Led, vm.LedText) = node.IsLive switch
            {
                false => (LedState.Offline, "SEM DADOS"),
                true when s.IsAlarm || vm.Ch0Alarm || vm.Ch1Alarm || vm.Ch2Alarm => (LedState.Alarme, "ALARME"),
                true when s.IsSaturated => (LedState.Saturado, "SATURADO"),
                _ => (LedState.Normal, "NORMAL"),
            };
        }
    }

    private void UpdateStats()
    {
        foreach (var row in Stats)
        {
            var node = Pipeline.Node(row.NodeId);
            int ch = row.Channel[^1] - '0';
            var w = node.Stats[ch];
            row.Count = w.N;
            row.Mean = w.Mean;
            row.StdDev = Math.Sqrt(Dsp.WelfordVariance(w, 1));
            row.Min = w.N > 0 ? w.Min : 0;
            row.Max = w.N > 0 ? w.Max : 0;
        }
    }

    private void UpdateGoertzel()
    {
        // Janela de 2 s do ch0 bruto de cada nó.
        int n = (int)(2 * Pipeline.SampleRateHz);
        foreach (var vm in Nodes)
        {
            var x = Pipeline.Latest(vm.NodeId, TelemetryChannel.Ch0, n);
            vm.GoertzelAmplitude = x.Length > 16
                ? Dsp.GoertzelAmplitude(x, Pipeline.SampleRateHz, Settings.GoertzelHz)
                : 0;
        }
    }

    private void OnAcquisitionFault(Exception ex)
    {
        if (_acq is null) return;
        var acq = _acq;
        _acq = null;
        acq.Stop();
        Pipeline.Drain(acq.Samples);
        UpdateIndicators(acq);
        IsRunning = false;
        SetStatus($"Aquisição interrompida: {ex.Message} — sessão #{acq.SessionId} salva com {acq.SamplesWritten:N0} amostras.",
                  error: true);
        acq.Dispose();
    }

    // ------------------------------------------------------------------ suporte

    private void ApplySettings()
    {
        if (!(Settings.SampleRateHz is > 0 and <= LivePipeline.MaxHz))
            throw new InvalidOperationException($"Taxa de amostragem deve estar entre 1 e {LivePipeline.MaxHz} Hz.");
        if (!(Settings.CutoffHz > 0 && Settings.CutoffHz < Settings.SampleRateHz / 2))
            throw new InvalidOperationException("A frequência de corte deve ficar entre 0 e fs/2 (Nyquist).");

        if (Settings.UseNativeDsp != Dsp.IsNative && !IsRunning)
        {
            Dsp = DspProvider.Create(Settings.UseNativeDsp, out var err);
            DspError = err;
            Pipeline = new LivePipeline(Dsp, Settings.SampleRateHz, Settings.CutoffHz);
            OnPropertyChanged(nameof(DspName));
            OnPropertyChanged(nameof(Pipeline));
        }
        else if (Settings.SampleRateHz != Pipeline.SampleRateHz || Settings.CutoffHz != Pipeline.CutoffHz)
        {
            Pipeline.Configure(Settings.SampleRateHz, Settings.CutoffHz);
        }

        if (_db != null && !string.Equals(_db.Path, Path.GetFullPath(Settings.DatabasePath), StringComparison.OrdinalIgnoreCase))
            _db = null; // novo arquivo de banco

        Settings.Save();
        PlotSetupChanged?.Invoke();
        Replay.RefreshSessionsCommand.Execute(null);
    }

    private void SetStatus(string text, bool error = false)
    {
        StatusText = text;
        StatusIsError = error;
    }

    private static double Percent(long part, long total) => total == 0 ? 0 : 100.0 * part / total;
    private static double SafeRate(double fs) => fs is > 0 and <= LivePipeline.MaxHz ? fs : 240;
    private static double SafeCutoff(AppSettings s) =>
        s.CutoffHz > 0 && s.CutoffHz < SafeRate(s.SampleRateHz) / 2 ? s.CutoffHz : SafeRate(s.SampleRateHz) / 8;

    public void Dispose()
    {
        CompositionTarget.Rendering -= OnRendering;
        if (_acq != null || _flightAcq != null) Stop();
        Replay.Dispose();
    }
}
