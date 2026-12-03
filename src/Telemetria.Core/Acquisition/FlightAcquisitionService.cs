using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Telemetria.Core.Persistence;
using Telemetria.Core.Protocol;

namespace Telemetria.Core.Acquisition;

/// <summary>
/// PRODUTOR do pipeline de VOO: mesma arquitetura do <see cref="AcquisitionService"/>
/// (thread dedicada, 100% no SQLite, canal limitado DropOldest para a tela), para o
/// quadro de 57 bytes do foguete.
/// </summary>
/// <remarks>
/// Ao abrir a porta, envia "bin": o protótipo passa a mandar pela USB cada quadro
/// adquirido (25 Hz), em binário, no lugar do log em texto. O texto que já estava
/// a caminho é descartado. Ao fechar a porta (DTR baixo) o protótipo volta ao texto.
/// </remarks>
public sealed class FlightAcquisitionService : IFlightSink, IDisposable
{
    public const int ReadChunk = 4096;
    public static readonly TimeSpan MaxFlushDelay = TimeSpan.FromSeconds(1);
    public static readonly byte[] BinaryModeCommand = Encoding.ASCII.GetBytes("bin\r\n");

    private readonly ITelemetrySource _source;
    private readonly TelemetryDatabase? _db;
    private readonly string? _description;
    private readonly Channel<FlightSample> _channel;
    private readonly ConcurrentQueue<LinkEvent> _recentEvents = new();
    private FlightSessionWriter? _writer;
    private Thread? _thread;
    private volatile bool _stopRequested;
    private long _uiDropped;

    public FlightAcquisitionService(ITelemetrySource source, TelemetryDatabase? db, string? description, int channelCapacity = 20_000)
    {
        _source = source;
        _db = db;
        _description = description;
        _channel = Channel.CreateBounded<FlightSample>(
            new BoundedChannelOptions(channelCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true,
            },
            _ => Interlocked.Increment(ref _uiDropped));
    }

    public FlightFrameParser Parser { get; } = new();
    public ChannelReader<FlightSample> Samples => _channel.Reader;
    public string SourceDescription => _source.Description;
    public long? SessionId => _writer?.SessionId;
    public long FramesWritten => _writer?.FramesWritten ?? 0;
    public long Batches => _writer?.Batches ?? 0;
    public long UiDropped => Interlocked.Read(ref _uiDropped);
    public Exception? Fault { get; private set; }
    public event Action<Exception>? Faulted;

    public bool TryDequeueEvent(out LinkEvent e) => _recentEvents.TryDequeue(out e);

    public void Start()
    {
        if (_thread != null) throw new InvalidOperationException("Aquisição já iniciada.");
        _source.Open();
        _source.Write(BinaryModeCommand);
        Thread.Sleep(150);          // o cabeçalho em texto da abertura ainda está a caminho
        _source.DiscardInput();
        _writer = _db?.StartFlightSession(_description, _source.BaudRate, _source.PortName);

        _thread = new Thread(Run) { IsBackground = true, Name = "Aquisicao-Voo", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Stop()
    {
        _stopRequested = true;
        if (_thread != null && _thread != Thread.CurrentThread) _thread.Join(TimeSpan.FromSeconds(3));
    }

    private void Run()
    {
        var buffer = new byte[ReadChunk];
        var sinceFlush = Stopwatch.StartNew();
        long lastBatches = 0;
        try
        {
            while (!_stopRequested)
            {
                int n = _source.Read(buffer);
                if (n > 0) Parser.Append(buffer.AsSpan(0, n), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), this);

                if (_writer == null) continue;
                if (_writer.Batches != lastBatches) { lastBatches = _writer.Batches; sinceFlush.Restart(); }
                else if (sinceFlush.Elapsed > MaxFlushDelay) { _writer.Flush(); lastBatches = _writer.Batches; sinceFlush.Restart(); }
            }
        }
        catch (Exception ex)
        {
            Fault = ex;
            Faulted?.Invoke(ex);
        }
        finally
        {
            try { _writer?.Dispose(); } catch (Exception ex) { Fault ??= ex; }
            _source.Dispose();
            _channel.Writer.TryComplete(Fault);
        }
    }

    void IFlightSink.OnFlight(in FlightSample sample)
    {
        _writer?.Add(sample);              // 1º: disco
        _channel.Writer.TryWrite(sample);  // 2º: tela
    }

    void IFlightSink.OnLinkEvent(in LinkEvent linkEvent)
    {
        _writer?.AddEvent(linkEvent);
        _recentEvents.Enqueue(linkEvent);
        while (_recentEvents.Count > 2_000) _recentEvents.TryDequeue(out _);
    }

    public void Dispose()
    {
        Stop();
        if (_thread == null) _source.Dispose();
    }
}
