using System.IO;
using System.Text;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Sprites;
using osu.Game.Beatmaps;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Overlays;
using osu.Game.Overlays.Notifications;
using osuTK;
using osuTK.Graphics;
using OsuPlayer.Game.Logging;
using osu.Framework.Logging;
using OsuPlayer.Game.Music;
using OsuPlayer.Game.Music.BeatSync;
using OsuPlayer.Game.Net;

namespace OsuPlayer.Game.Screens.Components
{
    /// <summary>
    /// Bottom area, from top to bottom:
    ///  - transport controls, horizontally centred on the window: 播放模式 上一首 暂停 下一首 音量
    ///  - one full-width row at the very bottom: 进度条（当前时间 + 拖动条 + 总时长）在左，
    ///    在线搜索歌词 / 喜欢 / 评论 / 倍数 / 音质 / 播放队列 六个图标在右
    /// </summary>
    public partial class BottomBar : Container
    {
        [Resolved]
        private MusicPlayer player { get; set; } = null!;

        /// <summary>「音质 / 倍数」的下拉浮层，由 <see cref="Screens.MainScreen"/> 缓存。</summary>
        [Resolved]
        private PlaybackOptionsPopup optionsPopup { get; set; } = null!;

        [Resolved]
        private IBeatSyncProvider beatSync { get; set; } = null!;

        [Resolved]
        private INotificationOverlay notifications { get; set; } = null!;

        public Action<PanelKind>? OnNavigate;

        private UiIconButton repeatButton = null!;
        private UiIconButton playButton = null!;
        private UiIconButton likeButton = null!;
        private UiIconButton tempoButton = null!;
        private UiIconButton qualityButton = null!;
        private UiIconButton volumeButton = null!;
        private SpriteText currentTimeText = null!;
        private SpriteText lengthTimeText = null!;
        private SpriteText lengthTimeSign = null!;
        private OsuClickableContainer lengthTimeButton = null!;

        /// <summary>总时长文字当前是否显示「剩余时间」（点击切换，默认显示总时长）。</summary>
        private bool showRemainingTime;
        private SeekSliderBar progress = null!;
        private CommittingRoundedSliderBar<float> volumeSlider = null!;

        /// <summary>最底那一行：进度条 + 右侧工具按钮。</summary>
        private Container bottomRow = null!;

        /// <summary>底行右侧的七个功能图标（自动尺寸，用来给进度条留出宽度）。</summary>
        private FillFlowContainer toolsRow = null!;

        /// <summary>进度条左端与窗口左边距之间的距离（时间文字 + 空隙）。</summary>
        private const float side_margin = 28;

        /// <summary>时间文字与拖动条之间、拖动条与总时长之间的空隙。</summary>
        private const float time_gap = 12;

        /// <summary>总时长与右侧工具按钮之间留的空隙，让进度条和按钮区分成两个区域。</summary>
        private const float tools_gap = 44;

        /// <summary>「00:00」还没量出宽度时用的兜底值（字体 26、格式固定）。</summary>
        /// <summary>时间文字还没量出宽度时的兜底值（按 h:mm:ss + 符号位的最宽情况留）。</summary>
        private const float fallback_time_width = 132;


        /// <summary>七个工具按钮还没量出宽度时用的兜底值：图标 20 + 两侧 9 留白 ×7，加 6 个 20 间距。</summary>
        private const float fallback_tools_width = 7 * 38 + 6 * 20;

        /// <summary>进度条的取值范围（只由进度条写入，避免与播放循环抢同一个 bindable）。</summary>
        private readonly BindableNumber<double> seekRange = new BindableNumber<double>(0);

        [BackgroundDependencyLoader]
        private void load()
        {
            RelativeSizeAxes = Axes.Both;

            InternalChildren = new Drawable[]
            {
                // Transport controls（图标版：播放模式 / 上一首 / 播放暂停 / 下一首 / 音量 + 滑块）。
                // 整行以窗口中线对称居中；往下挪一点，让整排图标落在圆饼描边之下。
                new FillFlowContainer
                {
                    Anchor = Anchor.BottomCentre,
                    Origin = Anchor.BottomCentre,
                    Position = new Vector2(0, -56),
                    Direction = FillDirection.Horizontal,
                    Spacing = new Vector2(26, 0),
                    AutoSizeAxes = Axes.Both,
                    Children = new Drawable[]
                    {
                        repeatButton = new UiIconButton(FontAwesome.Solid.Redo, () => player.CycleRepeat(), 20, "列表循环"),
                        new UiIconButton(FontAwesome.Solid.StepBackward, () => _ = player.PreviousAsync(), 22, "上一首"),
                        playButton = new UiIconButton(FontAwesome.Solid.Pause, () => player.TogglePlay(), 28, "暂停"),
                        new UiIconButton(FontAwesome.Solid.StepForward, () => _ = player.NextAsync(), 22, "下一首"),
                        new FillFlowContainer
                        {
                            AutoSizeAxes = Axes.Both,
                            Direction = FillDirection.Horizontal,
                            Spacing = new Vector2(10, 0),
                            Anchor = Anchor.CentreLeft,
                            Origin = Anchor.CentreLeft,
                            Margin = new MarginPadding { Left = 8 },
                            Children = new Drawable[]
                            {
                                volumeButton = new UiIconButton(FontAwesome.Solid.VolumeUp, null, 22, "音量"),
                                volumeSlider = new CommittingRoundedSliderBar<float>
                                {
                                    Width = 110,
                                    Anchor = Anchor.CentreLeft,
                                    Origin = Anchor.CentreLeft,
                                    OnDragEndCommitted = v => AppLog.Ui.Add($"音量调整为 {v * 100:0}%", LogLevel.Important),
                                },
                            },
                        },
                    },
                },

                // 最底一行：左边进度条（当前时间 + 拖动条 + 总时长），右边六个功能按钮。
                // 整行铺满窗口宽度，进度条宽度由 layoutBottomRow() 按窗口宽度算出来。
                bottomRow = new Container
                {
                    Anchor = Anchor.BottomCentre,
                    Origin = Anchor.BottomCentre,
                    RelativeSizeAxes = Axes.X,
                    Height = 44,
                    Position = new Vector2(0, -10),
                    Children = new Drawable[]
                    {
                        currentTimeText = makeTimeText(new Vector2(side_margin, 0)),

                        progress = new SeekSliderBar
                        {
                            Anchor = Anchor.CentreLeft,
                            Origin = Anchor.CentreLeft,
                            OnScrub = ms => player.Scrub(ms),
                            OnSeek = ms => player.Seek(ms),
                        },

                        // 总时长文字可点击：在「总时长 / 剩余时间」之间切换。
                        // 「-」号始终占位（只是透明度切换），保证两种模式的字符数一致、进度条不左右移动。
                        lengthTimeButton = new OsuClickableContainer
                        {
                            Anchor = Anchor.CentreLeft,
                            Origin = Anchor.CentreLeft,
                            AutoSizeAxes = Axes.Both,
                            Action = toggleRemainingTime,
                            TooltipText = "点击切换为剩余时间",
                            Child = new FillFlowContainer
                            {
                                AutoSizeAxes = Axes.Both,
                                Direction = FillDirection.Horizontal,
                                Children = new Drawable[]
                                {
                                    lengthTimeSign = makeTimeText(Vector2.Zero),
                                    lengthTimeText = makeTimeText(Vector2.Zero),
                                },
                            },
                        },

                        toolsRow = new FillFlowContainer
                        {
                            Anchor = Anchor.CentreRight,
                            Origin = Anchor.CentreRight,
                            Position = new Vector2(-side_margin, 0),
                            Direction = FillDirection.Horizontal,
                            Spacing = new Vector2(20, 0),
                            AutoSizeAxes = Axes.Both,
                            Children = new[]
                            {
                                new UiIconButton(FontAwesome.Solid.Search, () => OnNavigate?.Invoke(PanelKind.LyricsSearch), 20, "在线搜索歌词"),
                                likeButton = new UiIconButton(FontAwesome.Regular.Heart, () => _ = player.ToggleLikeAsync(), 20, "喜欢"),
                                new UiIconButton(FontAwesome.Regular.Comment, () => OnNavigate?.Invoke(PanelKind.Comments), 20, "评论"),
                                tempoButton = new UiIconButton(FontAwesome.Solid.TachometerAlt, showTempoOptions, 20, "倍数 1.00"),
                                qualityButton = new UiIconButton(FontAwesome.Solid.Headphones, showQualityOptions, 20, "音质 标准"),
                                new UiIconButton(FontAwesome.Solid.ListUl, () => OnNavigate?.Invoke(PanelKind.Queue), 20, "播放队列"),
                                new UiIconButton(FontAwesome.Solid.FileExport, exportTiming, 20, "导出 timing（.osu）"),
                            },
                        },
                    },
                },
            };

            // 「-」号常驻占位（默认透明），两侧字符数才会一致。
            // AlwaysPresent：Alpha=0 的 drawable 默认不参与自动尺寸计算，那样占位就失效了。
            lengthTimeSign.Text = "-";
            lengthTimeSign.Alpha = 0;
            lengthTimeSign.AlwaysPresent = true;

            // 进度条需要一个 BindableNumber 来定义取值范围，但**不能**直接绑 CurrentTimeMs：
            // 播放循环每帧都会写回播放位置，双向绑定下会和正在拖动的用户抢同一个 bindable，
            // 拖动就会来回跳（卡顿）。这里给它一个只由滑块自己写入的范围 bindable，
            // 播放进度改由 SeekSliderBar.Update 单向拉取。
            player.CurrentTimeMs.MinValue = 0;
            seekRange.MinValue = 0;
            seekRange.MaxValue = 1;

            player.LengthMs.BindValueChanged(e =>
            {
                double max = Math.Max(1, e.NewValue);
                player.CurrentTimeMs.MaxValue = max;
                seekRange.MaxValue = max;
            }, true);

            progress.Current = seekRange;
            progress.Source = player.CurrentTimeMs;

            player.Volume.MinValue = 0;
            player.Volume.MaxValue = 1;
            volumeSlider.Current = player.Volume;

            player.IsPlaying.BindValueChanged(_ => updatePlayLabel(), true);
            player.Repeat.BindValueChanged(_ => updateRepeatLabel(), true);
            // 随机档位在设置页改，底栏只借用它拼悬停文案。
            player.Shuffle.BindValueChanged(_ => updateRepeatLabel());
            player.Tempo.BindValueChanged(_ => updateTempoLabel(), true);
            player.Quality.BindValueChanged(_ => updateQualityLabel(), true);
            player.Volume.BindValueChanged(_ => updateVolumeLabel(), true);
            player.CurrentSong.BindValueChanged(_ => Schedule(() =>
            {
                updateLikeState();
                // 网易云曲目只提供「标准」，按钮说明要跟着当前曲目切换。
                updateQualityLabel();
            }), true);
            player.Liked.BindCollectionChanged((_, _) => Schedule(updateLikeState));
        }

        /// <summary>
        /// Top edge (in design-draft pixels) of the transport row.
        /// Everything above it is empty space that must stay hover-through: this container is
        /// full-screen and sits above the disc, so without this the disc could never be hovered.
        /// </summary>
        private const float controls_top = 768 - 108;

        /// <summary>
        /// Only the bottom control band takes positional input; the empty upper area lets hover and
        /// clicks reach the main disc / lyric fan underneath.
        /// </summary>
        public override bool ReceivePositionalInputAt(Vector2 screenSpacePos)
            => base.ReceivePositionalInputAt(screenSpacePos) && ToLocalSpace(screenSpacePos).Y >= controls_top;

        /// <summary>
        /// 底行的时间文字：纵向居中于底行、从该位置开始向右排。
        /// 用等宽字形（fixedWidth），否则数字宽度不同会让进度条每秒左右抖动。
        /// </summary>
        private SpriteText makeTimeText(Vector2 position) => new()
        {
            Anchor = Anchor.CentreLeft,
            Origin = Anchor.CentreLeft,
            Position = position,
            Font = OsuFont.GetFont(size: 26, fixedWidth: true),
            Colour = Color4.White,
            Text = "00:00",
        };

        /// <summary>
        /// 底行横向排布：当前时间贴左，总时长跟在拖动条后面，六个工具图标贴右；
        /// 拖动条占满中间剩下的宽度。窗口缩放后每帧重算，赋值不变时是空操作。
        /// </summary>
        private void layoutBottomRow()
        {
            float width = bottomRow.DrawWidth;
            if (width <= 0)
                return;

            // 时间文字与工具按钮都是自动尺寸，首帧还没量出宽度时用兜底值，下一帧就是实测值。
            float timeWidth = Math.Max(currentTimeText.DrawWidth, lengthTimeButton.DrawWidth);
            if (timeWidth <= 0)
                timeWidth = fallback_time_width;

            float toolsWidth = toolsRow.DrawWidth > 0 ? toolsRow.DrawWidth : fallback_tools_width;

            float progressLeft = side_margin + timeWidth + time_gap;
            float progressRight = width - side_margin - toolsWidth - tools_gap - timeWidth - time_gap;

            progress.X = progressLeft;
            progress.Width = Math.Max(120, progressRight - progressLeft);
            lengthTimeButton.X = progressLeft + progress.Width + time_gap;
        }

        protected override void Update()
        {
            base.Update();

            // 超过一小时的曲目整首统一带小时位：播放中字符数不变，进度条就不会被推来推去。
            bool withHours = player.LengthMs.Value >= 3_600_000;

            currentTimeText.Text = formatTime(player.CurrentTimeMs.Value, withHours);

            lengthTimeText.Text = showRemainingTime
                ? formatTime(Math.Max(0, player.LengthMs.Value - player.CurrentTimeMs.Value), withHours)
                : formatTime(player.LengthMs.Value, withHours);

            layoutBottomRow();
        }

        /// <summary>点击总时长文字：在「总时长」和「剩余时间」之间切换。</summary>
        private void toggleRemainingTime()
        {
            showRemainingTime = !showRemainingTime;

            // 「-」只是一个常驻的占位字符，只切透明度，不参与布局变化。
            lengthTimeSign.Alpha = showRemainingTime ? 1 : 0;
            lengthTimeButton.TooltipText = showRemainingTime ? "点击切换为总时长" : "点击切换为剩余时间";

            AppLog.Ui.Add($"底栏时间切换：{(showRemainingTime ? "剩余时间" : "总时长")}");
        }

        private void updatePlayLabel()
        {
            playButton.Icon = player.IsPlaying.Value ? FontAwesome.Solid.Pause : FontAwesome.Solid.Play;
            playButton.TooltipText = player.IsPlaying.Value ? "暂停" : "播放";
        }

        /// <summary>
        /// 播放模式只换图标：列表循环与单曲循环共用同一个环形 redo（osu! 自带的 FontAwesome5
        /// 字体里 RedoAlt 与 Redo 几乎不可区分），单曲循环靠右下角数字角标「1」区分；
        /// 随机播放是交叉箭头，不循环则是一根直线箭头。具体含义靠悬停说明补充（随机还会带出挡位）。
        /// </summary>
        private void updateRepeatLabel()
        {
            switch (player.Repeat.Value)
            {
                case Music.RepeatMode.All:
                    repeatButton.Icon = FontAwesome.Solid.Redo;
                    repeatButton.BadgeText = string.Empty;
                    break;

                case Music.RepeatMode.One:
                    repeatButton.Icon = FontAwesome.Solid.Redo;
                    repeatButton.BadgeText = "1";
                    break;

                case Music.RepeatMode.Shuffle:
                    repeatButton.Icon = FontAwesome.Solid.Random;
                    repeatButton.BadgeText = string.Empty;
                    break;

                default:
                    repeatButton.Icon = FontAwesome.Solid.LongArrowAltRight;
                    repeatButton.BadgeText = string.Empty;
                    break;
            }

            repeatButton.TooltipText = player.DescribeRepeat(player.Repeat.Value);
        }

        private void updateTempoLabel() => tempoButton.TooltipText = $"倍数 {player.Tempo.Value:0.00}";

        private void updateQualityLabel()
        {
            bool netEase = player.CurrentSong.Value?.Platform == MusicPlatform.NetEase;

            qualityButton.TooltipText = $"音质 {(netEase ? qualityLabel(MusicPlayer.NetEaseQuality) : qualityLabel(player.Quality.Value))}";
        }

        /// <summary>音量图标：静音时换成喇叭关闭的样式，悬停说明带上当前百分比。</summary>
        private void updateVolumeLabel()
        {
            volumeButton.Icon = player.Volume.Value <= 0.001
                ? FontAwesome.Solid.VolumeMute
                : FontAwesome.Solid.VolumeUp;

            volumeButton.TooltipText = $"音量 {player.Volume.Value * 100:0}%";
        }

        /// <summary>音质的界面文案（下拉框里的选项与底栏按钮共用一套）。</summary>
        private static string qualityLabel(string quality)
        {
            foreach ((string value, string label) in MusicPlayer.QualityOptions)
            {
                if (value == quality)
                    return label;
            }

            return quality;
        }

        /// <summary>下拉卡片以按钮左上角为锚点弹出。</summary>
        private void showTempoOptions() => optionsPopup.ShowTempo(buttonAnchor(tempoButton));

        private void showQualityOptions() => optionsPopup.ShowQuality(buttonAnchor(qualityButton));

        /// <summary>
        /// 把当前曲目正在使用的时间轴导出为 .osu（客串难度）：
        /// 谱面作者自带的时间轴优先，其次用节拍分析得到的时间轴，最后由用户选择保存位置。
        /// </summary>
        private async void exportTiming()
        {
            if (player.CurrentSong.Value is not { } song)
            {
                notify("先播放一首歌，再导出它的 timing。");
                return;
            }

            BeatmapTiming? timing = null;

            if (beatSync is MusicBeatSyncProvider provider && provider.TimingOwnerHash == song.Hash)
                timing = provider.CurrentTiming;

            timing ??= song.Timing;

            if (timing is not { Lines.Count: > 0 })
            {
                AppLog.Ui.Add($"导出 timing 失败：{song.DisplayText} 还没有时间轴", LogLevel.Important);
                notify("这首歌还没有 timing 信息，等节拍分析完成后再试。");
                return;
            }

            string suggested = OsuTimingExporter.SuggestedFileName(song);
            string? path;

            try
            {
                // comdlg32 的保存对话框会阻塞，必须放到后台线程。
                path = await Task.Run(() => FilePicker.PickSaveFile(suggested, "osu! 谱面 (*.osu)\0*.osu\0所有文件\0*.*\0\0"));
            }
            catch (Exception e)
            {
                AppLog.Ui.Add($"打开保存对话框失败：{e.Message}", LogLevel.Error, e);
                notify("打开保存对话框失败，详情见运行日志。");
                return;
            }

            if (string.IsNullOrEmpty(path))
            {
                AppLog.Ui.Add("导出 timing 已取消");
                return;
            }

            try
            {
                await File.WriteAllTextAsync(path, OsuTimingExporter.Build(song, timing), new UTF8Encoding(false));
                AppLog.Ui.Add($"已导出 timing：{path}", LogLevel.Important);
                notify($"已导出 timing：{Path.GetFileName(path)}");
            }
            catch (Exception e)
            {
                AppLog.Ui.Add($"导出 timing 失败：{e.Message}", LogLevel.Error, e);
                notify("导出失败，详情见运行日志。");
            }
        }

        private void notify(string message)
            => Schedule(() => notifications.Post(new SimpleNotification { Text = message, IsImportant = true }));

        private static Vector2 buttonAnchor(Drawable button) => button.ScreenSpaceDrawQuad.TopLeft;

        private void updateLikeState()
        {
            SongInfo? song = player.CurrentSong.Value;
            bool liked = song is not null && player.IsLiked(song);

            // 已喜欢用实心红心，未喜欢用空心红心（和文字版「♥ 喜欢」的区分方式一致）。
            likeButton.Icon = liked ? FontAwesome.Solid.Heart : FontAwesome.Regular.Heart;
            likeButton.TooltipText = liked ? "已喜欢（点击取消）" : "喜欢";
            likeButton.IconColour = liked ? new Color4(255, 102, 171, 255) : Color4.White;
        }

        /// <summary>
        /// 底栏时间格式：分钟版 <c>mm:ss</c>，小时版 <c>h:mm:ss</c>。
        /// <paramref name="withHours"/> 由整首时长决定（而不是当前值），保证一首歌里字符数恒定。
        /// </summary>
        private static string formatTime(double ms, bool withHours)
        {
            int totalSeconds = Math.Max(0, (int)(ms / 1000));
            int seconds = totalSeconds % 60;
            int minutes = totalSeconds / 60 % 60;
            int hours = totalSeconds / 3600;

            return withHours
                ? $"{hours}:{minutes:00}:{seconds:00}"
                : $"{minutes:00}:{seconds:00}";
        }
    }
}
