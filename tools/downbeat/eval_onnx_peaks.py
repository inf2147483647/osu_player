#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""用 beat-this ONNX（峰值 + 重拍中位相位）评估小节相位，并搜索最优全局延迟。

与 eval_onnx_phase.py 的区别：不做整段折叠（拍长量化会漂移），而是先用峰值序列取
拍长，再把所有重拍位置对 4 拍取模求圆均值，得到「小节原点相位」。

输出 training/out/onnx-peaks.tsv：
  name truth_bpm bpm k_shift beat_signed bar_signed
其中 *_signed 是相对真值网格的有符号偏差（已按真值拍长/小节长折叠）。
"""

from __future__ import annotations

import argparse
import json
import math
import os
import statistics
import sys

import numpy as np

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
MANIFEST = os.path.join(ROOT, "training", "dataset", "manifest.json")
MODEL = os.path.join(os.environ["APPDATA"], "OsuPlayer", "models", "beat-this", "beat_this.onnx")

CHUNK = 1500
BORDER = 6
FPS = 50.0


def fold(value: float, length: float) -> float:
    value %= length

    if value > length / 2:
        value -= length
    elif value < -length / 2:
        value += length

    return value


def pick_peaks(logits: np.ndarray) -> list[float]:
    peaks = []

    for i in range(len(logits)):
        value = logits[i]

        if value <= 0:
            continue

        if value >= logits[max(0, i - 3):min(len(logits), i + 4)].max():
            peaks.append(float(i))

    merged = []

    for peak in peaks:
        if merged and peak - merged[-1] <= 1:
            merged[-1] = (merged[-1] + peak) / 2
        else:
            merged.append(peak)

    return merged


def logits_for(session, log_mel: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    frames = len(log_mel)
    beat = np.full(frames, -1000.0, dtype=np.float32)
    down = np.full(frames, -1000.0, dtype=np.float32)
    starts = []
    start = 0

    while start < frames:
        starts.append(start)

        if start + CHUNK >= frames:
            break

        start += CHUNK - 2 * BORDER

    for start in reversed(starts):
        window = np.zeros((1, CHUNK, 128), dtype=np.float32)
        lo, hi = max(0, start), min(start + CHUNK, frames)
        window[0, max(0, -start):max(0, -start) + hi - lo] = log_mel[lo:hi]
        b, d = session.run(None, {"spect": window})

        for k in range(BORDER, CHUNK - BORDER):
            destination = start + k

            if 0 <= destination < frames:
                beat[destination] = b[0, k]
                down[destination] = d[0, k]

    return beat, down


def circular_median(values: list[float], period: float) -> float:
    """把角度值折叠到 [0,period) 后取圆中位（用余弦和最大化近似）。"""
    if not values:
        return 0.0

    folded = np.array([value % period for value in values])
    grid = np.arange(0, period, 0.05)
    best, best_score = 0.0, -1e18

    for candidate in grid:
        delta = folded - candidate
        score = float(np.cos(2 * math.pi * delta / period).sum())

        if score > best_score:
            best_score, best = score, float(candidate)

    return best


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--seconds", type=float, default=90.0)
    parser.add_argument("--out", default=os.path.join(ROOT, "training", "out", "onnx-peaks.tsv"))
    args = parser.parse_args()

    import librosa
    import onnxruntime as ort
    from torchaudio.transforms import MelSpectrogram
    import torch

    so = ort.SessionOptions()
    so.intra_op_num_threads = 6
    so.inter_op_num_threads = 1
    session = ort.InferenceSession(MODEL, so, providers=["CPUExecutionProvider"])
    mel_transform = MelSpectrogram(sample_rate=22050, n_fft=1024, hop_length=441, n_mels=128,
                                   f_min=30, f_max=11000, power=1.0, normalized="frame_length")

    with open(MANIFEST, "r", encoding="utf-8") as f:
        songs = json.load(f)["songs"]

    rows = []

    for index, song in enumerate(songs, 1):
        path = (song.get("audio") or {}).get("path")

        if not path or not os.path.exists(path):
            continue

        truth_bpm = float(song.get("bpm") or 0)
        first_beat = float(song.get("first_beat_ms") or 0)

        if truth_bpm <= 0:
            continue

        print(f"[{index}] {song.get('name')}", flush=True)

        try:
            wave, _ = librosa.load(path, sr=22050, mono=True, duration=args.seconds)
            mel = mel_transform(torch.tensor(wave, dtype=torch.float32))
            log_mel = torch.log1p(1000 * mel).T.numpy().astype(np.float32)
            beat, down = logits_for(session, log_mel)
        except Exception as error:  # noqa: BLE001
            print("  error", error, flush=True)
            continue

        beats = pick_peaks(beat)
        downbeats = pick_peaks(down)

        if len(beats) < 8:
            continue

        period = float(np.median(np.diff(beats)))
        bpm = 60.0 * FPS / period
        bar = period * 4
        truth_beat = 60000.0 / truth_bpm

        bar_ms = circular_median(downbeats, bar) / FPS * 1000.0
        beat_ms = circular_median(beats, period) / FPS * 1000.0

        beat_signed = fold(beat_ms - first_beat, truth_beat)
        bar_signed = fold(bar_ms - first_beat, truth_beat * 4)

        rows.append((song.get("name") or song["id"], truth_bpm, bpm, len(downbeats),
                     beat_signed, bar_signed))
        print(f"  bpm {bpm:.2f}/{truth_bpm:.2f} down {len(downbeats)} "
              f"beat {beat_signed:.0f} bar {bar_signed:.0f}", flush=True)

    with open(args.out, "w", encoding="utf-8") as f:
        f.write("name\ttruth_bpm\tbpm\tdownbeats\tbeat_signed\tbar_signed\n")

        for row in rows:
            f.write("\t".join(str(value) for value in row) + "\n")

    n = len(rows)
    print(f"\n样本 {n}")

    for shift in (0, 20, 30, 40, 50, 55, 60, 70):
        hits = sum(1 for r in rows if abs(fold(r[5] + shift, 60000.0 / r[1] * 4)) <= 30)
        print(f"  shift +{shift}ms: 小节 ±30 {hits} ({hits / n * 100:.1f}%)")

    print(f"原始小节 |偏差| 中位 {statistics.median(abs(r[5]) for r in rows):.0f}ms")
    return 0


if __name__ == "__main__":
    sys.exit(main())
