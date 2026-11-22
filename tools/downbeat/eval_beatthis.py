#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""用预训练 beat_this 模型跑用户样本，评估「拍相位 / 小节相位」能达到什么水平。

输出 training/out/beatthis.tsv：
  name truth_bpm bpm beats downbeats beat_ok bar_ok beat_err bar_err latency
其中 beat_err/bar_err 是「最近拍/最近小节线」相对真值网格的偏差（按真值拍长折叠），
latency 是全部拍点相对真值网格的中位偏移（用来判断是否需要统一延迟校准）。
"""

from __future__ import annotations

import json
import os
import statistics
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
MANIFEST = os.path.join(ROOT, "training", "dataset", "manifest.json")
OUT = os.path.join(ROOT, "training", "out", "beatthis.tsv")


def fold(value: float, length: float) -> float:
    folded = value % length

    if folded > length / 2:
        folded -= length
    elif folded < -length / 2:
        folded += length

    return folded


def best_error(times: list[float], first_beat: float, length: float) -> float:
    if not times:
        return 9999.0

    return min(abs(fold(time * 1000.0 - first_beat, length)) for time in times)


def main() -> int:
    from beat_this.inference import File2Beats

    with open(MANIFEST, "r", encoding="utf-8") as f:
        songs = json.load(f)["songs"]

    model = File2Beats(checkpoint_path="final0", device="cpu", dbn=False)
    rows = []
    total = 0

    for song in songs:
        path = (song.get("audio") or {}).get("path")

        if not path or not os.path.exists(path):
            continue

        truth = float(song.get("bpm") or 0)
        first_beat = float(song.get("first_beat_ms") or 0)

        if truth <= 0:
            continue

        total += 1
        print(f"[{total}] {song.get('name')}", flush=True)

        try:
            beats, downbeats = model(path)
        except Exception as error:  # noqa: BLE001
            print("  error", error, flush=True)
            continue

        beats = [float(b) for b in beats]
        downbeats = [float(d) for d in downbeats]

        if len(beats) < 8:
            continue

        intervals = [b - a for a, b in zip(beats, beats[1:]) if b > a]
        bpm = 60.0 / statistics.median(intervals)
        beat_length = 60000.0 / truth
        bar_length = beat_length * 4

        beat_err = best_error(beats, first_beat, beat_length)
        bar_err = best_error(downbeats, first_beat, bar_length)
        latency = statistics.median(
            fold(time * 1000.0 - first_beat, beat_length) for time in beats)

        rows.append((song.get("name") or song["id"], truth, bpm, len(beats), len(downbeats),
                     beat_err, bar_err, latency, len(beats) / (beats[-1] / 60.0)))
        print(f"  bpm {bpm:.2f} beatErr {beat_err:.0f} barErr {bar_err:.0f} lat {latency:.0f}", flush=True)

    os.makedirs(os.path.dirname(OUT), exist_ok=True)

    with open(OUT, "w", encoding="utf-8") as f:
        f.write("name\ttruth_bpm\tbpm\tbeats\tdownbeats\tbeat_err\tbar_err\tlatency\tbps\n")

        for row in rows:
            f.write("\t".join(str(value) for value in row) + "\n")

    print(f"写出 {OUT}（{len(rows)} 首）")
    return 0


if __name__ == "__main__":
    sys.exit(main())
