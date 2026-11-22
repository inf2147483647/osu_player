"""检验：模型拍点相对「低频鼓点起音」的每首延迟，是否解释了它与真值网格的偏差。

如果两者高度相关，就可以用低频起音做每首的延迟校正，把 30ms 内达标率往上推。
"""
import json
import math
import os
import statistics
import sys

import numpy as np
import librosa
import onnxruntime as ort
import torch
from torchaudio.transforms import MelSpectrogram

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
MANIFEST = os.path.join(ROOT, "training", "dataset", "manifest.json")
MODEL = os.path.join(os.environ["APPDATA"], "OsuPlayer", "models", "beat-this", "beat_this.onnx")
CHUNK, BORDER, FPS = 1500, 6, 50.0
HOP_MS = 1000.0 / FPS


def fold(value, length):
    value %= length
    if value > length / 2:
        value -= length
    elif value < -length / 2:
        value += length
    return value


def pick_peaks(logits):
    peaks = []
    for i in range(len(logits)):
        if logits[i] <= 0:
            continue
        if logits[i] >= logits[max(0, i - 3):min(len(logits), i + 4)].max():
            peaks.append(float(i))
    merged = []
    for peak in peaks:
        if merged and peak - merged[-1] <= 1:
            merged[-1] = (merged[-1] + peak) / 2
        else:
            merged.append(peak)
    return merged


def refine(logits, peak):
    i = int(round(peak))
    if i <= 0 or i >= len(logits) - 1:
        return float(peak)
    a, b, c = logits[i - 1], logits[i], logits[i + 1]
    denom = a - 2 * b + c
    if abs(denom) < 1e-9:
        return float(peak)
    return i + max(-0.5, min(0.5, 0.5 * (a - c) / denom))


def logits_for(session, log_mel):
    frames = len(log_mel)
    beat = np.full(frames, -1000.0, dtype=np.float32)
    down = np.full(frames, -1000.0, dtype=np.float32)
    starts, start = [], 0
    while start < frames:
        starts.append(start)
        if start + CHUNK >= frames:
            break
        start += CHUNK - 2 * BORDER
    for start in reversed(starts):
        window = np.zeros((1, CHUNK, 128), dtype=np.float32)
        lo, hi = max(0, start), min(start + CHUNK, frames)
        window[0, 0:hi - lo] = log_mel[lo:hi]
        b, d = session.run(None, {"spect": np.ascontiguousarray(window)})
        for k in range(BORDER, CHUNK - BORDER):
            destination = start + k
            if 0 <= destination < frames:
                beat[destination] = b[0, k]
                down[destination] = d[0, k]
    return beat, down


def fit_grid(beats):
    times = np.array(beats, dtype=np.float64)
    p0 = float(np.median(np.diff(times)))
    if p0 <= 0:
        return None
    k = np.round((times - times[0]) / p0)
    _, unique = np.unique(k, return_index=True)
    unique.sort()
    k, t = k[unique], times[unique]
    if len(k) < 8:
        return None
    A = np.vstack([np.ones_like(k), k]).T
    (t0, p), *_ = np.linalg.lstsq(A, t, rcond=None)
    residual = t - (t0 + k * p)
    keep = np.abs(residual) < 0.2 * p
    if keep.sum() >= 8:
        k, t = k[keep], t[keep]
        A = np.vstack([np.ones_like(k), k]).T
        (t0, p), *_ = np.linalg.lstsq(A, t, rcond=None)
    return float(t0) * HOP_MS, float(p) * HOP_MS


def circular_median(values, period):
    folded = np.array([v % period for v in values])
    grid = np.arange(0, period, 0.25)
    best, best_score = 0.0, -1e18
    for candidate in grid:
        score = float(np.cos(2 * math.pi * (folded - candidate) / period).sum())
        if score > best_score:
            best_score, best = score, float(candidate)
    return best


def main():
    limit = int(sys.argv[1]) if len(sys.argv) > 1 else 40
    seconds = float(sys.argv[2]) if len(sys.argv) > 2 else 90
    so = ort.SessionOptions()
    so.intra_op_num_threads = 6
    so.inter_op_num_threads = 1
    session = ort.InferenceSession(MODEL, so, providers=["CPUExecutionProvider"])
    mel_transform = MelSpectrogram(sample_rate=22050, n_fft=1024, hop_length=441, n_mels=128,
                                   f_min=30, f_max=11000, power=1.0, normalized="frame_length")

    songs = json.load(open(MANIFEST, encoding="utf-8"))["songs"]
    rows, done = [], 0

    for index, song in enumerate(songs, 1):
        if done >= limit:
            break
        path = (song.get("audio") or {}).get("path")
        if not path or not os.path.exists(path):
            continue
        truth_bpm = float(song.get("bpm") or 0)
        first_beat = float(song.get("first_beat_ms") or 0)
        if truth_bpm <= 0:
            continue
        print(f"[{index}] {song.get('name')}", flush=True)
        try:
            wave, _ = librosa.load(path, sr=22050, mono=True, duration=seconds)
            mel = mel_transform(torch.tensor(wave, dtype=torch.float32))
            log_mel = torch.log1p(1000 * mel).T.numpy().astype(np.float32)
            beat_logits, down_logits = logits_for(session, log_mel)
        except Exception as error:  # noqa: BLE001
            print("  error", repr(error), flush=True)
            continue

        beats = [refine(beat_logits, p) for p in pick_peaks(beat_logits)]
        grid = fit_grid(beats) if len(beats) >= 8 else None
        if grid is None:
            continue
        t0_ms, period_ms = grid

        # 低频鼓点包络（mel 前 3 个频带 ≈ 30–150Hz）
        mel_low = librosa.feature.melspectrogram(y=wave, sr=22050, n_fft=1024, hop_length=441,
                                                n_mels=32, fmin=20, fmax=150, power=1.0)
        low = np.log1p(1000 * mel_low).sum(axis=0)
        low = np.maximum(np.diff(low, prepend=low[0]), 0)
        low_peaks = librosa.util.peak_pick(low, pre_max=3, post_max=3, pre_avg=6, post_avg=6,
                                           delta=0.1 * (low.std() or 1), wait=5)
        low_peaks_ms = np.asarray(low_peaks, dtype=np.float64) * HOP_MS

        deltas = []
        for b in beats:
            pos = b * HOP_MS
            if len(low_peaks_ms) == 0:
                break
            nearest = low_peaks_ms[np.argmin(np.abs(low_peaks_ms - pos))]
            if abs(nearest - pos) <= 100:
                deltas.append(pos - nearest)
        latency_low = float(np.median(deltas)) if deltas else 0.0

        downs = pick_peaks(down_logits)
        bar_index = 0
        if downs:
            indices = [int(round((d * HOP_MS - t0_ms) / period_ms)) % 4 for d in downs]
            bar_index = int(np.argmax(np.bincount(indices, minlength=4)))

        phase_ms = t0_ms + bar_index * period_ms
        bar_signed = fold(phase_ms - first_beat, 60000.0 / truth_bpm * 4)
        rows.append((song.get("name") or song["id"], truth_bpm, latency_low, bar_signed,
                     t0_ms, period_ms, len(beats)))
        done += 1

    def corr(a, b):
        ma, mb = statistics.fmean(a), statistics.fmean(b)
        num = sum((x - ma) * (y - mb) for x, y in zip(a, b))
        den = math.sqrt(sum((x - ma) ** 2 for x in a) * sum((y - mb) ** 2 for y in b))
        return num / den if den else 0.0

    residual = [r[3] for r in rows]
    low = [r[2] for r in rows]
    print("\n样本", len(rows))
    print("低频起音延迟 中位 %.0fms" % statistics.median(low))
    print("残差 中位 %.0fms" % statistics.median(residual))
    print("相关性 corr(残差, 低频延迟) = %.2f" % corr(residual, low))

    for shift in (-46,):
        hit = sum(1 for r in rows if abs(fold(r[3] + shift, 60000.0 / r[1] * 4)) <= 30)
        print("shift %+d → %d/%d (%.1f%%)" % (shift, hit, len(rows), 100 * hit / len(rows)))

    # 用低频延迟做每首校正（再叠加全局 shift）
    low_mean = statistics.fmean(low)
    for shift in (-46, -40, -52):
        hit = sum(1 for r in rows
                  if abs(fold(r[3] - (r[2] - low_mean) + shift, 60000.0 / r[1] * 4)) <= 30)
        print("低频校正 shift %+d → %d/%d (%.1f%%)" % (shift, hit, len(rows), 100 * hit / len(rows)))

    with open(os.path.join(ROOT, "training", "out", "onnx-lowcorr.tsv"), "w", encoding="utf-8") as f:
        f.write("name\ttruth_bpm\tlow_latency\tbar_signed\tt0\tperiod\tbeats\n")
        for row in rows:
            f.write("\t".join(str(v) for v in row) + "\n")


if __name__ == "__main__":
    main()
