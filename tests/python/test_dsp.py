"""
test_dsp.py — Validação numérica dos kernels (ARQUITETURA.md §6, §10.2).

    python -m unittest -v test_dsp

Referência cruzada:
  * contra a implementação independente em dsp_ref.py (sempre);
  * contra o NumPy, se instalado (Welford vs np.mean/np.std);
  * contra a telemetry.dll compilada (via ctypes), se existir em native/build —
    o filtro deve ser BIT A BIT igual ao de dsp_ref.py.
"""
import ctypes
import math
import os
import random
import statistics
import unittest

from dsp_ref import (BiquadCoef, BiquadState, Welford, biquad_lowpass, biquad_prime, biquad_process,
                     decimate_mean, decimate_minmax, f32, goertzel_amplitude)

try:
    import numpy as np
except ImportError:  # NumPy é opcional
    np = None

DLL_PATH = os.path.join(os.path.dirname(__file__), "..", "..", "native", "build", "telemetry.dll")


def sine(n, fs, f, amp=1.0):
    return [f32(amp * math.sin(2 * math.pi * f * i / fs)) for i in range(n)]


def peak(x, skip):
    return max(abs(v) for v in x[skip:])


class TestFiltro(unittest.TestCase):
    def test_fc30_fs1000_preserva_5hz_atenua_300hz(self):
        c = biquad_lowpass(1000, 30)
        gain = peak(biquad_process(c, BiquadState(), sine(6000, 1000, 5)), 2000)
        att_db = 20 * math.log10(peak(biquad_process(c, BiquadState(), sine(6000, 1000, 300)), 2000))
        self.assertGreaterEqual(gain, 0.95, f"ganho {gain:.4f}")
        self.assertLessEqual(att_db, -30, f"atenuação {att_db:.1f} dB")
        print(f"\n  5 Hz: {100 * gain:.1f}% preservado | 300 Hz: {att_db:.1f} dB")

    def test_estado_persiste_entre_blocos(self):
        rng = random.Random(3)
        x = [f32(rng.random() - 0.5) for _ in range(5000)]
        c = biquad_lowpass(1000, 30)
        once = biquad_process(c, BiquadState(), x)
        st, blocks, pos = BiquadState(), [], 0
        while pos < len(x):
            n = rng.randint(1, 300)
            blocks += biquad_process(c, st, x[pos:pos + n])
            pos += n
        self.assertEqual(once, blocks)

    def test_prime_sem_transitorio(self):
        c = biquad_lowpass(240, 30)
        st = BiquadState()
        biquad_prime(c, st, 25.0)
        y = biquad_process(c, st, [25.0] * 300)
        self.assertTrue(all(abs(v - 25.0) < 1e-3 for v in y))

    def test_estabilidade_sem_nan(self):
        rng = random.Random(9)
        c, st = biquad_lowpass(1000, 30), BiquadState()
        for _ in range(50):  # 50k amostras (a suíte C# roda 500k)
            biquad_process(c, st, [rng.uniform(-10, 10) for _ in range(1000)])
        self.assertTrue(math.isfinite(st.z1) and math.isfinite(st.z2))


class TestDecimacao(unittest.TestCase):
    def test_minmax_preserva_pico_unico_media_apaga(self):
        rng = random.Random(1)
        x = [rng.random() * 0.02 for _ in range(200_000)]
        x[123_456] = 9.9
        mm = decimate_minmax(x, 800)
        self.assertEqual(len(mm), 1600)
        self.assertEqual(max(mm), 9.9)
        self.assertLess(max(decimate_mean(x, 800)), 0.05)


class TestWelford(unittest.TestCase):
    def test_igual_referencia_1e9(self):
        rng = random.Random(5)
        x = [rng.gauss(3, 7) for _ in range(200_000)]
        w = Welford()
        for k in range(0, len(x), 777):
            w.update(x[k:k + 777])
        self.assertLess(abs(w.mean - statistics.fmean(x)), 1e-9)
        self.assertLess(abs(math.sqrt(w.variance(0)) - statistics.pstdev(x)), 1e-9)
        if np is not None:
            arr = np.array(x)
            self.assertLess(abs(w.mean - arr.mean()), 1e-9)
            self.assertLess(abs(math.sqrt(w.variance(0)) - arr.std()), 1e-9)


class TestGoertzel(unittest.TestCase):
    def test_60hz_amplitude_2v5_sob_ruido(self):
        rng = random.Random(11)
        x = [v + rng.random() - 0.5 for v in sine(10_000, 1000, 60, 2.5)]
        a60, a150 = goertzel_amplitude(x, 1000, 60), goertzel_amplitude(x, 1000, 150)
        self.assertTrue(2.45 < a60 < 2.55, a60)
        self.assertLess(a150, 0.05)
        print(f"\n  60 Hz: {a60:.3f} | 150 Hz: {a150:.4f}")


class _Coef(ctypes.Structure):
    _fields_ = [(n, ctypes.c_float) for n in ("b0", "b1", "b2", "a1", "a2")]


class _State(ctypes.Structure):
    _fields_ = [("z1", ctypes.c_float), ("z2", ctypes.c_float)]


@unittest.skipUnless(os.path.exists(DLL_PATH) and ctypes.sizeof(ctypes.c_void_p) == 8,
                     "telemetry.dll não compilada (native\\build.bat) ou Python não é 64 bits")
class TestContraDLL(unittest.TestCase):
    """Oráculo × DLL: o mesmo algoritmo deve dar o mesmo resultado, bit a bit."""

    @classmethod
    def setUpClass(cls):
        cls.dll = ctypes.CDLL(os.path.abspath(DLL_PATH))
        cls.dll.tlm_crc16.restype = ctypes.c_uint16
        cls.dll.tlm_crc16.argtypes = [ctypes.c_char_p, ctypes.c_size_t]
        cls.dll.tlm_biquad_lowpass.argtypes = [ctypes.POINTER(_Coef), ctypes.c_double, ctypes.c_double]
        cls.dll.tlm_biquad_process.argtypes = [ctypes.POINTER(_Coef), ctypes.POINTER(_State),
                                               ctypes.POINTER(ctypes.c_float), ctypes.POINTER(ctypes.c_float),
                                               ctypes.c_size_t]
        cls.dll.tlm_goertzel_amplitude.restype = ctypes.c_double
        cls.dll.tlm_goertzel_amplitude.argtypes = [ctypes.POINTER(ctypes.c_float), ctypes.c_size_t,
                                                   ctypes.c_double, ctypes.c_double]

    def test_crc(self):
        self.assertEqual(self.dll.tlm_crc16(b"123456789", 9), 0x29B1)

    def test_filtro_bit_a_bit(self):
        c = _Coef()
        self.dll.tlm_biquad_lowpass(ctypes.byref(c), 240.0, 30.0)
        ref = biquad_lowpass(240, 30)
        self.assertEqual((c.b0, c.b1, c.b2, c.a1, c.a2), (ref.b0, ref.b1, ref.b2, ref.a1, ref.a2))

        rng = random.Random(21)
        x = [f32(rng.uniform(-5, 5)) for _ in range(20_000)]
        arr_in = (ctypes.c_float * len(x))(*x)
        arr_out = (ctypes.c_float * len(x))()
        st = _State()
        self.dll.tlm_biquad_process(ctypes.byref(c), ctypes.byref(st), arr_in, arr_out, len(x))
        self.assertEqual(list(arr_out), biquad_process(ref, BiquadState(), x))

    def test_goertzel(self):
        x = sine(4000, 240, 60, 0.4)
        arr = (ctypes.c_float * len(x))(*x)
        self.assertEqual(self.dll.tlm_goertzel_amplitude(arr, len(x), 240.0, 60.0), goertzel_amplitude(x, 240, 60))


if __name__ == "__main__":
    unittest.main(verbosity=2)
