using System.Diagnostics;
using System.IO.Ports;

namespace Telemetria.Core.Acquisition;

/// <summary>
/// Origem do fluxo de bytes — a FRONTEIRA do sistema (§1). Tudo depois
/// dela só conhece bytes; trocar serial por simulador não muda nada acima.
/// </summary>
public interface ITelemetrySource : IDisposable
{
    string Description { get; }
    string? PortName { get; }
    int? BaudRate { get; }

    void Open();

    /// <summary>
    /// Bloqueia até chegarem bytes ou até um timeout curto (~100 ms).
    /// Retorna 0 no timeout. Lança IOException se o dispositivo sumir.
    /// </summary>
    int Read(Span<byte> buffer);

    /// <summary>Envia bytes ao dispositivo (ex.: o comando "bin" do foguete). Fontes só de leitura ignoram.</summary>
    void Write(ReadOnlySpan<byte> data) { }

    /// <summary>Descarta o que já chegou e ainda não foi lido.</summary>
    void DiscardInput() { }
}

/// <summary>Receptor real: porta COM (USB-CDC) via System.IO.Ports.</summary>
public sealed class SerialTelemetrySource : ITelemetrySource
{
    private readonly SerialPort _port;

    public SerialTelemetrySource(string portName, int baudRate)
    {
        _port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            ReadTimeout = 100,
            // Buffer do driver grande: absorve pausas da thread sem estourar.
            ReadBufferSize = 1 << 20,
            // Muitos receptores USB-CDC só transmitem com DTR ativo.
            DtrEnable = true,
            RtsEnable = true,
        };
    }

    public string Description => $"{_port.PortName} @ {_port.BaudRate} bps";
    public string? PortName => _port.PortName;
    public int? BaudRate => _port.BaudRate;

    public static string[] AvailablePorts() =>
        SerialPort.GetPortNames().Distinct().OrderBy(p => p.Length).ThenBy(p => p).ToArray();

    public void Open()
    {
        _port.Open();
        _port.DiscardInBuffer();
    }

    public int Read(Span<byte> buffer)
    {
        try
        {
            // Leitura direta do BaseStream — nunca o evento DataReceived (§11).
            return _port.BaseStream.Read(buffer);
        }
        catch (TimeoutException)
        {
            return 0;
        }
    }

    public void Write(ReadOnlySpan<byte> data) => _port.BaseStream.Write(data);

    public void DiscardInput() => _port.DiscardInBuffer();

    public void Dispose() => _port.Dispose();
}

/// <summary>
/// Simulador em processo (modo demonstração): gera frames em tempo real, no
/// mesmo formato binário do receptor, e os entrega em pedaços de tamanho variável.
/// </summary>
public sealed class SimulatedTelemetrySource : ITelemetrySource
{
    private readonly FrameGenerator _gen;
    private readonly Stopwatch _clock = new();
    private readonly byte[] _pending = new byte[1 << 16];
    private int _pendingStart, _pendingEnd;

    public SimulatedTelemetrySource(SimulationOptions options) => _gen = new FrameGenerator(options);

    public string Description => $"Simulador · {_gen.Options.RateHz:0} Hz/nó";
    public string? PortName => "SIMULADOR";
    public int? BaudRate => null;

    public void Open() => _clock.Start();

    public int Read(Span<byte> buffer)
    {
        if (_pendingStart == _pendingEnd)
        {
            // Espera ~5 ms (ritmo típico de chegada de pacotes USB) e gera
            // todos os instantes de amostragem vencidos nesse intervalo.
            Thread.Sleep(5);
            _pendingStart = _pendingEnd = 0;
            double due = _clock.Elapsed.TotalSeconds;
            while (_gen.ElapsedSeconds < due && _pendingEnd < _pending.Length - 256)
                _pendingEnd += _gen.NextTick(_pending.AsSpan(_pendingEnd));
        }

        int n = Math.Min(buffer.Length, _pendingEnd - _pendingStart);
        _pending.AsSpan(_pendingStart, n).CopyTo(buffer);
        _pendingStart += n;
        return n;
    }

    public void Dispose() => _clock.Stop();
}
