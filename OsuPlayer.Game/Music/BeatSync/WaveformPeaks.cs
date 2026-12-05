namespace OsuPlayer.Game.Music.BeatSync
{
    /// <summary>
    /// 整曲波形包络（每 <see cref="PointsPerSecond"/> 毫秒一个峰值，取值 0..1），
    /// 供 timing 编辑器的顶部频谱条与节拍器右侧的逐拍波形绘制。
    ///
    /// 与 osu! 编辑器的 waveform 同一用途，但只保留振幅（不保留低/中/高频三段能量），
    /// 因此可以随音频下载顺手生成，不需要额外的 BASS <c>Waveform</c> 对象与它的后台重采样。
    /// </summary>
    public sealed class WaveformPeaks
    {
        /// <summary>采样密度：5ms 一个点，足够 1px 级别的绘制，也不会让内存膨胀。</summary>
        public const int PointsPerSecond = 200;

        public readonly float[] Amplitudes;

        public WaveformPeaks(float[] amplitudes) => Amplitudes = amplitudes;

        public double DurationMs => Amplitudes.Length * 1000.0 / PointsPerSecond;

        /// <summary>取 [startMs, endMs) 区间内的最大峰值；越界部分忽略。</summary>
        public float PeakBetween(double startMs, double endMs)
        {
            int from = (int)Math.Floor(startMs * PointsPerSecond / 1000.0);
            int to = (int)Math.Ceiling(endMs * PointsPerSecond / 1000.0);

            from = Math.Clamp(from, 0, Amplitudes.Length);
            to = Math.Clamp(to, 0, Amplitudes.Length);

            if (to <= from)
            {
                // 区间比一个采样点还窄（极度放大时）：就近取一个点。
                return from < Amplitudes.Length ? Amplitudes[from] : 0;
            }

            float peak = 0;

            for (int i = from; i < to; i++)
            {
                if (Amplitudes[i] > peak)
                    peak = Amplitudes[i];
            }

            return peak;
        }
    }
}
