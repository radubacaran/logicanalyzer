#!/usr/bin/env python3
"""Continuous streaming test client for the LogicAnalyzer firmware (docs/STREAMING_PROTOCOL.md).

Examples:
  python3 -I tools/stream_test.py --info
  python3 -I tools/stream_test.py --channels 8 --freq 1000000 --source 1 --duration 60
  python3 -I tools/stream_test.py --first 0 --channels 4 --freq 100000 --source 0 --duration 5 --out cap.bin

  python3 -I tools/stream_test.py --mode rle --channels 1 --freq 22222222 --source 2 --duration 60

With --source 1 (internal counter) every sample is checked to be previous + 1 (mod 2^channels),
also across packets. With --source 2 (sparse pattern: run k is (k mod 64)+1 samples, alternating level)
and --source 3 (toggles every sample) every run length and level is checked exactly, in raw and RLE mode,
after locking onto the phase with the first two runs.
Exit code 0 means: no protocol/data errors and END received with the expected reason.
"""
import argparse
import glob
import struct
import sys
import time

import numpy as np
import serial

MAGIC = b"SD"
HDR = struct.Struct("<2sBBHH")
END = struct.Struct("<QB3x")


def frame(payload: bytes) -> bytes:
    out = bytearray(b"\x55\xAA")
    for b in payload:
        if b in (0xAA, 0x55, 0xF0):
            out += bytes((0xF0, b ^ 0xF0))
        else:
            out.append(b)
    out += b"\xAA\x55"
    return bytes(out)


def find_port():
    ports = glob.glob("/dev/serial/by-id/*LogicAnalyzer*")
    if not ports:
        sys.exit("no LogicAnalyzer serial port found")
    return ports[0]


def read_lines(ser, timeout=1.0):
    end = time.time() + timeout
    data = b""
    while time.time() < end:
        chunk = ser.read(ser.in_waiting or 1)
        if chunk:
            data += chunk
            end = time.time() + 0.2
    return data.decode(errors="replace")


class CounterChecker:
    """Checks the packed incrementing counter by comparing against a precomputed packed pattern."""

    def __init__(self, n):
        self.n = n
        self.mask = (1 << n) - 1
        period_bits = (1 << n) * n
        bits = period_bits
        while bits % 32:
            bits += period_bits
        per_word = 32 // n
        words = []
        i = 0
        for _ in range(bits // 32):
            w = 0
            for k in range(per_word):
                w |= (i & self.mask) << (k * n)
                i += 1
            words.append(w)
        self.pattern_len = bits // 8
        pat = struct.pack("<%dI" % len(words), *words)
        reps = (self.pattern_len + 8192) // self.pattern_len + 2
        self.big = pat * reps
        self.pos = None  # byte offset inside pattern of the next expected byte
        self.bad_bytes = 0
        self.bad_packets = 0
        self.first_error = None

    def _sync(self, payload):
        """(Re)synchronises on the first sample of payload; only possible on pattern-aligned values."""
        first = payload[0] | (payload[1] << 8) | (payload[2] << 16) | (payload[3] << 24)
        v = first & self.mask
        if (v * self.n) % 32:
            return False
        self.pos = (v * self.n // 8) % self.pattern_len
        return True

    def check(self, payload, offset_bytes):
        if not payload:
            return
        if self.pos is None:
            if not self._sync(payload):
                self.bad_packets += 1
                return
        exp = self.big[self.pos:self.pos + len(payload)]
        if exp != payload:
            self.bad_packets += 1
            nbad = sum(1 for a, b in zip(exp, payload) if a != b)
            self.bad_bytes += nbad
            if self.first_error is None:
                i = next(i for i, (a, b) in enumerate(zip(exp, payload)) if a != b)
                self.first_error = "stream byte %d: expected %02x got %02x" % (offset_bytes + i, exp[i], payload[i])
            self._sync(payload[-4:])
            self.pos = (self.pos + 4) % self.pattern_len if self.pos is not None else None
            return
        self.pos = (self.pos + len(payload)) % self.pattern_len


class RunChecker:
    """Exact checker for the test patterns, fed with complete runs (value, length) in stream order.

    Run 0 (start-up level, includes the RLE virtual sample) is skipped, run 1 locks the phase,
    every later run must match exactly. The final (cut) run is only checked to be <= expected."""

    def __init__(self, source):
        self.period = 64 if source == 2 else 1
        self.idx = 0          # complete runs seen
        self.k = None         # pattern index of the next expected run
        self.level = None     # level of the next expected run
        self.checked = 0
        self.bad = 0
        self.first_error = None
        self.samples = 0      # samples in complete runs

    def _err(self, msg):
        self.bad += 1
        if self.first_error is None:
            self.first_error = msg

    def feed(self, vals, lens):
        n = len(lens)
        if n == 0:
            return
        self.samples += int(lens.sum())
        i = 0
        while i < n:
            if self.idx == 0:
                self.idx += 1
                i += 1
                continue
            if self.k is None:
                L = int(lens[i])
                if L > self.period:
                    self._err("lock run %d: length %d" % (self.idx, L))
                    self.idx += 1
                    i += 1
                    continue
                self.k = L % self.period  # next run index
                self.level = int(vals[i]) ^ 1
                self.idx += 1
                i += 1
                continue
            m = n - i
            ar = np.arange(m, dtype=np.int64)
            exp_len = ((self.k + ar) % self.period) + 1
            exp_val = (self.level ^ (ar & 1))
            bad = (lens[i:] != exp_len) | (vals[i:] != exp_val)
            if bad.any():
                j = int(np.flatnonzero(bad)[0])
                self.checked += j
                self._err("run %d: expected len %d level %d, got len %d level %d" % (
                    self.idx + j, exp_len[j], exp_val[j], lens[i + j], vals[i + j]))
                # re-lock on the bad run
                self.idx += j
                i += j
                self.k = None
                continue
            self.checked += m
            self.idx += m
            self.k = int((self.k + m) % self.period)
            self.level = int(self.level ^ (m & 1))
            i = n

    def final(self, val, length):
        if self.k is None or length is None:
            return
        exp = (self.k % self.period) + 1
        if length > exp or val != self.level:
            self._err("final run: expected len <= %d level %d, got len %d level %d" % (exp, self.level, length, val))


class RunAssembler:
    """Turns raw samples or RLE records into complete runs, merging continuations (packet borders, saturated RLE words)."""

    def __init__(self, n, sink):
        self.n = n
        self.mask = (1 << n) - 1
        self.sink = sink
        self.pv = None
        self.pl = 0
        self.max_run = 1 << (32 - n)
        self.sat_errors = 0
        self.prev_word_val = None
        self.prev_word_len = None

    def _push(self, vals, lens):
        if len(vals) == 0:
            return
        if self.pv is not None:
            vals = np.concatenate(([self.pv], vals))
            lens = np.concatenate(([self.pl], lens))
        # merge consecutive equal values
        brk = np.flatnonzero(vals[1:] != vals[:-1]) + 1
        starts = np.concatenate(([0], brk))
        mv = vals[starts]
        ml = np.add.reduceat(lens, starts)
        self.pv = int(mv[-1])
        self.pl = int(ml[-1])
        if self.sink:
            self.sink.feed(mv[:-1], ml[:-1])

    def rle(self, payload):
        w = np.frombuffer(payload, dtype="<u4").astype(np.int64)
        vals = w & self.mask
        lens = (w >> self.n) + 1
        # a word followed by one with the same value must be a saturated (maximum length) run
        if self.prev_word_val is not None:
            v2 = np.concatenate(([self.prev_word_val], vals))
            l2 = np.concatenate(([self.prev_word_len], lens))
        else:
            v2, l2 = vals, lens
        same = v2[1:] == v2[:-1]
        self.sat_errors += int(np.count_nonzero(same & (l2[:-1] != self.max_run)))
        self.prev_word_val = int(vals[-1])
        self.prev_word_len = int(lens[-1])
        self._push(vals, lens)
        return int(lens.sum()), len(w)

    def raw1(self, payload):
        bits = np.unpackbits(np.frombuffer(payload, dtype=np.uint8), bitorder="little").astype(np.int64)
        brk = np.flatnonzero(bits[1:] != bits[:-1]) + 1
        starts = np.concatenate(([0], brk))
        ends = np.concatenate((brk, [len(bits)]))
        self._push(bits[starts], ends - starts)

    def finish(self):
        return self.pv, (self.pl if self.pv is not None else None)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", default=None)
    ap.add_argument("--first", type=int, default=0, help="first channel (0-based)")
    ap.add_argument("--channels", type=int, default=8)
    ap.add_argument("--freq", type=int, default=1000000)
    ap.add_argument("--source", type=int, default=1,
                    help="0 = pins, 1 = test counter (raw), 2 = sparse pattern, 3 = dense pattern (2/3: 1 channel)")
    ap.add_argument("--mode", choices=("raw", "rle"), default="raw")
    ap.add_argument("--v1", action="store_true", help="send the old 7-byte request (raw only)")
    ap.add_argument("--duration", type=float, default=10.0)
    ap.add_argument("--out", default=None, help="dump raw payload to this file")
    ap.add_argument("--info", action="store_true", help="only query STREAM_INFO")
    ap.add_argument("--expect-reason", type=int, default=0)
    ap.add_argument("--quiet", action="store_true")
    ap.add_argument("--split-stop", action="store_true", help="send the stop frame in two writes 1 ms apart")
    a = ap.parse_args()

    port = a.port or find_port()
    ser = serial.Serial(port, 115200, timeout=0.05)
    ser.reset_input_buffer()

    if a.info:
        ser.write(frame(bytes([9])))
        print(read_lines(ser).strip())
        return 0

    mode = 1 if a.mode == "rle" else 0
    if a.v1:
        req = struct.pack("<BBIB", a.first, a.channels, a.freq, a.source)
    else:
        req = struct.pack("<BBIBB", a.first, a.channels, a.freq, a.source, mode)
    ser.write(frame(bytes([7]) + req))

    buf = bytearray()
    t_end = time.time() + 3
    line = None
    while time.time() < t_end:
        buf += ser.read(ser.in_waiting or 1)
        i = buf.find(b"\n")
        if i >= 0:
            line = buf[:i].decode(errors="replace").strip()
            del buf[:i + 1]
            break
    if line != "STREAM_STARTED":
        print("start failed: %r (rest %r)" % (line, bytes(buf[:64])))
        return 2

    out = open(a.out, "wb") if a.out else None
    checker = CounterChecker(a.channels) if (a.source == 1 and mode == 0) else None
    runchk = RunChecker(a.source) if a.source in (2, 3) else None
    asm = RunAssembler(a.channels, runchk) if (mode == 1 or runchk) else None
    rate = None
    rle_samples = 0
    records = 0
    exp_seq = 0
    seq_errors = magic_errors = 0
    payload_bytes = 0
    packets = 0
    overflow_flag = False
    end_info = None
    t_start = time.time()
    t_first = t_last = None
    stop_sent = False
    last_report = t_start
    deadline_after_stop = None

    while end_info is None:
        now = time.time()
        if not stop_sent and now - t_start >= a.duration:
            if a.split_stop:
                f8 = frame(bytes([8]))
                ser.write(f8[:1])
                ser.flush()
                time.sleep(0.001)
                ser.write(f8[1:])
            else:
                ser.write(frame(bytes([8])))
            stop_sent = True
            deadline_after_stop = now + 5
        if deadline_after_stop and now > deadline_after_stop:
            print("timeout waiting for END")
            break
        if not stop_sent and now - last_report > 5 and not a.quiet:
            last_report = now
            el = (t_last or now) - (t_first or now)
            rate = payload_bytes / el if el > 0 else 0
            print("  %.0fs  %d bytes  %.0f B/s  errors %d" % (now - t_start, payload_bytes, rate,
                                                              (checker.bad_packets if checker else 0) + seq_errors + magic_errors
                                                              + (runchk.bad if runchk else 0)))
            sys.stdout.flush()

        chunk = ser.read(max(ser.in_waiting, 1))
        if chunk:
            buf += chunk
        pos = 0
        while len(buf) - pos >= HDR.size:
            magic, ptype, flags, seq, ln = HDR.unpack_from(buf, pos)
            if magic != MAGIC or ptype not in (1, 2, 3, 4) or ln > 4096:
                magic_errors += 1
                j = buf.find(MAGIC, pos + 1)
                pos = j if j >= 0 else len(buf) - 1
                continue
            if len(buf) - pos < HDR.size + ln:
                break
            payload = bytes(buf[pos + HDR.size:pos + HDR.size + ln])
            pos += HDR.size + ln
            if seq != exp_seq:
                seq_errors += 1
                if not a.quiet:
                    print("seq error: expected %d got %d" % (exp_seq, seq))
            exp_seq = (seq + 1) & 0xFFFF
            if flags & 1:
                overflow_flag = True
            packets += 1
            if ptype == 4:
                if packets != 1 or ln != 8:
                    magic_errors += 1
                    print("RATE packet not first / bad length")
                rate = struct.unpack("<II", payload)
                continue
            if packets == 1:
                magic_errors += 1
                print("first packet is not RATE")
            if ptype in (1, 3):
                if ln % 4 or ptype != (3 if mode == 1 else 1):
                    magic_errors += 1
                if t_first is None:
                    t_first = time.time()
                t_last = time.time()
                if checker:
                    checker.check(payload, payload_bytes)
                if asm and ln:
                    if mode == 1:
                        ns, nr = asm.rle(payload)
                        rle_samples += ns
                        records += nr
                    else:
                        asm.raw1(payload)
                if out:
                    out.write(payload)
                payload_bytes += ln
            else:
                if ln == 12:
                    end_info = END.unpack(payload)
                else:
                    magic_errors += 1
                    end_info = (-1, 2)
                break
        del buf[:pos]

    elapsed = (t_last - t_first) if (t_first and t_last and t_last > t_first) else 0
    if mode == 1:
        samples = rle_samples - 1 if rle_samples else 0
    else:
        samples = payload_bytes * 8 // a.channels
    raw_rate = a.freq * a.channels / 8
    print("port=%s first=%d channels=%d freq=%d source=%d mode=%s duration=%.1fs" % (
        port, a.first, a.channels, a.freq, a.source, a.mode, a.duration))
    errors = seq_errors + magic_errors
    if rate:
        sysclk, cps = rate
        actual = sysclk / cps
        print("RATE: sysclk %d Hz, %d cycles/sample -> %.3f Hz (requested %d, error %.4f%%)" % (
            sysclk, cps, actual, a.freq, (actual - a.freq) * 100.0 / a.freq))
    else:
        print("RATE packet missing")
        errors += 1
    print("required %.0f B/s raw, received %d bytes in %d packets, throughput %.0f B/s" % (
        raw_rate, payload_bytes, packets, payload_bytes / elapsed if elapsed else 0))
    if mode == 1:
        wall = (t_last - t_start) if t_last else 0
        print("RLE: %d records, %.0f records/s, %d samples, compression %.1fx vs raw, saturation errors %d" % (
            records, records / wall if wall else 0, samples,
            (samples * a.channels / 8.0) / payload_bytes if payload_bytes else 0, asm.sat_errors))
        errors += asm.sat_errors
    print("seq errors %d, framing errors %d" % (seq_errors, magic_errors))
    if runchk:
        fv, fl = asm.finish()
        runchk.final(fv, fl)
        print("pattern: %d runs checked exactly, %d bad%s" % (
            runchk.checked, runchk.bad, (" (first: %s)" % runchk.first_error) if runchk.first_error else ""))
        if runchk.checked == 0:
            errors += 1
        errors += runchk.bad
    if checker:
        print("data errors: %d bad packets, %d bad bytes%s" % (
            checker.bad_packets, checker.bad_bytes, (" (first: %s)" % checker.first_error) if checker.first_error else ""))
        errors += checker.bad_packets
    if end_info:
        total, reason = end_info
        rname = {0: "host stop", 1: "OVERFLOW", 2: "internal error"}.get(reason, str(reason))
        print("END: totalSamples=%d (counted %d, %s), reason=%d (%s), overflow flag=%s" % (
            total, samples, "match" if total == samples else "MISMATCH", reason, rname, overflow_flag))
        if total != samples:
            errors += 1
        if reason != a.expect_reason:
            errors += 1
    else:
        print("END: not received")
        errors += 1
    # Device must answer commands again afterwards
    ser.reset_input_buffer()
    ser.write(frame(bytes([0])))
    idr = read_lines(ser, 1.0).strip().splitlines()
    print("ID after stream: %s" % (idr[0] if idr else "NO ANSWER"))
    if not idr or not idr[0].startswith("LOGIC_ANALYZER"):
        errors += 1
    print("RESULT: %s" % ("PASS" if errors == 0 else "FAIL (%d)" % errors))
    if out:
        out.close()
    return 0 if errors == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
