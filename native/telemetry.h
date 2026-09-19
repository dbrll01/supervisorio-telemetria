/*
 * telemetry.h — Núcleo numérico e de protocolo do Sistema de Telemetria.
 *
 * Este mesmo código-fonte é compilado no firmware (MCU) e no PC (telemetry.dll),
 * garantindo cálculo idêntico nas duas pontas (ADR-03).
 *
 * Contrato de interoperabilidade (ARQUITETURA.md §6.5):
 *   - A biblioteca NUNCA aloca memória: escreve apenas em buffers do chamador.
 *   - Todo estado (filtro, estatística) pertence ao chamador (ADR-08).
 *   - size_t  <->  nuint no C#.
 */
#ifndef TELEMETRY_H
#define TELEMETRY_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#if defined(_WIN32) && defined(TELEMETRY_BUILD_DLL)
#define TLM_API __declspec(dllexport)
#else
#define TLM_API
#endif

/* ------------------------------------------------------------------------- */
/* Protocolo (§5)                                                            */
/* ------------------------------------------------------------------------- */

#define TLM_SYNC0 0xAAu
#define TLM_SYNC1 0x55u
#define TLM_FRAME_SIZE 24u
#define TLM_CRC_START 2u  /* CRC cobre os bytes [2..21] */
#define TLM_CRC_LEN 20u

#define TLM_FLAG_ALARM 0x01u
#define TLM_FLAG_SATURATED 0x02u

#if defined(_MSC_VER)
#pragma pack(push, 1)
#define TLM_PACKED
#else
#define TLM_PACKED __attribute__((packed))
#endif

/* Layout binário do frame — 24 bytes, little-endian. */
typedef struct TLM_PACKED {
    uint8_t  sync0;   /* 0xAA */
    uint8_t  sync1;   /* 0x55 */
    uint8_t  node_id; /* 1 ou 2 */
    uint8_t  flags;   /* bit0 = alarme, bit1 = saturado */
    uint32_t seq;     /* nº de sequência */
    uint32_t t_ms;    /* timestamp do nó (ms desde boot) */
    float    ch0;
    float    ch1;
    uint16_t ch2;
    uint16_t crc;     /* CRC-16/CCITT-FALSE sobre [2..21] */
} tlm_frame_t;

#if defined(_MSC_VER)
#pragma pack(pop)
#endif

_Static_assert(sizeof(tlm_frame_t) == TLM_FRAME_SIZE, "tlm_frame_t deve ter 24 bytes");

/* CRC-16/CCITT-FALSE: poly 0x1021, init 0xFFFF, sem reflexão, xorout 0. */
TLM_API uint16_t tlm_crc16(const uint8_t *data, size_t len);

/* Preenche sync0/sync1 e calcula o CRC do frame (uso no firmware/simulador). */
TLM_API void tlm_frame_finalize(tlm_frame_t *frame);

/* Retorna 1 se buf[0..23] contém um frame com sync e CRC válidos. */
TLM_API int tlm_frame_is_valid(const uint8_t *buf);

/* ------------------------------------------------------------------------- */
/* Filtro biquad IIR — Butterworth passa-baixa, TDF-II (§6.1)                */
/* ------------------------------------------------------------------------- */

typedef struct {
    float b0, b1, b2, a1, a2; /* normalizados por a0 */
} tlm_biquad_coef_t;

typedef struct {
    float z1, z2; /* estado — persiste entre blocos */
} tlm_biquad_state_t;

/* Projeta coeficientes RBJ passa-baixa com Q = 1/sqrt(2). Retorna 0 se ok. */
TLM_API int tlm_biquad_lowpass(tlm_biquad_coef_t *coef, double fs, double fc);

/* Zera o estado do filtro (apenas no início de uma sessão). */
TLM_API void tlm_biquad_reset(tlm_biquad_state_t *state);

/*
 * Inicializa o estado em regime permanente para uma entrada constante x0
 * (ganho DC = 1). Evita o transitório de partida quando o sinal não começa
 * em zero (ex.: temperatura de 25 °C). Chamar com a primeira amostra.
 */
TLM_API void tlm_biquad_prime(const tlm_biquad_coef_t *coef, tlm_biquad_state_t *state, float x0);

/* Filtra n amostras. in e out podem ser o mesmo buffer. */
TLM_API void tlm_biquad_process(const tlm_biquad_coef_t *coef, tlm_biquad_state_t *state,
                                const float *in, float *out, size_t n);

/* ------------------------------------------------------------------------- */
/* Decimação min/max por bucket (§6.2)                                       */
/* ------------------------------------------------------------------------- */

/*
 * Reduz n amostras a no máximo 2*buckets pontos, preservando o mínimo e o
 * máximo de cada bucket na ordem em que ocorrem. out deve ter capacidade
 * para 2*buckets floats. Retorna o número de pontos escritos.
 * Se n <= 2*buckets, copia a entrada sem alterar.
 */
TLM_API size_t tlm_decimate_minmax(const float *in, size_t n, float *out, size_t buckets);

/* ------------------------------------------------------------------------- */
/* Estatística online — Welford (§6.3)                                       */
/* ------------------------------------------------------------------------- */

typedef struct {
    uint64_t n;
    double mean;
    double m2;
    double min;
    double max;
} tlm_welford_t;

TLM_API void tlm_welford_reset(tlm_welford_t *w);
TLM_API void tlm_welford_update(tlm_welford_t *w, const float *x, size_t n);

/* Variância com ddof graus de liberdade (0 = populacional, como o NumPy). */
TLM_API double tlm_welford_variance(const tlm_welford_t *w, int ddof);

/* ------------------------------------------------------------------------- */
/* Goertzel — amplitude em uma única frequência (§6.4)                       */
/* ------------------------------------------------------------------------- */

/* Amplitude (pico) da componente senoidal em freq Hz. */
TLM_API double tlm_goertzel_amplitude(const float *x, size_t n, double fs, double freq);

/* Versão da biblioteca, para exibição na interface. */
TLM_API uint32_t tlm_version(void);

#ifdef __cplusplus
}
#endif

#endif /* TELEMETRY_H */
