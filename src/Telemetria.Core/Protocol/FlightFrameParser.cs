namespace Telemetria.Core.Protocol;

/// <summary>Destino das saídas do <see cref="FlightFrameParser"/>.</summary>
public interface IFlightSink
{
    void OnFlight(in FlightSample sample);
    void OnLinkEvent(in LinkEvent linkEvent);
}

/// <summary>
/// Parser incremental do quadro de voo de 57 bytes: HUNT (0xA5) / LEN / CRC / EMIT,
/// a mesma máquina de estados do <see cref="FrameParser"/> (§5.3).
/// </summary>
/// <remarks>
/// <para>O quadro não tem preâmbulo de 2 bytes: o sincronismo é o byte de identificação
/// 0xA5 mais o CRC-16 de 55 bytes. Em falha de CRC avança-se 1 byte, para que um 0xA5
/// no meio dos dados não engula o quadro legítimo seguinte.</para>
/// <para>Saltos de <c>seq</c>: pela USB (comando "bin") todo quadro adquirido é enviado e
/// um salto é perda real. Pelo rádio só sai o quadro mais recente, então saltos de 2 a 3
/// são normais (README do firmware) — <see cref="SeqGaps"/> conta os quadros não vistos.</para>
/// <para>Não é thread-safe: pertence à thread de aquisição.</para>
/// </remarks>
public sealed class FlightFrameParser
{
    private byte[] _buf = new byte[8192];
    private int _start, _end;
    private long _pendingSkip;
    private long _lastSeq = -1;

    public long BytesIn { get; private set; }
    public long FramesOk { get; private set; }
    public long CrcErrors { get; private set; }
    /// <summary>Bytes descartados à procura de um quadro.</summary>
    public long Resyncs { get; private set; }
    /// <summary>Quadros não vistos (soma dos saltos de <c>seq</c>).</summary>
    public long SeqGaps { get; private set; }
    /// <summary>Vezes em que a <c>seq</c> voltou para trás (o foguete reiniciou).</summary>
    public long Restarts { get; private set; }

    public int Append(ReadOnlySpan<byte> data, long tPcUnixMs, IFlightSink sink)
    {
        BytesIn += data.Length;
        EnsureSpace(data.Length);
        data.CopyTo(_buf.AsSpan(_end));
        _end += data.Length;

        int emitted = 0;
        while (true)
        {
            int avail = _end - _start;
            if (avail < 1) break;

            if (_buf[_start] != FlightFrameCodec.SystemId)          // HUNT
            {
                _start++; Resyncs++; _pendingSkip++;
                continue;
            }
            if (avail < FlightFrameCodec.FrameSize) break;            // LEN: espera o resto

            var frame = new ReadOnlySpan<byte>(_buf, _start, FlightFrameCodec.FrameSize);
            if (!FlightFrameCodec.IsValid(frame))                     // CRC
            {
                CrcErrors++;
                sink.OnLinkEvent(new LinkEvent(LinkEventKind.CrcErro, tPcUnixMs,
                    $"quadro de voo seq={BitConverter.ToUInt32(frame[1..5])}"));
                _start++; _pendingSkip++;
                continue;
            }

            var s = FlightFrameCodec.Decode(frame, tPcUnixMs);         // EMIT
            _start += FlightFrameCodec.FrameSize;
            if (_pendingSkip > 0)
            {
                sink.OnLinkEvent(new LinkEvent(LinkEventKind.Resync, tPcUnixMs, $"{_pendingSkip} bytes descartados"));
                _pendingSkip = 0;
            }
            TrackSequence(s, tPcUnixMs, sink);
            FramesOk++;
            sink.OnFlight(s);
            emitted++;
        }

        Compact();
        return emitted;
    }

    public void Reset()
    {
        _start = _end = 0;
        _pendingSkip = 0;
        _lastSeq = -1;
        BytesIn = FramesOk = CrcErrors = Resyncs = SeqGaps = Restarts = 0;
    }

    private void TrackSequence(in FlightSample s, long tPc, IFlightSink sink)
    {
        long last = _lastSeq;
        _lastSeq = s.Seq;
        if (last < 0) return;

        if (s.Seq > last)
        {
            long gap = s.Seq - last - 1;
            if (gap > 0)
            {
                SeqGaps += gap;
                sink.OnLinkEvent(new LinkEvent(LinkEventKind.PerdaSeq, tPc, $"seq {last} -> {s.Seq} ({gap} não vistos)"));
            }
        }
        else
        {
            Restarts++;
            sink.OnLinkEvent(new LinkEvent(LinkEventKind.ReinicioNo, tPc, $"foguete reiniciou: seq {last} -> {s.Seq}"));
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
        if (pending > 0) Buffer.BlockCopy(_buf, _start, _buf, 0, pending);
        _start = 0;
        _end = pending;
    }
}
