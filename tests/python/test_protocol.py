"""
test_protocol.py — Suíte de fuzz do protocolo (ARQUITETURA.md §5.4, §10.2).

    python -m unittest -v test_protocol

Sem dependências externas. Se a variável TELEMETRIA_DUMP apontar para um dump
binário (real ou do simulador), também valida esse arquivo.
"""
import math
import os
import random
import struct
import unittest

from protocol_ref import FRAME_SIZE, Parser, Sample, crc16_ccitt_false, decode, encode, is_valid


def f32(x: float) -> float:
    return struct.unpack("<f", struct.pack("<f", x))[0]


def make(seq: int, node: int = 1) -> Sample:
    return Sample(node, seq % 4, seq, (1000 + 4 * seq) & 0xFFFFFFFF, f32(math.sin(seq * 0.1)), f32(seq * 0.25 - 7.5), (seq * 13) & 0xFFFF)


class TestProtocol(unittest.TestCase):
    def test_crc_vetor_padrao(self):
        self.assertEqual(crc16_ccitt_false(b"123456789"), 0x29B1)

    def test_roundtrip_exato(self):
        for i in range(1000):
            s = make(i, 1 + i % 2)
            f = encode(s)
            self.assertEqual(len(f), FRAME_SIZE)
            self.assertTrue(is_valid(f))
            self.assertEqual(decode(f), s)

    def test_fragmentacao_1a7_bytes_2000_frames_zero_perdas(self):
        rng = random.Random(42)
        sent = [make(i // 2, 1 + i % 2) for i in range(2000)]
        data = b"".join(encode(s) for s in sent)
        p, got, pos = Parser(), [], 0
        while pos < len(data):
            n = rng.randint(1, 7)
            got += p.append(data[pos:pos + n])
            pos += n
        self.assertEqual(got, sent)
        self.assertEqual((p.crc_errors, p.resyncs, p.lost), (0, 0, 0))

    def test_ruido_e_sync_falso_500_de_500_recuperados(self):
        rng = random.Random(7)
        sent, chunks = [], []
        for i in range(500):
            chunks.append(bytes(rng.randrange(256) for _ in range(rng.randint(0, 9))))
            chunks.append(b"\xAA\x55" + bytes(rng.randrange(256) for _ in range(rng.randint(0, 5))))
            s = make(i)
            sent.append(s)
            chunks.append(encode(s))
        data = b"".join(chunks)
        p, got, pos = Parser(), [], 0
        while pos < len(data):
            n = rng.randint(1, 63)
            got += p.append(data[pos:pos + n])
            pos += n
        self.assertEqual(got, sent)
        self.assertGreaterEqual(p.crc_errors, 500)
        self.assertGreater(p.resyncs, 0)

    def test_corrupcao_1_bit_100_porcento_detectada(self):
        rng = random.Random(123)
        for _ in range(1000):
            f = bytearray(encode(make(rng.randrange(1 << 31))))
            bit = rng.randrange(FRAME_SIZE * 8)
            f[bit // 8] ^= 1 << (bit % 8)
            self.assertFalse(is_valid(bytes(f)))

    def test_gap_10_para_13_reporta_2_perdidos(self):
        p = Parser()
        p.append(encode(make(10)))
        p.append(encode(make(13)))
        self.assertEqual(p.lost, 2)

    @unittest.skipUnless(os.environ.get("TELEMETRIA_DUMP"), "defina TELEMETRIA_DUMP=arquivo.bin")
    def test_dump_real(self):
        data = open(os.environ["TELEMETRIA_DUMP"], "rb").read()
        p = Parser()
        samples = []
        for k in range(0, len(data), 4096):
            samples += p.append(data[k:k + 4096])
        self.assertGreater(p.frames_ok, 0)
        self.assertLess(len(p.buf), FRAME_SIZE)                  # nada útil ficou para trás
        self.assertTrue(all(s.node_id in (1, 2) for s in samples))


if __name__ == "__main__":
    unittest.main(verbosity=2)
