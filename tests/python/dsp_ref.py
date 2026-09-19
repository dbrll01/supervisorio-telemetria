"""
dsp_ref.py — Implementação de referência dos kernels numéricos (ARQUITETURA.md §6).

Espelho 1:1 de native/telemetry.c. O filtro emula float32 operação por operação
(arredondando cada resultado intermediário), de modo que a saída é BIT A BIT
igual à da DLL compilada com -ffp-contract=off — verificado em test_dsp.py.
Não depende de NumPy.
"""
from __future__ import annotations

import math
import struct
from dataclasses import dataclass

_F = struct.Struct("<f")


def f32(x: float) -> float:
    """Arredonda um double para float32 (como uma atribuição a float em C)."""
    return _F.unpack(_F.pack(x))[0]


# ---------------------------------------------------------------- biquad

@dataclass
class BiquadCoef:
    b0: float
    b1: float
    b2: float
    a1: float
    a2: float


@dataclass
class BiquadState:
    z1: float = 0.0
    z2: float = 0.0


def biquad_lowpass(fs: float, fc: float) -> BiquadCoef:
    """Butterworth passa-baixa, RBJ Audio EQ Cookbook, Q = 1/√2."""
    if not (fs > 0 and 0 < fc < fs / 2):
        raise ValueError("requer 0 < fc < fs/2")
    q = 0.70710678118654752440
    w0 = 2.0 * math.pi * fc / fs
    cw = math.cos(w0)
    alpha = math.sin(w0) / (2.0 * q)
    a0 = 1.0 + alpha
    b0 = f32(((1.0 - cw) / 2.0) / a0)
    return BiquadCoef(b0, f32((1.0 - cw) / a0), b0, f32((-2.0 * cw) / a0), f32((1.0 - alpha) / a0))


def biquad_prime(c: BiquadCoef, st: BiquadState, x0: float) -> None:
    st.z1 = f32(x0 - f32(c.b0 * x0))
    st.z2 = f32(f32(c.b2 * x0) - f32(c.a2 * x0))


def biquad_process(c: BiquadCoef, st: BiquadState, x: list[float]) -> list[float]:
    """Transposed Direct Form II — estado persiste entre chamadas."""
    z1, z2 = st.z1, st.z2
    out = []
    for xi in x:
        xi = f32(xi)
        y = f32(f32(c.b0 * xi) + z1)
        z1 = f32(f32(f32(c.b1 * xi) - f32(c.a1 * y)) + z2)
        z2 = f32(f32(c.b2 * xi) - f32(c.a2 * y))
        out.append(y)
    st.z1, st.z2 = z1, z2
    return out


# ---------------------------------------------------------------- decimação

def decimate_minmax(x: list[float], buckets: int) -> list[float]:
    """Retém min e max de cada bucket, na ordem em que ocorrem. O(N)."""
    n = len(x)
    if buckets <= 0 or n == 0:
        return []
    if n <= 2 * buckets:
        return list(x)
    out = []
    for b in range(buckets):
        start, end = b * n // buckets, (b + 1) * n // buckets
        imin = imax = start
        for i in range(start + 1, end):
            if x[i] < x[imin]:
                imin = i
            if x[i] > x[imax]:
                imax = i
        out += [x[imin], x[imax]] if imin <= imax else [x[imax], x[imin]]
    return out


def decimate_mean(x: list[float], buckets: int) -> list[float]:
    """Contraprova do §6.2: a média por bucket apaga eventos curtos."""
    n = len(x)
    return [sum(x[b * n // buckets:(b + 1) * n // buckets]) / ((b + 1) * n // buckets - b * n // buckets)
            for b in range(buckets)]


# ---------------------------------------------------------------- Welford

@dataclass
class Welford:
    n: int = 0
    mean: float = 0.0
    m2: float = 0.0
    min: float = math.inf
    max: float = -math.inf

    def update(self, xs) -> None:
        for v in xs:
            v = float(v)
            self.n += 1
            delta = v - self.mean
            self.mean += delta / self.n
            self.m2 += delta * (v - self.mean)
            self.min = min(self.min, v)
            self.max = max(self.max, v)

    def variance(self, ddof: int = 0) -> float:
        return self.m2 / (self.n - ddof) if self.n > ddof else 0.0


# ---------------------------------------------------------------- Goertzel

def goertzel_amplitude(x: list[float], fs: float, freq: float) -> float:
    """Amplitude de pico da componente em `freq` Hz, sem FFT. O(N), sem buffer."""
    if not x or fs <= 0:
        return 0.0
    coeff = 2.0 * math.cos(2.0 * math.pi * freq / fs)
    s1 = s2 = 0.0
    for v in x:
        s1, s2 = float(v) + coeff * s1 - s2, s1
    power = max(0.0, s1 * s1 + s2 * s2 - coeff * s1 * s2)
    return 2.0 * math.sqrt(power) / len(x)
