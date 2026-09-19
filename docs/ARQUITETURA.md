# Especificação de Arquitetura — Sistema de Telemetria de Dois Pontos

**Projeto:** Trabalho de Conclusão de Curso (TCC)
**Autor:** Daniel Brasileiro de Jesus
**Data:** 2026-09-17
**Versão:** 1.0
**Plataforma-alvo:** Notebook Windows 10/11 x64 (aplicação local, sem servidor)

---

## 1. Visão Geral

Sistema de aquisição, processamento, visualização e persistência de telemetria
proveniente de **dois pontos de medição (nós)**, recebidos por um **receptor
conectado ao notebook via cabo**.

O escopo deste documento é **exclusivamente a aplicação que roda no notebook**.
Os transmissores e o receptor são um domínio **separado e fechado** — a fronteira
do sistema é o **fluxo de bytes** entregue pelo receptor.

### 1.1 Diagrama de Contexto

```
  DOMÍNIO EXTERNO (fora do escopo)      │   ESCOPO DESTE DOCUMENTO
                                        │
  ┌────────┐                            │
  │ Nó 1   │──┐                         │
  └────────┘  │   ┌──────────┐   cabo   │   ┌──────────────────────────┐
              ├──▶│ Receptor │──────────┼──▶│  Aplicação (Notebook)    │
  ┌────────┐  │   └──────────┘  USB/    │   │  C# (.NET 8) + C (DLL)   │
  │ Nó 2   │──┘                 serial  │   └──────────────────────────┘
  └────────┘                            │
                                        │
                            FRONTEIRA DO SISTEMA
                            (contrato = stream de bytes)
```

### 1.2 Princípio Arquitetural Central

> **Desacoplamento total entre aquisição (I/O) e apresentação (UI).**

A thread que lê a serial **nunca** toca em elementos gráficos. A UI **nunca**
bloqueia a aquisição. A comunicação entre as duas se dá por uma fila limitada
(`Channel<T>`). Este é o erro nº 1 em sistemas de telemetria acadêmicos:
desenhar o gráfico dentro do evento de recepção, o que trava a interface e
estoura o buffer do driver serial.

---

## 2. Decisões Arquiteturais (ADR)

| # | Decisão | Alternativa rejeitada | Justificativa |
|---|---|---|---|
| **ADR-01** | Aplicação **monolítica local**, processo único | Cliente/servidor, microsserviços | Não há rede nem múltiplos usuários. Complexidade desnecessária não se defende em banca. |
| **ADR-02** | **C# (.NET 8)** para I/O, UI, persistência | C puro para tudo | C no Windows exigiria reimplementar `CreateFile`/`DCB`/OVERLAPPED e GUI Win32 crua — semanas de trabalho sem valor acadêmico. |
| **ADR-03** | **C puro** apenas para kernels numéricos (DLL) | Tudo em C# | **Reuso do mesmo código-fonte C do firmware**, garantindo cálculo idêntico no MCU e no PC. *(Ver §2.1 — a justificativa NÃO é desempenho.)* |
| **ADR-04** | Protocolo **binário de tamanho fixo** com CRC-16 | CSV / texto / JSON | 3-4x menor, parsing O(1) sem alocação, detecção de erro comprovada em 100% dos casos de 1 bit. |
| **ADR-05** | **WPF** para a interface | WinForms, Avalonia | Aceleração por GPU, data binding, integração nativa com ScottPlot. |
| **ADR-06** | **SQLite** (modo WAL) para persistência | CSV, SQL Server, arquivo binário | Zero configuração, transacional, consulta SQL para o replay, licença de domínio público. |
| **ADR-07** | **Gravar 100% / exibir decimado** | Exibir tudo | Impossível renderizar 3.840 pts/s; a decimação min/max preserva picos (§6.2). |
| **ADR-08** | Estado do filtro no **chamador (C#)** | Estado alocado na DLL | Elimina `malloc`/`free` cruzando a fronteira — causa nº 1 de crash em P/Invoke. |

### 2.1 Nota de Honestidade Técnica (relevante para a defesa)

O ganho de C sobre C# nestes laços numéricos é de **~1,0-1,3x**, não ordens de
grandeza — o JIT do .NET com `Span<float>` gera código quase equivalente.
A justificativa válida para C neste projeto é **reuso de código com o firmware**
e **determinismo numérico entre plataformas**, não velocidade.
Se a banca pedir o benchmark, o número deve ser apresentado como está.

---

## 3. Arquitetura em Camadas

```
┌─────────────────────────────────────────────────────────────────┐
│  L5 · APRESENTAÇÃO          WPF + ScottPlot 5                   │
│       Gráficos tempo real, indicadores, alarmes, replay         │
├─────────────────────────────────────────────────────────────────┤
│  L4 · APLICAÇÃO             ViewModels (MVVM), DispatcherTimer  │
│       Orquestração, comandos, estado da sessão                  │
├─────────────────────────────────────────────────────────────────┤
│  L3 · PROCESSAMENTO         telemetry.dll (C puro) via P/Invoke │
│       Filtro IIR, decimação min/max, Welford, Goertzel          │
├─────────────────────────────────────────────────────────────────┤
│  L2 · DOMÍNIO               FrameParser, RingBuffer, Channel<T> │
│       Validação CRC, detecção de perda, buffer circular         │
├─────────────────────────────────────────────────────────────────┤
│  L1 · AQUISIÇÃO/PERSIST.    SerialPort, SQLite (WAL)            │
│       Thread dedicada de leitura, gravação em lote              │
└─────────────────────────────────────────────────────────────────┘
```

Dependências apontam **sempre para baixo**. L5 não conhece L1.

---

## 4. Fluxo de Dados (Produtor/Consumidor)

```
 THREAD SERIAL (produtor)                    THREAD UI (consumidor, 30 fps)
 ────────────────────────                    ─────────────────────────────
 ReadAsync(4096 B)                           Timer.Tick a cada 33 ms
        │                                            │
        ▼                                            ▼
 FrameParser.Append()  ──► valida CRC          Drena Channel
        │                  detecta gap seq            │
        ├──────────────────────────────────────►  RingBuffer (60 s)
        │                  Channel<T>                 │
        │              (100k, DropOldest)             ▼
        ▼                                        DLL C: Filter()
 SQLite.BufferInsert()                          DLL C: Decimate()
 (lote de 500, WAL)                                   │
        │                                             ▼
        ▼                                     ScottPlot.Refresh()
   telemetria.db                              (1 redraw por tick)
   [100% dos dados]                           [~1.600 pts na tela]
```

**Contrato de backpressure:** o canal é **limitado** (`BoundedChannel`) com
política `DropOldest`. Se a UI travar, descartam-se amostras **da tela** —
o SQLite, que está no caminho do produtor, continua recebendo 100% dos dados.
Perder dado gravado é inaceitável; perder frame de vídeo não é.

---

## 5. Protocolo de Comunicação

### 5.1 Layout do Frame — 24 bytes, little-endian

| Offset | Tam. | Campo | Tipo | Descrição |
|---:|---:|---|---|---|
| 0 | 1 | `SYNC0` | `uint8` | `0xAA` |
| 1 | 1 | `SYNC1` | `uint8` | `0x55` |
| 2 | 1 | `nodeId` | `uint8` | Identificador do nó (**1** ou **2**) |
| 3 | 1 | `flags` | `uint8` | bit0 = alarme, bit1 = sensor saturado |
| 4 | 4 | `seq` | `uint32` | Nº de sequência — detecta perda de pacote |
| 8 | 4 | `tMs` | `uint32` | Timestamp **do nó**, ms desde boot |
| 12 | 4 | `ch0` | `float32` | Canal analógico 0 |
| 16 | 4 | `ch1` | `float32` | Canal analógico 1 |
| 20 | 2 | `ch2` | `uint16` | Canal inteiro (ex.: RPM) |
| 22 | 2 | `crc` | `uint16` | **CRC-16/CCITT-FALSE** sobre os bytes **[2..21]** |

### 5.2 Justificativa dos Três Campos Críticos

- **`seq`** — permite quantificar a perda: `perdidos = seq[n] - seq[n-1] - 1`.
  Sem ele, é impossível reportar taxa de perda no TCC.
- **`tMs`** — timestamp gerado **no nó**, não no PC. O relógio do Windows não
  reflete o instante da amostragem: o USB introduz jitter de dezenas de ms.
- **`crc`** — validado experimentalmente: **100% de detecção** em 1.000 testes
  de corrupção de 1 bit.

### 5.3 Máquina de Estados do Parser

| Estado | Condição | Ação |
|---|---|---|
| `HUNT` | procura `AA 55` | avança 1 byte por vez, incrementa `resyncs` |
| `LEN` | `< 24` bytes disponíveis | aguarda mais dados (**não descarta**) |
| `CRC` | CRC inválido | incrementa `crcErrors`, **avança 1 byte** e volta a `HUNT` |
| `EMIT` | CRC válido | emite amostra, avança 24 bytes |

> **Ponto crítico:** em falha de CRC avança-se **1 byte**, não 24. Um `AA 55`
> falso dentro do ruído não pode consumir um frame legítimo que venha atrás.
> Esta é a diferença entre um parser robusto e um que perde dados sob ruído.

### 5.4 Resultados de Validação (medidos)

| Cenário de teste | Resultado |
|---|---|
| Fragmentação aleatória de 1-7 bytes, 2.000 frames | **2.000 íntegros, 0 perdas** |
| Ruído + `AA 55` falso injetado, 500 frames | **500/500 recuperados**, 500 CRC rejeitados, 2.807 ressincronizações |
| Corrupção de 1 bit, 1.000 tentativas | **1.000/1.000 detectadas (100,0%)** |
| Gap de sequência `[10, 13]` | 2 pacotes perdidos corretamente reportados |

### 5.5 Orçamento de Banda

| Baud rate | Frames/s (total) | Hz por nó (2 nós) |
|---:|---:|---:|
| 115.200 | 480 | **240 Hz** |
| 921.600 | 3.840 | **1.920 Hz** |

Fórmula: `fps = baud / 10 / 24` (10 bits/byte: start + 8 dados + stop).

---

## 6. Camada de Processamento (C puro — `telemetry.dll`)

### 6.1 Filtro Biquad IIR (Butterworth passa-baixa)

- **Forma:** Transposed Direct Form II (mais estável em float que DF-I).
- **Coeficientes:** RBJ Audio EQ Cookbook, `Q = 1/√2`.
- **Custo:** O(1) por amostra, 2 valores de estado, zero alocação.
- **Estado persiste entre blocos** — zerar a cada chamada produz clique audível
  e descontinuidade no gráfico.

**Validação medida:** com `fc = 30 Hz` / `fs = 1000 Hz`:
- sinal útil de 5 Hz: **100,0% preservado**
- ruído de 300 Hz: **−46,5 dB de atenuação**
- 500.000 amostras em blocos: estado final finito, **sem divergência**

### 6.2 Decimação Min/Max por Bucket

Reduz N amostras a `2 × largura_em_pixels` pontos, retendo o **mínimo e o
máximo** de cada bucket. Complexidade **O(N)**, uma única passada.

**Validação medida** — 1.000.000 de pontos com um único evento de valor `9,9`:

| Método | Pico exibido | Veredito |
|---|---:|---|
| **Min/max (adotado)** | **9,90** | evento preservado |
| Média por bucket | 0,01 | **evento desaparece da tela** |

Redução de **625x** (1.000.000 → 1.600 pontos) em ~1,7 ms.
Justifica ADR-07: um alarme real sumiria da interface com média simples.

### 6.3 Estatística Online (Welford)

Média, desvio-padrão, mín. e máx. em **O(1) de memória**, sem reter histórico.
Numericamente estável (acumular Σx² perde precisão em séries longas).

**Validação:** 200.000 amostras — média `2,974584` e desvio `7,004842`,
idênticos ao NumPy até **1e-9**.

### 6.4 Goertzel — Energia em Frequência Única

Detecta a amplitude de **uma** frequência (ex.: 60 Hz da rede, ou a rotação do
motor) sem FFT completa. O(N) e sem buffer.

**Validação:** tom de amplitude 2,5 em 60 Hz sob ruído → detectado **2,508**;
em 150 Hz (ausente) → **0,002**.

### 6.5 Contrato de Interoperabilidade (P/Invoke)

| Regra | Motivo |
|---|---|
| DLL **nunca aloca** memória; escreve só em buffers do chamador | Heaps distintos: `malloc` em C + `free` em C# = corrupção |
| `size_t` mapeia para **`nuint`** (não `int`) | Em x64 `int` corrompe a pilha |
| Projeto forçado a **`<PlatformTarget>x64</PlatformTarget>`** | DLL x64 + app x86 = `BadImageFormatException` |
| `[LibraryImport]` (.NET 7+) em vez de `[DllImport]` | Marshalling gerado em tempo de compilação, sem reflexão |
| `fixed (float* p = span)` | Ponteiro fixado: **zero cópia** entre C# e C |
| `__attribute__((packed))` / `#pragma pack` nas structs de frame | Sem isso o padding de alinhamento quebra o layout binário |
| `_Static_assert(sizeof(frame_t) == 24)` | Falha em tempo de compilação se o layout divergir |

**Compilação da DLL:**
```bat
cl /O2 /LD /arch:AVX2 telemetry.c /Fe:telemetry.dll     :: MSVC x64
gcc -O3 -march=native -shared -o telemetry.dll telemetry.c  :: MinGW-w64
```

---

## 7. Persistência

### 7.1 Esquema SQLite

```sql
PRAGMA journal_mode = WAL;        -- leitura concorrente durante gravação
PRAGMA synchronous  = NORMAL;     -- equilíbrio durabilidade/throughput

CREATE TABLE sessao (
    id          INTEGER PRIMARY KEY,
    inicio_utc  TEXT    NOT NULL,
    fim_utc     TEXT,
    descricao   TEXT,
    baud        INTEGER,
    porta       TEXT
);

CREATE TABLE amostra (
    sessao_id INTEGER NOT NULL REFERENCES sessao(id),
    node_id   INTEGER NOT NULL,
    seq       INTEGER NOT NULL,
    t_ms      INTEGER NOT NULL,   -- timestamp do NÓ
    t_pc_utc  INTEGER NOT NULL,   -- timestamp de chegada no PC (para latência)
    ch0       REAL    NOT NULL,
    ch1       REAL    NOT NULL,
    ch2       INTEGER NOT NULL,
    flags     INTEGER NOT NULL
);

CREATE INDEX ix_amostra ON amostra(sessao_id, node_id, t_ms);

CREATE TABLE evento (                -- log de qualidade de enlace
    sessao_id INTEGER NOT NULL REFERENCES sessao(id),
    t_pc_utc  INTEGER NOT NULL,
    tipo      TEXT    NOT NULL,      -- 'CRC_ERRO' | 'PERDA_SEQ' | 'RESYNC'
    detalhe   TEXT
);
```

### 7.2 Estratégia de Gravação

- Inserção **em lote de 500 amostras** dentro de uma única transação.
  Inserir uma a uma com auto-commit é ~100x mais lento (um `fsync` por linha).
- `INSERT` preparado e reutilizado (parâmetros religados, sem re-parse do SQL).
- Armazenar **`t_ms` e `t_pc_utc`** permite calcular latência e jitter do enlace —
  resultado quantitativo direto para o capítulo de análise.

---

## 8. Interface Gráfica

### 8.1 Estrutura de Telas

| Tela | Conteúdo |
|---|---|
| **Monitor** | Gráficos tempo real dos 2 nós, valores instantâneos, LEDs de alarme |
| **Qualidade do enlace** | Taxa de perda (%), erros de CRC, ressincronizações, latência |
| **Estatísticas** | Média, desvio, mín/máx por canal e por nó (Welford) |
| **Replay** | Carrega sessão do SQLite e reproduz com controle de tempo |
| **Configuração** | Porta COM, baud, `fc` do filtro, limiares de alarme, exportar CSV |

### 8.2 Laço de Renderização

```
DispatcherTimer (33 ms = 30 fps)
  ├─ Drena Channel  → RingBuffer (janela deslizante de 60 s)
  ├─ DLL C: Filter(work)               ← filtro IIR
  ├─ DLL C: Decimate(work, 800)        ← 60.000 → 1.600 pontos
  └─ ScottPlot: Update() + Refresh()   ← 1 único redraw por tick
```

**Regra:** exatamente **um** `Refresh()` por tick — nunca um por amostra.

### 8.3 Componente de Gráfico

**ScottPlot 5** com `AddSignal()` (não `AddScatter()`): `AddSignal` assume
amostragem uniforme e decima internamente por pixel, sustentando séries de
milhões de pontos em tempo real. `AddScatter` com muitos pontos engasga.

---

## 9. Stack Tecnológica

| Camada | Tecnologia | Licença |
|---|---|---|
| Runtime | .NET 8 (LTS) | MIT |
| UI | WPF | MIT |
| Gráficos | ScottPlot 5 | MIT |
| Serial | `System.IO.Ports` | MIT |
| Banco | `Microsoft.Data.Sqlite` | Domínio público |
| Núcleo numérico | C11 (MSVC ou MinGW-w64) | — |
| Testes C# | xUnit | Apache-2.0 |
| Spec executável | Python 3 + NumPy | BSD / PSF |
| COM virtual (dev) | com0com | GPL |

**Toda a stack é open source.**

---

## 10. Estratégia de Testes e Validação

### 10.1 Especificação Executável

Os arquivos `protocol_ref.py`, `test_protocol.py`, `dsp_ref.py` e `test_dsp.py`
são o **espelho 1:1** da lógica em C e C#. Servem como **oráculo**: qualquer
divergência entre firmware, DLL e aplicação é detectada rodando os mesmos
assertions contra um dump real da serial. Esta é a base do capítulo de
Validação do TCC.

### 10.2 Matriz de Testes

| Nível | Alvo | Critério de aceitação |
|---|---|---|
| Unitário | CRC-16 | `crc16("123456789") == 0x29B1` (vetor padrão) |
| Unitário | Parser | roundtrip exato encode → decode |
| Fuzz | Parser | fragmentação 1-7 B: **0 perdas** em 2.000 frames |
| Robustez | Parser | ruído + SYNC falso: **100% recuperados** |
| Integridade | CRC | corrupção de 1 bit: **100% detectada** |
| Numérico | Filtro | ganho ≥ 95% na banda, ≤ −30 dB na rejeição |
| Numérico | Welford | erro < 1e-9 vs. referência |
| Estabilidade | Filtro | 500k amostras sem `NaN`/`Inf` |
| Desempenho | Pipeline | UI ≥ 30 fps sustentado na taxa nominal |

### 10.3 Desenvolvimento sem Hardware

Usar **com0com** (par de COM virtual) + **simulador em C#** gerando frames
senoidais. Permite desenvolver e depurar 100% da aplicação antes de o hardware
existir — e fornece um **modo demonstração** caso o hardware falhe no dia da
apresentação. *Recomendação de alta prioridade.*

---

## 11. Riscos e Mitigações

| Risco | Impacto | Mitigação |
|---|---|---|
| Hardware atrasa | Alto | Simulador + com0com desde a fase 2 (§10.3) |
| UI trava sob alta taxa | Alto | Channel limitado + decimação em C + 30 fps fixo |
| Buffer serial estoura | Alto | Thread dedicada, `ReadAsync`, nunca `DataReceived` |
| `BadImageFormatException` | Médio | `PlatformTarget=x64` + DLL x64 |
| Padding quebra o frame | Médio | `packed` + `_Static_assert(sizeof == 24)` |
| Divergência firmware × PC | Médio | Spec executável em Python como oráculo (§10.1) |
| Perda de dados gravados | Alto | SQLite no caminho do **produtor**, não do consumidor |

---

## 12. Roadmap de Implementação

| Fase | Entrega | Status |
|---|---|---|
| 1 | Protocolo + CRC + testes de fuzz | ✅ **validado** |
| 2 | Kernels numéricos + validação | ✅ **validado** |
| 3 | Simulador + parser C# + testes unitários | pendente |
| 4 | `telemetry.dll` em C + P/Invoke | pendente |
| 5 | WPF + ScottPlot em tempo real | pendente |
| 6 | SQLite + exportação CSV + replay | pendente |
| 7 | Integração com hardware real | pendente |
| 8 | Medição de perda/latência + redação | pendente |

---

## 13. Decisões Pendentes

Itens que **precisam ser definidos** para fechar a especificação:

1. **Taxa de amostragem (Hz)** por nó → define o baud rate (§5.5) e o tamanho
   do `RingBuffer`.
2. **Grandezas físicas medidas** e suas unidades → define o significado e a
   escala de `ch0`, `ch1`, `ch2`.
3. **Interface do receptor**: COM virtual (USB-CDC) **ou** DLL/SDK proprietário
   do fabricante → altera integralmente a camada L1 de aquisição.
4. **Duração típica** de uma sessão de ensaio → dimensiona o banco
   (estimativa: `bytes ≈ Hz × 2 nós × ~40 B × segundos`).
5. **Limiares de alarme** por canal → configuração da camada de apresentação.

---

## Anexos

| Arquivo | Conteúdo |
|---|---|
| `protocol_ref.py` | Implementação de referência do protocolo (encode + parser) |
| `test_protocol.py` | Suíte de fuzz: fragmentação, ruído, corrupção de bits |
| `dsp_ref.py` | Implementação de referência dos kernels numéricos |
| `test_dsp.py` | Validação numérica contra NumPy/FFT |
