# Aba Voo — telemetria do foguete Prometeu

A aba **Voo (foguete)** mostra em tempo real o quadro de telemetria de 57 bytes do
foguete Prometeu (TCC, Quadro 3), o mesmo quadro que a unidade de voo transmite por LoRa.

## Como usar

1. Ligue o protótipo na USB (ele aparece como porta COM, "Dispositivo Serial USB", VID 0483 PID 5740).
2. **Configuração → Origem**: `Foguete — USB/serial (57 B)`, a porta COM do protótipo e 115.200 bps
   (em USB CDC o baud é ignorado). Feche qualquer terminal serial que esteja usando a porta.
3. **Iniciar**. O supervisório envia `bin` ao protótipo, que passa a mandar cada quadro adquirido
   (25 Hz) em binário no lugar do log em texto. Ao parar, a porta fecha e o protótipo volta ao texto.
4. Para demonstrar sem hardware: origem `Foguete — simulador de voo (57 B)` (rampa, queima a ~7 g,
   apogeu ~475 m, descida de paraquedas a 8 m/s, pouso).

Cada sessão é gravada no mesmo `telemetria.db`, tabela `voo_quadro` (campos brutos do quadro).
**Exportar sessão de voo (CSV)** gera o CSV já em unidades de engenharia. A aba **Replay** reproduz as sessões
de voo gravadas (altitude, velocidade vertical, |a|, pressão e temperatura) e exporta o CSV de qualquer uma delas.

## O que a aba mostra

| Grupo | Conteúdo |
|---|---|
| Estado | LED do enlace (AO VIVO / AGUARDANDO / SEM DADOS / PARADO), fase de voo (SOLO, SUBIDA, DESCIDA, POUSADO), flags BARO, IMU, MAG, GNSS, WDT, RÁDIO |
| Altitude | barométrica relativa à rampa, máxima (apogeu, com "Zerar máx."), velocidade vertical (derivada em 1 s) |
| Barômetro | pressão (hPa), temperatura (°C) |
| IMU | \|a\| e eixos (g), giro (°/s), magnetômetro (µT) |
| GNSS | fix e satélites, latitude, longitude, altitude MSL, distância da rampa |
| Enlace | taxa de quadros, quadros válidos, seq e tempo do foguete, saltos de seq, erros de CRC, reinícios, gravados, descartados da tela |
| Gráficos (60 s) | altitude, velocidade vertical, aceleração, velocidade angular, pressão, temperatura |

O eixo de tempo dos gráficos vem do `t_ms` do foguete, não da chegada no PC.

## Protocolo

| Bytes | Campo | Unidade |
|---|---|---|
| 0 | id = 0xA5 (também usado como sincronismo) | — |
| 1–4 | seq | quadros adquiridos |
| 5–8 | t_ms | ms desde o boot |
| 9–14 / 15–20 / 21–26 | acc / gyr / mag [3] | 2048 LSB/g · 16,4 LSB/(°/s) · 0,15 µT/LSB |
| 27–30 | press_cpa | Pa × 100 |
| 31–32 | temp_c100 | °C × 100 |
| 33–36 | alt_baro_cm | cm acima da rampa |
| 37–40 / 41–44 | lat_e7 / lon_e7 | graus × 1e7 |
| 45–48 | alt_gnss_cm | cm (MSL) |
| 49 | gnss | bits 7–6 qualidade do fix, 5–0 satélites |
| 50–53 | dist_h_cm | cm da rampa |
| 54 | flags | bits 1–0 fase; 0x04 BARO, 0x08 IMU, 0x10 MAG, 0x20 GNSS, 0x40 WDT, 0x80 RÁDIO |
| 55–56 | CRC-16/CCITT-FALSE dos bytes 0–54 | — |

Little-endian. Referência: `firmware_telemetria/src/frame.h` no repositório do foguete.

O parser (`FlightFrameParser`) é a mesma máquina de estados HUNT/LEN/CRC/EMIT do parser dos nós:
procura 0xA5, espera 57 bytes, confere o CRC e, se falhar, avança **1 byte**. Saltos de `seq` pela USB
são perda real; pelo rádio, saltos de 2 a 3 são normais (só o quadro mais recente é transmitido).

## Arquivos

| Arquivo | Papel |
|---|---|
| `Core/Protocol/FlightFrame.cs` | `FlightSample` (campos brutos + conversões) e `FlightFrameCodec` |
| `Core/Protocol/FlightFrameParser.cs` | parser incremental, contadores de enlace |
| `Core/Acquisition/FlightAcquisitionService.cs` | thread de aquisição, comando `bin`, SQLite, canal para a tela |
| `Core/Acquisition/FlightSimulator.cs` | simulador de voo e fonte simulada |
| `Core/Persistence/FlightSessionWriter.cs` | gravação em lotes na tabela `voo_quadro` |
| `Core/Persistence/FlightHistory.cs` | sessão de voo carregada do banco para o replay |
| `App/Live/FlightLive.cs` | janelas de 60 s, velocidade vertical, apogeu, taxa |
| `App/ViewModels/FlightViewModel.cs` | valores da aba, exportação CSV |
| `tests/.../FlightProtocolTests.cs` | 11 testes, incluindo um quadro real capturado do protótipo |

## Validação (26/11/2026)

- 47 testes xUnit aprovados (36 anteriores + 11 do quadro de voo). Em 03/12/2026: 51, com 4 do replay de voo.
- Protótipo real (STM32F411, COM3): quadros a 25 Hz, sem byte descartado, altitude, pressão e
  temperatura coerentes com o log em texto do próprio protótipo.
- Simulador de voo: todas as fases (SOLO → SUBIDA → DESCIDA → POUSADO), apogeu ~476 m.
