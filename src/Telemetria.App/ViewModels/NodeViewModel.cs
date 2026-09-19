using CommunityToolkit.Mvvm.ComponentModel;

namespace Telemetria.App.ViewModels;

/// <summary>Estado visual do LED de um nó.</summary>
public enum LedState
{
    /// <summary>Sem dados há mais de 1 s.</summary>
    Offline,
    /// <summary>Recebendo, dentro dos limites.</summary>
    Normal,
    /// <summary>Sensor saturado (flag bit1).</summary>
    Saturado,
    /// <summary>Alarme: flag bit0 do nó ou limiar configurado excedido.</summary>
    Alarme,
}

/// <summary>Valores instantâneos e qualidade de enlace de um nó.</summary>
public sealed partial class NodeViewModel(int nodeId) : ObservableObject
{
    public int NodeId { get; } = nodeId;
    public string Title => $"Nó {NodeId}";

    [ObservableProperty] private LedState _led = LedState.Offline;
    [ObservableProperty] private string _ledText = "SEM DADOS";
    [ObservableProperty] private float _ch0;
    [ObservableProperty] private float _ch1;
    [ObservableProperty] private int _ch2;
    [ObservableProperty] private uint _seq;
    [ObservableProperty] private uint _tMs;
    [ObservableProperty] private bool _ch0Alarm;
    [ObservableProperty] private bool _ch1Alarm;
    [ObservableProperty] private bool _ch2Alarm;

    // Qualidade do enlace
    [ObservableProperty] private long _frames;
    [ObservableProperty] private long _lost;
    [ObservableProperty] private double _lossPercent;
    [ObservableProperty] private double _rateHz;
    [ObservableProperty] private double _jitterMs;
    [ObservableProperty] private double _latencyExcessMs;

    // Goertzel
    [ObservableProperty] private double _goertzelAmplitude;
}

/// <summary>Uma linha da tabela de estatísticas (Welford).</summary>
public sealed partial class StatRowViewModel(int nodeId, string channel) : ObservableObject
{
    public int NodeId { get; } = nodeId;
    public string Channel { get; } = channel;

    [ObservableProperty] private ulong _count;
    [ObservableProperty] private double _mean;
    [ObservableProperty] private double _stdDev;
    [ObservableProperty] private double _min;
    [ObservableProperty] private double _max;
}

public sealed record EventRowViewModel(string Hora, string Tipo, string Detalhe);
