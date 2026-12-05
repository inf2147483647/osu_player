using System.Globalization;

namespace OsuPlayer.Game.Music
{
    /// <summary>本地音乐列表可选的自定义排序字段。</summary>
    public enum LocalSortField
    {
        /// <summary>磁盘上的文件名。</summary>
        FileName,

        /// <summary>歌名（元数据 / 谱面 Title）。</summary>
        Title,

        /// <summary>歌手名。</summary>
        Artist,

        /// <summary>文件修改时间。</summary>
        Modified,

        /// <summary>文件创建时间。</summary>
        Created,

        /// <summary>文件大小。</summary>
        Size,

        /// <summary>文件类型（扩展名）。</summary>
        Extension,
    }

    /// <summary>
    /// 本地音乐列表的排序方式：字段 + 方向。歌名 / 歌手 / 文件名本身就是条目的可见内容，
    /// 其余字段排序时行尾会附加对应的信息（大小、扩展名、日期），让排序依据一眼可见。
    /// </summary>
    public readonly record struct LocalSortMode(LocalSortField Field, bool Descending)
    {
        /// <summary>字段的中文名，排序选择器与提示文案共用。</summary>
        public string FieldLabel => Field switch
        {
            LocalSortField.FileName => "文件名",
            LocalSortField.Title => "歌名",
            LocalSortField.Artist => "歌手",
            LocalSortField.Modified => "修改时间",
            LocalSortField.Created => "创建时间",
            LocalSortField.Size => "文件大小",
            _ => "文件类型",
        };

        public string DirectionLabel => Descending ? "倒序" : "正序";

        /// <summary>行尾要附加的信息；歌名 / 歌手不需要（条目上已经显示），文件名为空时也不显示。</summary>
        public string ExtraText(SongInfo song, LocalFileFacts facts) => Field switch
        {
            LocalSortField.FileName => facts.FileName,
            LocalSortField.Size => facts.SizeText,
            LocalSortField.Extension => facts.Extension,
            LocalSortField.Created => facts.CreatedText,
            LocalSortField.Modified => facts.ModifiedText,
            _ => string.Empty,
        };

        /// <summary>按当前字段与方向排序；同一键值的曲目再按歌名稳定排列。</summary>
        public IReadOnlyList<SongInfo> Apply(IEnumerable<SongInfo> songs, Func<SongInfo, LocalFileFacts> factsFor)
        {
            IOrderedEnumerable<SongInfo> ordered = Field switch
            {
                LocalSortField.FileName => orderBy(songs, song => factsFor(song).FileName, StringComparer.CurrentCultureIgnoreCase),
                LocalSortField.Title => orderBy(songs, song => song.Name, StringComparer.CurrentCultureIgnoreCase),
                LocalSortField.Artist => orderBy(songs, song => song.Artist, StringComparer.CurrentCultureIgnoreCase),
                LocalSortField.Extension => orderBy(songs, song => factsFor(song).Extension, StringComparer.CurrentCultureIgnoreCase),
                LocalSortField.Size => orderBy(songs, song => factsFor(song).SizeBytes, Comparer<long>.Default),
                LocalSortField.Created => orderBy(songs, song => factsFor(song).CreatedOrMin, Comparer<DateTime>.Default),
                _ => orderBy(songs, song => factsFor(song).ModifiedOrMin, Comparer<DateTime>.Default),
            };

            return ordered.ThenBy(song => song.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        private IOrderedEnumerable<SongInfo> orderBy<TKey>(IEnumerable<SongInfo> songs, Func<SongInfo, TKey> key, IComparer<TKey> comparer)
            => Descending ? songs.OrderByDescending(key, comparer) : songs.OrderBy(key, comparer);

        public override string ToString() => $"{FieldLabel} {DirectionLabel}";
    }

    /// <summary>
    /// 本地音频文件在磁盘上的属性。文件已被移动 / 删除时各值退化为空（日期为 null、大小为 0），
    /// 列表仍然可以按「未知」把这些条目排在一边，而不是读取失败就崩掉。
    /// </summary>
    public readonly record struct LocalFileFacts(string FileName, string Extension, long SizeBytes, DateTime? Created, DateTime? Modified)
    {
        public static readonly LocalFileFacts Empty = new(string.Empty, string.Empty, 0, null, null);

        public static LocalFileFacts Read(string? path)
        {
            if (string.IsNullOrEmpty(path))
                return Empty;

            try
            {
                var info = new FileInfo(path);

                string extension = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();

                return info.Exists
                    ? new LocalFileFacts(info.Name, extension, info.Length, info.CreationTime, info.LastWriteTime)
                    : new LocalFileFacts(Path.GetFileName(path), extension, 0, null, null);
            }
            catch
            {
                return Empty;
            }
        }

        public DateTime CreatedOrMin => Created ?? DateTime.MinValue;

        public DateTime ModifiedOrMin => Modified ?? DateTime.MinValue;

        /// <summary>人类可读的大小，例如 "4.2 MB"；未知时为空。</summary>
        public string SizeText
        {
            get
            {
                if (SizeBytes <= 0)
                    return string.Empty;

                const double kb = 1024;
                const double mb = kb * 1024;
                const double gb = mb * 1024;

                return SizeBytes switch
                {
                    < (long)kb => $"{SizeBytes} B",
                    < (long)mb => $"{SizeBytes / kb:0.#} KB",
                    < (long)gb => $"{SizeBytes / mb:0.#} MB",
                    _ => $"{SizeBytes / gb:0.##} GB",
                };
            }
        }

        public string CreatedText => Created?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;

        public string ModifiedText => Modified?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;
    }
}
