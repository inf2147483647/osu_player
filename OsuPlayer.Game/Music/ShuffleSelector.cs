using System;
using System.Collections.Generic;

namespace OsuPlayer.Game.Music
{
    /// <summary>
    /// 随机播放的选曲状态机。四种随机挡位共用同一份「每首歌播过几次」的计数，区别只在挑选方式：
    /// 不重复用洗牌袋，真随机在整队列上独立均匀抽取，两种公平挡位按播放次数算权重。
    /// </summary>
    /// <remarks>
    /// 公平两挡的权重照搬 SecRandom 的公平抽取（<c>DrawEngine.CalculateDeficitWeights</c>）：
    /// 权重 = 天花板 − 已播次数，天花板 = 最小次数 + 领先上限；有人还是 0 次时领先上限为 1，
    /// 保证第一轮「每首各播一次」走完才开始出现重复，之后才放宽到领先 2 次。
    /// 均匀优先与随机优先的唯一差别在候选池：前者先把超过平均线的歌整首踢出池子（硬门槛），
    /// 后者保留整池、只把它们的权重清零，因此「还欠着的歌」再多也仍有机会被抽中。
    /// </remarks>
    public sealed class ShuffleSelector
    {
        /// <summary>与 SecRandom 一致：领先最小播放次数 2 次即权重归零，避免出现 3:0 这种分布。</summary>
        private const int max_lead_tiers = 2;

        /// <summary>均匀优先的硬门槛容差：最大与最小播放次数相差超过它时，门槛收紧到「最小 + 1」。</summary>
        private const int average_gap_threshold = 1;

        /// <summary>回退轨迹的上限：长队列连播几小时也不会把内存撑大。</summary>
        private const int trail_limit = 512;

        private readonly Random rng;

        /// <summary>每首在本轮会话里播过几次（下标与队列一一对应，队列被整体替换时重置）。</summary>
        private int[] counts = [];

        /// <summary>不重复模式里本轮还没播过的下标（已洗牌）；为空表示该开新一轮了。</summary>
        private readonly List<int> bag = [];

        /// <summary>本会话的播放轨迹，末位是当前曲目：随机模式下的「上一首」靠它回退。</summary>
        private readonly List<int> trail = [];

        /// <summary>已经选好、但还没真正开始播放的下标（预取与「下一首」共用同一个选择）。</summary>
        private int? pending;

        /// <summary>最近一次没能播起来的曲目：下一次选曲让开它，否则随机播放会卡在同一首播不了的歌上。</summary>
        private int failed = -1;

        public ShuffleSelector(Random? rng = null) => this.rng = rng ?? Random.Shared;

        /// <summary>队列被整体替换时调用（见 <c>MusicPlayer.PlayAtAsync</c>）：清空计数、洗牌袋与轨迹。</summary>
        public void Reset(int count)
        {
            counts = new int[Math.Max(0, count)];
            bag.Clear();
            trail.Clear();
            pending = null;
            failed = -1;
        }

        /// <summary>
        /// 某首歌没能播起来（地址解析失败、VIP 拦截、敏感词…）时调用：它的播放次数不会增加，
        /// 公平模式下一轮还会反复挑中它，所以下一次选曲先把它排除掉。
        /// </summary>
        public void NoteFailed(int index)
        {
            if (index < 0 || index >= counts.Length)
                return;

            failed = index;
            bag.Remove(index);
            pending = null;
        }

        /// <summary>丢弃已经选好但没播放的选择（切换随机挡位时调用）。</summary>
        public void ClearPending() => pending = null;

        /// <summary>
        /// 预测下一首的下标。选择结果会缓存到真正开始播放为止，所以「预取播放地址」与
        /// 「下一首」拿到的是同一首；返回 null 表示不归随机逻辑管（顺序播放或空队列）。
        /// </summary>
        public int? PeekNext(int count, int currentIndex, ShuffleMode mode)
        {
            if (count <= 0)
                return null;

            syncCount(count);

            if (count == 1)
                return 0;

            if (pending is int cached && cached >= 0 && cached < count)
                return cached;

            pending = mode switch
            {
                ShuffleMode.NoRepeat => pickNoRepeat(count, currentIndex),
                ShuffleMode.TrueRandom => pickTrueRandom(count, currentIndex),
                _ => pickFair(count, currentIndex, mode),
            };

            return pending;
        }

        /// <summary>随机模式下的「上一首」：按播放轨迹回退一首；没有轨迹时返回 null（交回顺序逻辑）。</summary>
        public int? Previous()
        {
            if (trail.Count < 2)
                return null;

            // 当前这首出栈，末位变成它的上一首；随后 NoteStarted 会看到末位相同而不会重复入栈。
            trail.RemoveAt(trail.Count - 1);
            pending = null;
            return trail[^1];
        }

        /// <summary>某首歌真正开始播放时调用：计数 +1、从洗牌袋里划掉、记入轨迹。</summary>
        public void NoteStarted(int index)
        {
            if (index < 0 || index >= counts.Length)
                return;

            counts[index]++;
            bag.Remove(index);
            pending = null;
            failed = -1;

            if (trail.Count == 0 || trail[^1] != index)
            {
                trail.Add(index);

                if (trail.Count > trail_limit)
                    trail.RemoveAt(0);
            }
        }

        /// <summary>队列长度变了说明换了一份列表：计数按新列表重来，否则下标会错位。</summary>
        private void syncCount(int count)
        {
            if (counts.Length != count)
                Reset(count);
        }

        /// <summary>洗牌袋：从本轮剩余的歌里挑一首，尽量不与刚播完的这首相邻。</summary>
        private int pickNoRepeat(int count, int currentIndex)
        {
            if (bag.Count == 0)
                refillBag(count, currentIndex);

            // 袋里只剩「刚播完的那首」甚至空袋（只有两首且另一首播不了）时，重播当前这首。
            if (bag.Count == 0)
                return currentIndex >= 0 && currentIndex < count ? currentIndex : 0;

            int fallback = -1;

            foreach (int candidate in bag)
            {
                if (candidate == currentIndex)
                {
                    fallback = candidate;
                    continue;
                }

                return candidate;
            }

            return fallback;
        }

        private void refillBag(int count, int currentIndex)
        {
            bag.Clear();

            // 刚播完的这首已经算「这一轮播过」，播不了的那首也让开，两者都不进新一轮的池子。
            for (int i = 0; i < count; i++)
            {
                if (i != currentIndex && i != failed)
                    bag.Add(i);
            }

            // Fisher-Yates：每个排列等概率，避免 Sort(随机键) 那种带偏差的「洗牌」。
            for (int i = bag.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (bag[i], bag[j]) = (bag[j], bag[i]);
            }
        }

        /// <summary>真随机：整队列独立均匀抽取，只排除刚播完的那一首与上一首播不了的。</summary>
        private int pickTrueRandom(int count, int currentIndex)
        {
            var blocked = new List<int>(2);

            if (currentIndex >= 0 && currentIndex < count)
                blocked.Add(currentIndex);

            if (failed >= 0 && failed < count && failed != currentIndex)
                blocked.Add(failed);

            // 队列太短时排除不过来了，退回「只排除刚播完那首」的兜底。
            if (blocked.Count >= count)
                blocked.Clear();

            int pick;

            do
            {
                pick = rng.Next(count);
            }
            while (blocked.Contains(pick));

            return pick;
        }

        private int pickFair(int count, int currentIndex, ShuffleMode mode)
        {
            var pool = new List<int>(count);

            for (int i = 0; i < count; i++)
                pool.Add(i);

            if (mode == ShuffleMode.FairUniformFirst)
                pool = narrowPool(pool);

            // 刚从这首歌切走：除非没别的可选，否则不马上重复。
            // 优先「候选池内、既不是当前这首也不是播不了的那首」，其次整队列内让开这两者，
            // 再次只让开当前这首，最后才允许重复当前这首 —— 三层兜底保证总有候选。
            var eligible = pool.FindAll(index => index != currentIndex && index != failed);

            if (eligible.Count == 0)
            {
                for (int i = 0; i < count; i++)
                {
                    if (i != currentIndex && i != failed)
                        eligible.Add(i);
                }
            }

            if (eligible.Count == 0)
                eligible = pool.FindAll(index => index != currentIndex);

            if (eligible.Count == 0)
                eligible = pool;

            int minCount = int.MaxValue;

            foreach (int index in eligible)
                minCount = Math.Min(minCount, counts[index]);

            // 有人还是 0 次时领先上限只有 1：第一轮必须人人播过一次，才轮到有人播第二次。
            int ceiling = minCount + (minCount == 0 ? 1 : max_lead_tiers);

            var weights = new double[eligible.Count];
            double total = 0;

            for (int i = 0; i < eligible.Count; i++)
            {
                weights[i] = Math.Max(ceiling - counts[eligible[i]], 0);
                total += weights[i];
            }

            if (total <= 0)
                return eligible[rng.Next(eligible.Count)];

            double roll = rng.NextDouble() * total;

            for (int i = 0; i < eligible.Count; i++)
            {
                roll -= weights[i];

                if (roll < 0)
                    return eligible[i];
            }

            return eligible[^1];
        }

        /// <summary>
        /// 均匀优先的硬门槛（对应 SecRandom 的 <c>ApplyAverageGapProtection</c>）：只留播放次数不超过
        /// 平均线的歌；一旦有人明显落后（极差大于容差），门槛进一步收紧到「最小 + 容差」，
        /// 让落后者先追上来。
        /// </summary>
        private List<int> narrowPool(List<int> pool)
        {
            double sum = 0;
            int min = int.MaxValue;
            int max = int.MinValue;

            foreach (int index in pool)
            {
                sum += counts[index];
                min = Math.Min(min, counts[index]);
                max = Math.Max(max, counts[index]);
            }

            double maxEligible = sum / pool.Count;

            if (max - min > average_gap_threshold)
                maxEligible = Math.Min(maxEligible, min + average_gap_threshold);

            var narrowed = pool.FindAll(index => counts[index] <= maxEligible);

            // 全部被门槛挡住时退回「播得最少的那一组」，保证永远有候选。
            return narrowed.Count > 0 ? narrowed : pool.FindAll(index => counts[index] == min);
        }
    }
}
