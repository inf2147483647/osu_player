#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""用 beat-this ONNX 的对数梅尔谱输出直接估计「小节原点相位」，验证能否达到 ±30ms。

与上游 minimal 后处理不同，这里不做峰值序列，而是把整段 logits 折叠到估计拍长上：
- 拍相位 φ0 = 使 Σ beat_logit(φ0 + m·T) 最大的 φ；
- 小节原点 = φ0 + k·T，k 取使 Σ downbeat_logit 最大的那一个（0..3）。

输出 training/out/onnx-phase.tsv 与命中率，用于判断值得不值得把相位换成模型。
"""

from __future__ import annotations

import argparse
import json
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


def pick_peaks(logits: np.ndarray) -> list[int]:
    peaks = []

    for i in range(len(logits)):
        value = logits[i]

        if value <= 0:
            continue

        lo = max(0, i - 3)
        hi = min(len(logits), i + 4)

        if value >= logits[lo:hi].max():
            peaks.append(i)

    merged = []
    previous = -99

    for peak in peaks:
        if peak - previous <= 1 and merged:
            merged[-1] = (merged[-1] + peak) / 2
        else:
            merged.append(float(peak))

        previous = peak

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
        lo = max(0, start)
        hi = min(start + CHUNK, frames)
        offset = max(0, -start)
        window[0, offset:offset + hi - lo] = log_mel[lo:hi]
        b, d = session.run(None, {"spect": window})

        for k in range(BORDER, CHUNK - BORDER):
            destination = start + k

            if 0 <= destination < frames:
                beat[destination] = b[0, k]
                down[destination] = d[0, k]

    return beat, down


def sample(logits: np.ndarray, positions: np.ndarray) -> np.ndarray:
    valid = (positions >= 0) & (positions <= len(logits) - 1)

    if not valid.any():
        return np.zeros(1)

    values = np.interp(positions[valid], np.arange(len(logits)), logits)
    return values


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--seconds", type=float, default=90.0)
    parser.add_argument("--limit", type=int, default=0)
    parser.add_argument("--out", default=os.path.join(ROOT, "training", "out", "onnx-phase.tsv"))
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

    if args.limit > 0:
        songs = [s for s in songs if (s.get("audio") or {}).get("path")][: args.limit]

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
            wave = torch.tensor(wave, dtype=torch.float32)
            mel = mel_transform(wave)
            log_mel = torch.log1p(1000 * mel).T.numpy()
            beat, down = logits_for(session, log_mel)
        except Exception as error:  # noqa: BLE001
            print("  error", error, flush=True)
            continue

        peaks = pick_peaks(beat)

        if len(peaks) < 8:
            print("  too few peaks", flush=True)
            continue

        intervals = np.diff(peaks)
        period = float(np.median(intervals))
        bpm = 60.0 * FPS / period
        truth_beat = 60000.0 / truth_bpm
        truth_bar = truth_beat * 4

        # φ0：整段 beat logits 折叠到拍长上的最大相位
        grid = np.arange(0, period, 0.05)
        best_phase = 0.0
        best_score = -1e18

        for phase in grid:
            positions = phase + np.arange(0, int((len(beat) - 1 - phase) / period) + 1) * period
            score = float(sample(beat, positions).sum())

            if score > best_score:
                best_score = score
                best_phase = phase

        # k：四拍里哪一拍更像重拍
        down_scores = []

        for k in range(4):
            positions = best_phase + k * period + np.arange(0, int((len(down) - 1 - best_phase - k * period) / (4 * period)) + 1) * 4 * period
            down_scores.append(float(sample(down, positions).mean()))

        k_best = int(np.argmax(down_scores))
        origin_ms = (best_phase + k_best * period) / FPS * 1000.0

        beat_error = abs(fold(origin_ms - first_beat, truth_beat))
        bar_error = abs(fold(origin_ms - first_beat, truth_bar))
        bpm_error = abs(round(bpm) - truth_bpm)

        rows.append((song.get("name") or song["id"], truth_bpm, bpm, k_best,
                     beat_error, bar_error, bpm_error))
        print(f"  bpm {bpm:.2f}/{truth_bpm:.2f} k {k_best} beat {beat_error:.0f} bar {bar_error:.0f}", flush=True)

    with open(args.out, "w", encoding="utf-8") as f:
        f.write("name\ttruth_bpm\tbpm\tk\tbeat_err\tbar_err\tbpm_err\n")

        for row in rows:
            f.write("\t".join(str(value) for value in row) + "\n")

    n = len(rows)
    beat_hits = sum(1 for r in rows if r[4] <= 30)
    bar_hits = sum(1 for r in rows if r[5] <= 30)
    bpm_hits = sum(1 for r in rows if r[6] <= 0.25)
    print(f"\n样本 {n}：拍 ±30 {beat_hits} ({beat_hits / n * 100:.1f}%)，"
          f"小节 ±30 {bar_hits} ({bar_hits / n * 100:.1f}%)，BPM 精确 {bpm_hits}")
    print(f"小节误差中位 {statistics.median(r[5] for r in rows):.0f}ms")
    return 0


if __name__ == "__main__":
    sys.exit(main())
