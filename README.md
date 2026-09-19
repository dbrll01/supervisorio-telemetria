# Interface Supervisório — Sistema de Telemetria

Aplicação local para Windows (x64) que recebe a telemetria de **dois nós de medição**
por um receptor ligado ao notebook via **USB/serial**, valida cada frame, exibe os dados
em tempo real e grava **100% das amostras** em SQLite para análise e replay.

Projeto de TCC — Daniel Brasileiro de Jesus.
Especificação completa: [docs/ARQUITETURA.md](docs/ARQUITETURA.md).

O hardware tem repositório próprio,
[supervisorio-telemetria-firmware](https://github.com/dbrll01/supervisorio-telemetria-firmware): firmware
ESP32 de dois IoT DevKit LoRaWAN (RoboCore) em LoRa P2P 915 MHz. Ele está incluído aqui como submódulo em `firmware/`.

```bat
git clone --recurse-submodules https://github.com/dbrll01/supervisorio-telemetria
git submodule update --remote firmware
```

O primeiro comando clona o supervisório com o firmware; o segundo atualiza o firmware para a última versão da `main` dele.

## Como rodar

Pré-requisitos: **.NET 8 SDK** e, para os kernels em C, um compilador **x64**
(MinGW-w64 ou MSVC).

```bat
winget install Microsoft.DotNet.SDK.8
winget install BrechtSanders.WinLibs.POSIX.UCRT
```

```bat
native\build.bat
dotnet run --project src\Telemetria.App
```

Na interface, clique em **▶ Iniciar**. A fonte padrão é o **simulador em processo**
(modo demonstração), que não precisa de hardware. Para o receptor real, vá em
*Configuração → Origem = Serial*, escolha a porta COM e o baud rate.

Sem `telemetry.dll` o sistema continua funcionando: usa a implementação C#
equivalente, cujo resultado é idêntico bit a bit, como verificam os testes.
O cabeçalho da janela mostra qual das duas está em uso.

## Estrutura

```
native/                     Núcleo em C11 → telemetry.dll (mesmo código do firmware)
  telemetry.h / .c            CRC-16, frame, biquad IIR, decimação min/máx, Welford, Goertzel
  build.bat / build.sh        compilação x64 determinística
src/Telemetria.Core/        L1–L3: sem dependência de interface
  Protocol/                   frame de 24 B, CRC, FrameParser (HUNT/LEN/CRC/EMIT)
  Acquisition/                thread de aquisição, Channel<T> limitado, serial e simulador
  Persistence/                SQLite WAL, gravação em lotes de 500, replay, CSV
  Dsp/                        P/Invoke ([LibraryImport]) + implementação C# de referência
  Buffers/                    RingBuffer (janela de 60 s)
src/Telemetria.App/         L4–L5: WPF + ScottPlot 5 (MVVM)
  Live/LivePipeline.cs        consumidor: drena → filtra (C) → janela → decima (C)
  ViewModels/ Views/          Monitor, Qualidade do enlace, Estatísticas, Replay, Configuração
firmware/                   SUBMÓDULO: firmware dos kits LoRa P2P (repositório separado)
tools/Telemetria.Simulator/ simulador de linha de comando (com0com ou dump binário)
tests/Telemetria.Tests/     xUnit: matriz de testes da §10.2
tests/python/               especificação executável (oráculo) — §10.1
docs/ARQUITETURA.md         especificação de arquitetura
```

## Telas

| Tela | Conteúdo |
|---|---|
| **Monitor** | ch0/ch1/ch2 dos 2 nós (60 s, bruto ou filtrado), linhas de limite, LED por nó, valores instantâneos |
| **Qualidade do enlace** | perda por nó (%), erros de CRC, ressincronizações, taxa medida, jitter, log de eventos |
| **Estatísticas** | média, desvio, mín./máx. por nó e canal (Welford), amplitude em frequência única (Goertzel) |
| **Replay** | sessões gravadas, play/pausa, velocidade, cursor de tempo, exportação CSV |
| **Configuração** | fonte (serial/simulador), porta, baud, fs, fc, limiares, injeção de falhas, arquivo do banco |

O visual segue a **ISA-101** (IHM de alto desempenho): fundo cinza neutro e cor
reservada para condições anormais, para que um alarme se destaque de verdade.

## Testes

```bat
dotnet test
cd tests\python && python -m unittest -v test_protocol test_dsp
```

| Suíte | O que prova |
|---|---|
| xUnit (36) | CRC `0x29B1`; roundtrip; fragmentação 1–7 B com 0 perdas; ruído com `AA 55` falso, 100% recuperado; corrupção de 1 bit, 100% detectada (inclusive os 192 bits um a um); gap `[10, 13]` gera 2 perdidos; filtro ≥ 95% na banda e ≤ −30 dB; 500k amostras sem NaN; decimação preserva pico único; Welford < 1e-9; Goertzel; **C ≡ C# bit a bit**; SQLite recebe 100% mesmo com a UI travada (backpressure) |
| Python (16 + 1 com dump) | Os mesmos critérios, implementados de forma independente, mais **DLL ≡ oráculo Python bit a bit** via `ctypes` |

Resultados medidos: 5 Hz 100% preservado; 300 Hz −46,7 dB; tom de 2,5 em 60 Hz
medido como 2,501 (150 Hz: 0,005).

Para validar um dump real da serial (ou do simulador) contra o oráculo:

```bat
simulador --arquivo dump.bin --segundos 30 --perda 1 --corrupcao 0.5 --ruido 1
python tests\python\protocol_ref.py dump.bin
set TELEMETRIA_DUMP=dump.bin && python -m unittest test_protocol
```

## Desenvolvimento sem hardware (com0com)

1. Instale o [com0com](https://com0com.sourceforge.net/) e crie um par, por exemplo COM10 ↔ COM11.
2. `simulador --porta COM10 --baud 115200 --hz 240 --perda 0.5 --ruido 0.5`
3. No Supervisório: *Origem = Serial*, *Porta = COM11*, *115200*.

Assim o caminho completo, incluindo `System.IO.Ports`, roda exatamente como com o receptor.

## Decisões de implementação além da especificação

| Tema | Decisão | Motivo |
|---|---|---|
| Laço de 30 fps | `CompositionTarget.Rendering` limitado a 33 ms, no lugar de `DispatcherTimer` | Medido: o `DispatcherTimer` de 33 ms é arredondado para múltiplos de 15,6 ms e rodava a ~21 fps |
| Leitura serial | `BaseStream.Read` bloqueante numa thread dedicada, com timeout de 100 ms | Laço determinístico, gravação de lote parcial no timeout, encerramento limpo. Mantém o essencial: nunca `DataReceived`, nunca toca a UI |
| Partida do filtro | `tlm_biquad_prime`: estado em regime com a 1ª amostra | Sem isso, um sinal que começa em 25 °C mostra um degrau 0 → 25 no início |
| Pacotes perdidos na tela | Retenção do último valor (até 2 s), só na janela de exibição | Mantém a base de tempo uniforme para o gráfico e o Goertzel (sem isso, 0,4 em 60 Hz era medido como 0,12). O banco e o Welford usam só amostras reais |
| Evento `REINICIO_NO` | Registrado quando a `seq` de um nó volta para trás | Distingue reinício do nó de perda de pacotes |
| Flags de compilação | `-O3 -ffp-contract=off`, sem `-march=native` | Determinismo C ≡ C# (sem FMA) e DLL que roda em qualquer notebook x64 |
| Limiares de alarme | Valores provisórios, editáveis na interface | §13, item 5, ainda em aberto |

## Decisões pendentes (§13)

A taxa de amostragem, as grandezas físicas de ch0/ch1/ch2, a interface do receptor
(USB-CDC ou SDK proprietário), a duração das sessões e os limiares de alarme ainda
precisam ser definidos. Todos já são **configuráveis** na interface. Um SDK
proprietário exigiria apenas uma nova implementação de `ITelemetrySource`.
