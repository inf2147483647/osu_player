"""训练下拍（小节第一拍）分类器。

输入：`--dump-beat-train` 导出的逐拍特征 CSV（每张谱面两个文件：真值网格 + 半拍偏移负样本）。
输出：`weights.bin`（'DBM1' 头 + inDim/hidDim + W1/b1/W2/b2/mu/sd，裸 float32），
与 C# 的 DownbeatModel 读取格式一致。

模型是 (上下文拍数×20) → hid → 2 的单隐层网络；第二列输出 = sigmoid(o1)，第一列恒为 0
（C# 只取 o1 的 sigmoid），等价于多拍上下文 → hid → 1 的二分类 MLP。

用法：
    py -3.14 tools/downbeat/train_downbeat.py --features training/out/beatfeat --out training/out/downbeat
"""

import argparse
import glob
import os
import struct

import numpy as np

BEATS_PER_BAR = 4
BASE_DIM = 20


def load_map(path):
    t0 = beatlen = None
    anchor = -1
    rows = []

    for line in open(path, encoding='utf-8'):
        if line.startswith('# t0='):
            t0 = float(line.split('=', 1)[1])
        elif line.startswith('# beatlen='):
            beatlen = float(line.split('=', 1)[1])
        elif line.startswith('# anchor='):
            anchor = int(line.split('=', 1)[1])
        elif line.startswith('#') or line.startswith('time_ms') or not line.strip():
            continue
        else:
            cells = line.rstrip('\n').split(',')
            rows.append((float(cells[0]), [float(x) for x in cells[1:1 + BASE_DIM]]))

    return t0, beatlen, anchor, rows


def build_dataset(feature_dir, context_beats):
    """每个样本 = 以当前拍为中心、共 context_beats 拍的 20 维特征拼接（越界按边缘复制）。"""
    samples, labels, groups, offsets = [], [], [], []

    for path in sorted(glob.glob(os.path.join(feature_dir, '*.csv'))):
        if path.endswith('.half.csv'):
            continue

        t0, beatlen, anchor, rows = load_map(path)

        if t0 is None or not beatlen or len(rows) < context_beats:
            continue

        name = os.path.basename(path)
        seq = [feat for _, feat in rows]
        keys = [int(round((time_ms - t0) / beatlen)) for time_ms, _ in rows]
        half = context_beats // 2

        for i, k in enumerate(keys):
            vec = []
            for j in range(context_beats):
                src = min(max(i - half + j, 0), len(seq) - 1)
                vec.extend(seq[src])

            samples.append(vec)
            labels.append(int(k % BEATS_PER_BAR == 0))
            groups.append(name)
            offsets.append(k % BEATS_PER_BAR)

    return (np.asarray(samples, dtype=np.float32), np.asarray(labels, dtype=np.float32),
            np.asarray(groups), np.asarray(offsets, dtype=np.int64))


class Mlp:
    def __init__(self, in_dim, hid_dim, rng):
        self.hid = hid_dim
        self.w1 = (rng.standard_normal((in_dim, hid_dim)) * np.sqrt(2.0 / in_dim)).astype(np.float32)
        self.b1 = np.zeros(hid_dim, dtype=np.float32)
        self.w2 = (rng.standard_normal((hid_dim, 1)) * np.sqrt(2.0 / hid_dim)).astype(np.float32)
        self.b2 = np.zeros(1, dtype=np.float32)
        self.params = [self.w1, self.b1, self.w2, self.b2]
        self.mom = [np.zeros_like(p) for p in self.params]
        self.vel = [np.zeros_like(p) for p in self.params]

    def forward(self, x):
        h = np.maximum(x @ self.w1 + self.b1, 0)
        logit = (h @ self.w2 + self.b2).ravel()
        return h, logit

    def predict(self, x):
        _, logit = self.forward(x)
        return 1.0 / (1.0 + np.exp(-np.clip(logit, -30, 30)))

    def step(self, grads, lr, t):
        beta1, beta2, eps = 0.9, 0.999, 1e-8
        for p, g, m, v in zip(self.params, grads, self.mom, self.vel):
            m *= beta1
            m += (1 - beta1) * g
            v *= beta2
            v += (1 - beta2) * g * g
            m_hat = m / (1 - beta1 ** t)
            v_hat = v / (1 - beta2 ** t)
            p -= lr * m_hat / (np.sqrt(v_hat) + eps)


def train(x, y, w, hid, epochs, lr, seed):
    rng = np.random.default_rng(seed)
    net = Mlp(x.shape[1], hid, rng)
    order = np.arange(len(x))
    batch = 512

    for epoch in range(epochs):
        rng.shuffle(order)
        step = 0

        for start in range(0, len(order), batch):
            idx = order[start:start + batch]
            xb, yb, wb = x[idx], y[idx], w[idx]
            h, logit = net.forward(xb)
            p = 1.0 / (1.0 + np.exp(-np.clip(logit, -30, 30)))
            g_logit = ((p - yb) * wb) / len(idx)
            g_w2 = (h.T @ g_logit[:, None]).astype(np.float32)
            g_b2 = np.sum(g_logit).astype(np.float32)[None]
            g_h = (g_logit[:, None] @ net.w2.T) * (h > 0)
            g_w1 = (xb.T @ g_h).astype(np.float32) + 1e-4 * net.w1
            g_b1 = np.sum(g_h, axis=0).astype(np.float32)
            step += 1
            net.step([g_w1, g_b1, g_w2, g_b2], lr, epoch * 10000 + step)

    return net


def offset_accuracy(prob, offsets, groups):
    """每张谱面：四个拍位各自平均概率，argmax 与 truth 的 0 号位比较。"""
    by_map = {}
    for p, o, g in zip(prob, offsets, groups):
        by_map.setdefault(g, np.zeros(BEATS_PER_BAR))[o] += p
        by_map[g]  # noqa

    correct = 0
    for g, scores in by_map.items():
        correct += int(np.argmax(scores) == 0)

    return correct, len(by_map)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--features', required=True)
    parser.add_argument('--out', required=True)
    parser.add_argument('--context', type=int, default=17, help='上下文拍数（奇数），输入维度 = 上下文 × 20')
    parser.add_argument('--hid', type=int, default=64)
    parser.add_argument('--epochs', type=int, default=30)
    parser.add_argument('--lr', type=float, default=2e-3)
    parser.add_argument('--folds', type=int, default=3)
    args = parser.parse_args()

    x, y, groups, offsets = build_dataset(args.features, args.context)
    print(f'样本 {len(x)}（正样本 {int(y.sum())}），谱面 {len(set(groups))}，维度 {x.shape[1]}')

    maps = np.array(sorted(set(groups)))
    rng = np.random.default_rng(0)
    rng.shuffle(maps)
    folds = np.array_split(maps, args.folds)

    total_correct = 0
    total_maps = 0

    for i, holdout in enumerate(folds):
        test_mask = np.isin(groups, holdout)
        train_mask = ~test_mask

        mu = x[train_mask].mean(axis=0)
        sd = np.maximum(x[train_mask].std(axis=0), 1e-6)
        xn = (x[train_mask] - mu) / sd
        xt = (x[test_mask] - mu) / sd

        pos = max(1, int(y[train_mask].sum()))
        neg = max(1, int((1 - y[train_mask]).sum()))
        w = np.where(y[train_mask] > 0.5, 0.5 / pos, 0.5 / neg).astype(np.float32)

        net = train(xn, y[train_mask], w, args.hid, args.epochs, args.lr, seed=i)
        prob = net.predict(xt)
        correct, count = offset_accuracy(prob, offsets[test_mask], groups[test_mask])
        total_correct += correct
        total_maps += count
        print(f'fold {i}: {correct}/{count} = {correct / count:.1%}')

    print(f'CV 合计 {total_correct}/{total_maps} = {total_correct / total_maps:.1%}')

    mu = x.mean(axis=0)
    sd = np.maximum(x.std(axis=0), 1e-6)
    xn = (x - mu) / sd
    pos = max(1, int(y.sum()))
    neg = max(1, int((1 - y).sum()))
    w = np.where(y > 0.5, 0.5 / pos, 0.5 / neg).astype(np.float32)
    net = train(xn, y, w, args.hid, args.epochs, args.lr, seed=99)

    os.makedirs(args.out, exist_ok=True)
    path = os.path.join(args.out, 'weights.bin')
    payload = [net.w1.T.copy(), net.b1.copy(), np.concatenate([np.zeros_like(net.w2), net.w2], axis=1),
               np.array([0.0, float(net.b2[0])], dtype=np.float32), mu.astype(np.float32), sd.astype(np.float32)]

    with open(path, 'wb') as f:
        f.write(b'DBM1')
        f.write(struct.pack('<ii', x.shape[1], args.hid))
        for array in payload:
            f.write(array.astype(np.float32).tobytes())

    print(f'已写出 {path}（{os.path.getsize(path)} 字节）')


if __name__ == '__main__':
    main()
