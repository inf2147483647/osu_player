namespace OsuPlayer.Game.Music
{
    public enum RepeatMode
    {
        /// <summary>Play through the queue once.</summary>
        None,

        /// <summary>Repeat the whole queue.</summary>
        All,

        /// <summary>Repeat the current song.</summary>
        One,

        /// <summary>
        /// 随机播放：下一首由 <c>ShuffleSelector</c> 按设置页选定的挡位挑选
        /// （不重复 / 真随机 / 公平·随机优先 / 公平·均匀优先）。
        /// </summary>
        Shuffle
    }
}
