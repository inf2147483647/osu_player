"""验证「全局拍网格拟合 + 重拍索引圆中位」的相位估计（Python 侧，40 首子集）。

只用前 --seconds 秒，先给出方向性结论，再回灌 C#。
"""
import argparse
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
sys.path.insert(0, ROOT)
MANIFEST = os.path.join(ROOT, "training", "dataset", "manifest.json")
MODEL = os.path.join(os.environ["APPDATA"], "OsuPlayer", "models", "beat-this", "beat_this.onnx")

CHUNK = 1500
BORDER = 6
FPS = 50.0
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
            peaks.append(i)
    merged = []
    for peak in peaks:
        if merged and peak - merged[-1] <= 1:
            merged[-1] = (merged[-1] + peak) / 2
        else:
            merged.append(peak)
    return merged


def refine(logits, peak):
    """抛物线插值到亚帧。"""
    i = int(round(peak))
    if i <= 0 or i >= len(logits) - 1:
        return float(peak)
    a, b, c = logits[i - 1], logits[i], logits[i + 1]
    denom = a - 2 * b + c
    if abs(denom) < 1e-9:
        return float(peak)
    delta = 0.5 * (a - c) / denom
    delta = max(-0.5, min(0.5, delta))
    return i + delta


def logits_for(session, log_mel):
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
        window[0, 0:hi - lo] = log_mel[lo:hi]
        b, d = session.run(None, {"spect": np.ascontiguousarray(window)})
        for k in range(BORDER, CHUNK - BORDER):
            destination = start + k
            if 0 <= destination < frames:
                beat[destination] = b[0, k]
                down[destination] = d[0, k]
    return beat, down


def fit_grid(beats):
    """最小二乘拟合 t_k = t0 + k*p，返回 (t0_ms, p_ms)。"""
    times = np.array(beats, dtype=np.float64)
    p0 = float(np.median(np.diff(times)))
    if p0 <= 0:
        return None
    k = np.round((times - times[0]) / p0)
    # 去掉重复 k 造成的病态：用唯一 k 的第一次出现
    _, unique = np.unique(k, return_index=True)
    unique.sort()
    k = k[unique]
    t = times[unique]
    if len(k) < 8:
        return None
    A = np.vstack([np.ones_like(k), k]).T
    (t0, p), *_ = np.linalg.lstsq(A, t, rcond=None)

    # 二次拟合：丢掉偏离网格超过 20% 拍长的峰（切分/错拍），再拟合一次
    residual = t - (t0 + k * p)
    keep = np.abs(residual) < 0.2 * p
    if keep.sum() >= 8:
        k, t = k[keep], t[keep]
        A = np.vstack([np.ones_like(k), k]).T
        (t0, p), *_ = np.linalg.lstsq(A, t, rcond=None)

    return float(t0) * HOP_MS, float(p) * HOP_MS


def circular_median(values, period):
    if not len(values):
        return None
    folded = np.array([v % period for v in values])
    grid = np.arange(0, period, 0.25)
    best, best_score = 0.0, -1e18
    for candidate in grid:
        score = float(np.cos(2 * math.pi * (folded - candidate) / period).sum())
        if score > best_score:
            best_score, best = score, float(candidate)
    return best


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--seconds", type=float, default=90.0)
    parser.add_argument("--limit", type=int, default=40)
    parser.add_argument("--snap", action="store_true", help="把模型拍点吸附到 onset 包络局部峰")
    parser.add_argument("--lag", action="store_true", help="用最近 onset 峰的中位延迟校正拍点滞后")
    parser.add_argument("--anchor", action="store_true",
                        help="在真值 first_beat 附近取最近的拍点作为相位（按真值的锚点比较）")
    parser.add_argument("--refine-onset", action="store_true",
                        help="在 ONNX 相位 ±60ms 内按 onset 包络得分重选相位")
    parser.add_argument("--xcorr", action="store_true", help="用 beat 激活与 onset 包络互相关估计每首的滞后")
    parser.add_argument("--phase", choices=["beat", "down", "both", "act", "downmed", "firstdown", "downact"], default="beat",
                        help="相位来源：拍网格 / 重拍网格 / 两者平均 / 激活匹配滤波 / 重拍圆中位 / 首个重拍 / 重拍激活滤波")
    parser.add_argument("--out", default=os.path.join(ROOT, "training", "out", "onnx-grid.tsv"))
    args = parser.parse_args()

    so = ort.SessionOptions()
    so.intra_op_num_threads = 6
    so.inter_op_num_threads = 1
    session = ort.InferenceSession(MODEL, so, providers=["CPUExecutionProvider"])
    mel_transform = MelSpectrogram(sample_rate=22050, n_fft=1024, hop_length=441, n_mels=128,
                                   f_min=30, f_max=11000, power=1.0, normalized="frame_length")

    songs = json.load(open(MANIFEST, encoding="utf-8"))["songs"]
    rows = []
    done = 0

    for index, song in enumerate(songs, 1):
        if done >= args.limit:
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
            wave, _ = librosa.load(path, sr=22050, mono=True, duration=args.seconds)
            mel = mel_transform(torch.tensor(wave, dtype=torch.float32))
            log_mel = torch.log1p(1000 * mel).T.numpy().astype(np.float32)
            beat, down = logits_for(session, log_mel)
        except Exception as error:  # noqa: BLE001
            print("  error", repr(error), flush=True)
            continue

        beats = [refine(beat, p) for p in pick_peaks(beat)]
        downs = [refine(down, p) for p in pick_peaks(down)]
        if len(beats) < 8:
            print("  skip beats", len(beats))
            continue

        if args.snap:
            env = librosa.onset.onset_strength(y=wave, sr=22050, hop_length=441, n_fft=1024)
            peaks = librosa.onset.onset_detect(onset_envelope=env, sr=22050, hop_length=441,
                                               backtrack=True, units="frames")
            peaks = np.asarray(peaks, dtype=np.float64)
            snapped = []
            jumped = 0
            for b in beats:
                if len(peaks) == 0:
                    snapped.append(b)
                    continue
                nearest = peaks[np.argmin(np.abs(peaks - b))]
                if abs(nearest - b) <= 3:
                    snapped.append(float(nearest))
                    jumped += 1
                else:
                    snapped.append(b)
            beats = snapped
            print(f"  snap {jumped}/{len(beats)}")

        grid = fit_grid(beats)
        if grid is None:
            print("  skip grid")
            continue
        t0_ms, period_ms = grid

        if args.lag:
            env = librosa.onset.onset_strength(y=wave, sr=22050, hop_length=441, n_fft=1024)
            peaks = librosa.onset.onset_detect(onset_envelope=env, sr=22050, hop_length=441,
                                               backtrack=False, units="frames")
            peaks_ms = np.asarray(peaks, dtype=np.float64) * HOP_MS
            deltas = []
            for b in beats:
                pos = b * HOP_MS
                if len(peaks_ms) == 0:
                    break
                nearest = peaks_ms[np.argmin(np.abs(peaks_ms - pos))]
                delta = pos - nearest
                if abs(delta) <= 120:
                    deltas.append(delta)
            if deltas:
                lag_ms = float(np.median(deltas))
                t0_ms -= lag_ms
                print(f"  lag {lag_ms:+.0f}ms (n={len(deltas)})")

        if args.xcorr:
            env = librosa.onset.onset_strength(y=wave, sr=22050, hop_length=441, n_fft=1024)
            m = min(len(env), len(beat))
            a = np.maximum(beat[:m], 0).astype(np.float64)
            b = env[:m].astype(np.float64)
            a -= a.mean()
            b -= b.mean()
            lags = range(-10, 11)
            scores = [float(np.dot(a[max(0, l):m + min(0, l)], b[max(0, -l):m - max(0, l)])) for l in lags]
            lag_frames = list(lags)[int(np.argmax(scores))]
            t0_ms -= lag_frames * HOP_MS
            print(f"  xcorr lag {lag_frames:+d}帧 ({lag_frames * HOP_MS:+.0f}ms)")

        # 重拍索引（mod 4）圆中位：k = round((down - t0)/p)
        bar_index = 0
        if downs:
            indices = [int(round((d * HOP_MS - t0_ms) / period_ms)) % 4 for d in downs]
            counts = np.bincount(indices, minlength=4)
            bar_index = int(np.argmax(counts))

        phase_ms = t0_ms + bar_index * period_ms

        # 诊断：拍点相对自身网格的抖动（模型内部一致性），与「相对真值」的相位误差对比
        beat_arr = np.array(beats, dtype=np.float64) * HOP_MS
        idx = np.round((beat_arr - t0_ms) / period_ms)
        internal = beat_arr - (t0_ms + idx * period_ms)
        print(f"  内部抖动 rms {np.sqrt((internal**2).mean()):.1f}ms "
              f"mad {np.abs(internal - np.median(internal)).mean():.1f}ms")

        if args.phase == "downact":
            bar_frames = period_ms * 4 / HOP_MS
            act = np.maximum(down, 0).astype(np.float64)
            best_phi, best_score = 0.0, -1e18
            for phi in np.arange(0, bar_frames, 0.1):
                pos = phi + np.arange(0, len(act), bar_frames) * bar_frames
                pos = pos[pos < len(act)]
                lo = np.floor(pos).astype(int)
                hi = np.minimum(lo + 1, len(act) - 1)
                frac = pos - lo
                score = (act[lo] * (1 - frac) + act[hi] * frac).sum()
                if score > best_score:
                    best_score, best_phi = score, phi
            phase_ms = (best_phi % bar_frames) * HOP_MS
            print(f"  downact {phase_ms:.1f}ms")

        if args.phase == "firstdown" and downs:
            first = downs[0]
            nearest = beats[int(np.argmin(np.abs(np.array(beats) - first)))]
            phase_ms = nearest * HOP_MS
            print(f"  firstdown {first * HOP_MS:.0f} → beat {phase_ms:.0f}ms")

        if args.phase == "downmed" and len(downs) >= 4:
            truth_bar = 60000.0 / truth_bpm * 4
            dphase = circular_median([d * HOP_MS for d in downs], truth_bar)
            phase_ms = dphase
            print(f"  downmed {dphase:.0f}ms")

        if args.phase == "act":
            period_frames = period_ms / HOP_MS
            act = np.maximum(beat, 0).astype(np.float64)
            idx = np.arange(len(act), dtype=np.float64)
            best_phi, best_score = 0.0, -1e18
            for phi in np.arange(0, period_frames, 0.1):
                pos = phi + np.arange(0, len(act), period_frames) * period_frames
                pos = pos[pos < len(act)]
                lo = np.floor(pos).astype(int)
                hi = np.minimum(lo + 1, len(act) - 1)
                frac = pos - lo
                values = act[lo] * (1 - frac) + act[hi] * frac
                score = values.sum()
                if score > best_score:
                    best_score, best_phi = score, phi
            phase_ms = (best_phi % period_frames) * HOP_MS + bar_index * period_ms
            print(f"  act phase {phase_ms:.1f}ms")

        if args.phase in ("down", "both") and len(downs) >= 6:
            down_grid = fit_grid(downs)
            if down_grid is not None:
                down_t0, down_period = down_grid
                print(f"  down grid t0 {down_t0:.0f}ms bar {down_period:.1f}ms "
                      f"(4p={4 * period_ms:.1f}) standoff {down_period / period_ms:.2f}")
                if args.phase == "down":
                    phase_ms = down_t0
                else:
                    # 圆平均：把两个候选按小节长度做向量平均
                    L = 60000.0 / truth_bpm * 4
                    a = 2 * math.pi * phase_ms / L
                    b = 2 * math.pi * down_t0 / L
                    sx, sy = math.cos(a) + math.cos(b), math.sin(a) + math.sin(b)
                    phase_ms = math.atan2(sy, sx) / (2 * math.pi) * L

        if args.refine_onset:
            env = librosa.onset.onset_strength(y=wave, sr=22050, hop_length=441, n_fft=1024)
            env = np.maximum(np.diff(env, prepend=env[0]), 0)
            best_shift, best_score = 0.0, -1e18
            center = phase_ms / HOP_MS
            for delta in np.arange(-3.0, 3.01, 0.1):
                pos = center + delta + np.arange(0, len(env), period_ms / HOP_MS) * (period_ms / HOP_MS)
                pos = pos[pos < len(env) - 1]
                lo = np.floor(pos).astype(int)
                frac = pos - lo
                score = (env[lo] * (1 - frac) + env[lo + 1] * frac).sum()
                if score > best_score:
                    best_score, best_shift = score, delta
            phase_ms += best_shift * HOP_MS
            print(f"  onset refine {best_shift:+.1f}帧 ({best_shift * HOP_MS:+.0f}ms)")

        truth_beat = 60000.0 / truth_bpm
        if args.anchor:
            # 用真值首拍附近的模型重拍做锚点（用户就是在那一点对齐网格的）
            candidates = downs if (args.phase in ("down", "downmed", "firstdown", "downact") and downs) else beats
            arr = np.array(candidates, dtype=np.float64) * HOP_MS
            if len(arr):
                nearest = arr[np.argmin(np.abs(arr - first_beat))]
                phase_ms = float(nearest)
        bar_signed = fold(phase_ms - first_beat, truth_beat * 4)
        beat_signed = fold(t0_ms - first_beat, truth_beat)

        rows.append((song.get("name") or song["id"], truth_bpm, 60000.0 / period_ms,
                     bar_index, beat_signed, bar_signed, len(beats), len(downs)))
        print(f"  t0 {t0_ms:.0f}ms p {period_ms:.2f}ms bpm {60000.0/period_ms:.2f}/{truth_bpm:.2f} "
              f"bar#{bar_index} beat {beat_signed:+.0f} bar {bar_signed:+.0f}", flush=True)
        done += 1

    with open(args.out, "w", encoding="utf-8") as f:
        f.write("name\ttruth_bpm\tbpm\tbar_index\tbeat_signed\tbar_signed\tbeats\tdowns\n")
        for row in rows:
            f.write("\t".join(str(v) for v in row) + "\n")

    n = len(rows)
    print(f"\n样本 {n}")
    if n == 0:
        return 0

    for tol in (30, 40, 60):
        b = sum(1 for r in rows if abs(r[4]) <= tol)
        br = sum(1 for r in rows if abs(r[5]) <= tol)
        print(f"  ±{tol}ms: 首拍 {b}/{n} ({b/n*100:.1f}%)  小节 {br}/{n} ({br/n*100:.1f}%)")

    best = None
    for shift in range(-120, 21, 2):
        br = sum(1 for r in rows if abs(fold(r[5] + shift, 60000.0 / r[1] * 4)) <= 30)
        if best is None or br > best[1]:
            best = (shift, br)
    print(f"最佳 shift {best[0]:+d}ms → 小节 {best[1]}/{n} ({best[1]/n*100:.1f}%)")
    print("小节偏差中位 %.0f" % statistics.median(r[5] for r in rows))
    return 0


if __name__ == "__main__":
    sys.exit(main())
