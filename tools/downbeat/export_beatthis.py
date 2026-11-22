#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""把预训练 beat_this 导出为 ONNX（波形 → 每帧 beat/downbeat logits）。

输入：float32 [1, 661500]（22050Hz 的 30 秒）
输出：beat [1, 1500]、downbeat [1, 1500]（50fps logits）

模型内部已含 log-mel 前端，C# 侧只需要按 30 秒切块 + 拼帧。
"""

from __future__ import annotations

import argparse
import os
import sys

import torch

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
DEFAULT_OUT = os.path.join(ROOT, "OsuPlayer.Desktop", "models", "beatthis", "beatthis.onnx")


class Wave2Logits(torch.nn.Module):
    def __init__(self, spect: torch.nn.Module, model: torch.nn.Module):
        super().__init__()
        self.spect = spect
        self.model = model

    def forward(self, wav: torch.Tensor):
        spect = self.spect(wav.squeeze(0)).unsqueeze(0)  # [1, T, 128]
        out = self.model(spect)
        return out["beat"], out["downbeat"]


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--out", default=DEFAULT_OUT)
    parser.add_argument("--seconds", type=float, default=30.0)
    parser.add_argument("--opset", type=int, default=17)
    args = parser.parse_args()

    from beat_this.inference import load_model
    from beat_this.preprocessing import LogMelSpect

    model = load_model("final0", "cpu").eval()
    spect = LogMelSpect(device="cpu").eval()
    wrapper = Wave2Logits(spect, model).eval()

    samples = int(round(22050 * args.seconds))
    dummy = torch.zeros(1, samples)
    os.makedirs(os.path.dirname(args.out), exist_ok=True)

    torch.onnx.export(
        wrapper,
        dummy,
        args.out,
        opset_version=args.opset,
        input_names=["wav"],
        output_names=["beat", "downbeat"],
        dynamo=False,
    )

    print(f"写出 {args.out}（{os.path.getsize(args.out) / 1024 / 1024:.1f}MB）")
    return 0


if __name__ == "__main__":
    sys.exit(main())
