/*
 * telemetry.c — Implementação dos kernels do Sistema de Telemetria.
 *
 * Regras (ARQUITETURA.md §6.5):
 *   - Nenhuma alocação dinâmica.
 *   - Estado sempre no chamador.
 *   - Compilar SEM -ffast-math e com -ffp-contract=off para que o resultado
 *     seja bit a bit idêntico à implementação de referência em C#.
 */
#include "telemetry.h"

#include <math.h>
#include <string.h>

#ifndef M_PI
#define M_PI 3.14159265358979323846
#endif

#define TLM_VERSION_MAJOR 1u
#define TLM_VERSION_MINOR 1u
#define TLM_VERSION_PATCH 0u

/* ------------------------------------------------------------------------- */
/* Protocolo                                                                 */
/* ------------------------------------------------------------------------- */

uint16_t tlm_crc16(const uint8_t *data, size_t len)
{
    uint16_t crc = 0xFFFFu;
    for (size_t i = 0; i < len; i++) {
        crc ^= (uint16_t)((uint16_t)data[i] << 8);
        for (int b = 0; b < 8; b++) {
            crc = (crc & 0x8000u) ? (uint16_t)((crc << 1) ^ 0x1021u) : (uint16_t)(crc << 1);
        }
    }
    return crc;
}

void tlm_frame_finalize(tlm_frame_t *frame)
{
    frame->sync0 = TLM_SYNC0;
    frame->sync1 = TLM_SYNC1;
    frame->crc = tlm_crc16((const uint8_t *)frame + TLM_CRC_START, TLM_CRC_LEN);
}

int tlm_frame_is_valid(const uint8_t *buf)
{
    if (buf[0] != TLM_SYNC0 || buf[1] != TLM_SYNC1) {
        return 0;
    }
    uint16_t expected = (uint16_t)(buf[22] | (buf[23] << 8)); /* little-endian */
    return tlm_crc16(buf + TLM_CRC_START, TLM_CRC_LEN) == expected;
}

/* ------------------------------------------------------------------------- */
/* Biquad TDF-II                                                             */
/* ------------------------------------------------------------------------- */

int tlm_biquad_lowpass(tlm_biquad_coef_t *coef, double fs, double fc)
{
    if (!(fs > 0.0) || !(fc > 0.0) || !(fc < fs / 2.0)) {
        return -1;
    }
    const double q = 0.70710678118654752440; /* 1/sqrt(2) — Butterworth */
    const double w0 = 2.0 * M_PI * fc / fs;
    const double cw = cos(w0);
    const double alpha = sin(w0) / (2.0 * q);
    const double a0 = 1.0 + alpha;

    coef->b0 = (float)(((1.0 - cw) / 2.0) / a0);
    coef->b1 = (float)((1.0 - cw) / a0);
    coef->b2 = coef->b0;
    coef->a1 = (float)((-2.0 * cw) / a0);
    coef->a2 = (float)((1.0 - alpha) / a0);
    return 0;
}

void tlm_biquad_reset(tlm_biquad_state_t *state)
{
    state->z1 = 0.0f;
    state->z2 = 0.0f;
}

void tlm_biquad_prime(const tlm_biquad_coef_t *coef, tlm_biquad_state_t *state, float x0)
{
    /* Em regime com x = y = x0:  z1 = y - b0*x ;  z2 = b2*x - a2*y  */
    state->z1 = x0 - coef->b0 * x0;
    state->z2 = coef->b2 * x0 - coef->a2 * x0;
}

void tlm_biquad_process(const tlm_biquad_coef_t *coef, tlm_biquad_state_t *state,
                        const float *in, float *out, size_t n)
{
    const float b0 = coef->b0, b1 = coef->b1, b2 = coef->b2;
    const float a1 = coef->a1, a2 = coef->a2;
    float z1 = state->z1, z2 = state->z2;

    for (size_t i = 0; i < n; i++) {
        const float x = in[i];
        const float y = b0 * x + z1;
        z1 = b1 * x - a1 * y + z2;
        z2 = b2 * x - a2 * y;
        out[i] = y;
    }

    state->z1 = z1;
    state->z2 = z2;
}

/* ------------------------------------------------------------------------- */
/* Decimação min/max                                                         */
/* ------------------------------------------------------------------------- */

size_t tlm_decimate_minmax(const float *in, size_t n, float *out, size_t buckets)
{
    if (buckets == 0 || n == 0) {
        return 0;
    }
    if (n <= 2 * buckets) {
        memcpy(out, in, n * sizeof(float));
        return n;
    }

    size_t w = 0;
    for (size_t b = 0; b < buckets; b++) {
        const size_t start = (size_t)(((uint64_t)b * n) / buckets);
        const size_t end = (size_t)(((uint64_t)(b + 1) * n) / buckets);

        size_t imin = start, imax = start;
        for (size_t i = start + 1; i < end; i++) {
            if (in[i] < in[imin]) imin = i;
            if (in[i] > in[imax]) imax = i;
        }
        /* Emite na ordem em que ocorreram para preservar a forma do sinal. */
        if (imin <= imax) {
            out[w++] = in[imin];
            out[w++] = in[imax];
        } else {
            out[w++] = in[imax];
            out[w++] = in[imin];
        }
    }
    return w;
}

/* ------------------------------------------------------------------------- */
/* Welford                                                                   */
/* ------------------------------------------------------------------------- */

void tlm_welford_reset(tlm_welford_t *w)
{
    w->n = 0;
    w->mean = 0.0;
    w->m2 = 0.0;
    w->min = INFINITY;
    w->max = -INFINITY;
}

void tlm_welford_update(tlm_welford_t *w, const float *x, size_t n)
{
    uint64_t count = w->n;
    double mean = w->mean, m2 = w->m2, mn = w->min, mx = w->max;

    for (size_t i = 0; i < n; i++) {
        const double v = (double)x[i];
        count++;
        const double delta = v - mean;
        mean += delta / (double)count;
        m2 += delta * (v - mean);
        if (v < mn) mn = v;
        if (v > mx) mx = v;
    }

    w->n = count;
    w->mean = mean;
    w->m2 = m2;
    w->min = mn;
    w->max = mx;
}

double tlm_welford_variance(const tlm_welford_t *w, int ddof)
{
    if (ddof < 0 || w->n <= (uint64_t)ddof) {
        return 0.0;
    }
    return w->m2 / (double)(w->n - (uint64_t)ddof);
}

/* ------------------------------------------------------------------------- */
/* Goertzel                                                                  */
/* ------------------------------------------------------------------------- */

double tlm_goertzel_amplitude(const float *x, size_t n, double fs, double freq)
{
    if (n == 0 || !(fs > 0.0)) {
        return 0.0;
    }
    const double coeff = 2.0 * cos(2.0 * M_PI * freq / fs);
    double s1 = 0.0, s2 = 0.0;

    for (size_t i = 0; i < n; i++) {
        const double s = (double)x[i] + coeff * s1 - s2;
        s2 = s1;
        s1 = s;
    }

    double power = s1 * s1 + s2 * s2 - coeff * s1 * s2;
    if (power < 0.0) power = 0.0; /* erro de arredondamento */
    return 2.0 * sqrt(power) / (double)n;
}

uint32_t tlm_version(void)
{
    return (TLM_VERSION_MAJOR << 16) | (TLM_VERSION_MINOR << 8) | TLM_VERSION_PATCH;
}
