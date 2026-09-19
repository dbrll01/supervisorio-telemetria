using System.Buffers.Binary;

namespace Telemetria.Core.Protocol;

/// <summary>
/// Parser incremental de frames — máquina de estados HUNT / LEN / CRC / EMIT (§5.3).
/// </summary>
/// <remarks>
/// <para>Recebe pedaços arbitrários do fluxo serial (fragmentados, com ruído) e
/// emite apenas frames íntegros. Não aloca no caminho quente.</para>
/// <para><b>Ponto crítico:</b> em falha de CRC avança-se 1 byte, não 24 — um
/// <c>AA 55</c> falso no ruído não pode consumir um frame legítimo logo atrás.</para>
/// <para>Não é thread-safe: pertence à thread de aquisição. Os contadores podem
/// ser lidos de outra thread (leituras de 64 bits são atômicas em x64).</para>
/// </remarks>
public sealed class FrameParser
{
    public const int MaxNodes = 256;

    private byte[] _buf = new byte[8192];
    private int _start; // início dos bytes pendentes
    private int _end;   // fim dos bytes pendentes
    private long _pendingSkip; // bytes descartados desde o último frame válido

    private readonly long[] _lastSeq = new long[MaxNodes];
    private readonly long[] _framesPerNode = new long[MaxNodes];
    private readonly long[] _lostPerNode = new long[MaxNodes];

    private long _bytesIn;
    private long _framesOk;
    private long _crcErrors;
    private long _resyncs;
    private long _lost;

    public FrameParser() => Array.Fill(_lastSeq, -1L);

    /// <summary>Total de bytes recebidos.</summary>
    public long BytesIn => _bytesIn;
    /// <summary>Frames válidos emitidos.</summary>
    public long FramesOk => _framesOk;
    /// <summary>Candidatos com sync correto e CRC inválido.</summary>
    public long CrcErrors => _crcErrors;
    /// <summary>Bytes descartados em HUNT (1 por byte, como na §5.3).</summary>
    public long Resyncs => _resyncs;
    /// <summary>Pacotes perdidos (soma dos saltos de sequência de todos os nós).</summary>
    public long LostPackets => _lost;

    public long FramesOfNode(int nodeId) => _framesPerNode[nodeId];
    public long LostOfNode(int nodeId) => _lostPerNode[nodeId];

    /// <summary>Bytes aguardando completar um frame.</summary>
    public int PendingBytes => _end - _start;

    /// <summary>
    /// Acrescenta bytes recebidos e emite no <paramref name="sink"/> cada frame
    /// válido e cada evento de enlace. Retorna o número de frames emitidos.
    /// </summary>
    public int Append(ReadOnlySpan<byte> data, long tPcUnixMs, IFrameSink sink)
    {
        _bytesIn += data.Length;
        EnsureSpace(data.Length);
        data.CopyTo(_buf.AsSpan(_end));
        _end += data.Length;

        int emitted = 0;
        while (true)
        {
            int avail = _end - _start;
            if (avail < 1) break;

            // HUNT: procura AA 55, avançando 1 byte por vez.
            if (_buf[_start] != FrameCodec.Sync0)
            {
                Skip();
                continue;
            }
            if (avail < 2) break; // AA no fim: pode ser o início de um frame
            if (_buf[_start + 1] != FrameCodec.Sync1)
            {
                Skip();
                continue;
            }

            // LEN: menos de 24 bytes — aguarda mais dados, NÃO descarta.
            if (avail < FrameCodec.FrameSize) break;

            var frame = new ReadOnlySpan<byte>(_buf, _start, FrameCodec.FrameSize);

            // CRC: inválido → conta, avança 1 byte e volta ao HUNT.
            if (!FrameCodec.IsValid(frame))
            {
                _crcErrors++;
                sink.OnLinkEvent(new LinkEvent(LinkEventKind.CrcErro, tPcUnixMs,
                    $"no={frame[2]} seq={BinaryPrimitives.ReadUInt32LittleEndian(frame[4..])}"));
                _start++;
                _pendingSkip++;
                continue;
            }

            // EMIT: frame íntegro.
            var sample = FrameCodec.Decode(frame, tPcUnixMs);
            _start += FrameCodec.FrameSize;

            if (_pendingSkip > 0)
            {
                sink.OnLinkEvent(new LinkEvent(LinkEventKind.Resync, tPcUnixMs,
                    $"{_pendingSkip} bytes descartados"));
                _pendingSkip = 0;
            }

            TrackSequence(sample, tPcUnixMs, sink);
            _framesOk++;
            _framesPerNode[sample.NodeId]++;
            sink.OnSample(sample);
            emitted++;
        }

        Compact();
        return emitted;
    }

    /// <summary>Zera buffers e contadores (nova sessão).</summary>
    public void Reset()
    {
        _start = _end = 0;
        _pendingSkip = 0;
        _bytesIn = _framesOk = _crcErrors = _resyncs = _lost = 0;
        Array.Fill(_lastSeq, -1L);
        Array.Clear(_framesPerNode);
        Array.Clear(_lostPerNode);
    }

    private void Skip()
    {
        _start++;
        _resyncs++;
        _pendingSkip++;
    }

    private void TrackSequence(in TelemetrySample s, long tPc, IFrameSink sink)
    {
        long last = _lastSeq[s.NodeId];
        _lastSeq[s.NodeId] = s.Seq;
        if (last < 0) return; // primeiro frame do nó

        if (s.Seq > last)
        {
            long lost = s.Seq - last - 1; // perdidos = seq[n] - seq[n-1] - 1
            if (lost > 0)
            {
                _lost += lost;
                _lostPerNode[s.NodeId] += lost;
                sink.OnLinkEvent(new LinkEvent(LinkEventKind.PerdaSeq, tPc,
                    $"no={s.NodeId} de={last} para={s.Seq} perdidos={lost}"));
            }
        }
        else
        {
            sink.OnLinkEvent(new LinkEvent(LinkEventKind.ReinicioNo, tPc,
                $"no={s.NodeId} seq {last} -> {s.Seq}"));
        }
    }

    private void EnsureSpace(int incoming)
    {
        if (_end + incoming <= _buf.Length) return;
        Compact();
        if (_end + incoming <= _buf.Length) return;
        Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _end + incoming));
    }

    private void Compact()
    {
        if (_start == 0) return;
        int pending = _end - _start;
        if (pending > 0)
            Buffer.BlockCopy(_buf, _start, _buf, 0, pending);
        _start = 0;
        _end = pending;
    }
}
