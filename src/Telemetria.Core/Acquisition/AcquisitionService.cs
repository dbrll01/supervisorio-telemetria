using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Telemetria.Core.Persistence;
using Telemetria.Core.Protocol;

namespace Telemetria.Core.Acquisition;

/// <summary>
/// PRODUTOR do pipeline (§4): thread dedicada que lê a origem, valida frames,
/// grava 100% no SQLite e publica as amostras num canal limitado para a UI.
/// </summary>
/// <remarks>
/// <para>Esta thread nunca toca em elementos gráficos, e a UI nunca a bloqueia
/// (princípio central, §1.2).</para>
/// <para>Contrato de backpressure: o canal é limitado (100k) com DropOldest. Se a
/// UI travar, perdem-se amostras DA TELA; o SQLite, que está aqui no caminho do
/// produtor, continua recebendo tudo.</para>
/// <para>Usa leitura bloqueante com timeout curto numa thread própria (em vez de
/// ReadAsync no pool): o laço fica determinístico e o timeout permite gravar
/// lotes parciais e encerrar de forma limpa.</para>
/// </remarks>
public sealed class AcquisitionService : IFrameSink, IDisposable
{
    public const int ReadChunk = 4096;
    public const int DefaultChannelCapacity = 100_000;

    /// <summary>Lote parcial é gravado se ficar pendente por mais que isso.</summary>
    public static readonly TimeSpan MaxFlushDelay = TimeSpan.FromSeconds(1);

    private readonly ITelemetrySource _source;
    private readonly TelemetryDatabase? _db;
    private readonly string? _description;
    private readonly Channel<TelemetrySample> _channel;
    private readonly ConcurrentQueue<LinkEvent> _recentEvents = new();
    private SessionWriter? _writer;
    private Thread? _thread;
    private volatile bool _stopRequested;
    private long _uiDropped;

    public AcquisitionService(ITelemetrySource source, TelemetryDatabase? db, string? description,
                              int channelCapacity = DefaultChannelCapacity)
    {
        _source = source;
        _db = db;
        _description = description;
        _channel = Channel.CreateBounded<TelemetrySample>(
            new BoundedChannelOptions(channelCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true,
                AllowSynchronousContinuations = false,
            },
            _ => Interlocked.Increment(ref _uiDropped));
    }

    public FrameParser Parser { get; } = new();

    /// <summary>Lado consumidor — drenado pela UI a cada tick.</summary>
    public ChannelReader<TelemetrySample> Samples => _channel.Reader;

    public string SourceDescription => _source.Description;

    public long? SessionId => _writer?.SessionId;
    public long SamplesWritten => _writer?.SamplesWritten ?? 0;
    public long Batches => _writer?.Batches ?? 0;

    /// <summary>Amostras descartadas SÓ da tela porque a UI não drenou a tempo.</summary>
    public long UiDropped => Interlocked.Read(ref _uiDropped);

    public bool IsRunning => _thread is { IsAlive: true };

    /// <summary>Erro que encerrou a aquisição (ex.: cabo USB removido).</summary>
    public Exception? Fault { get; private set; }

    /// <summary>Disparado na thread de aquisição quando ela termina por erro.</summary>
    public event Action<Exception>? Faulted;

    /// <summary>Retira os eventos de enlace recentes (para o log da interface).</summary>
    public bool TryDequeueEvent(out LinkEvent e) => _recentEvents.TryDequeue(out e);

    public void Start()
    {
        if (_thread != null) throw new InvalidOperationException("Aquisição já iniciada.");

        _source.Open(); // falha de abertura é lançada aqui, na thread de quem chamou
        _writer = _db?.StartSession(_description, _source.BaudRate, _source.PortName);

        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "Aquisicao-Serial",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
    }

    public void Stop()
    {
        _stopRequested = true;
        if (_thread != null && _thread != Thread.CurrentThread)
            _thread.Join(TimeSpan.FromSeconds(3));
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
                if (n > 0)
                    Parser.Append(buffer.AsSpan(0, n), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), this);

                if (_writer != null)
                {
                    if (_writer.Batches != lastBatches)
                    {
                        lastBatches = _writer.Batches;
                        sinceFlush.Restart();
                    }
                    else if (sinceFlush.Elapsed > MaxFlushDelay)
                    {
                        _writer.Flush();
                        lastBatches = _writer.Batches;
                        sinceFlush.Restart();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Fault = ex;
            Faulted?.Invoke(ex);
        }
        finally
        {
            try { _writer?.Dispose(); } // grava o lote final e fecha a sessão
            catch (Exception ex) { Fault ??= ex; }
            _source.Dispose();
            _channel.Writer.TryComplete(Fault);
        }
    }

    void IFrameSink.OnSample(in TelemetrySample sample)
    {
        _writer?.Add(sample);            // 1º: disco (100% dos dados)
        _channel.Writer.TryWrite(sample); // 2º: tela (pode descartar)
    }

    void IFrameSink.OnLinkEvent(in LinkEvent linkEvent)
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
