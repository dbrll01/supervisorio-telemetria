// Simulador de frames do Sistema de Telemetria (ARQUITETURA.md §10.3).
//
// Uso típico com com0com (par virtual COM10 <-> COM11):
//   simulador --porta COM10 --baud 115200 --hz 240
//   e no Supervisório: Fonte = Serial, Porta = COM11, 115200.
//
// Também gera um dump binário para o oráculo em Python (tests/python):
//   simulador --arquivo dump.bin --segundos 10 --perda 1 --ruido 1

using System.Diagnostics;
using System.Globalization;
using System.IO.Ports;
using Telemetria.Core.Acquisition;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var opts = Args.Parse(args);
if (opts is null)
{
    Args.PrintUsage();
    return 1;
}

var sim = new SimulationOptions
{
    RateHz = opts.Hz,
    LossProbability = opts.LossPct / 100,
    CorruptionProbability = opts.CorruptPct / 100,
    NoiseProbability = opts.NoisePct / 100,
    Seed = opts.Seed,
};
var gen = new FrameGenerator(sim);

// Orçamento de banda (§5.5): fps = baud / 10 / 24.
double needed = opts.Hz * 2 * 24 * 10;
if (opts.Port != null && needed > opts.Baud * 0.95)
{
    Console.Error.WriteLine($"AVISO: {opts.Hz} Hz × 2 nós exige {needed:N0} bps; {opts.Baud:N0} bps não comporta " +
                            $"(máx. {opts.Baud / 10.0 / 24 / 2:N0} Hz/nó). Haverá atraso acumulado no buffer.");
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

Stream output;
SerialPort? port = null;
if (opts.Port != null)
{
    port = new SerialPort(opts.Port, opts.Baud, Parity.None, 8, StopBits.One) { WriteBufferSize = 1 << 16 };
    port.Open();
    output = port.BaseStream;
    Console.WriteLine($"Transmitindo em {opts.Port} @ {opts.Baud:N0} bps — {opts.Hz} Hz/nó. Ctrl+C para parar.");
}
else
{
    output = File.Create(opts.File!);
    Console.WriteLine($"Gravando {opts.Seconds} s simulados em {opts.File} — {opts.Hz} Hz/nó.");
}

var buf = new byte[1 << 16];
var clock = Stopwatch.StartNew();
long bytes = 0, ticks = 0;
var lastReport = TimeSpan.Zero;

try
{
    while (!cts.IsCancellationRequested)
    {
        // Arquivo: gera o mais rápido possível. Serial: acompanha o relógio real.
        double due = opts.File != null ? gen.ElapsedSeconds + 1 : clock.Elapsed.TotalSeconds;
        if (opts.Seconds > 0 && gen.ElapsedSeconds >= opts.Seconds) break;

        int n = 0;
        while (gen.ElapsedSeconds < due && n < buf.Length - 256 &&
               (opts.Seconds <= 0 || gen.ElapsedSeconds < opts.Seconds))
        {
            n += gen.NextTick(buf.AsSpan(n));
            ticks++;
        }

        if (n > 0)
        {
            output.Write(buf, 0, n);
            bytes += n;
        }
        else
        {
            Thread.Sleep(2);
        }

        if (port != null && clock.Elapsed - lastReport >= TimeSpan.FromSeconds(1))
        {
            lastReport = clock.Elapsed;
            Console.Write($"\r{gen.ElapsedSeconds,8:0.0} s   {ticks * 2,10:N0} frames   {bytes / 1024.0,10:N1} KiB   ");
        }
    }
}
finally
{
    output.Flush();
    output.Dispose();
    port?.Dispose();
}

Console.WriteLine();
Console.WriteLine($"Fim: {ticks:N0} instantes × 2 nós, {bytes:N0} bytes.");
return 0;

internal sealed record Args(string? Port, int Baud, string? File, double Hz, double Seconds,
                            double LossPct, double CorruptPct, double NoisePct, int? Seed)
{
    public static Args? Parse(string[] a)
    {
        string? port = null, file = null;
        int baud = 115_200;
        double hz = 240, seconds = 0, loss = 0, corrupt = 0, noise = 0;
        int? seed = null;
        var inv = CultureInfo.InvariantCulture;

        for (int i = 0; i < a.Length; i++)
        {
            string Next() => i + 1 < a.Length ? a[++i] : throw new ArgumentException($"Falta valor para {a[i]}");
            switch (a[i])
            {
                case "--porta": port = Next(); break;
                case "--baud": baud = int.Parse(Next(), inv); break;
                case "--arquivo": file = Next(); break;
                case "--hz": hz = double.Parse(Next(), inv); break;
                case "--segundos": seconds = double.Parse(Next(), inv); break;
                case "--perda": loss = double.Parse(Next(), inv); break;
                case "--corrupcao": corrupt = double.Parse(Next(), inv); break;
                case "--ruido": noise = double.Parse(Next(), inv); break;
                case "--semente": seed = int.Parse(Next(), inv); break;
                case "-h" or "--ajuda": return null;
                default: Console.Error.WriteLine($"Opção desconhecida: {a[i]}"); return null;
            }
        }

        if ((port is null) == (file is null))
        {
            Console.Error.WriteLine("Informe --porta OU --arquivo.");
            return null;
        }
        if (file != null && seconds <= 0) seconds = 10;
        return new Args(port, baud, file, hz, seconds, loss, corrupt, noise, seed);
    }

    public static void PrintUsage() => Console.WriteLine("""
        Simulador de telemetria — frames binários de 24 bytes (AA 55 … CRC-16/CCITT-FALSE)

          simulador --porta COM10 [--baud 115200] [--hz 240] [falhas]
          simulador --arquivo dump.bin [--segundos 10] [--hz 240] [falhas]

        Falhas (em %):  --perda 0.5   --corrupcao 0.2   --ruido 0.5
        Outros:         --segundos N (0 = sem fim na serial)   --semente N (reprodutível)

        Com com0com, transmita numa ponta do par (ex.: COM10) e abra a outra (COM11) no Supervisório.
        """);
}
