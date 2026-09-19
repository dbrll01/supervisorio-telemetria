"""
protocol_ref.py — Implementação de referência do protocolo (ARQUITETURA.md §5).

Espelho 1:1 de native/telemetry.c e src/Telemetria.Core/Protocol. Serve de
ORÁCULO: qualquer divergência entre firmware, DLL e aplicação aparece rodando
os mesmos asserts contra um dump real da serial.

Uso como ferramenta:
    python protocol_ref.py dump.bin      # analisa um dump binário capturado
"""
from __future__ import annotations

import struct
import sys
from dataclasses import dataclass, field

SYNC0, SYNC1 = 0xAA, 0x55
FRAME_SIZE = 24
CRC_START, CRC_LEN = 2, 20

# <  little-endian | BB sync | B node | B flags | I seq | I t_ms | f ch0 | f ch1 | H ch2 | H crc
FRAME_STRUCT = struct.Struct("<BBBBIIffHH")
assert FRAME_STRUCT.size == FRAME_SIZE


def crc16_ccitt_false(data: bytes) -> int:
    """CRC-16/CCITT-FALSE: poly 0x1021, init 0xFFFF, sem reflexão, xorout 0."""
    crc = 0xFFFF
    for b in data:
        crc ^= b << 8
        for _ in range(8):
            crc = ((crc << 1) ^ 0x1021) & 0xFFFF if crc & 0x8000 else (crc << 1) & 0xFFFF
    return crc


@dataclass(frozen=True)
class Sample:
    node_id: int
    flags: int
    seq: int
    t_ms: int
    ch0: float
    ch1: float
    ch2: int


def encode(s: Sample) -> bytes:
    body = struct.pack("<BBIIffH", s.node_id, s.flags, s.seq, s.t_ms, s.ch0, s.ch1, s.ch2)
    return bytes([SYNC0, SYNC1]) + body + struct.pack("<H", crc16_ccitt_false(body))


def is_valid(frame: bytes) -> bool:
    if len(frame) < FRAME_SIZE or frame[0] != SYNC0 or frame[1] != SYNC1:
        return False
    (expected,) = struct.unpack_from("<H", frame, 22)
    return crc16_ccitt_false(frame[CRC_START:CRC_START + CRC_LEN]) == expected


def decode(frame: bytes) -> Sample:
    _, _, node, flags, seq, t_ms, ch0, ch1, ch2, _ = FRAME_STRUCT.unpack_from(frame)
    return Sample(node, flags, seq, t_ms, ch0, ch1, ch2)


@dataclass
class Parser:
    """Máquina de estados HUNT / LEN / CRC / EMIT (§5.3)."""

    buf: bytearray = field(default_factory=bytearray)
    frames_ok: int = 0
    crc_errors: int = 0
    resyncs: int = 0          # bytes descartados em HUNT
    lost: int = 0             # soma dos saltos de sequência
    last_seq: dict[int, int] = field(default_factory=dict)

    def append(self, data: bytes) -> list[Sample]:
        self.buf += data
        out: list[Sample] = []
        i = 0
        n = len(self.buf)
        while n - i >= 1:
            if self.buf[i] != SYNC0:                       # HUNT
                i += 1; self.resyncs += 1; continue
            if n - i < 2:
                break
            if self.buf[i + 1] != SYNC1:
                i += 1; self.resyncs += 1; continue
            if n - i < FRAME_SIZE:                         # LEN: aguarda, não descarta
                break
            frame = bytes(self.buf[i:i + FRAME_SIZE])
            if not is_valid(frame):                        # CRC: avança 1 byte, não 24
                self.crc_errors += 1
                i += 1
                continue
            s = decode(frame)                              # EMIT
            i += FRAME_SIZE
            prev = self.last_seq.get(s.node_id)
            if prev is not None and s.seq > prev + 1:
                self.lost += s.seq - prev - 1
            self.last_seq[s.node_id] = s.seq
            self.frames_ok += 1
            out.append(s)
        del self.buf[:i]
        return out


def main(path: str) -> int:
    data = open(path, "rb").read()
    p = Parser()
    samples = []
    for k in range(0, len(data), 4096):                    # mesmos pedaços da aplicação
        samples += p.append(data[k:k + 4096])
    per_node: dict[int, int] = {}
    for s in samples:
        per_node[s.node_id] = per_node.get(s.node_id, 0) + 1
    total = p.frames_ok + p.lost
    print(f"arquivo:            {path} ({len(data):,} bytes)")
    print(f"frames válidos:     {p.frames_ok:,}  {per_node}")
    print(f"erros de CRC:       {p.crc_errors:,}")
    print(f"ressincronizações:  {p.resyncs:,} bytes")
    print(f"pacotes perdidos:   {p.lost:,}  ({100 * p.lost / total if total else 0:.3f} %)")
    print(f"bytes pendentes:    {len(p.buf)}")
    return 0


if __name__ == "__main__":
    if len(sys.argv) != 2:
        print(__doc__)
        sys.exit(1)
    sys.exit(main(sys.argv[1]))
