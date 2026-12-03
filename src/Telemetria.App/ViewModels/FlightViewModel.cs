using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Telemetria.App.Live;
using Telemetria.Core.Acquisition;
using Telemetria.Core.Persistence;
using Telemetria.Core.Protocol;

namespace Telemetria.App.ViewModels;

/// <summary>
/// Aba Voo: valores instantâneos do foguete (quadro de 57 bytes), indicadores das
/// flags e da qualidade do enlace. Atualizada pelo <see cref="MainViewModel"/> a cada
/// 5 ticks (~6×/s); os gráficos leem direto de <see cref="Live"/> a cada tick.
/// </summary>
public sealed partial class FlightViewModel : ObservableObject
{
    private readonly Func<TelemetryDatabase> _db;
    private readonly Action<string, bool> _status;

    public FlightViewModel(Func<TelemetryDatabase> db, Action<string, bool> status)
    {
        _db = db;
        _status = status;
    }

    public FlightLive Live { get; } = new();

    /// <summary>Sessão de voo da aquisição atual ou da última (para exportar).</summary>
    public long? SessionId { get; set; }

    /// <summary>Há aquisição de voo em andamento. Parado, o painel mostra PARADO, nunca AO VIVO.</summary>
    public bool IsAcquiring { get; set; }

    [ObservableProperty] private LedState _led = LedState.Offline;
    [ObservableProperty] private string _linkText = "SEM DADOS";
    [ObservableProperty] private FlightState _state;
    [ObservableProperty] private string _stateText = "—";

    [ObservableProperty] private double _altitudeM;
    [ObservableProperty] private double _maxAltitudeM;
    [ObservableProperty] private double _verticalSpeedMs;
    [ObservableProperty] private double _pressureHPa;
    [ObservableProperty] private double _temperatureC;

    [ObservableProperty] private double _accNormG;
    [ObservableProperty] private double _accXG;
    [ObservableProperty] private double _accYG;
    [ObservableProperty] private double _accZG;
    [ObservableProperty] private double _gyrXDps;
    [ObservableProperty] private double _gyrYDps;
    [ObservableProperty] private double _gyrZDps;
    [ObservableProperty] private double _magXUt;
    [ObservableProperty] private double _magYUt;
    [ObservableProperty] private double _magZUt;

    [ObservableProperty] private string _gnssText = "—";
    [ObservableProperty] private double _latitude;
    [ObservableProperty] private double _longitude;
    [ObservableProperty] private double _altGnssM;
    [ObservableProperty] private double _distanceM;

    [ObservableProperty] private bool _baroOk;
    [ObservableProperty] private bool _imuOk;
    [ObservableProperty] private bool _magOk;
    [ObservableProperty] private bool _gnssOk;
    [ObservableProperty] private bool _wdtReset;
    [ObservableProperty] private bool _radioReset;

    [ObservableProperty] private long _seq;
    [ObservableProperty] private double _rocketTimeS;
    [ObservableProperty] private double _rateHz;
    [ObservableProperty] private long _frames;
    [ObservableProperty] private long _seqGaps;
    [ObservableProperty] private long _crcErrors;
    [ObservableProperty] private long _resyncs;
    [ObservableProperty] private long _bytesIn;
    [ObservableProperty] private long _batches;
    [ObservableProperty] private double _seqGapPercent;
    [ObservableProperty] private long _restarts;
    [ObservableProperty] private long _framesWritten;
    [ObservableProperty] private long _uiDropped;

    public void Clear()
    {
        Live.Clear();
        Frames = SeqGaps = CrcErrors = Resyncs = Restarts = FramesWritten = UiDropped = BytesIn = Batches = 0;
        SeqGapPercent = 0;
        Update(null);
    }

    public void UpdateLink(FlightAcquisitionService acq)
    {
        var p = acq.Parser;
        Frames = p.FramesOk;
        SeqGaps = p.SeqGaps;
        CrcErrors = p.CrcErrors;
        Resyncs = p.Resyncs;
        Restarts = p.Restarts;
        FramesWritten = acq.FramesWritten;
        UiDropped = acq.UiDropped;
        BytesIn = p.BytesIn;
        Batches = acq.Batches;
        SeqGapPercent = p.SeqGaps == 0 ? 0 : 100.0 * p.SeqGaps / (p.FramesOk + p.SeqGaps);
    }

    public void Update(AcquisitionLinkHint? hint)
    {
        RateHz = IsAcquiring ? Live.MeasuredRateHz : 0;
        if (Live.Last is not { } s)
        {
            Led = LedState.Offline;
            LinkText = hint?.Waiting == true ? "AGUARDANDO" : "SEM DADOS";
            StateText = "—";
            return;
        }

        bool live = IsAcquiring && Live.IsLive;
        Led = !live ? LedState.Offline : (s.WdtReset || s.RadioReset ? LedState.Saturado : LedState.Normal);
        LinkText = live ? "AO VIVO" : IsAcquiring ? "SEM DADOS" : "PARADO";

        State = s.State;
        StateText = s.State switch
        {
            FlightState.Solo => "SOLO",
            FlightState.Subida => "SUBIDA",
            FlightState.Descida => "DESCIDA",
            _ => "POUSADO",
        };

        AltitudeM = s.AltitudeM;
        MaxAltitudeM = double.IsFinite(Live.MaxAltitudeM) ? Live.MaxAltitudeM : 0;
        VerticalSpeedMs = Live.VerticalSpeedMs;
        PressureHPa = s.PressureHPa;
        TemperatureC = s.TemperatureC;

        AccNormG = s.AccNormG;
        AccXG = s.AccXG; AccYG = s.AccYG; AccZG = s.AccZG;
        GyrXDps = s.GyrXDps; GyrYDps = s.GyrYDps; GyrZDps = s.GyrZDps;
        MagXUt = s.MagXUt; MagYUt = s.MagYUt; MagZUt = s.MagZUt;

        GnssText = s.GnssOk
            ? $"fix {s.GnssFixQuality} ({s.Satellites} sat.)"
            : $"sem fix ({s.Satellites} sat.)";
        Latitude = s.LatitudeDeg; Longitude = s.LongitudeDeg;
        AltGnssM = s.AltGnssM; DistanceM = s.DistanceM;

        BaroOk = s.BaroOk; ImuOk = s.ImuOk; MagOk = s.MagOk; GnssOk = s.GnssOk;
        WdtReset = s.WdtReset; RadioReset = s.RadioReset;

        Seq = s.Seq;
        RocketTimeS = s.TimeSeconds;
    }

    [RelayCommand]
    private void ResetMaxAltitude()
    {
        Live.ResetMaxAltitude();
        Update(null);
    }

    [RelayCommand]
    private void ExportCsv()
    {
        if (SessionId is not { } id)
        {
            _status("Nenhuma sessão de voo para exportar: inicie a aquisição com uma origem \"Foguete\" ou exporte uma sessão antiga pela aba Replay.", true);
            return;
        }
        var dlg = new SaveFileDialog
        {
            Filter = "CSV (separado por ponto e vírgula)|*.csv",
            FileName = $"voo_sessao_{id}.csv",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            long rows = _db().ExportFlightCsv(id, dlg.FileName);
            _status($"Sessão de voo #{id}: {rows:N0} quadros exportados para {Path.GetFileName(dlg.FileName)}.", false);
        }
        catch (Exception ex)
        {
            _status("Falha ao exportar: " + ex.Message, true);
        }
    }
}

/// <summary>Contexto para o texto do LED quando ainda não chegou nenhum quadro.</summary>
public sealed record AcquisitionLinkHint(bool Waiting);
