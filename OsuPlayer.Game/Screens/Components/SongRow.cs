using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Cursor;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Input.Events;
using osu.Framework.Localisation;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osuTK;
using osuTK.Graphics;
using OsuPlayer.Game.Graphics;
using OsuPlayer.Game.Music;

namespace OsuPlayer.Game.Screens.Components
{
    /// <summary>A selectable song entry in any of the side panel's lists.</summary>
    public partial class SongRow : OsuClickableContainer, IHasTooltip
    {
        private static readonly Color4 hover_colour = new(48, 48, 64, 255);
        private static readonly Color4 active_colour = new(255, 102, 171, 90);
        private static readonly Color4 selection_colour = new(255, 102, 171, 45);
        private static readonly Color4 delete_colour = new(190, 48, 60, 255);

        /// <summary>左滑时露出的删除区宽度；滑过 55% 即视为删除。</summary>
        private const float delete_reveal_width = 84;

        /// <summary>Member-only tracks get a gold tag, purchase-only tracks a red one.</summary>
        private static readonly Color4 vip_colour = new(255, 199, 64, 255);
        private static readonly Color4 paid_colour = new(236, 74, 74, 255);

        /// <summary>播放历史里的平台标签：酷狗蓝、网易红。</summary>
        private static readonly Color4 kugou_colour = new(64, 158, 255, 255);
        private static readonly Color4 netease_colour = new(236, 74, 74, 255);

        private readonly SongInfo song;
        private Box hoverBg = null!;
        private Box? selectionBg;
        private Circle? selectionInner;
        private Container rowContent = null!;
        private Container deleteArea = null!;
        private SpriteText nameText = null!;
        private SpriteText artistText = null!;
        private SpriteText badgeText = null!;
        private OnlineSprite coverSprite = null!;
        private float swipeOffset;
        private bool dragged;

        /// <summary>本行的封面地址；<see cref="coverRequested"/> 为真之前一直等着滚进视口再请求。</summary>
        private string? coverUrl;

        private bool coverRequested;

        /// <summary>左滑超过阈值后触发；为 null 时该行不启用左滑删除。</summary>
        public Action? SwipeDeleteRequested { get; set; }

        /// <summary>多选模式：点击整行只切换选中状态，不触发播放。</summary>
        public bool Selectable { get; set; }

        /// <summary>
        /// 排序依据的附加信息（文件大小 / 扩展名 / 修改或创建日期 / 文件名）。
        /// 本地音乐按这些字段排序时行尾显示它，让排序依据一眼可见。
        /// </summary>
        public string? ExtraInfo { get; set; }

        public bool IsSelected { get; private set; }

        /// <summary>选中状态切换后的回调，用于刷新工具栏的删除计数。</summary>
        public Action? SelectionToggled { get; set; }

        /// <summary>The full name/artist, shown on hover when the row had to truncate them.</summary>
        public override LocalisableString TooltipText => nameText.IsTruncated || artistText.IsTruncated ? song.DisplayText : string.Empty;

        [Resolved]
        private MusicPlayer player { get; set; } = null!;

        public SongRow(MusicPlayer resolvedPlayer, SongInfo song)
        {
            player = resolvedPlayer;
            this.song = song;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            RelativeSizeAxes = Axes.X;
            Height = 54;
            Masking = true;
            CornerRadius = 6;

            string duration = song.DurationText;

            coverUrl = song.CoverUrl;

            selectionBg = new Box
            {
                RelativeSizeAxes = Axes.Both,
                Colour = selection_colour,
                Alpha = 0,
            };

            hoverBg = new Box
            {
                RelativeSizeAxes = Axes.Both,
                Colour = hover_colour,
                Alpha = 0,
            };

            badgeText = new SpriteText
            {
                Font = OsuFont.GetFont(size: 15, weight: FontWeight.Bold),
            };

            nameText = new SpriteText
            {
                Font = OsuFont.GetFont(size: 20, weight: FontWeight.SemiBold),
                Text = song.Name,
                Colour = Color4.White,
                MaxWidth = 196,
                Truncate = true,
            };

            artistText = new SpriteText
            {
                Position = new Vector2(58, 30),
                Font = OsuFont.GetFont(size: 15),
                Text = song.Artist,
                Colour = Color4.Gray,
                MaxWidth = 240,
                Truncate = true,
            };

            coverSprite = new OnlineSprite(player.OnlineTextures)
            {
                Position = new Vector2(6, 6),
                Size = new Vector2(42),
                FillMode = FillMode.Fill,
            };

            var contentChildren = new List<Drawable>
            {
                selectionBg,
                hoverBg,
                coverSprite,
                new FillFlowContainer
                {
                    Position = new Vector2(58, 7),
                    Direction = FillDirection.Horizontal,
                    Spacing = new Vector2(5, 0),
                    AutoSizeAxes = Axes.Both,
                    Children = buildBadgeFlow(),
                },
                artistText,
                new SpriteText
                {
                    Anchor = Anchor.CentreRight,
                    Origin = Anchor.CentreRight,
                    Position = new Vector2(Selectable ? -36 : -8, 0),
                    Font = OsuFont.GetFont(size: 15),
                    Text = duration,
                    Colour = Color4.Gray,
                },
            };

            if (Selectable)
            {
                contentChildren.Add(new Container
                {
                    Anchor = Anchor.CentreRight,
                    Origin = Anchor.CentreRight,
                    Position = new Vector2(-10, 0),
                    Size = new Vector2(18),
                    Children = new Drawable[]
                    {
                        new Circle
                        {
                            RelativeSizeAxes = Axes.Both,
                            Colour = new Color4(255, 255, 255, 80),
                        },
                        selectionInner = new Circle
                        {
                            Anchor = Anchor.Centre,
                            Origin = Anchor.Centre,
                            Size = new Vector2(10),
                            Colour = new Color4(255, 102, 171, 255),
                            Alpha = 0,
                        },
                    },
                });
            }

            if (!string.IsNullOrEmpty(ExtraInfo))
            {
                // 名字给附加信息让位，避免两边在行顶相撞。
                nameText.MaxWidth = 168;

                contentChildren.Add(new SpriteText
                {
                    Anchor = Anchor.TopRight,
                    Origin = Anchor.TopRight,
                    Position = new Vector2(Selectable ? -36 : -8, 10),
                    Font = OsuFont.GetFont(size: 14),
                    Text = ExtraInfo,
                    Colour = new Color4(150, 150, 168, 255),
                    MaxWidth = 150,
                    Truncate = true,
                });
            }

            Children = new Drawable[]
            {
                // 左滑后露出的删除底板。宽度跟随滑动距离：未滑动时宽度为 0，避免透出红色和“删除”字样。
                deleteArea = new Container
                {
                    Anchor = Anchor.CentreRight,
                    Origin = Anchor.CentreRight,
                    RelativeSizeAxes = Axes.Y,
                    Width = 0,
                    Masking = true,
                    Children = new Drawable[]
                    {
                        new Box
                        {
                            RelativeSizeAxes = Axes.Both,
                            Colour = delete_colour,
                        },
                        new SpriteText
                        {
                            Anchor = Anchor.Centre,
                            Origin = Anchor.Centre,
                            Text = "删除",
                            Font = OsuFont.GetFont(size: 16, weight: FontWeight.Bold),
                        },
                    },
                },
                rowContent = new Container
                {
                    RelativeSizeAxes = Axes.Both,
                    Children = contentChildren,
                },
            };

            player.CurrentSong.BindValueChanged(_ => Schedule(updateActive), true);
            updateFeeBadge();
            updateSelectionVisual();
        }

        protected override void Update()
        {
            base.Update();

            if (!coverRequested && isNearViewport())
            {
                coverRequested = true;
                coverSprite.SetUrl(coverUrl);
            }
        }

        /// <summary>视口上下各预取多远（像素），滚到之前就把封面准备好。</summary>
        private const float cover_prefetch_margin = 200;

        /// <summary>
        /// 封面只有滚到视口附近才真正去下载。
        ///
        /// <para>为什么不能建行时就下：侧面板一次会建出几百行（播放历史 400+、本地音乐 600+），
        /// 每行都在构造时 SetUrl 的话，几百个纹理请求同时进入框架的 <c>Task.Run(() =&gt; Get())</c>
        /// ——封面下载是阻塞式同步 I/O，还会在并发槽位上等最多 3 秒；线程池被它们占满后，
        /// 连播放本地歌曲（同样要一个线程池线程去解码文件）都得排在队尾，实测点了本地歌要 9 秒才响，
        /// 启动后那段时间因此「什么都播不了」。改成按视口加载后，同时在飞的封面只有二十来个。</para>
        /// </summary>
        private bool isNearViewport()
        {
            Drawable? ancestor = Parent;

            while (ancestor is not null and not IScrollContainer)
                ancestor = ancestor.Parent;

            // 不在滚动容器里（例如别处单独用这一行）就当作可见，保持原有行为。
            if (ancestor is null)
                return true;

            Vector2 position = this.ToSpaceOfOtherDrawable(Vector2.Zero, ancestor);

            return position.Y + DrawHeight > -cover_prefetch_margin
                   && position.Y < ancestor.DrawHeight + cover_prefetch_margin;
        }

        /// <summary>VIP/付费标识 → 平台标签 → 歌名。本地导入的文件不属于任何平台，不标来源。</summary>
        private Drawable[] buildBadgeFlow()
        {
            var children = new List<Drawable> { badgeText };

            if (!song.IsLocal)
            {
                bool netease = song.Platform == MusicPlatform.NetEase;

                children.Add(new SpriteText
                {
                    Font = OsuFont.GetFont(size: 15, weight: FontWeight.Bold),
                    Text = netease ? "网易" : "酷狗",
                    Colour = netease ? netease_colour : kugou_colour,
                });
            }

            children.Add(nameText);
            return children.ToArray();
        }

        public void SetSelected(bool selected)
        {
            IsSelected = selected;
            updateSelectionVisual();
        }

        private void updateSelectionVisual()
        {
            selectionBg?.FadeTo(IsSelected ? 1 : 0, 120);
            selectionInner?.FadeTo(IsSelected ? 1 : 0, 120);
        }

        private void updateFeeBadge()
        {
            switch (song.Fee)
            {
                case SongFee.Vip:
                    badgeText.Text = "[VIP]";
                    badgeText.Colour = vip_colour;
                    break;

                case SongFee.Paid:
                    badgeText.Text = "[付费]";
                    badgeText.Colour = paid_colour;
                    break;

                default:
                    badgeText.Text = string.Empty;
                    break;
            }
        }

        private void updateActive()
        {
            bool active = player.CurrentSong.Value?.Hash == song.Hash;
            hoverBg.Colour = active ? active_colour : hover_colour;
            hoverBg.FadeTo(active ? 1f : IsHovered ? 0.6f : 0f, 100);
        }

        protected override bool OnHover(HoverEvent e)
        {
            if (player.CurrentSong.Value?.Hash != song.Hash)
                hoverBg.FadeTo(0.6f, 100);
            return base.OnHover(e);
        }

        protected override void OnHoverLost(HoverLostEvent e)
        {
            if (player.CurrentSong.Value?.Hash != song.Hash)
                hoverBg.FadeOut(100);
            base.OnHoverLost(e);
        }

        protected override bool OnClick(ClickEvent e)
        {
            // 刚完成一次左滑时不要再触发播放。
            if (dragged)
            {
                dragged = false;
                return true;
            }

            if (Selectable)
            {
                SetSelected(!IsSelected);
                SelectionToggled?.Invoke();
                return true;
            }

            return base.OnClick(e);
        }

        protected override bool OnDragStart(DragStartEvent e)
        {
            if (SwipeDeleteRequested is null || Selectable)
                return false;

            // 只有明显横向的手势才接管为左滑删除；纵向手势返回 false，
            // 让外层 ScrollContainer 拿到拖拽，保证上下滚动不被左滑抢占。
            // 1.5 倍的比例是给"斜着滑"留的容错：宁可少触发左滑，也不能卡住列表滚动。
            if (Math.Abs(e.Delta.X) < Math.Abs(e.Delta.Y) * 1.5f)
                return false;

            dragged = false;
            swipeOffset = 0;
            return true;
        }

        protected override void OnDrag(DragEvent e)
        {
            if (SwipeDeleteRequested is null)
            {
                base.OnDrag(e);
                return;
            }

            swipeOffset = Math.Clamp(swipeOffset + e.Delta.X, -delete_reveal_width, 0);

            if (Math.Abs(e.Delta.X) > 0.5f)
                dragged = true;

            rowContent.X = swipeOffset;
            deleteArea.Width = Math.Abs(swipeOffset);
            base.OnDrag(e);
        }

        protected override void OnDragEnd(DragEndEvent e)
        {
            base.OnDragEnd(e);

            if (SwipeDeleteRequested is null)
                return;

            if (swipeOffset <= -delete_reveal_width * 0.55f)
            {
                deleteArea.ResizeWidthTo(delete_reveal_width, 80, Easing.OutQuint);
                rowContent.MoveToX(-delete_reveal_width, 80, Easing.OutQuint);
                SwipeDeleteRequested.Invoke();
            }

            // 确认框出现后把行复位；若确认删除，整行会被列表重建替换。
            Schedule(resetSwipe);
            Schedule(() => dragged = false);
        }

        private void resetSwipe()
        {
            swipeOffset = 0;
            deleteArea.ResizeWidthTo(0, 180, Easing.OutCubic);
            rowContent.MoveToX(0, 180, Easing.OutCubic);
        }
    }

    /// <summary>A selectable playlist entry in the playlist square view.</summary>
    public partial class PlaylistRow : OsuClickableContainer, IHasTooltip
    {
        [Resolved]
        private MusicPlayer player { get; set; } = null!;

        private readonly PlaylistInfo playlist;
        private Box hoverBg = null!;
        private SpriteText nameText = null!;

        /// <summary>The full playlist name, shown on hover when the row had to truncate it.</summary>
        public override LocalisableString TooltipText => nameText.IsTruncated ? playlist.Name : string.Empty;

        public PlaylistRow(MusicPlayer resolvedPlayer, PlaylistInfo playlist)
        {
            player = resolvedPlayer;
            this.playlist = playlist;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            RelativeSizeAxes = Axes.X;
            Height = 54;
            Masking = true;
            CornerRadius = 6;

            Children = new Drawable[]
            {
                hoverBg = new Box
                {
                    RelativeSizeAxes = Axes.Both,
                    Colour = new Color4(48, 48, 64, 255),
                    Alpha = 0,
                },
                new OnlineSprite(player.OnlineTextures)
                {
                    Position = new Vector2(6, 6),
                    Size = new Vector2(42),
                    FillMode = FillMode.Fill,
                }.With(s => s.SetUrl(playlist.CoverUrl)),
                nameText = new SpriteText
                {
                    Position = new Vector2(58, 8),
                    Font = OsuFont.GetFont(size: 20, weight: FontWeight.SemiBold),
                    Text = playlist.Name,
                    Colour = Color4.White,
                    MaxWidth = 240,
                    Truncate = true,
                },
                new SpriteText
                {
                    Position = new Vector2(58, 31),
                    Font = OsuFont.GetFont(size: 15),
                    Text = $"{playlist.SongCount} 首",
                    Colour = Color4.Gray,
                },
            };
        }

        protected override bool OnHover(HoverEvent e)
        {
            hoverBg.FadeTo(0.6f, 100);
            return base.OnHover(e);
        }

        protected override void OnHoverLost(HoverLostEvent e)
        {
            hoverBg.FadeOut(100);
            base.OnHoverLost(e);
        }
    }

    /// <summary>A selectable ranking entry in the ranking panel.</summary>
    public partial class RankingRow : OsuClickableContainer, IHasTooltip
    {
        [Resolved]
        private MusicPlayer player { get; set; } = null!;

        private readonly RankInfo rank;
        private Box hoverBg = null!;
        private SpriteText nameText = null!;

        public override LocalisableString TooltipText => nameText.IsTruncated ? rank.Name : string.Empty;

        public RankingRow(MusicPlayer resolvedPlayer, RankInfo rank)
        {
            player = resolvedPlayer;
            this.rank = rank;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            RelativeSizeAxes = Axes.X;
            Height = 54;
            Masking = true;
            CornerRadius = 6;

            string subtitle = !string.IsNullOrEmpty(rank.UpdateFrequency)
                ? rank.UpdateFrequency
                : rank.SongCount > 0
                    ? $"{rank.SongCount} 首"
                    : "排行榜";

            Children = new Drawable[]
            {
                hoverBg = new Box
                {
                    RelativeSizeAxes = Axes.Both,
                    Colour = new Color4(48, 48, 64, 255),
                    Alpha = 0,
                },
                new OnlineSprite(player.OnlineTextures)
                {
                    Position = new Vector2(6, 6),
                    Size = new Vector2(42),
                    FillMode = FillMode.Fill,
                }.With(s => s.SetUrl(rank.CoverUrl)),
                nameText = new SpriteText
                {
                    Position = new Vector2(58, 8),
                    Font = OsuFont.GetFont(size: 20, weight: FontWeight.SemiBold),
                    Text = rank.Name,
                    Colour = Color4.White,
                    MaxWidth = 240,
                    Truncate = true,
                },
                new SpriteText
                {
                    Position = new Vector2(58, 31),
                    Font = OsuFont.GetFont(size: 15),
                    Text = subtitle,
                    Colour = Color4.Gray,
                },
            };
        }

        protected override bool OnHover(HoverEvent e)
        {
            hoverBg.FadeTo(0.6f, 100);
            return base.OnHover(e);
        }

        protected override void OnHoverLost(HoverLostEvent e)
        {
            hoverBg.FadeOut(100);
            base.OnHoverLost(e);
        }
    }
}
