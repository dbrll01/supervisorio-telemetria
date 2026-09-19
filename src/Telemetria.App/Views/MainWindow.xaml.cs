using System.ComponentModel;
using System.Windows;
using ScottPlot;
using ScottPlot.Plottables;
using ScottPlot.WPF;
using Telemetria.App.Live;
using Telemetria.App.ViewModels;

namespace Telemetria.App.Views;

/// <summary>
/// Camada de APRESENTAÇÃO (L5). Só desenha: os dados chegam prontos do
/// <see cref="LivePipeline"/>. Regra (§8.2): exatamente UM Refresh() por
/// gráfico por tick — nunca um por amostra.
/// </summary>
public partial class MainWindow : Window
{
    public const int Buckets = 800; // 800 buckets → 1.600 pontos por série

    private static readonly Color Node1Color = Color.FromHex("#1F5FA8");
    private static readonly Color Node2Color = Color.FromHex("#9A4F00");
    private static readonly Color LimitColor = Color.FromHex("#D32F2F");

    private readonly MainViewModel _vm;
    private readonly LivePlot[] _live;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;

        _live =
        [
            new LivePlot(PlotCh0, TelemetryChannel.Ch0, "ch0", canFilter: true),
            new LivePlot(PlotCh1, TelemetryChannel.Ch1, "ch1", canFilter: true),
            new LivePlot(PlotCh2, TelemetryChannel.Ch2, "ch2 (rpm)", canFilter: false),
        ];
        SetupLimits();
        SetupReplayPlot();

        _vm.RenderRequested += RenderLive;
        _vm.PlotSetupChanged += SetupLimits;
        _vm.Replay.FrameReady += RenderReplay;
        Loaded += (_, _) =>
        {
            _vm.Replay.RefreshSessionsCommand.Execute(null);
            if (_vm.DspError is { } err && _vm.Settings.UseNativeDsp)
                _vm.StatusText = "telemetry.dll não carregada — usando kernels C#. (" + err + ")";
        };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Encerra a aquisição: grava o último lote e fecha a sessão no banco.
        _vm.Dispose();
        base.OnClosing(e);
    }

    // ------------------------------------------------------------------ ao vivo

    private void RenderLive()
    {
        var pipeline = _vm.Pipeline;
        bool filtered = _vm.Settings.ShowFiltered;
        foreach (var lp in _live)
            lp.Render(pipeline, filtered && lp.CanFilter);
    }

    private void SetupLimits()
    {
        var s = _vm.Settings;
        _live[0].SetLimits(s.Ch0Min, s.Ch0Max);
        _live[1].SetLimits(s.Ch1Min, s.Ch1Max);
        _live[2].SetLimits(s.Ch2Min, s.Ch2Max);
    }

    /// <summary>Um gráfico ao vivo: um canal, os dois nós sobrepostos.</summary>
    private sealed class LivePlot
    {
        private readonly WpfPlot _control;
        private readonly TelemetryChannel _channel;
        private readonly double[][] _ys = [new double[2 * Buckets], new double[2 * Buckets]];
        private readonly Signal[] _signals;
        private HorizontalLine? _minLine, _maxLine;

        public LivePlot(WpfPlot control, TelemetryChannel channel, string label, bool canFilter)
        {
            _control = control;
            _channel = channel;
            CanFilter = canFilter;

            var plot = control.Plot;
            ApplyStyle(plot);
            plot.YLabel(label);
            plot.XLabel("tempo relativo (s)");

            _signals =
            [
                AddSeries(plot, _ys[0], Node1Color, "Nó 1"),
                AddSeries(plot, _ys[1], Node2Color, "Nó 2"),
            ];
            plot.ShowLegend(Alignment.UpperLeft);
            plot.Axes.SetLimits(-60, 0, -1, 1);
            control.Refresh();
        }

        public bool CanFilter { get; }

        private static Signal AddSeries(Plot plot, double[] ys, Color color, string legend)
        {
            var sig = plot.Add.Signal(ys);
            sig.Color = color;
            sig.LineWidth = 1.5f;
            sig.LegendText = legend;
            sig.IsVisible = false;
            return sig;
        }

        public void SetLimits(double min, double max)
        {
            var plot = _control.Plot;
            if (_minLine != null) plot.Remove(_minLine);
            if (_maxLine != null) plot.Remove(_maxLine);
            _minLine = AddLimit(plot, min);
            _maxLine = AddLimit(plot, max);
            _control.Refresh();
        }

        private static HorizontalLine AddLimit(Plot plot, double y)
        {
            var line = plot.Add.HorizontalLine(y);
            line.Color = LimitColor.WithAlpha(0.6);
            line.LineWidth = 1;
            line.LinePattern = LinePattern.Dashed;
            return line;
        }

        public void Render(LivePipeline pipeline, bool filtered)
        {
            double yMin = double.PositiveInfinity, yMax = double.NegativeInfinity;
            for (int i = 0; i < 2; i++)
            {
                var sig = _signals[i];
                int m = pipeline.RenderSeries(i + 1, _channel, filtered, _ys[i], Buckets,
                                              out double period, out double xOffset, out float min, out float max);
                sig.IsVisible = m > 1;
                if (m <= 1) continue;

                sig.Data.Period = period;
                sig.Data.XOffset = xOffset;
                sig.Data.MaximumIndex = m - 1;
                sig.MaxRenderIndex = m - 1;
                yMin = Math.Min(yMin, min);
                yMax = Math.Max(yMax, max);
            }

            if (double.IsFinite(yMin))
            {
                double pad = Math.Max((yMax - yMin) * 0.08, 1e-3);
                _control.Plot.Axes.SetLimits(-pipeline.WindowSeconds, 0, yMin - pad, yMax + pad);
            }
            _control.Refresh(); // o ÚNICO redraw deste gráfico neste tick
        }
    }

    // ------------------------------------------------------------------ replay

    private void SetupReplayPlot()
    {
        var plot = PlotReplay.Plot;
        ApplyStyle(plot);
        plot.XLabel("tempo desde o início da sessão (s)");
        PlotReplay.Refresh();
    }

    private void RenderReplay(ReplayFrame frame)
    {
        var plot = PlotReplay.Plot;
        plot.Clear();
        plot.YLabel(frame.Channel.ToString().ToLowerInvariant());

        double yMin = double.PositiveInfinity, yMax = double.NegativeInfinity;
        foreach (var s in frame.Series)
        {
            var sig = plot.Add.Signal(s.Ys, s.Period);
            sig.Data.XOffset = s.XOffset;
            sig.Color = s.NodeId == 1 ? Node1Color : Node2Color;
            sig.LineWidth = 1.5f;
            sig.LegendText = $"Nó {s.NodeId}";
            for (int i = 0; i < s.Count; i++)
            {
                yMin = Math.Min(yMin, s.Ys[i]);
                yMax = Math.Max(yMax, s.Ys[i]);
            }
        }

        var cursor = plot.Add.VerticalLine(frame.PositionSeconds);
        cursor.Color = Colors.Black.WithAlpha(0.5);
        cursor.LinePattern = LinePattern.Dotted;

        plot.ShowLegend(Alignment.UpperLeft);
        double x1 = frame.PositionSeconds, x0 = x1 - ReplayViewModel.WindowSeconds;
        if (double.IsFinite(yMin))
        {
            double pad = Math.Max((yMax - yMin) * 0.08, 1e-3);
            plot.Axes.SetLimits(x0, x1, yMin - pad, yMax + pad);
        }
        else
        {
            plot.Axes.SetLimitsX(x0, x1);
        }
        PlotReplay.Refresh();
    }

    // ------------------------------------------------------------------ estilo

    private static void ApplyStyle(Plot plot)
    {
        plot.FigureBackground.Color = Color.FromHex("#F4F5F6");
        plot.DataBackground.Color = Colors.White;
        plot.Axes.Color(Color.FromHex("#5F6870"));
        plot.Grid.MajorLineColor = Color.FromHex("#E3E6E9");
        plot.Legend.FontSize = 11;
    }
}
